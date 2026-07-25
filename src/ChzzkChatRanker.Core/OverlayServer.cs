using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using ChzzkChatRanker.Core.Models;

namespace ChzzkChatRanker.Core;

public sealed class OverlayServer : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly Func<OverlaySnapshot> _snapshotProvider;
    private readonly string _bossAssetDirectory;
    private readonly string _overlayHtml;
    private readonly object _clientGate = new();
    private readonly HashSet<Task> _activeClients = [];
    private readonly CancellationTokenSource _cancellation = new();
    private TcpListener? _listener;
    private Task? _acceptTask;

    public OverlayServer(Func<OverlaySnapshot> snapshotProvider, string bossAssetDirectory)
    {
        _snapshotProvider = snapshotProvider ?? throw new ArgumentNullException(nameof(snapshotProvider));
        ArgumentException.ThrowIfNullOrWhiteSpace(bossAssetDirectory);
        _bossAssetDirectory = Path.GetFullPath(bossAssetDirectory);
        Directory.CreateDirectory(_bossAssetDirectory);
        _overlayHtml = LoadEmbeddedOverlay();
    }

    public int Port { get; private set; }
    public string BaseUrl => $"http://127.0.0.1:{Port}/";
    public string OverlayUrl => BaseUrl + "overlay";
    public string RankingOverlayUrl => BaseUrl + "overlay/ranking";
    public string BossOverlayUrl => BaseUrl + "overlay/boss";

    public void Start(int preferredPort = 17891)
    {
        if (_listener is not null)
        {
            return;
        }

        for (var port = preferredPort; port < preferredPort + 10; port++)
        {
            try
            {
                var listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                _listener = listener;
                Port = port;
                _acceptTask = AcceptLoopAsync(listener, _cancellation.Token);
                return;
            }
            catch (SocketException)
            {
                // Try the next local-only port.
            }
        }

        throw new InvalidOperationException("OBS 오버레이용 로컬 포트를 열 수 없습니다.");
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                var clientTask = HandleClientAsync(client, cancellationToken);
                lock (_clientGate)
                {
                    _activeClients.Add(clientTask);
                }

                _ = ObserveClientAsync(clientTask);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
        }
    }

    private async Task ObserveClientAsync(Task clientTask)
    {
        try
        {
            await clientTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
        {
            // Expected while the local server is stopping.
        }
        catch (IOException)
        {
            // OBS or a browser closed the local connection.
        }
        catch (Exception)
        {
            // A malformed local request must not stop the overlay listener.
        }
        finally
        {
            lock (_clientGate)
            {
                _activeClients.Remove(clientTask);
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            client.ReceiveTimeout = 5_000;
            client.SendTimeout = 5_000;
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, false, 4_096, true);

            string? requestLine;
            try
            {
                requestLine = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(requestLine))
                {
                    return;
                }

                string? headerLine;
                do
                {
                    headerLine = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                }
                while (!string.IsNullOrEmpty(headerLine));
            }
            catch (IOException)
            {
                return;
            }

            var parts = requestLine.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || !string.Equals(parts[0], "GET", StringComparison.OrdinalIgnoreCase))
            {
                await WriteResponseAsync(stream, 405, "Method Not Allowed", "text/plain; charset=utf-8",
                    "GET only", cancellationToken).ConfigureAwait(false);
                return;
            }

            var path = parts[1].Split('?', 2)[0];
            if (path.StartsWith("/boss-assets/", StringComparison.Ordinal))
            {
                await ServeBossAssetAsync(stream, path["/boss-assets/".Length..], cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            switch (path)
            {
                case "/":
                case "/overlay":
                case "/overlay/":
                case "/overlay/ranking":
                case "/overlay/ranking/":
                case "/overlay/boss":
                case "/overlay/boss/":
                    await WriteResponseAsync(stream, 200, "OK", "text/html; charset=utf-8", _overlayHtml,
                        cancellationToken).ConfigureAwait(false);
                    break;

                case "/api/state":
                    var json = JsonSerializer.Serialize(_snapshotProvider(), JsonOptions);
                    await WriteResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", json,
                        cancellationToken).ConfigureAwait(false);
                    break;

                case "/health":
                    await WriteResponseAsync(stream, 200, "OK", "text/plain; charset=utf-8", "ok",
                        cancellationToken).ConfigureAwait(false);
                    break;

                default:
                    await WriteResponseAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", "not found",
                        cancellationToken).ConfigureAwait(false);
                    break;
            }
        }
    }

    private async Task ServeBossAssetAsync(
        Stream stream,
        string encodedFileName,
        CancellationToken cancellationToken)
    {
        string requestedName;
        try
        {
            requestedName = Uri.UnescapeDataString(encodedFileName);
        }
        catch (UriFormatException)
        {
            await WriteResponseAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", "not found",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        var safeName = Path.GetFileName(requestedName);
        if (string.IsNullOrWhiteSpace(safeName) ||
            !string.Equals(requestedName, safeName, StringComparison.Ordinal))
        {
            await WriteResponseAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", "not found",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        var fullPath = Path.GetFullPath(Path.Combine(_bossAssetDirectory, safeName));
        if (!fullPath.StartsWith(_bossAssetDirectory + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(fullPath))
        {
            await WriteResponseAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", "not found",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        var contentType = Path.GetExtension(safeName).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            _ => string.Empty
        };

        if (contentType.Length == 0)
        {
            await WriteResponseAsync(stream, 415, "Unsupported Media Type", "text/plain; charset=utf-8",
                "unsupported", cancellationToken).ConfigureAwait(false);
            return;
        }

        var body = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
        await WriteBinaryResponseAsync(stream, contentType, body, cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteResponseAsync(
        Stream stream,
        int statusCode,
        string statusText,
        string contentType,
        string content,
        CancellationToken cancellationToken)
    {
        var body = Encoding.UTF8.GetBytes(content);
        var headers = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {statusCode} {statusText}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Cache-Control: no-store, no-cache, must-revalidate\r\n" +
            "X-Content-Type-Options: nosniff\r\n" +
            "Connection: close\r\n\r\n");

        await stream.WriteAsync(headers, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteBinaryResponseAsync(
        Stream stream,
        string contentType,
        byte[] body,
        CancellationToken cancellationToken)
    {
        var headers = Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Cache-Control: public, max-age=31536000, immutable\r\n" +
            "X-Content-Type-Options: nosniff\r\n" +
            "Connection: close\r\n\r\n");

        await stream.WriteAsync(headers, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string LoadEmbeddedOverlay()
    {
        var assembly = typeof(OverlayServer).Assembly;
        var resourceName = assembly.GetManifestResourceNames()
            .Single(name => name.EndsWith("Overlay.overlay.html", StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(resourceName)
                           ?? throw new InvalidOperationException("오버레이 화면 리소스를 찾을 수 없습니다.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    public async ValueTask DisposeAsync()
    {
        _cancellation.Cancel();
        _listener?.Stop();

        if (_acceptTask is not null)
        {
            try
            {
                await _acceptTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected on shutdown.
            }
        }

        Task[] activeClients;
        lock (_clientGate)
        {
            activeClients = [.. _activeClients];
        }

        foreach (var clientTask in activeClients)
        {
            try
            {
                await clientTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
            {
                // Expected while shutting down.
            }
            catch (IOException)
            {
                // A browser closed its connection.
            }
            catch (Exception)
            {
                // The listener is already stopping; no further action is needed.
            }
        }

        _cancellation.Dispose();
    }
}

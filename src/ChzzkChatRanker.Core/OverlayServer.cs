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

    private readonly Func<DashboardSnapshot> _snapshotProvider;
    private readonly string _overlayHtml;
    private readonly CancellationTokenSource _cancellation = new();
    private TcpListener? _listener;
    private Task? _acceptTask;

    public OverlayServer(Func<DashboardSnapshot> snapshotProvider)
    {
        _snapshotProvider = snapshotProvider ?? throw new ArgumentNullException(nameof(snapshotProvider));
        _overlayHtml = LoadEmbeddedOverlay();
    }

    public int Port { get; private set; }
    public string BaseUrl => $"http://127.0.0.1:{Port}/";
    public string OverlayUrl => BaseUrl + "overlay";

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
                _ = HandleClientAsync(client, cancellationToken);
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
            switch (path)
            {
                case "/":
                case "/overlay":
                case "/overlay/":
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
            "Access-Control-Allow-Origin: *\r\n" +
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

        _cancellation.Dispose();
    }
}

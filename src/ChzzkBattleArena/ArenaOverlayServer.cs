using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace ChzzkBattleArena;

public sealed class ArenaOverlayServer : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly Func<object> _snapshotProvider;
    private readonly Func<JsonElement, object> _resultHandler;
    private readonly Func<JsonElement, object> _progressHandler;
    private readonly string _assetDirectory;
    private readonly string _overlayHtml;
    private readonly object _clientGate = new();
    private readonly HashSet<Task> _activeClients = [];
    private readonly CancellationTokenSource _cancellation = new();
    private TcpListener? _listener;
    private Task? _acceptTask;

    public ArenaOverlayServer(
        Func<object> snapshotProvider,
        Func<JsonElement, object> resultHandler,
        Func<JsonElement, object> progressHandler,
        string assetDirectory)
    {
        _snapshotProvider = snapshotProvider ?? throw new ArgumentNullException(nameof(snapshotProvider));
        _resultHandler = resultHandler ?? throw new ArgumentNullException(nameof(resultHandler));
        _progressHandler = progressHandler ?? throw new ArgumentNullException(nameof(progressHandler));
        ArgumentException.ThrowIfNullOrWhiteSpace(assetDirectory);
        _assetDirectory = Path.GetFullPath(assetDirectory);
        Directory.CreateDirectory(_assetDirectory);
        _overlayHtml = LoadEmbeddedOverlay();
    }

    public int Port { get; private set; }
    public string BaseUrl => $"http://127.0.0.1:{Port}/";
    public string OverlayUrl => BaseUrl + "overlay";

    public void Start(int preferredPort = 17892)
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

        throw new InvalidOperationException("아레나 OBS 오버레이용 로컬 포트를 열 수 없습니다.");
    }

    public string ToAssetUrl(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return string.Empty;
        }

        var safeName = Path.GetFileName(fileName);
        return string.Equals(fileName, safeName, StringComparison.Ordinal)
            ? BaseUrl + "assets/" + Uri.EscapeDataString(safeName)
            : string.Empty;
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
            // Expected while stopping.
        }
        catch (IOException)
        {
            // OBS or a preview browser closed the local connection.
        }
        catch (Exception)
        {
            // A malformed local request must not stop the listener.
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
            Dictionary<string, string> headers;
            try
            {
                requestLine = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(requestLine))
                {
                    return;
                }

                headers = await ReadHeadersAsync(reader, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException)
            {
                return;
            }
            catch (InvalidDataException exception)
            {
                await WriteJsonAsync(stream, 400, "Bad Request", new { error = exception.Message },
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            var parts = requestLine.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                await WriteJsonAsync(stream, 400, "Bad Request", new { error = "invalid request" },
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            var method = parts[0].ToUpperInvariant();
            var path = parts[1].Split('?', 2)[0];
            if (method == "GET" && path.StartsWith("/assets/", StringComparison.Ordinal))
            {
                await ServeAssetAsync(stream, path["/assets/".Length..], cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            if (method == "GET")
            {
                switch (path)
                {
                    case "/":
                    case "/overlay":
                    case "/overlay/":
                        await WriteTextAsync(stream, 200, "OK", "text/html; charset=utf-8", _overlayHtml,
                            cancellationToken).ConfigureAwait(false);
                        return;
                    case "/api/state":
                        await WriteJsonAsync(stream, 200, "OK", _snapshotProvider(), cancellationToken)
                            .ConfigureAwait(false);
                        return;
                    case "/health":
                        await WriteTextAsync(stream, 200, "OK", "text/plain; charset=utf-8", "ok",
                            cancellationToken).ConfigureAwait(false);
                        return;
                    default:
                        await WriteJsonAsync(stream, 404, "Not Found", new { error = "not found" },
                            cancellationToken).ConfigureAwait(false);
                        return;
                }
            }

            if (method == "POST" &&
                path is "/api/result" or "/api/progress")
            {
                string body;
                try
                {
                    body = await ReadRequestBodyAsync(reader, headers, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (InvalidDataException exception)
                {
                    await WriteJsonAsync(stream, 400, "Bad Request", new { error = exception.Message },
                        cancellationToken).ConfigureAwait(false);
                    return;
                }

                try
                {
                    using var document = JsonDocument.Parse(body);
                    var handler = path == "/api/result"
                        ? _resultHandler
                        : _progressHandler;
                    var response = handler(document.RootElement.Clone());
                    await WriteJsonAsync(stream, 200, "OK", response, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (JsonException)
                {
                    await WriteJsonAsync(stream, 400, "Bad Request", new { error = "invalid json" },
                        cancellationToken).ConfigureAwait(false);
                }
                catch (InvalidOperationException exception)
                {
                    await WriteJsonAsync(stream, 409, "Conflict", new { error = exception.Message },
                        cancellationToken).ConfigureAwait(false);
                }
                catch (ArgumentException exception)
                {
                    await WriteJsonAsync(stream, 400, "Bad Request", new { error = exception.Message },
                        cancellationToken).ConfigureAwait(false);
                }

                return;
            }

            await WriteJsonAsync(stream, 405, "Method Not Allowed", new { error = "method not allowed" },
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<Dictionary<string, string>> ReadHeadersAsync(
        StreamReader reader,
        CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < 64; index++)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrEmpty(line))
            {
                return headers;
            }

            if (line.Length > 8_192)
            {
                throw new InvalidDataException("header too long");
            }

            var separator = line.IndexOf(':');
            if (separator > 0)
            {
                headers[line[..separator].Trim()] = line[(separator + 1)..].Trim();
            }
        }

        throw new InvalidDataException("too many headers");
    }

    private static bool TryGetContentLength(
        IReadOnlyDictionary<string, string> headers,
        out int contentLength)
    {
        contentLength = 0;
        return headers.TryGetValue("Content-Length", out var value) &&
               int.TryParse(value, out contentLength);
    }

    private static async Task<string> ReadRequestBodyAsync(
        StreamReader reader,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken cancellationToken)
    {
        const int maximumBodyCharacters = 64 * 1024;
        if (TryGetContentLength(headers, out var contentLength))
        {
            if (contentLength is <= 0 or > maximumBodyCharacters)
            {
                throw new InvalidDataException("invalid content length");
            }

            return new string(await ReadExactCharactersAsync(reader, contentLength, cancellationToken)
                .ConfigureAwait(false));
        }

        if (!headers.TryGetValue("Transfer-Encoding", out var transferEncoding) ||
            !transferEncoding.Contains("chunked", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("content length required");
        }

        var body = new StringBuilder();
        while (true)
        {
            var chunkHeader = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (chunkHeader is null)
            {
                throw new InvalidDataException("incomplete chunk header");
            }

            var sizeText = chunkHeader.Split(';', 2)[0].Trim();
            if (!int.TryParse(sizeText, NumberStyles.HexNumber, CultureInfo.InvariantCulture,
                    out var chunkSize) ||
                chunkSize < 0)
            {
                throw new InvalidDataException("invalid chunk size");
            }

            if (chunkSize == 0)
            {
                while (!string.IsNullOrEmpty(
                           await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false)))
                {
                    // Ignore optional trailer headers.
                }
                break;
            }
            if (body.Length + chunkSize > maximumBodyCharacters)
            {
                throw new InvalidDataException("request body too large");
            }

            body.Append(await ReadExactCharactersAsync(reader, chunkSize, cancellationToken)
                .ConfigureAwait(false));
            if (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is null)
            {
                throw new InvalidDataException("incomplete chunk terminator");
            }
        }

        if (body.Length == 0)
        {
            throw new InvalidDataException("empty request body");
        }
        return body.ToString();
    }

    private static async Task<char[]> ReadExactCharactersAsync(
        StreamReader reader,
        int characterCount,
        CancellationToken cancellationToken)
    {
        var characters = new char[characterCount];
        var offset = 0;
        while (offset < characters.Length)
        {
            var read = await reader.ReadAsync(
                    characters.AsMemory(offset, characters.Length - offset),
                    cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                throw new InvalidDataException("incomplete request body");
            }
            offset += read;
        }
        return characters;
    }

    private async Task ServeAssetAsync(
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
            await WriteJsonAsync(stream, 404, "Not Found", new { error = "not found" }, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var safeName = Path.GetFileName(requestedName);
        if (string.IsNullOrWhiteSpace(safeName) ||
            !string.Equals(requestedName, safeName, StringComparison.Ordinal))
        {
            await WriteJsonAsync(stream, 404, "Not Found", new { error = "not found" }, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var fullPath = Path.GetFullPath(Path.Combine(_assetDirectory, safeName));
        if (!fullPath.StartsWith(_assetDirectory + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(fullPath))
        {
            await WriteJsonAsync(stream, 404, "Not Found", new { error = "not found" }, cancellationToken)
                .ConfigureAwait(false);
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
            await WriteJsonAsync(stream, 415, "Unsupported Media Type",
                    new { error = "unsupported image" }, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var body = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
        await WriteBinaryAsync(stream, contentType, body, cancellationToken).ConfigureAwait(false);
    }

    private static Task WriteJsonAsync(
        Stream stream,
        int statusCode,
        string statusText,
        object content,
        CancellationToken cancellationToken) =>
        WriteTextAsync(stream, statusCode, statusText, "application/json; charset=utf-8",
            JsonSerializer.Serialize(content, JsonOptions), cancellationToken);

    private static async Task WriteTextAsync(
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

    private static async Task WriteBinaryAsync(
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
        var assembly = Assembly.GetExecutingAssembly();
        var resourceName = assembly.GetManifestResourceNames()
            .Single(name => name.EndsWith("Overlay.arena.html", StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(resourceName)
                           ?? throw new InvalidOperationException("아레나 오버레이 리소스를 찾을 수 없습니다.");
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
            catch (Exception exception) when (
                exception is OperationCanceledException or IOException or ObjectDisposedException)
            {
                // The local server is already stopping.
            }
        }

        _cancellation.Dispose();
    }
}

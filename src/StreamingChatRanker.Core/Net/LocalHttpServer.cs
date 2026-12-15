using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace StreamingChatRanker.Core.Net;

public sealed class LocalRequest
{
    public required string Method { get; init; }
    public required string Path { get; init; }
    public required IReadOnlyDictionary<string, string> Query { get; init; }
    public required IReadOnlyDictionary<string, string> Headers { get; init; }
    public byte[] Body { get; init; } = [];

    /// <summary>The web page that opened the connection, or empty for a normal program.</summary>
    public string Origin => Headers.GetValueOrDefault("origin") ?? string.Empty;

    public string QueryValue(string name) => Query.GetValueOrDefault(name) ?? string.Empty;
}

public sealed class LocalResponse
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public int Status { get; init; } = 200;
    public string ContentType { get; init; } = "text/plain; charset=utf-8";
    public byte[] Body { get; init; } = [];
    public bool Cacheable { get; init; }
    public string? Location { get; init; }

    public static LocalResponse Text(string text, int status = 200) =>
        new() { Status = status, Body = Encoding.UTF8.GetBytes(text) };

    public static LocalResponse Html(string html, int status = 200) =>
        new() { Status = status, ContentType = "text/html; charset=utf-8", Body = Encoding.UTF8.GetBytes(html) };

    public static LocalResponse Json(object value, int status = 200) => new()
    {
        Status = status,
        ContentType = "application/json; charset=utf-8",
        Body = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions)
    };

    public static LocalResponse Bytes(byte[] body, string contentType, bool cacheable = false) =>
        new() { ContentType = contentType, Body = body, Cacheable = cacheable };

    public static LocalResponse NotFound() => Text("not found", 404);

    public static LocalResponse Redirect(string location) => new() { Status = 302, Location = location };
}

/// <summary>Writes server-sent events to one browser connection.</summary>
public sealed class EventStreamWriter(Stream stream)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task SendAsync(string eventName, string data, CancellationToken cancellationToken)
    {
        var payload = Encoding.UTF8.GetBytes($"event: {eventName}\ndata: {data}\n\n");
        await WriteAsync(payload, cancellationToken).ConfigureAwait(false);
    }

    public Task KeepAliveAsync(CancellationToken cancellationToken) =>
        WriteAsync(": keep-alive\n\n"u8.ToArray(), cancellationToken);

    private async Task WriteAsync(byte[] payload, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }
}

/// <summary>
/// A small HTTP server bound to this computer only (127.0.0.1). It serves OBS browser sources,
/// JSON, WebSocket and server-sent events without needing administrator rights.
/// </summary>
public sealed class LocalHttpServer : IAsyncDisposable
{
    private const int MaximumHeaderBytes = 32 * 1024;
    private const int MaximumBodyBytes = 1024 * 1024;
    private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    private readonly Dictionary<string, Func<LocalRequest, CancellationToken, Task<LocalResponse>>> _routes =
        new(StringComparer.Ordinal);
    private readonly List<(string Prefix, Func<LocalRequest, CancellationToken, Task<LocalResponse>> Handler)> _prefixRoutes = [];
    private readonly Dictionary<string, Func<WebSocket, LocalRequest, CancellationToken, Task>> _socketRoutes =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, Func<LocalRequest, EventStreamWriter, CancellationToken, Task>> _streamRoutes =
        new(StringComparer.Ordinal);
    private readonly object _clientGate = new();
    private readonly HashSet<Task> _activeClients = [];
    private readonly CancellationTokenSource _cancellation = new();
    private TcpListener? _listener;
    private Task? _acceptTask;

    public int Port { get; private set; }
    public string BaseUrl => $"http://127.0.0.1:{Port}/";

    public void MapGet(string path, Func<LocalRequest, LocalResponse> handler) =>
        _routes["GET " + path] = (request, _) => Task.FromResult(handler(request));

    public void MapGet(string path, Func<LocalRequest, CancellationToken, Task<LocalResponse>> handler) =>
        _routes["GET " + path] = handler;

    public void MapPost(string path, Func<LocalRequest, CancellationToken, Task<LocalResponse>> handler) =>
        _routes["POST " + path] = handler;

    /// <summary>Handles every GET whose path starts with the prefix.</summary>
    public void MapGetPrefix(string prefix, Func<LocalRequest, CancellationToken, Task<LocalResponse>> handler) =>
        _prefixRoutes.Add((prefix, handler));

    public void MapWebSocket(string path, Func<WebSocket, LocalRequest, CancellationToken, Task> handler) =>
        _socketRoutes[path] = handler;

    public void MapEventStream(string path, Func<LocalRequest, EventStreamWriter, CancellationToken, Task> handler) =>
        _streamRoutes[path] = handler;

    /// <summary>Opens the preferred port, or the next free one.</summary>
    public void Start(int preferredPort, int attempts = 10)
    {
        if (_listener is not null)
        {
            return;
        }

        for (var port = preferredPort; port < preferredPort + attempts; port++)
        {
            try
            {
                var listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                _listener = listener;
                Port = ((IPEndPoint)listener.LocalEndpoint).Port;
                _acceptTask = AcceptLoopAsync(listener, _cancellation.Token);
                return;
            }
            catch (SocketException)
            {
                // In use: try the next local-only port.
            }
        }

        throw new InvalidOperationException("이 컴퓨터에서 사용할 로컬 포트를 열 수 없습니다.");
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
            catch (SocketException)
            {
                // One failed accept must not stop the listener.
            }
        }
    }

    private async Task ObserveClientAsync(Task clientTask)
    {
        try
        {
            await clientTask.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A closed browser tab or a malformed request must not stop the server.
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
            client.NoDelay = true;
            await using var stream = client.GetStream();

            LocalRequest? request;
            using (var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                readTimeout.CancelAfter(TimeSpan.FromSeconds(10));
                request = await ReadRequestAsync(stream, readTimeout.Token).ConfigureAwait(false);
            }

            if (request is null)
            {
                return;
            }

            // A web page can point a hostname at 127.0.0.1; only answer when addressed as this computer.
            if (!IsLocalHost(request.Headers.GetValueOrDefault("host")))
            {
                await WriteResponseAsync(stream, LocalResponse.Text("forbidden", 403), cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            if (request.Method == "GET" &&
                _socketRoutes.TryGetValue(request.Path, out var socketHandler) &&
                string.Equals(request.Headers.GetValueOrDefault("upgrade"), "websocket", StringComparison.OrdinalIgnoreCase) &&
                request.Headers.GetValueOrDefault("sec-websocket-key") is { Length: > 0 } socketKey)
            {
                var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(socketKey + WebSocketGuid)));
                var handshake = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 101 Switching Protocols\r\n" +
                    "Upgrade: websocket\r\n" +
                    "Connection: Upgrade\r\n" +
                    $"Sec-WebSocket-Accept: {accept}\r\n\r\n");
                await stream.WriteAsync(handshake, cancellationToken).ConfigureAwait(false);
                using var socket = WebSocket.CreateFromStream(
                    stream,
                    new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = TimeSpan.FromSeconds(30) });
                await socketHandler(socket, request, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (request.Method == "GET" && _streamRoutes.TryGetValue(request.Path, out var streamHandler))
            {
                var headers = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\n" +
                    "Content-Type: text/event-stream; charset=utf-8\r\n" +
                    "Cache-Control: no-store\r\n" +
                    "X-Content-Type-Options: nosniff\r\n" +
                    "Connection: keep-alive\r\n\r\n");
                await stream.WriteAsync(headers, cancellationToken).ConfigureAwait(false);
                await streamHandler(request, new EventStreamWriter(stream), cancellationToken).ConfigureAwait(false);
                return;
            }

            LocalResponse response;
            try
            {
                response = await RouteAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                response = LocalResponse.Text("server error", 500);
            }

            await WriteResponseAsync(stream, response, cancellationToken).ConfigureAwait(false);
        }
    }

    private Task<LocalResponse> RouteAsync(LocalRequest request, CancellationToken cancellationToken)
    {
        if (_routes.TryGetValue(request.Method + " " + request.Path, out var handler))
        {
            return handler(request, cancellationToken);
        }

        if (request.Method == "GET")
        {
            foreach (var (prefix, prefixHandler) in _prefixRoutes)
            {
                if (request.Path.StartsWith(prefix, StringComparison.Ordinal))
                {
                    return prefixHandler(request, cancellationToken);
                }
            }
        }

        var knownPath = _routes.Keys.Any(key => key.EndsWith(" " + request.Path, StringComparison.Ordinal));
        return Task.FromResult(knownPath
            ? LocalResponse.Text("method not allowed", 405)
            : LocalResponse.NotFound());
    }

    private static async Task<LocalRequest?> ReadRequestAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[4_096];
        using var received = new MemoryStream();
        var headerEnd = -1;
        try
        {
            while (headerEnd < 0)
            {
                var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    return null;
                }

                received.Write(buffer, 0, read);
                headerEnd = FindHeaderEnd(received.GetBuffer(), (int)received.Length);
                if (headerEnd < 0 && received.Length > MaximumHeaderBytes)
                {
                    return null;
                }
            }

            var all = received.GetBuffer();
            var headerText = Encoding.ASCII.GetString(all, 0, headerEnd);
            var lines = headerText.Split("\r\n");
            var requestLine = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (requestLine.Length < 2)
            {
                return null;
            }

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in lines.Skip(1))
            {
                var separator = line.IndexOf(':');
                if (separator > 0)
                {
                    headers[line[..separator].Trim()] = line[(separator + 1)..].Trim();
                }
            }

            var body = Array.Empty<byte>();
            if (headers.TryGetValue("content-length", out var lengthText) &&
                int.TryParse(lengthText, out var length) &&
                length > 0)
            {
                if (length > MaximumBodyBytes)
                {
                    return null;
                }

                body = new byte[length];
                var bodyStart = headerEnd + 4;
                var already = Math.Min(length, (int)received.Length - bodyStart);
                if (already > 0)
                {
                    Buffer.BlockCopy(all, bodyStart, body, 0, already);
                }

                var offset = Math.Max(0, already);
                while (offset < length)
                {
                    var read = await stream.ReadAsync(body.AsMemory(offset, length - offset), cancellationToken)
                        .ConfigureAwait(false);
                    if (read == 0)
                    {
                        return null;
                    }

                    offset += read;
                }
            }

            var target = requestLine[1].Split('?', 2);
            return new LocalRequest
            {
                Method = requestLine[0].ToUpperInvariant(),
                Path = NormalizePath(target[0]),
                Query = ParseQuery(target.Length > 1 ? target[1] : string.Empty),
                Headers = headers,
                Body = body
            };
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException)
        {
            return null;
        }
    }

    private static int FindHeaderEnd(byte[] buffer, int length)
    {
        for (var index = 0; index + 3 < length; index++)
        {
            if (buffer[index] == '\r' && buffer[index + 1] == '\n' &&
                buffer[index + 2] == '\r' && buffer[index + 3] == '\n')
            {
                return index;
            }
        }

        return -1;
    }

    private static string NormalizePath(string path)
    {
        if (path.Length > 1 && path.EndsWith('/'))
        {
            path = path.TrimEnd('/');
        }

        return path.Length == 0 ? "/" : path;
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=');
            try
            {
                var name = Uri.UnescapeDataString((separator < 0 ? pair : pair[..separator]).Replace('+', ' '));
                var value = separator < 0
                    ? string.Empty
                    : Uri.UnescapeDataString(pair[(separator + 1)..].Replace('+', ' '));
                values[name] = value;
            }
            catch (UriFormatException)
            {
                // Skip a pair that is not valid percent-encoding.
            }
        }

        return values;
    }

    private static bool IsLocalHost(string? host)
    {
        if (string.IsNullOrEmpty(host))
        {
            return false;
        }

        var name = host.StartsWith('[')
            ? host[..(host.IndexOf(']') + 1)]
            : host.Split(':', 2)[0];
        return name is "127.0.0.1" or "localhost" or "[::1]";
    }

    private static async Task WriteResponseAsync(
        Stream stream,
        LocalResponse response,
        CancellationToken cancellationToken)
    {
        var statusText = response.Status switch
        {
            200 => "OK",
            302 => "Found",
            400 => "Bad Request",
            403 => "Forbidden",
            404 => "Not Found",
            405 => "Method Not Allowed",
            _ => "Error"
        };

        var builder = new StringBuilder()
            .Append("HTTP/1.1 ").Append(response.Status).Append(' ').Append(statusText).Append("\r\n")
            .Append("Content-Type: ").Append(response.ContentType).Append("\r\n")
            .Append("Content-Length: ").Append(response.Body.Length).Append("\r\n")
            .Append(response.Cacheable
                ? "Cache-Control: public, max-age=31536000, immutable\r\n"
                : "Cache-Control: no-store, no-cache, must-revalidate\r\n")
            .Append("X-Content-Type-Options: nosniff\r\n");
        if (response.Location is not null)
        {
            builder.Append("Location: ").Append(response.Location).Append("\r\n");
        }

        builder.Append("Connection: close\r\n\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(builder.ToString()), cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(response.Body, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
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
            catch (Exception)
            {
                // Expected on shutdown.
            }
        }

        Task[] activeClients;
        lock (_clientGate)
        {
            activeClients = [.. _activeClients];
        }

        try
        {
            await Task.WhenAll(activeClients).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Connections that did not end in time are abandoned with the process.
        }

        _cancellation.Dispose();
    }
}

// Streaming Chat Ranker hub client, in one file with no dependencies beyond .NET itself.
// Copy this file into your own project to connect a program to Streaming Chat Ranker.
// Protocol reference: docs/integration-guide.md

using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace StreamingChatRanker.Client;

public sealed class HubClientOptions
{
    /// <summary>Shown to the streamer in the approval window and in the connected apps list.</summary>
    public required string AppName { get; init; }

    public required string Developer { get; init; }
    public string Description { get; init; } = string.Empty;
    public string Website { get; init; } = string.Empty;

    /// <summary>Where the approval token is kept between runs. Keep it per Windows user.</summary>
    public required string TokenFile { get; init; }

    /// <summary>Any of "chat", "ranking", "status".</summary>
    public IReadOnlyList<string> Events { get; init; } = ["chat"];

    /// <summary>Streaming Chat Ranker listens on the first free port from here.</summary>
    public int FirstPort { get; init; } = 17891;

    public int PortCount { get; init; } = 10;
}

public enum HubClientState
{
    Disconnected,
    Connecting,
    WaitingForApproval,
    Connected,

    /// <summary>
    /// The streamer refused the request or did not answer it. The client stops here so the
    /// approval window does not keep coming back; call <see cref="HubClient.Retry"/> to ask again.
    /// </summary>
    Refused
}

public sealed record HubChat(
    string Platform,
    string UserId,
    string UserKey,
    string Nickname,
    string Text,
    DateTimeOffset Time,
    bool IsStreamer,
    bool IsModerator,
    bool Hidden,
    bool Counted,
    string Reason);

public sealed class HubRequestException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// Keeps a connection to Streaming Chat Ranker: finds it, asks for approval the first time,
/// signs in with the saved token afterwards, subscribes, and reconnects when the app restarts.
/// </summary>
public sealed class HubClient : IAsyncDisposable
{
    private readonly HubClientOptions _options;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly CancellationTokenSource _cancellation = new();
    private ClientWebSocket? _socket;
    private readonly SemaphoreSlim _retrySignal = new(0, 1);
    private Task? _runTask;
    private long _nextId;
    private volatile bool _refused;

    public HubClient(HubClientOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public event Action<HubChat>? Chat;
    public event Action<JsonElement>? Ranking;
    public event Action<JsonElement>? Status;
    public event Action<HubClientState, string>? StateChanged;

    public HubClientState State { get; private set; } = HubClientState.Disconnected;

    public void Start() => _runTask ??= Task.Run(() => RunAsync(_cancellation.Token));

    /// <summary>Asks for approval again after <see cref="HubClientState.Refused"/>. Does nothing otherwise.</summary>
    public void Retry()
    {
        if (!_refused)
        {
            return;
        }

        try
        {
            _retrySignal.Release();
        }
        catch (Exception exception) when (exception is SemaphoreFullException or ObjectDisposedException)
        {
            // Already asked to retry, or the client was stopped.
        }
    }

    /// <summary>Sends a request such as "ranking.get" and returns its "data".</summary>
    public async Task<JsonElement> RequestAsync(
        string type,
        IReadOnlyDictionary<string, object?>? fields = null,
        CancellationToken cancellationToken = default)
    {
        var socket = _socket;
        if (socket is null || socket.State != WebSocketState.Open)
        {
            throw new InvalidOperationException("Streaming Chat Ranker에 연결되어 있지 않습니다.");
        }

        return await RequestAsync(socket, type, fields, TimeSpan.FromSeconds(15), cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                SetState(HubClientState.Connecting, "Streaming Chat Ranker를 찾는 중입니다.");
                using var socket = await ConnectAsync(cancellationToken).ConfigureAwait(false);
                if (socket is null)
                {
                    SetState(HubClientState.Disconnected, "Streaming Chat Ranker가 실행 중이 아닙니다.");
                    await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                _socket = socket;
                var receiveTask = ReceiveLoopAsync(socket, cancellationToken);
                // If the connection drops while a request is waiting, end that wait right away.
                _ = receiveTask.ContinueWith(
                    _ =>
                    {
                        foreach (var waiting in _pending.Values)
                        {
                            waiting.TrySetCanceled();
                        }
                    },
                    TaskScheduler.Default);
                try
                {
                    await SignInAsync(socket, cancellationToken).ConfigureAwait(false);
                    await RequestAsync(
                        socket,
                        "subscribe",
                        new Dictionary<string, object?> { ["events"] = _options.Events },
                        TimeSpan.FromSeconds(15),
                        cancellationToken).ConfigureAwait(false);
                    SetState(HubClientState.Connected, "연결되었습니다.");
                    await receiveTask.ConfigureAwait(false);
                }
                finally
                {
                    _socket = null;
                    socket.Abort();
                    foreach (var waiting in _pending.Values)
                    {
                        waiting.TrySetCanceled();
                    }

                    _pending.Clear();
                }

                SetState(HubClientState.Disconnected, "연결이 끊어졌습니다. 다시 연결합니다.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (HubRequestException exception)
            {
                SetState(_refused ? HubClientState.Refused : HubClientState.Disconnected, exception.Message);
            }
            catch (Exception)
            {
                // Whatever went wrong, keep trying: the app this client lives in should not have to restart.
                SetState(HubClientState.Disconnected, "연결이 끊어졌습니다. 다시 연결합니다.");
            }

            try
            {
                if (_refused)
                {
                    // Asking again by itself would reopen the approval window every few seconds.
                    await _retrySignal.WaitAsync(cancellationToken).ConfigureAwait(false);
                    _refused = false;
                    continue;
                }

                await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Tries every port at once and keeps the lowest one that answers. One after another would take
    /// about two seconds per closed port on Windows before "not running" could be reported.
    /// </summary>
    private async Task<ClientWebSocket?> ConnectAsync(CancellationToken cancellationToken)
    {
        var attempts = Enumerable.Range(_options.FirstPort, Math.Max(1, _options.PortCount))
            .Select(port => TryConnectAsync(port, cancellationToken))
            .ToArray();
        var sockets = await Task.WhenAll(attempts).ConfigureAwait(false);

        ClientWebSocket? chosen = null;
        foreach (var socket in sockets)
        {
            if (socket is null)
            {
                continue;
            }

            if (chosen is null && !cancellationToken.IsCancellationRequested)
            {
                chosen = socket;
            }
            else
            {
                socket.Abort();
                socket.Dispose();
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return chosen;
    }

    private static async Task<ClientWebSocket?> TryConnectAsync(int port, CancellationToken cancellationToken)
    {
        var socket = new ClientWebSocket();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/hub"), timeout.Token).ConfigureAwait(false);
            return socket;
        }
        catch (Exception)
        {
            // Nothing there, or something that is not Streaming Chat Ranker.
            socket.Dispose();
            return null;
        }
    }

    private async Task SignInAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var token = ReadToken();
        if (token.Length > 0)
        {
            try
            {
                await RequestAsync(
                    socket,
                    "auth",
                    new Dictionary<string, object?> { ["token"] = token },
                    TimeSpan.FromSeconds(15),
                    cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (HubRequestException exception) when (exception.Code == "unauthorized")
            {
                // The streamer removed this app; ask again.
            }
        }

        SetState(HubClientState.WaitingForApproval, "Streaming Chat Ranker 창에서 연동을 허용해 주세요.");
        JsonElement result;
        try
        {
            result = await RequestAsync(
                socket,
                "auth.request",
                new Dictionary<string, object?>
                {
                    ["app"] = new Dictionary<string, object?>
                    {
                        ["name"] = _options.AppName,
                        ["developer"] = _options.Developer,
                        ["description"] = _options.Description,
                        ["website"] = _options.Website
                    }
                },
                TimeSpan.FromSeconds(150),
                cancellationToken).ConfigureAwait(false);
        }
        catch (HubRequestException exception) when (exception.Code is "denied" or "timeout")
        {
            _refused = true;
            throw;
        }

        var issued = result.TryGetProperty("token", out var value) ? value.GetString() ?? string.Empty : string.Empty;
        if (issued.Length == 0)
        {
            throw new HubRequestException("bad_response", "연동 토큰을 받지 못했습니다.");
        }

        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(_options.TokenFile));
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllText(_options.TokenFile, issued);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Connected for now; without the saved token the next start asks for approval again.
        }
    }

    private string ReadToken()
    {
        try
        {
            return File.Exists(_options.TokenFile) ? File.ReadAllText(_options.TokenFile).Trim() : string.Empty;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    private async Task<JsonElement> RequestAsync(
        ClientWebSocket socket,
        string type,
        IReadOnlyDictionary<string, object?>? fields,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var id = Interlocked.Increment(ref _nextId).ToString();
        var message = new Dictionary<string, object?> { ["id"] = id, ["type"] = type };
        if (fields is not null)
        {
            foreach (var (name, value) in fields)
            {
                message[name] = value;
            }
        }

        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = completion;
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(message);
            await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _sendGate.Release();
            }

            return await completion.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new HubRequestException("timeout", "응답이 오지 않았습니다.");
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
        {
            using var payload = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return;
                }

                payload.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            if (result.MessageType != WebSocketMessageType.Text)
            {
                continue;
            }

            try
            {
                using var document = JsonDocument.Parse(payload.GetBuffer().AsMemory(0, (int)payload.Length));
                Dispatch(document.RootElement);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // A message this client version does not understand, or a Chat/Ranking/Status
                // handler that threw: neither may end the connection.
            }
        }
    }

    private void Dispatch(JsonElement root)
    {
        var type = ReadString(root, "type");
        if (type == "result")
        {
            var id = root.TryGetProperty("id", out var idValue) && idValue.ValueKind == JsonValueKind.String
                ? idValue.GetString()
                : null;
            if (id is null || !_pending.TryGetValue(id, out var completion))
            {
                return;
            }

            if (root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
            {
                completion.TrySetResult(root.TryGetProperty("data", out var data) ? data.Clone() : default);
            }
            else
            {
                var error = root.TryGetProperty("error", out var value) ? value : default;
                completion.TrySetException(new HubRequestException(
                    ReadString(error, "code"),
                    ReadString(error, "message")));
            }

            return;
        }

        if (type != "event" || !root.TryGetProperty("data", out var eventData))
        {
            return;
        }

        switch (ReadString(root, "event"))
        {
            case "chat":
                Chat?.Invoke(new HubChat(
                    ReadString(eventData, "platform"),
                    ReadString(eventData, "userId"),
                    ReadString(eventData, "userKey"),
                    ReadString(eventData, "nickname"),
                    ReadString(eventData, "text"),
                    DateTimeOffset.FromUnixTimeMilliseconds(
                        eventData.TryGetProperty("time", out var time) && time.TryGetInt64(out var milliseconds)
                            ? milliseconds
                            : 0),
                    ReadBool(eventData, "isStreamer"),
                    ReadBool(eventData, "isModerator"),
                    ReadBool(eventData, "hidden"),
                    ReadBool(eventData, "counted"),
                    ReadString(eventData, "reason")));
                break;

            case "ranking":
                Ranking?.Invoke(eventData.Clone());
                break;

            case "status":
                Status?.Invoke(eventData.Clone());
                break;
        }
    }

    private void SetState(HubClientState state, string detail)
    {
        State = state;
        try
        {
            StateChanged?.Invoke(state, detail);
        }
        catch (Exception)
        {
            // A handler that throws must not stop the client.
        }
    }

    private static string ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static bool ReadBool(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.True;

    public async ValueTask DisposeAsync()
    {
        _cancellation.Cancel();
        _socket?.Abort();
        if (_runTask is not null)
        {
            try
            {
                await _runTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Stopping.
            }
        }

        State = HubClientState.Disconnected;
        _cancellation.Dispose();
        _sendGate.Dispose();
        _retrySignal.Dispose();
    }
}

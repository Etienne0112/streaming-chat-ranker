using System.Net.WebSockets;
using System.Text;

namespace StreamingChatRanker.Core.Platforms;

/// <summary>
/// Owns the start/stop lifecycle and the reconnect loop so each platform only writes
/// "connect once and read until the connection ends".
/// </summary>
public abstract class ChatSourceBase : IChatSource
{
    protected const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/135.0 Safari/537.36";

    private readonly object _gate = new();
    private readonly Queue<string> _recentSignatures = new();
    private readonly HashSet<string> _signatureSet = new(StringComparer.Ordinal);
    private CancellationTokenSource? _runCancellation;
    private Task? _runTask;
    private ConnectionStatus? _lastStatus;

    public abstract StreamPlatform Platform { get; }
    public abstract ConnectionMode Mode { get; }

    public event EventHandler<ConnectionStatus>? StatusChanged;
    public event EventHandler<ChatEvent>? ChatReceived;

    protected string? ChannelName { get; set; }

    public ConnectionStatus? LastStatus
    {
        get
        {
            lock (_gate)
            {
                return _lastStatus;
            }
        }
    }

    public async Task StartAsync(string target)
    {
        var normalized = NormalizeTarget(target ?? string.Empty);
        await StopCoreAsync(announce: false).ConfigureAwait(false);

        lock (_gate)
        {
            var cancellation = new CancellationTokenSource();
            _runCancellation = cancellation;
            _runTask = Task.Run(() => RunLoopAsync(normalized, cancellation.Token));
        }
    }

    public Task StopAsync() => StopCoreAsync(announce: true);

    /// <summary>Validate and normalize what the user typed. Throw ArgumentException with a Korean message.</summary>
    protected abstract string NormalizeTarget(string target);

    /// <summary>Connect and read chat until the connection ends. Returning means "reconnect".</summary>
    protected abstract Task ConnectOnceAsync(string target, CancellationToken cancellationToken);

    /// <summary>Called on stop so a blocked socket read ends right away.</summary>
    protected virtual void AbortConnection()
    {
    }

    protected virtual string StoppedDetail => "연결을 시작하면 채팅을 집계합니다.";

    private async Task RunLoopAsync(string target, CancellationToken cancellationToken)
    {
        var failures = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await ConnectOnceAsync(target, cancellationToken).ConfigureAwait(false);
                failures = 0;
                if (!cancellationToken.IsCancellationRequested)
                {
                    RaiseStatus(ConnectionState.Reconnecting, "재연결 중", "채팅 연결이 끝나서 다시 연결합니다.");
                    await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (LoginRequiredException exception)
            {
                RaiseStatus(ConnectionState.NeedsLogin, "로그인 필요", exception.Message);
                break;
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                failures++;
                var delaySeconds = Math.Min(30, 5 * failures);
                RaiseStatus(
                    ConnectionState.Reconnecting,
                    "재연결 중",
                    $"{ToFriendlyError(exception)} {delaySeconds}초 후 다시 시도합니다.");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private async Task StopCoreAsync(bool announce)
    {
        CancellationTokenSource? cancellation;
        Task? runningTask;
        lock (_gate)
        {
            cancellation = _runCancellation;
            runningTask = _runTask;
            _runCancellation = null;
            _runTask = null;
        }

        if (cancellation is null)
        {
            return;
        }

        cancellation.Cancel();
        try
        {
            AbortConnection();
        }
        catch (Exception)
        {
            // Aborting a half-open socket must never block stopping.
        }

        if (runningTask is not null)
        {
            try
            {
                await runningTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected while stopping.
            }
            catch (TimeoutException)
            {
                // The aborted socket no longer delivers messages.
            }
            catch (Exception)
            {
                // The loop already reported its own failure.
            }
        }

        cancellation.Dispose();
        if (announce)
        {
            RaiseStatus(ConnectionState.Stopped, "연결 안 함", StoppedDetail);
        }
    }

    protected void RaiseStatus(ConnectionState state, string summary, string detail)
    {
        var status = new ConnectionStatus(Platform, Mode, state, summary, detail, ChannelName);
        lock (_gate)
        {
            _lastStatus = status;
        }

        StatusChanged?.Invoke(this, status);
    }

    /// <summary>Raises the chat unless the same message was already delivered (reconnects replay recent chat).</summary>
    protected void RaiseChat(ChatEvent chat)
    {
        var signature = string.IsNullOrEmpty(chat.MessageId)
            ? $"{chat.UserId}\u001f{chat.SentAt.ToUnixTimeMilliseconds()}\u001f{chat.Text}"
            : "id\u001f" + chat.MessageId;
        lock (_gate)
        {
            if (!_signatureSet.Add(signature))
            {
                return;
            }

            _recentSignatures.Enqueue(signature);
            while (_recentSignatures.Count > 3_000)
            {
                _signatureSet.Remove(_recentSignatures.Dequeue());
            }
        }

        ChatReceived?.Invoke(this, chat);
    }

    protected virtual string ToFriendlyError(Exception exception) => exception switch
    {
        HttpRequestException => $"{PlatformInfo.DisplayName(Platform)} 서버 응답을 받지 못했습니다.",
        WebSocketException => "채팅 서버 연결이 끊겼습니다.",
        TaskCanceledException or TimeoutException => "서버 응답이 너무 늦습니다.",
        _ => exception.Message
    };

    protected static HttpClient CreateHttpClient(HttpMessageHandler? handler, bool browserLike)
    {
        var client = handler is null ? new HttpClient() : new HttpClient(handler, true);
        client.Timeout = TimeSpan.FromSeconds(15);
        if (browserLike)
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd(BrowserUserAgent);
        }
        else
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("StreamingChatRanker/2.0");
        }

        return client;
    }

    protected static Task SendTextAsync(WebSocket socket, string payload, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(payload);
        return socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken);
    }

    /// <summary>Reads one whole text message. Returns null when the socket closed.</summary>
    protected static async Task<string?> ReceiveTextAsync(
        WebSocket socket,
        byte[] buffer,
        CancellationToken cancellationToken)
    {
        while (socket.State == WebSocketState.Open)
        {
            using var payload = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return null;
                }

                payload.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            if (result.MessageType == WebSocketMessageType.Text)
            {
                return Encoding.UTF8.GetString(payload.GetBuffer(), 0, checked((int)payload.Length));
            }
        }

        return null;
    }

    public virtual async ValueTask DisposeAsync()
    {
        await StopCoreAsync(announce: false).ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }
}

using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using ChzzkChatRanker.Core.Models;

namespace ChzzkChatRanker.Core;

public sealed class ChzzkChatClient : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly HttpClient _httpClient;
    private readonly object _gate = new();
    private readonly Queue<string> _recentSignatures = new();
    private readonly HashSet<string> _signatureSet = new(StringComparer.Ordinal);
    private CancellationTokenSource? _runCancellation;
    private Task? _runTask;
    private ClientWebSocket? _webSocket;
    private string? _channelName;

    public ChzzkChatClient(HttpMessageHandler? handler = null)
    {
        _httpClient = handler is null ? new HttpClient() : new HttpClient(handler, true);
        _httpClient.Timeout = TimeSpan.FromSeconds(15);
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/135.0 Safari/537.36");
        _httpClient.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    public event EventHandler<ConnectionStatus>? StatusChanged;
    public event EventHandler<ChatMessage>? ChatReceived;

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _runTask is { IsCompleted: false };
            }
        }
    }

    public async Task StartAsync(string channelInput)
    {
        if (!ChannelInputParser.TryParse(channelInput, out var channelId))
        {
            throw new ArgumentException("올바른 치지직 채널 주소 또는 32자리 채널 ID를 입력해 주세요.", nameof(channelInput));
        }

        await StopAsync().ConfigureAwait(false);

        lock (_gate)
        {
            _runCancellation = new CancellationTokenSource();
            _runTask = RunAsync(channelId, _runCancellation.Token);
        }
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? cancellation;
        Task? runningTask;
        ClientWebSocket? socket;

        lock (_gate)
        {
            cancellation = _runCancellation;
            runningTask = _runTask;
            socket = _webSocket;
            _runCancellation = null;
            _runTask = null;
            _webSocket = null;
        }

        if (cancellation is null)
        {
            return;
        }

        cancellation.Cancel();
        socket?.Abort();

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
                // Abort above guarantees the socket no longer receives messages.
            }
        }

        socket?.Dispose();
        cancellation.Dispose();
        RaiseStatus(ConnectionState.Stopped, "연결 중지", "채널 주소를 입력하고 연결을 시작하세요.");
    }

    private async Task RunAsync(string channelId, CancellationToken cancellationToken)
    {
        RaiseStatus(ConnectionState.Connecting, "채널 확인 중", "치지직 채널 정보를 불러오고 있습니다.");

        try
        {
            _channelName = await GetChannelNameAsync(channelId, cancellationToken).ConfigureAwait(false);
        }
        catch when (!cancellationToken.IsCancellationRequested)
        {
            _channelName = null;
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var chatChannelId = await GetChatChannelIdAsync(channelId, cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(chatChannelId))
                {
                    RaiseStatus(
                        ConnectionState.WaitingForLive,
                        "방송 대기 중",
                        "방송이 시작되면 자동으로 채팅에 연결합니다.");
                    await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                RaiseStatus(ConnectionState.Connecting, "채팅 연결 중", "실시간 채팅 서버에 연결하고 있습니다.");
                var accessToken = await GetAccessTokenAsync(chatChannelId, cancellationToken).ConfigureAwait(false);
                await ListenAsync(chatChannelId, accessToken, cancellationToken).ConfigureAwait(false);

                if (!cancellationToken.IsCancellationRequested)
                {
                    RaiseStatus(ConnectionState.Reconnecting, "재연결 중", "채팅 연결이 종료되어 다시 연결합니다.");
                    await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                var detail = ToFriendlyError(exception);
                RaiseStatus(ConnectionState.Reconnecting, "재연결 중", detail);
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task ListenAsync(string chatChannelId, string accessToken, CancellationToken cancellationToken)
    {
        using var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        socket.Options.SetRequestHeader("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/135.0 Safari/537.36");

        lock (_gate)
        {
            _webSocket = socket;
        }

        var serverId = Math.Abs(chatChannelId.Sum(character => (int)character)) % 9 + 1;
        var websocketUri = new Uri($"wss://kr-ss{serverId}.chat.naver.com/chat");
        await socket.ConnectAsync(websocketUri, cancellationToken).ConfigureAwait(false);

        var connectPayload = JsonSerializer.Serialize(new
        {
            bdy = new
            {
                accTkn = accessToken,
                auth = "READ",
                devType = 2001,
                uid = (string?)null
            },
            cmd = 100,
            tid = 1,
            cid = chatChannelId,
            svcid = "game",
            ver = "2"
        }, JsonOptions);

        await SendTextAsync(socket, connectPayload, cancellationToken).ConfigureAwait(false);

        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var receiveTask = ReceiveLoopAsync(socket, linkedCancellation.Token);
        var pingTask = PingLoopAsync(socket, linkedCancellation.Token);

        try
        {
            await receiveTask.ConfigureAwait(false);
        }
        finally
        {
            linkedCancellation.Cancel();
            try
            {
                await pingTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected when the receive loop finishes.
            }

            lock (_gate)
            {
                if (ReferenceEquals(_webSocket, socket))
                {
                    _webSocket = null;
                }
            }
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

            var text = Encoding.UTF8.GetString(payload.GetBuffer(), 0, checked((int)payload.Length));
            var parsed = ChatProtocolParser.Parse(text);

            if (parsed.IsPing)
            {
                await SendTextAsync(socket, "{\"cmd\":10000,\"ver\":\"2\"}", cancellationToken)
                    .ConfigureAwait(false);
            }

            if (parsed.IsConnected)
            {
                RaiseStatus(ConnectionState.Connected, "실시간 집계 중", "새 채팅을 오늘 기록에 바로 반영합니다.");
            }

            foreach (var chat in parsed.Chats)
            {
                if (chat.IsRecent || IsDuplicate(chat))
                {
                    continue;
                }

                ChatReceived?.Invoke(this, chat);
            }
        }
    }

    private static async Task PingLoopAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
            if (socket.State == WebSocketState.Open)
            {
                await SendTextAsync(socket, "{\"cmd\":0,\"ver\":\"2\"}", cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    private bool IsDuplicate(ChatMessage chat)
    {
        var signature = $"{chat.UserIdHash}\u001f{chat.Timestamp}\u001f{chat.Message}";
        lock (_gate)
        {
            if (!_signatureSet.Add(signature))
            {
                return true;
            }

            _recentSignatures.Enqueue(signature);
            while (_recentSignatures.Count > 2_000)
            {
                _signatureSet.Remove(_recentSignatures.Dequeue());
            }

            return false;
        }
    }

    private async Task<string?> GetChatChannelIdAsync(string channelId, CancellationToken cancellationToken)
    {
        var url = $"https://api.chzzk.naver.com/polling/v2/channels/{channelId}/live-status";
        using var response = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var document = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (document is null || !document.RootElement.TryGetProperty("content", out var content))
        {
            return null;
        }

        if (!content.TryGetProperty("status", out var status) ||
            status.ValueKind != JsonValueKind.String ||
            !string.Equals(status.GetString(), "OPEN", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return content.TryGetProperty("chatChannelId", out var chatId) && chatId.ValueKind == JsonValueKind.String
            ? chatId.GetString()
            : null;
    }

    private async Task<string?> GetChannelNameAsync(string channelId, CancellationToken cancellationToken)
    {
        var url = $"https://api.chzzk.naver.com/service/v1/channels/{channelId}";
        using var response = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var document = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (document is null || !document.RootElement.TryGetProperty("content", out var content))
        {
            return null;
        }

        return content.TryGetProperty("channelName", out var name) && name.ValueKind == JsonValueKind.String
            ? name.GetString()
            : null;
    }

    private async Task<string> GetAccessTokenAsync(string chatChannelId, CancellationToken cancellationToken)
    {
        var url = "https://comm-api.game.naver.com/nng_main/v1/chats/access-token" +
                  $"?channelId={Uri.EscapeDataString(chatChannelId)}&chatType=STREAMING";
        using var response = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var document = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (document is null ||
            !document.RootElement.TryGetProperty("content", out var content) ||
            !content.TryGetProperty("accessToken", out var token) ||
            token.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(token.GetString()))
        {
            throw new InvalidOperationException("치지직 채팅 접속 토큰을 받지 못했습니다.");
        }

        return token.GetString()!;
    }

    private static Task SendTextAsync(
        ClientWebSocket socket,
        string payload,
        CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(payload);
        return socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken);
    }

    private void RaiseStatus(ConnectionState state, string summary, string detail)
    {
        StatusChanged?.Invoke(this, new ConnectionStatus(state, summary, detail, _channelName));
    }

    private static string ToFriendlyError(Exception exception)
    {
        return exception switch
        {
            HttpRequestException => "치지직 서버 응답을 받지 못했습니다. 5초 후 다시 시도합니다.",
            WebSocketException => "채팅 서버 연결이 끊겼습니다. 5초 후 다시 시도합니다.",
            _ => $"{exception.Message} 5초 후 다시 시도합니다."
        };
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _httpClient.Dispose();
    }
}

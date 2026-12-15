using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;

namespace StreamingChatRanker.Core.Platforms.Chzzk;

/// <summary>
/// Reads chat the way the CHZZK web page does. No login, but CHZZK can change these
/// private endpoints at any time.
/// </summary>
public sealed class ChzzkUnofficialSource : ChatSourceBase
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly HttpClient _httpClient;
    private readonly object _socketGate = new();
    private ClientWebSocket? _webSocket;

    public ChzzkUnofficialSource(HttpMessageHandler? handler = null)
    {
        _httpClient = CreateHttpClient(handler, browserLike: true);
        _httpClient.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    public override StreamPlatform Platform => StreamPlatform.Chzzk;
    public override ConnectionMode Mode => ConnectionMode.Unofficial;

    protected override string NormalizeTarget(string target)
    {
        if (!ChzzkChannelInput.TryParse(target, out var channelId))
        {
            throw new ArgumentException("치지직 채널 주소나 32자리 채널 ID를 입력해 주세요.", nameof(target));
        }

        return channelId;
    }

    protected override void AbortConnection()
    {
        lock (_socketGate)
        {
            _webSocket?.Abort();
        }
    }

    protected override async Task ConnectOnceAsync(string channelId, CancellationToken cancellationToken)
    {
        if (ChannelName is null)
        {
            RaiseStatus(ConnectionState.Connecting, "채널 확인 중", "치지직 채널 정보를 불러오고 있습니다.");
            try
            {
                ChannelName = await GetChannelNameAsync(channelId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                ChannelName = null;
            }
        }

        string? chatChannelId;
        while (true)
        {
            chatChannelId = await GetChatChannelIdAsync(channelId, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(chatChannelId))
            {
                break;
            }

            RaiseStatus(
                ConnectionState.WaitingForLive,
                "방송 대기 중",
                "방송이 시작되면 자동으로 채팅에 연결합니다.");
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        }

        RaiseStatus(ConnectionState.Connecting, "채팅 연결 중", "실시간 채팅 서버에 연결하고 있습니다.");
        var accessToken = await GetAccessTokenAsync(chatChannelId, cancellationToken).ConfigureAwait(false);
        await ListenAsync(chatChannelId, accessToken, cancellationToken).ConfigureAwait(false);
    }

    private async Task ListenAsync(string chatChannelId, string accessToken, CancellationToken cancellationToken)
    {
        using var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        socket.Options.SetRequestHeader("User-Agent", BrowserUserAgent);

        lock (_socketGate)
        {
            _webSocket = socket;
        }

        try
        {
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
            var pingTask = PingLoopAsync(socket, linkedCancellation.Token);
            try
            {
                await ReceiveLoopAsync(socket, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                linkedCancellation.Cancel();
                try
                {
                    await pingTask.ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // The ping loop ends with the connection.
                }
            }
        }
        finally
        {
            lock (_socketGate)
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
        while (!cancellationToken.IsCancellationRequested)
        {
            var text = await ReceiveTextAsync(socket, buffer, cancellationToken).ConfigureAwait(false);
            if (text is null)
            {
                return;
            }

            var parsed = ChzzkProtocolParser.Parse(text);
            if (parsed.IsPing)
            {
                await SendTextAsync(socket, "{\"cmd\":10000,\"ver\":\"2\"}", cancellationToken)
                    .ConfigureAwait(false);
            }

            if (parsed.IsConnected)
            {
                RaiseStatus(ConnectionState.Connected, "실시간 집계 중", "새 채팅을 바로 반영합니다.");
            }

            foreach (var chat in parsed.Chats)
            {
                if (chat.IsRecent)
                {
                    continue;
                }

                RaiseChat(chat.ToChatEvent());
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
                await SendTextAsync(socket, "{\"cmd\":0,\"ver\":\"2\"}", cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<string?> GetChatChannelIdAsync(string channelId, CancellationToken cancellationToken)
    {
        var url = $"https://api.chzzk.naver.com/polling/v2/channels/{channelId}/live-status";
        using var response = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var document = await response.Content
            .ReadFromJsonAsync<JsonDocument>(cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (document is null ||
            !document.RootElement.TryGetProperty("content", out var content) ||
            content.ValueKind != JsonValueKind.Object)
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
        using var document = await response.Content
            .ReadFromJsonAsync<JsonDocument>(cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (document is null ||
            !document.RootElement.TryGetProperty("content", out var content) ||
            content.ValueKind != JsonValueKind.Object)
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
        using var document = await response.Content
            .ReadFromJsonAsync<JsonDocument>(cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (document is null ||
            !document.RootElement.TryGetProperty("content", out var content) ||
            content.ValueKind != JsonValueKind.Object ||
            !content.TryGetProperty("accessToken", out var token) ||
            token.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(token.GetString()))
        {
            throw new InvalidOperationException("치지직 채팅 접속 토큰을 받지 못했습니다.");
        }

        return token.GetString()!;
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync().ConfigureAwait(false);
        _httpClient.Dispose();
    }
}

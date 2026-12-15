using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using StreamingChatRanker.Core.Auth;

namespace StreamingChatRanker.Core.Platforms.Twitch;

public sealed record TwitchDeviceCode(
    string DeviceCode,
    string UserCode,
    string VerificationUri,
    int IntervalSeconds,
    int ExpiresInSeconds);

/// <summary>
/// Twitch login with the device code flow: the app shows a short code, the streamer approves it
/// on twitch.tv. A public client needs no secret, so no server is involved.
/// </summary>
public sealed class TwitchAuth(OfficialApiConfig config, HttpClient httpClient)
{
    public const string Scopes = "user:read:chat";

    public async Task<TwitchDeviceCode> StartDeviceFlowAsync(CancellationToken cancellationToken)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = config.TwitchClientId,
            ["scopes"] = Scopes
        });
        using var response = await httpClient
            .PostAsync("https://id.twitch.tv/oauth2/device", content, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var document = await response.Content
            .ReadFromJsonAsync<JsonDocument>(cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var root = document!.RootElement;
        return new TwitchDeviceCode(
            TwitchJson.ReadString(root, "device_code"),
            TwitchJson.ReadString(root, "user_code"),
            TwitchJson.ReadString(root, "verification_uri"),
            Math.Max(1, TwitchJson.ReadInt(root, "interval", 5)),
            Math.Max(60, TwitchJson.ReadInt(root, "expires_in", 1_800)));
    }

    /// <summary>Waits until the streamer approves the code. Returns null when the code expired.</summary>
    public async Task<OAuthToken?> WaitForApprovalAsync(TwitchDeviceCode code, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(code.ExpiresInSeconds);
        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(code.IntervalSeconds), cancellationToken).ConfigureAwait(false);
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = config.TwitchClientId,
                ["scopes"] = Scopes,
                ["device_code"] = code.DeviceCode,
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code"
            });
            using var response = await httpClient
                .PostAsync("https://id.twitch.tv/oauth2/token", content, cancellationToken)
                .ConfigureAwait(false);
            using var document = await response.Content
                .ReadFromJsonAsync<JsonDocument>(cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var root = document!.RootElement;
            if (response.IsSuccessStatusCode)
            {
                var token = ReadToken(root);
                return await CompleteAsync(token, cancellationToken).ConfigureAwait(false);
            }

            var message = TwitchJson.ReadString(root, "message");
            if (message is not ("authorization_pending" or "slow_down"))
            {
                return null;
            }
        }

        return null;
    }

    public async Task<OAuthToken> RefreshAsync(OAuthToken token, CancellationToken cancellationToken)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = config.TwitchClientId,
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = token.RefreshToken
        });
        using var response = await httpClient
            .PostAsync("https://id.twitch.tv/oauth2/token", content, cancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
        {
            throw new LoginRequiredException("트위치 로그인 기한이 지났어요. 다시 로그인해 주세요.");
        }

        response.EnsureSuccessStatusCode();
        using var document = await response.Content
            .ReadFromJsonAsync<JsonDocument>(cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return ReadToken(document!.RootElement) with { UserId = token.UserId, UserName = token.UserName };
    }

    /// <summary>Fills in who the token belongs to. Throws when Twitch no longer accepts it.</summary>
    public async Task<OAuthToken> CompleteAsync(OAuthToken token, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://id.twitch.tv/oauth2/validate");
        request.Headers.Authorization = new AuthenticationHeaderValue("OAuth", token.AccessToken);
        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new LoginRequiredException("트위치 로그인 기한이 지났어요. 다시 로그인해 주세요.");
        }

        response.EnsureSuccessStatusCode();
        using var document = await response.Content
            .ReadFromJsonAsync<JsonDocument>(cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var root = document!.RootElement;
        return token with
        {
            UserId = TwitchJson.ReadString(root, "user_id"),
            UserName = TwitchJson.ReadString(root, "login")
        };
    }

    private static OAuthToken ReadToken(JsonElement root) => new(
        TwitchJson.ReadString(root, "access_token"),
        TwitchJson.ReadString(root, "refresh_token"),
        DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, TwitchJson.ReadInt(root, "expires_in", 14_400))));
}

/// <summary>Reads the streamer's own chat through Twitch EventSub with their login.</summary>
public sealed class TwitchEventSubSource : ChatSourceBase
{
    private readonly OfficialApiConfig _config;
    private readonly TokenStore _tokens;
    private readonly HttpClient _httpClient;
    private readonly TwitchAuth _auth;
    private readonly object _socketGate = new();
    private ClientWebSocket? _webSocket;

    public TwitchEventSubSource(OfficialApiConfig config, TokenStore tokens, HttpMessageHandler? handler = null)
    {
        _config = config;
        _tokens = tokens;
        _httpClient = CreateHttpClient(handler, browserLike: false);
        _auth = new TwitchAuth(config, _httpClient);
    }

    public override StreamPlatform Platform => StreamPlatform.Twitch;
    public override ConnectionMode Mode => ConnectionMode.Official;

    protected override string NormalizeTarget(string target) => string.Empty;

    protected override void AbortConnection()
    {
        lock (_socketGate)
        {
            _webSocket?.Abort();
        }
    }

    protected override async Task ConnectOnceAsync(string target, CancellationToken cancellationToken)
    {
        RaiseStatus(ConnectionState.Connecting, "로그인 확인 중", "트위치 로그인 정보를 확인하는 중이에요.");
        var token = await EnsureTokenAsync(cancellationToken).ConfigureAwait(false);
        ChannelName = token.UserName;

        RaiseStatus(ConnectionState.Connecting, "채팅 연결 중", "트위치 이벤트 서버에 연결하는 중이에요.");
        using var socket = new ClientWebSocket();
        lock (_socketGate)
        {
            _webSocket = socket;
        }

        try
        {
            await socket.ConnectAsync(
                new Uri("wss://eventsub.wss.twitch.tv/ws?keepalive_timeout_seconds=30"),
                cancellationToken).ConfigureAwait(false);

            var buffer = new byte[32 * 1024];
            while (!cancellationToken.IsCancellationRequested)
            {
                // Twitch promises a message or keepalive within the timeout; silence means a dead link.
                using var silence = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                silence.CancelAfter(TimeSpan.FromSeconds(50));
                string? text;
                try
                {
                    text = await ReceiveTextAsync(socket, buffer, silence.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                if (text is null)
                {
                    return;
                }

                var message = TwitchEventSubMessage.Parse(text);
                switch (message.Type)
                {
                    case "session_welcome":
                        await SubscribeAsync(message.SessionId, token, cancellationToken).ConfigureAwait(false);
                        RaiseStatus(ConnectionState.Connected, "실시간 집계 중", "채팅이 오는 대로 세고 있어요.");
                        break;

                    case "notification" when message.Chat is not null:
                        RaiseChat(message.Chat);
                        break;

                    case "session_reconnect":
                    case "revocation":
                        return;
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

    private async Task SubscribeAsync(string sessionId, OAuthToken token, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "https://api.twitch.tv/helix/eventsub/subscriptions");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
        request.Headers.Add("Client-Id", _config.TwitchClientId);
        request.Content = JsonContent.Create(new
        {
            type = "channel.chat.message",
            version = "1",
            condition = new { broadcaster_user_id = token.UserId, user_id = token.UserId },
            transport = new { method = "websocket", session_id = sessionId }
        });

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            _tokens.Remove(StreamPlatform.Twitch);
            throw new LoginRequiredException("트위치 채팅을 읽을 권한이 없어요. 다시 로그인해 주세요.");
        }

        response.EnsureSuccessStatusCode();
    }

    private async Task<OAuthToken> EnsureTokenAsync(CancellationToken cancellationToken)
    {
        var token = _tokens.Get(StreamPlatform.Twitch)
                    ?? throw new LoginRequiredException("트위치 로그인이 필요해요.");
        try
        {
            if (token.ExpiresAt - DateTimeOffset.UtcNow < TimeSpan.FromMinutes(10))
            {
                token = await _auth.RefreshAsync(token, cancellationToken).ConfigureAwait(false);
            }

            token = await _auth.CompleteAsync(token, cancellationToken).ConfigureAwait(false);
        }
        catch (LoginRequiredException) when (token.RefreshToken.Length > 0)
        {
            try
            {
                token = await _auth.RefreshAsync(token, cancellationToken).ConfigureAwait(false);
                token = await _auth.CompleteAsync(token, cancellationToken).ConfigureAwait(false);
            }
            catch (LoginRequiredException)
            {
                _tokens.Remove(StreamPlatform.Twitch);
                throw;
            }
        }

        _tokens.Set(StreamPlatform.Twitch, token);
        return token;
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync().ConfigureAwait(false);
        _httpClient.Dispose();
    }
}

public sealed record TwitchEventSubMessage(string Type, string SessionId, ChatEvent? Chat)
{
    public static TwitchEventSubMessage Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var metadata = root.TryGetProperty("metadata", out var meta) ? meta : default;
            var payload = root.TryGetProperty("payload", out var body) ? body : default;
            var type = TwitchJson.ReadString(metadata, "message_type");

            if (type is "session_welcome" or "session_reconnect")
            {
                var session = payload.ValueKind == JsonValueKind.Object &&
                              payload.TryGetProperty("session", out var value)
                    ? value
                    : default;
                return new TwitchEventSubMessage(type, TwitchJson.ReadString(session, "id"), null);
            }

            if (type != "notification" ||
                TwitchJson.ReadString(metadata, "subscription_type") != "channel.chat.message" ||
                payload.ValueKind != JsonValueKind.Object ||
                !payload.TryGetProperty("event", out var chatEvent))
            {
                return new TwitchEventSubMessage(type, string.Empty, null);
            }

            var userId = TwitchJson.ReadString(chatEvent, "chatter_user_id");
            var nickname = TwitchJson.ReadString(chatEvent, "chatter_user_name");
            if (nickname.Length == 0)
            {
                nickname = TwitchJson.ReadString(chatEvent, "chatter_user_login");
            }

            if (userId.Length == 0 || nickname.Length == 0)
            {
                return new TwitchEventSubMessage(type, string.Empty, null);
            }

            var text = chatEvent.TryGetProperty("message", out var message)
                ? TwitchJson.ReadString(message, "text")
                : string.Empty;
            var isStreamer = false;
            var isModerator = false;
            if (chatEvent.TryGetProperty("badges", out var badges) && badges.ValueKind == JsonValueKind.Array)
            {
                foreach (var badge in badges.EnumerateArray())
                {
                    var set = TwitchJson.ReadString(badge, "set_id");
                    isStreamer |= set == "broadcaster";
                    isModerator |= set == "moderator";
                }
            }

            var sentAt = DateTimeOffset.TryParse(
                TwitchJson.ReadString(metadata, "message_timestamp"),
                out var parsed)
                ? parsed
                : DateTimeOffset.UtcNow;
            var messageId = TwitchJson.ReadString(chatEvent, "message_id");
            var chat = new ChatEvent(
                StreamPlatform.Twitch,
                userId,
                nickname,
                text,
                sentAt,
                isStreamer,
                isModerator,
                MessageId: messageId.Length > 0 ? messageId : null);
            return new TwitchEventSubMessage(type, string.Empty, chat);
        }
        catch (JsonException)
        {
            return new TwitchEventSubMessage(string.Empty, string.Empty, null);
        }
    }
}

internal static class TwitchJson
{
    public static string ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString() ?? string.Empty,
                JsonValueKind.Number => value.GetRawText(),
                _ => string.Empty
            }
            : string.Empty;

    public static int ReadInt(JsonElement element, string name, int fallback) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out var number)
            ? number
            : fallback;
}

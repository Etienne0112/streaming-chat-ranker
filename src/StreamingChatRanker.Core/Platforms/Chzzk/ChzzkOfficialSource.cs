using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using StreamingChatRanker.Core.Auth;

namespace StreamingChatRanker.Core.Platforms.Chzzk;

/// <summary>
/// Login and token calls for the CHZZK Open API. The client secret is never in the app:
/// the relay adds it when exchanging or refreshing a token.
/// </summary>
public sealed class ChzzkOfficialAuth(OfficialApiConfig config, HttpClient httpClient)
{
    public const string OpenApiBase = "https://openapi.chzzk.naver.com";

    /// <summary>The address registered as "로그인 리디렉션 URL" in the CHZZK developer center.</summary>
    public string RedirectUri => config.RelayBase + "/chzzk/callback";

    /// <summary>
    /// The relay sends the browser back to this app, so the state carries the local port.
    /// </summary>
    public static string CreateState(int localPort) =>
        $"{localPort}.{Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant()}";

    public string BuildLoginUrl(string state) =>
        "https://chzzk.naver.com/account-interlock" +
        $"?clientId={Uri.EscapeDataString(config.ChzzkClientId)}" +
        $"&redirectUri={Uri.EscapeDataString(RedirectUri)}" +
        $"&state={Uri.EscapeDataString(state)}";

    public Task<OAuthToken> ExchangeCodeAsync(string code, string state, CancellationToken cancellationToken) =>
        PostRelayAsync("/chzzk/token", new { code, state }, cancellationToken);

    public Task<OAuthToken> RefreshAsync(string refreshToken, CancellationToken cancellationToken) =>
        PostRelayAsync("/chzzk/refresh", new { refreshToken }, cancellationToken);

    public async Task RevokeAsync(string accessToken, CancellationToken cancellationToken)
    {
        using var response = await httpClient
            .PostAsJsonAsync(config.RelayBase + "/chzzk/revoke", new { token = accessToken }, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<OAuthToken> PostRelayAsync(string path, object body, CancellationToken cancellationToken)
    {
        using var response = await httpClient
            .PostAsJsonAsync(config.RelayBase + path, body, cancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
        {
            throw new LoginRequiredException("치지직 로그인이 만료되었습니다. 다시 로그인해 주세요.");
        }

        response.EnsureSuccessStatusCode();
        using var document = await response.Content
            .ReadFromJsonAsync<JsonDocument>(cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var content = ChzzkOpenApi.Content(document);
        var accessToken = ChzzkOpenApi.ReadString(content, "accessToken");
        var refreshToken = ChzzkOpenApi.ReadString(content, "refreshToken");
        if (accessToken.Length == 0)
        {
            throw new LoginRequiredException("치지직 로그인 정보를 받지 못했습니다. 다시 로그인해 주세요.");
        }

        var expiresIn = int.TryParse(ChzzkOpenApi.ReadString(content, "expiresIn"), out var seconds) && seconds > 0
            ? seconds
            : 86_400;
        return new OAuthToken(accessToken, refreshToken, DateTimeOffset.UtcNow.AddSeconds(expiresIn));
    }
}

/// <summary>Reads chat through the CHZZK Open API session with the streamer's own login.</summary>
public sealed class ChzzkOfficialSource : ChatSourceBase
{
    private readonly TokenStore _tokens;
    private readonly HttpClient _httpClient;
    private readonly ChzzkOfficialAuth _auth;
    private readonly object _socketGate = new();
    private ClientWebSocket? _webSocket;

    public ChzzkOfficialSource(OfficialApiConfig config, TokenStore tokens, HttpMessageHandler? handler = null)
    {
        _tokens = tokens;
        _httpClient = CreateHttpClient(handler, browserLike: false);
        _auth = new ChzzkOfficialAuth(config, _httpClient);
    }

    public override StreamPlatform Platform => StreamPlatform.Chzzk;
    public override ConnectionMode Mode => ConnectionMode.Official;

    /// <summary>The logged-in account decides the channel, so there is nothing to type.</summary>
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
        RaiseStatus(ConnectionState.Connecting, "로그인 확인 중", "치지직 로그인 정보를 확인하고 있습니다.");
        var token = await EnsureTokenAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            using var me = await GetAsync("/open/v1/users/me", token, cancellationToken).ConfigureAwait(false);
            var content = ChzzkOpenApi.Content(me);
            var channelName = ChzzkOpenApi.ReadString(content, "channelName");
            if (channelName.Length > 0)
            {
                ChannelName = channelName;
            }
        }
        catch (HttpRequestException)
        {
            // The channel name is cosmetic; the chat scope alone is enough to continue.
        }

        using var session = await GetAsync("/open/v1/sessions/auth", token, cancellationToken).ConfigureAwait(false);
        var sessionUrl = ChzzkOpenApi.ReadString(ChzzkOpenApi.Content(session), "url");
        if (!SocketIoV2.TryBuildWebSocketUri(sessionUrl, out var socketUri))
        {
            throw new InvalidOperationException("치지직 세션 주소를 받지 못했습니다.");
        }

        RaiseStatus(ConnectionState.Connecting, "채팅 연결 중", "치지직 세션에 연결하고 있습니다.");
        using var socket = new ClientWebSocket();
        lock (_socketGate)
        {
            _webSocket = socket;
        }

        try
        {
            await socket.ConnectAsync(socketUri, cancellationToken).ConfigureAwait(false);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task? pingTask = null;
            try
            {
                var buffer = new byte[16 * 1024];
                while (!cancellationToken.IsCancellationRequested)
                {
                    var text = await ReceiveTextAsync(socket, buffer, cancellationToken).ConfigureAwait(false);
                    if (text is null)
                    {
                        return;
                    }

                    var packet = SocketIoV2.Parse(text);
                    switch (packet.Kind)
                    {
                        case SocketIoPacketKind.Open:
                            pingTask ??= PingLoopAsync(socket, packet.PingIntervalMilliseconds, linked.Token);
                            break;

                        case SocketIoPacketKind.Disconnect:
                            return;

                        case SocketIoPacketKind.Event when packet.EventName == "SYSTEM":
                            if (await HandleSystemAsync(packet.Payload, token, cancellationToken)
                                    .ConfigureAwait(false))
                            {
                                return;
                            }

                            break;

                        case SocketIoPacketKind.Event when packet.EventName == "CHAT":
                            var chat = ChzzkOpenApi.ToChatEvent(packet.Payload);
                            if (chat is not null)
                            {
                                RaiseChat(chat);
                            }

                            break;
                    }
                }
            }
            finally
            {
                linked.Cancel();
                if (pingTask is not null)
                {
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

    /// <summary>Returns true when the connection should be dropped and rebuilt.</summary>
    private async Task<bool> HandleSystemAsync(
        JsonElement payload,
        OAuthToken token,
        CancellationToken cancellationToken)
    {
        var type = ChzzkOpenApi.ReadString(payload, "type");
        var data = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("data", out var inner)
            ? inner
            : default;

        switch (type)
        {
            case "connected":
                var sessionKey = ChzzkOpenApi.ReadString(data, "sessionKey");
                if (sessionKey.Length == 0)
                {
                    return true;
                }

                using (var request = new HttpRequestMessage(
                           HttpMethod.Post,
                           ChzzkOfficialAuth.OpenApiBase +
                           "/open/v1/sessions/events/subscribe/chat?sessionKey=" +
                           Uri.EscapeDataString(sessionKey)))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
                    using var response = await _httpClient.SendAsync(request, cancellationToken)
                        .ConfigureAwait(false);
                    if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    {
                        throw new LoginRequiredException(
                            "치지직 채팅 읽기 권한이 없습니다. 다시 로그인하고 권한을 허용해 주세요.");
                    }

                    response.EnsureSuccessStatusCode();
                }

                return false;

            case "subscribed":
                RaiseStatus(ConnectionState.Connected, "실시간 집계 중", "새 채팅을 바로 반영합니다.");
                return false;

            case "revoked":
                _tokens.Remove(StreamPlatform.Chzzk);
                throw new LoginRequiredException("치지직에서 연결 권한이 해제되었습니다. 다시 로그인해 주세요.");

            default:
                return false;
        }
    }

    private async Task<OAuthToken> EnsureTokenAsync(CancellationToken cancellationToken)
    {
        var token = _tokens.Get(StreamPlatform.Chzzk)
                    ?? throw new LoginRequiredException("치지직 로그인이 필요합니다.");
        if (token.ExpiresAt - DateTimeOffset.UtcNow > TimeSpan.FromMinutes(10))
        {
            return token;
        }

        if (token.RefreshToken.Length == 0)
        {
            _tokens.Remove(StreamPlatform.Chzzk);
            throw new LoginRequiredException("치지직 로그인이 만료되었습니다. 다시 로그인해 주세요.");
        }

        try
        {
            var refreshed = await _auth.RefreshAsync(token.RefreshToken, cancellationToken).ConfigureAwait(false);
            refreshed = refreshed with { UserId = token.UserId, UserName = token.UserName };
            _tokens.Set(StreamPlatform.Chzzk, refreshed);
            return refreshed;
        }
        catch (LoginRequiredException)
        {
            _tokens.Remove(StreamPlatform.Chzzk);
            throw;
        }
    }

    private async Task<JsonDocument?> GetAsync(string path, OAuthToken token, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ChzzkOfficialAuth.OpenApiBase + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            _tokens.Remove(StreamPlatform.Chzzk);
            throw new LoginRequiredException("치지직 로그인이 만료되었습니다. 다시 로그인해 주세요.");
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task PingLoopAsync(WebSocket socket, int intervalMilliseconds, CancellationToken cancellationToken)
    {
        var interval = TimeSpan.FromMilliseconds(Math.Clamp(intervalMilliseconds, 5_000, 60_000));
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
            if (socket.State == WebSocketState.Open)
            {
                await SendTextAsync(socket, "2", cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync().ConfigureAwait(false);
        _httpClient.Dispose();
    }
}

public static class ChzzkOpenApi
{
    /// <summary>Open API answers are wrapped as { code, message, content }.</summary>
    public static JsonElement Content(JsonDocument? document)
    {
        if (document is null)
        {
            return default;
        }

        var root = document.RootElement;
        return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("content", out var content)
            ? content
            : root;
    }

    public static string ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString() ?? string.Empty,
                JsonValueKind.Number => value.GetRawText(),
                _ => string.Empty
            }
            : string.Empty;

    public static ChatEvent? ToChatEvent(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var userId = ReadString(payload, "senderChannelId");
        var nickname = payload.TryGetProperty("profile", out var profile)
            ? ReadString(profile, "nickname")
            : string.Empty;
        if (nickname.Length == 0)
        {
            return null;
        }

        if (userId.Length == 0)
        {
            userId = "nickname:" + nickname;
        }

        var role = ReadString(payload, "userRoleCode");
        var sentAt = long.TryParse(ReadString(payload, "messageTime"), out var milliseconds) && milliseconds > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds)
            : DateTimeOffset.UtcNow;

        return new ChatEvent(
            StreamPlatform.Chzzk,
            userId,
            nickname,
            ReadString(payload, "content"),
            sentAt,
            IsStreamer: role == "streamer",
            IsModerator: role is "streaming_channel_manager" or "streaming_chat_manager");
    }
}

public enum SocketIoPacketKind
{
    Other,
    Open,
    Connect,
    Disconnect,
    Event
}

public readonly record struct SocketIoPacket(
    SocketIoPacketKind Kind,
    string EventName,
    JsonElement Payload,
    int PingIntervalMilliseconds);

/// <summary>
/// The small part of Socket.IO v2 (Engine.IO v3) that the CHZZK session uses.
/// CHZZK supports socket.io-client 1.0.0 to 2.0.3 only, which no current .NET library speaks.
/// </summary>
public static class SocketIoV2
{
    public static bool TryBuildWebSocketUri(string sessionUrl, out Uri uri)
    {
        uri = null!;
        if (!Uri.TryCreate(sessionUrl, UriKind.Absolute, out var source))
        {
            return false;
        }

        var builder = new UriBuilder(source)
        {
            Scheme = source.Scheme == Uri.UriSchemeHttp ? "ws" : "wss",
            Path = "/socket.io/"
        };
        var query = source.Query.TrimStart('?');
        builder.Query = (query.Length > 0 ? query + "&" : string.Empty) + "EIO=3&transport=websocket";
        uri = builder.Uri;
        return true;
    }

    public static SocketIoPacket Parse(string text)
    {
        var none = new SocketIoPacket(SocketIoPacketKind.Other, string.Empty, default, 0);
        if (string.IsNullOrEmpty(text))
        {
            return none;
        }

        try
        {
            if (text[0] == '0')
            {
                using var open = JsonDocument.Parse(text[1..]);
                var interval = open.RootElement.TryGetProperty("pingInterval", out var value) &&
                               value.TryGetInt32(out var parsed)
                    ? parsed
                    : 25_000;
                return new SocketIoPacket(SocketIoPacketKind.Open, string.Empty, default, interval);
            }

            if (text.StartsWith("40", StringComparison.Ordinal))
            {
                return none with { Kind = SocketIoPacketKind.Connect };
            }

            if (text.StartsWith("41", StringComparison.Ordinal) || text == "1")
            {
                return none with { Kind = SocketIoPacketKind.Disconnect };
            }

            if (!text.StartsWith("42", StringComparison.Ordinal))
            {
                return none;
            }

            var start = text.IndexOf('[');
            if (start < 0)
            {
                return none;
            }

            using var document = JsonDocument.Parse(text[start..]);
            var array = document.RootElement;
            if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() == 0)
            {
                return none;
            }

            var name = array[0].GetString() ?? string.Empty;
            JsonElement payload = default;
            if (array.GetArrayLength() > 1)
            {
                var raw = array[1];
                // CHZZK sends the body as a JSON string; accept a plain object as well.
                if (raw.ValueKind == JsonValueKind.String)
                {
                    using var inner = JsonDocument.Parse(raw.GetString() ?? "null");
                    payload = inner.RootElement.Clone();
                }
                else
                {
                    payload = raw.Clone();
                }
            }

            return new SocketIoPacket(SocketIoPacketKind.Event, name, payload, 0);
        }
        catch (JsonException)
        {
            return none;
        }
    }
}

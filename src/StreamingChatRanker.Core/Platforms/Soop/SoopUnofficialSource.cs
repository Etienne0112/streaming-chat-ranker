using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace StreamingChatRanker.Core.Platforms.Soop;

/// <summary>
/// Reads SOOP chat the way the SOOP web player does. No login, but SOOP can change this
/// private protocol at any time, and login-only broadcasts (19+, password) cannot be read.
/// </summary>
public sealed partial class SoopUnofficialSource : ChatSourceBase
{
    private readonly HttpClient _httpClient;
    private readonly object _socketGate = new();
    private ClientWebSocket? _webSocket;

    public SoopUnofficialSource(HttpMessageHandler? handler = null)
    {
        _httpClient = CreateHttpClient(handler, browserLike: true);
    }

    public override StreamPlatform Platform => StreamPlatform.Soop;
    public override ConnectionMode Mode => ConnectionMode.Unofficial;

    [GeneratedRegex(
        @"^(?:https?://)?(?:[a-z0-9-]+\.)?(?:sooplive\.co\.kr|sooplive\.com|afreecatv\.com)/(?:station/)?(?<id>[A-Za-z0-9]{3,20})(?:[/?#].*)?$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex UrlRegex();

    [GeneratedRegex("^[A-Za-z0-9]{3,20}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdRegex();

    public static bool TryParseStreamer(string? input, out string streamerId)
    {
        streamerId = string.Empty;
        var text = (input ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return false;
        }

        var match = UrlRegex().Match(text);
        if (match.Success)
        {
            streamerId = match.Groups["id"].Value.ToLowerInvariant();
            return streamerId != "station";
        }

        if (IdRegex().IsMatch(text))
        {
            streamerId = text.ToLowerInvariant();
            return true;
        }

        return false;
    }

    protected override string NormalizeTarget(string target)
    {
        if (!TryParseStreamer(target, out var streamerId))
        {
            throw new ArgumentException("SOOP 방송국 주소나 스트리머 아이디를 입력해 주세요.", nameof(target));
        }

        return streamerId;
    }

    protected override void AbortConnection()
    {
        lock (_socketGate)
        {
            _webSocket?.Abort();
        }
    }

    protected override async Task ConnectOnceAsync(string streamerId, CancellationToken cancellationToken)
    {
        RaiseStatus(ConnectionState.Connecting, "방송 확인 중", "SOOP 방송 정보를 불러오고 있습니다.");

        SoopLiveInfo live;
        while (true)
        {
            var info = await GetLiveInfoAsync(streamerId, cancellationToken).ConfigureAwait(false);
            if (info.NeedsLogin)
            {
                throw new InvalidOperationException(
                    "로그인이 필요한 방송(19세·비밀번호)은 비공식 연결로 읽을 수 없습니다.");
            }

            if (info.IsLive)
            {
                live = info;
                break;
            }

            RaiseStatus(
                ConnectionState.WaitingForLive,
                "방송 대기 중",
                "방송이 시작되면 자동으로 채팅에 연결합니다.");
            await Task.Delay(TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(live.StreamerName))
        {
            ChannelName = live.StreamerName;
        }

        RaiseStatus(ConnectionState.Connecting, "채팅 연결 중", "실시간 채팅 서버에 연결하고 있습니다.");
        using var socket = new ClientWebSocket();
        socket.Options.AddSubProtocol("chat");
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        lock (_socketGate)
        {
            _webSocket = socket;
        }

        try
        {
            var uri = new Uri($"wss://{live.ChatDomain}:{live.ChatPort + 1}/Websocket/{streamerId}");
            await socket.ConnectAsync(uri, cancellationToken).ConfigureAwait(false);
            await SendPacketAsync(socket, SoopChatProtocol.ConnectPacket, cancellationToken).ConfigureAwait(false);

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var pingTask = PingLoopAsync(socket, linked.Token);
            try
            {
                var buffer = new byte[32 * 1024];
                var joinSent = false;
                while (!cancellationToken.IsCancellationRequested)
                {
                    var packet = await ReceivePacketAsync(socket, buffer, cancellationToken).ConfigureAwait(false);
                    if (packet is null)
                    {
                        return;
                    }

                    var service = SoopChatProtocol.ReadService(packet);
                    if (service == SoopChatProtocol.ServiceConnect && !joinSent)
                    {
                        joinSent = true;
                        await SendPacketAsync(
                            socket,
                            SoopChatProtocol.BuildJoinPacket(live.ChatNumber),
                            cancellationToken).ConfigureAwait(false);
                    }
                    else if (service == SoopChatProtocol.ServiceJoin)
                    {
                        RaiseStatus(ConnectionState.Connected, "실시간 집계 중", "새 채팅을 바로 반영합니다.");
                    }
                    else if (service == SoopChatProtocol.ServiceChat &&
                             SoopChatProtocol.TryParseChat(packet, streamerId, out var chat))
                    {
                        RaiseChat(chat);
                    }
                }
            }
            finally
            {
                linked.Cancel();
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

    private async Task<SoopLiveInfo> GetLiveInfoAsync(string streamerId, CancellationToken cancellationToken)
    {
        var url = $"https://live.sooplive.co.kr/afreeca/player_live_api.php?bjid={streamerId}";
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["bid"] = streamerId,
            ["type"] = "live",
            ["pwd"] = string.Empty,
            ["player_type"] = "html5",
            ["stream_type"] = "common",
            ["quality"] = "HD",
            ["mode"] = "landing",
            ["from_api"] = "0",
            ["is_revive"] = "false"
        });
        using var response = await _httpClient.PostAsync(url, content, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var document = await response.Content
            .ReadFromJsonAsync<JsonDocument>(cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return SoopChatProtocol.ParseLiveInfo(document);
    }

    private static Task SendPacketAsync(WebSocket socket, string packet, CancellationToken cancellationToken) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(packet), WebSocketMessageType.Binary, true, cancellationToken);

    private static async Task<byte[]?> ReceivePacketAsync(
        WebSocket socket,
        byte[] buffer,
        CancellationToken cancellationToken)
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

        return payload.ToArray();
    }

    private static async Task PingLoopAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(60), cancellationToken).ConfigureAwait(false);
            if (socket.State == WebSocketState.Open)
            {
                await SendPacketAsync(socket, SoopChatProtocol.PingPacket, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync().ConfigureAwait(false);
        _httpClient.Dispose();
    }
}

public sealed record SoopLiveInfo(
    bool IsLive,
    bool NeedsLogin,
    string ChatDomain,
    int ChatPort,
    string ChatNumber,
    string StreamerName);

/// <summary>
/// SOOP chat packets: ESC TAB, a 4-digit service code, a 6-digit body length, "00",
/// then a body whose fields are separated by form feeds.
/// </summary>
public static class SoopChatProtocol
{
    public const string ServiceConnect = "0001";
    public const string ServiceJoin = "0002";
    public const string ServiceChat = "0005";
    private const string Escape = "\u001b\t";
    private const char Separator = '\f';
    private const int HeaderLength = 14;
    private const int StreamerFlag = 1 << 2;
    private const int ManagerFlag = 1 << 8;

    public static string ConnectPacket { get; } = BuildPacket(ServiceConnect, "\f\f\f16\f");
    public static string PingPacket { get; } = BuildPacket("0000", "\f");

    public static string BuildJoinPacket(string chatNumber) =>
        BuildPacket(ServiceJoin, $"\f{chatNumber}\f\f\f\f\f");

    public static string BuildPacket(string service, string body) =>
        $"{Escape}{service}{Encoding.UTF8.GetByteCount(body):D6}00{body}";

    public static string ReadService(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < HeaderLength || packet[0] != 0x1b || packet[1] != 0x09)
        {
            return string.Empty;
        }

        return Encoding.ASCII.GetString(packet.Slice(2, 4));
    }

    public static bool TryParseChat(ReadOnlySpan<byte> packet, string streamerId, out ChatEvent chat)
    {
        chat = null!;
        if (ReadService(packet) != ServiceChat)
        {
            return false;
        }

        var fields = Encoding.UTF8.GetString(packet[HeaderLength..]).Split(Separator);
        if (fields.Length < 7)
        {
            return false;
        }

        var text = fields[1];
        var userId = fields[2];
        var nickname = fields[6];
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(nickname))
        {
            return false;
        }

        // A second browser tab of the same viewer shows up as "userid(2)".
        var suffix = userId.IndexOf('(');
        if (suffix > 0)
        {
            userId = userId[..suffix];
        }

        var flags = 0;
        if (fields.Length > 7)
        {
            _ = int.TryParse(fields[7].Split('|')[0], out flags);
        }

        chat = new ChatEvent(
            StreamPlatform.Soop,
            userId,
            nickname,
            text,
            DateTimeOffset.UtcNow,
            IsStreamer: string.Equals(userId, streamerId, StringComparison.OrdinalIgnoreCase) ||
                        (flags & StreamerFlag) != 0,
            IsModerator: (flags & ManagerFlag) != 0);
        return true;
    }

    public static SoopLiveInfo ParseLiveInfo(JsonDocument? document)
    {
        var offline = new SoopLiveInfo(false, false, string.Empty, 0, string.Empty, string.Empty);
        if (document is null ||
            !document.RootElement.TryGetProperty("CHANNEL", out var channel) ||
            channel.ValueKind != JsonValueKind.Object)
        {
            return offline;
        }

        var result = ReadInt(channel, "RESULT");
        var name = ReadString(channel, "BJNICK");
        if (result != 1)
        {
            // -6 is "login required" (19+ or password protected).
            return offline with { NeedsLogin = result == -6, StreamerName = name };
        }

        var domain = ReadString(channel, "CHDOMAIN").ToLowerInvariant();
        var port = ReadInt(channel, "CHPT");
        var chatNumber = ReadString(channel, "CHATNO");
        if (domain.Length == 0 || port <= 0 || chatNumber.Length == 0)
        {
            return offline with { StreamerName = name };
        }

        return new SoopLiveInfo(true, false, domain, port, chatNumber, name);
    }

    private static string ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString() ?? string.Empty,
                JsonValueKind.Number => value.GetRawText(),
                _ => string.Empty
            }
            : string.Empty;

    private static int ReadInt(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.Number when value.TryGetInt32(out var number) => number,
                JsonValueKind.String when int.TryParse(value.GetString(), out var number) => number,
                _ => 0
            }
            : 0;
}

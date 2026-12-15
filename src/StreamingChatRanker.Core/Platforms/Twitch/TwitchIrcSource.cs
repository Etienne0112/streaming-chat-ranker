using System.Net.WebSockets;
using System.Text.RegularExpressions;

namespace StreamingChatRanker.Core.Platforms.Twitch;

/// <summary>
/// Reads Twitch chat without logging in, over the chat (IRC) socket with an anonymous
/// read-only name. Twitch does not document this, so it can stop working.
/// </summary>
public sealed partial class TwitchIrcSource : ChatSourceBase
{
    private readonly object _socketGate = new();
    private ClientWebSocket? _webSocket;

    public override StreamPlatform Platform => StreamPlatform.Twitch;
    public override ConnectionMode Mode => ConnectionMode.Unofficial;

    [GeneratedRegex(@"^(?:https?://)?(?:www\.|m\.)?twitch\.tv/(?<login>[A-Za-z0-9_]{2,25})(?:[/?#].*)?$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex UrlRegex();

    [GeneratedRegex("^[A-Za-z0-9_]{2,25}$", RegexOptions.CultureInvariant)]
    private static partial Regex LoginRegex();

    public static bool TryParseChannel(string? input, out string login)
    {
        login = string.Empty;
        var text = (input ?? string.Empty).Trim().TrimStart('#', '@');
        if (text.Length == 0)
        {
            return false;
        }

        var match = UrlRegex().Match(text);
        if (match.Success)
        {
            login = match.Groups["login"].Value.ToLowerInvariant();
            return true;
        }

        if (LoginRegex().IsMatch(text))
        {
            login = text.ToLowerInvariant();
            return true;
        }

        return false;
    }

    protected override string NormalizeTarget(string target)
    {
        if (!TryParseChannel(target, out var login))
        {
            throw new ArgumentException("트위치 채널 주소나 채널 아이디(영문)를 입력해 주세요.", nameof(target));
        }

        return login;
    }

    protected override void AbortConnection()
    {
        lock (_socketGate)
        {
            _webSocket?.Abort();
        }
    }

    protected override async Task ConnectOnceAsync(string login, CancellationToken cancellationToken)
    {
        ChannelName = login;
        RaiseStatus(ConnectionState.Connecting, "채팅 연결 중", "트위치 채팅 서버에 연결하는 중이에요.");

        using var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        lock (_socketGate)
        {
            _webSocket = socket;
        }

        try
        {
            await socket.ConnectAsync(new Uri("wss://irc-ws.chat.twitch.tv:443"), cancellationToken)
                .ConfigureAwait(false);
            await SendTextAsync(socket, "CAP REQ :twitch.tv/tags twitch.tv/commands", cancellationToken)
                .ConfigureAwait(false);
            await SendTextAsync(socket, $"NICK justinfan{Random.Shared.Next(10_000, 99_999)}", cancellationToken)
                .ConfigureAwait(false);
            await SendTextAsync(socket, $"JOIN #{login}", cancellationToken).ConfigureAwait(false);

            var joined = false;
            using var joinTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            joinTimeout.CancelAfter(TimeSpan.FromSeconds(15));
            var buffer = new byte[16 * 1024];

            while (!cancellationToken.IsCancellationRequested)
            {
                string? text;
                try
                {
                    text = await ReceiveTextAsync(socket, buffer, joined ? cancellationToken : joinTimeout.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!joined && !cancellationToken.IsCancellationRequested)
                {
                    throw new InvalidOperationException("트위치 채널을 못 찾았어요. 채널 아이디를 다시 봐 주세요.");
                }

                if (text is null)
                {
                    return;
                }

                foreach (var line in text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
                {
                    var message = TwitchIrcMessage.Parse(line);
                    switch (message.Command)
                    {
                        case "PING":
                            await SendTextAsync(socket, "PONG :tmi.twitch.tv", cancellationToken)
                                .ConfigureAwait(false);
                            break;

                        case "ROOMSTATE":
                        case "366":
                            if (!joined)
                            {
                                joined = true;
                                RaiseStatus(ConnectionState.Connected, "실시간 집계 중", "채팅이 오는 대로 세고 있어요.");
                            }

                            break;

                        case "RECONNECT":
                            return;

                        case "PRIVMSG":
                            var chat = message.ToChatEvent();
                            if (chat is not null)
                            {
                                RaiseChat(chat);
                            }

                            break;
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
}

/// <summary>One parsed IRC line: "@tags :prefix COMMAND params :trailing".</summary>
public sealed record TwitchIrcMessage(
    IReadOnlyDictionary<string, string> Tags,
    string Prefix,
    string Command,
    string Channel,
    string Trailing)
{
    private static readonly IReadOnlyDictionary<string, string> NoTags = new Dictionary<string, string>();

    public static TwitchIrcMessage Parse(string line)
    {
        var rest = line;
        IReadOnlyDictionary<string, string> tags = NoTags;
        if (rest.StartsWith('@'))
        {
            var end = rest.IndexOf(' ');
            if (end < 0)
            {
                return new TwitchIrcMessage(NoTags, string.Empty, string.Empty, string.Empty, string.Empty);
            }

            tags = ParseTags(rest[1..end]);
            rest = rest[(end + 1)..].TrimStart();
        }

        var prefix = string.Empty;
        if (rest.StartsWith(':'))
        {
            var end = rest.IndexOf(' ');
            if (end < 0)
            {
                return new TwitchIrcMessage(tags, rest[1..], string.Empty, string.Empty, string.Empty);
            }

            prefix = rest[1..end];
            rest = rest[(end + 1)..].TrimStart();
        }

        var trailing = string.Empty;
        var trailingIndex = rest.IndexOf(" :", StringComparison.Ordinal);
        if (trailingIndex >= 0)
        {
            trailing = rest[(trailingIndex + 2)..];
            rest = rest[..trailingIndex];
        }
        else if (rest.StartsWith(':'))
        {
            trailing = rest[1..];
            rest = string.Empty;
        }

        var parts = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var command = parts.Length > 0 ? parts[0] : string.Empty;
        var channel = parts.FirstOrDefault(part => part.StartsWith('#')) ?? string.Empty;
        return new TwitchIrcMessage(tags, prefix, command, channel, trailing);
    }

    public ChatEvent? ToChatEvent()
    {
        if (Command != "PRIVMSG")
        {
            return null;
        }

        var login = Prefix.Split('!', 2)[0];
        var userId = Tags.GetValueOrDefault("user-id") is { Length: > 0 } id ? id : "login:" + login;
        var nickname = Tags.GetValueOrDefault("display-name") is { Length: > 0 } displayName ? displayName : login;
        if (string.IsNullOrWhiteSpace(nickname))
        {
            return null;
        }

        var text = Trailing;
        if (text.StartsWith("\u0001ACTION ", StringComparison.Ordinal))
        {
            text = text["\u0001ACTION ".Length..].TrimEnd('\u0001');
        }

        var badges = Tags.GetValueOrDefault("badges") ?? string.Empty;
        var sentAt = long.TryParse(Tags.GetValueOrDefault("tmi-sent-ts"), out var milliseconds) && milliseconds > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds)
            : DateTimeOffset.UtcNow;

        return new ChatEvent(
            StreamPlatform.Twitch,
            userId,
            nickname,
            text,
            sentAt,
            IsStreamer: badges.Contains("broadcaster/", StringComparison.Ordinal),
            IsModerator: badges.Contains("moderator/", StringComparison.Ordinal),
            MessageId: Tags.GetValueOrDefault("id"));
    }

    private static Dictionary<string, string> ParseTags(string raw)
    {
        var tags = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in raw.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=');
            if (separator <= 0)
            {
                tags[pair] = string.Empty;
                continue;
            }

            tags[pair[..separator]] = Unescape(pair[(separator + 1)..]);
        }

        return tags;
    }

    private static string Unescape(string value)
    {
        if (!value.Contains('\\'))
        {
            return value;
        }

        var builder = new System.Text.StringBuilder(value.Length);
        for (var index = 0; index < value.Length; index++)
        {
            var current = value[index];
            if (current != '\\' || index + 1 >= value.Length)
            {
                builder.Append(current);
                continue;
            }

            index++;
            builder.Append(value[index] switch
            {
                's' => ' ',
                ':' => ';',
                'r' => '\r',
                'n' => '\n',
                _ => value[index]
            });
        }

        return builder.ToString();
    }
}

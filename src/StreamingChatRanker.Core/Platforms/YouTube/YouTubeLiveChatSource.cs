using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace StreamingChatRanker.Core.Platforms.YouTube;

/// <summary>
/// Reads YouTube live chat the way the chat popup page does. No login and no API quota,
/// but YouTube can change this page at any time.
/// </summary>
public sealed partial class YouTubeLiveChatSource : ChatSourceBase
{
    private readonly HttpClient _httpClient;

    public YouTubeLiveChatSource(HttpMessageHandler? handler = null)
    {
        _httpClient = CreateHttpClient(handler, browserLike: true);
        _httpClient.DefaultRequestHeaders.AcceptLanguage.ParseAdd("ko-KR,ko;q=0.9,en;q=0.8");
        // Skips the cookie-consent interstitial that some regions get instead of the page.
        _httpClient.DefaultRequestHeaders.Add("Cookie", "SOCS=CAI; CONSENT=YES+1");
    }

    public override StreamPlatform Platform => StreamPlatform.YouTube;
    public override ConnectionMode Mode => ConnectionMode.Unofficial;

    [GeneratedRegex(@"(?:[?&]v=|youtu\.be/|/live/|/shorts/|/embed/)(?<id>[A-Za-z0-9_-]{11})(?![A-Za-z0-9_-])",
        RegexOptions.CultureInvariant)]
    private static partial Regex VideoUrlRegex();

    [GeneratedRegex(@"youtube\.com/(?<path>@[^/?#\s]+|channel/UC[A-Za-z0-9_-]{22}|c/[^/?#\s]+|user/[^/?#\s]+)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ChannelUrlRegex();

    [GeneratedRegex("^UC[A-Za-z0-9_-]{22}$", RegexOptions.CultureInvariant)]
    private static partial Regex ChannelIdRegex();

    [GeneratedRegex("^[A-Za-z0-9_-]{11}$", RegexOptions.CultureInvariant)]
    private static partial Regex VideoIdRegex();

    /// <summary>Returns "video:ID" or "channel:PATH" (PATH like "@handle" or "channel/UC…").</summary>
    public static bool TryParseTarget(string? input, out string target)
    {
        target = string.Empty;
        var text = (input ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return false;
        }

        var video = VideoUrlRegex().Match(text);
        if (video.Success)
        {
            target = "video:" + video.Groups["id"].Value;
            return true;
        }

        var channel = ChannelUrlRegex().Match(text);
        if (channel.Success)
        {
            target = "channel:" + Uri.UnescapeDataString(channel.Groups["path"].Value);
            return true;
        }

        if (text.StartsWith('@') && text.Length > 1 && !text.Contains(' ') && !text.Contains('/'))
        {
            target = "channel:" + text;
            return true;
        }

        if (ChannelIdRegex().IsMatch(text))
        {
            target = "channel:channel/" + text;
            return true;
        }

        if (VideoIdRegex().IsMatch(text))
        {
            target = "video:" + text;
            return true;
        }

        return false;
    }

    protected override string NormalizeTarget(string target)
    {
        if (!TryParseTarget(target, out var normalized))
        {
            throw new ArgumentException(
                "유튜브 채널 주소(@핸들)나 라이브 영상 주소를 입력해 주세요.",
                nameof(target));
        }

        return normalized;
    }

    protected override async Task ConnectOnceAsync(string target, CancellationToken cancellationToken)
    {
        RaiseStatus(ConnectionState.Connecting, "방송 확인 중", "유튜브 라이브를 찾고 있습니다.");

        string videoId;
        if (target.StartsWith("video:", StringComparison.Ordinal))
        {
            videoId = target["video:".Length..];
        }
        else
        {
            var channelPath = target["channel:".Length..];
            while (true)
            {
                var live = await FindLiveVideoAsync(channelPath, cancellationToken).ConfigureAwait(false);
                if (live is not null)
                {
                    videoId = live;
                    break;
                }

                RaiseStatus(
                    ConnectionState.WaitingForLive,
                    "방송 대기 중",
                    "라이브가 시작되면 자동으로 채팅에 연결합니다.");
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            }
        }

        var session = await OpenChatAsync(videoId, cancellationToken).ConfigureAwait(false);
        if (session is null)
        {
            RaiseStatus(
                ConnectionState.WaitingForLive,
                "방송 대기 중",
                "이 영상은 지금 라이브 채팅이 열려 있지 않습니다. 잠시 후 다시 확인합니다.");
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            return;
        }

        var startedAt = DateTimeOffset.UtcNow.AddSeconds(-5);
        var continuation = session.Continuation;
        var announced = false;
        var failures = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            YouTubeChatPage? page;
            try
            {
                page = await PollAsync(session, continuation, cancellationToken).ConfigureAwait(false);
                failures = 0;
            }
            catch (HttpRequestException) when (++failures < 4)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (page is null || string.IsNullOrEmpty(page.Continuation))
            {
                // The stream ended, or the chat was closed.
                return;
            }

            if (!announced)
            {
                announced = true;
                RaiseStatus(ConnectionState.Connected, "실시간 집계 중", "새 채팅을 바로 반영합니다.");
            }

            foreach (var chat in page.Chats)
            {
                // The first page replays recent history; only count what was sent after connecting.
                if (chat.SentAt >= startedAt)
                {
                    RaiseChat(chat);
                }
            }

            continuation = page.Continuation;
            var delay = Math.Clamp(page.TimeoutMilliseconds, 1_000, 2_500);
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<string?> FindLiveVideoAsync(string channelPath, CancellationToken cancellationToken)
    {
        var url = $"https://www.youtube.com/{channelPath}/live";
        var html = await _httpClient.GetStringAsync(url, cancellationToken).ConfigureAwait(false);
        ChannelName ??= YouTubeChatParser.ExtractString(html, "ownerChannelName")
                        ?? YouTubeChatParser.ExtractString(html, "author");

        var canonical = YouTubeChatParser.ExtractCanonicalVideoId(html);
        if (canonical is null)
        {
            return null;
        }

        // A scheduled or finished stream also has a watch page; only an ongoing one counts.
        return html.Contains("\"isLive\":true", StringComparison.Ordinal) ||
               html.Contains("\"isLiveNow\":true", StringComparison.Ordinal)
            ? canonical
            : null;
    }

    private async Task<YouTubeChatSession?> OpenChatAsync(string videoId, CancellationToken cancellationToken)
    {
        var url = $"https://www.youtube.com/live_chat?v={videoId}&is_popout=1";
        var html = await _httpClient.GetStringAsync(url, cancellationToken).ConfigureAwait(false);
        return YouTubeChatParser.ParseChatPage(html);
    }

    private async Task<YouTubeChatPage?> PollAsync(
        YouTubeChatSession session,
        string continuation,
        CancellationToken cancellationToken)
    {
        var body = JsonSerializer.Serialize(new
        {
            context = new
            {
                client = new { clientName = "WEB", clientVersion = session.ClientVersion, hl = "ko" }
            },
            continuation
        });

        var url = "https://www.youtube.com/youtubei/v1/live_chat/get_live_chat" +
                  $"?key={Uri.EscapeDataString(session.ApiKey)}&prettyPrint=false";
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await _httpClient.PostAsync(url, content, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return YouTubeChatParser.ParsePollResponse(json);
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync().ConfigureAwait(false);
        _httpClient.Dispose();
    }
}

public sealed record YouTubeChatSession(string ApiKey, string ClientVersion, string Continuation);

public sealed record YouTubeChatPage(IReadOnlyList<ChatEvent> Chats, string? Continuation, int TimeoutMilliseconds);

public static partial class YouTubeChatParser
{
    [GeneratedRegex("<link rel=\"canonical\" href=\"https://www\\.youtube\\.com/watch\\?v=(?<id>[A-Za-z0-9_-]{11})\"",
        RegexOptions.CultureInvariant)]
    private static partial Regex CanonicalRegex();

    [GeneratedRegex("\"reloadContinuationData\":\\{\"continuation\":\"(?<token>[^\"]+)\"",
        RegexOptions.CultureInvariant)]
    private static partial Regex ReloadContinuationRegex();

    [GeneratedRegex("\"continuation\":\"(?<token>[^\"]+)\"", RegexOptions.CultureInvariant)]
    private static partial Regex AnyContinuationRegex();

    public static string? ExtractCanonicalVideoId(string html)
    {
        var match = CanonicalRegex().Match(html);
        return match.Success ? match.Groups["id"].Value : null;
    }

    /// <summary>Reads a simple "name":"value" pair out of the JSON embedded in a page.</summary>
    public static string? ExtractString(string html, string name)
    {
        var marker = "\"" + name + "\":\"";
        var start = html.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }

        start += marker.Length;
        var end = start;
        while (end < html.Length && html[end] != '"')
        {
            end += html[end] == '\\' ? 2 : 1;
        }

        if (end >= html.Length)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<string>("\"" + html[start..end] + "\"");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static YouTubeChatSession? ParseChatPage(string html)
    {
        var apiKey = ExtractString(html, "INNERTUBE_API_KEY");
        var clientVersion = ExtractString(html, "INNERTUBE_CONTEXT_CLIENT_VERSION")
                            ?? ExtractString(html, "clientVersion");
        if (string.IsNullOrEmpty(apiKey) || string.IsNullOrEmpty(clientVersion))
        {
            return null;
        }

        if (!html.Contains("liveChatRenderer", StringComparison.Ordinal))
        {
            return null;
        }

        // The view selector lists "Top chat" first and "Live chat" (every message) second.
        string? continuation = null;
        var menuIndex = html.IndexOf("\"subMenuItems\"", StringComparison.Ordinal);
        if (menuIndex >= 0)
        {
            var window = html.Substring(menuIndex, Math.Min(4_000, html.Length - menuIndex));
            var matches = ReloadContinuationRegex().Matches(window);
            if (matches.Count >= 2)
            {
                continuation = matches[1].Groups["token"].Value;
            }
            else if (matches.Count == 1)
            {
                continuation = matches[0].Groups["token"].Value;
            }
        }

        if (continuation is null)
        {
            var rendererIndex = html.IndexOf("liveChatRenderer", StringComparison.Ordinal);
            var any = AnyContinuationRegex().Match(html, rendererIndex);
            if (any.Success)
            {
                continuation = any.Groups["token"].Value;
            }
        }

        return continuation is null ? null : new YouTubeChatSession(apiKey, clientVersion, continuation);
    }

    public static YouTubeChatPage? ParsePollResponse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("continuationContents", out var contents) ||
                !contents.TryGetProperty("liveChatContinuation", out var liveChat))
            {
                return null;
            }

            string? continuation = null;
            var timeout = 2_000;
            if (liveChat.TryGetProperty("continuations", out var continuations) &&
                continuations.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in continuations.EnumerateArray())
                {
                    foreach (var kind in item.EnumerateObject())
                    {
                        if (kind.Value.ValueKind != JsonValueKind.Object ||
                            !kind.Value.TryGetProperty("continuation", out var token) ||
                            token.ValueKind != JsonValueKind.String)
                        {
                            continue;
                        }

                        continuation = token.GetString();
                        if (kind.Value.TryGetProperty("timeoutMs", out var timeoutMs) &&
                            timeoutMs.TryGetInt32(out var parsedTimeout))
                        {
                            timeout = parsedTimeout;
                        }

                        break;
                    }

                    if (continuation is not null)
                    {
                        break;
                    }
                }
            }

            var chats = new List<ChatEvent>();
            if (liveChat.TryGetProperty("actions", out var actions) && actions.ValueKind == JsonValueKind.Array)
            {
                foreach (var action in actions.EnumerateArray())
                {
                    if (!action.TryGetProperty("addChatItemAction", out var add) ||
                        !add.TryGetProperty("item", out var item))
                    {
                        continue;
                    }

                    if (item.TryGetProperty("liveChatTextMessageRenderer", out var renderer) ||
                        item.TryGetProperty("liveChatPaidMessageRenderer", out renderer))
                    {
                        var chat = ToChatEvent(renderer);
                        if (chat is not null)
                        {
                            chats.Add(chat);
                        }
                    }
                }
            }

            return new YouTubeChatPage(chats, continuation, timeout);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ChatEvent? ToChatEvent(JsonElement renderer)
    {
        var userId = ReadString(renderer, "authorExternalChannelId");
        var nickname = renderer.TryGetProperty("authorName", out var authorName)
            ? ReadString(authorName, "simpleText")
            : string.Empty;
        if (string.IsNullOrWhiteSpace(nickname))
        {
            return null;
        }

        // Handles are shown as "@name"; the ranking reads better without the marker.
        if (nickname.StartsWith('@') && nickname.Length > 1)
        {
            nickname = nickname[1..];
        }

        if (string.IsNullOrEmpty(userId))
        {
            userId = "name:" + nickname;
        }

        var text = new StringBuilder();
        if (renderer.TryGetProperty("message", out var message) &&
            message.TryGetProperty("runs", out var runs) &&
            runs.ValueKind == JsonValueKind.Array)
        {
            foreach (var run in runs.EnumerateArray())
            {
                if (run.TryGetProperty("text", out var runText) && runText.ValueKind == JsonValueKind.String)
                {
                    text.Append(runText.GetString());
                }
                else if (run.TryGetProperty("emoji", out var emoji))
                {
                    if (emoji.TryGetProperty("shortcuts", out var shortcuts) &&
                        shortcuts.ValueKind == JsonValueKind.Array &&
                        shortcuts.GetArrayLength() > 0)
                    {
                        text.Append(shortcuts[0].GetString());
                    }
                    else
                    {
                        text.Append(ReadString(emoji, "emojiId"));
                    }
                }
            }
        }

        var isOwner = false;
        var isModerator = false;
        if (renderer.TryGetProperty("authorBadges", out var badges) && badges.ValueKind == JsonValueKind.Array)
        {
            foreach (var badge in badges.EnumerateArray())
            {
                if (!badge.TryGetProperty("liveChatAuthorBadgeRenderer", out var badgeRenderer) ||
                    !badgeRenderer.TryGetProperty("icon", out var icon))
                {
                    continue;
                }

                var iconType = ReadString(icon, "iconType");
                isOwner |= iconType == "OWNER";
                isModerator |= iconType == "MODERATOR";
            }
        }

        var sentAt = long.TryParse(ReadString(renderer, "timestampUsec"), out var microseconds) && microseconds > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(microseconds / 1_000)
            : DateTimeOffset.UtcNow;

        var messageId = ReadString(renderer, "id");
        return new ChatEvent(
            StreamPlatform.YouTube,
            userId,
            nickname,
            text.ToString(),
            sentAt,
            IsStreamer: isOwner,
            IsModerator: isModerator,
            MessageId: messageId.Length > 0 ? messageId : null);
    }

    private static string ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
}

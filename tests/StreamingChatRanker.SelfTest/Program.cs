using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using StreamingChatRanker.Client;
using StreamingChatRanker.Core;
using StreamingChatRanker.Core.Auth;
using StreamingChatRanker.Core.Hub;
using StreamingChatRanker.Core.Platforms;
using StreamingChatRanker.Core.Platforms.Chzzk;
using StreamingChatRanker.Core.Platforms.Soop;
using StreamingChatRanker.Core.Platforms.Twitch;
using StreamingChatRanker.Core.Platforms.YouTube;
using StreamingChatRanker.Core.Stats;
using StreamingChatRanker.Core.Update;

var failures = new List<string>();
var passed = 0;

void Check(bool condition, string name)
{
    if (condition)
    {
        passed++;
    }
    else
    {
        failures.Add(name);
        Console.WriteLine("FAIL: " + name);
    }
}

var root = Path.Combine(Path.GetTempPath(), "scr-selftest-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    ParserTests();
    await StoreTestsAsync();
    await PipelineTestsAsync();
    LegacyImportTests();
    UpdateTests();
    OverlayStyleTests();
    await HostTestsAsync();
}
finally
{
    try
    {
        Directory.Delete(root, true);
    }
    catch (IOException)
    {
        // Left for the temp folder cleanup.
    }
}

Console.WriteLine(failures.Count == 0
    ? $"PASS: {passed} checks"
    : $"FAILED: {failures.Count} of {passed + failures.Count} checks");
return failures.Count == 0 ? 0 : 1;

void ParserTests()
{
    // CHZZK (unofficial)
    Check(ChzzkChannelInput.TryParse(
              "https://chzzk.naver.com/live/34ec0b2ab47576ed454c9cc3817e80b8", out var channelId) &&
          channelId == "34ec0b2ab47576ed454c9cc3817e80b8", "치지직 채널 주소 파싱");
    Check(!ChzzkChannelInput.TryParse("https://chzzk.naver.com/invalid", out _), "치지직 잘못된 주소 거부");
    const string chzzkPayload =
        "{\"cmd\":93101,\"bdy\":[{\"profile\":\"{\\\"userIdHash\\\":\\\"user-1\\\",\\\"nickname\\\":\\\"테스터\\\",\\\"userRoleCode\\\":\\\"common_user\\\"}\",\"msgTypeCode\":1,\"msg\":\"안녕하세요\",\"msgTime\":1720000000000}]}";
    var chzzk = ChzzkProtocolParser.Parse(chzzkPayload);
    Check(chzzk.Chats.Count == 1, "치지직 채팅 파싱");
    var chzzkEvent = chzzk.Chats[0].ToChatEvent();
    Check(chzzkEvent is { Nickname: "테스터", Text: "안녕하세요", UserKey: "chzzk:user-1" }, "치지직 채팅 변환");
    Check(ChzzkProtocolParser.Parse("{\"cmd\":0,\"ver\":\"2\"}").IsPing, "치지직 PING 파싱");

    // CHZZK (official session, Socket.IO v2)
    Check(SocketIoV2.TryBuildWebSocketUri("https://ssio08.nchat.naver.com:443?auth=abc", out var socketUri) &&
          socketUri.ToString() == "wss://ssio08.nchat.naver.com/socket.io/?auth=abc&EIO=3&transport=websocket",
        "치지직 세션 주소 변환");
    var open = SocketIoV2.Parse("0{\"sid\":\"x\",\"pingInterval\":25000,\"pingTimeout\":60000}");
    Check(open is { Kind: SocketIoPacketKind.Open, PingIntervalMilliseconds: 25000 }, "Socket.IO open 파싱");
    Check(SocketIoV2.Parse("40").Kind == SocketIoPacketKind.Connect, "Socket.IO connect 파싱");
    var system = SocketIoV2.Parse("42[\"SYSTEM\",\"{\\\"type\\\":\\\"connected\\\",\\\"data\\\":{\\\"sessionKey\\\":\\\"key-1\\\"}}\"]");
    Check(system.Kind == SocketIoPacketKind.Event && system.EventName == "SYSTEM" &&
          system.Payload.GetProperty("data").GetProperty("sessionKey").GetString() == "key-1",
        "Socket.IO 문자열 페이로드 이벤트 파싱");
    var officialChat = SocketIoV2.Parse(
        "42[\"CHAT\",{\"channelId\":\"ch\",\"senderChannelId\":\"sender-1\",\"profile\":{\"nickname\":\"공식\",\"userRoleCode\":\"common_user\"},\"content\":\"hi\",\"messageTime\":1720000000000}]");
    var officialEvent = ChzzkOpenApi.ToChatEvent(officialChat.Payload);
    Check(officialEvent is { UserId: "sender-1", Nickname: "공식", Text: "hi", Platform: StreamPlatform.Chzzk },
        "치지직 공식 채팅 변환");
    var state = ChzzkOfficialAuth.CreateState(17891);
    Check(state.StartsWith("17891.", StringComparison.Ordinal) && state.Length == 6 + 32, "치지직 로그인 state 형식");

    // Twitch IRC
    Check(TwitchIrcSource.TryParseChannel("https://www.twitch.tv/Some_Channel", out var login) &&
          login == "some_channel", "트위치 채널 주소 파싱");
    Check(!TwitchIrcSource.TryParseChannel("https://www.twitch.tv/", out _), "트위치 빈 주소 거부");
    var irc = TwitchIrcMessage.Parse(
        "@badges=moderator/1;display-name=Tester;id=msg-1;tmi-sent-ts=1720000000000;user-id=42 " +
        ":tester!tester@tester.tmi.twitch.tv PRIVMSG #channel :hello world");
    var ircEvent = irc.ToChatEvent();
    Check(ircEvent is { UserId: "42", Nickname: "Tester", Text: "hello world", IsModerator: true, IsStreamer: false, MessageId: "msg-1" },
        "트위치 IRC 채팅 파싱");
    var ircOwner = TwitchIrcMessage.Parse(
        "@badges=broadcaster/1;display-name=Owner;id=msg-2;user-id=7 :o!o@o.tmi.twitch.tv PRIVMSG #channel :\u0001ACTION waves\u0001");
    Check(ircOwner.ToChatEvent() is { IsStreamer: true, Text: "waves" }, "트위치 스트리머·ACTION 처리");
    Check(TwitchIrcMessage.Parse("PING :tmi.twitch.tv").Command == "PING", "트위치 PING 파싱");

    // Twitch EventSub
    var welcome = TwitchEventSubMessage.Parse(
        "{\"metadata\":{\"message_type\":\"session_welcome\"},\"payload\":{\"session\":{\"id\":\"sess-1\"}}}");
    Check(welcome is { Type: "session_welcome", SessionId: "sess-1" }, "EventSub welcome 파싱");
    var notification = TwitchEventSubMessage.Parse(
        "{\"metadata\":{\"message_type\":\"notification\",\"subscription_type\":\"channel.chat.message\"}," +
        "\"payload\":{\"subscription\":{\"type\":\"channel.chat.message\"},\"event\":{" +
        "\"broadcaster_user_id\":\"1\",\"chatter_user_id\":\"2\",\"chatter_user_name\":\"Viewer\"," +
        "\"message_id\":\"m-1\",\"message\":{\"text\":\"gg\"},\"badges\":[{\"set_id\":\"moderator\"}]}}}");
    Check(notification.Chat is { UserId: "2", Nickname: "Viewer", Text: "gg", IsModerator: true, MessageId: "m-1" },
        "EventSub 채팅 파싱");

    // SOOP
    Check(SoopUnofficialSource.TryParseStreamer("https://play.sooplive.co.kr/someid/123456", out var soopId) &&
          soopId == "someid", "SOOP 방송 주소 파싱");
    Check(SoopChatProtocol.ConnectPacket == "\u001b\t000100000600\f\f\f16\f", "SOOP 접속 패킷");
    var soopBody = "\f안녕\fviewer1(2)\f0\f1\f\f시청자\f0\f";
    var soopPacket = Encoding.UTF8.GetBytes(SoopChatProtocol.BuildPacket(SoopChatProtocol.ServiceChat, soopBody));
    Check(SoopChatProtocol.TryParseChat(soopPacket, "streamer", out var soopChat) &&
          soopChat is { UserId: "viewer1", Nickname: "시청자", Text: "안녕", IsStreamer: false },
        "SOOP 채팅 패킷 파싱");
    var soopOwner = Encoding.UTF8.GetBytes(SoopChatProtocol.BuildPacket(
        SoopChatProtocol.ServiceChat, "\f방장\fstreamer\f0\f1\f\f방장닉\f0\f"));
    Check(SoopChatProtocol.TryParseChat(soopOwner, "streamer", out var soopOwnerChat) && soopOwnerChat.IsStreamer,
        "SOOP 스트리머 판별");
    Check(!SoopChatProtocol.TryParseChat(Encoding.UTF8.GetBytes(SoopChatProtocol.PingPacket), "streamer", out _),
        "SOOP 채팅이 아닌 패킷 무시");

    // YouTube
    Check(YouTubeLiveChatSource.TryParseTarget("https://www.youtube.com/watch?v=abcdefghijk", out var video) &&
          video == "video:abcdefghijk", "유튜브 영상 주소 파싱");
    Check(YouTubeLiveChatSource.TryParseTarget("@SomeHandle", out var handle) &&
          handle == "channel:@SomeHandle", "유튜브 핸들 파싱");
    var poll = YouTubeChatParser.ParsePollResponse(
        "{\"continuationContents\":{\"liveChatContinuation\":{\"continuations\":[{\"timedContinuationData\":" +
        "{\"continuation\":\"next-1\",\"timeoutMs\":1500}}],\"actions\":[{\"addChatItemAction\":{\"item\":" +
        "{\"liveChatTextMessageRenderer\":{\"id\":\"yt-1\",\"message\":{\"runs\":[{\"text\":\"hello \"}," +
        "{\"emoji\":{\"shortcuts\":[\":smile:\"]}}]},\"authorName\":{\"simpleText\":\"YT User\"}," +
        "\"authorExternalChannelId\":\"UC123\",\"timestampUsec\":\"1720000000000000\"}}}}]}}}");
    Check(poll is { Continuation: "next-1", TimeoutMilliseconds: 1500 } && poll.Chats.Count == 1 &&
          poll.Chats[0] is { UserId: "UC123", Nickname: "YT User", MessageId: "yt-1" } &&
          poll.Chats[0].Text.StartsWith("hello", StringComparison.Ordinal),
        "유튜브 채팅 응답 파싱");
}

async Task StoreTestsAsync()
{
    var directory = Path.Combine(root, "store");
    // Wednesday 2026-07-15 12:00 local time.
    var now = new DateTimeOffset(new DateTime(2026, 7, 15, 12, 0, 0, DateTimeKind.Local));
    DateTimeOffset Clock() => now;

    ChatEvent Chat(StreamPlatform platform, string id, string name) => new(platform, id, name, "x", now);

    await using (var store = new RankingStore(directory, Clock))
    {
        Check(store.GetSettings().OverlayTop == 5, "기본 설정");

        // Monday and Tuesday of the same week, and the first of the month.
        now = new DateTimeOffset(new DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Local));
        store.Apply([new CountedChat(Chat(StreamPlatform.Chzzk, "a", "알파"), now)]);
        now = new DateTimeOffset(new DateTime(2026, 7, 13, 12, 0, 0, DateTimeKind.Local));
        store.Apply(
        [
            new CountedChat(Chat(StreamPlatform.Chzzk, "a", "알파"), now),
            new CountedChat(Chat(StreamPlatform.Twitch, "b", "Beta"), now)
        ]);
        now = new DateTimeOffset(new DateTime(2026, 7, 15, 12, 0, 0, DateTimeKind.Local));
        store.Apply(
        [
            new CountedChat(Chat(StreamPlatform.Twitch, "b", "Beta"), now),
            new CountedChat(Chat(StreamPlatform.Twitch, "b", "Beta2"), now.AddSeconds(1)),
            new CountedChat(Chat(StreamPlatform.YouTube, "c", "Gamma"), now.AddSeconds(2)),
            new CountedChat(Chat(StreamPlatform.Soop, "d", "Delta"), now.AddSeconds(3))
        ]);

        var today = store.GetRanking(RankingPeriod.Today);
        Check(today is { TotalMessages: 4, ParticipantCount: 3, DateKey: "2026-07-15" }, "오늘 집계");
        Check(today.Rankings[0] is { Nickname: "Beta2", Count: 2, Platform: "twitch", Rank: 1 }, "오늘 1위와 최신 닉네임");
        Check(today.Rankings[1].Nickname == "Gamma" && today.Rankings[2].Nickname == "Delta", "동점은 먼저 도달한 순서");

        var week = store.GetRanking(RankingPeriod.Week);
        Check(week is { TotalMessages: 6, RangeStart: "2026-07-13" }, "주간 집계(월요일 시작)");
        Check(week.Rankings[0] is { UserKey: "twitch:b", Count: 3 }, "주간 1위");

        var month = store.GetRanking(RankingPeriod.Month);
        Check(month is { TotalMessages: 7, RangeStart: "2026-07-01" }, "월간 집계");
        Check(month.Rankings.First(row => row.UserKey == "chzzk:a").Count == 2, "월간 개인 합계");

        var all = store.GetRanking(RankingPeriod.All);
        Check(all is { TotalMessages: 7, ParticipantCount: 4, RangeStart: "2026-07-01" }, "전체 집계");
        Check(store.GetRanking(RankingPeriod.All, 2).Rankings.Count == 2, "상위 N명 제한");
        var twitchOnly = store.GetRanking(RankingPeriod.All, 0, "twitch");
        Check(twitchOnly is { TotalMessages: 3, ParticipantCount: 1 }, "플랫폼별 랭킹");

        var csv = store.ExportCsv(RankingPeriod.Today);
        Check(csv.Contains("\"Beta2\",2", StringComparison.Ordinal) && csv.Contains("\"twitch\"", StringComparison.Ordinal),
            "CSV 내보내기");

        // Day start hour: at 03:00 with a 06:00 start it is still the previous day.
        store.UpdateSettings(settings => settings.DayStartHour = 6);
        now = new DateTimeOffset(new DateTime(2026, 7, 16, 3, 0, 0, DateTimeKind.Local));
        Check(store.GetRanking(RankingPeriod.Today).DateKey == "2026-07-15", "하루 시작 시각 이전은 전날");
        now = new DateTimeOffset(new DateTime(2026, 7, 16, 7, 0, 0, DateTimeKind.Local));
        var nextDay = store.GetRanking(RankingPeriod.Today);
        Check(nextDay is { DateKey: "2026-07-16", TotalMessages: 0 }, "하루 시작 시각 이후 새 날짜");
        Check(store.GetRanking(RankingPeriod.Week).TotalMessages == 6, "날짜가 넘어가도 주간 유지");

        store.Apply([new CountedChat(Chat(StreamPlatform.Chzzk, "a", "알파"), now)]);
        store.ResetToday();
        Check(store.GetRanking(RankingPeriod.Today).TotalMessages == 0, "오늘 초기화");
        Check(store.GetRanking(RankingPeriod.All).TotalMessages == 7, "오늘 초기화가 전체에서 오늘 분만 뺌");
    }

    Check(File.Exists(Path.Combine(directory, "days", "2026-07-15.json")), "날짜별 파일 저장");
    Check(File.Exists(Path.Combine(directory, "totals.json")), "전체 합계 파일 저장");

    // Reload, and rebuild the total from day files when it is missing.
    File.Delete(Path.Combine(directory, "totals.json"));
    await using (var reloaded = new RankingStore(directory, Clock))
    {
        Check(reloaded.GetSettings().DayStartHour == 6, "설정 다시 읽기");
        Check(reloaded.GetRanking(RankingPeriod.All).TotalMessages == 7, "합계 파일이 없으면 날짜 파일로 복구");
        Check(reloaded.GetRanking(RankingPeriod.Month).Rankings[0].UserKey == "twitch:b", "다시 읽은 월간 랭킹");

        // A damaged day file is set aside, not silently overwritten.
        File.WriteAllText(Path.Combine(directory, "days", "2026-07-14.json"), "{ broken");
        now = new DateTimeOffset(new DateTime(2026, 7, 17, 12, 0, 0, DateTimeKind.Local));
        Check(reloaded.GetRanking(RankingPeriod.Week).TotalMessages == 6, "손상된 날짜 파일은 건너뜀");
        Check(Directory.GetFiles(Path.Combine(directory, "days"), "2026-07-14.json.damaged-*").Length == 1,
            "손상된 파일 따로 보관");

        reloaded.ResetAll();
        Check(reloaded.GetRanking(RankingPeriod.All).TotalMessages == 0 &&
              reloaded.GetRanking(RankingPeriod.Month).TotalMessages == 0, "전체 초기화");
    }
}

async Task PipelineTestsAsync()
{
    var directory = Path.Combine(root, "pipeline");
    await using var store = new RankingStore(directory);
    store.UpdateSettings(settings =>
    {
        settings.SpamCooldownSeconds = 2;
        settings.ExcludedNames = ["Nightbot"];
    });
    await using var pipeline = new ChatPipeline(store);
    var start = DateTimeOffset.Now;
    ChatEvent Chat(string id, string name, bool streamer = false, bool hidden = false) =>
        new(StreamPlatform.Chzzk, id, name, "hi", start, streamer, false, hidden);

    Check(pipeline.Accept(Chat("u1", "일반"), start).Verdict == ChatVerdict.Counted, "첫 채팅 집계");
    Check(pipeline.Accept(Chat("u1", "일반"), start.AddSeconds(1)).Verdict == ChatVerdict.Cooldown, "도배 방지 간격 안은 제외");
    Check(pipeline.Accept(Chat("u1", "일반"), start.AddSeconds(2)).Verdict == ChatVerdict.Counted, "간격이 지나면 집계");
    Check(pipeline.Accept(Chat("s", "방장", streamer: true), start).Verdict == ChatVerdict.Streamer, "스트리머 제외");
    Check(pipeline.Accept(Chat("h", "숨김", hidden: true), start).Verdict == ChatVerdict.Hidden, "블라인드 채팅 제외");
    Check(pipeline.Accept(Chat("bot", "nightbot"), start).Verdict == ChatVerdict.ExcludedName, "제외 닉네임(대소문자 무시)");
    Check(pipeline.Accept(new ChatEvent(StreamPlatform.Twitch, "u1", "다른플랫폼", "hi", start), start.AddSeconds(1)).Verdict ==
          ChatVerdict.Counted, "플랫폼이 다르면 다른 사람");

    var changed = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
    pipeline.RankingChanged += (_, revision) => changed.TrySetResult(revision);
    await pipeline.FlushAsync();
    var ranking = store.GetRanking(RankingPeriod.Today);
    Check(ranking is { TotalMessages: 3, ParticipantCount: 2 }, "집계된 채팅만 저장");

    store.UpdateSettings(settings => settings.CountingEnabled = false);
    Check(pipeline.Accept(Chat("u9", "정지중"), start.AddSeconds(10)).Verdict == ChatVerdict.CountingPaused, "집계 일시정지");
    store.UpdateSettings(settings =>
    {
        settings.CountingEnabled = true;
        settings.ExcludeStreamer = false;
        settings.SpamProtectionEnabled = false;
    });
    Check(pipeline.Accept(Chat("s", "방장", streamer: true), start.AddSeconds(10)).Verdict == ChatVerdict.Counted,
        "스트리머 포함 설정");
    Check(pipeline.Accept(Chat("s", "방장", streamer: true), start.AddSeconds(10)).Verdict == ChatVerdict.Counted,
        "도배 방지 끄면 연속 채팅 집계");

    // The background loop applies batches without an explicit flush.
    var automatic = await Task.WhenAny(changed.Task, Task.Delay(TimeSpan.FromSeconds(5))) == changed.Task;
    Check(automatic, "배치 반영 알림");
}

void LegacyImportTests()
{
    var legacy = Path.Combine(root, "legacy");
    var target = Path.Combine(root, "imported");
    Directory.CreateDirectory(legacy);
    Directory.CreateDirectory(target);
    File.WriteAllText(Path.Combine(legacy, "chat-stats.json"),
        "{\"version\":2,\"config\":{\"channelInput\":\"34ec0b2ab47576ed454c9cc3817e80b8\",\"autoConnect\":false," +
        "\"spamCooldownSeconds\":3,\"bossStages\":[]},\"boss\":{\"stageIndex\":187},\"days\":{" +
        "\"2026-07-01\":{\"firstMessageAt\":\"2026-07-01T10:00:00+09:00\",\"users\":{" +
        "\"u1\":{\"nickname\":\"옛친구\",\"count\":5,\"lastChatAt\":\"2026-07-01T11:00:00+09:00\"}}}," +
        "\"2026-07-02\":{\"users\":{\"u1\":{\"nickname\":\"옛친구2\",\"count\":2,\"lastChatAt\":\"2026-07-02T11:00:00+09:00\"}," +
        "\"u2\":{\"nickname\":\"둘째\",\"count\":1,\"lastChatAt\":\"2026-07-02T12:00:00+09:00\"}}}}}");
    var before = File.ReadAllBytes(Path.Combine(legacy, "chat-stats.json"));

    var result = LegacyImport.TryImport(legacy, target);
    Check(result is { Days: 2, Users: 2, Messages: 8 }, "1.x 랭킹 가져오기");
    Check(LegacyImport.TryImport(legacy, target) is null, "가져오기는 한 번만");
    Check(File.ReadAllBytes(Path.Combine(legacy, "chat-stats.json")).SequenceEqual(before), "예전 파일은 그대로 둠");

    var store = new RankingStore(target, () => new DateTimeOffset(new DateTime(2026, 7, 2, 13, 0, 0, DateTimeKind.Local)));
    var settings = store.GetSettings();
    Check(settings.Platform(StreamPlatform.Chzzk) is { Enabled: true, Target: "34ec0b2ab47576ed454c9cc3817e80b8" },
        "1.x 채널 설정 가져오기");
    Check(settings is { AutoConnect: false, SpamCooldownSeconds: 3 } && settings.ImportedFromV1At is not null,
        "1.x 설정 가져오기");
    var all = store.GetRanking(RankingPeriod.All);
    Check(all.Rankings[0] is { UserKey: "chzzk:u1", Count: 7, Nickname: "옛친구2" }, "가져온 전체 랭킹");
    Check(store.GetRanking(RankingPeriod.Today).TotalMessages == 3, "가져온 날짜별 랭킹");
    store.DisposeAsync().AsTask().GetAwaiter().GetResult();
}

void UpdateTests()
{
    const string release =
        "{\"tag_name\":\"v2.1.0\",\"name\":\"2.1.0\",\"body\":\"notes\",\"html_url\":\"https://github.com/Etienne0112/streaming-chat-ranker/releases/tag/v2.1.0\"," +
        "\"assets\":[{\"name\":\"ChatBossBattle-v2.1.0-win-x64.exe\",\"size\":1,\"browser_download_url\":" +
        "\"https://github.com/Etienne0112/streaming-chat-ranker/releases/download/v2.1.0/ChatBossBattle-v2.1.0-win-x64.exe\"}," +
        "{\"name\":\"StreamingChatRanker-v2.1.0-win-x64.exe\",\"size\":123,\"digest\":\"sha256:ABCDEF\",\"browser_download_url\":" +
        "\"https://github.com/Etienne0112/streaming-chat-ranker/releases/download/v2.1.0/StreamingChatRanker-v2.1.0-win-x64.exe\"}]}";
    using var document = JsonDocument.Parse(release);
    var update = UpdateService.ParseRelease(document.RootElement, new Version(2, 0, 0), "StreamingChatRanker-");
    Check(update is { Size: 123, Sha256: "abcdef", AssetName: "StreamingChatRanker-v2.1.0-win-x64.exe" } &&
          update.Version == new Version(2, 1, 0), "새 버전 찾기");
    Check(UpdateService.ParseRelease(document.RootElement, new Version(2, 1, 0), "StreamingChatRanker-") is null,
        "같은 버전이면 업데이트 없음");
    Check(UpdateService.ParseRelease(document.RootElement, new Version(2, 0, 0), "ChatBossBattle-")?.AssetName ==
          "ChatBossBattle-v2.1.0-win-x64.exe", "앱별 파일 고르기");
    using var foreign = JsonDocument.Parse(release.Replace("github.com/Etienne0112/streaming-chat-ranker/releases/download", "example.com/x"));
    Check(UpdateService.ParseRelease(foreign.RootElement, new Version(2, 0, 0), "StreamingChatRanker-") is null,
        "다른 주소의 파일은 받지 않음");
    Check(UpdateService.TryParseVersion("v2.0.0-beta.1", out var parsed) && parsed == new Version(2, 0, 0), "버전 태그 파싱");
}

void OverlayStyleTests()
{
    Check(OverlayStyle.NormalizeColor("fff", "#000000") == "#FFFFFF", "색: 세 글자 표기");
    Check(OverlayStyle.NormalizeColor(" #5eead4 ", "#000000") == "#5EEAD4", "색: 소문자와 공백");
    Check(OverlayStyle.NormalizeColor("red; } body { display:none", "#123456") == "#123456", "색: 색이 아닌 글자는 버림");
    Check(OverlayStyle.CleanFontFamily("맑은 고딕\"; } * { color: red") == "맑은 고딕  *  color: red", "글꼴 이름에서 CSS 기호 제거");

    var style = new OverlayStyle
    {
        AccentColor = "nope",
        BackgroundOpacity = 400,
        Scale = 5,
        Width = 99_999,
        CornerRadius = -3,
        Title = new string('가', 100),
        CustomCss = new string('x', OverlayStyle.MaximumCustomCssLength + 50)
    };
    style.Normalize();
    Check(style is { AccentColor: "#5EEAD4", BackgroundOpacity: 100, Scale: 50, Width: 1000, CornerRadius: 0 },
        "오버레이 모양: 범위를 벗어난 값 보정");
    Check(style.Title.Length == 40 && style.CustomCss.Length == OverlayStyle.MaximumCustomCssLength,
        "오버레이 모양: 긴 제목과 CSS 자르기");

    style.Title = "수다왕";
    style.CustomCss = ".name { color: gold; }";
    style.ApplyPreset(OverlayPreset.All.First(preset => preset.Id == "clear"));
    Check(style is { Theme: "clear", BackgroundOpacity: 0, TextShadow: true, Title: "수다왕" } &&
          style.CustomCss.Length > 0, "오버레이 바탕 모양 적용 (제목과 CSS는 유지)");
    Check(OverlayPreset.All.Select(preset => preset.Id).Distinct().Count() == OverlayPreset.All.Count &&
          OverlayPreset.All.All(preset =>
              OverlayStyle.TryParseColor(preset.AccentColor, out _, out _, out _) &&
              OverlayStyle.TryParseColor(preset.TextColor, out _, out _, out _) &&
              OverlayStyle.TryParseColor(preset.BackgroundColor, out _, out _, out _)),
        "오버레이 바탕 모양 목록");

    // Settings written before the style existed still load, and a copy does not share the style.
    var settings = JsonSerializer.Deserialize<AppSettings>("{\"OverlayTop\":7,\"OverlayStyle\":null}")!;
    settings.Normalize();
    Check(settings.OverlayStyle is { Theme: "glass", Scale: 100 }, "예전 설정 파일에 기본 모양 채우기");
    var copy = settings.Clone();
    copy.OverlayStyle.Scale = 150;
    Check(settings.OverlayStyle.Scale == 100, "설정 복사본은 모양을 따로 가짐");
}

async Task HostTestsAsync()
{
    var directory = Path.Combine(root, "host");
    await using var host = new AppHost(directory, new PlainProtector(), "2.0.0-test");
    host.Store.UpdateSettings(settings => settings.SpamProtectionEnabled = false);
    host.Start(27891);
    using var http = new HttpClient { BaseAddress = new Uri(host.Server.BaseUrl), Timeout = TimeSpan.FromSeconds(10) };

    Check(await http.GetStringAsync("health") == "ok", "로컬 서버 응답");
    var overlay = await http.GetStringAsync("overlay/ranking?period=week&top=3");
    Check(overlay.Contains("Streaming Chat Ranker", StringComparison.Ordinal), "랭킹 오버레이 제공");

    // The overlay asks for the style again whenever styleRevision moves.
    var styleBefore = JsonDocument.Parse(await http.GetStringAsync("api/ranking")).RootElement.GetProperty("styleRevision").GetInt64();
    host.Store.UpdateSettings(settings =>
    {
        settings.OverlayStyle.AccentColor = "#ff8800";
        settings.OverlayStyle.Title = "수다왕";
        settings.OverlayStyle.ShowFooter = false;
        settings.OverlayStyle.CustomCss = ".name { color: gold; }";
    });
    var styleAfter = JsonDocument.Parse(await http.GetStringAsync("api/ranking")).RootElement.GetProperty("styleRevision").GetInt64();
    var served = JsonDocument.Parse(await http.GetStringAsync("api/overlay/style")).RootElement;
    Check(styleAfter > styleBefore && served.GetProperty("revision").GetInt64() == styleAfter, "오버레이 모양을 바꾸면 번호가 올라감");
    Check(served.GetProperty("accent").GetString() == "#FF8800" &&
          served.GetProperty("title").GetString() == "수다왕" &&
          !served.GetProperty("showFooter").GetBoolean() &&
          served.GetProperty("css").GetString() == ".name { color: gold; }" &&
          served.GetProperty("scale").GetInt32() == 100, "오버레이 모양 제공");
    await using (var reopened = new RankingStore(directory))
    {
        Check(reopened.GetSettings().OverlayStyle is { AccentColor: "#FF8800", Title: "수다왕", ShowFooter: false },
            "오버레이 모양 저장");
    }
    Check((await http.GetAsync("nope")).StatusCode == System.Net.HttpStatusCode.NotFound, "없는 주소는 404");

    using (var noRedirect = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }))
    {
        var boss = await noRedirect.GetAsync(host.Server.BaseUrl + "overlay/boss");
        Check(boss.StatusCode == System.Net.HttpStatusCode.Redirect &&
              boss.Headers.Location?.ToString() == "http://127.0.0.1:17895/overlay", "예전 보스 오버레이 주소 넘겨주기");
    }

    // A request addressed with another host name (DNS rebinding) is refused.
    Check(await RawStatusAsync(host.Server.Port, "evil.example.com") == 403, "다른 호스트 이름 요청 거부");
    Check(await RawStatusAsync(host.Server.Port, $"127.0.0.1:{host.Server.Port}") == 200, "로컬 호스트 이름 요청 허용");

    // Hub: approval, token reuse, events, revoke.
    var approvals = 0;
    var approve = true;
    var hold = false;
    host.Hub.ApprovalRequested += (_, request) =>
    {
        if (hold)
        {
            return;
        }

        approvals++;
        if (approve)
        {
            request.Approve();
        }
        else
        {
            request.Deny();
        }
    };

    var tokenFile = Path.Combine(directory, "client-token.txt");
    HubClientOptions Options() => new()
    {
        AppName = "Self Test",
        Developer = "tests",
        Description = "selftest",
        TokenFile = tokenFile,
        Events = ["chat", "ranking", "status"],
        FirstPort = host.Server.Port,
        PortCount = 1
    };

    var chats = new List<HubChat>();
    var rankingEvent = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
    await using (var client = new HubClient(Options()))
    {
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gotChat = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.StateChanged += (state, _) =>
        {
            if (state == HubClientState.Connected)
            {
                connected.TrySetResult();
            }
        };
        client.Chat += chat =>
        {
            lock (chats)
            {
                chats.Add(chat);
                if (chats.Count >= 2)
                {
                    gotChat.TrySetResult();
                }
            }
        };
        client.Ranking += data => rankingEvent.TrySetResult(data);
        client.Start();
        Check(await Completed(connected.Task), "허브 첫 연결과 승인");
        Check(approvals == 1 && File.Exists(tokenFile), "승인 창 한 번, 토큰 저장");

        var apps = host.Hub.GetApps();
        Check(apps.Count == 1 && apps[0] is { Name: "Self Test", Connections: 1 } &&
              apps[0].Subscriptions.SequenceEqual(new[] { "chat", "ranking", "status" }), "연동 앱 목록");
        Check(!File.ReadAllText(Path.Combine(directory, "apps.json")).Contains(File.ReadAllText(tokenFile).Trim(), StringComparison.Ordinal),
            "토큰 원문은 저장하지 않음");

        host.Pipeline.Accept(new ChatEvent(StreamPlatform.Twitch, "v1", "Viewer", "hello", DateTimeOffset.Now));
        host.Pipeline.Accept(new ChatEvent(StreamPlatform.Soop, "v2", "숨김", "secret", DateTimeOffset.Now, IsHidden: true));
        await host.Pipeline.FlushAsync();
        Check(await Completed(gotChat.Task), "채팅 이벤트 수신");
        lock (chats)
        {
            Check(chats.Count >= 2 && chats[0] is { Platform: "twitch", Nickname: "Viewer", Text: "hello", Counted: true, UserKey: "twitch:v1" },
                "채팅 이벤트 내용");
            Check(chats.Count >= 2 && chats[1] is { Hidden: true, Counted: false, Reason: "hidden" }, "제외된 채팅 표시");
        }

        Check(await Completed(rankingEvent.Task) &&
              rankingEvent.Task.Result.GetProperty("rankings")[0].GetProperty("nickname").GetString() == "Viewer",
            "랭킹 이벤트 수신");

        var ranking = await client.RequestAsync("ranking.get", new Dictionary<string, object?>
        {
            ["period"] = "all",
            ["top"] = 5
        });
        Check(ranking.GetProperty("totalMessages").GetInt64() == 1 &&
              ranking.GetProperty("period").GetString() == "all", "랭킹 요청");
        var status = await client.RequestAsync("status.get");
        Check(status.GetProperty("platforms").GetArrayLength() == 4, "상태 요청");
        try
        {
            await client.RequestAsync("nope");
            Check(false, "모르는 요청 거부");
        }
        catch (HubRequestException exception)
        {
            Check(exception.Code == "unknown_request", "모르는 요청 거부");
        }
    }

    // Second run: the saved token signs in without another approval.
    await using (var client = new HubClient(Options()))
    {
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wasConnected = false;
        client.StateChanged += (state, _) =>
        {
            if (state == HubClientState.Connected)
            {
                wasConnected = true;
                connected.TrySetResult();
            }
            else if (wasConnected && state is HubClientState.Disconnected or HubClientState.WaitingForApproval)
            {
                dropped.TrySetResult();
            }
        };
        client.Start();
        Check(await Completed(connected.Task) && approvals == 1, "저장된 토큰으로 재연결(승인 창 없음)");

        // Revoke: the connection is dropped and the old token stops working.
        approve = false;
        host.Hub.Revoke(host.Hub.GetApps()[0].Id);
        Check(await Completed(dropped.Task), "연동 해제 시 연결 끊김");
        Check(host.Hub.GetApps().Count == 0, "연동 해제 후 목록에서 제거");
    }

    // A refused request is not repeated until Retry() is called, and a handler that throws
    // does not end the client.
    await using (var client = new HubClient(Options()))
    {
        var refusedState = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var twoChats = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = 0;
        client.StateChanged += (state, _) =>
        {
            if (state == HubClientState.Refused)
            {
                refusedState.TrySetResult();
            }
            else if (state == HubClientState.Connected)
            {
                connected.TrySetResult();
            }

            throw new InvalidOperationException("handler bug");
        };
        client.Chat += _ =>
        {
            if (Interlocked.Increment(ref received) >= 2)
            {
                twoChats.TrySetResult();
            }

            throw new InvalidOperationException("handler bug");
        };

        var before = approvals;
        client.Start();
        Check(await Completed(refusedState.Task) && approvals == before + 1, "거절되면 Refused 상태");
        await Task.Delay(TimeSpan.FromSeconds(4));
        Check(approvals == before + 1 && client.State == HubClientState.Refused, "거절 후 스스로 다시 묻지 않음");

        approve = true;
        client.Retry();
        Check(await Completed(connected.Task) && approvals == before + 2, "Retry 후 다시 승인 요청");

        host.Pipeline.Accept(new ChatEvent(StreamPlatform.Chzzk, "h1", "Handler1", "a", DateTimeOffset.Now));
        await host.Pipeline.FlushAsync();
        host.Pipeline.Accept(new ChatEvent(StreamPlatform.Chzzk, "h2", "Handler2", "b", DateTimeOffset.Now));
        await host.Pipeline.FlushAsync();
        Check(await Completed(twoChats.Task) && client.State == HubClientState.Connected, "핸들러 오류에도 연결 유지");

        approve = false;
        host.Hub.Revoke(host.Hub.GetApps()[0].Id);
    }

    // Without a token nothing but ping/auth is served.
    using (var socket = new System.Net.WebSockets.ClientWebSocket())
    {
        await socket.ConnectAsync(new Uri(host.HubUrl), CancellationToken.None);
        var hello = await ReceiveJsonAsync(socket);
        Check(hello.GetProperty("type").GetString() == "hello" &&
              hello.GetProperty("data").GetProperty("protocol").GetInt32() == 1, "허브 hello");
        await SendJsonAsync(socket, "{\"id\":\"1\",\"type\":\"ranking.get\"}");
        var refused = await ReceiveJsonAsync(socket);
        Check(!refused.GetProperty("ok").GetBoolean() &&
              refused.GetProperty("error").GetProperty("code").GetString() == "unauthorized", "인증 전 요청 거부");
        await SendJsonAsync(socket, "{\"id\":\"2\",\"type\":\"auth\",\"token\":\"wrong\"}");
        var wrong = await ReceiveJsonAsync(socket);
        Check(!wrong.GetProperty("ok").GetBoolean(), "틀린 토큰 거부");
        await SendJsonAsync(socket, "{\"id\":\"3\",\"type\":\"auth.request\",\"app\":{\"name\":\"Denied\",\"developer\":\"x\"}}");
        var denied = await ReceiveJsonAsync(socket);
        Check(denied.GetProperty("error").GetProperty("code").GetString() == "denied", "거절한 앱은 연결 안 됨");
    }

    // An app that goes away while its request is waiting takes the question back,
    // and the connection keeps answering other requests meanwhile.
    {
        ApprovalRequest? waiting = null;
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Hold(object? sender, ApprovalRequest request)
        {
            waiting = request;
            asked.TrySetResult();
        }

        host.Hub.ApprovalRequested += Hold;
        hold = true;
        using (var socket = new System.Net.WebSockets.ClientWebSocket())
        {
            await socket.ConnectAsync(new Uri(host.HubUrl), CancellationToken.None);
            await ReceiveJsonAsync(socket);
            await SendJsonAsync(socket, "{\"id\":\"1\",\"type\":\"auth.request\",\"app\":{\"name\":\"Leaver\",\"developer\":\"x\"}}");
            Check(await Completed(asked.Task), "승인 요청 전달");
            await SendJsonAsync(socket, "{\"id\":\"2\",\"type\":\"ping\"}");
            var pong = await ReceiveJsonAsync(socket);
            Check(pong.GetProperty("id").GetString() == "2" && pong.GetProperty("ok").GetBoolean(), "승인 대기 중에도 다른 요청 응답");
            await SendJsonAsync(socket, "{\"id\":\"3\",\"type\":\"auth.request\",\"app\":{\"name\":\"Leaver\",\"developer\":\"x\"}}");
            var busy = await ReceiveJsonAsync(socket);
            Check(busy.GetProperty("error").GetProperty("code").GetString() == "busy", "승인 대기 중 중복 요청은 busy");
            socket.Abort();
        }

        Check(waiting is not null && await Completed(waiting.Decision) && !waiting.Decision.Result,
            "요청한 앱이 사라지면 승인 요청 철회");
        host.Hub.ApprovalRequested -= Hold;
        hold = false;
    }

    // Server-sent events deliver the ranking immediately.
    using (var request = new HttpRequestMessage(HttpMethod.Get, "api/events?period=all"))
    using (var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead))
    await using (var stream = await response.Content.ReadAsStreamAsync())
    {
        using var reader = new StreamReader(stream);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var first = await reader.ReadLineAsync(timeout.Token);
        var second = await reader.ReadLineAsync(timeout.Token);
        Check(first == "event: ranking" && second is not null && second.StartsWith("data: {", StringComparison.Ordinal),
            "SSE 랭킹 이벤트");
    }

    var api = JsonDocument.Parse(await http.GetStringAsync("api/ranking?period=today&top=1&platform=twitch")).RootElement;
    Check(api.GetProperty("rankings").GetArrayLength() == 1 &&
          api.GetProperty("rankings")[0].GetProperty("platform").GetString() == "twitch" &&
          api.GetProperty("showPlatformIcons").GetBoolean(), "랭킹 JSON");

    // Official modes are closed until their IDs exist; YouTube never offers one.
    Check(host.Api.NotReadyReason(StreamPlatform.Chzzk) is not null &&
          host.Api.NotReadyReason(StreamPlatform.YouTube)!.Contains("비공식", StringComparison.Ordinal), "공식 연결 준비 상태");
    host.Store.UpdateSettings(settings =>
    {
        settings.Platform(StreamPlatform.YouTube).Mode = ConnectionMode.Official;
        settings.Platform(StreamPlatform.Twitch).Mode = ConnectionMode.Official;
        settings.Platform(StreamPlatform.Twitch).Enabled = true;
        settings.Platform(StreamPlatform.Chzzk).Enabled = true;
        settings.Platform(StreamPlatform.Chzzk).Target = "not a channel";
    });
    Check(host.Store.GetSettings().Platform(StreamPlatform.YouTube).Mode == ConnectionMode.Unofficial, "유튜브는 비공식 고정");
    await host.Platforms.ConnectEnabledAsync();
    var statuses = host.Platforms.GetStatuses();
    Check(statuses.First(status => status.Platform == StreamPlatform.Twitch).State == ConnectionState.Error,
        "준비 안 된 공식 연결은 오류로 안내");
    Check(statuses.First(status => status.Platform == StreamPlatform.Chzzk).State == ConnectionState.Error,
        "잘못된 채널 입력은 오류로 안내");

    // Saved logins round-trip through the protector.
    host.Tokens.Set(StreamPlatform.Twitch, new OAuthToken("access", "refresh", DateTimeOffset.UtcNow.AddHours(1), "1", "me"));
    var reread = new TokenStore(directory, new PlainProtector());
    Check(reread.Get(StreamPlatform.Twitch) is { AccessToken: "access", UserName: "me" }, "로그인 정보 저장·복원");
    Check(!File.ReadAllText(Path.Combine(directory, "logins.dat")).Contains("access", StringComparison.Ordinal),
        "로그인 정보는 보호기를 거쳐 저장");
}

static async Task<bool> Completed(Task task) =>
    await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(10))) == task;

static async Task<int> RawStatusAsync(int port, string hostHeader)
{
    using var client = new TcpClient();
    await client.ConnectAsync(System.Net.IPAddress.Loopback, port);
    await using var stream = client.GetStream();
    await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET /health HTTP/1.1\r\nHost: {hostHeader}\r\n\r\n"));
    using var reader = new StreamReader(stream, Encoding.ASCII);
    var line = await reader.ReadLineAsync() ?? string.Empty;
    var parts = line.Split(' ');
    return parts.Length > 1 && int.TryParse(parts[1], out var status) ? status : 0;
}

static async Task SendJsonAsync(System.Net.WebSockets.ClientWebSocket socket, string json) =>
    await socket.SendAsync(Encoding.UTF8.GetBytes(json), System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None);

static async Task<JsonElement> ReceiveJsonAsync(System.Net.WebSockets.ClientWebSocket socket)
{
    var buffer = new byte[16 * 1024];
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var result = await socket.ReceiveAsync(buffer, timeout.Token);
    return JsonDocument.Parse(buffer.AsMemory(0, result.Count)).RootElement.Clone();
}

/// <summary>Stands in for Windows DPAPI in tests: reversible, and not plain text on disk.</summary>
internal sealed class PlainProtector : ISecretProtector
{
    public byte[] Protect(byte[] plain) => plain.Select(value => (byte)(value ^ 0x5a)).ToArray();
    public byte[] Unprotect(byte[] encrypted) => encrypted.Select(value => (byte)(value ^ 0x5a)).ToArray();
}

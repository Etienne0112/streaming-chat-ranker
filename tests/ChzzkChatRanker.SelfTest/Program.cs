using ChzzkChatRanker.Core;
using ChzzkChatRanker.Core.Models;

var failures = new List<string>();

Check(ChannelInputParser.TryParse(
        "https://chzzk.naver.com/live/34ec0b2ab47576ed454c9cc3817e80b8", out var parsedId) &&
      parsedId == "34ec0b2ab47576ed454c9cc3817e80b8", "채널 URL 파싱");
Check(!ChannelInputParser.TryParse("https://chzzk.naver.com/invalid", out _), "잘못된 채널 URL 거부");

const string chatPayload =
    "{\"cmd\":93101,\"bdy\":[{\"profile\":\"{\\\"userIdHash\\\":\\\"user-1\\\",\\\"nickname\\\":\\\"테스터\\\",\\\"userRoleCode\\\":\\\"common_user\\\"}\",\"msgTypeCode\":1,\"msg\":\"안녕하세요\",\"msgTime\":1720000000000}]}";
var parsedChat = ChatProtocolParser.Parse(chatPayload);
Check(parsedChat.Chats.Count == 1, "채팅 배치 파싱");
Check(parsedChat.Chats.FirstOrDefault()?.Nickname == "테스터", "프로필 파싱");
Check(parsedChat.Chats.FirstOrDefault()?.Message == "안녕하세요", "메시지 파싱");
Check(ChatProtocolParser.Parse("{\"cmd\":0,\"ver\":\"2\"}").IsPing, "PING 파싱");

var testDirectory = Path.Combine(Path.GetTempPath(), "chzzk-ranker-selftest-" + Guid.NewGuid().ToString("N"));
try
{
    await using (var store = new StatsStore(testDirectory))
    {
        store.Record(new ChatMessage("one", "첫째", "common_user", "a", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        store.Record(new ChatMessage("one", "첫째", "common_user", "b", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        store.Record(new ChatMessage("two", "둘째", "common_user", "c", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        var snapshot = store.GetTodaySnapshot();
        Check(snapshot.TotalMessages == 3, "일별 총 채팅 집계");
        Check(snapshot.ParticipantCount == 2, "참여자 집계");
        Check(snapshot.Rankings[0].Nickname == "첫째" && snapshot.Rankings[0].Count == 2, "순위 정렬");

        await using var overlay = new OverlayServer(store.GetTodaySnapshot);
        overlay.Start(18191);
        using var http = new HttpClient();
        var stateJson = await http.GetStringAsync(overlay.BaseUrl + "api/state");
        var overlayHtml = await http.GetStringAsync(overlay.OverlayUrl);
        Check(stateJson.Contains("\"totalMessages\":3", StringComparison.Ordinal), "오버레이 상태 API");
        Check(overlayHtml.Contains("오늘의 채팅 랭킹", StringComparison.Ordinal), "오버레이 HTML");
    }
}
finally
{
    if (Directory.Exists(testDirectory) &&
        Path.GetFileName(testDirectory).StartsWith("chzzk-ranker-selftest-", StringComparison.Ordinal))
    {
        Directory.Delete(testDirectory, true);
    }
}

var liveIndex = Array.IndexOf(args, "--live");
if (liveIndex >= 0 && liveIndex + 1 < args.Length)
{
    var connected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var liveChatCount = 0;
    await using var liveClient = new ChzzkChatClient();
    liveClient.StatusChanged += (_, status) =>
    {
        Console.WriteLine($"LIVE PROBE: {status.Summary} - {status.Detail}");
        if (status.State == ConnectionState.Connected)
        {
            connected.TrySetResult(true);
        }
    };
    liveClient.ChatReceived += (_, chat) =>
    {
        Interlocked.Increment(ref liveChatCount);
        Console.WriteLine($"CHAT: {chat.Nickname}: {chat.Message}");
    };

    await liveClient.StartAsync(args[liveIndex + 1]);
    try
    {
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await Task.Delay(TimeSpan.FromSeconds(3));
        Check(liveChatCount > 0, "실시간 채팅 수신");
    }
    catch (TimeoutException)
    {
        failures.Add("실시간 채팅 서버 연결");
    }
    finally
    {
        await liveClient.StopAsync();
    }
}

if (failures.Count > 0)
{
    Console.Error.WriteLine("SELF TEST FAILED");
    foreach (var failure in failures)
    {
        Console.Error.WriteLine("- " + failure);
    }

    return 1;
}

Console.WriteLine("SELF TEST PASSED");
return 0;

void Check(bool condition, string name)
{
    if (!condition)
    {
        failures.Add(name);
    }
}

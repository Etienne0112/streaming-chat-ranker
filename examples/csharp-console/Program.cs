// Prints counted chats from Streaming Chat Ranker.
//   dotnet run
// HubClient.cs is the only file taken from Streaming Chat Ranker (see the .csproj).

using System.Text.Json;
using StreamingChatRanker.Client;

Console.OutputEncoding = System.Text.Encoding.UTF8;
var port = int.TryParse(Environment.GetEnvironmentVariable("HUB_PORT"), out var parsed) ? parsed : 0;

await using var client = new HubClient(new HubClientOptions
{
    AppName = "C# Chat Logger",
    Developer = "example",
    Description = "채팅을 콘솔에 출력하는 예제",
    TokenFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CSharpChatLoggerExample",
        "hub-token.txt"),
    Events = ["chat", "ranking"],
    FirstPort = port > 0 ? port : 17891,
    PortCount = port > 0 ? 1 : 10,
});

client.StateChanged += (state, detail) => Console.WriteLine($"[{state}] {detail}");
client.Chat += chat =>
{
    if (chat.Counted)
    {
        Console.WriteLine($"[{chat.Platform}] {chat.Nickname}: {chat.Text}");
    }
};
client.Ranking += ranking =>
{
    var rows = ranking.GetProperty("rankings");
    if (rows.GetArrayLength() > 0)
    {
        var first = rows[0];
        Console.WriteLine($"  현재 1위: {first.GetProperty("nickname").GetString()} ({first.GetProperty("count").GetInt64()}회)");
    }
};
client.Start();

Console.WriteLine("Ctrl+C로 끝냅니다.");
var stop = new TaskCompletionSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop.TrySetResult();
};
await stop.Task;

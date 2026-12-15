namespace ChatBossBattle.Game;

/// <summary>Command-line options. All of them are for testing; a normal start needs none.</summary>
public sealed class BossStartOptions
{
    /// <summary>Where boss.json and the images live. Null means %LOCALAPPDATA%\ChatBossBattle.</summary>
    public string? DataDirectory { get; private init; }

    /// <summary>The CHZZK Chat Ranker 1.x folder to import from once. Null means its default place.</summary>
    public string? LegacyDirectory { get; private init; }

    /// <summary>Overlay server port (default 17895).</summary>
    public int? Port { get; private init; }

    /// <summary>First port to look for Streaming Chat Ranker on (default 17891).</summary>
    public int? HubPort { get; private init; }

    /// <summary>Development check: show sample data, save each view as a PNG here, exit.</summary>
    public string? ScreenshotDirectory { get; private init; }

    public static string DefaultDataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ChatBossBattle");

    public static BossStartOptions Parse(string[] args, string? environmentDataDirectory = null)
    {
        var dataDirectory = environmentDataDirectory;
        string? legacyDirectory = null;
        string? screenshots = null;
        int? port = null;
        int? hubPort = null;
        for (var index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--data-dir" when index + 1 < args.Length:
                    dataDirectory = args[++index];
                    break;
                case "--legacy-dir" when index + 1 < args.Length:
                    legacyDirectory = args[++index];
                    break;
                case "--port" when index + 1 < args.Length && TryParsePort(args[index + 1], out var parsedPort):
                    port = parsedPort;
                    index++;
                    break;
                case "--hub-port" when index + 1 < args.Length && TryParsePort(args[index + 1], out var parsedHubPort):
                    hubPort = parsedHubPort;
                    index++;
                    break;
                case "--screenshot" when index + 1 < args.Length:
                    screenshots = args[++index];
                    break;
            }
        }

        return new BossStartOptions
        {
            DataDirectory = string.IsNullOrWhiteSpace(dataDirectory) ? null : Path.GetFullPath(dataDirectory),
            LegacyDirectory = string.IsNullOrWhiteSpace(legacyDirectory) ? null : Path.GetFullPath(legacyDirectory),
            Port = port,
            HubPort = hubPort,
            ScreenshotDirectory = string.IsNullOrWhiteSpace(screenshots) ? null : Path.GetFullPath(screenshots)
        };
    }

    private static bool TryParsePort(string text, out int port) =>
        int.TryParse(text, out port) && port is > 0 and < 65_536;
}

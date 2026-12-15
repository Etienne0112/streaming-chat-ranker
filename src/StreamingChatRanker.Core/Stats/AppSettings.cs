using StreamingChatRanker.Core.Platforms;

namespace StreamingChatRanker.Core.Stats;

public sealed class PlatformSettings
{
    public bool Enabled { get; set; }
    public ConnectionMode Mode { get; set; } = ConnectionMode.Unofficial;

    /// <summary>What the streamer typed: a channel address, handle or ID. Unused in official mode.</summary>
    public string Target { get; set; } = string.Empty;

    public PlatformSettings Clone() => new() { Enabled = Enabled, Mode = Mode, Target = Target };
}

public sealed class AppSettings
{
    public int Version { get; set; } = 1;

    /// <summary>Keyed by platform id ("chzzk", "soop", "twitch", "youtube").</summary>
    public Dictionary<string, PlatformSettings> Platforms { get; set; } = new(StringComparer.Ordinal);

    public bool AutoConnect { get; set; } = true;
    public bool CountingEnabled { get; set; } = true;
    public bool SpamProtectionEnabled { get; set; } = true;
    public double SpamCooldownSeconds { get; set; } = 2;
    public double BatchUpdateSeconds { get; set; } = 1;
    public bool ExcludeStreamer { get; set; } = true;
    public bool ExcludeHiddenChats { get; set; } = true;

    /// <summary>Nicknames or user IDs that never count, typically chat bots.</summary>
    public List<string> ExcludedNames { get; set; } = DefaultExcludedNames();

    /// <summary>The hour (0-23) a new ranking day starts, so a late-night stream stays one day.</summary>
    public int DayStartHour { get; set; }

    public string OverlayPeriod { get; set; } = "today";
    public int OverlayTop { get; set; } = 5;
    public bool OverlayShowPlatformIcons { get; set; } = true;

    /// <summary>Colors, font, size and the other looks of the ranking overlay.</summary>
    public OverlayStyle OverlayStyle { get; set; } = new();

    public bool CheckUpdatesOnStart { get; set; } = true;
    public DateTimeOffset? ImportedFromV1At { get; set; }

    public static List<string> DefaultExcludedNames() =>
        ["Nightbot", "StreamElements", "Streamlabs", "Moobot", "Fossabot"];

    public PlatformSettings Platform(StreamPlatform platform)
    {
        var id = PlatformInfo.Id(platform);
        if (!Platforms.TryGetValue(id, out var settings))
        {
            settings = new PlatformSettings();
            Platforms[id] = settings;
        }

        return settings;
    }

    public AppSettings Clone() => new()
    {
        Version = Version,
        Platforms = Platforms.ToDictionary(pair => pair.Key, pair => pair.Value.Clone(), StringComparer.Ordinal),
        AutoConnect = AutoConnect,
        CountingEnabled = CountingEnabled,
        SpamProtectionEnabled = SpamProtectionEnabled,
        SpamCooldownSeconds = SpamCooldownSeconds,
        BatchUpdateSeconds = BatchUpdateSeconds,
        ExcludeStreamer = ExcludeStreamer,
        ExcludeHiddenChats = ExcludeHiddenChats,
        ExcludedNames = [.. ExcludedNames],
        DayStartHour = DayStartHour,
        OverlayPeriod = OverlayPeriod,
        OverlayTop = OverlayTop,
        OverlayShowPlatformIcons = OverlayShowPlatformIcons,
        OverlayStyle = OverlayStyle.Clone(),
        CheckUpdatesOnStart = CheckUpdatesOnStart,
        ImportedFromV1At = ImportedFromV1At
    };

    public void Normalize()
    {
        Version = 1;
        Platforms ??= new Dictionary<string, PlatformSettings>(StringComparer.Ordinal);
        foreach (var platform in PlatformInfo.All)
        {
            var settings = Platform(platform);
            settings.Target = (settings.Target ?? string.Empty).Trim();
            if (!PlatformInfo.SupportsOfficial(platform))
            {
                settings.Mode = ConnectionMode.Unofficial;
            }
        }

        SpamCooldownSeconds = double.IsFinite(SpamCooldownSeconds) ? Math.Clamp(SpamCooldownSeconds, 0, 300) : 2;
        BatchUpdateSeconds = double.IsFinite(BatchUpdateSeconds) ? Math.Clamp(BatchUpdateSeconds, 1, 60) : 1;
        DayStartHour = Math.Clamp(DayStartHour, 0, 23);
        OverlayTop = Math.Clamp(OverlayTop, 1, 20);
        OverlayStyle ??= new OverlayStyle();
        OverlayStyle.Normalize();
        OverlayPeriod = RankingPeriods.TryParse(OverlayPeriod, out var period)
            ? RankingPeriods.Id(period)
            : "today";
        ExcludedNames = (ExcludedNames ?? [])
            .Select(name => (name ?? string.Empty).Trim())
            .Where(name => name.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(200)
            .ToList();
    }
}

public enum RankingPeriod
{
    Today,
    Week,
    Month,
    All
}

public static class RankingPeriods
{
    public static readonly IReadOnlyList<RankingPeriod> All =
        [RankingPeriod.Today, RankingPeriod.Week, RankingPeriod.Month, RankingPeriod.All];

    public static string Id(RankingPeriod period) => period switch
    {
        RankingPeriod.Today => "today",
        RankingPeriod.Week => "week",
        RankingPeriod.Month => "month",
        RankingPeriod.All => "all",
        _ => throw new ArgumentOutOfRangeException(nameof(period))
    };

    public static string Title(RankingPeriod period) => period switch
    {
        RankingPeriod.Today => "오늘",
        RankingPeriod.Week => "이번 주",
        RankingPeriod.Month => "이번 달",
        RankingPeriod.All => "전체",
        _ => throw new ArgumentOutOfRangeException(nameof(period))
    };

    public static bool TryParse(string? id, out RankingPeriod period)
    {
        switch (id?.Trim().ToLowerInvariant())
        {
            case "today":
            case "day":
                period = RankingPeriod.Today;
                return true;
            case "week":
                period = RankingPeriod.Week;
                return true;
            case "month":
                period = RankingPeriod.Month;
                return true;
            case "all":
            case "total":
                period = RankingPeriod.All;
                return true;
            default:
                period = RankingPeriod.Today;
                return false;
        }
    }
}

public sealed record RankEntry(
    int Rank,
    string UserKey,
    string Platform,
    string Nickname,
    long Count,
    DateTimeOffset LastChatAt);

public sealed record RankingSnapshot(
    string Period,
    string DateKey,
    string RangeStart,
    long TotalMessages,
    int ParticipantCount,
    IReadOnlyList<RankEntry> Rankings,
    long Revision);

/// <summary>A chat that passed every filter and counts toward the ranking.</summary>
public readonly record struct CountedChat(ChatEvent Chat, DateTimeOffset ReceivedAt);

public sealed class UserCount
{
    public string Nickname { get; set; } = string.Empty;
    public long Count { get; set; }
    public DateTimeOffset LastChatAt { get; set; }
}

public sealed class DayFile
{
    public int Version { get; set; } = 1;
    public string DateKey { get; set; } = string.Empty;
    public long TotalMessages { get; set; }
    public DateTimeOffset? FirstMessageAt { get; set; }
    public DateTimeOffset? LastMessageAt { get; set; }

    /// <summary>Keyed by user key, e.g. "twitch:12345".</summary>
    public Dictionary<string, UserCount> Users { get; set; } = new(StringComparer.Ordinal);
}

public sealed class TotalsFile
{
    public int Version { get; set; } = 1;

    /// <summary>The first day that is part of the all-time ranking.</summary>
    public string Since { get; set; } = string.Empty;

    public long TotalMessages { get; set; }
    public Dictionary<string, UserCount> Users { get; set; } = new(StringComparer.Ordinal);
}

namespace ChzzkChatRanker.Core.Models;

public sealed class AppDataDocument
{
    public int Version { get; set; } = 1;
    public AppConfig Config { get; set; } = new();
    public Dictionary<string, DayStats> Days { get; set; } = new(StringComparer.Ordinal);
}

public sealed class AppConfig
{
    public string ChannelInput { get; set; } = string.Empty;
    public bool AutoConnect { get; set; } = true;
}

public sealed class DayStats
{
    public int TotalMessages { get; set; }
    public DateTimeOffset? FirstMessageAt { get; set; }
    public DateTimeOffset? LastMessageAt { get; set; }
    public Dictionary<string, UserStats> Users { get; set; } = new(StringComparer.Ordinal);
}

public sealed class UserStats
{
    public string Nickname { get; set; } = string.Empty;
    public string UserRoleCode { get; set; } = string.Empty;
    public int Count { get; set; }
    public DateTimeOffset LastChatAt { get; set; }
}

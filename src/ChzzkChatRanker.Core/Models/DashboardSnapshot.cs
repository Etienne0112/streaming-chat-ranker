namespace ChzzkChatRanker.Core.Models;

public sealed record RankEntry(
    int Rank,
    string UserIdHash,
    string Nickname,
    int Count,
    DateTimeOffset LastChatAt);

public sealed record DashboardSnapshot(
    string DateKey,
    int TotalMessages,
    int ParticipantCount,
    IReadOnlyList<RankEntry> Rankings)
{
    public static DashboardSnapshot Empty(string dateKey) =>
        new(dateKey, 0, 0, Array.Empty<RankEntry>());
}

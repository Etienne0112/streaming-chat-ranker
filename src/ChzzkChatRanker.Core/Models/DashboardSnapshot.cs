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

public sealed record BossOverlaySnapshot(
    int StageNumber,
    string StageId,
    string Name,
    string Icon,
    int MaxHealth,
    int CurrentHealth,
    int DamagePerChat,
    double HealthRatio,
    bool IsDefeated,
    string DefeatedBy,
    double SecondsUntilNextStage,
    long? NextStageAtUnixMilliseconds,
    long EventSequence,
    string EventType,
    string LastAttacker,
    IReadOnlyList<string> LastAttackerNames,
    int LastAttackerCount,
    int LastDamage,
    int LastHitCount,
    int HitAnimationMilliseconds,
    string IdleImageFile,
    string HitImageFile,
    string DefeatedImageFile);

public sealed record OverlaySnapshot(
    long Revision,
    string DateKey,
    int TotalMessages,
    int ParticipantCount,
    IReadOnlyList<RankEntry> Rankings,
    bool RankingEnabled,
    bool BossEnabled,
    bool SpamProtectionEnabled,
    double BatchUpdateSeconds,
    BossOverlaySnapshot Boss);

public sealed record BatchApplyResult(
    OverlaySnapshot Snapshot,
    int ProcessedMessages,
    int AppliedBossHits);

using System.Text.Json.Serialization;

namespace ChzzkBattleArena.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter<CosmeticSlot>))]
public enum CosmeticSlot
{
    Head,
    Eyes,
    Nose,
    Mouth,
    Ears,
    Neck,
    Shirt,
    Pants
}

[JsonConverter(typeof(JsonStringEnumConverter<ArenaPhase>))]
public enum ArenaPhase
{
    Idle,
    Collecting,
    Ready,
    Running,
    Completed
}

[JsonConverter(typeof(JsonStringEnumConverter<BattleMode>))]
public enum BattleMode
{
    FreeForAll,
    Teams
}

[JsonConverter(typeof(JsonStringEnumConverter<ChatDisposition>))]
public enum ChatDisposition
{
    AddedToRoster,
    UpdatedCollectedParticipant,
    UpdatedRunningParticipant,
    IgnoredOutsideSession,
    IgnoredNotInRunningRoster,
    RejectedCapacity,
    RejectedInvalid
}

[JsonConverter(typeof(JsonStringEnumConverter<PersistenceLoadStatus>))]
public enum PersistenceLoadStatus
{
    CreatedNew,
    LoadedPrimary,
    RecoveredFromBackup
}

public sealed record ArenaChatInput(
    string UserId,
    string Nickname,
    string Message,
    DateTimeOffset? ReceivedAt = null);

public sealed record ArenaChatOutcome(
    ChatDisposition Disposition,
    string UserId,
    bool RosterChanged,
    int ParticipantCount);

public sealed record BattleStartRequest(
    BattleMode Mode,
    int TeamCount = 0,
    int? Seed = null);

public sealed record BattleResultSubmission(
    string BattleId,
    string? WinnerUserId = null,
    string? WinningTeamId = null);

public sealed record EquipmentAdminEdit(
    string UserId,
    CosmeticSlot Slot,
    string ItemId,
    string DisplayName,
    string ImageFile);

public sealed record EquippedCosmeticSnapshot(
    string ItemId,
    string DisplayName,
    CosmeticSlot Slot,
    string ImageFile,
    DateTimeOffset EquippedAt,
    string Source,
    string? BattleId);

public sealed record CosmeticAwardSnapshot(
    string AwardId,
    string RewardId,
    string DisplayName,
    CosmeticSlot Slot,
    string ImageFile,
    DateTimeOffset AwardedAt,
    string BattleId);

public sealed record UserProfileSnapshot(
    string UserId,
    string Nickname,
    IReadOnlyDictionary<CosmeticSlot, EquippedCosmeticSnapshot> Equipment,
    IReadOnlyList<CosmeticAwardSnapshot> AwardHistory);

public sealed record CollectionParticipantSnapshot(
    string UserId,
    string Nickname,
    string LastChat,
    DateTimeOffset JoinedAt,
    DateTimeOffset LastChatAt);

public sealed record CollectionSnapshot(
    string CollectionId,
    ArenaPhase Phase,
    DateTimeOffset StartedAt,
    DateTimeOffset? StoppedAt,
    IReadOnlyList<CollectionParticipantSnapshot> Participants);

public sealed record ArenaTeamSnapshot(
    string TeamId,
    string DisplayName,
    string Color,
    IReadOnlyList<string> MemberUserIds);

public sealed record BattleFighterSnapshot(
    string UserId,
    string Nickname,
    string LastChat,
    string? TeamId,
    string TeamColor,
    int MaximumHealth,
    int CurrentHealth,
    double SpawnX,
    double SpawnY,
    int InitialDirection,
    IReadOnlyDictionary<CosmeticSlot, EquippedCosmeticSnapshot> Equipment);

public sealed record BattleRewardSnapshot(
    string RewardId,
    string DisplayName,
    CosmeticSlot Slot,
    string ImageFile);

public sealed record RewardGrantSnapshot(
    string UserId,
    string Nickname,
    BattleRewardSnapshot Reward,
    string AwardId);

public sealed record BattleCompletionSnapshot(
    string BattleId,
    BattleMode Mode,
    string? WinnerUserId,
    string? WinningTeamId,
    DateTimeOffset CompletedAt,
    IReadOnlyList<RewardGrantSnapshot> RewardGrants,
    bool IsIdempotent);

public sealed record BattleSnapshot(
    string BattleId,
    string CollectionId,
    ArenaPhase Phase,
    BattleMode Mode,
    int TeamCount,
    int Seed,
    DateTimeOffset StartedAt,
    ArenaConfig Config,
    BattleRewardSnapshot? Reward,
    IReadOnlyList<ArenaTeamSnapshot> Teams,
    IReadOnlyList<BattleFighterSnapshot> Fighters,
    BattleCompletionSnapshot? Completion);

public sealed record ArenaSessionSnapshot(
    ArenaPhase Phase,
    CollectionSnapshot? Collection,
    BattleSnapshot? Battle);

public sealed record ArenaStateSnapshot(
    long Revision,
    ArenaConfig Config,
    ArenaSessionSnapshot Session,
    IReadOnlyList<UserProfileSnapshot> Profiles);

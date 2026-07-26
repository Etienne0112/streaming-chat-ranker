using ChzzkBattleArena.Core.Models;

namespace ChzzkBattleArena.Core;

internal sealed class ArenaDataDocument
{
    public int Version { get; set; } = ArenaStore.CurrentDocumentVersion;
    public long Revision { get; set; }
    public ArenaConfig Config { get; set; } = new();
    public Dictionary<string, UserProfileData> Profiles { get; set; } =
        new(StringComparer.Ordinal);
    public ArenaSessionData Session { get; set; } = new();
    public Dictionary<string, CompletedBattleData> CompletedBattles { get; set; } =
        new(StringComparer.Ordinal);
}

internal sealed class UserProfileData
{
    public string UserId { get; set; } = string.Empty;
    public string Nickname { get; set; } = string.Empty;
    public Dictionary<CosmeticSlot, EquippedCosmeticData> Equipment { get; set; } = [];
    public List<CosmeticAwardData> AwardHistory { get; set; } = [];
}

internal sealed class EquippedCosmeticData
{
    public string ItemId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public CosmeticSlot Slot { get; set; }
    public string ImageFile { get; set; } = string.Empty;
    public DateTimeOffset EquippedAt { get; set; }
    public string Source { get; set; } = "admin";
    public string? BattleId { get; set; }
}

internal sealed class CosmeticAwardData
{
    public string AwardId { get; set; } = string.Empty;
    public string RewardId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public CosmeticSlot Slot { get; set; }
    public string ImageFile { get; set; } = string.Empty;
    public DateTimeOffset AwardedAt { get; set; }
    public string BattleId { get; set; } = string.Empty;
}

internal sealed class ArenaSessionData
{
    public ArenaPhase Phase { get; set; } = ArenaPhase.Idle;
    public CollectionData? Collection { get; set; }
    public BattleData? Battle { get; set; }
}

internal sealed class CollectionData
{
    public string CollectionId { get; set; } = string.Empty;
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? StoppedAt { get; set; }
    public Dictionary<string, CollectionParticipantData> Participants { get; set; } =
        new(StringComparer.Ordinal);
}

internal sealed class CollectionParticipantData
{
    public string UserId { get; set; } = string.Empty;
    public string Nickname { get; set; } = string.Empty;
    public string LastChat { get; set; } = string.Empty;
    public DateTimeOffset JoinedAt { get; set; }
    public DateTimeOffset LastChatAt { get; set; }
}

internal sealed class BattleData
{
    public string BattleId { get; set; } = string.Empty;
    public string CollectionId { get; set; } = string.Empty;
    public BattleMode Mode { get; set; }
    public int TeamCount { get; set; }
    public int Seed { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public ArenaConfig Config { get; set; } = new();
    public BattleRewardSnapshot? Reward { get; set; }
    public List<BattleTeamData> Teams { get; set; } = [];
    public List<BattleFighterData> Fighters { get; set; } = [];
    public BattleCompletionData? Completion { get; set; }
}

internal sealed class BattleTeamData
{
    public string TeamId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Color { get; set; } = string.Empty;
    public List<string> MemberUserIds { get; set; } = [];
}

internal sealed class BattleFighterData
{
    public string UserId { get; set; } = string.Empty;
    public string Nickname { get; set; } = string.Empty;
    public string LastChat { get; set; } = string.Empty;
    public string? TeamId { get; set; }
    public string TeamColor { get; set; } = string.Empty;
    public int MaximumHealth { get; set; }
    public int CurrentHealth { get; set; }
    public double SpawnX { get; set; }
    public double SpawnY { get; set; }
    public int InitialDirection { get; set; }
    public Dictionary<CosmeticSlot, EquippedCosmeticData> Equipment { get; set; } = [];
}

internal sealed class BattleCompletionData
{
    public string BattleId { get; set; } = string.Empty;
    public BattleMode Mode { get; set; }
    public string? WinnerUserId { get; set; }
    public string? WinningTeamId { get; set; }
    public string SubmissionKey { get; set; } = string.Empty;
    public DateTimeOffset CompletedAt { get; set; }
    public List<RewardGrantData> RewardGrants { get; set; } = [];
}

internal sealed class RewardGrantData
{
    public string UserId { get; set; } = string.Empty;
    public string Nickname { get; set; } = string.Empty;
    public BattleRewardSnapshot Reward { get; set; } =
        new(string.Empty, string.Empty, CosmeticSlot.Head, string.Empty);
    public string AwardId { get; set; } = string.Empty;
}

internal sealed class CompletedBattleData
{
    public string BattleId { get; set; } = string.Empty;
    public BattleCompletionData Completion { get; set; } = new();
}

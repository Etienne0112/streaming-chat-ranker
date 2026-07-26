using System.Text.Json;
using ChzzkBattleArena.Core.Models;

namespace ChzzkBattleArena.Core;

public sealed partial class ArenaStore
{
    private ArenaStateSnapshot BuildStateSnapshotLocked()
    {
        CollectionSnapshot? collection = null;
        if (_document.Session.Collection is not null)
        {
            collection = BuildCollectionSnapshot(
                _document.Session.Collection,
                _document.Session.Phase is ArenaPhase.Collecting or ArenaPhase.Ready
                    ? _document.Session.Phase
                    : ArenaPhase.Ready);
        }

        var battle = _document.Session.Battle is null
            ? null
            : BuildBattleSnapshot(_document.Session.Battle, _document.Session.Phase);
        return new ArenaStateSnapshot(
            _document.Revision,
            CloneConfig(_document.Config),
            new ArenaSessionSnapshot(_document.Session.Phase, collection, battle),
            _document.Profiles.Values
                .OrderBy(profile => profile.Nickname, StringComparer.OrdinalIgnoreCase)
                .ThenBy(profile => profile.UserId, StringComparer.Ordinal)
                .Select(BuildProfileSnapshot)
                .ToArray());
    }

    private static CollectionSnapshot BuildCollectionSnapshot(
        CollectionData collection,
        ArenaPhase phase) =>
        new(
            collection.CollectionId,
            phase,
            collection.StartedAt,
            collection.StoppedAt,
            collection.Participants.Values
                .OrderBy(participant => participant.JoinedAt)
                .ThenBy(participant => participant.UserId, StringComparer.Ordinal)
                .Select(participant => new CollectionParticipantSnapshot(
                    participant.UserId,
                    participant.Nickname,
                    participant.LastChat,
                    participant.JoinedAt,
                    participant.LastChatAt))
                .ToArray());

    private static BattleSnapshot BuildBattleSnapshot(BattleData battle, ArenaPhase phase) =>
        new(
            battle.BattleId,
            battle.CollectionId,
            phase,
            battle.Mode,
            battle.TeamCount,
            battle.Seed,
            battle.StartedAt,
            CloneConfig(battle.Config),
            battle.Reward is null
                ? null
                : battle.Reward with { },
            battle.Teams.Select(team => new ArenaTeamSnapshot(
                    team.TeamId,
                    team.DisplayName,
                    team.Color,
                    team.MemberUserIds.ToArray()))
                .ToArray(),
            battle.Fighters.Select(fighter => new BattleFighterSnapshot(
                    fighter.UserId,
                    fighter.Nickname,
                    fighter.LastChat,
                    fighter.TeamId,
                    fighter.TeamColor,
                    fighter.MaximumHealth,
                    fighter.CurrentHealth,
                    fighter.SpawnX,
                    fighter.SpawnY,
                    fighter.InitialDirection,
                    BuildEquipmentSnapshot(fighter.Equipment)))
                .ToArray(),
            battle.Completion is null
                ? null
                : BuildCompletionSnapshot(battle.Completion, false));

    private static UserProfileSnapshot BuildProfileSnapshot(UserProfileData profile) =>
        new(
            profile.UserId,
            profile.Nickname,
            BuildEquipmentSnapshot(profile.Equipment),
            profile.AwardHistory
                .OrderBy(award => award.AwardedAt)
                .ThenBy(award => award.AwardId, StringComparer.Ordinal)
                .Select(award => new CosmeticAwardSnapshot(
                    award.AwardId,
                    award.RewardId,
                    award.DisplayName,
                    award.Slot,
                    award.ImageFile,
                    award.AwardedAt,
                    award.BattleId))
                .ToArray());

    private static IReadOnlyDictionary<CosmeticSlot, EquippedCosmeticSnapshot>
        BuildEquipmentSnapshot(
            IReadOnlyDictionary<CosmeticSlot, EquippedCosmeticData> equipment) =>
        equipment.ToDictionary(
            pair => pair.Key,
            pair => new EquippedCosmeticSnapshot(
                pair.Value.ItemId,
                pair.Value.DisplayName,
                pair.Value.Slot,
                pair.Value.ImageFile,
                pair.Value.EquippedAt,
                pair.Value.Source,
                pair.Value.BattleId));

    private static BattleCompletionSnapshot BuildCompletionSnapshot(
        BattleCompletionData completion,
        bool isIdempotent) =>
        new(
            completion.BattleId,
            completion.Mode,
            completion.WinnerUserId,
            completion.WinningTeamId,
            completion.CompletedAt,
            completion.RewardGrants.Select(grant => new RewardGrantSnapshot(
                    grant.UserId,
                    grant.Nickname,
                    grant.Reward with { },
                    grant.AwardId))
                .ToArray(),
            isIdempotent);

    private static Dictionary<CosmeticSlot, EquippedCosmeticData> CloneEquipment(
        IReadOnlyDictionary<CosmeticSlot, EquippedCosmeticData> source) =>
        source.ToDictionary(
            pair => pair.Key,
            pair => new EquippedCosmeticData
            {
                ItemId = pair.Value.ItemId,
                DisplayName = pair.Value.DisplayName,
                Slot = pair.Value.Slot,
                ImageFile = pair.Value.ImageFile,
                EquippedAt = pair.Value.EquippedAt,
                Source = pair.Value.Source,
                BattleId = pair.Value.BattleId
            });

    private static ArenaConfig CloneConfig(ArenaConfig config)
    {
        var json = JsonSerializer.Serialize(config, JsonOptions);
        return JsonSerializer.Deserialize<ArenaConfig>(json, JsonOptions) ?? new ArenaConfig();
    }
}

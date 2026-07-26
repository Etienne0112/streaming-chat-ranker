using ChzzkBattleArena.Core.Models;

namespace ChzzkBattleArena.Core;

public sealed partial class ArenaStore
{
    private void NormalizeDocument()
    {
        _document ??= new ArenaDataDocument();
        _document.Version = CurrentDocumentVersion;
        _document.Config = NormalizeConfig(_document.Config ?? new ArenaConfig());
        NormalizeProfiles();
        NormalizeSession();
        NormalizeCompletedBattles();
        _document.Revision = Math.Max(0, _document.Revision);
    }

    private void NormalizeProfiles()
    {
        var normalized = new Dictionary<string, UserProfileData>(StringComparer.Ordinal);
        foreach (var pair in _document.Profiles ??
                             new Dictionary<string, UserProfileData>())
        {
            var userId = NormalizeIdentifier(
                string.IsNullOrWhiteSpace(pair.Value?.UserId)
                    ? pair.Key
                    : pair.Value.UserId);
            if (string.IsNullOrWhiteSpace(userId) || pair.Value is null)
            {
                continue;
            }

            var profile = pair.Value;
            profile.UserId = userId;
            profile.Nickname = NormalizeNickname(profile.Nickname, userId);
            profile.Equipment = NormalizeEquipment(profile.Equipment);
            profile.AwardHistory = (profile.AwardHistory ?? [])
                .Where(award => award is not null &&
                                !string.IsNullOrWhiteSpace(award.RewardId))
                .Select(award =>
                {
                    award.AwardId = string.IsNullOrWhiteSpace(award.AwardId)
                        ? Guid.NewGuid().ToString("N")
                        : Truncate(award.AwardId.Trim(), 120);
                    award.RewardId = Truncate(award.RewardId.Trim(), 120);
                    award.DisplayName = string.IsNullOrWhiteSpace(award.DisplayName)
                        ? award.RewardId
                        : Truncate(award.DisplayName.Trim(), 120);
                    award.ImageFile = NormalizeAssetFilename(award.ImageFile);
                    award.BattleId = Truncate(award.BattleId?.Trim() ?? string.Empty, 120);
                    return award;
                })
                .OrderBy(award => award.AwardedAt)
                .ThenBy(award => award.AwardId, StringComparer.Ordinal)
                .TakeLast(1000)
                .ToList();
            normalized[userId] = profile;
        }

        _document.Profiles = normalized;
    }

    private void NormalizeSession()
    {
        _document.Session ??= new ArenaSessionData();
        var session = _document.Session;
        if (session.Collection is not null)
        {
            NormalizeCollection(session.Collection);
        }

        var battleValid = session.Battle is not null && NormalizeBattle(session.Battle);
        switch (session.Phase)
        {
            case ArenaPhase.Collecting:
            case ArenaPhase.Ready:
                session.Battle = null;
                if (session.Collection is null)
                {
                    session.Phase = ArenaPhase.Idle;
                }
                break;
            case ArenaPhase.Running:
                if (!battleValid || session.Battle?.Completion is not null)
                {
                    session.Battle = null;
                    session.Phase = session.Collection is null
                        ? ArenaPhase.Idle
                        : ArenaPhase.Ready;
                }
                break;
            case ArenaPhase.Completed:
                if (!battleValid || session.Battle?.Completion is null)
                {
                    session.Battle = null;
                    session.Phase = session.Collection is null
                        ? ArenaPhase.Idle
                        : ArenaPhase.Ready;
                }
                break;
            default:
                session.Phase = ArenaPhase.Idle;
                session.Collection = null;
                session.Battle = null;
                break;
        }
    }

    private void NormalizeCollection(CollectionData collection)
    {
        collection.CollectionId = string.IsNullOrWhiteSpace(collection.CollectionId)
            ? Guid.NewGuid().ToString("N")
            : Truncate(collection.CollectionId.Trim(), 120);
        if (collection.StartedAt == default)
        {
            collection.StartedAt = _utcNow();
        }

        var participants =
            new Dictionary<string, CollectionParticipantData>(StringComparer.Ordinal);
        foreach (var pair in collection.Participants ??
                             new Dictionary<string, CollectionParticipantData>())
        {
            if (pair.Value is null)
            {
                continue;
            }

            var userId = NormalizeIdentifier(
                string.IsNullOrWhiteSpace(pair.Value.UserId)
                    ? pair.Key
                    : pair.Value.UserId);
            if (string.IsNullOrWhiteSpace(userId))
            {
                continue;
            }

            var participant = pair.Value;
            participant.UserId = userId;
            participant.Nickname = NormalizeNickname(participant.Nickname, userId);
            participant.LastChat = Truncate(
                participant.LastChat?.Trim() ?? string.Empty,
                _document.Config.Avatar.MaximumChatCharacters);
            if (participant.JoinedAt == default)
            {
                participant.JoinedAt = collection.StartedAt;
            }

            if (participant.LastChatAt == default)
            {
                participant.LastChatAt = participant.JoinedAt;
            }

            participants[userId] = participant;
            UpsertProfileLocked(userId, participant.Nickname);
        }

        collection.Participants = participants.Values
            .OrderBy(participant => participant.JoinedAt)
            .ThenBy(participant => participant.UserId, StringComparer.Ordinal)
            .Take(MaximumBattleParticipants)
            .ToDictionary(
                participant => participant.UserId,
                participant => participant,
                StringComparer.Ordinal);
    }

    private bool NormalizeBattle(BattleData battle)
    {
        battle.BattleId = NormalizeIdentifier(battle.BattleId);
        battle.CollectionId = NormalizeIdentifier(battle.CollectionId);
        if (string.IsNullOrWhiteSpace(battle.BattleId) ||
            string.IsNullOrWhiteSpace(battle.CollectionId))
        {
            return false;
        }

        battle.Config = NormalizeConfig(battle.Config ?? CloneConfig(_document.Config));
        battle.Teams ??= [];
        battle.Fighters ??= [];
        var fighters = new List<BattleFighterData>();
        var fighterIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var fighter in battle.Fighters)
        {
            if (fighter is null)
            {
                continue;
            }

            fighter.UserId = NormalizeIdentifier(fighter.UserId);
            if (string.IsNullOrWhiteSpace(fighter.UserId) ||
                !fighterIds.Add(fighter.UserId))
            {
                continue;
            }

            fighter.Nickname = NormalizeNickname(fighter.Nickname, fighter.UserId);
            fighter.LastChat = Truncate(
                fighter.LastChat?.Trim() ?? string.Empty,
                battle.Config.Avatar.MaximumChatCharacters);
            fighter.TeamId = NormalizeOptionalIdentifier(fighter.TeamId);
            fighter.MaximumHealth = Math.Clamp(
                fighter.MaximumHealth <= 0
                    ? battle.Config.Avatar.MaximumHealth
                    : fighter.MaximumHealth,
                1,
                1_000_000);
            fighter.CurrentHealth = Math.Clamp(
                fighter.CurrentHealth,
                0,
                fighter.MaximumHealth);
            fighter.SpawnX = ClampFinite(
                fighter.SpawnX,
                0,
                Math.Max(0, battle.Config.Layout.Width - battle.Config.Avatar.Width),
                0);
            fighter.SpawnY = ClampFinite(
                fighter.SpawnY,
                0,
                Math.Max(0, battle.Config.Layout.Height - battle.Config.Avatar.Height),
                battle.Config.Avatar.SpawnMinimumY);
            fighter.InitialDirection = fighter.InitialDirection < 0 ? -1 : 1;
            fighter.Equipment = NormalizeEquipment(fighter.Equipment);
            fighters.Add(fighter);
            UpsertProfileLocked(fighter.UserId, fighter.Nickname);
            if (fighters.Count >= MaximumBattleParticipants)
            {
                break;
            }
        }

        battle.Fighters = fighters;
        if (fighters.Count == 0)
        {
            return false;
        }

        if (battle.Mode == BattleMode.FreeForAll)
        {
            battle.TeamCount = 0;
            battle.Teams = [];
            foreach (var fighter in fighters)
            {
                fighter.TeamId = null;
                fighter.TeamColor = string.Empty;
            }
        }
        else
        {
            var teams = new List<BattleTeamData>();
            var teamIds = new HashSet<string>(StringComparer.Ordinal);
            var assignedTeamIds = fighters
                .Select(fighter => fighter.TeamId)
                .Where(teamId => teamId is not null)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var team in battle.Teams)
            {
                if (team is null)
                {
                    continue;
                }

                team.TeamId = NormalizeIdentifier(team.TeamId);
                if (string.IsNullOrWhiteSpace(team.TeamId) ||
                    !assignedTeamIds.Contains(team.TeamId) ||
                    !teamIds.Add(team.TeamId))
                {
                    continue;
                }

                team.DisplayName = string.IsNullOrWhiteSpace(team.DisplayName)
                    ? team.TeamId
                    : Truncate(team.DisplayName.Trim(), 80);
                team.Color = string.IsNullOrWhiteSpace(team.Color)
                    ? "#FFFFFF"
                    : Truncate(team.Color.Trim(), 32);
                team.MemberUserIds = (team.MemberUserIds ?? [])
                    .Select(NormalizeIdentifier)
                    .Where(fighterIds.Contains)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                teams.Add(team);
            }

            battle.Teams = teams;
            battle.TeamCount = teams.Count;
            if (teams.Count < 2 ||
                fighters.Any(fighter =>
                    string.IsNullOrWhiteSpace(fighter.TeamId) ||
                    !teamIds.Contains(fighter.TeamId)))
            {
                return false;
            }

            foreach (var fighter in fighters)
            {
                var team = teams.First(item => item.TeamId == fighter.TeamId);
                fighter.TeamColor = team.Color;
                if (!team.MemberUserIds.Contains(fighter.UserId, StringComparer.Ordinal))
                {
                    team.MemberUserIds.Add(fighter.UserId);
                }
            }
        }

        battle.Reward = NormalizeRewardSnapshot(battle.Reward);
        if (battle.Completion is not null)
        {
            NormalizeCompletion(battle.Completion, battle.BattleId, battle.Mode);
        }

        return true;
    }

    private void NormalizeCompletedBattles()
    {
        var completed = new Dictionary<string, CompletedBattleData>(StringComparer.Ordinal);
        foreach (var pair in _document.CompletedBattles ??
                             new Dictionary<string, CompletedBattleData>())
        {
            if (pair.Value?.Completion is null)
            {
                continue;
            }

            var battleId = NormalizeIdentifier(
                string.IsNullOrWhiteSpace(pair.Value.BattleId)
                    ? pair.Key
                    : pair.Value.BattleId);
            if (string.IsNullOrWhiteSpace(battleId))
            {
                continue;
            }

            pair.Value.BattleId = battleId;
            NormalizeCompletion(
                pair.Value.Completion,
                battleId,
                pair.Value.Completion.Mode);
            if (string.IsNullOrWhiteSpace(pair.Value.Completion.SubmissionKey))
            {
                continue;
            }

            completed[battleId] = pair.Value;
        }

        _document.CompletedBattles = completed;
        TrimCompletedBattlesLocked();
    }

    private static void NormalizeCompletion(
        BattleCompletionData completion,
        string battleId,
        BattleMode mode)
    {
        completion.BattleId = battleId;
        completion.Mode = mode;
        completion.WinnerUserId = NormalizeOptionalIdentifier(completion.WinnerUserId);
        completion.WinningTeamId = NormalizeOptionalIdentifier(completion.WinningTeamId);
        completion.SubmissionKey = mode == BattleMode.FreeForAll
            ? completion.WinnerUserId is null ? string.Empty : "ffa:" + completion.WinnerUserId
            : completion.WinningTeamId is null ? string.Empty : "team:" + completion.WinningTeamId;
        completion.RewardGrants = (completion.RewardGrants ?? [])
            .Where(grant => grant is not null &&
                            !string.IsNullOrWhiteSpace(grant.UserId))
            .Select(grant =>
            {
                grant.UserId = NormalizeIdentifier(grant.UserId);
                grant.Nickname = NormalizeNickname(grant.Nickname, grant.UserId);
                grant.AwardId = string.IsNullOrWhiteSpace(grant.AwardId)
                    ? Guid.NewGuid().ToString("N")
                    : Truncate(grant.AwardId.Trim(), 120);
                grant.Reward = NormalizeRewardSnapshot(grant.Reward) ??
                               new BattleRewardSnapshot(
                                   "unknown",
                                   "알 수 없는 보상",
                                   CosmeticSlot.Head,
                                   string.Empty);
                return grant;
            })
            .ToList();
    }

    private static BattleRewardSnapshot? NormalizeRewardSnapshot(
        BattleRewardSnapshot? reward)
    {
        if (reward is null || string.IsNullOrWhiteSpace(reward.RewardId))
        {
            return null;
        }

        return new BattleRewardSnapshot(
            Truncate(reward.RewardId.Trim(), 120),
            string.IsNullOrWhiteSpace(reward.DisplayName)
                ? reward.RewardId.Trim()
                : Truncate(reward.DisplayName.Trim(), 120),
            Enum.IsDefined(reward.Slot) ? reward.Slot : CosmeticSlot.Head,
            NormalizeAssetFilename(reward.ImageFile));
    }

    private static Dictionary<CosmeticSlot, EquippedCosmeticData> NormalizeEquipment(
        Dictionary<CosmeticSlot, EquippedCosmeticData>? equipment)
    {
        var normalized = new Dictionary<CosmeticSlot, EquippedCosmeticData>();
        foreach (var pair in equipment ?? [])
        {
            var item = pair.Value;
            if (item is null ||
                !Enum.IsDefined(pair.Key) ||
                string.IsNullOrWhiteSpace(item.ItemId))
            {
                continue;
            }

            item.Slot = pair.Key;
            item.ItemId = Truncate(item.ItemId.Trim(), 120);
            item.DisplayName = string.IsNullOrWhiteSpace(item.DisplayName)
                ? item.ItemId
                : Truncate(item.DisplayName.Trim(), 120);
            item.ImageFile = NormalizeAssetFilename(item.ImageFile);
            item.Source = string.IsNullOrWhiteSpace(item.Source)
                ? "admin"
                : Truncate(item.Source.Trim(), 40);
            item.BattleId = NormalizeOptionalIdentifier(item.BattleId);
            normalized[pair.Key] = item;
        }

        return normalized;
    }

    private static ArenaConfig NormalizeConfig(ArenaConfig config)
    {
        var defaults = new ArenaConfig();
        config.Layout ??= defaults.Layout;
        config.Layout.Width = Math.Clamp(config.Layout.Width, 320, 7680);
        config.Layout.Height = Math.Clamp(config.Layout.Height, 180, 4320);
        config.Layout.ReservedArea ??= new ArenaRectangle();
        var reserved = config.Layout.ReservedArea;
        reserved.X = ClampFinite(reserved.X, 0, config.Layout.Width, 0);
        reserved.Y = ClampFinite(reserved.Y, 0, config.Layout.Height, 0);
        reserved.Width = ClampFinite(
            reserved.Width,
            0,
            config.Layout.Width - reserved.X,
            0);
        reserved.Height = ClampFinite(
            reserved.Height,
            0,
            config.Layout.Height - reserved.Y,
            0);

        config.Physics ??= defaults.Physics;
        var physics = config.Physics;
        physics.FixedStepSeconds = ClampFinite(
            physics.FixedStepSeconds,
            1d / 240d,
            1d / 15d,
            1d / 60d);
        physics.Gravity = ClampFinite(physics.Gravity, 0, 20_000, 1900);
        physics.MinimumHorizontalSpeed = ClampFinite(
            physics.MinimumHorizontalSpeed,
            1,
            5000,
            90);
        physics.MaximumHorizontalSpeed = ClampFinite(
            physics.MaximumHorizontalSpeed,
            physics.MinimumHorizontalSpeed,
            5000,
            Math.Max(physics.MinimumHorizontalSpeed, 170));
        physics.MinimumCollisionDamage = Math.Clamp(
            physics.MinimumCollisionDamage,
            0,
            1_000_000);
        physics.MaximumCollisionDamage = Math.Clamp(
            physics.MaximumCollisionDamage,
            physics.MinimumCollisionDamage,
            1_000_000);
        physics.CollisionKnockback = ClampFinite(
            physics.CollisionKnockback,
            0,
            20_000,
            150);
        physics.CollisionCooldownMilliseconds = Math.Clamp(
            physics.CollisionCooldownMilliseconds,
            0,
            60_000);
        physics.WallBounceFactor = ClampFinite(
            physics.WallBounceFactor,
            0.01,
            2,
            1);
        physics.FighterBounceFactor = ClampFinite(
            physics.FighterBounceFactor,
            0.01,
            2,
            1);
        physics.MaximumBattleSeconds = Math.Clamp(
            physics.MaximumBattleSeconds,
            10,
            86_400);

        config.Avatar ??= defaults.Avatar;
        var avatar = config.Avatar;
        avatar.MaximumHealth = Math.Clamp(avatar.MaximumHealth, 1, 1_000_000);
        avatar.Width = ClampFinite(
            avatar.Width,
            4,
            config.Layout.Width,
            48);
        avatar.Height = ClampFinite(
            avatar.Height,
            4,
            config.Layout.Height,
            64);
        avatar.SpawnMinimumY = ClampFinite(
            avatar.SpawnMinimumY,
            0,
            Math.Max(0, config.Layout.Height - avatar.Height),
            16);
        avatar.SpawnMaximumY = ClampFinite(
            avatar.SpawnMaximumY,
            avatar.SpawnMinimumY,
            Math.Max(avatar.SpawnMinimumY, config.Layout.Height - avatar.Height),
            Math.Max(avatar.SpawnMinimumY, 260));
        avatar.MaximumNicknameCharacters = Math.Clamp(
            avatar.MaximumNicknameCharacters,
            1,
            80);
        avatar.MaximumChatCharacters = Math.Clamp(
            avatar.MaximumChatCharacters,
            1,
            500);
        avatar.ChatDisplayMilliseconds = Math.Clamp(
            avatar.ChatDisplayMilliseconds,
            250,
            120_000);
        avatar.SpawnProtectionMilliseconds = Math.Clamp(
            avatar.SpawnProtectionMilliseconds,
            0,
            120_000);

        config.Assets ??= defaults.Assets;
        config.Assets.BackgroundImageFile =
            NormalizeAssetFilename(config.Assets.BackgroundImageFile);
        config.Assets.AvatarBaseImageFile =
            NormalizeAssetFilename(config.Assets.AvatarBaseImageFile);
        config.Assets.TileImageFile =
            NormalizeAssetFilename(config.Assets.TileImageFile);
        config.Assets.HealthBarFrameImageFile =
            NormalizeAssetFilename(config.Assets.HealthBarFrameImageFile);
        config.Assets.HealthBarFillImageFile =
            NormalizeAssetFilename(config.Assets.HealthBarFillImageFile);

        var platforms = config.Platforms ?? [];
        if (platforms.Count == 0)
        {
            platforms = PlatformConfig.CreateDefaults();
        }

        var platformIds = new HashSet<string>(StringComparer.Ordinal);
        config.Platforms = platforms
            .Where(platform => platform is not null)
            .Select(platform =>
            {
                platform.Id = string.IsNullOrWhiteSpace(platform.Id)
                    ? Guid.NewGuid().ToString("N")
                    : Truncate(platform.Id.Trim(), 120);
                while (!platformIds.Add(platform.Id))
                {
                    platform.Id = Guid.NewGuid().ToString("N");
                }

                platform.X = ClampFinite(platform.X, 0, config.Layout.Width, 0);
                platform.Y = ClampFinite(platform.Y, 0, config.Layout.Height, 0);
                platform.Width = ClampFinite(
                    platform.Width,
                    1,
                    config.Layout.Width - platform.X,
                    1);
                platform.Height = ClampFinite(
                    platform.Height,
                    1,
                    config.Layout.Height - platform.Y,
                    1);
                platform.TileImageFile = NormalizeAssetFilename(platform.TileImageFile);
                return platform;
            })
            .Take(200)
            .ToList();

        config.TeamColors = (config.TeamColors ?? [])
            .Where(color => !string.IsNullOrWhiteSpace(color))
            .Select(color => Truncate(color.Trim(), 32))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(64)
            .ToList();
        if (config.TeamColors.Count == 0)
        {
            config.TeamColors = defaults.TeamColors;
        }

        var rewardIds = new HashSet<string>(StringComparer.Ordinal);
        config.Rewards = (config.Rewards ?? [])
            .Where(reward => reward is not null &&
                             !string.IsNullOrWhiteSpace(reward.Id))
            .Select(reward =>
            {
                reward.Id = Truncate(reward.Id.Trim(), 120);
                reward.DisplayName = string.IsNullOrWhiteSpace(reward.DisplayName)
                    ? reward.Id
                    : Truncate(reward.DisplayName.Trim(), 120);
                reward.Slot = Enum.IsDefined(reward.Slot)
                    ? reward.Slot
                    : CosmeticSlot.Head;
                reward.ImageFile = NormalizeAssetFilename(reward.ImageFile);
                return reward;
            })
            .Where(reward => rewardIds.Add(reward.Id))
            .Take(500)
            .ToList();
        config.ActiveRewardId = config.ActiveRewardId?.Trim() ?? string.Empty;
        if (!config.Rewards.Any(reward =>
                reward.Enabled &&
                string.Equals(
                    reward.Id,
                    config.ActiveRewardId,
                    StringComparison.Ordinal)))
        {
            config.ActiveRewardId =
                config.Rewards.FirstOrDefault(reward => reward.Enabled)?.Id ?? string.Empty;
        }

        return config;
    }

    private static void ValidateAssetFilenames(ArenaConfig config)
    {
        if (config.Assets is not null)
        {
            ValidateAssetFilename(
                config.Assets.BackgroundImageFile,
                nameof(config.Assets.BackgroundImageFile));
            ValidateAssetFilename(
                config.Assets.AvatarBaseImageFile,
                nameof(config.Assets.AvatarBaseImageFile));
            ValidateAssetFilename(
                config.Assets.TileImageFile,
                nameof(config.Assets.TileImageFile));
            ValidateAssetFilename(
                config.Assets.HealthBarFrameImageFile,
                nameof(config.Assets.HealthBarFrameImageFile));
            ValidateAssetFilename(
                config.Assets.HealthBarFillImageFile,
                nameof(config.Assets.HealthBarFillImageFile));
        }

        foreach (var platform in config.Platforms ?? [])
        {
            if (platform is not null)
            {
                ValidateAssetFilename(
                    platform.TileImageFile,
                    nameof(platform.TileImageFile));
            }
        }

        foreach (var reward in config.Rewards ?? [])
        {
            if (reward is not null)
            {
                ValidateAssetFilename(reward.ImageFile, nameof(reward.ImageFile));
            }
        }
    }

    private static void ValidateAssetFilename(string? value, string parameterName)
    {
        if (!IsSafeAssetFilename(value))
        {
            throw new ArgumentException(
                "이미지 경로에는 에셋 폴더 안의 파일 이름만 사용할 수 있습니다.",
                parameterName);
        }
    }

    private static bool IsSafeAssetFilename(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        var trimmed = value.Trim();
        return !Path.IsPathRooted(trimmed) &&
               !trimmed.Contains('/') &&
               !trimmed.Contains('\\') &&
               trimmed is not "." and not ".." &&
               trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
    }

    private static string NormalizeAssetFilename(string? value) =>
        IsSafeAssetFilename(value) ? value?.Trim() ?? string.Empty : string.Empty;

    private static string NormalizeIdentifier(string? value) =>
        Truncate(value?.Trim() ?? string.Empty, 200);

    private static string? NormalizeOptionalIdentifier(string? value)
    {
        var normalized = NormalizeIdentifier(value);
        return string.IsNullOrWhiteSpace(normalized) ? null : normalized;
    }

    private static string NormalizeNickname(string? nickname, string fallback) =>
        string.IsNullOrWhiteSpace(nickname)
            ? Truncate(fallback, 80)
            : Truncate(nickname.Trim(), 80);

    private static string Truncate(string value, int maximumLength) =>
        value.Length <= maximumLength ? value : value[..maximumLength];

    private static double ClampFinite(
        double value,
        double minimum,
        double maximum,
        double fallback)
    {
        if (!double.IsFinite(value))
        {
            value = fallback;
        }

        if (maximum < minimum)
        {
            maximum = minimum;
        }

        return Math.Clamp(value, minimum, maximum);
    }
}

using System.Text.Json;
using System.Text.Json.Serialization;
using ChzzkBattleArena.Core.Models;

namespace ChzzkBattleArena.Core;

public sealed partial class ArenaStore
{
    public const int CurrentDocumentVersion = 2;
    public const int MaximumBattleParticipants = 500;
    public static readonly TimeSpan ChatPersistenceInterval = TimeSpan.FromSeconds(1);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _gate = new();
    private readonly string _filePath;
    private readonly string _backupFilePath;
    private readonly IArenaRandomFactory _randomFactory;
    private readonly Func<DateTimeOffset> _utcNow;
    private ArenaDataDocument _document;
    private bool _persistencePending;
    private DateTimeOffset _persistenceDueAt;

    public ArenaStore(
        string dataDirectory,
        IArenaRandomFactory? randomFactory = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        DataDirectory = Path.GetFullPath(dataDirectory);
        Directory.CreateDirectory(DataDirectory);
        _filePath = Path.Combine(DataDirectory, "battle-arena.json");
        _backupFilePath = Path.Combine(DataDirectory, "battle-arena.backup.json");
        _randomFactory = randomFactory ?? new DefaultArenaRandomFactory();
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        (_document, LoadStatus) = LoadDocument(_filePath, _backupFilePath);
        NormalizeDocument();
    }

    public string DataDirectory { get; }
    public string DataFilePath => _filePath;
    public PersistenceLoadStatus LoadStatus { get; }

    public ArenaConfig GetConfig()
    {
        lock (_gate)
        {
            return CloneConfig(_document.Config);
        }
    }

    public ArenaStateSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            return BuildStateSnapshotLocked();
        }
    }

    public UserProfileSnapshot? GetProfile(string userId)
    {
        var normalizedUserId = NormalizeIdentifier(userId);
        lock (_gate)
        {
            return _document.Profiles.TryGetValue(normalizedUserId, out var profile)
                ? BuildProfileSnapshot(profile)
                : null;
        }
    }

    public bool Flush()
    {
        lock (_gate)
        {
            if (!_persistencePending)
            {
                return false;
            }

            PersistLocked();
            return true;
        }
    }

    public bool FlushIfDue()
    {
        lock (_gate)
        {
            if (!_persistencePending || _utcNow() < _persistenceDueAt)
            {
                return false;
            }

            PersistLocked();
            return true;
        }
    }

    public void SaveConfig(ArenaConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        ValidateAssetFilenames(config);
        var cloned = NormalizeConfig(CloneConfig(config));

        lock (_gate)
        {
            _document.Config = cloned;
            MutatedLocked();
        }
    }

    public CollectionSnapshot StartCollection()
    {
        lock (_gate)
        {
            if (_document.Session.Phase == ArenaPhase.Running)
            {
                throw new InvalidOperationException("진행 중인 전투가 끝나기 전에는 새 집계를 시작할 수 없습니다.");
            }

            if (_document.Session.Phase == ArenaPhase.Ready)
            {
                throw new InvalidOperationException(
                    "집계를 마친 참가자 명단이 있습니다. 전투를 시작하거나 로비를 초기화해 주세요.");
            }

            if (_document.Session.Phase == ArenaPhase.Collecting &&
                _document.Session.Collection is not null)
            {
                return BuildCollectionSnapshot(_document.Session.Collection, ArenaPhase.Collecting);
            }

            var now = _utcNow();
            _document.Session = new ArenaSessionData
            {
                Phase = ArenaPhase.Collecting,
                Collection = new CollectionData
                {
                    CollectionId = Guid.NewGuid().ToString("N"),
                    StartedAt = now
                }
            };
            MutatedLocked();
            return BuildCollectionSnapshot(
                _document.Session.Collection,
                ArenaPhase.Collecting);
        }
    }

    public CollectionSnapshot StopCollection()
    {
        lock (_gate)
        {
            if (_document.Session.Phase == ArenaPhase.Ready &&
                _document.Session.Collection is not null)
            {
                return BuildCollectionSnapshot(_document.Session.Collection, ArenaPhase.Ready);
            }

            if (_document.Session.Phase != ArenaPhase.Collecting ||
                _document.Session.Collection is null)
            {
                throw new InvalidOperationException("현재 참가자를 집계하고 있지 않습니다.");
            }

            _document.Session.Collection.StoppedAt = _utcNow();
            _document.Session.Phase = ArenaPhase.Ready;
            MutatedLocked();
            return BuildCollectionSnapshot(_document.Session.Collection, ArenaPhase.Ready);
        }
    }

    public ArenaStateSnapshot ResetSession(bool allowRunning = false)
    {
        lock (_gate)
        {
            if (_document.Session.Phase == ArenaPhase.Running && !allowRunning)
            {
                throw new InvalidOperationException(
                    "진행 중인 전투를 초기화하려면 allowRunning을 true로 지정해야 합니다.");
            }

            _document.Session = new ArenaSessionData { Phase = ArenaPhase.Idle };
            MutatedLocked();
            return BuildStateSnapshotLocked();
        }
    }

    public ArenaChatOutcome HandleChat(ArenaChatInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var userId = NormalizeIdentifier(input.UserId);
        if (string.IsNullOrWhiteSpace(userId) ||
            string.IsNullOrWhiteSpace(input.Nickname))
        {
            return new ArenaChatOutcome(
                ChatDisposition.RejectedInvalid,
                userId,
                false,
                GetParticipantCount());
        }

        lock (_gate)
        {
            var nickname = Truncate(input.Nickname.Trim(), 80);
            var chat = Truncate(
                input.Message?.Trim() ?? string.Empty,
                _document.Config.Avatar.MaximumChatCharacters);
            var receivedAt = input.ReceivedAt ?? _utcNow();

            if (_document.Session.Phase == ArenaPhase.Collecting &&
                _document.Session.Collection is not null)
            {
                var collection = _document.Session.Collection;
                var added = !collection.Participants.TryGetValue(userId, out var participant);
                if (added)
                {
                    if (collection.Participants.Count >= MaximumBattleParticipants)
                    {
                        return new ArenaChatOutcome(
                            ChatDisposition.RejectedCapacity,
                            userId,
                            false,
                            collection.Participants.Count);
                    }

                    participant = new CollectionParticipantData
                    {
                        UserId = userId,
                        Nickname = nickname,
                        JoinedAt = receivedAt
                    };
                    collection.Participants[userId] = participant;
                }

                participant!.Nickname = nickname;
                participant.LastChat = chat;
                participant.LastChatAt = receivedAt;
                UpsertProfileLocked(userId, nickname);
                MutatedLocked(deferPersistence: true);
                return new ArenaChatOutcome(
                    added
                        ? ChatDisposition.AddedToRoster
                        : ChatDisposition.UpdatedCollectedParticipant,
                    userId,
                    added,
                    collection.Participants.Count);
            }

            if (_document.Session.Phase == ArenaPhase.Running &&
                _document.Session.Battle is not null)
            {
                var fighter = _document.Session.Battle.Fighters.FirstOrDefault(
                    item => string.Equals(item.UserId, userId, StringComparison.Ordinal));
                if (fighter is null)
                {
                    return new ArenaChatOutcome(
                        ChatDisposition.IgnoredNotInRunningRoster,
                        userId,
                        false,
                        _document.Session.Battle.Fighters.Count);
                }

                fighter.Nickname = nickname;
                fighter.LastChat = chat;
                UpsertProfileLocked(userId, nickname);
                MutatedLocked(deferPersistence: true);
                return new ArenaChatOutcome(
                    ChatDisposition.UpdatedRunningParticipant,
                    userId,
                    false,
                    _document.Session.Battle.Fighters.Count);
            }

            return new ArenaChatOutcome(
                ChatDisposition.IgnoredOutsideSession,
                userId,
                false,
                GetParticipantCountLocked());
        }
    }

    public BattleSnapshot StartBattle(BattleStartRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (_gate)
        {
            if (_document.Session.Phase != ArenaPhase.Ready ||
                _document.Session.Collection is null)
            {
                throw new InvalidOperationException("집계를 종료한 뒤에 전투를 시작할 수 있습니다.");
            }

            var collection = _document.Session.Collection;
            if (collection.Participants.Count < 1)
            {
                throw new InvalidOperationException("전투에 참가할 채팅 참여자가 없습니다.");
            }
            if (collection.Participants.Count > MaximumBattleParticipants)
            {
                throw new InvalidOperationException(
                    $"한 전투에는 최대 {MaximumBattleParticipants:N0}명까지 참가할 수 있습니다.");
            }

            var teamCount = ValidateAndResolveTeamCount(
                request.Mode,
                request.TeamCount,
                collection.Participants.Count);
            var seed = request.Seed ?? _randomFactory.CreateSeed();
            var random = _randomFactory.Create(seed);
            var config = CloneConfig(_document.Config);
            var participants = collection.Participants.Values
                .OrderBy(item => item.JoinedAt)
                .ThenBy(item => item.UserId, StringComparer.Ordinal)
                .ToList();
            var assignments = BuildTeamAssignments(
                participants,
                request.Mode,
                teamCount,
                config,
                random);
            var battleId = Guid.NewGuid().ToString("N");
            var battle = new BattleData
            {
                BattleId = battleId,
                CollectionId = collection.CollectionId,
                Mode = request.Mode,
                TeamCount = teamCount,
                Seed = seed,
                StartedAt = _utcNow(),
                Config = config,
                Reward = ResolveActiveReward(config),
                Teams = assignments.Teams
            };

            foreach (var participant in participants)
            {
                var profile = UpsertProfileLocked(participant.UserId, participant.Nickname);
                assignments.TeamByUserId.TryGetValue(participant.UserId, out var team);
                var maximumSpawnX = Math.Max(
                    1,
                    (int)Math.Floor(config.Layout.Width - config.Avatar.Width));
                var minimumSpawnY = (int)Math.Floor(config.Avatar.SpawnMinimumY);
                var maximumSpawnY = Math.Max(
                    minimumSpawnY + 1,
                    (int)Math.Ceiling(config.Avatar.SpawnMaximumY) + 1);
                battle.Fighters.Add(new BattleFighterData
                {
                    UserId = participant.UserId,
                    Nickname = participant.Nickname,
                    LastChat = participant.LastChat,
                    TeamId = team?.TeamId,
                    TeamColor = team?.Color ?? string.Empty,
                    MaximumHealth = config.Avatar.MaximumHealth,
                    CurrentHealth = config.Avatar.MaximumHealth,
                    SpawnX = random.Next(0, maximumSpawnX),
                    SpawnY = random.Next(minimumSpawnY, maximumSpawnY),
                    InitialDirection = random.Next(0, 2) == 0 ? -1 : 1,
                    Equipment = CloneEquipment(profile.Equipment)
                });
            }

            _document.Session.Battle = battle;
            _document.Session.Phase = ArenaPhase.Running;
            MutatedLocked();
            return BuildBattleSnapshot(battle, ArenaPhase.Running);
        }
    }

    public BattleCompletionSnapshot SubmitResult(BattleResultSubmission submission)
    {
        ArgumentNullException.ThrowIfNull(submission);
        var battleId = NormalizeIdentifier(submission.BattleId);
        if (string.IsNullOrWhiteSpace(battleId))
        {
            throw new ArgumentException("전투 ID가 필요합니다.", nameof(submission));
        }

        lock (_gate)
        {
            if (_document.CompletedBattles.TryGetValue(battleId, out var completed))
            {
                var retryKey = BuildSubmissionKey(completed.Completion.Mode, submission);
                if (!string.Equals(
                        completed.Completion.SubmissionKey,
                        retryKey,
                        StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        "이미 완료된 전투에 기존 결과와 다른 결과를 제출할 수 없습니다.");
                }

                return BuildCompletionSnapshot(completed.Completion, true);
            }

            var battle = _document.Session.Battle;
            if (_document.Session.Phase != ArenaPhase.Running ||
                battle is null)
            {
                throw new InvalidOperationException("결과를 제출할 진행 중 전투가 없습니다.");
            }

            if (!string.Equals(battle.BattleId, battleId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("현재 진행 중인 전투와 전투 ID가 다릅니다.");
            }

            var submissionKey = BuildSubmissionKey(battle.Mode, submission);
            var recipients = ValidateAndResolveRecipients(battle, submission);
            var completedAt = _utcNow();
            var completion = new BattleCompletionData
            {
                BattleId = battle.BattleId,
                Mode = battle.Mode,
                WinnerUserId = NormalizeOptionalIdentifier(submission.WinnerUserId),
                WinningTeamId = NormalizeOptionalIdentifier(submission.WinningTeamId),
                SubmissionKey = submissionKey,
                CompletedAt = completedAt
            };

            if (battle.Reward is not null)
            {
                foreach (var fighter in recipients)
                {
                    completion.RewardGrants.Add(
                        AwardRewardLocked(fighter, battle.Reward, battle.BattleId, completedAt));
                }
            }

            battle.Completion = completion;
            _document.Session.Phase = ArenaPhase.Completed;
            _document.CompletedBattles[battle.BattleId] = new CompletedBattleData
            {
                BattleId = battle.BattleId,
                Completion = completion
            };
            TrimCompletedBattlesLocked();
            MutatedLocked();
            return BuildCompletionSnapshot(completion, false);
        }
    }

    public UserProfileSnapshot SetEquipment(EquipmentAdminEdit edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        var userId = NormalizeIdentifier(edit.UserId);
        if (string.IsNullOrWhiteSpace(userId) ||
            string.IsNullOrWhiteSpace(edit.ItemId) ||
            string.IsNullOrWhiteSpace(edit.DisplayName))
        {
            throw new ArgumentException("사용자, 아이템 ID, 표시 이름이 필요합니다.", nameof(edit));
        }

        ValidateAssetFilename(edit.ImageFile, nameof(edit.ImageFile));
        lock (_gate)
        {
            if (!_document.Profiles.TryGetValue(userId, out var profile))
            {
                throw new KeyNotFoundException("장비를 수정할 참가자 프로필이 없습니다.");
            }

            profile.Equipment[edit.Slot] = new EquippedCosmeticData
            {
                ItemId = Truncate(edit.ItemId.Trim(), 120),
                DisplayName = Truncate(edit.DisplayName.Trim(), 120),
                Slot = edit.Slot,
                ImageFile = edit.ImageFile.Trim(),
                EquippedAt = _utcNow(),
                Source = "admin"
            };
            MutatedLocked();
            return BuildProfileSnapshot(profile);
        }
    }

    public bool RemoveEquipment(string userId, CosmeticSlot slot)
    {
        var normalizedUserId = NormalizeIdentifier(userId);
        lock (_gate)
        {
            if (!_document.Profiles.TryGetValue(normalizedUserId, out var profile) ||
                !profile.Equipment.Remove(slot))
            {
                return false;
            }

            MutatedLocked();
            return true;
        }
    }

    private int GetParticipantCount()
    {
        lock (_gate)
        {
            return GetParticipantCountLocked();
        }
    }

    private int GetParticipantCountLocked() =>
        _document.Session.Phase == ArenaPhase.Running
            ? _document.Session.Battle?.Fighters.Count ?? 0
            : _document.Session.Collection?.Participants.Count ?? 0;

    private UserProfileData UpsertProfileLocked(string userId, string nickname)
    {
        if (!_document.Profiles.TryGetValue(userId, out var profile))
        {
            profile = new UserProfileData { UserId = userId };
            _document.Profiles[userId] = profile;
        }

        profile.Nickname = nickname;
        return profile;
    }

    private RewardGrantData AwardRewardLocked(
        BattleFighterData fighter,
        BattleRewardSnapshot reward,
        string battleId,
        DateTimeOffset awardedAt)
    {
        var profile = UpsertProfileLocked(fighter.UserId, fighter.Nickname);
        var award = new CosmeticAwardData
        {
            AwardId = Guid.NewGuid().ToString("N"),
            RewardId = reward.RewardId,
            DisplayName = reward.DisplayName,
            Slot = reward.Slot,
            ImageFile = reward.ImageFile,
            AwardedAt = awardedAt,
            BattleId = battleId
        };
        profile.AwardHistory.Add(award);
        profile.Equipment[reward.Slot] = new EquippedCosmeticData
        {
            ItemId = reward.RewardId,
            DisplayName = reward.DisplayName,
            Slot = reward.Slot,
            ImageFile = reward.ImageFile,
            EquippedAt = awardedAt,
            Source = "reward",
            BattleId = battleId
        };
        return new RewardGrantData
        {
            UserId = fighter.UserId,
            Nickname = fighter.Nickname,
            Reward = reward,
            AwardId = award.AwardId
        };
    }

    private static IReadOnlyList<BattleFighterData> ValidateAndResolveRecipients(
        BattleData battle,
        BattleResultSubmission submission)
    {
        var winnerUserId = NormalizeOptionalIdentifier(submission.WinnerUserId);
        var winningTeamId = NormalizeOptionalIdentifier(submission.WinningTeamId);
        if (battle.Mode == BattleMode.FreeForAll)
        {
            if (winnerUserId is null || winningTeamId is not null)
            {
                throw new ArgumentException(
                    "개인전 결과에는 승리한 참가자 ID만 필요합니다.",
                    nameof(submission));
            }

            var winner = battle.Fighters.FirstOrDefault(
                fighter => string.Equals(
                    fighter.UserId,
                    winnerUserId,
                    StringComparison.Ordinal));
            return winner is null
                ? throw new ArgumentException(
                    "승리한 참가자가 현재 전투 명단에 없습니다.",
                    nameof(submission))
                : [winner];
        }

        if (winningTeamId is null || winnerUserId is not null)
        {
            throw new ArgumentException(
                "팀전 결과에는 승리한 팀 ID만 필요합니다.",
                nameof(submission));
        }

        if (!battle.Teams.Any(team => string.Equals(
                team.TeamId,
                winningTeamId,
                StringComparison.Ordinal)))
        {
            throw new ArgumentException(
                "승리한 팀이 현재 전투에 없습니다.",
                nameof(submission));
        }

        return battle.Fighters
            .Where(fighter => string.Equals(
                fighter.TeamId,
                winningTeamId,
                StringComparison.Ordinal))
            .ToArray();
    }

    private static string BuildSubmissionKey(
        BattleMode mode,
        BattleResultSubmission submission)
    {
        var winnerUserId = NormalizeOptionalIdentifier(submission.WinnerUserId);
        var winningTeamId = NormalizeOptionalIdentifier(submission.WinningTeamId);
        return mode switch
        {
            BattleMode.FreeForAll when winnerUserId is not null && winningTeamId is null =>
                "ffa:" + winnerUserId,
            BattleMode.Teams when winningTeamId is not null && winnerUserId is null =>
                "team:" + winningTeamId,
            BattleMode.FreeForAll => throw new ArgumentException(
                "개인전 결과 형식이 올바르지 않습니다.",
                nameof(submission)),
            _ => throw new ArgumentException(
                "팀전 결과 형식이 올바르지 않습니다.",
                nameof(submission))
        };
    }

    private static int ValidateAndResolveTeamCount(
        BattleMode mode,
        int requestedTeamCount,
        int participantCount)
    {
        if (mode == BattleMode.FreeForAll)
        {
            if (requestedTeamCount is not 0 and not 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(requestedTeamCount),
                    "개인전에는 팀 수를 지정하지 않습니다.");
            }

            return 0;
        }

        if (requestedTeamCount < 2 || requestedTeamCount > participantCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(requestedTeamCount),
                "팀 수는 2 이상, 참가자 수 이하여야 합니다.");
        }

        return requestedTeamCount;
    }

    private static TeamAssignmentResult BuildTeamAssignments(
        IReadOnlyList<CollectionParticipantData> participants,
        BattleMode mode,
        int teamCount,
        ArenaConfig config,
        IArenaRandomSource random)
    {
        if (mode == BattleMode.FreeForAll)
        {
            return new TeamAssignmentResult([], new Dictionary<string, BattleTeamData>());
        }

        var colors = config.TeamColors;
        var teams = Enumerable.Range(0, teamCount)
            .Select(index => new BattleTeamData
            {
                TeamId = $"team-{index + 1}",
                DisplayName = $"{index + 1}팀",
                Color = colors[index % colors.Count]
            })
            .ToList();
        var shuffled = participants.ToList();
        for (var index = shuffled.Count - 1; index > 0; index--)
        {
            var swapIndex = random.Next(0, index + 1);
            (shuffled[index], shuffled[swapIndex]) = (shuffled[swapIndex], shuffled[index]);
        }

        var teamByUserId = new Dictionary<string, BattleTeamData>(StringComparer.Ordinal);
        for (var index = 0; index < shuffled.Count; index++)
        {
            var team = teams[index % teams.Count];
            var participant = shuffled[index];
            team.MemberUserIds.Add(participant.UserId);
            teamByUserId[participant.UserId] = team;
        }

        return new TeamAssignmentResult(teams, teamByUserId);
    }

    private static BattleRewardSnapshot? ResolveActiveReward(ArenaConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.ActiveRewardId))
        {
            return null;
        }

        var reward = config.Rewards.FirstOrDefault(
            item => item.Enabled &&
                    string.Equals(
                        item.Id,
                        config.ActiveRewardId,
                        StringComparison.Ordinal));
        return reward is null
            ? null
            : new BattleRewardSnapshot(
                reward.Id,
                reward.DisplayName,
                reward.Slot,
                reward.ImageFile);
    }

    private void MutatedLocked(bool deferPersistence = false)
    {
        _document.Revision++;
        var now = _utcNow();
        if (!_persistencePending)
        {
            _persistencePending = true;
            _persistenceDueAt = deferPersistence
                ? now.Add(ChatPersistenceInterval)
                : now;
        }

        if (!deferPersistence || now >= _persistenceDueAt)
        {
            PersistLocked();
        }
    }

    private void PersistLocked()
    {
        SaveDocumentLocked();
        _persistencePending = false;
        _persistenceDueAt = default;
    }

    private void TrimCompletedBattlesLocked()
    {
        const int maximumHistory = 100;
        if (_document.CompletedBattles.Count <= maximumHistory)
        {
            return;
        }

        foreach (var id in _document.CompletedBattles.Values
                     .OrderByDescending(item => item.Completion.CompletedAt)
                     .Skip(maximumHistory)
                     .Select(item => item.BattleId)
                     .ToArray())
        {
            _document.CompletedBattles.Remove(id);
        }
    }

    private sealed record TeamAssignmentResult(
        List<BattleTeamData> Teams,
        Dictionary<string, BattleTeamData> TeamByUserId);
}

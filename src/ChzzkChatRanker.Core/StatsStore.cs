using System.Text.Json;
using ChzzkChatRanker.Core.Models;

namespace ChzzkChatRanker.Core;

public sealed class StatsStore : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private readonly object _gate = new();
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly string _filePath;
    private readonly TimeZoneInfo _koreaTimeZone;
    private AppDataDocument _document;
    private DashboardSnapshot? _cachedDashboard;
    private CancellationTokenSource? _pendingSave;
    private readonly HashSet<Task> _saveTasks = [];
    private bool _disposed;

    public StatsStore(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        Directory.CreateDirectory(dataDirectory);
        DataDirectory = dataDirectory;
        BossAssetDirectory = Path.Combine(dataDirectory, "boss-assets");
        Directory.CreateDirectory(BossAssetDirectory);
        _filePath = Path.Combine(dataDirectory, "chat-stats.json");
        _koreaTimeZone = ResolveKoreaTimeZone();
        _document = LoadDocument(_filePath);

        lock (_gate)
        {
            NormalizeDocumentLocked();
            PruneOldDaysLocked();
            EnsureBossProgressLocked();
            NormalizeBossPauseLocked(
                TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, _koreaTimeZone));
        }
    }

    public string DataDirectory { get; }
    public string BossAssetDirectory { get; }

    public AppConfig GetConfig()
    {
        lock (_gate)
        {
            return CloneConfig(_document.Config);
        }
    }

    public ChatProcessingOptions GetProcessingOptions()
    {
        lock (_gate)
        {
            return new ChatProcessingOptions(
                _document.Config.RankingEnabled,
                _document.Config.BossEnabled,
                _document.Config.SpamProtectionEnabled,
                _document.Config.SpamCooldownSeconds,
                _document.Config.BatchUpdateSeconds);
        }
    }

    public void SaveConfig(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        lock (_gate)
        {
            var koreaNow = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, _koreaTimeZone);
            var wasBossEnabled = _document.Config.BossEnabled;
            if (wasBossEnabled)
            {
                AdvanceBossIfDueLocked(koreaNow);
            }

            var previousStage = GetCurrentStageLocked();
            var previousStageId = previousStage.Id;
            var previousHealthRatio = previousStage.MaxHealth <= 0
                ? 1d
                : (double)_document.BossProgress.CurrentHealth / previousStage.MaxHealth;

            _document.Config = NormalizeConfig(CloneConfig(config));
            EnsureBossProgressLocked();
            var currentStage = GetCurrentStageLocked();
            if (!_document.BossProgress.IsDefeated && currentStage.Id == previousStageId)
            {
                _document.BossProgress.CurrentHealth = Math.Clamp(
                    (int)Math.Ceiling(previousHealthRatio * currentStage.MaxHealth),
                    1,
                    currentStage.MaxHealth);
            }
            else
            {
                _document.BossProgress.CurrentHealth = Math.Clamp(
                    _document.BossProgress.CurrentHealth,
                    _document.BossProgress.IsDefeated ? 0 : 1,
                    currentStage.MaxHealth);
            }

            if (wasBossEnabled && !_document.Config.BossEnabled)
            {
                PauseBossLocked(koreaNow);
            }
            else if (!wasBossEnabled && _document.Config.BossEnabled)
            {
                ResumeBossLocked(koreaNow);
            }
            else
            {
                NormalizeBossPauseLocked(koreaNow);
            }

            _document.StateRevision++;
            ScheduleSaveLocked();
        }
    }

    public void UpdateConnectionConfig(string channelInput, bool autoConnect)
    {
        lock (_gate)
        {
            _document.Config.ChannelInput = channelInput.Trim();
            _document.Config.AutoConnect = autoConnect;
            ScheduleSaveLocked();
        }
    }

    public BatchApplyResult ApplyBatch(
        IReadOnlyList<ChatMessage> messages,
        DateTimeOffset? receivedAt = null)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var timestamp = receivedAt ?? DateTimeOffset.UtcNow;
        return ApplyBatch(
            messages.Select(message => new QueuedChatMessage(message, timestamp)).ToArray(),
            timestamp);
    }

    public BatchApplyResult ApplyBatch(
        IReadOnlyList<QueuedChatMessage> messages,
        DateTimeOffset? appliedAt = null)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var now = appliedAt ?? DateTimeOffset.UtcNow;
        var koreaNow = TimeZoneInfo.ConvertTime(now, _koreaTimeZone);
        var dateKey = koreaNow.ToString("yyyy-MM-dd");

        lock (_gate)
        {
            var changed = AdvanceBossIfDueLocked(koreaNow);
            var appliedBossHits = 0;

            if (_document.Config.RankingEnabled && messages.Count > 0)
            {
                foreach (var queued in messages)
                {
                    var message = queued.Message;
                    var messageTime = TimeZoneInfo.ConvertTime(queued.ReceivedAt, _koreaTimeZone);
                    var messageDateKey = messageTime.ToString("yyyy-MM-dd");
                    if (!_document.Days.TryGetValue(messageDateKey, out var day))
                    {
                        day = new DayStats();
                        _document.Days[messageDateKey] = day;
                    }

                    if (!day.Users.TryGetValue(message.UserIdHash, out var user))
                    {
                        user = new UserStats();
                        day.Users[message.UserIdHash] = user;
                    }

                    user.Nickname = message.Nickname;
                    user.UserRoleCode = message.UserRoleCode;
                    user.Count++;
                    if (messageTime > user.LastChatAt)
                    {
                        user.LastChatAt = messageTime;
                    }

                    day.TotalMessages++;
                    if (day.FirstMessageAt is null || messageTime < day.FirstMessageAt)
                    {
                        day.FirstMessageAt = messageTime;
                    }

                    if (day.LastMessageAt is null || messageTime > day.LastMessageAt)
                    {
                        day.LastMessageAt = messageTime;
                    }
                }

                _cachedDashboard = null;
                changed = true;
            }

            if (_document.Config.BossEnabled &&
                messages.Count > 0 &&
                !_document.BossProgress.IsDefeated)
            {
                var stage = GetCurrentStageLocked();
                var totalDamage = 0;
                var lastAttacker = string.Empty;
                var attackerIds = new HashSet<string>(StringComparer.Ordinal);
                var displayedAttackers = new List<string>(2);
                var attackerCount = 0;

                foreach (var queued in messages)
                {
                    if (_document.BossProgress.IsDefeated)
                    {
                        break;
                    }

                    var message = queued.Message;
                    var actualDamage = Math.Min(stage.DamagePerChat, _document.BossProgress.CurrentHealth);
                    _document.BossProgress.CurrentHealth -= actualDamage;
                    totalDamage += actualDamage;
                    appliedBossHits++;
                    lastAttacker = message.Nickname;
                    var attackerKey = string.IsNullOrWhiteSpace(message.UserIdHash)
                        ? "nickname:" + message.Nickname
                        : message.UserIdHash;
                    if (attackerIds.Add(attackerKey))
                    {
                        attackerCount++;
                        if (displayedAttackers.Count < 2)
                        {
                            displayedAttackers.Add(
                                string.IsNullOrWhiteSpace(message.Nickname) ? "익명" : message.Nickname);
                        }
                    }

                    if (_document.BossProgress.CurrentHealth <= 0)
                    {
                        _document.BossProgress.CurrentHealth = 0;
                        _document.BossProgress.IsDefeated = true;
                        _document.BossProgress.DefeatedAt = koreaNow;
                        _document.BossProgress.NextStageAt =
                            koreaNow
                                .AddMilliseconds(_document.Config.HitAnimationMilliseconds)
                                .AddSeconds(_document.Config.NextStageDelaySeconds);
                        _document.BossProgress.PausedNextStageSeconds = null;
                        _document.BossProgress.DefeatedBy = message.Nickname;
                    }
                }

                if (appliedBossHits > 0)
                {
                    _document.BossProgress.EventSequence++;
                    _document.BossProgress.LastEventType =
                        _document.BossProgress.IsDefeated ? "defeated" : "hit";
                    _document.BossProgress.LastAttacker = lastAttacker;
                    _document.BossProgress.LastAttackerNames = displayedAttackers;
                    _document.BossProgress.LastAttackerCount = attackerCount;
                    _document.BossProgress.LastDamage = totalDamage;
                    _document.BossProgress.LastHitCount = appliedBossHits;
                    _document.BossProgress.LastEventAt = koreaNow;
                    changed = true;
                }
            }

            if (changed)
            {
                _document.StateRevision++;
                ScheduleSaveLocked();
            }

            return new BatchApplyResult(
                CreateOverlaySnapshotLocked(dateKey, koreaNow),
                messages.Count,
                appliedBossHits);
        }
    }

    public DashboardSnapshot GetTodaySnapshot(DateTimeOffset? now = null)
    {
        var koreaNow = TimeZoneInfo.ConvertTime(now ?? DateTimeOffset.UtcNow, _koreaTimeZone);
        var dateKey = koreaNow.ToString("yyyy-MM-dd");
        lock (_gate)
        {
            return CreateDashboardSnapshotLocked(dateKey);
        }
    }

    public OverlaySnapshot GetOverlaySnapshot(DateTimeOffset? now = null)
    {
        var koreaNow = TimeZoneInfo.ConvertTime(now ?? DateTimeOffset.UtcNow, _koreaTimeZone);
        var dateKey = koreaNow.ToString("yyyy-MM-dd");
        lock (_gate)
        {
            if (!_disposed && AdvanceBossIfDueLocked(koreaNow))
            {
                ScheduleSaveLocked();
            }

            return CreateOverlaySnapshotLocked(dateKey, koreaNow);
        }
    }

    public void ResetToday()
    {
        var dateKey = GetTodayKey();
        lock (_gate)
        {
            if (_document.Days.Remove(dateKey))
            {
                _cachedDashboard = null;
                _document.StateRevision++;
                ScheduleSaveLocked();
            }
        }
    }

    public OverlaySnapshot ResetBoss(DateTimeOffset? now = null)
    {
        var koreaNow = TimeZoneInfo.ConvertTime(now ?? DateTimeOffset.UtcNow, _koreaTimeZone);
        var dateKey = koreaNow.ToString("yyyy-MM-dd");
        lock (_gate)
        {
            var first = _document.Config.BossStages[0];
            _document.BossProgress.CurrentStageId = first.Id;
            _document.BossProgress.CurrentHealth = first.MaxHealth;
            _document.BossProgress.StageNumber = 1;
            _document.BossProgress.Cycle = 0;
            _document.BossProgress.IsDefeated = false;
            _document.BossProgress.DefeatedAt = null;
            _document.BossProgress.NextStageAt = null;
            _document.BossProgress.PausedNextStageSeconds = null;
            _document.BossProgress.DefeatedBy = string.Empty;
            _document.BossProgress.EventSequence++;
            _document.BossProgress.LastEventType = "spawn";
            _document.BossProgress.LastAttacker = string.Empty;
            _document.BossProgress.LastAttackerNames = [];
            _document.BossProgress.LastAttackerCount = 0;
            _document.BossProgress.LastDamage = 0;
            _document.BossProgress.LastHitCount = 0;
            _document.BossProgress.LastEventAt = koreaNow;
            _document.StateRevision++;
            ScheduleSaveLocked();
            return CreateOverlaySnapshotLocked(dateKey, koreaNow);
        }
    }

    public async Task SaveNowAsync(CancellationToken cancellationToken = default)
    {
        await _saveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string json;
            lock (_gate)
            {
                json = JsonSerializer.Serialize(_document, JsonOptions);
            }

            var temporaryPath = _filePath + ".tmp";
            await File.WriteAllTextAsync(temporaryPath, json, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, _filePath, true);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private OverlaySnapshot CreateOverlaySnapshotLocked(string dateKey, DateTimeOffset koreaNow)
    {
        var dashboard = CreateDashboardSnapshotLocked(dateKey);
        var boss = CreateBossSnapshotLocked(koreaNow);
        return new OverlaySnapshot(
            _document.StateRevision,
            dashboard.DateKey,
            dashboard.TotalMessages,
            dashboard.ParticipantCount,
            dashboard.Rankings,
            _document.Config.RankingEnabled,
            _document.Config.BossEnabled,
            _document.Config.SpamProtectionEnabled,
            _document.Config.BatchUpdateSeconds,
            boss);
    }

    private DashboardSnapshot CreateDashboardSnapshotLocked(string dateKey)
    {
        if (_cachedDashboard?.DateKey == dateKey)
        {
            return _cachedDashboard;
        }

        if (!_document.Days.TryGetValue(dateKey, out var day))
        {
            _cachedDashboard = DashboardSnapshot.Empty(dateKey);
            return _cachedDashboard;
        }

        var rankings = day.Users
            .Where(pair => pair.Value.Count > 0)
            .OrderByDescending(pair => pair.Value.Count)
            .ThenBy(pair => pair.Value.LastChatAt)
            .ThenBy(pair => pair.Value.Nickname, StringComparer.OrdinalIgnoreCase)
            .Select((pair, index) => new RankEntry(
                index + 1,
                pair.Key,
                pair.Value.Nickname,
                pair.Value.Count,
                pair.Value.LastChatAt))
            .ToArray();

        _cachedDashboard = new DashboardSnapshot(dateKey, day.TotalMessages, rankings.Length, rankings);
        return _cachedDashboard;
    }

    private BossOverlaySnapshot CreateBossSnapshotLocked(DateTimeOffset koreaNow)
    {
        var stage = GetCurrentStageLocked();
        var secondsUntilNextStage = 0d;
        if (_document.BossProgress.IsDefeated && _document.BossProgress.NextStageAt is { } nextStageAt)
        {
            secondsUntilNextStage = Math.Max(0, (nextStageAt - koreaNow).TotalSeconds);
        }

        return new BossOverlaySnapshot(
            _document.BossProgress.StageNumber,
            stage.Id,
            stage.Name,
            stage.Icon,
            stage.MaxHealth,
            _document.BossProgress.CurrentHealth,
            stage.DamagePerChat,
            stage.MaxHealth == 0 ? 0 : (double)_document.BossProgress.CurrentHealth / stage.MaxHealth,
            _document.BossProgress.IsDefeated,
            _document.BossProgress.DefeatedBy,
            secondsUntilNextStage,
            _document.BossProgress.NextStageAt?.ToUnixTimeMilliseconds(),
            _document.BossProgress.EventSequence,
            _document.BossProgress.LastEventType,
            _document.BossProgress.LastAttacker,
            _document.BossProgress.LastAttackerNames.ToArray(),
            _document.BossProgress.LastAttackerCount,
            _document.BossProgress.LastDamage,
            _document.BossProgress.LastHitCount,
            _document.Config.HitAnimationMilliseconds,
            stage.IdleImageFile,
            stage.HitImageFile,
            stage.DefeatedImageFile);
    }

    private bool AdvanceBossIfDueLocked(DateTimeOffset koreaNow)
    {
        if (!_document.Config.BossEnabled ||
            !_document.BossProgress.IsDefeated ||
            _document.BossProgress.NextStageAt is not { } nextStageAt ||
            koreaNow < nextStageAt)
        {
            return false;
        }

        var currentIndex = _document.Config.BossStages.FindIndex(
            item => item.Id == _document.BossProgress.CurrentStageId);
        var nextIndex = currentIndex + 1;
        if (nextIndex >= _document.Config.BossStages.Count)
        {
            nextIndex = 0;
            _document.BossProgress.Cycle++;
        }

        var next = _document.Config.BossStages[nextIndex];
        _document.BossProgress.CurrentStageId = next.Id;
        _document.BossProgress.StageNumber = Math.Max(1, _document.BossProgress.StageNumber + 1);
        _document.BossProgress.CurrentHealth = next.MaxHealth;
        _document.BossProgress.IsDefeated = false;
        _document.BossProgress.DefeatedAt = null;
        _document.BossProgress.NextStageAt = null;
        _document.BossProgress.PausedNextStageSeconds = null;
        _document.BossProgress.DefeatedBy = string.Empty;
        _document.BossProgress.EventSequence++;
        _document.BossProgress.LastEventType = "spawn";
        _document.BossProgress.LastAttacker = string.Empty;
        _document.BossProgress.LastAttackerNames = [];
        _document.BossProgress.LastAttackerCount = 0;
        _document.BossProgress.LastDamage = 0;
        _document.BossProgress.LastHitCount = 0;
        _document.BossProgress.LastEventAt = koreaNow;
        _document.StateRevision++;
        return true;
    }

    private void PauseBossLocked(DateTimeOffset koreaNow)
    {
        if (!_document.BossProgress.IsDefeated)
        {
            _document.BossProgress.PausedNextStageSeconds = null;
            return;
        }

        if (_document.BossProgress.NextStageAt is { } nextStageAt)
        {
            _document.BossProgress.PausedNextStageSeconds =
                Math.Max(0, (nextStageAt - koreaNow).TotalSeconds);
            _document.BossProgress.NextStageAt = null;
        }
    }

    private void ResumeBossLocked(DateTimeOffset koreaNow)
    {
        if (_document.BossProgress.IsDefeated &&
            _document.BossProgress.PausedNextStageSeconds is { } remainingSeconds)
        {
            _document.BossProgress.NextStageAt =
                koreaNow.AddSeconds(Math.Max(0, remainingSeconds));
        }

        _document.BossProgress.PausedNextStageSeconds = null;
    }

    private void NormalizeBossPauseLocked(DateTimeOffset koreaNow)
    {
        if (_document.BossProgress.PausedNextStageSeconds is { } pausedSeconds &&
            !double.IsFinite(pausedSeconds))
        {
            _document.BossProgress.PausedNextStageSeconds = null;
        }

        if (_document.Config.BossEnabled)
        {
            if (_document.BossProgress.IsDefeated &&
                _document.BossProgress.NextStageAt is null &&
                _document.BossProgress.PausedNextStageSeconds is not null)
            {
                ResumeBossLocked(koreaNow);
            }
        }
        else
        {
            PauseBossLocked(koreaNow);
        }
    }

    private BossStageConfig GetCurrentStageLocked()
    {
        EnsureBossProgressLocked();
        return _document.Config.BossStages.First(
            item => item.Id == _document.BossProgress.CurrentStageId);
    }

    private void EnsureBossProgressLocked()
    {
        if (_document.Config.BossStages.Count == 0)
        {
            _document.Config.BossStages = BossStageConfig.CreateDefaults();
        }

        var stage = _document.Config.BossStages.FirstOrDefault(
            item => item.Id == _document.BossProgress.CurrentStageId);
        if (stage is null)
        {
            stage = _document.Config.BossStages[0];
            _document.BossProgress.CurrentStageId = stage.Id;
            _document.BossProgress.CurrentHealth = stage.MaxHealth;
            _document.BossProgress.StageNumber = Math.Max(1, _document.BossProgress.StageNumber);
            _document.BossProgress.IsDefeated = false;
            _document.BossProgress.DefeatedAt = null;
            _document.BossProgress.NextStageAt = null;
            _document.BossProgress.PausedNextStageSeconds = null;
            _document.BossProgress.DefeatedBy = string.Empty;
            _document.BossProgress.LastEventType = "spawn";
            _document.BossProgress.EventSequence++;
            _document.BossProgress.LastAttacker = string.Empty;
            _document.BossProgress.LastAttackerNames = [];
            _document.BossProgress.LastAttackerCount = 0;
            _document.BossProgress.LastDamage = 0;
            _document.BossProgress.LastHitCount = 0;
            _document.BossProgress.LastEventAt = DateTimeOffset.UtcNow;
        }
        else if (!_document.BossProgress.IsDefeated && _document.BossProgress.CurrentHealth <= 0)
        {
            _document.BossProgress.CurrentHealth = stage.MaxHealth;
        }

        if (!_document.BossProgress.IsDefeated)
        {
            _document.BossProgress.NextStageAt = null;
            _document.BossProgress.PausedNextStageSeconds = null;
        }
    }

    private string GetTodayKey()
    {
        var koreaNow = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, _koreaTimeZone);
        return koreaNow.ToString("yyyy-MM-dd");
    }

    private void NormalizeDocumentLocked()
    {
        _document.Version = 2;
        _document.Config ??= new AppConfig();
        _document.Config = NormalizeConfig(_document.Config);
        _document.Days ??= new Dictionary<string, DayStats>(StringComparer.Ordinal);
        _document.BossProgress ??= new BossProgress();
        _document.BossProgress.LastAttackerNames ??= [];
        _document.BossProgress.LastAttackerNames = _document.BossProgress.LastAttackerNames
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim())
            .Take(2)
            .ToList();
        _document.BossProgress.LastAttackerCount = Math.Max(
            _document.BossProgress.LastAttackerCount,
            _document.BossProgress.LastAttackerNames.Count);

        foreach (var day in _document.Days.Values)
        {
            day.Users ??= new Dictionary<string, UserStats>(StringComparer.Ordinal);
        }
    }

    private static AppConfig NormalizeConfig(AppConfig config)
    {
        config.ChannelInput = (config.ChannelInput ?? string.Empty).Trim();
        config.SpamCooldownSeconds = double.IsFinite(config.SpamCooldownSeconds)
            ? Math.Clamp(config.SpamCooldownSeconds, 0, 300)
            : 2;
        config.BatchUpdateSeconds = double.IsFinite(config.BatchUpdateSeconds)
            ? Math.Clamp(config.BatchUpdateSeconds, 1, 60)
            : 1;
        config.HitAnimationMilliseconds = Math.Clamp(config.HitAnimationMilliseconds, 100, 5_000);
        config.NextStageDelaySeconds = double.IsFinite(config.NextStageDelaySeconds)
            ? Math.Clamp(config.NextStageDelaySeconds, 1, 120)
            : 4;
        config.BossStages ??= BossStageConfig.CreateDefaults();

        var normalizedStages = new List<BossStageConfig>();
        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in config.BossStages.Take(50))
        {
            var stage = CloneStage(source);
            stage.Id = string.IsNullOrWhiteSpace(stage.Id) || !usedIds.Add(stage.Id)
                ? Guid.NewGuid().ToString("N")
                : stage.Id;
            usedIds.Add(stage.Id);
            stage.Name = string.IsNullOrWhiteSpace(stage.Name)
                ? $"스테이지 {normalizedStages.Count + 1} 보스"
                : stage.Name.Trim()[..Math.Min(stage.Name.Trim().Length, 40)];
            stage.Icon = string.IsNullOrWhiteSpace(stage.Icon) ? "👾" : stage.Icon.Trim();
            stage.MaxHealth = Math.Clamp(stage.MaxHealth, 1, 10_000_000);
            stage.DamagePerChat = Math.Clamp(stage.DamagePerChat, 1, 1_000_000);
            stage.IdleImageFile = NormalizeAssetFileName(stage.IdleImageFile);
            stage.HitImageFile = NormalizeAssetFileName(stage.HitImageFile);
            stage.DefeatedImageFile = NormalizeAssetFileName(stage.DefeatedImageFile);
            normalizedStages.Add(stage);
        }

        config.BossStages = normalizedStages.Count > 0
            ? normalizedStages
            : BossStageConfig.CreateDefaults();
        return config;
    }

    private static string NormalizeAssetFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return string.Empty;
        }

        return Path.GetFileName(fileName.Trim());
    }

    private static AppConfig CloneConfig(AppConfig config) => new()
    {
        ChannelInput = config.ChannelInput,
        AutoConnect = config.AutoConnect,
        RankingEnabled = config.RankingEnabled,
        BossEnabled = config.BossEnabled,
        SpamProtectionEnabled = config.SpamProtectionEnabled,
        SpamCooldownSeconds = config.SpamCooldownSeconds,
        BatchUpdateSeconds = config.BatchUpdateSeconds,
        HitAnimationMilliseconds = config.HitAnimationMilliseconds,
        NextStageDelaySeconds = config.NextStageDelaySeconds,
        BossStages = config.BossStages.Select(CloneStage).ToList()
    };

    private static BossStageConfig CloneStage(BossStageConfig stage) => new()
    {
        Id = stage.Id,
        Name = stage.Name,
        Icon = stage.Icon,
        MaxHealth = stage.MaxHealth,
        DamagePerChat = stage.DamagePerChat,
        IdleImageFile = stage.IdleImageFile,
        HitImageFile = stage.HitImageFile,
        DefeatedImageFile = stage.DefeatedImageFile
    };

    private void ScheduleSaveLocked()
    {
        if (_disposed)
        {
            return;
        }

        _pendingSave?.Cancel();
        _pendingSave?.Dispose();
        _pendingSave = new CancellationTokenSource();
        var token = _pendingSave.Token;

        var saveTask = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(750, token).ConfigureAwait(false);
                await SaveNowAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // A newer update replaced this pending save.
            }
            catch (IOException)
            {
                // The next batch or clean shutdown will retry the save.
            }
            catch (UnauthorizedAccessException)
            {
                // The next batch or clean shutdown will retry the save.
            }
        });
        _saveTasks.Add(saveTask);
        _ = ObserveSaveTaskAsync(saveTask);
    }

    private async Task ObserveSaveTaskAsync(Task saveTask)
    {
        try
        {
            await saveTask.ConfigureAwait(false);
        }
        catch
        {
            // A later update or the final shutdown save will retry.
        }
        finally
        {
            lock (_gate)
            {
                _saveTasks.Remove(saveTask);
            }
        }
    }

    private void PruneOldDaysLocked()
    {
        var keysToRemove = _document.Days.Keys
            .OrderByDescending(key => key, StringComparer.Ordinal)
            .Skip(31)
            .ToArray();

        foreach (var key in keysToRemove)
        {
            _document.Days.Remove(key);
        }
    }

    private static AppDataDocument LoadDocument(string filePath)
    {
        if (!File.Exists(filePath))
        {
            return new AppDataDocument();
        }

        try
        {
            var json = File.ReadAllText(filePath);
            return JsonSerializer.Deserialize<AppDataDocument>(json, JsonOptions) ?? new AppDataDocument();
        }
        catch (JsonException)
        {
            return new AppDataDocument();
        }
        catch (IOException)
        {
            return new AppDataDocument();
        }
    }

    private static TimeZoneInfo ResolveKoreaTimeZone()
    {
        foreach (var id in new[] { "Korea Standard Time", "Asia/Seoul" })
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (TimeZoneNotFoundException)
            {
                // Try the next platform-specific id.
            }
        }

        return TimeZoneInfo.CreateCustomTimeZone("KST", TimeSpan.FromHours(9), "KST", "KST");
    }

    public async ValueTask DisposeAsync()
    {
        Task[] saveTasks;
        CancellationTokenSource? pendingSave;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            pendingSave = _pendingSave;
            pendingSave?.Cancel();
            _pendingSave = null;
            saveTasks = [.. _saveTasks];
        }

        foreach (var saveTask in saveTasks)
        {
            try
            {
                await saveTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The final synchronous save below supersedes it.
            }
            catch (IOException)
            {
                // The final synchronous save below retries it.
            }
            catch (UnauthorizedAccessException)
            {
                // The final synchronous save below retries it.
            }
            catch (Exception)
            {
                // The final synchronous save below is the authoritative retry.
            }
        }

        pendingSave?.Dispose();
        await SaveNowAsync().ConfigureAwait(false);
        _saveGate.Dispose();
    }
}

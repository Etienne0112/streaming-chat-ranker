using System.Text.Encodings.Web;
using System.Text.Json;

namespace ChatBossBattle.Game;

/// <summary>
/// The boss battle rules and their storage (boss.json). Counted chats arrive in batches; each one
/// damages the current boss, the chat that brings its health to zero gets the kill, and the next
/// stage appears after a short delay.
/// </summary>
public sealed class BossGame : IAsyncDisposable
{
    public const string FileName = "boss.json";
    public const string AssetFolderName = "boss-assets";

    private const int SaveDelayMilliseconds = 750;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        // Keep Korean boss names and emoji icons readable in the file.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly object _gate = new();
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly HashSet<Task> _saveTasks = [];
    private readonly string _filePath;
    private BossDocument _document;
    private CancellationTokenSource? _pendingSave;
    private bool _disposed;

    // Starts at the clock so an overlay left open in OBS notices a restart of this app as a change too.
    private long _styleRevision = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public BossGame(string dataDirectory, DateTimeOffset? now = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        DataDirectory = Path.GetFullPath(dataDirectory);
        Directory.CreateDirectory(DataDirectory);
        AssetDirectory = Path.Combine(DataDirectory, AssetFolderName);
        Directory.CreateDirectory(AssetDirectory);
        _filePath = Path.Combine(DataDirectory, FileName);
        _document = LoadDocument(_filePath, out var problem);
        LoadProblem = problem;
        NormalizeDocument(_document, now ?? DateTimeOffset.UtcNow);
    }

    public string DataDirectory { get; }
    public string AssetDirectory { get; }

    /// <summary>Set when boss.json existed but could not be read; the window shows it.</summary>
    public string? LoadProblem { get; }

    public bool BossEnabled
    {
        get
        {
            lock (_gate)
            {
                return _document.Settings.BossEnabled;
            }
        }
    }

    public double BatchUpdateSeconds
    {
        get
        {
            lock (_gate)
            {
                return _document.Settings.BatchUpdateSeconds;
            }
        }
    }

    public BossSettings GetSettings()
    {
        lock (_gate)
        {
            return CloneSettings(_document.Settings);
        }
    }

    /// <summary>Goes up on every settings change. The overlay page asks for the look again when it moves.</summary>
    public long StyleRevision
    {
        get
        {
            lock (_gate)
            {
                return _styleRevision;
            }
        }
    }

    public BossOverlayStyle GetOverlayStyle()
    {
        lock (_gate)
        {
            return _document.Settings.OverlayStyle.Clone();
        }
    }

    /// <summary>The JSON served at /api/style: the saved look and the revision it belongs to.</summary>
    public object GetOverlayStyleResponse()
    {
        lock (_gate)
        {
            return _document.Settings.OverlayStyle.ToResponse(_styleRevision);
        }
    }

    /// <summary>
    /// Replaces only the look of the overlay. Unlike <see cref="SaveSettings"/> this never touches the
    /// fight, so it is safe to call while chats are being applied.
    /// </summary>
    public void SaveOverlayStyle(BossOverlayStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        var copy = style.Clone();
        copy.Normalize();
        lock (_gate)
        {
            _document.Settings.OverlayStyle = copy;
            _styleRevision++;
            _document.Revision++;
            ScheduleSaveLocked();
        }
    }

    public LegacyImportNote? GetLegacyImportNote()
    {
        lock (_gate)
        {
            return _document.LegacyImport?.Clone();
        }
    }

    /// <summary>The user has read the import note; do not show it again.</summary>
    public void AcknowledgeLegacyImport()
    {
        lock (_gate)
        {
            if (_document.LegacyImport is { Acknowledged: false } note)
            {
                note.Acknowledged = true;
                ScheduleSaveLocked();
            }
        }
    }

    /// <summary>
    /// Replaces the settings. A boss that is still alive keeps its health percentage when its
    /// maximum changes; switching the battle off pauses the wait for the next stage.
    /// </summary>
    public void SaveSettings(BossSettings settings, DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var time = now ?? DateTimeOffset.UtcNow;
        lock (_gate)
        {
            var wasEnabled = _document.Settings.BossEnabled;
            if (wasEnabled)
            {
                AdvanceIfDueLocked(time);
            }

            var progress = _document.Progress;
            var previousStage = CurrentStage(_document, time);
            var previousStageId = previousStage.Id;
            var previousHealthRatio = previousStage.MaxHealth <= 0
                ? 1d
                : (double)progress.CurrentHealth / previousStage.MaxHealth;

            _document.Settings = NormalizeSettings(CloneSettings(settings));
            EnsureProgress(_document, time);
            var currentStage = CurrentStage(_document, time);
            if (!progress.IsDefeated && currentStage.Id == previousStageId)
            {
                progress.CurrentHealth = Math.Clamp(
                    (int)Math.Ceiling(previousHealthRatio * currentStage.MaxHealth),
                    1,
                    currentStage.MaxHealth);
            }
            else
            {
                progress.CurrentHealth = Math.Clamp(
                    progress.CurrentHealth,
                    progress.IsDefeated ? 0 : 1,
                    currentStage.MaxHealth);
            }

            if (wasEnabled && !_document.Settings.BossEnabled)
            {
                Pause(_document, time);
            }
            else if (!wasEnabled && _document.Settings.BossEnabled)
            {
                Resume(_document, time);
            }
            else
            {
                NormalizePause(_document, time);
            }

            _styleRevision++;
            _document.Revision++;
            ScheduleSaveLocked();
        }
    }

    /// <summary>
    /// Reads the settings, lets the caller change them, and saves the result. Nothing else can save in
    /// between, so a change made at the same moment elsewhere (the overlay's look, say) is not lost.
    /// </summary>
    public void UpdateSettings(Action<BossSettings> change, DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (_gate)
        {
            var settings = CloneSettings(_document.Settings);
            change(settings);
            SaveSettings(settings, now);
        }
    }

    /// <summary>
    /// Applies one batch of counted chats in arrival order. Hits after the killing blow in the same
    /// batch are not applied, so the kill is credited to exactly the chat that landed it.
    /// </summary>
    public BossBatchResult ApplyBatch(IReadOnlyList<BossHit> hits, DateTimeOffset? appliedAt = null)
    {
        ArgumentNullException.ThrowIfNull(hits);
        var now = appliedAt ?? DateTimeOffset.UtcNow;
        lock (_gate)
        {
            var changed = AdvanceIfDueLocked(now);
            var appliedHits = 0;
            var settings = _document.Settings;
            var progress = _document.Progress;

            if (settings.BossEnabled && hits.Count > 0 && !progress.IsDefeated)
            {
                var stage = CurrentStage(_document, now);
                var totalDamage = 0;
                var lastAttacker = string.Empty;
                var attackerKeys = new HashSet<string>(StringComparer.Ordinal);
                var displayedAttackers = new List<string>(2);
                var attackerCount = 0;

                foreach (var hit in hits)
                {
                    if (progress.IsDefeated)
                    {
                        break;
                    }

                    var nickname = hit.Nickname ?? string.Empty;
                    var actualDamage = Math.Min(stage.DamagePerChat, progress.CurrentHealth);
                    progress.CurrentHealth -= actualDamage;
                    totalDamage += actualDamage;
                    appliedHits++;
                    lastAttacker = nickname;
                    var attackerKey = string.IsNullOrWhiteSpace(hit.UserKey)
                        ? "nickname:" + nickname
                        : hit.UserKey;
                    if (attackerKeys.Add(attackerKey))
                    {
                        attackerCount++;
                        if (displayedAttackers.Count < 2)
                        {
                            displayedAttackers.Add(string.IsNullOrWhiteSpace(nickname) ? "익명" : nickname);
                        }
                    }

                    if (progress.CurrentHealth <= 0)
                    {
                        progress.CurrentHealth = 0;
                        progress.IsDefeated = true;
                        progress.DefeatedAt = now;
                        // The hit animation plays first, then the wait for the next stage starts.
                        progress.NextStageAt = now
                            .AddMilliseconds(settings.HitAnimationMilliseconds)
                            .AddSeconds(settings.NextStageDelaySeconds);
                        progress.PausedNextStageSeconds = null;
                        progress.DefeatedBy = nickname;
                    }
                }

                if (appliedHits > 0)
                {
                    progress.EventSequence++;
                    progress.LastEventType = progress.IsDefeated ? "defeated" : "hit";
                    progress.LastAttacker = lastAttacker;
                    progress.LastAttackerNames = displayedAttackers;
                    progress.LastAttackerCount = attackerCount;
                    progress.LastDamage = totalDamage;
                    progress.LastHitCount = appliedHits;
                    progress.LastEventAt = now;
                    changed = true;
                }
            }

            if (changed)
            {
                _document.Revision++;
                ScheduleSaveLocked();
            }

            return new BossBatchResult(CreateStateLocked(now), hits.Count, appliedHits);
        }
    }

    /// <summary>The current state; also brings in the next stage when its wait is over.</summary>
    public BossState GetState(DateTimeOffset? now = null)
    {
        var time = now ?? DateTimeOffset.UtcNow;
        lock (_gate)
        {
            if (!_disposed && AdvanceIfDueLocked(time))
            {
                ScheduleSaveLocked();
            }

            return CreateStateLocked(time);
        }
    }

    /// <summary>Back to the first stage at full health; stage number and cycle count start over.</summary>
    public BossState ResetBoss(DateTimeOffset? now = null)
    {
        var time = now ?? DateTimeOffset.UtcNow;
        lock (_gate)
        {
            var first = _document.Settings.Stages[0];
            var progress = _document.Progress;
            progress.CurrentStageId = first.Id;
            progress.CurrentHealth = first.MaxHealth;
            progress.StageNumber = 1;
            progress.Cycle = 0;
            ClearFight(progress, time);
            progress.EventSequence++;
            _document.Revision++;
            ScheduleSaveLocked();
            return CreateStateLocked(time);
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

            // Write beside the file and swap, so a crash never leaves half a file.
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

    /// <summary>Writes a document the same way the game saves it (used by the first-run import).</summary>
    internal static void WriteDocument(string dataDirectory, BossDocument document)
    {
        Directory.CreateDirectory(dataDirectory);
        var filePath = Path.Combine(dataDirectory, FileName);
        var temporaryPath = filePath + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(document, JsonOptions));
        File.Move(temporaryPath, filePath, true);
    }

    private BossState CreateStateLocked(DateTimeOffset now)
    {
        var settings = _document.Settings;
        var progress = _document.Progress;
        var stage = CurrentStage(_document, now);
        var secondsUntilNextStage = 0d;
        if (progress.IsDefeated && progress.NextStageAt is { } nextStageAt)
        {
            secondsUntilNextStage = Math.Max(0, (nextStageAt - now).TotalSeconds);
        }

        var boss = new BossSnapshot(
            progress.StageNumber,
            stage.Id,
            stage.Name,
            stage.Icon,
            stage.MaxHealth,
            progress.CurrentHealth,
            stage.DamagePerChat,
            stage.MaxHealth == 0 ? 0 : (double)progress.CurrentHealth / stage.MaxHealth,
            progress.IsDefeated,
            progress.DefeatedBy,
            secondsUntilNextStage,
            progress.NextStageAt?.ToUnixTimeMilliseconds(),
            progress.EventSequence,
            progress.LastEventType,
            progress.LastAttacker,
            progress.LastAttackerNames.ToArray(),
            progress.LastAttackerCount,
            progress.LastDamage,
            progress.LastHitCount,
            settings.HitAnimationMilliseconds,
            stage.IdleImageFile,
            stage.HitImageFile,
            stage.DefeatedImageFile,
            progress.Cycle,
            settings.Stages.FindIndex(item => item.Id == stage.Id) + 1,
            settings.Stages.Count);
        return new BossState(_document.Revision, settings.BossEnabled, settings.BatchUpdateSeconds, boss, _styleRevision);
    }

    private bool AdvanceIfDueLocked(DateTimeOffset now)
    {
        var settings = _document.Settings;
        var progress = _document.Progress;
        if (!settings.BossEnabled ||
            !progress.IsDefeated ||
            progress.NextStageAt is not { } nextStageAt ||
            now < nextStageAt)
        {
            return false;
        }

        var currentIndex = settings.Stages.FindIndex(item => item.Id == progress.CurrentStageId);
        var nextIndex = currentIndex + 1;
        if (nextIndex >= settings.Stages.Count)
        {
            // Past the last boss: start the list again and count the lap.
            nextIndex = 0;
            progress.Cycle++;
        }

        var next = settings.Stages[nextIndex];
        progress.CurrentStageId = next.Id;
        progress.StageNumber = Math.Max(1, progress.StageNumber + 1);
        progress.CurrentHealth = next.MaxHealth;
        ClearFight(progress, now);
        progress.EventSequence++;
        _document.Revision++;
        return true;
    }

    /// <summary>Marks the current boss as freshly spawned: alive, nobody has attacked yet.</summary>
    private static void ClearFight(BossProgress progress, DateTimeOffset now)
    {
        progress.IsDefeated = false;
        progress.DefeatedAt = null;
        progress.NextStageAt = null;
        progress.PausedNextStageSeconds = null;
        progress.DefeatedBy = string.Empty;
        progress.LastEventType = "spawn";
        progress.LastAttacker = string.Empty;
        progress.LastAttackerNames = [];
        progress.LastAttackerCount = 0;
        progress.LastDamage = 0;
        progress.LastHitCount = 0;
        progress.LastEventAt = now;
    }

    private static void Pause(BossDocument document, DateTimeOffset now)
    {
        var progress = document.Progress;
        if (!progress.IsDefeated)
        {
            progress.PausedNextStageSeconds = null;
            return;
        }

        if (progress.NextStageAt is { } nextStageAt)
        {
            progress.PausedNextStageSeconds = Math.Max(0, (nextStageAt - now).TotalSeconds);
            progress.NextStageAt = null;
        }
    }

    private static void Resume(BossDocument document, DateTimeOffset now)
    {
        var progress = document.Progress;
        if (progress.IsDefeated && progress.PausedNextStageSeconds is { } remainingSeconds)
        {
            progress.NextStageAt = now.AddSeconds(Math.Max(0, remainingSeconds));
        }

        progress.PausedNextStageSeconds = null;
    }

    private static void NormalizePause(BossDocument document, DateTimeOffset now)
    {
        var progress = document.Progress;
        if (progress.PausedNextStageSeconds is { } pausedSeconds && !double.IsFinite(pausedSeconds))
        {
            progress.PausedNextStageSeconds = null;
        }

        if (document.Settings.BossEnabled)
        {
            if (progress.IsDefeated && progress.NextStageAt is null && progress.PausedNextStageSeconds is not null)
            {
                Resume(document, now);
            }
        }
        else
        {
            Pause(document, now);
        }
    }

    private static BossStageConfig CurrentStage(BossDocument document, DateTimeOffset now)
    {
        EnsureProgress(document, now);
        return document.Settings.Stages.First(item => item.Id == document.Progress.CurrentStageId);
    }

    /// <summary>Makes the progress point at a stage that exists (the current one may have been deleted).</summary>
    private static void EnsureProgress(BossDocument document, DateTimeOffset now)
    {
        var settings = document.Settings;
        var progress = document.Progress;
        if (settings.Stages.Count == 0)
        {
            settings.Stages = BossStageConfig.CreateDefaults();
        }

        var stage = settings.Stages.FirstOrDefault(item => item.Id == progress.CurrentStageId);
        if (stage is null)
        {
            stage = settings.Stages[0];
            progress.CurrentStageId = stage.Id;
            progress.CurrentHealth = stage.MaxHealth;
            progress.StageNumber = Math.Max(1, progress.StageNumber);
            ClearFight(progress, now);
            progress.EventSequence++;
        }
        else if (!progress.IsDefeated && progress.CurrentHealth <= 0)
        {
            progress.CurrentHealth = stage.MaxHealth;
        }

        if (!progress.IsDefeated)
        {
            progress.NextStageAt = null;
            progress.PausedNextStageSeconds = null;
        }
    }

    /// <summary>Brings a loaded or imported document into a valid state.</summary>
    internal static void NormalizeDocument(BossDocument document, DateTimeOffset now)
    {
        document.Version = 1;
        document.Settings = NormalizeSettings(document.Settings ?? new BossSettings());
        document.Progress ??= new BossProgress();

        var progress = document.Progress;
        progress.CurrentStageId ??= string.Empty;
        progress.DefeatedBy ??= string.Empty;
        progress.LastAttacker ??= string.Empty;
        progress.LastEventType = string.IsNullOrWhiteSpace(progress.LastEventType) ? "spawn" : progress.LastEventType;
        progress.StageNumber = Math.Max(1, progress.StageNumber);
        progress.Cycle = Math.Max(0, progress.Cycle);
        progress.LastAttackerNames = (progress.LastAttackerNames ?? [])
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim())
            .Take(2)
            .ToList();
        progress.LastAttackerCount = Math.Max(progress.LastAttackerCount, progress.LastAttackerNames.Count);

        EnsureProgress(document, now);
        var stage = document.Settings.Stages.First(item => item.Id == progress.CurrentStageId);
        progress.CurrentHealth = Math.Clamp(progress.CurrentHealth, 0, stage.MaxHealth);
        NormalizePause(document, now);
    }

    internal static BossSettings NormalizeSettings(BossSettings settings)
    {
        settings.BatchUpdateSeconds = double.IsFinite(settings.BatchUpdateSeconds)
            ? Math.Clamp(settings.BatchUpdateSeconds, 1, 60)
            : 1;
        settings.HitAnimationMilliseconds = Math.Clamp(settings.HitAnimationMilliseconds, 100, 5_000);
        settings.NextStageDelaySeconds = double.IsFinite(settings.NextStageDelaySeconds)
            ? Math.Clamp(settings.NextStageDelaySeconds, 1, 120)
            : 4;
        settings.Stages ??= BossStageConfig.CreateDefaults();

        var normalizedStages = new List<BossStageConfig>();
        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in settings.Stages.Where(item => item is not null).Take(BossStageConfig.MaximumStages))
        {
            var stage = source.Clone();
            if (string.IsNullOrWhiteSpace(stage.Id) || !usedIds.Add(stage.Id))
            {
                stage.Id = Guid.NewGuid().ToString("N");
                usedIds.Add(stage.Id);
            }

            var name = (stage.Name ?? string.Empty).Trim();
            stage.Name = name.Length == 0
                ? $"스테이지 {normalizedStages.Count + 1} 보스"
                : name[..Math.Min(name.Length, BossStageConfig.MaximumNameLength)];
            stage.Icon = string.IsNullOrWhiteSpace(stage.Icon) ? BossStageConfig.DefaultIcon : stage.Icon.Trim();
            stage.MaxHealth = Math.Clamp(stage.MaxHealth, 1, BossStageConfig.MaximumHealth);
            stage.DamagePerChat = Math.Clamp(stage.DamagePerChat, 1, BossStageConfig.MaximumDamage);
            stage.IdleImageFile = NormalizeAssetFileName(stage.IdleImageFile);
            stage.HitImageFile = NormalizeAssetFileName(stage.HitImageFile);
            stage.DefeatedImageFile = NormalizeAssetFileName(stage.DefeatedImageFile);
            normalizedStages.Add(stage);
        }

        settings.Stages = normalizedStages.Count > 0
            ? normalizedStages
            : BossStageConfig.CreateDefaults();

        // A file written before the overlay could be styled has no style at all.
        settings.OverlayStyle ??= new BossOverlayStyle();
        settings.OverlayStyle.Normalize();
        return settings;
    }

    private static string NormalizeAssetFileName(string? fileName) =>
        string.IsNullOrWhiteSpace(fileName) ? string.Empty : Path.GetFileName(fileName.Trim());

    private static BossSettings CloneSettings(BossSettings settings) => new()
    {
        BossEnabled = settings.BossEnabled,
        BatchUpdateSeconds = settings.BatchUpdateSeconds,
        HitAnimationMilliseconds = settings.HitAnimationMilliseconds,
        NextStageDelaySeconds = settings.NextStageDelaySeconds,
        Stages = (settings.Stages ?? []).Where(stage => stage is not null).Select(stage => stage.Clone()).ToList(),
        OverlayStyle = (settings.OverlayStyle ?? new BossOverlayStyle()).Clone()
    };

    private void ScheduleSaveLocked()
    {
        if (_disposed)
        {
            return;
        }

        // Each change pushes the write back a little, so a burst of chat is saved once.
        _pendingSave?.Cancel();
        _pendingSave?.Dispose();
        _pendingSave = new CancellationTokenSource();
        var token = _pendingSave.Token;

        var saveTask = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(SaveDelayMilliseconds, token).ConfigureAwait(false);
                await SaveNowAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // A newer change replaced this pending save.
            }
            catch (IOException)
            {
                // The next change or the save on exit will retry.
            }
            catch (UnauthorizedAccessException)
            {
                // The next change or the save on exit will retry.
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
        catch (Exception)
        {
            // A later change or the save on exit will retry.
        }
        finally
        {
            lock (_gate)
            {
                _saveTasks.Remove(saveTask);
            }
        }
    }

    private static BossDocument LoadDocument(string filePath, out string? problem)
    {
        problem = null;
        if (!File.Exists(filePath))
        {
            return new BossDocument();
        }

        try
        {
            var json = File.ReadAllText(filePath);
            return JsonSerializer.Deserialize<BossDocument>(json, JsonOptions) ?? new BossDocument();
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            // Keep the unreadable file so nothing is lost when the fresh state is saved over it.
            var backupPath = Path.Combine(Path.GetDirectoryName(filePath)!, "boss.unreadable.json");
            try
            {
                File.Copy(filePath, backupPath, true);
                problem = $"저장된 보스 설정 파일(boss.json)을 읽지 못해 기본 보스로 시작했습니다. " +
                          $"읽지 못한 파일은 같은 폴더에 boss.unreadable.json으로 남겨 두었습니다. ({exception.Message})";
            }
            catch (Exception copyException) when (copyException is IOException or UnauthorizedAccessException)
            {
                problem = $"저장된 보스 설정 파일(boss.json)을 읽지 못해 기본 보스로 시작했습니다. ({exception.Message})";
            }

            return new BossDocument();
        }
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
            catch (Exception)
            {
                // The final save below is the one that counts.
            }
        }

        pendingSave?.Dispose();
        try
        {
            await SaveNowAsync().ConfigureAwait(false);
        }
        finally
        {
            _saveGate.Dispose();
        }
    }
}

using System.Globalization;
using System.Text;
using System.Text.Json;
using StreamingChatRanker.Core.Platforms;

namespace StreamingChatRanker.Core.Stats;

/// <summary>
/// Chat counts on disk: one small file per day plus a running all-time total, so the app
/// never rewrites months of history every second and nothing is dropped after 31 days.
/// </summary>
public sealed class RankingStore : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly JsonSerializerOptions SettingsJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private readonly object _gate = new();
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly Func<DateTimeOffset> _clock;
    private readonly string _settingsPath;
    private readonly string _totalsPath;
    private readonly string _daysDirectory;
    private readonly Dictionary<string, (long Revision, RankingSnapshot Snapshot)> _snapshotCache =
        new(StringComparer.Ordinal);
    private AppSettings _settings;
    private DayFile _today;
    private TotalsFile _totals;
    private PastAggregate? _weekPast;
    private PastAggregate? _monthPast;
    private CancellationTokenSource? _pendingSave;
    private Task _lastSave = Task.CompletedTask;
    private long _revision = 1;
    private bool _dirty;
    private bool _disposed;

    public RankingStore(string dataDirectory, Func<DateTimeOffset>? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        DataDirectory = Path.GetFullPath(dataDirectory);
        _clock = clock ?? (() => DateTimeOffset.Now);
        _daysDirectory = Path.Combine(DataDirectory, "days");
        Directory.CreateDirectory(_daysDirectory);
        _settingsPath = Path.Combine(DataDirectory, "settings.json");
        _totalsPath = Path.Combine(DataDirectory, "totals.json");

        _settings = ReadJson<AppSettings>(_settingsPath, SettingsJsonOptions) ?? new AppSettings();
        _settings.Normalize();
        var todayKey = DateKey(LogicalDate(_clock()));
        _today = LoadDay(todayKey);
        _totals = LoadTotals();
    }

    public string DataDirectory { get; }

    public event EventHandler? SettingsChanged;

    public long Revision
    {
        get
        {
            lock (_gate)
            {
                return _revision;
            }
        }
    }

    public AppSettings GetSettings()
    {
        lock (_gate)
        {
            return _settings.Clone();
        }
    }

    public void UpdateSettings(Action<AppSettings> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (_gate)
        {
            var updated = _settings.Clone();
            change(updated);
            updated.Normalize();
            var dayStartChanged = updated.DayStartHour != _settings.DayStartHour;
            _settings = updated;
            WriteJson(_settingsPath, _settings, SettingsJsonOptions);
            if (dayStartChanged)
            {
                RollDayIfNeededLocked(_clock());
                InvalidateCachesLocked();
            }
        }

        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Adds counted chats. Returns the new revision.</summary>
    public long Apply(IReadOnlyList<CountedChat> chats)
    {
        ArgumentNullException.ThrowIfNull(chats);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var now = _clock();
            RollDayIfNeededLocked(now);
            if (chats.Count == 0)
            {
                return _revision;
            }

            foreach (var counted in chats)
            {
                var chat = counted.Chat;
                var key = chat.UserKey;
                AddCount(_today.Users, key, chat.Nickname, counted.ReceivedAt);
                AddCount(_totals.Users, key, chat.Nickname, counted.ReceivedAt);
                _today.TotalMessages++;
                _totals.TotalMessages++;
                if (_today.FirstMessageAt is null || counted.ReceivedAt < _today.FirstMessageAt)
                {
                    _today.FirstMessageAt = counted.ReceivedAt;
                }

                if (_today.LastMessageAt is null || counted.ReceivedAt > _today.LastMessageAt)
                {
                    _today.LastMessageAt = counted.ReceivedAt;
                }
            }

            if (_totals.Since.Length == 0)
            {
                _totals.Since = _today.DateKey;
            }

            _revision++;
            ScheduleSaveLocked();
            return _revision;
        }
    }

    /// <param name="top">0 returns every entry.</param>
    /// <param name="platform">A platform id to show only that platform, or null for all.</param>
    public RankingSnapshot GetRanking(RankingPeriod period, int top = 0, string? platform = null)
    {
        lock (_gate)
        {
            RollDayIfNeededLocked(_clock());
            var cacheKey = RankingPeriods.Id(period) + "|" + (platform ?? string.Empty);
            if (!_snapshotCache.TryGetValue(cacheKey, out var cached) || cached.Revision != _revision)
            {
                cached = (_revision, BuildSnapshotLocked(period, platform));
                _snapshotCache[cacheKey] = cached;
            }

            var snapshot = cached.Snapshot;
            return top > 0 && snapshot.Rankings.Count > top
                ? snapshot with { Rankings = snapshot.Rankings.Take(top).ToArray() }
                : snapshot;
        }
    }

    public void ResetToday()
    {
        lock (_gate)
        {
            RollDayIfNeededLocked(_clock());
            foreach (var (key, user) in _today.Users)
            {
                if (_totals.Users.TryGetValue(key, out var total))
                {
                    total.Count -= user.Count;
                    if (total.Count <= 0)
                    {
                        _totals.Users.Remove(key);
                    }
                }
            }

            _totals.TotalMessages = Math.Max(0, _totals.TotalMessages - _today.TotalMessages);
            _today = new DayFile { DateKey = _today.DateKey };
            _revision++;
            ScheduleSaveLocked();
        }
    }

    /// <summary>Deletes every day and the all-time total. Settings stay.</summary>
    public void ResetAll()
    {
        lock (_gate)
        {
            foreach (var file in Directory.EnumerateFiles(_daysDirectory, "*.json"))
            {
                File.Delete(file);
            }

            _today = new DayFile { DateKey = _today.DateKey };
            _totals = new TotalsFile();
            InvalidateCachesLocked();
            _revision++;
            ScheduleSaveLocked();
        }
    }

    public string ExportCsv(RankingPeriod period)
    {
        var snapshot = GetRanking(period);
        var builder = new StringBuilder();
        builder.AppendLine("순위,플랫폼,닉네임,채팅 수,마지막 채팅 시각");
        foreach (var row in snapshot.Rankings)
        {
            builder.Append(row.Rank).Append(',')
                .Append(CsvCell(row.Platform)).Append(',')
                .Append(CsvCell(row.Nickname)).Append(',')
                .Append(row.Count).Append(',')
                .Append(CsvCell(row.LastChatAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")))
                .AppendLine();
        }

        return builder.ToString();
    }

    public async Task SaveNowAsync()
    {
        await _saveGate.WaitAsync().ConfigureAwait(false);
        try
        {
            string dayPath;
            byte[] dayJson;
            byte[] totalsJson;
            lock (_gate)
            {
                if (!_dirty)
                {
                    return;
                }

                _dirty = false;
                dayPath = DayPath(_today.DateKey);
                dayJson = JsonSerializer.SerializeToUtf8Bytes(_today, JsonOptions);
                totalsJson = JsonSerializer.SerializeToUtf8Bytes(_totals, JsonOptions);
            }

            await WriteAtomicAsync(dayPath, dayJson).ConfigureAwait(false);
            await WriteAtomicAsync(_totalsPath, totalsJson).ConfigureAwait(false);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private RankingSnapshot BuildSnapshotLocked(RankingPeriod period, string? platform)
    {
        var today = DateOnly.ParseExact(_today.DateKey, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        IEnumerable<KeyValuePair<string, UserCount>> users;
        long totalMessages;
        string rangeStart;

        switch (period)
        {
            case RankingPeriod.Today:
                users = _today.Users;
                totalMessages = _today.TotalMessages;
                rangeStart = _today.DateKey;
                break;

            case RankingPeriod.All:
                users = _totals.Users;
                totalMessages = _totals.TotalMessages;
                rangeStart = _totals.Since.Length > 0 ? _totals.Since : _today.DateKey;
                break;

            default:
                var start = period == RankingPeriod.Week
                    ? today.AddDays(-(((int)today.DayOfWeek + 6) % 7))
                    : new DateOnly(today.Year, today.Month, 1);
                var past = period == RankingPeriod.Week
                    ? _weekPast ??= LoadPast(start, today)
                    : _monthPast ??= LoadPast(start, today);
                var merged = new Dictionary<string, UserCount>(past.Users.Count + _today.Users.Count, StringComparer.Ordinal);
                foreach (var (key, user) in past.Users)
                {
                    merged[key] = new UserCount { Nickname = user.Nickname, Count = user.Count, LastChatAt = user.LastChatAt };
                }

                foreach (var (key, user) in _today.Users)
                {
                    if (merged.TryGetValue(key, out var existing))
                    {
                        existing.Count += user.Count;
                        if (user.LastChatAt >= existing.LastChatAt)
                        {
                            existing.LastChatAt = user.LastChatAt;
                            existing.Nickname = user.Nickname;
                        }
                    }
                    else
                    {
                        merged[key] = user;
                    }
                }

                users = merged;
                totalMessages = past.TotalMessages + _today.TotalMessages;
                rangeStart = DateKey(start);
                break;
        }

        var filtered = users.Where(pair => pair.Value.Count > 0);
        if (!string.IsNullOrEmpty(platform))
        {
            var prefix = platform + ":";
            var list = filtered.Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
            filtered = list;
            totalMessages = list.Sum(pair => pair.Value.Count);
        }

        var rankings = filtered
            .OrderByDescending(pair => pair.Value.Count)
            .ThenBy(pair => pair.Value.LastChatAt)
            .ThenBy(pair => pair.Value.Nickname, StringComparer.OrdinalIgnoreCase)
            .Select((pair, index) => new RankEntry(
                index + 1,
                pair.Key,
                PlatformInfo.PlatformOfKey(pair.Key),
                pair.Value.Nickname,
                pair.Value.Count,
                pair.Value.LastChatAt))
            .ToArray();

        return new RankingSnapshot(
            RankingPeriods.Id(period),
            _today.DateKey,
            rangeStart,
            totalMessages,
            rankings.Length,
            rankings,
            _revision);
    }

    /// <summary>Sums the saved days in [start, end). Today is added from memory by the caller.</summary>
    private PastAggregate LoadPast(DateOnly start, DateOnly end)
    {
        var aggregate = new PastAggregate();
        for (var date = start; date < end; date = date.AddDays(1))
        {
            var day = ReadJson<DayFile>(DayPath(DateKey(date)), JsonOptions);
            if (day?.Users is null)
            {
                continue;
            }

            aggregate.TotalMessages += day.TotalMessages;
            foreach (var (key, user) in day.Users)
            {
                if (aggregate.Users.TryGetValue(key, out var existing))
                {
                    existing.Count += user.Count;
                    if (user.LastChatAt >= existing.LastChatAt)
                    {
                        existing.LastChatAt = user.LastChatAt;
                        existing.Nickname = user.Nickname;
                    }
                }
                else
                {
                    aggregate.Users[key] = new UserCount
                    {
                        Nickname = user.Nickname,
                        Count = user.Count,
                        LastChatAt = user.LastChatAt
                    };
                }
            }
        }

        return aggregate;
    }

    private void RollDayIfNeededLocked(DateTimeOffset now)
    {
        var key = DateKey(LogicalDate(now));
        if (key == _today.DateKey)
        {
            return;
        }

        if (_dirty)
        {
            // The day that just ended must reach the disk before it leaves memory.
            WriteAtomic(DayPath(_today.DateKey), JsonSerializer.SerializeToUtf8Bytes(_today, JsonOptions));
            WriteAtomic(_totalsPath, JsonSerializer.SerializeToUtf8Bytes(_totals, JsonOptions));
            _dirty = false;
        }

        _today = LoadDay(key);
        InvalidateCachesLocked();
        _revision++;
    }

    private void InvalidateCachesLocked()
    {
        _weekPast = null;
        _monthPast = null;
        _snapshotCache.Clear();
    }

    private DateOnly LogicalDate(DateTimeOffset now)
    {
        int startHour;
        lock (_gate)
        {
            startHour = _settings.DayStartHour;
        }

        return DateOnly.FromDateTime(now.ToLocalTime().DateTime.AddHours(-startHour));
    }

    private static string DateKey(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private string DayPath(string dateKey) => Path.Combine(_daysDirectory, dateKey + ".json");

    private DayFile LoadDay(string dateKey)
    {
        var day = ReadJson<DayFile>(DayPath(dateKey), JsonOptions) ?? new DayFile();
        day.DateKey = dateKey;
        day.Users ??= new Dictionary<string, UserCount>(StringComparer.Ordinal);
        return day;
    }

    private TotalsFile LoadTotals()
    {
        var totals = ReadJson<TotalsFile>(_totalsPath, JsonOptions);
        if (totals?.Users is not null)
        {
            totals.Since ??= string.Empty;
            return totals;
        }

        // No usable total: rebuild it from the day files so history is never lost.
        var rebuilt = new TotalsFile();
        foreach (var file in Directory.EnumerateFiles(_daysDirectory, "*.json").Order(StringComparer.Ordinal))
        {
            var day = ReadJson<DayFile>(file, JsonOptions);
            if (day?.Users is null)
            {
                continue;
            }

            var key = Path.GetFileNameWithoutExtension(file);
            if (rebuilt.Since.Length == 0)
            {
                rebuilt.Since = key;
            }

            rebuilt.TotalMessages += day.TotalMessages;
            foreach (var (userKey, user) in day.Users)
            {
                if (rebuilt.Users.TryGetValue(userKey, out var existing))
                {
                    existing.Count += user.Count;
                    if (user.LastChatAt >= existing.LastChatAt)
                    {
                        existing.LastChatAt = user.LastChatAt;
                        existing.Nickname = user.Nickname;
                    }
                }
                else
                {
                    rebuilt.Users[userKey] = new UserCount
                    {
                        Nickname = user.Nickname,
                        Count = user.Count,
                        LastChatAt = user.LastChatAt
                    };
                }
            }
        }

        return rebuilt;
    }

    private static void AddCount(
        Dictionary<string, UserCount> users,
        string key,
        string nickname,
        DateTimeOffset at)
    {
        if (!users.TryGetValue(key, out var user))
        {
            user = new UserCount();
            users[key] = user;
        }

        user.Nickname = nickname;
        user.Count++;
        if (at > user.LastChatAt)
        {
            user.LastChatAt = at;
        }
    }

    private void ScheduleSaveLocked()
    {
        _dirty = true;
        if (_disposed)
        {
            return;
        }

        _pendingSave?.Cancel();
        _pendingSave?.Dispose();
        var cancellation = new CancellationTokenSource();
        _pendingSave = cancellation;
        var token = cancellation.Token;
        _lastSave = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(750, token).ConfigureAwait(false);
                await SaveNowAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // A newer change replaced this pending save.
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                lock (_gate)
                {
                    // Keep the data marked unsaved; the next change or shutdown retries.
                    _dirty = true;
                }
            }
        });
    }

    private static T? ReadJson<T>(string path, JsonSerializerOptions options) where T : class
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllBytes(path), options);
        }
        catch (JsonException)
        {
            // Keep the unreadable file next to the new one instead of silently overwriting it.
            try
            {
                File.Move(path, path + ".damaged-" + DateTime.Now.ToString("yyyyMMddHHmmss"), true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Nothing more can be done; the caller starts from empty data.
            }

            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static void WriteJson<T>(string path, T value, JsonSerializerOptions options) =>
        WriteAtomic(path, JsonSerializer.SerializeToUtf8Bytes(value, options));

    private static void WriteAtomic(string path, byte[] content)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllBytes(temporary, content);
        File.Move(temporary, path, true);
    }

    private static async Task WriteAtomicAsync(string path, byte[] content)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        await File.WriteAllBytesAsync(temporary, content).ConfigureAwait(false);
        File.Move(temporary, path, true);
    }

    private static string CsvCell(string value)
    {
        // A leading =, +, - or @ would run as a formula when the file is opened in Excel.
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t')
        {
            value = "'" + value;
        }

        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    public async ValueTask DisposeAsync()
    {
        Task lastSave;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _pendingSave?.Cancel();
            lastSave = _lastSave;
        }

        try
        {
            await lastSave.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The final save below is the one that matters.
        }

        await SaveNowAsync().ConfigureAwait(false);
        _pendingSave?.Dispose();
        _saveGate.Dispose();
    }

    private sealed class PastAggregate
    {
        public long TotalMessages { get; set; }
        public Dictionary<string, UserCount> Users { get; } = new(StringComparer.Ordinal);
    }
}

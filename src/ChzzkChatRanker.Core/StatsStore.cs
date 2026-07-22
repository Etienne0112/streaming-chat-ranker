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
    private readonly string _filePath;
    private readonly TimeZoneInfo _koreaTimeZone;
    private AppDataDocument _document;
    private CancellationTokenSource? _pendingSave;
    private bool _disposed;

    public StatsStore(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        Directory.CreateDirectory(dataDirectory);
        DataDirectory = dataDirectory;
        _filePath = Path.Combine(dataDirectory, "chat-stats.json");
        _koreaTimeZone = ResolveKoreaTimeZone();
        _document = LoadDocument(_filePath);
        PruneOldDays();
    }

    public string DataDirectory { get; }

    public AppConfig GetConfig()
    {
        lock (_gate)
        {
            return new AppConfig
            {
                ChannelInput = _document.Config.ChannelInput,
                AutoConnect = _document.Config.AutoConnect
            };
        }
    }

    public void UpdateConfig(string channelInput, bool autoConnect)
    {
        lock (_gate)
        {
            _document.Config.ChannelInput = channelInput.Trim();
            _document.Config.AutoConnect = autoConnect;
            ScheduleSaveLocked();
        }
    }

    public DashboardSnapshot Record(ChatMessage message, DateTimeOffset? receivedAt = null)
    {
        ArgumentNullException.ThrowIfNull(message);
        var now = receivedAt ?? DateTimeOffset.UtcNow;
        var koreaNow = TimeZoneInfo.ConvertTime(now, _koreaTimeZone);
        var dateKey = koreaNow.ToString("yyyy-MM-dd");

        lock (_gate)
        {
            if (!_document.Days.TryGetValue(dateKey, out var day))
            {
                day = new DayStats();
                _document.Days[dateKey] = day;
            }

            if (!day.Users.TryGetValue(message.UserIdHash, out var user))
            {
                user = new UserStats();
                day.Users[message.UserIdHash] = user;
            }

            user.Nickname = message.Nickname;
            user.UserRoleCode = message.UserRoleCode;
            user.Count++;
            user.LastChatAt = koreaNow;
            day.TotalMessages++;
            day.FirstMessageAt ??= koreaNow;
            day.LastMessageAt = koreaNow;

            ScheduleSaveLocked();
            return CreateSnapshotLocked(dateKey, day);
        }
    }

    public DashboardSnapshot GetTodaySnapshot()
    {
        var dateKey = GetTodayKey();
        lock (_gate)
        {
            return _document.Days.TryGetValue(dateKey, out var day)
                ? CreateSnapshotLocked(dateKey, day)
                : DashboardSnapshot.Empty(dateKey);
        }
    }

    public void ResetToday()
    {
        var dateKey = GetTodayKey();
        lock (_gate)
        {
            _document.Days.Remove(dateKey);
            ScheduleSaveLocked();
        }
    }

    public async Task SaveNowAsync(CancellationToken cancellationToken = default)
    {
        string json;
        lock (_gate)
        {
            json = JsonSerializer.Serialize(_document, JsonOptions);
        }

        var temporaryPath = _filePath + ".tmp";
        await File.WriteAllTextAsync(temporaryPath, json, cancellationToken).ConfigureAwait(false);
        File.Move(temporaryPath, _filePath, true);
    }

    private DashboardSnapshot CreateSnapshotLocked(string dateKey, DayStats day)
    {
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

        return new DashboardSnapshot(dateKey, day.TotalMessages, rankings.Length, rankings);
    }

    private string GetTodayKey()
    {
        var koreaNow = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, _koreaTimeZone);
        return koreaNow.ToString("yyyy-MM-dd");
    }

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

        _ = Task.Run(async () =>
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
                // The next chat or clean shutdown will retry the save.
            }
        }, token);
    }

    private void PruneOldDays()
    {
        lock (_gate)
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
            var document = JsonSerializer.Deserialize<AppDataDocument>(json, JsonOptions) ?? new AppDataDocument();
            document.Config ??= new AppConfig();
            document.Days ??= new Dictionary<string, DayStats>(StringComparer.Ordinal);

            foreach (var day in document.Days.Values)
            {
                day.Users ??= new Dictionary<string, UserStats>(StringComparer.Ordinal);
            }

            return document;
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
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        lock (_gate)
        {
            _pendingSave?.Cancel();
            _pendingSave?.Dispose();
            _pendingSave = null;
        }

        await SaveNowAsync().ConfigureAwait(false);
    }
}

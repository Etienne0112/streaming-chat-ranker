using StreamingChatRanker.Core.Platforms;

namespace StreamingChatRanker.Core.Stats;

public enum ChatVerdict
{
    Counted,
    CountingPaused,
    Streamer,
    Hidden,
    ExcludedName,
    Cooldown
}

public sealed record ProcessedChat(ChatEvent Chat, ChatVerdict Verdict, DateTimeOffset ReceivedAt)
{
    public bool Counted => Verdict == ChatVerdict.Counted;
}

/// <summary>
/// Every chat from every platform goes through here: filters decide whether it counts,
/// and counted chats are written to the store in batches.
/// </summary>
public sealed class ChatPipeline : IAsyncDisposable
{
    private readonly RankingStore _store;
    private readonly object _gate = new();
    private readonly List<CountedChat> _pending = [];
    private readonly Dictionary<string, DateTimeOffset> _lastCounted = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _flushGate = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Task _runTask;
    private AppSettings _settings;
    private HashSet<string> _excluded;
    private int _acceptedSinceCleanup;
    private int _disposeStarted;

    public ChatPipeline(RankingStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _settings = store.GetSettings();
        _excluded = new HashSet<string>(_settings.ExcludedNames, StringComparer.OrdinalIgnoreCase);
        _store.SettingsChanged += OnSettingsChanged;
        _runTask = Task.Run(() => RunAsync(_cancellation.Token));
    }

    /// <summary>Raised for every chat, counted or not, as soon as it arrives.</summary>
    public event EventHandler<ProcessedChat>? ChatProcessed;

    /// <summary>Raised after a batch changed the ranking. The argument is the new revision.</summary>
    public event EventHandler<long>? RankingChanged;

    public ProcessedChat Accept(ChatEvent chat, DateTimeOffset? receivedAt = null)
    {
        ArgumentNullException.ThrowIfNull(chat);
        var now = receivedAt ?? DateTimeOffset.Now;
        ChatVerdict verdict;
        lock (_gate)
        {
            verdict = DecideLocked(chat, now);
            if (verdict == ChatVerdict.Counted)
            {
                _pending.Add(new CountedChat(chat, now));
            }
        }

        var processed = new ProcessedChat(chat, verdict, now);
        ChatProcessed?.Invoke(this, processed);
        return processed;
    }

    private ChatVerdict DecideLocked(ChatEvent chat, DateTimeOffset now)
    {
        if (!_settings.CountingEnabled)
        {
            return ChatVerdict.CountingPaused;
        }

        if (chat.IsHidden && _settings.ExcludeHiddenChats)
        {
            return ChatVerdict.Hidden;
        }

        if (chat.IsStreamer && _settings.ExcludeStreamer)
        {
            return ChatVerdict.Streamer;
        }

        if (_excluded.Count > 0 &&
            (_excluded.Contains(chat.Nickname) || _excluded.Contains(chat.UserId) || _excluded.Contains(chat.UserKey)))
        {
            return ChatVerdict.ExcludedName;
        }

        var key = chat.UserKey;
        if (_settings.SpamProtectionEnabled && _settings.SpamCooldownSeconds > 0 &&
            _lastCounted.TryGetValue(key, out var previous) &&
            now - previous < TimeSpan.FromSeconds(_settings.SpamCooldownSeconds))
        {
            return ChatVerdict.Cooldown;
        }

        _lastCounted[key] = now;
        if (++_acceptedSinceCleanup >= 2_000)
        {
            _acceptedSinceCleanup = 0;
            foreach (var expired in _lastCounted.Where(pair => now - pair.Value > TimeSpan.FromMinutes(10))
                         .Select(pair => pair.Key).ToArray())
            {
                _lastCounted.Remove(expired);
            }
        }

        return ChatVerdict.Counted;
    }

    public async Task FlushAsync()
    {
        await _flushGate.WaitAsync().ConfigureAwait(false);
        try
        {
            CountedChat[] batch;
            lock (_gate)
            {
                if (_pending.Count == 0)
                {
                    return;
                }

                batch = [.. _pending];
                _pending.Clear();
            }

            long revision;
            try
            {
                revision = _store.Apply(batch);
            }
            catch
            {
                lock (_gate)
                {
                    _pending.InsertRange(0, batch);
                }

                throw;
            }

            RankingChanged?.Invoke(this, revision);
        }
        finally
        {
            _flushGate.Release();
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                double seconds;
                lock (_gate)
                {
                    seconds = _settings.BatchUpdateSeconds;
                }

                // A settings change wakes the loop so a new interval applies right away.
                await _wake.WaitAsync(TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 60)), cancellationToken)
                    .ConfigureAwait(false);
                await FlushAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
                // A failed write is retried with the next batch; the chats stay queued.
            }
        }
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        var settings = _store.GetSettings();
        lock (_gate)
        {
            _settings = settings;
            _excluded = new HashSet<string>(settings.ExcludedNames, StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            if (_wake.CurrentCount == 0)
            {
                _wake.Release();
            }
        }
        catch (Exception exception) when (exception is ObjectDisposedException or SemaphoreFullException)
        {
            // Shutting down, or a wake-up is already queued.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
        {
            return;
        }

        _store.SettingsChanged -= OnSettingsChanged;
        _cancellation.Cancel();
        try
        {
            await _runTask.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The loop only ends by cancellation.
        }

        try
        {
            await FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            _cancellation.Dispose();
            _wake.Dispose();
            _flushGate.Dispose();
        }
    }
}

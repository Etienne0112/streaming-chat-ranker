namespace ChatBossBattle.Game;

/// <summary>
/// Collects counted chats and applies them to the boss once per update interval, so a busy chat
/// produces one overlay animation per interval instead of one per message.
/// </summary>
public sealed class BossBatcher : IAsyncDisposable
{
    private readonly BossGame _game;
    private readonly object _queueGate = new();
    private readonly List<BossHit> _pending = [];
    private readonly SemaphoreSlim _flushGate = new(1, 1);
    private readonly SemaphoreSlim _intervalChanged = new(0, 1);
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Task _runTask;
    private bool _accepting = true;
    private int _disposeStarted;

    public BossBatcher(BossGame game)
    {
        _game = game ?? throw new ArgumentNullException(nameof(game));
        _runTask = Task.Run(() => RunAsync(_cancellation.Token));
    }

    public event Action<BossBatchResult>? BatchApplied;
    public event Action<Exception>? ProcessingFailed;

    public int PendingCount
    {
        get
        {
            lock (_queueGate)
            {
                return _pending.Count;
            }
        }
    }

    /// <summary>
    /// Queues one counted chat. Returns false when it is dropped: the boss battle is switched off
    /// (chats sent meanwhile must not hit the boss later) or the app is closing.
    /// </summary>
    public bool Enqueue(BossHit hit)
    {
        lock (_queueGate)
        {
            if (!_accepting || !_game.BossEnabled)
            {
                return false;
            }

            _pending.Add(hit);
            return true;
        }
    }

    /// <summary>Applies everything queued so far right now.</summary>
    public async Task<BossBatchResult?> FlushAsync(
        DateTimeOffset? appliedAt = null,
        CancellationToken cancellationToken = default)
    {
        await _flushGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var batch = TakePending();
            if (batch.Count == 0)
            {
                return null;
            }

            BossBatchResult result;
            try
            {
                result = _game.ApplyBatch(batch, appliedAt);
            }
            catch
            {
                RestorePending(batch);
                throw;
            }

            NotifyBatchApplied(result);
            return result;
        }
        finally
        {
            _flushGate.Release();
        }
    }

    /// <summary>
    /// Applies the queued chats with the settings they arrived under, then runs the change.
    /// Use this for every settings change so it never rewrites hits that were already made.
    /// </summary>
    public async Task<BossBatchResult?> FlushThenReconfigureAsync(
        Action updateConfiguration,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(updateConfiguration);
        await _flushGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            BossBatchResult? result = null;
            lock (_queueGate)
            {
                var batch = new List<BossHit>(_pending);
                _pending.Clear();

                var batchApplied = false;
                try
                {
                    if (batch.Count > 0)
                    {
                        result = _game.ApplyBatch(batch);
                        batchApplied = true;
                    }

                    updateConfiguration();
                }
                catch
                {
                    if (!batchApplied && batch.Count > 0)
                    {
                        _pending.InsertRange(0, batch);
                    }

                    throw;
                }
            }

            // The interval may have changed; restart the current wait with the new one.
            SignalIntervalChanged();
            if (result is not null)
            {
                result = result with { State = _game.GetState() };
                NotifyBatchApplied(result);
            }

            return result;
        }
        finally
        {
            _flushGate.Release();
        }
    }

    private List<BossHit> TakePending()
    {
        lock (_queueGate)
        {
            if (_pending.Count == 0)
            {
                return [];
            }

            var batch = new List<BossHit>(_pending);
            _pending.Clear();
            return batch;
        }
    }

    private void RestorePending(IReadOnlyList<BossHit> batch)
    {
        lock (_queueGate)
        {
            _pending.InsertRange(0, batch);
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var interval = TimeSpan.FromSeconds(Math.Clamp(_game.BatchUpdateSeconds, 1, 60));
                var configurationChanged =
                    await _intervalChanged.WaitAsync(interval, cancellationToken).ConfigureAwait(false);
                if (configurationChanged)
                {
                    continue;
                }

                await FlushAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                NotifyProcessingFailed(exception);
            }
        }
    }

    private void NotifyBatchApplied(BossBatchResult result)
    {
        var handlers = BatchApplied?.GetInvocationList();
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in handlers.Cast<Action<BossBatchResult>>())
        {
            try
            {
                handler(result);
            }
            catch (Exception exception)
            {
                NotifyProcessingFailed(exception);
            }
        }
    }

    private void NotifyProcessingFailed(Exception exception)
    {
        var handlers = ProcessingFailed?.GetInvocationList();
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in handlers.Cast<Action<Exception>>())
        {
            try
            {
                handler(exception);
            }
            catch (Exception)
            {
                // A listener that fails must not stop the batches.
            }
        }
    }

    private void SignalIntervalChanged()
    {
        try
        {
            if (_intervalChanged.CurrentCount == 0)
            {
                _intervalChanged.Release();
            }
        }
        catch (ObjectDisposedException)
        {
            // Already closed.
        }
        catch (SemaphoreFullException)
        {
            // Another change already queued a wake-up.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
        {
            return;
        }

        lock (_queueGate)
        {
            _accepting = false;
        }

        _cancellation.Cancel();
        SignalIntervalChanged();
        try
        {
            await _runTask.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            NotifyProcessingFailed(exception);
        }

        try
        {
            // Chats that arrived just before closing still count.
            await FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            _cancellation.Dispose();
            _intervalChanged.Dispose();
            _flushGate.Dispose();
        }
    }
}

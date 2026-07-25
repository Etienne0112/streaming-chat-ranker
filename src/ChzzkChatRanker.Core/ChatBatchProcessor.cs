using ChzzkChatRanker.Core.Models;

namespace ChzzkChatRanker.Core;

public enum ChatQueueResult
{
    Accepted,
    RejectedByCooldown,
    FeaturesDisabled
}

public readonly record struct ChatProcessingOptions(
    bool RankingEnabled,
    bool BossEnabled,
    bool SpamProtectionEnabled,
    double SpamCooldownSeconds,
    double BatchUpdateSeconds);

public sealed class ChatBatchProcessor : IAsyncDisposable
{
    private readonly StatsStore _store;
    private readonly ChatCooldownGate _cooldownGate = new();
    private readonly object _queueGate = new();
    private readonly List<QueuedChatMessage> _pending = [];
    private readonly SemaphoreSlim _flushGate = new(1, 1);
    private readonly SemaphoreSlim _intervalChanged = new(0, 1);
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Task _runTask;
    private bool _accepting = true;
    private int _disposeStarted;

    public ChatBatchProcessor(StatsStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _runTask = RunAsync(_cancellation.Token);
    }

    public event EventHandler<BatchApplyResult>? BatchApplied;
    public event EventHandler<Exception>? ProcessingFailed;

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

    public ChatQueueResult Enqueue(ChatMessage message, DateTimeOffset? receivedAt = null)
    {
        ArgumentNullException.ThrowIfNull(message);
        var now = receivedAt ?? DateTimeOffset.UtcNow;

        lock (_queueGate)
        {
            ObjectDisposedException.ThrowIf(!_accepting, this);
            var options = _store.GetProcessingOptions();
            if (!options.RankingEnabled && !options.BossEnabled)
            {
                return ChatQueueResult.FeaturesDisabled;
            }

            if (!_cooldownGate.TryAccept(
                    message,
                    options.SpamProtectionEnabled,
                    options.SpamCooldownSeconds,
                    now))
            {
                return ChatQueueResult.RejectedByCooldown;
            }

            _pending.Add(new QueuedChatMessage(message, now));
            return ChatQueueResult.Accepted;
        }
    }

    public async Task<BatchApplyResult?> FlushAsync(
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

            BatchApplyResult result;
            try
            {
                result = _store.ApplyBatch(batch, appliedAt);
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

    public async Task<BatchApplyResult?> FlushThenReconfigureAsync(
        Action updateConfiguration,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(updateConfiguration);
        await _flushGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            BatchApplyResult? result = null;
            lock (_queueGate)
            {
                ObjectDisposedException.ThrowIf(!_accepting, this);
                var batch = _pending.Count == 0
                    ? []
                    : new List<QueuedChatMessage>(_pending);
                _pending.Clear();

                var batchApplied = false;
                try
                {
                    if (batch.Count > 0)
                    {
                        result = _store.ApplyBatch(batch);
                        batchApplied = true;
                    }

                    updateConfiguration();
                    _cooldownGate.Clear();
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

            SignalIntervalChanged();
            if (result is not null)
            {
                result = result with { Snapshot = _store.GetOverlaySnapshot() };
                NotifyBatchApplied(result);
            }

            return result;
        }
        finally
        {
            _flushGate.Release();
        }
    }

    public void ClearCooldowns() => _cooldownGate.Clear();

    public void NotifyConfigChanged() => SignalIntervalChanged();

    private List<QueuedChatMessage> TakePending()
    {
        lock (_queueGate)
        {
            if (_pending.Count == 0)
            {
                return [];
            }

            var batch = new List<QueuedChatMessage>(_pending);
            _pending.Clear();
            return batch;
        }
    }

    private void RestorePending(IReadOnlyList<QueuedChatMessage> batch)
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
                var options = _store.GetProcessingOptions();
                var interval = TimeSpan.FromSeconds(
                    Math.Clamp(options.BatchUpdateSeconds, 1, 60));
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

    private void NotifyBatchApplied(BatchApplyResult result)
    {
        var handlers = BatchApplied?.GetInvocationList();
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in handlers.Cast<EventHandler<BatchApplyResult>>())
        {
            try
            {
                handler(this, result);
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

        foreach (var handler in handlers.Cast<EventHandler<Exception>>())
        {
            try
            {
                handler(this, exception);
            }
            catch
            {
                // A diagnostic subscriber must not stop batch processing.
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
            // Shutdown already completed.
        }
        catch (SemaphoreFullException)
        {
            // Another configuration change already queued a wake-up.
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

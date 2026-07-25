using ChzzkChatRanker.Core.Models;

namespace ChzzkChatRanker.Core;

public sealed class ChatCooldownGate
{
    private readonly object _gate = new();
    private readonly Dictionary<string, DateTimeOffset> _lastAccepted = new(StringComparer.Ordinal);
    private int _requestsSinceCleanup;

    public bool TryAccept(
        ChatMessage message,
        bool enabled,
        double cooldownSeconds,
        DateTimeOffset? receivedAt = null)
    {
        ArgumentNullException.ThrowIfNull(message);
        var now = receivedAt ?? DateTimeOffset.UtcNow;
        var cooldown = TimeSpan.FromSeconds(Math.Clamp(cooldownSeconds, 0, 300));

        lock (_gate)
        {
            if (enabled &&
                cooldown > TimeSpan.Zero &&
                _lastAccepted.TryGetValue(message.UserIdHash, out var previous) &&
                now - previous < cooldown)
            {
                return false;
            }

            _lastAccepted[message.UserIdHash] = now;
            _requestsSinceCleanup++;
            if (_requestsSinceCleanup >= 2_000)
            {
                CleanupLocked(now, TimeSpan.FromMinutes(10));
                _requestsSinceCleanup = 0;
            }

            return true;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _lastAccepted.Clear();
            _requestsSinceCleanup = 0;
        }
    }

    private void CleanupLocked(DateTimeOffset now, TimeSpan retention)
    {
        var expired = _lastAccepted
            .Where(pair => now - pair.Value > retention)
            .Select(pair => pair.Key)
            .ToArray();

        foreach (var key in expired)
        {
            _lastAccepted.Remove(key);
        }
    }
}

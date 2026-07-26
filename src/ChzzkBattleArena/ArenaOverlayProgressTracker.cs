using System.Text.Json;

namespace ChzzkBattleArena;

internal readonly record struct ArenaOverlayProgress(string BattleId, long Tick)
{
    private const int MaximumBattleIdLength = 128;
    private const long MaximumTick = 1_000_000_000;

    public static ArenaOverlayProgress Parse(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object ||
            !payload.TryGetProperty("battleId", out var battleIdElement) ||
            battleIdElement.ValueKind != JsonValueKind.String)
        {
            throw new ArgumentException("전투 진행 정보에 올바른 battleId가 필요합니다.");
        }

        var battleId = battleIdElement.GetString();
        if (string.IsNullOrWhiteSpace(battleId) ||
            battleId.Length > MaximumBattleIdLength ||
            battleId.Any(char.IsControl))
        {
            throw new ArgumentException("전투 진행 정보의 battleId가 올바르지 않습니다.");
        }

        if (!payload.TryGetProperty("tick", out var tickElement) ||
            tickElement.ValueKind != JsonValueKind.Number ||
            !tickElement.TryGetInt64(out var tick) ||
            tick is < 0 or > MaximumTick)
        {
            throw new ArgumentException("전투 진행 정보의 tick이 올바르지 않습니다.");
        }

        return new ArenaOverlayProgress(battleId, tick);
    }
}

internal readonly record struct ArenaOverlayProgressReceipt(
    string BattleId,
    long Tick,
    bool Advanced);

internal sealed class ArenaOverlayProgressTracker
{
    private readonly object _gate = new();
    private string? _battleId;
    private long _highestTick = -1;
    private DateTimeOffset _lastAdvancedAt;

    public ArenaOverlayProgressReceipt Accept(
        ArenaOverlayProgress progress,
        string activeBattleId,
        DateTimeOffset receivedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(activeBattleId);
        if (!string.Equals(progress.BattleId, activeBattleId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("현재 진행 중인 전투와 battleId가 일치하지 않습니다.");
        }

        lock (_gate)
        {
            if (!string.Equals(_battleId, activeBattleId, StringComparison.Ordinal))
            {
                _battleId = activeBattleId;
                _highestTick = -1;
                _lastAdvancedAt = default;
            }

            var advanced = progress.Tick > _highestTick;
            if (advanced)
            {
                _highestTick = progress.Tick;
                _lastAdvancedAt = receivedAt;
            }

            return new ArenaOverlayProgressReceipt(
                progress.BattleId,
                progress.Tick,
                advanced);
        }
    }

    public bool HasAdvancedRecently(
        string battleId,
        DateTimeOffset now,
        TimeSpan freshness)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(battleId);
        if (freshness < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(freshness));
        }

        lock (_gate)
        {
            if (!string.Equals(_battleId, battleId, StringComparison.Ordinal) ||
                _highestTick < 0 ||
                _lastAdvancedAt == default)
            {
                return false;
            }

            return now - _lastAdvancedAt <= freshness;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _battleId = null;
            _highestTick = -1;
            _lastAdvancedAt = default;
        }
    }
}

namespace ChzzkChatRanker.Core.Models;

public sealed class AppDataDocument
{
    public int Version { get; set; } = 2;
    public AppConfig Config { get; set; } = new();
    public Dictionary<string, DayStats> Days { get; set; } = new(StringComparer.Ordinal);
    public BossProgress BossProgress { get; set; } = new();
    public long StateRevision { get; set; }
}

public sealed class AppConfig
{
    public string ChannelInput { get; set; } = string.Empty;
    public bool AutoConnect { get; set; } = true;
    public bool RankingEnabled { get; set; } = true;
    public bool BossEnabled { get; set; } = true;
    public bool SpamProtectionEnabled { get; set; } = true;
    public double SpamCooldownSeconds { get; set; } = 2;
    public double BatchUpdateSeconds { get; set; } = 1;
    public int HitAnimationMilliseconds { get; set; } = 550;
    public double NextStageDelaySeconds { get; set; } = 4;
    public List<BossStageConfig> BossStages { get; set; } = BossStageConfig.CreateDefaults();
}

public sealed class BossStageConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "새 보스";
    public string Icon { get; set; } = "👾";
    public int MaxHealth { get; set; } = 100;
    public int DamagePerChat { get; set; } = 5;
    public string IdleImageFile { get; set; } = string.Empty;
    public string HitImageFile { get; set; } = string.Empty;
    public string DefeatedImageFile { get; set; } = string.Empty;

    public static List<BossStageConfig> CreateDefaults() =>
    [
        new()
        {
            Id = "default-slime-king",
            Name = "슬라임 킹",
            Icon = "🟢",
            MaxHealth = 100,
            DamagePerChat = 5
        },
        new()
        {
            Id = "default-rock-golem",
            Name = "바위 골렘",
            Icon = "🗿",
            MaxHealth = 250,
            DamagePerChat = 8
        },
        new()
        {
            Id = "default-ancient-dragon",
            Name = "고대 드래곤",
            Icon = "🐉",
            MaxHealth = 500,
            DamagePerChat = 10
        }
    ];
}

public sealed class BossProgress
{
    public string CurrentStageId { get; set; } = string.Empty;
    public int StageNumber { get; set; } = 1;
    public int CurrentHealth { get; set; }
    public int Cycle { get; set; }
    public bool IsDefeated { get; set; }
    public DateTimeOffset? DefeatedAt { get; set; }
    public DateTimeOffset? NextStageAt { get; set; }
    public double? PausedNextStageSeconds { get; set; }
    public string DefeatedBy { get; set; } = string.Empty;
    public long EventSequence { get; set; }
    public string LastEventType { get; set; } = "spawn";
    public string LastAttacker { get; set; } = string.Empty;
    public List<string> LastAttackerNames { get; set; } = [];
    public int LastAttackerCount { get; set; }
    public int LastDamage { get; set; }
    public int LastHitCount { get; set; }
    public DateTimeOffset LastEventAt { get; set; }
}

public sealed class DayStats
{
    public int TotalMessages { get; set; }
    public DateTimeOffset? FirstMessageAt { get; set; }
    public DateTimeOffset? LastMessageAt { get; set; }
    public Dictionary<string, UserStats> Users { get; set; } = new(StringComparer.Ordinal);
}

public sealed class UserStats
{
    public string Nickname { get; set; } = string.Empty;
    public string UserRoleCode { get; set; } = string.Empty;
    public int Count { get; set; }
    public DateTimeOffset LastChatAt { get; set; }
}

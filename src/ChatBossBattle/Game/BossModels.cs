namespace ChatBossBattle.Game;

/// <summary>Everything kept in boss.json: settings, the fight in progress and the import note.</summary>
public sealed class BossDocument
{
    public int Version { get; set; } = 1;
    public BossSettings Settings { get; set; } = new();
    public BossProgress Progress { get; set; } = new();
    public long Revision { get; set; }

    /// <summary>Set once when settings were brought over from CHZZK Chat Ranker 1.x.</summary>
    public LegacyImportNote? LegacyImport { get; set; }
}

public sealed class BossSettings
{
    public bool BossEnabled { get; set; } = true;

    /// <summary>Counted chats are collected for this long, then applied to the boss in one go.</summary>
    public double BatchUpdateSeconds { get; set; } = 1;

    public int HitAnimationMilliseconds { get; set; } = 550;
    public double NextStageDelaySeconds { get; set; } = 4;
    public List<BossStageConfig> Stages { get; set; } = BossStageConfig.CreateDefaults();

    /// <summary>How the OBS overlay looks. A settings file from before this existed gets the defaults.</summary>
    public BossOverlayStyle OverlayStyle { get; set; } = new();
}

public sealed class BossStageConfig
{
    public const int MaximumStages = 50;
    public const int MaximumNameLength = 40;
    public const int MaximumHealth = 10_000_000;
    public const int MaximumDamage = 1_000_000;
    public const string DefaultIcon = "👾";

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "새 보스";
    public string Icon { get; set; } = DefaultIcon;
    public int MaxHealth { get; set; } = 100;
    public int DamagePerChat { get; set; } = 5;
    public string IdleImageFile { get; set; } = string.Empty;
    public string HitImageFile { get; set; } = string.Empty;
    public string DefeatedImageFile { get; set; } = string.Empty;

    public BossStageConfig Clone() => new()
    {
        Id = Id,
        Name = Name,
        Icon = Icon,
        MaxHealth = MaxHealth,
        DamagePerChat = DamagePerChat,
        IdleImageFile = IdleImageFile,
        HitImageFile = HitImageFile,
        DefeatedImageFile = DefeatedImageFile
    };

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

/// <summary>The fight in progress. Field names match CHZZK Chat Ranker 1.x so its file can be read as is.</summary>
public sealed class BossProgress
{
    public string CurrentStageId { get; set; } = string.Empty;
    public int StageNumber { get; set; } = 1;
    public int CurrentHealth { get; set; }

    /// <summary>How many times the stage list has wrapped back to its first boss.</summary>
    public int Cycle { get; set; }

    public bool IsDefeated { get; set; }
    public DateTimeOffset? DefeatedAt { get; set; }
    public DateTimeOffset? NextStageAt { get; set; }

    /// <summary>Time left until the next stage, kept while the boss battle is switched off.</summary>
    public double? PausedNextStageSeconds { get; set; }

    public string DefeatedBy { get; set; } = string.Empty;

    /// <summary>Goes up on every hit batch, kill and spawn; the overlay plays an animation when it changes.</summary>
    public long EventSequence { get; set; }

    public string LastEventType { get; set; } = "spawn";
    public string LastAttacker { get; set; } = string.Empty;
    public List<string> LastAttackerNames { get; set; } = [];
    public int LastAttackerCount { get; set; }
    public int LastDamage { get; set; }
    public int LastHitCount { get; set; }
    public DateTimeOffset LastEventAt { get; set; }
}

/// <summary>What the first run brought over from the old app, shown once in the window.</summary>
public sealed class LegacyImportNote
{
    public DateTimeOffset ImportedAt { get; set; }
    public int StageCount { get; set; }
    public int ImageCount { get; set; }
    public int FailedImageCount { get; set; }
    public int StageNumber { get; set; }
    public string BossName { get; set; } = string.Empty;

    /// <summary>Empty when the import worked; otherwise what went wrong.</summary>
    public string Problem { get; set; } = string.Empty;

    public bool Acknowledged { get; set; }

    public LegacyImportNote Clone() => (LegacyImportNote)MemberwiseClone();
}

/// <summary>The boss as the overlay page and the window show it.</summary>
public sealed record BossSnapshot(
    int StageNumber,
    string StageId,
    string Name,
    string Icon,
    int MaxHealth,
    int CurrentHealth,
    int DamagePerChat,
    double HealthRatio,
    bool IsDefeated,
    string DefeatedBy,
    double SecondsUntilNextStage,
    long? NextStageAtUnixMilliseconds,
    long EventSequence,
    string EventType,
    string LastAttacker,
    IReadOnlyList<string> LastAttackerNames,
    int LastAttackerCount,
    int LastDamage,
    int LastHitCount,
    int HitAnimationMilliseconds,
    string IdleImageFile,
    string HitImageFile,
    string DefeatedImageFile,
    int Cycle,
    int StageIndex,
    int StageCount);

/// <summary>The JSON served at /api/state.</summary>
/// <param name="StyleRevision">Changes whenever settings are saved; the overlay then asks /api/style again.</param>
public sealed record BossState(
    long Revision,
    bool BossEnabled,
    double BatchUpdateSeconds,
    BossSnapshot Boss,
    long StyleRevision);

/// <summary>One counted chat: a stable user id and the name to show.</summary>
public readonly record struct BossHit(string UserKey, string Nickname);

public sealed record BossBatchResult(
    BossState State,
    int ProcessedMessages,
    int AppliedBossHits);

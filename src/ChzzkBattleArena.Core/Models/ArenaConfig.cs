namespace ChzzkBattleArena.Core.Models;

public sealed class ArenaConfig
{
    public ArenaLayoutConfig Layout { get; set; } = new();
    public ArenaPhysicsConfig Physics { get; set; } = new();
    public AvatarConfig Avatar { get; set; } = new();
    public ArenaAssetConfig Assets { get; set; } = new();
    public List<PlatformConfig> Platforms { get; set; } = PlatformConfig.CreateDefaults();
    public List<string> TeamColors { get; set; } =
    [
        "#FF5B79",
        "#4DA3FF",
        "#65D66E",
        "#FFC857",
        "#B77CFF",
        "#45D6C6",
        "#FF8A45",
        "#E56BEA"
    ];
    public string ActiveRewardId { get; set; } = "winner-crown";
    public List<CosmeticRewardDefinition> Rewards { get; set; } =
    [
        new()
        {
            Id = "winner-crown",
            DisplayName = "승리의 왕관",
            Slot = CosmeticSlot.Head,
            ImageFile = "winner-crown.png",
            Enabled = true
        }
    ];
}

public sealed class ArenaLayoutConfig
{
    public int Width { get; set; } = 1920;
    public int Height { get; set; } = 1080;
    public ArenaRectangle ReservedArea { get; set; } = new()
    {
        X = 1620,
        Y = 780,
        Width = 300,
        Height = 300
    };
}

public sealed class ArenaRectangle
{
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
}

public sealed class ArenaPhysicsConfig
{
    public double FixedStepSeconds { get; set; } = 1d / 60d;
    public double Gravity { get; set; } = 1900;
    public double MinimumHorizontalSpeed { get; set; } = 90;
    public double MaximumHorizontalSpeed { get; set; } = 170;
    public int MinimumCollisionDamage { get; set; } = 5;
    public int MaximumCollisionDamage { get; set; } = 18;
    public double CollisionKnockback { get; set; } = 150;
    public int CollisionCooldownMilliseconds { get; set; } = 350;
    public double WallBounceFactor { get; set; } = 1;
    public double FighterBounceFactor { get; set; } = 1;
    public int MaximumBattleSeconds { get; set; } = 600;
}

public sealed class AvatarConfig
{
    public int MaximumHealth { get; set; } = 100;
    public double Width { get; set; } = 48;
    public double Height { get; set; } = 64;
    public double SpawnMinimumY { get; set; } = 16;
    public double SpawnMaximumY { get; set; } = 260;
    public int MaximumNicknameCharacters { get; set; } = 12;
    public int MaximumChatCharacters { get; set; } = 24;
    public int ChatDisplayMilliseconds { get; set; } = 4500;
    public int SpawnProtectionMilliseconds { get; set; } = 1200;
}

public sealed class ArenaAssetConfig
{
    public string BackgroundImageFile { get; set; } = string.Empty;
    public string AvatarBaseImageFile { get; set; } = "avatar.png";
    public string TileImageFile { get; set; } = "tile.png";
    public string HealthBarFrameImageFile { get; set; } = string.Empty;
    public string HealthBarFillImageFile { get; set; } = string.Empty;
}

public sealed class PlatformConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; } = 240;
    public double Height { get; set; } = 32;
    public bool IsGround { get; set; }
    public string TileImageFile { get; set; } = string.Empty;

    public static List<PlatformConfig> CreateDefaults() =>
    [
        new()
        {
            Id = "ground",
            X = 0,
            Y = 1032,
            Width = 1920,
            Height = 48,
            IsGround = true
        },
        new() { Id = "platform-left", X = 180, Y = 790, Width = 360, Height = 32 },
        new() { Id = "platform-middle", X = 770, Y = 620, Width = 380, Height = 32 },
        new() { Id = "platform-right", X = 1370, Y = 760, Width = 300, Height = 32 },
        new() { Id = "platform-high-left", X = 420, Y = 390, Width = 260, Height = 32 },
        new() { Id = "platform-high-right", X = 1240, Y = 350, Width = 280, Height = 32 }
    ];
}

public sealed class CosmeticRewardDefinition
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string DisplayName { get; set; } = "새 보상";
    public CosmeticSlot Slot { get; set; } = CosmeticSlot.Head;
    public string ImageFile { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
}

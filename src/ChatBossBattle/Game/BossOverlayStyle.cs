using System.Globalization;

namespace ChatBossBattle.Game;

/// <summary>
/// How the boss overlay looks. The overlay page reads this from /api/style and turns it into CSS.
/// The defaults draw the overlay exactly as it looked before there was anything to choose.
/// </summary>
public sealed class BossOverlayStyle
{
    public const int MaximumCustomCssLength = 20_000;
    public const string DefaultAccentColor = "#00FFA3";
    public const string DefaultTextColor = "#FFFFFF";
    public const string DefaultBackgroundColor = "#0C0F14";

    /// <summary>The preset these values started from, or "custom" once something was changed by hand.</summary>
    public string Theme { get; set; } = "classic";

    /// <summary>The health bar and the stage label. Colors are #RRGGBB.</summary>
    public string AccentColor { get; set; } = DefaultAccentColor;

    public string TextColor { get; set; } = DefaultTextColor;
    public string BackgroundColor { get; set; } = DefaultBackgroundColor;

    /// <summary>0 (no background at all, the look the overlay always had) to 100 (solid).</summary>
    public int BackgroundOpacity { get; set; }

    /// <summary>A font installed on this computer. Empty uses the overlay's default.</summary>
    public string FontFamily { get; set; } = string.Empty;

    /// <summary>Size of everything in percent, 50 to 200.</summary>
    public int Scale { get; set; } = 100;

    /// <summary>Corners of the background and of the health bar, 0 to 40.</summary>
    public int CornerRadius { get; set; } = 18;

    /// <summary>The boss picture (or its icon).</summary>
    public bool ShowBoss { get; set; } = true;

    public bool ShowName { get; set; }

    /// <summary>The "STAGE 3" line.</summary>
    public bool ShowStage { get; set; }

    /// <summary>Who attacked last and who landed the kill.</summary>
    public bool ShowMessage { get; set; } = true;

    /// <summary>The words "BOSS HP".</summary>
    public bool ShowHpLabel { get; set; } = true;

    public bool ShowHpNumbers { get; set; } = true;
    public bool ShowHpBar { get; set; } = true;

    /// <summary>A dark outline behind the text, so it stays readable over the game picture.</summary>
    public bool TextShadow { get; set; } = true;

    /// <summary>The boss shaking when it is hit.</summary>
    public bool HitAnimation { get; set; } = true;

    /// <summary>Extra CSS added after everything else, for changes the options above do not cover.</summary>
    public string CustomCss { get; set; } = string.Empty;

    public BossOverlayStyle Clone() => (BossOverlayStyle)MemberwiseClone();

    public void Normalize()
    {
        Theme = string.IsNullOrWhiteSpace(Theme) ? "custom" : Limit(Theme.Trim(), 40);
        AccentColor = NormalizeColor(AccentColor, DefaultAccentColor);
        TextColor = NormalizeColor(TextColor, DefaultTextColor);
        BackgroundColor = NormalizeColor(BackgroundColor, DefaultBackgroundColor);
        BackgroundOpacity = Math.Clamp(BackgroundOpacity, 0, 100);
        FontFamily = CleanFontFamily(FontFamily);
        Scale = Math.Clamp(Scale, 50, 200);
        CornerRadius = Math.Clamp(CornerRadius, 0, 40);
        CustomCss = Limit(CustomCss ?? string.Empty, MaximumCustomCssLength);
    }

    /// <summary>Copies the look of a preset and keeps the font, size, shown parts and custom CSS.</summary>
    public void ApplyPreset(BossOverlayPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        Theme = preset.Id;
        AccentColor = preset.AccentColor;
        TextColor = preset.TextColor;
        BackgroundColor = preset.BackgroundColor;
        BackgroundOpacity = preset.BackgroundOpacity;
        CornerRadius = preset.CornerRadius;
        TextShadow = preset.TextShadow;
        Normalize();
    }

    /// <summary>What /api/style serves. The names are the ones the overlay page reads.</summary>
    public object ToResponse(long revision) => new
    {
        revision,
        theme = Theme,
        accent = AccentColor,
        text = TextColor,
        background = BackgroundColor,
        opacity = BackgroundOpacity,
        font = FontFamily,
        scale = Scale,
        radius = CornerRadius,
        showBoss = ShowBoss,
        showName = ShowName,
        showStage = ShowStage,
        showMessage = ShowMessage,
        showHpLabel = ShowHpLabel,
        showHpNumbers = ShowHpNumbers,
        showHpBar = ShowHpBar,
        shadow = TextShadow,
        hitAnimation = HitAnimation,
        css = CustomCss
    };

    /// <summary>Returns #RRGGBB in upper case, or the fallback when the text is not a color.</summary>
    public static string NormalizeColor(string? value, string fallback) =>
        TryParseColor(value, out var red, out var green, out var blue)
            ? $"#{red:X2}{green:X2}{blue:X2}"
            : fallback;

    /// <summary>Accepts #RGB, #RRGGBB and the same without the leading #.</summary>
    public static bool TryParseColor(string? value, out byte red, out byte green, out byte blue)
    {
        red = green = blue = 0;
        var text = (value ?? string.Empty).Trim();
        if (text.StartsWith('#'))
        {
            text = text[1..];
        }

        if (text.Length == 3)
        {
            text = string.Concat(text.Select(letter => new string(letter, 2)));
        }

        if (text.Length != 6 ||
            !text.All(char.IsAsciiHexDigit) ||
            !uint.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var number))
        {
            return false;
        }

        red = (byte)(number >> 16);
        green = (byte)(number >> 8);
        blue = (byte)number;
        return true;
    }

    /// <summary>A font name goes into CSS as text, so it may not contain anything that could end the value.</summary>
    public static string CleanFontFamily(string? value)
    {
        var cleaned = new string((value ?? string.Empty)
            .Where(letter => !char.IsControl(letter) && letter is not (';' or '{' or '}' or '<' or '>' or '"' or '\'' or '\\'))
            .ToArray()).Trim();
        return Limit(cleaned, 80).Trim();
    }

    private static string Limit(string value, int length) => value.Length <= length ? value : value[..length];
}

/// <summary>A ready-made look the streamer can start from.</summary>
public sealed record BossOverlayPreset(
    string Id,
    string Name,
    string AccentColor,
    string TextColor,
    string BackgroundColor,
    int BackgroundOpacity,
    int CornerRadius,
    bool TextShadow)
{
    public static IReadOnlyList<BossOverlayPreset> All { get; } =
    [
        new("classic", "배경 없음", "#00FFA3", "#FFFFFF", "#0C0F14", 0, 18, true),
        new("glass", "어두운 유리", "#5EEAD4", "#FFFFFF", "#0C0F14", 82, 22, false),
        new("light", "밝은 카드", "#0F9D94", "#111827", "#FFFFFF", 94, 18, false),
        new("neon", "네온", "#F472B6", "#FDF4FF", "#1A0B2E", 86, 10, false),
        new("ember", "불꽃", "#FB923C", "#FFF7ED", "#1F1408", 86, 14, false)
    ];
}

using System.Globalization;

namespace StreamingChatRanker.Core.Stats;

/// <summary>How the ranking overlay looks. The overlay page reads this and turns it into CSS.</summary>
public sealed class OverlayStyle
{
    public const int MaximumCustomCssLength = 20_000;

    /// <summary>The preset these values started from, or "custom" once something was changed by hand.</summary>
    public string Theme { get; set; } = "glass";

    /// <summary>Shown as the heading. Empty means "오늘의 채팅 랭킹" and so on, following the period.</summary>
    public string Title { get; set; } = string.Empty;

    public bool ShowHeader { get; set; } = true;
    public bool ShowTotal { get; set; } = true;
    public bool ShowRank { get; set; } = true;
    public bool ShowCount { get; set; } = true;
    public bool ShowBar { get; set; } = true;
    public bool ShowFooter { get; set; } = true;

    /// <summary>Colors as #RRGGBB.</summary>
    public string AccentColor { get; set; } = "#5EEAD4";

    public string TextColor { get; set; } = "#FFFFFF";
    public string BackgroundColor { get; set; } = "#0C0F14";

    /// <summary>0 (no background at all) to 100 (solid).</summary>
    public int BackgroundOpacity { get; set; } = 90;

    /// <summary>A font installed on this computer. Empty uses the overlay's default.</summary>
    public string FontFamily { get; set; } = string.Empty;

    /// <summary>Size of everything in percent, 50 to 200.</summary>
    public int Scale { get; set; } = 100;

    /// <summary>Widest the panel gets, in pixels before scaling.</summary>
    public int Width { get; set; } = 520;

    public int CornerRadius { get; set; } = 22;

    /// <summary>A dark outline behind the text, for overlays without a background.</summary>
    public bool TextShadow { get; set; }

    public bool Animate { get; set; } = true;

    /// <summary>Extra CSS added after everything else, for changes the options above do not cover.</summary>
    public string CustomCss { get; set; } = string.Empty;

    public OverlayStyle Clone() => (OverlayStyle)MemberwiseClone();

    public void Normalize()
    {
        Theme = string.IsNullOrWhiteSpace(Theme) ? "custom" : Theme.Trim();
        Title = Limit((Title ?? string.Empty).Trim(), 40);
        AccentColor = NormalizeColor(AccentColor, "#5EEAD4");
        TextColor = NormalizeColor(TextColor, "#FFFFFF");
        BackgroundColor = NormalizeColor(BackgroundColor, "#0C0F14");
        BackgroundOpacity = Math.Clamp(BackgroundOpacity, 0, 100);
        FontFamily = CleanFontFamily(FontFamily);
        Scale = Math.Clamp(Scale, 50, 200);
        Width = Math.Clamp(Width, 240, 1000);
        CornerRadius = Math.Clamp(CornerRadius, 0, 40);
        CustomCss = Limit(CustomCss ?? string.Empty, MaximumCustomCssLength);
    }

    /// <summary>Copies the look of a preset and keeps the title, font, size and custom CSS.</summary>
    public void ApplyPreset(OverlayPreset preset)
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

    /// <summary>Returns #RRGGBB in upper case, or the fallback when the text is not a color.</summary>
    public static string NormalizeColor(string? value, string fallback) =>
        TryParseColor(value, out var red, out var green, out var blue)
            ? $"#{red:X2}{green:X2}{blue:X2}"
            : fallback;

    /// <summary>Accepts #RGB, #RRGGBB and the same without the leading #.</summary>
    public static bool TryParseColor(string? value, out byte red, out byte green, out byte blue)
    {
        red = green = blue = 0;
        var text = (value ?? string.Empty).Trim().TrimStart('#');
        if (text.Length == 3)
        {
            text = string.Concat(text.Select(letter => new string(letter, 2)));
        }

        if (text.Length != 6 ||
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
        return Limit(cleaned, 80);
    }

    private static string Limit(string value, int length) => value.Length <= length ? value : value[..length];
}

/// <summary>A ready-made look the streamer can start from.</summary>
public sealed record OverlayPreset(
    string Id,
    string Name,
    string AccentColor,
    string TextColor,
    string BackgroundColor,
    int BackgroundOpacity,
    int CornerRadius,
    bool TextShadow)
{
    public static IReadOnlyList<OverlayPreset> All { get; } =
    [
        new("glass", "어두운 유리", "#5EEAD4", "#FFFFFF", "#0C0F14", 90, 22, false),
        new("light", "밝은 카드", "#0F9D94", "#111827", "#FFFFFF", 96, 18, false),
        new("clear", "배경 없음", "#FFE066", "#FFFFFF", "#000000", 0, 14, true),
        new("neon", "네온", "#F472B6", "#FDF4FF", "#1A0B2E", 88, 10, false),
        new("mono", "흑백", "#FFFFFF", "#F5F5F5", "#111111", 82, 4, false)
    ];
}

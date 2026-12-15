using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using ChatBossBattle.Game;

namespace ChatBossBattle;

/// <summary>The overlay page: the "꾸미기" options and the preview drawn next to them.</summary>
public partial class MainWindow
{
    /// <summary>The width suggested for the OBS browser source; the preview is drawn at this size.</summary>
    private const double PreviewWidth = 440;

    private static readonly string[] PaletteColors =
    [
        "#FFFFFF", "#E5E7EB", "#9CA3AF", "#4B5563", "#111827", "#000000",
        "#00FFA3", "#5EEAD4", "#A3E635", "#FACC15", "#FB923C", "#F87171",
        "#F472B6", "#C084FC", "#818CF8", "#60A5FA", "#38BDF8", "#FFE066",
        "#0F9D94", "#15803D", "#B45309", "#B91C1C", "#7E22CE", "#1D4ED8",
        "#0C0F14", "#1A0B2E", "#0B1B2B", "#1F1408", "#14261C", "#2A1215"
    ];

    private readonly DispatcherTimer _styleSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private BossOverlayStyle _style = new();
    private bool _loadingStyle;
    private bool _styleSavePending;
    private long _previewRevision = -1;
    private string? _colorTarget;
    private string[]? _fontNames;

    private void InitializeOverlayStyle()
    {
        _style = _host.Game.GetOverlayStyle();
        _styleSaveTimer.Tick += (_, _) => FlushStyleSave();

        PresetList.ItemsSource = BossOverlayPreset.All.Select(preset => new PresetChoice(
            preset.Id,
            preset.Name,
            new SolidColorBrush(ToColor(preset.BackgroundColor, Math.Max(preset.BackgroundOpacity, 25) / 100d)),
            new SolidColorBrush(ToColor(preset.AccentColor, 1)))).ToArray();

        foreach (var color in PaletteColors)
        {
            var swatch = new Button
            {
                Style = (Style)FindResource("Swatch"),
                Width = 32,
                Height = 32,
                Margin = new Thickness(3),
                Background = new SolidColorBrush(ToColor(color, 1)),
                Tag = color,
                ToolTip = color
            };
            swatch.Click += PaletteColor_Click;
            ColorPalette.Children.Add(swatch);
        }

        ShowStyle();
    }

    /// <summary>Puts the saved look into the controls and redraws the preview.</summary>
    private void ShowStyle()
    {
        _loadingStyle = true;
        try
        {
            AccentBox.Text = _style.AccentColor;
            TextColorBox.Text = _style.TextColor;
            BackColorBox.Text = _style.BackgroundColor;
            AccentSwatch.Background = new SolidColorBrush(ToColor(_style.AccentColor, 1));
            TextSwatch.Background = new SolidColorBrush(ToColor(_style.TextColor, 1));
            BackSwatch.Background = new SolidColorBrush(ToColor(_style.BackgroundColor, 1));
            OpacitySlider.Value = _style.BackgroundOpacity;
            ScaleSlider.Value = _style.Scale;
            RadiusSlider.Value = _style.CornerRadius;
            StyleFontBox.Text = _style.FontFamily;
            ShowBossSwitch.IsChecked = _style.ShowBoss;
            ShowNameSwitch.IsChecked = _style.ShowName;
            ShowStageSwitch.IsChecked = _style.ShowStage;
            ShowMessageSwitch.IsChecked = _style.ShowMessage;
            ShowHpLabelSwitch.IsChecked = _style.ShowHpLabel;
            ShowHpNumbersSwitch.IsChecked = _style.ShowHpNumbers;
            ShowHpBarSwitch.IsChecked = _style.ShowHpBar;
            ShadowSwitch.IsChecked = _style.TextShadow;
            HitAnimationSwitch.IsChecked = _style.HitAnimation;
            if (!CustomCssBox.IsKeyboardFocused)
            {
                CustomCssBox.Text = _style.CustomCss;
            }

            ShowSliderValues();
        }
        finally
        {
            _loadingStyle = false;
        }

        RenderPreview();
    }

    private void ShowSliderValues()
    {
        OpacityValue.Text = _style.BackgroundOpacity == 0 ? "없음" : _style.BackgroundOpacity + "%";
        ScaleValue.Text = _style.Scale + "%";
        RadiusValue.Text = _style.CornerRadius.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Applies a change made by hand. Sliders save a moment later so dragging stays smooth.</summary>
    private void ChangeStyle(Action<BossOverlayStyle> change, bool delaySave = false, bool keepTheme = false)
    {
        change(_style);
        if (!keepTheme)
        {
            _style.Theme = "custom";
        }

        _style.Normalize();
        _styleSavePending = true;
        if (delaySave)
        {
            _styleSaveTimer.Stop();
            _styleSaveTimer.Start();
            ShowSliderValues();
            RenderPreview();
        }
        else
        {
            FlushStyleSave();
            ShowStyle();
        }
    }

    private void FlushStyleSave()
    {
        _styleSaveTimer.Stop();
        if (!_styleSavePending)
        {
            return;
        }

        _styleSavePending = false;
        // Only the look is replaced, so nothing about the fight has to wait for this.
        _host.Game.SaveOverlayStyle(_style);
    }

    private void Preset_Click(object sender, RoutedEventArgs e)
    {
        var id = (string)((Button)sender).Tag;
        if (BossOverlayPreset.All.FirstOrDefault(preset => preset.Id == id) is { } chosen)
        {
            ChangeStyle(style => style.ApplyPreset(chosen), keepTheme: true);
        }
    }

    private void StyleReset_Click(object sender, RoutedEventArgs e)
    {
        var note = _style.CustomCss.Length > 0 ? "\n직접 쓴 CSS도 같이 지워져요." : string.Empty;
        var answer = MessageBox.Show(
            this,
            "오버레이 모양을 처음 상태로 되돌릴까요?" + note,
            "처음 모양으로",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        _style = new BossOverlayStyle();
        CustomCssBox.Text = string.Empty;
        CssStatus.Text = string.Empty;
        ChangeStyle(_ => { }, keepTheme: true);
    }

    private void StyleSwitch_Click(object sender, RoutedEventArgs e) => ChangeStyle(
        style =>
        {
            style.ShowBoss = ShowBossSwitch.IsChecked == true;
            style.ShowName = ShowNameSwitch.IsChecked == true;
            style.ShowStage = ShowStageSwitch.IsChecked == true;
            style.ShowMessage = ShowMessageSwitch.IsChecked == true;
            style.ShowHpLabel = ShowHpLabelSwitch.IsChecked == true;
            style.ShowHpNumbers = ShowHpNumbersSwitch.IsChecked == true;
            style.ShowHpBar = ShowHpBarSwitch.IsChecked == true;
            style.TextShadow = ShadowSwitch.IsChecked == true;
            style.HitAnimation = HitAnimationSwitch.IsChecked == true;
        },
        // What is shown is not part of a preset; only the shadow is.
        keepTheme: ShadowSwitch.IsChecked == _style.TextShadow);

    private void StyleSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loadingStyle || RadiusSlider is null || PvPanel is null)
        {
            return;
        }

        ChangeStyle(
            style =>
            {
                style.BackgroundOpacity = (int)OpacitySlider.Value;
                style.Scale = (int)ScaleSlider.Value;
                style.CornerRadius = (int)RadiusSlider.Value;
            },
            delaySave: true,
            // The size is kept when a preset is applied, so changing it does not leave the preset.
            keepTheme: (int)OpacitySlider.Value == _style.BackgroundOpacity && (int)RadiusSlider.Value == _style.CornerRadius);
    }

    private void StyleBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loadingStyle)
        {
            return;
        }

        var colorsChanged = !AccentBox.Text.Trim().Equals(_style.AccentColor, StringComparison.OrdinalIgnoreCase)
            || !TextColorBox.Text.Trim().Equals(_style.TextColor, StringComparison.OrdinalIgnoreCase)
            || !BackColorBox.Text.Trim().Equals(_style.BackgroundColor, StringComparison.OrdinalIgnoreCase);
        if (!colorsChanged && StyleFontBox.Text.Trim() == _style.FontFamily && CustomCssBox.Text == _style.CustomCss)
        {
            // Show the saved spelling again (for example after typing "fff" for "#FFFFFF" twice).
            ShowStyle();
            return;
        }

        ChangeStyle(
            style =>
            {
                // Text that is not a color keeps the color that was there.
                style.AccentColor = BossOverlayStyle.NormalizeColor(AccentBox.Text, style.AccentColor);
                style.TextColor = BossOverlayStyle.NormalizeColor(TextColorBox.Text, style.TextColor);
                style.BackgroundColor = BossOverlayStyle.NormalizeColor(BackColorBox.Text, style.BackgroundColor);
                style.FontFamily = StyleFontBox.Text;
                style.CustomCss = CustomCssBox.Text;
            },
            keepTheme: !colorsChanged);
        ShowCssStatus();
    }

    // ---------------------------------------------------------------- colors

    private void Swatch_Click(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        _colorTarget = (string)button.Tag;
        ColorPopup.PlacementTarget = button;
        ColorPopup.IsOpen = true;
    }

    private void PaletteColor_Click(object sender, RoutedEventArgs e)
    {
        var color = (string)((Button)sender).Tag;
        var target = _colorTarget;
        ColorPopup.IsOpen = false;
        ChangeStyle(style =>
        {
            switch (target)
            {
                case "accent":
                    style.AccentColor = color;
                    break;
                case "text":
                    style.TextColor = color;
                    break;
                default:
                    style.BackgroundColor = color;
                    break;
            }
        });
    }

    // ---------------------------------------------------------------- fonts

    private void FontPick_Click(object sender, RoutedEventArgs e)
    {
        _fontNames ??= LoadFontNames();
        FontSearchBox.Text = string.Empty;
        ShowFontList(string.Empty);
        FontPopup.PlacementTarget = StyleFontBox;
        FontPopup.IsOpen = true;
        FontSearchBox.Focus();
    }

    private void FontSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (FontPopup.IsOpen)
        {
            ShowFontList(FontSearchBox.Text.Trim());
        }
    }

    private void ShowFontList(string search)
    {
        FontList.Children.Clear();
        FontList.Children.Add(FontChoice("기본 글꼴", string.Empty));
        var matches = (_fontNames ?? [])
            .Where(name => search.Length == 0 || name.Contains(search, StringComparison.CurrentCultureIgnoreCase))
            .Take(60);
        foreach (var name in matches)
        {
            FontList.Children.Add(FontChoice(name, name));
        }
    }

    private Button FontChoice(string label, string fontName)
    {
        var button = new Button
        {
            Style = (Style)FindResource("Btn"),
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(10, 7, 10, 7),
            FontWeight = FontWeights.Normal,
            FontSize = 14,
            Content = new TextBlock { Text = label, HorizontalAlignment = HorizontalAlignment.Left, Width = 250 },
            Tag = fontName
        };
        if (fontName.Length > 0)
        {
            button.FontFamily = new FontFamily(fontName + ", Malgun Gothic");
        }

        button.Click += (_, _) =>
        {
            FontPopup.IsOpen = false;
            ChangeStyle(style => style.FontFamily = fontName, keepTheme: true);
        };
        return button;
    }

    /// <summary>Installed fonts by the name Windows shows for them, Korean names first.</summary>
    private static string[] LoadFontNames()
    {
        var korean = XmlLanguage.GetLanguage("ko-kr");
        var english = XmlLanguage.GetLanguage("en-us");
        return Fonts.SystemFontFamilies
            .Select(family =>
                family.FamilyNames.TryGetValue(korean, out var koreanName) ? koreanName
                : family.FamilyNames.TryGetValue(english, out var englishName) ? englishName
                : family.Source)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.CurrentCultureIgnoreCase)
            .OrderBy(name => name[0] < 0x80)   // Korean names before Latin ones
            .ThenBy(name => name, StringComparer.CurrentCulture)
            .ToArray();
    }

    // ---------------------------------------------------------------- custom CSS

    private void CssGuide_Click(object sender, RoutedEventArgs e) => OpenInBrowser(
        "https://github.com/Etienne0112/streaming-chat-ranker/blob/main/docs/overlay-customizing.md#보스-오버레이");

    private void CssApply_Click(object sender, RoutedEventArgs e)
    {
        if (CustomCssBox.Text != _style.CustomCss)
        {
            ChangeStyle(style => style.CustomCss = CustomCssBox.Text, keepTheme: true);
        }

        ShowCssStatus();
    }

    private void ShowCssStatus()
    {
        var css = _style.CustomCss;
        if (css.Length == 0)
        {
            CssStatus.Text = string.Empty;
            return;
        }

        var unbalanced = css.Count(letter => letter == '{') != css.Count(letter => letter == '}');
        CssStatus.Foreground = (Brush)FindResource(unbalanced ? "Warn" : "Muted");
        CssStatus.Text = unbalanced
            ? "중괄호 { } 짝이 안 맞아요. 저장은 했지만 일부가 적용되지 않을 수 있어요."
            : $"적용했어요 · {css.Length:N0}자";
    }

    // ---------------------------------------------------------------- preview

    private void GoOverlay_Click(object sender, RoutedEventArgs e) => NavOverlay.IsChecked = true;

    /// <summary>Keeps the preview in step with the fight while the overlay page is open.</summary>
    private void RefreshPreviewIfChanged(BossState state)
    {
        if (PageOverlay.Visibility == Visibility.Visible && state.Revision != _previewRevision)
        {
            RenderPreview(state);
        }
    }

    /// <summary>
    /// Draws the overlay the way the browser will, from the same settings and the boss being fought.
    /// Custom CSS, motion and colored emoji are only in the browser.
    /// </summary>
    private void RenderPreview(BossState? current = null)
    {
        if (PvPanel is null)
        {
            return;
        }

        var style = _style;
        var state = current ?? _host.Game.GetState();
        var boss = state.Boss;
        _previewRevision = state.Revision;

        var opacity = style.BackgroundOpacity / 100d;
        var clear = style.BackgroundOpacity == 0;
        var scale = style.Scale / 100d;
        var accent = new SolidColorBrush(ToColor(style.AccentColor, 1));
        Brush Faded(double alpha) => new SolidColorBrush(ToColor(style.TextColor, alpha));

        // Like the page: always as wide as the browser source, with everything inside it scaled.
        PvPanel.Width = PreviewWidth / scale;
        PvPanel.LayoutTransform = new ScaleTransform(scale, scale);
        PvPanel.Padding = clear ? new Thickness(0) : new Thickness(16, 14, 16, 18);
        PvPanel.BorderThickness = new Thickness(clear ? 0 : 1);
        PvPanel.CornerRadius = new CornerRadius(style.CornerRadius);
        PvPanel.Background = new SolidColorBrush(ToColor(style.BackgroundColor, opacity));
        PvPanel.BorderBrush = Faded(.1 * opacity);
        TextElement.SetForeground(PvPanel, Faded(1));
        TextElement.SetFontFamily(
            PvPanel,
            style.FontFamily.Length > 0
                ? new FontFamily(style.FontFamily + ", Pretendard, Malgun Gothic")
                : (FontFamily)FindResource("AppFont"));
        foreach (var textPart in new UIElement[] { PvHead, PvMessage, PvHpRow })
        {
            textPart.Effect = style.TextShadow
                ? new DropShadowEffect { Color = Colors.Black, BlurRadius = 8, ShadowDepth = 2, Direction = 270, Opacity = .9 }
                : null;
        }

        PvHead.Visibility = Visible(style.ShowName || style.ShowStage);
        PvStage.Visibility = Visible(style.ShowStage);
        PvStage.Text = $"STAGE {boss.StageNumber:N0}";
        PvStage.Foreground = accent;
        PvName.Visibility = Visible(style.ShowName);
        PvName.Text = boss.Name;

        PvBossStage.Visibility = Visible(style.ShowBoss);
        var imageFile = boss.IsDefeated && boss.DefeatedImageFile.Length > 0 ? boss.DefeatedImageFile : boss.IdleImageFile;
        var image = LoadImage(imageFile);
        PvImage.Source = image;
        PvImage.Visibility = Visible(image is not null);
        PvIcon.Text = boss.Icon;
        PvIcon.Visibility = Visible(image is null);
        PvBossStage.Opacity = boss.IsDefeated ? .5 : 1;

        PvMessage.Visibility = Visible(style.ShowMessage);
        if (boss.IsDefeated)
        {
            PvMessage.Text = $"{FirstNonEmpty(boss.DefeatedBy, boss.LastAttacker, "누군가")}님이 처치했습니다!";
            PvMessage.Foreground = KillBrush;
            PvMessage.FontSize = 17;
        }
        else
        {
            var attacked = boss.LastAttackerCount > 0 || boss.LastAttackerNames.Count > 0 || boss.LastAttacker.Length > 0;
            PvMessage.Text = attacked ? OverlayAttackLabel(boss) : "채팅 공격을 기다리고 있어요";
            PvMessage.Foreground = Faded(.88);
            PvMessage.FontSize = 14;
        }

        PvHpRow.Visibility = Visible(style.ShowHpLabel || style.ShowHpNumbers);
        PvHpLabel.Visibility = Visible(style.ShowHpLabel);
        PvHpLabel.Foreground = Faded(.62);
        PvHpValue.Visibility = Visible(style.ShowHpNumbers);
        PvHpValue.Text = $"{boss.CurrentHealth:N0} / {boss.MaxHealth:N0}";

        var ratio = Math.Clamp(boss.HealthRatio, 0, 1);
        var barRadius = Math.Min(style.CornerRadius, 9);
        PvTrack.Visibility = Visible(style.ShowHpBar);
        PvTrack.CornerRadius = new CornerRadius(barRadius);
        PvTrack.BorderBrush = Faded(.09);
        PvHpColumn.Width = new GridLength(ratio, GridUnitType.Star);
        PvHpRestColumn.Width = new GridLength(1 - ratio, GridUnitType.Star);
        PvFill.Visibility = Visible(ratio > 0);
        PvFill.CornerRadius = new CornerRadius(Math.Max(0, barRadius - 1));
        PvFill.Background = ratio <= .25
            ? LowHealthBrush
            : new LinearGradientBrush(Darker(ToColor(style.AccentColor, 1)), ToColor(style.AccentColor, 1), 0);

        PreviewNote.Text = !state.BossEnabled ? "보스전이 꺼져 있어 OBS에는 안 보여요"
            : style.CustomCss.Length > 0 ? "CSS는 브라우저에서만 보여요"
            : string.Empty;
    }

    /// <summary>The overlay's own wording: up to two names, then how many more.</summary>
    private static string OverlayAttackLabel(BossSnapshot boss)
    {
        var names = boss.LastAttackerNames.Where(name => !string.IsNullOrWhiteSpace(name)).Take(2).ToArray();
        var count = Math.Max(names.Length, boss.LastAttackerCount);
        if (names.Length == 0)
        {
            return $"{FirstNonEmpty(boss.LastAttacker, "누군가")}님이 공격";
        }

        return count <= names.Length
            ? $"{string.Join(", ", names)}님이 공격"
            : $"{string.Join(", ", names)} 외 {count - names.Length:N0}명이 공격";
    }

    private static readonly Brush KillBrush = Frozen("#FF8392");
    private static readonly Brush LowHealthBrush = FrozenGradient("#FF4D65", "#FF8B57");

    private static Brush FrozenGradient(string from, string to)
    {
        var brush = new LinearGradientBrush(ToColor(from, 1), ToColor(to, 1), 0);
        brush.Freeze();
        return brush;
    }

    /// <summary>The dark end of the health bar, the same way the overlay page works it out.</summary>
    private static Color Darker(Color color) => Color.FromRgb(
        (byte)Math.Round(color.R * .85),
        (byte)Math.Round(color.G * .85),
        (byte)Math.Round(color.B * .85));

    private static Color ToColor(string hex, double alpha)
    {
        BossOverlayStyle.TryParseColor(hex, out var red, out var green, out var blue);
        return Color.FromArgb((byte)Math.Round(Math.Clamp(alpha, 0, 1) * 255), red, green, blue);
    }

    private sealed record PresetChoice(string Id, string Name, Brush Back, Brush Accent);
}

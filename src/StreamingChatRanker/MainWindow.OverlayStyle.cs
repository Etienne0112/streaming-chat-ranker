using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using StreamingChatRanker.Core.Platforms;
using StreamingChatRanker.Core.Stats;
using StreamingChatRanker.Core.Update;

namespace StreamingChatRanker;

/// <summary>The "꾸미기" part of the overlay page: the options and the preview drawn next to them.</summary>
public partial class MainWindow
{
    private const string OverlayGuideUrl =
        "https://github.com/" + UpdateService.Repository + "/blob/main/docs/overlay-customizing.md";

    private static readonly string[] PaletteColors =
    [
        "#FFFFFF", "#E5E7EB", "#9CA3AF", "#4B5563", "#111827", "#000000",
        "#5EEAD4", "#34D399", "#A3E635", "#FACC15", "#FB923C", "#F87171",
        "#F472B6", "#C084FC", "#818CF8", "#60A5FA", "#38BDF8", "#FFE066",
        "#0F9D94", "#15803D", "#B45309", "#B91C1C", "#7E22CE", "#1D4ED8",
        "#0C0F14", "#1A0B2E", "#0B1B2B", "#1F1408", "#14261C", "#2A1215"
    ];

    // Shown in the preview while nobody has chatted yet, so there is something to style.
    private static readonly (string Platform, string Name, long Count)[] SampleRows =
    [
        ("chzzk", "별빛고양이", 42), ("twitch", "NightOwl_KR", 35), ("youtube", "하루한잔", 27),
        ("soop", "달려라참치", 21), ("chzzk", "민트초코단", 16)
    ];

    private readonly DispatcherTimer _styleSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private OverlayStyle _style = new();
    private bool _loadingStyle;
    private bool _styleSavePending;
    private long _previewRevision = -1;
    private string? _colorTarget;
    private string[]? _fontNames;

    private void InitializeOverlayStyle()
    {
        _style = _host.Store.GetSettings().OverlayStyle.Clone();
        _styleSaveTimer.Tick += (_, _) => FlushStyleSave();

        PresetList.ItemsSource = OverlayPreset.All.Select(preset => new PresetChoice(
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
            WidthSlider.Value = _style.Width;
            RadiusSlider.Value = _style.CornerRadius;
            StyleTitleBox.Text = _style.Title;
            StyleFontBox.Text = _style.FontFamily;
            ShowHeaderSwitch.IsChecked = _style.ShowHeader;
            ShowTotalSwitch.IsChecked = _style.ShowTotal;
            ShowRankSwitch.IsChecked = _style.ShowRank;
            ShowCountSwitch.IsChecked = _style.ShowCount;
            ShowBarSwitch.IsChecked = _style.ShowBar;
            ShowFooterSwitch.IsChecked = _style.ShowFooter;
            ShadowSwitch.IsChecked = _style.TextShadow;
            AnimateSwitch.IsChecked = _style.Animate;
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
        WidthValue.Text = _style.Width + "px";
        RadiusValue.Text = _style.CornerRadius.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Applies a change made by hand. Sliders save a moment later so dragging stays smooth.</summary>
    private void ChangeStyle(Action<OverlayStyle> change, bool delaySave = false, bool keepTheme = false)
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
        var style = _style.Clone();
        _host.Store.UpdateSettings(settings => settings.OverlayStyle = style);
    }

    private void Preset_Click(object sender, RoutedEventArgs e)
    {
        var id = (string)((Button)sender).Tag;
        if (OverlayPreset.All.FirstOrDefault(preset => preset.Id == id) is { } chosen)
        {
            ChangeStyle(style => style.ApplyPreset(chosen), keepTheme: true);
        }
    }

    private void StyleReset_Click(object sender, RoutedEventArgs e)
    {
        var note = _style.CustomCss.Length > 0 ? "\n직접 쓴 CSS도 함께 지워집니다." : string.Empty;
        var answer = MessageBox.Show(
            this,
            "오버레이 모양을 처음 상태로 되돌릴까요?" + note,
            "Streaming Chat Ranker",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.OK)
        {
            return;
        }

        _style = new OverlayStyle();
        CustomCssBox.Text = string.Empty;
        CssStatus.Text = string.Empty;
        ChangeStyle(_ => { }, keepTheme: true);
    }

    private void StyleSwitch_Click(object sender, RoutedEventArgs e) => ChangeStyle(style =>
    {
        style.ShowHeader = ShowHeaderSwitch.IsChecked == true;
        style.ShowTotal = ShowTotalSwitch.IsChecked == true;
        style.ShowRank = ShowRankSwitch.IsChecked == true;
        style.ShowCount = ShowCountSwitch.IsChecked == true;
        style.ShowBar = ShowBarSwitch.IsChecked == true;
        style.ShowFooter = ShowFooterSwitch.IsChecked == true;
        style.TextShadow = ShadowSwitch.IsChecked == true;
        style.Animate = AnimateSwitch.IsChecked == true;
    });

    private void StyleSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loadingStyle || RadiusSlider is null || PvRows is null)
        {
            return;
        }

        ChangeStyle(
            style =>
            {
                style.BackgroundOpacity = (int)OpacitySlider.Value;
                style.Scale = (int)ScaleSlider.Value;
                style.Width = (int)WidthSlider.Value;
                style.CornerRadius = (int)RadiusSlider.Value;
            },
            delaySave: true);
    }

    private void StyleBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loadingStyle)
        {
            return;
        }

        var unchanged = AccentBox.Text.Trim().Equals(_style.AccentColor, StringComparison.OrdinalIgnoreCase)
            && TextColorBox.Text.Trim().Equals(_style.TextColor, StringComparison.OrdinalIgnoreCase)
            && BackColorBox.Text.Trim().Equals(_style.BackgroundColor, StringComparison.OrdinalIgnoreCase)
            && StyleTitleBox.Text.Trim() == _style.Title
            && StyleFontBox.Text.Trim() == _style.FontFamily
            && CustomCssBox.Text == _style.CustomCss;
        if (unchanged)
        {
            // Show the saved spelling again (for example after typing "fff" for "#FFFFFF" twice).
            ShowStyle();
            return;
        }

        var lookChanged = !AccentBox.Text.Trim().Equals(_style.AccentColor, StringComparison.OrdinalIgnoreCase)
            || !TextColorBox.Text.Trim().Equals(_style.TextColor, StringComparison.OrdinalIgnoreCase)
            || !BackColorBox.Text.Trim().Equals(_style.BackgroundColor, StringComparison.OrdinalIgnoreCase);
        ChangeStyle(
            style =>
            {
                // Text that is not a color keeps the color that was there.
                style.AccentColor = OverlayStyle.NormalizeColor(AccentBox.Text, style.AccentColor);
                style.TextColor = OverlayStyle.NormalizeColor(TextColorBox.Text, style.TextColor);
                style.BackgroundColor = OverlayStyle.NormalizeColor(BackColorBox.Text, style.BackgroundColor);
                style.Title = StyleTitleBox.Text;
                style.FontFamily = StyleFontBox.Text;
                style.CustomCss = CustomCssBox.Text;
            },
            keepTheme: !lookChanged);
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

    private void CssGuide_Click(object sender, RoutedEventArgs e) => OpenInBrowser(OverlayGuideUrl);

    // ---------------------------------------------------------------- preview

    /// <summary>Draws the overlay the way the browser will, from the same settings. Custom CSS is not shown here.</summary>
    private void RenderPreview()
    {
        if (PvRows is null)
        {
            return;
        }

        var style = _style;
        var opacity = style.BackgroundOpacity / 100d;
        var radius = style.CornerRadius;
        var accent = new SolidColorBrush(ToColor(style.AccentColor, 1));
        var text = new SolidColorBrush(ToColor(style.TextColor, 1));
        Brush Faded(double alpha) => new SolidColorBrush(ToColor(style.TextColor, alpha));

        PvPanel.Width = style.Width;
        PvPanel.CornerRadius = new CornerRadius(radius);
        PvPanel.Background = new SolidColorBrush(ToColor(style.BackgroundColor, opacity));
        PvPanel.BorderBrush = Faded(.1 * opacity);
        PvPanel.LayoutTransform = new ScaleTransform(style.Scale / 100d, style.Scale / 100d);
        PvHost.MinWidth = (style.Width * style.Scale / 100d) + 44;
        TextElement.SetForeground(PvPanel, text);
        TextElement.SetFontFamily(
            PvPanel,
            style.FontFamily.Length > 0
                ? new FontFamily(style.FontFamily + ", Pretendard, Malgun Gothic")
                : (FontFamily)FindResource("AppFont"));
        PvContent.Effect = style.TextShadow
            ? new DropShadowEffect { Color = Colors.Black, BlurRadius = 5, ShadowDepth = 1, Opacity = .95 }
            : null;

        var period = OverlayPeriodChoice();
        var platform = OverlayPlatformChoice();
        var snapshot = _host.Store.GetRanking(period, OverlayTopChoice(), platform is { } only ? PlatformInfo.Id(only) : null);
        _previewRevision = snapshot.Revision;
        var rows = snapshot.Rankings.Select(row => (row.Platform, Name: row.Nickname, row.Count)).ToArray();
        var total = snapshot.TotalMessages;
        var isSample = rows.Length == 0;
        if (isSample)
        {
            rows = SampleRows.Take(OverlayTopChoice()).ToArray();
            total = rows.Sum(row => row.Count);
        }

        var (eyebrow, title) = period switch
        {
            RankingPeriod.Week => ("THIS WEEK · CHAT", "이번 주 채팅 랭킹"),
            RankingPeriod.Month => ("THIS MONTH · CHAT", "이번 달 채팅 랭킹"),
            RankingPeriod.All => ("ALL TIME · CHAT", "전체 채팅 랭킹"),
            _ => ("TODAY · CHAT", "오늘의 채팅 랭킹")
        };
        PvHead.Visibility = Visible(style.ShowHeader);
        PvEyebrow.Text = eyebrow;
        PvEyebrow.Foreground = accent;
        PvTitle.Text = style.Title.Length > 0 ? style.Title : title;
        PvTotal.Visibility = Visible(style.ShowTotal);
        PvTotal.Background = new SolidColorBrush(ToColor(style.AccentColor, .14));
        PvTotal.BorderBrush = new SolidColorBrush(ToColor(style.AccentColor, .25));
        PvTotalText.Text = total.ToString("N0", CultureInfo.CurrentCulture) + " CHAT";
        PvTotalText.Foreground = accent;

        PvFoot.Visibility = Visible(style.ShowFooter);
        PvRange.Text = snapshot.RangeStart == snapshot.DateKey
            ? snapshot.DateKey
            : $"{snapshot.RangeStart} ~ {snapshot.DateKey}";
        PvRange.Foreground = Faded(.45);
        PvLive.Foreground = Faded(.45);
        PvDot.Fill = accent;

        var showIcons = OverlayIconsSwitch.IsChecked == true;
        var max = Math.Max(1L, rows.Length > 0 ? rows.Max(row => row.Count) : 1L);
        var rowRadius = radius * .68;
        PvRows.Children.Clear();
        for (var index = 0; index < rows.Length; index++)
        {
            var (platformId, name, count) = rows[index];
            var item = new Grid { Height = 58, Margin = new Thickness(0, 0, 0, 9) };
            item.Children.Add(new Border
            {
                Background = Faded(.035),
                BorderBrush = Faded(.075),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(rowRadius)
            });

            if (style.ShowBar)
            {
                var ratio = Math.Clamp((double)count / max, .08, 1);
                var bar = new Grid();
                bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ratio, GridUnitType.Star) });
                bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - ratio, GridUnitType.Star) });
                bar.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(rowRadius, 0, 0, rowRadius),
                    Background = new LinearGradientBrush(
                        ToColor(style.AccentColor, .16),
                        ToColor(style.AccentColor, 0),
                        new Point(0, 0),
                        new Point(1, 0))
                });
                item.Children.Add(bar);
            }

            var line = new DockPanel { Margin = new Thickness(14, 0, 14, 0), LastChildFill = true };
            if (style.ShowRank)
            {
                var rank = new TextBlock
                {
                    Text = (index + 1).ToString("00", CultureInfo.InvariantCulture),
                    Width = 38,
                    FontSize = index == 0 ? 20 : 16,
                    FontWeight = FontWeights.Black,
                    Foreground = index == 0 ? accent : Faded(.45),
                    VerticalAlignment = VerticalAlignment.Center
                };
                DockPanel.SetDock(rank, Dock.Left);
                line.Children.Add(rank);
            }

            if (style.ShowCount)
            {
                var amount = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
                amount.Inlines.Add(new Run(count.ToString("N0", CultureInfo.CurrentCulture))
                {
                    FontSize = 15,
                    FontWeight = FontWeights.ExtraBold,
                    Foreground = Faded(.88)
                });
                amount.Inlines.Add(new Run(" 회") { FontSize = 11, Foreground = Faded(.55) });
                DockPanel.SetDock(amount, Dock.Right);
                line.Children.Add(amount);
            }

            if (showIcons && PlatformVisuals.Outline(platformId) is { } shape)
            {
                var badge = new Border
                {
                    Width = 18,
                    Height = 18,
                    CornerRadius = new CornerRadius(5),
                    Background = PlatformVisuals.Back(platformId),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 0),
                    Child = new System.Windows.Shapes.Path
                    {
                        Data = shape,
                        Fill = PlatformVisuals.Fill(platformId),
                        Stroke = PlatformVisuals.Stroke(platformId),
                        StrokeThickness = 1.6,
                        StrokeLineJoin = PenLineJoin.Round
                    }
                };
                DockPanel.SetDock(badge, Dock.Left);
                line.Children.Add(badge);
            }

            line.Children.Add(new TextBlock
            {
                Text = name,
                FontSize = 17,
                FontWeight = FontWeights.Bold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            });
            item.Children.Add(line);
            PvRows.Children.Add(item);
        }

        PreviewSize.Text = isSample ? "예시 닉네임" : string.Empty;
    }

    /// <summary>Keeps the preview in step with the chat while the overlay page is open.</summary>
    private void RefreshPreviewIfChanged()
    {
        if (PageOverlay.Visibility == Visibility.Visible && _host.Store.Revision != _previewRevision)
        {
            RenderPreview();
        }
    }

    private static Color ToColor(string hex, double alpha)
    {
        OverlayStyle.TryParseColor(hex, out var red, out var green, out var blue);
        return Color.FromArgb((byte)Math.Round(Math.Clamp(alpha, 0, 1) * 255), red, green, blue);
    }

    private sealed record PresetChoice(string Id, string Name, Brush Back, Brush Accent);
}

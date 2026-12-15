using System.IO;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using StreamingChatRanker.Core;
using StreamingChatRanker.Core.Hub;
using StreamingChatRanker.Core.Platforms;
using StreamingChatRanker.Core.Platforms.Chzzk;
using StreamingChatRanker.Core.Stats;
using StreamingChatRanker.Core.Update;

namespace StreamingChatRanker;

public partial class MainWindow : Window
{
    private const string GuideUrl =
        "https://github.com/" + UpdateService.Repository + "/blob/main/docs/integration-guide.md";

    private static readonly Brush GoodBrush = PlatformVisuals.Frozen("#5EEAD4");
    private static readonly Brush BusyBrush = PlatformVisuals.Frozen("#F5B94A");
    private static readonly Brush BadBrush = PlatformVisuals.Frozen("#F2777A");
    private static readonly Brush IdleBrush = PlatformVisuals.Frozen("#8A96A3");
    private static readonly Brush MedalTextBrush = PlatformVisuals.Frozen("#1B1407");
    private static readonly Brush[] MedalBrushes =
    [
        PlatformVisuals.Frozen("#F5C451"), PlatformVisuals.Frozen("#C5CED8"), PlatformVisuals.Frozen("#D9955B")
    ];

    private readonly AppHost _host;
    private readonly StartOptions _options;
    private readonly UpdateService _updates;
    private readonly ObservableCollection<ChatRow> _chatRows = [];
    private readonly ConcurrentQueue<ProcessedChat> _chatQueue = new();
    private readonly Dictionary<StreamPlatform, PlatformCard> _cards = [];
    private readonly DispatcherTimer _refreshTimer;
    private readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromSeconds(20) };
    private RankingPeriod _period = RankingPeriod.Today;
    private UpdateInfo? _pendingUpdate;
    private long _shownRevision = -1;
    private RankingPeriod _shownPeriod = RankingPeriod.Today;
    private string _shownDateKey = string.Empty;
    private bool _statusDirty = true;
    private bool _appsDirty = true;
    private bool _approvalOpen;
    private bool _closing;
    private bool _installing;

    public MainWindow(AppHost host, StartOptions options)
    {
        _host = host;
        _options = options;
        _updates = new UpdateService(App.CurrentVersion, "StreamingChatRanker-");
        InitializeComponent();

        VersionText.Text = "버전 " + App.CurrentVersion.ToString(3);
        ChatList.ItemsSource = _chatRows;
        HubUrlBox.Text = _host.HubUrl;

        foreach (var platform in PlatformInfo.All)
        {
            _cards[platform] = new PlatformCard(platform);
        }

        PlatformCards.ItemsSource = PlatformInfo.All.Select(platform => _cards[platform]).ToArray();
        LoadSettingsIntoControls();
        InitializeOverlayStyle();
        RefreshCards();

        _host.Pipeline.ChatProcessed += (_, chat) =>
        {
            _chatQueue.Enqueue(chat);
            while (_chatQueue.Count > 200 && _chatQueue.TryDequeue(out var dropped))
            {
                // Keep only what the screen can show when chat is very fast.
            }
        };
        _host.Platforms.StatusChanged += (_, _) => _statusDirty = true;
        _host.Tokens.Changed += (_, _) => _statusDirty = true;
        _host.Hub.AppsChanged += (_, _) => _appsDirty = true;
        _host.Hub.ApprovalRequested += OnApprovalRequested;
        _host.ChzzkLoginCompleted += OnChzzkLoginCompleted;

        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(300)
        };
        _refreshTimer.Tick += (_, _) => RefreshScreen();
        _refreshTimer.Start();

        SourceInitialized += (_, _) => UseDarkTitleBar();
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        RefreshScreen();
        if (_options.ScreenshotDirectory is not null)
        {
            return;
        }

        if (_host.LegacyImportResult is { } imported)
        {
            MessageBox.Show(
                this,
                $"예전 버전(CHZZK Chat Ranker) 기록을 가져왔어요.\n\n" +
                $"· {imported.Days:N0}일치 랭킹, 시청자 {imported.Users:N0}명, 채팅 {imported.Messages:N0}개\n" +
                "· 예전 기록 폴더는 손대지 않고 그대로 뒀어요.\n\n" +
                "보스전은 따로 받는 앱(Chat Boss Battle)이 됐어요. '연동 앱' 화면에 안내가 있어요.",
                "Streaming Chat Ranker",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }

        var settings = _host.Store.GetSettings();
        if (settings.AutoConnect)
        {
            await _host.Platforms.ConnectEnabledAsync();
        }

        if (settings.CheckUpdatesOnStart)
        {
            await CheckForUpdateAsync(quiet: true);
        }
    }

    // ---------------------------------------------------------------- navigation

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (PageSettings is null)
        {
            return;
        }

        PageDashboard.Visibility = Visible(NavDashboard.IsChecked == true);
        PagePlatforms.Visibility = Visible(NavPlatforms.IsChecked == true);
        PageOverlay.Visibility = Visible(NavOverlay.IsChecked == true);
        PageApps.Visibility = Visible(NavApps.IsChecked == true);
        PageSettings.Visibility = Visible(NavSettings.IsChecked == true);
        if (NavSettings.IsChecked == true)
        {
            RefreshDataSummary();
        }

        if (NavOverlay.IsChecked == true)
        {
            RenderPreview();
        }
    }

    private static Visibility Visible(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    // ---------------------------------------------------------------- periodic refresh

    private void RefreshScreen()
    {
        if (_closing)
        {
            return;
        }

        DrainChat();

        var snapshot = _host.Store.GetRanking(_period, 50);
        if (snapshot.Revision != _shownRevision || _period != _shownPeriod || snapshot.DateKey != _shownDateKey)
        {
            _shownRevision = snapshot.Revision;
            _shownPeriod = _period;
            _shownDateKey = snapshot.DateKey;
            ShowRanking(snapshot);
        }

        RefreshPreviewIfChanged();

        if (_statusDirty)
        {
            _statusDirty = false;
            RefreshCards();
        }

        if (_appsDirty)
        {
            _appsDirty = false;
            RefreshApps();
        }
    }

    private void DrainChat()
    {
        var added = 0;
        while (added < 40 && _chatQueue.TryDequeue(out var processed))
        {
            var chat = processed.Chat;
            _chatRows.Insert(0, new ChatRow(PlatformInfo.Id(chat.Platform))
            {
                Nickname = chat.Nickname,
                Text = chat.IsHidden ? "(블라인드된 채팅)" : chat.Text,
                Note = processed.Verdict switch
                {
                    ChatVerdict.Counted => string.Empty,
                    ChatVerdict.CountingPaused => "집계 정지",
                    ChatVerdict.Streamer => "스트리머",
                    ChatVerdict.Hidden => "블라인드",
                    ChatVerdict.ExcludedName => "제외",
                    _ => "도배 방지"
                },
                RowOpacity = processed.Counted ? 1 : .5
            });
            added++;
        }

        while (_chatRows.Count > 80)
        {
            _chatRows.RemoveAt(_chatRows.Count - 1);
        }

        if (added > 0)
        {
            ChatEmpty.Visibility = Visibility.Collapsed;
        }
    }

    private void ShowRanking(RankingSnapshot snapshot)
    {
        var settings = _host.Store.GetSettings();
        var dayStart = settings.DayStartHour == 0 ? string.Empty : $" · 하루 시작 {settings.DayStartHour}시";
        DashboardSubtitle.Text = snapshot.RangeStart == snapshot.DateKey
            ? snapshot.DateKey + dayStart
            : $"{snapshot.RangeStart} ~ {snapshot.DateKey}{dayStart}";

        StatTotalLabel.Text = RankingPeriods.Title(_period) + " 채팅";
        StatTotal.Text = snapshot.TotalMessages.ToString("N0", CultureInfo.CurrentCulture);
        StatParticipants.Text = snapshot.ParticipantCount.ToString("N0", CultureInfo.CurrentCulture);
        StatLeader.Text = snapshot.Rankings.Count > 0 ? snapshot.Rankings[0].Nickname : "-";

        var max = snapshot.Rankings.Count > 0 ? Math.Max(1, snapshot.Rankings[0].Count) : 1;
        RankingList.ItemsSource = snapshot.Rankings.Select(row =>
        {
            var ratio = Math.Clamp((double)row.Count / max, .04, 1);
            return new RankRow(row.Platform)
            {
                RankText = row.Rank.ToString(CultureInfo.InvariantCulture),
                Nickname = row.Nickname,
                CountText = row.Count.ToString("N0", CultureInfo.CurrentCulture) + "회",
                MedalBrush = row.Rank <= 3 ? MedalBrushes[row.Rank - 1] : Brushes.Transparent,
                RankBrush = row.Rank <= 3 ? MedalTextBrush : IdleBrush,
                BarWidth = new GridLength(ratio, GridUnitType.Star),
                RestWidth = new GridLength(1 - ratio, GridUnitType.Star)
            };
        }).ToArray();
        RankingEmpty.Visibility = Visible(snapshot.Rankings.Count == 0);
    }

    private void Period_Click(object sender, RoutedEventArgs e)
    {
        _period = PeriodWeek.IsChecked == true ? RankingPeriod.Week
            : PeriodMonth.IsChecked == true ? RankingPeriod.Month
            : PeriodAll.IsChecked == true ? RankingPeriod.All
            : RankingPeriod.Today;
        RefreshScreen();
    }

    private void CountingButton_Click(object sender, RoutedEventArgs e)
    {
        _host.Store.UpdateSettings(settings => settings.CountingEnabled = !settings.CountingEnabled);
        ShowCountingState();
    }

    private void ShowCountingState()
    {
        var counting = _host.Store.GetSettings().CountingEnabled;
        CountingButton.Content = counting ? "집계 일시정지" : "집계 다시 시작";
        CountingButton.Style = (Style)FindResource(counting ? "Btn" : "BtnPrimary");
    }

    // ---------------------------------------------------------------- platforms

    private void RefreshCards()
    {
        var settings = _host.Store.GetSettings();
        var statuses = _host.Platforms.GetStatuses().ToDictionary(status => status.Platform);
        var chips = new List<StatusChip>();

        foreach (var platform in PlatformInfo.All)
        {
            var card = _cards[platform];
            var platformSettings = settings.Platform(platform);
            var status = statuses[platform];
            var notReady = _host.Api.NotReadyReason(platform);

            card.Enabled = platformSettings.Enabled;
            card.IsOfficial = platformSettings.Mode == ConnectionMode.Official;
            if (!PlatformTargetHasFocus(card))
            {
                card.Target = platformSettings.Target;
            }

            card.OfficialAvailable = notReady is null;
            var token = _host.Tokens.Get(platform);
            card.AccountText = token is null
                ? "로그인하면 내 방송 채팅을 공식 방식으로 받아와요."
                : "로그인됨: " + (token.UserName.Length > 0 ? token.UserName : "내 계정");
            card.LoginButtonText = token is null ? "로그인" : "로그아웃";
            card.OfficialNote = card.IsOfficial
                ? "공식 연결은 플랫폼이 열어 둔 방식이라 잘 안 끊겨요."
                : notReady ?? "공식 연결로 바꾸면 로그인 한 번으로 더 안정적으로 붙어요.";

            var brush = StateBrush(status.State);
            card.StatusBrush = brush;
            card.StatusSummary = platformSettings.Enabled || status.State != ConnectionState.Stopped
                ? status.Summary
                : "꺼짐";
            card.StatusDetail = status.State == ConnectionState.Stopped
                ? string.Empty
                : string.IsNullOrEmpty(status.ChannelName) ? status.Detail : $"{status.ChannelName} · {status.Detail}";

            chips.Add(new StatusChip(PlatformInfo.Id(platform))
            {
                StateText = card.StatusSummary,
                StateBrush = brush
            });
        }

        StatusChips.ItemsSource = chips;
        ShowCountingState();
    }

    private static Brush StateBrush(ConnectionState state) => state switch
    {
        ConnectionState.Connected => GoodBrush,
        ConnectionState.Connecting or ConnectionState.Reconnecting or ConnectionState.WaitingForLive => BusyBrush,
        ConnectionState.Error or ConnectionState.NeedsLogin => BadBrush,
        _ => IdleBrush
    };

    private static bool PlatformTargetHasFocus(PlatformCard card) =>
        Keyboard.FocusedElement is TextBox { DataContext: PlatformCard focused } && ReferenceEquals(focused, card);

    private static PlatformCard? CardOf(object sender) => (sender as FrameworkElement)?.DataContext as PlatformCard;

    private async Task ApplyCardAsync(PlatformCard card)
    {
        var target = card.Target.Trim();
        var mode = card.IsOfficial ? ConnectionMode.Official : ConnectionMode.Unofficial;
        var enabled = card.Enabled;
        var before = _host.Store.GetSettings().Platform(card.Platform);
        var changed = before.Enabled != enabled || before.Mode != mode || before.Target != target;
        if (changed)
        {
            _host.Store.UpdateSettings(settings =>
            {
                var platform = settings.Platform(card.Platform);
                platform.Enabled = enabled;
                platform.Mode = mode;
                platform.Target = target;
            });
        }

        if (enabled)
        {
            if (changed || !_host.Platforms.IsRunning(card.Platform))
            {
                await _host.Platforms.ConnectAsync(card.Platform);
            }
        }
        else
        {
            await _host.Platforms.DisconnectAsync(card.Platform);
        }

        _statusDirty = true;
    }

    private async void PlatformEnabled_Click(object sender, RoutedEventArgs e)
    {
        if (CardOf(sender) is { } card)
        {
            await ApplyCardAsync(card);
        }
    }

    private async void PlatformMode_Click(object sender, RoutedEventArgs e)
    {
        if (CardOf(sender) is { } card)
        {
            await ApplyCardAsync(card);
        }
    }

    private async void PlatformTarget_LostFocus(object sender, RoutedEventArgs e)
    {
        if (CardOf(sender) is { } card)
        {
            await ApplyCardAsync(card);
        }
    }

    private async void PlatformTarget_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && CardOf(sender) is { } card)
        {
            e.Handled = true;
            if (!card.Enabled && card.Target.Trim().Length > 0)
            {
                card.Enabled = true;
            }

            await ApplyCardAsync(card);
        }
    }

    private async void PlatformLogin_Click(object sender, RoutedEventArgs e)
    {
        if (CardOf(sender) is not { } card)
        {
            return;
        }

        if (_host.Tokens.Get(card.Platform) is { } existing)
        {
            if (card.Platform == StreamPlatform.Chzzk)
            {
                try
                {
                    await new ChzzkOfficialAuth(_host.Api, _httpClient).RevokeAsync(existing.AccessToken, CancellationToken.None);
                }
                catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
                {
                    // The saved login is removed from this computer either way.
                }
            }

            _host.Tokens.Remove(card.Platform);
            await _host.Platforms.DisconnectAsync(card.Platform);
            if (card.Enabled)
            {
                await _host.Platforms.ConnectAsync(card.Platform);
            }

            return;
        }

        if (_host.Api.NotReadyReason(card.Platform) is { } reason)
        {
            MessageBox.Show(this, reason, "Streaming Chat Ranker", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (card.Platform == StreamPlatform.Chzzk)
        {
            // The browser comes back to this app when the login is done.
            OpenInBrowser(_host.BeginChzzkLogin());
        }
        else if (card.Platform == StreamPlatform.Twitch)
        {
            var dialog = new TwitchLoginWindow(_host) { Owner = this };
            if (dialog.ShowDialog() == true && card.Enabled)
            {
                await _host.Platforms.ConnectAsync(card.Platform);
            }
        }
    }

    private void OnChzzkLoginCompleted(object? sender, string? error)
    {
        Dispatcher.BeginInvoke(async () =>
        {
            Activate();
            if (error is not null)
            {
                MessageBox.Show(this, error, "Streaming Chat Ranker", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _statusDirty = true;
            if (_cards[StreamPlatform.Chzzk].Enabled)
            {
                await _host.Platforms.ConnectAsync(StreamPlatform.Chzzk);
            }
        });
    }

    // ---------------------------------------------------------------- overlay

    private void LoadSettingsIntoControls()
    {
        var settings = _host.Store.GetSettings();
        RankingPeriods.TryParse(settings.OverlayPeriod, out var overlayPeriod);
        OverlayToday.IsChecked = overlayPeriod == RankingPeriod.Today;
        OverlayWeek.IsChecked = overlayPeriod == RankingPeriod.Week;
        OverlayMonth.IsChecked = overlayPeriod == RankingPeriod.Month;
        OverlayAll.IsChecked = overlayPeriod == RankingPeriod.All;
        OverlayTopBox.Text = settings.OverlayTop.ToString(CultureInfo.InvariantCulture);
        OverlayIconsSwitch.IsChecked = settings.OverlayShowPlatformIcons;

        SpamSwitch.IsChecked = settings.SpamProtectionEnabled;
        ExcludeStreamerSwitch.IsChecked = settings.ExcludeStreamer;
        ExcludeHiddenSwitch.IsChecked = settings.ExcludeHiddenChats;
        AutoConnectSwitch.IsChecked = settings.AutoConnect;
        AutoUpdateCheckSwitch.IsChecked = settings.CheckUpdatesOnStart;
        CooldownBox.Text = settings.SpamCooldownSeconds.ToString("0.##", CultureInfo.InvariantCulture);
        BatchBox.Text = settings.BatchUpdateSeconds.ToString("0.##", CultureInfo.InvariantCulture);
        DayStartBox.Text = settings.DayStartHour.ToString(CultureInfo.InvariantCulture);
        ExcludedNamesBox.Text = string.Join(Environment.NewLine, settings.ExcludedNames);
        UpdateStatus.Text = $"지금 버전은 {App.CurrentVersion.ToString(3)}이에요.";

        if (_host.Server.Port != AppHost.DefaultPort)
        {
            OverlayPortNote.Text =
                $"기본 주소({AppHost.DefaultPort})를 다른 프로그램이 쓰고 있어서 이번에는 {_host.Server.Port}번을 써요. " +
                "OBS에 넣어 둔 주소와 다르면 위 주소로 바꿔 주세요.";
            OverlayPortNote.Visibility = Visibility.Visible;
        }

        ShowOverlayUrl();
    }

    private RankingPeriod OverlayPeriodChoice() =>
        OverlayWeek.IsChecked == true ? RankingPeriod.Week
        : OverlayMonth.IsChecked == true ? RankingPeriod.Month
        : OverlayAll.IsChecked == true ? RankingPeriod.All
        : RankingPeriod.Today;

    private StreamPlatform? OverlayPlatformChoice() =>
        OverlayPlatformChzzk.IsChecked == true ? StreamPlatform.Chzzk
        : OverlayPlatformSoop.IsChecked == true ? StreamPlatform.Soop
        : OverlayPlatformTwitch.IsChecked == true ? StreamPlatform.Twitch
        : OverlayPlatformYouTube.IsChecked == true ? StreamPlatform.YouTube
        : null;

    private int OverlayTopChoice() =>
        int.TryParse(OverlayTopBox.Text.Trim(), out var top) ? Math.Clamp(top, 1, 20) : 5;

    private void ShowOverlayUrl()
    {
        if (OverlayUrlBox is null)
        {
            return;
        }

        OverlayUrlBox.Text = _host.BuildOverlayUrl(
            OverlayPeriodChoice(),
            OverlayTopChoice(),
            OverlayPlatformChoice(),
            OverlayIconsSwitch.IsChecked == true);
    }

    private void SaveOverlayOptions()
    {
        var top = OverlayTopChoice();
        OverlayTopBox.Text = top.ToString(CultureInfo.InvariantCulture);
        var period = RankingPeriods.Id(OverlayPeriodChoice());
        var icons = OverlayIconsSwitch.IsChecked == true;
        _host.Store.UpdateSettings(settings =>
        {
            settings.OverlayPeriod = period;
            settings.OverlayTop = top;
            settings.OverlayShowPlatformIcons = icons;
        });
        ShowOverlayUrl();
        RenderPreview();
    }

    private void OverlayOption_Click(object sender, RoutedEventArgs e) => SaveOverlayOptions();

    private void OverlayTop_LostFocus(object sender, RoutedEventArgs e) => SaveOverlayOptions();

    private void OverlayCopy_Click(object sender, RoutedEventArgs e) =>
        CopyWithFeedback(OverlayUrlBox.Text, OverlayCopyButton, "주소 복사");

    private void OverlayPreview_Click(object sender, RoutedEventArgs e) => OpenInBrowser(OverlayUrlBox.Text);

    private void HubCopy_Click(object sender, RoutedEventArgs e) =>
        CopyWithFeedback(HubUrlBox.Text, HubCopyButton, "주소 복사");

    private async void CopyWithFeedback(string text, Button button, string label)
    {
        try
        {
            Clipboard.SetText(text);
            button.Content = "복사했어요";
        }
        catch (COMException)
        {
            // Another program is holding the clipboard.
            button.Content = "다시 눌러 주세요";
        }

        await Task.Delay(1500);
        button.Content = label;
    }

    // ---------------------------------------------------------------- connected apps

    private void RefreshApps()
    {
        var names = new Dictionary<string, string> { ["chat"] = "채팅", ["ranking"] = "랭킹", ["status"] = "연결 상태" };
        var rows = _host.Hub.GetApps().Select(app => new AppRow
        {
            Id = app.Id,
            Name = app.Name,
            Developer = "만든 곳: " + app.Developer,
            Description = app.Description,
            StateText = app.Connections > 0
                ? "연결됨"
                : app.LastConnectedAt is { } last
                    ? "마지막 연결 " + last.ToLocalTime().ToString("M월 d일 HH:mm", CultureInfo.CurrentCulture)
                    : "연결 안 됨",
            StateBrush = app.Connections > 0 ? GoodBrush : IdleBrush,
            Receives = app.Subscriptions.Count > 0
                ? "받는 정보: " + string.Join(", ", app.Subscriptions.Select(name => names.GetValueOrDefault(name, name)))
                : "받는 정보: 연결되면 나와요"
        }).ToArray();
        AppList.ItemsSource = rows;
        AppsEmpty.Visibility = Visible(rows.Length == 0);
    }

    private void RevokeApp_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AppRow row)
        {
            return;
        }

        var answer = MessageBox.Show(
            this,
            $"'{row.Name}' 연동을 끊을까요?\n이 앱은 채팅과 랭킹을 더 받지 못해요. 다시 쓰려면 새로 허용해야 합니다.",
            "연동 해제",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.No);
        if (answer == MessageBoxResult.Yes)
        {
            _host.Hub.Revoke(row.Id);
            RefreshApps();
        }
    }

    private void OnApprovalRequested(object? sender, ApprovalRequest request)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_closing || _approvalOpen || _options.ScreenshotDirectory is not null)
            {
                request.Deny();
                return;
            }

            _approvalOpen = true;
            try
            {
                if (WindowState == WindowState.Minimized)
                {
                    WindowState = WindowState.Normal;
                }

                Activate();
                var dialog = new ApprovalWindow(request) { Owner = this };
                if (dialog.ShowDialog() == true)
                {
                    request.Approve();
                    NavApps.IsChecked = true;
                }
                else
                {
                    request.Deny();
                }
            }
            finally
            {
                _approvalOpen = false;
            }
        });
    }

    private void OpenGuide_Click(object sender, RoutedEventArgs e) => OpenInBrowser(GuideUrl);

    private void OpenReleases_Click(object sender, RoutedEventArgs e) => OpenInBrowser(UpdateService.ReleasesPage);

    // ---------------------------------------------------------------- settings

    private void Setting_Click(object sender, RoutedEventArgs e) => SaveSettingsFromControls();

    private void SettingBox_LostFocus(object sender, RoutedEventArgs e) => SaveSettingsFromControls();

    private void Field_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            // Enter confirms the value the same way leaving the box does.
            e.Handled = true;
            Keyboard.ClearFocus();
            FocusManager.SetFocusedElement(this, null);
        }
    }

    private void SaveSettingsFromControls()
    {
        static double ParseNumber(string text, double fallback) =>
            double.TryParse(text.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                ? value
                : fallback;

        var current = _host.Store.GetSettings();
        var cooldown = ParseNumber(CooldownBox.Text, current.SpamCooldownSeconds);
        var batch = ParseNumber(BatchBox.Text, current.BatchUpdateSeconds);
        var dayStart = int.TryParse(DayStartBox.Text.Trim(), out var hour) ? hour : current.DayStartHour;
        var names = ExcludedNamesBox.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

        _host.Store.UpdateSettings(settings =>
        {
            settings.SpamProtectionEnabled = SpamSwitch.IsChecked == true;
            settings.ExcludeStreamer = ExcludeStreamerSwitch.IsChecked == true;
            settings.ExcludeHiddenChats = ExcludeHiddenSwitch.IsChecked == true;
            settings.AutoConnect = AutoConnectSwitch.IsChecked == true;
            settings.CheckUpdatesOnStart = AutoUpdateCheckSwitch.IsChecked == true;
            settings.SpamCooldownSeconds = cooldown;
            settings.BatchUpdateSeconds = batch;
            settings.DayStartHour = dayStart;
            settings.ExcludedNames = [.. names];
        });

        // Show the values as they were actually saved (out-of-range input is corrected).
        var saved = _host.Store.GetSettings();
        CooldownBox.Text = saved.SpamCooldownSeconds.ToString("0.##", CultureInfo.InvariantCulture);
        BatchBox.Text = saved.BatchUpdateSeconds.ToString("0.##", CultureInfo.InvariantCulture);
        DayStartBox.Text = saved.DayStartHour.ToString(CultureInfo.InvariantCulture);
        if (!ExcludedNamesBox.IsKeyboardFocused)
        {
            ExcludedNamesBox.Text = string.Join(Environment.NewLine, saved.ExcludedNames);
        }

        _shownRevision = -1;
    }

    private void RefreshDataSummary()
    {
        var all = _host.Store.GetRanking(RankingPeriod.All, 1);
        DataSummary.Text = all.TotalMessages == 0
            ? "아직 쌓인 기록이 없어요."
            : $"{all.RangeStart}부터 채팅 {all.TotalMessages:N0}개, 시청자 {all.ParticipantCount:N0}명의 기록이 있어요.";
    }

    private void ExportCsv_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = $"{RankingPeriods.Title(_period)} 랭킹 저장",
            Filter = "CSV 파일 (*.csv)|*.csv",
            FileName = $"chat-ranking-{RankingPeriods.Id(_period)}-{DateTime.Now:yyyyMMdd}.csv"
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            // The byte order mark lets Excel read Korean nicknames correctly.
            File.WriteAllText(dialog.FileName, _host.Store.ExportCsv(_period), new UTF8Encoding(true));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, "파일을 저장하지 못했어요.\n\n" + exception.Message, "Streaming Chat Ranker",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OpenDataFolder_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_host.DataDirectory}\"") { UseShellExecute = true });

    private void ResetToday_Click(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(
            this,
            "오늘 랭킹을 0으로 돌릴까요?\n주간·월간·전체 랭킹에서도 오늘 채팅만큼 빠져요. 한번 지우면 되살릴 수 없습니다.",
            "오늘 랭킹 초기화",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (answer == MessageBoxResult.Yes)
        {
            _host.Store.ResetToday();
            RefreshDataSummary();
        }
    }

    private void ResetAll_Click(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(
            this,
            "랭킹 기록을 전부 지울까요?\n오늘·주간·월간·전체 랭킹이 다 사라지고 되살릴 수 없습니다.\n설정과 연동 앱은 그대로 남아요.",
            "전체 기록 삭제",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (answer == MessageBoxResult.Yes)
        {
            _host.Store.ResetAll();
            RefreshDataSummary();
        }
    }

    // ---------------------------------------------------------------- update

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e) => await CheckForUpdateAsync(quiet: false);

    private async Task CheckForUpdateAsync(bool quiet)
    {
        CheckUpdateButton.IsEnabled = false;
        if (!quiet)
        {
            UpdateStatus.Text = "새 버전이 있는지 보는 중이에요…";
        }

        try
        {
            _pendingUpdate = await _updates.CheckAsync();
            if (_pendingUpdate is { } update)
            {
                var text = $"새 버전 {update.Version.ToString(3)}이 나왔어요. (지금 버전 {App.CurrentVersion.ToString(3)})";
                UpdateStatus.Text = text;
                UpdateBannerText.Text = $"새 버전 {update.Version.ToString(3)}";
                UpdateBanner.Visibility = Visibility.Visible;
                InstallUpdateButton.Visibility = Visibility.Visible;
            }
            else if (!quiet)
            {
                UpdateStatus.Text = $"최신 버전이에요. (버전 {App.CurrentVersion.ToString(3)})";
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or
                                              System.Text.Json.JsonException)
        {
            if (!quiet)
            {
                UpdateStatus.Text = "새 버전을 확인하지 못했어요. 인터넷이 되는지 보고 다시 눌러 주세요.";
            }
        }
        finally
        {
            CheckUpdateButton.IsEnabled = true;
        }
    }

    private async void InstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdate is not { } update || _installing)
        {
            return;
        }

        var answer = MessageBox.Show(
            this,
            $"버전 {update.Version.ToString(3)}을 받아서 설치할까요?\n앱이 잠깐 꺼졌다가 다시 켜져요. 랭킹 기록은 그대로 남습니다.",
            "업데이트",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        _installing = true;
        UpdateBannerButton.IsEnabled = false;
        InstallUpdateButton.IsEnabled = false;
        try
        {
            var progress = new Progress<double>(value =>
            {
                var text = $"내려받는 중… {value:P0}";
                UpdateStatus.Text = text;
                UpdateBannerText.Text = text;
            });
            var downloaded = await _updates.DownloadAsync(update, Path.Combine(_host.DataDirectory, "update"), progress);
            var current = Environment.ProcessPath;
            if (current is not null && UpdateService.StartSwap(downloaded, current, Environment.ProcessId))
            {
                await CloseHostAndExitAsync();
                return;
            }

            UpdateStatus.Text = "이 폴더에서는 알아서 바꿔 끼울 수 없어서 내려받기 페이지를 열었어요.";
            OpenInBrowser(update.PageUrl.Length > 0 ? update.PageUrl : UpdateService.ReleasesPage);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or TaskCanceledException or
                                              InvalidOperationException or UnauthorizedAccessException)
        {
            UpdateStatus.Text = "업데이트를 받지 못했어요. " + exception.Message;
            UpdateBannerText.Text = $"새 버전 {update.Version.ToString(3)}";
        }
        finally
        {
            _installing = false;
            UpdateBannerButton.IsEnabled = true;
            InstallUpdateButton.IsEnabled = true;
        }
    }

    // ---------------------------------------------------------------- window

    private static void OpenInBrowser(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            // No default browser; nothing else to do.
        }
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        if (!_closing)
        {
            e.Cancel = true;
            await CloseHostAndExitAsync();
        }

        base.OnClosing(e);
    }

    /// <summary>Saves everything, stops the connections and ends the app.</summary>
    public async Task CloseHostAndExitAsync()
    {
        if (_closing)
        {
            return;
        }

        _closing = true;
        _refreshTimer.Stop();
        FlushStyleSave();
        Hide();
        try
        {
            await _host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(8));
        }
        catch (Exception exception) when (exception is TimeoutException or IOException or ObjectDisposedException)
        {
            // Closing must not hang; counted chats are saved within a second of arriving anyway.
        }

        _httpClient.Dispose();
        Application.Current.Shutdown();
    }

    private void UseDarkTitleBar()
    {
        var handle = new WindowInteropHelper(this).Handle;
        var enabled = 1;
        _ = DwmSetWindowAttribute(handle, 20, ref enabled, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    // ---------------------------------------------------------------- development check

    /// <summary>Fills the screens with sample data and saves each page as a PNG.</summary>
    public async Task RunScreenshotModeAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        var now = DateTimeOffset.Now;
        (StreamPlatform Platform, string Id, string Name, int Count)[] people =
        [
            (StreamPlatform.Chzzk, "c1", "별빛고양이", 42), (StreamPlatform.Twitch, "t1", "NightOwl_KR", 35),
            (StreamPlatform.YouTube, "y1", "하루한잔", 27), (StreamPlatform.Soop, "s1", "달려라참치", 21),
            (StreamPlatform.Chzzk, "c2", "민트초코단", 16), (StreamPlatform.Twitch, "t2", "pixel_mage", 11),
            (StreamPlatform.YouTube, "y2", "새벽감성", 8), (StreamPlatform.Chzzk, "c3", "오늘도출석", 5)
        ];
        _host.Store.UpdateSettings(settings => settings.SpamProtectionEnabled = false);
        var texts = new[] { "안녕하세요!", "ㅋㅋㅋㅋㅋ", "오늘 방송 재밌다", "gg", "와 이걸 깨네", "다음 판 가자" };
        var index = 0;
        var remaining = people.Select(person => person.Count).ToArray();
        while (remaining.Any(count => count > 0))
        {
            for (var person = 0; person < people.Length; person++)
            {
                if (remaining[person]-- > 0)
                {
                    var (platform, id, name, _) = people[person];
                    _host.Pipeline.Accept(new ChatEvent(platform, id, name, texts[index++ % texts.Length], now), now);
                }
            }
        }

        _host.Pipeline.Accept(new ChatEvent(StreamPlatform.Chzzk, "bot", "Nightbot", "!명령어 안내", now), now);
        _host.Pipeline.Accept(new ChatEvent(StreamPlatform.Twitch, "me", "스트리머", "다들 어서 와요", now, IsStreamer: true), now);
        await _host.Pipeline.FlushAsync();
        _host.Store.UpdateSettings(settings =>
        {
            settings.Platform(StreamPlatform.Chzzk).Target = "34ec0b2ab47576ed454c9cc3817e80b8";
            settings.Platform(StreamPlatform.Twitch).Target = "my_channel";
        });
        _statusDirty = true;

        (RadioButton Nav, string Name)[] pages =
        [
            (NavDashboard, "1-dashboard"), (NavPlatforms, "2-platforms"), (NavOverlay, "3-overlay"),
            (NavApps, "4-apps"), (NavSettings, "5-settings")
        ];
        foreach (var (nav, name) in pages)
        {
            nav.IsChecked = true;
            RefreshScreen();
            await Task.Delay(500);
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            SavePng(RootGrid, Path.Combine(directory, name + ".png"));
        }

        // The overlay page once more with a different look, to see the options take effect.
        NavOverlay.IsChecked = true;
        ChangeStyle(style =>
        {
            style.ApplyPreset(OverlayPreset.All.First(preset => preset.Id == "neon"));
            style.Title = "오늘의 수다왕";
            style.ShowFooter = false;
            style.Scale = 120;
        });
        await Task.Delay(300);
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        SavePng(RootGrid, Path.Combine(directory, "3-overlay-styled.png"));
        NavDashboard.IsChecked = true;
    }

    private static void SavePng(FrameworkElement element, string path)
    {
        var bitmap = new RenderTargetBitmap(
            (int)Math.Ceiling(element.ActualWidth),
            (int)Math.Ceiling(element.ActualHeight),
            96,
            96,
            PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }
}

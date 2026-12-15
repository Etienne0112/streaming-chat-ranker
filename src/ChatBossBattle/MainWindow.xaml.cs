using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ChatBossBattle.Game;
using Microsoft.Win32;

namespace ChatBossBattle;

public partial class MainWindow : Window
{
    private static readonly Brush GoodBrush = Frozen("#5EEAD4");
    private static readonly Brush BusyBrush = Frozen("#F5B94A");
    private static readonly Brush BadBrush = Frozen("#F2777A");
    private static readonly Brush IdleBrush = Frozen("#8A96A3");

    private readonly BossHost _host;
    private readonly DispatcherTimer _refreshTimer;
    private readonly Dictionary<string, BitmapSource?> _imageCache = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _linkDirty = true;
    private string? _selectedStageId;
    private string _shownStageId = string.Empty;
    private string? _shownBossImage;
    private bool _loadingList;
    private bool _sampleMode;
    private bool _closing;

    public MainWindow(BossHost host, string? overlayProblem)
    {
        _host = host;
        InitializeComponent();

        VersionText.Text = "버전 " + App.CurrentVersion.ToString(3);
        ShowOverlayAddress(overlayProblem);
        ShowBanners(overlayProblem);
        LoadSettingsIntoControls();
        InitializeOverlayStyle();
        RebuildStageList(null);
        ShowLink(HubLinkStatus.Idle);

        // Raised on the hub client's thread; the timer below picks the change up on the UI thread.
        _host.LinkChanged += (_, _) => _linkDirty = true;

        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(300)
        };
        _refreshTimer.Tick += (_, _) => RefreshScreen();
        _refreshTimer.Start();

        SourceInitialized += (_, _) => UseDarkTitleBar();
        Loaded += (_, _) => RefreshScreen();
    }

    // ---------------------------------------------------------------- navigation

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (PageSettings is null)
        {
            return;
        }

        PageBattle.Visibility = Visible(NavBattle.IsChecked == true);
        PageStages.Visibility = Visible(NavStages.IsChecked == true);
        PageOverlay.Visibility = Visible(NavOverlay.IsChecked == true);
        PageSettings.Visibility = Visible(NavSettings.IsChecked == true);
        if (NavOverlay.IsChecked == true)
        {
            RenderPreview();
        }

        if (NavSettings.IsChecked == true)
        {
            LoadSettingsIntoControls();
            RefreshDataSummary();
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

        var state = _host.Game.GetState();
        ShowBoss(state);
        if (state.Boss.StageId != _shownStageId)
        {
            // The "fighting now" mark in the stage list follows the boss.
            _shownStageId = state.Boss.StageId;
            RebuildStageList(null);
        }

        RefreshPreviewIfChanged(state);

        if (_linkDirty && !_sampleMode)
        {
            _linkDirty = false;
            ShowLink(_host.LinkStatus);
        }
    }

    // ---------------------------------------------------------------- connection line

    private void ShowLink(HubLinkStatus status)
    {
        var (brush, summary, detail) = status switch
        {
            HubLinkStatus.Searching => (
                BusyBrush,
                "Streaming Chat Ranker를 찾는 중…",
                "Streaming Chat Ranker를 아직 안 켰다면 먼저 켜 주세요. 찾으면 알아서 붙어요."),
            HubLinkStatus.NotRunning => (
                BadBrush,
                "Streaming Chat Ranker가 꺼져 있어요",
                "Streaming Chat Ranker를 켜 주세요. 켜면 몇 초 안에 알아서 붙어요. 그 전까지는 채팅이 보스에게 닿지 않습니다."),
            HubLinkStatus.WaitingForApproval => (
                BusyBrush,
                "Streaming Chat Ranker 창에서 허용을 눌러 주세요",
                "처음 한 번만 허용하면 다음부터는 안 묻고 붙어요. 2분 안에 안 누르면 요청이 취소됩니다."),
            HubLinkStatus.Connected => (
                GoodBrush,
                "연결됨",
                "Streaming Chat Ranker가 센 채팅이 보스를 때리고 있어요."),
            HubLinkStatus.Lost => (
                BadBrush,
                "끊김",
                "Streaming Chat Ranker와 연결이 끊겼어요. 다시 붙는 중입니다. Streaming Chat Ranker를 껐다면 다시 켜 주세요."),
            HubLinkStatus.Declined => (
                BadBrush,
                "연동 허용을 받지 못했어요",
                "Streaming Chat Ranker에서 요청이 거절되었거나 시간이 지나 취소되었습니다. Streaming Chat Ranker가 켜져 있는지 확인하고 '다시 요청'을 누른 다음, 그쪽 창에서 허용을 눌러 주세요."),
            _ => (IdleBrush, "연결 준비 중", "곧 Streaming Chat Ranker를 찾기 시작해요.")
        };
        LinkDot.Fill = brush;
        LinkSummary.Text = summary;
        LinkDetail.Text = detail;
        RetryButton.Visibility = Visible(status == HubLinkStatus.Declined);
    }

    private void Retry_Click(object sender, RoutedEventArgs e)
    {
        ShowLink(HubLinkStatus.Searching);
        _host.RetryHub();
    }

    // ---------------------------------------------------------------- current boss

    private void ShowBoss(BossState state)
    {
        var boss = state.Boss;
        if (BossSwitch.IsChecked != state.BossEnabled)
        {
            BossSwitch.IsChecked = state.BossEnabled;
        }

        var stage = $"STAGE {boss.StageNumber:N0}  ·  보스 {boss.StageIndex}/{boss.StageCount}";
        if (boss.Cycle > 0)
        {
            stage += $"  ·  목록 {boss.Cycle:N0}바퀴 완료";
        }

        StageText.Text = stage;
        BossName.Text = boss.Name;
        BossName.ToolTip = boss.Name;

        var ratio = Math.Clamp(boss.HealthRatio, 0, 1);
        HpColumn.Width = new GridLength(ratio, GridUnitType.Star);
        HpRestColumn.Width = new GridLength(1 - ratio, GridUnitType.Star);
        HpFill.Visibility = Visible(ratio > 0);
        HpFill.Background = ratio <= .25 ? BadBrush : GoodBrush;
        HpText.Text = $"{boss.CurrentHealth:N0} / {boss.MaxHealth:N0} HP";
        DamageText.Text = $"채팅 1건당 피해 {boss.DamagePerChat:N0}";
        PausedNote.Visibility = Visible(!state.BossEnabled);

        if (boss.IsDefeated)
        {
            var killer = FirstNonEmpty(boss.DefeatedBy, boss.LastAttacker, "누군가");
            if (!state.BossEnabled)
            {
                AttackText.Text = $"{killer}님이 잡았어요. 보스전을 다시 켜면 다음 보스가 나옵니다.";
            }
            else
            {
                var seconds = (int)Math.Ceiling(boss.SecondsUntilNextStage);
                AttackText.Text = seconds > 0
                    ? $"{killer}님이 잡았어요. 다음 보스까지 {seconds}초"
                    : $"{killer}님이 잡았어요. 다음 보스를 불러오는 중이에요.";
            }
        }
        else if (boss.LastAttackerCount > 0 || boss.LastAttackerNames.Count > 0 || boss.LastAttacker.Length > 0)
        {
            AttackText.Text =
                $"마지막 공격: {AttackLabel(boss)}  ·  피해 {boss.LastDamage:N0} (채팅 {boss.LastHitCount:N0}건)";
        }
        else
        {
            AttackText.Text = "아직 이 보스를 때린 시청자가 없어요.";
        }

        var imageFile = boss.IsDefeated && boss.DefeatedImageFile.Length > 0
            ? boss.DefeatedImageFile
            : boss.IdleImageFile;
        BossIcon.Text = boss.Icon;
        if (imageFile != _shownBossImage)
        {
            _shownBossImage = imageFile;
            var image = LoadImage(imageFile);
            BossImage.Source = image;
            BossImage.Visibility = Visible(image is not null);
            BossIcon.Visibility = Visible(image is null);
        }
    }

    /// <summary>Same wording as the overlay: up to two names, then how many more.</summary>
    private static string AttackLabel(BossSnapshot boss)
    {
        var names = boss.LastAttackerNames.Where(name => !string.IsNullOrWhiteSpace(name)).Take(2).ToArray();
        var count = Math.Max(names.Length, boss.LastAttackerCount);
        if (names.Length == 0)
        {
            return FirstNonEmpty(boss.LastAttacker, "누군가");
        }

        return count <= names.Length
            ? string.Join(", ", names)
            : $"{string.Join(", ", names)} 외 {count - names.Length:N0}명";
    }

    private static string FirstNonEmpty(params string[] values) =>
        values.First(value => !string.IsNullOrWhiteSpace(value));

    private async void BossSwitch_Click(object sender, RoutedEventArgs e)
    {
        var enabled = BossSwitch.IsChecked == true;
        await ChangeSettingsAsync(settings => settings.BossEnabled = enabled);
    }

    private async void ResetBoss_Click(object sender, RoutedEventArgs e)
    {
        var boss = _host.Game.GetState().Boss;
        var first = _host.Game.GetSettings().Stages[0];
        var lost = $"지금의 STAGE {boss.StageNumber:N0} ({boss.Name}, 체력 {boss.CurrentHealth:N0} / {boss.MaxHealth:N0})";
        if (boss.Cycle > 0)
        {
            lost += $"와 목록 {boss.Cycle:N0}바퀴 기록";
        }

        var answer = MessageBox.Show(
            this,
            "보스 진행을 처음으로 되돌릴까요?\n\n" +
            $"{lost}이(가) 사라지고, STAGE 1 ({first.Name})부터 최대 체력으로 다시 시작합니다.\n" +
            "스테이지 설정과 이미지는 그대로 남습니다. 되돌릴 수 없습니다.",
            "보스 진행 초기화",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            // Chats already received still hit the old boss before it is replaced.
            await _host.Batcher.FlushAsync();
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        _host.Game.ResetBoss();
        RefreshScreen();
    }

    // ---------------------------------------------------------------- banners

    private void ShowBanners(string? overlayProblem)
    {
        if (_host.Game.GetLegacyImportNote() is { Acknowledged: false } note)
        {
            ImportBannerText.Text = ImportText(note);
            ImportBanner.Visibility = Visibility.Visible;
        }

        var problems = new List<string>();
        if (_host.Game.LoadProblem is { } loadProblem)
        {
            problems.Add(loadProblem);
        }

        if (overlayProblem is not null)
        {
            problems.Add(
                "OBS 오버레이용 포트를 열지 못해 지금은 OBS에 보스를 표시할 수 없습니다. " +
                "보안 프로그램이 이 앱을 막고 있지 않은지 확인한 뒤 앱을 다시 실행해 주세요. " +
                $"({overlayProblem})");
        }

        ProblemBannerText.Text = string.Join("\n", problems);
        ProblemBanner.Visibility = Visible(problems.Count > 0);
    }

    private static string ImportText(LegacyImportNote note)
    {
        if (note.Problem.Length > 0)
        {
            return "예전 버전(CHZZK Chat Ranker)의 보스 설정을 읽지 못해 기본 보스로 시작했습니다. " +
                   "다시 시도하려면 이 앱을 닫고 데이터 폴더의 boss.json 파일을 지운 다음 다시 실행해 주세요. " +
                   $"예전 폴더는 그대로 있습니다. (원인: {note.Problem})";
        }

        var text = "예전 버전(CHZZK Chat Ranker)의 보스전을 가져왔어요. " +
                   $"스테이지 {note.StageCount:N0}개와 이미지 {note.ImageCount:N0}개를 옮겼고, " +
                   $"STAGE {note.StageNumber:N0} ({note.BossName})부터 이어서 갑니다. " +
                   "예전 폴더는 손대지 않고 그대로 뒀어요.";
        if (note.FailedImageCount > 0)
        {
            text += $" 이미지 {note.FailedImageCount:N0}개는 복사하지 못했습니다. '보스 스테이지' 화면에서 이미지를 다시 골라 주세요.";
        }

        return text;
    }

    private void ImportBannerOk_Click(object sender, RoutedEventArgs e)
    {
        _host.Game.AcknowledgeLegacyImport();
        ImportBanner.Visibility = Visibility.Collapsed;
    }

    // ---------------------------------------------------------------- overlay address

    private void ShowOverlayAddress(string? overlayProblem)
    {
        if (overlayProblem is not null)
        {
            OverlayUrlBox.Text = "오버레이 서버를 켜지 못했어요";
            OverlayCopyButton.IsEnabled = false;
            OverlayPreviewButton.IsEnabled = false;
            StyleCopyButton.IsEnabled = false;
            StylePreviewButton.IsEnabled = false;
            return;
        }

        OverlayUrlBox.Text = _host.Overlay.OverlayUrl;
        var preferred = _host.Overlay.PreferredPort;
        var actual = _host.Overlay.Port;
        if (actual != preferred)
        {
            OverlayPortNote.Text =
                $"{preferred}번 포트를 다른 프로그램이 쓰고 있어 {actual}번으로 열었습니다. " +
                "OBS 브라우저 소스의 URL을 위 주소로 바꿔 주세요. " +
                $"예전 주소(…/overlay/boss)는 {preferred}번으로만 넘겨주므로, 예전 주소를 그대로 둔 소스에는 보스가 나오지 않습니다. " +
                $"{preferred}번을 쓰는 프로그램을 닫고 이 앱을 다시 실행하면 원래 주소로 돌아옵니다.";
            OverlayPortNote.Visibility = Visibility.Visible;
        }
    }

    // Both "주소 복사" buttons (boss battle page and overlay page) come here.
    private void OverlayCopy_Click(object sender, RoutedEventArgs e) =>
        CopyWithFeedback(OverlayUrlBox.Text, (Button)sender, "주소 복사");

    private void OverlayPreview_Click(object sender, RoutedEventArgs e) => OpenInBrowser(OverlayUrlBox.Text);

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

    // ---------------------------------------------------------------- stage editor

    private void RebuildStageList(string? selectId)
    {
        var settings = _host.Game.GetSettings();
        var currentId = _host.Game.GetState().Boss.StageId;
        var rows = settings.Stages
            .Select((stage, index) => new StageRow
            {
                Id = stage.Id,
                Title = $"{index + 1}. {stage.Name}",
                Detail = $"체력 {stage.MaxHealth:N0}  ·  채팅당 피해 {stage.DamagePerChat:N0}",
                CurrentVisibility = Visible(stage.Id == currentId)
            })
            .ToList();
        var wanted = selectId ?? _selectedStageId;
        var selectedIndex = Math.Max(0, rows.FindIndex(row => row.Id == wanted));

        _loadingList = true;
        try
        {
            StageList.ItemsSource = rows;
            StageList.SelectedIndex = selectedIndex;
        }
        finally
        {
            _loadingList = false;
        }

        StageListTitle.Text = $"스테이지 순서 ({rows.Count}/{BossStageConfig.MaximumStages})";
        ShowSelectedStage(settings, selectedIndex);
    }

    private void ShowSelectedStage(BossSettings settings, int index)
    {
        _selectedStageId = settings.Stages[index].Id;
        MoveUpButton.IsEnabled = index > 0;
        MoveDownButton.IsEnabled = index < settings.Stages.Count - 1;
        DeleteStageButton.IsEnabled = settings.Stages.Count > 1;
        LoadEditor(settings.Stages[index], index);
    }

    private void LoadEditor(BossStageConfig stage, int index)
    {
        EditorTitle.Text = $"{index + 1}번 보스 설정";
        StageNameBox.Text = stage.Name;
        StageIconBox.Text = stage.Icon;
        StageHealthBox.Text = stage.MaxHealth.ToString(CultureInfo.InvariantCulture);
        StageDamageBox.Text = stage.DamagePerChat.ToString(CultureInfo.InvariantCulture);
        var chats = (int)Math.Ceiling((double)stage.MaxHealth / stage.DamagePerChat);
        StageSummary.Text = $"이 보스를 쓰러뜨리려면 집계된 채팅 {chats:N0}건이 필요해요.";

        ShowPreview(stage.IdleImageFile, IdlePreview, IdleEmpty, IdleFileText, IdleClearButton, "아이콘 표시");
        ShowPreview(stage.HitImageFile, HitPreview, HitEmpty, HitFileText, HitClearButton, "기본 이미지 사용");
        ShowPreview(stage.DefeatedImageFile, DefeatedPreview, DefeatedEmpty, DefeatedFileText, DefeatedClearButton, "기본 이미지 사용");
    }

    private void ShowPreview(
        string fileName,
        Image preview,
        TextBlock placeholder,
        TextBlock fileText,
        Button clearButton,
        string whenEmpty)
    {
        clearButton.IsEnabled = fileName.Length > 0;
        fileText.Text = fileName.Length > 0 ? fileName : "선택한 이미지 없음";
        fileText.ToolTip = fileName.Length > 0 ? fileName : null;
        var image = LoadImage(fileName);
        preview.Source = image;
        if (fileName.Length == 0)
        {
            placeholder.Text = "이미지 없음\n" + whenEmpty;
        }
        else if (!File.Exists(_host.Assets.GetFullPath(fileName)))
        {
            placeholder.Text = "파일 없음\n다시 선택해 주세요";
        }
        else
        {
            // For example WEBP, which the overlay shows but this window cannot draw.
            placeholder.Text = "미리보기 불가\n오버레이에는 표시됨";
        }

        placeholder.Visibility = Visible(image is null);
    }

    private void StageList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingList || StageList.SelectedItem is not StageRow row)
        {
            return;
        }

        var settings = _host.Game.GetSettings();
        var index = settings.Stages.FindIndex(stage => stage.Id == row.Id);
        if (index < 0)
        {
            // The list is out of date (it should not be); rebuild it from what is saved.
            RebuildStageList(null);
            return;
        }

        ShowEditorError([]);
        ShowSelectedStage(settings, index);
    }

    private async void StageField_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_selectedStageId is not { } id)
        {
            return;
        }

        var stage = _host.Game.GetSettings().Stages.FirstOrDefault(item => item.Id == id);
        if (stage is null)
        {
            return;
        }

        var errors = new List<string>();
        var name = StageNameBox.Text.Trim();
        if (name.Length is 0 or > BossStageConfig.MaximumNameLength)
        {
            errors.Add("보스 이름은 1~40자로 입력해 주세요.");
            name = stage.Name;
        }

        var icon = StageIconBox.Text.Trim();
        if (icon.Length == 0)
        {
            icon = BossStageConfig.DefaultIcon;
        }

        if (!TryParseInt(StageHealthBox.Text, 1, BossStageConfig.MaximumHealth, out var health))
        {
            errors.Add("최대 체력은 1~10,000,000 사이의 정수로 입력해 주세요.");
            health = stage.MaxHealth;
        }

        if (!TryParseInt(StageDamageBox.Text, 1, BossStageConfig.MaximumDamage, out var damage))
        {
            errors.Add("채팅 1건당 피해는 1~1,000,000 사이의 정수로 입력해 주세요.");
            damage = stage.DamagePerChat;
        }

        var changed = name != stage.Name || icon != stage.Icon ||
                      health != stage.MaxHealth || damage != stage.DamagePerChat;
        if (changed)
        {
            await ChangeSettingsAsync(settings =>
            {
                if (settings.Stages.FirstOrDefault(item => item.Id == id) is { } target)
                {
                    target.Name = name;
                    target.Icon = icon;
                    target.MaxHealth = health;
                    target.DamagePerChat = damage;
                }
            });
        }

        if (changed || errors.Count > 0)
        {
            // Also puts the saved value back into a box that held something invalid.
            RebuildStageList(null);
        }

        ShowEditorError(errors.Count > 0 ? [.. errors, "잘못된 칸은 전에 있던 값으로 돌려놨어요."] : []);
    }

    private void ShowEditorError(IReadOnlyCollection<string> messages)
    {
        EditorError.Text = string.Join("\n", messages);
        EditorError.Visibility = Visible(messages.Count > 0);
    }

    private async void AddStage_Click(object sender, RoutedEventArgs e)
    {
        var count = _host.Game.GetSettings().Stages.Count;
        if (count >= BossStageConfig.MaximumStages)
        {
            ShowStageLimitMessage();
            return;
        }

        var stage = new BossStageConfig { Name = $"새 보스 {count + 1}" };
        await ChangeSettingsAsync(settings => settings.Stages.Add(stage.Clone()));
        ShowEditorError([]);
        RebuildStageList(stage.Id);
    }

    private async void DuplicateStage_Click(object sender, RoutedEventArgs e)
    {
        var settings = _host.Game.GetSettings();
        var source = settings.Stages.FirstOrDefault(item => item.Id == _selectedStageId);
        if (source is null)
        {
            return;
        }

        if (settings.Stages.Count >= BossStageConfig.MaximumStages)
        {
            ShowStageLimitMessage();
            return;
        }

        var copy = source.Clone();
        copy.Id = Guid.NewGuid().ToString("N");
        var name = source.Name + " 복사본";
        copy.Name = name[..Math.Min(name.Length, BossStageConfig.MaximumNameLength)];
        var sourceId = source.Id;
        await ChangeSettingsAsync(changing =>
        {
            var index = changing.Stages.FindIndex(item => item.Id == sourceId);
            changing.Stages.Insert(index < 0 ? changing.Stages.Count : index + 1, copy.Clone());
        });
        ShowEditorError([]);
        RebuildStageList(copy.Id);
    }

    private void ShowStageLimitMessage() => MessageBox.Show(
        this,
        "보스 스테이지는 최대 50개까지 만들 수 있습니다. 새로 만들려면 쓰지 않는 스테이지를 먼저 삭제해 주세요.",
        "스테이지 추가",
        MessageBoxButton.OK,
        MessageBoxImage.Information);

    private async void DeleteStage_Click(object sender, RoutedEventArgs e)
    {
        var settings = _host.Game.GetSettings();
        var index = settings.Stages.FindIndex(item => item.Id == _selectedStageId);
        if (index < 0)
        {
            return;
        }

        if (settings.Stages.Count <= 1)
        {
            MessageBox.Show(
                this,
                "보스전에는 스테이지가 최소 한 개 필요해서 마지막 스테이지는 지울 수 없습니다. 다른 보스로 바꾸려면 이름과 체력을 고쳐 주세요.",
                "스테이지 삭제",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var stage = settings.Stages[index];
        var fighting = _host.Game.GetState().Boss.StageId == stage.Id;
        var answer = MessageBox.Show(
            this,
            $"{index + 1}번 보스 '{stage.Name}'을(를) 삭제할까요?\n\n" +
            "이 보스의 이름, 체력, 피해, 이미지 연결이 사라지며 되돌릴 수 없습니다. 가져온 이미지 파일은 데이터 폴더에 남습니다." +
            (fighting
                ? "\n\n지금 싸우고 있는 보스입니다. 삭제하면 목록의 첫 보스가 최대 체력으로 대신 등장하고, STAGE 번호는 그대로 이어집니다."
                : string.Empty),
            "스테이지 삭제",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        var id = stage.Id;
        var neighbor = settings.Stages[index == settings.Stages.Count - 1 ? index - 1 : index + 1].Id;
        await ChangeSettingsAsync(changing =>
        {
            if (changing.Stages.Count > 1)
            {
                changing.Stages.RemoveAll(item => item.Id == id);
            }
        });
        ShowEditorError([]);
        RebuildStageList(neighbor);
    }

    private async void MoveStageUp_Click(object sender, RoutedEventArgs e) => await MoveStageAsync(-1);

    private async void MoveStageDown_Click(object sender, RoutedEventArgs e) => await MoveStageAsync(1);

    private async Task MoveStageAsync(int offset)
    {
        if (_selectedStageId is not { } id)
        {
            return;
        }

        await ChangeSettingsAsync(settings =>
        {
            var index = settings.Stages.FindIndex(item => item.Id == id);
            var target = index + offset;
            if (index >= 0 && target >= 0 && target < settings.Stages.Count)
            {
                (settings.Stages[index], settings.Stages[target]) = (settings.Stages[target], settings.Stages[index]);
            }
        });
        RebuildStageList(id);
    }

    private async void RestoreDefaults_Click(object sender, RoutedEventArgs e)
    {
        var count = _host.Game.GetSettings().Stages.Count;
        var answer = MessageBox.Show(
            this,
            "스테이지 목록을 기본 보스 3종(슬라임 킹, 바위 골렘, 고대 드래곤)으로 바꿀까요?\n\n" +
            $"지금 있는 스테이지 {count:N0}개의 이름, 체력, 피해, 이미지 연결이 모두 사라지며 되돌릴 수 없습니다. " +
            "가져온 이미지 파일은 데이터 폴더에 남습니다.\n" +
            "지금 싸우는 보스는 슬라임 킹으로 바뀌고, STAGE 번호는 그대로 이어집니다.",
            "기본 보스로 되돌리기",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        await ChangeSettingsAsync(settings => settings.Stages = BossStageConfig.CreateDefaults());
        ShowEditorError([]);
        _selectedStageId = null;
        RebuildStageList(null);
    }

    private async void BrowseImage_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedStageId is not { } id || (sender as FrameworkElement)?.Tag is not string kind)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "보스 이미지 선택",
            Filter = "이미지 파일|*.png;*.jpg;*.jpeg;*.gif;*.webp|모든 파일|*.*",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        string fileName;
        try
        {
            // Checked and copied into the data folder right away; the original file is not needed afterwards.
            fileName = _host.Assets.Import(dialog.FileName, id, kind);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowEditorError(["이미지를 가져오지 못했습니다. " + exception.Message]);
            return;
        }

        await SetStageImageAsync(id, kind, fileName);
    }

    private async void ClearImage_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedStageId is { } id && (sender as FrameworkElement)?.Tag is string kind)
        {
            await SetStageImageAsync(id, kind, string.Empty);
        }
    }

    private async Task SetStageImageAsync(string stageId, string kind, string fileName)
    {
        await ChangeSettingsAsync(settings =>
        {
            if (settings.Stages.FirstOrDefault(item => item.Id == stageId) is not { } stage)
            {
                return;
            }

            switch (kind)
            {
                case "idle":
                    stage.IdleImageFile = fileName;
                    break;
                case "hit":
                    stage.HitImageFile = fileName;
                    break;
                case "defeated":
                    stage.DefeatedImageFile = fileName;
                    break;
            }
        });
        ShowEditorError([]);
        RebuildStageList(null);
    }

    // ---------------------------------------------------------------- settings

    private void LoadSettingsIntoControls()
    {
        var settings = _host.Game.GetSettings();
        HitBox.Text = settings.HitAnimationMilliseconds.ToString(CultureInfo.InvariantCulture);
        DelayBox.Text = settings.NextStageDelaySeconds.ToString("0.##", CultureInfo.InvariantCulture);
        BatchBox.Text = settings.BatchUpdateSeconds.ToString("0.##", CultureInfo.InvariantCulture);
    }

    private async void SettingBox_LostFocus(object sender, RoutedEventArgs e)
    {
        var current = _host.Game.GetSettings();
        var errors = new List<string>();
        if (!TryParseInt(HitBox.Text, 100, 5_000, out var hit))
        {
            errors.Add("피격 이미지 표시 시간은 100~5000 사이의 정수(ms)로 입력해 주세요.");
            hit = current.HitAnimationMilliseconds;
        }

        if (!TryParseDouble(DelayBox.Text, 1, 120, out var delay))
        {
            errors.Add("다음 보스까지 대기 시간은 1~120초 사이의 숫자로 입력해 주세요.");
            delay = current.NextStageDelaySeconds;
        }

        if (!TryParseDouble(BatchBox.Text, 1, 60, out var batch))
        {
            errors.Add("피해 반영 간격은 1~60초 사이의 숫자로 입력해 주세요.");
            batch = current.BatchUpdateSeconds;
        }

        if (hit != current.HitAnimationMilliseconds ||
            Math.Abs(delay - current.NextStageDelaySeconds) > 0.0001 ||
            Math.Abs(batch - current.BatchUpdateSeconds) > 0.0001)
        {
            await ChangeSettingsAsync(settings =>
            {
                settings.HitAnimationMilliseconds = hit;
                settings.NextStageDelaySeconds = delay;
                settings.BatchUpdateSeconds = batch;
            });
        }

        if (errors.Count > 0)
        {
            errors.Add("잘못된 칸은 전에 있던 값으로 돌려놨어요.");
            LoadSettingsIntoControls();
        }

        SettingsError.Text = string.Join("\n", errors);
        SettingsError.Visibility = Visible(errors.Count > 0);
    }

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

    /// <summary>
    /// Every settings change goes through here: chats already received are applied with the old
    /// settings first, then the change is saved.
    /// </summary>
    private async Task ChangeSettingsAsync(Action<BossSettings> change)
    {
        try
        {
            // The change may run on a background thread, so it must not touch any control.
            await _host.Batcher.FlushThenReconfigureAsync(() => _host.Game.UpdateSettings(change));
        }
        catch (ObjectDisposedException)
        {
            // The app is closing.
            return;
        }

        RefreshScreen();
    }

    private static bool TryParseInt(string text, int minimum, int maximum, out int value)
    {
        var normalized = text.Trim().Replace(",", string.Empty).Replace(" ", string.Empty);
        return int.TryParse(normalized, NumberStyles.None, CultureInfo.InvariantCulture, out value) &&
               value >= minimum &&
               value <= maximum;
    }

    private static bool TryParseDouble(string text, double minimum, double maximum, out double value)
    {
        var normalized = text.Trim().Replace(',', '.');
        return double.TryParse(normalized, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value) &&
               double.IsFinite(value) &&
               value >= minimum &&
               value <= maximum;
    }

    private void RefreshDataSummary()
    {
        var imageCount = 0;
        try
        {
            imageCount = Directory.GetFiles(_host.Game.AssetDirectory).Count(file =>
                BossAssetManager.IsSafeFileName(Path.GetFileName(file)));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Shown as zero; opening the folder tells the rest.
        }

        var text = $"보스 설정과 진행 상황은 이 컴퓨터의 아래 폴더에만 있어요.\n{_host.DataDirectory}\n" +
                   $"boss.json (설정·진행 상황)  ·  boss-assets 폴더 (이미지 {imageCount:N0}개)";
        if (_host.Game.GetLegacyImportNote() is { Problem.Length: 0 } note)
        {
            text += $"\n{note.ImportedAt.ToLocalTime():yyyy-MM-dd}에 예전 버전(CHZZK Chat Ranker)의 보스전을 가져왔습니다.";
        }

        DataSummary.Text = text;
    }

    private void OpenDataFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_host.DataDirectory}\"") { UseShellExecute = true });
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            DataSummary.Text = $"폴더를 열지 못했습니다. 탐색기 주소 창에 직접 입력해 주세요: {_host.DataDirectory}";
        }
    }

    // ---------------------------------------------------------------- images

    /// <summary>Loads a stored boss image for display, or null when there is none or it cannot be drawn.</summary>
    private BitmapSource? LoadImage(string fileName)
    {
        if (fileName.Length == 0)
        {
            return null;
        }

        if (_imageCache.TryGetValue(fileName, out var cached))
        {
            return cached;
        }

        BitmapSource? result = null;
        var path = _host.Assets.GetFullPath(fileName);
        if (path.Length > 0 && File.Exists(path))
        {
            try
            {
                var image = new BitmapImage();
                image.BeginInit();
                // Decode from memory so the file is never left open or locked.
                image.StreamSource = new MemoryStream(File.ReadAllBytes(path));
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.DecodePixelHeight = 264;
                image.EndInit();
                image.Freeze();
                result = image;
            }
            catch (Exception exception) when (
                exception is NotSupportedException or IOException or UnauthorizedAccessException or
                    ArgumentException or InvalidOperationException or COMException or FormatException or
                    OutOfMemoryException)
            {
                // A format WPF cannot decode (for example WEBP): the icon or a note is shown instead.
            }
        }

        if (_imageCache.Count >= 60)
        {
            _imageCache.Clear();
        }

        // Imported files get a new name every time, so a name always means the same picture.
        _imageCache[fileName] = result;
        return result;
    }

    // ---------------------------------------------------------------- window

    private static Brush Frozen(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }

    private static void OpenInBrowser(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttp)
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

    /// <summary>Applies the last chats, saves, stops the connections and ends the app.</summary>
    public async Task CloseHostAndExitAsync()
    {
        if (_closing)
        {
            return;
        }

        _closing = true;
        _refreshTimer.Stop();
        // A slider that was just let go may still be waiting to be saved.
        FlushStyleSave();
        Hide();
        try
        {
            await _host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(8));
        }
        catch (Exception exception) when (exception is TimeoutException or IOException or
                                              UnauthorizedAccessException or ObjectDisposedException)
        {
            // Closing must not hang; changes are saved within a second of happening anyway.
        }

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

    /// <summary>Fills the screens with sample data and saves each view as a PNG.</summary>
    public async Task RunScreenshotModeAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        _sampleMode = true;
        string[] viewers = ["별빛고양이", "NightOwl_KR", "하루한잔", "달려라참치", "민트초코단"];
        BossHit Viewer(int index) => new("sample:" + index % viewers.Length, viewers[index % viewers.Length]);

        // A made-up fight: the first boss already fell, the second is being worn down.
        void StartSampleFight()
        {
            var start = DateTimeOffset.UtcNow.AddMinutes(-1);
            _host.Game.ResetBoss(start);
            _host.Game.ApplyBatch(Enumerable.Range(0, 20).Select(Viewer).ToArray(), start);
            _host.Game.GetState(start.AddSeconds(10));
            _host.Game.ApplyBatch(Enumerable.Range(0, 11).Select(Viewer).ToArray(), start.AddSeconds(20));
        }

        _host.Game.UpdateSettings(settings =>
        {
            settings.BossEnabled = true;
            settings.Stages = BossStageConfig.CreateDefaults();
        });
        StartSampleFight();

        ShowLink(HubLinkStatus.Connected);
        await CaptureAsync(NavBattle, Path.Combine(directory, "1-battle.png"));

        // First start without the main app: import note, "not running", a boss that was just defeated.
        ImportBannerText.Text = ImportText(new LegacyImportNote
        {
            StageCount = 3,
            ImageCount = 6,
            StageNumber = 2,
            BossName = "바위 골렘"
        });
        ImportBanner.Visibility = Visibility.Visible;
        ShowLink(HubLinkStatus.NotRunning);
        _host.Game.ApplyBatch(Enumerable.Range(0, 30).Select(Viewer).ToArray());
        await CaptureAsync(NavBattle, Path.Combine(directory, "2-battle-first-run.png"));

        ShowLink(HubLinkStatus.Declined);
        _host.Game.UpdateSettings(settings => settings.BossEnabled = false);
        await CaptureAsync(NavBattle, Path.Combine(directory, "3-battle-declined-off.png"));
        _host.Game.UpdateSettings(settings => settings.BossEnabled = true);
        ImportBanner.Visibility = Visibility.Collapsed;
        ShowLink(HubLinkStatus.Connected);

        // A drawn sample picture goes through the same import path as a file the user picks.
        var samplePath = Path.Combine(_host.DataDirectory, "sample-boss.png");
        SaveSampleBossPicture(samplePath);
        var idleFile = _host.Assets.Import(samplePath, "default-rock-golem", "idle");
        var defeatedFile = _host.Assets.Import(samplePath, "default-rock-golem", "defeated");
        File.Delete(samplePath);
        _host.Game.UpdateSettings(settings =>
        {
            var golem = settings.Stages.First(stage => stage.Id == "default-rock-golem");
            golem.IdleImageFile = idleFile;
            golem.DefeatedImageFile = defeatedFile;
        });

        _selectedStageId = "default-rock-golem";
        RebuildStageList(null);
        await CaptureAsync(NavStages, Path.Combine(directory, "4-stages.png"));
        await CaptureAsync(NavSettings, Path.Combine(directory, "5-settings.png"));
        await CaptureAsync(NavBattle, Path.Combine(directory, "6-battle-with-image.png"));

        // The overlay page: first as it comes, then with a ready-made look and every part switched on.
        StartSampleFight();
        _style = new BossOverlayStyle();
        ChangeStyle(_ => { }, keepTheme: true);
        await CaptureAsync(NavOverlay, Path.Combine(directory, "7-overlay.png"));

        var neon = BossOverlayPreset.All.First(preset => preset.Id == "neon");
        ChangeStyle(
            style =>
            {
                style.ApplyPreset(neon);
                style.ShowName = true;
                style.ShowStage = true;
            },
            keepTheme: true);
        await CaptureAsync(NavOverlay, Path.Combine(directory, "8-overlay-neon.png"));
    }

    private static void SaveSampleBossPicture(string path)
    {
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            var body = Frozen("#7C8AA0");
            var shade = Frozen("#5A677A");
            var eye = Frozen("#5EEAD4");
            context.DrawRoundedRectangle(shade, null, new Rect(20, 150, 216, 90), 26, 26);
            context.DrawRoundedRectangle(body, null, new Rect(48, 28, 160, 170), 34, 34);
            context.DrawRoundedRectangle(shade, null, new Rect(48, 96, 160, 18), 0, 0);
            context.DrawEllipse(eye, null, new Point(98, 74), 15, 15);
            context.DrawEllipse(eye, null, new Point(158, 74), 15, 15);
        }

        var bitmap = new RenderTargetBitmap(256, 256, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private async Task CaptureAsync(RadioButton nav, string path)
    {
        nav.IsChecked = true;
        RefreshScreen();
        await Task.Delay(500);
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        SavePng(RootGrid, path);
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

/// <summary>One line of the stage list.</summary>
public sealed class StageRow
{
    public string Id { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Detail { get; init; } = string.Empty;
    public Visibility CurrentVisibility { get; init; } = Visibility.Collapsed;
}

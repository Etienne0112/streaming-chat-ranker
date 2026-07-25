using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using ChzzkChatRanker.Core;
using ChzzkChatRanker.Core.Models;
using Microsoft.Win32;

namespace ChzzkChatRanker;

public partial class MainWindow : Window, INotifyPropertyChanged
{
    private static readonly Brush AccentBrush = MakeBrush("#00FFA3");
    private static readonly Brush WaitingBrush = MakeBrush("#F7C948");
    private static readonly Brush ErrorBrush = MakeBrush("#FF6B7A");
    private static readonly Brush MutedBrush = MakeBrush("#66767D");

    private readonly StatsStore _store;
    private readonly ChzzkChatClient _chatClient;
    private readonly ChatBatchProcessor _batchProcessor;
    private readonly OverlayServer _overlayServer;
    private readonly DispatcherTimer _clockTimer;
    private readonly SemaphoreSlim _configurationGate = new(1, 1);
    private AppConfig _config = new();
    private bool _shutdownComplete;
    private bool _isConnecting;
    private bool _suppressConfigSave;
    private long _lastUiRevision = -1;
    private string _channelInput = string.Empty;
    private bool _autoConnect = true;
    private bool _rankingEnabled = true;
    private bool _bossEnabled = true;
    private bool _spamProtectionEnabled = true;
    private string _statusText = "연결 중지";
    private string _statusDetail = "채널 주소를 입력하고 연결을 시작하세요.";
    private Brush _statusBrush = MutedBrush;
    private string _connectButtonText = "연결 시작";
    private string _overlayUrl = "준비 중...";
    private string _rankingOverlayUrl = "준비 중...";
    private string _bossOverlayUrl = "준비 중...";
    private string _totalChats = "0";
    private string _participantCount = "0";
    private string _topNickname = "-";
    private string _topCountText = "채팅을 기다리는 중";
    private string _bossName = "-";
    private string _bossHealthText = "0 / 0";
    private string _batchStatusText = "대기 중인 채팅 없음";
    private string _currentDateText = string.Empty;
    private string _emptyRankingMessage = "아직 집계된 채팅이 없습니다";
    private Visibility _emptyRankingVisibility = Visibility.Visible;

    public MainWindow()
    {
        InitializeComponent();

        var dataDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ChzzkChatRanker");

        _store = new StatsStore(dataDirectory);
        _config = _store.GetConfig();
        _chatClient = new ChzzkChatClient();
        _batchProcessor = new ChatBatchProcessor(_store);
        _overlayServer = new OverlayServer(
            () => _store.GetOverlaySnapshot(),
            _store.BossAssetDirectory);
        _chatClient.StatusChanged += ChatClient_StatusChanged;
        _chatClient.ChatReceived += ChatClient_ChatReceived;
        _batchProcessor.BatchApplied += BatchProcessor_BatchApplied;
        _batchProcessor.ProcessingFailed += BatchProcessor_ProcessingFailed;

        _suppressConfigSave = true;
        _channelInput = _config.ChannelInput;
        _autoConnect = _config.AutoConnect;
        _rankingEnabled = _config.RankingEnabled;
        _bossEnabled = _config.BossEnabled;
        _spamProtectionEnabled = _config.SpamProtectionEnabled;
        _suppressConfigSave = false;
        DataContext = this;

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) =>
        {
            UpdateDateText();
            var snapshot = _store.GetOverlaySnapshot();
            if (snapshot.Revision != _lastUiRevision)
            {
                ApplyOverlaySnapshot(snapshot);
            }
            else
            {
                ApplyBossSummary(snapshot.Boss);
            }
        };

        UpdateDateText();
        ApplyOverlaySnapshot(_store.GetOverlaySnapshot());
    }

    public ObservableCollection<RankingRowViewModel> RankingRows { get; } = new();
    public ObservableCollection<RecentChatViewModel> RecentChats { get; } = new();

    public string ChannelInput
    {
        get => _channelInput;
        set => SetField(ref _channelInput, value);
    }

    public bool AutoConnect
    {
        get => _autoConnect;
        set => SetField(ref _autoConnect, value);
    }

    public bool RankingEnabled
    {
        get => _rankingEnabled;
        set
        {
            if (SetField(ref _rankingEnabled, value))
            {
                SaveQuickFeatureSettings();
            }
        }
    }

    public bool BossEnabled
    {
        get => _bossEnabled;
        set
        {
            if (SetField(ref _bossEnabled, value))
            {
                SaveQuickFeatureSettings();
            }
        }
    }

    public bool SpamProtectionEnabled
    {
        get => _spamProtectionEnabled;
        set
        {
            if (SetField(ref _spamProtectionEnabled, value))
            {
                SaveQuickFeatureSettings();
            }
        }
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetField(ref _statusText, value);
    }

    public string StatusDetail
    {
        get => _statusDetail;
        private set => SetField(ref _statusDetail, value);
    }

    public Brush StatusBrush
    {
        get => _statusBrush;
        private set => SetField(ref _statusBrush, value);
    }

    public string ConnectButtonText
    {
        get => _connectButtonText;
        private set => SetField(ref _connectButtonText, value);
    }

    public string OverlayUrl
    {
        get => _overlayUrl;
        private set => SetField(ref _overlayUrl, value);
    }

    public string RankingOverlayUrl
    {
        get => _rankingOverlayUrl;
        private set => SetField(ref _rankingOverlayUrl, value);
    }

    public string BossOverlayUrl
    {
        get => _bossOverlayUrl;
        private set => SetField(ref _bossOverlayUrl, value);
    }

    public string TotalChats
    {
        get => _totalChats;
        private set => SetField(ref _totalChats, value);
    }

    public string ParticipantCount
    {
        get => _participantCount;
        private set => SetField(ref _participantCount, value);
    }

    public string TopNickname
    {
        get => _topNickname;
        private set => SetField(ref _topNickname, value);
    }

    public string TopCountText
    {
        get => _topCountText;
        private set => SetField(ref _topCountText, value);
    }

    public string BossName
    {
        get => _bossName;
        private set => SetField(ref _bossName, value);
    }

    public string BossHealthText
    {
        get => _bossHealthText;
        private set => SetField(ref _bossHealthText, value);
    }

    public string BatchStatusText
    {
        get => _batchStatusText;
        private set => SetField(ref _batchStatusText, value);
    }

    public string CurrentDateText
    {
        get => _currentDateText;
        private set => SetField(ref _currentDateText, value);
    }

    public string EmptyRankingMessage
    {
        get => _emptyRankingMessage;
        private set => SetField(ref _emptyRankingMessage, value);
    }

    public Visibility EmptyRankingVisibility
    {
        get => _emptyRankingVisibility;
        private set => SetField(ref _emptyRankingVisibility, value);
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            _overlayServer.Start();
            OverlayUrl = _overlayServer.OverlayUrl + "?top=5";
            RankingOverlayUrl = _overlayServer.RankingOverlayUrl + "?top=5";
            BossOverlayUrl = _overlayServer.BossOverlayUrl;
        }
        catch (Exception exception)
        {
            OverlayUrl = "오버레이 시작 실패";
            RankingOverlayUrl = "오버레이 시작 실패";
            BossOverlayUrl = "오버레이 시작 실패";
            StatusDetail = exception.Message;
        }

        _clockTimer.Start();

        if (AutoConnect && !string.IsNullOrWhiteSpace(ChannelInput))
        {
            await StartConnectionAsync();
        }
    }

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (_isConnecting)
        {
            return;
        }

        if (_chatClient.IsRunning)
        {
            _isConnecting = true;
            try
            {
                await _chatClient.StopAsync();
                ConnectButtonText = "연결 시작";
            }
            finally
            {
                _isConnecting = false;
            }

            return;
        }

        await StartConnectionAsync();
    }

    private async Task StartConnectionAsync()
    {
        if (_isConnecting)
        {
            return;
        }

        if (!ChannelInputParser.TryParse(ChannelInput, out _))
        {
            MessageBox.Show(
                this,
                "치지직 채널 주소 또는 32자리 채널 ID를 입력해 주세요.",
                "채널 주소 확인",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        _isConnecting = true;
        try
        {
            PersistConnectionConfig();
            await _chatClient.StartAsync(ChannelInput);
            ConnectButtonText = "연결 중지";
        }
        catch (Exception exception)
        {
            StatusText = "연결 오류";
            StatusDetail = exception.Message;
            StatusBrush = ErrorBrush;
            ConnectButtonText = "다시 연결";
        }
        finally
        {
            _isConnecting = false;
        }
    }

    private void ChatClient_StatusChanged(object? sender, ConnectionStatus status)
    {
        Dispatcher.BeginInvoke(() =>
        {
            StatusText = status.ChannelName is { Length: > 0 }
                ? $"{status.ChannelName} · {status.Summary}"
                : status.Summary;
            StatusDetail = status.Detail;
            StatusBrush = status.State switch
            {
                ConnectionState.Connected => AccentBrush,
                ConnectionState.Connecting or ConnectionState.WaitingForLive or ConnectionState.Reconnecting => WaitingBrush,
                ConnectionState.Error => ErrorBrush,
                _ => MutedBrush
            };

            ConnectButtonText = status.State == ConnectionState.Stopped ? "연결 시작" : "연결 중지";
        });
    }

    private void ChatClient_ChatReceived(object? sender, ChatMessage chat)
    {
        if (string.Equals(chat.UserRoleCode, "streamer", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var queueResult = _batchProcessor.Enqueue(chat);
        Dispatcher.BeginInvoke(() =>
        {
            var annotation = queueResult switch
            {
                ChatQueueResult.RejectedByCooldown => " · 도배 제외",
                ChatQueueResult.FeaturesDisabled => " · 기능 꺼짐",
                _ => string.Empty
            };

            RecentChats.Insert(0, new RecentChatViewModel(
                chat.Nickname + annotation,
                chat.IsHidden ? "[블라인드 처리된 채팅]" : chat.Message,
                DateTime.Now.ToString("HH:mm:ss")));

            while (RecentChats.Count > 12)
            {
                RecentChats.RemoveAt(RecentChats.Count - 1);
            }

            BatchStatusText = queueResult == ChatQueueResult.Accepted
                ? $"{_batchProcessor.PendingCount:N0}개 채팅 반영 대기 중"
                : queueResult == ChatQueueResult.RejectedByCooldown
                    ? "빠른 연속 채팅을 제외했습니다"
                    : "랭킹과 보스 기능이 모두 꺼져 있습니다";
        });
    }

    private void BatchProcessor_BatchApplied(object? sender, BatchApplyResult result)
    {
        Dispatcher.BeginInvoke(() =>
        {
            ApplyOverlaySnapshot(result.Snapshot);
            BatchStatusText =
                $"{result.ProcessedMessages:N0}개 동시 반영 · {_config.BatchUpdateSeconds:0.##}초 주기";
        });
    }

    private void BatchProcessor_ProcessingFailed(object? sender, Exception exception)
    {
        Dispatcher.BeginInvoke(() =>
        {
            BatchStatusText = "채팅 반영을 다시 시도하고 있습니다";
            StatusDetail = $"집계 처리 중 오류: {exception.Message}";
        });
    }

    private void ApplyOverlaySnapshot(OverlaySnapshot snapshot)
    {
        _lastUiRevision = snapshot.Revision;
        TotalChats = snapshot.TotalMessages.ToString("N0", CultureInfo.GetCultureInfo("ko-KR"));
        ParticipantCount = snapshot.ParticipantCount.ToString("N0", CultureInfo.GetCultureInfo("ko-KR"));

        var top = snapshot.Rankings.FirstOrDefault();
        TopNickname = snapshot.RankingEnabled ? top?.Nickname ?? "-" : "기능 꺼짐";
        TopCountText = !snapshot.RankingEnabled
            ? "설정에서 다시 켤 수 있습니다"
            : top is null ? "채팅을 기다리는 중" : $"{top.Count:N0}회 참여";
        EmptyRankingMessage = snapshot.RankingEnabled
            ? "아직 집계된 채팅이 없습니다"
            : "채팅 랭킹 기능이 꺼져 있습니다";
        EmptyRankingVisibility = !snapshot.RankingEnabled || snapshot.Rankings.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        RankingRows.Clear();
        if (snapshot.RankingEnabled)
        {
            var maximum = Math.Max(1, snapshot.Rankings.FirstOrDefault()?.Count ?? 1);
            foreach (var entry in snapshot.Rankings.Take(100))
            {
                RankingRows.Add(new RankingRowViewModel(
                    entry.Rank,
                    entry.Nickname,
                    entry.Count,
                    (double)entry.Count / maximum,
                    entry.Rank == 1 ? AccentBrush : MutedBrush));
            }
        }

        ApplyBossSummary(snapshot.Boss);
    }

    private void ApplyBossSummary(BossOverlaySnapshot boss)
    {
        BossName = BossEnabled ? $"STAGE {boss.StageNumber} · {boss.Name}" : "보스전 꺼짐";
        BossHealthText = BossEnabled
            ? boss.IsDefeated
                ? $"{boss.DefeatedBy}님이 처치!"
                : $"{boss.CurrentHealth:N0} / {boss.MaxHealth:N0} HP"
            : "진행 상태는 보존됩니다";
    }

    private async void SaveQuickFeatureSettings()
    {
        if (_suppressConfigSave)
        {
            return;
        }

        var rankingEnabled = RankingEnabled;
        var bossEnabled = BossEnabled;
        var spamProtectionEnabled = SpamProtectionEnabled;
        var channelInput = ChannelInput;
        var autoConnect = AutoConnect;

        await _configurationGate.WaitAsync();
        try
        {
            await _batchProcessor.FlushThenReconfigureAsync(() =>
            {
                _config.RankingEnabled = rankingEnabled;
                _config.BossEnabled = bossEnabled;
                _config.SpamProtectionEnabled = spamProtectionEnabled;
                _config.ChannelInput = channelInput;
                _config.AutoConnect = autoConnect;
                _store.SaveConfig(_config);
            });
            ApplyOverlaySnapshot(_store.GetOverlaySnapshot());
        }
        catch (Exception exception)
        {
            StatusDetail = $"빠른 설정을 저장하지 못했습니다: {exception.Message}";
        }
        finally
        {
            _configurationGate.Release();
        }
    }

    private void PersistConnectionConfig()
    {
        _config.ChannelInput = ChannelInput;
        _config.AutoConnect = AutoConnect;
        _store.UpdateConnectionConfig(ChannelInput, AutoConnect);
    }

    private async void OpenBossSettings_Click(object sender, RoutedEventArgs e)
    {
        await _configurationGate.WaitAsync();
        try
        {
            await _batchProcessor.FlushAsync();
            _config.ChannelInput = ChannelInput;
            _config.AutoConnect = AutoConnect;
            var dialog = new BossSettingsWindow(_config, _store.BossAssetDirectory) { Owner = this };
            if (dialog.ShowDialog() != true || dialog.ResultConfig is null)
            {
                return;
            }

            var newConfig = dialog.ResultConfig;
            await _batchProcessor.FlushThenReconfigureAsync(() => _store.SaveConfig(newConfig));
            _config = newConfig;
            _suppressConfigSave = true;
            RankingEnabled = _config.RankingEnabled;
            BossEnabled = _config.BossEnabled;
            SpamProtectionEnabled = _config.SpamProtectionEnabled;
            _suppressConfigSave = false;
            ApplyOverlaySnapshot(_store.GetOverlaySnapshot());
            BatchStatusText = $"설정 저장 완료 · {_config.BatchUpdateSeconds:0.##}초 주기";
        }
        catch (Exception exception)
        {
            StatusDetail = $"설정을 저장하지 못했습니다: {exception.Message}";
        }
        finally
        {
            _configurationGate.Release();
        }
    }

    private void CopyOverlayUrl_Click(object sender, RoutedEventArgs e)
    {
        var url = GetRequestedOverlayUrl(sender);
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Clipboard.SetText(url);
        StatusDetail = "OBS 오버레이 주소를 클립보드에 복사했습니다.";
    }

    private void PreviewOverlay_Click(object sender, RoutedEventArgs e)
    {
        var url = GetRequestedOverlayUrl(sender);
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    private string GetRequestedOverlayUrl(object sender) =>
        sender is FrameworkElement { Tag: string taggedUrl } &&
        !string.IsNullOrWhiteSpace(taggedUrl)
            ? taggedUrl
            : OverlayUrl;

    private void ExportCsv_Click(object sender, RoutedEventArgs e)
    {
        var snapshot = _store.GetTodaySnapshot();
        if (snapshot.Rankings.Count == 0)
        {
            MessageBox.Show(this, "저장할 채팅 기록이 없습니다.", "CSV 저장", MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "오늘의 채팅 순위 저장",
            Filter = "CSV 파일 (*.csv)|*.csv",
            FileName = $"치지직_채팅랭킹_{snapshot.DateKey}.csv",
            AddExtension = true,
            DefaultExt = ".csv"
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        var csv = new StringBuilder("순위,닉네임,채팅 수,마지막 채팅\r\n");
        foreach (var row in snapshot.Rankings)
        {
            csv.Append(row.Rank).Append(',')
                .Append(EscapeCsv(row.Nickname)).Append(',')
                .Append(row.Count).Append(',')
                .Append(EscapeCsv(row.LastChatAt.ToString("yyyy-MM-dd HH:mm:ss")))
                .Append("\r\n");
        }

        File.WriteAllText(dialog.FileName, csv.ToString(), new UTF8Encoding(true));
        StatusDetail = "CSV 파일을 저장했습니다.";
    }

    private async void ResetToday_Click(object sender, RoutedEventArgs e)
    {
        var result = MessageBox.Show(
            this,
            "오늘 집계한 채팅 순위를 모두 초기화할까요? 이 작업은 되돌릴 수 없습니다.",
            "오늘 기록 초기화",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        if (result != MessageBoxResult.Yes)
        {
            return;
        }

        await _configurationGate.WaitAsync();
        try
        {
            await _batchProcessor.FlushAsync();
            _store.ResetToday();
            RecentChats.Clear();
            ApplyOverlaySnapshot(_store.GetOverlaySnapshot());
            StatusDetail = "오늘의 채팅 집계를 초기화했습니다.";
        }
        finally
        {
            _configurationGate.Release();
        }
    }

    private async void ResetBoss_Click(object sender, RoutedEventArgs e)
    {
        var result = MessageBox.Show(
            this,
            "현재 보스를 STAGE 1의 최대 체력으로 초기화할까요?",
            "보스 진행 초기화",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (result != MessageBoxResult.Yes)
        {
            return;
        }

        await _configurationGate.WaitAsync();
        try
        {
            await _batchProcessor.FlushAsync();
            ApplyOverlaySnapshot(_store.ResetBoss());
            StatusDetail = "보스 진행을 STAGE 1로 초기화했습니다.";
        }
        finally
        {
            _configurationGate.Release();
        }
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_shutdownComplete)
        {
            return;
        }

        e.Cancel = true;
        IsEnabled = false;
        _clockTimer.Stop();

        await _configurationGate.WaitAsync();
        try
        {
            PersistConnectionConfig();
            _batchProcessor.BatchApplied -= BatchProcessor_BatchApplied;
            _batchProcessor.ProcessingFailed -= BatchProcessor_ProcessingFailed;
            try
            {
                await _chatClient.DisposeAsync();
            }
            finally
            {
                try
                {
                    await _batchProcessor.DisposeAsync();
                }
                finally
                {
                    try
                    {
                        await _overlayServer.DisposeAsync();
                    }
                    finally
                    {
                        await _store.DisposeAsync();
                    }
                }
            }
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"종료 처리 오류: {exception}");
        }
        finally
        {
            _configurationGate.Release();
            _shutdownComplete = true;
            Close();
        }
    }

    private void UpdateDateText()
    {
        CurrentDateText = DateTime.Now.ToString("yyyy.MM.dd (ddd)", CultureInfo.GetCultureInfo("ko-KR"));
    }

    private static string EscapeCsv(string value)
    {
        var safe = value.Length > 0 && "=+-@".Contains(value[0]) ? "'" + value : value;
        return $"\"{safe.Replace("\"", "\"\"")}\"";
    }

    private static Brush MakeBrush(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        return true;
    }
}

public sealed record RankingRowViewModel(
    int Rank,
    string Nickname,
    int Count,
    double RelativeScore,
    Brush RankBrush)
{
    public string RankLabel => Rank.ToString("00");
    public string CountLabel => $"{Count:N0} 회";
}

public sealed record RecentChatViewModel(string Nickname, string Message, string Time);

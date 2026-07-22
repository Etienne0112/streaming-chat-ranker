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
    private readonly OverlayServer _overlayServer;
    private readonly DispatcherTimer _clockTimer;
    private bool _shutdownComplete;
    private bool _isConnecting;
    private string _channelInput = string.Empty;
    private bool _autoConnect = true;
    private string _statusText = "연결 중지";
    private string _statusDetail = "채널 주소를 입력하고 연결을 시작하세요.";
    private Brush _statusBrush = MutedBrush;
    private string _connectButtonText = "연결 시작";
    private string _overlayUrl = "준비 중...";
    private string _totalChats = "0";
    private string _participantCount = "0";
    private string _topNickname = "-";
    private string _topCountText = "채팅을 기다리는 중";
    private string _currentDateText = string.Empty;
    private Visibility _emptyRankingVisibility = Visibility.Visible;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = this;

        var dataDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ChzzkChatRanker");

        _store = new StatsStore(dataDirectory);
        _chatClient = new ChzzkChatClient();
        _overlayServer = new OverlayServer(_store.GetTodaySnapshot);
        _chatClient.StatusChanged += ChatClient_StatusChanged;
        _chatClient.ChatReceived += ChatClient_ChatReceived;

        var config = _store.GetConfig();
        _channelInput = config.ChannelInput;
        _autoConnect = config.AutoConnect;

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        _clockTimer.Tick += (_, _) =>
        {
            UpdateDateText();
            ApplySnapshot(_store.GetTodaySnapshot());
        };

        UpdateDateText();
        ApplySnapshot(_store.GetTodaySnapshot());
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

    public string CurrentDateText
    {
        get => _currentDateText;
        private set => SetField(ref _currentDateText, value);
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
        }
        catch (Exception exception)
        {
            OverlayUrl = "오버레이 시작 실패";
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
            _store.UpdateConfig(ChannelInput, AutoConnect);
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

        var snapshot = _store.Record(chat);
        Dispatcher.BeginInvoke(() =>
        {
            ApplySnapshot(snapshot);
            RecentChats.Insert(0, new RecentChatViewModel(
                chat.Nickname,
                chat.IsHidden ? "[블라인드 처리된 채팅]" : chat.Message,
                DateTime.Now.ToString("HH:mm")));

            while (RecentChats.Count > 12)
            {
                RecentChats.RemoveAt(RecentChats.Count - 1);
            }
        });
    }

    private void ApplySnapshot(DashboardSnapshot snapshot)
    {
        TotalChats = snapshot.TotalMessages.ToString("N0", CultureInfo.GetCultureInfo("ko-KR"));
        ParticipantCount = snapshot.ParticipantCount.ToString("N0", CultureInfo.GetCultureInfo("ko-KR"));

        var top = snapshot.Rankings.FirstOrDefault();
        TopNickname = top?.Nickname ?? "-";
        TopCountText = top is null ? "채팅을 기다리는 중" : $"{top.Count:N0}회 참여";
        EmptyRankingVisibility = snapshot.Rankings.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        RankingRows.Clear();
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

    private void CopyOverlayUrl_Click(object sender, RoutedEventArgs e)
    {
        if (!OverlayUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Clipboard.SetText(OverlayUrl);
        StatusDetail = "OBS 오버레이 주소를 클립보드에 복사했습니다.";
    }

    private void PreviewOverlay_Click(object sender, RoutedEventArgs e)
    {
        if (!OverlayUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Process.Start(new ProcessStartInfo(OverlayUrl) { UseShellExecute = true });
    }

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

    private void ResetToday_Click(object sender, RoutedEventArgs e)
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

        _store.ResetToday();
        RecentChats.Clear();
        ApplySnapshot(_store.GetTodaySnapshot());
        StatusDetail = "오늘의 채팅 집계를 초기화했습니다.";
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
        _store.UpdateConfig(ChannelInput, AutoConnect);

        try
        {
            await _chatClient.DisposeAsync();
            await _overlayServer.DisposeAsync();
            await _store.DisposeAsync();
        }
        finally
        {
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

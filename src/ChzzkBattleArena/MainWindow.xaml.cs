using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ChzzkBattleArena.Core;
using ChzzkBattleArena.Core.Models;
using ChzzkChatRanker.Core;
using ChzzkChatRanker.Core.Models;

namespace ChzzkBattleArena;

public partial class MainWindow : Window, INotifyPropertyChanged
{
    private const int BattleWatchdogGraceSeconds = 15;
    private static readonly TimeSpan BattleWatchdogRetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan BattleProgressFreshness = TimeSpan.FromSeconds(12);
    private static readonly Brush AccentBrush = MakeBrush("#6EF0B0");
    private static readonly Brush WaitingBrush = MakeBrush("#F8CA62");
    private static readonly Brush ErrorBrush = MakeBrush("#FF7186");
    private static readonly Brush MutedBrush = MakeBrush("#71808E");

    private readonly ArenaStore _store;
    private readonly ArenaAssetManager _assetManager;
    private readonly ArenaPreferencesStore _preferencesStore;
    private readonly ChzzkChatClient _chatClient;
    private readonly ArenaOverlayServer _overlayServer;
    private readonly DispatcherTimer _refreshTimer;
    private readonly object _overlayChatGate = new();
    private readonly object _battleResultGate = new();
    private readonly ArenaOverlayProgressTracker _overlayProgressTracker = new();
    private readonly List<ArenaOverlayChatEvent> _overlayChatEvents = [];
    private ArenaPreferences _preferences;
    private ArenaStateSnapshot? _lastSnapshot;
    private long _lastRevision = -1;
    private long _chatEventSequence;
    private string? _watchdogAttemptedBattleId;
    private string? _watchdogRetryBattleId;
    private DateTimeOffset _watchdogRetryAfter;
    private bool _isConnecting;
    private bool _shutdownComplete;
    private bool _capacityWarningShown;
    private string _channelInput = string.Empty;
    private bool _autoConnect = true;
    private string _connectionStatusText = "연결 중지";
    private string _connectButtonText = "연결 시작";
    private Brush _connectionBrush = MutedBrush;
    private string _statusDetail = "치지직 채널을 연결한 뒤 원하는 순간에 집계를 시작하세요.";
    private string _phaseText = "대기";
    private string _participantCountText = "0명";
    private string _winnerText = "-";
    private string _battleSummaryText = "새 집계를 기다리는 중";
    private string _teamCountText = "2";
    private string _overlayUrl = "준비 중...";
    private Visibility _emptyParticipantsVisibility = Visibility.Visible;

    public MainWindow()
        : this(null)
    {
    }

    internal MainWindow(string? dataDirectoryOverride)
    {
        InitializeComponent();
        var dataDirectory = dataDirectoryOverride ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ChzzkBattleArena");
        _store = new ArenaStore(dataDirectory);
        _assetManager = new ArenaAssetManager(Path.Combine(dataDirectory, "assets"));
        _preferencesStore = new ArenaPreferencesStore(dataDirectory);
        _preferences = _preferencesStore.Load();
        if (dataDirectoryOverride is not null)
        {
            _preferences.AutoConnect = false;
        }
        _channelInput = _preferences.ChannelInput;
        _autoConnect = _preferences.AutoConnect;
        _teamCountText = Math.Clamp(_preferences.TeamCount, 2, 32)
            .ToString(CultureInfo.InvariantCulture);

        _chatClient = new ChzzkChatClient();
        _chatClient.StatusChanged += ChatClient_StatusChanged;
        _chatClient.ChatReceived += ChatClient_ChatReceived;
        _overlayServer = new ArenaOverlayServer(
            GetOverlayState,
            HandleOverlayResult,
            HandleOverlayProgress,
            _assetManager.AssetDirectory);
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _refreshTimer.Tick += (_, _) => RefreshFromStore();
        DataContext = this;

        BattleModeCombo.SelectedIndex = _preferences.TeamMode ? 1 : 0;
        TeamCountBox.IsEnabled = _preferences.TeamMode;
    }

    public ObservableCollection<ParticipantRowViewModel> ParticipantRows { get; } = [];
    public ObservableCollection<string> ActivityRows { get; } = [];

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

    public string ConnectionStatusText
    {
        get => _connectionStatusText;
        private set => SetField(ref _connectionStatusText, value);
    }

    public string ConnectButtonText
    {
        get => _connectButtonText;
        private set => SetField(ref _connectButtonText, value);
    }

    public Brush ConnectionBrush
    {
        get => _connectionBrush;
        private set => SetField(ref _connectionBrush, value);
    }

    public string StatusDetail
    {
        get => _statusDetail;
        private set => SetField(ref _statusDetail, value);
    }

    public string PhaseText
    {
        get => _phaseText;
        private set => SetField(ref _phaseText, value);
    }

    public string ParticipantCountText
    {
        get => _participantCountText;
        private set => SetField(ref _participantCountText, value);
    }

    public string WinnerText
    {
        get => _winnerText;
        private set => SetField(ref _winnerText, value);
    }

    public string BattleSummaryText
    {
        get => _battleSummaryText;
        private set => SetField(ref _battleSummaryText, value);
    }

    public string TeamCountText
    {
        get => _teamCountText;
        set => SetField(ref _teamCountText, value);
    }

    public string OverlayUrl
    {
        get => _overlayUrl;
        private set => SetField(ref _overlayUrl, value);
    }

    public Visibility EmptyParticipantsVisibility
    {
        get => _emptyParticipantsVisibility;
        private set => SetField(ref _emptyParticipantsVisibility, value);
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            _overlayServer.Start();
            OverlayUrl = _overlayServer.OverlayUrl;
        }
        catch (Exception exception)
        {
            OverlayUrl = "오버레이 시작 실패";
            StatusDetail = exception.Message;
        }

        RefreshFromStore(force: true);
        _refreshTimer.Start();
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
            MessageBox.Show(this,
                "치지직 채널 주소 또는 32자리 채널 ID를 입력해 주세요.",
                "채널 주소 확인",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        _isConnecting = true;
        try
        {
            SavePreferences();
            await _chatClient.StartAsync(ChannelInput);
            ConnectButtonText = "연결 중지";
        }
        catch (Exception exception)
        {
            ConnectionStatusText = "연결 오류";
            ConnectionBrush = ErrorBrush;
            ConnectButtonText = "다시 연결";
            StatusDetail = exception.Message;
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
            ConnectionStatusText = status.ChannelName is { Length: > 0 }
                ? $"{status.ChannelName} · {status.Summary}"
                : status.Summary;
            StatusDetail = status.Detail;
            ConnectionBrush = status.State switch
            {
                ConnectionState.Connected => AccentBrush,
                ConnectionState.Connecting or ConnectionState.WaitingForLive or ConnectionState.Reconnecting =>
                    WaitingBrush,
                ConnectionState.Error => ErrorBrush,
                _ => MutedBrush
            };
            ConnectButtonText = status.State == ConnectionState.Stopped ? "연결 시작" : "연결 중지";
        });
    }

    private void ChatClient_ChatReceived(object? sender, ChatMessage chat)
    {
        if (chat.IsHidden ||
            string.Equals(chat.UserRoleCode, "streamer", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var outcome = _store.HandleChat(new ArenaChatInput(
            chat.UserIdHash,
            chat.Nickname,
            chat.Message,
            DateTimeOffset.Now));
        if (outcome.Disposition == ChatDisposition.UpdatedRunningParticipant)
        {
            AddOverlayChatEvent(chat.UserIdHash, chat.Message);
        }
        if (outcome.Disposition == ChatDisposition.RejectedCapacity)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_capacityWarningShown)
                {
                    return;
                }
                _capacityWarningShown = true;
                AddActivity(
                    $"참가자가 최대 {ArenaStore.MaximumBattleParticipants:N0}명에 도달해 신규 참가 접수를 마쳤습니다.");
                StatusDetail =
                    $"이번 전투는 최대 {ArenaStore.MaximumBattleParticipants:N0}명까지 참가합니다.";
            });
            return;
        }

        if (outcome.Disposition is ChatDisposition.AddedToRoster or
            ChatDisposition.UpdatedCollectedParticipant or
            ChatDisposition.UpdatedRunningParticipant)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (outcome.RosterChanged)
                {
                    AddActivity($"{chat.Nickname}님이 전투에 참가했습니다.");
                }
                RefreshFromStore();
            });
        }
    }

    private void StartCollection_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var collection = _store.StartCollection();
            ResetBattleWatchdog();
            _capacityWarningShown = false;
            ClearOverlayChats();
            AddActivity($"참가자 집계를 시작했습니다. · {collection.StartedAt:HH:mm:ss}");
            StatusDetail = "지금부터 집계를 종료할 때까지 채팅한 시청자가 참가합니다.";
            RefreshFromStore(force: true);
        }
        catch (InvalidOperationException exception)
        {
            ShowOperationError(exception.Message);
        }
    }

    private void StopCollection_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var collection = _store.StopCollection();
            AddActivity($"집계를 종료했습니다. · 참가자 {collection.Participants.Count:N0}명");
            StatusDetail = "전투 방식과 팀 수를 확인한 뒤 전투 시작을 누르세요.";
            RefreshFromStore(force: true);
        }
        catch (InvalidOperationException exception)
        {
            ShowOperationError(exception.Message);
        }
    }

    private void StartBattle_Click(object sender, RoutedEventArgs e)
    {
        var mode = GetSelectedMode();
        var snapshot = _store.GetSnapshot();
        var participantCount = snapshot.Session.Collection?.Participants.Count ?? 0;
        var teamCount = 0;
        if (mode == BattleMode.Teams &&
            (!int.TryParse(TeamCountText, NumberStyles.Integer, CultureInfo.InvariantCulture, out teamCount) ||
             teamCount < 2 ||
             teamCount > participantCount))
        {
            ShowOperationError($"팀 수는 2 이상, 참가자 수({participantCount:N0}명) 이하여야 합니다.");
            return;
        }

        try
        {
            ClearOverlayChats();
            var battle = _store.StartBattle(new BattleStartRequest(mode, teamCount));
            ResetBattleWatchdog();
            AddActivity(mode == BattleMode.Teams
                ? $"랜덤 {battle.TeamCount}팀 전투를 시작했습니다."
                : "Free For All 전투를 시작했습니다.");
            StatusDetail = "OBS 오버레이에서 전투가 진행 중입니다.";
            SavePreferences();
            RefreshFromStore(force: true);
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or ArgumentException)
        {
            ShowOperationError(exception.Message);
        }
    }

    private void AddTestParticipant_Click(object sender, RoutedEventArgs e)
    {
        var snapshot = _store.GetSnapshot();
        if (snapshot.Session.Phase != ArenaPhase.Collecting)
        {
            ShowOperationError("집계를 시작한 뒤 테스트 참가자를 추가할 수 있습니다.");
            return;
        }

        var number = snapshot.Session.Collection!.Participants.Count + 1;
        var userId = $"test-{Guid.NewGuid():N}";
        var outcome = _store.HandleChat(new ArenaChatInput(
            userId,
            $"테스트{number}",
            number % 2 == 0 ? "가보자고!" : "오늘은 내가 우승한다",
            DateTimeOffset.Now));
        if (outcome.Disposition == ChatDisposition.RejectedCapacity)
        {
            ShowOperationError(
                $"한 전투에는 최대 {ArenaStore.MaximumBattleParticipants:N0}명까지 참가할 수 있습니다.");
            return;
        }
        AddActivity($"테스트{number} 참가자를 추가했습니다.");
        RefreshFromStore(force: true);
    }

    private void ResetLobby_Click(object sender, RoutedEventArgs e)
    {
        var snapshot = _store.GetSnapshot();
        var allowRunning = snapshot.Session.Phase == ArenaPhase.Running;
        var targetBattleId = allowRunning
            ? snapshot.Session.Battle?.BattleId
            : null;
        var message = allowRunning
            ? "진행 중인 전투와 현재 참가자 명단을 모두 취소할까요?"
            : "현재 참가자 명단과 전투 상태를 초기화할까요?";
        if (MessageBox.Show(this, message, "로비 초기화",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            lock (_battleResultGate)
            {
                if (allowRunning)
                {
                    ValidateRunningResetTarget(_store.GetSnapshot(), targetBattleId);
                }

                _store.ResetSession(allowRunning);
                ResetBattleWatchdogUnsafe();
            }
            _capacityWarningShown = false;
            ClearOverlayChats();
            AddActivity("로비를 초기화했습니다.");
            RefreshFromStore(force: true);
        }
        catch (InvalidOperationException exception)
        {
            ShowOperationError(exception.Message);
        }
    }

    internal static void ValidateRunningResetTarget(
        ArenaStateSnapshot current,
        string? targetBattleId)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (string.IsNullOrWhiteSpace(targetBattleId) ||
            current.Session.Phase != ArenaPhase.Running ||
            current.Session.Battle is null ||
            current.Session.Battle.Completion is not null ||
            !string.Equals(
                current.Session.Battle.BattleId,
                targetBattleId,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "확인하는 동안 전투 결과가 이미 확정되어 보상을 보존했습니다. " +
                "종료 상태를 초기화하려면 로비 초기화를 다시 눌러 주세요.");
        }
    }

    private void BattleMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TeamCountBox is null)
        {
            return;
        }
        TeamCountBox.IsEnabled = GetSelectedMode() == BattleMode.Teams;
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
        if (OverlayUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            Process.Start(new ProcessStartInfo(OverlayUrl) { UseShellExecute = true });
        }
    }

    private void OpenSettings_Click(object sender, RoutedEventArgs e)
    {
        var snapshot = _store.GetSnapshot();
        if (snapshot.Session.Phase == ArenaPhase.Running)
        {
            ShowOperationError("진행 중인 전투가 끝난 뒤 설정을 바꿀 수 있습니다.");
            return;
        }

        try
        {
            var dialog = new SettingsWindow(snapshot.Config, snapshot.Profiles, _assetManager)
            {
                Owner = this
            };
            if (dialog.ShowDialog() != true || dialog.ResultConfig is null)
            {
                return;
            }

            _store.SaveConfig(dialog.ResultConfig);
            foreach (var change in dialog.EquipmentChanges)
            {
                if (change.Reward is null)
                {
                    _store.RemoveEquipment(change.UserId, change.Slot);
                    continue;
                }

                _store.SetEquipment(new EquipmentAdminEdit(
                    change.UserId,
                    change.Slot,
                    change.Reward.Id,
                    change.Reward.DisplayName,
                    change.Reward.ImageFile));
            }

            AddActivity("전투·이미지·보상 설정을 저장했습니다.");
            StatusDetail = "새 설정은 다음 전투부터 적용됩니다.";
            RefreshFromStore(force: true);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException or KeyNotFoundException)
        {
            ShowOperationError($"설정을 저장하지 못했습니다: {exception.Message}");
        }
    }

    private object GetOverlayState()
    {
        var state = _store.GetSnapshot();
        var battle = state.Session.Battle;
        var config = battle?.Config ?? state.Config;
        var phase = state.Session.Phase switch
        {
            ArenaPhase.Collecting => "collecting",
            ArenaPhase.Ready => "ready",
            ArenaPhase.Running => "running",
            ArenaPhase.Completed => "finished",
            _ => "idle"
        };
        var participants = battle is not null
            ? battle.Fighters.Select(fighter => new
            {
                id = fighter.UserId,
                nickname = fighter.Nickname,
                team = fighter.TeamId ?? string.Empty,
                teamColor = fighter.TeamColor,
                lastChat = fighter.LastChat,
                maxHealth = fighter.MaximumHealth,
                health = fighter.CurrentHealth,
                spawnX = fighter.SpawnX,
                spawnY = fighter.SpawnY,
                initialDirection = fighter.InitialDirection,
                equipment = fighter.Equipment.Values.Select(item => new
                {
                    slot = item.Slot.ToString().ToLowerInvariant(),
                    name = item.DisplayName,
                    imageUrl = _overlayServer.ToAssetUrl(item.ImageFile)
                }).ToArray()
            }).Cast<object>().ToArray()
            : (state.Session.Collection?.Participants ?? [])
                .Select(participant => new
                {
                    id = participant.UserId,
                    nickname = participant.Nickname,
                    team = string.Empty,
                    teamColor = string.Empty,
                    lastChat = participant.LastChat,
                    maxHealth = config.Avatar.MaximumHealth,
                    health = config.Avatar.MaximumHealth,
                    spawnX = 0d,
                    spawnY = 0d,
                    initialDirection = 1,
                    equipment = Array.Empty<object>()
                }).Cast<object>().ToArray();

        var floatingPlatforms = config.Platforms.Where(platform => !platform.IsGround).ToArray();
        ArenaOverlayChatEvent[] chatEvents;
        lock (_overlayChatGate)
        {
            chatEvents = [.. _overlayChatEvents];
        }

        return new
        {
            revision = state.Revision,
            phase,
            battleId = battle?.BattleId ?? string.Empty,
            mode = battle?.Mode == BattleMode.Teams ? "teams" : "ffa",
            teamCount = battle?.TeamCount ?? 0,
            seed = battle?.Seed ?? 1,
            reserve = new
            {
                x = config.Layout.ReservedArea.X,
                y = config.Layout.ReservedArea.Y,
                width = config.Layout.ReservedArea.Width,
                height = config.Layout.ReservedArea.Height
            },
            config = new
            {
                canvasWidth = config.Layout.Width,
                canvasHeight = config.Layout.Height,
                maxHealth = config.Avatar.MaximumHealth,
                damageMin = config.Physics.MinimumCollisionDamage,
                damageMax = config.Physics.MaximumCollisionDamage,
                moveSpeed = config.Physics.MaximumHorizontalSpeed,
                minMoveSpeed = config.Physics.MinimumHorizontalSpeed,
                gravity = config.Physics.Gravity,
                fighterWidth = config.Avatar.Width,
                fighterHeight = config.Avatar.Height,
                platformCount = floatingPlatforms.Length,
                platformWidth = floatingPlatforms.FirstOrDefault()?.Width ?? 280,
                platformHeight = floatingPlatforms.FirstOrDefault()?.Height ?? 32,
                chatMaxLength = config.Avatar.MaximumChatCharacters,
                chatDisplayMilliseconds = config.Avatar.ChatDisplayMilliseconds,
                collisionCooldownMilliseconds = config.Physics.CollisionCooldownMilliseconds,
                maximumBattleSeconds = config.Physics.MaximumBattleSeconds,
                avatarUrl = _overlayServer.ToAssetUrl(config.Assets.AvatarBaseImageFile),
                tileUrl = _overlayServer.ToAssetUrl(config.Assets.TileImageFile),
                backgroundUrl = _overlayServer.ToAssetUrl(config.Assets.BackgroundImageFile),
                platforms = config.Platforms.Select(platform => new
                {
                    x = platform.X,
                    y = platform.Y,
                    width = platform.Width,
                    height = platform.Height,
                    isGround = platform.IsGround,
                    tileUrl = _overlayServer.ToAssetUrl(
                        string.IsNullOrWhiteSpace(platform.TileImageFile)
                            ? config.Assets.TileImageFile
                            : platform.TileImageFile)
                }).ToArray()
            },
            participants,
            teams = battle?.Teams.Select(team => new
            {
                id = team.TeamId,
                name = team.DisplayName,
                color = team.Color,
                memberUserIds = team.MemberUserIds
            }).ToArray() ?? [],
            chatEvents,
            startedAt = battle?.StartedAt,
            resultSubmitted = battle?.Completion is not null
        };
    }

    private object HandleOverlayResult(JsonElement payload)
    {
        BattleCompletionSnapshot completion;
        lock (_battleResultGate)
        {
            completion = _store.SubmitResult(ParseOverlayResult(payload));
            ResetBattleWatchdogUnsafe();
        }

        if (!completion.IsIdempotent)
        {
            Dispatcher.BeginInvoke(() =>
            {
                var winnerLabel = DescribeWinner(_store.GetSnapshot(), completion);
                AddActivity($"{winnerLabel} 승리 · 보상 {completion.RewardGrants.Count:N0}명");
                StatusDetail = "전투가 끝났습니다. 다시 집계를 시작할 수 있습니다.";
                RefreshFromStore(force: true);
            });
        }

        return new
        {
            ok = true,
            idempotent = completion.IsIdempotent,
            rewardCount = completion.RewardGrants.Count
        };
    }

    private object HandleOverlayProgress(JsonElement payload)
    {
        var progress = ArenaOverlayProgress.Parse(payload);
        ArenaOverlayProgressReceipt receipt;
        lock (_battleResultGate)
        {
            var snapshot = _store.GetSnapshot();
            var battle = snapshot.Session.Battle;
            if (snapshot.Session.Phase != ArenaPhase.Running ||
                battle is null ||
                battle.Completion is not null)
            {
                throw new InvalidOperationException("현재 진행 중인 전투가 없습니다.");
            }

            receipt = _overlayProgressTracker.Accept(
                progress,
                battle.BattleId,
                DateTimeOffset.UtcNow);
            if (receipt.Advanced &&
                string.Equals(
                    _watchdogRetryBattleId,
                    receipt.BattleId,
                    StringComparison.Ordinal))
            {
                _watchdogRetryBattleId = null;
                _watchdogRetryAfter = default;
            }
        }

        return new
        {
            ok = true,
            advanced = receipt.Advanced,
            battleId = receipt.BattleId,
            tick = receipt.Tick
        };
    }

    internal static BattleResultSubmission ParseOverlayResult(JsonElement payload)
    {
        var battleId = GetJsonString(payload, "battleId") ?? string.Empty;
        var winningTeamId =
            GetJsonString(payload, "winningTeamId") ??
            GetJsonString(payload, "winnerTeam");
        var winnerUserId = winningTeamId is null
            ? GetJsonString(payload, "winnerUserId") ??
              GetFirstJsonString(payload, "winnerUserIds")
            : null;
        return new BattleResultSubmission(battleId, winnerUserId, winningTeamId);
    }

    private void RefreshFromStore(bool force = false)
    {
        try
        {
            _store.FlushIfDue();
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"아레나 지연 저장 오류: {exception}");
        }

        var snapshot = _store.GetSnapshot();
        if (TryCompleteTimedOutBattle(snapshot))
        {
            snapshot = _store.GetSnapshot();
            force = true;
        }

        if (!force && snapshot.Revision == _lastRevision)
        {
            return;
        }

        _lastRevision = snapshot.Revision;
        _lastSnapshot = snapshot;
        PhaseText = snapshot.Session.Phase switch
        {
            ArenaPhase.Collecting => "집계 중",
            ArenaPhase.Ready => "전투 준비",
            ArenaPhase.Running => "전투 중",
            ArenaPhase.Completed => "전투 종료",
            _ => "대기"
        };

        var battle = snapshot.Session.Battle;
        var collection = snapshot.Session.Collection;
        var count = battle?.Fighters.Count ?? collection?.Participants.Count ?? 0;
        ParticipantCountText = $"{count:N0}명";
        EmptyParticipantsVisibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        BattleSummaryText = battle is not null
            ? battle.Mode == BattleMode.Teams
                ? $"{battle.TeamCount}팀 · SEED {battle.Seed}"
                : $"FFA · SEED {battle.Seed}"
            : snapshot.Session.Phase == ArenaPhase.Collecting
                ? "채팅으로 참가 접수 중"
                : snapshot.Session.Phase == ArenaPhase.Ready
                    ? "집계 완료"
                    : "새 집계를 기다리는 중";
        WinnerText = battle?.Completion is null
            ? "-"
            : DescribeWinner(snapshot, battle.Completion);

        ParticipantRows.Clear();
        if (battle is not null)
        {
            var teamNames = battle.Teams.ToDictionary(team => team.TeamId, team => team.DisplayName);
            var index = 1;
            foreach (var fighter in battle.Fighters)
            {
                var teamText = fighter.TeamId is not null &&
                               teamNames.TryGetValue(fighter.TeamId, out var teamName)
                    ? teamName
                    : "개인전";
                ParticipantRows.Add(new ParticipantRowViewModel(
                    index++,
                    fighter.Nickname,
                    teamText,
                    fighter.LastChat,
                    fighter.Equipment.Count == 0 ? "기본 장비" : $"장비 {fighter.Equipment.Count}",
                    MakeSafeBrush(fighter.TeamColor)));
            }
        }
        else if (collection is not null)
        {
            var index = 1;
            foreach (var participant in collection.Participants)
            {
                var profile = snapshot.Profiles.FirstOrDefault(
                    profile => string.Equals(profile.UserId, participant.UserId, StringComparison.Ordinal));
                ParticipantRows.Add(new ParticipantRowViewModel(
                    index++,
                    participant.Nickname,
                    "배정 전",
                    participant.LastChat,
                    profile is null || profile.Equipment.Count == 0
                        ? "기본 장비"
                        : $"장비 {profile.Equipment.Count}",
                    MutedBrush));
            }
        }

        ApplyButtonStates(snapshot.Session.Phase, count);
    }

    private bool TryCompleteTimedOutBattle(ArenaStateSnapshot snapshot)
    {
        var battle = snapshot.Session.Battle;
        if (snapshot.Session.Phase != ArenaPhase.Running ||
            battle is null ||
            battle.Completion is not null)
        {
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        var deadline = battle.StartedAt
            .AddSeconds(battle.Config.Physics.MaximumBattleSeconds)
            .AddSeconds(BattleWatchdogGraceSeconds);
        if (now < deadline)
        {
            return false;
        }

        lock (_battleResultGate)
        {
            if (_overlayProgressTracker.HasAdvancedRecently(
                    battle.BattleId,
                    now,
                    BattleProgressFreshness))
            {
                return false;
            }

            if (string.Equals(
                    _watchdogAttemptedBattleId,
                    battle.BattleId,
                    StringComparison.Ordinal) ||
                string.Equals(
                    _watchdogRetryBattleId,
                    battle.BattleId,
                    StringComparison.Ordinal) &&
                now < _watchdogRetryAfter)
            {
                return false;
            }

            var current = _store.GetSnapshot();
            var currentBattle = current.Session.Battle;
            if (current.Session.Phase != ArenaPhase.Running ||
                currentBattle is null ||
                !string.Equals(currentBattle.BattleId, battle.BattleId, StringComparison.Ordinal))
            {
                return current.Revision != snapshot.Revision;
            }

            _watchdogAttemptedBattleId = battle.BattleId;
            try
            {
                var completion = _store.SubmitResult(BuildWatchdogSubmission(currentBattle));
                if (!completion.IsIdempotent)
                {
                    var completedSnapshot = _store.GetSnapshot();
                    var winnerLabel = DescribeWinner(completedSnapshot, completion);
                    AddActivity(
                        $"OBS 결과 대기 시간이 지나 {winnerLabel} 승리로 자동 확정했습니다. · " +
                        $"보상 {completion.RewardGrants.Count:N0}명");
                    StatusDetail =
                        "OBS 결과가 도착하지 않아 제한 시간 이후 전투 결과를 자동 확정했습니다.";
                }
                return true;
            }
            catch (InvalidOperationException)
            {
                var latest = _store.GetSnapshot();
                if (latest.Session.Phase != ArenaPhase.Running ||
                    !string.Equals(
                        latest.Session.Battle?.BattleId,
                        battle.BattleId,
                        StringComparison.Ordinal))
                {
                    return latest.Revision != snapshot.Revision;
                }

                ScheduleBattleWatchdogRetry(battle.BattleId, now);
                StatusDetail = "전투 자동 종료를 다시 시도하는 중입니다.";
                return false;
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                ScheduleBattleWatchdogRetry(battle.BattleId, now);
                StatusDetail = $"전투 자동 종료를 저장하지 못해 다시 시도합니다: {exception.Message}";
                return false;
            }
        }
    }

    internal static BattleResultSubmission BuildWatchdogSubmission(BattleSnapshot battle)
    {
        ArgumentNullException.ThrowIfNull(battle);
        if (battle.Mode == BattleMode.Teams)
        {
            var winningTeamId = SelectStableWinnerId(
                battle.Seed,
                battle.Teams.Select(team => team.TeamId));
            return new BattleResultSubmission(battle.BattleId, WinningTeamId: winningTeamId);
        }

        var winnerUserId = SelectStableWinnerId(
            battle.Seed,
            battle.Fighters.Select(fighter => fighter.UserId));
        return new BattleResultSubmission(battle.BattleId, WinnerUserId: winnerUserId);
    }

    private static string SelectStableWinnerId(int seed, IEnumerable<string> candidateIds)
    {
        var winnerId = candidateIds
            .Where(candidateId => !string.IsNullOrWhiteSpace(candidateId))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(candidateId => StableWinnerHash(seed, candidateId))
            .ThenBy(candidateId => candidateId, StringComparer.Ordinal)
            .FirstOrDefault();
        return winnerId ??
               throw new InvalidOperationException("자동 종료할 전투에 승자 후보가 없습니다.");
    }

    private static ulong StableWinnerHash(int seed, string candidateId)
    {
        const ulong offsetBasis = 14695981039346656037;
        const ulong prime = 1099511628211;
        var hash = offsetBasis;
        foreach (var value in Encoding.UTF8.GetBytes(
                     seed.ToString(CultureInfo.InvariantCulture) + ":" + candidateId))
        {
            hash ^= value;
            hash = unchecked(hash * prime);
        }
        return hash;
    }

    private void ScheduleBattleWatchdogRetry(string battleId, DateTimeOffset now)
    {
        _watchdogAttemptedBattleId = null;
        _watchdogRetryBattleId = battleId;
        _watchdogRetryAfter = now.Add(BattleWatchdogRetryDelay);
    }

    private void ResetBattleWatchdog()
    {
        lock (_battleResultGate)
        {
            ResetBattleWatchdogUnsafe();
        }
    }

    private void ResetBattleWatchdogUnsafe()
    {
        _watchdogAttemptedBattleId = null;
        _watchdogRetryBattleId = null;
        _watchdogRetryAfter = default;
        _overlayProgressTracker.Reset();
    }

    private void ApplyButtonStates(ArenaPhase phase, int participantCount)
    {
        StartCollectionButton.IsEnabled = phase is ArenaPhase.Idle or ArenaPhase.Completed;
        StopCollectionButton.IsEnabled = phase == ArenaPhase.Collecting;
        StartBattleButton.IsEnabled = phase == ArenaPhase.Ready && participantCount > 0;
    }

    private void AddOverlayChatEvent(string userId, string text)
    {
        lock (_overlayChatGate)
        {
            _overlayChatEvents.Add(new ArenaOverlayChatEvent(
                ++_chatEventSequence,
                userId,
                text));
            if (_overlayChatEvents.Count > 200)
            {
                _overlayChatEvents.RemoveRange(0, _overlayChatEvents.Count - 200);
            }
        }
    }

    private void ClearOverlayChats()
    {
        lock (_overlayChatGate)
        {
            _overlayChatEvents.Clear();
        }
    }

    private void AddActivity(string text)
    {
        ActivityRows.Insert(0, $"{DateTime.Now:HH:mm:ss} · {text}");
        while (ActivityRows.Count > 50)
        {
            ActivityRows.RemoveAt(ActivityRows.Count - 1);
        }
    }

    private void SavePreferences()
    {
        _preferences = new ArenaPreferences
        {
            ChannelInput = ChannelInput.Trim(),
            AutoConnect = AutoConnect,
            TeamMode = GetSelectedMode() == BattleMode.Teams,
            TeamCount = int.TryParse(TeamCountText, out var count) ? Math.Clamp(count, 2, 32) : 2
        };
        _preferencesStore.Save(_preferences);
    }

    private BattleMode GetSelectedMode() =>
        BattleModeCombo.SelectedItem is ComboBoxItem { Tag: string tag } &&
        string.Equals(tag, "teams", StringComparison.Ordinal)
            ? BattleMode.Teams
            : BattleMode.FreeForAll;

    private static string DescribeWinner(
        ArenaStateSnapshot snapshot,
        BattleCompletionSnapshot completion)
    {
        var battle = snapshot.Session.Battle;
        if (completion.Mode == BattleMode.Teams)
        {
            return battle?.Teams.FirstOrDefault(team =>
                       string.Equals(team.TeamId, completion.WinningTeamId, StringComparison.Ordinal))
                       ?.DisplayName
                   ?? completion.WinningTeamId
                   ?? "승리 팀";
        }

        return battle?.Fighters.FirstOrDefault(fighter =>
                   string.Equals(fighter.UserId, completion.WinnerUserId, StringComparison.Ordinal))
                   ?.Nickname
               ?? completion.WinnerUserId
               ?? "승리자";
    }

    private static string? GetJsonString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var property) &&
        property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static string? GetFirstJsonString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var property) ||
            property.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        foreach (var item in property.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                return item.GetString();
            }
        }
        return null;
    }

    private void ShowOperationError(string message)
    {
        StatusDetail = message;
        MessageBox.Show(this, message, "아레나 운영", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_shutdownComplete)
        {
            return;
        }

        e.Cancel = true;
        IsEnabled = false;
        _refreshTimer.Stop();
        try
        {
            SavePreferences();
            await _chatClient.DisposeAsync();
            await _overlayServer.DisposeAsync();
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"아레나 종료 처리 오류: {exception}");
        }
        finally
        {
            try
            {
                _store.Flush();
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine($"아레나 종료 저장 오류: {exception}");
            }

            _shutdownComplete = true;
            Close();
        }
    }

    private static Brush MakeSafeBrush(string color)
    {
        try
        {
            return string.IsNullOrWhiteSpace(color) ? AccentBrush : MakeBrush(color);
        }
        catch (Exception exception) when (
            exception is FormatException or NotSupportedException)
        {
            return AccentBrush;
        }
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

public sealed record ParticipantRowViewModel(
    int Index,
    string Nickname,
    string TeamText,
    string LastChat,
    string EquipmentText,
    Brush TeamBrush);

public sealed record ArenaOverlayChatEvent(long Id, string UserId, string Text);

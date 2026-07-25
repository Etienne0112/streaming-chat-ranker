using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using ChzzkChatRanker.Core;
using ChzzkChatRanker.Core.Models;
using Microsoft.Win32;

namespace ChzzkChatRanker;

public partial class BossSettingsWindow : Window, INotifyPropertyChanged
{
    private readonly BossAssetManager _assetManager;
    private readonly string _channelInput;
    private readonly bool _autoConnect;
    private BossStageEditor? _selectedStage;
    private bool _rankingEnabled;
    private bool _bossEnabled;
    private bool _spamProtectionEnabled;
    private string _spamCooldownSecondsText;
    private string _batchUpdateSecondsText;
    private string _hitAnimationMillisecondsText;
    private string _nextStageDelaySecondsText;

    public BossSettingsWindow(AppConfig config, string bossAssetDirectory)
    {
        InitializeComponent();
        _assetManager = new BossAssetManager(bossAssetDirectory);
        _channelInput = config.ChannelInput;
        _autoConnect = config.AutoConnect;
        _rankingEnabled = config.RankingEnabled;
        _bossEnabled = config.BossEnabled;
        _spamProtectionEnabled = config.SpamProtectionEnabled;
        _spamCooldownSecondsText = config.SpamCooldownSeconds.ToString("0.##", CultureInfo.InvariantCulture);
        _batchUpdateSecondsText = config.BatchUpdateSeconds.ToString("0.##", CultureInfo.InvariantCulture);
        _hitAnimationMillisecondsText = config.HitAnimationMilliseconds.ToString(CultureInfo.InvariantCulture);
        _nextStageDelaySecondsText = config.NextStageDelaySeconds.ToString("0.##", CultureInfo.InvariantCulture);

        foreach (var stage in config.BossStages)
        {
            Stages.Add(new BossStageEditor(stage, _assetManager));
        }

        SelectedStage = Stages.FirstOrDefault();
        RefreshStageNumbers();
        DataContext = this;
    }

    public ObservableCollection<BossStageEditor> Stages { get; } = new();
    public AppConfig? ResultConfig { get; private set; }

    public BossStageEditor? SelectedStage
    {
        get => _selectedStage;
        set => SetField(ref _selectedStage, value);
    }

    public bool RankingEnabled
    {
        get => _rankingEnabled;
        set => SetField(ref _rankingEnabled, value);
    }

    public bool BossEnabled
    {
        get => _bossEnabled;
        set => SetField(ref _bossEnabled, value);
    }

    public bool SpamProtectionEnabled
    {
        get => _spamProtectionEnabled;
        set => SetField(ref _spamProtectionEnabled, value);
    }

    public string SpamCooldownSecondsText
    {
        get => _spamCooldownSecondsText;
        set => SetField(ref _spamCooldownSecondsText, value);
    }

    public string BatchUpdateSecondsText
    {
        get => _batchUpdateSecondsText;
        set => SetField(ref _batchUpdateSecondsText, value);
    }

    public string HitAnimationMillisecondsText
    {
        get => _hitAnimationMillisecondsText;
        set => SetField(ref _hitAnimationMillisecondsText, value);
    }

    public string NextStageDelaySecondsText
    {
        get => _nextStageDelaySecondsText;
        set => SetField(ref _nextStageDelaySecondsText, value);
    }

    private void AddStage_Click(object sender, RoutedEventArgs e)
    {
        if (Stages.Count >= 50)
        {
            MessageBox.Show(this, "보스 스테이지는 최대 50개까지 만들 수 있습니다.", "스테이지 추가",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var stage = new BossStageEditor(new BossStageConfig
        {
            Name = $"새 보스 {Stages.Count + 1}",
            Icon = "👾",
            MaxHealth = 100,
            DamagePerChat = 5
        }, _assetManager);
        Stages.Add(stage);
        SelectedStage = stage;
        RefreshStageNumbers();
    }

    private void DuplicateStage_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedStage is null || Stages.Count >= 50)
        {
            return;
        }

        var duplicate = SelectedStage.Duplicate(_assetManager);
        duplicate.Name += " 복사본";
        var index = Stages.IndexOf(SelectedStage) + 1;
        Stages.Insert(index, duplicate);
        SelectedStage = duplicate;
        RefreshStageNumbers();
    }

    private void DeleteStage_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedStage is null || Stages.Count <= 1)
        {
            MessageBox.Show(this, "보스전에는 최소 한 개의 스테이지가 필요합니다.", "스테이지 삭제",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var index = Stages.IndexOf(SelectedStage);
        Stages.Remove(SelectedStage);
        SelectedStage = Stages[Math.Clamp(index, 0, Stages.Count - 1)];
        RefreshStageNumbers();
    }

    private void MoveStageUp_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedStage is null)
        {
            return;
        }

        var index = Stages.IndexOf(SelectedStage);
        if (index > 0)
        {
            Stages.Move(index, index - 1);
            RefreshStageNumbers();
        }
    }

    private void MoveStageDown_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedStage is null)
        {
            return;
        }

        var index = Stages.IndexOf(SelectedStage);
        if (index >= 0 && index < Stages.Count - 1)
        {
            Stages.Move(index, index + 1);
            RefreshStageNumbers();
        }
    }

    private void BrowseIdle_Click(object sender, RoutedEventArgs e) => BrowseImage("idle");
    private void BrowseHit_Click(object sender, RoutedEventArgs e) => BrowseImage("hit");
    private void BrowseDefeated_Click(object sender, RoutedEventArgs e) => BrowseImage("defeated");
    private void ClearIdle_Click(object sender, RoutedEventArgs e) => SelectedStage?.ClearImage("idle");
    private void ClearHit_Click(object sender, RoutedEventArgs e) => SelectedStage?.ClearImage("hit");
    private void ClearDefeated_Click(object sender, RoutedEventArgs e) => SelectedStage?.ClearImage("defeated");

    private void BrowseImage(string kind)
    {
        if (SelectedStage is null)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "보스 이미지 선택",
            Filter = "이미지 파일|*.png;*.jpg;*.jpeg;*.gif;*.webp|모든 파일|*.*",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) == true)
        {
            try
            {
                _assetManager.Validate(dialog.FileName);
                SelectedStage.SetPendingImage(kind, dialog.FileName);
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                MessageBox.Show(this, exception.Message, "이미지 확인",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    private void RestoreDefaults_Click(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(this,
            "편집 중인 스테이지 목록을 기본 보스 3종으로 바꿀까요?",
            "기본 보스 복원", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        Stages.Clear();
        foreach (var stage in BossStageConfig.CreateDefaults())
        {
            Stages.Add(new BossStageEditor(stage, _assetManager));
        }

        SelectedStage = Stages[0];
        RefreshStageNumbers();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!TryBuildConfig(out var config, out var error))
        {
            MessageBox.Show(this, error, "설정 확인", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        ResultConfig = config;
        DialogResult = true;
    }

    private bool TryBuildConfig(out AppConfig config, out string error)
    {
        config = new AppConfig();
        error = string.Empty;

        if (!TryParseDouble(BatchUpdateSecondsText, 1, 60, out var updateSeconds))
        {
            error = "공통 업데이트 주기는 1~60초 사이의 숫자로 입력해 주세요.";
            return false;
        }

        if (!TryParseDouble(SpamCooldownSecondsText, 0, 300, out var cooldownSeconds))
        {
            error = "채팅 쿨타임은 0~300초 사이의 숫자로 입력해 주세요.";
            return false;
        }

        if (!int.TryParse(HitAnimationMillisecondsText, NumberStyles.Integer, CultureInfo.InvariantCulture,
                out var hitMilliseconds) || hitMilliseconds is < 100 or > 5_000)
        {
            error = "피격 이미지 표시 시간은 100~5000ms 사이의 정수로 입력해 주세요.";
            return false;
        }

        if (!TryParseDouble(NextStageDelaySecondsText, 1, 120, out var nextStageSeconds))
        {
            error = "다음 스테이지 대기 시간은 1~120초 사이의 숫자로 입력해 주세요.";
            return false;
        }

        if (Stages.Count is < 1 or > 50)
        {
            error = "보스 스테이지는 1~50개까지 만들 수 있습니다.";
            return false;
        }

        foreach (var editor in Stages)
        {
            if (!editor.TryValidate(out error))
            {
                SelectedStage = editor;
                SettingsTabs.SelectedIndex = 1;
                return false;
            }
        }

        var stageConfigs = new List<BossStageConfig>();
        var importedFiles = new List<string>();
        try
        {
            foreach (var editor in Stages)
            {
                SelectedStage = editor;
                stageConfigs.Add(editor.ToConfig(importedFiles));
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            foreach (var fileName in importedFiles)
            {
                try
                {
                    _assetManager.DeleteImported(fileName);
                }
                catch (Exception cleanupException) when (
                    cleanupException is IOException or UnauthorizedAccessException)
                {
                    // A copied image left behind is harmless and can be replaced on the next save.
                }
            }

            error = exception.Message;
            return false;
        }

        config = new AppConfig
        {
            ChannelInput = _channelInput,
            AutoConnect = _autoConnect,
            RankingEnabled = RankingEnabled,
            BossEnabled = BossEnabled,
            SpamProtectionEnabled = SpamProtectionEnabled,
            SpamCooldownSeconds = cooldownSeconds,
            BatchUpdateSeconds = updateSeconds,
            HitAnimationMilliseconds = hitMilliseconds,
            NextStageDelaySeconds = nextStageSeconds,
            BossStages = stageConfigs
        };
        return true;
    }

    private void RefreshStageNumbers()
    {
        for (var index = 0; index < Stages.Count; index++)
        {
            Stages[index].StageIndex = index + 1;
        }
    }

    private static bool TryParseDouble(string text, double minimum, double maximum, out double value)
    {
        var normalized = text.Trim().Replace(',', '.');
        return double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
               double.IsFinite(value) &&
               value >= minimum &&
               value <= maximum;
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

public sealed class BossStageEditor : INotifyPropertyChanged
{
    private readonly BossAssetManager _assetManager;
    private int _stageIndex;
    private string _name;
    private string _icon;
    private string _maxHealthText;
    private string _damagePerChatText;
    private string _idleImageFile;
    private string _hitImageFile;
    private string _defeatedImageFile;
    private string? _pendingIdle;
    private string? _pendingHit;
    private string? _pendingDefeated;

    public BossStageEditor(BossStageConfig config, BossAssetManager assetManager)
    {
        _assetManager = assetManager;
        Id = config.Id;
        _name = config.Name;
        _icon = config.Icon;
        _maxHealthText = config.MaxHealth.ToString(CultureInfo.InvariantCulture);
        _damagePerChatText = config.DamagePerChat.ToString(CultureInfo.InvariantCulture);
        _idleImageFile = config.IdleImageFile;
        _hitImageFile = config.HitImageFile;
        _defeatedImageFile = config.DefeatedImageFile;
    }

    public string Id { get; private set; }

    public int StageIndex
    {
        get => _stageIndex;
        set
        {
            if (SetField(ref _stageIndex, value))
            {
                Notify(nameof(DisplayLabel));
            }
        }
    }

    public string Name
    {
        get => _name;
        set
        {
            if (SetField(ref _name, value))
            {
                Notify(nameof(DisplayLabel));
            }
        }
    }

    public string Icon
    {
        get => _icon;
        set => SetField(ref _icon, value);
    }

    public string MaxHealthText
    {
        get => _maxHealthText;
        set
        {
            if (SetField(ref _maxHealthText, value))
            {
                Notify(nameof(StatLabel));
            }
        }
    }

    public string DamagePerChatText
    {
        get => _damagePerChatText;
        set
        {
            if (SetField(ref _damagePerChatText, value))
            {
                Notify(nameof(StatLabel));
            }
        }
    }

    public string DisplayLabel => $"STAGE {StageIndex} · {Name}";
    public string StatLabel => $"HP {MaxHealthText} · 채팅당 {DamagePerChatText}";
    public string IdleDisplay => DisplayImage(_pendingIdle, _idleImageFile);
    public string HitDisplay => DisplayImage(_pendingHit, _hitImageFile);
    public string DefeatedDisplay => DisplayImage(_pendingDefeated, _defeatedImageFile);
    public string IdlePreviewPath => PreviewPath(_pendingIdle, _idleImageFile);
    public string HitPreviewPath => PreviewPath(_pendingHit, _hitImageFile);
    public string DefeatedPreviewPath => PreviewPath(_pendingDefeated, _defeatedImageFile);

    public void SetPendingImage(string kind, string path)
    {
        switch (kind)
        {
            case "idle":
                _pendingIdle = path;
                Notify(nameof(IdleDisplay));
                Notify(nameof(IdlePreviewPath));
                break;
            case "hit":
                _pendingHit = path;
                Notify(nameof(HitDisplay));
                Notify(nameof(HitPreviewPath));
                break;
            case "defeated":
                _pendingDefeated = path;
                Notify(nameof(DefeatedDisplay));
                Notify(nameof(DefeatedPreviewPath));
                break;
        }
    }

    public void ClearImage(string kind)
    {
        switch (kind)
        {
            case "idle":
                _pendingIdle = null;
                _idleImageFile = string.Empty;
                Notify(nameof(IdleDisplay));
                Notify(nameof(IdlePreviewPath));
                break;
            case "hit":
                _pendingHit = null;
                _hitImageFile = string.Empty;
                Notify(nameof(HitDisplay));
                Notify(nameof(HitPreviewPath));
                break;
            case "defeated":
                _pendingDefeated = null;
                _defeatedImageFile = string.Empty;
                Notify(nameof(DefeatedDisplay));
                Notify(nameof(DefeatedPreviewPath));
                break;
        }
    }

    public bool TryValidate(out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(Name) || Name.Trim().Length > 40)
        {
            error = $"STAGE {StageIndex} 보스 이름은 1~40자로 입력해 주세요.";
            return false;
        }

        if (!int.TryParse(MaxHealthText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var hp) ||
            hp is < 1 or > 10_000_000)
        {
            error = $"STAGE {StageIndex} 최대 체력은 1~10,000,000 사이의 정수로 입력해 주세요.";
            return false;
        }

        if (!int.TryParse(DamagePerChatText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var damage) ||
            damage is < 1 or > 1_000_000)
        {
            error = $"STAGE {StageIndex} 피해량은 1~1,000,000 사이의 정수로 입력해 주세요.";
            return false;
        }

        foreach (var path in new[] { _pendingIdle, _pendingHit, _pendingDefeated }.Where(path => path is not null))
        {
            if (!File.Exists(path))
            {
                error = $"STAGE {StageIndex}에서 선택한 이미지 파일을 찾을 수 없습니다.";
                return false;
            }
        }

        return true;
    }

    public BossStageConfig ToConfig(ICollection<string>? importedFiles = null)
    {
        if (_pendingIdle is not null)
        {
            _idleImageFile = _assetManager.Import(_pendingIdle, Id, "idle");
            importedFiles?.Add(_idleImageFile);
        }
        if (_pendingHit is not null)
        {
            _hitImageFile = _assetManager.Import(_pendingHit, Id, "hit");
            importedFiles?.Add(_hitImageFile);
        }
        if (_pendingDefeated is not null)
        {
            _defeatedImageFile = _assetManager.Import(_pendingDefeated, Id, "defeated");
            importedFiles?.Add(_defeatedImageFile);
        }

        return new BossStageConfig
        {
            Id = Id,
            Name = Name.Trim(),
            Icon = string.IsNullOrWhiteSpace(Icon) ? "👾" : Icon.Trim(),
            MaxHealth = int.Parse(MaxHealthText, CultureInfo.InvariantCulture),
            DamagePerChat = int.Parse(DamagePerChatText, CultureInfo.InvariantCulture),
            IdleImageFile = _idleImageFile,
            HitImageFile = _hitImageFile,
            DefeatedImageFile = _defeatedImageFile
        };
    }

    public BossStageEditor Duplicate(BossAssetManager assetManager) => new(new BossStageConfig
    {
        Id = Guid.NewGuid().ToString("N"),
        Name = Name,
        Icon = Icon,
        MaxHealth = int.TryParse(MaxHealthText, out var hp) ? hp : 100,
        DamagePerChat = int.TryParse(DamagePerChatText, out var damage) ? damage : 5,
        IdleImageFile = _idleImageFile,
        HitImageFile = _hitImageFile,
        DefeatedImageFile = _defeatedImageFile
    }, assetManager);

    private static string DisplayImage(string? pendingPath, string storedFile) =>
        pendingPath is not null
            ? Path.GetFileName(pendingPath)
            : string.IsNullOrWhiteSpace(storedFile) ? "기본 모션 사용" : storedFile;

    private string PreviewPath(string? pendingPath, string storedFile) =>
        pendingPath ?? _assetManager.GetFullPath(storedFile);

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        Notify(propertyName);
        return true;
    }

    private void Notify([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using ChzzkBattleArena.Core.Models;
using Microsoft.Win32;

namespace ChzzkBattleArena;

public partial class SettingsWindow : Window
{
    private readonly ArenaAssetManager _assetManager;
    private readonly ArenaConfig _workingConfig;
    private readonly Dictionary<(string UserId, CosmeticSlot Slot), PendingEquipmentChange>
        _pendingEquipmentChanges = [];
    private RewardEditor? _selectedReward;
    private string? _pendingAvatarPath;
    private string? _pendingTilePath;
    private string? _pendingBackgroundPath;

    public SettingsWindow(
        ArenaConfig config,
        IReadOnlyList<UserProfileSnapshot> profiles,
        ArenaAssetManager assetManager)
    {
        InitializeComponent();
        _assetManager = assetManager;
        _workingConfig = CloneConfig(config);

        foreach (var reward in _workingConfig.Rewards)
        {
            RewardEditors.Add(new RewardEditor(reward, reward.Id == _workingConfig.ActiveRewardId));
        }

        foreach (var profile in profiles.OrderBy(profile => profile.Nickname, StringComparer.OrdinalIgnoreCase))
        {
            ProfileEditors.Add(new ProfileEditor(profile));
        }

        var slots = Enum.GetValues<CosmeticSlot>()
            .Select(slot => new SlotOption(slot, ToKoreanSlot(slot)))
            .ToArray();
        RewardSlotCombo.ItemsSource = slots;
        RewardSlotCombo.DisplayMemberPath = nameof(SlotOption.DisplayName);
        EquipmentSlotCombo.ItemsSource = slots;
        EquipmentSlotCombo.DisplayMemberPath = nameof(SlotOption.DisplayName);
        ProfileCombo.ItemsSource = ProfileEditors;
        DataContext = this;

        LoadConfigFields();
        NewReward_Click(this, new RoutedEventArgs());
        if (ProfileEditors.Count > 0)
        {
            ProfileCombo.SelectedIndex = 0;
        }
        if (slots.Length > 0)
        {
            EquipmentSlotCombo.SelectedIndex = 0;
        }
    }

    public ObservableCollection<RewardEditor> RewardEditors { get; } = [];
    public ObservableCollection<ProfileEditor> ProfileEditors { get; } = [];
    public ArenaConfig? ResultConfig { get; private set; }
    public IReadOnlyList<PendingEquipmentChange> EquipmentChanges { get; private set; } = [];

    private void LoadConfigFields()
    {
        CanvasWidthBox.Text = _workingConfig.Layout.Width.ToString(CultureInfo.InvariantCulture);
        CanvasHeightBox.Text = _workingConfig.Layout.Height.ToString(CultureInfo.InvariantCulture);
        ReserveWidthBox.Text =
            Math.Round(_workingConfig.Layout.ReservedArea.Width).ToString(CultureInfo.InvariantCulture);
        ReserveHeightBox.Text =
            Math.Round(_workingConfig.Layout.ReservedArea.Height).ToString(CultureInfo.InvariantCulture);
        MaxHealthBox.Text = _workingConfig.Avatar.MaximumHealth.ToString(CultureInfo.InvariantCulture);
        DamageMinBox.Text =
            _workingConfig.Physics.MinimumCollisionDamage.ToString(CultureInfo.InvariantCulture);
        DamageMaxBox.Text =
            _workingConfig.Physics.MaximumCollisionDamage.ToString(CultureInfo.InvariantCulture);
        MoveSpeedBox.Text =
            _workingConfig.Physics.MaximumHorizontalSpeed.ToString("0.##", CultureInfo.InvariantCulture);
        GravityBox.Text = _workingConfig.Physics.Gravity.ToString("0.##", CultureInfo.InvariantCulture);
        FighterWidthBox.Text = _workingConfig.Avatar.Width.ToString("0.##", CultureInfo.InvariantCulture);
        FighterHeightBox.Text = _workingConfig.Avatar.Height.ToString("0.##", CultureInfo.InvariantCulture);
        ChatLengthBox.Text =
            _workingConfig.Avatar.MaximumChatCharacters.ToString(CultureInfo.InvariantCulture);

        var floatingPlatforms = _workingConfig.Platforms.Where(platform => !platform.IsGround).ToArray();
        PlatformCountBox.Text = floatingPlatforms.Length.ToString(CultureInfo.InvariantCulture);
        PlatformWidthBox.Text = (floatingPlatforms.FirstOrDefault()?.Width ?? 280)
            .ToString("0.##", CultureInfo.InvariantCulture);
        PlatformHeightBox.Text = (floatingPlatforms.FirstOrDefault()?.Height ?? 32)
            .ToString("0.##", CultureInfo.InvariantCulture);

        AvatarImageBox.Text = _workingConfig.Assets.AvatarBaseImageFile;
        TileImageBox.Text = _workingConfig.Assets.TileImageFile;
        BackgroundImageBox.Text = _workingConfig.Assets.BackgroundImageFile;
    }

    private void BrowseAvatar_Click(object sender, RoutedEventArgs e) =>
        BrowseBaseImage("아바타 이미지 선택", path =>
        {
            _pendingAvatarPath = path;
            AvatarImageBox.Text = Path.GetFileName(path);
        });

    private void BrowseTile_Click(object sender, RoutedEventArgs e) =>
        BrowseBaseImage("바닥·블록 타일 선택", path =>
        {
            _pendingTilePath = path;
            TileImageBox.Text = Path.GetFileName(path);
        });

    private void BrowseBackground_Click(object sender, RoutedEventArgs e) =>
        BrowseBaseImage("선택 배경 이미지", path =>
        {
            _pendingBackgroundPath = path;
            BackgroundImageBox.Text = Path.GetFileName(path);
        });

    private void ClearAvatar_Click(object sender, RoutedEventArgs e)
    {
        _pendingAvatarPath = null;
        _workingConfig.Assets.AvatarBaseImageFile = string.Empty;
        AvatarImageBox.Text = string.Empty;
    }

    private void ClearTile_Click(object sender, RoutedEventArgs e)
    {
        _pendingTilePath = null;
        _workingConfig.Assets.TileImageFile = string.Empty;
        TileImageBox.Text = string.Empty;
    }

    private void ClearBackground_Click(object sender, RoutedEventArgs e)
    {
        _pendingBackgroundPath = null;
        _workingConfig.Assets.BackgroundImageFile = string.Empty;
        BackgroundImageBox.Text = string.Empty;
    }

    private void BrowseBaseImage(string title, Action<string> selected)
    {
        var dialog = CreateImageDialog(title);
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            _assetManager.Validate(dialog.FileName);
            selected(dialog.FileName);
            ValidationText.Text = string.Empty;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            MessageBox.Show(this, exception.Message, "이미지 확인",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void NewReward_Click(object sender, RoutedEventArgs e)
    {
        RewardList.SelectedItem = null;
        _selectedReward = null;
        RewardNameBox.Text = string.Empty;
        RewardSlotCombo.SelectedIndex = 0;
        RewardImageBox.Text = string.Empty;
        RewardImageBox.Tag = null;
        ActiveRewardCheck.IsChecked = RewardEditors.Count == 0;
    }

    private void RewardList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (RewardList.SelectedItem is not RewardEditor reward)
        {
            return;
        }

        _selectedReward = reward;
        RewardNameBox.Text = reward.DisplayName;
        RewardSlotCombo.SelectedItem = RewardSlotCombo.Items
            .Cast<SlotOption>()
            .First(option => option.Slot == reward.Slot);
        RewardImageBox.Text = reward.PendingImagePath is null
            ? reward.ImageFile
            : Path.GetFileName(reward.PendingImagePath);
        ActiveRewardCheck.IsChecked = reward.IsActive;
    }

    private void BrowseReward_Click(object sender, RoutedEventArgs e)
    {
        var dialog = CreateImageDialog("보상 아이템 이미지 선택");
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            _assetManager.Validate(dialog.FileName);
            RewardImageBox.Text = Path.GetFileName(dialog.FileName);
            if (_selectedReward is not null)
            {
                _selectedReward.PendingImagePath = dialog.FileName;
            }
            else
            {
                RewardImageBox.Tag = dialog.FileName;
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            MessageBox.Show(this, exception.Message, "이미지 확인",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ApplyReward_Click(object sender, RoutedEventArgs e)
    {
        TryApplyCurrentReward();
    }

    private bool TryApplyCurrentReward()
    {
        var name = RewardNameBox.Text.Trim();
        if (name.Length is < 1 or > 40)
        {
            ValidationText.Text = "보상 아이템 이름은 1~40자로 입력해 주세요.";
            SettingsTabs.SelectedIndex = 2;
            return false;
        }
        if (RewardSlotCombo.SelectedItem is not SlotOption slot)
        {
            ValidationText.Text = "장착 슬롯을 선택해 주세요.";
            return false;
        }

        var makeActive = ActiveRewardCheck.IsChecked == true;
        if (_selectedReward is null)
        {
            _selectedReward = new RewardEditor(new CosmeticRewardDefinition
            {
                Id = Guid.NewGuid().ToString("N"),
                DisplayName = name,
                Slot = slot.Slot,
                ImageFile = string.Empty,
                Enabled = true
            }, false)
            {
                PendingImagePath = RewardImageBox.Tag as string
            };
            RewardEditors.Add(_selectedReward);
            RewardList.SelectedItem = _selectedReward;
            RewardImageBox.Tag = null;
        }
        else
        {
            _selectedReward.DisplayName = name;
            _selectedReward.Slot = slot.Slot;
        }

        if (makeActive)
        {
            foreach (var reward in RewardEditors)
            {
                reward.IsActive = ReferenceEquals(reward, _selectedReward);
            }
        }
        else if (_selectedReward.IsActive)
        {
            _selectedReward.IsActive = false;
        }

        RewardList.Items.Refresh();
        RefreshEquipmentRewardChoices();
        ValidationText.Text = string.Empty;
        return true;
    }

    private bool HasPendingRewardEditorChanges()
    {
        if (_selectedReward is null)
        {
            return !string.IsNullOrWhiteSpace(RewardNameBox.Text) ||
                   RewardImageBox.Tag is string;
        }

        return !string.Equals(
                   RewardNameBox.Text.Trim(),
                   _selectedReward.DisplayName,
                   StringComparison.Ordinal) ||
               RewardSlotCombo.SelectedItem is SlotOption slot &&
               slot.Slot != _selectedReward.Slot ||
               (ActiveRewardCheck.IsChecked == true) != _selectedReward.IsActive;
    }

    private void DeleteReward_Click(object sender, RoutedEventArgs e)
    {
        if (RewardList.SelectedItem is not RewardEditor reward)
        {
            return;
        }
        if (RewardEditors.Count <= 1)
        {
            ValidationText.Text = "승리 보상은 최소 한 개가 필요합니다.";
            return;
        }

        RewardEditors.Remove(reward);
        if (reward.IsActive)
        {
            RewardEditors[0].IsActive = true;
        }
        NewReward_Click(sender, e);
        RefreshEquipmentRewardChoices();
    }

    private void ProfileCombo_SelectionChanged(
        object sender,
        System.Windows.Controls.SelectionChangedEventArgs e)
    {
        RefreshEquipmentSummary();
    }

    private void EquipmentSlot_SelectionChanged(
        object sender,
        System.Windows.Controls.SelectionChangedEventArgs e)
    {
        RefreshEquipmentRewardChoices();
        RefreshEquipmentSummary();
    }

    private void RefreshEquipmentRewardChoices()
    {
        if (EquipmentSlotCombo.SelectedItem is not SlotOption slot)
        {
            EquipmentRewardCombo.ItemsSource = null;
            return;
        }

        EquipmentRewardCombo.ItemsSource = RewardEditors
            .Where(reward => reward.Slot == slot.Slot)
            .ToArray();
        EquipmentRewardCombo.SelectedIndex = EquipmentRewardCombo.Items.Count > 0 ? 0 : -1;
    }

    private void EquipReward_Click(object sender, RoutedEventArgs e)
    {
        if (ProfileCombo.SelectedItem is not ProfileEditor profile ||
            EquipmentSlotCombo.SelectedItem is not SlotOption slot ||
            EquipmentRewardCombo.SelectedItem is not RewardEditor reward)
        {
            ValidationText.Text = "시청자, 슬롯, 아이템을 모두 선택해 주세요.";
            return;
        }

        profile.Equipment[slot.Slot] = new EquipmentChoice(
            reward.Id, reward.DisplayName, reward.ImageFile, reward);
        _pendingEquipmentChanges[(profile.UserId, slot.Slot)] =
            new PendingEquipmentChange(profile.UserId, slot.Slot, reward);
        RefreshEquipmentSummary();
        ValidationText.Text = string.Empty;
    }

    private void UnequipReward_Click(object sender, RoutedEventArgs e)
    {
        if (ProfileCombo.SelectedItem is not ProfileEditor profile ||
            EquipmentSlotCombo.SelectedItem is not SlotOption slot)
        {
            return;
        }

        profile.Equipment.Remove(slot.Slot);
        _pendingEquipmentChanges[(profile.UserId, slot.Slot)] =
            new PendingEquipmentChange(profile.UserId, slot.Slot, null);
        RefreshEquipmentSummary();
    }

    private void RefreshEquipmentSummary()
    {
        if (ProfileCombo.SelectedItem is not ProfileEditor profile)
        {
            EquipmentSummaryText.Text = "승리 기록이 생기면 이곳에서 시청자의 영구 장비를 수정할 수 있습니다.";
            return;
        }

        var summary = Enum.GetValues<CosmeticSlot>()
            .Select(slot =>
            {
                var item = profile.Equipment.TryGetValue(slot, out var equipment)
                    ? equipment.DisplayName
                    : "비어 있음";
                return $"{ToKoreanSlot(slot)}: {item}";
            });
        EquipmentSummaryText.Text = $"{profile.Nickname}\n\n" + string.Join("  ·  ", summary);
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (HasPendingRewardEditorChanges() && !TryApplyCurrentReward())
        {
            return;
        }
        if (!TryApplyNumericConfig(out var error))
        {
            ValidationText.Text = error;
            SettingsTabs.SelectedIndex = 0;
            return;
        }
        if (RewardEditors.Count == 0)
        {
            ValidationText.Text = "승리 보상은 최소 한 개가 필요합니다.";
            SettingsTabs.SelectedIndex = 2;
            return;
        }
        if (!RewardEditors.Any(reward => reward.IsActive))
        {
            RewardEditors[0].IsActive = true;
        }

        var importedFiles = new List<string>();
        try
        {
            var avatarImageFile = ImportPending(
                _pendingAvatarPath, _workingConfig.Assets.AvatarBaseImageFile,
                "avatar", importedFiles);
            var tileImageFile = ImportPending(
                _pendingTilePath, _workingConfig.Assets.TileImageFile,
                "tile", importedFiles);
            var backgroundImageFile = ImportPending(
                _pendingBackgroundPath, _workingConfig.Assets.BackgroundImageFile,
                "background", importedFiles);
            var rewardImageFiles = RewardEditors.ToDictionary(
                reward => reward,
                reward => ImportPending(
                    reward.PendingImagePath,
                    reward.ImageFile,
                    "reward",
                    importedFiles));

            _workingConfig.Assets.AvatarBaseImageFile = avatarImageFile;
            _workingConfig.Assets.TileImageFile = tileImageFile;
            _workingConfig.Assets.BackgroundImageFile = backgroundImageFile;
            _pendingAvatarPath = null;
            _pendingTilePath = null;
            _pendingBackgroundPath = null;
            foreach (var reward in RewardEditors)
            {
                reward.ImageFile = rewardImageFiles[reward];
                reward.PendingImagePath = null;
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
                    // A harmless copied file can be replaced during the next save.
                }
            }

            ValidationText.Text = exception.Message;
            return;
        }

        _workingConfig.Rewards = RewardEditors.Select(reward => reward.ToConfig()).ToList();
        _workingConfig.ActiveRewardId =
            RewardEditors.First(reward => reward.IsActive).Id;
        ResultConfig = CloneConfig(_workingConfig);
        EquipmentChanges = _pendingEquipmentChanges.Values
            .Where(change => change.Reward is null || RewardEditors.Contains(change.Reward))
            .ToArray();
        DialogResult = true;
    }

    private bool TryApplyNumericConfig(out string error)
    {
        error = string.Empty;
        if (!TryParseInt(CanvasWidthBox.Text, 640, 3840, out var width) ||
            !TryParseInt(CanvasHeightBox.Text, 360, 2160, out var height))
        {
            error = "OBS 화면 크기는 너비 640~3840, 높이 360~2160으로 입력해 주세요.";
            return false;
        }
        if (!TryParseInt(ReserveWidthBox.Text, 0, width, out var reserveWidth) ||
            !TryParseInt(ReserveHeightBox.Text, 0, height, out var reserveHeight))
        {
            error = "예약 구역 크기는 OBS 화면 안에 들어오도록 입력해 주세요.";
            return false;
        }
        if (!TryParseInt(MaxHealthBox.Text, 1, 100_000, out var maxHealth) ||
            !TryParseInt(DamageMinBox.Text, 1, 100_000, out var damageMin) ||
            !TryParseInt(DamageMaxBox.Text, damageMin, 100_000, out var damageMax))
        {
            error = "체력과 피해량을 확인해 주세요. 최대 피해는 최소 피해 이상이어야 합니다.";
            return false;
        }
        if (!TryParseDouble(MoveSpeedBox.Text, 20, 1_000, out var moveSpeed) ||
            !TryParseDouble(GravityBox.Text, 0, 10_000, out var gravity))
        {
            error = "이동 속도는 20~1000, 중력은 0~10000 사이로 입력해 주세요.";
            return false;
        }
        if (!TryParseDouble(FighterWidthBox.Text, 16, 256, out var fighterWidth) ||
            !TryParseDouble(FighterHeightBox.Text, 16, 256, out var fighterHeight))
        {
            error = "캐릭터 너비와 높이는 16~256 사이로 입력해 주세요.";
            return false;
        }
        if (!TryParseInt(ChatLengthBox.Text, 1, 100, out var chatLength) ||
            !TryParseInt(PlatformCountBox.Text, 0, 30, out var platformCount) ||
            !TryParseDouble(PlatformWidthBox.Text, 32, width, out var platformWidth) ||
            !TryParseDouble(PlatformHeightBox.Text, 8, 256, out var platformHeight))
        {
            error = "채팅 글자 수 또는 공중 블록 개수·크기를 확인해 주세요.";
            return false;
        }

        _workingConfig.Layout.Width = width;
        _workingConfig.Layout.Height = height;
        _workingConfig.Layout.ReservedArea = new ArenaRectangle
        {
            X = width - reserveWidth,
            Y = height - reserveHeight,
            Width = reserveWidth,
            Height = reserveHeight
        };
        _workingConfig.Avatar.MaximumHealth = maxHealth;
        _workingConfig.Avatar.Width = fighterWidth;
        _workingConfig.Avatar.Height = fighterHeight;
        _workingConfig.Avatar.MaximumChatCharacters = chatLength;
        _workingConfig.Physics.MinimumCollisionDamage = damageMin;
        _workingConfig.Physics.MaximumCollisionDamage = damageMax;
        _workingConfig.Physics.MaximumHorizontalSpeed = moveSpeed;
        _workingConfig.Physics.MinimumHorizontalSpeed = Math.Max(20, moveSpeed * 0.55);
        _workingConfig.Physics.Gravity = gravity;
        _workingConfig.Platforms = CreatePlatforms(
            width, height, reserveWidth, reserveHeight, platformCount, platformWidth, platformHeight);
        return true;
    }

    private static List<PlatformConfig> CreatePlatforms(
        int width,
        int height,
        int reserveWidth,
        int reserveHeight,
        int count,
        double platformWidth,
        double platformHeight)
    {
        var groundHeight = Math.Clamp(platformHeight * 1.5, 24, 80);
        var platforms = new List<PlatformConfig>
        {
            new()
            {
                Id = "ground",
                X = 0,
                Y = height - groundHeight,
                Width = width,
                Height = groundHeight,
                IsGround = true
            }
        };

        if (count == 0)
        {
            return platforms;
        }

        var safeWidth = Math.Max(platformWidth + 40, width - reserveWidth);
        for (var index = 0; index < count; index++)
        {
            var columnFraction = ((index * 0.61803398875) % 1d);
            var x = 30 + columnFraction * Math.Max(0, safeWidth - platformWidth - 60);
            var band = index % 4;
            var y = Math.Max(100, height - reserveHeight - 150 - band * 170);
            platforms.Add(new PlatformConfig
            {
                Id = $"platform-{index + 1}",
                X = x,
                Y = y,
                Width = platformWidth,
                Height = platformHeight
            });
        }

        return platforms;
    }

    private string ImportPending(
        string? pendingPath,
        string existingFile,
        string kind,
        ICollection<string> importedFiles)
    {
        if (pendingPath is null)
        {
            return existingFile;
        }

        var fileName = _assetManager.Import(pendingPath, kind);
        importedFiles.Add(fileName);
        return fileName;
    }

    private static OpenFileDialog CreateImageDialog(string title) => new()
    {
        Title = title,
        Filter = "이미지 파일|*.png;*.jpg;*.jpeg;*.gif;*.webp|모든 파일|*.*",
        CheckFileExists = true
    };

    private static bool TryParseInt(string text, int minimum, int maximum, out int value) =>
        int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value) &&
        value >= minimum &&
        value <= maximum;

    private static bool TryParseDouble(
        string text,
        double minimum,
        double maximum,
        out double value)
    {
        var normalized = text.Trim().Replace(',', '.');
        return double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
               double.IsFinite(value) &&
               value >= minimum &&
               value <= maximum;
    }

    private static ArenaConfig CloneConfig(ArenaConfig config)
    {
        var json = JsonSerializer.Serialize(config);
        return JsonSerializer.Deserialize<ArenaConfig>(json)
               ?? throw new InvalidOperationException("아레나 설정을 복사하지 못했습니다.");
    }

    private static string ToKoreanSlot(CosmeticSlot slot) => slot switch
    {
        CosmeticSlot.Head => "머리",
        CosmeticSlot.Eyes => "눈",
        CosmeticSlot.Nose => "코",
        CosmeticSlot.Mouth => "입",
        CosmeticSlot.Ears => "귀",
        CosmeticSlot.Neck => "목",
        CosmeticSlot.Shirt => "티셔츠",
        CosmeticSlot.Pants => "바지",
        _ => slot.ToString()
    };
}

public sealed class RewardEditor
{
    public RewardEditor(CosmeticRewardDefinition reward, bool isActive)
    {
        Id = reward.Id;
        DisplayName = reward.DisplayName;
        Slot = reward.Slot;
        ImageFile = reward.ImageFile;
        Enabled = reward.Enabled;
        IsActive = isActive;
    }

    public string Id { get; }
    public string DisplayName { get; set; }
    public CosmeticSlot Slot { get; set; }
    public string ImageFile { get; set; }
    public bool Enabled { get; set; }
    public bool IsActive { get; set; }
    public string? PendingImagePath { get; set; }
    public string DisplayText =>
        $"{(IsActive ? "★ " : string.Empty)}{DisplayName} · {SettingsSlotNames.ToKorean(Slot)}";

    public CosmeticRewardDefinition ToConfig() => new()
    {
        Id = Id,
        DisplayName = DisplayName.Trim(),
        Slot = Slot,
        ImageFile = ImageFile,
        Enabled = Enabled
    };
}

public sealed class ProfileEditor
{
    public ProfileEditor(UserProfileSnapshot profile)
    {
        UserId = profile.UserId;
        Nickname = profile.Nickname;
        Equipment = profile.Equipment.ToDictionary(
            pair => pair.Key,
            pair => new EquipmentChoice(
                pair.Value.ItemId,
                pair.Value.DisplayName,
                pair.Value.ImageFile,
                null));
    }

    public string UserId { get; }
    public string Nickname { get; }
    public string DisplayText => $"{Nickname} · {Equipment.Count}개 장착";
    public Dictionary<CosmeticSlot, EquipmentChoice> Equipment { get; }
}

public sealed record EquipmentChoice(
    string ItemId,
    string DisplayName,
    string ImageFile,
    RewardEditor? Reward);

public sealed record PendingEquipmentChange(
    string UserId,
    CosmeticSlot Slot,
    RewardEditor? Reward);

public sealed record SlotOption(CosmeticSlot Slot, string DisplayName);

internal static class SettingsSlotNames
{
    public static string ToKorean(CosmeticSlot slot) => slot switch
    {
        CosmeticSlot.Head => "머리",
        CosmeticSlot.Eyes => "눈",
        CosmeticSlot.Nose => "코",
        CosmeticSlot.Mouth => "입",
        CosmeticSlot.Ears => "귀",
        CosmeticSlot.Neck => "목",
        CosmeticSlot.Shirt => "티셔츠",
        CosmeticSlot.Pants => "바지",
        _ => slot.ToString()
    };
}

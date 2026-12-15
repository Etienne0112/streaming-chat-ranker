using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Media;
using StreamingChatRanker.Core.Auth;
using StreamingChatRanker.Core.Platforms;

namespace StreamingChatRanker;

/// <summary>Encrypts saved logins so only this Windows user on this computer can read them.</summary>
public sealed class DpapiProtector : ISecretProtector
{
    public byte[] Protect(byte[] plain) => ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
    public byte[] Unprotect(byte[] encrypted) => ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
}

/// <summary>Colors and simple shapes for the platform marks, matching the OBS overlay.</summary>
public static class PlatformVisuals
{
    private static readonly Brush White = Frozen("#FFFFFF");
    private static readonly Dictionary<string, (Brush Back, Geometry Shape, Brush? Fill, Brush? Stroke)> Marks = new()
    {
        ["chzzk"] = (Frozen("#00E89D"), Shape("M5,5 L13,5 L8,10 L13,10 L13,13 L5,13 L10,8 L5,8 Z"), Frozen("#06231A"), null),
        ["soop"] = (Frozen("#2F7BFF"), Shape("M9,5 A4,4 0 1 1 8.99,5 Z"), null, White),
        ["twitch"] = (Frozen("#9146FF"), Shape("M5,4 L13,4 L13,10 L10.5,12.5 L8.5,12.5 L7,14 L7,12.5 L5,12.5 Z M8,6.5 L8,9.5 M11,6.5 L11,9.5"), null, White),
        ["youtube"] = (Frozen("#FF3B30"), Shape("M7.2,5.8 L12.2,9 L7.2,12.2 Z"), White, null)
    };

    public static Brush Back(string platformId) =>
        Marks.TryGetValue(platformId, out var mark) ? mark.Back : Frozen("#55606C");

    public static Geometry? Outline(string platformId) =>
        Marks.TryGetValue(platformId, out var mark) ? mark.Shape : null;

    public static Brush? Fill(string platformId) =>
        Marks.TryGetValue(platformId, out var mark) ? mark.Fill : null;

    public static Brush? Stroke(string platformId) =>
        Marks.TryGetValue(platformId, out var mark) ? mark.Stroke : null;

    public static string Name(string platformId) =>
        PlatformInfo.TryParse(platformId, out var platform) ? PlatformInfo.DisplayName(platform) : platformId;

    public static Brush Frozen(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }

    private static Geometry Shape(string data)
    {
        var geometry = Geometry.Parse(data);
        geometry.Freeze();
        return geometry;
    }
}

/// <summary>Anything shown with a platform mark.</summary>
public abstract class BadgedRow(string platformId)
{
    public string PlatformId { get; } = platformId;
    public string PlatformName => PlatformVisuals.Name(PlatformId);
    public Brush BadgeBrush => PlatformVisuals.Back(PlatformId);
    public Geometry? BadgeShape => PlatformVisuals.Outline(PlatformId);
    public Brush? BadgeFill => PlatformVisuals.Fill(PlatformId);
    public Brush? BadgeStroke => PlatformVisuals.Stroke(PlatformId);
}

public sealed class RankRow(string platformId) : BadgedRow(platformId)
{
    public required string RankText { get; init; }
    public required string Nickname { get; init; }
    public required string CountText { get; init; }
    public required Brush MedalBrush { get; init; }
    public required Brush RankBrush { get; init; }
    public required GridLength BarWidth { get; init; }
    public required GridLength RestWidth { get; init; }
}

public sealed class ChatRow(string platformId) : BadgedRow(platformId)
{
    public required string Nickname { get; init; }
    public required string Text { get; init; }
    public required string Note { get; init; }
    public required double RowOpacity { get; init; }
    public Visibility NoteVisibility => Note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
}

public sealed class StatusChip(string platformId) : BadgedRow(platformId)
{
    public required string StateText { get; init; }
    public required Brush StateBrush { get; init; }
}

public sealed class AppRow
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Developer { get; init; }
    public required string Description { get; init; }
    public required string StateText { get; init; }
    public required Brush StateBrush { get; init; }
    public required string Receives { get; init; }
    public Visibility DescriptionVisibility => Description.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>One platform card on the connections page.</summary>
public sealed class PlatformCard(StreamPlatform platform) : BadgedRow(PlatformInfo.Id(platform)), INotifyPropertyChanged
{
    private bool _enabled;
    private bool _isOfficial;
    private string _target = string.Empty;
    private string _statusSummary = string.Empty;
    private string _statusDetail = string.Empty;
    private Brush _statusBrush = Brushes.Gray;
    private string _accountText = string.Empty;
    private string _loginButtonText = "로그인";
    private bool _officialAvailable;
    private string _officialNote = string.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;

    public StreamPlatform Platform { get; } = platform;
    public string Title => PlatformInfo.DisplayName(Platform);

    public string TargetHint => Platform switch
    {
        StreamPlatform.Chzzk => "채널 주소 또는 채널 ID",
        StreamPlatform.Soop => "방송국 주소 또는 스트리머 아이디",
        StreamPlatform.Twitch => "채널 주소 또는 아이디",
        _ => "채널 주소, @핸들 또는 라이브 영상 주소"
    };

    public bool Enabled
    {
        get => _enabled;
        set => Set(ref _enabled, value);
    }

    public bool IsOfficial
    {
        get => _isOfficial;
        set
        {
            if (Set(ref _isOfficial, value))
            {
                Raise(nameof(IsUnofficial));
                Raise(nameof(OfficialVisibility));
                Raise(nameof(UnofficialVisibility));
            }
        }
    }

    public bool IsUnofficial
    {
        get => !_isOfficial;
        set => IsOfficial = !value;
    }

    public Visibility OfficialVisibility => _isOfficial ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UnofficialVisibility => _isOfficial ? Visibility.Collapsed : Visibility.Visible;

    public string Target
    {
        get => _target;
        set => Set(ref _target, value);
    }

    public bool OfficialAvailable
    {
        get => _officialAvailable;
        set => Set(ref _officialAvailable, value);
    }

    public string OfficialNote
    {
        get => _officialNote;
        set => Set(ref _officialNote, value);
    }

    public string AccountText
    {
        get => _accountText;
        set => Set(ref _accountText, value);
    }

    public string LoginButtonText
    {
        get => _loginButtonText;
        set => Set(ref _loginButtonText, value);
    }

    public string StatusSummary
    {
        get => _statusSummary;
        set => Set(ref _statusSummary, value);
    }

    public string StatusDetail
    {
        get => _statusDetail;
        set => Set(ref _statusDetail, value);
    }

    public Brush StatusBrush
    {
        get => _statusBrush;
        set => Set(ref _statusBrush, value);
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        Raise(name);
        return true;
    }

    private void Raise(string? name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

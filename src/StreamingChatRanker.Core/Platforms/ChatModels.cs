namespace StreamingChatRanker.Core.Platforms;

public enum StreamPlatform
{
    Chzzk,
    Twitch,
    YouTube,
    Soop
}

/// <summary>
/// Unofficial reads chat the same way a browser does, without logging in.
/// Official uses the platform's developer API with the streamer's own login.
/// </summary>
public enum ConnectionMode
{
    Unofficial,
    Official
}

public static class PlatformInfo
{
    public static readonly IReadOnlyList<StreamPlatform> All =
        [StreamPlatform.Chzzk, StreamPlatform.Soop, StreamPlatform.Twitch, StreamPlatform.YouTube];

    public static string Id(StreamPlatform platform) => platform switch
    {
        StreamPlatform.Chzzk => "chzzk",
        StreamPlatform.Twitch => "twitch",
        StreamPlatform.YouTube => "youtube",
        StreamPlatform.Soop => "soop",
        _ => throw new ArgumentOutOfRangeException(nameof(platform))
    };

    public static string DisplayName(StreamPlatform platform) => platform switch
    {
        StreamPlatform.Chzzk => "치지직",
        StreamPlatform.Twitch => "트위치",
        StreamPlatform.YouTube => "유튜브",
        StreamPlatform.Soop => "SOOP",
        _ => throw new ArgumentOutOfRangeException(nameof(platform))
    };

    public static bool TryParse(string? id, out StreamPlatform platform)
    {
        switch (id?.Trim().ToLowerInvariant())
        {
            case "chzzk":
                platform = StreamPlatform.Chzzk;
                return true;
            case "twitch":
                platform = StreamPlatform.Twitch;
                return true;
            case "youtube":
                platform = StreamPlatform.YouTube;
                return true;
            case "soop":
                platform = StreamPlatform.Soop;
                return true;
            default:
                platform = default;
                return false;
        }
    }

    /// <summary>YouTube has no official mode: its API quota is shared by every user of one app.</summary>
    public static bool SupportsOfficial(StreamPlatform platform) => platform != StreamPlatform.YouTube;

    public static string ModeId(ConnectionMode mode) =>
        mode == ConnectionMode.Official ? "official" : "unofficial";

    /// <summary>The platform part of a user key such as "twitch:12345".</summary>
    public static string PlatformOfKey(string userKey)
    {
        var separator = userKey.IndexOf(':');
        return separator <= 0 ? "chzzk" : userKey[..separator];
    }
}

public sealed record ChatEvent(
    StreamPlatform Platform,
    string UserId,
    string Nickname,
    string Text,
    DateTimeOffset SentAt,
    bool IsStreamer = false,
    bool IsModerator = false,
    bool IsHidden = false,
    string? MessageId = null)
{
    /// <summary>Stable across sessions and unique across platforms, e.g. "chzzk:0f3a…".</summary>
    public string UserKey => PlatformInfo.Id(Platform) + ":" + UserId;
}

public enum ConnectionState
{
    Stopped,
    Connecting,
    WaitingForLive,
    Connected,
    Reconnecting,
    NeedsLogin,
    Error
}

public sealed record ConnectionStatus(
    StreamPlatform Platform,
    ConnectionMode Mode,
    ConnectionState State,
    string Summary,
    string Detail,
    string? ChannelName = null);

public interface IChatSource : IAsyncDisposable
{
    StreamPlatform Platform { get; }
    ConnectionMode Mode { get; }
    event EventHandler<ConnectionStatus>? StatusChanged;
    event EventHandler<ChatEvent>? ChatReceived;

    /// <summary>Throws <see cref="ArgumentException"/> with a message for the user when the target is not usable.</summary>
    Task StartAsync(string target);
    Task StopAsync();
}

/// <summary>Thrown by a source when the stored login is missing, expired or revoked.</summary>
public sealed class LoginRequiredException(string message) : Exception(message);

using StreamingChatRanker.Core.Auth;
using StreamingChatRanker.Core.Platforms.Chzzk;
using StreamingChatRanker.Core.Platforms.Soop;
using StreamingChatRanker.Core.Platforms.Twitch;
using StreamingChatRanker.Core.Platforms.YouTube;
using StreamingChatRanker.Core.Stats;

namespace StreamingChatRanker.Core.Platforms;

/// <summary>Runs one chat source per platform and feeds every chat into the pipeline.</summary>
public sealed class PlatformManager : IAsyncDisposable
{
    private readonly RankingStore _store;
    private readonly ChatPipeline _pipeline;
    private readonly OfficialApiConfig _api;
    private readonly TokenStore _tokens;
    private readonly object _gate = new();
    private readonly Dictionary<StreamPlatform, IChatSource> _sources = [];
    private readonly Dictionary<StreamPlatform, ConnectionStatus> _statuses = [];

    public PlatformManager(RankingStore store, ChatPipeline pipeline, OfficialApiConfig api, TokenStore tokens)
    {
        _store = store;
        _pipeline = pipeline;
        _api = api;
        _tokens = tokens;
        var settings = store.GetSettings();
        foreach (var platform in PlatformInfo.All)
        {
            _statuses[platform] = Stopped(platform, settings.Platform(platform).Mode);
        }
    }

    public event EventHandler<ConnectionStatus>? StatusChanged;

    public OfficialApiConfig Api => _api;
    public TokenStore Tokens => _tokens;

    public IReadOnlyList<ConnectionStatus> GetStatuses()
    {
        lock (_gate)
        {
            return PlatformInfo.All.Select(platform => _statuses[platform]).ToArray();
        }
    }

    public bool IsRunning(StreamPlatform platform)
    {
        lock (_gate)
        {
            return _sources.ContainsKey(platform);
        }
    }

    /// <summary>
    /// Starts the platform with its saved mode and target. A target or mode that cannot be used
    /// becomes that platform's error status and false is returned.
    /// </summary>
    public async Task<bool> ConnectAsync(StreamPlatform platform)
    {
        var settings = _store.GetSettings().Platform(platform);
        await DisconnectCoreAsync(platform, announce: false).ConfigureAwait(false);

        IChatSource? source = null;
        try
        {
            source = CreateSource(platform, settings.Mode);
            source.StatusChanged += OnStatusChanged;
            source.ChatReceived += OnChatReceived;
            await source.StartAsync(settings.Target).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            if (source is not null)
            {
                source.StatusChanged -= OnStatusChanged;
                source.ChatReceived -= OnChatReceived;
                await source.DisposeAsync().ConfigureAwait(false);
            }

            Publish(new ConnectionStatus(
                platform,
                settings.Mode,
                ConnectionState.Error,
                "연결할 수 없음",
                exception.Message));
            return false;
        }

        lock (_gate)
        {
            _sources[platform] = source;
        }

        return true;
    }

    public Task DisconnectAsync(StreamPlatform platform) => DisconnectCoreAsync(platform, announce: true);

    /// <summary>Connects every platform the streamer turned on.</summary>
    public async Task ConnectEnabledAsync()
    {
        var settings = _store.GetSettings();
        foreach (var platform in PlatformInfo.All)
        {
            if (settings.Platform(platform).Enabled)
            {
                await ConnectAsync(platform).ConfigureAwait(false);
            }
        }
    }

    public async Task DisconnectAllAsync()
    {
        foreach (var platform in PlatformInfo.All)
        {
            await DisconnectCoreAsync(platform, announce: true).ConfigureAwait(false);
        }
    }

    private IChatSource CreateSource(StreamPlatform platform, ConnectionMode mode)
    {
        if (mode == ConnectionMode.Official)
        {
            var reason = _api.NotReadyReason(platform);
            if (reason is not null)
            {
                throw new InvalidOperationException(reason);
            }

            return platform switch
            {
                StreamPlatform.Chzzk => new ChzzkOfficialSource(_api, _tokens),
                StreamPlatform.Twitch => new TwitchEventSubSource(_api, _tokens),
                _ => throw new InvalidOperationException("이 플랫폼은 공식 연결을 지원하지 않습니다.")
            };
        }

        return platform switch
        {
            StreamPlatform.Chzzk => new ChzzkUnofficialSource(),
            StreamPlatform.Twitch => new TwitchIrcSource(),
            StreamPlatform.YouTube => new YouTubeLiveChatSource(),
            StreamPlatform.Soop => new SoopUnofficialSource(),
            _ => throw new ArgumentOutOfRangeException(nameof(platform))
        };
    }

    private async Task DisconnectCoreAsync(StreamPlatform platform, bool announce)
    {
        IChatSource? source;
        lock (_gate)
        {
            _sources.Remove(platform, out source);
        }

        if (source is null)
        {
            return;
        }

        source.StatusChanged -= OnStatusChanged;
        source.ChatReceived -= OnChatReceived;
        await source.DisposeAsync().ConfigureAwait(false);
        if (announce)
        {
            Publish(Stopped(platform, source.Mode));
        }
    }

    private void OnChatReceived(object? sender, ChatEvent chat) => _pipeline.Accept(chat);

    private void OnStatusChanged(object? sender, ConnectionStatus status) => Publish(status);

    private void Publish(ConnectionStatus status)
    {
        lock (_gate)
        {
            _statuses[status.Platform] = status;
        }

        StatusChanged?.Invoke(this, status);
    }

    private static ConnectionStatus Stopped(StreamPlatform platform, ConnectionMode mode) =>
        new(platform, mode, ConnectionState.Stopped, "연결 안 함", "연결을 시작하면 채팅을 집계합니다.");

    public async ValueTask DisposeAsync()
    {
        foreach (var platform in PlatformInfo.All)
        {
            await DisconnectCoreAsync(platform, announce: false).ConfigureAwait(false);
        }
    }
}

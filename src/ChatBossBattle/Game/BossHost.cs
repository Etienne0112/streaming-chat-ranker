using System.Net;
using System.Net.Sockets;
using StreamingChatRanker.Client;

namespace ChatBossBattle.Game;

/// <summary>
/// The whole app without its window: storage, the boss rules, the batch timer, the overlay server
/// and the connection to Streaming Chat Ranker. The window and the tests both drive this.
/// </summary>
public sealed class BossHost : IAsyncDisposable
{
    public const int DefaultHubPort = 17891;
    public const string TokenFileName = "hub-token.txt";

    private readonly object _hubGate = new();
    private HubClient? _hub;
    private HubLinkTracker _tracker = new();
    private int _hubFirstPort = DefaultHubPort;
    private int _hubPortCount = 10;
    private bool _disposed;

    /// <param name="dataDirectory">Where boss.json and the images are kept.</param>
    /// <param name="legacyDirectory">
    /// The CHZZK Chat Ranker 1.x folder to import from on the first run, or null to skip the import.
    /// It is only ever read.
    /// </param>
    public BossHost(string dataDirectory, string? legacyDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        DataDirectory = Path.GetFullPath(dataDirectory);
        Directory.CreateDirectory(DataDirectory);

        if (!string.IsNullOrWhiteSpace(legacyDirectory))
        {
            LegacyBossImport.TryImport(legacyDirectory, DataDirectory);
        }

        Game = new BossGame(DataDirectory);
        Assets = new BossAssetManager(Game.AssetDirectory);
        Batcher = new BossBatcher(Game);
        Overlay = new BossOverlayServer(() => Game.GetState(), () => Game.GetOverlayStyleResponse(), Assets);
    }

    public string DataDirectory { get; }
    public BossGame Game { get; }
    public BossAssetManager Assets { get; }
    public BossBatcher Batcher { get; }
    public BossOverlayServer Overlay { get; }

    public string TokenFile => Path.Combine(DataDirectory, TokenFileName);

    public HubLinkStatus LinkStatus { get; private set; } = HubLinkStatus.Idle;

    /// <summary>The hub client's own description of the last state change.</summary>
    public string LinkDetail { get; private set; } = string.Empty;

    /// <summary>Raised on a background thread whenever the connection to Streaming Chat Ranker changes.</summary>
    public event Action<HubLinkStatus, string>? LinkChanged;

    public void StartOverlay(int preferredPort = BossOverlayServer.DefaultPort) => Overlay.Start(preferredPort);

    /// <summary>Starts looking for Streaming Chat Ranker and keeps the connection alive from then on.</summary>
    public void ConnectHub(int firstPort = DefaultHubPort, int portCount = 10)
    {
        lock (_hubGate)
        {
            if (_disposed || _hub is not null)
            {
                return;
            }

            _hubFirstPort = firstPort;
            _hubPortCount = Math.Max(1, portCount);
            StartHubLocked();
        }
    }

    /// <summary>Asks for approval again after a refused or expired request.</summary>
    public void RetryHub()
    {
        lock (_hubGate)
        {
            if (_disposed || _hub is not null)
            {
                return;
            }

            StartHubLocked();
        }
    }

    private void StartHubLocked()
    {
        var client = new HubClient(new HubClientOptions
        {
            AppName = "Chat Boss Battle",
            Developer = "Etienne0112",
            Description = "시청자 채팅으로 보스를 공격하는 OBS 오버레이",
            Website = "https://github.com/Etienne0112/streaming-chat-ranker",
            TokenFile = TokenFile,
            Events = ["chat"],
            FirstPort = _hubFirstPort,
            PortCount = _hubPortCount
        });
        _tracker = new HubLinkTracker();
        _hub = client;
        client.Chat += OnChat;
        client.StateChanged += (state, detail) => OnHubState(client, state, detail);
        client.Start();
        _ = ReportMissingHubEarlyAsync(client, _hubFirstPort, _hubPortCount);
    }

    /// <summary>
    /// On Windows a closed local port takes about two seconds to refuse, so the hub client needs that
    /// long before it can say "not running". This quick look at the ports tells the user a little
    /// sooner; the client keeps looking either way.
    /// </summary>
    private async Task ReportMissingHubEarlyAsync(HubClient client, int firstPort, int portCount)
    {
        try
        {
            var probes = Enumerable.Range(firstPort, portCount)
                .Where(port => port is > 0 and <= 65535)
                .Select(IsListeningAsync)
                .ToArray();
            if ((await Task.WhenAll(probes).ConfigureAwait(false)).Any(listening => listening))
            {
                return;
            }
        }
        catch (Exception)
        {
            // Only a hint; the client reports the same thing later.
            return;
        }

        string detail;
        lock (_hubGate)
        {
            if (_disposed || !ReferenceEquals(_hub, client) || !_tracker.MarkNotRunning())
            {
                return;
            }

            LinkStatus = HubLinkStatus.NotRunning;
            detail = LinkDetail;
        }

        try
        {
            LinkChanged?.Invoke(HubLinkStatus.NotRunning, detail);
        }
        catch (Exception)
        {
            // Same as in OnHubState: a failing listener must not matter here.
        }
    }

    private static async Task<bool> IsListeningAsync(int port)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1.2));
        try
        {
            // A listening local port answers at once; a closed one refuses slowly or runs into the timeout.
            await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port), timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is SocketException or OperationCanceledException)
        {
            return false;
        }
    }

    private void OnChat(HubChat chat)
    {
        // The main app already applied the spam cooldown and the bot/streamer exclusions;
        // only chats it counted for the ranking damage the boss.
        if (!chat.Counted)
        {
            return;
        }

        try
        {
            Batcher.Enqueue(new BossHit(chat.UserKey, chat.Nickname));
        }
        catch (Exception)
        {
            // An exception here would end the hub client's receive loop for good.
        }
    }

    private void OnHubState(HubClient client, HubClientState state, string detail)
    {
        HubLinkStatus status;
        lock (_hubGate)
        {
            if (!ReferenceEquals(_hub, client))
            {
                // A client that is already being stopped.
                return;
            }

            status = _tracker.Apply(state);
            LinkStatus = status;
            LinkDetail = detail;
            if (status == HubLinkStatus.Declined)
            {
                // Refused or not answered. Stop this client; RetryHub starts a fresh one when the
                // user asks, so the approval window never comes back by itself.
                _hub = null;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await client.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // Stopping.
                    }
                });
            }
        }

        try
        {
            LinkChanged?.Invoke(status, detail);
        }
        catch (Exception)
        {
            // A listener that fails must not end the hub client's loop.
        }
    }

    public async ValueTask DisposeAsync()
    {
        HubClient? hub;
        lock (_hubGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            hub = _hub;
            _hub = null;
        }

        try
        {
            if (hub is not null)
            {
                // Returns within a few seconds even when Streaming Chat Ranker is unreachable.
                await hub.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Closing; saving below matters more.
        }

        try
        {
            await Batcher.DisposeAsync().ConfigureAwait(false);
            await Overlay.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Closing; saving below matters more.
        }
        finally
        {
            await Game.DisposeAsync().ConfigureAwait(false);
        }
    }
}

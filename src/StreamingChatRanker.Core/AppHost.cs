using System.Reflection;
using System.Text;
using System.Text.Json;
using StreamingChatRanker.Core.Auth;
using StreamingChatRanker.Core.Hub;
using StreamingChatRanker.Core.Net;
using StreamingChatRanker.Core.Platforms;
using StreamingChatRanker.Core.Platforms.Chzzk;
using StreamingChatRanker.Core.Stats;

namespace StreamingChatRanker.Core;

/// <summary>
/// Everything the app does apart from its windows: storage, chat sources, the hub and the
/// local web server. The desktop app and the tests both run this same object.
/// </summary>
public sealed class AppHost : IAsyncDisposable
{
    public const int DefaultPort = 17891;

    /// <summary>The boss battle example app serves its own overlay here; the old address forwards to it.</summary>
    public const int BossBattlePort = 17895;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _rankingHtml;
    private readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromSeconds(20) };
    private readonly object _loginGate = new();
    private string? _pendingChzzkState;
    private TaskCompletionSource<long> _rankingSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Starts at the clock so an overlay left open in OBS notices a restart of this app as a change too.
    private long _styleRevision = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public AppHost(string dataDirectory, ISecretProtector protector, string version, string? legacyDirectory = null)
    {
        DataDirectory = Path.GetFullPath(dataDirectory);
        Directory.CreateDirectory(DataDirectory);
        Version = version;
        LegacyImportResult = legacyDirectory is null
            ? null
            : LegacyImport.TryImport(legacyDirectory, DataDirectory);

        Store = new RankingStore(DataDirectory);
        Pipeline = new ChatPipeline(Store);
        Api = OfficialApiConfig.Load(DataDirectory);
        Tokens = new TokenStore(DataDirectory, protector);
        Platforms = new PlatformManager(Store, Pipeline, Api, Tokens);
        Hub = new HubService(DataDirectory, version, Store.GetRanking, Platforms.GetStatuses);
        Server = new LocalHttpServer();
        _rankingHtml = LoadEmbedded("ranking.html");

        Pipeline.ChatProcessed += (_, chat) => Hub.PublishChat(chat);
        Pipeline.RankingChanged += (_, revision) =>
        {
            Hub.PublishRanking(Store.GetRanking(RankingPeriod.Today, 50));
            TaskCompletionSource<long> signal;
            lock (_loginGate)
            {
                signal = _rankingSignal;
                _rankingSignal = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            signal.TrySetResult(revision);
        };
        Platforms.StatusChanged += (_, _) => Hub.PublishStatus();
        Store.SettingsChanged += (_, _) => Interlocked.Increment(ref _styleRevision);
        MapRoutes();
    }

    public static string DefaultDataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "StreamingChatRanker");

    public string DataDirectory { get; }
    public string Version { get; }
    public LegacyImportResult? LegacyImportResult { get; }
    public RankingStore Store { get; }
    public ChatPipeline Pipeline { get; }
    public OfficialApiConfig Api { get; }
    public TokenStore Tokens { get; }
    public PlatformManager Platforms { get; }
    public HubService Hub { get; }
    public LocalHttpServer Server { get; }

    public string OverlayUrl => Server.BaseUrl + "overlay/ranking";
    public string HubUrl => $"ws://127.0.0.1:{Server.Port}/hub";

    /// <summary>Raised when a CHZZK login started in the browser finished. The argument is an error, or null.</summary>
    public event EventHandler<string?>? ChzzkLoginCompleted;

    public void Start(int preferredPort = DefaultPort) => Server.Start(preferredPort);

    /// <summary>Builds the overlay address for the options the streamer picked.</summary>
    public string BuildOverlayUrl(RankingPeriod period, int top, StreamPlatform? platform, bool showIcons)
    {
        var builder = new StringBuilder(OverlayUrl)
            .Append("?period=").Append(RankingPeriods.Id(period))
            .Append("&top=").Append(Math.Clamp(top, 1, 20));
        if (platform is { } only)
        {
            builder.Append("&platform=").Append(PlatformInfo.Id(only));
        }

        if (!showIcons)
        {
            builder.Append("&icons=0");
        }

        return builder.ToString();
    }

    /// <summary>Returns the address to open in the browser for a CHZZK login.</summary>
    public string BeginChzzkLogin()
    {
        var state = ChzzkOfficialAuth.CreateState(Server.Port);
        lock (_loginGate)
        {
            _pendingChzzkState = state;
        }

        return new ChzzkOfficialAuth(Api, _httpClient).BuildLoginUrl(state);
    }

    private void MapRoutes()
    {
        Server.MapGet("/", _ => LocalResponse.Html(_rankingHtml));
        Server.MapGet("/overlay", _ => LocalResponse.Html(_rankingHtml));
        Server.MapGet("/overlay/ranking", _ => LocalResponse.Html(_rankingHtml));
        Server.MapGet("/overlay/boss", _ => LocalResponse.Redirect($"http://127.0.0.1:{BossBattlePort}/overlay"));
        Server.MapGet("/health", _ => LocalResponse.Text("ok"));
        Server.MapGet("/api/ranking", request => LocalResponse.Json(RankingResponse(request)));
        Server.MapGet("/api/overlay/style", _ => LocalResponse.Json(OverlayStyleResponse()));
        Server.MapGet("/api/state", _ => LocalResponse.Json(new
        {
            status = Hub.StatusPayload(),
            ranking = HubService.RankingPayload(Store.GetRanking(RankingPeriod.Today, 20))
        }));
        Server.MapEventStream("/api/events", StreamRankingAsync);
        Server.MapWebSocket("/hub", Hub.HandleSocketAsync);
        Server.MapGet("/auth/chzzk/callback", CompleteChzzkLoginAsync);
    }

    private object RankingResponse(LocalRequest request)
    {
        var settings = Store.GetSettings();
        var period = RankingPeriods.TryParse(request.QueryValue("period"), out var parsedPeriod)
            ? parsedPeriod
            : RankingPeriods.TryParse(settings.OverlayPeriod, out var savedPeriod) ? savedPeriod : RankingPeriod.Today;
        var top = int.TryParse(request.QueryValue("top"), out var parsedTop)
            ? Math.Clamp(parsedTop, 1, 100)
            : settings.OverlayTop;
        var platform = PlatformInfo.TryParse(request.QueryValue("platform"), out var parsedPlatform)
            ? PlatformInfo.Id(parsedPlatform)
            : null;

        var snapshot = Store.GetRanking(period, top, platform);
        return new
        {
            period = snapshot.Period,
            dateKey = snapshot.DateKey,
            rangeStart = snapshot.RangeStart,
            totalMessages = snapshot.TotalMessages,
            participantCount = snapshot.ParticipantCount,
            revision = snapshot.Revision,
            showPlatformIcons = settings.OverlayShowPlatformIcons,
            styleRevision = Interlocked.Read(ref _styleRevision),
            rankings = snapshot.Rankings.Select(row => new
            {
                rank = row.Rank,
                userKey = row.UserKey,
                platform = row.Platform,
                nickname = row.Nickname,
                count = row.Count
            })
        };
    }

    /// <summary>The look of the ranking overlay. The page asks again when styleRevision changes.</summary>
    private object OverlayStyleResponse()
    {
        var settings = Store.GetSettings();
        var style = settings.OverlayStyle;
        return new
        {
            revision = Interlocked.Read(ref _styleRevision),
            showPlatformIcons = settings.OverlayShowPlatformIcons,
            title = style.Title,
            showHeader = style.ShowHeader,
            showTotal = style.ShowTotal,
            showRank = style.ShowRank,
            showCount = style.ShowCount,
            showBar = style.ShowBar,
            showFooter = style.ShowFooter,
            accent = style.AccentColor,
            text = style.TextColor,
            background = style.BackgroundColor,
            opacity = style.BackgroundOpacity,
            font = style.FontFamily,
            scale = style.Scale,
            width = style.Width,
            radius = style.CornerRadius,
            shadow = style.TextShadow,
            animate = style.Animate,
            css = style.CustomCss
        };
    }

    /// <summary>Server-sent events: one "ranking" event now and one after every change.</summary>
    private async Task StreamRankingAsync(LocalRequest request, EventStreamWriter writer, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            Task<long> changed;
            lock (_loginGate)
            {
                changed = _rankingSignal.Task;
            }

            var json = JsonSerializer.Serialize(RankingResponse(request), JsonOptions);
            await writer.SendAsync("ranking", json, cancellationToken).ConfigureAwait(false);

            // Wake on a change, or after 15 seconds to keep the connection alive.
            while (await Task.WhenAny(changed, Task.Delay(TimeSpan.FromSeconds(15), cancellationToken))
                       .ConfigureAwait(false) != changed)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await writer.KeepAliveAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<LocalResponse> CompleteChzzkLoginAsync(LocalRequest request, CancellationToken cancellationToken)
    {
        var code = request.QueryValue("code");
        var state = request.QueryValue("state");
        string? expected;
        lock (_loginGate)
        {
            expected = _pendingChzzkState;
            _pendingChzzkState = null;
        }

        string? error = null;
        if (code.Length == 0 || expected is null || !string.Equals(state, expected, StringComparison.Ordinal))
        {
            error = "로그인 요청이 오래됐거나 맞지 않아요. 앱에서 다시 로그인해 주세요.";
        }
        else
        {
            try
            {
                var token = await new ChzzkOfficialAuth(Api, _httpClient)
                    .ExchangeCodeAsync(code, state, cancellationToken)
                    .ConfigureAwait(false);
                Tokens.Set(StreamPlatform.Chzzk, token);
            }
            catch (Exception exception) when (exception is HttpRequestException or LoginRequiredException or TaskCanceledException)
            {
                error = "치지직 로그인 정보를 받지 못했어요. 조금 있다가 다시 해 주세요.";
            }
        }

        ChzzkLoginCompleted?.Invoke(this, error);
        var message = error ?? "로그인됐어요. 이 창은 닫고 Streaming Chat Ranker로 돌아가세요.";
        return LocalResponse.Html(
            "<!doctype html><html lang=\"ko\"><meta charset=\"utf-8\"><title>Streaming Chat Ranker</title>" +
            "<body style=\"font-family:'Malgun Gothic',sans-serif;background:#0e1116;color:#fff;display:grid;" +
            "place-items:center;height:100vh;margin:0\"><p style=\"font-size:18px\">" +
            System.Net.WebUtility.HtmlEncode(message) + "</p></body></html>",
            error is null ? 200 : 400);
    }

    private static string LoadEmbedded(string fileName)
    {
        var assembly = typeof(AppHost).Assembly;
        var resource = assembly.GetManifestResourceNames()
            .Single(name => name.EndsWith("Overlay." + fileName, StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(resource)!;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    public async ValueTask DisposeAsync()
    {
        await Platforms.DisposeAsync().ConfigureAwait(false);
        await Server.DisposeAsync().ConfigureAwait(false);
        await Hub.DisposeAsync().ConfigureAwait(false);
        await Pipeline.DisposeAsync().ConfigureAwait(false);
        await Store.DisposeAsync().ConfigureAwait(false);
        _httpClient.Dispose();
    }
}

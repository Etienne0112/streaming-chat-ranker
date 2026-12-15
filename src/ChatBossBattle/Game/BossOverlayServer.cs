using System.Text;
using StreamingChatRanker.Core.Net;

namespace ChatBossBattle.Game;

/// <summary>
/// Serves the OBS boss overlay on this computer only:
/// /overlay (the page), /api/state (what the page polls), /api/style (how the page looks),
/// /assets/{file} (boss images), /health.
/// </summary>
public sealed class BossOverlayServer : IAsyncDisposable
{
    public const int DefaultPort = 17895;
    private const string AssetPrefix = "/assets/";
    private const string OverlayResourceName = "ChatBossBattle.Overlay.overlay.html";

    private readonly LocalHttpServer _server = new();
    private readonly BossAssetManager _assets;

    /// <param name="stateProvider">The fight right now; carries the style revision the page watches.</param>
    /// <param name="styleProvider">The saved look, already in the shape the page reads.</param>
    public BossOverlayServer(Func<BossState> stateProvider, Func<object> styleProvider, BossAssetManager assets)
    {
        ArgumentNullException.ThrowIfNull(stateProvider);
        ArgumentNullException.ThrowIfNull(styleProvider);
        _assets = assets ?? throw new ArgumentNullException(nameof(assets));
        var overlayHtml = LoadOverlayHtml();

        _server.MapGet("/", _ => LocalResponse.Html(overlayHtml));
        _server.MapGet("/overlay", _ => LocalResponse.Html(overlayHtml));
        _server.MapGet("/api/state", _ => LocalResponse.Json(stateProvider()));
        _server.MapGet("/api/style", _ => LocalResponse.Json(styleProvider()));
        _server.MapGet("/health", _ => LocalResponse.Text("ok"));
        _server.MapGetPrefix(AssetPrefix, ServeAssetAsync);
    }

    /// <summary>The port asked for in <see cref="Start"/>.</summary>
    public int PreferredPort { get; private set; }

    /// <summary>The port actually opened; differs from the preferred one when that was taken.</summary>
    public int Port => _server.Port;

    public string BaseUrl => _server.BaseUrl;

    /// <summary>The address to paste into an OBS browser source.</summary>
    public string OverlayUrl => _server.BaseUrl + "overlay";

    public void Start(int preferredPort = DefaultPort)
    {
        PreferredPort = preferredPort;
        _server.Start(preferredPort);
    }

    private async Task<LocalResponse> ServeAssetAsync(LocalRequest request, CancellationToken cancellationToken)
    {
        string requestedName;
        try
        {
            requestedName = Uri.UnescapeDataString(request.Path[AssetPrefix.Length..]);
        }
        catch (UriFormatException)
        {
            return LocalResponse.NotFound();
        }

        // Only a bare image file name inside the asset folder is ever read from disk.
        if (!_assets.TryResolveExisting(requestedName, out var fullPath))
        {
            return LocalResponse.NotFound();
        }

        var contentType = BossAssetManager.ContentTypeFor(fullPath);
        if (contentType.Length == 0)
        {
            return LocalResponse.NotFound();
        }

        try
        {
            var body = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
            // Imported images get a new name each time, so a name's content never changes.
            return LocalResponse.Bytes(body, contentType, cacheable: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return LocalResponse.NotFound();
        }
    }

    private static string LoadOverlayHtml()
    {
        using var stream = typeof(BossOverlayServer).Assembly.GetManifestResourceStream(OverlayResourceName)
                           ?? throw new InvalidOperationException("오버레이 화면 리소스를 찾을 수 없습니다. 앱을 다시 내려받아 주세요.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    public ValueTask DisposeAsync() => _server.DisposeAsync();
}

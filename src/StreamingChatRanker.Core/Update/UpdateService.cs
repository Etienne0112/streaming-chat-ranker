using System.Diagnostics;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

namespace StreamingChatRanker.Core.Update;

public sealed record UpdateInfo(
    Version Version,
    string Title,
    string Notes,
    string DownloadUrl,
    string AssetName,
    long Size,
    string Sha256,
    string PageUrl);

/// <summary>
/// Looks at the latest GitHub release and can replace the running exe with it,
/// so streamers never have to visit GitHub.
/// </summary>
public sealed class UpdateService
{
    public const string Repository = "Etienne0112/streaming-chat-ranker";

    private readonly HttpClient _httpClient;
    private readonly Version _currentVersion;
    private readonly string _assetPrefix;

    /// <param name="assetPrefix">Release file names start with this, e.g. "StreamingChatRanker-".</param>
    public UpdateService(Version currentVersion, string assetPrefix, HttpMessageHandler? handler = null)
    {
        _currentVersion = currentVersion;
        _assetPrefix = assetPrefix;
        _httpClient = handler is null ? new HttpClient() : new HttpClient(handler, true);
        _httpClient.Timeout = TimeSpan.FromMinutes(10);
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd($"StreamingChatRanker/{currentVersion.ToString(3)}");
        _httpClient.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    public static string ReleasesPage => $"https://github.com/{Repository}/releases/latest";

    /// <summary>Returns the newer release, or null when this version is the latest.</summary>
    public async Task<UpdateInfo?> CheckAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var document = await _httpClient
            .GetFromJsonAsync<JsonDocument>(
                $"https://api.github.com/repos/{Repository}/releases/latest",
                timeout.Token)
            .ConfigureAwait(false);
        return document is null ? null : ParseRelease(document.RootElement, _currentVersion, _assetPrefix);
    }

    public static UpdateInfo? ParseRelease(JsonElement release, Version currentVersion, string assetPrefix)
    {
        if (release.ValueKind != JsonValueKind.Object ||
            !TryParseVersion(ReadString(release, "tag_name"), out var version) ||
            version <= currentVersion ||
            !release.TryGetProperty("assets", out var assets) ||
            assets.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var asset in assets.EnumerateArray())
        {
            var name = ReadString(asset, "name");
            if (!name.StartsWith(assetPrefix, StringComparison.OrdinalIgnoreCase) ||
                !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var url = ReadString(asset, "browser_download_url");
            if (!url.StartsWith($"https://github.com/{Repository}/releases/download/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var digest = ReadString(asset, "digest");
            var sha256 = digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                ? digest["sha256:".Length..].Trim().ToLowerInvariant()
                : string.Empty;
            var size = asset.TryGetProperty("size", out var sizeValue) && sizeValue.TryGetInt64(out var parsedSize)
                ? parsedSize
                : 0;
            return new UpdateInfo(
                version,
                ReadString(release, "name"),
                ReadString(release, "body"),
                url,
                name,
                size,
                sha256,
                ReadString(release, "html_url"));
        }

        return null;
    }

    public static bool TryParseVersion(string tag, out Version version)
    {
        var text = tag.Trim().TrimStart('v', 'V');
        var cut = text.IndexOfAny(['-', '+']);
        if (cut > 0)
        {
            text = text[..cut];
        }

        if (Version.TryParse(text, out var parsed))
        {
            version = new Version(parsed.Major, parsed.Minor, Math.Max(0, parsed.Build));
            return true;
        }

        version = new Version(0, 0, 0);
        return false;
    }

    /// <summary>Downloads the new exe next to the data folder and checks it against the release's hash.</summary>
    public async Task<string> DownloadAsync(
        UpdateInfo update,
        string downloadDirectory,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(downloadDirectory);
        var target = Path.Combine(downloadDirectory, Path.GetFileName(update.AssetName));
        var partial = target + ".part";

        using (var response = await _httpClient
                   .GetAsync(update.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                   .ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? update.Size;
            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var file = File.Create(partial);
            var buffer = new byte[128 * 1024];
            long received = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                received += read;
                if (total > 0)
                {
                    progress?.Report(Math.Min(1d, (double)received / total));
                }
            }
        }

        if (update.Sha256.Length > 0)
        {
            await using var check = File.OpenRead(partial);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(check, cancellationToken).ConfigureAwait(false))
                .ToLowerInvariant();
            if (hash != update.Sha256)
            {
                check.Close();
                File.Delete(partial);
                throw new InvalidOperationException("받은 파일이 릴리스에 올라온 것과 달라요. 다시 해 주세요.");
            }
        }

        File.Move(partial, target, true);
        return target;
    }

    /// <summary>
    /// Starts a small script that waits for this app to close, swaps the exe and starts the new one.
    /// The caller must exit right after this returns true.
    /// </summary>
    public static bool StartSwap(string newExePath, string currentExePath, int currentProcessId)
    {
        if (!File.Exists(newExePath) || !File.Exists(currentExePath))
        {
            return false;
        }

        var directory = Path.GetDirectoryName(currentExePath)!;
        try
        {
            // Fails early when the app sits in a folder this user cannot write to.
            var probe = Path.Combine(directory, ".update-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        var backup = currentExePath + ".old";
        var script = Path.Combine(Path.GetTempPath(), $"scr-update-{Guid.NewGuid():N}.cmd");
        File.WriteAllText(
            script,
            "@echo off\r\n" +
            "chcp 65001 >nul\r\n" +
            ":wait\r\n" +
            $"tasklist /FI \"PID eq {currentProcessId}\" 2>nul | find \"{currentProcessId}\" >nul\r\n" +
            "if not errorlevel 1 (\r\n" +
            "  timeout /t 1 /nobreak >nul\r\n" +
            "  goto wait\r\n" +
            ")\r\n" +
            $"move /y \"{currentExePath}\" \"{backup}\" >nul\r\n" +
            $"copy /y \"{newExePath}\" \"{currentExePath}\" >nul\r\n" +
            "if errorlevel 1 (\r\n" +
            $"  move /y \"{backup}\" \"{currentExePath}\" >nul\r\n" +
            ") else (\r\n" +
            $"  del /q \"{backup}\" >nul 2>nul\r\n" +
            $"  del /q \"{newExePath}\" >nul 2>nul\r\n" +
            ")\r\n" +
            $"start \"\" \"{currentExePath}\"\r\n" +
            "del /q \"%~f0\" >nul 2>nul\r\n",
            new System.Text.UTF8Encoding(false));

        Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{script}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            WorkingDirectory = directory
        });
        return true;
    }

    private static string ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
}

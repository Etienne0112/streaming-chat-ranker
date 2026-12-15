using System.Text.Json;
using StreamingChatRanker.Core.Platforms;

namespace StreamingChatRanker.Core.Auth;

/// <summary>
/// The public identifiers the official (login) connections need. None of these is a secret:
/// client secrets live only on the relay server and never ship inside the app.
/// </summary>
public sealed class OfficialApiConfig
{
    /// <summary>CHZZK developer center application client ID.</summary>
    public string ChzzkClientId { get; set; } = string.Empty;

    /// <summary>Base URL of the token relay (see /relay). It keeps the CHZZK client secret.</summary>
    public string RelayUrl { get; set; } = string.Empty;

    /// <summary>Twitch developer console application client ID (client type: Public).</summary>
    public string TwitchClientId { get; set; } = string.Empty;

    /// <summary>
    /// Values baked into a release build. Empty until the applications are registered;
    /// while empty, the official option is shown as "준비 중".
    /// </summary>
    public static OfficialApiConfig BuiltIn() => new()
    {
        ChzzkClientId = string.Empty,
        RelayUrl = string.Empty,
        TwitchClientId = string.Empty
    };

    /// <summary>
    /// Developers can test their own registrations by placing official-api.json in the data folder.
    /// </summary>
    public static OfficialApiConfig Load(string dataDirectory)
    {
        var config = BuiltIn();
        var path = Path.Combine(dataDirectory, "official-api.json");
        if (!File.Exists(path))
        {
            return config;
        }

        try
        {
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var overrides = JsonSerializer.Deserialize<OfficialApiConfig>(File.ReadAllText(path), options);
            if (overrides is null)
            {
                return config;
            }

            if (!string.IsNullOrWhiteSpace(overrides.ChzzkClientId))
            {
                config.ChzzkClientId = overrides.ChzzkClientId.Trim();
            }

            if (!string.IsNullOrWhiteSpace(overrides.RelayUrl))
            {
                config.RelayUrl = overrides.RelayUrl.Trim();
            }

            if (!string.IsNullOrWhiteSpace(overrides.TwitchClientId))
            {
                config.TwitchClientId = overrides.TwitchClientId.Trim();
            }
        }
        catch (Exception exception) when (exception is JsonException or IOException)
        {
            // A broken override file must not stop the app; the built-in values stay.
        }

        return config;
    }

    public string RelayBase => RelayUrl.TrimEnd('/');

    public bool IsReady(StreamPlatform platform) => platform switch
    {
        StreamPlatform.Chzzk => ChzzkClientId.Length > 0 &&
                                Uri.TryCreate(RelayUrl, UriKind.Absolute, out var relay) &&
                                relay.Scheme == Uri.UriSchemeHttps,
        StreamPlatform.Twitch => TwitchClientId.Length > 0,
        _ => false
    };

    /// <summary>Why the official option cannot be chosen yet, or null when it can.</summary>
    public string? NotReadyReason(StreamPlatform platform) => platform switch
    {
        StreamPlatform.YouTube => "유튜브는 비공식 연결만 지원합니다.",
        StreamPlatform.Soop => "SOOP 공식 연결은 SOOP의 사용 심사가 끝난 뒤 제공됩니다.",
        _ when IsReady(platform) => null,
        _ => "공식 연결은 준비 중입니다. 다음 업데이트에서 열립니다."
    };
}

public sealed record OAuthToken(
    string AccessToken,
    string RefreshToken,
    DateTimeOffset ExpiresAt,
    string UserId = "",
    string UserName = "");

/// <summary>Encrypts saved logins for the current Windows user. The WPF app supplies DPAPI.</summary>
public interface ISecretProtector
{
    byte[] Protect(byte[] plain);
    byte[] Unprotect(byte[] encrypted);
}

/// <summary>Keeps login tokens in one encrypted file.</summary>
public sealed class TokenStore
{
    private readonly object _gate = new();
    private readonly string _path;
    private readonly ISecretProtector _protector;
    private Dictionary<string, OAuthToken> _tokens;

    public TokenStore(string dataDirectory, ISecretProtector protector)
    {
        Directory.CreateDirectory(dataDirectory);
        _path = Path.Combine(dataDirectory, "logins.dat");
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
        _tokens = Load();
    }

    public event EventHandler<StreamPlatform>? Changed;

    public OAuthToken? Get(StreamPlatform platform)
    {
        lock (_gate)
        {
            return _tokens.GetValueOrDefault(PlatformInfo.Id(platform));
        }
    }

    public void Set(StreamPlatform platform, OAuthToken token)
    {
        lock (_gate)
        {
            _tokens[PlatformInfo.Id(platform)] = token;
            Save();
        }

        Changed?.Invoke(this, platform);
    }

    public void Remove(StreamPlatform platform)
    {
        lock (_gate)
        {
            if (!_tokens.Remove(PlatformInfo.Id(platform)))
            {
                return;
            }

            Save();
        }

        Changed?.Invoke(this, platform);
    }

    private Dictionary<string, OAuthToken> Load()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return new Dictionary<string, OAuthToken>(StringComparer.Ordinal);
            }

            var plain = _protector.Unprotect(File.ReadAllBytes(_path));
            return JsonSerializer.Deserialize<Dictionary<string, OAuthToken>>(plain)
                   ?? new Dictionary<string, OAuthToken>(StringComparer.Ordinal);
        }
        catch (Exception)
        {
            // Unreadable (other Windows user, damaged file): the streamer simply logs in again.
            return new Dictionary<string, OAuthToken>(StringComparer.Ordinal);
        }
    }

    private void Save()
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(_tokens);
        var temporary = _path + ".tmp";
        File.WriteAllBytes(temporary, _protector.Protect(plain));
        File.Move(temporary, _path, true);
    }
}

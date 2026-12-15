using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using StreamingChatRanker.Core.Net;
using StreamingChatRanker.Core.Platforms;
using StreamingChatRanker.Core.Stats;

namespace StreamingChatRanker.Core.Hub;

public sealed record HubAppInfo(string Name, string Developer, string Description, string Website);

public sealed class RegisteredApp
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string Developer { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Website { get; set; } = string.Empty;

    /// <summary>SHA-256 of the token. The token itself is only ever held by the app.</summary>
    public string TokenHash { get; set; } = string.Empty;

    public DateTimeOffset ApprovedAt { get; set; }
    public DateTimeOffset? LastConnectedAt { get; set; }
}

public sealed record ConnectedAppView(
    string Id,
    string Name,
    string Developer,
    string Description,
    string Website,
    DateTimeOffset ApprovedAt,
    DateTimeOffset? LastConnectedAt,
    int Connections,
    IReadOnlyList<string> Subscriptions);

/// <summary>An app asking to connect for the first time. The UI calls Approve or Deny.</summary>
public sealed class ApprovalRequest(HubAppInfo app, string origin)
{
    private readonly TaskCompletionSource<bool> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public HubAppInfo App { get; } = app;

    /// <summary>The web page that asked, or empty when a program on this computer asked.</summary>
    public string Origin { get; } = origin;

    public Task<bool> Decision => _completion.Task;
    public void Approve() => _completion.TrySetResult(true);
    public void Deny() => _completion.TrySetResult(false);
}

/// <summary>
/// The local hub other programs connect to (ws://127.0.0.1:PORT/hub). An app must be approved
/// once by the streamer; after that it presents its token and subscribes to events.
/// </summary>
public sealed class HubService : IAsyncDisposable
{
    public const int ProtocolVersion = 1;
    public static readonly IReadOnlyList<string> EventNames = ["chat", "ranking", "status"];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly object _gate = new();
    private readonly string _appsPath;
    private readonly string _appVersion;
    private readonly Func<RankingPeriod, int, string?, RankingSnapshot> _ranking;
    private readonly Func<IReadOnlyList<ConnectionStatus>> _statuses;
    private readonly List<RegisteredApp> _apps;
    private readonly HashSet<HubConnection> _connections = [];
    private readonly SemaphoreSlim _approvalGate = new(1, 1);

    public HubService(
        string dataDirectory,
        string appVersion,
        Func<RankingPeriod, int, string?, RankingSnapshot> ranking,
        Func<IReadOnlyList<ConnectionStatus>> statuses)
    {
        Directory.CreateDirectory(dataDirectory);
        _appsPath = Path.Combine(dataDirectory, "apps.json");
        _appVersion = appVersion;
        _ranking = ranking;
        _statuses = statuses;
        _apps = LoadApps();
    }

    /// <summary>Raised when an app asks for approval. With no handler, every request is denied.</summary>
    public event EventHandler<ApprovalRequest>? ApprovalRequested;

    /// <summary>Raised when an app is approved, removed, connects or disconnects.</summary>
    public event EventHandler? AppsChanged;

    public IReadOnlyList<ConnectedAppView> GetApps()
    {
        lock (_gate)
        {
            return _apps
                .Select(app =>
                {
                    var live = _connections.Where(connection => connection.App?.Id == app.Id).ToArray();
                    return new ConnectedAppView(
                        app.Id,
                        app.Name,
                        app.Developer,
                        app.Description,
                        app.Website,
                        app.ApprovedAt,
                        app.LastConnectedAt,
                        live.Length,
                        live.SelectMany(connection => connection.Subscriptions).Distinct().Order().ToArray());
                })
                .OrderByDescending(app => app.Connections > 0)
                .ThenBy(app => app.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
    }

    /// <summary>Removes an app and drops its live connections. It must ask for approval again.</summary>
    public void Revoke(string appId)
    {
        HubConnection[] toClose;
        lock (_gate)
        {
            if (_apps.RemoveAll(app => app.Id == appId) == 0)
            {
                return;
            }

            SaveAppsLocked();
            toClose = _connections.Where(connection => connection.App?.Id == appId).ToArray();
        }

        foreach (var connection in toClose)
        {
            connection.Abort();
        }

        AppsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void PublishChat(ProcessedChat processed)
    {
        var chat = processed.Chat;
        Publish("chat", new
        {
            platform = PlatformInfo.Id(chat.Platform),
            userId = chat.UserId,
            userKey = chat.UserKey,
            nickname = chat.Nickname,
            // A chat the platform hid (blinded) is reported without its words.
            text = chat.IsHidden ? string.Empty : chat.Text,
            time = processed.ReceivedAt.ToUnixTimeMilliseconds(),
            isStreamer = chat.IsStreamer,
            isModerator = chat.IsModerator,
            hidden = chat.IsHidden,
            counted = processed.Counted,
            reason = VerdictId(processed.Verdict)
        });
    }

    public void PublishRanking(RankingSnapshot snapshot) => Publish("ranking", RankingPayload(snapshot));

    public void PublishStatus() => Publish("status", StatusPayload());

    public static object RankingPayload(RankingSnapshot snapshot) => new
    {
        period = snapshot.Period,
        dateKey = snapshot.DateKey,
        rangeStart = snapshot.RangeStart,
        totalMessages = snapshot.TotalMessages,
        participantCount = snapshot.ParticipantCount,
        revision = snapshot.Revision,
        rankings = snapshot.Rankings.Select(row => new
        {
            rank = row.Rank,
            userKey = row.UserKey,
            platform = row.Platform,
            nickname = row.Nickname,
            count = row.Count
        })
    };

    public object StatusPayload() => new
    {
        app = "Streaming Chat Ranker",
        version = _appVersion,
        platforms = _statuses().Select(status => new
        {
            platform = PlatformInfo.Id(status.Platform),
            mode = PlatformInfo.ModeId(status.Mode),
            state = StateId(status.State),
            summary = status.Summary,
            channelName = status.ChannelName ?? string.Empty
        })
    };

    public static string StateId(ConnectionState state) => state switch
    {
        ConnectionState.Stopped => "stopped",
        ConnectionState.Connecting => "connecting",
        ConnectionState.WaitingForLive => "waiting",
        ConnectionState.Connected => "connected",
        ConnectionState.Reconnecting => "reconnecting",
        ConnectionState.NeedsLogin => "needs_login",
        _ => "error"
    };

    private static string VerdictId(ChatVerdict verdict) => verdict switch
    {
        ChatVerdict.Counted => "counted",
        ChatVerdict.CountingPaused => "paused",
        ChatVerdict.Streamer => "streamer",
        ChatVerdict.Hidden => "hidden",
        ChatVerdict.ExcludedName => "excluded",
        _ => "cooldown"
    };

    private void Publish(string eventName, object data)
    {
        HubConnection[] targets;
        lock (_gate)
        {
            if (_connections.Count == 0)
            {
                return;
            }

            targets = _connections
                .Where(connection => connection.App is not null && connection.Subscriptions.Contains(eventName))
                .ToArray();
        }

        if (targets.Length == 0)
        {
            return;
        }

        var json = JsonSerializer.Serialize(new { type = "event", @event = eventName, data }, JsonOptions);
        foreach (var connection in targets)
        {
            connection.Send(json);
        }
    }

    /// <summary>Serves one WebSocket connection until it closes. Map this to /hub.</summary>
    public async Task HandleSocketAsync(WebSocket socket, LocalRequest request, CancellationToken cancellationToken)
    {
        using var connection = new HubConnection(socket, request.Origin);
        lock (_gate)
        {
            _connections.Add(connection);
        }

        // Cancelled when this connection ends, so an approval nobody waits for any more is withdrawn.
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var sendTask = connection.RunSendLoopAsync(cancellationToken);
        try
        {
            connection.Send(JsonSerializer.Serialize(new
            {
                type = "hello",
                data = new
                {
                    app = "Streaming Chat Ranker",
                    version = _appVersion,
                    protocol = ProtocolVersion,
                    events = EventNames
                }
            }, JsonOptions));

            var buffer = new byte[8 * 1024];
            while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                using var payload = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close || payload.Length > 64 * 1024)
                    {
                        return;
                    }

                    payload.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                if (result.MessageType != WebSocketMessageType.Text)
                {
                    continue;
                }

                HandleMessage(
                    connection,
                    Encoding.UTF8.GetString(payload.GetBuffer(), 0, (int)payload.Length),
                    lifetime.Token);
            }
        }
        catch (Exception exception) when (exception is WebSocketException or IOException or OperationCanceledException)
        {
            // The app went away.
        }
        finally
        {
            bool wasApp;
            lock (_gate)
            {
                _connections.Remove(connection);
                wasApp = connection.App is not null;
            }

            lifetime.Cancel();
            if (connection.Approval is { } approval)
            {
                try
                {
                    await approval.ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Withdrawn with the connection.
                }
            }

            connection.Complete();
            try
            {
                await sendTask.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The send loop ends with the socket.
            }

            if (wasApp)
            {
                AppsChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    private void HandleMessage(HubConnection connection, string text, CancellationToken cancellationToken)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            connection.Send(Error(null, string.Empty, "bad_request", "JSON 형식이 아닙니다."));
            return;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                connection.Send(Error(null, string.Empty, "bad_request", "JSON 객체를 보내야 합니다."));
                return;
            }

            var id = root.TryGetProperty("id", out var idValue) ? idValue.Clone() : (JsonElement?)null;
            var type = ReadString(root, "type");

            switch (type)
            {
                case "ping":
                    connection.Send(Result(id, type, new { time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }));
                    return;

                case "auth.request":
                    if (connection.Approval is { IsCompleted: false })
                    {
                        connection.Send(Error(id, type, "busy", "이미 연동 요청을 처리하는 중입니다."));
                        return;
                    }

                    // Waits for the streamer in the background, so this connection keeps being read
                    // and a client that goes away meanwhile is noticed.
                    connection.Approval = HandleAuthRequestAsync(connection, id, root.Clone(), cancellationToken);
                    return;

                case "auth":
                    HandleAuth(connection, id, ReadString(root, "token"));
                    return;
            }

            if (connection.App is null)
            {
                connection.Send(Error(id, type, "unauthorized", "먼저 auth 요청으로 인증해야 합니다."));
                return;
            }

            switch (type)
            {
                case "subscribe":
                case "unsubscribe":
                    var names = ReadStringArray(root, "events").Where(EventNames.Contains).ToArray();
                    lock (_gate)
                    {
                        foreach (var name in names)
                        {
                            if (type == "subscribe")
                            {
                                connection.Subscriptions.Add(name);
                            }
                            else
                            {
                                connection.Subscriptions.Remove(name);
                            }
                        }
                    }

                    string[] current;
                    lock (_gate)
                    {
                        current = [.. connection.Subscriptions.Order()];
                    }

                    connection.Send(Result(id, type, new { events = current }));
                    AppsChanged?.Invoke(this, EventArgs.Empty);
                    return;

                case "ranking.get":
                    RankingPeriods.TryParse(ReadString(root, "period"), out var period);
                    var top = root.TryGetProperty("top", out var topValue) && topValue.TryGetInt32(out var parsedTop)
                        ? Math.Clamp(parsedTop, 1, 1_000)
                        : 10;
                    var platform = ReadString(root, "platform");
                    var snapshot = _ranking(
                        period,
                        top,
                        PlatformInfo.TryParse(platform, out var parsedPlatform) ? PlatformInfo.Id(parsedPlatform) : null);
                    connection.Send(Result(id, type, RankingPayload(snapshot)));
                    return;

                case "status.get":
                    connection.Send(Result(id, type, StatusPayload()));
                    return;

                default:
                    connection.Send(Error(id, type, "unknown_request", "알 수 없는 요청입니다."));
                    return;
            }
        }
    }

    private async Task HandleAuthRequestAsync(
        HubConnection connection,
        JsonElement? id,
        JsonElement root,
        CancellationToken cancellationToken)
    {
        var appElement = root.TryGetProperty("app", out var value) && value.ValueKind == JsonValueKind.Object
            ? value
            : default;
        var info = new HubAppInfo(
            Limit(ReadString(appElement, "name"), 40),
            Limit(ReadString(appElement, "developer"), 40),
            Limit(ReadString(appElement, "description"), 200),
            Limit(ReadString(appElement, "website"), 200));
        if (info.Name.Length == 0 || info.Developer.Length == 0)
        {
            connection.Send(Error(id, "auth.request", "bad_request", "app.name과 app.developer가 필요합니다."));
            return;
        }

        var handler = ApprovalRequested;
        if (handler is null || connection.DeniedCount >= 3)
        {
            connection.Send(Error(id, "auth.request", "denied", "지금은 연동 요청을 받을 수 없습니다."));
            return;
        }

        // One approval window at a time, whatever the number of apps asking.
        if (!await _approvalGate.WaitAsync(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false))
        {
            connection.Send(Error(id, "auth.request", "busy", "다른 연동 요청을 처리하는 중입니다. 잠시 후 다시 시도하세요."));
            return;
        }

        bool approved;
        try
        {
            var request = new ApprovalRequest(info, connection.Origin);
            handler.Invoke(this, request);
            try
            {
                approved = await request.Decision
                    .WaitAsync(TimeSpan.FromSeconds(120), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                request.Deny();
                connection.Send(Error(id, "auth.request", "timeout", "승인 대기 시간이 지났습니다."));
                return;
            }
            catch (OperationCanceledException)
            {
                // The app went away before the streamer answered: take the question back.
                request.Deny();
                throw;
            }
        }
        finally
        {
            _approvalGate.Release();
        }

        if (!approved)
        {
            connection.DeniedCount++;
            connection.Send(Error(id, "auth.request", "denied", "스트리머가 연동을 거절했습니다."));
            return;
        }

        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
        RegisteredApp app;
        lock (_gate)
        {
            // Approving the same app again replaces its old token.
            _apps.RemoveAll(existing =>
                string.Equals(existing.Name, info.Name, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(existing.Developer, info.Developer, StringComparison.OrdinalIgnoreCase));
            app = new RegisteredApp
            {
                Name = info.Name,
                Developer = info.Developer,
                Description = info.Description,
                Website = info.Website,
                TokenHash = HashToken(token),
                ApprovedAt = DateTimeOffset.Now,
                LastConnectedAt = DateTimeOffset.Now
            };
            _apps.Add(app);
            SaveAppsLocked();
            connection.App = app;
        }

        connection.Send(Result(id, "auth.request", new { token, app = new { id = app.Id, name = app.Name } }));
        AppsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void HandleAuth(HubConnection connection, JsonElement? id, string token)
    {
        RegisteredApp? app = null;
        if (token.Length > 0)
        {
            var hash = HashToken(token);
            lock (_gate)
            {
                app = _apps.FirstOrDefault(candidate => CryptographicOperations.FixedTimeEquals(
                    Encoding.ASCII.GetBytes(candidate.TokenHash),
                    Encoding.ASCII.GetBytes(hash)));
                if (app is not null)
                {
                    app.LastConnectedAt = DateTimeOffset.Now;
                    SaveAppsLocked();
                    connection.App = app;
                }
            }
        }

        if (app is null)
        {
            connection.Send(Error(id, "auth", "unauthorized", "토큰이 올바르지 않습니다. auth.request로 다시 승인받으세요."));
            return;
        }

        connection.Send(Result(id, "auth", new { app = new { id = app.Id, name = app.Name } }));
        AppsChanged?.Invoke(this, EventArgs.Empty);
    }

    private static string Result(JsonElement? id, string request, object data) =>
        JsonSerializer.Serialize(new { type = "result", id, request, ok = true, data }, JsonOptions);

    private static string Error(JsonElement? id, string request, string code, string message) =>
        JsonSerializer.Serialize(
            new { type = "result", id, request, ok = false, error = new { code, message } },
            JsonOptions);

    private static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    private static string Limit(string value, int length)
    {
        var cleaned = new string(value.Where(character => !char.IsControl(character)).ToArray()).Trim();
        return cleaned.Length <= length ? cleaned : cleaned[..length];
    }

    private static string ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static IEnumerable<string> ReadStringArray(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return value.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString() ?? string.Empty)
            .ToArray();
    }

    private List<RegisteredApp> LoadApps()
    {
        try
        {
            return File.Exists(_appsPath)
                ? JsonSerializer.Deserialize<List<RegisteredApp>>(File.ReadAllBytes(_appsPath), JsonOptions) ?? []
                : [];
        }
        catch (Exception exception) when (exception is JsonException or IOException)
        {
            return [];
        }
    }

    private void SaveAppsLocked()
    {
        try
        {
            var temporary = _appsPath + ".tmp";
            File.WriteAllBytes(
                temporary,
                JsonSerializer.SerializeToUtf8Bytes(
                    _apps,
                    new JsonSerializerOptions(JsonOptions) { WriteIndented = true }));
            File.Move(temporary, _appsPath, true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The list stays correct in memory and is written again on the next change.
        }
    }

    public ValueTask DisposeAsync()
    {
        HubConnection[] connections;
        lock (_gate)
        {
            connections = [.. _connections];
        }

        foreach (var connection in connections)
        {
            connection.Abort();
        }

        _approvalGate.Dispose();
        return ValueTask.CompletedTask;
    }

    private sealed class HubConnection(WebSocket socket, string origin) : IDisposable
    {
        private readonly Channel<string> _outgoing = Channel.CreateBounded<string>(
            new BoundedChannelOptions(2_000) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });

        public string Origin { get; } = origin;
        public RegisteredApp? App { get; set; }
        public HashSet<string> Subscriptions { get; } = new(StringComparer.Ordinal);
        public int DeniedCount { get; set; }

        /// <summary>The approval this connection is waiting for, if any.</summary>
        public Task? Approval { get; set; }

        public void Send(string json) => _outgoing.Writer.TryWrite(json);

        public void Complete() => _outgoing.Writer.TryComplete();

        public void Abort()
        {
            try
            {
                socket.Abort();
            }
            catch (Exception)
            {
                // Already closed.
            }
        }

        public async Task RunSendLoopAsync(CancellationToken cancellationToken)
        {
            try
            {
                await foreach (var json in _outgoing.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (socket.State != WebSocketState.Open)
                    {
                        return;
                    }

                    await socket.SendAsync(
                        Encoding.UTF8.GetBytes(json),
                        WebSocketMessageType.Text,
                        true,
                        cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is WebSocketException or IOException or OperationCanceledException)
            {
                // The app went away.
            }
        }

        public void Dispose() => _outgoing.Writer.TryComplete();
    }
}

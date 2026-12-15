using System.Text.Json;
using StreamingChatRanker.Core.Platforms;

namespace StreamingChatRanker.Core.Stats;

public sealed record LegacyImportResult(int Days, int Users, long Messages);

/// <summary>
/// Brings the rankings and settings of CHZZK Chat Ranker 1.x into the new data folder.
/// The old folder is only read, never changed, so it stays as a backup.
/// </summary>
public static class LegacyImport
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static string DefaultLegacyDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ChzzkChatRanker");

    public static LegacyImportResult? TryImport(string legacyDirectory, string dataDirectory)
    {
        var legacyFile = Path.Combine(legacyDirectory, "chat-stats.json");
        var settingsPath = Path.Combine(dataDirectory, "settings.json");
        if (!File.Exists(legacyFile) || File.Exists(settingsPath))
        {
            return null;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(File.ReadAllBytes(legacyFile));
        }
        catch (Exception exception) when (exception is JsonException or IOException)
        {
            return null;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var daysDirectory = Path.Combine(dataDirectory, "days");
            Directory.CreateDirectory(daysDirectory);
            var totals = new TotalsFile();
            var dayCount = 0;

            if (root.TryGetProperty("days", out var days) && days.ValueKind == JsonValueKind.Object)
            {
                foreach (var dayProperty in days.EnumerateObject().OrderBy(item => item.Name, StringComparer.Ordinal))
                {
                    if (!DateOnly.TryParseExact(dayProperty.Name, "yyyy-MM-dd", out _) ||
                        dayProperty.Value.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var day = new DayFile
                    {
                        DateKey = dayProperty.Name,
                        FirstMessageAt = ReadDate(dayProperty.Value, "firstMessageAt"),
                        LastMessageAt = ReadDate(dayProperty.Value, "lastMessageAt")
                    };

                    if (dayProperty.Value.TryGetProperty("users", out var users) &&
                        users.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var userProperty in users.EnumerateObject())
                        {
                            var count = ReadLong(userProperty.Value, "count");
                            if (count <= 0)
                            {
                                continue;
                            }

                            var user = new UserCount
                            {
                                Nickname = ReadString(userProperty.Value, "nickname"),
                                Count = count,
                                LastChatAt = ReadDate(userProperty.Value, "lastChatAt") ?? default
                            };
                            var key = PlatformInfo.Id(StreamPlatform.Chzzk) + ":" + userProperty.Name;
                            day.Users[key] = user;
                            day.TotalMessages += count;

                            if (totals.Users.TryGetValue(key, out var total))
                            {
                                total.Count += count;
                                if (user.LastChatAt >= total.LastChatAt)
                                {
                                    total.LastChatAt = user.LastChatAt;
                                    total.Nickname = user.Nickname;
                                }
                            }
                            else
                            {
                                totals.Users[key] = new UserCount
                                {
                                    Nickname = user.Nickname,
                                    Count = count,
                                    LastChatAt = user.LastChatAt
                                };
                            }
                        }
                    }

                    if (day.Users.Count == 0)
                    {
                        continue;
                    }

                    if (totals.Since.Length == 0)
                    {
                        totals.Since = day.DateKey;
                    }

                    totals.TotalMessages += day.TotalMessages;
                    File.WriteAllBytes(
                        Path.Combine(daysDirectory, day.DateKey + ".json"),
                        JsonSerializer.SerializeToUtf8Bytes(day, JsonOptions));
                    dayCount++;
                }
            }

            File.WriteAllBytes(
                Path.Combine(dataDirectory, "totals.json"),
                JsonSerializer.SerializeToUtf8Bytes(totals, JsonOptions));

            var settings = new AppSettings { ImportedFromV1At = DateTimeOffset.Now };
            if (root.TryGetProperty("config", out var config) && config.ValueKind == JsonValueKind.Object)
            {
                var channel = ReadString(config, "channelInput");
                var chzzk = settings.Platform(StreamPlatform.Chzzk);
                chzzk.Target = channel;
                chzzk.Enabled = channel.Length > 0;
                settings.AutoConnect = ReadBool(config, "autoConnect", true);
                settings.CountingEnabled = ReadBool(config, "rankingEnabled", true);
                settings.SpamProtectionEnabled = ReadBool(config, "spamProtectionEnabled", true);
                settings.SpamCooldownSeconds = ReadDouble(config, "spamCooldownSeconds", 2);
                settings.BatchUpdateSeconds = ReadDouble(config, "batchUpdateSeconds", 1);
            }

            settings.Normalize();
            File.WriteAllBytes(
                settingsPath,
                JsonSerializer.SerializeToUtf8Bytes(
                    settings,
                    new JsonSerializerOptions(JsonOptions) { WriteIndented = true }));

            return new LegacyImportResult(dayCount, totals.Users.Count, totals.TotalMessages);
        }
    }

    private static string ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static long ReadLong(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out var number)
            ? number
            : 0;

    private static double ReadDouble(JsonElement element, string name, double fallback) =>
        element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number &&
        value.TryGetDouble(out var number)
            ? number
            : fallback;

    private static bool ReadBool(JsonElement element, string name, bool fallback) =>
        element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : fallback;

    private static DateTimeOffset? ReadDate(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String &&
        value.TryGetDateTimeOffset(out var date)
            ? date
            : null;
}

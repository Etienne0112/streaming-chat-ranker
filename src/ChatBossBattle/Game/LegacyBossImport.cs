using System.Text.Json;

namespace ChatBossBattle.Game;

/// <summary>
/// Brings the boss settings, images and progress of CHZZK Chat Ranker 1.x into this app's data
/// folder the first time it runs. The old folder is only read, never changed.
/// </summary>
public static class LegacyBossImport
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public static string DefaultLegacyDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ChzzkChatRanker");

    /// <summary>
    /// Imports when boss.json does not exist yet and the old chat-stats.json does. Returns what was
    /// brought over (or what went wrong), or null when there was nothing to do.
    /// </summary>
    public static LegacyImportNote? TryImport(string legacyDirectory, string dataDirectory, DateTimeOffset? now = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(legacyDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        var legacyFile = Path.Combine(legacyDirectory, "chat-stats.json");
        if (File.Exists(Path.Combine(dataDirectory, BossGame.FileName)) || !File.Exists(legacyFile))
        {
            return null;
        }

        var time = now ?? DateTimeOffset.UtcNow;
        var document = new BossDocument();
        var note = new LegacyImportNote { ImportedAt = time };
        document.LegacyImport = note;

        try
        {
            using var legacy = JsonDocument.Parse(ReadWithoutLocking(legacyFile));
            var root = legacy.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("예전 설정 파일의 형식이 예상과 다릅니다.");
            }

            if (root.TryGetProperty("config", out var config) && config.ValueKind == JsonValueKind.Object)
            {
                var settings = document.Settings;
                if (config.TryGetProperty("bossEnabled", out var enabled) &&
                    enabled.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    settings.BossEnabled = enabled.GetBoolean();
                }

                if (config.TryGetProperty("hitAnimationMilliseconds", out var hit) && hit.TryGetDouble(out var hitValue))
                {
                    settings.HitAnimationMilliseconds = (int)Math.Clamp(hitValue, 0, 100_000);
                }

                if (config.TryGetProperty("nextStageDelaySeconds", out var delay) && delay.TryGetDouble(out var delayValue))
                {
                    settings.NextStageDelaySeconds = delayValue;
                }

                if (config.TryGetProperty("batchUpdateSeconds", out var batch) && batch.TryGetDouble(out var batchValue))
                {
                    settings.BatchUpdateSeconds = batchValue;
                }

                if (config.TryGetProperty("bossStages", out var stages) && stages.ValueKind == JsonValueKind.Array)
                {
                    settings.Stages = stages.Deserialize<List<BossStageConfig>>(JsonOptions) ?? settings.Stages;
                }
            }

            if (root.TryGetProperty("bossProgress", out var progress) && progress.ValueKind == JsonValueKind.Object)
            {
                document.Progress = progress.Deserialize<BossProgress>(JsonOptions) ?? document.Progress;
            }
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException or
                                              InvalidOperationException or FormatException)
        {
            // Start with the default bosses and say why; the old folder still has everything.
            document.Settings = new BossSettings();
            document.Progress = new BossProgress();
            note.Problem = exception.Message;
        }

        if (note.Problem.Length == 0)
        {
            CopyImages(legacyDirectory, dataDirectory, note);
        }

        BossGame.NormalizeDocument(document, time);
        var current = document.Settings.Stages.First(stage => stage.Id == document.Progress.CurrentStageId);
        note.StageCount = document.Settings.Stages.Count;
        note.StageNumber = document.Progress.StageNumber;
        note.BossName = current.Name;
        BossGame.WriteDocument(dataDirectory, document);
        return note.Clone();
    }

    private static void CopyImages(string legacyDirectory, string dataDirectory, LegacyImportNote note)
    {
        var source = Path.Combine(legacyDirectory, BossGame.AssetFolderName);
        if (!Directory.Exists(source))
        {
            return;
        }

        var destination = Path.Combine(dataDirectory, BossGame.AssetFolderName);
        Directory.CreateDirectory(destination);
        string[] files;
        try
        {
            files = Directory.GetFiles(source);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            note.FailedImageCount++;
            return;
        }

        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            if (!BossAssetManager.IsSafeFileName(name))
            {
                // Not an image this app could ever show.
                continue;
            }

            try
            {
                var target = Path.Combine(destination, name);
                if (!File.Exists(target))
                {
                    File.Copy(file, target, false);
                }

                note.ImageCount++;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                note.FailedImageCount++;
            }
        }
    }

    /// <summary>Reads the old file even while the old app has it open, without taking a write lock.</summary>
    private static byte[] ReadWithoutLocking(string path)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}

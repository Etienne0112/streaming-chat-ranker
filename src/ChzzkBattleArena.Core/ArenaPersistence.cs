using System.Text.Json;
using ChzzkBattleArena.Core.Models;

namespace ChzzkBattleArena.Core;

public sealed partial class ArenaStore
{
    private static (ArenaDataDocument Document, PersistenceLoadStatus Status) LoadDocument(
        string filePath,
        string backupFilePath)
    {
        if (TryLoad(filePath, out var primary))
        {
            return (primary, PersistenceLoadStatus.LoadedPrimary);
        }

        if (TryLoad(backupFilePath, out var backup))
        {
            return (backup, PersistenceLoadStatus.RecoveredFromBackup);
        }

        return (new ArenaDataDocument(), PersistenceLoadStatus.CreatedNew);
    }

    private static bool TryLoad(string filePath, out ArenaDataDocument document)
    {
        document = new ArenaDataDocument();
        if (!File.Exists(filePath))
        {
            return false;
        }

        try
        {
            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read);
            var loaded = JsonSerializer.Deserialize<ArenaDataDocument>(stream, JsonOptions);
            if (loaded is null)
            {
                return false;
            }

            document = loaded;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void SaveDocumentLocked()
    {
        var temporaryFilePath =
            _filePath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(
                       temporaryFilePath,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       64 * 1024,
                       FileOptions.WriteThrough))
            {
                JsonSerializer.Serialize(stream, _document, JsonOptions);
                stream.Flush(true);
            }

            if (!File.Exists(_filePath))
            {
                File.Move(temporaryFilePath, _filePath);
                return;
            }

            try
            {
                File.Replace(
                    temporaryFilePath,
                    _filePath,
                    _backupFilePath,
                    ignoreMetadataErrors: true);
            }
            catch (PlatformNotSupportedException)
            {
                FallbackReplace(temporaryFilePath);
            }
            catch (IOException)
            {
                FallbackReplace(temporaryFilePath);
            }
        }
        finally
        {
            if (File.Exists(temporaryFilePath))
            {
                try
                {
                    File.Delete(temporaryFilePath);
                }
                catch (IOException)
                {
                    // A later startup safely ignores abandoned uniquely-named temp files.
                }
                catch (UnauthorizedAccessException)
                {
                    // The committed primary file is unaffected.
                }
            }
        }
    }

    private void FallbackReplace(string temporaryFilePath)
    {
        try
        {
            File.Copy(_filePath, _backupFilePath, overwrite: true);
        }
        catch (IOException)
        {
            // The primary replacement remains atomic even if a backup cannot be refreshed.
        }
        catch (UnauthorizedAccessException)
        {
            // The primary replacement remains atomic even if a backup cannot be refreshed.
        }

        File.Move(temporaryFilePath, _filePath, overwrite: true);
    }
}

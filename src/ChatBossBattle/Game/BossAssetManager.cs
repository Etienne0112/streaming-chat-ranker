namespace ChatBossBattle.Game;

/// <summary>Boss images: checks a picked file really is an image, copies it in, and resolves names safely.</summary>
public sealed class BossAssetManager
{
    public const long MaximumAssetBytes = 20 * 1024 * 1024;

    private static readonly HashSet<string> AllowedExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".gif", ".webp" };

    private readonly string _assetDirectory;

    public BossAssetManager(string assetDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assetDirectory);
        _assetDirectory = Path.GetFullPath(assetDirectory);
        Directory.CreateDirectory(_assetDirectory);
    }

    public string AssetDirectory => _assetDirectory;

    /// <summary>Copies a checked image into the asset folder under a new name and returns that name.</summary>
    public string Import(string sourcePath, string stageId, string imageKind)
    {
        var source = ValidateFile(sourcePath);
        var extension = source.Extension.ToLowerInvariant();

        var safeStage = new string((stageId ?? string.Empty).Where(char.IsAsciiLetterOrDigit).Take(16).ToArray());
        if (safeStage.Length == 0)
        {
            safeStage = "stage";
        }

        var safeKind = new string((imageKind ?? string.Empty).Where(char.IsAsciiLetterOrDigit).Take(12).ToArray());
        if (safeKind.Length == 0)
        {
            safeKind = "image";
        }

        var fileName = $"{safeStage}-{safeKind}-{Guid.NewGuid():N}{extension}";
        File.Copy(source.FullName, Path.Combine(_assetDirectory, fileName), false);
        return fileName;
    }

    /// <summary>Throws with a message for the user when the file cannot be used as a boss image.</summary>
    public void Validate(string sourcePath) => ValidateFile(sourcePath);

    /// <summary>
    /// A plain file name with an image extension: no folders, no "..", no drive or stream markers.
    /// Only such names are stored, copied or served.
    /// </summary>
    public static bool IsSafeFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Length > 200)
        {
            return false;
        }

        if (!string.Equals(fileName, Path.GetFileName(fileName), StringComparison.Ordinal) ||
            fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            fileName.StartsWith('.') ||
            fileName.EndsWith('.') ||
            fileName.EndsWith(' '))
        {
            return false;
        }

        return AllowedExtensions.Contains(Path.GetExtension(fileName));
    }

    /// <summary>The content type to serve an image with, or empty when the name is not an image.</summary>
    public static string ContentTypeFor(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        _ => string.Empty
    };

    /// <summary>The full path of a stored image, or empty when the name is not safe.</summary>
    public string GetFullPath(string? fileName)
    {
        if (!IsSafeFileName(fileName))
        {
            return string.Empty;
        }

        var fullPath = Path.GetFullPath(Path.Combine(_assetDirectory, fileName!));
        return fullPath.StartsWith(_assetDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            ? fullPath
            : string.Empty;
    }

    /// <summary>Resolves a name asked for over HTTP to an existing image file inside the asset folder.</summary>
    public bool TryResolveExisting(string? requestedName, out string fullPath)
    {
        fullPath = GetFullPath(requestedName);
        if (fullPath.Length > 0 && File.Exists(fullPath))
        {
            return true;
        }

        fullPath = string.Empty;
        return false;
    }

    public void DeleteImported(string fileName)
    {
        var fullPath = GetFullPath(fileName);
        if (fullPath.Length > 0 && File.Exists(fullPath))
        {
            File.Delete(fullPath);
        }
    }

    private static FileInfo ValidateFile(string sourcePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        var source = new FileInfo(sourcePath);
        if (!source.Exists)
        {
            throw new FileNotFoundException("선택한 보스 이미지 파일을 찾을 수 없습니다. 파일이 옮겨지거나 지워졌는지 확인해 주세요.", sourcePath);
        }

        var extension = source.Extension.ToLowerInvariant();
        if (!AllowedExtensions.Contains(extension))
        {
            throw new InvalidOperationException("PNG, JPG, GIF, WEBP 이미지만 사용할 수 있습니다. 다른 형식은 먼저 이 중 하나로 바꿔 주세요.");
        }

        if (source.Length is <= 0 or > MaximumAssetBytes)
        {
            throw new InvalidOperationException("보스 이미지는 비어 있지 않은 20MB 이하 파일이어야 합니다. 더 작은 파일을 골라 주세요.");
        }

        Span<byte> header = stackalloc byte[12];
        using var stream = source.OpenRead();
        var bytesRead = 0;
        while (bytesRead < header.Length)
        {
            var read = stream.Read(header[bytesRead..]);
            if (read == 0)
            {
                break;
            }

            bytesRead += read;
        }

        // The extension alone proves nothing; check the first bytes of the file.
        var valid = extension switch
        {
            ".png" => bytesRead >= 8 &&
                      header[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }),
            ".jpg" or ".jpeg" => bytesRead >= 3 &&
                                 header[0] == 0xFF &&
                                 header[1] == 0xD8 &&
                                 header[2] == 0xFF,
            ".gif" => bytesRead >= 6 &&
                      (header[..6].SequenceEqual("GIF87a"u8) || header[..6].SequenceEqual("GIF89a"u8)),
            ".webp" => bytesRead >= 12 &&
                       header[..4].SequenceEqual("RIFF"u8) &&
                       header[8..12].SequenceEqual("WEBP"u8),
            _ => false
        };

        if (!valid)
        {
            throw new InvalidOperationException(
                $"확장자는 {extension}이지만 실제 이미지 형식이 다릅니다. 이미지 편집 프로그램에서 다시 저장한 파일을 골라 주세요.");
        }

        return source;
    }
}

namespace ChzzkChatRanker.Core;

public sealed class BossAssetManager
{
    private static readonly HashSet<string> AllowedExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".gif", ".webp" };

    private const long MaximumAssetBytes = 20 * 1024 * 1024;
    private readonly string _assetDirectory;

    public BossAssetManager(string assetDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assetDirectory);
        _assetDirectory = Path.GetFullPath(assetDirectory);
        Directory.CreateDirectory(_assetDirectory);
    }

    public string Import(string sourcePath, string stageId, string imageKind)
    {
        var source = ValidateFile(sourcePath);
        var extension = source.Extension.ToLowerInvariant();

        var safeStage = new string(stageId.Where(char.IsLetterOrDigit).Take(16).ToArray());
        if (safeStage.Length == 0)
        {
            safeStage = "stage";
        }

        var safeKind = new string(imageKind.Where(char.IsLetterOrDigit).Take(12).ToArray());
        if (safeKind.Length == 0)
        {
            safeKind = "image";
        }

        var fileName = $"{safeStage}-{safeKind}-{Guid.NewGuid():N}{extension}";
        var destination = Path.Combine(_assetDirectory, fileName);
        File.Copy(source.FullName, destination, false);
        return fileName;
    }

    public void Validate(string sourcePath) => ValidateFile(sourcePath);

    public string GetFullPath(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return string.Empty;
        }

        var safeName = Path.GetFileName(fileName);
        var fullPath = Path.GetFullPath(Path.Combine(_assetDirectory, safeName));
        return fullPath.StartsWith(_assetDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            ? fullPath
            : string.Empty;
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
            throw new FileNotFoundException("선택한 보스 이미지 파일을 찾을 수 없습니다.", sourcePath);
        }

        var extension = source.Extension.ToLowerInvariant();
        if (!AllowedExtensions.Contains(extension))
        {
            throw new InvalidOperationException("PNG, JPG, GIF, WEBP 이미지만 사용할 수 있습니다.");
        }

        if (source.Length is <= 0 or > MaximumAssetBytes)
        {
            throw new InvalidOperationException("보스 이미지는 비어 있지 않은 20MB 이하 파일이어야 합니다.");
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
        var valid = extension switch
        {
            ".png" => bytesRead >= 8 &&
                      header[..8].SequenceEqual(
                          new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }),
            ".jpg" or ".jpeg" => bytesRead >= 3 &&
                                 header[0] == 0xFF &&
                                 header[1] == 0xD8 &&
                                 header[2] == 0xFF,
            ".gif" => bytesRead >= 6 &&
                      (header[..6].SequenceEqual("GIF87a"u8) ||
                       header[..6].SequenceEqual("GIF89a"u8)),
            ".webp" => bytesRead >= 12 &&
                       header[..4].SequenceEqual("RIFF"u8) &&
                       header[8..12].SequenceEqual("WEBP"u8),
            _ => false
        };

        if (!valid)
        {
            throw new InvalidOperationException(
                $"확장자는 {extension}이지만 실제 이미지 형식이 올바르지 않습니다.");
        }

        return source;
    }
}

using System.Buffers;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace AwA.Code.Core.Updates;

/// <summary>
/// ZipSlip-safe, reflection-free extractor for AwA.Code update archives (<c>.zip</c> and <c>.tar.gz</c>).
/// Validates entry paths, rejects traversal and unsafe symlinks, preserves Unix executable bits,
/// and resolves the normalized staged payload root (e.g. <c>AwA Code.app</c> on macOS or flattened folder).
/// </summary>
public static class UpdateArchiveExtractor
{
    private const int MaxEntryCount = 20_000;
    private const long MaxTotalExtractedBytes = 1024L * 1024 * 1024; // 1 GiB

    public static async Task<string> ExtractAndResolvePayloadAsync(
        string archivePath,
        UpdateArchiveFormat format,
        string extractRootDirectory,
        OSPlatform? targetOsOverride = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(extractRootDirectory);
        ct.ThrowIfCancellationRequested();

        if (!File.Exists(archivePath))
            throw new FileNotFoundException("找不到已下载的更新压缩包。", archivePath);

        var fullExtractRoot = Path.GetFullPath(extractRootDirectory);
        if (Directory.Exists(fullExtractRoot))
            Directory.Delete(fullExtractRoot, recursive: true);
        Directory.CreateDirectory(fullExtractRoot);

        try
        {
            switch (format)
            {
                case UpdateArchiveFormat.Zip:
                    await ExtractZipAsync(archivePath, fullExtractRoot, ct).ConfigureAwait(false);
                    break;
                case UpdateArchiveFormat.TarGz:
                    await ExtractTarGzAsync(archivePath, fullExtractRoot, ct).ConfigureAwait(false);
                    break;
                default:
                    throw new NotSupportedException($"不支持的更新包格式: {format}。");
            }

            return ResolveNormalizedPayloadDirectory(fullExtractRoot, targetOsOverride);
        }
        catch
        {
            try { if (Directory.Exists(fullExtractRoot)) Directory.Delete(fullExtractRoot, recursive: true); } catch { }
            throw;
        }
    }

    internal static string ResolveNormalizedPayloadDirectory(
        string extractRoot,
        OSPlatform? targetOsOverride = null)
    {
        bool isMac = targetOsOverride.HasValue ? targetOsOverride.Value == OSPlatform.OSX : OperatingSystem.IsMacOS();
        bool isWindows = targetOsOverride.HasValue ? targetOsOverride.Value == OSPlatform.Windows : OperatingSystem.IsWindows();

        var entries = Directory.GetFileSystemEntries(extractRoot)
            .Where(static p => !string.Equals(Path.GetFileName(p), "__MACOSX", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        // macOS .app bundle at root (e.g., AwA Code.app)
        if (isMac)
        {
            foreach (var entry in entries)
            {
                if (Directory.Exists(entry) && entry.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
                {
                    ValidatePayloadExecutableExists(entry, isMac: true, isWindows: false);
                    return entry;
                }
            }
        }

        // Single wrapper directory (e.g., AwA.Code-0.2.0-linux-x64/...)
        string candidate = extractRoot;
        if (entries.Length == 1 && Directory.Exists(entries[0]))
        {
            var singleDir = entries[0];
            if (isMac)
            {
                var nestedApps = Directory.GetDirectories(singleDir, "*.app", SearchOption.TopDirectoryOnly);
                if (nestedApps.Length == 1)
                {
                    ValidatePayloadExecutableExists(nestedApps[0], isMac: true, isWindows: false);
                    return nestedApps[0];
                }
            }
            candidate = singleDir;
        }

        ValidatePayloadExecutableExists(candidate, isMac, isWindows);
        return candidate;
    }

    private static void ValidatePayloadExecutableExists(string payloadRoot, bool isMac, bool isWindows)
    {
        if (isMac && payloadRoot.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
        {
            var macOsDir = Path.Combine(payloadRoot, "Contents", "MacOS");
            if (!Directory.Exists(macOsDir) ||
                (!File.Exists(Path.Combine(macOsDir, "AwA Code")) &&
                 !File.Exists(Path.Combine(macOsDir, "AwA.Code.Desktop"))))
            {
                throw new InvalidDataException("更新包中的 macOS 应用包 (.app) 缺少可执行文件。");
            }
            return;
        }

        if (isWindows)
        {
            if (!File.Exists(Path.Combine(payloadRoot, "AwA Code.exe")) &&
                !File.Exists(Path.Combine(payloadRoot, "AwA.Code.Desktop.exe")))
            {
                throw new InvalidDataException("更新包中缺少 Windows 可执行文件 (AwA Code.exe)。");
            }
            return;
        }

        if (!File.Exists(Path.Combine(payloadRoot, "AwA Code")) &&
            !File.Exists(Path.Combine(payloadRoot, "AwA.Code.Desktop")))
        {
            throw new InvalidDataException("更新包中缺少可执行文件 (AwA Code)。");
        }
    }

    private static async Task ExtractZipAsync(string archivePath, string destinationRoot, CancellationToken ct)
    {
        var rootWithSep = EnsureTrailingSeparator(Path.GetFullPath(destinationRoot));
        await using var archive = await ZipFile.OpenReadAsync(archivePath, ct).ConfigureAwait(false);

        int entryCount = 0;
        long totalBytes = 0;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (++entryCount > MaxEntryCount)
                    throw new InvalidDataException($"更新包条目数超出安全上限 ({MaxEntryCount})。");

                var entryName = entry.FullName.Replace('\\', '/');
                if (string.IsNullOrWhiteSpace(entryName) ||
                    entryName.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Reject POSIX symlinks & special device/FIFO entries embedded in Zip external attributes.
                int unixMode = (entry.ExternalAttributes >> 16) & 0xFFFF;
                int unixFileType = unixMode & 0xF000;
                if (unixFileType is 0xA000 or 0x1000 or 0x2000 or 0x6000 or 0xC000)
                {
                    throw new InvalidDataException($"更新包包含不允许的链接或特殊文件条目: '{entry.FullName}'。");
                }

                var targetPath = ResolveSafeEntryPath(rootWithSep, entryName);
                bool isDirectory = entryName.EndsWith('/') || unixFileType == 0x4000;
                if (isDirectory)
                {
                    Directory.CreateDirectory(targetPath);
                    continue;
                }

                var parentDir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(parentDir))
                    Directory.CreateDirectory(parentDir);

                await using var entryStream = await entry.OpenAsync(ct).ConfigureAwait(false);
                await using var outStream = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

                while (true)
                {
                    int read = await entryStream.ReadAsync(buffer.AsMemory(0, 81920), ct).ConfigureAwait(false);
                    if (read <= 0)
                        break;
                    totalBytes += read;
                    if (totalBytes > MaxTotalExtractedBytes)
                        throw new InvalidDataException($"更新包解压总大小超出安全上限 ({MaxTotalExtractedBytes} 字节)。");
                    await outStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }

                if (!OperatingSystem.IsWindows())
                {
                    if (unixMode != 0)
                        ApplySafeUnixFileMode(targetPath, (UnixFileMode)(unixMode & 0x1FF));
                    else
                        EnsureLikelyExecutablePermissions(targetPath);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task ExtractTarGzAsync(string archivePath, string destinationRoot, CancellationToken ct)
    {
        var rootWithSep = EnsureTrailingSeparator(Path.GetFullPath(destinationRoot));
        await using var fileStream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        await using var gzipStream = new GZipStream(fileStream, CompressionMode.Decompress);
        await using var tarReader = new TarReader(gzipStream);

        int entryCount = 0;
        long totalBytes = 0;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            while (await tarReader.GetNextEntryAsync(copyData: false, ct).ConfigureAwait(false) is { } entry)
            {
                ct.ThrowIfCancellationRequested();
                if (++entryCount > MaxEntryCount)
                    throw new InvalidDataException($"更新包条目数超出安全上限 ({MaxEntryCount})。");

                var entryName = entry.Name.Replace('\\', '/');
                while (entryName.StartsWith("./", StringComparison.Ordinal))
                    entryName = entryName[2..];

                if (string.IsNullOrWhiteSpace(entryName) || entryName == ".")
                    continue;

                var targetPath = ResolveSafeEntryPath(rootWithSep, entryName);

                switch (entry.EntryType)
                {
                    case TarEntryType.Directory:
                        Directory.CreateDirectory(targetPath);
                        break;

                    case TarEntryType.RegularFile:
                    case TarEntryType.V7RegularFile:
                    {
                        var parentDir = Path.GetDirectoryName(targetPath);
                        if (!string.IsNullOrEmpty(parentDir))
                            Directory.CreateDirectory(parentDir);

                        await using var outStream = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                        if (entry.DataStream is not null)
                        {
                            while (true)
                            {
                                int read = await entry.DataStream.ReadAsync(buffer.AsMemory(0, 81920), ct).ConfigureAwait(false);
                                if (read <= 0)
                                    break;
                                totalBytes += read;
                                if (totalBytes > MaxTotalExtractedBytes)
                                    throw new InvalidDataException($"更新包解压总大小超出安全上限 ({MaxTotalExtractedBytes} 字节)。");
                                await outStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                            }
                        }

                        if (!OperatingSystem.IsWindows())
                        {
                            var mode = entry.Mode & (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                            if (mode != UnixFileMode.None)
                                ApplySafeUnixFileMode(targetPath, mode);
                            else
                                EnsureLikelyExecutablePermissions(targetPath);
                        }
                        break;
                    }

                    case TarEntryType.SymbolicLink:
                    case TarEntryType.HardLink:
                        throw new InvalidDataException($"更新包包含不允许的链接条目: '{entry.Name}'。");

                    default:
                        // Ignore extended POSIX/PAX metadata headers.
                        break;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string ResolveSafeEntryPath(string rootWithSeparator, string rawEntryName)
    {
        if (rawEntryName.StartsWith('/') ||
            rawEntryName.StartsWith('\\') ||
            rawEntryName.Contains('\0') ||
            (rawEntryName.Length >= 2 && rawEntryName[1] == ':'))
        {
            throw new InvalidDataException($"更新包包含不安全的绝对路径条目: '{rawEntryName}'。");
        }

        var segments = rawEntryName.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < segments.Length; i++)
        {
            if (segments[i] == "..")
                throw new InvalidDataException($"更新包包含路径穿越条目: '{rawEntryName}'。");
        }

        var combined = Path.GetFullPath(Path.Combine(rootWithSeparator, rawEntryName.TrimEnd('/')));
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (!combined.StartsWith(rootWithSeparator, comparison) &&
            !string.Equals(combined + Path.DirectorySeparatorChar, rootWithSeparator, comparison))
        {
            throw new InvalidDataException($"更新包条目超出解压根目录边界: '{rawEntryName}'。");
        }

        return combined;
    }

    private static void ApplySafeUnixFileMode(string path, UnixFileMode mode)
    {
        if (OperatingSystem.IsWindows())
            return;

        try
        {
            // Ensure owner always has read/write so future updates can replace it cleanly.
            var safeMode = mode | UnixFileMode.UserRead | UnixFileMode.UserWrite;
            File.SetUnixFileMode(path, safeMode);
        }
        catch
        {
            // Best-effort on filesystems without POSIX permissions.
        }
    }

    private static void EnsureLikelyExecutablePermissions(string path)
    {
        if (OperatingSystem.IsWindows())
            return;

        var fileName = Path.GetFileName(path);
        if (string.Equals(fileName, "AwA Code", StringComparison.Ordinal) ||
            string.Equals(fileName, "AwA.Code.Desktop", StringComparison.Ordinal))
        {
            ApplySafeUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
    }

    private static string EnsureTrailingSeparator(string dir) =>
        dir.EndsWith(Path.DirectorySeparatorChar) ? dir : dir + Path.DirectorySeparatorChar;
}

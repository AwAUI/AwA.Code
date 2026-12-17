using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;
using AwA.Code.Core.Localization;

namespace AwA.Code.Core.Debug;

/// <summary>
/// Immutable result returned by <see cref="NetCoreDbgInstaller.InstallAsync"/>.
/// </summary>
public sealed record NetCoreDbgInstallResult(
    bool Succeeded,
    string? ExecutablePath,
    string? VersionTag,
    string? ErrorMessage);

/// <summary>
/// Pure, reflection-free, AOT-safe downloader and installer for Samsung's open-source (MIT)
/// <c>netcoredbg</c> C# / .NET DAP debug adapter into <c>~/.awacode/tools/netcoredbg</c>.
/// Supports GitHub Releases latest lookup with fallback tag <see cref="FallbackReleaseTag"/>,
/// ZipSlip-safe <c>.zip</c> and <c>.tar.gz</c> extraction, single-folder flattening, atomic
/// directory swap, Unix executable permission bits, and best-effort macOS quarantine removal.
/// </summary>
public static class NetCoreDbgInstaller
{
    public const string FallbackReleaseTag = "3.2.0-1092";

    private const string LatestReleaseApiUrl = "https://api.github.com/repos/Samsung/netcoredbg/releases/latest";
    private const long MaxArchiveDownloadBytes = 256L * 1024 * 1024;
    private static readonly TimeSpan MetadataLookupTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan ToolCommandTimeout = TimeSpan.FromSeconds(5);

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    /// <summary>
    /// Returns the default managed install directory (<c>~/.awacode/tools/netcoredbg</c>),
    /// matching <see cref="DebugSessionManager.LocateNetCoreDbg"/>.
    /// </summary>
    public static string GetDefaultInstallDirectory() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".awacode",
            "tools",
            "netcoredbg");

    /// <summary>
    /// Resolves the official Samsung <c>netcoredbg</c> release archive asset name for the current
    /// (or overridden) OS and CPU architecture, or <see langword="null"/> if unsupported.
    /// </summary>
    public static string? ResolvePlatformAssetName(
        OSPlatform? osOverride = null,
        Architecture? archOverride = null)
    {
        var arch = archOverride ?? RuntimeInformation.OSArchitecture;

        bool isMac = osOverride.HasValue ? osOverride.Value == OSPlatform.OSX : OperatingSystem.IsMacOS();
        bool isLinux = osOverride.HasValue ? osOverride.Value == OSPlatform.Linux : OperatingSystem.IsLinux();
        bool isWindows = osOverride.HasValue ? osOverride.Value == OSPlatform.Windows : OperatingSystem.IsWindows();

        if (isMac)
        {
            return arch switch
            {
                Architecture.Arm64 => "netcoredbg-osx-arm64.zip",
                Architecture.X64 => "netcoredbg-osx-amd64.tar.gz",
                _ => null,
            };
        }

        if (isLinux)
        {
            return arch switch
            {
                Architecture.Arm64 => "netcoredbg-linux-arm64.tar.gz",
                Architecture.X64 => "netcoredbg-linux-amd64.tar.gz",
                _ => null,
            };
        }

        if (isWindows)
        {
            return arch switch
            {
                Architecture.X64 => "netcoredbg-win64.zip",
                _ => null,
            };
        }

        return null;
    }

    /// <summary>
    /// Downloads, verifies, extracts (with ZipSlip protection), and atomically installs <c>netcoredbg</c>
    /// into <paramref name="installDirectory"/> (defaulting to <see cref="GetDefaultInstallDirectory"/>).
    /// </summary>
    public static async Task<NetCoreDbgInstallResult> InstallAsync(
        string? installDirectory = null,
        Uri? archiveDownloadUriOverride = null,
        HttpMessageHandler? httpHandler = null,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        UiLocalizer? localizer = null)
    {
        ct.ThrowIfCancellationRequested();

        string targetDir;
        try
        {
            var rawDir = string.IsNullOrWhiteSpace(installDirectory)
                ? GetDefaultInstallDirectory()
                : installDirectory.Trim();
            targetDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawDir));
        }
        catch (Exception ex)
        {
            return new NetCoreDbgInstallResult(false, null, null, localizer.Text("core.debug.netcoredbgInvalidInstallDir", "Invalid netcoredbg install directory: {0}", ex.Message));
        }

        var parentDir = Path.GetDirectoryName(targetDir);
        if (string.IsNullOrWhiteSpace(parentDir))
        {
            return new NetCoreDbgInstallResult(false, null, null, localizer.Text("core.debug.netcoredbgInvalidParentDir", "Invalid netcoredbg install parent directory."));
        }

        Directory.CreateDirectory(parentDir);

        string exeName = OperatingSystem.IsWindows() ? "netcoredbg.exe" : "netcoredbg";
        string? assetName = ResolvePlatformAssetName();
        if (archiveDownloadUriOverride is null && string.IsNullOrWhiteSpace(assetName))
        {
            return new NetCoreDbgInstallResult(
                false,
                null,
                null,
                localizer.Text(
                    "core.debug.netcoredbgUnsupportedPlatform",
                    "Automatic netcoredbg download is not supported on this platform ({0} / {1}). Install it manually and set \"debuggerPath\" in .vscode/launch.json.",
                    RuntimeInformation.OSDescription,
                    RuntimeInformation.OSArchitecture));
        }

        using var http = httpHandler is not null
            ? new HttpClient(httpHandler, disposeHandler: false)
            : new HttpClient();
        http.Timeout = Timeout.InfiniteTimeSpan;
        http.DefaultRequestHeaders.UserAgent.Clear();
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("AwA.Code", "1.0"));

        Uri downloadUri;
        string? versionTag = null;

        if (archiveDownloadUriOverride is not null)
        {
            downloadUri = archiveDownloadUriOverride;
        }
        else
        {
            progress?.Report(localizer.Text("core.debug.netcoredbgCheckingLatest", "Checking for the latest Samsung netcoredbg release…"));
            var resolved = await TryResolveLatestReleaseAssetAsync(http, assetName!, ct).ConfigureAwait(false);
            if (resolved is { } hit)
            {
                downloadUri = hit.DownloadUri;
                versionTag = hit.Tag;
            }
            else
            {
                versionTag = FallbackReleaseTag;
                downloadUri = new Uri($"https://github.com/Samsung/netcoredbg/releases/download/{FallbackReleaseTag}/{assetName}");
            }
        }

        var stagingRoot = Path.Combine(parentDir, $".netcoredbg-stage-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingRoot);

        try
        {
            var guessedFileName = Path.GetFileName(downloadUri.AbsolutePath);
            if (string.IsNullOrWhiteSpace(guessedFileName))
                guessedFileName = assetName ?? "netcoredbg.zip";

            var archivePath = Path.Combine(stagingRoot, guessedFileName);
            progress?.Report(localizer.Text("core.debug.netcoredbgDownloadingFile", "Downloading {0}…", guessedFileName));
            await DownloadArchiveAsync(http, downloadUri, archivePath, progress, localizer, ct).ConfigureAwait(false);

            var extractDir = Path.Combine(stagingRoot, "extracted");
            Directory.CreateDirectory(extractDir);
            progress?.Report(localizer.Text("core.debug.netcoredbgExtracting", "Extracting and verifying netcoredbg…"));

            bool isTarGz = IsTarGzArchive(archivePath, guessedFileName);
            if (isTarGz)
                await ExtractTarGzSafeAsync(archivePath, extractDir, ct).ConfigureAwait(false);
            else
                ExtractZipSafe(archivePath, extractDir, ct);

            var payloadDir = ResolveFlattenedPayloadDirectory(extractDir, exeName);
            var stagedExePath = Path.Combine(payloadDir, exeName);
            if (!File.Exists(stagedExePath))
            {
                return new NetCoreDbgInstallResult(
                    false,
                    null,
                    versionTag,
                    localizer.Text("core.debug.netcoredbgExeNotInArchive", "Extraction finished, but the {0} executable was not found in the archive.", exeName));
            }

            if (!OperatingSystem.IsWindows())
            {
                EnsureUnixExecutableBit(stagedExePath);
                if (OperatingSystem.IsMacOS())
                    await TryClearMacOsQuarantineAsync(payloadDir, ct).ConfigureAwait(false);
            }

            progress?.Report(localizer.Text("core.debug.netcoredbgInstalling", "Installing to ~/.awacode/tools/netcoredbg…"));
            AtomicReplaceDirectory(payloadDir, targetDir, parentDir);

            var installedExePath = Path.Combine(targetDir, exeName);
            if (!File.Exists(installedExePath))
            {
                return new NetCoreDbgInstallResult(
                    false,
                    null,
                    versionTag,
                    localizer.Text("core.debug.netcoredbgInstalledFileMissing", "Installation finished, but the target file was not found: {0}", installedExePath));
            }

            if (!OperatingSystem.IsWindows())
                EnsureUnixExecutableBit(installedExePath);

            if (archiveDownloadUriOverride is null && string.IsNullOrWhiteSpace(versionTag))
                versionTag = await TryProbeInstalledVersionAsync(installedExePath, ct).ConfigureAwait(false);

            progress?.Report(localizer.Text("core.debug.netcoredbgInstalledAt", "netcoredbg installed: {0}", installedExePath));
            return new NetCoreDbgInstallResult(
                Succeeded: true,
                ExecutablePath: installedExePath,
                VersionTag: versionTag,
                ErrorMessage: null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new NetCoreDbgInstallResult(
                Succeeded: false,
                ExecutablePath: null,
                VersionTag: versionTag,
                ErrorMessage: localizer.Text("core.debug.netcoredbgInstallFailed", "Failed to download and install netcoredbg: {0}", ex.Message));
        }
        finally
        {
            TryDeleteDirectoryRecursive(stagingRoot);
        }
    }

    // -------------------------------------------------------------------------
    // GitHub Release Lookup & Streaming Download
    // -------------------------------------------------------------------------

    private static async Task<(Uri DownloadUri, string? Tag)?> TryResolveLatestReleaseAssetAsync(
        HttpClient http,
        string expectedAssetName,
        CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(MetadataLookupTimeout);

            using var req = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;

            var jsonBytes = await resp.Content.ReadAsByteArrayAsync(timeoutCts.Token).ConfigureAwait(false);
            if (jsonBytes.Length == 0)
                return null;

            using var doc = JsonDocument.Parse(jsonBytes);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            string? tag = null;
            if (root.TryGetProperty("tag_name", out var tagProp) && tagProp.ValueKind == JsonValueKind.String)
                tag = tagProp.GetString()?.Trim();

            if (!root.TryGetProperty("assets", out var assetsProp) || assetsProp.ValueKind != JsonValueKind.Array)
                return null;

            foreach (var asset in assetsProp.EnumerateArray())
            {
                if (asset.ValueKind != JsonValueKind.Object)
                    continue;

                if (!asset.TryGetProperty("name", out var nameProp) || nameProp.ValueKind != JsonValueKind.String)
                    continue;

                var name = nameProp.GetString()?.Trim();
                if (!string.Equals(name, expectedAssetName, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!asset.TryGetProperty("browser_download_url", out var urlProp) || urlProp.ValueKind != JsonValueKind.String)
                    continue;

                var urlStr = urlProp.GetString()?.Trim();
                if (Uri.TryCreate(urlStr, UriKind.Absolute, out var uri) &&
                    string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                {
                    return (uri, tag);
                }
            }

            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static async Task DownloadArchiveAsync(
        HttpClient http,
        Uri downloadUri,
        string destinationPath,
        IProgress<string>? progress,
        UiLocalizer? localizer,
        CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(DownloadTimeout);

        using var resp = await http.GetAsync(downloadUri, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
            .ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        var totalBytes = resp.Content.Headers.ContentLength;
        if (totalBytes.HasValue && totalBytes.Value > MaxArchiveDownloadBytes)
            throw new InvalidDataException($"Archive exceeds maximum allowed size ({MaxArchiveDownloadBytes} bytes).");

        await using var sourceStream = await resp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
        await using var destStream = new FileStream(
            destinationPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 64 * 1024,
            useAsync: true);

        var buffer = new byte[64 * 1024];
        long downloaded = 0;
        long nextProgressReportBytes = 512 * 1024;

        while (true)
        {
            int read = await sourceStream.ReadAsync(buffer.AsMemory(0, buffer.Length), timeoutCts.Token)
                .ConfigureAwait(false);
            if (read <= 0)
                break;

            downloaded += read;
            if (downloaded > MaxArchiveDownloadBytes)
                throw new InvalidDataException($"Archive exceeds maximum allowed size ({MaxArchiveDownloadBytes} bytes).");

            await destStream.WriteAsync(buffer.AsMemory(0, read), timeoutCts.Token).ConfigureAwait(false);

            if (progress is not null && downloaded >= nextProgressReportBytes)
            {
                nextProgressReportBytes = downloaded + 1024 * 1024;
                var mbText = (downloaded / (1024.0 * 1024.0)).ToString("F1", CultureInfo.InvariantCulture);
                if (totalBytes is > 0)
                {
                    var pct = Math.Clamp((int)Math.Round(downloaded * 100.0 / totalBytes.Value), 0, 100);
                    progress.Report(localizer.Text(
                        "core.debug.netcoredbgDownloadingPercent",
                        "Downloading netcoredbg ({0}%, {1} MB)…",
                        pct.ToString(CultureInfo.InvariantCulture),
                        mbText));
                }
                else
                {
                    progress.Report(localizer.Text("core.debug.netcoredbgDownloadingSize", "Downloading netcoredbg ({0} MB)…", mbText));
                }
            }
        }

        await destStream.FlushAsync(timeoutCts.Token).ConfigureAwait(false);
    }

    // -------------------------------------------------------------------------
    // ZipSlip-Protected Extraction (.zip & .tar.gz) + Flattening
    // -------------------------------------------------------------------------

    private static bool IsTarGzArchive(string archivePath, string fileName)
    {
        if (fileName.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            return false;

        // Inspect magic bytes: GZip starts with 0x1F 0x8B; ZIP starts with 'P' 'K'.
        Span<byte> header = stackalloc byte[2];
        using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (fs.Read(header) == 2 && header[0] == 0x1F && header[1] == 0x8B)
            return true;

        return false;
    }

    private static void ExtractZipSafe(string archivePath, string extractDir, CancellationToken ct)
    {
        var extractRootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(extractDir));
        var extractRootPrefix = extractRootFull + Path.DirectorySeparatorChar;

        using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var archive = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);

        // Pass 1: validate EVERY entry path before writing anything to disk.
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            _ = ResolveSafeExtractionPath(extractRootFull, extractRootPrefix, entry.FullName);
        }

        // Pass 2: extract validated entries.
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var destPath = ResolveSafeExtractionPath(extractRootFull, extractRootPrefix, entry.FullName);

            bool isDirectory = entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\');
            if (isDirectory)
            {
                Directory.CreateDirectory(destPath);
                continue;
            }

            var parent = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);

            using var entryStream = entry.Open();
            using var outStream = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None);
            entryStream.CopyTo(outStream);
        }
    }

    private static async Task ExtractTarGzSafeAsync(string archivePath, string extractDir, CancellationToken ct)
    {
        var extractRootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(extractDir));
        var extractRootPrefix = extractRootFull + Path.DirectorySeparatorChar;

        await using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
        await using var gz = new GZipStream(fs, CompressionMode.Decompress, leaveOpen: false);
        await using var tar = new TarReader(gz, leaveOpen: false);

        while (await tar.GetNextEntryAsync(copyData: false, ct).ConfigureAwait(false) is { } entry)
        {
            ct.ThrowIfCancellationRequested();

            if (entry.EntryType is TarEntryType.GlobalExtendedAttributes or TarEntryType.ExtendedAttributes)
                continue;

            var normalizedName = entry.Name.TrimStart('.', '/');
            if (string.IsNullOrWhiteSpace(normalizedName))
                continue;

            var destPath = ResolveSafeExtractionPath(extractRootFull, extractRootPrefix, entry.Name);

            if (entry.EntryType is TarEntryType.SymbolicLink or TarEntryType.HardLink)
                throw new InvalidDataException($"Unsupported link entry '{entry.Name}' in netcoredbg archive.");

            if (entry.EntryType == TarEntryType.Directory)
            {
                Directory.CreateDirectory(destPath);
                continue;
            }

            if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile)
            {
                var parent = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);

                await using var outStream = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
                if (entry.DataStream is not null)
                    await entry.DataStream.CopyToAsync(outStream, ct).ConfigureAwait(false);
            }
        }
    }

    internal static string ResolveSafeExtractionPath(
        string extractRootFull,
        string extractRootPrefix,
        string rawEntryName)
    {
        if (string.IsNullOrWhiteSpace(rawEntryName) || rawEntryName.IndexOf('\0') >= 0)
            throw new InvalidDataException("Archive entry path is empty or contains null characters.");

        // Normalize slashes and trim leading "./" segments (common in tarballs).
        var normalized = rawEntryName.Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
            normalized = normalized[2..];

        if (normalized.Length == 0 || normalized == ".")
            return extractRootFull;

        if (normalized.StartsWith('/') ||
            (normalized.Length >= 2 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':'))
        {
            throw new InvalidDataException($"Archive entry '{rawEntryName}' uses an absolute path (ZipSlip blocked).");
        }

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < segments.Length; i++)
        {
            if (segments[i] == "..")
                throw new InvalidDataException($"Archive entry '{rawEntryName}' contains path traversal '..' (ZipSlip blocked).");
        }

        var combined = Path.GetFullPath(Path.Combine(extractRootFull, Path.Combine(segments)));
        if (!string.Equals(combined, extractRootFull, PathComparison) &&
            !combined.StartsWith(extractRootPrefix, PathComparison))
        {
            throw new InvalidDataException($"Archive entry '{rawEntryName}' escapes extraction root (ZipSlip blocked).");
        }

        return combined;
    }

    private static string ResolveFlattenedPayloadDirectory(string extractDir, string exeName)
    {
        if (File.Exists(Path.Combine(extractDir, exeName)))
            return extractDir;

        var topFiles = Directory.GetFiles(extractDir, "*", SearchOption.TopDirectoryOnly);
        var topDirs = Directory.GetDirectories(extractDir, "*", SearchOption.TopDirectoryOnly);

        if (topFiles.Length == 0 && topDirs.Length == 1)
        {
            var singleChild = topDirs[0];
            if (File.Exists(Path.Combine(singleChild, exeName)))
                return singleChild;
        }

        // Fallback: check one level down for a directory named "netcoredbg" containing the executable.
        for (int i = 0; i < topDirs.Length; i++)
        {
            if (File.Exists(Path.Combine(topDirs[i], exeName)))
                return topDirs[i];
        }

        return extractDir;
    }

    // -------------------------------------------------------------------------
    // Atomic Swap, Permissions, macOS Quarantine & Version Probe
    // -------------------------------------------------------------------------

    private static void AtomicReplaceDirectory(string payloadDir, string targetDir, string parentDir)
    {
        string? backupDir = null;
        if (Directory.Exists(targetDir))
        {
            backupDir = Path.Combine(parentDir, $".netcoredbg-backup-{Guid.NewGuid():N}");
            Directory.Move(targetDir, backupDir);
        }

        try
        {
            Directory.Move(payloadDir, targetDir);
        }
        catch
        {
            if (backupDir is not null && Directory.Exists(backupDir) && !Directory.Exists(targetDir))
            {
                try { Directory.Move(backupDir, targetDir); }
                catch { }
            }
            throw;
        }

        if (backupDir is not null)
            TryDeleteDirectoryRecursive(backupDir);
    }

    private static void EnsureUnixExecutableBit(string executablePath)
    {
        if (OperatingSystem.IsWindows())
            return;

        File.SetUnixFileMode(
            executablePath,
            UnixFileMode.UserRead |
            UnixFileMode.UserWrite |
            UnixFileMode.UserExecute |
            UnixFileMode.GroupRead |
            UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead |
            UnixFileMode.OtherExecute);
    }

    private static async Task TryClearMacOsQuarantineAsync(string directoryPath, CancellationToken ct)
    {
        if (!OperatingSystem.IsMacOS())
            return;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "/usr/bin/xattr",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-dr");
            psi.ArgumentList.Add("com.apple.quarantine");
            psi.ArgumentList.Add(directoryPath);

            using var proc = Process.Start(psi);
            if (proc is null)
                return;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(ToolCommandTimeout);
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort quarantine cleanup on macOS.
        }
    }

    private static async Task<string?> TryProbeInstalledVersionAsync(string executablePath, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = executablePath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("--version");

            using var proc = Process.Start(psi);
            if (proc is null)
                return null;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(ToolCommandTimeout);

            var stdout = await proc.StandardOutput.ReadToEndAsync(timeoutCts.Token).ConfigureAwait(false);
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);

            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout))
                return null;

            var firstLine = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0].Trim();
            return firstLine.Length > 0 ? firstLine : null;
        }
        catch
        {
            return null;
        }
    }

    private static void TryDeleteDirectoryRecursive(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
        }
    }
}

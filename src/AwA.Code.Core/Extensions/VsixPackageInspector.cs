using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using AwA.Code.Core.Localization;

namespace AwA.Code.Core.Extensions;

internal sealed class VsixArchiveSnapshot : IAsyncDisposable
{
    public required string SourcePath { get; init; }
    public required string SnapshotPath { get; init; }
    public required string PackageSha256 { get; init; }
    public required long ArchiveSizeBytes { get; init; }
    public required FileStream Stream { get; init; }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Stream.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (File.Exists(SnapshotPath))
                    File.Delete(SnapshotPath);
            }
            catch
            {
                // Best-effort cleanup for isolated archive snapshot.
            }
        }
    }
}

internal sealed record ValidatedVsixPackage(
    string SourcePath,
    string PackageSha256,
    VsixArchiveMetrics Metrics,
    ExtensionManifestInfo Manifest,
    IReadOnlyList<ExtensionAvailabilityReason> CompatibilityIssues,
    string? ResolvedRelativeMainEntry,
    string? ResolvedRelativeBrowserEntry)
{
    public bool IsCompatibleWithHost => CompatibilityIssues.Count == 0;
}

internal sealed record StagedVsixExtraction(
    string StagingDirectory,
    string EntryDirectory,
    string? ResolvedMainEntryPath,
    string? ResolvedBrowserEntryPath);

internal static partial class VsixPackageInspector
{
    private const int PosixFileTypeMask = 0xF000;
    private const int PosixRegularFile = 0x8000;
    private const int PosixDirectory = 0x4000;
    private const int WindowsReparsePointAttribute = 0x0400;
    private const int CopyBufferSize = 81920;

    /// <summary>
    /// Captures a single bounded isolated snapshot of the source .vsix archive while computing SHA-256
    /// over the exact copied bytes. All subsequent manifest inspection and extraction operate exclusively
    /// on this snapshot stream so SHA-256, manifest, and extracted files always originate from identical bytes.
    /// </summary>
    public static async Task<(VsixArchiveSnapshot? Snapshot, VsixFailureCode FailureCode, string? FailureMessage)> CaptureSnapshotAsync(
        string vsixPath,
        string snapshotDirectory,
        VsixSecurityLimits limits,
        CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(vsixPath))
            return (null, VsixFailureCode.ArchiveNotFound, "VSIX path is required.");

        var fullPath = Path.GetFullPath(vsixPath);
        if (!File.Exists(fullPath))
            return (null, VsixFailureCode.ArchiveNotFound, $"VSIX archive not found: {fullPath}");

        try
        {
            var fileInfo = new FileInfo(fullPath);
            if (fileInfo.Length > limits.MaxArchiveBytes)
            {
                return (
                    null,
                    VsixFailureCode.ArchiveTooLarge,
                    $"VSIX archive size ({fileInfo.Length} bytes) exceeds limit ({limits.MaxArchiveBytes} bytes).");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, VsixFailureCode.IoError, $"Unable to access VSIX archive: {ex.Message}");
        }

        Directory.CreateDirectory(snapshotDirectory);
        var snapshotPath = Path.Combine(snapshotDirectory, $"snapshot-{Guid.NewGuid():N}.vsix");
        FileStream? snapshotStream = null;

        try
        {
            await using var sourceStream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                CopyBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            snapshotStream = new FileStream(
                snapshotPath,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                CopyBufferSize,
                FileOptions.Asynchronous);

            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[CopyBufferSize];
            long totalBytes = 0;
            int read;

            while ((read = await sourceStream.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0)
            {
                totalBytes += read;
                if (totalBytes > limits.MaxArchiveBytes)
                {
                    await DisposeAndDeleteSnapshotAsync(snapshotStream, snapshotPath).ConfigureAwait(false);
                    return (
                        null,
                        VsixFailureCode.ArchiveTooLarge,
                        $"VSIX archive size exceeds limit ({limits.MaxArchiveBytes} bytes).");
                }

                hasher.AppendData(buffer, 0, read);
                await snapshotStream.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
            }

            if (totalBytes <= 0)
            {
                await DisposeAndDeleteSnapshotAsync(snapshotStream, snapshotPath).ConfigureAwait(false);
                return (null, VsixFailureCode.InvalidArchive, "VSIX archive is empty.");
            }

            await snapshotStream.FlushAsync(cancellation).ConfigureAwait(false);
            snapshotStream.Position = 0;

            var sha256 = Convert.ToHexStringLower(hasher.GetHashAndReset());
            var snapshot = new VsixArchiveSnapshot
            {
                SourcePath = fullPath,
                SnapshotPath = snapshotPath,
                PackageSha256 = sha256,
                ArchiveSizeBytes = totalBytes,
                Stream = snapshotStream,
            };
            snapshotStream = null;
            return (snapshot, VsixFailureCode.None, null);
        }
        catch (OperationCanceledException)
        {
            await DisposeAndDeleteSnapshotAsync(snapshotStream, snapshotPath).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await DisposeAndDeleteSnapshotAsync(snapshotStream, snapshotPath).ConfigureAwait(false);
            return (null, VsixFailureCode.IoError, $"Unable to read VSIX archive: {ex.Message}");
        }
    }

    public static async Task<(ValidatedVsixPackage? Package, VsixFailureCode FailureCode, string? FailureMessage, string? Sha256, VsixArchiveMetrics? Metrics)> InspectAsync(
        string vsixPath,
        VsixHostEnvironment hostEnvironment,
        VsixSecurityLimits limits,
        CancellationToken cancellation)
    {
        var (snapshot, snapFailure, snapError) = await CaptureSnapshotAsync(vsixPath, Path.GetTempPath(), limits, cancellation).ConfigureAwait(false);
        if (snapshot is null)
            return (null, snapFailure, snapError, null, null);

        await using (snapshot)
        {
            return await InspectSnapshotAsync(snapshot, hostEnvironment, limits, cancellation).ConfigureAwait(false);
        }
    }

    public static async Task<(ValidatedVsixPackage? Package, VsixFailureCode FailureCode, string? FailureMessage, string Sha256, VsixArchiveMetrics? Metrics)> InspectSnapshotAsync(
        VsixArchiveSnapshot snapshot,
        VsixHostEnvironment hostEnvironment,
        VsixSecurityLimits limits,
        CancellationToken cancellation)
    {
        try
        {
            snapshot.Stream.Position = 0;
            using var archive = new ZipArchive(snapshot.Stream, ZipArchiveMode.Read, leaveOpen: true);

            var scan = await ScanAndValidateEntriesAsync(archive, limits, verifyDecompressedBytes: true, cancellation).ConfigureAwait(false);
            if (!scan.Succeeded)
                return (null, scan.FailureCode, scan.FailureMessage, snapshot.PackageSha256, null);

            var metrics = new VsixArchiveMetrics(snapshot.ArchiveSizeBytes, scan.EntryCount, scan.TotalUncompressedBytes);

            var manifestResult = await ParseManifestsAsync(archive, scan.FileEntriesByNormalizedPath, limits, cancellation).ConfigureAwait(false);
            if (!manifestResult.Succeeded)
                return (null, manifestResult.FailureCode, manifestResult.FailureMessage, snapshot.PackageSha256, metrics);

            var manifest = manifestResult.Manifest!;
            var compatibilityIssues = EvaluateHostCompatibility(manifest, hostEnvironment);

            var validated = new ValidatedVsixPackage(
                snapshot.SourcePath,
                snapshot.PackageSha256,
                metrics,
                manifest,
                compatibilityIssues,
                manifestResult.ResolvedRelativeMainEntry,
                manifestResult.ResolvedRelativeBrowserEntry);

            return (validated, VsixFailureCode.None, null, snapshot.PackageSha256, metrics);
        }
        catch (InvalidDataException ex)
        {
            return (null, VsixFailureCode.InvalidArchive, $"Invalid ZIP VSIX archive: {ex.Message}", snapshot.PackageSha256, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, VsixFailureCode.IoError, $"Failed to read VSIX archive snapshot: {ex.Message}", snapshot.PackageSha256, null);
        }
    }

    public static async Task<(StagedVsixExtraction? Extraction, VsixFailureCode FailureCode, string? FailureMessage)> ExtractSnapshotToStagingAsync(
        VsixArchiveSnapshot snapshot,
        ValidatedVsixPackage package,
        string stagingRootDirectory,
        VsixSecurityLimits limits,
        CancellationToken cancellation)
    {
        Directory.CreateDirectory(stagingRootDirectory);
        var stagingDir = Path.Combine(stagingRootDirectory, $"stage-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);

        try
        {
            var stagingFullPath = Path.GetFullPath(stagingDir);
            var stagingPrefix = stagingFullPath.EndsWith(Path.DirectorySeparatorChar)
                ? stagingFullPath
                : stagingFullPath + Path.DirectorySeparatorChar;

            snapshot.Stream.Position = 0;
            using var archive = new ZipArchive(snapshot.Stream, ZipArchiveMode.Read, leaveOpen: true);

            var scan = await ScanAndValidateEntriesAsync(archive, limits, verifyDecompressedBytes: false, cancellation).ConfigureAwait(false);
            if (!scan.Succeeded)
            {
                SafeDeleteDirectory(stagingDir);
                return (null, scan.FailureCode, scan.FailureMessage);
            }

            long totalExtracted = 0;
            var buffer = new byte[CopyBufferSize];

            foreach (var item in scan.OrderedEntries)
            {
                cancellation.ThrowIfCancellationRequested();

                var relativeOsPath = item.NormalizedPath.Replace('/', Path.DirectorySeparatorChar);
                var destinationPath = Path.GetFullPath(Path.Combine(stagingFullPath, relativeOsPath));
                if (!destinationPath.StartsWith(stagingPrefix, StringComparison.Ordinal))
                {
                    SafeDeleteDirectory(stagingDir);
                    return (null, VsixFailureCode.PathTraversalDetected, $"Archive entry escapes staging directory: {item.Entry.FullName}");
                }

                if (item.IsDirectory)
                {
                    EnsureSafeDirectoryPath(stagingFullPath, destinationPath);
                    Directory.CreateDirectory(destinationPath);
                    continue;
                }

                var parentDir = Path.GetDirectoryName(destinationPath);
                if (!string.IsNullOrEmpty(parentDir))
                {
                    EnsureSafeDirectoryPath(stagingFullPath, parentDir);
                    Directory.CreateDirectory(parentDir);
                }

                await using var entryStream = item.Entry.Open();
                await using var outputStream = new FileStream(
                    destinationPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    CopyBufferSize,
                    FileOptions.Asynchronous);

                int read;
                while ((read = await entryStream.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0)
                {
                    totalExtracted += read;
                    if (totalExtracted > limits.MaxTotalUncompressedBytes)
                    {
                        await outputStream.DisposeAsync().ConfigureAwait(false);
                        SafeDeleteDirectory(stagingDir);
                        return (
                            null,
                            VsixFailureCode.TotalUncompressedSizeExceeded,
                            $"Total extracted VSIX size exceeds limit ({limits.MaxTotalUncompressedBytes} bytes).");
                    }

                    await outputStream.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
                }

                // Native helpers in platform VSIX packages must remain executable. Never copy
                // privileged mode bits or broaden read/write permissions from a ZIP entry.
                if (!OperatingSystem.IsWindows() &&
                    ((item.Entry.ExternalAttributes >> 16) & (int)UnixFileMode.UserExecute) != 0)
                {
                    var mode = File.GetUnixFileMode(outputStream.SafeFileHandle);
                    File.SetUnixFileMode(outputStream.SafeFileHandle, mode | UnixFileMode.UserExecute);
                }

                var extractedInfo = new FileInfo(destinationPath);
                if (extractedInfo.LinkTarget is not null)
                {
                    SafeDeleteDirectory(stagingDir);
                    return (null, VsixFailureCode.SymlinkOrSpecialEntryDetected, $"Extracted file is unexpectedly a link: {item.NormalizedPath}");
                }
            }

            var entryDirectory = Path.GetFullPath(Path.Combine(stagingFullPath, "extension"));
            if (!Directory.Exists(entryDirectory) || !File.Exists(Path.Combine(entryDirectory, "package.json")))
            {
                SafeDeleteDirectory(stagingDir);
                return (null, VsixFailureCode.MissingPackageManifest, "Extracted VSIX does not contain extension/package.json.");
            }

            string? resolvedMain = null;
            if (package.ResolvedRelativeMainEntry is not null)
            {
                resolvedMain = ResolveAndVerifyInside(entryDirectory, package.ResolvedRelativeMainEntry);
                if (resolvedMain is null || !File.Exists(resolvedMain))
                {
                    SafeDeleteDirectory(stagingDir);
                    return (null, VsixFailureCode.EntryPointMissing, $"Extracted main entry point not found: {package.Manifest.Main}");
                }
            }

            string? resolvedBrowser = null;
            if (package.ResolvedRelativeBrowserEntry is not null)
            {
                resolvedBrowser = ResolveAndVerifyInside(entryDirectory, package.ResolvedRelativeBrowserEntry);
                if (resolvedBrowser is null || !File.Exists(resolvedBrowser))
                {
                    SafeDeleteDirectory(stagingDir);
                    return (null, VsixFailureCode.EntryPointMissing, $"Extracted browser entry point not found: {package.Manifest.Browser}");
                }
            }

            var (nativeCode, nativeError) = PrepareExtractedNativeExecutables(entryDirectory, package.Manifest.NativeMain, package.Manifest.TargetPlatform);
            if (nativeCode != VsixFailureCode.None)
            {
                SafeDeleteDirectory(stagingDir);
                return (null, nativeCode, nativeError);
            }

            return (new StagedVsixExtraction(stagingFullPath, entryDirectory, resolvedMain, resolvedBrowser), VsixFailureCode.None, null);
        }
        catch (OperationCanceledException)
        {
            SafeDeleteDirectory(stagingDir);
            throw;
        }
        catch (InvalidDataException ex)
        {
            SafeDeleteDirectory(stagingDir);
            return (null, VsixFailureCode.InvalidArchive, $"Corrupt ZIP stream during extraction: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SafeDeleteDirectory(stagingDir);
            return (null, VsixFailureCode.IoError, $"Failed to extract VSIX archive: {ex.Message}");
        }
    }

    public static IReadOnlyList<ExtensionAvailabilityReason> EvaluateHostCompatibility(
        ExtensionManifestInfo manifest,
        VsixHostEnvironment hostEnvironment)
    {
        var issues = new List<ExtensionAvailabilityReason>();

        if (!VsCodeEngineRange.TryParse(manifest.EngineVscodeRange, out var range) || range is null)
        {
            issues.Add(new ExtensionAvailabilityReason(
                ExtensionAvailabilityReasonCode.EngineRangeInvalid,
                $"Invalid engines.vscode version range '{manifest.EngineVscodeRange}'.",
                Detail: manifest.EngineVscodeRange));
        }
        else if (!SemVer.TryParse(hostEnvironment.VscodeVersion, out var hostVersion))
        {
            issues.Add(new ExtensionAvailabilityReason(
                ExtensionAvailabilityReasonCode.EngineIncompatible,
                $"Host VS Code version '{hostEnvironment.VscodeVersion}' is not a valid SemVer.",
                Detail: hostEnvironment.VscodeVersion));
        }
        else if (!range.IsSatisfiedBy(hostVersion))
        {
            issues.Add(new ExtensionAvailabilityReason(
                ExtensionAvailabilityReasonCode.EngineIncompatible,
                $"Extension requires engines.vscode '{manifest.EngineVscodeRange}', incompatible with host version '{hostEnvironment.VscodeVersion}'.",
                Detail: $"{manifest.EngineVscodeRange} != {hostEnvironment.VscodeVersion}"));
        }

        if (!ExtensionTargetPlatform.IsCompatible(manifest.TargetPlatform, hostEnvironment.TargetPlatform))
        {
            issues.Add(new ExtensionAvailabilityReason(
                ExtensionAvailabilityReasonCode.PlatformIncompatible,
                $"Extension targets platform '{manifest.TargetPlatform}', incompatible with host platform '{hostEnvironment.TargetPlatform}'.",
                Detail: $"{manifest.TargetPlatform} != {hostEnvironment.TargetPlatform}"));
        }

        if (manifest.EnabledApiProposals.Count > 0 && !hostEnvironment.AllowProposedApis)
        {
            issues.Add(new ExtensionAvailabilityReason(
                ExtensionAvailabilityReasonCode.ProposedApiUnsupported,
                $"Extension declares proposed APIs ({string.Join(", ", manifest.EnabledApiProposals)}) which are not enabled.",
                Detail: string.Join(",", manifest.EnabledApiProposals)));
        }

        return issues;
    }

    public static string? ResolveAndVerifyInside(string baseDirectory, string relativeUnixPath)
    {
        var baseFull = Path.GetFullPath(baseDirectory);
        var basePrefix = baseFull.EndsWith(Path.DirectorySeparatorChar)
            ? baseFull
            : baseFull + Path.DirectorySeparatorChar;
        var candidate = Path.GetFullPath(Path.Combine(baseFull, relativeUnixPath.Replace('/', Path.DirectorySeparatorChar)));
        return candidate.StartsWith(basePrefix, StringComparison.Ordinal) ? candidate : null;
    }

    public static void SafeDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup for staging/temp directories.
        }
    }

    private static async Task DisposeAndDeleteSnapshotAsync(FileStream? stream, string snapshotPath)
    {
        if (stream is not null)
        {
            try
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // Best effort.
            }
        }

        try
        {
            if (File.Exists(snapshotPath))
                File.Delete(snapshotPath);
        }
        catch
        {
            // Best effort.
        }
    }

    private sealed record ScannedEntry(ZipArchiveEntry Entry, string NormalizedPath, bool IsDirectory);

    private sealed record ArchiveScanResult(
        bool Succeeded,
        VsixFailureCode FailureCode,
        string? FailureMessage,
        int EntryCount,
        long TotalUncompressedBytes,
        IReadOnlyList<ScannedEntry> OrderedEntries,
        Dictionary<string, ZipArchiveEntry> FileEntriesByNormalizedPath);

    private static async Task<ArchiveScanResult> ScanAndValidateEntriesAsync(
        ZipArchive archive,
        VsixSecurityLimits limits,
        bool verifyDecompressedBytes,
        CancellationToken cancellation)
    {
        var ordered = new List<ScannedEntry>();
        var fileEntries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        var explicitDirEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allDirPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        int entryCount = 0;
        long actualTotalBytes = 0;
        var scratchBuffer = verifyDecompressedBytes ? new byte[CopyBufferSize] : null;

        foreach (var entry in archive.Entries)
        {
            cancellation.ThrowIfCancellationRequested();

            entryCount++;
            if (entryCount > limits.MaxEntryCount)
            {
                return new ArchiveScanResult(
                    false,
                    VsixFailureCode.TooManyEntries,
                    $"VSIX archive entry count exceeds limit ({limits.MaxEntryCount}).",
                    entryCount,
                    0,
                    [],
                    fileEntries);
            }

            if (IsSymlinkOrSpecialEntry(entry))
            {
                return new ArchiveScanResult(
                    false,
                    VsixFailureCode.SymlinkOrSpecialEntryDetected,
                    $"VSIX archive contains a symlink or special filesystem entry: '{entry.FullName}'.",
                    entryCount,
                    0,
                    [],
                    fileEntries);
            }

            var pathCheck = ValidateAndNormalizeEntryPath(entry.FullName, limits);
            if (!pathCheck.Succeeded)
            {
                return new ArchiveScanResult(
                    false,
                    pathCheck.FailureCode,
                    pathCheck.FailureMessage,
                    entryCount,
                    0,
                    [],
                    fileEntries);
            }

            var normalized = pathCheck.NormalizedPath!;
            bool isDirectory = pathCheck.IsDirectory;

            int slashIdx = normalized.IndexOf('/');
            while (slashIdx > 0)
            {
                var ancestor = normalized[..slashIdx];
                if (fileEntries.ContainsKey(ancestor))
                {
                    return new ArchiveScanResult(
                        false,
                        VsixFailureCode.DuplicateOrConflictingEntry,
                        $"Conflicting file/directory path in archive: '{ancestor}' and '{normalized}'.",
                        entryCount,
                        0,
                        [],
                        fileEntries);
                }

                allDirPaths.Add(ancestor);
                slashIdx = normalized.IndexOf('/', slashIdx + 1);
            }

            if (isDirectory)
            {
                if (entry.Length > 0)
                {
                    return new ArchiveScanResult(
                        false,
                        VsixFailureCode.InvalidArchive,
                        $"Directory entry '{normalized}' unexpectedly contains file payload ({entry.Length} bytes).",
                        entryCount,
                        0,
                        [],
                        fileEntries);
                }

                if (fileEntries.ContainsKey(normalized) || !explicitDirEntries.Add(normalized))
                {
                    return new ArchiveScanResult(
                        false,
                        VsixFailureCode.DuplicateOrConflictingEntry,
                        $"Duplicate or conflicting directory entry in archive: '{normalized}'.",
                        entryCount,
                        0,
                        [],
                        fileEntries);
                }

                allDirPaths.Add(normalized);
                ordered.Add(new ScannedEntry(entry, normalized, true));
                continue;
            }

            if (allDirPaths.Contains(normalized) || !fileEntries.TryAdd(normalized, entry))
            {
                return new ArchiveScanResult(
                    false,
                    VsixFailureCode.DuplicateOrConflictingEntry,
                    $"Duplicate or conflicting file entry in archive: '{normalized}'.",
                    entryCount,
                    0,
                    [],
                    fileEntries);
            }

            if (entry.Length < 0)
            {
                return new ArchiveScanResult(
                    false,
                    VsixFailureCode.InvalidArchive,
                    $"Archive entry '{normalized}' has an invalid declared size ({entry.Length} bytes).",
                    entryCount,
                    0,
                    [],
                    fileEntries);
            }

            if (verifyDecompressedBytes)
            {
                await using var entryStream = entry.Open();
                int read;
                while ((read = await entryStream.ReadAsync(scratchBuffer!, cancellation).ConfigureAwait(false)) > 0)
                {
                    actualTotalBytes += read;
                    if (actualTotalBytes > limits.MaxTotalUncompressedBytes)
                    {
                        return new ArchiveScanResult(
                            false,
                            VsixFailureCode.TotalUncompressedSizeExceeded,
                            $"Archive total decompressed size exceeds limit ({limits.MaxTotalUncompressedBytes} bytes).",
                            entryCount,
                            0,
                            [],
                            fileEntries);
                    }
                }
            }

            ordered.Add(new ScannedEntry(entry, normalized, false));
        }

        return new ArchiveScanResult(
            true,
            VsixFailureCode.None,
            null,
            entryCount,
            actualTotalBytes,
            ordered,
            fileEntries);
    }

    private static bool IsSymlinkOrSpecialEntry(ZipArchiveEntry entry)
    {
        int external = entry.ExternalAttributes;
        int unixMode = (external >> 16) & 0xFFFF;
        int posixType = unixMode & PosixFileTypeMask;
        if (posixType != 0 && posixType != PosixRegularFile && posixType != PosixDirectory)
            return true;

        int dosAttributes = external & 0xFFFF;
        if ((dosAttributes & WindowsReparsePointAttribute) != 0)
            return true;

        return false;
    }

    private readonly record struct PathValidationResult(
        bool Succeeded,
        VsixFailureCode FailureCode,
        string? FailureMessage,
        string? NormalizedPath,
        bool IsDirectory);

    private static PathValidationResult ValidateAndNormalizeEntryPath(string rawFullName, VsixSecurityLimits limits)
    {
        if (string.IsNullOrEmpty(rawFullName))
            return new(false, VsixFailureCode.PathTraversalDetected, "Archive contains an empty entry name.", null, false);

        if (rawFullName.Length > limits.MaxPathLength)
            return new(false, VsixFailureCode.PathDepthOrLengthExceeded, $"Archive entry path exceeds max length ({limits.MaxPathLength}): '{rawFullName}'.", null, false);

        foreach (char c in rawFullName)
        {
            if (c == '\0' || c < 0x20)
                return new(false, VsixFailureCode.PathTraversalDetected, $"Archive entry path contains illegal control character: '{rawFullName}'.", null, false);
        }

        if (rawFullName.StartsWith('/') || rawFullName.StartsWith('\\'))
            return new(false, VsixFailureCode.PathTraversalDetected, $"Archive entry uses an absolute path: '{rawFullName}'.", null, false);

        if (rawFullName.Length >= 2 && char.IsLetter(rawFullName[0]) && rawFullName[1] == ':')
            return new(false, VsixFailureCode.PathTraversalDetected, $"Archive entry uses a rooted drive path: '{rawFullName}'.", null, false);

        var unified = rawFullName.Replace('\\', '/');
        bool isDirectory = unified.EndsWith('/');
        var trimmed = isDirectory ? unified.TrimEnd('/') : unified;
        if (trimmed.Length == 0)
            return new(false, VsixFailureCode.PathTraversalDetected, $"Archive entry resolves to root directory: '{rawFullName}'.", null, false);

        var segments = trimmed.Split('/');
        if (segments.Length > limits.MaxDirectoryDepth)
            return new(false, VsixFailureCode.PathDepthOrLengthExceeded, $"Archive entry exceeds max directory depth ({limits.MaxDirectoryDepth}): '{rawFullName}'.", null, false);

        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment == "." || segment == "..")
                return new(false, VsixFailureCode.PathTraversalDetected, $"Archive entry contains path traversal or invalid segment: '{rawFullName}'.", null, false);

            if (segment.Contains(':'))
                return new(false, VsixFailureCode.PathTraversalDetected, $"Archive entry segment contains illegal colon: '{rawFullName}'.", null, false);
        }

        return new(true, VsixFailureCode.None, null, trimmed, isDirectory);
    }

    private sealed record ManifestParseResult(
        bool Succeeded,
        VsixFailureCode FailureCode,
        string? FailureMessage,
        ExtensionManifestInfo? Manifest,
        string? ResolvedRelativeMainEntry,
        string? ResolvedRelativeBrowserEntry);

    private sealed record VsixXmlMetadata(
        string? Publisher,
        string? Id,
        string? Version,
        string? TargetPlatform,
        string? ManifestAssetPath);

    private static async Task<ManifestParseResult> ParseManifestsAsync(
        ZipArchive archive,
        Dictionary<string, ZipArchiveEntry> fileEntries,
        VsixSecurityLimits limits,
        CancellationToken cancellation)
    {
        VsixXmlMetadata? vsixMeta = null;
        bool hasVsixManifest = fileEntries.TryGetValue("extension.vsixmanifest", out var vsixEntry);

        if (!hasVsixManifest && limits.RequireVsixManifest)
        {
            return new ManifestParseResult(
                false,
                VsixFailureCode.InvalidVsixManifest,
                "VSIX archive is missing required extension.vsixmanifest.",
                null,
                null,
                null);
        }

        if (hasVsixManifest && vsixEntry is not null)
        {
            var xmlBytes = await ReadEntryBoundedAsync(vsixEntry, limits.MaxManifestBytes, cancellation).ConfigureAwait(false);
            if (xmlBytes is null)
            {
                return new ManifestParseResult(
                    false,
                    VsixFailureCode.InvalidVsixManifest,
                    $"extension.vsixmanifest exceeds maximum manifest size ({limits.MaxManifestBytes} bytes).",
                    null,
                    null,
                    null);
            }

            if (!TryParseVsixManifestXml(xmlBytes, limits.MaxManifestBytes, out vsixMeta, out var xmlError))
            {
                return new ManifestParseResult(false, VsixFailureCode.InvalidVsixManifest, xmlError, null, null, null);
            }
        }

        string packageManifestPath = "extension/package.json";
        if (!string.IsNullOrWhiteSpace(vsixMeta?.ManifestAssetPath))
        {
            var normalizedAsset = vsixMeta.ManifestAssetPath.Replace('\\', '/').TrimStart('/');
            if (!string.Equals(normalizedAsset, "extension/package.json", StringComparison.OrdinalIgnoreCase))
            {
                if (!normalizedAsset.StartsWith("extension/", StringComparison.OrdinalIgnoreCase) ||
                    normalizedAsset.Contains("..", StringComparison.Ordinal))
                {
                    return new ManifestParseResult(
                        false,
                        VsixFailureCode.InvalidVsixManifest,
                        $"Manifest asset path in extension.vsixmanifest is outside extension/: '{vsixMeta.ManifestAssetPath}'.",
                        null,
                        null,
                        null);
                }

                packageManifestPath = normalizedAsset;
            }
        }

        if (!fileEntries.TryGetValue(packageManifestPath, out var packageEntry))
        {
            return new ManifestParseResult(
                false,
                VsixFailureCode.MissingPackageManifest,
                $"VSIX archive is missing required manifest '{packageManifestPath}'.",
                null,
                null,
                null);
        }

        var packageJsonBytes = await ReadEntryBoundedAsync(packageEntry, limits.MaxManifestBytes, cancellation).ConfigureAwait(false);
        if (packageJsonBytes is null)
        {
            return new ManifestParseResult(
                false,
                VsixFailureCode.InvalidPackageManifest,
                $"extension/package.json exceeds maximum manifest size ({limits.MaxManifestBytes} bytes).",
                null,
                null,
                null);
        }

        ManifestParseResult parsed;
        try
        {
            parsed = ParsePackageJson(packageJsonBytes, vsixMeta, hasVsixManifest, fileEntries);
        }
        catch (InvalidOperationException)
        {
            // JsonDocument defers decoding string escapes until the first value access.
            return new ManifestParseResult(false, VsixFailureCode.InvalidPackageManifest,
                "Unable to read string values from extension/package.json.", null, null, null);
        }
        if (parsed.Manifest?.LanguagePack is not { } pack)
            return parsed;
        if (!string.Equals(packageManifestPath, "extension/package.json", StringComparison.Ordinal))
            return InvalidLanguagePack("Language packs must use extension/package.json as their manifest.");
        var entry = fileEntries[$"extension/{pack.Path}"];
        var bytes = await ReadEntryBoundedAsync(entry, WorkbenchLanguagePackFormat.MaxCatalogBytes, cancellation).ConfigureAwait(false);
        if (bytes is null || !WorkbenchLanguagePackFormat.TryReadCatalog(bytes, out _))
            return InvalidLanguagePack("The catalog must be a bounded UTF-8 JSON object with unique message keys and plain text values.");
        return parsed with { Manifest = parsed.Manifest with { LanguagePack = pack with
        {
            CatalogSha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
        } } };
    }

    private static bool TryParseVsixManifestXml(
        byte[] bytes,
        int maxManifestBytes,
        out VsixXmlMetadata? metadata,
        out string? error)
    {
        metadata = null;
        error = null;
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
                MaxCharactersFromEntities = 0,
                MaxCharactersInDocument = maxManifestBytes,
            };

            using var reader = XmlReader.Create(ms, settings);
            var doc = XDocument.Load(reader, LoadOptions.None);
            var root = doc.Root;
            if (root is null || !string.Equals(root.Name.LocalName, "PackageManifest", StringComparison.Ordinal))
            {
                error = "extension.vsixmanifest root element must be <PackageManifest>.";
                return false;
            }

            var identity = root
                .Descendants()
                .FirstOrDefault(static e => string.Equals(e.Name.LocalName, "Identity", StringComparison.Ordinal));

            string? publisher = identity?.Attribute("Publisher")?.Value?.Trim();
            string? id = identity?.Attribute("Id")?.Value?.Trim();
            string? version = identity?.Attribute("Version")?.Value?.Trim();
            string? targetPlatform = identity?.Attribute("TargetPlatform")?.Value?.Trim();

            string? manifestAssetPath = root
                .Descendants()
                .Where(static e => string.Equals(e.Name.LocalName, "Asset", StringComparison.Ordinal))
                .FirstOrDefault(static e => string.Equals(
                    e.Attribute("Type")?.Value,
                    "Microsoft.VisualStudio.Code.Manifest",
                    StringComparison.OrdinalIgnoreCase))
                ?.Attribute("Path")?.Value?.Trim();

            metadata = new VsixXmlMetadata(publisher, id, version, targetPlatform, manifestAssetPath);
            return true;
        }
        catch (Exception ex) when (ex is XmlException or InvalidOperationException)
        {
            error = $"Malformed extension.vsixmanifest XML: {ex.Message}";
            return false;
        }
    }

    internal sealed record ParsedManifestContributions(
        IReadOnlyList<ExtensionCommandContribution> Commands,
        IReadOnlyList<ExtensionKeybindingContribution> Keybindings,
        IReadOnlyList<ExtensionMenuContribution> Menus,
        IReadOnlyList<ExtensionSubmenuContribution> Submenus,
        IReadOnlyList<string> ContributedSections,
        IReadOnlyList<ExtensionViewContainerContribution>? ViewContainers = null,
        IReadOnlyList<ExtensionViewContribution>? Views = null,
        IReadOnlyList<ExtensionLanguageServerContribution>? LanguageServers = null,
        IReadOnlyList<ExtensionLanguageContribution>? Languages = null,
        IReadOnlyList<ExtensionGrammarContribution>? Grammars = null,
        IReadOnlyList<ExtensionSemanticTokenTypeContribution>? SemanticTokenTypes = null)
    {
        public IReadOnlyList<ExtensionViewContainerContribution> ViewContainers { get; init; } = ViewContainers ?? [];
        public IReadOnlyList<ExtensionViewContribution> Views { get; init; } = Views ?? [];
        public IReadOnlyList<ExtensionLanguageServerContribution> LanguageServers { get; init; } = LanguageServers ?? [];
        public IReadOnlyList<ExtensionLanguageContribution> Languages { get; init; } = Languages ?? [];
        public IReadOnlyList<ExtensionGrammarContribution> Grammars { get; init; } = Grammars ?? [];
        public IReadOnlyList<ExtensionSemanticTokenTypeContribution> SemanticTokenTypes { get; init; } = SemanticTokenTypes ?? [];
    }

    public static bool TryParseContributionsFromPackageJsonBytes(
        byte[] packageJsonBytes,
        string extensionId,
        out ParsedManifestContributions? contributions,
        out string? error)
    {
        contributions = null;
        error = null;

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(packageJsonBytes, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
            });
        }
        catch (JsonException ex)
        {
            error = $"Malformed extension/package.json: {ex.Message}";
            return false;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "extension/package.json root must be a JSON object.";
                return false;
            }

            var parsed = ParseContributesSection(root, extensionId);
            if (!parsed.Succeeded)
            {
                error = parsed.FailureMessage;
                return false;
            }

            contributions = parsed.Contributions;
            return true;
        }
    }

    public static bool TryParseMenuGroup(string? rawGroup, out string? groupName, out int? groupOrder)
    {
        groupName = null;
        groupOrder = null;

        if (string.IsNullOrWhiteSpace(rawGroup))
            return true;

        var trimmed = rawGroup.Trim();
        int atIndex = trimmed.LastIndexOf('@');
        if (atIndex < 0)
        {
            groupName = trimmed;
            return true;
        }

        if (atIndex == 0)
            return false;

        var namePart = trimmed[..atIndex].Trim();
        var orderPart = trimmed[(atIndex + 1)..].Trim();
        if (namePart.Length == 0 || orderPart.Length == 0)
            return false;

        if (!int.TryParse(orderPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out int order))
            return false;

        groupName = namePart;
        groupOrder = order;
        return true;
    }

    private sealed record ContributesParseResult(
        bool Succeeded,
        VsixFailureCode FailureCode,
        string? FailureMessage,
        ParsedManifestContributions? Contributions);

    private static ContributesParseResult ParseContributesSection(JsonElement root, string extensionId)
    {
        var commands = new List<ExtensionCommandContribution>();
        var keybindings = new List<ExtensionKeybindingContribution>();
        var submenus = new List<ExtensionSubmenuContribution>();
        var menus = new List<ExtensionMenuContribution>();
        var viewContainers = new List<ExtensionViewContainerContribution>();
        var views = new List<ExtensionViewContribution>();
        var languageServers = new List<ExtensionLanguageServerContribution>();
        var languages = new List<ExtensionLanguageContribution>();
        var grammars = new List<ExtensionGrammarContribution>();
        var semanticTokenTypes = new List<ExtensionSemanticTokenTypeContribution>();
        var contributedSections = new List<string>();

        if (!root.TryGetProperty("contributes", out var contributesProp) || contributesProp.ValueKind == JsonValueKind.Null)
        {
            return new ContributesParseResult(
                true,
                VsixFailureCode.None,
                null,
                new ParsedManifestContributions(
                    commands,
                    keybindings,
                    menus,
                    submenus,
                    contributedSections,
                    viewContainers,
                    views,
                    languageServers,
                    languages,
                    grammars,
                    semanticTokenTypes));
        }

        if (contributesProp.ValueKind != JsonValueKind.Object)
            return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, "'contributes' must be a JSON object.", null);

        foreach (var section in contributesProp.EnumerateObject())
            contributedSections.Add(section.Name);
        contributedSections.Sort(StringComparer.Ordinal);

        // 1. contributes.commands
        if (contributesProp.TryGetProperty("commands", out var commandsProp) && commandsProp.ValueKind != JsonValueKind.Null)
        {
            if (commandsProp.ValueKind != JsonValueKind.Array)
                return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, "'contributes.commands' must be a JSON array.", null);

            var seenCommandIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var cmdElement in commandsProp.EnumerateArray())
            {
                if (cmdElement.ValueKind != JsonValueKind.Object)
                    return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, "Each entry in 'contributes.commands' must be a JSON object.", null);

                if (!TryReadRequiredString(cmdElement, "command", out var commandId))
                    return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, "Each command in 'contributes.commands' requires a non-empty 'command' ID.", null);

                if (!TryReadRequiredString(cmdElement, "title", out var title))
                    return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, $"Command '{commandId}' requires a non-empty 'title'.", null);

                if (!seenCommandIds.Add(commandId))
                {
                    return new ContributesParseResult(
                        false,
                        VsixFailureCode.DuplicateCommandContribution,
                        $"Duplicate command ID '{commandId}' declared in extension '{extensionId}'.",
                        null);
                }

                if (!TryReadOptionalNullableStringStrict(cmdElement, "category", out var category, out var catErr))
                    return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, catErr, null);

                if (!TryReadOptionalNullableStringStrict(cmdElement, "shortTitle", out var shortTitle, out var shortErr))
                    return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, shortErr, null);

                if (!TryReadOptionalNullableStringStrict(cmdElement, "enablement", out var enablement, out var enableErr))
                    return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, enableErr, null);

                string? icon = null;
                string? iconLight = null;
                string? iconDark = null;
                if (cmdElement.TryGetProperty("icon", out var iconProp))
                {
                    if (iconProp.ValueKind == JsonValueKind.String)
                    {
                        var s = iconProp.GetString();
                        if (!string.IsNullOrWhiteSpace(s))
                            icon = s.Trim();
                    }
                    else if (iconProp.ValueKind == JsonValueKind.Object)
                    {
                        if (iconProp.TryGetProperty("light", out var lightProp) && lightProp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(lightProp.GetString()))
                            iconLight = lightProp.GetString()!.Trim();
                        if (iconProp.TryGetProperty("dark", out var darkProp) && darkProp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(darkProp.GetString()))
                            iconDark = darkProp.GetString()!.Trim();
                        icon = iconDark ?? iconLight;
                    }
                }

                commands.Add(new ExtensionCommandContribution(
                    extensionId,
                    commandId,
                    title,
                    category,
                    shortTitle,
                    enablement,
                    Icon: icon,
                    IconLight: iconLight,
                    IconDark: iconDark));
            }
        }

        // 2. contributes.keybindings (supports both JSON array and single JSON object)
        if (contributesProp.TryGetProperty("keybindings", out var keybindingsProp) && keybindingsProp.ValueKind != JsonValueKind.Null)
        {
            if (keybindingsProp.ValueKind == JsonValueKind.Object)
            {
                if (!TryParseKeybindingObject(keybindingsProp, extensionId, declarationOrder: 0, out var kb, out var kbErr))
                    return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, kbErr, null);
                if (kb is not null)
                    keybindings.Add(kb);
            }
            else if (keybindingsProp.ValueKind == JsonValueKind.Array)
            {
                int kbOrder = 0;
                foreach (var kbElement in keybindingsProp.EnumerateArray())
                {
                    if (!TryParseKeybindingObject(kbElement, extensionId, kbOrder++, out var kb, out var kbErr))
                        return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, kbErr, null);
                    if (kb is not null)
                        keybindings.Add(kb);
                }
            }
            else
            {
                return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, "'contributes.keybindings' must be a JSON array or object.", null);
            }
        }

        // 3. contributes.submenus
        if (contributesProp.TryGetProperty("submenus", out var submenusProp) && submenusProp.ValueKind != JsonValueKind.Null)
        {
            if (submenusProp.ValueKind != JsonValueKind.Array)
                return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, "'contributes.submenus' must be a JSON array.", null);

            var seenSubmenuIds = new HashSet<string>(StringComparer.Ordinal);
            int subOrder = 0;
            foreach (var subElement in submenusProp.EnumerateArray())
            {
                if (subElement.ValueKind != JsonValueKind.Object)
                    return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, "Each entry in 'contributes.submenus' must be a JSON object.", null);

                if (!TryReadRequiredString(subElement, "id", out var submenuId))
                    return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, "Each submenu in 'contributes.submenus' requires a non-empty 'id'.", null);

                if (!TryReadRequiredString(subElement, "label", out var label))
                    return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, $"Submenu '{submenuId}' requires a non-empty 'label'.", null);

                if (!seenSubmenuIds.Add(submenuId))
                {
                    return new ContributesParseResult(
                        false,
                        VsixFailureCode.DuplicateSubmenuContribution,
                        $"Duplicate submenu ID '{submenuId}' declared in extension '{extensionId}'.",
                        null);
                }

                if (!TryReadOptionalIcon(subElement, out var icon, out var iconLight, out var iconDark, out var iconErr))
                    return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, iconErr, null);

                submenus.Add(new ExtensionSubmenuContribution(
                    extensionId,
                    submenuId,
                    label,
                    icon,
                    iconLight,
                    iconDark,
                    DeclarationOrder: subOrder++));
            }
        }

        // 4. contributes.menus
        if (contributesProp.TryGetProperty("menus", out var menusProp) && menusProp.ValueKind != JsonValueKind.Null)
        {
            if (menusProp.ValueKind != JsonValueKind.Object)
                return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, "'contributes.menus' must be a JSON object.", null);

            var submenuEdges = new Dictionary<string, List<string>>(StringComparer.Ordinal);

            foreach (var menuSection in menusProp.EnumerateObject())
            {
                var menuId = menuSection.Name.Trim();
                if (menuId.Length == 0)
                    return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, "'contributes.menus' contains an empty menu ID.", null);

                if (menuSection.Value.ValueKind != JsonValueKind.Array)
                    return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, $"'contributes.menus[\"{menuId}\"]' must be a JSON array.", null);

                int itemOrder = 0;
                foreach (var itemElement in menuSection.Value.EnumerateArray())
                {
                    if (itemElement.ValueKind != JsonValueKind.Object)
                        return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, $"Each entry in 'contributes.menus[\"{menuId}\"]' must be a JSON object.", null);

                    if (!TryReadOptionalStringStrict(itemElement, "command", out var cmdId, out var cmdErr))
                        return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, cmdErr, null);

                    if (!TryReadOptionalStringStrict(itemElement, "submenu", out var submenuRef, out var subErr))
                        return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, subErr, null);

                    if (cmdId is not null && submenuRef is not null)
                    {
                        return new ContributesParseResult(
                            false,
                            VsixFailureCode.InvalidPackageManifest,
                            $"Menu item in '{menuId}' cannot specify both 'command' and 'submenu'.",
                            null);
                    }

                    if (cmdId is null && submenuRef is null)
                    {
                        return new ContributesParseResult(
                            false,
                            VsixFailureCode.InvalidPackageManifest,
                            $"Menu item in '{menuId}' must specify either 'command' or 'submenu'.",
                            null);
                    }

                    if (!TryReadOptionalStringStrict(itemElement, "alt", out var altCmdId, out var altErr))
                        return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, altErr, null);

                    if (submenuRef is not null)
                    {
                        if (string.Equals(menuId, "commandPalette", StringComparison.Ordinal))
                        {
                            return new ContributesParseResult(
                                false,
                                VsixFailureCode.InvalidPackageManifest,
                                "Menu 'commandPalette' cannot contain 'submenu' entries.",
                                null);
                        }

                        if (altCmdId is not null)
                        {
                            return new ContributesParseResult(
                                false,
                                VsixFailureCode.InvalidPackageManifest,
                                $"Submenu item '{submenuRef}' in '{menuId}' cannot specify 'alt'.",
                                null);
                        }

                        if (string.Equals(menuId, submenuRef, StringComparison.Ordinal))
                        {
                            return new ContributesParseResult(
                                false,
                                VsixFailureCode.InvalidPackageManifest,
                                $"Submenu '{submenuRef}' cannot reference itself directly.",
                                null);
                        }

                        if (!submenuEdges.TryGetValue(menuId, out var targets))
                        {
                            targets = [];
                            submenuEdges[menuId] = targets;
                        }
                        targets.Add(submenuRef);
                    }

                    if (!TryReadOptionalNullableStringStrict(itemElement, "when", out var whenClause, out var whenErr))
                        return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, whenErr, null);

                    if (!TryReadOptionalStringStrict(itemElement, "group", out var rawGroup, out var groupErr))
                        return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, groupErr, null);

                    string? groupName = null;
                    int? groupOrder = null;
                    if (rawGroup is not null && !TryParseMenuGroup(rawGroup, out groupName, out groupOrder))
                    {
                        return new ContributesParseResult(
                            false,
                            VsixFailureCode.InvalidPackageManifest,
                            $"Invalid menu group '{rawGroup}' in '{menuId}'. Expected '<group>' or '<group>@<integer>'.",
                            null);
                    }

                    menus.Add(new ExtensionMenuContribution(
                        ExtensionId: extensionId,
                        MenuId: menuId,
                        Kind: submenuRef is not null ? ExtensionMenuItemKind.Submenu : ExtensionMenuItemKind.Command,
                        CommandId: cmdId,
                        SubmenuId: submenuRef,
                        AltCommandId: altCmdId,
                        When: whenClause,
                        Group: rawGroup,
                        GroupName: groupName,
                        GroupOrder: groupOrder,
                        DeclarationOrder: itemOrder++));
                }
            }

            if (TryFindSubmenuCycle(submenuEdges, out var cycleChain))
            {
                return new ContributesParseResult(
                    false,
                    VsixFailureCode.InvalidPackageManifest,
                    $"Cyclic submenu reference detected: {string.Join(" -> ", cycleChain!)}.",
                    null);
            }
        }

        // 5. contributes.viewsContainers
        if (contributesProp.TryGetProperty("viewsContainers", out var viewContainersProp) && viewContainersProp.ValueKind != JsonValueKind.Null)
        {
            if (viewContainersProp.ValueKind != JsonValueKind.Object)
                return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, "'contributes.viewsContainers' must be a JSON object.", null);

            foreach (var locationSection in viewContainersProp.EnumerateObject())
            {
                var location = locationSection.Name.Trim();
                if (location.Length == 0)
                    return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, "'contributes.viewsContainers' contains an empty location key.", null);

                if (locationSection.Value.ValueKind != JsonValueKind.Array)
                    return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, $"'contributes.viewsContainers[\"{location}\"]' must be a JSON array.", null);

                int containerOrder = 0;
                foreach (var containerEl in locationSection.Value.EnumerateArray())
                {
                    if (containerEl.ValueKind != JsonValueKind.Object)
                        return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, $"Each entry in 'contributes.viewsContainers[\"{location}\"]' must be a JSON object.", null);

                    if (!TryReadRequiredString(containerEl, "id", out var containerId))
                        return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, $"Each view container in 'contributes.viewsContainers[\"{location}\"]' requires a non-empty 'id'.", null);

                    if (!TryReadRequiredString(containerEl, "title", out var containerTitle))
                        return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, $"View container '{containerId}' requires a non-empty 'title'.", null);

                    if (!TryReadOptionalIcon(containerEl, out var icon, out var iconLight, out var iconDark, out var iconErr))
                        return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, iconErr, null);

                    if (!TryReadOptionalNullableStringStrict(containerEl, "when", out var containerWhen, out var whenError))
                        return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, whenError, null);

                    var iconPath = icon ?? iconDark ?? iconLight;
                    viewContainers.Add(new ExtensionViewContainerContribution(
                        Location: location,
                        Id: containerId,
                        Title: containerTitle,
                        IconPath: iconPath,
                        ExtensionId: extensionId,
                        DeclarationOrder: containerOrder++,
                        When: containerWhen,
                        IconLight: iconLight,
                        IconDark: iconDark));
                }
            }
        }

        // 6. contributes.views
        if (contributesProp.TryGetProperty("views", out var viewsProp) && viewsProp.ValueKind != JsonValueKind.Null)
        {
            if (viewsProp.ValueKind != JsonValueKind.Object)
                return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, "'contributes.views' must be a JSON object.", null);

            foreach (var locationSection in viewsProp.EnumerateObject())
            {
                var location = locationSection.Name.Trim();
                if (location.Length == 0)
                    return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, "'contributes.views' contains an empty location key.", null);

                if (locationSection.Value.ValueKind != JsonValueKind.Array)
                    return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, $"'contributes.views[\"{location}\"]' must be a JSON array.", null);

                int viewOrder = 0;
                foreach (var viewEl in locationSection.Value.EnumerateArray())
                {
                    if (viewEl.ValueKind != JsonValueKind.Object)
                        return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, $"Each entry in 'contributes.views[\"{location}\"]' must be a JSON object.", null);

                    if (!TryReadRequiredString(viewEl, "id", out var viewId))
                        return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, $"Each view in 'contributes.views[\"{location}\"]' requires a non-empty 'id'.", null);

                    if (!TryReadRequiredString(viewEl, "name", out var viewName))
                        return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, $"View '{viewId}' requires a non-empty 'name'.", null);

                    if (!TryReadOptionalNullableStringStrict(viewEl, "contextualTitle", out var contextualTitle, out var ctxErr))
                        return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, ctxErr, null);

                    if (!TryReadOptionalNullableStringStrict(viewEl, "when", out var whenClause, out var whenErr))
                        return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, whenErr, null);

                    if (!TryReadOptionalIcon(viewEl, out var icon, out var iconLight, out var iconDark, out var iconErr))
                        return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, iconErr, null);

                    if (!TryReadOptionalNullableStringStrict(viewEl, "visibility", out var visibility, out var visErr))
                        return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, visErr, null);

                    if (!TryReadOptionalNullableStringStrict(viewEl, "type", out var viewType, out var typeError))
                        return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, typeError, null);

                    views.Add(new ExtensionViewContribution(
                        Location: location,
                        Id: viewId,
                        Name: viewName,
                        ContextualTitle: contextualTitle,
                        When: whenClause,
                        IconPath: icon ?? iconDark ?? iconLight,
                        Visibility: visibility,
                        ExtensionId: extensionId,
                        DeclarationOrder: viewOrder++,
                        Kind: viewType switch
                        {
                            null or "tree" => ExtensionViewKind.Tree,
                            "webview" => ExtensionViewKind.Webview,
                            _ => ExtensionViewKind.Unsupported,
                        }));
                }
            }
        }

        // 7. contributes.awacode.languageServers (supports both array and keyed object forms)
        if (contributesProp.TryGetProperty("awacode", out var awacodeProp) && awacodeProp.ValueKind != JsonValueKind.Null)
        {
            if (awacodeProp.ValueKind != JsonValueKind.Object)
                return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, "'contributes.awacode' must be a JSON object.", null);

            if (awacodeProp.TryGetProperty("languageServers", out var lsProp) && lsProp.ValueKind != JsonValueKind.Null)
            {
                if (lsProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var lsEl in lsProp.EnumerateArray())
                    {
                        if (!TryParseLanguageServerObject(lsEl, fallbackId: null, extensionId, out var ls, out var lsErr))
                            return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, lsErr, null);
                        languageServers.Add(ls!);
                    }
                }
                else if (lsProp.ValueKind == JsonValueKind.Object)
                {
                    foreach (var lsEntry in lsProp.EnumerateObject())
                    {
                        var keyId = lsEntry.Name.Trim();
                        if (keyId.Length == 0)
                            return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, "'contributes.awacode.languageServers' contains an empty server ID key.", null);

                        if (!TryParseLanguageServerObject(lsEntry.Value, fallbackId: keyId, extensionId, out var ls, out var lsErr))
                            return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, lsErr, null);
                        languageServers.Add(ls!);
                    }
                }
                else
                {
                    return new ContributesParseResult(false, VsixFailureCode.InvalidPackageManifest, "'contributes.awacode.languageServers' must be a JSON array or object.", null);
                }
            }
        }

        // 8. contributes.languages (tolerant of third-party VS Code language manifests)
        if (contributesProp.TryGetProperty("languages", out var languagesProp) && languagesProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var langEl in languagesProp.EnumerateArray())
            {
                if (langEl.ValueKind != JsonValueKind.Object)
                    continue;
                if (!TryReadRequiredString(langEl, "id", out var langId))
                    continue;

                var aliases = ReadLenientStringArray(langEl, "aliases");
                var extensions = ReadLenientStringArray(langEl, "extensions");
                var filenames = ReadLenientStringArray(langEl, "filenames");
                var filenamePatterns = ReadLenientStringArray(langEl, "filenamePatterns");
                var firstLine = ReadLenientString(langEl, "firstLine");
                var configPath = ReadLenientString(langEl, "configuration");

                languages.Add(new ExtensionLanguageContribution(
                    Id: langId,
                    Aliases: aliases,
                    Extensions: extensions,
                    Filenames: filenames,
                    FilenamePatterns: filenamePatterns,
                    FirstLine: firstLine,
                    ConfigurationPath: configPath,
                    ExtensionId: extensionId));
            }
        }

        // 9. contributes.grammars (TextMate grammars & injectTo injection grammars)
        if (contributesProp.TryGetProperty("grammars", out var grammarsProp) && grammarsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var gramEl in grammarsProp.EnumerateArray())
            {
                if (gramEl.ValueKind != JsonValueKind.Object)
                    continue;
                var scopeName = ReadLenientString(gramEl, "scopeName");
                var gramPath = ReadLenientString(gramEl, "path");
                if (string.IsNullOrWhiteSpace(scopeName) || string.IsNullOrWhiteSpace(gramPath))
                    continue;

                var gramLang = ReadLenientString(gramEl, "language");
                var injectTo = ReadLenientStringArray(gramEl, "injectTo");
                Dictionary<string, string>? embeddedLanguages = null;
                if (gramEl.TryGetProperty("embeddedLanguages", out var embEl) && embEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (var embProp in embEl.EnumerateObject())
                    {
                        if (embProp.Value.ValueKind != JsonValueKind.String) continue;
                        var val = embProp.Value.GetString()?.Trim();
                        if (string.IsNullOrWhiteSpace(embProp.Name) || string.IsNullOrWhiteSpace(val)) continue;
                        embeddedLanguages ??= new Dictionary<string, string>(StringComparer.Ordinal);
                        embeddedLanguages[embProp.Name.Trim()] = val;
                    }
                }

                grammars.Add(new ExtensionGrammarContribution(
                    ScopeName: scopeName,
                    Path: gramPath,
                    LanguageId: gramLang,
                    InjectTo: injectTo,
                    EmbeddedLanguages: embeddedLanguages,
                    ExtensionId: extensionId));
            }
        }

        // 10. contributes.semanticTokenTypes (custom LSP semantic token superType inheritance)
        if (contributesProp.TryGetProperty("semanticTokenTypes", out var semTypesProp) && semTypesProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var stEl in semTypesProp.EnumerateArray())
            {
                if (stEl.ValueKind != JsonValueKind.Object)
                    continue;
                var stId = ReadLenientString(stEl, "id");
                if (string.IsNullOrWhiteSpace(stId))
                    continue;

                semanticTokenTypes.Add(new ExtensionSemanticTokenTypeContribution(
                    Id: stId,
                    SuperType: ReadLenientString(stEl, "superType"),
                    Description: ReadLenientString(stEl, "description"),
                    ExtensionId: extensionId));
            }
        }

        return new ContributesParseResult(
            true,
            VsixFailureCode.None,
            null,
            new ParsedManifestContributions(
                commands,
                keybindings,
                menus,
                submenus,
                contributedSections,
                viewContainers,
                views,
                languageServers,
                languages,
                grammars,
                semanticTokenTypes));
    }

    private static string? ReadLenientString(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var prop) || prop.ValueKind != JsonValueKind.String)
            return null;
        var s = prop.GetString()?.Trim();
        return string.IsNullOrEmpty(s) ? null : s;
    }

    private static IReadOnlyList<string> ReadLenientStringArray(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var prop) || prop.ValueKind != JsonValueKind.Array)
            return [];
        List<string>? list = null;
        foreach (var item in prop.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) continue;
            var s = item.GetString()?.Trim();
            if (string.IsNullOrEmpty(s)) continue;
            list ??= [];
            list.Add(s);
        }
        return list is not null ? list : [];
    }

    private static bool TryParseLanguageServerObject(
        JsonElement lsElement,
        string? fallbackId,
        string extensionId,
        out ExtensionLanguageServerContribution? contribution,
        out string? error)
    {
        contribution = null;
        error = null;

        if (lsElement.ValueKind != JsonValueKind.Object)
        {
            error = "Each entry in 'contributes.awacode.languageServers' must be a JSON object.";
            return false;
        }

        if (!TryReadOptionalNullableStringStrict(lsElement, "id", out var explicitId, out error))
            return false;

        var id = explicitId ?? fallbackId;
        if (string.IsNullOrWhiteSpace(id))
        {
            error = "Each language server in 'contributes.awacode.languageServers' requires a non-empty 'id'.";
            return false;
        }

        IReadOnlyList<string> languageIds;
        if (lsElement.TryGetProperty("languageIds", out var langIdsProp) && langIdsProp.ValueKind != JsonValueKind.Null)
        {
            if (!TryReadOptionalStringArray(lsElement, "languageIds", out languageIds, out error))
                return false;
        }
        else if (lsElement.TryGetProperty("languages", out var langsProp) && langsProp.ValueKind != JsonValueKind.Null)
        {
            if (!TryReadOptionalStringArray(lsElement, "languages", out languageIds, out error))
                return false;
        }
        else
        {
            languageIds = [];
        }

        if (!TryReadOptionalNullableStringStrict(lsElement, "backend", out var backend, out error))
            return false;
        backend ??= fallbackId;

        if (!TryReadOptionalNullableStringStrict(lsElement, "command", out var command, out error))
            return false;
        if (command is null && !TryReadOptionalNullableStringStrict(lsElement, "executableHint", out command, out error))
            return false;

        if (!TryReadOptionalStringArray(lsElement, "args", out var args, out error))
            return false;

        if (!TryReadOptionalNullableStringStrict(lsElement, "displayName", out var displayName, out error))
            return false;
        if (displayName is null && !TryReadOptionalNullableStringStrict(lsElement, "name", out displayName, out error))
            return false;

        contribution = new ExtensionLanguageServerContribution(
            Id: id,
            LanguageIds: languageIds,
            Backend: backend,
            Command: command,
            Args: args,
            DisplayName: displayName,
            ExtensionId: extensionId);
        return true;
    }

    private static bool TryParseKeybindingObject(
        JsonElement kbElement,
        string extensionId,
        int declarationOrder,
        out ExtensionKeybindingContribution? keybinding,
        out string? error)
    {
        keybinding = null;
        error = null;

        if (kbElement.ValueKind != JsonValueKind.Object)
        {
            error = "Each entry in 'contributes.keybindings' must be a JSON object.";
            return false;
        }

        if (!TryReadRequiredString(kbElement, "command", out var commandId))
        {
            error = "Each keybinding in 'contributes.keybindings' requires a non-empty 'command' ID.";
            return false;
        }

        if (!TryReadOptionalStringStrict(kbElement, "key", out var key, out error))
            return false;
        if (!TryReadOptionalStringStrict(kbElement, "mac", out var mac, out error))
            return false;
        if (!TryReadOptionalStringStrict(kbElement, "win", out var win, out error))
            return false;
        if (!TryReadOptionalStringStrict(kbElement, "linux", out var linux, out error))
            return false;

        if (!TryReadOptionalNullableStringStrict(kbElement, "when", out var whenClause, out error))
            return false;

        // VS Code's runtime ignores a descriptor with no applicable binding.
        // A command without a default shortcut can still be invoked or bound by the user.
        if (key is null && mac is null && win is null && linux is null)
            return true;

        string? argsJson = null;
        if (kbElement.TryGetProperty("args", out var argsProp) && argsProp.ValueKind != JsonValueKind.Null)
            argsJson = argsProp.GetRawText();

        keybinding = new ExtensionKeybindingContribution(
            ExtensionId: extensionId,
            CommandId: commandId,
            Key: key,
            Mac: mac,
            Win: win,
            Linux: linux,
            When: whenClause,
            ArgsJson: argsJson,
            DeclarationOrder: declarationOrder);
        return true;
    }

    private static bool TryReadOptionalIcon(
        JsonElement obj,
        out string? icon,
        out string? iconLight,
        out string? iconDark,
        out string? error)
    {
        icon = null;
        iconLight = null;
        iconDark = null;
        error = null;

        if (!obj.TryGetProperty("icon", out var prop) || prop.ValueKind == JsonValueKind.Null)
            return true;

        if (prop.ValueKind == JsonValueKind.String)
        {
            var s = prop.GetString()?.Trim();
            if (string.IsNullOrEmpty(s))
            {
                error = "'icon' must be a non-empty string or { light, dark } object.";
                return false;
            }
            icon = s;
            return true;
        }

        if (prop.ValueKind == JsonValueKind.Object)
        {
            if (!TryReadOptionalStringStrict(prop, "light", out iconLight, out error))
                return false;
            if (!TryReadOptionalStringStrict(prop, "dark", out iconDark, out error))
                return false;
            if (iconLight is null && iconDark is null)
            {
                error = "'icon' object must specify at least one of 'light' or 'dark'.";
                return false;
            }
            return true;
        }

        error = "'icon' must be a string or { light, dark } object.";
        return false;
    }

    private static bool TryFindSubmenuCycle(
        Dictionary<string, List<string>> edges,
        out IReadOnlyList<string>? cycle)
    {
        cycle = null;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        var path = new List<string>();

        bool Dfs(string node, out List<string>? found)
        {
            found = null;
            if (!edges.TryGetValue(node, out var nextNodes))
                return false;

            visiting.Add(node);
            path.Add(node);

            foreach (var next in nextNodes)
            {
                if (visiting.Contains(next))
                {
                    int idx = path.IndexOf(next);
                    found = [.. path[idx..], next];
                    return true;
                }

                if (!visited.Contains(next) && Dfs(next, out found))
                    return true;
            }

            path.RemoveAt(path.Count - 1);
            visiting.Remove(node);
            visited.Add(node);
            return false;
        }

        foreach (var start in edges.Keys)
        {
            if (!visited.Contains(start) && Dfs(start, out var found))
            {
                cycle = found;
                return true;
            }
        }

        return false;
    }

    private static bool TryReadOptionalNullableStringStrict(JsonElement obj, string property, out string? value, out string? error)
    {
        value = null;
        error = null;
        if (!obj.TryGetProperty(property, out var prop) || prop.ValueKind == JsonValueKind.Null)
            return true;
        if (prop.ValueKind != JsonValueKind.String)
        {
            error = $"'{property}' must be a string.";
            return false;
        }
        var raw = prop.GetString()?.Trim();
        value = string.IsNullOrEmpty(raw) ? null : raw;
        return true;
    }

    private static ManifestParseResult ParsePackageJson(
        byte[] packageJsonBytes,
        VsixXmlMetadata? vsixMeta,
        bool hasVsixManifest,
        Dictionary<string, ZipArchiveEntry> fileEntries)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(packageJsonBytes, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
            });
        }
        catch (JsonException ex)
        {
            return new ManifestParseResult(false, VsixFailureCode.InvalidPackageManifest, $"Malformed extension/package.json: {ex.Message}", null, null, null);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new ManifestParseResult(false, VsixFailureCode.InvalidPackageManifest, "extension/package.json root must be a JSON object.", null, null, null);

            if (!TryReadRequiredString(root, "publisher", out var publisher) || !IsValidIdentifierToken(publisher))
                return new ManifestParseResult(false, VsixFailureCode.InvalidPackageManifest, "extension/package.json requires a valid 'publisher' identifier.", null, null, null);

            if (!TryReadRequiredString(root, "name", out var name) || !IsValidIdentifierToken(name))
                return new ManifestParseResult(false, VsixFailureCode.InvalidPackageManifest, "extension/package.json requires a valid 'name' identifier.", null, null, null);

            if (!TryReadRequiredString(root, "version", out var version) || !SemVer.TryParse(version, out _))
                return new ManifestParseResult(false, VsixFailureCode.InvalidPackageManifest, "extension/package.json requires a valid SemVer 'version'.", null, null, null);

            if (vsixMeta is not null)
            {
                if (!string.IsNullOrWhiteSpace(vsixMeta.Publisher) &&
                    !string.Equals(vsixMeta.Publisher, publisher, StringComparison.OrdinalIgnoreCase))
                {
                    return new ManifestParseResult(
                        false,
                        VsixFailureCode.VsixManifestMismatch,
                        $"extension.vsixmanifest Publisher '{vsixMeta.Publisher}' does not match package.json publisher '{publisher}'.",
                        null,
                        null,
                        null);
                }

                if (!string.IsNullOrWhiteSpace(vsixMeta.Id) &&
                    !string.Equals(vsixMeta.Id, name, StringComparison.OrdinalIgnoreCase))
                {
                    return new ManifestParseResult(
                        false,
                        VsixFailureCode.VsixManifestMismatch,
                        $"extension.vsixmanifest Id '{vsixMeta.Id}' does not match package.json name '{name}'.",
                        null,
                        null,
                        null);
                }

                if (!string.IsNullOrWhiteSpace(vsixMeta.Version) &&
                    !string.Equals(vsixMeta.Version, version, StringComparison.Ordinal))
                {
                    return new ManifestParseResult(
                        false,
                        VsixFailureCode.VsixManifestMismatch,
                        $"extension.vsixmanifest Version '{vsixMeta.Version}' does not match package.json version '{version}'.",
                        null,
                        null,
                        null);
                }
            }

            if (!root.TryGetProperty("engines", out var enginesProp) ||
                enginesProp.ValueKind != JsonValueKind.Object ||
                !TryReadRequiredString(enginesProp, "vscode", out var engineVscodeRange))
            {
                return new ManifestParseResult(false, VsixFailureCode.InvalidPackageManifest, "extension/package.json requires 'engines.vscode'.", null, null, null);
            }

            string? packageTargetPlatform = TryReadOptionalString(root, "targetPlatform");
            if (!string.IsNullOrWhiteSpace(vsixMeta?.TargetPlatform) &&
                !string.IsNullOrWhiteSpace(packageTargetPlatform) &&
                !string.Equals(vsixMeta.TargetPlatform, packageTargetPlatform, StringComparison.OrdinalIgnoreCase))
            {
                return new ManifestParseResult(
                    false,
                    VsixFailureCode.VsixManifestMismatch,
                    $"extension.vsixmanifest TargetPlatform '{vsixMeta.TargetPlatform}' does not match package.json targetPlatform '{packageTargetPlatform}'.",
                    null,
                    null,
                    null);
            }

            var targetPlatform = ExtensionTargetPlatform.Normalize(vsixMeta?.TargetPlatform ?? packageTargetPlatform);
            var extensionId = CanonicalizeExtensionId(publisher, name);

            string? displayName = TryReadOptionalString(root, "displayName");
            string? description = TryReadOptionalString(root, "description");

            if (!TryReadLanguagePackDeclaration(root, targetPlatform, fileEntries, out var languagePack, out var languagePackError))
                return InvalidLanguagePack(languagePackError!);

            if (!TryReadOptionalStringStrict(root, "main", out var mainRaw, out var mainTypeError))
                return new ManifestParseResult(false, VsixFailureCode.InvalidPackageManifest, mainTypeError, null, null, null);

            if (!TryReadOptionalStringStrict(root, "browser", out var browserRaw, out var browserTypeError))
                return new ManifestParseResult(false, VsixFailureCode.InvalidPackageManifest, browserTypeError, null, null, null);

            string? resolvedRelMain = null;
            if (mainRaw is not null)
            {
                var mainCheck = ResolveArchiveEntryPoint(mainRaw, fileEntries, "main");
                if (!mainCheck.Succeeded)
                    return new ManifestParseResult(false, mainCheck.FailureCode, mainCheck.FailureMessage, null, null, null);
                resolvedRelMain = mainCheck.RelativePathInsideExtension;
            }

            string? resolvedRelBrowser = null;
            if (browserRaw is not null)
            {
                var browserCheck = ResolveArchiveEntryPoint(browserRaw, fileEntries, "browser");
                if (!browserCheck.Succeeded)
                    return new ManifestParseResult(false, browserCheck.FailureCode, browserCheck.FailureMessage, null, null, null);
                resolvedRelBrowser = browserCheck.RelativePathInsideExtension;
            }

            if (!TryReadNativeMain(
                    root,
                    rel => fileEntries.ContainsKey($"extension/{rel}"),
                    out var nativeMain,
                    out var nativeFailure,
                    out var nativeError))
            {
                return new ManifestParseResult(false, nativeFailure, nativeError, null, null, null);
            }

            var entryPointKind = (resolvedRelMain is not null, resolvedRelBrowser is not null) switch
            {
                (true, true) => ExtensionEntryPointKind.Dual,
                (true, false) => ExtensionEntryPointKind.NodeMain,
                (false, true) => ExtensionEntryPointKind.BrowserWorker,
                _ => ExtensionEntryPointKind.DeclarativeOnly,
            };

            if (!TryReadOptionalStringArray(root, "activationEvents", out var activationEvents, out var actErr))
                return new ManifestParseResult(false, VsixFailureCode.InvalidPackageManifest, actErr, null, null, null);

            if (!TryReadExtensionKind(root, out var extensionKinds, out var kindErr))
                return new ManifestParseResult(false, VsixFailureCode.InvalidPackageManifest, kindErr, null, null, null);

            if (!TryReadExtensionIdArray(root, "extensionDependencies", out var dependencies, out var depErr))
                return new ManifestParseResult(false, VsixFailureCode.InvalidPackageManifest, depErr, null, null, null);

            if (!TryReadExtensionIdArray(root, "extensionPack", out var extensionPack, out var packErr))
                return new ManifestParseResult(false, VsixFailureCode.InvalidPackageManifest, packErr, null, null, null);

            if (!TryReadOptionalStringArray(root, "enabledApiProposals", out var proposedApis, out var propErr))
                return new ManifestParseResult(false, VsixFailureCode.InvalidPackageManifest, propErr, null, null, null);

            var contributesResult = ParseContributesSection(root, extensionId);
            if (!contributesResult.Succeeded)
                return new ManifestParseResult(false, contributesResult.FailureCode, contributesResult.FailureMessage, null, null, null);

            var parsedContributes = contributesResult.Contributions!;

            var manifest = new ExtensionManifestInfo(
                ExtensionId: extensionId,
                Publisher: publisher,
                Name: name,
                Version: version,
                DisplayName: displayName,
                Description: description,
                EngineVscodeRange: engineVscodeRange,
                TargetPlatform: targetPlatform,
                Main: resolvedRelMain is null ? null : $"./{resolvedRelMain}",
                Browser: resolvedRelBrowser is null ? null : $"./{resolvedRelBrowser}",
                EntryPointKind: entryPointKind,
                ActivationEvents: IncludeImplicitLanguageActivationEvents(root, activationEvents),
                ExtensionKinds: extensionKinds,
                ExtensionDependencies: dependencies,
                ExtensionPack: extensionPack,
                EnabledApiProposals: proposedApis,
                Commands: parsedContributes.Commands,
                ContributedSections: parsedContributes.ContributedSections,
                HasVsixManifest: hasVsixManifest,
                Keybindings: parsedContributes.Keybindings,
                Menus: parsedContributes.Menus,
                Submenus: parsedContributes.Submenus,
                ViewContainers: parsedContributes.ViewContainers,
                Views: parsedContributes.Views,
                LanguageServers: parsedContributes.LanguageServers,
                LanguagePack: languagePack,
                Languages: parsedContributes.Languages,
                Grammars: parsedContributes.Grammars,
                SemanticTokenTypes: parsedContributes.SemanticTokenTypes)
            {
                NativeMain = nativeMain,
            };

            return new ManifestParseResult(true, VsixFailureCode.None, null, manifest, resolvedRelMain, resolvedRelBrowser);
        }
    }

    private readonly record struct EntryPointCheckResult(
        bool Succeeded,
        VsixFailureCode FailureCode,
        string? FailureMessage,
        string? RelativePathInsideExtension);

    private static EntryPointCheckResult ResolveArchiveEntryPoint(
        string rawPath,
        Dictionary<string, ZipArchiveEntry> fileEntries,
        string fieldName)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return new(false, VsixFailureCode.InvalidPackageManifest, $"'{fieldName}' cannot be empty.", null);

        var trimmed = rawPath.Trim();
        if (trimmed.Contains('\0') ||
            trimmed.StartsWith('/') ||
            trimmed.StartsWith('\\') ||
            (trimmed.Length >= 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':'))
        {
            return new(false, VsixFailureCode.EntryPointOutOfBounds, $"'{fieldName}' must be a relative path inside extension/: '{rawPath}'.", null);
        }

        var unified = trimmed.Replace('\\', '/');
        var stack = new List<string>();
        foreach (var seg in unified.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg == ".")
                continue;
            if (seg == "..")
            {
                if (stack.Count == 0)
                    return new(false, VsixFailureCode.EntryPointOutOfBounds, $"'{fieldName}' escapes extension root: '{rawPath}'.", null);
                stack.RemoveAt(stack.Count - 1);
                continue;
            }
            if (seg.Contains(':'))
                return new(false, VsixFailureCode.EntryPointOutOfBounds, $"'{fieldName}' contains invalid segment: '{rawPath}'.", null);
            stack.Add(seg);
        }

        if (stack.Count == 0)
            return new(false, VsixFailureCode.EntryPointOutOfBounds, $"'{fieldName}' does not point to a file inside extension/: '{rawPath}'.", null);

        var rel = string.Join('/', stack);
        string[] candidates =
        [
            rel,
            $"{rel}.js",
            $"{rel}.cjs",
            $"{rel}.mjs",
            $"{rel}/index.js",
            $"{rel}/index.cjs",
            $"{rel}/index.mjs",
        ];

        foreach (var candidate in candidates)
        {
            var archiveKey = $"extension/{candidate}";
            if (fileEntries.TryGetValue(archiveKey, out var matchedEntry))
            {
                var actualNormalized = matchedEntry.FullName.Replace('\\', '/');
                var exactRelative = actualNormalized.StartsWith("extension/", StringComparison.OrdinalIgnoreCase)
                    ? actualNormalized["extension/".Length..]
                    : candidate;
                return new(true, VsixFailureCode.None, null, exactRelative);
            }
        }

        return new(false, VsixFailureCode.EntryPointMissing, $"Declared '{fieldName}' entry point '{rawPath}' does not exist in VSIX archive.", null);
    }

    private static async Task<byte[]?> ReadEntryBoundedAsync(ZipArchiveEntry entry, int maxBytes, CancellationToken cancellation)
    {
        if (entry.Length > maxBytes)
            return null;

        await using var stream = entry.Open();
        using var ms = new MemoryStream();
        var buffer = new byte[Math.Min(16384, maxBytes + 1)];
        int total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > maxBytes)
                return null;
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    public static string CanonicalizeExtensionId(string publisher, string name)
        => $"{publisher.Trim()}.{name.Trim()}".ToLowerInvariant();

    public static bool IsValidExtensionId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;
        var trimmed = value.Trim();
        int dot = trimmed.IndexOf('.');
        if (dot <= 0 || dot == trimmed.Length - 1)
            return false;
        var pub = trimmed[..dot];
        var name = trimmed[(dot + 1)..];
        return IsValidIdentifierToken(pub) && IsValidIdentifierToken(name);
    }

    public static bool IsValidIdentifierToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return false;
        var s = token.Trim();
        if (s.Length is 0 or > 128 || s.Contains("..", StringComparison.Ordinal))
            return false;
        if (!char.IsAsciiLetterOrDigit(s[0]))
            return false;
        foreach (char c in s)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
                return false;
        }
        return true;
    }

    private static bool TryReadRequiredString(JsonElement obj, string property, out string value)
    {
        value = string.Empty;
        if (!obj.TryGetProperty(property, out var prop) || prop.ValueKind != JsonValueKind.String)
            return false;
        var raw = prop.GetString();
        if (string.IsNullOrWhiteSpace(raw))
            return false;
        value = raw.Trim();
        return true;
    }

    private static string? TryReadOptionalString(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out var prop) || prop.ValueKind != JsonValueKind.String)
            return null;
        var raw = prop.GetString();
        return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
    }

    private static bool TryReadOptionalStringStrict(JsonElement obj, string property, out string? value, out string? error)
    {
        value = null;
        error = null;
        if (!obj.TryGetProperty(property, out var prop) || prop.ValueKind == JsonValueKind.Null)
            return true;
        if (prop.ValueKind != JsonValueKind.String)
        {
            error = $"'{property}' must be a string.";
            return false;
        }
        var raw = prop.GetString();
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = $"'{property}' must be a non-empty string when specified.";
            return false;
        }
        value = raw.Trim();
        return true;
    }

    private static IReadOnlyList<string> IncludeImplicitLanguageActivationEvents(
        JsonElement manifest, IReadOnlyList<string> explicitEvents)
    {
        if (!manifest.TryGetProperty("contributes", out var contributes) || contributes.ValueKind != JsonValueKind.Object ||
            !contributes.TryGetProperty("languages", out var languages) || languages.ValueKind != JsonValueKind.Array)
            return explicitEvents;

        List<string>? result = null;
        foreach (var language in languages.EnumerateArray())
        {
            if (language.ValueKind != JsonValueKind.Object ||
                !language.TryGetProperty("configuration", out var configuration) || configuration.ValueKind != JsonValueKind.String ||
                string.IsNullOrEmpty(configuration.GetString()) ||
                !language.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
                id.GetString() is not { Length: > 0 } languageId)
                continue;

            var activationEvent = $"onLanguage:{languageId}";
            if (!(result ?? explicitEvents).Contains(activationEvent, StringComparer.Ordinal))
            {
                result ??= [.. explicitEvents];
                result.Add(activationEvent);
            }
        }
        return result ?? explicitEvents;
    }

    private static bool TryReadOptionalStringArray(JsonElement obj, string property, out IReadOnlyList<string> values, out string? error)
    {
        values = [];
        error = null;
        if (!obj.TryGetProperty(property, out var prop) || prop.ValueKind == JsonValueKind.Null)
            return true;
        if (prop.ValueKind != JsonValueKind.Array)
        {
            error = $"'{property}' must be an array of strings.";
            return false;
        }
        var list = new List<string>();
        foreach (var item in prop.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                error = $"Every item in '{property}' must be a string.";
                return false;
            }
            var s = item.GetString()?.Trim();
            if (!string.IsNullOrEmpty(s))
                list.Add(s);
        }
        values = list;
        return true;
    }

    private static bool TryReadExtensionKind(JsonElement obj, out IReadOnlyList<string> values, out string? error)
    {
        values = [];
        error = null;
        if (!obj.TryGetProperty("extensionKind", out var prop) || prop.ValueKind == JsonValueKind.Null)
            return true;
        if (prop.ValueKind == JsonValueKind.String)
        {
            var s = prop.GetString()?.Trim();
            values = string.IsNullOrEmpty(s) ? [] : [s];
            return true;
        }
        return TryReadOptionalStringArray(obj, "extensionKind", out values, out error);
    }

    private static bool TryReadExtensionIdArray(JsonElement obj, string property, out IReadOnlyList<string> values, out string? error)
    {
        values = [];
        error = null;
        if (!TryReadOptionalStringArray(obj, property, out var rawList, out error))
            return false;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalized = new List<string>(rawList.Count);
        foreach (var raw in rawList)
        {
            if (!IsValidExtensionId(raw))
            {
                error = $"Invalid extension ID '{raw}' in '{property}'. Expected 'publisher.name'.";
                return false;
            }
            var canonical = raw.ToLowerInvariant();
            if (seen.Add(canonical))
                normalized.Add(canonical);
        }
        values = normalized;
        return true;
    }

    private static void EnsureSafeDirectoryPath(string stagingFullPath, string targetDir)
    {
        var relative = Path.GetRelativePath(stagingFullPath, targetDir);
        if (relative == ".")
            return;

        var current = stagingFullPath;
        foreach (var segment in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (Directory.Exists(current))
            {
                var info = new DirectoryInfo(current);
                if (info.LinkTarget is not null)
                    throw new IOException($"Refusing to traverse symlink directory during extraction: {current}");
            }
        }
    }
}

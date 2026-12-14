using System.Security.Cryptography;
using System.Text;
using AwA.Arc.Editor.Lsp;
using AwA.Code.Core.LanguageServices;

namespace AwA.Code.Desktop.LanguageServices;

/// <summary>
/// Read-only metadata tag describing a materialized Roslyn / <c>csharp-ls</c> metadata-as-source file.
/// </summary>
public sealed record LspMaterializedMetadataInfo(
    string MetadataUri,
    string FilePath,
    string ProjectName,
    string AssemblyName,
    string SymbolName,
    int HeaderLineCount,
    bool IsReadOnly = true,
    string DisplayTag = "[from metadata]");

/// <summary>
/// Materializes and caches read-only <c>[from metadata]</c> C# files from Roslyn / <c>csharp-ls</c>
/// (<c>csharp/metadata</c>) into an isolated per-session directory under
/// <c>Path.Combine(Path.GetTempPath(), "awacode-metadata", sessionId, ...)</c>.
/// Enforces strict path-traversal sanitization, marks materialized files read-only, tracks metadata tags
/// for read-only Workbench opening, and deletes the session directory completely on <see cref="Dispose"/>.
/// </summary>
public sealed class LspMetadataSourceStore : IDisposable
{
    private const int MaxSanitizedSegmentLength = 80;
    private const string MetadataHeaderPrefix = "// [from metadata]";

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private static readonly HashSet<string> WindowsReservedNames =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    ];

    private static readonly string[] RoslynTempMetadataDirectoryMarkers =
    [
        "MetadataAsSource",
        "RoslynMetadata",
        "SourceGeneratedDocuments",
        "VSGeneratedDocuments",
        "awacode-metadata",
    ];

    private readonly Lock cacheLock = new();
    private readonly SemaphoreSlim materializeGate = new(1, 1);
    private readonly Dictionary<string, LspMaterializedMetadataInfo> byMetadataUri = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LspMaterializedMetadataInfo> byNormalizedPath = new(PathComparer);
    private readonly string normalizedSessionDirectory;
    private readonly string normalizedTempRoot;
    private int disposed;

    public LspMetadataSourceStore(string? sessionId = null)
    {
        var safeSessionId = string.IsNullOrWhiteSpace(sessionId)
            ? Guid.NewGuid().ToString("N")
            : SanitizePathSegment(sessionId, Guid.NewGuid().ToString("N"));

        SessionId = safeSessionId;
        SessionDirectory = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "awacode-metadata", safeSessionId));
        normalizedSessionDirectory = LanguageServerConfigParser.NormalizePathWithRealTarget(SessionDirectory);
        normalizedTempRoot = LanguageServerConfigParser.NormalizePathWithRealTarget(Path.GetTempPath());
    }

    public string SessionId { get; }

    public string SessionDirectory { get; }

    /// <summary>
    /// Returns true when <paramref name="uri"/> refers to a Roslyn / <c>csharp-ls</c> metadata or source-generated
    /// document (<c>csharp:/metadata/...</c>, <c>csharp-metadata:/...</c>, <c>roslyn-source-generated:/...</c>,
    /// or a <c>file://</c> URI inside Roslyn's temp metadata directory or this session's materialized store).
    /// </summary>
    public bool IsMetadataUri(string uri)
    {
        if (string.IsNullOrWhiteSpace(uri))
            return false;

        var trimmed = uri.Trim();
        if (LspMetadataUriHelper.IsMetadataScheme(trimmed))
            return true;

        return TryParseTempMetadataFilePath(trimmed, out _);
    }

    /// <summary>Returns true when <paramref name="filePath"/> is a materialized or tracked read-only metadata file.</summary>
    public bool IsMetadataFile(string? filePath) => TryGetMetadataInfo(filePath, out _);

    /// <summary>Looks up the read-only metadata tag for a previously materialized file path.</summary>
    public bool TryGetMetadataInfo(string? filePath, out LspMaterializedMetadataInfo info)
    {
        info = null!;
        if (string.IsNullOrWhiteSpace(filePath) || Volatile.Read(ref disposed) != 0)
            return false;

        string normalized;
        try
        {
            normalized = LanguageServerConfigParser.NormalizePathWithRealTarget(filePath);
        }
        catch
        {
            return false;
        }

        lock (cacheLock)
            return byNormalizedPath.TryGetValue(normalized, out info!);
    }

    /// <summary>
    /// Resolves a metadata URI to a real readable read-only <c>.cs</c> file on disk.
    /// For non-file metadata URIs, queries <see cref="LanguageClient.RequestRoslynMetadataAsync(string, CancellationToken)"/>
    /// and caches the sanitized, header-tagged file under <see cref="SessionDirectory"/>.
    /// </summary>
    public async Task<string?> ResolveMetadataFilePathAsync(
        LanguageClient client,
        string metadataUri,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        return await ResolveMetadataFilePathCoreAsync(client, metadataUri, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Resolves a <c>file://</c> Roslyn temp metadata URI directly without requiring an LSP client,
    /// or delegates non-file metadata URIs when <paramref name="client"/> is available.
    /// </summary>
    internal async Task<string?> ResolveMetadataFilePathCoreAsync(
        LanguageClient? client,
        string metadataUri,
        CancellationToken ct = default)
    {
        if (Volatile.Read(ref disposed) != 0 || string.IsNullOrWhiteSpace(metadataUri))
            return null;

        var trimmedUri = metadataUri.Trim();
        if (!IsMetadataUri(trimmedUri))
            return null;

        // 1. Existing file:// Roslyn temp metadata path -> verify containment under temp metadata directory, tag read-only, no RPC.
        if (TryParseTempMetadataFilePath(trimmedUri, out var existingLocalPath))
        {
            if (!File.Exists(existingLocalPath))
                return null;

            var normalizedExisting = LanguageServerConfigParser.NormalizePathWithRealTarget(existingLocalPath);
            var existingSymbol = Path.GetFileNameWithoutExtension(existingLocalPath);
            var info = new LspMaterializedMetadataInfo(
                MetadataUri: trimmedUri,
                FilePath: existingLocalPath,
                ProjectName: string.Empty,
                AssemblyName: "Metadata",
                SymbolName: string.IsNullOrWhiteSpace(existingSymbol) ? "MetadataSymbol" : existingSymbol,
                HeaderLineCount: 0,
                IsReadOnly: true,
                DisplayTag: "[from metadata]");

            lock (cacheLock)
            {
                if (Volatile.Read(ref disposed) != 0)
                    return null;
                byMetadataUri[trimmedUri] = info;
                byNormalizedPath[normalizedExisting] = info;
            }

            return existingLocalPath;
        }

        // 2. Fast cache hit for already-materialized non-file metadata URI.
        if (TryGetCachedPath(trimmedUri, out var cachedPath))
            return cachedPath;

        if (client is null || !client.IsRunning)
            return null;

        await materializeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref disposed) != 0)
                return null;

            if (TryGetCachedPath(trimmedUri, out cachedPath))
                return cachedPath;

            var response = await client.RequestRoslynMetadataAsync(trimmedUri, ct).ConfigureAwait(false);
            if (response is null || Volatile.Read(ref disposed) != 0)
                return null;

            return MaterializeResponseLocked(trimmedUri, response);
        }
        finally
        {
            materializeGate.Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        lock (cacheLock)
        {
            byMetadataUri.Clear();
            byNormalizedPath.Clear();
        }

        CleanupSessionDirectory();
    }

    /// <summary>
    /// Sanitizes an assembly or symbol name into a safe single path segment, eliminating path separators,
    /// traversal sequences (<c>..</c>), control characters, invalid filename characters, and Windows reserved names.
    /// </summary>
    internal static string SanitizePathSegment(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;

        var trimmed = raw.Trim();
        var sb = new StringBuilder(Math.Min(trimmed.Length, MaxSanitizedSegmentLength));
        var lastWasUnderscore = false;

        for (var i = 0; i < trimmed.Length && sb.Length < MaxSanitizedSegmentLength; i++)
        {
            var c = trimmed[i];
            if (char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')
            {
                if (c == '_')
                {
                    if (!lastWasUnderscore)
                        sb.Append('_');
                    lastWasUnderscore = true;
                }
                else
                {
                    sb.Append(c);
                    lastWasUnderscore = false;
                }
            }
            else
            {
                if (sb.Length > 0 && !lastWasUnderscore)
                {
                    sb.Append('_');
                    lastWasUnderscore = true;
                }
            }
        }

        var cleaned = sb.ToString();

        // Neutralize any multi-dot sequences ("..", "...") so no traversal or relative segment can ever survive.
        while (cleaned.Contains("..", StringComparison.Ordinal))
            cleaned = cleaned.Replace("..", "_", StringComparison.Ordinal);

        cleaned = cleaned.Trim('.', '_', '-');
        if (string.IsNullOrWhiteSpace(cleaned))
            return fallback;

        if (cleaned.Length > MaxSanitizedSegmentLength)
            cleaned = cleaned[..MaxSanitizedSegmentLength].TrimEnd('.', '_', '-');

        if (string.IsNullOrWhiteSpace(cleaned))
            return fallback;

        var baseName = cleaned;
        var dotIdx = baseName.IndexOf('.');
        if (dotIdx > 0)
            baseName = baseName[..dotIdx];

        if (WindowsReservedNames.Contains(baseName))
            cleaned = "_" + cleaned;

        return cleaned;
    }

    private bool TryGetCachedPath(string metadataUri, out string filePath)
    {
        filePath = string.Empty;
        lock (cacheLock)
        {
            if (byMetadataUri.TryGetValue(metadataUri, out var existing) && File.Exists(existing.FilePath))
            {
                filePath = existing.FilePath;
                return true;
            }
        }

        return false;
    }

    private string? MaterializeResponseLocked(string metadataUri, RoslynMetadataResponse response)
    {
        if (Volatile.Read(ref disposed) != 0)
            return null;

        var rawAssembly = !string.IsNullOrWhiteSpace(response.AssemblyName)
            ? response.AssemblyName
            : TryExtractUriSegmentAfter(metadataUri, "assemblies") ?? "UnknownAssembly";

        var rawSymbol = !string.IsNullOrWhiteSpace(response.SymbolName)
            ? response.SymbolName
            : TryExtractSymbolFallbackFromUri(metadataUri) ?? "MetadataSymbol";

        var safeAssembly = SanitizePathSegment(rawAssembly, "UnknownAssembly");
        var safeSymbol = SanitizePathSegment(rawSymbol, "MetadataSymbol");
        if (safeSymbol.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && safeSymbol.Length > 3)
            safeSymbol = safeSymbol[..^3].TrimEnd('.', '_', '-');
        if (string.IsNullOrWhiteSpace(safeSymbol))
            safeSymbol = "MetadataSymbol";

        var uriHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(metadataUri)))[..8];
        var targetDirectory = Path.GetFullPath(Path.Combine(SessionDirectory, safeAssembly, uriHash));
        var targetFilePath = Path.GetFullPath(Path.Combine(targetDirectory, safeSymbol + ".cs"));

        // Defense-in-depth containment check: materialized path MUST remain strictly inside SessionDirectory.
        var normalizedTarget = LanguageServerConfigParser.NormalizePathWithRealTarget(targetFilePath);
        if (!LanguageServerConfigParser.IsPathEqualOrUnderDirectory(normalizedTarget, normalizedSessionDirectory))
            return null;

        var displayAssembly = SanitizeHeaderValue(rawAssembly);
        var displaySymbol = SanitizeHeaderValue(rawSymbol);
        var headerLine = $"{MetadataHeaderPrefix} Assembly: {displayAssembly}, Symbol: {displaySymbol}";

        string fullText;
        int headerLineCount;
        if (response.Source.StartsWith(MetadataHeaderPrefix, StringComparison.Ordinal))
        {
            fullText = response.Source;
            headerLineCount = 0;
        }
        else
        {
            fullText = headerLine + "\n" + response.Source;
            headerLineCount = 1;
        }

        Directory.CreateDirectory(targetDirectory);

        if (File.Exists(targetFilePath))
            TryClearReadOnlyAttribute(targetFilePath);

        File.WriteAllText(targetFilePath, fullText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        if (Volatile.Read(ref disposed) != 0)
        {
            CleanupSessionDirectory();
            return null;
        }

        try
        {
            var attrs = File.GetAttributes(targetFilePath);
            File.SetAttributes(targetFilePath, attrs | FileAttributes.ReadOnly);
        }
        catch
        {
        }

        var info = new LspMaterializedMetadataInfo(
            MetadataUri: metadataUri,
            FilePath: targetFilePath,
            ProjectName: response.ProjectName,
            AssemblyName: displayAssembly,
            SymbolName: displaySymbol,
            HeaderLineCount: headerLineCount,
            IsReadOnly: true,
            DisplayTag: "[from metadata]");

        lock (cacheLock)
        {
            if (Volatile.Read(ref disposed) != 0)
            {
                CleanupSessionDirectory();
                return null;
            }

            byMetadataUri[metadataUri] = info;
            byNormalizedPath[LanguageServerConfigParser.NormalizePathWithRealTarget(targetFilePath)] = info;
        }

        return targetFilePath;
    }

    private bool TryParseTempMetadataFilePath(string uri, out string localPath)
    {
        localPath = string.Empty;
        if (!uri.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            return false;

        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed) || !parsed.IsFile)
            return false;

        var rawLocalPath = parsed.LocalPath;
        if (string.IsNullOrWhiteSpace(rawLocalPath) || HasParentTraversalSegment(rawLocalPath))
            return false;

        string fullPath;
        string normalizedPath;
        try
        {
            fullPath = Path.GetFullPath(rawLocalPath);
            normalizedPath = LanguageServerConfigParser.NormalizePathWithRealTarget(fullPath);
        }
        catch
        {
            return false;
        }

        if (LanguageServerConfigParser.IsPathEqualOrUnderDirectory(normalizedPath, normalizedSessionDirectory))
        {
            localPath = fullPath;
            return true;
        }

        if (!LanguageServerConfigParser.IsPathEqualOrUnderDirectory(normalizedPath, normalizedTempRoot))
            return false;

        var relative = normalizedPath.Length > normalizedTempRoot.Length
            ? normalizedPath[normalizedTempRoot.Length..]
            : string.Empty;
        var segments = relative.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        for (var i = 0; i < segments.Length; i++)
        {
            for (var m = 0; m < RoslynTempMetadataDirectoryMarkers.Length; m++)
            {
                if (string.Equals(segments[i], RoslynTempMetadataDirectoryMarkers[m], PathComparison))
                {
                    localPath = fullPath;
                    return true;
                }
            }
        }

        return false;
    }

    private static bool HasParentTraversalSegment(string path)
    {
        var span = path.AsSpan();
        int start = 0;
        for (int i = 0; i <= span.Length; i++)
        {
            if (i == span.Length || span[i] == '/' || span[i] == '\\')
            {
                var segment = span.Slice(start, i - start);
                if (segment.SequenceEqual(".."))
                    return true;
                start = i + 1;
            }
        }
        return false;
    }

    private static string SanitizeHeaderValue(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "Unknown";

        var sb = new StringBuilder(raw.Length);
        for (var i = 0; i < raw.Length; i++)
        {
            var c = raw[i];
            if (c is '\r' or '\n' or '\0')
                sb.Append(' ');
            else
                sb.Append(c);
        }

        return sb.ToString().Trim();
    }

    private static string? TryExtractUriSegmentAfter(string uri, string markerSegment)
    {
        var queryIdx = uri.IndexOf('?');
        var pathPart = queryIdx >= 0 ? uri[..queryIdx] : uri;
        var segments = pathPart.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (string.Equals(segments[i], markerSegment, StringComparison.OrdinalIgnoreCase))
            {
                try { return Uri.UnescapeDataString(segments[i + 1]); }
                catch { return segments[i + 1]; }
            }
        }

        return null;
    }

    private static string? TryExtractSymbolFallbackFromUri(string uri)
    {
        var queryIdx = uri.IndexOf('?');
        var pathPart = queryIdx >= 0 ? uri[..queryIdx] : uri;
        var lastSlash = pathPart.LastIndexOfAny(['/', '\\']);
        if (lastSlash < 0 || lastSlash + 1 >= pathPart.Length)
            return null;

        var tail = pathPart[(lastSlash + 1)..];
        try { return Uri.UnescapeDataString(tail); }
        catch { return tail; }
    }

    private void CleanupSessionDirectory()
    {
        if (!Directory.Exists(SessionDirectory))
            return;

        try
        {
            foreach (var file in Directory.EnumerateFiles(SessionDirectory, "*", SearchOption.AllDirectories))
                TryClearReadOnlyAttribute(file);

            foreach (var dir in Directory.EnumerateDirectories(SessionDirectory, "*", SearchOption.AllDirectories))
                TryClearReadOnlyAttribute(dir);

            TryClearReadOnlyAttribute(SessionDirectory);
            Directory.Delete(SessionDirectory, recursive: true);
        }
        catch
        {
        }
    }

    private static void TryClearReadOnlyAttribute(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
        }
        catch
        {
        }
    }
}

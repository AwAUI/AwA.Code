using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AwA.Code.Core.LanguageServices;

namespace AwA.Code.Core.Configuration;

/// <summary>
/// Immutable snapshot of persisted Workspace Trust folders (<c>workspace-trust.json</c>).
/// Strictly independent from <c>ExtensionTrustStore</c> (<c>state.json</c>).
/// </summary>
public sealed record WorkspaceTrustSnapshot(
    IReadOnlyList<string> TrustedFolders,
    IReadOnlyList<string> DismissedFolders)
{
    public static WorkspaceTrustSnapshot Empty { get; } = new(Array.Empty<string>(), Array.Empty<string>());
}

/// <summary>
/// Thread-safe, reflection-free, atomic JSON store for VS Code-compatible Workspace Trust state
/// persisted at <c>&lt;ProfileDirectory&gt;/workspace-trust.json</c>.
/// Supports boundary-safe ancestor trust matching, symlink canonicalization, and dismissed folders
/// for <c>security.workspace.trust.startupPrompt == "once"</c>.
/// </summary>
public sealed class WorkspaceTrustStore
{
    public const string FileName = "workspace-trust.json";
    private const int CurrentSchemaVersion = 1;

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    private readonly Lock stateLock = new();
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private readonly List<string> trustedFolders = [];
    private readonly List<string> dismissedFolders = [];

    public WorkspaceTrustStore(string profileDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileDirectory);
        ProfileDirectory = Path.GetFullPath(profileDirectory);
        FilePath = Path.Combine(ProfileDirectory, FileName);
        TryLoadSnapshot();
    }

    public string ProfileDirectory { get; }
    public string FilePath { get; }

    /// <summary>
    /// Canonicalizes a folder path via <see cref="Path.GetFullPath(string)"/>, ancestor symlink resolution
    /// (resolving macOS <c>/var</c> -&gt; <c>/private/var</c>), and trimming trailing directory separators
    /// while preserving filesystem roots (<c>/</c>, <c>C:\</c>).
    /// </summary>
    public static string CanonicalizeFolderPath(string folderPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
        var trimmed = folderPath.Trim();
        var normalized = LanguageServerConfigParser.NormalizePathWithRealTarget(trimmed);

        var root = Path.GetPathRoot(normalized);
        if (!string.IsNullOrEmpty(root))
        {
            var rootTrimmed = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(normalized, rootTrimmed, PathComparison))
                return root;
        }

        return normalized;
    }

    /// <summary>
    /// Returns true if <paramref name="folderPath"/> equals or is a subdirectory of <paramref name="trustedAncestor"/>
    /// using boundary-safe segment matching (e.g. <c>/tmp/a</c> matches <c>/tmp/a/b</c> but NOT <c>/tmp/a2</c>).
    /// </summary>
    public static bool IsEqualOrSubdirectory(string folderPath, string trustedAncestor)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || string.IsNullOrWhiteSpace(trustedAncestor))
            return false;

        var candidate = CanonicalizeFolderPath(folderPath);
        var ancestor = CanonicalizeFolderPath(trustedAncestor);
        return IsCanonicalEqualOrSubdirectory(candidate, ancestor);
    }

    /// <summary>
    /// Synchronously loads the persisted snapshot from <see cref="FilePath"/> if present.
    /// Gracefully returns an empty snapshot when the file is missing or corrupt without throwing.
    /// </summary>
    public WorkspaceTrustSnapshot TryLoadSnapshot()
    {
        if (!File.Exists(FilePath))
            return GetSnapshot();

        try
        {
            var bytes = File.ReadAllBytes(FilePath);
            var parsed = ParseSnapshotUtf8(bytes);
            lock (stateLock)
            {
                trustedFolders.Clear();
                trustedFolders.AddRange(parsed.TrustedFolders);
                dismissedFolders.Clear();
                dismissedFolders.AddRange(parsed.DismissedFolders);
                return SnapshotLocked();
            }
        }
        catch
        {
            return GetSnapshot();
        }
    }

    public WorkspaceTrustSnapshot GetSnapshot()
    {
        lock (stateLock)
            return SnapshotLocked();
    }

    public IReadOnlyList<string> GetTrustedFolders()
    {
        lock (stateLock)
            return trustedFolders.Count == 0 ? Array.Empty<string>() : trustedFolders.ToArray();
    }

    public IReadOnlyList<string> GetDismissedFolders()
    {
        lock (stateLock)
            return dismissedFolders.Count == 0 ? Array.Empty<string>() : dismissedFolders.ToArray();
    }

    public bool IsFolderTrusted(string folderPath) =>
        FindTrustingFolder(folderPath) is not null;

    /// <summary>
    /// Returns the matching direct or ancestor trusted folder path covering <paramref name="folderPath"/>,
    /// preferring the most specific (longest) matching entry, or <see langword="null"/> if untrusted.
    /// </summary>
    public string? FindTrustingFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
            return null;

        string canonical;
        try { canonical = CanonicalizeFolderPath(folderPath); }
        catch { return null; }

        lock (stateLock)
        {
            string? best = null;
            for (int i = 0; i < trustedFolders.Count; i++)
            {
                var candidate = trustedFolders[i];
                if (IsCanonicalEqualOrSubdirectory(canonical, candidate))
                {
                    if (best is null || candidate.Length > best.Length)
                        best = candidate;
                }
            }
            return best;
        }
    }

    public bool IsFolderDismissed(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
            return false;

        string canonical;
        try { canonical = CanonicalizeFolderPath(folderPath); }
        catch { return false; }

        lock (stateLock)
        {
            for (int i = 0; i < dismissedFolders.Count; i++)
            {
                if (string.Equals(dismissedFolders[i], canonical, PathComparison))
                    return true;
            }
            return false;
        }
    }

    public async Task AddTrustedFolderAsync(string folderPath, CancellationToken ct = default)
    {
        var canonical = CanonicalizeFolderPath(folderPath);
        WorkspaceTrustSnapshot toPersist;
        bool changed = false;

        lock (stateLock)
        {
            bool exists = false;
            for (int i = 0; i < trustedFolders.Count; i++)
            {
                if (string.Equals(trustedFolders[i], canonical, PathComparison))
                {
                    exists = true;
                    break;
                }
            }

            if (!exists)
            {
                trustedFolders.Add(canonical);
                trustedFolders.Sort(PathComparer);
                changed = true;
            }

            for (int i = dismissedFolders.Count - 1; i >= 0; i--)
            {
                if (IsCanonicalEqualOrSubdirectory(dismissedFolders[i], canonical))
                {
                    dismissedFolders.RemoveAt(i);
                    changed = true;
                }
            }

            toPersist = SnapshotLocked();
        }

        if (changed || !File.Exists(FilePath))
            await PersistSnapshotAtomicAsync(toPersist, ct).ConfigureAwait(false);
    }

    public async Task RemoveTrustedFolderAsync(string folderPath, CancellationToken ct = default)
    {
        var canonical = CanonicalizeFolderPath(folderPath);
        WorkspaceTrustSnapshot toPersist;
        bool changed = false;

        lock (stateLock)
        {
            for (int i = trustedFolders.Count - 1; i >= 0; i--)
            {
                if (string.Equals(trustedFolders[i], canonical, PathComparison))
                {
                    trustedFolders.RemoveAt(i);
                    changed = true;
                }
            }

            toPersist = SnapshotLocked();
        }

        if (changed)
            await PersistSnapshotAtomicAsync(toPersist, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Revokes trust for <paramref name="folderPath"/> by removing any entry in <c>trustedFolders</c>
    /// that is equal to or an ancestor of <paramref name="folderPath"/>, then persists atomically.
    /// </summary>
    public async Task RevokeTrustForFolderAsync(string folderPath, CancellationToken ct = default)
    {
        var canonical = CanonicalizeFolderPath(folderPath);
        WorkspaceTrustSnapshot toPersist;
        bool changed = false;

        lock (stateLock)
        {
            for (int i = trustedFolders.Count - 1; i >= 0; i--)
            {
                if (IsCanonicalEqualOrSubdirectory(canonical, trustedFolders[i]))
                {
                    trustedFolders.RemoveAt(i);
                    changed = true;
                }
            }

            toPersist = SnapshotLocked();
        }

        if (changed)
            await PersistSnapshotAtomicAsync(toPersist, ct).ConfigureAwait(false);
    }

    public async Task MarkFolderDismissedAsync(string folderPath, CancellationToken ct = default)
    {
        var canonical = CanonicalizeFolderPath(folderPath);
        WorkspaceTrustSnapshot toPersist;
        bool changed = false;

        lock (stateLock)
        {
            bool exists = false;
            for (int i = 0; i < dismissedFolders.Count; i++)
            {
                if (string.Equals(dismissedFolders[i], canonical, PathComparison))
                {
                    exists = true;
                    break;
                }
            }

            if (!exists)
            {
                dismissedFolders.Add(canonical);
                dismissedFolders.Sort(PathComparer);
                changed = true;
            }

            toPersist = SnapshotLocked();
        }

        if (changed || !File.Exists(FilePath))
            await PersistSnapshotAtomicAsync(toPersist, ct).ConfigureAwait(false);
    }

    private WorkspaceTrustSnapshot SnapshotLocked() =>
        new(
            trustedFolders.Count == 0 ? Array.Empty<string>() : trustedFolders.ToArray(),
            dismissedFolders.Count == 0 ? Array.Empty<string>() : dismissedFolders.ToArray());

    private async Task PersistSnapshotAtomicAsync(WorkspaceTrustSnapshot snapshot, CancellationToken ct)
    {
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Re-capture latest in-memory snapshot under lock so out-of-order writers never regress state.
            WorkspaceTrustSnapshot latest;
            lock (stateLock)
                latest = SnapshotLocked();

            var directory = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            var payload = SerializeSnapshotUtf8(latest);
            var targetDir = string.IsNullOrEmpty(directory) ? Environment.CurrentDirectory : directory;
            var tempPath = Path.Combine(targetDir, $".{FileName}.{Guid.NewGuid():N}.tmp");

            try
            {
                await using (var fs = new FileStream(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 4096,
                    useAsync: true))
                {
                    await fs.WriteAsync(payload, ct).ConfigureAwait(false);
                    await fs.FlushAsync(ct).ConfigureAwait(false);
                }

                File.Move(tempPath, FilePath, overwrite: true);
            }
            catch
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch
                {
                }
                throw;
            }
        }
        finally
        {
            writeGate.Release();
        }
    }

    private static byte[] SerializeSnapshotUtf8(WorkspaceTrustSnapshot snapshot)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Indented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", CurrentSchemaVersion);

            writer.WriteStartArray("trustedFolders");
            for (int i = 0; i < snapshot.TrustedFolders.Count; i++)
                writer.WriteStringValue(snapshot.TrustedFolders[i]);
            writer.WriteEndArray();

            writer.WriteStartArray("dismissedFolders");
            for (int i = 0; i < snapshot.DismissedFolders.Count; i++)
                writer.WriteStringValue(snapshot.DismissedFolders[i]);
            writer.WriteEndArray();

            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static WorkspaceTrustSnapshot ParseSnapshotUtf8(byte[] utf8Bytes)
    {
        if (utf8Bytes.Length == 0)
            return WorkspaceTrustSnapshot.Empty;

        using var doc = JsonDocument.Parse(utf8Bytes);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return WorkspaceTrustSnapshot.Empty;

        var trusted = ParseCanonicalFolderArray(root, "trustedFolders");
        var dismissed = ParseCanonicalFolderArray(root, "dismissedFolders");
        return new WorkspaceTrustSnapshot(trusted, dismissed);
    }

    private static string[] ParseCanonicalFolderArray(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var prop) || prop.ValueKind != JsonValueKind.Array)
            return Array.Empty<string>();

        var seen = new HashSet<string>(PathComparer);
        var list = new List<string>();
        foreach (var item in prop.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                continue;
            var raw = item.GetString();
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            try
            {
                var canonical = CanonicalizeFolderPath(raw);
                if (seen.Add(canonical))
                    list.Add(canonical);
            }
            catch
            {
                // Skip invalid paths cleanly without failing the store load.
            }
        }

        list.Sort(PathComparer);
        return list.Count == 0 ? Array.Empty<string>() : list.ToArray();
    }

    private static bool IsCanonicalEqualOrSubdirectory(string candidateCanonical, string ancestorCanonical)
    {
        if (string.Equals(candidateCanonical, ancestorCanonical, PathComparison))
            return true;

        var sep = Path.DirectorySeparatorChar;
        var prefix = ancestorCanonical.EndsWith(sep) ? ancestorCanonical : ancestorCanonical + sep;
        return candidateCanonical.StartsWith(prefix, PathComparison);
    }
}

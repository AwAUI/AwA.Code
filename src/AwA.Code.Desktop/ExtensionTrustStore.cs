using System.Text.Json;
using AwA.Code.Core;
using AwA.Code.Core.Extensions;

namespace AwA.Code.Desktop;

public sealed record TrustedExtensionRecord(
    string ExtensionId,
    string PackageSha256,
    string EntryDirectory,
    DateTimeOffset TrustedAtUtc);

internal sealed class ExtensionTrustStore
{
    private const string TrustFileName = "extension-trust.json";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private sealed record TrustDocument(int SchemaVersion, IReadOnlyList<TrustedExtensionRecord> Entries);

    private readonly string profileDirectory;
    private readonly string filePath;
    private readonly Lock sync = new();
    private readonly SemaphoreSlim ioGate = new(1, 1);
    private Dictionary<string, TrustedExtensionRecord> entries = new(StringComparer.OrdinalIgnoreCase);

    public ExtensionTrustStore(string profileDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileDirectory);
        this.profileDirectory = Path.GetFullPath(profileDirectory);
        filePath = Path.Combine(this.profileDirectory, TrustFileName);
    }

    public string ProfileDirectory => profileDirectory;

    public async Task LoadAsync(CancellationToken cancellation = default)
    {
        await ioGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var loaded = new Dictionary<string, TrustedExtensionRecord>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(filePath))
            {
                try
                {
                    var json = await File.ReadAllTextAsync(filePath, cancellation).ConfigureAwait(false);
                    var doc = JsonSerializer.Deserialize<TrustDocument>(json, JsonOptions);
                    if (doc?.Entries is not null)
                    {
                        foreach (var item in doc.Entries)
                        {
                            if (string.IsNullOrWhiteSpace(item.ExtensionId) ||
                                string.IsNullOrWhiteSpace(item.PackageSha256) ||
                                string.IsNullOrWhiteSpace(item.EntryDirectory))
                            {
                                continue;
                            }

                            var normalized = item with
                            {
                                ExtensionId = item.ExtensionId.Trim(),
                                PackageSha256 = item.PackageSha256.Trim().ToLowerInvariant(),
                                EntryDirectory = Path.GetFullPath(item.EntryDirectory),
                            };
                            loaded[normalized.ExtensionId] = normalized;
                        }
                    }
                }
                catch
                {
                    // Corrupted trust file fails closed (nothing trusted).
                    loaded.Clear();
                }
            }

            lock (sync)
            {
                entries = loaded;
            }
        }
        finally
        {
            ioGate.Release();
        }
    }

    public bool TryGetTrust(string extensionId, out TrustedExtensionRecord record)
    {
        if (string.IsNullOrWhiteSpace(extensionId))
        {
            record = null!;
            return false;
        }

        lock (sync)
        {
            return entries.TryGetValue(extensionId.Trim(), out record!);
        }
    }

    /// <summary>
    /// Verifies that the extension's current package SHA-256 digest and resolved executable directory
    /// exactly match the explicitly approved trust record inside this profile.
    /// </summary>
    public bool IsTrusted(InstalledExtensionDescriptor extension)
    {
        ArgumentNullException.ThrowIfNull(extension);
        if (string.IsNullOrWhiteSpace(extension.ExtensionId) ||
            string.IsNullOrWhiteSpace(extension.PackageSha256) ||
            string.IsNullOrWhiteSpace(extension.EntryDirectory))
        {
            return false;
        }

        TrustedExtensionRecord? record;
        lock (sync)
        {
            if (!entries.TryGetValue(extension.ExtensionId, out record))
                return false;
        }

        if (!string.Equals(record.PackageSha256, extension.PackageSha256, StringComparison.OrdinalIgnoreCase))
            return false;

        var fullEntryDir = Path.GetFullPath(extension.EntryDirectory);
        if (!Documents.PathComparer.Equals(Path.GetFullPath(record.EntryDirectory), fullEntryDir))
            return false;

        if (!IsPathWithin(fullEntryDir, profileDirectory))
            return false;

        if (!Directory.Exists(fullEntryDir))
            return false;

        if (extension.HasNodeMainEntry)
        {
            if (string.IsNullOrWhiteSpace(extension.ResolvedMainEntryPath))
                return false;

            var fullMain = Path.GetFullPath(extension.ResolvedMainEntryPath);
            if (!IsPathWithin(fullMain, fullEntryDir) || !File.Exists(fullMain))
                return false;
        }

        return true;
    }

    public async Task<TrustedExtensionRecord> TrustAsync(
        InstalledExtensionDescriptor extension,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(extension);
        var fullEntryDir = Path.GetFullPath(extension.EntryDirectory);
        if (!IsPathWithin(fullEntryDir, profileDirectory))
            throw new InvalidOperationException($"拒绝信任 profile 之外的扩展目录：{fullEntryDir}");
        if (!Directory.Exists(fullEntryDir))
            throw new DirectoryNotFoundException($"扩展目录不存在：{fullEntryDir}");

        var record = new TrustedExtensionRecord(
            extension.ExtensionId.Trim(),
            extension.PackageSha256.Trim().ToLowerInvariant(),
            fullEntryDir,
            DateTimeOffset.UtcNow);

        await ioGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            Dictionary<string, TrustedExtensionRecord> next;
            lock (sync)
            {
                next = new Dictionary<string, TrustedExtensionRecord>(entries, StringComparer.OrdinalIgnoreCase)
                {
                    [record.ExtensionId] = record,
                };
            }

            await PersistLockedAsync(next, cancellation).ConfigureAwait(false);
            lock (sync)
            {
                entries = next;
            }
            return record;
        }
        finally
        {
            ioGate.Release();
        }
    }

    public async Task RevokeAsync(string extensionId, CancellationToken cancellation = default)
    {
        if (string.IsNullOrWhiteSpace(extensionId))
            return;

        await ioGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            Dictionary<string, TrustedExtensionRecord> next;
            lock (sync)
            {
                if (!entries.ContainsKey(extensionId.Trim()))
                    return;
                next = new Dictionary<string, TrustedExtensionRecord>(entries, StringComparer.OrdinalIgnoreCase);
                next.Remove(extensionId.Trim());
            }

            await PersistLockedAsync(next, cancellation).ConfigureAwait(false);
            lock (sync)
            {
                entries = next;
            }
        }
        finally
        {
            ioGate.Release();
        }
    }

    private async Task PersistLockedAsync(
        Dictionary<string, TrustedExtensionRecord> next,
        CancellationToken cancellation)
    {
        Directory.CreateDirectory(profileDirectory);
        var ordered = next.Values
            .OrderBy(static e => e.ExtensionId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var json = JsonSerializer.Serialize(new TrustDocument(1, ordered), JsonOptions);
        var temp = Path.Combine(profileDirectory, $".{TrustFileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(temp, json, cancellation).ConfigureAwait(false);
            File.Move(temp, filePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); } catch { }
            }
        }
    }

    internal static bool IsPathWithin(string candidatePath, string rootDirectory)
    {
        var fullCandidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidatePath));
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));
        if (Documents.PathComparer.Equals(fullCandidate, fullRoot))
            return true;

        var prefix = fullRoot + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return fullCandidate.StartsWith(prefix, comparison);
    }
}

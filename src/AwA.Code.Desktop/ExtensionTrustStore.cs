using System.Buffers;
using System.Text;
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
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                        TryGetPropertyIgnoreCase(doc.RootElement, "entries", out var entriesEl) &&
                        entriesEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var itemEl in entriesEl.EnumerateArray())
                        {
                            if (itemEl.ValueKind != JsonValueKind.Object)
                                continue;

                            var extensionId = TryGetStringIgnoreCase(itemEl, "extensionId");
                            var packageSha256 = TryGetStringIgnoreCase(itemEl, "packageSha256");
                            var entryDirectory = TryGetStringIgnoreCase(itemEl, "entryDirectory");
                            if (string.IsNullOrWhiteSpace(extensionId) ||
                                string.IsNullOrWhiteSpace(packageSha256) ||
                                string.IsNullOrWhiteSpace(entryDirectory))
                            {
                                continue;
                            }

                            DateTimeOffset trustedAtUtc = default;
                            if (TryGetPropertyIgnoreCase(itemEl, "trustedAtUtc", out var trustedAtEl) &&
                                trustedAtEl.ValueKind == JsonValueKind.String &&
                                trustedAtEl.TryGetDateTimeOffset(out var parsedTime))
                            {
                                trustedAtUtc = parsedTime;
                            }

                            var normalized = new TrustedExtensionRecord(
                                extensionId.Trim(),
                                packageSha256.Trim().ToLowerInvariant(),
                                Path.GetFullPath(entryDirectory),
                                trustedAtUtc);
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

        if (extension.HasNativeMainEntry)
        {
            var fullNative = Path.GetFullPath(extension.ResolvedNativeEntryPath!);
            if (!IsPathWithin(fullNative, fullEntryDir) || !File.Exists(fullNative))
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
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", 1);
            writer.WritePropertyName("entries");
            writer.WriteStartArray();
            for (int i = 0; i < ordered.Length; i++)
            {
                var entry = ordered[i];
                writer.WriteStartObject();
                writer.WriteString("extensionId", entry.ExtensionId);
                writer.WriteString("packageSha256", entry.PackageSha256);
                writer.WriteString("entryDirectory", entry.EntryDirectory);
                writer.WriteString("trustedAtUtc", entry.TrustedAtUtc);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        var json = Encoding.UTF8.GetString(buffer.WrittenSpan);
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

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value))
            return true;

        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string? TryGetStringIgnoreCase(JsonElement obj, string name) =>
        TryGetPropertyIgnoreCase(obj, name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;
}

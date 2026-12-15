using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AwA.Code.Core.Configuration;

namespace AwA.Code.Core.Workspace;

/// <summary>
/// Dry-run inspection summary of a VS Code User configuration directory against an AwA.Code profile.
/// </summary>
public sealed record VsCodeImportPreview(
    string SourceDirectory,
    bool HasSettingsFile,
    int ImportableSettingsCount,
    int ConflictingSettingsCount,
    IReadOnlyList<string> PreviewSettingKeys,
    bool HasKeybindingsFile,
    int ImportableKeybindingsCount,
    int DuplicateKeybindingsCount,
    IReadOnlyList<string> Warnings);

/// <summary>
/// User-selected options controlling what gets merged during a VS Code profile import.
/// </summary>
public sealed record VsCodeImportOptions(
    bool ImportSettings = true,
    bool ImportKeybindings = true,
    bool OverwriteExistingSettings = false);

/// <summary>
/// Result of executing a VS Code profile import into an AwA.Code profile directory.
/// </summary>
public sealed record VsCodeImportResult(
    bool Succeeded,
    int ImportedSettingsCount,
    int SkippedSettingsCount,
    int ImportedKeybindingsCount,
    int SkippedKeybindingsCount,
    string? ErrorMessage);

/// <summary>
/// 100% Native AOT &amp; trimming-safe VS Code User configuration importer.
/// Inspects and atomically merges <c>settings.json</c> and <c>keybindings.json</c> (JSONC with comments
/// and trailing commas) from a VS Code (or VS Code Insiders) User directory into an AwA.Code profile.
/// </summary>
public static class VsCodeProfileImporter
{
    private const string SettingsFileName = "settings.json";
    private const string KeybindingsFileName = "keybindings.json";
    private const int MaxSettingsBytes = 16 * 1024 * 1024;
    private const int MaxKeybindingsBytes = 8 * 1024 * 1024;
    private const int MaxPreviewKeys = 16;
    private static readonly byte[] NewlineBytes = "\n"u8.ToArray();

    private static readonly JsonWriterOptions IndentedWriterOptions = new()
    {
        Indented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly record struct KeybindingIdentity(string Key, string Command, string When);

    private sealed class KeybindingIdentityComparer : IEqualityComparer<KeybindingIdentity>
    {
        public static KeybindingIdentityComparer Instance { get; } = new();

        public bool Equals(KeybindingIdentity x, KeybindingIdentity y) =>
            string.Equals(x.Key, y.Key, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Command, y.Command, StringComparison.Ordinal)
            && string.Equals(x.When, y.When, StringComparison.Ordinal);

        public int GetHashCode(KeybindingIdentity obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Key),
                StringComparer.Ordinal.GetHashCode(obj.Command),
                StringComparer.Ordinal.GetHashCode(obj.When));
    }

    /// <summary>
    /// Detects the platform-standard VS Code User directory (Stable first, then Insiders fallback),
    /// or resolves <paramref name="explicitOverride"/> when supplied. Returns <c>null</c> if none exists.
    /// </summary>
    public static string? TryDetectVsCodeUserDirectory(string? explicitOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitOverride))
        {
            var expanded = ExpandHomePath(explicitOverride.Trim());
            try
            {
                var full = Path.GetFullPath(expanded);
                return Directory.Exists(full) ? full : null;
            }
            catch
            {
                return null;
            }
        }

        foreach (var candidate in GetDefaultCandidateUserDirectories())
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(candidate) && Directory.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
            catch
            {
                // Ignore inaccessible candidate paths.
            }
        }

        return null;
    }

    /// <summary>
    /// Performs a read-only inspection of <paramref name="sourceUserDir"/> against <paramref name="targetProfileDir"/>,
    /// reporting importable counts, setting key conflicts, duplicate keybindings, and non-fatal warnings.
    /// </summary>
    public static async Task<VsCodeImportPreview> InspectAsync(
        string sourceUserDir,
        string targetProfileDir,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceUserDir);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetProfileDir);
        ct.ThrowIfCancellationRequested();

        var fullSource = Path.GetFullPath(sourceUserDir);
        var fullTarget = Path.GetFullPath(targetProfileDir);
        List<string> warnings = [];

        if (!Directory.Exists(fullSource))
        {
            warnings.Add($"未找到 VS Code 用户目录：{fullSource}");
            return new VsCodeImportPreview(
                SourceDirectory: fullSource,
                HasSettingsFile: false,
                ImportableSettingsCount: 0,
                ConflictingSettingsCount: 0,
                PreviewSettingKeys: [],
                HasKeybindingsFile: false,
                ImportableKeybindingsCount: 0,
                DuplicateKeybindingsCount: 0,
                Warnings: warnings);
        }

        // ---- Inspect settings.json ----
        var sourceSettingsPath = Path.Combine(fullSource, SettingsFileName);
        var targetSettingsPath = Path.Combine(fullTarget, SettingsFileName);
        bool hasSettingsFile = File.Exists(sourceSettingsPath);
        int importableSettingsCount = 0;
        int conflictingSettingsCount = 0;
        List<string> previewKeys = [];

        if (hasSettingsFile)
        {
            var sourceRead = await ReadObjectEntriesAsync(sourceSettingsPath, MaxSettingsBytes, "source settings.json", ct)
                .ConfigureAwait(false);
            if (!sourceRead.Succeeded)
            {
                warnings.Add(sourceRead.ErrorMessage ?? "无法解析 VS Code settings.json。");
            }
            else if (sourceRead.Entries.Count > 0)
            {
                HashSet<string> existingTargetKeys = [with(StringComparer.Ordinal)];
                if (File.Exists(targetSettingsPath))
                {
                    var targetRead = await ReadObjectEntriesAsync(targetSettingsPath, MaxSettingsBytes, "target settings.json", ct)
                        .ConfigureAwait(false);
                    if (!targetRead.Succeeded)
                    {
                        warnings.Add(targetRead.ErrorMessage ?? "目标 AwA.Code settings.json 格式异常。");
                    }
                    else
                    {
                        for (int i = 0; i < targetRead.Entries.Count; i++)
                            existingTargetKeys.Add(targetRead.Entries[i].Key);
                    }
                }

                importableSettingsCount = sourceRead.Entries.Count;
                for (int i = 0; i < sourceRead.Entries.Count; i++)
                {
                    var key = sourceRead.Entries[i].Key;
                    if (existingTargetKeys.Contains(key))
                        conflictingSettingsCount++;
                    if (previewKeys.Count < MaxPreviewKeys)
                        previewKeys.Add(key);
                }
            }
        }

        // ---- Inspect keybindings.json ----
        var sourceKeybindingsPath = Path.Combine(fullSource, KeybindingsFileName);
        var targetKeybindingsPath = Path.Combine(fullTarget, KeybindingsFileName);
        bool hasKeybindingsFile = File.Exists(sourceKeybindingsPath);
        int importableKeybindingsCount = 0;
        int duplicateKeybindingsCount = 0;

        if (hasKeybindingsFile)
        {
            var sourceKbRead = await ReadArrayEntriesAsync(sourceKeybindingsPath, MaxKeybindingsBytes, "source keybindings.json", ct)
                .ConfigureAwait(false);
            if (!sourceKbRead.Succeeded)
            {
                warnings.Add(sourceKbRead.ErrorMessage ?? "无法解析 VS Code keybindings.json。");
            }
            else if (sourceKbRead.Entries.Count > 0)
            {
                HashSet<KeybindingIdentity> seen = [with(KeybindingIdentityComparer.Instance)];
                if (File.Exists(targetKeybindingsPath))
                {
                    var targetKbRead = await ReadArrayEntriesAsync(targetKeybindingsPath, MaxKeybindingsBytes, "target keybindings.json", ct)
                        .ConfigureAwait(false);
                    if (!targetKbRead.Succeeded)
                    {
                        warnings.Add(targetKbRead.ErrorMessage ?? "目标 AwA.Code keybindings.json 格式异常。");
                    }
                    else
                    {
                        for (int i = 0; i < targetKbRead.Entries.Count; i++)
                        {
                            if (TryExtractKeybindingIdentity(targetKbRead.Entries[i], out var id))
                                seen.Add(id);
                        }
                    }
                }

                for (int i = 0; i < sourceKbRead.Entries.Count; i++)
                {
                    var item = sourceKbRead.Entries[i];
                    if (!TryExtractKeybindingIdentity(item, out var id))
                    {
                        duplicateKeybindingsCount++;
                        continue;
                    }

                    if (seen.Add(id))
                        importableKeybindingsCount++;
                    else
                        duplicateKeybindingsCount++;
                }
            }
        }

        return new VsCodeImportPreview(
            SourceDirectory: fullSource,
            HasSettingsFile: hasSettingsFile,
            ImportableSettingsCount: importableSettingsCount,
            ConflictingSettingsCount: conflictingSettingsCount,
            PreviewSettingKeys: previewKeys,
            HasKeybindingsFile: hasKeybindingsFile,
            ImportableKeybindingsCount: importableKeybindingsCount,
            DuplicateKeybindingsCount: duplicateKeybindingsCount,
            Warnings: warnings);
    }

    /// <summary>
    /// Atomically merges selected VS Code settings and/or keybindings into <paramref name="targetProfileDir"/>.
    /// Existing AwA.Code settings are preserved unless <see cref="VsCodeImportOptions.OverwriteExistingSettings"/> is true.
    /// Keybindings are deduplicated by <c>(key, command, when)</c> for 100% idempotent imports.
    /// </summary>
    public static async Task<VsCodeImportResult> ImportAsync(
        string sourceUserDir,
        string targetProfileDir,
        VsCodeImportOptions options,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceUserDir);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetProfileDir);
        ArgumentNullException.ThrowIfNull(options);
        ct.ThrowIfCancellationRequested();

        var fullSource = Path.GetFullPath(sourceUserDir);
        var fullTarget = Path.GetFullPath(targetProfileDir);

        if (!Directory.Exists(fullSource))
        {
            return new VsCodeImportResult(
                Succeeded: false,
                ImportedSettingsCount: 0,
                SkippedSettingsCount: 0,
                ImportedKeybindingsCount: 0,
                SkippedKeybindingsCount: 0,
                ErrorMessage: $"VS Code 用户目录不存在：{fullSource}");
        }

        Directory.CreateDirectory(fullTarget);

        int importedSettings = 0;
        int skippedSettings = 0;
        int importedKeybindings = 0;
        int skippedKeybindings = 0;

        // ---- 1. Merge settings.json ----
        if (options.ImportSettings)
        {
            var sourceSettingsPath = Path.Combine(fullSource, SettingsFileName);
            if (File.Exists(sourceSettingsPath))
            {
                var sourceRead = await ReadObjectEntriesAsync(sourceSettingsPath, MaxSettingsBytes, "VS Code settings.json", ct)
                    .ConfigureAwait(false);
                if (!sourceRead.Succeeded)
                {
                    return new VsCodeImportResult(
                        Succeeded: false,
                        ImportedSettingsCount: 0,
                        SkippedSettingsCount: 0,
                        ImportedKeybindingsCount: 0,
                        SkippedKeybindingsCount: 0,
                        ErrorMessage: sourceRead.ErrorMessage);
                }

                var targetSettingsPath = Path.Combine(fullTarget, SettingsFileName);
                List<KeyValuePair<string, JsonElement>> merged = [with(capacity: sourceRead.Entries.Count + 16)];
                Dictionary<string, int> indexByKey = [with(StringComparer.Ordinal)];

                if (File.Exists(targetSettingsPath))
                {
                    var targetRead = await ReadObjectEntriesAsync(targetSettingsPath, MaxSettingsBytes, "AwA.Code settings.json", ct)
                        .ConfigureAwait(false);
                    if (!targetRead.Succeeded)
                    {
                        return new VsCodeImportResult(
                            Succeeded: false,
                            ImportedSettingsCount: 0,
                            SkippedSettingsCount: 0,
                            ImportedKeybindingsCount: 0,
                            SkippedKeybindingsCount: 0,
                            ErrorMessage: targetRead.ErrorMessage);
                    }

                    for (int i = 0; i < targetRead.Entries.Count; i++)
                    {
                        var entry = targetRead.Entries[i];
                        indexByKey[entry.Key] = merged.Count;
                        merged.Add(entry);
                    }
                }

                for (int i = 0; i < sourceRead.Entries.Count; i++)
                {
                    var src = sourceRead.Entries[i];
                    if (indexByKey.TryGetValue(src.Key, out int existingIdx))
                    {
                        if (options.OverwriteExistingSettings)
                        {
                            merged[existingIdx] = src;
                            importedSettings++;
                        }
                        else
                        {
                            skippedSettings++;
                        }
                    }
                    else
                    {
                        indexByKey[src.Key] = merged.Count;
                        merged.Add(src);
                        importedSettings++;
                    }
                }

                if (importedSettings > 0)
                {
                    await WriteJsonAtomicallyAsync(
                        targetSettingsPath,
                        writer =>
                        {
                            writer.WriteStartObject();
                            for (int i = 0; i < merged.Count; i++)
                            {
                                writer.WritePropertyName(merged[i].Key);
                                merged[i].Value.WriteTo(writer);
                            }
                            writer.WriteEndObject();
                        },
                        ct).ConfigureAwait(false);
                }
            }
        }

        // ---- 2. Merge keybindings.json ----
        if (options.ImportKeybindings)
        {
            var sourceKbPath = Path.Combine(fullSource, KeybindingsFileName);
            if (File.Exists(sourceKbPath))
            {
                var sourceKbRead = await ReadArrayEntriesAsync(sourceKbPath, MaxKeybindingsBytes, "VS Code keybindings.json", ct)
                    .ConfigureAwait(false);
                if (!sourceKbRead.Succeeded)
                {
                    return new VsCodeImportResult(
                        Succeeded: false,
                        ImportedSettingsCount: importedSettings,
                        SkippedSettingsCount: skippedSettings,
                        ImportedKeybindingsCount: 0,
                        SkippedKeybindingsCount: 0,
                        ErrorMessage: sourceKbRead.ErrorMessage);
                }

                var targetKbPath = Path.Combine(fullTarget, KeybindingsFileName);
                List<JsonElement> mergedKb = [with(capacity: sourceKbRead.Entries.Count + 16)];
                HashSet<KeybindingIdentity> seen = [with(KeybindingIdentityComparer.Instance)];

                if (File.Exists(targetKbPath))
                {
                    var targetKbRead = await ReadArrayEntriesAsync(targetKbPath, MaxKeybindingsBytes, "AwA.Code keybindings.json", ct)
                        .ConfigureAwait(false);
                    if (!targetKbRead.Succeeded)
                    {
                        return new VsCodeImportResult(
                            Succeeded: false,
                            ImportedSettingsCount: importedSettings,
                            SkippedSettingsCount: skippedSettings,
                            ImportedKeybindingsCount: 0,
                            SkippedKeybindingsCount: 0,
                            ErrorMessage: targetKbRead.ErrorMessage);
                    }

                    for (int i = 0; i < targetKbRead.Entries.Count; i++)
                    {
                        var existing = targetKbRead.Entries[i];
                        mergedKb.Add(existing);
                        if (TryExtractKeybindingIdentity(existing, out var id))
                            seen.Add(id);
                    }
                }

                for (int i = 0; i < sourceKbRead.Entries.Count; i++)
                {
                    var src = sourceKbRead.Entries[i];
                    if (!TryExtractKeybindingIdentity(src, out var id))
                    {
                        skippedKeybindings++;
                        continue;
                    }

                    if (seen.Add(id))
                    {
                        mergedKb.Add(src);
                        importedKeybindings++;
                    }
                    else
                    {
                        skippedKeybindings++;
                    }
                }

                if (importedKeybindings > 0)
                {
                    await WriteJsonAtomicallyAsync(
                        targetKbPath,
                        writer =>
                        {
                            writer.WriteStartArray();
                            for (int i = 0; i < mergedKb.Count; i++)
                                mergedKb[i].WriteTo(writer);
                            writer.WriteEndArray();
                        },
                        ct).ConfigureAwait(false);
                }
            }
        }

        return new VsCodeImportResult(
            Succeeded: true,
            ImportedSettingsCount: importedSettings,
            SkippedSettingsCount: skippedSettings,
            ImportedKeybindingsCount: importedKeybindings,
            SkippedKeybindingsCount: skippedKeybindings,
            ErrorMessage: null);
    }

    private static IReadOnlyList<string> GetDefaultCandidateUserDirectories()
    {
        List<string> candidates = [with(capacity: 2)];

        if (OperatingSystem.IsMacOS())
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(home))
            {
                candidates.Add(Path.Combine(home, "Library", "Application Support", "Code", "User"));
                candidates.Add(Path.Combine(home, "Library", "Application Support", "Code - Insiders", "User"));
            }
        }
        else if (OperatingSystem.IsWindows())
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!string.IsNullOrWhiteSpace(appData))
            {
                candidates.Add(Path.Combine(appData, "Code", "User"));
                candidates.Add(Path.Combine(appData, "Code - Insiders", "User"));
            }
        }
        else
        {
            var xdgConfig = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var configRoot = !string.IsNullOrWhiteSpace(xdgConfig)
                ? xdgConfig
                : (!string.IsNullOrWhiteSpace(home) ? Path.Combine(home, ".config") : null);
            if (!string.IsNullOrWhiteSpace(configRoot))
            {
                candidates.Add(Path.Combine(configRoot, "Code", "User"));
                candidates.Add(Path.Combine(configRoot, "Code - Insiders", "User"));
            }
        }

        return candidates;
    }

    private static string ExpandHomePath(string path)
    {
        if (path.Length == 0 || path[0] != '~')
            return path;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
            return path;

        if (path.Length == 1)
            return home;

        if (path[1] == '/' || path[1] == '\\')
            return Path.Combine(home, path[2..]);

        return path;
    }

    private static async Task<(bool Succeeded, List<KeyValuePair<string, JsonElement>> Entries, string? ErrorMessage)>
        ReadObjectEntriesAsync(string filePath, int maxBytes, string label, CancellationToken ct)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists)
                return (true, [], null);
            if (info.Length > maxBytes)
                return (false, [], $"{label} 超过最大允许大小（{maxBytes / (1024 * 1024)} MiB）。");

            var bytes = await File.ReadAllBytesAsync(filePath, ct).ConfigureAwait(false);
            var parsed = JsoncParser.ParseBytes(bytes, anonymousSourceId: label);
            if (!parsed.Succeeded)
            {
                var detail = parsed.Diagnostics.Count > 0
                    ? $"第 {parsed.Diagnostics[0].Line} 行第 {parsed.Diagnostics[0].Column} 列（{parsed.Diagnostics[0].Code}）"
                    : "语法错误";
                return (false, [], $"解析 {label} 失败：{detail}。");
            }

            if (parsed.IsEmpty || parsed.RootElement is not { } root)
                return (true, [], null);

            if (root.ValueKind != JsonValueKind.Object)
                return (false, [], $"{label} 根节点必须为 JSON 对象（实际为 {root.ValueKind}）。");

            List<KeyValuePair<string, JsonElement>> entries = [];
            Dictionary<string, int> indexByKey = [with(StringComparer.Ordinal)];
            foreach (var prop in root.EnumerateObject())
            {
                var cloned = prop.Value.Clone();
                if (indexByKey.TryGetValue(prop.Name, out int existingIdx))
                {
                    entries[existingIdx] = new KeyValuePair<string, JsonElement>(prop.Name, cloned);
                }
                else
                {
                    indexByKey[prop.Name] = entries.Count;
                    entries.Add(new KeyValuePair<string, JsonElement>(prop.Name, cloned));
                }
            }

            return (true, entries, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, [], $"读取 {label} 失败：{ex.Message}");
        }
    }

    private static async Task<(bool Succeeded, List<JsonElement> Entries, string? ErrorMessage)>
        ReadArrayEntriesAsync(string filePath, int maxBytes, string label, CancellationToken ct)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists)
                return (true, [], null);
            if (info.Length > maxBytes)
                return (false, [], $"{label} 超过最大允许大小（{maxBytes / (1024 * 1024)} MiB）。");

            var bytes = await File.ReadAllBytesAsync(filePath, ct).ConfigureAwait(false);
            var parsed = JsoncParser.ParseBytes(bytes, anonymousSourceId: label);
            if (!parsed.Succeeded)
            {
                var detail = parsed.Diagnostics.Count > 0
                    ? $"第 {parsed.Diagnostics[0].Line} 行第 {parsed.Diagnostics[0].Column} 列（{parsed.Diagnostics[0].Code}）"
                    : "语法错误";
                return (false, [], $"解析 {label} 失败：{detail}。");
            }

            if (parsed.IsEmpty || parsed.RootElement is not { } root)
                return (true, [], null);

            if (root.ValueKind != JsonValueKind.Array)
                return (false, [], $"{label} 根节点必须为 JSON 数组（实际为 {root.ValueKind}）。");

            List<JsonElement> entries = [with(capacity: root.GetArrayLength())];
            foreach (var item in root.EnumerateArray())
                entries.Add(item.Clone());

            return (true, entries, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, [], $"读取 {label} 失败：{ex.Message}");
        }
    }

    private static bool TryExtractKeybindingIdentity(JsonElement item, out KeybindingIdentity identity)
    {
        identity = default;
        if (item.ValueKind != JsonValueKind.Object)
            return false;

        string? key = ReadTrimmedString(item, "key")
            ?? ReadTrimmedString(item, "mac")
            ?? ReadTrimmedString(item, "win")
            ?? ReadTrimmedString(item, "linux");
        if (string.IsNullOrEmpty(key))
            return false;

        if (!item.TryGetProperty("command", out var cmdEl) || cmdEl.ValueKind != JsonValueKind.String)
            return false;
        var command = (cmdEl.GetString() ?? string.Empty).Trim();
        var when = ReadTrimmedString(item, "when") ?? string.Empty;

        identity = new KeybindingIdentity(key, command, when);
        return true;
    }

    private static string? ReadTrimmedString(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var el) || el.ValueKind != JsonValueKind.String)
            return null;
        var raw = el.GetString();
        return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
    }

    private static async Task WriteJsonAtomicallyAsync(
        string targetPath,
        Action<Utf8JsonWriter> writeContent,
        CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(targetPath)
            ?? throw new InvalidOperationException($"Target path has no directory: {targetPath}");
        Directory.CreateDirectory(dir);

        var fileName = Path.GetFileName(targetPath);
        var tempPath = Path.Combine(dir, $".{fileName}.{Guid.NewGuid():N}.tmp");

        try
        {
            await using (var stream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 16 * 1024,
                useAsync: true))
            {
                using (var writer = new Utf8JsonWriter(stream, IndentedWriterOptions))
                {
                    writeContent(writer);
                }
                await stream.WriteAsync(NewlineBytes, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }

            File.Move(tempPath, targetPath, overwrite: true);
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
                // Ignore temp cleanup failures.
            }
            throw;
        }
    }
}

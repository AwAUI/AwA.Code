using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Localization;

namespace AwA.Code.Core.Workspace;

/// <summary>
/// Supported VS Code-family editor products for automatic configuration discovery and migration.
/// </summary>
public enum EditorImportSourceKind
{
    VsCode = 0,
    Cursor = 1,
    Windsurf = 2,
    Trae = 3,
    Antigravity = 4,
    Kiro = 5,
    VsCodeInsiders = 6,
    VsCodium = 7,
    Positron = 8,
    Custom = 99,
}

/// <summary>
/// Metadata describing a detected local VS Code / Cursor / Windsurf / Trae / Antigravity / Kiro
/// (or custom) User configuration profile directory.
/// </summary>
public sealed record DetectedEditorProfile(
    EditorImportSourceKind Kind,
    string Id,
    string DisplayName,
    string ShortBadge,
    string AccentHex,
    string UserDirectory,
    bool HasSettingsFile,
    bool HasKeybindingsFile,
    int SnippetFileCount,
    DateTimeOffset? LastModifiedUtc)
{
    public bool HasAnyImportableFile => HasSettingsFile || HasKeybindingsFile || SnippetFileCount > 0;
}

/// <summary>
/// Dry-run inspection summary of an external editor User configuration directory against an AwA.Code profile.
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
    IReadOnlyList<string> Warnings,
    int ImportableSnippetFilesCount = 0,
    int ExistingSnippetFilesCount = 0,
    IReadOnlyList<string>? PreviewSnippetFiles = null,
    string? SourceDisplayName = null);

/// <summary>
/// User-selected options controlling what gets merged during an external editor profile import.
/// </summary>
public sealed record VsCodeImportOptions(
    bool ImportSettings = true,
    bool ImportKeybindings = true,
    bool OverwriteExistingSettings = false,
    bool ImportSnippets = true);

/// <summary>
/// Result of executing an external editor profile import into an AwA.Code profile directory.
/// </summary>
public sealed record VsCodeImportResult(
    bool Succeeded,
    int ImportedSettingsCount,
    int SkippedSettingsCount,
    int ImportedKeybindingsCount,
    int SkippedKeybindingsCount,
    string? ErrorMessage,
    int ImportedSnippetFilesCount = 0,
    int SkippedSnippetFilesCount = 0);

/// <summary>
/// 100% Native AOT &amp; trimming-safe multi-editor User configuration importer.
/// Detects, inspects, and atomically merges <c>settings.json</c>, <c>keybindings.json</c> (JSONC with comments
/// and trailing commas), and <c>snippets/*.json|*.code-snippets</c> from VS Code, Cursor, Windsurf, Trae,
/// Antigravity, Kiro, VS Code Insiders, VSCodium, Positron, or a custom directory into an AwA.Code profile.
/// </summary>
public static class VsCodeProfileImporter
{
    private const string SettingsFileName = "settings.json";
    private const string KeybindingsFileName = "keybindings.json";
    private const string SnippetsDirectoryName = "snippets";
    private const int MaxSettingsBytes = 16 * 1024 * 1024;
    private const int MaxKeybindingsBytes = 8 * 1024 * 1024;
    private const int MaxSnippetFileBytes = 4 * 1024 * 1024;
    private const int MaxSnippetFiles = 64;
    private const int MaxPreviewKeys = 16;
    private const int MaxPreviewSnippets = 12;
    private static readonly byte[] NewlineBytes = "\n"u8.ToArray();

    private readonly record struct KnownEditorProduct(
        EditorImportSourceKind Kind,
        string Id,
        string DisplayName,
        string ShortBadge,
        string AccentHex,
        string AppFolderName);

    private static readonly KnownEditorProduct[] KnownProducts =
    [
        new(EditorImportSourceKind.VsCode, "vscode", "VS Code", "VS", "#007acc", "Code"),
        new(EditorImportSourceKind.Cursor, "cursor", "Cursor", "CR", "#a855f7", "Cursor"),
        new(EditorImportSourceKind.Windsurf, "windsurf", "Windsurf", "WS", "#06b6d4", "Windsurf"),
        new(EditorImportSourceKind.Trae, "trae", "Trae", "TR", "#10b981", "Trae"),
        new(EditorImportSourceKind.Antigravity, "antigravity", "Antigravity", "AG", "#3b82f6", "Antigravity"),
        new(EditorImportSourceKind.Kiro, "kiro", "Kiro", "KR", "#f59e0b", "Kiro"),
        new(EditorImportSourceKind.VsCodeInsiders, "vscode-insiders", "VS Code Insiders", "VI", "#16a34a", "Code - Insiders"),
        new(EditorImportSourceKind.VsCodium, "vscodium", "VSCodium", "VC", "#2563eb", "VSCodium"),
        new(EditorImportSourceKind.Positron, "positron", "Positron", "PS", "#ec4899", "Positron"),
    ];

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
    /// Detects all locally installed VS Code-family editor profiles (VS Code, Cursor, Windsurf, Trae,
    /// Antigravity, Kiro, VS Code Insiders, VSCodium, Positron) under the platform config root.
    /// </summary>
    public static IReadOnlyList<DetectedEditorProfile> DetectInstalledEditorProfiles(
        string? customDirectory = null,
        string? platformConfigRootOverride = null,
        UiLocalizer? localizer = null)
    {
        List<DetectedEditorProfile> results = [with(capacity: KnownProducts.Length + 1)];
        var pathCmp = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        HashSet<string> seenPaths = [with(pathCmp)];

        if (!string.IsNullOrWhiteSpace(customDirectory))
        {
            var resolvedCustom = ResolveCandidateUserDirectory(customDirectory);
            if (resolvedCustom is not null && seenPaths.Add(resolvedCustom))
            {
                var inferred = TryMatchKnownProductFromPath(resolvedCustom);
                results.Add(BuildDetectedProfile(
                    inferred?.Kind ?? EditorImportSourceKind.Custom,
                    inferred?.Id ?? "custom",
                    inferred?.DisplayName ?? localizer.Text("core.workspace.import.customDirectory", "Custom Folder"),
                    inferred?.ShortBadge ?? "DIR",
                    inferred?.AccentHex ?? "#3794ff",
                    resolvedCustom));
            }
        }

        var configRoot = !string.IsNullOrWhiteSpace(platformConfigRootOverride)
            ? platformConfigRootOverride.Trim()
            : GetPlatformEditorConfigRoot();

        if (!string.IsNullOrWhiteSpace(configRoot) && Directory.Exists(configRoot))
        {
            for (int i = 0; i < KnownProducts.Length; i++)
            {
                var product = KnownProducts[i];
                try
                {
                    var candidate = Path.Combine(configRoot, product.AppFolderName, "User");
                    if (!Directory.Exists(candidate))
                        continue;

                    var full = Path.GetFullPath(candidate);
                    if (!seenPaths.Add(full))
                        continue;

                    var profile = BuildDetectedProfile(
                        product.Kind,
                        product.Id,
                        product.DisplayName,
                        product.ShortBadge,
                        product.AccentHex,
                        full);

                    if (profile.HasAnyImportableFile)
                        results.Add(profile);
                }
                catch
                {
                    // Ignore inaccessible directories.
                }
            }
        }

        return results;
    }

    /// <summary>
    /// Detects the platform-standard VS Code User directory (Stable first, then Insiders, then other detected
    /// VS Code-family IDEs such as Cursor), or resolves <paramref name="explicitOverride"/> when supplied.
    /// Returns <c>null</c> if none exists.
    /// </summary>
    public static string? TryDetectVsCodeUserDirectory(string? explicitOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitOverride))
            return ResolveCandidateUserDirectory(explicitOverride);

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

        var detected = DetectInstalledEditorProfiles();
        return detected.Count > 0 ? detected[0].UserDirectory : null;
    }

    /// <summary>
    /// Infers a friendly product name (e.g. <c>"Cursor"</c>, <c>"VS Code"</c>, <c>"Windsurf"</c>) from a User directory path.
    /// </summary>
    public static string InferSourceDisplayName(string? sourceUserDir)
    {
        if (string.IsNullOrWhiteSpace(sourceUserDir))
            return "VS Code";

        return TryMatchKnownProductFromPath(sourceUserDir)?.DisplayName ?? "VS Code";
    }

    /// <summary>
    /// Performs a read-only inspection of <paramref name="sourceUserDir"/> against <paramref name="targetProfileDir"/>,
    /// reporting importable counts, setting key conflicts, duplicate keybindings, and non-fatal warnings.
    /// </summary>
    public static async Task<VsCodeImportPreview> InspectAsync(
        string sourceUserDir,
        string targetProfileDir,
        CancellationToken ct = default,
        UiLocalizer? localizer = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceUserDir);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetProfileDir);
        ct.ThrowIfCancellationRequested();

        var fullSource = Path.GetFullPath(sourceUserDir);
        var fullTarget = Path.GetFullPath(targetProfileDir);
        List<string> warnings = [];

        if (!Directory.Exists(fullSource))
        {
            warnings.Add(localizer.Text("core.workspace.import.userDirNotFound", "VS Code user folder not found: {0}", fullSource));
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
            var sourceRead = await ReadObjectEntriesAsync(sourceSettingsPath, MaxSettingsBytes, "source settings.json", localizer, ct)
                .ConfigureAwait(false);
            if (!sourceRead.Succeeded)
            {
                warnings.Add(sourceRead.ErrorMessage ?? localizer.Text("core.workspace.import.sourceSettingsInvalid", "Unable to parse VS Code settings.json."));
            }
            else if (sourceRead.Entries.Count > 0)
            {
                HashSet<string> existingTargetKeys = [with(StringComparer.Ordinal)];
                if (File.Exists(targetSettingsPath))
                {
                    var targetRead = await ReadObjectEntriesAsync(targetSettingsPath, MaxSettingsBytes, "target settings.json", localizer, ct)
                        .ConfigureAwait(false);
                    if (!targetRead.Succeeded)
                    {
                        warnings.Add(targetRead.ErrorMessage ?? localizer.Text("core.workspace.import.targetSettingsInvalid", "The target AwA.Code settings.json is malformed."));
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
            var sourceKbRead = await ReadArrayEntriesAsync(sourceKeybindingsPath, MaxKeybindingsBytes, "source keybindings.json", localizer, ct)
                .ConfigureAwait(false);
            if (!sourceKbRead.Succeeded)
            {
                warnings.Add(sourceKbRead.ErrorMessage ?? localizer.Text("core.workspace.import.sourceKeybindingsInvalid", "Unable to parse VS Code keybindings.json."));
            }
            else if (sourceKbRead.Entries.Count > 0)
            {
                HashSet<KeybindingIdentity> seen = [with(KeybindingIdentityComparer.Instance)];
                if (File.Exists(targetKeybindingsPath))
                {
                    var targetKbRead = await ReadArrayEntriesAsync(targetKeybindingsPath, MaxKeybindingsBytes, "target keybindings.json", localizer, ct)
                        .ConfigureAwait(false);
                    if (!targetKbRead.Succeeded)
                    {
                        warnings.Add(targetKbRead.ErrorMessage ?? localizer.Text("core.workspace.import.targetKeybindingsInvalid", "The target AwA.Code keybindings.json is malformed."));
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

        // ---- Inspect snippets/ ----
        var snippetScan = ScanSourceSnippetFiles(fullSource, fullTarget);

        return new VsCodeImportPreview(
            SourceDirectory: fullSource,
            HasSettingsFile: hasSettingsFile,
            ImportableSettingsCount: importableSettingsCount,
            ConflictingSettingsCount: conflictingSettingsCount,
            PreviewSettingKeys: previewKeys,
            HasKeybindingsFile: hasKeybindingsFile,
            ImportableKeybindingsCount: importableKeybindingsCount,
            DuplicateKeybindingsCount: duplicateKeybindingsCount,
            Warnings: warnings,
            ImportableSnippetFilesCount: snippetScan.TotalCount,
            ExistingSnippetFilesCount: snippetScan.ExistingCount,
            PreviewSnippetFiles: snippetScan.PreviewFileNames,
            SourceDisplayName: InferSourceDisplayName(fullSource));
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
        CancellationToken ct = default,
        UiLocalizer? localizer = null)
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
                ErrorMessage: localizer.Text("core.workspace.import.userDirMissing", "VS Code user folder does not exist: {0}", fullSource));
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
                var sourceRead = await ReadObjectEntriesAsync(sourceSettingsPath, MaxSettingsBytes, "VS Code settings.json", localizer, ct)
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
                    var targetRead = await ReadObjectEntriesAsync(targetSettingsPath, MaxSettingsBytes, "AwA.Code settings.json", localizer, ct)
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
                var sourceKbRead = await ReadArrayEntriesAsync(sourceKbPath, MaxKeybindingsBytes, "VS Code keybindings.json", localizer, ct)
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
                    var targetKbRead = await ReadArrayEntriesAsync(targetKbPath, MaxKeybindingsBytes, "AwA.Code keybindings.json", localizer, ct)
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

        // ---- 3. Copy user snippets/ (*.json & *.code-snippets) ----
        int importedSnippets = 0;
        int skippedSnippets = 0;
        if (options.ImportSnippets)
        {
            var snippetCopy = await ImportSnippetFilesAsync(
                fullSource,
                fullTarget,
                options.OverwriteExistingSettings,
                ct).ConfigureAwait(false);
            importedSnippets = snippetCopy.ImportedCount;
            skippedSnippets = snippetCopy.SkippedCount;
        }

        return new VsCodeImportResult(
            Succeeded: true,
            ImportedSettingsCount: importedSettings,
            SkippedSettingsCount: skippedSettings,
            ImportedKeybindingsCount: importedKeybindings,
            SkippedKeybindingsCount: skippedKeybindings,
            ErrorMessage: null,
            ImportedSnippetFilesCount: importedSnippets,
            SkippedSnippetFilesCount: skippedSnippets);
    }

    private static string? GetPlatformEditorConfigRoot()
    {
        if (OperatingSystem.IsMacOS())
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return string.IsNullOrWhiteSpace(home)
                ? null
                : Path.Combine(home, "Library", "Application Support");
        }

        if (OperatingSystem.IsWindows())
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return string.IsNullOrWhiteSpace(appData) ? null : appData;
        }

        var xdgConfig = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (!string.IsNullOrWhiteSpace(xdgConfig))
            return xdgConfig;

        var unixHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(unixHome) ? null : Path.Combine(unixHome, ".config");
    }

    private static string? ResolveCandidateUserDirectory(string rawPath)
    {
        var expanded = ExpandHomePath(rawPath.Trim());
        try
        {
            var full = Path.GetFullPath(expanded);
            if (!Directory.Exists(full))
                return null;

            // If the user picked the app root (e.g. `.../Cursor` or `.../Code`) instead of `.../User`,
            // automatically descend into `User/` when it exists and contains config files.
            var nestedUser = Path.Combine(full, "User");
            if (!File.Exists(Path.Combine(full, SettingsFileName))
                && !File.Exists(Path.Combine(full, KeybindingsFileName))
                && Directory.Exists(nestedUser))
            {
                return Path.GetFullPath(nestedUser);
            }

            return full;
        }
        catch
        {
            return null;
        }
    }

    private static KnownEditorProduct? TryMatchKnownProductFromPath(string userDirectory)
    {
        try
        {
            var trimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(userDirectory));
            var dirName = Path.GetFileName(trimmed);
            var parentPath = string.Equals(dirName, "User", StringComparison.OrdinalIgnoreCase)
                ? Path.GetDirectoryName(trimmed)
                : trimmed;
            var appFolder = string.IsNullOrWhiteSpace(parentPath) ? null : Path.GetFileName(parentPath);
            if (string.IsNullOrWhiteSpace(appFolder))
                return null;

            for (int i = 0; i < KnownProducts.Length; i++)
            {
                if (string.Equals(KnownProducts[i].AppFolderName, appFolder, StringComparison.OrdinalIgnoreCase))
                    return KnownProducts[i];
            }
        }
        catch
        {
            // Ignore malformed paths.
        }

        return null;
    }

    private static DetectedEditorProfile BuildDetectedProfile(
        EditorImportSourceKind kind,
        string id,
        string displayName,
        string shortBadge,
        string accentHex,
        string fullUserDir)
    {
        var settingsPath = Path.Combine(fullUserDir, SettingsFileName);
        var keybindingsPath = Path.Combine(fullUserDir, KeybindingsFileName);
        bool hasSettings = File.Exists(settingsPath);
        bool hasKeybindings = File.Exists(keybindingsPath);
        var snippetFiles = EnumerateSafeSnippetFiles(fullUserDir);

        DateTimeOffset? lastMod = null;
        UpdateLatestWriteUtc(settingsPath, ref lastMod);
        UpdateLatestWriteUtc(keybindingsPath, ref lastMod);
        for (int i = 0; i < snippetFiles.Count; i++)
            UpdateLatestWriteUtc(snippetFiles[i], ref lastMod);

        return new DetectedEditorProfile(
            Kind: kind,
            Id: id,
            DisplayName: displayName,
            ShortBadge: shortBadge,
            AccentHex: accentHex,
            UserDirectory: fullUserDir,
            HasSettingsFile: hasSettings,
            HasKeybindingsFile: hasKeybindings,
            SnippetFileCount: snippetFiles.Count,
            LastModifiedUtc: lastMod);
    }

    private static void UpdateLatestWriteUtc(string path, ref DateTimeOffset? latest)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
                return;
            var writeUtc = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);
            if (latest is null || writeUtc > latest.Value)
                latest = writeUtc;
        }
        catch
        {
            // Ignore inaccessible metadata.
        }
    }

    private static List<string> EnumerateSafeSnippetFiles(string sourceUserDir)
    {
        List<string> files = [];
        try
        {
            var snippetsDir = Path.Combine(sourceUserDir, SnippetsDirectoryName);
            if (!Directory.Exists(snippetsDir))
                return files;

            var fullSnippetsRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(snippetsDir));
            foreach (var file in Directory.EnumerateFiles(fullSnippetsRoot, "*", SearchOption.TopDirectoryOnly))
            {
                if (files.Count >= MaxSnippetFiles)
                    break;

                if (!file.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
                    !file.EndsWith(".code-snippets", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var info = new FileInfo(file);
                if (!info.Exists || info.Length == 0 || info.Length > MaxSnippetFileBytes)
                    continue;

                // Reject symlinks escaping the snippets directory.
                if (info.LinkTarget is not null)
                    continue;

                files.Add(info.FullName);
            }

            files.Sort(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            // Ignore unreadable snippet folders.
        }

        return files;
    }

    private static (int TotalCount, int ExistingCount, List<string> PreviewFileNames) ScanSourceSnippetFiles(
        string fullSource,
        string fullTarget)
    {
        var sourceFiles = EnumerateSafeSnippetFiles(fullSource);
        if (sourceFiles.Count == 0)
            return (0, 0, []);

        var targetSnippetsDir = Path.Combine(fullTarget, SnippetsDirectoryName);
        int existingCount = 0;
        List<string> preview = [with(capacity: Math.Min(sourceFiles.Count, MaxPreviewSnippets))];

        for (int i = 0; i < sourceFiles.Count; i++)
        {
            var fileName = Path.GetFileName(sourceFiles[i]);
            if (File.Exists(Path.Combine(targetSnippetsDir, fileName)))
                existingCount++;
            if (preview.Count < MaxPreviewSnippets)
                preview.Add(fileName);
        }

        return (sourceFiles.Count, existingCount, preview);
    }

    private static async Task<(int ImportedCount, int SkippedCount)> ImportSnippetFilesAsync(
        string fullSource,
        string fullTarget,
        bool overwriteExisting,
        CancellationToken ct)
    {
        var sourceFiles = EnumerateSafeSnippetFiles(fullSource);
        if (sourceFiles.Count == 0)
            return (0, 0);

        var targetSnippetsDir = Path.Combine(fullTarget, SnippetsDirectoryName);
        Directory.CreateDirectory(targetSnippetsDir);

        int imported = 0;
        int skipped = 0;

        for (int i = 0; i < sourceFiles.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var srcPath = sourceFiles[i];
            var fileName = Path.GetFileName(srcPath);
            var dstPath = Path.Combine(targetSnippetsDir, fileName);

            if (File.Exists(dstPath) && !overwriteExisting)
            {
                skipped++;
                continue;
            }

            string? tempPath = null;
            try
            {
                var bytes = await File.ReadAllBytesAsync(srcPath, ct).ConfigureAwait(false);
                tempPath = Path.Combine(targetSnippetsDir, $".{fileName}.{Guid.NewGuid():N}.tmp");
                await File.WriteAllBytesAsync(tempPath, bytes, ct).ConfigureAwait(false);
                File.Move(tempPath, dstPath, overwrite: true);
                tempPath = null;
                imported++;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                skipped++;
            }
            finally
            {
                if (tempPath is not null)
                {
                    try
                    {
                        if (File.Exists(tempPath))
                            File.Delete(tempPath);
                    }
                    catch
                    {
                        // Ignore temp cleanup failure.
                    }
                }
            }
        }

        return (imported, skipped);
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
        ReadObjectEntriesAsync(string filePath, int maxBytes, string label, UiLocalizer? localizer, CancellationToken ct)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists)
                return (true, [], null);
            if (info.Length > maxBytes)
                return (false, [], localizer.Text("core.workspace.import.fileTooLarge", "{0} exceeds the maximum allowed size ({1} MiB).", label, maxBytes / (1024 * 1024)));

            var bytes = await File.ReadAllBytesAsync(filePath, ct).ConfigureAwait(false);
            var parsed = JsoncParser.ParseBytes(bytes, anonymousSourceId: label);
            if (!parsed.Succeeded)
            {
                var detail = parsed.Diagnostics.Count > 0
                    ? localizer.Text("core.workspace.import.parseErrorLocation", "line {0}, column {1} ({2})", parsed.Diagnostics[0].Line, parsed.Diagnostics[0].Column, parsed.Diagnostics[0].Code)
                    : localizer.Text("core.workspace.import.syntaxError", "syntax error");
                return (false, [], localizer.Text("core.workspace.import.parseFailed", "Failed to parse {0}: {1}.", label, detail));
            }

            if (parsed.IsEmpty || parsed.RootElement is not { } root)
                return (true, [], null);

            if (root.ValueKind != JsonValueKind.Object)
                return (false, [], localizer.Text("core.workspace.import.rootNotObject", "The root of {0} must be a JSON object (found {1}).", label, root.ValueKind));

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
            return (false, [], localizer.Text("core.workspace.import.readFailed", "Failed to read {0}: {1}", label, ex.Message));
        }
    }

    private static async Task<(bool Succeeded, List<JsonElement> Entries, string? ErrorMessage)>
        ReadArrayEntriesAsync(string filePath, int maxBytes, string label, UiLocalizer? localizer, CancellationToken ct)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists)
                return (true, [], null);
            if (info.Length > maxBytes)
                return (false, [], localizer.Text("core.workspace.import.fileTooLarge", "{0} exceeds the maximum allowed size ({1} MiB).", label, maxBytes / (1024 * 1024)));

            var bytes = await File.ReadAllBytesAsync(filePath, ct).ConfigureAwait(false);
            var parsed = JsoncParser.ParseBytes(bytes, anonymousSourceId: label);
            if (!parsed.Succeeded)
            {
                var detail = parsed.Diagnostics.Count > 0
                    ? localizer.Text("core.workspace.import.parseErrorLocation", "line {0}, column {1} ({2})", parsed.Diagnostics[0].Line, parsed.Diagnostics[0].Column, parsed.Diagnostics[0].Code)
                    : localizer.Text("core.workspace.import.syntaxError", "syntax error");
                return (false, [], localizer.Text("core.workspace.import.parseFailed", "Failed to parse {0}: {1}.", label, detail));
            }

            if (parsed.IsEmpty || parsed.RootElement is not { } root)
                return (true, [], null);

            if (root.ValueKind != JsonValueKind.Array)
                return (false, [], localizer.Text("core.workspace.import.rootNotArray", "The root of {0} must be a JSON array (found {1}).", label, root.ValueKind));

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
            return (false, [], localizer.Text("core.workspace.import.readFailed", "Failed to read {0}: {1}", label, ex.Message));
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

using System.Text.Json;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Localization;

namespace AwA.Code.Core.Extensions;

internal sealed record PersistedRollbackRecord(
    string Version,
    string PackageSha256,
    string RelativeInstallDirectory,
    string? RelativeMainEntry,
    string? RelativeBrowserEntry,
    bool WasEnabled,
    DateTimeOffset InstalledAtUtc,
    ExtensionManifestInfo Manifest);

internal sealed record PersistedExtensionRecord(
    string ExtensionId,
    string Version,
    string PackageSha256,
    string RelativeInstallDirectory,
    string? RelativeMainEntry,
    string? RelativeBrowserEntry,
    bool IsEnabled,
    long EnableOrder,
    long Generation,
    DateTimeOffset InstalledAtUtc,
    DateTimeOffset UpdatedAtUtc,
    ExtensionManifestInfo Manifest,
    PersistedRollbackRecord? RollbackTarget = null);

internal sealed record ProfileStateDocument(
    int SchemaVersion,
    long CatalogVersion,
    long NextEnableOrder,
    IReadOnlyList<PersistedExtensionRecord> Extensions,
    LanguagePackIndexEntry[]? WorkbenchLanguagePacks = null)
{
    public const int MinSupportedSchemaVersion = 1;
    public const int CurrentSchemaVersion = 3;

    public static ProfileStateDocument Empty => new(CurrentSchemaVersion, 0, 1, []);
}

internal sealed record ProfileLoadResult(
    bool Succeeded,
    VsixFailureCode FailureCode,
    string? FailureMessage,
    ProfileStateDocument State,
    IReadOnlyList<string> RecoveryNotices);

internal static class ProfileStateStore
{
    internal const string StateFileName = "state.json";
    internal const string BackupStateFileName = "state.json.bak";
    internal const string PackagesDirectoryName = "packages";
    internal const string StagingDirectoryName = ".staging";
    internal const string TrashDirectoryName = ".trash";

    public static string GetStatePath(string profileDirectory) => Path.Combine(profileDirectory, StateFileName);
    public static string GetBackupStatePath(string profileDirectory) => Path.Combine(profileDirectory, BackupStateFileName);
    public static string GetPackagesDirectory(string profileDirectory) => Path.Combine(profileDirectory, PackagesDirectoryName);
    public static string GetStagingDirectory(string profileDirectory) => Path.Combine(profileDirectory, StagingDirectoryName);
    public static string GetTrashDirectory(string profileDirectory) => Path.Combine(profileDirectory, TrashDirectoryName);

    public static async Task<ProfileLoadResult> LoadAndRecoverAsync(string profileDirectory, CancellationToken cancellation)
    {
        var notices = new List<string>();
        var fullProfileDir = Path.GetFullPath(profileDirectory);
        Directory.CreateDirectory(fullProfileDir);

        CleanupTransientDirectory(GetStagingDirectory(fullProfileDir), "staging", notices);
        CleanupTransientDirectory(GetTrashDirectory(fullProfileDir), "trash", notices);
        CleanupTempStateFiles(fullProfileDir, notices);

        var statePath = GetStatePath(fullProfileDir);
        var backupPath = GetBackupStatePath(fullProfileDir);

        ProfileStateDocument? state = null;
        string? primaryError = null;

        if (File.Exists(statePath))
        {
            var (parsed, err) = await TryReadStateFileAsync(statePath, fullProfileDir, cancellation).ConfigureAwait(false);
            if (parsed is not null)
            {
                state = parsed;
            }
            else
            {
                primaryError = err;
            }
        }

        if (state is null && File.Exists(backupPath))
        {
            var (backupParsed, backupErr) = await TryReadStateFileAsync(backupPath, fullProfileDir, cancellation).ConfigureAwait(false);
            if (backupParsed is not null)
            {
                state = backupParsed;
                notices.Add($"Recovered profile state from {BackupStateFileName} after primary state error: {primaryError ?? "missing state.json"}.");
                try
                {
                    await SaveAtomicAsync(fullProfileDir, state, cancellation).ConfigureAwait(false);
                }
                catch
                {
                    // Keep recovered in-memory state even if backup restore write fails.
                }
            }
            else
            {
                return new ProfileLoadResult(
                    false,
                    VsixFailureCode.ProfileStateCorrupted,
                    $"Both {StateFileName} ({primaryError ?? "missing"}) and {BackupStateFileName} ({backupErr}) are corrupted.",
                    ProfileStateDocument.Empty,
                    notices);
            }
        }
        else if (state is null && primaryError is not null)
        {
            return new ProfileLoadResult(
                false,
                VsixFailureCode.ProfileStateCorrupted,
                $"Profile state file {StateFileName} is corrupted and no backup is available: {primaryError}",
                ProfileStateDocument.Empty,
                notices);
        }

        state ??= ProfileStateDocument.Empty;

        if (state.SchemaVersion < ProfileStateDocument.CurrentSchemaVersion)
        {
            var originalVersion = state.SchemaVersion;
            state = MigrateLegacyState(fullProfileDir, state, notices);
            notices.Add($"Migrated legacy profile state from schema v{originalVersion} to v{ProfileStateDocument.CurrentSchemaVersion}.");
            try
            {
                await SaveAtomicAsync(fullProfileDir, state, cancellation).ConfigureAwait(false);
            }
            catch
            {
                // Keep migrated in-memory state even if persistence fails on read-only storage.
            }
        }

        CleanupOrphanPackageDirectories(fullProfileDir, state, notices);

        return new ProfileLoadResult(true, VsixFailureCode.None, null, state, notices);
    }

    public static async Task SaveAtomicAsync(string profileDirectory, ProfileStateDocument state, CancellationToken cancellation)
    {
        var fullProfileDir = Path.GetFullPath(profileDirectory);
        Directory.CreateDirectory(fullProfileDir);

        var statePath = GetStatePath(fullProfileDir);
        var backupPath = GetBackupStatePath(fullProfileDir);
        var tempStatePath = Path.Combine(fullProfileDir, $"{StateFileName}.tmp.{Guid.NewGuid():N}");

        try
        {
            // Commit pack enablement and the read-only startup index as one state file.
            var languagePacks = state.Extensions
                .Where(static e => e.IsEnabled && e.Manifest.LanguagePack is not null &&
                    e.RelativeMainEntry is null && e.RelativeBrowserEntry is null)
                .Select(static e => new LanguagePackIndexEntry(e.ExtensionId, e.Version, e.PackageSha256,
                    e.Manifest.EngineVscodeRange, e.Manifest.LanguagePack!))
                .ToArray();
            var persisted = state with { WorkbenchLanguagePacks = languagePacks.Length > 0 ? languagePacks : null };
            var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(persisted, AwACodeCoreJsonContext.Default.ProfileStateDocument);
            await using (var fs = new FileStream(
                tempStatePath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                4096,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await fs.WriteAsync(jsonBytes, cancellation).ConfigureAwait(false);
                await fs.FlushAsync(cancellation).ConfigureAwait(false);
                fs.Flush(flushToDisk: true);
            }

            if (File.Exists(statePath))
            {
                var tempBackupPath = Path.Combine(fullProfileDir, $"{BackupStateFileName}.tmp.{Guid.NewGuid():N}");
                try
                {
                    File.Copy(statePath, tempBackupPath, overwrite: true);
                    File.Move(tempBackupPath, backupPath, overwrite: true);
                }
                catch
                {
                    SafeDeleteFile(tempBackupPath);
                    throw;
                }
            }

            File.Move(tempStatePath, statePath, overwrite: true);
        }
        catch
        {
            SafeDeleteFile(tempStatePath);
            throw;
        }
    }

    public static string? ResolveContainedDirectory(string profileDirectory, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return null;

        var profileFull = Path.GetFullPath(profileDirectory);
        var prefix = profileFull.EndsWith(Path.DirectorySeparatorChar)
            ? profileFull
            : profileFull + Path.DirectorySeparatorChar;

        var candidate = Path.GetFullPath(Path.Combine(profileFull, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        return candidate.StartsWith(prefix, StringComparison.Ordinal) ? candidate : null;
    }

    public static string BuildRelativePackageDirectory(string extensionId, string version, string packageSha256)
    {
        var safeId = SanitizePathComponent(extensionId);
        var safeVersion = SanitizePathComponent(version);
        var shortHash = packageSha256.Length >= 12 ? packageSha256[..12] : packageSha256;
        return $"{PackagesDirectoryName}/{safeId}/{safeVersion}--{shortHash}";
    }

    private static string SanitizePathComponent(string value)
    {
        var chars = value.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            char c = chars[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
                chars[i] = '_';
        }
        return new string(chars);
    }

    private static async Task<(ProfileStateDocument? State, string? Error)> TryReadStateFileAsync(
        string filePath,
        string profileDirectory,
        CancellationToken cancellation)
    {
        try
        {
            await using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                4096,
                FileOptions.Asynchronous);

            var doc = await JsonSerializer.DeserializeAsync(
                stream,
                AwACodeCoreJsonContext.Default.ProfileStateDocument,
                cancellation).ConfigureAwait(false);
            if (doc is null)
                return (null, "Deserialized state document is null.");

            if (doc.SchemaVersion < ProfileStateDocument.MinSupportedSchemaVersion ||
                doc.SchemaVersion > ProfileStateDocument.CurrentSchemaVersion)
            {
                return (null, $"Unsupported profile state schema version: {doc.SchemaVersion}.");
            }

            if (doc.Extensions is null)
                return (null, "Profile state extensions list is null.");

            var normalizedExtensions = new List<PersistedExtensionRecord>(doc.Extensions.Count);
            foreach (var ext in doc.Extensions)
            {
                if (string.IsNullOrWhiteSpace(ext.ExtensionId) || ext.Manifest is null)
                    return (null, "Profile state contains an invalid extension record.");

                if (ResolveContainedDirectory(profileDirectory, ext.RelativeInstallDirectory) is null)
                    return (null, $"Extension '{ext.ExtensionId}' install directory escapes profile root.");

                if (ext.RollbackTarget is not null &&
                    ResolveContainedDirectory(profileDirectory, ext.RollbackTarget.RelativeInstallDirectory) is null)
                {
                    return (null, $"Extension '{ext.ExtensionId}' rollback directory escapes profile root.");
                }

                var normalizedManifest = HydrateMissingCommandThemeIcons(
                    profileDirectory,
                    ext.RelativeInstallDirectory,
                    ext.ExtensionId,
                    NormalizeManifestCollections(ext.Manifest));
                var normalizedRollback = ext.RollbackTarget is null
                    ? null
                    : ext.RollbackTarget with
                    {
                        Manifest = HydrateMissingCommandThemeIcons(
                            profileDirectory,
                            ext.RollbackTarget.RelativeInstallDirectory,
                            ext.ExtensionId,
                            NormalizeManifestCollections(ext.RollbackTarget.Manifest)),
                    };

                normalizedExtensions.Add(ext with
                {
                    Manifest = normalizedManifest,
                    RollbackTarget = normalizedRollback,
                });
            }

            return (doc with { Extensions = normalizedExtensions }, null);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return (null, ex.Message);
        }
    }

    private static void CleanupTransientDirectory(string dirPath, string label, List<string> notices)
    {
        if (!Directory.Exists(dirPath))
            return;

        int removed = 0;
        foreach (var entry in Directory.EnumerateFileSystemEntries(dirPath))
        {
            try
            {
                if (Directory.Exists(entry))
                    Directory.Delete(entry, recursive: true);
                else if (File.Exists(entry))
                    File.Delete(entry);
                removed++;
            }
            catch
            {
                // Best effort cleanup.
            }
        }

        if (removed > 0)
            notices.Add($"Cleaned {removed} orphaned {label} artifact(s) on recovery.");
    }

    private static void CleanupTempStateFiles(string profileDir, List<string> notices)
    {
        int removed = 0;
        foreach (var pattern in new[] { $"{StateFileName}.tmp.*", $"{BackupStateFileName}.tmp.*" })
        {
            foreach (var file in Directory.EnumerateFiles(profileDir, pattern))
            {
                if (SafeDeleteFile(file))
                    removed++;
            }
        }

        if (removed > 0)
            notices.Add($"Removed {removed} incomplete state temp file(s) on recovery.");
    }

    private static void CleanupOrphanPackageDirectories(string profileDir, ProfileStateDocument state, List<string> notices)
    {
        var packagesRoot = GetPackagesDirectory(profileDir);
        if (!Directory.Exists(packagesRoot))
            return;

        var referenced = new HashSet<string>(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        foreach (var ext in state.Extensions)
        {
            var installFull = ResolveContainedDirectory(profileDir, ext.RelativeInstallDirectory);
            if (installFull is not null)
                referenced.Add(Path.GetFullPath(installFull));

            if (ext.RollbackTarget is not null)
            {
                var rollbackFull = ResolveContainedDirectory(profileDir, ext.RollbackTarget.RelativeInstallDirectory);
                if (rollbackFull is not null)
                    referenced.Add(Path.GetFullPath(rollbackFull));
            }
        }

        int removed = 0;
        foreach (var extDir in Directory.EnumerateDirectories(packagesRoot))
        {
            foreach (var versionDir in Directory.EnumerateDirectories(extDir))
            {
                var fullVersionDir = Path.GetFullPath(versionDir);
                if (!referenced.Contains(fullVersionDir))
                {
                    try
                    {
                        Directory.Delete(fullVersionDir, recursive: true);
                        removed++;
                    }
                    catch
                    {
                        // Best effort cleanup.
                    }
                }
            }

            try
            {
                if (!Directory.EnumerateFileSystemEntries(extDir).Any())
                    Directory.Delete(extDir, recursive: false);
            }
            catch
            {
                // Ignore if not empty.
            }
        }

        if (removed > 0)
            notices.Add($"Removed {removed} orphaned package directory(ies) on recovery.");
    }

    private static bool SafeDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                return true;
            }
        }
        catch
        {
            // Best effort.
        }
        return false;
    }

    private static ProfileStateDocument MigrateLegacyState(
        string profileDirectory,
        ProfileStateDocument legacyState,
        List<string> notices)
    {
        // v2 retained only a single icon path and omitted container conditions and view kinds.
        bool viewsOnly = legacyState.SchemaVersion == 2;
        var migrated = new List<PersistedExtensionRecord>(legacyState.Extensions.Count);
        foreach (var ext in legacyState.Extensions)
        {
            var hydratedManifest = TryHydrateContributionsFromDisk(
                profileDirectory,
                ext.RelativeInstallDirectory,
                ext.ExtensionId,
                ext.Manifest,
                viewsOnly,
                notices);

            var hydratedRollback = ext.RollbackTarget is null
                ? null
                : ext.RollbackTarget with
                {
                    Manifest = TryHydrateContributionsFromDisk(
                        profileDirectory,
                        ext.RollbackTarget.RelativeInstallDirectory,
                        ext.ExtensionId,
                        ext.RollbackTarget.Manifest,
                        viewsOnly,
                        notices),
                };

            migrated.Add(ext with
            {
                Manifest = hydratedManifest,
                RollbackTarget = hydratedRollback,
            });
        }

        return legacyState with
        {
            SchemaVersion = ProfileStateDocument.CurrentSchemaVersion,
            Extensions = migrated,
        };
    }

    private static ExtensionManifestInfo TryHydrateContributionsFromDisk(
        string profileDirectory,
        string relativeInstallDirectory,
        string extensionId,
        ExtensionManifestInfo currentManifest,
        bool viewsOnly,
        List<string> notices)
    {
        if (viewsOnly && currentManifest.Views.Count == 0 && currentManifest.ViewContainers.Count == 0 &&
            !currentManifest.ContributedSections.Contains("views") && !currentManifest.ContributedSections.Contains("viewsContainers"))
            return currentManifest;

        const int maxManifestBytes = 8 * 1024 * 1024;
        var installFull = ResolveContainedDirectory(profileDirectory, relativeInstallDirectory);
        if (installFull is null)
            return NormalizeManifestCollections(currentManifest);

        var packageJsonPath = Path.Combine(installFull, "extension", "package.json");
        if (!File.Exists(packageJsonPath))
            return NormalizeManifestCollections(currentManifest);

        try
        {
            var fileInfo = new FileInfo(packageJsonPath);
            if (fileInfo.Length <= 0 || fileInfo.Length > maxManifestBytes)
                return NormalizeManifestCollections(currentManifest);

            var bytes = File.ReadAllBytes(packageJsonPath);
            if (!VsixPackageInspector.TryParseContributionsFromPackageJsonBytes(bytes, extensionId, out var parsed, out var err) ||
                parsed is null)
            {
                notices.Add($"Skipped contribution hydration for '{extensionId}': {err}");
                return NormalizeManifestCollections(currentManifest);
            }

            var hydrated = currentManifest with
            {
                ViewContainers = parsed.ViewContainers,
                Views = parsed.Views,
            };
            return viewsOnly ? hydrated : hydrated with
            {
                Commands = parsed.Commands,
                Keybindings = parsed.Keybindings,
                Menus = parsed.Menus,
                Submenus = parsed.Submenus,
                ContributedSections = parsed.ContributedSections,
                LanguageServers = parsed.LanguageServers,
                Languages = parsed.Languages,
                Grammars = parsed.Grammars,
                SemanticTokenTypes = parsed.SemanticTokenTypes,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            notices.Add($"Skipped contribution hydration for '{extensionId}': {ex.Message}");
            return NormalizeManifestCollections(currentManifest);
        }
    }

    private static ExtensionManifestInfo HydrateMissingCommandThemeIcons(
        string profileDirectory,
        string relativeInstallDirectory,
        string extensionId,
        ExtensionManifestInfo manifest)
    {
        if (manifest.Commands.Count == 0)
            return manifest;

        bool needsHydration = false;
        for (int i = 0; i < manifest.Commands.Count; i++)
        {
            var cmd = manifest.Commands[i];
            if (!string.IsNullOrWhiteSpace(cmd.Icon) &&
                !cmd.Icon.StartsWith("$(", StringComparison.Ordinal) &&
                cmd.IconLight is null &&
                cmd.IconDark is null)
            {
                needsHydration = true;
                break;
            }
        }

        if (!needsHydration)
            return manifest;

        const int maxManifestBytes = 8 * 1024 * 1024;
        var installFull = ResolveContainedDirectory(profileDirectory, relativeInstallDirectory);
        if (installFull is null)
            return manifest;

        var packageJsonPath = Path.Combine(installFull, "extension", "package.json");
        if (!File.Exists(packageJsonPath))
            return manifest;

        try
        {
            var fileInfo = new FileInfo(packageJsonPath);
            if (fileInfo.Length <= 0 || fileInfo.Length > maxManifestBytes)
                return manifest;

            var bytes = File.ReadAllBytes(packageJsonPath);
            if (!VsixPackageInspector.TryParseContributionsFromPackageJsonBytes(bytes, extensionId, out var parsed, out _) ||
                parsed is null || parsed.Commands.Count == 0)
            {
                return manifest;
            }

            Dictionary<string, (string? Light, string? Dark)>? iconMap = null;
            for (int i = 0; i < parsed.Commands.Count; i++)
            {
                var p = parsed.Commands[i];
                if (p.IconLight is not null || p.IconDark is not null)
                {
                    iconMap ??= new Dictionary<string, (string? Light, string? Dark)>(StringComparer.Ordinal);
                    iconMap[p.CommandId] = (p.IconLight, p.IconDark);
                }
            }

            if (iconMap is null)
                return manifest;

            var updated = new ExtensionCommandContribution[manifest.Commands.Count];
            bool changed = false;
            for (int i = 0; i < manifest.Commands.Count; i++)
            {
                var cmd = manifest.Commands[i];
                if (cmd.IconLight is null && cmd.IconDark is null && iconMap.TryGetValue(cmd.CommandId, out var pair))
                {
                    updated[i] = cmd with { IconLight = pair.Light, IconDark = pair.Dark };
                    changed = true;
                }
                else
                {
                    updated[i] = cmd;
                }
            }

            return changed ? manifest with { Commands = updated } : manifest;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return manifest;
        }
    }

    private static ExtensionManifestInfo NormalizeManifestCollections(ExtensionManifestInfo manifest)
    {
        return manifest with
        {
            ActivationEvents = manifest.ActivationEvents ?? [],
            ExtensionKinds = manifest.ExtensionKinds ?? [],
            ExtensionDependencies = manifest.ExtensionDependencies ?? [],
            ExtensionPack = manifest.ExtensionPack ?? [],
            EnabledApiProposals = manifest.EnabledApiProposals ?? [],
            Commands = manifest.Commands ?? [],
            ContributedSections = manifest.ContributedSections ?? [],
            Keybindings = manifest.Keybindings ?? [],
            Menus = manifest.Menus ?? [],
            Submenus = manifest.Submenus ?? [],
            ViewContainers = manifest.ViewContainers ?? [],
            Views = manifest.Views ?? [],
            LanguageServers = manifest.LanguageServers ?? [],
            Languages = manifest.Languages ?? [],
            Grammars = manifest.Grammars ?? [],
            SemanticTokenTypes = manifest.SemanticTokenTypes ?? [],
        };
    }
}

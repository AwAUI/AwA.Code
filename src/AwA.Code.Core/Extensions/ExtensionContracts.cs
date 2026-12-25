using System.Runtime.InteropServices;
using AwA.Code.Core.Localization;

namespace AwA.Code.Core.Extensions;

public enum ExtensionEntryPointKind
{
    DeclarativeOnly = 0,
    NodeMain = 1,
    BrowserWorker = 2,
    Dual = 3,
}

public enum ExtensionAvailabilityStatus
{
    Available = 0,
    Disabled = 1,
    Incompatible = 2,
    DependencyBlocked = 3,
    ConflictBlocked = 4,
    Faulted = 5,
}

public enum ExtensionAvailabilityReasonCode
{
    None = 0,
    DisabledByProfile = 1,
    EngineRangeInvalid = 2,
    EngineIncompatible = 3,
    PlatformIncompatible = 4,
    ProposedApiUnsupported = 5,
    MissingDependency = 6,
    DependencyDisabled = 7,
    DependencyUnavailable = 8,
    CyclicDependency = 9,
    CommandConflict = 10,
    InstallFilesMissing = 11,
    EntryPointMissing = 12,
    ManifestCorrupted = 13,
    SubmenuConflict = 14,
}

public enum VsixFailureCode
{
    None = 0,
    ArchiveNotFound = 1,
    InvalidArchive = 2,
    ArchiveTooLarge = 3,
    TooManyEntries = 4,
    EntryTooLarge = 5, // Reserved for compatibility with the former per-entry limit.
    TotalUncompressedSizeExceeded = 6,
    PathTraversalDetected = 7,
    SymlinkOrSpecialEntryDetected = 8,
    DuplicateOrConflictingEntry = 9,
    PathDepthOrLengthExceeded = 10,
    MissingPackageManifest = 11,
    InvalidPackageManifest = 12,
    InvalidVsixManifest = 13,
    VsixManifestMismatch = 14,
    EntryPointOutOfBounds = 15,
    EntryPointMissing = 16,
    DuplicateCommandContribution = 17,
    EngineRangeInvalid = 18,
    EngineIncompatible = 19,
    PlatformIncompatible = 20,
    ProposedApiUnsupported = 21,
    ExtensionNotFound = 22,
    ExtensionIdMismatch = 23,
    AlreadyInstalled = 24,
    RollbackNotAvailable = 25,
    UpgradeCommitFailed = 26,
    DependencyInUse = 27,
    ProfileStateCorrupted = 28,
    IoError = 29,
    DuplicateSubmenuContribution = 30,
    InvalidLanguagePack = 31,
    LanguagePackConflict = 32,
}

public static class ExtensionTargetPlatform
{
    public const string Universal = "universal";

    public static string Current()
    {
        var os = OperatingSystem.IsMacOS()
            ? "darwin"
            : OperatingSystem.IsWindows()
                ? "win32"
                : OperatingSystem.IsLinux()
                    ? "linux"
                    : "unknown";

        var arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X64 => "x64",
            Architecture.Arm => "armhf",
            Architecture.X86 => "ia32",
            _ => RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
        };

        return $"{os}-{arch}";
    }

    public static string Normalize(string? targetPlatform)
    {
        if (string.IsNullOrWhiteSpace(targetPlatform))
            return Universal;

        return targetPlatform.Trim().ToLowerInvariant();
    }

    /// <summary>VS Code target platforms a platform-specific package may declare.</summary>
    public static IReadOnlyList<string> Known { get; } =
    [
        "win32-x64", "win32-arm64", "linux-x64", "linux-arm64", "linux-armhf",
        "alpine-x64", "alpine-arm64", "darwin-x64", "darwin-arm64", "web",
    ];

    /// <summary>
    /// Splits a platform-specific package file stem (<c>&lt;id&gt;-&lt;version&gt;-&lt;platform&gt;</c>, as published by
    /// AwA.Extensions) into its universal stem and target platform. Returns false for universal package names.
    /// </summary>
    public static bool TrySplitPlatformSuffix(string stem, out string baseStem, out string platform)
    {
        foreach (var known in Known)
        {
            if (stem.Length > known.Length + 1 &&
                stem.EndsWith(known, StringComparison.OrdinalIgnoreCase) &&
                stem[stem.Length - known.Length - 1] == '-')
            {
                baseStem = stem[..(stem.Length - known.Length - 1)];
                platform = known;
                return true;
            }
        }
        baseStem = stem;
        platform = Universal;
        return false;
    }

    public static bool IsCompatible(string? packageTargetPlatform, string hostTargetPlatform)
    {
        var normalizedPackage = Normalize(packageTargetPlatform);
        if (string.Equals(normalizedPackage, Universal, StringComparison.OrdinalIgnoreCase))
            return true;

        var normalizedHost = Normalize(hostTargetPlatform);
        return string.Equals(normalizedPackage, normalizedHost, StringComparison.OrdinalIgnoreCase);
    }
}

public sealed record VsixHostEnvironment
{
    public string VscodeVersion { get; init; } = "1.150.0";
    public string TargetPlatform { get; init; } = ExtensionTargetPlatform.Current();
    public bool AllowProposedApis { get; init; }
}

public sealed record VsixSecurityLimits
{
    public long MaxArchiveBytes { get; init; } = 512L * 1024 * 1024;
    public int MaxEntryCount { get; init; } = 50_000;
    public long MaxTotalUncompressedBytes { get; init; } = 2L * 1024 * 1024 * 1024;
    public int MaxManifestBytes { get; init; } = 8 * 1024 * 1024;
    public int MaxPathLength { get; init; } = 512;
    public int MaxDirectoryDepth { get; init; } = 32;
    public bool RequireVsixManifest { get; init; }
}

public sealed record VsixProfileOptions
{
    public required string ProfileDirectory { get; init; }
    public VsixHostEnvironment HostEnvironment { get; init; } = new();
    public VsixSecurityLimits SecurityLimits { get; init; } = new();
}

public sealed record VsixInstallOptions
{
    /// <summary>
    /// Extensions are installed disabled by default so installation remains separate from activation.
    /// </summary>
    public bool EnableOnInstall { get; init; }

    /// <summary>
    /// Allows replacing an already installed extension of the same canonical ID.
    /// </summary>
    public bool AllowUpgrade { get; init; } = true;

    /// <summary>
    /// When specified, installation fails with <see cref="VsixFailureCode.ExtensionIdMismatch"/> if the VSIX declares a different ID.
    /// </summary>
    public string? ExpectedExtensionId { get; init; }

    /// <summary>When set, the isolated archive must have the digest of the downloaded VSIX.</summary>
    public string? ExpectedPackageSha256 { get; init; }

    /// <summary>When set, the isolated archive must declare the selected release version.</summary>
    public string? ExpectedVersion { get; init; }

    /// <summary>Require the same data-only validation used for locally installed workbench language packs.</summary>
    public bool RequireWorkbenchLanguagePack { get; init; }

    /// <summary>
    /// When false (default), packages incompatible with host engine/platform/API policy are rejected before modifying the profile.
    /// </summary>
    public bool AllowIncompatible { get; init; }

    /// <summary>
    /// Optional verification hook executed after safe extraction and before atomic state commit.
    /// Throwing from this hook aborts the install/upgrade and rolls back without modifying any previous version.
    /// </summary>
    public Func<InstalledExtensionDescriptor, CancellationToken, ValueTask>? BeforeCommitAsync { get; init; }
}

public sealed record VsixUninstallOptions
{
    /// <summary>
    /// When true (default), uninstalling an extension that other extensions depend on succeeds and marks dependents as dependency-blocked.
    /// When false, uninstall fails with <see cref="VsixFailureCode.DependencyInUse"/> if any enabled extension depends on it.
    /// </summary>
    public bool ForceIfDependedOn { get; init; } = true;
}

public sealed record ExtensionAvailabilityReason(
    ExtensionAvailabilityReasonCode Code,
    string Message,
    IReadOnlyList<string>? RelatedExtensionIds = null,
    string? Detail = null);

public enum ExtensionMenuItemKind
{
    Command = 0,
    Submenu = 1,
}

public sealed record ExtensionCommandContribution(
    string ExtensionId,
    string CommandId,
    string Title,
    string? Category = null,
    string? ShortTitle = null,
    string? Enablement = null,
    long OwnerGeneration = 0,
    string? Icon = null,
    string? IconLight = null,
    string? IconDark = null)
{
    public string QualifiedTitle => string.IsNullOrWhiteSpace(Category)
        ? Title
        : $"{Category}: {Title}";
}

public sealed record ExtensionKeybindingContribution(
    string ExtensionId,
    string CommandId,
    string? Key = null,
    string? Mac = null,
    string? Win = null,
    string? Linux = null,
    string? When = null,
    string? ArgsJson = null,
    int DeclarationOrder = 0,
    long OwnerGeneration = 0)
{
    /// <summary>
    /// Resolves the effective key sequence string for the specified VS Code target platform
    /// (e.g. "darwin-arm64", "win32-x64", "linux-x64"), falling back to <see cref="Key"/>.
    /// </summary>
    public string? GetKeyForPlatform(string? targetPlatform = null)
    {
        var platform = ExtensionTargetPlatform.Normalize(targetPlatform ?? ExtensionTargetPlatform.Current());
        if (platform.StartsWith("darwin", StringComparison.OrdinalIgnoreCase))
            return !string.IsNullOrWhiteSpace(Mac) ? Mac : Key;
        if (platform.StartsWith("win32", StringComparison.OrdinalIgnoreCase))
            return !string.IsNullOrWhiteSpace(Win) ? Win : Key;
        if (platform.StartsWith("linux", StringComparison.OrdinalIgnoreCase) ||
            platform.StartsWith("alpine", StringComparison.OrdinalIgnoreCase))
            return !string.IsNullOrWhiteSpace(Linux) ? Linux : Key;
        return Key;
    }
}

public sealed record ExtensionSubmenuContribution(
    string ExtensionId,
    string SubmenuId,
    string Label,
    string? Icon = null,
    string? IconLight = null,
    string? IconDark = null,
    int DeclarationOrder = 0,
    long OwnerGeneration = 0);

public sealed record ExtensionMenuContribution(
    string ExtensionId,
    string MenuId,
    ExtensionMenuItemKind Kind,
    string? CommandId = null,
    string? SubmenuId = null,
    string? AltCommandId = null,
    string? When = null,
    string? Group = null,
    string? GroupName = null,
    int? GroupOrder = null,
    int DeclarationOrder = 0,
    long OwnerGeneration = 0)
{
    public string TargetId => Kind == ExtensionMenuItemKind.Submenu
        ? (SubmenuId ?? string.Empty)
        : (CommandId ?? string.Empty);
}

public sealed record ExtensionViewContainerContribution(
    string Location,
    string Id,
    string Title,
    string? IconPath = null,
    string? ExtensionId = null,
    int DeclarationOrder = 0,
    string? When = null,
    string? IconLight = null,
    string? IconDark = null);

public enum ExtensionViewKind { Tree, Webview, Unsupported }

public sealed record ExtensionViewContribution(
    string Location,
    string Id,
    string Name,
    string? ContextualTitle = null,
    string? When = null,
    string? IconPath = null,
    string? Visibility = null,
    string? ExtensionId = null,
    int DeclarationOrder = 0,
    ExtensionViewKind Kind = ExtensionViewKind.Tree);

public sealed record ExtensionLanguageServerContribution(
    string Id,
    IReadOnlyList<string> LanguageIds,
    string? Backend = null,
    string? Command = null,
    IReadOnlyList<string>? Args = null,
    string? DisplayName = null,
    string? ExtensionId = null)
{
    public IReadOnlyList<string> LanguageIds { get; init; } = LanguageIds ?? [];
    public IReadOnlyList<string> Args { get; init; } = Args ?? [];
}

public sealed record ExtensionLanguageContribution(
    string Id,
    IReadOnlyList<string>? Aliases = null,
    IReadOnlyList<string>? Extensions = null,
    IReadOnlyList<string>? Filenames = null,
    IReadOnlyList<string>? FilenamePatterns = null,
    string? FirstLine = null,
    string? ConfigurationPath = null,
    string? ExtensionId = null)
{
    public IReadOnlyList<string> Aliases { get; init; } = Aliases ?? [];
    public IReadOnlyList<string> Extensions { get; init; } = Extensions ?? [];
    public IReadOnlyList<string> Filenames { get; init; } = Filenames ?? [];
    public IReadOnlyList<string> FilenamePatterns { get; init; } = FilenamePatterns ?? [];
}

public sealed record ExtensionGrammarContribution(
    string ScopeName,
    string Path,
    string? LanguageId = null,
    IReadOnlyList<string>? InjectTo = null,
    IReadOnlyDictionary<string, string>? EmbeddedLanguages = null,
    string? ExtensionId = null)
{
    public IReadOnlyList<string> InjectTo { get; init; } = InjectTo ?? [];
}

public sealed record ExtensionSemanticTokenTypeContribution(
    string Id,
    string? SuperType = null,
    string? Description = null,
    string? ExtensionId = null);

public sealed record ExtensionLanguageManifestContributions(
    IReadOnlyList<ExtensionLanguageContribution> Languages,
    IReadOnlyList<ExtensionGrammarContribution> Grammars,
    IReadOnlyList<ExtensionSemanticTokenTypeContribution> SemanticTokenTypes);

/// <summary>Public AOT-safe helper for extracting language, grammar, and semantic-token contributions from an extension <c>package.json</c>.</summary>
public static class ExtensionLanguageManifestParser
{
    public static bool TryParseFromPackageJsonBytes(
        byte[] packageJsonBytes,
        string extensionId,
        out ExtensionLanguageManifestContributions? contributions,
        out string? error)
    {
        if (VsixPackageInspector.TryParseContributionsFromPackageJsonBytes(
                packageJsonBytes,
                extensionId,
                out var parsed,
                out error) &&
            parsed is not null)
        {
            contributions = new ExtensionLanguageManifestContributions(
                parsed.Languages,
                parsed.Grammars,
                parsed.SemanticTokenTypes);
            return true;
        }

        contributions = null;
        return false;
    }
}

public sealed record ExtensionManifestInfo(
    string ExtensionId,
    string Publisher,
    string Name,
    string Version,
    string? DisplayName,
    string? Description,
    string EngineVscodeRange,
    string TargetPlatform,
    string? Main,
    string? Browser,
    ExtensionEntryPointKind EntryPointKind,
    IReadOnlyList<string> ActivationEvents,
    IReadOnlyList<string> ExtensionKinds,
    IReadOnlyList<string> ExtensionDependencies,
    IReadOnlyList<string> ExtensionPack,
    IReadOnlyList<string> EnabledApiProposals,
    IReadOnlyList<ExtensionCommandContribution> Commands,
    IReadOnlyList<string> ContributedSections,
    bool HasVsixManifest,
    IReadOnlyList<ExtensionKeybindingContribution>? Keybindings = null,
    IReadOnlyList<ExtensionMenuContribution>? Menus = null,
    IReadOnlyList<ExtensionSubmenuContribution>? Submenus = null,
    IReadOnlyList<ExtensionViewContainerContribution>? ViewContainers = null,
    IReadOnlyList<ExtensionViewContribution>? Views = null,
    IReadOnlyList<ExtensionLanguageServerContribution>? LanguageServers = null,
    WorkbenchLanguagePack? LanguagePack = null,
    IReadOnlyList<ExtensionLanguageContribution>? Languages = null,
    IReadOnlyList<ExtensionGrammarContribution>? Grammars = null,
    IReadOnlyList<ExtensionSemanticTokenTypeContribution>? SemanticTokenTypes = null)
{
    public IReadOnlyList<ExtensionKeybindingContribution> Keybindings { get; init; } = Keybindings ?? [];
    public IReadOnlyList<ExtensionMenuContribution> Menus { get; init; } = Menus ?? [];
    public IReadOnlyList<ExtensionSubmenuContribution> Submenus { get; init; } = Submenus ?? [];
    public IReadOnlyList<ExtensionViewContainerContribution> ViewContainers { get; init; } = ViewContainers ?? [];
    public IReadOnlyList<ExtensionViewContribution> Views { get; init; } = Views ?? [];
    public IReadOnlyList<ExtensionLanguageServerContribution> LanguageServers { get; init; } = LanguageServers ?? [];
    public IReadOnlyList<ExtensionLanguageContribution> Languages { get; init; } = Languages ?? [];
    public IReadOnlyList<ExtensionGrammarContribution> Grammars { get; init; } = Grammars ?? [];
    public IReadOnlyList<ExtensionSemanticTokenTypeContribution> SemanticTokenTypes { get; init; } = SemanticTokenTypes ?? [];

    /// <summary>Optional <c>awa.nativeMain</c> entry (native C# extension host). Independent of <see cref="EntryPointKind"/>.</summary>
    public ExtensionNativeEntryPoint? NativeMain { get; init; }
}

/// <summary>One platform-specific native executable of <c>awa.nativeMain.path</c>.</summary>
/// <param name="TargetPlatform">VS Code target platform (<c>darwin-arm64</c>…) or <c>universal</c> for a single path.</param>
/// <param name="RelativePath">Normalized path inside <c>extension/</c> (forward slashes, no <c>./</c>).</param>
public sealed record ExtensionNativeExecutable(string TargetPlatform, string RelativePath);

/// <summary>Parsed <c>awa.nativeMain</c> declaration of a package.json.</summary>
/// <param name="Executables">Single <c>universal</c> entry for a string path, or one entry per platform for an object map.</param>
/// <param name="Protocol">Minimum Protocol version the executable speaks.</param>
/// <param name="DocumentSync"><c>none</c>, <c>selector</c> or <c>all</c>.</param>
/// <param name="DevCommand">Optional <c>dev.command</c> used only for <c>--native-extension-dev</c> folders.</param>
/// <param name="DevArguments">Arguments of <see cref="DevCommand"/>.</param>
public sealed record ExtensionNativeEntryPoint(
    IReadOnlyList<ExtensionNativeExecutable> Executables,
    int Protocol,
    string DocumentSync,
    string? DevCommand = null,
    IReadOnlyList<string>? DevArguments = null)
{
    /// <summary>Picks the executable for <paramref name="hostTargetPlatform"/>, falling back to <c>universal</c>.</summary>
    public ExtensionNativeExecutable? ResolveFor(string hostTargetPlatform)
    {
        ExtensionNativeExecutable? universal = null;
        foreach (var exe in Executables)
        {
            if (string.Equals(exe.TargetPlatform, hostTargetPlatform, StringComparison.OrdinalIgnoreCase))
                return exe;
            if (string.Equals(exe.TargetPlatform, ExtensionTargetPlatform.Universal, StringComparison.OrdinalIgnoreCase))
                universal = exe;
        }
        return universal;
    }
}

public sealed record VsixArchiveMetrics(
    long ArchiveSizeBytes,
    int EntryCount,
    long TotalUncompressedBytes);

public sealed record VsixInspectionResult(
    bool Succeeded,
    VsixFailureCode FailureCode,
    string? FailureMessage,
    string SourcePath,
    string? PackageSha256,
    VsixArchiveMetrics? Metrics,
    ExtensionManifestInfo? Manifest,
    bool IsCompatibleWithHost,
    IReadOnlyList<ExtensionAvailabilityReason> CompatibilityIssues);

public sealed record InstalledExtensionRollbackInfo(
    string Version,
    string PackageSha256,
    string InstallDirectory,
    string EntryDirectory,
    bool WasEnabled,
    DateTimeOffset InstalledAtUtc);

public sealed record InstalledExtensionDescriptor(
    string ExtensionId,
    string Publisher,
    string Name,
    string Version,
    string? DisplayName,
    string PackageSha256,
    string InstallDirectory,
    string EntryDirectory,
    string? ResolvedMainEntryPath,
    string? ResolvedBrowserEntryPath,
    ExtensionEntryPointKind EntryPointKind,
    ExtensionManifestInfo Manifest,
    IReadOnlyList<ExtensionCommandContribution> Commands,
    bool IsEnabled,
    long Generation,
    ExtensionAvailabilityStatus Availability,
    IReadOnlyList<ExtensionAvailabilityReason> AvailabilityReasons,
    InstalledExtensionRollbackInfo? RollbackTarget,
    DateTimeOffset InstalledAtUtc,
    DateTimeOffset UpdatedAtUtc,
    IReadOnlyList<ExtensionKeybindingContribution>? Keybindings = null,
    IReadOnlyList<ExtensionMenuContribution>? Menus = null,
    IReadOnlyList<ExtensionSubmenuContribution>? Submenus = null)
{
    public IReadOnlyList<ExtensionKeybindingContribution> Keybindings { get; init; } = Keybindings ?? [];
    public IReadOnlyList<ExtensionMenuContribution> Menus { get; init; } = Menus ?? [];
    public IReadOnlyList<ExtensionSubmenuContribution> Submenus { get; init; } = Submenus ?? [];

    public bool IsAvailable => Availability == ExtensionAvailabilityStatus.Available;
    public bool HasNodeMainEntry => ResolvedMainEntryPath is not null;
    public bool IsLanguagePack => Manifest.LanguagePack is not null;
    public bool CanActivateInNodeHost => IsAvailable && HasNodeMainEntry && !IsLanguagePack;

    /// <summary>Absolute path of the <c>awa.nativeMain</c> executable for the current platform, when declared and present.</summary>
    public string? ResolvedNativeEntryPath { get; init; }
    public bool HasNativeMainEntry => ResolvedNativeEntryPath is not null;
    public bool CanActivateInNativeHost => IsAvailable && HasNativeMainEntry && !IsLanguagePack;
}

public sealed record ExtensionCatalogSnapshot(
    string ProfileDirectory,
    long CatalogVersion,
    VsixHostEnvironment HostEnvironment,
    IReadOnlyList<InstalledExtensionDescriptor> Extensions,
    IReadOnlyList<InstalledExtensionDescriptor> AvailableExtensions,
    IReadOnlyList<InstalledExtensionDescriptor> ActivatableNodeExtensions,
    IReadOnlyList<ExtensionCommandContribution> AvailableCommands,
    IReadOnlyList<string> RecoveryNotices,
    IReadOnlyList<ExtensionKeybindingContribution>? AvailableKeybindings = null,
    IReadOnlyList<ExtensionMenuContribution>? AvailableMenus = null,
    IReadOnlyList<ExtensionSubmenuContribution>? AvailableSubmenus = null)
{
    public IReadOnlyList<ExtensionKeybindingContribution> AvailableKeybindings { get; init; } = AvailableKeybindings ?? [];
    public IReadOnlyList<ExtensionMenuContribution> AvailableMenus { get; init; } = AvailableMenus ?? [];
    public IReadOnlyList<ExtensionSubmenuContribution> AvailableSubmenus { get; init; } = AvailableSubmenus ?? [];

    public InstalledExtensionDescriptor? FindExtension(string extensionId)
    {
        if (string.IsNullOrWhiteSpace(extensionId))
            return null;

        var normalized = extensionId.Trim();
        foreach (var ext in Extensions)
        {
            if (string.Equals(ext.ExtensionId, normalized, StringComparison.OrdinalIgnoreCase))
                return ext;
        }
        return null;
    }

    public ExtensionCommandContribution? FindAvailableCommand(string commandId)
    {
        if (string.IsNullOrWhiteSpace(commandId))
            return null;

        foreach (var cmd in AvailableCommands)
        {
            if (string.Equals(cmd.CommandId, commandId, StringComparison.Ordinal))
                return cmd;
        }
        return null;
    }

    public ExtensionSubmenuContribution? FindAvailableSubmenu(string submenuId)
    {
        if (string.IsNullOrWhiteSpace(submenuId))
            return null;

        foreach (var submenu in AvailableSubmenus)
        {
            if (string.Equals(submenu.SubmenuId, submenuId, StringComparison.Ordinal))
                return submenu;
        }
        return null;
    }

    public IReadOnlyList<ExtensionMenuContribution> GetAvailableMenuItems(string menuId)
    {
        if (string.IsNullOrWhiteSpace(menuId))
            return [];

        List<ExtensionMenuContribution>? result = null;
        foreach (var item in AvailableMenus)
        {
            if (string.Equals(item.MenuId, menuId, StringComparison.Ordinal))
            {
                result ??= [];
                result.Add(item);
            }
        }
        return result is null ? [] : result;
    }

    public IReadOnlyList<ExtensionKeybindingContribution> GetAvailableKeybindingsForCommand(string commandId)
    {
        if (string.IsNullOrWhiteSpace(commandId))
            return [];

        List<ExtensionKeybindingContribution>? result = null;
        foreach (var kb in AvailableKeybindings)
        {
            if (string.Equals(kb.CommandId, commandId, StringComparison.Ordinal))
            {
                result ??= [];
                result.Add(kb);
            }
        }
        return result is null ? [] : result;
    }

    public IReadOnlyList<string> GetActivatableEntryDirectories()
        => ActivatableNodeExtensions.Select(static ext => ext.EntryDirectory).ToArray();
}

public sealed record VsixOperationResult(
    bool Succeeded,
    VsixFailureCode FailureCode,
    string? FailureMessage,
    InstalledExtensionDescriptor? Extension,
    ExtensionCatalogSnapshot Snapshot,
    bool WasUpgrade = false,
    bool RolledBack = false,
    string? PreviousVersion = null,
    IReadOnlyList<ExtensionAvailabilityReason>? Issues = null);

/// <summary>
/// Manages local VSIX inspection, safe extraction, profile persistence, explicit enablement,
/// upgrade/rollback, uninstall, and restart recovery.
/// Thread-safety: <see cref="GetSnapshot"/> is safe to call concurrently from any thread (including UI).
/// State-mutating async methods serialize internally and never require a UI synchronization context.
/// </summary>
public interface ILocalExtensionManager
{
    string ProfileDirectory { get; }
    VsixHostEnvironment HostEnvironment { get; }

    /// <summary>
    /// Raised after a committed state change (load/install/upgrade/enable/disable/rollback/uninstall).
    /// Subscriber exceptions do not roll back already committed state.
    /// </summary>
    event Action<ExtensionCatalogSnapshot>? CatalogChanged;

    /// <summary>
    /// Returns the latest immutable catalog snapshot without blocking on disk I/O.
    /// </summary>
    ExtensionCatalogSnapshot GetSnapshot();

    /// <summary>
    /// Loads persisted profile state from disk, performs crash/orphan recovery,
    /// verifies installed files, and recomputes availability.
    /// </summary>
    Task<ExtensionCatalogSnapshot> LoadAsync(CancellationToken cancellation = default);

    /// <summary>
    /// Inspects and security-validates a local .vsix archive without mutating profile state or executing package code.
    /// </summary>
    Task<VsixInspectionResult> InspectVsixAsync(string vsixPath, CancellationToken cancellation = default);

    /// <summary>
    /// Validates, safely extracts, and installs (or upgrades) a local .vsix into the profile.
    /// Does not execute package code. Installed disabled by default unless <see cref="VsixInstallOptions.EnableOnInstall"/> is true.
    /// </summary>
    Task<VsixOperationResult> InstallAsync(
        string vsixPath,
        VsixInstallOptions? options = null,
        CancellationToken cancellation = default);

    /// <summary>
    /// Upgrades an existing extension with a local .vsix, verifying the canonical extension ID matches.
    /// Fails atomically and preserves the previous version if validation, extraction, or commit fails.
    /// </summary>
    Task<VsixOperationResult> UpgradeAsync(
        string extensionId,
        string vsixPath,
        VsixInstallOptions? options = null,
        CancellationToken cancellation = default);

    /// <summary>
    /// Explicitly enables an installed extension in this profile and recalculates availability &amp; commands.
    /// </summary>
    Task<VsixOperationResult> EnableAsync(string extensionId, CancellationToken cancellation = default);

    /// <summary>Enables a verified data-only provider without granting execution trust.</summary>
    Task<VsixOperationResult> EnableLanguagePackAsync(string extensionId, string expectedPackageSha256,
        CancellationToken cancellation = default) => Task.FromResult(new VsixOperationResult(false,
        VsixFailureCode.InvalidLanguagePack, "This extension manager does not support data-only language packs.", null, GetSnapshot()));

    /// <summary>
    /// Explicitly disables an installed extension in this profile and removes its commands/entry from available snapshots.
    /// </summary>
    Task<VsixOperationResult> DisableAsync(string extensionId, CancellationToken cancellation = default);

    /// <summary>
    /// Rolls back an upgraded extension to its retained previous version if available and intact on disk.
    /// </summary>
    Task<VsixOperationResult> RollbackAsync(string extensionId, CancellationToken cancellation = default);

    /// <summary>
    /// Uninstalls an extension from this profile, refreshing dependents and cleaning up package files.
    /// </summary>
    Task<VsixOperationResult> UninstallAsync(
        string extensionId,
        VsixUninstallOptions? options = null,
        CancellationToken cancellation = default);
}

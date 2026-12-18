using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Foundation;

namespace AwA.Code.Core.LanguageServices;

public static class LanguageServerConfigKeys
{
    public const string LanguageServers = "awacode.languageServers";
    public const string CSharpServerBackend = "awacode.csharp.server.backend";
    public const string CSharpServerPath = "awacode.csharp.server.path";
}

/// <summary>
/// C# language server backend selection harmonized with <c>awacode.csharp.server.backend</c>.
/// </summary>
public enum CSharpLanguageServerBackend
{
    Auto = 0,
    Roslyn = 1,
    CSharpLs = 2,
    Custom = 3,
}

/// <summary>
/// Parsed C# language server backend preference from <c>awacode.csharp.server.backend</c> and
/// user/policy-scoped <c>awacode.csharp.server.path</c>.
/// </summary>
public sealed record CSharpServerConfigurationPreference(
    CSharpLanguageServerBackend Backend,
    bool IsExplicitBackend,
    string? RawCustomServerPath);

public enum LanguageServerConfigRejectionReason
{
    None = 0,
    WorkspaceLayerNotAllowed = 1,
    InvalidEntryShape = 2,
    MissingId = 3,
    DuplicateId = 4,
    MissingLanguages = 5,
    MissingCommand = 6,
    CommandNotAbsolutePath = 7,
    CommandContainsTraversal = 8,
    CommandInsideWorkspaceRepository = 9,
    MissingAllowedRoots = 10,
    AllowedRootNotAbsolutePath = 11,
    InvalidArgs = 12,
    InvalidInitializationOptions = 13,
    ShellCommandNotAllowed = 14,
    InvalidEnvironment = 15,
    DisallowedEnvironmentVariable = 16,
    InvalidRootMarkers = 17,
}

public sealed record LanguageServerConfigDiagnostic(
    string? ServerId,
    LanguageServerConfigRejectionReason Reason,
    string? AnonymousTargetId = null);

/// <summary>
/// Validated, user-layer-only language server definition parsed from <c>&lt;profile&gt;/settings.json</c>
/// (<c>awacode.languageServers</c>). Commands are strictly validated as absolute executable paths outside
/// workspace repositories, with explicit argument arrays, explicit authorized root directories, and no shell.
/// </summary>
public sealed record LanguageServerDefinition(
    string Id,
    IReadOnlyList<string> Languages,
    string Command,
    IReadOnlyList<string> Args,
    IReadOnlyList<string> AllowedRoots,
    bool Enabled,
    string? InitializationOptionsJson,
    JsonElement? Settings,
    TimeSpan ShutdownTimeout,
    string ConfigurationHash,
    IReadOnlyDictionary<string, string>? Environment = null,
    IReadOnlyList<string>? RootMarkers = null)
{
    public bool SupportsLanguage(string languageId)
    {
        if (string.IsNullOrWhiteSpace(languageId))
            return false;
        var normalized = languageId.Trim().ToLowerInvariant();
        for (int i = 0; i < Languages.Count; i++)
        {
            if (string.Equals(Languages[i], normalized, StringComparison.Ordinal))
                return true;
        }
        return false;
    }
}

public sealed record LanguageServerConfigResolution(
    IReadOnlyList<LanguageServerDefinition> Definitions,
    IReadOnlyList<LanguageServerConfigDiagnostic> Diagnostics);

/// <summary>
/// Pure, UI-free parser and security policy evaluator for <c>awacode.languageServers</c>.
/// Enforces:
/// 1. User-layer (or managed policy) only — workspace/folder settings can never define or override server commands.
/// 2. Absolute executable path only — rejects PATH bare names, relative paths, traversal segments, and executables inside workspace roots.
/// 3. Explicit <c>args</c> string array (no shell execution).
/// 4. Explicit <c>allowedRoots</c> plus explicit workspace trust (<c>isWorkspaceTrusted == true</c>).
/// </summary>
public static class LanguageServerConfigParser
{
    private const int MaxRealPathCacheEntries = 2048;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    private static readonly ConcurrentDictionary<string, string> DirectoryRealPathCache =
        new(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

    static LanguageServerConfigParser()
    {
        MemoryTrimCoordinator.Shared.RegisterTrimmer("core.realpath_cache", ClearRealPathCache);
    }

    /// <summary>
    /// Clears the bounded directory real-path resolution cache. Automatically invoked by
    /// <see cref="MemoryTrimCoordinator.Shared"/> during memory trim cycles.
    /// </summary>
    public static void ClearRealPathCache() => DirectoryRealPathCache.Clear();

    internal static int RealPathCacheCount => DirectoryRealPathCache.Count;

    private static readonly HashSet<string> DisallowedShellNames =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "sh", "bash", "zsh", "fish", "dash", "ksh", "csh", "tcsh",
        "cmd", "cmd.exe", "powershell", "powershell.exe", "pwsh", "pwsh.exe",
    ];

    private static readonly HashSet<string> DisallowedEnvironmentVariables =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "LD_PRELOAD",
        "LD_AUDIT",
        "LD_LIBRARY_PATH",
        "DOTNET_STARTUP_HOOKS",
        "CORECLR_PROFILER",
        "CORECLR_PROFILER_PATH",
        "NODE_OPTIONS",
        "PYTHONSTARTUP",
        "BASH_ENV",
        "ENV",
        "IFS",
        "ZDOTDIR",
        "GCONV_PATH",
    ];

    private static readonly string[] DisallowedEnvironmentVariablePrefixes =
    [
        "DYLD_",
        "COMPLUS_",
    ];

    public static bool IsDisallowedShellExecutable(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        var fileName = Path.GetFileName(path);
        return !string.IsNullOrEmpty(fileName) && DisallowedShellNames.Contains(fileName);
    }

    public static bool IsValidEnvironmentVariableName(string? name)
    {
        if (string.IsNullOrEmpty(name))
            return false;

        char first = name[0];
        if (!char.IsAsciiLetter(first) && first != '_')
            return false;

        for (int i = 1; i < name.Length; i++)
        {
            char c = name[i];
            if (!char.IsAsciiLetterOrDigit(c) && c != '_')
                return false;
        }

        return true;
    }

    public static bool IsValidEnvironmentVariableValue(string? value) =>
        value is not null && value.IndexOfAny(['\0', '\r', '\n']) < 0;

    public static bool IsDisallowedEnvironmentVariable(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        if (DisallowedEnvironmentVariables.Contains(name))
            return true;

        for (int i = 0; i < DisallowedEnvironmentVariablePrefixes.Length; i++)
        {
            if (name.StartsWith(DisallowedEnvironmentVariablePrefixes[i], StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    public static bool IsValidRootMarker(string? marker)
    {
        if (string.IsNullOrWhiteSpace(marker))
            return false;

        var trimmed = marker.Trim();
        if (trimmed.Length == 0 || trimmed is "." or ".." or "*" or "*.")
            return false;

        if (trimmed.IndexOfAny(['\0', '\r', '\n', '/', '\\', '?']) >= 0)
            return false;

        if (trimmed.Contains("..", StringComparison.Ordinal))
            return false;

        int firstStar = trimmed.IndexOf('*');
        if (firstStar >= 0)
        {
            // Only simple leading suffix wildcards such as "*.csproj" or "*.sln" are permitted.
            if (firstStar != 0 || trimmed.IndexOf('*', 1) >= 0 || trimmed.Length < 2)
                return false;
        }

        return true;
    }

    public static SettingDefinition CreateSettingDefinition() => new(
        Key: LanguageServerConfigKeys.LanguageServers,
        ValueType: ConfigurationValueType.Array | ConfigurationValueType.Object,
        DefaultValue: null,
        Scope: ConfigurationScopeKind.Application,
        RequiresTrust: true,
        RequiresRestart: false,
        OwnerId: "builtin.languageServices",
        OwnerGeneration: 0,
        Description: "User-scoped language server process definitions (absolute command path, args array, explicit allowedRoots).");

    public static SettingDefinition CreateCSharpServerBackendSettingDefinition() => new(
        Key: LanguageServerConfigKeys.CSharpServerBackend,
        ValueType: ConfigurationValueType.String,
        DefaultValue: JsonDocument.Parse("\"auto\"").RootElement.Clone(),
        Scope: ConfigurationScopeKind.Window,
        RequiresTrust: false,
        RequiresRestart: false,
        OwnerId: "builtin.languageServices",
        OwnerGeneration: 0,
        Description: "Preferred C# language server backend (auto, roslyn, csharp-ls, or custom).");

    public static SettingDefinition CreateCSharpServerPathSettingDefinition() => new(
        Key: LanguageServerConfigKeys.CSharpServerPath,
        ValueType: ConfigurationValueType.String,
        DefaultValue: JsonDocument.Parse("\"\"").RootElement.Clone(),
        Scope: ConfigurationScopeKind.Application,
        RequiresTrust: true,
        RequiresRestart: false,
        OwnerId: "builtin.languageServices",
        OwnerGeneration: 0,
        Description: "User-scoped absolute path to a custom C# language server executable.");

    public static CSharpServerConfigurationPreference ReadCSharpServerPreference(ConfigurationSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var backendInspect = snapshot.Inspect(LanguageServerConfigKeys.CSharpServerBackend);
        var backendRaw = backendInspect.PolicyValue
            ?? backendInspect.UserValue
            ?? (snapshot.IsWorkspaceTrusted ? backendInspect.WorkspaceValue : null);
        string? backendText = backendRaw is { ValueKind: JsonValueKind.String }
            ? backendRaw.Value.GetString()?.Trim()
            : null;
        var isExplicit = !string.IsNullOrWhiteSpace(backendText);
        var backend = LanguageServerPresets.ParseCSharpBackend(backendText);

        // Security invariant: executable path is strictly user/policy-layer only, NEVER workspace/folder layer.
        var pathInspect = snapshot.Inspect(LanguageServerConfigKeys.CSharpServerPath);
        var pathRaw = pathInspect.PolicyValue ?? pathInspect.UserValue;
        string? rawCustomPath = pathRaw is { ValueKind: JsonValueKind.String }
            ? pathRaw.Value.GetString()?.Trim()
            : null;
        if (string.IsNullOrWhiteSpace(rawCustomPath))
            rawCustomPath = null;

        return new CSharpServerConfigurationPreference(backend, isExplicit, rawCustomPath);
    }

    internal static bool TryValidateCommandPath(
        string? rawCommand,
        IReadOnlyList<string> canonicalWorkspaceRoots,
        out string canonicalCommand,
        out LanguageServerConfigRejectionReason rejectionReason,
        out string? anonymizedCommand)
    {
        canonicalCommand = string.Empty;
        rejectionReason = LanguageServerConfigRejectionReason.None;
        anonymizedCommand = null;

        if (string.IsNullOrWhiteSpace(rawCommand))
        {
            rejectionReason = LanguageServerConfigRejectionReason.MissingCommand;
            return false;
        }

        var trimmed = rawCommand.Trim();
        anonymizedCommand = DiagnosticSanitizer.AnonymizePath(trimmed);
        if (trimmed.IndexOfAny(['\0', '\r', '\n']) >= 0 || !Path.IsPathFullyQualified(trimmed))
        {
            rejectionReason = LanguageServerConfigRejectionReason.CommandNotAbsolutePath;
            return false;
        }

        if (HasParentTraversalSegment(trimmed))
        {
            rejectionReason = LanguageServerConfigRejectionReason.CommandContainsTraversal;
            return false;
        }

        try
        {
            canonicalCommand = Path.GetFullPath(trimmed);
        }
        catch
        {
            rejectionReason = LanguageServerConfigRejectionReason.CommandNotAbsolutePath;
            return false;
        }

        var resolvedCommand = NormalizePathWithRealTarget(canonicalCommand);
        if (IsDisallowedShellExecutable(canonicalCommand) || IsDisallowedShellExecutable(resolvedCommand))
        {
            rejectionReason = LanguageServerConfigRejectionReason.ShellCommandNotAllowed;
            return false;
        }

        for (int i = 0; i < canonicalWorkspaceRoots.Count; i++)
        {
            if (IsPathEqualOrUnderDirectory(resolvedCommand, canonicalWorkspaceRoots[i]))
            {
                rejectionReason = LanguageServerConfigRejectionReason.CommandInsideWorkspaceRepository;
                return false;
            }
        }

        return true;
    }

    public static LanguageServerConfigResolution ParseFromConfiguration(
        ConfigurationSnapshot snapshot,
        IReadOnlyList<string>? activeWorkspaceRoots = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var inspect = snapshot.Inspect(LanguageServerConfigKeys.LanguageServers);
        var diagnostics = new List<LanguageServerConfigDiagnostic>();
        var roots = activeWorkspaceRoots is { Count: > 0 }
            ? activeWorkspaceRoots
            : snapshot.WorkspaceFolders.Select(static f => f.FullPath).ToArray();

        // Policy overrides User if present; workspace/folder layers are NEVER accepted.
        var raw = inspect.PolicyValue ?? inspect.UserValue;
        List<LanguageServerDefinition> definitions;
        if (raw is { } element && element.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            var baseResolution = ParseElement(element, roots, diagnostics);
            definitions = [.. baseResolution.Definitions];
        }
        else
        {
            definitions = [];
        }

        ApplyCSharpBackendPreference(snapshot, roots, definitions, diagnostics);
        return new LanguageServerConfigResolution(definitions, diagnostics);
    }

    private static void ApplyCSharpBackendPreference(
        ConfigurationSnapshot snapshot,
        IReadOnlyList<string> activeWorkspaceRoots,
        List<LanguageServerDefinition> definitions,
        List<LanguageServerConfigDiagnostic> diagnostics)
    {
        var pref = ReadCSharpServerPreference(snapshot);
        if (!pref.IsExplicitBackend && pref.RawCustomServerPath is null)
            return;

        var canonicalWorkspaceRoots = NormalizeWorkspaceRoots(activeWorkspaceRoots);
        string? validatedCustomPath = null;
        if (pref.RawCustomServerPath is not null)
        {
            if (TryValidateCommandPath(
                    pref.RawCustomServerPath,
                    canonicalWorkspaceRoots,
                    out var canonicalCmd,
                    out var reason,
                    out var anonCmd))
            {
                validatedCustomPath = canonicalCmd;
            }
            else
            {
                diagnostics.Add(new LanguageServerConfigDiagnostic("csharp-custom", reason, anonCmd));
            }
        }

        var normalizedAllowedRoots = BuildNormalizedAllowedRoots(activeWorkspaceRoots);

        if (pref.Backend == CSharpLanguageServerBackend.Custom)
        {
            if (validatedCustomPath is not null)
            {
                var existingIdx = definitions.FindIndex(d =>
                    d.SupportsLanguage("csharp") &&
                    string.Equals(
                        NormalizePathWithRealTarget(d.Command),
                        NormalizePathWithRealTarget(validatedCustomPath),
                        PathComparison));
                if (existingIdx > 0)
                {
                    var match = definitions[existingIdx];
                    definitions.RemoveAt(existingIdx);
                    definitions.Insert(0, match);
                }
                else if (existingIdx < 0 && normalizedAllowedRoots.Count > 0)
                {
                    definitions.Insert(0, BuildSynthesizedCSharpDefinition(
                        id: "csharp-custom",
                        command: validatedCustomPath,
                        args: LanguageServerPresets.CSharpRoslyn.DefaultArgs,
                        allowedRoots: normalizedAllowedRoots,
                        initOptionsJson: LanguageServerPresets.RoslynDefaultInitializationOptionsJson,
                        rootMarkers: LanguageServerPresets.CSharpRoslyn.RootMarkers));
                }
            }
            else
            {
                PrioritizeCSharpDefinitions(definitions, static d =>
                    string.Equals(d.Id, "custom", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(d.Id, "csharp-custom", StringComparison.OrdinalIgnoreCase));
            }

            return;
        }

        if (pref.Backend == CSharpLanguageServerBackend.Roslyn)
        {
            var hasRoslyn = definitions.Any(LanguageServerPresets.IsRoslynServer);
            if (!hasRoslyn && validatedCustomPath is not null && normalizedAllowedRoots.Count > 0)
            {
                definitions.Insert(0, BuildSynthesizedCSharpDefinition(
                    id: LanguageServerPresets.CSharpRoslyn.Id,
                    command: validatedCustomPath,
                    args: LanguageServerPresets.CSharpRoslyn.DefaultArgs,
                    allowedRoots: normalizedAllowedRoots,
                    initOptionsJson: LanguageServerPresets.RoslynDefaultInitializationOptionsJson,
                    rootMarkers: LanguageServerPresets.CSharpRoslyn.RootMarkers));
            }

            PrioritizeCSharpDefinitions(definitions, LanguageServerPresets.IsRoslynServer);
            return;
        }

        if (pref.Backend == CSharpLanguageServerBackend.CSharpLs)
        {
            var hasCSharpLs = definitions.Any(LanguageServerPresets.IsCSharpLsServer);
            if (!hasCSharpLs && validatedCustomPath is not null && normalizedAllowedRoots.Count > 0)
            {
                definitions.Insert(0, BuildSynthesizedCSharpDefinition(
                    id: LanguageServerPresets.CSharpLs.Id,
                    command: validatedCustomPath,
                    args: LanguageServerPresets.CSharpLs.DefaultArgs,
                    allowedRoots: normalizedAllowedRoots,
                    initOptionsJson: null,
                    rootMarkers: LanguageServerPresets.CSharpLs.RootMarkers));
            }

            PrioritizeCSharpDefinitions(definitions, LanguageServerPresets.IsCSharpLsServer);
            return;
        }

        // Auto: prefer Roslyn over csharp-ls when both are configured.
        PrioritizeCSharpDefinitions(definitions, LanguageServerPresets.IsRoslynServer);
    }

    private static void PrioritizeCSharpDefinitions(
        List<LanguageServerDefinition> definitions,
        Func<LanguageServerDefinition, bool> isPreferred)
    {
        if (definitions.Count < 2)
            return;

        var preferred = new List<LanguageServerDefinition>();
        var others = new List<LanguageServerDefinition>();
        for (int i = 0; i < definitions.Count; i++)
        {
            var def = definitions[i];
            if (def.SupportsLanguage("csharp") && isPreferred(def))
                preferred.Add(def);
            else
                others.Add(def);
        }

        if (preferred.Count == 0)
            return;

        definitions.Clear();
        definitions.AddRange(preferred);
        definitions.AddRange(others);
    }

    private static List<string> BuildNormalizedAllowedRoots(IReadOnlyList<string> activeWorkspaceRoots)
    {
        var result = new List<string>(activeWorkspaceRoots.Count);
        var comparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        for (int i = 0; i < activeWorkspaceRoots.Count; i++)
        {
            var rawRoot = activeWorkspaceRoots[i];
            if (string.IsNullOrWhiteSpace(rawRoot))
                continue;
            var trimmed = rawRoot.Trim();
            if (trimmed.IndexOfAny(['\0', '\r', '\n']) >= 0 ||
                !Path.IsPathFullyQualified(trimmed) ||
                HasParentTraversalSegment(trimmed))
            {
                continue;
            }

            try
            {
                var full = Path.GetFullPath(trimmed).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (!result.Contains(full, comparer))
                    result.Add(full);
            }
            catch
            {
            }
        }

        return result;
    }

    /// <summary>
    /// Builds a definition for a language server an extension registered at runtime. The command gets the same checks as
    /// user-configured servers (absolute, no traversal, no shell, outside every workspace root) and the environment the
    /// same allow-list. The definition id is <c>&lt;extensionId&gt;/&lt;id&gt;</c> so it cannot collide with user entries.
    /// </summary>
    public static bool TryBuildExtensionDefinition(
        string extensionId,
        string id,
        IReadOnlyList<string> languages,
        string command,
        IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string>? environment,
        string? initializationOptionsJson,
        IReadOnlyList<string>? rootMarkers,
        IReadOnlyList<string> activeWorkspaceRoots,
        out LanguageServerDefinition? definition,
        out LanguageServerConfigRejectionReason rejectionReason)
    {
        definition = null;
        if (string.IsNullOrWhiteSpace(extensionId) || string.IsNullOrWhiteSpace(id))
        {
            rejectionReason = LanguageServerConfigRejectionReason.MissingId;
            return false;
        }
        if (languages.Count == 0 || languages.All(string.IsNullOrWhiteSpace))
        {
            rejectionReason = LanguageServerConfigRejectionReason.MissingLanguages;
            return false;
        }

        var roots = BuildNormalizedAllowedRoots(activeWorkspaceRoots);
        if (!TryValidateCommandPath(command, roots, out var canonicalCommand, out rejectionReason, out _))
            return false;
        if (!File.Exists(canonicalCommand))
        {
            rejectionReason = LanguageServerConfigRejectionReason.CommandNotAbsolutePath;
            return false;
        }

        if (environment is { Count: > 0 })
        {
            foreach (var (key, value) in environment)
            {
                if (!IsValidEnvironmentVariableName(key) || !IsValidEnvironmentVariableValue(value))
                {
                    rejectionReason = LanguageServerConfigRejectionReason.InvalidEnvironment;
                    return false;
                }
                if (IsDisallowedEnvironmentVariable(key))
                {
                    rejectionReason = LanguageServerConfigRejectionReason.DisallowedEnvironmentVariable;
                    return false;
                }
            }
        }

        var normalizedLanguages = languages
            .Where(static l => !string.IsNullOrWhiteSpace(l))
            .Select(static l => l.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var definitionId = extensionId.Trim().ToLowerInvariant() + "/" + id.Trim();
        var configHash = ComputeConfigHash(
            definitionId,
            normalizedLanguages,
            canonicalCommand,
            args,
            roots,
            enabled: true,
            initializationOptionsJson,
            settings: null,
            environment,
            rootMarkers);
        definition = new LanguageServerDefinition(
            Id: definitionId,
            Languages: normalizedLanguages,
            Command: canonicalCommand,
            Args: args,
            AllowedRoots: roots,
            Enabled: true,
            InitializationOptionsJson: initializationOptionsJson,
            Settings: null,
            ShutdownTimeout: TimeSpan.FromSeconds(5),
            ConfigurationHash: configHash,
            Environment: environment,
            RootMarkers: rootMarkers);
        rejectionReason = LanguageServerConfigRejectionReason.None;
        return true;
    }

    private static LanguageServerDefinition BuildSynthesizedCSharpDefinition(
        string id,
        string command,
        IReadOnlyList<string> args,
        IReadOnlyList<string> allowedRoots,
        string? initOptionsJson,
        IReadOnlyList<string>? rootMarkers)
    {
        IReadOnlyList<string> languages = ["csharp"];
        var configHash = ComputeConfigHash(
            id,
            languages,
            command,
            args,
            allowedRoots,
            enabled: true,
            initOptionsJson,
            settings: null,
            environment: null,
            rootMarkers);
        return new LanguageServerDefinition(
            Id: id,
            Languages: languages,
            Command: command,
            Args: args,
            AllowedRoots: allowedRoots,
            Enabled: true,
            InitializationOptionsJson: initOptionsJson,
            Settings: null,
            ShutdownTimeout: TimeSpan.FromSeconds(5),
            ConfigurationHash: configHash,
            Environment: null,
            RootMarkers: rootMarkers);
    }

    public static LanguageServerConfigResolution ParseElement(
        JsonElement element,
        IReadOnlyList<string>? activeWorkspaceRoots = null,
        List<LanguageServerConfigDiagnostic>? existingDiagnostics = null)
    {
        var diagnostics = existingDiagnostics ?? [];
        var definitions = new List<LanguageServerDefinition>();
        HashSet<string> seenIds = [with(StringComparer.OrdinalIgnoreCase)];
        var canonicalWorkspaceRoots = NormalizeWorkspaceRoots(activeWorkspaceRoots);

        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    diagnostics.Add(new LanguageServerConfigDiagnostic(null, LanguageServerConfigRejectionReason.InvalidEntryShape));
                    continue;
                }

                string? explicitId = item.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String
                    ? idProp.GetString()?.Trim()
                    : null;
                TryParseSingleEntry(explicitId, item, canonicalWorkspaceRoots, seenIds, definitions, diagnostics);
            }
        }
        else if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in element.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object)
                {
                    diagnostics.Add(new LanguageServerConfigDiagnostic(prop.Name, LanguageServerConfigRejectionReason.InvalidEntryShape));
                    continue;
                }

                var entryId = prop.Value.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(idProp.GetString())
                    ? idProp.GetString()!.Trim()
                    : prop.Name.Trim();
                TryParseSingleEntry(entryId, prop.Value, canonicalWorkspaceRoots, seenIds, definitions, diagnostics);
            }
        }
        else
        {
            diagnostics.Add(new LanguageServerConfigDiagnostic(null, LanguageServerConfigRejectionReason.InvalidEntryShape));
        }

        return new LanguageServerConfigResolution(definitions, diagnostics);
    }

    public static bool IsRootAuthorized(
        LanguageServerDefinition definition,
        string? workspaceRootPath,
        bool isWorkspaceTrusted)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (!definition.Enabled || !isWorkspaceTrusted || string.IsNullOrWhiteSpace(workspaceRootPath))
            return false;

        var candidate = NormalizePathWithRealTarget(workspaceRootPath);
        for (int i = 0; i < definition.AllowedRoots.Count; i++)
        {
            var allowed = NormalizePathWithRealTarget(definition.AllowedRoots[i]);
            if (IsPathEqualOrUnderDirectory(candidate, allowed))
                return true;
        }
        return false;
    }

    public static LanguageServerDefinition? ResolvePrimaryServer(
        IReadOnlyList<LanguageServerDefinition> definitions,
        string languageId,
        string? workspaceRootPath,
        bool isWorkspaceTrusted)
    {
        if (!isWorkspaceTrusted || string.IsNullOrWhiteSpace(languageId) || string.IsNullOrWhiteSpace(workspaceRootPath))
            return null;

        for (int i = 0; i < definitions.Count; i++)
        {
            var def = definitions[i];
            if (!def.Enabled || !def.SupportsLanguage(languageId))
                continue;
            if (IsRootAuthorized(def, workspaceRootPath, isWorkspaceTrusted))
                return def;
        }

        return null;
    }

    private static void TryParseSingleEntry(
        string? id,
        JsonElement obj,
        IReadOnlyList<string> canonicalWorkspaceRoots,
        HashSet<string> seenIds,
        List<LanguageServerDefinition> definitions,
        List<LanguageServerConfigDiagnostic> diagnostics)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            diagnostics.Add(new LanguageServerConfigDiagnostic(null, LanguageServerConfigRejectionReason.MissingId));
            return;
        }

        var safeId = DiagnosticSanitizer.SanitizeToken(id) ?? id;
        if (!seenIds.Add(id))
        {
            diagnostics.Add(new LanguageServerConfigDiagnostic(safeId, LanguageServerConfigRejectionReason.DuplicateId));
            return;
        }

        bool enabled = !obj.TryGetProperty("enabled", out var enabledProp) || enabledProp.ValueKind != JsonValueKind.False;

        // Languages: canonical "languages", graceful fallback "languageIds".
        JsonElement langsProp = default;
        bool hasLangs = (obj.TryGetProperty("languages", out langsProp) || obj.TryGetProperty("languageIds", out langsProp)) &&
                        langsProp.ValueKind == JsonValueKind.Array;
        var languages = new List<string>();
        if (hasLangs)
        {
            foreach (var item in langsProp.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                {
                    var normalized = item.GetString()!.Trim().ToLowerInvariant();
                    if (!languages.Contains(normalized, StringComparer.Ordinal))
                        languages.Add(normalized);
                }
            }
        }

        if (languages.Count == 0)
        {
            diagnostics.Add(new LanguageServerConfigDiagnostic(safeId, LanguageServerConfigRejectionReason.MissingLanguages));
            return;
        }

        // Command: MUST be an absolute path, no traversal, outside workspace repositories, never PATH lookup.
        if (!obj.TryGetProperty("command", out var cmdProp) || cmdProp.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(cmdProp.GetString()))
        {
            diagnostics.Add(new LanguageServerConfigDiagnostic(safeId, LanguageServerConfigRejectionReason.MissingCommand));
            return;
        }

        var rawCommand = cmdProp.GetString()!.Trim();
        var anonCmdId = DiagnosticSanitizer.AnonymizePath(rawCommand);
        if (rawCommand.IndexOfAny(['\0', '\r', '\n']) >= 0 || !Path.IsPathFullyQualified(rawCommand))
        {
            diagnostics.Add(new LanguageServerConfigDiagnostic(safeId, LanguageServerConfigRejectionReason.CommandNotAbsolutePath, anonCmdId));
            return;
        }

        if (HasParentTraversalSegment(rawCommand))
        {
            diagnostics.Add(new LanguageServerConfigDiagnostic(safeId, LanguageServerConfigRejectionReason.CommandContainsTraversal, anonCmdId));
            return;
        }

        string canonicalCommand;
        try
        {
            canonicalCommand = Path.GetFullPath(rawCommand);
        }
        catch
        {
            diagnostics.Add(new LanguageServerConfigDiagnostic(safeId, LanguageServerConfigRejectionReason.CommandNotAbsolutePath, anonCmdId));
            return;
        }

        var resolvedCommand = NormalizePathWithRealTarget(canonicalCommand);
        if (IsDisallowedShellExecutable(canonicalCommand) || IsDisallowedShellExecutable(resolvedCommand))
        {
            diagnostics.Add(new LanguageServerConfigDiagnostic(safeId, LanguageServerConfigRejectionReason.ShellCommandNotAllowed, anonCmdId));
            return;
        }
        for (int i = 0; i < canonicalWorkspaceRoots.Count; i++)
        {
            if (IsPathEqualOrUnderDirectory(resolvedCommand, canonicalWorkspaceRoots[i]))
            {
                diagnostics.Add(new LanguageServerConfigDiagnostic(safeId, LanguageServerConfigRejectionReason.CommandInsideWorkspaceRepository, anonCmdId));
                return;
            }
        }

        // Args: optional string[] (strictly strings, never shell command string).
        var args = new List<string>();
        if (obj.TryGetProperty("args", out var argsProp) && argsProp.ValueKind != JsonValueKind.Null)
        {
            if (argsProp.ValueKind != JsonValueKind.Array)
            {
                diagnostics.Add(new LanguageServerConfigDiagnostic(safeId, LanguageServerConfigRejectionReason.InvalidArgs));
                return;
            }

            foreach (var argItem in argsProp.EnumerateArray())
            {
                if (argItem.ValueKind != JsonValueKind.String)
                {
                    diagnostics.Add(new LanguageServerConfigDiagnostic(safeId, LanguageServerConfigRejectionReason.InvalidArgs));
                    return;
                }
                args.Add(argItem.GetString()!);
            }
        }

        // AllowedRoots: REQUIRED non-empty array of absolute directory paths.
        var allowedRoots = new List<string>();
        if (!obj.TryGetProperty("allowedRoots", out var rootsProp) || rootsProp.ValueKind != JsonValueKind.Array)
        {
            diagnostics.Add(new LanguageServerConfigDiagnostic(safeId, LanguageServerConfigRejectionReason.MissingAllowedRoots));
            return;
        }

        foreach (var rootItem in rootsProp.EnumerateArray())
        {
            if (rootItem.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(rootItem.GetString()))
            {
                diagnostics.Add(new LanguageServerConfigDiagnostic(safeId, LanguageServerConfigRejectionReason.AllowedRootNotAbsolutePath));
                return;
            }

            var rawRoot = rootItem.GetString()!.Trim();
            if (!Path.IsPathFullyQualified(rawRoot) || HasParentTraversalSegment(rawRoot))
            {
                diagnostics.Add(new LanguageServerConfigDiagnostic(safeId, LanguageServerConfigRejectionReason.AllowedRootNotAbsolutePath, DiagnosticSanitizer.AnonymizePath(rawRoot)));
                return;
            }

            string fullRoot;
            try
            {
                fullRoot = Path.GetFullPath(rawRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                diagnostics.Add(new LanguageServerConfigDiagnostic(safeId, LanguageServerConfigRejectionReason.AllowedRootNotAbsolutePath));
                return;
            }

            if (!allowedRoots.Contains(fullRoot, OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase))
                allowedRoots.Add(fullRoot);
        }

        if (allowedRoots.Count == 0)
        {
            diagnostics.Add(new LanguageServerConfigDiagnostic(safeId, LanguageServerConfigRejectionReason.MissingAllowedRoots));
            return;
        }

        string? initOptionsJson = null;
        if (obj.TryGetProperty("initializationOptions", out var initProp) && initProp.ValueKind != JsonValueKind.Null)
        {
            if (initProp.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            {
                diagnostics.Add(new LanguageServerConfigDiagnostic(safeId, LanguageServerConfigRejectionReason.InvalidInitializationOptions));
                return;
            }
            initOptionsJson = initProp.GetRawText();
        }

        JsonElement? serverSettings = null;
        if (obj.TryGetProperty("settings", out var settingsProp) && settingsProp.ValueKind == JsonValueKind.Object)
            serverSettings = settingsProp.Clone();

        IReadOnlyDictionary<string, string>? environment = null;
        if (obj.TryGetProperty("env", out var envProp) && envProp.ValueKind != JsonValueKind.Null)
        {
            if (envProp.ValueKind != JsonValueKind.Object)
            {
                diagnostics.Add(new LanguageServerConfigDiagnostic(safeId, LanguageServerConfigRejectionReason.InvalidEnvironment));
                return;
            }

            var envMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var envEntry in envProp.EnumerateObject())
            {
                var key = envEntry.Name;
                if (!IsValidEnvironmentVariableName(key))
                {
                    diagnostics.Add(new LanguageServerConfigDiagnostic(safeId, LanguageServerConfigRejectionReason.InvalidEnvironment));
                    return;
                }

                var safeKey = DiagnosticSanitizer.SanitizeToken(key);
                if (IsDisallowedEnvironmentVariable(key))
                {
                    diagnostics.Add(new LanguageServerConfigDiagnostic(safeId, LanguageServerConfigRejectionReason.DisallowedEnvironmentVariable, safeKey));
                    return;
                }

                if (envEntry.Value.ValueKind != JsonValueKind.String)
                {
                    diagnostics.Add(new LanguageServerConfigDiagnostic(safeId, LanguageServerConfigRejectionReason.InvalidEnvironment, safeKey));
                    return;
                }

                var val = envEntry.Value.GetString();
                if (!IsValidEnvironmentVariableValue(val))
                {
                    diagnostics.Add(new LanguageServerConfigDiagnostic(safeId, LanguageServerConfigRejectionReason.InvalidEnvironment, safeKey));
                    return;
                }

                if (!envMap.TryAdd(key, val!))
                {
                    diagnostics.Add(new LanguageServerConfigDiagnostic(safeId, LanguageServerConfigRejectionReason.InvalidEnvironment, safeKey));
                    return;
                }
            }

            if (envMap.Count > 0)
                environment = envMap.AsReadOnly();
        }

        IReadOnlyList<string>? rootMarkers = null;
        if (obj.TryGetProperty("rootMarkers", out var markersProp) && markersProp.ValueKind != JsonValueKind.Null)
        {
            if (markersProp.ValueKind != JsonValueKind.Array)
            {
                diagnostics.Add(new LanguageServerConfigDiagnostic(safeId, LanguageServerConfigRejectionReason.InvalidRootMarkers));
                return;
            }

            var markerList = new List<string>();
            var markerComparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
            foreach (var markerItem in markersProp.EnumerateArray())
            {
                if (markerItem.ValueKind != JsonValueKind.String)
                {
                    diagnostics.Add(new LanguageServerConfigDiagnostic(safeId, LanguageServerConfigRejectionReason.InvalidRootMarkers));
                    return;
                }

                var rawMarker = markerItem.GetString()?.Trim();
                if (!IsValidRootMarker(rawMarker))
                {
                    diagnostics.Add(new LanguageServerConfigDiagnostic(safeId, LanguageServerConfigRejectionReason.InvalidRootMarkers));
                    return;
                }

                if (!markerList.Contains(rawMarker!, markerComparer))
                    markerList.Add(rawMarker!);
            }

            if (markerList.Count > 0)
                rootMarkers = markerList.AsReadOnly();
        }

        var shutdownTimeout = TimeSpan.FromSeconds(5);
        if (obj.TryGetProperty("shutdownTimeoutMs", out var timeoutProp) &&
            timeoutProp.ValueKind == JsonValueKind.Number &&
            timeoutProp.TryGetInt32(out var ms) &&
            ms is >= 200 and <= 60_000)
        {
            shutdownTimeout = TimeSpan.FromMilliseconds(ms);
        }

        var configHash = ComputeConfigHash(
            id,
            languages,
            canonicalCommand,
            args,
            allowedRoots,
            enabled,
            initOptionsJson,
            serverSettings,
            environment,
            rootMarkers);
        definitions.Add(new LanguageServerDefinition(
            Id: id,
            Languages: languages,
            Command: canonicalCommand,
            Args: args,
            AllowedRoots: allowedRoots,
            Enabled: enabled,
            InitializationOptionsJson: initOptionsJson,
            Settings: serverSettings,
            ShutdownTimeout: shutdownTimeout,
            ConfigurationHash: configHash,
            Environment: environment,
            RootMarkers: rootMarkers));
    }

    private static string ComputeConfigHash(
        string id,
        IReadOnlyList<string> languages,
        string command,
        IReadOnlyList<string> args,
        IReadOnlyList<string> allowedRoots,
        bool enabled,
        string? initOptionsJson,
        JsonElement? settings,
        IReadOnlyDictionary<string, string>? environment,
        IReadOnlyList<string>? rootMarkers)
    {
        var sb = new StringBuilder();
        sb.Append(id).Append('|').Append(enabled ? '1' : '0').Append('|').Append(command).Append('|');
        foreach (var l in languages) sb.Append(l).Append(',');
        sb.Append('|');
        foreach (var a in args) sb.Append(a).Append('\0');
        sb.Append('|');
        foreach (var r in allowedRoots) sb.Append(r).Append('\0');
        sb.Append('|').Append(initOptionsJson ?? string.Empty);
        sb.Append('|').Append(settings?.GetRawText() ?? string.Empty);
        sb.Append('|');
        if (environment is { Count: > 0 })
        {
            foreach (var entry in environment.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
                sb.Append(entry.Key).Append('=').Append(entry.Value).Append('\0');
        }
        sb.Append('|');
        if (rootMarkers is { Count: > 0 })
        {
            foreach (var marker in rootMarkers)
                sb.Append(marker).Append('\0');
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    private static IReadOnlyList<string> NormalizeWorkspaceRoots(IReadOnlyList<string>? roots)
    {
        if (roots is null || roots.Count == 0)
            return [];

        var list = new List<string>(roots.Count);
        for (int i = 0; i < roots.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(roots[i]))
                continue;
            try
            {
                list.Add(NormalizePathWithRealTarget(roots[i]));
            }
            catch
            {
            }
        }
        return list;
    }

    internal static bool HasParentTraversalSegment(string path)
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

    public static string NormalizePathWithRealTarget(string path)
    {
        var full = Path.GetFullPath(path);
        var resolved = TryResolveRealPath(full) ?? full;
        var sep = Path.DirectorySeparatorChar;
        resolved = sep == '\\' ? resolved.Replace('/', '\\') : resolved.Replace('\\', '/');
        return resolved.Length > 1 ? resolved.TrimEnd(sep) : resolved;
    }

    private static void CacheDirectoryRealPath(string rawDirectoryKey, string resolvedDirectory)
    {
        if (DirectoryRealPathCache.Count >= MaxRealPathCacheEntries)
            DirectoryRealPathCache.Clear();
        DirectoryRealPathCache[rawDirectoryKey] = resolvedDirectory;
    }

    private static string? TryResolveRealPath(string fullPath, int depth = 0)
    {
        if (depth > 16)
            return ResolveAncestorSymlinks(fullPath);

        try
        {
            var root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrEmpty(root))
                return null;

            string lookupKey = fullPath.Length > root.Length
                ? fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                : fullPath;

            if (lookupKey.Length <= root.Length)
                return root;

            // Fast path 1: exact existing directory hit.
            if (DirectoryRealPathCache.TryGetValue(lookupKey, out var cachedDir))
            {
                if (Directory.Exists(lookupKey) &&
                    (string.Equals(cachedDir, lookupKey, PathComparison) || Directory.Exists(cachedDir)))
                {
                    return cachedDir;
                }

                DirectoryRealPathCache.TryRemove(lookupKey, out _);
            }

            // Fast path 2: existing parent directory hit (avoids walking ancestor segments for leaf files/dirs).
            var parentDir = Path.GetDirectoryName(lookupKey);
            var leafName = Path.GetFileName(lookupKey);
            if (!string.IsNullOrEmpty(parentDir) &&
                !string.IsNullOrEmpty(leafName) &&
                DirectoryRealPathCache.TryGetValue(parentDir, out var cachedParent))
            {
                if (Directory.Exists(cachedParent))
                {
                    var candidate = Path.Combine(cachedParent, leafName);
                    if (File.Exists(candidate))
                    {
                        var fileInfo = new FileInfo(candidate);
                        if (fileInfo.ResolveLinkTarget(returnFinalTarget: true) is { } fileTarget)
                            return TryResolveRealPath(Path.GetFullPath(fileTarget.FullName), depth + 1);
                        return ResolveAncestorSymlinks(candidate);
                    }

                    if (Directory.Exists(candidate))
                    {
                        var dirInfo = new DirectoryInfo(candidate);
                        if (dirInfo.ResolveLinkTarget(returnFinalTarget: true) is { } dirTarget)
                        {
                            var resolvedTarget = TryResolveRealPath(Path.GetFullPath(dirTarget.FullName), depth + 1)
                                ?? Path.GetFullPath(dirTarget.FullName);
                            CacheDirectoryRealPath(lookupKey, resolvedTarget);
                            return resolvedTarget;
                        }

                        var resolvedCandidate = ResolveAncestorSymlinks(candidate);
                        CacheDirectoryRealPath(lookupKey, resolvedCandidate);
                        return resolvedCandidate;
                    }

                    if (Directory.Exists(parentDir))
                        return ResolveAncestorSymlinks(candidate);
                }

                DirectoryRealPathCache.TryRemove(parentDir, out _);
            }

            // If this path is not itself an existing directory, resolve and cache its parent directory first
            // so sibling files in the same directory get O(1) hits without repeated ancestor walks.
            if (!Directory.Exists(lookupKey) && !string.IsNullOrEmpty(parentDir) && !string.IsNullOrEmpty(leafName))
            {
                var resolvedParent = TryResolveRealPath(parentDir, depth + 1) ?? parentDir;
                var candidate = Path.Combine(resolvedParent, leafName);
                if (File.Exists(candidate))
                {
                    var fileInfo = new FileInfo(candidate);
                    if (fileInfo.ResolveLinkTarget(returnFinalTarget: true) is { } fileTarget)
                        return TryResolveRealPath(Path.GetFullPath(fileTarget.FullName), depth + 1);
                }

                return ResolveAncestorSymlinks(candidate);
            }

            var remainder = lookupKey[root.Length..];
            var segments = remainder.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);
            var current = root;
            for (int i = 0; i < segments.Length; i++)
            {
                current = Path.Combine(current, segments[i]);
                if (Directory.Exists(current))
                {
                    var dirInfo = new DirectoryInfo(current);
                    if (dirInfo.ResolveLinkTarget(returnFinalTarget: true) is { } target)
                    {
                        var rebuilt = i + 1 < segments.Length
                            ? Path.Combine([target.FullName, .. segments[(i + 1)..]])
                            : target.FullName;
                        var resolvedViaLink = TryResolveRealPath(Path.GetFullPath(rebuilt), depth + 1);
                        if (resolvedViaLink is not null && Directory.Exists(lookupKey))
                            CacheDirectoryRealPath(lookupKey, resolvedViaLink);
                        return resolvedViaLink;
                    }
                }
                else if (i == segments.Length - 1 && File.Exists(current))
                {
                    var fileInfo = new FileInfo(current);
                    if (fileInfo.ResolveLinkTarget(returnFinalTarget: true) is { } target)
                        return TryResolveRealPath(Path.GetFullPath(target.FullName), depth + 1);
                }
            }

            var resolved = ResolveAncestorSymlinks(current);
            if (Directory.Exists(lookupKey))
                CacheDirectoryRealPath(lookupKey, resolved);
            return resolved;
        }
        catch
        {
            return null;
        }
    }

    private static string ResolveAncestorSymlinks(string path)
    {
        // Fast path for macOS /var -> /private/var and /tmp -> /private/tmp.
        if (OperatingSystem.IsMacOS())
        {
            if (path.Equals("/var", StringComparison.OrdinalIgnoreCase) || path.StartsWith("/var/", StringComparison.OrdinalIgnoreCase))
                return "/private" + path;
            if (path.Equals("/tmp", StringComparison.OrdinalIgnoreCase) || path.StartsWith("/tmp/", StringComparison.OrdinalIgnoreCase))
                return "/private" + path;
        }
        return path;
    }

    public static bool IsPathEqualOrUnderDirectory(string candidateNormalized, string directoryNormalized)
    {
        if (string.Equals(candidateNormalized, directoryNormalized, PathComparison))
            return true;

        var sep = Path.DirectorySeparatorChar;
        var prefix = directoryNormalized.EndsWith(sep) ? directoryNormalized : directoryNormalized + sep;
        return candidateNormalized.StartsWith(prefix, PathComparison);
    }
}

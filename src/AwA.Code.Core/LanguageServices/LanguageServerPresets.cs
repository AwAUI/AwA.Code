using System.Text;
using System.Text.Json;
using AwA.Code.Core.Configuration;

namespace AwA.Code.Core.LanguageServices;

/// <summary>
/// Read-only metadata preset describing a well-known language server profile.
/// Presets never auto-execute repository commands or bypass user-layer absolute-path / allowedRoots policy.
/// </summary>
public sealed record LanguageServerPreset(
    string Id,
    string DisplayName,
    IReadOnlyList<string> Languages,
    IReadOnlyList<string> DefaultArgs,
    IReadOnlyList<string> RootMarkers,
    string RecommendedExecutableHint,
    IReadOnlyList<string>? RecommendedEnvironmentVariables = null,
    string? Notes = null,
    string? DefaultInitializationOptionsJson = null);

/// <summary>
/// Result of resolving <c>awacode.csharp.server.backend</c> (<c>auto</c> | <c>roslyn</c> | <c>csharp-ls</c> | <c>custom</c>)
/// and user/policy-scoped <c>awacode.csharp.server.path</c> against standard C# language server presets.
/// </summary>
public sealed record CSharpBackendPresetResolution(
    CSharpLanguageServerBackend Backend,
    LanguageServerPreset? PrimaryPreset,
    IReadOnlyList<LanguageServerPreset> OrderedPresets,
    string? CustomServerPath,
    LanguageServerConfigRejectionReason CustomPathRejectionReason = LanguageServerConfigRejectionReason.None);

/// <summary>
/// Pure read-only catalog of standard multi-language LSP profiles (TypeScript/JavaScript, Python, C#, C/C++),
/// user settings example builders, and workspace-bounded project root resolution.
/// </summary>
public static class LanguageServerPresets
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    private static readonly JsonElement RoslynDefaultSettingsObject = BuildRoslynDefaultSettingsElement();

    /// <summary>
    /// Default Roslyn Language Server initialization options JSON enabling decompilation / metadata-as-source,
    /// full-solution background analysis, inlay hints (<c>csharp|inlay_hints.*</c>), and CodeLens (<c>csharp|code_lens.*</c>).
    /// Built without reflection using <see cref="Utf8JsonWriter"/>.
    /// </summary>
    public static string RoslynDefaultInitializationOptionsJson { get; } = RoslynDefaultSettingsObject.GetRawText();

    public static LanguageServerPreset TypeScript { get; } = new(
        Id: "typescript",
        DisplayName: "TypeScript / JavaScript Language Server",
        Languages: ["typescript", "typescriptreact", "javascript", "javascriptreact"],
        DefaultArgs: ["--stdio"],
        RootMarkers: ["tsconfig.json", "jsconfig.json", "package.json"],
        RecommendedExecutableHint: "typescript-language-server",
        RecommendedEnvironmentVariables: ["PATH", "NODE_PATH"],
        Notes: "Requires an explicitly installed absolute path to typescript-language-server outside the workspace repository.");

    public static LanguageServerPreset Python { get; } = new(
        Id: "pyright",
        DisplayName: "Python Language Server (Pyright / BasedPyright)",
        Languages: ["python"],
        DefaultArgs: ["--stdio"],
        RootMarkers: ["pyrightconfig.json", "pyproject.toml", "setup.py", "setup.cfg", "requirements.txt"],
        RecommendedExecutableHint: "pyright-langserver",
        RecommendedEnvironmentVariables: ["VIRTUAL_ENV", "PATH", "PYTHONPATH"],
        Notes: "Configure VIRTUAL_ENV in env if targeting a specific Python virtual environment.");

    public static LanguageServerPreset CSharpLs { get; } = new(
        Id: "csharp-ls",
        DisplayName: "C# Language Server (csharp-ls)",
        Languages: ["csharp"],
        DefaultArgs: [],
        RootMarkers: ["*.slnx", "*.sln", "*.csproj", "global.json"],
        RecommendedExecutableHint: "csharp-ls",
        RecommendedEnvironmentVariables: ["DOTNET_ROOT", "PATH"],
        Notes: "Configure DOTNET_ROOT in env when dotnet is installed outside default system paths. Supports csharp/metadata decompilation.");

    public static LanguageServerPreset CSharpRoslyn { get; } = new(
        Id: "roslyn",
        DisplayName: "C# Language Server (Roslyn)",
        Languages: ["csharp"],
        DefaultArgs: ["--stdio"],
        RootMarkers: ["*.slnx", "*.sln", "*.csproj", "global.json"],
        RecommendedExecutableHint: "Microsoft.CodeAnalysis.LanguageServer",
        RecommendedEnvironmentVariables: ["DOTNET_ROOT", "PATH"],
        Notes: "Use the absolute path to Microsoft.CodeAnalysis.LanguageServer with --stdio and optional --logLevel / --extensionLogDirectory arguments.",
        DefaultInitializationOptionsJson: RoslynDefaultInitializationOptionsJson);

    public static LanguageServerPreset Clangd { get; } = new(
        Id: "clangd",
        DisplayName: "C / C++ Language Server (clangd)",
        Languages: ["c", "cpp"],
        DefaultArgs: [],
        RootMarkers: ["compile_commands.json", "compile_flags.txt", ".clangd", "CMakeLists.txt"],
        RecommendedExecutableHint: "clangd",
        RecommendedEnvironmentVariables: ["PATH"],
        Notes: "Point command to a trusted system clangd executable (e.g. from Xcode or LLVM toolchain).");

    public static LanguageServerPreset Go { get; } = new(
        Id: "gopls",
        DisplayName: "Go Language Server (gopls)",
        Languages: ["go", "gomod", "gosum"],
        DefaultArgs: [],
        RootMarkers: ["go.work", "go.mod"],
        RecommendedExecutableHint: "gopls",
        RecommendedEnvironmentVariables: ["GOPATH", "GOROOT", "PATH"],
        Notes: "Install with `go install golang.org/x/tools/gopls@latest` or point command to an absolute gopls executable.");

    public static LanguageServerPreset Rust { get; } = new(
        Id: "rust-analyzer",
        DisplayName: "Rust Language Server (rust-analyzer)",
        Languages: ["rust"],
        DefaultArgs: [],
        RootMarkers: ["Cargo.toml", "rust-project.json"],
        RecommendedExecutableHint: "rust-analyzer",
        RecommendedEnvironmentVariables: ["CARGO_HOME", "RUSTUP_HOME", "PATH"],
        Notes: "Install with `rustup component add rust-analyzer` or point command to an absolute rust-analyzer executable.");

    public static IReadOnlyList<LanguageServerPreset> All { get; } =
    [
        TypeScript,
        Python,
        CSharpLs,
        CSharpRoslyn,
        Clangd,
        Go,
        Rust,
    ];

    public static bool TryGetById(string? presetId, out LanguageServerPreset? preset)
    {
        if (string.IsNullOrWhiteSpace(presetId))
        {
            preset = null;
            return false;
        }

        var trimmed = presetId.Trim();
        for (int i = 0; i < All.Count; i++)
        {
            if (string.Equals(All[i].Id, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                preset = All[i];
                return true;
            }
        }

        preset = null;
        return false;
    }

    public static IReadOnlyList<LanguageServerPreset> GetByLanguage(string? languageId)
    {
        if (string.IsNullOrWhiteSpace(languageId))
            return [];

        var normalized = languageId.Trim().ToLowerInvariant();
        var matches = new List<LanguageServerPreset>();
        for (int i = 0; i < All.Count; i++)
        {
            var preset = All[i];
            for (int j = 0; j < preset.Languages.Count; j++)
            {
                if (string.Equals(preset.Languages[j], normalized, StringComparison.Ordinal))
                {
                    matches.Add(preset);
                    break;
                }
            }
        }

        return matches;
    }

    public static IReadOnlyList<string> GetDefaultRootMarkersForLanguages(IReadOnlyList<string>? languages)
    {
        if (languages is null || languages.Count == 0)
            return [];

        var markers = new List<string>();
        var comparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        for (int i = 0; i < languages.Count; i++)
        {
            var presets = GetByLanguage(languages[i]);
            for (int p = 0; p < presets.Count; p++)
            {
                var presetMarkers = presets[p].RootMarkers;
                for (int m = 0; m < presetMarkers.Count; m++)
                {
                    if (!markers.Contains(presetMarkers[m], comparer))
                        markers.Add(presetMarkers[m]);
                }
            }
        }

        return markers;
    }

    /// <summary>Parses a <c>awacode.csharp.server.backend</c> string (<c>auto</c>, <c>roslyn</c>, <c>csharp-ls</c>, <c>custom</c>).</summary>
    public static CSharpLanguageServerBackend ParseCSharpBackend(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return CSharpLanguageServerBackend.Auto;

        return value.Trim().ToLowerInvariant() switch
        {
            "roslyn" => CSharpLanguageServerBackend.Roslyn,
            "csharp-ls" or "csharpls" => CSharpLanguageServerBackend.CSharpLs,
            "custom" => CSharpLanguageServerBackend.Custom,
            _ => CSharpLanguageServerBackend.Auto,
        };
    }

    /// <summary>Returns true when <paramref name="definition"/> targets the Roslyn C# language server.</summary>
    public static bool IsRoslynServer(LanguageServerDefinition? definition)
    {
        if (definition is null || !definition.SupportsLanguage("csharp"))
            return false;

        if (string.Equals(definition.Id, CSharpRoslyn.Id, StringComparison.OrdinalIgnoreCase) ||
            definition.Id.Contains("roslyn", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var fileName = Path.GetFileName(definition.Command);
        return !string.IsNullOrEmpty(fileName) &&
               (fileName.Contains("Microsoft.CodeAnalysis.LanguageServer", StringComparison.OrdinalIgnoreCase) ||
                fileName.Contains("roslyn", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Returns true when <paramref name="definition"/> targets <c>csharp-ls</c>.</summary>
    public static bool IsCSharpLsServer(LanguageServerDefinition? definition)
    {
        if (definition is null || !definition.SupportsLanguage("csharp"))
            return false;

        if (string.Equals(definition.Id, CSharpLs.Id, StringComparison.OrdinalIgnoreCase) ||
            definition.Id.Contains("csharp-ls", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var fileName = Path.GetFileName(definition.Command);
        return !string.IsNullOrEmpty(fileName) &&
               fileName.StartsWith("csharp-ls", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Looks up a default Roslyn <c>workspace/configuration</c> value (such as <c>csharp|inlay_hints.*</c>,
    /// <c>csharp|code_lens.*</c>, <c>csharp|background_analysis.*</c>, or decompilation / metadata-as-source options).
    /// </summary>
    public static bool TryGetRoslynDefaultSetting(string? section, out JsonElement value)
    {
        if (!string.IsNullOrWhiteSpace(section) &&
            RoslynDefaultSettingsObject.ValueKind == JsonValueKind.Object &&
            RoslynDefaultSettingsObject.TryGetProperty(section, out value))
        {
            return true;
        }

        value = default;
        return false;
    }

    /// <summary>
    /// Resolves the preferred C# language server preset(s) from <c>awacode.csharp.server.backend</c> and
    /// user/policy-scoped <c>awacode.csharp.server.path</c>, harmonizing with <c>awacode.csharp</c> extension settings
    /// while strictly enforcing absolute path / no-traversal / outside-workspace security policy.
    /// </summary>
    public static CSharpBackendPresetResolution ResolveCSharpBackend(
        ConfigurationSnapshot snapshot,
        IReadOnlyList<string>? activeWorkspaceRoots = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var pref = LanguageServerConfigParser.ReadCSharpServerPreference(snapshot);
        var roots = activeWorkspaceRoots is { Count: > 0 }
            ? activeWorkspaceRoots
            : snapshot.WorkspaceFolders.Select(static f => f.FullPath).ToArray();
        var canonicalRoots = new List<string>(roots.Count);
        for (int i = 0; i < roots.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(roots[i]))
                continue;
            try { canonicalRoots.Add(LanguageServerConfigParser.NormalizePathWithRealTarget(roots[i])); }
            catch { }
        }

        string? validatedPath = null;
        var rejectionReason = LanguageServerConfigRejectionReason.None;
        if (pref.RawCustomServerPath is not null)
        {
            if (LanguageServerConfigParser.TryValidateCommandPath(
                    pref.RawCustomServerPath,
                    canonicalRoots,
                    out var canonicalCmd,
                    out var reason,
                    out _))
            {
                validatedPath = canonicalCmd;
            }
            else
            {
                rejectionReason = reason;
            }
        }

        return pref.Backend switch
        {
            CSharpLanguageServerBackend.Roslyn => new CSharpBackendPresetResolution(
                Backend: CSharpLanguageServerBackend.Roslyn,
                PrimaryPreset: CSharpRoslyn,
                OrderedPresets: [CSharpRoslyn],
                CustomServerPath: validatedPath,
                CustomPathRejectionReason: rejectionReason),
            CSharpLanguageServerBackend.CSharpLs => new CSharpBackendPresetResolution(
                Backend: CSharpLanguageServerBackend.CSharpLs,
                PrimaryPreset: CSharpLs,
                OrderedPresets: [CSharpLs],
                CustomServerPath: validatedPath,
                CustomPathRejectionReason: rejectionReason),
            CSharpLanguageServerBackend.Custom => BuildCustomCSharpResolution(validatedPath, rejectionReason),
            _ => new CSharpBackendPresetResolution(
                Backend: CSharpLanguageServerBackend.Auto,
                PrimaryPreset: CSharpRoslyn,
                OrderedPresets: [CSharpRoslyn, CSharpLs],
                CustomServerPath: validatedPath,
                CustomPathRejectionReason: rejectionReason),
        };
    }

    private static CSharpBackendPresetResolution BuildCustomCSharpResolution(
        string? validatedPath,
        LanguageServerConfigRejectionReason rejectionReason)
    {
        if (validatedPath is null)
        {
            var effectiveRejection = rejectionReason != LanguageServerConfigRejectionReason.None
                ? rejectionReason
                : LanguageServerConfigRejectionReason.MissingCommand;
            return new CSharpBackendPresetResolution(
                Backend: CSharpLanguageServerBackend.Custom,
                PrimaryPreset: null,
                OrderedPresets: [],
                CustomServerPath: null,
                CustomPathRejectionReason: effectiveRejection);
        }

        var customPreset = new LanguageServerPreset(
            Id: "csharp-custom",
            DisplayName: "C# Language Server (Custom)",
            Languages: ["csharp"],
            DefaultArgs: ["--stdio"],
            RootMarkers: CSharpRoslyn.RootMarkers,
            RecommendedExecutableHint: validatedPath,
            RecommendedEnvironmentVariables: ["DOTNET_ROOT", "PATH"],
            Notes: "Custom C# language server executable configured via awacode.csharp.server.path.",
            DefaultInitializationOptionsJson: RoslynDefaultInitializationOptionsJson);

        return new CSharpBackendPresetResolution(
            Backend: CSharpLanguageServerBackend.Custom,
            PrimaryPreset: customPreset,
            OrderedPresets: [customPreset],
            CustomServerPath: validatedPath,
            CustomPathRejectionReason: LanguageServerConfigRejectionReason.None);
    }

    private static JsonElement BuildRoslynDefaultSettingsElement()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();

            // Background analysis
            writer.WriteString("csharp|background_analysis.dotnet_analyzer_diagnostics_scope", "fullSolution");
            writer.WriteString("csharp|background_analysis.dotnet_compiler_diagnostics_scope", "fullSolution");

            // Decompilation / metadata-as-source & symbol search
            writer.WriteBoolean("csharp|symbol_search.dotnet_search_reference_assemblies", true);
            writer.WriteBoolean("csharp|decompilation.dotnet_navigate_to_decompiled_sources", true);
            writer.WriteBoolean("csharp|metadata_as_source.dotnet_navigate_to_decompiled_sources", true);
            writer.WriteBoolean("csharp|metadata_as_source.enable_decompilation", true);
            writer.WriteBoolean("dotnet_navigate_to_decompiled_sources", true);

            // Inlay hints
            writer.WriteBoolean("csharp|inlay_hints.csharp_enable_inlay_hints_for_implicit_variable_types", true);
            writer.WriteBoolean("csharp|inlay_hints.csharp_enable_inlay_hints_for_lambda_parameter_types", true);
            writer.WriteBoolean("csharp|inlay_hints.csharp_enable_inlay_hints_for_implicit_object_creation", true);
            writer.WriteBoolean("csharp|inlay_hints.dotnet_enable_inlay_hints_for_parameters", true);
            writer.WriteBoolean("csharp|inlay_hints.dotnet_enable_inlay_hints_for_literal_parameters", true);
            writer.WriteBoolean("csharp|inlay_hints.dotnet_enable_inlay_hints_for_indexer_parameters", true);
            writer.WriteBoolean("csharp|inlay_hints.dotnet_enable_inlay_hints_for_object_creation_parameters", true);
            writer.WriteBoolean("csharp|inlay_hints.dotnet_enable_inlay_hints_for_other_parameters", true);
            writer.WriteBoolean("csharp|inlay_hints.dotnet_suppress_inlay_hints_for_parameters_that_differ_only_by_suffix", true);
            writer.WriteBoolean("csharp|inlay_hints.dotnet_suppress_inlay_hints_for_parameters_that_match_method_intent", true);
            writer.WriteBoolean("csharp|inlay_hints.dotnet_suppress_inlay_hints_for_parameters_that_match_argument_name", true);

            // CodeLens
            writer.WriteBoolean("csharp|code_lens.dotnet_enable_references_code_lens", true);
            writer.WriteBoolean("csharp|code_lens.dotnet_enable_tests_code_lens", true);

            writer.WriteEndObject();
        }

        using var doc = JsonDocument.Parse(stream.ToArray());
        return doc.RootElement.Clone();
    }

    /// <summary>
    /// Builds a user-layer <c>&lt;profile&gt;/settings.json</c> example snippet for the given preset.
    /// Enforces absolute executable paths outside <paramref name="allowedRoots"/>, no shell interpreters,
    /// and safe environment variables so generated examples never endorse untrusted repository commands.
    /// </summary>
    public static string BuildUserSettingsExampleJson(
        LanguageServerPreset preset,
        string absoluteCommandPath,
        IReadOnlyList<string> allowedRoots,
        IReadOnlyDictionary<string, string>? environment = null,
        string? serverId = null,
        IReadOnlyList<string>? extraArgs = null,
        bool indented = true)
    {
        return BuildExampleJsonCore(
            preset,
            absoluteCommandPath,
            allowedRoots,
            environment,
            serverId,
            extraArgs,
            wrapInSettingsRoot: true,
            indented: indented);
    }

    /// <summary>
    /// Builds an <c>awacode.languageServers</c> object snippet (<c>{ "&lt;id&gt;": { ... } }</c>)
    /// directly parseable by <see cref="LanguageServerConfigParser.ParseElement"/>.
    /// </summary>
    public static string BuildServerEntryExampleJson(
        LanguageServerPreset preset,
        string absoluteCommandPath,
        IReadOnlyList<string> allowedRoots,
        IReadOnlyDictionary<string, string>? environment = null,
        string? serverId = null,
        IReadOnlyList<string>? extraArgs = null,
        bool indented = true)
    {
        return BuildExampleJsonCore(
            preset,
            absoluteCommandPath,
            allowedRoots,
            environment,
            serverId,
            extraArgs,
            wrapInSettingsRoot: false,
            indented: indented);
    }

    /// <summary>
    /// Resolves the nearest effective project root by walking upward from <paramref name="documentPath"/>'s directory
    /// within the trusted <paramref name="workspaceRoot"/> boundary until any marker in <paramref name="rootMarkers"/>
    /// matches (literal filenames or simple suffix wildcards such as <c>*.csproj</c> / <c>*.sln</c>).
    /// Never escapes outside <paramref name="workspaceRoot"/> (including across symlinks or <c>..</c> segments).
    /// </summary>
    public static string ResolveEffectiveProjectRoot(
        string workspaceRoot,
        string documentPath,
        IReadOnlyList<string>? rootMarkers)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);

        var normalizedWorkspaceRoot = LanguageServerConfigParser.NormalizePathWithRealTarget(workspaceRoot);
        if (string.IsNullOrWhiteSpace(documentPath) || rootMarkers is null || rootMarkers.Count == 0)
            return normalizedWorkspaceRoot;

        string normalizedDocumentPath;
        try
        {
            normalizedDocumentPath = LanguageServerConfigParser.NormalizePathWithRealTarget(documentPath);
        }
        catch
        {
            return normalizedWorkspaceRoot;
        }

        if (!LanguageServerConfigParser.IsPathEqualOrUnderDirectory(normalizedDocumentPath, normalizedWorkspaceRoot))
            return normalizedWorkspaceRoot;

        string? startDir = Directory.Exists(normalizedDocumentPath)
            ? normalizedDocumentPath
            : Path.GetDirectoryName(normalizedDocumentPath);

        if (string.IsNullOrWhiteSpace(startDir))
            return normalizedWorkspaceRoot;

        var current = LanguageServerConfigParser.NormalizePathWithRealTarget(startDir);
        if (!LanguageServerConfigParser.IsPathEqualOrUnderDirectory(current, normalizedWorkspaceRoot))
            return normalizedWorkspaceRoot;

        while (!string.IsNullOrEmpty(current) &&
               LanguageServerConfigParser.IsPathEqualOrUnderDirectory(current, normalizedWorkspaceRoot))
        {
            if (Directory.Exists(current) && DirectoryMatchesAnyMarker(current, rootMarkers))
                return current;

            if (string.Equals(current, normalizedWorkspaceRoot, PathComparison))
                break;

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent))
                break;

            var normalizedParent = LanguageServerConfigParser.NormalizePathWithRealTarget(parent);
            if (string.Equals(normalizedParent, current, PathComparison))
                break;

            current = normalizedParent;
        }

        return normalizedWorkspaceRoot;
    }

    private static bool DirectoryMatchesAnyMarker(string directory, IReadOnlyList<string> rootMarkers)
    {
        for (int i = 0; i < rootMarkers.Count; i++)
        {
            var raw = rootMarkers[i];
            if (!LanguageServerConfigParser.IsValidRootMarker(raw))
                continue;

            var marker = raw.Trim();
            if (marker[0] == '*')
            {
                var suffix = marker[1..];
                if (DirectoryHasFileMatchingSuffix(directory, suffix))
                    return true;
            }
            else
            {
                var candidate = Path.Combine(directory, marker);
                if (File.Exists(candidate) || Directory.Exists(candidate))
                    return true;
            }
        }

        return false;
    }

    private static bool DirectoryHasFileMatchingSuffix(string directory, string suffix)
    {
        try
        {
            bool requirePrefixBeforeDot = suffix.StartsWith('.');
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                var fileName = Path.GetFileName(file);
                if (string.IsNullOrEmpty(fileName))
                    continue;

                if (requirePrefixBeforeDot && fileName.Length <= suffix.Length)
                    continue;

                if (fileName.EndsWith(suffix, PathComparison))
                    return true;
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return false;
    }

    private static string BuildExampleJsonCore(
        LanguageServerPreset preset,
        string absoluteCommandPath,
        IReadOnlyList<string> allowedRoots,
        IReadOnlyDictionary<string, string>? environment,
        string? serverId,
        IReadOnlyList<string>? extraArgs,
        bool wrapInSettingsRoot,
        bool indented)
    {
        ArgumentNullException.ThrowIfNull(preset);
        ArgumentException.ThrowIfNullOrWhiteSpace(absoluteCommandPath);
        ArgumentNullException.ThrowIfNull(allowedRoots);

        var trimmedCommand = absoluteCommandPath.Trim();
        if (trimmedCommand.IndexOfAny(['\0', '\r', '\n']) >= 0 ||
            !Path.IsPathFullyQualified(trimmedCommand) ||
            LanguageServerConfigParser.HasParentTraversalSegment(trimmedCommand))
        {
            throw new ArgumentException("Command must be an absolute executable path without traversal segments.", nameof(absoluteCommandPath));
        }

        var canonicalCommand = Path.GetFullPath(trimmedCommand);
        var resolvedCommand = LanguageServerConfigParser.NormalizePathWithRealTarget(canonicalCommand);
        if (LanguageServerConfigParser.IsDisallowedShellExecutable(canonicalCommand) ||
            LanguageServerConfigParser.IsDisallowedShellExecutable(resolvedCommand))
        {
            throw new ArgumentException("Shell executables are not allowed as language server commands.", nameof(absoluteCommandPath));
        }

        if (allowedRoots.Count == 0)
            throw new ArgumentException("At least one explicit absolute allowedRoot is required.", nameof(allowedRoots));

        var normalizedRoots = new List<string>(allowedRoots.Count);
        for (int i = 0; i < allowedRoots.Count; i++)
        {
            var rawRoot = allowedRoots[i];
            if (string.IsNullOrWhiteSpace(rawRoot))
                throw new ArgumentException("Allowed roots must be non-empty absolute directory paths.", nameof(allowedRoots));

            var trimmedRoot = rawRoot.Trim();
            if (trimmedRoot.IndexOfAny(['\0', '\r', '\n']) >= 0 ||
                !Path.IsPathFullyQualified(trimmedRoot) ||
                LanguageServerConfigParser.HasParentTraversalSegment(trimmedRoot))
            {
                throw new ArgumentException("Allowed roots must be absolute directory paths without traversal segments.", nameof(allowedRoots));
            }

            var fullRoot = Path.GetFullPath(trimmedRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var resolvedRoot = LanguageServerConfigParser.NormalizePathWithRealTarget(fullRoot);
            if (LanguageServerConfigParser.IsPathEqualOrUnderDirectory(resolvedCommand, resolvedRoot))
            {
                throw new ArgumentException("Command executable cannot reside inside an authorized workspace root.", nameof(absoluteCommandPath));
            }

            normalizedRoots.Add(fullRoot);
        }

        if (environment is { Count: > 0 })
        {
            foreach (var (key, value) in environment)
            {
                if (!LanguageServerConfigParser.IsValidEnvironmentVariableName(key))
                    throw new ArgumentException("Environment contains an invalid variable name.", nameof(environment));
                if (LanguageServerConfigParser.IsDisallowedEnvironmentVariable(key))
                    throw new ArgumentException("Environment contains a disallowed variable.", nameof(environment));
                if (!LanguageServerConfigParser.IsValidEnvironmentVariableValue(value))
                    throw new ArgumentException("Environment contains an invalid variable value.", nameof(environment));
            }
        }

        var effectiveId = string.IsNullOrWhiteSpace(serverId) ? preset.Id : serverId.Trim();
        var mergedArgs = new List<string>(preset.DefaultArgs.Count + (extraArgs?.Count ?? 0));
        mergedArgs.AddRange(preset.DefaultArgs);
        if (extraArgs is { Count: > 0 })
            mergedArgs.AddRange(extraArgs);

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = indented }))
        {
            writer.WriteStartObject();
            if (wrapInSettingsRoot)
                writer.WriteStartObject(LanguageServerConfigKeys.LanguageServers);

            writer.WriteStartObject(effectiveId);
            writer.WriteBoolean("enabled", true);

            writer.WriteStartArray("languages");
            for (int i = 0; i < preset.Languages.Count; i++)
                writer.WriteStringValue(preset.Languages[i]);
            writer.WriteEndArray();

            writer.WriteString("command", canonicalCommand);

            writer.WriteStartArray("args");
            for (int i = 0; i < mergedArgs.Count; i++)
                writer.WriteStringValue(mergedArgs[i]);
            writer.WriteEndArray();

            writer.WriteStartArray("allowedRoots");
            for (int i = 0; i < normalizedRoots.Count; i++)
                writer.WriteStringValue(normalizedRoots[i]);
            writer.WriteEndArray();

            if (preset.RootMarkers.Count > 0)
            {
                writer.WriteStartArray("rootMarkers");
                for (int i = 0; i < preset.RootMarkers.Count; i++)
                    writer.WriteStringValue(preset.RootMarkers[i]);
                writer.WriteEndArray();
            }

            if (!string.IsNullOrWhiteSpace(preset.DefaultInitializationOptionsJson))
            {
                using var initDoc = JsonDocument.Parse(preset.DefaultInitializationOptionsJson);
                writer.WritePropertyName("initializationOptions");
                initDoc.RootElement.WriteTo(writer);
            }

            if (environment is { Count: > 0 })
            {
                writer.WriteStartObject("env");
                foreach (var kv in environment.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
                    writer.WriteString(kv.Key, kv.Value);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();

            if (wrapInSettingsRoot)
                writer.WriteEndObject();

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }
}

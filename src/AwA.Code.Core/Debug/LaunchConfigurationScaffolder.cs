using System.Buffers;
using System.Collections.ObjectModel;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.LanguageServices;

namespace AwA.Code.Core.Debug;

/// <summary>
/// Built-in VS Code-compatible debug configuration template kind detected or scaffolded by
/// <see cref="LaunchConfigurationScaffolder"/>.
/// </summary>
public enum DebugTemplateKind
{
    DotnetCoreClrLaunch = 0,
    DotnetCoreClrAttach = 1,
    PythonCurrentFile = 2,
    NodeJsLaunch = 3,
}

/// <summary>
/// Immutable, reflection-free descriptor for a single scaffoldable debug launch configuration.
/// </summary>
public sealed record DebugLaunchTemplate(
    string Id,
    string Label,
    string Description,
    string Detail,
    DebugTemplateKind Kind,
    string ConfigName,
    string AdapterType,
    string Request,
    string? Program,
    string? Cwd,
    string? PreLaunchTaskLabel,
    string? CsprojRelativePath,
    IReadOnlyDictionary<string, string>? EnvironmentVariables);

/// <summary>
/// Result returned by <see cref="LaunchConfigurationScaffolder.ScaffoldAsync"/>.
/// </summary>
public sealed record DebugScaffoldResult(
    bool Succeeded,
    string? LaunchJsonPath,
    string? TasksJsonPath,
    string? AddedConfigurationName,
    bool CreatedNewLaunchJson,
    string? ErrorMessage);

/// <summary>
/// Pure, reflection-free, AOT-safe workspace debug configuration detector, zero-config launcher,
/// and atomic <c>.vscode/launch.json</c> + <c>.vscode/tasks.json</c> scaffolder.
/// </summary>
public static class LaunchConfigurationScaffolder
{
    private const int MaxProjectScanDepth = 4;
    private const int MaxVisitedDirectories = 512;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    private static readonly HashSet<string> SkippedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin",
        "obj",
        ".git",
        "node_modules",
        ".vs",
        "artifacts",
        ".idea",
    };

    private static readonly XmlReaderSettings SafeXmlSettings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        IgnoreWhitespace = true,
    };

    private sealed record DetectedCsproj(
        string FullPath,
        string ProjectDirectory,
        string ProjectDirectoryCanonical,
        string RelativeCsprojPath,
        string RelativeProjectDir,
        int Depth,
        string ProjectName,
        string AssemblyName,
        string TargetFramework,
        bool IsExecutable,
        IReadOnlyDictionary<string, string>? EnvironmentVariables);

    /// <summary>
    /// Scans <paramref name="workspaceRoot"/> (bounded depth &lt;= 4) and <paramref name="activeFilePath"/>
    /// to detect ordered, ready-to-scaffold VS Code debug launch templates.
    /// </summary>
    public static IReadOnlyList<DebugLaunchTemplate> DetectTemplates(
        string? workspaceRoot,
        string? activeFilePath = null)
    {
        string? normalizedRoot = TryNormalizeExistingDirectory(workspaceRoot);
        string? canonicalActiveFile = TryCanonicalizeFilePath(activeFilePath);

        bool activeIsPython = HasExtension(activeFilePath, ".py");
        bool activeIsDotnet = HasAnyExtension(activeFilePath, ".cs", ".csproj", ".slnx", ".sln");
        bool activeIsNode = HasAnyExtension(activeFilePath, ".js", ".mjs", ".cjs", ".ts");

        var detectedProjects = normalizedRoot is not null
            ? ScanCsprojFiles(normalizedRoot)
            : [];

        bool hasAnyCsproj = detectedProjects.Count > 0;
        var executableProjects = new List<DetectedCsproj>();
        for (int i = 0; i < detectedProjects.Count; i++)
        {
            if (detectedProjects[i].IsExecutable)
                executableProjects.Add(detectedProjects[i]);
        }

        // Prioritize the executable .csproj owning activeFilePath (deepest matching project dir first),
        // then shallower depth, then lexical order.
        if (executableProjects.Count > 1)
        {
            executableProjects.Sort((a, b) =>
            {
                int aOwn = ComputeOwnershipRank(canonicalActiveFile, a.ProjectDirectoryCanonical);
                int bOwn = ComputeOwnershipRank(canonicalActiveFile, b.ProjectDirectoryCanonical);
                int ownCmp = bOwn.CompareTo(aOwn); // Higher rank (deeper owning project) wins.
                if (ownCmp != 0)
                    return ownCmp;

                int depthCmp = a.Depth.CompareTo(b.Depth);
                if (depthCmp != 0)
                    return depthCmp;

                return StringComparer.OrdinalIgnoreCase.Compare(a.RelativeCsprojPath, b.RelativeCsprojPath);
            });
        }

        var dotnetLaunchTemplates = new List<DebugLaunchTemplate>(executableProjects.Count);
        for (int i = 0; i < executableProjects.Count; i++)
            dotnetLaunchTemplates.Add(BuildDotnetLaunchTemplate(executableProjects[i]));

        DebugLaunchTemplate? dotnetAttachTemplate = hasAnyCsproj
            ? new DebugLaunchTemplate(
                Id: "dotnet-attach",
                Label: ".NET 附加到进程",
                Description: "coreclr · attach",
                Detail: "附加到正在运行的 .NET 进程 (netcoredbg)",
                Kind: DebugTemplateKind.DotnetCoreClrAttach,
                ConfigName: ".NET 附加到进程",
                AdapterType: "coreclr",
                Request: "attach",
                Program: null,
                Cwd: null,
                PreLaunchTaskLabel: null,
                CsprojRelativePath: null,
                EnvironmentVariables: null)
            : null;

        bool hasPythonMarkers = normalizedRoot is not null &&
            (File.Exists(Path.Combine(normalizedRoot, "pyproject.toml")) ||
             File.Exists(Path.Combine(normalizedRoot, "requirements.txt")));

        var pythonTemplate = new DebugLaunchTemplate(
            Id: "python-current-file",
            Label: "Python: 当前文件",
            Description: "debugpy · launch",
            Detail: "使用 debugpy 调试当前打开的 Python 文件 (${file})",
            Kind: DebugTemplateKind.PythonCurrentFile,
            ConfigName: "Python: 当前文件",
            AdapterType: "debugpy",
            Request: "launch",
            Program: "${file}",
            Cwd: "${workspaceFolder}",
            PreLaunchTaskLabel: null,
            CsprojRelativePath: null,
            EnvironmentVariables: null);

        DebugLaunchTemplate? nodeTemplate = TryBuildNodeTemplate(normalizedRoot, activeFilePath, activeIsNode);

        // Assemble final prioritized order.
        var ordered = new List<DebugLaunchTemplate>(dotnetLaunchTemplates.Count + 3);
        bool prioritizePython = activeIsPython || (!activeIsDotnet && !activeIsNode && hasPythonMarkers);
        bool prioritizeNode = !prioritizePython &&
            (activeIsNode || (!activeIsDotnet && dotnetLaunchTemplates.Count == 0 && nodeTemplate is not null));

        if (prioritizePython)
        {
            ordered.Add(pythonTemplate);
            ordered.AddRange(dotnetLaunchTemplates);
            if (dotnetAttachTemplate is not null)
                ordered.Add(dotnetAttachTemplate);
            if (nodeTemplate is not null)
                ordered.Add(nodeTemplate);
        }
        else if (prioritizeNode && nodeTemplate is not null)
        {
            ordered.Add(nodeTemplate);
            ordered.AddRange(dotnetLaunchTemplates);
            if (dotnetAttachTemplate is not null)
                ordered.Add(dotnetAttachTemplate);
            ordered.Add(pythonTemplate);
        }
        else
        {
            ordered.AddRange(dotnetLaunchTemplates);
            if (dotnetAttachTemplate is not null)
                ordered.Add(dotnetAttachTemplate);
            if (nodeTemplate is not null)
                ordered.Add(nodeTemplate);
            ordered.Add(pythonTemplate);
        }

        return ordered;
    }

    /// <summary>
    /// Returns the top workspace-specific recommended template suitable for a one-click generate button,
    /// or <see langword="null"/> when no workspace/file-specific target was detected.
    /// </summary>
    public static DebugLaunchTemplate? TryGetRecommendedTemplate(
        string? workspaceRoot,
        string? activeFilePath = null,
        IReadOnlyList<DebugLaunchTemplate>? precomputedTemplates = null)
    {
        var templates = precomputedTemplates ?? DetectTemplates(workspaceRoot, activeFilePath);
        if (templates.Count == 0)
            return null;

        var top = templates[0];
        if (top.Kind == DebugTemplateKind.DotnetCoreClrLaunch)
            return top;

        if (top.Kind == DebugTemplateKind.NodeJsLaunch)
            return top;

        if (top.Kind == DebugTemplateKind.PythonCurrentFile)
        {
            if (HasExtension(activeFilePath, ".py"))
                return top;

            var normalizedRoot = TryNormalizeExistingDirectory(workspaceRoot);
            if (normalizedRoot is not null &&
                (File.Exists(Path.Combine(normalizedRoot, "pyproject.toml")) ||
                 File.Exists(Path.Combine(normalizedRoot, "requirements.txt"))))
            {
                return top;
            }
        }

        return null;
    }

    /// <summary>
    /// Synthesizes a ready-to-run zero-config <see cref="LaunchConfiguration"/> when no <c>.vscode/launch.json</c>
    /// configurations exist:
    /// <list type="number">
    /// <item>Active <c>.py</c> file -&gt; <c>debugpy</c> launch config.</item>
    /// <item>Active <c>.cs</c>/<c>.csproj</c>/<c>.slnx</c>/<c>.sln</c> -&gt; best executable <c>.csproj</c> <c>coreclr</c> launch config.</item>
    /// <item>Active <c>.js</c>/<c>.mjs</c>/<c>.cjs</c> file -&gt; <c>pwa-node</c> launch config.</item>
    /// <item>Otherwise, if workspace contains an executable <c>.csproj</c> -&gt; best <c>coreclr</c> launch config.</item>
    /// </list>
    /// Returns <see langword="null"/> for plain text files with no detected executable projects.
    /// </summary>
    public static LaunchConfiguration? TryBuildZeroConfigLaunch(
        string? workspaceRoot,
        string? activeFilePath)
    {
        string? normalizedRoot = TryNormalizeExistingDirectory(workspaceRoot);

        // 1) Active Python file -> debugpy launch config.
        if (!string.IsNullOrWhiteSpace(activeFilePath) &&
            HasExtension(activeFilePath, ".py") &&
            File.Exists(activeFilePath))
        {
            var fullActive = Path.GetFullPath(activeFilePath);
            var cwd = normalizedRoot ?? Path.GetDirectoryName(fullActive);
            var name = $"Python: {Path.GetFileName(fullActive)}";
            var raw = new JsonObject
            {
                ["name"] = name,
                ["type"] = "debugpy",
                ["request"] = "launch",
                ["program"] = fullActive,
                ["console"] = "internalConsole",
                ["justMyCode"] = true,
            };
            if (!string.IsNullOrWhiteSpace(cwd))
                raw["cwd"] = cwd;

            return new LaunchConfiguration(
                Name: name,
                Type: "debugpy",
                Request: "launch",
                Program: fullActive,
                Cwd: cwd,
                Console: "internalConsole",
                RawArguments: raw);
        }

        // 2) Active .cs/.csproj/.slnx/.sln -> best executable .csproj coreclr launch config.
        bool activeIsDotnet = HasAnyExtension(activeFilePath, ".cs", ".csproj", ".slnx", ".sln");
        if (activeIsDotnet && normalizedRoot is not null)
        {
            var dotnetLaunch = TryBuildZeroConfigDotnetLaunch(normalizedRoot, activeFilePath);
            if (dotnetLaunch is not null)
                return dotnetLaunch;
        }

        // 3) Active .js/.mjs/.cjs -> pwa-node launch config.
        if (!string.IsNullOrWhiteSpace(activeFilePath) &&
            HasAnyExtension(activeFilePath, ".js", ".mjs", ".cjs") &&
            File.Exists(activeFilePath))
        {
            var fullActive = Path.GetFullPath(activeFilePath);
            var cwd = normalizedRoot ?? Path.GetDirectoryName(fullActive);
            var name = $"Node.js: {Path.GetFileName(fullActive)}";
            var raw = new JsonObject
            {
                ["name"] = name,
                ["type"] = "pwa-node",
                ["request"] = "launch",
                ["program"] = fullActive,
                ["console"] = "internalConsole",
                ["skipFiles"] = new JsonArray("<node_internals>/**"),
            };
            if (!string.IsNullOrWhiteSpace(cwd))
                raw["cwd"] = cwd;

            return new LaunchConfiguration(
                Name: name,
                Type: "pwa-node",
                Request: "launch",
                Program: fullActive,
                Cwd: cwd,
                Console: "internalConsole",
                RawArguments: raw);
        }

        // 4) Workspace contains an executable .csproj (and active file is not .py / .js).
        if (!activeIsDotnet && normalizedRoot is not null)
        {
            return TryBuildZeroConfigDotnetLaunch(normalizedRoot, activeFilePath);
        }

        return null;
    }

    /// <summary>
    /// Atomically creates or merges a debug configuration from <paramref name="template"/> into
    /// <c>&lt;workspaceRoot&gt;/.vscode/launch.json</c>, and (when <see cref="DebugLaunchTemplate.PreLaunchTaskLabel"/>
    /// and <see cref="DebugLaunchTemplate.CsprojRelativePath"/> are specified) creates or merges the matching
    /// <c>dotnet build</c> task into <c>&lt;workspaceRoot&gt;/.vscode/tasks.json</c>.
    /// </summary>
    public static async Task<DebugScaffoldResult> ScaffoldAsync(
        string workspaceRoot,
        DebugLaunchTemplate template,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(template);
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            return new DebugScaffoldResult(
                Succeeded: false,
                LaunchJsonPath: null,
                TasksJsonPath: null,
                AddedConfigurationName: null,
                CreatedNewLaunchJson: false,
                ErrorMessage: "工作区目录为空，无法创建 .vscode/launch.json。");
        }

        string fullWorkspaceRoot;
        try
        {
            fullWorkspaceRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        }
        catch (Exception ex)
        {
            return new DebugScaffoldResult(
                Succeeded: false,
                LaunchJsonPath: null,
                TasksJsonPath: null,
                AddedConfigurationName: null,
                CreatedNewLaunchJson: false,
                ErrorMessage: $"无效的工作区路径: {ex.Message}");
        }

        if (!Directory.Exists(fullWorkspaceRoot))
        {
            return new DebugScaffoldResult(
                Succeeded: false,
                LaunchJsonPath: null,
                TasksJsonPath: null,
                AddedConfigurationName: null,
                CreatedNewLaunchJson: false,
                ErrorMessage: "工作区目录不存在，无法创建 .vscode/launch.json。");
        }

        var vscodeDir = Path.Combine(fullWorkspaceRoot, ".vscode");
        Directory.CreateDirectory(vscodeDir);

        var launchJsonPath = Path.Combine(vscodeDir, "launch.json");
        bool createdNewLaunchJson = !File.Exists(launchJsonPath);

        string addedConfigName;
        byte[] launchPayload;
        try
        {
            (launchPayload, addedConfigName) = await BuildMergedLaunchJsonUtf8Async(
                launchJsonPath,
                template,
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new DebugScaffoldResult(
                Succeeded: false,
                LaunchJsonPath: launchJsonPath,
                TasksJsonPath: null,
                AddedConfigurationName: null,
                CreatedNewLaunchJson: createdNewLaunchJson,
                ErrorMessage: $"无法更新 .vscode/launch.json: {ex.Message}");
        }

        string? tasksJsonPath = null;
        byte[]? tasksPayload = null;
        bool needTasksWrite = false;
        if (!string.IsNullOrWhiteSpace(template.PreLaunchTaskLabel) &&
            !string.IsNullOrWhiteSpace(template.CsprojRelativePath))
        {
            tasksJsonPath = Path.Combine(vscodeDir, "tasks.json");
            try
            {
                (tasksPayload, needTasksWrite) = await BuildMergedTasksJsonUtf8Async(
                    tasksJsonPath,
                    template.PreLaunchTaskLabel!,
                    template.CsprojRelativePath!,
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new DebugScaffoldResult(
                    Succeeded: false,
                    LaunchJsonPath: launchJsonPath,
                    TasksJsonPath: tasksJsonPath,
                    AddedConfigurationName: null,
                    CreatedNewLaunchJson: createdNewLaunchJson,
                    ErrorMessage: $"无法更新 .vscode/tasks.json: {ex.Message}");
            }
        }

        try
        {
            await WriteFileAtomicAsync(launchJsonPath, launchPayload, ct).ConfigureAwait(false);
            if (needTasksWrite && tasksJsonPath is not null && tasksPayload is not null)
                await WriteFileAtomicAsync(tasksJsonPath, tasksPayload, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new DebugScaffoldResult(
                Succeeded: false,
                LaunchJsonPath: launchJsonPath,
                TasksJsonPath: tasksJsonPath,
                AddedConfigurationName: null,
                CreatedNewLaunchJson: createdNewLaunchJson,
                ErrorMessage: $"写入调试配置文件失败: {ex.Message}");
        }

        return new DebugScaffoldResult(
            Succeeded: true,
            LaunchJsonPath: launchJsonPath,
            TasksJsonPath: tasksJsonPath,
            AddedConfigurationName: addedConfigName,
            CreatedNewLaunchJson: createdNewLaunchJson,
            ErrorMessage: null);
    }

    // -------------------------------------------------------------------------
    // Zero-Config .NET Synthesis
    // -------------------------------------------------------------------------

    private static LaunchConfiguration? TryBuildZeroConfigDotnetLaunch(
        string workspaceRoot,
        string? activeFilePath)
    {
        var templates = DetectTemplates(workspaceRoot, activeFilePath);
        DebugLaunchTemplate? best = null;
        for (int i = 0; i < templates.Count; i++)
        {
            if (templates[i].Kind == DebugTemplateKind.DotnetCoreClrLaunch)
            {
                best = templates[i];
                break;
            }
        }

        if (best is null || string.IsNullOrWhiteSpace(best.Program))
            return null;

        var varCtx = new LaunchJsonVariableContext(
            WorkspaceFolder: workspaceRoot,
            ActiveFilePath: activeFilePath);

        var expandedProgram = LaunchJsonParser.ExpandVariables(best.Program, varCtx);
        var concreteProgram = Path.GetFullPath(expandedProgram);

        string? concreteCwd = !string.IsNullOrWhiteSpace(best.Cwd)
            ? Path.GetFullPath(LaunchJsonParser.ExpandVariables(best.Cwd, varCtx))
            : workspaceRoot;

        var raw = new JsonObject
        {
            ["name"] = best.ConfigName,
            ["type"] = "coreclr",
            ["request"] = "launch",
            ["program"] = concreteProgram,
            ["args"] = new JsonArray(),
            ["cwd"] = concreteCwd,
            ["stopAtEntry"] = false,
            ["console"] = "internalConsole",
            ["justMyCode"] = true,
        };

        if (best.EnvironmentVariables is { Count: > 0 } envVars)
        {
            var envObj = new JsonObject();
            foreach (var kv in envVars)
                envObj[kv.Key] = kv.Value;
            raw["env"] = envObj;
        }

        return new LaunchConfiguration(
            Name: best.ConfigName,
            Type: "coreclr",
            Request: "launch",
            Program: concreteProgram,
            Args: Array.Empty<string>(),
            Cwd: concreteCwd,
            Env: best.EnvironmentVariables,
            StopOnEntry: false,
            Console: "internalConsole",
            PreLaunchTask: null,
            PostDebugTask: null,
            NoDebug: false,
            RawArguments: raw);
    }

    // -------------------------------------------------------------------------
    // Project / LaunchSettings / Node.js Detection
    // -------------------------------------------------------------------------

    private static List<DetectedCsproj> ScanCsprojFiles(string workspaceRoot)
    {
        var results = new List<DetectedCsproj>();
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((workspaceRoot, 0));
        int visited = 0;

        while (queue.Count > 0 && visited < MaxVisitedDirectories)
        {
            var (dir, depth) = queue.Dequeue();
            visited++;

            string[] csprojFiles;
            try
            {
                csprojFiles = Directory.GetFiles(dir, "*.csproj", SearchOption.TopDirectoryOnly);
            }
            catch
            {
                continue;
            }

            Array.Sort(csprojFiles, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < csprojFiles.Length; i++)
            {
                if (TryInspectCsproj(workspaceRoot, csprojFiles[i], depth) is { } parsed)
                    results.Add(parsed);
            }

            if (depth >= MaxProjectScanDepth)
                continue;

            string[] subDirs;
            try
            {
                subDirs = Directory.GetDirectories(dir, "*", SearchOption.TopDirectoryOnly);
            }
            catch
            {
                continue;
            }

            Array.Sort(subDirs, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < subDirs.Length; i++)
            {
                var sub = subDirs[i];
                var name = Path.GetFileName(sub);
                if (string.IsNullOrEmpty(name) || SkippedDirectoryNames.Contains(name))
                    continue;

                try
                {
                    var attrs = File.GetAttributes(sub);
                    if (attrs.HasFlag(FileAttributes.ReparsePoint))
                        continue;
                }
                catch
                {
                    continue;
                }

                queue.Enqueue((sub, depth + 1));
            }
        }

        return results;
    }

    private static DetectedCsproj? TryInspectCsproj(string workspaceRoot, string csprojPath, int depth)
    {
        XDocument doc;
        try
        {
            using var reader = XmlReader.Create(csprojPath, SafeXmlSettings);
            doc = XDocument.Load(reader, LoadOptions.None);
        }
        catch
        {
            return null;
        }

        var root = doc.Root;
        if (root is null || !string.Equals(root.Name.LocalName, "Project", StringComparison.OrdinalIgnoreCase))
            return null;

        string sdkAttr = root.Attribute("Sdk")?.Value ?? string.Empty;
        bool isWebSdk = sdkAttr.Contains("Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase);
        if (!isWebSdk)
        {
            foreach (var sdkEl in root.Elements())
            {
                if (string.Equals(sdkEl.Name.LocalName, "Sdk", StringComparison.OrdinalIgnoreCase))
                {
                    var nameAttr = sdkEl.Attribute("Name")?.Value;
                    if (!string.IsNullOrWhiteSpace(nameAttr) &&
                        nameAttr.Contains("Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase))
                    {
                        isWebSdk = true;
                        break;
                    }
                }
            }
        }

        string? outputType = null;
        string? targetFramework = null;
        string? targetFrameworks = null;
        string? assemblyName = null;

        foreach (var pg in root.Elements())
        {
            if (!string.Equals(pg.Name.LocalName, "PropertyGroup", StringComparison.OrdinalIgnoreCase))
                continue;

            foreach (var prop in pg.Elements())
            {
                var propName = prop.Name.LocalName;
                var val = prop.Value.Trim();
                if (val.Length == 0)
                    continue;

                if (string.Equals(propName, "OutputType", StringComparison.OrdinalIgnoreCase))
                    outputType = val;
                else if (string.Equals(propName, "TargetFramework", StringComparison.OrdinalIgnoreCase) && targetFramework is null)
                    targetFramework = val;
                else if (string.Equals(propName, "TargetFrameworks", StringComparison.OrdinalIgnoreCase) && targetFrameworks is null)
                    targetFrameworks = val;
                else if (string.Equals(propName, "AssemblyName", StringComparison.OrdinalIgnoreCase) && assemblyName is null)
                    assemblyName = val;
            }
        }

        bool isExeOutput =
            string.Equals(outputType, "Exe", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(outputType, "WinExe", StringComparison.OrdinalIgnoreCase);
        bool isExplicitLibrary = string.Equals(outputType, "Library", StringComparison.OrdinalIgnoreCase);
        bool isExecutable = isExeOutput || (isWebSdk && !isExplicitLibrary);

        var projectDir = Path.GetDirectoryName(csprojPath) ?? workspaceRoot;
        var projectName = Path.GetFileNameWithoutExtension(csprojPath);

        string? resolvedTfm = ExtractFirstTfm(targetFramework) ?? ExtractFirstTfm(targetFrameworks);
        if (string.IsNullOrWhiteSpace(resolvedTfm))
            resolvedTfm = TryReadTargetFrameworkFromDirectoryBuildProps(projectDir, workspaceRoot);
        resolvedTfm ??= $"net{Environment.Version.Major}.0";

        string resolvedAssemblyName = !string.IsNullOrWhiteSpace(assemblyName) && !assemblyName.Contains("$(", StringComparison.Ordinal)
            ? assemblyName
            : projectName;

        IReadOnlyDictionary<string, string>? launchEnv = isExecutable
            ? TryReadLaunchSettingsEnvironment(projectDir)
            : null;

        var relCsproj = NormalizeToForwardSlashes(Path.GetRelativePath(workspaceRoot, csprojPath));
        var rawRelDir = NormalizeToForwardSlashes(Path.GetRelativePath(workspaceRoot, projectDir));
        var relDir = rawRelDir is "." or "./" ? string.Empty : rawRelDir.Trim('/');

        string canonicalProjectDir;
        try { canonicalProjectDir = LanguageServerConfigParser.NormalizePathWithRealTarget(projectDir); }
        catch { canonicalProjectDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectDir)); }

        return new DetectedCsproj(
            FullPath: csprojPath,
            ProjectDirectory: projectDir,
            ProjectDirectoryCanonical: canonicalProjectDir,
            RelativeCsprojPath: relCsproj,
            RelativeProjectDir: relDir,
            Depth: depth,
            ProjectName: projectName,
            AssemblyName: resolvedAssemblyName,
            TargetFramework: resolvedTfm,
            IsExecutable: isExecutable,
            EnvironmentVariables: launchEnv);
    }

    private static string? ExtractFirstTfm(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var parts = raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length > 0 && !parts[i].Contains("$(", StringComparison.Ordinal))
                return parts[i];
        }

        return null;
    }

    private static string? TryReadTargetFrameworkFromDirectoryBuildProps(string startDir, string workspaceRoot)
    {
        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(startDir));

        for (int hops = 0; hops <= MaxProjectScanDepth + 1 && !string.IsNullOrEmpty(current); hops++)
        {
            var propsPath = Path.Combine(current, "Directory.Build.props");
            if (File.Exists(propsPath))
            {
                try
                {
                    using var reader = XmlReader.Create(propsPath, SafeXmlSettings);
                    var doc = XDocument.Load(reader, LoadOptions.None);
                    if (doc.Root is { } root)
                    {
                        foreach (var pg in root.Elements())
                        {
                            if (!string.Equals(pg.Name.LocalName, "PropertyGroup", StringComparison.OrdinalIgnoreCase))
                                continue;
                            foreach (var prop in pg.Elements())
                            {
                                if (string.Equals(prop.Name.LocalName, "TargetFramework", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(prop.Name.LocalName, "TargetFrameworks", StringComparison.OrdinalIgnoreCase))
                                {
                                    var tfm = ExtractFirstTfm(prop.Value.Trim());
                                    if (!string.IsNullOrWhiteSpace(tfm))
                                        return tfm;
                                }
                            }
                        }
                    }
                }
                catch
                {
                }
            }

            if (string.Equals(current, normalizedRoot, PathComparison))
                break;

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, PathComparison))
                break;
            current = parent;
        }

        return null;
    }

    private static IReadOnlyDictionary<string, string>? TryReadLaunchSettingsEnvironment(string projectDir)
    {
        var path = Path.Combine(projectDir, "Properties", "launchSettings.json");
        if (!File.Exists(path))
            return null;

        try
        {
            var bytes = File.ReadAllBytes(path);
            var parsed = JsoncParser.ParseBytes(bytes, DiagnosticSanitizer.AnonymizePath(path));
            if (!parsed.Succeeded || parsed.IsEmpty || parsed.RootElement is not { ValueKind: JsonValueKind.Object } root)
                return null;

            if (!root.TryGetProperty("profiles", out var profilesEl) || profilesEl.ValueKind != JsonValueKind.Object)
                return null;

            JsonElement? chosenProfile = null;
            JsonElement? fallbackProfile = null;

            foreach (var profileProp in profilesEl.EnumerateObject())
            {
                if (profileProp.Value.ValueKind != JsonValueKind.Object)
                    continue;

                var profileObj = profileProp.Value;
                if (profileObj.TryGetProperty("commandName", out var cmdProp) &&
                    cmdProp.ValueKind == JsonValueKind.String &&
                    string.Equals(cmdProp.GetString()?.Trim(), "Project", StringComparison.OrdinalIgnoreCase))
                {
                    chosenProfile = profileObj;
                    break;
                }

                if (fallbackProfile is null &&
                    (profileObj.TryGetProperty("environmentVariables", out _) ||
                     profileObj.TryGetProperty("applicationUrl", out _)))
                {
                    fallbackProfile = profileObj;
                }
            }

            var selected = chosenProfile ?? fallbackProfile;
            if (selected is null)
                return null;

            var env = new Dictionary<string, string>(StringComparer.Ordinal);
            if (selected.Value.TryGetProperty("environmentVariables", out var envEl) &&
                envEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var kv in envEl.EnumerateObject())
                {
                    if (kv.Value.ValueKind != JsonValueKind.String)
                        continue;

                    var key = kv.Name;
                    var value = kv.Value.GetString() ?? string.Empty;
                    if (!LanguageServerConfigParser.IsValidEnvironmentVariableName(key) ||
                        LanguageServerConfigParser.IsDisallowedEnvironmentVariable(key) ||
                        !LanguageServerConfigParser.IsValidEnvironmentVariableValue(value))
                    {
                        continue;
                    }

                    env[key] = value;
                }
            }

            if (selected.Value.TryGetProperty("applicationUrl", out var urlEl) &&
                urlEl.ValueKind == JsonValueKind.String)
            {
                var appUrl = urlEl.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(appUrl) &&
                    !env.ContainsKey("ASPNETCORE_URLS") &&
                    LanguageServerConfigParser.IsValidEnvironmentVariableValue(appUrl))
                {
                    env["ASPNETCORE_URLS"] = appUrl;
                }
            }

            return env.Count > 0 ? new ReadOnlyDictionary<string, string>(env) : null;
        }
        catch
        {
            return null;
        }
    }

    private static DebugLaunchTemplate BuildDotnetLaunchTemplate(DetectedCsproj project)
    {
        var program = string.IsNullOrEmpty(project.RelativeProjectDir)
            ? $"${{workspaceFolder}}/bin/Debug/{project.TargetFramework}/{project.AssemblyName}.dll"
            : $"${{workspaceFolder}}/{project.RelativeProjectDir}/bin/Debug/{project.TargetFramework}/{project.AssemblyName}.dll";

        var cwd = string.IsNullOrEmpty(project.RelativeProjectDir)
            ? "${workspaceFolder}"
            : $"${{workspaceFolder}}/{project.RelativeProjectDir}";

        var configName = $".NET 启动: {project.ProjectName}";
        var preLaunchTaskLabel = $"build:{project.ProjectName}";

        return new DebugLaunchTemplate(
            Id: $"dotnet-launch:{project.RelativeCsprojPath}",
            Label: configName,
            Description: $"coreclr · {project.TargetFramework}",
            Detail: project.RelativeCsprojPath,
            Kind: DebugTemplateKind.DotnetCoreClrLaunch,
            ConfigName: configName,
            AdapterType: "coreclr",
            Request: "launch",
            Program: program,
            Cwd: cwd,
            PreLaunchTaskLabel: preLaunchTaskLabel,
            CsprojRelativePath: project.RelativeCsprojPath,
            EnvironmentVariables: project.EnvironmentVariables);
    }

    private static DebugLaunchTemplate? TryBuildNodeTemplate(
        string? normalizedRoot,
        string? activeFilePath,
        bool activeIsNode)
    {
        string? packageMainRel = null;
        bool hasPackageJson = false;

        if (normalizedRoot is not null)
        {
            var pkgPath = Path.Combine(normalizedRoot, "package.json");
            if (File.Exists(pkgPath))
            {
                hasPackageJson = true;
                packageMainRel = TryReadPackageJsonMain(pkgPath);
            }
        }

        if (!hasPackageJson && !activeIsNode)
            return null;

        string program;
        if (!string.IsNullOrWhiteSpace(packageMainRel))
        {
            program = $"${{workspaceFolder}}/{packageMainRel}";
        }
        else if (activeIsNode)
        {
            program = "${file}";
        }
        else
        {
            program = normalizedRoot is not null && File.Exists(Path.Combine(normalizedRoot, "index.js"))
                ? "${workspaceFolder}/index.js"
                : "${file}";
        }

        return new DebugLaunchTemplate(
            Id: "nodejs-launch",
            Label: "Node.js: 启动程序",
            Description: "pwa-node · launch",
            Detail: program,
            Kind: DebugTemplateKind.NodeJsLaunch,
            ConfigName: "Node.js: 启动程序",
            AdapterType: "pwa-node",
            Request: "launch",
            Program: program,
            Cwd: "${workspaceFolder}",
            PreLaunchTaskLabel: null,
            CsprojRelativePath: null,
            EnvironmentVariables: null);
    }

    private static string? TryReadPackageJsonMain(string packageJsonPath)
    {
        try
        {
            var bytes = File.ReadAllBytes(packageJsonPath);
            var parsed = JsoncParser.ParseBytes(bytes, DiagnosticSanitizer.AnonymizePath(packageJsonPath));
            if (!parsed.Succeeded || parsed.IsEmpty || parsed.RootElement is not { ValueKind: JsonValueKind.Object } root)
                return null;

            if (!root.TryGetProperty("main", out var mainProp) || mainProp.ValueKind != JsonValueKind.String)
                return null;

            var rawMain = mainProp.GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(rawMain))
                return null;

            var normalized = NormalizeToForwardSlashes(rawMain);
            while (normalized.StartsWith("./", StringComparison.Ordinal))
                normalized = normalized[2..];
            normalized = normalized.TrimStart('/');
            return normalized.Length > 0 ? normalized : null;
        }
        catch
        {
            return null;
        }
    }

    // -------------------------------------------------------------------------
    // Atomic JSONC-Safe Merging (launch.json + tasks.json)
    // -------------------------------------------------------------------------

    private static async Task<(byte[] Payload, string AddedName)> BuildMergedLaunchJsonUtf8Async(
        string launchJsonPath,
        DebugLaunchTemplate template,
        CancellationToken ct)
    {
        JsonElement? existingRoot = null;
        if (File.Exists(launchJsonPath))
        {
            var bytes = await File.ReadAllBytesAsync(launchJsonPath, ct).ConfigureAwait(false);
            if (bytes.Length > 0)
            {
                var parsed = JsoncParser.ParseBytes(bytes, DiagnosticSanitizer.AnonymizePath(launchJsonPath));
                if (!parsed.Succeeded)
                {
                    var first = parsed.Diagnostics.Count > 0 ? parsed.Diagnostics[0] : null;
                    throw new InvalidOperationException(first is not null
                        ? $"现有 launch.json 存在语法错误（第 {first.Line} 行，第 {first.Column} 列）。"
                        : "现有 launch.json 存在语法错误。");
                }

                if (!parsed.IsEmpty)
                {
                    if (parsed.RootElement is not { ValueKind: JsonValueKind.Object } root)
                        throw new InvalidOperationException("现有 launch.json 根节点必须是 JSON 对象。");
                    existingRoot = root;
                }
            }
        }

        var existingNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (existingRoot is { } rootObj &&
            rootObj.TryGetProperty("configurations", out var existingConfigs))
        {
            if (existingConfigs.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("现有 launch.json 的 'configurations' 字段必须是数组。");

            foreach (var item in existingConfigs.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object &&
                    item.TryGetProperty("name", out var nameEl) &&
                    nameEl.ValueKind == JsonValueKind.String)
                {
                    var name = nameEl.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(name))
                        existingNames.Add(name);
                }
            }
        }

        string uniqueName = DeduplicateName(template.ConfigName, existingNames);

        var buffer = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Indented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }))
        {
            writer.WriteStartObject();

            bool hasExistingVersion = existingRoot is { } r0 && r0.TryGetProperty("version", out _);
            bool wroteConfigurations = false;

            if (!hasExistingVersion)
                writer.WriteString("version", "0.2.0");

            if (existingRoot is { } rootEl)
            {
                foreach (var prop in rootEl.EnumerateObject())
                {
                    if (string.Equals(prop.Name, "configurations", StringComparison.Ordinal))
                    {
                        wroteConfigurations = true;
                        writer.WritePropertyName("configurations");
                        writer.WriteStartArray();
                        foreach (var existingItem in prop.Value.EnumerateArray())
                            existingItem.WriteTo(writer);
                        WriteLaunchConfigurationObject(writer, template, uniqueName);
                        writer.WriteEndArray();
                    }
                    else
                    {
                        prop.WriteTo(writer);
                    }
                }
            }

            if (!wroteConfigurations)
            {
                writer.WritePropertyName("configurations");
                writer.WriteStartArray();
                WriteLaunchConfigurationObject(writer, template, uniqueName);
                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        return (AppendTrailingNewline(buffer.WrittenSpan), uniqueName);
    }

    private static void WriteLaunchConfigurationObject(
        Utf8JsonWriter writer,
        DebugLaunchTemplate template,
        string configName)
    {
        writer.WriteStartObject();
        writer.WriteString("name", configName);
        writer.WriteString("type", template.AdapterType);
        writer.WriteString("request", template.Request);

        switch (template.Kind)
        {
            case DebugTemplateKind.DotnetCoreClrLaunch:
                if (!string.IsNullOrWhiteSpace(template.PreLaunchTaskLabel))
                    writer.WriteString("preLaunchTask", template.PreLaunchTaskLabel);
                if (!string.IsNullOrWhiteSpace(template.Program))
                    writer.WriteString("program", template.Program);
                writer.WritePropertyName("args");
                writer.WriteStartArray();
                writer.WriteEndArray();
                if (!string.IsNullOrWhiteSpace(template.Cwd))
                    writer.WriteString("cwd", template.Cwd);
                writer.WriteBoolean("stopAtEntry", false);
                writer.WriteString("console", "internalConsole");
                if (template.EnvironmentVariables is { Count: > 0 } envVars)
                {
                    writer.WritePropertyName("env");
                    writer.WriteStartObject();
                    foreach (var kv in envVars.OrderBy(static k => k.Key, StringComparer.Ordinal))
                        writer.WriteString(kv.Key, kv.Value);
                    writer.WriteEndObject();
                }
                break;

            case DebugTemplateKind.DotnetCoreClrAttach:
                writer.WriteBoolean("justMyCode", true);
                break;

            case DebugTemplateKind.PythonCurrentFile:
                writer.WriteString("program", template.Program ?? "${file}");
                writer.WriteString("cwd", template.Cwd ?? "${workspaceFolder}");
                writer.WriteString("console", "internalConsole");
                writer.WriteBoolean("justMyCode", true);
                break;

            case DebugTemplateKind.NodeJsLaunch:
                writer.WriteString("program", template.Program ?? "${file}");
                writer.WriteString("cwd", template.Cwd ?? "${workspaceFolder}");
                writer.WriteString("console", "internalConsole");
                writer.WritePropertyName("skipFiles");
                writer.WriteStartArray();
                writer.WriteStringValue("<node_internals>/**");
                writer.WriteEndArray();
                break;
        }

        writer.WriteEndObject();
    }

    private static async Task<(byte[]? Payload, bool ShouldWrite)> BuildMergedTasksJsonUtf8Async(
        string tasksJsonPath,
        string taskLabel,
        string csprojRelativePath,
        CancellationToken ct)
    {
        JsonElement? existingRoot = null;
        if (File.Exists(tasksJsonPath))
        {
            var bytes = await File.ReadAllBytesAsync(tasksJsonPath, ct).ConfigureAwait(false);
            if (bytes.Length > 0)
            {
                var parsed = JsoncParser.ParseBytes(bytes, DiagnosticSanitizer.AnonymizePath(tasksJsonPath));
                if (!parsed.Succeeded)
                {
                    var first = parsed.Diagnostics.Count > 0 ? parsed.Diagnostics[0] : null;
                    throw new InvalidOperationException(first is not null
                        ? $"现有 tasks.json 存在语法错误（第 {first.Line} 行，第 {first.Column} 列）。"
                        : "现有 tasks.json 存在语法错误。");
                }

                if (!parsed.IsEmpty)
                {
                    if (parsed.RootElement is not { ValueKind: JsonValueKind.Object } root)
                        throw new InvalidOperationException("现有 tasks.json 根节点必须是 JSON 对象。");
                    existingRoot = root;
                }
            }
        }

        if (existingRoot is { } rootObj &&
            rootObj.TryGetProperty("tasks", out var existingTasks))
        {
            if (existingTasks.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("现有 tasks.json 的 'tasks' 字段必须是数组。");

            foreach (var item in existingTasks.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object &&
                    item.TryGetProperty("label", out var labelEl) &&
                    labelEl.ValueKind == JsonValueKind.String &&
                    string.Equals(labelEl.GetString()?.Trim(), taskLabel, StringComparison.OrdinalIgnoreCase))
                {
                    // Matching preLaunchTask already exists -> do not duplicate.
                    return (null, false);
                }
            }
        }

        var normalizedRelCsproj = NormalizeToForwardSlashes(csprojRelativePath).TrimStart('/');

        var buffer = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Indented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }))
        {
            writer.WriteStartObject();

            bool hasExistingVersion = existingRoot is { } r0 && r0.TryGetProperty("version", out _);
            bool wroteTasks = false;

            if (!hasExistingVersion)
                writer.WriteString("version", "2.0.0");

            if (existingRoot is { } rootEl)
            {
                foreach (var prop in rootEl.EnumerateObject())
                {
                    if (string.Equals(prop.Name, "tasks", StringComparison.Ordinal))
                    {
                        wroteTasks = true;
                        writer.WritePropertyName("tasks");
                        writer.WriteStartArray();
                        foreach (var existingItem in prop.Value.EnumerateArray())
                            existingItem.WriteTo(writer);
                        WriteDotnetBuildTaskObject(writer, taskLabel, normalizedRelCsproj);
                        writer.WriteEndArray();
                    }
                    else
                    {
                        prop.WriteTo(writer);
                    }
                }
            }

            if (!wroteTasks)
            {
                writer.WritePropertyName("tasks");
                writer.WriteStartArray();
                WriteDotnetBuildTaskObject(writer, taskLabel, normalizedRelCsproj);
                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        return (AppendTrailingNewline(buffer.WrittenSpan), true);
    }

    private static void WriteDotnetBuildTaskObject(
        Utf8JsonWriter writer,
        string taskLabel,
        string normalizedRelCsproj)
    {
        writer.WriteStartObject();
        writer.WriteString("label", taskLabel);
        writer.WriteString("type", "process");
        writer.WriteString("command", "dotnet");
        writer.WritePropertyName("args");
        writer.WriteStartArray();
        writer.WriteStringValue("build");
        writer.WriteStringValue($"${{workspaceFolder}}/{normalizedRelCsproj}");
        writer.WriteStringValue("/property:GenerateFullPaths=true");
        writer.WriteStringValue("/consoleloggerparameters:NoSummary");
        writer.WriteEndArray();
        writer.WriteString("problemMatcher", "$msCompile");
        writer.WriteString("group", "build");
        writer.WriteEndObject();
    }

    private static async Task WriteFileAtomicAsync(string targetPath, byte[] payload, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var fileName = Path.GetFileName(targetPath);
        var tempPath = Path.Combine(dir ?? Environment.CurrentDirectory, $".{fileName}.{Guid.NewGuid():N}.tmp");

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
            }
            throw;
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static string DeduplicateName(string baseName, HashSet<string> existingNames)
    {
        if (!existingNames.Contains(baseName))
            return baseName;

        for (int n = 2; n < 10_000; n++)
        {
            var candidate = $"{baseName} ({n})";
            if (!existingNames.Contains(candidate))
                return candidate;
        }

        return $"{baseName} ({Guid.NewGuid():N})";
    }

    private static byte[] AppendTrailingNewline(ReadOnlySpan<byte> utf8)
    {
        if (utf8.Length > 0 && utf8[^1] == (byte)'\n')
            return utf8.ToArray();

        var result = new byte[utf8.Length + 1];
        utf8.CopyTo(result);
        result[^1] = (byte)'\n';
        return result;
    }

    private static string? TryNormalizeExistingDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));
            return Directory.Exists(full) ? full : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryCanonicalizeFilePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        try
        {
            return LanguageServerConfigParser.NormalizePathWithRealTarget(path.Trim());
        }
        catch
        {
            try { return Path.GetFullPath(path.Trim()); }
            catch { return null; }
        }
    }

    private static int ComputeOwnershipRank(string? canonicalActiveFile, string canonicalProjectDir)
    {
        if (string.IsNullOrWhiteSpace(canonicalActiveFile) || string.IsNullOrWhiteSpace(canonicalProjectDir))
            return 0;

        if (string.Equals(canonicalActiveFile, canonicalProjectDir, PathComparison))
            return canonicalProjectDir.Length;

        var sep = Path.DirectorySeparatorChar;
        var prefix = canonicalProjectDir.EndsWith(sep) ? canonicalProjectDir : canonicalProjectDir + sep;
        return canonicalActiveFile.StartsWith(prefix, PathComparison)
            ? canonicalProjectDir.Length + 1
            : 0;
    }

    private static bool HasExtension(string? path, string ext) =>
        !string.IsNullOrWhiteSpace(path) && path.EndsWith(ext, StringComparison.OrdinalIgnoreCase);

    private static bool HasAnyExtension(string? path, params ReadOnlySpan<string> extensions)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        for (int i = 0; i < extensions.Length; i++)
        {
            if (path.EndsWith(extensions[i], StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static string NormalizeToForwardSlashes(string path) =>
        path.Replace('\\', '/');
}

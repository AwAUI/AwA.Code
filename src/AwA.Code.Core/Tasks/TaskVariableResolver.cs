using System.Text;
using AwA.Code.Core.LanguageServices;

namespace AwA.Code.Core.Tasks;

public enum TaskVariableDiagnosticCode
{
    MissingWorkspaceFolder = 0,
    MissingActiveFile = 1,
    MissingLineNumber = 2,
    InvalidVariableSyntax = 3,
    UnknownVariable = 4,
    UnsupportedVariable = 5,
    InvalidExpandedValue = 6,
}

public sealed record TaskVariableDiagnostic(
    TaskVariableDiagnosticCode Code,
    string VariableToken,
    string Message,
    string? FieldName = null);

public sealed record TaskVariableContext(
    string WorkspaceFolder,
    string? ActiveFile = null,
    int? LineNumber = null,
    IReadOnlyDictionary<string, string>? EnvironmentVariables = null,
    string? PathSeparator = null);

public sealed record TaskStringResolutionResult(
    bool Succeeded,
    string Value,
    IReadOnlyList<TaskVariableDiagnostic> Diagnostics);

public sealed record TaskDefinitionResolutionResult(
    bool Succeeded,
    TaskDefinition? ResolvedDefinition,
    IReadOnlyList<TaskVariableDiagnostic> Diagnostics);

/// <summary>
/// Single-pass, non-recursive VS Code task variable resolver.
/// Safely expands workspace, file, line, path separator, and <c>${env:VAR}</c> tokens.
/// Returns explicit diagnostics when required context (such as an active file or line number)
/// is missing rather than fabricating paths.
/// </summary>
public static class TaskVariableResolver
{
    public static TaskStringResolutionResult ResolveString(
        string input,
        TaskVariableContext context,
        string? fieldName = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(context);

        if (input.IndexOf("${", StringComparison.Ordinal) < 0)
            return new TaskStringResolutionResult(true, input, []);

        var diagnostics = new List<TaskVariableDiagnostic>();
        var sb = new StringBuilder(input.Length + 32);

        int i = 0;
        while (i < input.Length)
        {
            int start = input.IndexOf("${", i, StringComparison.Ordinal);
            if (start < 0)
            {
                sb.Append(input, i, input.Length - i);
                break;
            }

            if (start > i)
                sb.Append(input, i, start - i);

            int end = input.IndexOf('}', start + 2);
            if (end < 0)
            {
                var rawRest = input[start..];
                diagnostics.Add(new TaskVariableDiagnostic(
                    TaskVariableDiagnosticCode.InvalidVariableSyntax,
                    rawRest,
                    $"Unterminated variable expression '{rawRest}'.",
                    fieldName));
                sb.Append(rawRest);
                break;
            }

            var token = input.Substring(start, end - start + 1);
            var expr = input.Substring(start + 2, end - start - 2);
            if (TryEvaluateVariable(expr, token, context, fieldName, diagnostics, out var replacement))
            {
                sb.Append(replacement);
            }
            else
            {
                sb.Append(token);
            }

            i = end + 1;
        }

        return new TaskStringResolutionResult(
            Succeeded: diagnostics.Count == 0,
            Value: sb.ToString(),
            Diagnostics: diagnostics);
    }

    public static TaskDefinitionResolutionResult ResolveDefinition(
        TaskDefinition definition,
        TaskVariableContext context)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(context);

        var diagnostics = new List<TaskVariableDiagnostic>();

        var commandRes = ResolveString(definition.Command, context, "command");
        diagnostics.AddRange(commandRes.Diagnostics);

        var resolvedArgs = new List<string>(definition.Args.Count);
        for (int i = 0; i < definition.Args.Count; i++)
        {
            var argRes = ResolveString(definition.Args[i], context, $"args[{i}]");
            diagnostics.AddRange(argRes.Diagnostics);
            if (argRes.Value.Contains('\0'))
            {
                diagnostics.Add(new TaskVariableDiagnostic(
                    TaskVariableDiagnosticCode.InvalidExpandedValue,
                    definition.Args[i],
                    $"Resolved value for 'args[{i}]' contains a NUL character.",
                    $"args[{i}]"));
            }
            resolvedArgs.Add(argRes.Value);
        }

        string? resolvedCwd = null;
        if (definition.WorkingDirectory is not null)
        {
            var cwdRes = ResolveString(definition.WorkingDirectory, context, "options.cwd");
            diagnostics.AddRange(cwdRes.Diagnostics);
            resolvedCwd = cwdRes.Value;
        }

        string? resolvedShellExe = null;
        if (definition.ShellExecutable is not null)
        {
            var shellExeRes = ResolveString(definition.ShellExecutable, context, "options.shell.executable");
            diagnostics.AddRange(shellExeRes.Diagnostics);
            resolvedShellExe = shellExeRes.Value;
        }

        IReadOnlyList<string>? resolvedShellArgs = null;
        if (definition.ShellArgs is { Count: > 0 })
        {
            var shellArgList = new List<string>(definition.ShellArgs.Count);
            for (int i = 0; i < definition.ShellArgs.Count; i++)
            {
                var saRes = ResolveString(definition.ShellArgs[i], context, $"options.shell.args[{i}]");
                diagnostics.AddRange(saRes.Diagnostics);
                shellArgList.Add(saRes.Value);
            }
            resolvedShellArgs = shellArgList.AsReadOnly();
        }

        IReadOnlyDictionary<string, string>? resolvedEnv = null;
        if (definition.Environment is { Count: > 0 })
        {
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var envDict = new Dictionary<string, string>(definition.Environment.Count, comparer);
            foreach (var (key, rawValue) in definition.Environment)
            {
                var field = $"options.env.{key}";
                var valRes = ResolveString(rawValue, context, field);
                diagnostics.AddRange(valRes.Diagnostics);

                if (!TaskEnvironmentPolicy.IsValidValue(valRes.Value))
                {
                    diagnostics.Add(new TaskVariableDiagnostic(
                        TaskVariableDiagnosticCode.InvalidExpandedValue,
                        rawValue,
                        $"Resolved value for environment variable '{key}' contains forbidden control or NUL characters.",
                        field));
                    continue;
                }

                envDict[key] = valRes.Value;
            }
            resolvedEnv = envDict.AsReadOnly();
        }

        IReadOnlyList<TaskProblemMatcherSpec> resolvedMatchers = definition.ProblemMatchers;
        if (definition.ProblemMatchers.Count > 0)
        {
            var matcherList = new List<TaskProblemMatcherSpec>(definition.ProblemMatchers.Count);
            bool anyChanged = false;
            for (int i = 0; i < definition.ProblemMatchers.Count; i++)
            {
                var spec = definition.ProblemMatchers[i];
                if (spec.FileLocationBase is not null)
                {
                    var locRes = ResolveString(spec.FileLocationBase, context, $"problemMatcher[{i}].fileLocation");
                    diagnostics.AddRange(locRes.Diagnostics);
                    matcherList.Add(spec with { FileLocationBase = locRes.Value });
                    anyChanged = true;
                }
                else
                {
                    matcherList.Add(spec);
                }
            }

            if (anyChanged)
                resolvedMatchers = matcherList.AsReadOnly();
        }

        if (diagnostics.Count > 0)
        {
            return new TaskDefinitionResolutionResult(
                Succeeded: false,
                ResolvedDefinition: null,
                Diagnostics: diagnostics);
        }

        var resolved = definition with
        {
            Command = commandRes.Value,
            Args = resolvedArgs.Count == 0 ? [] : resolvedArgs.AsReadOnly(),
            WorkingDirectory = resolvedCwd,
            Environment = resolvedEnv,
            ShellExecutable = resolvedShellExe,
            ShellArgs = resolvedShellArgs,
            ProblemMatchers = resolvedMatchers,
        };

        return new TaskDefinitionResolutionResult(
            Succeeded: true,
            ResolvedDefinition: resolved,
            Diagnostics: []);
    }

    private static bool TryEvaluateVariable(
        string expr,
        string rawToken,
        TaskVariableContext context,
        string? fieldName,
        List<TaskVariableDiagnostic> diagnostics,
        out string value)
    {
        value = string.Empty;

        if (string.IsNullOrWhiteSpace(expr))
        {
            diagnostics.Add(new TaskVariableDiagnostic(
                TaskVariableDiagnosticCode.InvalidVariableSyntax,
                rawToken,
                "Variable expression cannot be empty.",
                fieldName));
            return false;
        }

        if (expr.StartsWith("env:", StringComparison.Ordinal))
        {
            var varName = expr["env:".Length..];
            if (string.IsNullOrWhiteSpace(varName) || !TaskEnvironmentPolicy.IsValidName(varName))
            {
                diagnostics.Add(new TaskVariableDiagnostic(
                    TaskVariableDiagnosticCode.InvalidVariableSyntax,
                    rawToken,
                    $"Invalid environment variable reference '{rawToken}'.",
                    fieldName));
                return false;
            }

            value = LookupEnvironmentVariable(varName, context.EnvironmentVariables) ?? string.Empty;
            return true;
        }

        if (expr.StartsWith("input:", StringComparison.Ordinal) ||
            expr.StartsWith("command:", StringComparison.Ordinal) ||
            expr.StartsWith("config:", StringComparison.Ordinal))
        {
            diagnostics.Add(new TaskVariableDiagnostic(
                TaskVariableDiagnosticCode.UnsupportedVariable,
                rawToken,
                $"Variable '{rawToken}' is not supported by the core task resolver.",
                fieldName));
            return false;
        }

        switch (expr)
        {
            case "workspaceFolder":
                return TryGetWorkspaceFolder(context, rawToken, fieldName, diagnostics, out value);

            case "workspaceFolderBasename":
                if (!TryGetWorkspaceFolder(context, rawToken, fieldName, diagnostics, out var wsFolder))
                    return false;
                var baseName = Path.GetFileName(wsFolder);
                value = string.IsNullOrEmpty(baseName) ? wsFolder : baseName;
                return true;

            case "file":
                return TryGetActiveFile(context, rawToken, fieldName, diagnostics, out value);

            case "fileBasename":
                if (!TryGetActiveFile(context, rawToken, fieldName, diagnostics, out var fileForBase))
                    return false;
                value = Path.GetFileName(fileForBase);
                return true;

            case "fileBasenameNoExtension":
                if (!TryGetActiveFile(context, rawToken, fieldName, diagnostics, out var fileForStem))
                    return false;
                value = Path.GetFileNameWithoutExtension(fileForStem);
                return true;

            case "fileDirname":
                if (!TryGetActiveFile(context, rawToken, fieldName, diagnostics, out var fileForDir))
                    return false;
                value = TrimTrailingSeparator(Path.GetDirectoryName(fileForDir) ?? string.Empty);
                return true;

            case "fileExtname":
                if (!TryGetActiveFile(context, rawToken, fieldName, diagnostics, out var fileForExt))
                    return false;
                value = Path.GetExtension(fileForExt);
                return true;

            case "relativeFile":
                if (!TryGetWorkspaceFolder(context, rawToken, fieldName, diagnostics, out var relWs) ||
                    !TryGetActiveFile(context, rawToken, fieldName, diagnostics, out var relFile))
                {
                    return false;
                }
                value = ComputeRelativePath(relWs, relFile);
                return true;

            case "relativeFileDirname":
                if (!TryGetWorkspaceFolder(context, rawToken, fieldName, diagnostics, out var relDirWs) ||
                    !TryGetActiveFile(context, rawToken, fieldName, diagnostics, out var relDirFile))
                {
                    return false;
                }
                var fileDir = TrimTrailingSeparator(Path.GetDirectoryName(relDirFile) ?? relDirWs);
                value = ComputeRelativePath(relDirWs, fileDir);
                return true;

            case "lineNumber":
                if (context.LineNumber is not { } lineNum || lineNum <= 0)
                {
                    diagnostics.Add(new TaskVariableDiagnostic(
                        TaskVariableDiagnosticCode.MissingLineNumber,
                        rawToken,
                        "Variable '${lineNumber}' requires a positive 1-based cursor line number.",
                        fieldName));
                    return false;
                }
                value = lineNum.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return true;

            case "pathSeparator":
            case "/":
                value = string.IsNullOrEmpty(context.PathSeparator)
                    ? Path.DirectorySeparatorChar.ToString()
                    : context.PathSeparator;
                return true;

            default:
                diagnostics.Add(new TaskVariableDiagnostic(
                    TaskVariableDiagnosticCode.UnknownVariable,
                    rawToken,
                    $"Unknown task variable '{rawToken}'.",
                    fieldName));
                return false;
        }
    }

    private static bool TryGetWorkspaceFolder(
        TaskVariableContext context,
        string rawToken,
        string? fieldName,
        List<TaskVariableDiagnostic> diagnostics,
        out string workspaceFolder)
    {
        if (string.IsNullOrWhiteSpace(context.WorkspaceFolder))
        {
            diagnostics.Add(new TaskVariableDiagnostic(
                TaskVariableDiagnosticCode.MissingWorkspaceFolder,
                rawToken,
                $"Variable '{rawToken}' requires a valid workspace folder.",
                fieldName));
            workspaceFolder = string.Empty;
            return false;
        }

        workspaceFolder = TrimTrailingSeparator(Path.GetFullPath(context.WorkspaceFolder));
        return true;
    }

    private static bool TryGetActiveFile(
        TaskVariableContext context,
        string rawToken,
        string? fieldName,
        List<TaskVariableDiagnostic> diagnostics,
        out string activeFile)
    {
        if (string.IsNullOrWhiteSpace(context.ActiveFile))
        {
            diagnostics.Add(new TaskVariableDiagnostic(
                TaskVariableDiagnosticCode.MissingActiveFile,
                rawToken,
                $"Variable '{rawToken}' requires an active file, but no active file is open.",
                fieldName));
            activeFile = string.Empty;
            return false;
        }

        activeFile = Path.GetFullPath(context.ActiveFile);
        return true;
    }

    private static string ComputeRelativePath(string workspaceFolder, string targetPath)
    {
        var relative = Path.GetRelativePath(workspaceFolder, targetPath);
        if (relative.StartsWith("..", StringComparison.Ordinal))
        {
            var realWs = LanguageServerConfigParser.NormalizePathWithRealTarget(workspaceFolder);
            var realTarget = LanguageServerConfigParser.NormalizePathWithRealTarget(targetPath);
            var realRelative = Path.GetRelativePath(realWs, realTarget);
            if (!realRelative.StartsWith("..", StringComparison.Ordinal))
                return realRelative;
        }

        return relative;
    }

    private static string? LookupEnvironmentVariable(
        string name,
        IReadOnlyDictionary<string, string>? customEnvironment)
    {
        if (customEnvironment is not null)
        {
            if (customEnvironment.TryGetValue(name, out var direct))
                return direct;

            if (OperatingSystem.IsWindows())
            {
                foreach (var kv in customEnvironment)
                {
                    if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase))
                        return kv.Value;
                }
            }

            return null;
        }

        return Environment.GetEnvironmentVariable(name);
    }

    private static string TrimTrailingSeparator(string fullPath)
    {
        if (string.IsNullOrEmpty(fullPath))
            return fullPath;

        var root = Path.GetPathRoot(fullPath);
        if (!string.IsNullOrEmpty(root) && string.Equals(fullPath, root, StringComparison.Ordinal))
            return fullPath;

        return Path.TrimEndingDirectorySeparator(fullPath);
    }
}

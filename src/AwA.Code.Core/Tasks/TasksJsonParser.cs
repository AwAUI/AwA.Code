using System.Text.Json;
using System.Text.RegularExpressions;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.LanguageServices;

namespace AwA.Code.Core.Tasks;

/// <summary>
/// Pure, reflection-free parser for VS Code <c>.vscode/tasks.json</c> (JSONC).
/// Reuses <see cref="JsoncParser"/> for comments and trailing commas, records explicit
/// <see cref="TaskParseDiagnostic"/> entries for unsupported fields and unknown task types,
/// enforces <see cref="TaskEnvironmentPolicy"/> on <c>options.env</c>, and never silently
/// downgrades unknown task types (such as <c>npm</c> or <c>gulp</c>) to shell execution.
/// </summary>
public static class TasksJsonParser
{
    private static readonly TimeSpan RegexValidationTimeout = TimeSpan.FromMilliseconds(250);

    public static string CreateStableTaskId(string workspaceRoot, string label)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(label);

        var normalizedRoot = NormalizeWorkspaceRoot(workspaceRoot);
        var rootHash = DiagnosticSanitizer.ComputeShortHash(normalizedRoot);
        return $"ws:{rootHash}:{label.Trim()}";
    }

    public static TasksJsonParseResult ParseFile(string tasksJsonPath, string workspaceRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tasksJsonPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);

        var bytes = File.ReadAllBytes(tasksJsonPath);
        var sourceId = DiagnosticSanitizer.AnonymizePath(tasksJsonPath);
        var jsonc = JsoncParser.ParseBytes(bytes, sourceId);
        return ParseJsoncResult(jsonc, workspaceRoot);
    }

    public static TasksJsonParseResult Parse(string jsoncText, string workspaceRoot, string? anonymousSourceId = null)
    {
        ArgumentNullException.ThrowIfNull(jsoncText);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);

        var jsonc = JsoncParser.ParseObject(jsoncText, anonymousSourceId);
        return ParseJsoncResult(jsonc, workspaceRoot);
    }

    private static TasksJsonParseResult ParseJsoncResult(JsoncParseResult jsonc, string workspaceRoot)
    {
        var diagnostics = new List<TaskParseDiagnostic>();
        var tasks = new List<TaskDefinition>();
        var unsupportedTasks = new List<UnsupportedTaskEntry>();

        if (!jsonc.Succeeded)
        {
            foreach (var diag in jsonc.Diagnostics)
            {
                diagnostics.Add(new TaskParseDiagnostic(
                    TaskParseDiagnosticSeverity.Error,
                    TaskParseDiagnosticCode.SyntaxError,
                    $"JSONC syntax error ({diag.Code}) at line {diag.Line}, column {diag.Column}.",
                    Line: diag.Line,
                    Column: diag.Column));
            }

            return new TasksJsonParseResult(
                Succeeded: false,
                Version: null,
                Tasks: tasks,
                UnsupportedTasks: unsupportedTasks,
                Diagnostics: diagnostics);
        }

        if (jsonc.IsEmpty || jsonc.RootElement is not { } root)
        {
            return new TasksJsonParseResult(
                Succeeded: true,
                Version: null,
                Tasks: tasks,
                UnsupportedTasks: unsupportedTasks,
                Diagnostics: diagnostics);
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Add(new TaskParseDiagnostic(
                TaskParseDiagnosticSeverity.Error,
                TaskParseDiagnosticCode.SyntaxError,
                "Root of tasks.json must be a JSON object."));
            return new TasksJsonParseResult(false, null, tasks, unsupportedTasks, diagnostics);
        }

        var normalizedRoot = NormalizeWorkspaceRoot(workspaceRoot);
        string? version = null;
        JsonElement? tasksElement = null;

        foreach (var prop in root.EnumerateObject())
        {
            switch (prop.Name)
            {
                case "version":
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        version = prop.Value.GetString()?.Trim();
                        if (!string.Equals(version, "2.0.0", StringComparison.Ordinal))
                        {
                            diagnostics.Add(new TaskParseDiagnostic(
                                TaskParseDiagnosticSeverity.Warning,
                                TaskParseDiagnosticCode.UnsupportedVersion,
                                $"tasks.json version '{version}' is not '2.0.0'; only the VS Code 2.0.0 schema subset is supported.",
                                FieldName: "version"));
                        }
                    }
                    else
                    {
                        diagnostics.Add(new TaskParseDiagnostic(
                            TaskParseDiagnosticSeverity.Warning,
                            TaskParseDiagnosticCode.InvalidFieldValue,
                            "Field 'version' must be a string.",
                            FieldName: "version"));
                    }
                    break;

                case "tasks":
                    tasksElement = prop.Value;
                    break;

                default:
                    diagnostics.Add(new TaskParseDiagnostic(
                        TaskParseDiagnosticSeverity.Warning,
                        TaskParseDiagnosticCode.UnsupportedField,
                        $"Top-level field '{prop.Name}' in tasks.json is not supported.",
                        FieldName: prop.Name));
                    break;
            }
        }

        if (tasksElement is null)
        {
            return new TasksJsonParseResult(true, version, tasks, unsupportedTasks, diagnostics);
        }

        if (tasksElement.Value.ValueKind != JsonValueKind.Array)
        {
            diagnostics.Add(new TaskParseDiagnostic(
                TaskParseDiagnosticSeverity.Error,
                TaskParseDiagnosticCode.InvalidTasksCollection,
                "Field 'tasks' must be an array of task definitions.",
                FieldName: "tasks"));
            return new TasksJsonParseResult(false, version, tasks, unsupportedTasks, diagnostics);
        }

        HashSet<string> seenIds = [with(StringComparer.Ordinal)];
        HashSet<string> seenLabels = [with(StringComparer.Ordinal)];
        int index = 0;

        foreach (var entry in tasksElement.Value.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
            {
                diagnostics.Add(new TaskParseDiagnostic(
                    TaskParseDiagnosticSeverity.Error,
                    TaskParseDiagnosticCode.InvalidTaskEntry,
                    $"Task entry at index {index} must be a JSON object.",
                    FieldName: $"tasks[{index}]"));
                index++;
                continue;
            }

            ParseTaskEntry(
                entry,
                index,
                normalizedRoot,
                seenIds,
                seenLabels,
                tasks,
                unsupportedTasks,
                diagnostics);
            index++;
        }

        return new TasksJsonParseResult(
            Succeeded: true,
            Version: version,
            Tasks: tasks,
            UnsupportedTasks: unsupportedTasks,
            Diagnostics: diagnostics);
    }

    private static void ParseTaskEntry(
        JsonElement obj,
        int index,
        string workspaceRoot,
        HashSet<string> seenIds,
        HashSet<string> seenLabels,
        List<TaskDefinition> tasks,
        List<UnsupportedTaskEntry> unsupportedTasks,
        List<TaskParseDiagnostic> diagnostics)
    {
        string? explicitId = null;
        string? label = null;
        string? detail = null;
        string? rawType = null;
        bool hasTypeProperty = false;
        string? command = null;
        List<string> args = [];
        List<TaskShellQuoting>? argQuotings = null;
        string? cwd = null;
        Dictionary<string, string>? env = null;
        string? shellExecutable = null;
        List<string>? shellArgs = null;
        TaskGroupKind group = TaskGroupKind.None;
        bool isDefaultGroup = false;
        List<string> dependsOn = [];
        TaskDependsOrder dependsOrder = TaskDependsOrder.Parallel;
        bool isBackground = false;
        bool backgroundActiveOnStart = false;
        string? backgroundReadyPattern = null;
        string? backgroundBeginsPattern = null;
        string? backgroundEndsPattern = null;
        List<TaskProblemMatcherSpec> problemMatchers = [];
        TaskPresentationOptions presentation = TaskPresentationOptions.Default;

        // First pass: capture label so subsequent diagnostics can reference it.
        if (obj.TryGetProperty("label", out var labelFirst) && labelFirst.ValueKind == JsonValueKind.String)
        {
            var candidateLabel = labelFirst.GetString()?.Trim();
            if (!string.IsNullOrEmpty(candidateLabel))
                label = candidateLabel;
        }

        string taskLabelRef = label ?? $"tasks[{index}]";

        foreach (var prop in obj.EnumerateObject())
        {
            switch (prop.Name)
            {
                case "id":
                    if (prop.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(prop.Value.GetString()))
                    {
                        explicitId = prop.Value.GetString()!.Trim();
                    }
                    else
                    {
                        diagnostics.Add(new TaskParseDiagnostic(
                            TaskParseDiagnosticSeverity.Warning,
                            TaskParseDiagnosticCode.InvalidFieldValue,
                            "Field 'id' must be a non-empty string.",
                            TaskLabel: taskLabelRef,
                            FieldName: "id"));
                    }
                    break;

                case "label":
                    if (prop.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(prop.Value.GetString()))
                    {
                        diagnostics.Add(new TaskParseDiagnostic(
                            TaskParseDiagnosticSeverity.Error,
                            TaskParseDiagnosticCode.MissingLabel,
                            $"Task at index {index} has an empty or non-string 'label'.",
                            TaskLabel: taskLabelRef,
                            FieldName: "label"));
                    }
                    break;

                case "detail":
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        detail = prop.Value.GetString();
                    }
                    else if (prop.Value.ValueKind != JsonValueKind.Null)
                    {
                        diagnostics.Add(new TaskParseDiagnostic(
                            TaskParseDiagnosticSeverity.Warning,
                            TaskParseDiagnosticCode.InvalidFieldValue,
                            "Field 'detail' must be a string.",
                            TaskLabel: taskLabelRef,
                            FieldName: "detail"));
                    }
                    break;

                case "type":
                    hasTypeProperty = true;
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        rawType = prop.Value.GetString()?.Trim();
                    }
                    else
                    {
                        rawType = prop.Value.GetRawText();
                    }
                    break;

                case "command":
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        command = prop.Value.GetString()?.Trim();
                    }
                    else if (prop.Value.ValueKind != JsonValueKind.Null)
                    {
                        diagnostics.Add(new TaskParseDiagnostic(
                            TaskParseDiagnosticSeverity.Error,
                            TaskParseDiagnosticCode.InvalidFieldValue,
                            "Field 'command' must be a string.",
                            TaskLabel: taskLabelRef,
                            FieldName: "command"));
                    }
                    break;

                case "args":
                    ParseArgs(prop.Value, taskLabelRef, args, ref argQuotings, diagnostics);
                    break;

                case "options":
                    ParseOptions(prop.Value, taskLabelRef, ref cwd, ref env, ref shellExecutable, ref shellArgs, diagnostics);
                    break;

                case "group":
                    ParseGroup(prop.Value, taskLabelRef, out group, out isDefaultGroup, diagnostics);
                    break;

                case "dependsOn":
                    ParseDependsOn(prop.Value, taskLabelRef, dependsOn, diagnostics);
                    break;

                case "dependsOrder":
                    ParseDependsOrder(prop.Value, taskLabelRef, ref dependsOrder, diagnostics);
                    break;

                case "isBackground":
                    if (prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        isBackground = prop.Value.GetBoolean();
                    }
                    else
                    {
                        diagnostics.Add(new TaskParseDiagnostic(
                            TaskParseDiagnosticSeverity.Warning,
                            TaskParseDiagnosticCode.InvalidFieldValue,
                            "Field 'isBackground' must be a boolean.",
                            TaskLabel: taskLabelRef,
                            FieldName: "isBackground"));
                    }
                    break;

                case "problemMatcher":
                    ParseProblemMatchers(prop.Value, taskLabelRef, problemMatchers, diagnostics);
                    break;

                case "presentation":
                    ParsePresentation(prop.Value, taskLabelRef, ref presentation, diagnostics);
                    break;

                default:
                    diagnostics.Add(new TaskParseDiagnostic(
                        TaskParseDiagnosticSeverity.Warning,
                        TaskParseDiagnosticCode.UnsupportedField,
                        $"Task field '{prop.Name}' is not supported.",
                        TaskLabel: taskLabelRef,
                        FieldName: prop.Name));
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(label))
        {
            if (!obj.TryGetProperty("label", out _))
            {
                diagnostics.Add(new TaskParseDiagnostic(
                    TaskParseDiagnosticSeverity.Error,
                    TaskParseDiagnosticCode.MissingLabel,
                    $"Task at index {index} is missing required 'label' field.",
                    TaskLabel: taskLabelRef,
                    FieldName: "label"));
            }

            unsupportedTasks.Add(new UnsupportedTaskEntry(
                Label: null,
                RawType: rawType,
                Code: TaskParseDiagnosticCode.MissingLabel,
                Reason: "Task is missing a valid 'label'."));
            return;
        }

        // Determine execution type strictly: ONLY "process" or "shell" are supported.
        // Unknown task types (e.g. "npm", "gulp") are NEVER silently converted to shell!
        TaskExecutionType executionType;
        if (hasTypeProperty)
        {
            if (string.Equals(rawType, "process", StringComparison.OrdinalIgnoreCase))
            {
                executionType = TaskExecutionType.Process;
            }
            else if (string.Equals(rawType, "shell", StringComparison.OrdinalIgnoreCase))
            {
                executionType = TaskExecutionType.Shell;
            }
            else
            {
                var reason = $"Task type '{rawType}' is not supported; only 'process' and 'shell' tasks are supported.";
                diagnostics.Add(new TaskParseDiagnostic(
                    TaskParseDiagnosticSeverity.Error,
                    TaskParseDiagnosticCode.UnsupportedTaskType,
                    reason,
                    TaskLabel: label,
                    FieldName: "type"));
                unsupportedTasks.Add(new UnsupportedTaskEntry(
                    Label: label,
                    RawType: rawType,
                    Code: TaskParseDiagnosticCode.UnsupportedTaskType,
                    Reason: reason));
                return;
            }
        }
        else if (string.IsNullOrWhiteSpace(command) && dependsOn.Count > 0)
        {
            // Pure VS Code compound/aggregate task (no command, only dependsOn).
            executionType = TaskExecutionType.Process;
        }
        else
        {
            const string reason = "Task is missing required 'type' field ('process' or 'shell') and will not be silently treated as a shell task.";
            diagnostics.Add(new TaskParseDiagnostic(
                TaskParseDiagnosticSeverity.Error,
                TaskParseDiagnosticCode.MissingTaskType,
                reason,
                TaskLabel: label,
                FieldName: "type"));
            unsupportedTasks.Add(new UnsupportedTaskEntry(
                Label: label,
                RawType: null,
                Code: TaskParseDiagnosticCode.MissingTaskType,
                Reason: reason));
            return;
        }

        if (string.IsNullOrWhiteSpace(command) && dependsOn.Count == 0)
        {
            const string reason = "Task is missing required 'command' field.";
            diagnostics.Add(new TaskParseDiagnostic(
                TaskParseDiagnosticSeverity.Error,
                TaskParseDiagnosticCode.MissingCommand,
                reason,
                TaskLabel: label,
                FieldName: "command"));
            unsupportedTasks.Add(new UnsupportedTaskEntry(
                Label: label,
                RawType: rawType,
                Code: TaskParseDiagnosticCode.MissingCommand,
                Reason: reason));
            return;
        }

        if (executionType == TaskExecutionType.Process && (shellExecutable is not null || shellArgs is not null))
        {
            diagnostics.Add(new TaskParseDiagnostic(
                TaskParseDiagnosticSeverity.Warning,
                TaskParseDiagnosticCode.UnsupportedField,
                "Field 'options.shell' is ignored on 'process' tasks.",
                TaskLabel: label,
                FieldName: "options.shell"));
            shellExecutable = null;
            shellArgs = null;
        }

        // Propagate background patterns from problem matchers (custom or built-in like $tsc-watch).
        for (int i = 0; i < problemMatchers.Count; i++)
        {
            var bg = ResolveEffectiveBackgroundPattern(problemMatchers[i]);
            if (bg is null)
                continue;

            backgroundActiveOnStart |= bg.ActiveOnStart;
            backgroundBeginsPattern ??= bg.BeginsPattern;
            backgroundEndsPattern ??= bg.EndsPattern;
            backgroundReadyPattern ??= bg.EndsPattern;
        }

        var taskId = explicitId ?? CreateStableTaskId(workspaceRoot, label);
        if (!seenIds.Add(taskId))
        {
            diagnostics.Add(new TaskParseDiagnostic(
                TaskParseDiagnosticSeverity.Error,
                TaskParseDiagnosticCode.DuplicateTaskId,
                $"Duplicate task id '{taskId}' for label '{label}'.",
                TaskLabel: label,
                FieldName: explicitId is not null ? "id" : "label"));
            return;
        }

        if (!seenLabels.Add(label))
        {
            diagnostics.Add(new TaskParseDiagnostic(
                TaskParseDiagnosticSeverity.Warning,
                TaskParseDiagnosticCode.DuplicateTaskLabel,
                $"Duplicate task label '{label}' in tasks.json.",
                TaskLabel: label,
                FieldName: "label"));
        }

        tasks.Add(new TaskDefinition
        {
            Id = taskId,
            WorkspaceRoot = workspaceRoot,
            Label = label,
            Detail = detail,
            ExecutionType = executionType,
            Command = command ?? string.Empty,
            Args = args.Count == 0 ? [] : args.AsReadOnly(),
            ArgQuotings = argQuotings is { Count: > 0 } ? argQuotings.AsReadOnly() : null,
            WorkingDirectory = cwd,
            Environment = env is { Count: > 0 } ? env.AsReadOnly() : null,
            Group = group,
            IsDefaultGroup = isDefaultGroup,
            DependsOn = dependsOn.Count == 0 ? [] : dependsOn.AsReadOnly(),
            DependsOrder = dependsOrder,
            IsBackground = isBackground,
            BackgroundActiveOnStart = backgroundActiveOnStart,
            BackgroundReadyPattern = backgroundReadyPattern,
            BackgroundBeginsPattern = backgroundBeginsPattern,
            BackgroundEndsPattern = backgroundEndsPattern,
            ProblemMatchers = problemMatchers.Count == 0 ? [] : problemMatchers.AsReadOnly(),
            RevealKind = presentation.Reveal,
            Presentation = presentation,
            ShellExecutable = shellExecutable,
            ShellArgs = shellArgs is { Count: > 0 } ? shellArgs.AsReadOnly() : null,
            IsSupported = true,
        });
    }

    private static TaskBackgroundPattern? ResolveEffectiveBackgroundPattern(TaskProblemMatcherSpec spec)
    {
        if (spec.Background is not null)
            return spec.Background;

        var lookupName = spec.Name ?? spec.BaseName;
        if (!string.IsNullOrWhiteSpace(lookupName) &&
            TaskProblemMatcherCatalog.TryGetBuiltInBackgroundPattern(lookupName, out var builtInBg))
        {
            return builtInBg;
        }

        return null;
    }

    private static void ParseArgs(
        JsonElement argsElement,
        string taskLabel,
        List<string> args,
        ref List<TaskShellQuoting>? argQuotings,
        List<TaskParseDiagnostic> diagnostics)
    {
        if (argsElement.ValueKind == JsonValueKind.Null)
            return;

        if (argsElement.ValueKind != JsonValueKind.Array)
        {
            diagnostics.Add(new TaskParseDiagnostic(
                TaskParseDiagnosticSeverity.Error,
                TaskParseDiagnosticCode.InvalidFieldValue,
                "Field 'args' must be an array of strings.",
                TaskLabel: taskLabel,
                FieldName: "args"));
            return;
        }

        int argIndex = 0;
        foreach (var item in argsElement.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                args.Add(item.GetString()!);
                argQuotings?.Add(TaskShellQuoting.Default);
            }
            else if (item.ValueKind == JsonValueKind.Object &&
                     item.TryGetProperty("value", out var valueProp) &&
                     valueProp.ValueKind == JsonValueKind.String)
            {
                var quoting = TaskShellQuoting.Default;
                foreach (var sub in item.EnumerateObject())
                {
                    if (sub.Name is "value")
                        continue;

                    if (sub.Name is "quoting")
                    {
                        if (sub.Value.ValueKind == JsonValueKind.String &&
                            TryParseShellQuoting(sub.Value.GetString(), out var parsedQuoting))
                        {
                            quoting = parsedQuoting;
                        }
                        else
                        {
                            diagnostics.Add(new TaskParseDiagnostic(
                                TaskParseDiagnosticSeverity.Warning,
                                TaskParseDiagnosticCode.InvalidFieldValue,
                                $"Field 'args[{argIndex}].quoting' must be 'escape', 'strong', or 'weak'.",
                                TaskLabel: taskLabel,
                                FieldName: $"args[{argIndex}].quoting"));
                        }
                        continue;
                    }

                    diagnostics.Add(new TaskParseDiagnostic(
                        TaskParseDiagnosticSeverity.Warning,
                        TaskParseDiagnosticCode.UnsupportedField,
                        $"Argument object field 'args[{argIndex}].{sub.Name}' is not supported.",
                        TaskLabel: taskLabel,
                        FieldName: $"args[{argIndex}].{sub.Name}"));
                }

                if (quoting != TaskShellQuoting.Default && argQuotings is null)
                {
                    argQuotings = [with(capacity: args.Count + 1)];
                    for (int prev = 0; prev < args.Count; prev++)
                        argQuotings.Add(TaskShellQuoting.Default);
                }

                args.Add(valueProp.GetString()!);
                argQuotings?.Add(quoting);
            }
            else
            {
                diagnostics.Add(new TaskParseDiagnostic(
                    TaskParseDiagnosticSeverity.Error,
                    TaskParseDiagnosticCode.InvalidFieldValue,
                    $"Argument at index {argIndex} must be a string.",
                    TaskLabel: taskLabel,
                    FieldName: $"args[{argIndex}]"));
            }

            argIndex++;
        }
    }

    private static bool TryParseShellQuoting(string? value, out TaskShellQuoting quoting)
    {
        var trimmed = value?.Trim();
        if (string.Equals(trimmed, "escape", StringComparison.OrdinalIgnoreCase))
        {
            quoting = TaskShellQuoting.Escape;
            return true;
        }
        if (string.Equals(trimmed, "strong", StringComparison.OrdinalIgnoreCase))
        {
            quoting = TaskShellQuoting.Strong;
            return true;
        }
        if (string.Equals(trimmed, "weak", StringComparison.OrdinalIgnoreCase))
        {
            quoting = TaskShellQuoting.Weak;
            return true;
        }

        quoting = TaskShellQuoting.Default;
        return false;
    }

    private static void ParseOptions(
        JsonElement optionsElement,
        string taskLabel,
        ref string? cwd,
        ref Dictionary<string, string>? env,
        ref string? shellExecutable,
        ref List<string>? shellArgs,
        List<TaskParseDiagnostic> diagnostics)
    {
        if (optionsElement.ValueKind == JsonValueKind.Null)
            return;

        if (optionsElement.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Add(new TaskParseDiagnostic(
                TaskParseDiagnosticSeverity.Warning,
                TaskParseDiagnosticCode.InvalidFieldValue,
                "Field 'options' must be an object.",
                TaskLabel: taskLabel,
                FieldName: "options"));
            return;
        }

        foreach (var prop in optionsElement.EnumerateObject())
        {
            switch (prop.Name)
            {
                case "cwd":
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        var val = prop.Value.GetString()?.Trim();
                        if (!string.IsNullOrEmpty(val))
                            cwd = val;
                    }
                    else if (prop.Value.ValueKind != JsonValueKind.Null)
                    {
                        diagnostics.Add(new TaskParseDiagnostic(
                            TaskParseDiagnosticSeverity.Warning,
                            TaskParseDiagnosticCode.InvalidFieldValue,
                            "Field 'options.cwd' must be a string.",
                            TaskLabel: taskLabel,
                            FieldName: "options.cwd"));
                    }
                    break;

                case "env":
                    ParseEnv(prop.Value, taskLabel, ref env, diagnostics);
                    break;

                case "shell":
                    ParseShellOptions(prop.Value, taskLabel, ref shellExecutable, ref shellArgs, diagnostics);
                    break;

                default:
                    diagnostics.Add(new TaskParseDiagnostic(
                        TaskParseDiagnosticSeverity.Warning,
                        TaskParseDiagnosticCode.UnsupportedField,
                        $"Option field 'options.{prop.Name}' is not supported.",
                        TaskLabel: taskLabel,
                        FieldName: $"options.{prop.Name}"));
                    break;
            }
        }
    }

    private static void ParseEnv(
        JsonElement envElement,
        string taskLabel,
        ref Dictionary<string, string>? env,
        List<TaskParseDiagnostic> diagnostics)
    {
        if (envElement.ValueKind == JsonValueKind.Null)
            return;

        if (envElement.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Add(new TaskParseDiagnostic(
                TaskParseDiagnosticSeverity.Error,
                TaskParseDiagnosticCode.InvalidFieldValue,
                "Field 'options.env' must be an object mapping variable names to strings.",
                TaskLabel: taskLabel,
                FieldName: "options.env"));
            return;
        }

        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        env ??= new Dictionary<string, string>(comparer);

        foreach (var entry in envElement.EnumerateObject())
        {
            var key = entry.Name;
            if (!TaskEnvironmentPolicy.IsValidName(key))
            {
                diagnostics.Add(new TaskParseDiagnostic(
                    TaskParseDiagnosticSeverity.Error,
                    TaskParseDiagnosticCode.InvalidFieldValue,
                    $"Environment variable name '{key}' is invalid.",
                    TaskLabel: taskLabel,
                    FieldName: $"options.env.{key}"));
                continue;
            }

            if (TaskEnvironmentPolicy.IsDisallowed(key))
            {
                diagnostics.Add(new TaskParseDiagnostic(
                    TaskParseDiagnosticSeverity.Error,
                    TaskParseDiagnosticCode.DisallowedEnvironmentVariable,
                    $"Environment variable '{key}' is blocked by security policy and will not be injected.",
                    TaskLabel: taskLabel,
                    FieldName: $"options.env.{key}"));
                continue;
            }

            if (entry.Value.ValueKind != JsonValueKind.String)
            {
                diagnostics.Add(new TaskParseDiagnostic(
                    TaskParseDiagnosticSeverity.Error,
                    TaskParseDiagnosticCode.InvalidFieldValue,
                    $"Environment variable '{key}' value must be a string.",
                    TaskLabel: taskLabel,
                    FieldName: $"options.env.{key}"));
                continue;
            }

            var val = entry.Value.GetString()!;
            if (!TaskEnvironmentPolicy.IsValidValue(val))
            {
                diagnostics.Add(new TaskParseDiagnostic(
                    TaskParseDiagnosticSeverity.Error,
                    TaskParseDiagnosticCode.InvalidFieldValue,
                    $"Environment variable '{key}' contains forbidden control or NUL characters.",
                    TaskLabel: taskLabel,
                    FieldName: $"options.env.{key}"));
                continue;
            }

            env[key] = val;
        }
    }

    private static void ParseShellOptions(
        JsonElement shellElement,
        string taskLabel,
        ref string? shellExecutable,
        ref List<string>? shellArgs,
        List<TaskParseDiagnostic> diagnostics)
    {
        if (shellElement.ValueKind == JsonValueKind.Null)
            return;

        if (shellElement.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Add(new TaskParseDiagnostic(
                TaskParseDiagnosticSeverity.Warning,
                TaskParseDiagnosticCode.InvalidFieldValue,
                "Field 'options.shell' must be an object.",
                TaskLabel: taskLabel,
                FieldName: "options.shell"));
            return;
        }

        foreach (var prop in shellElement.EnumerateObject())
        {
            switch (prop.Name)
            {
                case "executable":
                    if (prop.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(prop.Value.GetString()))
                    {
                        shellExecutable = prop.Value.GetString()!.Trim();
                    }
                    else
                    {
                        diagnostics.Add(new TaskParseDiagnostic(
                            TaskParseDiagnosticSeverity.Warning,
                            TaskParseDiagnosticCode.InvalidFieldValue,
                            "Field 'options.shell.executable' must be a non-empty string.",
                            TaskLabel: taskLabel,
                            FieldName: "options.shell.executable"));
                    }
                    break;

                case "args":
                    if (prop.Value.ValueKind == JsonValueKind.Array)
                    {
                        shellArgs = [];
                        foreach (var item in prop.Value.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.String)
                            {
                                shellArgs.Add(item.GetString()!);
                            }
                            else
                            {
                                diagnostics.Add(new TaskParseDiagnostic(
                                    TaskParseDiagnosticSeverity.Warning,
                                    TaskParseDiagnosticCode.InvalidFieldValue,
                                    "Elements of 'options.shell.args' must be strings.",
                                    TaskLabel: taskLabel,
                                    FieldName: "options.shell.args"));
                            }
                        }
                    }
                    else
                    {
                        diagnostics.Add(new TaskParseDiagnostic(
                            TaskParseDiagnosticSeverity.Warning,
                            TaskParseDiagnosticCode.InvalidFieldValue,
                            "Field 'options.shell.args' must be an array of strings.",
                            TaskLabel: taskLabel,
                            FieldName: "options.shell.args"));
                    }
                    break;

                default:
                    diagnostics.Add(new TaskParseDiagnostic(
                        TaskParseDiagnosticSeverity.Warning,
                        TaskParseDiagnosticCode.UnsupportedField,
                        $"Field 'options.shell.{prop.Name}' is not supported.",
                        TaskLabel: taskLabel,
                        FieldName: $"options.shell.{prop.Name}"));
                    break;
            }
        }
    }

    private static void ParseGroup(
        JsonElement groupElement,
        string taskLabel,
        out TaskGroupKind group,
        out bool isDefault,
        List<TaskParseDiagnostic> diagnostics)
    {
        group = TaskGroupKind.None;
        isDefault = false;

        if (groupElement.ValueKind == JsonValueKind.Null)
            return;

        if (groupElement.ValueKind == JsonValueKind.String)
        {
            if (!TryParseGroupKind(groupElement.GetString(), out group))
            {
                diagnostics.Add(new TaskParseDiagnostic(
                    TaskParseDiagnosticSeverity.Warning,
                    TaskParseDiagnosticCode.InvalidFieldValue,
                    $"Unknown task group '{groupElement.GetString()}'. Expected 'build', 'test', or 'none'.",
                    TaskLabel: taskLabel,
                    FieldName: "group"));
            }
            return;
        }

        if (groupElement.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Add(new TaskParseDiagnostic(
                TaskParseDiagnosticSeverity.Warning,
                TaskParseDiagnosticCode.InvalidFieldValue,
                "Field 'group' must be a string or an object with 'kind' and optional 'isDefault'.",
                TaskLabel: taskLabel,
                FieldName: "group"));
            return;
        }

        foreach (var prop in groupElement.EnumerateObject())
        {
            switch (prop.Name)
            {
                case "kind":
                    if (prop.Value.ValueKind != JsonValueKind.String || !TryParseGroupKind(prop.Value.GetString(), out group))
                    {
                        diagnostics.Add(new TaskParseDiagnostic(
                            TaskParseDiagnosticSeverity.Warning,
                            TaskParseDiagnosticCode.InvalidFieldValue,
                            "Field 'group.kind' must be 'build', 'test', or 'none'.",
                            TaskLabel: taskLabel,
                            FieldName: "group.kind"));
                    }
                    break;

                case "isDefault":
                    if (prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        isDefault = prop.Value.GetBoolean();
                    }
                    else
                    {
                        diagnostics.Add(new TaskParseDiagnostic(
                            TaskParseDiagnosticSeverity.Warning,
                            TaskParseDiagnosticCode.InvalidFieldValue,
                            "Field 'group.isDefault' must be a boolean.",
                            TaskLabel: taskLabel,
                            FieldName: "group.isDefault"));
                    }
                    break;

                default:
                    diagnostics.Add(new TaskParseDiagnostic(
                        TaskParseDiagnosticSeverity.Warning,
                        TaskParseDiagnosticCode.UnsupportedField,
                        $"Field 'group.{prop.Name}' is not supported.",
                        TaskLabel: taskLabel,
                        FieldName: $"group.{prop.Name}"));
                    break;
            }
        }
    }

    private static bool TryParseGroupKind(string? value, out TaskGroupKind kind)
    {
        if (string.Equals(value, "build", StringComparison.OrdinalIgnoreCase))
        {
            kind = TaskGroupKind.Build;
            return true;
        }
        if (string.Equals(value, "test", StringComparison.OrdinalIgnoreCase))
        {
            kind = TaskGroupKind.Test;
            return true;
        }
        if (string.Equals(value, "none", StringComparison.OrdinalIgnoreCase))
        {
            kind = TaskGroupKind.None;
            return true;
        }

        kind = TaskGroupKind.None;
        return false;
    }

    private static void ParseDependsOn(
        JsonElement depElement,
        string taskLabel,
        List<string> dependsOn,
        List<TaskParseDiagnostic> diagnostics)
    {
        if (depElement.ValueKind == JsonValueKind.Null)
            return;

        if (depElement.ValueKind == JsonValueKind.String)
        {
            var dep = depElement.GetString()?.Trim();
            if (!string.IsNullOrEmpty(dep))
            {
                dependsOn.Add(dep);
            }
            else
            {
                diagnostics.Add(new TaskParseDiagnostic(
                    TaskParseDiagnosticSeverity.Warning,
                    TaskParseDiagnosticCode.InvalidFieldValue,
                    "Field 'dependsOn' must not be empty.",
                    TaskLabel: taskLabel,
                    FieldName: "dependsOn"));
            }
            return;
        }

        if (depElement.ValueKind != JsonValueKind.Array)
        {
            diagnostics.Add(new TaskParseDiagnostic(
                TaskParseDiagnosticSeverity.Error,
                TaskParseDiagnosticCode.InvalidFieldValue,
                "Field 'dependsOn' must be a string or an array of task labels/IDs.",
                TaskLabel: taskLabel,
                FieldName: "dependsOn"));
            return;
        }

        int depIndex = 0;
        foreach (var item in depElement.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
            {
                dependsOn.Add(item.GetString()!.Trim());
            }
            else
            {
                diagnostics.Add(new TaskParseDiagnostic(
                    TaskParseDiagnosticSeverity.Warning,
                    TaskParseDiagnosticCode.InvalidFieldValue,
                    $"Dependency entry 'dependsOn[{depIndex}]' must be a non-empty string.",
                    TaskLabel: taskLabel,
                    FieldName: $"dependsOn[{depIndex}]"));
            }
            depIndex++;
        }
    }

    private static void ParseDependsOrder(
        JsonElement orderElement,
        string taskLabel,
        ref TaskDependsOrder dependsOrder,
        List<TaskParseDiagnostic> diagnostics)
    {
        if (orderElement.ValueKind == JsonValueKind.Null)
            return;

        if (orderElement.ValueKind == JsonValueKind.String)
        {
            var val = orderElement.GetString()?.Trim();
            if (string.Equals(val, "parallel", StringComparison.OrdinalIgnoreCase))
            {
                dependsOrder = TaskDependsOrder.Parallel;
                return;
            }
            if (string.Equals(val, "sequence", StringComparison.OrdinalIgnoreCase))
            {
                dependsOrder = TaskDependsOrder.Sequence;
                return;
            }
        }

        diagnostics.Add(new TaskParseDiagnostic(
            TaskParseDiagnosticSeverity.Warning,
            TaskParseDiagnosticCode.InvalidFieldValue,
            "Field 'dependsOrder' must be 'parallel' or 'sequence'.",
            TaskLabel: taskLabel,
            FieldName: "dependsOrder"));
    }

    private static void ParsePresentation(
        JsonElement presentationElement,
        string taskLabel,
        ref TaskPresentationOptions presentation,
        List<TaskParseDiagnostic> diagnostics)
    {
        if (presentationElement.ValueKind == JsonValueKind.Null)
            return;

        if (presentationElement.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Add(new TaskParseDiagnostic(
                TaskParseDiagnosticSeverity.Warning,
                TaskParseDiagnosticCode.InvalidFieldValue,
                "Field 'presentation' must be an object.",
                TaskLabel: taskLabel,
                FieldName: "presentation"));
            return;
        }

        var reveal = presentation.Reveal;
        var echo = presentation.Echo;
        var focus = presentation.Focus;
        var panel = presentation.Panel;
        var showReuseMessage = presentation.ShowReuseMessage;
        var clear = presentation.Clear;
        var group = presentation.Group;
        var close = presentation.Close;
        var revealProblems = presentation.RevealProblems;

        foreach (var prop in presentationElement.EnumerateObject())
        {
            var field = $"presentation.{prop.Name}";
            switch (prop.Name)
            {
                case "reveal":
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        var val = prop.Value.GetString()?.Trim();
                        if (string.Equals(val, "always", StringComparison.OrdinalIgnoreCase))
                            reveal = TaskRevealKind.Always;
                        else if (string.Equals(val, "silent", StringComparison.OrdinalIgnoreCase))
                            reveal = TaskRevealKind.Silent;
                        else if (string.Equals(val, "never", StringComparison.OrdinalIgnoreCase))
                            reveal = TaskRevealKind.Never;
                        else
                        {
                            diagnostics.Add(new TaskParseDiagnostic(
                                TaskParseDiagnosticSeverity.Warning,
                                TaskParseDiagnosticCode.InvalidFieldValue,
                                $"Field 'presentation.reveal' value '{val}' is invalid. Expected 'always', 'silent', or 'never'.",
                                TaskLabel: taskLabel,
                                FieldName: field));
                        }
                    }
                    else
                    {
                        diagnostics.Add(new TaskParseDiagnostic(
                            TaskParseDiagnosticSeverity.Warning,
                            TaskParseDiagnosticCode.InvalidFieldValue,
                            "Field 'presentation.reveal' must be a string.",
                            TaskLabel: taskLabel,
                            FieldName: field));
                    }
                    break;

                case "echo":
                    TryReadPresentationBool(prop.Value, taskLabel, field, ref echo, diagnostics);
                    break;

                case "focus":
                    TryReadPresentationBool(prop.Value, taskLabel, field, ref focus, diagnostics);
                    break;

                case "panel":
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        var val = prop.Value.GetString()?.Trim();
                        if (string.Equals(val, "shared", StringComparison.OrdinalIgnoreCase))
                            panel = TaskPanelKind.Shared;
                        else if (string.Equals(val, "dedicated", StringComparison.OrdinalIgnoreCase))
                            panel = TaskPanelKind.Dedicated;
                        else if (string.Equals(val, "new", StringComparison.OrdinalIgnoreCase))
                            panel = TaskPanelKind.New;
                        else
                        {
                            diagnostics.Add(new TaskParseDiagnostic(
                                TaskParseDiagnosticSeverity.Warning,
                                TaskParseDiagnosticCode.InvalidFieldValue,
                                $"Field 'presentation.panel' value '{val}' is invalid. Expected 'shared', 'dedicated', or 'new'.",
                                TaskLabel: taskLabel,
                                FieldName: field));
                        }
                    }
                    else
                    {
                        diagnostics.Add(new TaskParseDiagnostic(
                            TaskParseDiagnosticSeverity.Warning,
                            TaskParseDiagnosticCode.InvalidFieldValue,
                            "Field 'presentation.panel' must be a string.",
                            TaskLabel: taskLabel,
                            FieldName: field));
                    }
                    break;

                case "showReuseMessage":
                    TryReadPresentationBool(prop.Value, taskLabel, field, ref showReuseMessage, diagnostics);
                    break;

                case "clear":
                    TryReadPresentationBool(prop.Value, taskLabel, field, ref clear, diagnostics);
                    break;

                case "group":
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        var val = prop.Value.GetString()?.Trim();
                        group = string.IsNullOrEmpty(val) ? null : val;
                    }
                    else if (prop.Value.ValueKind == JsonValueKind.Null)
                    {
                        group = null;
                    }
                    else
                    {
                        diagnostics.Add(new TaskParseDiagnostic(
                            TaskParseDiagnosticSeverity.Warning,
                            TaskParseDiagnosticCode.InvalidFieldValue,
                            "Field 'presentation.group' must be a string.",
                            TaskLabel: taskLabel,
                            FieldName: field));
                    }
                    break;

                case "close":
                    TryReadPresentationBool(prop.Value, taskLabel, field, ref close, diagnostics);
                    break;

                case "revealProblems":
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        var val = prop.Value.GetString()?.Trim();
                        if (string.Equals(val, "always", StringComparison.OrdinalIgnoreCase))
                            revealProblems = TaskRevealProblemsKind.Always;
                        else if (string.Equals(val, "onProblem", StringComparison.OrdinalIgnoreCase))
                            revealProblems = TaskRevealProblemsKind.OnProblem;
                        else if (string.Equals(val, "never", StringComparison.OrdinalIgnoreCase))
                            revealProblems = TaskRevealProblemsKind.Never;
                        else
                        {
                            diagnostics.Add(new TaskParseDiagnostic(
                                TaskParseDiagnosticSeverity.Warning,
                                TaskParseDiagnosticCode.InvalidFieldValue,
                                $"Field 'presentation.revealProblems' value '{val}' is invalid. Expected 'always', 'onProblem', or 'never'.",
                                TaskLabel: taskLabel,
                                FieldName: field));
                        }
                    }
                    else
                    {
                        diagnostics.Add(new TaskParseDiagnostic(
                            TaskParseDiagnosticSeverity.Warning,
                            TaskParseDiagnosticCode.InvalidFieldValue,
                            "Field 'presentation.revealProblems' must be a string.",
                            TaskLabel: taskLabel,
                            FieldName: field));
                    }
                    break;

                default:
                    diagnostics.Add(new TaskParseDiagnostic(
                        TaskParseDiagnosticSeverity.Warning,
                        TaskParseDiagnosticCode.UnsupportedField,
                        $"Field '{field}' is not supported.",
                        TaskLabel: taskLabel,
                        FieldName: field));
                    break;
            }
        }

        presentation = new TaskPresentationOptions(
            Reveal: reveal,
            Echo: echo,
            Focus: focus,
            Panel: panel,
            ShowReuseMessage: showReuseMessage,
            Clear: clear,
            Group: group,
            Close: close,
            RevealProblems: revealProblems);
    }

    private static void TryReadPresentationBool(
        JsonElement value,
        string taskLabel,
        string fieldName,
        ref bool target,
        List<TaskParseDiagnostic> diagnostics)
    {
        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            target = value.GetBoolean();
        }
        else
        {
            diagnostics.Add(new TaskParseDiagnostic(
                TaskParseDiagnosticSeverity.Warning,
                TaskParseDiagnosticCode.InvalidFieldValue,
                $"Field '{fieldName}' must be a boolean.",
                TaskLabel: taskLabel,
                FieldName: fieldName));
        }
    }

    private static void ParseProblemMatchers(
        JsonElement matcherElement,
        string taskLabel,
        List<TaskProblemMatcherSpec> matchers,
        List<TaskParseDiagnostic> diagnostics)
    {
        if (matcherElement.ValueKind == JsonValueKind.Null)
            return;

        if (matcherElement.ValueKind == JsonValueKind.String)
        {
            ParseProblemMatcherString(matcherElement.GetString(), taskLabel, "problemMatcher", matchers, diagnostics);
            return;
        }

        if (matcherElement.ValueKind == JsonValueKind.Object)
        {
            var spec = ParseProblemMatcherObject(matcherElement, taskLabel, "problemMatcher", diagnostics);
            if (spec is not null)
                matchers.Add(spec);
            return;
        }

        if (matcherElement.ValueKind == JsonValueKind.Array)
        {
            int idx = 0;
            foreach (var item in matcherElement.EnumerateArray())
            {
                var field = $"problemMatcher[{idx}]";
                if (item.ValueKind == JsonValueKind.String)
                {
                    ParseProblemMatcherString(item.GetString(), taskLabel, field, matchers, diagnostics);
                }
                else if (item.ValueKind == JsonValueKind.Object)
                {
                    var spec = ParseProblemMatcherObject(item, taskLabel, field, diagnostics);
                    if (spec is not null)
                        matchers.Add(spec);
                }
                else
                {
                    diagnostics.Add(new TaskParseDiagnostic(
                        TaskParseDiagnosticSeverity.Warning,
                        TaskParseDiagnosticCode.InvalidFieldValue,
                        $"Entry '{field}' must be a matcher name string or custom matcher object.",
                        TaskLabel: taskLabel,
                        FieldName: field));
                }
                idx++;
            }
            return;
        }

        diagnostics.Add(new TaskParseDiagnostic(
            TaskParseDiagnosticSeverity.Warning,
            TaskParseDiagnosticCode.InvalidFieldValue,
            "Field 'problemMatcher' must be a string, object, or array.",
            TaskLabel: taskLabel,
            FieldName: "problemMatcher"));
    }

    private static void ParseProblemMatcherString(
        string? rawName,
        string taskLabel,
        string fieldName,
        List<TaskProblemMatcherSpec> matchers,
        List<TaskParseDiagnostic> diagnostics)
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return;

        var trimmed = rawName.Trim();
        if (!TaskProblemMatcherCatalog.IsKnownBuiltIn(trimmed))
        {
            diagnostics.Add(new TaskParseDiagnostic(
                TaskParseDiagnosticSeverity.Warning,
                TaskParseDiagnosticCode.UnknownProblemMatcher,
                $"Unknown built-in problem matcher '{trimmed}'.",
                TaskLabel: taskLabel,
                FieldName: fieldName));
            return;
        }

        matchers.Add(TaskProblemMatcherSpec.FromName(trimmed));
    }

    private static TaskProblemMatcherSpec? ParseProblemMatcherObject(
        JsonElement obj,
        string taskLabel,
        string fieldPrefix,
        List<TaskParseDiagnostic> diagnostics)
    {
        string? baseName = null;
        string? owner = null;
        string? source = null;
        WorkspaceDiagnosticSeverity defaultSeverity = WorkspaceDiagnosticSeverity.Error;
        TaskFileLocationKind fileLocationKind = TaskFileLocationKind.Relative;
        string? fileLocationBase = null;
        TaskProblemPattern? pattern = null;
        TaskBackgroundPattern? background = null;

        foreach (var prop in obj.EnumerateObject())
        {
            var field = $"{fieldPrefix}.{prop.Name}";
            switch (prop.Name)
            {
                case "base":
                    if (prop.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(prop.Value.GetString()))
                    {
                        var candidateBase = prop.Value.GetString()!.Trim();
                        if (!TaskProblemMatcherCatalog.IsKnownBuiltIn(candidateBase))
                        {
                            diagnostics.Add(new TaskParseDiagnostic(
                                TaskParseDiagnosticSeverity.Warning,
                                TaskParseDiagnosticCode.UnknownProblemMatcher,
                                $"Unknown base problem matcher '{candidateBase}'.",
                                TaskLabel: taskLabel,
                                FieldName: field));
                        }
                        else
                        {
                            baseName = candidateBase;
                        }
                    }
                    else
                    {
                        diagnostics.Add(new TaskParseDiagnostic(
                            TaskParseDiagnosticSeverity.Warning,
                            TaskParseDiagnosticCode.InvalidFieldValue,
                            $"Field '{field}' must be a non-empty string.",
                            TaskLabel: taskLabel,
                            FieldName: field));
                    }
                    break;

                case "owner":
                    if (prop.Value.ValueKind == JsonValueKind.String)
                        owner = prop.Value.GetString()?.Trim();
                    else
                        diagnostics.Add(new TaskParseDiagnostic(
                            TaskParseDiagnosticSeverity.Warning,
                            TaskParseDiagnosticCode.InvalidFieldValue,
                            $"Field '{field}' must be a string.",
                            TaskLabel: taskLabel,
                            FieldName: field));
                    break;

                case "source":
                    if (prop.Value.ValueKind == JsonValueKind.String)
                        source = prop.Value.GetString()?.Trim();
                    else
                        diagnostics.Add(new TaskParseDiagnostic(
                            TaskParseDiagnosticSeverity.Warning,
                            TaskParseDiagnosticCode.InvalidFieldValue,
                            $"Field '{field}' must be a string.",
                            TaskLabel: taskLabel,
                            FieldName: field));
                    break;

                case "severity":
                    if (prop.Value.ValueKind == JsonValueKind.String &&
                        TryParseSeverity(prop.Value.GetString(), out var parsedSeverity))
                    {
                        defaultSeverity = parsedSeverity;
                    }
                    else
                    {
                        diagnostics.Add(new TaskParseDiagnostic(
                            TaskParseDiagnosticSeverity.Warning,
                            TaskParseDiagnosticCode.InvalidFieldValue,
                            $"Field '{field}' must be 'error', 'warning', 'info', or 'hint'.",
                            TaskLabel: taskLabel,
                            FieldName: field));
                    }
                    break;

                case "fileLocation":
                    ParseFileLocation(prop.Value, taskLabel, field, ref fileLocationKind, ref fileLocationBase, diagnostics);
                    break;

                case "pattern":
                    pattern = ParseProblemPattern(prop.Value, taskLabel, field, diagnostics);
                    break;

                case "background":
                    background = ParseBackgroundPattern(prop.Value, taskLabel, field, diagnostics);
                    break;

                default:
                    diagnostics.Add(new TaskParseDiagnostic(
                        TaskParseDiagnosticSeverity.Warning,
                        TaskParseDiagnosticCode.UnsupportedField,
                        $"Problem matcher field '{field}' is not supported.",
                        TaskLabel: taskLabel,
                        FieldName: field));
                    break;
            }
        }

        if (pattern is null && baseName is null && background is null)
            return null;

        return new TaskProblemMatcherSpec(
            Name: null,
            BaseName: baseName,
            Owner: owner,
            Source: source,
            DefaultSeverity: defaultSeverity,
            FileLocationKind: fileLocationKind,
            FileLocationBase: fileLocationBase,
            Pattern: pattern,
            Background: background);
    }

    private static void ParseFileLocation(
        JsonElement element,
        string taskLabel,
        string fieldName,
        ref TaskFileLocationKind kind,
        ref string? basePath,
        List<TaskParseDiagnostic> diagnostics)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            if (!TryParseFileLocationKind(element.GetString(), out kind))
            {
                diagnostics.Add(new TaskParseDiagnostic(
                    TaskParseDiagnosticSeverity.Warning,
                    TaskParseDiagnosticCode.InvalidFieldValue,
                    $"Field '{fieldName}' value '{element.GetString()}' is invalid. Expected 'relative', 'absolute', or 'autoDetect'.",
                    TaskLabel: taskLabel,
                    FieldName: fieldName));
            }
            return;
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            var items = new List<string>();
            foreach (var item in element.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                    items.Add(item.GetString()!);
            }

            if (items.Count >= 1 && TryParseFileLocationKind(items[0], out kind))
            {
                if (items.Count >= 2 && !string.IsNullOrWhiteSpace(items[1]))
                    basePath = items[1].Trim();
                return;
            }
        }

        diagnostics.Add(new TaskParseDiagnostic(
            TaskParseDiagnosticSeverity.Warning,
            TaskParseDiagnosticCode.InvalidFieldValue,
            $"Field '{fieldName}' must be 'relative', 'absolute', 'autoDetect', or ['relative'|'autoDetect', '<basePath>'].",
            TaskLabel: taskLabel,
            FieldName: fieldName));
    }

    private static bool TryParseFileLocationKind(string? value, out TaskFileLocationKind kind)
    {
        if (string.Equals(value, "relative", StringComparison.OrdinalIgnoreCase))
        {
            kind = TaskFileLocationKind.Relative;
            return true;
        }
        if (string.Equals(value, "absolute", StringComparison.OrdinalIgnoreCase))
        {
            kind = TaskFileLocationKind.Absolute;
            return true;
        }
        if (string.Equals(value, "autoDetect", StringComparison.OrdinalIgnoreCase))
        {
            kind = TaskFileLocationKind.AutoDetect;
            return true;
        }

        kind = TaskFileLocationKind.Relative;
        return false;
    }

    private static TaskProblemPattern? ParseProblemPattern(
        JsonElement patternElement,
        string taskLabel,
        string fieldPrefix,
        List<TaskParseDiagnostic> diagnostics)
    {
        if (patternElement.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Add(new TaskParseDiagnostic(
                TaskParseDiagnosticSeverity.Warning,
                TaskParseDiagnosticCode.InvalidFieldValue,
                $"Field '{fieldPrefix}' must be a pattern object with 'regexp'.",
                TaskLabel: taskLabel,
                FieldName: fieldPrefix));
            return null;
        }

        string? regexp = null;
        int? file = null;
        int? location = null;
        int? line = null;
        int? column = null;
        int? endLine = null;
        int? endColumn = null;
        int? severity = null;
        int? code = null;
        int? message = null;

        foreach (var prop in patternElement.EnumerateObject())
        {
            var field = $"{fieldPrefix}.{prop.Name}";
            switch (prop.Name)
            {
                case "regexp":
                    if (prop.Value.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(prop.Value.GetString()))
                        regexp = prop.Value.GetString()!;
                    else
                        diagnostics.Add(new TaskParseDiagnostic(
                            TaskParseDiagnosticSeverity.Error,
                            TaskParseDiagnosticCode.InvalidFieldValue,
                            $"Field '{field}' must be a non-empty regular expression string.",
                            TaskLabel: taskLabel,
                            FieldName: field));
                    break;

                case "file":
                    file = TryReadGroupIndex(prop.Value, taskLabel, field, diagnostics);
                    break;

                case "location":
                    location = TryReadGroupIndex(prop.Value, taskLabel, field, diagnostics);
                    break;

                case "line":
                    line = TryReadGroupIndex(prop.Value, taskLabel, field, diagnostics);
                    break;

                case "column":
                    column = TryReadGroupIndex(prop.Value, taskLabel, field, diagnostics);
                    break;

                case "endLine":
                    endLine = TryReadGroupIndex(prop.Value, taskLabel, field, diagnostics);
                    break;

                case "endColumn":
                    endColumn = TryReadGroupIndex(prop.Value, taskLabel, field, diagnostics);
                    break;

                case "severity":
                    severity = TryReadGroupIndex(prop.Value, taskLabel, field, diagnostics);
                    break;

                case "code":
                    code = TryReadGroupIndex(prop.Value, taskLabel, field, diagnostics);
                    break;

                case "message":
                    message = TryReadGroupIndex(prop.Value, taskLabel, field, diagnostics);
                    break;

                default:
                    diagnostics.Add(new TaskParseDiagnostic(
                        TaskParseDiagnosticSeverity.Warning,
                        TaskParseDiagnosticCode.UnsupportedField,
                        $"Pattern field '{field}' is not supported.",
                        TaskLabel: taskLabel,
                        FieldName: field));
                    break;
            }
        }

        if (string.IsNullOrEmpty(regexp))
        {
            diagnostics.Add(new TaskParseDiagnostic(
                TaskParseDiagnosticSeverity.Error,
                TaskParseDiagnosticCode.InvalidFieldValue,
                $"Field '{fieldPrefix}.regexp' is required.",
                TaskLabel: taskLabel,
                FieldName: $"{fieldPrefix}.regexp"));
            return null;
        }

        if (!TryValidateRegex(regexp, out var regexError))
        {
            diagnostics.Add(new TaskParseDiagnostic(
                TaskParseDiagnosticSeverity.Error,
                TaskParseDiagnosticCode.InvalidRegexPattern,
                $"Invalid regular expression in '{fieldPrefix}.regexp': {regexError}",
                TaskLabel: taskLabel,
                FieldName: $"{fieldPrefix}.regexp"));
            return null;
        }

        return new TaskProblemPattern(
            Regexp: regexp,
            File: file,
            Location: location,
            Line: line,
            Column: column,
            EndLine: endLine,
            EndColumn: endColumn,
            Severity: severity,
            Code: code,
            Message: message);
    }

    private static TaskBackgroundPattern? ParseBackgroundPattern(
        JsonElement bgElement,
        string taskLabel,
        string fieldPrefix,
        List<TaskParseDiagnostic> diagnostics)
    {
        if (bgElement.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Add(new TaskParseDiagnostic(
                TaskParseDiagnosticSeverity.Warning,
                TaskParseDiagnosticCode.InvalidFieldValue,
                $"Field '{fieldPrefix}' must be an object.",
                TaskLabel: taskLabel,
                FieldName: fieldPrefix));
            return null;
        }

        bool activeOnStart = false;
        string? beginsPattern = null;
        string? endsPattern = null;

        foreach (var prop in bgElement.EnumerateObject())
        {
            var field = $"{fieldPrefix}.{prop.Name}";
            switch (prop.Name)
            {
                case "activeOnStart":
                    if (prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        activeOnStart = prop.Value.GetBoolean();
                    else
                        diagnostics.Add(new TaskParseDiagnostic(
                            TaskParseDiagnosticSeverity.Warning,
                            TaskParseDiagnosticCode.InvalidFieldValue,
                            $"Field '{field}' must be a boolean.",
                            TaskLabel: taskLabel,
                            FieldName: field));
                    break;

                case "beginsPattern":
                    beginsPattern = ParseBackgroundRegexField(prop.Value, taskLabel, field, diagnostics);
                    break;

                case "endsPattern":
                    endsPattern = ParseBackgroundRegexField(prop.Value, taskLabel, field, diagnostics);
                    break;

                default:
                    diagnostics.Add(new TaskParseDiagnostic(
                        TaskParseDiagnosticSeverity.Warning,
                        TaskParseDiagnosticCode.UnsupportedField,
                        $"Background matcher field '{field}' is not supported.",
                        TaskLabel: taskLabel,
                        FieldName: field));
                    break;
            }
        }

        if (beginsPattern is null && endsPattern is null)
            return null;

        return new TaskBackgroundPattern(activeOnStart, beginsPattern, endsPattern);
    }

    private static string? ParseBackgroundRegexField(
        JsonElement element,
        string taskLabel,
        string fieldName,
        List<TaskParseDiagnostic> diagnostics)
    {
        string? pattern = null;
        if (element.ValueKind == JsonValueKind.String)
        {
            pattern = element.GetString();
        }
        else if (element.ValueKind == JsonValueKind.Object &&
                 element.TryGetProperty("regexp", out var regexpProp) &&
                 regexpProp.ValueKind == JsonValueKind.String)
        {
            pattern = regexpProp.GetString();
        }
        else
        {
            diagnostics.Add(new TaskParseDiagnostic(
                TaskParseDiagnosticSeverity.Error,
                TaskParseDiagnosticCode.InvalidFieldValue,
                $"Field '{fieldName}' must be a regex string or an object with 'regexp'.",
                TaskLabel: taskLabel,
                FieldName: fieldName));
            return null;
        }

        if (string.IsNullOrEmpty(pattern))
            return null;

        if (!TryValidateRegex(pattern, out var error))
        {
            diagnostics.Add(new TaskParseDiagnostic(
                TaskParseDiagnosticSeverity.Error,
                TaskParseDiagnosticCode.InvalidRegexPattern,
                $"Invalid regular expression in '{fieldName}': {error}",
                TaskLabel: taskLabel,
                FieldName: fieldName));
            return null;
        }

        return pattern;
    }

    private static int? TryReadGroupIndex(
        JsonElement element,
        string taskLabel,
        string fieldName,
        List<TaskParseDiagnostic> diagnostics)
    {
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var value) && value >= 0)
            return value;

        diagnostics.Add(new TaskParseDiagnostic(
            TaskParseDiagnosticSeverity.Warning,
            TaskParseDiagnosticCode.InvalidFieldValue,
            $"Field '{fieldName}' must be a non-negative integer regex group index.",
            TaskLabel: taskLabel,
            FieldName: fieldName));
        return null;
    }

    private static bool TryParseSeverity(string? value, out WorkspaceDiagnosticSeverity severity)
    {
        if (string.Equals(value, "error", StringComparison.OrdinalIgnoreCase))
        {
            severity = WorkspaceDiagnosticSeverity.Error;
            return true;
        }
        if (string.Equals(value, "warning", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "warn", StringComparison.OrdinalIgnoreCase))
        {
            severity = WorkspaceDiagnosticSeverity.Warning;
            return true;
        }
        if (string.Equals(value, "info", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "information", StringComparison.OrdinalIgnoreCase))
        {
            severity = WorkspaceDiagnosticSeverity.Information;
            return true;
        }
        if (string.Equals(value, "hint", StringComparison.OrdinalIgnoreCase))
        {
            severity = WorkspaceDiagnosticSeverity.Hint;
            return true;
        }

        severity = WorkspaceDiagnosticSeverity.Error;
        return false;
    }

    private static bool TryValidateRegex(string pattern, out string? errorMessage)
    {
        try
        {
            _ = new Regex(pattern, RegexOptions.CultureInvariant, RegexValidationTimeout);
            errorMessage = null;
            return true;
        }
        catch (ArgumentException ex)
        {
            errorMessage = ex.Message;
            return false;
        }
    }

    private static string NormalizeWorkspaceRoot(string workspaceRoot)
    {
        var full = Path.GetFullPath(workspaceRoot);
        var root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.Ordinal))
            return full;
        return Path.TrimEndingDirectorySeparator(full);
    }
}

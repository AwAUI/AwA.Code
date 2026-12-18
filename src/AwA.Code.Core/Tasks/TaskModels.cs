using AwA.Code.Core.LanguageServices;

namespace AwA.Code.Core.Tasks;

/// <summary>
/// Supported VS Code task execution modes. Unknown task types (e.g. <c>npm</c>, <c>gulp</c>)
/// are rejected with explicit parse diagnostics and never silently downgraded to shell execution.
/// </summary>
public enum TaskExecutionType
{
    Process = 0,
    Shell = 1,
}

public enum TaskGroupKind
{
    None = 0,
    Build = 1,
    Test = 2,
}

public enum TaskDependsOrder
{
    Parallel = 0,
    Sequence = 1,
}

public enum TaskRevealKind
{
    Always = 0,
    Silent = 1,
    Never = 2,
}

public enum TaskPanelKind
{
    Shared = 0,
    Dedicated = 1,
    New = 2,
}

public enum TaskRevealProblemsKind
{
    Never = 0,
    OnProblem = 1,
    Always = 2,
}

public enum TaskShellQuoting
{
    Default = 0,
    Escape = 1,
    Strong = 2,
    Weak = 3,
}

/// <summary>
/// VS Code compatible task <c>presentation</c> configuration.
/// </summary>
public sealed record TaskPresentationOptions(
    TaskRevealKind Reveal = TaskRevealKind.Always,
    bool Echo = true,
    bool Focus = false,
    TaskPanelKind Panel = TaskPanelKind.Shared,
    bool ShowReuseMessage = true,
    bool Clear = false,
    string? Group = null,
    bool Close = false,
    TaskRevealProblemsKind RevealProblems = TaskRevealProblemsKind.Never)
{
    public static TaskPresentationOptions Default { get; } = new();
}

public enum TaskRunState
{
    Queued = 0,
    Starting = 1,
    Running = 2,
    Ready = 3,
    Succeeded = 4,
    Failed = 5,
    Cancelled = 6,
}

public enum TaskFailureKind
{
    None = 0,
    UntrustedWorkspace = 1,
    UnsupportedTask = 2,
    VariableResolutionFailed = 3,
    DisallowedEnvironmentVariable = 4,
    InvalidWorkingDirectory = 5,
    InvalidConfiguration = 6,
    GraphError = 7,
    ProcessStartFailed = 8,
    NonZeroExitCode = 9,
    BackgroundMissingReadyPattern = 10,
    BackgroundExitedBeforeReady = 11,
    BackgroundReadyTimeout = 12,
    DependencyFailed = 13,
    Cancelled = 14,
}

public enum TaskParseDiagnosticSeverity
{
    Warning = 0,
    Error = 1,
}

public enum TaskParseDiagnosticCode
{
    SyntaxError = 0,
    UnsupportedVersion = 1,
    InvalidTasksCollection = 2,
    InvalidTaskEntry = 3,
    MissingLabel = 4,
    DuplicateTaskId = 5,
    DuplicateTaskLabel = 6,
    MissingTaskType = 7,
    UnsupportedTaskType = 8,
    MissingCommand = 9,
    InvalidFieldValue = 10,
    UnsupportedField = 11,
    DisallowedEnvironmentVariable = 12,
    UnknownProblemMatcher = 13,
    InvalidRegexPattern = 14,
}

public enum TaskFileLocationKind
{
    Relative = 0,
    Absolute = 1,
    AutoDetect = 2,
}

/// <summary>
/// Diagnostic emitted when parsing <c>.vscode/tasks.json</c> encounters invalid syntax,
/// unsupported fields, unknown task types, disallowed environment variables, or invalid patterns.
/// </summary>
public sealed record TaskParseDiagnostic(
    TaskParseDiagnosticSeverity Severity,
    TaskParseDiagnosticCode Code,
    string Message,
    string? TaskLabel = null,
    string? FieldName = null,
    int? Line = null,
    int? Column = null);

/// <summary>
/// Summary of a task entry in <c>.vscode/tasks.json</c> that was explicitly marked unsupported
/// (for example <c>"type": "npm"</c> or <c>"type": "gulp"</c>) rather than being silently downgraded.
/// </summary>
public sealed record UnsupportedTaskEntry(
    string? Label,
    string? RawType,
    TaskParseDiagnosticCode Code,
    string Reason);

/// <summary>
/// Custom regex pattern configuration for a VS Code problem matcher.
/// Group indices follow VS Code's 1-based capture group convention (<c>0</c> = full match).
/// </summary>
public sealed record TaskProblemPattern(
    string Regexp,
    int? File = null,
    int? Location = null,
    int? Line = null,
    int? Column = null,
    int? EndLine = null,
    int? EndColumn = null,
    int? Severity = null,
    int? Code = null,
    int? Message = null);

/// <summary>
/// Background watching pattern pair for a VS Code background problem matcher.
/// </summary>
public sealed record TaskBackgroundPattern(
    bool ActiveOnStart = false,
    string? BeginsPattern = null,
    string? EndsPattern = null);

/// <summary>
/// Problem matcher specification attached to a <see cref="TaskDefinition"/>.
/// Supports built-in VS Code matchers (<c>$tsc</c>, <c>$tsc-watch</c>, <c>$msCompile</c>,
/// <c>$gcc</c>, <c>$eslint-compact</c>, <c>$python</c>) as well as custom regex matchers.
/// </summary>
public sealed record TaskProblemMatcherSpec(
    string? Name = null,
    string? BaseName = null,
    string? Owner = null,
    string? Source = null,
    WorkspaceDiagnosticSeverity DefaultSeverity = WorkspaceDiagnosticSeverity.Error,
    TaskFileLocationKind FileLocationKind = TaskFileLocationKind.Relative,
    string? FileLocationBase = null,
    TaskProblemPattern? Pattern = null,
    TaskBackgroundPattern? Background = null)
{
    public static TaskProblemMatcherSpec FromName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return new TaskProblemMatcherSpec(Name: name.Trim());
    }
}

/// <summary>
/// Immutable task definition parsed from <c>.vscode/tasks.json</c> or constructed programmatically.
/// </summary>
public sealed record TaskDefinition
{
    public required string Id { get; init; }
    public required string WorkspaceRoot { get; init; }
    public required string Label { get; init; }
    public string? Detail { get; init; }
    public TaskExecutionType ExecutionType { get; init; } = TaskExecutionType.Process;
    public string Command { get; init; } = string.Empty;
    public IReadOnlyList<string> Args { get; init; } = [];
    public IReadOnlyList<TaskShellQuoting>? ArgQuotings { get; init; }
    public string? WorkingDirectory { get; init; }
    public IReadOnlyDictionary<string, string>? Environment { get; init; }
    public TaskGroupKind Group { get; init; } = TaskGroupKind.None;
    public bool IsDefaultGroup { get; init; }
    public IReadOnlyList<string> DependsOn { get; init; } = [];
    public TaskDependsOrder DependsOrder { get; init; } = TaskDependsOrder.Parallel;
    public bool IsBackground { get; init; }
    public bool BackgroundActiveOnStart { get; init; }
    public string? BackgroundReadyPattern { get; init; }
    public string? BackgroundBeginsPattern { get; init; }
    public string? BackgroundEndsPattern { get; init; }
    public IReadOnlyList<TaskProblemMatcherSpec> ProblemMatchers { get; init; } = [];
    public TaskRevealKind RevealKind { get; init; } = TaskRevealKind.Always;
    public TaskPresentationOptions Presentation { get; init; } = TaskPresentationOptions.Default;
    public string? ShellExecutable { get; init; }
    public IReadOnlyList<string>? ShellArgs { get; init; }
    public bool IsSupported { get; init; } = true;
    public string? UnsupportedReason { get; init; }

    /// <summary>
    /// True when this definition is a compound dependency-only task (no command, non-empty dependencies).
    /// </summary>
    public bool IsCompound => string.IsNullOrWhiteSpace(Command) && DependsOn.Count > 0;
}

/// <summary>
/// Result of parsing a <c>.vscode/tasks.json</c> document.
/// </summary>
public sealed record TasksJsonParseResult(
    bool Succeeded,
    string? Version,
    IReadOnlyList<TaskDefinition> Tasks,
    IReadOnlyList<UnsupportedTaskEntry> UnsupportedTasks,
    IReadOnlyList<TaskParseDiagnostic> Diagnostics);

/// <summary>
/// Immutable point-in-time snapshot of a single task execution.
/// </summary>
public sealed record TaskRunSnapshot(
    string RunId,
    string TaskId,
    string Label,
    long Generation,
    TaskRunState State,
    int? ProcessId = null,
    int? ExitCode = null,
    DateTimeOffset? StartedAt = null,
    DateTimeOffset? CompletedAt = null,
    string? ErrorMessage = null,
    int ProblemCount = 0,
    TaskFailureKind FailureKind = TaskFailureKind.None)
{
    public bool IsTerminal => State is TaskRunState.Succeeded or TaskRunState.Failed or TaskRunState.Cancelled;
}

/// <summary>
/// Options controlling security trust, variable expansion, concurrency, timeouts, and background reuse
/// for a task plan execution. Fails closed with <see cref="IsWorkspaceTrusted"/> defaulting to <c>false</c>.
/// </summary>
public sealed record TaskExecutionOptions
{
    public const int DefaultMaxConcurrency = 4;

    /// <summary>
    /// Explicit workspace trust gate. Defaults to <c>false</c>; untrusted workspaces are never allowed
    /// to spawn any task process.
    /// </summary>
    public bool IsWorkspaceTrusted { get; init; }

    /// <summary>
    /// Optional explicit plan identifier used for cancellation and background task lease tracking.
    /// </summary>
    public string? PlanId { get; init; }

    /// <summary>
    /// Optional variable substitution context (active file, line number, environment overrides).
    /// </summary>
    public TaskVariableContext? VariableContext { get; init; }

    /// <summary>
    /// Maximum number of parallel task processes active concurrently within this plan.
    /// </summary>
    public int MaxConcurrency { get; init; } = DefaultMaxConcurrency;

    /// <summary>
    /// Maximum time to wait for a background task to emit its ready/ends pattern before failing.
    /// </summary>
    public TimeSpan BackgroundReadyTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Grace period when terminating a running process tree before forcing immediate kill.
    /// </summary>
    public TimeSpan ProcessTerminationGracePeriod { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// When <c>true</c>, a plan that depends on a background task already running in <see cref="TaskRunState.Ready"/>
    /// (or starting toward ready) acquires a shared lease on that active run instead of spawning a duplicate.
    /// </summary>
    public bool ReuseRunningBackgroundTasks { get; init; } = true;

    /// <summary>
    /// Optional explicit shell executable path override for <see cref="TaskExecutionType.Shell"/> tasks.
    /// </summary>
    public string? DefaultShellPath { get; init; }

    /// <summary>
    /// Optional additional environment overrides merged after task-level env (subject to the same security policy).
    /// </summary>
    public IReadOnlyDictionary<string, string>? EnvironmentOverrides { get; init; }
}

/// <summary>
/// Aggregate outcome of running a single task or a multi-task dependency plan.
/// </summary>
public sealed record TaskPlanExecutionResult(
    string PlanId,
    bool Succeeded,
    TaskFailureKind FailureKind,
    string? ErrorMessage,
    IReadOnlyList<string> FailureChain,
    string? RootTaskId,
    TaskRunSnapshot? RootRun,
    IReadOnlyDictionary<string, TaskRunSnapshot> RunsByTaskId,
    IReadOnlyList<TaskRunSnapshot> OrderedRuns);

/// <summary>
/// Environment variable validation policy shared by <see cref="TasksJsonParser"/> and <see cref="TaskRunnerService"/>.
/// Reuses <see cref="LanguageServerConfigParser"/> rules to block dangerous dynamic-linker and runtime injection variables.
/// </summary>
public static class TaskEnvironmentPolicy
{
    public static bool IsValidName(string? name) =>
        LanguageServerConfigParser.IsValidEnvironmentVariableName(name);

    public static bool IsValidValue(string? value) =>
        LanguageServerConfigParser.IsValidEnvironmentVariableValue(value);

    public static bool IsDisallowed(string? name) =>
        LanguageServerConfigParser.IsDisallowedEnvironmentVariable(name);

    public static bool TryValidateEnvironment(
        IReadOnlyDictionary<string, string>? environment,
        out string? offendingKey,
        out string? reason)
    {
        offendingKey = null;
        reason = null;
        if (environment is null || environment.Count == 0)
            return true;

        foreach (var (key, value) in environment)
        {
            if (!IsValidName(key))
            {
                offendingKey = key;
                reason = $"Environment variable name '{key}' is invalid.";
                return false;
            }

            if (IsDisallowed(key))
            {
                offendingKey = key;
                reason = $"Environment variable '{key}' is blocked by security policy.";
                return false;
            }

            if (!IsValidValue(value))
            {
                offendingKey = key;
                reason = $"Environment variable '{key}' contains forbidden control or NUL characters.";
                return false;
            }
        }

        return true;
    }
}

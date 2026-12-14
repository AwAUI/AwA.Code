using System.Text.Json;
using System.Text.Json.Nodes;

namespace AwA.Code.Core.Debug;

/// <summary>
/// Stable identifier for a DAP debug session.
/// </summary>
public readonly record struct DebugSessionId(string Value)
{
    public static DebugSessionId CreateNew() => new($"dbg-{Guid.NewGuid():N}");
    public override string ToString() => Value;
}

/// <summary>
/// Lifecycle state of a DAP debug session.
/// </summary>
public enum DebugSessionState
{
    Initializing = 0,
    Running = 1,
    Stopped = 2,
    Terminated = 3,
    Exited = 4,
    Disconnected = 5,
    Failed = 6,
}

public sealed record DapExceptionBreakpointFilter(
    string Filter,
    string Label,
    string? Description = null,
    bool Default = false,
    bool SupportsCondition = false,
    string? ConditionDescription = null);

/// <summary>
/// Strongly typed capabilities negotiated during DAP <c>initialize</c> (and updated via <c>capabilities</c> events).
/// </summary>
public sealed record DapCapabilities
{
    public static DapCapabilities Empty { get; } = new();

    public bool SupportsConfigurationDoneRequest { get; init; }
    public bool SupportsFunctionBreakpoints { get; init; }
    public bool SupportsConditionalBreakpoints { get; init; }
    public bool SupportsHitConditionalBreakpoints { get; init; }
    public bool SupportsEvaluateForHovers { get; init; }
    public bool SupportsStepBack { get; init; }
    public bool SupportsSetVariable { get; init; }
    public bool SupportsRestartFrame { get; init; }
    public bool SupportsGotoTargetsRequest { get; init; }
    public bool SupportsStepInTargetsRequest { get; init; }
    public bool SupportsCompletionsRequest { get; init; }
    public bool SupportsModulesRequest { get; init; }
    public bool SupportsRestartRequest { get; init; }
    public bool SupportsExceptionOptions { get; init; }
    public bool SupportsValueFormattingOptions { get; init; }
    public bool SupportsExceptionInfoRequest { get; init; }
    public bool SupportTerminateDebuggee { get; init; }
    public bool SupportSuspendDebuggee { get; init; }
    public bool SupportsDelayedStackTraceLoading { get; init; }
    public bool SupportsLoadedSourcesRequest { get; init; }
    public bool SupportsLogPoints { get; init; }
    public bool SupportsTerminateThreadsRequest { get; init; }
    public bool SupportsSetExpression { get; init; }
    public bool SupportsTerminateRequest { get; init; }
    public bool SupportsDataBreakpoints { get; init; }
    public bool SupportsReadMemoryRequest { get; init; }
    public bool SupportsWriteMemoryRequest { get; init; }
    public bool SupportsDisassembleRequest { get; init; }
    public bool SupportsCancelRequest { get; init; }
    public bool SupportsBreakpointLocationsRequest { get; init; }
    public bool SupportsClipboardContext { get; init; }
    public bool SupportsSteppingGranularity { get; init; }
    public bool SupportsInstructionBreakpoints { get; init; }
    public bool SupportsExceptionFilterOptions { get; init; }
    public bool SupportsSingleThreadExecutionRequests { get; init; }
    public IReadOnlyList<DapExceptionBreakpointFilter> ExceptionBreakpointFilters { get; init; } = [];

    public static DapCapabilities FromJson(JsonElement? element)
    {
        if (element is not { ValueKind: JsonValueKind.Object } obj)
            return Empty;

        var filters = new List<DapExceptionBreakpointFilter>();
        if (obj.TryGetProperty("exceptionBreakpointFilters", out var filtersProp) &&
            filtersProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in filtersProp.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                var filter = DapJsonHelpers.GetString(item, "filter");
                var label = DapJsonHelpers.GetString(item, "label") ?? filter;
                if (string.IsNullOrEmpty(filter))
                    continue;
                filters.Add(new DapExceptionBreakpointFilter(
                    Filter: filter,
                    Label: label ?? filter,
                    Description: DapJsonHelpers.GetString(item, "description"),
                    Default: DapJsonHelpers.GetBool(item, "default"),
                    SupportsCondition: DapJsonHelpers.GetBool(item, "supportsCondition"),
                    ConditionDescription: DapJsonHelpers.GetString(item, "conditionDescription")));
            }
        }

        // DAP spec spells "supportTerminateDebuggee" without 's', while some adapters (including debugpy) send "supportsTerminateDebuggee".
        bool supportTerminateDebuggee =
            DapJsonHelpers.GetBool(obj, "supportTerminateDebuggee") ||
            DapJsonHelpers.GetBool(obj, "supportsTerminateDebuggee");
        bool supportSuspendDebuggee =
            DapJsonHelpers.GetBool(obj, "supportSuspendDebuggee") ||
            DapJsonHelpers.GetBool(obj, "supportsSuspendDebuggee");

        return new DapCapabilities
        {
            SupportsConfigurationDoneRequest = DapJsonHelpers.GetBool(obj, "supportsConfigurationDoneRequest"),
            SupportsFunctionBreakpoints = DapJsonHelpers.GetBool(obj, "supportsFunctionBreakpoints"),
            SupportsConditionalBreakpoints = DapJsonHelpers.GetBool(obj, "supportsConditionalBreakpoints"),
            SupportsHitConditionalBreakpoints = DapJsonHelpers.GetBool(obj, "supportsHitConditionalBreakpoints"),
            SupportsEvaluateForHovers = DapJsonHelpers.GetBool(obj, "supportsEvaluateForHovers"),
            SupportsStepBack = DapJsonHelpers.GetBool(obj, "supportsStepBack"),
            SupportsSetVariable = DapJsonHelpers.GetBool(obj, "supportsSetVariable"),
            SupportsRestartFrame = DapJsonHelpers.GetBool(obj, "supportsRestartFrame"),
            SupportsGotoTargetsRequest = DapJsonHelpers.GetBool(obj, "supportsGotoTargetsRequest"),
            SupportsStepInTargetsRequest = DapJsonHelpers.GetBool(obj, "supportsStepInTargetsRequest"),
            SupportsCompletionsRequest = DapJsonHelpers.GetBool(obj, "supportsCompletionsRequest"),
            SupportsModulesRequest = DapJsonHelpers.GetBool(obj, "supportsModulesRequest"),
            SupportsRestartRequest = DapJsonHelpers.GetBool(obj, "supportsRestartRequest"),
            SupportsExceptionOptions = DapJsonHelpers.GetBool(obj, "supportsExceptionOptions"),
            SupportsValueFormattingOptions = DapJsonHelpers.GetBool(obj, "supportsValueFormattingOptions"),
            SupportsExceptionInfoRequest = DapJsonHelpers.GetBool(obj, "supportsExceptionInfoRequest"),
            SupportTerminateDebuggee = supportTerminateDebuggee,
            SupportSuspendDebuggee = supportSuspendDebuggee,
            SupportsDelayedStackTraceLoading = DapJsonHelpers.GetBool(obj, "supportsDelayedStackTraceLoading"),
            SupportsLoadedSourcesRequest = DapJsonHelpers.GetBool(obj, "supportsLoadedSourcesRequest"),
            SupportsLogPoints = DapJsonHelpers.GetBool(obj, "supportsLogPoints"),
            SupportsTerminateThreadsRequest = DapJsonHelpers.GetBool(obj, "supportsTerminateThreadsRequest"),
            SupportsSetExpression = DapJsonHelpers.GetBool(obj, "supportsSetExpression"),
            SupportsTerminateRequest = DapJsonHelpers.GetBool(obj, "supportsTerminateRequest"),
            SupportsDataBreakpoints = DapJsonHelpers.GetBool(obj, "supportsDataBreakpoints"),
            SupportsReadMemoryRequest = DapJsonHelpers.GetBool(obj, "supportsReadMemoryRequest"),
            SupportsWriteMemoryRequest = DapJsonHelpers.GetBool(obj, "supportsWriteMemoryRequest"),
            SupportsDisassembleRequest = DapJsonHelpers.GetBool(obj, "supportsDisassembleRequest"),
            SupportsCancelRequest = DapJsonHelpers.GetBool(obj, "supportsCancelRequest"),
            SupportsBreakpointLocationsRequest = DapJsonHelpers.GetBool(obj, "supportsBreakpointLocationsRequest"),
            SupportsClipboardContext = DapJsonHelpers.GetBool(obj, "supportsClipboardContext"),
            SupportsSteppingGranularity = DapJsonHelpers.GetBool(obj, "supportsSteppingGranularity"),
            SupportsInstructionBreakpoints = DapJsonHelpers.GetBool(obj, "supportsInstructionBreakpoints"),
            SupportsExceptionFilterOptions = DapJsonHelpers.GetBool(obj, "supportsExceptionFilterOptions"),
            SupportsSingleThreadExecutionRequests = DapJsonHelpers.GetBool(obj, "supportsSingleThreadExecutionRequests"),
            ExceptionBreakpointFilters = filters,
        };
    }

    public DapCapabilities MergeFromJson(JsonElement? patch)
    {
        if (patch is not { ValueKind: JsonValueKind.Object } obj)
            return this;

        var parsed = FromJson(obj);
        return this with
        {
            SupportsConfigurationDoneRequest = Has(obj, "supportsConfigurationDoneRequest") ? parsed.SupportsConfigurationDoneRequest : SupportsConfigurationDoneRequest,
            SupportsFunctionBreakpoints = Has(obj, "supportsFunctionBreakpoints") ? parsed.SupportsFunctionBreakpoints : SupportsFunctionBreakpoints,
            SupportsConditionalBreakpoints = Has(obj, "supportsConditionalBreakpoints") ? parsed.SupportsConditionalBreakpoints : SupportsConditionalBreakpoints,
            SupportsHitConditionalBreakpoints = Has(obj, "supportsHitConditionalBreakpoints") ? parsed.SupportsHitConditionalBreakpoints : SupportsHitConditionalBreakpoints,
            SupportsEvaluateForHovers = Has(obj, "supportsEvaluateForHovers") ? parsed.SupportsEvaluateForHovers : SupportsEvaluateForHovers,
            SupportsStepBack = Has(obj, "supportsStepBack") ? parsed.SupportsStepBack : SupportsStepBack,
            SupportsSetVariable = Has(obj, "supportsSetVariable") ? parsed.SupportsSetVariable : SupportsSetVariable,
            SupportsRestartFrame = Has(obj, "supportsRestartFrame") ? parsed.SupportsRestartFrame : SupportsRestartFrame,
            SupportsGotoTargetsRequest = Has(obj, "supportsGotoTargetsRequest") ? parsed.SupportsGotoTargetsRequest : SupportsGotoTargetsRequest,
            SupportsStepInTargetsRequest = Has(obj, "supportsStepInTargetsRequest") ? parsed.SupportsStepInTargetsRequest : SupportsStepInTargetsRequest,
            SupportsCompletionsRequest = Has(obj, "supportsCompletionsRequest") ? parsed.SupportsCompletionsRequest : SupportsCompletionsRequest,
            SupportsModulesRequest = Has(obj, "supportsModulesRequest") ? parsed.SupportsModulesRequest : SupportsModulesRequest,
            SupportsRestartRequest = Has(obj, "supportsRestartRequest") ? parsed.SupportsRestartRequest : SupportsRestartRequest,
            SupportsExceptionOptions = Has(obj, "supportsExceptionOptions") ? parsed.SupportsExceptionOptions : SupportsExceptionOptions,
            SupportsValueFormattingOptions = Has(obj, "supportsValueFormattingOptions") ? parsed.SupportsValueFormattingOptions : SupportsValueFormattingOptions,
            SupportsExceptionInfoRequest = Has(obj, "supportsExceptionInfoRequest") ? parsed.SupportsExceptionInfoRequest : SupportsExceptionInfoRequest,
            SupportTerminateDebuggee = Has(obj, "supportTerminateDebuggee") || Has(obj, "supportsTerminateDebuggee") ? parsed.SupportTerminateDebuggee : SupportTerminateDebuggee,
            SupportSuspendDebuggee = Has(obj, "supportSuspendDebuggee") || Has(obj, "supportsSuspendDebuggee") ? parsed.SupportSuspendDebuggee : SupportSuspendDebuggee,
            SupportsDelayedStackTraceLoading = Has(obj, "supportsDelayedStackTraceLoading") ? parsed.SupportsDelayedStackTraceLoading : SupportsDelayedStackTraceLoading,
            SupportsLoadedSourcesRequest = Has(obj, "supportsLoadedSourcesRequest") ? parsed.SupportsLoadedSourcesRequest : SupportsLoadedSourcesRequest,
            SupportsLogPoints = Has(obj, "supportsLogPoints") ? parsed.SupportsLogPoints : SupportsLogPoints,
            SupportsTerminateThreadsRequest = Has(obj, "supportsTerminateThreadsRequest") ? parsed.SupportsTerminateThreadsRequest : SupportsTerminateThreadsRequest,
            SupportsSetExpression = Has(obj, "supportsSetExpression") ? parsed.SupportsSetExpression : SupportsSetExpression,
            SupportsTerminateRequest = Has(obj, "supportsTerminateRequest") ? parsed.SupportsTerminateRequest : SupportsTerminateRequest,
            SupportsDataBreakpoints = Has(obj, "supportsDataBreakpoints") ? parsed.SupportsDataBreakpoints : SupportsDataBreakpoints,
            SupportsReadMemoryRequest = Has(obj, "supportsReadMemoryRequest") ? parsed.SupportsReadMemoryRequest : SupportsReadMemoryRequest,
            SupportsWriteMemoryRequest = Has(obj, "supportsWriteMemoryRequest") ? parsed.SupportsWriteMemoryRequest : SupportsWriteMemoryRequest,
            SupportsDisassembleRequest = Has(obj, "supportsDisassembleRequest") ? parsed.SupportsDisassembleRequest : SupportsDisassembleRequest,
            SupportsCancelRequest = Has(obj, "supportsCancelRequest") ? parsed.SupportsCancelRequest : SupportsCancelRequest,
            SupportsBreakpointLocationsRequest = Has(obj, "supportsBreakpointLocationsRequest") ? parsed.SupportsBreakpointLocationsRequest : SupportsBreakpointLocationsRequest,
            SupportsClipboardContext = Has(obj, "supportsClipboardContext") ? parsed.SupportsClipboardContext : SupportsClipboardContext,
            SupportsSteppingGranularity = Has(obj, "supportsSteppingGranularity") ? parsed.SupportsSteppingGranularity : SupportsSteppingGranularity,
            SupportsInstructionBreakpoints = Has(obj, "supportsInstructionBreakpoints") ? parsed.SupportsInstructionBreakpoints : SupportsInstructionBreakpoints,
            SupportsExceptionFilterOptions = Has(obj, "supportsExceptionFilterOptions") ? parsed.SupportsExceptionFilterOptions : SupportsExceptionFilterOptions,
            SupportsSingleThreadExecutionRequests = Has(obj, "supportsSingleThreadExecutionRequests") ? parsed.SupportsSingleThreadExecutionRequests : SupportsSingleThreadExecutionRequests,
            ExceptionBreakpointFilters = Has(obj, "exceptionBreakpointFilters") ? parsed.ExceptionBreakpointFilters : ExceptionBreakpointFilters,
        };

        static bool Has(JsonElement el, string prop) => el.TryGetProperty(prop, out _);
    }
}

public sealed record DapThread(int Id, string Name);

public sealed record DapSource(
    string? Name = null,
    string? Path = null,
    int? SourceReference = null,
    string? PresentationHint = null,
    string? Origin = null,
    string? AdapterDataJson = null);

public sealed record DapStackFrame(
    int Id,
    string Name,
    DapSource? Source,
    int Line,
    int Column,
    int? EndLine = null,
    int? EndColumn = null,
    string? ModuleId = null,
    string? PresentationHint = null);

public sealed record DapStackTraceResult(
    IReadOnlyList<DapStackFrame> StackFrames,
    int? TotalFrames = null);

public sealed record DapScope(
    string Name,
    int VariablesReference,
    bool Expensive = false,
    string? PresentationHint = null,
    int? NamedVariables = null,
    int? IndexedVariables = null,
    DapSource? Source = null,
    int? Line = null,
    int? Column = null,
    int? EndLine = null,
    int? EndColumn = null);

public sealed record DapVariable(
    string Name,
    string Value,
    string? Type = null,
    int VariablesReference = 0,
    string? EvaluateName = null,
    int? NamedVariables = null,
    int? IndexedVariables = null,
    string? MemoryReference = null);

public sealed record DapSourceBreakpoint(
    int Line,
    int? Column = null,
    string? Condition = null,
    string? HitCondition = null,
    string? LogMessage = null);

public sealed record DapVerifiedBreakpoint(
    int? Id,
    bool Verified,
    string? Message = null,
    string? SourcePath = null,
    int? Line = null,
    int? Column = null,
    int? EndLine = null,
    int? EndColumn = null);

public sealed record DapStoppedEvent(
    string Reason,
    int? ThreadId = null,
    bool AllThreadsStopped = false,
    string? Description = null,
    string? Text = null,
    IReadOnlyList<int>? HitBreakpointIds = null,
    long PauseGeneration = 0,
    bool PreserveFocusHint = false);

public sealed record DapContinuedEvent(
    int ThreadId,
    bool AllThreadsContinued = true);

public sealed record DapOutputEvent(
    string Category,
    string Output,
    string? SourcePath = null,
    int? Line = null,
    int? Column = null,
    string? Group = null,
    int? VariablesReference = null);

public sealed record DapExitedEvent(int ExitCode);

public sealed record DapTerminatedEvent(bool Restart = false);

public sealed record DapThreadEvent(string Reason, int ThreadId);

public sealed record DapBreakpointEvent(string Reason, DapVerifiedBreakpoint Breakpoint);

public sealed record DapEvaluateResult(
    string Result,
    string? Type = null,
    int VariablesReference = 0,
    int? NamedVariables = null,
    int? IndexedVariables = null,
    string? MemoryReference = null);

public sealed record DapSetVariableResult(
    string Value,
    string? Type = null,
    int VariablesReference = 0,
    int? NamedVariables = null,
    int? IndexedVariables = null);

public sealed record DapCompletionItem(
    string Label,
    string? Text = null,
    string? SortText = null,
    string? Detail = null,
    string? Type = null,
    int? Start = null,
    int? Length = null,
    int? SelectionStart = null,
    int? SelectionLength = null);

public sealed record DebugInlineValueEntry(
    int LineNumber,
    string Text);

public sealed record DapContinueResult(bool AllThreadsContinued = true);

public sealed record DapRunInTerminalRequest(
    string? Kind,
    string? Title,
    string Cwd,
    IReadOnlyList<string> Args,
    IReadOnlyDictionary<string, string?>? Env = null,
    bool? ArgsCanBeInterpretedByShell = null);

public sealed record DapRunInTerminalResponse(
    int? ProcessId = null,
    int? ShellProcessId = null);

public sealed record DapInitializeArguments
{
    public required string AdapterId { get; init; }
    public string ClientId { get; init; } = "awacode";
    public string ClientName { get; init; } = "AwA.Code";
    public string Locale { get; init; } = "en-US";
    public bool LinesStartAt1 { get; init; } = true;
    public bool ColumnsStartAt1 { get; init; } = true;
    public string PathFormat { get; init; } = "path";
    public bool SupportsVariableType { get; init; } = true;
    public bool SupportsVariablePaging { get; init; }
    public bool SupportsRunInTerminalRequest { get; init; }
    public bool SupportsMemoryReferences { get; init; }
    public bool SupportsProgressReporting { get; init; }
    public bool SupportsInvalidatedEvent { get; init; }
    public bool SupportsMemoryEvent { get; init; }
    public bool SupportsArgsCanBeInterpretedByShell { get; init; }
    public bool SupportsStartDebuggingRequest { get; init; }

    public JsonObject ToJsonObject() => new()
    {
        ["clientID"] = ClientId,
        ["clientName"] = ClientName,
        ["adapterID"] = AdapterId,
        ["locale"] = Locale,
        ["linesStartAt1"] = LinesStartAt1,
        ["columnsStartAt1"] = ColumnsStartAt1,
        ["pathFormat"] = PathFormat,
        ["supportsVariableType"] = SupportsVariableType,
        ["supportsVariablePaging"] = SupportsVariablePaging,
        ["supportsRunInTerminalRequest"] = SupportsRunInTerminalRequest,
        ["supportsMemoryReferences"] = SupportsMemoryReferences,
        ["supportsProgressReporting"] = SupportsProgressReporting,
        ["supportsInvalidatedEvent"] = SupportsInvalidatedEvent,
        ["supportsMemoryEvent"] = SupportsMemoryEvent,
        ["supportsArgsCanBeInterpretedByShell"] = SupportsArgsCanBeInterpretedByShell,
        ["supportsStartDebuggingRequest"] = SupportsStartDebuggingRequest,
    };
}

public sealed record DapEventEnvelope(int Seq, string Event, JsonElement? Body);

/// <summary>
/// Result of a pause-scoped DAP query (threads/stackTrace/scopes/variables/evaluate).
/// When <see cref="IsStale"/> is true, the debuggee resumed or ended before the reply arrived and the result was discarded.
/// </summary>
public sealed record DapPauseScopedResult<T>(
    long PauseGeneration,
    bool IsStale,
    T? Value);

/// <summary>
/// Parsed configuration entry from <c>.vscode/launch.json</c> with core fields extracted and all adapter-specific
/// properties preserved verbatim in <see cref="RawArguments"/>.
/// </summary>
public sealed record LaunchConfiguration(
    string Name,
    string Type,
    string Request,
    string? Program = null,
    IReadOnlyList<string>? Args = null,
    string? Cwd = null,
    IReadOnlyDictionary<string, string>? Env = null,
    bool StopOnEntry = false,
    string? Console = null,
    string? PreLaunchTask = null,
    string? PostDebugTask = null,
    bool NoDebug = false,
    JsonObject? RawArguments = null)
{
    public IReadOnlyList<string> EffectiveArgs => Args ?? [];
    public IReadOnlyDictionary<string, string> EffectiveEnv => Env ?? EmptyEnv;
    public JsonObject EffectiveRawArguments => RawArguments ?? new JsonObject();

    public bool IsAttach => string.Equals(Request, "attach", StringComparison.Ordinal);
    public bool IsLaunch => string.Equals(Request, "launch", StringComparison.Ordinal);

    private static readonly IReadOnlyDictionary<string, string> EmptyEnv =
        new Dictionary<string, string>(0, StringComparer.Ordinal);

    /// <summary>
    /// Creates an independent deep-cloned <see cref="JsonObject"/> ready to pass to DAP <c>launch</c> or <c>attach</c>,
    /// preserving all adapter-specific extension properties from <see cref="RawArguments"/> alongside core fields.
    /// </summary>
    public JsonObject BuildAdapterArguments(string? normalizedProgramPath = null, string? normalizedCwdPath = null)
    {
        var obj = RawArguments is not null
            ? (JsonObject)RawArguments.DeepClone()
            : new JsonObject();

        obj["name"] = Name;
        obj["type"] = Type;
        obj["request"] = Request;

        var effectiveProgram = normalizedProgramPath ?? Program;
        if (effectiveProgram is not null)
            obj["program"] = effectiveProgram;

        if (Args is not null)
        {
            var argsArray = new JsonArray();
            for (int i = 0; i < Args.Count; i++)
                argsArray.Add((JsonNode?)JsonValue.Create(Args[i]));
            obj["args"] = argsArray;
        }

        var effectiveCwd = normalizedCwdPath ?? Cwd;
        if (effectiveCwd is not null)
            obj["cwd"] = effectiveCwd;

        if (Env is { Count: > 0 })
        {
            var envObj = new JsonObject();
            foreach (var (key, value) in Env)
                envObj[key] = value;
            obj["env"] = envObj;
        }

        if (StopOnEntry)
            obj["stopOnEntry"] = true;

        if (Console is not null)
            obj["console"] = Console;

        if (NoDebug)
            obj["noDebug"] = true;

        return obj;
    }
}

public enum LaunchJsonDiagnosticSeverity
{
    Warning = 0,
    Error = 1,
}

public enum LaunchJsonDiagnosticCode
{
    None = 0,
    JsonSyntaxError = 1,
    InvalidRootShape = 2,
    MissingVersion = 3,
    MissingConfigurations = 4,
    InvalidConfigurationsShape = 5,
    InvalidConfigurationShape = 6,
    MissingName = 7,
    DuplicateName = 8,
    MissingType = 9,
    MissingRequest = 10,
    InvalidRequest = 11,
    InvalidFieldType = 12,
    InvalidArgs = 13,
    InvalidEnvironment = 14,
    DisallowedEnvironmentVariable = 15,
    UnresolvedVariable = 16,
    InvalidCompoundsShape = 17,
    InvalidCompoundShape = 18,
    MissingCompoundConfigurations = 19,
    UnknownCompoundConfiguration = 20,
}

public sealed record LaunchCompoundConfiguration(
    string Name,
    IReadOnlyList<string> Configurations,
    bool StopAll = false,
    string? PreLaunchTask = null);

public sealed record DapAdapterResolutionResult(
    bool Succeeded,
    DapAdapterDescriptor? Adapter,
    string? ErrorMessage = null,
    LaunchConfiguration? NormalizedConfiguration = null);

public sealed record LaunchJsonDiagnostic(
    LaunchJsonDiagnosticCode Code,
    LaunchJsonDiagnosticSeverity Severity,
    string Message,
    string? ConfigurationName = null,
    int? ConfigurationIndex = null,
    int? Line = null,
    int? Column = null);

public sealed record LaunchJsonParseResult(
    bool Succeeded,
    string? Version,
    IReadOnlyList<LaunchConfiguration> Configurations,
    IReadOnlyList<LaunchJsonDiagnostic> Diagnostics)
{
    public IReadOnlyList<LaunchCompoundConfiguration> Compounds { get; init; } = [];

    public LaunchJsonParseResult(
        bool Succeeded,
        string? Version,
        IReadOnlyList<LaunchConfiguration> Configurations,
        IReadOnlyList<LaunchJsonDiagnostic> Diagnostics,
        IReadOnlyList<LaunchCompoundConfiguration> Compounds)
        : this(Succeeded, Version, Configurations, Diagnostics)
    {
        this.Compounds = Compounds ?? [];
    }
}

public sealed class DapRequestException : Exception
{
    public string Command { get; }
    public int? ErrorId { get; }
    public string? ErrorFormat { get; }

    public DapRequestException(
        string command,
        string message,
        int? errorId = null,
        string? errorFormat = null)
        : base($"DAP request '{command}' failed: {message}")
    {
        Command = command;
        ErrorId = errorId;
        ErrorFormat = errorFormat;
    }
}

public sealed class DapDisconnectedException : IOException
{
    public DapDisconnectedException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

public enum DebugSecurityViolationReason
{
    None = 0,
    UntrustedWorkspace = 1,
    CommandMissing = 2,
    CommandNotAbsolutePath = 3,
    CommandContainsTraversal = 4,
    ShellCommandNotAllowed = 5,
    CommandInsideWorkspaceRepository = 6,
    InvalidAdapterArguments = 7,
    InvalidEnvironmentVariable = 8,
    DisallowedEnvironmentVariable = 9,
}

public sealed class DebugSecurityException : InvalidOperationException
{
    public DebugSecurityViolationReason Reason { get; }
    public string? TargetToken { get; }

    public DebugSecurityException(
        DebugSecurityViolationReason reason,
        string message,
        string? targetToken = null)
        : base(message)
    {
        Reason = reason;
        TargetToken = targetToken;
    }
}

public enum DebugSessionStartFailureReason
{
    None = 0,
    InvalidConfiguration = 1,
    DirtyDocumentsDeclined = 2,
    PreLaunchTaskMissingHandler = 3,
    PreLaunchTaskFailed = 4,
    AdapterLaunchFailed = 5,
    InitializationFailed = 6,
}

public sealed class DebugSessionStartException : InvalidOperationException
{
    public DebugSessionStartFailureReason Reason { get; }

    public DebugSessionStartException(
        DebugSessionStartFailureReason reason,
        string message,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Reason = reason;
    }
}

/// <summary>
/// Zero-reflection explicit <see cref="System.Text.Json"/> parser and converter helpers for DAP protocol types.
/// </summary>
internal static class DapJsonHelpers
{
    public static string? GetString(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    public static bool GetBool(JsonElement obj, string propertyName, bool defaultValue = false) =>
        obj.TryGetProperty(propertyName, out var prop)
            ? prop.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => defaultValue,
            }
            : defaultValue;

    public static bool? GetNullableBool(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var prop)
            ? prop.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null,
            }
            : null;

    public static int GetInt32(JsonElement obj, string propertyName, int defaultValue = 0) =>
        obj.TryGetProperty(propertyName, out var prop) &&
        prop.ValueKind == JsonValueKind.Number &&
        prop.TryGetInt32(out var value)
            ? value
            : defaultValue;

    public static int? GetNullableInt32(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var prop) &&
        prop.ValueKind == JsonValueKind.Number &&
        prop.TryGetInt32(out var value)
            ? value
            : null;

    public static string? GetStringOrNumberAsString(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var prop))
            return null;
        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString(),
            JsonValueKind.Number => prop.GetRawText(),
            _ => null,
        };
    }

    public static DapSource? ParseSource(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object)
            return null;

        string? adapterData = obj.TryGetProperty("adapterData", out var dataProp) &&
                              dataProp.ValueKind != JsonValueKind.Null &&
                              dataProp.ValueKind != JsonValueKind.Undefined
            ? dataProp.GetRawText()
            : null;

        return new DapSource(
            Name: GetString(obj, "name"),
            Path: GetString(obj, "path"),
            SourceReference: GetNullableInt32(obj, "sourceReference"),
            PresentationHint: GetString(obj, "presentationHint"),
            Origin: GetString(obj, "origin"),
            AdapterDataJson: adapterData);
    }

    public static DapSource? ParseOptionalSource(JsonElement parent, string propertyName = "source") =>
        parent.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.Object
            ? ParseSource(prop)
            : null;

    public static DapStackFrame ParseStackFrame(JsonElement obj) =>
        new(
            Id: GetInt32(obj, "id"),
            Name: GetString(obj, "name") ?? string.Empty,
            Source: ParseOptionalSource(obj),
            Line: GetInt32(obj, "line"),
            Column: GetInt32(obj, "column"),
            EndLine: GetNullableInt32(obj, "endLine"),
            EndColumn: GetNullableInt32(obj, "endColumn"),
            ModuleId: GetStringOrNumberAsString(obj, "moduleId"),
            PresentationHint: GetString(obj, "presentationHint"));

    public static DapScope ParseScope(JsonElement obj) =>
        new(
            Name: GetString(obj, "name") ?? string.Empty,
            VariablesReference: GetInt32(obj, "variablesReference"),
            Expensive: GetBool(obj, "expensive"),
            PresentationHint: GetString(obj, "presentationHint"),
            NamedVariables: GetNullableInt32(obj, "namedVariables"),
            IndexedVariables: GetNullableInt32(obj, "indexedVariables"),
            Source: ParseOptionalSource(obj),
            Line: GetNullableInt32(obj, "line"),
            Column: GetNullableInt32(obj, "column"),
            EndLine: GetNullableInt32(obj, "endLine"),
            EndColumn: GetNullableInt32(obj, "endColumn"));

    public static DapVariable ParseVariable(JsonElement obj) =>
        new(
            Name: GetString(obj, "name") ?? string.Empty,
            Value: GetString(obj, "value") ?? string.Empty,
            Type: GetString(obj, "type"),
            VariablesReference: GetInt32(obj, "variablesReference"),
            EvaluateName: GetString(obj, "evaluateName"),
            NamedVariables: GetNullableInt32(obj, "namedVariables"),
            IndexedVariables: GetNullableInt32(obj, "indexedVariables"),
            MemoryReference: GetString(obj, "memoryReference"));

    public static DapVerifiedBreakpoint ParseVerifiedBreakpoint(JsonElement obj, string? fallbackSourcePath = null)
    {
        var source = ParseOptionalSource(obj);
        return new DapVerifiedBreakpoint(
            Id: GetNullableInt32(obj, "id"),
            Verified: GetBool(obj, "verified"),
            Message: GetString(obj, "message"),
            SourcePath: source?.Path ?? fallbackSourcePath,
            Line: GetNullableInt32(obj, "line"),
            Column: GetNullableInt32(obj, "column"),
            EndLine: GetNullableInt32(obj, "endLine"),
            EndColumn: GetNullableInt32(obj, "endColumn"));
    }

    public static DapStoppedEvent ParseStoppedEvent(JsonElement? body, long pauseGeneration = 0)
    {
        if (body is not { ValueKind: JsonValueKind.Object } obj)
            return new DapStoppedEvent("unknown", PauseGeneration: pauseGeneration);

        IReadOnlyList<int>? hitIds = null;
        if (obj.TryGetProperty("hitBreakpointIds", out var idsProp) && idsProp.ValueKind == JsonValueKind.Array)
        {
            var list = new List<int>();
            foreach (var item in idsProp.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var id))
                    list.Add(id);
            }
            hitIds = list;
        }

        return new DapStoppedEvent(
            Reason: GetString(obj, "reason") ?? "unknown",
            ThreadId: GetNullableInt32(obj, "threadId"),
            AllThreadsStopped: GetBool(obj, "allThreadsStopped"),
            Description: GetString(obj, "description"),
            Text: GetString(obj, "text"),
            HitBreakpointIds: hitIds,
            PauseGeneration: pauseGeneration,
            PreserveFocusHint: GetBool(obj, "preserveFocusHint"));
    }

    public static DapContinuedEvent ParseContinuedEvent(JsonElement? body)
    {
        if (body is not { ValueKind: JsonValueKind.Object } obj)
            return new DapContinuedEvent(0, AllThreadsContinued: true);

        return new DapContinuedEvent(
            ThreadId: GetInt32(obj, "threadId"),
            AllThreadsContinued: GetBool(obj, "allThreadsContinued", defaultValue: true));
    }

    public static DapOutputEvent ParseOutputEvent(JsonElement? body)
    {
        if (body is not { ValueKind: JsonValueKind.Object } obj)
            return new DapOutputEvent("console", string.Empty);

        var source = ParseOptionalSource(obj);
        return new DapOutputEvent(
            Category: GetString(obj, "category") ?? "console",
            Output: GetString(obj, "output") ?? string.Empty,
            SourcePath: source?.Path,
            Line: GetNullableInt32(obj, "line"),
            Column: GetNullableInt32(obj, "column"),
            Group: GetString(obj, "group"),
            VariablesReference: GetNullableInt32(obj, "variablesReference"));
    }

    public static DapExitedEvent ParseExitedEvent(JsonElement? body)
    {
        if (body is not { ValueKind: JsonValueKind.Object } obj)
            return new DapExitedEvent(0);
        return new DapExitedEvent(GetInt32(obj, "exitCode"));
    }

    public static DapTerminatedEvent ParseTerminatedEvent(JsonElement? body)
    {
        if (body is not { ValueKind: JsonValueKind.Object } obj)
            return new DapTerminatedEvent(false);

        bool restart = false;
        if (obj.TryGetProperty("restart", out var prop))
        {
            restart = prop.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Null or JsonValueKind.Undefined => false,
                _ => true, // DAP spec allows `restart?: any` (truthy object means restart with payload).
            };
        }
        return new DapTerminatedEvent(restart);
    }

    public static DapThreadEvent ParseThreadEvent(JsonElement? body)
    {
        if (body is not { ValueKind: JsonValueKind.Object } obj)
            return new DapThreadEvent("unknown", 0);
        return new DapThreadEvent(
            Reason: GetString(obj, "reason") ?? "unknown",
            ThreadId: GetInt32(obj, "threadId"));
    }

    public static DapBreakpointEvent? ParseBreakpointEvent(JsonElement? body)
    {
        if (body is not { ValueKind: JsonValueKind.Object } obj)
            return null;
        if (!obj.TryGetProperty("breakpoint", out var bpProp) || bpProp.ValueKind != JsonValueKind.Object)
            return null;
        return new DapBreakpointEvent(
            Reason: GetString(obj, "reason") ?? "changed",
            Breakpoint: ParseVerifiedBreakpoint(bpProp));
    }

    public static DapEvaluateResult ParseEvaluateResult(JsonElement? body)
    {
        if (body is not { ValueKind: JsonValueKind.Object } obj)
            return new DapEvaluateResult(string.Empty);

        return new DapEvaluateResult(
            Result: GetString(obj, "result") ?? string.Empty,
            Type: GetString(obj, "type"),
            VariablesReference: GetInt32(obj, "variablesReference"),
            NamedVariables: GetNullableInt32(obj, "namedVariables"),
            IndexedVariables: GetNullableInt32(obj, "indexedVariables"),
            MemoryReference: GetString(obj, "memoryReference"));
    }

    public static DapSetVariableResult ParseSetVariableResult(JsonElement? body)
    {
        if (body is not { ValueKind: JsonValueKind.Object } obj)
            return new DapSetVariableResult(string.Empty);

        return new DapSetVariableResult(
            Value: GetString(obj, "value") ?? string.Empty,
            Type: GetString(obj, "type"),
            VariablesReference: GetInt32(obj, "variablesReference"),
            NamedVariables: GetNullableInt32(obj, "namedVariables"),
            IndexedVariables: GetNullableInt32(obj, "indexedVariables"));
    }

    public static DapCompletionItem ParseCompletionItem(JsonElement obj) =>
        new(
            Label: GetString(obj, "label") ?? string.Empty,
            Text: GetString(obj, "text"),
            SortText: GetString(obj, "sortText"),
            Detail: GetString(obj, "detail"),
            Type: GetString(obj, "type"),
            Start: GetNullableInt32(obj, "start"),
            Length: GetNullableInt32(obj, "length"),
            SelectionStart: GetNullableInt32(obj, "selectionStart"),
            SelectionLength: GetNullableInt32(obj, "selectionLength"));

    public static DapRunInTerminalRequest ParseRunInTerminalRequest(JsonElement? arguments)
    {
        if (arguments is not { ValueKind: JsonValueKind.Object } obj)
            return new DapRunInTerminalRequest(null, null, string.Empty, []);

        var args = new List<string>();
        if (obj.TryGetProperty("args", out var argsProp) && argsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in argsProp.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                    args.Add(item.GetString() ?? string.Empty);
            }
        }

        Dictionary<string, string?>? env = null;
        if (obj.TryGetProperty("env", out var envProp) && envProp.ValueKind == JsonValueKind.Object)
        {
            env = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var prop in envProp.EnumerateObject())
            {
                env[prop.Name] = prop.Value.ValueKind == JsonValueKind.String
                    ? prop.Value.GetString()
                    : null;
            }
        }

        return new DapRunInTerminalRequest(
            Kind: GetString(obj, "kind"),
            Title: GetString(obj, "title"),
            Cwd: GetString(obj, "cwd") ?? string.Empty,
            Args: args,
            Env: env,
            ArgsCanBeInterpretedByShell: GetNullableBool(obj, "argsCanBeInterpretedByShell"));
    }

    public static JsonNode? ToJsonNode(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var obj = new JsonObject();
                foreach (var prop in element.EnumerateObject())
                    obj[prop.Name] = ToJsonNode(prop.Value);
                return obj;
            }
            case JsonValueKind.Array:
            {
                var arr = new JsonArray();
                foreach (var item in element.EnumerateArray())
                    arr.Add(ToJsonNode(item));
                return arr;
            }
            case JsonValueKind.String:
                return JsonValue.Create(element.GetString());
            case JsonValueKind.True:
                return JsonValue.Create(true);
            case JsonValueKind.False:
                return JsonValue.Create(false);
            case JsonValueKind.Number:
                if (element.TryGetInt64(out var int64Val))
                    return JsonValue.Create(int64Val);
                if (element.TryGetDouble(out var doubleVal))
                    return JsonValue.Create(doubleVal);
                return JsonNode.Parse(element.GetRawText());
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
            default:
                return null;
        }
    }
}

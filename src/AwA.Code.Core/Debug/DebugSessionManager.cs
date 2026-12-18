using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.LanguageServices;

namespace AwA.Code.Core.Debug;

/// <summary>
/// Options for starting a DAP debug session through <see cref="DebugSessionManager"/>.
/// Defaults <see cref="IsWorkspaceTrusted"/> to <see langword="false"/> (fail-closed).
/// When <see cref="Adapter"/> is omitted, <see cref="DebugSessionManager"/> automatically resolves
/// built-in adapters (<c>coreclr</c>/<c>awa-coreclr</c>, <c>debugpy</c>/<c>python</c>, <c>pwa-node</c>/<c>node</c>).
/// </summary>
public sealed record DebugSessionStartOptions
{
    public required LaunchConfiguration Configuration { get; init; }
    public DapAdapterDescriptor? Adapter { get; init; }
    public bool IsWorkspaceTrusted { get; init; }
    public string? WorkspaceRoot { get; init; }
    public IReadOnlyList<string>? WorkspaceRoots { get; init; }
    public IReadOnlyList<string>? ExceptionBreakpointFilters { get; init; }
    public IReadOnlyList<string>? InitialBreakpointSyncFiles { get; init; }
    public TimeSpan InitializationTimeout { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan ShutdownTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public Func<CancellationToken, Task<bool>>? SaveDirtyDocumentsAsync { get; init; }
    public Func<string, CancellationToken, Task<bool>>? RunPreLaunchTaskAsync { get; init; }
    public Func<string, CancellationToken, Task>? RunPostDebugTaskAsync { get; init; }
    public Func<DapRunInTerminalRequest, CancellationToken, Task<DapRunInTerminalResponse>>? RunInTerminalHandler { get; init; }
    public DapReverseRequestHandler? ReverseRequestHandler { get; init; }
}

/// <summary>
/// Live or completed DAP debug session managed by <see cref="DebugSessionManager"/>.
/// Enforces pause-generation scoping on threads/stackFrames/scopes/variables/evaluate so late results
/// from superseded or resumed pause generations are strictly discarded.
/// </summary>
public sealed class DebugSession
{
    private const int MaxOutputLogEntries = 10_000;
    private const int InlineValueLookbackLines = 60;
    private const int MaxInlineValueTextLength = 60;
    private const int MaxInlineValueVariablesPerScope = 200;

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private readonly Lock stateLock = new();
    private readonly DapClient client;
    private readonly DapTransportConnection connection;
    private readonly BreakpointStore breakpointStore;
    private readonly IDiagnosticSink diagnostics;
    private readonly Func<string, CancellationToken, Task>? runPostDebugTaskAsync;
    private readonly Func<CancellationToken, Task<DebugSession>>? restartHandler;
    private readonly TimeSpan shutdownTimeout;
    private readonly bool hasRunInTerminalHandler;

    private readonly HashSet<string> syncedBreakpointFiles = [with(PathComparer)];
    private readonly Queue<DapOutputEvent> outputLog = new();
    private readonly Dictionary<int, IReadOnlyList<DapVariable>> variablesByReference = new();
    private readonly List<(long AfterGeneration, TaskCompletionSource<DapStoppedEvent> Tcs)> stoppedWaiters = [];

    private readonly TaskCompletionSource<bool> initializedEventTcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> completionTcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim breakpointSyncLock = new(1, 1);
    private int breakpointSyncLockDisposed;

    private DebugSessionState state = DebugSessionState.Initializing;
    private DapCapabilities capabilities = DapCapabilities.Empty;
    private JsonObject? lastAdapterArguments;
    private long pauseGeneration;
    private long activePauseGeneration;
    private bool isPaused;
    private DapStoppedEvent? currentStoppedEvent;
    private int? activeThreadId;
    private int? activeFrameId;
    private IReadOnlyList<DapThread> threads = [];
    private IReadOnlyList<DapStackFrame> activeStackFrames = [];
    private IReadOnlyList<DapScope> activeScopes = [];
    private long staleResultsDiscardedCount;

    private bool isInitialized;
    private bool hasExited;
    private int? exitCode;
    private bool hasTerminated;
    private bool restartRequested;
    private bool isDisconnected;
    private int postDebugTaskStarted;
    private bool postDebugTaskExecuted;
    private int pendingBreakpointSyncCount;
    private TaskCompletionSource<bool>? pendingBreakpointSyncIdleTcs;
    private Task? finalizeTask;

    internal DebugSession(
        DebugSessionId id,
        LaunchConfiguration configuration,
        DapAdapterDescriptor adapter,
        DapClient client,
        DapTransportConnection connection,
        BreakpointStore breakpointStore,
        IDiagnosticSink diagnostics,
        Func<string, CancellationToken, Task>? runPostDebugTaskAsync,
        TimeSpan shutdownTimeout,
        bool hasRunInTerminalHandler,
        Func<CancellationToken, Task<DebugSession>>? restartHandler = null)
    {
        Id = id;
        Configuration = configuration;
        Adapter = adapter;
        this.client = client;
        this.connection = connection;
        this.breakpointStore = breakpointStore;
        this.diagnostics = diagnostics;
        this.runPostDebugTaskAsync = runPostDebugTaskAsync;
        this.restartHandler = restartHandler;
        this.shutdownTimeout = shutdownTimeout;
        this.hasRunInTerminalHandler = hasRunInTerminalHandler;

        client.EventReceived += OnClientEventReceived;
        client.Disconnected += OnClientDisconnected;
    }

    public DebugSessionId Id { get; }
    public LaunchConfiguration Configuration { get; }
    public DapAdapterDescriptor Adapter { get; }
    public int? AdapterProcessId => connection.ProcessId;
    public bool IsAdapterProcessExited => connection.HasExited;
    public bool DefaultTerminateDebuggee => !Configuration.IsAttach;
    public Task CompletionTask => completionTcs.Task;

    public DebugSessionState State { get { lock (stateLock) return state; } }
    public DapCapabilities Capabilities { get { lock (stateLock) return capabilities; } }
    public long PauseGeneration { get { lock (stateLock) return pauseGeneration; } }
    public long ActivePauseGeneration { get { lock (stateLock) return activePauseGeneration; } }
    public bool IsPaused { get { lock (stateLock) return isPaused; } }
    public DapStoppedEvent? CurrentStoppedEvent { get { lock (stateLock) return currentStoppedEvent; } }
    public int? ActiveThreadId { get { lock (stateLock) return activeThreadId; } }
    public int? ActiveFrameId { get { lock (stateLock) return activeFrameId; } }
    public IReadOnlyList<DapThread> Threads { get { lock (stateLock) return threads; } }
    public IReadOnlyList<DapStackFrame> ActiveStackFrames { get { lock (stateLock) return activeStackFrames; } }
    public IReadOnlyList<DapScope> ActiveScopes { get { lock (stateLock) return activeScopes; } }
    public long StaleResultsDiscardedCount { get { lock (stateLock) return staleResultsDiscardedCount; } }
    public bool HasExited { get { lock (stateLock) return hasExited; } }
    public int? ExitCode { get { lock (stateLock) return exitCode; } }
    public bool HasTerminated { get { lock (stateLock) return hasTerminated; } }
    public bool RestartRequested { get { lock (stateLock) return restartRequested; } }
    public bool IsDisconnected { get { lock (stateLock) return isDisconnected; } }
    public bool PostDebugTaskExecuted { get { lock (stateLock) return postDebugTaskExecuted; } }

    public IReadOnlyList<DapOutputEvent> OutputLog
    {
        get
        {
            lock (stateLock)
                return outputLog.Count == 0 ? [] : outputLog.ToArray();
        }
    }

    // Capability projection helpers (per design/10-scm-terminal-debug.md).
    public bool SupportsConditionalBreakpoints => Capabilities.SupportsConditionalBreakpoints;
    public bool SupportsHitConditionalBreakpoints => Capabilities.SupportsHitConditionalBreakpoints;
    public bool SupportsLogPoints => Capabilities.SupportsLogPoints;
    public bool SupportsEvaluateForHovers => Capabilities.SupportsEvaluateForHovers;
    public bool SupportsSetVariable => Capabilities.SupportsSetVariable;
    public bool SupportsSetExpression => Capabilities.SupportsSetExpression;
    public bool SupportsTerminateRequest => Capabilities.SupportsTerminateRequest;
    public bool SupportTerminateDebuggee => Capabilities.SupportTerminateDebuggee;
    public bool SupportsSteppingGranularity => Capabilities.SupportsSteppingGranularity;
    public bool SupportsCompletionsRequest => Capabilities.SupportsCompletionsRequest;
    public bool SupportsRestartRequest => Capabilities.SupportsRestartRequest;
    public IReadOnlyList<DapExceptionBreakpointFilter> ExceptionBreakpointFilters => Capabilities.ExceptionBreakpointFilters;
    public bool SupportsRunInTerminal => hasRunInTerminalHandler;

    public IReadOnlyList<DapVariable> GetCachedVariables(int variablesReference)
    {
        lock (stateLock)
        {
            return variablesByReference.TryGetValue(variablesReference, out var cached)
                ? cached
                : [];
        }
    }

    public event Action<DebugSession, DebugSessionState>? StateChanged;
    public event Action<DebugSession, DapStoppedEvent>? Stopped;
    public event Action<DebugSession, DapContinuedEvent>? Continued;
    public event Action<DebugSession, DapOutputEvent>? OutputReceived;
    public event Action<DebugSession, DapExitedEvent>? Exited;
    public event Action<DebugSession, DapTerminatedEvent>? Terminated;
    public event Action<DebugSession, DapCapabilities>? CapabilitiesUpdated;
    public event Action<DebugSession, Exception?>? Disconnected;

    internal async Task InitializeAndStartAsync(
        DebugSessionStartOptions options,
        CancellationToken cancellationToken)
    {
        using var initTimeoutCts = options.InitializationTimeout > TimeSpan.Zero &&
                                   options.InitializationTimeout != Timeout.InfiniteTimeSpan
            ? new CancellationTokenSource(options.InitializationTimeout)
            : null;
        using var linkedCts = initTimeoutCts is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, initTimeoutCts.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var initCt = linkedCts.Token;

        client.Start();

        var initArgs = new DapInitializeArguments
        {
            AdapterId = string.IsNullOrWhiteSpace(Adapter.AdapterType) ? Configuration.Type : Adapter.AdapterType,
            SupportsRunInTerminalRequest = hasRunInTerminalHandler,
        };

        var negotiatedCapabilities = await client.InitializeAsync(initArgs, initCt).ConfigureAwait(false);
        lock (stateLock)
            capabilities = negotiatedCapabilities;

        // Canonicalize local existing program/cwd paths so BreakpointStore canonical real paths
        // match paths executed by real adapters (notably macOS /var -> /private/var symlinks).
        string? normalizedProgram = null;
        if (!string.IsNullOrWhiteSpace(Configuration.Program) && File.Exists(Configuration.Program))
            normalizedProgram = LanguageServerConfigParser.NormalizePathWithRealTarget(Configuration.Program);

        string? normalizedCwd = null;
        if (!string.IsNullOrWhiteSpace(Configuration.Cwd) && Directory.Exists(Configuration.Cwd))
            normalizedCwd = LanguageServerConfigParser.NormalizePathWithRealTarget(Configuration.Cwd);

        var adapterArguments = Configuration.BuildAdapterArguments(normalizedProgram, normalizedCwd);
        if (DebugSessionManager.IsCoreClrAdapterType(Configuration.Type) ||
            DebugSessionManager.IsCoreClrAdapterType(Adapter.AdapterType))
        {
            DebugSessionManager.ApplyCoreClrLaunchDefaults(adapterArguments, Configuration, options.WorkspaceRoot);
        }

        lock (stateLock)
            lastAdapterArguments = (JsonObject)adapterArguments.DeepClone();

        // CRITICAL DAP HANDSHAKE ORDERING:
        // Fire launch/attach WITHOUT awaiting its response first! Real adapters like debugpy emit
        // the `initialized` event upon receiving `launch`, and only respond to `launch` AFTER the
        // client finishes `setBreakpoints` + `configurationDone`.
        Task startRequestTask = Configuration.IsAttach
            ? client.AttachAsync(adapterArguments, initCt)
            : client.LaunchAsync(adapterArguments, initCt);

        if (!Configuration.NoDebug)
        {
            await WaitForInitializedOrFailureAsync(
                initializedEventTcs.Task,
                startRequestTask,
                client.DisconnectedTask,
                initCt).ConfigureAwait(false);

            await SyncInitialBreakpointsAsync(options, initCt).ConfigureAwait(false);

            var initialExceptionFilters = FilterSupportedExceptionFilters(
                MergeInitialExceptionFilters(
                    options.ExceptionBreakpointFilters,
                    breakpointStore.GetEnabledExceptionFilters()));
            if (initialExceptionFilters.Count > 0)
            {
                await client.SetExceptionBreakpointsAsync(initialExceptionFilters, initCt)
                    .ConfigureAwait(false);
            }

            if (Capabilities.SupportsConfigurationDoneRequest)
                await client.ConfigurationDoneAsync(initCt).ConfigureAwait(false);
        }

        await startRequestTask.ConfigureAwait(false);

        bool transitionedToRunning = false;
        lock (stateLock)
        {
            isInitialized = true;
            if (state == DebugSessionState.Initializing)
            {
                state = DebugSessionState.Running;
                transitionedToRunning = true;
            }
        }

        if (transitionedToRunning)
            StateChanged?.Invoke(this, DebugSessionState.Running);
    }

    private static async Task WaitForInitializedOrFailureAsync(
        Task<bool> initializedTask,
        Task startRequestTask,
        Task<Exception?> disconnectedTask,
        CancellationToken cancellationToken)
    {
        if (initializedTask.IsCompletedSuccessfully)
            return;

        var cancelTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancelReg = cancellationToken.Register(static state =>
            ((TaskCompletionSource<bool>)state!).TrySetResult(true), cancelTcs);

        var first = await Task.WhenAny(initializedTask, startRequestTask, disconnectedTask, cancelTcs.Task)
            .ConfigureAwait(false);

        if (first == initializedTask)
            return;

        if (first == startRequestTask)
        {
            // If launch/attach failed or canceled immediately, propagate that error right away instead of hanging.
            if (startRequestTask.IsFaulted || startRequestTask.IsCanceled)
                await startRequestTask.ConfigureAwait(false);

            // Some adapters respond to launch/attach immediately and then emit `initialized`.
            if (initializedTask.IsCompletedSuccessfully)
                return;

            var second = await Task.WhenAny(initializedTask, disconnectedTask, cancelTcs.Task)
                .ConfigureAwait(false);
            if (second == initializedTask)
                return;
            if (second == cancelTcs.Task)
                cancellationToken.ThrowIfCancellationRequested();

            throw new DapDisconnectedException("Debug adapter disconnected before emitting the 'initialized' event.");
        }

        if (first == cancelTcs.Task)
            cancellationToken.ThrowIfCancellationRequested();

        throw new DapDisconnectedException("Debug adapter disconnected before emitting the 'initialized' event.");
    }

    private async Task SyncInitialBreakpointsAsync(
        DebugSessionStartOptions options,
        CancellationToken cancellationToken)
    {
        HashSet<string> filesToSync = [with(PathComparer)];
        foreach (var file in breakpointStore.GetAllBreakpoints().Keys)
            filesToSync.Add(file);

        if (options.InitialBreakpointSyncFiles is { Count: > 0 })
        {
            for (int i = 0; i < options.InitialBreakpointSyncFiles.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(options.InitialBreakpointSyncFiles[i]))
                    filesToSync.Add(BreakpointStore.NormalizeSourceKey(options.InitialBreakpointSyncFiles[i]));
            }
        }

        foreach (var file in filesToSync)
            await SendFileBreakpointsCoreAsync(file, cancellationToken).ConfigureAwait(false);
    }

    public async Task<DapPauseScopedResult<IReadOnlyList<DapThread>>> GetThreadsAsync(
        long? expectedPauseGeneration = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryCapturePauseGeneration(expectedPauseGeneration, requirePaused: false, out long capturedGen, out bool isPauseBound))
            return new DapPauseScopedResult<IReadOnlyList<DapThread>>(expectedPauseGeneration ?? 0, IsStale: true, Value: null);

        IReadOnlyList<DapThread> result;
        try
        {
            result = await client.ThreadsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DapRequestException) when (isPauseBound && IsGenerationStale(capturedGen))
        {
            RecordStaleDiscard();
            return new DapPauseScopedResult<IReadOnlyList<DapThread>>(capturedGen, IsStale: true, Value: null);
        }

        lock (stateLock)
        {
            if (isPauseBound && (!isPaused || activePauseGeneration != capturedGen))
            {
                staleResultsDiscardedCount++;
                return new DapPauseScopedResult<IReadOnlyList<DapThread>>(capturedGen, IsStale: true, Value: null);
            }

            if (IsEndedStateLocked())
            {
                staleResultsDiscardedCount++;
                return new DapPauseScopedResult<IReadOnlyList<DapThread>>(capturedGen, IsStale: true, Value: null);
            }

            threads = result;
        }

        return new DapPauseScopedResult<IReadOnlyList<DapThread>>(capturedGen, IsStale: false, Value: result);
    }

    public async Task<DapPauseScopedResult<DapStackTraceResult>> GetStackTraceAsync(
        int threadId,
        int? startFrame = null,
        int? levels = null,
        long? expectedPauseGeneration = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryCapturePauseGeneration(expectedPauseGeneration, requirePaused: true, out long capturedGen, out _))
            return new DapPauseScopedResult<DapStackTraceResult>(expectedPauseGeneration ?? 0, IsStale: true, Value: null);

        DapStackTraceResult result;
        try
        {
            result = await client.StackTraceAsync(threadId, startFrame, levels, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (DapRequestException) when (IsGenerationStale(capturedGen))
        {
            RecordStaleDiscard();
            return new DapPauseScopedResult<DapStackTraceResult>(capturedGen, IsStale: true, Value: null);
        }

        lock (stateLock)
        {
            if (!isPaused || activePauseGeneration != capturedGen)
            {
                staleResultsDiscardedCount++;
                diagnostics.RecordEvent("debug.dap", "stale_stacktrace_discarded", DiagnosticSeverity.Debug,
                    scopeId: Id.Value, epoch: capturedGen);
                return new DapPauseScopedResult<DapStackTraceResult>(capturedGen, IsStale: true, Value: null);
            }

            activeThreadId = threadId;
            activeStackFrames = result.StackFrames;
            if (result.StackFrames.Count > 0 && activeFrameId is null)
                activeFrameId = result.StackFrames[0].Id;
        }

        return new DapPauseScopedResult<DapStackTraceResult>(capturedGen, IsStale: false, Value: result);
    }

    public async Task<DapPauseScopedResult<IReadOnlyList<DapScope>>> GetScopesAsync(
        int frameId,
        long? expectedPauseGeneration = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryCapturePauseGeneration(expectedPauseGeneration, requirePaused: true, out long capturedGen, out _))
            return new DapPauseScopedResult<IReadOnlyList<DapScope>>(expectedPauseGeneration ?? 0, IsStale: true, Value: null);

        IReadOnlyList<DapScope> result;
        try
        {
            result = await client.ScopesAsync(frameId, cancellationToken).ConfigureAwait(false);
        }
        catch (DapRequestException) when (IsGenerationStale(capturedGen))
        {
            RecordStaleDiscard();
            return new DapPauseScopedResult<IReadOnlyList<DapScope>>(capturedGen, IsStale: true, Value: null);
        }

        lock (stateLock)
        {
            if (!isPaused || activePauseGeneration != capturedGen)
            {
                staleResultsDiscardedCount++;
                diagnostics.RecordEvent("debug.dap", "stale_scopes_discarded", DiagnosticSeverity.Debug,
                    scopeId: Id.Value, epoch: capturedGen);
                return new DapPauseScopedResult<IReadOnlyList<DapScope>>(capturedGen, IsStale: true, Value: null);
            }

            activeFrameId = frameId;
            activeScopes = result;
        }

        return new DapPauseScopedResult<IReadOnlyList<DapScope>>(capturedGen, IsStale: false, Value: result);
    }

    public async Task<DapPauseScopedResult<IReadOnlyList<DapVariable>>> GetVariablesAsync(
        int variablesReference,
        string? filter = null,
        int? start = null,
        int? count = null,
        long? expectedPauseGeneration = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryCapturePauseGeneration(expectedPauseGeneration, requirePaused: true, out long capturedGen, out _))
            return new DapPauseScopedResult<IReadOnlyList<DapVariable>>(expectedPauseGeneration ?? 0, IsStale: true, Value: null);

        IReadOnlyList<DapVariable> result;
        try
        {
            result = await client.VariablesAsync(variablesReference, filter, start, count, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (DapRequestException) when (IsGenerationStale(capturedGen))
        {
            RecordStaleDiscard();
            return new DapPauseScopedResult<IReadOnlyList<DapVariable>>(capturedGen, IsStale: true, Value: null);
        }

        lock (stateLock)
        {
            if (!isPaused || activePauseGeneration != capturedGen)
            {
                staleResultsDiscardedCount++;
                diagnostics.RecordEvent("debug.dap", "stale_variables_discarded", DiagnosticSeverity.Debug,
                    scopeId: Id.Value, epoch: capturedGen);
                return new DapPauseScopedResult<IReadOnlyList<DapVariable>>(capturedGen, IsStale: true, Value: null);
            }

            variablesByReference[variablesReference] = result;
        }

        return new DapPauseScopedResult<IReadOnlyList<DapVariable>>(capturedGen, IsStale: false, Value: result);
    }

    public async Task<DapPauseScopedResult<DapEvaluateResult>> EvaluateAsync(
        string expression,
        int? frameId = null,
        string? context = "repl",
        long? expectedPauseGeneration = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expression);
        bool requirePaused = frameId.HasValue || expectedPauseGeneration.HasValue;
        if (!TryCapturePauseGeneration(expectedPauseGeneration, requirePaused: requirePaused, out long capturedGen, out bool isPauseBound))
            return new DapPauseScopedResult<DapEvaluateResult>(expectedPauseGeneration ?? 0, IsStale: true, Value: null);

        int? effectiveFrameId = frameId;
        if (effectiveFrameId is null && isPauseBound)
        {
            lock (stateLock)
                effectiveFrameId = activeFrameId;
        }

        DapEvaluateResult result;
        try
        {
            result = await client.EvaluateAsync(expression, effectiveFrameId, context, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (DapRequestException) when (isPauseBound && IsGenerationStale(capturedGen))
        {
            RecordStaleDiscard();
            return new DapPauseScopedResult<DapEvaluateResult>(capturedGen, IsStale: true, Value: null);
        }

        lock (stateLock)
        {
            if (isPauseBound && (!isPaused || activePauseGeneration != capturedGen))
            {
                staleResultsDiscardedCount++;
                diagnostics.RecordEvent("debug.dap", "stale_evaluate_discarded", DiagnosticSeverity.Debug,
                    scopeId: Id.Value, epoch: capturedGen);
                return new DapPauseScopedResult<DapEvaluateResult>(capturedGen, IsStale: true, Value: null);
            }

            if (IsEndedStateLocked())
            {
                staleResultsDiscardedCount++;
                return new DapPauseScopedResult<DapEvaluateResult>(capturedGen, IsStale: true, Value: null);
            }
        }

        return new DapPauseScopedResult<DapEvaluateResult>(capturedGen, IsStale: false, Value: result);
    }

    /// <summary>
    /// Updates active exception breakpoint filters on the debug adapter (<c>setExceptionBreakpoints</c>)
    /// and returns verified breakpoints when reported by the adapter.
    /// </summary>
    public async Task<IReadOnlyList<DapVerifiedBreakpoint>> SetExceptionBreakpointsAsync(
        IReadOnlyList<string> filters,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filters);
        await breakpointSyncLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await client.SetExceptionBreakpointsAsync(filters, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            breakpointSyncLock.Release();
        }
    }

    /// <summary>
    /// Mutates a live variable inside the currently paused frame via DAP <c>setVariable</c>
    /// and updates the local variable cache when still paused on the same generation.
    /// </summary>
    public async Task<DapSetVariableResult> SetVariableAsync(
        int variablesReference,
        string name,
        string value,
        CancellationToken cancellationToken = default)
    {
        if (variablesReference <= 0)
            throw new ArgumentOutOfRangeException(nameof(variablesReference), variablesReference, "Variables reference must be positive.");
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(value);

        long capturedGen = ActivePauseGeneration;
        var result = await client.SetVariableAsync(variablesReference, name, value, cancellationToken)
            .ConfigureAwait(false);

        lock (stateLock)
        {
            if (isPaused &&
                capturedGen > 0 &&
                activePauseGeneration == capturedGen &&
                variablesByReference.TryGetValue(variablesReference, out var cached))
            {
                var updated = new DapVariable[cached.Count];
                bool matched = false;
                for (int i = 0; i < cached.Count; i++)
                {
                    var item = cached[i];
                    if (!matched && string.Equals(item.Name, name, StringComparison.Ordinal))
                    {
                        updated[i] = item with
                        {
                            Value = result.Value,
                            Type = result.Type ?? item.Type,
                            VariablesReference = result.VariablesReference,
                            NamedVariables = result.NamedVariables ?? item.NamedVariables,
                            IndexedVariables = result.IndexedVariables ?? item.IndexedVariables,
                        };
                        matched = true;
                    }
                    else
                    {
                        updated[i] = item;
                    }
                }

                if (matched)
                    variablesByReference[variablesReference] = updated;
            }
        }

        return result;
    }

    /// <summary>
    /// Safely evaluates a hovered expression with <c>context: "hover"</c> under a bounded timeout.
    /// Never mutates session state and never throws (returns <see langword="null"/> on invalid/unsafe expressions,
    /// non-paused sessions, stale pause generations, timeouts, or adapter errors).
    /// </summary>
    public async Task<DapEvaluateResult?> EvaluateHoverAsync(
        string expression,
        int? frameId = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsSafeHoverExpression(expression))
            return null;

        long capturedGen;
        int? effectiveFrameId;
        lock (stateLock)
        {
            if (IsEndedStateLocked() || !isPaused || activePauseGeneration <= 0)
                return null;
            capturedGen = activePauseGeneration;
            effectiveFrameId = frameId ?? activeFrameId;
        }

        DapEvaluateResult? result;
        try
        {
            result = await client.EvaluateHoverAsync(
                expression.Trim(),
                effectiveFrameId,
                DapClient.DefaultHoverTimeout,
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }

        if (result is null)
            return null;

        lock (stateLock)
        {
            if (IsEndedStateLocked() || !isPaused || activePauseGeneration != capturedGen)
                return null;
        }

        return result;
    }

    /// <summary>
    /// Queries Debug Console REPL completions via DAP <c>completions</c> without throwing on adapter errors.
    /// </summary>
    public async Task<IReadOnlyList<DapCompletionItem>> GetCompletionsAsync(
        string text,
        int column,
        int? frameId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);

        long capturedGen;
        bool isPauseBound;
        int? effectiveFrameId;
        lock (stateLock)
        {
            if (IsEndedStateLocked() || !capabilities.SupportsCompletionsRequest)
                return [];
            isPauseBound = isPaused && activePauseGeneration > 0;
            capturedGen = isPauseBound ? activePauseGeneration : 0;
            effectiveFrameId = frameId ?? (isPauseBound ? activeFrameId : null);
        }

        IReadOnlyList<DapCompletionItem> items;
        try
        {
            items = await client.GetCompletionsAsync(text, column, effectiveFrameId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DapRequestException or TimeoutException or DapDisconnectedException or ObjectDisposedException)
        {
            return [];
        }

        if (isPauseBound && IsGenerationStale(capturedGen))
            return [];

        return items;
    }

    /// <summary>
    /// Restarts this debug session using native DAP <c>restart</c> when <see cref="DapCapabilities.SupportsRestartRequest"/>
    /// is true, or cleanly stops and relaunches with the exact same <see cref="LaunchConfiguration"/>.
    /// </summary>
    public async Task<DebugSession> RestartSessionAsync(CancellationToken cancellationToken = default)
    {
        if (restartHandler is not null)
            return await restartHandler(cancellationToken).ConfigureAwait(false);

        if (Capabilities.SupportsRestartRequest && !IsEndedOrDisconnected())
        {
            await RestartNativeAsync(cancellationToken).ConfigureAwait(false);
            return this;
        }

        throw new NotSupportedException(
            "Restarting requires either adapter supportsRestartRequest or a session managed by DebugSessionManager.");
    }

    internal async Task RestartNativeAsync(CancellationToken cancellationToken)
    {
        JsonObject? restartArgs;
        lock (stateLock)
            restartArgs = lastAdapterArguments is not null ? (JsonObject)lastAdapterArguments.DeepClone() : null;

        await client.RestartAsync(restartArgs, cancellationToken: cancellationToken).ConfigureAwait(false);

        bool transitionedToRunning = false;
        lock (stateLock)
        {
            if (!IsEndedStateLocked())
            {
                ClearPauseStateLocked();
                if (state != DebugSessionState.Running)
                {
                    state = DebugSessionState.Running;
                    transitionedToRunning = true;
                }
            }
        }

        if (transitionedToRunning)
            StateChanged?.Invoke(this, DebugSessionState.Running);
    }

    /// <summary>
    /// Collects compact VS Code <c>debug.inlineValues</c> annotations by querying non-expensive Locals/Arguments scopes
    /// for <paramref name="frameId"/> (without deep child expansion) and mapping scalar/compact values onto source lines
    /// in <c>[Math.Max(1, stoppedLine - 60)..stoppedLine]</c> where each variable identifier appears.
    /// </summary>
    public async Task<IReadOnlyList<DebugInlineValueEntry>> CollectInlineValuesAsync(
        string sourcePath,
        int stoppedLine,
        int frameId,
        string[] sourceLines,
        CancellationToken cancellationToken = default)
    {
        if (sourceLines is null || sourceLines.Length == 0 || stoppedLine <= 0)
            return [];

        long capturedGen;
        lock (stateLock)
        {
            if (IsEndedStateLocked() || !isPaused || activePauseGeneration <= 0)
                return [];
            capturedGen = activePauseGeneration;
        }

        IReadOnlyList<DapScope> scopes;
        try
        {
            scopes = await client.ScopesAsync(frameId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DapRequestException or TimeoutException or DapDisconnectedException or ObjectDisposedException)
        {
            return [];
        }

        if (IsGenerationStale(capturedGen) || scopes.Count == 0)
            return [];

        var valueByName = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < scopes.Count; i++)
        {
            var scope = scopes[i];
            if (scope.Expensive || scope.VariablesReference <= 0 || !IsInlineValueScope(scope))
                continue;

            IReadOnlyList<DapVariable> vars;
            try
            {
                vars = await client.VariablesAsync(scope.VariablesReference, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is DapRequestException or TimeoutException or DapDisconnectedException or ObjectDisposedException)
            {
                continue;
            }

            if (IsGenerationStale(capturedGen))
                return [];

            int limit = Math.Min(vars.Count, MaxInlineValueVariablesPerScope);
            for (int j = 0; j < limit; j++)
            {
                var v = vars[j];
                if (!IsValidInlineVariableName(v.Name) || IsNoiseInlineVariable(v))
                    continue;

                var compact = FormatCompactInlineValue(v.Value);
                if (compact.Length == 0)
                    continue;

                valueByName.TryAdd(v.Name, compact);
            }
        }

        if (valueByName.Count == 0 || IsGenerationStale(capturedGen))
            return [];

        int startLine = Math.Max(1, stoppedLine - InlineValueLookbackLines);
        int endLine = Math.Min(stoppedLine, sourceLines.Length);
        if (startLine > endLine)
            return [];

        bool hashComments = UsesHashLineComments(sourcePath);
        var entries = new List<DebugInlineValueEntry>();
        var lineIdentifiers = new List<string>();
        HashSet<string> seenOnLine = [with(StringComparer.Ordinal)];

        for (int lineNumber = startLine; lineNumber <= endLine; lineNumber++)
        {
            var lineText = sourceLines[lineNumber - 1];
            if (string.IsNullOrWhiteSpace(lineText))
                continue;

            lineIdentifiers.Clear();
            seenOnLine.Clear();
            ExtractLineIdentifiers(lineText, hashComments, lineIdentifiers);

            if (lineIdentifiers.Count == 0)
                continue;

            var sb = new StringBuilder();
            for (int k = 0; k < lineIdentifiers.Count; k++)
            {
                var ident = lineIdentifiers[k];
                if (!valueByName.TryGetValue(ident, out var val) || !seenOnLine.Add(ident))
                    continue;

                if (sb.Length > 0)
                    sb.Append(", ");
                sb.Append(ident);
                sb.Append(" = ");
                sb.Append(val);
            }

            if (sb.Length == 0)
                continue;

            var formatted = sb.Length <= MaxInlineValueTextLength
                ? sb.ToString()
                : string.Concat(sb.ToString(0, MaxInlineValueTextLength - 3), "...");

            entries.Add(new DebugInlineValueEntry(lineNumber, formatted));
        }

        return IsGenerationStale(capturedGen) ? [] : entries;
    }

    private IReadOnlyList<string> FilterSupportedExceptionFilters(IReadOnlyList<string> requested)
    {
        if (requested.Count == 0)
            return requested;

        var advertised = Capabilities.ExceptionBreakpointFilters;
        if (advertised.Count == 0)
            return requested;

        HashSet<string> supported = [with(StringComparer.Ordinal)];
        for (int i = 0; i < advertised.Count; i++)
        {
            var id = advertised[i].Filter;
            if (!string.IsNullOrWhiteSpace(id))
                supported.Add(id);
        }

        if (supported.Count == 0)
            return requested;

        List<string>? filtered = null;
        for (int i = 0; i < requested.Count; i++)
        {
            if (supported.Contains(requested[i]))
            {
                filtered ??= new List<string>(requested.Count);
                filtered.Add(requested[i]);
            }
        }

        return filtered is { Count: > 0 } ? filtered : [];
    }

    private static IReadOnlyList<string> MergeInitialExceptionFilters(
        IReadOnlyList<string>? optionFilters,
        IReadOnlyList<string> storeFilters)
    {
        if ((optionFilters is null || optionFilters.Count == 0) && storeFilters.Count == 0)
            return [];

        var merged = new List<string>();
        HashSet<string> seen = [with(StringComparer.Ordinal)];
        if (optionFilters is not null)
        {
            for (int i = 0; i < optionFilters.Count; i++)
            {
                var f = optionFilters[i]?.Trim();
                if (!string.IsNullOrEmpty(f) && seen.Add(f))
                    merged.Add(f);
            }
        }
        for (int i = 0; i < storeFilters.Count; i++)
        {
            var f = storeFilters[i]?.Trim();
            if (!string.IsNullOrEmpty(f) && seen.Add(f))
                merged.Add(f);
        }
        return merged;
    }

    internal static bool IsSafeHoverExpression(string? expression)
    {
        if (string.IsNullOrWhiteSpace(expression))
            return false;

        var trimmed = expression.Trim();
        if (trimmed.Length == 0 || trimmed.Length > 512)
            return false;

        if (trimmed.IndexOfAny(['\0', '\r', '\n', ';']) >= 0)
            return false;

        if (trimmed.StartsWith("del ", StringComparison.Ordinal) ||
            trimmed.StartsWith("import ", StringComparison.Ordinal) ||
            trimmed.StartsWith("raise ", StringComparison.Ordinal) ||
            trimmed.StartsWith("return ", StringComparison.Ordinal) ||
            trimmed.StartsWith("exec ", StringComparison.Ordinal) ||
            trimmed.StartsWith("delete ", StringComparison.Ordinal))
        {
            return false;
        }

        char quote = '\0';
        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (quote != '\0')
            {
                if (c == '\\' && i + 1 < trimmed.Length)
                {
                    i++;
                    continue;
                }
                if (c == quote)
                    quote = '\0';
                continue;
            }

            if (c is '\'' or '"')
            {
                quote = c;
                continue;
            }

            if (c == '=' )
            {
                char prev = i > 0 ? trimmed[i - 1] : '\0';
                char next = i + 1 < trimmed.Length ? trimmed[i + 1] : '\0';
                if (next == '=')
                {
                    i++; // allow == or ===
                    continue;
                }
                if (next == '>')
                {
                    i++; // allow lambda =>
                    continue;
                }
                if (prev is '!' or '<' or '>' or '=')
                    continue; // allow !=, <=, >=, ===
                // Standalone '=' or compound assignment (+=, -=, :=, etc.) is rejected.
                return false;
            }

            if ((c == '+' && i + 1 < trimmed.Length && trimmed[i + 1] == '+') ||
                (c == '-' && i + 1 < trimmed.Length && trimmed[i + 1] == '-'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsInlineValueScope(DapScope scope)
    {
        if (!string.IsNullOrWhiteSpace(scope.PresentationHint))
        {
            if (string.Equals(scope.PresentationHint, "locals", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(scope.PresentationHint, "arguments", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (string.Equals(scope.PresentationHint, "registers", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(scope.PresentationHint, "globals", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        var name = scope.Name.Trim();
        if (name.Length == 0)
            return false;

        if (name.Contains("global", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("register", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("special", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("function", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("class", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return name.Contains("local", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("argument", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("args", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("param", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsValidInlineVariableName(string name)
    {
        if (string.IsNullOrEmpty(name))
            return false;
        if (name.Length >= 4 && name.StartsWith("__", StringComparison.Ordinal) && name.EndsWith("__", StringComparison.Ordinal))
            return false;

        char first = name[0];
        if (!(char.IsLetter(first) || first == '_'))
            return false;

        for (int i = 1; i < name.Length; i++)
        {
            char c = name[i];
            if (!(char.IsLetterOrDigit(c) || c == '_'))
                return false;
        }

        return true;
    }

    private static bool IsNoiseInlineVariable(DapVariable variable)
    {
        if (!string.IsNullOrEmpty(variable.Type))
        {
            if (string.Equals(variable.Type, "module", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(variable.Type, "function", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(variable.Type, "builtin_function_or_method", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(variable.Type, "type", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(variable.Type, "method", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        var value = variable.Value;
        return value.StartsWith("<module ", StringComparison.Ordinal) ||
               value.StartsWith("<function ", StringComparison.Ordinal) ||
               value.StartsWith("<class ", StringComparison.Ordinal) ||
               value.StartsWith("<built-in ", StringComparison.Ordinal) ||
               value.StartsWith("<bound method ", StringComparison.Ordinal);
    }

    private static string FormatCompactInlineValue(string rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
            return string.Empty;

        var sb = new StringBuilder(Math.Min(rawValue.Length, MaxInlineValueTextLength));
        bool lastWasSpace = false;
        for (int i = 0; i < rawValue.Length; i++)
        {
            char c = rawValue[i];
            if (c is '\r' or '\n' or '\t')
                c = ' ';

            if (c == ' ')
            {
                if (sb.Length == 0 || lastWasSpace)
                    continue;
                lastWasSpace = true;
                sb.Append(' ');
            }
            else
            {
                lastWasSpace = false;
                sb.Append(c);
            }

            if (sb.Length >= MaxInlineValueTextLength)
                break;
        }

        var compact = sb.ToString().Trim();
        const int maxSingleValueLength = 48;
        if (compact.Length > maxSingleValueLength)
            compact = string.Concat(compact.AsSpan(0, maxSingleValueLength - 3), "...");

        return compact;
    }

    private static bool UsesHashLineComments(string? sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            return false;
        var ext = Path.GetExtension(sourcePath);
        return ext.Equals(".py", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".pyw", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".sh", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".rb", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".pl", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".r", StringComparison.OrdinalIgnoreCase);
    }

    private static void ExtractLineIdentifiers(string line, bool hashComments, List<string> results)
    {
        int i = 0;
        int len = line.Length;
        char quote = '\0';
        bool inInterpolatedString = false;
        int interpolationBraceDepth = 0;

        while (i < len)
        {
            char c = line[i];

            if (quote != '\0' && interpolationBraceDepth == 0)
            {
                if (c == '\\' && i + 1 < len)
                {
                    i += 2;
                    continue;
                }
                if (inInterpolatedString && c == '{')
                {
                    if (i + 1 < len && line[i + 1] == '{')
                    {
                        i += 2;
                        continue;
                    }
                    interpolationBraceDepth = 1;
                    i++;
                    continue;
                }
                if (c == quote)
                {
                    quote = '\0';
                    inInterpolatedString = false;
                }
                i++;
                continue;
            }

            if (interpolationBraceDepth > 0)
            {
                if (c == '{')
                {
                    interpolationBraceDepth++;
                    i++;
                    continue;
                }
                if (c == '}')
                {
                    interpolationBraceDepth--;
                    i++;
                    continue;
                }
            }

            if (interpolationBraceDepth == 0)
            {
                if (hashComments && c == '#')
                    break;
                if (!hashComments && c == '/' && i + 1 < len && line[i + 1] == '/')
                    break;
            }

            if (c is '"' or '\'')
            {
                if (interpolationBraceDepth == 0)
                {
                    quote = c;
                    char prev = i > 0 ? line[i - 1] : '\0';
                    inInterpolatedString = prev is 'f' or 'F' or '$';
                }
                i++;
                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                int start = i;
                i++;
                while (i < len && (char.IsLetterOrDigit(line[i]) || line[i] == '_'))
                    i++;

                // Avoid false positives on member accesses like `obj.x` or `ptr->x`.
                bool isMemberAccess = start > 0 && (
                    line[start - 1] == '.' ||
                    (start >= 2 && line[start - 2] == '-' && line[start - 1] == '>'));

                // Skip string prefix markers like `f"..."` or `r"..."`.
                bool isStringPrefix = i < len && (line[i] == '"' || line[i] == '\'') && i - start <= 2;

                if (!isMemberAccess && !isStringPrefix)
                    results.Add(line.Substring(start, i - start));
                continue;
            }

            i++;
        }
    }

    public bool SelectActiveFrame(int frameId)
    {
        lock (stateLock)
        {
            if (!isPaused)
                return false;
            for (int i = 0; i < activeStackFrames.Count; i++)
            {
                if (activeStackFrames[i].Id == frameId)
                {
                    activeFrameId = frameId;
                    activeScopes = [];
                    return true;
                }
            }
            return false;
        }
    }

    public async Task<DapContinueResult> ContinueAsync(
        int? threadId = null,
        bool singleThread = false,
        CancellationToken cancellationToken = default)
    {
        int effectiveThread = ResolveTargetThreadId(threadId);
        long beforeGen = ActivePauseGeneration;
        var result = await client.ContinueAsync(effectiveThread, singleThread, cancellationToken).ConfigureAwait(false);
        ClearPauseIfUnchangedGeneration(beforeGen);
        return result;
    }

    public async Task NextAsync(
        int? threadId = null,
        string? granularity = null,
        bool singleThread = false,
        CancellationToken cancellationToken = default)
    {
        int effectiveThread = ResolveTargetThreadId(threadId);
        long beforeGen = ActivePauseGeneration;
        await client.NextAsync(effectiveThread, granularity, singleThread, cancellationToken).ConfigureAwait(false);
        ClearPauseIfUnchangedGeneration(beforeGen);
    }

    public async Task StepInAsync(
        int? threadId = null,
        int? targetId = null,
        string? granularity = null,
        bool singleThread = false,
        CancellationToken cancellationToken = default)
    {
        int effectiveThread = ResolveTargetThreadId(threadId);
        long beforeGen = ActivePauseGeneration;
        await client.StepInAsync(effectiveThread, targetId, granularity, singleThread, cancellationToken).ConfigureAwait(false);
        ClearPauseIfUnchangedGeneration(beforeGen);
    }

    public async Task StepOutAsync(
        int? threadId = null,
        string? granularity = null,
        bool singleThread = false,
        CancellationToken cancellationToken = default)
    {
        int effectiveThread = ResolveTargetThreadId(threadId);
        long beforeGen = ActivePauseGeneration;
        await client.StepOutAsync(effectiveThread, granularity, singleThread, cancellationToken).ConfigureAwait(false);
        ClearPauseIfUnchangedGeneration(beforeGen);
    }

    public Task PauseAsync(int? threadId = null, CancellationToken cancellationToken = default)
    {
        int effectiveThread = ResolveTargetThreadId(threadId);
        return client.PauseAsync(effectiveThread, cancellationToken);
    }

    /// <summary>
    /// Waits until the session reaches a <c>stopped</c> event with <see cref="PauseGeneration"/> strictly greater than
    /// <paramref name="afterPauseGeneration"/>, or faults cleanly if the session terminates/disconnects first.
    /// </summary>
    public async Task<DapStoppedEvent> WaitForStoppedAsync(
        long afterPauseGeneration = 0,
        CancellationToken cancellationToken = default)
    {
        TaskCompletionSource<DapStoppedEvent> waiter;
        lock (stateLock)
        {
            if (isPaused && currentStoppedEvent is not null && pauseGeneration > afterPauseGeneration)
                return currentStoppedEvent;

            if (IsEndedStateLocked())
            {
                throw new DapDisconnectedException(
                    $"Debug session '{Id}' ended in state '{state}' before stopping.");
            }

            waiter = new TaskCompletionSource<DapStoppedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            stoppedWaiters.Add((afterPauseGeneration, waiter));
        }

        using var reg = cancellationToken.Register(() =>
        {
            lock (stateLock)
            {
                for (int i = stoppedWaiters.Count - 1; i >= 0; i--)
                {
                    if (ReferenceEquals(stoppedWaiters[i].Tcs, waiter))
                    {
                        stoppedWaiters.RemoveAt(i);
                        break;
                    }
                }
            }
            waiter.TrySetCanceled(cancellationToken);
        });

        return await waiter.Task.ConfigureAwait(false);
    }

    public Task WaitForCompletionAsync(CancellationToken cancellationToken = default) =>
        completionTcs.Task.WaitAsync(cancellationToken);

    public async Task SyncFileBreakpointsAsync(string filePathOrUri, CancellationToken cancellationToken = default)
    {
        var normalized = BreakpointStore.NormalizeSourceKey(filePathOrUri);
        await SendFileBreakpointsCoreAsync(normalized, cancellationToken).ConfigureAwait(false);
    }

    public Task WaitForPendingBreakpointSyncAsync(CancellationToken cancellationToken = default)
    {
        Task waitTask;
        lock (stateLock)
        {
            if (pendingBreakpointSyncCount == 0)
                return Task.CompletedTask;
            pendingBreakpointSyncIdleTcs ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            waitTask = pendingBreakpointSyncIdleTcs.Task;
        }
        return waitTask.WaitAsync(cancellationToken);
    }

    internal void EnqueueLiveBreakpointSync(IReadOnlyList<string> affectedFiles)
    {
        if (affectedFiles.Count == 0)
            return;

        lock (stateLock)
        {
            if (!isInitialized || IsEndedStateLocked())
                return;
            pendingBreakpointSyncCount++;
        }

        var filesCopy = affectedFiles.ToArray();
        _ = Task.Run(async () =>
        {
            try
            {
                for (int i = 0; i < filesCopy.Length; i++)
                {
                    if (IsEndedOrDisconnected())
                        break;
                    await SendFileBreakpointsCoreAsync(filesCopy[i], CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                diagnostics.RecordException("debug.dap", "live_breakpoint_sync_failed", ex, scopeId: Id.Value);
            }
            finally
            {
                TaskCompletionSource<bool>? toComplete = null;
                lock (stateLock)
                {
                    pendingBreakpointSyncCount = Math.Max(0, pendingBreakpointSyncCount - 1);
                    if (pendingBreakpointSyncCount == 0 && pendingBreakpointSyncIdleTcs is not null)
                    {
                        toComplete = pendingBreakpointSyncIdleTcs;
                        pendingBreakpointSyncIdleTcs = null;
                    }
                }
                toComplete?.TrySetResult(true);
            }
        });
    }

    internal void EnqueueLiveExceptionBreakpointSync(IReadOnlyList<string> filters)
    {
        lock (stateLock)
        {
            if (!isInitialized || IsEndedStateLocked())
                return;
            pendingBreakpointSyncCount++;
        }

        var filtersCopy = filters.ToArray();
        _ = Task.Run(async () =>
        {
            try
            {
                if (Volatile.Read(ref breakpointSyncLockDisposed) != 0 || IsEndedOrDisconnected())
                    return;

                await breakpointSyncLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    if (!IsEndedOrDisconnected())
                    {
                        var supportedFilters = FilterSupportedExceptionFilters(filtersCopy);
                        await client.SetExceptionBreakpointsAsync(supportedFilters, CancellationToken.None).ConfigureAwait(false);
                    }
                }
                finally
                {
                    if (Volatile.Read(ref breakpointSyncLockDisposed) == 0)
                    {
                        try { breakpointSyncLock.Release(); }
                        catch (ObjectDisposedException) { }
                    }
                }
            }
            catch (ObjectDisposedException) when (Volatile.Read(ref breakpointSyncLockDisposed) != 0 || IsEndedOrDisconnected())
            {
            }
            catch (Exception ex)
            {
                diagnostics.RecordException("debug.dap", "live_exception_breakpoint_sync_failed", ex, scopeId: Id.Value);
            }
            finally
            {
                TaskCompletionSource<bool>? toComplete = null;
                lock (stateLock)
                {
                    pendingBreakpointSyncCount = Math.Max(0, pendingBreakpointSyncCount - 1);
                    if (pendingBreakpointSyncCount == 0 && pendingBreakpointSyncIdleTcs is not null)
                    {
                        toComplete = pendingBreakpointSyncIdleTcs;
                        pendingBreakpointSyncIdleTcs = null;
                    }
                }
                toComplete?.TrySetResult(true);
            }
        });
    }

    private async Task SendFileBreakpointsCoreAsync(string normalizedFilePath, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref breakpointSyncLockDisposed) != 0 || IsEndedOrDisconnected())
            return;

        try
        {
            await breakpointSyncLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref breakpointSyncLockDisposed) != 0 || IsEndedOrDisconnected())
        {
            return;
        }

        try
        {
            if (IsEndedOrDisconnected())
                return;

            var enabledBreakpoints = breakpointStore.GetEnabledProtocolBreakpointsForFile(normalizedFilePath);
            var verified = await client.SetBreakpointsAsync(
                normalizedFilePath,
                enabledBreakpoints,
                sourceModified: false,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            lock (stateLock)
            {
                if (enabledBreakpoints.Count > 0)
                    syncedBreakpointFiles.Add(normalizedFilePath);
                else
                    syncedBreakpointFiles.Remove(normalizedFilePath);
            }

            breakpointStore.SetSessionVerification(Id, normalizedFilePath, verified);
        }
        finally
        {
            if (Volatile.Read(ref breakpointSyncLockDisposed) == 0)
            {
                try { breakpointSyncLock.Release(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    /// <summary>
    /// Idempotently stops or detaches the session according to ownership (<c>launch</c> terminates debuggee by default;
    /// <c>attach</c> detaches with <c>terminateDebuggee: false</c> by default), cleans up verification projections,
    /// tears down the adapter process tree cleanly, and executes <c>postDebugTask</c> at most once.
    /// </summary>
    internal Task FinalizeAsync(
        bool sendDisconnect,
        bool? terminateDebuggeeOverride = null,
        bool useTerminateRequest = false,
        DebugSessionState? failureState = null,
        CancellationToken cancellationToken = default)
    {
        Task sharedTask;
        lock (stateLock)
        {
            if (finalizeTask is null)
            {
                finalizeTask = RunFinalizeCoreAsync(
                    sendDisconnect,
                    terminateDebuggeeOverride,
                    useTerminateRequest,
                    failureState);
            }
            sharedTask = finalizeTask;
        }

        return cancellationToken.CanBeCanceled
            ? sharedTask.WaitAsync(cancellationToken)
            : sharedTask;
    }

    private async Task RunFinalizeCoreAsync(
        bool sendDisconnect,
        bool? terminateDebuggeeOverride,
        bool useTerminateRequest,
        DebugSessionState? failureState)
    {
        bool effectiveTerminateDebuggee = terminateDebuggeeOverride ?? DefaultTerminateDebuggee;

        try
        {
            if (sendDisconnect && !client.IsDisconnected)
            {
                if (useTerminateRequest &&
                    effectiveTerminateDebuggee &&
                    Capabilities.SupportsTerminateRequest &&
                    !HasTerminated &&
                    !HasExited)
                {
                    try
                    {
                        await client.TerminateAsync(restart: false, timeout: shutdownTimeout)
                            .ConfigureAwait(false);
                    }
                    catch
                    {
                        // Fall through to disconnect so adapter still shuts down cleanly.
                    }
                }

                if (!client.IsDisconnected)
                {
                    try
                    {
                        await client.DisconnectAsync(
                            terminateDebuggee: effectiveTerminateDebuggee,
                            restart: false,
                            timeout: shutdownTimeout).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Adapter may have already closed stdout/stdin upon exit.
                    }
                }
            }
        }
        finally
        {
            client.EventReceived -= OnClientEventReceived;
            client.Disconnected -= OnClientDisconnected;

            try
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }

            breakpointStore.ClearSessionVerification(Id);

            DebugSessionState? stateNotification = null;
            List<TaskCompletionSource<DapStoppedEvent>> waitersToFail;
            lock (stateLock)
            {
                isDisconnected = true;
                ClearPauseStateLocked();
                variablesByReference.TrimExcess();
                syncedBreakpointFiles.Clear();
                lastAdapterArguments = null;

                if (failureState is { } fs)
                {
                    if (state != fs)
                    {
                        state = fs;
                        stateNotification = fs;
                    }
                }
                else if (state is not (DebugSessionState.Terminated or DebugSessionState.Failed))
                {
                    if (state != DebugSessionState.Disconnected)
                    {
                        state = DebugSessionState.Disconnected;
                        stateNotification = DebugSessionState.Disconnected;
                    }
                }

                waitersToFail = DrainAllStoppedWaitersLocked();
            }

            try
            {
                await WaitForPendingBreakpointSyncAsync().WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            }
            catch
            {
            }

            if (Interlocked.Exchange(ref breakpointSyncLockDisposed, 1) == 0)
            {
                try { breakpointSyncLock.Dispose(); }
                catch { }
            }

            FailStoppedWaiters(waitersToFail, new DapDisconnectedException(
                $"Debug session '{Id}' finalized before stopping."));

            if (stateNotification is { } newState)
                StateChanged?.Invoke(this, newState);

            await TryRunPostDebugTaskOnceAsync().ConfigureAwait(false);

            completionTcs.TrySetResult(true);
        }
    }

    private async Task TryRunPostDebugTaskOnceAsync()
    {
        if (string.IsNullOrWhiteSpace(Configuration.PostDebugTask) || runPostDebugTaskAsync is null)
            return;

        if (Interlocked.Exchange(ref postDebugTaskStarted, 1) != 0)
            return;

        try
        {
            await runPostDebugTaskAsync(Configuration.PostDebugTask, CancellationToken.None)
                .ConfigureAwait(false);
            lock (stateLock)
                postDebugTaskExecuted = true;
        }
        catch (Exception ex)
        {
            diagnostics.RecordException("debug.dap", "post_debug_task_failed", ex, scopeId: Id.Value);
        }
    }

    private void OnClientEventReceived(DapEventEnvelope envelope)
    {
        switch (envelope.Event)
        {
            case "initialized":
                initializedEventTcs.TrySetResult(true);
                break;

            case "capabilities":
                HandleCapabilitiesEvent(envelope.Body);
                break;

            case "stopped":
                HandleStoppedEvent(envelope.Body);
                break;

            case "continued":
                HandleContinuedEvent(envelope.Body);
                break;

            case "output":
                HandleOutputEvent(envelope.Body);
                break;

            case "exited":
                HandleExitedEvent(envelope.Body);
                break;

            case "terminated":
                HandleTerminatedEvent(envelope.Body);
                break;

            case "breakpoint":
                HandleBreakpointEvent(envelope.Body);
                break;
        }
    }

    private void HandleCapabilitiesEvent(JsonElement? body)
    {
        if (body is not { ValueKind: JsonValueKind.Object } obj ||
            !obj.TryGetProperty("capabilities", out var capsProp))
        {
            return;
        }

        DapCapabilities updated;
        lock (stateLock)
        {
            capabilities = capabilities.MergeFromJson(capsProp);
            updated = capabilities;
        }
        CapabilitiesUpdated?.Invoke(this, updated);
    }

    private void HandleStoppedEvent(JsonElement? body)
    {
        DapStoppedEvent stopped;
        List<TaskCompletionSource<DapStoppedEvent>> matchedWaiters = [];

        lock (stateLock)
        {
            if (IsEndedStateLocked())
                return;

            pauseGeneration++;
            activePauseGeneration = pauseGeneration;
            isPaused = true;
            state = DebugSessionState.Stopped;
            activeStackFrames = [];
            activeScopes = [];
            variablesByReference.Clear();
            activeFrameId = null;

            stopped = DapJsonHelpers.ParseStoppedEvent(body, pauseGeneration);
            currentStoppedEvent = stopped;
            activeThreadId = stopped.ThreadId ?? activeThreadId;

            for (int i = stoppedWaiters.Count - 1; i >= 0; i--)
            {
                if (pauseGeneration > stoppedWaiters[i].AfterGeneration)
                {
                    matchedWaiters.Add(stoppedWaiters[i].Tcs);
                    stoppedWaiters.RemoveAt(i);
                }
            }
        }

        for (int i = 0; i < matchedWaiters.Count; i++)
            matchedWaiters[i].TrySetResult(stopped);

        StateChanged?.Invoke(this, DebugSessionState.Stopped);
        Stopped?.Invoke(this, stopped);
    }

    private void HandleContinuedEvent(JsonElement? body)
    {
        var continued = DapJsonHelpers.ParseContinuedEvent(body);
        bool stateChanged = false;

        lock (stateLock)
        {
            if (IsEndedStateLocked())
                return;

            ClearPauseStateLocked();
            if (state != DebugSessionState.Running)
            {
                state = DebugSessionState.Running;
                stateChanged = true;
            }
        }

        if (stateChanged)
            StateChanged?.Invoke(this, DebugSessionState.Running);
        Continued?.Invoke(this, continued);
    }

    private void HandleOutputEvent(JsonElement? body)
    {
        var output = DapJsonHelpers.ParseOutputEvent(body);
        lock (stateLock)
        {
            if (outputLog.Count >= MaxOutputLogEntries)
                outputLog.Dequeue();
            outputLog.Enqueue(output);
        }
        OutputReceived?.Invoke(this, output);
    }

    private void HandleExitedEvent(JsonElement? body)
    {
        var exited = DapJsonHelpers.ParseExitedEvent(body);
        bool stateChanged = false;

        lock (stateLock)
        {
            hasExited = true;
            exitCode = exited.ExitCode;
            ClearPauseStateLocked();

            if (state is not (DebugSessionState.Terminated or DebugSessionState.Disconnected or DebugSessionState.Failed))
            {
                state = DebugSessionState.Exited;
                stateChanged = true;
            }
        }

        if (stateChanged)
            StateChanged?.Invoke(this, DebugSessionState.Exited);
        Exited?.Invoke(this, exited);
    }

    private void HandleTerminatedEvent(JsonElement? body)
    {
        var terminated = DapJsonHelpers.ParseTerminatedEvent(body);
        bool stateChanged = false;
        List<TaskCompletionSource<DapStoppedEvent>> waitersToFail;

        lock (stateLock)
        {
            hasTerminated = true;
            restartRequested = terminated.Restart;
            ClearPauseStateLocked();

            if (state is not (DebugSessionState.Disconnected or DebugSessionState.Failed))
            {
                if (state != DebugSessionState.Terminated)
                {
                    state = DebugSessionState.Terminated;
                    stateChanged = true;
                }
            }

            waitersToFail = DrainAllStoppedWaitersLocked();
        }

        FailStoppedWaiters(waitersToFail, new DapDisconnectedException(
            $"Debug session '{Id}' terminated before stopping."));

        if (stateChanged)
            StateChanged?.Invoke(this, DebugSessionState.Terminated);
        Terminated?.Invoke(this, terminated);

        // Finalize off the event dispatcher thread so client.DisposeAsync() never self-awaits.
        bool terminateFlag = HasExited ? false : DefaultTerminateDebuggee;
        _ = Task.Run(() => FinalizeAsync(sendDisconnect: true, terminateDebuggeeOverride: terminateFlag));
    }

    private void HandleBreakpointEvent(JsonElement? body)
    {
        var bpEvent = DapJsonHelpers.ParseBreakpointEvent(body);
        if (bpEvent is not null)
            breakpointStore.UpdateSessionBreakpointEvent(Id, bpEvent);
    }

    private void OnClientDisconnected(Exception? error)
    {
        bool stateChanged = false;
        List<TaskCompletionSource<DapStoppedEvent>> waitersToFail;

        lock (stateLock)
        {
            isDisconnected = true;
            ClearPauseStateLocked();

            if (state is not (DebugSessionState.Terminated or DebugSessionState.Failed))
            {
                if (state != DebugSessionState.Disconnected)
                {
                    state = DebugSessionState.Disconnected;
                    stateChanged = true;
                }
            }

            waitersToFail = DrainAllStoppedWaitersLocked();
        }

        FailStoppedWaiters(waitersToFail, new DapDisconnectedException(
            $"Debug adapter for session '{Id}' disconnected.", error));

        if (stateChanged)
            StateChanged?.Invoke(this, DebugSessionState.Disconnected);
        Disconnected?.Invoke(this, error);

        // Idempotent cleanup off the event dispatcher thread.
        _ = Task.Run(() => FinalizeAsync(sendDisconnect: false));
    }

    private bool TryCapturePauseGeneration(
        long? expectedPauseGeneration,
        bool requirePaused,
        out long capturedGen,
        out bool isPauseBound)
    {
        lock (stateLock)
        {
            if (IsEndedStateLocked())
            {
                capturedGen = expectedPauseGeneration ?? 0;
                isPauseBound = true;
                return false;
            }

            if (expectedPauseGeneration is { } explicitGen)
            {
                capturedGen = explicitGen;
                isPauseBound = true;
                return explicitGen > 0 && isPaused && activePauseGeneration == explicitGen;
            }

            if (isPaused && activePauseGeneration > 0)
            {
                capturedGen = activePauseGeneration;
                isPauseBound = true;
                return true;
            }

            if (requirePaused)
            {
                capturedGen = 0;
                isPauseBound = true;
                return false;
            }

            capturedGen = 0;
            isPauseBound = false;
            return true;
        }
    }

    private bool IsGenerationStale(long capturedGen)
    {
        lock (stateLock)
            return !isPaused || activePauseGeneration != capturedGen;
    }

    private void RecordStaleDiscard()
    {
        lock (stateLock)
            staleResultsDiscardedCount++;
    }

    private int ResolveTargetThreadId(int? explicitThreadId)
    {
        if (explicitThreadId is { } tid)
            return tid;

        lock (stateLock)
        {
            if (activeThreadId is { } active)
                return active;
            if (threads.Count > 0)
                return threads[0].Id;
        }

        return 1;
    }

    private void ClearPauseIfUnchangedGeneration(long beforeGen)
    {
        if (beforeGen <= 0)
            return;

        bool stateChanged = false;
        lock (stateLock)
        {
            if (isPaused && activePauseGeneration == beforeGen && !IsEndedStateLocked())
            {
                ClearPauseStateLocked();
                state = DebugSessionState.Running;
                stateChanged = true;
            }
        }

        if (stateChanged)
            StateChanged?.Invoke(this, DebugSessionState.Running);
    }

    private void ClearPauseStateLocked()
    {
        isPaused = false;
        activePauseGeneration = 0;
        currentStoppedEvent = null;
        activeFrameId = null;
        activeStackFrames = [];
        activeScopes = [];
        variablesByReference.Clear();
    }

    private bool IsEndedStateLocked() =>
        state is DebugSessionState.Terminated or DebugSessionState.Disconnected or DebugSessionState.Failed;

    private bool IsEndedOrDisconnected()
    {
        lock (stateLock)
            return isDisconnected || IsEndedStateLocked();
    }

    private List<TaskCompletionSource<DapStoppedEvent>> DrainAllStoppedWaitersLocked()
    {
        if (stoppedWaiters.Count == 0)
            return [];
        var copy = new List<TaskCompletionSource<DapStoppedEvent>>(stoppedWaiters.Count);
        for (int i = 0; i < stoppedWaiters.Count; i++)
            copy.Add(stoppedWaiters[i].Tcs);
        stoppedWaiters.Clear();
        return copy;
    }

    private static void FailStoppedWaiters(
        List<TaskCompletionSource<DapStoppedEvent>> waiters,
        Exception exception)
    {
        for (int i = 0; i < waiters.Count; i++)
            waiters[i].TrySetException(exception);
    }
}

/// <summary>
/// Orchestrates DAP debug sessions across the 5-stage contract (Prepare -> Initialize -> Pause -> Run -> End):
/// enforces workspace trust and adapter/environment security, gates on <c>preLaunchTask</c>, implements non-blocking
/// DAP <c>initialize</c> + <c>launch/attach</c> + <c>initialized</c> + <c>setBreakpoints</c> + <c>configurationDone</c>,
/// synchronizes live <see cref="BreakpointStore"/> edits to active sessions, and cleanly manages session teardown.
/// </summary>
public sealed class DebugSessionManager : IAsyncDisposable
{
    internal const int MaxRetainedTerminatedSessions = 4;

    private readonly Lock gate = new();
    private readonly BreakpointStore breakpointStore;
    private readonly IDapTransport transport;
    private readonly IDiagnosticSink diagnostics;
    private readonly Dictionary<DebugSessionId, DebugSession> sessions = new();
    private readonly Dictionary<DebugSessionId, DebugSessionStartOptions> startOptionsBySession = new();
    private readonly Queue<DebugSessionId> terminatedSessionOrder = new();
    private readonly HashSet<DebugSessionId> recordedTerminatedSessions = new();
    private DebugSessionId? lastSessionId;
    private int disposed;

    public DebugSessionManager(
        BreakpointStore breakpointStore,
        IDapTransport? transport = null,
        IDiagnosticSink? diagnostics = null)
    {
        this.breakpointStore = breakpointStore ?? throw new ArgumentNullException(nameof(breakpointStore));
        this.diagnostics = diagnostics ?? NullDiagnosticSink.Instance;
        this.transport = transport ?? new StdioProcessDapTransport(diagnostics: this.diagnostics);

        this.breakpointStore.BreakpointsChanged += OnBreakpointStoreChanged;
        this.breakpointStore.ExceptionFiltersChanged += OnExceptionFiltersChanged;
    }

    public BreakpointStore Breakpoints => breakpointStore;

    public event Action<DebugSession>? SessionStarted;
    public event Action<DebugSession>? SessionEnded;

    public DebugSession? GetSession(DebugSessionId sessionId)
    {
        lock (gate)
            return sessions.TryGetValue(sessionId, out var session) ? session : null;
    }

    public IReadOnlyList<DebugSession> GetSessions()
    {
        lock (gate)
            return [.. sessions.Values];
    }

    public async Task<DebugSession> StartSessionAsync(
        DebugSessionStartOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (Volatile.Read(ref disposed) != 0)
            throw new ObjectDisposedException(nameof(DebugSessionManager));

        // Stage 1: Prepare — fail-closed workspace trust, configuration validation, security checks, dirty save, preLaunchTask.
        DapSecurityPolicy.ValidateWorkspaceTrust(options.IsWorkspaceTrusted);

        var config = options.Configuration
            ?? throw new DebugSessionStartException(
                DebugSessionStartFailureReason.InvalidConfiguration,
                "Launch configuration must not be null.");

        if (!config.IsLaunch && !config.IsAttach)
        {
            throw new DebugSessionStartException(
                DebugSessionStartFailureReason.InvalidConfiguration,
                $"Invalid debug request '{config.Request}'. Expected 'launch' or 'attach'.");
        }

        var workspaceRoots = ResolveWorkspaceRoots(options);
        var workingDirectory = ResolveWorkingDirectory(options);

        DapAdapterDescriptor resolvedAdapter;
        LaunchConfiguration effectiveConfig = config;
        if (options.Adapter is not null)
        {
            resolvedAdapter = options.Adapter;
            if (IsCoreClrAdapterType(config.Type) || IsCoreClrAdapterType(resolvedAdapter.AdapterType))
                effectiveConfig = NormalizeCoreClrConfiguration(config, workingDirectory);
        }
        else
        {
            var resolution = TryResolveAdapter(config, workingDirectory);
            if (!resolution.Succeeded || resolution.Adapter is null)
            {
                throw new DebugSessionStartException(
                    DebugSessionStartFailureReason.AdapterLaunchFailed,
                    resolution.ErrorMessage ?? $"Unable to resolve a debug adapter for configuration type '{config.Type}'.");
            }

            resolvedAdapter = resolution.Adapter;
            effectiveConfig = resolution.NormalizedConfiguration ?? config;
        }

        DapSecurityPolicy.ValidateAdapterDescriptor(resolvedAdapter, workspaceRoots);
        DapSecurityPolicy.ValidateEnvironment(effectiveConfig.Env);

        var effectiveOptions = options with
        {
            Configuration = effectiveConfig,
            Adapter = resolvedAdapter,
        };

        if (effectiveOptions.SaveDirtyDocumentsAsync is { } saveDirty)
        {
            bool saved = await saveDirty(cancellationToken).ConfigureAwait(false);
            if (!saved)
            {
                diagnostics.RecordEvent("debug.dap", "dirty_documents_declined", DiagnosticSeverity.Info);
                throw new DebugSessionStartException(
                    DebugSessionStartFailureReason.DirtyDocumentsDeclined,
                    "Debug launch aborted because dirty documents were not saved.");
            }
        }

        if (!string.IsNullOrWhiteSpace(effectiveConfig.PreLaunchTask))
        {
            if (effectiveOptions.RunPreLaunchTaskAsync is null)
            {
                diagnostics.RecordEvent("debug.dap", "pre_launch_task_missing_handler", DiagnosticSeverity.Warning);
                throw new DebugSessionStartException(
                    DebugSessionStartFailureReason.PreLaunchTaskMissingHandler,
                    $"Pre-launch task '{effectiveConfig.PreLaunchTask}' cannot execute because no task runner delegate is configured.");
            }

            bool taskSucceeded;
            try
            {
                taskSucceeded = await effectiveOptions.RunPreLaunchTaskAsync(effectiveConfig.PreLaunchTask, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                diagnostics.RecordException("debug.dap", "pre_launch_task_exception", ex);
                throw new DebugSessionStartException(
                    DebugSessionStartFailureReason.PreLaunchTaskFailed,
                    $"Pre-launch task '{effectiveConfig.PreLaunchTask}' threw an exception.",
                    ex);
            }

            if (!taskSucceeded)
            {
                diagnostics.RecordEvent("debug.dap", "pre_launch_task_failed", DiagnosticSeverity.Error);
                throw new DebugSessionStartException(
                    DebugSessionStartFailureReason.PreLaunchTaskFailed,
                    $"Pre-launch task '{effectiveConfig.PreLaunchTask}' failed; debug adapter will not be started.");
            }
        }

        // Start adapter transport only after all Prepare checks and preLaunchTask succeeded.
        DapTransportConnection connection;
        try
        {
            connection = await transport.StartAsync(resolvedAdapter, workingDirectory, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (DebugSecurityException)
        {
            throw;
        }
        catch (Exception ex)
        {
            diagnostics.RecordException("debug.dap", "adapter_start_failed", ex);
            throw new DebugSessionStartException(
                DebugSessionStartFailureReason.AdapterLaunchFailed,
                "Failed to start debug adapter transport.",
                ex);
        }

        var sessionId = DebugSessionId.CreateNew();
        var client = new DapClient(
            connection,
            new DapClientOptions { DefaultRequestTimeout = effectiveOptions.RequestTimeout },
            diagnostics)
        {
            RunInTerminalHandler = effectiveOptions.RunInTerminalHandler,
            ReverseRequestHandler = effectiveOptions.ReverseRequestHandler,
        };

        var session = new DebugSession(
            sessionId,
            effectiveConfig,
            resolvedAdapter,
            client,
            connection,
            breakpointStore,
            diagnostics,
            effectiveOptions.RunPostDebugTaskAsync,
            effectiveOptions.ShutdownTimeout,
            hasRunInTerminalHandler: effectiveOptions.RunInTerminalHandler is not null || effectiveOptions.ReverseRequestHandler is not null,
            restartHandler: ct => RestartSessionAsync(sessionId, ct));

        lock (gate)
        {
            sessions[sessionId] = session;
            startOptionsBySession[sessionId] = effectiveOptions;
            lastSessionId = sessionId;
        }

        // Stage 2: Initialize — initialize -> concurrent launch/attach -> initialized -> setBreakpoints -> configurationDone -> await start.
        try
        {
            await session.InitializeAndStartAsync(effectiveOptions, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            diagnostics.RecordException("debug.dap", "session_initialize_failed", ex, scopeId: sessionId.Value);
            await session.FinalizeAsync(
                sendDisconnect: false,
                failureState: DebugSessionState.Failed).ConfigureAwait(false);
            RecordTerminatedSessionAndPrune(sessionId);
            throw;
        }

        _ = session.CompletionTask.ContinueWith(
            _ =>
            {
                RecordTerminatedSessionAndPrune(session.Id);
                SessionEnded?.Invoke(session);
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        SessionStarted?.Invoke(session);
        return session;
    }

    public async Task StopSessionAsync(
        DebugSessionId sessionId,
        bool? terminateDebuggeeOverride = null,
        bool useTerminateRequest = false,
        CancellationToken cancellationToken = default)
    {
        DebugSession? session;
        lock (gate)
            sessions.TryGetValue(sessionId, out session);

        if (session is null)
            return;

        await session.FinalizeAsync(
            sendDisconnect: true,
            terminateDebuggeeOverride: terminateDebuggeeOverride,
            useTerminateRequest: useTerminateRequest,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        RecordTerminatedSessionAndPrune(sessionId);
    }

    /// <summary>
    /// Restarts the most recently started debug session using native DAP <c>restart</c> when supported
    /// or cleanly stopping and relaunching with the exact same <see cref="LaunchConfiguration"/>.
    /// </summary>
    public Task<DebugSession> RestartSessionAsync(CancellationToken cancellationToken = default)
    {
        DebugSessionId? targetId;
        lock (gate)
            targetId = lastSessionId;

        if (targetId is not { } id)
            throw new InvalidOperationException("No debug session has been started to restart.");

        return RestartSessionAsync(id, cancellationToken);
    }

    /// <summary>
    /// Restarts the specified debug session using native DAP <c>restart</c> when
    /// <see cref="DapCapabilities.SupportsRestartRequest"/> is true, or cleanly stops and relaunches
    /// with the exact same <see cref="LaunchConfiguration"/>.
    /// </summary>
    public async Task<DebugSession> RestartSessionAsync(
        DebugSessionId sessionId,
        CancellationToken cancellationToken = default)
    {
        DebugSession? existing;
        DebugSessionStartOptions? savedOptions;
        lock (gate)
        {
            sessions.TryGetValue(sessionId, out existing);
            startOptionsBySession.TryGetValue(sessionId, out savedOptions);
        }

        if (existing is null || savedOptions is null)
            throw new KeyNotFoundException($"Debug session '{sessionId}' was not found.");

        if (!existing.IsDisconnected &&
            existing.State is DebugSessionState.Running or DebugSessionState.Stopped &&
            existing.Capabilities.SupportsRestartRequest)
        {
            try
            {
                await existing.RestartNativeAsync(cancellationToken).ConfigureAwait(false);
                return existing;
            }
            catch (Exception ex) when (ex is DapRequestException or DapDisconnectedException)
            {
                diagnostics.RecordException("debug.dap", "native_restart_fallback_relaunch", ex, scopeId: sessionId.Value);
            }
        }

        await StopSessionAsync(sessionId, cancellationToken: cancellationToken).ConfigureAwait(false);
        await existing.WaitForCompletionAsync(cancellationToken).ConfigureAwait(false);
        return await StartSessionAsync(savedOptions, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts all configurations listed in a <see cref="LaunchCompoundConfiguration"/>.
    /// Rolls back already-started sessions on failure, and when <see cref="LaunchCompoundConfiguration.StopAll"/>
    /// is true, automatically stops peer sessions when any member ends.
    /// </summary>
    public async Task<IReadOnlyList<DebugSession>> StartCompoundAsync(
        LaunchCompoundConfiguration compound,
        IReadOnlyList<LaunchConfiguration> availableConfigurations,
        Func<LaunchConfiguration, DebugSessionStartOptions> optionsFactory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(compound);
        ArgumentNullException.ThrowIfNull(availableConfigurations);
        ArgumentNullException.ThrowIfNull(optionsFactory);

        var resolvedConfigs = new List<LaunchConfiguration>(compound.Configurations.Count);
        for (int i = 0; i < compound.Configurations.Count; i++)
        {
            var name = compound.Configurations[i];
            LaunchConfiguration? match = null;
            for (int j = 0; j < availableConfigurations.Count; j++)
            {
                if (string.Equals(availableConfigurations[j].Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    match = availableConfigurations[j];
                    break;
                }
            }

            if (match is null)
            {
                throw new DebugSessionStartException(
                    DebugSessionStartFailureReason.InvalidConfiguration,
                    $"Compound '{compound.Name}' references unknown launch configuration '{name}'.");
            }

            resolvedConfigs.Add(match);
        }

        var started = new List<DebugSession>(resolvedConfigs.Count);
        try
        {
            for (int i = 0; i < resolvedConfigs.Count; i++)
            {
                var startOptions = optionsFactory(resolvedConfigs[i]);
                var session = await StartSessionAsync(startOptions, cancellationToken).ConfigureAwait(false);
                started.Add(session);
            }
        }
        catch
        {
            for (int i = started.Count - 1; i >= 0; i--)
            {
                try
                {
                    await StopSessionAsync(started[i].Id).ConfigureAwait(false);
                }
                catch
                {
                }
            }
            throw;
        }

        if (compound.StopAll && started.Count > 1)
        {
            int stopAllTriggered = 0;
            var group = started.ToArray();
            for (int i = 0; i < group.Length; i++)
            {
                var member = group[i];
                _ = member.CompletionTask.ContinueWith(
                    _ =>
                    {
                        if (Interlocked.Exchange(ref stopAllTriggered, 1) != 0)
                            return;

                        for (int k = 0; k < group.Length; k++)
                        {
                            if (group[k].Id != member.Id)
                                _ = StopSessionAsync(group[k].Id);
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }

        return started;
    }

    public Task SyncBreakpointsAsync(
        DebugSessionId sessionId,
        string filePathOrUri,
        CancellationToken cancellationToken = default)
    {
        var session = GetSession(sessionId)
            ?? throw new KeyNotFoundException($"Debug session '{sessionId}' was not found.");
        return session.SyncFileBreakpointsAsync(filePathOrUri, cancellationToken);
    }

    public Task<IReadOnlyList<DapVerifiedBreakpoint>> SetExceptionBreakpointsAsync(
        DebugSessionId sessionId,
        IReadOnlyList<string> filters,
        CancellationToken cancellationToken = default)
    {
        var session = GetSession(sessionId)
            ?? throw new KeyNotFoundException($"Debug session '{sessionId}' was not found.");
        return session.SetExceptionBreakpointsAsync(filters, cancellationToken);
    }

    public Task<DapSetVariableResult> SetVariableAsync(
        DebugSessionId sessionId,
        int variablesReference,
        string name,
        string value,
        CancellationToken cancellationToken = default)
    {
        var session = GetSession(sessionId)
            ?? throw new KeyNotFoundException($"Debug session '{sessionId}' was not found.");
        return session.SetVariableAsync(variablesReference, name, value, cancellationToken);
    }

    public Task<DapEvaluateResult?> EvaluateHoverAsync(
        DebugSessionId sessionId,
        string expression,
        int? frameId = null,
        CancellationToken cancellationToken = default)
    {
        var session = GetSession(sessionId)
            ?? throw new KeyNotFoundException($"Debug session '{sessionId}' was not found.");
        return session.EvaluateHoverAsync(expression, frameId, cancellationToken);
    }

    public Task<IReadOnlyList<DapCompletionItem>> GetCompletionsAsync(
        DebugSessionId sessionId,
        string text,
        int column,
        int? frameId = null,
        CancellationToken cancellationToken = default)
    {
        var session = GetSession(sessionId)
            ?? throw new KeyNotFoundException($"Debug session '{sessionId}' was not found.");
        return session.GetCompletionsAsync(text, column, frameId, cancellationToken);
    }

    public Task<IReadOnlyList<DebugInlineValueEntry>> CollectInlineValuesAsync(
        DebugSessionId sessionId,
        string sourcePath,
        int stoppedLine,
        int frameId,
        string[] sourceLines,
        CancellationToken cancellationToken = default)
    {
        var session = GetSession(sessionId)
            ?? throw new KeyNotFoundException($"Debug session '{sessionId}' was not found.");
        return session.CollectInlineValuesAsync(sourcePath, stoppedLine, frameId, sourceLines, cancellationToken);
    }

    // -------------------------------------------------------------------------
    // Built-In Zero-Config Adapter Resolution (coreclr/netcoredbg, debugpy, pwa-node)
    // -------------------------------------------------------------------------

    public static bool IsCoreClrAdapterType(string? adapterType) =>
        string.Equals(adapterType, "coreclr", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(adapterType, "awa-coreclr", StringComparison.OrdinalIgnoreCase);

    public static bool IsPythonAdapterType(string? adapterType) =>
        string.Equals(adapterType, "python", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(adapterType, "debugpy", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(adapterType, "awa-debugpy", StringComparison.OrdinalIgnoreCase);

    public static bool IsNodeAdapterType(string? adapterType) =>
        string.Equals(adapterType, "pwa-node", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(adapterType, "node", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(adapterType, "node2", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(adapterType, "awa-node", StringComparison.OrdinalIgnoreCase);

    public static bool IsGoDelveAdapterType(string? adapterType) =>
        string.Equals(adapterType, "awa-delve", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(adapterType, "delve", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(adapterType, "go", StringComparison.OrdinalIgnoreCase);

    public static bool IsLldbAdapterType(string? adapterType) =>
        string.Equals(adapterType, "awa-lldb", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(adapterType, "lldb", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(adapterType, "codelldb", StringComparison.OrdinalIgnoreCase);

    public static DapAdapterDescriptor ResolveAdapter(
        LaunchConfiguration configuration,
        string? workspaceRoot = null)
    {
        var resolution = TryResolveAdapter(configuration, workspaceRoot);
        if (!resolution.Succeeded || resolution.Adapter is null)
        {
            throw new DebugSessionStartException(
                DebugSessionStartFailureReason.AdapterLaunchFailed,
                resolution.ErrorMessage ?? $"Unable to resolve debug adapter for '{configuration.Type}'.");
        }
        return resolution.Adapter;
    }

    /// <summary>
    /// Resolves a built-in DAP adapter descriptor for <c>coreclr</c>/<c>awa-coreclr</c> (Samsung <c>netcoredbg</c>),
    /// <c>python</c>/<c>debugpy</c>, <c>pwa-node</c>/<c>node</c>, or explicit <c>adapterCommand</c>.
    /// Accepts injectable <paramref name="fileExistsProbe"/> and <paramref name="environmentVariableLookup"/> for deterministic testing.
    /// </summary>
    public static DapAdapterResolutionResult TryResolveAdapter(
        LaunchConfiguration configuration,
        string? workspaceRoot = null,
        Func<string, bool>? fileExistsProbe = null,
        Func<string, string?>? environmentVariableLookup = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        fileExistsProbe ??= File.Exists;
        environmentVariableLookup ??= Environment.GetEnvironmentVariable;

        var workingDirectory = !string.IsNullOrWhiteSpace(configuration.Cwd)
            ? configuration.Cwd
            : workspaceRoot;

        // 1) Explicit `adapterCommand` in RawArguments.
        if (configuration.RawArguments is { } raw &&
            raw["adapterCommand"] is JsonValue cmdVal &&
            cmdVal.TryGetValue<string>(out var explicitCommand) &&
            !string.IsNullOrWhiteSpace(explicitCommand))
        {
            var args = new List<string>();
            if (raw["adapterArgs"] is JsonArray argArray)
            {
                for (int i = 0; i < argArray.Count; i++)
                {
                    if (argArray[i] is JsonValue av && av.TryGetValue<string>(out var s))
                        args.Add(s);
                }
            }

            Dictionary<string, string>? adapterEnv = null;
            if (raw["adapterEnv"] is JsonObject envObj)
            {
                adapterEnv = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var kv in envObj)
                {
                    if (kv.Value is JsonValue ev && ev.TryGetValue<string>(out var s))
                        adapterEnv[kv.Key] = s;
                }
            }

            return new DapAdapterResolutionResult(
                Succeeded: true,
                Adapter: new DapAdapterDescriptor(
                    AdapterType: configuration.Type,
                    Command: explicitCommand.Trim(),
                    Args: args,
                    Environment: adapterEnv,
                    WorkingDirectory: workingDirectory),
                NormalizedConfiguration: configuration);
        }

        // 2) First-class C# / .NET Core (`coreclr` / `awa-coreclr`) via open-source Samsung `netcoredbg`.
        if (IsCoreClrAdapterType(configuration.Type))
            return ResolveCoreClrNetCoreDbgAdapter(configuration, workingDirectory, fileExistsProbe, environmentVariableLookup);

        // 3) Python / Microsoft `debugpy` (`python` / `debugpy` / `awa-debugpy`).
        if (IsPythonAdapterType(configuration.Type))
        {
            return ResolvePythonDebugpyAdapter(configuration, workingDirectory, fileExistsProbe, environmentVariableLookup);
        }

        // 4) Node.js / `pwa-node` / `node` / `awa-node`.
        if (IsNodeAdapterType(configuration.Type))
        {
            return ResolveNodeAdapter(configuration, workingDirectory, fileExistsProbe, environmentVariableLookup);
        }

        // 5) Go / Delve (`awa-delve` / `delve` / `go` via `dlv dap`).
        if (IsGoDelveAdapterType(configuration.Type))
        {
            return ResolveGoDelveAdapter(configuration, workingDirectory, fileExistsProbe, environmentVariableLookup);
        }

        // 6) Rust & Native / LLDB DAP (`awa-lldb` / `lldb` / `codelldb` via `lldb-dap` / `codelldb`).
        if (IsLldbAdapterType(configuration.Type))
        {
            return ResolveLldbAdapter(configuration, workingDirectory, fileExistsProbe, environmentVariableLookup);
        }

        return new DapAdapterResolutionResult(
            Succeeded: false,
            Adapter: null,
            ErrorMessage: $"Unsupported debug adapter type '{configuration.Type}'. Supported built-in types are 'coreclr'/'awa-coreclr' (netcoredbg), 'debugpy'/'python'/'awa-debugpy', 'pwa-node'/'node'/'awa-node', 'awa-delve'/'go' (dlv dap), 'awa-lldb'/'lldb' (lldb-dap), or specify an explicit 'adapterCommand' in launch.json.");
    }

    /// <summary>
    /// Locates Samsung <c>netcoredbg</c> in priority order:
    /// custom <c>debuggerPath</c> -&gt; <c>PATH</c> -&gt; <c>/usr/local/bin/netcoredbg</c> -&gt;
    /// <c>/opt/homebrew/bin/netcoredbg</c> -&gt; <c>~/.awacode/tools/netcoredbg</c>.
    /// </summary>
    public static string? LocateNetCoreDbg(
        LaunchConfiguration? configuration = null,
        Func<string, bool>? fileExistsProbe = null,
        Func<string, string?>? environmentVariableLookup = null)
    {
        fileExistsProbe ??= File.Exists;
        environmentVariableLookup ??= Environment.GetEnvironmentVariable;

        // 1) Custom `debuggerPath` (or alias `netcoredbgPath`) in launch configuration.
        var customPath = ReadOptionalRawString(configuration, "debuggerPath")
                         ?? ReadOptionalRawString(configuration, "netcoredbgPath");
        if (!string.IsNullOrWhiteSpace(customPath))
        {
            var expandedCustom = ExpandUserHome(customPath.Trim(), environmentVariableLookup);
            if (fileExistsProbe(expandedCustom))
                return expandedCustom;
        }

        string exeName = OperatingSystem.IsWindows() ? "netcoredbg.exe" : "netcoredbg";

        // 2) PATH lookup.
        var pathEnv = environmentVariableLookup("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmedDir = dir.Trim();
                if (trimmedDir.Length == 0)
                    continue;
                var candidate = Path.Combine(trimmedDir, exeName);
                if (fileExistsProbe(candidate))
                    return candidate;
            }
        }

        // 3) Standard Unix / Homebrew locations.
        string[] knownLocations = OperatingSystem.IsWindows()
            ? []
            : ["/usr/local/bin/netcoredbg", "/opt/homebrew/bin/netcoredbg"];
        for (int i = 0; i < knownLocations.Length; i++)
        {
            if (fileExistsProbe(knownLocations[i]))
                return knownLocations[i];
        }

        // 4) AwA.Code managed tools directory (~/.awacode/tools/netcoredbg).
        var homeDir = ResolveUserHome(environmentVariableLookup);
        if (!string.IsNullOrWhiteSpace(homeDir))
        {
            var directToolPath = Path.Combine(homeDir, ".awacode", "tools", exeName);
            if (fileExistsProbe(directToolPath))
                return directToolPath;

            var nestedToolPath = Path.Combine(homeDir, ".awacode", "tools", "netcoredbg", exeName);
            if (fileExistsProbe(nestedToolPath))
                return nestedToolPath;
        }

        return null;
    }

    public static LaunchConfiguration NormalizeCoreClrConfiguration(
        LaunchConfiguration configuration,
        string? workspaceRoot = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var raw = configuration.RawArguments is not null
            ? (JsonObject)configuration.RawArguments.DeepClone()
            : new JsonObject();

        ApplyCoreClrLaunchDefaults(raw, configuration, workspaceRoot);

        string? effectiveCwd = configuration.Cwd;
        if (string.IsNullOrWhiteSpace(effectiveCwd) &&
            raw["cwd"] is JsonValue cwdVal &&
            cwdVal.TryGetValue<string>(out var derivedCwd))
        {
            effectiveCwd = derivedCwd;
        }

        bool stopAtEntry = raw["stopAtEntry"] is JsonValue stopVal &&
                           stopVal.TryGetValue<bool>(out var b) &&
                           b;

        return configuration with
        {
            Type = string.Equals(configuration.Type, "awa-coreclr", StringComparison.OrdinalIgnoreCase)
                ? "coreclr"
                : configuration.Type,
            Cwd = effectiveCwd,
            StopOnEntry = configuration.StopOnEntry || stopAtEntry,
            RawArguments = raw,
        };
    }

    internal static void ApplyCoreClrLaunchDefaults(
        JsonObject adapterArguments,
        LaunchConfiguration configuration,
        string? workspaceRoot)
    {
        if (string.Equals(configuration.Type, "awa-coreclr", StringComparison.OrdinalIgnoreCase))
            adapterArguments["type"] = "coreclr";

        // netcoredbg uses `stopAtEntry` (rather than `stopOnEntry`).
        bool stopAtEntry = configuration.StopOnEntry;
        if (adapterArguments["stopAtEntry"] is JsonValue existingStop &&
            existingStop.TryGetValue<bool>(out var existingStopBool))
        {
            stopAtEntry = existingStopBool;
        }
        adapterArguments["stopAtEntry"] = stopAtEntry;

        if (adapterArguments["justMyCode"] is null)
            adapterArguments["justMyCode"] = true;

        if (adapterArguments["args"] is null)
            adapterArguments["args"] = new JsonArray();

        if (adapterArguments["cwd"] is null)
        {
            string? derivedCwd = !string.IsNullOrWhiteSpace(configuration.Cwd)
                ? configuration.Cwd
                : (!string.IsNullOrWhiteSpace(configuration.Program)
                    ? Path.GetDirectoryName(configuration.Program)
                    : null);
            derivedCwd ??= workspaceRoot;
            if (!string.IsNullOrWhiteSpace(derivedCwd))
                adapterArguments["cwd"] = derivedCwd;
        }
    }

    private static DapAdapterResolutionResult ResolveCoreClrNetCoreDbgAdapter(
        LaunchConfiguration configuration,
        string? workingDirectory,
        Func<string, bool> fileExistsProbe,
        Func<string, string?> environmentVariableLookup)
    {
        var netcoredbgPath = LocateNetCoreDbg(configuration, fileExistsProbe, environmentVariableLookup);
        if (string.IsNullOrWhiteSpace(netcoredbgPath))
        {
            var customPath = ReadOptionalRawString(configuration, "debuggerPath")
                             ?? ReadOptionalRawString(configuration, "netcoredbgPath");
            var customHint = !string.IsNullOrWhiteSpace(customPath)
                ? $" Configured 'debuggerPath' ('{customPath.Trim()}') was not found."
                : string.Empty;

            return new DapAdapterResolutionResult(
                Succeeded: false,
                Adapter: null,
                ErrorMessage:
                    $"C# / .NET debugger 'netcoredbg' is not installed or could not be found.{customHint} " +
                    "Searched: launch.json 'debuggerPath', PATH, /usr/local/bin/netcoredbg, /opt/homebrew/bin/netcoredbg, and ~/.awacode/tools/netcoredbg. " +
                    "Install Samsung netcoredbg (https://github.com/Samsung/netcoredbg/releases) into PATH or ~/.awacode/tools/netcoredbg, " +
                    "or set \"debuggerPath\": \"/absolute/path/to/netcoredbg\" in .vscode/launch.json.");
        }

        var normalizedConfig = NormalizeCoreClrConfiguration(configuration, workingDirectory);
        var adapter = new DapAdapterDescriptor(
            AdapterType: "coreclr",
            Command: netcoredbgPath,
            Args: ["--interpreter=vscode"],
            WorkingDirectory: normalizedConfig.Cwd ?? workingDirectory);

        return new DapAdapterResolutionResult(
            Succeeded: true,
            Adapter: adapter,
            NormalizedConfiguration: normalizedConfig);
    }

    private static DapAdapterResolutionResult ResolvePythonDebugpyAdapter(
        LaunchConfiguration configuration,
        string? workingDirectory,
        Func<string, bool> fileExistsProbe,
        Func<string, string?> environmentVariableLookup)
    {
        string? pythonExe = null;
        var configuredPython = ReadOptionalRawString(configuration, "python")
                               ?? ReadOptionalRawString(configuration, "pythonPath");
        if (!string.IsNullOrWhiteSpace(configuredPython))
        {
            var expanded = ExpandUserHome(configuredPython.Trim(), environmentVariableLookup);
            if (fileExistsProbe(expanded))
                pythonExe = expanded;
        }

        pythonExe ??= LocateExecutable(
            OperatingSystem.IsWindows() ? ["python.exe", "python3.exe"] : ["python3", "python"],
            OperatingSystem.IsWindows() ? [] : ["/usr/local/bin/python3", "/opt/homebrew/bin/python3", "/usr/bin/python3"],
            fileExistsProbe,
            environmentVariableLookup);

        if (string.IsNullOrWhiteSpace(pythonExe))
        {
            return new DapAdapterResolutionResult(
                Succeeded: false,
                Adapter: null,
                ErrorMessage: "Python interpreter ('python3') was not found in PATH or standard locations. Set \"python\" in .vscode/launch.json or install Python 3.");
        }

        var debugpyLibs = DiscoverDebugpyLibsDirectory(environmentVariableLookup);
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PYTHONUTF8"] = "1",
        };
        if (!string.IsNullOrWhiteSpace(debugpyLibs))
        {
            var existingPythonPath = environmentVariableLookup("PYTHONPATH");
            env["PYTHONPATH"] = string.IsNullOrWhiteSpace(existingPythonPath)
                ? debugpyLibs
                : $"{debugpyLibs}{Path.PathSeparator}{existingPythonPath}";
        }

        return new DapAdapterResolutionResult(
            Succeeded: true,
            Adapter: new DapAdapterDescriptor(
                AdapterType: "debugpy",
                Command: pythonExe,
                Args: ["-m", "debugpy.adapter"],
                Environment: env,
                WorkingDirectory: workingDirectory),
            NormalizedConfiguration: configuration);
    }

    private static DapAdapterResolutionResult ResolveNodeAdapter(
        LaunchConfiguration configuration,
        string? workingDirectory,
        Func<string, bool> fileExistsProbe,
        Func<string, string?> environmentVariableLookup)
    {
        string? nodeExe = null;
        var runtimeExe = ReadOptionalRawString(configuration, "runtimeExecutable");
        if (!string.IsNullOrWhiteSpace(runtimeExe) && Path.IsPathFullyQualified(runtimeExe.Trim()))
        {
            var expanded = ExpandUserHome(runtimeExe.Trim(), environmentVariableLookup);
            if (fileExistsProbe(expanded))
                nodeExe = expanded;
        }

        nodeExe ??= LocateExecutable(
            OperatingSystem.IsWindows() ? ["node.exe"] : ["node"],
            OperatingSystem.IsWindows() ? [] : ["/usr/local/bin/node", "/opt/homebrew/bin/node", "/usr/bin/node"],
            fileExistsProbe,
            environmentVariableLookup);

        if (string.IsNullOrWhiteSpace(nodeExe))
        {
            return new DapAdapterResolutionResult(
                Succeeded: false,
                Adapter: null,
                ErrorMessage: "Node.js runtime ('node') was not found in PATH or standard locations. Install Node.js or set \"runtimeExecutable\" in .vscode/launch.json.");
        }

        string? dapServerScript = LocateJsDebugServerScript(configuration, fileExistsProbe, environmentVariableLookup);
        if (string.IsNullOrWhiteSpace(dapServerScript))
        {
            return new DapAdapterResolutionResult(
                Succeeded: false,
                Adapter: null,
                ErrorMessage:
                    "Node.js DAP adapter ('ms-vscode.js-debug' / 'dapDebugServer.js') was not found. " +
                    "Install VS Code's js-debug adapter into ~/.awacode/tools/js-debug/src/dapDebugServer.js, " +
                    "set AWA_JS_DEBUG_SERVER, or specify \"debuggerPath\" in .vscode/launch.json.");
        }

        return new DapAdapterResolutionResult(
            Succeeded: true,
            Adapter: new DapAdapterDescriptor(
                AdapterType: "pwa-node",
                Command: nodeExe,
                Args: [dapServerScript],
                WorkingDirectory: workingDirectory),
            NormalizedConfiguration: configuration);
    }

    private static DapAdapterResolutionResult ResolveGoDelveAdapter(
        LaunchConfiguration configuration,
        string? workingDirectory,
        Func<string, bool> fileExistsProbe,
        Func<string, string?> environmentVariableLookup)
    {
        string? dlvExe = null;
        var configured = ReadOptionalRawString(configuration, "dlvPath")
                         ?? ReadOptionalRawString(configuration, "debuggerPath");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var expanded = ExpandUserHome(configured.Trim(), environmentVariableLookup);
            if (fileExistsProbe(expanded))
                dlvExe = expanded;
        }

        var fallbacks = new List<string>();
        string exeName = OperatingSystem.IsWindows() ? "dlv.exe" : "dlv";
        var goPath = environmentVariableLookup("GOPATH");
        if (!string.IsNullOrWhiteSpace(goPath))
        {
            foreach (var entry in goPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                fallbacks.Add(Path.Combine(entry, "bin", exeName));
        }
        var homeDir = ResolveUserHome(environmentVariableLookup);
        if (!string.IsNullOrWhiteSpace(homeDir))
            fallbacks.Add(Path.Combine(homeDir, "go", "bin", exeName));
        if (!OperatingSystem.IsWindows())
        {
            fallbacks.Add("/opt/homebrew/bin/dlv");
            fallbacks.Add("/usr/local/bin/dlv");
            fallbacks.Add("/usr/local/go/bin/dlv");
        }

        dlvExe ??= LocateExecutable([exeName], [.. fallbacks], fileExistsProbe, environmentVariableLookup);
        if (string.IsNullOrWhiteSpace(dlvExe))
        {
            return new DapAdapterResolutionResult(
                Succeeded: false,
                Adapter: null,
                ErrorMessage: "Go debugger Delve ('dlv') was not found in PATH or ~/go/bin. Install it with `go install github.com/go-delve/delve/cmd/dlv@latest` or set \"dlvPath\" in .vscode/launch.json.");
        }

        return new DapAdapterResolutionResult(
            Succeeded: true,
            Adapter: new DapAdapterDescriptor(
                AdapterType: "go",
                Command: dlvExe,
                Args: ["dap"],
                WorkingDirectory: workingDirectory),
            NormalizedConfiguration: configuration);
    }

    private static DapAdapterResolutionResult ResolveLldbAdapter(
        LaunchConfiguration configuration,
        string? workingDirectory,
        Func<string, bool> fileExistsProbe,
        Func<string, string?> environmentVariableLookup)
    {
        string? lldbExe = null;
        var configured = ReadOptionalRawString(configuration, "debuggerPath")
                         ?? ReadOptionalRawString(configuration, "adapterPath")
                         ?? ReadOptionalRawString(configuration, "lldbPath");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var expanded = ExpandUserHome(configured.Trim(), environmentVariableLookup);
            if (fileExistsProbe(expanded))
                lldbExe = expanded;
        }

        string[] names = OperatingSystem.IsWindows()
            ? ["lldb-dap.exe", "lldb-vscode.exe", "codelldb.exe"]
            : ["lldb-dap", "lldb-vscode", "codelldb"];
        var fallbacks = new List<string>();
        var homeDir = ResolveUserHome(environmentVariableLookup);
        if (!string.IsNullOrWhiteSpace(homeDir))
        {
            fallbacks.Add(Path.Combine(homeDir, ".awacode", "tools", "codelldb", "adapter", OperatingSystem.IsWindows() ? "codelldb.exe" : "codelldb"));
            fallbacks.Add(Path.Combine(homeDir, ".awacode", "tools", OperatingSystem.IsWindows() ? "lldb-dap.exe" : "lldb-dap"));
        }
        if (OperatingSystem.IsMacOS())
        {
            fallbacks.Add("/opt/homebrew/opt/llvm/bin/lldb-dap");
            fallbacks.Add("/usr/local/opt/llvm/bin/lldb-dap");
            fallbacks.Add("/Applications/Xcode.app/Contents/Developer/usr/bin/lldb-dap");
            fallbacks.Add("/Library/Developer/CommandLineTools/usr/bin/lldb-dap");
        }
        else if (!OperatingSystem.IsWindows())
        {
            fallbacks.Add("/usr/bin/lldb-dap");
            fallbacks.Add("/usr/bin/lldb-vscode");
            fallbacks.Add("/usr/local/bin/lldb-dap");
        }

        lldbExe ??= LocateExecutable(names, [.. fallbacks], fileExistsProbe, environmentVariableLookup);
        if (string.IsNullOrWhiteSpace(lldbExe))
        {
            return new DapAdapterResolutionResult(
                Succeeded: false,
                Adapter: null,
                ErrorMessage: "Native/Rust debugger ('lldb-dap' / 'codelldb') was not found in PATH or standard LLVM/Xcode locations. Install LLVM (`brew install llvm` / `apt install lldb`) or set \"debuggerPath\" in .vscode/launch.json.");
        }

        return new DapAdapterResolutionResult(
            Succeeded: true,
            Adapter: new DapAdapterDescriptor(
                AdapterType: "lldb",
                Command: lldbExe,
                Args: [],
                WorkingDirectory: workingDirectory),
            NormalizedConfiguration: configuration);
    }

    private static string? LocateJsDebugServerScript(
        LaunchConfiguration configuration,
        Func<string, bool> fileExistsProbe,
        Func<string, string?> environmentVariableLookup)
    {
        var customPath = ReadOptionalRawString(configuration, "debuggerPath");
        if (!string.IsNullOrWhiteSpace(customPath))
        {
            var expanded = ExpandUserHome(customPath.Trim(), environmentVariableLookup);
            if (fileExistsProbe(expanded))
                return expanded;
        }

        var envOverride = environmentVariableLookup("AWA_JS_DEBUG_SERVER");
        if (!string.IsNullOrWhiteSpace(envOverride))
        {
            var expanded = ExpandUserHome(envOverride.Trim(), environmentVariableLookup);
            if (fileExistsProbe(expanded))
                return expanded;
        }

        var homeDir = ResolveUserHome(environmentVariableLookup);
        if (!string.IsNullOrWhiteSpace(homeDir))
        {
            var managedPath = Path.Combine(homeDir, ".awacode", "tools", "js-debug", "src", "dapDebugServer.js");
            if (fileExistsProbe(managedPath))
                return managedPath;

            var vscodeExtensionsDir = Path.Combine(homeDir, ".vscode", "extensions");
            if (Directory.Exists(vscodeExtensionsDir))
            {
                try
                {
                    var dirs = Directory.GetDirectories(vscodeExtensionsDir, "ms-vscode.js-debug-*");
                    Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
                    for (int i = dirs.Length - 1; i >= 0; i--)
                    {
                        var candidate = Path.Combine(dirs[i], "src", "dapDebugServer.js");
                        if (fileExistsProbe(candidate))
                            return candidate;
                    }
                }
                catch
                {
                }
            }
        }

        if (OperatingSystem.IsMacOS())
        {
            const string macVsCodeBundled =
                "/Applications/Visual Studio Code.app/Contents/Resources/app/extensions/ms-vscode.js-debug/src/dapDebugServer.js";
            if (fileExistsProbe(macVsCodeBundled))
                return macVsCodeBundled;
        }

        return null;
    }

    private static string? DiscoverDebugpyLibsDirectory(Func<string, string?> environmentVariableLookup)
    {
        var envOverride = environmentVariableLookup("AWA_DEBUGPY_LIBS");
        if (!string.IsNullOrWhiteSpace(envOverride) &&
            Directory.Exists(Path.Combine(envOverride, "debugpy", "adapter")))
        {
            return envOverride;
        }

        var homeDir = ResolveUserHome(environmentVariableLookup);
        if (!string.IsNullOrWhiteSpace(homeDir))
        {
            var vscodeExtensionsDir = Path.Combine(homeDir, ".vscode", "extensions");
            if (Directory.Exists(vscodeExtensionsDir))
            {
                try
                {
                    var dirs = Directory.GetDirectories(vscodeExtensionsDir, "ms-python.debugpy-*");
                    Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
                    for (int i = dirs.Length - 1; i >= 0; i--)
                    {
                        var libs = Path.Combine(dirs[i], "bundled", "libs");
                        if (Directory.Exists(Path.Combine(libs, "debugpy", "adapter")))
                            return libs;
                    }
                }
                catch
                {
                }
            }
        }

        return null;
    }

    private static string? LocateExecutable(
        string[] executableNames,
        string[] knownAbsolutePaths,
        Func<string, bool> fileExistsProbe,
        Func<string, string?> environmentVariableLookup)
    {
        for (int i = 0; i < knownAbsolutePaths.Length; i++)
        {
            if (fileExistsProbe(knownAbsolutePaths[i]))
                return knownAbsolutePaths[i];
        }

        var pathEnv = environmentVariableLookup("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
            return null;

        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmedDir = dir.Trim();
            if (trimmedDir.Length == 0)
                continue;
            for (int i = 0; i < executableNames.Length; i++)
            {
                var candidate = Path.Combine(trimmedDir, executableNames[i]);
                if (fileExistsProbe(candidate))
                    return candidate;
            }
        }

        return null;
    }

    private static string? ReadOptionalRawString(LaunchConfiguration? configuration, string propertyName)
    {
        if (configuration?.RawArguments is not { } raw)
            return null;
        return raw[propertyName] is JsonValue val && val.TryGetValue<string>(out var str)
            ? str
            : null;
    }

    private static string ResolveUserHome(Func<string, string?> environmentVariableLookup)
    {
        var envHome = environmentVariableLookup("HOME");
        if (!string.IsNullOrWhiteSpace(envHome))
            return envHome;
        var userProfile = environmentVariableLookup("USERPROFILE");
        if (!string.IsNullOrWhiteSpace(userProfile))
            return userProfile;
        return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    private static string ExpandUserHome(string path, Func<string, string?> environmentVariableLookup)
    {
        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = ResolveUserHome(environmentVariableLookup);
            if (!string.IsNullOrWhiteSpace(home))
                return Path.Combine(home, path[2..]);
        }
        return path;
    }

    private void OnBreakpointStoreChanged(BreakpointStoreChangedEventArgs args)
    {
        if (args.Kind is not (BreakpointChangeKind.IntentsChanged or BreakpointChangeKind.Cleared))
            return;
        if (args.AffectedFiles.Count == 0)
            return;

        DebugSession[] snapshot;
        lock (gate)
            snapshot = [.. sessions.Values];

        for (int i = 0; i < snapshot.Length; i++)
            snapshot[i].EnqueueLiveBreakpointSync(args.AffectedFiles);
    }

    private void OnExceptionFiltersChanged(IReadOnlyList<string> filters)
    {
        DebugSession[] snapshot;
        lock (gate)
            snapshot = [.. sessions.Values];

        for (int i = 0; i < snapshot.Length; i++)
            snapshot[i].EnqueueLiveExceptionBreakpointSync(filters);
    }

    private static IReadOnlyList<string>? ResolveWorkspaceRoots(DebugSessionStartOptions options)
    {
        if (options.WorkspaceRoots is { Count: > 0 })
            return options.WorkspaceRoots;
        if (!string.IsNullOrWhiteSpace(options.WorkspaceRoot))
            return [options.WorkspaceRoot];
        return null;
    }

    private static string ResolveWorkingDirectory(DebugSessionStartOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.Configuration.Cwd))
            return options.Configuration.Cwd;
        if (!string.IsNullOrWhiteSpace(options.WorkspaceRoot))
            return options.WorkspaceRoot;
        if (options.WorkspaceRoots is { Count: > 0 } && !string.IsNullOrWhiteSpace(options.WorkspaceRoots[0]))
            return options.WorkspaceRoots[0];
        return Environment.CurrentDirectory;
    }

    private void RecordTerminatedSessionAndPrune(DebugSessionId sessionId)
    {
        lock (gate)
        {
            if (sessions.ContainsKey(sessionId) && recordedTerminatedSessions.Add(sessionId))
                terminatedSessionOrder.Enqueue(sessionId);

            int remainingChecks = terminatedSessionOrder.Count;
            while (terminatedSessionOrder.Count > MaxRetainedTerminatedSessions && remainingChecks-- > 0)
            {
                var candidateId = terminatedSessionOrder.Dequeue();
                if (candidateId == lastSessionId)
                {
                    terminatedSessionOrder.Enqueue(candidateId);
                    continue;
                }

                recordedTerminatedSessions.Remove(candidateId);
                if (sessions.TryGetValue(candidateId, out var oldSession) && oldSession.CompletionTask.IsCompleted)
                {
                    sessions.Remove(candidateId);
                    startOptionsBySession.Remove(candidateId);
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        breakpointStore.BreakpointsChanged -= OnBreakpointStoreChanged;
        breakpointStore.ExceptionFiltersChanged -= OnExceptionFiltersChanged;

        DebugSession[] snapshot;
        lock (gate)
            snapshot = [.. sessions.Values];

        for (int i = 0; i < snapshot.Length; i++)
        {
            try
            {
                await snapshot[i].FinalizeAsync(sendDisconnect: true).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        lock (gate)
        {
            sessions.Clear();
            startOptionsBySession.Clear();
            terminatedSessionOrder.Clear();
            recordedTerminatedSessions.Clear();
        }
    }
}

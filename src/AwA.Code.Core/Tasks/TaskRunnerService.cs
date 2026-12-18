using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.LanguageServices;

namespace AwA.Code.Core.Tasks;

internal enum TaskShellKind
{
    Posix = 0,
    PowerShell = 1,
    Cmd = 2,
}

/// <summary>
/// UI-free, reflection-free VS Code compatible task runner supporting DAG execution,
/// shared diamond dependency deduplication, parallel concurrency limiting, sequential ordering,
/// explicit workspace trust enforcement, environment injection blocking, streaming output +
/// incremental problem matching into <see cref="WorkspaceDiagnosticStore"/>, background task
/// readiness patterns with timeout/early-exit protection, lease-aware plan cancellation, and
/// complete process tree cleanup on <see cref="DisposeAsync"/>.
/// </summary>
public sealed class TaskRunnerService : IAsyncDisposable
{
    private static readonly TimeSpan BackgroundPatternTimeout = TimeSpan.FromMilliseconds(250);
    private const int ReadBufferSize = 4096;
    internal const int MaxRetainedTerminalRuns = 32;

    private readonly WorkspaceDiagnosticStore? diagnosticStore;
    private readonly IDiagnosticSink diagnosticSink;
    private readonly Lock stateLock = new();

    private readonly Dictionary<string, ActivePlan> activePlans = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ActiveTaskRun> allRuns = new(StringComparer.Ordinal);
    private readonly Queue<string> terminalRunOrder = new();
    private readonly Dictionary<string, ActiveTaskRun> activeBackgroundRunsByTaskId = new(StringComparer.Ordinal);

    private long generationCounter;
    private int disposed;

    public TaskRunnerService(
        WorkspaceDiagnosticStore? diagnosticStore = null,
        IDiagnosticSink? diagnosticSink = null)
    {
        this.diagnosticStore = diagnosticStore;
        this.diagnosticSink = diagnosticSink ?? NullDiagnosticSink.Instance;
    }

    /// <summary>
    /// Raised incrementally for each line emitted by a running task: <c>(runId, line, isStdErr)</c>.
    /// </summary>
    public event Action<string, string, bool>? OutputReceived;

    /// <summary>
    /// Raised whenever a task run transitions state or updates its snapshot.
    /// </summary>
    public event Action<TaskRunSnapshot>? RunStateChanged;

    public Task<TaskPlanExecutionResult> RunTaskAsync(
        TaskDefinition task,
        TaskExecutionOptions? options = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        return RunTaskAsync([task], task.Id, options, cancellation);
    }

    public Task<TaskPlanExecutionResult> RunTaskAsync(
        IReadOnlyList<TaskDefinition> catalog,
        string targetTaskIdOrLabel,
        TaskExecutionOptions? options = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ThrowIfDisposed();

        var effectiveOptions = options ?? new TaskExecutionOptions();
        var planId = NormalizePlanId(effectiveOptions.PlanId);

        if (!effectiveOptions.IsWorkspaceTrusted)
            return Task.FromResult(CreateUntrustedResult(planId, targetTaskIdOrLabel));

        var planResult = TaskGraphPlanner.Plan(catalog, targetTaskIdOrLabel);
        if (!planResult.Succeeded || planResult.Plan is null)
        {
            diagnosticSink.RecordEvent(
                DiagnosticCategories.TaskRunner,
                "task.plan.graph_error",
                DiagnosticSeverity.Warning,
                scopeId: planId,
                errorKind: planResult.ErrorKind.ToString());

            var failureKind = planResult.ErrorKind == TaskGraphErrorKind.UnsupportedTask
                ? TaskFailureKind.UnsupportedTask
                : TaskFailureKind.GraphError;

            return Task.FromResult(new TaskPlanExecutionResult(
                PlanId: planId,
                Succeeded: false,
                FailureKind: failureKind,
                ErrorMessage: planResult.ErrorMessage ?? "Task dependency graph validation failed.",
                FailureChain: planResult.SafeFailureChain,
                RootTaskId: null,
                RootRun: null,
                RunsByTaskId: new Dictionary<string, TaskRunSnapshot>(0, StringComparer.Ordinal),
                OrderedRuns: []));
        }

        return RunPlanAsync(planResult.Plan, effectiveOptions with { PlanId = planId }, cancellation);
    }

    public async Task<TaskPlanExecutionResult> RunPlanAsync(
        TaskGraphPlan plan,
        TaskExecutionOptions? options = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ThrowIfDisposed();

        var effectiveOptions = options ?? new TaskExecutionOptions();
        ValidateExecutionOptions(effectiveOptions);

        var planId = NormalizePlanId(effectiveOptions.PlanId);

        // Hard security gate: NEVER execute any task in an untrusted workspace.
        if (!effectiveOptions.IsWorkspaceTrusted)
            return CreateUntrustedResult(planId, plan.RootTaskId);

        if (!TaskEnvironmentPolicy.TryValidateEnvironment(effectiveOptions.EnvironmentOverrides, out var badEnvKey, out var badEnvReason))
        {
            diagnosticSink.RecordEvent(
                DiagnosticCategories.TaskRunner,
                "task.plan.rejected",
                DiagnosticSeverity.Warning,
                scopeId: planId,
                errorKind: nameof(TaskFailureKind.DisallowedEnvironmentVariable));

            return new TaskPlanExecutionResult(
                PlanId: planId,
                Succeeded: false,
                FailureKind: TaskFailureKind.DisallowedEnvironmentVariable,
                ErrorMessage: badEnvReason ?? $"Disallowed environment variable '{badEnvKey}'.",
                FailureChain: [plan.RootNode.Task.Label],
                RootTaskId: plan.RootTaskId,
                RootRun: null,
                RunsByTaskId: new Dictionary<string, TaskRunSnapshot>(0, StringComparer.Ordinal),
                OrderedRuns: []);
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var activePlan = new ActivePlan(planId, linkedCts);

        lock (stateLock)
        {
            ThrowIfDisposed();
            activePlans[planId] = activePlan;
        }

        diagnosticSink.RecordEvent(
            DiagnosticCategories.TaskRunner,
            "task.plan.started",
            DiagnosticSeverity.Info,
            scopeId: planId,
            count: plan.Nodes.Count);

        using var concurrencyGate = new SemaphoreSlim(effectiveOptions.MaxConcurrency, effectiveOptions.MaxConcurrency);
        var planLocalLock = new Lock();
        var nodeTasks = new Dictionary<string, Task<NodeExecutionOutcome>>(StringComparer.Ordinal);
        var runsByTaskId = new Dictionary<string, TaskRunSnapshot>(StringComparer.Ordinal);
        var orderedRuns = new List<TaskRunSnapshot>();

        Task<NodeExecutionOutcome> GetOrExecuteNodeAsync(string taskId)
        {
            lock (planLocalLock)
            {
                if (nodeTasks.TryGetValue(taskId, out var existing))
                    return existing;

                var created = ExecuteNodeAsync(taskId);
                nodeTasks[taskId] = created;
                return created;
            }
        }

        async Task<NodeExecutionOutcome> ExecuteNodeAsync(string taskId)
        {
            var node = plan.NodesById[taskId];

            if (node.DependencyTaskIds.Count > 0)
            {
                if (node.DependsOrder == TaskDependsOrder.Sequence)
                {
                    for (int i = 0; i < node.DependencyTaskIds.Count; i++)
                    {
                        if (linkedCts.IsCancellationRequested)
                        {
                            return NodeExecutionOutcome.Cancelled(
                                node.Task,
                                $"Task '{node.Task.Label}' was cancelled before dependencies completed.");
                        }

                        var depOutcome = await GetOrExecuteNodeAsync(node.DependencyTaskIds[i]).ConfigureAwait(false);
                        if (!depOutcome.AllowsDependents)
                        {
                            return NodeExecutionOutcome.FromDependencyFailure(node.Task, depOutcome);
                        }
                    }
                }
                else
                {
                    var depTaskList = new Task<NodeExecutionOutcome>[node.DependencyTaskIds.Count];
                    for (int i = 0; i < node.DependencyTaskIds.Count; i++)
                        depTaskList[i] = GetOrExecuteNodeAsync(node.DependencyTaskIds[i]);

                    var depOutcomes = await Task.WhenAll(depTaskList).ConfigureAwait(false);
                    for (int i = 0; i < depOutcomes.Length; i++)
                    {
                        if (!depOutcomes[i].AllowsDependents)
                            return NodeExecutionOutcome.FromDependencyFailure(node.Task, depOutcomes[i]);
                    }
                }
            }

            if (linkedCts.IsCancellationRequested)
            {
                return NodeExecutionOutcome.Cancelled(
                    node.Task,
                    $"Task '{node.Task.Label}' was cancelled.");
            }

            var runSnapshot = await ExecuteSingleTaskAsync(
                node.Task,
                activePlan,
                effectiveOptions,
                concurrencyGate,
                linkedCts.Token).ConfigureAwait(false);

            lock (planLocalLock)
            {
                runsByTaskId[node.Task.Id] = runSnapshot;
                orderedRuns.Add(runSnapshot);
            }

            bool allowsDependents = node.Task.IsBackground
                ? runSnapshot.State == TaskRunState.Ready
                : runSnapshot.State == TaskRunState.Succeeded;

            return new NodeExecutionOutcome(
                Task: node.Task,
                Snapshot: runSnapshot,
                AllowsDependents: allowsDependents,
                FailureKind: allowsDependents ? TaskFailureKind.None : runSnapshot.FailureKind,
                ErrorMessage: allowsDependents ? null : runSnapshot.ErrorMessage,
                FailureChain: allowsDependents ? [] : [node.Task.Label]);
        }

        NodeExecutionOutcome rootOutcome;
        try
        {
            rootOutcome = await GetOrExecuteNodeAsync(plan.RootTaskId).ConfigureAwait(false);
        }
        finally
        {
            if (cancellation.IsCancellationRequested)
            {
                // External cancellation token fired: release this plan's leases and stop solely owned subtasks.
                await ReleasePlanLeasesInternalAsync(planId, terminateUnleased: true, CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                // Detach the transient CTS from the active plan record while retaining any live background leases
                // so a subsequent CancelPlanAsync(planId) can still stop background servers owned by this plan.
                lock (stateLock)
                {
                    activePlan.MarkExecutionFinished();
                    CleanupFinishedPlanIfNoActiveLeasesLocked(activePlan);
                }
            }
        }

        IReadOnlyDictionary<string, TaskRunSnapshot> runsSnapshot;
        IReadOnlyList<TaskRunSnapshot> orderedSnapshot;
        lock (planLocalLock)
        {
            runsSnapshot = new Dictionary<string, TaskRunSnapshot>(runsByTaskId, StringComparer.Ordinal).AsReadOnly();
            orderedSnapshot = orderedRuns.ToArray();
        }

        diagnosticSink.RecordEvent(
            DiagnosticCategories.TaskRunner,
            rootOutcome.AllowsDependents ? "task.plan.succeeded" : "task.plan.failed",
            rootOutcome.AllowsDependents ? DiagnosticSeverity.Info : DiagnosticSeverity.Warning,
            scopeId: planId,
            errorKind: rootOutcome.AllowsDependents ? null : rootOutcome.FailureKind.ToString(),
            count: orderedSnapshot.Count);

        return new TaskPlanExecutionResult(
            PlanId: planId,
            Succeeded: rootOutcome.AllowsDependents,
            FailureKind: rootOutcome.AllowsDependents ? TaskFailureKind.None : rootOutcome.FailureKind,
            ErrorMessage: rootOutcome.AllowsDependents ? null : rootOutcome.ErrorMessage,
            FailureChain: rootOutcome.FailureChain,
            RootTaskId: plan.RootTaskId,
            RootRun: rootOutcome.Snapshot,
            RunsByTaskId: runsSnapshot,
            OrderedRuns: orderedSnapshot);
    }

    /// <summary>
    /// Cancels a running or completed plan (releasing its leases) and terminates ONLY subtasks
    /// owned by this plan that have no remaining leases from any other plan.
    /// </summary>
    public Task<bool> CancelPlanAsync(string planId, CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(planId);
        return ReleasePlanLeasesInternalAsync(planId.Trim(), terminateUnleased: true, cancellation);
    }

    /// <summary>
    /// Directly cancels a single task run by its <paramref name="runId"/>, terminating its process tree
    /// and waiting for full process cleanup.
    /// </summary>
    public async Task<bool> CancelRunAsync(string runId, CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);

        ActiveTaskRun? target;
        lock (stateLock)
        {
            if (!allRuns.TryGetValue(runId.Trim(), out target))
                return false;

            if (target.Snapshot.IsTerminal)
                return false;

            foreach (var leasedPlanId in target.LeasePlanIds.ToArray())
            {
                if (activePlans.TryGetValue(leasedPlanId, out var plan))
                {
                    plan.LeasedRunIds.Remove(target.RunId);
                    CleanupFinishedPlanIfNoActiveLeasesLocked(plan);
                }
            }
            target.LeasePlanIds.Clear();
        }

        await TerminateRunAsync(target, TaskFailureKind.Cancelled, $"Task '{target.Label}' was cancelled.", cancellation).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Acquires an additional plan lease on an active (non-terminal) task run so cancelling one plan
    /// does not prematurely terminate a shared background task while another plan still relies on it.
    /// </summary>
    public bool TryAcquireLease(string runId, string planId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(planId);

        var normalizedRunId = runId.Trim();
        var normalizedPlanId = planId.Trim();

        lock (stateLock)
        {
            if (Volatile.Read(ref disposed) != 0)
                return false;

            if (!allRuns.TryGetValue(normalizedRunId, out var run) ||
                run.Snapshot.IsTerminal ||
                Volatile.Read(ref run.TerminationStarted) != 0)
            {
                return false;
            }

            if (!activePlans.TryGetValue(normalizedPlanId, out var plan))
            {
                plan = new ActivePlan(normalizedPlanId, cts: null);
                plan.MarkExecutionFinished();
                activePlans[normalizedPlanId] = plan;
            }

            run.LeasePlanIds.Add(normalizedPlanId);
            plan.LeasedRunIds.Add(normalizedRunId);
            return true;
        }
    }

    public IReadOnlyCollection<string> GetActiveLeases(string runId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        lock (stateLock)
        {
            if (!allRuns.TryGetValue(runId.Trim(), out var run))
                return [];
            return run.LeasePlanIds.ToArray();
        }
    }

    public TaskRunSnapshot? GetRunSnapshot(string runId)
    {
        if (string.IsNullOrWhiteSpace(runId))
            return null;

        lock (stateLock)
        {
            return allRuns.TryGetValue(runId.Trim(), out var run) ? run.Snapshot : null;
        }
    }

    public IReadOnlyList<TaskRunSnapshot> GetActiveRuns()
    {
        lock (stateLock)
        {
            var list = new List<TaskRunSnapshot>();
            foreach (var run in allRuns.Values)
            {
                if (!run.Snapshot.IsTerminal)
                    list.Add(run.Snapshot);
            }
            return list;
        }
    }

    public IReadOnlyList<TaskRunSnapshot> GetAllRunSnapshots()
    {
        lock (stateLock)
        {
            var list = new List<TaskRunSnapshot>(allRuns.Count);
            foreach (var run in allRuns.Values)
                list.Add(run.Snapshot);
            return list;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        ActivePlan[] plansSnapshot;
        ActiveTaskRun[] runsSnapshot;

        lock (stateLock)
        {
            plansSnapshot = activePlans.Values.ToArray();
            runsSnapshot = allRuns.Values.ToArray();
            activePlans.Clear();
            activeBackgroundRunsByTaskId.Clear();
        }

        for (int i = 0; i < plansSnapshot.Length; i++)
            plansSnapshot[i].CancelIfActive();

        var terminationTasks = new List<Task>(runsSnapshot.Length);
        for (int i = 0; i < runsSnapshot.Length; i++)
        {
            var run = runsSnapshot[i];
            lock (stateLock)
                run.LeasePlanIds.Clear();

            if (!run.Snapshot.IsTerminal)
            {
                terminationTasks.Add(TerminateRunAsync(
                    run,
                    TaskFailureKind.Cancelled,
                    $"Task '{run.Label}' was terminated during runner disposal.",
                    CancellationToken.None));
            }
            else if (run.MonitorTask is { } monitor)
            {
                terminationTasks.Add(AwaitQuietlyAsync(monitor));
            }
        }

        if (terminationTasks.Count > 0)
            await Task.WhenAll(terminationTasks).ConfigureAwait(false);

        for (int i = 0; i < runsSnapshot.Length; i++)
            runsSnapshot[i].DisposeCtsQuietly();
    }

    private async Task<bool> ReleasePlanLeasesInternalAsync(
        string planId,
        bool terminateUnleased,
        CancellationToken cancellation)
    {
        ActivePlan? plan;
        List<ActiveTaskRun> toTerminate = [];
        bool foundAny = false;

        lock (stateLock)
        {
            if (!activePlans.TryGetValue(planId, out plan))
                return false;

            foundAny = true;
            plan.IsCancelled = true;
            plan.CancelIfActive();

            var runIds = plan.LeasedRunIds.ToArray();
            plan.LeasedRunIds.Clear();

            for (int i = 0; i < runIds.Length; i++)
            {
                if (!allRuns.TryGetValue(runIds[i], out var run))
                    continue;

                run.LeasePlanIds.Remove(planId);
                if (terminateUnleased && run.LeasePlanIds.Count == 0 && !run.Snapshot.IsTerminal)
                {
                    toTerminate.Add(run);
                }
            }

            if (plan.ExecutionFinished || plan.LeasedRunIds.Count == 0)
                activePlans.Remove(planId);
        }

        if (toTerminate.Count > 0)
        {
            var tasks = new Task[toTerminate.Count];
            for (int i = 0; i < toTerminate.Count; i++)
            {
                var run = toTerminate[i];
                tasks[i] = TerminateRunAsync(
                    run,
                    TaskFailureKind.Cancelled,
                    $"Task '{run.Label}' was cancelled with plan '{planId}'.",
                    cancellation);
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        diagnosticSink.RecordEvent(
            DiagnosticCategories.TaskRunner,
            "task.plan.cancelled",
            DiagnosticSeverity.Info,
            scopeId: planId,
            count: toTerminate.Count);

        return foundAny;
    }

    private async Task<TaskRunSnapshot> ExecuteSingleTaskAsync(
        TaskDefinition task,
        ActivePlan plan,
        TaskExecutionOptions options,
        SemaphoreSlim concurrencyGate,
        CancellationToken planToken)
    {
        // Reuse an active background run if enabled and available.
        if (task.IsBackground && options.ReuseRunningBackgroundTasks)
        {
            ActiveTaskRun? reusable = null;
            lock (stateLock)
            {
                if (activeBackgroundRunsByTaskId.TryGetValue(task.Id, out var existing) &&
                    !existing.Snapshot.IsTerminal &&
                    Volatile.Read(ref existing.TerminationStarted) == 0)
                {
                    existing.LeasePlanIds.Add(plan.PlanId);
                    plan.LeasedRunIds.Add(existing.RunId);
                    reusable = existing;
                }
            }

            if (reusable is not null)
            {
                try
                {
                    return await reusable.ReadinessOrCompletionTcs.Task.WaitAsync(planToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return CreateDetachedCancelSnapshot(reusable);
                }
            }
        }

        var generation = Interlocked.Increment(ref generationCounter);
        var runId = $"run-{Guid.NewGuid():N}";
        var run = new ActiveTaskRun(
            runId: runId,
            taskId: task.Id,
            label: task.Label,
            generation: generation,
            isBackground: task.IsBackground);

        lock (stateLock)
        {
            ThrowIfDisposed();
            if (plan.IsCancelled || planToken.IsCancellationRequested)
            {
                var preCancelled = run.Snapshot with
                {
                    State = TaskRunState.Cancelled,
                    CompletedAt = DateTimeOffset.UtcNow,
                    FailureKind = TaskFailureKind.Cancelled,
                    ErrorMessage = $"Task '{task.Label}' was cancelled before starting.",
                };
                run.Snapshot = preCancelled;
                return preCancelled;
            }

            run.LeasePlanIds.Add(plan.PlanId);
            plan.LeasedRunIds.Add(runId);
            allRuns[runId] = run;
            if (task.IsBackground)
                activeBackgroundRunsByTaskId[task.Id] = run;
        }

        EmitState(run.Snapshot);

        // Wait for a concurrency slot (never held while waiting on dependencies).
        bool slotAcquired = false;
        try
        {
            await concurrencyGate.WaitAsync(planToken).ConfigureAwait(false);
            slotAcquired = true;
        }
        catch (OperationCanceledException)
        {
            var cancelled = TransitionRun(
                run,
                s => s with
                {
                    State = TaskRunState.Cancelled,
                    CompletedAt = DateTimeOffset.UtcNow,
                    FailureKind = TaskFailureKind.Cancelled,
                    ErrorMessage = $"Task '{task.Label}' was cancelled while queued.",
                });
            FinalizeNonRunningTask(run, cancelled);
            return cancelled;
        }

        void ReleaseSlotOnce()
        {
            if (slotAcquired)
            {
                slotAcquired = false;
                concurrencyGate.Release();
            }
        }

        try
        {
            if (planToken.IsCancellationRequested || run.IsCancellationRequested)
            {
                var cancelled = TransitionRun(
                    run,
                    s => s with
                    {
                        State = TaskRunState.Cancelled,
                        CompletedAt = DateTimeOffset.UtcNow,
                        FailureKind = TaskFailureKind.Cancelled,
                        ErrorMessage = $"Task '{task.Label}' was cancelled before starting.",
                    });
                FinalizeNonRunningTask(run, cancelled);
                return cancelled;
            }

            var starting = TransitionRun(run, s => s with { State = TaskRunState.Starting });

            // Validate task support flag.
            if (!task.IsSupported)
            {
                var failed = FailBeforeLaunch(
                    run,
                    TaskFailureKind.UnsupportedTask,
                    task.UnsupportedReason ?? $"Task '{task.Label}' is not supported.");
                return failed;
            }

            // Expand variables.
            var varContext = BuildVariableContext(task, options.VariableContext);
            var varResolution = TaskVariableResolver.ResolveDefinition(task, varContext);
            if (!varResolution.Succeeded || varResolution.ResolvedDefinition is null)
            {
                var message = string.Join("; ", varResolution.Diagnostics.Select(static d => d.Message));
                return FailBeforeLaunch(run, TaskFailureKind.VariableResolutionFailed, message);
            }

            var resolved = varResolution.ResolvedDefinition;

            // Compound meta-task (dependencies only, no command to spawn).
            if (resolved.IsCompound)
            {
                var now = DateTimeOffset.UtcNow;
                var succeeded = TransitionRun(
                    run,
                    s => s with
                    {
                        State = TaskRunState.Succeeded,
                        ExitCode = 0,
                        StartedAt = now,
                        CompletedAt = now,
                        FailureKind = TaskFailureKind.None,
                    });
                FinalizeNonRunningTask(run, succeeded);
                return succeeded;
            }

            // Validate task environment variables against security policy.
            if (!TaskEnvironmentPolicy.TryValidateEnvironment(resolved.Environment, out var offendingVar, out var envReason))
            {
                return FailBeforeLaunch(
                    run,
                    TaskFailureKind.DisallowedEnvironmentVariable,
                    envReason ?? $"Environment variable '{offendingVar}' is blocked by security policy.");
            }

            // Validate working directory.
            if (!TryResolveWorkingDirectory(resolved, out var workingDirectory, out var cwdError))
            {
                return FailBeforeLaunch(run, TaskFailureKind.InvalidWorkingDirectory, cwdError!);
            }

            // Validate and compile background readiness patterns BEFORE spawning process.
            Regex? readyRegex = null;
            Regex? beginsRegex = null;
            Regex? endsRegex = null;
            bool activeOnStart = resolved.BackgroundActiveOnStart;

            if (resolved.IsBackground)
            {
                ResolveEffectiveBackgroundConfig(
                    resolved,
                    out var readyPatternText,
                    out var beginsPatternText,
                    out var endsPatternText,
                    ref activeOnStart);

                if (string.IsNullOrWhiteSpace(readyPatternText) && string.IsNullOrWhiteSpace(endsPatternText))
                {
                    return FailBeforeLaunch(
                        run,
                        TaskFailureKind.BackgroundMissingReadyPattern,
                        $"Background task '{resolved.Label}' requires a BackgroundReadyPattern or BackgroundEndsPattern to avoid blocking indefinitely.");
                }

                if (!TryCompileOptionalRegex(readyPatternText, "BackgroundReadyPattern", out readyRegex, out var regexErr) ||
                    !TryCompileOptionalRegex(beginsPatternText, "BackgroundBeginsPattern", out beginsRegex, out regexErr) ||
                    !TryCompileOptionalRegex(endsPatternText, "BackgroundEndsPattern", out endsRegex, out regexErr))
                {
                    return FailBeforeLaunch(run, TaskFailureKind.InvalidConfiguration, regexErr!);
                }
            }

            // Build process start info (strict ArgumentList for Process; shell only for Shell).
            if (!TryBuildProcessStartInfo(resolved, workingDirectory!, options, out var startInfo, out var startInfoErr))
            {
                return FailBeforeLaunch(run, TaskFailureKind.InvalidConfiguration, startInfoErr!);
            }

            // Prepare problem matchers and clear previous run diagnostics for THIS task only.
            var compiledMatchers = CompileMatchers(resolved);
            var publisher = new TaskProblemDiagnosticPublisher(diagnosticStore, resolved.Id, generation, compiledMatchers);
            publisher.BeginRun();

            // Launch child process.
            Process? proc = null;
            try
            {
                proc = new Process
                {
                    StartInfo = startInfo!,
                    EnableRaisingEvents = false,
                };

                if (!proc.Start())
                {
                    proc.Dispose();
                    return FailBeforeLaunch(run, TaskFailureKind.ProcessStartFailed, $"Failed to start process for task '{resolved.Label}'.");
                }

                // Close redirected stdin immediately so non-interactive tasks never hang waiting for EOF.
                try
                {
                    proc.StandardInput.Close();
                }
                catch (Exception)
                {
                }
            }
            catch (Exception ex)
            {
                proc?.Dispose();
                diagnosticSink.RecordException(DiagnosticCategories.TaskRunner, "task.run.start_failed", ex, scopeId: run.RunId);
                return FailBeforeLaunch(
                    run,
                    TaskFailureKind.ProcessStartFailed,
                    $"Failed to start task '{resolved.Label}': {ex.Message}");
            }

            int pid;
            try
            {
                pid = proc.Id;
            }
            catch (Exception)
            {
                pid = -1;
            }

            var startedAt = DateTimeOffset.UtcNow;
            bool abortedAtStart = false;
            lock (stateLock)
            {
                if (Volatile.Read(ref disposed) != 0 ||
                    Volatile.Read(ref run.TerminationStarted) != 0 ||
                    planToken.IsCancellationRequested ||
                    run.IsCancellationRequested)
                {
                    abortedAtStart = true;
                }
                else
                {
                    run.Process = proc;
                    run.ProcessId = pid > 0 ? pid : null;
                }
            }

            if (abortedAtStart)
            {
                TryKillProcessTree(proc, pid);
                await AwaitProcessExitQuietlyAsync(proc).ConfigureAwait(false);
                proc.Dispose();

                var cancelled = TransitionRun(
                    run,
                    s => s with
                    {
                        State = TaskRunState.Cancelled,
                        ProcessId = pid > 0 ? pid : null,
                        StartedAt = startedAt,
                        CompletedAt = DateTimeOffset.UtcNow,
                        FailureKind = TaskFailureKind.Cancelled,
                        ErrorMessage = $"Task '{resolved.Label}' was cancelled during startup.",
                    });
                FinalizeNonRunningTask(run, cancelled);
                return cancelled;
            }

            var runningSnapshot = TransitionRun(
                run,
                s => s with
                {
                    State = TaskRunState.Running,
                    ProcessId = pid > 0 ? pid : null,
                    StartedAt = startedAt,
                });

            diagnosticSink.RecordEvent(
                DiagnosticCategories.TaskRunner,
                "task.run.started",
                DiagnosticSeverity.Info,
                scopeId: run.RunId,
                epoch: generation);

            // Start streaming stdout/stderr pumps + exit monitor.
            var lineGate = new Lock();
            bool hasBecomeReady = false;
            bool watchCycleActive = activeOnStart;

            void HandleCompletedLine(string rawLine, bool isStdErr)
            {
                InvokeOutputSubscriber(run.RunId, rawLine, isStdErr);

                TaskRunSnapshot? readySnapshotToEmit = null;
                int newProblemCount;

                lock (lineGate)
                {
                    var cleanLine = TaskProblemMatcher.StripAnsi(rawLine);

                    if (resolved.IsBackground && beginsRegex is not null && SafeIsMatch(beginsRegex, cleanLine))
                    {
                        watchCycleActive = true;
                        if (hasBecomeReady)
                        {
                            var nextGen = Interlocked.Increment(ref generationCounter);
                            publisher.BeginNextCycle(nextGen);
                        }
                    }

                    publisher.ProcessLine(rawLine, cleanLine);
                    newProblemCount = publisher.ProblemCount;

                    if (resolved.IsBackground && !hasBecomeReady)
                    {
                        bool matchedReady =
                            (readyRegex is not null && SafeIsMatch(readyRegex, cleanLine)) ||
                            (endsRegex is not null &&
                             SafeIsMatch(endsRegex, cleanLine) &&
                             (beginsRegex is null || activeOnStart || watchCycleActive));

                        if (matchedReady)
                        {
                            hasBecomeReady = true;
                            readySnapshotToEmit = TransitionRunLockedOrSafe(
                                run,
                                s => s.IsTerminal
                                    ? s
                                    : s with
                                    {
                                        State = TaskRunState.Ready,
                                        ProblemCount = newProblemCount,
                                    },
                                out bool actuallyTransitioned);
                            if (!actuallyTransitioned)
                                readySnapshotToEmit = null;
                        }
                    }
                }

                // Keep ProblemCount current even if state did not change.
                if (readySnapshotToEmit is not null)
                {
                    EmitState(readySnapshotToEmit);
                    diagnosticSink.RecordEvent(
                        DiagnosticCategories.TaskRunner,
                        "task.run.ready",
                        DiagnosticSeverity.Info,
                        scopeId: run.RunId,
                        epoch: generation,
                        count: newProblemCount);
                    run.ReadinessOrCompletionTcs.TrySetResult(readySnapshotToEmit);
                }
                else if (newProblemCount > 0)
                {
                    UpdateProblemCount(run, newProblemCount);
                }
            }

            var stdoutPump = Task.Run(() => PumpStreamLinesAsync(proc.StandardOutput.BaseStream, isStdErr: false, HandleCompletedLine));
            var stderrPump = Task.Run(() => PumpStreamLinesAsync(proc.StandardError.BaseStream, isStdErr: true, HandleCompletedLine));
            var monitorTask = Task.Run(() => MonitorProcessExitAsync(
                run,
                resolved,
                proc,
                pid,
                stdoutPump,
                stderrPump,
                publisher,
                () =>
                {
                    lock (lineGate)
                        return hasBecomeReady;
                }));

            lock (stateLock)
                run.MonitorTask = monitorTask;

            // Hook cancellation of this plan so if this run has no other leases when plan cancels, it terminates.
            using var planCancelReg = planToken.Register(() =>
            {
                bool shouldTerminate = false;
                lock (stateLock)
                {
                    run.LeasePlanIds.Remove(plan.PlanId);
                    plan.LeasedRunIds.Remove(run.RunId);
                    if (run.LeasePlanIds.Count == 0 && !run.Snapshot.IsTerminal)
                        shouldTerminate = true;
                }

                if (shouldTerminate)
                {
                    _ = TerminateRunAsync(
                        run,
                        TaskFailureKind.Cancelled,
                        $"Task '{resolved.Label}' was cancelled.",
                        CancellationToken.None);
                }
            });

            if (!resolved.IsBackground)
            {
                // Normal task: wait until process exits and output drains completely.
                var finalSnapshot = await run.ReadinessOrCompletionTcs.Task.ConfigureAwait(false);
                await monitorTask.ConfigureAwait(false);
                return finalSnapshot;
            }
            else
            {
                // Background task: wait until Ready, early exit, cancel, or BackgroundReadyTimeout.
                using var timeoutCts = new CancellationTokenSource(options.BackgroundReadyTimeout);
                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, planToken);
                try
                {
                    var resultSnapshot = await run.ReadinessOrCompletionTcs.Task
                        .WaitAsync(waitCts.Token)
                        .ConfigureAwait(false);

                    // Release concurrency slot immediately once Ready so dependent tasks can execute even when MaxConcurrency == 1!
                    ReleaseSlotOnce();
                    return resultSnapshot;
                }
                catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !planToken.IsCancellationRequested)
                {
                    var timeoutMsg =
                        $"Background task '{resolved.Label}' timed out waiting for ready pattern after {options.BackgroundReadyTimeout.TotalMilliseconds:0}ms.";
                    await TerminateRunAsync(run, TaskFailureKind.BackgroundReadyTimeout, timeoutMsg, CancellationToken.None)
                        .ConfigureAwait(false);
                    return run.Snapshot;
                }
                catch (OperationCanceledException)
                {
                    bool shouldTerminate;
                    lock (stateLock)
                    {
                        run.LeasePlanIds.Remove(plan.PlanId);
                        plan.LeasedRunIds.Remove(run.RunId);
                        shouldTerminate = run.LeasePlanIds.Count == 0 && !run.Snapshot.IsTerminal;
                    }

                    if (shouldTerminate)
                    {
                        await TerminateRunAsync(
                            run,
                            TaskFailureKind.Cancelled,
                            $"Background task '{resolved.Label}' was cancelled.",
                            CancellationToken.None).ConfigureAwait(false);
                        return run.Snapshot;
                    }

                    return CreateDetachedCancelSnapshot(run);
                }
            }
        }
        finally
        {
            ReleaseSlotOnce();
        }
    }

    private async Task MonitorProcessExitAsync(
        ActiveTaskRun run,
        TaskDefinition resolved,
        Process proc,
        int pid,
        Task stdoutPump,
        Task stderrPump,
        TaskProblemDiagnosticPublisher publisher,
        Func<bool> getHasBecomeReady)
    {
        int exitCode = -1;
        try
        {
            await proc.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            exitCode = proc.ExitCode;
        }
        catch (Exception ex)
        {
            diagnosticSink.RecordException(DiagnosticCategories.TaskRunner, "task.run.monitor_error", ex, scopeId: run.RunId);
        }

        // Always drain stdout/stderr pumps before finalizing so zero output lines or problems are lost.
        // If the process was forcefully terminated, guard against detached descendants holding pipe FDs.
        var drainTask = Task.WhenAll(stdoutPump, stderrPump);
        if (Volatile.Read(ref run.TerminationStarted) != 0)
        {
            await Task.WhenAny(drainTask, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
        }
        else
        {
            await AwaitQuietlyAsync(drainTask).ConfigureAwait(false);
        }

        publisher.Flush();
        int finalProblemCount = publisher.ProblemCount;
        bool wasReady = getHasBecomeReady();

        TaskRunSnapshot terminalSnapshot;
        lock (stateLock)
        {
            run.Process = null;
            run.MonitorTask = null;

            if (activeBackgroundRunsByTaskId.TryGetValue(run.TaskId, out var currentBg) && ReferenceEquals(currentBg, run))
                activeBackgroundRunsByTaskId.Remove(run.TaskId);

            // Detach leases from finished run.
            foreach (var leasedPlanId in run.LeasePlanIds.ToArray())
            {
                if (activePlans.TryGetValue(leasedPlanId, out var plan))
                {
                    plan.LeasedRunIds.Remove(run.RunId);
                    CleanupFinishedPlanIfNoActiveLeasesLocked(plan);
                }
            }
            run.LeasePlanIds.Clear();

            var now = DateTimeOffset.UtcNow;
            var requestedFailure = run.RequestedTerminationFailure;
            var requestedMessage = run.RequestedTerminationMessage;

            if (requestedFailure is not null)
            {
                var finalState = requestedFailure == TaskFailureKind.Cancelled
                    ? TaskRunState.Cancelled
                    : TaskRunState.Failed;
                terminalSnapshot = run.Snapshot with
                {
                    State = finalState,
                    ExitCode = exitCode,
                    CompletedAt = now,
                    ProblemCount = finalProblemCount,
                    FailureKind = requestedFailure.Value,
                    ErrorMessage = requestedMessage,
                };
            }
            else if (resolved.IsBackground && !wasReady)
            {
                terminalSnapshot = run.Snapshot with
                {
                    State = TaskRunState.Failed,
                    ExitCode = exitCode,
                    CompletedAt = now,
                    ProblemCount = finalProblemCount,
                    FailureKind = TaskFailureKind.BackgroundExitedBeforeReady,
                    ErrorMessage = $"Background task '{resolved.Label}' exited with code {exitCode} before emitting its ready pattern.",
                };
            }
            else if (exitCode == 0)
            {
                terminalSnapshot = run.Snapshot with
                {
                    State = TaskRunState.Succeeded,
                    ExitCode = 0,
                    CompletedAt = now,
                    ProblemCount = finalProblemCount,
                    FailureKind = TaskFailureKind.None,
                    ErrorMessage = null,
                };
            }
            else
            {
                terminalSnapshot = run.Snapshot with
                {
                    State = TaskRunState.Failed,
                    ExitCode = exitCode,
                    CompletedAt = now,
                    ProblemCount = finalProblemCount,
                    FailureKind = TaskFailureKind.NonZeroExitCode,
                    ErrorMessage = $"Task '{resolved.Label}' exited with non-zero code {exitCode}.",
                };
            }

            run.Snapshot = terminalSnapshot;
            RecordTerminalRunAndPruneLocked(run);
        }

        try
        {
            proc.Dispose();
        }
        catch (Exception)
        {
        }

        EmitState(terminalSnapshot);

        diagnosticSink.RecordEvent(
            DiagnosticCategories.TaskRunner,
            "task.run.completed",
            terminalSnapshot.State == TaskRunState.Succeeded ? DiagnosticSeverity.Info : DiagnosticSeverity.Warning,
            scopeId: run.RunId,
            epoch: run.Generation,
            errorKind: terminalSnapshot.FailureKind == TaskFailureKind.None ? null : terminalSnapshot.FailureKind.ToString(),
            count: finalProblemCount);

        run.ReadinessOrCompletionTcs.TrySetResult(terminalSnapshot);
        run.ExitCompletionTcs.TrySetResult(terminalSnapshot);
        run.DisposeCtsQuietly();
    }

    private async Task TerminateRunAsync(
        ActiveTaskRun run,
        TaskFailureKind failureKind,
        string errorMessage,
        CancellationToken cancellation)
    {
        Process? procToKill;
        int pid;
        Task? monitor;

        lock (stateLock)
        {
            if (run.Snapshot.IsTerminal)
                return;

            run.RequestedTerminationFailure ??= failureKind;
            run.RequestedTerminationMessage ??= errorMessage;
            procToKill = run.Process;
            pid = run.ProcessId ?? -1;
            monitor = run.MonitorTask;

            if (activeBackgroundRunsByTaskId.TryGetValue(run.TaskId, out var currentBg) && ReferenceEquals(currentBg, run))
                activeBackgroundRunsByTaskId.Remove(run.TaskId);
        }

        Interlocked.Exchange(ref run.TerminationStarted, 1);

        try
        {
            await run.RunCts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }

        if (procToKill is not null)
        {
            TryKillProcessTree(procToKill, pid);
        }

        if (monitor is not null)
        {
            try
            {
                await monitor.WaitAsync(cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception)
            {
            }
        }
        else
        {
            // Process had not started yet (queued/starting); finalize snapshot directly.
            TaskRunSnapshot? finalized = null;
            lock (stateLock)
            {
                if (!run.Snapshot.IsTerminal && run.Process is null && run.MonitorTask is null)
                {
                    var state = failureKind == TaskFailureKind.Cancelled ? TaskRunState.Cancelled : TaskRunState.Failed;
                    finalized = run.Snapshot with
                    {
                        State = state,
                        CompletedAt = DateTimeOffset.UtcNow,
                        FailureKind = failureKind,
                        ErrorMessage = errorMessage,
                    };
                    run.Snapshot = finalized;
                    RecordTerminalRunAndPruneLocked(run);
                }
            }

            if (finalized is not null)
            {
                EmitState(finalized);
                run.ReadinessOrCompletionTcs.TrySetResult(finalized);
                run.ExitCompletionTcs.TrySetResult(finalized);
                run.DisposeCtsQuietly();
            }
        }
    }

    private TaskRunSnapshot FailBeforeLaunch(ActiveTaskRun run, TaskFailureKind failureKind, string message)
    {
        var failed = TransitionRun(
            run,
            s => s with
            {
                State = TaskRunState.Failed,
                CompletedAt = DateTimeOffset.UtcNow,
                FailureKind = failureKind,
                ErrorMessage = message,
            });
        FinalizeNonRunningTask(run, failed);

        diagnosticSink.RecordEvent(
            DiagnosticCategories.TaskRunner,
            "task.run.rejected",
            DiagnosticSeverity.Warning,
            scopeId: run.RunId,
            epoch: run.Generation,
            errorKind: failureKind.ToString());

        return failed;
    }

    private void FinalizeNonRunningTask(ActiveTaskRun run, TaskRunSnapshot terminalSnapshot)
    {
        lock (stateLock)
        {
            if (activeBackgroundRunsByTaskId.TryGetValue(run.TaskId, out var currentBg) && ReferenceEquals(currentBg, run))
                activeBackgroundRunsByTaskId.Remove(run.TaskId);

            foreach (var leasedPlanId in run.LeasePlanIds.ToArray())
            {
                if (activePlans.TryGetValue(leasedPlanId, out var plan))
                {
                    plan.LeasedRunIds.Remove(run.RunId);
                    CleanupFinishedPlanIfNoActiveLeasesLocked(plan);
                }
            }
            run.LeasePlanIds.Clear();
            run.MonitorTask = null;
            RecordTerminalRunAndPruneLocked(run);
        }

        run.ReadinessOrCompletionTcs.TrySetResult(terminalSnapshot);
        run.ExitCompletionTcs.TrySetResult(terminalSnapshot);
        run.DisposeCtsQuietly();
    }

    private void RecordTerminalRunAndPruneLocked(ActiveTaskRun run)
    {
        if (!run.TerminalPruneRecorded && allRuns.ContainsKey(run.RunId))
        {
            run.TerminalPruneRecorded = true;
            terminalRunOrder.Enqueue(run.RunId);
        }

        while (terminalRunOrder.Count > MaxRetainedTerminalRuns)
        {
            var oldestRunId = terminalRunOrder.Dequeue();
            if (allRuns.TryGetValue(oldestRunId, out var oldest) && oldest.Snapshot.IsTerminal)
            {
                allRuns.Remove(oldestRunId);
                oldest.DisposeCtsQuietly();
            }
        }
    }

    private TaskRunSnapshot CreateDetachedCancelSnapshot(ActiveTaskRun sharedRun)
    {
        lock (stateLock)
        {
            return sharedRun.Snapshot with
            {
                State = TaskRunState.Cancelled,
                FailureKind = TaskFailureKind.Cancelled,
                ErrorMessage = $"Waiting on shared background task '{sharedRun.Label}' was cancelled.",
            };
        }
    }

    private void CleanupFinishedPlanIfNoActiveLeasesLocked(ActivePlan plan)
    {
        if (plan.ExecutionFinished && plan.LeasedRunIds.Count == 0)
            activePlans.Remove(plan.PlanId);
    }

    private TaskRunSnapshot TransitionRun(ActiveTaskRun run, Func<TaskRunSnapshot, TaskRunSnapshot> updater)
    {
        var updated = TransitionRunLockedOrSafe(run, updater, out _);
        EmitState(updated);
        return updated;
    }

    private TaskRunSnapshot TransitionRunLockedOrSafe(
        ActiveTaskRun run,
        Func<TaskRunSnapshot, TaskRunSnapshot> updater,
        out bool changed)
    {
        lock (stateLock)
        {
            var prev = run.Snapshot;
            var next = updater(prev);
            changed = !Equals(prev, next);
            run.Snapshot = next;
            return next;
        }
    }

    private void UpdateProblemCount(ActiveTaskRun run, int count)
    {
        lock (stateLock)
        {
            if (run.Snapshot.ProblemCount != count && !run.Snapshot.IsTerminal)
                run.Snapshot = run.Snapshot with { ProblemCount = count };
        }
    }

    private void EmitState(TaskRunSnapshot snapshot)
    {
        var handler = RunStateChanged;
        if (handler is null)
            return;

        try
        {
            handler(snapshot);
        }
        catch (Exception ex)
        {
            diagnosticSink.RecordException(DiagnosticCategories.TaskRunner, "task.state.subscriber_error", ex, scopeId: snapshot.RunId);
        }
    }

    private void InvokeOutputSubscriber(string runId, string line, bool isStdErr)
    {
        var handler = OutputReceived;
        if (handler is null)
            return;

        try
        {
            handler(runId, line, isStdErr);
        }
        catch (Exception ex)
        {
            diagnosticSink.RecordException(DiagnosticCategories.TaskRunner, "task.output.subscriber_error", ex, scopeId: runId);
        }
    }

    private static async Task PumpStreamLinesAsync(
        Stream stream,
        bool isStdErr,
        Action<string, bool> onLine)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(ReadBufferSize);
        var lineBuffer = new TaskIncrementalLineBuffer();
        try
        {
            while (true)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(0, ReadBufferSize), CancellationToken.None).ConfigureAwait(false);
                if (read <= 0)
                    break;

                lineBuffer.FeedBytes(buffer.AsSpan(0, read), line => onLine(line, isStdErr));
            }
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            lineBuffer.Flush(line => onLine(line, isStdErr));
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static IReadOnlyList<TaskProblemMatcher> CompileMatchers(TaskDefinition resolved)
    {
        if (resolved.ProblemMatchers.Count == 0)
            return [];

        var list = new List<TaskProblemMatcher>(resolved.ProblemMatchers.Count);
        for (int i = 0; i < resolved.ProblemMatchers.Count; i++)
        {
            if (TaskProblemMatcher.TryCreate(resolved.ProblemMatchers[i], resolved.WorkspaceRoot, out var matcher) &&
                matcher is not null)
            {
                list.Add(matcher);
            }
        }
        return list;
    }

    private static void ResolveEffectiveBackgroundConfig(
        TaskDefinition resolved,
        out string? readyPattern,
        out string? beginsPattern,
        out string? endsPattern,
        ref bool activeOnStart)
    {
        readyPattern = resolved.BackgroundReadyPattern;
        beginsPattern = resolved.BackgroundBeginsPattern;
        endsPattern = resolved.BackgroundEndsPattern;

        for (int i = 0; i < resolved.ProblemMatchers.Count; i++)
        {
            var spec = resolved.ProblemMatchers[i];
            var bg = spec.Background;
            if (bg is null)
            {
                var lookup = spec.Name ?? spec.BaseName;
                if (!string.IsNullOrWhiteSpace(lookup))
                    TaskProblemMatcherCatalog.TryGetBuiltInBackgroundPattern(lookup, out bg);
            }

            if (bg is null)
                continue;

            activeOnStart |= bg.ActiveOnStart;
            beginsPattern ??= bg.BeginsPattern;
            endsPattern ??= bg.EndsPattern;
            readyPattern ??= bg.EndsPattern;
        }
    }

    private static bool TryCompileOptionalRegex(
        string? pattern,
        string fieldName,
        out Regex? compiled,
        out string? error)
    {
        compiled = null;
        error = null;
        if (string.IsNullOrWhiteSpace(pattern))
            return true;

        try
        {
            compiled = new Regex(pattern, RegexOptions.CultureInvariant, BackgroundPatternTimeout);
            return true;
        }
        catch (ArgumentException ex)
        {
            error = $"Invalid regular expression in '{fieldName}': {ex.Message}";
            return false;
        }
    }

    private static bool SafeIsMatch(Regex regex, string input)
    {
        try
        {
            return regex.IsMatch(input);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static TaskVariableContext BuildVariableContext(TaskDefinition task, TaskVariableContext? supplied)
    {
        if (supplied is null)
            return new TaskVariableContext(task.WorkspaceRoot);

        if (string.IsNullOrWhiteSpace(supplied.WorkspaceFolder))
            return supplied with { WorkspaceFolder = task.WorkspaceRoot };

        return supplied;
    }

    private static bool TryResolveWorkingDirectory(
        TaskDefinition resolved,
        out string? workingDirectory,
        out string? error)
    {
        workingDirectory = null;
        error = null;

        var rawCwd = string.IsNullOrWhiteSpace(resolved.WorkingDirectory)
            ? resolved.WorkspaceRoot
            : resolved.WorkingDirectory;

        if (string.IsNullOrWhiteSpace(rawCwd) || rawCwd.IndexOfAny(['\0', '\r', '\n']) >= 0)
        {
            error = "Working directory is empty or contains forbidden characters.";
            return false;
        }

        try
        {
            var candidate = Path.IsPathFullyQualified(rawCwd)
                ? Path.GetFullPath(rawCwd)
                : Path.GetFullPath(Path.Combine(resolved.WorkspaceRoot, rawCwd));

            if (!Directory.Exists(candidate))
            {
                error = $"Working directory does not exist: '{candidate}'.";
                return false;
            }

            workingDirectory = candidate;
            return true;
        }
        catch (Exception ex)
        {
            error = $"Invalid working directory: {ex.Message}";
            return false;
        }
    }

    private static readonly SearchValues<char> PowerShellQuotingChars =
        SearchValues.Create(" \t\"'&|<>`$(),");
    private static readonly SearchValues<char> CmdQuotingChars =
        SearchValues.Create(" \t\"&|<>^");
    private static readonly SearchValues<char> PowerShellEscapeChars =
        SearchValues.Create(" \t\"'&|<>`$();{},#");
    private static readonly SearchValues<char> CmdEscapeChars =
        SearchValues.Create("&|<>^()");
    private static readonly SearchValues<char> PosixEscapeChars =
        SearchValues.Create(" \t\"'\\$`&|<>();*?[]{}#~!");

    internal static bool TryBuildProcessStartInfo(
        TaskDefinition resolved,
        string workingDirectory,
        TaskExecutionOptions options,
        out ProcessStartInfo? startInfo,
        out string? error)
    {
        startInfo = null;
        error = null;

        if (string.IsNullOrWhiteSpace(resolved.Command) || resolved.Command.IndexOfAny(['\0', '\r', '\n']) >= 0)
        {
            error = $"Task '{resolved.Label}' has an empty or invalid command.";
            return false;
        }

        var psi = new ProcessStartInfo
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        if (resolved.ExecutionType == TaskExecutionType.Process)
        {
            psi.FileName = resolved.Command;
            for (int i = 0; i < resolved.Args.Count; i++)
            {
                var arg = resolved.Args[i];
                if (arg.Contains('\0'))
                {
                    error = $"Argument at index {i} contains a NUL character.";
                    return false;
                }
                psi.ArgumentList.Add(arg);
            }
        }
        else
        {
            for (int i = 0; i < resolved.Args.Count; i++)
            {
                if (resolved.Args[i].Contains('\0'))
                {
                    error = $"Argument at index {i} contains a NUL character.";
                    return false;
                }
            }

            // Only explicit TaskExecutionType.Shell invokes a platform shell.
            var shellPath = ResolveShellExecutable(resolved.ShellExecutable ?? options.DefaultShellPath);
            if (string.IsNullOrWhiteSpace(shellPath) || shellPath.IndexOfAny(['\0', '\r', '\n']) >= 0)
            {
                error = "Unable to resolve a valid shell executable for shell task.";
                return false;
            }

            var shellKind = ClassifyShellExecutable(shellPath);
            psi.FileName = shellPath;
            var shellCommand = ComposeShellCommandLine(resolved.Command, resolved.Args, shellKind, resolved.ArgQuotings);

            if (resolved.ShellArgs is { Count: > 0 })
            {
                for (int i = 0; i < resolved.ShellArgs.Count; i++)
                    psi.ArgumentList.Add(resolved.ShellArgs[i]);
                psi.ArgumentList.Add(shellCommand);
            }
            else if (shellKind == TaskShellKind.PowerShell)
            {
                psi.ArgumentList.Add("-NoProfile");
                psi.ArgumentList.Add("-Command");
                psi.ArgumentList.Add(shellCommand);
            }
            else if (shellKind == TaskShellKind.Cmd)
            {
                if (shellCommand.Contains('"'))
                {
                    // cmd.exe does not unescape Win32 CRT \" sequences produced by ArgumentList.
                    // With /s /c "...", cmd.exe strips only the outermost quotes and preserves inner quotes verbatim.
                    psi.Arguments = $"/d /s /c \"{shellCommand}\"";
                }
                else
                {
                    psi.ArgumentList.Add("/d");
                    psi.ArgumentList.Add("/c");
                    psi.ArgumentList.Add(shellCommand);
                }
            }
            else
            {
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add(shellCommand);
            }
        }

        // Apply validated task-level and option-level environment overrides on top of inherited environment.
        if (resolved.Environment is { Count: > 0 })
        {
            foreach (var (key, value) in resolved.Environment)
            {
                if (!TaskEnvironmentPolicy.IsValidName(key) ||
                    TaskEnvironmentPolicy.IsDisallowed(key) ||
                    !TaskEnvironmentPolicy.IsValidValue(value))
                {
                    error = $"Environment variable '{key}' is blocked by security policy.";
                    return false;
                }

                psi.Environment[key] = value;
            }
        }

        if (options.EnvironmentOverrides is { Count: > 0 })
        {
            foreach (var (key, value) in options.EnvironmentOverrides)
            {
                if (!TaskEnvironmentPolicy.IsValidName(key) ||
                    TaskEnvironmentPolicy.IsDisallowed(key) ||
                    !TaskEnvironmentPolicy.IsValidValue(value))
                {
                    error = $"Environment variable '{key}' is blocked by security policy.";
                    return false;
                }

                psi.Environment[key] = value;
            }
        }

        startInfo = psi;
        return true;
    }

    internal static TaskShellKind ClassifyShellExecutable(string shellExecutable)
    {
        var trimmed = shellExecutable.AsSpan().Trim().Trim('"');
        int lastSep = trimmed.LastIndexOfAny('/', '\\');
        var fileName = lastSep >= 0 ? trimmed[(lastSep + 1)..] : trimmed;
        if (fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            fileName = fileName[..^4];

        if (fileName.Equals("pwsh", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("powershell", StringComparison.OrdinalIgnoreCase))
        {
            return TaskShellKind.PowerShell;
        }

        if (fileName.Equals("cmd", StringComparison.OrdinalIgnoreCase))
        {
            return TaskShellKind.Cmd;
        }

        return TaskShellKind.Posix;
    }

    private static string ResolveShellExecutable(string? explicitShell)
    {
        if (!string.IsNullOrWhiteSpace(explicitShell))
            return explicitShell.Trim();

        if (OperatingSystem.IsWindows())
        {
            return ResolveWindowsDefaultShell(
                File.Exists,
                Environment.GetEnvironmentVariable("PATH"),
                Environment.SystemDirectory,
                Environment.GetEnvironmentVariable("COMSPEC"));
        }

        if (File.Exists("/bin/sh"))
            return "/bin/sh";
        if (File.Exists("/usr/bin/sh"))
            return "/usr/bin/sh";
        return "/bin/sh";
    }

    internal static string ResolveWindowsDefaultShell(
        Func<string, bool> fileExists,
        string? pathEnv,
        string systemDirectory,
        string? comSpec)
    {
        if (TryFindOnWindowsPath(fileExists, pathEnv, "pwsh.exe", out var pwshPath))
            return pwshPath;

        if (!string.IsNullOrWhiteSpace(systemDirectory))
        {
            var winPs = JoinWindowsPath(systemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            if (fileExists(winPs))
                return winPs;
        }

        if (TryFindOnWindowsPath(fileExists, pathEnv, "powershell.exe", out var psOnPath))
            return psOnPath;

        if (!string.IsNullOrWhiteSpace(comSpec))
        {
            var trimmedComSpec = comSpec.Trim().Trim('"');
            if (trimmedComSpec.Length > 0 && fileExists(trimmedComSpec))
                return trimmedComSpec;
        }

        return string.IsNullOrWhiteSpace(systemDirectory)
            ? "cmd.exe"
            : JoinWindowsPath(systemDirectory, "cmd.exe");
    }

    private static bool TryFindOnWindowsPath(
        Func<string, bool> fileExists,
        string? pathEnv,
        string executableName,
        out string resolvedPath)
    {
        resolvedPath = string.Empty;
        if (string.IsNullOrWhiteSpace(pathEnv))
            return false;

        var pathSpan = pathEnv.AsSpan();
        foreach (var range in pathSpan.Split(';'))
        {
            var entry = pathSpan[range].Trim().Trim('"');
            if (entry.IsEmpty)
                continue;

            var candidate = JoinWindowsPath(entry.ToString(), executableName);
            if (fileExists(candidate))
            {
                resolvedPath = candidate;
                return true;
            }
        }

        return false;
    }

    private static string JoinWindowsPath(string root, params ReadOnlySpan<string> segments)
    {
        var sb = new StringBuilder(root.Length + segments.Length * 16);
        sb.Append(root.TrimEnd('\\', '/'));
        for (int i = 0; i < segments.Length; i++)
        {
            if (sb.Length > 0)
                sb.Append('\\');
            sb.Append(segments[i].Trim('\\', '/'));
        }
        return sb.ToString();
    }

    internal static string ComposeShellCommandLine(
        string command,
        IReadOnlyList<string> args,
        TaskShellKind shellKind,
        IReadOnlyList<TaskShellQuoting>? argQuotings = null)
    {
        if (args.Count == 0)
            return command;

        var sb = new StringBuilder(command.Length + args.Count * 16);
        switch (shellKind)
        {
            case TaskShellKind.PowerShell:
                if (ShouldQuotePowerShellCommand(command))
                    sb.Append("& ").Append(QuotePowerShellStrong(command));
                else
                    sb.Append(command);

                for (int i = 0; i < args.Count; i++)
                {
                    var quoting = argQuotings is not null && i < argQuotings.Count
                        ? argQuotings[i]
                        : TaskShellQuoting.Default;
                    sb.Append(' ').Append(FormatPowerShellArg(args[i], quoting));
                }
                break;

            case TaskShellKind.Cmd:
                if (ShouldQuoteCmdCommand(command))
                    sb.Append(QuoteCmdArg(command));
                else
                    sb.Append(command);

                for (int i = 0; i < args.Count; i++)
                {
                    var quoting = argQuotings is not null && i < argQuotings.Count
                        ? argQuotings[i]
                        : TaskShellQuoting.Default;
                    sb.Append(' ').Append(FormatCmdArg(args[i], quoting));
                }
                break;

            default:
                sb.Append(NeedsPosixQuoting(command) && !HasBalancedPosixQuotes(command) && File.Exists(command)
                    ? QuotePosixArg(command)
                    : command);

                for (int i = 0; i < args.Count; i++)
                {
                    var quoting = argQuotings is not null && i < argQuotings.Count
                        ? argQuotings[i]
                        : TaskShellQuoting.Default;
                    sb.Append(' ').Append(FormatPosixArg(args[i], quoting));
                }
                break;
        }

        return sb.ToString();
    }

    private static bool ShouldQuotePowerShellCommand(string command)
    {
        if (string.IsNullOrEmpty(command) ||
            HasBalancedPowerShellQuotes(command) ||
            IsPowerShellExpressionOrOperator(command))
        {
            return false;
        }

        if (command.StartsWith("& ", StringComparison.Ordinal) ||
            command.StartsWith(". ", StringComparison.Ordinal))
        {
            return false;
        }

        if (!NeedsPowerShellQuoting(command))
            return false;

        return File.Exists(command) || LooksLikeWindowsExecutablePath(command);
    }

    private static bool ShouldQuoteCmdCommand(string command)
    {
        if (string.IsNullOrEmpty(command) || HasBalancedCmdQuotes(command) || !NeedsCmdQuoting(command))
            return false;
        return File.Exists(command) || LooksLikeWindowsExecutablePath(command);
    }

    private static bool LooksLikeWindowsExecutablePath(string value)
    {
        bool hasDriveOrUnc = (value.Length >= 3 && char.IsAsciiLetter(value[0]) && value[1] == ':' && value[2] is '\\' or '/') ||
                             value.StartsWith(@"\\", StringComparison.Ordinal);
        if (!hasDriveOrUnc)
            return false;

        return value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
               value.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
               value.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) ||
               value.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase) ||
               value.EndsWith(".com", StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatPowerShellArg(string arg, TaskShellQuoting quoting) => quoting switch
    {
        TaskShellQuoting.Strong => QuotePowerShellStrong(arg),
        TaskShellQuoting.Weak => QuotePowerShellWeak(arg),
        TaskShellQuoting.Escape => EscapePowerShellArg(arg),
        _ => FormatPowerShellDefaultArg(arg),
    };

    private static string FormatPowerShellDefaultArg(string arg)
    {
        if (arg.Length == 0)
            return "''";
        if (HasBalancedPowerShellQuotes(arg) || IsPowerShellExpressionOrOperator(arg))
            return arg;
        if (!NeedsPowerShellQuoting(arg))
            return arg;
        return QuotePowerShellStrong(arg);
    }

    private static bool NeedsPowerShellQuoting(string value) =>
        value.Length == 0 || value.AsSpan().ContainsAny(PowerShellQuotingChars);

    private static string QuotePowerShellStrong(string arg) =>
        "'" + arg.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static string QuotePowerShellWeak(string arg) =>
        "\"" + arg.Replace("`", "``", StringComparison.Ordinal).Replace("\"", "`\"", StringComparison.Ordinal) + "\"";

    private static string EscapePowerShellArg(string arg)
    {
        if (arg.Length == 0)
            return "''";
        if (!arg.AsSpan().ContainsAny(PowerShellEscapeChars))
            return arg;

        var sb = new StringBuilder(arg.Length + 8);
        for (int i = 0; i < arg.Length; i++)
        {
            char c = arg[i];
            if (PowerShellEscapeChars.Contains(c))
                sb.Append('`');
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static bool HasBalancedPowerShellQuotes(string arg)
    {
        char activeQuote = '\0';
        bool sawQuote = false;
        for (int i = 0; i < arg.Length; i++)
        {
            char c = arg[i];
            if (activeQuote == '\0')
            {
                if (c is '"' or '\'')
                {
                    activeQuote = c;
                    sawQuote = true;
                }
            }
            else if (c == activeQuote)
            {
                if (activeQuote == '\'' && i + 1 < arg.Length && arg[i + 1] == '\'')
                {
                    i++;
                    continue;
                }
                activeQuote = '\0';
            }
            else if (activeQuote == '"' && c == '`' && i + 1 < arg.Length && arg[i + 1] is '"' or '`')
            {
                i++;
            }
        }
        return sawQuote && activeQuote == '\0';
    }

    private static bool IsPowerShellExpressionOrOperator(string arg)
    {
        var trimmed = arg.AsSpan().Trim();
        if (trimmed.IsEmpty)
            return false;

        if (trimmed is ";" or "&&" or "||" or "|" or "&" or ">" or ">>" or "<" or "2>&1" or "1>&2" or "*>&1")
            return true;

        if (trimmed[0] is '>' or '<')
            return true;
        if (trimmed.Length >= 2 && (trimmed[0] is (>= '1' and <= '6') or '*') && trimmed[1] == '>')
            return true;

        if (trimmed[0] == '$' && trimmed.Length > 1 && (char.IsAsciiLetter(trimmed[1]) || trimmed[1] is '_' or '(' or '{'))
            return true;

        if (trimmed.Contains(';') ||
            trimmed.Contains('|') ||
            trimmed.Contains("&&", StringComparison.Ordinal) ||
            trimmed.Contains('{') ||
            trimmed.Contains('}') ||
            trimmed.Contains("$(", StringComparison.Ordinal))
        {
            return true;
        }

        return StartsWithPowerShellKeyword(trimmed, "if") ||
               StartsWithPowerShellKeyword(trimmed, "elseif") ||
               StartsWithPowerShellKeyword(trimmed, "else") ||
               StartsWithPowerShellKeyword(trimmed, "foreach") ||
               StartsWithPowerShellKeyword(trimmed, "for") ||
               StartsWithPowerShellKeyword(trimmed, "while") ||
               StartsWithPowerShellKeyword(trimmed, "switch") ||
               StartsWithPowerShellKeyword(trimmed, "try") ||
               StartsWithPowerShellKeyword(trimmed, "catch") ||
               StartsWithPowerShellKeyword(trimmed, "finally");
    }

    private static bool StartsWithPowerShellKeyword(ReadOnlySpan<char> value, ReadOnlySpan<char> keyword)
    {
        if (!value.StartsWith(keyword, StringComparison.OrdinalIgnoreCase))
            return false;
        if (value.Length == keyword.Length)
            return true;
        return value[keyword.Length] is ' ' or '\t' or '(' or '{';
    }

    private static string FormatCmdArg(string arg, TaskShellQuoting quoting) => quoting switch
    {
        TaskShellQuoting.Strong or TaskShellQuoting.Weak => QuoteCmdArg(arg),
        TaskShellQuoting.Escape => EscapeCmdArg(arg),
        _ => FormatCmdDefaultArg(arg),
    };

    private static string FormatCmdDefaultArg(string arg)
    {
        if (arg.Length == 0)
            return "\"\"";
        if (HasBalancedCmdQuotes(arg) || IsCmdOperator(arg))
            return arg;
        if (!NeedsCmdQuoting(arg))
            return arg;
        return QuoteCmdArg(arg);
    }

    private static bool NeedsCmdQuoting(string value) =>
        value.Length == 0 || value.AsSpan().ContainsAny(CmdQuotingChars);

    private static bool HasBalancedCmdQuotes(string arg)
    {
        int quoteCount = 0;
        for (int i = 0; i < arg.Length; i++)
        {
            if (arg[i] == '"')
                quoteCount++;
        }
        return quoteCount > 0 && (quoteCount & 1) == 0;
    }

    private static bool IsCmdOperator(string arg)
    {
        var trimmed = arg.AsSpan().Trim();
        if (trimmed.IsEmpty)
            return false;
        if (trimmed is "&&" or "||" or "&" or "|" or ">" or ">>" or "<" or "2>&1" or "1>&2")
            return true;
        if (trimmed[0] is '>' or '<')
            return true;
        return trimmed.Length >= 2 && (trimmed[0] is '1' or '2') && trimmed[1] == '>';
    }

    private static string QuoteCmdArg(string arg)
    {
        if (arg.Length == 0)
            return "\"\"";
        if (HasBalancedCmdQuotes(arg))
            return arg;
        return "\"" + arg + "\"";
    }

    private static string EscapeCmdArg(string arg)
    {
        if (arg.Length == 0)
            return "\"\"";
        if (!arg.AsSpan().ContainsAny(CmdEscapeChars))
            return arg;

        var sb = new StringBuilder(arg.Length + 8);
        for (int i = 0; i < arg.Length; i++)
        {
            char c = arg[i];
            if (CmdEscapeChars.Contains(c))
                sb.Append('^');
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static string FormatPosixArg(string arg, TaskShellQuoting quoting) => quoting switch
    {
        TaskShellQuoting.Strong => QuotePosixStrong(arg),
        TaskShellQuoting.Weak => QuotePosixWeak(arg),
        TaskShellQuoting.Escape => EscapePosixArg(arg),
        _ => FormatPosixDefaultArg(arg),
    };

    private static string FormatPosixDefaultArg(string arg)
    {
        if (arg.Length == 0)
            return "''";
        if (HasBalancedPosixQuotes(arg) || IsPosixOperator(arg))
            return arg;
        return QuotePosixArg(arg);
    }

    private static bool HasBalancedPosixQuotes(string arg)
    {
        char activeQuote = '\0';
        bool sawQuote = false;
        for (int i = 0; i < arg.Length; i++)
        {
            char c = arg[i];
            if (activeQuote == '\0')
            {
                if (c == '\\' && i + 1 < arg.Length)
                {
                    i++;
                    continue;
                }
                if (c is '"' or '\'')
                {
                    activeQuote = c;
                    sawQuote = true;
                }
            }
            else if (c == activeQuote)
            {
                activeQuote = '\0';
            }
            else if (activeQuote == '"' && c == '\\' && i + 1 < arg.Length)
            {
                i++;
            }
        }
        return sawQuote && activeQuote == '\0';
    }

    private static bool IsPosixOperator(string arg)
    {
        var trimmed = arg.AsSpan().Trim();
        if (trimmed.IsEmpty)
            return false;
        if (trimmed is ";" or "&&" or "||" or "|" or "&" or ">" or ">>" or "<" or "2>&1" or "1>&2")
            return true;
        if (trimmed[0] is '>' or '<')
            return true;
        return trimmed.Length >= 2 && (trimmed[0] is '1' or '2') && trimmed[1] == '>';
    }

    private static bool NeedsPosixQuoting(string value)
    {
        if (value.Length == 0)
            return true;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            bool safe = char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '_' or '-' or '+' or ':' or '@' or '=' or ',';
            if (!safe)
                return true;
        }
        return false;
    }

    private static string QuotePosixArg(string arg)
    {
        if (!NeedsPosixQuoting(arg))
            return arg;
        return QuotePosixStrong(arg);
    }

    private static string QuotePosixStrong(string arg) =>
        "'" + arg.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static string QuotePosixWeak(string arg)
    {
        var sb = new StringBuilder(arg.Length + 4);
        sb.Append('"');
        for (int i = 0; i < arg.Length; i++)
        {
            char c = arg[i];
            if (c is '"' or '\\' or '`')
                sb.Append('\\');
            sb.Append(c);
        }
        sb.Append('"');
        return sb.ToString();
    }

    private static string EscapePosixArg(string arg)
    {
        if (arg.Length == 0)
            return "''";
        if (!arg.AsSpan().ContainsAny(PosixEscapeChars))
            return arg;

        var sb = new StringBuilder(arg.Length + 8);
        for (int i = 0; i < arg.Length; i++)
        {
            char c = arg[i];
            if (PosixEscapeChars.Contains(c))
                sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static void TryKillProcessTree(Process proc, int pid)
    {
        // On Unix, if the child created its own process group (pgid == pid != our own pgid),
        // also signal its entire process group to catch detached grandchildren.
        if ((OperatingSystem.IsMacOS() || OperatingSystem.IsLinux()) && pid > 0)
        {
            TryKillChildProcessGroupIfIsolated(pid);
        }

        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
        }
        catch (NotSupportedException)
        {
        }
        catch (Win32Exception)
        {
        }
    }

    private static void TryKillChildProcessGroupIfIsolated(int childPid)
    {
        try
        {
            int selfPgid = OperatingSystem.IsMacOS() ? MacGetPgid(0) : LinuxGetPgid(0);
            int childPgid = OperatingSystem.IsMacOS() ? MacGetPgid(childPid) : LinuxGetPgid(childPid);

            // NEVER signal our own process group! Only signal when child is its own distinct group leader.
            if (childPgid > 0 && childPgid == childPid && childPgid != selfPgid)
            {
                const int SigKill = 9;
                if (OperatingSystem.IsMacOS())
                    _ = MacKill(-childPgid, SigKill);
                else
                    _ = LinuxKill(-childPgid, SigKill);
            }
        }
        catch (Exception)
        {
        }
    }

    [DllImport("libSystem.dylib", EntryPoint = "getpgid", SetLastError = true)]
    private static extern int MacGetPgid(int pid);

    [DllImport("libSystem.dylib", EntryPoint = "kill", SetLastError = true)]
    private static extern int MacKill(int pid, int sig);

    [DllImport("libc", EntryPoint = "getpgid", SetLastError = true)]
    private static extern int LinuxGetPgid(int pid);

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int LinuxKill(int pid, int sig);

    private static async Task AwaitProcessExitQuietlyAsync(Process proc)
    {
        try
        {
            await proc.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    private static async Task AwaitQuietlyAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    private TaskPlanExecutionResult CreateUntrustedResult(string planId, string? targetRef)
    {
        diagnosticSink.RecordEvent(
            DiagnosticCategories.TaskRunner,
            "task.plan.rejected",
            DiagnosticSeverity.Warning,
            scopeId: planId,
            errorKind: nameof(TaskFailureKind.UntrustedWorkspace));

        return new TaskPlanExecutionResult(
            PlanId: planId,
            Succeeded: false,
            FailureKind: TaskFailureKind.UntrustedWorkspace,
            ErrorMessage: "Workspace is not trusted. Executing tasks is refused until the workspace is explicitly trusted.",
            FailureChain: string.IsNullOrWhiteSpace(targetRef) ? [] : [targetRef],
            RootTaskId: null,
            RootRun: null,
            RunsByTaskId: new Dictionary<string, TaskRunSnapshot>(0, StringComparer.Ordinal),
            OrderedRuns: []);
    }

    private static void ValidateExecutionOptions(TaskExecutionOptions options)
    {
        if (options.MaxConcurrency <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxConcurrency must be >= 1.");
        if (options.BackgroundReadyTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "BackgroundReadyTimeout must be positive.");
        if (options.ProcessTerminationGracePeriod < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "ProcessTerminationGracePeriod must not be negative.");
    }

    private static string NormalizePlanId(string? planId) =>
        string.IsNullOrWhiteSpace(planId) ? $"plan-{Guid.NewGuid():N}" : planId.Trim();

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref disposed) != 0)
            throw new ObjectDisposedException(nameof(TaskRunnerService));
    }

    private sealed class ActivePlan(string planId, CancellationTokenSource? cts)
    {
        private CancellationTokenSource? activeCts = cts;

        public string PlanId { get; } = planId;
        public HashSet<string> LeasedRunIds { get; } = [with(StringComparer.Ordinal)];
        public bool IsCancelled { get; set; }
        public bool ExecutionFinished { get; private set; }

        public void MarkExecutionFinished()
        {
            ExecutionFinished = true;
            activeCts = null;
        }

        public void CancelIfActive()
        {
            var cts = Interlocked.Exchange(ref activeCts, null);
            if (cts is null)
                return;

            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private sealed class ActiveTaskRun(
        string runId,
        string taskId,
        string label,
        long generation,
        bool isBackground)
    {
        public string RunId { get; } = runId;
        public string TaskId { get; } = taskId;
        public string Label { get; } = label;
        public long Generation { get; } = generation;
        public bool IsBackground { get; } = isBackground;
        public HashSet<string> LeasePlanIds { get; } = [with(StringComparer.Ordinal)];
        public CancellationTokenSource RunCts { get; } = new();
        public TaskCompletionSource<TaskRunSnapshot> ReadinessOrCompletionTcs { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<TaskRunSnapshot> ExitCompletionTcs { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskRunSnapshot Snapshot { get; set; } = new(
            RunId: runId,
            TaskId: taskId,
            Label: label,
            Generation: generation,
            State: TaskRunState.Queued);

        public Process? Process { get; set; }
        public int? ProcessId { get; set; }
        public Task? MonitorTask { get; set; }
        public TaskFailureKind? RequestedTerminationFailure { get; set; }
        public string? RequestedTerminationMessage { get; set; }
        public int TerminationStarted;
        public bool TerminalPruneRecorded;
        private int ctsDisposed;

        public bool IsCancellationRequested
        {
            get
            {
                if (Volatile.Read(ref ctsDisposed) != 0)
                    return false;
                try
                {
                    return RunCts.IsCancellationRequested;
                }
                catch (ObjectDisposedException)
                {
                    return false;
                }
            }
        }

        public void DisposeCtsQuietly()
        {
            if (Interlocked.Exchange(ref ctsDisposed, 1) != 0)
                return;

            try
            {
                RunCts.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private sealed record NodeExecutionOutcome(
        TaskDefinition Task,
        TaskRunSnapshot? Snapshot,
        bool AllowsDependents,
        TaskFailureKind FailureKind,
        string? ErrorMessage,
        IReadOnlyList<string> FailureChain)
    {
        public static NodeExecutionOutcome Cancelled(TaskDefinition task, string message) =>
            new(task, null, false, TaskFailureKind.Cancelled, message, [task.Label]);

        public static NodeExecutionOutcome FromDependencyFailure(TaskDefinition dependent, NodeExecutionOutcome failedDep)
        {
            var chain = new List<string>(failedDep.FailureChain.Count + 1) { dependent.Label };
            chain.AddRange(failedDep.FailureChain);
            var kind = failedDep.FailureKind == TaskFailureKind.Cancelled
                ? TaskFailureKind.Cancelled
                : TaskFailureKind.DependencyFailed;
            var msg = $"Task '{dependent.Label}' did not start because dependency '{failedDep.Task.Label}' failed: {failedDep.ErrorMessage}";
            return new(dependent, null, false, kind, msg, chain);
        }
    }
}

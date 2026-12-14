using AwA.Code.Core;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.LanguageServices;
using AwA.Code.Core.Tasks;
using AwAUI.UI;

namespace AwA.Code.Desktop;

/// <summary>
/// Workspace task runner integration for <see cref="Workbench"/>: loads <c>.vscode/tasks.json</c>,
/// enforces workspace trust, runs DAG task graphs through <see cref="TaskRunnerService"/> wired directly
/// to <see cref="Workbench.DiagnosticStore"/> and the <c>"任务"</c> Output channel, exposes <c>preLaunchTask</c>
/// execution for debugging, and provides native QuickPick and status-bar indicator entry points.
/// </summary>
public sealed partial class Workbench
{
    public const string TasksOutputChannel = "任务";

    private readonly Lock tasksSync = new();
    private readonly State<IReadOnlyList<TaskRunSnapshot>> activeTaskRunsState = new((IReadOnlyList<TaskRunSnapshot>)[]);

    private TaskRunnerService? taskRunner;
    private IReadOnlyList<TaskDefinition> workspaceTasks = [];
    private IReadOnlyList<TaskParseDiagnostic> taskParseDiagnostics = [];
    private IReadOnlyList<UnsupportedTaskEntry> unsupportedWorkspaceTasks = [];
    private string? lastExecutedTaskLabel;
    private int taskServiceInitialized;
    private int taskServiceDetached;
    private int taskRunsUiSyncScheduled;

    internal State<IReadOnlyList<TaskRunSnapshot>> ActiveTaskRunsState => activeTaskRunsState;

    // =========================================================================
    // Public Reflection-Free API
    // =========================================================================

    public IReadOnlyList<TaskDefinition> WorkspaceTasks
    {
        get
        {
            lock (tasksSync)
                return workspaceTasks;
        }
    }

    public IReadOnlyList<TaskParseDiagnostic> TaskParseDiagnostics
    {
        get
        {
            lock (tasksSync)
                return taskParseDiagnostics;
        }
    }

    public IReadOnlyList<UnsupportedTaskEntry> UnsupportedWorkspaceTasks
    {
        get
        {
            lock (tasksSync)
                return unsupportedWorkspaceTasks;
        }
    }

    public IReadOnlyList<TaskRunSnapshot> ActiveTaskRuns
    {
        get
        {
            TaskRunnerService? runner;
            lock (tasksSync)
                runner = taskRunner;

            return runner is null ? [] : runner.GetActiveRuns();
        }
    }

    public string? LastExecutedTaskLabel
    {
        get
        {
            lock (tasksSync)
                return lastExecutedTaskLabel;
        }
    }

    public async Task<IReadOnlyList<TaskDefinition>> ReloadTasksAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        EnsureTaskServiceInitialized();

        if (!WindowScope.IsActive || IsTeardownStarted)
            return [];

        var capturedEpoch = WorkspaceEpoch;
        var workspaceRoots = ResolveTaskWorkspaceRoots();
        if (workspaceRoots.Count == 0)
        {
            CommitLoadedTasks(capturedEpoch, [], [], []);
            return [];
        }

        var loadedTasks = new List<TaskDefinition>();
        var loadedDiagnostics = new List<TaskParseDiagnostic>();
        var loadedUnsupported = new List<UnsupportedTaskEntry>();

        for (int i = 0; i < workspaceRoots.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var root = workspaceRoots[i];
            var tasksJsonPath = Path.Combine(root, ".vscode", "tasks.json");
            if (!File.Exists(tasksJsonPath))
                continue;

            string content;
            try
            {
                content = await File.ReadAllTextAsync(tasksJsonPath, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Diagnostics.RecordException(
                    DiagnosticCategories.TaskRunner,
                    "workbench.tasks.read_failed",
                    ex,
                    scopeId: WindowId.Value,
                    epoch: capturedEpoch,
                    anonymousTargetId: DiagnosticSanitizer.AnonymizePath(tasksJsonPath));

                loadedDiagnostics.Add(new TaskParseDiagnostic(
                    TaskParseDiagnosticSeverity.Error,
                    TaskParseDiagnosticCode.SyntaxError,
                    $"无法读取 .vscode/tasks.json: {ex.Message}"));
                continue;
            }

            var parsed = TasksJsonParser.Parse(
                content,
                root,
                anonymousSourceId: DiagnosticSanitizer.AnonymizePath(tasksJsonPath));

            loadedTasks.AddRange(parsed.Tasks);
            loadedDiagnostics.AddRange(parsed.Diagnostics);
            loadedUnsupported.AddRange(parsed.UnsupportedTasks);
        }

        if (!WindowScope.IsActive || IsTeardownStarted || WorkspaceEpoch != capturedEpoch)
            return WorkspaceTasks;

        IReadOnlyList<TaskDefinition> tasksSnapshot = loadedTasks.Count == 0 ? [] : loadedTasks.AsReadOnly();
        IReadOnlyList<TaskParseDiagnostic> diagnosticsSnapshot = loadedDiagnostics.Count == 0 ? [] : loadedDiagnostics.AsReadOnly();
        IReadOnlyList<UnsupportedTaskEntry> unsupportedSnapshot = loadedUnsupported.Count == 0 ? [] : loadedUnsupported.AsReadOnly();

        CommitLoadedTasks(capturedEpoch, tasksSnapshot, diagnosticsSnapshot, unsupportedSnapshot);

        if (diagnosticsSnapshot.Count > 0)
        {
            for (int i = 0; i < diagnosticsSnapshot.Count; i++)
            {
                var d = diagnosticsSnapshot[i];
                var prefix = d.Severity == TaskParseDiagnosticSeverity.Error ? "[错误]" : "[警告]";
                var taskTag = string.IsNullOrWhiteSpace(d.TaskLabel) ? string.Empty : $" ({d.TaskLabel})";
                AppendOutputLine(TasksOutputChannel, $"tasks.json {prefix}{taskTag}: {d.Message}");
            }
        }

        Diagnostics.RecordEvent(
            DiagnosticCategories.TaskRunner,
            "workbench.tasks.reloaded",
            AwA.Code.Core.Foundation.DiagnosticSeverity.Info,
            scopeId: WindowId.Value,
            epoch: capturedEpoch,
            count: tasksSnapshot.Count);

        return tasksSnapshot;
    }

    public async Task<TaskPlanExecutionResult> RunTaskByLabelAsync(string label, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(label))
            return CreateFailedTaskPlanResult(TaskFailureKind.InvalidConfiguration, "任务名称不能为空。", targetLabel: null);

        var trimmedLabel = label.Trim();
        if (!IsWorkspaceTrusted)
            return RejectUntrustedTaskExecution(trimmedLabel);

        if (!WindowScope.IsActive || IsTeardownStarted)
            return CreateFailedTaskPlanResult(TaskFailureKind.Cancelled, "工作台窗口正在关闭，已取消任务执行。", trimmedLabel);

        var catalog = await ReloadTasksAsync(ct).ConfigureAwait(false);
        var target = FindTaskByLabelOrId(catalog, trimmedLabel);
        if (target is null)
            return CreateMissingOrUnsupportedTaskResult(trimmedLabel);

        return await RunResolvedTaskCoreAsync(catalog, target, ct).ConfigureAwait(false);
    }

    public async Task<TaskPlanExecutionResult> RunDefaultBuildTaskAsync(CancellationToken ct = default)
    {
        if (!IsWorkspaceTrusted)
            return RejectUntrustedTaskExecution("默认生成任务");

        if (!WindowScope.IsActive || IsTeardownStarted)
            return CreateFailedTaskPlanResult(TaskFailureKind.Cancelled, "工作台窗口正在关闭，已取消任务执行。", "默认生成任务");

        var catalog = await ReloadTasksAsync(ct).ConfigureAwait(false);
        var buildTask = SelectDefaultBuildTask(catalog, out var selectionError);
        if (buildTask is null)
        {
            var message = selectionError ?? "未在 .vscode/tasks.json 中找到默认生成任务。";
            AppendOutputLine(TasksOutputChannel, $"> {message}");
            return CreateFailedTaskPlanResult(TaskFailureKind.InvalidConfiguration, message, targetLabel: null);
        }

        return await RunResolvedTaskCoreAsync(catalog, buildTask, ct).ConfigureAwait(false);
    }

    public Task<TaskPlanExecutionResult?> ReRunLastTaskAsync(CancellationToken ct = default)
    {
        string? lastLabel;
        lock (tasksSync)
            lastLabel = lastExecutedTaskLabel;

        if (string.IsNullOrWhiteSpace(lastLabel))
            return Task.FromResult<TaskPlanExecutionResult?>(null);

        return ReRunLastTaskCoreAsync(lastLabel, ct);
    }

    public async Task TerminateActiveTasksAsync(CancellationToken ct = default)
    {
        TaskRunnerService? runner;
        lock (tasksSync)
            runner = taskRunner;

        if (runner is null)
            return;

        var active = runner.GetActiveRuns();
        if (active.Count == 0)
        {
            ScheduleTaskRunsUiSync();
            return;
        }

        var cancelTasks = new Task<bool>[active.Count];
        for (int i = 0; i < active.Count; i++)
            cancelTasks[i] = runner.CancelRunAsync(active[i].RunId, ct);

        await Task.WhenAll(cancelTasks).ConfigureAwait(false);

        AppendOutputLine(TasksOutputChannel, $"> 已终止 {active.Count} 个运行中的任务。");
        ScheduleTaskRunsUiSync();
    }

    /// <summary>
    /// Executes a workspace task as a debugger <c>preLaunchTask</c>.
    /// Returns <c>true</c> when a normal task succeeds or a background task reaches <see cref="TaskRunState.Ready"/>;
    /// returns <c>false</c> on failure, cancellation, missing task, or untrusted workspace.
    /// </summary>
    public async Task<bool> RunPreLaunchTaskAsync(string taskLabel, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(taskLabel))
            return false;

        if (!IsWorkspaceTrusted)
        {
            _ = RejectUntrustedTaskExecution(taskLabel.Trim());
            return false;
        }

        try
        {
            var result = await RunTaskByLabelAsync(taskLabel, ct).ConfigureAwait(false);
            if (!result.Succeeded || result.RootRun is null)
                return false;

            return result.RootRun.State is TaskRunState.Succeeded or TaskRunState.Ready;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    // =========================================================================
    // Internal Hooks for Wave 8 Shell Wiring & TasksView
    // =========================================================================

    internal void InitializeTaskService() =>
        EnsureTaskServiceInitialized();

    internal void DetachTaskServiceOnTeardown()
    {
        if (Interlocked.Exchange(ref taskServiceDetached, 1) != 0)
            return;

        TaskRunnerService? runner;
        lock (tasksSync)
            runner = taskRunner;

        if (runner is not null)
        {
            runner.OutputReceived -= OnTaskRunnerOutputReceived;
            runner.RunStateChanged -= OnTaskRunnerStateChanged;
        }

        if (uiDispatcher.CheckAccess() && activeTaskRunsState.Peek().Count > 0)
            activeTaskRunsState.Value = [];
    }

    internal void OnTasksWorkspaceChanged()
    {
        lock (tasksSync)
        {
            workspaceTasks = [];
            taskParseDiagnostics = [];
            unsupportedWorkspaceTasks = [];
            lastExecutedTaskLabel = null;
        }

        ScheduleTaskRunsUiSync();

        if (WindowScope.IsActive && !IsTeardownStarted)
        {
            Tasks.Track(
                DiagnosticCategories.TaskRunner,
                "workbench.tasks.workspace_reset",
                TerminateActiveTasksSafeAsync(),
                WorkspaceEpoch);
        }
    }

    internal void OpenRunTaskQuickPickOnUi()
    {
        EnsureTaskServiceInitialized();
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive || IsTeardownStarted)
            return;

        if (!IsWorkspaceTrusted)
        {
            OpenWorkspaceTrustPromptOnUi(
                actionReason: "运行工作区任务 (.vscode/tasks.json) 需要受信任的工作区。",
                onTrustedAction: OpenRunTaskQuickPickOnUi);
            return;
        }

        Tasks.Track(
            DiagnosticCategories.TaskRunner,
            "workbench.tasks.quickpick",
            OpenRunTaskQuickPickCoreAsync(),
            WorkspaceEpoch);
    }

    internal void TriggerRunDefaultBuildTaskFromUi()
    {
        EnsureTaskServiceInitialized();
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive || IsTeardownStarted)
            return;

        if (!IsWorkspaceTrusted)
        {
            OpenWorkspaceTrustPromptOnUi(
                actionReason: "运行工作区任务 (.vscode/tasks.json) 需要受信任的工作区。",
                onTrustedAction: TriggerRunDefaultBuildTaskFromUi);
            return;
        }

        Tasks.Track(
            DiagnosticCategories.TaskRunner,
            "workbench.tasks.build_ui",
            RunDefaultBuildTaskAsync(),
            WorkspaceEpoch);
    }

    internal Node BuildStatusBarTaskIndicator()
    {
        EnsureTaskServiceInitialized();
        return new StatusBarTaskIndicator(this);
    }

    internal void HandleStatusBarTaskIndicatorClickOnUi()
    {
        EnsureTaskServiceInitialized();
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive || IsTeardownStarted)
            return;

        Tasks.Track(
            DiagnosticCategories.TaskRunner,
            "workbench.tasks.status_menu",
            OpenActiveTaskMenuQuickPickCoreAsync(),
            WorkspaceEpoch);
    }

    // =========================================================================
    // Private Implementation
    // =========================================================================

    private TaskRunnerService EnsureTaskServiceInitialized()
    {
        TaskRunnerService? existing;
        lock (tasksSync)
            existing = taskRunner;

        if (existing is not null)
            return existing;

        lock (tasksSync)
        {
            if (taskRunner is not null)
                return taskRunner;

            var created = new TaskRunnerService(DiagnosticStore, Diagnostics);
            if (Volatile.Read(ref taskServiceDetached) == 0)
            {
                created.OutputReceived += OnTaskRunnerOutputReceived;
                created.RunStateChanged += OnTaskRunnerStateChanged;
            }

            taskRunner = created;
        }

        if (Interlocked.Exchange(ref taskServiceInitialized, 1) == 0)
        {
            WindowScope.RegisterAsyncDisposable(new TaskServiceAsyncDisposable(this), "task_service");
        }

        return taskRunner;
    }

    private async Task<TaskPlanExecutionResult?> ReRunLastTaskCoreAsync(string lastLabel, CancellationToken ct) =>
        await RunTaskByLabelAsync(lastLabel, ct).ConfigureAwait(false);

    private async Task<TaskPlanExecutionResult> RunResolvedTaskCoreAsync(
        IReadOnlyList<TaskDefinition> catalog,
        TaskDefinition targetTask,
        CancellationToken ct)
    {
        // Re-verify trust strictly before launching any child process.
        if (!IsWorkspaceTrusted)
            return RejectUntrustedTaskExecution(targetTask.Label);

        var runner = EnsureTaskServiceInitialized();

        lock (tasksSync)
            lastExecutedTaskLabel = targetTask.Label;

        var varContext = await CaptureTaskVariableContextAsync(targetTask.WorkspaceRoot, ct).ConfigureAwait(false);

        AppendOutputLine(TasksOutputChannel, $"> 正在执行任务: {targetTask.Label}");
        if (targetTask.RevealKind == TaskRevealKind.Always)
            RevealTaskOutputPanelIfAlive();

        var planId = $"wb-task-{Guid.NewGuid():N}";
        var execOptions = new TaskExecutionOptions
        {
            IsWorkspaceTrusted = IsWorkspaceTrusted,
            PlanId = planId,
            VariableContext = varContext,
            ReuseRunningBackgroundTasks = true,
        };

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, WindowScope.LifetimeToken);

        TaskPlanExecutionResult result;
        try
        {
            result = await runner.RunTaskAsync(catalog, targetTask.Id, execOptions, linkedCts.Token).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            result = CreateFailedTaskPlanResult(TaskFailureKind.Cancelled, "任务引擎已释放，已取消执行。", targetTask.Label);
        }

        LogTaskPlanCompletion(targetTask, result);

        int totalProblems = 0;
        for (int i = 0; i < result.OrderedRuns.Count; i++)
            totalProblems += result.OrderedRuns[i].ProblemCount;

        if (targetTask.RevealKind == TaskRevealKind.Silent && (!result.Succeeded || totalProblems > 0))
            RevealTaskOutputPanelIfAlive();

        ScheduleTaskRunsUiSync();
        return result;
    }

    private async Task OpenRunTaskQuickPickCoreAsync()
    {
        try
        {
            var tasks = await ReloadTasksAsync(WindowScope.LifetimeToken).ConfigureAwait(false);
            var activeRuns = ActiveTaskRuns;
            var unsupported = UnsupportedWorkspaceTasks;

            var items = TasksView.BuildRunTaskQuickPickItems(tasks, activeRuns, unsupported, out var actionsByHandle);
            var options = new ExtensionQuickPickOptions(
                Title: "运行任务",
                PlaceHolder: "选择要运行的任务（.vscode/tasks.json）",
                MatchOnDescription: true,
                MatchOnDetail: true);

            var pickResult = await ShowQuickPickAsync(
                options,
                Task.FromResult(items),
                WindowScope.LifetimeToken).ConfigureAwait(false);

            if (!pickResult.Accepted || pickResult.SelectedHandle is not { } handle)
                return;

            if (actionsByHandle.TryGetValue(handle, out var action))
                await ExecuteQuickPickActionAsync(action, WindowScope.LifetimeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(DiagnosticCategories.TaskRunner, "workbench.tasks.quickpick_failed", ex, WindowId.Value, WorkspaceEpoch);
            Post(() => error.Value = $"运行任务选择失败: {ex.Message}");
        }
    }

    private async Task OpenActiveTaskMenuQuickPickCoreAsync()
    {
        try
        {
            var activeRuns = ActiveTaskRuns;
            var items = TasksView.BuildActiveTaskMenuQuickPickItems(activeRuns, out var actionsByHandle);
            var options = new ExtensionQuickPickOptions(
                Title: "活动任务",
                PlaceHolder: "选择查看输出、查看问题或终止运行中的任务",
                MatchOnDescription: true,
                MatchOnDetail: true);

            var pickResult = await ShowQuickPickAsync(
                options,
                Task.FromResult(items),
                WindowScope.LifetimeToken).ConfigureAwait(false);

            if (!pickResult.Accepted || pickResult.SelectedHandle is not { } handle)
                return;

            if (actionsByHandle.TryGetValue(handle, out var action))
                await ExecuteQuickPickActionAsync(action, WindowScope.LifetimeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(DiagnosticCategories.TaskRunner, "workbench.tasks.status_menu_failed", ex, WindowId.Value, WorkspaceEpoch);
            Post(() => error.Value = $"任务操作失败: {ex.Message}");
        }
    }

    private async Task ExecuteQuickPickActionAsync(TaskQuickPickAction action, CancellationToken ct)
    {
        switch (action.Kind)
        {
            case TaskQuickPickActionKind.RunTask when !string.IsNullOrWhiteSpace(action.TaskLabel):
                await RunTaskByLabelAsync(action.TaskLabel!, ct).ConfigureAwait(false);
                break;

            case TaskQuickPickActionKind.ReloadTasks:
                await ReloadTasksAsync(ct).ConfigureAwait(false);
                break;

            case TaskQuickPickActionKind.RevealTaskOutput:
                RevealTaskOutputPanelIfAlive();
                break;

            case TaskQuickPickActionKind.OpenProblemsPanel:
                if (uiDispatcher.IsAlive && !IsTeardownStarted)
                    OpenBottomPanelTab(ProblemsBottomPanelTabId);
                break;

            case TaskQuickPickActionKind.TerminateSingleRun when !string.IsNullOrWhiteSpace(action.RunId):
            {
                TaskRunnerService? runner;
                lock (tasksSync)
                    runner = taskRunner;
                if (runner is not null && await runner.CancelRunAsync(action.RunId!, ct).ConfigureAwait(false))
                {
                    AppendOutputLine(TasksOutputChannel, $"> 已终止任务: {action.TaskLabel ?? action.RunId}");
                    ScheduleTaskRunsUiSync();
                }
                break;
            }

            case TaskQuickPickActionKind.TerminateAllRuns:
                await TerminateActiveTasksAsync(ct).ConfigureAwait(false);
                break;

            case TaskQuickPickActionKind.OpenRunTaskPicker:
                Post(OpenRunTaskQuickPickOnUi);
                break;
        }
    }

    private TaskPlanExecutionResult RejectUntrustedTaskExecution(string targetLabel)
    {
        var message = $"已拒绝执行任务“{targetLabel}”：当前工作区不受信任，未启动任何子进程。";
        AppendOutputLine(TasksOutputChannel, $"> {message}");

        Diagnostics.RecordEvent(
            DiagnosticCategories.TaskRunner,
            "workbench.task.rejected_untrusted",
            AwA.Code.Core.Foundation.DiagnosticSeverity.Warning,
            scopeId: WindowId.Value,
            epoch: WorkspaceEpoch,
            errorKind: nameof(TaskFailureKind.UntrustedWorkspace));

        if (uiDispatcher.IsAlive && !IsTeardownStarted)
            Post(() => error.Value = message);

        return CreateFailedTaskPlanResult(TaskFailureKind.UntrustedWorkspace, message, targetLabel);
    }

    private TaskPlanExecutionResult CreateMissingOrUnsupportedTaskResult(string label)
    {
        UnsupportedTaskEntry? unsupportedMatch = null;
        lock (tasksSync)
        {
            for (int i = 0; i < unsupportedWorkspaceTasks.Count; i++)
            {
                if (string.Equals(unsupportedWorkspaceTasks[i].Label, label, StringComparison.Ordinal))
                {
                    unsupportedMatch = unsupportedWorkspaceTasks[i];
                    break;
                }
            }
        }

        if (unsupportedMatch is not null)
        {
            var reason = $"任务“{label}”不受支持：{unsupportedMatch.Reason}";
            AppendOutputLine(TasksOutputChannel, $"> {reason}");
            return CreateFailedTaskPlanResult(TaskFailureKind.UnsupportedTask, reason, label);
        }

        var missingMsg = $"未在 .vscode/tasks.json 中找到任务“{label}”。";
        AppendOutputLine(TasksOutputChannel, $"> {missingMsg}");
        return CreateFailedTaskPlanResult(TaskFailureKind.GraphError, missingMsg, label);
    }

    private static TaskPlanExecutionResult CreateFailedTaskPlanResult(
        TaskFailureKind failureKind,
        string errorMessage,
        string? targetLabel) =>
        new(
            PlanId: $"wb-task-rejected-{Guid.NewGuid():N}",
            Succeeded: false,
            FailureKind: failureKind,
            ErrorMessage: errorMessage,
            FailureChain: string.IsNullOrWhiteSpace(targetLabel) ? [] : [targetLabel],
            RootTaskId: null,
            RootRun: null,
            RunsByTaskId: new Dictionary<string, TaskRunSnapshot>(0, StringComparer.Ordinal),
            OrderedRuns: []);

    private void LogTaskPlanCompletion(TaskDefinition targetTask, TaskPlanExecutionResult result)
    {
        if (result.Succeeded)
        {
            if (result.RootRun?.State == TaskRunState.Ready)
            {
                AppendOutputLine(TasksOutputChannel, $"> 后台任务“{targetTask.Label}”已就绪（继续在后台运行）。");
            }
            else
            {
                var code = result.RootRun?.ExitCode ?? 0;
                AppendOutputLine(TasksOutputChannel, $"> 任务“{targetTask.Label}”已完成（退出码 {code}）。");
            }
        }
        else if (result.FailureKind == TaskFailureKind.Cancelled)
        {
            AppendOutputLine(TasksOutputChannel, $"> 任务“{targetTask.Label}”已取消。");
        }
        else
        {
            var reason = string.IsNullOrWhiteSpace(result.ErrorMessage)
                ? result.FailureKind.ToString()
                : result.ErrorMessage;
            AppendOutputLine(TasksOutputChannel, $"> 任务“{targetTask.Label}”失败：{reason}");
        }
    }

    private async Task<TaskVariableContext> CaptureTaskVariableContextAsync(string workspaceRoot, CancellationToken ct)
    {
        (string? ActiveFile, int? LineNumber) CaptureOnUi()
        {
            var tab = current.Peek();
            if (tab is null || tab.Session.IsDisposed)
                return (null, null);

            var (line, _) = GetActiveSelectionStartPositionOnUi(tab);
            return (tab.Document.Path, line);
        }

        (string? activeFile, int? lineNumber) editorContext;
        if (uiDispatcher.CheckAccess() || !uiDispatcher.IsAlive)
        {
            editorContext = CaptureOnUi();
        }
        else
        {
            try
            {
                editorContext = await InvokeOnUiAsync(CaptureOnUi, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                editorContext = (null, null);
            }
        }

        return new TaskVariableContext(
            WorkspaceFolder: workspaceRoot,
            ActiveFile: editorContext.activeFile,
            LineNumber: editorContext.lineNumber);
    }

    private void RevealTaskOutputPanelIfAlive()
    {
        if (!uiDispatcher.IsAlive || IsTeardownStarted)
            return;

        SelectOutputChannel(TasksOutputChannel);
        OpenBottomPanelTab(OutputBottomPanelTabId);
    }

    private void CommitLoadedTasks(
        long expectedEpoch,
        IReadOnlyList<TaskDefinition> tasks,
        IReadOnlyList<TaskParseDiagnostic> diagnostics,
        IReadOnlyList<UnsupportedTaskEntry> unsupported)
    {
        lock (tasksSync)
        {
            if (WorkspaceEpoch != expectedEpoch)
                return;

            workspaceTasks = tasks;
            taskParseDiagnostics = diagnostics;
            unsupportedWorkspaceTasks = unsupported;
        }
    }

    private IReadOnlyList<string> ResolveTaskWorkspaceRoots()
    {
        var roots = new List<string>();
        HashSet<string> seenRealPaths = [with(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase)];

        void TryAddRoot(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
                return;

            var dir = Directory.Exists(candidate) ? candidate : Path.GetDirectoryName(candidate);
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                return;

            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
            var realKey = LanguageServerConfigParser.NormalizePathWithRealTarget(full);
            if (seenRealPaths.Add(realKey))
                roots.Add(full);
        }

        TryAddRoot(WorkspaceFolderPath);
        TryAddRoot(WorkspaceScope?.WorkspaceRootPath);

        var configFolders = ConfigurationSnapshot.WorkspaceFolders;
        for (int i = 0; i < configFolders.Count; i++)
            TryAddRoot(configFolders[i].FullPath);

        if (roots.Count == 0)
            TryAddRoot(initialPath);

        return roots;
    }

    private static TaskDefinition? FindTaskByLabelOrId(IReadOnlyList<TaskDefinition> catalog, string labelOrId)
    {
        for (int i = 0; i < catalog.Count; i++)
        {
            if (string.Equals(catalog[i].Label, labelOrId, StringComparison.Ordinal))
                return catalog[i];
        }

        for (int i = 0; i < catalog.Count; i++)
        {
            if (string.Equals(catalog[i].Id, labelOrId, StringComparison.Ordinal))
                return catalog[i];
        }

        return null;
    }

    private static TaskDefinition? SelectDefaultBuildTask(IReadOnlyList<TaskDefinition> catalog, out string? errorMessage)
    {
        errorMessage = null;
        TaskDefinition? singleBuild = null;
        int buildCount = 0;

        for (int i = 0; i < catalog.Count; i++)
        {
            var task = catalog[i];
            if (task.Group != TaskGroupKind.Build)
                continue;

            if (task.IsDefaultGroup)
                return task;

            singleBuild = task;
            buildCount++;
        }

        if (buildCount == 1)
            return singleBuild;

        errorMessage = buildCount == 0
            ? "未在 .vscode/tasks.json 中找到生成任务（group: \"build\"）。"
            : $"检测到 {buildCount} 个生成任务，但均未设置 isDefault: true，请通过“运行任务”选择。";
        return null;
    }

    private void OnTaskRunnerOutputReceived(string runId, string line, bool isStdErr)
    {
        if (Volatile.Read(ref taskServiceDetached) != 0 || IsTeardownStarted)
            return;

        AppendOutputLine(TasksOutputChannel, line);
    }

    private void OnTaskRunnerStateChanged(TaskRunSnapshot snapshot)
    {
        if (Volatile.Read(ref taskServiceDetached) != 0 || IsTeardownStarted)
            return;

        ScheduleTaskRunsUiSync();
    }

    private void ScheduleTaskRunsUiSync()
    {
        if (Volatile.Read(ref taskServiceDetached) != 0 || IsTeardownStarted)
            return;

        if (uiDispatcher.CheckAccess())
        {
            SyncTaskRunsStateOnUi();
            return;
        }

        if (!uiDispatcher.IsAlive)
            return;

        if (Interlocked.Exchange(ref taskRunsUiSyncScheduled, 1) != 0)
            return;

        if (!uiDispatcher.TryPost(
            SyncTaskRunsStateOnUi,
            expectedEpoch: null,
            category: DiagnosticCategories.TaskRunner,
            operationName: "tasks.runs.sync"))
        {
            Interlocked.Exchange(ref taskRunsUiSyncScheduled, 0);
        }
    }

    private void SyncTaskRunsStateOnUi()
    {
        Interlocked.Exchange(ref taskRunsUiSyncScheduled, 0);
        if (Volatile.Read(ref taskServiceDetached) != 0 || IsTeardownStarted)
            return;

        var active = ActiveTaskRuns;
        activeTaskRunsState.Value = active;
    }

    private async Task TerminateActiveTasksSafeAsync()
    {
        try
        {
            await TerminateActiveTasksAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(DiagnosticCategories.TaskRunner, "workbench.tasks.terminate_failed", ex, WindowId.Value, WorkspaceEpoch);
        }
    }

    private async ValueTask DisposeTaskServiceAsync()
    {
        DetachTaskServiceOnTeardown();

        TaskRunnerService? runner;
        lock (tasksSync)
        {
            runner = taskRunner;
            taskRunner = null;
        }

        if (runner is not null)
            await runner.DisposeAsync().ConfigureAwait(false);
    }

    private sealed class TaskServiceAsyncDisposable(Workbench owner) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => owner.DisposeTaskServiceAsync();
    }
}

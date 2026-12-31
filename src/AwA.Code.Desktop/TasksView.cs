using System.Globalization;
using AwA.Arc;
using AwA.Code.Core;
using AwA.Code.Core.Tasks;
using AwAUI;
using AwAUI.UI;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

internal enum TaskQuickPickActionKind
{
    RunTask = 0,
    ReloadTasks = 1,
    RevealTaskOutput = 2,
    OpenProblemsPanel = 3,
    TerminateSingleRun = 4,
    TerminateAllRuns = 5,
    OpenRunTaskPicker = 6,
}

internal sealed record TaskQuickPickAction(
    TaskQuickPickActionKind Kind,
    string? TaskLabel = null,
    string? RunId = null);

/// <summary>
/// Compact flat status-bar indicator for active <see cref="Workbench"/> task runs.
/// Renders <c>wb-hidden</c> when zero tasks are active, and matches <c>StatusBarGitBranchButton</c>
/// / <c>StatusBarProblemsButton</c> inline height and density when one or more tasks are running or ready.
/// </summary>
internal sealed partial class StatusBarTaskIndicator(Workbench owner) : Component
{
    private Workbench owner = owner;

    protected override bool CanAdoptProps(Component other) =>
        other is StatusBarTaskIndicator i && ReferenceEquals(owner, i.owner);

    protected override void AdoptProps(Component other) =>
        owner = ((StatusBarTaskIndicator)other).owner;

    protected override Node Build()
    {
        var activeRuns = owner.ActiveTaskRunsState.Value;
        if (activeRuns.Count == 0)
        {
            var hidden = new Div { Class = "wb-hidden" };
            hidden.Attributes["data-slot"] = "status-tasks-empty";
            return hidden;
        }

        var (labelText, tooltip, hasInProgress) = TasksView.FormatStatusBarSummary(owner, activeRuns);
        var icon = hasInProgress ? ArcIcons.LoaderCircle : ArcIcons.Play;

        var button = Workbench.ActionButton(
            tooltip,
            "wb-changes wb-status-tasks",
            owner.HandleStatusBarTaskIndicatorClickOnUi,
            Workbench.Glyph(icon, 13, spin: hasInProgress),
            new Text(labelText) { Class = "wb-truncate" });

        button.Style = "height:100%;padding:0 6px;gap:5px;font-size:12px;color:#cccccc;max-width:220px;";
        button.Attributes["data-slot"] = "status-tasks";
        button.Attributes["data-active-count"] = activeRuns.Count.ToString(CultureInfo.InvariantCulture);
        button.Attributes["data-task-label"] = activeRuns[0].Label;
        button.Attributes["data-running"] = hasInProgress ? "true" : "false";
        return button;
    }
}

/// <summary>
/// Presentation helpers and flat row / QuickPick builders for workspace tasks.
/// Strictly avoids card containers and aligns with VS Code Dark Modern workbench styling.
/// </summary>
internal static class TasksView
{
    internal static (string LabelText, string Tooltip, bool HasInProgress) FormatStatusBarSummary(
        Workbench owner,
        IReadOnlyList<TaskRunSnapshot> activeRuns)
    {
        if (activeRuns.Count == 0)
            return (string.Empty, string.Empty, false);

        bool hasInProgress = false;
        for (int i = 0; i < activeRuns.Count; i++)
        {
            if (activeRuns[i].State is TaskRunState.Queued or TaskRunState.Starting or TaskRunState.Running)
            {
                hasInProgress = true;
                break;
            }
        }

        if (activeRuns.Count == 1)
        {
            var run = activeRuns[0];
            var stateText = FormatRunStateLabel(owner, run.State);
            var labelText = run.State == TaskRunState.Ready
                ? $"{run.Label} ({stateText})"
                : run.Label;
            var tooltip = owner.L("tasks.active", run.Label, stateText);
            return (labelText, tooltip, hasInProgress);
        }

        var countText = activeRuns.Count.ToString(CultureInfo.InvariantCulture);
        var names = string.Join(owner.L("taskRun.listSeparator"), activeRuns.Select(static r => r.Label));
        var summaryText = owner.L("tasks.runningCount", countText);
        var multiTooltip = owner.L("tasks.activeMultiple", countText, names);
        return (summaryText, multiTooltip, hasInProgress);
    }

    internal static string FormatGroupBadge(Workbench owner, TaskDefinition task) => task.Group switch
    {
        TaskGroupKind.Build when task.IsDefaultGroup => owner.L("tasks.defaultBuild"),
        TaskGroupKind.Build => owner.L("tasks.build"),
        TaskGroupKind.Test when task.IsDefaultGroup => owner.L("tasks.defaultTest"),
        TaskGroupKind.Test => owner.L("tasks.test"),
        _ => string.Empty,
    };

    internal static string FormatRunStateLabel(Workbench owner, TaskRunState state) => state switch
    {
        TaskRunState.Queued => owner.L("tasks.stateQueued"),
        TaskRunState.Starting => owner.L("tasks.stateStarting"),
        TaskRunState.Running => owner.L("tasks.stateRunning"),
        TaskRunState.Ready => owner.L("tasks.stateReady"),
        TaskRunState.Succeeded => owner.L("tasks.stateSucceeded"),
        TaskRunState.Failed => owner.L("tasks.stateFailed"),
        TaskRunState.Cancelled => owner.L("tasks.stateCancelled"),
        _ => state.ToString(),
    };

    internal static string FormatTaskDescription(Workbench owner, TaskDefinition task, TaskRunSnapshot? activeRun)
    {
        List<string> parts = [];
        var groupBadge = FormatGroupBadge(owner, task);
        if (!string.IsNullOrEmpty(groupBadge))
            parts.Add(groupBadge);

        if (task.IsBackground)
            parts.Add(owner.L("tasks.background"));

        if (activeRun is not null && !activeRun.IsTerminal)
            parts.Add(FormatRunStateLabel(owner, activeRun.State));

        return parts.Count == 0 ? string.Empty : string.Join(" ", parts);
    }

    internal static string FormatTaskDetail(Workbench owner, TaskDefinition task)
    {
        if (!string.IsNullOrWhiteSpace(task.Detail))
            return task.Detail!;

        if (task.IsCompound)
            return owner.L("tasks.compoundDependencies", string.Join(", ", task.DependsOn));

        var typeLabel = task.ExecutionType == TaskExecutionType.Shell ? "shell" : "process";
        var cmdSummary = task.Args.Count > 0
            ? $"{task.Command} {string.Join(' ', task.Args)}"
            : task.Command;
        return $"{typeLabel}: {cmdSummary}";
    }

    internal static IReadOnlyList<ExtensionQuickPickItem> BuildRunTaskQuickPickItems(
        Workbench owner,
        IReadOnlyList<TaskDefinition> tasks,
        IReadOnlyList<TaskRunSnapshot> activeRuns,
        IReadOnlyList<UnsupportedTaskEntry> unsupportedTasks,
        out Dictionary<int, TaskQuickPickAction> actionsByHandle)
    {
        actionsByHandle = new Dictionary<int, TaskQuickPickAction>();
        var items = new List<ExtensionQuickPickItem>();
        int nextHandle = 1;

        var activeByTaskId = new Dictionary<string, TaskRunSnapshot>(StringComparer.Ordinal);
        for (int i = 0; i < activeRuns.Count; i++)
        {
            var run = activeRuns[i];
            if (!run.IsTerminal)
                activeByTaskId[run.TaskId] = run;
        }

        if (tasks.Count > 0)
        {
            items.Add(new ExtensionQuickPickItem(null, owner.L("tasks.workspaceTasks"), IsSeparator: true));
            for (int i = 0; i < tasks.Count; i++)
            {
                var task = tasks[i];
                activeByTaskId.TryGetValue(task.Id, out var running);
                int handle = nextHandle++;
                actionsByHandle[handle] = new TaskQuickPickAction(TaskQuickPickActionKind.RunTask, TaskLabel: task.Label);

                var desc = FormatTaskDescription(owner, task, running);
                var detail = FormatTaskDetail(owner, task);
                items.Add(new ExtensionQuickPickItem(
                    Handle: handle,
                    Label: task.Label,
                    Description: string.IsNullOrEmpty(desc) ? null : desc,
                    Detail: detail));
            }
        }
        else
        {
            int reloadHandle = nextHandle++;
            actionsByHandle[reloadHandle] = new TaskQuickPickAction(TaskQuickPickActionKind.ReloadTasks);
            var detail = unsupportedTasks.Count > 0
                ? owner.L("tasks.unsupported", unsupportedTasks.Count.ToString(CultureInfo.InvariantCulture))
                : owner.L("tasks.createConfig");

            items.Add(new ExtensionQuickPickItem(
                Handle: reloadHandle,
                Label: owner.L("tasks.noSupported"),
                Description: owner.L("tasks.reload"),
                Detail: detail,
                AlwaysShow: true));
        }

        if (activeRuns.Count > 0)
        {
            items.Add(new ExtensionQuickPickItem(null, owner.L("tasks.runningTasks"), IsSeparator: true));

            int outputHandle = nextHandle++;
            actionsByHandle[outputHandle] = new TaskQuickPickAction(TaskQuickPickActionKind.RevealTaskOutput);
            items.Add(new ExtensionQuickPickItem(
                Handle: outputHandle,
                Label: owner.L("tasks.viewOutput"),
                Description: owner.L("tasks.outputChannel", owner.L("tasks.outputChannelName"))));

            int terminateAllHandle = nextHandle++;
            actionsByHandle[terminateAllHandle] = new TaskQuickPickAction(TaskQuickPickActionKind.TerminateAllRuns);
            items.Add(new ExtensionQuickPickItem(
                Handle: terminateAllHandle,
                Label: owner.L("tasks.terminateAllRunning", activeRuns.Count.ToString(CultureInfo.InvariantCulture)),
                Description: owner.L("tasks.stopActive")));
        }

        return items;
    }

    internal static IReadOnlyList<ExtensionQuickPickItem> BuildActiveTaskMenuQuickPickItems(
        Workbench owner,
        IReadOnlyList<TaskRunSnapshot> activeRuns,
        out Dictionary<int, TaskQuickPickAction> actionsByHandle)
    {
        actionsByHandle = new Dictionary<int, TaskQuickPickAction>();
        var items = new List<ExtensionQuickPickItem>();
        int nextHandle = 1;

        items.Add(new ExtensionQuickPickItem(null, owner.L("tasks.actions"), IsSeparator: true));

        int outputHandle = nextHandle++;
        actionsByHandle[outputHandle] = new TaskQuickPickAction(TaskQuickPickActionKind.RevealTaskOutput);
        items.Add(new ExtensionQuickPickItem(
            Handle: outputHandle,
            Label: owner.L("tasks.viewOutput"),
            Description: owner.L("tasks.switchOutput", owner.L("tasks.outputChannelName"))));

        int problemsHandle = nextHandle++;
        actionsByHandle[problemsHandle] = new TaskQuickPickAction(TaskQuickPickActionKind.OpenProblemsPanel);
        items.Add(new ExtensionQuickPickItem(
            Handle: problemsHandle,
            Label: owner.L("tasks.viewProblems"),
            Description: owner.L("tasks.checkProblems")));

        if (activeRuns.Count > 0)
        {
            items.Add(new ExtensionQuickPickItem(null, owner.L("tasks.terminateActive"), IsSeparator: true));
            for (int i = 0; i < activeRuns.Count; i++)
            {
                var run = activeRuns[i];
                int stopHandle = nextHandle++;
                actionsByHandle[stopHandle] = new TaskQuickPickAction(
                    TaskQuickPickActionKind.TerminateSingleRun,
                    TaskLabel: run.Label,
                    RunId: run.RunId);
                var pidText = run.ProcessId is { } pid ? $"PID {pid}" : null;
                var stateText = FormatRunStateLabel(owner, run.State);
                items.Add(new ExtensionQuickPickItem(
                    Handle: stopHandle,
                    Label: owner.L("tasks.terminateTask", run.Label),
                    Description: stateText,
                    Detail: pidText));
            }

            if (activeRuns.Count > 1)
            {
                int stopAllHandle = nextHandle++;
                actionsByHandle[stopAllHandle] = new TaskQuickPickAction(TaskQuickPickActionKind.TerminateAllRuns);
                items.Add(new ExtensionQuickPickItem(
                    Handle: stopAllHandle,
                    Label: owner.L("tasks.terminateAll", activeRuns.Count.ToString(CultureInfo.InvariantCulture)),
                    Description: owner.L("tasks.cleanup")));
            }
        }

        int runAnotherHandle = nextHandle++;
        actionsByHandle[runAnotherHandle] = new TaskQuickPickAction(TaskQuickPickActionKind.OpenRunTaskPicker);
        items.Add(new ExtensionQuickPickItem(
            Handle: runAnotherHandle,
            Label: owner.L("tasks.runOther"),
            Description: ".vscode/tasks.json"));

        return items;
    }

    /// <summary>
    /// Builds a flat, single-line task status row (22px compact height, zero card chrome)
    /// for embedding inside task lists or diagnostic menus.
    /// </summary>
    internal static Node BuildTaskStatusRow(
        Workbench owner,
        TaskRunSnapshot run,
        Action? onRevealOutput = null,
        Action? onTerminate = null)
    {
        ArgumentNullException.ThrowIfNull(run);

        var stateIcon = run.State switch
        {
            TaskRunState.Succeeded => ArcIcons.CircleCheck,
            TaskRunState.Failed => ArcIcons.CircleX,
            TaskRunState.Cancelled => ArcIcons.Ban,
            TaskRunState.Ready => ArcIcons.Play,
            _ => ArcIcons.LoaderCircle,
        };

        var stateClass = run.State switch
        {
            TaskRunState.Failed => "wb-sev-error",
            TaskRunState.Ready => "wb-sev-info",
            _ => string.Empty,
        };

        var children = new NodeList
        {
            new Div { Class = string.IsNullOrEmpty(stateClass) ? "wb-sev-icon" : $"wb-sev-icon {stateClass}", Children = [Workbench.Glyph(stateIcon, 13, spin: ReferenceEquals(stateIcon, ArcIcons.LoaderCircle))] },
            new Text(run.Label) { Class = "wb-truncate" },
            new Text(FormatRunStateLabel(owner, run.State)) { Class = "wb-problem-source" },
        };

        if (run.ProblemCount > 0)
        {
            var badge = new Div
            {
                Class = "wb-problem-count-badge",
                Children = [new Text(run.ProblemCount.ToString(CultureInfo.InvariantCulture))],
            };
            children.Add(badge);
        }

        children.Add(new Div { Class = "wb-fill" });

        if (onRevealOutput is not null)
        {
            var outBtn = Workbench.ActionButton(
                owner.L("tasks.viewOutputNamed", run.Label),
                "wb-tool",
                onRevealOutput,
                Workbench.Glyph(ArcIcons.Terminal, 13));
            outBtn.Attributes["data-slot"] = "task-row-output";
            children.Add(outBtn);
        }

        if (onTerminate is not null && !run.IsTerminal)
        {
            var stopBtn = Workbench.ActionButton(
                owner.L("tasks.terminateNamed", run.Label),
                "wb-tool",
                onTerminate,
                Workbench.Glyph(ArcIcons.Square, 12));
            stopBtn.Attributes["data-slot"] = "task-row-terminate";
            children.Add(stopBtn);
        }

        var row = new Div
        {
            Key = run.RunId,
            Class = "wb-task-status-row",
            Style = "display:flex;flex-direction:row;align-items:center;height:22px;padding:0 8px;gap:6px;font-size:12px;color:#cccccc;",
            Children = children,
        };
        row.Attributes["data-slot"] = "task-status-row";
        row.Attributes["data-run-id"] = run.RunId;
        row.Attributes["data-task-state"] = run.State.ToString();
        return row;
    }
}

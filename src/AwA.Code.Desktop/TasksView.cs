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
internal sealed class StatusBarTaskIndicator(Workbench owner) : Component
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

        var (labelText, tooltip, hasInProgress) = TasksView.FormatStatusBarSummary(activeRuns);
        var icon = hasInProgress ? ArcIcons.LoaderCircle : ArcIcons.Play;

        var button = Workbench.ActionButton(
            tooltip,
            "wb-changes wb-status-tasks",
            owner.HandleStatusBarTaskIndicatorClickOnUi,
            Workbench.Glyph(icon, 13),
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
            var stateText = FormatRunStateLabel(run.State);
            var labelText = run.State == TaskRunState.Ready
                ? $"{run.Label} ({stateText})"
                : run.Label;
            var tooltip = $"活动任务: {run.Label} [{stateText}]（点击打开任务输出或终止菜单）";
            return (labelText, tooltip, hasInProgress);
        }

        var countText = activeRuns.Count.ToString(CultureInfo.InvariantCulture);
        var names = string.Join("、", activeRuns.Select(static r => r.Label));
        var summaryText = $"{countText} 个任务运行中";
        var multiTooltip = $"活动任务 ({countText}): {names}（点击打开任务输出或终止菜单）";
        return (summaryText, multiTooltip, hasInProgress);
    }

    internal static string FormatGroupBadge(TaskDefinition task) => task.Group switch
    {
        TaskGroupKind.Build when task.IsDefaultGroup => "[默认生成]",
        TaskGroupKind.Build => "[生成]",
        TaskGroupKind.Test when task.IsDefaultGroup => "[默认测试]",
        TaskGroupKind.Test => "[测试]",
        _ => string.Empty,
    };

    internal static string FormatRunStateLabel(TaskRunState state) => state switch
    {
        TaskRunState.Queued => "排队中",
        TaskRunState.Starting => "启动中",
        TaskRunState.Running => "运行中",
        TaskRunState.Ready => "后台就绪",
        TaskRunState.Succeeded => "已完成",
        TaskRunState.Failed => "失败",
        TaskRunState.Cancelled => "已取消",
        _ => state.ToString(),
    };

    internal static string FormatTaskDescription(TaskDefinition task, TaskRunSnapshot? activeRun)
    {
        List<string> parts = [];
        var groupBadge = FormatGroupBadge(task);
        if (!string.IsNullOrEmpty(groupBadge))
            parts.Add(groupBadge);

        if (task.IsBackground)
            parts.Add("[后台]");

        if (activeRun is not null && !activeRun.IsTerminal)
            parts.Add(FormatRunStateLabel(activeRun.State));

        return parts.Count == 0 ? string.Empty : string.Join(" ", parts);
    }

    internal static string FormatTaskDetail(TaskDefinition task)
    {
        if (!string.IsNullOrWhiteSpace(task.Detail))
            return task.Detail!;

        if (task.IsCompound)
            return $"组合任务 · 依赖: {string.Join(", ", task.DependsOn)}";

        var typeLabel = task.ExecutionType == TaskExecutionType.Shell ? "shell" : "process";
        var cmdSummary = task.Args.Count > 0
            ? $"{task.Command} {string.Join(' ', task.Args)}"
            : task.Command;
        return $"{typeLabel}: {cmdSummary}";
    }

    internal static IReadOnlyList<ExtensionQuickPickItem> BuildRunTaskQuickPickItems(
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
            items.Add(new ExtensionQuickPickItem(null, "工作区任务 (.vscode/tasks.json)", IsSeparator: true));
            for (int i = 0; i < tasks.Count; i++)
            {
                var task = tasks[i];
                activeByTaskId.TryGetValue(task.Id, out var running);
                int handle = nextHandle++;
                actionsByHandle[handle] = new TaskQuickPickAction(TaskQuickPickActionKind.RunTask, TaskLabel: task.Label);

                var desc = FormatTaskDescription(task, running);
                var detail = FormatTaskDetail(task);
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
                ? $"检测到 {unsupportedTasks.Count} 个不受支持的任务类型，请查看“任务”输出频道了解详情。"
                : "请在工作区创建 .vscode/tasks.json（支持 process / shell 类型）。";

            items.Add(new ExtensionQuickPickItem(
                Handle: reloadHandle,
                Label: "未找到受支持的工作区任务",
                Description: "点击重新加载",
                Detail: detail,
                AlwaysShow: true));
        }

        if (activeRuns.Count > 0)
        {
            items.Add(new ExtensionQuickPickItem(null, "运行中的任务", IsSeparator: true));

            int outputHandle = nextHandle++;
            actionsByHandle[outputHandle] = new TaskQuickPickAction(TaskQuickPickActionKind.RevealTaskOutput);
            items.Add(new ExtensionQuickPickItem(
                Handle: outputHandle,
                Label: "查看任务输出",
                Description: $"输出频道: {Workbench.TasksOutputChannel}"));

            int terminateAllHandle = nextHandle++;
            actionsByHandle[terminateAllHandle] = new TaskQuickPickAction(TaskQuickPickActionKind.TerminateAllRuns);
            items.Add(new ExtensionQuickPickItem(
                Handle: terminateAllHandle,
                Label: $"终止所有运行中的任务 ({activeRuns.Count})",
                Description: "停止活动进程"));
        }

        return items;
    }

    internal static IReadOnlyList<ExtensionQuickPickItem> BuildActiveTaskMenuQuickPickItems(
        IReadOnlyList<TaskRunSnapshot> activeRuns,
        out Dictionary<int, TaskQuickPickAction> actionsByHandle)
    {
        actionsByHandle = new Dictionary<int, TaskQuickPickAction>();
        var items = new List<ExtensionQuickPickItem>();
        int nextHandle = 1;

        items.Add(new ExtensionQuickPickItem(null, "任务操作", IsSeparator: true));

        int outputHandle = nextHandle++;
        actionsByHandle[outputHandle] = new TaskQuickPickAction(TaskQuickPickActionKind.RevealTaskOutput);
        items.Add(new ExtensionQuickPickItem(
            Handle: outputHandle,
            Label: "查看任务输出",
            Description: $"切换到输出频道“{Workbench.TasksOutputChannel}”"));

        int problemsHandle = nextHandle++;
        actionsByHandle[problemsHandle] = new TaskQuickPickAction(TaskQuickPickActionKind.OpenProblemsPanel);
        items.Add(new ExtensionQuickPickItem(
            Handle: problemsHandle,
            Label: "查看问题面板",
            Description: "检查任务问题匹配结果"));

        if (activeRuns.Count > 0)
        {
            items.Add(new ExtensionQuickPickItem(null, "终止活动任务", IsSeparator: true));
            for (int i = 0; i < activeRuns.Count; i++)
            {
                var run = activeRuns[i];
                int stopHandle = nextHandle++;
                actionsByHandle[stopHandle] = new TaskQuickPickAction(
                    TaskQuickPickActionKind.TerminateSingleRun,
                    TaskLabel: run.Label,
                    RunId: run.RunId);
                var pidText = run.ProcessId is { } pid ? $"PID {pid}" : null;
                var stateText = FormatRunStateLabel(run.State);
                items.Add(new ExtensionQuickPickItem(
                    Handle: stopHandle,
                    Label: $"终止任务: {run.Label}",
                    Description: stateText,
                    Detail: pidText));
            }

            if (activeRuns.Count > 1)
            {
                int stopAllHandle = nextHandle++;
                actionsByHandle[stopAllHandle] = new TaskQuickPickAction(TaskQuickPickActionKind.TerminateAllRuns);
                items.Add(new ExtensionQuickPickItem(
                    Handle: stopAllHandle,
                    Label: $"终止全部任务 ({activeRuns.Count})",
                    Description: "清理全部运行中的子进程"));
            }
        }

        int runAnotherHandle = nextHandle++;
        actionsByHandle[runAnotherHandle] = new TaskQuickPickAction(TaskQuickPickActionKind.OpenRunTaskPicker);
        items.Add(new ExtensionQuickPickItem(
            Handle: runAnotherHandle,
            Label: "运行其他任务…",
            Description: ".vscode/tasks.json"));

        return items;
    }

    /// <summary>
    /// Builds a flat, single-line task status row (22px compact height, zero card chrome)
    /// for embedding inside task lists or diagnostic menus.
    /// </summary>
    internal static Node BuildTaskStatusRow(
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
            new Div { Class = string.IsNullOrEmpty(stateClass) ? "wb-sev-icon" : $"wb-sev-icon {stateClass}", Children = [Workbench.Glyph(stateIcon, 13)] },
            new Text(run.Label) { Class = "wb-truncate" },
            new Text(FormatRunStateLabel(run.State)) { Class = "wb-problem-source" },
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
                $"查看“{run.Label}”输出",
                "wb-tool",
                onRevealOutput,
                Workbench.Glyph(ArcIcons.Terminal, 13));
            outBtn.Attributes["data-slot"] = "task-row-output";
            children.Add(outBtn);
        }

        if (onTerminate is not null && !run.IsTerminal)
        {
            var stopBtn = Workbench.ActionButton(
                $"终止“{run.Label}”",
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

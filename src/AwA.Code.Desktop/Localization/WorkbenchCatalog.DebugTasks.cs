using System.Collections.Frozen;

namespace AwA.Code.Desktop.Localization;

internal sealed partial class WorkbenchCatalog
{
    // Debug launch and task runner surfaces.
    private static class DebugTasksHolder
    {
        internal static readonly FrozenDictionary<string, (string En, string Zh)> Map = Build(64, static map =>
    {
        // Debug launch / session lifecycle (Workbench.Debug.cs).
        map.Add("debug.launchJsonReadFailed", ("Unable to read .vscode/launch.json: {0}", "无法读取 .vscode/launch.json: {0}"));
        map.Add("debug.untrustedBlocked", ("This workspace is not trusted. Launching the debug adapter and preLaunchTask was blocked.", "当前工作区未受信任，已拒绝启动调试适配器与 preLaunchTask。"));
        map.Add("debug.noConfigFound", ("No debug configuration found (configure one in .vscode/launch.json, or open a .cs/.py/.js file).", "未找到可用的调试配置（请在 .vscode/launch.json 中配置，或打开 .cs/.py/.js 文件）。"));
        map.Add("debug.adapterNotFound", ("No debug adapter found for type '{0}'.", "未找到类型 '{0}' 的调试适配器。"));
        map.Add("debug.starting", ("Starting debugging: {0} ({1})", "正在启动调试: {0} ({1})"));
        map.Add("debug.startCancelled", ("Debug launch was cancelled.", "调试启动已取消。"));
        map.Add("debug.startFailed", ("Failed to start debugging: {0}", "启动调试失败: {0}"));
        map.Add("debug.compoundUntrusted", ("This workspace is not trusted. Launching the compound debug configuration was blocked.", "当前工作区未受信任，已拒绝启动组合调试配置。"));
        map.Add("debug.compoundStarting", ("Starting compound debugging: {0} ({1} configurations)", "正在启动组合调试: {0} ({1} 项)"));
        map.Add("debug.compoundStartCancelled", ("Compound debug launch was cancelled.", "组合调试启动已取消。"));
        map.Add("debug.compoundStartFailed", ("Failed to start compound debugging: {0}", "启动组合调试失败: {0}"));
        map.Add("debug.restarting", ("Restarting debugging: {0}", "正在重启调试: {0}"));
        map.Add("debug.restartFailed", ("Failed to restart debugging: {0}", "重启调试失败: {0}"));
        map.Add("debug.evalNoSession", ("No active debug session; cannot evaluate the expression.", "当前没有活动调试会话，无法求值表达式。"));
        map.Add("debug.evalStale", ("The evaluation result is stale (the debug session has resumed or ended).", "求值结果已过期（调试会话已恢复运行或已结束）。"));
        map.Add("debug.notRunning", ("Not running", "未运行"));
        map.Add("debug.setVariableFailed", ("Failed to set variable {0}: {1}", "修改变量 {0} 失败: {1}"));
        map.Add("debug.targetExited", ("Debug target exited with code: {0}", "调试目标已退出，退出码: {0}"));
        map.Add("debug.netcoredbgNotFound", ("The C#/.NET debugger netcoredbg was not found. Install Samsung netcoredbg on PATH or in ~/.awacode/tools/netcoredbg, or set \"debuggerPath\" in .vscode/launch.json to the netcoredbg executable path.", "未找到 C#/.NET 调试器 netcoredbg。请安装 Samsung netcoredbg 到 PATH 或 ~/.awacode/tools/netcoredbg，或在 .vscode/launch.json 中设置 \"debuggerPath\" 指向 netcoredbg 可执行路径。"));
        map.Add("debug.nodeAdapterNotFound", ("Node.js debug adapter not found: {0}", "未找到 Node.js 调试适配器: {0}"));

        // Debug configuration scaffolding (Workbench.Debug.cs).
        map.Add("debug.scaffoldCancelledClosing", ("The workbench window is closing; creating the debug configuration was cancelled.", "工作台窗口正在关闭，已取消创建调试配置。"));
        map.Add("debug.noWorkspaceFolderForLaunch", ("No workspace folder is open; cannot create .vscode/launch.json.", "当前未打开工作区文件夹，无法创建 .vscode/launch.json。"));
        map.Add("debug.addConfigTitle", ("Add Debug Configuration (.vscode/launch.json)", "添加调试配置 (.vscode/launch.json)"));
        map.Add("debug.createConfigTitle", ("Create Debug Configuration (.vscode/launch.json)", "创建调试配置 (.vscode/launch.json)"));
        map.Add("debug.selectTemplatePlaceholder", ("Select a debug environment and configuration template to generate", "选择要生成的调试环境与配置模板"));
        map.Add("debug.createConfigFailed", ("Failed to create debug configuration: {0}", "创建调试配置失败: {0}"));

        // netcoredbg installer (Workbench.Debug.cs).
        map.Add("debug.netcoredbgPreparing", ("Preparing to download Samsung netcoredbg…", "正在准备下载 Samsung netcoredbg…"));
        map.Add("debug.netcoredbgDownloading", ("Downloading and installing the Samsung netcoredbg debugger…", "正在下载安装 Samsung netcoredbg 调试器…"));
        map.Add("debug.netcoredbgInstallFailedDetail", ("Failed to download and install netcoredbg: {0}", "下载安装 netcoredbg 失败: {0}"));
        map.Add("debug.netcoredbgInstallFailed", ("Failed to download and install netcoredbg.", "下载安装 netcoredbg 失败。"));
        map.Add("debug.netcoredbgInstalled", ("Installed the C#/.NET debugger netcoredbg{0}: {1}", "已安装 C#/.NET 调试器 netcoredbg{0}：{1}"));
        map.Add("debug.notificationSource", ("Debug", "调试"));

        // Task runner (Workbench.Tasks.cs / TasksView.cs).
        map.Add("taskRun.tasksJsonReadFailed", ("Unable to read .vscode/tasks.json: {0}", "无法读取 .vscode/tasks.json: {0}"));
        map.Add("taskRun.errorTag", ("[Error]", "[错误]"));
        map.Add("taskRun.warningTag", ("[Warning]", "[警告]"));
        map.Add("taskRun.nameRequired", ("Task name cannot be empty.", "任务名称不能为空。"));
        map.Add("taskRun.cancelledClosing", ("The workbench window is closing; task execution was cancelled.", "工作台窗口正在关闭，已取消任务执行。"));
        map.Add("taskRun.defaultBuildTask", ("Default build task", "默认生成任务"));
        map.Add("taskRun.noDefaultBuildTask", ("No default build task found in .vscode/tasks.json.", "未在 .vscode/tasks.json 中找到默认生成任务。"));
        map.Add("taskRun.terminatedCount", ("Terminated {0} running task(s).", "已终止 {0} 个运行中的任务。"));
        map.Add("taskRun.trustReason", ("Running workspace tasks (.vscode/tasks.json) requires a trusted workspace.", "运行工作区任务 (.vscode/tasks.json) 需要受信任的工作区。"));
        map.Add("taskRun.executing", ("Executing task: {0}", "正在执行任务: {0}"));
        map.Add("taskRun.engineDisposed", ("The task engine was disposed; execution was cancelled.", "任务引擎已释放，已取消执行。"));
        map.Add("taskRun.terminated", ("Terminated task: {0}", "已终止任务: {0}"));
        map.Add("taskRun.rejectedUntrusted", ("Refused to run task “{0}”: this workspace is not trusted, so no child process was started.", "已拒绝执行任务“{0}”：当前工作区不受信任，未启动任何子进程。"));
        map.Add("taskRun.unsupported", ("Task “{0}” is not supported: {1}", "任务“{0}”不受支持：{1}"));
        map.Add("taskRun.notFound", ("Task “{0}” was not found in .vscode/tasks.json.", "未在 .vscode/tasks.json 中找到任务“{0}”。"));
        map.Add("taskRun.backgroundReady", ("Background task “{0}” is ready (still running in the background).", "后台任务“{0}”已就绪（继续在后台运行）。"));
        map.Add("taskRun.completed", ("Task “{0}” completed (exit code {1}).", "任务“{0}”已完成（退出码 {1}）。"));
        map.Add("taskRun.cancelled", ("Task “{0}” was cancelled.", "任务“{0}”已取消。"));
        map.Add("taskRun.failed", ("Task “{0}” failed: {1}", "任务“{0}”失败：{1}"));
        map.Add("taskRun.noBuildTask", ("No build task (group: \"build\") found in .vscode/tasks.json.", "未在 .vscode/tasks.json 中找到生成任务（group: \"build\"）。"));
        map.Add("taskRun.noDefaultAmongBuild", ("Found {0} build tasks, but none sets isDefault: true. Select one via “Run Task”.", "检测到 {0} 个生成任务，但均未设置 isDefault: true，请通过“运行任务”选择。"));
        map.Add("taskRun.listSeparator", (", ", "、"));
        });
    }
}

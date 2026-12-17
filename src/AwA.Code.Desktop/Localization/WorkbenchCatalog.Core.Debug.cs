namespace AwA.Code.Desktop.Localization;

internal sealed partial class WorkbenchCatalog
{
    static partial void AddCoreDebugMessages(Dictionary<string, (string, string)> map)
    {
        // LaunchConfigurationScaffolder: template picker labels/details and launch.json configuration names.
        map.Add("core.debug.dotnetAttachName", (".NET: Attach to Process", ".NET 附加到进程"));
        map.Add("core.debug.dotnetAttachDetail", ("Attach to a running .NET process (netcoredbg)", "附加到正在运行的 .NET 进程 (netcoredbg)"));
        map.Add("core.debug.pythonCurrentFileName", ("Python: Current File", "Python: 当前文件"));
        map.Add("core.debug.pythonCurrentFileDetail", ("Debug the currently open Python file with debugpy (${file})", "使用 debugpy 调试当前打开的 Python 文件 (${file})"));
        map.Add("core.debug.dotnetLaunchName", (".NET: Launch {0}", ".NET 启动: {0}"));
        map.Add("core.debug.nodeLaunchProgramName", ("Node.js: Launch Program", "Node.js: 启动程序"));

        // LaunchConfigurationScaffolder: scaffold errors.
        map.Add("core.debug.workspaceFolderEmpty", ("No workspace folder was specified; cannot create .vscode/launch.json.", "工作区目录为空，无法创建 .vscode/launch.json。"));
        map.Add("core.debug.invalidWorkspacePath", ("Invalid workspace path: {0}", "无效的工作区路径: {0}"));
        map.Add("core.debug.workspaceFolderMissing", ("The workspace folder does not exist; cannot create .vscode/launch.json.", "工作区目录不存在，无法创建 .vscode/launch.json。"));
        map.Add("core.debug.updateLaunchJsonFailed", ("Could not update .vscode/launch.json: {0}", "无法更新 .vscode/launch.json: {0}"));
        map.Add("core.debug.updateTasksJsonFailed", ("Could not update .vscode/tasks.json: {0}", "无法更新 .vscode/tasks.json: {0}"));
        map.Add("core.debug.writeConfigFilesFailed", ("Failed to write the debug configuration files: {0}", "写入调试配置文件失败: {0}"));
        map.Add("core.debug.launchJsonSyntaxErrorAt", ("The existing launch.json has a syntax error (line {0}, column {1}).", "现有 launch.json 存在语法错误（第 {0} 行，第 {1} 列）。"));
        map.Add("core.debug.launchJsonSyntaxError", ("The existing launch.json has a syntax error.", "现有 launch.json 存在语法错误。"));
        map.Add("core.debug.launchJsonRootNotObject", ("The root of the existing launch.json must be a JSON object.", "现有 launch.json 根节点必须是 JSON 对象。"));
        map.Add("core.debug.launchJsonConfigurationsNotArray", ("The 'configurations' property of the existing launch.json must be an array.", "现有 launch.json 的 'configurations' 字段必须是数组。"));
        map.Add("core.debug.tasksJsonSyntaxErrorAt", ("The existing tasks.json has a syntax error (line {0}, column {1}).", "现有 tasks.json 存在语法错误（第 {0} 行，第 {1} 列）。"));
        map.Add("core.debug.tasksJsonSyntaxError", ("The existing tasks.json has a syntax error.", "现有 tasks.json 存在语法错误。"));
        map.Add("core.debug.tasksJsonRootNotObject", ("The root of the existing tasks.json must be a JSON object.", "现有 tasks.json 根节点必须是 JSON 对象。"));
        map.Add("core.debug.tasksJsonTasksNotArray", ("The 'tasks' property of the existing tasks.json must be an array.", "现有 tasks.json 的 'tasks' 字段必须是数组。"));

        // NetCoreDbgInstaller: install results and progress text.
        map.Add("core.debug.netcoredbgInvalidInstallDir", ("Invalid netcoredbg install directory: {0}", "无效的 netcoredbg 安装目录: {0}"));
        map.Add("core.debug.netcoredbgInvalidParentDir", ("Invalid netcoredbg install parent directory.", "无效的 netcoredbg 安装父目录。"));
        map.Add("core.debug.netcoredbgUnsupportedPlatform", ("Automatic netcoredbg download is not supported on this platform ({0} / {1}). Install it manually and set \"debuggerPath\" in .vscode/launch.json.", "当前平台 ({0} / {1}) 暂不支持自动下载 netcoredbg，请手动安装并在 .vscode/launch.json 中配置 \"debuggerPath\"。"));
        map.Add("core.debug.netcoredbgCheckingLatest", ("Checking for the latest Samsung netcoredbg release…", "正在查询 Samsung netcoredbg 最新版本…"));
        map.Add("core.debug.netcoredbgDownloadingFile", ("Downloading {0}…", "正在下载 {0}…"));
        map.Add("core.debug.netcoredbgExtracting", ("Extracting and verifying netcoredbg…", "正在解压并校验 netcoredbg…"));
        map.Add("core.debug.netcoredbgExeNotInArchive", ("Extraction finished, but the {0} executable was not found in the archive.", "解压完成但未在压缩包中找到 {0} 可执行文件。"));
        map.Add("core.debug.netcoredbgInstalling", ("Installing to ~/.awacode/tools/netcoredbg…", "正在安装到 ~/.awacode/tools/netcoredbg…"));
        map.Add("core.debug.netcoredbgInstalledFileMissing", ("Installation finished, but the target file was not found: {0}", "安装完成但未找到目标文件: {0}"));
        map.Add("core.debug.netcoredbgInstalledAt", ("netcoredbg installed: {0}", "netcoredbg 安装完成: {0}"));
        map.Add("core.debug.netcoredbgInstallFailed", ("Failed to download and install netcoredbg: {0}", "下载安装 netcoredbg 失败: {0}"));
        map.Add("core.debug.netcoredbgDownloadingPercent", ("Downloading netcoredbg ({0}%, {1} MB)…", "正在下载 netcoredbg ({0}%, {1} MB)…"));
        map.Add("core.debug.netcoredbgDownloadingSize", ("Downloading netcoredbg ({0} MB)…", "正在下载 netcoredbg ({0} MB)…"));
    }
}

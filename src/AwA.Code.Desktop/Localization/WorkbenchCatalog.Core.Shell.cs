namespace AwA.Code.Desktop.Localization;

internal sealed partial class WorkbenchCatalog
{
    static partial void AddCoreShellMessages(Dictionary<string, (string, string)> map)
    {
        // ShellCommandInstaller ('awacode' PATH command)
        map.Add("core.shell.executableNotFound", ("Unable to locate the AwA Code executable.", "无法定位 AwA Code 可执行文件路径。"));
        map.Add("core.shell.macLauncherPrepareFailed", ("Unable to prepare the macOS 'awacode' launcher script.", "无法准备 macOS 'awacode' 启动脚本。"));
        map.Add("core.shell.installedInPath", ("Installed the '{0}' command in PATH: {1}", "已在 PATH 中安装 '{0}' 命令：{1}"));
        map.Add("core.shell.installedAddLocalBinToPath", ("Installed the '{0}' command to {1}. Add ~/.local/bin to your shell PATH, then restart the terminal.", "已安装 '{0}' 命令到 {1}。请将 ~/.local/bin 加入 shell PATH 后重启终端。"));
        map.Add("core.shell.installFailedPermission", ("Failed to install the '{0}' command (permission was denied or the target directory is not writable).", "安装 '{0}' 命令失败（权限被取消或目标目录不可写）。"));
        map.Add("core.shell.localBinNotFound", ("Unable to determine the user's local bin directory.", "无法确定用户本地 bin 目录。"));
        map.Add("core.shell.foreignFileExists", ("A file not created by AwA Code already exists at the target path; skipped overwriting it: {0}", "目标路径已存在非 AwA Code 的文件，已跳过覆盖：{0}"));
        map.Add("core.shell.installedAddDirToPath", ("Installed the '{0}' command to {1}. If your terminal does not recognize it yet, add {2} to PATH.", "已安装 '{0}' 命令到 {1}。如果终端尚无法识别，请将 {2} 加入 PATH。"));
        map.Add("core.shell.installFailed", ("Failed to install the '{0}' command: {1}", "安装 '{0}' 命令失败：{1}"));
        map.Add("core.shell.installDirNotFound", ("Unable to determine the AwA Code installation directory.", "无法确定 AwA Code 安装目录。"));
        map.Add("core.shell.installedInUserPath", ("Installed the '{0}' command in the user PATH ({1}). Reopen your terminal for the change to take effect.", "已在用户 PATH 中安装 '{0}' 命令（{1}），重新打开终端后生效。"));
        map.Add("core.shell.commandReady", ("The '{0}' command is ready: {1}", "'{0}' 命令已就绪：{1}"));
        map.Add("core.shell.binDirNotFound", ("Unable to determine the AwA Code bin directory.", "无法确定 AwA Code bin 目录。"));
        map.Add("core.shell.uninstalledFromPath", ("Uninstalled the '{0}' command from PATH.", "已从 PATH 中卸载 '{0}' 命令。"));
        map.Add("core.shell.notInstalledInPath", ("No installed '{0}' command was found in PATH.", "PATH 中未检测到已安装的 '{0}' 命令。"));
        map.Add("core.shell.uninstallFailed", ("Failed to uninstall the '{0}' command: {1}", "卸载 '{0}' 命令失败：{1}"));
        map.Add("core.shell.uninstalled", ("Uninstalled the '{0}' command: {1}", "已卸载 '{0}' 命令：{1}"));
        map.Add("core.shell.notInstalledByAwACode", ("No '{0}' command installed by AwA Code was found.", "未检测到由 AwA Code 安装的 '{0}' 命令。"));
        map.Add("core.shell.foreignCommandExists", ("A command not created by AwA Code already exists at the target path; skipped overwriting it: {0}", "目标路径已存在非 AwA Code 的命令，已跳过覆盖：{0}"));
        map.Add("core.shell.symlinkFailed", ("Failed to create the symbolic link: {0}", "创建符号链接失败：{0}"));

        // MacShellCommandFirstRun
        map.Add("core.shell.firstRunRegisterFailed", ("Could not register awacode in ~/.local/bin (the target may already exist or is not writable). You can install it manually from the Command Palette.", "未能在 ~/.local/bin 注册 awacode（目标可能已存在或不可写）。可通过命令面板手动安装。"));
        map.Add("core.shell.firstRunInstalled", ("Installed awacode for the current user.", "已为当前用户安装 awacode。"));
        map.Add("core.shell.firstRunInstalledAddToPath", ("Installed awacode to ~/.local/bin. To use it in a terminal, add that directory to PATH and reopen the terminal.", "已安装 awacode 到 ~/.local/bin。要在终端使用，请将该目录加入 PATH 后重新打开终端。"));

        // ShellEnvironmentBootstrap
        map.Add("core.shell.nodeNotFound", ("Node.js runtime (node) not found, so the extension host cannot start. Install Node.js (v20+ recommended), or specify the node path with the --node argument or the AWACODE_NODE_EXECUTABLE environment variable.", "未找到 Node.js 运行时（node），无法启动扩展宿主。请安装 Node.js（推荐 v20+），或通过 --node 参数 / 环境变量 AWACODE_NODE_EXECUTABLE 指定 node 路径。"));
    }
}

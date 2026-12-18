using System.Collections.Frozen;

namespace AwA.Code.Desktop.Localization;

internal sealed partial class WorkbenchCatalog
{
    // Extension UI, runtime, marketplace and command-authorization surfaces.
    private static class ExtensionsHolder
    {
        internal static readonly FrozenDictionary<string, (string En, string Zh)> Map = Build(64, static map =>
    {
        map.Add("extui.refreshView", ("Refresh View", "刷新视图"));
        map.Add("extui.noRegisteredViews", ("This extension container has no registered views.", "该扩展容器当前没有已注册的视图。"));
        map.Add("extui.runningTask", ("Running extension task…", "正在运行扩展任务…"));
        map.Add("extui.clickToCancel", ("{0} (click to cancel)", "{0}（点击取消）"));
        map.Add("extui.officialPackageMissing", ("The official extension package does not exist: {0}", "官方扩展包不存在：{0}"));
        map.Add("extui.officialHashMismatch", ("SHA-256 verification failed for official extension {0}.", "官方扩展 {0} SHA-256 校验失败。"));
        map.Add("extui.officialInstalled", ("Installed and enabled official extension {0} (v{1}).", "已安装并启用官方扩展 {0} (v{1})。"));
        map.Add("extui.officialSource", ("AwA Official Extensions", "AwA 官方扩展"));
        map.Add("extui.officialInstallFailed", ("Failed to install official extension {0}.", "安装官方扩展 {0} 失败。"));
        map.Add("extui.csharpRecommendation", ("This workspace contains C#/.NET projects. Do you want to install the official AwA C# (Dev Kit) extension?", "检测到当前工作区包含 C#/.NET 项目，是否安装官方 AwA C# (Dev Kit) 扩展？"));
        map.Add("extui.notNow", ("Not Now", "暂不"));
        map.Add("extui.viewOutput", ("View Output", "查看输出"));
        map.Add("extui.viewOutputTooltip", ("Open Extension Host output logs", "打开扩展宿主输出日志"));
        map.Add("extrt.syncConfigFailed", ("Failed to sync configuration changes: {0}", "同步配置变更失败：{0}"));
        map.Add("extrt.runtimeDisposed", ("The extension runtime has been disposed.", "扩展运行时已释放。"));
        map.Add("extrt.dynamicCommandStaleGeneration", ("The host generation that owns dynamic command '{0}' has expired (#{1}).", "动态命令“{0}”所属宿主代号已过期（#{1}）。"));
        map.Add("extrt.dynamicCommandRevoked", ("Dynamic command '{0}' has been revoked.", "动态命令“{0}”已撤销。"));
        map.Add("extrt.extensionUninstalled", ("Extension '{0}' has been uninstalled; the old command handle is no longer valid.", "扩展“{0}”已卸载，旧命令句柄已失效。"));
        map.Add("extrt.commandExtensionDisabled", ("Extension '{1}' that provides command '{0}' is disabled.", "命令“{0}”所属扩展“{1}”已禁用。"));
        map.Add("extrt.commandExtensionUntrusted", ("The current package digest of extension '{1}' that provides command '{0}' is not trusted yet.", "命令“{0}”所属扩展“{1}”的当前包摘要尚未信任。"));
        map.Add("extrt.commandExtensionUnavailable", ("Extension '{1}' that provides command '{0}' is currently unavailable ({2}).", "命令“{0}”所属扩展“{1}”当前不可用（{2}）。"));
        map.Add("extrt.extensionReinstalled", ("Extension '{0}' was upgraded or reinstalled; the old command handle (generation #{1}) has expired.", "扩展“{0}”已升级或重新安装，旧命令句柄（代号 #{1}）已过期。"));
        map.Add("extrt.commandNoLongerProvided", ("Command '{0}' is no longer provided by extension '{1}'.", "命令“{0}”已不再由扩展“{1}”提供。"));
        map.Add("extrt.commandExtensionNotEnabled", ("Extension '{1}' that provides command '{0}' is not enabled yet.", "命令“{0}”所属扩展“{1}”尚未启用。"));
        map.Add("extrt.trustedCommandNotFound", ("No trusted extension command '{0}' was found.", "未找到已信任的扩展命令“{0}”。"));
        map.Add("extrt.installedExtensionNotFound", ("Installed extension '{0}' was not found.", "未找到已安装扩展“{0}”。"));
        map.Add("extrt.packageDigestChanged", ("The package digest of extension '{0}' has changed. This confirmation was rejected; review the new version's digest before trusting it.", "扩展“{0}”的包摘要已变更，已拒绝本次确认，请重新核对新版本摘要后再信任。"));
        map.Add("extrt.entryDirectoryChanged", ("The executable directory of extension '{0}' has changed. This confirmation was rejected; review the new version before trusting it.", "扩展“{0}”的可执行目录已变更，已拒绝本次确认，请重新核对新版本后再信任。"));
        map.Add("extrt.commandNotExecutable", ("Extension command '{0}' cannot be executed ({1}).", "扩展命令“{0}”不可执行（{1}）。"));
        map.Add("extrt.syncDocumentFailed", ("Failed to sync document changes: {0}", "同步文档变更失败：{0}"));
        map.Add("extrt.syncDocumentSaveFailed", ("Failed to sync document save event: {0}", "同步文档保存事件失败：{0}"));
        map.Add("extrt.hostStoppedNoExtensions", ("Extensions were disabled or uninstalled; the Extension Host has stopped.", "扩展已停用或卸载，扩展宿主已停止。"));
        map.Add("extrt.hostStoppedConfigChanged", ("Extension configuration changed; the old host has stopped (it will start with the new configuration on the next command).", "扩展配置已变更，旧宿主已停止（下次执行命令时按新配置启动）。"));
        map.Add("extrt.noActivatableExtensions", ("There are no trusted, activatable Node extensions.", "当前没有已信任且可激活的 Node 扩展。"));
        map.Add("extrt.hostBundleNotFound", ("No usable Extension Host bundle was found (bridge.mjs / extHostProcess.mjs). Editor features are not affected.", "未找到可用的扩展宿主包（bridge.mjs / extHostProcess.mjs）。编辑器功能不受影响。"));
        map.Add("extrt.nativeExecutableChanged", ("The native executable of {0} no longer matches the one you trusted, so it will not be started. Reinstall the extension or trust it again.", "{0} 的原生可执行文件与信任时记录的不一致，已拒绝启动。请重新安装扩展或重新信任。"));
        map.Add("extrt.nativeHostFaulted", ("Native extension host for {0} crashed {1} times in 5 minutes and will not be restarted until the extension is reinstalled, re-enabled or the window reloads.", "{0} 的原生扩展宿主在 5 分钟内崩溃 {1} 次，已停止自动重启（重新安装、重新启用扩展或重新加载窗口后恢复）。"));
        map.Add("extrt.hostDisconnectedGeneration", ("Extension Host disconnected (generation #{0}): {1}", "扩展宿主已断开（代号 #{0}）：{1}"));
        map.Add("openvsx.officialNamespaceReserved", ("{0} is an official AwA.Code extension. Official extensions are only distributed through GitHub Releases; install it from the Official section instead of Open VSX.", "{0} 是 AwA.Code 官方扩展，官方扩展只通过 GitHub Release 分发，请在“官方”分组中安装，不要从 Open VSX 安装。"));
        map.Add("openvsx.namespaceNameRequired", ("Extension namespace and name cannot be empty.", "扩展命名空间与名称不能为空。"));
        map.Add("openvsx.statusFetchingDetails", ("Fetching details…", "获取详情…"));
        map.Add("openvsx.extensionNotFound", ("Extension '{0}' was not found in the Open VSX marketplace.", "在 Open VSX 市场中未找到扩展“{0}”。"));
        map.Add("openvsx.extensionVersionNotFound", ("Version {1} of extension '{0}' was not found in the Open VSX marketplace.", "在 Open VSX 市场中未找到扩展“{0}”版本 {1}。"));
        map.Add("openvsx.platformIncompatible", ("Extension '{0}' is not compatible with the current platform {1}.", "扩展“{0}”不兼容当前平台 {1}。"));
        map.Add("openvsx.statusDownloading", ("Downloading…", "下载中…"));
        map.Add("openvsx.statusDownloadingPercent", ("Downloading {0}%", "下载中 {0}%"));
        map.Add("openvsx.downloadFailed", ("Failed to download extension '{0}'.", "下载扩展“{0}”失败。"));
        map.Add("openvsx.statusInstalling", ("Installing…", "安装中…"));
        map.Add("openvsx.installFailed", ("Failed to install '{0}' from Open VSX: {1}", "从 Open VSX 安装“{0}”失败：{1}"));
        map.Add("openvsx.checkUpdatesFailed", ("Failed to check Open VSX for updates: {0}", "检查 Open VSX 更新失败：{0}"));
        map.Add("ext.terminalDefaultTitle", ("Extension Terminal", "扩展终端"));
        map.Add("webview.extensionUnavailable", ("The extension is unavailable or not trusted yet.", "扩展不可用或尚未受信任。"));
        map.Add("webview.loading", ("Loading extension view…", "正在加载扩展视图…"));
        map.Add("webview.trustWorkspaceFirst", ("Trust the workspace before loading extension views.", "请先信任工作区再加载扩展视图。"));
        map.Add("webview.closed", ("Extension view closed", "扩展视图已关闭"));
        map.Add("webview.initFailed", ("Unable to initialize the extension WebView. Check the system browser runtime.", "无法初始化扩展 WebView，请检查系统浏览器运行时。"));
        map.Add("webview.loadFailed", ("Unable to load the extension view.", "无法加载扩展视图。"));
        map.Add("cmdAuth.windowClosedIgnored", ("The window was closed; the command was ignored.", "窗口已关闭，命令已忽略。"));
        map.Add("cmdAuth.windowClosedRejected", ("The window was closed; the command was rejected.", "窗口已关闭，拒绝执行命令。"));
        map.Add("cmdAuth.targetReadOnly", ("The target editor is read-only; the write operation was rejected.", "目标编辑器当前为只读状态，拒绝写入操作。"));
        map.Add("cmdAuth.windowClosed", ("The window was closed.", "窗口已关闭。"));
        map.Add("cmdAuth.targetStale", ("The target editor view was closed or is no longer valid; the command was not redirected to another tab.", "目标编辑器视图已关闭或已失效，拒绝重定向到其他标签页。"));
        map.Add("cmdAuth.extensionDisabled", ("Extension '{0}' is disabled or unavailable; running its commands from keybinding overrides or command entry points was rejected.", "扩展“{0}”已禁用或不可用，拒绝通过快捷键覆写或命令入口执行。"));
        map.Add("cmdAuth.extensionUntrusted", ("Extension '{0}' is not trusted yet; the command was rejected.", "扩展“{0}”尚未受信任，拒绝执行命令。"));
        });
    }
}

namespace AwA.Code.Desktop.Localization;

internal sealed partial class WorkbenchCatalog
{
    static partial void AddCoreUpdateMessages(Dictionary<string, (string, string)> map)
    {
        // AppUpdateService
        map.Add("core.update.checkFailed", ("Checking for updates failed: {0}", "检查更新失败：{0}"));
        map.Add("core.update.noDownloadableRelease", ("There is no new version to download. Check for updates first.", "当前没有可下载的新版本，请先检查更新。"));
        map.Add("core.update.noAssetForPlatform", ("Version v{0} has no installation package for the current platform ({1}).", "版本 v{0} 暂无适配当前平台 ({1}) 的安装包。"));
        map.Add("core.update.downloadFailed", ("Downloading the update failed: {0}", "下载更新失败：{0}"));
        map.Add("core.update.serviceClosed", ("The update service has been shut down.", "更新服务已关闭。"));
        map.Add("core.update.noStagedUpdate", ("No update package is ready yet. Download the update first.", "尚无已就绪的更新包，请先下载更新。"));
        map.Add("core.update.restartUpdateUnsupported", ("The current environment does not support restart-to-update in place.", "当前环境不支持原地重启更新。"));

        // GitHubReleaseUpdateClient
        map.Add("core.update.checkFailedPrefix", ("Checking for updates failed", "检查更新失败"));
        map.Add("core.update.downloadPackageFailedPrefix", ("Downloading the update package failed", "下载更新包失败"));
        map.Add("core.update.packageTooLarge", ("The update package ({0} bytes) exceeds the safety limit ({1} bytes).", "更新包体积 ({0} 字节) 超出安全上限 ({1} 字节)。"));
        map.Add("core.update.downloadExceededLimit", ("The update download exceeded the maximum allowed size ({0} bytes).", "下载更新包超出允许的最大体积 ({0} 字节)。"));
        map.Add("core.update.downloadEmpty", ("The downloaded update package is empty.", "下载的更新包为空。"));
        map.Add("core.update.invalidExpectedSha256", ("Invalid expected SHA-256 checksum: '{0}'. Installation aborted.", "无效的期望 SHA-256 校验值: '{0}'。已终止安装。"));
        map.Add("core.update.sha256Mismatch", ("Update package SHA-256 verification failed: expected {0}, got {1}. Installation aborted.", "更新包 SHA-256 校验失败：期望 {0}，实际 {1}。已终止安装。"));
        map.Add("core.update.downloadTimeout", ("Downloading the update package timed out (more than {0} seconds).", "下载更新包超时（超过 {0} 秒）。"));
        map.Add("core.update.fetchManifestFailedPrefix", ("Fetching the update manifest failed", "获取更新清单失败"));
        map.Add("core.update.invalidFeedUrl", ("Invalid update service URL: '{0}'.", "无效的更新服务 URL: '{0}'。"));
        map.Add("core.update.feedUrlHasCredentials", ("The update service URL must not contain embedded credentials.", "更新服务 URL 不允许包含内嵌凭据。"));
        map.Add("core.update.feedUrlRequiresHttps", ("The update service URL must use HTTPS (HTTP is allowed only for local loopback addresses).", "更新服务 URL 必须使用 HTTPS（仅允许本地环回地址使用 HTTP）。"));
        map.Add("core.update.invalidRepository", ("Invalid GitHub repository '{0}'; expected owner/repo.", "无效的 GitHub 仓库标识 '{0}'，应为 owner/repo。"));
        map.Add("core.update.tooManyRedirects", ("Too many redirects for the update request (more than {0}).", "更新请求重定向次数过多（超过 {0} 次）。"));
        map.Add("core.update.rateLimited", ("{0}: GitHub API rate limit reached. Please try again later.", "{0}：已触发 GitHub API 速率限制，请稍后重试。"));
        map.Add("core.update.httpError", ("{0}: the server returned HTTP {1} ({2}).", "{0}：服务器返回 HTTP {1} ({2})。"));
        map.Add("core.update.responseTooLarge", ("The response size ({0} bytes) exceeds the safety limit ({1} bytes).", "响应体积 ({0} 字节) 超出安全上限 ({1} 字节)。"));
        map.Add("core.update.responseExceededLimit", ("The response exceeded the safety limit ({0} bytes).", "响应体积超出安全上限 ({0} 字节)。"));

        // UpdateArchiveExtractor
        map.Add("core.update.archiveNotFound", ("The downloaded update archive could not be found.", "找不到已下载的更新压缩包。"));
        map.Add("core.update.unsupportedArchiveFormat", ("Unsupported update package format: {0}.", "不支持的更新包格式: {0}。"));
        map.Add("core.update.macAppMissingExecutable", ("The macOS app bundle (.app) in the update package is missing its executable.", "更新包中的 macOS 应用包 (.app) 缺少可执行文件。"));
        map.Add("core.update.windowsExecutableMissing", ("The update package is missing the Windows executable (AwA Code.exe).", "更新包中缺少 Windows 可执行文件 (AwA Code.exe)。"));
        map.Add("core.update.executableMissing", ("The update package is missing the executable (AwA Code).", "更新包中缺少可执行文件 (AwA Code)。"));
        map.Add("core.update.tooManyEntries", ("The update package has more entries than the safety limit ({0}).", "更新包条目数超出安全上限 ({0})。"));
        map.Add("core.update.linkOrSpecialFileEntry", ("The update package contains a disallowed link or special file entry: '{0}'.", "更新包包含不允许的链接或特殊文件条目: '{0}'。"));
        map.Add("core.update.extractedSizeExceeded", ("The total extracted size of the update package exceeds the safety limit ({0} bytes).", "更新包解压总大小超出安全上限 ({0} 字节)。"));
        map.Add("core.update.linkEntry", ("The update package contains a disallowed link entry: '{0}'.", "更新包包含不允许的链接条目: '{0}'。"));
        map.Add("core.update.absolutePathEntry", ("The update package contains an unsafe absolute path entry: '{0}'.", "更新包包含不安全的绝对路径条目: '{0}'。"));
        map.Add("core.update.pathTraversalEntry", ("The update package contains a path traversal entry: '{0}'.", "更新包包含路径穿越条目: '{0}'。"));
        map.Add("core.update.entryOutsideRoot", ("An update package entry escapes the extraction root: '{0}'.", "更新包条目超出解压根目录边界: '{0}'。"));

        // UpdateInstaller
        map.Add("core.update.installPathUnknown", ("Unable to determine the installation path of the current application.", "无法确定当前应用程序的安装路径。"));
        map.Add("core.update.developmentBuild", ("This is a development build, so automatic updates won't overwrite the build output directory. The update package has been downloaded and verified and can be installed manually.", "当前运行的是开发环境构建产物，自动更新不会覆盖源码输出目录；更新包已下载并校验，可手动安装。"));
        map.Add("core.update.bundleParentNotWritable", ("No permission to write to '{0}'. Replace the app manually or install it from the releases page.", "没有写入目录 '{0}' 的权限，请手动替换应用或从发布页安装。"));
        map.Add("core.update.installDirUnresolved", ("Unable to resolve the installation directory.", "无法解析安装目录。"));
        map.Add("core.update.installDirNotWritable", ("The installation directory '{0}' is not writable. Download the new installer from the releases page to upgrade.", "安装目录 '{0}' 不可写，请从发布页下载新版安装包进行升级。"));
        map.Add("core.update.inPlaceUpdateUnsupported", ("The current installation method does not support automatic in-place updates.", "当前安装方式不支持原地自动更新。"));
        map.Add("core.update.stagedPayloadMissing", ("The extracted update directory could not be found: {0}", "找不到已解压的更新目录: {0}"));
        map.Add("core.update.helperStartFailed", ("Unable to start the update installer helper process.", "无法启动更新安装辅助进程。"));
    }
}

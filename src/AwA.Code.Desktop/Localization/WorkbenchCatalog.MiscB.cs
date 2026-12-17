using System.Collections.Frozen;

namespace AwA.Code.Desktop.Localization;

internal sealed partial class WorkbenchCatalog
{
    // Window chrome, memory, lifetime, previews and other scattered surfaces.
    private static class MiscBHolder
    {
        internal static readonly FrozenDictionary<string, (string En, string Zh)> Map = Build(48, static map =>
    {
        // Custom window chrome (caption buttons).
        map.Add("window.chrome.close", ("Close Window", "关闭窗口"));
        map.Add("window.chrome.minimize", ("Minimize Window", "最小化窗口"));
        map.Add("window.chrome.maximize", ("Maximize Window", "最大化窗口"));
        map.Add("window.chrome.restore", ("Restore Window", "还原窗口"));

        // Developer memory monitor.
        map.Add("memory.source", ("AwA.Code Memory Monitor", "AwA.Code 内存监控"));
        map.Add("memory.trimNow", ("Release Memory Caches Now", "立即释放内存缓存"));
        map.Add("memory.statusTitle", ("Developer: Performance and Memory Usage", "开发者: 性能与内存占用"));
        map.Add("memory.trimTitle", ("Developer: Release Memory Caches", "开发者: 释放内存缓存"));
        map.Add("memory.trimSummary", ("Released memory caches ({0}/{1} trimmers ran): managed heap {2} MiB → {3} MiB, working set {4} MiB → {5} MiB", "已释放内存缓存（执行 {0}/{1} 项修剪器）：托管堆 {2} MiB → {3} MiB，工作集 {4} MiB → {5} MiB"));

        // Multi-window coordinator.
        map.Add("multiWindow.source", ("Window", "窗口"));
        map.Add("multiWindow.unsupported", ("Opening additional desktop windows is not supported in the current environment.", "当前运行环境不支持创建额外桌面窗口。"));
        map.Add("multiWindow.folderPathRequired", ("Please provide a valid folder path.", "请提供有效的文件夹路径。"));
        map.Add("multiWindow.invalidFolderPath", ("Invalid folder path: {0}", "无效的文件夹路径：{0}"));
        map.Add("multiWindow.folderNotFound", ("Folder not found: {0}", "找不到文件夹：{0}"));

        // .code-workspace opening.
        map.Add("lifetime.workspaceFileNotFound", ("Workspace file not found: {0}", "找不到工作区文件：{0}"));
        map.Add("lifetime.workspaceFileParseFailed", ("Unable to parse workspace file: {0}", "无法解析工作区文件：{0}"));
        map.Add("lifetime.workspaceFileNoFolders", ("The workspace file contains no usable local folders: {0}", "工作区文件中没有可用的本地文件夹：{0}"));

        // Git graph.
        map.Add("gitGraph.loadFailed", ("Failed to load the Git commit graph: {0}", "加载 Git 提交历史图失败：{0}"));

        // Markdown preview.
        map.Add("mdPreview.source", ("Markdown Preview", "Markdown 预览"));
        map.Add("mdPreview.externalLink", ("External link: {0}", "外部链接：{0}"));
        map.Add("mdPreview.codeCopied", ("Copied code block to clipboard", "已复制代码块到剪贴板"));

        // Quick input box.
        map.Add("quickInput.validationFailed", ("Input validation failed.", "输入校验失败。"));
        map.Add("quickInput.inputAria", ("Input", "输入"));
        map.Add("quickInput.inputBoxAria", ("Input Box", "输入框"));
        map.Add("quickInput.back", ("Back", "返回"));
        map.Add("quickInput.buttonAction", ("Action {0}", "操作 {0}"));

        // Output panel built-in channel display names (channel IDs stay unchanged).
        map.Add("output.channel.languageServices", ("Language Services", "语言服务"));
        map.Add("output.channel.extensionHost", ("Extension Host", "扩展宿主"));
        map.Add("output.channel.workbench", ("Workbench", "工作台"));

        // Formatting.
        map.Add("textTransform.formatSource", ("Format", "格式化"));
        map.Add("textTransform.formatFailed", ("Local formatting failed: {0}", "本地格式化失败：{0}"));

        // Draft recovery.
        map.Add("recovery.originalFileMissing", ("The original file “{0}” no longer exists. Use “Save As” to save the recovered untitled draft.", "原文件“{0}”已不存在，请通过“另存为”保存恢复的未命名草稿。"));

        // Miscellaneous.
        map.Add("misc.noFilePicker", ("No file picker is available on this platform.", "当前平台没有可用的文件选择器。"));
        map.Add("misc.shellCommandSource", ("Shell Command", "Shell 命令"));
        map.Add("misc.loadingMetadataSource", ("// [from metadata] Loading metadata source...", "// [from metadata] 正在加载元数据源代码..."));
        map.Add("misc.resizeEditorGroup", ("Resize Editor Group", "调整编辑器组大小"));
        map.Add("misc.configFileCreateFailed", ("Unable to create configuration file “{0}”: {1}", "无法创建配置文件“{0}”：{1}"));
        map.Add("misc.directoryOutsideWorkspace", ("The destination folder is outside the current workspace.", "目标目录超出当前工作区边界。"));
        map.Add("misc.pathOutsideWorkspace", ("The destination path is outside the current workspace.", "目标路径超出当前工作区边界。"));
        });
    }
}

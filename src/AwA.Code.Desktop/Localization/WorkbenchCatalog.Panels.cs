using System.Collections.Frozen;

namespace AwA.Code.Desktop.Localization;

internal sealed partial class WorkbenchCatalog
{
    // Editor pane, manage menu, peek views, themes, recent/keybindings surfaces.
    private static class PanelsHolder
    {
        internal static readonly FrozenDictionary<string, (string En, string Zh)> Map = Build(64, static map =>
    {
        // Editor pane: merge conflict + external change banners.
        map.Add("merge.acceptCurrent", ("Accept Current", "接受当前"));
        map.Add("merge.acceptIncoming", ("Accept Incoming", "接受传入"));
        map.Add("merge.acceptBoth", ("Accept Both", "保留双方"));
        map.Add("merge.acceptAllCurrent", ("Accept All Current", "全部接受当前"));
        map.Add("merge.acceptAllIncoming", ("Accept All Incoming", "全部接受传入"));
        map.Add("merge.conflictCount", ("{0} merge conflict(s) found", "发现 {0} 处合并冲突"));
        map.Add("editorPane.externalReload", ("Reload from Disk", "从磁盘重新加载"));
        map.Add("editorPane.externalCompare", ("Compare", "对比差异"));
        map.Add("editorPane.externalKeepLocal", ("Keep Local", "保留本地"));
        map.Add("editorPane.externalModified", ("The file has been changed on disk, and this tab has unsaved changes.", "磁盘上的文件已被外部修改，当前标签页包含未保存的更改"));

        // Manage menu.
        map.Add("manage.menu.profileDirectory", ("Current profile directory: {0}", "当前配置文件目录：{0}"));
        map.Add("manage.menu.snippetsOpened", ("Opened user snippets: {0}", "已打开用户代码片段：{0}"));
        map.Add("manage.menu.snippetsOpenFailed", ("Could not open the user snippets folder: {0}", "无法打开用户代码片段目录：{0}"));
        map.Add("manage.menu.saveSettingFailed", ("Failed to save setting {0}.", "保存设置 {0} 失败。"));

        // Peek view overlay.
        map.Add("peek.previous", ("Previous (Shift+F4)", "上一项 (Shift+F4)"));
        map.Add("peek.next", ("Next (F4)", "下一项 (F4)"));
        map.Add("peek.openInPanel", ("Open in References Panel", "在底部引用面板打开"));
        map.Add("peek.close", ("Close Peek (Esc)", "关闭速览 (Esc)"));
        map.Add("peek.previewUnavailable", ("Unable to load preview.", "无法加载预览内容。"));

        // Git gutter peek diff.
        map.Add("gutterPeek.title", ("Change {0} / {1} · {2}", "变更 {0} / {1} · {2}"));
        map.Add("gutterPeek.previous", ("Previous Change", "上一处变更"));
        map.Add("gutterPeek.next", ("Next Change", "下一处变更"));
        map.Add("gutterPeek.stage", ("Stage Change", "暂存此块"));
        map.Add("gutterPeek.revert", ("Revert Change", "还原此块"));
        map.Add("gutterPeek.noSession", ("No inline change preview is open.", "当前没有打开的内联变更预览。"));
        map.Add("gutterPeek.cannotStage", ("This change cannot be staged directly for the current file.", "当前文件无法直接暂存此更改块。"));
        map.Add("gutterPeek.sourceClosed", ("The source editor has been closed.", "源编辑器已关闭。"));
        map.Add("gutterPeek.stageFailed", ("Failed to stage the current change.", "暂存当前更改块失败。"));
        map.Add("gutterPeek.staged", ("Staged the current change.", "已暂存当前更改块。"));

        // Color themes + Zen Mode.
        map.Add("themes.category.dark", ("Dark", "深色"));
        map.Add("themes.category.light", ("Light", "浅色"));
        map.Add("themes.category.highContrast", ("High Contrast", "高对比度"));
        map.Add("themes.currentSuffix", ("{0} · Current", "{0} · 当前"));
        map.Add("themes.exitZen", ("Exit Zen Mode (Esc)", "退出禅模式 (Esc)"));

        // Open Recent quick pick.
        map.Add("recent.folderMissing", ("Folder does not exist or has been moved: {0}", "文件夹不存在或已被移动：{0}"));
        map.Add("recent.fileMissing", ("File does not exist or has been moved: {0}", "文件不存在或已被移动：{0}"));
        map.Add("recent.pinned", ("Pinned", "已固定"));
        map.Add("recent.clear", ("Clear Recently Opened", "清除最近打开的列表"));
        map.Add("recent.clearDescription", ("Remove all unpinned recent entries", "移除所有未固定的最近记录"));
        map.Add("recent.title", ("Open Recent Files and Workspaces", "打开最近的文件和工作区"));
        map.Add("recent.placeholder", ("Select a recent folder, workspace, or file to open", "选择要打开的最近文件夹、工作区或文件"));
        map.Add("recent.openFailed", ("Failed to open the recent list: {0}", "打开最近列表失败：{0}"));

        // Keyboard Shortcuts editor tab.
        map.Add("keybindings.closeTab", ("Close Keyboard Shortcuts tab", "关闭键盘快捷方式标签页"));
        map.Add("keybindings.openJsonTab", ("Open Keyboard Shortcuts (JSON)", "打开键盘快捷方式 (JSON)"));
        map.Add("keybindings.saveFailed", ("Failed to save keybinding.", "保存键绑定失败。"));
        map.Add("keybindings.bound", ("Bound {0} to {1}", "已将 {0} 绑定为 {1}"));
        map.Add("keybindings.boundWithConflicts", ("Bound {0} to {1} (note: {2} other commands also use this keybinding)", "已将 {0} 绑定为 {1}（注意：另有 {2} 个命令使用此键绑定）"));
        map.Add("keybindings.removeFailed", ("Failed to remove keybinding.", "移除键绑定失败。"));
        map.Add("keybindings.removedFor", ("Removed keybinding for {0}", "已移除 {0} 的键绑定"));
        map.Add("keybindings.resetFailed", ("Failed to reset keybinding.", "重置键绑定失败。"));
        map.Add("keybindings.resetDone", ("Reset {0} to its default keybinding", "已将 {0} 重置为默认键绑定"));
        map.Add("keybindings.pressFirst", ("Press or type a valid keybinding first (for example primary+shift+y).", "请先按下或输入有效的键绑定组合（例如 primary+shift+y）。"));
        });
    }
}

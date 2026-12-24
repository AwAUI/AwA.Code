using System.Collections.Frozen;

namespace AwA.Code.Desktop.Localization;

internal sealed partial class WorkbenchCatalog
{
    // Hierarchy, command MRU/compare, code actions, workspace, snippets and misc editor surfaces.
    private static class MiscAHolder
    {
        internal static readonly FrozenDictionary<string, (string En, string Zh)> Map = Build(64, static map =>
    {
        // Call / type hierarchy status messages.
        map.Add("hierarchy.cycleDetected", ("Cycle detected at {0}; stopped expanding further.", "检测到循环引用：{0}，已停止继续展开。"));
        map.Add("hierarchy.expandFailed", ("Failed to expand {0}: {1}", "展开 {0} 失败：{1}"));
        map.Add("hierarchy.switchDirectionFailed", ("Failed to switch hierarchy direction: {0}", "切换层次结构方向失败：{0}"));
        map.Add("hierarchy.noEditor", ("Open a code file and place the cursor on a function or type first.", "请先打开一个代码文件并将光标放在函数或类型上。"));
        map.Add("hierarchy.analyzingCalls", ("Analyzing call hierarchy...", "正在分析调用层次结构..."));
        map.Add("hierarchy.analyzingTypes", ("Analyzing type hierarchy...", "正在分析类型层次结构..."));
        map.Add("hierarchy.noFunctionAtCursor", ("No function or method declaration found at the cursor position.", "未在当前光标位置识别到函数或方法声明。"));
        map.Add("hierarchy.noTypeAtCursor", ("No type declaration found at the cursor position.", "未在当前光标位置识别到类型声明。"));
        map.Add("hierarchy.analyzeFailed", ("Failed to analyze hierarchy: {0}", "分析层次结构失败：{0}"));
        map.Add("hierarchy.findingIncoming", ("Finding incoming calls for {0}...", "正在查找 {0} 的传入调用..."));
        map.Add("hierarchy.findingOutgoing", ("Finding outgoing calls for {0}...", "正在查找 {0} 的传出调用..."));
        map.Add("hierarchy.findingSupertypes", ("Finding supertypes of {0}...", "正在查找 {0} 的超类型..."));
        map.Add("hierarchy.findingSubtypes", ("Finding subtypes of {0}...", "正在查找 {0} 的子类型..."));
        map.Add("hierarchy.summaryIncoming", ("{0} · {1} incoming callers", "{0} · {1} 个传入调用方"));
        map.Add("hierarchy.summaryOutgoing", ("{0} · {1} outgoing call targets", "{0} · {1} 个传出调用目标"));
        map.Add("hierarchy.summarySupertypes", ("{0} · {1} supertypes", "{0} · {1} 个超类型"));
        map.Add("hierarchy.summarySubtypes", ("{0} · {1} subtypes", "{0} · {1} 个子类型"));

        // Command execution API.
        map.Add("cmds.cancelled", ("Command '{0}' was cancelled.", "命令“{0}”已取消。"));
        map.Add("cmds.failed", ("Command '{0}' failed ({1}).", "命令“{0}”执行失败（{1}）。"));

        // Compare active file with clipboard.
        map.Add("compare.source", ("Compare", "差异对比"));
        map.Add("compare.noActiveFile", ("There is no active file to compare.", "当前没有可比较的活动文件。"));
        map.Add("compare.notTextFile", ("The active tab is not a text file and cannot be compared with the clipboard.", "当前活动标签页不是文本文件，无法与剪贴板比较。"));
        map.Add("compare.clipboardReadFailed", ("Failed to read the clipboard: {0}", "读取剪贴板失败：{0}"));
        map.Add("compare.clipboardEmpty", ("The clipboard is empty; there is nothing to compare.", "剪贴板为空，无法进行差异对比。"));
        map.Add("compare.fileClosed", ("The active file was closed; cannot compare.", "活动文件已关闭，无法进行差异对比。"));
        map.Add("compare.clipboard", ("Clipboard", "剪贴板"));
        map.Add("compare.clipboardVs", ("Clipboard ↔ {0}", "剪贴板 ↔ {0}"));

        // Inline symbol rename.
        map.Add("renameSym.readOnly", ("Cannot rename symbols in a read-only document.", "当前文档为只读，无法重命名符号。"));
        map.Add("renameSym.notSupported", ("Symbol rename is not supported at this location.", "当前位置不支持符号重命名。"));
        map.Add("renameSym.cannotRename", ("This symbol cannot be renamed.", "无法重命名此符号。"));
        map.Add("renameSym.failed", ("Rename failed.", "重命名失败。"));
        map.Add("renameSym.placeholder", ("Enter a new symbol name and press Enter to rename", "输入新符号名称，按 Enter 重命名"));
        map.Add("renameSym.applying", ("Applying…", "应用中…"));

        // Multi-root workspaces and .code-workspace files.
        map.Add("multiRoot.openWorkspaceFileTitle", ("Open Workspace from File (.code-workspace)", "打开工作区文件 (.code-workspace)"));
        map.Add("multiRoot.workspaceFileType", ("Workspace Files (*.code-workspace)", "工作区文件 (*.code-workspace)"));
        map.Add("multiRoot.openWorkspaceFilePrompt", ("Enter the path to a .code-workspace file", "输入 .code-workspace 文件路径"));
        map.Add("multiRoot.addFolderTitle", ("Add Folder to Workspace", "将文件夹添加到工作区"));
        map.Add("multiRoot.saveWorkspaceAsTitle", ("Save Workspace As", "将工作区另存为"));
        map.Add("multiRoot.savedWorkspaceFile", ("Saved workspace file: {0}", "已保存工作区文件：{0}"));
        map.Add("multiRoot.cannotRemoveOnlyFolder", ("The current workspace contains only one folder, so it cannot be removed.", "当前工作区仅包含一个文件夹，无法移除。"));
        map.Add("multiRoot.removeFolderTitle", ("Remove Folder from Workspace", "从工作区移除文件夹"));
        map.Add("multiRoot.removeFolderPlaceholder", ("Select a workspace folder to remove", "选择要从工作区移除的文件夹"));
        map.Add("multiRoot.removedFolder", ("Removed folder from workspace: {0}", "已从工作区移除文件夹：{0}"));

        // Snippets.
        map.Add("snippets.sourceBuiltIn", ("Built-in", "内置"));
        map.Add("snippets.noneForLanguage", ("No snippets are available for the current language.", "当前语言没有可用的代码片段。"));
        map.Add("snippets.insertTitle", ("Insert Snippet", "插入代码片段"));
        map.Add("snippets.insertPlaceholder", ("Select a snippet to insert into {0} (search by prefix or name)", "选择要插入到 {0} 的代码片段（按前缀或名称搜索）"));

        // VS Code / other editor configuration import.
        map.Add("vscodeImport.sourceNamed", ("{0} Import", "{0} 导入"));
        map.Add("vscodeImport.sourceVsCode", ("VS Code Import", "VS Code 导入"));
        map.Add("vscodeImport.snippetSegment", (", {0} snippet files", "，导入 {0} 个代码片段文件"));
        map.Add("vscodeImport.snippetSkipped", (" (skipped {0} existing files)", "（跳过 {0} 个已有文件）"));
        map.Add("vscodeImport.summary", ("Imported {0} settings (skipped {1}), {2} keybindings (skipped {3} duplicates){4}.", "已导入 {0} 项设置（跳过 {1} 项），导入 {2} 条快捷键（跳过 {3} 条重复项）{4}。"));

        // Emmet: Wrap with Abbreviation.
        map.Add("emmet.wrapUnsupported", ("Emmet Wrap with Abbreviation is not supported for the current language.", "当前语言不支持 Emmet 缩写包装。"));
        map.Add("emmet.wrapTitle", ("Emmet: Wrap with Abbreviation", "Emmet: 使用缩写包装"));
        map.Add("emmet.wrapPrompt", ("Enter an Emmet abbreviation to wrap the current selection or line (supports div.box>section, ul>li*, etc.)", "输入 Emmet 缩写以包装当前选区或当前行（支持 div.box>section、ul>li* 等）"));
        map.Add("emmet.wrapPlaceholder", ("e.g. div.box>section or ul>li*", "例如 div.box>section 或 ul>li*"));
        map.Add("emmet.invalidAbbreviation", ("Invalid Emmet abbreviation.", "无效的 Emmet 缩写。"));

        // Key chord guide overlay.
        map.Add("chord.cancelTitle", ("Cancel Chord (Esc)", "取消组合键 (Esc)"));
        map.Add("chord.cancel", ("Cancel Chord", "取消组合键"));
        map.Add("chord.waiting", ("Waiting for second key of chord: {0}", "等待组合键第二个按键: {0}"));
        map.Add("chord.clickToRun", ("Click an item to run it", "点击条目立即执行"));
        map.Add("chord.escToCancel", ("Esc to cancel", "Esc 取消"));
        });
    }
}

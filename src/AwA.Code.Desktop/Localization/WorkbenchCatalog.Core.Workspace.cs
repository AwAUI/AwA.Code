namespace AwA.Code.Desktop.Localization;

internal sealed partial class WorkbenchCatalog
{
    static partial void AddCoreWorkspaceMessages(Dictionary<string, (string, string)> map)
    {
        // VsCodeProfileImporter
        map.Add("core.workspace.import.customDirectory", ("Custom Folder", "自定义目录"));
        map.Add("core.workspace.import.userDirNotFound", ("VS Code user folder not found: {0}", "未找到 VS Code 用户目录：{0}"));
        map.Add("core.workspace.import.userDirMissing", ("VS Code user folder does not exist: {0}", "VS Code 用户目录不存在：{0}"));
        map.Add("core.workspace.import.sourceSettingsInvalid", ("Unable to parse VS Code settings.json.", "无法解析 VS Code settings.json。"));
        map.Add("core.workspace.import.targetSettingsInvalid", ("The target AwA.Code settings.json is malformed.", "目标 AwA.Code settings.json 格式异常。"));
        map.Add("core.workspace.import.sourceKeybindingsInvalid", ("Unable to parse VS Code keybindings.json.", "无法解析 VS Code keybindings.json。"));
        map.Add("core.workspace.import.targetKeybindingsInvalid", ("The target AwA.Code keybindings.json is malformed.", "目标 AwA.Code keybindings.json 格式异常。"));
        map.Add("core.workspace.import.fileTooLarge", ("{0} exceeds the maximum allowed size ({1} MiB).", "{0} 超过最大允许大小（{1} MiB）。"));
        map.Add("core.workspace.import.parseErrorLocation", ("line {0}, column {1} ({2})", "第 {0} 行第 {1} 列（{2}）"));
        map.Add("core.workspace.import.syntaxError", ("syntax error", "语法错误"));
        map.Add("core.workspace.import.parseFailed", ("Failed to parse {0}: {1}.", "解析 {0} 失败：{1}。"));
        map.Add("core.workspace.import.rootNotObject", ("The root of {0} must be a JSON object (found {1}).", "{0} 根节点必须为 JSON 对象（实际为 {1}）。"));
        map.Add("core.workspace.import.rootNotArray", ("The root of {0} must be a JSON array (found {1}).", "{0} 根节点必须为 JSON 数组（实际为 {1}）。"));
        map.Add("core.workspace.import.readFailed", ("Failed to read {0}: {1}", "读取 {0} 失败：{1}"));

        // UnifiedTimelineMerger (LocalHistoryStore.cs)
        map.Add("core.workspace.timeline.localHistorySubtitle", ("Local History · {0}", "本地历史 · {0}"));
        map.Add("core.workspace.timeline.noCommitMessage", ("(no commit message)", "(无提交说明)"));
        map.Add("core.workspace.timeline.gitCommitByAuthor", ("Git Commit · {0}", "Git 提交 · {0}"));
        map.Add("core.workspace.timeline.gitCommit", ("Git Commit", "Git 提交"));
        map.Add("core.workspace.timeline.source.saved", ("Saved", "已保存"));
        map.Add("core.workspace.timeline.source.renamed", ("Renamed", "重命名"));
        map.Add("core.workspace.timeline.source.restored", ("Restored", "还原"));
        map.Add("core.workspace.timeline.source.deleted", ("Deleted", "已删除"));
        map.Add("core.workspace.timeline.source.created", ("Created", "已创建"));
        map.Add("core.workspace.timeline.source.refactored", ("Refactored", "重构"));
        map.Add("core.workspace.timeline.source.formatted", ("Formatted", "格式化"));
    }
}

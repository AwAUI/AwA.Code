using System.Collections.Frozen;
using System.Globalization;
using AwA.Arc;
using AwA.Code.Core;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Git;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

public sealed partial class Workbench
{
    private enum FolderGitStatus : byte
    {
        None = 0,
        Untracked = 1,
        Modified = 2,
        Conflict = 3,
    }

    private static readonly FrozenSet<string> DimmedExplorerFolderNames = new[]
    {
        "bin",
        "obj",
        "node_modules",
        ".git",
        ".vs",
        ".vscode",
        "__pycache__",
        "dist",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private readonly State<string> folder = new("");
    private readonly State<Dictionary<string, Entry[]>> expanded = new(new Dictionary<string, Entry[]>(Documents.PathComparer));
    private readonly State<string> query = new("");
    private readonly State<Entry[]> matches = new([]);
    private readonly State<bool> searching = new(false);
    private readonly State<bool> openEditorsExpanded = new(true);
    private CancellationTokenSource? search;
    private GitRepositorySnapshot? cachedFolderGitSnapshot;
    private Dictionary<string, FolderGitStatus>? cachedFolderGitStatuses;

    internal State<bool> OpenEditorsExpandedState => openEditorsExpanded;
    public bool IsOpenEditorsSectionExpanded => openEditorsExpanded.Peek();
    internal void SetOpenEditorsSectionExpandedOnUi(bool expandedState) => openEditorsExpanded.Value = expandedState;

    private void LoadWorkspace(string path)
    {
        Run(() => Task.Run(() =>
        {
            string? file = Directory.Exists(path) ? null : path;
            var root = Path.TrimEndingDirectorySeparator(file is null ? path : Path.GetDirectoryName(path)!);
            return (root, file, children: WorkspaceFiles.Children(root));
        }), data =>
        {
            folder.Value = data.root;
            OnLayoutRecoveryWorkspaceChanged(data.root);
            expanded.Value = new(Documents.PathComparer) { [data.root] = data.children };
            if (!hasExplicitInitialView) sidebar.Value = View.Files;
            Search("");
            if (data.file is not null) Open(data.file);
            else TryOpenStartupReadmeIfConfiguredOnUi(data.root);
            if (extensionCatalogLoadedOnMount)
                ScheduleWorkspaceCSharpRecommendationCheckOnUi(data.root);
        });
    }

    internal void TryOpenStartupReadmeIfConfiguredOnUi(string? workspaceRoot = null)
    {
        if (startupReadmeAttempted || tabs.Peek().Length > 0)
            return;

        if (!string.Equals(CurrentStartupEditor, "readme", StringComparison.OrdinalIgnoreCase))
            return;

        if (!string.IsNullOrWhiteSpace(initialPath) && File.Exists(initialPath))
            return;

        var root = string.IsNullOrWhiteSpace(workspaceRoot) ? folder.Peek() : workspaceRoot;
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            return;

        try
        {
            foreach (var filePath in Directory.EnumerateFiles(root))
            {
                var fileName = Path.GetFileName(filePath);
                if (string.Equals(fileName, "README.md", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(fileName, "README.markdown", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(fileName, "README", StringComparison.OrdinalIgnoreCase))
                {
                    startupReadmeAttempted = true;
                    Open(filePath);
                    return;
                }
            }
        }
        catch
        {
            // Best-effort startup README detection.
        }
    }

    private void ToggleDirectory(string path)
    {
        var next = new Dictionary<string, Entry[]>(expanded.Peek(), Documents.PathComparer);
        if (next.Remove(path)) { expanded.Value = next; return; }
        Run(() => Task.Run(() => WorkspaceFiles.Children(path)), entries =>
        {
            next[path] = entries;
            expanded.Value = next;
        });
    }

    private void Search(string input)
    {
        search?.Cancel();
        search?.Dispose();
        search = null;
        query.Value = input;
        matches.Value = [];
        var term = input.Trim();
        searching.Value = term.Length > 0;
        if (term.Length == 0) return;
        search = new CancellationTokenSource();
        _ = FindAsync(folder.Peek(), term, search.Token);
    }

    private async Task FindAsync(string root, string term, CancellationToken token)
    {
        try
        {
            await Task.Delay(150, token).ConfigureAwait(false);
            var results = await Task.Run(() => WorkspaceFiles.Find(root, term, token), token).ConfigureAwait(false);
            Post(() =>
            {
                if (token.IsCancellationRequested) return;
                matches.Value = results;
                searching.Value = false;
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Post(() =>
            {
                if (token.IsCancellationRequested) return;
                error.Value = ex.Message;
                searching.Value = false;
            });
        }
    }

    private string FolderName => Path.GetFileName(folder.Value) is { Length: > 0 } name ? name : folder.Value;

    private void CollapseAllExplorerDirectoriesOnUi()
    {
        var root = folder.Peek();
        if (string.IsNullOrEmpty(root))
            return;

        var currentExpanded = expanded.Peek();
        if (currentExpanded.TryGetValue(root, out var rootChildren))
        {
            expanded.Value = new(Documents.PathComparer) { [root] = rootChildren };
        }
        else
        {
            expanded.Value = new(Documents.PathComparer);
        }
    }

    private Dictionary<string, FolderGitStatus>? GetFolderGitStatusMapOnUi()
    {
        var scmStatus = gitStatus.Value;
        if (!scmStatus.IsRepository || !scmStatus.HasChanges)
            return null;

        if (ReferenceEquals(cachedFolderGitSnapshot, scmStatus))
            return cachedFolderGitStatuses;

        var map = new Dictionary<string, FolderGitStatus>(StringComparer.Ordinal);
        Accumulate(map, scmStatus.UntrackedFiles, FolderGitStatus.Untracked);
        Accumulate(map, scmStatus.StagedChanges, FolderGitStatus.Modified);
        Accumulate(map, scmStatus.WorkingTreeChanges, FolderGitStatus.Modified);
        Accumulate(map, scmStatus.MergeConflicts, FolderGitStatus.Conflict);

        cachedFolderGitSnapshot = scmStatus;
        cachedFolderGitStatuses = map;
        return map;

        static void Accumulate(
            Dictionary<string, FolderGitStatus> acc,
            IReadOnlyList<GitFileChange> changes,
            FolderGitStatus status)
        {
            for (int i = 0; i < changes.Count; i++)
            {
                var fullPath = changes[i].FullPath;
                if (string.IsNullOrWhiteSpace(fullPath))
                    continue;

                var normalizedFile = NormalizeRealPathKey(fullPath);
                var dir = Path.GetDirectoryName(normalizedFile);
                while (!string.IsNullOrEmpty(dir))
                {
                    var trimmed = Path.TrimEndingDirectorySeparator(dir);
                    if (trimmed.Length == 0)
                        break;

                    if (!acc.TryGetValue(trimmed, out var existing) || status > existing)
                        acc[trimmed] = status;

                    var parent = Path.GetDirectoryName(trimmed);
                    if (string.IsNullOrEmpty(parent) || string.Equals(parent, trimmed, StringComparison.Ordinal))
                        break;
                    dir = parent;
                }
            }
        }
    }

    private static void AppendExplorerIndentGuides(NodeList children, int guideCount)
    {
        for (int level = 0; level < guideCount; level++)
        {
            var guide = new Div
            {
                Class = "wb-tree-indent-guide",
                Style = string.Create(CultureInfo.InvariantCulture, $"left:{22 + 10 * level}px;"),
            };
            guide.Attributes["data-slot"] = "explorer-indent-guide";
            children.Add(guide);
        }
    }

    private Node FileRow(string path, int depth, EditorTab? changed = null, bool showPath = false, bool inheritedDimmed = false)
    {
        if (changed is null &&
            explorerInlineRename.Value is { } renameSession &&
            Documents.PathComparer.Equals(renameSession.TargetPath, path))
        {
            return new ExplorerInlineRenameBar(this, renameSession, depth) { Key = renameSession };
        }

        var name = Path.GetFileName(path);
        var tab = tabs.Value.FirstOrDefault(t => Documents.PathComparer.Equals(t.Document.Path, path));
        bool active = tab != null && tab.Session == current.Value?.Session;
        var label = showPath ? Path.GetRelativePath(folder.Value, path) : name;
        var visual = GetFileVisualStatusOnUi(path, tab);

        var labelClass = "wb-truncate";
        if (visual.ErrorCount > 0)
            labelClass += " wb-diag-error";
        else if (visual.WarningCount > 0)
            labelClass += " wb-diag-warning";
        else if (visual.GitStatusLetter == "C")
            labelClass += " wb-diag-error";
        else if (visual.GitStatusLetter == "U")
            labelClass += " wb-git-untracked";
        else if (visual.GitStatusLetter is "M" or "A" or "D" || tab?.Dirty.Value == true)
            labelClass += " wb-git-modified";

        var rowChildren = new NodeList();
        if (changed is null && !showPath && depth > 0)
            AppendExplorerIndentGuides(rowChildren, depth);
        rowChildren.Add(FileIcon(name));
        rowChildren.Add(new Text(label) { Class = labelClass });

        if (visual.ErrorCount > 0)
        {
            var errText = visual.ErrorCount > 9 ? "9+" : visual.ErrorCount.ToString(CultureInfo.InvariantCulture);
            var errBadge = new Text(errText) { Class = "wb-file-badge wb-diag-error" };
            errBadge.Attributes["data-slot"] = "explorer-file-badge";
            errBadge.Attributes["data-severity"] = "error";
            rowChildren.Add(errBadge);
        }
        else if (visual.WarningCount > 0)
        {
            var warnIcon = new Svg(ArcIcons.TriangleAlert)
            {
                Style = "width:12px;height:12px;flex-shrink:0;pointer-events:none;color:#cca700;",
            };
            var warnBadge = new Div
            {
                Class = "wb-file-badge wb-diag-warning",
                Children = [warnIcon],
            };
            warnBadge.Attributes["data-slot"] = "explorer-file-badge";
            warnBadge.Attributes["data-severity"] = "warning";
            warnBadge.Attributes["title"] = $"{visual.WarningCount} 个警告";
            rowChildren.Add(warnBadge);
        }
        else if (!string.IsNullOrEmpty(visual.GitStatusLetter))
        {
            var gitClass = visual.GitStatusLetter switch
            {
                "C" => "wb-file-badge wb-diag-error",
                "U" => "wb-file-badge wb-git-untracked",
                _ => "wb-file-badge wb-git-modified",
            };
            var gitBadge = new Text(visual.GitStatusLetter) { Class = gitClass };
            gitBadge.Attributes["data-slot"] = "explorer-file-git-badge";
            rowChildren.Add(gitBadge);
        }
        else if (tab?.Dirty.Value == true)
        {
            rowChildren.Add(new Text("M") { Class = "wb-file-badge wb-git-modified" });
        }

        var rowClass = "wb-file";
        if (active) rowClass += " wb-current";
        if (inheritedDimmed) rowClass += " wb-explorer-dimmed";

        var row = ActionButton(path, rowClass,
            () => { if (changed is null) OpenFileFromExplorerMenuOnUi(path); else Compare(changed); },
            [.. rowChildren]);
        var isCut = explorerFileClipboard.Value is { IsCut: true } clip &&
            Documents.PathComparer.Equals(clip.FullPath, path);
        row.Style = isCut
            ? $"padding-left:{20 + 10 * depth}px;opacity:0.55;"
            : $"padding-left:{20 + 10 * depth}px";
        row.Key = path;
        if (changed is null)
        {
            row.Attributes["data-slot"] = "explorer-file-row";
            row.Attributes["data-path"] = path;
            if (inheritedDimmed)
                row.Attributes["data-dimmed"] = "true";
            row.OnPointerDown = e =>
            {
                if (e.Button != PointerButtons.Right)
                    return;
                e.PreventDefault();
                e.StopPropagation();
                OpenExplorerContextMenuOnUi(
                    targetPath: path,
                    isDirectory: false,
                    isWorkspaceRoot: false,
                    isEmptyArea: false,
                    anchor: e.Position);
            };
        }
        return row;
    }

    private void Tree(
        NodeList rows,
        string path,
        int depth,
        Dictionary<string, FolderGitStatus>? folderGitStatuses = null,
        bool inheritedDimmed = false)
    {
        var open = expanded.Value.TryGetValue(path, out var children);
        var motionLevel = ArcThemeManager.MotionLevel;
        var chevron = new Svg(ArcIcons.ChevronRight)
        {
            Style = WorkbenchMotion.ChevronStyle(open, 14, motionLevel),
        };
        bool currentDimmed = inheritedDimmed;

        if (depth == 0)
        {
            folderGitStatuses ??= GetFolderGitStatusMapOnUi();

            // Keep original folder casing (e.g. "ArcGallery") matching modern VS Code Explorer.
            var rootActions = new NodeList();
            var inlineCreateRows = new NodeList();
            AppendExplorerCreationToolsOnUi(rootActions, inlineCreateRows);

            var refreshBtn = ActionButton(
                "刷新",
                "wb-tool",
                () => LoadWorkspace(folder.Peek()),
                Glyph(ArcIcons.RefreshCw, 14));
            refreshBtn.Attributes["data-slot"] = "explorer-refresh";
            rootActions.Add(new Tooltip
            {
                Key = "刷新资源管理器",
                Content = "刷新资源管理器",
                Side = AwAUI.Controls.Primitives.Side.Bottom,
                Children = [refreshBtn],
            });

            var collapseAllBtn = ActionButton(
                "全部折叠",
                "wb-tool",
                CollapseAllExplorerDirectoriesOnUi,
                Glyph(ArcIcons.ChevronsDownUp, 14));
            collapseAllBtn.Attributes["data-slot"] = "explorer-collapse-all";
            rootActions.Add(new Tooltip
            {
                Key = "在资源管理器中折叠文件夹",
                Content = "在资源管理器中折叠文件夹",
                Side = AwAUI.Controls.Primitives.Side.Bottom,
                Children = [collapseAllBtn],
            });

            var rootToggle = ActionButton(
                path,
                "wb-folder wb-folder-root-toggle",
                () => ToggleDirectory(path),
                chevron,
                new Text(FolderName) { Class = "wb-truncate" });
            rootToggle.Attributes["data-slot"] = "explorer-root-toggle";
            rootToggle.Attributes["aria-expanded"] = open ? "true" : "false";

            var rootRow = new Div
            {
                Key = "root:" + path,
                Class = "wb-folder-root-row",
                OnPointerDown = e =>
                {
                    if (e.Button != PointerButtons.Right)
                        return;
                    e.PreventDefault();
                    e.StopPropagation();
                    OpenExplorerContextMenuOnUi(
                        targetPath: path,
                        isDirectory: true,
                        isWorkspaceRoot: true,
                        isEmptyArea: false,
                        anchor: e.Position);
                },
                Children =
                [
                    rootToggle,
                    new Div { Class = "wb-folder-root-actions", Children = rootActions },
                ],
            };
            rootRow.Attributes["data-slot"] = "explorer-root-row";
            rootRow.Attributes["data-path"] = path;
            rows.Add(rootRow);

            for (int i = 0; i < inlineCreateRows.Count; i++)
                rows.Add(inlineCreateRows[i]);
        }
        else if (explorerInlineRename.Value is { } renameSession &&
                 Documents.PathComparer.Equals(renameSession.TargetPath, path))
        {
            rows.Add(new ExplorerInlineRenameBar(this, renameSession, depth) { Key = renameSession });
        }
        else
        {
            var label = Path.GetFileName(path);
            currentDimmed = inheritedDimmed || DimmedExplorerFolderNames.Contains(label);

            var folderGitStatus = FolderGitStatus.None;
            if (folderGitStatuses is not null)
            {
                var folderKey = Path.TrimEndingDirectorySeparator(NormalizeRealPathKey(path));
                folderGitStatuses.TryGetValue(folderKey, out folderGitStatus);
            }

            var labelClass = folderGitStatus switch
            {
                FolderGitStatus.Conflict => "wb-truncate wb-diag-error",
                FolderGitStatus.Modified => "wb-truncate wb-git-modified",
                FolderGitStatus.Untracked => "wb-truncate wb-git-untracked",
                _ => "wb-truncate",
            };

            var rowChildren = new NodeList();
            if (depth > 1)
                AppendExplorerIndentGuides(rowChildren, depth - 1);
            rowChildren.Add(chevron);
            rowChildren.Add(new Text(label) { Class = labelClass });

            string? gitStatusAttr = null;
            if (folderGitStatus != FolderGitStatus.None)
            {
                var (dotClass, statusName, dotTitle) = folderGitStatus switch
                {
                    FolderGitStatus.Conflict => ("wb-explorer-folder-git-dot wb-explorer-folder-git-dot-conflict", "conflict", "包含合并冲突"),
                    FolderGitStatus.Modified => ("wb-explorer-folder-git-dot wb-explorer-folder-git-dot-modified", "modified", "包含已修改的文件"),
                    _ => ("wb-explorer-folder-git-dot wb-explorer-folder-git-dot-untracked", "untracked", "包含未跟踪的文件"),
                };
                gitStatusAttr = statusName;
                var dot = new Div { Class = dotClass };
                dot.Attributes["data-slot"] = "explorer-folder-git-dot";
                dot.Attributes["data-git-status"] = statusName;
                dot.Attributes["title"] = dotTitle;
                rowChildren.Add(dot);
            }

            var rowClass = currentDimmed
                ? "wb-file wb-dir-row wb-explorer-dimmed"
                : "wb-file wb-dir-row";
            var row = ActionButton(path, rowClass, () => ToggleDirectory(path), [.. rowChildren]);
            var isCut = explorerFileClipboard.Value is { IsCut: true } clip &&
                Documents.PathComparer.Equals(clip.FullPath, path);
            row.Style = isCut
                ? $"padding-left:{6 + 10 * depth}px;opacity:0.55;"
                : $"padding-left:{6 + 10 * depth}px";
            row.Key = path;
            row.Attributes["aria-expanded"] = open ? "true" : "false";
            row.Attributes["data-slot"] = "explorer-folder-row";
            row.Attributes["data-path"] = path;
            if (currentDimmed)
                row.Attributes["data-dimmed"] = "true";
            if (gitStatusAttr is not null)
                row.Attributes["data-git-status"] = gitStatusAttr;
            row.OnPointerDown = e =>
            {
                if (e.Button != PointerButtons.Right)
                    return;
                e.PreventDefault();
                e.StopPropagation();
                OpenExplorerContextMenuOnUi(
                    targetPath: path,
                    isDirectory: true,
                    isWorkspaceRoot: false,
                    isEmptyArea: false,
                    anchor: e.Position);
            };
            rows.Add(row);
        }

        if (children is null) return;
        if (depth > 0 &&
            explorerInlineCreate.Value is { TargetDirectory: { } targetDir } createSession &&
            Documents.PathComparer.Equals(targetDir, path))
        {
            var nestedWrap = new Div
            {
                Key = createSession,
                Style = string.Create(CultureInfo.InvariantCulture, $"padding-left:{Math.Clamp(10 * depth, 8, 72)}px;"),
                OnPointerDown = e => e.StopPropagation(),
                Children = [new ExplorerInlineCreateBar(this, createSession) { Key = createSession }],
            };
            nestedWrap.Attributes["data-slot"] = "explorer-inline-create-subfolder-host";
            nestedWrap.Attributes["data-target-dir"] = targetDir;
            rows.Add(nestedWrap);
        }
        foreach (var child in children)
        {
            if (child.IsDirectory) Tree(rows, child.Path, depth + 1, folderGitStatuses, currentDimmed);
            else rows.Add(FileRow(child.Path, depth, inheritedDimmed: currentDimmed));
        }
    }

    internal void OpenSearchSidebarFromCommandOnUi(bool expandReplace)
    {
        ClearCustomActivityContainerOnUi();
        bool alreadyOpen = sidebar.Peek() == View.Search;
        if (expandReplace && !workspaceSearchReplaceExpanded.Peek())
            workspaceSearchReplaceExpanded.Value = true;
        if (!alreadyOpen)
            sidebar.Value = View.Search;
        else
            FocusMountedSlotElementOnUi(expandReplace ? "search-replace-input" : "search-query-input");
    }

    internal void OpenSourceControlSidebarFromCommandOnUi()
    {
        ClearCustomActivityContainerOnUi();
        sidebar.Value = View.Changes;
        TriggerRefreshGitStatus();
    }

    internal void OpenDebugSidebarFromCommandOnUi()
    {
        ClearCustomActivityContainerOnUi();
        sidebar.Value = View.Debug;
    }

    internal void OpenSettingsSidebarFromCommandOnUi()
    {
        ClearCustomActivityContainerOnUi();
        sidebar.Value = View.Settings;
    }

    internal void StartExplorerNewFileFromCommandOnUi()
    {
        ClearCustomActivityContainerOnUi();
        sidebar.Value = View.Files;
        StartInlineExplorerCreateOnUi(isFolder: false);
    }

    internal void StartExplorerNewFolderFromCommandOnUi()
    {
        ClearCustomActivityContainerOnUi();
        sidebar.Value = View.Files;
        StartInlineExplorerCreateOnUi(isFolder: true);
    }

    private void FocusMountedSlotElementOnUi(string slotName)
    {
        if (Root?.RootElement is not { } root)
            return;

        var target = FindFirstBySlot(root, slotName);
        target?.Focus();

        static Element? FindFirstBySlot(Element node, string slot)
        {
            if (string.Equals(node.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
                return node;
            foreach (var child in node.Children)
            {
                if (FindFirstBySlot(child, slot) is { } found)
                    return found;
            }
            return null;
        }
    }

    private Node Sidebar()
    {
        if (TryBuildCustomActivityContainerSidebarOnUi() is { } customSidebar)
            return customSidebar;

        if (sidebar.Value is not { } view) return new Div { Class = "wb-hidden" };
        var label = view switch
        {
            View.Files => "资源管理器",
            View.Changes => "源代码管理",
            View.Search => "搜索",
            View.Debug => "运行和调试",
            View.Extensions => "扩展",
            _ => "设置",
        };
        var body = new NodeList();
        var heading = new NodeList { new Text(label), new Div { Class = "wb-fill" } };
        Node content;
        switch (view)
        {
            case View.Files:
            {
                if (folder.Value.Length > 0)
                {
                    Tree(body, folder.Value, 0);
                }
                else
                {
                    heading.Add(Tool("打开文件", ArcIcons.File, () => Pick(false)));
                    heading.Add(Tool("打开文件夹", ArcIcons.FolderOpen, () => Pick(true)));
                    body.Add(new Text("尚未打开文件夹。") { Class = "wb-hint" });
                }
                var explorerFilesBox = new Div
                {
                    Class = "wb-tree wb-explorer-files",
                    OnPointerDown = e =>
                    {
                        if (e.Button != PointerButtons.Right)
                            return;
                        e.PreventDefault();
                        e.StopPropagation();
                        OpenExplorerContextMenuOnUi(
                            targetPath: folder.Peek(),
                            isDirectory: true,
                            isWorkspaceRoot: true,
                            isEmptyArea: true,
                            anchor: e.Position);
                    },
                    Children = body,
                };
                explorerFilesBox.Attributes["data-slot"] = "explorer-files-area";
                var explorerChildren = new NodeList
                {
                    BuildOpenEditorsSectionOnUi(),
                    explorerFilesBox,
                    BuildOutlineSectionOnUi(),
                    BuildTimelineSectionOnUi(),
                };
                AppendExplorerExtensionViewSectionsOnUi(explorerChildren);
                content = new Div
                {
                    Key = view,
                    Class = "wb-explorer-split",
                    Children = explorerChildren,
                };
                break;
            }
            case View.Search:
                RenderSearchSidebarOnUi(heading, body);
                content = new Div { Key = view, Class = "wb-sidebar-body", Children = body };
                break;
            case View.Changes:
                RenderSourceControlSidebarOnUi(heading, body);
                content = new Div { Key = view, Class = "wb-tree", Children = body };
                break;
            case View.Debug:
                RenderDebugSidebarOnUi(heading, body);
                content = new Div { Key = view, Class = "wb-tree", Children = body };
                break;
            case View.Extensions:
                ExtensionsSidebar(heading, body);
                content = new Div { Key = view, Class = "wb-tree", Children = body };
                break;
            default:
                RenderSettingsSidebarOnUi(heading, body);
                content = new Div { Key = view, Class = "wb-sidebar-body", Children = body };
                break;
        }
        var sidebarChildren = new NodeList
        {
            new Div { Class = "wb-section", Children = heading },
            content,
        };
        if (RenderExplorerAndTabContextMenuOverlayFallbackForExplorerOnUi() is { } fallbackOverlay)
            sidebarChildren.Add(fallbackOverlay);
        return new Div { Class = "wb-sidebar", Children = sidebarChildren };
    }

    private Node BuildOpenEditorsSectionOnUi()
    {
        var isExpanded = openEditorsExpanded.Value;
        var allGroups = groups.Value;
        var allTabs = tabs.Value;
        var activeTab = current.Value;
        var wsRoot = folder.Value;
        var motionLevel = ArcThemeManager.MotionLevel;

        var orderedTabs = new List<EditorTab>(allTabs.Length);
        for (int g = 0; g < allGroups.Length; g++)
        {
            var group = allGroups[g];
            for (int t = 0; t < allTabs.Length; t++)
            {
                if (ReferenceEquals(allTabs[t].Group, group) && !allTabs[t].Session.IsDisposed)
                    orderedTabs.Add(allTabs[t]);
            }
        }

        // Count duplicate filenames so colliding names display a muted relative folder hint.
        var nameCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < orderedTabs.Count; i++)
        {
            var name = orderedTabs[i].Document.Name;
            nameCounts[name] = nameCounts.GetValueOrDefault(name) + 1;
        }

        var chevron = new Svg(ArcIcons.ChevronRight)
        {
            Style = WorkbenchMotion.ChevronStyle(isExpanded, 14, motionLevel),
        };

        var countBadge = new Div
        {
            Class = "wb-problem-count-badge",
            Children = [new Text(orderedTabs.Count.ToString(CultureInfo.InvariantCulture))],
        };
        countBadge.Attributes["data-slot"] = "explorer-open-editors-count";

        var headerToggleBtn = new Button
        {
            Class = "wb-button wb-folder wb-outline-toggle",
            Style = "flex:1;min-width:0;height:22px;padding-left:4px;gap:4px;font-size:11px;font-weight:600;",
            OnClick = _ => openEditorsExpanded.Value = !openEditorsExpanded.Peek(),
            Children =
            [
                chevron,
                new Text("打开的编辑器") { Class = "wb-truncate" },
                countBadge,
            ],
        };
        headerToggleBtn.Attributes["type"] = "button";
        headerToggleBtn.Attributes["title"] = isExpanded ? "折叠打开的编辑器" : "展开打开的编辑器";
        headerToggleBtn.Attributes["aria-label"] = "打开的编辑器";
        headerToggleBtn.Attributes["aria-expanded"] = isExpanded ? "true" : "false";
        headerToggleBtn.Attributes["data-slot"] = "explorer-open-editors-header";

        var saveAllBtn = ActionButton(
            "全部保存",
            "wb-tool",
            SaveAllDirtyFromCommandOnUi,
            Glyph(ArcIcons.Download, 13));
        saveAllBtn.Style = "width:20px;height:20px;";
        saveAllBtn.Attributes["data-slot"] = "explorer-open-editors-save-all";

        var closeAllBtn = ActionButton(
            "全部关闭",
            "wb-tool",
            CloseAllOpenEditorsOnUi,
            Glyph(ArcIcons.X, 13));
        closeAllBtn.Style = "width:20px;height:20px;";
        closeAllBtn.Attributes["data-slot"] = "explorer-open-editors-close-all";

        var header = new Div
        {
            Class = "wb-outline-header",
            Style = "display:flex;flex-direction:row;align-items:center;height:22px;flex-shrink:0;padding-right:4px;border-top:0;border-bottom:1px solid var(--wb-border);background:var(--wb-chrome);",
            Children =
            [
                headerToggleBtn,
                new Tooltip { Key = "open-editors-save-all", Content = "全部保存", Side = AwAUI.Controls.Primitives.Side.Bottom, Children = [saveAllBtn] },
                new Tooltip { Key = "open-editors-close-all", Content = "全部关闭", Side = AwAUI.Controls.Primitives.Side.Bottom, Children = [closeAllBtn] },
            ],
        };

        var sectionChildren = new NodeList { header };

        if (isExpanded)
        {
            var listChildren = new NodeList();
            if (orderedTabs.Count == 0)
            {
                listChildren.Add(new Text("没有打开的编辑器")
                {
                    Style = "padding:4px 16px 6px;font-size:11px;color:#8c8c8c;",
                });
            }
            else
            {
                for (int i = 0; i < orderedTabs.Count; i++)
                {
                    var tab = orderedTabs[i];
                    var capturedTab = tab;
                    var path = tab.Document.Path;
                    var fileName = tab.Document.Name;
                    bool isActive = ReferenceEquals(activeTab, tab);
                    bool isDirty = tab.Dirty.Value;
                    var visual = GetFileVisualStatusOnUi(path, tab);

                    var labelClass = "wb-truncate";
                    if (visual.ErrorCount > 0)
                        labelClass += " wb-diag-error";
                    else if (visual.WarningCount > 0)
                        labelClass += " wb-diag-warning";
                    else if (visual.GitStatusLetter == "C")
                        labelClass += " wb-diag-error";
                    else if (visual.GitStatusLetter == "U")
                        labelClass += " wb-git-untracked";
                    else if (visual.GitStatusLetter is "M" or "A" or "D" || isDirty)
                        labelClass += " wb-git-modified";

                    var contentNodes = new NodeList
                    {
                        FileIcon(fileName),
                        new Text(fileName) { Class = labelClass, Style = "flex-shrink:1;" },
                    };

                    if (nameCounts.GetValueOrDefault(fileName) > 1)
                    {
                        var folderHint = FormatOpenEditorFolderHint(wsRoot, path);
                        if (!string.IsNullOrEmpty(folderHint))
                        {
                            contentNodes.Add(new Text(folderHint)
                            {
                                Class = "wb-truncate",
                                Style = "font-size:11px;color:#8c8c8c;margin-left:3px;flex-shrink:2;",
                            });
                        }
                    }

                    contentNodes.Add(new Div { Class = "wb-fill" });

                    if (isDirty)
                    {
                        var dirtyDot = new Text("●")
                        {
                            Style = "font-size:9px;color:#e2c08d;flex-shrink:0;margin-right:2px;",
                        };
                        dirtyDot.Attributes["data-slot"] = "explorer-open-editor-dirty";
                        dirtyDot.Attributes["title"] = "未保存的更改";
                        contentNodes.Add(dirtyDot);
                    }

                    var closeBtn = new Button
                    {
                        Class = "wb-button wb-close",
                        Style = "width:18px;height:18px;flex-shrink:0;",
                        OnClick = e =>
                        {
                            e.StopPropagation();
                            DispatchUiCommand("workbench.action.closeActiveEditor", CommandOrigin.Toolbar, CaptureTabTarget(capturedTab));
                        },
                        Children = [Glyph(ArcIcons.X, 12)],
                    };
                    closeBtn.Attributes["type"] = "button";
                    closeBtn.Attributes["title"] = $"关闭 {fileName}";
                    closeBtn.Attributes["aria-label"] = $"从打开的编辑器中关闭 {fileName}";
                    closeBtn.Attributes["data-slot"] = "explorer-open-editor-close";
                    closeBtn.Attributes["data-path"] = path;
                    closeBtn.Attributes["data-editor-id"] = tab.EditorId;
                    contentNodes.Add(closeBtn);

                    var row = new Div
                    {
                        Key = $"open-editor:{tab.EditorId}",
                        Class = isActive ? "wb-open-editor-row wb-current" : "wb-open-editor-row",
                        OnClick = _ => Activate(capturedTab),
                        OnPointerDown = e =>
                        {
                            if (e.Button != PointerButtons.Right)
                                return;
                            e.PreventDefault();
                            e.StopPropagation();
                            OpenTabContextMenuOnUi(capturedTab, e.Position);
                        },
                        Children = contentNodes,
                    };
                    row.Attributes["data-slot"] = "explorer-open-editor-row";
                    row.Attributes["data-path"] = path;
                    row.Attributes["data-editor-id"] = tab.EditorId;
                    row.Attributes["data-active"] = isActive ? "true" : "false";
                    row.Attributes["title"] = path;
                    listChildren.Add(row);
                }
            }

            var list = new Div
            {
                Style = "display:flex;flex-direction:column;max-height:180px;overflow-y:auto;overflow-x:hidden;padding:2px 0 4px;",
                Children = listChildren,
            };
            list.Attributes["data-slot"] = "explorer-open-editors-list";
            sectionChildren.Add(list);
        }

        var section = new Div
        {
            Key = "explorer-open-editors",
            Class = "wb-outline-section",
            Style = "border-bottom:1px solid var(--wb-border);",
            Children = sectionChildren,
        };
        section.Attributes["data-slot"] = "explorer-open-editors";
        section.Attributes["data-open-count"] = orderedTabs.Count.ToString(CultureInfo.InvariantCulture);
        return section;
    }

    private static string FormatOpenEditorFolderHint(string workspaceRoot, string filePath)
    {
        try
        {
            var dir = Path.GetDirectoryName(filePath);
            if (string.IsNullOrEmpty(dir))
                return string.Empty;

            if (!string.IsNullOrWhiteSpace(workspaceRoot))
            {
                var rel = Path.GetRelativePath(workspaceRoot, dir);
                if (!string.IsNullOrEmpty(rel) && rel != "." && !rel.StartsWith("..", StringComparison.Ordinal))
                    return rel.Replace('\\', '/');
            }

            return Path.GetFileName(dir);
        }
        catch
        {
            return string.Empty;
        }
    }
}

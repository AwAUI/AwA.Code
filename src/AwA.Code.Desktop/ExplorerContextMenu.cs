using System.Globalization;
using AwA.Arc;
using AwA.Code.Core;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.Git;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

internal enum ExplorerOrTabContextMenuKind
{
    ExplorerFile = 0,
    ExplorerFolder = 1,
    ExplorerWorkspaceRoot = 2,
    ExplorerEmptyArea = 3,
    EditorTab = 4,
    ScmCommit = 5,
}

internal sealed record ExplorerContextMenuItem(
    string Id,
    string Label,
    bool IsSeparator = false,
    bool IsDisabled = false,
    string? ShortcutText = null,
    Action? Invoke = null)
{
    public bool IsSelectable => !IsSeparator && !IsDisabled;

    public static ExplorerContextMenuItem Separator(string key) =>
        new(key, string.Empty, IsSeparator: true);
}

internal sealed record ExplorerOrTabContextMenuSession(
    ExplorerOrTabContextMenuKind Kind,
    string? TargetPath,
    Point Anchor,
    Element? PreviousFocus,
    IReadOnlyList<ExplorerContextMenuItem> Items);

public sealed partial class Workbench
{
    private readonly State<ExplorerOrTabContextMenuSession?> explorerOrTabContextMenu =
        new((ExplorerOrTabContextMenuSession?)null);

    private bool explorerContextMenuHostedByRoot;
    private bool explorerContextMenuHostedByExternalHarness;

    public bool IsExplorerOrTabContextMenuOpen => explorerOrTabContextMenu.Peek() is not null;

    internal State<ExplorerOrTabContextMenuSession?> ExplorerOrTabContextMenuState => explorerOrTabContextMenu;

    internal void CloseExplorerOrTabContextMenuOnUi() =>
        CloseExplorerOrTabContextMenuCoreOnUi(restoreFocus: true);

    internal void CloseExplorerOrTabContextMenuCoreOnUi(bool restoreFocus)
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(() => CloseExplorerOrTabContextMenuCoreOnUi(restoreFocus));
            return;
        }

        var currentSession = explorerOrTabContextMenu.Peek();
        if (currentSession is null)
            return;

        explorerOrTabContextMenu.Value = null;

        if (restoreFocus &&
            prompt.Peek() is null &&
            trustPrompt.Peek() is null &&
            !IsWorkspaceTrustPromptOpenOnUi &&
            quickPick.Peek() is null &&
            !palette.Peek() &&
            !settingsModalOpen.Peek())
        {
            if (currentSession.PreviousFocus is { IsAttached: true } previous)
                previous.Focus();
        }
    }

    internal void OpenExplorerContextMenuOnUi(
        string targetPath,
        bool isDirectory,
        bool isWorkspaceRoot,
        bool isEmptyArea,
        Point anchor)
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(() => OpenExplorerContextMenuOnUi(targetPath, isDirectory, isWorkspaceRoot, isEmptyArea, anchor));
            return;
        }

        EnsureSettingsAndExplorerLifecycleHooked();
        CloseEditorContextMenu(restoreFocus: false);
        CloseManageMenuOnUi();

        var effectivePath = string.IsNullOrWhiteSpace(targetPath) ? folder.Peek() : targetPath;
        var kind = isEmptyArea
            ? ExplorerOrTabContextMenuKind.ExplorerEmptyArea
            : isWorkspaceRoot
                ? ExplorerOrTabContextMenuKind.ExplorerWorkspaceRoot
                : isDirectory
                    ? ExplorerOrTabContextMenuKind.ExplorerFolder
                    : ExplorerOrTabContextMenuKind.ExplorerFile;

        var items = BuildExplorerContextMenuItems(kind, effectivePath);
        var previousFocus = Root?.FocusManager.FocusedElement;
        explorerOrTabContextMenu.Value = new ExplorerOrTabContextMenuSession(
            Kind: kind,
            TargetPath: effectivePath,
            Anchor: anchor,
            PreviousFocus: previousFocus,
            Items: items);
    }

    internal void OpenTabContextMenuOnUi(EditorTab tab, Point anchor)
    {
        ArgumentNullException.ThrowIfNull(tab);

        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(() => OpenTabContextMenuOnUi(tab, anchor));
            return;
        }

        if (tab.Session.IsDisposed || !tabs.Peek().Contains(tab))
            return;

        EnsureSettingsAndExplorerLifecycleHooked();
        CloseEditorContextMenu(restoreFocus: false);
        CloseManageMenuOnUi();

        var items = BuildTabContextMenuItems(tab);
        var previousFocus = Root?.FocusManager.FocusedElement;
        explorerOrTabContextMenu.Value = new ExplorerOrTabContextMenuSession(
            Kind: ExplorerOrTabContextMenuKind.EditorTab,
            TargetPath: tab.Document.Path,
            Anchor: anchor,
            PreviousFocus: previousFocus,
            Items: items);
    }

    internal void OpenScmCommitContextMenuOnUi(GitCommitSummary commit, Point anchor)
    {
        ArgumentNullException.ThrowIfNull(commit);

        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(() => OpenScmCommitContextMenuOnUi(commit, anchor));
            return;
        }

        if (string.IsNullOrWhiteSpace(commit.Oid))
            return;

        EnsureSettingsAndExplorerLifecycleHooked();
        CloseEditorContextMenu(restoreFocus: false);
        CloseManageMenuOnUi();

        var items = BuildScmCommitContextMenuItems(commit);
        var previousFocus = Root?.FocusManager.FocusedElement;
        explorerOrTabContextMenu.Value = new ExplorerOrTabContextMenuSession(
            Kind: ExplorerOrTabContextMenuKind.ScmCommit,
            TargetPath: commit.Oid,
            Anchor: anchor,
            PreviousFocus: previousFocus,
            Items: items);
    }

    private IReadOnlyList<ExplorerContextMenuItem> BuildScmCommitContextMenuItems(GitCommitSummary commit)
    {
        var status = gitStatus.Peek();
        bool isBusy = gitBusy.Peek();
        bool hasConflicts = status.HasConflicts;
        var capturedCommit = commit;

        return
        [
            new ExplorerContextMenuItem(
                "scm.commit.copyHash",
                L("scm.commitMenu.copyHash"),
                Invoke: () => CopyCommitHashOnUi(capturedCommit, shortHash: false)),
            new ExplorerContextMenuItem(
                "scm.commit.copyShortHash",
                L("scm.commitMenu.copyShortHash"),
                Invoke: () => CopyCommitHashOnUi(capturedCommit, shortHash: true)),
            new ExplorerContextMenuItem(
                "scm.commit.copyMessage",
                L("scm.commitMenu.copyMessage"),
                Invoke: () => CopyCommitMessageOnUi(capturedCommit)),
            ExplorerContextMenuItem.Separator("sep.scm.commit.1"),
            new ExplorerContextMenuItem(
                "scm.commit.viewDetails",
                L("scm.commitMenu.viewDetails"),
                Invoke: () => OpenGitCommitDetailsOnUi(capturedCommit)),
            ExplorerContextMenuItem.Separator("sep.scm.commit.2"),
            new ExplorerContextMenuItem(
                "scm.commit.createBranch",
                L("scm.commitMenu.createBranch"),
                IsDisabled: isBusy,
                Invoke: () => TriggerCreateBranchFromCommitOnUi(capturedCommit)),
            new ExplorerContextMenuItem(
                "scm.commit.checkout",
                L("scm.commitMenu.checkout"),
                IsDisabled: isBusy,
                Invoke: () => TriggerCheckoutGitCommitFromUi(capturedCommit)),
            new ExplorerContextMenuItem(
                "scm.commit.cherryPick",
                L("scm.commitMenu.cherryPick"),
                IsDisabled: isBusy || hasConflicts,
                Invoke: () => TriggerCherryPickGitCommitFromUi(capturedCommit)),
            new ExplorerContextMenuItem(
                "scm.commit.revert",
                L("scm.commitMenu.revert"),
                IsDisabled: isBusy || hasConflicts,
                Invoke: () => TriggerRevertGitCommitFromUi(capturedCommit)),
            ExplorerContextMenuItem.Separator("sep.scm.commit.3"),
            new ExplorerContextMenuItem(
                "scm.commit.resetSoft",
                L("scm.commitMenu.resetSoft"),
                IsDisabled: isBusy,
                Invoke: () => TriggerResetToGitCommitFromUi(capturedCommit, GitResetMode.Soft)),
            new ExplorerContextMenuItem(
                "scm.commit.resetMixed",
                L("scm.commitMenu.resetMixed"),
                IsDisabled: isBusy,
                Invoke: () => TriggerResetToGitCommitFromUi(capturedCommit, GitResetMode.Mixed)),
            new ExplorerContextMenuItem(
                "scm.commit.resetHard",
                L("scm.commitMenu.resetHard"),
                IsDisabled: isBusy,
                Invoke: () => TriggerResetToGitCommitFromUi(capturedCommit, GitResetMode.Hard)),
        ];
    }

    internal void MarkExplorerContextMenuHostedByWorkbenchRootOnUi()
    {
        explorerContextMenuHostedByRoot = true;
    }

    internal Node? RenderExplorerAndTabContextMenuOverlayForWorkbenchRootOnUi()
    {
        explorerContextMenuHostedByRoot = true;
        if (explorerContextMenuHostedByExternalHarness)
            return null;
        return RenderExplorerAndTabContextMenuOverlayCoreOnUi();
    }

    internal Node? RenderExplorerAndTabContextMenuOverlayOnUi()
    {
        explorerContextMenuHostedByRoot = true;
        explorerContextMenuHostedByExternalHarness = true;
        return RenderExplorerAndTabContextMenuOverlayCoreOnUi();
    }

    internal Node? RenderExplorerAndTabContextMenuOverlayFallbackForExplorerOnUi()
    {
        if (explorerContextMenuHostedByRoot)
            return null;
        return RenderExplorerAndTabContextMenuOverlayCoreOnUi();
    }

    private Node? RenderExplorerAndTabContextMenuOverlayCoreOnUi()
    {
        if (explorerOrTabContextMenu.Value is not { } session)
            return null;

        return new ExplorerAndTabContextMenuOverlay(this, session)
        {
            Key = session,
        };
    }

    private IReadOnlyList<ExplorerContextMenuItem> BuildExplorerContextMenuItems(
        ExplorerOrTabContextMenuKind kind,
        string targetPath)
    {
        bool isMac = OperatingSystem.IsMacOS();
        var revealOsLabel = isMac ? L("explorer.revealFinder") : L("explorer.revealSystem");
        var findInFolderShortcut = isMac ? "⇧⌥F" : "Ctrl+Shift+F";
        var cutShortcut = isMac ? "⌘X" : "Ctrl+X";
        var copyShortcut = isMac ? "⌘C" : "Ctrl+C";
        var pasteShortcut = isMac ? "⌘V" : "Ctrl+V";
        var copyPathShortcut = isMac ? "⌥⌘C" : "Shift+Alt+C";
        var copyRelPathShortcut = isMac ? "⇧⌥⌘C" : "Ctrl+K Ctrl+Shift+C";
        var deleteShortcut = isMac ? "⌘⌫" : "Delete";

        bool hasWorkspace = !string.IsNullOrWhiteSpace(TryResolveActiveWorkspaceRoot());
        bool hasClipboard = HasExplorerFileClipboard;
        var items = new List<ExplorerContextMenuItem>(18);

        switch (kind)
        {
            case ExplorerOrTabContextMenuKind.ExplorerEmptyArea:
            {
                var rootDir = TryResolveActiveWorkspaceRoot() ?? targetPath;
                items.Add(new ExplorerContextMenuItem(
                    "explorer.newFile",
                    L("explorer.createFileMenu"),
                    IsDisabled: !hasWorkspace,
                    Invoke: () => StartInlineExplorerCreateOnUi(isFolder: false, targetDirectory: null)));
                items.Add(new ExplorerContextMenuItem(
                    "explorer.newFolder",
                    L("explorer.createFolderMenu"),
                    IsDisabled: !hasWorkspace,
                    Invoke: () => StartInlineExplorerCreateOnUi(isFolder: true, targetDirectory: null)));
                items.Add(new ExplorerContextMenuItem(
                    "explorer.paste",
                    L("explorer.paste"),
                    IsDisabled: !hasWorkspace || !hasClipboard,
                    ShortcutText: pasteShortcut,
                    Invoke: () => TriggerPasteExplorerFileClipboardOnUi(rootDir)));
                items.Add(ExplorerContextMenuItem.Separator("sep.empty.1"));
                items.Add(new ExplorerContextMenuItem(
                    "explorer.refresh",
                    L("explorer.refreshExplorer"),
                    IsDisabled: !hasWorkspace,
                    Invoke: TriggerRefreshAllWorkspaceRootsOnUi));
                items.Add(new ExplorerContextMenuItem(
                    "explorer.collapseAll",
                    L("explorer.collapseAll"),
                    IsDisabled: !hasWorkspace,
                    Invoke: CollapseAllExplorerDirectoriesOnUi));
                items.Add(ExplorerContextMenuItem.Separator("sep.empty.2"));
                items.Add(new ExplorerContextMenuItem(
                    "explorer.addFolderToWorkspace",
                    L("topMenu.file.addFolderToWorkspace"),
                    Invoke: PickAndAddFolderToWorkspaceOnUi));
                break;
            }

            case ExplorerOrTabContextMenuKind.ExplorerWorkspaceRoot:
            case ExplorerOrTabContextMenuKind.ExplorerFolder:
            {
                bool isRoot = kind == ExplorerOrTabContextMenuKind.ExplorerWorkspaceRoot;
                string? createTargetDir = !string.IsNullOrWhiteSpace(targetPath) ? targetPath : null;

                items.Add(new ExplorerContextMenuItem(
                    "explorer.newFile",
                    L("explorer.createFileMenu"),
                    IsDisabled: !hasWorkspace,
                    Invoke: () => StartInlineExplorerCreateOnUi(isFolder: false, targetDirectory: createTargetDir)));
                items.Add(new ExplorerContextMenuItem(
                    "explorer.newFolder",
                    L("explorer.createFolderMenu"),
                    IsDisabled: !hasWorkspace,
                    Invoke: () => StartInlineExplorerCreateOnUi(isFolder: true, targetDirectory: createTargetDir)));
                items.Add(new ExplorerContextMenuItem(
                    "explorer.findInFolder",
                    L("explorer.findInFolder"),
                    IsDisabled: !hasWorkspace,
                    ShortcutText: findInFolderShortcut,
                    Invoke: () => FindInFolderOnUi(targetPath)));
                items.Add(new ExplorerContextMenuItem(
                    "explorer.openInTerminal",
                    L("explorer.openTerminal"),
                    IsDisabled: !hasWorkspace,
                    Invoke: () => OpenDirectoryInIntegratedTerminalOnUi(targetPath)));
                if (!isRoot)
                    AppendExplorerContextExtensionItemsOnUi(items, targetPath, isDirectory: true);
                items.Add(ExplorerContextMenuItem.Separator("sep.folder.1"));

                if (!isRoot)
                {
                    items.Add(new ExplorerContextMenuItem(
                        "explorer.cut",
                        L("explorer.cut"),
                        ShortcutText: cutShortcut,
                        Invoke: () => SetExplorerFileClipboardOnUi(targetPath, isCut: true)));
                    items.Add(new ExplorerContextMenuItem(
                        "explorer.copy",
                        L("explorer.copy"),
                        ShortcutText: copyShortcut,
                        Invoke: () => SetExplorerFileClipboardOnUi(targetPath, isCut: false)));
                }

                items.Add(new ExplorerContextMenuItem(
                    "explorer.paste",
                    L("explorer.paste"),
                    IsDisabled: !hasClipboard,
                    ShortcutText: pasteShortcut,
                    Invoke: () => TriggerPasteExplorerFileClipboardOnUi(targetPath)));
                items.Add(ExplorerContextMenuItem.Separator("sep.folder.2"));
                items.Add(new ExplorerContextMenuItem(
                    "explorer.copyPath",
                    L("explorer.copyPath"),
                    ShortcutText: copyPathShortcut,
                    Invoke: () => CopyPathToClipboardOnUi(targetPath, relative: false)));
                items.Add(new ExplorerContextMenuItem(
                    "explorer.copyRelativePath",
                    L("explorer.copyRelativePath"),
                    ShortcutText: copyRelPathShortcut,
                    Invoke: () => CopyPathToClipboardOnUi(targetPath, relative: true)));
                items.Add(new ExplorerContextMenuItem(
                    "explorer.revealInOs",
                    revealOsLabel,
                    Invoke: () => RevealInOsFileManagerOnUi(targetPath)));

                if (isRoot && IsMultiRootWorkspace)
                {
                    items.Add(ExplorerContextMenuItem.Separator("sep.folder.root"));
                    items.Add(new ExplorerContextMenuItem(
                        "explorer.removeFolderFromWorkspace",
                        L("explorer.removeFolder"),
                        Invoke: () => RemoveFolderFromWorkspaceOnUi(targetPath)));
                }
                else if (!isRoot)
                {
                    items.Add(ExplorerContextMenuItem.Separator("sep.folder.3"));
                    items.Add(new ExplorerContextMenuItem(
                        "explorer.rename",
                        L("explorer.rename"),
                        ShortcutText: "F2",
                        Invoke: () => StartInlineExplorerRenameOnUi(targetPath)));
                    items.Add(new ExplorerContextMenuItem(
                        "explorer.delete",
                        L("explorer.delete"),
                        ShortcutText: deleteShortcut,
                        Invoke: () => TriggerDeleteWorkspaceEntryOnUi(targetPath, isDirectory: true)));
                }
                break;
            }

            case ExplorerOrTabContextMenuKind.ExplorerFile:
            {
                var parentDir = Path.GetDirectoryName(targetPath) ?? folder.Peek();
                var selectedForCompare = selectedFileForComparePath.Peek();
                bool canCompareWithSelected = !string.IsNullOrWhiteSpace(selectedForCompare) &&
                    File.Exists(selectedForCompare) &&
                    !Documents.PathComparer.Equals(Path.GetFullPath(selectedForCompare), Path.GetFullPath(targetPath));

                items.Add(new ExplorerContextMenuItem(
                    "explorer.open",
                    L("explorer.open"),
                    Invoke: () => OpenFileFromExplorerMenuOnUi(targetPath)));
                items.Add(new ExplorerContextMenuItem(
                    "explorer.openToSide",
                    L("explorer.openToSide"),
                    Invoke: () => OpenFileToSideOnUi(targetPath)));
                AppendExplorerContextExtensionItemsOnUi(items, targetPath, isDirectory: false);
                items.Add(new ExplorerContextMenuItem(
                    "explorer.selectForCompare",
                    L("explorer.selectCompare"),
                    Invoke: () => SelectFileForCompareOnUi(targetPath)));

                if (canCompareWithSelected)
                {
                    items.Add(new ExplorerContextMenuItem(
                        "explorer.compareWithSelected",
                        L("explorer.compareSelected"),
                        Invoke: () => CompareFileWithSelectedOnUi(targetPath)));
                }

                items.Add(new ExplorerContextMenuItem(
                    "explorer.viewFileHistory",
                    L("explorer.viewFileHistory"),
                    Invoke: () => OpenFileHistoryForPathOnUi(targetPath)));
                items.Add(new ExplorerContextMenuItem(
                    "explorer.openInTerminal",
                    L("explorer.openTerminal"),
                    IsDisabled: !hasWorkspace,
                    Invoke: () => OpenDirectoryInIntegratedTerminalOnUi(parentDir)));
                items.Add(ExplorerContextMenuItem.Separator("sep.file.1"));
                items.Add(new ExplorerContextMenuItem(
                    "explorer.cut",
                    L("explorer.cut"),
                    ShortcutText: cutShortcut,
                    Invoke: () => SetExplorerFileClipboardOnUi(targetPath, isCut: true)));
                items.Add(new ExplorerContextMenuItem(
                    "explorer.copy",
                    L("explorer.copy"),
                    ShortcutText: copyShortcut,
                    Invoke: () => SetExplorerFileClipboardOnUi(targetPath, isCut: false)));
                items.Add(new ExplorerContextMenuItem(
                    "explorer.paste",
                    L("explorer.paste"),
                    IsDisabled: !hasClipboard,
                    ShortcutText: pasteShortcut,
                    Invoke: () => TriggerPasteExplorerFileClipboardOnUi(parentDir)));
                items.Add(ExplorerContextMenuItem.Separator("sep.file.2"));
                items.Add(new ExplorerContextMenuItem(
                    "explorer.copyPath",
                    L("explorer.copyPath"),
                    ShortcutText: copyPathShortcut,
                    Invoke: () => CopyPathToClipboardOnUi(targetPath, relative: false)));
                items.Add(new ExplorerContextMenuItem(
                    "explorer.copyRelativePath",
                    L("explorer.copyRelativePath"),
                    ShortcutText: copyRelPathShortcut,
                    Invoke: () => CopyPathToClipboardOnUi(targetPath, relative: true)));
                items.Add(new ExplorerContextMenuItem(
                    "explorer.revealInOs",
                    revealOsLabel,
                    Invoke: () => RevealInOsFileManagerOnUi(targetPath)));
                items.Add(ExplorerContextMenuItem.Separator("sep.file.3"));
                items.Add(new ExplorerContextMenuItem(
                    "explorer.rename",
                    L("explorer.rename"),
                    ShortcutText: "F2",
                    Invoke: () => StartInlineExplorerRenameOnUi(targetPath)));
                items.Add(new ExplorerContextMenuItem(
                    "explorer.delete",
                    L("explorer.delete"),
                    ShortcutText: deleteShortcut,
                    Invoke: () => TriggerDeleteWorkspaceEntryOnUi(targetPath, isDirectory: false)));
                break;
            }
        }

        return items;
    }

    private void AppendExplorerContextExtensionItemsOnUi(
        List<ExplorerContextMenuItem> items,
        string targetPath,
        bool isDirectory)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
            return;

        _ = extensionContextRevision.Value;
        var catalog = extensionCatalog.Value;
        var menus = GetTrustedAvailableMenus(catalog);
        if (menus.Count == 0)
            return;

        var commands = GetTrustedAvailableCommands(catalog);
        if (commands.Count == 0)
            return;

        string fullPath;
        string fileUri;
        try
        {
            fullPath = Path.GetFullPath(targetPath);
            fileUri = new Uri(fullPath).AbsoluteUri;
        }
        catch (Exception)
        {
            return;
        }

        ContextKeySnapshot? context = null;
        List<(string Group, int Order, int DeclOrder, string CommandId, string Label, bool Disabled)>? matched = null;
        HashSet<string>? seen = null;

        for (int i = 0; i < menus.Count; i++)
        {
            var menu = menus[i];
            if (!string.Equals(menu.MenuId, MenuIds.ExplorerContext, StringComparison.Ordinal) ||
                menu.Kind != ExtensionMenuItemKind.Command ||
                string.IsNullOrWhiteSpace(menu.CommandId))
            {
                continue;
            }

            if (context is null)
            {
                var values = CollectContextValuesOnUi(explicitTarget: null, forEditorContextMenu: false);
                values[ContextKeyNames.ResourceScheme] = "file";
                values["resourceFilename"] = Path.GetFileName(fullPath);
                values["explorerResourceIsFolder"] = isDirectory;
                var ext = isDirectory ? string.Empty : Path.GetExtension(fullPath);
                if (!string.IsNullOrEmpty(ext))
                    values[ContextKeyNames.ResourceExtname] = ext;
                else
                    values.Remove(ContextKeyNames.ResourceExtname);
                if (!isDirectory)
                    values["resourceLangId"] = EditorTab.LanguageFor(fullPath);
                else
                    values.Remove("resourceLangId");
                context = new ContextKeySnapshot(values, CommandService.ContextScope.Version);
            }

            if (!GetCachedWhenOnUi(menu.When).Evaluate(context).IsMatch)
                continue;

            ExtensionCommandContribution? command = null;
            for (int c = 0; c < commands.Count; c++)
            {
                var candidate = commands[c];
                if (string.Equals(candidate.CommandId, menu.CommandId, StringComparison.Ordinal) &&
                    string.Equals(candidate.ExtensionId, menu.ExtensionId, StringComparison.OrdinalIgnoreCase))
                {
                    command = candidate;
                    break;
                }
            }

            if (command is null)
                continue;

            seen ??= new HashSet<string>(StringComparer.Ordinal);
            if (!seen.Add(command.CommandId))
                continue;

            bool isDisabled = !string.IsNullOrWhiteSpace(command.Enablement) &&
                              !GetCachedWhenOnUi(command.Enablement).Evaluate(context).IsMatch;

            matched ??= [];
            matched.Add((
                menu.GroupName ?? string.Empty,
                menu.GroupOrder ?? int.MaxValue,
                menu.DeclarationOrder,
                command.CommandId,
                command.QualifiedTitle,
                isDisabled));
        }

        if (matched is null || matched.Count == 0)
            return;

        matched.Sort(static (a, b) =>
        {
            int byGroup = string.Compare(a.Group, b.Group, StringComparison.Ordinal);
            if (byGroup != 0) return byGroup;
            int byOrder = a.Order.CompareTo(b.Order);
            return byOrder != 0 ? byOrder : a.DeclOrder.CompareTo(b.DeclOrder);
        });

        items.Add(ExplorerContextMenuItem.Separator("sep.explorer.ext.start"));
        foreach (var entry in matched)
        {
            var capturedCmd = entry.CommandId;
            var capturedUri = fileUri;
            var capturedContext = context;
            items.Add(new ExplorerContextMenuItem(
                "ext." + capturedCmd,
                entry.Label,
                IsDisabled: entry.Disabled,
                Invoke: () => DispatchUiCommand(
                    capturedCmd,
                    CommandOrigin.ContextMenu,
                    arguments: [capturedUri],
                    contextOverride: capturedContext)));
        }
        items.Add(ExplorerContextMenuItem.Separator("sep.explorer.ext.end"));
    }

    private IReadOnlyList<ExplorerContextMenuItem> BuildTabContextMenuItems(EditorTab tab)
    {
        bool isMac = OperatingSystem.IsMacOS();
        var closeShortcut = isMac ? "⌘W" : "Ctrl+W";
        var copyPathShortcut = isMac ? "⌥⌘C" : "Shift+Alt+C";
        var copyRelPathShortcut = isMac ? "⇧⌥⌘C" : "Ctrl+K Ctrl+Shift+C";
        var revealOsLabel = isMac ? L("explorer.revealFinder") : L("explorer.revealSystem");

        var group = tab.Group;
        var groupTabs = tabs.Peek().Where(t => t.Group == group).ToArray();
        var tabIndex = Array.IndexOf(groupTabs, tab);
        bool isPinned = IsTabPinnedOnUi(tab);
        bool isUntitled = tab.Document.IsUntitled;
        bool isNonText = TryGetNonTextTabPayloadOnUi(tab, out _);
        bool hasOthers = groupTabs.Any(t => !ReferenceEquals(t, tab) && !IsTabPinnedOnUi(t));
        bool hasToRight = tabIndex >= 0 && groupTabs.Skip(tabIndex + 1).Any(t => !IsTabPinnedOnUi(t));
        bool hasSaved = groupTabs.Any(t => !t.Session.IsDisposed && !t.Document.Dirty && !IsTabPinnedOnUi(t));
        bool canRevealInExplorer = !isUntitled && IsPathInsideActiveWorkspace(tab.Document.Path);
        bool canSplit = groups.Peek().Length < 8;
        var filePath = tab.Document.Path;
        var saveAsShortcut = isMac ? "⇧⌘S" : "Ctrl+Shift+S";

        return
        [
            new ExplorerContextMenuItem(
                "tab.close",
                L("explorer.close"),
                ShortcutText: closeShortcut,
                Invoke: () => _ = CloseTabCore(tab, discard: false)),
            new ExplorerContextMenuItem(
                "tab.closeOthers",
                L("explorer.closeOthers"),
                IsDisabled: !hasOthers,
                Invoke: () => CloseOtherTabsOnUi(tab)),
            new ExplorerContextMenuItem(
                "tab.closeToRight",
                L("explorer.closeRight"),
                IsDisabled: !hasToRight,
                Invoke: () => CloseTabsToRightOnUi(tab)),
            new ExplorerContextMenuItem(
                "tab.closeSaved",
                L("explorer.closeSaved"),
                IsDisabled: !hasSaved,
                Invoke: () => CloseSavedTabsInGroupOnUi(group)),
            new ExplorerContextMenuItem(
                "tab.closeAll",
                L("explorer.closeAll"),
                Invoke: () => CloseAllTabsInGroupOnUi(group)),
            ExplorerContextMenuItem.Separator("sep.tab.pin"),
            new ExplorerContextMenuItem(
                isPinned ? "tab.unpin" : "tab.pin",
                isPinned ? L("explorer.unpin") : L("explorer.pin"),
                Invoke: () => TogglePinTabOnUi(tab)),
            new ExplorerContextMenuItem(
                "tab.saveAs",
                L("explorer.saveAs"),
                IsDisabled: isNonText,
                ShortcutText: saveAsShortcut,
                Invoke: () => _ = SaveActiveTabAsAsync(tab)),
            new ExplorerContextMenuItem(
                "tab.revert",
                L("explorer.revert"),
                IsDisabled: isUntitled || isNonText,
                Invoke: () => _ = RevertActiveTabFromDiskAsync(tab)),
            ExplorerContextMenuItem.Separator("sep.tab.1"),
            new ExplorerContextMenuItem(
                "tab.copyPath",
                L("explorer.copyPath"),
                IsDisabled: isUntitled,
                ShortcutText: copyPathShortcut,
                Invoke: () => CopyPathToClipboardOnUi(filePath, relative: false)),
            new ExplorerContextMenuItem(
                "tab.copyRelativePath",
                L("explorer.copyRelativePath"),
                IsDisabled: isUntitled,
                ShortcutText: copyRelPathShortcut,
                Invoke: () => CopyPathToClipboardOnUi(filePath, relative: true)),
            new ExplorerContextMenuItem(
                "tab.revealInOs",
                revealOsLabel,
                IsDisabled: isUntitled,
                Invoke: () => RevealInOsFileManagerOnUi(filePath)),
            new ExplorerContextMenuItem(
                "tab.revealInExplorer",
                L("explorer.revealInExplorer"),
                IsDisabled: !canRevealInExplorer,
                Invoke: () => RevealFileInExplorerOnUi(filePath)),
            ExplorerContextMenuItem.Separator("sep.tab.2"),
            new ExplorerContextMenuItem(
                "tab.splitRight",
                L("explorer.splitRight"),
                IsDisabled: !canSplit,
                Invoke: () => SplitTabRightOnUi(tab)),
            new ExplorerContextMenuItem(
                "tab.splitDown",
                L("explorer.splitDown"),
                IsDisabled: !canSplit,
                Invoke: () => SplitTabDownOnUi(tab)),
        ];
    }
}

/// <summary>
/// VS Code Dark Modern context menu overlay shared by Explorer rows/blank area and Editor tabs.
/// Supports full keyboard navigation (ArrowUp/ArrowDown/Home/End/Enter/Space/Escape), outside-click
/// dismissal, and viewport edge clamping.
/// </summary>
internal sealed partial class ExplorerAndTabContextMenuOverlay(
    Workbench owner,
    ExplorerOrTabContextMenuSession session) : Component
{
    private readonly Ref<Element> menuRef = new();
    private readonly State<int> activeIndex = new(FirstSelectableIndex(session.Items));
    private Workbench owner = owner;
    private ExplorerOrTabContextMenuSession session = session;

    protected override bool CanAdoptProps(Component other) =>
        other is ExplorerAndTabContextMenuOverlay o &&
        ReferenceEquals(owner, o.owner) &&
        ReferenceEquals(session, o.session);

    protected override void AdoptProps(Component other)
    {
        var next = (ExplorerAndTabContextMenuOverlay)other;
        owner = next.owner;
        session = next.session;
    }

    protected override void OnMount() => menuRef.Current?.Focus();

    private static int FirstSelectableIndex(IReadOnlyList<ExplorerContextMenuItem> items)
    {
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i].IsSelectable)
                return i;
        }
        return -1;
    }

    private static int LastSelectableIndex(IReadOnlyList<ExplorerContextMenuItem> items)
    {
        for (int i = items.Count - 1; i >= 0; i--)
        {
            if (items[i].IsSelectable)
                return i;
        }
        return -1;
    }

    private static int MoveSelectable(IReadOnlyList<ExplorerContextMenuItem> items, int current, int delta)
    {
        if (items.Count == 0)
            return -1;

        int start = current < 0 || current >= items.Count
            ? (delta > 0 ? -1 : 0)
            : current;

        for (int step = 1; step <= items.Count; step++)
        {
            int next = ((start + step * delta) % items.Count + items.Count) % items.Count;
            if (items[next].IsSelectable)
                return next;
        }

        return -1;
    }

    private void ActivateItem(ExplorerContextMenuItem item)
    {
        if (!item.IsSelectable)
            return;

        owner.CloseExplorerOrTabContextMenuCoreOnUi(restoreFocus: false);
        item.Invoke?.Invoke();
    }

    private void OnKeyDown(KeyEvent e)
    {
        if (e.IsRepeat)
        {
            e.PreventDefault();
            e.StopPropagation();
            return;
        }

        switch (e.PhysicalKey)
        {
            case PhysicalKey.Escape:
                owner.CloseExplorerOrTabContextMenuCoreOnUi(restoreFocus: true);
                break;

            case PhysicalKey.ArrowDown:
                activeIndex.Value = MoveSelectable(session.Items, activeIndex.Peek(), +1);
                break;

            case PhysicalKey.ArrowUp:
                activeIndex.Value = MoveSelectable(session.Items, activeIndex.Peek(), -1);
                break;

            case PhysicalKey.Home:
                activeIndex.Value = FirstSelectableIndex(session.Items);
                break;

            case PhysicalKey.End:
                activeIndex.Value = LastSelectableIndex(session.Items);
                break;

            case PhysicalKey.Enter:
            case PhysicalKey.Space:
            {
                int idx = activeIndex.Peek();
                if (idx >= 0 && idx < session.Items.Count)
                    ActivateItem(session.Items[idx]);
                break;
            }

            case PhysicalKey.Tab:
                break;

            default:
                return;
        }

        e.PreventDefault();
        e.StopPropagation();
    }

    protected override Node Build()
    {
        var rootRect = owner.Root?.RootElement?.GetBoundingClientRect();
        double viewWidth = rootRect is { Width: > 0 } r1 ? r1.Width : 1360;
        double viewHeight = rootRect is { Height: > 0 } r2 ? r2.Height : 840;

        int sepCount = 0;
        for (int i = 0; i < session.Items.Count; i++)
        {
            if (session.Items[i].IsSeparator)
                sepCount++;
        }
        int actionCount = session.Items.Count - sepCount;

        // Reserve the full menu width, including longer labels and shortcuts.
        const double menuWidth = 300;
        double estimatedHeight = Math.Min(460, Math.Max(48, actionCount * 25 + sepCount * 7 + 12));
        double left = Math.Clamp(session.Anchor.X, 6, Math.Max(6, viewWidth - menuWidth - 8));
        double top = Math.Clamp(session.Anchor.Y, 6, Math.Max(6, viewHeight - estimatedHeight - 8));

        int currentActive = activeIndex.Value;
        var rows = new NodeList();
        for (int i = 0; i < session.Items.Count; i++)
        {
            var item = session.Items[i];
            if (item.IsSeparator)
            {
                var sep = new Div { Key = item.Id, Class = "wb-ctx-sep" };
                sep.Attributes["data-slot"] = "explorer-context-menu-separator";
                sep.Attributes["role"] = "separator";
                rows.Add(sep);
                continue;
            }

            int capturedIndex = i;
            bool isActive = capturedIndex == currentActive && !item.IsDisabled;

            var children = new NodeList
            {
                new Text(item.Label) { Class = "wb-truncate wb-ctx-label" },
            };
            if (!string.IsNullOrWhiteSpace(item.ShortcutText))
            {
                var shortcut = new Text(item.ShortcutText!) { Class = "wb-ctx-shortcut" };
                shortcut.Attributes["data-slot"] = "explorer-context-menu-shortcut";
                children.Add(shortcut);
            }

            var cls = "wb-button wb-ctx-item" +
                (item.IsDisabled ? " wb-ctx-item-disabled" : isActive ? " wb-ctx-item-active" : "");

            var btn = new Button
            {
                Key = $"{item.Id}:{capturedIndex}",
                Class = cls,
                Disabled = item.IsDisabled,
                OnPointerEnter = _ =>
                {
                    if (!item.IsDisabled && activeIndex.Peek() != capturedIndex)
                        activeIndex.Value = capturedIndex;
                },
                OnClick = e =>
                {
                    e.StopPropagation();
                    if (!item.IsDisabled)
                        ActivateItem(item);
                },
                Children = children,
            };
            btn.Attributes["type"] = "button";
            btn.Attributes["role"] = "menuitem";
            btn.Attributes["aria-label"] = item.Label;
            btn.Attributes["title"] = item.Label;
            btn.Attributes["data-slot"] = "explorer-context-menu-item";
            btn.Attributes["data-action-id"] = item.Id;
            btn.Attributes["data-disabled"] = item.IsDisabled ? "true" : "false";
            btn.Attributes["data-active"] = isActive ? "true" : "false";
            rows.Add(btn);
        }

        var menuKindAttr = session.Kind switch
        {
            ExplorerOrTabContextMenuKind.ExplorerFile => "explorer-file",
            ExplorerOrTabContextMenuKind.ExplorerFolder => "explorer-folder",
            ExplorerOrTabContextMenuKind.ExplorerWorkspaceRoot => "explorer-root",
            ExplorerOrTabContextMenuKind.ExplorerEmptyArea => "explorer-empty",
            ExplorerOrTabContextMenuKind.EditorTab => "editor-tab",
            ExplorerOrTabContextMenuKind.ScmCommit => "scm-commit",
            _ => "explorer",
        };

        var menu = new Div
        {
            Ref = menuRef,
            TabIndex = 0,
            Class = "wb-ctx-menu wb-popover-enter",
            Style = string.Create(
                CultureInfo.InvariantCulture,
                $"position:fixed;left:{left:0.#}px;top:{top:0.#}px;z-index:69;min-width:220px;max-height:460px;pointer-events:auto;"),
            OnClick = e => e.StopPropagation(),
            OnPointerDown = e => e.StopPropagation(),
            Children = rows,
        };
        menu.Attributes["data-slot"] = "explorer-context-menu";
        menu.Attributes["data-menu-kind"] = menuKindAttr;
        menu.Attributes["role"] = "menu";
        if (!string.IsNullOrEmpty(session.TargetPath))
            menu.Attributes["data-target-path"] = session.TargetPath;

        var backdrop = new Div
        {
            Class = "wb-ctx-overlay wb-ctx-backdrop",
            Style = "position:fixed;inset:0;z-index:68;background:transparent;pointer-events:none;",
            OnKeyDownCapture = OnKeyDown,
            Children = [menu],
        };
        backdrop.Attributes["data-slot"] = "explorer-context-menu-backdrop";
        return backdrop;
    }
}

/// <summary>
/// Compact dark inline rename input rendered directly in place of the target Explorer file/folder row.
/// Pre-filled with the current entry name, supports Enter to commit via
/// <see cref="Workbench.RenameWorkspaceEntryAsync"/>, Escape to cancel, and real-time validation feedback.
/// </summary>
internal sealed partial class ExplorerInlineRenameBar(
    Workbench owner,
    ExplorerInlineRenameSession session,
    int depth) : Component
{
    private readonly Ref<Element> inputRef = new();
    private Workbench owner = owner;
    private ExplorerInlineRenameSession session = session;
    private int depth = depth;

    protected override bool CanAdoptProps(Component other) =>
        other is ExplorerInlineRenameBar bar &&
        ReferenceEquals(owner, bar.owner) &&
        ReferenceEquals(session, bar.session);

    protected override void AdoptProps(Component other)
    {
        var next = (ExplorerInlineRenameBar)other;
        owner = next.owner;
        session = next.session;
        depth = next.depth;
    }

    protected override void OnMount() => inputRef.Current?.Focus();

    private void OnKeyDownCapture(KeyEvent e)
    {
        if (e.IsRepeat)
            return;

        switch (e.PhysicalKey)
        {
            case PhysicalKey.Escape:
                e.PreventDefault();
                e.StopPropagation();
                owner.CancelInlineExplorerRenameOnUi();
                break;

            case PhysicalKey.Enter:
                e.PreventDefault();
                e.StopPropagation();
                owner.TriggerCommitInlineExplorerRenameOnUi();
                break;
        }
    }

    protected override Node Build()
    {
        var text = session.Text.Value;
        var err = session.InlineError.Value;
        var submitting = session.IsSubmitting.Value;
        bool isDir = session.IsDirectory;

        var inputAttrs = new AttributeDictionary
        {
            ["data-slot"] = "explorer-inline-rename-input",
            ["aria-label"] = isDir ? owner.L("explorer.renameFolder") : owner.L("explorer.renameFile"),
        };

        var input = new AwA.Arc.Input
        {
            Ref = inputRef,
            Size = ControlSize.Small,
            Value = text,
            Disabled = submitting,
            Invalid = !string.IsNullOrWhiteSpace(err),
            Placeholder = owner.L("explorer.enterNewName"),
            ValueChanged = owner.SetInlineExplorerRenameText,
            OnSubmit = _ => owner.TriggerCommitInlineExplorerRenameOnUi(),
            Rest = inputAttrs,
        };

        var confirmBtn = Workbench.ActionButton(
            owner.L("explorer.confirmRename"),
            "wb-tool",
            () =>
            {
                if (!submitting)
                    owner.TriggerCommitInlineExplorerRenameOnUi();
            },
            Workbench.Glyph(ArcIcons.Check, 13));
        confirmBtn.Disabled = submitting;
        confirmBtn.Attributes["data-slot"] = "explorer-inline-rename-confirm";

        var cancelBtn = Workbench.ActionButton(
            owner.L("explorer.cancelRename"),
            "wb-tool",
            owner.CancelInlineExplorerRenameOnUi,
            Workbench.Glyph(ArcIcons.X, 13));
        cancelBtn.Attributes["data-slot"] = "explorer-inline-rename-cancel";

        Node icon = isDir
            ? Workbench.Glyph(ArcIcons.Folder, 13)
            : Workbench.FileIcon(session.OriginalName);

        var barChildren = new NodeList
        {
            new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:4px;min-width:0;",
                Children =
                [
                    icon,
                    new Div { Style = "flex:1;min-width:0;", Children = [input] },
                    confirmBtn,
                    cancelBtn,
                ],
            },
        };

        if (!string.IsNullOrWhiteSpace(err))
        {
            var errBox = new Div
            {
                Class = "wb-qi-validation wb-qi-validation-error",
                Style = "padding:4px 6px;",
                Children =
                [
                    Workbench.Glyph(ArcIcons.CircleAlert, 12),
                    new Text(err!)
                    {
                        Class = "wb-qi-validation-text",
                        Style = "white-space:normal;word-break:break-word;",
                    },
                ],
            };
            errBox.Attributes["data-slot"] = "explorer-inline-rename-error";
            barChildren.Add(errBox);
        }

        int indentPx = Math.Clamp(6 + 10 * depth, 6, 80);
        var container = new Div
        {
            Style = string.Create(
                CultureInfo.InvariantCulture,
                $"display:flex;flex-direction:column;gap:4px;padding:4px 6px 4px {indentPx}px;margin:2px 4px;border-radius:4px;background:var(--wb-surface);border:1px solid var(--wb-accent);flex-shrink:0;"),
            OnPointerDown = e => e.StopPropagation(),
            OnKeyDownCapture = OnKeyDownCapture,
            Children = barChildren,
        };
        container.Attributes["data-slot"] = "explorer-inline-rename-bar";
        container.Attributes["data-kind"] = isDir ? "folder" : "file";
        container.Attributes["data-target-path"] = session.TargetPath;
        return container;
    }
}

using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Terminal;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;
using AwAUI.WebView;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed partial class ExplorerAndTabContextMenuTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-p13b-ctx-");

    [Fact]
    public Task ExplorerBlankDoubleClick_StartsNewFileButFileRowDoubleClickDoesNot() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("blank-double-click");
            var file = WriteFile(wsDir, "sample.txt", "hello\n");
            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: wsDir, isTrusted: true);
            host.Mount(new ContextMenuHostHarness(shell));
            await ui.DrainUiAsync(host, shell);

            var row = FindExplorerRowByPath(host, "explorer-file-row", file);
            host.Click(row);
            host.Click(row);
            Assert.False(shell.IsInlineExplorerCreateOpen);

            var area = Assert.Single(host.FindAllBySlot("explorer-files-area")).GetBoundingClientRect();
            var blank = new Point(area.X + area.Width / 2, area.Y + area.Height - 16);
            host.ClickAt(blank);
            Assert.False(shell.IsInlineExplorerCreateOpen);
            host.ClickAt(blank);
            Assert.True(shell.IsInlineExplorerCreateOpen);
            Assert.False(shell.IsInlineExplorerCreateFolder);
            Assert.Null(shell.InlineExplorerCreateTargetDirectory);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task ExplorerClick_LeavesRowFocusedForF2RenameAfterPreviewOpens() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("f2-rename");
            var file = WriteFile(wsDir, "sample.txt", "hello\n");
            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: wsDir, isTrusted: true);
            host.Mount(new ContextMenuHostHarness(shell));
            await ui.DrainUiAsync(host, shell);

            host.Click(FindExplorerRowByPath(host, "explorer-file-row", file));
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument is not null);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("explorer-file-row", host.Focused?.GetAttribute("data-slot"));

            host.KeyDown(null, PhysicalKey.F2, "F2");
            await ui.WaitUntilAsync(host, () => shell.IsInlineExplorerRenameOpen);
            Assert.Equal(file, shell.InlineExplorerRenameTargetPath);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task ExplorerFileMiddleClick_OpensPermanentTabWithoutReplacingPreview_AndFolderIgnoresMiddleClick() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("middle-click-open");
            var fileA = WriteFile(wsDir, "alpha.txt", "alpha\n");
            var fileB = WriteFile(wsDir, "beta.txt", "beta\n");
            Directory.CreateDirectory(Path.Combine(wsDir, "sub"));
            WriteFile(wsDir, Path.Combine("sub", "nested.txt"), "nested\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: wsDir, isTrusted: true);
            host.Mount(new ContextMenuHostHarness(shell));
            await ui.DrainUiAsync(host, shell);

            // 1. Single left-click opens fileA as preview tab
            host.Click(FindExplorerRowByPath(host, "explorer-file-row", fileA));
            await ui.WaitUntilAsync(host, () =>
                shell.ActiveDocument is not null &&
                Documents.PathComparer.Equals(Path.GetFullPath(shell.ActiveDocument.Path), Path.GetFullPath(fileA)));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(1, shell.TabCount);
            var tabA = shell.ActiveTab;
            Assert.NotNull(tabA);
            Assert.True(shell.IsTabPreviewOnUi(tabA!));

            // 2. Middle-clicking fileB opens fileB in a NEW permanent tab without replacing fileA's preview tab
            MiddleClickElement(host, FindExplorerRowByPath(host, "explorer-file-row", fileB));
            await ui.WaitUntilAsync(host, () =>
                shell.TabCount == 2 &&
                shell.ActiveDocument is not null &&
                Documents.PathComparer.Equals(Path.GetFullPath(shell.ActiveDocument.Path), Path.GetFullPath(fileB)));
            await ui.DrainUiAsync(host, shell);
            var tabB = shell.ActiveTab;
            Assert.NotNull(tabB);
            Assert.False(shell.IsTabPreviewOnUi(tabB!));
            Assert.True(shell.IsTabPreviewOnUi(tabA!));

            // 3. Middle-clicking fileA promotes its existing preview tab to permanent and activates it
            MiddleClickElement(host, FindExplorerRowByPath(host, "explorer-file-row", fileA));
            await ui.WaitUntilAsync(host, () =>
                shell.ActiveDocument is not null &&
                Documents.PathComparer.Equals(Path.GetFullPath(shell.ActiveDocument.Path), Path.GetFullPath(fileA)));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(2, shell.TabCount);
            Assert.False(shell.IsTabPreviewOnUi(tabA!));

            // 4. Middle-clicking a folder does not expand it or open a tab
            var subDir = Path.Combine(wsDir, "sub");
            MiddleClickElement(host, FindExplorerRowByPath(host, "explorer-folder-row", subDir));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(2, shell.TabCount);
            Assert.Empty(host.FindAll(e =>
                string.Equals(e.GetAttribute("data-slot"), "explorer-file-row", StringComparison.Ordinal) &&
                string.Equals(e.GetAttribute("data-path"), Path.Combine(subDir, "nested.txt"), StringComparison.OrdinalIgnoreCase)));

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task ExplorerFolderRightClick_CreatesInsideTargetSubfolder_AndFindInFolderPreFillsIncludeGlob() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("folder-create-and-find");
            var rootFile = WriteFile(wsDir, "Program.cs", "class Program {}\n");
            var subDir = Path.Combine(wsDir, "src", "components");
            Directory.CreateDirectory(subDir);
            WriteFile(wsDir, Path.Combine("src", "Existing.cs"), "class Existing {}\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: rootFile, isTrusted: true);
            host.Mount(new ContextMenuHostHarness(shell));
            await ui.DrainUiAsync(host, shell);

            // Right-click the "src" folder row in Explorer!
            var srcDir = Path.Combine(wsDir, "src");
            var srcRow = FindExplorerRowByPath(host, "explorer-folder-row", srcDir);
            RightClickElement(host, srcRow);
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.IsExplorerOrTabContextMenuOpen);
            var menu = Assert.Single(host.FindAllBySlot("explorer-context-menu"));
            Assert.Equal("explorer-folder", menu.GetAttribute("data-menu-kind"));

            // Verify folder context menu items & disabled paste when clipboard is empty.
            var actionIds = host.FindAllBySlot("explorer-context-menu-item")
                .Select(static e => e.GetAttribute("data-action-id"))
                .ToArray();
            Assert.Contains("explorer.newFile", actionIds);
            Assert.Contains("explorer.newFolder", actionIds);
            Assert.Contains("explorer.findInFolder", actionIds);
            Assert.Contains("explorer.openInTerminal", actionIds);
            Assert.Contains("explorer.cut", actionIds);
            Assert.Contains("explorer.copy", actionIds);
            Assert.Contains("explorer.paste", actionIds);
            Assert.Contains("explorer.copyPath", actionIds);
            Assert.Contains("explorer.copyRelativePath", actionIds);
            Assert.Contains("explorer.revealInOs", actionIds);
            Assert.Contains("explorer.rename", actionIds);
            Assert.Contains("explorer.delete", actionIds);

            var pasteBtn = FindContextMenuItem(host, "explorer.paste");
            Assert.Equal("true", pasteBtn.GetAttribute("data-disabled"));

            // 1. Click "新建文件..." -> creates inside "src/" (NOT workspace root!).
            host.Click(FindContextMenuItem(host, "explorer.newFile"));
            await ui.DrainUiAsync(host, shell);

            Assert.False(shell.IsExplorerOrTabContextMenuOpen);
            Assert.True(shell.IsInlineExplorerCreateOpen);
            Assert.False(shell.IsInlineExplorerCreateFolder);
            Assert.NotNull(shell.InlineExplorerCreateTargetDirectory);
            Assert.Single(host.FindAllBySlot("explorer-inline-create-subfolder-host"));

            shell.SetInlineExplorerCreateText("Widget.cs");
            await ui.DrainUiAsync(host, shell);
            var inlineInput = Assert.Single(host.FindAllBySlot("explorer-inline-create-input"));
            host.KeyDown(inlineInput, PhysicalKey.Enter);

            var expectedNestedFile = Path.Combine(srcDir, "Widget.cs");
            var unexpectedRootFile = Path.Combine(wsDir, "Widget.cs");
            await ui.WaitUntilAsync(host, () => File.Exists(expectedNestedFile) && !shell.IsInlineExplorerCreateOpen);
            await ui.DrainUiAsync(host, shell);

            Assert.True(File.Exists(expectedNestedFile));
            Assert.False(File.Exists(unexpectedRootFile));
            Assert.Equal(Path.GetFullPath(expectedNestedFile), Path.GetFullPath(shell.ActiveDocument!.Path));

            // 2. Right-click "src" again -> click "新建文件夹..." -> creates inside "src/".
            srcRow = FindExplorerRowByPath(host, "explorer-folder-row", srcDir);
            RightClickElement(host, srcRow);
            await ui.DrainUiAsync(host, shell);
            host.Click(FindContextMenuItem(host, "explorer.newFolder"));
            await ui.DrainUiAsync(host, shell);

            shell.SetInlineExplorerCreateText("helpers");
            await ui.DrainUiAsync(host, shell);
            host.KeyDown(Assert.Single(host.FindAllBySlot("explorer-inline-create-input")), PhysicalKey.Enter);

            var expectedNestedDir = Path.Combine(srcDir, "helpers");
            await ui.WaitUntilAsync(host, () => Directory.Exists(expectedNestedDir) && !shell.IsInlineExplorerCreateOpen);
            await ui.DrainUiAsync(host, shell);
            Assert.True(Directory.Exists(expectedNestedDir));
            Assert.False(Directory.Exists(Path.Combine(wsDir, "helpers")));

            // 3. Right-click "src" again -> click "在文件夹中查找..." -> switches to Search with includeGlob = "src".
            srcRow = FindExplorerRowByPath(host, "explorer-folder-row", srcDir);
            RightClickElement(host, srcRow);
            await ui.DrainUiAsync(host, shell);
            host.Click(FindContextMenuItem(host, "explorer.findInFolder"));
            await ui.DrainUiAsync(host, shell);

            Assert.Equal("src", shell.WorkspaceSearchIncludeGlob);
            Assert.True(shell.WorkspaceSearchDetailsExpandedState.Peek());
            Assert.Single(host.FindAllBySlot("search-query-input"));

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task ExplorerCutCopyPaste_SupportsFilesAndRecursiveFolders_ResolvesCollisions_BlocksTraversalAndSelfPaste_SyncsOpenTabs() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("cut-copy-paste");
            var alphaFile = WriteFile(wsDir, "Alpha.cs", "class Alpha {}\n");
            var moveMeFile = WriteFile(wsDir, "MoveMe.cs", "class MoveMe { int X = 1; }\n");
            var dirtyFile = WriteFile(wsDir, "Dirty.cs", "class Dirty {}\n");
            var srcDir = Path.Combine(wsDir, "src");
            var targetDir = Path.Combine(wsDir, "target");
            Directory.CreateDirectory(Path.Combine(srcDir, "inner"));
            Directory.CreateDirectory(targetDir);
            WriteFile(wsDir, Path.Combine("src", "A.cs"), "class A {}\n");
            WriteFile(wsDir, Path.Combine("src", "inner", "B.cs"), "class B {}\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: moveMeFile, isTrusted: true);
            host.Mount(new ContextMenuHostHarness(shell));
            await ui.DrainUiAsync(host, shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument is not null);

            // 1. Right-click Alpha.cs -> Copy -> Paste twice in workspace root -> "Alpha copy.cs", "Alpha copy 2.cs".
            RightClickElement(host, FindExplorerRowByPath(host, "explorer-file-row", alphaFile));
            await ui.DrainUiAsync(host, shell);
            host.Click(FindContextMenuItem(host, "explorer.copy"));
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.HasExplorerFileClipboard);
            Assert.False(shell.IsExplorerFileClipboardCut);

            RightClickElement(host, FindExplorerRowByPath(host, "explorer-file-row", alphaFile));
            await ui.DrainUiAsync(host, shell);
            var pasteItem = FindContextMenuItem(host, "explorer.paste");
            Assert.Equal("false", pasteItem.GetAttribute("data-disabled"));
            host.Click(pasteItem);

            var copy1 = Path.Combine(wsDir, "Alpha copy.cs");
            await ui.WaitUntilAsync(host, () => File.Exists(copy1));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("class Alpha {}\n", File.ReadAllText(copy1, Utf8NoBom));

            // Second paste creates "Alpha copy 2.cs".
            var copy2Res = await ui.PumpWhileWaitingAsync(host, shell.PasteExplorerFileClipboardAsync(wsDir));
            Assert.True(copy2Res.Succeeded, copy2Res.ErrorMessage);
            var copy2 = Path.Combine(wsDir, "Alpha copy 2.cs");
            Assert.True(File.Exists(copy2));
            Assert.Equal("class Alpha {}\n", File.ReadAllText(copy2, Utf8NoBom));

            // 2. Copy directory "src" recursively -> paste into root -> "src copy" with all nested files!
            shell.SetExplorerFileClipboardOnUi(srcDir, isCut: false);
            await ui.DrainUiAsync(host, shell);
            var dirCopyRes = await ui.PumpWhileWaitingAsync(host, shell.PasteExplorerFileClipboardAsync(wsDir));
            Assert.True(dirCopyRes.Succeeded, dirCopyRes.ErrorMessage);
            Assert.True(File.Exists(Path.Combine(wsDir, "src copy", "A.cs")));
            Assert.True(File.Exists(Path.Combine(wsDir, "src copy", "inner", "B.cs")));

            // 3. Refuse copying folder into itself or child, AND refuse pasting outside workspace!
            var selfPaste = await ui.PumpWhileWaitingAsync(host, shell.PasteExplorerFileClipboardAsync(srcDir));
            Assert.False(selfPaste.Succeeded);
            Assert.Equal("invalid_target", selfPaste.ErrorCode);

            var childPaste = await ui.PumpWhileWaitingAsync(host, shell.PasteExplorerFileClipboardAsync(Path.Combine(srcDir, "inner")));
            Assert.False(childPaste.Succeeded);
            Assert.Equal("invalid_target", childPaste.ErrorCode);

            var escapeDir = Path.Combine(tempRoot.FullName, "outside-dir");
            Directory.CreateDirectory(escapeDir);
            var outsidePaste = await ui.PumpWhileWaitingAsync(host, shell.PasteExplorerFileClipboardAsync(escapeDir));
            Assert.False(outsidePaste.Succeeded);
            Assert.Equal("outside_workspace", outsidePaste.ErrorCode);

            var relTraversalPaste = await ui.PumpWhileWaitingAsync(host, shell.PasteExplorerFileClipboardAsync("../outside-dir"));
            Assert.False(relTraversalPaste.Succeeded);
            Assert.Equal("outside_workspace", relTraversalPaste.ErrorCode);

            // 4. Cut MoveMe.cs (currently open clean tab!) and paste into "target" folder -> moves file & updates open tab!
            RightClickElement(host, FindExplorerRowByPath(host, "explorer-file-row", moveMeFile));
            await ui.DrainUiAsync(host, shell);
            host.Click(FindContextMenuItem(host, "explorer.cut"));
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.IsExplorerFileClipboardCut);

            RightClickElement(host, FindExplorerRowByPath(host, "explorer-folder-row", targetDir));
            await ui.DrainUiAsync(host, shell);
            host.Click(FindContextMenuItem(host, "explorer.paste"));

            var movedPath = Path.Combine(targetDir, "MoveMe.cs");
            await ui.WaitUntilAsync(host, () =>
                File.Exists(movedPath) &&
                !File.Exists(moveMeFile) &&
                shell.ActiveDocument is not null &&
                Documents.PathComparer.Equals(Path.GetFullPath(shell.ActiveDocument.Path), Path.GetFullPath(movedPath)));
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.HasExplorerFileClipboard);

            // 5. Cut a DIRTY open file -> paste must refuse to lose unsaved edits!
            var dirtyUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(dirtyFile));
            await ui.PumpWhileWaitingAsync(host, shell.ShowDocumentFromExtensionCoreAsync(dirtyUri, null, false, null, CancellationToken.None));
            await ui.DrainUiAsync(host, shell);
            var dirtySession = shell.FindOpenSessionByUriCore(dirtyUri);
            Assert.NotNull(dirtySession);
            dirtySession!.Buffer.ApplyEdits(new EditorDocumentEditBatch(
                dirtySession.Buffer.Version,
                [new EditorDocumentEdit(1, 1, 1, 1, "// unsaved\n")]));
            await ui.DrainUiAsync(host, shell);
            Assert.True(dirtySession.Document.Dirty);

            shell.SetExplorerFileClipboardOnUi(dirtyFile, isCut: true);
            await ui.DrainUiAsync(host, shell);
            var dirtyMoveRes = await ui.PumpWhileWaitingAsync(host, shell.PasteExplorerFileClipboardAsync(targetDir));
            Assert.False(dirtyMoveRes.Succeeded);
            Assert.Equal("dirty_document", dirtyMoveRes.ErrorCode);
            Assert.True(File.Exists(dirtyFile));
            Assert.False(File.Exists(Path.Combine(targetDir, "Dirty.cs")));

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task ExplorerInlineRename_ValidatesLive_CancelsOnEscape_AndCommitsOnEnterSyncingOpenTab() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("inline-rename");
            var originalFile = WriteFile(wsDir, "RenameMe.cs", "class RenameMe {}\n");
            WriteFile(wsDir, "Other.cs", "class Other {}\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: originalFile, isTrusted: true);
            host.Mount(new ContextMenuHostHarness(shell));
            await ui.DrainUiAsync(host, shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument is not null);

            // 1. Right-click file -> click "重命名" -> inline rename bar replaces file row, pre-filled with name.
            RightClickElement(host, FindExplorerRowByPath(host, "explorer-file-row", originalFile));
            await ui.DrainUiAsync(host, shell);
            host.Click(FindContextMenuItem(host, "explorer.rename"));
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.IsInlineExplorerRenameOpen);
            Assert.Equal("RenameMe.cs", shell.InlineExplorerRenameText);
            Assert.Single(host.FindAllBySlot("explorer-inline-rename-bar"));

            // 2. Real-time validation flags existing collision & traversal outside workspace.
            shell.SetInlineExplorerRenameText("Other.cs");
            await ui.DrainUiAsync(host, shell);
            Assert.NotNull(shell.InlineExplorerRenameError);
            Assert.Single(host.FindAllBySlot("explorer-inline-rename-error"));

            shell.SetInlineExplorerRenameText("../escape.cs");
            await ui.DrainUiAsync(host, shell);
            Assert.NotNull(shell.InlineExplorerRenameError);

            // 3. Escape cancels cleanly without renaming file.
            var renameInput = Assert.Single(host.FindAllBySlot("explorer-inline-rename-input"));
            host.KeyDown(renameInput, PhysicalKey.Escape);
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.IsInlineExplorerRenameOpen);
            Assert.Empty(host.FindAllBySlot("explorer-inline-rename-bar"));
            Assert.True(File.Exists(originalFile));

            // 4. Re-open inline rename, enter valid name, press Enter -> renames on disk & updates open tab!
            RightClickElement(host, FindExplorerRowByPath(host, "explorer-file-row", originalFile));
            await ui.DrainUiAsync(host, shell);
            host.Click(FindContextMenuItem(host, "explorer.rename"));
            await ui.DrainUiAsync(host, shell);

            shell.SetInlineExplorerRenameText("RenamedClean.cs");
            await ui.DrainUiAsync(host, shell);
            Assert.Null(shell.InlineExplorerRenameError);

            host.KeyDown(Assert.Single(host.FindAllBySlot("explorer-inline-rename-input")), PhysicalKey.Enter);

            var renamedPath = Path.Combine(wsDir, "RenamedClean.cs");
            await ui.WaitUntilAsync(host, () =>
                File.Exists(renamedPath) &&
                !File.Exists(originalFile) &&
                !shell.IsInlineExplorerRenameOpen &&
                shell.ActiveDocument is not null &&
                Documents.PathComparer.Equals(Path.GetFullPath(shell.ActiveDocument.Path), Path.GetFullPath(renamedPath)));
            await ui.DrainUiAsync(host, shell);

            Assert.True(File.Exists(renamedPath));
            Assert.False(File.Exists(originalFile));
            Assert.Equal("class RenameMe {}\n", File.ReadAllText(renamedPath, Utf8NoBom));

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task ExplorerCompareSelectedFiles_OpensNativeDiffEditorSideBySide() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("compare-two-files");
            var fileA = WriteFile(wsDir, "Left.cs", "class Left {\n    int Value => 1;\n}\n");
            var fileB = WriteFile(wsDir, "Right.cs", "class Right {\n    int Value => 2;\n}\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: fileA, isTrusted: true);
            host.Mount(new ContextMenuHostHarness(shell));
            await ui.DrainUiAsync(host, shell);

            // Right-click Left.cs: "与已选项目进行比较" is absent before any file is selected.
            RightClickElement(host, FindExplorerRowByPath(host, "explorer-file-row", fileA));
            await ui.DrainUiAsync(host, shell);
            Assert.Empty(FindContextMenuItemsById(host, "explorer.compareWithSelected"));

            // Click "选择以进行比较".
            host.Click(FindContextMenuItem(host, "explorer.selectForCompare"));
            await ui.DrainUiAsync(host, shell);
            Assert.NotNull(shell.SelectedFileForComparePath);
            Assert.Equal(Path.GetFullPath(fileA), Path.GetFullPath(shell.SelectedFileForComparePath!));

            // Right-click Left.cs again: should not offer comparing with itself.
            RightClickElement(host, FindExplorerRowByPath(host, "explorer-file-row", fileA));
            await ui.DrainUiAsync(host, shell);
            Assert.Empty(FindContextMenuItemsById(host, "explorer.compareWithSelected"));
            shell.CloseExplorerOrTabContextMenuOnUi();
            await ui.DrainUiAsync(host, shell);

            // Right-click Right.cs: "与已选项目进行比较" appears -> click opens DiffEditor!
            RightClickElement(host, FindExplorerRowByPath(host, "explorer-file-row", fileB));
            await ui.DrainUiAsync(host, shell);
            var compareWithBtn = FindContextMenuItem(host, "explorer.compareWithSelected");
            host.Click(compareWithBtn);
            await ui.DrainUiAsync(host, shell);

            var diff = shell.ActiveGitDiff;
            Assert.NotNull(diff);
            Assert.Equal("Left.cs ↔ Right.cs", diff!.Title);
            Assert.Contains("int Value => 1;", diff.LeftText);
            Assert.Contains("int Value => 2;", diff.RightText);
            Assert.Single(host.FindAllBySlot("git-diff-view"));

            // Close comparison cleanly.
            shell.CloseGitDiff();
            await ui.DrainUiAsync(host, shell);
            Assert.Null(shell.ActiveGitDiff);
            Assert.Empty(host.FindAllBySlot("git-diff-view"));

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task ExplorerCopyPath_RevealInOs_OpenInTerminal_RootAndBlankAreaMenus_WorkAccurately() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("path-reveal-terminal-root-blank");
            var rootFile = WriteFile(wsDir, "Root.cs", "class Root {}\n");
            var subDir = Path.Combine(wsDir, "src");
            Directory.CreateDirectory(subDir);
            var appFile = WriteFile(wsDir, Path.Combine("src", "App.cs"), "class App {}\n");

            var terminalLaunchDirs = new ConcurrentQueue<string>();
            string? revealedOsPath = null;

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: rootFile, isTrusted: true);
            shell.OsFileManagerRevealOverrideForTesting = p => revealedOsPath = p;
            shell.ConfigureTerminalSessionFactory(opts =>
            {
                terminalLaunchDirs.Enqueue(opts.WorkingDirectory);
                return new FakeTerminalSession(opts);
            });
            host.Mount(new ContextMenuHostHarness(shell));
            await ui.DrainUiAsync(host, shell);

            // Expand src so src/App.cs is visible.
            shell.RevealFileInExplorerOnUi(appFile);
            await ui.DrainUiAsync(host, shell);

            // 1. Copy absolute path via context menu.
            RightClickElement(host, FindExplorerRowByPath(host, "explorer-file-row", appFile));
            await ui.DrainUiAsync(host, shell);
            host.Click(FindContextMenuItem(host, "explorer.copyPath"));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(Path.GetFullPath(appFile), shell.LastCopiedClipboardText);

            // 2. Copy relative path via context menu.
            RightClickElement(host, FindExplorerRowByPath(host, "explorer-file-row", appFile));
            await ui.DrainUiAsync(host, shell);
            host.Click(FindContextMenuItem(host, "explorer.copyRelativePath"));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(Path.Combine("src", "App.cs"), shell.LastCopiedClipboardText);

            // 3. Reveal in OS File Manager via test override (zero Finder process spawned!).
            RightClickElement(host, FindExplorerRowByPath(host, "explorer-file-row", appFile));
            await ui.DrainUiAsync(host, shell);
            host.Click(FindContextMenuItem(host, "explorer.revealInOs"));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(Path.GetFullPath(appFile), revealedOsPath);

            // 4. Open in Integrated Terminal from file's parent directory ("src").
            RightClickElement(host, FindExplorerRowByPath(host, "explorer-file-row", appFile));
            await ui.DrainUiAsync(host, shell);
            host.Click(FindContextMenuItem(host, "explorer.openInTerminal"));
            await ui.WaitUntilAsync(host, () => shell.TerminalSessions.Count >= 1 && !terminalLaunchDirs.IsEmpty);
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.IsBottomPanelOpen);
            Assert.True(terminalLaunchDirs.TryDequeue(out var launchedDir));
            Assert.Equal(
                Path.GetFullPath(subDir).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetFullPath(launchedDir!).TrimEnd(Path.DirectorySeparatorChar),
                ignoreCase: !OperatingSystem.IsLinux());

            // 5. Workspace Root right-click: has create/find/terminal/paste/copy/reveal, NO cut/copy/rename/delete!
            var rootRow = Assert.Single(host.FindAllBySlot("explorer-root-row"));
            RightClickElement(host, rootRow);
            await ui.DrainUiAsync(host, shell);
            var rootMenu = Assert.Single(host.FindAllBySlot("explorer-context-menu"));
            Assert.Equal("explorer-root", rootMenu.GetAttribute("data-menu-kind"));
            var rootActionIds = host.FindAllBySlot("explorer-context-menu-item")
                .Select(static e => e.GetAttribute("data-action-id"))
                .ToArray();
            Assert.Contains("explorer.newFile", rootActionIds);
            Assert.Contains("explorer.findInFolder", rootActionIds);
            Assert.Contains("explorer.paste", rootActionIds);
            Assert.DoesNotContain("explorer.cut", rootActionIds);
            Assert.DoesNotContain("explorer.copy", rootActionIds);
            Assert.DoesNotContain("explorer.rename", rootActionIds);
            Assert.DoesNotContain("explorer.delete", rootActionIds);
            shell.CloseExplorerOrTabContextMenuOnUi();
            await ui.DrainUiAsync(host, shell);

            // 6. Explorer blank area right-click -> "explorer-empty" menu with "全部折叠" that collapses src!
            var filesArea = Assert.Single(host.FindAllBySlot("explorer-files-area"));
            var areaRect = filesArea.GetBoundingClientRect();
            var blankPoint = new Point(areaRect.X + areaRect.Width * 0.5f, areaRect.Y + areaRect.Height - 16f);
            host.PointerDown(blankPoint, PointerButtons.Right);
            host.PointerUp(blankPoint, PointerButtons.Right);
            await ui.DrainUiAsync(host, shell);

            var emptyMenu = Assert.Single(host.FindAllBySlot("explorer-context-menu"));
            Assert.Equal("explorer-empty", emptyMenu.GetAttribute("data-menu-kind"));
            var emptyActionIds = host.FindAllBySlot("explorer-context-menu-item")
                .Select(static e => e.GetAttribute("data-action-id") ?? string.Empty)
                .ToArray();
            Assert.Equal(
                ["explorer.newFile", "explorer.newFolder", "explorer.paste", "explorer.refresh", "explorer.collapseAll", "explorer.addFolderToWorkspace"],
                emptyActionIds);

            host.Click(FindContextMenuItem(host, "explorer.collapseAll"));
            await ui.DrainUiAsync(host, shell);
            // Subfolder src/App.cs row is collapsed out of the tree!
            Assert.Empty(host.FindAll(e =>
                e.GetAttribute("data-slot") == "explorer-file-row" &&
                Documents.PathComparer.Equals(e.GetAttribute("data-path") ?? "", appFile)));

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task TabContextMenu_ExecutesCloseRight_CloseSaved_CloseOthers_RevealInExplorer_AndSplitRightDown() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("tab-context-menu");
            var f1 = WriteFile(wsDir, "One.cs", "class One {}\n");
            var f2 = WriteFile(wsDir, "Two.cs", "class Two {}\n");
            var f3 = WriteFile(wsDir, "Three.cs", "class Three {}\n");
            var f4 = WriteFile(wsDir, "Four.cs", "class Four {}\n");
            Directory.CreateDirectory(Path.Combine(wsDir, "a", "b", "c"));
            var deepFile = WriteFile(wsDir, Path.Combine("a", "b", "c", "Deep.cs"), "class Deep {}\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: f1, isTrusted: true);
            host.Mount(new ContextMenuHostHarness(shell));
            await ui.DrainUiAsync(host, shell);
            await ui.WaitUntilAsync(host, () => shell.TabCount == 1);

            var t2 = await OpenTabAsync(ui, host, shell, f2);
            var t3 = await OpenTabAsync(ui, host, shell, f3);
            var t4 = await OpenTabAsync(ui, host, shell, f4);
            Assert.Equal(4, shell.TabCount);

            // Make Tab 2 dirty.
            t2.Session.Buffer.ApplyEdits(new EditorDocumentEditBatch(
                t2.Session.Buffer.Version,
                [new EditorDocumentEdit(1, 1, 1, 1, "// dirty\n")]));
            await ui.DrainUiAsync(host, shell);
            Assert.True(t2.Document.Dirty);

            // 1. Open Tab context menu on Tab 2 -> click "关闭右侧" -> closes Tab 3 & Tab 4, keeps Tab 1 & Tab 2.
            shell.OpenTabContextMenuOnUi(t2, new Point(220, 46));
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.IsExplorerOrTabContextMenuOpen);
            var tabMenu = Assert.Single(host.FindAllBySlot("explorer-context-menu"));
            Assert.Equal("editor-tab", tabMenu.GetAttribute("data-menu-kind"));

            host.Click(FindContextMenuItem(host, "tab.closeToRight"));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(2, shell.TabCount);
            Assert.Null(shell.FindOpenSessionByUriCore(CanonicalUri(f3)));
            Assert.Null(shell.FindOpenSessionByUriCore(CanonicalUri(f4)));

            // 2. Open Tab 3 clean -> open Tab context menu on Tab 2 -> click "关闭已保存" -> closes Tab 1 & Tab 3, keeps dirty Tab 2!
            _ = await OpenTabAsync(ui, host, shell, f3);
            Assert.Equal(3, shell.TabCount);
            shell.OpenTabContextMenuOnUi(t2, new Point(220, 46));
            await ui.DrainUiAsync(host, shell);
            host.Click(FindContextMenuItem(host, "tab.closeSaved"));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(1, shell.TabCount);
            Assert.Equal(Path.GetFullPath(f2), Path.GetFullPath(shell.ActiveDocument!.Path));

            // 3. Save Tab 2, open Tab 1 & Tab 3 -> "关闭其他" on Tab 2 leaves ONLY Tab 2!
            var saved = await ui.PumpWhileWaitingAsync(host, shell.SaveDocumentFromExtensionCoreAsync(CanonicalUri(f2), CancellationToken.None));
            Assert.True(saved);
            _ = await OpenTabAsync(ui, host, shell, f1);
            _ = await OpenTabAsync(ui, host, shell, f3);
            Assert.Equal(3, shell.TabCount);

            shell.OpenTabContextMenuOnUi(t2, new Point(220, 46));
            await ui.DrainUiAsync(host, shell);
            host.Click(FindContextMenuItem(host, "tab.closeOthers"));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(1, shell.TabCount);
            Assert.Equal(Path.GetFullPath(f2), Path.GetFullPath(shell.ActiveDocument!.Path));

            // 4. Open deeply nested file a/b/c/Deep.cs, switch away from Explorer to Search -> click "在资源管理器中显示" -> expands a/b/c!
            var deepTab = await OpenTabAsync(ui, host, shell, deepFile);
            shell.OpenSearchSidebarFromCommandOnUi(expandReplace: false);
            await ui.DrainUiAsync(host, shell);
            Assert.Empty(host.FindAllBySlot("explorer-files-area"));

            shell.OpenTabContextMenuOnUi(deepTab, new Point(260, 46));
            await ui.DrainUiAsync(host, shell);
            host.Click(FindContextMenuItem(host, "tab.revealInExplorer"));
            await ui.DrainUiAsync(host, shell);

            Assert.Single(host.FindAllBySlot("explorer-files-area"));
            var deepRow = FindExplorerRowByPath(host, "explorer-file-row", deepFile);
            Assert.NotNull(deepRow);

            // 5. Split Right & Split Down via Tab Context Menu.
            Assert.Equal(1, shell.GroupCount);
            shell.OpenTabContextMenuOnUi(deepTab, new Point(260, 46));
            await ui.DrainUiAsync(host, shell);
            host.Click(FindContextMenuItem(host, "tab.splitRight"));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(2, shell.GroupCount);

            var activeTabAfterSplit = shell.GetActiveVisibleTab();
            Assert.NotNull(activeTabAfterSplit);
            shell.OpenTabContextMenuOnUi(activeTabAfterSplit!, new Point(560, 46));
            await ui.DrainUiAsync(host, shell);
            host.Click(FindContextMenuItem(host, "tab.splitDown"));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(3, shell.GroupCount);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task ContextMenu_KeyboardNavigation_EnterEscape_BackdropDismiss_AndViewportEdgeClamping() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("keyboard-and-clamping");
            var appFile = WriteFile(wsDir, "App.cs", "class App {}\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: appFile, isTrusted: true);
            host.Mount(new ContextMenuHostHarness(shell));
            await ui.DrainUiAsync(host, shell);

            // 1. Open near bottom-right corner -> menu rect must clamp inside viewport!
            shell.OpenExplorerContextMenuOnUi(
                appFile,
                isDirectory: false,
                isWorkspaceRoot: false,
                isEmptyArea: false,
                anchor: new Point(1355, 835));
            await ui.DrainUiAsync(host, shell);

            var menu = Assert.Single(host.FindAllBySlot("explorer-context-menu"));
            var menuRect = menu.GetBoundingClientRect();
            Assert.True(menuRect.X >= 6 && menuRect.Right <= 1360, $"Menu X/Right not clamped: {menuRect}");
            Assert.True(menuRect.Y >= 6 && menuRect.Bottom <= 840, $"Menu Y/Bottom not clamped: {menuRect}");

            // 2. First selectable item ("explorer.open") is active; ArrowDown steps cleanly through selectable items.
            Assert.Equal("explorer.open", GetActiveContextMenuActionId(host));
            host.KeyDown(menu, PhysicalKey.ArrowDown);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("explorer.openToSide", GetActiveContextMenuActionId(host));

            host.KeyDown(menu, PhysicalKey.ArrowDown);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("explorer.selectForCompare", GetActiveContextMenuActionId(host));

            // ArrowUp steps back.
            host.KeyDown(menu, PhysicalKey.ArrowUp);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("explorer.openToSide", GetActiveContextMenuActionId(host));

            // Pressing Enter on "explorer.selectForCompare" activates it & closes the menu!
            host.KeyDown(menu, PhysicalKey.ArrowDown);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("explorer.selectForCompare", GetActiveContextMenuActionId(host));
            host.KeyDown(menu, PhysicalKey.Enter);
            await ui.DrainUiAsync(host, shell);

            Assert.False(shell.IsExplorerOrTabContextMenuOpen);
            Assert.Equal(Path.GetFullPath(appFile), Path.GetFullPath(shell.SelectedFileForComparePath!));

            // 3. Re-open -> Escape closes menu cleanly.
            shell.OpenExplorerContextMenuOnUi(appFile, false, false, false, new Point(140, 140));
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.IsExplorerOrTabContextMenuOpen);
            host.KeyDown(Assert.Single(host.FindAllBySlot("explorer-context-menu")), PhysicalKey.Escape);
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.IsExplorerOrTabContextMenuOpen);

            // 4. Re-open -> click outside backdrop dismisses menu cleanly.
            shell.OpenExplorerContextMenuOnUi(appFile, false, false, false, new Point(300, 220));
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.IsExplorerOrTabContextMenuOpen);
            host.PointerDown(new Point(15, 15), PointerButtons.Left);
            host.PointerUp(new Point(15, 15), PointerButtons.Left);
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.IsExplorerOrTabContextMenuOpen);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task ExplorerContextMenu_OutsideWebview_DoesNotOccludeWebview_AndWebviewShowsTitleWithoutGuidBreadcrumbs() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var prevBackend = WebViewRegistry.DefaultBackend;
            var headlessBackend = new HeadlessWebViewBackend();
            WebViewRegistry.RegisterDefault(headlessBackend);
            try
            {
                var (profileDir, wsDir) = CreateWorkspace("webview-right-click");
                var vueFile = WriteFile(wsDir, "Hello.vue", "<template><div>Hi</div></template>\n");
                using var host = new ArcTestHost(1360, 840);
                var shell = CreateWorkbench(profileDir, wsDir, initialPath: wsDir, isTrusted: true);
                host.Mount(shell);
                await ui.DrainUiAsync(host, shell);

                // Mount a simulated Vue Welcome webview panel.
                var handle = Guid.NewGuid().ToString("D");
                await using var dummyClient = new ExtensionHostClient(new ExtensionHostLaunchOptions
                {
                    BridgeScriptPath = Path.Combine(wsDir, "bridge.mjs"),
                    ExtHostScriptPath = Path.Combine(wsDir, "extHost.mjs"),
                    ExtensionPaths = [],
                    WorkspaceFolder = wsDir,
                    DataDirectory = profileDir,
                });
                using (var createDoc = JsonDocument.Parse($$"""{"handle":"{{handle}}","action":"create","viewType":"vue.welcome","title":"Welcome to Vue","scripts":true,"viewColumn":0}"""))
                    shell.ApplyWebviewChangeOnUi(dummyClient, createDoc.RootElement);
                using (var htmlDoc = JsonDocument.Parse($$"""{"handle":"{{handle}}","action":"html","html":"<html><body>Hello Vue</body></html>"}"""))
                    shell.ApplyWebviewChangeOnUi(dummyClient, htmlDoc.RootElement);

                await ui.WaitUntilAsync(host, () => host.FindAll(e => e is NativeViewHostElement).Any());
                await ui.DrainUiAsync(host, shell);

                // 1. Open Editors displays "Welcome to Vue" (not the raw GUID) and breadcrumbs are hidden for extension webviews.
                var openEditorRow = Assert.Single(host.FindAllBySlot("explorer-open-editor-row"));
                Assert.Contains("Welcome to Vue", CollectElementText(openEditorRow), StringComparison.Ordinal);
                Assert.DoesNotContain(handle, CollectElementText(openEditorRow), StringComparison.Ordinal);
                Assert.Empty(host.FindAllBySlot("editor-breadcrumbs"));

                // 2. .vue file in Explorer renders the dedicated Vue icon class.
                var vueRow = FindExplorerRowByPath(host, "explorer-file-row", vueFile);
                Assert.Contains(vueRow.Children, child => child.HasClass("wb-fi-vue"));

                // 3. Right-clicking on the left side of Explorer produces a transparent pointer-events:none
                //    backdrop plus a menu card that stays completely clear of the WebView (no Airspace freeze).
                var nativeHost = Assert.IsType<NativeViewHostElement>(Assert.Single(host.FindAll(e => e is NativeViewHostElement)));
                var webviewRect = nativeHost.GetBoundingClientRect();

                var vueRect = vueRow.GetBoundingClientRect();
                var leftSidePoint = new Point(vueRect.X + 8, vueRect.Y + vueRect.Height / 2);
                host.PointerDown(leftSidePoint, PointerButtons.Right);
                host.PointerUp(leftSidePoint, PointerButtons.Right);
                await ui.DrainUiAsync(host, shell);
                Assert.True(shell.IsExplorerOrTabContextMenuOpen);
                var backdrop = Assert.Single(host.FindAllBySlot("explorer-context-menu-backdrop"));
                var menuEl = Assert.Single(host.FindAllBySlot("explorer-context-menu"));
                Assert.True(menuEl.GetBoundingClientRect().Intersect(webviewRect).IsEmpty,
                    $"Expected menu {menuEl.GetBoundingClientRect()} to be outside webview {webviewRect}.");
                // Hit-testing over the WebView must pass through the transparent pointer-events:none backdrop to the WebView itself.
                Assert.Same(nativeHost, host.Pipeline.HitTest(webviewRect.Center));
                Assert.NotSame(backdrop, host.Pipeline.HitTest(webviewRect.Center));
                // Hit-testing over the menu card itself still hits the menu (pointer-events:auto).
                var menuHit = host.Pipeline.HitTest(menuEl.GetBoundingClientRect().Center);
                Assert.NotNull(menuHit);
                Assert.NotSame(nativeHost, menuHit);

                // 4. Clicking outside in the workbench still dismisses the context menu cleanly via root capture.
                host.PointerDown(new Point(15, 15), PointerButtons.Left);
                host.PointerUp(new Point(15, 15), PointerButtons.Left);
                await ui.DrainUiAsync(host, shell);
                Assert.False(shell.IsExplorerOrTabContextMenuOpen);

                // 5. Right-clicking near the right edge of Explorer positions the menu card over the WebView
                //    so Airspace occlusion activates only when the visible menu actually overlaps the WebView.
                var rightSidePoint = new Point(vueRect.Right - 10, vueRect.Y + vueRect.Height / 2);
                host.PointerDown(rightSidePoint, PointerButtons.Right);
                host.PointerUp(rightSidePoint, PointerButtons.Right);
                await ui.DrainUiAsync(host, shell);
                Assert.True(shell.IsExplorerOrTabContextMenuOpen);
                var overlappingMenuRect = Assert.Single(host.FindAllBySlot("explorer-context-menu")).GetBoundingClientRect();
                Assert.False(overlappingMenuRect.Intersect(webviewRect).IsEmpty);

                host.PointerDown(new Point(15, 15), PointerButtons.Left);
                host.PointerUp(new Point(15, 15), PointerButtons.Left);
                await ui.DrainUiAsync(host, shell);
                Assert.False(shell.IsExplorerOrTabContextMenuOpen);

                Assert.Empty(host.Diagnostics);
                host.Dispose();
                await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                if (prevBackend is not null) WebViewRegistry.RegisterDefault(prevBackend);
                else WebViewRegistry.Reset();
            }
        });

    private static string CollectElementText(Element root)
    {
        var sb = new StringBuilder();
        void Visit(Element e)
        {
            if (!string.IsNullOrEmpty(e.TextContent))
                sb.Append(e.TextContent);
            for (int i = 0; i < e.Children.Count; i++)
                Visit(e.Children[i]);
        }
        Visit(root);
        return sb.ToString();
    }

    public void Dispose()
    {
        try { tempRoot.Delete(recursive: true); } catch { }
    }

    // ---- Test Harness & Helpers ----

    /// <summary>
    /// Simulates Wave 13.2 root mounting of <see cref="Workbench.RenderExplorerAndTabContextMenuOverlayOnUi"/>
    /// at the top of the workbench tree so overlays paint above the sidebar &amp; editor grid.
    /// </summary>
    private sealed partial class ContextMenuHostHarness(Workbench shell) : Component
    {
        protected override Node Build()
        {
            var children = new NodeList { shell };
            if (shell.RenderExplorerAndTabContextMenuOverlayOnUi() is { } ctxOverlay)
                children.Add(ctxOverlay);

            return new Div
            {
                Style = "position:relative;width:100%;height:100%;display:flex;flex-direction:column;",
                Children = children,
            };
        }
    }

    private sealed class FakeTerminalSession(TerminalSessionOptions options) : ITerminalSession
    {
        public string TerminalId { get; } = options.TerminalId ?? $"fake-term-{Guid.NewGuid():N}";
        public string Title { get; } = options.Title ?? "fake-shell";
        public string WorkingDirectory { get; } = options.WorkingDirectory;
        public bool IsPty => true;
        public int Columns { get; private set; } = options.InitialColumns;
        public int Rows { get; private set; } = options.InitialRows;
        public int? ProcessId => 4242;
        public TerminalSessionState State { get; private set; } = TerminalSessionState.Created;
        public int? ExitCode { get; private set; }

        public event Action<ReadOnlyMemory<byte>>? OutputReceived;
        public event Action<int>? Exited;

        public Task StartAsync(CancellationToken cancellation = default)
        {
            State = TerminalSessionState.Running;
            OutputReceived?.Invoke(Encoding.UTF8.GetBytes("$ "));
            return Task.CompletedTask;
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellation = default) =>
            ValueTask.CompletedTask;

        public void Resize(int columns, int rows)
        {
            Columns = columns;
            Rows = rows;
        }

        public Task KillAsync(CancellationToken cancellation = default)
        {
            if (State != TerminalSessionState.Exited)
            {
                State = TerminalSessionState.Exited;
                ExitCode = 0;
                Exited?.Invoke(0);
            }
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            State = TerminalSessionState.Disposed;
            return ValueTask.CompletedTask;
        }
    }

    private static Uri CanonicalUri(string path) =>
        WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(Path.GetFullPath(path)));

    private static async Task<EditorTab> OpenTabAsync(
        UiTestContext ui,
        ArcTestHost host,
        Workbench shell,
        string path)
    {
        var tab = await ui.PumpWhileWaitingAsync(
            host,
            shell.ShowDocumentFromExtensionCoreAsync(CanonicalUri(path), null, false, null, CancellationToken.None));
        await ui.DrainUiAsync(host, shell);
        return tab;
    }

    private static Element FindExplorerRowByPath(ArcTestHost host, string slot, string expectedPath)
    {
        var normalizedExpected = Path.TrimEndingDirectorySeparator(Path.GetFullPath(expectedPath));
        var match = host.FindAll(e =>
        {
            if (!string.Equals(e.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
                return false;
            var raw = e.GetAttribute("data-path");
            if (string.IsNullOrWhiteSpace(raw))
                return false;
            return Documents.PathComparer.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw)),
                normalizedExpected);
        }).SingleOrDefault();

        Assert.NotNull(match);
        return match!;
    }

    private static void RightClickElement(ArcTestHost host, Element el)
    {
        var rect = el.GetBoundingClientRect();
        var pt = new Point(rect.X + MathF.Max(4f, rect.Width * 0.5f), rect.Y + MathF.Max(4f, rect.Height * 0.5f));
        host.PointerDown(pt, PointerButtons.Right);
        host.PointerUp(pt, PointerButtons.Right);
    }

    private static void MiddleClickElement(ArcTestHost host, Element el)
    {
        var rect = el.GetBoundingClientRect();
        var pt = new Point(rect.X + MathF.Max(4f, rect.Width * 0.5f), rect.Y + MathF.Max(4f, rect.Height * 0.5f));
        host.PointerDown(pt, PointerButtons.Middle);
        host.PointerUp(pt, PointerButtons.Middle);
    }

    private static Element FindContextMenuItem(ArcTestHost host, string actionId)
    {
        var matches = FindContextMenuItemsById(host, actionId);
        return Assert.Single(matches);
    }

    private static List<Element> FindContextMenuItemsById(ArcTestHost host, string actionId) =>
        host.FindAll(e =>
            string.Equals(e.GetAttribute("data-slot"), "explorer-context-menu-item", StringComparison.Ordinal) &&
            string.Equals(e.GetAttribute("data-action-id"), actionId, StringComparison.Ordinal));

    private static string? GetActiveContextMenuActionId(ArcTestHost host) =>
        host.FindAll(e =>
            string.Equals(e.GetAttribute("data-slot"), "explorer-context-menu-item", StringComparison.Ordinal) &&
            string.Equals(e.GetAttribute("data-active"), "true", StringComparison.Ordinal))
            .SingleOrDefault()
            ?.GetAttribute("data-action-id");

    private (string ProfileDir, string WorkspaceDir) CreateWorkspace(string name)
    {
        var root = Path.Combine(tempRoot.FullName, name);
        var profile = Path.Combine(root, "profile");
        var ws = Path.Combine(root, "ws");
        Directory.CreateDirectory(profile);
        Directory.CreateDirectory(ws);
        return (profile, ws);
    }

    private static string WriteFile(string workspaceDir, string relativePath, string content)
    {
        var full = Path.Combine(workspaceDir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, Utf8NoBom);
        return full;
    }

    private static Workbench CreateWorkbench(
        string profileDir,
        string workspaceDir,
        string? initialPath = null,
        bool isTrusted = true) =>
        new(new WorkbenchOptions
        {
            DisplayLocaleOverride = "zh-CN",
            InitialPath = initialPath ?? workspaceDir,
            ProfileDirectory = profileDir,
            InitialSidebarView = "files",
            DisableExtensionHost = true,
            IsWorkspaceTrusted = isTrusted,
            ConfigurationDebounceDelay = TimeSpan.FromMilliseconds(20),
        });

    private static Task RunOnSingleUiThreadAsync(Func<UiTestContext, Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var ui = new UiTestContext();
            try
            {
                var task = body(ui);
                ui.PumpContinuationsUntilDone(task);
                task.GetAwaiter().GetResult();
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "p13b-ctx-ui-test",
        };
        thread.Start();
        return tcs.Task;
    }

    private sealed class UiTestContext : IDispatcher, IDisposable
    {
        private readonly int uiThreadId = Environment.CurrentManagedThreadId;
        private readonly BlockingCollection<Action> uiQueue = new();
        private readonly IDispatcher? previousDispatcher;
        private readonly SynchronizationContext? previousSyncCtx;
        private readonly QueueSynchronizationContext syncContext;
        private ArcTestHost? activeHost;

        public UiTestContext()
        {
            previousDispatcher = Reactive.CurrentThreadDispatcher;
            previousSyncCtx = SynchronizationContext.Current;
            syncContext = new QueueSynchronizationContext(uiQueue);
            Reactive.CurrentThreadDispatcher = this;
            SynchronizationContext.SetSynchronizationContext(syncContext);
        }

        public bool CheckAccess() => Environment.CurrentManagedThreadId == uiThreadId;

        public void Post(Action action)
        {
            try
            {
                uiQueue.Add(() =>
                {
                    action();
                    activeHost?.Frame();
                });
            }
            catch (InvalidOperationException)
            {
            }
        }

        public async Task DrainUiAsync(ArcTestHost host, Workbench shell)
        {
            activeHost = host;
            for (int i = 0; i < 4; i++)
            {
                await YieldOnUiAsync();
                host.Frame();
            }
            host.AdvanceClock(25);
        }

        public async Task<T> PumpWhileWaitingAsync<T>(ArcTestHost host, Task<T> task, TimeSpan? timeout = null)
        {
            activeHost = host;
            var result = await task.WaitAsync(timeout ?? TimeSpan.FromSeconds(10));
            await YieldOnUiAsync();
            host.Frame();
            return result;
        }

        public async Task WaitUntilAsync(ArcTestHost host, Func<bool> condition, TimeSpan? timeout = null)
        {
            activeHost = host;
            var deadline = Environment.TickCount64 + (long)(timeout ?? TimeSpan.FromSeconds(6)).TotalMilliseconds;
            while (Environment.TickCount64 < deadline)
            {
                await YieldOnUiAsync();
                host.Frame();
                if (condition())
                    return;
                await Task.Delay(15);
            }
            await YieldOnUiAsync();
            host.Frame();
            Assert.True(condition(), "Condition did not become true before timeout.");
        }

        private Task YieldOnUiAsync()
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            syncContext.Post(static state => ((TaskCompletionSource)state!).TrySetResult(), tcs);
            return tcs.Task;
        }

        public void PumpContinuationsUntilDone(Task bodyTask)
        {
            _ = bodyTask.ContinueWith(
                static (_, state) => ((BlockingCollection<Action>)state!).CompleteAdding(),
                uiQueue,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            foreach (var work in uiQueue.GetConsumingEnumerable())
                work();
        }

        public void Dispose()
        {
            activeHost = null;
            SynchronizationContext.SetSynchronizationContext(previousSyncCtx);
            Reactive.CurrentThreadDispatcher = previousDispatcher;
            uiQueue.Dispose();
        }

        private sealed class QueueSynchronizationContext(BlockingCollection<Action> queue) : SynchronizationContext
        {
            public override void Post(SendOrPostCallback d, object? state)
            {
                try
                {
                    queue.Add(() => d(state));
                }
                catch (InvalidOperationException)
                {
                }
            }
        }
    }
}

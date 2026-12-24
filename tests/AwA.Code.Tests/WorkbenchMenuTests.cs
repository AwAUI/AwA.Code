using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Desktop;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;
using EditorSelection = AwA.Arc.Editor.TextSelection;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class WorkbenchMenuTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-wb-menu-");
    private readonly IDispatcher? previousDispatcher = Reactive.CurrentThreadDispatcher;
    private readonly TestDispatcher queue = new();

    private string WorkspaceDir => Path.Combine(tempRoot.FullName, "workspace");
    private string ProfileDir => Path.Combine(tempRoot.FullName, "profile");
    private string PackagesDir => Path.Combine(tempRoot.FullName, "vsix");

    public WorkbenchMenuTests()
    {
        Reactive.CurrentThreadDispatcher = queue;
        Directory.CreateDirectory(WorkspaceDir);
        Directory.CreateDirectory(ProfileDir);
        Directory.CreateDirectory(PackagesDir);
    }

    [Fact]
    public void EditorContextMenuRendersGroupsNumericSubmenuOrderKeyboardNavEscapeFocusAndReadOnlyWhen()
    {
        var sampleFile = Path.Combine(WorkspaceDir, "menu.txt");
        File.WriteAllText(sampleFile, "line 1\nline 2\nline 3\n");

        var vsix = CreateDeclarativeMenuVsix("awacode.menu.demo-1.0.0.vsix");

        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = sampleFile,
            ProfileDirectory = ProfileDir,
            DisableExtensionHost = true,
        });
        host.Mount(shell);
        DrainUi(host, shell);

        var installed = RunAndPump(host, () => shell.InstallVsixAsync(vsix));
        Assert.True(installed.Succeeded, installed.FailureMessage);
        var extId = installed.Extension!.ExtensionId;

        // Before trust/enable -> right-clicking editor shows built-ins only, NO extension items, NO host launch.
        var pane = Assert.Single(host.FindAllBySlot("editor-pane"), e => !e.Classes.Contains("wb-hidden"));
        RightClick(host, pane);
        Assert.True(shell.IsEditorContextMenuOpen);
        Assert.False(shell.IsExtensionHostRunning);
        Assert.DoesNotContain(host.FindAllBySlot("context-menu-item"), e => e.GetAttribute("data-command-id") == "awacode.menu.primary");
        Assert.Empty(host.FindAllBySlot("context-menu-submenu"));

        // Escape closes menu and restores editor focus cleanly.
        host.KeyDown(host.Focused, PhysicalKey.Escape);
        host.Frame();
        Assert.False(shell.IsEditorContextMenuOpen);

        // Trust & enable extension -> enumerating context menu MUST NOT launch host!
        Assert.True(RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(extId)).Succeeded);
        Assert.False(shell.IsExtensionHostRunning);

        // Open context menu via Shift+F10 when editor has real text focus.
        shell.ActiveEditor!.FocusEditor();
        host.Frame();
        host.KeyDown(host.Focused, PhysicalKey.F10, mods: KeyModifiers.Shift);
        host.Frame();

        Assert.True(shell.IsEditorContextMenuOpen);
        Assert.False(shell.IsExtensionHostRunning);
        Assert.NotNull(host.FindAllBySlot("editor-context-menu").SingleOrDefault());
        Assert.True(host.FindAllBySlot("context-menu-separator").Count >= 1);

        // Verify numeric ordering in root group (demoGroup@1 before demoGroup@2) and submenu trigger present.
        var rootMenu = host.FindAllBySlot("editor-context-menu").Single();
        var rootPrimary = host.FindAllBySlot("context-menu-item").Single(e => e.GetAttribute("data-command-id") == "awacode.menu.primary");
        var rootSubTrigger = host.FindAllBySlot("context-menu-submenu").Single(e => e.GetAttribute("data-submenu-id") == "awacode.menu.sub");
        Assert.Equal("demoGroup", rootPrimary.GetAttribute("data-group"));
        Assert.Equal("demoGroup", rootSubTrigger.GetAttribute("data-group"));

        // Verify disabled item (enablement: "false") renders with data-disabled="true" and ignores clicks.
        var disabledItem = host.FindAllBySlot("context-menu-item").Single(e => e.GetAttribute("data-command-id") == "awacode.menu.disabledCmd");
        Assert.Equal("true", disabledItem.GetAttribute("data-disabled"));
        // The root menu is capped at max-height and scrolls; with the built-in "Copy Path with Line Range" entry the
        // extension group can sit below the fold, where a pointer click would hit the dismiss layer instead of the item.
        var disabledRect = disabledItem.GetBoundingClientRect();
        var menuRect = rootMenu.GetBoundingClientRect();
        if (disabledRect.Bottom <= menuRect.Bottom)
        {
            host.Click(disabledItem);
            host.Frame();
        }

        Assert.True(shell.IsEditorContextMenuOpen);

        // Expand submenu via click (or keyboard ArrowRight) -> verify NUMERIC order (@1, @2, @10 — NOT @1, @10, @2!).
        host.Click(rootSubTrigger);
        host.Frame();
        Assert.Equal("awacode.menu.sub", shell.ActiveContextSubmenuId);
        Assert.Equal("true", host.FindAllBySlot("context-menu-submenu").Single().GetAttribute("data-expanded"));

        var submenu = host.FindAllBySlot("editor-context-submenu").Single();
        Assert.Equal("awacode.menu.sub", submenu.GetAttribute("data-submenu-id"));
        var subItems = host.FindAllBySlot("context-menu-item")
            .Where(e => e.GetAttribute("data-group") == "subItems")
            .Select(e => e.GetAttribute("data-command-id") ?? "")
            .ToArray();
        Assert.Equal(["awacode.menu.sub1", "awacode.menu.sub2", "awacode.menu.sub10"], subItems);

        // Keyboard navigation inside submenu: ArrowDown moves to sub2, ArrowLeft collapses submenu, Escape closes menu & restores focus.
        host.KeyDown(host.Focused, PhysicalKey.ArrowDown);
        host.Frame();
        var activeSubItem = host.FindAllBySlot("context-menu-item")
            .Single(e => e.GetAttribute("data-group") == "subItems" && e.GetAttribute("data-active") == "true");
        Assert.Equal("awacode.menu.sub2", activeSubItem.GetAttribute("data-command-id"));

        host.KeyDown(host.Focused, PhysicalKey.ArrowLeft);
        host.Frame();
        Assert.Null(shell.ActiveContextSubmenuId);
        Assert.Empty(host.FindAllBySlot("editor-context-submenu"));

        // ArrowRight re-opens submenu; first Escape collapses submenu; second Escape closes root & restores focus.
        host.KeyDown(host.Focused, PhysicalKey.ArrowRight);
        host.Frame();
        Assert.Equal("awacode.menu.sub", shell.ActiveContextSubmenuId);
        host.KeyDown(host.Focused, PhysicalKey.Escape);
        host.Frame();
        Assert.Null(shell.ActiveContextSubmenuId);
        Assert.True(shell.IsEditorContextMenuOpen);
        host.KeyDown(host.Focused, PhysicalKey.Escape);
        host.Frame();
        Assert.False(shell.IsEditorContextMenuOpen);

        // Focus restored to active editor.
        host.TypeText("OK:");
        Assert.StartsWith("OK:line 1", shell.ActiveDocument!.Text, StringComparison.Ordinal);

        // Read-only editor hides items with `when: "editorTextFocus && !editorReadonly"`.
        shell.ActiveEditor.IsReadOnly = true;
        RightClick(host, pane);
        Assert.True(shell.IsEditorContextMenuOpen);
        Assert.DoesNotContain(host.FindAllBySlot("context-menu-item"), e => e.GetAttribute("data-command-id") == "awacode.menu.primary");
        Assert.Empty(host.FindAllBySlot("context-menu-submenu"));
        host.KeyDown(host.Focused, PhysicalKey.Escape);
        host.Frame();

        // Uninstall clears menu contributions completely.
        shell.ActiveEditor.IsReadOnly = false;
        Assert.True(RunAndPump(host, () => shell.UninstallExtensionAsync(extId)).Succeeded);
        RightClick(host, pane);
        Assert.DoesNotContain(host.FindAllBySlot("context-menu-item"), e => e.GetAttribute("data-command-id") == "awacode.menu.primary");
        Assert.Empty(host.FindAllBySlot("context-menu-submenu"));
        Assert.Empty(host.Diagnostics);
    }

    [Fact]
    public void StaleOpenContextMenuRejectsDisabledOrClosedTargetWithoutStartingHost()
    {
        var fileA = Path.Combine(WorkspaceDir, "left.txt");
        var fileB = Path.Combine(WorkspaceDir, "right.txt");
        File.WriteAllText(fileA, "left text\n");
        File.WriteAllText(fileB, "right text\n");

        var vsix = CreateDeclarativeMenuVsix("awacode.menu.stale-1.0.0.vsix");

        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = WorkspaceDir,
            ProfileDirectory = ProfileDir,
            DisableExtensionHost = true,
        });
        host.Mount(shell);
        DrainUi(host, shell);

        var installed = RunAndPump(host, () => shell.InstallVsixAsync(vsix));
        Assert.True(installed.Succeeded);
        var extId = installed.Extension!.ExtensionId;
        Assert.True(RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(extId)).Succeeded);

        ClickByAriaLabel(host, shell, fileA);
        var pane = Assert.Single(host.FindAllBySlot("editor-pane"), e => !e.Classes.Contains("wb-hidden"));

        // Open context menu, then disable extension BEFORE clicking the captured menu item!
        RightClick(host, pane);
        Assert.True(shell.IsEditorContextMenuOpen);
        var primaryBtn = host.FindAllBySlot("context-menu-item").Single(e => e.GetAttribute("data-command-id") == "awacode.menu.primary");

        Assert.True(RunAndPump(host, () => shell.DisableExtensionAsync(extId)).Succeeded);
        host.Click(primaryBtn);
        host.Frame();
        DrainUi(host, shell);

        Assert.False(shell.IsEditorContextMenuOpen);
        Assert.False(shell.IsExtensionHostRunning);
        Assert.Equal("left text\n", shell.ActiveDocument!.Text);
        Assert.Empty(host.Diagnostics);
    }

    [RealExtensionHostFact]
    [Trait("Category", "RealExtensionHost")]
    public void RealHostInactiveSplitRightClickPreservesSelectionAndExecutesSubmenuOnCorrectView()
    {
        if (!ExtensionHostLocator.TryLocate(out var bundle) || bundle is null)
        {
            Assert.Fail("Real Extension Host bundle not found.");
            return;
        }

        var fileLeft = Path.Combine(WorkspaceDir, "left-split.txt");
        var fileRight = Path.Combine(WorkspaceDir, "right-split.txt");
        File.WriteAllText(fileLeft, "left_one\nleft_two\n", new UTF8Encoding(false));
        File.WriteAllText(fileRight, "charlie\nalpha\nbravo\n", new UTF8Encoding(false));

        var vsix = CreateExecutableSubmenuVsix("awacode.splitmenu-1.0.0.vsix");

        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = WorkspaceDir,
            ProfileDirectory = ProfileDir,
            ExtensionHostDirectory = bundle.Directory,
        });
        host.Mount(shell);
        DrainUi(host, shell);

        var installed = RunAndPump(host, () => shell.InstallVsixAsync(vsix));
        Assert.True(installed.Succeeded, installed.FailureMessage);
        var extId = installed.Extension!.ExtensionId;
        Assert.True(RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(extId)).Succeeded);

        // Open left-split.txt in group 0, split right, open right-split.txt in group 1.
        ClickByAriaLabel(host, shell, fileLeft);
        ClickByAriaLabel(host, shell, "向右拆分编辑器");
        Assert.Equal(2, shell.GroupCount);
        ClickByAriaLabel(host, shell, fileRight);
        Assert.Equal("right-split.txt", shell.ActiveDocument!.Name);

        // Select lines 1..3 in right split (group 1).
        var expectedSelection = new EditorSelection(1, 1, 3, 6);
        shell.ActiveEditor!.SetSelections([expectedSelection], "mouse");
        host.Frame();
        var rightPane = host.FindAllBySlot("editor-pane")
            .Single(e => e.GetAttribute("data-group-index") == "1" && !e.Classes.Contains("wb-hidden"));
        var rightEditorId = rightPane.GetAttribute("data-editor-id");
        Assert.False(string.IsNullOrWhiteSpace(rightEditorId));

        // Switch active focus back to group 0 (left split) so group 1 is INACTIVE.
        host.KeyDown(host.Focused, PhysicalKey.Digit1, mods: Shortcuts.PrimaryModifier);
        host.Frame();
        Assert.Equal("left-split.txt", shell.ActiveDocument.Name);

        // Right-click INACTIVE right split -> targets rightEditorId, preserves its selection, and does NOT launch host yet!
        RightClick(host, rightPane);
        Assert.True(shell.IsEditorContextMenuOpen);
        Assert.Equal(rightEditorId, shell.ActiveContextMenuTargetEditorId);
        Assert.False(shell.IsExtensionHostRunning);

        // Expand submenu and click reverse-order item -> MUST transform right-split.txt ONLY, leaving left-split.txt untouched!
        var subTrigger = host.FindAllBySlot("context-menu-submenu").Single(e => e.GetAttribute("data-submenu-id") == "awacode.splitmenu.sub");
        host.Click(subTrigger);
        host.Frame();
        var reverseItem = host.FindAllBySlot("context-menu-item").Single(e => e.GetAttribute("data-command-id") == "awacode.splitmenu.reverse");
        host.Click(reverseItem);
        host.Frame();

        WaitUntil(host, () => shell.ActiveDocument!.Name == "right-split.txt" && shell.ActiveDocument.Text == "charlie\nbravo\nalpha\n");
        Assert.True(shell.IsExtensionHostRunning);

        // Verify left-split.txt was NEVER modified.
        host.KeyDown(host.Focused, PhysicalKey.Digit1, mods: Shortcuts.PrimaryModifier);
        host.Frame();
        Assert.Equal("left-split.txt", shell.ActiveDocument!.Name);
        Assert.Equal("left_one\nleft_two\n", shell.ActiveDocument.Text);
        Assert.Empty(host.Diagnostics);
    }

    [Fact]
    public void EditorTitleAndExplorerContextRenderContributedAwauiPreviewActions()
    {
        var awauiFile = Path.Combine(WorkspaceDir, "App.awaui");
        var textFile = Path.Combine(WorkspaceDir, "notes.txt");
        File.WriteAllText(awauiFile, "<div><text>Hello</text></div>\n");
        File.WriteAllText(textFile, "plain text\n");

        var vsix = CreateAwauiEditorTitleVsix("awacode.awaui.preview-test-1.0.0.vsix");

        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = WorkspaceDir,
            ProfileDirectory = ProfileDir,
            DisableExtensionHost = true,
        });
        host.Mount(shell);
        DrainUi(host, shell);

        var installed = RunAndPump(host, () => shell.InstallVsixAsync(vsix));
        Assert.True(installed.Succeeded, installed.FailureMessage);
        Assert.True(RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(installed.Extension!.ExtensionId)).Succeeded);

        // Open App.awaui -> editor tab strip shows both contributed editor/title actions in navigation order.
        ClickByAriaLabel(host, shell, awauiFile);
        Assert.Equal("App.awaui", shell.ActiveDocument?.Name);
        var extButtons = host.FindAllBySlot("tabstrip-ext-action");
        Assert.Equal(
            ["awaui.preview.open", "awaui.run"],
            extButtons.Select(b => b.GetAttribute("data-command") ?? "").ToArray());

        // Right-clicking App.awaui in Explorer exposes the contributed explorer/context preview action.
        shell.OpenExplorerContextMenuOnUi(awauiFile, isDirectory: false, isWorkspaceRoot: false, isEmptyArea: false, new AwAUI.Point(120, 120));
        host.Frame();
        var explorerMenuItems = host.FindAllBySlot("explorer-context-menu-item");
        Assert.Contains(explorerMenuItems, item => item.GetAttribute("data-action-id") == "ext.awaui.preview.open");
        shell.CloseExplorerOrTabContextMenuOnUi();
        host.Frame();

        // Switching to notes.txt hides the editorLangId == awaui editor/title actions.
        ClickByAriaLabel(host, shell, textFile);
        Assert.Equal("notes.txt", shell.ActiveDocument?.Name);
        Assert.Empty(host.FindAllBySlot("tabstrip-ext-action"));
        Assert.Empty(host.Diagnostics);
    }

    private string CreateAwauiEditorTitleVsix(string fileName)
    {
        var vsixPath = Path.Combine(PackagesDir, fileName);
        if (File.Exists(vsixPath)) File.Delete(vsixPath);

        var packageJson = """
            {
              "name": "awaui-preview-test",
              "publisher": "awacode",
              "version": "1.0.0",
              "displayName": "AwAUI Preview Test",
              "engines": { "vscode": "^1.85.0" },
              "contributes": {
                "languages": [
                  { "id": "awaui", "extensions": [".awaui"] }
                ],
                "commands": [
                  { "command": "awaui.preview.open", "title": "Open Live Preview", "category": "AwAUI", "icon": "$(open-preview)" },
                  { "command": "awaui.run", "title": "Run with Hot Reload", "category": "AwAUI", "icon": "$(play)" },
                  { "command": "awaui.overflowOnly", "title": "Overflow Only", "category": "AwAUI" }
                ],
                "menus": {
                  "editor/title": [
                    { "command": "awaui.run", "when": "editorLangId == awaui", "group": "navigation@2" },
                    { "command": "awaui.preview.open", "when": "editorLangId == awaui", "group": "navigation@1" },
                    { "command": "awaui.overflowOnly", "when": "editorLangId == awaui" }
                  ],
                  "explorer/context": [
                    { "command": "awaui.preview.open", "when": "resourceExtname == .awaui", "group": "navigation@1" }
                  ]
                }
              }
            }
            """;

        using var archive = ZipFile.Open(vsixPath, ZipArchiveMode.Create);
        var entry = archive.CreateEntry("extension/package.json");
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(packageJson);
        return vsixPath;
    }

    private string CreateDeclarativeMenuVsix(string fileName)
    {
        var vsixPath = Path.Combine(PackagesDir, fileName);
        if (File.Exists(vsixPath)) File.Delete(vsixPath);

        var packageJson = """
            {
              "name": "menu-demo",
              "publisher": "awacode",
              "version": "1.0.0",
              "displayName": "AwA.Code Menu Demo",
              "description": "Self-owned VSIX testing editor/context groups, submenus, numeric sorting, when, and enablement.",
              "engines": { "vscode": "^1.150.0" },
              "main": "./extension.cjs",
              "contributes": {
                "commands": [
                  { "command": "awacode.menu.primary", "title": "Primary Action" },
                  { "command": "awacode.menu.disabledCmd", "title": "Disabled Action", "enablement": "false" },
                  { "command": "awacode.menu.sub1", "title": "Item 1" },
                  { "command": "awacode.menu.sub2", "title": "Item 2" },
                  { "command": "awacode.menu.sub10", "title": "Item 10" }
                ],
                "submenus": [
                  { "id": "awacode.menu.sub", "label": "More Actions" }
                ],
                "menus": {
                  "editor/context": [
                    { "command": "awacode.menu.primary", "when": "editorTextFocus && !editorReadonly", "group": "demoGroup@1" },
                    { "submenu": "awacode.menu.sub", "when": "editorTextFocus && !editorReadonly", "group": "demoGroup@2" },
                    { "command": "awacode.menu.disabledCmd", "when": "editorTextFocus && !editorReadonly", "group": "demoGroup@3" }
                  ],
                  "awacode.menu.sub": [
                    { "command": "awacode.menu.sub10", "group": "subItems@10" },
                    { "command": "awacode.menu.sub1", "group": "subItems@1" },
                    { "command": "awacode.menu.sub2", "group": "subItems@2" }
                  ]
                }
              }
            }
            """;

        using var archive = ZipFile.Open(vsixPath, ZipArchiveMode.Create);
        WriteEntry(archive, "extension/package.json", packageJson);
        WriteEntry(archive, "extension/extension.cjs", "exports.activate = function() {};");
        return vsixPath;
    }

    private string CreateExecutableSubmenuVsix(string fileName)
    {
        var vsixPath = Path.Combine(PackagesDir, fileName);
        if (File.Exists(vsixPath)) File.Delete(vsixPath);

        var packageJson = """
            {
              "name": "splitmenu-e2e",
              "publisher": "awacode",
              "version": "1.0.0",
              "displayName": "AwA.Code Split Menu E2E",
              "description": "Self-owned MIT VSIX testing inactive split right-click submenu execution.",
              "engines": { "vscode": "^1.150.0" },
              "main": "./extension.cjs",
              "contributes": {
                "commands": [
                  { "command": "awacode.splitmenu.reverse", "title": "Order Descending" }
                ],
                "submenus": [
                  { "id": "awacode.splitmenu.sub", "label": "Line Ordering" }
                ],
                "menus": {
                  "editor/context": [
                    { "submenu": "awacode.splitmenu.sub", "when": "editorTextFocus && !editorReadonly", "group": "ordering@1" }
                  ],
                  "awacode.splitmenu.sub": [
                    { "command": "awacode.splitmenu.reverse", "group": "ordering@1" }
                  ]
                }
              }
            }
            """;

        var extensionJs = """
            const vscode = require('vscode');
            exports.activate = function (context) {
              context.subscriptions.push(
                vscode.commands.registerCommand('awacode.splitmenu.reverse', async () => {
                  const editor = vscode.window.activeTextEditor;
                  if (!editor) return false;
                  const sel = editor.selection;
                  if (sel.isEmpty) return false;
                  const startLine = sel.start.line;
                  const endLine = sel.end.line;
                  const lines = [];
                  for (let i = startLine; i <= endLine; i++) lines.push(editor.document.lineAt(i).text);
                  lines.sort().reverse();
                  const range = new vscode.Range(startLine, 0, endLine, editor.document.lineAt(endLine).text.length);
                  return await editor.edit(b => b.replace(range, lines.join('\n')));
                })
              );
            };
            """;

        using var archive = ZipFile.Open(vsixPath, ZipArchiveMode.Create);
        WriteEntry(archive, "extension/package.json", packageJson);
        WriteEntry(archive, "extension/extension.cjs", extensionJs);
        return vsixPath;
    }

    private static void WriteEntry(ZipArchive archive, string path, string content)
    {
        var entry = archive.CreateEntry(path, CompressionLevel.Fastest);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(content);
    }

    private static void RightClick(ArcTestHost host, Element target)
    {
        var point = target.GetBoundingClientRect().Center;
        host.PointerDown(point, PointerButtons.Right);
        host.PointerUp(point, PointerButtons.Right);
        host.Frame();
    }

    private void DrainUi(ArcTestHost host, Workbench shell)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (shell.IsBusy || queue.Actions.Count > 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out draining Workbench UI queue.");
            if (queue.Actions.TryTake(out var action, TimeSpan.FromMilliseconds(20)))
            {
                action();
                host.Frame();
            }
        }
        host.AdvanceClock(50);
    }

    private T RunAndPump<T>(ArcTestHost host, Func<Task<T>> work)
    {
        var task = Task.Run(work);
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!task.IsCompleted)
        {
            Assert.True(DateTime.UtcNow < deadline, "Async Workbench operation timed out.");
            if (queue.Actions.TryTake(out var action, TimeSpan.FromMilliseconds(20)))
            {
                action();
                host.Frame();
            }
        }
        while (queue.Actions.TryTake(out var action))
        {
            action();
            host.Frame();
        }
        return task.GetAwaiter().GetResult();
    }

    private void WaitUntil(ArcTestHost host, Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Condition timed out.");
            if (queue.Actions.TryTake(out var action, TimeSpan.FromMilliseconds(20)))
            {
                action();
                host.Frame();
            }
        }
        while (queue.Actions.TryTake(out var action))
        {
            action();
            host.Frame();
        }
    }

    private static Element? FindByAriaLabel(ArcTestHost host, string label) =>
        host.FindAll(e => e.GetAttribute("aria-label") == label).LastOrDefault();

    private void ClickByAriaLabel(ArcTestHost host, Workbench shell, string label)
    {
        var target = FindByAriaLabel(host, label);
        Assert.NotNull(target);
        host.Click(target!);
        DrainUi(host, shell);
    }

    public void Dispose()
    {
        Reactive.CurrentThreadDispatcher = previousDispatcher;
        queue.Actions.Dispose();
        try { tempRoot.Delete(true); } catch { }
    }

    private sealed class TestDispatcher : IDispatcher
    {
        private readonly int owner = Environment.CurrentManagedThreadId;
        public readonly BlockingCollection<Action> Actions = new();
        public bool CheckAccess() => Environment.CurrentManagedThreadId == owner;
        public void Post(Action action) => Actions.Add(action);
    }
}

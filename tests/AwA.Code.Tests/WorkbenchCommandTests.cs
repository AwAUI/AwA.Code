using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Extensions;
using AwA.Code.Desktop;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;
using EditorSelection = AwA.Arc.Editor.TextSelection;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class WorkbenchCommandTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-wb-cmd-");
    private readonly IDispatcher? previousDispatcher = Reactive.CurrentThreadDispatcher;
    private readonly TestDispatcher queue = new();

    private string WorkspaceDir => Path.Combine(tempRoot.FullName, "workspace");
    private string ProfileDir => Path.Combine(tempRoot.FullName, "profile");
    private string PackagesDir => Path.Combine(tempRoot.FullName, "vsix");

    public WorkbenchCommandTests()
    {
        Reactive.CurrentThreadDispatcher = queue;
        Directory.CreateDirectory(WorkspaceDir);
        Directory.CreateDirectory(ProfileDir);
        Directory.CreateDirectory(PackagesDir);
    }

    [Fact]
    public void UnifiedCommandPlatformRoutesToolbarPaletteShortcutsAndRecordsAnonymousDiagnostics()
    {
        var secretFile = Path.Combine(WorkspaceDir, "super-secret-notes.txt");
        File.WriteAllText(secretFile, "confidential body line\n");

        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            DisplayLocaleOverride = "zh-CN",
            InitialPath = secretFile,
            ProfileDirectory = ProfileDir,
            DisableExtensionHost = true,
        });
        host.Mount(shell);
        DrainUi(host, shell);

        // Edit via focused editor.
        shell.ActiveEditor!.FocusEditor();
        host.Frame();
        host.TypeText("EDIT:");
        Assert.True(shell.ActiveDocument!.Dirty);

        // Save via toolbar button -> routes through WindowCommandPlatform with CommandOrigin.Toolbar.
        ClickByAriaLabel(host, shell, "保存");
        WaitUntil(host, () => !shell.ActiveDocument.Dirty);
        Assert.Equal("EDIT:confidential body line\n", File.ReadAllText(secretFile));

        // Edit again and save via real keyboard shortcut (Mod+S) -> routes through KeybindingPlatform + WindowCommandPlatform.
        shell.ActiveEditor.FocusEditor();
        host.Frame();
        host.TypeText("KEY:");
        Assert.True(shell.ActiveDocument.Dirty);
        host.KeyDown(host.Focused, PhysicalKey.KeyS, mods: Shortcuts.PrimaryModifier);
        host.Frame();
        WaitUntil(host, () => !shell.ActiveDocument.Dirty);
        Assert.Equal("EDIT:KEY:confidential body line\n", File.ReadAllText(secretFile));

        // Verify anonymous traces record both origins and NEVER leak file paths or document contents.
        var traces = shell.GetCommandExecutionTraces();
        Assert.Contains(traces, t => t.CommandId == "workbench.action.files.save" && t.Origin == CommandOrigin.Toolbar && t.Status == CommandResultStatus.Completed);
        Assert.Contains(traces, t => t.CommandId == "workbench.action.files.save" && t.Origin == CommandOrigin.Keybinding && t.Status == CommandResultStatus.Completed);

        var diagEntries = shell.Diagnostics.Snapshot();
        Assert.Contains(diagEntries, d => d.Category == "commands" && d.EventName == "command.completed");
        foreach (var entry in diagEntries)
        {
            Assert.DoesNotContain("super-secret-notes", entry.AnonymousTargetId ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("confidential", entry.ErrorKind ?? "", StringComparison.OrdinalIgnoreCase);
        }

        Assert.Empty(host.Diagnostics);
    }

    [Fact]
    public void KeybindingsRespectFocusOverlaysRepeatImeReadonlyAndTrustWithoutStartingHost()
    {
        var sampleFile = Path.Combine(WorkspaceDir, "sample.txt");
        File.WriteAllText(sampleFile, "beta\nalpha\n");

        var vsix = CreateDeclarativeVsix(
            "demo.keys-1.0.0.vsix",
            "awacode",
            "keys-demo",
            "1.0.0",
            """
            {
              "commands": [
                { "command": "awacode.keys.bareFn", "title": "Bare Function Action" },
                { "command": "awacode.keys.chordAction", "title": "Chord Action" }
              ],
              "keybindings": [
                { "command": "awacode.keys.bareFn", "key": "f9", "when": "editorTextFocus && !editorReadonly" },
                { "command": "awacode.keys.chordAction", "key": "ctrl+k ctrl+u", "mac": "cmd+k cmd+u", "when": "editorTextFocus" }
              ]
            }
            """);

        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            DisplayLocaleOverride = "zh-CN",
            InitialPath = sampleFile,
            ProfileDirectory = ProfileDir,
            DisableExtensionHost = true,
        });
        host.Mount(shell);
        DrainUi(host, shell);

        // Install (disabled + untrusted by default) -> pressing F9 must NOT match or start host!
        var install = RunAndPump(host, () => shell.InstallVsixAsync(vsix));
        Assert.True(install.Succeeded, install.FailureMessage);
        var extId = install.Extension!.ExtensionId;

        shell.ActiveEditor!.FocusEditor();
        host.Frame();
        host.KeyDown(host.Focused, PhysicalKey.F9);
        host.Frame();
        Assert.DoesNotContain(shell.GetCommandExecutionTraces(), t => t.CommandId == "awacode.keys.bareFn");
        Assert.False(shell.IsExtensionHostRunning);

        // Trust & enable extension -> keybinding is registered declaratively WITHOUT starting host.
        var enabled = RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(extId));
        Assert.True(enabled.Succeeded, enabled.FailureMessage);
        Assert.False(shell.IsExtensionHostRunning);

        // 1. Without real editor text focus (focus on sidebar button) -> F9 MUST NOT fire!
        var extRailBtn = FindByAriaLabel(host, "扩展");
        Assert.NotNull(extRailBtn);
        extRailBtn!.Focus();
        host.Frame();
        host.KeyDown(host.Focused, PhysicalKey.F9);
        host.Frame();
        Assert.DoesNotContain(shell.GetCommandExecutionTraces(), t => t.CommandId == "awacode.keys.bareFn");

        // 2. While Command Palette overlay is open -> F9 MUST NOT fire!
        shell.ActiveEditor.FocusEditor();
        host.Frame();
        host.KeyDown(host.Focused, PhysicalKey.F1);
        host.Frame();
        host.KeyDown(host.Focused, PhysicalKey.F9);
        host.Frame();
        Assert.DoesNotContain(shell.GetCommandExecutionTraces(), t => t.CommandId == "awacode.keys.bareFn");
        host.KeyDown(host.Focused, PhysicalKey.Escape);
        host.Frame();

        // 3. Repeat key event (isRepeat: true) -> MUST NOT fire!
        shell.ActiveEditor.FocusEditor();
        host.Frame();
        host.Root.Input.DispatchKey(new RawKeyEvent(RawKeyEventType.Down, PhysicalKey.F9, KeyModifiers.None, true, 0, TimeSpan.Zero, "F9"));
        host.Frame();
        Assert.DoesNotContain(shell.GetCommandExecutionTraces(), t => t.CommandId == "awacode.keys.bareFn");

        // 4. IME composition ("Process" / active preedit) -> MUST NOT fire!
        host.Root.Input.DispatchKey(new RawKeyEvent(RawKeyEventType.Down, PhysicalKey.F9, KeyModifiers.None, false, 0, TimeSpan.Zero, "Process"));
        host.Frame();
        Assert.DoesNotContain(shell.GetCommandExecutionTraces(), t => t.CommandId == "awacode.keys.bareFn");

        var surface = host.Focused;
        Assert.NotNull(surface?.CustomTextInputClient);
        surface!.CustomTextInputClient!.SetComposition("zhong", new TextInputRange(0, 5));
        host.KeyDown(host.Focused, PhysicalKey.F9);
        host.Frame();
        Assert.DoesNotContain(shell.GetCommandExecutionTraces(), t => t.CommandId == "awacode.keys.bareFn");
        surface.CustomTextInputClient.SetComposition("", new TextInputRange(0, 0));

        // 5. Read-only editor -> !editorReadonly is false, so F9 MUST NOT fire!
        shell.ActiveEditor.IsReadOnly = true;
        host.KeyDown(host.Focused, PhysicalKey.F9);
        host.Frame();
        Assert.DoesNotContain(shell.GetCommandExecutionTraces(), t => t.CommandId == "awacode.keys.bareFn");
        shell.ActiveEditor.IsReadOnly = false;

        // 6. 2-step chord prefix enters PendingChordHint and clears cleanly on Escape!
        host.KeyDown(host.Focused, PhysicalKey.KeyK, mods: Shortcuts.PrimaryModifier);
        host.Frame();
        Assert.False(string.IsNullOrWhiteSpace(shell.PendingChordHint));
        host.KeyDown(host.Focused, PhysicalKey.Escape);
        host.Frame();
        Assert.Null(shell.PendingChordHint);

        // 7. Real editorTextFocus + writable -> F9 dispatches through WindowCommandPlatform (fails cleanly because host disabled).
        host.KeyDown(host.Focused, PhysicalKey.F9);
        host.Frame();
        WaitUntil(host, () => shell.GetCommandExecutionTraces().Any(t => t.CommandId == "awacode.keys.bareFn"));
        var trace = shell.GetCommandExecutionTraces().Last(t => t.CommandId == "awacode.keys.bareFn");
        Assert.Equal(CommandOrigin.Keybinding, trace.Origin);

        // 8. Uninstall clears keybindings immediately -> pressing F9 again produces NO new dispatch.
        int countBeforeUninstall = shell.GetCommandExecutionTraces().Count(t => t.CommandId == "awacode.keys.bareFn");
        var uninstalled = RunAndPump(host, () => shell.UninstallExtensionAsync(extId));
        Assert.True(uninstalled.Succeeded, uninstalled.FailureMessage);
        shell.ActiveEditor.FocusEditor();
        host.Frame();
        host.KeyDown(host.Focused, PhysicalKey.F9);
        host.Frame();
        Assert.Equal(countBeforeUninstall, shell.GetCommandExecutionTraces().Count(t => t.CommandId == "awacode.keys.bareFn"));
        Assert.Empty(host.Diagnostics);
    }

    [Fact]
    public void StaleTargetAndStaleExtensionGenerationRejectWithoutStartingHostOrRedirectingWrites()
    {
        var fileA = Path.Combine(WorkspaceDir, "a.txt");
        var fileB = Path.Combine(WorkspaceDir, "b.txt");
        File.WriteAllText(fileA, "file A original\n");
        File.WriteAllText(fileB, "file B original\n");

        var vsixV1 = CreateDeclarativeVsix(
            "demo.stale.v1.vsix",
            "awacode",
            "stale-demo",
            "1.0.0",
            """{ "commands": [{ "command": "awacode.stale.run", "title": "Stale Demo Run" }] }""");
        var vsixV2 = CreateDeclarativeVsix(
            "demo.stale.v2.vsix",
            "awacode",
            "stale-demo",
            "2.0.0",
            """{ "commands": [{ "command": "awacode.stale.run", "title": "Stale Demo Run v2" }] }""");

        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            DisplayLocaleOverride = "zh-CN",
            InitialPath = WorkspaceDir,
            ProfileDirectory = ProfileDir,
            DisableExtensionHost = true,
        });
        host.Mount(shell);
        DrainUi(host, shell);

        // Open A (double-click to promote out of VS Code preview mode) and B.
        ClickByAriaLabel(host, shell, fileA);
        ClickByAriaLabel(host, shell, fileA);
        ClickByAriaLabel(host, shell, fileB);
        ClickByAriaLabel(host, shell, "a.txt");
        Assert.Equal("a.txt", shell.ActiveDocument!.Name);

        // Capture a save target for A, edit B, close A -> executing captured A command MUST return Stale and NOT save B!
        var targetA = new CommandTarget(
            TargetKind: "editor",
            EditorId: host.FindAllBySlot("editor-pane")
                .First(e => !e.Classes.Contains("wb-hidden"))
                .GetAttribute("data-editor-id"));
        Assert.False(string.IsNullOrWhiteSpace(targetA.EditorId));

        ClickByAriaLabel(host, shell, "b.txt");
        shell.ActiveEditor!.FocusEditor();
        host.Frame();
        host.TypeText("UNSAVED:");
        Assert.True(shell.ActiveDocument.Dirty);

        ClickByAriaLabel(host, shell, "关闭 a.txt");
        Assert.Equal("b.txt", shell.ActiveDocument.Name);

        var staleSave = RunAndPump(host, () => shell.DispatchCommandAsync(
            "workbench.action.files.save",
            CommandOrigin.ContextMenu,
            target: targetA).AsTask());
        Assert.Equal(CommandResultStatus.Stale, staleSave.Status);
        Assert.Equal(CommandDiagnosticCode.TargetStale, staleSave.DiagnosticCode);
        Assert.True(shell.ActiveDocument.Dirty);
        Assert.Equal("file B original\n", File.ReadAllText(fileB));

        // Install & trust v1, capture its command handle, then disable -> executing stale handle returns Unauthorized/Disabled without starting host.
        var install = RunAndPump(host, () => shell.InstallVsixAsync(vsixV1));
        Assert.True(install.Succeeded);
        var extId = install.Extension!.ExtensionId;
        Assert.True(RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(extId)).Succeeded);

        var cmdEntry = Assert.Single(shell.GetRegisteredCommands(), c => c.Id == "awacode.stale.run");
        Assert.Equal(extId, cmdEntry.Owner);

        // Disable extension -> invoking captured handle MUST fail closed without starting host.
        Assert.True(RunAndPump(host, () => shell.DisableExtensionAsync(extId)).Succeeded);
        var afterDisable = RunAndPump(host, () => shell.DispatchCommandAsync(
            "awacode.stale.run",
            CommandOrigin.ContextMenu,
            expectedOwnerId: extId,
            expectedOwnerGeneration: 1).AsTask());
        Assert.NotEqual(CommandResultStatus.Completed, afterDisable.Status);
        Assert.False(shell.IsExtensionHostRunning);

        // Upgrade & re-trust v2 (new generation/SHA-256) -> old generation handle (gen 1) MUST STILL be rejected as Stale!
        Assert.True(RunAndPump(host, () => shell.UpgradeExtensionAsync(extId, vsixV2)).Succeeded);
        Assert.True(RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(extId)).Succeeded);
        var afterUpgradeOldHandle = RunAndPump(host, () => shell.DispatchCommandAsync(
            "awacode.stale.run",
            CommandOrigin.ContextMenu,
            expectedOwnerId: extId,
            expectedOwnerGeneration: 1).AsTask());
        Assert.Equal(CommandResultStatus.Stale, afterUpgradeOldHandle.Status);
        Assert.False(shell.IsExtensionHostRunning);
        Assert.Empty(host.Diagnostics);
    }

    [RealExtensionHostFact]
    [Trait("Category", "RealExtensionHost")]
    public void RealHostBareFunctionKeybindingExecutesTrustedExtensionAndUndoesCleanly()
    {
        if (!ExtensionHostLocator.TryLocate(out var bundle) || bundle is null)
        {
            Assert.Fail("Real Extension Host bundle not found.");
            return;
        }

        var sampleFile = Path.Combine(WorkspaceDir, "fn-key.txt");
        File.WriteAllText(sampleFile, "zebra\nalpha\nmiddle\n", new UTF8Encoding(false));

        var vsix = CreateExecutableKeybindingVsix("awacode.fnkey-1.0.0.vsix");

        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            DisplayLocaleOverride = "zh-CN",
            InitialPath = sampleFile,
            ProfileDirectory = ProfileDir,
            ExtensionHostDirectory = bundle.Directory,
        });
        host.Mount(shell);
        DrainUi(host, shell);

        var installed = RunAndPump(host, () => shell.InstallVsixAsync(vsix));
        Assert.True(installed.Succeeded, installed.FailureMessage);
        var extId = installed.Extension!.ExtensionId;
        var enabled = RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(extId));
        Assert.True(enabled.Succeeded, enabled.FailureMessage);
        Assert.False(shell.IsExtensionHostRunning);

        // Select lines 1..3 and press bare F9 with real editor text focus.
        shell.ActiveEditor!.FocusEditor();
        shell.ActiveEditor.SetSelections([new EditorSelection(1, 1, 3, 7)], "mouse");
        host.Frame();
        RunAndPump(host, async () => { await shell.FlushExtensionHostSyncAsync(); return true; });

        host.KeyDown(host.Focused, PhysicalKey.F9);
        host.Frame();
        WaitUntil(host, () => shell.ActiveDocument!.Text == "alpha\nmiddle\nzebra\n");
        Assert.True(shell.IsExtensionHostRunning);

        // Single undo reverts cleanly.
        Assert.True(shell.ActiveEditor.Undo());
        host.Frame();
        Assert.Equal("zebra\nalpha\nmiddle\n", shell.ActiveDocument!.Text);

        // Read-only file on disk (chmod 444) MUST reject extension TextEditor.edit mutation even when keybinding when is only editorTextFocus!
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
        {
            var roFile = Path.Combine(WorkspaceDir, "readonly-fn.txt");
            File.WriteAllText(roFile, "zebra\nalpha\nmiddle\n", new UTF8Encoding(false));
            File.SetUnixFileMode(roFile, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            try
            {
                using var roHost = new ArcTestHost(1360, 814);
                var roShell = new Workbench(new WorkbenchOptions
                {
                    DisplayLocaleOverride = "zh-CN",
                    InitialPath = roFile,
                    ProfileDirectory = ProfileDir,
                    ExtensionHostDirectory = bundle.Directory,
                });
                roHost.Mount(roShell);
                DrainUi(roHost, roShell);
                RunAndPump(roHost, () => roShell.ReloadExtensionsAsync());

                roShell.ActiveEditor!.FocusEditor();
                roShell.ActiveEditor.SetSelections([new EditorSelection(1, 1, 3, 7)], "mouse");
                roHost.Frame();
                var verBefore = roShell.ActiveDocument!.Version;
                roHost.KeyDown(roHost.Focused, PhysicalKey.F9);
                roHost.Frame();
                WaitUntil(roHost, () => roShell.GetCommandExecutionTraces().Any(t => t.CommandId == "awacode.fnkey.orderLines"));
                Assert.Equal("zebra\nalpha\nmiddle\n", roShell.ActiveDocument.Text);
                Assert.Equal(verBefore, roShell.ActiveDocument.Version);
            }
            finally
            {
                File.SetUnixFileMode(roFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }

        Assert.Empty(host.Diagnostics);
    }

    private string CreateDeclarativeVsix(string fileName, string publisher, string name, string version, string contributesJson)
    {
        var vsixPath = Path.Combine(PackagesDir, fileName);
        if (File.Exists(vsixPath)) File.Delete(vsixPath);

        var packageJson = $$"""
            {
              "name": "{{name}}",
              "publisher": "{{publisher}}",
              "version": "{{version}}",
              "displayName": "{{name}} {{version}}",
              "description": "Self-owned declarative command test VSIX",
              "engines": { "vscode": "^1.150.0" },
              "main": "./extension.cjs",
              "contributes": {{contributesJson}}
            }
            """;

        using var archive = ZipFile.Open(vsixPath, ZipArchiveMode.Create);
        WriteEntry(archive, "extension/package.json", packageJson);
        WriteEntry(archive, "extension/extension.cjs", "exports.activate = function() {};");
        return vsixPath;
    }

    private string CreateExecutableKeybindingVsix(string fileName)
    {
        var vsixPath = Path.Combine(PackagesDir, fileName);
        if (File.Exists(vsixPath)) File.Delete(vsixPath);

        var packageJson = """
            {
              "name": "fnkey-e2e",
              "publisher": "awacode",
              "version": "1.0.0",
              "displayName": "AwA.Code Function Key E2E",
              "description": "Self-owned MIT VSIX testing declarative F9 keybinding.",
              "engines": { "vscode": "^1.150.0" },
              "main": "./extension.cjs",
              "contributes": {
                "commands": [
                  { "command": "awacode.fnkey.orderLines", "title": "Order Selected Lines" }
                ],
                "keybindings": [
                  { "command": "awacode.fnkey.orderLines", "key": "f9", "when": "editorTextFocus" }
                ]
              }
            }
            """;

        var extensionJs = """
            const vscode = require('vscode');
            exports.activate = function (context) {
              context.subscriptions.push(
                vscode.commands.registerCommand('awacode.fnkey.orderLines', async () => {
                  const editor = vscode.window.activeTextEditor;
                  if (!editor) return false;
                  const sel = editor.selection;
                  if (sel.isEmpty) return false;
                  const startLine = sel.start.line;
                  const endLine = sel.end.line;
                  const lines = [];
                  for (let i = startLine; i <= endLine; i++) lines.push(editor.document.lineAt(i).text);
                  lines.sort();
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

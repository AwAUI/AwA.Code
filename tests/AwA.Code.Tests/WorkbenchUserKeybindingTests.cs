using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using AwA.Arc.Tests;
using AwA.Code.Core.Commands;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class WorkbenchUserKeybindingTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-user-kb-");
    private readonly IDispatcher? previousDispatcher = Reactive.CurrentThreadDispatcher;
    private readonly TestDispatcher queue = new();

    private string WorkspaceDir => Path.Combine(tempRoot.FullName, "workspace");
    private string ProfileDir => Path.Combine(tempRoot.FullName, "profile");
    private string PackagesDir => Path.Combine(tempRoot.FullName, "vsix");

    public WorkbenchUserKeybindingTests()
    {
        Reactive.CurrentThreadDispatcher = queue;
        Directory.CreateDirectory(WorkspaceDir);
        Directory.CreateDirectory(ProfileDir);
        Directory.CreateDirectory(PackagesDir);
    }

    [Fact]
    public void UserKeybindings_RealKeyDown_OverrideRemovalUnbindChordReloadRollbackDeleteAndDisplayUpdate()
    {
        var sampleFile = Path.Combine(WorkspaceDir, "notes.txt");
        File.WriteAllText(sampleFile, "hello\n");

        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = sampleFile,
            ProfileDirectory = ProfileDir,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
        });
        host.Mount(shell);
        DrainUi(host, shell);

        shell.ActiveEditor!.FocusEditor();
        host.Frame();

        // Baseline: default primary+s shortcut is shown and saves via KeyDown.
        var defaultSaveShortcut = shell.GetEffectiveCommandShortcut("workbench.action.files.save");
        Assert.False(string.IsNullOrWhiteSpace(defaultSaveShortcut));

        // 1. Apply user keybindings.json:
        //    - Disable default Mod+S via '-workbench.action.files.save'
        //    - Rebind save to 2-step chord 'ctrl+k ctrl+s' (mac: 'cmd+k cmd+s')
        //    - Unbind F1 via empty command ""
        var applyV1 = shell.ApplyUserKeybindingsJson("""
            // User override test
            [
              { "key": "ctrl+s", "mac": "cmd+s", "command": "-workbench.action.files.save" },
              { "key": "ctrl+k ctrl+s", "mac": "cmd+k cmd+s", "command": "workbench.action.files.save", "when": "editorTextFocus" },
              { "key": "f1", "command": "" },
            ]
            """);
        Assert.True(applyV1.Applied);
        Assert.Equal(3, applyV1.ActiveRuleCount);
        host.Frame();

        // Palette & context menu shortcut display must reflect the new 2-step chord (not old Cmd+S / Ctrl+S)!
        var expectedChordLabel = OperatingSystem.IsMacOS() ? "Cmd+K Cmd+S" : "Ctrl+K Ctrl+S";
        Assert.Equal(expectedChordLabel, shell.GetEffectiveCommandShortcut("workbench.action.files.save"));

        // Verify Editor Context Menu displays the updated shortcut label!
        var editorSlot = host.FindAll(e => e.GetAttribute("data-slot") == "arc-code-editor").Last();
        var editorBox = editorSlot.GetBoundingClientRect();
        var clickPoint = new Point(editorBox.X + 40, editorBox.Y + 40);
        host.PointerDown(clickPoint, PointerButtons.Right);
        host.PointerUp(clickPoint, PointerButtons.Right);
        host.Frame();
        Assert.True(shell.IsEditorContextMenuOpen);
        var saveMenuRow = host.FindAll(e =>
            e.GetAttribute("data-slot") == "context-menu-item" &&
            e.GetAttribute("data-command-id") == "workbench.action.files.save").FirstOrDefault();
        Assert.NotNull(saveMenuRow);
        var shortcutText = CollectText(saveMenuRow!);
        Assert.Contains(expectedChordLabel, shortcutText, StringComparison.Ordinal);
        host.KeyDown(host.Focused, PhysicalKey.Escape);
        host.Frame();

        // Verify empty-command "" unbound F1 (pressing F1 must NOT open command palette).
        shell.ActiveEditor.FocusEditor();
        host.Frame();
        host.KeyDown(host.Focused, PhysicalKey.F1);
        host.Frame();
        Assert.Empty(host.FindAll(e => e.Classes.Contains("wb-palette")));

        // Verify '-workbench.action.files.save' disabled Mod+S (typing dirties doc; Mod+S must NOT save).
        host.TypeText("A:");
        Assert.True(shell.ActiveDocument!.Dirty);
        host.KeyDown(host.Focused, PhysicalKey.KeyS, mods: Shortcuts.PrimaryModifier);
        host.Frame();
        DrainUi(host, shell);
        Assert.True(shell.ActiveDocument.Dirty);
        Assert.Equal("hello\n", File.ReadAllText(sampleFile));

        // Verify 2-step chord enters PendingChordHint and saves on second key!
        host.KeyDown(host.Focused, PhysicalKey.KeyK, mods: Shortcuts.PrimaryModifier);
        host.Frame();
        Assert.False(string.IsNullOrWhiteSpace(shell.PendingChordHint));

        // Syntax error reload MUST preserve v1 snapshot!
        var badReload = shell.ApplyUserKeybindingsJson("[ { \"key\": \"f9\", ");
        Assert.False(badReload.Applied);
        Assert.True(badReload.PreservedPreviousSnapshot);
        Assert.NotEmpty(shell.UserKeybindingsDiagnostics);

        // Complete the chord to save using preserved v1!
        host.KeyDown(host.Focused, PhysicalKey.KeyS, mods: Shortcuts.PrimaryModifier);
        host.Frame();
        WaitUntil(host, () => !shell.ActiveDocument.Dirty);
        Assert.Null(shell.PendingChordHint);
        Assert.Equal("A:hello\n", File.ReadAllText(sampleFile));

        // 2. Start chord prefix, then hot-reload valid v2 -> MUST clear PendingChordHint!
        host.KeyDown(host.Focused, PhysicalKey.KeyK, mods: Shortcuts.PrimaryModifier);
        host.Frame();
        Assert.False(string.IsNullOrWhiteSpace(shell.PendingChordHint));

        var applyV2 = shell.ApplyUserKeybindingsJson("""
            [
              { "key": "f8", "command": "workbench.action.files.save", "when": "editorTextFocus" }
            ]
            """);
        Assert.True(applyV2.Applied);
        DrainUi(host, shell);
        Assert.Null(shell.PendingChordHint);
        Assert.Equal("F8", shell.GetEffectiveCommandShortcut("workbench.action.files.save"));

        // Verify Command Palette reflects the live updated shortcut (F8) without restarting!
        host.KeyDown(host.Focused, PhysicalKey.F1);
        host.Frame();
        var savePaletteRow = host.FindAll(e => e.GetAttribute("data-command-id") == "workbench.action.files.save").FirstOrDefault();
        Assert.NotNull(savePaletteRow);
        Assert.Contains("F8", CollectText(savePaletteRow!), StringComparison.Ordinal);

        // While Command Palette is open, delete keybindings.json (ApplyUserKeybindingsJson(null)) -> palette shortcut restores live!
        var cleared = shell.ApplyUserKeybindingsJson(null);
        Assert.True(cleared.Applied);
        Assert.True(cleared.ClearedToDefaults);
        DrainUi(host, shell);
        host.Frame();
        var restoredPaletteRow = host.FindAll(e => e.GetAttribute("data-command-id") == "workbench.action.files.save").FirstOrDefault();
        Assert.NotNull(restoredPaletteRow);
        Assert.Contains(defaultSaveShortcut!, CollectText(restoredPaletteRow!), StringComparison.Ordinal);

        host.KeyDown(host.Focused, PhysicalKey.Escape);
        host.Frame();

        // After delete recovery, default Mod+S saves again via real KeyDown!
        shell.ActiveEditor.FocusEditor();
        host.Frame();
        host.TypeText("B:");
        Assert.True(shell.ActiveDocument.Dirty);
        host.KeyDown(host.Focused, PhysicalKey.KeyS, mods: Shortcuts.PrimaryModifier);
        host.Frame();
        WaitUntil(host, () => !shell.ActiveDocument.Dirty);
        Assert.Equal("A:B:hello\n", File.ReadAllText(sampleFile));
    }

    [Fact]
    public void ConfigContextKeys_DriveUserKeybindingWhenClausesLive_AndDisabledExtensionCannotExecuteViaOverride()
    {
        var sampleFile = Path.Combine(WorkspaceDir, "config-test.txt");
        File.WriteAllText(sampleFile, "line1\n");

        var vsix = CreateDeclarativeVsix(
            "demo.disabled-1.0.0.vsix",
            "awacode",
            "disabled-ext",
            "1.0.0",
            """
            {
              "commands": [
                { "command": "awacode.disabled.action", "title": "Disabled Extension Action" }
              ],
              "keybindings": [
                { "command": "awacode.disabled.action", "key": "f9", "when": "editorTextFocus" }
              ]
            }
            """);

        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = sampleFile,
            ProfileDirectory = ProfileDir,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
        });
        host.Mount(shell);
        DrainUi(host, shell);

        // Install extension (disabled & untrusted by default).
        var install = RunAndPump(host, () => shell.InstallVsixAsync(vsix));
        Assert.True(install.Succeeded, install.FailureMessage);

        // User adds an explicit override trying to invoke the disabled extension command on F9,
        // AND adds a config.*-gated keybinding on F7 ('config.custom.allowQuickSave == true').
        var apply = shell.ApplyUserKeybindingsJson("""
            [
              { "key": "f9", "command": "awacode.disabled.action", "when": "editorTextFocus" },
              { "key": "f7", "command": "workbench.action.files.save", "when": "editorTextFocus && config.custom.allowQuickSave == true" }
            ]
            """);
        Assert.True(apply.Applied);

        shell.ActiveEditor!.FocusEditor();
        host.Frame();

        // 1. Disabled extension MUST NOT execute or start host even with an explicit user keybinding override!
        host.KeyDown(host.Focused, PhysicalKey.F9);
        host.Frame();
        DrainUi(host, shell);
        Assert.False(shell.IsExtensionHostRunning);
        var disabledTrace = shell.GetCommandExecutionTraces().LastOrDefault(t => t.CommandId == "awacode.disabled.action");
        Assert.NotNull(disabledTrace);
        Assert.Equal(CommandResultStatus.Disabled, disabledTrace!.Status);
        Assert.Equal(CommandDiagnosticCode.CommandDisabled, disabledTrace.DiagnosticCode);

        // 2. config.custom.allowQuickSave is initially unset -> F7 must NOT save!
        host.TypeText("CFG:");
        Assert.True(shell.ActiveDocument!.Dirty);
        host.KeyDown(host.Focused, PhysicalKey.F7);
        host.Frame();
        DrainUi(host, shell);
        Assert.True(shell.ActiveDocument.Dirty);

        // Push config.custom.allowQuickSave = true -> F7 now matches and saves!
        shell.ApplyConfigurationContextKeys(new Dictionary<string, ContextValue>(StringComparer.Ordinal)
        {
            ["custom.allowQuickSave"] = ContextValue.FromBoolean(true),
        });
        host.Frame();
        host.KeyDown(host.Focused, PhysicalKey.F7);
        host.Frame();
        WaitUntil(host, () => !shell.ActiveDocument.Dirty);
        Assert.Equal("CFG:line1\n", File.ReadAllText(sampleFile));

        // Removing/flipping config.custom.allowQuickSave = false disables F7 again!
        shell.ApplyConfigurationContextKeys(new Dictionary<string, ContextValue>(StringComparer.Ordinal)
        {
            ["custom.allowQuickSave"] = ContextValue.FromBoolean(false),
        });
        host.TypeText("NO:");
        Assert.True(shell.ActiveDocument.Dirty);
        host.KeyDown(host.Focused, PhysicalKey.F7);
        host.Frame();
        DrainUi(host, shell);
        Assert.True(shell.ActiveDocument.Dirty);
    }

    [Fact]
    public void QuickInputFocus_BlocksUserKeybindingBleedThrough_AndClearsPendingChord()
    {
        var sampleFile = Path.Combine(WorkspaceDir, "quickinput.txt");
        File.WriteAllText(sampleFile, "init\n");

        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = sampleFile,
            ProfileDirectory = ProfileDir,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
        });
        host.Mount(shell);
        DrainUi(host, shell);

        // Bind F7 globally (no !inQuickInput when-clause!) and 2-step chord Ctrl/Cmd+K Ctrl/Cmd+S.
        var apply = shell.ApplyUserKeybindingsJson("""
            [
              { "key": "f7", "command": "workbench.action.files.save" },
              { "key": "ctrl+k ctrl+s", "mac": "cmd+k cmd+s", "command": "workbench.action.files.save" }
            ]
            """);
        Assert.True(apply.Applied);

        shell.ActiveEditor!.FocusEditor();
        host.Frame();
        host.TypeText("DIRTY:");
        Assert.True(shell.ActiveDocument!.Dirty);

        // Enter a pending chord before QuickInput opens.
        host.KeyDown(host.Focused, PhysicalKey.KeyK, mods: Shortcuts.PrimaryModifier);
        host.Frame();
        Assert.False(string.IsNullOrWhiteSpace(shell.PendingChordHint));

        // Open native QuickInput (ShowInputBoxAsync) -> must clear pending chord and block F7 bleed-through!
        var inputTask = shell.ShowInputBoxAsync(new QuickInputBoxOptions(
            Title: "Rename Symbol",
            Prompt: "Enter new name",
            Value: "alpha"));
        WaitUntil(host, () => shell.IsQuickInputOpen && shell.IsInputBoxOpen);
        host.Frame();

        // Opening QuickInput cleared the pending chord!
        Assert.Null(shell.PendingChordHint);

        // Pressing F7 while QuickInput is open MUST NOT bleed through to save the document!
        host.KeyDown(host.Focused, PhysicalKey.F7);
        host.Frame();
        DrainUi(host, shell);
        Assert.True(shell.ActiveDocument.Dirty);
        Assert.Equal("init\n", File.ReadAllText(sampleFile));

        // Escape cancels QuickInput cleanly.
        host.KeyDown(host.Focused, PhysicalKey.Escape);
        host.Frame();
        var boxResult = WaitForTask(host, inputTask);
        Assert.False(boxResult.Accepted);
        Assert.False(shell.IsQuickInputOpen);
    }

    [Fact]
    public void DiskKeybindingsFile_InitialLoad_BrokenReloadPreservesSnapshot_DeleteRestoresDefaults_AndNeverCreatesFile()
    {
        var sampleFile = Path.Combine(WorkspaceDir, "disk-kb.txt");
        File.WriteAllText(sampleFile, "disk\n");

        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = sampleFile,
            ProfileDirectory = ProfileDir,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
        });
        host.Mount(shell);
        DrainUi(host, shell);

        var kbPath = shell.UserKeybindingsFilePath;
        Assert.Equal(Path.Combine(ProfileDir, "keybindings.json"), kbPath);

        // Missing file: ReloadUserKeybindingsFromDisk clears to defaults and NEVER creates the file.
        var missingRes = shell.ReloadUserKeybindingsFromDisk();
        Assert.True(missingRes.Applied);
        Assert.True(missingRes.ClearedToDefaults);
        Assert.False(File.Exists(kbPath));

        shell.ActiveEditor!.FocusEditor();
        host.Frame();
        var defaultSaveLabel = shell.GetEffectiveCommandShortcut("workbench.action.files.save");
        Assert.False(string.IsNullOrWhiteSpace(defaultSaveLabel));

        // Create valid JSONC profile/keybindings.json -> overrides save to F6!
        File.WriteAllText(kbPath, """
            // Disk keybindings override
            [
              { "key": "ctrl+s", "mac": "cmd+s", "command": "-workbench.action.files.save" },
              { "key": "f6", "command": "workbench.action.files.save", "when": "editorTextFocus" },
            ]
            """, new UTF8Encoding(false));

        var loaded = shell.ReloadUserKeybindingsFromDisk();
        Assert.True(loaded.Applied);
        Assert.Equal(2, loaded.ActiveRuleCount);
        Assert.Equal("F6", shell.GetEffectiveCommandShortcut("workbench.action.files.save"));

        // Corrupt the file on disk -> preserves F6 snapshot untouched!
        File.WriteAllText(kbPath, "[ { \"key\": \"f6\", \"command\": ", new UTF8Encoding(false));
        var corrupt = shell.ReloadUserKeybindingsFromDisk();
        Assert.False(corrupt.Applied);
        Assert.True(corrupt.PreservedPreviousSnapshot);
        Assert.Equal("F6", shell.GetEffectiveCommandShortcut("workbench.action.files.save"));

        // Real KeyDown on preserved F6 still saves!
        host.TypeText("DISK:");
        Assert.True(shell.ActiveDocument!.Dirty);
        host.KeyDown(host.Focused, PhysicalKey.F6);
        host.Frame();
        WaitUntil(host, () => !shell.ActiveDocument.Dirty);
        Assert.Equal("DISK:disk\n", File.ReadAllText(sampleFile));

        // Delete profile/keybindings.json -> restores default Mod+S!
        File.Delete(kbPath);
        var deleted = shell.ReloadUserKeybindingsFromDisk();
        Assert.True(deleted.Applied);
        Assert.True(deleted.ClearedToDefaults);
        Assert.Equal(defaultSaveLabel, shell.GetEffectiveCommandShortcut("workbench.action.files.save"));
        Assert.False(File.Exists(kbPath));
    }

    private string CreateDeclarativeVsix(
        string fileName,
        string publisher,
        string name,
        string version,
        string contributesJson)
    {
        var path = Path.Combine(PackagesDir, fileName);
        if (File.Exists(path))
            File.Delete(path);

        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        WriteEntry(archive, "extension/package.json", $$"""
            {
              "name": "{{name}}",
              "publisher": "{{publisher}}",
              "displayName": "{{name}}",
              "version": "{{version}}",
              "engines": { "vscode": "^1.79.0" },
              "main": "./out/extension.js",
              "contributes": {{contributesJson}}
            }
            """);
        WriteEntry(archive, "extension/out/extension.js", "exports.activate = function() {}; exports.deactivate = function() {};");
        return path;
    }

    private static void WriteEntry(ZipArchive archive, string path, string content)
    {
        var entry = archive.CreateEntry(path, CompressionLevel.Fastest);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(content);
    }

    private static string CollectText(Element root)
    {
        var sb = new StringBuilder();
        void Walk(Element el)
        {
            if (el is TextElement te && !string.IsNullOrEmpty(te.Content))
            {
                if (sb.Length > 0)
                    sb.Append(' ');
                sb.Append(te.Content);
            }
            foreach (var child in el.Children)
                Walk(child);
        }
        Walk(root);
        return sb.ToString();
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
        return WaitForTask(host, task);
    }

    private T WaitForTask<T>(ArcTestHost host, Task<T> task)
    {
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

using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Desktop;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

internal sealed class RealExtensionHostFactAttribute : FactAttribute
{
    public RealExtensionHostFactAttribute()
    {
        bool required = string.Equals(
            Environment.GetEnvironmentVariable("AWACODE_RUN_REAL_HOST_TESTS"),
            "1",
            StringComparison.Ordinal);

        if (!required && !ExtensionHostLocator.TryLocate(out _))
        {
            Skip = "Real Extension Host bundle not present (set AWACODE_RUN_REAL_HOST_TESTS=1 to require real host execution).";
        }
    }
}

internal sealed class VolarRealExtensionHostFactAttribute : FactAttribute
{
    public VolarRealExtensionHostFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AWACODE_VOLAR_EXTENSION_DIR")))
            Skip = "Set AWACODE_VOLAR_EXTENSION_DIR to the extracted Vue (Official) v3.4.2 extension directory.";
    }
}

[Trait("Category", "RealExtensionHost")]
[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class WorkbenchRealHostTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-wb-realhost-");
    private readonly IDispatcher? previousDispatcher = Reactive.CurrentThreadDispatcher;
    private readonly TestDispatcher queue = new();

    private string WorkspaceDir => Path.Combine(tempRoot.FullName, "workspace");
    private string ProfileDir => Path.Combine(tempRoot.FullName, "profile");
    private string PackagesDir => Path.Combine(tempRoot.FullName, "vsix");

    public WorkbenchRealHostTests()
    {
        Reactive.CurrentThreadDispatcher = queue;
        Directory.CreateDirectory(WorkspaceDir);
        Directory.CreateDirectory(ProfileDir);
        Directory.CreateDirectory(PackagesDir);
    }

    private static ExtensionHostBundleLocation RequireRealHost()
    {
        if (ExtensionHostLocator.TryLocate(out var bundle) && bundle is not null)
            return bundle;

        Assert.Fail(
            "Real Extension Host test was invoked, but no built Code OSS Extension Host bundle was found. " +
            "Build it with: node src/AwA.Code.ExtensionHost/build.mjs");
        throw new InvalidOperationException();
    }

    [VolarRealExtensionHostFact]
    public void OpeningVueStartsVolarAndProvidesCompletionsAndDefinitions()
    {
        string extension = Environment.GetEnvironmentVariable("AWACODE_VOLAR_EXTENSION_DIR")!;
        string vsix = Path.Combine(PackagesDir, "vue.volar-3.4.2.vsix");
        using (var archive = ZipFile.Open(vsix, ZipArchiveMode.Create))
        {
            foreach (string file in Directory.EnumerateFiles(extension, "*", SearchOption.AllDirectories))
            {
                string entry = Path.GetRelativePath(extension, file).Replace('\\', '/');
                archive.CreateEntryFromFile(file, $"extension/{entry}");
            }
        }

        string filePath = Path.Combine(WorkspaceDir, "Probe.vue");
        string helperPath = Path.Combine(WorkspaceDir, "helper.ts");
        File.WriteAllText(helperPath, "export const model = { customProperty: 42 }\n");
        File.WriteAllText(Path.Combine(WorkspaceDir, "tsconfig.json"), """
            {"include":["**/*.ts","**/*.vue"],"compilerOptions":{"strict":true}}
            """);
        File.WriteAllText(filePath, """
            <script setup lang="ts">
            import { model } from "./helper"
            const value = model.customProperty
            </script>
            <template>
              <di
            </template>
            """);
        var uri = new Uri(filePath);

        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = WorkspaceDir,
            ProfileDirectory = ProfileDir,
            ExtensionHostDirectory = RequireRealHost().Directory,
            IsWorkspaceTrusted = true,
        });
        host.Mount(shell);
        try
        {
            DrainUi(host, shell);
            var installed = RunAndPump(host, () => shell.InstallVsixAsync(vsix));
            Assert.True(installed.Succeeded, installed.FailureMessage);
            Assert.Equal("3.4.2", installed.Extension!.Version);
            var enabled = RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(installed.Extension.ExtensionId));
            Assert.True(enabled.Succeeded, enabled.FailureMessage);
            Assert.False(shell.IsExtensionHostRunning);
            Assert.DoesNotContain(shell.ExtensionOutputChannels.Values, channel => channel.Label == "Vue Language Server");

            var tab = RunAndPump(host, () => shell.OpenFileWithLifecycleAsync(uri, null, false, null, false, default));
            Assert.Equal("vue", tab!.Language);
            RunAndPump(host, async () => { await shell.FlushExtensionHostSyncAsync(); return true; });

            // No extension command is executed: a template completion proves the real Volar LSP initialized.
            var templateItems = RunAndPump(host, async () =>
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var pos = new AwA.Arc.Editor.TextPosition(6, 6);
                var replace = new AwA.Arc.Editor.TextRange(6, 4, 6, 6);
                while (true)
                {
                    var items = await shell.QueryExtensionCompletionsAsync(uri, "vue", pos, replace, null, timeout.Token);
                    if (items.Any(item => item.Label == "transition"))
                        return items;
                    await Task.Delay(50, timeout.Token);
                }
            });
            Assert.Contains(templateItems, item => item.Label == "transition");
            Assert.Contains(shell.ExtensionOutputChannels.Values, channel => channel.Label == "Vue Language Server");

            var scriptItems = RunAndPump(host, () => shell.QueryExtensionCompletionsAsync(uri, "vue",
                new AwA.Arc.Editor.TextPosition(3, 21), new AwA.Arc.Editor.TextRange(3, 21, 3, 21), "."));
            Assert.Contains(scriptItems, item => item.Label == "customProperty");
            var links = RunAndPump(host, () => shell.QueryExtensionDefinitionsAsync(uri, "vue", 3, 27));
            Assert.Contains(links, link => link.TargetUri.LocalPath == helperPath && link.TargetRange.StartLineNumber == 1);

            // Volar may show its welcome webview on first use; return focus to the source file.
            Assert.Same(tab, RunAndPump(host, () => shell.OpenFileWithLifecycleAsync(uri, null, false, null, false, default)));
            tab.ApplySelections([ExtensionSelection.Collapsed(3, 27)], source: "test");
            Assert.True(RunAndPump(host, () => shell.RevealDefinitionOnTargetTabFromCommandAsync(null, default)));
            Assert.Equal(helperPath, shell.GetCurrentActiveTabForLspOnUi()!.Session.CanonicalUri.LocalPath);
        }
        finally
        {
            RunAndPump(host, async () => { await shell.BeginTeardownAsync(); return true; });
        }
    }

    [RealExtensionHostFact]
    public void DocumentOpenDispatchesGenericExplicitAndInferredLanguageActivation()
    {
        using var host = new ArcTestHost(1280, 760);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = WorkspaceDir,
            ProfileDirectory = ProfileDir,
            ExtensionHostDirectory = RequireRealHost().Directory,
        });
        host.Mount(shell);
        try
        {
            DrainUi(host, shell);
            foreach (var (name, activation) in new (string Name, string Activation)[]
            {
                ("generic", "\"activationEvents\": [\"onLanguage\"]"),
                ("explicit", "\"activationEvents\": [\"onLanguage:markdown\"]"),
                ("inferred", "\"contributes\": {\"languages\": [{\"id\": \"markdown\", \"configuration\": \"./language.json\"}]}"),
            })
            {
                string vsix = Path.Combine(PackagesDir, $"{name}.vsix");
                using (var zip = ZipFile.Open(vsix, ZipArchiveMode.Create))
                {
                    WriteEntry(zip, "extension/package.json", $$"""
                        {"name":"{{name}}","publisher":"language-test","version":"1.0.0",
                         "engines":{"vscode":"^1.88.0"},"main":"./extension.cjs",{{activation}}}
                        """);
                    WriteEntry(zip, "extension/language.json", "{}");
                    WriteEntry(zip, "extension/extension.cjs", $$"""
                        const vscode = require('vscode');
                        exports.activate = context => {
                          const doc = vscode.workspace.textDocuments.find(doc => doc.languageId === 'markdown');
                          if (doc) context.subscriptions.push(vscode.window.createOutputChannel('activation:{{name}}'));
                        };
                        """);
                }
                var installed = RunAndPump(host, () => shell.InstallVsixAsync(vsix));
                Assert.True(installed.Succeeded, installed.FailureMessage);
                var enabled = RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(installed.Extension!.ExtensionId));
                Assert.True(enabled.Succeeded, enabled.FailureMessage);
            }
            Assert.Empty(shell.ExtensionOutputChannels);

            string filePath = Path.Combine(WorkspaceDir, "test.md");
            File.WriteAllText(filePath, "# Language activation");
            Assert.NotNull(RunAndPump(host, () => shell.OpenFileWithLifecycleAsync(new Uri(filePath), null, false, null, false, default)));
            RunAndPump(host, async () =>
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (shell.ExtensionOutputChannels.Values.Count(channel => channel.Label.StartsWith("activation:", StringComparison.Ordinal)) < 3)
                    await Task.Delay(20, timeout.Token);
                return true;
            });
            Assert.All(new[] { "generic", "explicit", "inferred" }, name =>
                Assert.Single(shell.ExtensionOutputChannels.Values, channel => channel.Label == $"activation:{name}"));
        }
        finally
        {
            RunAndPump(host, async () => { await shell.BeginTeardownAsync(); return true; });
        }
    }

    [RealExtensionHostFact]
    public void RealHostTracksWorkspaceTrustAcrossGrantRevocationAndSwitch()
    {
        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = WorkspaceDir,
            ProfileDirectory = ProfileDir,
            ExtensionHostDirectory = RequireRealHost().Directory,
        });
        host.Mount(shell);
        DrainUi(host, shell);
        var vsix = CreateRealWorkflowVsix("workspace-trust.vsix");
        var install = RunAndPump(host, () => shell.InstallVsixAsync(vsix));
        Assert.True(install.Succeeded, install.FailureMessage);
        var enabled = RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(install.Extension!.ExtensionId));
        Assert.True(enabled.Succeeded, enabled.FailureMessage);

        void Check(bool trusted, int grants)
        {
            var result = RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("awacode.wb.echo", ["probe"])).Result;
            Assert.Equal(trusted, result.GetProperty("trusted").GetBoolean());
            Assert.Equal(grants, result.GetProperty("grants").GetInt32());
        }

        RunAndPump(host, () => shell.SetWorkspaceTrustedAsync(false));
        Check(false, 0);
        long generation = shell.ActiveExtensionHostGeneration;
        RunAndPump(host, () => shell.SetWorkspaceTrustedAsync(true));
        RunAndPump(host, () => shell.SetWorkspaceTrustedAsync(true));
        Check(true, 1);
        Assert.Equal(generation, shell.ActiveExtensionHostGeneration);
        RunAndPump(host, () => shell.SetWorkspaceTrustedAsync(false));
        Assert.False(shell.IsExtensionHostRunning);
        Check(false, 0);
        RunAndPump(host, () => shell.SetWorkspaceTrustedAsync(true));
        var other = tempRoot.CreateSubdirectory("other-workspace").FullName;
        RunAndPump(host, async () => { await shell.SwitchWorkspaceAsync(other); return true; });
        Check(false, 0);
        RunAndPump(host, async () => { await shell.SwitchWorkspaceAsync(WorkspaceDir); return true; });
        Check(true, 0);
    }

    [RealExtensionHostFact]
    public void RealHostVsixFullWorkflowSplitUtf16EditsSingleUndoRedoSaveCloseAndRevocation()
    {
        var bundle = RequireRealHost();

        var sampleFile = Path.Combine(WorkspaceDir, "utf16.txt");
        File.WriteAllText(sampleFile, "a😀中\nnext", new UTF8Encoding(false));

        var vsixPath = CreateRealWorkflowVsix("awacode.wb.e2e-1.0.0.vsix");

        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = WorkspaceDir,
            ProfileDirectory = ProfileDir,
            ExtensionHostDirectory = bundle!.Directory,
        });
        host.Mount(shell);
        DrainUi(host, shell);

        // 1. Install local VSIX -> disabled by default, host NOT running.
        var install = RunAndPump(host, () => shell.InstallVsixAsync(vsixPath));
        Assert.True(install.Succeeded, install.FailureMessage);
        var extId = install.Extension!.ExtensionId;
        Assert.False(install.Extension.IsEnabled);
        Assert.False(shell.IsExtensionHostRunning);

        // 2. Explicit trust & enable -> commands appear deduplicated; host still lazy until first execution.
        var enabled = RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(extId));
        Assert.True(enabled.Succeeded, enabled.FailureMessage);
        Assert.True(shell.IsExtensionTrusted(extId));
        Assert.False(shell.IsExtensionHostRunning);
        Assert.Single(shell.GetRegisteredCommands(), c => c.Id == "awacode.wb.echo");

        // 3. ACT-01 + CMD-01: First command execution starts real host, activates once, persists workspaceState.
        var echo1 = RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("awacode.wb.echo", ["hello"]));
        Assert.True(shell.IsExtensionHostRunning);
        Assert.True(shell.ActiveExtensionHostGeneration > 0);
        Assert.Equal(1, echo1.Result.GetProperty("activations").GetInt32());
        Assert.Equal("hello", echo1.Result.GetProperty("value").GetString());

        var echo2 = RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("awacode.wb.echo", ["中文参数"]));
        Assert.Equal(1, echo2.Result.GetProperty("activations").GetInt32());
        Assert.Equal("中文参数", echo2.Result.GetProperty("value").GetString());

        // Dynamic command registered by extension appears once; contributed command stays deduplicated (not duplicated!).
        DrainUi(host, shell);
        Assert.Single(shell.GetRegisteredCommands(), c => c.Id == "awacode.wb.echo");
        Assert.Single(shell.GetRegisteredCommands(), c => c.Id == "awacode.wb.dynamicPing");

        // 4. VIEW-01 + POS-01: Open split views (Column 1 & Column 2) sharing ONE EditorSession/TextDocument + UTF-16 check.
        var splitRes = RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("awacode.wb.openSplitAndCheckUtf16", [sampleFile]));
        Assert.Equal(2, shell.GroupCount);
        Assert.Equal(2, shell.TabCount);
        Assert.Equal(1, splitRes.Result.GetProperty("leftViewColumn").GetInt32());
        Assert.Equal(2, splitRes.Result.GetProperty("rightViewColumn").GetInt32());
        Assert.True(splitRes.Result.GetProperty("sameLeftRightDocument").GetBoolean());
        Assert.True(splitRes.Result.GetProperty("sameOpenedDocument").GetBoolean());
        Assert.Equal("中", splitRes.Result.GetProperty("charAt3").GetString());
        Assert.Equal(3, splitRes.Result.GetProperty("offsetAt3").GetInt32());
        Assert.True(splitRes.Result.GetProperty("roundTripEqual").GetBoolean());

        // 5. preserveFocus + UTF-16 selection in Column 2 while Column 1 stays focused.
        var preserveRes = RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("awacode.wb.showPreserveFocus", [sampleFile]));
        Assert.Equal(1, preserveRes.Result.GetProperty("activeColumn").GetInt32());
        Assert.Equal(3, preserveRes.Result.GetProperty("rightSelStartChar").GetInt32());
        Assert.Equal(4, preserveRes.Result.GetProperty("rightSelEndChar").GetInt32());

        // 6. EditorPane rebuild (toggle minimap & word wrap) must NOT reopen document or reset undo stack.
        Click(host, shell, "切换缩略图");
        Click(host, shell, "命令面板");
        host.TypeText("切换自动换行");
        Click(host, shell, "视图: 切换自动换行");
        Assert.Equal(2, shell.TabCount);
        Assert.Equal(2, shell.ActiveEditor!.Document!.ViewCount);

        // 7. EDIT-01: WorkspaceEdit replaces '中' -> '文' atomically with 1 change event (rangeOffset=3, rangeLength=1).
        var editRes = RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("awacode.wb.applyWorkspaceEdit", [sampleFile, "文"]));
        Assert.True(editRes.Result.GetProperty("applied").GetBoolean());
        Assert.Equal("a😀文\nnext", editRes.Result.GetProperty("afterText").GetString());
        Assert.Equal(1, editRes.Result.GetProperty("changeEventCount").GetInt32());
        Assert.Equal(3, editRes.Result.GetProperty("firstChangeOffset").GetInt32());
        Assert.Equal(1, editRes.Result.GetProperty("firstChangeLength").GetInt32());
        Assert.Equal("a😀文\nnext", shell.ActiveDocument!.Text);
        Assert.True(shell.ActiveDocument.Dirty);

        // 8. UNDO-01 + REDO: Focus Group 2, single undo restores 'a😀中\nnext' with Undo reason; single redo restores 'a😀文\nnext'.
        var undoRes = RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("awacode.wb.undoAndRedo", [sampleFile]));
        Assert.Equal("Undo", undoRes.Result.GetProperty("undoReason").GetString());
        Assert.Equal("a😀中\nnext", undoRes.Result.GetProperty("afterUndoText").GetString());
        Assert.Equal("Redo", undoRes.Result.GetProperty("redoReason").GetString());
        Assert.Equal("a😀文\nnext", undoRes.Result.GetProperty("afterRedoText").GetString());
        Assert.Equal("a😀文\nnext", shell.ActiveDocument.Text);

        // 9. TextEditor.edit targeting Column 2 while Column 1 is focused -> edits source view's doc, 1 undo restores.
        var teEditRes = RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("awacode.wb.applyTextEditorEditInCol2WhileCol1Focused", [sampleFile, "字"]));
        Assert.True(teEditRes.Result.GetProperty("applied").GetBoolean());
        Assert.Equal("a😀字\nnext", teEditRes.Result.GetProperty("afterText").GetString());
        Assert.Equal("a😀字\nnext", shell.ActiveDocument.Text);
        Assert.True(shell.ActiveEditor!.Undo());
        host.Frame();
        RunAndPump(host, async () => { await shell.FlushExtensionHostSyncAsync(); return true; });
        Assert.Equal("a😀文\nnext", shell.ActiveDocument.Text);

        // 10. Mixed unsupported WorkspaceEdit (text replace + createFile) -> whole batch rejected; buffer/disk/undo unchanged!
        var textBeforeMixed = shell.ActiveDocument.Text;
        var versionBeforeMixed = shell.ActiveDocument.Version;
        var diskBeforeMixed = File.ReadAllText(sampleFile);
        var mixedRes = RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("awacode.wb.applyMixedUnsupported", [sampleFile]));
        Assert.False(mixedRes.Result.GetProperty("applied").GetBoolean());
        Assert.Equal(textBeforeMixed, shell.ActiveDocument.Text);
        Assert.Equal(versionBeforeMixed, shell.ActiveDocument.Version);
        Assert.Equal(diskBeforeMixed, File.ReadAllText(sampleFile));
        Assert.False(File.Exists(Path.Combine(WorkspaceDir, "should-not-exist.txt")));

        // 10b. Mixed MetadataNeedsConfirmation WorkspaceEdit (normal replace + needsConfirmation: true)
        // -> whole batch rejected atomically with ZERO memory writes, ZERO disk writes, and unchanged undo stack!
        var confirmRes = RunAndPump(host, () => shell.ExecuteCommandAsync("awacode.wb.applyNeedsConfirmationMixed", [sampleFile]));
        var confirmCmdRes = Assert.IsType<ExtensionCommandResult>(confirmRes);
        Assert.False(confirmCmdRes.Result.GetProperty("applied").GetBoolean());
        Assert.Equal(textBeforeMixed, shell.ActiveDocument.Text);
        Assert.Equal(versionBeforeMixed, shell.ActiveDocument.Version);
        Assert.Equal(diskBeforeMixed, File.ReadAllText(sampleFile));
        Assert.True(shell.ActiveEditor!.CanUndo);
        Assert.True(shell.ActiveEditor.Undo());
        host.Frame();
        Assert.Equal("a😀中\nnext", shell.ActiveDocument.Text);
        Assert.True(shell.ActiveEditor.Redo());
        host.Frame();
        RunAndPump(host, async () => { await shell.FlushExtensionHostSyncAsync(); return true; });
        Assert.Equal("a😀文\nnext", shell.ActiveDocument.Text);

        // 11. Save via extension (doc.save()) persists to disk and clears dirty flag.
        var saveRes = RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("awacode.wb.saveDoc", [sampleFile]));
        Assert.True(saveRes.Result.GetProperty("saved").GetBoolean());
        Assert.Equal("a😀文\nnext", File.ReadAllText(sampleFile));
        Assert.False(shell.ActiveDocument.Dirty);

        // 12. Closing right group removes only 1 view; document stays open in Group 1. Closing last view closes document in host.
        Click(host, shell, "关闭 utf16.txt");
        RunAndPump(host, async () => { await shell.FlushExtensionHostSyncAsync(); return true; });
        Assert.Equal(1, shell.GroupCount);
        Assert.Equal(1, shell.TabCount);
        var afterCloseOne = RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("awacode.wb.inspectOpenDocsAndEditors", [sampleFile]));
        Assert.True(afterCloseOne.Result.GetProperty("hasDocument").GetBoolean());
        Assert.Equal(1, afterCloseOne.Result.GetProperty("visibleEditorCount").GetInt32());

        Click(host, shell, "关闭 utf16.txt");
        RunAndPump(host, async () => { await shell.FlushExtensionHostSyncAsync(); return true; });
        Assert.Equal(0, shell.TabCount);
        var afterCloseLast = RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("awacode.wb.inspectOpenDocsAndEditors", [sampleFile]));
        Assert.False(afterCloseLast.Result.GetProperty("hasDocument").GetBoolean());
        Assert.Equal(0, afterCloseLast.Result.GetProperty("visibleEditorCount").GetInt32());

        // 13. Disabling extension stops running host and revokes both contributed and dynamic commands cleanly.
        var disabled = RunAndPump(host, () => shell.DisableExtensionAsync(extId));
        Assert.True(disabled.Succeeded, disabled.FailureMessage);
        Assert.False(shell.IsExtensionHostRunning);
        Assert.Empty(shell.RegisteredDynamicCommands);
        Assert.DoesNotContain(shell.GetRegisteredCommands(), c => c.Id == "awacode.wb.echo");
        Assert.DoesNotContain(shell.GetRegisteredCommands(), c => c.Id == "awacode.wb.dynamicPing");
        Assert.Empty(host.Diagnostics);
    }

    [RealExtensionHostFact]
    public void RealHostRejectsClosedTabEditsAndSurvivesHostDisconnect()
    {
        var bundle = RequireRealHost();

        var sampleFile = Path.Combine(WorkspaceDir, "reopen.txt");
        File.WriteAllText(sampleFile, "a😀中\nline2", new UTF8Encoding(false));

        var vsixPath = CreateRealWorkflowVsix("awacode.wb.reopen-1.0.0.vsix");

        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = sampleFile,
            ProfileDirectory = ProfileDir,
            ExtensionHostDirectory = bundle!.Directory,
        });
        host.Mount(shell);
        DrainUi(host, shell);

        var installed = RunAndPump(host, () => shell.InstallVsixAsync(vsixPath));
        Assert.True(installed.Succeeded);
        var enabled = RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(installed.Extension!.ExtensionId));
        Assert.True(enabled.Succeeded);

        // Capture a TextEditor reference for the currently open tab.
        var cap = RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("awacode.wb.captureActiveEditor", []));
        Assert.True(cap.Result.GetProperty("captured").GetBoolean());

        // Close the file completely, then reopen the exact same path (versions reset to 1!).
        Click(host, shell, "关闭 reopen.txt");
        RunAndPump(host, async () => { await shell.FlushExtensionHostSyncAsync(); return true; });
        Assert.Equal(0, shell.TabCount);

        Click(host, shell, sampleFile);
        RunAndPump(host, async () => { await shell.FlushExtensionHostSyncAsync(); return true; });
        Assert.Equal(1, shell.TabCount);
        Assert.Equal(1, shell.ActiveDocument!.Version);

        // Attempt to edit through the stale captured TextEditor from before close+reopen -> MUST be rejected!
        var staleEdit = RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("awacode.wb.editCapturedEditor", ["STALE"]));
        Assert.False(staleEdit.Result.GetProperty("applied").GetBoolean());
        Assert.Equal("a😀中\nline2", shell.ActiveDocument.Text);
        Assert.False(shell.ActiveDocument.Dirty);

        // Verify a fresh edit on the reopened document succeeds cleanly after stale rejection.
        var freshEdit = RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("awacode.wb.applyWorkspaceEdit", [sampleFile, "新"]));
        Assert.True(freshEdit.Result.GetProperty("applied").GetBoolean());
        Assert.Equal("a😀新\nline2", shell.ActiveDocument.Text);
        Assert.True(shell.ActiveEditor!.Undo());
        host.Frame();
        RunAndPump(host, async () => { await shell.FlushExtensionHostSyncAsync(); return true; });
        Assert.Equal("a😀中\nline2", shell.ActiveDocument.Text);

        // Disconnect/stop host -> dynamic commands revoked, editor remains completely functional!
        RunAndPump(host, async () => { await shell.StopExtensionHostAsync(); return true; });
        DrainUi(host, shell);
        Assert.False(shell.IsExtensionHostRunning);
        Assert.Empty(shell.RegisteredDynamicCommands);

        shell.ActiveEditor!.FocusEditor();
        host.TypeText("LOCAL:");
        Assert.Equal("LOCAL:a😀中\nline2", shell.ActiveDocument.Text);
        Click(host, shell, "保存");
        Assert.Equal("LOCAL:a😀中\nline2", File.ReadAllText(sampleFile));
        Assert.Empty(host.Diagnostics);
    }

    [RealExtensionHostFact]
    public void RealHostReverseSetSelectionsDoesNotOverwriteSubsequentUiSelection()
    {
        var bundle = RequireRealHost();

        var sampleFile = Path.Combine(WorkspaceDir, "selection-race.txt");
        File.WriteAllText(sampleFile, "line_one_target\nsecond_line_a\nthird_line_b\n", new UTF8Encoding(false));

        var vsixPath = CreateRealWorkflowVsix("awacode.wb.selection-race-1.0.0.vsix");

        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = sampleFile,
            ProfileDirectory = ProfileDir,
            ExtensionHostDirectory = bundle!.Directory,
        });
        host.Mount(shell);
        DrainUi(host, shell);

        var installed = RunAndPump(host, () => shell.InstallVsixAsync(vsixPath));
        Assert.True(installed.Succeeded, installed.FailureMessage);
        var enabled = RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(installed.Extension!.ExtensionId));
        Assert.True(enabled.Succeeded, enabled.FailureMessage);

        for (int round = 0; round < 10; round++)
        {
            var marker = $"line-round-{round:D2}!";
            // Trigger extension edit + reverse editor.selection = (0,0)-(0,14) without awaiting completion first,
            // mirroring a QuickPick callback that edits line 1 and sets selection while the UI immediately moves on.
            var editCmd = Task.Run(() => shell.ExecuteExtensionCommandAsync("awacode.wb.editAndSelectLine1", [marker]));

            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                if (queue.Actions.TryTake(out var act, TimeSpan.FromMilliseconds(10)))
                {
                    act();
                    host.Frame();
                }

                var sel = shell.ActiveEditor!.GetSelections();
                if (shell.ActiveDocument!.Text.StartsWith(marker, StringComparison.Ordinal) &&
                    sel.Count == 1 &&
                    sel[0] == new AwA.Arc.Editor.TextSelection(1, 1, 1, marker.Length + 1))
                {
                    break;
                }
            }

            // Immediately set a multi-line UI selection on lines 2..3 and flush host sync.
            shell.ActiveEditor!.SetSelections([new AwA.Arc.Editor.TextSelection(2, 1, 3, 13)], "api");
            host.Frame();
            RunAndPump(host, async () =>
            {
                await editCmd;
                await shell.FlushExtensionHostSyncAsync();
                return true;
            });

            // Host MUST see the newer UI multi-line selection (2,1)-(3,13), NEVER the stale reverse (1,1)-(1,15).
            var observed = RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("awacode.wb.readActiveSelection", []));
            Assert.Equal(2, observed.Result.GetProperty("startLine").GetInt32());
            Assert.Equal(1, observed.Result.GetProperty("startColumn").GetInt32());
            Assert.Equal(3, observed.Result.GetProperty("endLine").GetInt32());
            Assert.Equal(13, observed.Result.GetProperty("endColumn").GetInt32());
        }

        Assert.Empty(host.Diagnostics);
    }

    private string CreateRealWorkflowVsix(string fileName)
    {
        var vsixPath = Path.Combine(PackagesDir, fileName);
        if (File.Exists(vsixPath)) File.Delete(vsixPath);

        var packageJson = """
            {
              "name": "wb-e2e",
              "publisher": "awacode",
              "version": "1.0.0",
              "displayName": "AwA.Code Workbench E2E",
              "description": "Self-owned MIT VSIX for Workbench real host verification.",
              "engines": { "vscode": "^1.150.0" },
              "main": "./extension.cjs",
              "contributes": {
                "commands": [
                  { "command": "awacode.wb.echo", "title": "WB E2E: Echo" },
                  { "command": "awacode.wb.openSplitAndCheckUtf16", "title": "WB E2E: Open Split" },
                  { "command": "awacode.wb.showPreserveFocus", "title": "WB E2E: Preserve Focus" },
                  { "command": "awacode.wb.applyWorkspaceEdit", "title": "WB E2E: WorkspaceEdit" },
                  { "command": "awacode.wb.undoAndRedo", "title": "WB E2E: Undo And Redo" },
                  { "command": "awacode.wb.applyTextEditorEditInCol2WhileCol1Focused", "title": "WB E2E: TextEditor Edit" },
                  { "command": "awacode.wb.applyMixedUnsupported", "title": "WB E2E: Mixed Unsupported" },
                  { "command": "awacode.wb.applyNeedsConfirmationMixed", "title": "WB E2E: Needs Confirmation Mixed" },
                  { "command": "awacode.wb.saveDoc", "title": "WB E2E: Save Doc" },
                  { "command": "awacode.wb.inspectOpenDocsAndEditors", "title": "WB E2E: Inspect Docs" },
                  { "command": "awacode.wb.captureActiveEditor", "title": "WB E2E: Capture Editor" },
                  { "command": "awacode.wb.editCapturedEditor", "title": "WB E2E: Edit Captured" },
                  { "command": "awacode.wb.editAndSelectLine1", "title": "WB E2E: Edit And Select Line 1" },
                  { "command": "awacode.wb.readActiveSelection", "title": "WB E2E: Read Active Selection" }
                ]
              }
            }
            """;

        var extensionJs = """
            const vscode = require('vscode');
            const path = require('node:path');

            let activations = 0;
            let capturedEditor = null;

            function reasonName(reason) {
              if (reason === vscode.TextDocumentChangeReason.Undo) return 'Undo';
              if (reason === vscode.TextDocumentChangeReason.Redo) return 'Redo';
              return null;
            }

            async function resolveDoc(filePath) {
              const uri = vscode.Uri.file(filePath);
              const existing = vscode.workspace.textDocuments.find(d => d.uri.toString() === uri.toString());
              return existing ?? vscode.workspace.openTextDocument(uri);
            }

            exports.activate = function (context) {
              activations++;
              let grants = 0;
              context.subscriptions.push(
                vscode.workspace.onDidGrantWorkspaceTrust(() => grants++),
                vscode.commands.registerCommand('awacode.wb.dynamicPing', () => ({ pong: true, activations })),

                vscode.commands.registerCommand('awacode.wb.echo', async value => {
                  await context.workspaceState.update('last', value);
                  return { activations, value: context.workspaceState.get('last'), trusted: vscode.workspace.isTrusted, grants };
                }),

                vscode.commands.registerCommand('awacode.wb.openSplitAndCheckUtf16', async filePath => {
                  const doc = await resolveDoc(filePath);
                  const left = await vscode.window.showTextDocument(doc, { viewColumn: vscode.ViewColumn.One, preview: false });
                  const right = await vscode.window.showTextDocument(doc, { viewColumn: vscode.ViewColumn.Two, preview: false });
                  const from = new vscode.Position(0, 3);
                  const range = new vscode.Range(from, new vscode.Position(0, 4));
                  const roundTrip = doc.positionAt(3);
                  return {
                    leftViewColumn: left.viewColumn ?? null,
                    rightViewColumn: right.viewColumn ?? null,
                    sameLeftRightDocument: left.document === right.document,
                    sameOpenedDocument: left.document === doc,
                    charAt3: doc.getText(range),
                    offsetAt3: doc.offsetAt(from),
                    roundTripEqual: roundTrip.isEqual(from),
                  };
                }),

                vscode.commands.registerCommand('awacode.wb.showPreserveFocus', async filePath => {
                  const doc = await resolveDoc(filePath);
                  await vscode.window.showTextDocument(doc, { viewColumn: vscode.ViewColumn.One, preserveFocus: false, preview: false });
                  const right = await vscode.window.showTextDocument(doc, {
                    viewColumn: vscode.ViewColumn.Two,
                    preserveFocus: true,
                    preview: false,
                    selection: new vscode.Range(new vscode.Position(0, 3), new vscode.Position(0, 4)),
                  });
                  return {
                    activeColumn: vscode.window.activeTextEditor?.viewColumn ?? null,
                    rightSelStartChar: right.selection.start.character,
                    rightSelEndChar: right.selection.end.character,
                  };
                }),

                vscode.commands.registerCommand('awacode.wb.applyWorkspaceEdit', async (filePath, replacement) => {
                  const doc = await resolveDoc(filePath);
                  const events = [];
                  const sub = vscode.workspace.onDidChangeTextDocument(e => {
                    if (e.document === doc && e.contentChanges.length > 0) events.push(e);
                  });
                  try {
                    const edit = new vscode.WorkspaceEdit();
                    edit.replace(doc.uri, new vscode.Range(new vscode.Position(0, 3), new vscode.Position(0, 4)), replacement);
                    const applied = await vscode.workspace.applyEdit(edit);
                    return {
                      applied,
                      afterText: doc.getText(),
                      changeEventCount: events.length,
                      firstChangeOffset: events[0]?.contentChanges[0]?.rangeOffset ?? -1,
                      firstChangeLength: events[0]?.contentChanges[0]?.rangeLength ?? -1,
                    };
                  } finally {
                    sub.dispose();
                  }
                }),

                vscode.commands.registerCommand('awacode.wb.undoAndRedo', async filePath => {
                  const doc = await resolveDoc(filePath);
                  await vscode.commands.executeCommand('workbench.action.focusSecondEditorGroup');

                  const waitReason = expected => new Promise((resolve, reject) => {
                    const sub = vscode.workspace.onDidChangeTextDocument(e => {
                      if (e.document === doc && reasonName(e.reason) === expected) {
                        clearTimeout(timer);
                        sub.dispose();
                        resolve(reasonName(e.reason));
                      }
                    });
                    const timer = setTimeout(() => {
                      sub.dispose();
                      reject(new Error(`Timed out waiting for ${expected}`));
                    }, 5000);
                  });

                  const undoPromise = waitReason('Undo');
                  await vscode.commands.executeCommand('undo');
                  const undoReason = await undoPromise;
                  const afterUndoText = doc.getText();

                  const redoPromise = waitReason('Redo');
                  await vscode.commands.executeCommand('redo');
                  const redoReason = await redoPromise;
                  const afterRedoText = doc.getText();

                  return { undoReason, afterUndoText, redoReason, afterRedoText };
                }),

                vscode.commands.registerCommand('awacode.wb.applyTextEditorEditInCol2WhileCol1Focused', async (filePath, replacement) => {
                  const doc = await resolveDoc(filePath);
                  const col2 = vscode.window.visibleTextEditors.find(ed => ed.document === doc && ed.viewColumn === vscode.ViewColumn.Two);
                  await vscode.commands.executeCommand('workbench.action.focusFirstEditorGroup');
                  const applied = await col2.edit(builder => {
                    builder.replace(new vscode.Range(new vscode.Position(0, 3), new vscode.Position(0, 4)), replacement);
                  });
                  return { applied, afterText: doc.getText() };
                }),

                vscode.commands.registerCommand('awacode.wb.applyMixedUnsupported', async filePath => {
                  const doc = await resolveDoc(filePath);
                  const edit = new vscode.WorkspaceEdit();
                  edit.replace(doc.uri, new vscode.Range(new vscode.Position(0, 0), new vscode.Position(0, 1)), 'Z');
                  edit.createFile(vscode.Uri.file(path.join(path.dirname(filePath), 'should-not-exist.txt')));
                  const applied = await vscode.workspace.applyEdit(edit);
                  return { applied };
                }),

                vscode.commands.registerCommand('awacode.wb.applyNeedsConfirmationMixed', async filePath => {
                  const doc = await resolveDoc(filePath);
                  const edit = new vscode.WorkspaceEdit();
                  edit.replace(doc.uri, new vscode.Range(new vscode.Position(0, 0), new vscode.Position(0, 1)), 'Q');
                  edit.replace(
                    doc.uri,
                    new vscode.Range(new vscode.Position(1, 0), new vscode.Position(1, 4)),
                    'SENSITIVE',
                    { needsConfirmation: true, label: 'Confirm sensitive edit' }
                  );
                  const applied = await vscode.workspace.applyEdit(edit);
                  return { applied };
                }),

                vscode.commands.registerCommand('awacode.wb.saveDoc', async filePath => {
                  const doc = await resolveDoc(filePath);
                  const saved = await doc.save();
                  return { saved, isDirty: doc.isDirty };
                }),

                vscode.commands.registerCommand('awacode.wb.inspectOpenDocsAndEditors', filePath => {
                  const target = vscode.Uri.file(filePath).toString();
                  return {
                    hasDocument: vscode.workspace.textDocuments.some(d => d.uri.toString() === target),
                    visibleEditorCount: vscode.window.visibleTextEditors.filter(ed => ed.document.uri.toString() === target).length,
                  };
                }),

                vscode.commands.registerCommand('awacode.wb.captureActiveEditor', () => {
                  capturedEditor = vscode.window.activeTextEditor ?? null;
                  return { captured: capturedEditor !== null };
                }),

                vscode.commands.registerCommand('awacode.wb.editCapturedEditor', async text => {
                  if (!capturedEditor) return { applied: false, error: 'no captured editor' };
                  try {
                    const applied = await capturedEditor.edit(b => {
                      b.insert(new vscode.Position(0, 0), text);
                    });
                    return { applied };
                  } catch (err) {
                    return { applied: false, error: err instanceof Error ? err.message : String(err) };
                  }
                }),

                vscode.commands.registerCommand('awacode.wb.editAndSelectLine1', async replacement => {
                  const editor = vscode.window.activeTextEditor;
                  if (!editor) return { applied: false };
                  const line0 = editor.document.lineAt(0);
                  const applied = await editor.edit(b => {
                    b.replace(line0.range, replacement);
                  });
                  editor.selection = new vscode.Selection(0, 0, 0, replacement.length);
                  return { applied };
                }),

                vscode.commands.registerCommand('awacode.wb.readActiveSelection', () => {
                  const editor = vscode.window.activeTextEditor;
                  if (!editor) return { hasEditor: false };
                  const s = editor.selection;
                  return {
                    hasEditor: true,
                    startLine: s.start.line + 1,
                    startColumn: s.start.character + 1,
                    endLine: s.end.line + 1,
                    endColumn: s.end.character + 1,
                  };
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
            var remaining = deadline - DateTime.UtcNow;
            Assert.True(remaining > TimeSpan.Zero, "Timed out draining Workbench UI queue.");
            if (queue.Actions.TryTake(out var action, TimeSpan.FromMilliseconds(50)))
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
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!task.IsCompleted)
        {
            var remaining = deadline - DateTime.UtcNow;
            Assert.True(remaining > TimeSpan.Zero, "Async real-host Workbench operation timed out.");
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

    private void Click(ArcTestHost host, Workbench shell, string label)
    {
        var target = host.FindAll(e => e.GetAttribute("aria-label") == label).LastOrDefault();
        Assert.NotNull(target);
        host.Click(target);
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

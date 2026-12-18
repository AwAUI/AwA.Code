using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using AwA.Arc.Tests;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.LanguageServices;
using AwA.Code.Desktop;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

/// <summary>
/// Workbench-level native extension host: install → trust → eager activation → status bar / command routing → disable,
/// with the real hello-native sample process and no Node host.
/// </summary>
[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class WorkbenchNativeExtensionTests : IDisposable
{
    private const string ExtensionId = "awacode-samples.hello-native";
    private const string StatusEntryId = ExtensionId + ".hello";

    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-wb-native-");
    private readonly IDispatcher? previousDispatcher = Reactive.CurrentThreadDispatcher;
    private readonly TestDispatcher queue = new();

    public WorkbenchNativeExtensionTests()
    {
        Reactive.CurrentThreadDispatcher = queue;
    }

    [Fact]
    public void NativeExtensionActivatesOnStartupRoutesCommandsAndStopsOnDisable()
    {
        var vsix = CreateSampleVsix();
        var workspace = tempRoot.CreateSubdirectory("workspace");

        using var host = new ArcTestHost(1280, 760);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = workspace.FullName,
            ProfileDirectory = Path.Combine(tempRoot.FullName, "profile"),
            DisplayLocaleOverride = "en",
            DisableExtensionHost = false,
            // No Node host bundle: native extensions must not need it.
            ExtensionHostDirectory = Path.Combine(tempRoot.FullName, "no-node-host"),
        });
        host.Mount(shell);
        DrainUi(host, shell);

        try
        {
            var installed = RunAndPump(host, () => shell.InstallVsixAsync(vsix));
            Assert.True(installed.Succeeded, installed.FailureMessage);
            Assert.True(installed.Extension!.HasNativeMainEntry);
            Assert.Empty(shell.RunningNativeExtensions);

            // Trust + enable reconciles the catalog, which starts onStartupFinished native extensions.
            var enabled = RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(ExtensionId));
            Assert.True(enabled.Succeeded, enabled.FailureMessage);
            WaitUntil(host, () => shell.RunningNativeExtensions.Contains(ExtensionId));
            WaitUntil(host, () => shell.ExtensionStatusBarEntries.Any(static e => e.EntryId == StatusEntryId));
            WaitUntil(host, () => shell.ExtensionOutputChannels.Values.Any(static c => c.Label == "Hello Native"));

            var log = string.Join("\n", shell.GetOutputLines(Workbench.ExtensionHostOutputChannel));
            var pidMatch = Regex.Match(log, @"\[native:awacode-samples\.hello-native\] Native extension host started \(generation=#\d+, pid=(\d+)");
            Assert.True(pidMatch.Success, log);
            int pid = int.Parse(pidMatch.Groups[1].Value);

            // Contributed commands are routed to the native host; the Node host never starts.
            var result = RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("helloNative.echo", [7, "seven"]));
            Assert.Equal(7, result.Result.GetProperty("args")[0].GetInt32());
            Assert.Equal("onStartupFinished", result.Result.GetProperty("activationReason").GetString());
            Assert.False(shell.IsExtensionHostRunning);

            // Disabling stops the process and removes everything it contributed.
            var disabled = RunAndPump(host, () => shell.DisableExtensionAsync(ExtensionId));
            Assert.True(disabled.Succeeded, disabled.FailureMessage);
            WaitUntil(host, () => shell.RunningNativeExtensions.Count == 0);
            WaitUntil(host, () => shell.ExtensionStatusBarEntries.All(static e => e.EntryId != StatusEntryId));
            NativeExtensionHostTests.AssertProcessExited(pid);
        }
        finally
        {
            RunAndPump(host, async () => { await shell.BeginTeardownAsync(); return true; });
        }

        Assert.Empty(shell.RunningNativeExtensions);
    }

    [Fact]
    public void WindowTeardownStopsRunningNativeHostProcess()
    {
        var vsix = CreateSampleVsix();
        var workspace = tempRoot.CreateSubdirectory("workspace-teardown");

        using var host = new ArcTestHost(1280, 760);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = workspace.FullName,
            ProfileDirectory = Path.Combine(tempRoot.FullName, "profile-teardown"),
            DisplayLocaleOverride = "en",
            DisableExtensionHost = false,
            ExtensionHostDirectory = Path.Combine(tempRoot.FullName, "no-node-host"),
        });
        host.Mount(shell);
        DrainUi(host, shell);

        int pid;
        try
        {
            Assert.True(RunAndPump(host, () => shell.InstallVsixAsync(vsix)).Succeeded);
            Assert.True(RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(ExtensionId)).Succeeded);
            WaitUntil(host, () => shell.RunningNativeExtensions.Contains(ExtensionId));
            var log = string.Join("\n", shell.GetOutputLines(Workbench.ExtensionHostOutputChannel));
            pid = int.Parse(Regex.Match(log, @"Native extension host started \(generation=#\d+, pid=(\d+)").Groups[1].Value);
        }
        finally
        {
            RunAndPump(host, async () => { await shell.BeginTeardownAsync(); return true; });
        }

        NativeExtensionHostTests.AssertProcessExited(pid);
    }

    [Fact]
    public void TrustDialogDisclosesNativeExecutablePlatformAndSize()
    {
        var vsix = CreateSampleVsix();
        var workspace = tempRoot.CreateSubdirectory("workspace-trust-dialog");

        using var host = new ArcTestHost(1280, 760);
        var shell = CreateShell(workspace, "profile-trust-dialog");
        host.Mount(shell);
        DrainUi(host, shell);
        try
        {
            var installed = RunAndPump(host, () => shell.InstallVsixAsync(vsix));
            Assert.True(installed.Succeeded, installed.FailureMessage);
            var ext = installed.Extension!;

            shell.RequestEnableInstalledExtensionOnUi(ext);
            DrainUi(host, shell);

            var warning = Assert.Single(host.FindAll(static e => e.HasClass("wb-ext-trust-native")));
            Assert.Contains("native executable", TextOf(warning), StringComparison.Ordinal);
            var details = TextOf(Assert.Single(host.FindAll(static e => e.HasClass("wb-ext-trust-box"))));
            Assert.Contains("Native executable: " + ext.ResolvedNativeEntryPath, details, StringComparison.Ordinal);
            Assert.Contains("Target platform: " + ext.Manifest.TargetPlatform, details, StringComparison.Ordinal);
            Assert.Matches(@"Size: \d+(\.\d+)? (B|KB|MB)", details);
            Assert.DoesNotContain("declarative", details, StringComparison.Ordinal);
            Assert.Empty(shell.RunningNativeExtensions);
        }
        finally
        {
            RunAndPump(host, async () => { await shell.BeginTeardownAsync(); return true; });
        }
    }

    private static string TextOf(Element root)
    {
        var sb = new System.Text.StringBuilder();
        Walk(root);
        return sb.ToString();

        void Walk(Element el)
        {
            if (el is TextElement t && !string.IsNullOrEmpty(t.Content))
                sb.Append(t.Content);
            foreach (var child in el.Children)
                Walk(child);
        }
    }

    [Fact]
    public void TamperedNativeExecutableIsRefusedUntilTrustedAgain()
    {
        var vsix = CreateSampleVsix();
        var workspace = tempRoot.CreateSubdirectory("workspace-tamper");
        string nativeEntry;

        // First window: install + trust pins the executable digest, and the host starts normally.
        using (var host = new ArcTestHost(1280, 760))
        {
            var shell = CreateShell(workspace, "profile-tamper");
            host.Mount(shell);
            DrainUi(host, shell);
            try
            {
                var installed = RunAndPump(host, () => shell.InstallVsixAsync(vsix));
                Assert.True(installed.Succeeded, installed.FailureMessage);
                nativeEntry = installed.Extension!.ResolvedNativeEntryPath!;
                Assert.True(RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(ExtensionId)).Succeeded);
                WaitUntil(host, () => shell.RunningNativeExtensions.Contains(ExtensionId));
            }
            finally
            {
                RunAndPump(host, async () => { await shell.BeginTeardownAsync(); return true; });
            }
        }

        // Something rewrites the installed binary while the app is closed.
        using (var stream = new FileStream(nativeEntry, FileMode.Append, FileAccess.Write))
            stream.Write("tampered"u8);

        // Second window: the still-trusted, still-enabled extension must not be launched.
        using (var host = new ArcTestHost(1280, 760))
        {
            var shell = CreateShell(workspace, "profile-tamper");
            host.Mount(shell);
            DrainUi(host, shell);
            try
            {
                WaitUntil(host, () => shell.GetOutputLines(Workbench.ExtensionHostOutputChannel)
                    .Any(static line => line.Contains("no longer matches the one you trusted", StringComparison.Ordinal)));
                Assert.Empty(shell.RunningNativeExtensions);
                var log = string.Join("\n", shell.GetOutputLines(Workbench.ExtensionHostOutputChannel));
                Assert.DoesNotContain("Native extension host started", log, StringComparison.Ordinal);

                // Trusting again re-pins the new digest and clears the refusal.
                Assert.True(RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(ExtensionId)).Succeeded);
                WaitUntil(host, () => shell.RunningNativeExtensions.Contains(ExtensionId));
            }
            finally
            {
                RunAndPump(host, async () => { await shell.BeginTeardownAsync(); return true; });
            }
            Assert.Empty(shell.RunningNativeExtensions);
        }
    }

    [Fact]
    public void NativeHostsDisabledSettingKeepsDualEntryExtensionInNodeHost()
    {
        var vsix = CreateSampleVsix(withNodeMain: true);
        var workspace = tempRoot.CreateSubdirectory("workspace-dual");
        var settingsDir = tempRoot.CreateSubdirectory("profile-dual");
        File.WriteAllText(Path.Combine(settingsDir.FullName, "settings.json"), "{ \"extensions.native.enabled\": false }");

        using var host = new ArcTestHost(1280, 760);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = workspace.FullName,
            ProfileDirectory = settingsDir.FullName,
            DisplayLocaleOverride = "en",
            DisableExtensionHost = false,
            ExtensionHostDirectory = Path.Combine(tempRoot.FullName, "no-node-host"),
        });
        host.Mount(shell);
        DrainUi(host, shell);

        try
        {
            var installed = RunAndPump(host, () => shell.InstallVsixAsync(vsix));
            Assert.True(installed.Succeeded, installed.FailureMessage);
            Assert.True(installed.Extension!.HasNodeMainEntry);
            var enabled = RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(ExtensionId));
            Assert.True(enabled.Succeeded, enabled.FailureMessage);

            // With native hosts disabled the dual-entry extension belongs to the Node host, so nothing native starts
            // and executing its command goes to the (missing) Node host bundle instead.
            DrainUi(host, shell);
            Assert.Empty(shell.RunningNativeExtensions);
            Assert.ThrowsAny<Exception>(() => RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("helloNative.echo")));
            Assert.Empty(shell.RunningNativeExtensions);
        }
        finally
        {
            RunAndPump(host, async () => { await shell.BeginTeardownAsync(); return true; });
        }
    }

    [Fact]
    public void SelectorHostMirrorsOnlyItsLanguagesAndAppliesEditorEdits()
    {
        var vsix = CreateSampleVsix();
        var workspace = tempRoot.CreateSubdirectory("workspace-docs");
        var readme = Path.Combine(workspace.FullName, "README.md");
        var notes = Path.Combine(workspace.FullName, "notes.txt");
        File.WriteAllText(readme, "# Title\nbody\n");
        File.WriteAllText(notes, "plain\n");

        using var host = new ArcTestHost(1280, 760);
        var shell = CreateShell(workspace, "profile-docs");
        host.Mount(shell);
        DrainUi(host, shell);

        try
        {
            Assert.True(RunAndPump(host, () => shell.InstallVsixAsync(vsix)).Succeeded);
            Assert.True(RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(ExtensionId)).Succeeded);
            WaitUntil(host, () => shell.RunningNativeExtensions.Contains(ExtensionId));

            // A plaintext editor is not mirrored to a selector host that only declares onLanguage:markdown.
            OpenFile(host, shell, notes);
            var none = Describe(host, shell);
            Assert.Equal(JsonValueKind.Null, none.GetProperty("uri").ValueKind);
            Assert.Equal(0, none.GetProperty("documents").GetArrayLength());

            var readmeTab = OpenFile(host, shell, readme);
            var described = Describe(host, shell);
            Assert.EndsWith("/README.md", described.GetProperty("uri").GetString(), StringComparison.Ordinal);
            Assert.Equal("markdown", described.GetProperty("languageId").GetString());
            Assert.Equal("# Title", described.GetProperty("firstLine").GetString());
            Assert.Equal(1, described.GetProperty("documents").GetArrayLength());
            int version = described.GetProperty("version").GetInt32();

            // TextEditor.EditAsync round-trips through applyTextEditorEdits and the change is mirrored back.
            var inserted = RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("helloNative.insertHeader"));
            Assert.True(inserted.Result.GetBoolean());
            Assert.StartsWith("<!-- Hello from native C# -->\n# Title", readmeTab.Session.Document.CaptureSnapshot().Text, StringComparison.Ordinal);
            var edited = Describe(host, shell);
            Assert.Equal("<!-- Hello from native C# -->", edited.GetProperty("firstLine").GetString());
            Assert.True(edited.GetProperty("version").GetInt32() > version);

            // Documents the extension opens itself are mirrored regardless of language.
            var opened = RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("helloNative.openFile", [notes]));
            Assert.Equal("plaintext", opened.Result.GetProperty("languageId").GetString());
            Assert.False(string.IsNullOrEmpty(opened.Result.GetProperty("editorId").GetString()));
            var afterOpen = Describe(host, shell);
            Assert.EndsWith("/notes.txt", afterOpen.GetProperty("uri").GetString(), StringComparison.Ordinal);
            Assert.Equal(2, afterOpen.GetProperty("documents").GetArrayLength());
        }
        finally
        {
            RunAndPump(host, async () => { await shell.BeginTeardownAsync(); return true; });
        }
    }

    [Fact]
    public void NativeCodeLensHoverAndDiagnosticsReachTheWorkbenchAndClearOnDisable()
    {
        var vsix = CreateSampleVsix();
        var workspace = tempRoot.CreateSubdirectory("workspace-lang-features");
        var readme = Path.Combine(workspace.FullName, "README.md");
        File.WriteAllText(readme, "# Title\none two three\nTODO fix\n## Next\n");

        using var host = new ArcTestHost(1280, 760);
        var shell = CreateShell(workspace, "profile-lang-features");
        host.Mount(shell);
        DrainUi(host, shell);

        try
        {
            Assert.True(RunAndPump(host, () => shell.InstallVsixAsync(vsix)).Succeeded);
            Assert.True(RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(ExtensionId)).Succeeded);
            WaitUntil(host, () => shell.RunningNativeExtensions.Contains(ExtensionId));
            var tab = OpenFile(host, shell, readme);
            var uri = tab.Session.CanonicalUri;

            // Diagnostics published by a DiagnosticCollection land in the Problems store.
            WaitUntil(host, () => shell.DiagnosticStore.GetSnapshot().FlatItems.Any(static i => i.Code == "todo"));
            var todo = shell.DiagnosticStore.GetSnapshot().FlatItems.Single(static i => i.Code == "todo");
            Assert.Equal("TODO left in document", todo.Message);
            Assert.Equal(WorkspaceDiagnosticSeverity.Warning, todo.Severity);
            Assert.Equal((3, 1, 3, 5), (todo.StartLineNumber, todo.StartColumn, todo.EndLineNumber, todo.EndColumn));

            // CodeLens: one per heading; the command routes back to the native host.
            var lenses = RunAndPump(host, () => shell.QueryExtensionCodeLensesAsync(uri, "markdown"));
            Assert.Equal(2, lenses.Count);
            Assert.Equal(1, lenses[0].Range.StartLineNumber);
            Assert.Equal("$(zap) 5 words", lenses[0].Command!.Title);
            Assert.Equal(4, lenses[1].Range.StartLineNumber);
            var lensCommand = lenses[0].Command!;
            var echoed = RunAndPump(host, () => shell.ExecuteExtensionCommandAsync(lensCommand.Id, lensCommand.Arguments?.ToArray()));
            Assert.Equal("Title", echoed.Result.GetProperty("args")[0].GetString());

            var hover = RunAndPump(host, () => shell.QueryExtensionHoverAndDecorationHoverAsync(uri, "markdown", 4, 2));
            Assert.NotNull(hover);
            Assert.Contains("heading level 2", hover.Markdown, StringComparison.Ordinal);

            // An edit is mirrored to the host, which re-lints: the TODO diagnostic moves down one line.
            Assert.True(RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("helloNative.insertHeader")).Result.GetBoolean());
            WaitUntil(host, () => shell.DiagnosticStore.GetSnapshot().FlatItems.Any(static i => i.Code == "todo" && i.StartLineNumber == 4));

            // Disabling stops the host and removes its diagnostics and providers.
            Assert.True(RunAndPump(host, () => shell.DisableExtensionAsync(ExtensionId)).Succeeded);
            WaitUntil(host, () => shell.RunningNativeExtensions.Count == 0);
            WaitUntil(host, () => !shell.DiagnosticStore.GetSnapshot().FlatItems.Any(static i => i.Code == "todo"));
            Assert.Empty(RunAndPump(host, () => shell.QueryExtensionCodeLensesAsync(uri, "markdown")));
        }
        finally
        {
            RunAndPump(host, async () => { await shell.BeginTeardownAsync(); return true; });
        }
    }

    [Fact]
    public void NativeTreeViewActivatesOnViewServesChildrenAndRefreshes()
    {
        const string ViewId = "helloNative.colors";
        var vsix = CreateSampleVsix(activationEvents: "[\"onView:helloNative.colors\"]");
        var workspace = tempRoot.CreateSubdirectory("workspace-tree");

        using var host = new ArcTestHost(1280, 760);
        var shell = CreateShell(workspace, "profile-tree");
        host.Mount(shell);
        DrainUi(host, shell);

        try
        {
            Assert.True(RunAndPump(host, () => shell.InstallVsixAsync(vsix)).Succeeded);
            Assert.True(RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(ExtensionId)).Succeeded);

            // The Explorer primes onView trees: the first children query starts and activates the native host.
            var roots = RunAndPump(host, () => shell.GetExtensionTreeViewChildrenAsync(ViewId, null, CancellationToken.None));
            WaitUntil(host, () => shell.RunningNativeExtensions.Contains(ExtensionId));
            Assert.Equal(["Red", "Green", "Blue", "Purple"], roots.Select(static r => r.Label));
            Assert.All(roots, static r => Assert.Equal(1, r.CollapsibleState));
            Assert.Equal("symbol-color", roots[0].IconId);
            Assert.Equal("color", roots[0].ContextValue);
            var echo = RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("helloNative.echo"));
            Assert.Equal("onView:helloNative.colors", echo.Result.GetProperty("activationReason").GetString());

            var registration = Assert.Single(shell.RegisteredExtensionTreeViews, static r => r.TreeViewId == ViewId);
            Assert.True(registration.ShowCollapseAll);
            Assert.Equal("4 colors", registration.Description);

            var shades = RunAndPump(host, () => shell.GetExtensionTreeViewChildrenAsync(ViewId, roots[2].Handle, CancellationToken.None));
            Assert.Equal(["Light Blue", "Dark Blue"], shades.Select(static s => s.Label));
            Assert.All(shades, s => Assert.Equal(roots[2].Handle, s.ParentHandle));
            Assert.Equal("helloNative.echo", shades[1].CommandId);
            object?[] clickArgs = [.. JsonDocument.Parse(shades[1].CommandArgumentsJson!).RootElement.EnumerateArray().Select(static e => (object?)e.GetString())];
            var clicked = RunAndPump(host, () => shell.ExecuteExtensionCommandAsync(shades[1].CommandId!, clickArgs));
            Assert.Equal("Dark Blue", clicked.Result.GetProperty("args")[0].GetString());

            // TreeView.Refresh bumps the view version so the Explorer re-queries it.
            long before = shell.ExtensionTreeViewVersionsState.Peek().GetValueOrDefault(ViewId);
            RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("helloNative.refreshColors"));
            WaitUntil(host, () => shell.ExtensionTreeViewVersionsState.Peek().GetValueOrDefault(ViewId) > before);

            Assert.True(RunAndPump(host, () => shell.DisableExtensionAsync(ExtensionId)).Succeeded);
            WaitUntil(host, () => shell.RunningNativeExtensions.Count == 0);
            WaitUntil(host, () => shell.RegisteredExtensionTreeViews.All(static r => r.TreeViewId != ViewId));
        }
        finally
        {
            RunAndPump(host, async () => { await shell.BeginTeardownAsync(); return true; });
        }
    }

    [Fact]
    public void NativeCreateQuickPickUpdatesItemsWhileTypingAndReturnsAcceptedItem()
    {
        var vsix = CreateSampleVsix();
        var workspace = tempRoot.CreateSubdirectory("workspace-quickpick");

        using var host = new ArcTestHost(1280, 760);
        var shell = CreateShell(workspace, "profile-quickpick");
        host.Mount(shell);
        DrainUi(host, shell);

        try
        {
            Assert.True(RunAndPump(host, () => shell.InstallVsixAsync(vsix)).Succeeded);
            Assert.True(RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(ExtensionId)).Succeeded);
            WaitUntil(host, () => shell.RunningNativeExtensions.Contains(ExtensionId));

            var search = Task.Run(() => shell.ExecuteExtensionCommandAsync("helloNative.searchColors"));
            WaitUntil(host, () => shell.IsQuickPickOpen && host.FindAllBySlot("quickpick-item").Count == 8);
            Assert.Equal("Hello Native: search colors", shell.ActiveQuickPickTitle);
            Assert.Equal("imperative", host.FindBySlot("quickpick")!.GetAttribute("data-quickinput-mode"));

            // Each keystroke reaches the extension, which recomputes Items asynchronously (busy meanwhile).
            var input = host.FindBySlot("quickpick-input")!;
            input.Focus();
            host.Frame();
            host.TypeText("dark b");
            WaitUntil(host, () => !shell.IsQuickInputBusy && host.FindAllBySlot("quickpick-item").Count == 1);

            host.KeyDown(host.Focused, PhysicalKey.Enter);
            WaitUntil(host, () => search.IsCompleted);
            Assert.Equal("Dark Blue", Completed(search).Result.GetString());
            WaitUntil(host, () => !shell.IsQuickPickOpen && shell.ImperativeQuickPickCount == 0);
        }
        finally
        {
            RunAndPump(host, async () => { await shell.BeginTeardownAsync(); return true; });
        }
    }

    [Fact]
    public void NativeDebugTypesTerminalsAndGlobalStateWorkAcrossHostRestart()
    {
        var vsix = CreateSampleVsix();
        var workspace = tempRoot.CreateSubdirectory("workspace-ttd");

        using var host = new ArcTestHost(1280, 760);
        var shell = CreateShell(workspace, "profile-ttd");
        host.Mount(shell);
        DrainUi(host, shell);

        try
        {
            Assert.True(RunAndPump(host, () => shell.InstallVsixAsync(vsix)).Succeeded);
            Assert.True(RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(ExtensionId)).Succeeded);
            WaitUntil(host, () => shell.RunningNativeExtensions.Contains(ExtensionId));

            // DebugConfigurationProvider registration advertises the type to the workbench.
            WaitUntil(host, () => shell.RegisteredExtensionDebugTypes.Contains("hello-native"));

            Assert.Equal(1, RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("helloNative.countRuns")).Result.GetInt32());
            Assert.Equal(2, RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("helloNative.countRuns")).Result.GetInt32());

            // window.createTerminal opens a real workbench terminal; Dispose closes it.
            RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("helloNative.openTerminal"));
            WaitUntil(host, () => shell.GetTerminalInstancesSnapshot().Any(static t => t.BaseTitle == "Hello Native"));
            RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("helloNative.closeTerminal"));
            WaitUntil(host, () => shell.GetTerminalInstancesSnapshot().All(static t => t.BaseTitle != "Hello Native"));

            // Stopping the host withdraws its debug types; globalState survives the restart.
            Assert.True(RunAndPump(host, () => shell.DisableExtensionAsync(ExtensionId)).Succeeded);
            WaitUntil(host, () => shell.RunningNativeExtensions.Count == 0);
            WaitUntil(host, () => !shell.RegisteredExtensionDebugTypes.Contains("hello-native"));
            Assert.True(RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(ExtensionId)).Succeeded);
            WaitUntil(host, () => shell.RunningNativeExtensions.Contains(ExtensionId));
            Assert.Equal(3, RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("helloNative.countRuns")).Result.GetInt32());
        }
        finally
        {
            RunAndPump(host, async () => { await shell.BeginTeardownAsync(); return true; });
        }
    }

    [Fact]
    public void NativeExtensionRegistersDeclaredLanguageServerWithBuiltInLspClient()
    {
        const string ServerId = ExtensionId + "/hello-lsp";
        var vsix = CreateSampleVsix();
        var workspace = tempRoot.CreateSubdirectory("workspace-lsp");
        var readme = Path.Combine(workspace.FullName, "README.md");
        File.WriteAllText(readme, "# Served\n");
        // Any existing absolute executable outside the workspace passes validation; the transport below never runs it.
        string command = Environment.ProcessPath!;

        using var host = new ArcTestHost(1280, 760);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = workspace.FullName,
            ProfileDirectory = Path.Combine(tempRoot.FullName, "profile-lsp"),
            DisplayLocaleOverride = "en",
            DisableExtensionHost = false,
            IsWorkspaceTrusted = true,
            ExtensionHostDirectory = Path.Combine(tempRoot.FullName, "no-node-host"),
        });
        var transport = new RecordingLspTransport();
        shell.ConfigureLanguageServicesForTesting(transport);
        host.Mount(shell);
        DrainUi(host, shell);

        JsonElement Register(params object[] args) =>
            RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("helloNative.registerLanguageServer", args)).Result;
        bool Listed() => shell.GetLanguageServerStatuses().Any(static s => s.ServerId == ServerId);

        try
        {
            Assert.True(RunAndPump(host, () => shell.InstallVsixAsync(vsix)).Succeeded);
            Assert.True(RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(ExtensionId)).Succeeded);
            WaitUntil(host, () => shell.RunningNativeExtensions.Contains(ExtensionId));

            // Only ids declared in contributes.awacode.languageServers, and only validated absolute commands.
            var undeclared = Register("other-lsp", command);
            Assert.False(undeclared.GetProperty("registered").GetBoolean());
            Assert.Contains("not declared", undeclared.GetProperty("error").GetString(), StringComparison.Ordinal);
            var relative = Register("hello-lsp", "dotnet");
            Assert.False(relative.GetProperty("registered").GetBoolean());
            Assert.Contains("rejected", relative.GetProperty("error").GetString(), StringComparison.Ordinal);
            DrainUi(host, shell);
            Assert.False(Listed());

            var accepted = Register("hello-lsp", command, "--stdio");
            Assert.True(accepted.GetProperty("registered").GetBoolean(), accepted.ToString());
            WaitUntil(host, Listed);
            Assert.Contains("markdown", shell.GetLanguageServerStatuses().Single(static s => s.ServerId == ServerId).Languages);

            // Opening a markdown document starts the server through AwA.Code's own LSP client.
            OpenFile(host, shell, readme);
            WaitUntil(host, () => transport.Started.Any(static d => d.Id == ServerId));
            var started = transport.Started.First(static d => d.Id == ServerId);
            Assert.Equal(command, started.Command);
            Assert.Equal(["--stdio"], started.Args);

            // Unregistering (disposing the SDK handle) withdraws the server.
            RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("helloNative.unregisterLanguageServer"));
            WaitUntil(host, () => !Listed());

            // Stopping the extension drops every server it registered.
            Assert.True(Register("hello-lsp", command).GetProperty("registered").GetBoolean());
            WaitUntil(host, Listed);
            Assert.True(RunAndPump(host, () => shell.DisableExtensionAsync(ExtensionId)).Succeeded);
            WaitUntil(host, () => shell.RunningNativeExtensions.Count == 0);
            WaitUntil(host, () => !Listed());
        }
        finally
        {
            RunAndPump(host, async () => { await shell.BeginTeardownAsync(); return true; });
        }
    }

    [Fact]
    public void DocumentWhoseLanguageChangesAfterOpenBindsToTheNewLanguagesServer()
    {
        const string ServerId = ExtensionId + "/hello-lsp";
        var vsix = CreateSampleVsix();
        var workspace = tempRoot.CreateSubdirectory("workspace-relang");
        var notes = Path.Combine(workspace.FullName, "notes.txt");
        File.WriteAllText(notes, "# Notes\n");
        // The session opens as plaintext; the association turns it into markdown afterwards.
        var profile = Directory.CreateDirectory(Path.Combine(tempRoot.FullName, "profile-relang"));
        File.WriteAllText(Path.Combine(profile.FullName, "settings.json"), """{ "files.associations": { "*.txt": "markdown" } }""");

        using var host = new ArcTestHost(1280, 760);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = workspace.FullName,
            ProfileDirectory = profile.FullName,
            DisplayLocaleOverride = "en",
            DisableExtensionHost = false,
            IsWorkspaceTrusted = true,
            ExtensionHostDirectory = Path.Combine(tempRoot.FullName, "no-node-host"),
        });
        var transport = new RecordingLspTransport();
        shell.ConfigureLanguageServicesForTesting(transport);
        host.Mount(shell);
        DrainUi(host, shell);

        try
        {
            Assert.True(RunAndPump(host, () => shell.InstallVsixAsync(vsix)).Succeeded);
            Assert.True(RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(ExtensionId)).Succeeded);
            WaitUntil(host, () => shell.RunningNativeExtensions.Contains(ExtensionId));
            var registered = RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("helloNative.registerLanguageServer", ["hello-lsp", Environment.ProcessPath!])).Result;
            Assert.True(registered.GetProperty("registered").GetBoolean(), registered.ToString());
            WaitUntil(host, () => shell.GetLanguageServerStatuses().Any(static s => s.ServerId == ServerId));

            var tab = OpenFile(host, shell, notes);
            WaitUntil(host, () => tab.Language == "markdown");
            WaitUntil(host, () => transport.Started.Any(static d => d.Id == ServerId));
        }
        finally
        {
            RunAndPump(host, async () => { await shell.BeginTeardownAsync(); return true; });
        }
    }

    /// <summary>
    /// The official AwAUI Studio platform VSIX (awacode.awaui, NativeAOT host + bundled awaui-lsp): opening a .awaui
    /// file activates it, it registers its bundled language server, and AwA.Code's own LSP client starts and
    /// initializes the real awaui-lsp. Build it with <c>node tools/stage-awaui-lsp.mjs &amp;&amp; npm run pack:native</c> in AwA.Extensions.
    /// </summary>
    [AwaUiStudioVsixFact]
    public void AwaUiStudioPlatformVsixRunsTheBundledAwaUiLanguageServer()
    {
        const string StudioId = "awacode.awaui";
        const string ServerId = StudioId + "/awaui";
        var workspace = tempRoot.CreateSubdirectory("workspace-awaui");
        var pages = Directory.CreateDirectory(Path.Combine(workspace.FullName, "App", "Pages"));
        File.WriteAllText(Path.Combine(workspace.FullName, "App", "App.csproj"),
            """<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="AwAUI" Version="0.2.26" /></ItemGroup></Project>""");
        var page = Path.Combine(pages.FullName, "Home.awaui");
        File.WriteAllText(page, "@using AwAUI.Themes.Fluent\n<div class=\"p-4\">\n    <text>Hello</text>\n    <Button>Click</Button>\n</div>\n@code {\n    int _count = 0;\n}\n");

        // AwA.Code recognizes .awaui as its built-in awaui language, so opening Home.awaui starts awaui-lsp with no manual configuration.
        var profile = Directory.CreateDirectory(Path.Combine(tempRoot.FullName, "profile-awaui"));

        using var host = new ArcTestHost(1280, 760);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = workspace.FullName,
            ProfileDirectory = profile.FullName,
            DisplayLocaleOverride = "en",
            DisableExtensionHost = false,
            IsWorkspaceTrusted = true,
            ExtensionHostDirectory = Path.Combine(tempRoot.FullName, "no-node-host"),
        });
        host.Mount(shell);
        DrainUi(host, shell);

        try
        {
            var installed = RunAndPump(host, () => shell.InstallVsixAsync(FindAwaUiStudioVsix()!));
            Assert.True(installed.Succeeded, installed.FailureMessage);
            Assert.True(installed.Extension!.HasNativeMainEntry);
            Assert.True(RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(StudioId)).Succeeded);

            // workspaceContains:**/*.awaui activates the native host, which registers its bundled server.
            WaitUntil(host, () => shell.RunningNativeExtensions.Contains(StudioId));
            WaitUntil(host, () => shell.ExtensionStatusBarEntries.Any(static e => e.ExtensionId == StudioId && e.Text.Contains("AwAUI", StringComparison.Ordinal)));
            WaitUntil(host, () => shell.GetLanguageServerStatuses().Any(static s => s.ServerId == ServerId));

            // Opening markup starts the real awaui-lsp through AwA.Code's LSP client.
            var tab = OpenFile(host, shell, page);
            Assert.Equal("awaui", tab.Language);
            WaitUntil(host, () => shell.GetLanguageServerStatuses().Any(static s =>
                s.ServerId == ServerId && s.State == LanguageServerSessionState.Ready && s.SupportsCompletion && s.SupportsHover));
            var log = string.Join("\n", shell.GetOutputLines(Workbench.ExtensionHostOutputChannel));
            Assert.Contains("[native:awacode.awaui] Registered language server 'awaui' for awaui.", log, StringComparison.Ordinal);

            // Semantic syntax highlighting tokens arrive from awaui-lsp into the mounted CodeEditor.
            WaitUntil(host, () =>
            {
                host.AdvanceClock(100);
                return shell.ActiveEditor is { HasSemanticTokens: true };
            });
            Assert.True(shell.ActiveEditor!.HasSemanticTokens);

            // Live Preview command creates an interactive Webview panel tab via Protocol v2 and renders cleanly.
            RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("awaui.preview.open", [page]));
            WaitUntil(host, () => shell.OpenWebviewsForTests.Any(static w => w.ViewType == "awaui.livePreview"));
            var previewView = shell.OpenWebviewsForTests.Single(static w => w.ViewType == "awaui.livePreview");
            Assert.Contains("Home.awaui", previewView.Title.Peek(), StringComparison.Ordinal);

            // Disabling the extension closes its native webview tab and withdraws the language server it registered.
            Assert.True(RunAndPump(host, () => shell.DisableExtensionAsync(StudioId)).Succeeded);
            WaitUntil(host, () => shell.RunningNativeExtensions.Count == 0);
            WaitUntil(host, () => shell.OpenWebviewsForTests.Count == 0);
            WaitUntil(host, () => shell.GetLanguageServerStatuses().All(static s => s.ServerId != ServerId));
        }
        finally
        {
            RunAndPump(host, async () => { await shell.BeginTeardownAsync(); return true; });
        }
    }

    /// <summary>Skips when no awacode.awaui platform VSIX was built (set AWACODE_REQUIRE_AWAUI_STUDIO=1 to require it).</summary>
    private sealed class AwaUiStudioVsixFactAttribute : FactAttribute
    {
        public AwaUiStudioVsixFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("AWACODE_REQUIRE_AWAUI_STUDIO") != "1" && FindAwaUiStudioVsix() is null)
                Skip = $"No awacode.awaui-*-{ExtensionTargetPlatform.Current()}.vsix in ../AwA.Extensions/artifacts (run `node tools/stage-awaui-lsp.mjs && npm run pack:native` there).";
        }
    }

    private static string? FindAwaUiStudioVsix()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AwA.Code.slnx")))
            dir = dir.Parent;
        var artifacts = dir?.Parent is { } parent ? Path.Combine(parent.FullName, "AwA.Extensions", "artifacts") : null;
        if (artifacts is null || !Directory.Exists(artifacts))
            return null;
        return Directory.EnumerateFiles(artifacts, $"awacode.awaui-*-{ExtensionTargetPlatform.Current()}.vsix")
            .OrderByDescending(static p => File.GetLastWriteTimeUtc(p))
            .FirstOrDefault();
    }

    /// <summary>Records which servers the LSP client tried to start; the start itself fails, so no process is spawned.</summary>
    private sealed class RecordingLspTransport : ILanguageServerTransport
    {
        private readonly ConcurrentQueue<LanguageServerDefinition> started = new();

        public IReadOnlyCollection<LanguageServerDefinition> Started => started;

        public Task<LanguageServerTransportConnection> StartAsync(LanguageServerDefinition definition, string workingDirectory, CancellationToken cancellation = default)
        {
            started.Enqueue(definition);
            return Task.FromException<LanguageServerTransportConnection>(new IOException("Test transport does not start servers."));
        }
    }

    [Fact]
    public void OnLanguageActivationStartsNativeHostWhenMatchingFileOpens()
    {
        var vsix = CreateSampleVsix(activationEvents: "[\"onLanguage:markdown\"]");
        var workspace = tempRoot.CreateSubdirectory("workspace-lang");
        var readme = Path.Combine(workspace.FullName, "README.md");
        File.WriteAllText(readme, "# Lazy\n");

        using var host = new ArcTestHost(1280, 760);
        var shell = CreateShell(workspace, "profile-lang");
        host.Mount(shell);
        DrainUi(host, shell);

        try
        {
            Assert.True(RunAndPump(host, () => shell.InstallVsixAsync(vsix)).Succeeded);
            Assert.True(RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(ExtensionId)).Succeeded);
            DrainUi(host, shell);
            Assert.Empty(shell.RunningNativeExtensions);

            OpenFile(host, shell, readme);
            WaitUntil(host, () => shell.RunningNativeExtensions.Contains(ExtensionId));
            WaitUntil(host, () => shell.ExtensionStatusBarEntries.Any(static e => e.EntryId == StatusEntryId));

            var echo = RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("helloNative.echo"));
            Assert.Equal("onLanguage:markdown", echo.Result.GetProperty("activationReason").GetString());
            // The document that triggered activation was mirrored before activate() ran.
            var described = Describe(host, shell);
            Assert.EndsWith("/README.md", described.GetProperty("uri").GetString(), StringComparison.Ordinal);
        }
        finally
        {
            RunAndPump(host, async () => { await shell.BeginTeardownAsync(); return true; });
        }
    }

    [Fact]
    public void WorkspaceContainsActivationStartsNativeHostForMatchingWorkspace()
    {
        var vsix = CreateSampleVsix(activationEvents: "[\"workspaceContains:**/*.awa-marker\"]");
        var workspace = tempRoot.CreateSubdirectory("workspace-contains");
        var nested = workspace.CreateSubdirectory("src").CreateSubdirectory("deep");
        File.WriteAllText(Path.Combine(nested.FullName, "project.awa-marker"), "");

        using var host = new ArcTestHost(1280, 760);
        var shell = CreateShell(workspace, "profile-contains");
        host.Mount(shell);
        DrainUi(host, shell);

        try
        {
            Assert.True(RunAndPump(host, () => shell.InstallVsixAsync(vsix)).Succeeded);
            Assert.True(RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(ExtensionId)).Succeeded);
            WaitUntil(host, () => shell.RunningNativeExtensions.Contains(ExtensionId));

            var echo = RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("helloNative.echo"));
            Assert.Equal("workspaceContains:**/*.awa-marker", echo.Result.GetProperty("activationReason").GetString());
        }
        finally
        {
            RunAndPump(host, async () => { await shell.BeginTeardownAsync(); return true; });
        }
    }

    [Fact]
    public void WorkspaceContainsScannerMatchesLiteralsAndGlobsAndSkipsExcludedFolders()
    {
        var root = tempRoot.CreateSubdirectory("scan");
        File.WriteAllText(Path.Combine(root.FullName, "app.sln"), "");
        Directory.CreateDirectory(Path.Combine(root.FullName, "node_modules", "pkg"));
        File.WriteAllText(Path.Combine(root.FullName, "node_modules", "pkg", "hidden.csproj"), "");

        Assert.Equal("app.sln", WorkspaceContainsScanner.FindFirstMatch(root.FullName, ["missing.txt", "app.sln"]));
        Assert.Equal("**/*.sln", WorkspaceContainsScanner.FindFirstMatch(root.FullName, ["**/*.sln"]));
        Assert.Null(WorkspaceContainsScanner.FindFirstMatch(root.FullName, ["**/*.csproj"]));
        Assert.Null(WorkspaceContainsScanner.FindFirstMatch(root.FullName, ["../outside.txt"]));
        Assert.Equal(
            ["**/*.csproj", "global.json"],
            WorkspaceContainsScanner.GetPatterns(["onStartupFinished", "workspaceContains:**/*.csproj", "workspaceContains:global.json"]));
    }

    private Workbench CreateShell(DirectoryInfo workspace, string profile) => new(new WorkbenchOptions
    {
        InitialPath = workspace.FullName,
        ProfileDirectory = Path.Combine(tempRoot.FullName, profile),
        DisplayLocaleOverride = "en",
        DisableExtensionHost = false,
        ExtensionHostDirectory = Path.Combine(tempRoot.FullName, "no-node-host"),
    });

    /// <summary>Opens <paramref name="path"/> on the UI (test) thread and pumps until the editor is shown.</summary>
    private EditorTab OpenFile(ArcTestHost host, Workbench shell, string path)
    {
        var open = shell.OpenFileWithLifecycleAsync(new Uri(path), viewColumn: null, preserveFocus: false, selection: null, openAsPreview: false, CancellationToken.None);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (!open.IsCompleted && DateTime.UtcNow < deadline)
        {
            if (queue.Actions.TryTake(out var action, TimeSpan.FromMilliseconds(20)))
                action();
            host.Frame();
        }
        Assert.True(open.IsCompleted, "Timed out opening " + path);
        var tab = open.GetAwaiter().GetResult();
        Assert.NotNull(tab);
        DrainUi(host, shell);
        return tab;
    }

    /// <summary>Result of a task the caller already waited on with <see cref="WaitUntil"/>.</summary>
    private static T Completed<T>(Task<T> task)
    {
        Assert.True(task.IsCompleted);
        return task.GetAwaiter().GetResult();
    }

    private JsonElement Describe(ArcTestHost host, Workbench shell) =>
        RunAndPump(host, () => shell.ExecuteExtensionCommandAsync("helloNative.describeDocument")).Result;

    private string CreateSampleVsix(bool withNodeMain = false, string? activationEvents = null)
    {
        var sample = NativeExtensionHostTests.LocateSampleBuild();
        var packageJson = File.ReadAllText(Path.Combine(sample.ExtensionDirectory, "package.json"));
        if (withNodeMain)
            packageJson = packageJson.Replace("\"activationEvents\"", "\"main\": \"./extension.cjs\",\n  \"activationEvents\"", StringComparison.Ordinal);
        if (activationEvents is not null)
            packageJson = Regex.Replace(packageJson, @"""activationEvents"":\s*\[[^\]]*\]", $"\"activationEvents\": {activationEvents}");

        var path = Path.Combine(tempRoot.FullName, $"hello-native-{Guid.NewGuid():N}.vsix");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            VsixTestWorkspace.WriteTextEntry(zip, "extension/package.json", packageJson);
            if (withNodeMain)
                VsixTestWorkspace.WriteTextEntry(zip, "extension/extension.cjs", "exports.activate = () => {};\n");

            // Framework-dependent build output (apphost + managed assemblies) stands in for the NativeAOT binary.
            foreach (var file in Directory.EnumerateFiles(sample.OutputDirectory))
            {
                var name = Path.GetFileName(file);
                if (name.EndsWith(".pdb", StringComparison.Ordinal))
                    continue;
                VsixTestWorkspace.WriteBinaryEntry(zip, "extension/dist/" + name, File.ReadAllBytes(file));
            }
        }
        return path;
    }

    private void DrainUi(ArcTestHost host, Workbench shell)
    {
        for (int i = 0; i < 40; i++)
        {
            while (queue.Actions.TryTake(out var action))
            {
                action();
                host.Frame();
            }
            host.Frame();
            if (!shell.IsBusy && !shell.IsExtensionBusy && !host.Root.NeedsFrame)
                break;
            if (queue.Actions.TryTake(out var delayed, TimeSpan.FromMilliseconds(20)))
            {
                delayed();
                host.Frame();
            }
        }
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

    private T RunAndPump<T>(ArcTestHost host, Func<Task<T>> work)
    {
        var task = Task.Run(work);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            if (queue.Actions.TryTake(out var action, TimeSpan.FromMilliseconds(20)))
            {
                action();
                host.Frame();
            }
            else
            {
                host.Frame();
            }
        }
        while (queue.Actions.TryTake(out var action))
        {
            action();
            host.Frame();
        }
        host.Frame();
        Assert.True(task.IsCompleted, "Timed out waiting for async workbench operation.");
        return task.GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        Reactive.CurrentThreadDispatcher = previousDispatcher;
        queue.Actions.Dispose();
        try { tempRoot.Delete(recursive: true); } catch { }
    }

    private sealed class TestDispatcher : IDispatcher
    {
        private readonly int owner = Environment.CurrentManagedThreadId;
        public readonly BlockingCollection<Action> Actions = new();
        public bool CheckAccess() => Environment.CurrentManagedThreadId == owner;
        public void Post(Action action) => Actions.Add(action);
    }
}

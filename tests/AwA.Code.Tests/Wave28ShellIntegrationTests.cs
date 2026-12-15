using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.Git;
using AwA.Code.Core.LanguageServices;
using AwA.Code.Core.Terminal;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class Wave28ShellIntegrationTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-wave28-shell-");
    private readonly IDispatcher? previousDispatcher = Reactive.CurrentThreadDispatcher;
    private readonly TestDispatcher queue = new();

    public Wave28ShellIntegrationTests()
    {
        Reactive.CurrentThreadDispatcher = queue;
    }

    [Fact]
    public void CachedFileVisualStatus_ReturnsDiagnosticsAndGitLettersAndInvalidatesOnUpdate()
    {
        var wsDir = Path.Combine(tempRoot.FullName, "visual-ws");
        var profileDir = Path.Combine(tempRoot.FullName, "visual-profile");
        Directory.CreateDirectory(wsDir);
        Directory.CreateDirectory(profileDir);

        var fileA = Path.Combine(wsDir, "Alpha.cs");
        var fileB = Path.Combine(wsDir, "Beta.cs");
        File.WriteAllText(fileA, "class Alpha {}\n", Utf8NoBom);
        File.WriteAllText(fileB, "class Beta {}\n", Utf8NoBom);

        var fakeGit = new FakeGitStatusService(wsDir);
        fakeGit.CurrentSnapshot = new GitRepositorySnapshot(
            IsGitAvailable: true,
            IsRepository: true,
            RepositoryRoot: wsDir,
            BranchName: "main",
            HeadOid: "abc1234",
            UpstreamBranch: null,
            AheadCount: 0,
            BehindCount: 0,
            StagedChanges: [],
            WorkingTreeChanges:
            [
                new GitFileChange("Alpha.cs", fileA, null, GitFileChangeKind.Modified, ' ', 'M', IsStaged: false),
            ],
            UntrackedFiles:
            [
                new GitFileChange("Beta.cs", fileB, null, GitFileChangeKind.Untracked, '?', '?', IsStaged: false),
            ],
            MergeConflicts: []);

        using var host = new ArcTestHost(1280, 760);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = wsDir,
            ProfileDirectory = profileDir,
            DisableExtensionHost = true,
        });
        shell.ConfigureGitService(fakeGit);
        host.Mount(shell);
        DrainUi(host, shell);

        try
        {
            RunAndPump(host, () => shell.RefreshGitStatusAsync());
            var uriA = new Uri(Path.GetFullPath(fileA));
            shell.DiagnosticStore.Publish(
                "test-linter",
                1,
                uriA,
                1,
                [
                    new WorkspaceDiagnosticEntry(1, 1, 1, 5, WorkspaceDiagnosticSeverity.Error, "err 1", "test"),
                    new WorkspaceDiagnosticEntry(1, 1, 1, 5, WorkspaceDiagnosticSeverity.Warning, "warn 1", "test"),
                ]);
            DrainUi(host, shell);

            var statusA = shell.GetFileVisualStatusOnUi(fileA);
            var statusB = shell.GetFileVisualStatusOnUi(fileB);
            Assert.Equal(1, statusA.ErrorCount);
            Assert.Equal(1, statusA.WarningCount);
            Assert.Equal("M", statusA.GitStatusLetter);
            Assert.Equal(0, statusB.ErrorCount);
            Assert.Equal("U", statusB.GitStatusLetter);

            // Second read hits memoized maps and returns identical values.
            var statusA2 = shell.GetFileVisualStatusOnUi(fileA);
            Assert.Equal(statusA, statusA2);

            // Updating Git snapshot + clearing diagnostics invalidates both caches cleanly.
            fakeGit.CurrentSnapshot = fakeGit.CurrentSnapshot with
            {
                WorkingTreeChanges = [],
                StagedChanges = [new GitFileChange("Alpha.cs", fileA, null, GitFileChangeKind.Modified, 'M', ' ', IsStaged: true)],
            };
            RunAndPump(host, () => shell.RefreshGitStatusAsync());
            shell.DiagnosticStore.ClearProvider("test-linter");
            DrainUi(host, shell);

            var statusA3 = shell.GetFileVisualStatusOnUi(fileA);
            Assert.Equal(0, statusA3.ErrorCount);
            Assert.Equal(0, statusA3.WarningCount);
            Assert.Equal("A", statusA3.GitStatusLetter);
        }
        finally
        {
            DisposeShell(host, shell);
        }
    }

    [Fact]
    public void ChordGuideOverlay_MountsOnPendingChordAndDismissesOnEscape()
    {
        var wsDir = Path.Combine(tempRoot.FullName, "chord-ws");
        var profileDir = Path.Combine(tempRoot.FullName, "chord-profile");
        Directory.CreateDirectory(wsDir);
        Directory.CreateDirectory(profileDir);

        var file = Path.Combine(wsDir, "Program.cs");
        File.WriteAllText(file, "class Program {}\n", Utf8NoBom);

        using var host = new ArcTestHost(1280, 760);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = file,
            ProfileDirectory = profileDir,
            DisableExtensionHost = true,
        });
        host.Mount(shell);
        DrainUi(host, shell);

        try
        {
            // Initially hidden when no chord is pending.
            Assert.Null(FindElementBySlot(host.Root.RootElement, "chord-guide-overlay"));

            // Press Primary+K to start a chord sequence (e.g., Ctrl+K / Cmd+K).
            var primaryMod = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
            var targetEl = host.Root.FocusManager.FocusedElement ?? host.Root.RootElement;
            host.KeyDown(targetEl, PhysicalKey.KeyK, "k", primaryMod);
            DrainUi(host, shell);

            Assert.False(string.IsNullOrEmpty(shell.PendingChordHint));
            var guide = FindElementBySlot(host.Root.RootElement, "chord-guide-overlay");
            Assert.NotNull(guide);
            Assert.True(shell.GetActiveChordContinuationsOnUi().Count > 0);

            // Pressing Escape cancels the chord and hides the guide cleanly.
            host.KeyDown(targetEl, PhysicalKey.Escape, "Escape");
            DrainUi(host, shell);

            Assert.Null(shell.PendingChordHint);
            Assert.Null(FindElementBySlot(host.Root.RootElement, "chord-guide-overlay"));
        }
        finally
        {
            DisposeShell(host, shell);
        }
    }

    [Fact]
    public void VsCodeImportDialogCommand_OpensImportsSettingsAndKeybindingsAndReloadsLiveConfig()
    {
        var wsDir = Path.Combine(tempRoot.FullName, "import-ws");
        var profileDir = Path.Combine(tempRoot.FullName, "import-profile");
        var fakeVsCodeDir = Path.Combine(tempRoot.FullName, "fake-vscode-user");
        Directory.CreateDirectory(wsDir);
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(fakeVsCodeDir);

        File.WriteAllText(
            Path.Combine(fakeVsCodeDir, "settings.json"),
            """
            {
              // VS Code JSONC settings comment
              "editor.fontSize": 17,
              "files.autoSave": "afterDelay",
            }
            """,
            Utf8NoBom);

        File.WriteAllText(
            Path.Combine(fakeVsCodeDir, "keybindings.json"),
            """
            [
              { "key": "ctrl+alt+9", "command": "explorer.filter" }
            ]
            """,
            Utf8NoBom);

        using var host = new ArcTestHost(1280, 760);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = wsDir,
            ProfileDirectory = profileDir,
            DisableExtensionHost = true,
        });
        host.Mount(shell);
        DrainUi(host, shell);

        try
        {
            shell.OpenVsCodeImportDialogOnUi(fakeVsCodeDir);
            WaitUiCondition(host, () =>
                shell.IsVsCodeImportDialogOpenOnUi &&
                !shell.VsCodeImportBusyState.Peek() &&
                shell.VsCodeImportPreviewState.Peek() is not null);

            Assert.NotNull(FindElementBySlot(host.Root.RootElement, "vscode-import-dialog"));
            var preview = shell.VsCodeImportPreviewState.Peek()!;
            Assert.Equal(2, preview.ImportableSettingsCount);
            Assert.Equal(1, preview.ImportableKeybindingsCount);

            var result = RunAndPump(host, () => shell.ExecuteVsCodeImportAsync());
            DrainUi(host, shell);

            Assert.True(result.Succeeded, result.ErrorMessage);
            Assert.Equal(2, result.ImportedSettingsCount);
            Assert.Equal(1, result.ImportedKeybindingsCount);
            Assert.False(shell.IsVsCodeImportDialogOpenOnUi);
            Assert.Null(FindElementBySlot(host.Root.RootElement, "vscode-import-dialog"));
            Assert.Equal(17, shell.ConfigurationSnapshot.Get<int>("editor.fontSize", fallback: 14));
            Assert.Equal("afterDelay", shell.ConfigurationSnapshot.Get<string>("files.autoSave", fallback: "off"));
        }
        finally
        {
            DisposeShell(host, shell);
        }
    }

    [Fact]
    public void Wave28Commands_ExplorerFilter_GutterBreakpoint_AndMenus_AreWiredEndToEnd()
    {
        var wsDir = Path.Combine(tempRoot.FullName, "cmds-ws");
        var profileDir = Path.Combine(tempRoot.FullName, "cmds-profile");
        Directory.CreateDirectory(wsDir);
        Directory.CreateDirectory(profileDir);

        var file = Path.Combine(wsDir, "App.cs");
        File.WriteAllText(file, "class App {\n    void Run() {}\n}\n", Utf8NoBom);
        for (int i = 0; i < 24; i++)
            File.WriteAllText(Path.Combine(wsDir, $"File{i:D2}.cs"), $"class File{i:D2} {{}}\n", Utf8NoBom);

        using var host = new ArcTestHost(1280, 760);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = file,
            ProfileDirectory = profileDir,
            DisableExtensionHost = true,
        });
        host.Mount(shell);
        DrainUi(host, shell);

        try
        {
            // Verify all 6 Wave 28 commands are registered cleanly.
            var commands = shell.CommandService.Commands;
            Assert.True(commands.TryGetDescriptor("editor.action.dirtydiff.next", out _));
            Assert.True(commands.TryGetDescriptor("editor.action.dirtydiff.previous", out _));
            Assert.True(commands.TryGetDescriptor("editor.debug.action.conditionalBreakpoint", out _));
            Assert.True(commands.TryGetDescriptor("editor.debug.action.addLogPoint", out _));
            Assert.True(commands.TryGetDescriptor("explorer.filter", out _));
            Assert.True(commands.TryGetDescriptor("workbench.action.importVsCodeConfig", out _));

            // 1. Explorer filter command toggles filter bar open with real visible layout height.
            var filterResult = RunAndPump(host, () => shell.DispatchCommandAsync("explorer.filter", CommandOrigin.Palette).AsTask());
            DrainUi(host, shell);
            Assert.True(filterResult.Succeeded, filterResult.Message);
            Assert.True(shell.IsExplorerFilterOpen);
            var filterBar = FindElementBySlot(host.Root.RootElement, "explorer-filter-bar");
            var filterInput = FindElementBySlot(host.Root.RootElement, "explorer-filter-input");
            var rootRow = FindElementBySlot(host.Root.RootElement, "explorer-root-row");
            var filesArea = FindElementBySlot(host.Root.RootElement, "explorer-files-area");
            Assert.NotNull(filterBar);
            Assert.NotNull(filterInput);
            Assert.NotNull(rootRow);
            Assert.NotNull(filesArea);
            var barRect = filterBar!.GetBoundingClientRect();
            var rootRect = rootRow!.GetBoundingClientRect();
            var areaRect = filesArea!.GetBoundingClientRect();
            Assert.True(barRect.Height >= 24f && barRect.Width >= 100f && barRect.Y + barRect.Height <= areaRect.Y + 1f,
                $"Expected pinned explorer-filter-bar above explorer-files-area, got bar=({barRect.X},{barRect.Y},{barRect.Width}x{barRect.Height}), area=({areaRect.X},{areaRect.Y},{areaRect.Width}x{areaRect.Height}), root=({rootRect.X},{rootRect.Y},{rootRect.Width}x{rootRect.Height})");
            Assert.True(rootRect.Height >= 20f && rootRect.Y >= areaRect.Y - 1f,
                $"Expected unclipped explorer-root-row at top of explorer-files-area, got areaY={areaRect.Y}, root=({rootRect.Y}, h={rootRect.Height})");
            Assert.Same(filterInput, host.Root.FocusManager.FocusedElement);

            // Pressing Escape dismisses and clears the filter bar cleanly.
            shell.SetExplorerFilterTextOnUi("App");
            DrainUi(host, shell);
            Assert.Equal("App", shell.ExplorerFilterText);
            host.KeyDown(filterInput!, PhysicalKey.Escape, "Escape");
            DrainUi(host, shell);
            Assert.False(shell.IsExplorerFilterOpen);
            Assert.Equal("", shell.ExplorerFilterText);

            // 2. Conditional breakpoint command opens gutter popover; Escape closes it.
            var condBpResult = RunAndPump(host, () => shell.DispatchCommandAsync("editor.debug.action.conditionalBreakpoint", CommandOrigin.Palette).AsTask());
            DrainUi(host, shell);
            Assert.True(condBpResult.Succeeded, condBpResult.Message);
            Assert.True(shell.IsGutterBreakpointEditorOpen);
            Assert.Equal(GutterBreakpointEditMode.Condition, shell.ActiveGutterBreakpointEditor!.ActiveMode);
            var bpOverlay = FindElementBySlot(host.Root.RootElement, "gutter-breakpoint-editor");
            Assert.NotNull(bpOverlay);

            host.KeyDown(bpOverlay!, PhysicalKey.Escape, "Escape");
            DrainUi(host, shell);
            Assert.False(shell.IsGutterBreakpointEditorOpen);

            // 3. Logpoint command opens gutter popover in LogMessage mode.
            var logBpResult = RunAndPump(host, () => shell.DispatchCommandAsync("editor.debug.action.addLogPoint", CommandOrigin.Palette).AsTask());
            DrainUi(host, shell);
            Assert.True(logBpResult.Succeeded, logBpResult.Message);
            Assert.True(shell.IsGutterBreakpointEditorOpen);
            Assert.Equal(GutterBreakpointEditMode.LogMessage, shell.ActiveGutterBreakpointEditor!.ActiveMode);
            shell.CloseGutterBreakpointEditorOnUi(restoreEditorFocus: false);
            DrainUi(host, shell);

            // 4. TopMenuBar File menu includes VS Code importer; Run menu includes Conditional Breakpoint & Logpoint.
            var fileMenu = Assert.Single(Workbench.TopMenuCategories, c => c.Id == "file");
            Assert.Contains(fileMenu.Items, item => item is TopMenuActionItem a && a.CommandId == "workbench.action.importVsCodeConfig");
            var runMenu = Assert.Single(Workbench.TopMenuCategories, c => c.Id == "run");
            Assert.Contains(runMenu.Items, item => item is TopMenuActionItem a && a.CommandId == "editor.debug.action.conditionalBreakpoint");
            Assert.Contains(runMenu.Items, item => item is TopMenuActionItem a && a.CommandId == "editor.debug.action.addLogPoint");
        }
        finally
        {
            DisposeShell(host, shell);
        }
    }

    [RealExtensionHostFact]
    public void RealHost_ExtensionTerminalTestingDebugBridge_DrivesNativeWorkbenchServices()
    {
        Assert.True(
            ExtensionHostLocator.TryLocate(out var bundle) && bundle is not null,
            "Real Extension Host bundle missing. Build via: node src/AwA.Code.ExtensionHost/build.mjs --offline");

        var wsDir = Path.Combine(tempRoot.FullName, "real-ttd-ws");
        var profileDir = Path.Combine(tempRoot.FullName, "real-ttd-profile");
        var vsixPath = Path.Combine(tempRoot.FullName, "wave28-shell-ttd-1.0.0.vsix");
        Directory.CreateDirectory(wsDir);
        Directory.CreateDirectory(profileDir);
        File.WriteAllText(Path.Combine(wsDir, "index.js"), "console.log('hi');\n", Utf8NoBom);

        CreateRealHostTtdVsix(vsixPath);

        var createdTerminals = new ConcurrentQueue<CapturingFakeTerminalSession>();

        using var host = new ArcTestHost(1280, 760);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = wsDir,
            ProfileDirectory = profileDir,
            ExtensionHostDirectory = bundle!.Directory,
        });
        shell.ConfigureTerminalSessionFactory(opts =>
        {
            var fake = new CapturingFakeTerminalSession(opts);
            createdTerminals.Enqueue(fake);
            return fake;
        });

        host.Mount(shell);
        DrainUi(host, shell);

        try
        {
            var installRes = RunAndPump(host, () => shell.InstallVsixAsync(vsixPath));
            Assert.True(installRes.Succeeded, installRes.FailureMessage);
            var trustRes = RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(installRes.Extension!.ExtensionId));
            Assert.True(trustRes.Succeeded, trustRes.FailureMessage);

            // Trigger extension command that creates a terminal, sends text, registers a test controller, and logs to Debug Console.
            RunAndPump(host, () => shell.ExecuteCommandAsync("wave28shell.runAll"));

            WaitUiCondition(host, () =>
                createdTerminals.TryPeek(out var t) &&
                t.CapturedInput.Contains("echo wave28-ok", StringComparison.Ordinal) &&
                shell.RegisteredExtensionTestControllers.Any(c => c.ControllerId == "wave28shell.tests") &&
                shell.DebugConsoleLines.Peek().Any(l => l.Text.Contains("wave28-shell-debug-log", StringComparison.Ordinal)));

            Assert.True(createdTerminals.TryPeek(out var term));
            Assert.Equal("Wave28NativeTerm", term!.Title);
            Assert.Contains("echo wave28-ok", term.CapturedInput, StringComparison.Ordinal);
            Assert.True(shell.IsBottomPanelOpen);

            var ctrl = Assert.Single(shell.RegisteredExtensionTestControllers, c => c.ControllerId == "wave28shell.tests");
            var runProfile = Assert.Single(ctrl.Profiles);
            var runResult = RunAndPump(host, () => shell.RunExtensionTestsAsync(ctrl.ControllerId, runProfile.ProfileId));
            Assert.NotNull(runResult);
            Assert.Empty(runResult!.Errors);

            WaitUiCondition(host, () =>
                shell.GetExtensionTestStates().Values.Any(s => s.State == ExtensionTestResultState.Passed));
        }
        finally
        {
            DisposeShell(host, shell);
        }
    }

    private static void CreateRealHostTtdVsix(string vsixPath)
    {
        const string packageJson = """
            {
              "publisher": "awacode",
              "name": "wave28-shell-ttd",
              "version": "1.0.0",
              "displayName": "Wave 28 Shell TTD",
              "engines": { "vscode": "^1.85.0" },
              "main": "./extension.cjs",
              "contributes": {
                "commands": [
                  { "command": "wave28shell.runAll", "title": "Wave 28 Shell Run All" }
                ]
              }
            }
            """;

        const string extensionCjs = """
            const vscode = require('vscode');
            function activate(context) {
              let ctrl = null;
              context.subscriptions.push(
                vscode.commands.registerCommand('wave28shell.runAll', () => {
                  const term = vscode.window.createTerminal({ name: 'Wave28NativeTerm' });
                  term.show(true);
                  term.sendText('echo wave28-ok', true);

                  if (!ctrl) {
                    ctrl = vscode.tests.createTestController('wave28shell.tests', 'Wave28 Shell Tests');
                    context.subscriptions.push(ctrl);
                    const item = ctrl.createTestItem('case1', 'Shell Case 1');
                    ctrl.items.add(item);
                    ctrl.createRunProfile('Run', vscode.TestRunProfileKind.Run, async (req) => {
                      const run = ctrl.createTestRun(req, 'ShellRun');
                      run.started(item);
                      run.passed(item, 5);
                      run.end();
                    }, true);
                  }

                  vscode.debug.activeDebugConsole.appendLine('wave28-shell-debug-log');
                  return true;
                })
              );
            }
            function deactivate() {}
            module.exports = { activate, deactivate };
            """;

        const string contentTypes = """
            <?xml version="1.0" encoding="utf-8"?>
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
              <Default Extension=".json" ContentType="application/json"/>
              <Default Extension=".cjs" ContentType="application/javascript"/>
              <Default Extension=".vsixmanifest" ContentType="text/xml"/>
            </Types>
            """;

        const string manifest = """
            <?xml version="1.0" encoding="utf-8"?>
            <PackageManifest Version="2.0.0" xmlns="http://schemas.microsoft.com/developer/vsx-schema/2011">
              <Metadata>
                <Identity Language="en-US" Id="wave28-shell-ttd" Version="1.0.0" Publisher="awacode"/>
                <DisplayName>Wave 28 Shell TTD</DisplayName>
              </Metadata>
              <Installation><InstallationTarget Id="Microsoft.VisualStudio.Code"/></Installation>
              <Assets><Asset Type="Microsoft.VisualStudio.Code.Manifest" Path="extension/package.json" Addressable="true"/></Assets>
            </PackageManifest>
            """;

        using var archive = ZipFile.Open(vsixPath, ZipArchiveMode.Create);
        WriteEntry(archive, "[Content_Types].xml", contentTypes);
        WriteEntry(archive, "extension.vsixmanifest", manifest);
        WriteEntry(archive, "extension/package.json", packageJson);
        WriteEntry(archive, "extension/extension.cjs", extensionCjs);

        static void WriteEntry(ZipArchive zip, string path, string text)
        {
            var entry = zip.CreateEntry(path, CompressionLevel.Fastest);
            using var writer = new StreamWriter(entry.Open(), Utf8NoBom);
            writer.Write(text);
        }
    }

    private static Element? FindElementBySlot(Element root, string slot)
    {
        if (string.Equals(root.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
            return root;
        for (int i = 0; i < root.Children.Count; i++)
        {
            var found = FindElementBySlot(root.Children[i], slot);
            if (found is not null)
                return found;
        }
        return null;
    }

    private void DrainUi(ArcTestHost host, Workbench shell)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (shell.IsBusy || queue.Actions.Count > 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out draining Workbench UI queue.");
            if (queue.Actions.TryTake(out var work, TimeSpan.FromMilliseconds(25)))
            {
                work();
                host.Frame();
            }
        }
        host.Frame();
    }

    private T RunAndPump<T>(ArcTestHost host, Func<Task<T>> operation, int timeoutMs = 20_000)
    {
        var task = operation();
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!task.IsCompleted)
        {
            Assert.True(DateTime.UtcNow < deadline, $"Timed out after {timeoutMs}ms waiting for async operation.");
            if (queue.Actions.TryTake(out var work, TimeSpan.FromMilliseconds(20)))
            {
                work();
                host.Frame();
            }
        }
        while (queue.Actions.TryTake(out var remaining))
        {
            remaining();
            host.Frame();
        }
        host.Frame();
        return task.GetAwaiter().GetResult();
    }

    private void WaitUiCondition(ArcTestHost host, Func<bool> condition, int timeoutMs = 15_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"UI condition was not met within {timeoutMs}ms.");
            if (queue.Actions.TryTake(out var work, TimeSpan.FromMilliseconds(20)))
            {
                work();
                host.Frame();
            }
            else
            {
                host.Frame();
            }
        }
        while (queue.Actions.TryTake(out var remaining))
        {
            remaining();
            host.Frame();
        }
        host.Frame();
    }

    private void DisposeShell(ArcTestHost host, Workbench shell)
    {
        try
        {
            var teardown = shell.DisposeAsync().AsTask();
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!teardown.IsCompleted && DateTime.UtcNow < deadline)
            {
                if (queue.Actions.TryTake(out var work, TimeSpan.FromMilliseconds(20)))
                {
                    work();
                    host.Frame();
                }
            }
        }
        catch
        {
            // Best-effort teardown.
        }
    }

    public void Dispose()
    {
        Reactive.CurrentThreadDispatcher = previousDispatcher;
        queue.Actions.Dispose();
        try
        {
            if (tempRoot.Exists)
                tempRoot.Delete(recursive: true);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private sealed class TestDispatcher : IDispatcher
    {
        private readonly int owner = Environment.CurrentManagedThreadId;
        public readonly BlockingCollection<Action> Actions = new();
        public bool CheckAccess() => Environment.CurrentManagedThreadId == owner;
        public void Post(Action action) => Actions.Add(action);
    }

    private sealed class CapturingFakeTerminalSession(TerminalSessionOptions options) : ITerminalSession
    {
        private readonly Lock gate = new();
        private readonly StringBuilder capturedInput = new();
        private TerminalSessionState state = TerminalSessionState.Created;
        private bool disposed;

        public string TerminalId { get; } = options.TerminalId ?? $"ext-fake-{Guid.NewGuid():N}";
        public string Title { get; } = options.Title ?? "ext-sh";
        public string WorkingDirectory { get; } = options.WorkingDirectory ?? Environment.CurrentDirectory;
        public bool IsPty => true;
        public int? ProcessId => 88888;
        public int Columns { get; private set; } = options.InitialColumns;
        public int Rows { get; private set; } = options.InitialRows;
        public bool IsDisposed => Volatile.Read(ref disposed);
        public TerminalSessionState State { get { lock (gate) return state; } }
        public int? ExitCode => null;
        public string CapturedInput { get { lock (gate) return capturedInput.ToString(); } }

        public event Action<ReadOnlyMemory<byte>>? OutputReceived;
        public event Action<int>? Exited;

        public Task StartAsync(CancellationToken ct = default)
        {
            lock (gate) state = TerminalSessionState.Running;
            return Task.CompletedTask;
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> utf8Bytes, CancellationToken ct = default)
        {
            var text = Encoding.UTF8.GetString(utf8Bytes.Span);
            lock (gate) capturedInput.Append(text);
            OutputReceived?.Invoke(utf8Bytes);
            return ValueTask.CompletedTask;
        }

        public void Resize(int columns, int rows) { Columns = columns; Rows = rows; }

        public Task KillAsync(CancellationToken ct = default)
        {
            lock (gate) state = TerminalSessionState.Exited;
            Exited?.Invoke(0);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Volatile.Write(ref disposed, true);
            lock (gate) state = TerminalSessionState.Disposed;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeGitStatusService(string repoRoot) : IGitRepositoryService
    {
        public bool IsGitAvailable => true;
        public string? GitExecutablePath => "git";
        public GitRepositorySnapshot CurrentSnapshot { get; set; } = GitRepositorySnapshot.NotARepository(isGitAvailable: true);

        public Task<string?> DiscoverRepositoryRootAsync(string workspacePath, CancellationToken ct = default) => Task.FromResult<string?>(repoRoot);
        public Task<GitRepositorySnapshot> GetStatusAsync(string repositoryRoot, CancellationToken ct = default) => Task.FromResult(CurrentSnapshot);
        public Task<GitBlobSnapshot> ReadHeadFileAsync(string repositoryRoot, string relativePath, CancellationToken ct = default) => Task.FromResult(GitBlobSnapshot.Missing);
        public Task<GitBlobSnapshot> ReadIndexFileAsync(string repositoryRoot, string relativePath, CancellationToken ct = default) => Task.FromResult(GitBlobSnapshot.Missing);
        public Task<GitBlobSnapshot> ReadIndexStageFileAsync(string repositoryRoot, string relativePath, int stage, CancellationToken ct = default) => Task.FromResult(GitBlobSnapshot.Missing);
        public Task<IReadOnlyList<GitCommitSummary>> GetRecentCommitsAsync(string repositoryRoot, int maxCount = 20, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<GitCommitSummary>>([]);
        public Task<GitOperationResult> StageAsync(string repositoryRoot, IReadOnlyList<string> relativePaths, CancellationToken ct = default) => Task.FromResult(new GitOperationResult(true, null, CurrentSnapshot));
        public Task<GitOperationResult> StageAllAsync(string repositoryRoot, CancellationToken ct = default) => Task.FromResult(new GitOperationResult(true, null, CurrentSnapshot));
        public Task<GitOperationResult> UnstageAsync(string repositoryRoot, IReadOnlyList<string> relativePaths, CancellationToken ct = default) => Task.FromResult(new GitOperationResult(true, null, CurrentSnapshot));
        public Task<GitOperationResult> UnstageAllAsync(string repositoryRoot, CancellationToken ct = default) => Task.FromResult(new GitOperationResult(true, null, CurrentSnapshot));
        public Task<GitOperationResult> DiscardWorkingTreeChangesAsync(string repositoryRoot, IReadOnlyList<string> relativePaths, CancellationToken ct = default) => Task.FromResult(new GitOperationResult(true, null, CurrentSnapshot));
        public Task<GitOperationResult> DeleteUntrackedFileAsync(string repositoryRoot, string relativePath, CancellationToken ct = default) => Task.FromResult(new GitOperationResult(true, null, CurrentSnapshot));
        public Task<GitOperationResult> CommitAsync(string repositoryRoot, string message, CancellationToken ct = default) => Task.FromResult(new GitOperationResult(true, null, CurrentSnapshot));
    }
}

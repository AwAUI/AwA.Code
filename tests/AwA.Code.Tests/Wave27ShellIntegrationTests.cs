using System.Collections.Concurrent;
using System.IO.Compression;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading.Channels;
using AwA.Arc.Editor;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.LanguageServices;
using AwA.Code.Core.Workspace;
using AwA.Code.Desktop;
using AwA.Code.Desktop.Foundation;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;
using TextRange = AwA.Arc.Editor.TextRange;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class Wave27ShellIntegrationTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-wave27-shell-");

    [Fact]
    public Task MultiRootCodeWorkspace_RendersAllRootsInExplorer_SearchesAndQuickOpensAcrossAllRoots_AndSupportsAddRemoveSave() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var baseDir = Path.Combine(tempRoot.FullName, "multiroot");
            var profileDir = Path.Combine(baseDir, "profile");
            var frontendDir = Path.Combine(baseDir, "frontend-app");
            var backendDir = Path.Combine(baseDir, "backend-api");
            var sharedDir = Path.Combine(baseDir, "shared-lib");
            Directory.CreateDirectory(profileDir);
            Directory.CreateDirectory(frontendDir);
            Directory.CreateDirectory(backendDir);
            Directory.CreateDirectory(sharedDir);

            WriteFile(frontendDir, "App.tsx", "export const token = 'WAVE27_MULTIROOT_MARKER';\n");
            WriteFile(backendDir, "Server.cs", "public class Server { public const string Tag = \"WAVE27_MULTIROOT_MARKER\"; }\n");
            WriteFile(sharedDir, "Models.cs", "public record SharedDto(string Id);\n");

            var wsFile = Path.Combine(baseDir, "demo.code-workspace");
            File.WriteAllText(wsFile, """
                {
                  "folders": [
                    { "name": "Frontend", "path": "./frontend-app" },
                    { "name": "Backend", "path": "./backend-api" }
                  ]
                }
                """, Utf8NoBom);

            using var host = new ArcTestHost(1360, 820);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = wsFile,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
                IsWorkspaceTrusted = true,
            });
            host.Mount(shell);

            await ui.WaitUntilAsync(host, () => shell.WorkspaceRoots.Count == 2);
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.IsMultiRootWorkspace);
            Assert.Equal("Frontend", shell.WorkspaceRoots[0].DisplayName);
            Assert.Equal("Backend", shell.WorkspaceRoots[1].DisplayName);

            // Explorer renders 2 collapsible multi-root headers & files from both roots.
            var rootRows = host.FindAll(e => e.GetAttribute("data-slot") == "explorer-root-row").ToList();
            Assert.Equal(2, rootRows.Count);
            Assert.All(rootRows, r => Assert.Equal("true", r.GetAttribute("data-multi-root")));

            var fileRows = host.FindAll(e => e.GetAttribute("data-slot") == "explorer-file-row")
                .Select(e => e.GetAttribute("data-path") ?? string.Empty)
                .ToList();
            Assert.Contains(fileRows, p => p.EndsWith("App.tsx", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(fileRows, p => p.EndsWith("Server.cs", StringComparison.OrdinalIgnoreCase));

            // Workspace Search matches across BOTH workspace roots.
            var searchResult = await ui.PumpWhileWaitingAsync(host, shell.SearchWorkspaceAsync("WAVE27_MULTIROOT_MARKER"));
            Assert.Equal(2, searchResult.Files.Count);
            Assert.Contains(searchResult.Files, f => f.FilePath.EndsWith("App.tsx", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(searchResult.Files, f => f.FilePath.EndsWith("Server.cs", StringComparison.OrdinalIgnoreCase));

            // Add 3rd folder dynamically via AddFolderToWorkspaceAsync.
            bool added = await ui.PumpWhileWaitingAsync(host, shell.AddFolderToWorkspaceAsync(sharedDir, "Shared"));
            Assert.True(added);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(3, shell.WorkspaceRoots.Count);
            Assert.Equal(3, host.FindAll(e => e.GetAttribute("data-slot") == "explorer-root-row").Count());

            // Save Workspace As persists all 3 folders to a valid .code-workspace file.
            var savedWsPath = Path.Combine(baseDir, "saved-multi.code-workspace");
            var savedDoc = await ui.PumpWhileWaitingAsync(host, shell.SaveWorkspaceAsAsync(savedWsPath));
            Assert.NotNull(savedDoc);
            Assert.True(File.Exists(savedWsPath));
            var reloaded = await CodeWorkspaceFile.LoadFromFileAsync(savedWsPath);
            Assert.Equal(3, reloaded.Folders.Count);

            // Remove folder cleanly removes the 3rd root.
            Assert.True(shell.RemoveFolderFromWorkspaceOnUi(sharedDir));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(2, shell.WorkspaceRoots.Count);
            Assert.Equal(2, host.FindAll(e => e.GetAttribute("data-slot") == "explorer-root-row").Count());

            await ui.PumpWhileWaitingAsync(host, shell.BeginTeardownAsync());
        });

    [Fact]
    public Task WorkbenchShell_TitleBarTopMenu_SecondarySideBarToggle_AndNewWindowCommand_WorkEndToEnd() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var baseDir = Path.Combine(tempRoot.FullName, "shell-wire");
            var profileDir = Path.Combine(baseDir, "profile");
            var wsDir = Path.Combine(baseDir, "workspace");
            Directory.CreateDirectory(profileDir);
            Directory.CreateDirectory(wsDir);
            var sampleFile = WriteFile(wsDir, "Sample.cs", "public class Demo { public void Run() {} }\n");

            using var appScope = WorkbenchCompositionRoot.CreateApplicationScope();
            var baseOpts = new WorkbenchOptions
            {
                InitialPath = sampleFile,
                ProfileDirectory = profileDir,
                ApplicationScope = appScope,
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
                IsWorkspaceTrusted = true,
            };
            var coordinator = new MultiWindowCoordinator(appScope, baseOpts);
            int spawnedCount = 0;
            coordinator.WindowSpawnerOverride = childOpts =>
            {
                Interlocked.Increment(ref spawnedCount);
                var child = new Workbench(childOpts);
                coordinator.RegisterWindow(window: null, workbench: child);
                return Task.FromResult<Workbench?>(child);
            };

            using var host = new ArcTestHost(1360, 820);
            var shell = new Workbench(baseOpts);
            coordinator.RegisterWindow(window: null, workbench: shell);
            host.Mount(shell);

            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            // 1. Top Menu Bar is natively mounted in TitleBar.
            var menubar = Assert.Single(host.FindAll(e => e.GetAttribute("data-slot") == "top-menubar"));
            Assert.NotNull(menubar);
            Assert.Equal(8, host.FindAll(e => e.GetAttribute("data-slot") == "top-menu-trigger").Count());

            // 2. TitleBar toggle button toggles Secondary Side Bar cleanly (and sash has no role="separator").
            var toggleBtn = Assert.Single(host.FindAll(e => e.GetAttribute("data-slot") == "titlebar-toggle-secondary-sidebar"));
            Assert.False(shell.IsSecondarySideBarVisible);
            host.Click(toggleBtn);
            host.Frame();
            Assert.True(shell.IsSecondarySideBarVisible);
            Assert.Single(host.FindAll(e => e.GetAttribute("data-slot") == "secondary-sidebar"));
            var secSash = Assert.Single(host.FindAll(e => e.GetAttribute("data-slot") == "secondary-sidebar-sash"));
            Assert.NotEqual("separator", secSash.GetAttribute("role"));

            // 3. Dispatching workbench.action.newWindow spawns an independent sibling window via coordinator.
            var cmdResult = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("workbench.action.newWindow", CommandOrigin.Palette).AsTask());
            Assert.True(cmdResult.Succeeded);
            Assert.Equal(1, spawnedCount);
            Assert.Equal(2, coordinator.OpenWindowCount);

            await ui.PumpWhileWaitingAsync(host, coordinator.DrainAllWorkbenchesAsync(TimeSpan.FromSeconds(5)));
        });

    [Fact]
    public Task RealHost_ExtensionDiagnosticsLanguageFeaturesAndDecorations_FlowLiveIntoWorkbenchShell()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("AWACODE_RUN_REAL_HOST_TESTS"), "1", StringComparison.Ordinal))
            return Task.CompletedTask;

        if (!ExtensionHostLocator.TryLocate(out var bundle) || bundle is null)
            Assert.Fail("Extension host bundle missing; build with node src/AwA.Code.ExtensionHost/build.mjs --offline");

        return RunOnSingleUiThreadAsync(async ui =>
        {
            var baseDir = Path.Combine(tempRoot.FullName, "real-host-bridge");
            var profileDir = Path.Combine(baseDir, "profile");
            var wsDir = Path.Combine(baseDir, "workspace");
            Directory.CreateDirectory(profileDir);
            Directory.CreateDirectory(wsDir);

            var targetFile = WriteFile(wsDir, "app.ts", "const value = 42;\nconsole.log(value);\n");
            var vsixPath = CreateWave27BridgeTestVsix(Path.Combine(baseDir, "bridge-test.vsix"));

            using var host = new ArcTestHost(1360, 820);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = targetFile,
                ProfileDirectory = profileDir,
                ExtensionHostDirectory = bundle!.Directory,
                DisableExtensionHost = false,
                DisableConfigurationWatching = true,
                IsWorkspaceTrusted = true,
            });
            host.Mount(shell);

            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            var installed = await ui.PumpWhileWaitingAsync(host, shell.InstallVsixAsync(vsixPath), TimeSpan.FromSeconds(20));
            Assert.True(installed.Succeeded, installed.FailureMessage);
            var ext = installed.Extension!;

            var enabled = await ui.PumpWhileWaitingAsync(
                host,
                shell.TrustAndEnableExtensionAsync(ext.ExtensionId, ext.PackageSha256, ext.EntryDirectory),
                TimeSpan.FromSeconds(20));
            Assert.True(enabled.Succeeded, enabled.FailureMessage);

            // Trigger extension activation via its command so diagnostics + providers + decorations publish live.
            await ui.PumpWhileWaitingAsync(host, shell.ExecuteCommandAsync("wave27bridge.publishAll"), TimeSpan.FromSeconds(20));

            // 1. Diagnostics flow automatically into Workbench.DiagnosticStore (Problems Panel & Status Bar)!
            await ui.WaitUntilAsync(host, () => shell.DiagnosticStore.GetCounts().Errors >= 1, timeoutMs: 8000);
            var counts = shell.DiagnosticStore.GetCounts();
            Assert.True(counts.Errors >= 1);
            Assert.True(counts.Warnings >= 1);

            var activeSession = shell.GetAllOpenSessionsCore()[0];
            var docUri = activeSession.CanonicalUri;

            // 2. Hover combines extension HoverProvider + TextEditorDecoration hoverMessage.
            var hover = await ui.PumpWhileWaitingAsync(
                host,
                shell.ShowHoverAsync(new TextPosition(1, 8)),
                TimeSpan.FromSeconds(10));
            Assert.NotNull(hover);
            Assert.Contains("Wave27 Shell Hover", hover!.Markdown, StringComparison.Ordinal);

            // 3. InlayHints bridge merges BOTH extension InlayHint AND decoration `after.contentText` inline text!
            var hints = await ui.PumpWhileWaitingAsync(
                host,
                shell.QueryExtensionInlayHintsAndDecorationsAsync(
                    activeSession.Buffer,
                    new TextRange(1, 1, 2, 20),
                    CancellationToken.None),
                TimeSpan.FromSeconds(10));
            Assert.NotNull(hints);
            Assert.Contains(hints, h => h.Label.Contains(": extNumber", StringComparison.Ordinal));
            Assert.Contains(hints, h => h.Label.Contains("inline-err-lens", StringComparison.Ordinal));

            // 4. CodeActions merge extension Quick Fix.
            var actions = await ui.PumpWhileWaitingAsync(
                host,
                shell.RequestLspCodeActionsAsync(docUri, 1, 1, 1, 10),
                TimeSpan.FromSeconds(10));
            Assert.Contains(actions, a => a.Title == "Wave27 Quick Fix");

            // 5. Document formatting falls back cleanly to extension formatter when no LSP is running.
            var fmtResult = await ui.PumpWhileWaitingAsync(
                host,
                shell.FormatDocumentWithLspAsync(docUri),
                TimeSpan.FromSeconds(10));
            Assert.True(fmtResult.Applied, fmtResult.FailureReason);
            Assert.Contains("const value = 42; // formatted", activeSession.Buffer.GetLineContent(1), StringComparison.Ordinal);

            // 6. Clearing diagnostics in extension immediately clears DiagnosticStore.
            await ui.PumpWhileWaitingAsync(host, shell.ExecuteCommandAsync("wave27bridge.clearDiagnostics"), TimeSpan.FromSeconds(15));
            await ui.WaitUntilAsync(host, () => shell.DiagnosticStore.GetCounts().Total == 0, timeoutMs: 8000);

            await ui.PumpWhileWaitingAsync(host, shell.BeginTeardownAsync(), TimeSpan.FromSeconds(15));
        });
    }

    private static string CreateWave27BridgeTestVsix(string vsixPath)
    {
        const string packageJson = """
            {
              "name": "wave27-shell-bridge",
              "publisher": "awacodetest",
              "version": "0.1.0",
              "engines": { "vscode": "^1.85.0" },
              "main": "./extension.js",
              "activationEvents": ["onCommand:wave27bridge.publishAll"],
              "contributes": {
                "commands": [
                  { "command": "wave27bridge.publishAll", "title": "Wave27 Publish All" },
                  { "command": "wave27bridge.clearDiagnostics", "title": "Wave27 Clear Diagnostics" }
                ]
              }
            }
            """;

        const string extensionJs = """
            const vscode = require('vscode');
            exports.activate = function activate(context) {
              const diag = vscode.languages.createDiagnosticCollection('wave27-bridge');
              const decType = vscode.window.createTextEditorDecorationType({
                after: { contentText: ' // inline-err-lens', color: '#f14c4c' }
              });
              context.subscriptions.push(diag, decType);

              context.subscriptions.push(
                vscode.languages.registerHoverProvider({ language: 'typescript' }, {
                  provideHover() {
                    return new vscode.Hover(new vscode.MarkdownString('**Wave27 Shell Hover** from Extension Host'));
                  }
                }),
                vscode.languages.registerDocumentFormattingEditProvider({ language: 'typescript' }, {
                  provideDocumentFormattingEdits(doc) {
                    const line = doc.lineAt(0);
                    return [vscode.TextEdit.replace(line.range, line.text + ' // formatted')];
                  }
                }),
                vscode.languages.registerCodeActionsProvider({ language: 'typescript' }, {
                  provideCodeActions(doc, range) {
                    const fix = new vscode.CodeAction('Wave27 Quick Fix', vscode.CodeActionKind.QuickFix);
                    fix.isPreferred = true;
                    return [fix];
                  }
                }),
                vscode.languages.registerInlayHintsProvider({ language: 'typescript' }, {
                  provideInlayHints() {
                    return [new vscode.InlayHint(new vscode.Position(0, 11), ': extNumber', vscode.InlayHintKind.Type)];
                  }
                }),
                vscode.commands.registerCommand('wave27bridge.publishAll', () => {
                  const editor = vscode.window.activeTextEditor;
                  if (!editor) return false;
                  const uri = editor.document.uri;
                  diag.set(uri, [
                    new vscode.Diagnostic(new vscode.Range(0, 0, 0, 5), 'Wave27 error', vscode.DiagnosticSeverity.Error),
                    new vscode.Diagnostic(new vscode.Range(1, 0, 1, 7), 'Wave27 warning', vscode.DiagnosticSeverity.Warning)
                  ]);
                  editor.setDecorations(decType, [{
                    range: new vscode.Range(0, 0, 0, 17),
                    hoverMessage: 'Decoration hover message'
                  }]);
                  return true;
                }),
                vscode.commands.registerCommand('wave27bridge.clearDiagnostics', () => {
                  diag.clear();
                  return true;
                })
              );
            };
            exports.deactivate = function() {};
            """;

        using var fs = new FileStream(vsixPath, FileMode.Create, FileAccess.Write);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        WriteZipEntry(zip, "[Content_Types].xml",
            "<?xml version=\"1.0\" encoding=\"utf-8\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\".json\" ContentType=\"application/json\"/><Default Extension=\".js\" ContentType=\"application/javascript\"/><Default Extension=\".vsixmanifest\" ContentType=\"text/xml\"/></Types>");
        WriteZipEntry(zip, "extension.vsixmanifest",
            "<?xml version=\"1.0\" encoding=\"utf-8\"?><PackageManifest Version=\"2.0.0\" xmlns=\"http://schemas.microsoft.com/developer/vsx-schema/2011\"><Metadata><Identity Language=\"en-US\" Id=\"wave27-shell-bridge\" Version=\"0.1.0\" Publisher=\"awacodetest\"/><DisplayName>Wave27 Bridge</DisplayName></Metadata><Installation><InstallationTarget Id=\"Microsoft.VisualStudio.Code\"/></Installation><Dependencies/><Assets><Asset Type=\"Microsoft.VisualStudio.Code.Manifest\" Path=\"extension/package.json\"/></Assets></PackageManifest>");
        WriteZipEntry(zip, "extension/package.json", packageJson);
        WriteZipEntry(zip, "extension/extension.js", extensionJs);
        return vsixPath;
    }

    private static void WriteZipEntry(ZipArchive zip, string path, string content)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.Fastest);
        using var writer = new StreamWriter(entry.Open(), Utf8NoBom);
        writer.Write(content);
    }

    private static string WriteFile(string root, string relPath, string content)
    {
        var full = Path.Combine(root, relPath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, Utf8NoBom);
        return full;
    }

    public void Dispose()
    {
        try { tempRoot.Delete(recursive: true); } catch { }
    }

    private static Task RunOnSingleUiThreadAsync(Func<UiTestContext, Task> body)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var ui = new UiTestContext();
            var previousDispatcher = Reactive.CurrentThreadDispatcher;
            var previousSyncContext = SynchronizationContext.Current;
            Reactive.CurrentThreadDispatcher = ui;
            SynchronizationContext.SetSynchronizationContext(ui.SyncContext);
            try
            {
                ui.PumpContinuationsUntilDone(body(ui));
                completion.TrySetResult();
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousSyncContext);
                Reactive.CurrentThreadDispatcher = previousDispatcher;
            }
        })
        {
            IsBackground = true,
            Name = "Wave27ShellIntegrationTests.UiThread",
        };
        thread.Start();
        return completion.Task;
    }

    private sealed class UiTestContext : IDispatcher, IDisposable
    {
        private readonly int uiThreadId = Environment.CurrentManagedThreadId;
        private readonly BlockingCollection<Action> continuationQueue = new();
        private readonly Channel<Action> dispatcherChannel = Channel.CreateUnbounded<Action>();

        public UiTestContext() => SyncContext = new UiContinuationSyncContext(continuationQueue);
        public SynchronizationContext SyncContext { get; }
        public bool CheckAccess() => Environment.CurrentManagedThreadId == uiThreadId;
        public void Post(Action action) => dispatcherChannel.Writer.TryWrite(action);

        public async Task DrainUiAsync(ArcTestHost host, Workbench shell)
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (shell.IsBusy)
            {
                var action = await dispatcherChannel.Reader.ReadAsync(timeoutCts.Token);
                action();
                host.Frame();
            }
            while (dispatcherChannel.Reader.TryRead(out var extra))
            {
                extra();
                host.Frame();
            }
            host.AdvanceClock(50);
        }

        public async Task<T> PumpWhileWaitingAsync<T>(ArcTestHost host, Task<T> task, TimeSpan? timeout = null)
        {
            await PumpWhileWaitingAsync(host, (Task)task, timeout);
            return await task;
        }

        public async Task PumpWhileWaitingAsync(ArcTestHost host, Task task, TimeSpan? timeout = null)
        {
            using var timeoutCts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(8));
            while (!task.IsCompleted)
            {
                var readReady = dispatcherChannel.Reader.WaitToReadAsync(timeoutCts.Token).AsTask();
                await Task.WhenAny(task, readReady);
                if (timeoutCts.IsCancellationRequested && !task.IsCompleted)
                    throw new TimeoutException("Timed out waiting for async operation while pumping UI.");
                while (dispatcherChannel.Reader.TryRead(out var action))
                {
                    action();
                    host.Frame();
                }
            }
            while (dispatcherChannel.Reader.TryRead(out var extra))
            {
                extra();
                host.Frame();
            }
        }

        public async Task WaitUntilAsync(ArcTestHost host, Func<bool> condition, int timeoutMs = 5000)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            while (!condition())
            {
                while (dispatcherChannel.Reader.TryRead(out var action))
                {
                    action();
                    host.Frame();
                }
                host.Frame();
                if (condition())
                    return;
                if (Environment.TickCount64 >= deadline)
                    throw new TimeoutException("Timed out waiting for UI condition.");
                await Task.Delay(15);
            }
        }

        public void PumpContinuationsUntilDone(Task bodyTask)
        {
            bodyTask.ContinueWith(_ => continuationQueue.CompleteAdding(), TaskScheduler.Default);
            foreach (var work in continuationQueue.GetConsumingEnumerable())
                work();
            if (bodyTask.IsFaulted && bodyTask.Exception is { } agg)
                ExceptionDispatchInfo.Capture(agg.InnerExceptions.Count == 1 ? agg.InnerExceptions[0] : agg).Throw();
            bodyTask.GetAwaiter().GetResult();
        }

        public void Dispose()
        {
            dispatcherChannel.Writer.TryComplete();
            continuationQueue.Dispose();
        }

        private sealed class UiContinuationSyncContext(BlockingCollection<Action> queue) : SynchronizationContext
        {
            public override void Post(SendOrPostCallback d, object? state)
            {
                try { queue.Add(() => d(state)); }
                catch (InvalidOperationException) { }
            }
        }
    }
}

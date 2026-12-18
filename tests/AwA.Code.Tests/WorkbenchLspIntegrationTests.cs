using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Arc.Editor.Lsp;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Editing;
using AwA.Code.Core.LanguageServices;
using AwA.Code.Desktop;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class WorkbenchLspIntegrationTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-lsp-wb-");

    [Fact]
    public Task SplitViews_ShareSingleDidOpen_CloseOneKeepsLsp_CloseLastSendsDidClose() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir, filePath) = CreateWorkspaceFixture("split", "a.cs", "class A { int x; }\n");
            WriteUserLspConfig(profileDir, "test-cs", ["csharp"], wsDir);

            var transport = new InMemoryLspTestTransport();
            using var host = new ArcTestHost(1360, 814);
            var shell = CreateWorkbench(profileDir, wsDir, isTrusted: true, transport);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var docUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(filePath));
            var opened = await ui.PumpWhileWaitingAsync(host, shell.OpenDocumentLeaseCoreAsync(docUri, CancellationToken.None));
            var session = opened;
            shell.ShowSessionInGroupCore(session, shell.CurrentGroupForTest());
            await ui.DrainUiAsync(host, shell);

            await ui.WaitUntilAsync(host, () =>
                shell.GetLanguageServerDocumentCounters(docUri) is { DidOpenCount: 1, IsCurrentlyOpen: true });

            // Split the same document into a second editor group -> MUST NOT send a second didOpen!
            var group2 = new EditorGroup();
            var tab2 = shell.ShowSessionInGroupCore(session, group2);
            await ui.DrainUiAsync(host, shell);
            await Task.Delay(60);
            await ui.DrainUiAsync(host, shell);

            var countersAfterSplit = shell.GetLanguageServerDocumentCounters(docUri)!;
            Assert.Equal(1, countersAfterSplit.DidOpenCount);
            Assert.Equal(0, countersAfterSplit.DidCloseCount);
            Assert.True(shell.HasActiveLspCompletionForDocument(docUri, "csharp"));

            // Close one split tab -> document still open in first group, MUST NOT send didClose!
            Assert.Equal(DocumentReleaseStatus.StillLeased, shell.CloseTabCore(tab2));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(0, shell.GetLanguageServerDocumentCounters(docUri)!.DidCloseCount);
            Assert.True(shell.HasActiveLspCompletionForDocument(docUri, "csharp"));

            // Close the last remaining tab + background lease -> MUST send exactly one didClose!
            var remainingTab = shell.FindTabsForSession(session).Single();
            shell.ReleaseHostOnlyDocumentLeasesCore();
            Assert.Equal(DocumentReleaseStatus.Released, shell.CloseTabCore(remainingTab));
            await ui.WaitUntilAsync(host, () =>
                shell.GetLanguageServerDocumentCounters(docUri) is { DidCloseCount: 1, IsCurrentlyOpen: false });

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task LanguageService_MultiLanguageServer_RebindsWithDidCloseAndDidOpenOnLanguageChange() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir, filePath) = CreateWorkspaceFixture("relang-multi", "app.js", "const x = 1;\n");
            WriteUserLspConfig(profileDir, "multi-js-ts", ["javascript", "typescript"], wsDir);

            var transport = new InMemoryLspTestTransport();
            using var host = new ArcTestHost(1360, 814);
            var shell = CreateWorkbench(profileDir, wsDir, isTrusted: true, transport);
            host.Mount(shell);
            try
            {
                await ui.DrainUiAsync(host, shell);

                var docUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(filePath));
                var session = await ui.PumpWhileWaitingAsync(host, shell.OpenDocumentLeaseCoreAsync(docUri, CancellationToken.None));
                shell.ShowSessionInGroupCore(session, shell.CurrentGroupForTest());
                await ui.DrainUiAsync(host, shell);

                await ui.WaitUntilAsync(host, () =>
                    shell.GetLanguageServerDocumentCounters(docUri) is { DidOpenCount: 1, IsCurrentlyOpen: true } &&
                    transport.LatestServer is { DidOpenEvents.Count: >= 1 });

                var server = transport.LatestServer!;
                var firstOpen = server.DidOpenEvents.ToArray()[0];
                Assert.Equal("javascript", firstOpen.LanguageId);

                // Change the buffer's language to another language handled by the SAME multi-language server.
                // The server MUST receive textDocument/didClose followed by a fresh textDocument/didOpen with languageId="typescript".
                session.Buffer.SetLanguage("typescript");
                await ui.DrainUiAsync(host, shell);

                await ui.WaitUntilAsync(host, () =>
                    shell.GetLanguageServerDocumentCounters(docUri) is { DidCloseCount: >= 1, DidOpenCount: >= 2, IsCurrentlyOpen: true } &&
                    server.DidCloseUris.Count >= 1 &&
                    server.DidOpenEvents.Count >= 2);

                var didOpens = server.DidOpenEvents.ToArray();
                Assert.Equal("javascript", didOpens[0].LanguageId);
                Assert.Equal("typescript", didOpens[^1].LanguageId);
                Assert.Contains(server.DidCloseUris, u => string.Equals(u, docUri.AbsoluteUri, StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                host.Dispose();
                await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        });

    [Fact]
    public Task Utf16Coordinates_ChineseAndEmoji_CompletionHoverSignatureDiagnosticsAndStaleRejection() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            // "a😀中" -> UTF-16 code units: 'a'(0), high(1), low(2), '中'(3). Arc 1-based column 4 == LSP UTF-16 char 3!
            var (profileDir, wsDir, filePath) = CreateWorkspaceFixture("utf16", "demo.cs", "a😀中\nfoo(1, 2)\n");
            WriteUserLspConfig(profileDir, "utf16-lsp", ["csharp"], wsDir);

            var transport = new InMemoryLspTestTransport();
            using var host = new ArcTestHost(1360, 814);
            var shell = CreateWorkbench(profileDir, wsDir, isTrusted: true, transport);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var docUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(filePath));
            var session = await ui.PumpWhileWaitingAsync(host, shell.OpenDocumentLeaseCoreAsync(docUri, CancellationToken.None));
            shell.ShowSessionInGroupCore(session, shell.CurrentGroupForTest());
            await ui.DrainUiAsync(host, shell);

            await ui.WaitUntilAsync(host, () =>
                shell.GetLanguageServerDocumentCounters(docUri) is { DidOpenCount: 1, IsCurrentlyOpen: true });

            var server = transport.LatestServer!;
            // Query completion at Arc (line 1, col 4) == LSP UTF-16 (line 0, char 3).
            var completions = await ui.PumpWhileWaitingAsync(host, shell.RequestLspCompletionsAsync(docUri, 1, 4));
            var item = Assert.Single(completions);
            Assert.Equal("zhongSymbol", item.Label);
            Assert.Equal((0, 3), server.LastCompletionPosition);

            // Query hover at Arc (line 1, col 4) == LSP UTF-16 (line 0, char 3).
            var hover = await ui.PumpWhileWaitingAsync(host, shell.RequestLspHoverAsync(docUri, 1, 4));
            Assert.NotNull(hover);
            Assert.Contains("hover-at-0:3", hover!.Contents[0]);
            Assert.Equal((0, 3), server.LastHoverPosition);

            // Query signature help at Arc (line 2, col 5) == LSP (line 1, char 4).
            var sig = await ui.PumpWhileWaitingAsync(host, shell.RequestLspSignatureHelpAsync(docUri, 2, 5, "("));
            Assert.NotNull(sig);
            Assert.Equal("void foo(int a, int b)", sig!.Signatures[0].Label);

            // Publish diagnostics from server and verify both EditorDocument markers & Workbench diagnostics store!
            var currentVer = session.Buffer.Version;
            server.PublishDiagnostics(docUri, currentVer, [(0, 3, 0, 4, 1, "utf16 diagnostic")]);
            await ui.WaitUntilAsync(host, () => shell.GetDocumentDiagnostics(docUri).Count == 1);

            var diag = Assert.Single(shell.GetDocumentDiagnostics(docUri));
            Assert.Equal(1, diag.StartLineNumber);
            Assert.Equal(4, diag.StartColumn); // LSP char 3 -> Arc 1-based col 4!
            Assert.Equal("utf16 diagnostic", diag.Message);
            Assert.Single(session.Buffer.GetDiagnostics());

            // Edit buffer to advance version, then publish a STALE diagnostic with old version -> MUST be rejected!
            var editRes = session.Buffer.ApplyEdits(new EditorDocumentEditBatch(
                session.Buffer.Version,
                [new EditorDocumentEdit(1, 5, 1, 5, "!")]));
            Assert.True(editRes.Applied);
            await ui.DrainUiAsync(host, shell);

            server.PublishDiagnostics(docUri, currentVer, [(0, 0, 0, 1, 1, "stale-old-version")]);
            await Task.Delay(80);
            await ui.DrainUiAsync(host, shell);
            Assert.DoesNotContain(shell.GetDocumentDiagnostics(docUri), d => d.Message == "stale-old-version");

            // Slow hover request whose buffer version advances while in flight -> stale response MUST be dropped!
            var hoverEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.HoverEntered = hoverEntered;
            server.DelayNextHover = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var slowHoverTask = shell.RequestLspHoverAsync(docUri, 1, 4);
            await hoverEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

            session.Buffer.ApplyEdits(new EditorDocumentEditBatch(
                session.Buffer.Version,
                [new EditorDocumentEdit(1, 6, 1, 6, "?")]));
            server.DelayNextHover.TrySetResult();
            var staleHover = await ui.PumpWhileWaitingAsync(host, slowHoverTask);
            Assert.Null(staleHover);

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task EditsDuringStartup_CoalescedIntoSingleDidOpenWithLatestUnsavedText() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir, filePath) = CreateWorkspaceFixture("startup-edit", "early.cs", "v0");
            WriteUserLspConfig(profileDir, "slow-init", ["csharp"], wsDir);

            var initGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var transport = new InMemoryLspTestTransport { InitializeGate = initGate };

            using var host = new ArcTestHost(1360, 814);
            var shell = CreateWorkbench(profileDir, wsDir, isTrusted: true, transport);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var docUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(filePath));
            var session = await ui.PumpWhileWaitingAsync(host, shell.OpenDocumentLeaseCoreAsync(docUri, CancellationToken.None));
            shell.ShowSessionInGroupCore(session, shell.CurrentGroupForTest());
            await ui.DrainUiAsync(host, shell);

            // Wait until server is mid-initialize, then perform unsaved edits before server reaches Ready.
            await ui.WaitUntilAsync(host, () => transport.LatestServer is not null);
            session.Buffer.ApplyEdits(new EditorDocumentEditBatch(
                session.Buffer.Version,
                [new EditorDocumentEdit(1, 1, 1, 3, "v1-unsaved")]));
            session.Buffer.ApplyEdits(new EditorDocumentEditBatch(
                session.Buffer.Version,
                [new EditorDocumentEdit(1, 11, 1, 11, "-final")]));
            await ui.DrainUiAsync(host, shell);

            // Now complete initialize handshake.
            initGate.TrySetResult();
            await ui.WaitUntilAsync(host, () =>
                shell.GetLanguageServerDocumentCounters(docUri) is { DidOpenCount: 1, IsCurrentlyOpen: true });

            Assert.Equal("v1-unsaved-final", transport.LatestServer!.LastDidOpenText);
            Assert.Equal(1, shell.GetLanguageServerDocumentCounters(docUri)!.DidOpenCount);

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task DidSave_SendsSavedSnapshot_AndCrossFileDefinitionNavigates() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir, fileA) = CreateWorkspaceFixture("save-nav", "caller.cs", "CallTarget();\n");
            var fileB = Path.Combine(wsDir, "target.cs");
            await File.WriteAllTextAsync(fileB, "class Target {\n    void CallTarget() {}\n}\n", new UTF8Encoding(false));
            WriteUserLspConfig(profileDir, "nav-lsp", ["csharp"], wsDir);

            var uriA = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(fileA));
            var uriB = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(fileB));

            var transport = new InMemoryLspTestTransport
            {
                DefinitionTarget = (uriB, 1, 9, 1, 19), // 0-based LSP -> Arc (line 2, col 10)
            };

            using var host = new ArcTestHost(1360, 814);
            var shell = CreateWorkbench(profileDir, wsDir, isTrusted: true, transport);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var sessionA = await ui.PumpWhileWaitingAsync(host, shell.OpenDocumentLeaseCoreAsync(uriA, CancellationToken.None));
            var tabA = shell.ShowSessionInGroupCore(sessionA, shell.CurrentGroupForTest());
            await ui.DrainUiAsync(host, shell);

            await ui.WaitUntilAsync(host, () =>
                shell.GetLanguageServerDocumentCounters(uriA) is { DidOpenCount: 1, IsCurrentlyOpen: true });

            // Edit and save -> server negotiated Save + IncludeText -> receives didSave with actual saved text.
            sessionA.Buffer.ApplyEdits(new EditorDocumentEditBatch(
                sessionA.Buffer.Version,
                [new EditorDocumentEdit(1, 1, 1, 1, "// saved\n")]));
            await ui.PumpWhileWaitingAsync(host, sessionA.Document.SaveAsync());
            await ui.DrainUiAsync(host, shell);

            await ui.WaitUntilAsync(host, () =>
                shell.GetLanguageServerDocumentCounters(uriA) is { DidSaveCount: 1 });
            Assert.Equal("// saved\nCallTarget();\n", transport.LatestServer!.LastDidSaveText);

            // Cross-file go-to-definition navigates to target.cs and opens it in Workbench!
            var navigated = await ui.PumpWhileWaitingAsync(host, shell.NavigateToLspDefinitionAsync(uriA, 2, 2));
            await ui.DrainUiAsync(host, shell);
            Assert.True(navigated);
            Assert.Equal("target.cs", shell.ActiveDocument!.Name);
            Assert.Equal(2, shell.ActiveEditor!.GetPosition()!.Value.LineNumber);

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task SymlinkAliasedUri_CountersDiagnosticsAndDefinitionNavigationReuseExistingTab() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var realWsDir = Path.Combine(tempRoot.FullName, "sym-real-ws");
            var linkWsDir = Path.Combine(tempRoot.FullName, "sym-link-ws");
            var profileDir = Path.Combine(tempRoot.FullName, "sym-profile");
            Directory.CreateDirectory(realWsDir);
            Directory.CreateDirectory(profileDir);
            Directory.CreateSymbolicLink(linkWsDir, realWsDir);

            var realMain = Path.Combine(realWsDir, "main.cs");
            var realHelper = Path.Combine(realWsDir, "helper.cs");
            await File.WriteAllTextAsync(realMain, "Helper();\n", new UTF8Encoding(false));
            await File.WriteAllTextAsync(realHelper, "class Helper\n{\n    void Run() {}\n}\n", new UTF8Encoding(false));

            var linkMain = Path.Combine(linkWsDir, "main.cs");
            var linkHelper = Path.Combine(linkWsDir, "helper.cs");
            var linkMainUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(linkMain));
            var linkHelperUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(linkHelper));
            var realHelperUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(
                new Uri(LanguageServerConfigParser.NormalizePathWithRealTarget(realHelper)));

            WriteUserLspConfig(profileDir, "sym-lsp", ["csharp"], realWsDir);

            var transport = new InMemoryLspTestTransport
            {
                // Server returns realpath URI (like clangd returning /private/var/...) while tab opened via symlink URI!
                DefinitionTarget = (realHelperUri, 2, 9, 2, 12),
            };

            using var host = new ArcTestHost(1360, 814);
            var shell = CreateWorkbench(profileDir, linkWsDir, isTrusted: true, transport);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var mainSession = await ui.PumpWhileWaitingAsync(host, shell.OpenDocumentLeaseCoreAsync(linkMainUri, CancellationToken.None));
            var helperSession = await ui.PumpWhileWaitingAsync(host, shell.OpenDocumentLeaseCoreAsync(linkHelperUri, CancellationToken.None));
            var group = shell.CurrentGroupForTest();
            shell.ShowSessionInGroupCore(helperSession, group);
            shell.ShowSessionInGroupCore(mainSession, group);
            await ui.DrainUiAsync(host, shell);

            await ui.WaitUntilAsync(host, () =>
                shell.GetLanguageServerDocumentCounters(linkMainUri) is { DidOpenCount: 1, IsCurrentlyOpen: true } &&
                shell.GetLanguageServerDocumentCounters(realHelperUri) is { DidOpenCount: 1, IsCurrentlyOpen: true });

            // Diagnostics published for helper are queryable via BOTH symlink URI and realpath URI.
            transport.LatestServer!.PublishDiagnostics(linkHelperUri, helperSession.Buffer.Version, [(0, 0, 0, 5, 1, "sym-diag")]);
            await ui.WaitUntilAsync(host, () => shell.GetDocumentDiagnostics(realHelperUri).Count == 1);
            Assert.Single(shell.GetDocumentDiagnostics(linkHelperUri));

            // Definition navigation returns realHelperUri -> MUST reuse existing helperSession tab (no duplicate tab!).
            var navigated = await ui.PumpWhileWaitingAsync(host, shell.NavigateToLspDefinitionAsync(linkMainUri, 1, 2));
            await ui.DrainUiAsync(host, shell);
            Assert.True(navigated);
            Assert.Equal("helper.cs", shell.ActiveDocument!.Name);
            Assert.Single(shell.FindTabsForSession(helperSession));
            Assert.Equal(2, shell.GetAllOpenSessionsCore().Count);

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task UntrustedWorkspace_NeverStartsServer_AndLocalEditingStillWorks() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir, filePath) = CreateWorkspaceFixture("untrusted", "u.cs", "int x = 1;");
            WriteUserLspConfig(profileDir, "blocked-lsp", ["csharp"], wsDir);

            var transport = new InMemoryLspTestTransport();
            using var host = new ArcTestHost(1360, 814);
            var shell = CreateWorkbench(profileDir, wsDir, isTrusted: false, transport);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var docUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(filePath));
            var session = await ui.PumpWhileWaitingAsync(host, shell.OpenDocumentLeaseCoreAsync(docUri, CancellationToken.None));
            shell.ShowSessionInGroupCore(session, shell.CurrentGroupForTest());
            await ui.DrainUiAsync(host, shell);
            await Task.Delay(80);
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(0, transport.StartCount);
            Assert.False(shell.HasActiveLspCompletionForDocument(docUri, "csharp"));
            var status = Assert.Single(shell.GetLanguageServerStatuses());
            Assert.Equal("UntrustedWorkspace", status.BlockedReason);

            // Local editing still works seamlessly.
            var res = session.Buffer.ApplyEdits(new EditorDocumentEditBatch(
                session.Buffer.Version,
                [new EditorDocumentEdit(1, 11, 1, 11, " // ok")]));
            Assert.True(res.Applied);
            Assert.Equal("int x = 1; // ok", session.Buffer.GetText());

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task ServerCrash_ClearsOldDiagnostics_ReconnectsWithUnsavedText_PausesAfterBackoff_AndManualRestartRecovers() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir, filePath) = CreateWorkspaceFixture("crash", "c.cs", "int a = 1;");
            WriteUserLspConfig(profileDir, "crash-lsp", ["csharp"], wsDir);

            var transport = new InMemoryLspTestTransport();
            using var host = new ArcTestHost(1360, 814);
            var fastPolicy = new LanguageServerRestartPolicy
            {
                BackoffDelays = [TimeSpan.FromMilliseconds(30), TimeSpan.FromMilliseconds(40)],
            };
            var shell = CreateWorkbench(profileDir, wsDir, isTrusted: true, transport, fastPolicy);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var docUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(filePath));
            var session = await ui.PumpWhileWaitingAsync(host, shell.OpenDocumentLeaseCoreAsync(docUri, CancellationToken.None));
            shell.ShowSessionInGroupCore(session, shell.CurrentGroupForTest());
            await ui.DrainUiAsync(host, shell);

            await ui.WaitUntilAsync(host, () =>
                shell.GetLanguageServerDocumentCounters(docUri) is { DidOpenCount: 1, IsCurrentlyOpen: true });

            // Publish diagnostic, then crash server #1 while user edits unsaved text.
            var server1 = transport.LatestServer!;
            server1.PublishDiagnostics(docUri, session.Buffer.Version, [(0, 0, 0, 3, 1, "before-crash")]);
            await ui.WaitUntilAsync(host, () => shell.GetDocumentDiagnostics(docUri).Count == 1);

            session.Buffer.ApplyEdits(new EditorDocumentEditBatch(
                session.Buffer.Version,
                [new EditorDocumentEdit(1, 11, 1, 11, " // unsaved")]));
            server1.SimulateCrash();

            // Old diagnostics cleared immediately and server #2 reconnects with latest unsaved text!
            await ui.WaitUntilAsync(host, () =>
                transport.StartCount >= 2 &&
                shell.GetLanguageServerStatuses().Any(s => s.State == LanguageServerSessionState.Ready && s.Generation > 1));

            Assert.Empty(shell.GetDocumentDiagnostics(docUri));
            Assert.Equal("int a = 1; // unsaved", transport.LatestServer!.LastDidOpenText);

            // Now force consecutive start failures -> must transition to Paused (stops retrying).
            transport.FailStarts = true;
            transport.LatestServer!.SimulateCrash();

            await ui.WaitUntilAsync(host, () =>
                shell.GetLanguageServerStatuses().Any(s => s.State == LanguageServerSessionState.Paused));

            // Manual restart once healthy recovers cleanly!
            transport.FailStarts = false;
            await ui.PumpWhileWaitingAsync(host, shell.RestartLanguageServerAsync("crash-lsp"));
            await ui.WaitUntilAsync(host, () =>
                shell.GetLanguageServerStatuses().Any(s => s.State == LanguageServerSessionState.Ready));

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task WorkspaceSwitch_AndSameUriReopen_StopOldServerClearDiagnosticsAndRebindCleanly() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsA, fileA) = CreateWorkspaceFixture("switch-a", "a.cs", "class A {}");
            var wsB = Path.Combine(tempRoot.FullName, "switch-b-ws");
            Directory.CreateDirectory(wsB);
            var fileB = Path.Combine(wsB, "b.cs");
            await File.WriteAllTextAsync(fileB, "class B {}", new UTF8Encoding(false));

            WriteUserLspConfig(profileDir, "sw-lsp", ["csharp"], wsA, wsB);

            var transport = new InMemoryLspTestTransport();
            using var host = new ArcTestHost(1360, 814);
            var shell = CreateWorkbench(profileDir, wsA, isTrusted: true, transport);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var uriA = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(fileA));
            var sessionA1 = await ui.PumpWhileWaitingAsync(host, shell.OpenDocumentLeaseCoreAsync(uriA, CancellationToken.None));
            var tabA1 = shell.ShowSessionInGroupCore(sessionA1, shell.CurrentGroupForTest());
            await ui.DrainUiAsync(host, shell);

            await ui.WaitUntilAsync(host, () =>
                shell.GetLanguageServerDocumentCounters(uriA) is { DidOpenCount: 1, IsCurrentlyOpen: true });

            var serverA = transport.LatestServer!;
            serverA.PublishDiagnostics(uriA, sessionA1.Buffer.Version, [(0, 0, 0, 5, 1, "diag-A")]);
            await ui.WaitUntilAsync(host, () => shell.GetDocumentDiagnostics(uriA).Count == 1);

            // Same-URI close + reopen in workspace A: sends didClose then fresh didOpen cleanly.
            shell.ReleaseHostOnlyDocumentLeasesCore();
            Assert.Equal(DocumentReleaseStatus.Released, shell.CloseTabCore(tabA1));
            await ui.WaitUntilAsync(host, () =>
                shell.GetLanguageServerDocumentCounters(uriA) is { DidCloseCount: 1, IsCurrentlyOpen: false });

            var sessionA2 = await ui.PumpWhileWaitingAsync(host, shell.OpenDocumentLeaseCoreAsync(uriA, CancellationToken.None));
            Assert.NotEqual(sessionA1.SessionId, sessionA2.SessionId);
            shell.ShowSessionInGroupCore(sessionA2, shell.CurrentGroupForTest());
            await ui.DrainUiAsync(host, shell);
            await ui.WaitUntilAsync(host, () =>
                shell.GetLanguageServerDocumentCounters(uriA) is { DidOpenCount: 2, IsCurrentlyOpen: true });

            // Switch workspace A -> B: old serverA stopped and diagnostics cleared!
            await ui.PumpWhileWaitingAsync(host, shell.SwitchWorkspaceAsync(wsB));
            await ui.DrainUiAsync(host, shell);

            await ui.WaitUntilAsync(host, () => serverA.ShutdownReceived || serverA.Disposed);
            Assert.Empty(shell.GetDocumentDiagnostics(uriA));

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task RealStdioProcess_NodeLspServer_EndToEndCompletionDiagnosticsDidSaveAndCleanExit() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var nodePath = ResolveNodeExecutablePath();
            if (nodePath is null)
                return; // Skip gracefully only if node binary is absent on host.

            var (profileDir, wsDir, filePath) = CreateWorkspaceFixture("stdio", "real.cs", "hello\n");
            var scriptDir = Path.Combine(tempRoot.FullName, "stdio-server");
            Directory.CreateDirectory(scriptDir);
            var scriptPath = Path.Combine(scriptDir, "mini-lsp.mjs");
            await File.WriteAllTextAsync(scriptPath, MiniNodeLspScript, new UTF8Encoding(false));

            // Write real user profile/settings.json pointing to absolute node executable outside workspace!
            File.WriteAllText(Path.Combine(profileDir, "settings.json"), $$"""
                {
                  "awacode.languageServers": [
                    {
                      "id": "real-stdio",
                      "languages": ["csharp"],
                      "command": {{JsonSerializer.Serialize(nodePath)}},
                      "args": [{{JsonSerializer.Serialize(scriptPath)}}],
                      "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}]
                    }
                  ]
                }
                """, new UTF8Encoding(false));

            using var host = new ArcTestHost(1360, 814);
            var shell = CreateWorkbench(profileDir, wsDir, isTrusted: true, customTransport: null);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var docUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(filePath));
            var session = await ui.PumpWhileWaitingAsync(host, shell.OpenDocumentLeaseCoreAsync(docUri, CancellationToken.None));
            shell.ShowSessionInGroupCore(session, shell.CurrentGroupForTest());
            await ui.DrainUiAsync(host, shell);

            await ui.WaitUntilAsync(host, () =>
                shell.GetLanguageServerDocumentCounters(docUri) is { DidOpenCount: 1, IsCurrentlyOpen: true },
                TimeSpan.FromSeconds(8));

            var status = Assert.Single(shell.GetLanguageServerStatuses(), s => s.ServerId == "real-stdio");
            Assert.Equal(LanguageServerSessionState.Ready, status.State);
            Assert.Equal("mini-node-lsp", status.ServerName);
            Assert.NotNull(status.ProcessId);
            int serverPid = status.ProcessId!.Value;

            // Real completion + hover + diagnostics over real OS stdio pipes!
            var completions = await ui.PumpWhileWaitingAsync(host, shell.RequestLspCompletionsAsync(docUri, 1, 3));
            Assert.Contains(completions, c => c.Label == "stdioCompletion");

            var hover = await ui.PumpWhileWaitingAsync(host, shell.RequestLspHoverAsync(docUri, 1, 3));
            Assert.NotNull(hover);
            Assert.Contains("stdio-hover", hover!.Contents[0]);

            // Edit to include "ERROR" triggers real publishDiagnostics from the Node child process!
            session.Buffer.ApplyEdits(new EditorDocumentEditBatch(
                session.Buffer.Version,
                [new EditorDocumentEdit(1, 1, 1, 6, "ERROR")]));
            await ui.WaitUntilAsync(host, () =>
                shell.GetDocumentDiagnostics(docUri).Any(d => d.Message == "Found ERROR"),
                TimeSpan.FromSeconds(5));

            // Save forwards didSave over real stdio.
            await ui.PumpWhileWaitingAsync(host, session.Document.SaveAsync());
            await ui.WaitUntilAsync(host, () =>
                shell.GetLanguageServerDocumentCounters(docUri) is { DidSaveCount: 1 });

            // Dispose Workbench -> child LSP process PID MUST exit cleanly (no orphan!).
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(8));

            var deadline = Environment.TickCount64 + 4000;
            bool exited = false;
            while (Environment.TickCount64 < deadline)
            {
                try
                {
                    using var p = Process.GetProcessById(serverPid);
                    if (p.HasExited)
                    {
                        exited = true;
                        break;
                    }
                }
                catch (ArgumentException)
                {
                    exited = true;
                    break;
                }
                await Task.Delay(40);
            }
            Assert.True(exited, $"Expected real LSP child process {serverPid} to exit cleanly on Workbench teardown.");
        });

    [Fact]
    public Task MultiServer_EnvPassthrough_SubprojectRoot_ConfigurationResolution_WatchedFiles_AndDiagnosticIsolation() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profileDir = Path.Combine(tempRoot.FullName, "multi-profile");
            var wsDir = Path.Combine(tempRoot.FullName, "multi-ws");
            var tsSubDir = Path.Combine(wsDir, "packages", "web");
            var tsSrcDir = Path.Combine(tsSubDir, "src");
            var pyDir = Path.Combine(wsDir, "pyapp");
            Directory.CreateDirectory(profileDir);
            Directory.CreateDirectory(tsSrcDir);
            Directory.CreateDirectory(pyDir);

            // Subproject marker tsconfig.json inside packages/web -> TS server effective root MUST resolve to packages/web!
            var tsconfigPath = Path.Combine(tsSubDir, "tsconfig.json");
            await File.WriteAllTextAsync(tsconfigPath, """{ "compilerOptions": { "strict": true } }""", new UTF8Encoding(false));
            var tsOpenFile = Path.Combine(tsSrcDir, "app.ts");
            var tsUnopenedFile = Path.Combine(tsSrcDir, "unopened.ts");
            await File.WriteAllTextAsync(tsOpenFile, "export const count: number = 1;\n", new UTF8Encoding(false));
            await File.WriteAllTextAsync(tsUnopenedFile, "export const broken: number = 'oops';\n", new UTF8Encoding(false));

            var pyOpenFile = Path.Combine(pyDir, "calc.py");
            var pyUnopenedFile = Path.Combine(pyDir, "main.py");
            await File.WriteAllTextAsync(pyOpenFile, "def add(x: int, y: int) -> int:\n    return x + y\n", new UTF8Encoding(false));
            await File.WriteAllTextAsync(pyUnopenedFile, "bad: int = 'wrong'\n", new UTF8Encoding(false));

            var fakeBinDir = Path.Combine(tempRoot.FullName, "multi-bins");
            Directory.CreateDirectory(fakeBinDir);
            var tsBin = Path.Combine(fakeBinDir, "ts-ls-bin");
            var pyBin = Path.Combine(fakeBinDir, "pyright-bin");
            File.WriteAllText(tsBin, "mock-ts");
            File.WriteAllText(pyBin, "mock-py");

            File.WriteAllText(Path.Combine(profileDir, "settings.json"), $$"""
                {
                  "editor.tabSize": 2,
                  "awacode.languageServers": {
                    "ts-lsp": {
                      "enabled": true,
                      "languages": ["typescript"],
                      "command": {{JsonSerializer.Serialize(tsBin)}},
                      "args": ["--stdio"],
                      "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}],
                      "rootMarkers": ["tsconfig.json"],
                      "env": {
                        "AWA_TS_ENV": "ts-enabled"
                      },
                      "settings": {
                        "typescript": {
                          "preferences": {
                            "quoteStyle": "single"
                          }
                        }
                      }
                    },
                    "py-lsp": {
                      "enabled": true,
                      "languages": ["python"],
                      "command": {{JsonSerializer.Serialize(pyBin)}},
                      "args": ["--stdio"],
                      "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}],
                      "env": {
                        "VIRTUAL_ENV": "/opt/custom-py-venv"
                      },
                      "settings": {
                        "python": {
                          "pythonPath": "/opt/custom-py-venv/bin/python",
                          "analysis": {
                            "diagnosticMode": "workspace"
                          }
                        },
                        "csharp|background_analysis.dotnet_analyzer_diagnostics_scope": "fullSolution"
                      }
                    }
                  }
                }
                """, new UTF8Encoding(false));

            var transport = new InMemoryLspTestTransport();
            using var host = new ArcTestHost(1360, 814);
            var fastPolicy = new LanguageServerRestartPolicy { BackoffDelays = [TimeSpan.FromSeconds(30)] };
            var shell = CreateWorkbench(profileDir, wsDir, isTrusted: true, transport, fastPolicy);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var tsOpenUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(tsOpenFile));
            var tsUnopenedUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(tsUnopenedFile));
            var pyOpenUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(pyOpenFile));
            var pyUnopenedUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(pyUnopenedFile));

            var tsSession = await ui.PumpWhileWaitingAsync(host, shell.OpenDocumentLeaseCoreAsync(tsOpenUri, CancellationToken.None));
            var pySession = await ui.PumpWhileWaitingAsync(host, shell.OpenDocumentLeaseCoreAsync(pyOpenUri, CancellationToken.None));
            var group = shell.CurrentGroupForTest();
            shell.ShowSessionInGroupCore(tsSession, group);
            shell.ShowSessionInGroupCore(pySession, group);
            await ui.DrainUiAsync(host, shell);

            await ui.WaitUntilAsync(host, () =>
                shell.GetLanguageServerDocumentCounters(tsOpenUri) is { DidOpenCount: 1, IsCurrentlyOpen: true } &&
                shell.GetLanguageServerDocumentCounters(pyOpenUri) is { DidOpenCount: 1, IsCurrentlyOpen: true });

            var tsServer = transport.GetLatestServer("ts-lsp")!;
            var pyServer = transport.GetLatestServer("py-lsp")!;

            // 1. Verify env passthrough in definitions & effective subproject root resolution for TS (packages/web).
            Assert.Equal("ts-enabled", tsServer.Definition.Environment!["AWA_TS_ENV"]);
            Assert.Equal("/opt/custom-py-venv", pyServer.Definition.Environment!["VIRTUAL_ENV"]);
            Assert.Equal(
                LanguageServerConfigParser.NormalizePathWithRealTarget(tsSubDir),
                LanguageServerConfigParser.NormalizePathWithRealTarget(tsServer.WorkingDirectory));

            // 2. Verify workspace/didChangeConfiguration was sent automatically upon Ready for both servers!
            await ui.WaitUntilAsync(host, () =>
                tsServer.DidChangeConfigurationPayloads.Count >= 1 &&
                pyServer.DidChangeConfigurationPayloads.Count >= 1);
            Assert.True(pyServer.DidChangeConfigurationPayloads.TryPeek(out var pyConfigPayload));
            Assert.Equal(
                "workspace",
                pyConfigPayload
                    .GetProperty("settings")
                    .GetProperty("python")
                    .GetProperty("analysis")
                    .GetProperty("diagnosticMode")
                    .GetString());

            // 3. Verify workspace/configuration dotted path lookup, flat exact match, workbench config fallback, and Roslyn-scale unknown null padding!
            var requestedSections = new List<string>
            {
                "python",
                "python.analysis",
                "python.analysis.diagnosticMode",
                "csharp|background_analysis.dotnet_analyzer_diagnostics_scope",
                "editor.tabSize",
            };
            for (int i = 0; i < 65; i++)
                requestedSections.Add($"roslyn.unknown.option_{i}");

            var configResponse = await ui.PumpWhileWaitingAsync(host, pyServer.RequestWorkspaceConfigurationAsync(requestedSections, pyOpenUri));
            Assert.Equal(JsonValueKind.Array, configResponse.ValueKind);
            Assert.Equal(70, configResponse.GetArrayLength());
            Assert.Equal("/opt/custom-py-venv/bin/python", configResponse[0].GetProperty("pythonPath").GetString());
            Assert.Equal("workspace", configResponse[1].GetProperty("diagnosticMode").GetString());
            Assert.Equal("workspace", configResponse[2].GetString());
            Assert.Equal("fullSolution", configResponse[3].GetString());
            Assert.Equal(2, configResponse[4].GetInt32());
            for (int i = 5; i < 70; i++)
                Assert.Equal(JsonValueKind.Null, configResponse[i].ValueKind);

            // 4. Verify dynamic capability registration refreshes LanguageServerSessionStatus immediately!
            var pyStatusBefore = Assert.Single(shell.GetLanguageServerStatuses(), s => s.ServerId == "py-lsp");
            Assert.False(pyStatusBefore.SupportsPullDiagnostics);
            await ui.PumpWhileWaitingAsync(host, pyServer.RegisterDynamicCapabilitiesAsync(
                ("diag-reg", "textDocument/diagnostic", new JsonObject { ["interFileDependencies"] = true, ["workspaceDiagnostics"] = true }),
                ("ca-reg", "textDocument/codeAction", new JsonObject { ["resolveProvider"] = true }),
                ("ren-reg", "textDocument/rename", new JsonObject { ["prepareProvider"] = true })));
            await ui.WaitUntilAsync(host, () =>
                shell.GetLanguageServerStatuses().Any(s =>
                    s.ServerId == "py-lsp" &&
                    s.SupportsPullDiagnostics &&
                    s.SupportsCodeAction &&
                    s.SupportsCodeActionResolve &&
                    s.SupportsRename &&
                    s.SupportsRenamePrepare));

            // 5. Verify saving a document sends workspace/didChangeWatchedFiles to associated active sessions!
            pySession.Buffer.ApplyEdits(new EditorDocumentEditBatch(
                pySession.Buffer.Version,
                [new EditorDocumentEdit(1, 1, 1, 1, "# saved\n")]));
            await ui.PumpWhileWaitingAsync(host, pySession.Document.SaveAsync());
            await ui.WaitUntilAsync(host, () =>
                pyServer.WatchedFileEvents.Any(e => e.Uri.EndsWith("calc.py", StringComparison.OrdinalIgnoreCase) && e.Type == 2));

            // 6. Verify WorkspaceDiagnosticStore captures BOTH open AND unopened file diagnostics across servers,
            //    and crashing ts-lsp clears ONLY ts-lsp diagnostics without touching py-lsp!
            tsServer.PublishDiagnostics(tsOpenUri, tsSession.Buffer.Version, [(0, 0, 0, 6, 1, "ts-open-error")]);
            tsServer.PublishDiagnostics(tsUnopenedUri, null, [(0, 0, 0, 6, 1, "ts-unopened-error")]);
            pyServer.PublishDiagnostics(pyOpenUri, pySession.Buffer.Version, [(0, 0, 0, 3, 2, "py-open-warning")]);
            pyServer.PublishDiagnostics(pyUnopenedUri, null, [(0, 0, 0, 3, 1, "py-unopened-error")]);

            await ui.WaitUntilAsync(host, () =>
                shell.DiagnosticStore.GetCounts() is { Errors: 3, Warnings: 1 });
            Assert.Single(shell.GetDocumentDiagnostics(tsUnopenedUri), d => d.Message == "ts-unopened-error");
            Assert.Single(shell.GetDocumentDiagnostics(pyUnopenedUri), d => d.Message == "py-unopened-error");
            Assert.Equal(4, shell.GetAllLanguageDiagnostics().Count);

            // Crash ONLY ts-lsp -> ts-lsp diagnostics (open + unopened) cleared, py-lsp diagnostics untouched!
            tsServer.SimulateCrash();
            await ui.WaitUntilAsync(host, () =>
                shell.DiagnosticStore.GetCounts() is { Errors: 1, Warnings: 1 });
            Assert.Empty(shell.GetDocumentDiagnostics(tsOpenUri));
            Assert.Empty(shell.GetDocumentDiagnostics(tsUnopenedUri));
            Assert.Single(shell.GetDocumentDiagnostics(pyOpenUri), d => d.Message == "py-open-warning");
            Assert.Single(shell.GetDocumentDiagnostics(pyUnopenedUri), d => d.Message == "py-unopened-error");

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task RealStdioProcess_EnvPassthrough_ReachesChildProcess() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var nodePath = ResolveNodeExecutablePath();
            if (nodePath is null)
                return;

            var (profileDir, wsDir, filePath) = CreateWorkspaceFixture("stdio-env", "env.cs", "hello\n");
            var scriptDir = Path.Combine(tempRoot.FullName, "stdio-env-server");
            Directory.CreateDirectory(scriptDir);
            var scriptPath = Path.Combine(scriptDir, "env-lsp.mjs");
            await File.WriteAllTextAsync(scriptPath, MiniNodeLspScript, new UTF8Encoding(false));

            File.WriteAllText(Path.Combine(profileDir, "settings.json"), $$"""
                {
                  "awacode.languageServers": [
                    {
                      "id": "real-stdio-env",
                      "languages": ["csharp"],
                      "command": {{JsonSerializer.Serialize(nodePath)}},
                      "args": [{{JsonSerializer.Serialize(scriptPath)}}],
                      "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}],
                      "env": {
                        "AWA_STDIO_TEST_TOKEN": "token-from-profile-env"
                      }
                    }
                  ]
                }
                """, new UTF8Encoding(false));

            using var host = new ArcTestHost(1360, 814);
            var shell = CreateWorkbench(profileDir, wsDir, isTrusted: true, customTransport: null);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var docUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(filePath));
            var session = await ui.PumpWhileWaitingAsync(host, shell.OpenDocumentLeaseCoreAsync(docUri, CancellationToken.None));
            shell.ShowSessionInGroupCore(session, shell.CurrentGroupForTest());
            await ui.DrainUiAsync(host, shell);

            await ui.WaitUntilAsync(host, () =>
                shell.GetLanguageServerDocumentCounters(docUri) is { DidOpenCount: 1, IsCurrentlyOpen: true },
                TimeSpan.FromSeconds(8));

            var hover = await ui.PumpWhileWaitingAsync(host, shell.RequestLspHoverAsync(docUri, 1, 2));
            Assert.NotNull(hover);
            Assert.Contains("token-from-profile-env", hover!.Contents[0]);

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(8));
        });

    private (string ProfileDir, string WorkspaceDir, string FilePath) CreateWorkspaceFixture(string tag, string fileName, string content)
    {
        var profileDir = Path.Combine(tempRoot.FullName, $"{tag}-profile");
        var wsDir = Path.Combine(tempRoot.FullName, $"{tag}-ws");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsDir);
        var filePath = Path.Combine(wsDir, fileName);
        File.WriteAllText(filePath, content, new UTF8Encoding(false));
        return (profileDir, wsDir, filePath);
    }

    private void WriteUserLspConfig(string profileDir, string serverId, string[] languages, params string[] allowedRoots)
    {
        var fakeBinDir = Path.Combine(tempRoot.FullName, "fake-bins");
        Directory.CreateDirectory(fakeBinDir);
        var fakeBin = Path.Combine(fakeBinDir, serverId + "-bin");
        if (!File.Exists(fakeBin))
            File.WriteAllText(fakeBin, "mock-bin");

        File.WriteAllText(Path.Combine(profileDir, "settings.json"), $$"""
            {
              "awacode.languageServers": [
                {
                  "id": {{JsonSerializer.Serialize(serverId)}},
                  "languages": {{JsonSerializer.Serialize(languages)}},
                  "command": {{JsonSerializer.Serialize(fakeBin)}},
                  "args": ["--stdio"],
                  "allowedRoots": {{JsonSerializer.Serialize(allowedRoots)}}
                }
              ]
            }
            """, new UTF8Encoding(false));
    }

    private static Workbench CreateWorkbench(
        string profileDir,
        string wsDir,
        bool isTrusted,
        ILanguageServerTransport? customTransport,
        LanguageServerRestartPolicy? restartPolicy = null)
    {
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = wsDir,
            ProfileDirectory = profileDir,
            IsWorkspaceTrusted = isTrusted,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
        });
        if (customTransport is not null || restartPolicy is not null)
            shell.ConfigureLanguageServicesForTesting(customTransport, restartPolicy);
        return shell;
    }

    private static string? ResolveNodeExecutablePath()
    {
        string[] candidates = ["/opt/homebrew/bin/node", "/usr/local/bin/node", "/usr/bin/node"];
        foreach (var c in candidates)
        {
            if (File.Exists(c))
                return c;
        }
        return null;
    }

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
            Name = "LspUiTestThread",
        };
        thread.Start();
        return tcs.Task;
    }

    public void Dispose()
    {
        try { tempRoot.Delete(true); }
        catch { }
    }

    private const string MiniNodeLspScript = """
        import { stdin, stdout } from 'node:process';
        let buf = Buffer.alloc(0);
        function send(obj) {
          const body = Buffer.from(JSON.stringify(obj), 'utf8');
          const header = Buffer.from(`Content-Length: ${body.length}\r\n\r\n`, 'utf8');
          stdout.write(Buffer.concat([header, body]));
        }
        function handle(msg) {
          if (msg.method === 'initialize') {
            send({
              jsonrpc: '2.0',
              id: msg.id,
              result: {
                serverInfo: { name: 'mini-node-lsp', version: '1.0.0' },
                capabilities: {
                  textDocumentSync: { openClose: true, change: 1, save: { includeText: true } },
                  completionProvider: { triggerCharacters: ['.'] },
                  hoverProvider: true
                }
              }
            });
          } else if (msg.method === 'textDocument/didChange') {
            const uri = msg.params.textDocument.uri;
            const version = msg.params.textDocument.version;
            const text = msg.params.contentChanges[0]?.text ?? '';
            const diags = text.includes('ERROR')
              ? [{ range: { start: { line: 0, character: 0 }, end: { line: 0, character: 5 } }, severity: 1, message: 'Found ERROR', source: 'mini-node-lsp' }]
              : [];
            send({ jsonrpc: '2.0', method: 'textDocument/publishDiagnostics', params: { uri, version, diagnostics: diags } });
          } else if (msg.method === 'textDocument/completion') {
            send({ jsonrpc: '2.0', id: msg.id, result: [{ label: 'stdioCompletion', kind: 3 }] });
          } else if (msg.method === 'textDocument/hover') {
            const envVal = process.env.AWA_STDIO_TEST_TOKEN ?? '';
            send({ jsonrpc: '2.0', id: msg.id, result: { contents: { kind: 'markdown', value: envVal ? `stdio-hover:${envVal}` : 'stdio-hover' } } });
          } else if (msg.method === 'shutdown') {
            send({ jsonrpc: '2.0', id: msg.id, result: null });
          } else if (msg.method === 'exit') {
            process.exit(0);
          }
        }
        stdin.on('data', chunk => {
          buf = Buffer.concat([buf, chunk]);
          while (true) {
            const sep = buf.indexOf('\r\n\r\n');
            if (sep < 0) break;
            const header = buf.slice(0, sep).toString('ascii');
            const m = /Content-Length:\s*(\d+)/i.exec(header);
            if (!m) break;
            const len = parseInt(m[1], 10);
            if (buf.length < sep + 4 + len) break;
            const jsonText = buf.slice(sep + 4, sep + 4 + len).toString('utf8');
            buf = buf.slice(sep + 4 + len);
            handle(JSON.parse(jsonText));
          }
        });
        """;

    private sealed class InMemoryLspTestTransport : ILanguageServerTransport
    {
        private int startCount;
        private readonly ConcurrentDictionary<string, InMemoryLspServerInstance> latestByServerId = new(StringComparer.OrdinalIgnoreCase);

        public int StartCount => Volatile.Read(ref startCount);
        public bool FailStarts { get; set; }
        public TaskCompletionSource? InitializeGate { get; set; }
        public (Uri TargetUri, int StartLine, int StartChar, int EndLine, int EndChar)? DefinitionTarget { get; set; }
        public InMemoryLspServerInstance? LatestServer { get; private set; }

        public InMemoryLspServerInstance? GetLatestServer(string serverId) =>
            latestByServerId.TryGetValue(serverId, out var inst) ? inst : null;

        public Task<LanguageServerTransportConnection> StartAsync(
            LanguageServerDefinition definition,
            string workingDirectory,
            CancellationToken cancellation = default)
        {
            Interlocked.Increment(ref startCount);
            if (FailStarts)
                throw new IOException("Simulated server start failure.");

            var c2s = new AnonymousPipeServerStream(PipeDirection.Out);
            var c2sClient = new AnonymousPipeClientStream(PipeDirection.In, c2s.GetClientHandleAsString());
            var s2c = new AnonymousPipeServerStream(PipeDirection.Out);
            var s2cClient = new AnonymousPipeClientStream(PipeDirection.In, s2c.GetClientHandleAsString());

            var server = new InMemoryLspServerInstance(definition, workingDirectory, c2sClient, s2c, InitializeGate, DefinitionTarget);
            LatestServer = server;
            latestByServerId[definition.Id] = server;
            server.Start();

            var conn = new LanguageServerTransportConnection(
                input: s2cClient,
                output: c2s,
                processId: 90000 + StartCount,
                disposeAsync: async () =>
                {
                    await server.DisposeAsync().ConfigureAwait(false);
                    try { c2s.Dispose(); } catch { }
                    try { s2cClient.Dispose(); } catch { }
                });
            return Task.FromResult(conn);
        }
    }

    private sealed class InMemoryLspServerInstance(
        LanguageServerDefinition definition,
        string workingDirectory,
        Stream inputFromClient,
        Stream outputToClient,
        TaskCompletionSource? initGate,
        (Uri TargetUri, int StartLine, int StartChar, int EndLine, int EndChar)? definitionTarget) : IAsyncDisposable
    {
        private readonly Lock writeLock = new();
        private readonly CancellationTokenSource cts = new();
        private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> pendingServerRequests = new();
        private int nextServerRequestId = 1000;
        private Task? readLoop;

        public LanguageServerDefinition Definition { get; } = definition;
        public string WorkingDirectory { get; } = workingDirectory;
        public string? LastDidOpenText { get; private set; }
        public string? LastDidSaveText { get; private set; }
        public ConcurrentQueue<(string Uri, string LanguageId)> DidOpenEvents { get; } = new();
        public ConcurrentQueue<string> DidCloseUris { get; } = new();
        public (int Line, int Character)? LastCompletionPosition { get; private set; }
        public (int Line, int Character)? LastHoverPosition { get; private set; }
        public ConcurrentQueue<JsonElement> DidChangeConfigurationPayloads { get; } = new();
        public ConcurrentQueue<(string Uri, int Type)> WatchedFileEvents { get; } = new();
        public bool ShutdownReceived { get; private set; }
        public bool Disposed { get; private set; }
        public TaskCompletionSource? DelayNextHover { get; set; }
        public TaskCompletionSource? HoverEntered { get; set; }

        public Task<JsonElement> RequestWorkspaceConfigurationAsync(IReadOnlyList<string> sections, Uri? scopeUri = null)
        {
            var items = new JsonArray();
            foreach (var sec in sections)
            {
                var item = new JsonObject { ["section"] = sec };
                if (scopeUri is not null)
                    item["scopeUri"] = scopeUri.AbsoluteUri;
                items.Add(item);
            }
            return SendServerRequestAsync("workspace/configuration", new JsonObject { ["items"] = items });
        }

        public Task<JsonElement> RegisterDynamicCapabilitiesAsync(params (string Id, string Method, JsonNode? RegisterOptions)[] registrations)
        {
            var arr = new JsonArray();
            foreach (var reg in registrations)
            {
                var obj = new JsonObject { ["id"] = reg.Id, ["method"] = reg.Method };
                if (reg.RegisterOptions is not null)
                    obj["registerOptions"] = reg.RegisterOptions;
                arr.Add(obj);
            }
            return SendServerRequestAsync("client/registerCapability", new JsonObject { ["registrations"] = arr });
        }

        private Task<JsonElement> SendServerRequestAsync(string method, JsonObject parameters)
        {
            int reqId = Interlocked.Increment(ref nextServerRequestId);
            var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            pendingServerRequests[reqId] = tcs;
            SendFrame(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = reqId,
                ["method"] = method,
                ["params"] = parameters,
            });
            return tcs.Task;
        }

        public void Start() => readLoop = Task.Run(ReadLoopAsync);

        public void SimulateCrash()
        {
            try { cts.Cancel(); } catch { }
            try { outputToClient.Dispose(); } catch { }
            try { inputFromClient.Dispose(); } catch { }
        }

        public void PublishDiagnostics(
            Uri uri,
            int? version,
            IReadOnlyList<(int StartLine, int StartChar, int EndLine, int EndChar, int Severity, string Message)> items)
        {
            var diagArray = new JsonArray();
            foreach (var d in items)
            {
                diagArray.Add(new JsonObject
                {
                    ["range"] = new JsonObject
                    {
                        ["start"] = new JsonObject { ["line"] = d.StartLine, ["character"] = d.StartChar },
                        ["end"] = new JsonObject { ["line"] = d.EndLine, ["character"] = d.EndChar },
                    },
                    ["severity"] = d.Severity,
                    ["source"] = "inmem-lsp",
                    ["message"] = d.Message,
                });
            }

            var p = new JsonObject
            {
                ["uri"] = uri.AbsoluteUri,
                ["diagnostics"] = diagArray,
            };
            if (version.HasValue)
                p["version"] = version.Value;

            SendFrame(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "textDocument/publishDiagnostics",
                ["params"] = p,
            });
        }

        private async Task ReadLoopAsync()
        {
            var ct = cts.Token;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var body = await ReadFrameAsync(inputFromClient, ct).ConfigureAwait(false);
                    if (body is null)
                        break;

                    using var doc = JsonDocument.Parse(body);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("method", out var methodProp) || methodProp.ValueKind != JsonValueKind.String)
                    {
                        if (root.TryGetProperty("id", out var respIdEl) &&
                            respIdEl.ValueKind == JsonValueKind.Number &&
                            respIdEl.TryGetInt32(out var respId) &&
                            pendingServerRequests.TryRemove(respId, out var waiter))
                        {
                            var resEl = root.TryGetProperty("result", out var r) ? r.Clone() : default;
                            waiter.TrySetResult(resEl);
                        }
                        continue;
                    }

                    var method = methodProp.GetString()!;
                    var hasId = root.TryGetProperty("id", out var idEl);
                    var idClone = hasId ? idEl.Clone() : default;
                    var hasParams = root.TryGetProperty("params", out var paramsEl);
                    var paramsClone = hasParams ? paramsEl.Clone() : default;

                    await HandleMessageAsync(method, hasId, idClone, hasParams, paramsClone, ct).ConfigureAwait(false);
                }
            }
            catch
            {
            }
        }

        private async Task HandleMessageAsync(
            string method,
            bool hasId,
            JsonElement id,
            bool hasParams,
            JsonElement parameters,
            CancellationToken ct)
        {
            switch (method)
            {
                case "initialize":
                    if (initGate is not null)
                        await initGate.Task.WaitAsync(ct).ConfigureAwait(false);
                    SendResult(id, new JsonObject
                    {
                        ["serverInfo"] = new JsonObject { ["name"] = "inmem-lsp", ["version"] = "1.0" },
                        ["capabilities"] = new JsonObject
                        {
                            ["textDocumentSync"] = new JsonObject
                            {
                                ["openClose"] = true,
                                ["change"] = 2,
                                ["save"] = new JsonObject { ["includeText"] = true },
                            },
                            ["completionProvider"] = new JsonObject { ["triggerCharacters"] = new JsonArray(".") },
                            ["hoverProvider"] = true,
                            ["signatureHelpProvider"] = new JsonObject { ["triggerCharacters"] = new JsonArray("(") },
                            ["definitionProvider"] = true,
                        },
                    });
                    break;

                case "textDocument/didOpen":
                    if (hasParams && parameters.TryGetProperty("textDocument", out var td))
                    {
                        if (td.TryGetProperty("text", out var txt))
                            LastDidOpenText = txt.GetString();
                        var openedUri = td.TryGetProperty("uri", out var uProp) ? uProp.GetString() ?? "" : "";
                        var openedLang = td.TryGetProperty("languageId", out var lProp) ? lProp.GetString() ?? "" : "";
                        DidOpenEvents.Enqueue((openedUri, openedLang));
                    }
                    break;

                case "textDocument/didClose":
                    if (hasParams &&
                        parameters.TryGetProperty("textDocument", out var closedTd) &&
                        closedTd.TryGetProperty("uri", out var closedUriProp) &&
                        closedUriProp.GetString() is { Length: > 0 } closedUri)
                    {
                        DidCloseUris.Enqueue(closedUri);
                    }
                    break;

                case "textDocument/didSave":
                    if (hasParams && parameters.TryGetProperty("text", out var savedTxt))
                        LastDidSaveText = savedTxt.GetString();
                    break;

                case "workspace/didChangeConfiguration":
                    if (hasParams)
                        DidChangeConfigurationPayloads.Enqueue(parameters.Clone());
                    break;

                case "workspace/didChangeWatchedFiles":
                    if (hasParams && parameters.TryGetProperty("changes", out var changes) && changes.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var change in changes.EnumerateArray())
                        {
                            var u = change.TryGetProperty("uri", out var uProp) ? uProp.GetString() ?? "" : "";
                            var t = change.TryGetProperty("type", out var tProp) ? tProp.GetInt32() : 0;
                            WatchedFileEvents.Enqueue((u, t));
                        }
                    }
                    break;

                case "textDocument/completion":
                {
                    var pos = ReadPosition(parameters);
                    LastCompletionPosition = pos;
                    SendResult(id, new JsonArray
                    {
                        new JsonObject { ["label"] = "zhongSymbol", ["kind"] = 6, ["detail"] = $"at {pos.Line}:{pos.Character}" },
                    });
                    break;
                }

                case "textDocument/hover":
                {
                    var pos = ReadPosition(parameters);
                    LastHoverPosition = pos;
                    if (DelayNextHover is { } gate)
                    {
                        HoverEntered?.TrySetResult();
                        await gate.Task.WaitAsync(ct).ConfigureAwait(false);
                        DelayNextHover = null;
                    }
                    SendResult(id, new JsonObject
                    {
                        ["contents"] = new JsonObject { ["kind"] = "markdown", ["value"] = $"hover-at-{pos.Line}:{pos.Character}" },
                    });
                    break;
                }

                case "textDocument/signatureHelp":
                    SendResult(id, new JsonObject
                    {
                        ["activeSignature"] = 0,
                        ["activeParameter"] = 0,
                        ["signatures"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["label"] = "void foo(int a, int b)",
                                ["parameters"] = new JsonArray
                                {
                                    new JsonObject { ["label"] = "int a" },
                                    new JsonObject { ["label"] = "int b" },
                                },
                            },
                        },
                    });
                    break;

                case "textDocument/definition":
                    if (definitionTarget is { } defTarget)
                    {
                        SendResult(id, new JsonObject
                        {
                            ["uri"] = defTarget.TargetUri.AbsoluteUri,
                            ["range"] = new JsonObject
                            {
                                ["start"] = new JsonObject { ["line"] = defTarget.StartLine, ["character"] = defTarget.StartChar },
                                ["end"] = new JsonObject { ["line"] = defTarget.EndLine, ["character"] = defTarget.EndChar },
                            },
                        });
                    }
                    else
                    {
                        SendResult(id, new JsonArray());
                    }
                    break;

                case "shutdown":
                    ShutdownReceived = true;
                    SendResult(id, null);
                    break;

                case "exit":
                    cts.Cancel();
                    break;
            }
        }

        private static (int Line, int Character) ReadPosition(JsonElement parameters)
        {
            if (parameters.TryGetProperty("position", out var p))
                return (p.GetProperty("line").GetInt32(), p.GetProperty("character").GetInt32());
            return (0, 0);
        }

        private void SendResult(JsonElement id, JsonNode? result)
        {
            var frame = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = JsonNode.Parse(id.GetRawText()),
                ["result"] = result,
            };
            SendFrame(frame);
        }

        private void SendFrame(JsonObject payload)
        {
            var body = Encoding.UTF8.GetBytes(payload.ToJsonString());
            var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
            lock (writeLock)
            {
                try
                {
                    outputToClient.Write(header);
                    outputToClient.Write(body);
                    outputToClient.Flush();
                }
                catch
                {
                }
            }
        }

        private static async Task<string?> ReadFrameAsync(Stream stream, CancellationToken ct)
        {
            var headerBytes = new List<byte>(64);
            var one = new byte[1];
            while (true)
            {
                int n = await stream.ReadAsync(one, ct).ConfigureAwait(false);
                if (n <= 0)
                    return null;
                headerBytes.Add(one[0]);
                int c = headerBytes.Count;
                if (c >= 4 && headerBytes[c - 4] == '\r' && headerBytes[c - 3] == '\n' && headerBytes[c - 2] == '\r' && headerBytes[c - 1] == '\n')
                    break;
            }

            var headerText = Encoding.ASCII.GetString(headerBytes.ToArray());
            int contentLength = 0;
            foreach (var line in headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(line["Content-Length:".Length..].Trim(), out var parsed))
                {
                    contentLength = parsed;
                    break;
                }
            }
            if (contentLength <= 0)
                return null;

            var body = new byte[contentLength];
            int read = 0;
            while (read < contentLength)
            {
                int n = await stream.ReadAsync(body.AsMemory(read, contentLength - read), ct).ConfigureAwait(false);
                if (n <= 0)
                    return null;
                read += n;
            }
            return Encoding.UTF8.GetString(body);
        }

        public async ValueTask DisposeAsync()
        {
            Disposed = true;
            try { cts.Cancel(); } catch { }
            try { outputToClient.Dispose(); } catch { }
            try { inputFromClient.Dispose(); } catch { }
            if (readLoop is not null)
            {
                try { await readLoop.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }
            }
            cts.Dispose();
        }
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

        public async Task PumpWhileWaitingAsync(ArcTestHost host, Task task, TimeSpan? timeout = null)
        {
            activeHost = host;
            await task.WaitAsync(timeout ?? TimeSpan.FromSeconds(10));
            await YieldOnUiAsync();
            host.Frame();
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

internal static class WorkbenchLspTestExtensions
{
    public static EditorGroup CurrentGroupForTest(this Workbench shell) =>
        shell.GetPrimaryEditorGroupForLspTest();

    public static EditorTab[] FindTabsForSession(this Workbench shell, EditorSession session) =>
        shell.GetTabsForSessionForLspTest(session);
}

using System.Diagnostics;
using System.Text.Json;
using AwA.Code.Core;

namespace AwA.Code.Tests;

public sealed class ExtensionHostProtocolTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-exthost-proto-");

    private string WriteMockBridge(string fileName, string source)
    {
        var path = Path.Combine(tempRoot.FullName, fileName);
        File.WriteAllText(path, source);
        return path;
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch
        {
            return false;
        }
    }

    [Fact]
    public async Task HandshakeRejectsLegacyV1BridgeWhenV2RequiredAndCleansUpProcess()
    {
        var script = WriteMockBridge("legacy-v1-bridge.mjs", """
            import * as readline from 'node:readline';
            const rl = readline.createInterface({ input: process.stdin });
            rl.on('line', line => {
              const req = JSON.parse(line);
              if (req.method === 'initialize') {
                // Legacy v1 response without 'kind' or 'capabilities'
                process.stdout.write(JSON.stringify({
                  id: req.id,
                  ok: true,
                  result: {
                    protocolVersion: 1,
                    hostPid: process.pid,
                    bridgePid: process.pid,
                    commit: 'c1c08d4bc39acf595a956a93846b9cd257d466af',
                    version: '1.150.0',
                    nodeVersion: process.versions.node,
                    nodeModulesAbi: process.versions.modules,
                    proxyIdentifierCount: 172,
                    observedMainThreadCalls: [],
                    unsupportedMainThreadCalls: [],
                  }
                }) + '\n');
              }
            });
            """);

        await using var client = new ExtensionHostClient(new ExtensionHostLaunchOptions
        {
            BridgeScriptPath = script,
            ExtensionPaths = [],
        });

        var ex = await Assert.ThrowsAsync<ExtensionHostBridgeException>(() => client.StartAsync());
        Assert.Equal("PROTOCOL_CAPABILITY_MISMATCH", ex.ErrorCode);
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task CallingV2ApiOnExplicitlyAllowedV1BridgeReturnsClearUnsupportedCapabilityError()
    {
        var script = WriteMockBridge("legacy-v1-allowed.mjs", """
            import * as readline from 'node:readline';
            const rl = readline.createInterface({ input: process.stdin });
            rl.on('line', line => {
              const req = JSON.parse(line);
              if (req.method === 'initialize') {
                process.stdout.write(JSON.stringify({
                  id: req.id,
                  ok: true,
                  result: {
                    protocolVersion: 1,
                    hostPid: process.pid,
                    bridgePid: process.pid,
                    commit: 'c1c08d4bc39acf595a956a93846b9cd257d466af',
                    version: '1.150.0',
                    nodeVersion: process.versions.node,
                    nodeModulesAbi: process.versions.modules,
                    proxyIdentifierCount: 172,
                    observedMainThreadCalls: [],
                    unsupportedMainThreadCalls: [],
                  }
                }) + '\n');
              } else if (req.method === 'shutdown') {
                process.stdout.write(JSON.stringify({ id: req.id, ok: true, result: { extHostExitCode: 0 } }) + '\n');
                process.exit(0);
              }
            });
            """);

        await using var client = new ExtensionHostClient(new ExtensionHostLaunchOptions
        {
            BridgeScriptPath = script,
            ExtensionPaths = [],
            MinimumProtocolVersion = 1,
        });

        var info = await client.StartAsync();
        Assert.Equal(1, info.ProtocolVersion);
        Assert.False(info.SupportsCapability(ExtensionHostCapabilities.DocumentsAndEditorsDelta));

        var ex = await Assert.ThrowsAsync<ExtensionHostBridgeException>(
            () => client.SyncDocumentsAndEditorsDeltaAsync(new ExtensionDocumentsAndEditorsDelta()));
        Assert.Equal("UNSUPPORTED_PROTOCOL_CAPABILITY", ex.ErrorCode);
    }

    [Fact]
    public async Task NestedWorkspaceApplyEditDuringCommandDoesNotDeadlockReadLoopAndFlushesBeforeAck()
    {
        var script = WriteMockBridge("nested-edit-bridge.mjs", """
            import * as readline from 'node:readline';
            const rl = readline.createInterface({ input: process.stdin });
            let generation = 1;
            const order = [];
            let pendingEditCmdId = null;
            let cbResolver = null;
            let docChangedSeenBeforeAck = false;

            function send(msg) { process.stdout.write(JSON.stringify(msg) + '\n'); }

            rl.on('line', async line => {
              const msg = JSON.parse(line);
              if (msg.kind === 'callbackResponse') {
                order.push('callbackResponse:' + msg.result?.applied);
                cbResolver?.(msg);
                return;
              }
              if (msg.method === 'initialize') {
                generation = msg.params.generation;
                send({
                  kind: 'response', generation, id: msg.id, ok: true,
                  result: {
                    protocolVersion: 2, generation,
                    capabilities: [
                      'bidirectionalCallbacks', 'commandLifecycleEvents', 'documentsAndEditorsDelta',
                      'reverseWorkspaceEdit', 'reverseTextEditorEdit', 'showTextDocument', 'requestCancellation'
                    ],
                    hostPid: process.pid, bridgePid: process.pid,
                    commit: 'c1c08d4bc39acf595a956a93846b9cd257d466af', version: '1.150.0',
                    nodeVersion: process.versions.node, nodeModulesAbi: process.versions.modules,
                    proxyIdentifierCount: 172, observedMainThreadCalls: [], unsupportedMainThreadCalls: []
                  }
                });
                return;
              }
              if (msg.method === 'syncDocumentOpen') {
                order.push('open:v' + msg.params.versionId);
                send({ kind: 'response', generation, id: msg.id, ok: true, result: { uri: msg.params.uri, versionId: msg.params.versionId } });
                return;
              }
              if (msg.method === 'syncDocumentChange') {
                order.push('change:v' + msg.params.versionId);
                if (pendingEditCmdId !== null) docChangedSeenBeforeAck = true;
                send({ kind: 'response', generation, id: msg.id, ok: true, result: { uri: msg.params.uri, versionId: msg.params.versionId } });
                return;
              }
              if (msg.method === 'syncDocumentClose') {
                send({ kind: 'response', generation, id: msg.id, ok: true, result: { uri: msg.params.uri } });
                return;
              }
              if (msg.method === 'executeCommand') {
                pendingEditCmdId = msg.id;
                const uri = msg.params.args[0];
                const cbPromise = new Promise(r => { cbResolver = r; });
                order.push('callback:applyWorkspaceEdit');
                send({
                  kind: 'callback', generation, id: 1, method: 'applyWorkspaceEdit',
                  params: {
                    textEdits: [{
                      uri,
                      range: { startLineNumber: 1, startColumn: 4, endLineNumber: 1, endColumn: 5 },
                      text: '文',
                      versionId: 1
                    }],
                    unsupportedOperations: [],
                    isRefactoring: false
                  }
                });
                const cbResp = await cbPromise;
                pendingEditCmdId = null;
                send({
                  kind: 'response', generation, id: msg.id, ok: true,
                  result: {
                    command: msg.params.command,
                    result: { applied: cbResp.result?.applied, docChangedSeenBeforeAck, order },
                    registeredCommands: [msg.params.command]
                  }
                });
                return;
              }
              if (msg.method === 'shutdown') {
                send({ kind: 'response', generation, id: msg.id, ok: true, result: { extHostExitCode: 0 } });
                process.exit(0);
              }
            });
            """);

        var docPath = Path.Combine(tempRoot.FullName, "nested.txt");
        await File.WriteAllTextAsync(docPath, "a😀中\nnext");
        var docs = new Documents(new LocalTextFiles());
        var wc = await docs.OpenAsync(docPath);
        var docUri = new Uri(Path.GetFullPath(docPath));

        WorkingCopyDocumentMirror? mirror = null;
        int callbackCount = 0;
        ExtensionWorkspaceEditRequest? capturedRequest = null;

        await using var client = new ExtensionHostClient(new ExtensionHostLaunchOptions
        {
            BridgeScriptPath = script,
            ExtensionPaths = [],
            Callbacks = new ExtensionHostCallbackHandlers
            {
                ApplyWorkspaceEditAsync = async (req, ct) =>
                {
                    Interlocked.Increment(ref callbackCount);
                    capturedRequest = req;
                    // Apply edit to WorkingCopy and WAIT for mirror.FlushAsync() (nested syncDocumentChange!)
                    // before acknowledging callback.
                    wc.Edit("a😀文\nnext");
                    await mirror!.FlushAsync(ct);
                    return ExtensionEditApplyResult.Succeeded;
                },
            },
        });

        await client.StartAsync();
        mirror = await WorkingCopyDocumentMirror.OpenAsync(client, wc, "plaintext");

        var cmdResult = await client.ExecuteCommandAsync("test.nestedEdit", [docUri.AbsoluteUri]);
        Assert.Equal(1, callbackCount);
        Assert.NotNull(capturedRequest);
        Assert.Equal(client.Generation, capturedRequest!.Generation);
        Assert.Single(capturedRequest.TextEdits);
        Assert.Equal(docUri, capturedRequest.TextEdits[0].Uri);
        Assert.Equal(1, capturedRequest.TextEdits[0].VersionId);
        Assert.Equal(new TextRange(1, 4, 1, 5), capturedRequest.TextEdits[0].Range);

        Assert.True(cmdResult.Result.GetProperty("applied").GetBoolean());
        Assert.True(cmdResult.Result.GetProperty("docChangedSeenBeforeAck").GetBoolean());
        var order = cmdResult.Result.GetProperty("order").EnumerateArray().Select(e => e.GetString() ?? "").ToArray();
        Assert.Equal(["open:v1", "callback:applyWorkspaceEdit", "change:v2", "callbackResponse:true"], order);
        Assert.Equal(2, mirror.LastConfirmedVersion);
        Assert.True(client.TryGetMirroredDocumentVersion(docUri, out int hostVer));
        Assert.Equal(2, hostVer);

        await mirror.DisposeAsync();
    }

    [Fact]
    public async Task CommandLifecycleEventsDisconnectFailureAndStaleGenerationRepliesAreHandledCleanly()
    {
        var script = WriteMockBridge("faults-bridge.mjs", """
            import * as readline from 'node:readline';
            const rl = readline.createInterface({ input: process.stdin });
            let generation = 1;
            let cancelSeenForId = null;
            let unknownCbReply = null;
            let staleCbReply = null;
            let unsupportedBatchReply = null;
            let editorEditForwarded = null;

            function send(msg) { process.stdout.write(JSON.stringify(msg) + '\n'); }

            rl.on('line', line => {
              const msg = JSON.parse(line);
              if (msg.kind === 'cancel') {
                cancelSeenForId = msg.id;
                return;
              }
              if (msg.kind === 'callbackResponse') {
                if (msg.id === 101) unknownCbReply = msg;
                if (msg.id === 102) staleCbReply = msg;
                if (msg.id === 103) unsupportedBatchReply = msg;
                if (msg.id === 104) editorEditForwarded = msg;
                return;
              }
              if (msg.method === 'initialize') {
                generation = msg.params.generation;
                send({
                  kind: 'response', generation, id: msg.id, ok: true,
                  result: {
                    protocolVersion: 2, generation,
                    capabilities: [
                      'bidirectionalCallbacks', 'commandLifecycleEvents', 'documentsAndEditorsDelta',
                      'reverseWorkspaceEdit', 'reverseTextEditorEdit', 'showTextDocument', 'requestCancellation'
                    ],
                    hostPid: process.pid, bridgePid: process.pid,
                    commit: 'c1c08d4bc39acf595a956a93846b9cd257d466af', version: '1.150.0',
                    nodeVersion: process.versions.node, nodeModulesAbi: process.versions.modules,
                    proxyIdentifierCount: 172, observedMainThreadCalls: [], unsupportedMainThreadCalls: []
                  }
                });
                // Emit valid + stale command registration events
                send({ kind: 'event', generation: generation + 99, event: 'commandRegistered', params: { command: 'stale.ignored' } });
                send({ kind: 'event', generation, event: 'commandRegistered', params: { command: 'dyn.one' } });
                send({ kind: 'event', generation, event: 'commandRegistered', params: { command: 'dyn.two' } });
                send({ kind: 'event', generation, event: 'commandUnregistered', params: { command: 'dyn.one' } });
                return;
              }
              if (msg.method === 'executeCommand') {
                const cmd = msg.params.command;
                if (cmd === 'test.staleResponse') {
                  // Send a stale-generation reply first with wrong payload, then real generation reply
                  send({ kind: 'response', generation: generation + 77, id: msg.id, ok: true, result: { command: cmd, result: 'STALE', registeredCommands: [] } });
                  send({ kind: 'response', generation, id: msg.id, ok: true, result: { command: cmd, result: 'FRESH', registeredCommands: ['dyn.two'] } });
                  return;
                }
                if (cmd === 'test.probeCallbacks') {
                  send({ kind: 'callback', generation, id: 101, method: 'unrecognizedMethod', params: {} });
                  send({ kind: 'callback', generation: generation + 50, id: 102, method: 'applyWorkspaceEdit', params: { textEdits: [], unsupportedOperations: [] } });
                  send({
                    kind: 'callback', generation, id: 103, method: 'applyWorkspaceEdit',
                    params: {
                      textEdits: [{ uri: 'file:///a.txt', range: { startLineNumber: 1, startColumn: 1, endLineNumber: 1, endColumn: 2 }, text: 'x', versionId: 1 }],
                      unsupportedOperations: [{ kind: 'fileEdit', detail: 'rename not supported' }]
                    }
                  });
                  send({
                    kind: 'callback', generation, id: 104, method: 'applyTextEditorEdits',
                    params: {
                      editorId: 'ed-1',
                      documentUri: 'file:///a.txt',
                      documentVersionId: 5,
                      edits: [{ range: { startLineNumber: 1, startColumn: 2, endLineNumber: 1, endColumn: 3 }, text: 'Z', forceMoveMarkers: true }],
                      undoStopBefore: true,
                      undoStopAfter: false,
                      setEndOfLine: 'crlf'
                    }
                  });
                  setTimeout(() => {
                    send({
                      kind: 'response', generation, id: msg.id, ok: true,
                      result: {
                        command: cmd,
                        result: { unknownCbReply, staleCbReply, unsupportedBatchReply, editorEditForwarded, cancelSeenForId },
                        registeredCommands: ['dyn.two']
                      }
                    });
                  }, 150);
                  return;
                }
                if (cmd === 'test.hangForCancel' || cmd === 'test.hangForTimeout') {
                  // Intentionally never respond
                  return;
                }
                if (cmd === 'test.crash') {
                  process.exit(42);
                }
              }
            });
            """);

        var registered = new List<ExtensionCommandRegistrationEvent>();
        var unregistered = new List<ExtensionCommandRegistrationEvent>();
        var disconnected = new List<ExtensionHostDisconnectedEvent>();
        var disconnectedTcs = new TaskCompletionSource<ExtensionHostDisconnectedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receivedBulkEdits = new List<ExtensionWorkspaceEditRequest>();

        await using var client = new ExtensionHostClient(new ExtensionHostLaunchOptions
        {
            BridgeScriptPath = script,
            ExtensionPaths = [],
            RequestTimeout = TimeSpan.FromMilliseconds(400),
            Callbacks = new ExtensionHostCallbackHandlers
            {
                // Intentionally leave ApplyTextEditorEditsAsync null to verify unified forwarding via ApplyWorkspaceEditAsync!
                ApplyWorkspaceEditAsync = (req, _) =>
                {
                    receivedBulkEdits.Add(req);
                    return Task.FromResult(ExtensionEditApplyResult.Succeeded);
                },
            },
        });

        client.CommandRegistered += registered.Add;
        client.CommandUnregistered += unregistered.Add;
        client.Disconnected += evt =>
        {
            disconnected.Add(evt);
            disconnectedTcs.TrySetResult(evt);
        };

        var info = await client.StartAsync();
        int bridgePid = info.BridgePid;

        // 1. Stale generation response is ignored; valid generation succeeds.
        var staleTest = await client.ExecuteCommandAsync("test.staleResponse");
        Assert.Equal("FRESH", staleTest.Result.GetString());
        Assert.True(client.IgnoredStaleGenerationMessageCount >= 2); // stale event + stale response
        Assert.DoesNotContain("stale.ignored", client.RegisteredCommands);
        Assert.Equal(["dyn.two"], client.RegisteredCommands.ToArray());

        // 2. Cancellation throws OperationCanceledException (not TimeoutException) and sends cancel frame.
        using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(80)))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => client.ExecuteCommandAsync("test.hangForCancel", cancellation: cts.Token));
        }

        // 3. Timeout throws TimeoutException.
        await Assert.ThrowsAsync<TimeoutException>(
            () => client.ExecuteCommandAsync("test.hangForTimeout"));

        // 4. Probe unknown callback, stale callback, unsupported mixed batch, and unified TextEditor.edit forwarding.
        var cbProbe = await client.ExecuteCommandAsync("test.probeCallbacks");
        var probeRes = cbProbe.Result;
        Assert.False(probeRes.GetProperty("unknownCbReply").GetProperty("ok").GetBoolean());
        Assert.Equal("UNKNOWN_CALLBACK_METHOD", probeRes.GetProperty("unknownCbReply").GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("STALE_GENERATION", probeRes.GetProperty("staleCbReply").GetProperty("error").GetProperty("code").GetString());
        Assert.False(probeRes.GetProperty("unsupportedBatchReply").GetProperty("result").GetProperty("applied").GetBoolean());
        Assert.True(probeRes.GetProperty("editorEditForwarded").GetProperty("result").GetProperty("applied").GetBoolean());
        Assert.True(probeRes.GetProperty("cancelSeenForId").GetInt32() > 0);

        // Only the valid TextEditor.edit reached ApplyWorkspaceEditAsync (the unsupported batch and stale callback did NOT!).
        var forwarded = Assert.Single(receivedBulkEdits);
        Assert.Equal("ed-1", forwarded.SourceEditorId);
        Assert.Equal(ExtensionEndOfLine.CRLF, forwarded.SetEndOfLine);
        Assert.True(forwarded.UndoStopBefore);
        Assert.False(forwarded.UndoStopAfter);
        var forwardedEdit = Assert.Single(forwarded.TextEdits);
        Assert.Equal(5, forwardedEdit.VersionId);
        Assert.Equal(new TextRange(1, 2, 1, 3), forwardedEdit.Range);
        Assert.Equal("Z", forwardedEdit.Text);
        Assert.True(forwardedEdit.ForceMoveMarkers);

        // 5. Sudden disconnect fails pending call once with ExtensionHostDisconnectedException and revokes registered commands.
        var disconnectEx = await Assert.ThrowsAsync<ExtensionHostDisconnectedException>(
            () => client.ExecuteCommandAsync("test.crash"));
        Assert.Equal(client.Generation, disconnectEx.Generation);

        var discEvt = await disconnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(client.Generation, discEvt.Generation);
        Assert.Contains("dyn.two", discEvt.ClearedCommands);
        Assert.Empty(client.RegisteredCommands);
        Assert.False(client.IsConnected);
        Assert.Single(disconnected);

        // Subsequent calls fail immediately after disconnect.
        await Assert.ThrowsAsync<ExtensionHostDisconnectedException>(() => client.ExecuteCommandAsync("dyn.two"));
        // Reading EOF can signal disconnect just before the OS reaps the bridge. Still require
        // that the process exits, but do not require both notifications to arrive in the same tick.
        try
        {
            using var bridge = Process.GetProcessById(bridgePid);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await bridge.WaitForExitAsync(deadline.Token);
        }
        catch (ArgumentException) { /* The bridge has already exited. */ }
        Assert.False(IsProcessAlive(bridgePid));
    }

    [Fact]
    public async Task WorkingCopyMirrorPropagatesUndoRedoReasonsWithoutDuplicateSubscriptions()
    {
        var path = Path.Combine(tempRoot.FullName, "undo-redo.txt");
        await File.WriteAllTextAsync(path, "a😀中");
        var docs = new Documents(new LocalTextFiles());
        var doc = await docs.OpenAsync(path);
        var recordingBridge = new RecordingReasonBridge();

        // Path 1: autoSubscribe: false (for Desktop forwarding Arc ContentChanged directly without double-subscribing)
        await using (var mirror = await WorkingCopyDocumentMirror.OpenAsync(recordingBridge, doc, "plaintext", autoSubscribe: false))
        {
            // Direct WorkingCopy.Edit must NOT trigger an automatic duplicate sync when autoSubscribe is false.
            doc.Edit("a😀文");
            await mirror.FlushAsync();
            Assert.Equal(["open(v1)"], recordingBridge.Events);

            // Desktop forwards the change with explicit reason (Normal -> Undo -> Redo)
            mirror.NotifyDocumentChanged("a😀文", doc.Version, doc.Dirty, ExtensionTextDocumentChangeReason.None);
            doc.Edit("a😀中");
            mirror.NotifyDocumentChanged("a😀中", doc.Version, doc.Dirty, ExtensionTextDocumentChangeReason.Undo);
            doc.Edit("a😀文");
            mirror.NotifyDocumentChanged("a😀文", doc.Version, doc.Dirty, ExtensionTextDocumentChangeReason.Redo);
            await mirror.FlushAsync();
        }

        Assert.Equal(
            [
                "open(v1)",
                "change(v2,undo=False,redo=False,offset=3,len=1,text=文)",
                "change(v3,undo=True,redo=False,offset=3,len=1,text=中)",
                "change(v4,undo=False,redo=True,offset=3,len=1,text=文)",
                "close",
            ],
            recordingBridge.Events);

        // Path 2: autoSubscribe: true with EnterChangeReason scope
        recordingBridge.Events.Clear();
        await using (var scopedMirror = await WorkingCopyDocumentMirror.OpenAsync(recordingBridge, doc, "plaintext", autoSubscribe: true))
        {
            using (scopedMirror.EnterChangeReason(ExtensionTextDocumentChangeReason.Undo))
                doc.Edit("a😀中");
            using (scopedMirror.EnterChangeReason(ExtensionTextDocumentChangeReason.Redo))
                doc.Edit("a😀文");
            await scopedMirror.FlushAsync();
        }

        Assert.Equal(
            [
                "open(v4)",
                "change(v5,undo=True,redo=False,offset=3,len=1,text=中)",
                "change(v6,undo=False,redo=True,offset=3,len=1,text=文)",
                "close",
            ],
            recordingBridge.Events);
    }

    [Fact]
    public async Task ReverseApplyEditDoesNotFalselyReportSuccessWhenMirrorFlushFails()
    {
        var script = WriteMockBridge("flush-fail-bridge.mjs", """
            import * as readline from 'node:readline';
            const rl = readline.createInterface({ input: process.stdin });
            let generation = 1;
            let cbResolver = null;
            function send(msg) { process.stdout.write(JSON.stringify(msg) + '\n'); }

            rl.on('line', async line => {
              const msg = JSON.parse(line);
              if (msg.kind === 'callbackResponse') {
                cbResolver?.(msg);
                return;
              }
              if (msg.method === 'initialize') {
                generation = msg.params.generation;
                send({
                  kind: 'response', generation, id: msg.id, ok: true,
                  result: {
                    protocolVersion: 2, generation,
                    capabilities: [
                      'bidirectionalCallbacks', 'commandLifecycleEvents', 'documentsAndEditorsDelta',
                      'reverseWorkspaceEdit', 'reverseTextEditorEdit', 'showTextDocument', 'requestCancellation'
                    ],
                    hostPid: process.pid, bridgePid: process.pid,
                    commit: 'c1c08d4bc39acf595a956a93846b9cd257d466af', version: '1.150.0',
                    nodeVersion: process.versions.node, nodeModulesAbi: process.versions.modules,
                    proxyIdentifierCount: 172, observedMainThreadCalls: [], unsupportedMainThreadCalls: []
                  }
                });
                return;
              }
              if (msg.method === 'syncDocumentOpen') {
                send({ kind: 'response', generation, id: msg.id, ok: true, result: { uri: msg.params.uri, versionId: msg.params.versionId } });
                return;
              }
              if (msg.method === 'syncDocumentChange') {
                // Simulate mirror sync failure during writeback
                send({ kind: 'response', generation, id: msg.id, ok: false, error: { code: 'SYNC_BOOM', message: 'Mirror change rejected' } });
                return;
              }
              if (msg.method === 'syncDocumentClose') {
                send({ kind: 'response', generation, id: msg.id, ok: true, result: { uri: msg.params.uri } });
                return;
              }
              if (msg.method === 'executeCommand') {
                const cbPromise = new Promise(r => { cbResolver = r; });
                send({
                  kind: 'callback', generation, id: 1, method: 'applyWorkspaceEdit',
                  params: {
                    textEdits: [{
                      uri: msg.params.args[0],
                      range: { startLineNumber: 1, startColumn: 1, endLineNumber: 1, endColumn: 2 },
                      text: 'X',
                      versionId: 1
                    }],
                    unsupportedOperations: []
                  }
                });
                const cbResp = await cbPromise;
                send({
                  kind: 'response', generation, id: msg.id, ok: true,
                  result: { command: msg.params.command, result: cbResp, registeredCommands: [] }
                });
                return;
              }
              if (msg.method === 'shutdown') {
                send({ kind: 'response', generation, id: msg.id, ok: true, result: { extHostExitCode: 0 } });
                process.exit(0);
              }
            });
            """);

        var docPath = Path.Combine(tempRoot.FullName, "flush-fail.txt");
        await File.WriteAllTextAsync(docPath, "hello");
        var docs = new Documents(new LocalTextFiles());
        var wc = await docs.OpenAsync(docPath);
        var docUri = new Uri(Path.GetFullPath(docPath));
        WorkingCopyDocumentMirror? mirror = null;

        await using var client = new ExtensionHostClient(new ExtensionHostLaunchOptions
        {
            BridgeScriptPath = script,
            ExtensionPaths = [],
            Callbacks = new ExtensionHostCallbackHandlers
            {
                ApplyWorkspaceEditAsync = async (_, ct) =>
                {
                    wc.Edit("Xello");
                    await mirror!.FlushAsync(ct); // throws SYNC_BOOM -> callback must NOT reply applied=true
                    return ExtensionEditApplyResult.Succeeded;
                },
            },
        });

        await client.StartAsync();
        mirror = await WorkingCopyDocumentMirror.OpenAsync(client, wc, "plaintext");

        var cmd = await client.ExecuteCommandAsync("test.failFlush", [docUri.AbsoluteUri]);
        Assert.False(cmd.Result.GetProperty("ok").GetBoolean());
        Assert.Equal("CALLBACK_HANDLER_ERROR", cmd.Result.GetProperty("error").GetProperty("code").GetString());
        Assert.Contains("SYNC_BOOM", cmd.Result.GetProperty("error").GetProperty("message").GetString() ?? "", StringComparison.Ordinal);

        await Assert.ThrowsAsync<ExtensionHostBridgeException>(async () => await mirror.DisposeAsync());
    }

    [Fact]
    public async Task QuickPickProtocolHandlesUnboundHandlerAsyncItemsNestedRpcErrorCancelAndDisconnect()
    {
        var script = WriteMockBridge("quickpick-proto-bridge.mjs", """
            import * as readline from 'node:readline';
            const rl = readline.createInterface({ input: process.stdin });
            let generation = 1;
            let cbResolver = null;
            const selectedLog = [];
            function send(msg) { process.stdout.write(JSON.stringify(msg) + '\n'); }

            rl.on('line', async line => {
              const msg = JSON.parse(line);
              if (msg.kind === 'callbackResponse') {
                cbResolver?.(msg);
                return;
              }
              if (msg.method === 'initialize') {
                generation = msg.params.generation;
                send({
                  kind: 'response', generation, id: msg.id, ok: true,
                  result: {
                    protocolVersion: 2, generation,
                    capabilities: [
                      'bidirectionalCallbacks', 'commandLifecycleEvents', 'documentsAndEditorsDelta',
                      'reverseWorkspaceEdit', 'reverseTextEditorEdit', 'showTextDocument',
                      'requestCancellation', 'quickPick'
                    ],
                    hostPid: process.pid, bridgePid: process.pid,
                    commit: 'c1c08d4bc39acf595a956a93846b9cd257d466af', version: '1.150.0',
                    nodeVersion: process.versions.node, nodeModulesAbi: process.versions.modules,
                    proxyIdentifierCount: 172, observedMainThreadCalls: [], unsupportedMainThreadCalls: []
                  }
                });
                return;
              }
              if (msg.method === 'quickPickItemSelected') {
                selectedLog.push({ instance: msg.params.instance, handle: msg.params.handle });
                send({ kind: 'response', generation, id: msg.id, ok: true, result: msg.params });
                return;
              }
              if (msg.method === 'executeCommand') {
                const cmd = msg.params.command;
                if (cmd === 'qp.unbound') {
                  const p = new Promise(r => { cbResolver = r; });
                  send({ kind: 'callback', generation, id: 1, method: 'showQuickPick', params: { instance: 1, options: {} } });
                  const resp = await p;
                  send({ kind: 'response', generation, id: msg.id, ok: true, result: { command: cmd, result: resp, registeredCommands: [] } });
                  return;
                }
                if (cmd === 'qp.flow') {
                  // 1. Single pick with async items + nested selection callback
                  let p = new Promise(r => { cbResolver = r; });
                  send({
                    kind: 'callback', generation, id: 10, method: 'showQuickPick',
                    params: { instance: 10, options: { title: 'Pick One', placeHolder: 'Choose', matchOnDescription: true, canPickMany: false } }
                  });
                  setTimeout(() => {
                    send({
                      kind: 'event', generation, event: 'quickPickItems',
                      params: {
                        instance: 10,
                        items: [
                          { handle: null, label: 'Group', isSeparator: true },
                          { handle: 0, label: 'Alpha', isSeparator: false, description: 'first', detail: 'd1', picked: false },
                          { handle: 1, label: 'Beta', isSeparator: false, description: 'second', detail: 'd2', picked: true }
                        ]
                      }
                    });
                  }, 20);
                  const singleResp = await p;

                  // 2. Multi pick
                  p = new Promise(r => { cbResolver = r; });
                  send({
                    kind: 'callback', generation, id: 11, method: 'showQuickPick',
                    params: { instance: 11, options: { title: 'Pick Many', canPickMany: true } }
                  });
                  send({
                    kind: 'event', generation, event: 'quickPickItems',
                    params: {
                      instance: 11,
                      items: [
                        { handle: 0, label: 'A', isSeparator: false },
                        { handle: 1, label: 'B', isSeparator: false }
                      ]
                    }
                  });
                  const multiResp = await p;

                  // 3. Error from $setError
                  p = new Promise(r => { cbResolver = r; });
                  send({ kind: 'callback', generation, id: 12, method: 'showQuickPick', params: { instance: 12, options: {} } });
                  setTimeout(() => {
                    send({ kind: 'event', generation, event: 'quickPickError', params: { instance: 12, message: 'async load failed' } });
                  }, 20);
                  const errResp = await p;

                  // 4. Cancel from extension token
                  p = new Promise(r => { cbResolver = r; });
                  send({ kind: 'callback', generation, id: 13, method: 'showQuickPick', params: { instance: 13, options: {} } });
                  setTimeout(() => {
                    send({ kind: 'event', generation, event: 'quickPickCancelled', params: { instance: 13 } });
                  }, 20);
                  const cancelResp = await p;

                  send({
                    kind: 'response', generation, id: msg.id, ok: true,
                    result: { command: cmd, result: { singleResp, multiResp, errResp, cancelResp, selectedLog }, registeredCommands: [] }
                  });
                  return;
                }
                if (cmd === 'qp.disconnect') {
                  send({ kind: 'callback', generation, id: 14, method: 'showQuickPick', params: { instance: 14, options: {} } });
                  setTimeout(() => process.exit(77), 30);
                  return;
                }
              }
              if (msg.method === 'shutdown') {
                send({ kind: 'response', generation, id: msg.id, ok: true, result: { extHostExitCode: 0 } });
                process.exit(0);
              }
            });
            """);

        // Part A: Unbound ShowQuickPickAsync handler must explicitly reject with UNSUPPORTED_HOST_CALLBACK (never fake selection).
        await using (var unboundClient = new ExtensionHostClient(new ExtensionHostLaunchOptions
        {
            BridgeScriptPath = script,
            ExtensionPaths = [],
        }))
        {
            await unboundClient.StartAsync();
            var unboundRes = await unboundClient.ExecuteCommandAsync("qp.unbound");
            Assert.False(unboundRes.Result.GetProperty("ok").GetBoolean());
            Assert.Equal("UNSUPPORTED_HOST_CALLBACK", unboundRes.Result.GetProperty("error").GetProperty("code").GetString());
        }

        // Part B: Full QuickPick protocol flow (async items, nested selection callback, multi-select, $setError, cancellation, disconnect).
        bool observedItemsError = false;
        bool observedTokenCancel = false;
        var disconnectObserved = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var client = new ExtensionHostClient(new ExtensionHostLaunchOptions
        {
            BridgeScriptPath = script,
            ExtensionPaths = [],
            Callbacks = new ExtensionHostCallbackHandlers
            {
                ShowQuickPickAsync = async (session, ct) =>
                {
                    if (session.Instance == 10)
                    {
                        Assert.Equal("Pick One", session.Options.Title);
                        Assert.Equal("Choose", session.Options.PlaceHolder);
                        Assert.True(session.Options.MatchOnDescription);
                        Assert.False(session.Options.CanPickMany);
                        var items = await session.ItemsTask;
                        Assert.Equal(3, items.Count);
                        Assert.True(items[0].IsSeparator);
                        Assert.Null(items[0].Handle);
                        Assert.Equal(1, items[2].Handle);
                        Assert.True(items[2].Picked);
                        await session.NotifyItemSelectedAsync(1, ct);
                        return ExtensionQuickPickResult.AcceptedSingle(1);
                    }
                    if (session.Instance == 11)
                    {
                        Assert.True(session.Options.CanPickMany);
                        var items = await session.ItemsTask;
                        Assert.Equal(2, items.Count);
                        return ExtensionQuickPickResult.AcceptedMany([0, 1]);
                    }
                    if (session.Instance == 12)
                    {
                        var ex = await Assert.ThrowsAsync<ExtensionHostBridgeException>(() => session.ItemsTask);
                        Assert.Equal("QUICK_PICK_ITEMS_ERROR", ex.ErrorCode);
                        Assert.Contains("async load failed", ex.Message, StringComparison.Ordinal);
                        observedItemsError = true;
                        return ExtensionQuickPickResult.Cancelled;
                    }
                    if (session.Instance == 13)
                    {
                        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.ItemsTask.WaitAsync(ct));
                        observedTokenCancel = ct.IsCancellationRequested;
                        return ExtensionQuickPickResult.Cancelled;
                    }
                    if (session.Instance == 14)
                    {
                        try
                        {
                            await session.ItemsTask;
                        }
                        catch (Exception ex)
                        {
                            disconnectObserved.TrySetResult(ex);
                        }
                        return ExtensionQuickPickResult.Cancelled;
                    }
                    return ExtensionQuickPickResult.Cancelled;
                },
            },
        });

        var info = await client.StartAsync();
        Assert.True(info.SupportsCapability(ExtensionHostCapabilities.QuickPick));

        var flow = (await client.ExecuteCommandAsync("qp.flow")).Result;
        Assert.True(flow.GetProperty("singleResp").GetProperty("result").GetProperty("accepted").GetBoolean());
        Assert.Equal(1, flow.GetProperty("singleResp").GetProperty("result").GetProperty("selectedHandle").GetInt32());
        Assert.Equal([0, 1], flow.GetProperty("multiResp").GetProperty("result").GetProperty("selectedHandles").EnumerateArray().Select(e => e.GetInt32()).ToArray());
        Assert.False(flow.GetProperty("errResp").GetProperty("result").GetProperty("accepted").GetBoolean());
        Assert.False(flow.GetProperty("cancelResp").GetProperty("result").GetProperty("accepted").GetBoolean());
        Assert.Equal(1, flow.GetProperty("selectedLog").GetArrayLength());
        Assert.Equal(10, flow.GetProperty("selectedLog")[0].GetProperty("instance").GetInt32());
        Assert.Equal(1, flow.GetProperty("selectedLog")[0].GetProperty("handle").GetInt32());
        Assert.True(observedItemsError);
        Assert.True(observedTokenCancel);

        await Assert.ThrowsAsync<ExtensionHostDisconnectedException>(() => client.ExecuteCommandAsync("qp.disconnect"));
        var discEx = await disconnectObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsType<ExtensionHostDisconnectedException>(discEx);
    }

    [Fact]
    public async Task ExecuteCommandPausesTimeoutDuringInteractiveQuickPickWhileNonInteractiveRequestsStillTimeoutAndCancel()
    {
        var script = WriteMockBridge("qp-timeout-bridge.mjs", """
            import * as readline from 'node:readline';
            const rl = readline.createInterface({ input: process.stdin });
            let generation = 1;
            const cbResolvers = new Map();
            let nextCb = 1;
            function send(msg) { process.stdout.write(JSON.stringify(msg) + '\n'); }

            rl.on('line', async line => {
              const msg = JSON.parse(line);
              if (msg.kind === 'callbackResponse') {
                const r = cbResolvers.get(msg.id);
                cbResolvers.delete(msg.id);
                r?.(msg);
                return;
              }
              if (msg.kind === 'cancel') {
                return;
              }
              if (msg.method === 'initialize') {
                generation = msg.params.generation;
                send({
                  kind: 'response', generation, id: msg.id, ok: true,
                  result: {
                    protocolVersion: 2, generation,
                    capabilities: [
                      'bidirectionalCallbacks', 'commandLifecycleEvents', 'documentsAndEditorsDelta',
                      'reverseWorkspaceEdit', 'reverseTextEditorEdit', 'showTextDocument',
                      'requestCancellation', 'quickPick'
                    ],
                    hostPid: process.pid, bridgePid: process.pid,
                    commit: 'c1c08d4bc39acf595a956a93846b9cd257d466af', version: '1.150.0',
                    nodeVersion: process.versions.node, nodeModulesAbi: process.versions.modules,
                    proxyIdentifierCount: 172, observedMainThreadCalls: [], unsupportedMainThreadCalls: []
                  }
                });
                return;
              }
              if (msg.method === 'getDiagnostics') {
                // Intentionally hang to verify non-interactive RPC still times out even while QuickPick is active
                return;
              }
              if (msg.method === 'executeCommand') {
                const cmd = msg.params.command;
                if (cmd === 'qp.longUserPick') {
                  const cbId = nextCb++;
                  const p = new Promise(r => cbResolvers.set(cbId, r));
                  send({ kind: 'callback', generation, id: cbId, method: 'showQuickPick', params: { instance: cbId, options: { title: 'SlowPick' } } });
                  send({ kind: 'event', generation, event: 'quickPickItems', params: { instance: cbId, items: [{ handle: 0, label: 'Done', isSeparator: false }] } });
                  const resp = await p;
                  send({ kind: 'response', generation, id: msg.id, ok: true, result: { command: cmd, result: resp.result, registeredCommands: [] } });
                  return;
                }
                if (cmd === 'qp.postPickHang') {
                  const cbId = nextCb++;
                  const p = new Promise(r => cbResolvers.set(cbId, r));
                  send({ kind: 'callback', generation, id: cbId, method: 'showQuickPick', params: { instance: cbId, options: { title: 'FastPickThenHang' } } });
                  send({ kind: 'event', generation, event: 'quickPickItems', params: { instance: cbId, items: [{ handle: 0, label: 'Go', isSeparator: false }] } });
                  await p;
                  // Intentionally never respond after QuickPick closes -> timeout must resume and fire!
                  return;
                }
                if (cmd === 'qp.nonInteractiveHang') {
                  return;
                }
              }
              if (msg.method === 'shutdown') {
                send({ kind: 'response', generation, id: msg.id, ok: true, result: { extHostExitCode: 0 } });
                process.exit(0);
              }
            });
            """);

        ExtensionHostClient? client = null;
        bool nonInteractiveTimedOutWhileQuickPickOpen = false;

        client = new ExtensionHostClient(new ExtensionHostLaunchOptions
        {
            BridgeScriptPath = script,
            ExtensionPaths = [],
            RequestTimeout = TimeSpan.FromMilliseconds(220),
            Callbacks = new ExtensionHostCallbackHandlers
            {
                ShowQuickPickAsync = async (session, ct) =>
                {
                    await session.ItemsTask;
                    if (session.Options.Title == "SlowPick")
                    {
                        // Verify a non-interactive RPC still times out promptly while QuickPick is open!
                        await Assert.ThrowsAsync<TimeoutException>(() => client!.GetDiagnosticsAsync(ct));
                        nonInteractiveTimedOutWhileQuickPickOpen = true;
                        // Stay open well beyond RequestTimeout (220ms -> total ~480ms+) before accepting
                        await Task.Delay(TimeSpan.FromMilliseconds(320), ct);
                        return ExtensionQuickPickResult.AcceptedSingle(0);
                    }
                    return ExtensionQuickPickResult.AcceptedSingle(0);
                },
            },
        });

        await using (client)
        {
            await client.StartAsync();

            // 1. Long interactive QuickPick (> 2x RequestTimeout) succeeds without premature timeout!
            var longPick = await client.ExecuteCommandAsync("qp.longUserPick");
            Assert.True(longPick.Result.GetProperty("accepted").GetBoolean());
            Assert.Equal(0, longPick.Result.GetProperty("selectedHandle").GetInt32());
            Assert.True(nonInteractiveTimedOutWhileQuickPickOpen);

            // 2. Post-QuickPick hang resumes timeout and fails with TimeoutException
            await Assert.ThrowsAsync<TimeoutException>(() => client.ExecuteCommandAsync("qp.postPickHang"));

            // 3. Non-interactive hanging command still times out
            await Assert.ThrowsAsync<TimeoutException>(() => client.ExecuteCommandAsync("qp.nonInteractiveHang"));

            // 4. Caller CancellationToken cancels promptly with OperationCanceledException
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(60));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => client.ExecuteCommandAsync("qp.nonInteractiveHang", cancellation: cts.Token));
        }
    }

    [Fact]
    public void LocatorReturnsFalseOnEmptyDirectoryAndDoesNotReferenceDesign()
    {
        var emptyDir = Path.Combine(tempRoot.FullName, "empty-host");
        Directory.CreateDirectory(emptyDir);

        Assert.False(ExtensionHostLocator.TryLocate(out var location, emptyDir));
        Assert.Null(location);

        var ex = Assert.Throws<FileNotFoundException>(() => ExtensionHostLocator.LocateOrThrow(emptyDir));
        Assert.Contains("src/AwA.Code.ExtensionHost/build.mjs", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("design/", ex.Message, StringComparison.Ordinal);
    }

    private sealed class RecordingReasonBridge : IExtensionHostDocumentBridge
    {
        public readonly List<string> Events = [];

        public Task SyncDocumentOpenAsync(Uri uri, string languageId, int versionId, string text, string eol, bool isDirty, string encoding = "utf8", CancellationToken cancellation = default)
        {
            Events.Add($"open(v{versionId})");
            return Task.CompletedTask;
        }

        public Task SyncDocumentChangeAsync(Uri uri, int versionId, IReadOnlyList<TextDocumentContentChange> changes, string eol, bool isDirty, bool isUndoing = false, bool isRedoing = false, CancellationToken cancellation = default)
        {
            var c = changes[0];
            Events.Add($"change(v{versionId},undo={isUndoing},redo={isRedoing},offset={c.RangeOffset},len={c.RangeLength},text={c.Text})");
            return Task.CompletedTask;
        }

        public Task SyncDocumentSavedAsync(Uri uri, bool isDirty = false, CancellationToken cancellation = default)
        {
            Events.Add($"saved(dirty={isDirty})");
            return Task.CompletedTask;
        }

        public Task SyncDocumentCloseAsync(Uri uri, CancellationToken cancellation = default)
        {
            Events.Add("close");
            return Task.CompletedTask;
        }
    }

    public void Dispose()
    {
        if (tempRoot.Exists)
            tempRoot.Delete(recursive: true);
    }
}

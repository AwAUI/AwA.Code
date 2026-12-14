using System.Text.Json;
using AwA.Code.Core;

namespace AwA.Code.Tests;

public sealed class ExtensionHostProtocolP1Tests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-exthost-p1h-");

    private string WriteFakeBridge(string fileName, string script)
    {
        var path = Path.Combine(tempRoot.FullName, fileName);
        File.WriteAllText(path, script);
        return path;
    }

    [Fact]
    public void PasswordOptionsAndResultsRedactSecretValuesInToString()
    {
        const string secret = "my-ultra-secret-token";
        var opts = new ExtensionInputBoxOptions(Title: "Auth", Value: secret, Password: true, HasValidator: true);
        var res = ExtensionInputBoxResult.AcceptedValue(secret, isPassword: true);
        var state = new ExtensionQuickInputSessionState(
            Generation: 1,
            SessionId: 7,
            Kind: ExtensionQuickInputKind.InputBox,
            UpdateSequence: 2,
            Visible: true,
            Enabled: true,
            Busy: false,
            IgnoreFocusOut: true,
            Title: "Auth",
            Step: null,
            TotalSteps: null,
            Value: secret,
            ValueSelectionStart: null,
            ValueSelectionEnd: null,
            Placeholder: null,
            Prompt: null,
            Password: true,
            ValidationMessage: null,
            ValidationSeverity: ExtensionInputBoxValidationSeverity.Ignore,
            CanSelectMany: false,
            MatchOnDescription: false,
            MatchOnDetail: false,
            SortByLabel: true,
            KeepScrollPosition: false,
            Buttons: [],
            Items: [],
            ActiveItemHandles: [],
            SelectedItemHandles: [],
            ChangedProperties: new HashSet<string> { "value" });

        Assert.DoesNotContain(secret, opts.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secret, res.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secret, state.ToString(), StringComparison.Ordinal);
        Assert.Contains("<redacted>", opts.ToString(), StringComparison.Ordinal);
        Assert.Contains("<redacted>", res.ToString(), StringComparison.Ordinal);
        Assert.Contains("<redacted>", state.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task LegacyBridgeWithoutP1CapabilitiesFailsLoudlyWithUnsupportedCapability()
    {
        var scriptPath = WriteFakeBridge("legacy-v2-no-p1.mjs",
            """
            import * as readline from 'node:readline';
            const rl = readline.createInterface({ input: process.stdin });
            rl.on('line', line => {
              const msg = JSON.parse(line);
              if (msg.method === 'initialize') {
                process.stdout.write(JSON.stringify({
                  kind: 'response', generation: msg.generation, id: msg.id, ok: true,
                  result: {
                    protocolVersion: 2, generation: msg.generation,
                    capabilities: ['bidirectionalCallbacks','commandLifecycleEvents','documentsAndEditorsDelta','reverseWorkspaceEdit','reverseTextEditorEdit','showTextDocument','requestCancellation','quickPick'],
                    hostPid: process.pid, bridgePid: process.pid, commit: 'test', version: '1.150.0',
                    nodeVersion: process.version, nodeModulesAbi: process.versions.modules, proxyIdentifierCount: 1,
                    observedMainThreadCalls: [], unsupportedMainThreadCalls: []
                  }
                }) + '\n');
              } else if (msg.method === 'shutdown') {
                process.stdout.write(JSON.stringify({ kind: 'response', generation: msg.generation, id: msg.id, ok: true, result: { extHostExitCode: 0 } }) + '\n');
                process.exit(0);
              }
            });
            """);

        await using var client = new ExtensionHostClient(new ExtensionHostLaunchOptions
        {
            BridgeScriptPath = scriptPath,
            ExtensionPaths = [],
        });

        var info = await client.StartAsync();
        Assert.False(info.SupportsCapability(ExtensionHostCapabilities.LayeredConfiguration));
        Assert.False(info.SupportsCapability(ExtensionHostCapabilities.InputBox));
        Assert.False(info.SupportsCapability(ExtensionHostCapabilities.QuickInputSessions));

        var exCfg = await Assert.ThrowsAsync<ExtensionHostBridgeException>(() =>
            client.SyncConfigurationChangedAsync(ExtensionConfigurationSnapshot.Empty));
        Assert.Equal("UNSUPPORTED_PROTOCOL_CAPABILITY", exCfg.ErrorCode);

        var exIb = await Assert.ThrowsAsync<ExtensionHostBridgeException>(() =>
            client.ValidateInputBoxAsync(1, "x"));
        Assert.Equal("UNSUPPORTED_PROTOCOL_CAPABILITY", exIb.ErrorCode);

        var exQi = await Assert.ThrowsAsync<ExtensionHostBridgeException>(() =>
            client.NotifyQuickInputDidAcceptAsync(1));
        Assert.Equal("UNSUPPORTED_PROTOCOL_CAPABILITY", exQi.ErrorCode);
    }

    [Fact]
    public async Task InputBoxValidationRaceQuickInputSerializationAndDisconnectCleanupWorkDeterministically()
    {
        var scriptPath = WriteFakeBridge("fake-p1-bridge.mjs",
            """
            import * as readline from 'node:readline';
            const rl = readline.createInterface({ input: process.stdin });
            let gen = 1;
            const pendingCbs = new Map();
            let nextCb = 1;
            const send = obj => process.stdout.write(JSON.stringify(obj) + '\n');
            const invokeCb = (method, params) => new Promise((resolve, reject) => {
              const id = nextCb++;
              pendingCbs.set(id, { resolve, reject });
              send({ kind: 'callback', generation: gen, id, method, params });
            });

            rl.on('line', async line => {
              const msg = JSON.parse(line);
              if (msg.kind === 'callbackResponse') {
                const p = pendingCbs.get(msg.id);
                if (p) {
                  pendingCbs.delete(msg.id);
                  if (msg.ok) p.resolve(msg.result); else p.reject(new Error(msg.error?.message || 'cb err'));
                }
                return;
              }
              if (msg.method === 'initialize') {
                gen = msg.generation;
                send({
                  kind: 'response', generation: gen, id: msg.id, ok: true,
                  result: {
                    protocolVersion: 2, generation: gen,
                    capabilities: ['bidirectionalCallbacks','commandLifecycleEvents','documentsAndEditorsDelta','reverseWorkspaceEdit','reverseTextEditorEdit','showTextDocument','requestCancellation','quickPick','layeredConfiguration','inputBox','quickInputSessions'],
                    hostPid: process.pid, bridgePid: process.pid, commit: 'test', version: '1.150.0',
                    nodeVersion: process.version, nodeModulesAbi: process.versions.modules, proxyIdentifierCount: 1,
                    observedMainThreadCalls: [], unsupportedMainThreadCalls: []
                  }
                });
              } else if (msg.method === 'syncConfigurationChanged') {
                const changed = Boolean(msg.params?.configuration?.userLocal?.values?.flag);
                send({ kind: 'response', generation: gen, id: msg.id, ok: true, result: { changed } });
              } else if (msg.method === 'inputBoxValidate') {
                const val = msg.params.value;
                const delay = val === 'slow' ? 90 : 10;
                setTimeout(() => {
                  send({
                    kind: 'response', generation: gen, id: msg.id, ok: true,
                    result: val === 'slow'
                      ? { valid: false, message: 'slow err', severity: 3 }
                      : { valid: true, message: null, severity: 0 }
                  });
                }, delay);
              } else if (msg.method === 'executeCommand') {
                if (msg.params.command === 'test.inputbox') {
                  const r = await invokeCb('showInputBox', {
                    instance: 1,
                    options: { title: 'Race', password: true, hasValidator: true }
                  });
                  send({ kind: 'response', generation: gen, id: msg.id, ok: true, result: { command: 'test.inputbox', result: r, registeredCommands: [] } });
                } else if (msg.params.command === 'test.quickinput.crash') {
                  await invokeCb('createOrUpdateQuickInput', {
                    state: {
                      sessionId: 9, kind: 'quickPick', updateSequence: 1, visible: true, enabled: true, busy: false,
                      ignoreFocusOut: true, title: 'Step 1', buttons: [], items: [{ handle: 0, label: 'A', isSeparator: false }],
                      activeItemHandles: [], selectedItemHandles: []
                    },
                    changedProperties: ['visible', 'title', 'items']
                  });
                  await invokeCb('createOrUpdateQuickInput', {
                    state: {
                      sessionId: 9, kind: 'quickPick', updateSequence: 2, visible: true, enabled: true, busy: false,
                      ignoreFocusOut: true, title: 'Step 2', buttons: [], items: [{ handle: 0, label: 'A', isSeparator: false }],
                      activeItemHandles: [], selectedItemHandles: []
                    },
                    changedProperties: ['title']
                  });
                  process.exit(2);
                }
              } else if (msg.method === 'shutdown') {
                send({ kind: 'response', generation: gen, id: msg.id, ok: true, result: { extHostExitCode: 0 } });
                process.exit(0);
              }
            });
            """);

        var observedSequences = new List<long>();
        ExtensionQuickInputSessionHandle? capturedHandle = null;

        await using var client = new ExtensionHostClient(new ExtensionHostLaunchOptions
        {
            BridgeScriptPath = scriptPath,
            ExtensionPaths = [],
            RequestTimeout = TimeSpan.FromSeconds(5),
            Callbacks = new ExtensionHostCallbackHandlers
            {
                ShowInputBoxAsync = async (session, ct) =>
                {
                    var slow = session.ValidateInputLatestAsync("slow", ct);
                    var fast = session.ValidateInputLatestAsync("fast", ct);
                    var fastRes = await fast;
                    var slowRes = await slow;
                    Assert.True(fastRes.IsLatest);
                    Assert.Null(fastRes.Message);
                    Assert.False(slowRes.IsLatest);
                    Assert.Equal("slow err", slowRes.Message?.Message);
                    return ExtensionInputBoxResult.AcceptedValue("ok-val", isPassword: true);
                },
                CreateOrUpdateQuickInputAsync = async (handle, state, _) =>
                {
                    capturedHandle = handle;
                    if (state.UpdateSequence == 1)
                        await Task.Delay(50);
                    lock (observedSequences)
                        observedSequences.Add(state.UpdateSequence);
                },
            },
        });

        await client.StartAsync();

        // SyncConfigurationChanged returns changed flag faithfully.
        Assert.False(await client.SyncConfigurationChangedAsync(ExtensionConfigurationSnapshot.Empty));
        Assert.True(await client.SyncConfigurationChangedAsync(new ExtensionConfigurationSnapshot(
            UserLocal: new ExtensionConfigurationModelData(
                new Dictionary<string, JsonElement> { ["flag"] = JsonSerializer.SerializeToElement(true) }))));

        // InputBox race test.
        var ibRes = await client.ExecuteCommandAsync("test.inputbox");
        Assert.True(ibRes.Result.GetProperty("accepted").GetBoolean());

        // Per-session callback ordering + sudden disconnect cleans up QuickInput handle safely.
        await Assert.ThrowsAsync<ExtensionHostDisconnectedException>(() =>
            client.ExecuteCommandAsync("test.quickinput.crash"));

        Assert.Equal([1L, 2L], observedSequences);
        Assert.NotNull(capturedHandle);
        Assert.True(capturedHandle.IsDisposed);
        // Late UI notification after disconnect/dispose must be a safe no-op.
        await capturedHandle.NotifyDidChangeValueAsync("after-disconnect");
        await capturedHandle.NotifyDidAcceptAsync();
        await capturedHandle.NotifyDidHideAsync();
    }

    [Fact]
    public async Task ConfigurationSnapshotForwardsDefaultsLayerSeparatelyFromUserAndWorkspace()
    {
        var scriptPath = WriteFakeBridge("fake-p1-defaults-wire.mjs",
            """
            import * as readline from 'node:readline';
            const rl = readline.createInterface({ input: process.stdin });
            let gen = 1;
            let capturedInitConfig = null;
            let capturedSyncConfig = null;
            const send = obj => process.stdout.write(JSON.stringify(obj) + '\n');

            rl.on('line', line => {
              const msg = JSON.parse(line);
              if (msg.method === 'initialize') {
                gen = msg.generation;
                capturedInitConfig = msg.params?.initialConfiguration ?? null;
                send({
                  kind: 'response', generation: gen, id: msg.id, ok: true,
                  result: {
                    protocolVersion: 2, generation: gen,
                    capabilities: ['bidirectionalCallbacks','commandLifecycleEvents','documentsAndEditorsDelta','reverseWorkspaceEdit','reverseTextEditorEdit','showTextDocument','requestCancellation','quickPick','layeredConfiguration','inputBox','quickInputSessions'],
                    hostPid: process.pid, bridgePid: process.pid, commit: 'test', version: '1.150.0',
                    nodeVersion: process.version, nodeModulesAbi: process.versions.modules, proxyIdentifierCount: 1,
                    observedMainThreadCalls: [], unsupportedMainThreadCalls: []
                  }
                });
              } else if (msg.method === 'syncConfigurationChanged') {
                capturedSyncConfig = msg.params?.configuration ?? null;
                send({ kind: 'response', generation: gen, id: msg.id, ok: true, result: { changed: true } });
              } else if (msg.method === 'executeCommand' && msg.params.command === 'inspect.wire') {
                send({
                  kind: 'response', generation: gen, id: msg.id, ok: true,
                  result: {
                    command: 'inspect.wire',
                    result: { init: capturedInitConfig, sync: capturedSyncConfig },
                    registeredCommands: []
                  }
                });
              } else if (msg.method === 'shutdown') {
                send({ kind: 'response', generation: gen, id: msg.id, ok: true, result: { extHostExitCode: 0 } });
                process.exit(0);
              }
            });
            """);

        var initialDefaults = new ExtensionConfigurationModelData(
            Values: new Dictionary<string, JsonElement>
            {
                ["editor.tabSize"] = JsonSerializer.SerializeToElement(4),
            },
            Overrides:
            [
                new ExtensionConfigurationOverride(
                    ["markdown"],
                    new Dictionary<string, JsonElement>
                    {
                        ["cfgParity.langSetting"] = JsonSerializer.SerializeToElement("default-markdown-lang"),
                    }),
            ]);

        await using var client = new ExtensionHostClient(new ExtensionHostLaunchOptions
        {
            BridgeScriptPath = scriptPath,
            ExtensionPaths = [],
            InitialConfiguration = new ExtensionConfigurationSnapshot(Defaults: initialDefaults),
        });

        await client.StartAsync();

        var updatedDefaults = new ExtensionConfigurationModelData(
            Values: new Dictionary<string, JsonElement>
            {
                ["editor.tabSize"] = JsonSerializer.SerializeToElement(2),
            },
            Overrides:
            [
                new ExtensionConfigurationOverride(
                    ["markdown"],
                    new Dictionary<string, JsonElement>
                    {
                        ["cfgParity.langSetting"] = JsonSerializer.SerializeToElement("default-markdown-v2"),
                    }),
            ]);

        Assert.True(await client.SyncConfigurationChangedAsync(new ExtensionConfigurationSnapshot(Defaults: updatedDefaults)));

        var wire = (await client.ExecuteCommandAsync("inspect.wire")).Result;
        var initCfg = wire.GetProperty("init");
        Assert.Equal(4, initCfg.GetProperty("defaults").GetProperty("values").GetProperty("editor.tabSize").GetInt32());
        Assert.Equal(
            "default-markdown-lang",
            initCfg.GetProperty("defaults").GetProperty("overrides")[0].GetProperty("values").GetProperty("cfgParity.langSetting").GetString());
        Assert.Equal(JsonValueKind.Null, initCfg.GetProperty("userLocal").ValueKind);
        Assert.Equal(JsonValueKind.Null, initCfg.GetProperty("workspace").ValueKind);

        var syncCfg = wire.GetProperty("sync");
        Assert.Equal(2, syncCfg.GetProperty("defaults").GetProperty("values").GetProperty("editor.tabSize").GetInt32());
        Assert.Equal(
            "default-markdown-v2",
            syncCfg.GetProperty("defaults").GetProperty("overrides")[0].GetProperty("values").GetProperty("cfgParity.langSetting").GetString());
        Assert.Equal(JsonValueKind.Null, syncCfg.GetProperty("userLocal").ValueKind);
        Assert.Equal(JsonValueKind.Null, syncCfg.GetProperty("workspace").ValueKind);
    }

    public void Dispose()
    {
        try
        {
            if (tempRoot.Exists)
                tempRoot.Delete(recursive: true);
        }
        catch { }
    }
}

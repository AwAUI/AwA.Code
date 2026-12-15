using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Extensions;
using AwA.Code.Desktop;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class Wave27ExtensionHostParityTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-wave27-exthost-");
    private readonly IDispatcher? previousDispatcher = Reactive.CurrentThreadDispatcher;
    private readonly TestDispatcher queue = new();

    public Wave27ExtensionHostParityTests()
    {
        Reactive.CurrentThreadDispatcher = queue;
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

    [Fact]
    public void DocumentSelectorMatchesLanguageSchemeAndGlobPatterns()
    {
        var tsUri = new Uri("file:///workspace/src/app/index.ts");
        var tsxUri = new Uri("file:///workspace/src/app/View.tsx");
        var csUri = new Uri("file:///workspace/src/Program.cs");
        var untitledUri = new Uri("untitled:Untitled-1");

        // Exact language
        var tsReg = MakeReg(new ExtensionDocumentSelectorFilter(Language: "typescript"));
        Assert.True(ExtensionRuntime.MatchesSelector(tsReg, "typescript", tsUri));
        Assert.True(ExtensionRuntime.MatchesSelector(tsReg, "TypeScript", tsUri));
        Assert.False(ExtensionRuntime.MatchesSelector(tsReg, "csharp", csUri));

        // Wildcard language
        var wildReg = MakeReg(new ExtensionDocumentSelectorFilter(Language: "*"));
        Assert.True(ExtensionRuntime.MatchesSelector(wildReg, "csharp", csUri));
        Assert.True(ExtensionRuntime.MatchesSelector(wildReg, "plaintext", untitledUri));

        // Empty filter matches everything; empty selector list matches nothing
        Assert.True(ExtensionRuntime.MatchesSelector(MakeReg(new ExtensionDocumentSelectorFilter()), "csharp", csUri));
        Assert.False(ExtensionRuntime.MatchesSelector(MakeReg(), "csharp", csUri));

        // Scheme filter
        var fileOnly = MakeReg(new ExtensionDocumentSelectorFilter(Language: "typescript", Scheme: "file"));
        Assert.True(ExtensionRuntime.MatchesSelector(fileOnly, "typescript", tsUri));
        Assert.False(ExtensionRuntime.MatchesSelector(fileOnly, "typescript", untitledUri));

        // Glob patterns: **/*.ts, *.cs, brace expansion, relative path, anchored path, ? wildcard
        var globTs = MakeReg(new ExtensionDocumentSelectorFilter(Pattern: "**/*.ts"));
        Assert.True(ExtensionRuntime.MatchesSelector(globTs, "typescript", tsUri));
        Assert.False(ExtensionRuntime.MatchesSelector(globTs, "typescriptreact", tsxUri));

        var globBrace = MakeReg(new ExtensionDocumentSelectorFilter(Pattern: "**/*.{ts,tsx}"));
        Assert.True(ExtensionRuntime.MatchesSelector(globBrace, "typescript", tsUri));
        Assert.True(ExtensionRuntime.MatchesSelector(globBrace, "typescriptreact", tsxUri));
        Assert.False(ExtensionRuntime.MatchesSelector(globBrace, "csharp", csUri));

        var globBasename = MakeReg(new ExtensionDocumentSelectorFilter(Pattern: "*.cs"));
        Assert.True(ExtensionRuntime.MatchesSelector(globBasename, "csharp", csUri));
        Assert.False(ExtensionRuntime.MatchesSelector(globBasename, "typescript", tsUri));

        var globRelativeDir = MakeReg(new ExtensionDocumentSelectorFilter(Pattern: "src/*.cs"));
        Assert.True(ExtensionRuntime.MatchesSelector(globRelativeDir, "csharp", csUri));
        Assert.False(ExtensionRuntime.MatchesSelector(globRelativeDir, "csharp", new Uri("file:///workspace/src/nested/Program.cs")));

        var globRelativeDeep = MakeReg(new ExtensionDocumentSelectorFilter(Pattern: "src/**/*.ts"));
        Assert.True(ExtensionRuntime.MatchesSelector(globRelativeDeep, "typescript", tsUri));
        Assert.False(ExtensionRuntime.MatchesSelector(globRelativeDeep, "typescript", new Uri("file:///workspace/other/index.ts")));

        var globAnchored = MakeReg(new ExtensionDocumentSelectorFilter(Pattern: "/workspace/src/Program.?s"));
        Assert.True(ExtensionRuntime.MatchesSelector(globAnchored, "csharp", csUri));
        Assert.False(ExtensionRuntime.MatchesSelector(globAnchored, "csharp", new Uri("file:///other/workspace/src/Program.cs")));

        // Multiple filters OR together
        var multi = MakeReg(
            new ExtensionDocumentSelectorFilter(Language: "python"),
            new ExtensionDocumentSelectorFilter(Scheme: "file", Pattern: "*.cs"));
        Assert.True(ExtensionRuntime.MatchesSelector(multi, "csharp", csUri));
        Assert.False(ExtensionRuntime.MatchesSelector(multi, "typescript", tsUri));
    }

    [Fact]
    public void ProtocolParsersDecodeDiagnosticsLanguageFeaturesAndDecorations()
    {
        using var diagDoc = JsonDocument.Parse("""
            {
              "owner": "wave27-lint",
              "entries": [
                {
                  "uri": "file:///workspace/a.ts",
                  "markers": [
                    {
                      "severity": 8,
                      "message": "Cannot find name 'foo'",
                      "startLineNumber": 2,
                      "startColumn": 5,
                      "endLineNumber": 2,
                      "endColumn": 8,
                      "code": "TS2304",
                      "codeTarget": "https://example.invalid/ts2304",
                      "source": "ts"
                    },
                    {
                      "severity": 4,
                      "message": "Unused variable",
                      "startLineNumber": 3,
                      "startColumn": 1,
                      "endLineNumber": 3,
                      "endColumn": 4,
                      "code": null,
                      "source": "eslint"
                    }
                  ]
                }
              ]
            }
            """);
        var batch = ExtensionHostClient.ParseDiagnosticsBatch(diagDoc.RootElement);
        Assert.NotNull(batch);
        Assert.Equal("wave27-lint", batch!.Owner);
        var fileEntry = Assert.Single(batch.Entries);
        Assert.Equal("file:///workspace/a.ts", fileEntry.Uri.AbsoluteUri);
        Assert.Equal(2, fileEntry.Markers.Count);
        Assert.Equal(ExtensionDiagnosticSeverity.Error, fileEntry.Markers[0].Severity);
        Assert.Equal("TS2304", fileEntry.Markers[0].Code);
        Assert.Equal("https://example.invalid/ts2304", fileEntry.Markers[0].CodeTarget);
        Assert.Equal("ts", fileEntry.Markers[0].Source);
        Assert.Equal(ExtensionDiagnosticSeverity.Warning, fileEntry.Markers[1].Severity);

        using var regDoc = JsonDocument.Parse("""
            {
              "handle": 7,
              "kind": "completion",
              "selectors": [{ "language": "typescript", "scheme": "file", "pattern": "**/*.ts" }],
              "triggerCharacters": [".", ":"],
              "displayName": "Wave27 Suggest",
              "supportsResolve": true
            }
            """);
        var reg = ExtensionHostClient.ParseLanguageFeatureRegistration(regDoc.RootElement);
        Assert.NotNull(reg);
        Assert.Equal(7, reg!.Handle);
        Assert.Equal(ExtensionLanguageFeatureKind.Completion, reg.Kind);
        Assert.Equal([".", ":"], reg.TriggerCharacters);
        Assert.Equal("Wave27 Suggest", reg.DisplayName);
        Assert.True(reg.SupportsResolve);
        var sel = Assert.Single(reg.Selectors);
        Assert.Equal("typescript", sel.Language);
        Assert.Equal("file", sel.Scheme);
        Assert.Equal("**/*.ts", sel.Pattern);

        using var hoverDoc = JsonDocument.Parse("""
            {
              "hover": {
                "contents": ["**Symbol**", "Details"],
                "range": { "startLineNumber": 1, "startColumn": 1, "endLineNumber": 1, "endColumn": 6 }
              }
            }
            """);
        var hover = ExtensionHostClient.ParseHoverResult(hoverDoc.RootElement);
        Assert.NotNull(hover);
        Assert.Equal(["**Symbol**", "Details"], hover!.Contents);
        Assert.Equal(new TextRange(1, 1, 1, 6), hover.Range);

        using var decTypeDoc = JsonDocument.Parse("""
            {
              "key": "TextEditorDecorationType1",
              "color": "#ffffff",
              "backgroundColor": "rgba(255,0,0,0.2)",
              "border": "1px solid red",
              "isWholeLine": true,
              "overviewRulerColor": "#f14c4c",
              "before": { "contentText": "> ", "color": "#888" },
              "after": { "contentText": " // err", "color": "#f14c4c", "margin": "0 0 0 8px" }
            }
            """);
        var decType = ExtensionHostClient.ParseDecorationTypeOptions(decTypeDoc.RootElement);
        Assert.NotNull(decType);
        Assert.Equal("TextEditorDecorationType1", decType!.Key);
        Assert.True(decType.IsWholeLine);
        Assert.Equal("1px solid red", decType.Border);
        Assert.Equal("#f14c4c", decType.OverviewRulerColor);
        Assert.Equal("> ", decType.Before?.ContentText);
        Assert.Equal(" // err", decType.After?.ContentText);
        Assert.Equal("#f14c4c", decType.After?.Color);

        using var decEvtDoc = JsonDocument.Parse("""
            {
              "editorId": "ed-1",
              "documentUri": "file:///workspace/a.ts",
              "decorationKey": "TextEditorDecorationType1",
              "ranges": [
                {
                  "startLineNumber": 2,
                  "startColumn": 1,
                  "endLineNumber": 2,
                  "endColumn": 10,
                  "hoverMessage": "Inline hover",
                  "before": null,
                  "after": { "contentText": " // override", "color": null, "backgroundColor": null, "margin": null }
                }
              ]
            }
            """);
        var decEvt = ExtensionHostClient.ParseEditorDecorationsEvent(decEvtDoc.RootElement);
        Assert.NotNull(decEvt);
        Assert.Equal("ed-1", decEvt!.EditorId);
        Assert.Equal("TextEditorDecorationType1", decEvt.DecorationKey);
        var decRange = Assert.Single(decEvt.Ranges);
        Assert.Equal("Inline hover", decRange.HoverMessage);
        Assert.Equal(" // override", decRange.After?.ContentText);
    }

    [Fact]
    public void DecorationAttachmentMergingRespectsRangeOverridesAndTypeDefaults()
    {
        var typeAfter = new ExtensionDecorationAttachment(" // default", "#f14c4c", "#200", "0 0 0 8px");
        var rangeOverride = new ExtensionDecorationAttachment(" // custom", null, "#400", null);

        Assert.Null(ExtensionRuntime.MergeDecorationAttachment(null, null));
        Assert.Equal(typeAfter, ExtensionRuntime.MergeDecorationAttachment(typeAfter, null));
        Assert.Equal(rangeOverride, ExtensionRuntime.MergeDecorationAttachment(null, rangeOverride));

        var merged = ExtensionRuntime.MergeDecorationAttachment(typeAfter, rangeOverride);
        Assert.NotNull(merged);
        Assert.Equal(" // custom", merged!.ContentText);
        Assert.Equal("#f14c4c", merged.Color);
        Assert.Equal("#400", merged.BackgroundColor);
        Assert.Equal("0 0 0 8px", merged.Margin);
    }

    [Fact]
    public async Task LegacyBridgeWithoutWave27CapabilitiesFailsLoudlyForLanguageFeatureRpcs()
    {
        var scriptPath = Path.Combine(tempRoot.FullName, "legacy-no-wave27.mjs");
        File.WriteAllText(scriptPath, """
            import * as readline from 'node:readline';
            const rl = readline.createInterface({ input: process.stdin });
            rl.on('line', line => {
              const msg = JSON.parse(line);
              if (msg.method === 'initialize') {
                process.stdout.write(JSON.stringify({
                  kind: 'response', generation: msg.generation, id: msg.id, ok: true,
                  result: {
                    protocolVersion: 2, generation: msg.generation,
                    capabilities: ['bidirectionalCallbacks','commandLifecycleEvents','documentsAndEditorsDelta','reverseWorkspaceEdit','reverseTextEditorEdit','showTextDocument','requestCancellation'],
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
        Assert.False(info.SupportsCapability(ExtensionHostCapabilities.Diagnostics));
        Assert.False(info.SupportsCapability(ExtensionHostCapabilities.LanguageFeatures));
        Assert.False(info.SupportsCapability(ExtensionHostCapabilities.Decorations));

        var uri = new Uri("file:///workspace/demo.ts");
        var ex1 = await Assert.ThrowsAsync<ExtensionHostBridgeException>(() => client.ProvideHoverAsync(1, uri, 1, 1));
        Assert.Equal("UNSUPPORTED_PROTOCOL_CAPABILITY", ex1.ErrorCode);
        var ex2 = await Assert.ThrowsAsync<ExtensionHostBridgeException>(() => client.ProvideDocumentFormattingEditsAsync(1, uri, 2, true));
        Assert.Equal("UNSUPPORTED_PROTOCOL_CAPABILITY", ex2.ErrorCode);
        var ex3 = await Assert.ThrowsAsync<ExtensionHostBridgeException>(() => client.ProvideCodeActionsAsync(1, uri, 1, 1, 1, 5));
        Assert.Equal("UNSUPPORTED_PROTOCOL_CAPABILITY", ex3.ErrorCode);
        var ex4 = await Assert.ThrowsAsync<ExtensionHostBridgeException>(() => client.ProvideCompletionItemsAsync(1, uri, 1, 1, "."));
        Assert.Equal("UNSUPPORTED_PROTOCOL_CAPABILITY", ex4.ErrorCode);
        var ex5 = await Assert.ThrowsAsync<ExtensionHostBridgeException>(() => client.ProvideDefinitionAsync(1, uri, 1, 1));
        Assert.Equal("UNSUPPORTED_PROTOCOL_CAPABILITY", ex5.ErrorCode);
        var ex6 = await Assert.ThrowsAsync<ExtensionHostBridgeException>(() => client.ProvideCodeLensesAsync(1, uri));
        Assert.Equal("UNSUPPORTED_PROTOCOL_CAPABILITY", ex6.ErrorCode);
        var ex7 = await Assert.ThrowsAsync<ExtensionHostBridgeException>(() => client.ProvideInlayHintsAsync(1, uri, 1, 1, 10, 1));
        Assert.Equal("UNSUPPORTED_PROTOCOL_CAPABILITY", ex7.ErrorCode);
    }

    [RealExtensionHostFact]
    public async Task RealHostInheritsUserEnvironmentWithoutRedirectingHomeToExtensionStorage()
    {
        var bundle = RequireRealHost();
        var extDir = tempRoot.CreateSubdirectory("environment-test").FullName;
        var dataDir = tempRoot.CreateSubdirectory("host-data").FullName;
        var wrapper = Path.Combine(tempRoot.FullName, "environment.mjs");
        // Set markers only in this bridge, without changing the test runner's environment.
        File.WriteAllText(wrapper, $$"""
            process.env.AWA_TEST_EXPORT = 'parent=value';
            process.env.DEBUG = 'discard';
            process.env.VSCODE_EXTHOST_WILL_SEND_SOCKET = '1';
            await import('{{new Uri(bundle.BridgeScriptPath).AbsoluteUri}}');
            """);
        File.WriteAllText(Path.Combine(extDir, "package.json"), """
            {"name":"env-test","publisher":"test","version":"1.0.0","engines":{"vscode":"^1.90.0"},
             "activationEvents":["onCommand:test.environment"],"main":"./extension.js",
             "contributes":{"commands":[{"command":"test.environment","title":"Check environment"}]}}
            """);
        File.WriteAllText(Path.Combine(extDir, "extension.js"), """
            const vscode = require('vscode');
            exports.activate = ctx => ctx.subscriptions.push(vscode.commands.registerCommand('test.environment', () => ({
                marker: process.env.AWA_TEST_EXPORT,
                home: process.env.HOME ?? null,
                temp: process.env.TMPDIR ?? null,
                clean: !process.env.DEBUG && !process.env.VSCODE_EXTHOST_WILL_SEND_SOCKET,
                storage: ctx.globalStorageUri.fsPath
            })));
            """);
        await using var client = new ExtensionHostClient(new ExtensionHostLaunchOptions
        {
            BridgeScriptPath = wrapper,
            ExtHostScriptPath = bundle.ExtHostScriptPath,
            ExtensionPaths = [extDir],
            DataDirectory = dataDir,
        });
        await client.StartAsync();
        var result = (await client.ExecuteCommandAsync("test.environment")).Result;
        Assert.Equal("parent=value", result.GetProperty("marker").GetString());
        Assert.Equal(Environment.GetEnvironmentVariable("HOME"), result.GetProperty("home").GetString());
        Assert.Equal(Environment.GetEnvironmentVariable("TMPDIR"), result.GetProperty("temp").GetString());
        Assert.True(result.GetProperty("clean").GetBoolean());
        Assert.Equal(Path.Combine(dataDir, "globalStorage", "test.env-test"), result.GetProperty("storage").GetString(), ignoreCase: OperatingSystem.IsWindows());
    }

    [RealExtensionHostFact]
    public async Task RealHostExtensionHostClientDiagnosticsLanguageFeaturesAndDecorationsEndToEnd()
    {
        var bundle = RequireRealHost();
        var extDir = CreateWave27TestExtension(Path.Combine(tempRoot.FullName, "wave27-ext"));
        var workspaceDir = Path.Combine(tempRoot.FullName, "ws-client");
        var dataDir = Path.Combine(tempRoot.FullName, "host-data-client");
        Directory.CreateDirectory(workspaceDir);

        var tsFile = Path.Combine(workspaceDir, "sample.ts");
        const string tsSource = "const greeting = 'hello';\nconsole.log(greeting);\n";
        File.WriteAllText(tsFile, tsSource, new UTF8Encoding(false));
        var docUri = new Uri(Path.GetFullPath(tsFile));

        var diagBatches = new ConcurrentQueue<ExtensionDiagnosticsBatch>();
        var diagClears = new ConcurrentQueue<string>();
        var langRegs = new ConcurrentDictionary<int, ExtensionLanguageFeatureRegistration>();
        var langUnregs = new ConcurrentQueue<int>();
        var decTypes = new ConcurrentDictionary<string, ExtensionDecorationTypeOptions>(StringComparer.Ordinal);
        var decRemovals = new ConcurrentQueue<string>();
        var decEvents = new ConcurrentQueue<ExtensionEditorDecorationsEvent>();

        await using var client = new ExtensionHostClient(new ExtensionHostLaunchOptions
        {
            BridgeScriptPath = bundle.BridgeScriptPath,
            ExtHostScriptPath = bundle.ExtHostScriptPath,
            ExtensionPaths = [extDir],
            WorkspaceFolder = workspaceDir,
            DataDirectory = dataDir,
            RequiredCapabilities =
            [
                .. ExtensionHostCapabilities.CoreV2,
                ExtensionHostCapabilities.Diagnostics,
                ExtensionHostCapabilities.LanguageFeatures,
                ExtensionHostCapabilities.Decorations,
            ],
        });

        client.DiagnosticsChanged += b => diagBatches.Enqueue(b);
        client.DiagnosticsCleared += o => diagClears.Enqueue(o);
        client.LanguageFeatureRegistered += r => langRegs[r.Handle] = r;
        client.LanguageFeatureUnregistered += h =>
        {
            langRegs.TryRemove(h, out _);
            langUnregs.Enqueue(h);
        };
        client.DecorationTypeRegistered += o => decTypes[o.Key] = o;
        client.DecorationTypeRemoved += k =>
        {
            decTypes.TryRemove(k, out _);
            decRemovals.Enqueue(k);
        };
        client.EditorDecorationsChanged += e => decEvents.Enqueue(e);

        var info = await client.StartAsync();
        Assert.True(info.SupportsCapability(ExtensionHostCapabilities.Diagnostics));
        Assert.True(info.SupportsCapability(ExtensionHostCapabilities.LanguageFeatures));
        Assert.True(info.SupportsCapability(ExtensionHostCapabilities.Decorations));

        // Publish open document + active editor so editor.setDecorations and providers can inspect activeTextEditor.
        await client.SyncDocumentsAndEditorsDeltaAsync(new ExtensionDocumentsAndEditorsDelta
        {
            AddedDocuments =
            [
                new ExtensionDocumentOpenData(docUri, "typescript", 1, tsSource, "\n", IsDirty: false),
            ],
            AddedEditors =
            [
                new ExtensionTextEditorAddData(
                    "ed-wave27",
                    docUri,
                    [ExtensionSelection.Collapsed(1, 7)],
                    [new TextRange(1, 1, 2, 23)],
                    ViewColumn: 1),
            ],
            ActiveEditor = ExtensionActiveEditorChange.Set("ed-wave27"),
        });

        var actRes = await client.ExecuteCommandAsync("wave27.activateAll");
        var inlineDecKey = actRes.Result.GetProperty("inlineDecKey").GetString()!;
        var fastDecKey = actRes.Result.GetProperty("fastDecKey").GetString()!;
        Assert.False(string.IsNullOrWhiteSpace(inlineDecKey));
        Assert.False(string.IsNullOrWhiteSpace(fastDecKey));

        // 1. Diagnostics: verify Error + Warning arrived with exact 1-based positions, codes, and source
        await WaitUntilAsync(() => diagBatches.Any(b => b.Owner == "wave27-lint" && b.Entries.Count > 0));
        var diagBatch = diagBatches.Last(b => b.Owner == "wave27-lint");
        var docDiags = Assert.Single(diagBatch.Entries);
        Assert.Equal(docUri.AbsoluteUri, docDiags.Uri.AbsoluteUri);
        Assert.Equal(2, docDiags.Markers.Count);

        var errMarker = Assert.Single(docDiags.Markers, m => m.Severity == ExtensionDiagnosticSeverity.Error);
        Assert.Equal("Wave27 syntax error", errMarker.Message);
        Assert.Equal(1, errMarker.StartLineNumber);
        Assert.Equal(7, errMarker.StartColumn);
        Assert.Equal(1, errMarker.EndLineNumber);
        Assert.Equal(15, errMarker.EndColumn);
        Assert.Equal("W27E1", errMarker.Code);
        Assert.Equal("wave27-eslint", errMarker.Source);

        var warnMarker = Assert.Single(docDiags.Markers, m => m.Severity == ExtensionDiagnosticSeverity.Warning);
        Assert.Equal("Wave27 unused warning", warnMarker.Message);
        Assert.Equal(2, warnMarker.StartLineNumber);
        Assert.Equal(1, warnMarker.StartColumn);
        Assert.Equal("W27W2", warnMarker.Code);
        Assert.Equal("https://example.invalid/w27w2", warnMarker.CodeTarget);
        Assert.Equal("wave27-eslint", warnMarker.Source);

        // 2. Language Features: wait for all 7 active kinds to register
        await WaitUntilAsync(() =>
            langRegs.Values.Any(r => r.Kind == ExtensionLanguageFeatureKind.Hover) &&
            langRegs.Values.Any(r => r.Kind == ExtensionLanguageFeatureKind.DocumentFormatting) &&
            langRegs.Values.Any(r => r.Kind == ExtensionLanguageFeatureKind.CodeActions) &&
            langRegs.Values.Any(r => r.Kind == ExtensionLanguageFeatureKind.Completion) &&
            langRegs.Values.Any(r => r.Kind == ExtensionLanguageFeatureKind.Definition) &&
            langRegs.Values.Any(r => r.Kind == ExtensionLanguageFeatureKind.CodeLens) &&
            langRegs.Values.Any(r => r.Kind == ExtensionLanguageFeatureKind.InlayHints));

        // 2a. Hover
        int hoverHandle = langRegs.Values.First(r => r.Kind == ExtensionLanguageFeatureKind.Hover).Handle;
        var hover = await client.ProvideHoverAsync(hoverHandle, docUri, 1, 8);
        Assert.NotNull(hover);
        Assert.Contains(hover!.Contents, c => c.Contains("Wave27 hover info", StringComparison.Ordinal));
        Assert.NotNull(hover.Range);

        // 2b. Document Formatting
        int fmtHandle = langRegs.Values.First(r => r.Kind == ExtensionLanguageFeatureKind.DocumentFormatting).Handle;
        var fmtEdits = await client.ProvideDocumentFormattingEditsAsync(fmtHandle, docUri, tabSize: 2, insertSpaces: true);
        var fmtEdit = Assert.Single(fmtEdits);
        Assert.Equal(1, fmtEdit.StartLineNumber);
        Assert.Equal(1, fmtEdit.StartColumn);
        Assert.Equal("const greeting = \"hello\"; // tab=2 spaces=true", fmtEdit.Text);

        // 2c. Code Actions (QuickFix with WorkspaceEdit + command action)
        int caHandle = langRegs.Values.First(r => r.Kind == ExtensionLanguageFeatureKind.CodeActions).Handle;
        var actions = await client.ProvideCodeActionsAsync(caHandle, docUri, 1, 1, 1, 15);
        Assert.Equal(2, actions.Count);
        var fixAction = Assert.Single(actions, a => a.Title == "Fix with Wave27");
        Assert.Equal("quickfix", fixAction.Kind);
        Assert.True(fixAction.IsPreferred);
        Assert.NotNull(fixAction.Edits);
        var fixEdit = Assert.Single(fixAction.Edits!);
        Assert.Equal(docUri.AbsoluteUri, fixEdit.Uri?.AbsoluteUri);
        Assert.Equal("fixedGreeting", fixEdit.Text);
        var cmdAction = Assert.Single(actions, a => a.Title == "Run Wave27 Refactor");
        Assert.Equal("wave27.ping", cmdAction.CommandId);

        // 2d. Completions
        int compHandle = langRegs.Values.First(r => r.Kind == ExtensionLanguageFeatureKind.Completion).Handle;
        var completions = await client.ProvideCompletionItemsAsync(compHandle, docUri, 2, 9, ".");
        Assert.Equal(2, completions.Count);
        var logComp = Assert.Single(completions, c => c.Label == "log");
        Assert.Equal("console.log(msg)", logComp.Detail);
        Assert.Contains("Logs a message", logComp.Documentation);
        Assert.Equal("log($1)", logComp.InsertText);
        Assert.Equal("01_log", logComp.SortText);
        Assert.True(logComp.Preselect);

        // 2e. Definition
        int defHandle = langRegs.Values.First(r => r.Kind == ExtensionLanguageFeatureKind.Definition).Handle;
        var defs = await client.ProvideDefinitionAsync(defHandle, docUri, 2, 13);
        var defLoc = Assert.Single(defs);
        Assert.Equal(docUri.AbsoluteUri, defLoc.Uri.AbsoluteUri);
        Assert.Equal(1, defLoc.StartLineNumber);
        Assert.Equal(7, defLoc.StartColumn);
        Assert.Equal(1, defLoc.EndLineNumber);
        Assert.Equal(15, defLoc.EndColumn);

        // 2f. CodeLenses (both eager command AND lazy resolveCodeLens!)
        int lensHandle = langRegs.Values.First(r => r.Kind == ExtensionLanguageFeatureKind.CodeLens).Handle;
        var lenses = await client.ProvideCodeLensesAsync(lensHandle, docUri);
        Assert.Equal(2, lenses.Count);
        var eagerLens = Assert.Single(lenses, l => l.CommandTitle == "Run Wave27");
        Assert.Equal("wave27.ping", eagerLens.CommandId);
        Assert.Equal(1, eagerLens.StartLineNumber);
        var resolvedLens = Assert.Single(lenses, l => l.CommandTitle == "Resolved Lens");
        Assert.Equal("wave27.ping", resolvedLens.CommandId);
        Assert.Equal(2, resolvedLens.StartLineNumber);

        // 2g. Inlay Hints (string label + InlayHintLabelPart[])
        int inlayHandle = langRegs.Values.First(r => r.Kind == ExtensionLanguageFeatureKind.InlayHints).Handle;
        var hints = await client.ProvideInlayHintsAsync(inlayHandle, docUri, 1, 1, 2, 23);
        Assert.Equal(2, hints.Count);
        var typeHint = Assert.Single(hints, h => h.Kind == ExtensionInlayHintKind.Type);
        Assert.Equal(": string", typeHint.Label);
        Assert.Equal(1, typeHint.LineNumber);
        Assert.Equal(15, typeHint.Column);
        Assert.True(typeHint.PaddingLeft);
        var paramHint = Assert.Single(hints, h => h.Kind == ExtensionInlayHintKind.Parameter);
        Assert.Equal("msg: ", paramHint.Label);
        Assert.Equal("Parameter tooltip", paramHint.Tooltip);
        Assert.True(paramHint.PaddingRight);

        // 3. TextEditorDecorationType + $trySetDecorations + $trySetDecorationsFast
        await WaitUntilAsync(() =>
            decTypes.ContainsKey(inlineDecKey) &&
            decTypes.ContainsKey(fastDecKey) &&
            decEvents.Any(e => e.DecorationKey == inlineDecKey) &&
            decEvents.Any(e => e.DecorationKey == fastDecKey));

        var inlineType = decTypes[inlineDecKey];
        Assert.True(inlineType.IsWholeLine);
        Assert.Equal("rgba(255,0,0,0.12)", inlineType.BackgroundColor);
        Assert.NotNull(inlineType.After);
        Assert.Equal(" // inline err", inlineType.After!.ContentText);
        Assert.Equal("#f14c4c", inlineType.After.Color);
        Assert.Equal("0 0 0 12px", inlineType.After.Margin);

        var inlineEvt = decEvents.Last(e => e.DecorationKey == inlineDecKey);
        Assert.Equal("ed-wave27", inlineEvt.EditorId);
        Assert.Equal(docUri.AbsoluteUri, inlineEvt.DocumentUri.AbsoluteUri);
        var inlineRange = Assert.Single(inlineEvt.Ranges);
        Assert.Equal(1, inlineRange.StartLineNumber);
        Assert.Equal(7, inlineRange.StartColumn);
        Assert.Equal(1, inlineRange.EndLineNumber);
        Assert.Equal(15, inlineRange.EndColumn);
        Assert.Equal("Decoration hover!", inlineRange.HoverMessage);

        var fastEvt = decEvents.Last(e => e.DecorationKey == fastDecKey);
        var fastRange = Assert.Single(fastEvt.Ranges);
        Assert.Equal(2, fastRange.StartLineNumber);
        Assert.Equal(1, fastRange.StartColumn);
        Assert.Equal(2, fastRange.EndLineNumber);
        Assert.Equal(8, fastRange.EndColumn);

        // 4. Clear diagnostics & dispose decorations/providers
        await client.ExecuteCommandAsync("wave27.clearDiagnostics");
        await WaitUntilAsync(() => diagClears.Any(o => o == "wave27-lint"));

        await client.ExecuteCommandAsync("wave27.disposeAll");
        await WaitUntilAsync(() => decRemovals.Any(k => k == inlineDecKey) && !langUnregs.IsEmpty);

        var shutdown = await client.ShutdownAsync();
        Assert.Empty(shutdown.UnsupportedMainThreadCalls);
    }

    [RealExtensionHostFact]
    public void RealHostExtensionRuntimeLanguageDiagnosticsDecorationsAndGenerationReset()
    {
        var bundle = RequireRealHost();
        var workspaceDir = Path.Combine(tempRoot.FullName, "rt-ws");
        var profileDir = Path.Combine(tempRoot.FullName, "rt-profile");
        var vsixPath = Path.Combine(tempRoot.FullName, "wave27-parity-1.0.0.vsix");
        Directory.CreateDirectory(workspaceDir);
        Directory.CreateDirectory(profileDir);

        var tsFile = Path.Combine(workspaceDir, "demo.ts");
        File.WriteAllText(tsFile, "const greeting = 'hello';\nconsole.log(greeting);\n", new UTF8Encoding(false));
        var docUri = new Uri(Path.GetFullPath(tsFile));

        CreateWave27TestVsix(vsixPath);

        using var host = new ArcTestHost(1280, 760);
        var wbOptions = new WorkbenchOptions
        {
            InitialPath = tsFile,
            ProfileDirectory = profileDir,
            ExtensionHostDirectory = bundle.Directory,
        };
        var shell = new Workbench(wbOptions);
        host.Mount(shell);
        DrainUi(host, shell);

        var isolatedProfile = Path.Combine(tempRoot.FullName, "rt-isolated-profile");
        var manager = new LocalVsixExtensionManager(new VsixProfileOptions { ProfileDirectory = isolatedProfile });
        var trustStore = new ExtensionTrustStore(isolatedProfile);
        var runtime = new ExtensionRuntime(shell, wbOptions, manager, trustStore, ownsManager: true);

        var diagUpdates = new ConcurrentQueue<(string Owner, Uri Uri, IReadOnlyList<ExtensionDiagnosticMarker> Markers)>();
        var diagClears = new ConcurrentQueue<string>();
        runtime.ExtensionDiagnosticsUpdated += (o, u, m) => diagUpdates.Enqueue((o, u, m));
        runtime.ExtensionDiagnosticsCleared += o => diagClears.Enqueue(o);

        try
        {
            RunAndPump(host, () => runtime.InitializeAsync());
            var installed = RunAndPump(host, () => runtime.InstallLocalVsixAsync(vsixPath));
            Assert.True(installed.Succeeded, installed.FailureMessage);
            var trusted = RunAndPump(host, () => runtime.TrustAndEnableAsync(installed.Extension!.ExtensionId));
            Assert.True(trusted.Succeeded, trusted.FailureMessage);

            long langRevBefore = runtime.LanguageFeaturesRevision.Peek();
            long decRevBefore = runtime.DecorationsRevision.Peek();

            RunAndPump(host, () => runtime.ExecuteExtensionCommandAsync("wave27.activateAll"));

            // Wait for diagnostics, all 7 language features, and decorations to arrive on ExtensionRuntime
            WaitUiCondition(host, () =>
                runtime.GetExtensionDiagnosticsForDocument(docUri).Count == 2 &&
                runtime.LanguageFeaturesRevision.Peek() > langRevBefore &&
                runtime.DecorationsRevision.Peek() > decRevBefore &&
                runtime.GetRegisteredLanguageFeaturesSnapshot().Count(r => r.Kind != ExtensionLanguageFeatureKind.Other) >= 7 &&
                runtime.GetDocumentDecorations(docUri).Count == 2);

            // 1. Diagnostics snapshot & events
            var diagSnap = runtime.GetAllExtensionDiagnosticsSnapshot();
            Assert.True(diagSnap.ContainsKey("wave27-lint"));
            Assert.Equal(2, diagSnap["wave27-lint"][docUri].Count);
            Assert.Contains(diagUpdates, u => u.Owner == "wave27-lint" && u.Markers.Count == 2);

            // 2. High-level Language Feature queries on ExtensionRuntime
            var hover = RunAndPump(host, () => runtime.QueryExtensionHoverAsync(docUri, "typescript", 1, 8));
            Assert.NotNull(hover);
            Assert.Contains(hover!.Contents, c => c.Contains("Wave27 hover info", StringComparison.Ordinal));

            // Non-matching language returns null/empty without calling provider
            var pyHover = RunAndPump(host, () => runtime.QueryExtensionHoverAsync(docUri, "python", 1, 8));
            Assert.Null(pyHover);

            var fmt = RunAndPump(host, () => runtime.QueryExtensionDocumentFormattingEditsAsync(docUri, "typescript", 4, false));
            Assert.Single(fmt);
            Assert.Contains("tab=4 spaces=false", fmt[0].Text, StringComparison.Ordinal);

            var actions = RunAndPump(host, () => runtime.QueryExtensionCodeActionsAsync(docUri, "typescript", 1, 1, 1, 15));
            Assert.Equal(2, actions.Count);

            var completions = RunAndPump(host, () => runtime.QueryExtensionCompletionsAsync(docUri, "typescript", 2, 9, "."));
            Assert.Equal(2, completions.Count);
            // Wrong trigger character should filter out provider that only declared '.'
            var wrongTrigger = RunAndPump(host, () => runtime.QueryExtensionCompletionsAsync(docUri, "typescript", 2, 9, "#"));
            Assert.Empty(wrongTrigger);

            var defs = RunAndPump(host, () => runtime.QueryExtensionDefinitionAsync(docUri, "typescript", 2, 13));
            Assert.Single(defs);

            var lenses = RunAndPump(host, () => runtime.QueryExtensionCodeLensesAsync(docUri, "typescript"));
            Assert.Equal(2, lenses.Count);

            var hints = RunAndPump(host, () => runtime.QueryExtensionInlayHintsAsync(docUri, "typescript", 1, 1, 2, 23));
            Assert.Equal(2, hints.Count);

            // 3. Resolved document decorations (merged type-level after + range-level hoverMessage/override)
            var decorations = runtime.GetDocumentDecorations(docUri);
            Assert.Equal(2, decorations.Count);
            var inlineEntry = Assert.Single(decorations, d => d.Range.HoverMessage == "Decoration hover!");
            Assert.True(inlineEntry.Options.IsWholeLine);
            Assert.Equal(" // inline err", inlineEntry.Range.After?.ContentText);
            Assert.Equal("#f14c4c", inlineEntry.Range.After?.Color);

            // 4. Generation-fenced teardown resets all diagnostics, language features, and decorations cleanly!
            long langRevActive = runtime.LanguageFeaturesRevision.Peek();
            long decRevActive = runtime.DecorationsRevision.Peek();

            RunAndPump(host, async () =>
            {
                await runtime.StopHostAsync("wave27 reset");
                return true;
            });

            WaitUiCondition(host, () =>
                runtime.LanguageFeaturesRevision.Peek() > langRevActive &&
                runtime.DecorationsRevision.Peek() > decRevActive);

            Assert.Contains(diagClears, o => o == "wave27-lint");
            Assert.Empty(runtime.GetAllExtensionDiagnosticsSnapshot());
            Assert.Empty(runtime.GetExtensionDiagnosticsForDocument(docUri));
            Assert.Empty(runtime.GetRegisteredLanguageFeaturesSnapshot());
            Assert.Empty(runtime.GetDocumentDecorations(docUri));

            var hoverAfterStop = RunAndPump(host, () => runtime.QueryExtensionHoverAsync(docUri, "typescript", 1, 8));
            Assert.Null(hoverAfterStop);
        }
        finally
        {
            RunAndPump(host, async () =>
            {
                await runtime.DisposeAsync();
                return true;
            });
        }
    }

    private static ExtensionLanguageFeatureRegistration MakeReg(params ExtensionDocumentSelectorFilter[] selectors) =>
        new(1, ExtensionLanguageFeatureKind.Hover, selectors, []);

    private static string CreateWave27TestExtension(string extDir)
    {
        Directory.CreateDirectory(extDir);
        File.WriteAllText(Path.Combine(extDir, "package.json"), BuildWave27PackageJson(), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(extDir, "extension.cjs"), BuildWave27ExtensionScript(), new UTF8Encoding(false));
        return extDir;
    }

    private static void CreateWave27TestVsix(string vsixPath)
    {
        using var archive = ZipFile.Open(vsixPath, ZipArchiveMode.Create);
        WriteZipEntry(archive, "extension/package.json", BuildWave27PackageJson());
        WriteZipEntry(archive, "extension/extension.cjs", BuildWave27ExtensionScript());
    }

    private static string BuildWave27PackageJson() => """
        {
          "publisher": "awacode",
          "name": "wave27-parity",
          "version": "1.0.0",
          "displayName": "Wave 27 Parity E2E",
          "engines": { "vscode": "^1.85.0" },
          "main": "./extension.cjs",
          "contributes": {
            "commands": [
              { "command": "wave27.activateAll", "title": "Wave 27 Activate All" },
              { "command": "wave27.clearDiagnostics", "title": "Wave 27 Clear Diagnostics" },
              { "command": "wave27.disposeAll", "title": "Wave 27 Dispose All" },
              { "command": "wave27.ping", "title": "Wave 27 Ping" }
            ]
          }
        }
        """;

    private static string BuildWave27ExtensionScript() => """
        const vscode = require('vscode');

        function activate(context) {
          let diagCollection = null;
          let inlineDecType = null;
          let fastDecType = null;
          const providerDisposables = [];

          context.subscriptions.push(
            vscode.commands.registerCommand('wave27.ping', () => 'pong'),

            vscode.commands.registerCommand('wave27.activateAll', () => {
              const editor = vscode.window.activeTextEditor;
              if (!editor) {
                throw new Error('Expected activeTextEditor to be set.');
              }
              const doc = editor.document;

              // 1. Diagnostics collection (Error + Warning)
              diagCollection = vscode.languages.createDiagnosticCollection('wave27-lint');
              const errDiag = new vscode.Diagnostic(
                new vscode.Range(0, 6, 0, 14),
                'Wave27 syntax error',
                vscode.DiagnosticSeverity.Error
              );
              errDiag.code = 'W27E1';
              errDiag.source = 'wave27-eslint';

              const warnDiag = new vscode.Diagnostic(
                new vscode.Range(1, 0, 1, 7),
                'Wave27 unused warning',
                vscode.DiagnosticSeverity.Warning
              );
              warnDiag.code = { value: 'W27W2', target: vscode.Uri.parse('https://example.invalid/w27w2') };
              warnDiag.source = 'wave27-eslint';

              diagCollection.set(doc.uri, [errDiag, warnDiag]);

              // 2. All 7 active language feature providers
              const selector = { language: 'typescript', scheme: 'file' };

              providerDisposables.push(
                vscode.languages.registerHoverProvider(selector, {
                  provideHover(document, position) {
                    return new vscode.Hover(
                      new vscode.MarkdownString(`**Wave27 hover info** at ${position.line + 1}:${position.character + 1}`),
                      new vscode.Range(0, 6, 0, 14)
                    );
                  }
                }),

                vscode.languages.registerDocumentFormattingEditProvider(selector, {
                  provideDocumentFormattingEdits(document, options) {
                    return [
                      vscode.TextEdit.replace(
                        new vscode.Range(0, 0, 0, 25),
                        `const greeting = "hello"; // tab=${options.tabSize} spaces=${options.insertSpaces}`
                      )
                    ];
                  }
                }),

                vscode.languages.registerCodeActionsProvider(selector, {
                  provideCodeActions(document, range) {
                    const fix = new vscode.CodeAction('Fix with Wave27', vscode.CodeActionKind.QuickFix);
                    fix.isPreferred = true;
                    const wsEdit = new vscode.WorkspaceEdit();
                    wsEdit.replace(document.uri, new vscode.Range(0, 6, 0, 14), 'fixedGreeting');
                    fix.edit = wsEdit;

                    const cmdAction = new vscode.CodeAction('Run Wave27 Refactor', vscode.CodeActionKind.Refactor);
                    cmdAction.command = { title: 'Run Refactor', command: 'wave27.ping' };
                    return [fix, cmdAction];
                  }
                }),

                vscode.languages.registerCompletionItemProvider(selector, {
                  provideCompletionItems() {
                    const logItem = new vscode.CompletionItem('log', vscode.CompletionItemKind.Method);
                    logItem.detail = 'console.log(msg)';
                    logItem.documentation = new vscode.MarkdownString('Logs a message to stdout.');
                    logItem.insertText = 'log($1)';
                    logItem.filterText = 'log';
                    logItem.sortText = '01_log';
                    logItem.preselect = true;

                    const warnItem = new vscode.CompletionItem('warn', vscode.CompletionItemKind.Method);
                    warnItem.detail = 'console.warn(msg)';
                    return [logItem, warnItem];
                  }
                }, '.'),

                vscode.languages.registerDefinitionProvider(selector, {
                  provideDefinition(document) {
                    return new vscode.Location(document.uri, new vscode.Range(0, 6, 0, 14));
                  }
                }),

                vscode.languages.registerCodeLensProvider(selector, {
                  provideCodeLenses() {
                    return [
                      new vscode.CodeLens(new vscode.Range(0, 0, 0, 5), {
                        title: 'Run Wave27',
                        command: 'wave27.ping'
                      }),
                      new vscode.CodeLens(new vscode.Range(1, 0, 1, 7))
                    ];
                  },
                  resolveCodeLens(codeLens) {
                    codeLens.command = { title: 'Resolved Lens', command: 'wave27.ping' };
                    return codeLens;
                  }
                }),

                vscode.languages.registerInlayHintsProvider(selector, {
                  provideInlayHints() {
                    const typeHint = new vscode.InlayHint(
                      new vscode.Position(0, 14),
                      ': string',
                      vscode.InlayHintKind.Type
                    );
                    typeHint.paddingLeft = true;

                    const part = new vscode.InlayHintLabelPart('msg: ');
                    part.tooltip = 'Parameter tooltip';
                    const paramHint = new vscode.InlayHint(
                      new vscode.Position(1, 12),
                      [part],
                      vscode.InlayHintKind.Parameter
                    );
                    paramHint.paddingRight = true;
                    return [typeHint, paramHint];
                  }
                }),

                // Safe-stubbed providers to verify zero UnsupportedMainThreadCalls
                vscode.languages.registerReferenceProvider(selector, { provideReferences: () => [] }),
                vscode.languages.registerDocumentSymbolProvider(selector, { provideDocumentSymbols: () => [] }),
                vscode.languages.registerFoldingRangeProvider(selector, { provideFoldingRanges: () => [] }),
                vscode.languages.registerRenameProvider(selector, { provideRenameEdits: () => undefined }),
                vscode.languages.registerColorProvider(selector, {
                  provideDocumentColors: () => [],
                  provideColorPresentations: () => []
                }),
                vscode.languages.registerSignatureHelpProvider(selector, { provideSignatureHelp: () => undefined }, '('),
                vscode.languages.registerDocumentLinkProvider(selector, { provideDocumentLinks: () => [] }),
                vscode.languages.registerDocumentHighlightProvider(selector, { provideDocumentHighlights: () => [] }),
                vscode.languages.registerCallHierarchyProvider(selector, {
                  prepareCallHierarchy: () => undefined,
                  provideCallHierarchyIncomingCalls: () => [],
                  provideCallHierarchyOutgoingCalls: () => []
                }),
                vscode.languages.registerTypeHierarchyProvider(selector, {
                  prepareTypeHierarchy: () => undefined,
                  provideTypeHierarchySupertypes: () => [],
                  provideTypeHierarchySubtypes: () => []
                })
              );

              // 3. TextEditorDecorationType ($trySetDecorations + $trySetDecorationsFast)
              inlineDecType = vscode.window.createTextEditorDecorationType({
                backgroundColor: 'rgba(255,0,0,0.12)',
                isWholeLine: true,
                after: {
                  contentText: ' // inline err',
                  color: '#f14c4c',
                  margin: '0 0 0 12px'
                }
              });
              editor.setDecorations(inlineDecType, [
                {
                  range: new vscode.Range(0, 6, 0, 14),
                  hoverMessage: 'Decoration hover!'
                }
              ]);

              fastDecType = vscode.window.createTextEditorDecorationType({
                backgroundColor: 'rgba(0,120,255,0.15)'
              });
              editor.setDecorations(fastDecType, [
                new vscode.Range(1, 0, 1, 7)
              ]);

              return {
                inlineDecKey: inlineDecType.key,
                fastDecKey: fastDecType.key
              };
            }),

            vscode.commands.registerCommand('wave27.clearDiagnostics', () => {
              if (diagCollection) {
                diagCollection.clear();
              }
              return true;
            }),

            vscode.commands.registerCommand('wave27.disposeAll', () => {
              if (inlineDecType) {
                inlineDecType.dispose();
                inlineDecType = null;
              }
              if (fastDecType) {
                fastDecType.dispose();
                fastDecType = null;
              }
              if (diagCollection) {
                diagCollection.dispose();
                diagCollection = null;
              }
              while (providerDisposables.length > 0) {
                providerDisposables.pop().dispose();
              }
              return true;
            })
          );
        }

        function deactivate() {}

        module.exports = { activate, deactivate };
        """;

    private static void WriteZipEntry(ZipArchive archive, string entryName, string content)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Fastest);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 10000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException($"Condition was not met within {timeoutMs}ms.");
            await Task.Delay(25);
        }
    }

    private T RunAndPump<T>(ArcTestHost host, Func<Task<T>> action, int timeoutMs = 30000)
    {
        var task = Task.Run(action);
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!task.IsCompleted)
        {
            Assert.True(DateTime.UtcNow < deadline, $"Async operation timed out after {timeoutMs}ms.");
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
        return task.GetAwaiter().GetResult();
    }

    private void WaitUiCondition(ArcTestHost host, Func<bool> condition, int timeoutMs = 15000)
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
        }
        while (queue.Actions.TryTake(out var remaining))
        {
            remaining();
            host.Frame();
        }
    }

    private void DrainUi(ArcTestHost host, Workbench shell)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (shell.IsBusy || queue.Actions.Count > 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out draining Workbench UI queue.");
            if (queue.Actions.TryTake(out var work, TimeSpan.FromMilliseconds(50)))
            {
                work();
                host.Frame();
            }
        }
        host.AdvanceClock(50);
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

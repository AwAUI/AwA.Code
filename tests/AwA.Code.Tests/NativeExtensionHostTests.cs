using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwA.Code.Core;
using AwA.Code.Core.Extensions;
using Sdk = AwA.Code.Extensibility;

namespace AwA.Code.Tests;

/// <summary>
/// Native (C# NativeAOT) extension host P1: <c>awa.nativeMain</c> manifest parsing, SDK protocol behavior, and the
/// <see cref="ExtensionHostClient"/> native launcher driving the real hello-native sample process.
/// </summary>
public sealed class NativeExtensionHostTests : IDisposable
{
    private const string SampleExtensionId = "awacode-samples.hello-native";
    private readonly VsixTestWorkspace workspace = new("awacode-native-ext-");

    public void Dispose() => workspace.Dispose();

    // ---------------------------------------------------------------- manifest

    [Fact]
    public async Task NativeOnlyExtensionInstallsWithResolvedExecutableAndExecuteBit()
    {
        var vsix = CreateNativeVsix("native-only.vsix", "\"dist/hello\"", ("extension/dist/hello", MachO(arm64: true)));
        using var manager = CreateManager("darwin-arm64");

        var install = await manager.InstallAsync(vsix, new VsixInstallOptions { EnableOnInstall = true });

        Assert.True(install.Succeeded, install.FailureMessage);
        var ext = install.Extension!;
        Assert.False(ext.HasNodeMainEntry);
        Assert.True(ext.HasNativeMainEntry);
        Assert.True(ext.CanActivateInNativeHost);
        Assert.False(ext.CanActivateInNodeHost);
        Assert.Equal(Path.Combine(Path.GetFullPath(ext.EntryDirectory), "dist", "hello"), ext.ResolvedNativeEntryPath);
        Assert.Equal("none", ext.Manifest.NativeMain!.DocumentSync);
        Assert.DoesNotContain(install.Snapshot.ActivatableNodeExtensions, e => e.ExtensionId == ext.ExtensionId);
        if (!OperatingSystem.IsWindows())
            Assert.True(File.GetUnixFileMode(ext.ResolvedNativeEntryPath!).HasFlag(UnixFileMode.UserExecute));
    }

    [Fact]
    public async Task PerPlatformPathMapPicksHostPlatformAndKeepsNodeEntry()
    {
        var vsix = CreateNativeVsix(
            "dual.vsix",
            """{ "path": { "darwin-arm64": "dist/arm/hello", "darwin-x64": "dist/x64/hello" }, "protocol": 2, "documentSync": "none", "dev": { "command": "dotnet", "args": ["run"] } }""",
            ("extension/dist/arm/hello", MachO(arm64: true)),
            ("extension/dist/x64/hello", MachO(arm64: false)),
            ("extension/extension.cjs", "exports.activate = () => {};"u8.ToArray()),
            main: "./extension.cjs");
        using var manager = CreateManager("darwin-x64");

        var install = await manager.InstallAsync(vsix, new VsixInstallOptions { EnableOnInstall = true });

        Assert.True(install.Succeeded, install.FailureMessage);
        var ext = install.Extension!;
        Assert.True(ext.HasNodeMainEntry);
        Assert.EndsWith(Path.Combine("dist", "x64", "hello"), ext.ResolvedNativeEntryPath, StringComparison.Ordinal);
        var native = ext.Manifest.NativeMain!;
        Assert.Equal(2, native.Executables.Count);
        Assert.Equal("dotnet", native.DevCommand);
        Assert.Equal(["run"], native.DevArguments);
    }

    [Theory]
    [InlineData("\"dist/hello\"", "darwin-arm64")]
    [InlineData("""{ "path": { "darwin-arm64": "dist/hello" } }""", null)]
    public async Task WrongArchitectureBinaryIsRejectedAtInstall(string nativeMainJson, string? packageTargetPlatform)
    {
        var vsix = CreateNativeVsix("wrong-arch.vsix", nativeMainJson, [("extension/dist/hello", MachO(arm64: false))], main: null, packageTargetPlatform);
        using var manager = CreateManager("darwin-arm64");

        var install = await manager.InstallAsync(vsix, new VsixInstallOptions { EnableOnInstall = true });

        Assert.False(install.Succeeded);
        Assert.Null(manager.GetSnapshot().FindExtension("acme.native-demo"));
    }

    [Theory]
    [InlineData("\"dist/missing\"")]
    [InlineData("\"../escape\"")]
    [InlineData("\"/abs/hello\"")]
    [InlineData("""{ "path": "dist/hello", "protocol": 99 }""")]
    [InlineData("""{ "path": "dist/hello", "documentSync": "sometimes" }""")]
    [InlineData("""{ "protocol": 2 }""")]
    public async Task InvalidNativeMainIsRejectedAtInspection(string nativeMainJson)
    {
        var vsix = CreateNativeVsix("invalid.vsix", nativeMainJson, ("extension/dist/hello", MachO(arm64: true)));
        using var manager = CreateManager("darwin-arm64");

        var result = await manager.InspectVsixAsync(vsix);

        Assert.False(result.Succeeded);
        Assert.Contains("nativeMain", result.FailureMessage, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- SDK protocol (in-process)

    [Fact]
    public async Task SdkQuickPickCallbackPrecedesItemsEventAndCommandsAutoActivate()
    {
        await using var harness = await SdkHarness.StartAsync(() => new QuickPickProbeExtension());

        var init = await harness.RequestAsync("initialize", w =>
        {
            w.WriteNumber("clientProtocolVersion", 2);
            w.WriteNumber("generation", 7);
            w.WriteStartArray("requiredCapabilities");
            w.WriteStringValue("explicitActivation");
            w.WriteEndArray();
            w.WriteStartArray("extensionPaths");
            w.WriteStringValue(harness.ExtensionDirectory);
            w.WriteEndArray();
        });
        Assert.Equal("native", init.GetProperty("hostKind").GetString());
        Assert.Contains("explicitActivation", init.GetProperty("capabilities").EnumerateArray().Select(static c => c.GetString()));

        // Not activated yet: executeCommand activates with onCommand:<id>, which registers the command first.
        var execute = harness.SendRequest("executeCommand", w =>
        {
            w.WriteString("command", "probe.pick");
            w.WriteStartArray("args");
            w.WriteEndArray();
        });

        var callback = await harness.NextAsync(m => m.GetProperty("kind").GetString() == "callback");
        Assert.Equal("showQuickPick", callback.GetProperty("method").GetString());
        int instance = callback.GetProperty("params").GetProperty("instance").GetInt32();

        var items = await harness.NextAsync(m => m.GetProperty("kind").GetString() == "event" && m.GetProperty("event").GetString() == "quickPickItems");
        // Wire order: the callback must precede its items event, or AwA.Code would drop the items for an unknown instance.
        Assert.True(
            harness.Seen.FindIndex(m => m.GetRawText() == callback.GetRawText()) <
            harness.Seen.FindIndex(m => m.GetRawText() == items.GetRawText()));
        var itemParams = items.GetProperty("params");
        Assert.Equal(instance, itemParams.GetProperty("instance").GetInt32());
        var second = itemParams.GetProperty("items")[1];
        Assert.Equal("beta", second.GetProperty("label").GetString());

        harness.SendCallbackResponse(callback.GetProperty("id").GetInt32(), w =>
        {
            w.WriteBoolean("accepted", true);
            w.WriteNumber("selectedHandle", second.GetProperty("handle").GetInt32());
        });

        var result = await execute;
        Assert.Equal("beta|onCommand:probe.pick", result.GetProperty("result").GetString());
        Assert.Contains(harness.Seen, m => m.GetProperty("kind").GetString() == "event" &&
            m.GetProperty("event").GetString() == "commandRegistered");

        await harness.RequestAsync("shutdown", static _ => { });
    }

    [Fact]
    public async Task SdkRejectsUnknownMethodAndRequestsBeforeInitialize()
    {
        await using var harness = await SdkHarness.StartAsync(() => new QuickPickProbeExtension());

        var early = await harness.RequestRawAsync("activate", static w => w.WriteString("reason", "*"));
        Assert.False(early.GetProperty("ok").GetBoolean());
        Assert.Equal("NOT_INITIALIZED", early.GetProperty("error").GetProperty("code").GetString());

        await harness.RequestAsync("initialize", w => w.WriteNumber("clientProtocolVersion", 2));
        var unknown = await harness.RequestRawAsync("provideNotebookCellStatusBarItems", static _ => { });
        Assert.False(unknown.GetProperty("ok").GetBoolean());
        Assert.Equal("UNSUPPORTED_METHOD", unknown.GetProperty("error").GetProperty("code").GetString());

        await harness.RequestAsync("shutdown", static _ => { });
    }

    [Fact]
    public async Task SdkMirrorsDocumentsAndSendsOneBasedWorkspaceEdits()
    {
        await using var harness = await SdkHarness.StartAsync(() => new DocumentProbeExtension());
        var init = await harness.RequestAsync("initialize", w => w.WriteNumber("clientProtocolVersion", 2));
        var caps = init.GetProperty("capabilities").EnumerateArray().Select(static c => c.GetString()).ToArray();
        Assert.Contains("documentsAndEditorsDelta", caps);
        Assert.Contains("reverseWorkspaceEdit", caps);

        const string uri = "file:///tmp/awacode-probe/A.cs";
        await harness.RequestAsync("syncDocumentsAndEditorsDelta", w =>
        {
            w.WriteNull("removedDocuments");
            w.WriteStartArray("addedDocuments");
            w.WriteStartObject();
            w.WriteString("uri", uri);
            w.WriteString("languageId", "csharp");
            w.WriteNumber("versionId", 1);
            w.WriteStartArray("lines");
            w.WriteStringValue("class A");
            w.WriteStringValue("{");
            w.WriteStringValue("}");
            w.WriteEndArray();
            w.WriteString("eol", "\n");
            w.WriteBoolean("isDirty", false);
            w.WriteString("encoding", "utf8");
            w.WriteBoolean("isReadonly", false);
            w.WriteEndObject();
            w.WriteEndArray();
            w.WriteNull("removedEditors");
            w.WriteStartArray("addedEditors");
            w.WriteStartObject();
            w.WriteString("id", "editor-1");
            w.WriteString("documentUri", uri);
            w.WriteStartArray("selections");
            w.WriteStartObject();
            w.WriteNumber("selectionStartLineNumber", 1);
            w.WriteNumber("selectionStartColumn", 1);
            w.WriteNumber("positionLineNumber", 1);
            w.WriteNumber("positionColumn", 6);
            w.WriteEndObject();
            w.WriteEndArray();
            w.WriteStartArray("visibleRanges");
            w.WriteEndArray();
            w.WriteNumber("viewColumn", 1);
            w.WriteStartObject("options");
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteEndArray();
            w.WriteBoolean("hasNewActiveEditor", true);
            w.WriteString("newActiveEditor", "editor-1");
        });

        // "class A" -> "class AB" (1-based column 8 == 0-based character 7).
        await harness.RequestAsync("syncDocumentChange", w =>
        {
            w.WriteString("uri", uri);
            w.WriteNumber("versionId", 2);
            w.WriteString("eol", "\n");
            w.WriteBoolean("isDirty", true);
            w.WriteBoolean("isUndoing", false);
            w.WriteBoolean("isRedoing", false);
            w.WriteBoolean("isFlush", false);
            w.WriteBoolean("isEolChange", false);
            w.WriteStartArray("changes");
            w.WriteStartObject();
            w.WriteStartObject("range");
            w.WriteNumber("startLineNumber", 1);
            w.WriteNumber("startColumn", 8);
            w.WriteNumber("endLineNumber", 1);
            w.WriteNumber("endColumn", 8);
            w.WriteEndObject();
            w.WriteNumber("rangeOffset", 7);
            w.WriteNumber("rangeLength", 0);
            w.WriteString("text", "B");
            w.WriteEndObject();
            w.WriteEndArray();
        });

        var info = await harness.RequestAsync("executeCommand", w =>
        {
            w.WriteString("command", "probe.doc.info");
            w.WriteStartArray("args");
            w.WriteEndArray();
        });
        Assert.Equal("csharp|2|True|class AB\n{\n}|5|1", info.GetProperty("result").GetString());

        var edit = harness.SendRequest("executeCommand", w =>
        {
            w.WriteString("command", "probe.doc.edit");
            w.WriteStartArray("args");
            w.WriteEndArray();
        });
        var callback = await harness.NextAsync(m => m.GetProperty("kind").GetString() == "callback");
        Assert.Equal("applyWorkspaceEdit", callback.GetProperty("method").GetString());
        var textEdit = callback.GetProperty("params").GetProperty("textEdits")[0];
        Assert.Equal(uri, textEdit.GetProperty("uri").GetString());
        Assert.Equal(2, textEdit.GetProperty("versionId").GetInt32());
        Assert.Equal("// x\n", textEdit.GetProperty("text").GetString());
        var range = textEdit.GetProperty("range");
        Assert.Equal(2, range.GetProperty("startLineNumber").GetInt32());
        Assert.Equal(1, range.GetProperty("startColumn").GetInt32());
        harness.SendCallbackResponse(callback.GetProperty("id").GetInt32(), static w =>
        {
            w.WriteBoolean("applied", true);
            w.WriteNull("rejectionReason");
        });
        Assert.Equal("True", (await edit.WaitAsync(TimeSpan.FromSeconds(10))).GetProperty("result").GetString());

        await harness.RequestAsync("syncDocumentClose", w => w.WriteString("uri", uri));
        var closed = await harness.RequestAsync("executeCommand", w =>
        {
            w.WriteString("command", "probe.doc.info");
            w.WriteStartArray("args");
            w.WriteEndArray();
        });
        Assert.Equal("none|0", closed.GetProperty("result").GetString());

        await harness.RequestAsync("shutdown", static _ => { });
    }

    [Fact]
    public async Task SdkLanguageProvidersAndDiagnosticsUseWireFormat()
    {
        await using var harness = await SdkHarness.StartAsync(() => new LanguageProbeExtension());
        var init = await harness.RequestAsync("initialize", w => w.WriteNumber("clientProtocolVersion", 2));
        var caps = init.GetProperty("capabilities").EnumerateArray().Select(static c => c.GetString()).ToArray();
        Assert.Contains("languageFeatures", caps);
        Assert.Contains("diagnostics", caps);
        await harness.RequestAsync("activate", static w => w.WriteString("reason", "*"));

        var registered = new List<JsonElement>();
        for (int i = 0; i < 3; i++)
            registered.Add((await harness.NextAsync(static m => m.GetProperty("kind").GetString() == "event" &&
                m.GetProperty("event").GetString() == "languageFeatureRegistered")).GetProperty("params"));
        Assert.Equal(["codeLens", "hover", "definition"], registered.Select(static r => r.GetProperty("kind").GetString()));
        var selector = registered[0].GetProperty("selectors")[0];
        Assert.Equal("csharp", selector.GetProperty("language").GetString());
        Assert.Equal("file", selector.GetProperty("scheme").GetString());
        int lensHandle = registered[0].GetProperty("handle").GetInt32();
        int hoverHandle = registered[1].GetProperty("handle").GetInt32();
        int definitionHandle = registered[2].GetProperty("handle").GetInt32();

        const string uri = "file:///tmp/awacode-probe/B.cs";
        await harness.RequestAsync("syncDocumentsAndEditorsDelta", w =>
        {
            w.WriteStartArray("addedDocuments");
            w.WriteStartObject();
            w.WriteString("uri", uri);
            w.WriteString("languageId", "csharp");
            w.WriteNumber("versionId", 1);
            w.WriteStartArray("lines");
            w.WriteStringValue("class Alpha { }");
            w.WriteStringValue("// TODO");
            w.WriteEndArray();
            w.WriteString("eol", "\n");
            w.WriteEndObject();
            w.WriteEndArray();
        });

        // Opening the document makes the probe publish a diagnostic (0-based line 1 -> wire line 2, Warning -> 4).
        var diagnostics = (await harness.NextAsync(static m => m.GetProperty("kind").GetString() == "event" &&
            m.GetProperty("event").GetString() == "diagnosticsChanged")).GetProperty("params");
        Assert.Equal("probe", diagnostics.GetProperty("owner").GetString());
        var marker = diagnostics.GetProperty("entries")[0].GetProperty("markers")[0];
        Assert.Equal(4, marker.GetProperty("severity").GetInt32());
        Assert.Equal(2, marker.GetProperty("startLineNumber").GetInt32());
        Assert.Equal(4, marker.GetProperty("startColumn").GetInt32());
        Assert.Equal("todo", marker.GetProperty("code").GetString());

        var lenses = await harness.RequestAsync("provideCodeLenses", w =>
        {
            w.WriteNumber("handle", lensHandle);
            w.WriteString("uri", uri);
        });
        var lens = lenses.GetProperty("lenses")[0];
        Assert.Equal(1, lens.GetProperty("startLineNumber").GetInt32());
        Assert.Equal("probe.run", lens.GetProperty("commandId").GetString());
        Assert.Equal("Run Alpha", lens.GetProperty("commandTitle").GetString());
        Assert.Equal("[\"Alpha\",2]", lens.GetProperty("commandArgumentsJson").GetString());

        // Wire position (1, 8) is 0-based (0, 7): inside "Alpha".
        var hover = await harness.RequestAsync("provideHover", w =>
        {
            w.WriteNumber("handle", hoverHandle);
            w.WriteString("uri", uri);
            w.WriteNumber("lineNumber", 1);
            w.WriteNumber("column", 8);
        });
        Assert.Equal("word `Alpha`", hover.GetProperty("hover").GetProperty("contents")[0].GetString());
        Assert.Equal(7, hover.GetProperty("hover").GetProperty("range").GetProperty("startColumn").GetInt32());

        var definition = await harness.RequestAsync("provideDefinition", w =>
        {
            w.WriteNumber("handle", definitionHandle);
            w.WriteString("uri", uri);
            w.WriteNumber("lineNumber", 1);
            w.WriteNumber("column", 8);
        });
        var location = definition.GetProperty("locations")[0];
        Assert.Equal(uri, location.GetProperty("uri").GetString());
        Assert.Equal(1, location.GetProperty("startLineNumber").GetInt32());

        // Unknown documents and handles yield empty results instead of errors.
        var missing = await harness.RequestAsync("provideCodeLenses", w =>
        {
            w.WriteNumber("handle", lensHandle);
            w.WriteString("uri", "file:///tmp/awacode-probe/missing.cs");
        });
        Assert.Equal(0, missing.GetProperty("lenses").GetArrayLength());

        await harness.RequestAsync("shutdown", static _ => { });
        // Deactivation disposes subscriptions: the providers unregister and the collection is cleared.
        await harness.NextAsync(static m => m.GetProperty("kind").GetString() == "event" &&
            m.GetProperty("event").GetString() == "diagnosticsCleared");
        await harness.NextAsync(static m => m.GetProperty("kind").GetString() == "event" &&
            m.GetProperty("event").GetString() == "languageFeatureUnregistered");
    }

    [Fact]
    public async Task SdkTreeViewServesStableHandlesAndQuickPickCoalescesUpdates()
    {
        await using var harness = await SdkHarness.StartAsync(() => new TreeAndQuickPickProbeExtension());
        var init = await harness.RequestAsync("initialize", w => w.WriteNumber("clientProtocolVersion", 2));
        var caps = init.GetProperty("capabilities").EnumerateArray().Select(static c => c.GetString()).ToArray();
        Assert.Contains("treeViews", caps);
        Assert.Contains("quickInputSessions", caps);
        await harness.RequestAsync("activate", static w => w.WriteString("reason", "onView:probe.tree"));

        var registered = (await harness.NextAsync(static m => m.GetProperty("kind").GetString() == "event" &&
            m.GetProperty("event").GetString() == "ui/treeViewRegister")).GetProperty("params");
        Assert.Equal("probe.tree", registered.GetProperty("treeViewId").GetString());

        var roots = (await harness.RequestAsync("treeView/getChildren", static w =>
        {
            w.WriteString("treeViewId", "probe.tree");
            w.WriteNull("parentHandle");
        })).GetProperty("items");
        Assert.Equal(2, roots.GetArrayLength());
        Assert.Equal("id:a", roots[0].GetProperty("handle").GetString());
        Assert.Equal(1, roots[0].GetProperty("collapsibleState").GetInt32());
        string second = roots[1].GetProperty("handle").GetString()!;
        Assert.Equal("/1:b", second); // No Id: position-based handle.

        var children = (await harness.RequestAsync("treeView/getChildren", static w =>
        {
            w.WriteString("treeViewId", "probe.tree");
            w.WriteString("parentHandle", "id:a");
        })).GetProperty("items");
        var child = Assert.Single(children.EnumerateArray());
        Assert.Equal("a.1", child.GetProperty("label").GetString());
        Assert.Equal("id:a", child.GetProperty("parentHandle").GetString());
        Assert.Equal("probe.open", child.GetProperty("commandId").GetString());
        Assert.Equal("[\"a.1\"]", child.GetProperty("commandArgumentsJson").GetString());

        var unknown = (await harness.RequestAsync("treeView/getChildren", static w =>
        {
            w.WriteString("treeViewId", "probe.tree");
            w.WriteString("parentHandle", "id:missing");
        })).GetProperty("items");
        Assert.Equal(0, unknown.GetArrayLength());

        // QuickPick: Title + Items + Show in one turn produce exactly one createOrUpdateQuickInput.
        var pick = harness.SendRequest("executeCommand", static w =>
        {
            w.WriteString("command", "probe.pick");
            w.WriteStartArray("args");
            w.WriteEndArray();
        });
        var first = await harness.NextAsync(static m => m.GetProperty("kind").GetString() == "callback");
        Assert.Equal("createOrUpdateQuickInput", first.GetProperty("method").GetString());
        var state = first.GetProperty("params").GetProperty("state");
        int sessionId = state.GetProperty("sessionId").GetInt32();
        Assert.True(state.GetProperty("visible").GetBoolean());
        Assert.Equal("Probe", state.GetProperty("title").GetString());
        Assert.Equal(3, state.GetProperty("items").GetArrayLength());
        harness.SendCallbackResponse(first.GetProperty("id").GetInt32(), static w => w.WriteBoolean("ok", true));

        await harness.RequestAsync("quickInputDidChangeValue", w =>
        {
            w.WriteNumber("sessionId", sessionId);
            w.WriteString("value", "be");
        });
        var filtered = await harness.NextAsync(static m => m.GetProperty("kind").GetString() == "callback");
        var filteredState = filtered.GetProperty("params").GetProperty("state");
        Assert.Equal("be", filteredState.GetProperty("value").GetString());
        Assert.Equal("beta", Assert.Single(filteredState.GetProperty("items").EnumerateArray()).GetProperty("label").GetString());
        Assert.True(filteredState.GetProperty("updateSequence").GetInt64() > state.GetProperty("updateSequence").GetInt64());
        // The first show applies everything; later updates name only what the extension changed (not the echoed value).
        Assert.Equal(0, first.GetProperty("params").GetProperty("changedProperties").GetArrayLength());
        Assert.Equal(["items"], filtered.GetProperty("params").GetProperty("changedProperties").EnumerateArray().Select(static p => p.GetString()));
        harness.SendCallbackResponse(filtered.GetProperty("id").GetInt32(), static w => w.WriteBoolean("ok", true));

        await harness.RequestAsync("quickInputDidChangeSelection", w =>
        {
            w.WriteNumber("sessionId", sessionId);
            w.WriteStartArray("handles");
            w.WriteNumberValue(0);
            w.WriteEndArray();
        });
        await harness.RequestAsync("quickInputDidAccept", w => w.WriteNumber("sessionId", sessionId));

        // Accept → Hide (visible=false update) → command returns → Dispose.
        var hidden = await harness.NextAsync(static m => m.GetProperty("kind").GetString() == "callback");
        Assert.False(hidden.GetProperty("params").GetProperty("state").GetProperty("visible").GetBoolean());
        harness.SendCallbackResponse(hidden.GetProperty("id").GetInt32(), static w => w.WriteBoolean("ok", true));
        var disposed = await harness.NextAsync(static m => m.GetProperty("kind").GetString() == "callback");
        Assert.Equal("disposeQuickInput", disposed.GetProperty("method").GetString());
        harness.SendCallbackResponse(disposed.GetProperty("id").GetInt32(), static w => w.WriteBoolean("ok", true));
        Assert.Equal("beta", (await pick.WaitAsync(TimeSpan.FromSeconds(10))).GetProperty("result").GetString());

        await harness.RequestAsync("shutdown", static _ => { });
    }

    [Fact]
    public async Task SdkDebugTerminalAndStateUseWireFormatAndPersist()
    {
        var dataDir = Directory.CreateTempSubdirectory("awacode-native-state-").FullName;
        try
        {
            for (int run = 1; run <= 2; run++)
            {
                await using var harness = await SdkHarness.StartAsync(() => new DebugTerminalStateProbeExtension());
                var init = await harness.RequestAsync("initialize", w =>
                {
                    w.WriteNumber("clientProtocolVersion", 2);
                    w.WriteString("dataDir", dataDir);
                    w.WriteString("workspaceFolder", "/tmp/awacode-probe-ws");
                    w.WriteStartArray("extensionPaths");
                    w.WriteStringValue(harness.ExtensionDirectory);
                    w.WriteEndArray();
                });
                var caps = init.GetProperty("capabilities").EnumerateArray().Select(static c => c.GetString()).ToArray();
                Assert.Contains("debugService", caps);
                Assert.Contains("terminalService", caps);
                await harness.RequestAsync("activate", static w => w.WriteString("reason", "*"));

                var types = (await harness.NextAsync(static m => m.GetProperty("kind").GetString() == "event" &&
                    m.GetProperty("event").GetString() == "debugTypesRegistered")).GetProperty("params");
                Assert.Equal("probe-dbg", types.GetProperty("debugTypes")[0].GetString());

                var result = await harness.RequestAsync("executeCommand", static w =>
                {
                    w.WriteString("command", "probe.run");
                    w.WriteStartArray("args");
                    w.WriteEndArray();
                });
                // globalState counts across processes; workspaceState is keyed by the workspace folder.
                Assert.Equal($"{run}|{run}", result.GetProperty("result").GetString());

                var start = (await harness.NextAsync(static m => m.GetProperty("kind").GetString() == "event" &&
                    m.GetProperty("event").GetString() == "debugStartRequested")).GetProperty("params");
                Assert.Equal("Probe launch", start.GetProperty("name").GetString());
                using (var config = JsonDocument.Parse(start.GetProperty("configJson").GetString()!))
                {
                    Assert.Equal("probe-dbg", config.RootElement.GetProperty("type").GetString());
                    Assert.Equal("launch", config.RootElement.GetProperty("request").GetString());
                }

                var created = (await harness.NextAsync(static m => m.GetProperty("kind").GetString() == "event" &&
                    m.GetProperty("event").GetString() == "terminalCreated")).GetProperty("params");
                string id = created.GetProperty("id").GetString()!;
                Assert.StartsWith("native:probe.sdk:", id, StringComparison.Ordinal);
                Assert.Equal("Probe", created.GetProperty("name").GetString());
                Assert.Equal("-l", created.GetProperty("shellArgs")[0].GetString());
                var sent = (await harness.NextAsync(static m => m.GetProperty("kind").GetString() == "event" &&
                    m.GetProperty("event").GetString() == "terminalSendText")).GetProperty("params");
                Assert.Equal(id, sent.GetProperty("id").GetString());
                Assert.Equal("ls", sent.GetProperty("text").GetString());
                var disposed = (await harness.NextAsync(static m => m.GetProperty("kind").GetString() == "event" &&
                    m.GetProperty("event").GetString() == "terminalDisposed")).GetProperty("params");
                Assert.Equal(id, disposed.GetProperty("id").GetString());

                await harness.RequestAsync("shutdown", static _ => { });
            }
            Assert.True(File.Exists(Path.Combine(dataDir, "probe.sdk", "state.json")));
        }
        finally
        {
            Directory.Delete(dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task SdkInputValidatorMultiPickAndStatusBarColorsUseWireFormat()
    {
        await using var harness = await SdkHarness.StartAsync(() => new InputProbeExtension());
        await harness.RequestAsync("initialize", w =>
        {
            w.WriteNumber("clientProtocolVersion", 2);
            w.WriteStartArray("extensionPaths");
            w.WriteStringValue(harness.ExtensionDirectory);
            w.WriteEndArray();
        });
        await harness.RequestAsync("activate", static w => w.WriteString("reason", "*"));

        var status = (await harness.NextAsync(static m => m.GetProperty("kind").GetString() == "event" &&
            m.GetProperty("event").GetString() == "ui/statusBarSet")).GetProperty("params");
        Assert.Equal("statusBarItem.errorBackground", status.GetProperty("backgroundColor").GetString());
        Assert.Equal("probe.ask", status.GetProperty("commandId").GetString());
        Assert.Equal("[\"x\",1]", status.GetProperty("commandArgumentsJson").GetString());

        // Input box with a validator: AwA.Code asks the host through inputBoxValidate while the user types.
        var ask = harness.SendRequest("executeCommand", static w =>
        {
            w.WriteString("command", "probe.ask");
            w.WriteStartArray("args");
            w.WriteEndArray();
        });
        var box = await harness.NextAsync(static m => m.GetProperty("kind").GetString() == "callback");
        Assert.Equal("showInputBox", box.GetProperty("method").GetString());
        var boxParams = box.GetProperty("params");
        Assert.True(boxParams.GetProperty("options").GetProperty("hasValidator").GetBoolean());
        int instance = boxParams.GetProperty("instance").GetInt32();

        var invalid = await harness.RequestAsync("inputBoxValidate", w =>
        {
            w.WriteNumber("instance", instance);
            w.WriteString("value", "1abc");
        });
        Assert.False(invalid.GetProperty("valid").GetBoolean());
        Assert.Equal("Must start with a letter", invalid.GetProperty("message").GetString());
        Assert.Equal(3, invalid.GetProperty("severity").GetInt32());
        var valid = await harness.RequestAsync("inputBoxValidate", w =>
        {
            w.WriteNumber("instance", instance);
            w.WriteString("value", "abc");
        });
        Assert.True(valid.GetProperty("valid").GetBoolean());

        harness.SendCallbackResponse(box.GetProperty("id").GetInt32(), static w =>
        {
            w.WriteBoolean("accepted", true);
            w.WriteString("value", "abc");
        });
        Assert.Equal("abc", (await ask.WaitAsync(TimeSpan.FromSeconds(10))).GetProperty("result").GetString());
        // The validator is dropped with the input box.
        var after = await harness.RequestAsync("inputBoxValidate", w =>
        {
            w.WriteNumber("instance", instance);
            w.WriteString("value", "1abc");
        });
        Assert.True(after.GetProperty("valid").GetBoolean());

        // canPickMany: the callback result carries selectedHandles.
        var many = harness.SendRequest("executeCommand", static w =>
        {
            w.WriteString("command", "probe.many");
            w.WriteStartArray("args");
            w.WriteEndArray();
        });
        var pick = await harness.NextAsync(static m => m.GetProperty("kind").GetString() == "callback");
        Assert.True(pick.GetProperty("params").GetProperty("options").GetProperty("canPickMany").GetBoolean());
        harness.SendCallbackResponse(pick.GetProperty("id").GetInt32(), static w =>
        {
            w.WriteBoolean("accepted", true);
            w.WriteNull("selectedHandle");
            w.WriteStartArray("selectedHandles");
            w.WriteNumberValue(0);
            w.WriteNumberValue(2);
            w.WriteEndArray();
        });
        Assert.Equal("a,c", (await many.WaitAsync(TimeSpan.FromSeconds(10))).GetProperty("result").GetString());

        await harness.RequestAsync("shutdown", static _ => { });
    }

    // ---------------------------------------------------------------- ExtensionHostClient + real process

    [Fact]
    public async Task ClientDrivesSampleNativeProcessEndToEnd()
    {
        var sample = LocateSampleBuild();
        var statusEntries = new List<ExtensionStatusBarEntry>();
        var outputs = new List<ExtensionOutputChannelUpdate>();
        ExtensionMessageRequest? message = null;

        var client = new ExtensionHostClient(new ExtensionHostLaunchOptions
        {
            Native = new NativeExtensionHostLaunch(SampleExtensionId, sample.Executable, [], sample.ExtensionDirectory, IsDevelopment: false),
            ExtensionPaths = [sample.ExtensionDirectory],
            RequiredCapabilities = ExtensionHostCapabilities.NativeRequired,
            DataDirectory = workspace.PathInRoot("native-data"),
            StartupTimeout = TimeSpan.FromSeconds(30),
            IsWorkspaceTrusted = true,
        });
        client.StatusBarEntryChanged += e => { lock (statusEntries) statusEntries.Add(e); };
        client.OutputChannelUpdated += u => { lock (outputs) outputs.Add(u); };
        client.MessageRequestHandler = (req, _) =>
        {
            message = req;
            return Task.FromResult<int?>(req.Actions.First(a => a.Title == "Dismiss").Handle);
        };

        int pid;
        await using (client)
        {
            var info = await client.StartAsync();
            pid = info.HostPid;
            Assert.Equal(ExtensionHostKind.Native, info.HostKind);
            Assert.Equal(ExtensionHostKind.Native, client.HostKind);
            Assert.False(string.IsNullOrEmpty(info.SdkVersion));

            var registered = await client.ActivateAsync("onStartupFinished");
            Assert.Contains("helloNative.echo", registered);
            Assert.Contains("helloNative.pickColor", registered);

            var echo = await client.ExecuteCommandAsync("helloNative.echo", [42, "two"]);
            Assert.Equal(42, echo.Result.GetProperty("args")[0].GetInt32());
            Assert.Equal("two", echo.Result.GetProperty("args")[1].GetString());
            Assert.Equal("onStartupFinished", echo.Result.GetProperty("activationReason").GetString());
            Assert.Equal(SampleExtensionId, echo.Result.GetProperty("extensionId").GetString());

            await client.ExecuteCommandAsync("helloNative.sayHello");
            Assert.NotNull(message);
            Assert.Equal(ExtensionMessageSeverity.Info, message!.Severity);
            Assert.Contains("NativeAOT", message.Message, StringComparison.Ordinal);

            lock (statusEntries)
            {
                var entry = Assert.Single(statusEntries.Where(static e => e.EntryId == SampleExtensionId + ".hello").Take(1));
                Assert.Equal("helloNative.pickColor", entry.CommandId);
                Assert.Equal(ExtensionStatusBarAlignment.Right, entry.Alignment);
            }
            lock (outputs)
            {
                Assert.Contains(outputs, static u => u.Kind == "register" && u.Label == "Hello Native");
                Assert.Contains(outputs, static u => u.Kind == "append" && (u.Content ?? "").Contains("sayHello → Dismiss", StringComparison.Ordinal));
            }
        }

        Assert.False(client.IsConnected);
        AssertProcessExited(pid);
    }

    [Fact]
    public async Task ClientRejectsNodeBridgeThatClaimsNativeKind()
    {
        // A native launch whose process reports hostKind "node" must fail the handshake (HOST_KIND_MISMATCH).
        var script = workspace.PathInRoot("fake-host.sh");
        if (OperatingSystem.IsWindows())
            return;
        File.WriteAllText(script,
            "#!/bin/sh\nread line\n" +
            "id=$(printf '%s' \"$line\" | sed -E 's/.*\"id\":([0-9]+).*/\\1/')\n" +
            "gen=$(printf '%s' \"$line\" | sed -E 's/.*\"generation\":([0-9]+).*/\\1/')\n" +
            "printf '{\"kind\":\"response\",\"generation\":%s,\"id\":%s,\"ok\":true,\"result\":{\"protocolVersion\":2,\"generation\":%s,\"hostKind\":\"node\",\"capabilities\":[\"bidirectionalCallbacks\",\"commandLifecycleEvents\",\"requestCancellation\",\"explicitActivation\"],\"hostPid\":1,\"bridgePid\":1,\"commit\":\"x\",\"version\":\"x\",\"nodeVersion\":\"\",\"nodeModulesAbi\":\"\",\"proxyIdentifierCount\":0,\"observedMainThreadCalls\":[],\"unsupportedMainThreadCalls\":[]}}\\n' \"$gen\" \"$id\" \"$gen\"\n" +
            "sleep 5\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        await using var client = new ExtensionHostClient(new ExtensionHostLaunchOptions
        {
            Native = new NativeExtensionHostLaunch("acme.fake", script, [], workspace.Root.FullName, IsDevelopment: false),
            RequiredCapabilities = ExtensionHostCapabilities.NativeRequired,
            StartupTimeout = TimeSpan.FromSeconds(10),
        });

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => client.StartAsync());
        Assert.Contains("HOST_KIND_MISMATCH", ex.ToString(), StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- helpers

    internal sealed record SampleBuild(string ExtensionDirectory, string Executable, string OutputDirectory);

    /// <summary>
    /// Locates the hello-native sample build (built through the test project's non-referencing ProjectReference).
    /// The sample's package.json directory doubles as the extension directory.
    /// </summary>
    internal static SampleBuild LocateSampleBuild()
    {
        var baseDir = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        string tfm = baseDir.Name;
        string configuration = baseDir.Parent!.Name;
        var repo = baseDir;
        while (repo is not null && !File.Exists(Path.Combine(repo.FullName, "AwA.Code.slnx")))
            repo = repo.Parent;
        Assert.NotNull(repo);

        var sampleDir = Path.Combine(repo!.FullName, "samples", "native-extensions", "hello-native");
        var outDir = Path.Combine(sampleDir, "bin", configuration, tfm);
        var exe = Path.Combine(outDir, OperatingSystem.IsWindows() ? "hello-native.exe" : "hello-native");
        Assert.True(File.Exists(exe), $"hello-native sample build not found at {exe}.");
        return new SampleBuild(sampleDir, exe, outDir);
    }

    internal static void AssertProcessExited(int pid)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                if (p.HasExited)
                    return;
            }
            catch (ArgumentException)
            {
                return;
            }
            Thread.Sleep(50);
        }
        Assert.Fail($"Native extension host process {pid} is still running.");
    }

    private LocalVsixExtensionManager CreateManager(string targetPlatform) =>
        new(new VsixProfileOptions
        {
            ProfileDirectory = workspace.CreateProfileDirectory($"profile-{Guid.NewGuid():N}"),
            HostEnvironment = new VsixHostEnvironment { VscodeVersion = "1.150.0", TargetPlatform = targetPlatform },
        });

    private string CreateNativeVsix(string fileName, string nativeMainJson, params (string Entry, byte[] Bytes)[] files) =>
        CreateNativeVsix(fileName, nativeMainJson, files, main: null);

    private string CreateNativeVsix(string fileName, string nativeMainJson, (string, byte[]) f1, (string, byte[]) f2, (string, byte[]) f3, string main) =>
        CreateNativeVsix(fileName, nativeMainJson, [f1, f2, f3], main);

    private string CreateNativeVsix(
        string fileName,
        string nativeMainJson,
        IReadOnlyList<(string Entry, byte[] Bytes)> files,
        string? main,
        string? targetPlatform = null)
    {
        string mainProp = (main is null ? "" : $"\"main\": \"{main}\",") +
                          (targetPlatform is null ? "" : $"\"targetPlatform\": \"{targetPlatform}\",");
        string packageJson = $$"""
            {
              "publisher": "acme",
              "name": "native-demo",
              "version": "1.0.0",
              "engines": { "vscode": "^1.90.0" },
              {{mainProp}}
              "activationEvents": ["onCommand:acme.hello"],
              "awa": { "nativeMain": {{nativeMainJson}} },
              "contributes": { "commands": [ { "command": "acme.hello", "title": "Hello" } ] }
            }
            """;
        return workspace.CreateRawZip(fileName, zip =>
        {
            VsixTestWorkspace.WriteTextEntry(zip, "extension/package.json", packageJson);
            foreach (var (entry, bytes) in files)
                VsixTestWorkspace.WriteBinaryEntry(zip, entry, bytes);
        });
    }

    /// <summary>Minimal 64-bit Mach-O header (enough for the platform check, not runnable).</summary>
    internal static byte[] MachO(bool arm64)
    {
        var bytes = new byte[64];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, 0xFEEDFACF);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), arm64 ? 0x0100000Cu : 0x01000007u);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12), 2); // MH_EXECUTE
        return bytes;
    }

    /// <summary>Test extension: a command that shows a two-item QuickPick and returns "label|activationReason".</summary>
    private sealed class QuickPickProbeExtension : Sdk.IAwaExtension
    {
        public Task ActivateAsync(Sdk.ExtensionContext context, CancellationToken cancellation)
        {
            context.Commands.Register("probe.pick", async (Sdk.CommandArgs _, CancellationToken ct) =>
            {
                var picked = await context.Window.ShowQuickPickAsync(["alpha", "beta"], new Sdk.QuickPickOptions { Title = "probe" }, ct);
                return (JsonNode?)JsonValue.Create($"{picked}|{context.ActivationReason}");
            });
            return Task.CompletedTask;
        }
    }

    /// <summary>Test extension: reports the mirrored active editor and inserts a line through workspace.applyEdit.</summary>
    private sealed class DocumentProbeExtension : Sdk.IAwaExtension
    {
        public Task ActivateAsync(Sdk.ExtensionContext context, CancellationToken cancellation)
        {
            context.Commands.Register("probe.doc.info", (Sdk.CommandArgs _, CancellationToken _) =>
            {
                var editor = context.Window.ActiveTextEditor;
                string text = editor is null
                    ? $"none|{context.Workspace.TextDocuments.Count}"
                    : $"{editor.Document.LanguageId}|{editor.Document.Version}|{editor.Document.IsDirty}|{editor.Document.GetText()}|" +
                      $"{editor.Selection.Active.Character}|{context.Workspace.TextDocuments.Count}";
                return Task.FromResult((JsonNode?)JsonValue.Create(text));
            });
            context.Commands.Register("probe.doc.edit", async (Sdk.CommandArgs _, CancellationToken ct) =>
            {
                var document = context.Window.ActiveTextEditor!.Document;
                var edit = new Sdk.WorkspaceEdit();
                edit.Insert(document.Uri, new Sdk.Position(1, 0), "// x\n");
                bool applied = await context.Workspace.ApplyEditAsync(edit, ct);
                return (JsonNode?)JsonValue.Create(applied.ToString());
            });
            return Task.CompletedTask;
        }
    }

    /// <summary>Test extension: CodeLens/hover/definition providers for C# and a TODO diagnostic collection.</summary>
    private sealed class LanguageProbeExtension : Sdk.IAwaExtension
    {
        public Task ActivateAsync(Sdk.ExtensionContext context, CancellationToken cancellation)
        {
            Sdk.DocumentFilter[] csharp = [Sdk.DocumentFilter.ForLanguage("csharp")];
            var languages = context.Languages;
            context.Subscriptions.Add(languages.RegisterCodeLensProvider(csharp, static (document, _) =>
                Task.FromResult<IReadOnlyList<Sdk.CodeLens>>(
                [
                    new Sdk.CodeLens(document.LineAt(0).Range, new Sdk.Command("probe.run", "Run Alpha", [JsonValue.Create("Alpha"), JsonValue.Create(2)])),
                ])));
            context.Subscriptions.Add(languages.RegisterHoverProvider(csharp, static (document, position, _) =>
            {
                var word = document.GetWordRangeAtPosition(position);
                return Task.FromResult<Sdk.Hover?>(word is { } r ? new Sdk.Hover($"word `{document.GetText(r)}`", r) : null);
            }));
            context.Subscriptions.Add(languages.RegisterDefinitionProvider(csharp, static (document, _, _) =>
                Task.FromResult<IReadOnlyList<Sdk.Location>>([new Sdk.Location(document.Uri, new Sdk.TextRange(0, 6, 0, 11))])));

            var collection = languages.CreateDiagnosticCollection("probe");
            context.Subscriptions.Add(collection);
            context.Workspace.DidOpenTextDocument += document =>
            {
                for (int i = 0; i < document.LineCount; i++)
                {
                    int at = document.LineAt(i).Text.IndexOf("TODO", StringComparison.Ordinal);
                    if (at >= 0)
                        collection.Set(document.Uri, [new Sdk.Diagnostic(new Sdk.TextRange(i, at, i, at + 4), "todo here", Sdk.DiagnosticSeverity.Warning) { Code = "todo" }]);
                }
            };
            return Task.CompletedTask;
        }
    }

    /// <summary>Test extension: a two-level tree and a filtering quick pick.</summary>
    private sealed class TreeAndQuickPickProbeExtension : Sdk.IAwaExtension
    {
        public Task ActivateAsync(Sdk.ExtensionContext context, CancellationToken cancellation)
        {
            context.Subscriptions.Add(context.Window.CreateTreeView("probe.tree", new ProbeTree()));
            context.Commands.Register("probe.pick", async (Sdk.CommandArgs _, CancellationToken ct) =>
            {
                Sdk.QuickPickItem[] all = [new("alpha"), new("beta"), new("gamma")];
                var done = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var quickPick = context.Window.CreateQuickPick();
                quickPick.Title = "Probe";
                quickPick.Items = all;
                quickPick.DidChangeValue += value => quickPick.Items = [.. all.Where(i => i.Label.StartsWith(value, StringComparison.Ordinal))];
                quickPick.DidAccept += () =>
                {
                    done.TrySetResult(quickPick.SelectedItems.FirstOrDefault()?.Label);
                    quickPick.Hide();
                };
                quickPick.Show();
                return (JsonNode?)JsonValue.Create(await done.Task);
            });
            return Task.CompletedTask;
        }

        private sealed class ProbeTree : Sdk.TreeDataProvider<string>
        {
            public override Task<IReadOnlyList<string>> GetRootsAsync(CancellationToken cancellation) =>
                Task.FromResult<IReadOnlyList<string>>(["a", "b"]);

            public override Task<IReadOnlyList<string>> GetChildrenAsync(string element, CancellationToken cancellation) =>
                Task.FromResult<IReadOnlyList<string>>(element == "a" ? ["a.1"] : []);

            public override Sdk.TreeItem GetTreeItem(string element) => element switch
            {
                "a" => new Sdk.TreeItem("a") { Id = "a", CollapsibleState = Sdk.TreeItemCollapsibleState.Collapsed },
                "b" => new Sdk.TreeItem("b"),
                _ => new Sdk.TreeItem(element) { Command = new Sdk.Command("probe.open", "Open", [JsonValue.Create(element)]) },
            };
        }
    }

    /// <summary>Test extension: a debug provider, a debug start, a terminal round trip and two state counters.</summary>
    private sealed class InputProbeExtension : Sdk.IAwaExtension
    {
        public Task ActivateAsync(Sdk.ExtensionContext context, CancellationToken cancellation)
        {
            var status = context.Window.CreateStatusBarItem("probe");
            status.Text = "Probe";
            status.Command = "probe.ask";
            status.CommandArguments = [JsonValue.Create("x"), JsonValue.Create(1)];
            status.BackgroundColor = "statusBarItem.errorBackground";
            status.Show();
            context.Subscriptions.Add(status);

            context.Commands.Register("probe.ask", async (_, _) =>
                (JsonNode?)JsonValue.Create(await context.Window.ShowInputBoxAsync(new Sdk.InputBoxOptions
                {
                    Prompt = "Name",
                    ValidateInput = static value => Task.FromResult(value.Length > 0 && char.IsLetter(value[0]) ? null : "Must start with a letter"),
                })));
            context.Commands.Register("probe.many", async (_, _) =>
            {
                var picked = await context.Window.ShowQuickPickManyAsync([new Sdk.QuickPickItem("a"), new Sdk.QuickPickItem("b"), new Sdk.QuickPickItem("c")]);
                return (JsonNode?)JsonValue.Create(picked is null ? null : string.Join(",", picked.Select(static p => p.Label)));
            });
            return Task.CompletedTask;
        }
    }

    private sealed class DebugTerminalStateProbeExtension : Sdk.IAwaExtension
    {
        public Task ActivateAsync(Sdk.ExtensionContext context, CancellationToken cancellation)
        {
            context.Subscriptions.Add(context.Debug.RegisterDebugConfigurationProvider("probe-dbg", new ProbeDebugProvider()));
            context.Commands.Register("probe.run", async (Sdk.CommandArgs _, CancellationToken _) =>
            {
                int global = (int)context.GlobalState.GetNumber("n") + 1;
                await context.GlobalState.UpdateAsync("n", JsonValue.Create(global));
                int local = (int)context.WorkspaceState.GetNumber("n") + 1;
                await context.WorkspaceState.UpdateAsync("n", JsonValue.Create(local));

                await context.Debug.StartDebuggingAsync(new JsonObject { ["type"] = "probe-dbg", ["request"] = "launch", ["name"] = "Probe launch" });
                using (var terminal = context.Window.CreateTerminal("Probe", "/bin/sh", ["-l"]))
                    terminal.SendText("ls");
                return (JsonNode?)JsonValue.Create($"{global}|{local}");
            });
            return Task.CompletedTask;
        }

        private sealed class ProbeDebugProvider : Sdk.DebugConfigurationProvider;
    }

    /// <summary>Runs <see cref="Sdk.NativeHostRuntime"/> in-process over anonymous pipes and records every frame it writes.</summary>
    private sealed class SdkHarness : IAsyncDisposable
    {
        private readonly AnonymousPipeServerStream toHost;
        private readonly AnonymousPipeClientStream hostIn;
        private readonly AnonymousPipeServerStream fromHost;
        private readonly AnonymousPipeClientStream hostOut;
        private readonly StreamWriter writer;
        private readonly StreamReader reader;
        private readonly Task<int> run;
        private readonly List<JsonElement> pending = [];
        private readonly Thread pump;
        private TaskCompletionSource frameArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool pumpEnded;
        private int nextId;

        private SdkHarness(Func<Sdk.IAwaExtension> factory, string extensionDirectory)
        {
            ExtensionDirectory = extensionDirectory;
            toHost = new AnonymousPipeServerStream(PipeDirection.Out);
            hostIn = new AnonymousPipeClientStream(PipeDirection.In, toHost.ClientSafePipeHandle);
            fromHost = new AnonymousPipeServerStream(PipeDirection.In);
            hostOut = new AnonymousPipeClientStream(PipeDirection.Out, fromHost.ClientSafePipeHandle);
            writer = new StreamWriter(toHost, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            reader = new StreamReader(fromHost, new UTF8Encoding(false));

            var connection = new Sdk.HostConnection(hostOut, new StreamReader(hostIn, new UTF8Encoding(false)));
            var runtime = new Sdk.NativeHostRuntime(connection, factory);
            run = Task.Run(runtime.RunAsync);
            pump = new Thread(Pump) { IsBackground = true, Name = "native-sdk-test-pump" };
            pump.Start();
        }

        public string ExtensionDirectory { get; }
        public List<JsonElement> Seen { get; } = [];

        public static Task<SdkHarness> StartAsync(Func<Sdk.IAwaExtension> factory)
        {
            var dir = Directory.CreateTempSubdirectory("awacode-native-sdk-").FullName;
            File.WriteAllText(Path.Combine(dir, "package.json"), """{ "publisher": "probe", "name": "sdk", "version": "1.0.0" }""");
            return Task.FromResult(new SdkHarness(factory, dir));
        }

        public Task<JsonElement> SendRequest(string method, Action<Utf8JsonWriter> writeParams)
        {
            int id = Interlocked.Increment(ref nextId);
            Write(w =>
            {
                w.WriteString("kind", "request");
                w.WriteNumber("generation", 7);
                w.WriteNumber("id", id);
                w.WriteString("method", method);
                w.WriteStartObject("params");
                writeParams(w);
                w.WriteEndObject();
            });
            return AwaitResultAsync(id);
        }

        private async Task<JsonElement> AwaitResultAsync(int id)
        {
            var response = await NextAsync(m => m.GetProperty("kind").GetString() == "response" && m.GetProperty("id").GetInt32() == id);
            Assert.True(response.GetProperty("ok").GetBoolean(), response.GetRawText());
            return response.TryGetProperty("result", out var result) ? result : default;
        }

        public Task<JsonElement> RequestAsync(string method, Action<Utf8JsonWriter> writeParams) =>
            SendRequest(method, writeParams).WaitAsync(TimeSpan.FromSeconds(10));

        public async Task<JsonElement> RequestRawAsync(string method, Action<Utf8JsonWriter> writeParams)
        {
            int id = Interlocked.Increment(ref nextId);
            Write(w =>
            {
                w.WriteString("kind", "request");
                w.WriteNumber("generation", 7);
                w.WriteNumber("id", id);
                w.WriteString("method", method);
                w.WriteStartObject("params");
                writeParams(w);
                w.WriteEndObject();
            });
            return await NextAsync(m => m.GetProperty("kind").GetString() == "response" && m.GetProperty("id").GetInt32() == id);
        }

        public void SendCallbackResponse(int id, Action<Utf8JsonWriter> writeResult) =>
            Write(w =>
            {
                w.WriteString("kind", "callbackResponse");
                w.WriteNumber("generation", 7);
                w.WriteNumber("id", id);
                w.WriteBoolean("ok", true);
                w.WriteStartObject("result");
                writeResult(w);
                w.WriteEndObject();
            });

        /// <summary>Returns the first frame (in wire order) matching <paramref name="predicate"/> that was not consumed yet.</summary>
        public async Task<JsonElement> NextAsync(Func<JsonElement, bool> predicate)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (true)
            {
                Task changed;
                lock (pending)
                {
                    int index = pending.FindIndex(m => predicate(m));
                    if (index >= 0)
                    {
                        var match = pending[index];
                        pending.RemoveAt(index);
                        return match;
                    }
                    if (pumpEnded)
                        throw new EndOfStreamException("Native host closed its output.");
                    changed = frameArrived.Task;
                }

                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                    throw new TimeoutException("Timed out waiting for a native host frame.");
                await changed.WaitAsync(remaining);
            }
        }

        /// <summary>Single reader: moves every frame the host writes into <see cref="pending"/>.</summary>
        private void Pump()
        {
            try
            {
                while (reader.ReadLine() is { } line)
                {
                    var element = JsonDocument.Parse(line).RootElement.Clone();
                    lock (pending)
                    {
                        pending.Add(element);
                        Seen.Add(element);
                        frameArrived.TrySetResult();
                        frameArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    }
                }
            }
            catch (IOException)
            {
            }
            finally
            {
                lock (pending)
                {
                    pumpEnded = true;
                    frameArrived.TrySetResult();
                }
            }
        }

        private void Write(Action<Utf8JsonWriter> body)
        {
            var buffer = new MemoryStream();
            using (var w = new Utf8JsonWriter(buffer))
            {
                w.WriteStartObject();
                body(w);
                w.WriteEndObject();
            }
            lock (writer)
                writer.WriteLine(Encoding.UTF8.GetString(buffer.ToArray()));
        }

        public async ValueTask DisposeAsync()
        {
            try { toHost.Dispose(); } catch { }
            try { await run.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            hostIn.Dispose();
            hostOut.Dispose();
            pump.Join(TimeSpan.FromSeconds(5));
            fromHost.Dispose();
            try { Directory.Delete(ExtensionDirectory, recursive: true); } catch { }
        }
    }
}

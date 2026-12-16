using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.Workspace;
using AwA.Code.Desktop;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class Wave28ExtensionBridgeAndImporterTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-wave28-");
    private readonly IDispatcher? previousDispatcher = Reactive.CurrentThreadDispatcher;
    private readonly TestDispatcher queue = new();

    public Wave28ExtensionBridgeAndImporterTests()
    {
        Reactive.CurrentThreadDispatcher = queue;
    }

    private static ExtensionHostBundleLocation RequireRealHost()
    {
        if (ExtensionHostLocator.TryLocate(out var bundle) && bundle is not null)
            return bundle;

        Assert.Fail(
            "Real Extension Host test was invoked, but no built Code OSS Extension Host bundle was found. " +
            "Build it with: node src/AwA.Code.ExtensionHost/build.mjs --offline");
        throw new InvalidOperationException();
    }

    // ---- Part A: ExtensionHost Performance & Memory Tests ----

    [Fact]
    public void CircularCharRing_CapsAt64KiBAndPreservesExactTail()
    {
        var ring = new CircularCharRing(ExtensionHostClient.MaxStderrBufferChars);
        Assert.Equal(64 * 1024, ring.Capacity);
        Assert.Equal(0, ring.Length);
        Assert.Equal(string.Empty, ring.ToString());

        // Small appends below capacity
        ring.Append("hello ");
        ring.Append("world");
        Assert.Equal(11, ring.Length);
        Assert.Equal(11, ring.TotalCharsWritten);
        Assert.Equal("hello world", ring.ToString());

        // Stream 160 KiB in varied chunks (> 2.5x cap)
        var expectedTail = new StringBuilder();
        expectedTail.Append("hello world");
        for (int i = 0; i < 200; i++)
        {
            string chunk = $"[line-{i:D4}:stderr-payload-{new string((char)('a' + (i % 26)), 800)}]\n";
            ring.Append(chunk);
            expectedTail.Append(chunk);
        }

        Assert.Equal(64 * 1024, ring.Length);
        Assert.True(ring.TotalCharsWritten > 160_000);
        var fullExpected = expectedTail.ToString();
        Assert.Equal(fullExpected[^ExtensionHostClient.MaxStderrBufferChars..], ring.ToString());

        // Single chunk larger than capacity keeps exact last 64 KiB
        string huge = new string('X', 70_000) + "TAIL-MARKER-END";
        ring.Append(huge);
        Assert.Equal(64 * 1024, ring.Length);
        var afterHuge = ring.ToString();
        Assert.Equal(huge[^ExtensionHostClient.MaxStderrBufferChars..], afterHuge);
        Assert.EndsWith("TAIL-MARKER-END", afterHuge, StringComparison.Ordinal);

        ring.Clear();
        Assert.Equal(0, ring.Length);
        Assert.Equal(string.Empty, ring.ToString());
    }

    [Theory]
    [InlineData("", new[] { "" })]
    [InlineData("single", new[] { "single" })]
    [InlineData("a\nb\nc", new[] { "a", "b", "c" })]
    [InlineData("a\nb\n", new[] { "a", "b", "" })]
    [InlineData("a\r\nb\r\nc", new[] { "a", "b", "c" })]
    [InlineData("a\r\nb\r\n", new[] { "a", "b", "" })]
    [InlineData("a\r\nb\nc\r\n", new[] { "a", "b", "c", "" })]
    [InlineData("\n", new[] { "", "" })]
    [InlineData("\r\n", new[] { "", "" })]
    public void WriteLinesProperty_SlicesLfAndCrLfWithoutStringSplit(string input, string[] expectedLines)
    {
        var buffer = new ArrayBufferWriter<byte>(128);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            ExtensionHostClient.WriteLinesProperty(writer, "lines", input.AsSpan());
            writer.WriteEndObject();
        }

        using var doc = JsonDocument.Parse(buffer.WrittenMemory);
        var arr = doc.RootElement.GetProperty("lines");
        Assert.Equal(JsonValueKind.Array, arr.ValueKind);
        var actual = arr.EnumerateArray().Select(static e => e.GetString()).ToArray();
        Assert.Equal(expectedLines, actual);
    }

    [Fact]
    public async Task VoidRpcPendingCall_SkipsJsonElementCloneWhileValueRpcClones()
    {
        await using var client = new ExtensionHostClient(new ExtensionHostLaunchOptions
        {
            BridgeScriptPath = Path.Combine(tempRoot.FullName, "dummy-bridge.mjs"),
        });

        var voidTask = client.RegisterPendingCallForTesting(101, needsResult: false);
        var valueTask = client.RegisterPendingCallForTesting(102, needsResult: true);

        client.ProcessResponseJsonForTesting(
            """{"kind":"response","generation":1,"id":101,"ok":true,"result":{"uri":"file:///a.ts","versionId":5}}""");
        client.ProcessResponseJsonForTesting(
            """{"kind":"response","generation":1,"id":102,"ok":true,"result":{"uri":"file:///b.ts","versionId":9}}""");

        var voidResult = await voidTask;
        Assert.Equal(JsonValueKind.Undefined, voidResult.ValueKind);

        var valueResult = await valueTask;
        Assert.Equal(JsonValueKind.Object, valueResult.ValueKind);
        Assert.Equal("file:///b.ts", valueResult.GetProperty("uri").GetString());
        Assert.Equal(9, valueResult.GetProperty("versionId").GetInt32());
    }

    // ---- Part C: VsCodeProfileImporter Unit Tests ----

    [Fact]
    public void TryDetectVsCodeUserDirectory_RespectsExplicitOverride()
    {
        var existingDir = Path.Combine(tempRoot.FullName, "vscode-user-explicit");
        Directory.CreateDirectory(existingDir);

        var detected = VsCodeProfileImporter.TryDetectVsCodeUserDirectory(existingDir);
        Assert.Equal(Path.GetFullPath(existingDir), detected);

        var missing = VsCodeProfileImporter.TryDetectVsCodeUserDirectory(Path.Combine(tempRoot.FullName, "does-not-exist"));
        Assert.Null(missing);
    }

    [Fact]
    public async Task VsCodeProfileImporter_MergesJsoncNonDestructivelyAndSupportsOverwriteAndIdempotentKeybindings()
    {
        var sourceDir = Path.Combine(tempRoot.FullName, "vscode-src");
        var targetDir = Path.Combine(tempRoot.FullName, "awacode-target");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(targetDir);

        // Source settings.json with UTF-8 BOM, // comments, /* */ comments, and trailing comma
        var sourceSettingsJsonc = """
            // VS Code user settings
            {
              /* Editor preferences */
              "editor.tabSize": 2,
              "editor.wordWrap": "on",
              "files.autoSave": "afterDelay",
              "[markdown]": {
                "editor.wordWrap": "bounded",
              },
            }
            """;
        await File.WriteAllBytesAsync(
            Path.Combine(sourceDir, "settings.json"),
            [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(sourceSettingsJsonc)]);

        // Source keybindings.json with JSONC comments, trailing commas, and an intra-file duplicate
        var sourceKeybindingsJsonc = """
            // Custom keybindings
            [
              {
                "key": "Ctrl+Shift+Y",
                "command": "workbench.action.togglePanel",
                "when": "editorTextFocus",
              },
              {
                "key": "ctrl+shift+y",
                "command": "workbench.action.togglePanel",
                "when": "editorTextFocus"
              },
              {
                "key": "alt+shift+f",
                "command": "editor.action.formatDocument"
              },
            ]
            """;
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "keybindings.json"), sourceKeybindingsJsonc, new UTF8Encoding(false));

        // Pre-existing AwA.Code target settings & keybindings
        await File.WriteAllTextAsync(
            Path.Combine(targetDir, "settings.json"),
            """{"editor.tabSize": 4, "workbench.colorTheme": "Default Dark Modern"}""",
            new UTF8Encoding(false));
        await File.WriteAllTextAsync(
            Path.Combine(targetDir, "keybindings.json"),
            """[{"key": "alt+shift+f", "command": "editor.action.formatDocument"}]""",
            new UTF8Encoding(false));

        // 1. Inspect before import
        var preview = await VsCodeProfileImporter.InspectAsync(sourceDir, targetDir);
        Assert.True(preview.HasSettingsFile);
        Assert.Equal(4, preview.ImportableSettingsCount);
        Assert.Equal(1, preview.ConflictingSettingsCount); // editor.tabSize
        Assert.Contains("editor.wordWrap", preview.PreviewSettingKeys);
        Assert.True(preview.HasKeybindingsFile);
        Assert.Equal(1, preview.ImportableKeybindingsCount); // only Ctrl+Shift+Y is new
        Assert.Equal(2, preview.DuplicateKeybindingsCount); // intra-file dup + alt+shift+f already in target
        Assert.Empty(preview.Warnings);

        // 2. Non-destructive import (OverwriteExistingSettings = false)
        var nonDestructive = await VsCodeProfileImporter.ImportAsync(
            sourceDir,
            targetDir,
            new VsCodeImportOptions(ImportSettings: true, ImportKeybindings: true, OverwriteExistingSettings: false));
        Assert.True(nonDestructive.Succeeded);
        Assert.Null(nonDestructive.ErrorMessage);
        Assert.Equal(3, nonDestructive.ImportedSettingsCount);
        Assert.Equal(1, nonDestructive.SkippedSettingsCount);
        Assert.Equal(1, nonDestructive.ImportedKeybindingsCount);
        Assert.Equal(2, nonDestructive.SkippedKeybindingsCount);

        using (var mergedSettings = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(targetDir, "settings.json"))))
        {
            Assert.Equal(4, mergedSettings.RootElement.GetProperty("editor.tabSize").GetInt32()); // kept existing!
            Assert.Equal("Default Dark Modern", mergedSettings.RootElement.GetProperty("workbench.colorTheme").GetString());
            Assert.Equal("on", mergedSettings.RootElement.GetProperty("editor.wordWrap").GetString());
            Assert.Equal("afterDelay", mergedSettings.RootElement.GetProperty("files.autoSave").GetString());
            Assert.Equal("bounded", mergedSettings.RootElement.GetProperty("[markdown]").GetProperty("editor.wordWrap").GetString());
        }

        using (var mergedKb = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(targetDir, "keybindings.json"))))
        {
            Assert.Equal(2, mergedKb.RootElement.GetArrayLength());
        }

        // 3. Re-importing keybindings is 100% idempotent
        var secondRun = await VsCodeProfileImporter.ImportAsync(
            sourceDir,
            targetDir,
            new VsCodeImportOptions(ImportSettings: true, ImportKeybindings: true, OverwriteExistingSettings: false));
        Assert.True(secondRun.Succeeded);
        Assert.Equal(0, secondRun.ImportedSettingsCount);
        Assert.Equal(4, secondRun.SkippedSettingsCount);
        Assert.Equal(0, secondRun.ImportedKeybindingsCount);
        Assert.Equal(3, secondRun.SkippedKeybindingsCount);

        // 4. OverwriteExistingSettings = true overwrites conflicting keys while keeping AwA.Code-only keys
        var overwriteRun = await VsCodeProfileImporter.ImportAsync(
            sourceDir,
            targetDir,
            new VsCodeImportOptions(ImportSettings: true, ImportKeybindings: false, OverwriteExistingSettings: true));
        Assert.True(overwriteRun.Succeeded);
        Assert.Equal(4, overwriteRun.ImportedSettingsCount);
        Assert.Equal(0, overwriteRun.SkippedSettingsCount);

        using (var overwritten = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(targetDir, "settings.json"))))
        {
            Assert.Equal(2, overwritten.RootElement.GetProperty("editor.tabSize").GetInt32()); // overwritten!
            Assert.Equal("Default Dark Modern", overwritten.RootElement.GetProperty("workbench.colorTheme").GetString()); // preserved!
        }
    }

    [Fact]
    public async Task VsCodeProfileImporter_HandlesMissingAndCorruptFilesSafely()
    {
        var emptySource = Path.Combine(tempRoot.FullName, "empty-src");
        var targetDir = Path.Combine(tempRoot.FullName, "safe-target");
        Directory.CreateDirectory(emptySource);
        Directory.CreateDirectory(targetDir);

        var emptyPreview = await VsCodeProfileImporter.InspectAsync(emptySource, targetDir);
        Assert.False(emptyPreview.HasSettingsFile);
        Assert.False(emptyPreview.HasKeybindingsFile);
        Assert.Equal(0, emptyPreview.ImportableSettingsCount);
        Assert.Equal(0, emptyPreview.ImportableKeybindingsCount);
        Assert.Empty(emptyPreview.Warnings);

        var emptyImport = await VsCodeProfileImporter.ImportAsync(emptySource, targetDir, new VsCodeImportOptions());
        Assert.True(emptyImport.Succeeded);
        Assert.Equal(0, emptyImport.ImportedSettingsCount);
        Assert.Equal(0, emptyImport.ImportedKeybindingsCount);

        // Corrupt source files produce warnings on Inspect and clean failure without touching target on Import
        var corruptSource = Path.Combine(tempRoot.FullName, "corrupt-src");
        Directory.CreateDirectory(corruptSource);
        await File.WriteAllTextAsync(Path.Combine(corruptSource, "settings.json"), "{ invalid json !!!");
        await File.WriteAllTextAsync(Path.Combine(corruptSource, "keybindings.json"), """{"not": "an array"}""");

        var originalTargetSettings = """{"editor.fontSize": 15}""";
        await File.WriteAllTextAsync(Path.Combine(targetDir, "settings.json"), originalTargetSettings);

        var corruptPreview = await VsCodeProfileImporter.InspectAsync(corruptSource, targetDir);
        Assert.True(corruptPreview.HasSettingsFile);
        Assert.True(corruptPreview.HasKeybindingsFile);
        Assert.Equal(2, corruptPreview.Warnings.Count);

        var corruptImport = await VsCodeProfileImporter.ImportAsync(corruptSource, targetDir, new VsCodeImportOptions());
        Assert.False(corruptImport.Succeeded);
        Assert.False(string.IsNullOrWhiteSpace(corruptImport.ErrorMessage));
        Assert.Equal(originalTargetSettings, await File.ReadAllTextAsync(Path.Combine(targetDir, "settings.json")));
    }

    [Fact]
    public void VsCodeImportDialog_LiveWorkbenchEndToEndImportReloadsSettingsKeybindingsAndToast()
    {
        var workspaceDir = Path.Combine(tempRoot.FullName, "wb-workspace");
        var profileDir = Path.Combine(tempRoot.FullName, "wb-profile");
        var vsCodeSourceDir = Path.Combine(tempRoot.FullName, "wb-vscode-src");
        Directory.CreateDirectory(workspaceDir);
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(vsCodeSourceDir);

        var sampleFile = Path.Combine(workspaceDir, "main.cs");
        File.WriteAllText(sampleFile, "Console.WriteLine(\"wave28\");\n", new UTF8Encoding(false));

        File.WriteAllText(
            Path.Combine(vsCodeSourceDir, "settings.json"),
            """
            // Imported from VS Code
            {
              "editor.tabSize": 2,
              "editor.wordWrap": "on",
            }
            """,
            new UTF8Encoding(false));

        File.WriteAllText(
            Path.Combine(vsCodeSourceDir, "keybindings.json"),
            """
            [
              {
                "key": "ctrl+alt+w",
                "command": "workbench.action.showCommands"
              },
            ]
            """,
            new UTF8Encoding(false));

        using var host = new ArcTestHost(1280, 760);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = sampleFile,
            ProfileDirectory = profileDir,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            IsWorkspaceTrusted = true,
        });
        host.Mount(shell);
        DrainUi(host, shell);

        // Open dialog pointing at our temp VS Code directory
        shell.OpenVsCodeImportDialogOnUi(vsCodeSourceDir);
        WaitUiCondition(host, () =>
            shell.IsVsCodeImportDialogOpenOnUi
            && !shell.VsCodeImportBusyState.Peek()
            && shell.VsCodeImportPreviewState.Peek() is not null);

        var preview = shell.VsCodeImportPreviewState.Peek();
        Assert.NotNull(preview);
        Assert.Equal(2, preview!.ImportableSettingsCount);
        Assert.Equal(1, preview.ImportableKeybindingsCount);

        // Verify dialog renders with expected data-slot
        var renderedNode = shell.RenderVsCodeImportDialogOnUi();
        Assert.NotNull(renderedNode);
        var dialogCard = FindNodeBySlot(renderedNode!, "vscode-import-dialog");
        Assert.NotNull(dialogCard);
        Assert.NotNull(FindNodeBySlot(renderedNode!, "vscode-import-settings-checkbox"));
        Assert.NotNull(FindNodeBySlot(renderedNode!, "vscode-import-keybindings-checkbox"));

        // Execute one-click import and verify live config + keybindings + toast notification
        var importResult = RunAndPump(host, () => shell.ExecuteVsCodeImportAsync());
        Assert.True(importResult.Succeeded, importResult.ErrorMessage);
        Assert.Equal(2, importResult.ImportedSettingsCount);
        Assert.Equal(1, importResult.ImportedKeybindingsCount);

        DrainUi(host, shell);

        Assert.False(shell.IsVsCodeImportDialogOpenOnUi);
        Assert.Null(shell.RenderVsCodeImportDialogOnUi());
        Assert.Equal(2, shell.ConfigurationSnapshot.Get<int>("editor.tabSize", fallback: 4));
        Assert.Equal("on", shell.ConfigurationSnapshot.Get<string>("editor.wordWrap", fallback: "off"));
        Assert.True(shell.UserKeybindingsSnapshot.HasUserOverrides);
        Assert.Contains(shell.UserKeybindingsSnapshot.Rules, r => r.CommandId == "workbench.action.showCommands");
        Assert.Contains(shell.Notifications, n => n.Source == shell.L("vscodeImport.sourceVsCode") && n.Severity == NotificationSeverity.Info);
    }

    // ---- Part B + D: Real MIT Code OSS Node Extension Host E2E Test ----

    [RealExtensionHostFact]
    [Trait("Category", "RealExtensionHost")]
    public void RealHost_TerminalTestingDebug_EndToEndZeroUnsupportedCalls()
    {
        var bundle = RequireRealHost();
        var workspaceDir = Path.Combine(tempRoot.FullName, "realhost-ws");
        var extDir = Path.Combine(tempRoot.FullName, "wave28-ext");
        var dataDir = Path.Combine(tempRoot.FullName, "realhost-data");
        var profileDir = Path.Combine(tempRoot.FullName, "realhost-profile");
        Directory.CreateDirectory(workspaceDir);
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(profileDir);

        var filePath = Path.Combine(workspaceDir, "index.ts");
        File.WriteAllText(filePath, "export const v = 28;\n", new UTF8Encoding(false));
        CreateWave28TestExtension(extDir);

        using var host = new ArcTestHost(1280, 760);
        var wbOptions = new WorkbenchOptions
        {
            InitialPath = filePath,
            ProfileDirectory = profileDir,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            IsWorkspaceTrusted = true,
        };
        var shell = new Workbench(wbOptions);
        host.Mount(shell);
        DrainUi(host, shell);

        var manager = new LocalVsixExtensionManager(new VsixProfileOptions { ProfileDirectory = profileDir });
        var trustStore = new ExtensionTrustStore(profileDir);
        var runtime = new ExtensionRuntime(shell, wbOptions, manager, trustStore, ownsManager: true);

        var terminalCreatedEvents = new ConcurrentQueue<ExtensionTerminalCreatedEvent>();
        var terminalShowEvents = new ConcurrentQueue<ExtensionTerminalShowEvent>();
        var terminalSendTextEvents = new ConcurrentQueue<ExtensionTerminalSendTextEvent>();
        var terminalHideEvents = new ConcurrentQueue<ExtensionTerminalHideEvent>();
        var terminalDisposedEvents = new ConcurrentQueue<ExtensionTerminalDisposedEvent>();
        var testRunStartedEvents = new ConcurrentQueue<ExtensionTestRunStartedEvent>();
        var testStateEvents = new ConcurrentQueue<ExtensionTestStateUpdatedEvent>();
        var testOutputEvents = new ConcurrentQueue<ExtensionTestRunOutputEvent>();
        var testRunFinishedEvents = new ConcurrentQueue<ExtensionTestRunFinishedEvent>();
        var debugStartEvents = new ConcurrentQueue<ExtensionDebugStartRequestedEvent>();
        var debugStopEvents = new ConcurrentQueue<ExtensionDebugStopRequestedEvent>();
        var debugConsoleEvents = new ConcurrentQueue<ExtensionDebugConsoleAppendEvent>();

        runtime.ExtensionTerminalCreated += e => terminalCreatedEvents.Enqueue(e);
        runtime.ExtensionTerminalShow += e => terminalShowEvents.Enqueue(e);
        runtime.ExtensionTerminalSendText += e => terminalSendTextEvents.Enqueue(e);
        runtime.ExtensionTerminalHide += e => terminalHideEvents.Enqueue(e);
        runtime.ExtensionTerminalDisposed += e => terminalDisposedEvents.Enqueue(e);
        runtime.ExtensionTestRunStarted += e => testRunStartedEvents.Enqueue(e);
        runtime.ExtensionTestStateUpdated += e => testStateEvents.Enqueue(e);
        runtime.ExtensionTestRunOutput += e => testOutputEvents.Enqueue(e);
        runtime.ExtensionTestRunFinished += e => testRunFinishedEvents.Enqueue(e);
        runtime.ExtensionDebugStartRequested += e => debugStartEvents.Enqueue(e);
        runtime.ExtensionDebugStopRequested += e => debugStopEvents.Enqueue(e);
        runtime.ExtensionDebugConsoleAppended += e => debugConsoleEvents.Enqueue(e);

        var client = new ExtensionHostClient(new ExtensionHostLaunchOptions
        {
            BridgeScriptPath = bundle.BridgeScriptPath,
            ExtHostScriptPath = bundle.ExtHostScriptPath,
            ExtensionPaths = [extDir],
            WorkspaceFolder = workspaceDir,
            DataDirectory = dataDir,
        });

        try
        {
            runtime.AttachTerminalTestingDebugClient(client, client.Generation);

            var info = RunAndPump(host, () => client.StartAsync());
            Assert.True(info.SupportsCapability(ExtensionHostCapabilities.TerminalService));
            Assert.True(info.SupportsCapability(ExtensionHostCapabilities.Testing));
            Assert.True(info.SupportsCapability(ExtensionHostCapabilities.DebugService));

            // 1. TerminalService: createTerminal -> show -> sendText -> hide -> dispose
            var termRes = RunAndPump(host, () => client.ExecuteCommandAsync("wave28.exerciseTerminal"));
            Assert.Equal("Wave28ExtTerm", termRes.Result.GetProperty("name").GetString());

            WaitUiCondition(host, () =>
                !terminalCreatedEvents.IsEmpty
                && !terminalShowEvents.IsEmpty
                && !terminalSendTextEvents.IsEmpty
                && !terminalHideEvents.IsEmpty
                && !terminalDisposedEvents.IsEmpty);

            var created = Assert.Single(terminalCreatedEvents);
            Assert.Equal("Wave28ExtTerm", created.Name);
            Assert.NotNull(created.Env);
            Assert.Equal("1", created.Env!["WAVE28_FLAG"]);

            var shown = Assert.Single(terminalShowEvents);
            Assert.Equal(created.Id, shown.Id);
            Assert.True(shown.PreserveFocus);

            var sent = Assert.Single(terminalSendTextEvents);
            Assert.Equal(created.Id, sent.Id);
            Assert.Equal("echo hi", sent.Text);
            Assert.True(sent.AddNewLine);

            var hidden = Assert.Single(terminalHideEvents);
            Assert.Equal(created.Id, hidden.Id);

            var disposed = Assert.Single(terminalDisposedEvents);
            Assert.Equal(created.Id, disposed.Id);

            // 2. Testing: createTestController -> items (t1, t2) -> createRunProfile -> RunExtensionTestsAsync
            var setupTestingRes = RunAndPump(host, () => client.ExecuteCommandAsync("wave28.setupTesting"));
            Assert.True(setupTestingRes.Result.GetProperty("ready").GetBoolean());

            WaitUiCondition(host, () =>
                runtime.RegisteredTestControllers.Peek().Count == 1
                && runtime.RegisteredTestControllers.Peek()[0].Profiles.Count == 1
                && runtime.GetTestItemsSnapshot("wave28.ctrl").Count == 2);

            var ctrlSnap = Assert.Single(runtime.RegisteredTestControllers.Peek());
            Assert.Equal("wave28.ctrl", ctrlSnap.ControllerId);
            Assert.Equal("Wave28 Tests", ctrlSnap.Label);
            Assert.Equal(2, ctrlSnap.ItemCount);
            var runProfile = Assert.Single(ctrlSnap.Profiles);
            Assert.Equal("Run Wave28", runProfile.Label);
            Assert.Equal(ExtensionTestRunProfileKind.Run, runProfile.Kind);
            Assert.True(runProfile.IsDefault);

            var items = runtime.GetTestItemsSnapshot("wave28.ctrl");
            Assert.Contains(items, i => i.LocalId == "t1" && i.Label == "First Test");
            Assert.Contains(items, i => i.LocalId == "t2" && i.Label == "Second Test");

            // Run ALL tests via ExtensionRuntime.RunExtensionTestsAsync
            var runResult = RunAndPump(host, () =>
                runtime.RunExtensionTestsAsync("wave28.ctrl", runProfile.ProfileId, includeIds: null));
            Assert.NotNull(runResult);
            Assert.Empty(runResult!.Errors);
            Assert.False(string.IsNullOrWhiteSpace(runResult.RunId));

            var t1FullId = items.Single(i => i.LocalId == "t1").Id;
            var t2FullId = items.Single(i => i.LocalId == "t2").Id;

            WaitUiCondition(host, () =>
            {
                var states = runtime.GetLatestTestStatesSnapshot();
                return states.TryGetValue(t1FullId, out var s1) && s1.State == ExtensionTestResultState.Passed
                    && states.TryGetValue(t2FullId, out var s2) && s2.State == ExtensionTestResultState.Failed
                    && !testRunFinishedEvents.IsEmpty
                    && runtime.GetRecentTestRunOutputsSnapshot().Count >= 2;
            });

            var latestStates = runtime.GetLatestTestStatesSnapshot();
            Assert.Equal(ExtensionTestResultState.Passed, latestStates[t1FullId].State);
            Assert.Equal(12, latestStates[t1FullId].DurationMs);
            Assert.Equal(ExtensionTestResultState.Failed, latestStates[t2FullId].State);
            Assert.Equal(25, latestStates[t2FullId].DurationMs);
            Assert.Contains("Assertion expected 2 to equal 1", latestStates[t2FullId].Message ?? string.Empty, StringComparison.Ordinal);

            var outputs = runtime.GetRecentTestRunOutputsSnapshot();
            Assert.Contains(outputs, o => o.Output.Contains("t1 ok output", StringComparison.Ordinal));
            Assert.Contains(outputs, o => o.Output.Contains("t2 fail output", StringComparison.Ordinal));
            Assert.Contains(testRunStartedEvents, e => e.ControllerId == "wave28.ctrl");
            Assert.Contains(testRunFinishedEvents, e => e.RunId == runResult.RunId);

            // Selective run by localId ("t1") also works cleanly
            var selectiveRun = RunAndPump(host, () =>
                runtime.RunExtensionTestsAsync("wave28.ctrl", runProfile.ProfileId, includeIds: ["t1"]));
            Assert.NotNull(selectiveRun);
            Assert.Empty(selectiveRun!.Errors);

            // 3. DebugService: startDebugging -> activeDebugConsole.appendLine -> stopDebugging
            var dbgRes = RunAndPump(host, () => client.ExecuteCommandAsync("wave28.exerciseDebug"));
            Assert.True(dbgRes.Result.GetProperty("started").GetBoolean());

            WaitUiCondition(host, () =>
                !debugStartEvents.IsEmpty
                && !debugConsoleEvents.IsEmpty
                && !debugStopEvents.IsEmpty);

            var dbgStart = Assert.Single(debugStartEvents);
            Assert.Equal("ExtLaunch", dbgStart.Name);
            Assert.NotNull(dbgStart.ConfigJson);
            Assert.Contains("\"type\":\"node\"", dbgStart.ConfigJson!, StringComparison.Ordinal);
            Assert.Contains("\"request\":\"launch\"", dbgStart.ConfigJson!, StringComparison.Ordinal);

            Assert.Contains(debugConsoleEvents, e => e.Value.Contains("Wave28 debug console line", StringComparison.Ordinal));
            Assert.Single(debugStopEvents);

            // 4. Clean shutdown + ZERO UnsupportedMainThreadCalls!
            var shutdown = RunAndPump(host, () => client.ShutdownAsync());
            Assert.Empty(shutdown.UnsupportedMainThreadCalls);

            // 5. Generation-fenced reset clears testing & debug state cleanly
            long revBeforeReset = runtime.TestingRevision.Peek();
            runtime.ResetTerminalTestingDebugForGeneration(client.Generation);
            WaitUiCondition(host, () =>
                runtime.TestingRevision.Peek() > revBeforeReset
                && runtime.RegisteredTestControllers.Peek().Count == 0);

            Assert.Empty(runtime.GetTestItemsSnapshot("wave28.ctrl"));
            Assert.Empty(runtime.GetLatestTestStatesSnapshot());
            Assert.Empty(runtime.GetRecentTestRunOutputsSnapshot());
            Assert.Empty(runtime.RegisteredExtensionDebugTypes);
        }
        finally
        {
            RunAndPump(host, async () =>
            {
                await client.DisposeAsync();
                await runtime.DisposeAsync();
                return true;
            });
        }
    }

    private static void CreateWave28TestExtension(string extDir)
    {
        Directory.CreateDirectory(extDir);

        var packageJson = """
            {
              "publisher": "awacode",
              "name": "wave28-bridge-e2e",
              "version": "1.0.0",
              "displayName": "Wave 28 Bridge E2E",
              "engines": { "vscode": "^1.85.0" },
              "main": "./extension.cjs",
              "contributes": {
                "commands": [
                  { "command": "wave28.exerciseTerminal", "title": "Wave 28 Exercise Terminal" },
                  { "command": "wave28.setupTesting", "title": "Wave 28 Setup Testing" },
                  { "command": "wave28.exerciseDebug", "title": "Wave 28 Exercise Debug" }
                ]
              }
            }
            """;

        var extensionScript = """
            const vscode = require('vscode');

            function activate(context) {
              let testController = null;

              context.subscriptions.push(
                vscode.commands.registerCommand('wave28.exerciseTerminal', () => {
                  const term = vscode.window.createTerminal({
                    name: 'Wave28ExtTerm',
                    env: { WAVE28_FLAG: '1' }
                  });
                  term.show(true);
                  term.sendText('echo hi', true);
                  term.hide();
                  term.dispose();
                  return { name: term.name };
                }),

                vscode.commands.registerCommand('wave28.setupTesting', () => {
                  if (!testController) {
                    testController = vscode.tests.createTestController('wave28.ctrl', 'Wave28 Tests');
                    context.subscriptions.push(testController);

                    const t1 = testController.createTestItem('t1', 'First Test');
                    const t2 = testController.createTestItem('t2', 'Second Test');
                    testController.items.add(t1);
                    testController.items.add(t2);

                    testController.createRunProfile(
                      'Run Wave28',
                      vscode.TestRunProfileKind.Run,
                      async (request, _token) => {
                        const run = testController.createTestRun(request, 'Wave28 Run');
                        const targets = request.include && request.include.length > 0
                          ? [...request.include]
                          : [t1, t2];
                        for (const item of targets) {
                          run.started(item);
                          if (item.id === 't1') {
                            run.appendOutput('t1 ok output\r\n', undefined, item);
                            run.passed(item, 12);
                          } else {
                            run.appendOutput('t2 fail output\r\n', undefined, item);
                            run.failed(item, new vscode.TestMessage('Assertion expected 2 to equal 1'), 25);
                          }
                        }
                        run.end();
                      },
                      true
                    );
                  }
                  return { ready: true };
                }),

                vscode.commands.registerCommand('wave28.exerciseDebug', async () => {
                  const started = await vscode.debug.startDebugging(undefined, {
                    type: 'node',
                    name: 'ExtLaunch',
                    request: 'launch'
                  });
                  vscode.debug.activeDebugConsole.appendLine('Wave28 debug console line');
                  await vscode.debug.stopDebugging();
                  return { started };
                })
              );
            }

            function deactivate() {}

            module.exports = { activate, deactivate };
            """;

        File.WriteAllText(Path.Combine(extDir, "package.json"), packageJson, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(extDir, "extension.cjs"), extensionScript, new UTF8Encoding(false));
    }

    private static ElementNode? FindNodeBySlot(Node root, string slot)
    {
        if (root is not ElementNode el)
            return null;

        if (string.Equals(el.Attributes["data-slot"], slot, StringComparison.Ordinal))
        {
            return el;
        }

        foreach (var child in el.Children)
        {
            var found = FindNodeBySlot(child, slot);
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
            if (queue.Actions.TryTake(out var work, TimeSpan.FromMilliseconds(50)))
            {
                work();
                host.Frame();
            }
        }
        host.AdvanceClock(50);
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
        }

        while (queue.Actions.TryTake(out var remaining))
        {
            remaining();
            host.Frame();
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
            // Best-effort temp cleanup.
        }
    }

    private sealed class TestDispatcher : IDispatcher
    {
        private readonly int owner = Environment.CurrentManagedThreadId;
        public readonly BlockingCollection<Action> Actions = new();
        public bool CheckAccess() => Environment.CurrentManagedThreadId == owner;
        public void Post(Action action) => Actions.Add(action);
    }
}

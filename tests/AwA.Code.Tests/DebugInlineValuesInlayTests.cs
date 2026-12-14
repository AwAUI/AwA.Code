using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Arc.Tests;
using AwA.Code.Core.Debug;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Threading;
using AwAUI.UI;
using EditorPosition = AwA.Arc.Editor.TextPosition;
using EditorRange = AwA.Arc.Editor.TextRange;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class DebugInlineValuesInlayTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-p19b-inline-inlay-");

    private static string BuildSampleProgramWithDesktopOnLine50()
    {
        var lines = new List<string>(56)
        {
            "using System;",
            "",
            "public sealed class DesktopApplicationLifetime",
            "{",
            "    public string MainWindow { get; set; } = \"AwA.Code\";",
            "}",
            "",
            "public sealed class AppRunner",
            "{",
            "    public object? Lifetime { get; set; }",
            "",
        };

        // Pad lines 12..47 with harmless comments/helpers so line 50 is the exact desktop usage line.
        while (lines.Count < 47)
            lines.Add($"    // Padding line {lines.Count + 1}");

        lines.Add("    public void Run()");
        lines.Add("    {");
        // Line 50 (1-based): references `desktop` so debug inline values annotate line 50.
        lines.Add("        var mainWin = desktop.MainWindow;");
        lines.Add("        Console.WriteLine(mainWin);");
        lines.Add("    }");
        lines.Add("}");
        lines.Add("");

        Assert.Equal("        var mainWin = desktop.MainWindow;", lines[49]);
        return string.Join('\n', lines);
    }

    // -------------------------------------------------------------------------
    // 1. Paused Debug Session -> End-of-line Inlay Hint (No LSP, editor.inlayHints.enabled == "off")
    // -------------------------------------------------------------------------

    [Fact]
    public Task PausedDebugSession_ProvidesEndOfLineDebugInlayHint_WithoutLspAndWhenEditorInlayHintsOff() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateSubdir("ws-debug-inlay-line50");
            var profileDir = CreateSubdir("profile-debug-inlay-line50");
            var programPath = WriteFile(wsDir, "Program.cs", BuildSampleProgramWithDesktopOnLine50());

            await using var mockDap = new MockInlineValuesDapServer(programPath, pausedLine: 50, initialDesktopValue: "DesktopApplicationLifetime");

            using var host = new ArcTestHost(1360, 860);
            var shell = CreateWorkbench(profileDir, programPath, isTrusted: true);
            host.Mount(shell);
            shell.InitializeDebugService();
            await ui.DrainUiAsync(host, shell);

            // Disable regular LSP inlay hints BEFORE starting debug session.
            await File.WriteAllTextAsync(
                Path.Combine(shell.ProfileDirectory, "settings.json"),
                """{ "editor.inlayHints.enabled": "off", "debug.inlineValues": "on" }""",
                Utf8NoBom);
            await ui.PumpWhileWaitingAsync(host, shell.Configuration.ReloadAsync().AsTask(), TimeSpan.FromSeconds(5));
            await ui.DrainUiAsync(host, shell);

            var editor = shell.ActiveEditor;
            Assert.NotNull(editor);
            var doc = editor!.Document;
            Assert.NotNull(doc);
            var activeTab = shell.ActiveEditorTab;
            Assert.NotNull(activeTab);
            var provider = activeTab!.HoverAndNavigation?.InlayHintsProvider;
            Assert.NotNull(provider);
            Assert.False(provider!.IsEnabledForDocument(doc!));

            shell.DebugAdapterResolver = _ => new DebugAdapterLaunchSpec(
                AdapterType: "coreclr",
                Command: OperatingSystem.IsWindows() ? @"C:\MockDap\netcoredbg.exe" : "/opt/awacode-mock/netcoredbg",
                Args: ["--interpreter=vscode"],
                CustomTransport: mockDap.CreateTransport());

            var launchConfig = new LaunchConfiguration(
                Name: ".NET Debug: InlineInlay",
                Type: "coreclr",
                Request: "launch",
                Program: programPath,
                Cwd: wsDir);

            Assert.True(await ui.PumpWhileWaitingAsync(host, shell.StartDebuggingAsync(launchConfig), TimeSpan.FromSeconds(10)));
            await mockDap.SendStoppedAsync(threadId: 1, reason: "breakpoint");

            var normalizedKey = BreakpointStore.NormalizeSourceKey(programPath);
            await ui.WaitUntilAsync(
                host,
                () => shell.IsDebugPaused &&
                      shell.DebugInlineValuesState.Peek().TryGetValue(normalizedKey, out var entries) &&
                      entries.Any(static e => e.LineNumber == 50 && e.Text.Contains("desktop = DesktopApplicationLifetime", StringComparison.Ordinal)),
                TimeSpan.FromSeconds(8));

            int expectedEndCol = Math.Max(1, doc!.GetLineMaxColumn(50));

            // Provider returns the end-of-line debug inline value hint even with no LSP server and editor.inlayHints.enabled == "off".
            var hints = await provider.ProvideInlayHintsAsync(
                doc,
                new EditorRange(1, 1, doc.LineCount, Math.Max(1, doc.GetLineMaxColumn(doc.LineCount))),
                CancellationToken.None);
            Assert.NotNull(hints);
            var line50Hint = Assert.Single(hints!, h => h.Position.LineNumber == 50);
            Assert.Equal(new EditorPosition(50, expectedEndCol), line50Hint.Position);
            Assert.Contains("desktop = DesktopApplicationLifetime", line50Hint.Label, StringComparison.Ordinal);
            Assert.StartsWith("  ", line50Hint.Label, StringComparison.Ordinal);
            Assert.Equal(CodeEditorInlayHintKind.Other, line50Hint.Kind);
            Assert.True(line50Hint.PaddingLeft);
            Assert.False(line50Hint.PaddingRight);
            Assert.Equal("desktop = DesktopApplicationLifetime", line50Hint.Tooltip);

            // Sub-range excluding line 50 returns no hint for line 50.
            var outOfRangeHints = await provider.ProvideInlayHintsAsync(
                doc,
                new EditorRange(1, 1, 49, 1),
                CancellationToken.None);
            Assert.NotNull(outOfRangeHints);
            Assert.DoesNotContain(outOfRangeHints!, h => h.Position.LineNumber == 50);

            // Live mounted CodeEditor automatically displays the inline hint.
            await ui.WaitUntilAsync(host, () => editor.InlayHintCount >= 1, TimeSpan.FromSeconds(5));
            Assert.True(editor.InlayHintCount >= 1);

            // Very long debug inline value (> 80 chars) truncates display label cleanly with "..." while preserving full Tooltip.
            var longText = "desktop = " + new string('X', 120);
            shell.SetDebugInlineValuesOnUi(
                new ReadOnlyDictionary<string, IReadOnlyList<DebugInlineValueEntry>>(
                    new Dictionary<string, IReadOnlyList<DebugInlineValueEntry>>(StringComparer.OrdinalIgnoreCase)
                    {
                        [normalizedKey] = [new DebugInlineValueEntry(50, longText)],
                    }));
            var truncatedHints = await provider.ProvideInlayHintsAsync(
                doc,
                new EditorRange(1, 1, doc.LineCount, 1),
                CancellationToken.None);
            Assert.NotNull(truncatedHints);
            var truncated = Assert.Single(truncatedHints!, h => h.Position.LineNumber == 50);
            Assert.StartsWith("  ", truncated.Label, StringComparison.Ordinal);
            Assert.EndsWith("...", truncated.Label, StringComparison.Ordinal);
            Assert.Equal(82, truncated.Label.Length); // "  " + 80 chars max
            Assert.Equal(longText, truncated.Tooltip);

            await ui.PumpWhileWaitingAsync(host, shell.StopDebugAsync(), TimeSpan.FromSeconds(5));
            Assert.Empty(host.Diagnostics);
            Assert.True(await shell.RequestCloseAsync(force: true));
            host.Dispose();
        });

    // -------------------------------------------------------------------------
    // 2. Reactive Update & Clear -> DebugInlineValuesChanged -> Provider.Changed -> CodeEditor.InlayHintCount
    // -------------------------------------------------------------------------

    [Fact]
    public Task UpdatingAndClearingDebugInlineValues_FiresEventsAndUpdatesLiveEditorInlayHintCount() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateSubdir("ws-debug-inlay-reactive");
            var profileDir = CreateSubdir("profile-debug-inlay-reactive");
            var programPath = WriteFile(wsDir, "Program.cs", BuildSampleProgramWithDesktopOnLine50());

            await using var mockDap = new MockInlineValuesDapServer(programPath, pausedLine: 50, initialDesktopValue: "DesktopApplicationLifetime");

            using var host = new ArcTestHost(1360, 860);
            var shell = CreateWorkbench(profileDir, programPath, isTrusted: true);
            host.Mount(shell);
            shell.InitializeDebugService();
            await ui.DrainUiAsync(host, shell);

            var editor = shell.ActiveEditor;
            Assert.NotNull(editor);
            var doc = editor!.Document;
            Assert.NotNull(doc);
            var activeTab = shell.ActiveEditorTab;
            Assert.NotNull(activeTab);
            var provider = activeTab!.HoverAndNavigation?.InlayHintsProvider;
            Assert.NotNull(provider);

            int workbenchEventCount = 0;
            int providerEventCount = 0;
            shell.DebugInlineValuesChanged += () => Interlocked.Increment(ref workbenchEventCount);
            provider!.Changed += () => Interlocked.Increment(ref providerEventCount);

            Assert.Equal(0, editor.InlayHintCount);

            shell.DebugAdapterResolver = _ => new DebugAdapterLaunchSpec(
                AdapterType: "coreclr",
                Command: OperatingSystem.IsWindows() ? @"C:\MockDap\netcoredbg.exe" : "/opt/awacode-mock/netcoredbg",
                Args: ["--interpreter=vscode"],
                CustomTransport: mockDap.CreateTransport());

            var launchConfig = new LaunchConfiguration(
                Name: ".NET Debug: ReactiveInlay",
                Type: "coreclr",
                Request: "launch",
                Program: programPath,
                Cwd: wsDir);

            Assert.True(await ui.PumpWhileWaitingAsync(host, shell.StartDebuggingAsync(launchConfig), TimeSpan.FromSeconds(10)));
            await mockDap.SendStoppedAsync(threadId: 1, reason: "breakpoint");

            // Pause populates inline values -> fires DebugInlineValuesChanged -> provider.Changed -> updates live InlayHintCount!
            await ui.WaitUntilAsync(
                host,
                () => shell.IsDebugPaused && editor.InlayHintCount >= 1,
                TimeSpan.FromSeconds(8));

            int wbCountAfterPause = Volatile.Read(ref workbenchEventCount);
            int providerCountAfterPause = Volatile.Read(ref providerEventCount);
            Assert.True(wbCountAfterPause >= 1, "Expected Workbench.DebugInlineValuesChanged to fire when pause inline values populated.");
            Assert.True(providerCountAfterPause >= 1, "Expected WorkspaceInlayHintsProvider.Changed to fire via DebugInlineValuesChanged.");

            // Mutate variable via SetDebugVariableValueAsync -> fires change events & refreshes live inline value text!
            var localsScope = Assert.Single(shell.ActiveDebugScopes);
            var setResult = await ui.PumpWhileWaitingAsync(
                host,
                shell.SetDebugVariableValueAsync(localsScope.VariablesReference, "desktop", "DesktopLifetimeV2"),
                TimeSpan.FromSeconds(8));
            Assert.NotNull(setResult);
            Assert.Equal("DesktopLifetimeV2", setResult!.Value);

            await ui.WaitUntilAsync(
                host,
                () => Volatile.Read(ref workbenchEventCount) > wbCountAfterPause &&
                      Volatile.Read(ref providerEventCount) > providerCountAfterPause &&
                      editor.InlayHintCount >= 1,
                TimeSpan.FromSeconds(5));

            var updatedHints = await provider.ProvideInlayHintsAsync(
                doc!,
                new EditorRange(1, 1, doc.LineCount, 1),
                CancellationToken.None);
            Assert.NotNull(updatedHints);
            Assert.Contains(updatedHints!, h => h.Position.LineNumber == 50 && h.Label.Contains("desktop = DesktopLifetimeV2", StringComparison.Ordinal));

            int wbCountBeforeResume = Volatile.Read(ref workbenchEventCount);
            int providerCountBeforeResume = Volatile.Read(ref providerEventCount);

            // Resume execution -> clears inline values -> fires change events & clears live CodeEditor.InlayHintCount back to 0!
            Assert.True(await ui.PumpWhileWaitingAsync(host, shell.ContinueDebugAsync(), TimeSpan.FromSeconds(8)));
            await ui.WaitUntilAsync(
                host,
                () => !shell.IsDebugPaused &&
                      editor.InlayHintCount == 0 &&
                      Volatile.Read(ref workbenchEventCount) > wbCountBeforeResume &&
                      Volatile.Read(ref providerEventCount) > providerCountBeforeResume,
                TimeSpan.FromSeconds(8));

            Assert.Equal(0, editor.InlayHintCount);
            Assert.Empty(shell.GetDebugInlineValuesForUri(doc.Resource));

            await ui.PumpWhileWaitingAsync(host, shell.StopDebugAsync(), TimeSpan.FromSeconds(5));
            Assert.Empty(host.Diagnostics);
            Assert.True(await shell.RequestCloseAsync(force: true));
            host.Dispose();
        });

    // -------------------------------------------------------------------------
    // 3. `debug.inlineValues` == "off" Suppresses Debug Inlay Hints Cleanly
    // -------------------------------------------------------------------------

    [Fact]
    public Task DebugInlineValuesSettingOff_SuppressesDebugInlayHintsCleanly() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateSubdir("ws-debug-inlay-setting-off");
            var profileDir = CreateSubdir("profile-debug-inlay-setting-off");
            var programPath = WriteFile(wsDir, "Program.cs", BuildSampleProgramWithDesktopOnLine50());

            await using var mockDap = new MockInlineValuesDapServer(programPath, pausedLine: 50, initialDesktopValue: "DesktopApplicationLifetime");

            using var host = new ArcTestHost(1360, 860);
            var shell = CreateWorkbench(profileDir, programPath, isTrusted: true);
            host.Mount(shell);
            shell.InitializeDebugService();
            await ui.DrainUiAsync(host, shell);

            var editor = shell.ActiveEditor;
            Assert.NotNull(editor);
            var doc = editor!.Document;
            Assert.NotNull(doc);
            var activeTab = shell.ActiveEditorTab;
            Assert.NotNull(activeTab);
            var provider = activeTab!.HoverAndNavigation?.InlayHintsProvider;
            Assert.NotNull(provider);

            shell.DebugAdapterResolver = _ => new DebugAdapterLaunchSpec(
                AdapterType: "coreclr",
                Command: OperatingSystem.IsWindows() ? @"C:\MockDap\netcoredbg.exe" : "/opt/awacode-mock/netcoredbg",
                Args: ["--interpreter=vscode"],
                CustomTransport: mockDap.CreateTransport());

            var launchConfig = new LaunchConfiguration(
                Name: ".NET Debug: SettingOff",
                Type: "coreclr",
                Request: "launch",
                Program: programPath,
                Cwd: wsDir);

            Assert.True(await ui.PumpWhileWaitingAsync(host, shell.StartDebuggingAsync(launchConfig), TimeSpan.FromSeconds(10)));
            await mockDap.SendStoppedAsync(threadId: 1, reason: "breakpoint");

            await ui.WaitUntilAsync(
                host,
                () => shell.IsDebugPaused && editor.InlayHintCount >= 1,
                TimeSpan.FromSeconds(8));

            // Turn `debug.inlineValues` to "off" while paused -> clears live inlay hints and suppresses provider results!
            await File.WriteAllTextAsync(
                Path.Combine(shell.ProfileDirectory, "settings.json"),
                """{ "debug.inlineValues": "off" }""",
                Utf8NoBom);
            await ui.PumpWhileWaitingAsync(host, shell.Configuration.ReloadAsync().AsTask(), TimeSpan.FromSeconds(5));

            await ui.WaitUntilAsync(host, () => editor.InlayHintCount == 0, TimeSpan.FromSeconds(5));
            Assert.Equal(0, editor.InlayHintCount);
            Assert.Empty(shell.GetDebugInlineValuesForUri(doc!.Resource));

            var suppressedHints = await provider!.ProvideInlayHintsAsync(
                doc,
                new EditorRange(1, 1, doc.LineCount, 1),
                CancellationToken.None);
            Assert.NotNull(suppressedHints);
            Assert.Empty(suppressedHints!);

            // Re-enabling `debug.inlineValues` to "on" while still paused restores inline debug hints automatically.
            await File.WriteAllTextAsync(
                Path.Combine(shell.ProfileDirectory, "settings.json"),
                """{ "debug.inlineValues": "on" }""",
                Utf8NoBom);
            await ui.PumpWhileWaitingAsync(host, shell.Configuration.ReloadAsync().AsTask(), TimeSpan.FromSeconds(5));

            await ui.WaitUntilAsync(host, () => editor.InlayHintCount >= 1, TimeSpan.FromSeconds(5));
            var restoredHints = await provider.ProvideInlayHintsAsync(
                doc,
                new EditorRange(1, 1, doc.LineCount, 1),
                CancellationToken.None);
            Assert.NotNull(restoredHints);
            Assert.Contains(restoredHints!, h => h.Position.LineNumber == 50 && h.Label.Contains("desktop = DesktopApplicationLifetime", StringComparison.Ordinal));

            await ui.PumpWhileWaitingAsync(host, shell.StopDebugAsync(), TimeSpan.FromSeconds(5));
            Assert.Empty(host.Diagnostics);
            Assert.True(await shell.RequestCloseAsync(force: true));
            host.Dispose();
        });

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private string CreateSubdir(string relativePath)
    {
        var full = Path.Combine(tempRoot.FullName, relativePath);
        Directory.CreateDirectory(full);
        return full;
    }

    private static string WriteFile(string root, string relativePath, string content)
    {
        var full = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, Utf8NoBom);
        return full;
    }

    private static Workbench CreateWorkbench(string profileDir, string initialPath, bool isTrusted) =>
        new(new WorkbenchOptions
        {
            InitialPath = initialPath,
            ProfileDirectory = profileDir,
            InitialSidebarView = "debug",
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            IsWorkspaceTrusted = isTrusted,
        });

    private static Task RunOnSingleUiThreadAsync(Func<UiTestContext, Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var ui = new UiTestContext();
            try
            {
                var bodyTask = body(ui);
                ui.PumpContinuationsUntilDone(bodyTask);
                bodyTask.GetAwaiter().GetResult();
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "DebugInlineValuesInlayTests.UI",
        };
        thread.Start();
        return tcs.Task;
    }

    public void Dispose()
    {
        try
        {
            if (tempRoot.Exists)
                tempRoot.Delete(recursive: true);
        }
        catch
        {
        }
    }

    // -------------------------------------------------------------------------
    // In-Memory Mock DAP Server (Zero Child Processes, Reflection-Free)
    // -------------------------------------------------------------------------

    private sealed class MockInlineValuesDapServer : IAsyncDisposable
    {
        private readonly string sourcePath;
        private readonly int pausedLine;
        private readonly Pipe clientToServer = new();
        private readonly Pipe serverToClient = new();
        private readonly Stream serverReadStream;
        private readonly Stream serverWriteStream;
        private readonly Stream clientReadStream;
        private readonly Stream clientWriteStream;
        private readonly SemaphoreSlim writeLock = new(1, 1);
        private readonly CancellationTokenSource cts = new();
        private readonly Task loopTask;
        private int serverSeq;
        private string currentDesktopValue;

        public MockInlineValuesDapServer(string sourcePath, int pausedLine, string initialDesktopValue)
        {
            this.sourcePath = sourcePath;
            this.pausedLine = pausedLine;
            currentDesktopValue = initialDesktopValue;
            serverReadStream = clientToServer.Reader.AsStream();
            serverWriteStream = serverToClient.Writer.AsStream();
            clientReadStream = serverToClient.Reader.AsStream();
            clientWriteStream = clientToServer.Writer.AsStream();
            loopTask = Task.Run(RunLoopAsync);
        }

        public IDapTransport CreateTransport() => new StreamDapTransport(
            input: clientReadStream,
            output: clientWriteStream,
            disposeAsync: () =>
            {
                try { clientToServer.Writer.Complete(); } catch { }
                try { serverToClient.Reader.Complete(); } catch { }
                return ValueTask.CompletedTask;
            });

        public Task SendStoppedAsync(int threadId, string reason) =>
            SendEventAsync("stopped", new JsonObject
            {
                ["reason"] = reason,
                ["threadId"] = threadId,
                ["allThreadsStopped"] = true,
            });

        private async Task RunLoopAsync()
        {
            int? deferredStartSeq = null;
            string? deferredStartCmd = null;
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    var bodyBytes = await ReadMessageAsync(serverReadStream, cts.Token).ConfigureAwait(false);
                    if (bodyBytes is null)
                        break;

                    using var doc = JsonDocument.Parse(bodyBytes);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("type", out var typeProp) || typeProp.GetString() != "request")
                        continue;

                    int reqSeq = root.GetProperty("seq").GetInt32();
                    string command = root.GetProperty("command").GetString() ?? string.Empty;
                    JsonElement? args = root.TryGetProperty("arguments", out var argsEl) ? argsEl : null;

                    switch (command)
                    {
                        case "initialize":
                            await RespondSuccessAsync(reqSeq, command, new JsonObject
                            {
                                ["supportsConfigurationDoneRequest"] = true,
                                ["supportsSetVariable"] = true,
                                ["supportsTerminateRequest"] = true,
                                ["supportTerminateDebuggee"] = true,
                            }).ConfigureAwait(false);
                            break;

                        case "launch":
                        case "attach":
                            deferredStartSeq = reqSeq;
                            deferredStartCmd = command;
                            await SendEventAsync("initialized").ConfigureAwait(false);
                            break;

                        case "setBreakpoints":
                            await RespondSuccessAsync(reqSeq, command, new JsonObject
                            {
                                ["breakpoints"] = new JsonArray(),
                            }).ConfigureAwait(false);
                            break;

                        case "setExceptionBreakpoints":
                            await RespondSuccessAsync(reqSeq, command, new JsonObject()).ConfigureAwait(false);
                            break;

                        case "configurationDone":
                            await RespondSuccessAsync(reqSeq, command, new JsonObject()).ConfigureAwait(false);
                            if (deferredStartSeq is { } sSeq && deferredStartCmd is { } sCmd)
                            {
                                deferredStartSeq = null;
                                deferredStartCmd = null;
                                await RespondSuccessAsync(sSeq, sCmd, new JsonObject()).ConfigureAwait(false);
                            }
                            break;

                        case "threads":
                            await RespondSuccessAsync(reqSeq, command, new JsonObject
                            {
                                ["threads"] = new JsonArray
                                {
                                    new JsonObject { ["id"] = 1, ["name"] = "MainThread" },
                                },
                            }).ConfigureAwait(false);
                            break;

                        case "stackTrace":
                            await RespondSuccessAsync(reqSeq, command, new JsonObject
                            {
                                ["stackFrames"] = new JsonArray
                                {
                                    new JsonObject
                                    {
                                        ["id"] = 1,
                                        ["name"] = "AppRunner.Run",
                                        ["line"] = pausedLine,
                                        ["column"] = 1,
                                        ["source"] = new JsonObject
                                        {
                                            ["name"] = Path.GetFileName(sourcePath),
                                            ["path"] = sourcePath,
                                        },
                                    },
                                },
                                ["totalFrames"] = 1,
                            }).ConfigureAwait(false);
                            break;

                        case "scopes":
                            await RespondSuccessAsync(reqSeq, command, new JsonObject
                            {
                                ["scopes"] = new JsonArray
                                {
                                    new JsonObject
                                    {
                                        ["name"] = "Locals",
                                        ["variablesReference"] = 100,
                                        ["expensive"] = false,
                                    },
                                },
                            }).ConfigureAwait(false);
                            break;

                        case "variables":
                        {
                            int vref = args is { ValueKind: JsonValueKind.Object } ao &&
                                       ao.TryGetProperty("variablesReference", out var vp)
                                ? vp.GetInt32()
                                : 0;

                            var vars = vref == 100
                                ? new JsonArray
                                {
                                    new JsonObject
                                    {
                                        ["name"] = "desktop",
                                        ["value"] = Volatile.Read(ref currentDesktopValue),
                                        ["type"] = "DesktopApplicationLifetime",
                                        ["variablesReference"] = 0,
                                    },
                                }
                                : new JsonArray();

                            await RespondSuccessAsync(reqSeq, command, new JsonObject { ["variables"] = vars }).ConfigureAwait(false);
                            break;
                        }

                        case "setVariable":
                        {
                            string varName = args is { ValueKind: JsonValueKind.Object } ao &&
                                             ao.TryGetProperty("name", out var np)
                                ? np.GetString() ?? string.Empty
                                : string.Empty;
                            string nextVal = args is { ValueKind: JsonValueKind.Object } ao2 &&
                                             ao2.TryGetProperty("value", out var vp)
                                ? vp.GetString() ?? string.Empty
                                : string.Empty;

                            if (string.Equals(varName, "desktop", StringComparison.Ordinal))
                                Volatile.Write(ref currentDesktopValue, nextVal);

                            await RespondSuccessAsync(reqSeq, command, new JsonObject
                            {
                                ["value"] = nextVal,
                                ["type"] = "DesktopApplicationLifetime",
                                ["variablesReference"] = 0,
                            }).ConfigureAwait(false);
                            break;
                        }

                        case "continue":
                            await RespondSuccessAsync(reqSeq, command, new JsonObject
                            {
                                ["allThreadsContinued"] = true,
                            }).ConfigureAwait(false);
                            await SendEventAsync("continued", new JsonObject
                            {
                                ["threadId"] = 1,
                                ["allThreadsContinued"] = true,
                            }).ConfigureAwait(false);
                            break;

                        case "disconnect":
                        case "terminate":
                            await RespondSuccessAsync(reqSeq, command, new JsonObject()).ConfigureAwait(false);
                            serverToClient.Writer.Complete();
                            break;

                        default:
                            await RespondSuccessAsync(reqSeq, command, new JsonObject()).ConfigureAwait(false);
                            break;
                    }
                }
            }
            catch
            {
            }
        }

        private Task SendEventAsync(string eventName, JsonObject? body = null)
        {
            var ev = new JsonObject
            {
                ["seq"] = Interlocked.Increment(ref serverSeq),
                ["type"] = "event",
                ["event"] = eventName,
            };
            if (body is not null)
                ev["body"] = body;
            return WriteJsonAsync(ev);
        }

        private Task RespondSuccessAsync(int requestSeq, string command, JsonObject body)
        {
            var resp = new JsonObject
            {
                ["seq"] = Interlocked.Increment(ref serverSeq),
                ["type"] = "response",
                ["request_seq"] = requestSeq,
                ["success"] = true,
                ["command"] = command,
                ["body"] = body,
            };
            return WriteJsonAsync(resp);
        }

        private async Task WriteJsonAsync(JsonObject obj)
        {
            var bodyBytes = Encoding.UTF8.GetBytes(obj.ToJsonString());
            var headerBytes = Encoding.ASCII.GetBytes($"Content-Length: {bodyBytes.Length}\r\n\r\n");
            await writeLock.WaitAsync(cts.Token).ConfigureAwait(false);
            try
            {
                await serverWriteStream.WriteAsync(headerBytes, cts.Token).ConfigureAwait(false);
                await serverWriteStream.WriteAsync(bodyBytes, cts.Token).ConfigureAwait(false);
                await serverWriteStream.FlushAsync(cts.Token).ConfigureAwait(false);
            }
            finally
            {
                writeLock.Release();
            }
        }

        private static async Task<byte[]?> ReadMessageAsync(Stream stream, CancellationToken ct)
        {
            var headerBuf = new List<byte>(64);
            var single = new byte[1];
            while (true)
            {
                int read = await stream.ReadAsync(single, ct).ConfigureAwait(false);
                if (read == 0)
                    return null;
                headerBuf.Add(single[0]);
                int n = headerBuf.Count;
                if (n >= 4 &&
                    headerBuf[n - 4] == '\r' &&
                    headerBuf[n - 3] == '\n' &&
                    headerBuf[n - 2] == '\r' &&
                    headerBuf[n - 1] == '\n')
                {
                    break;
                }
            }

            var headerText = Encoding.ASCII.GetString(headerBuf.ToArray());
            int contentLength = 0;
            foreach (var line in headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    int.TryParse(line["Content-Length:".Length..].Trim(), out contentLength);
            }

            if (contentLength <= 0)
                return null;

            var body = new byte[contentLength];
            int offset = 0;
            while (offset < contentLength)
            {
                int r = await stream.ReadAsync(body.AsMemory(offset, contentLength - offset), ct).ConfigureAwait(false);
                if (r == 0)
                    return null;
                offset += r;
            }
            return body;
        }

        public async ValueTask DisposeAsync()
        {
            try { cts.Cancel(); } catch { }
            try { clientToServer.Writer.Complete(); } catch { }
            try { serverToClient.Writer.Complete(); } catch { }
            try { await loopTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            writeLock.Dispose();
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
            var deadline = Environment.TickCount64 + 5000;
            while (shell.IsBusy && Environment.TickCount64 < deadline)
            {
                await YieldOnUiAsync();
                host.Frame();
                await Task.Delay(10);
            }

            for (int i = 0; i < 4; i++)
            {
                await YieldOnUiAsync();
                host.Frame();
            }
            host.AdvanceClock(25);
        }

        public async Task WaitUntilAsync(
            ArcTestHost host,
            Func<bool> condition,
            TimeSpan? timeout = null)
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

        public async Task PumpWhileWaitingAsync(ArcTestHost host, Task targetTask, TimeSpan? timeout = null)
        {
            activeHost = host;
            var deadline = Environment.TickCount64 + (long)(timeout ?? TimeSpan.FromSeconds(10)).TotalMilliseconds;
            while (!targetTask.IsCompleted && Environment.TickCount64 < deadline)
            {
                await YieldOnUiAsync();
                host.Frame();
                await Task.Delay(15);
            }
            await targetTask.WaitAsync(TimeSpan.FromSeconds(2));
            await YieldOnUiAsync();
            host.Frame();
        }

        public async Task<T> PumpWhileWaitingAsync<T>(ArcTestHost host, Task<T> targetTask, TimeSpan? timeout = null)
        {
            activeHost = host;
            var deadline = Environment.TickCount64 + (long)(timeout ?? TimeSpan.FromSeconds(10)).TotalMilliseconds;
            while (!targetTask.IsCompleted && Environment.TickCount64 < deadline)
            {
                await YieldOnUiAsync();
                host.Frame();
                await Task.Delay(15);
            }
            var result = await targetTask.WaitAsync(TimeSpan.FromSeconds(2));
            await YieldOnUiAsync();
            host.Frame();
            return result;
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

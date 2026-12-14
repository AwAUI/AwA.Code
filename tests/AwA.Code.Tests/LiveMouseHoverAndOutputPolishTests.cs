using System.Collections.Concurrent;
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
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;
using EditorPosition = AwA.Arc.Editor.TextPosition;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class LiveMouseHoverAndOutputPolishTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-p16d-hover-");

    private const string SampleProgramCs = """
        using System;

        /// <summary>Desktop lifetime managing the main application window.</summary>
        public sealed class DesktopApplicationLifetime
        {
            public string MainWindow { get; set; } = "AwA.Code";
        }

        public sealed class WindowOptions
        {
            public bool UseCustomChrome { get; set; } = true;
        }

        public sealed class AppEntry
        {
            public object? Lifetime { get; set; }

            /// <summary>Configures and creates the desktop window options.</summary>
            public WindowOptions CreateWindowOptions(string title)
            {
                return new WindowOptions();
            }

            public void Start()
            {
                var windowOptions = CreateWindowOptions("AwA.Code");
                var cachedLocal = "cached-frame-value";
                if (Lifetime is not DesktopApplicationLifetime desktop)
                    return;
                var win = desktop.MainWindow;
                Console.WriteLine(win + cachedLocal + windowOptions.UseCustomChrome);
            }
        }
        """;

    // -------------------------------------------------------------------------
    // 1. Non-Debug Live Mouse Hover (XML doc method, var local, C# pattern var)
    // -------------------------------------------------------------------------

    [Fact]
    public Task NonDebug_LiveMouseHover_OpensHoverCardForXmlDocSymbolVarLocalAndPatternVariable() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateSubdir("ws-non-debug-hover");
            var profileDir = CreateSubdir("profile-non-debug-hover");
            var programPath = WriteFile(wsDir, "Program.cs", SampleProgramCs);

            using var host = new ArcTestHost(1360, 860);
            var shell = CreateWorkbench(profileDir, programPath, isTrusted: true, initialSidebarView: "explorer");
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var editor = shell.ActiveEditor;
            Assert.NotNull(editor);

            // Wait for asynchronous CodeLens view zones to settle so vertical line coordinates are stable.
            await ui.PumpWhileWaitingAsync(host, editor!.RefreshCodeLensesAsync(), TimeSpan.FromSeconds(5));
            await ui.DrainUiAsync(host, shell);

            // 1) Genuine mouse hover over `CreateWindowOptions` usage on line 26 (`var windowOptions = CreateWindowOptions("AwA.Code");`)
            var methodCallPoint = FindScreenPointForPosition(host, editor, lineNumber: 26, startCol: 29, endCol: 47);
            host.MoveTo(new Point(4f, 4f));
            await ui.DrainUiAsync(host, shell);
            host.MoveTo(methodCallPoint);
            host.AdvanceClock(editor.HoverDelayMs + 80);

            await ui.WaitUntilAsync(
                host,
                () => editor.IsHoverOpen && host.FindAllBySlot("code-editor-hover").Count == 1,
                TimeSpan.FromSeconds(5));

            Assert.Contains("CreateWindowOptions", editor.HoverContentMarkdown, StringComparison.Ordinal);
            Assert.Contains("Configures and creates the desktop window options.", editor.HoverContentMarkdown, StringComparison.Ordinal);
            Assert.Single(host.FindAllBySlot("code-editor-hover"));

            // 2) Live mouse hover over `windowOptions` local variable on line 26 (`var windowOptions = ...`)
            editor.HideHover();
            await ui.DrainUiAsync(host, shell);
            var localPoint = FindScreenPointForPosition(host, editor, lineNumber: 26, startCol: 13, endCol: 25);
            host.MoveTo(new Point(4f, 4f));
            await ui.DrainUiAsync(host, shell);
            host.MoveTo(localPoint);
            host.AdvanceClock(editor.HoverDelayMs + 80);

            await ui.WaitUntilAsync(
                host,
                () => editor.IsHoverOpen && editor.HoverContentMarkdown.Contains("windowOptions", StringComparison.Ordinal),
                TimeSpan.FromSeconds(5));
            Assert.Single(host.FindAllBySlot("code-editor-hover"));

            // 3) Live mouse hover over C# pattern-matching variable `desktop` on line 30 (`var win = desktop.MainWindow;`)
            editor.HideHover();
            await ui.DrainUiAsync(host, shell);
            var patternVarPoint = FindScreenPointForPosition(host, editor, lineNumber: 30, startCol: 19, endCol: 25);
            host.MoveTo(new Point(4f, 4f));
            await ui.DrainUiAsync(host, shell);
            host.MoveTo(patternVarPoint);
            host.AdvanceClock(editor.HoverDelayMs + 80);

            await ui.WaitUntilAsync(
                host,
                () => editor.IsHoverOpen &&
                      editor.HoverContentMarkdown.Contains("DesktopApplicationLifetime desktop", StringComparison.Ordinal),
                TimeSpan.FromSeconds(5));
            Assert.Single(host.FindAllBySlot("code-editor-hover"));

            Assert.Empty(host.Diagnostics);
            Assert.True(await shell.RequestCloseAsync(force: true));
            host.Dispose();
        });

    // -------------------------------------------------------------------------
    // 2. Debug-Paused Mouse Hover + Object Field Preview + Watch & Cache Fallbacks
    // -------------------------------------------------------------------------

    [Fact]
    public Task DebugPaused_LiveMouseHover_ShowsLiveValueObjectFieldPreviewWatchFallbackAndNonValueFallthrough() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateSubdir("ws-debug-hover");
            var profileDir = CreateSubdir("profile-debug-hover");
            var programPath = WriteFile(wsDir, "Program.cs", SampleProgramCs);

            await using var mockDap = new MockHoverDapServer(programPath, pausedLine: 30);

            using var host = new ArcTestHost(1360, 860);
            var shell = CreateWorkbench(profileDir, programPath, isTrusted: true, initialSidebarView: "debug");
            host.Mount(shell);
            shell.InitializeDebugService();
            await ui.DrainUiAsync(host, shell);

            shell.DebugAdapterResolver = _ => new DebugAdapterLaunchSpec(
                AdapterType: "coreclr",
                Command: OperatingSystem.IsWindows() ? @"C:\MockDap\netcoredbg.exe" : "/opt/awacode-mock/netcoredbg",
                Args: ["--interpreter=vscode"],
                CustomTransport: mockDap.CreateTransport());

            var launchConfig = new LaunchConfiguration(
                Name: ".NET 启动: MockHover",
                Type: "coreclr",
                Request: "launch",
                Program: programPath,
                Cwd: wsDir);

            var started = await ui.PumpWhileWaitingAsync(host, shell.StartDebuggingAsync(launchConfig), TimeSpan.FromSeconds(10));
            Assert.True(started, $"StartDebuggingAsync failed: {shell.DebugFeedbackMessageState.Peek()}");

            await mockDap.SendStoppedAsync(threadId: 1, reason: "breakpoint");
            await ui.WaitUntilAsync(
                host,
                () => shell.IsDebugPaused &&
                      shell.ActiveDebugScopes.Count > 0 &&
                      shell.ExpandedVariables.Peek().Count > 0,
                TimeSpan.FromSeconds(8));

            var editor = shell.ActiveEditor;
            Assert.NotNull(editor);

            // Wait for asynchronous CodeLens view zones to settle so vertical line coordinates are stable.
            await ui.PumpWhileWaitingAsync(host, editor!.RefreshCodeLensesAsync(), TimeSpan.FromSeconds(5));
            await ui.DrainUiAsync(host, shell);

            // 1) Live mouse hover over `desktop` on line 30 (`var win = desktop.MainWindow;`)
            //    -> returns live value, type, child fields preview (<= 8 shown) + "… 共 10 项"!
            var desktopPoint = FindScreenPointForPosition(host, editor, lineNumber: 30, startCol: 19, endCol: 25);
            host.MoveTo(new Point(4f, 4f));
            await ui.DrainUiAsync(host, shell);
            host.MoveTo(desktopPoint);
            host.AdvanceClock(editor!.HoverDelayMs + 80);

            await ui.WaitUntilAsync(
                host,
                () => editor.IsHoverOpen &&
                      host.FindAllBySlot("code-editor-hover").Count == 1 &&
                      editor.HoverContentMarkdown.Contains("调试求值", StringComparison.Ordinal),
                TimeSpan.FromSeconds(5));

            var desktopMd = editor.HoverContentMarkdown;
            Assert.Contains("**调试求值** · `DesktopApplicationLifetime`", desktopMd, StringComparison.Ordinal);
            Assert.Contains("desktop = {DesktopApplicationLifetime}", desktopMd, StringComparison.Ordinal);
            Assert.Contains("- `MainWindow`: `\"AwA.Code\"`", desktopMd, StringComparison.Ordinal);
            Assert.Contains("- `ShutdownMode`: `OnMainWindowClose`", desktopMd, StringComparison.Ordinal);
            Assert.Contains("… 共 10 项", desktopMd, StringComparison.Ordinal);
            // Very long field value (>100 chars) must be cleanly truncated with ellipsis.
            Assert.DoesNotContain(new string('Z', 120), desktopMd, StringComparison.Ordinal);

            // 2) Hover over `windowOptions` on line 31: mock rejects context:"hover" -> succeeds via context:"watch" fallback!
            editor.HideHover();
            await ui.DrainUiAsync(host, shell);
            await ui.PumpWhileWaitingAsync(host, editor.ShowHoverAsync(new EditorPosition(31, 49)), TimeSpan.FromSeconds(5));
            await ui.WaitUntilAsync(
                host,
                () => editor.IsHoverOpen &&
                      editor.HoverContentMarkdown.Contains("windowOptions", StringComparison.Ordinal),
                TimeSpan.FromSeconds(5));
            Assert.Contains("调试求值", editor.HoverContentMarkdown, StringComparison.Ordinal);
            Assert.Contains("UseCustomChrome = true", editor.HoverContentMarkdown, StringComparison.Ordinal);

            // 3) Hover over `cachedLocal` on line 31: mock rejects both "hover" & "watch" -> succeeds via LookupCachedDebugVariable!
            editor.HideHover();
            await ui.DrainUiAsync(host, shell);
            await ui.PumpWhileWaitingAsync(host, editor.ShowHoverAsync(new EditorPosition(31, 35)), TimeSpan.FromSeconds(5));
            await ui.WaitUntilAsync(
                host,
                () => editor.IsHoverOpen &&
                      editor.HoverContentMarkdown.Contains("cached-frame-value", StringComparison.Ordinal),
                TimeSpan.FromSeconds(5));
            Assert.Contains("调试求值", editor.HoverContentMarkdown, StringComparison.Ordinal);

            // 4) Hover over non-value type name `DesktopApplicationLifetime` on line 28 while paused
            //    -> adapter cannot evaluate a type name -> seamlessly falls through to XML doc hover!
            editor.HideHover();
            await ui.DrainUiAsync(host, shell);
            await ui.PumpWhileWaitingAsync(host, editor.ShowHoverAsync(new EditorPosition(28, 32)), TimeSpan.FromSeconds(5));
            await ui.WaitUntilAsync(
                host,
                () => editor.IsHoverOpen &&
                      editor.HoverContentMarkdown.Contains("Desktop lifetime managing the main application window.", StringComparison.Ordinal),
                TimeSpan.FromSeconds(5));
            Assert.DoesNotContain("调试求值", editor.HoverContentMarkdown, StringComparison.Ordinal);

            await ui.PumpWhileWaitingAsync(host, shell.StopDebugAsync(), TimeSpan.FromSeconds(5));
            Assert.Empty(host.Diagnostics);
            Assert.True(await shell.RequestCloseAsync(force: true));
            host.Dispose();
        });

    // -------------------------------------------------------------------------
    // 3. Direct CodeEditor.GoToDefinitionAsync() via ICodeEditorDefinitionProvider
    // -------------------------------------------------------------------------

    [Fact]
    public Task DirectCodeEditorGoToDefinitionAsync_InvokesRegisteredDefinitionProviderAndJumpsToDeclaration() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateSubdir("ws-goto-def");
            var profileDir = CreateSubdir("profile-goto-def");
            var programPath = WriteFile(wsDir, "Program.cs", SampleProgramCs);

            using var host = new ArcTestHost(1360, 860);
            var shell = CreateWorkbench(profileDir, programPath, isTrusted: true, initialSidebarView: "explorer");
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var editor = shell.ActiveEditor;
            Assert.NotNull(editor);

            // Place cursor directly on `CreateWindowOptions` call site on line 26, column 35.
            editor!.SetPosition(new EditorPosition(26, 35));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(26, editor.GetPosition()!.Value.LineNumber);

            // Invoke CodeEditor.GoToDefinitionAsync() directly (exercises EditorDocument.RegisterDefinitionProvider + OnNavigateLocation).
            await ui.PumpWhileWaitingAsync(host, editor.GoToDefinitionAsync(peek: false), TimeSpan.FromSeconds(5));
            await ui.WaitUntilAsync(
                host,
                () => editor.GetPosition() is { LineNumber: 19 },
                TimeSpan.FromSeconds(5));

            Assert.Equal(19, editor.GetPosition()!.Value.LineNumber);
            Assert.Empty(host.Diagnostics);
            Assert.True(await shell.RequestCloseAsync(force: true));
            host.Dispose();
        });

    // -------------------------------------------------------------------------
    // 4. Inline Debug Overlay Minimap Clearance + Output Line Long-Wrap Auto-Height
    // -------------------------------------------------------------------------

    [Fact]
    public Task InlineDebugOverlayClearsMinimap_AndLongOutputLinesWrapWithoutOverlap() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateSubdir("ws-layout-polish");
            var profileDir = CreateSubdir("profile-layout-polish");
            var programPath = WriteFile(wsDir, "Program.cs", SampleProgramCs);

            await using var mockDap = new MockHoverDapServer(programPath, pausedLine: 30);

            using var host = new ArcTestHost(1360, 860);
            var shell = CreateWorkbench(profileDir, programPath, isTrusted: true, initialSidebarView: "debug");
            host.Mount(shell);
            shell.InitializeDebugService();
            await ui.DrainUiAsync(host, shell);

            // Enable inline debug values + minimap ON.
            await File.WriteAllTextAsync(
                Path.Combine(shell.ProfileDirectory, "settings.json"),
                """{ "debug.inlineValues": "on", "editor.minimap.enabled": true }""",
                Utf8NoBom);
            await ui.PumpWhileWaitingAsync(host, shell.Configuration.ReloadAsync().AsTask(), TimeSpan.FromSeconds(5));
            await ui.DrainUiAsync(host, shell);

            shell.DebugAdapterResolver = _ => new DebugAdapterLaunchSpec(
                AdapterType: "coreclr",
                Command: OperatingSystem.IsWindows() ? @"C:\MockDap\netcoredbg.exe" : "/opt/awacode-mock/netcoredbg",
                Args: ["--interpreter=vscode"],
                CustomTransport: mockDap.CreateTransport());

            var launchConfig = new LaunchConfiguration(
                Name: ".NET 启动: LayoutPolish",
                Type: "coreclr",
                Request: "launch",
                Program: programPath,
                Cwd: wsDir);

            Assert.True(await ui.PumpWhileWaitingAsync(host, shell.StartDebuggingAsync(launchConfig), TimeSpan.FromSeconds(10)));
            await mockDap.SendStoppedAsync(threadId: 1, reason: "breakpoint");

            await ui.WaitUntilAsync(
                host,
                () => host.FindAllBySlot("debug-inline-values-overlay").Count == 1,
                TimeSpan.FromSeconds(8));

            var editorEl = Assert.Single(host.FindAllBySlot("arc-code-editor"));
            var overlayWithMinimap = Assert.Single(host.FindAllBySlot("debug-inline-values-overlay"));
            Assert.Equal("true", overlayWithMinimap.GetAttribute("data-minimap"));
            Assert.Contains("wb-debug-inline-values-with-minimap", overlayWithMinimap.GetAttribute("class") ?? string.Empty, StringComparison.Ordinal);

            var editorRect = editorEl.GetBoundingClientRect();
            var overlayRect = overlayWithMinimap.GetBoundingClientRect();
            Assert.True(
                overlayRect.Right <= editorRect.Right - 100f,
                $"Expected inline debug overlay (right={overlayRect.Right:F1}) to clear minimap inside editor (right={editorRect.Right:F1}).");
            Assert.True(
                overlayRect.Top >= editorRect.Top + 36f,
                $"Expected inline debug overlay (top={overlayRect.Top:F1}) to clear top sticky scroll area (editor top={editorRect.Top:F1}).");

            // Disable minimap -> overlay removes minimap clearance class and shifts back closer to the right edge.
            await File.WriteAllTextAsync(
                Path.Combine(shell.ProfileDirectory, "settings.json"),
                """{ "debug.inlineValues": "on", "editor.minimap.enabled": false }""",
                Utf8NoBom);
            await ui.PumpWhileWaitingAsync(host, shell.Configuration.ReloadAsync().AsTask(), TimeSpan.FromSeconds(5));
            await ui.WaitUntilAsync(
                host,
                () => host.FindAllBySlot("debug-inline-values-overlay").FirstOrDefault()?.GetAttribute("data-minimap") == "false",
                TimeSpan.FromSeconds(5));

            var overlayNoMinimap = Assert.Single(host.FindAllBySlot("debug-inline-values-overlay"));
            Assert.DoesNotContain("wb-debug-inline-values-with-minimap", overlayNoMinimap.GetAttribute("class") ?? string.Empty, StringComparison.Ordinal);
            var noMinimapRect = overlayNoMinimap.GetBoundingClientRect();
            Assert.True(
                noMinimapRect.Right > overlayRect.Right + 50f,
                $"Expected inline debug overlay without minimap (right={noMinimapRect.Right:F1}) to sit further right than with minimap (right={overlayRect.Right:F1}).");

            // Output panel long-line wrap check: long MSBuild paths wrap onto multiple lines with zero vertical overlap!
            shell.OpenBottomPanelTab("output");
            shell.SelectOutputChannel(Workbench.WorkbenchOutputChannel);
            shell.ClearOutputChannel(Workbench.WorkbenchOutputChannel);

            var veryLongPathLine1 =
                "MSBUILD_LINE_1: /Users/developer/workspace/enterprise/microservices/billing/src/Services/InvoiceGenerator/obj/Debug/net11.0/generated/System.Text.Json.SourceGeneration/InvoiceSerializationContext.g.cs(142,28): warning CS8602: Dereference of a possibly null reference during serialization pipeline validation.";
            var veryLongPathLine2 =
                "MSBUILD_LINE_2: /Users/developer/workspace/enterprise/microservices/billing/src/Services/PaymentProcessor/obj/Debug/net11.0/generated/AwAUI.Generators/WorkbenchComponentSourceGenerator.g.cs(88,12): info AWA0001: Completed incremental compilation cleanly.";
            shell.AppendOutputLine(Workbench.WorkbenchOutputChannel, veryLongPathLine1);
            shell.AppendOutputLine(Workbench.WorkbenchOutputChannel, veryLongPathLine2);

            await ui.WaitUntilAsync(
                host,
                () => host.FindAllBySlot("output-line").Count >= 2,
                TimeSpan.FromSeconds(5));
            await ui.DrainUiAsync(host, shell);

            var outputLines = host.FindAllBySlot("output-line");
            Assert.True(outputLines.Count >= 2);
            var rect1 = outputLines[0].GetBoundingClientRect();
            var rect2 = outputLines[1].GetBoundingClientRect();

            // Long wrapped line must expand taller than a single 18px line and NEVER overlap the next line!
            Assert.True(
                rect1.Height > 22f,
                $"Expected wrapped long output line to expand beyond single-line height (18px), got height={rect1.Height:F1}px.");
            Assert.True(
                rect2.Top >= rect1.Bottom - 0.5f,
                $"Output lines overlapped vertically: line1=[{rect1.Top:F1}..{rect1.Bottom:F1}], line2=[{rect2.Top:F1}..{rect2.Bottom:F1}].");

            await ui.PumpWhileWaitingAsync(host, shell.StopDebugAsync(), TimeSpan.FromSeconds(5));
            Assert.Empty(host.Diagnostics);
            Assert.True(await shell.RequestCloseAsync(force: true));
            host.Dispose();
        });

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static Point FindScreenPointForPosition(
        ArcTestHost host,
        CodeEditor editor,
        int lineNumber,
        int startCol,
        int endCol)
    {
        var editorEl = host.FindBySlot("arc-code-editor")
            ?? throw new InvalidOperationException("arc-code-editor element not found.");
        var rect = editorEl.GetBoundingClientRect();

        float approxLineHeight = editor.LineHeightPx is > 0 ? (float)editor.LineHeightPx : MathF.Max(16f, (float)editor.FontSize * 1.35f);
        float approxCharWidth = MathF.Max(6f, (float)editor.FontSize * 0.6f);

        // Probe Y strictly inside the line-number gutter column (past the ~22px breakpoint glyph margin
        // and strictly left of the content area) so probing NEVER clicks a CodeLens ViewZone row!
        // Scan downward to capture the bottom of the line's vertical band (strictly on the code line
        // itself rather than any CodeLens ViewZone above it).
        float lineNumberGutterX = rect.X + 34f;
        float firstMatchY = -1f;
        float lastMatchY = -1f;
        for (float candY = rect.Y + 6f; candY <= rect.Bottom - 6f; candY += 4f)
        {
            host.ClickAt(new Point(lineNumberGutterX, candY));
            host.Frame();
            if (editor.GetPosition() is { } p && p.LineNumber == lineNumber)
            {
                if (firstMatchY < 0f)
                    firstMatchY = candY;
                lastMatchY = candY;
            }
            else if (firstMatchY >= 0f)
            {
                break;
            }
        }

        Assert.True(firstMatchY >= 0f && lastMatchY >= firstMatchY, $"Could not locate screen Y for line {lineNumber} inside editor rect {rect}.");
        float targetY = MathF.Max(firstMatchY, lastMatchY - MathF.Min(6f, approxLineHeight * 0.35f));

        // Scan X along targetY to find a screen coordinate whose hit-tested column lies within [startCol, endCol].
        int midCol = (startCol + endCol) / 2;
        float estimatedX = rect.X + 64f + (midCol - 1) * approxCharWidth;
        for (int dx = 0; dx <= 600; dx += 6)
        {
            foreach (float candX in dx == 0 ? new[] { estimatedX } : new[] { estimatedX + dx, estimatedX - dx })
            {
                if (candX < rect.X + 56f || candX > rect.Right - 140f)
                    continue;
                var pt = new Point(candX, targetY);
                host.ClickAt(pt);
                host.Frame();
                if (editor.GetPosition() is { } p &&
                    p.LineNumber == lineNumber &&
                    p.Column >= startCol &&
                    p.Column <= endCol)
                {
                    return pt;
                }
            }
        }

        throw new InvalidOperationException(
            $"Could not locate screen X for line {lineNumber} cols [{startCol}..{endCol}] at Y={targetY}.");
    }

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

    private static Workbench CreateWorkbench(
        string profileDir,
        string initialPath,
        bool isTrusted,
        string initialSidebarView) =>
        new(new WorkbenchOptions
        {
            InitialPath = initialPath,
            ProfileDirectory = profileDir,
            InitialSidebarView = initialSidebarView,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            IsWorkspaceTrusted = isTrusted,
            EnableWorkspaceTrustStartupPrompt = false,
            ConfigurationDebounceDelay = TimeSpan.FromMilliseconds(20),
        });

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
            Name = "P16DHoverPolishUiTestThread",
        };
        thread.Start();
        return tcs.Task;
    }

    public void Dispose()
    {
        try { tempRoot.Delete(true); }
        catch { }
    }

    // -------------------------------------------------------------------------
    // Mock DAP Server supporting hover, watch fallback, object child variables,
    // and cached locals lookup.
    // -------------------------------------------------------------------------

    private sealed class MockHoverDapServer : IAsyncDisposable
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
        private int? deferredStartSeq;
        private string? deferredStartCmd;

        public MockHoverDapServer(string sourcePath, int pausedLine)
        {
            this.sourcePath = sourcePath;
            this.pausedLine = pausedLine;
            serverReadStream = clientToServer.Reader.AsStream();
            serverWriteStream = serverToClient.Writer.AsStream();
            clientReadStream = serverToClient.Reader.AsStream();
            clientWriteStream = clientToServer.Writer.AsStream();
            loopTask = Task.Run(() => RunLoopAsync(cts.Token));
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

        public Task SendStoppedAsync(int threadId, string reason) => SendEventAsync("stopped", new JsonObject
        {
            ["reason"] = reason,
            ["threadId"] = threadId,
            ["allThreadsStopped"] = true,
        });

        private async Task RunLoopAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var payload = await ReadMessageAsync(serverReadStream, ct).ConfigureAwait(false);
                    if (payload is null)
                        break;

                    using var doc = JsonDocument.Parse(payload);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("type", out var typeProp) || typeProp.GetString() != "request")
                        continue;

                    int reqSeq = root.GetProperty("seq").GetInt32();
                    string command = root.GetProperty("command").GetString() ?? string.Empty;
                    JsonElement? args = root.TryGetProperty("arguments", out var a) ? a : null;

                    switch (command)
                    {
                        case "initialize":
                            await RespondSuccessAsync(reqSeq, command, new JsonObject
                            {
                                ["supportsConfigurationDoneRequest"] = true,
                                ["supportsEvaluateForHovers"] = true,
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
                                        ["name"] = "AppEntry.Start",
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

                            JsonArray vars = vref switch
                            {
                                100 => new JsonArray
                                {
                                    new JsonObject
                                    {
                                        ["name"] = "desktop",
                                        ["value"] = "{DesktopApplicationLifetime}",
                                        ["type"] = "DesktopApplicationLifetime",
                                        ["variablesReference"] = 200,
                                        ["namedVariables"] = 10,
                                    },
                                    new JsonObject
                                    {
                                        ["name"] = "cachedLocal",
                                        ["value"] = "\"cached-frame-value\"",
                                        ["type"] = "string",
                                        ["variablesReference"] = 0,
                                    },
                                    new JsonObject
                                    {
                                        ["name"] = "windowOptions",
                                        ["value"] = "{WindowOptions UseCustomChrome = true}",
                                        ["type"] = "WindowOptions",
                                        ["variablesReference"] = 0,
                                    },
                                },
                                200 => new JsonArray
                                {
                                    new JsonObject { ["name"] = "MainWindow", ["value"] = "\"AwA.Code\"", ["type"] = "string", ["variablesReference"] = 0 },
                                    new JsonObject { ["name"] = "ShutdownMode", ["value"] = "OnMainWindowClose", ["type"] = "ShutdownMode", ["variablesReference"] = 0 },
                                    new JsonObject { ["name"] = "LongNotes", ["value"] = new string('Z', 160), ["type"] = "string", ["variablesReference"] = 0 },
                                    new JsonObject { ["name"] = "Field4", ["value"] = "4", ["type"] = "int", ["variablesReference"] = 0 },
                                    new JsonObject { ["name"] = "Field5", ["value"] = "5", ["type"] = "int", ["variablesReference"] = 0 },
                                    new JsonObject { ["name"] = "Field6", ["value"] = "6", ["type"] = "int", ["variablesReference"] = 0 },
                                    new JsonObject { ["name"] = "Field7", ["value"] = "7", ["type"] = "int", ["variablesReference"] = 0 },
                                    new JsonObject { ["name"] = "Field8", ["value"] = "8", ["type"] = "int", ["variablesReference"] = 0 },
                                    new JsonObject { ["name"] = "Field9", ["value"] = "9", ["type"] = "int", ["variablesReference"] = 0 },
                                    new JsonObject { ["name"] = "Field10", ["value"] = "10", ["type"] = "int", ["variablesReference"] = 0 },
                                },
                                _ => new JsonArray(),
                            };

                            await RespondSuccessAsync(reqSeq, command, new JsonObject { ["variables"] = vars }).ConfigureAwait(false);
                            break;
                        }

                        case "evaluate":
                        {
                            string expr = args is { ValueKind: JsonValueKind.Object } ao &&
                                          ao.TryGetProperty("expression", out var ep)
                                ? ep.GetString() ?? string.Empty
                                : string.Empty;
                            string context = args is { ValueKind: JsonValueKind.Object } ao2 &&
                                             ao2.TryGetProperty("context", out var cp)
                                ? cp.GetString() ?? string.Empty
                                : string.Empty;

                            if (expr == "desktop")
                            {
                                await RespondSuccessAsync(reqSeq, command, new JsonObject
                                {
                                    ["result"] = "{DesktopApplicationLifetime}",
                                    ["type"] = "DesktopApplicationLifetime",
                                    ["variablesReference"] = 200,
                                    ["namedVariables"] = 10,
                                }).ConfigureAwait(false);
                            }
                            else if (expr == "windowOptions" && context == "watch")
                            {
                                await RespondSuccessAsync(reqSeq, command, new JsonObject
                                {
                                    ["result"] = "{WindowOptions UseCustomChrome = true}",
                                    ["type"] = "WindowOptions",
                                    ["variablesReference"] = 0,
                                }).ConfigureAwait(false);
                            }
                            else
                            {
                                // Reject context:"hover" for windowOptions, reject both contexts for cachedLocal,
                                // and reject non-value type names like DesktopApplicationLifetime.
                                await RespondErrorAsync(reqSeq, command, $"Cannot evaluate '{expr}' in context '{context}'.").ConfigureAwait(false);
                            }
                            break;
                        }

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

        private Task RespondErrorAsync(int requestSeq, string command, string message)
        {
            var resp = new JsonObject
            {
                ["seq"] = Interlocked.Increment(ref serverSeq),
                ["type"] = "response",
                ["request_seq"] = requestSeq,
                ["success"] = false,
                ["command"] = command,
                ["message"] = message,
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
                {
                    int.TryParse(line["Content-Length:".Length..].Trim(), out contentLength);
                }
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
            TimeSpan? timeout = null,
            Func<string>? diagnosticDetail = null)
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
            var detail = diagnosticDetail is not null ? $" Detail: {diagnosticDetail()}" : string.Empty;
            Assert.True(condition(), $"Condition did not become true before timeout.{detail}");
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

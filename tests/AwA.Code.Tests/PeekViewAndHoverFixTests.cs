using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Arc.Tests;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Debug;
using AwA.Code.Desktop;
using AwA.Code.Desktop.LanguageFeatures;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;
using EditorPosition = AwA.Arc.Editor.TextPosition;
using EditorSelection = AwA.Arc.Editor.TextSelection;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class PeekViewAndHoverFixTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-p19c-peek-");

    // -------------------------------------------------------------------------
    // 1. Hover Card Unclipped Height Regression Proof + Bottom Debug Overlay
    // -------------------------------------------------------------------------

    [Fact]
    public Task MultiLineDebugHover_RendersUnclippedFullHeight_AndDebugInlineOverlaySitsAtBottom() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateSubdir("ws-hover-fix");
            var profileDir = CreateSubdir("profile-hover-fix");
            var programPath = WriteFile(wsDir, "Program.cs", """
                using System;

                namespace AwAUI.UI
                {
                    public sealed class DesktopApplicationLifetime
                    {
                        public string MainWindow { get; set; } = "AwA.Code";
                        public string ShutdownMode { get; set; } = "OnMainWindowClose";
                    }
                }

                public static class Entry
                {
                    public static void Run(AwAUI.UI.DesktopApplicationLifetime desktop)
                    {
                        var title = desktop.MainWindow;
                        Console.WriteLine(title);
                    }
                }
                """);

            await using var mockDap = new MockHoverLayoutDapServer(programPath, pausedLine: 16);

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
                Name: ".NET 启动: HoverFix",
                Type: "coreclr",
                Request: "launch",
                Program: programPath,
                Cwd: wsDir);

            Assert.True(await ui.PumpWhileWaitingAsync(host, shell.StartDebuggingAsync(launchConfig), TimeSpan.FromSeconds(10)));
            await mockDap.SendStoppedAsync(threadId: 1, reason: "breakpoint");

            await ui.WaitUntilAsync(
                host,
                () => shell.IsDebugPaused &&
                      shell.ActiveDebugScopes.Count > 0 &&
                      host.FindAllBySlot("debug-inline-values-overlay").Count == 1,
                TimeSpan.FromSeconds(8));

            var editor = shell.ActiveEditor;
            Assert.NotNull(editor);

            // 1) Verify .wb-debug-inline-values-overlay is relocated to bottom (never colliding with top Sticky Scroll!)
            var editorEl = Assert.Single(host.FindAllBySlot("arc-code-editor"));
            var inlineOverlay = Assert.Single(host.FindAllBySlot("debug-inline-values-overlay"));
            var editorRect = editorEl.GetBoundingClientRect();
            var inlineRect = inlineOverlay.GetBoundingClientRect();

            Assert.True(
                inlineRect.Y > 120f,
                $"Expected debug-inline-values-overlay at bottom (Y > 120), got Y={inlineRect.Y:F1} (editor top={editorRect.Top:F1}, bottom={editorRect.Bottom:F1}).");
            Assert.True(
                inlineRect.Top > editorRect.Top + 120f,
                $"Expected debug-inline-values-overlay well below top Sticky Scroll/CodeLens, got overlay.Top={inlineRect.Top:F1}, editor.Top={editorRect.Top:F1}.");
            Assert.True(
                inlineRect.Right <= editorRect.Right - 100f,
                $"Expected minimap clearance preserved on bottom-relocated overlay (overlay.Right={inlineRect.Right:F1}, editor.Right={editorRect.Right:F1}).");

            // 2) Trigger multi-line Debug Hover on `desktop` (line 16, col 23: `var title = desktop.MainWindow;`)
            await ui.PumpWhileWaitingAsync(host, editor!.ShowHoverAsync(new EditorPosition(16, 23)), TimeSpan.FromSeconds(5));
            await ui.WaitUntilAsync(
                host,
                () => editor.IsHoverOpen &&
                      host.FindAllBySlot("code-editor-hover").Count == 1 &&
                      editor.HoverContentMarkdown.Contains("AwAUI.UI.DesktopApplicationLifetime", StringComparison.Ordinal),
                TimeSpan.FromSeconds(5));
            await ui.DrainUiAsync(host, shell);

            var hoverCard = Assert.Single(host.FindAllBySlot("code-editor-hover"));
            var hoverRect = hoverCard.GetBoundingClientRect();

            Assert.Contains("**调试求值** · `AwAUI.UI.DesktopApplicationLifetime`", editor.HoverContentMarkdown, StringComparison.Ordinal);
            Assert.Contains("- `MainWindow`: `\"AwA.Code\"`", editor.HoverContentMarkdown, StringComparison.Ordinal);
            Assert.Contains("- `WindowCount`: `1`", editor.HoverContentMarkdown, StringComparison.Ordinal);

            // Real measured height must NEVER collapse to ~22px!
            Assert.True(
                hoverRect.Height >= 72f,
                $"Hover card collapsed vertically! Expected measured Height >= 72px for multi-line Debug Hover, got {hoverRect.Height:F1}px (rect={hoverRect}).");

            // First child scroll container must also expand naturally to fit content.
            Assert.True(hoverCard.Children.Count > 0);
            var bodyRect = hoverCard.Children[0].GetBoundingClientRect();
            Assert.True(
                bodyRect.Height >= 60f,
                $"Hover card body container collapsed! Expected Height >= 60px, got {bodyRect.Height:F1}px.");

            await ui.PumpWhileWaitingAsync(host, shell.StopDebugAsync(), TimeSpan.FromSeconds(5));
            Assert.Empty(host.Diagnostics);
            Assert.True(await shell.RequestCloseAsync(force: true));
            host.Dispose();
        });

    // -------------------------------------------------------------------------
    // 2. Multi-Target GoToDefinition / GoToImplementation Opens Inline 2-Pane Peek
    // -------------------------------------------------------------------------

    [Fact]
    public Task MultiTargetGoToDefinitionAndImplementation_OpensInlineTwoPanePeekView_WithRealPreviewAndTree() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateSubdir("ws-multi-target");
            var profileDir = CreateSubdir("profile-multi-target");

            WriteFile(wsDir, "Contracts/INotifier.cs", """
                namespace Demo;

                public interface INotifier
                {
                    void Send(string message);
                }

                public sealed class SingleTargetHelper
                {
                    public void Ping() { }
                }
                """);

            WriteFile(wsDir, "Impl/EmailNotifier.cs", """
                namespace Demo;

                public sealed class EmailNotifier : INotifier
                {
                    public void Send(string message) { }
                }
                """);

            WriteFile(wsDir, "Impl/SmsNotifier.cs", """
                namespace Demo;

                public sealed class SmsNotifier : INotifier
                {
                    public void Send(string message) { }
                }
                """);

            WriteFile(wsDir, "Services/ServiceHost.Core.cs", """
                namespace Demo;

                public partial class ServiceHost
                {
                    public void Boot() { }
                }
                """);

            WriteFile(wsDir, "Services/ServiceHost.Extensions.cs", """
                namespace Demo;

                public partial class ServiceHost
                {
                    public void Shutdown() { }
                }
                """);

            var callerPath = WriteFile(wsDir, "Program.cs", """
                namespace Demo;

                public static class Program
                {
                    public static void Main(INotifier notifier, ServiceHost host, SingleTargetHelper helper)
                    {
                        notifier.Send("hi");
                        host.Boot();
                        helper.Ping();
                    }
                }
                """);

            using var host = new ArcTestHost(1360, 860);
            var shell = CreateWorkbench(profileDir, callerPath, isTrusted: true, initialSidebarView: "explorer");
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            var editor = shell.ActiveEditor!;

            // 1) Multi-target GoToDefinition on partial class `ServiceHost` (line 5, col 52) opens 2-pane Peek View!
            editor.SetSelections([new EditorSelection(5, 52, 5, 52)], "test");
            await ui.DrainUiAsync(host, shell);

            var defRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("editor.action.revealDefinition", CommandOrigin.Keybinding).AsTask());
            Assert.True(defRes.Succeeded);
            Assert.True(defRes.Value is true);

            await ui.WaitUntilAsync(host, () => shell.IsPeekViewOpenOnUi && host.FindAllBySlot("vscode-peek-view").Count == 1);
            await ui.DrainUiAsync(host, shell);

            var peekEl = Assert.Single(host.FindAllBySlot("vscode-peek-view"));
            Assert.Single(host.FindAllBySlot("peek-caret"));
            Assert.Single(host.FindAllBySlot("peek-header"));
            var previewPane = Assert.Single(host.FindAllBySlot("peek-preview-pane"));
            Assert.Single(host.FindAllBySlot("peek-tree-pane"));

            // Real read-only CodeEditor mounted inside left preview pane!
            var previewEditors = FindAllBySlotInside(previewPane, "arc-code-editor");
            Assert.Single(previewEditors);

            // Right grouped tree has >= 2 file groups with blue count badges and highlighted match spans!
            var fileGroups = host.FindAllBySlot("peek-file-group");
            Assert.True(fileGroups.Count >= 2, $"Expected >= 2 file groups for partial class ServiceHost, got {fileGroups.Count}.");
            Assert.Equal(fileGroups.Count, host.FindAllBySlot("peek-file-count-badge").Count);
            Assert.NotEmpty(host.FindAllBySlot("peek-match-highlight"));

            // Header shows kind label "定义" and total count.
            var headerText = CollectText(Assert.Single(host.FindAllBySlot("peek-header")));
            Assert.Contains("定义", headerText, StringComparison.Ordinal);
            Assert.Contains("ServiceHost", headerText, StringComparison.Ordinal);

            // Escape closes Peek cleanly.
            host.KeyDown(peekEl, PhysicalKey.Escape);
            await ui.WaitUntilAsync(host, () => !shell.IsPeekViewOpenOnUi && host.FindAllBySlot("vscode-peek-view").Count == 0);

            // 2) Direct CodeEditor.GoToDefinitionAsync(peek: false) (Cmd+Click path) on multi-target `ServiceHost`
            //    also opens OUR 2-pane Peek View (NOT AwA.Arc's flat bottom box)!
            editor.SetPosition(new EditorPosition(5, 52));
            await ui.DrainUiAsync(host, shell);
            await ui.PumpWhileWaitingAsync(host, editor.GoToDefinitionAsync(peek: false));
            await ui.WaitUntilAsync(host, () => shell.IsPeekViewOpenOnUi && host.FindAllBySlot("vscode-peek-view").Count == 1);
            Assert.Empty(host.FindAllBySlot("code-editor-peek")); // Never double-open AwA.Arc flat peek!

            shell.ClosePeekViewOnUi();
            await ui.DrainUiAsync(host, shell);

            // 3) Multi-target GoToImplementation on `INotifier` (line 5, col 32) opens 2-pane Peek View with EmailNotifier & SmsNotifier!
            editor.SetSelections([new EditorSelection(5, 32, 5, 32)], "test");
            await ui.DrainUiAsync(host, shell);
            var implRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("editor.action.goToImplementation", CommandOrigin.Keybinding).AsTask());
            Assert.True(implRes.Succeeded);
            Assert.True(implRes.Value is true);

            await ui.WaitUntilAsync(host, () => shell.IsPeekViewOpenOnUi && host.FindAllBySlot("vscode-peek-view").Count == 1);
            await ui.DrainUiAsync(host, shell);

            var implGroupFiles = host.FindAllBySlot("peek-file-group")
                .Select(static g => g.GetAttribute("data-file") ?? string.Empty)
                .ToList();
            Assert.Contains("EmailNotifier.cs", implGroupFiles);
            Assert.Contains("SmsNotifier.cs", implGroupFiles);

            shell.ClosePeekViewOnUi();
            await ui.DrainUiAsync(host, shell);

            // 4) Single-target GoToDefinition on `SingleTargetHelper` (line 5, col 70) jumps directly WITHOUT opening Peek!
            editor.SetSelections([new EditorSelection(5, 70, 5, 70)], "test");
            await ui.DrainUiAsync(host, shell);
            var singleRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("editor.action.revealDefinition", CommandOrigin.Keybinding).AsTask());
            Assert.True(singleRes.Succeeded);
            await ui.WaitUntilAsync(host, () =>
                shell.ActiveDocument is not null &&
                string.Equals(Path.GetFileName(shell.ActiveDocument.Path), "INotifier.cs", StringComparison.OrdinalIgnoreCase));
            Assert.False(shell.IsPeekViewOpenOnUi);

            Assert.Empty(host.Diagnostics);
            Assert.True(await shell.RequestCloseAsync(force: true));
            host.Dispose();
        });

    // -------------------------------------------------------------------------
    // 3. Interactive Preview Switching, Keyboard Nav, Jump, Escape & Panel Transfer
    // -------------------------------------------------------------------------

    [Fact]
    public Task PeekView_SupportsLivePreviewSwitching_KeyboardNav_EnterJump_EscapeClose_AndOpenInBottomPanel() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateSubdir("ws-peek-interactive");
            var profileDir = CreateSubdir("profile-peek-interactive");

            var contractsPath = WriteFile(wsDir, "Contracts.cs", """
                namespace Demo;

                public interface IRunner
                {
                    void Execute();
                }
                """);

            WriteFile(wsDir, "AlphaRunner.cs", """
                namespace Demo;

                public sealed class AlphaRunner : IRunner
                {
                    public void Execute() { }
                }
                """);

            WriteFile(wsDir, "BetaRunner.cs", """
                namespace Demo;

                public sealed class BetaRunner : IRunner
                {
                    public void Execute() { }
                }
                """);

            using var host = new ArcTestHost(1360, 860);
            var shell = CreateWorkbench(profileDir, contractsPath, isTrusted: true, initialSidebarView: "explorer");
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            var editor = shell.ActiveEditor!;
            editor.SetSelections([new EditorSelection(3, 20, 3, 20)], "test");
            await ui.DrainUiAsync(host, shell);

            // Open Peek References via Shift+F12 (`editor.action.referenceSearch.trigger`)!
            var peekRefsRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("editor.action.referenceSearch.trigger", CommandOrigin.Keybinding).AsTask());
            Assert.True(peekRefsRes.Succeeded);
            Assert.True(peekRefsRes.Value is true);
            await ui.WaitUntilAsync(host, () => shell.IsPeekViewOpenOnUi && host.FindAllBySlot("vscode-peek-view").Count == 1);
            await ui.DrainUiAsync(host, shell);

            var initialHeaderFile = CollectText(Assert.Single(host.FindAllBySlot("peek-header-filename"))).Trim();
            var items = host.FindAllBySlot("peek-result-item");
            Assert.True(items.Count >= 3, $"Expected >= 3 reference items across Contracts/Alpha/Beta, got {items.Count}.");

            // 1) Click a result in a DIFFERENT non-source file group -> switches left preview & header filename live!
            var otherFileItem = items.First(i =>
                !string.Equals(i.GetAttribute("data-file"), initialHeaderFile, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(i.GetAttribute("data-file"), "Contracts.cs", StringComparison.OrdinalIgnoreCase));
            var expectedOtherFile = otherFileItem.GetAttribute("data-file")!;
            host.Click(otherFileItem);
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(expectedOtherFile, CollectText(Assert.Single(host.FindAllBySlot("peek-header-filename"))).Trim());
            Assert.Equal(expectedOtherFile, Assert.Single(host.FindAllBySlot("peek-preview-pane")).GetAttribute("data-preview-file"));
            Assert.True(shell.IsPeekViewOpenOnUi);

            // 2) ArrowDown / ArrowUp steps selection cleanly!
            var beforeIndex = int.Parse(Assert.Single(host.FindAllBySlot("vscode-peek-view")).GetAttribute("data-selected-index")!);
            var peekRoot = Assert.Single(host.FindAllBySlot("vscode-peek-view"));
            host.KeyDown(peekRoot, PhysicalKey.ArrowDown);
            await ui.DrainUiAsync(host, shell);
            var afterDownIndex = int.Parse(Assert.Single(host.FindAllBySlot("vscode-peek-view")).GetAttribute("data-selected-index")!);
            Assert.NotEqual(beforeIndex, afterDownIndex);

            host.KeyDown(Assert.Single(host.FindAllBySlot("vscode-peek-view")), PhysicalKey.ArrowUp);
            await ui.DrainUiAsync(host, shell);
            var afterUpIndex = int.Parse(Assert.Single(host.FindAllBySlot("vscode-peek-view")).GetAttribute("data-selected-index")!);
            Assert.Equal(beforeIndex, afterUpIndex);

            // 3) Enter jumps main editor to the selected target file:line & closes Peek View + records navigation history!
            host.KeyDown(Assert.Single(host.FindAllBySlot("vscode-peek-view")), PhysicalKey.Enter);
            await ui.WaitUntilAsync(host, () =>
                !shell.IsPeekViewOpenOnUi &&
                shell.ActiveDocument is not null &&
                string.Equals(Path.GetFileName(shell.ActiveDocument.Path), expectedOtherFile, StringComparison.OrdinalIgnoreCase));
            await ui.DrainUiAsync(host, shell);

            Assert.Empty(host.FindAllBySlot("vscode-peek-view"));
            Assert.True(shell.CanNavigateBack);

            // NavigateBack returns to Contracts.cs!
            Assert.True(shell.NavigateBackOnUi());
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("Contracts.cs", Path.GetFileName(shell.ActiveDocument!.Path));

            // 4) Re-open Peek and test Escape closes Peek & restores editor focus.
            shell.ActiveEditor!.SetSelections([new EditorSelection(3, 20, 3, 20)], "test");
            await ui.DrainUiAsync(host, shell);
            await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("editor.action.referenceSearch.trigger", CommandOrigin.Keybinding).AsTask());
            await ui.WaitUntilAsync(host, () => shell.IsPeekViewOpenOnUi && host.FindAllBySlot("vscode-peek-view").Count == 1);

            host.KeyDown(Assert.Single(host.FindAllBySlot("vscode-peek-view")), PhysicalKey.Escape);
            await ui.WaitUntilAsync(host, () => !shell.IsPeekViewOpenOnUi && host.FindAllBySlot("vscode-peek-view").Count == 0);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("arc-code-editor", host.Focused?.GetAttribute("data-slot"));

            // 5) Re-open Peek and click `data-slot="peek-open-panel"` -> transfers results to bottom References panel & closes Peek!
            await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("editor.action.referenceSearch.trigger", CommandOrigin.Keybinding).AsTask());
            await ui.WaitUntilAsync(host, () => shell.IsPeekViewOpenOnUi && host.FindAllBySlot("peek-open-panel").Count == 1);
            await ui.DrainUiAsync(host, shell);

            host.Click(Assert.Single(host.FindAllBySlot("peek-open-panel")));
            await ui.WaitUntilAsync(host, () =>
                !shell.IsPeekViewOpenOnUi &&
                shell.IsBottomPanelOpen &&
                shell.ActiveBottomPanelTab == Workbench.ReferencesBottomPanelTabId &&
                shell.ActiveReferencesResult is { TotalCount: >= 3 });

            Assert.Equal("IRunner", shell.ActiveReferencesResult!.SymbolLabel);

            Assert.Empty(host.Diagnostics);
            Assert.True(await shell.RequestCloseAsync(force: true));
            host.Dispose();
        });

    // -------------------------------------------------------------------------
    // 4. CodeLens `N 个引用`, `99+ 个引用`, `Alt+F12` Peek Definition & Context Menu
    // -------------------------------------------------------------------------

    [Fact]
    public Task CodeLensClick_AltF12PeekDefinition_AndFormatReferenceLabelCap99Plus_WorkEndToEnd() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            // 1) Verify CodeLens FormatReferenceLabel 99+ cap & backward-compatible counts!
            Assert.Equal("0 references", WorkspaceReferenceCodeLensAnalyzer.FormatReferenceLabel(-5));
            Assert.Equal("0 references", WorkspaceReferenceCodeLensAnalyzer.FormatReferenceLabel(0));
            Assert.Equal("1 reference", WorkspaceReferenceCodeLensAnalyzer.FormatReferenceLabel(1));
            Assert.Equal("2 references", WorkspaceReferenceCodeLensAnalyzer.FormatReferenceLabel(2));
            Assert.Equal("99 references", WorkspaceReferenceCodeLensAnalyzer.FormatReferenceLabel(99));
            Assert.Equal("99+ references", WorkspaceReferenceCodeLensAnalyzer.FormatReferenceLabel(100));
            Assert.Equal("99+ references", WorkspaceReferenceCodeLensAnalyzer.FormatReferenceLabel(148));

            var wsDir = CreateSubdir("ws-codelens-peek");
            var profileDir = CreateSubdir("profile-codelens-peek");

            var modelPath = WriteFile(wsDir, "Protocol.cs", """
                namespace Demo;

                public sealed class ExtensionHostProtocol
                {
                    public const string Version = "1.0";
                }
                """);

            WriteFile(wsDir, "ConsumerA.cs", """
                namespace Demo;

                public sealed class ConsumerA
                {
                    public string Read() => ExtensionHostProtocol.Version;
                }
                """);

            WriteFile(wsDir, "ConsumerB.cs", """
                namespace Demo;

                public sealed class ConsumerB
                {
                    public ExtensionHostProtocol? Protocol { get; set; }
                }
                """);

            using var host = new ArcTestHost(1360, 860);
            var shell = CreateWorkbench(profileDir, modelPath, isTrusted: true, initialSidebarView: "explorer");
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            var editor = shell.ActiveEditor!;
            await ui.PumpWhileWaitingAsync(host, editor.RefreshCodeLensesAsync());
            await ui.WaitUntilAsync(host, () => editor.CodeLensCount >= 2);

            var protocolLens = Assert.Single(editor.GetVisibleCodeLenses(), static l => l.Range.StartLineNumber == 3);
            Assert.Equal("2 个引用", protocolLens.Command?.Title);
            Assert.NotNull(editor.ExternalCommandHandler);

            // 2) Clicking CodeLens via editor's ExternalCommandHandler opens inline 2-pane Peek View right under line 3
            //    without unnecessarily popping the bottom panel!
            Assert.False(shell.IsBottomPanelOpen);
            var handled = await ui.PumpWhileWaitingAsync(
                host,
                editor.ExternalCommandHandler!(protocolLens.Command!, CancellationToken.None));
            Assert.True(handled);
            await ui.WaitUntilAsync(host, () => shell.IsPeekViewOpenOnUi && host.FindAllBySlot("vscode-peek-view").Count == 1);
            await ui.DrainUiAsync(host, shell);

            Assert.False(shell.IsBottomPanelOpen);
            var groupNames = host.FindAllBySlot("peek-file-group")
                .Select(static g => g.GetAttribute("data-file") ?? string.Empty)
                .ToList();
            Assert.Contains("Protocol.cs", groupNames);
            Assert.Contains("ConsumerA.cs", groupNames);
            Assert.Contains("ConsumerB.cs", groupNames);
            Assert.Equal("Protocol.cs", groupNames[0]); // Source file group prioritized first!

            shell.ClosePeekViewOnUi();
            await ui.DrainUiAsync(host, shell);

            // 3) Alt+F12 (`editor.action.peekDefinition`) opens inline 2-pane Peek View even for a SINGLE definition!
            shell.OpenDocumentCore(Path.Combine(wsDir, "ConsumerA.cs"));
            await ui.WaitUntilAsync(host, () =>
                shell.ActiveDocument is not null &&
                string.Equals(Path.GetFileName(shell.ActiveDocument.Path), "ConsumerA.cs", StringComparison.OrdinalIgnoreCase) &&
                shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            shell.ActiveEditor!.SetSelections([new EditorSelection(5, 35, 5, 35)], "test"); // `ExtensionHostProtocol`
            await ui.DrainUiAsync(host, shell);

            var peekDefRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("editor.action.peekDefinition", CommandOrigin.Keybinding).AsTask());
            Assert.True(peekDefRes.Succeeded);
            Assert.True(peekDefRes.Value is true);
            await ui.WaitUntilAsync(host, () => shell.IsPeekViewOpenOnUi && host.FindAllBySlot("vscode-peek-view").Count == 1);
            await ui.DrainUiAsync(host, shell);

            Assert.Equal("Protocol.cs", CollectText(Assert.Single(host.FindAllBySlot("peek-header-filename"))).Trim());
            Assert.Contains("定义 (1)", CollectText(Assert.Single(host.FindAllBySlot("peek-header"))), StringComparison.Ordinal);
            Assert.Empty(host.FindAllBySlot("code-editor-peek")); // Never pops AwA.Arc flat list!

            // Verify editor context menu includes "速览引用".
            shell.ClosePeekViewOnUi();
            await ui.DrainUiAsync(host, shell);
            var pane = host.FindAllBySlot("editor-pane").First(e => !e.Classes.Contains("wb-hidden"));
            var rect = pane.GetBoundingClientRect();
            var pt = new Point(rect.X + Math.Max(4, rect.Width / 2), rect.Y + Math.Max(4, rect.Height / 2));
            host.PointerDown(pt, PointerButtons.Right);
            host.PointerUp(pt, PointerButtons.Right);
            host.Frame();
            await ui.DrainUiAsync(host, shell);

            var ctxMenu = Assert.Single(host.FindAllBySlot("editor-context-menu"));
            Assert.Contains("速览引用", CollectText(ctxMenu), StringComparison.Ordinal);

            Assert.Empty(host.Diagnostics);
            Assert.True(await shell.RequestCloseAsync(force: true));
            host.Dispose();
        });

    // -------------------------------------------------------------------------
    // 5. Double-Click Jump (Tree + Preview), Group Collapse/Expand, Prev/Next Buttons & Tab Switch Close
    // -------------------------------------------------------------------------

    [Fact]
    public Task PeekView_DoubleClickJumps_GroupToggles_PrevNextButtonsStep_AndTabSwitchClosesCleanly() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateSubdir("ws-peek-extras");
            var profileDir = CreateSubdir("profile-peek-extras");

            var mainPath = WriteFile(wsDir, "Main.cs", """
                namespace Demo;

                public interface ICache
                {
                    string? Get(string key);
                }
                """);

            var memPath = WriteFile(wsDir, "MemoryCache.cs", """
                namespace Demo;

                public sealed class MemoryCache : ICache
                {
                    public string? Get(string key) => null;
                }
                """);

            WriteFile(wsDir, "RedisCache.cs", """
                namespace Demo;

                public sealed class RedisCache : ICache
                {
                    public string? Get(string key) => null;
                }
                """);

            using var host = new ArcTestHost(1360, 860);
            var shell = CreateWorkbench(profileDir, mainPath, isTrusted: true, initialSidebarView: "explorer");
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            shell.ActiveEditor!.SetSelections([new EditorSelection(3, 20, 3, 20)], "test");
            await ui.DrainUiAsync(host, shell);

            // Open Peek References
            await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("editor.action.referenceSearch.trigger", CommandOrigin.Keybinding).AsTask());
            await ui.WaitUntilAsync(host, () => shell.IsPeekViewOpenOnUi && host.FindAllBySlot("vscode-peek-view").Count == 1);
            await ui.DrainUiAsync(host, shell);

            // 1) Toggle collapse/expand on a file group row!
            var groupBefore = host.FindAllBySlot("peek-file-group").First(g => g.GetAttribute("aria-expanded") == "true");
            var groupFile = groupBefore.GetAttribute("data-file")!;
            int itemsBefore = host.FindAllBySlot("peek-result-item").Count;
            host.Click(groupBefore);
            await ui.DrainUiAsync(host, shell);
            Assert.True(host.FindAllBySlot("peek-result-item").Count < itemsBefore);
            var collapsedGroup = host.FindAllBySlot("peek-file-group").First(g => g.GetAttribute("data-file") == groupFile);
            Assert.Equal("false", collapsedGroup.GetAttribute("aria-expanded"));

            // Expand back
            host.Click(collapsedGroup);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(itemsBefore, host.FindAllBySlot("peek-result-item").Count);

            // 2) Prev / Next header buttons step selection!
            var idx0 = int.Parse(Assert.Single(host.FindAllBySlot("vscode-peek-view")).GetAttribute("data-selected-index")!);
            host.Click(Assert.Single(host.FindAllBySlot("peek-next")));
            await ui.DrainUiAsync(host, shell);
            var idx1 = int.Parse(Assert.Single(host.FindAllBySlot("vscode-peek-view")).GetAttribute("data-selected-index")!);
            Assert.NotEqual(idx0, idx1);

            host.Click(Assert.Single(host.FindAllBySlot("peek-prev")));
            await ui.DrainUiAsync(host, shell);
            var idx2 = int.Parse(Assert.Single(host.FindAllBySlot("vscode-peek-view")).GetAttribute("data-selected-index")!);
            Assert.Equal(idx0, idx2);

            // 3) Double-click a tree item in RedisCache.cs jumps main editor & closes Peek View!
            var redisItem = host.FindAllBySlot("peek-result-item").First(i => i.GetAttribute("data-file") == "RedisCache.cs");
            host.Click(redisItem);
            host.Click(host.FindAllBySlot("peek-result-item").First(i => i.GetAttribute("data-file") == "RedisCache.cs"));
            await ui.WaitUntilAsync(host, () =>
                !shell.IsPeekViewOpenOnUi &&
                shell.ActiveDocument is not null &&
                string.Equals(Path.GetFileName(shell.ActiveDocument.Path), "RedisCache.cs", StringComparison.OrdinalIgnoreCase));

            // 4) Re-open Peek on Main.cs and double-click left preview pane -> jumps & closes Peek!
            shell.OpenDocumentCore(mainPath);
            await ui.WaitUntilAsync(host, () =>
                shell.ActiveDocument is not null &&
                string.Equals(Path.GetFileName(shell.ActiveDocument.Path), "Main.cs", StringComparison.OrdinalIgnoreCase));
            await ui.DrainUiAsync(host, shell);
            shell.ActiveEditor!.SetSelections([new EditorSelection(3, 20, 3, 20)], "test");
            await ui.DrainUiAsync(host, shell);

            await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("editor.action.referenceSearch.trigger", CommandOrigin.Keybinding).AsTask());
            await ui.WaitUntilAsync(host, () => shell.IsPeekViewOpenOnUi && host.FindAllBySlot("peek-preview-pane").Count == 1);
            await ui.DrainUiAsync(host, shell);

            var previewPane = Assert.Single(host.FindAllBySlot("peek-preview-pane"));
            var expectedTargetFile = previewPane.GetAttribute("data-preview-file")!;
            var center = previewPane.GetBoundingClientRect().Center;
            host.ClickAt(center);
            host.ClickAt(center);
            await ui.WaitUntilAsync(host, () =>
                !shell.IsPeekViewOpenOnUi &&
                shell.ActiveDocument is not null &&
                string.Equals(Path.GetFileName(shell.ActiveDocument.Path), expectedTargetFile, StringComparison.OrdinalIgnoreCase));

            // 5) Re-open Peek on Main.cs, then switch tab to MemoryCache.cs -> Peek closes automatically!
            shell.OpenDocumentCore(mainPath);
            await ui.WaitUntilAsync(host, () =>
                shell.ActiveDocument is not null &&
                string.Equals(Path.GetFileName(shell.ActiveDocument.Path), "Main.cs", StringComparison.OrdinalIgnoreCase));
            await ui.DrainUiAsync(host, shell);
            shell.ActiveEditor!.SetSelections([new EditorSelection(3, 20, 3, 20)], "test");
            await ui.DrainUiAsync(host, shell);
            await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("editor.action.referenceSearch.trigger", CommandOrigin.Keybinding).AsTask());
            await ui.WaitUntilAsync(host, () => shell.IsPeekViewOpenOnUi);

            shell.OpenDocumentCore(memPath);
            await ui.WaitUntilAsync(host, () =>
                !shell.IsPeekViewOpenOnUi &&
                host.FindAllBySlot("vscode-peek-view").Count == 0 &&
                shell.ActiveDocument is not null &&
                string.Equals(Path.GetFileName(shell.ActiveDocument.Path), "MemoryCache.cs", StringComparison.OrdinalIgnoreCase));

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

    private static Workbench CreateWorkbench(
        string profileDir,
        string initialPath,
        bool isTrusted,
        string initialSidebarView) =>
        new(new WorkbenchOptions
        {
            DisplayLocaleOverride = "zh-CN",
            InitialPath = initialPath,
            ProfileDirectory = profileDir,
            InitialSidebarView = initialSidebarView,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            IsWorkspaceTrusted = isTrusted,
            EnableWorkspaceTrustStartupPrompt = false,
            ConfigurationDebounceDelay = TimeSpan.FromMilliseconds(20),
        });

    private static List<Element> FindAllBySlotInside(Element root, string slot)
    {
        var list = new List<Element>();
        var stack = new Stack<Element>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var el = stack.Pop();
            if (string.Equals(el.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
                list.Add(el);
            for (int i = el.Children.Count - 1; i >= 0; i--)
                stack.Push(el.Children[i]);
        }
        return list;
    }

    private static string CollectText(Element root)
    {
        var sb = new StringBuilder();
        Walk(root, sb);
        return sb.ToString();

        static void Walk(Element el, StringBuilder acc)
        {
            if (el is TextElement t && !string.IsNullOrEmpty(t.Content))
            {
                acc.Append(t.Content);
                acc.Append(' ');
            }
            for (int i = 0; i < el.Children.Count; i++)
                Walk(el.Children[i], acc);
        }
    }

    public void Dispose()
    {
        try { tempRoot.Delete(true); }
        catch { }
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
            Name = "P19CPeekViewHoverFixUiTestThread",
        };
        thread.Start();
        return tcs.Task;
    }

    // -------------------------------------------------------------------------
    // Minimal Mock DAP Server for Multi-Line Debug Hover Layout Verification
    // -------------------------------------------------------------------------

    private sealed class MockHoverLayoutDapServer : IAsyncDisposable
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

        public MockHoverLayoutDapServer(string sourcePath, int pausedLine)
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
                            await RespondSuccessAsync(reqSeq, command, new JsonObject { ["breakpoints"] = new JsonArray() }).ConfigureAwait(false);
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
                                ["threads"] = new JsonArray { new JsonObject { ["id"] = 1, ["name"] = "MainThread" } },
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
                                        ["name"] = "Entry.Run",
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
                                    new JsonObject { ["name"] = "Locals", ["variablesReference"] = 100, ["expensive"] = false },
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
                                        ["value"] = "{AwAUI.UI.DesktopApplicationLifetime}",
                                        ["type"] = "AwAUI.UI.DesktopApplicationLifetime",
                                        ["variablesReference"] = 200,
                                        ["namedVariables"] = 5,
                                    },
                                },
                                200 => new JsonArray
                                {
                                    new JsonObject { ["name"] = "MainWindow", ["value"] = "\"AwA.Code\"", ["type"] = "string", ["variablesReference"] = 0 },
                                    new JsonObject { ["name"] = "ShutdownMode", ["value"] = "OnMainWindowClose", ["type"] = "string", ["variablesReference"] = 0 },
                                    new JsonObject { ["name"] = "WindowCount", ["value"] = "1", ["type"] = "int", ["variablesReference"] = 0 },
                                    new JsonObject { ["name"] = "IsRunning", ["value"] = "true", ["type"] = "bool", ["variablesReference"] = 0 },
                                    new JsonObject { ["name"] = "ExitCode", ["value"] = "0", ["type"] = "int", ["variablesReference"] = 0 },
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

                            if (expr == "desktop")
                            {
                                await RespondSuccessAsync(reqSeq, command, new JsonObject
                                {
                                    ["result"] = "{AwAUI.UI.DesktopApplicationLifetime}",
                                    ["type"] = "AwAUI.UI.DesktopApplicationLifetime",
                                    ["variablesReference"] = 200,
                                    ["namedVariables"] = 5,
                                }).ConfigureAwait(false);
                            }
                            else
                            {
                                await RespondErrorAsync(reqSeq, command, $"Cannot evaluate '{expr}'.").ConfigureAwait(false);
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

        private Task RespondSuccessAsync(int requestSeq, string command, JsonObject body) => WriteJsonAsync(new JsonObject
        {
            ["seq"] = Interlocked.Increment(ref serverSeq),
            ["type"] = "response",
            ["request_seq"] = requestSeq,
            ["success"] = true,
            ["command"] = command,
            ["body"] = body,
        });

        private Task RespondErrorAsync(int requestSeq, string command, string message) => WriteJsonAsync(new JsonObject
        {
            ["seq"] = Interlocked.Increment(ref serverSeq),
            ["type"] = "response",
            ["request_seq"] = requestSeq,
            ["success"] = false,
            ["command"] = command,
            ["message"] = message,
        });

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
                if (read == 0) return null;
                headerBuf.Add(single[0]);
                int n = headerBuf.Count;
                if (n >= 4 && headerBuf[n - 4] == '\r' && headerBuf[n - 3] == '\n' && headerBuf[n - 2] == '\r' && headerBuf[n - 1] == '\n')
                    break;
            }

            var headerText = Encoding.ASCII.GetString(headerBuf.ToArray());
            int contentLength = 0;
            foreach (var line in headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    int.TryParse(line["Content-Length:".Length..].Trim(), out contentLength);
            }
            if (contentLength <= 0) return null;

            var body = new byte[contentLength];
            int offset = 0;
            while (offset < contentLength)
            {
                int r = await stream.ReadAsync(body.AsMemory(offset, contentLength - offset), ct).ConfigureAwait(false);
                if (r == 0) return null;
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

        public async Task WaitUntilAsync(ArcTestHost host, Func<bool> condition, TimeSpan? timeout = null)
        {
            activeHost = host;
            var deadline = Environment.TickCount64 + (long)(timeout ?? TimeSpan.FromSeconds(6)).TotalMilliseconds;
            while (Environment.TickCount64 < deadline)
            {
                await YieldOnUiAsync();
                host.Frame();
                if (condition()) return;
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
                try { queue.Add(() => d(state)); }
                catch (InvalidOperationException) { }
            }
        }
    }
}

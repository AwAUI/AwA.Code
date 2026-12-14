using System.Collections.Concurrent;
using System.Text;
using AwA.Arc;
using AwA.Arc.Tests;
using AwA.Code.Core.Commands;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;
using EditorPosition = AwA.Arc.Editor.TextPosition;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class LocalCompletionTests : IDisposable
{
    private readonly DirectoryInfo workspaceDir = Directory.CreateTempSubdirectory("awacode-comp-ws-");
    private readonly DirectoryInfo profileDir = Directory.CreateTempSubdirectory("awacode-comp-prof-");
    private readonly IDispatcher? previousDispatcher = Reactive.CurrentThreadDispatcher;
    private readonly QueueDispatcher queue = new();

    public LocalCompletionTests()
    {
        Reactive.CurrentThreadDispatcher = queue;
    }

    public void Dispose()
    {
        Reactive.CurrentThreadDispatcher = previousDispatcher;
        try { workspaceDir.Delete(recursive: true); } catch { }
        try { profileDir.Delete(recursive: true); } catch { }
    }

    private Workbench CreateMountedWorkbench(ArcTestHost host, string initialPath)
    {
        var wb = new Workbench(new WorkbenchOptions
        {
            InitialPath = initialPath,
            ProfileDirectory = profileDir.FullName,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
        });
        host.Mount(wb);
        Settle(host, wb);
        return wb;
    }

    private void Settle(ArcTestHost host, Workbench wb)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (wb.IsBusy || queue.Actions.Count > 0)
        {
            if (queue.Actions.TryTake(out var action, TimeSpan.FromMilliseconds(25)))
            {
                action();
                host.Frame();
            }
            else if (!wb.IsBusy)
            {
                break;
            }
            Assert.True(DateTime.UtcNow < deadline, "Workbench UI settle timed out.");
        }
        host.AdvanceClock(80);
        DrainQueue(host);
    }

    private void DrainQueue(ArcTestHost host)
    {
        while (queue.Actions.TryTake(out var action))
        {
            action();
            host.Frame();
        }
        host.Frame();
    }

    private void PumpUntilCompleted(ArcTestHost host, Task task, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!task.IsCompleted)
        {
            if (queue.Actions.TryTake(out var action, TimeSpan.FromMilliseconds(15)))
            {
                action();
                host.Frame();
            }
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for async Workbench task while pumping UI queue.");
        }
        DrainQueue(host);
        task.GetAwaiter().GetResult();
    }

    private T PumpUntilCompleted<T>(ArcTestHost host, Task<T> task, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!task.IsCompleted)
        {
            if (queue.Actions.TryTake(out var action, TimeSpan.FromMilliseconds(15)))
            {
                action();
                host.Frame();
            }
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for async Workbench task while pumping UI queue.");
        }
        DrainQueue(host);
        return task.GetAwaiter().GetResult();
    }

    [Fact]
    public void CtrlSpaceAutoSuggestKeyboardAcceptCancelAndSingleStepUndo()
    {
        var path = Path.Combine(workspaceDir.FullName, "Billing.cs");
        File.WriteAllText(
            path,
            """
            public sealed class BillingService
            {
                public int CalculateTotalAmount(int subtotal) => subtotal;
                public int CalculateTaxRate(int subtotal) => subtotal / 10;

                public int Run()
                {
                    
                }
            }
            """,
            new UTF8Encoding(false));

        using var host = new ArcTestHost(1200, 720);
        var wb = CreateMountedWorkbench(host, path);
        try
        {
            var editor = wb.ActiveEditor!;
            editor.FocusEditor();
            editor.SetPosition(new EditorPosition(8, 9));
            host.Frame();

            // 1. Explicit Ctrl+Space triggers offline keywords + document words.
            host.KeyDown(host.Focused, PhysicalKey.Space, " ", KeyModifiers.Control);
            DrainQueue(host);

            Assert.True(editor.IsSuggestOpen);
            var suggestOverlay = host.FindAllBySlot("code-editor-suggest").SingleOrDefault();
            Assert.NotNull(suggestOverlay);

            var allSuggestions = editor.GetVisibleSuggestions();
            Assert.Contains(allSuggestions, s => s.Label == "return" && s.Kind == CodeEditorCompletionKind.Keyword && s.SourceTag == CodeEditorCompletionSources.Local);
            Assert.Contains(allSuggestions, s => s.Label == "CalculateTotalAmount" && s.SourceTag == CodeEditorCompletionSources.Local);
            Assert.Contains(allSuggestions, s => s.Label == "CalculateTaxRate" && s.SourceTag == CodeEditorCompletionSources.Local);

            // 2. Escape cancels without modifying text.
            var textBeforeCancel = editor.GetText();
            host.KeyDown(host.Focused, PhysicalKey.Escape, "Escape");
            DrainQueue(host);
            Assert.False(editor.IsSuggestOpen);
            Assert.Equal(textBeforeCancel, editor.GetText());

            // 3. Typing identifier auto-triggers suggest and filters dynamically.
            host.TypeText("Calc");
            DrainQueue(host);

            Assert.True(editor.IsSuggestOpen);
            var filtered = editor.GetVisibleSuggestions();
            Assert.True(filtered.Count >= 2);
            Assert.All(filtered, item => Assert.Contains("Calc", item.Label, StringComparison.OrdinalIgnoreCase));

            var firstSelected = editor.SelectedSuggestion;
            Assert.NotNull(firstSelected);

            // 4. ArrowDown moves selection, Enter accepts selected item.
            host.KeyDown(host.Focused, PhysicalKey.ArrowDown, "ArrowDown");
            DrainQueue(host);
            var secondSelected = editor.SelectedSuggestion;
            Assert.NotNull(secondSelected);
            Assert.NotEqual(firstSelected.Label, secondSelected.Label);

            var expectedLabel = secondSelected.Label;
            host.KeyDown(host.Focused, PhysicalKey.Enter, "Enter");
            DrainQueue(host);

            Assert.False(editor.IsSuggestOpen);
            Assert.Contains($"        {expectedLabel}", editor.Document!.GetLineContent(8), StringComparison.Ordinal);

            // 5. Single-step Undo reverts accepted completion cleanly back to typed prefix "Calc".
            Assert.True(editor.Undo());
            DrainQueue(host);
            Assert.Equal("        Calc", editor.Document.GetLineContent(8));

            // 6. Tab also accepts a suggestion.
            host.KeyDown(host.Focused, PhysicalKey.Space, " ", KeyModifiers.Control);
            DrainQueue(host);
            Assert.True(editor.IsSuggestOpen);
            var tabTarget = editor.SelectedSuggestion!.Label;
            host.KeyDown(host.Focused, PhysicalKey.Tab, "Tab");
            DrainQueue(host);
            Assert.False(editor.IsSuggestOpen);
            Assert.Equal($"        {tabTarget}", editor.Document.GetLineContent(8));
            Assert.Empty(host.Diagnostics);
        }
        finally
        {
            _ = wb.BeginTeardownAsync();
        }
    }

    [Fact]
    public void ReadOnlyImeOverlayAndCommentStringGuardsPreventUnwantedSuggest()
    {
        var path = Path.Combine(workspaceDir.FullName, "Guards.cs");
        File.WriteAllText(
            path,
            """
            public sealed class GuardsDemo
            {
                // comment line:
                public string Text = "hello ";
                public int Value = 1;
            }
            """,
            new UTF8Encoding(false));

        using var host = new ArcTestHost(1200, 720);
        var wb = CreateMountedWorkbench(host, path);
        try
        {
            var editor = wb.ActiveEditor!;
            editor.FocusEditor();
            host.Frame();

            // 1. Typing inside comment does not auto-open suggest.
            editor.SetPosition(new EditorPosition(3, editor.Document!.GetLineMaxColumn(3)));
            host.TypeText("pub");
            DrainQueue(host);
            Assert.False(editor.IsSuggestOpen);

            // 2. Typing inside string literal does not auto-open suggest.
            editor.SetPosition(new EditorPosition(4, editor.Document.GetLineContent(4).IndexOf("\"hello ", StringComparison.Ordinal) + 7));
            host.TypeText("ret");
            DrainQueue(host);
            Assert.False(editor.IsSuggestOpen);

            // 3. Command palette overlay suppresses suggest.
            editor.SetPosition(new EditorPosition(5, 1));
            host.KeyDown(host.Focused, PhysicalKey.F1, "F1");
            DrainQueue(host);
            Assert.True(wb.ShouldSuppressSuggestOnUi());
            _ = editor.TriggerSuggestAsync();
            DrainQueue(host);
            Assert.False(editor.IsSuggestOpen);

            // Close command palette and refocus editor.
            host.KeyDown(host.Focused, PhysicalKey.Escape, "Escape");
            DrainQueue(host);
            editor.FocusEditor();
            host.Frame();

            // 4. IME composition hides open suggest and blocks Ctrl+Space while composing.
            host.KeyDown(host.Focused, PhysicalKey.Space, " ", KeyModifiers.Control);
            DrainQueue(host);
            Assert.True(editor.IsSuggestOpen);

            var imeClient = host.Focused?.CustomTextInputClient;
            Assert.NotNull(imeClient);
            imeClient!.SetComposition("zhong", new TextInputRange(0, 5));
            DrainQueue(host);
            Assert.True(editor.IsImeComposing);
            Assert.False(editor.IsSuggestOpen);

            host.KeyDown(host.Focused, PhysicalKey.Space, " ", KeyModifiers.Control);
            DrainQueue(host);
            Assert.False(editor.IsSuggestOpen);

            imeClient.SetComposition(string.Empty, default);
            DrainQueue(host);
            Assert.False(editor.IsImeComposing);

            // 5. Read-only buffer blocks Ctrl+Space and typing.
            editor.Document.IsReadOnly = true;
            var snapshotBeforeReadOnly = editor.GetText();
            host.TypeText("pub");
            host.KeyDown(host.Focused, PhysicalKey.Space, " ", KeyModifiers.Control);
            DrainQueue(host);
            Assert.False(editor.IsSuggestOpen);
            Assert.Equal(snapshotBeforeReadOnly, editor.GetText());

            Assert.Empty(host.Diagnostics);
        }
        finally
        {
            _ = wb.BeginTeardownAsync();
        }
    }

    [Fact]
    public void CoexistsWithExternalLspProviderWithoutObscuringTypeInfoAndSurvivesSplitClose()
    {
        var path = Path.Combine(workspaceDir.FullName, "Coexist.cs");
        File.WriteAllText(
            path,
            """
            public sealed class OrderProcessor
            {
                public decimal CalculateOrderTotal(decimal amount) => amount;
                public decimal CalculateOrderDiscount(decimal amount) => amount * 0.1m;

                public void Run()
                {
                    
                }
            }
            """,
            new UTF8Encoding(false));

        using var host = new ArcTestHost(1200, 720);
        var wb = CreateMountedWorkbench(host, path);
        try
        {
            var leftEditor = wb.ActiveEditor!;
            var doc = leftEditor.Document!;

            // Register a simulated LSP provider on the same shared EditorDocument.
            using var lspReg = doc.RegisterCompletionProvider(new FakeLspCompletionProvider(), "csharp");

            // Split editor right to verify shared document providers survive closing one split view.
            var splitBtn = host.FindAll(e => e.GetAttribute("aria-label") == "向右拆分编辑器").Last();
            host.Click(splitBtn);
            Settle(host, wb);
            Assert.Equal(2, wb.GroupCount);
            var rightEditor = wb.ActiveEditor!;
            Assert.NotSame(leftEditor, rightEditor);
            Assert.Same(doc, rightEditor.Document);

            // Close the right split view; left view must keep both local and LSP providers intact.
            var closeRightBtn = host.FindAll(e => e.GetAttribute("aria-label") == "关闭 Coexist.cs").Last();
            host.Click(closeRightBtn);
            Settle(host, wb);
            Assert.Equal(1, wb.GroupCount);
            Assert.Same(leftEditor, wb.ActiveEditor);

            leftEditor.FocusEditor();
            leftEditor.SetPosition(new EditorPosition(8, 9));
            host.Frame();

            host.TypeText("Calc");
            DrainQueue(host);

            Assert.True(leftEditor.IsSuggestOpen);
            var items = leftEditor.GetVisibleSuggestions();

            // 1. LSP item for CalculateOrderTotal replaces duplicate local word and keeps full type info & docs.
            var lspTotalMatches = items.Where(i => i.Label == "CalculateOrderTotal").ToList();
            Assert.Single(lspTotalMatches);
            var lspTotal = lspTotalMatches[0];
            Assert.Equal(CodeEditorCompletionSources.External, lspTotal.SourceTag);
            Assert.Equal(CodeEditorCompletionKind.Method, lspTotal.Kind);
            Assert.Equal("decimal OrderProcessor.CalculateOrderTotal(decimal amount)", lspTotal.Detail);
            Assert.Equal("Calculates final order total.", lspTotal.Documentation);

            // 2. Local word CalculateOrderDiscount coexists alongside LSP suggestions and ranks after LSP item.
            var localDiscountIdx = items.ToList().FindIndex(i => i.Label == "CalculateOrderDiscount");
            var lspTotalIdx = items.ToList().FindIndex(i => i.Label == "CalculateOrderTotal");
            Assert.True(localDiscountIdx >= 0, "Expected local document word CalculateOrderDiscount to coexist.");
            Assert.Equal(CodeEditorCompletionSources.Local, items[localDiscountIdx].SourceTag);
            Assert.True(lspTotalIdx < localDiscountIdx, "Expected LSP semantic item to rank ahead of local fallback item.");

            // 3. Member trigger '.' shows only LSP member suggestions without local word noise.
            host.KeyDown(host.Focused, PhysicalKey.Escape, "Escape");
            DrainQueue(host);
            host.TypeText(".");
            DrainQueue(host);
            Assert.True(leftEditor.IsSuggestOpen);
            var dotItems = leftEditor.GetVisibleSuggestions();
            Assert.Contains(dotItems, i => i.Label == "ToString" && i.SourceTag == CodeEditorCompletionSources.External && i.Detail == "string object.ToString()");
            Assert.DoesNotContain(dotItems, i => i.SourceTag == CodeEditorCompletionSources.Local);

            // 4. Disposing/disconnecting LSP provider restores pure local offline completion seamlessly.
            host.KeyDown(host.Focused, PhysicalKey.Escape, "Escape");
            DrainQueue(host);
            lspReg.Dispose();
            leftEditor.SetPosition(new EditorPosition(8, 13)); // right after "Calc"
            host.KeyDown(host.Focused, PhysicalKey.Space, " ", KeyModifiers.Control);
            DrainQueue(host);
            Assert.True(leftEditor.IsSuggestOpen);
            var fallbackItems = leftEditor.GetVisibleSuggestions();
            Assert.Contains(fallbackItems, i => i.Label == "CalculateOrderTotal" && i.SourceTag == CodeEditorCompletionSources.Local);
            Assert.DoesNotContain(fallbackItems, i => i.SourceTag == CodeEditorCompletionSources.External);

            Assert.Empty(host.Diagnostics);
        }
        finally
        {
            _ = wb.BeginTeardownAsync();
        }
    }

    [Fact]
    public void SuggestWidget_ProtectsKeysFromUserKeybindings_ExposesContextKey_AndRespectsRealWorkspaceTrust()
    {
        var path = Path.Combine(workspaceDir.FullName, "CommandIntegration.cpp");
        File.WriteAllText(
            path,
            """
            struct VectorMath {
                int ComputeMagnitude(int value) { return value; }
                int Run() {
                    
                }
            };
            """,
            new UTF8Encoding(false));

        using var host = new ArcTestHost(1200, 720);
        var wb = new Workbench(new WorkbenchOptions
        {
            InitialPath = path,
            ProfileDirectory = profileDir.FullName,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            IsWorkspaceTrusted = false,
        });
        host.Mount(wb);
        Settle(host, wb);
        try
        {
            var editor = wb.ActiveEditor!;
            Assert.Equal("cpp", editor.Document!.LanguageId);
            editor.FocusEditor();
            editor.SetPosition(new EditorPosition(4, 9));
            host.Frame();

            // 1. Real workspace trust is surfaced in context keys (not hardcoded true) and trust command updates it.
            var untrustedCtx = wb.CollectContextValuesOnUi(explicitTarget: null, forEditorContextMenu: false);
            Assert.True(untrustedCtx.TryGetValue(ContextKeyNames.IsWorkspaceTrusted, out var trustVal));
            Assert.False(trustVal.BoolValue);
            Assert.True(untrustedCtx.TryGetValue(ContextKeyNames.SuggestWidgetVisible, out var suggestClosedVal));
            Assert.False(suggestClosedVal.BoolValue);

            var trustResult = PumpUntilCompleted(host, wb.DispatchCommandAsync("workbench.action.trustWorkspace").AsTask());
            Assert.True(trustResult.Succeeded);
            Assert.True(wb.IsWorkspaceTrusted);
            var trustedCtx = wb.CollectContextValuesOnUi(explicitTarget: null, forEditorContextMenu: false);
            Assert.True(trustedCtx[ContextKeyNames.IsWorkspaceTrusted].BoolValue);

            // 2. Command palette exposes triggerSuggest & revealDefinition & restartLanguageServers.
            var registered = wb.GetRegisteredCommands();
            Assert.Contains(registered, c => c.Id == "editor.action.triggerSuggest");
            Assert.Contains(registered, c => c.Id == "editor.action.revealDefinition");
            Assert.Contains(registered, c => c.Id == "workbench.action.restartLanguageServers");

            // 3. Even if user keybindings bind Enter to a workbench command, SuggestController consumes Enter while open.
            wb.ApplyUserKeybindingsJson("""[{"key":"enter","command":"workbench.action.toggleSidebarVisibility","when":"editorTextFocus"}]""");
            var sidebarBefore = wb.CollectContextValuesOnUi(null, false)[ContextKeyNames.SideBarVisible].BoolValue;

            host.TypeText("Comp");
            DrainQueue(host);
            Assert.True(editor.IsSuggestOpen);
            Assert.True(wb.CollectContextValuesOnUi(null, false)[ContextKeyNames.SuggestWidgetVisible].BoolValue);

            host.KeyDown(host.Focused, PhysicalKey.Enter, "Enter");
            DrainQueue(host);
            Assert.False(editor.IsSuggestOpen);
            Assert.Contains("ComputeMagnitude", editor.Document.GetLineContent(4), StringComparison.Ordinal);
            Assert.Equal(sidebarBefore, wb.CollectContextValuesOnUi(null, false)[ContextKeyNames.SideBarVisible].BoolValue);

            // 4. Opening Command Palette immediately dismisses an open suggest popup.
            var triggerResult = PumpUntilCompleted(host, wb.DispatchCommandAsync("editor.action.triggerSuggest").AsTask());
            Assert.True(triggerResult.Succeeded);
            Assert.True(editor.IsSuggestOpen);

            host.KeyDown(host.Focused, PhysicalKey.F1, "F1");
            DrainQueue(host);
            Assert.False(editor.IsSuggestOpen);

            Assert.Empty(host.Diagnostics);
        }
        finally
        {
            PumpUntilCompleted(host, wb.BeginTeardownAsync());
        }
    }

    [Fact]
    public void RapidAutoSuggestFollowedByCtrlSpaceAndUnmount_NeverCancelsNewRequestOrThrowsOnDispose()
    {
        var path = Path.Combine(workspaceDir.FullName, "utf16_offline.cpp");
        File.WriteAllText(
            path,
            """
            int utf16_local = 42;
            int run() {
                
            }
            """,
            new UTF8Encoding(false));

        using var host = new ArcTestHost(1200, 720);
        var wb = new Workbench(new WorkbenchOptions
        {
            InitialPath = path,
            ProfileDirectory = profileDir.FullName,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            IsWorkspaceTrusted = false,
        });
        host.Mount(wb);
        Settle(host, wb);
        try
        {
            var editor = wb.ActiveEditor!;
            Assert.Equal("cpp", editor.Document!.LanguageId);
            editor.FocusEditor();
            editor.SetPosition(new EditorPosition(3, 5));
            host.Frame();

            // Reproduce V's T05 race: type identifier prefix (queuing auto-suggest #1) and immediately
            // invoke Ctrl+Space (queuing request #2) BEFORE draining queued UI callbacks.
            host.TypeText("utf16_l");
            host.KeyDown(host.Focused, PhysicalKey.Space, " ", KeyModifiers.Control);
            DrainQueue(host);

            Assert.True(editor.IsSuggestOpen, "Stale auto-suggest callback must not cancel the newer Ctrl+Space request.");
            var items = editor.GetVisibleSuggestions();
            Assert.Contains(items, i => i.Label == "utf16_local" && i.SourceTag == CodeEditorCompletionSources.Local);

            // Capture real bitmap showing syntax highlighting + open suggest popup for visual verification.
            using var bitmap = host.RenderBitmap(Color.Black);
            Assert.True(ArcTestHost.CountNonColorPixels(bitmap, Color.Black) > 2000);

            // Queue another rapid typing burst and immediately teardown/unmount BEFORE draining the UI queue.
            // Late queued callbacks must exit cleanly without ObjectDisposedException.
            host.TypeText("o");
            host.KeyDown(host.Focused, PhysicalKey.Space, " ", KeyModifiers.Control);
            PumpUntilCompleted(host, wb.BeginTeardownAsync());
            DrainQueue(host);
            Assert.Empty(host.Diagnostics);
        }
        finally
        {
            if (wb.WindowScope.IsActive)
                PumpUntilCompleted(host, wb.BeginTeardownAsync());
        }
    }

    private sealed class FakeLspCompletionProvider : ICodeEditorCompletionProvider
    {
        public string ProviderId => "test.fakeLsp";

        public IReadOnlyList<string>? TriggerCharacters => ["."];

        public ValueTask<IReadOnlyList<CodeEditorCompletionItem>?> ProvideCompletionsAsync(
            EditorDocument document,
            CodeEditorCompletionContext context,
            CancellationToken cancellationToken)
        {
            if (context.TriggerKind == CodeEditorCompletionTriggerKind.TriggerCharacter && context.TriggerCharacter == ".")
            {
                return ValueTask.FromResult<IReadOnlyList<CodeEditorCompletionItem>?>(
                [
                    new CodeEditorCompletionItem
                    {
                        Label = "ToString",
                        InsertText = "ToString()",
                        Kind = CodeEditorCompletionKind.Method,
                        Detail = "string object.ToString()",
                        Documentation = "Returns string representation.",
                        SourceTag = CodeEditorCompletionSources.External,
                    },
                ]);
            }

            return ValueTask.FromResult<IReadOnlyList<CodeEditorCompletionItem>?>(
            [
                new CodeEditorCompletionItem
                {
                    Label = "CalculateOrderTotal",
                    InsertText = "CalculateOrderTotal",
                    Kind = CodeEditorCompletionKind.Method,
                    Detail = "decimal OrderProcessor.CalculateOrderTotal(decimal amount)",
                    Documentation = "Calculates final order total.",
                    SourceTag = CodeEditorCompletionSources.External,
                },
            ]);
        }
    }

    private sealed class QueueDispatcher : IDispatcher
    {
        private readonly int owner = Environment.CurrentManagedThreadId;
        public readonly BlockingCollection<Action> Actions = new();
        public bool CheckAccess() => Environment.CurrentManagedThreadId == owner;
        public void Post(Action action) => Actions.Add(action);
    }
}

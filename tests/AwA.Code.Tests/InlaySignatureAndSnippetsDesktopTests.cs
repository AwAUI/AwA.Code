using System.Collections.Concurrent;
using System.Text;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Arc.Editor.Lsp;
using AwA.Arc.Tests;
using AwA.Code.Core.Snippets;
using AwA.Code.Desktop;
using AwA.Code.Desktop.LanguageFeatures;
using AwAUI;
using AwAUI.Threading;
using AwAUI.UI;
using EditorPosition = AwA.Arc.Editor.TextPosition;
using EditorRange = AwA.Arc.Editor.TextRange;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class InlaySignatureAndSnippetsDesktopTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-p17d-desktop-");

    private const string SignatureSampleCs = """
        using System;

        public sealed class WindowOptions
        {
            public string Title { get; }
            public bool UseCustomChrome { get; }

            public WindowOptions(string title, bool useCustomChrome = true)
            {
                Title = title;
                UseCustomChrome = useCustomChrome;
            }
        }

        public sealed class AppEntry
        {
            /// <summary>Configures and creates the desktop window options.</summary>
            public WindowOptions CreateWindowOptions(string title, bool useCustomChrome = true)
            {
                return new WindowOptions(title, useCustomChrome);
            }

            public void Start()
            {
                var options = CreateWindowOptions("AwA.Code", true);
                Console.WriteLine(options.Title);
            }
        }
        """;

    // -------------------------------------------------------------------------
    // 1. Signature Help (Parameter Hints): Local Fallback + Command + Active Param
    // -------------------------------------------------------------------------

    [Fact]
    public Task SignatureHelp_TriggerParameterHintsAndCommand_OpensPopupWithActiveParameter() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateSubdir("ws-sig-help");
            var profileDir = CreateSubdir("profile-sig-help");
            var programPath = WriteFile(wsDir, "Program.cs", SignatureSampleCs);

            using var host = new ArcTestHost(1360, 860);
            var shell = CreateWorkbench(profileDir, programPath, isTrusted: true);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var editor = shell.ActiveEditor;
            Assert.NotNull(editor);
            var doc = editor.Document;
            Assert.NotNull(doc);

            // Line 25: `        var options = CreateWindowOptions("AwA.Code", true);`
            // Position caret right inside first argument (`("AwA.Code"`).
            var callLine = doc.GetLineContent(25);
            int openParenCol = callLine.IndexOf("CreateWindowOptions(", StringComparison.Ordinal) + "CreateWindowOptions(".Length + 1;
            Assert.True(openParenCol > 1, $"Unexpected line 25: {callLine}");

            editor.SetPosition(new EditorPosition(25, openParenCol));
            await ui.DrainUiAsync(host, shell);

            await ui.PumpWhileWaitingAsync(host, editor.TriggerParameterHintsAsync(), TimeSpan.FromSeconds(5));
            await ui.WaitUntilAsync(
                host,
                () => editor.IsParameterHintsOpen && host.FindAllBySlot("code-editor-parameter-hints").Count == 1,
                TimeSpan.FromSeconds(5));

            var popupFirst = Assert.Single(host.FindAllBySlot("code-editor-parameter-hints"));
            var activeParamFirst = Assert.Single(host.FindAllBySlot("code-editor-parameter-hints-active-param"));
            Assert.Contains("CreateWindowOptions", CollectElementText(popupFirst), StringComparison.Ordinal);
            Assert.Contains("string title", CollectElementText(activeParamFirst), StringComparison.Ordinal);

            // Move caret past the comma into the second argument and trigger via Command Palette command!
            editor.HideParameterHints();
            await ui.DrainUiAsync(host, shell);

            int commaCol = callLine.IndexOf(',', openParenCol - 1) + 2;
            Assert.True(commaCol > openParenCol);
            editor.SetPosition(new EditorPosition(25, commaCol));
            await ui.DrainUiAsync(host, shell);

            await ui.PumpWhileWaitingAsync(
                host,
                shell.ExecuteCommandAsync("editor.action.triggerParameterHints"),
                TimeSpan.FromSeconds(5));
            await ui.WaitUntilAsync(
                host,
                () => editor.IsParameterHintsOpen && host.FindAllBySlot("code-editor-parameter-hints").Count == 1,
                TimeSpan.FromSeconds(5));

            var activeParamSecond = Assert.Single(host.FindAllBySlot("code-editor-parameter-hints-active-param"));
            Assert.Contains("bool useCustomChrome = true", CollectElementText(activeParamSecond), StringComparison.Ordinal);

            // Verify Python & TypeScript instant local signature fallback as well.
            var pyPath = WriteFile(wsDir, "calc.py", "def compute_total(price: float, tax: float) -> float:\n    \"\"\"Compute final price.\"\"\"\n    return price + tax\n\nval = compute_total(10.0, 2.0)\n");
            shell.OpenDocumentCore(pyPath);
            await ui.WaitUntilAsync(
                host,
                () => shell.ActiveEditor is { Document: { } pyDoc } && string.Equals(pyDoc.LanguageId, "python", StringComparison.OrdinalIgnoreCase),
                TimeSpan.FromSeconds(5));
            await ui.DrainUiAsync(host, shell);

            var pyEditor = shell.ActiveEditor;
            Assert.NotNull(pyEditor);
            var pyDoc2 = pyEditor.Document;
            Assert.NotNull(pyDoc2);
            var pyLine = pyDoc2.GetLineContent(5);
            int pySecondParamCol = pyLine.IndexOf(',', StringComparison.Ordinal) + 2;
            pyEditor.SetPosition(new EditorPosition(5, pySecondParamCol));
            await ui.DrainUiAsync(host, shell);

            await ui.PumpWhileWaitingAsync(host, pyEditor.TriggerParameterHintsAsync(), TimeSpan.FromSeconds(5));
            await ui.WaitUntilAsync(
                host,
                () => pyEditor.IsParameterHintsOpen && host.FindAllBySlot("code-editor-parameter-hints").Count == 1,
                TimeSpan.FromSeconds(5));
            var pyActive = Assert.Single(host.FindAllBySlot("code-editor-parameter-hints-active-param"));
            Assert.Contains("tax: float", CollectElementText(pyActive), StringComparison.Ordinal);

            var tsPath = WriteFile(wsDir, "greet.ts", "/** Builds a greeting message. */\nexport function formatGreeting(name: string, excited: boolean): string {\n  return excited ? name + '!' : name;\n}\nconst msg = formatGreeting('AwA', true);\n");
            shell.OpenDocumentCore(tsPath);
            await ui.WaitUntilAsync(
                host,
                () => shell.ActiveEditor is { Document: { } tsDoc } && string.Equals(tsDoc.LanguageId, "typescript", StringComparison.OrdinalIgnoreCase),
                TimeSpan.FromSeconds(5));
            await ui.DrainUiAsync(host, shell);

            var tsEditor = shell.ActiveEditor;
            Assert.NotNull(tsEditor);
            var tsDoc2 = tsEditor.Document;
            Assert.NotNull(tsDoc2);
            var tsLine = tsDoc2.GetLineContent(5);
            int tsFirstParamCol = tsLine.IndexOf("formatGreeting(", StringComparison.Ordinal) + "formatGreeting(".Length + 1;
            tsEditor.SetPosition(new EditorPosition(5, tsFirstParamCol));
            await ui.DrainUiAsync(host, shell);

            await ui.PumpWhileWaitingAsync(host, tsEditor.TriggerParameterHintsAsync(), TimeSpan.FromSeconds(5));
            await ui.WaitUntilAsync(
                host,
                () => tsEditor.IsParameterHintsOpen && host.FindAllBySlot("code-editor-parameter-hints").Count == 1,
                TimeSpan.FromSeconds(5));
            var tsActive = Assert.Single(host.FindAllBySlot("code-editor-parameter-hints-active-param"));
            Assert.Contains("name: string", CollectElementText(tsActive), StringComparison.Ordinal);

            Assert.Empty(host.Diagnostics);
            Assert.True(await shell.RequestCloseAsync(force: true));
            host.Dispose();
        });

    // -------------------------------------------------------------------------
    // 2. Multi-Layer Snippets: Completion + Variable/Tab-Stop Expansion + Command
    // -------------------------------------------------------------------------

    [Fact]
    public Task Snippets_UserAndBuiltInCompletionAndInsertSnippetCommand_ExpandVariablesAndTabStops() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateSubdir("ws-snippets");
            var profileDir = CreateSubdir("profile-snippets");

            // Write a custom User snippet into <ProfileDirectory>/snippets/csharp.json using $TM_FILENAME_BASE + tab-stops.
            var userSnippetsDir = Path.Combine(profileDir, "snippets");
            Directory.CreateDirectory(userSnippetsDir);
            await File.WriteAllTextAsync(
                Path.Combine(userSnippetsDir, "csharp.json"),
                """
                {
                  "Custom Widget Factory": {
                    "prefix": "myfactory",
                    "body": [
                      "public static $TM_FILENAME_BASE Create(${1:string name}) => new($1);$0"
                    ],
                    "description": "Generates a static factory for the current file type."
                  }
                }
                """,
                Utf8NoBom);

            var csPath = WriteFile(
                wsDir,
                "WidgetService.cs",
                """
                public sealed class WidgetService
                {
                    public WidgetService(string name) {}
                    
                }
                """);

            using var host = new ArcTestHost(1360, 860);
            var shell = CreateWorkbench(profileDir, csPath, isTrusted: true);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var editor = shell.ActiveEditor;
            Assert.NotNull(editor);
            var doc = editor.Document;
            Assert.NotNull(doc);

            // Place caret on blank indented line 4 and trigger suggest (`Ctrl+Space`).
            editor.SetPosition(new EditorPosition(4, 5));
            await ui.DrainUiAsync(host, shell);

            await ui.PumpWhileWaitingAsync(host, editor.TriggerSuggestAsync(), TimeSpan.FromSeconds(5));
            await ui.WaitUntilAsync(
                host,
                () => editor.IsSuggestOpen && editor.GetVisibleSuggestions().Count > 0,
                TimeSpan.FromSeconds(5));

            var suggestions = editor.GetVisibleSuggestions();
            var userSnippetItem = suggestions.FirstOrDefault(s =>
                string.Equals(s.Label, "myfactory", StringComparison.Ordinal) &&
                s.Kind == CodeEditorCompletionKind.Snippet &&
                s.IsSnippet);
            Assert.NotNull(userSnippetItem);
            Assert.Contains("WidgetService", userSnippetItem.InsertText ?? string.Empty, StringComparison.Ordinal);
            Assert.Contains(shell.L("keybindings.sourceUser"), userSnippetItem.Detail ?? string.Empty, StringComparison.Ordinal);

            // Built-in C# snippets (e.g. `prop`, `cw`, `ctor`) must also be exposed as Snippet completion items.
            Assert.Contains(suggestions, s =>
                string.Equals(s.Label, "prop", StringComparison.Ordinal) &&
                s.Kind == CodeEditorCompletionKind.Snippet &&
                s.IsSnippet);
            Assert.Contains(suggestions, s =>
                string.Equals(s.Label, "cw", StringComparison.Ordinal) &&
                s.Kind == CodeEditorCompletionKind.Snippet &&
                s.IsSnippet);

            editor.HideSuggest();
            await ui.DrainUiAsync(host, shell);

            // Insert snippet via CodeEditor.InsertSnippet and verify $TM_FILENAME_BASE expansion + tab-stop mode!
            Assert.True(editor.InsertSnippet(userSnippetItem.InsertText!));
            await ui.DrainUiAsync(host, shell);

            var afterInsertText = doc.GetText();
            Assert.Contains("public static WidgetService Create(string name) => new(string name);", afterInsertText, StringComparison.Ordinal);
            Assert.True(editor.IsInSnippetMode, "Expected CodeEditor.IsInSnippetMode to be active after inserting snippet with $1/$0 tab-stops.");

            // Now exercise the Command Palette `editor.action.insertSnippet` QuickPick end-to-end!
            editor.SetPosition(new EditorPosition(4, 5));
            await ui.DrainUiAsync(host, shell);

            await ui.PumpWhileWaitingAsync(
                host,
                shell.ExecuteCommandAsync("editor.action.insertSnippet"),
                TimeSpan.FromSeconds(5));

            await ui.WaitUntilAsync(
                host,
                () => host.FindAllBySlot("quickpick").Count == 1 && host.FindAllBySlot("quickpick-item").Count > 0,
                TimeSpan.FromSeconds(5));

            var quickPickItems = host.FindAllBySlot("quickpick-item");
            var myFactoryRow = quickPickItems.FirstOrDefault(el =>
                CollectElementText(el).Contains("myfactory", StringComparison.Ordinal) &&
                CollectElementText(el).Contains(shell.L("keybindings.sourceUser"), StringComparison.Ordinal));
            Assert.NotNull(myFactoryRow);

            // Clicking the user snippet row closes QuickPick and inserts the expanded snippet into the editor.
            host.Click(myFactoryRow);
            await ui.WaitUntilAsync(
                host,
                () => host.FindAllBySlot("quickpick").Count == 0,
                TimeSpan.FromSeconds(5));
            await ui.DrainUiAsync(host, shell);

            // The factory snippet text should now appear twice (once from InsertSnippet, once from QuickPick command).
            var finalText = doc.GetText();
            int firstIdx = finalText.IndexOf("public static WidgetService Create(string name)", StringComparison.Ordinal);
            int secondIdx = firstIdx >= 0
                ? finalText.IndexOf("public static WidgetService Create(string name)", firstIdx + 1, StringComparison.Ordinal)
                : -1;
            Assert.True(secondIdx > firstIdx, $"Expected QuickPick snippet insertion to insert second factory line. Buffer:\n{finalText}");

            Assert.Empty(host.Diagnostics);
            Assert.True(await shell.RequestCloseAsync(force: true));
            host.Dispose();
        });

    // -------------------------------------------------------------------------
    // 3. Inlay Hints Registration & `editor.inlayHints.enabled` Setting Toggle
    // -------------------------------------------------------------------------

    [Fact]
    public Task InlayHints_RegistrationRespectsEnabledSettingAndMapsLspHintsCleanly() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateSubdir("ws-inlay-hints");
            var profileDir = CreateSubdir("profile-inlay-hints");
            var csPath = WriteFile(
                wsDir,
                "InlaySample.cs",
                """
                public sealed class InlaySample
                {
                    public void Run()
                    {
                        var answer = Compute(42);
                    }

                    private int Compute(int value) => value;
                }
                """);

            using var host = new ArcTestHost(1360, 860);
            var shell = CreateWorkbench(profileDir, csPath, isTrusted: true);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var editor = shell.ActiveEditor;
            Assert.NotNull(editor);
            var doc = editor.Document;
            Assert.NotNull(doc);

            // Confirm EditorHoverAndNavigationRegistration attached WorkspaceInlayHintsProvider onto the active tab.
            var activeTab = shell.ActiveEditorTab;
            Assert.NotNull(activeTab);
            var registration = activeTab.HoverAndNavigation;
            Assert.NotNull(registration);
            Assert.NotNull(registration.InlayHintsProvider);
            Assert.NotNull(registration.SignatureHelpProvider);
            Assert.NotNull(registration.SnippetProvider);
            Assert.True(registration.InlayHintsProvider.IsEnabledForDocument(doc));

            // Register a WorkspaceInlayHintsProvider backed by deterministic LSP inlay hints to verify
            // coordinate conversion (0-based -> 1-based), kind mapping, and `editor.inlayHints.enabled` toggling.
            int changedCount = 0;
            using var mockLspProvider = new WorkspaceInlayHintsProvider(
                shell,
                queryOverride: (_, _, _) => Task.FromResult<IReadOnlyList<LspInlayHint>>(
                [
                    new LspInlayHint(new LspPosition(4, 18), ": int", Kind: 1, PaddingLeft: false, PaddingRight: true, Tooltip: "Inferred type System.Int32"),
                    new LspInlayHint(new LspPosition(4, 29), "value:", Kind: 2, PaddingLeft: false, PaddingRight: true, Tooltip: "Parameter value"),
                ]));
            mockLspProvider.Changed += () => Interlocked.Increment(ref changedCount);

            using var docReg = doc.RegisterInlayHintsProvider(mockLspProvider);

            // Verify direct mapping first ("on" by default).
            var mappedHints = await mockLspProvider.ProvideInlayHintsAsync(
                doc,
                new EditorRange(1, 1, doc.LineCount, 1),
                CancellationToken.None);
            Assert.NotNull(mappedHints);
            Assert.Equal(2, mappedHints.Count);
            Assert.Equal(new EditorPosition(5, 19), mappedHints[0].Position);
            Assert.Equal(CodeEditorInlayHintKind.Type, mappedHints[0].Kind);
            Assert.Equal(": int", mappedHints[0].Label);
            Assert.Equal(new EditorPosition(5, 30), mappedHints[1].Position);
            Assert.Equal(CodeEditorInlayHintKind.Parameter, mappedHints[1].Kind);
            Assert.Equal("value:", mappedHints[1].Label);

            // Refresh inlay hints on the live CodeEditor and verify InlayHintCount updates.
            await ui.PumpWhileWaitingAsync(host, editor.RefreshInlayHintsAsync(), TimeSpan.FromSeconds(5));
            await ui.WaitUntilAsync(host, () => editor.InlayHintCount == 2, TimeSpan.FromSeconds(5));
            Assert.Equal(2, editor.InlayHintCount);

            // Toggle `editor.inlayHints.enabled` to `"off"` -> provider raises Changed, returns empty, clears hints!
            await File.WriteAllTextAsync(
                Path.Combine(shell.ProfileDirectory, "settings.json"),
                """{ "editor.inlayHints.enabled": "off" }""",
                Utf8NoBom);
            await ui.PumpWhileWaitingAsync(host, shell.Configuration.ReloadAsync().AsTask(), TimeSpan.FromSeconds(5));
            await ui.DrainUiAsync(host, shell);

            Assert.False(registration.InlayHintsProvider.IsEnabledForDocument(doc));
            Assert.False(mockLspProvider.IsEnabledForDocument(doc));
            Assert.True(Volatile.Read(ref changedCount) >= 1);

            await ui.PumpWhileWaitingAsync(host, editor.RefreshInlayHintsAsync(), TimeSpan.FromSeconds(5));
            await ui.WaitUntilAsync(host, () => editor.InlayHintCount == 0, TimeSpan.FromSeconds(5));
            Assert.Equal(0, editor.InlayHintCount);

            // Verify `"offUnlessPressed"` disables hints by default while `"onUnlessPressed"` keeps them enabled.
            await File.WriteAllTextAsync(
                Path.Combine(shell.ProfileDirectory, "settings.json"),
                """{ "editor.inlayHints.enabled": "offUnlessPressed" }""",
                Utf8NoBom);
            await ui.PumpWhileWaitingAsync(host, shell.Configuration.ReloadAsync().AsTask(), TimeSpan.FromSeconds(5));
            Assert.False(mockLspProvider.IsEnabledForDocument(doc));

            await File.WriteAllTextAsync(
                Path.Combine(shell.ProfileDirectory, "settings.json"),
                """{ "editor.inlayHints.enabled": "onUnlessPressed" }""",
                Utf8NoBom);
            await ui.PumpWhileWaitingAsync(host, shell.Configuration.ReloadAsync().AsTask(), TimeSpan.FromSeconds(5));
            Assert.True(mockLspProvider.IsEnabledForDocument(doc));

            await ui.PumpWhileWaitingAsync(host, editor.RefreshInlayHintsAsync(), TimeSpan.FromSeconds(5));
            await ui.WaitUntilAsync(host, () => editor.InlayHintCount == 2, TimeSpan.FromSeconds(5));
            Assert.Equal(2, editor.InlayHintCount);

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
            InitialSidebarView = "explorer",
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            IsWorkspaceTrusted = isTrusted,
            EnableWorkspaceTrustStartupPrompt = false,
            ConfigurationDebounceDelay = TimeSpan.FromMilliseconds(20),
        });

    private static string CollectElementText(Element element)
    {
        var sb = new StringBuilder();
        CollectElementTextRecursive(element, sb);
        return sb.ToString();
    }

    private static void CollectElementTextRecursive(Element element, StringBuilder sb)
    {
        if (element is TextElement te && !string.IsNullOrEmpty(te.Content))
            sb.Append(te.Content);
        for (int i = 0; i < element.Children.Count; i++)
            CollectElementTextRecursive(element.Children[i], sb);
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
            Name = "P17DInlaySigSnippetsUiTestThread",
        };
        thread.Start();
        return tcs.Task;
    }

    public void Dispose()
    {
        try { tempRoot.Delete(true); }
        catch { }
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

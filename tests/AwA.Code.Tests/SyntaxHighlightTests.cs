using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Text;
using AwA.Arc;
using AwA.Arc.Tests;
using AwA.Code.Core.Languages;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class SyntaxHighlightTests : IDisposable
{
    private readonly DirectoryInfo workspaceDir = Directory.CreateTempSubdirectory("awacode-syntax-ws-");
    private readonly DirectoryInfo profileDir = Directory.CreateTempSubdirectory("awacode-syntax-prof-");
    private readonly IDispatcher? previousDispatcher = Reactive.CurrentThreadDispatcher;
    private readonly QueueDispatcher queue = new();

    public SyntaxHighlightTests()
    {
        Reactive.CurrentThreadDispatcher = queue;
    }

    public void Dispose()
    {
        Reactive.CurrentThreadDispatcher = previousDispatcher;
        queue.Actions.Dispose();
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

    private static CodeEditorTokenSpan FindSpanForSubstring(
        CodeEditor editor,
        int lineNumber,
        string substring,
        bool forceTokenization = true)
    {
        var line = editor.Document!.GetLineContent(lineNumber);
        var idx = line.IndexOf(substring, StringComparison.Ordinal);
        Assert.True(idx >= 0, $"Substring '{substring}' not found on line {lineNumber}: {line}");
        var spans = editor.GetLineTokenSpans(lineNumber, forceTokenization);
        Assert.NotEmpty(spans);
        foreach (var span in spans)
        {
            if (idx >= span.StartOffset && idx < span.EndOffset)
                return span;
        }
        throw new Xunit.Sdk.XunitException($"No token span covered offset {idx} ('{substring}') on line {lineNumber}.");
    }

    [Fact]
    public void LanguageRegistryResolvesRequiredLanguagesAssociationsAndFallback()
    {
        Assert.Equal("csharp", LanguageRegistry.ResolveLanguageId("Program.cs"));
        Assert.Equal("csharp", LanguageRegistry.ResolveLanguageId("script.csx"));
        Assert.Equal("typescript", LanguageRegistry.ResolveLanguageId("service.ts"));
        Assert.Equal("typescriptreact", LanguageRegistry.ResolveLanguageId("App.tsx"));
        Assert.Equal("javascript", LanguageRegistry.ResolveLanguageId("index.js"));
        Assert.Equal("javascriptreact", LanguageRegistry.ResolveLanguageId("Button.jsx"));
        Assert.Equal("python", LanguageRegistry.ResolveLanguageId("main.py"));
        Assert.Equal("json", LanguageRegistry.ResolveLanguageId("package.json"));
        Assert.Equal("jsonc", LanguageRegistry.ResolveLanguageId("settings.json"));
        Assert.Equal("jsonc", LanguageRegistry.ResolveLanguageId("tsconfig.json"));
        Assert.Equal("jsonc", LanguageRegistry.ResolveLanguageId("demo.jsonc"));
        Assert.Equal("html", LanguageRegistry.ResolveLanguageId("index.html"));
        Assert.Equal("vue", LanguageRegistry.ResolveLanguageId("App.vue"));
        Assert.Equal("css", LanguageRegistry.ResolveLanguageId("styles.css"));
        Assert.Equal("markdown", LanguageRegistry.ResolveLanguageId("README.md"));
        Assert.Equal("c", LanguageRegistry.ResolveLanguageId("main.c"));
        Assert.Equal("c", LanguageRegistry.ResolveLanguageId("header.h"));
        Assert.Equal("cpp", LanguageRegistry.ResolveLanguageId("engine.cpp"));
        Assert.Equal("cpp", LanguageRegistry.ResolveLanguageId("engine.cc"));
        Assert.Equal("cpp", LanguageRegistry.ResolveLanguageId("engine.cxx"));
        Assert.Equal("cpp", LanguageRegistry.ResolveLanguageId("engine.hpp"));
        Assert.Equal("go", LanguageRegistry.ResolveLanguageId("server.go"));
        Assert.Equal("plaintext", LanguageRegistry.ResolveLanguageId("notes.unknownext"));
        Assert.Equal("plaintext", LanguageRegistry.ResolveLanguageId("NO_EXT_FILE"));

        var associations = new Dictionary<string, string>
        {
            ["*.mycs"] = "csharp",
            ["**/config/*.cfg"] = "jsonc",
            ["CustomRules"] = "typescript",
        };
        Assert.Equal("csharp", LanguageRegistry.ResolveLanguageId("/tmp/demo.mycs", associations));
        Assert.Equal("jsonc", LanguageRegistry.ResolveLanguageId("/repo/config/app.cfg", associations));
        Assert.Equal("typescript", LanguageRegistry.ResolveLanguageId("/repo/CustomRules", associations));
    }

    [Theory]
    [InlineData("Sample.cs", "csharp", "public class Demo { // csharp note\n    int count = 42;\n    string msg = \"hello\";\n}\n", 1, "public", 1, "// csharp note", 2, "42", 3, "\"hello\"")]
    [InlineData("Sample.ts", "typescript", "export const count: number = 42; // ts note\nconst title = \"awacode\";\n", 1, "export", 1, "// ts note", 1, "42", 2, "\"awacode\"")]
    [InlineData("Sample.tsx", "typescriptreact", "export function Badge() { // tsx note\n    const limit = 128;\n    const label = \"ready\";\n    return <span>{label}</span>;\n}\n", 1, "export", 1, "// tsx note", 2, "128", 3, "\"ready\"")]
    [InlineData("Sample.js", "javascript", "function compute() { // js note\n    const n = 256;\n    return 'done';\n}\n", 1, "function", 1, "// js note", 2, "256", 3, "'done'")]
    [InlineData("Sample.jsx", "javascriptreact", "function Card() { // jsx note\n    const size = 16;\n    const text = \"card\";\n    return <div>{text}</div>;\n}\n", 1, "function", 1, "// jsx note", 2, "16", 3, "\"card\"")]
    [InlineData("Sample.py", "python", "# py note\ndef run():\n    total = 99\n    return \"ok\"\n", 2, "def", 1, "# py note", 3, "99", 4, "\"ok\"")]
    [InlineData("Sample.jsonc", "jsonc", "{\n  // jsonc note\n  \"enabled\": true,\n  \"count\": 2026,\n  \"name\": \"awacode\"\n}\n", 3, "true", 2, "// jsonc note", 4, "2026", 5, "\"awacode\"")]
    [InlineData("Sample.c", "c", "int main(void) { // c note\n    int total = 77;\n    const char* name = \"clang\";\n    return total;\n}\n", 1, "int", 1, "// c note", 2, "77", 3, "\"clang\"")]
    [InlineData("Sample.cpp", "cpp", "class Engine { // cpp note\npublic:\n    int count = 88;\n    const char* tag = \"cpp\";\n};\n", 1, "class", 1, "// cpp note", 3, "88", 4, "\"cpp\"")]
    public void RequiredCodeLanguagesProduceDistinctRealMonarchTokenColors(
        string fileName,
        string expectedLanguageId,
        string content,
        int kwLine,
        string kwToken,
        int commentLine,
        string commentToken,
        int numLine,
        string numToken,
        int strLine,
        string strToken)
    {
        var path = Path.Combine(workspaceDir.FullName, fileName);
        File.WriteAllText(path, content, new UTF8Encoding(false));

        using var host = new ArcTestHost(1200, 720);
        var wb = CreateMountedWorkbench(host, path);
        try
        {
            var editor = wb.ActiveEditor;
            Assert.NotNull(editor);
            Assert.Equal(expectedLanguageId, editor.Document!.LanguageId);
            Assert.Equal(CodeFontPreferences.DefaultFontFamilies, editor.FontFamily);

            var kw = FindSpanForSubstring(editor, kwLine, kwToken);
            var comment = FindSpanForSubstring(editor, commentLine, commentToken);
            var num = FindSpanForSubstring(editor, numLine, numToken);
            var str = FindSpanForSubstring(editor, strLine, strToken);

            Assert.False(kw.IsDefaultForeground, $"{fileName}: keyword '{kwToken}' used default foreground.");
            Assert.False(comment.IsDefaultForeground, $"{fileName}: comment '{commentToken}' used default foreground.");
            Assert.False(num.IsDefaultForeground, $"{fileName}: number '{numToken}' used default foreground.");
            Assert.False(str.IsDefaultForeground, $"{fileName}: string '{strToken}' used default foreground.");

            var distinctColors = new HashSet<Color> { kw.Foreground, comment.Foreground, num.Foreground, str.Foreground };
            Assert.Equal(4, distinctColors.Count);

            // Render actual frame and verify non-empty painted output.
            using var bitmap = host.RenderBitmap(Color.Black);
            Assert.True(ArcTestHost.CountNonColorPixels(bitmap, Color.Black) > 2000);
            Assert.Empty(host.Diagnostics);
        }
        finally
        {
            _ = wb.BeginTeardownAsync();
        }
    }

    [Fact]
    public void JsonHtmlCssAndMarkdownProduceDistinctRealTokenColors()
    {
        // 1. JSON: key, string value, number, boolean
        var jsonPath = Path.Combine(workspaceDir.FullName, "data.json");
        File.WriteAllText(jsonPath, "{\n  \"title\": \"AwA.Code\",\n  \"version\": 11,\n  \"active\": true\n}\n", new UTF8Encoding(false));

        // 2. HTML: tag, attribute name, attribute value, comment
        var htmlPath = Path.Combine(workspaceDir.FullName, "index.html");
        File.WriteAllText(htmlPath, "<!-- banner -->\n<div class=\"hero\">Hello</div>\n", new UTF8Encoding(false));

        // 3. CSS: comment, selector, property name, number/unit
        var cssPath = Path.Combine(workspaceDir.FullName, "styles.css");
        File.WriteAllText(cssPath, "/* theme */\n.panel {\n  font-size: 14px;\n  content: \"ok\";\n}\n", new UTF8Encoding(false));

        // 4. Markdown: heading, blockquote, inline code
        var mdPath = Path.Combine(workspaceDir.FullName, "README.md");
        File.WriteAllText(mdPath, "# Heading\n> quote line\nUse `dotnet test` now.\n", new UTF8Encoding(false));

        using var host = new ArcTestHost(1200, 720);
        var wb = CreateMountedWorkbench(host, jsonPath);
        try
        {
            // JSON
            var jsonEditor = wb.ActiveEditor!;
            Assert.Equal("json", jsonEditor.Document!.LanguageId);
            var jsonKey = FindSpanForSubstring(jsonEditor, 2, "\"title\"");
            var jsonVal = FindSpanForSubstring(jsonEditor, 2, "\"AwA.Code\"");
            var jsonNum = FindSpanForSubstring(jsonEditor, 3, "11");
            var jsonBool = FindSpanForSubstring(jsonEditor, 4, "true");
            Assert.Equal(4, new HashSet<Color> { jsonKey.Foreground, jsonVal.Foreground, jsonNum.Foreground, jsonBool.Foreground }.Count);

            // HTML
            ClickExplorerFile(host, wb, "index.html");
            var htmlEditor = wb.ActiveEditor!;
            Assert.Equal("html", htmlEditor.Document!.LanguageId);
            var htmlComment = FindSpanForSubstring(htmlEditor, 1, "banner");
            var htmlTag = FindSpanForSubstring(htmlEditor, 2, "div");
            var htmlAttr = FindSpanForSubstring(htmlEditor, 2, "class");
            var htmlVal = FindSpanForSubstring(htmlEditor, 2, "\"hero\"");
            Assert.Equal(4, new HashSet<Color> { htmlComment.Foreground, htmlTag.Foreground, htmlAttr.Foreground, htmlVal.Foreground }.Count);

            // CSS
            ClickExplorerFile(host, wb, "styles.css");
            var cssEditor = wb.ActiveEditor!;
            Assert.Equal("css", cssEditor.Document!.LanguageId);
            var cssComment = FindSpanForSubstring(cssEditor, 1, "theme");
            var cssTag = FindSpanForSubstring(cssEditor, 2, ".panel");
            var cssProp = FindSpanForSubstring(cssEditor, 3, "font-size:");
            var cssNum = FindSpanForSubstring(cssEditor, 3, "14px");
            var cssStr = FindSpanForSubstring(cssEditor, 4, "\"ok\"");
            Assert.True(new HashSet<Color> { cssComment.Foreground, cssTag.Foreground, cssProp.Foreground, cssNum.Foreground, cssStr.Foreground }.Count >= 4);

            // Markdown
            ClickExplorerFile(host, wb, "README.md");
            var mdEditor = wb.ActiveEditor!;
            Assert.Equal("markdown", mdEditor.Document!.LanguageId);
            var mdHeading = FindSpanForSubstring(mdEditor, 1, "# Heading");
            var mdQuote = FindSpanForSubstring(mdEditor, 2, ">");
            var mdCode = FindSpanForSubstring(mdEditor, 3, "`dotnet test`");
            Assert.Equal(3, new HashSet<Color> { mdHeading.Foreground, mdQuote.Foreground, mdCode.Foreground }.Count);

            Assert.Empty(host.Diagnostics);
        }
        finally
        {
            _ = wb.BeginTeardownAsync();
        }
    }

    [Fact]
    public void TokenizationRemainsAccurateAfterScrollingAndIncrementalBlockCommentEdits()
    {
        var sb = new StringBuilder();
        sb.AppendLine("namespace Demo;");
        sb.AppendLine("public sealed class LongFile");
        sb.AppendLine("{");
        for (int i = 1; i <= 110; i++)
        {
            sb.AppendLine($"    public int Item{i} = {i}; // line {i}");
        }
        sb.AppendLine("    public string Tail = \"end\";");
        sb.AppendLine("}");

        var path = Path.Combine(workspaceDir.FullName, "LongFile.cs");
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));

        using var host = new ArcTestHost(1200, 520);
        var wb = CreateMountedWorkbench(host, path);
        try
        {
            var editor = wb.ActiveEditor!;
            // Scroll down near line 114 (well beyond initial viewport).
            editor.RevealLineInCenter(114);
            host.AdvanceClock(120);
            DrainQueue(host);

            var tailKeywordBefore = FindSpanForSubstring(editor, 114, "public", forceTokenization: false);
            var tailStringBefore = FindSpanForSubstring(editor, 114, "\"end\"", forceTokenization: false);
            Assert.False(tailKeywordBefore.IsDefaultForeground);
            Assert.False(tailStringBefore.IsDefaultForeground);
            Assert.NotEqual(tailKeywordBefore.Foreground, tailStringBefore.Foreground);

            // Scroll back to top and insert a multi-line block comment opener `/*` on line 4.
            editor.RevealLineInCenter(4);
            editor.SetPosition(new AwA.Arc.Editor.TextPosition(4, 1));
            editor.FocusEditor();
            host.Frame();

            var line5KeywordBefore = FindSpanForSubstring(editor, 5, "public");
            var line5CommentColor = FindSpanForSubstring(editor, 5, "// line 2").Foreground;
            Assert.NotEqual(line5KeywordBefore.Foreground, line5CommentColor);

            host.TypeText("/* ");
            host.AdvanceClock(80);
            DrainQueue(host);

            var line5AfterOpenComment = FindSpanForSubstring(editor, 5, "public");
            Assert.Equal(line5CommentColor, line5AfterOpenComment.Foreground);

            // Close the block comment on line 4 and verify line 5 recovers keyword/number/comment colors.
            editor.SetPosition(new AwA.Arc.Editor.TextPosition(4, editor.Document!.GetLineMaxColumn(4)));
            host.TypeText(" */");
            host.AdvanceClock(80);
            DrainQueue(host);

            var line5AfterCloseComment = FindSpanForSubstring(editor, 5, "public");
            Assert.Equal(line5KeywordBefore.Foreground, line5AfterCloseComment.Foreground);
            Assert.Empty(host.Diagnostics);
        }
        finally
        {
            _ = wb.BeginTeardownAsync();
        }
    }

    [Fact]
    public Task FilesAssociationsSettingReclassifiesAndRetokenizesOpenDocument() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var customPath = Path.Combine(workspaceDir.FullName, "script.mycs");
            File.WriteAllText(customPath, "public int Answer = 42; // custom\n", new UTF8Encoding(false));

            using var host = new ArcTestHost(1200, 720);
            var wb = new Workbench(new WorkbenchOptions
            {
                InitialPath = customPath,
                ProfileDirectory = profileDir.FullName,
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
            });
            ui.AttachHost(host);
            host.Mount(wb);
            await ui.DrainUiAsync(host, wb);

            try
            {
                var editor = wb.ActiveEditor!;
                Assert.Equal("plaintext", editor.Document!.LanguageId);
                var plainSpan = FindSpanForSubstring(editor, 1, "public");
                Assert.True(plainSpan.IsDefaultForeground);

                // Write files.associations into user profile settings.json and reload configuration.
                Directory.CreateDirectory(profileDir.FullName);
                File.WriteAllText(
                    wb.UserSettingsFilePath,
                    """
                    {
                      "files.associations": {
                        "*.mycs": "csharp"
                      }
                    }
                    """,
                    new UTF8Encoding(false));

                await ui.PumpWhileWaitingAsync(host, wb.ReloadConfigurationAsync());
                await ui.DrainUiAsync(host, wb);

                Assert.Equal("csharp", editor.Document.LanguageId);
                var kwSpan = FindSpanForSubstring(editor, 1, "public");
                var numSpan = FindSpanForSubstring(editor, 1, "42");
                var commentSpan = FindSpanForSubstring(editor, 1, "// custom");
                Assert.False(kwSpan.IsDefaultForeground);
                Assert.Equal(3, new HashSet<Color> { kwSpan.Foreground, numSpan.Foreground, commentSpan.Foreground }.Count);
                Assert.Empty(host.Diagnostics);
            }
            finally
            {
                await ui.PumpWhileWaitingAsync(host, wb.BeginTeardownAsync());
            }
        });

    private static Task RunOnSingleUiThreadAsync(Func<UiTestContext, Task> body)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var prevDispatcher = Reactive.CurrentThreadDispatcher;
            var prevSyncContext = SynchronizationContext.Current;
            using var ui = new UiTestContext();
            Reactive.CurrentThreadDispatcher = ui;
            SynchronizationContext.SetSynchronizationContext(ui.SyncContext);
            try
            {
                ui.PumpContinuationsUntilDone(body(ui));
                completion.TrySetResult();
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(prevSyncContext);
                Reactive.CurrentThreadDispatcher = prevDispatcher;
            }
        })
        {
            IsBackground = true,
            Name = "SyntaxHighlightTests.UiThread",
        };
        thread.Start();
        return completion.Task;
    }

    private sealed class UiTestContext : IDispatcher, IDisposable
    {
        private readonly int uiThreadId = Environment.CurrentManagedThreadId;
        private readonly BlockingCollection<Action> uiQueue = new();
        private ArcTestHost? activeHost;

        public UiTestContext()
        {
            SyncContext = new UiContinuationSyncContext(uiQueue);
        }

        public SynchronizationContext SyncContext { get; }

        public bool CheckAccess() => Environment.CurrentManagedThreadId == uiThreadId;

        public void AttachHost(ArcTestHost host) => activeHost = host;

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
                // Queue completed after test finished.
            }
        }

        public async Task DrainUiAsync(ArcTestHost host, Workbench wb)
        {
            activeHost = host;
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (wb.IsBusy)
            {
                timeoutCts.Token.ThrowIfCancellationRequested();
                await YieldOnUiAsync();
            }
            await YieldOnUiAsync();
            host.Frame();
            host.AdvanceClock(80);
            await YieldOnUiAsync();
            host.Frame();
        }

        public async Task PumpWhileWaitingAsync(ArcTestHost host, Task task, TimeSpan? timeout = null)
        {
            activeHost = host;
            await task.WaitAsync(timeout ?? TimeSpan.FromSeconds(15));
            await YieldOnUiAsync();
            host.Frame();
        }

        private Task YieldOnUiAsync()
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            SyncContext.Post(static state => ((TaskCompletionSource)state!).TrySetResult(), tcs);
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

            if (bodyTask.IsFaulted)
            {
                var ex = bodyTask.Exception!.InnerExceptions.Count == 1
                    ? bodyTask.Exception.InnerExceptions[0]
                    : bodyTask.Exception;
                ExceptionDispatchInfo.Capture(ex).Throw();
            }
            if (bodyTask.IsCanceled)
                throw new TaskCanceledException(bodyTask);
        }

        public void Dispose()
        {
            activeHost = null;
            uiQueue.Dispose();
        }

        private sealed class UiContinuationSyncContext(BlockingCollection<Action> queue) : SynchronizationContext
        {
            public override void Post(SendOrPostCallback d, object? state)
            {
                try
                {
                    queue.Add(() => d(state));
                }
                catch (InvalidOperationException)
                {
                    // Queue completed after body finished.
                }
            }
        }
    }

    private void ClickExplorerFile(ArcTestHost host, Workbench wb, string fileName)
    {
        var full = Path.Combine(workspaceDir.FullName, fileName);
        var target = host.FindAll(e => e.GetAttribute("aria-label") == full || e.GetAttribute("aria-label") == fileName).LastOrDefault();
        Assert.NotNull(target);
        host.Click(target);
        Settle(host, wb);
    }

    private sealed class QueueDispatcher : IDispatcher
    {
        private readonly int owner = Environment.CurrentManagedThreadId;
        public readonly BlockingCollection<Action> Actions = new();
        public bool CheckAccess() => Environment.CurrentManagedThreadId == owner;
        public void Post(Action action) => Actions.Add(action);
    }
}

using System.Collections.Concurrent;
using System.Text;
using AwA.Arc.Tests;
using AwA.Code.Core.Editing;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class SearchProAndReplacePreviewTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-search-pro-");

    // -------------------------------------------------------------------------
    // 1. Preserve Case Pure Helper Unit Tests
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("foo", "bar", "bar")]
    [InlineData("foo", "BAR", "bar")]
    [InlineData("foo_bar", "BAZ_QUX", "baz_qux")]
    [InlineData("FOO", "bar", "BAR")]
    [InlineData("FOO", "Bar", "BAR")]
    [InlineData("FOO_BAR", "baz_qux", "BAZ_QUX")]
    [InlineData("Foo", "bar", "Bar")]
    [InlineData("FooBar", "bazQux", "BazQux")]
    [InlineData("Foo", "b", "B")]
    [InlineData("fooBar", "bazQux", "bazQux")]
    [InlineData("12345", "Bar", "Bar")]
    [InlineData("foo", "", "")]
    [InlineData("", "Bar", "Bar")]
    public void ApplyPreserveCase_TransformsReplacementAccurately(
        string originalMatch,
        string replacement,
        string expected)
    {
        Assert.Equal(expected, Workbench.ApplyPreserveCase(originalMatch, replacement));
    }

    // -------------------------------------------------------------------------
    // 2. Inline Red/Green Replace Preview + Preserve Case Toggle
    // -------------------------------------------------------------------------

    [Fact]
    public Task InlineReplacePreview_RendersRedStrikethroughAndGreenPill_WithPreserveCaseToggle() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("preview");
            var filePath = WriteFile(wsDir, "src/cases.ts", string.Join('\n',
            [
                "const a = foo;",
                "const b = FOO;",
                "const c = Foo;",
            ]) + "\n");

            using var host = new ArcTestHost(1360, 820);
            var shell = CreateWorkbench(profileDir, wsDir);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            await ui.PumpWhileWaitingAsync(host, shell.DispatchCommandAsync("workbench.action.findInFiles").AsTask());
            await ui.DrainUiAsync(host, shell);

            var searchRes = await ui.PumpWhileWaitingAsync(host, shell.SearchWorkspaceAsync("foo", matchCase: false));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(3, searchRes.TotalMatchCount);

            // Crisp summary count format: "N 个结果，位于 M 个文件中".
            var summaryEl = Assert.Single(host.FindAllBySlot("search-summary"));
            Assert.Contains("3 个结果，位于 1 个文件中", CollectText(summaryEl));

            // Replace collapsed -> no inline replace preview yet.
            Assert.Empty(host.FindAllBySlot("search-match-preview"));

            // Expand replace with empty replacement text -> still no preview until non-empty!
            host.Click(Assert.Single(host.FindAllBySlot("search-toggle-replace")));
            await ui.DrainUiAsync(host, shell);
            Assert.Single(host.FindAllBySlot("search-replace-input"));
            var preserveCaseBtn = Assert.Single(host.FindAllBySlot("search-toggle-preserve-case"));
            Assert.Equal("false", preserveCaseBtn.GetAttribute("aria-pressed"));
            Assert.Empty(host.FindAllBySlot("search-match-preview"));

            // Set non-empty replace text -> red/green inline replace preview renders on all 3 rows!
            shell.SetWorkspaceReplaceText("bar");
            await ui.DrainUiAsync(host, shell);

            var previewsWithoutPreserve = host.FindAllBySlot("search-match-preview");
            Assert.Equal(3, previewsWithoutPreserve.Count);
            Assert.All(previewsWithoutPreserve, p => Assert.Equal("bar", p.GetAttribute("data-replacement")));

            var oldTokens = host.FindAllBySlot("search-match-preview-old");
            var newTokens = host.FindAllBySlot("search-match-preview-new");
            Assert.Equal(3, oldTokens.Count);
            Assert.Equal(3, newTokens.Count);
            Assert.Contains("line-through", oldTokens[0].GetAttribute("style") ?? string.Empty);
            Assert.Contains("rgba(248,81,73,0.25)", oldTokens[0].GetAttribute("style") ?? string.Empty);
            Assert.Contains("rgba(46,160,67,0.28)", newTokens[0].GetAttribute("style") ?? string.Empty);
            Assert.Contains("#89d185", newTokens[0].GetAttribute("style") ?? string.Empty);

            // Enable Preserve Case (AB) -> previews adapt to "bar", "BAR", "Bar"!
            host.Click(Assert.Single(host.FindAllBySlot("search-toggle-preserve-case")));
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.WorkspaceSearchPreserveCase);
            Assert.Equal("true", Assert.Single(host.FindAllBySlot("search-toggle-preserve-case")).GetAttribute("aria-pressed"));

            var previewsWithPreserve = host.FindAllBySlot("search-match-preview");
            Assert.Equal(3, previewsWithPreserve.Count);
            Assert.Equal("bar", previewsWithPreserve[0].GetAttribute("data-replacement"));
            Assert.Equal("BAR", previewsWithPreserve[1].GetAttribute("data-replacement"));
            Assert.Equal("Bar", previewsWithPreserve[2].GetAttribute("data-replacement"));

            var preservedNewTokens = host.FindAllBySlot("search-match-preview-new");
            Assert.Equal("bar", CollectText(preservedNewTokens[0]));
            Assert.Equal("BAR", CollectText(preservedNewTokens[1]));
            Assert.Equal("Bar", CollectText(preservedNewTokens[2]));

            Assert.Empty(host.Diagnostics);
            shell.DetachSearchAndQuickOpenOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 3. Single-Match Replace & Per-File Replace with Preserve Case
    // -------------------------------------------------------------------------

    [Fact]
    public Task SingleMatchReplace_AndPerFileReplace_RespectPreserveCase_AndLeaveOtherMatchesIntact() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("granular-replace");
            const string originalAlpha = "const a = foo;\nconst b = FOO;\nconst c = Foo;\n";
            const string originalBeta = "export const x = FOO;\nexport const y = Foo;\n";
            var fileAlpha = WriteFile(wsDir, "alpha.ts", originalAlpha);
            var fileBeta = WriteFile(wsDir, "beta.ts", originalBeta);

            using var host = new ArcTestHost(1360, 820);
            var shell = CreateWorkbench(profileDir, wsDir);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var uriAlpha = CanonicalUri(fileAlpha);
            var uriBeta = CanonicalUri(fileBeta);
            var sessionAlpha = await ui.PumpWhileWaitingAsync(host, shell.OpenDocumentLeaseCoreAsync(uriAlpha, CancellationToken.None));
            shell.ShowSessionInGroupCore(sessionAlpha, shell.GetPrimaryEditorGroupForLspTest());
            await ui.DrainUiAsync(host, shell);

            await ui.PumpWhileWaitingAsync(host, shell.DispatchCommandAsync("workbench.action.findInFiles").AsTask());
            await ui.DrainUiAsync(host, shell);

            var searchRes = await ui.PumpWhileWaitingAsync(host, shell.SearchWorkspaceAsync("foo", matchCase: false));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(5, searchRes.TotalMatchCount);

            // Expand replace, set replacement text "bar", and enable Preserve Case (AB).
            host.Click(Assert.Single(host.FindAllBySlot("search-toggle-replace")));
            await ui.DrainUiAsync(host, shell);
            shell.SetWorkspaceReplaceText("bar");
            host.Click(Assert.Single(host.FindAllBySlot("search-toggle-preserve-case")));
            await ui.DrainUiAsync(host, shell);

            // Replace ONLY the 2nd match in alpha.ts ("FOO") via inline single-match replace button!
            var alphaFileRes = Assert.Single(searchRes.Files, static f => f.RelativePath == "alpha.ts");
            var secondMatchId = alphaFileRes.Matches[1].MatchId;
            var targetMatchReplaceBtn = Assert.Single(
                host.FindAllBySlot("search-match-replace"),
                el => string.Equals(el.GetAttribute("data-match-id"), secondMatchId, StringComparison.Ordinal));

            host.Click(targetMatchReplaceBtn);
            await ui.WaitUntilAsync(host, () =>
                string.Equals(sessionAlpha.Buffer.GetText(), "const a = foo;\nconst b = BAR;\nconst c = Foo;\n", StringComparison.Ordinal) &&
                shell.LatestWorkspaceSearchResult is { TotalMatchCount: 4 });
            await ui.DrainUiAsync(host, shell);

            // Only the targeted match changed ("FOO" -> "BAR"); all other matches & disk untouched!
            Assert.Equal("const a = foo;\nconst b = BAR;\nconst c = Foo;\n", sessionAlpha.Buffer.GetText());
            Assert.Equal(originalAlpha, await File.ReadAllTextAsync(fileAlpha));
            Assert.Null(shell.FindOpenSessionByUriCore(uriBeta));
            Assert.Equal(originalBeta, await File.ReadAllTextAsync(fileBeta));

            // Replace ALL matches in beta.ts via inline per-file replace button!
            var betaFileReplaceBtn = Assert.Single(
                host.FindAllBySlot("search-file-replace"),
                el => string.Equals(el.GetAttribute("data-path"), "beta.ts", StringComparison.Ordinal));

            host.Click(betaFileReplaceBtn);
            await ui.WaitUntilAsync(host, () =>
                shell.FindOpenSessionByUriCore(uriBeta) is { } sb &&
                string.Equals(sb.Buffer.GetText(), "export const x = BAR;\nexport const y = Bar;\n", StringComparison.Ordinal) &&
                shell.LatestWorkspaceSearchResult is { TotalMatchCount: 2 });
            await ui.DrainUiAsync(host, shell);

            // beta.ts matches replaced with Preserve Case ("FOO" -> "BAR", "Foo" -> "Bar") without silent disk write;
            // alpha.ts remaining 2 matches ("foo", "Foo") untouched!
            var sessionBeta = shell.FindOpenSessionByUriCore(uriBeta);
            Assert.NotNull(sessionBeta);
            Assert.Equal("export const x = BAR;\nexport const y = Bar;\n", sessionBeta!.Buffer.GetText());
            Assert.True(sessionBeta.Document.Dirty);
            Assert.Equal(originalBeta, await File.ReadAllTextAsync(fileBeta));
            Assert.Equal("const a = foo;\nconst b = BAR;\nconst c = Foo;\n", sessionAlpha.Buffer.GetText());

            // Replace All on remaining 2 matches in alpha.ts also preserves case ("foo" -> "bar", "Foo" -> "Bar")!
            var replaceAllRes = await ui.PumpWhileWaitingAsync(host, shell.ReplaceAllWorkspaceMatchesAsync("bar"));
            await ui.DrainUiAsync(host, shell);
            Assert.True(replaceAllRes.Applied, replaceAllRes.Message);
            Assert.Equal("const a = bar;\nconst b = BAR;\nconst c = Bar;\n", sessionAlpha.Buffer.GetText());

            Assert.Empty(host.Diagnostics);
            shell.DetachSearchAndQuickOpenOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 4. Match Dismiss & File Dismiss Without Touching Disk
    // -------------------------------------------------------------------------

    [Fact]
    public Task MatchDismiss_AndFileDismiss_PruneResultsWithoutModifyingDisk() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("dismiss");
            const string content1 = "const token = 1;\nconst token = 2;\n";
            const string content2 = "const token = 3;\nconst token = 4;\n";
            var file1 = WriteFile(wsDir, "file1.ts", content1);
            var file2 = WriteFile(wsDir, "file2.ts", content2);

            using var host = new ArcTestHost(1360, 820);
            var shell = CreateWorkbench(profileDir, wsDir);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            await ui.PumpWhileWaitingAsync(host, shell.DispatchCommandAsync("workbench.action.findInFiles").AsTask());
            await ui.DrainUiAsync(host, shell);

            var searchRes = await ui.PumpWhileWaitingAsync(host, shell.SearchWorkspaceAsync("token"));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(4, searchRes.TotalMatchCount);
            Assert.Equal(2, host.FindAllBySlot("search-file-group").Count);
            Assert.Equal(4, host.FindAllBySlot("search-match-item").Count);

            // Dismiss a single match in file1.ts.
            var file1Res = Assert.Single(searchRes.Files, static f => f.RelativePath == "file1.ts");
            var firstMatchDismiss = Assert.Single(
                host.FindAllBySlot("search-match-dismiss"),
                el => string.Equals(el.GetAttribute("data-match-id"), file1Res.Matches[0].MatchId, StringComparison.Ordinal));
            host.Click(firstMatchDismiss);
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(2, host.FindAllBySlot("search-file-group").Count);
            Assert.Equal(3, host.FindAllBySlot("search-match-item").Count);
            Assert.Single(shell.ExcludedWorkspaceSearchMatchIds);

            // Dismiss entire file2.ts via search-file-dismiss!
            var file2Dismiss = Assert.Single(
                host.FindAllBySlot("search-file-dismiss"),
                el => string.Equals(el.GetAttribute("data-path"), "file2.ts", StringComparison.Ordinal));
            host.Click(file2Dismiss);
            await ui.DrainUiAsync(host, shell);

            var remainingFileGroup = Assert.Single(host.FindAllBySlot("search-file-group"));
            Assert.Equal("file1.ts", remainingFileGroup.GetAttribute("data-path"));
            Assert.Single(host.FindAllBySlot("search-match-item"));
            Assert.Equal(3, shell.ExcludedWorkspaceSearchMatchIds.Count);
            Assert.Contains("1 个结果，位于 1 个文件中", CollectText(Assert.Single(host.FindAllBySlot("search-summary"))));

            // Neither file on disk was modified!
            Assert.Equal(content1, await File.ReadAllTextAsync(file1));
            Assert.Equal(content2, await File.ReadAllTextAsync(file2));

            // Restore excluded brings back all 4 matches across 2 files cleanly.
            host.Click(Assert.Single(host.FindAllBySlot("search-restore-excluded")));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(2, host.FindAllBySlot("search-file-group").Count);
            Assert.Equal(4, host.FindAllBySlot("search-match-item").Count);
            Assert.Empty(shell.ExcludedWorkspaceSearchMatchIds);

            Assert.Empty(host.Diagnostics);
            shell.DetachSearchAndQuickOpenOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 5. Open Editors Toggle, Collapse/Expand All, & Clear Results
    // -------------------------------------------------------------------------

    [Fact]
    public Task OpenEditorsToggle_CollapseAll_AndClearResults_WorkCleanly() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("toolbar");
            var openFile = WriteFile(wsDir, "openOne.ts", "const needle = 'open';\n");
            WriteFile(wsDir, "closedTwo.ts", "const needle = 'closed';\n");

            using var host = new ArcTestHost(1360, 820);
            var shell = CreateWorkbench(profileDir, wsDir);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            // Open only openOne.ts; keep closedTwo.ts closed.
            var sessionOpen = await ui.PumpWhileWaitingAsync(host, shell.OpenDocumentLeaseCoreAsync(CanonicalUri(openFile), CancellationToken.None));
            shell.ShowSessionInGroupCore(sessionOpen, shell.GetPrimaryEditorGroupForLspTest());
            await ui.DrainUiAsync(host, shell);

            await ui.PumpWhileWaitingAsync(host, shell.DispatchCommandAsync("workbench.action.findInFiles").AsTask());
            await ui.DrainUiAsync(host, shell);

            var allRes = await ui.PumpWhileWaitingAsync(host, shell.SearchWorkspaceAsync("needle"));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(2, allRes.MatchedFileCount);
            Assert.Equal(2, host.FindAllBySlot("search-file-group").Count);

            // Toggle "仅在打开的编辑器中搜索" ON -> strictly openOne.ts!
            var openEditorsBtn = Assert.Single(host.FindAllBySlot("search-toggle-open-editors"));
            Assert.Equal("false", openEditorsBtn.GetAttribute("aria-pressed"));
            host.Click(openEditorsBtn);
            await ui.WaitUntilAsync(host, () =>
                shell.WorkspaceSearchOnlyOpenEditors &&
                !shell.IsWorkspaceSearching &&
                shell.LatestWorkspaceSearchResult is { MatchedFileCount: 1 });
            await ui.DrainUiAsync(host, shell);

            Assert.Equal("true", Assert.Single(host.FindAllBySlot("search-toggle-open-editors")).GetAttribute("aria-pressed"));
            var onlyGroup = Assert.Single(host.FindAllBySlot("search-file-group"));
            Assert.Equal("openOne.ts", onlyGroup.GetAttribute("data-path"));
            Assert.Contains("1 个结果，位于 1 个文件中", CollectText(Assert.Single(host.FindAllBySlot("search-summary"))));

            // Toggle OFF -> returns to both open and closed files!
            host.Click(Assert.Single(host.FindAllBySlot("search-toggle-open-editors")));
            await ui.WaitUntilAsync(host, () =>
                !shell.WorkspaceSearchOnlyOpenEditors &&
                !shell.IsWorkspaceSearching &&
                shell.LatestWorkspaceSearchResult is { MatchedFileCount: 2 });
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(2, host.FindAllBySlot("search-file-group").Count);
            Assert.Equal(2, host.FindAllBySlot("search-match-item").Count);

            // Collapse All via search-action-collapse-all -> match rows hide; click again -> expand all!
            var collapseBtn = Assert.Single(host.FindAllBySlot("search-action-collapse-all"));
            Assert.Equal("false", collapseBtn.GetAttribute("data-collapsed"));
            host.Click(collapseBtn);
            await ui.DrainUiAsync(host, shell);
            Assert.Empty(host.FindAllBySlot("search-match-item"));
            Assert.Equal("true", Assert.Single(host.FindAllBySlot("search-action-collapse-all")).GetAttribute("data-collapsed"));

            host.Click(Assert.Single(host.FindAllBySlot("search-action-collapse-all")));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(2, host.FindAllBySlot("search-match-item").Count);
            Assert.Equal("false", Assert.Single(host.FindAllBySlot("search-action-collapse-all")).GetAttribute("data-collapsed"));

            // Clear Results via search-action-clear!
            host.Click(Assert.Single(host.FindAllBySlot("search-action-clear")));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(string.Empty, shell.WorkspaceSearchPattern);
            Assert.Null(shell.LatestWorkspaceSearchResult);
            Assert.Empty(host.FindAllBySlot("search-file-group"));
            Assert.Single(host.FindAllBySlot("search-empty-hint"));

            Assert.Empty(host.Diagnostics);
            shell.DetachSearchAndQuickOpenOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 6. Search & Replace Input History (↑ / ↓, capped at 20)
    // -------------------------------------------------------------------------

    [Fact]
    public Task SearchAndReplaceHistory_CyclesWithUpAndDownArrows_AndCapsAt20Entries() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("history");
            WriteFile(wsDir, "sample.ts", "const q21 = 1;\nconst q22 = 2;\n");

            using var host = new ArcTestHost(1360, 820);
            var shell = CreateWorkbench(profileDir, wsDir);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            await ui.PumpWhileWaitingAsync(host, shell.DispatchCommandAsync("workbench.action.findInFiles").AsTask());
            await ui.DrainUiAsync(host, shell);

            // Record 22 distinct search queries -> capped at last 20 ("q3".."q22").
            for (int i = 1; i <= 22; i++)
                shell.RecordWorkspaceSearchQueryHistoryOnUi($"q{i}");

            Assert.Equal(20, shell.WorkspaceSearchQueryHistory.Count);
            Assert.Equal("q3", shell.WorkspaceSearchQueryHistory[0]);
            Assert.Equal("q22", shell.WorkspaceSearchQueryHistory[^1]);

            // Start from draft "typedDraft", cycle ArrowUp -> q22 -> q21, then ArrowDown -> q22 -> "typedDraft".
            shell.UpdateWorkspaceSearchPatternFromUi("typedDraft");
            await ui.DrainUiAsync(host, shell);

            var queryInput = Assert.Single(host.FindAllBySlot("search-query-input"));
            host.KeyDown(queryInput, PhysicalKey.ArrowUp);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("q22", shell.WorkspaceSearchPattern);

            host.KeyDown(queryInput, PhysicalKey.ArrowUp);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("q21", shell.WorkspaceSearchPattern);

            host.KeyDown(queryInput, PhysicalKey.ArrowDown);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("q22", shell.WorkspaceSearchPattern);

            host.KeyDown(queryInput, PhysicalKey.ArrowDown);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("typedDraft", shell.WorkspaceSearchPattern);

            // Replace history with ↑/↓ inside replace input!
            host.Click(Assert.Single(host.FindAllBySlot("search-toggle-replace")));
            await ui.DrainUiAsync(host, shell);
            shell.RecordWorkspaceSearchReplaceHistoryOnUi("repOne");
            shell.RecordWorkspaceSearchReplaceHistoryOnUi("repTwo");
            shell.SetWorkspaceReplaceText("repDraft");
            await ui.DrainUiAsync(host, shell);

            var replaceInput = Assert.Single(host.FindAllBySlot("search-replace-input"));
            host.KeyDown(replaceInput, PhysicalKey.ArrowUp);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("repTwo", shell.WorkspaceReplaceText);

            host.KeyDown(replaceInput, PhysicalKey.ArrowUp);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("repOne", shell.WorkspaceReplaceText);

            host.KeyDown(replaceInput, PhysicalKey.ArrowDown);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("repTwo", shell.WorkspaceReplaceText);

            host.KeyDown(replaceInput, PhysicalKey.ArrowDown);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("repDraft", shell.WorkspaceReplaceText);

            Assert.Empty(host.Diagnostics);
            shell.DetachSearchAndQuickOpenOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // Helpers & Single-UI-Thread Harness
    // -------------------------------------------------------------------------

    private (string ProfileDir, string WorkspaceDir) CreateWorkspace(string tag)
    {
        var profileDir = Path.Combine(tempRoot.FullName, $"{tag}-profile");
        var wsDir = Path.Combine(tempRoot.FullName, $"{tag}-ws");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsDir);
        return (profileDir, wsDir);
    }

    private static string WriteFile(string root, string relativePath, string content)
    {
        var full = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        var parent = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);
        File.WriteAllText(full, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return full;
    }

    private static Uri CanonicalUri(string path) =>
        WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(Path.GetFullPath(path)));

    private static Workbench CreateWorkbench(string profileDir, string wsDir) =>
        new(new WorkbenchOptions
        {
            DisplayLocaleOverride = "zh-CN",
            InitialPath = wsDir,
            ProfileDirectory = profileDir,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            IsWorkspaceTrusted = true,
        });

    private static string CollectText(Element root)
    {
        var sb = new StringBuilder();
        Walk(root, sb);
        return sb.ToString();

        static void Walk(Element el, StringBuilder acc)
        {
            if (el is TextElement te && !string.IsNullOrEmpty(te.Content))
                acc.Append(te.Content);
            foreach (var child in el.Children)
                Walk(child, acc);
        }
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
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "AwA.Code.SearchPro.UI",
        };
        thread.Start();
        return tcs.Task;
    }

    private sealed class UiTestContext : IDispatcher, IDisposable
    {
        private readonly int uiThreadId = Environment.CurrentManagedThreadId;
        private readonly BlockingCollection<Action> uiQueue = [];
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
            while ((shell.IsBusy || shell.IsWorkspaceSearching) && Environment.TickCount64 < deadline)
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

        public async Task<T> PumpWhileWaitingAsync<T>(ArcTestHost host, Task<T> task, TimeSpan? timeout = null)
        {
            activeHost = host;
            var result = await task.WaitAsync(timeout ?? TimeSpan.FromSeconds(10));
            await YieldOnUiAsync();
            host.Frame();
            return result;
        }

        public async Task PumpWhileWaitingAsync(ArcTestHost host, Task task, TimeSpan? timeout = null)
        {
            activeHost = host;
            await task.WaitAsync(timeout ?? TimeSpan.FromSeconds(10));
            await YieldOnUiAsync();
            host.Frame();
        }

        public async Task WaitUntilAsync(ArcTestHost host, Func<bool> condition, TimeSpan? timeout = null)
        {
            activeHost = host;
            var deadline = Environment.TickCount64 + (long)(timeout ?? TimeSpan.FromSeconds(8)).TotalMilliseconds;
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

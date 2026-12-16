using System.Collections.Concurrent;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Editing;
using AwA.Code.Core.LanguageServices;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class ProblemsProPanelTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-problems-pro-");

    private (string WorkspaceDir, string AlphaPath, string BetaPath, string SubPath) CreateWorkspaceFixture(string name)
    {
        var wsDir = Path.Combine(tempRoot.FullName, name);
        var srcDir = Path.Combine(wsDir, "src");
        Directory.CreateDirectory(srcDir);

        var alphaPath = Path.Combine(wsDir, "Alpha.cs");
        var betaPath = Path.Combine(wsDir, "Beta.ts");
        var subPath = Path.Combine(srcDir, "Helper.py");

        File.WriteAllText(
            alphaPath,
            "namespace Demo;\npublic class Alpha\n{\n    public int Value = unknownSymbol;\n    public int Unused = 42;\n}\n");
        File.WriteAllText(
            betaPath,
            "const first: number = 1;\nconst broken: number = 'oops';\nfunction helper(arg: string) {\n    return arg;\n}\n");
        File.WriteAllText(
            subPath,
            "def greet(name):\n    unused = 1\n    return missing_var\n");

        return (wsDir, alphaPath, betaPath, subPath);
    }

    private static Uri CanonicalUri(string path) =>
        WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(Path.GetFullPath(path)));

    private static WorkspaceDiagnosticEntry Diag(
        int startLine,
        int startCol,
        int endLine,
        int endCol,
        WorkspaceDiagnosticSeverity severity,
        string message,
        string? source = null,
        string? code = null) =>
        new(startLine, startCol, endLine, endCol, severity, message, source, code);

    [Fact]
    public Task SeverityFilterPills_ShowLiveCountsAndToggleErrorsWarningsInfoAndHints() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (_, alphaPath, betaPath, subPath) = CreateWorkspaceFixture("sev-pills");
            using var host = new ArcTestHost(1360, 814);
            var shell = new Workbench(WorkbenchOptions.ForBareWorkbench(alphaPath, null) with { DisplayLocaleOverride = "zh-CN" });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            shell.DiagnosticStore.Publish("csharp-ls", 1, CanonicalUri(alphaPath), 1,
            [
                Diag(4, 24, 4, 37, WorkspaceDiagnosticSeverity.Error, "Unknown symbol error", "CS", "CS0103"),
                Diag(5, 16, 5, 22, WorkspaceDiagnosticSeverity.Warning, "Unused field warning", "CS", "CS0169"),
            ]);
            shell.DiagnosticStore.Publish("typescript", 1, CanonicalUri(betaPath), 1,
            [
                Diag(2, 7, 2, 13, WorkspaceDiagnosticSeverity.Error, "Type mismatch", "ts", "2322"),
                Diag(3, 1, 3, 9, WorkspaceDiagnosticSeverity.Hint, "Consider simplifying function", "ts", "80001"),
            ]);
            shell.DiagnosticStore.Publish("pyright", 1, CanonicalUri(subPath), 1,
            [
                Diag(2, 5, 2, 11, WorkspaceDiagnosticSeverity.Information, "Variable is unused", "Pyright", "info1"),
            ]);

            shell.OpenProblemsPanel();
            await ui.DrainUiAsync(host, shell);

            var errorsPill = Assert.Single(host.FindAllBySlot("problems-filter-errors"));
            var warningsPill = Assert.Single(host.FindAllBySlot("problems-filter-warnings"));
            var infoPill = Assert.Single(host.FindAllBySlot("problems-filter-info"));

            Assert.Equal("true", errorsPill.GetAttribute("data-active"));
            Assert.Equal("true", warningsPill.GetAttribute("data-active"));
            Assert.Equal("true", infoPill.GetAttribute("data-active"));
            Assert.Contains("错误 2", CollectText(errorsPill), StringComparison.Ordinal);
            Assert.Contains("警告 1", CollectText(warningsPill), StringComparison.Ordinal);
            Assert.Contains("信息 2", CollectText(infoPill), StringComparison.Ordinal);
            Assert.Equal(5, host.FindAllBySlot("problem-row").Count);

            // Toggle errors off -> 3 rows remain, pill keeps live unfiltered count "错误 2".
            host.Click(errorsPill);
            await ui.DrainUiAsync(host, shell);
            errorsPill = Assert.Single(host.FindAllBySlot("problems-filter-errors"));
            Assert.Equal("false", errorsPill.GetAttribute("data-active"));
            Assert.Contains("错误 2", CollectText(errorsPill), StringComparison.Ordinal);
            Assert.Equal(3, host.FindAllBySlot("problem-row").Count);
            Assert.DoesNotContain(host.FindAllBySlot("problem-row"), r => r.GetAttribute("data-severity") == "error");

            // Toggle info off -> hides BOTH Information and Hint -> only 1 warning row remains.
            host.Click(Assert.Single(host.FindAllBySlot("problems-filter-info")));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("false", Assert.Single(host.FindAllBySlot("problems-filter-info")).GetAttribute("data-active"));
            var onlyWarning = Assert.Single(host.FindAllBySlot("problem-row"));
            Assert.Equal("warning", onlyWarning.GetAttribute("data-severity"));

            // Toggle warnings off -> filtered empty state shown; toggle all back on -> all 5 rows return.
            host.Click(Assert.Single(host.FindAllBySlot("problems-filter-warnings")));
            await ui.DrainUiAsync(host, shell);
            Assert.Empty(host.FindAllBySlot("problem-row"));
            Assert.Single(host.FindAllBySlot("problems-empty-filtered"));

            host.Click(Assert.Single(host.FindAllBySlot("problems-filter-errors")));
            host.Click(Assert.Single(host.FindAllBySlot("problems-filter-warnings")));
            host.Click(Assert.Single(host.FindAllBySlot("problems-filter-info")));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(5, host.FindAllBySlot("problem-row").Count);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task ViewModeToggleAndCollapseAll_SwitchesBetweenGroupedTreeAndFlatListWithInlineFileLineCol() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (_, alphaPath, betaPath, subPath) = CreateWorkspaceFixture("view-mode");
            using var host = new ArcTestHost(1360, 814);
            var shell = new Workbench(WorkbenchOptions.ForBareWorkbench(alphaPath, null) with { DisplayLocaleOverride = "zh-CN" });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            shell.DiagnosticStore.Publish("csharp-ls", 1, CanonicalUri(alphaPath), 1,
            [
                Diag(4, 24, 4, 37, WorkspaceDiagnosticSeverity.Error, "Alpha error", "CS", "CS0103"),
                Diag(5, 16, 5, 22, WorkspaceDiagnosticSeverity.Warning, "Alpha warning", "CS", "CS0169"),
            ]);
            shell.DiagnosticStore.Publish("typescript", 1, CanonicalUri(betaPath), 1,
            [
                Diag(2, 7, 2, 13, WorkspaceDiagnosticSeverity.Error, "Beta type error", "ts", "2322"),
            ]);
            shell.DiagnosticStore.Publish("pyright", 1, CanonicalUri(subPath), 1,
            [
                Diag(3, 12, 3, 23, WorkspaceDiagnosticSeverity.Error, "Missing variable", "Pyright", "reportUndefinedVariable"),
            ]);

            shell.OpenProblemsPanel();
            await ui.DrainUiAsync(host, shell);

            // 1. Default grouped tree mode shows 3 file headers + 4 diagnostic rows + collapse-all button.
            Assert.False(shell.IsProblemsFlatView);
            Assert.Equal(3, host.FindAllBySlot("problem-file-group").Count);
            Assert.Equal(4, host.FindAllBySlot("problem-row").Count);

            var collapseAllBtn = Assert.Single(host.FindAllBySlot("problems-toggle-collapse-all"));
            Assert.Equal("false", collapseAllBtn.GetAttribute("data-collapsed-all"));

            // Collapse all file groups -> 0 diagnostic rows visible, 3 collapsed headers remain.
            host.Click(collapseAllBtn);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("true", Assert.Single(host.FindAllBySlot("problems-toggle-collapse-all")).GetAttribute("data-collapsed-all"));
            Assert.Equal(3, host.FindAllBySlot("problem-file-group").Count);
            Assert.Empty(host.FindAllBySlot("problem-row"));

            // Expand all file groups -> all 4 diagnostic rows reappear.
            host.Click(Assert.Single(host.FindAllBySlot("problems-toggle-collapse-all")));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("false", Assert.Single(host.FindAllBySlot("problems-toggle-collapse-all")).GetAttribute("data-collapsed-all"));
            Assert.Equal(4, host.FindAllBySlot("problem-row").Count);

            // 2. Toggle flat list view -> hides file group headers & collapse-all button, renders inline file:line:col.
            var viewModeBtn = Assert.Single(host.FindAllBySlot("problems-toggle-view-mode"));
            Assert.Equal("tree", viewModeBtn.GetAttribute("data-view-mode"));
            host.Click(viewModeBtn);
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.IsProblemsFlatView);
            Assert.Equal("flat", Assert.Single(host.FindAllBySlot("problems-toggle-view-mode")).GetAttribute("data-view-mode"));
            Assert.Empty(host.FindAllBySlot("problem-file-group"));
            Assert.Empty(host.FindAllBySlot("problems-toggle-collapse-all"));

            var flatRows = host.FindAllBySlot("problem-row");
            Assert.Equal(4, flatRows.Count);
            var flatText = string.Join("\n", flatRows.Select(CollectText));
            Assert.Contains("Alpha.cs:4:24", flatText, StringComparison.Ordinal);
            Assert.Contains("Beta.ts:2:7", flatText, StringComparison.Ordinal);
            Assert.Contains("src/Helper.py:3:12", flatText, StringComparison.Ordinal);

            // 3. Toggle back to grouped mode -> file group headers return cleanly.
            host.Click(Assert.Single(host.FindAllBySlot("problems-toggle-view-mode")));
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.IsProblemsFlatView);
            Assert.Equal(3, host.FindAllBySlot("problem-file-group").Count);
            Assert.Single(host.FindAllBySlot("problems-toggle-collapse-all"));

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task ActiveFileOnlyToggle_FollowsActiveEditorTabSwitchLive() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (_, alphaPath, betaPath, _) = CreateWorkspaceFixture("active-file");
            using var host = new ArcTestHost(1360, 814);
            var shell = new Workbench(WorkbenchOptions.ForBareWorkbench(alphaPath, null) with { DisplayLocaleOverride = "zh-CN" });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var alphaUri = CanonicalUri(alphaPath);
            var betaUri = CanonicalUri(betaPath);

            shell.DiagnosticStore.Publish("csharp-ls", 1, alphaUri, 1,
            [
                Diag(4, 24, 4, 37, WorkspaceDiagnosticSeverity.Error, "Alpha error 1", "CS", "CS0103"),
                Diag(5, 16, 5, 22, WorkspaceDiagnosticSeverity.Warning, "Alpha warn 2", "CS", "CS0169"),
            ]);
            shell.DiagnosticStore.Publish("typescript", 1, betaUri, 1,
            [
                Diag(2, 7, 2, 13, WorkspaceDiagnosticSeverity.Error, "Beta error only", "ts", "2322"),
            ]);

            shell.OpenProblemsPanel();
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(3, host.FindAllBySlot("problem-row").Count);

            // Enable "仅活动文件" while Alpha.cs is active -> shows only Alpha.cs's 2 diagnostics.
            var activeFileBtn = Assert.Single(host.FindAllBySlot("problems-toggle-active-file"));
            Assert.Equal("false", activeFileBtn.GetAttribute("data-active"));
            host.Click(activeFileBtn);
            await ui.DrainUiAsync(host, shell);

            Assert.Equal("true", Assert.Single(host.FindAllBySlot("problems-toggle-active-file")).GetAttribute("data-active"));
            var alphaRows = host.FindAllBySlot("problem-row");
            Assert.Equal(2, alphaRows.Count);
            var alphaKey = WorkspaceDiagnosticStore.NormalizeUriKey(alphaUri);
            Assert.All(alphaRows, r => Assert.Equal(alphaKey, r.GetAttribute("data-uri-key")));

            // Open & switch active tab to Beta.ts -> Problems panel dynamically updates to show only Beta.ts!
            var betaDiag = shell.DiagnosticStore.GetSnapshot().FlatItems.Single(i => i.Code == "2322");
            Assert.True(await ui.PumpWhileWaitingAsync(host, shell.NavigateToProblemAsync(betaDiag)));
            await ui.DrainUiAsync(host, shell);

            Assert.Equal("Beta.ts", shell.ActiveDocument!.Name);
            var betaRow = Assert.Single(host.FindAllBySlot("problem-row"));
            Assert.Equal(WorkspaceDiagnosticStore.NormalizeUriKey(betaUri), betaRow.GetAttribute("data-uri-key"));
            Assert.Contains("Beta error only", CollectText(betaRow), StringComparison.Ordinal);

            // Disable "仅活动文件" -> all 3 diagnostics across Alpha.cs and Beta.ts reappear.
            host.Click(Assert.Single(host.FindAllBySlot("problems-toggle-active-file")));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(3, host.FindAllBySlot("problem-row").Count);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task InlineQuickFixAndCopyButtons_NavigateAndCopyFormattedDiagnosticMessage() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (_, alphaPath, betaPath, _) = CreateWorkspaceFixture("inline-actions");
            using var host = new ArcTestHost(1360, 814);
            var shell = new Workbench(WorkbenchOptions.ForBareWorkbench(alphaPath, null) with { DisplayLocaleOverride = "zh-CN" });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var betaUri = CanonicalUri(betaPath);
            var betaKey = WorkspaceDiagnosticStore.NormalizeUriKey(betaUri);

            shell.DiagnosticStore.Publish("typescript", 1, betaUri, 1,
            [
                Diag(2, 7, 2, 13, WorkspaceDiagnosticSeverity.Error, "Type 'string' is not assignable to type 'number'", "ts", "2322"),
            ]);

            shell.OpenProblemsPanel();
            await ui.DrainUiAsync(host, shell);

            // 1. Click inline Copy button -> copies formatted "[Severity] file(line,col): message [source(code)]".
            var copyBtn = Assert.Single(host.FindAllBySlot("problem-row-copy"));
            Assert.Equal(betaKey, copyBtn.GetAttribute("data-uri-key"));
            host.Click(copyBtn);
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(
                "[Error] Beta.ts(2,7): Type 'string' is not assignable to type 'number' [ts(2322)]",
                shell.LastCopiedClipboardText);
            // Copy button alone should NOT have navigated away from Alpha.cs.
            Assert.Equal("Alpha.cs", shell.ActiveDocument!.Name);

            // 2. Click inline Quick Fix lightbulb button -> opens Beta.ts and places selection on exact diagnostic range.
            var quickFixBtn = Assert.Single(host.FindAllBySlot("problem-row-quickfix"));
            host.Click(quickFixBtn);
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument?.Name == "Beta.ts");
            await ui.DrainUiAsync(host, shell);

            Assert.Equal("Beta.ts", shell.ActiveDocument!.Name);
            var sel = Assert.Single(shell.ActiveEditor!.GetSelections());
            Assert.Equal(2, sel.SelectionStartLineNumber);
            Assert.Equal(7, sel.SelectionStartColumn);
            Assert.Equal(2, sel.PositionLineNumber);
            Assert.Equal(13, sel.PositionColumn);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    private static string CollectText(Element element)
    {
        var parts = new List<string>();
        Collect(element, parts);
        return string.Concat(parts);

        static void Collect(Element el, List<string> acc)
        {
            if (el is TextElement te && !string.IsNullOrEmpty(te.Content))
                acc.Add(te.Content);
            foreach (var child in el.Children)
                Collect(child, acc);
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
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "ProblemsProPanelUiTestThread",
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

        public async Task<T> PumpWhileWaitingAsync<T>(ArcTestHost host, Task<T> task, TimeSpan? timeout = null)
        {
            activeHost = host;
            var result = await task.WaitAsync(timeout ?? TimeSpan.FromSeconds(10));
            await YieldOnUiAsync();
            host.Frame();
            return result;
        }

        public async Task WaitUntilAsync(ArcTestHost host, Func<bool> condition, TimeSpan? timeout = null)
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

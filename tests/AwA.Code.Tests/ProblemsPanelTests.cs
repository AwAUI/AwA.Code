using System.Collections.Concurrent;
using AwA.Arc.Tests;
using AwA.Code.Core.Editing;
using AwA.Code.Core.LanguageServices;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class ProblemsPanelTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-problems-ui-");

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
    public Task StartupDefaults_BottomPanelCollapsedAndStatusBarShowsRealZeroCounts() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (_, alphaPath, _, _) = CreateWorkspaceFixture("defaults");
            using var host = new ArcTestHost(1360, 814);
            var shell = new Workbench(WorkbenchOptions.ForBareWorkbench(alphaPath, null) with { DisplayLocaleOverride = "zh-CN" });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            Assert.False(shell.IsBottomPanelOpen);
            Assert.Equal("problems", shell.ActiveBottomPanelTab);
            Assert.Equal(220, shell.BottomPanelHeight);
            Assert.Equal(WorkspaceDiagnosticCounts.Empty, shell.ProblemCounts);

            // Bottom panel must not occupy space or mount hidden chrome/sash when collapsed.
            Assert.Empty(host.FindAllBySlot("bottom-panel"));
            Assert.Empty(host.FindAllBySlot("panel-sash"));

            // Status bar shows real 0 / 0 counters.
            var statusBtn = host.FindAllBySlot("status-problems").Single();
            Assert.Equal("0", statusBtn.GetAttribute("data-errors"));
            Assert.Equal("0", statusBtn.GetAttribute("data-warnings"));
            Assert.Equal("0", CollectText(host.FindAllBySlot("status-problems-errors").Single()));
            Assert.Equal("0", CollectText(host.FindAllBySlot("status-problems-warnings").Single()));

            // Clicking status bar button opens Problems panel with clean empty message.
            host.Click(statusBtn);
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.IsBottomPanelOpen);
            var panel = host.FindAllBySlot("bottom-panel").Single();
            Assert.InRange(panel.GetBoundingClientRect().Height, 215, 225);
            Assert.Contains("工作区中未检测到问题。", CollectText(host.FindAllBySlot("problems-empty").Single()));

            // Clicking status bar button again while on Problems tab collapses the panel.
            host.Click(host.FindAllBySlot("status-problems").Single());
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.IsBottomPanelOpen);
            Assert.Empty(host.FindAllBySlot("bottom-panel"));

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task CrossFileDiagnostics_UpdatesStatusBar_GroupsByFile_AndTogglesFileGroupCollapse() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (_, alphaPath, betaPath, subPath) = CreateWorkspaceFixture("groups");
            using var host = new ArcTestHost(1360, 814);
            var shell = new Workbench(WorkbenchOptions.ForBareWorkbench(alphaPath, null) with { DisplayLocaleOverride = "zh-CN" });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var alphaUri = CanonicalUri(alphaPath);
            var betaUri = CanonicalUri(betaPath);
            var subUri = CanonicalUri(subPath);

            // Publish cross-file, multi-severity diagnostics (including from a background thread).
            shell.DiagnosticStore.Publish("csharp-ls", 1, alphaUri, 1,
            [
                Diag(4, 24, 4, 37, WorkspaceDiagnosticSeverity.Error, "The name 'unknownSymbol' does not exist", "CS", "CS0103"),
                Diag(5, 16, 5, 22, WorkspaceDiagnosticSeverity.Warning, "Field 'Unused' is never used", "CS", "CS0169"),
            ]);
            await Task.Run(() =>
            {
                shell.DiagnosticStore.Publish("typescript", 1, betaUri, 1,
                [
                    Diag(2, 7, 2, 13, WorkspaceDiagnosticSeverity.Error, "Type 'string' is not assignable to type 'number'", "ts", "2322"),
                ]);
                shell.DiagnosticStore.Publish("pyright", 1, subUri, 1,
                [
                    Diag(2, 5, 2, 11, WorkspaceDiagnosticSeverity.Information, "Variable 'unused' is not accessed", "Pyright", null),
                    Diag(3, 12, 3, 23, WorkspaceDiagnosticSeverity.Error, "'missing_var' is not defined", "Pyright", "reportUndefinedVariable"),
                ]);
            });
            await ui.WaitUntilAsync(host, () =>
                host.FindAllBySlot("status-problems").Single().GetAttribute("data-errors") == "3");

            Assert.Equal(new WorkspaceDiagnosticCounts(Errors: 3, Warnings: 1, Information: 1, Hints: 0), shell.ProblemCounts);
            var statusBtn = host.FindAllBySlot("status-problems").Single();
            Assert.Equal("3", statusBtn.GetAttribute("data-errors"));
            Assert.Equal("1", statusBtn.GetAttribute("data-warnings"));
            Assert.Equal("3", CollectText(host.FindAllBySlot("status-problems-errors").Single()));
            Assert.Equal("1", CollectText(host.FindAllBySlot("status-problems-warnings").Single()));

            // Open Problems panel via API and inspect grouped items.
            shell.OpenProblemsPanel();
            await ui.DrainUiAsync(host, shell);

            Assert.Equal("5", CollectText(host.FindAllBySlot("problems-total-badge").Single()));

            var fileGroups = host.FindAllBySlot("problem-file-group");
            Assert.Equal(3, fileGroups.Count);
            var items = host.FindAllBySlot("problem-item");
            Assert.Equal(5, items.Count);

            // Verify rendered details (message, source/code, 1-based [Ln X, Col Y]).
            var allItemsText = string.Join("\n", items.Select(CollectText));
            Assert.Contains("ts(2322)", allItemsText);
            Assert.Contains("Pyright", allItemsText);
            Assert.Contains("[Ln 4, Col 24]", allItemsText);
            Assert.Contains("[Ln 2, Col 7]", allItemsText);

            // Collapse Alpha.cs group by clicking its header row -> its 2 items hide, 3 remain visible.
            var alphaKey = WorkspaceDiagnosticStore.NormalizeUriKey(alphaUri);
            var alphaGroupBtn = fileGroups.Single(g => g.GetAttribute("data-uri-key") == alphaKey);
            Assert.Equal("true", alphaGroupBtn.GetAttribute("aria-expanded"));

            host.Click(alphaGroupBtn);
            await ui.DrainUiAsync(host, shell);

            alphaGroupBtn = host.FindAllBySlot("problem-file-group").Single(g => g.GetAttribute("data-uri-key") == alphaKey);
            Assert.Equal("false", alphaGroupBtn.GetAttribute("aria-expanded"));
            Assert.Equal(3, host.FindAllBySlot("problem-item").Count);
            Assert.DoesNotContain(host.FindAllBySlot("problem-item"), el => el.GetAttribute("data-uri-key") == alphaKey);

            // Expand Alpha.cs group back via public API -> all 5 items reappear.
            shell.ToggleProblemsFileGroupCollapsed(alphaKey);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(5, host.FindAllBySlot("problem-item").Count);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task Filtering_TextSeverityAndCurrentFileOnly_UpdatesSnapshotAndUiAccurately() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (_, alphaPath, betaPath, subPath) = CreateWorkspaceFixture("filter");
            using var host = new ArcTestHost(1360, 814);
            var shell = new Workbench(WorkbenchOptions.ForBareWorkbench(alphaPath, null) with { DisplayLocaleOverride = "zh-CN" });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var alphaUri = CanonicalUri(alphaPath);
            var betaUri = CanonicalUri(betaPath);
            var subUri = CanonicalUri(subPath);

            shell.DiagnosticStore.Publish("csharp-ls", 1, alphaUri, 1,
            [
                Diag(4, 24, 4, 37, WorkspaceDiagnosticSeverity.Error, "Cannot resolve unknownSymbol", "CS", "CS0103"),
                Diag(5, 16, 5, 22, WorkspaceDiagnosticSeverity.Warning, "Unused field warning", "CS", "CS0169"),
            ]);
            shell.DiagnosticStore.Publish("typescript", 1, betaUri, 1,
            [
                Diag(2, 7, 2, 13, WorkspaceDiagnosticSeverity.Error, "Type mismatch", "ts", "2322"),
            ]);
            shell.DiagnosticStore.Publish("pyright", 1, subUri, 1,
            [
                Diag(2, 5, 2, 11, WorkspaceDiagnosticSeverity.Information, "Style note", "Pyright", "info1"),
            ]);
            shell.OpenProblemsPanel();
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(4, shell.GetProblemsSnapshot().FlatItems.Count);
            Assert.Equal(4, host.FindAllBySlot("problem-item").Count);

            // 1. Text filter via UI filter input + API.
            var filterInputEl = host.FindAllBySlot("problems-filter-input").Single();
            host.Click(filterInputEl);
            host.TypeText("2322");
            await ui.DrainUiAsync(host, shell);
            var snapText = shell.GetProblemsSnapshot();
            Assert.Single(snapText.FlatItems);
            Assert.Equal("2322", snapText.FlatItems[0].Code);
            Assert.Single(host.FindAllBySlot("problem-item"));

            // Pressing Escape inside the filter input clears the search query.
            host.KeyDown(filterInputEl, PhysicalKey.Escape);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(4, host.FindAllBySlot("problem-item").Count);

            // Unmatched filter text shows filtered empty state + "清除筛选" button.
            shell.SetProblemsFilterText("no-such-diagnostic-xyz");
            await ui.DrainUiAsync(host, shell);
            Assert.Empty(host.FindAllBySlot("problem-item"));
            Assert.Single(host.FindAllBySlot("problems-empty-filtered"));
            host.Click(host.FindAllBySlot("problems-clear-filters").Single());
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(4, host.FindAllBySlot("problem-item").Count);

            // 2. Severity filter: disable warnings & info -> errors only (2 items).
            shell.SetProblemsSeverityFilter(warnings: false, information: false);
            await ui.DrainUiAsync(host, shell);
            var errorsOnly = shell.GetProblemsSnapshot();
            Assert.Equal(2, errorsOnly.FlatItems.Count);
            Assert.All(errorsOnly.FlatItems, item => Assert.Equal(WorkspaceDiagnosticSeverity.Error, item.Severity));
            Assert.Equal(2, host.FindAllBySlot("problem-item").Count);
            // TotalCounts remain intact even while filtered.
            Assert.Equal(4, errorsOnly.TotalCounts.Total);

            // Toggle warnings back on via UI severity button click.
            host.Click(host.FindAllBySlot("problems-filter-warnings").Single());
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(3, host.FindAllBySlot("problem-item").Count);

            // Restore all severities and test "current file only".
            shell.SetProblemsSeverityFilter(errors: true, warnings: true, information: true, hints: true);
            shell.SetProblemsCurrentFileOnly(true);
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(alphaPath, shell.ActiveDocument!.Path);
            var currentFileSnap = shell.GetProblemsSnapshot();
            Assert.Single(currentFileSnap.FileGroups);
            Assert.Equal(2, currentFileSnap.FlatItems.Count);
            Assert.Equal(2, host.FindAllBySlot("problem-item").Count);

            // Toggle current-file-only off via UI button -> all 4 reappear.
            host.Click(host.FindAllBySlot("problems-filter-current-file").Single());
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(4, host.FindAllBySlot("problem-item").Count);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task NavigateToProblem_OpensUnopenedFileAndSelectsExactRange_BothByApiAndByClick() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (_, alphaPath, betaPath, subPath) = CreateWorkspaceFixture("navigate");
            using var host = new ArcTestHost(1360, 814);
            var shell = new Workbench(WorkbenchOptions.ForBareWorkbench(alphaPath, null) with { DisplayLocaleOverride = "zh-CN" });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(1, shell.TabCount);
            Assert.Equal("Alpha.cs", shell.ActiveDocument!.Name);

            var betaUri = CanonicalUri(betaPath);
            var subUri = CanonicalUri(subPath);

            shell.DiagnosticStore.Publish("typescript", 1, betaUri, 1,
            [
                Diag(2, 7, 2, 13, WorkspaceDiagnosticSeverity.Error, "Type 'string' is not assignable to type 'number'", "ts", "2322"),
            ]);
            shell.DiagnosticStore.Publish("pyright", 1, subUri, 1,
            [
                Diag(3, 12, 3, 23, WorkspaceDiagnosticSeverity.Error, "'missing_var' is not defined", "Pyright", "reportUndefinedVariable"),
            ]);
            shell.OpenProblemsPanel();
            await ui.DrainUiAsync(host, shell);

            // 1. Navigate via API to unopened Beta.ts (line 2, col 7..13).
            var betaItem = shell.GetProblemsSnapshot().FlatItems.Single(i => i.Code == "2322");
            var ok = await ui.PumpWhileWaitingAsync(host, shell.NavigateToProblemAsync(betaItem));
            await ui.DrainUiAsync(host, shell);

            Assert.True(ok);
            Assert.Equal(2, shell.TabCount);
            Assert.Equal("Beta.ts", shell.ActiveDocument!.Name);
            Assert.NotNull(shell.ActiveEditor);
            var betaSel = Assert.Single(shell.ActiveEditor!.GetSelections());
            Assert.Equal(2, betaSel.SelectionStartLineNumber);
            Assert.Equal(7, betaSel.SelectionStartColumn);
            Assert.Equal(2, betaSel.PositionLineNumber);
            Assert.Equal(13, betaSel.PositionColumn);

            // 2. Navigate by clicking the problem row for unopened src/Helper.py (line 3, col 12..23).
            var subKey = WorkspaceDiagnosticStore.NormalizeUriKey(subUri);
            var subRow = host.FindAllBySlot("problem-item").Single(el => el.GetAttribute("data-uri-key") == subKey);
            host.Click(subRow);
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument?.Name == "Helper.py");
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(3, shell.TabCount);
            Assert.Equal("Helper.py", shell.ActiveDocument!.Name);
            var subSel = Assert.Single(shell.ActiveEditor!.GetSelections());
            Assert.Equal(3, subSel.SelectionStartLineNumber);
            Assert.Equal(12, subSel.SelectionStartColumn);
            Assert.Equal(3, subSel.PositionLineNumber);
            Assert.Equal(23, subSel.PositionColumn);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task NavigateToNextProblem_CyclesForwardAndBackwardAcrossFilesAndCurrentFileOnly() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (_, alphaPath, betaPath, _) = CreateWorkspaceFixture("f8cycle");
            using var host = new ArcTestHost(1360, 814);
            var shell = new Workbench(WorkbenchOptions.ForBareWorkbench(alphaPath, null) with { DisplayLocaleOverride = "zh-CN" });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var alphaUri = CanonicalUri(alphaPath);
            var betaUri = CanonicalUri(betaPath);

            // Alpha.cs sorts before Beta.ts.
            shell.DiagnosticStore.Publish("csharp-ls", 1, alphaUri, 1,
            [
                Diag(4, 24, 4, 37, WorkspaceDiagnosticSeverity.Error, "Alpha err 1", "CS", "CS0103"),
                Diag(5, 16, 5, 22, WorkspaceDiagnosticSeverity.Warning, "Alpha warn 2", "CS", "CS0169"),
            ]);
            shell.DiagnosticStore.Publish("typescript", 1, betaUri, 1,
            [
                Diag(2, 7, 2, 13, WorkspaceDiagnosticSeverity.Error, "Beta err 3", "ts", "2322"),
            ]);
            await ui.DrainUiAsync(host, shell);

            // Forward F8 cycle: Alpha (4,24) -> Alpha (5,16) -> Beta (2,7) -> wrap to Alpha (4,24).
            Assert.True(await ui.PumpWhileWaitingAsync(host, shell.NavigateToNextProblemAsync(backwards: false)));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("Alpha.cs", shell.ActiveDocument!.Name);
            Assert.Equal(4, shell.ActiveEditor!.GetSelections()[0].SelectionStartLineNumber);
            Assert.Equal(24, shell.ActiveEditor!.GetSelections()[0].SelectionStartColumn);

            Assert.True(await ui.PumpWhileWaitingAsync(host, shell.NavigateToNextProblemAsync(backwards: false)));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("Alpha.cs", shell.ActiveDocument!.Name);
            Assert.Equal(5, shell.ActiveEditor!.GetSelections()[0].SelectionStartLineNumber);
            Assert.Equal(16, shell.ActiveEditor!.GetSelections()[0].SelectionStartColumn);

            Assert.True(await ui.PumpWhileWaitingAsync(host, shell.NavigateToNextProblemAsync(backwards: false)));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("Beta.ts", shell.ActiveDocument!.Name);
            Assert.Equal(2, shell.ActiveEditor!.GetSelections()[0].SelectionStartLineNumber);
            Assert.Equal(7, shell.ActiveEditor!.GetSelections()[0].SelectionStartColumn);

            Assert.True(await ui.PumpWhileWaitingAsync(host, shell.NavigateToNextProblemAsync(backwards: false)));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("Alpha.cs", shell.ActiveDocument!.Name);
            Assert.Equal(4, shell.ActiveEditor!.GetSelections()[0].SelectionStartLineNumber);
            Assert.Equal(24, shell.ActiveEditor!.GetSelections()[0].SelectionStartColumn);

            // Backward Shift+F8 cycle from Alpha (4,24): wrap to Beta (2,7) -> Alpha (5,16) -> Alpha (4,24).
            Assert.True(await ui.PumpWhileWaitingAsync(host, shell.NavigateToNextProblemAsync(backwards: true)));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("Beta.ts", shell.ActiveDocument!.Name);
            Assert.Equal(2, shell.ActiveEditor!.GetSelections()[0].SelectionStartLineNumber);

            Assert.True(await ui.PumpWhileWaitingAsync(host, shell.NavigateToNextProblemAsync(backwards: true)));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("Alpha.cs", shell.ActiveDocument!.Name);
            Assert.Equal(5, shell.ActiveEditor!.GetSelections()[0].SelectionStartLineNumber);

            // Current-file-only navigation stays inside Alpha.cs and wraps between (5,16) and (4,24).
            Assert.True(await ui.PumpWhileWaitingAsync(host, shell.NavigateToNextProblemAsync(backwards: false, currentFileOnly: true)));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("Alpha.cs", shell.ActiveDocument!.Name);
            Assert.Equal(4, shell.ActiveEditor!.GetSelections()[0].SelectionStartLineNumber);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task ClearDiagnosticsAndSwitchWorkspace_ZeroesStatusBarAndResetsProblemsPanel() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (_, alphaPath, betaPath, _) = CreateWorkspaceFixture("ws-one");
            var (wsTwoDir, _, _, _) = CreateWorkspaceFixture("ws-two");

            using var host = new ArcTestHost(1360, 814);
            var shell = new Workbench(WorkbenchOptions.ForBareWorkbench(alphaPath, null) with { DisplayLocaleOverride = "zh-CN" });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var alphaUri = CanonicalUri(alphaPath);
            var betaUri = CanonicalUri(betaPath);
            shell.DiagnosticStore.Publish("csharp-ls", 1, alphaUri, 1,
            [
                Diag(4, 24, 4, 37, WorkspaceDiagnosticSeverity.Error, "Old err", "CS", "CS0103"),
            ]);
            shell.DiagnosticStore.Publish("typescript", 1, betaUri, 1,
            [
                Diag(2, 7, 2, 13, WorkspaceDiagnosticSeverity.Warning, "Old warn", "ts", "2322"),
            ]);
            shell.OpenProblemsPanel();
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(2, shell.ProblemCounts.Total);
            Assert.Equal(2, host.FindAllBySlot("problem-item").Count);

            // 1. Clearing DiagnosticStore directly zeroes status bar and shows empty state.
            shell.DiagnosticStore.ClearAll();
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(WorkspaceDiagnosticCounts.Empty, shell.ProblemCounts);
            Assert.Equal("0", host.FindAllBySlot("status-problems").Single().GetAttribute("data-errors"));
            Assert.Equal("0", host.FindAllBySlot("status-problems").Single().GetAttribute("data-warnings"));
            Assert.Single(host.FindAllBySlot("problems-empty"));

            // 2. Repopulate, collapse Alpha group, then switch workspace -> diagnostics cleared & collapse cache reset!
            shell.DiagnosticStore.Publish("csharp-ls", 1, alphaUri, 1,
            [
                Diag(4, 24, 4, 37, WorkspaceDiagnosticSeverity.Error, "Pre-switch err", "CS", "CS0103"),
            ]);
            var alphaKey = WorkspaceDiagnosticStore.NormalizeUriKey(alphaUri);
            shell.ToggleProblemsFileGroupCollapsed(alphaKey);
            await ui.DrainUiAsync(host, shell);
            Assert.Empty(host.FindAllBySlot("problem-item"));

            await ui.PumpWhileWaitingAsync(host, shell.SwitchWorkspaceAsync(wsTwoDir));
            await ui.WaitUntilAsync(host, () =>
                shell.ProblemCounts.Total == 0 &&
                host.FindAllBySlot("status-problems").Single().GetAttribute("data-errors") == "0");

            Assert.Single(host.FindAllBySlot("problems-empty"));

            // Publishing again for alphaUri after workspace switch should start expanded (collapse cache was reset).
            shell.DiagnosticStore.Publish("csharp-ls", 2, alphaUri, 1,
            [
                Diag(4, 24, 4, 37, WorkspaceDiagnosticSeverity.Error, "Post-switch err", "CS", "CS0103"),
            ]);
            await ui.DrainUiAsync(host, shell);
            Assert.Single(host.FindAllBySlot("problem-item"));

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task ToggleAndResizeBottomPanel_PreservesEditorInstanceTextAndUndoStack() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (_, alphaPath, _, _) = CreateWorkspaceFixture("preserve-doc");
            using var host = new ArcTestHost(1360, 814);
            var shell = new Workbench(WorkbenchOptions.ForBareWorkbench(alphaPath, null) with { DisplayLocaleOverride = "zh-CN" });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var editorBefore = shell.ActiveEditor;
            Assert.NotNull(editorBefore);
            var docBefore = editorBefore.Document;
            Assert.NotNull(docBefore);
            var originalSaved = File.ReadAllText(alphaPath);

            // Type an edit into the active editor.
            editorBefore.FocusEditor();
            host.TypeText("draft");
            await ui.DrainUiAsync(host, shell);
            var editedText = editorBefore.GetText();
            Assert.StartsWith("draft", editedText);
            Assert.True(shell.ActiveDocument!.Dirty);

            // Open bottom panel via title bar "切换面板" button.
            var toggleBtn = host.FindAll(e => e.GetAttribute("aria-label") == "切换面板").Last();
            host.Click(toggleBtn);
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.IsBottomPanelOpen);
            Assert.Same(editorBefore, shell.ActiveEditor);
            Assert.Same(docBefore, shell.ActiveEditor!.Document);
            Assert.Equal(editedText, shell.ActiveEditor.GetText());

            // Drag bottom panel sash upward to grow height.
            var sash = host.FindAllBySlot("panel-sash").Single();
            var sashCenter = sash.GetBoundingClientRect().Center;
            host.PointerDown(sashCenter);
            host.PointerMove(new Point(sashCenter.X, sashCenter.Y - 120));
            host.PointerUp(new Point(sashCenter.X, sashCenter.Y - 120));
            await ui.DrainUiAsync(host, shell);

            Assert.InRange(shell.BottomPanelHeight, 320, 360);
            Assert.Same(editorBefore, shell.ActiveEditor);
            Assert.Same(docBefore, shell.ActiveEditor!.Document);

            // Drag far upward to test upper clamp (<= 560) and far downward to test lower clamp (>= 110).
            sash = host.FindAllBySlot("panel-sash").Single();
            sashCenter = sash.GetBoundingClientRect().Center;
            host.PointerDown(sashCenter);
            host.PointerMove(new Point(sashCenter.X, sashCenter.Y - 400));
            host.PointerUp(new Point(sashCenter.X, sashCenter.Y - 400));
            await ui.DrainUiAsync(host, shell);
            Assert.InRange(shell.BottomPanelHeight, 110, 560);

            sash = host.FindAllBySlot("panel-sash").Single();
            sashCenter = sash.GetBoundingClientRect().Center;
            host.PointerDown(sashCenter);
            host.PointerMove(new Point(sashCenter.X, sashCenter.Y + 600));
            host.PointerUp(new Point(sashCenter.X, sashCenter.Y + 600));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(110, shell.BottomPanelHeight);

            // Maximize and restore panel height.
            host.Click(host.FindAllBySlot("panel-maximize").Single());
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.BottomPanelHeight > 300);

            host.Click(host.FindAllBySlot("panel-maximize").Single());
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(110, shell.BottomPanelHeight);

            // Close bottom panel via header close button.
            host.Click(host.FindAllBySlot("panel-close").Single());
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.IsBottomPanelOpen);

            // Verify editor instance, document, dirty state, and undo/redo stack are 100% preserved!
            Assert.Same(editorBefore, shell.ActiveEditor);
            Assert.Same(docBefore, shell.ActiveEditor!.Document);
            Assert.Equal(editedText, shell.ActiveEditor.GetText());
            Assert.True(shell.ActiveDocument!.Dirty);

            Assert.True(shell.ActiveEditor.Undo());
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(originalSaved, shell.ActiveEditor.GetText());
            Assert.False(shell.ActiveDocument.Dirty);

            Assert.True(shell.ActiveEditor.Redo());
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(editedText, shell.ActiveEditor.GetText());
            Assert.True(shell.ActiveDocument.Dirty);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task BottomPanelLayoutAndShortcuts_MatchesVsCodeGeometryAndCommandPlatform() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (_, alphaPath, betaPath, _) = CreateWorkspaceFixture("layout-keys");
            using var host = new ArcTestHost(1360, 814);
            var shell = new Workbench(WorkbenchOptions.ForBareWorkbench(alphaPath, null) with { DisplayLocaleOverride = "zh-CN" });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            shell.DiagnosticStore.Publish("csharp-ls", 1, CanonicalUri(alphaPath), 1,
            [
                Diag(4, 24, 4, 37, WorkspaceDiagnosticSeverity.Error, "Alpha err", "CS", "CS0103"),
            ]);
            shell.DiagnosticStore.Publish("typescript", 1, CanonicalUri(betaPath), 1,
            [
                Diag(2, 7, 2, 13, WorkspaceDiagnosticSeverity.Error, "Beta err", "ts", "2322"),
            ]);
            await ui.DrainUiAsync(host, shell);

            // Ctrl/Cmd+J opens the bottom panel via workbench.action.togglePanel.
            host.KeyDown(host.Focused, PhysicalKey.KeyJ, "j", Shortcuts.PrimaryModifier);
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.IsBottomPanelOpen);

            // Verify VS Code layout geometry: sidebar spans full height alongside editor + bottom panel.
            host.AdvanceClock(300);
            var sidebar = host.FindAll(e => e.Classes.Contains("wb-sidebar")).Single();
            var editorGroup = host.FindAllBySlot("editor-group").Single();
            var panel = host.FindAllBySlot("bottom-panel").Single();
            var panelHeader = host.FindAllBySlot("bottom-panel-header").Single();
            var firstGroupRow = host.FindAllBySlot("problem-file-group").First();
            var firstItemRow = host.FindAllBySlot("problem-item").First();

            var sidebarRect = sidebar.GetBoundingClientRect();
            var editorRect = editorGroup.GetBoundingClientRect();
            var panelRect = panel.GetBoundingClientRect();

            // Sidebar runs from top of editor to bottom of bottom panel (full height).
            Assert.InRange(Math.Abs(sidebarRect.Y - editorRect.Y), 0, 1.5);
            Assert.InRange(Math.Abs((sidebarRect.Y + sidebarRect.Height) - (panelRect.Y + panelRect.Height)), 0, 1.5);
            // Bottom panel sits directly below editor group with default height 220px, 35px header, 22px rows.
            Assert.True(panelRect.Y >= editorRect.Y + editorRect.Height - 1.5);
            Assert.InRange(panelRect.Height, 219, 221);
            Assert.InRange(panelHeader.GetBoundingClientRect().Height, 34, 36);
            Assert.InRange(firstGroupRow.GetBoundingClientRect().Height, 21, 23);
            Assert.InRange(firstItemRow.GetBoundingClientRect().Height, 21, 23);

            // Ctrl/Cmd+J closes the panel again.
            host.KeyDown(host.Focused, PhysicalKey.KeyJ, "j", Shortcuts.PrimaryModifier);
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.IsBottomPanelOpen);

            // F8 navigates to first diagnostic, then second (Beta.ts); Shift+F8 navigates back to Alpha.cs.
            host.KeyDown(host.Focused, PhysicalKey.F8);
            await ui.WaitUntilAsync(host, () =>
                shell.ActiveDocument?.Name == "Alpha.cs" &&
                shell.ActiveEditor?.GetSelections().FirstOrDefault().SelectionStartLineNumber == 4);

            host.KeyDown(host.Focused, PhysicalKey.F8);
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument?.Name == "Beta.ts");
            Assert.Equal(2, shell.ActiveEditor!.GetSelections()[0].SelectionStartLineNumber);

            host.KeyDown(host.Focused, PhysicalKey.F8, "", KeyModifiers.Shift);
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument?.Name == "Alpha.cs");
            Assert.Equal(4, shell.ActiveEditor!.GetSelections()[0].SelectionStartLineNumber);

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
            Name = "ProblemsPanelUiTestThread",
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

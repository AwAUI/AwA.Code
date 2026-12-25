using System.Collections.Concurrent;
using System.Text;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Arc.Tests;
using AwA.Code.Core.Git;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class Issue72DiffOverviewRulerTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-issue72-");

    // =========================================================================
    // 1. Short file (19 lines with changes at line 8 and lines 11–14)
    // =========================================================================

    [Fact]
    public void ShortFile_19Lines_ChangesAtLine8AndLines11To14_MarkersPositionedNearTopProportionally()
    {
        var origLines = Enumerable.Range(1, 19).Select(i => $"line {i:D2}").ToArray();
        var modLines = (string[])origLines.Clone();
        modLines[7] = "line 08 modified";       // 1-based line 8
        modLines[10] = "line 11 modified";      // 1-based lines 11..14
        modLines[11] = "line 12 modified";
        modLines[12] = "line 13 modified";
        modLines[13] = "line 14 modified";

        var origText = string.Join('\n', origLines);
        var modText = string.Join('\n', modLines);
        const float rulerHeight = 700f;
        const float rulerWidth = 14f;

        var layout = DiffOverviewRuler.ComputeLayout(
            origText,
            modText,
            hunks: null,
            rulerHeight: rulerHeight,
            renderSideBySide: true);

        Assert.Equal(19, layout.OriginalLineCount);
        Assert.Equal(19, layout.ModifiedLineCount);
        Assert.Equal(19, layout.TotalVisualRows);
        Assert.Equal(2, layout.Markers.Count);

        // Expected VS Code / CodeEditor scrollHeight = topPad(4) + 19*19 + bottomPad(12) + (700 - 19 - 12) = 1046.
        double expectedScrollHeight = 4.0 + 19 * 19.0 + 12.0 + (700.0 - 19.0 - 12.0);
        double expectedScale = rulerHeight / expectedScrollHeight;
        Assert.Equal(expectedScrollHeight, layout.TotalScrollHeight, precision: 3);
        Assert.Equal(expectedScale, layout.Scale, precision: 6);

        var m0 = layout.Markers[0]; // line 8 (0-based row 7)
        var m1 = layout.Markers[1]; // lines 11..14 (0-based rows 10..13)

        Assert.Equal(8, m0.TargetModifiedLine);
        Assert.Equal(11, m1.TargetModifiedLine);

        // Verify exact normalized positions match scroll-space projection (NOT clustered in bottom half!).
        double expectedM0Top = (4.0 + 7 * 19.0) * expectedScale;
        double expectedM0Height = 1 * 19.0 * expectedScale;
        double expectedM1Top = (4.0 + 10 * 19.0) * expectedScale;
        double expectedM1Height = 4 * 19.0 * expectedScale;

        Assert.InRange(m0.AdditionTop, expectedM0Top - 0.5, expectedM0Top + 0.5);
        Assert.InRange(m0.AdditionHeight, expectedM0Height - 0.5, expectedM0Height + 0.5);
        Assert.InRange(m1.AdditionTop, expectedM1Top - 0.5, expectedM1Top + 0.5);
        Assert.InRange(m1.AdditionHeight, expectedM1Height - 0.5, expectedM1Height + 0.5);

        // In side-by-side mode, deletion and addition markers for the same hunk align horizontally.
        Assert.Equal(m0.DeletionTop, m0.AdditionTop, precision: 3);
        Assert.Equal(m1.DeletionTop, m1.AdditionTop, precision: 3);

        // Regression check for #72: both hunks must remain in the TOP THIRD of the 700px ruler,
        // never pushed down into the bottom half (> 50%).
        Assert.True(m0.CombinedTop / rulerHeight < 0.20f, $"Line 8 marker should be near top, got {m0.CombinedTop / rulerHeight:P1}");
        Assert.True(m1.CombinedBottom / rulerHeight < 0.35f, $"Lines 11-14 marker should be in upper third, got {m1.CombinedBottom / rulerHeight:P1}");

        // Round-trip click check on both rendered markers.
        var click0 = DiffOverviewRuler.ResolveClick(layout, localX: rulerWidth - 3f, localY: m0.CombinedCenterY, rulerWidth);
        Assert.True(click0.HitMarkerDirectly);
        Assert.Equal(0, click0.HunkIndex);
        Assert.Equal(8, click0.TargetModifiedLine);
        Assert.Equal(8, click0.TargetOriginalLine);

        var click1 = DiffOverviewRuler.ResolveClick(layout, localX: rulerWidth - 3f, localY: m1.CombinedCenterY, rulerWidth);
        Assert.True(click1.HitMarkerDirectly);
        Assert.Equal(1, click1.HunkIndex);
        Assert.Equal(11, click1.TargetModifiedLine);
        Assert.Equal(11, click1.TargetOriginalLine);
    }

    [Fact]
    public void ShortFile_WithoutScrollBeyondLastLine_AlignsOneToOneWithEditorPixels()
    {
        var origLines = Enumerable.Range(1, 19).Select(i => $"line {i:D2}").ToArray();
        var modLines = (string[])origLines.Clone();
        modLines[7] = "changed 8";
        modLines[10] = "changed 11";
        modLines[13] = "changed 14";

        const float rulerHeight = 700f;
        var layout = DiffOverviewRuler.ComputeLayout(
            string.Join('\n', origLines),
            string.Join('\n', modLines),
            hunks: null,
            rulerHeight: rulerHeight,
            renderSideBySide: true,
            scrollBeyondLastLine: false);

        // Content height (4 + 19*19 + 12 = 377) < viewport (700) => TotalScrollHeight == 700, Scale == 1.0.
        Assert.Equal(700.0, layout.TotalScrollHeight, precision: 3);
        Assert.Equal(1.0, layout.Scale, precision: 6);
        // Line 8 sits directly at topPad(4) + 7*19 = 137px, horizontally aligned with line 8 in the editor.
        Assert.Equal(137f, layout.Markers[0].AdditionTop, precision: 2);
        Assert.Equal(19f, layout.Markers[0].AdditionHeight, precision: 2);
    }

    // =========================================================================
    // 2. Large file with changes near top, middle, and bottom
    // =========================================================================

    [Fact]
    public void LargeFile_ChangesAtTopMiddleBottom_ProportionalClampedAndRoundTripConsistent()
    {
        const int lineCount = 1000;
        var origLines = Enumerable.Range(1, lineCount).Select(i => $"code line {i:D4}").ToArray();
        var modLines = (string[])origLines.Clone();

        // Top change: lines 10..11
        modLines[9] = "TOP CHANGE A";
        modLines[10] = "TOP CHANGE B";
        // Middle change: lines 500..504
        for (int i = 499; i <= 503; i++)
            modLines[i] = $"MIDDLE CHANGE {i + 1}";
        // Bottom change: line 995
        modLines[994] = "BOTTOM CHANGE";

        const float rulerHeight = 600f;
        const float rulerWidth = 14f;

        var layout = DiffOverviewRuler.ComputeLayout(
            string.Join('\n', origLines) + "\n",
            string.Join('\n', modLines) + "\n",
            hunks: null,
            rulerHeight: rulerHeight,
            renderSideBySide: true);

        Assert.Equal(3, layout.Markers.Count);
        var top = layout.Markers[0];
        var mid = layout.Markers[1];
        var bot = layout.Markers[2];

        // Strictly ordered top < middle < bottom, all clamped cleanly in [0, rulerHeight].
        Assert.InRange(top.CombinedTop / rulerHeight, 0.0f, 0.05f);
        Assert.InRange(mid.CombinedTop / rulerHeight, 0.44f, 0.52f);
        Assert.InRange(bot.CombinedTop / rulerHeight, 0.90f, 1.00f);

        foreach (var m in layout.Markers)
        {
            Assert.True(m.CombinedTop >= 0f);
            Assert.True(m.CombinedBottom <= rulerHeight + 0.01f);
            Assert.True(m.AdditionHeight >= DiffOverviewRuler.MinMarkerHeightPx - 0.01f);
            Assert.True(m.DeletionHeight >= DiffOverviewRuler.MinMarkerHeightPx - 0.01f);

            // Round-trip click at the rendered marker's center must hit the exact same hunk & line.
            var click = DiffOverviewRuler.ResolveClick(layout, localX: rulerWidth - 3f, localY: m.CombinedCenterY, rulerWidth);
            Assert.True(click.HitMarkerDirectly);
            Assert.Equal(m.HunkIndex, click.HunkIndex);
            Assert.Equal(m.TargetModifiedLine, click.TargetModifiedLine);
            Assert.Equal(m.TargetOriginalLine, click.TargetOriginalLine);
        }

        // Scroll offsets increase monotonically across top -> middle -> bottom clicks.
        var cTop = DiffOverviewRuler.ResolveClick(layout, 10f, top.CombinedCenterY, rulerWidth);
        var cMid = DiffOverviewRuler.ResolveClick(layout, 10f, mid.CombinedCenterY, rulerWidth);
        var cBot = DiffOverviewRuler.ResolveClick(layout, 10f, bot.CombinedCenterY, rulerWidth);
        Assert.True(cTop.TargetScrollTop < cMid.TargetScrollTop);
        Assert.True(cMid.TargetScrollTop < cBot.TargetScrollTop);

        // Clicking empty space at 25% of the ruler should map to ~line 250 without falsely snapping to hunk 0 or 1.
        float quarterY = (float)((4.0 + 250 * 19.0) * layout.Scale);
        var emptyClick = DiffOverviewRuler.ResolveClick(layout, 10f, quarterY, rulerWidth);
        Assert.False(emptyClick.HitMarkerDirectly);
        Assert.Equal(-1, emptyClick.HunkIndex);
        Assert.InRange(emptyClick.TargetModifiedLine, 249, 252);
    }

    // =========================================================================
    // 3. Side-by-side alignment vs Inline mode & Pure deletion/insertion edges
    // =========================================================================

    [Fact]
    public void SideBySideAlignment_AndInlineStackedLayout_MapMarkersAndClicksAccurately()
    {
        // Original: 30 lines. Hunk 0 inserts 20 lines after line 5; Hunk 1 modifies original line 20 (modified line 40).
        var origList = Enumerable.Range(1, 30).Select(i => $"orig-{i:D2}").ToList();
        var modList = new List<string>(origList);
        modList.InsertRange(5, Enumerable.Range(1, 20).Select(i => $"inserted-{i:D2}"));
        modList[39] = "orig-20-modified"; // was index 19 (line 20), now index 39 (line 40)

        var origText = string.Join('\n', origList);
        var modText = string.Join('\n', modList);
        const float rulerHeight = 600f;
        const float rulerWidth = 14f;

        // Side-by-side: DiffEditor aligns orig line 20 with mod line 40 at visual row 39.
        var sbs = DiffOverviewRuler.ComputeLayout(origText, modText, null, rulerHeight, renderSideBySide: true);
        Assert.Equal(50, sbs.TotalVisualRows);
        Assert.Equal(2, sbs.Markers.Count);
        var sbsHunk1 = sbs.Markers[1];
        Assert.Equal(20, sbsHunk1.TargetOriginalLine);
        Assert.Equal(40, sbsHunk1.TargetModifiedLine);
        // Critical regression: left (red) and right (green) markers for hunk 1 MUST share the exact same top Y!
        Assert.Equal(sbsHunk1.DeletionTop, sbsHunk1.AdditionTop, precision: 3);

        // Inline mode: Hunk 1 has 1 deleted row stacked directly ABOVE 1 added row (total visual rows = 51).
        var inline = DiffOverviewRuler.ComputeLayout(origText, modText, null, rulerHeight, renderSideBySide: false);
        Assert.Equal(51, inline.TotalVisualRows);
        var inlineHunk1 = inline.Markers[1];
        Assert.True(inlineHunk1.AdditionTop > inlineHunk1.DeletionTop,
            "In inline mode, added lines must render below deleted lines.");

        // Pure deletion at top of file (ModifiedStartLine == 0 in unified diff -> TargetModifiedLine == 1).
        var pureDelLayout = DiffOverviewRuler.ComputeLayout(
            "removed1\nremoved2\nkeep1\nkeep2\nkeep3",
            "keep1\nkeep2\nkeep3",
            null,
            rulerHeight,
            renderSideBySide: true);
        var delMarker = Assert.Single(pureDelLayout.Markers);
        Assert.True(delMarker.IsPureDeletion);
        Assert.True(delMarker.HasDeletion);
        Assert.False(delMarker.HasAddition);
        Assert.Equal(1, delMarker.TargetOriginalLine);
        Assert.Equal(1, delMarker.TargetModifiedLine);

        var delClick = DiffOverviewRuler.ResolveClick(pureDelLayout, localX: 3f, localY: delMarker.DeletionTop + 1f, rulerWidth);
        Assert.True(delClick.HitMarkerDirectly);
        Assert.Equal(0, delClick.HunkIndex);
        Assert.Equal(1, delClick.TargetOriginalLine);
        Assert.Equal(1, delClick.TargetModifiedLine);
    }

    // =========================================================================
    // 4. End-to-end live Workbench + DiffEditor + DiffOverviewRuler click test
    // =========================================================================

    [Fact]
    public Task LiveDiffOverviewRuler_ClickingMarkersJumpsAccuratelyToEachHunkAndSyncsEditorCaret() =>
        RunOnDedicatedUiThreadAsync(async ui =>
        {
            var wsDir = Path.Combine(tempRoot.FullName, "issue72-live-ws");
            var profileDir = Path.Combine(tempRoot.FullName, "issue72-live-profile");
            Directory.CreateDirectory(wsDir);
            Directory.CreateDirectory(profileDir);

            const int lineCount = 120;
            var origLines = Enumerable.Range(1, lineCount).Select(i => $"// line {i:D3}").ToArray();
            var modLines = (string[])origLines.Clone();
            modLines[7] = "// HUNK 0 at line 8";
            modLines[59] = "// HUNK 1 at line 60";
            modLines[60] = "// HUNK 1 at line 61";
            modLines[109] = "// HUNK 2 at line 110";

            var origText = string.Join('\n', origLines) + "\n";
            var modText = string.Join('\n', modLines) + "\n";
            var filePath = WriteFile(wsDir, "Target.cs", modText);

            using var host = new ArcTestHost(1280, 760);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = filePath,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                IsWorkspaceTrusted = true,
                ConfigurationDebounceDelay = TimeSpan.FromMilliseconds(20),
            });

            host.Mount(shell);
            try
            {
                await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);

                shell.GitDiffState.Value = new GitDiffSnapshot(
                    RepositoryRoot: wsDir,
                    RelativePath: "Target.cs",
                    FullPath: filePath,
                    Title: "Target.cs",
                    Kind: GitDiffKind.WorkingTree,
                    LanguageId: "csharp",
                    LeftLabel: "HEAD",
                    RightLabel: "Working Tree",
                    LeftText: origText,
                    RightText: modText,
                    IsReadOnly: false,
                    IsBinary: false,
                    HasUnsavedBufferWarning: false);
                await ui.DrainUiAsync(host, shell);

                var rulerEl = Assert.Single(host.FindAllBySlot("diff-overview-ruler"));
                Assert.Equal("3", rulerEl.GetAttribute("data-marker-count"));

                var rulerRect = rulerEl.GetBoundingClientRect();
                Assert.True(rulerRect.Height > 100f);

                var layout = DiffOverviewRuler.ComputeLayout(
                    origText, modText, hunks: null,
                    rulerHeight: rulerRect.Height,
                    renderSideBySide: true);
                Assert.Equal(3, layout.Markers.Count);

                // Click hunk 2 (bottom, line 110) directly on the live overview ruler.
                var m2 = layout.Markers[2];
                host.PointerDown(
                    new Point(rulerRect.X + rulerRect.Width * 0.75f, rulerRect.Y + m2.CombinedCenterY),
                    PointerButtons.Left);
                await ui.DrainUiAsync(host, shell);

                Assert.Equal(2, shell.GitDiffCurrentHunkIndex);
                var (_, modEditor) = shell.FindActiveDiffCodeEditorsOnUi(rulerEl.Parent);
                Assert.NotNull(modEditor);
                Assert.Equal(110, modEditor!.GetPosition()?.LineNumber);
                Assert.Equal("3", Assert.Single(host.FindAllBySlot("diff-hunk-counter")).GetAttribute("data-active-hunk"));

                // Click hunk 0 (top, line 8) directly.
                var m0 = layout.Markers[0];
                host.PointerDown(
                    new Point(rulerRect.X + rulerRect.Width * 0.75f, rulerRect.Y + m0.CombinedCenterY),
                    PointerButtons.Left);
                await ui.DrainUiAsync(host, shell);

                Assert.Equal(0, shell.GitDiffCurrentHunkIndex);
                Assert.Equal(8, modEditor.GetPosition()?.LineNumber);
                Assert.Equal("1", Assert.Single(host.FindAllBySlot("diff-hunk-counter")).GetAttribute("data-active-hunk"));

                // Move cursor manually away (to line 90) and click hunk 0 AGAIN (previously broke because delta == 0!).
                modEditor.SetPosition(new TextPosition(90, 1), "test");
                host.PointerDown(
                    new Point(rulerRect.X + rulerRect.Width * 0.75f, rulerRect.Y + m0.CombinedCenterY),
                    PointerButtons.Left);
                await ui.DrainUiAsync(host, shell);

                Assert.Equal(0, shell.GitDiffCurrentHunkIndex);
                Assert.Equal(8, modEditor.GetPosition()?.LineNumber);

                // Click hunk 1 (middle, line 60) directly.
                var m1 = layout.Markers[1];
                host.PointerDown(
                    new Point(rulerRect.X + rulerRect.Width * 0.75f, rulerRect.Y + m1.CombinedCenterY),
                    PointerButtons.Left);
                await ui.DrainUiAsync(host, shell);

                Assert.Equal(1, shell.GitDiffCurrentHunkIndex);
                Assert.Equal(60, modEditor.GetPosition()?.LineNumber);
                Assert.Equal("2", Assert.Single(host.FindAllBySlot("diff-hunk-counter")).GetAttribute("data-active-hunk"));

                Assert.Empty(host.Diagnostics);
            }
            finally
            {
                host.Dispose();
                await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        });

    // =========================================================================
    // Harness helpers
    // =========================================================================

    private static string WriteFile(string dir, string name, string content)
    {
        var path = Path.Combine(dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, Utf8NoBom);
        return path;
    }

    private static Task RunOnDedicatedUiThreadAsync(Func<UiHarness, Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var queue = new BlockingCollection<Action>();
            var sync = new QueuedSyncContext(queue);
            var dispatcher = new QueueDispatcher(queue, Environment.CurrentManagedThreadId);
            var previousSync = SynchronizationContext.Current;
            var previousDispatcher = Reactive.CurrentThreadDispatcher;
            SynchronizationContext.SetSynchronizationContext(sync);
            Reactive.CurrentThreadDispatcher = dispatcher;
            var harness = new UiHarness(queue);
            try
            {
                var task = body(harness);
                while (!task.IsCompleted)
                {
                    if (queue.TryTake(out var work, 10))
                        work();
                }
                harness.DrainQueue();
                task.GetAwaiter().GetResult();
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
            finally
            {
                Reactive.CurrentThreadDispatcher = previousDispatcher;
                SynchronizationContext.SetSynchronizationContext(previousSync);
            }
        })
        {
            IsBackground = true,
            Name = "AwA.Code.Issue72Tests.UI",
        };
        thread.Start();
        return tcs.Task;
    }

    public void Dispose()
    {
        try { tempRoot.Delete(true); }
        catch { }
    }

    private sealed class QueuedSyncContext(BlockingCollection<Action> queue) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            try { queue.Add(() => d(state)); }
            catch (InvalidOperationException) { }
        }

        public override void Send(SendOrPostCallback d, object? state) => d(state);
    }

    private sealed class QueueDispatcher(BlockingCollection<Action> queue, int threadId) : IDispatcher
    {
        public bool CheckAccess() => Environment.CurrentManagedThreadId == threadId;

        public void Post(Action action)
        {
            ArgumentNullException.ThrowIfNull(action);
            try { queue.Add(action); }
            catch (InvalidOperationException) { }
        }
    }

    private sealed class UiHarness(BlockingCollection<Action> queue)
    {
        public void DrainQueue()
        {
            while (queue.TryTake(out var work))
                work();
        }

        public async Task DrainUiAsync(ArcTestHost host, Workbench shell)
        {
            for (int i = 0; i < 4; i++)
            {
                DrainQueue();
                host.Frame();
                await Task.Yield();
            }
            DrainQueue();
            host.Frame();
        }

        public async Task WaitUntilAsync(ArcTestHost host, Func<bool> condition, int timeoutMs = 10000)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                DrainQueue();
                host.Frame();
                if (condition())
                    return;
                await Task.Delay(15);
            }
            DrainQueue();
            host.Frame();
            Assert.True(condition(), $"Condition did not become true within {timeoutMs}ms.");
        }
    }
}

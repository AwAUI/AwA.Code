using System.Collections.Concurrent;
using System.Text;
using AwA.Arc;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Layout;
using AwA.Code.Core.Recovery;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class WorkbenchLayoutAndRecoveryTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-layout-recovery-");

    public void Dispose()
    {
        try
        {
            if (tempRoot.Exists)
                tempRoot.Delete(recursive: true);
        }
        catch (Exception)
        {
        }
    }

    private string CreateDirectory(string name)
    {
        var dir = Path.Combine(tempRoot.FullName, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string WriteWorkspaceFile(string workspaceDir, string relativePath, string content)
    {
        var full = Path.Combine(workspaceDir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return full;
    }

    private static Uri CanonicalUri(string path) =>
        WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(Path.GetFullPath(path)));

    private static Workbench CreateWorkbench(string workspacePath, string profilePath) =>
        new(new WorkbenchOptions
        {
            InitialPath = workspacePath,
            ProfileDirectory = profilePath,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            IsWorkspaceTrusted = true,
        });

    private static async Task<EditorTab> OpenFileInActiveGroupAsync(
        UiTestContext ui,
        ArcTestHost host,
        Workbench shell,
        string filePath)
    {
        var uri = CanonicalUri(filePath);
        var tab = await shell.ShowDocumentFromExtensionAsync(
            uri,
            viewColumn: null,
            preserveFocus: false,
            selection: null,
            CancellationToken.None);
        await ui.DrainUiAsync(host, shell);
        return tab;
    }

    private static async Task<(EditorTab TabA, EditorTab TabB, EditorTab TabC, EditorGroup GroupA, EditorGroup GroupB, EditorGroup GroupC)>
        BuildThreeGroupOrthogonalLayoutAsync(
            UiTestContext ui,
            ArcTestHost host,
            Workbench shell,
            string fileA,
            string fileB,
            string fileC)
    {
        var tabA = await OpenFileInActiveGroupAsync(ui, host, shell, fileA);
        var groupA = tabA.Group;

        // Split A right -> X(A, B)
        shell.SplitTabNestedOnUi(tabA, LayoutDropEdge.Right, move: false);
        await ui.DrainUiAsync(host, shell);

        var dupAInB = shell.GetActiveVisibleTab();
        Assert.NotNull(dupAInB);
        var groupB = dupAInB!.Group;
        Assert.NotSame(groupA, groupB);

        var tabB = await OpenFileInActiveGroupAsync(ui, host, shell, fileB);
        Assert.Same(groupB, tabB.Group);
        Assert.Equal(DocumentReleaseStatus.StillLeased, shell.CloseTabNestedOnUi(dupAInB));
        await ui.DrainUiAsync(host, shell);

        // Split B down -> X(A, Y(B, C))
        shell.SplitTabNestedOnUi(tabB, LayoutDropEdge.Bottom, move: false);
        await ui.DrainUiAsync(host, shell);

        var dupBInC = shell.GetActiveVisibleTab();
        Assert.NotNull(dupBInC);
        var groupC = dupBInC!.Group;
        Assert.NotSame(groupA, groupC);
        Assert.NotSame(groupB, groupC);

        var tabC = await OpenFileInActiveGroupAsync(ui, host, shell, fileC);
        Assert.Same(groupC, tabC.Group);
        Assert.Equal(DocumentReleaseStatus.StillLeased, shell.CloseTabNestedOnUi(dupBInC));
        await ui.DrainUiAsync(host, shell);

        return (tabA, tabB, tabC, groupA, groupB, groupC);
    }

    private static Element FindGroupSlot(ArcTestHost host, string groupId)
    {
        var match = host.FindAllBySlot("editor-group")
            .SingleOrDefault(e => string.Equals(e.GetAttribute("data-group-id"), groupId, StringComparison.Ordinal));
        Assert.NotNull(match);
        return match!;
    }

    // -------------------------------------------------------------------------
    // 1. 3-group orthogonal nested split X(A, Y(B, C)), geometry, collapse to Y(B, C),
    //    and preservation of C's dirty edit + single-step Undo.
    // -------------------------------------------------------------------------

    [Fact]
    public Task NestedOrthogonalThreeGroupSplit_RendersGeometryAndCollapsePreservesDirtyEditAndSingleStepUndo() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var ws = CreateDirectory("ws-orthogonal");
            var profile = CreateDirectory("profile-orthogonal");
            var fileA = WriteWorkspaceFile(ws, "A.cs", "int a = 1;\n");
            var fileB = WriteWorkspaceFile(ws, "B.cs", "int b = 2;\n");
            var fileC = WriteWorkspaceFile(ws, "C.cs", "int c = 3;\n");

            using var host = new ArcTestHost(1200, 800);
            var shell = CreateWorkbench(ws, profile);
            shell.InitializeLayoutTreeAndRecovery();
            host.Mount(shell.RenderNestedEditorGridOnUi());
            await ui.DrainUiAsync(host, shell);

            var (tabA, tabB, tabC, groupA, groupB, groupC) =
                await BuildThreeGroupOrthogonalLayoutAsync(ui, host, shell, fileA, fileB, fileC);

            var groupAId = shell.FindLayoutGroupId(groupA);
            var groupBId = shell.FindLayoutGroupId(groupB);
            var groupCId = shell.FindLayoutGroupId(groupC);
            Assert.NotNull(groupAId);
            Assert.NotNull(groupBId);
            Assert.NotNull(groupCId);

            // Assert binary tree structure is X(A, Y(B, C)) and satisfies all structural invariants.
            var gridState = shell.LayoutGridStateSnapshot;
            Assert.Empty(LayoutTreeValidator.Validate(gridState));
            Assert.Equal(3, shell.GroupCount);

            var outerSplit = Assert.IsType<SplitLayoutNode>(gridState.Root);
            Assert.Equal(SplitAxis.Horizontal, outerSplit.Axis);
            Assert.Equal(groupAId, Assert.IsType<LeafLayoutNode>(outerSplit.First).GroupId);

            var innerSplit = Assert.IsType<SplitLayoutNode>(outerSplit.Second);
            Assert.Equal(SplitAxis.Vertical, innerSplit.Axis);
            Assert.Equal(groupBId, Assert.IsType<LeafLayoutNode>(innerSplit.First).GroupId);
            Assert.Equal(groupCId, Assert.IsType<LeafLayoutNode>(innerSplit.Second).GroupId);

            // Assert rendered DOM geometry for all 3 editor-group slots and 2 sashes.
            var renderedGroups = host.FindAllBySlot("editor-group");
            var renderedSashes = host.FindAllBySlot("editor-sash");
            Assert.Equal(3, renderedGroups.Count);
            Assert.Equal(2, renderedSashes.Count);

            var rectA = FindGroupSlot(host, groupAId!).GetBoundingClientRect();
            var rectB = FindGroupSlot(host, groupBId!).GetBoundingClientRect();
            var rectC = FindGroupSlot(host, groupCId!).GetBoundingClientRect();

            Assert.InRange(rectA.Width, 580, 620);
            Assert.InRange(rectA.Height, 790, 805);
            Assert.InRange(rectB.Width, 580, 620);
            Assert.InRange(rectC.Width, 580, 620);
            Assert.InRange(rectB.Height, 385, 410);
            Assert.InRange(rectC.Height, 385, 410);

            Assert.True(rectB.X > rectA.X + rectA.Width, $"Expected B ({rectB.X}) to the right of A ({rectA.X + rectA.Width}).");
            Assert.True(Math.Abs(rectB.X - rectC.X) < 2.0, $"Expected B ({rectB.X}) and C ({rectC.X}) aligned horizontally.");
            Assert.True(rectC.Y > rectB.Y + rectB.Height, $"Expected C ({rectC.Y}) below B ({rectB.Y + rectB.Height}).");

            // Make a single dirty edit in C via the live CodeEditor.
            Assert.NotNull(tabC.View);
            tabC.View!.FocusEditor();
            host.Frame();
            host.TypeText("/*dirty-c*/");
            await ui.DrainUiAsync(host, shell);

            Assert.True(tabC.Document.Dirty);
            Assert.StartsWith("/*dirty-c*/", tabC.Document.Text);
            Assert.Equal("int c = 3;\n", File.ReadAllText(fileC));

            // Close group A -> tree collapses cleanly to Y(B, C).
            Assert.Equal(DocumentReleaseStatus.Released, shell.CloseTabNestedOnUi(tabA));
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(2, shell.GroupCount);
            var collapsedState = shell.LayoutGridStateSnapshot;
            Assert.Empty(LayoutTreeValidator.Validate(collapsedState));

            var collapsedRoot = Assert.IsType<SplitLayoutNode>(collapsedState.Root);
            Assert.Equal(SplitAxis.Vertical, collapsedRoot.Axis);
            Assert.Equal(groupBId, Assert.IsType<LeafLayoutNode>(collapsedRoot.First).GroupId);
            Assert.Equal(groupCId, Assert.IsType<LeafLayoutNode>(collapsedRoot.Second).GroupId);

            // Rendered DOM now has 2 full-width stacked editor groups and 1 sash.
            var remainingGroups = host.FindAllBySlot("editor-group");
            var remainingSashes = host.FindAllBySlot("editor-sash");
            Assert.Equal(2, remainingGroups.Count);
            Assert.Single(remainingSashes);

            var postRectB = FindGroupSlot(host, groupBId!).GetBoundingClientRect();
            var postRectC = FindGroupSlot(host, groupCId!).GetBoundingClientRect();
            Assert.InRange(postRectB.Width, 1185, 1205);
            Assert.InRange(postRectC.Width, 1185, 1205);
            Assert.True(postRectC.Y > postRectB.Y + postRectB.Height);

            // C's dirty edit and single-step Undo stack must remain intact across collapse!
            Assert.True(tabC.Document.Dirty);
            Assert.StartsWith("/*dirty-c*/", tabC.Document.Text);
            Assert.NotNull(tabC.View);
            Assert.True(tabC.View!.Undo());
            await ui.DrainUiAsync(host, shell);

            Assert.False(tabC.Document.Dirty);
            Assert.Equal("int c = 3;\n", tabC.Document.Text);
            Assert.Equal("int c = 3;\n", tabC.View.GetText());
            Assert.Empty(host.Diagnostics);

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 2. Maximize/Restore active group, double-click sash equalize, equalize all,
    //    and narrow viewport degradation preserving original FirstShare on widen.
    // -------------------------------------------------------------------------

    [Fact]
    public Task MaximizeRestore_DoubleClickSashEqualize_AndNarrowViewportDegradeRestoreOriginalShares() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var ws = CreateDirectory("ws-layout-ops");
            var profile = CreateDirectory("profile-layout-ops");
            var fileA = WriteWorkspaceFile(ws, "A.cs", "class A {}\n");
            var fileB = WriteWorkspaceFile(ws, "B.cs", "class B {}\n");
            var fileC = WriteWorkspaceFile(ws, "C.cs", "class C {}\n");

            using var host = new ArcTestHost(1200, 800);
            var shell = CreateWorkbench(ws, profile);
            shell.InitializeLayoutTreeAndRecovery();
            host.Mount(shell.RenderNestedEditorGridOnUi());
            await ui.DrainUiAsync(host, shell);

            var (_, _, tabC, groupA, groupB, groupC) =
                await BuildThreeGroupOrthogonalLayoutAsync(ui, host, shell, fileA, fileB, fileC);

            var groupAId = shell.FindLayoutGroupId(groupA)!;
            var groupBId = shell.FindLayoutGroupId(groupB)!;
            var groupCId = shell.FindLayoutGroupId(groupC)!;

            var initialOuter = Assert.IsType<SplitLayoutNode>(shell.LayoutGridStateSnapshot.Root);
            var initialInner = Assert.IsType<SplitLayoutNode>(initialOuter.Second);
            var outerSplitId = initialOuter.SplitId;
            var innerSplitId = initialInner.SplitId;

            // Apply non-uniform shares: outer X = 0.68, inner Y = 0.32.
            shell.ResizeSplitNestedOnUi(outerSplitId, 0.68);
            shell.ResizeSplitNestedOnUi(innerSplitId, 0.32);
            await ui.DrainUiAsync(host, shell);

            var resizedOuter = Assert.IsType<SplitLayoutNode>(shell.LayoutGridStateSnapshot.Root);
            var resizedInner = Assert.IsType<SplitLayoutNode>(resizedOuter.Second);
            Assert.Equal(0.68, resizedOuter.FirstShare, 3);
            Assert.Equal(0.32, resizedInner.FirstShare, 3);

            var wideRectA = FindGroupSlot(host, groupAId).GetBoundingClientRect();
            var wideRectB = FindGroupSlot(host, groupBId).GetBoundingClientRect();
            var wideRectC = FindGroupSlot(host, groupCId).GetBoundingClientRect();
            Assert.True(wideRectA.Width > wideRectB.Width + 200);
            Assert.True(wideRectC.Height > wideRectB.Height + 150);

            // (a) Maximize active group (C), verify single full-viewport group & preserved tree shares, then restore.
            Assert.Same(tabC, shell.GetActiveVisibleTab());
            Assert.False(shell.IsActiveGroupMaximized);

            shell.ToggleMaximizeActiveGroupOnUi();
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.IsActiveGroupMaximized);
            var gridRoot = host.FindBySlot("nested-editor-grid");
            Assert.NotNull(gridRoot);
            Assert.Equal("true", gridRoot!.GetAttribute("data-maximized"));
            Assert.Equal("false", gridRoot.GetAttribute("data-degraded"));

            var maxGroups = host.FindAllBySlot("editor-group");
            var maxGroup = Assert.Single(maxGroups);
            Assert.Equal(groupCId, maxGroup.GetAttribute("data-group-id"));
            Assert.Empty(host.FindAllBySlot("editor-sash"));
            var maxRect = maxGroup.GetBoundingClientRect();
            Assert.InRange(maxRect.Width, 1185, 1205);
            Assert.InRange(maxRect.Height, 790, 805);

            // Stored shares must remain untouched while maximized.
            var whileMaxOuter = Assert.IsType<SplitLayoutNode>(shell.LayoutGridStateSnapshot.Root);
            var whileMaxInner = Assert.IsType<SplitLayoutNode>(whileMaxOuter.Second);
            Assert.Equal(0.68, whileMaxOuter.FirstShare, 3);
            Assert.Equal(0.32, whileMaxInner.FirstShare, 3);

            // Restore from maximize.
            shell.ToggleMaximizeActiveGroupOnUi();
            await ui.DrainUiAsync(host, shell);

            Assert.False(shell.IsActiveGroupMaximized);
            Assert.Equal("false", host.FindBySlot("nested-editor-grid")!.GetAttribute("data-maximized"));
            Assert.Equal(3, host.FindAllBySlot("editor-group").Count);
            Assert.Equal(2, host.FindAllBySlot("editor-sash").Count);

            // (b) Narrow viewport degradation (420 < 235 + 4 + 235 = 474), then widen back to 1200x800.
            host.Layout(420, 600);
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.IsNestedGridDegraded);
            Assert.Equal("true", host.FindBySlot("nested-editor-grid")!.GetAttribute("data-degraded"));
            var degradedGroup = Assert.Single(host.FindAllBySlot("editor-group"));
            Assert.Equal(groupCId, degradedGroup.GetAttribute("data-group-id"));
            Assert.Empty(host.FindAllBySlot("editor-sash"));

            // Stored FirstShare values must NEVER be overwritten during narrow degradation!
            var degradedOuter = Assert.IsType<SplitLayoutNode>(shell.LayoutGridStateSnapshot.Root);
            var degradedInner = Assert.IsType<SplitLayoutNode>(degradedOuter.Second);
            Assert.Equal(0.68, degradedOuter.FirstShare, 3);
            Assert.Equal(0.32, degradedInner.FirstShare, 3);

            // Widen back to 1200x800 -> full 3-group layout resumes with original 0.68 / 0.32 shares!
            host.Layout(1200, 800);
            await ui.DrainUiAsync(host, shell);

            Assert.False(shell.IsNestedGridDegraded);
            Assert.Equal("false", host.FindBySlot("nested-editor-grid")!.GetAttribute("data-degraded"));
            Assert.Equal(3, host.FindAllBySlot("editor-group").Count);
            Assert.Equal(2, host.FindAllBySlot("editor-sash").Count);

            var restoredOuter = Assert.IsType<SplitLayoutNode>(shell.LayoutGridStateSnapshot.Root);
            var restoredInner = Assert.IsType<SplitLayoutNode>(restoredOuter.Second);
            Assert.Equal(0.68, restoredOuter.FirstShare, 3);
            Assert.Equal(0.32, restoredInner.FirstShare, 3);

            var afterWidenA = FindGroupSlot(host, groupAId).GetBoundingClientRect();
            var afterWidenB = FindGroupSlot(host, groupBId).GetBoundingClientRect();
            var afterWidenC = FindGroupSlot(host, groupCId).GetBoundingClientRect();
            Assert.InRange(Math.Abs(afterWidenA.Width - wideRectA.Width), 0, 2.0);
            Assert.InRange(Math.Abs(afterWidenB.Height - wideRectB.Height), 0, 2.0);
            Assert.InRange(Math.Abs(afterWidenC.Height - wideRectC.Height), 0, 2.0);

            // (c) Double-click outer sash to equalize outer split to 0.5 while leaving inner split intact.
            var outerSash = host.FindAllBySlot("editor-sash")
                .Single(e => string.Equals(e.GetAttribute("data-split-id"), outerSplitId, StringComparison.Ordinal));
            var sashCenter = outerSash.GetBoundingClientRect().Center;
            host.ClickAt(sashCenter);
            host.ClickAt(sashCenter);
            await ui.DrainUiAsync(host, shell);

            var afterDoubleClickOuter = Assert.IsType<SplitLayoutNode>(shell.LayoutGridStateSnapshot.Root);
            var afterDoubleClickInner = Assert.IsType<SplitLayoutNode>(afterDoubleClickOuter.Second);
            Assert.Equal(0.5, afterDoubleClickOuter.FirstShare, 4);
            Assert.Equal(0.32, afterDoubleClickInner.FirstShare, 3);

            var eqRectA = FindGroupSlot(host, groupAId).GetBoundingClientRect();
            var eqRectB = FindGroupSlot(host, groupBId).GetBoundingClientRect();
            Assert.InRange(Math.Abs(eqRectA.Width - eqRectB.Width), 0, 4.0);

            // (d) EqualizeAllSplitsOnUi equalizes remaining nested splits to 0.5 as well.
            shell.EqualizeAllSplitsOnUi();
            await ui.DrainUiAsync(host, shell);

            var allEqOuter = Assert.IsType<SplitLayoutNode>(shell.LayoutGridStateSnapshot.Root);
            var allEqInner = Assert.IsType<SplitLayoutNode>(allEqOuter.Second);
            Assert.Equal(0.5, allEqOuter.FirstShare, 4);
            Assert.Equal(0.5, allEqInner.FirstShare, 4);

            var allEqB = FindGroupSlot(host, groupBId).GetBoundingClientRect();
            var allEqC = FindGroupSlot(host, groupCId).GetBoundingClientRect();
            Assert.InRange(Math.Abs(allEqB.Height - allEqC.Height), 0, 4.0);
            Assert.Empty(host.Diagnostics);

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 3. Full crash-recovery loop: RestoreDirty (dirty draft restored, disk untouched,
    //    nested layout tree restored, workspace directory never polluted).
    // -------------------------------------------------------------------------

    [Fact]
    public Task CrashRecovery_RestoreDirty_RestoresDraftAndNestedLayoutWithoutModifyingDisk() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var ws = CreateDirectory("ws-recovery-dirty");
            var profile = CreateDirectory("profile-recovery-dirty");
            var fileA = WriteWorkspaceFile(ws, "Alpha.cs", "const int Alpha = 1;\n");
            var fileB = WriteWorkspaceFile(ws, "Beta.cs", "const int Beta = 2;\n");
            var fileC = WriteWorkspaceFile(ws, "Gamma.cs", "const int Gamma = 3;\n");

            string expectedDirtyAlpha;

            // Session 1: create nested X(Alpha, Y(Beta, Gamma)), edit Alpha without saving, flush, close.
            using (var host1 = new ArcTestHost(1200, 800))
            {
                var shell1 = CreateWorkbench(ws, profile);
                shell1.InitializeLayoutTreeAndRecovery();
                host1.Mount(shell1.RenderNestedEditorGridOnUi());
                await ui.DrainUiAsync(host1, shell1);

                var (tabA, _, _, _, _, _) =
                    await BuildThreeGroupOrthogonalLayoutAsync(ui, host1, shell1, fileA, fileB, fileC);

                var outerSplit = Assert.IsType<SplitLayoutNode>(shell1.LayoutGridStateSnapshot.Root);
                shell1.ResizeSplitNestedOnUi(outerSplit.SplitId, 0.62);
                await ui.DrainUiAsync(host1, shell1);

                // Apply several sequential edits to Alpha so WorkingCopy.Version advances > 2.
                Assert.NotNull(tabA.View);
                tabA.View!.FocusEditor();
                host1.Frame();
                host1.TypeText("// draft ");
                host1.TypeText("rev2 ");
                host1.TypeText("rev3 ");
                await ui.DrainUiAsync(host1, shell1);

                Assert.True(tabA.Document.Dirty);
                expectedDirtyAlpha = tabA.Document.Text;
                Assert.StartsWith("// draft rev2 rev3 ", expectedDirtyAlpha);
                Assert.Equal("const int Alpha = 1;\n", File.ReadAllText(fileA));

                await shell1.FlushWorkspaceStateSnapshotAsync();
                await ui.DrainUiAsync(host1, shell1);

                // Recovery files live strictly in profile directory; workspace stays untouched.
                Assert.Equal(3, Directory.GetFileSystemEntries(ws).Length);
                Assert.True(File.Exists(shell1.RecoveryStore.GetManifestPath(shell1.RecoveryWorkspaceId)));

                host1.Dispose();
                await shell1.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }

            // Disk still holds original unmodified content before restart.
            Assert.Equal("const int Alpha = 1;\n", File.ReadAllText(fileA));

            // Session 2: fresh Workbench in same profile + workspace calls RestoreWorkspaceStateAsync.
            using (var host2 = new ArcTestHost(1200, 800))
            {
                var shell2 = CreateWorkbench(ws, profile);
                shell2.InitializeLayoutTreeAndRecovery();
                host2.Mount(shell2.RenderNestedEditorGridOnUi());
                await ui.DrainUiAsync(host2, shell2);

                var report = await shell2.RestoreWorkspaceStateAsync();
                await ui.DrainUiAsync(host2, shell2);

                Assert.NotNull(report);
                Assert.True(report!.ManifestFound);
                Assert.Empty(report.Warnings);

                var recovered = Assert.Single(report.Drafts);
                Assert.Equal(DraftRecoveryDisposition.RestoreDirty, recovered.Disposition);
                Assert.Equal(expectedDirtyAlpha, recovered.DraftText);

                // Nested 3-group layout and custom outer share restored.
                Assert.Equal(3, shell2.GroupCount);
                Assert.Equal(3, host2.FindAllBySlot("editor-group").Count);
                var restoredOuter = Assert.IsType<SplitLayoutNode>(shell2.LayoutGridStateSnapshot.Root);
                Assert.Equal(SplitAxis.Horizontal, restoredOuter.Axis);
                Assert.Equal(0.62, restoredOuter.FirstShare, 3);
                Assert.IsType<SplitLayoutNode>(restoredOuter.Second);

                // Restored Alpha session holds the dirty draft, while disk file remains unmodified!
                var restoredAlpha = shell2.FindOpenSessionByUri(CanonicalUri(fileA));
                Assert.NotNull(restoredAlpha);
                Assert.True(restoredAlpha!.Document.Dirty);
                Assert.Equal(expectedDirtyAlpha, restoredAlpha.Document.Text);
                Assert.Equal(expectedDirtyAlpha, restoredAlpha.Buffer.GetText());
                Assert.Equal("const int Alpha = 1;\n", File.ReadAllText(fileA));
                Assert.False(shell2.HasActiveRecoveryConflictComparison);
                Assert.Empty(host2.Diagnostics);

                host2.Dispose();
                await shell2.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        });

    // -------------------------------------------------------------------------
    // 4. Crash recovery: ConflictWithModifiedDisk preserves local draft, enters
    //    conflict comparison view, and NEVER overwrites disk.
    // -------------------------------------------------------------------------

    [Fact]
    public Task CrashRecovery_ConflictWithModifiedDisk_EntersComparisonPreservesDraftAndNeverOverwritesDisk() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var ws = CreateDirectory("ws-recovery-conflict");
            var profile = CreateDirectory("profile-recovery-conflict");
            var conflictFile = WriteWorkspaceFile(ws, "Conflict.cs", "line1\nbase-content\n");

            const string externalDiskText = "line1\nexternal-disk-change\n";
            string localDraftText;

            // Session 1: edit Conflict.cs -> flush -> close.
            using (var host1 = new ArcTestHost(1200, 800))
            {
                var shell1 = CreateWorkbench(ws, profile);
                shell1.InitializeLayoutTreeAndRecovery();
                host1.Mount(shell1.RenderNestedEditorGridOnUi());
                await ui.DrainUiAsync(host1, shell1);

                var tab = await OpenFileInActiveGroupAsync(ui, host1, shell1, conflictFile);
                Assert.NotNull(tab.View);
                tab.View!.FocusEditor();
                host1.Frame();
                host1.TypeText("// local-conflict-draft\n");
                await ui.DrainUiAsync(host1, shell1);

                localDraftText = tab.Document.Text;
                Assert.True(tab.Document.Dirty);
                await shell1.FlushWorkspaceStateSnapshotAsync();

                host1.Dispose();
                await shell1.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }

            // Simulate external modification to the file on disk while app was closed.
            File.WriteAllText(conflictFile, externalDiskText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            // Session 2: restore detects disk divergence -> ConflictWithModifiedDisk.
            using (var host2 = new ArcTestHost(1200, 800))
            {
                var shell2 = CreateWorkbench(ws, profile);
                shell2.InitializeLayoutTreeAndRecovery();
                host2.Mount(shell2.RenderNestedEditorGridOnUi());
                await ui.DrainUiAsync(host2, shell2);

                var report = await shell2.RestoreWorkspaceStateAsync();
                await ui.DrainUiAsync(host2, shell2);

                Assert.NotNull(report);
                Assert.True(report!.ManifestFound);

                var conflictItem = Assert.Single(report.Drafts);
                Assert.Equal(DraftRecoveryDisposition.ConflictWithModifiedDisk, conflictItem.Disposition);
                Assert.Equal(localDraftText, conflictItem.DraftText);
                Assert.Equal(externalDiskText, conflictItem.CurrentDiskText);

                // Workbench opens conflict comparison view, preserves dirty draft, and never overwrites disk.
                Assert.True(shell2.HasActiveRecoveryConflictComparison);
                Assert.Single(shell2.RecoveredConflictDrafts);
                Assert.Null(shell2.ActiveEditor);
                Assert.Equal(externalDiskText, File.ReadAllText(conflictFile));

                var session = shell2.FindOpenSessionByUri(CanonicalUri(conflictFile));
                Assert.NotNull(session);
                Assert.True(session!.Document.Dirty);
                Assert.Equal(localDraftText, session.Document.Text);
                Assert.Equal(localDraftText, session.Buffer.GetText());
                Assert.Empty(host2.Diagnostics);

                host2.Dispose();
                await shell2.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        });

    // -------------------------------------------------------------------------
    // 5. Crash recovery: MissingDiskRestoreAsUntitled preserves draft without
    //    recreating the deleted disk file.
    // -------------------------------------------------------------------------

    [Fact]
    public Task CrashRecovery_MissingDiskRestoreAsUntitled_PreservesDraftWithoutRecreatingDeletedFile() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var ws = CreateDirectory("ws-recovery-missing");
            var profile = CreateDirectory("profile-recovery-missing");
            var keepFile = WriteWorkspaceFile(ws, "Keep.cs", "class Keep {}\n");
            var missingFile = WriteWorkspaceFile(ws, "Vanished.cs", "class Vanished {}\n");

            string vanishedDraftText;

            // Session 1: open Keep.cs & Vanished.cs, edit Vanished.cs without saving, flush, close.
            using (var host1 = new ArcTestHost(1200, 800))
            {
                var shell1 = CreateWorkbench(ws, profile);
                shell1.InitializeLayoutTreeAndRecovery();
                host1.Mount(shell1.RenderNestedEditorGridOnUi());
                await ui.DrainUiAsync(host1, shell1);

                var keepTab = await OpenFileInActiveGroupAsync(ui, host1, shell1, keepFile);
                shell1.SplitTabNestedOnUi(keepTab, LayoutDropEdge.Right, move: false);
                await ui.DrainUiAsync(host1, shell1);

                var vanishedTab = await OpenFileInActiveGroupAsync(ui, host1, shell1, missingFile);
                Assert.NotNull(vanishedTab.View);
                vanishedTab.View!.FocusEditor();
                host1.Frame();
                host1.TypeText("// precious-unsaved-draft\n");
                await ui.DrainUiAsync(host1, shell1);

                vanishedDraftText = vanishedTab.Document.Text;
                Assert.True(vanishedTab.Document.Dirty);
                await shell1.FlushWorkspaceStateSnapshotAsync();

                host1.Dispose();
                await shell1.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }

            // Delete Vanished.cs from disk before restart.
            File.Delete(missingFile);
            Assert.False(File.Exists(missingFile));

            // Session 2: restore recovers Vanished.cs as an untitled dirty draft without recreating file on disk.
            using (var host2 = new ArcTestHost(1200, 800))
            {
                var shell2 = CreateWorkbench(ws, profile);
                shell2.InitializeLayoutTreeAndRecovery();
                host2.Mount(shell2.RenderNestedEditorGridOnUi());
                await ui.DrainUiAsync(host2, shell2);

                var report = await shell2.RestoreWorkspaceStateAsync();
                await ui.DrainUiAsync(host2, shell2);

                Assert.NotNull(report);
                Assert.True(report!.ManifestFound);

                var missingItem = Assert.Single(report.Drafts);
                Assert.Equal(DraftRecoveryDisposition.MissingDiskRestoreAsUntitled, missingItem.Disposition);
                Assert.Equal(vanishedDraftText, missingItem.DraftText);
                Assert.Equal(Path.GetFullPath(missingFile), Path.GetFullPath(missingItem.SuggestedPath!));

                Assert.Single(shell2.RecoveredUntitledDrafts);
                Assert.False(File.Exists(missingFile));

                var untitledSession = shell2.FindOpenSessionByUri(CanonicalUri(missingFile));
                Assert.NotNull(untitledSession);
                Assert.True(shell2.IsUntitledRecoverySession(untitledSession!));
                Assert.True(untitledSession.Document.Dirty);
                Assert.Equal(vanishedDraftText, untitledSession.Document.Text);
                Assert.Equal(vanishedDraftText, untitledSession.Buffer.GetText());

                // Existing file Keep.cs is also restored cleanly.
                var keepSession = shell2.FindOpenSessionByUri(CanonicalUri(keepFile));
                Assert.NotNull(keepSession);
                Assert.False(keepSession!.Document.Dirty);
                Assert.Equal("class Keep {}\n", keepSession.Document.Text);
                Assert.Empty(host2.Diagnostics);

                host2.Dispose();
                await shell2.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        });

    // -------------------------------------------------------------------------
    // 6. Crash recovery: after saving a restored dirty file (including multi-edit
    //    sessions with Revision > fresh WorkingCopy.Version), subsequent restarts
    //    must NOT falsely recover or trigger conflict diff!
    // -------------------------------------------------------------------------

    [Fact]
    public Task CrashRecovery_SavingRestoredDirtyFile_PreventsFalseRecoveryOnSubsequentRestart() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var ws = CreateDirectory("ws-recovery-saved");
            var profile = CreateDirectory("profile-recovery-saved");
            var savedFile = WriteWorkspaceFile(ws, "Saved.cs", "int value = 0;\n");
            var savedUri = CanonicalUri(savedFile);

            string savedDraftText;

            // Session 1: perform 5 distinct edits (WorkingCopy.Version advances to 6) -> flush -> crash.
            using (var host1 = new ArcTestHost(1200, 800))
            {
                var shell1 = CreateWorkbench(ws, profile);
                shell1.InitializeLayoutTreeAndRecovery();
                host1.Mount(shell1.RenderNestedEditorGridOnUi());
                await ui.DrainUiAsync(host1, shell1);

                var tab = await OpenFileInActiveGroupAsync(ui, host1, shell1, savedFile);
                Assert.NotNull(tab.View);
                tab.View!.FocusEditor();
                host1.Frame();
                for (int i = 1; i <= 5; i++)
                {
                    host1.TypeText($"//e{i}\n");
                    await ui.DrainUiAsync(host1, shell1);
                }

                savedDraftText = tab.Document.Text;
                Assert.True(tab.Document.Version >= 6);
                await shell1.FlushWorkspaceStateSnapshotAsync();

                host1.Dispose();
                await shell1.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }

            // Session 2: restore dirty draft -> save to disk -> crash WITHOUT explicit snapshot flush.
            using (var host2 = new ArcTestHost(1200, 800))
            {
                var shell2 = CreateWorkbench(ws, profile);
                shell2.InitializeLayoutTreeAndRecovery();
                host2.Mount(shell2.RenderNestedEditorGridOnUi());
                await ui.DrainUiAsync(host2, shell2);

                var report2 = await shell2.RestoreWorkspaceStateAsync();
                await ui.DrainUiAsync(host2, shell2);
                var restored = Assert.Single(report2!.Drafts);
                Assert.Equal(DraftRecoveryDisposition.RestoreDirty, restored.Disposition);

                bool didSave = await shell2.SaveDocumentFromExtensionAsync(savedUri, CancellationToken.None);
                Assert.True(didSave);
                await ui.DrainUiAsync(host2, shell2);
                await shell2.WaitForRecoverySchedulerIdleAsync();

                Assert.Equal(savedDraftText, File.ReadAllText(savedFile));
                var session2 = shell2.FindOpenSessionByUri(savedUri);
                Assert.NotNull(session2);
                Assert.False(session2!.Document.Dirty);

                host2.Dispose();
                await shell2.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }

            // Session 3: restart after save -> must NOT falsely recover or report conflict!
            using (var host3 = new ArcTestHost(1200, 800))
            {
                var shell3 = CreateWorkbench(ws, profile);
                shell3.InitializeLayoutTreeAndRecovery();
                host3.Mount(shell3.RenderNestedEditorGridOnUi());
                await ui.DrainUiAsync(host3, shell3);

                var report3 = await shell3.RestoreWorkspaceStateAsync();
                await ui.DrainUiAsync(host3, shell3);

                Assert.NotNull(report3);
                Assert.True(report3!.ManifestFound);
                Assert.Empty(report3.Drafts);
                Assert.False(shell3.HasActiveRecoveryConflictComparison);
                Assert.Empty(shell3.RecoveredConflictDrafts);
                Assert.Empty(shell3.RecoveredUntitledDrafts);

                var session3 = shell3.FindOpenSessionByUri(savedUri);
                Assert.NotNull(session3);
                Assert.False(session3!.Document.Dirty);
                Assert.Equal(savedDraftText, session3.Document.Text);

                // Also verify edit -> discard -> restart does not recover discarded draft.
                var tab3 = shell3.GetActiveVisibleTab();
                Assert.NotNull(tab3?.View);
                tab3!.View!.FocusEditor();
                host3.Frame();
                host3.TypeText("// to-be-discarded\n");
                await ui.DrainUiAsync(host3, shell3);
                await shell3.FlushWorkspaceStateSnapshotAsync();

                Assert.Equal(DocumentReleaseStatus.Released, shell3.CloseTabNestedOnUi(tab3, discard: true));
                await ui.DrainUiAsync(host3, shell3);
                await shell3.WaitForRecoverySchedulerIdleAsync();

                host3.Dispose();
                await shell3.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }

            // Session 4: restart after discard -> zero drafts recovered.
            using (var host4 = new ArcTestHost(1200, 800))
            {
                var shell4 = CreateWorkbench(ws, profile);
                shell4.InitializeLayoutTreeAndRecovery();
                host4.Mount(shell4.RenderNestedEditorGridOnUi());
                await ui.DrainUiAsync(host4, shell4);

                var report4 = await shell4.RestoreWorkspaceStateAsync();
                await ui.DrainUiAsync(host4, shell4);

                Assert.NotNull(report4);
                Assert.Empty(report4!.Drafts);
                Assert.False(shell4.HasActiveRecoveryConflictComparison);
                Assert.Equal(savedDraftText, File.ReadAllText(savedFile));
                Assert.Empty(host4.Diagnostics);

                host4.Dispose();
                await shell4.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        });

    // -------------------------------------------------------------------------
    // 7. Profile isolation & OnLayoutRecoveryWorkspaceChanged scope switching.
    // -------------------------------------------------------------------------

    [Fact]
    public Task RecoveryStore_IsolatesProfilesAndWorkspaces_AndWorkspaceSwitchUpdatesActiveScope() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var ws1 = CreateDirectory("ws-iso-1");
            var ws2 = CreateDirectory("ws-iso-2");
            var profileA = CreateDirectory("profile-iso-a");
            var profileB = CreateDirectory("profile-iso-b");
            var file1 = WriteWorkspaceFile(ws1, "One.cs", "int one = 1;\n");

            // Profile A saves a dirty draft for ws1.
            using (var hostA = new ArcTestHost(1000, 700))
            {
                var shellA = CreateWorkbench(ws1, profileA);
                shellA.InitializeLayoutTreeAndRecovery();
                hostA.Mount(shellA.RenderNestedEditorGridOnUi());
                await ui.DrainUiAsync(hostA, shellA);

                var tab = await OpenFileInActiveGroupAsync(ui, hostA, shellA, file1);
                tab.View!.FocusEditor();
                hostA.Frame();
                hostA.TypeText("// profile-a-only\n");
                await ui.DrainUiAsync(hostA, shellA);
                await shellA.FlushWorkspaceStateSnapshotAsync();

                var ws1Id = shellA.RecoveryWorkspaceId;
                shellA.OnLayoutRecoveryWorkspaceChanged(ws2);
                Assert.NotEqual(ws1Id, shellA.RecoveryWorkspaceId);

                shellA.DetachLayoutTreeAndRecoveryOnTeardown();
                // Idempotent second call must not throw.
                shellA.DetachLayoutTreeAndRecoveryOnTeardown();

                hostA.Dispose();
                await shellA.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }

            // Profile B on the same ws1 must NOT see Profile A's drafts.
            using (var hostB = new ArcTestHost(1000, 700))
            {
                var shellB = CreateWorkbench(ws1, profileB);
                shellB.InitializeLayoutTreeAndRecovery();
                hostB.Mount(shellB.RenderNestedEditorGridOnUi());
                await ui.DrainUiAsync(hostB, shellB);

                var reportB = await shellB.RestoreWorkspaceStateAsync();
                Assert.NotNull(reportB);
                Assert.False(reportB!.ManifestFound);
                Assert.Empty(reportB.Drafts);
                Assert.Empty(hostB.Diagnostics);

                hostB.Dispose();
                await shellB.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        });

    // -------------------------------------------------------------------------
    // Single UI thread test harness (matches WorkbenchTasksTests / WorkbenchDebugTests)
    // -------------------------------------------------------------------------

    private static Task RunOnSingleUiThreadAsync(Func<UiTestContext, Task> body)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var ui = new UiTestContext();
            try
            {
                var bodyTask = body(ui);
                ui.PumpContinuationsUntilDone(bodyTask);
                bodyTask.GetAwaiter().GetResult();
                done.SetResult();
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "AwA.Code.LayoutRecovery.UiTest",
        };
        thread.Start();
        return done.Task;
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

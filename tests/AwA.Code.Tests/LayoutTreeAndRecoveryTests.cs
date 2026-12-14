using System.Text;
using System.Text.Json;
using AwA.Code.Core.Layout;
using AwA.Code.Core.Recovery;

namespace AwA.Code.Tests;

public sealed class LayoutTreeAndRecoveryTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-layout-recovery-");

    public void Dispose()
    {
        try
        {
            if (tempRoot.Exists)
                tempRoot.Delete(recursive: true);
        }
        catch
        {
            // Best effort cleanup.
        }
    }

    private string PathIn(params string[] segments) => Path.Combine([tempRoot.FullName, .. segments]);

    // =========================================================================
    // A. Layout Tree Tests
    // =========================================================================

    [Fact]
    public void ThreeLevelOrthogonalSplitAndClosePreservesSiblingSubtreeAndViewState()
    {
        var initial = EditorGridState.CreateInitial("A");
        var docShared = EditorInputRef.Text("doc-shared", "file:///work/shared.cs");
        var docB = EditorInputRef.Text("doc-b", "file:///work/b.cs");

        // Open shared doc and doc-b in group A.
        var r1 = LayoutTreePlanner.Plan(initial, new OpenInputOperation(
            docShared, TargetGroupId: "A", AsPreview: false, InitialViewState: new EditorViewSnapshot(3, 1, 1), RequestedViewId: "vA1"));
        Assert.True(r1.IsAccepted);
        Assert.Equal(0, initial.Revision); // Input state remained immutable.
        Assert.Empty(initial.Views);

        var s1 = r1.NextState!;
        Assert.Equal(1, s1.Revision);

        var r2 = LayoutTreePlanner.Plan(s1, new OpenInputOperation(
            docB, TargetGroupId: "A", AsPreview: false, RequestedViewId: "vB1"));
        Assert.True(r2.IsAccepted);
        var s2 = r2.NextState!;

        // A splits right to B (moving vB1 to B): X(A, B)
        var r3 = LayoutTreePlanner.Plan(s2, new SplitGroupOperation(
            SourceViewId: "vB1", TargetGroupId: "A", Edge: LayoutDropEdge.Right, Move: true,
            RequestedGroupId: "B", RequestedSplitId: "sx"));
        Assert.True(r3.IsAccepted);
        var s3 = r3.NextState!;
        var rootX = Assert.IsType<SplitLayoutNode>(s3.Root);
        Assert.Equal(SplitAxis.Horizontal, rootX.Axis);
        Assert.Equal(new LeafLayoutNode("A"), rootX.First);
        Assert.Equal(new LeafLayoutNode("B"), rootX.Second);

        // B splits down to C by splitting shared doc from A (copying doc-shared into C): X(A, Y(B, C))
        var r4 = LayoutTreePlanner.Plan(s3, new SplitGroupOperation(
            SourceViewId: "vA1", TargetGroupId: "B", Edge: LayoutDropEdge.Bottom, Move: false,
            RequestedGroupId: "C", RequestedSplitId: "sy", RequestedViewId: "vC1"));
        Assert.True(r4.IsAccepted);
        var s4 = r4.NextState!;

        var topSplit = Assert.IsType<SplitLayoutNode>(s4.Root);
        Assert.Equal("sx", topSplit.SplitId);
        Assert.Equal(SplitAxis.Horizontal, topSplit.Axis);
        Assert.Equal(new LeafLayoutNode("A"), topSplit.First);

        var rightSplit = Assert.IsType<SplitLayoutNode>(topSplit.Second);
        Assert.Equal("sy", rightSplit.SplitId);
        Assert.Equal(SplitAxis.Vertical, rightSplit.Axis);
        Assert.Equal(new LeafLayoutNode("B"), rightSplit.First);
        Assert.Equal(new LeafLayoutNode("C"), rightSplit.Second);
        Assert.Equal(2, s4.GetDocumentReferenceCount("doc-shared"));

        // Update C's cursor and scroll independently from A.
        var cSnapshot = new EditorViewSnapshot(LineNumber: 42, Column: 9, TopLineNumber: 30);
        var r5 = LayoutTreePlanner.Plan(s4, new UpdateViewStateOperation("vC1", cSnapshot));
        Assert.True(r5.IsAccepted);
        var s5 = r5.NextState!;
        Assert.Equal(cSnapshot, s5.Views["vC1"].ViewState);
        Assert.Equal(new EditorViewSnapshot(3, 1, 1), s5.Views["vA1"].ViewState);

        // Close A -> tree collapses to Y(B, C); C's view state and doc-shared remain intact.
        var r6 = LayoutTreePlanner.Plan(s5, new CloseGroupOperation("A"));
        Assert.True(r6.IsAccepted);
        var s6 = r6.NextState!;
        var remainingRoot = Assert.IsType<SplitLayoutNode>(s6.Root);
        Assert.Equal("sy", remainingRoot.SplitId);
        Assert.Equal(SplitAxis.Vertical, remainingRoot.Axis);
        Assert.Equal(new LeafLayoutNode("B"), remainingRoot.First);
        Assert.Equal(new LeafLayoutNode("C"), remainingRoot.Second);

        Assert.Empty(r6.Effects!.LastReferenceDocuments); // doc-shared still held by C!
        Assert.Equal(1, r6.Effects.RemainingDocumentReferenceCounts["doc-shared"]);
        Assert.Equal(cSnapshot, s6.Views["vC1"].ViewState);
        Assert.Equal("vC1", s6.Groups["C"].SelectedViewId);
        Assert.Empty(LayoutTreeValidator.Validate(s6));

        // Now close C's view of doc-shared -> doc-shared loses its last reference!
        var r7 = LayoutTreePlanner.Plan(s6, new CloseViewOperation("vC1"));
        Assert.True(r7.IsAccepted);
        Assert.Equal(["doc-shared"], r7.Effects!.LastReferenceDocuments);
        Assert.Equal(0, r7.Effects.RemainingDocumentReferenceCounts["doc-shared"]);
        Assert.Equal(new LeafLayoutNode("B"), r7.NextState!.Root);
        Assert.Empty(LayoutTreeValidator.Validate(r7.NextState));
    }

    [Fact]
    public void SplitMoveEmptyingSourceGroupPromotesSiblingWithoutDeletingNewGroup()
    {
        var s = EditorGridState.CreateInitial("A");
        s = MustAccept(LayoutTreePlanner.Plan(s, new OpenInputOperation(
            EditorInputRef.Text("d1", "file:///d1.cs"), "A", InitialViewState: new EditorViewSnapshot(15, 4, 10), RequestedViewId: "v1")));
        s = MustAccept(LayoutTreePlanner.Plan(s, new OpenInputOperation(
            EditorInputRef.Text("d2", "file:///d2.cs"), "A", RequestedViewId: "v2")));

        // Split v2 into B -> X(A:[v1], B:[v2])
        s = MustAccept(LayoutTreePlanner.Plan(s, new SplitGroupOperation("v2", "A", LayoutDropEdge.Right, Move: true, RequestedGroupId: "B", RequestedSplitId: "s1")));
        Assert.Single(s.Groups["A"].OrderedViewIds);
        Assert.Single(s.Groups["B"].OrderedViewIds);

        // Move sole view v1 from A onto bottom edge of B -> must collapse A and keep Y(B, C)!
        var splitResult = LayoutTreePlanner.Plan(s, new SplitGroupOperation(
            SourceViewId: "v1", TargetGroupId: "B", Edge: LayoutDropEdge.Bottom, Move: true,
            RequestedGroupId: "C", RequestedSplitId: "s2"));
        Assert.True(splitResult.IsAccepted);
        var next = splitResult.NextState!;

        var root = Assert.IsType<SplitLayoutNode>(next.Root);
        Assert.Equal("s2", root.SplitId);
        Assert.Equal(SplitAxis.Vertical, root.Axis);
        Assert.Equal(new LeafLayoutNode("B"), root.First);
        Assert.Equal(new LeafLayoutNode("C"), root.Second);
        Assert.False(next.Groups.ContainsKey("A"));
        Assert.Equal(["A"], splitResult.Effects!.ClosedGroupIds);
        Assert.Equal("C", next.ActiveGroupId);
        Assert.Equal(["v1"], next.Groups["C"].OrderedViewIds);
        Assert.Equal(new EditorViewSnapshot(15, 4, 10), next.Views["v1"].ViewState);
        Assert.Empty(LayoutTreeValidator.Validate(next));

        // Drag sole tab of C onto C's own right edge with Move=true -> duplicates view instead of deleting C!
        var selfEdge = LayoutTreePlanner.Plan(next, new SplitGroupOperation("v1", "C", LayoutDropEdge.Right, Move: true, RequestedGroupId: "D"));
        Assert.True(selfEdge.IsAccepted);
        Assert.True(selfEdge.NextState!.Groups.ContainsKey("C"));
        Assert.True(selfEdge.NextState.Groups.ContainsKey("D"));
        Assert.Equal(2, selfEdge.NextState.GetDocumentReferenceCount("d1"));
        Assert.Empty(LayoutTreeValidator.Validate(selfEdge.NextState));

        // Non-splittable custom input rejects duplication split, allows move split when source has > 1 tabs.
        var customInput = EditorInputRef.Custom("awacode.settings", "settings://user", isSplittable: false);
        var withCustom = MustAccept(LayoutTreePlanner.Plan(EditorGridState.CreateInitial("G"),
            new OpenInputOperation(customInput, "G", RequestedViewId: "vc")));
        var rejectDup = LayoutTreePlanner.Plan(withCustom, new SplitGroupOperation("vc", "G", LayoutDropEdge.Right, Move: false));
        Assert.False(rejectDup.IsAccepted);
        Assert.Contains("cannot be duplicated", rejectDup.RejectionReason, StringComparison.OrdinalIgnoreCase);

        var withSecond = MustAccept(LayoutTreePlanner.Plan(withCustom,
            new OpenInputOperation(EditorInputRef.Text("dt", "file:///t.cs"), "G", RequestedViewId: "vt")));
        var allowMove = LayoutTreePlanner.Plan(withSecond, new SplitGroupOperation("vc", "G", LayoutDropEdge.Right, Move: true));
        Assert.True(allowMove.IsAccepted);
        Assert.Empty(LayoutTreeValidator.Validate(allowMove.NextState!));
    }

    [Fact]
    public void PreviewSlotReplacementDirtyProtectionPinningAndInputEquivalence()
    {
        // Canonical EditorInputRef equivalence checks.
        var uriA = new EditorInputRef(EditorInputKind.Text, DocumentId: null, ResourceUri: "FILE:///work/sub/../app.cs");
        var uriB = new EditorInputRef(EditorInputKind.Text, DocumentId: null, ResourceUri: "file:///work/app.cs");
        Assert.Equal(uriA, uriB);
        Assert.Equal(uriA.GetHashCode(), uriB.GetHashCode());

        var textInput = EditorInputRef.Text("doc-1", "file:///work/a.cs");
        var textSameDocDifferentUri = EditorInputRef.Text("doc-1", "file:///work/renamed-a.cs");
        var diffInput = EditorInputRef.Diff("doc-1", "git:///work/a.cs?HEAD", "file:///work/a.cs");
        Assert.Equal(textInput, textSameDocDifferentUri);
        Assert.NotEqual(textInput, diffInput);

        var s = EditorGridState.CreateInitial("g1");

        // 1. Single-click open as preview.
        var r1 = LayoutTreePlanner.Plan(s, new OpenInputOperation(textInput, "g1", AsPreview: true, RequestedViewId: "v1"));
        s = MustAccept(r1);
        Assert.Equal("v1", s.Groups["g1"].PreviewViewId);
        Assert.False(s.Views["v1"].IsPinned);

        // 2. Single-click another file replaces clean preview in-place.
        var r2 = LayoutTreePlanner.Plan(s, new OpenInputOperation(
            EditorInputRef.Text("doc-2", "file:///work/b.cs"), "g1", AsPreview: true, IsCurrentPreviewDirty: false, RequestedViewId: "v2"));
        s = MustAccept(r2);
        Assert.Equal(["v1"], r2.Effects!.ReplacedPreviewViewIds);
        Assert.Equal(["doc-1"], r2.Effects.LastReferenceDocuments);
        Assert.Equal(["v2"], s.Groups["g1"].OrderedViewIds);
        Assert.Equal("v2", s.Groups["g1"].PreviewViewId);

        // 3. Single-click third file while current preview is DIRTY -> auto-pins v2 so dirty content is never dropped!
        var r3 = LayoutTreePlanner.Plan(s, new OpenInputOperation(
            EditorInputRef.Text("doc-3", "file:///work/c.cs"), "g1", AsPreview: true, IsCurrentPreviewDirty: true, RequestedViewId: "v3"));
        s = MustAccept(r3);
        Assert.Empty(r3.Effects!.ReplacedPreviewViewIds);
        Assert.True(s.Views["v2"].IsPinned);
        Assert.False(s.Views["v3"].IsPinned);
        Assert.Equal("v3", s.Groups["g1"].PreviewViewId);
        Assert.Equal(["v2", "v3"], s.Groups["g1"].OrderedViewIds);

        // 4. Double-clicking existing preview (AsPreview=false) activates and pins it, clearing PreviewViewId.
        var r4 = LayoutTreePlanner.Plan(s, new OpenInputOperation(
            EditorInputRef.Text("doc-3", "FILE:///work/c.cs"), "g1", AsPreview: false));
        s = MustAccept(r4);
        Assert.Equal(2, s.Groups["g1"].OrderedViewIds.Count); // Deduplicated!
        Assert.True(s.Views["v3"].IsPinned);
        Assert.Null(s.Groups["g1"].PreviewViewId);

        // 5. Open doc-4 as preview, then PinView (simulating user edit) clears PreviewViewId.
        s = MustAccept(LayoutTreePlanner.Plan(s, new OpenInputOperation(
            EditorInputRef.Text("doc-4", "file:///work/d.cs"), "g1", AsPreview: true, RequestedViewId: "v4")));
        Assert.Equal("v4", s.Groups["g1"].PreviewViewId);
        s = MustAccept(LayoutTreePlanner.Plan(s, new PinViewOperation("v4")));
        Assert.Null(s.Groups["g1"].PreviewViewId);
        Assert.True(s.Views["v4"].IsPinned);

        // 6. Diff input for same document coexists in same group with Text input.
        s = MustAccept(LayoutTreePlanner.Plan(s, new OpenInputOperation(
            EditorInputRef.Text("doc-1", "file:///work/a.cs"), "g1", AsPreview: false, RequestedViewId: "vText1")));
        s = MustAccept(LayoutTreePlanner.Plan(s, new OpenInputOperation(
            diffInput, "g1", AsPreview: false, RequestedViewId: "vDiff1")));
        Assert.Equal(2, s.GetDocumentReferenceCount("doc-1"));
        Assert.Empty(LayoutTreeValidator.Validate(s));
    }

    [Fact]
    public void ReorderInGroupAndCrossGroupMoveDeduplicationPreservesDocumentReferences()
    {
        var s = EditorGridState.CreateInitial("g1");
        var d1 = EditorInputRef.Text("doc-1", "file:///1.cs");
        var d2 = EditorInputRef.Text("doc-2", "file:///2.cs");
        var d3 = EditorInputRef.Text("doc-3", "file:///3.cs");

        s = MustAccept(LayoutTreePlanner.Plan(s, new OpenInputOperation(d1, "g1", RequestedViewId: "v1")));
        s = MustAccept(LayoutTreePlanner.Plan(s, new OpenInputOperation(d2, "g1", RequestedViewId: "v2")));
        s = MustAccept(LayoutTreePlanner.Plan(s, new OpenInputOperation(d3, "g1", RequestedViewId: "v3")));

        // Same-index reorder is rejected (no-op not committed).
        Assert.False(LayoutTreePlanner.Plan(s, new ReorderViewInGroupOperation("g1", "v2", 1)).IsAccepted);
        Assert.False(LayoutTreePlanner.Plan(s, new ReorderViewInGroupOperation("g1", "v2", 5)).IsAccepted);

        // Move v3 to index 0 -> [v3, v1, v2].
        s = MustAccept(LayoutTreePlanner.Plan(s, new ReorderViewInGroupOperation("g1", "v3", 0)));
        Assert.Equal(["v3", "v1", "v2"], s.Groups["g1"].OrderedViewIds);

        // Split doc-1 into g2 (creating v1Copy in g2).
        s = MustAccept(LayoutTreePlanner.Plan(s, new SplitGroupOperation("v1", "g1", LayoutDropEdge.Right, Move: false, RequestedGroupId: "g2", RequestedViewId: "v1Copy")));
        Assert.Equal(2, s.GetDocumentReferenceCount("doc-1"));

        // Move v2 from g1 into g2 at index 0 -> preserves ViewId "v2".
        s = MustAccept(LayoutTreePlanner.Plan(s, new MoveViewToGroupOperation("v2", "g2", TargetIndex: 0)));
        Assert.Equal(["v2", "v1Copy"], s.Groups["g2"].OrderedViewIds);
        Assert.Equal("v2", s.Groups["g2"].SelectedViewId);

        // Move v1 (doc-1) from g1 into g2 where v1Copy (doc-1) already exists -> deduplicates without losing doc-1 reference!
        var dedupMove = LayoutTreePlanner.Plan(s, new MoveViewToGroupOperation("v1", "g2"));
        Assert.True(dedupMove.IsAccepted);
        var next = dedupMove.NextState!;
        Assert.Equal(["v1"], dedupMove.Effects!.ClosedViewIds);
        Assert.Empty(dedupMove.Effects.LastReferenceDocuments);
        Assert.Equal(1, dedupMove.Effects.RemainingDocumentReferenceCounts["doc-1"]);
        Assert.Equal("v1Copy", next.Groups["g2"].SelectedViewId);
        Assert.Equal(["v3"], next.Groups["g1"].OrderedViewIds);
        Assert.Empty(LayoutTreeValidator.Validate(next));
    }

    [Fact]
    public void MruFocusRestorationMaximizeProjectionAndRestore()
    {
        var s = EditorGridState.CreateInitial("A");
        s = MustAccept(LayoutTreePlanner.Plan(s, new OpenInputOperation(EditorInputRef.Text("d1"), "A", RequestedViewId: "v1")));
        s = MustAccept(LayoutTreePlanner.Plan(s, new OpenInputOperation(EditorInputRef.Text("d2"), "A", RequestedViewId: "v2")));
        s = MustAccept(LayoutTreePlanner.Plan(s, new OpenInputOperation(EditorInputRef.Text("d3"), "A", RequestedViewId: "v3")));

        // Visit v1 then v3 -> MRU is [v3, v1, v2]. Closing v3 must focus v1 (MRU), not v2!
        s = MustAccept(LayoutTreePlanner.Plan(s, new SelectViewOperation("v1")));
        s = MustAccept(LayoutTreePlanner.Plan(s, new SelectViewOperation("v3")));
        s = MustAccept(LayoutTreePlanner.Plan(s, new CloseViewOperation("v3")));
        Assert.Equal("v1", s.Groups["A"].SelectedViewId);
        Assert.Equal(["v1", "v2"], s.Groups["A"].MruViewIds);

        // Build X(A, B) with non-default share 0.35, then maximize B and restore.
        s = MustAccept(LayoutTreePlanner.Plan(s, new SplitGroupOperation("v2", "A", LayoutDropEdge.Right, Move: true, RequestedGroupId: "B", RequestedSplitId: "s1")));
        s = MustAccept(LayoutTreePlanner.Plan(s, new ResizeSplitOperation("s1", 0.35)));

        var maxRes = LayoutTreePlanner.Plan(s, new ToggleMaximizeGroupOperation("B"));
        Assert.True(maxRes.IsAccepted);
        var maximized = maxRes.NextState!;
        Assert.Equal("B", maximized.MaximizedGroupId);
        Assert.Equal("B", maximized.ActiveGroupId);

        // Tree is completely intact underneath the maximize projection.
        var storedSplit = Assert.IsType<SplitLayoutNode>(maximized.Root);
        Assert.Equal(0.35, storedSplit.FirstShare);

        var solvedMax = LayoutSizeSolver.Solve(maximized, new LayoutBounds(1200, 800));
        Assert.True(solvedMax.IsMaximizedProjection);
        Assert.False(solvedMax.DegradedToActiveLeaf);
        Assert.Single(solvedMax.LeafRects);
        Assert.Equal(new LayoutRect(0, 0, 1200, 800), solvedMax.LeafRects["B"]);
        Assert.Empty(solvedMax.Sashes);

        // Toggle maximize again restores full tree without altering splits or views.
        var restored = MustAccept(LayoutTreePlanner.Plan(maximized, new ToggleMaximizeGroupOperation("B")));
        Assert.Null(restored.MaximizedGroupId);
        var solvedFull = LayoutSizeSolver.Solve(restored, new LayoutBounds(1200, 800));
        Assert.False(solvedFull.IsMaximizedProjection);
        Assert.Equal(2, solvedFull.LeafRects.Count);
        Assert.Single(solvedFull.Sashes);
        Assert.Equal(0.35, solvedFull.Sashes[0].StoredFirstShare);
    }

    [Fact]
    public void SizeSolverZeroGapsNarrowDegradationPreservesSharesAndEnforcesBoundsAndDepthLimits()
    {
        // Build X(A, Y(B, C)) with custom shares 0.33 and 0.67.
        var s = EditorGridState.CreateInitial("A");
        s = MustAccept(LayoutTreePlanner.Plan(s, new OpenInputOperation(EditorInputRef.Text("d1"), "A", RequestedViewId: "v1")));
        s = MustAccept(LayoutTreePlanner.Plan(s, new SplitGroupOperation("v1", "A", LayoutDropEdge.Right, Move: false, RequestedGroupId: "B", RequestedSplitId: "sx", RequestedViewId: "v2")));
        s = MustAccept(LayoutTreePlanner.Plan(s, new SplitGroupOperation("v2", "B", LayoutDropEdge.Bottom, Move: false, RequestedGroupId: "C", RequestedSplitId: "sy", RequestedViewId: "v3")));
        s = MustAccept(LayoutTreePlanner.Plan(s, new ResizeSplitOperation("sx", 0.33)));
        s = MustAccept(LayoutTreePlanner.Plan(s, new ResizeSplitOperation("sy", 0.67)));

        // Reject invalid shares.
        Assert.False(LayoutTreePlanner.Plan(s, new ResizeSplitOperation("sx", 0.0)).IsAccepted);
        Assert.False(LayoutTreePlanner.Plan(s, new ResizeSplitOperation("sx", 1.0)).IsAccepted);
        Assert.False(LayoutTreePlanner.Plan(s, new ResizeSplitOperation("sx", double.NaN)).IsAccepted);

        // Minimum size of X(A, Y(B, C)) with defaults (235x156, sash=4):
        // minW = 235 + 4 + 235 = 474, minH = max(156, 156 + 4 + 156) = 316.
        var minSize = LayoutSizeSolver.ComputeMinimumSize(s.Root);
        Assert.Equal(474, minSize.Width);
        Assert.Equal(316, minSize.Height);

        // Odd container dimensions: verify zero 1px gaps and exact area conservation.
        var solved = LayoutSizeSolver.Solve(s, new LayoutBounds(1001, 603));
        Assert.False(solved.DegradedToActiveLeaf);
        Assert.Equal(3, solved.LeafRects.Count);
        Assert.Equal(2, solved.Sashes.Count);

        var rectA = solved.LeafRects["A"];
        var rectB = solved.LeafRects["B"];
        var rectC = solved.LeafRects["C"];
        var sashX = solved.Sashes.Single(x => x.SplitId == "sx").Bounds;
        var sashY = solved.Sashes.Single(x => x.SplitId == "sy").Bounds;

        Assert.Equal(rectA.Right, sashX.X);
        Assert.Equal(sashX.Right, rectB.X);
        Assert.Equal(sashX.Right, rectC.X);
        Assert.Equal(1001, rectB.Right);
        Assert.Equal(rectB.Bottom, sashY.Y);
        Assert.Equal(sashY.Bottom, rectC.Y);
        Assert.Equal(603, rectC.Bottom);
        AssertLayoutGeometryInvariants(solved, LayoutSizeOptions.Default);

        // Narrow window triggers degradation to active leaf (C) WITHOUT overwriting user FirstShare values!
        var narrow = LayoutSizeSolver.Solve(s, new LayoutBounds(400, 250));
        Assert.True(narrow.DegradedToActiveLeaf);
        Assert.Single(narrow.LeafRects);
        Assert.Equal(new LayoutRect(0, 0, 400, 250), narrow.LeafRects["C"]);
        Assert.Empty(narrow.Sashes);

        // Verify stored shares are untouched and widening restores them.
        Assert.Equal(0.33, s.Root.FindSplit("sx")!.FirstShare);
        Assert.Equal(0.67, s.Root.FindSplit("sy")!.FirstShare);
        var widened = LayoutSizeSolver.Solve(s, new LayoutBounds(1200, 800));
        Assert.False(widened.DegradedToActiveLeaf);
        Assert.Equal(0.33, widened.Sashes.Single(x => x.SplitId == "sx").StoredFirstShare);
        Assert.Equal(0.67, widened.Sashes.Single(x => x.SplitId == "sy").StoredFirstShare);

        // EqualizeSplit resets share to 0.5.
        var equalized = MustAccept(LayoutTreePlanner.Plan(s, new EqualizeSplitOperation("sx")));
        Assert.Equal(0.5, equalized.Root.FindSplit("sx")!.FirstShare);

        // Reject split when container bounds cannot fit minimum leaf sizes.
        var tightSplit = LayoutTreePlanner.Plan(
            s,
            new SplitGroupOperation("v3", "C", LayoutDropEdge.Right, Move: false),
            new LayoutBounds(600, 500)); // Needs 235+4+235+4+235 = 713 width!
        Assert.False(tightSplit.IsAccepted);
        Assert.Contains("cannot fit minimum required size", tightSplit.RejectionReason, StringComparison.OrdinalIgnoreCase);

        // Enforce maximum depth 32 (depth 32 succeeds, depth 33 rejected).
        var deep = EditorGridState.CreateInitial("g1");
        deep = MustAccept(LayoutTreePlanner.Plan(deep, new OpenInputOperation(EditorInputRef.Text("d-deep"), "g1", RequestedViewId: "vd1")));
        string currentGroup = "g1";
        string currentView = "vd1";
        for (int depth = 2; depth <= LayoutTreePlanner.DefaultMaxDepth; depth++)
        {
            var step = LayoutTreePlanner.Plan(deep, new SplitGroupOperation(currentView, currentGroup, LayoutDropEdge.Right, Move: false));
            Assert.True(step.IsAccepted, $"Expected split at depth {depth} to succeed, got: {step.RejectionReason}");
            deep = step.NextState!;
            currentGroup = step.Effects!.CreatedGroupId!;
            currentView = step.Effects.CreatedViewId!;
        }
        Assert.Equal(LayoutTreePlanner.DefaultMaxDepth, deep.Root.GetDepth());

        var overDeep = LayoutTreePlanner.Plan(deep, new SplitGroupOperation(currentView, currentGroup, LayoutDropEdge.Right, Move: false));
        Assert.False(overDeep.IsAccepted);
        Assert.Contains("exceeds maximum depth 32", overDeep.RejectionReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SerializerRoundTripAndCorruptionOrExcessDepthRepair()
    {
        // 1. Clean round-trip with nested X(A, Y(B, C)), Text + Diff + Custom views, preview, and ViewState.
        var s = EditorGridState.CreateInitial("A");
        s = MustAccept(LayoutTreePlanner.Plan(s, new OpenInputOperation(
            EditorInputRef.Text("d1", "file:///work/a.cs"), "A", AsPreview: false,
            InitialViewState: new EditorViewSnapshot(12, 5, 4), RequestedViewId: "v1")));
        s = MustAccept(LayoutTreePlanner.Plan(s, new OpenInputOperation(
            EditorInputRef.Diff("d1", "git:///work/a.cs?HEAD", "file:///work/a.cs"), "A", AsPreview: true, RequestedViewId: "v2")));
        s = MustAccept(LayoutTreePlanner.Plan(s, new SplitGroupOperation("v1", "A", LayoutDropEdge.Right, Move: false, RequestedGroupId: "B", RequestedSplitId: "s1", RequestedViewId: "v3")));
        s = MustAccept(LayoutTreePlanner.Plan(s, new SplitGroupOperation("v3", "B", LayoutDropEdge.Bottom, Move: false, RequestedGroupId: "C", RequestedSplitId: "s2", RequestedViewId: "v4")));
        s = MustAccept(LayoutTreePlanner.Plan(s, new ResizeSplitOperation("s1", 0.6)));
        s = MustAccept(LayoutTreePlanner.Plan(s, new ResizeSplitOperation("s2", 0.4)));

        var json = LayoutTreeSerializer.Serialize(s, indented: true);
        Assert.Contains("\"axis\": \"x\"", json);
        Assert.Contains("\"axis\": \"y\"", json);

        Assert.True(LayoutTreeSerializer.TryDeserialize(json, out var roundTripped, out var warnings));
        Assert.Empty(warnings);
        Assert.Empty(LayoutTreeValidator.Validate(roundTripped));
        Assert.Equal(s.Revision, roundTripped.Revision);
        Assert.Equal(s.ActiveGroupId, roundTripped.ActiveGroupId);
        Assert.Equal(s.Root, roundTripped.Root);
        Assert.Equal(s.Views["v1"], roundTripped.Views["v1"]);
        Assert.Equal(s.Views["v2"], roundTripped.Views["v2"]);
        Assert.Equal("v2", roundTripped.Groups["A"].PreviewViewId);

        // 2. Total corruption -> returns false, falls back to single empty group with warnings.
        Assert.False(LayoutTreeSerializer.TryDeserialize("{not valid json", out var fallback1, out var warn1));
        Assert.NotEmpty(warn1);
        Assert.Single(fallback1.Groups);
        Assert.Empty(fallback1.Views);
        Assert.Empty(LayoutTreeValidator.Validate(fallback1));

        // 3. Unsupported schema version -> returns false, falls back to single empty group with warnings.
        Assert.False(LayoutTreeSerializer.TryDeserialize("""{"schemaVersion":99,"tree":{"group":"g1"}}""", out var fallback2, out var warn2));
        Assert.Contains(warn2, w => w.Contains("Unsupported layout schemaVersion 99", StringComparison.Ordinal));
        Assert.Single(fallback2.Groups);
        Assert.Empty(LayoutTreeValidator.Validate(fallback2));

        // 4. Partial corruption: bad share, broken second branch, dangling view, orphaned group -> safely collapses into nearest valid group!
        const string partialCorrupt = """
        {
          "schemaVersion": 1,
          "revision": 7,
          "activeGroupId": "missing-active",
          "maximizedGroupId": "missing-max",
          "tree": {
            "split": "s1",
            "axis": "x",
            "firstShare": 1.5,
            "first": { "group": "good" },
            "second": { "brokenNode": 123 }
          },
          "groups": [
            { "groupId": "good", "orderedViewIds": ["v1", "dangling-view"], "selectedViewId": "dangling-view", "previewViewId": null, "mruViewIds": ["v1"] },
            { "groupId": "orphaned", "orderedViewIds": ["v2"], "selectedViewId": "v2", "previewViewId": null, "mruViewIds": ["v2"] }
          ],
          "views": [
            { "viewId": "v1", "isPinned": true, "input": { "kind": "text", "documentId": "doc-1", "resourceUri": "file:///a.cs" }, "viewState": { "lineNumber": 5, "column": 2, "topLineNumber": 1 } },
            { "viewId": "v2", "isPinned": true, "input": { "kind": "text", "documentId": "doc-2", "resourceUri": "file:///b.cs" }, "viewState": null }
          ]
        }
        """;
        Assert.True(LayoutTreeSerializer.TryDeserialize(partialCorrupt, out var repaired, out var repairWarnings));
        Assert.NotEmpty(repairWarnings);
        Assert.Empty(LayoutTreeValidator.Validate(repaired));
        Assert.Equal(new LeafLayoutNode("good"), repaired.Root);
        Assert.Equal("good", repaired.ActiveGroupId);
        Assert.Null(repaired.MaximizedGroupId);
        Assert.Contains("v1", repaired.Groups["good"].OrderedViewIds);
        Assert.Contains("v2", repaired.Groups["good"].OrderedViewIds); // Salvaged from orphaned group!

        // 5. Over-deep tree (depth 36 > 32) collapses cleanly to depth <= 32 while preserving views.
        var overDeepJson = BuildSyntheticDeepTreeJson(depth: 36);
        Assert.True(LayoutTreeSerializer.TryDeserialize(overDeepJson, out var collapsedDeep, out var deepWarnings));
        Assert.Contains(deepWarnings, w => w.Contains("exceeded maximum depth 32", StringComparison.OrdinalIgnoreCase));
        Assert.True(collapsedDeep.Root.GetDepth() <= LayoutTreePlanner.DefaultMaxDepth);
        Assert.Equal(36, collapsedDeep.Views.Count); // All 36 views salvaged!
        Assert.Empty(LayoutTreeValidator.Validate(collapsedDeep));
    }

    [Fact]
    public void Randomized500StepOperationSequencePreservesAllLayoutAndSolverInvariants()
    {
        var rng = new Random(20260401);
        var planner = new LayoutTreePlanner();
        var state = EditorGridState.CreateInitial("g1");

        string[] docPool = ["doc-1", "doc-2", "doc-3", "doc-4", "doc-5", "doc-6", "doc-7", "doc-8"];
        int acceptedCount = 0;

        for (int step = 0; step < 500; step++)
        {
            var prevRevision = state.Revision;
            var prevViewCount = state.Views.Count;
            var prevGroupCount = state.Groups.Count;
            var prevDocCounts = state.GetDocumentReferenceCounts();

            LayoutOperation op = GenerateRandomOperation(rng, state, docPool);
            LayoutBounds? opBounds = rng.Next(4) == 0 ? new LayoutBounds(1600, 1000) : null;

            var result = planner.PlanOperation(state, op, opBounds);

            // Immutability check on input state.
            Assert.Equal(prevRevision, state.Revision);
            Assert.Equal(prevViewCount, state.Views.Count);
            Assert.Equal(prevGroupCount, state.Groups.Count);

            if (!result.IsAccepted)
            {
                Assert.False(string.IsNullOrWhiteSpace(result.RejectionReason));
                continue;
            }

            acceptedCount++;
            var next = result.NextState!;
            var effects = result.Effects!;
            Assert.Equal(prevRevision + 1, next.Revision);

            // Structural invariant validation.
            var violations = LayoutTreeValidator.Validate(next);
            Assert.True(violations.Count == 0, $"Step {step} ({op.GetType().Name}) violated invariants: {string.Join("; ", violations)}");

            // Document reference count & LastReferenceDocuments verification.
            var nextDocCounts = next.GetDocumentReferenceCounts();
            foreach (var docId in effects.LastReferenceDocuments)
            {
                Assert.True(prevDocCounts.TryGetValue(docId, out int before) && before > 0);
                Assert.Equal(0, nextDocCounts.TryGetValue(docId, out int after) ? after : 0);
            }
            foreach (var (docId, before) in prevDocCounts)
            {
                int after = nextDocCounts.TryGetValue(docId, out int c) ? c : 0;
                if (before > 0 && after == 0)
                    Assert.Contains(docId, effects.LastReferenceDocuments);
            }

            // Solver geometry & area conservation verification on fitting bounds.
            var minSize = LayoutSizeSolver.ComputeMinimumSize(next.Root);
            var fitBounds = new LayoutBounds(minSize.Width + 321, minSize.Height + 217);
            var solvedFit = LayoutSizeSolver.Solve(next, fitBounds);
            Assert.False(solvedFit.DegradedToActiveLeaf);
            AssertLayoutGeometryInvariants(solvedFit, LayoutSizeOptions.Default);

            // Narrow bounds degradation verification (must never crash or produce negative sizes).
            if (next.MaximizedGroupId is null && next.Groups.Count > 1)
            {
                var solvedNarrow = LayoutSizeSolver.Solve(next, new LayoutBounds(200, 120));
                Assert.True(solvedNarrow.DegradedToActiveLeaf);
                Assert.Single(solvedNarrow.LeafRects);
                Assert.True(solvedNarrow.LeafRects.ContainsKey(next.ActiveGroupId));
            }

            // Periodic serialization round-trip verification.
            if (step % 50 == 0)
            {
                var serialized = LayoutTreeSerializer.Serialize(next);
                Assert.True(LayoutTreeSerializer.TryDeserialize(serialized, out var roundTripped, out var rtWarnings));
                Assert.Empty(rtWarnings);
                Assert.Empty(LayoutTreeValidator.Validate(roundTripped));
                Assert.Equal(next.Root, roundTripped.Root);
                Assert.Equal(next.Views.Count, roundTripped.Views.Count);
            }

            state = next;
        }

        Assert.True(acceptedCount > 250, $"Expected meaningful accepted operation count, got {acceptedCount}.");
    }

    // =========================================================================
    // B. Workspace Recovery & Debounced Backup Scheduler Tests
    // =========================================================================

    [Fact]
    public async Task DraftBackupSchedulerDebounce750msAndMaxWait5SecondsWithFakeClock()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
        var profileDir = PathIn("profile-debounce");
        var store = new WorkspaceRecoveryStore(profileDir, clock);
        var committed = new List<(string DocId, long Revision)>();

        await using var scheduler = new DraftBackupScheduler(store, "ws-debounce", PathIn("work"), clock);
        scheduler.BackupCommitted += (docId, rev) => committed.Add((docId, rev));

        // Single edit: must NOT flush at 749ms, MUST flush at 750ms!
        scheduler.ScheduleDirty(MakeDraft("d1", "/work/a.cs", revision: 1, text: "hello"));
        clock.Advance(TimeSpan.FromMilliseconds(749));
        await scheduler.WaitForIdleAsync();
        Assert.Empty(committed);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        await scheduler.WaitForIdleAsync();
        Assert.Equal([("d1", 1L)], committed);

        // Continuous edits every 500ms (< 750ms debounce) for 4.5s -> must NOT flush early, MUST force snapshot at 5.0s!
        committed.Clear();
        for (int rev = 2; rev <= 11; rev++)
        {
            scheduler.ScheduleDirty(MakeDraft("d1", "/work/a.cs", revision: rev, text: $"edit-{rev}"));
            if (rev < 11)
                clock.Advance(TimeSpan.FromMilliseconds(500));
        }

        // At t = +4500ms from rev 2, still 0 writes!
        await scheduler.WaitForIdleAsync();
        Assert.Empty(committed);

        // Advance remaining 500ms -> reaches exactly 5000ms cap -> forced snapshot with latest coalesced rev 11!
        clock.Advance(TimeSpan.FromMilliseconds(500));
        await scheduler.WaitForIdleAsync();
        Assert.Equal([("d1", 11L)], committed);

        var report = await store.RecoverAsync("ws-debounce", _ => DiskFileSnapshot.Missing());
        Assert.True(report.ManifestFound);
        var item = Assert.Single(report.Drafts);
        Assert.Equal(11, item.Record.Revision);
        Assert.Equal("edit-11", item.DraftText);
    }

    [Fact]
    public async Task DraftBackupSchedulerEnforcesAtMostOneInFlightOnePendingAndMonotonicRevisions()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var gate1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate1Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var controlledWriter = new ControlledDraftBackupWriter(onFirstWriteStarted: gate1Started, firstWriteGate: gate1Release);
        await using var scheduler = new DraftBackupScheduler(controlledWriter, "ws-queue", "/work", clock);

        // Trigger write #1 (rev 1) and hold it in flight.
        scheduler.ScheduleDirty(MakeDraft("d1", "/work/a.cs", revision: 1, text: "v1"));
        clock.Advance(TimeSpan.FromMilliseconds(750));
        await gate1Started.Task;

        Assert.Equal(1, controlledWriter.InFlightCount);
        Assert.Equal(1, controlledWriter.MaxObservedConcurrency);

        // While rev 1 is still in flight, schedule rev 2, 3, 5, and out-of-order stale rev 4!
        scheduler.ScheduleDirty(MakeDraft("d1", "/work/a.cs", revision: 2, text: "v2"));
        scheduler.ScheduleDirty(MakeDraft("d1", "/work/a.cs", revision: 3, text: "v3"));
        scheduler.ScheduleDirty(MakeDraft("d1", "/work/a.cs", revision: 5, text: "v5"));
        scheduler.ScheduleDirty(MakeDraft("d1", "/work/a.cs", revision: 4, text: "stale-v4")); // Must be ignored!

        // Even after debounce expires while rev 1 is in flight, NEVER start a 2nd concurrent write!
        clock.Advance(TimeSpan.FromMilliseconds(1000));
        var status = scheduler.GetDocumentStatus("d1")!;
        Assert.True(status.IsWriting);
        Assert.True(status.HasPendingDraft);
        Assert.Equal(5, status.PendingRevision);
        Assert.Equal(1, controlledWriter.InFlightCount);
        Assert.Equal(1, controlledWriter.MaxObservedConcurrency);

        // Complete write #1 -> scheduler immediately flushes the single coalesced pending slot (rev 5, skipping 2/3/4).
        gate1Release.SetResult();
        await scheduler.WaitForIdleAsync();

        Assert.Equal(1, controlledWriter.MaxObservedConcurrency);
        Assert.Equal([1L, 5L], controlledWriter.WrittenRevisions);

        // Store-level monotonicity check: writing stale rev 2 after rev 5 must never overwrite rev 5!
        var store = new WorkspaceRecoveryStore(PathIn("profile-monotonic"), clock);
        await store.UpsertDraftAsync("ws-mono", "/work", MakeDraft("d1", "/work/a.cs", revision: 5, text: "newer-v5"));
        await store.UpsertDraftAsync("ws-mono", "/work", MakeDraft("d1", "/work/a.cs", revision: 2, text: "older-v2"));

        var report = await store.RecoverAsync("ws-mono", _ => DiskFileSnapshot.Missing());
        var recovered = Assert.Single(report.Drafts);
        Assert.Equal(5, recovered.Record.Revision);
        Assert.Equal("newer-v5", recovered.DraftText);
    }

    [Fact]
    public async Task AtomicWriteInterruptionAtEveryStagePreservesPreviousManifestAndSupportsFallback()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 14, 0, 0, TimeSpan.Zero));
        var profileDir = PathIn("profile-atomic");
        const string workspaceId = "ws-atomic";
        var workspaceRoot = PathIn("workspace-should-stay-clean");
        Directory.CreateDirectory(workspaceRoot);

        var baseHash = RecoveryHashing.ComputeUtf8Sha256Hex("base-content");

        // Commit Generation 1 and Generation 2 cleanly.
        var store = new WorkspaceRecoveryStore(profileDir, clock);
        var layoutJson = LayoutTreeSerializer.Serialize(EditorGridState.CreateInitial("g1"));
        var chrome = new WorkspaceChromeSnapshot("explorer", SidebarVisible: true, BottomPanelVisible: true, "terminal", 240.0);

        var g1 = await store.SaveSnapshotAsync(new WorkspaceRecoverySnapshotInput(
            workspaceId, workspaceRoot, layoutJson,
            [MakeDraft("d1", "/work/a.cs", revision: 1, text: "gen1-text", baseSha: baseHash)],
            chrome));
        Assert.True(g1.Succeeded);
        Assert.Equal(1, g1.Manifest!.Generation);

        var g2 = await store.SaveSnapshotAsync(new WorkspaceRecoverySnapshotInput(
            workspaceId, workspaceRoot, layoutJson,
            [MakeDraft("d1", "/work/a.cs", revision: 2, text: "gen2-text", baseSha: baseHash)],
            chrome));
        Assert.True(g2.Succeeded);
        Assert.Equal(2, g2.Manifest!.Generation);

        // Simulate crash at EVERY write stage before manifest publish -> Generation 2 MUST stay completely valid!
        RecoveryWriteStage[] crashStages =
        [
            RecoveryWriteStage.BeforeChunkWrite,
            RecoveryWriteStage.AfterChunkWrite,
            RecoveryWriteStage.BeforeManifestTempWrite,
            RecoveryWriteStage.BeforePrevManifestUpdate,
            RecoveryWriteStage.BeforeManifestPublish,
        ];

        foreach (var stage in crashStages)
        {
            var faultyStore = new WorkspaceRecoveryStore(
                profileDir,
                clock,
                new WorkspaceRecoveryStoreOptions(OnBeforeWriteStage: s =>
                {
                    if (s == stage)
                        throw new IOException($"Simulated crash at {stage}");
                }));

            await Assert.ThrowsAsync<IOException>(() => faultyStore.SaveSnapshotAsync(new WorkspaceRecoverySnapshotInput(
                workspaceId, workspaceRoot, layoutJson,
                [MakeDraft("d1", "/work/a.cs", revision: 3, text: $"aborted-{stage}", baseSha: baseHash)],
                chrome)));

            var checkReport = await store.RecoverAsync(
                workspaceId,
                _ => DiskFileSnapshot.Present("base-content", baseHash));
            Assert.True(checkReport.ManifestFound);
            Assert.False(checkReport.RecoveredFromPreviousManifest);
            Assert.Equal(2, checkReport.Manifest!.Generation);
            var draft = Assert.Single(checkReport.Drafts);
            Assert.Equal(DraftRecoveryDisposition.RestoreDirty, draft.Disposition);
            Assert.Equal("gen2-text", draft.DraftText);
        }

        // Now corrupt primary manifest.json -> RecoverAsync must fall back to manifest.prev.json!
        await File.WriteAllTextAsync(store.GetManifestPath(workspaceId), "{corrupted-primary-manifest");

        var fallbackReport = await store.RecoverAsync(
            workspaceId,
            _ => DiskFileSnapshot.Present("base-content", baseHash));
        Assert.True(fallbackReport.ManifestFound);
        Assert.True(fallbackReport.RecoveredFromPreviousManifest);
        Assert.NotNull(fallbackReport.Manifest);
        Assert.NotEmpty(fallbackReport.Warnings);
        Assert.Single(fallbackReport.Drafts);
        Assert.Equal(DraftRecoveryDisposition.RestoreDirty, fallbackReport.Drafts[0].Disposition);
        Assert.Equal(chrome, fallbackReport.Manifest.Chrome);

        // Verify NOTHING was written into the workspace root directory.
        Assert.Empty(Directory.EnumerateFileSystemEntries(workspaceRoot));
    }

    [Fact]
    public async Task RecoveryClassifiesUnchangedModifiedMissingAndExplicitlyReportsCorruptedChunks()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 16, 0, 0, TimeSpan.Zero));
        var profileA = PathIn("profile-A");
        var profileB = PathIn("profile-B");
        var storeA = new WorkspaceRecoveryStore(profileA, clock);
        var storeB = new WorkspaceRecoveryStore(profileB, clock);

        var unchangedDiskBase = "line1\nline2\n";
        var unchangedBaseSha = RecoveryHashing.ComputeUtf8Sha256Hex(unchangedDiskBase);

        var conflictBaseSha = RecoveryHashing.ComputeUtf8Sha256Hex("old-disk-version");
        var conflictNewDiskText = "externally-edited-on-disk";
        var conflictNewDiskSha = RecoveryHashing.ComputeUtf8Sha256Hex(conflictNewDiskText);

        var deletedBaseSha = RecoveryHashing.ComputeUtf8Sha256Hex("deleted-file-base");

        var commit = await storeA.SaveSnapshotAsync(new WorkspaceRecoverySnapshotInput(
            WorkspaceId: "ws-shared-id",
            WorkspaceRoot: "/work/repo",
            LayoutTreeJson: LayoutTreeSerializer.Serialize(EditorGridState.CreateInitial("g1")),
            Drafts:
            [
                MakeDraft("doc-unchanged", "/work/repo/unchanged.cs", 4, "dirty-local-edit", unchangedBaseSha),
                MakeDraft("doc-conflict", "/work/repo/conflict.cs", 7, "dirty-conflict-edit", conflictBaseSha),
                MakeDraft("doc-deleted", "/work/repo/deleted.cs", 2, "unsaved-deleted-edit", deletedBaseSha),
                MakeDraft("doc-missing-chunk", "/work/repo/missing.cs", 3, "will-lose-chunk", unchangedBaseSha),
                MakeDraft("doc-bad-sha", "/work/repo/tampered.cs", 5, "original-chunk-bytes", unchangedBaseSha),
            ],
            Chrome: new WorkspaceChromeSnapshot("search", true, false, null, 200)));
        Assert.True(commit.Succeeded);

        // Tamper storage on disk to verify missing-chunk and checksum-mismatch detection.
        var wsDir = storeA.GetWorkspaceDirectory("ws-shared-id");
        var missingRec = commit.Manifest!.Drafts.Single(d => d.DocumentId == "doc-missing-chunk");
        File.Delete(Path.Combine(wsDir, missingRec.ContentRef.Replace('/', Path.DirectorySeparatorChar)));

        var badShaRec = commit.Manifest.Drafts.Single(d => d.DocumentId == "doc-bad-sha");
        var badShaPath = Path.Combine(wsDir, badShaRec.ContentRef.Replace('/', Path.DirectorySeparatorChar));
        var tamperedBytes = Encoding.UTF8.GetBytes("TAMPERED-chunk-bytes"); // Exact same byte length, different SHA-256!
        Assert.Equal(badShaRec.ByteLength, tamperedBytes.LongLength);
        await File.WriteAllBytesAsync(badShaPath, tamperedBytes);

        // Profile isolation: profileB has NO manifest for the exact same workspaceId!
        var reportB = await storeB.RecoverAsync("ws-shared-id", _ => DiskFileSnapshot.Missing());
        Assert.False(reportB.ManifestFound);
        Assert.Empty(reportB.Drafts);

        // Recover profileA and verify all 4 dispositions!
        var reportA = await storeA.RecoverAsync("ws-shared-id", path => path switch
        {
            "/work/repo/unchanged.cs" => DiskFileSnapshot.Present(unchangedDiskBase, unchangedBaseSha.ToUpperInvariant()),
            "/work/repo/conflict.cs" => DiskFileSnapshot.Present(conflictNewDiskText, conflictNewDiskSha),
            "/work/repo/deleted.cs" => DiskFileSnapshot.Missing(),
            _ => DiskFileSnapshot.Missing(),
        });

        Assert.True(reportA.ManifestFound);
        Assert.Equal(5, reportA.Drafts.Count);
        Assert.Equal(2, reportA.CorruptedDraftCount);

        var dUnchanged = reportA.Drafts.Single(d => d.Record.DocumentId == "doc-unchanged");
        Assert.Equal(DraftRecoveryDisposition.RestoreDirty, dUnchanged.Disposition);
        Assert.Equal("dirty-local-edit", dUnchanged.DraftText);

        var dConflict = reportA.Drafts.Single(d => d.Record.DocumentId == "doc-conflict");
        Assert.Equal(DraftRecoveryDisposition.ConflictWithModifiedDisk, dConflict.Disposition);
        Assert.Equal("dirty-conflict-edit", dConflict.DraftText);
        Assert.Equal(conflictNewDiskText, dConflict.CurrentDiskText);
        Assert.Equal(conflictNewDiskSha, dConflict.CurrentDiskSha256);

        var dDeleted = reportA.Drafts.Single(d => d.Record.DocumentId == "doc-deleted");
        Assert.Equal(DraftRecoveryDisposition.MissingDiskRestoreAsUntitled, dDeleted.Disposition);
        Assert.Equal("unsaved-deleted-edit", dDeleted.DraftText);
        Assert.Equal("/work/repo/deleted.cs", dDeleted.SuggestedPath);

        var dMissingChunk = reportA.Drafts.Single(d => d.Record.DocumentId == "doc-missing-chunk");
        Assert.Equal(DraftRecoveryDisposition.CorruptedSkipped, dMissingChunk.Disposition);
        Assert.Null(dMissingChunk.DraftText);
        Assert.Contains("missing", dMissingChunk.DiagnosticMessage, StringComparison.OrdinalIgnoreCase);

        var dBadSha = reportA.Drafts.Single(d => d.Record.DocumentId == "doc-bad-sha");
        Assert.Equal(DraftRecoveryDisposition.CorruptedSkipped, dBadSha.Disposition);
        Assert.Null(dBadSha.DraftText);
        Assert.Contains("SHA-256", dBadSha.DiagnosticMessage, StringComparison.OrdinalIgnoreCase);

        Assert.True(reportA.Warnings.Count >= 2);
    }

    [Fact]
    public async Task SaveDiscardCleanupSafeGarbageCollectionAndQuotaProtection()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 18, 0, 0, TimeSpan.Zero));
        var profileDir = PathIn("profile-gc");
        const string wsId = "ws-gc";
        var store = new WorkspaceRecoveryStore(profileDir, clock);

        await using var scheduler = new DraftBackupScheduler(store, wsId, "/work", clock);

        // Gen 1: d1 rev 1
        scheduler.ScheduleDirty(MakeDraft("d1", "/work/a.cs", revision: 1, text: "rev-one-content"));
        clock.Advance(TimeSpan.FromMilliseconds(750));
        await scheduler.WaitForIdleAsync();

        var chunksDir = store.GetChunksDirectory(wsId);
        var chunk1 = Assert.Single(Directory.GetFiles(chunksDir, "*.chunk"));

        // Gen 2: d1 rev 2 (now manifest.json = Gen 2 [chunk2], manifest.prev.json = Gen 1 [chunk1]).
        scheduler.ScheduleDirty(MakeDraft("d1", "/work/a.cs", revision: 2, text: "rev-two-content"));
        clock.Advance(TimeSpan.FromMilliseconds(750));
        await scheduler.WaitForIdleAsync();

        var chunksAfterGen2 = Directory.GetFiles(chunksDir, "*.chunk");
        Assert.Equal(2, chunksAfterGen2.Length); // Both chunk1 (prev) and chunk2 (current) retained!
        var chunk2 = chunksAfterGen2.Single(p => !string.Equals(p, chunk1, StringComparison.Ordinal));

        // Drop an unreferenced orphan chunk in chunks/.
        var orphanChunk = Path.Combine(chunksDir, "draft-orphan-r99-0000000000000000.chunk");
        await File.WriteAllTextAsync(orphanChunk, "orphan-garbage");

        // Saving older rev 1 must NOT remove newer dirty rev 2!
        scheduler.NotifySaved("d1", savedRevision: 1);
        await scheduler.WaitForIdleAsync();
        var stillDirty = await store.RecoverAsync(wsId, _ => DiskFileSnapshot.Missing());
        Assert.Single(stillDirty.Drafts);
        Assert.Equal(2, stillDirty.Drafts[0].Record.Revision);

        // Saving rev 2 publishes Gen 3 (no drafts; manifest.prev.json = Gen 2 referencing chunk2).
        // Safe GC deletes orphanChunk AND chunk1, while keeping chunk2 because manifest.prev.json still needs it!
        scheduler.NotifySaved("d1", savedRevision: 2);
        await scheduler.WaitForIdleAsync();

        var afterSave = await store.RecoverAsync(wsId, _ => DiskFileSnapshot.Missing());
        Assert.Empty(afterSave.Drafts);
        Assert.Equal(3, afterSave.Manifest!.Generation);
        Assert.False(File.Exists(orphanChunk));
        Assert.False(File.Exists(chunk1));
        Assert.True(File.Exists(chunk2)); // Protected by manifest.prev.json!

        // Gen 4 (layout update, no drafts; manifest.prev.json becomes Gen 3 with no drafts) -> chunk2 is now safely GC'd!
        var gen4 = await store.SaveLayoutAsync(wsId, "/work", LayoutTreeSerializer.Serialize(EditorGridState.CreateInitial("g1")));
        Assert.True(gen4.Succeeded);
        Assert.False(File.Exists(chunk2));
        Assert.Empty(Directory.GetFiles(chunksDir, "*.chunk"));

        // Explicit discard removes draft in next generation.
        scheduler.ScheduleDirty(MakeDraft("d2", "/work/b.cs", revision: 1, text: "discard-me"));
        clock.Advance(TimeSpan.FromMilliseconds(750));
        await scheduler.WaitForIdleAsync();
        Assert.Single((await store.RecoverAsync(wsId, _ => DiskFileSnapshot.Missing())).Drafts);

        scheduler.NotifyDiscarded("d2");
        await scheduler.WaitForIdleAsync();
        Assert.Empty((await store.RecoverAsync(wsId, _ => DiskFileSnapshot.Missing())).Drafts);

        // Quota protection: never silently delete referenced dirty drafts when quota is exceeded!
        var quotaProfile = PathIn("profile-quota");
        var quotaStore = new WorkspaceRecoveryStore(
            quotaProfile,
            clock,
            new WorkspaceRecoveryStoreOptions(MaxStorageBytes: 64));

        var firstSave = await quotaStore.UpsertDraftAsync("ws-q", "/work", MakeDraft("d-keep", "/work/k.cs", 1, new string('A', 40)));
        Assert.True(firstSave.Succeeded);

        var orphanInQuota = Path.Combine(quotaStore.GetChunksDirectory("ws-q"), "draft-stray-r1-1111111111111111.chunk");
        await File.WriteAllTextAsync(orphanInQuota, new string('X', 50));

        // Exceeds 64-byte quota even after orphan cleanup -> must clean orphan, refuse new write, and KEEP d-keep intact!
        var overQuota = await quotaStore.UpsertDraftAsync("ws-q", "/work", MakeDraft("d-big", "/work/big.cs", 1, new string('B', 40)));
        Assert.False(overQuota.Succeeded);
        Assert.Contains("quota", overQuota.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(orphanInQuota));

        var recoveredAfterQuota = await quotaStore.RecoverAsync("ws-q", _ => DiskFileSnapshot.Missing());
        var preserved = Assert.Single(recoveredAfterQuota.Drafts);
        Assert.Equal("d-keep", preserved.Record.DocumentId);
        Assert.Equal(new string('A', 40), preserved.DraftText);
    }

    // =========================================================================
    // Helpers & Deterministic Test Doubles
    // =========================================================================

    private static EditorGridState MustAccept(LayoutPlanResult result)
    {
        Assert.True(result.IsAccepted, result.RejectionReason);
        return result.NextState!;
    }

    private static DraftBackupInput MakeDraft(
        string docId,
        string path,
        long revision,
        string text,
        string baseSha = "",
        bool baseMissing = false) =>
        new(
            DocumentId: docId,
            ResourcePath: path,
            Revision: revision,
            Text: text,
            EncodingName: "UTF-8",
            HasBom: false,
            Eol: "\n",
            BaseDiskSha256: baseSha,
            BaseDiskMissing: baseMissing);

    private static void AssertLayoutGeometryInvariants(LayoutSolveResult solved, LayoutSizeOptions options)
    {
        var allRects = new List<LayoutRect>(solved.LeafRects.Count + solved.Sashes.Count);
        foreach (var (_, rect) in solved.LeafRects)
        {
            Assert.True(rect.Width >= 0 && rect.Height >= 0, $"Negative leaf dimensions: {rect}");
            Assert.True(rect.X >= -1e-6 && rect.Y >= -1e-6, $"Negative leaf origin: {rect}");
            Assert.True(rect.Right <= solved.ContainerBounds.Width + 1e-6, $"Leaf overflows container width: {rect}");
            Assert.True(rect.Bottom <= solved.ContainerBounds.Height + 1e-6, $"Leaf overflows container height: {rect}");

            if (!solved.DegradedToActiveLeaf && !solved.IsMaximizedProjection)
            {
                Assert.True(rect.Width + 1e-6 >= options.MinLeafWidth, $"Leaf width {rect.Width} < min {options.MinLeafWidth}");
                Assert.True(rect.Height + 1e-6 >= options.MinLeafHeight, $"Leaf height {rect.Height} < min {options.MinLeafHeight}");
            }
            allRects.Add(rect);
        }

        foreach (var sash in solved.Sashes)
        {
            Assert.True(sash.Bounds.Width >= 0 && sash.Bounds.Height >= 0);
            allRects.Add(sash.Bounds);
        }

        // Pairwise non-overlap across all leaves and sashes.
        for (int i = 0; i < allRects.Count; i++)
        {
            for (int j = i + 1; j < allRects.Count; j++)
            {
                var a = allRects[i];
                var b = allRects[j];
                bool overlaps = a.X < b.Right - 1e-6 && b.X < a.Right - 1e-6
                    && a.Y < b.Bottom - 1e-6 && b.Y < a.Bottom - 1e-6;
                Assert.False(overlaps, $"Rects overlap: {a} and {b}");
            }
        }

        // Area conservation: sum(leaves) + sum(sashes) == container area.
        double totalArea = allRects.Sum(static r => r.Area);
        double containerArea = solved.ContainerBounds.Width * solved.ContainerBounds.Height;
        Assert.Equal(containerArea, totalArea, precision: 6);
    }

    private static LayoutOperation GenerateRandomOperation(Random rng, EditorGridState state, string[] docPool)
    {
        var groupIds = state.Groups.Keys.ToList();
        var viewIds = state.Views.Keys.ToList();
        var splitIds = new List<string>();
        state.Root.CollectSplitIds(splitIds);

        int choice = rng.Next(13);
        return choice switch
        {
            0 or 1 => new OpenInputOperation(
                Input: rng.Next(5) switch
                {
                    0 => EditorInputRef.Diff(docPool[rng.Next(docPool.Length)], $"git:///file-{rng.Next(3)}.cs?HEAD"),
                    1 => EditorInputRef.Custom($"custom.kind.{rng.Next(3)}", $"custom://{rng.Next(5)}", isSplittable: rng.Next(2) == 0),
                    _ => EditorInputRef.Text(docPool[rng.Next(docPool.Length)], $"file:///work/{rng.Next(8)}.cs"),
                },
                TargetGroupId: groupIds[rng.Next(groupIds.Count)],
                AsPreview: rng.Next(3) == 0,
                Activate: rng.Next(4) != 0,
                PinIfExisting: rng.Next(2) == 0,
                IsCurrentPreviewDirty: rng.Next(3) == 0,
                InitialViewState: new EditorViewSnapshot(rng.Next(1, 200), rng.Next(1, 80), rng.Next(1, 150))),

            2 when viewIds.Count > 0 => new PinViewOperation(viewIds[rng.Next(viewIds.Count)]),
            3 when viewIds.Count > 0 => new SelectViewOperation(viewIds[rng.Next(viewIds.Count)], rng.Next(2) == 0),
            4 => new FocusGroupOperation(groupIds[rng.Next(groupIds.Count)]),
            5 => new ToggleMaximizeGroupOperation(groupIds[rng.Next(groupIds.Count)]),
            6 when viewIds.Count > 0 => new UpdateViewStateOperation(
                viewIds[rng.Next(viewIds.Count)],
                new EditorViewSnapshot(rng.Next(1, 500), rng.Next(1, 100), rng.Next(1, 400))),

            7 when viewIds.Count > 0 => new SplitGroupOperation(
                SourceViewId: viewIds[rng.Next(viewIds.Count)],
                TargetGroupId: groupIds[rng.Next(groupIds.Count)],
                Edge: (LayoutDropEdge)rng.Next(4),
                Move: rng.Next(2) == 0),

            8 when viewIds.Count > 0 => MakeReorderOp(rng, state, groupIds),

            9 when viewIds.Count > 0 => new MoveViewToGroupOperation(
                ViewId: viewIds[rng.Next(viewIds.Count)],
                TargetGroupId: groupIds[rng.Next(groupIds.Count)],
                TargetIndex: rng.Next(2) == 0 ? null : rng.Next(0, Math.Max(1, state.Groups[groupIds[0]].OrderedViewIds.Count + 1))),

            10 when viewIds.Count > 0 => new CloseViewOperation(viewIds[rng.Next(viewIds.Count)]),
            11 => new CloseGroupOperation(groupIds[rng.Next(groupIds.Count)]),
            12 when splitIds.Count > 0 => rng.Next(3) == 0
                ? new EqualizeSplitOperation(splitIds[rng.Next(splitIds.Count)])
                : new ResizeSplitOperation(splitIds[rng.Next(splitIds.Count)], 0.1 + rng.NextDouble() * 0.8),

            _ => new OpenInputOperation(
                EditorInputRef.Text(docPool[rng.Next(docPool.Length)], $"file:///work/{rng.Next(8)}.cs"),
                groupIds[rng.Next(groupIds.Count)]),
        };
    }

    private static LayoutOperation MakeReorderOp(Random rng, EditorGridState state, List<string> groupIds)
    {
        var gid = groupIds[rng.Next(groupIds.Count)];
        var group = state.Groups[gid];
        if (group.OrderedViewIds.Count == 0)
            return new FocusGroupOperation(gid);
        var vid = group.OrderedViewIds[rng.Next(group.OrderedViewIds.Count)];
        return new ReorderViewInGroupOperation(gid, vid, rng.Next(group.OrderedViewIds.Count));
    }

    private static string BuildSyntheticDeepTreeJson(int depth)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", 1);
            writer.WriteNumber("revision", 1);
            writer.WriteString("activeGroupId", "g1");
            writer.WriteNull("maximizedGroupId");

            writer.WritePropertyName("tree");
            WriteDeepTree(writer, 1, depth);

            writer.WritePropertyName("groups");
            writer.WriteStartArray();
            for (int i = 1; i <= depth; i++)
            {
                writer.WriteStartObject();
                writer.WriteString("groupId", $"g{i}");
                writer.WritePropertyName("orderedViewIds");
                writer.WriteStartArray();
                writer.WriteStringValue($"v{i}");
                writer.WriteEndArray();
                writer.WriteString("selectedViewId", $"v{i}");
                writer.WriteNull("previewViewId");
                writer.WritePropertyName("mruViewIds");
                writer.WriteStartArray();
                writer.WriteStringValue($"v{i}");
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WritePropertyName("views");
            writer.WriteStartArray();
            for (int i = 1; i <= depth; i++)
            {
                writer.WriteStartObject();
                writer.WriteString("viewId", $"v{i}");
                writer.WriteBoolean("isPinned", true);
                writer.WritePropertyName("input");
                writer.WriteStartObject();
                writer.WriteString("kind", "text");
                writer.WriteString("documentId", $"doc-{i}");
                writer.WriteString("resourceUri", $"file:///deep/{i}.cs");
                writer.WriteNull("originalResourceUri");
                writer.WriteNull("customTypeId");
                writer.WriteBoolean("isSplittable", true);
                writer.WriteEndObject();
                writer.WriteNull("viewState");
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());

        static void WriteDeepTree(Utf8JsonWriter writer, int index, int max)
        {
            if (index >= max)
            {
                writer.WriteStartObject();
                writer.WriteString("group", $"g{index}");
                writer.WriteEndObject();
                return;
            }

            writer.WriteStartObject();
            writer.WriteString("split", $"s{index}");
            writer.WriteString("axis", index % 2 == 0 ? "y" : "x");
            writer.WriteNumber("firstShare", 0.5);
            writer.WritePropertyName("first");
            writer.WriteStartObject();
            writer.WriteString("group", $"g{index}");
            writer.WriteEndObject();
            writer.WritePropertyName("second");
            WriteDeepTree(writer, index + 1, max);
            writer.WriteEndObject();
        }
    }

    private sealed class ControlledDraftBackupWriter(
        TaskCompletionSource onFirstWriteStarted,
        TaskCompletionSource firstWriteGate) : IDraftBackupWriter
    {
        private readonly Lock sync = new();
        private int inFlight;
        private int maxConcurrency;
        private int writeCallCount;
        private readonly List<long> writtenRevisions = [];

        public int InFlightCount { get { lock (sync) return inFlight; } }
        public int MaxObservedConcurrency { get { lock (sync) return maxConcurrency; } }
        public IReadOnlyList<long> WrittenRevisions { get { lock (sync) return [.. writtenRevisions]; } }

        public async Task<RecoveryCommitResult> UpsertDraftAsync(
            string workspaceId,
            string workspaceRoot,
            DraftBackupInput draft,
            CancellationToken cancellationToken = default)
        {
            int callIndex;
            lock (sync)
            {
                inFlight++;
                maxConcurrency = Math.Max(maxConcurrency, inFlight);
                callIndex = ++writeCallCount;
            }

            try
            {
                if (callIndex == 1)
                {
                    onFirstWriteStarted.TrySetResult();
                    await firstWriteGate.Task.WaitAsync(cancellationToken);
                }

                lock (sync)
                    writtenRevisions.Add(draft.Revision);

                return new RecoveryCommitResult(true, null, 0);
            }
            finally
            {
                lock (sync)
                    inFlight--;
            }
        }

        public Task<RecoveryCommitResult> RemoveDraftAsync(
            string workspaceId,
            string documentId,
            long? maxRevisionToRemove = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new RecoveryCommitResult(true, null, 0));
    }

    private sealed class FakeTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private sealed class FakeTimer(FakeTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset? DueAtUtc;
            public TimeSpan Period = Timeout.InfiniteTimeSpan;
            public bool Disposed;
            public TimerCallback Callback { get; } = callback;
            public object? State { get; } = state;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner.sync)
                {
                    if (Disposed)
                        return false;
                    Period = period;
                    DueAtUtc = dueTime == Timeout.InfiniteTimeSpan
                        ? null
                        : owner.nowUtc + (dueTime < TimeSpan.Zero ? TimeSpan.Zero : dueTime);
                    return true;
                }
            }

            public void Dispose()
            {
                lock (owner.sync)
                {
                    Disposed = true;
                    DueAtUtc = null;
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }

        private readonly Lock sync = new();
        private readonly List<FakeTimer> timers = [];
        private DateTimeOffset nowUtc = startUtc;

        public override DateTimeOffset GetUtcNow()
        {
            lock (sync)
                return nowUtc;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(this, callback, state);
            lock (sync)
            {
                timers.Add(timer);
                timer.Change(dueTime, period);
            }
            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            if (delta < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(delta));

            DateTimeOffset target;
            lock (sync)
                target = nowUtc + delta;

            while (true)
            {
                FakeTimer? nextDue = null;
                DateTimeOffset nextTime = DateTimeOffset.MaxValue;

                lock (sync)
                {
                    foreach (var t in timers)
                    {
                        if (!t.Disposed && t.DueAtUtc.HasValue && t.DueAtUtc.Value <= target && t.DueAtUtc.Value < nextTime)
                        {
                            nextTime = t.DueAtUtc.Value;
                            nextDue = t;
                        }
                    }

                    if (nextDue is null)
                    {
                        nowUtc = target;
                        return;
                    }

                    nowUtc = nextTime;
                    nextDue.DueAtUtc = nextDue.Period == Timeout.InfiniteTimeSpan
                        ? null
                        : nextTime + nextDue.Period;
                }

                nextDue.Callback(nextDue.State);
            }
        }
    }
}

using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Languages;
using AwA.Code.Core.Layout;
using AwA.Code.Core.Search;

using Xunit.Abstractions;

namespace AwA.Code.Tests;

public sealed class CSharp15PerformanceTests(ITestOutputHelper output)
{
    [Fact]
    public void ContextValue_UnionPatternMatching_IsExhaustiveAndZeroBoxing()
    {
        ContextValue boolVal = true;
        ContextValue falseVal = new(false);
        ContextValue strVal = "csharp";
        ContextValue numVal = 42.5;
        ContextValue intVal = 7;
        ContextValue longVal = 99L;
        ContextValue unsetVal = ContextValue.Unset;
        ContextValue defaultVal = default;
        ContextValue nullStrVal = (string?)null;

        // Pattern matching unpacks union cases directly via non-boxing TryGetValue / HasValue.
        Assert.True(boolVal is bool bTrue && bTrue);
        Assert.True(falseVal is bool bFalse && !bFalse);
        Assert.True(strVal is string s && s == "csharp");
        Assert.True(numVal is double d && d == 42.5);
        Assert.True(intVal is double dInt && dInt == 7.0);
        Assert.True(longVal is double dLong && dLong == 99.0);
        Assert.True(unsetVal is null);
        Assert.True(defaultVal is null);
        Assert.True(nullStrVal is null);
        Assert.False(boolVal is null);
        Assert.True(boolVal is not null);

        // IUnion interoperability + HasValue / TryGetValue consistency.
        IUnion boxedUnion = numVal;
        Assert.Equal(42.5, boxedUnion.Value);
        Assert.True(numVal.HasValue);
        Assert.True(numVal.TryGetValue(out double parsedNum) && parsedNum == 42.5);
        Assert.False(numVal.TryGetValue(out bool _));
        Assert.False(numVal.TryGetValue(out string _));

        IUnion unsetUnion = unsetVal;
        Assert.Null(unsetUnion.Value);
        Assert.False(unsetVal.HasValue);

        // Exhaustive C# 15 union switch using null => (no _ => fallback!).
        Assert.Equal("bool:True", DescribeContextValue(boolVal));
        Assert.Equal("string:csharp", DescribeContextValue(strVal));
        Assert.Equal("double:42.5", DescribeContextValue(numVal));
        Assert.Equal("unset", DescribeContextValue(unsetVal));
        Assert.Equal("unset", DescribeContextValue(defaultVal));

        // Non-finite numbers still throw ArgumentOutOfRangeException from both constructor and factory.
        Assert.Throws<ArgumentOutOfRangeException>(() => new ContextValue(double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => ContextValue.FromNumber(double.PositiveInfinity));

        // Nullable ContextValue? preserves implicit conversions cleanly.
        ContextValue? nullableBool = true;
        ContextValue? nullableNum = 123;
        ContextValue? nullableStr = "ok";
        Assert.True(nullableBool is bool nb && nb);
        Assert.True(nullableNum is double nn && nn == 123.0);
        Assert.True(nullableStr is string ns && ns == "ok");

        // Warm up the full loop, including the tiered compilation threshold.
        const int iterations = 10_000;
        _ = RunZeroBoxingUnionLoop(boolVal, numVal, strVal, unsetVal, iterations);

        long before = GC.GetAllocatedBytesForCurrentThread();
        int checksum = RunZeroBoxingUnionLoop(boolVal, numVal, strVal, unsetVal, iterations);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(checksum > 0);
        Assert.Equal(0L, allocated);
        output.WriteLine($"[ContextValue Union] 10,000 zero-boxing pattern/switch iterations allocated: {allocated} bytes");
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static int RunZeroBoxingUnionLoop(
        ContextValue boolVal,
        ContextValue numVal,
        ContextValue strVal,
        ContextValue unsetVal,
        int iterations)
    {
        int acc = 0;
        for (int i = 0; i < iterations; i++)
        {
            if (boolVal is bool b) acc += b ? 1 : 0;
            if (numVal is double d) acc += (int)d;
            if (strVal is string s) acc += s.Length;
            if (unsetVal is null) acc += 1;

            acc += ClassifyUnionZeroAlloc(boolVal);
            acc += ClassifyUnionZeroAlloc(numVal);
            acc += ClassifyUnionZeroAlloc(strVal);
            acc += ClassifyUnionZeroAlloc(unsetVal);

            if (boolVal.EvaluateTruthiness()) acc++;
            if (numVal.EvaluateTruthiness()) acc++;
            if (boolVal.TryCompareEquality(boolVal, out bool eqB, out _) && eqB) acc++;
            if (numVal.TryCompareEquality(numVal, out bool eqN, out _) && eqN) acc++;
        }
        return acc;
    }

    private static int ClassifyUnionZeroAlloc(ContextValue value) => value switch
    {
        bool b => b ? 2 : 1,
        string s => s.Length,
        double d => (int)d,
        IReadOnlySet<string> set => set.Count,
        null => 0,
    };

    private static string DescribeContextValue(ContextValue value) => value switch
    {
        bool b => $"bool:{b}",
        string s => $"string:{s}",
        double d => $"double:{d.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
        IReadOnlySet<string> set => $"collection:{set.Count}",
        null => "unset",
    };

    [Fact]
    public void WhenExpression_UsesClosedAstFrozenKeysAndLabeledImplication()
    {
        Assert.IsAssignableFrom<FrozenSet<string>>(WhenExpression.Always.ReferencedKeys);
        Assert.Empty(WhenExpression.Always.ReferencedKeys);

        var complex = WhenExpression.Parse("(editorTextFocus && !editorReadonly) || (terminalFocus && editorLangId == 'csharp')");
        Assert.True(complex.IsValid);
        Assert.IsAssignableFrom<FrozenSet<string>>(complex.ReferencedKeys);
        Assert.Equal(4, complex.ReferencedKeys.Count);

        var simple = WhenExpression.Parse("editorTextFocus && !editorReadonly");
        var weaker = WhenExpression.Parse("editorTextFocus");
        Assert.True(simple.Implies(weaker));
        Assert.False(weaker.Implies(simple));

        var strictEq = WhenExpression.Parse("editorLangId == 'csharp' && editorTextFocus");
        var existsKey = WhenExpression.Parse("editorLangId");
        Assert.True(strictEq.Implies(existsKey));

        var ctx = new ContextKeySnapshot(new Dictionary<string, ContextValue>(StringComparer.Ordinal)
        {
            ["editorTextFocus"] = true,
            ["editorReadonly"] = false,
            ["editorLangId"] = "csharp",
        });

        Assert.True(complex.Evaluate(ctx).IsMatch);
        Assert.True(simple.Evaluate(ctx).IsMatch);
    }

    [Fact]
    public void LayoutNodeAndLayoutOperation_ClosedHierarchies_SupportCrossAssemblyExhaustiveSwitch()
    {
        LayoutNode leaf = new LeafLayoutNode("g1");
        LayoutNode split = new SplitLayoutNode("s1", SplitAxis.Horizontal, 0.5, new LeafLayoutNode("g1"), new LeafLayoutNode("g2"));
        LayoutNode? nullableNode = null;

        Assert.Equal("leaf:g1", DescribeLayoutNode(leaf));
        Assert.Equal("split:s1(leaf:g1|leaf:g2)", DescribeLayoutNode(split));
        Assert.Equal("generic:leaf:g1", DescribeLayoutNodeGeneric(leaf));
        Assert.Equal("generic:split:s1", DescribeLayoutNodeGeneric(split));
        Assert.Equal("none", DescribeNullableLayoutNode(nullableNode));
        Assert.Equal("leaf:g1", DescribeNullableLayoutNode(leaf));

        // Exhaustive check across all 13 sealed LayoutOperation leaves without any _ => fallback.
        var input = EditorInputRef.Text("doc-1", "file:///workspace/Program.cs");
        LayoutOperation[] allOperations =
        [
            new OpenInputOperation(input),
            new PinViewOperation("v1"),
            new SelectViewOperation("v1"),
            new FocusGroupOperation("g1"),
            new ToggleMaximizeGroupOperation("g1"),
            new UpdateViewStateOperation("v1", new EditorViewSnapshot(10, 5, 1)),
            new SplitGroupOperation("v1", "g1", LayoutDropEdge.Right),
            new ReorderViewInGroupOperation("g1", "v1", 0),
            new MoveViewToGroupOperation("v1", "g2"),
            new CloseViewOperation("v1"),
            new CloseGroupOperation("g1"),
            new ResizeSplitOperation("s1", 0.4),
            new EqualizeSplitOperation("s1"),
        ];

        string[] expectedKinds =
        [
            "open",
            "pin",
            "select",
            "focus",
            "maximize",
            "viewState",
            "split",
            "reorder",
            "move",
            "closeView",
            "closeGroup",
            "resize",
            "equalize",
        ];

        Assert.Equal(expectedKinds, allOperations.Select(ClassifyLayoutOperation).ToArray());

        // End-to-end planner + solver roundtrip verifying closed switches execute cleanly.
        var state = EditorGridState.CreateInitial("g1");
        var openRes = LayoutTreePlanner.Plan(state, new OpenInputOperation(input, RequestedViewId: "v1"));
        Assert.True(openRes.IsAccepted);

        var splitRes = LayoutTreePlanner.Plan(
            openRes.NextState!,
            new SplitGroupOperation("v1", "g1", LayoutDropEdge.Right, RequestedGroupId: "g2", RequestedSplitId: "s1", RequestedViewId: "v2"),
            new LayoutBounds(1200, 800));
        Assert.True(splitRes.IsAccepted);
        Assert.Empty(LayoutTreeValidator.Validate(splitRes.NextState!));

        var solved = LayoutSizeSolver.Solve(splitRes.NextState!, new LayoutBounds(1200, 800));
        Assert.False(solved.DegradedToActiveLeaf);
        Assert.Equal(2, solved.LeafRects.Count);
        Assert.Single(solved.Sashes);
    }

    // Cross-assembly exhaustive switches over C# 15 `closed record class` hierarchies (ZERO `_ =>` arms!).
    private static string DescribeLayoutNode(LayoutNode node) => node switch
    {
        LeafLayoutNode leaf => $"leaf:{leaf.GroupId}",
        SplitLayoutNode split => $"split:{split.SplitId}({DescribeLayoutNode(split.First)}|{DescribeLayoutNode(split.Second)})",
    };

    private static string DescribeLayoutNodeGeneric<T>(T node) where T : LayoutNode => node switch
    {
        LeafLayoutNode leaf => $"generic:leaf:{leaf.GroupId}",
        SplitLayoutNode split => $"generic:split:{split.SplitId}",
    };

    private static string DescribeNullableLayoutNode(LayoutNode? node) => node switch
    {
        null => "none",
        LeafLayoutNode leaf => $"leaf:{leaf.GroupId}",
        SplitLayoutNode split => $"split:{split.SplitId}",
    };

    private static string ClassifyLayoutOperation(LayoutOperation operation) => operation switch
    {
        OpenInputOperation => "open",
        PinViewOperation => "pin",
        SelectViewOperation => "select",
        FocusGroupOperation => "focus",
        ToggleMaximizeGroupOperation => "maximize",
        UpdateViewStateOperation => "viewState",
        SplitGroupOperation => "split",
        ReorderViewInGroupOperation => "reorder",
        MoveViewToGroupOperation => "move",
        CloseViewOperation => "closeView",
        CloseGroupOperation => "closeGroup",
        ResizeSplitOperation => "resize",
        EqualizeSplitOperation => "equalize",
    };

    [Fact]
    public void DocumentWordScanner_2000LineRepeatedBuffer_ExactRankingAndMinimalAllocation()
    {
        const int lineCount = 2000;
        var lines = new string[lineCount];
        for (int i = 0; i < lineCount; i++)
        {
            lines[i] = (i % 4) switch
            {
                0 => "public sealed class WorkspaceSearchService : ISearchCoordinator { private readonly CancellationToken cancellationToken; }",
                1 => "var workspaceResult = await workspaceSearchService.ExecuteSearchAsync(workspaceRoots, searchQuery, cancellationToken);",
                2 => "if (workspaceResult.TotalMatchCount > 0 && !workspaceResult.IsTruncated) return workspaceResult;",
                _ => "for (int candidateIndex = 0; candidateIndex < workspaceResult.MatchedFileCount; candidateIndex++) ProcessCandidate(candidateIndex);",
            };
        }

        // Inject a unique cursor token on line 1000 that should be excluded when caret is inside it.
        lines[999] = "var partialTypoIdent = workspaceResult.TotalMatchCount;";
        Func<int, string> getLine = lineNumber => lines[lineNumber - 1];

        // Warm up JIT.
        var warm = DocumentWordScanner.CollectWords(
            lineCount,
            getLine,
            cursorLineNumber: 1000,
            cursorWordStartColumn: 5,
            cursorColumn: 21,
            maxLinesRadius: 2000,
            maxUniqueWords: 600);
        Assert.NotEmpty(warm);

        long before = GC.GetAllocatedBytesForCurrentThread();
        var words = DocumentWordScanner.CollectWords(
            lineCount,
            getLine,
            cursorLineNumber: 1000,
            cursorWordStartColumn: 5,
            cursorColumn: 21,
            maxLinesRadius: 2000,
            maxUniqueWords: 600);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Cursor partial token is excluded, while repeated identifiers have exact counts and proximity.
        Assert.DoesNotContain(words, static w => w.Word == "partialTypoIdent");

        var workspaceResult = Assert.Single(words, static w => w.Word == "workspaceResult");
        Assert.Equal(0, workspaceResult.MinLineDistance);
        // 500 lines (case 1, 1x) + 500 lines (case 2, 3x) + 499 lines (case 3, 1x) + line 1000 (1x) = 2500
        Assert.Equal(2500, workspaceResult.Occurrences);

        var totalMatchCount = Assert.Single(words, static w => w.Word == "TotalMatchCount");
        Assert.Equal(0, totalMatchCount.MinLineDistance);
        Assert.Equal(501, totalMatchCount.Occurrences);

        // Highest frequency at distance 0 ranks first!
        Assert.Equal("workspaceResult", words[0].Word);

        // ~20,000+ repeated token occurrences across 2,000 lines with ~26 unique words.
        // Without span AlternateLookup, Substring alone would allocate > 1.2 MB; with AlternateLookup it stays < 64 KB!
        output.WriteLine($"[DocumentWordScanner] 2,000 lines ({words.Count} unique words, {words.Sum(static w => w.Occurrences):N0} total occurrences) allocated: {allocated:N0} bytes");
        Assert.True(
            allocated < 64 * 1024,
            $"Expected DocumentWordScanner 2,000-line scan to allocate < 64 KB (span AlternateLookup), actual: {allocated:N0} bytes.");
    }

    [Fact]
    public void FuzzyMatcher_1000WorkspacePathsAndLargeTargets_ExactScoresAndZeroDpHeapChurn()
    {
        const int pathCount = 1000;
        var paths = new string[pathCount];
        paths[0] = "src/AwA.Code.Desktop/Workbench.cs";
        paths[1] = "src/AwA.Code.Desktop/LanguageFeatures/EditorHoverAndNavigationProviders.cs";
        paths[2] = "src/AwA.Code.Core/Search/WorkspaceSearchService.cs";
        paths[3] = "src/AwA.Code.Core/Commands/WhenExpression.cs";
        paths[4] = "src/AwA.Code.Core/Layout/LayoutTreePlanner.cs";
        paths[5] = "src/AwA.Code.Desktop/Workbench.Commands.cs";
        paths[6] = "src/AwA.Code.Desktop/LanguageFeatures/EditorHoverPopup.cs";
        for (int i = 7; i < pathCount; i++)
        {
            int mod = i % 10;
            paths[i] = (i % 5) switch
            {
                0 => $"src/AwA.Code.Desktop/Modules/Mod{mod:D2}/WorkbenchBridge{i:D3}.cs",
                1 => $"src/AwA.Code.Desktop/LanguageFeatures/EditorHoverItem{i:D3}.cs",
                2 => $"src/AwA.Code.Core/Features/Subsystem{mod:D2}/DocumentBuffer{i:D3}.cs",
                3 => $"src/AwA.Code.Core/Layout/Panels/SplitContainer{i:D3}.cs",
                _ => $"tests/AwA.Code.Tests/Scenarios/Scenario{mod:D2}/TestCase{i:D3}.cs",
            };
        }

        // Verify ranking & exact matched indices for both "wbcs" and "EditorHover".
        var wbcsRanked = FuzzyMatcher.Rank("wbcs", paths, static p => p, isPath: true, maxResults: 25);
        Assert.NotEmpty(wbcsRanked);
        Assert.Contains(wbcsRanked, static r => r.Item.Contains("WorkbenchBridge", StringComparison.Ordinal));
        AssertValidMatchedIndices("wbcs", wbcsRanked[0].Item, wbcsRanked[0].Match);

        var hoverRanked = FuzzyMatcher.Rank("EditorHover", paths, static p => p, isPath: true, maxResults: 250);
        Assert.NotEmpty(hoverRanked);
        Assert.Equal("src/AwA.Code.Desktop/LanguageFeatures/EditorHoverPopup.cs", hoverRanked[0].Item);
        Assert.Contains(hoverRanked, static r => r.Item == "src/AwA.Code.Desktop/LanguageFeatures/EditorHoverAndNavigationProviders.cs");
        AssertValidMatchedIndices("EditorHover", hoverRanked[0].Item, hoverRanked[0].Match);

        // Verify exact determinism & indices across repeated runs (stackalloc path).
        var wbcsBaseline = FuzzyMatcher.MatchPath("wbcs", paths[0]);
        var hoverBaseline = FuzzyMatcher.MatchPath("EditorHover", paths[1]);
        Assert.True(wbcsBaseline.IsMatch);
        Assert.True(hoverBaseline.IsMatch);
        Assert.Equal([21, 25, 31, 32], wbcsBaseline.MatchedIndices);
        Assert.Equal([38, 39, 40, 41, 42, 43, 44, 45, 46, 47, 48], hoverBaseline.MatchedIndices);

        // Warm up JIT and ArrayPool before measuring 1,000-path matching allocations.
        _ = RunPathMatchLoop("wbcs", paths, out _);
        _ = RunPathMatchLoop("EditorHover", paths, out _);

        long beforeWbcs = GC.GetAllocatedBytesForCurrentThread();
        int wbcsScoreSum = RunPathMatchLoop("wbcs", paths, out int wbcsMatches);
        long allocatedWbcs = GC.GetAllocatedBytesForCurrentThread() - beforeWbcs;

        long beforeHover = GC.GetAllocatedBytesForCurrentThread();
        int hoverScoreSum = RunPathMatchLoop("EditorHover", paths, out int hoverMatches);
        long allocatedHover = GC.GetAllocatedBytesForCurrentThread() - beforeHover;

        Assert.True(wbcsMatches > 0 && wbcsScoreSum != 0);
        Assert.True(hoverMatches > 0 && hoverScoreSum != 0);

        output.WriteLine($"[FuzzyMatcher stackalloc] 'wbcs' across {pathCount} paths ({wbcsMatches} matches): {allocatedWbcs:N0} bytes ({allocatedWbcs / (double)wbcsMatches:F1} B/match)");
        output.WriteLine($"[FuzzyMatcher stackalloc] 'EditorHover' across {pathCount} paths ({hoverMatches} matches): {allocatedHover:N0} bytes ({allocatedHover / (double)hoverMatches:F1} B/match)");

        // Zero DP-table heap churn: each match only allocates FuzzyMatchResult + int[pattern.Length] (~88-112 bytes),
        // and non-matches allocate 0 bytes! Previously DP tables alone allocated ~2-6 KB per match.
        Assert.True(
            allocatedWbcs <= wbcsMatches * 192L,
            $"Expected zero DP-table heap churn for 'wbcs' ({wbcsMatches} matches), actual: {allocatedWbcs:N0} bytes.");
        Assert.True(
            allocatedHover <= hoverMatches * 224L,
            $"Expected zero DP-table heap churn for 'EditorHover' ({hoverMatches} matches), actual: {allocatedHover:N0} bytes.");

        // Verify ArrayPool<int>.Shared path (n > 256 and m * n > 2048) produces valid indices with zero DP-table churn after warmup.
        string longPath = string.Join('/', Enumerable.Range(0, 28).Select(static idx => $"segment_{idx:D2}")) + "/EditorHoverAndNavigationProviders.cs";
        Assert.True(longPath.Length > 256);

        var longMatch1 = FuzzyMatcher.MatchPath("EditorHoverProvider", longPath);
        Assert.True(longMatch1.IsMatch);
        AssertValidMatchedIndices("EditorHoverProvider", longPath, longMatch1);

        long beforePooled = GC.GetAllocatedBytesForCurrentThread();
        const int pooledIterations = 100;
        bool allScoresMatched = RunPooledPathLoop("EditorHoverProvider", longPath, longMatch1.Score, pooledIterations);
        long allocatedPooled = GC.GetAllocatedBytesForCurrentThread() - beforePooled;

        Assert.True(allScoresMatched);
        output.WriteLine($"[FuzzyMatcher ArrayPool] {pooledIterations} runs on {longPath.Length}-char path (m*n={19 * longPath.Length}): {allocatedPooled:N0} bytes ({allocatedPooled / (double)pooledIterations:F1} B/match)");

        // Without ArrayPool, 100 calls * (~344 * 19 * 4 + 3 * 344 * 4) bytes would allocate > 3.0 MB!
        // With ArrayPool<int>.Shared, only FuzzyMatchResult + int[19] (~136 bytes/call) is allocated (< 20 KB total).
        Assert.True(
            allocatedPooled <= pooledIterations * 192L,
            $"Expected pooled DP path to avoid DP-table allocations over {pooledIterations} runs, actual: {allocatedPooled:N0} bytes.");

        // Non-ASCII / Unicode fallback still matches accurately.
        var unicodeMatch = FuzzyMatcher.Match("编辑Hover", "src/编辑器/EditorHoverProvider.cs");
        Assert.True(unicodeMatch.IsMatch);
        AssertValidMatchedIndices("编辑Hover", "src/编辑器/EditorHoverProvider.cs", unicodeMatch);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunPathMatchLoop(string pattern, string[] paths, out int matchCount)
    {
        int sum = 0;
        int matched = 0;
        for (int i = 0; i < paths.Length; i++)
        {
            var result = FuzzyMatcher.MatchPath(pattern, paths[i]);
            if (result.IsMatch)
            {
                matched++;
                sum += result.Score;
            }
        }

        matchCount = matched;
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool RunPooledPathLoop(string pattern, string target, int expectedScore, int iterations)
    {
        bool allMatch = true;
        for (int i = 0; i < iterations; i++)
        {
            var result = FuzzyMatcher.MatchPath(pattern, target);
            if (!result.IsMatch || result.Score != expectedScore)
                allMatch = false;
        }
        return allMatch;
    }

    private static void AssertValidMatchedIndices(string pattern, string target, FuzzyMatchResult result)
    {
        Assert.True(result.IsMatch);
        Assert.Equal(pattern.Length, result.MatchedIndices.Count);
        int prev = -1;
        for (int i = 0; i < pattern.Length; i++)
        {
            int idx = result.MatchedIndices[i];
            Assert.True(idx > prev && idx < target.Length);
            Assert.Equal(char.ToLowerInvariant(pattern[i]), char.ToLowerInvariant(target[idx]));
            prev = idx;
        }
    }
}

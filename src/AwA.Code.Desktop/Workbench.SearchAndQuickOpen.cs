using System.Collections.Frozen;
using System.Diagnostics;
using System.Globalization;
using System.Security;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Arc.Editor.Lsp;
using AwA.Code.Core;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.LanguageServices;
using AwA.Code.Core.Search;
using AwA.Code.Desktop.Commanding;
using AwAUI;
using AwAUI.UI;
using CoreTextRange = AwA.Code.Core.TextRange;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// Structured outcome returned by <see cref="Workbench.ReplaceAllWorkspaceMatchesAsync"/>.
/// Truncated search results are explicitly blocked unless partial replacement is confirmed.
/// </summary>
public sealed record WorkspaceSearchReplaceExecutionResult(
    bool Applied,
    WorkspaceSearchReplaceBlockReason BlockReason,
    string? Message,
    bool IsBlockedByTruncation,
    bool IsPartialReplaceOfTruncatedResults,
    int ReplacedMatchCount,
    int ExcludedMatchCount,
    IReadOnlyList<Uri> ModifiedFiles,
    IReadOnlyList<Uri> OpenedUnopenedFiles,
    WorkspaceSearchReplacePlan? Plan = null,
    LspWorkspaceEditApplyResult? EditResult = null)
{
    public static WorkspaceSearchReplaceExecutionResult Blocked(
        WorkspaceSearchReplaceBlockReason reason,
        string message,
        WorkspaceSearchReplacePlan? plan = null) =>
        new(
            Applied: false,
            BlockReason: reason,
            Message: message,
            IsBlockedByTruncation: reason == WorkspaceSearchReplaceBlockReason.SearchResultTruncated,
            IsPartialReplaceOfTruncatedResults: false,
            ReplacedMatchCount: 0,
            ExcludedMatchCount: plan?.ExcludedMatchCount ?? 0,
            ModifiedFiles: [],
            OpenedUnopenedFiles: [],
            Plan: plan,
            EditResult: null);

    public static WorkspaceSearchReplaceExecutionResult Failed(
        string message,
        WorkspaceSearchReplacePlan? plan = null,
        LspWorkspaceEditApplyResult? editResult = null) =>
        new(
            Applied: false,
            BlockReason: WorkspaceSearchReplaceBlockReason.None,
            Message: message,
            IsBlockedByTruncation: false,
            IsPartialReplaceOfTruncatedResults: plan?.IsPartialReplaceOfTruncatedResults ?? false,
            ReplacedMatchCount: 0,
            ExcludedMatchCount: plan?.ExcludedMatchCount ?? 0,
            ModifiedFiles: [],
            OpenedUnopenedFiles: [],
            Plan: plan,
            EditResult: editResult);
}

/// <summary>
/// Entry category rendered inside VS Code-style Quick Open (<c>Ctrl/Cmd+P</c>, <c>:</c>, <c>@</c>, <c>&gt;</c>).
/// </summary>
public enum QuickOpenEntryKind
{
    File = 0,
    GoToLine = 1,
    DocumentSymbol = 2,
    Command = 3,
}

/// <summary>
/// Reflection-free item displayed in Quick Open and inspectable via <see cref="Workbench.VisibleQuickOpenEntries"/>.
/// </summary>
public sealed record QuickOpenEntry(
    string Id,
    QuickOpenEntryKind Kind,
    string Label,
    string? Description = null,
    string? Detail = null,
    string? FilePath = null,
    Uri? ResourceUri = null,
    int? LineNumber = null,
    int? Column = null,
    int? EndLineNumber = null,
    int? EndColumn = null,
    LanguageClientDocumentSymbol? Symbol = null,
    string? CommandId = null,
    string? CommandOwnerId = null,
    long CommandOwnerGeneration = 0,
    string? Shortcut = null,
    int Score = 0,
    IReadOnlyList<int>? MatchedIndices = null,
    string? GroupLabel = null,
    bool IsOpenOrRecent = false,
    bool IsDirty = false);

internal static class DocumentSymbolDisplay
{
    public static (string Badge, string Color, string GroupTitle, int GroupOrder) DescribeKind(int kind, Func<string, string> localize) => kind switch
    {
        1 => ("F", "#c5c5c5", localize("symbol.file"), 20),
        2 => ("M", "#dcdcaa", localize("symbol.module"), 1),
        3 => ("N", "#dcdcaa", localize("symbol.namespace"), 1),
        4 => ("P", "#dcdcaa", localize("symbol.package"), 1),
        5 => ("C", "#ee9d28", localize("symbol.class"), 2),
        6 => ("M", "#b180d7", localize("symbol.method"), 6),
        7 => ("P", "#75beff", localize("symbol.property"), 5),
        8 => ("F", "#75beff", localize("symbol.field"), 8),
        9 => ("C", "#b180d7", localize("symbol.constructor"), 4),
        10 => ("E", "#ee9d28", localize("symbol.enum"), 3),
        11 => ("I", "#75beff", localize("symbol.interface"), 2),
        12 => ("F", "#b180d7", localize("symbol.function"), 6),
        13 => ("V", "#75beff", localize("symbol.variable"), 9),
        14 => ("K", "#4fc1ff", localize("symbol.constant"), 7),
        15 => ("S", "#ce9178", localize("symbol.string"), 12),
        16 => ("#", "#b5cea8", localize("symbol.number"), 12),
        17 => ("B", "#569cd6", localize("symbol.boolean"), 12),
        18 => ("A", "#c5c5c5", localize("symbol.array"), 12),
        19 => ("O", "#ee9d28", localize("symbol.object"), 12),
        20 => ("K", "#9cdcfe", localize("symbol.key"), 11),
        21 => ("∅", "#808080", localize("symbol.null"), 15),
        22 => ("E", "#75beff", localize("symbol.enumMember"), 8),
        23 => ("S", "#ee9d28", localize("symbol.struct"), 2),
        24 => ("E", "#ee9d28", localize("symbol.event"), 10),
        25 => ("O", "#d4d4d4", localize("symbol.operator"), 11),
        26 => ("T", "#4ec9b0", localize("symbol.typeParameter"), 11),
        _ => ("S", "#c5c5c5", localize("symbol.symbol"), 30),
    };

    public static string BuildSymbolKey(LanguageClientDocumentSymbol symbol, string parentPath, int ordinal) =>
        $"{parentPath}/{symbol.Kind}:{symbol.Name}@{symbol.SelectionStartLineNumber}:{symbol.SelectionStartColumn}#{ordinal.ToString(CultureInfo.InvariantCulture)}";
}

/// <summary>
/// P4-SEARCH-QUICKOPEN workbench state &amp; orchestration for:
/// <list type="bullet">
///   <item>Workspace full-text search &amp; cross-file replace (<see cref="SearchPanel"/>);</item>
///   <item>VS Code-style floating Quick Open (<see cref="QuickOpenOverlay"/>: files, <c>:</c>, <c>@</c>/<c>@:</c>, <c>&gt;</c>);</item>
///   <item>Explorer bottom collapsible Outline section (<see cref="OutlineView"/>).</item>
/// </list>
/// </summary>
public sealed partial class Workbench
{
    private const int DefaultWorkspaceSearchMaxResults = 2000;
    private const int MaxSearchInputHistoryCount = 20;
    private const int SearchInputDebounceMs = 120;
    private const int OutlineContentChangeDebounceMs = 250;
    private const int MaxQuickOpenInlineIndexFiles = 256;
    private const int MaxQuickOpenInlineIndexMillis = 15;
    private const int MaxQuickOpenIndexedFiles = 20000;
    private const int MaxQuickOpenVisibleItems = 100;

    private static readonly FrozenSet<string> DefaultQuickOpenSkippedDirectories = new[]
    {
        ".git",
        "node_modules",
        "bin",
        "obj",
        ".vs",
        "dist",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> LocalWorkspaceSymbolSkippedDirectories = new[]
    {
        ".git",
        ".vs",
        ".vscode",
        ".idea",
        ".venv",
        "venv",
        "bin",
        "obj",
        "node_modules",
        "dist",
        "build",
        "out",
        "artifacts",
        "__pycache__",
        ".next",
        "TestResults",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> LocalWorkspaceSymbolSkippedDirectoriesLookup =
        LocalWorkspaceSymbolSkippedDirectories.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly EnumerationOptions LocalWorkspaceSymbolWalkOptions = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    internal sealed record IndexedWorkspaceFile(
        string FullPath,
        string RelativePath,
        string FileName,
        string DirectoryPath,
        string WorkspaceRoot);

    internal sealed class QuickOpenSession(
        Element? previousFocus,
        EditorTab? previousTab,
        CommandTarget? capturedTarget,
        ContextKeySnapshot? capturedContext,
        EditorViewStateSnapshot? previewOrigin,
        string initialInput,
        QuickOpenMode initialMode)
    {
        public Element? PreviousFocus { get; } = previousFocus;
        public EditorTab? PreviousTab { get; } = previousTab;
        public CommandTarget? CapturedTarget { get; } = capturedTarget;
        public ContextKeySnapshot? CapturedContext { get; } = capturedContext;
        public EditorViewStateSnapshot? PreviewOrigin { get; } = previewOrigin;
        public bool HasPreviewedGoToLine { get; set; }

        public State<string> InputText { get; } = new(initialInput);
        public State<int> SelectedIndex { get; } = new(0);
        public State<QuickOpenMode> Mode { get; } = new(initialMode);
        public State<IReadOnlyList<QuickOpenEntry>> Entries { get; } = new([]);
        public State<bool> IsLoading { get; } = new(false);
        public State<string?> StatusMessage { get; } = new((string?)null);

        public Uri? SymbolsDocumentUri { get; set; }
        public int? SymbolsDocumentVersion { get; set; }
        public IReadOnlyList<LanguageClientDocumentSymbol>? CachedDocumentSymbols { get; set; }
        public bool SymbolsLoaded { get; set; }
        public Task? InFlightSymbolsTask { get; set; }
    }

    // ---- Shared lifecycle / synchronization ----
    private readonly Lock workspaceSearchGate = new();
    private readonly Lock quickOpenGate = new();
    private readonly Lock outlineGate = new();
    private readonly WorkspaceSearchService workspaceSearchService = new();
    private int searchAndQuickOpenLifecycleHooked;
    private int searchAndQuickOpenDetached;
    private long lastObservedSearchWorkspaceEpoch = -1;

    // ---- Workspace Full-Text Search & Replace state ----
    private readonly State<string> workspaceSearchPattern = new("");
    private readonly State<string> workspaceSearchReplaceText = new("");
    private readonly State<bool> workspaceSearchReplaceExpanded = new(false);
    private readonly State<bool> workspaceSearchDetailsExpanded = new(false);
    private readonly State<bool> workspaceSearchMatchCase = new(false);
    private readonly State<bool> workspaceSearchWholeWord = new(false);
    private readonly State<bool> workspaceSearchUseRegex = new(false);
    private readonly State<bool> workspaceSearchPreserveCase = new(false);
    private readonly State<bool> workspaceSearchOnlyOpenEditors = new(false);
    private readonly State<string> workspaceSearchIncludeGlob = new("");
    private readonly State<string> workspaceSearchExcludeGlob = new("");
    private readonly State<bool> workspaceSearchRunning = new(false);
    private readonly State<bool> workspaceSearchReplacing = new(false);
    private readonly State<WorkspaceSearchResult?> workspaceSearchResult = new((WorkspaceSearchResult?)null);
    private readonly State<IReadOnlyList<WorkspaceSearchFileResult>> workspaceSearchStreamingFiles = new([]);
    private readonly State<HashSet<string>> workspaceSearchCollapsedFiles = new(new HashSet<string>(Documents.PathComparer));
    private readonly State<HashSet<string>> workspaceSearchExcludedMatchIds = new(new HashSet<string>(StringComparer.Ordinal));
    private readonly State<string?> workspaceSearchSelectedMatchId = new((string?)null);
    private readonly State<string?> workspaceSearchNotice = new((string?)null);
    private readonly State<string?> workspaceSearchTruncatedWarning = new((string?)null);
    private readonly List<string> workspaceSearchQueryHistory = [];
    private int workspaceSearchQueryHistoryCursor = -1;
    private string workspaceSearchQueryHistoryDraft = string.Empty;
    private readonly List<string> workspaceSearchReplaceHistory = [];
    private int workspaceSearchReplaceHistoryCursor = -1;
    private string workspaceSearchReplaceHistoryDraft = string.Empty;
    private int workspaceSearchMaxResults = DefaultWorkspaceSearchMaxResults;
    private long nextWorkspaceSearchQueryId;
    private long latestWorkspaceSearchQueryId;
    private CancellationTokenSource? activeWorkspaceSearchCts;
    private CancellationTokenSource? searchDebounceCts;

    // ---- Quick Open state ----
    private readonly State<QuickOpenSession?> quickOpenSession = new((QuickOpenSession?)null);
    private readonly List<string> recentOpenedFilePaths = [];
    private IReadOnlyList<IndexedWorkspaceFile> cachedQuickOpenWorkspaceFiles = [];
    private long cachedQuickOpenFileIndexEpoch = -1;
    private string cachedQuickOpenRootsSignature = "";
    private bool cachedQuickOpenFileIndexComplete;
    private CancellationTokenSource? activeQuickOpenFileIndexCts;
    private Task? activeQuickOpenFileIndexTask;
    private CancellationTokenSource? activeQuickOpenSymbolsCts;

    // ---- Outline View state ----
    private readonly State<IReadOnlyList<LanguageClientDocumentSymbol>> outlineSymbols = new([]);
    private readonly State<bool> outlineLoading = new(false);
    private readonly State<bool> outlineExpanded = new(true);
    private readonly State<HashSet<string>> outlineCollapsedSymbolKeys = new(new HashSet<string>(StringComparer.Ordinal));
    private readonly State<string?> outlineSelectedSymbolKey = new((string?)null);
    private Uri? outlineDocumentUri;
    private long nextOutlineRequestId;
    private long latestOutlineRequestId;
    private CancellationTokenSource? activeOutlineRequestCts;
    private CancellationTokenSource? outlineDebounceCts;

    // ---- Internal state accessors for SearchPanel / QuickOpenOverlay / OutlineView ----
    internal State<string> WorkspaceSearchPatternState => workspaceSearchPattern;
    internal State<string> WorkspaceSearchReplaceTextState => workspaceSearchReplaceText;
    internal State<bool> WorkspaceSearchReplaceExpandedState => workspaceSearchReplaceExpanded;
    internal State<bool> WorkspaceSearchDetailsExpandedState => workspaceSearchDetailsExpanded;
    internal State<bool> WorkspaceSearchMatchCaseState => workspaceSearchMatchCase;
    internal State<bool> WorkspaceSearchWholeWordState => workspaceSearchWholeWord;
    internal State<bool> WorkspaceSearchUseRegexState => workspaceSearchUseRegex;
    internal State<bool> SearchPreserveCaseState => workspaceSearchPreserveCase;
    internal State<bool> WorkspaceSearchPreserveCaseState => workspaceSearchPreserveCase;
    internal State<bool> WorkspaceSearchOnlyOpenEditorsState => workspaceSearchOnlyOpenEditors;
    internal State<string> WorkspaceSearchIncludeGlobState => workspaceSearchIncludeGlob;
    internal State<string> WorkspaceSearchExcludeGlobState => workspaceSearchExcludeGlob;
    internal State<bool> WorkspaceSearchRunningState => workspaceSearchRunning;
    internal State<bool> WorkspaceSearchReplacingState => workspaceSearchReplacing;
    internal State<WorkspaceSearchResult?> WorkspaceSearchResultState => workspaceSearchResult;
    internal State<IReadOnlyList<WorkspaceSearchFileResult>> WorkspaceSearchStreamingFilesState => workspaceSearchStreamingFiles;
    internal State<HashSet<string>> WorkspaceSearchCollapsedFilesState => workspaceSearchCollapsedFiles;
    internal State<HashSet<string>> WorkspaceSearchExcludedMatchIdsState => workspaceSearchExcludedMatchIds;
    internal State<string?> WorkspaceSearchSelectedMatchIdState => workspaceSearchSelectedMatchId;
    internal State<string?> WorkspaceSearchNoticeState => workspaceSearchNotice;
    internal State<string?> WorkspaceSearchTruncatedWarningState => workspaceSearchTruncatedWarning;

    internal State<IReadOnlyList<LanguageClientDocumentSymbol>> OutlineSymbolsState => outlineSymbols;
    internal State<bool> OutlineLoadingState => outlineLoading;
    internal State<bool> OutlineExpandedState => outlineExpanded;
    internal State<HashSet<string>> OutlineCollapsedSymbolKeysState => outlineCollapsedSymbolKeys;
    internal State<string?> OutlineSelectedSymbolKeyState => outlineSelectedSymbolKey;
    internal Uri? OutlineDocumentUri => outlineDocumentUri;

    // =========================================================================
    // Public Reflection-Free API — Workspace Full-Text Search & Cross-File Replace
    // =========================================================================

    public WorkspaceSearchResult? LatestWorkspaceSearchResult
    {
        get
        {
            var result = workspaceSearchResult.Peek();
            return result is not null && result.WorkspaceEpoch == WorkspaceEpoch ? result : null;
        }
    }

    public bool IsWorkspaceSearching => workspaceSearchRunning.Peek();

    public int WorkspaceSearchMaxResults
    {
        get => Volatile.Read(ref workspaceSearchMaxResults);
        set => Volatile.Write(ref workspaceSearchMaxResults, Math.Max(1, value));
    }

    public string WorkspaceSearchPattern => workspaceSearchPattern.Peek();
    public string WorkspaceReplaceText => workspaceSearchReplaceText.Peek();
    public bool WorkspaceSearchMatchCase => workspaceSearchMatchCase.Peek();
    public bool WorkspaceSearchWholeWord => workspaceSearchWholeWord.Peek();
    public bool WorkspaceSearchUseRegex => workspaceSearchUseRegex.Peek();
    public bool WorkspaceSearchPreserveCase => workspaceSearchPreserveCase.Peek();
    public bool WorkspaceSearchOnlyOpenEditors => workspaceSearchOnlyOpenEditors.Peek();
    public string WorkspaceSearchIncludeGlob => workspaceSearchIncludeGlob.Peek();
    public string WorkspaceSearchExcludeGlob => workspaceSearchExcludeGlob.Peek();
    public IReadOnlySet<string> ExcludedWorkspaceSearchMatchIds => workspaceSearchExcludedMatchIds.Peek();
    public IReadOnlyList<string> WorkspaceSearchQueryHistory => workspaceSearchQueryHistory;
    public IReadOnlyList<string> WorkspaceSearchReplaceHistory => workspaceSearchReplaceHistory;

    /// <summary>
    /// Applies VS Code-compatible Preserve Case casing rules to a replacement string based on
    /// the original matched token:
    /// <list type="bullet">
    ///   <item>ALL UPPERCASE (<c>FOO</c>) -&gt; <c>replacement.ToUpperInvariant()</c> (<c>BAR</c>);</item>
    ///   <item>all lowercase (<c>foo</c>) -&gt; <c>replacement.ToLowerInvariant()</c> (<c>bar</c>);</item>
    ///   <item>Title/Pascal Case (<c>Foo</c> / <c>FooBar</c>) -&gt; uppercase first char + rest of replacement (<c>Bar</c>);</item>
    ///   <item>Otherwise -&gt; <paramref name="replacement"/> as-is.</item>
    /// </list>
    /// </summary>
    public static string ApplyPreserveCase(string originalMatch, string replacement)
    {
        if (string.IsNullOrEmpty(replacement))
            return string.Empty;
        if (string.IsNullOrEmpty(originalMatch))
            return replacement;

        bool hasCasedLetter = false;
        bool allUpper = true;
        bool allLower = true;

        for (int i = 0; i < originalMatch.Length; i++)
        {
            char c = originalMatch[i];
            if (char.IsUpper(c))
            {
                hasCasedLetter = true;
                allLower = false;
            }
            else if (char.IsLower(c))
            {
                hasCasedLetter = true;
                allUpper = false;
            }
        }

        if (!hasCasedLetter)
            return replacement;

        if (allUpper)
            return replacement.ToUpperInvariant();

        if (allLower)
            return replacement.ToLowerInvariant();

        if (char.IsUpper(originalMatch[0]))
        {
            char first = char.ToUpperInvariant(replacement[0]);
            if (first == replacement[0])
                return replacement;

            return string.Create(replacement.Length, replacement, static (span, src) =>
            {
                src.AsSpan().CopyTo(span);
                span[0] = char.ToUpperInvariant(span[0]);
            });
        }

        return replacement;
    }

    /// <summary>
    /// Computes the exact effective replacement text for a search match, combining regex capture expansion
    /// and optional Preserve Case transformation.
    /// </summary>
    public static string ComputeWorkspaceReplacementText(
        string replacePattern,
        WorkspaceSearchMatch match,
        bool useRegex,
        bool preserveCase)
    {
        var expanded = WorkspaceSearchReplacePlanner.ExpandReplacement(replacePattern ?? string.Empty, match, useRegex);
        return preserveCase ? ApplyPreserveCase(match.MatchedText, expanded) : expanded;
    }

    private sealed record OpenEditorTabSearchScope(
        HashSet<string> PathSet,
        IReadOnlyList<string> RelativePaths,
        bool CanUseRelativeIncludeGlob,
        int OpenTabCount);

    public Task<WorkspaceSearchResult> SearchWorkspaceAsync(
        string pattern,
        bool? matchCase = null,
        bool? wholeWord = null,
        bool? useRegex = null,
        string? includeGlob = null,
        string? excludeGlob = null,
        bool? onlyOpenEditors = null,
        CancellationToken ct = default) =>
        SearchWorkspaceCoreAsync(
            pattern,
            matchCase,
            wholeWord,
            useRegex,
            includeGlob,
            excludeGlob,
            onlyOpenEditors,
            recordHistory: true,
            preservedExcludedMatchIds: null,
            ct);

    private async Task<WorkspaceSearchResult> SearchWorkspaceCoreAsync(
        string pattern,
        bool? matchCase,
        bool? wholeWord,
        bool? useRegex,
        string? includeGlob,
        string? excludeGlob,
        bool? onlyOpenEditors,
        bool recordHistory,
        HashSet<string>? preservedExcludedMatchIds,
        CancellationToken ct)
    {
        EnsureSearchAndQuickOpenLifecycleHooked();
        pattern ??= string.Empty;

        if (ct.IsCancellationRequested)
            throw new OperationCanceledException(ct);

        var expectedEpoch = WorkspaceEpoch;
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive || IsTeardownStarted)
        {
            return EmptySearchResult(queryId: 0, expectedEpoch, pattern);
        }

        long queryId;
        CancellationTokenSource linkedCts;
        lock (workspaceSearchGate)
        {
            queryId = Interlocked.Increment(ref nextWorkspaceSearchQueryId);
            CancelAndDisposeCtsLocked(ref searchDebounceCts);
            CancelAndDisposeCtsLocked(ref activeWorkspaceSearchCts);
            Volatile.Write(ref latestWorkspaceSearchQueryId, queryId);
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(WindowScope.LifetimeToken, ct);
            activeWorkspaceSearchCts = linkedCts;
        }

        try
        {
            var setup = await InvokeOnUiAsync(() =>
            {
                if (linkedCts.IsCancellationRequested ||
                    !WindowScope.IsActive ||
                    WorkspaceEpoch != expectedEpoch ||
                    Volatile.Read(ref latestWorkspaceSearchQueryId) != queryId)
                {
                    return ((IReadOnlyList<string> Roots, WorkspaceSearchQuery UserQuery, WorkspaceSearchQuery EngineQuery, Dictionary<string, OpenDocumentSearchOverlay> Overlays, OpenEditorTabSearchScope? OpenTabScope, bool ShortCircuitEmpty)?)null;
                }

                workspaceSearchPattern.Value = pattern;
                if (matchCase.HasValue) workspaceSearchMatchCase.Value = matchCase.Value;
                if (wholeWord.HasValue) workspaceSearchWholeWord.Value = wholeWord.Value;
                if (useRegex.HasValue) workspaceSearchUseRegex.Value = useRegex.Value;
                if (includeGlob is not null) workspaceSearchIncludeGlob.Value = includeGlob;
                if (excludeGlob is not null) workspaceSearchExcludeGlob.Value = excludeGlob;
                if (onlyOpenEditors.HasValue) workspaceSearchOnlyOpenEditors.Value = onlyOpenEditors.Value;

                if (recordHistory && !string.IsNullOrEmpty(pattern))
                    RecordWorkspaceSearchQueryHistoryOnUi(pattern);

                bool effMatchCase = workspaceSearchMatchCase.Peek();
                bool effWholeWord = workspaceSearchWholeWord.Peek();
                bool effUseRegex = workspaceSearchUseRegex.Peek();
                bool effOnlyOpenEditors = workspaceSearchOnlyOpenEditors.Peek();
                string effInclude = workspaceSearchIncludeGlob.Peek();
                string effExclude = workspaceSearchExcludeGlob.Peek();
                string? replacePreviewPattern = workspaceSearchReplaceExpanded.Peek() || !string.IsNullOrEmpty(workspaceSearchReplaceText.Peek())
                    ? workspaceSearchReplaceText.Peek()
                    : null;

                var configSnap = configuration?.Snapshot;
                bool smartCase = configSnap?.Get<bool>("search.smartCase", fallback: false) ?? false;
                bool useIgnoreFiles = configSnap?.Get<bool>("search.useIgnoreFiles", fallback: true) ?? true;
                bool followSymlinks = configSnap?.Get<bool>("search.followSymlinks", fallback: true) ?? true;
                if (!effMatchCase && smartCase && !string.IsNullOrEmpty(pattern))
                {
                    for (int i = 0; i < pattern.Length; i++)
                    {
                        if (char.IsUpper(pattern[i]))
                        {
                            effMatchCase = true;
                            break;
                        }
                    }
                }

                int configuredMaxResults = Math.Max(1, Volatile.Read(ref workspaceSearchMaxResults));
                var userQuery = new WorkspaceSearchQuery(
                    Pattern: pattern,
                    MatchCase: effMatchCase,
                    WholeWord: effWholeWord,
                    UseRegex: effUseRegex,
                    IncludeGlob: string.IsNullOrWhiteSpace(effInclude) ? null : effInclude,
                    ExcludeGlob: string.IsNullOrWhiteSpace(effExclude) ? null : effExclude,
                    MaxResults: configuredMaxResults,
                    WorkspaceEpoch: expectedEpoch,
                    QueryId: queryId,
                    ReplacementPattern: replacePreviewPattern,
                    UseIgnoreFiles: useIgnoreFiles,
                    FollowSymlinks: followSymlinks);

                if (preservedExcludedMatchIds is null)
                    workspaceSearchExcludedMatchIds.Value = new HashSet<string>(StringComparer.Ordinal);
                workspaceSearchSelectedMatchId.Value = null;
                workspaceSearchNotice.Value = null;
                workspaceSearchTruncatedWarning.Value = null;

                if (string.IsNullOrEmpty(pattern))
                {
                    var emptyResult = EmptySearchResult(queryId, expectedEpoch, pattern, userQuery);
                    workspaceSearchRunning.Value = false;
                    workspaceSearchStreamingFiles.Value = [];
                    workspaceSearchResult.Value = emptyResult;
                    return ((IReadOnlyList<string>)[], userQuery, userQuery, new Dictionary<string, OpenDocumentSearchOverlay>(Documents.PathComparer), (OpenEditorTabSearchScope?)null, true);
                }

                var roots = CollectWorkspaceSearchRootsOnUi();
                var overlays = CaptureOpenDocumentSearchOverlaysOnUi();
                OpenEditorTabSearchScope? openTabScope = effOnlyOpenEditors
                    ? CaptureOpenEditorTabSearchScopeOnUi(roots)
                    : null;

                if (openTabScope is { OpenTabCount: 0 })
                {
                    var emptyResult = EmptySearchResult(queryId, expectedEpoch, pattern, userQuery);
                    workspaceSearchRunning.Value = false;
                    workspaceSearchStreamingFiles.Value = [];
                    workspaceSearchResult.Value = emptyResult;
                    return (roots, userQuery, userQuery, overlays, openTabScope, true);
                }

                WorkspaceSearchQuery engineQuery = userQuery;
                if (openTabScope is not null)
                {
                    if (string.IsNullOrWhiteSpace(effInclude) &&
                        openTabScope.CanUseRelativeIncludeGlob &&
                        openTabScope.RelativePaths.Count > 0)
                    {
                        engineQuery = userQuery with
                        {
                            IncludeGlob = string.Join(", ", openTabScope.RelativePaths),
                            UseIgnoreFiles = false,
                        };
                    }
                    else
                    {
                        // Keep closed files from exhausting MaxResults before open tabs are reached.
                        engineQuery = userQuery with
                        {
                            MaxResults = Math.Max(configuredMaxResults, 20000),
                            UseIgnoreFiles = false,
                        };
                    }
                }

                workspaceSearchRunning.Value = true;
                workspaceSearchStreamingFiles.Value = [];
                return (roots, userQuery, engineQuery, overlays, openTabScope, false);
            }, linkedCts.Token).ConfigureAwait(false);

            if (setup is not { } prepared)
                return EmptySearchResult(queryId, expectedEpoch, pattern);

            if (prepared.ShortCircuitEmpty)
                return EmptySearchResult(queryId, expectedEpoch, pattern, prepared.UserQuery);

            var openTabScopeForRun = prepared.OpenTabScope;
            var streamedBuffer = new List<WorkspaceSearchFileResult>();
            var streamedLock = new Lock();
            int streamUiScheduled = 0;
            long lastStreamFlushTicks = 0;
            long streamThrottleTicks = (long)(Stopwatch.Frequency * 0.035); // 35ms coalescing after immediate first result

            void FlushStreamedToUi()
            {
                Interlocked.Exchange(ref streamUiScheduled, 0);
                Volatile.Write(ref lastStreamFlushTicks, Stopwatch.GetTimestamp());
                if (linkedCts.IsCancellationRequested ||
                    !WindowScope.IsActive ||
                    WorkspaceEpoch != expectedEpoch ||
                    Volatile.Read(ref latestWorkspaceSearchQueryId) != queryId)
                {
                    return;
                }

                WorkspaceSearchFileResult[] snapshot;
                lock (streamedLock)
                    snapshot = [.. streamedBuffer];
                workspaceSearchStreamingFiles.Value = snapshot;
            }

            void OnFileMatched(WorkspaceSearchFileResult fileResult)
            {
                if (linkedCts.IsCancellationRequested ||
                    WorkspaceEpoch != expectedEpoch ||
                    Volatile.Read(ref latestWorkspaceSearchQueryId) != queryId)
                {
                    return;
                }

                if (openTabScopeForRun is not null && !IsFileInOpenEditorScope(fileResult, openTabScopeForRun.PathSet))
                    return;

                int count;
                lock (streamedLock)
                {
                    streamedBuffer.Add(fileResult);
                    count = streamedBuffer.Count;
                }

                // Flush the first match immediately for 0ms time-to-first-visual-result, then coalesce rapid matches
                // to avoid rebuilding the SearchPanel DOM dozens of times within a single 50ms burst.
                long now = Stopwatch.GetTimestamp();
                long prev = Volatile.Read(ref lastStreamFlushTicks);
                if (count == 1 || prev == 0 || (now - prev) >= streamThrottleTicks)
                {
                    if (Interlocked.Exchange(ref streamUiScheduled, 1) == 0)
                        Post(FlushStreamedToUi);
                }
            }

            var rawResult = await workspaceSearchService.SearchAsync(
                prepared.Roots,
                prepared.EngineQuery,
                prepared.Overlays,
                onFileMatched: OnFileMatched,
                cancellation: linkedCts.Token).ConfigureAwait(false);

            var result = openTabScopeForRun is not null && !rawResult.HasError
                ? FilterSearchResultToOpenEditors(rawResult, openTabScopeForRun, prepared.UserQuery)
                : rawResult;

            if (linkedCts.IsCancellationRequested ||
                !WindowScope.IsActive ||
                WorkspaceEpoch != expectedEpoch ||
                Volatile.Read(ref latestWorkspaceSearchQueryId) != queryId)
            {
                return EmptySearchResult(queryId, expectedEpoch, pattern, prepared.UserQuery);
            }

            await InvokeOnUiAsync(() =>
            {
                if (linkedCts.IsCancellationRequested ||
                    !WindowScope.IsActive ||
                    WorkspaceEpoch != expectedEpoch ||
                    Volatile.Read(ref latestWorkspaceSearchQueryId) != queryId)
                {
                    return false;
                }

                if (preservedExcludedMatchIds is not null)
                {
                    var validIds = new HashSet<string>(StringComparer.Ordinal);
                    for (int f = 0; f < result.Files.Count; f++)
                    {
                        var matches = result.Files[f].Matches;
                        for (int m = 0; m < matches.Count; m++)
                        {
                            var id = matches[m].MatchId;
                            if (preservedExcludedMatchIds.Contains(id))
                                validIds.Add(id);
                        }
                    }
                    workspaceSearchExcludedMatchIds.Value = validIds;
                }

                workspaceSearchResult.Value = result;
                workspaceSearchStreamingFiles.Value = result.Files;
                workspaceSearchRunning.Value = false;
                workspaceSearchTruncatedWarning.Value = result.IsTruncated
                    ? L("search.truncated", result.TotalMatchCount, result.MatchedFileCount)
                    : null;
                return true;
            }, CancellationToken.None).ConfigureAwait(false);

            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (WindowScope.IsActive && uiDispatcher.IsAlive)
            {
                Post(() =>
                {
                    if (Volatile.Read(ref latestWorkspaceSearchQueryId) == queryId)
                    {
                        workspaceSearchRunning.Value = false;
                        workspaceSearchResult.Value = EmptySearchResult(queryId, expectedEpoch, pattern);
                        workspaceSearchStreamingFiles.Value = [];
                    }
                });
            }
            return EmptySearchResult(queryId, expectedEpoch, pattern);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (WindowScope.IsActive && uiDispatcher.IsAlive)
            {
                Post(() =>
                {
                    if (Volatile.Read(ref latestWorkspaceSearchQueryId) == queryId)
                    {
                        workspaceSearchRunning.Value = false;
                        workspaceSearchResult.Value = EmptySearchResult(queryId, expectedEpoch, pattern);
                        workspaceSearchStreamingFiles.Value = [];
                        workspaceSearchNotice.Value = L("search.failed", ex.Message);
                    }
                });
            }
            throw;
        }
        finally
        {
            lock (workspaceSearchGate)
            {
                if (ReferenceEquals(activeWorkspaceSearchCts, linkedCts))
                    activeWorkspaceSearchCts = null;
            }
            try { linkedCts.Dispose(); } catch { }
        }
    }

    public async Task<WorkspaceSearchReplaceExecutionResult> ReplaceAllWorkspaceMatchesAsync(
        string? replaceText = null,
        bool allowTruncated = false,
        CancellationToken ct = default)
    {
        EnsureSearchAndQuickOpenLifecycleHooked();
        if (ct.IsCancellationRequested)
            throw new OperationCanceledException(ct);

        if (!WindowScope.IsActive || !uiDispatcher.IsAlive || IsTeardownStarted)
        {
            return WorkspaceSearchReplaceExecutionResult.Failed(L("search.windowClosing"));
        }

        var expectedEpoch = WorkspaceEpoch;
        var snapshot = await InvokeOnUiAsync(() =>
        {
            if (replaceText is not null && !string.Equals(workspaceSearchReplaceText.Peek(), replaceText, StringComparison.Ordinal))
                workspaceSearchReplaceText.Value = replaceText;

            var latest = workspaceSearchResult.Peek();
            var effectiveReplace = replaceText ?? workspaceSearchReplaceText.Peek();
            if (!string.IsNullOrEmpty(effectiveReplace))
                RecordWorkspaceSearchReplaceHistoryOnUi(effectiveReplace);
            var excluded = new HashSet<string>(workspaceSearchExcludedMatchIds.Peek(), StringComparer.Ordinal);
            bool useRegex = latest?.Query?.UseRegex ?? workspaceSearchUseRegex.Peek();
            bool preserveCase = workspaceSearchPreserveCase.Peek();
            bool onlyOpenEditors = workspaceSearchOnlyOpenEditors.Peek();
            string pattern = latest?.Query?.Pattern ?? workspaceSearchPattern.Peek();
            bool matchCase = latest?.Query?.MatchCase ?? workspaceSearchMatchCase.Peek();
            bool wholeWord = latest?.Query?.WholeWord ?? workspaceSearchWholeWord.Peek();
            string includeGlob = latest?.Query?.IncludeGlob ?? workspaceSearchIncludeGlob.Peek();
            string excludeGlob = latest?.Query?.ExcludeGlob ?? workspaceSearchExcludeGlob.Peek();
            return (latest, effectiveReplace, excluded, useRegex, preserveCase, onlyOpenEditors, pattern, matchCase, wholeWord, includeGlob, excludeGlob);
        }, ct).ConfigureAwait(false);

        if (snapshot.latest is null)
        {
            var msg = L("search.noReplaceResults");
            Post(() => workspaceSearchNotice.Value = msg);
            return WorkspaceSearchReplaceExecutionResult.Blocked(
                WorkspaceSearchReplaceBlockReason.NoMatchesToReplace,
                msg);
        }

        if (snapshot.latest.WorkspaceEpoch != expectedEpoch)
        {
            var staleMsg = L("search.staleWorkspace");
            Post(() => workspaceSearchNotice.Value = staleMsg);
            return WorkspaceSearchReplaceExecutionResult.Failed(staleMsg);
        }

        var plan = WorkspaceSearchReplacePlanner.BuildReplacePlan(
            searchResult: snapshot.latest,
            replacePattern: snapshot.effectiveReplace,
            useRegex: snapshot.useRegex,
            windowId: WindowId.Value,
            excludedMatchIds: snapshot.excluded,
            allowPartialReplaceWhenTruncated: allowTruncated,
            source: WorkspaceSearchReplacePlanner.DefaultSource);

        if (!plan.CanExecute)
        {
            var reasonMessage = plan.WarningMessage ?? L("search.replaceUnavailable");
            if (WindowScope.IsActive && uiDispatcher.IsAlive)
            {
                await InvokeOnUiAsync(() =>
                {
                    if (plan.BlockReason == WorkspaceSearchReplaceBlockReason.SearchResultTruncated)
                    {
                        workspaceSearchTruncatedWarning.Value = reasonMessage;
                        workspaceSearchNotice.Value = null;
                    }
                    else
                    {
                        workspaceSearchNotice.Value = reasonMessage;
                    }
                    return true;
                }, CancellationToken.None).ConfigureAwait(false);
            }

            return WorkspaceSearchReplaceExecutionResult.Blocked(plan.BlockReason, reasonMessage, plan);
        }

        // Convert WorkspaceSearchReplacePlan.Files (FileSummaries) into unified LanguageClientWorkspaceEdit
        // and execute through Workbench.ApplyLspWorkspaceEditAsync (preflight, single undo, dirty unopened tabs, no silent disk writes).
        Dictionary<string, List<WorkspaceSearchMatch>>? activeMatchesByUriKey = null;
        if (snapshot.preserveCase)
        {
            activeMatchesByUriKey = new Dictionary<string, List<WorkspaceSearchMatch>>(StringComparer.Ordinal);
            for (int f = 0; f < snapshot.latest.Files.Count; f++)
            {
                var file = snapshot.latest.Files[f];
                var uriKey = WorkspaceEditTransactionCoordinator.CanonicalUriKey(file.ResourceUri);
                var included = new List<WorkspaceSearchMatch>(file.Matches.Count);
                for (int m = 0; m < file.Matches.Count; m++)
                {
                    if (!snapshot.excluded.Contains(file.Matches[m].MatchId))
                        included.Add(file.Matches[m]);
                }
                if (included.Count > 0)
                    activeMatchesByUriKey[uriKey] = included;
            }
        }

        var documentEdits = new List<LanguageClientDocumentTextEdits>(plan.Files.Count);
        for (int i = 0; i < plan.Files.Count; i++)
        {
            var fileSummary = plan.Files[i];
            List<WorkspaceSearchMatch>? fileMatches = null;
            if (activeMatchesByUriKey is not null)
                activeMatchesByUriKey.TryGetValue(WorkspaceEditTransactionCoordinator.CanonicalUriKey(fileSummary.ResourceUri), out fileMatches);

            var textEdits = new List<LanguageClientTextEdit>(fileSummary.Edits.Count);
            for (int j = 0; j < fileSummary.Edits.Count; j++)
            {
                var textEdit = fileSummary.Edits[j];
                string newText = snapshot.preserveCase && fileMatches is not null && j < fileMatches.Count
                    ? ApplyPreserveCase(fileMatches[j].MatchedText, textEdit.Text)
                    : textEdit.Text;

                textEdits.Add(new LanguageClientTextEdit(
                    StartLineNumber: textEdit.Range.StartLineNumber,
                    StartColumn: textEdit.Range.StartColumn,
                    EndLineNumber: textEdit.Range.EndLineNumber,
                    EndColumn: textEdit.Range.EndColumn,
                    NewText: newText));
            }

            documentEdits.Add(new LanguageClientDocumentTextEdits(
                DocumentUri: fileSummary.ResourceUri,
                Version: fileSummary.ExpectedDocumentVersion,
                Edits: textEdits));
        }

        var workspaceEdit = new LanguageClientWorkspaceEdit(
            DocumentEdits: documentEdits,
            ResourceOperations: []);

        if (WindowScope.IsActive && uiDispatcher.IsAlive)
        {
            await InvokeOnUiAsync(() =>
            {
                workspaceSearchReplacing.Value = true;
                workspaceSearchNotice.Value = null;
                return true;
            }, ct).ConfigureAwait(false);
        }

        LspWorkspaceEditApplyResult applyResult;
        try
        {
            applyResult = await ApplyLspWorkspaceEditAsync(
                workspaceEdit,
                source: WorkspaceSearchReplacePlanner.DefaultSource,
                openModifiedUnopenedFilesInTab: true,
                cancellation: ct).ConfigureAwait(false);
        }
        finally
        {
            if (WindowScope.IsActive && uiDispatcher.IsAlive)
                Post(() => workspaceSearchReplacing.Value = false);
        }

        if (!applyResult.Applied)
        {
            var failureMessage = applyResult.FailureReason ?? L("search.replaceNotApplied");
            if (WindowScope.IsActive && uiDispatcher.IsAlive)
            {
                await InvokeOnUiAsync(() =>
                {
                    workspaceSearchNotice.Value = failureMessage;
                    return true;
                }, CancellationToken.None).ConfigureAwait(false);
            }

            return WorkspaceSearchReplaceExecutionResult.Failed(failureMessage, plan, applyResult);
        }

        // Refresh workspace search results after successful replacement so the UI reflects updated dirty buffers.
        if (WindowScope.IsActive && uiDispatcher.IsAlive && WorkspaceEpoch == expectedEpoch && !string.IsNullOrEmpty(snapshot.pattern))
        {
            try
            {
                await SearchWorkspaceCoreAsync(
                    snapshot.pattern,
                    matchCase: snapshot.matchCase,
                    wholeWord: snapshot.wholeWord,
                    useRegex: snapshot.useRegex,
                    includeGlob: snapshot.includeGlob,
                    excludeGlob: snapshot.excludeGlob,
                    onlyOpenEditors: snapshot.onlyOpenEditors,
                    recordHistory: false,
                    preservedExcludedMatchIds: null,
                    ct: ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Ignore superseded refresh cancellation after replace already succeeded.
            }
        }

        var successMessage = plan.IsPartialReplaceOfTruncatedResults
            ? L("search.partialReplaced", applyResult.ModifiedFiles.Count, plan.TotalReplacementCount)
            : L("search.replaced", applyResult.ModifiedFiles.Count, plan.TotalReplacementCount);

        if (WindowScope.IsActive && uiDispatcher.IsAlive && WorkspaceEpoch == expectedEpoch)
        {
            await InvokeOnUiAsync(() =>
            {
                workspaceSearchNotice.Value = successMessage;
                return true;
            }, CancellationToken.None).ConfigureAwait(false);
        }

        return new WorkspaceSearchReplaceExecutionResult(
            Applied: true,
            BlockReason: WorkspaceSearchReplaceBlockReason.None,
            Message: successMessage,
            IsBlockedByTruncation: false,
            IsPartialReplaceOfTruncatedResults: plan.IsPartialReplaceOfTruncatedResults,
            ReplacedMatchCount: plan.TotalReplacementCount,
            ExcludedMatchCount: plan.ExcludedMatchCount,
            ModifiedFiles: applyResult.ModifiedFiles,
            OpenedUnopenedFiles: applyResult.OpenedUnopenedFiles,
            Plan: plan,
            EditResult: applyResult);
    }

    public async Task<bool> NavigateToSearchMatchAsync(
        WorkspaceSearchFileResult file,
        WorkspaceSearchMatch match,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(match);
        EnsureSearchAndQuickOpenLifecycleHooked();

        if (!WindowScope.IsActive || !uiDispatcher.IsAlive || IsTeardownStarted || ct.IsCancellationRequested)
            return false;

        var targetUri = file.ResourceUri.IsFile
            ? file.ResourceUri
            : WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(Path.GetFullPath(file.FilePath)));

        var navigated = await NavigateToFileRangeAsync(
            targetUri,
            startLineNumber: match.StartLineNumber,
            startColumn: match.StartColumn,
            endLineNumber: match.EndLineNumber,
            endColumn: match.EndColumn,
            selectionSource: "search",
            ct: ct).ConfigureAwait(false);

        if (navigated && WindowScope.IsActive && uiDispatcher.IsAlive)
        {
            await InvokeOnUiAsync(() =>
            {
                workspaceSearchSelectedMatchId.Value = match.MatchId;
                RecordRecentFilePathOnUi(file.FilePath);
                return true;
            }, CancellationToken.None).ConfigureAwait(false);
        }

        return navigated;
    }

    public async Task<WorkspaceSearchReplaceExecutionResult> ReplaceSingleWorkspaceMatchAsync(
        WorkspaceSearchFileResult file,
        WorkspaceSearchMatch match,
        string? replaceText = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(match);
        EnsureSearchAndQuickOpenLifecycleHooked();

        if (ct.IsCancellationRequested)
            throw new OperationCanceledException(ct);

        if (!WindowScope.IsActive || !uiDispatcher.IsAlive || IsTeardownStarted)
            return WorkspaceSearchReplaceExecutionResult.Failed(L("search.windowClosing"));

        var expectedEpoch = WorkspaceEpoch;
        var snapshot = await InvokeOnUiAsync(() =>
        {
            if (replaceText is not null && !string.Equals(workspaceSearchReplaceText.Peek(), replaceText, StringComparison.Ordinal))
                workspaceSearchReplaceText.Value = replaceText;

            var latest = workspaceSearchResult.Peek();
            var effectiveReplace = replaceText ?? workspaceSearchReplaceText.Peek();
            if (!string.IsNullOrEmpty(effectiveReplace))
                RecordWorkspaceSearchReplaceHistoryOnUi(effectiveReplace);

            bool useRegex = latest?.Query?.UseRegex ?? workspaceSearchUseRegex.Peek();
            bool preserveCase = workspaceSearchPreserveCase.Peek();
            bool onlyOpenEditors = workspaceSearchOnlyOpenEditors.Peek();
            string pattern = latest?.Query?.Pattern ?? workspaceSearchPattern.Peek();
            bool matchCase = latest?.Query?.MatchCase ?? workspaceSearchMatchCase.Peek();
            bool wholeWord = latest?.Query?.WholeWord ?? workspaceSearchWholeWord.Peek();
            string includeGlob = latest?.Query?.IncludeGlob ?? workspaceSearchIncludeGlob.Peek();
            string excludeGlob = latest?.Query?.ExcludeGlob ?? workspaceSearchExcludeGlob.Peek();
            var preservedExcluded = CaptureExcludedIdsOutsideFile(workspaceSearchExcludedMatchIds.Peek(), file);

            return (latest, effectiveReplace, useRegex, preserveCase, onlyOpenEditors, pattern, matchCase, wholeWord, includeGlob, excludeGlob, preservedExcluded);
        }, ct).ConfigureAwait(false);

        if (snapshot.latest is not null && snapshot.latest.WorkspaceEpoch != expectedEpoch)
        {
            var staleMsg = L("search.staleWorkspace");
            Post(() => workspaceSearchNotice.Value = staleMsg);
            return WorkspaceSearchReplaceExecutionResult.Failed(staleMsg);
        }

        var range = match.Range;
        if (!range.IsOrdered || range.StartLineNumber < 1 || range.StartColumn < 1 || range.EndLineNumber < 1 || range.EndColumn < 1)
        {
            var badRange = L("search.invalidRange");
            Post(() => workspaceSearchNotice.Value = badRange);
            return WorkspaceSearchReplaceExecutionResult.Blocked(WorkspaceSearchReplaceBlockReason.InvalidReplacementText, badRange);
        }

        var replacement = ComputeWorkspaceReplacementText(snapshot.effectiveReplace, match, snapshot.useRegex, snapshot.preserveCase);
        if (!ValidateSearchReplacementText(replacement, file.RelativePath, out var validationError))
        {
            Post(() => workspaceSearchNotice.Value = validationError);
            return WorkspaceSearchReplaceExecutionResult.Blocked(WorkspaceSearchReplaceBlockReason.InvalidReplacementText, validationError!);
        }

        var canonicalUri = file.ResourceUri.IsFile
            ? WorkspaceEditTransactionCoordinator.CanonicalizeUri(file.ResourceUri)
            : WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(Path.GetFullPath(file.FilePath)));

        var workspaceEdit = new LanguageClientWorkspaceEdit(
            DocumentEdits:
            [
                new LanguageClientDocumentTextEdits(
                    DocumentUri: canonicalUri,
                    Version: file.DocumentVersion,
                    Edits:
                    [
                        new LanguageClientTextEdit(
                            StartLineNumber: range.StartLineNumber,
                            StartColumn: range.StartColumn,
                            EndLineNumber: range.EndLineNumber,
                            EndColumn: range.EndColumn,
                            NewText: replacement),
                    ]),
            ],
            ResourceOperations: []);

        return await ExecuteTargetedSearchReplaceAsync(
            workspaceEdit,
            source: "search.replaceMatch",
            replacedMatchCount: 1,
            fileDisplayName: Path.GetFileName(file.FilePath),
            expectedEpoch: expectedEpoch,
            pattern: snapshot.pattern,
            matchCase: snapshot.matchCase,
            wholeWord: snapshot.wholeWord,
            useRegex: snapshot.useRegex,
            includeGlob: snapshot.includeGlob,
            excludeGlob: snapshot.excludeGlob,
            onlyOpenEditors: snapshot.onlyOpenEditors,
            preservedExcludedMatchIds: snapshot.preservedExcluded,
            ct: ct).ConfigureAwait(false);
    }

    public async Task<WorkspaceSearchReplaceExecutionResult> ReplaceFileWorkspaceMatchesAsync(
        WorkspaceSearchFileResult file,
        string? replaceText = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        EnsureSearchAndQuickOpenLifecycleHooked();

        if (ct.IsCancellationRequested)
            throw new OperationCanceledException(ct);

        if (!WindowScope.IsActive || !uiDispatcher.IsAlive || IsTeardownStarted)
            return WorkspaceSearchReplaceExecutionResult.Failed(L("search.windowClosing"));

        var expectedEpoch = WorkspaceEpoch;
        var snapshot = await InvokeOnUiAsync(() =>
        {
            if (replaceText is not null && !string.Equals(workspaceSearchReplaceText.Peek(), replaceText, StringComparison.Ordinal))
                workspaceSearchReplaceText.Value = replaceText;

            var latest = workspaceSearchResult.Peek();
            var effectiveReplace = replaceText ?? workspaceSearchReplaceText.Peek();
            if (!string.IsNullOrEmpty(effectiveReplace))
                RecordWorkspaceSearchReplaceHistoryOnUi(effectiveReplace);

            var currentExcluded = workspaceSearchExcludedMatchIds.Peek();
            var excludedCopy = new HashSet<string>(currentExcluded, StringComparer.Ordinal);
            bool useRegex = latest?.Query?.UseRegex ?? workspaceSearchUseRegex.Peek();
            bool preserveCase = workspaceSearchPreserveCase.Peek();
            bool onlyOpenEditors = workspaceSearchOnlyOpenEditors.Peek();
            string pattern = latest?.Query?.Pattern ?? workspaceSearchPattern.Peek();
            bool matchCase = latest?.Query?.MatchCase ?? workspaceSearchMatchCase.Peek();
            bool wholeWord = latest?.Query?.WholeWord ?? workspaceSearchWholeWord.Peek();
            string includeGlob = latest?.Query?.IncludeGlob ?? workspaceSearchIncludeGlob.Peek();
            string excludeGlob = latest?.Query?.ExcludeGlob ?? workspaceSearchExcludeGlob.Peek();
            var preservedExcluded = CaptureExcludedIdsOutsideFile(currentExcluded, file);

            return (latest, effectiveReplace, excludedCopy, useRegex, preserveCase, onlyOpenEditors, pattern, matchCase, wholeWord, includeGlob, excludeGlob, preservedExcluded);
        }, ct).ConfigureAwait(false);

        if (snapshot.latest is not null && snapshot.latest.WorkspaceEpoch != expectedEpoch)
        {
            var staleMsg = L("search.staleWorkspace");
            Post(() => workspaceSearchNotice.Value = staleMsg);
            return WorkspaceSearchReplaceExecutionResult.Failed(staleMsg);
        }

        var textEdits = new List<LanguageClientTextEdit>(file.Matches.Count);
        OneBasedPosition? lastEnd = null;
        for (int i = 0; i < file.Matches.Count; i++)
        {
            var match = file.Matches[i];
            if (snapshot.excludedCopy.Contains(match.MatchId))
                continue;

            var range = match.Range;
            if (!range.IsOrdered || range.StartLineNumber < 1 || range.StartColumn < 1 || range.EndLineNumber < 1 || range.EndColumn < 1)
            {
                var badRange = L("search.invalidFileRange");
                Post(() => workspaceSearchNotice.Value = badRange);
                return WorkspaceSearchReplaceExecutionResult.Blocked(WorkspaceSearchReplaceBlockReason.InvalidReplacementText, badRange);
            }

            if (lastEnd.HasValue && range.Start < lastEnd.Value)
            {
                var overlapErr = L("search.overlap");
                Post(() => workspaceSearchNotice.Value = overlapErr);
                return WorkspaceSearchReplaceExecutionResult.Blocked(WorkspaceSearchReplaceBlockReason.OverlappingMatches, overlapErr);
            }
            lastEnd = range.End;

            var replacement = ComputeWorkspaceReplacementText(snapshot.effectiveReplace, match, snapshot.useRegex, snapshot.preserveCase);
            if (!ValidateSearchReplacementText(replacement, file.RelativePath, out var validationError))
            {
                Post(() => workspaceSearchNotice.Value = validationError);
                return WorkspaceSearchReplaceExecutionResult.Blocked(WorkspaceSearchReplaceBlockReason.InvalidReplacementText, validationError!);
            }

            textEdits.Add(new LanguageClientTextEdit(
                StartLineNumber: range.StartLineNumber,
                StartColumn: range.StartColumn,
                EndLineNumber: range.EndLineNumber,
                EndColumn: range.EndColumn,
                NewText: replacement));
        }

        if (textEdits.Count == 0)
        {
            var noMatches = L("search.noFileMatches");
            Post(() => workspaceSearchNotice.Value = noMatches);
            return WorkspaceSearchReplaceExecutionResult.Blocked(WorkspaceSearchReplaceBlockReason.NoMatchesToReplace, noMatches);
        }

        var canonicalUri = file.ResourceUri.IsFile
            ? WorkspaceEditTransactionCoordinator.CanonicalizeUri(file.ResourceUri)
            : WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(Path.GetFullPath(file.FilePath)));

        var workspaceEdit = new LanguageClientWorkspaceEdit(
            DocumentEdits:
            [
                new LanguageClientDocumentTextEdits(
                    DocumentUri: canonicalUri,
                    Version: file.DocumentVersion,
                    Edits: textEdits),
            ],
            ResourceOperations: []);

        return await ExecuteTargetedSearchReplaceAsync(
            workspaceEdit,
            source: "search.replaceFile",
            replacedMatchCount: textEdits.Count,
            fileDisplayName: Path.GetFileName(file.FilePath),
            expectedEpoch: expectedEpoch,
            pattern: snapshot.pattern,
            matchCase: snapshot.matchCase,
            wholeWord: snapshot.wholeWord,
            useRegex: snapshot.useRegex,
            includeGlob: snapshot.includeGlob,
            excludeGlob: snapshot.excludeGlob,
            onlyOpenEditors: snapshot.onlyOpenEditors,
            preservedExcludedMatchIds: snapshot.preservedExcluded,
            ct: ct).ConfigureAwait(false);
    }

    private async Task<WorkspaceSearchReplaceExecutionResult> ExecuteTargetedSearchReplaceAsync(
        LanguageClientWorkspaceEdit workspaceEdit,
        string source,
        int replacedMatchCount,
        string fileDisplayName,
        long expectedEpoch,
        string pattern,
        bool matchCase,
        bool wholeWord,
        bool useRegex,
        string includeGlob,
        string excludeGlob,
        bool onlyOpenEditors,
        HashSet<string> preservedExcludedMatchIds,
        CancellationToken ct)
    {
        if (WindowScope.IsActive && uiDispatcher.IsAlive)
        {
            await InvokeOnUiAsync(() =>
            {
                workspaceSearchReplacing.Value = true;
                workspaceSearchNotice.Value = null;
                return true;
            }, ct).ConfigureAwait(false);
        }

        LspWorkspaceEditApplyResult applyResult;
        try
        {
            applyResult = await ApplyLspWorkspaceEditAsync(
                workspaceEdit,
                source: source,
                openModifiedUnopenedFilesInTab: true,
                cancellation: ct).ConfigureAwait(false);
        }
        finally
        {
            if (WindowScope.IsActive && uiDispatcher.IsAlive)
                Post(() => workspaceSearchReplacing.Value = false);
        }

        if (!applyResult.Applied)
        {
            var failureMessage = applyResult.FailureReason ?? L("search.replaceFailed");
            if (WindowScope.IsActive && uiDispatcher.IsAlive)
            {
                await InvokeOnUiAsync(() =>
                {
                    workspaceSearchNotice.Value = failureMessage;
                    return true;
                }, CancellationToken.None).ConfigureAwait(false);
            }

            return WorkspaceSearchReplaceExecutionResult.Failed(failureMessage, plan: null, editResult: applyResult);
        }

        if (WindowScope.IsActive && uiDispatcher.IsAlive && WorkspaceEpoch == expectedEpoch && !string.IsNullOrEmpty(pattern))
        {
            try
            {
                await SearchWorkspaceCoreAsync(
                    pattern,
                    matchCase: matchCase,
                    wholeWord: wholeWord,
                    useRegex: useRegex,
                    includeGlob: includeGlob,
                    excludeGlob: excludeGlob,
                    onlyOpenEditors: onlyOpenEditors,
                    recordHistory: false,
                    preservedExcludedMatchIds: preservedExcludedMatchIds,
                    ct: ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
            }
        }

        var successMessage = L("search.fileReplaced", fileDisplayName, replacedMatchCount);
        if (WindowScope.IsActive && uiDispatcher.IsAlive && WorkspaceEpoch == expectedEpoch)
        {
            await InvokeOnUiAsync(() =>
            {
                workspaceSearchNotice.Value = successMessage;
                return true;
            }, CancellationToken.None).ConfigureAwait(false);
        }

        return new WorkspaceSearchReplaceExecutionResult(
            Applied: true,
            BlockReason: WorkspaceSearchReplaceBlockReason.None,
            Message: successMessage,
            IsBlockedByTruncation: false,
            IsPartialReplaceOfTruncatedResults: false,
            ReplacedMatchCount: replacedMatchCount,
            ExcludedMatchCount: preservedExcludedMatchIds.Count,
            ModifiedFiles: applyResult.ModifiedFiles,
            OpenedUnopenedFiles: applyResult.OpenedUnopenedFiles,
            Plan: null,
            EditResult: applyResult);
    }

    public void SetWorkspaceSearchOptions(
        bool? matchCase = null,
        bool? wholeWord = null,
        bool? useRegex = null,
        string? includeGlob = null,
        string? excludeGlob = null,
        bool? preserveCase = null,
        bool? onlyOpenEditors = null) => RunSearchUiMutation(() =>
    {
        EnsureSearchAndQuickOpenLifecycleHooked();
        bool researchNeeded = false;
        if (matchCase.HasValue && workspaceSearchMatchCase.Peek() != matchCase.Value)
        {
            workspaceSearchMatchCase.Value = matchCase.Value;
            researchNeeded = true;
        }
        if (wholeWord.HasValue && workspaceSearchWholeWord.Peek() != wholeWord.Value)
        {
            workspaceSearchWholeWord.Value = wholeWord.Value;
            researchNeeded = true;
        }
        if (useRegex.HasValue && workspaceSearchUseRegex.Peek() != useRegex.Value)
        {
            workspaceSearchUseRegex.Value = useRegex.Value;
            researchNeeded = true;
        }
        if (preserveCase.HasValue && workspaceSearchPreserveCase.Peek() != preserveCase.Value)
        {
            workspaceSearchPreserveCase.Value = preserveCase.Value;
        }
        if (onlyOpenEditors.HasValue && workspaceSearchOnlyOpenEditors.Peek() != onlyOpenEditors.Value)
        {
            workspaceSearchOnlyOpenEditors.Value = onlyOpenEditors.Value;
            researchNeeded = true;
        }
        if (includeGlob is not null && !string.Equals(workspaceSearchIncludeGlob.Peek(), includeGlob, StringComparison.Ordinal))
        {
            workspaceSearchIncludeGlob.Value = includeGlob;
            researchNeeded = true;
        }
        if (excludeGlob is not null && !string.Equals(workspaceSearchExcludeGlob.Peek(), excludeGlob, StringComparison.Ordinal))
        {
            workspaceSearchExcludeGlob.Value = excludeGlob;
            researchNeeded = true;
        }

        if (researchNeeded && !string.IsNullOrEmpty(workspaceSearchPattern.Peek()))
            ScheduleDebouncedWorkspaceSearchOnUi(immediate: false);
    });

    public void SetWorkspaceSearchPreserveCase(bool preserveCase) => RunSearchUiMutation(() =>
    {
        EnsureSearchAndQuickOpenLifecycleHooked();
        if (workspaceSearchPreserveCase.Peek() != preserveCase)
            workspaceSearchPreserveCase.Value = preserveCase;
    });

    public void SetWorkspaceReplaceText(string replaceText) => RunSearchUiMutation(() =>
    {
        EnsureSearchAndQuickOpenLifecycleHooked();
        workspaceSearchReplaceHistoryCursor = -1;
        var next = replaceText ?? string.Empty;
        if (!string.Equals(workspaceSearchReplaceText.Peek(), next, StringComparison.Ordinal))
            workspaceSearchReplaceText.Value = next;
    });

    public void ExcludeWorkspaceSearchMatch(string matchId)
    {
        if (string.IsNullOrWhiteSpace(matchId))
            return;

        RunSearchUiMutation(() =>
        {
            var next = new HashSet<string>(workspaceSearchExcludedMatchIds.Peek(), StringComparer.Ordinal);
            if (next.Add(matchId))
                workspaceSearchExcludedMatchIds.Value = next;
        });
    }

    public void ExcludeWorkspaceSearchFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return;

        RunSearchUiMutation(() =>
        {
            var files = workspaceSearchResult.Peek()?.Files ?? workspaceSearchStreamingFiles.Peek();
            HashSet<string>? next = null;
            for (int f = 0; f < files.Count; f++)
            {
                var candidate = files[f];
                if (!Documents.PathComparer.Equals(candidate.FilePath, filePath))
                    continue;

                next ??= new HashSet<string>(workspaceSearchExcludedMatchIds.Peek(), StringComparer.Ordinal);
                bool addedAny = false;
                for (int m = 0; m < candidate.Matches.Count; m++)
                {
                    if (next.Add(candidate.Matches[m].MatchId))
                        addedAny = true;
                }

                if (addedAny)
                    workspaceSearchExcludedMatchIds.Value = next;
                break;
            }
        });
    }

    public void RestoreWorkspaceSearchMatch(string matchId)
    {
        if (string.IsNullOrWhiteSpace(matchId))
            return;

        RunSearchUiMutation(() =>
        {
            var next = new HashSet<string>(workspaceSearchExcludedMatchIds.Peek(), StringComparer.Ordinal);
            if (next.Remove(matchId))
                workspaceSearchExcludedMatchIds.Value = next;
        });
    }

    public void ClearExcludedWorkspaceSearchMatches() => RunSearchUiMutation(() =>
    {
        if (workspaceSearchExcludedMatchIds.Peek().Count > 0)
            workspaceSearchExcludedMatchIds.Value = new HashSet<string>(StringComparer.Ordinal);
    });

    public void ToggleWorkspaceSearchFileCollapsed(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return;

        RunSearchUiMutation(() =>
        {
            var next = new HashSet<string>(workspaceSearchCollapsedFiles.Peek(), Documents.PathComparer);
            if (!next.Remove(filePath))
                next.Add(filePath);
            workspaceSearchCollapsedFiles.Value = next;
        });
    }

    public void CollapseAllWorkspaceSearchFiles() => RunSearchUiMutation(() =>
    {
        var files = workspaceSearchResult.Peek()?.Files ?? workspaceSearchStreamingFiles.Peek();
        var next = new HashSet<string>(Documents.PathComparer);
        for (int i = 0; i < files.Count; i++)
            next.Add(files[i].FilePath);
        workspaceSearchCollapsedFiles.Value = next;
    });

    public void ExpandAllWorkspaceSearchFiles() => RunSearchUiMutation(() =>
    {
        if (workspaceSearchCollapsedFiles.Peek().Count > 0)
            workspaceSearchCollapsedFiles.Value = new HashSet<string>(Documents.PathComparer);
    });

    public void ClearWorkspaceSearch() => RunSearchUiMutation(() =>
    {
        CancelWorkspaceSearchOperationsThreadSafe();
        workspaceSearchQueryHistoryCursor = -1;
        workspaceSearchPattern.Value = string.Empty;
        workspaceSearchRunning.Value = false;
        workspaceSearchResult.Value = null;
        workspaceSearchStreamingFiles.Value = [];
        workspaceSearchCollapsedFiles.Value = new HashSet<string>(Documents.PathComparer);
        workspaceSearchExcludedMatchIds.Value = new HashSet<string>(StringComparer.Ordinal);
        workspaceSearchSelectedMatchId.Value = null;
        workspaceSearchNotice.Value = null;
        workspaceSearchTruncatedWarning.Value = null;
    });

    // ---- Internal SearchPanel UI helpers ----

    internal void RenderSearchSidebarOnUi(NodeList heading, NodeList body)
    {
        ArgumentNullException.ThrowIfNull(heading);
        ArgumentNullException.ThrowIfNull(body);
        EnsureSearchAndQuickOpenLifecycleHooked();

        var latest = workspaceSearchResult.Value;
        var streamed = workspaceSearchStreamingFiles.Value;
        _ = workspaceSearchCollapsedFiles.Value;
        _ = workspaceSearchExcludedMatchIds.Value;
        var hasVisibleFiles = HasVisibleSearchFilesOnUi(latest?.Files ?? streamed);
        var allCollapsed = hasVisibleFiles && AreAllSearchFilesCollapsedOnUi();

        heading.Add(SearchHeaderTool(
            slot: "search-action-refresh",
            label: L("search.refresh"),
            icon: ArcIcons.RefreshCw,
            click: () =>
            {
                if (!string.IsNullOrEmpty(workspaceSearchPattern.Peek()))
                    TriggerWorkspaceSearchFromUi(immediate: true);
            }));
        heading.Add(SearchHeaderTool(
            slot: "search-action-clear",
            label: L("search.clear"),
            icon: ArcIcons.Eraser,
            click: ClearWorkspaceSearch));
        heading.Add(SearchHeaderTool(
            slot: "search-action-collapse-all",
            label: allCollapsed ? L("problems.expandAll") : L("problems.collapseAll"),
            icon: allCollapsed ? ArcIcons.ChevronsUpDown : ArcIcons.ChevronsDownUp,
            click: () =>
            {
                if (AreAllSearchFilesCollapsedOnUi())
                    ExpandAllWorkspaceSearchFiles();
                else
                    CollapseAllWorkspaceSearchFiles();
            },
            extraAttrName: "data-collapsed",
            extraAttrValue: allCollapsed ? "true" : "false"));

        body.Add(new SearchPanel(this));
    }

    private static Node SearchHeaderTool(
        string slot,
        string label,
        AwAUI.Svg.SvgDocument icon,
        Action click,
        string? extraAttrName = null,
        string? extraAttrValue = null)
    {
        var button = ActionButton(label, "wb-tool", click, Glyph(icon, 15));
        button.Attributes["data-slot"] = slot;
        if (!string.IsNullOrEmpty(extraAttrName) && extraAttrValue is not null)
            button.Attributes[extraAttrName] = extraAttrValue;

        return new Tooltip
        {
            Key = slot,
            Content = label,
            Side = AwAUI.Controls.Primitives.Side.Bottom,
            Children = [button],
        };
    }

    internal void UpdateWorkspaceSearchPatternFromUi(string pattern)
    {
        EnsureSearchAndQuickOpenLifecycleHooked();
        workspaceSearchQueryHistoryCursor = -1;
        var next = pattern ?? string.Empty;
        workspaceSearchPattern.Value = next;
        if (string.IsNullOrEmpty(next))
        {
            CancelWorkspaceSearchOperationsThreadSafe();
            workspaceSearchRunning.Value = false;
            workspaceSearchResult.Value = null;
            workspaceSearchStreamingFiles.Value = [];
            workspaceSearchNotice.Value = null;
            workspaceSearchTruncatedWarning.Value = null;
            return;
        }

        ScheduleDebouncedWorkspaceSearchOnUi(immediate: false);
    }

    internal void TriggerWorkspaceSearchFromUi(bool immediate = true)
    {
        EnsureSearchAndQuickOpenLifecycleHooked();
        var currentPattern = workspaceSearchPattern.Peek();
        if (immediate && !string.IsNullOrEmpty(currentPattern))
            RecordWorkspaceSearchQueryHistoryOnUi(currentPattern);
        ScheduleDebouncedWorkspaceSearchOnUi(immediate);
    }

    internal void ToggleWorkspaceSearchReplaceExpandedOnUi() =>
        workspaceSearchReplaceExpanded.Value = !workspaceSearchReplaceExpanded.Peek();

    internal void ToggleWorkspaceSearchDetailsExpandedOnUi() =>
        workspaceSearchDetailsExpanded.Value = !workspaceSearchDetailsExpanded.Peek();

    internal void ToggleWorkspaceSearchPreserveCaseOnUi() =>
        workspaceSearchPreserveCase.Value = !workspaceSearchPreserveCase.Peek();

    internal void ToggleWorkspaceSearchOnlyOpenEditorsOnUi()
    {
        EnsureSearchAndQuickOpenLifecycleHooked();
        workspaceSearchOnlyOpenEditors.Value = !workspaceSearchOnlyOpenEditors.Peek();
        if (!string.IsNullOrEmpty(workspaceSearchPattern.Peek()))
            ScheduleDebouncedWorkspaceSearchOnUi(immediate: true);
    }

    internal void RecordWorkspaceSearchQueryHistoryOnUi(string query)
    {
        if (string.IsNullOrEmpty(query))
            return;

        RecordSearchInputHistoryItem(workspaceSearchQueryHistory, query);
        workspaceSearchQueryHistoryCursor = -1;
        workspaceSearchQueryHistoryDraft = string.Empty;
    }

    internal void RecordWorkspaceSearchReplaceHistoryOnUi(string replaceText)
    {
        if (string.IsNullOrEmpty(replaceText))
            return;

        RecordSearchInputHistoryItem(workspaceSearchReplaceHistory, replaceText);
        workspaceSearchReplaceHistoryCursor = -1;
        workspaceSearchReplaceHistoryDraft = string.Empty;
    }

    internal bool NavigateWorkspaceSearchQueryHistoryOnUi(int delta)
    {
        if (workspaceSearchQueryHistory.Count == 0 || delta == 0)
            return false;

        var currentText = workspaceSearchPattern.Peek();
        if (!TryStepSearchInputHistory(
                workspaceSearchQueryHistory,
                ref workspaceSearchQueryHistoryCursor,
                ref workspaceSearchQueryHistoryDraft,
                currentText,
                delta,
                out var nextText))
        {
            return false;
        }

        workspaceSearchPattern.Value = nextText;
        if (string.IsNullOrEmpty(nextText))
        {
            CancelWorkspaceSearchOperationsThreadSafe();
            workspaceSearchRunning.Value = false;
            workspaceSearchResult.Value = null;
            workspaceSearchStreamingFiles.Value = [];
            workspaceSearchNotice.Value = null;
            workspaceSearchTruncatedWarning.Value = null;
        }
        else
        {
            ScheduleDebouncedWorkspaceSearchOnUi(immediate: false, recordHistory: false);
        }

        return true;
    }

    internal bool NavigateWorkspaceSearchReplaceHistoryOnUi(int delta)
    {
        if (workspaceSearchReplaceHistory.Count == 0 || delta == 0)
            return false;

        var currentText = workspaceSearchReplaceText.Peek();
        if (!TryStepSearchInputHistory(
                workspaceSearchReplaceHistory,
                ref workspaceSearchReplaceHistoryCursor,
                ref workspaceSearchReplaceHistoryDraft,
                currentText,
                delta,
                out var nextText))
        {
            return false;
        }

        workspaceSearchReplaceText.Value = nextText;
        return true;
    }

    private static void RecordSearchInputHistoryItem(List<string> history, string value)
    {
        for (int i = history.Count - 1; i >= 0; i--)
        {
            if (string.Equals(history[i], value, StringComparison.Ordinal))
                history.RemoveAt(i);
        }

        history.Add(value);
        while (history.Count > MaxSearchInputHistoryCount)
            history.RemoveAt(0);
    }

    private static bool TryStepSearchInputHistory(
        List<string> history,
        ref int cursor,
        ref string draft,
        string currentText,
        int delta,
        out string nextText)
    {
        if (delta < 0)
        {
            if (cursor == -1)
            {
                draft = currentText;
                if (history.Count >= 2 && string.Equals(history[^1], currentText, StringComparison.Ordinal))
                    cursor = history.Count - 2;
                else
                    cursor = history.Count - 1;
            }
            else if (cursor > 0)
            {
                cursor--;
            }

            nextText = history[cursor];
            return true;
        }

        if (cursor == -1)
        {
            nextText = currentText;
            return false;
        }

        if (cursor < history.Count - 1)
        {
            cursor++;
            nextText = history[cursor];
            return true;
        }

        cursor = -1;
        nextText = draft;
        return true;
    }

    internal void TriggerNavigateToSearchMatchFromUi(WorkspaceSearchFileResult file, WorkspaceSearchMatch match)
    {
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive)
            return;

        Tasks.Track(
            DiagnosticCategories.Window,
            "search.navigate",
            NavigateToSearchMatchSafeAsync(file, match),
            WorkspaceEpoch);
    }

    internal void TriggerReplaceAllFromUi(bool allowTruncated)
    {
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive)
            return;

        Tasks.Track(
            DiagnosticCategories.Window,
            "search.replaceAll",
            ReplaceAllFromUiSafeAsync(allowTruncated),
            WorkspaceEpoch);
    }

    internal void TriggerReplaceSingleMatchFromUi(WorkspaceSearchFileResult file, WorkspaceSearchMatch match)
    {
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive)
            return;

        Tasks.Track(
            DiagnosticCategories.Window,
            "search.replaceMatch",
            ReplaceSingleMatchFromUiSafeAsync(file, match),
            WorkspaceEpoch);
    }

    internal void TriggerReplaceFileMatchesFromUi(WorkspaceSearchFileResult file)
    {
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive)
            return;

        Tasks.Track(
            DiagnosticCategories.Window,
            "search.replaceFile",
            ReplaceFileMatchesFromUiSafeAsync(file),
            WorkspaceEpoch);
    }

    private async Task NavigateToSearchMatchSafeAsync(WorkspaceSearchFileResult file, WorkspaceSearchMatch match)
    {
        try
        {
            await NavigateToSearchMatchAsync(file, match, WindowScope.LifetimeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Post(() => workspaceSearchNotice.Value = L("search.openMatchFailed", ex.Message));
        }
    }

    private async Task ReplaceAllFromUiSafeAsync(bool allowTruncated)
    {
        try
        {
            await ReplaceAllWorkspaceMatchesAsync(replaceText: null, allowTruncated: allowTruncated, ct: WindowScope.LifetimeToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Post(() => workspaceSearchNotice.Value = L("search.crossFileReplaceFailed", ex.Message));
        }
    }

    private async Task ReplaceSingleMatchFromUiSafeAsync(WorkspaceSearchFileResult file, WorkspaceSearchMatch match)
    {
        try
        {
            await ReplaceSingleWorkspaceMatchAsync(file, match, replaceText: null, ct: WindowScope.LifetimeToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Post(() => workspaceSearchNotice.Value = L("search.singleReplaceFailed", ex.Message));
        }
    }

    private async Task ReplaceFileMatchesFromUiSafeAsync(WorkspaceSearchFileResult file)
    {
        try
        {
            await ReplaceFileWorkspaceMatchesAsync(file, replaceText: null, ct: WindowScope.LifetimeToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Post(() => workspaceSearchNotice.Value = L("search.fileReplaceFailed", ex.Message));
        }
    }

    private void ScheduleDebouncedWorkspaceSearchOnUi(bool immediate, bool recordHistory = true)
    {
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive)
            return;

        var pattern = workspaceSearchPattern.Peek();
        if (string.IsNullOrEmpty(pattern))
            return;

        CancellationTokenSource cts;
        lock (workspaceSearchGate)
        {
            CancelAndDisposeCtsLocked(ref searchDebounceCts);
            cts = CancellationTokenSource.CreateLinkedTokenSource(WindowScope.LifetimeToken);
            searchDebounceCts = cts;
        }

        var expectedEpoch = WorkspaceEpoch;
        Tasks.Track(
            DiagnosticCategories.Window,
            "search.workspace",
            RunDebouncedWorkspaceSearchAsync(pattern, expectedEpoch, immediate, recordHistory, cts),
            expectedEpoch);
    }

    private async Task RunDebouncedWorkspaceSearchAsync(
        string pattern,
        long expectedEpoch,
        bool immediate,
        bool recordHistory,
        CancellationTokenSource debounceCts)
    {
        try
        {
            if (!immediate)
                await Task.Delay(SearchInputDebounceMs, debounceCts.Token).ConfigureAwait(false);

            lock (workspaceSearchGate)
            {
                if (debounceCts.IsCancellationRequested || !ReferenceEquals(searchDebounceCts, debounceCts))
                    return;
                searchDebounceCts = null;
            }

            if (!WindowScope.IsActive || WorkspaceEpoch != expectedEpoch)
                return;

            await SearchWorkspaceCoreAsync(
                pattern,
                matchCase: null,
                wholeWord: null,
                useRegex: null,
                includeGlob: null,
                excludeGlob: null,
                onlyOpenEditors: null,
                recordHistory: recordHistory,
                preservedExcludedMatchIds: null,
                ct: WindowScope.LifetimeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Post(() => workspaceSearchNotice.Value = L("search.failed", ex.Message));
        }
        finally
        {
            lock (workspaceSearchGate)
            {
                if (ReferenceEquals(searchDebounceCts, debounceCts))
                    searchDebounceCts = null;
            }
            try { debounceCts.Dispose(); } catch { }
        }
    }

    private bool HasVisibleSearchFilesOnUi(IReadOnlyList<WorkspaceSearchFileResult> files)
    {
        if (files.Count == 0)
            return false;

        var excluded = workspaceSearchExcludedMatchIds.Peek();
        if (excluded.Count == 0)
            return true;

        for (int f = 0; f < files.Count; f++)
        {
            var matches = files[f].Matches;
            for (int m = 0; m < matches.Count; m++)
            {
                if (!excluded.Contains(matches[m].MatchId))
                    return true;
            }
        }
        return false;
    }

    private bool AreAllSearchFilesCollapsedOnUi()
    {
        var files = workspaceSearchResult.Peek()?.Files ?? workspaceSearchStreamingFiles.Peek();
        if (files.Count == 0)
            return false;
        var collapsed = workspaceSearchCollapsedFiles.Peek();
        var excluded = workspaceSearchExcludedMatchIds.Peek();
        bool sawVisibleFile = false;
        for (int i = 0; i < files.Count; i++)
        {
            bool hasVisibleMatch = excluded.Count == 0;
            if (!hasVisibleMatch)
            {
                var matches = files[i].Matches;
                for (int m = 0; m < matches.Count; m++)
                {
                    if (!excluded.Contains(matches[m].MatchId))
                    {
                        hasVisibleMatch = true;
                        break;
                    }
                }
            }

            if (!hasVisibleMatch)
                continue;

            sawVisibleFile = true;
            if (!collapsed.Contains(files[i].FilePath))
                return false;
        }
        return sawVisibleFile;
    }

    private OpenEditorTabSearchScope CaptureOpenEditorTabSearchScopeOnUi(IReadOnlyList<string> roots)
    {
        var openTabs = tabs.Peek();
        var pathSet = new HashSet<string>(Documents.PathComparer);
        var relativePaths = new List<string>(openTabs.Length);
        var seenRelPaths = new HashSet<string>(Documents.PathComparer);
        bool canUseRelativeIncludeGlob = true;
        int openTabCount = 0;

        for (int i = 0; i < openTabs.Length; i++)
        {
            var tab = openTabs[i];
            if (tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
                continue;

            openTabCount++;
            var fullPath = Path.GetFullPath(tab.Document.Path);
            pathSet.Add(fullPath);

            var realPath = LanguageServerConfigParser.NormalizePathWithRealTarget(fullPath);
            pathSet.Add(realPath);

            if (tab.Session.CanonicalUri.IsFile)
            {
                var uriLocal = Path.GetFullPath(tab.Session.CanonicalUri.LocalPath);
                pathSet.Add(uriLocal);
                pathSet.Add(LanguageServerConfigParser.NormalizePathWithRealTarget(uriLocal));
            }

            if (canUseRelativeIncludeGlob && TryComputeRelativePathUnderRoots(roots, fullPath, out var relPath))
            {
                if (ContainsGlobMetaChars(relPath))
                {
                    canUseRelativeIncludeGlob = false;
                }
                else if (seenRelPaths.Add(relPath))
                {
                    relativePaths.Add(relPath);
                }
            }
            else
            {
                canUseRelativeIncludeGlob = false;
            }
        }

        return new OpenEditorTabSearchScope(pathSet, relativePaths, canUseRelativeIncludeGlob, openTabCount);
    }

    private static bool TryComputeRelativePathUnderRoots(
        IReadOnlyList<string> roots,
        string fullPath,
        out string relativePath)
    {
        string? bestRoot = null;
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        for (int i = 0; i < roots.Count; i++)
        {
            var root = roots[i];
            if (!fullPath.StartsWith(root, comparison))
                continue;

            if (fullPath.Length > root.Length &&
                fullPath[root.Length] != Path.DirectorySeparatorChar &&
                fullPath[root.Length] != Path.AltDirectorySeparatorChar)
            {
                continue;
            }

            if (bestRoot is null || root.Length > bestRoot.Length)
                bestRoot = root;
        }

        if (bestRoot is null)
        {
            relativePath = string.Empty;
            return false;
        }

        relativePath = Path.GetRelativePath(bestRoot, fullPath).Replace('\\', '/');
        return !string.IsNullOrEmpty(relativePath) && !relativePath.StartsWith("..", StringComparison.Ordinal);
    }

    private static bool ContainsGlobMetaChars(string path)
    {
        for (int i = 0; i < path.Length; i++)
        {
            if (path[i] is '*' or '?' or '[' or ']' or '{' or '}' or ',' or '!')
                return true;
        }
        return false;
    }

    private static bool IsFileInOpenEditorScope(WorkspaceSearchFileResult fileResult, HashSet<string> openTabPathSet)
    {
        if (openTabPathSet.Count == 0)
            return false;

        var fullPath = Path.GetFullPath(fileResult.FilePath);
        if (openTabPathSet.Contains(fullPath))
            return true;

        var realPath = LanguageServerConfigParser.NormalizePathWithRealTarget(fullPath);
        if (openTabPathSet.Contains(realPath))
            return true;

        if (fileResult.ResourceUri.IsFile)
        {
            var uriLocal = Path.GetFullPath(fileResult.ResourceUri.LocalPath);
            if (openTabPathSet.Contains(uriLocal))
                return true;
        }

        return false;
    }

    private static WorkspaceSearchResult FilterSearchResultToOpenEditors(
        WorkspaceSearchResult rawResult,
        OpenEditorTabSearchScope openTabScope,
        WorkspaceSearchQuery userQuery)
    {
        int maxResults = Math.Max(1, userQuery.MaxResults);
        var filteredFiles = new List<WorkspaceSearchFileResult>(Math.Min(rawResult.Files.Count, openTabScope.OpenTabCount));
        int totalMatches = 0;
        bool truncated = false;

        for (int i = 0; i < rawResult.Files.Count; i++)
        {
            var file = rawResult.Files[i];
            if (!IsFileInOpenEditorScope(file, openTabScope.PathSet))
                continue;

            int remaining = maxResults - totalMatches;
            if (remaining <= 0)
            {
                truncated = true;
                break;
            }

            if (file.Matches.Count <= remaining)
            {
                filteredFiles.Add(file);
                totalMatches += file.Matches.Count;
            }
            else
            {
                var trimmedMatches = new WorkspaceSearchMatch[remaining];
                for (int m = 0; m < remaining; m++)
                    trimmedMatches[m] = file.Matches[m];

                filteredFiles.Add(file with { Matches = trimmedMatches });
                totalMatches += remaining;
                truncated = true;
                break;
            }
        }

        return new WorkspaceSearchResult(
            QueryId: rawResult.QueryId,
            WorkspaceEpoch: rawResult.WorkspaceEpoch,
            Files: filteredFiles,
            TotalMatchCount: totalMatches,
            SearchedFileCount: openTabScope.OpenTabCount,
            IsTruncated: truncated,
            InvalidPatternError: rawResult.InvalidPatternError,
            Query: userQuery);
    }

    private static HashSet<string> CaptureExcludedIdsOutsideFile(
        HashSet<string> currentExcluded,
        WorkspaceSearchFileResult modifiedFile)
    {
        if (currentExcluded.Count == 0)
            return new HashSet<string>(StringComparer.Ordinal);

        var fileIds = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < modifiedFile.Matches.Count; i++)
            fileIds.Add(modifiedFile.Matches[i].MatchId);

        var preserved = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in currentExcluded)
        {
            if (!fileIds.Contains(id))
                preserved.Add(id);
        }
        return preserved;
    }

    private bool ValidateSearchReplacementText(string replacementText, string relativePath, out string? errorMessage)
    {
        if (replacementText.Contains('\0'))
        {
            errorMessage = L("search.nullChar", relativePath);
            return false;
        }

        if (TextCoordinateConverter.HasUnpairedSurrogate(replacementText))
        {
            errorMessage = L("search.surrogate", relativePath);
            return false;
        }

        if (TextCoordinateConverter.HasInvalidOrMixedEndOfLine(replacementText))
        {
            errorMessage = L("search.lineBreak", relativePath);
            return false;
        }

        errorMessage = null;
        return true;
    }

    private IReadOnlyList<string> CollectWorkspaceSearchRootsOnUi()
    {
        var roots = new List<string>();
        var seenRealPaths = new HashSet<string>(
            OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;

            try
            {
                var full = Path.GetFullPath(path);
                if (!Directory.Exists(full))
                    return;

                var normalized = TrimRootSeparator(full);
                var real = LanguageServerConfigParser.NormalizePathWithRealTarget(normalized);
                if (seenRealPaths.Add(real))
                    roots.Add(normalized);
            }
            catch
            {
            }
        }

        var mountedRoots = workspaceRoots.Peek();
        if (mountedRoots.Count > 0)
        {
            for (int i = 0; i < mountedRoots.Count; i++)
                TryAdd(mountedRoots[i].FullPath);
            return roots;
        }

        var snapshot = ConfigurationSnapshot;
        for (int i = 0; i < snapshot.WorkspaceFolders.Count; i++)
            TryAdd(snapshot.WorkspaceFolders[i].FullPath);

        TryAdd(WorkspaceFolderPath);
        TryAdd(WorkspaceScope?.WorkspaceRootPath);
        return roots;
    }

    private Dictionary<string, OpenDocumentSearchOverlay> CaptureOpenDocumentSearchOverlaysOnUi()
    {
        var sessions = GetAllOpenSessionsCore();
        var overlays = new Dictionary<string, OpenDocumentSearchOverlay>(sessions.Count, Documents.PathComparer);
        for (int i = 0; i < sessions.Count; i++)
        {
            var session = sessions[i];
            if (session.IsDisposed || session.Buffer.IsDisposed)
                continue;

            var overlay = new OpenDocumentSearchOverlay(
                Text: session.Buffer.GetText(),
                Version: session.Buffer.Version,
                IsDirty: session.Document.Dirty,
                SessionId: session.SessionId);

            var docPath = Path.GetFullPath(session.Document.Path);
            overlays[docPath] = overlay;

            if (session.CanonicalUri.IsFile)
            {
                var uriPath = Path.GetFullPath(session.CanonicalUri.LocalPath);
                if (!Documents.PathComparer.Equals(docPath, uriPath))
                    overlays[uriPath] = overlay;
            }
        }

        return overlays;
    }

    private static WorkspaceSearchResult EmptySearchResult(
        long queryId,
        long workspaceEpoch,
        string pattern,
        WorkspaceSearchQuery? query = null) =>
        new(
            QueryId: queryId,
            WorkspaceEpoch: workspaceEpoch,
            Files: [],
            TotalMatchCount: 0,
            SearchedFileCount: 0,
            IsTruncated: false,
            InvalidPatternError: null,
            Query: query ?? new WorkspaceSearchQuery(pattern, WorkspaceEpoch: workspaceEpoch, QueryId: queryId));

    // =========================================================================
    // Public Reflection-Free API — VS Code-Style Floating Quick Open
    // =========================================================================

    public bool IsQuickOpenOpen => quickOpenSession.Peek() is not null;

    internal bool IsQuickOpenOpenOnUi => quickOpenSession.Peek() is not null;

    public string QuickOpenQuery => quickOpenSession.Peek()?.InputText.Peek() ?? string.Empty;

    public IReadOnlyList<QuickOpenEntry> VisibleQuickOpenEntries => quickOpenSession.Peek()?.Entries.Peek() ?? [];

    public void OpenQuickOpen(string initialInput = "") => RunSearchUiMutation(() =>
    {
        EnsureSearchAndQuickOpenLifecycleHooked();
        if (!WindowScope.IsActive || IsTeardownStarted)
            return;

        var rawInput = initialInput ?? string.Empty;
        var parsed = QuickOpenInputParser.Parse(rawInput);

        var existing = quickOpenSession.Peek();
        var previousFocus = existing?.PreviousFocus ?? Root?.FocusManager.FocusedElement;
        var previousTab = existing?.PreviousTab ?? current.Peek();
        var capturedTarget = existing?.CapturedTarget ?? CaptureTabTarget(previousTab);
        var capturedContext = existing?.CapturedContext
            ?? CommandService.CaptureContextSnapshotOnUi(explicitTarget: null, forEditorContextMenu: false);
        var previewOrigin = existing?.PreviewOrigin ?? previousTab?.CaptureViewState();

        // Dismiss competing overlays cleanly without restoring focus.
        if (palette.Peek())
            palette.Value = false;
        CloseEditorContextMenu(restoreFocus: false);
        CloseCodeActionMenu(restoreFocus: false);
        CancelRenameInput(restoreFocus: false);
        previousTab?.View?.HideSuggest();
        previousTab?.View?.HideHover();

        var session = new QuickOpenSession(
            previousFocus,
            previousTab,
            capturedTarget,
            capturedContext,
            previewOrigin,
            rawInput,
            parsed.Mode);

        // Preserve cached symbols if reopening on the same active document version.
        if (existing is { SymbolsLoaded: true, SymbolsDocumentUri: { } cachedUri } &&
            previousTab is { Session.IsDisposed: false } liveTab &&
            WorkspaceEditTransactionCoordinator.CanonicalUriKey(cachedUri) ==
                WorkspaceEditTransactionCoordinator.CanonicalUriKey(liveTab.Session.CanonicalUri) &&
            existing.SymbolsDocumentVersion == liveTab.Session.Buffer.Version)
        {
            session.SymbolsDocumentUri = cachedUri;
            session.SymbolsDocumentVersion = existing.SymbolsDocumentVersion;
            session.CachedDocumentSymbols = existing.CachedDocumentSymbols;
            session.SymbolsLoaded = true;
        }

        quickOpenSession.Value = session;
        CommandService.Keybindings.ClearPendingChord(ChordClearReason.FocusChanged);
        UpdatePendingChordHint(null);
        CommandService.NotifyFocusChanged();

        EnsureQuickOpenWorkspaceFilesReadyOnUi(forceRefresh: true);
        UpdateQuickOpenSessionForInputOnUi(session, rawInput);
    });

    public void SetQuickOpenInput(string input) => RunSearchUiMutation(() =>
    {
        EnsureSearchAndQuickOpenLifecycleHooked();
        var session = quickOpenSession.Peek();
        if (session is null)
            return;

        UpdateQuickOpenSessionForInputOnUi(session, input ?? string.Empty);
    });

    public async Task<bool> AcceptQuickOpenSelectionAsync(int? index = null, CancellationToken ct = default)
    {
        EnsureSearchAndQuickOpenLifecycleHooked();
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive || IsTeardownStarted || ct.IsCancellationRequested)
            return false;

        // Wait for any in-flight Quick Open async data (LSP document symbols or background file index) so acceptance is race-free.
        var pendingTask = await InvokeOnUiAsync(() =>
        {
            var session = quickOpenSession.Peek();
            if (session is null)
                return (Task?)null;

            if ((session.Mode.Peek() == QuickOpenMode.DocumentSymbol || session.Mode.Peek() == QuickOpenMode.WorkspaceSymbol) &&
                session.InFlightSymbolsTask is { IsCompleted: false } symTask)
                return symTask;

            if (session.Mode.Peek() == QuickOpenMode.File &&
                session.Entries.Peek().Count == 0 &&
                activeQuickOpenFileIndexTask is { IsCompleted: false } fileTask)
            {
                return fileTask;
            }

            return (Task?)null;
        }, ct).ConfigureAwait(false);

        if (pendingTask is not null)
        {
            try
            {
                await pendingTask.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
            }
        }

        var selection = await InvokeOnUiAsync(() =>
        {
            var session = quickOpenSession.Peek();
            if (session is null)
                return ((QuickOpenSession Session, QuickOpenEntry Entry)?)null;

            var entries = session.Entries.Peek();
            if (entries.Count == 0)
                return null;

            int chosenIndex = index ?? session.SelectedIndex.Peek();
            if (chosenIndex < 0 || chosenIndex >= entries.Count)
                return null;

            var chosen = entries[chosenIndex];

            // Clear Quick Open overlay before executing navigation/command (keep previewed scroll without reverting).
            lock (quickOpenGate)
                CancelAndDisposeCtsLocked(ref activeQuickOpenSymbolsCts);
            quickOpenSession.Value = null;
            CommandService.NotifyFocusChanged();
            return (session, chosen);
        }, ct).ConfigureAwait(false);

        if (selection is not { } picked)
            return false;

        var (session, entry) = picked;
        switch (entry.Kind)
        {
            case QuickOpenEntryKind.File:
            {
                var uri = entry.ResourceUri
                    ?? (string.IsNullOrWhiteSpace(entry.FilePath)
                        ? null
                        : WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(Path.GetFullPath(entry.FilePath))));
                if (uri is null)
                    return false;

                bool ok = await NavigateToFileRangeAsync(
                    uri,
                    startLineNumber: entry.LineNumber,
                    startColumn: entry.Column,
                    endLineNumber: entry.LineNumber,
                    endColumn: entry.Column,
                    selectionSource: "quickOpen.file",
                    ct: ct).ConfigureAwait(false);

                if (ok && !string.IsNullOrWhiteSpace(entry.FilePath) && WindowScope.IsActive && uiDispatcher.IsAlive)
                    Post(() => RecordRecentFilePathOnUi(entry.FilePath!));

                return ok;
            }

            case QuickOpenEntryKind.GoToLine:
            {
                if (entry.LineNumber is not { } targetLine)
                    return false;

                int targetCol = entry.Column ?? 1;
                return await InvokeOnUiAsync(() =>
                {
                    var tab = session.PreviousTab is { Session.IsDisposed: false } prev && tabs.Peek().Contains(prev)
                        ? prev
                        : current.Peek();
                    if (tab is null || tab.Session.IsDisposed)
                        return false;

                    if (comparison.Peek()?.Tab == tab)
                        comparison.Value = null;
                    if (!ReferenceEquals(current.Peek(), tab))
                        Activate(tab);

                    ApplyClampedNavigationOnUi(
                        tab,
                        startLineNumber: targetLine,
                        startColumn: targetCol,
                        endLineNumber: targetLine,
                        endColumn: targetCol,
                        selectionSource: "quickOpen.gotoLine");
                    return true;
                }, ct).ConfigureAwait(false);
            }

            case QuickOpenEntryKind.DocumentSymbol:
            {
                var uri = entry.ResourceUri
                    ?? session.SymbolsDocumentUri
                    ?? session.PreviousTab?.Session.CanonicalUri
                    ?? current.Peek()?.Session.CanonicalUri;
                if (uri is null)
                    return false;

                int targetLine = entry.LineNumber ?? entry.Symbol?.SelectionStartLineNumber ?? 1;
                int targetCol = entry.Column ?? entry.Symbol?.SelectionStartColumn ?? 1;

                return await NavigateToFileRangeAsync(
                    uri,
                    startLineNumber: targetLine,
                    startColumn: targetCol,
                    endLineNumber: targetLine,
                    endColumn: targetCol,
                    selectionSource: "quickOpen.symbol",
                    ct: ct).ConfigureAwait(false);
            }

            case QuickOpenEntryKind.Command:
            {
                if (string.IsNullOrWhiteSpace(entry.CommandId))
                    return false;

                await InvokeOnUiAsync(() =>
                {
                    RecordCommandPaletteMruOnUi(entry.CommandId!);
                    ActiveEditor?.FocusEditor();
                    return true;
                }, ct).ConfigureAwait(false);

                var cmdResult = await DispatchCommandAsync(
                    entry.CommandId!,
                    CommandOrigin.Palette,
                    target: session.CapturedTarget,
                    args: null,
                    expectedOwnerId: entry.CommandOwnerId,
                    expectedOwnerGeneration: entry.CommandOwnerGeneration,
                    cancellation: ct).ConfigureAwait(false);
                return cmdResult.Succeeded;
            }

            default:
                return false;
        }
    }

    public void CloseQuickOpen(bool restoreFocus = true)
    {
        lock (quickOpenGate)
            CancelAndDisposeCtsLocked(ref activeQuickOpenSymbolsCts);

        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(() => CloseQuickOpenOnUi(restoreFocus));
            return;
        }

        CloseQuickOpenOnUi(restoreFocus);
    }

    private void CloseQuickOpenOnUi(bool restoreFocus)
    {
        var existing = quickOpenSession.Peek();
        if (existing is null)
            return;

        quickOpenSession.Value = null;

        // If user preview-scrolled in GoToLine mode and cancelled with Esc, restore the prior editor view state.
        if (restoreFocus &&
            existing.HasPreviewedGoToLine &&
            existing.PreviewOrigin is { } origin &&
            existing.PreviousTab is { Session.IsDisposed: false } prevTab)
        {
            prevTab.RestoreViewState(origin);
        }

        CommandService.NotifyFocusChanged();
        if (restoreFocus)
            RestoreFocusAfterQuickOpenOnUi(existing.PreviousFocus, existing.PreviousTab);
    }

    // ---- Wave 5 Workbench.Layout.cs & Lifecycle Wiring Entries ----

    internal void AppendQuickOpenOverlayOnUi(NodeList children)
    {
        ArgumentNullException.ThrowIfNull(children);
        EnsureSearchAndQuickOpenLifecycleHooked();

        if (quickOpenSession.Value is { } session)
            children.Add(new QuickOpenOverlay(this, session) { Key = session });
    }

    internal void DetachSearchAndQuickOpenOnTeardown()
    {
        if (Interlocked.Exchange(ref searchAndQuickOpenDetached, 1) != 0)
            return;

        CancelWorkspaceSearchOperationsThreadSafe();
        CancelQuickOpenOperationsThreadSafe();
        CancelOutlineOperationsThreadSafe();

        ConfigurationChanged -= OnSearchQuickOpenConfigurationChanged;
        LanguageServerStatusChanged -= OnOutlineLanguageServerStatusChanged;
        LanguageServerDocumentBound -= OnOutlineLanguageServerDocumentBound;

        if (sessionRegistry is { } registry)
        {
            registry.SessionContentChanged -= OnOutlineSessionContentChanged;
            registry.SessionDisposed -= OnOutlineSessionDisposed;
        }

        if (uiDispatcher.CheckAccess())
        {
            quickOpenSession.Value = null;
            workspaceSearchRunning.Value = false;
            outlineLoading.Value = false;
        }
    }

    internal void OnSearchAndQuickOpenWorkspaceChanged()
    {
        var epoch = WorkspaceEpoch;
        Volatile.Write(ref lastObservedSearchWorkspaceEpoch, epoch);

        CancelWorkspaceSearchOperationsThreadSafe();
        CancelQuickOpenOperationsThreadSafe();
        CancelOutlineOperationsThreadSafe();

        void ResetOnUi()
        {
            if (Volatile.Read(ref searchAndQuickOpenDetached) != 0)
                return;

            workspaceSearchRunning.Value = false;
            workspaceSearchReplacing.Value = false;
            workspaceSearchResult.Value = null;
            workspaceSearchStreamingFiles.Value = [];
            workspaceSearchCollapsedFiles.Value = new HashSet<string>(Documents.PathComparer);
            workspaceSearchExcludedMatchIds.Value = new HashSet<string>(StringComparer.Ordinal);
            workspaceSearchSelectedMatchId.Value = null;
            workspaceSearchNotice.Value = null;
            workspaceSearchTruncatedWarning.Value = null;

            cachedQuickOpenWorkspaceFiles = [];
            cachedQuickOpenFileIndexEpoch = -1;
            cachedQuickOpenRootsSignature = "";
            cachedQuickOpenFileIndexComplete = false;
            recentOpenedFilePaths.Clear();
            if (quickOpenSession.Peek() is not null)
                quickOpenSession.Value = null;

            outlineDocumentUri = null;
            outlineSymbols.Value = [];
            outlineLoading.Value = false;
            outlineCollapsedSymbolKeys.Value = new HashSet<string>(StringComparer.Ordinal);
            outlineSelectedSymbolKey.Value = null;
        }

        if (uiDispatcher.CheckAccess())
            ResetOnUi();
        else if (uiDispatcher.IsAlive)
            Post(ResetOnUi);
    }

    internal int CachedQuickOpenFileCountForTesting => cachedQuickOpenWorkspaceFiles.Count;

    /// <summary>
    /// Releases the cached Quick Open workspace file index when Quick Open is not currently active
    /// (called from <see cref="Workbench.Memory"/> during memory trim sweeps).
    /// </summary>
    internal void InvalidateQuickOpenFileIndexIfClosedOnUi()
    {
        if (quickOpenSession.Peek() is not null)
            return;

        lock (quickOpenGate)
            CancelAndDisposeCtsLocked(ref activeQuickOpenFileIndexCts);

        cachedQuickOpenWorkspaceFiles = [];
        cachedQuickOpenFileIndexEpoch = -1;
        cachedQuickOpenRootsSignature = "";
        cachedQuickOpenFileIndexComplete = false;
    }

    // ---- Quick Open internal engine ----

    internal void MoveQuickOpenSelectionOnUi(QuickOpenSession session, int delta)
    {
        if (!ReferenceEquals(quickOpenSession.Peek(), session))
            return;

        var entries = session.Entries.Peek();
        if (entries.Count == 0)
            return;

        int currentIdx = Math.Clamp(session.SelectedIndex.Peek(), 0, entries.Count - 1);
        int nextIdx = ((currentIdx + delta) % entries.Count + entries.Count) % entries.Count;
        session.SelectedIndex.Value = nextIdx;
    }

    internal void TriggerAcceptQuickOpenFromUi(int? index = null)
    {
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive)
            return;

        Tasks.Track(
            DiagnosticCategories.Window,
            "quickopen.accept",
            AcceptQuickOpenFromUiSafeAsync(index),
            WorkspaceEpoch);
    }

    private async Task AcceptQuickOpenFromUiSafeAsync(int? index)
    {
        try
        {
            await AcceptQuickOpenSelectionAsync(index, WindowScope.LifetimeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Post(() => error.Value = ex.Message);
        }
    }

    private void UpdateQuickOpenSessionForInputOnUi(QuickOpenSession session, string rawInput)
    {
        var parsed = QuickOpenInputParser.Parse(rawInput);
        var previousMode = session.Mode.Peek();

        // If user switched out of GoToLine mode after previewing, revert the preview scroll cleanly.
        if (previousMode == QuickOpenMode.GoToLine &&
            parsed.Mode != QuickOpenMode.GoToLine &&
            session.HasPreviewedGoToLine &&
            session.PreviewOrigin is { } origin &&
            session.PreviousTab is { Session.IsDisposed: false } prevTab)
        {
            prevTab.RestoreViewState(origin);
            session.HasPreviewedGoToLine = false;
        }

        session.InputText.Value = rawInput;
        session.Mode.Value = parsed.Mode;
        session.SelectedIndex.Value = 0;

        switch (parsed.Mode)
        {
            case QuickOpenMode.File:
                EnsureQuickOpenWorkspaceFilesReadyOnUi(forceRefresh: false);
                session.IsLoading.Value = false;
                session.StatusMessage.Value = null;
                session.Entries.Value = BuildQuickOpenFileEntriesOnUi(parsed);
                break;

            case QuickOpenMode.GoToLine:
                session.IsLoading.Value = false;
                session.StatusMessage.Value = null;
                session.Entries.Value = BuildQuickOpenGoToLineEntriesOnUi(session, parsed);
                break;

            case QuickOpenMode.DocumentSymbol:
                UpdateQuickOpenDocumentSymbolsOnUi(session, parsed);
                break;

            case QuickOpenMode.WorkspaceSymbol:
                UpdateQuickOpenWorkspaceSymbolsOnUi(session, parsed);
                break;

            case QuickOpenMode.CommandPalette:
                session.IsLoading.Value = false;
                session.StatusMessage.Value = null;
                session.Entries.Value = BuildQuickOpenCommandEntriesOnUi(session, parsed);
                break;
        }
    }

    private void EnsureQuickOpenWorkspaceFilesReadyOnUi(bool forceRefresh)
    {
        var epoch = WorkspaceEpoch;
        var roots = CollectWorkspaceSearchRootsOnUi();
        var signature = string.Join('\u001F', roots);

        if (!forceRefresh &&
            cachedQuickOpenFileIndexEpoch == epoch &&
            string.Equals(cachedQuickOpenRootsSignature, signature, StringComparison.Ordinal) &&
            cachedQuickOpenFileIndexComplete)
        {
            return;
        }

        CancellationTokenSource cts;
        lock (quickOpenGate)
        {
            CancelAndDisposeCtsLocked(ref activeQuickOpenFileIndexCts);
            cts = CancellationTokenSource.CreateLinkedTokenSource(WindowScope.LifetimeToken);
            activeQuickOpenFileIndexCts = cts;
        }

        // Fast bounded inline BFS so typical workspaces (up to 256 files / 15ms) populate synchronously with zero race,
        // while huge repositories hand off remaining directories cleanly to a background thread.
        var initialFiles = new List<IndexedWorkspaceFile>(Math.Min(MaxQuickOpenInlineIndexFiles, 128));
        var pendingDirs = new Queue<(string Root, string Dir)>();
        var visitedDirs = new HashSet<string>(Documents.PathComparer);
        var visitedFiles = new HashSet<string>(Documents.PathComparer);
        var rootSet = new HashSet<string>(roots, Documents.PathComparer);

        for (int i = 0; i < roots.Count; i++)
        {
            if (Directory.Exists(roots[i]) && visitedDirs.Add(roots[i]))
                pendingDirs.Enqueue((roots[i], roots[i]));
        }

        var sw = Stopwatch.StartNew();
        bool completedInline = CrawlWorkspaceFilesStep(
            pendingDirs,
            visitedDirs,
            visitedFiles,
            rootSet,
            initialFiles,
            maxFiles: MaxQuickOpenInlineIndexFiles,
            deadlineMs: MaxQuickOpenInlineIndexMillis,
            sw: sw,
            ct: cts.Token);

        cachedQuickOpenWorkspaceFiles = initialFiles.ToArray();
        cachedQuickOpenFileIndexEpoch = epoch;
        cachedQuickOpenRootsSignature = signature;
        cachedQuickOpenFileIndexComplete = completedInline;

        if (completedInline)
        {
            activeQuickOpenFileIndexTask = Task.CompletedTask;
            return;
        }

        // Continue crawling remaining directories asynchronously off the UI thread.
        var task = Task.Run(() =>
        {
            var fullList = new List<IndexedWorkspaceFile>(initialFiles);
            CrawlWorkspaceFilesStep(
                pendingDirs,
                visitedDirs,
                visitedFiles,
                rootSet,
                fullList,
                maxFiles: MaxQuickOpenIndexedFiles,
                deadlineMs: long.MaxValue,
                sw: sw,
                ct: cts.Token);

            var finalArray = fullList.ToArray();
            if (cts.IsCancellationRequested || !WindowScope.IsActive || WorkspaceEpoch != epoch)
                return;

            Post(() =>
            {
                if (cts.IsCancellationRequested || !WindowScope.IsActive || WorkspaceEpoch != epoch)
                    return;

                cachedQuickOpenWorkspaceFiles = finalArray;
                cachedQuickOpenFileIndexEpoch = epoch;
                cachedQuickOpenRootsSignature = signature;
                cachedQuickOpenFileIndexComplete = true;

                if (quickOpenSession.Peek() is { } active && active.Mode.Peek() == QuickOpenMode.File)
                {
                    var parsed = QuickOpenInputParser.Parse(active.InputText.Peek());
                    active.Entries.Value = BuildQuickOpenFileEntriesOnUi(parsed);
                }
            });
        }, cts.Token);

        activeQuickOpenFileIndexTask = task;
    }

    private static bool CrawlWorkspaceFilesStep(
        Queue<(string Root, string Dir)> pendingDirs,
        HashSet<string> visitedDirs,
        HashSet<string> visitedFiles,
        HashSet<string> rootSet,
        List<IndexedWorkspaceFile> results,
        int maxFiles,
        long deadlineMs,
        Stopwatch sw,
        CancellationToken ct)
    {
        while (pendingDirs.Count > 0)
        {
            if (ct.IsCancellationRequested)
                return false;
            if (results.Count >= maxFiles || sw.ElapsedMilliseconds >= deadlineMs)
                return false;

            var (root, dir) = pendingDirs.Dequeue();
            FileSystemInfo[] entries;
            try
            {
                entries = new DirectoryInfo(dir).GetFileSystemInfos();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                continue;
            }

            Array.Sort(entries, static (a, b) =>
            {
                bool aDir = a is DirectoryInfo;
                bool bDir = b is DirectoryInfo;
                if (aDir != bDir)
                    return aDir ? 1 : -1;
                int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
                return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Name, b.Name);
            });

            for (int i = 0; i < entries.Length; i++)
            {
                if (ct.IsCancellationRequested)
                    return false;

                var entry = entries[i];
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;

                var fullPath = Path.GetFullPath(entry.FullName);
                if (entry is DirectoryInfo)
                {
                    if (DefaultQuickOpenSkippedDirectories.Contains(entry.Name))
                        continue;
                    if (rootSet.Contains(fullPath))
                        continue;
                    if (visitedDirs.Add(fullPath))
                        pendingDirs.Enqueue((root, fullPath));
                    continue;
                }

                if (!visitedFiles.Add(fullPath))
                    continue;

                var relative = Path.GetRelativePath(root, fullPath).Replace('\\', '/');
                var fileName = entry.Name;
                var relDir = Path.GetDirectoryName(relative)?.Replace('\\', '/') ?? string.Empty;
                if (relDir == ".")
                    relDir = string.Empty;

                results.Add(new IndexedWorkspaceFile(fullPath, relative, fileName, relDir, root));
                if (results.Count >= maxFiles)
                    return pendingDirs.Count == 0 && i == entries.Length - 1;
            }
        }

        return true;
    }

    private IReadOnlyList<QuickOpenEntry> BuildQuickOpenFileEntriesOnUi(QuickOpenParsedInput parsed)
    {
        var openTabs = tabs.Peek();
        var activeTab = current.Peek();
        var openByPath = new Dictionary<string, EditorSession>(Documents.PathComparer);
        foreach (var session in GetAllOpenSessionsCore())
        {
            if (!session.IsDisposed)
                openByPath[Path.GetFullPath(session.Document.Path)] = session;
        }

        var roots = CollectWorkspaceSearchRootsOnUi();
        string ComputeRelPath(string fullPath)
        {
            for (int i = 0; i < roots.Count; i++)
            {
                var rel = Path.GetRelativePath(roots[i], fullPath).Replace('\\', '/');
                if (!rel.StartsWith("../", StringComparison.Ordinal) && rel != "..")
                    return rel;
            }
            return Path.GetFileName(fullPath);
        }

        string? locationDetail = parsed.LineNumber.HasValue
            ? (parsed.Column.HasValue
                ? L("quickOpen.goToLine", parsed.LineNumber.Value, parsed.Column.Value)
                : L("quickOpen.goToLineOnly", parsed.LineNumber.Value))
            : null;

        // Case 1: Empty file query -> show recently opened / open tabs first in MRU order, then fallback workspace files.
        if (string.IsNullOrEmpty(parsed.Query))
        {
            var result = new List<QuickOpenEntry>();
            var seen = new HashSet<string>(Documents.PathComparer);

            void AddRecentOrOpen(string path)
            {
                var full = Path.GetFullPath(path);
                if (!seen.Add(full))
                    return;

                openByPath.TryGetValue(full, out var openSession);
                if (openSession is null && !File.Exists(full))
                    return;

                var rel = ComputeRelPath(full);
                var name = Path.GetFileName(full);
                var dir = Path.GetDirectoryName(rel)?.Replace('\\', '/') ?? string.Empty;
                if (dir == ".") dir = string.Empty;

                var uri = openSession?.CanonicalUri ?? WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(full));
                result.Add(new QuickOpenEntry(
                    Id: "file:" + full,
                    Kind: QuickOpenEntryKind.File,
                    Label: name,
                    Description: dir,
                    Detail: locationDetail,
                    FilePath: full,
                    ResourceUri: uri,
                    LineNumber: parsed.LineNumber,
                    Column: parsed.Column,
                    GroupLabel: L("quickOpen.recentlyOpened"),
                    IsOpenOrRecent: true,
                    IsDirty: openSession?.Document.Dirty ?? false));
            }

            if (activeTab is { Session.IsDisposed: false })
                AddRecentOrOpen(activeTab.Document.Path);

            for (int i = 0; i < recentOpenedFilePaths.Count; i++)
                AddRecentOrOpen(recentOpenedFilePaths[i]);

            for (int i = openTabs.Length - 1; i >= 0; i--)
            {
                if (!openTabs[i].Session.IsDisposed)
                    AddRecentOrOpen(openTabs[i].Document.Path);
            }

            // If no tabs are open yet, show top workspace files so Quick Open is immediately actionable.
            if (result.Count == 0)
            {
                var indexed = cachedQuickOpenWorkspaceFiles;
                int limit = Math.Min(indexed.Count, MaxQuickOpenVisibleItems);
                for (int i = 0; i < limit; i++)
                {
                    var item = indexed[i];
                    if (!seen.Add(item.FullPath))
                        continue;

                    result.Add(new QuickOpenEntry(
                        Id: "file:" + item.FullPath,
                        Kind: QuickOpenEntryKind.File,
                        Label: item.FileName,
                        Description: item.DirectoryPath,
                        Detail: locationDetail,
                        FilePath: item.FullPath,
                        ResourceUri: WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(item.FullPath)),
                        LineNumber: parsed.LineNumber,
                        Column: parsed.Column,
                        GroupLabel: L("quickOpen.workspaceFiles"),
                        IsOpenOrRecent: false,
                        IsDirty: false));
                }
            }

            return result;
        }

        // Case 2: Non-empty query -> FuzzyMatcher over all workspace files + open tabs without duplicates.
        var candidates = new List<IndexedWorkspaceFile>(cachedQuickOpenWorkspaceFiles.Count + openTabs.Length);
        var candidateSeen = new HashSet<string>(Documents.PathComparer);

        for (int i = 0; i < cachedQuickOpenWorkspaceFiles.Count; i++)
        {
            var item = cachedQuickOpenWorkspaceFiles[i];
            if (candidateSeen.Add(item.FullPath))
                candidates.Add(item);
        }

        for (int i = 0; i < openTabs.Length; i++)
        {
            var tab = openTabs[i];
            if (tab.Session.IsDisposed)
                continue;
            var full = Path.GetFullPath(tab.Document.Path);
            if (!candidateSeen.Add(full))
                continue;
            var rel = ComputeRelPath(full);
            var dir = Path.GetDirectoryName(rel)?.Replace('\\', '/') ?? string.Empty;
            if (dir == ".") dir = string.Empty;
            candidates.Add(new IndexedWorkspaceFile(full, rel, Path.GetFileName(full), dir, roots.FirstOrDefault() ?? ""));
        }

        var ranked = FuzzyMatcher.Rank(
            parsed.Query,
            candidates,
            static c => c.RelativePath,
            isPath: true,
            maxResults: MaxQuickOpenVisibleItems);

        var matchedEntries = new List<QuickOpenEntry>(ranked.Count);
        for (int i = 0; i < ranked.Count; i++)
        {
            var item = ranked[i].Item;
            var match = ranked[i].Match;
            openByPath.TryGetValue(item.FullPath, out var openSession);
            var uri = openSession?.CanonicalUri ?? WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(item.FullPath));
            matchedEntries.Add(new QuickOpenEntry(
                Id: "file:" + item.FullPath,
                Kind: QuickOpenEntryKind.File,
                Label: item.FileName,
                Description: item.DirectoryPath,
                Detail: locationDetail,
                FilePath: item.FullPath,
                ResourceUri: uri,
                LineNumber: parsed.LineNumber,
                Column: parsed.Column,
                Score: match.Score,
                MatchedIndices: match.MatchedIndices,
                IsOpenOrRecent: openSession is not null,
                IsDirty: openSession?.Document.Dirty ?? false));
        }

        return matchedEntries;
    }

    private IReadOnlyList<QuickOpenEntry> BuildQuickOpenGoToLineEntriesOnUi(
        QuickOpenSession session,
        QuickOpenParsedInput parsed)
    {
        var tab = session.PreviousTab is { Session.IsDisposed: false } prev && tabs.Peek().Contains(prev)
            ? prev
            : current.Peek();

        if (tab is null || tab.Session.IsDisposed)
        {
            session.StatusMessage.Value = L("quickOpen.openEditorFirst");
            return [];
        }

        int lineCount = Math.Max(1, tab.Session.Buffer.LineCount);
        var (curLine, curCol) = CaptureTabCursorPositionOnUi(tab);

        if (parsed.LineNumber is not { } requestedLine)
        {
            return
            [
                new QuickOpenEntry(
                    Id: $"goto:{curLine}:{curCol}",
                    Kind: QuickOpenEntryKind.GoToLine,
                    Label: L("quickOpen.currentPosition", curLine, curCol),
                    Description: L("quickOpen.lineRange", lineCount),
                    FilePath: tab.Document.Path,
                    ResourceUri: tab.Session.CanonicalUri,
                    LineNumber: curLine,
                    Column: curCol),
            ];
        }

        int clampedLine = Math.Clamp(requestedLine, 1, lineCount);
        var lineText = tab.Session.Buffer.GetLineContent(clampedLine);
        int clampedCol = parsed.Column is { } requestedCol
            ? Math.Clamp(requestedCol, 1, lineText.Length + 1)
            : 1;

        // Real-time preview of the target line inside the active editor (reverted on Esc).
        if (tab.View is { } liveEditor)
        {
            liveEditor.RevealLineInCenter(clampedLine);
            session.HasPreviewedGoToLine = true;
        }

        var previewLine = lineText.Trim();
        if (previewLine.Length > 100)
            previewLine = previewLine[..100] + "…";

        var label = parsed.Column.HasValue
            ? L("quickOpen.goToLine", clampedLine, clampedCol)
            : L("quickOpen.goToLineOnly", clampedLine);

        return
        [
            new QuickOpenEntry(
                Id: $"goto:{clampedLine}:{clampedCol}",
                Kind: QuickOpenEntryKind.GoToLine,
                Label: label,
                Description: L("quickOpen.lineCount", lineCount),
                Detail: string.IsNullOrEmpty(previewLine) ? null : previewLine,
                FilePath: tab.Document.Path,
                ResourceUri: tab.Session.CanonicalUri,
                LineNumber: clampedLine,
                Column: clampedCol),
        ];
    }

    private void UpdateQuickOpenDocumentSymbolsOnUi(QuickOpenSession session, QuickOpenParsedInput parsed)
    {
        var tab = session.PreviousTab is { Session.IsDisposed: false } prev && tabs.Peek().Contains(prev)
            ? prev
            : current.Peek();

        if (tab is null || tab.Session.IsDisposed)
        {
            session.IsLoading.Value = false;
            session.StatusMessage.Value = L("quickOpen.openSymbolEditorFirst");
            session.Entries.Value = [];
            return;
        }

        var uri = tab.Session.CanonicalUri;
        var version = tab.Session.Buffer.Version;

        bool cacheValid = session.SymbolsLoaded &&
            session.SymbolsDocumentUri is { } cachedUri &&
            WorkspaceEditTransactionCoordinator.CanonicalUriKey(cachedUri) ==
                WorkspaceEditTransactionCoordinator.CanonicalUriKey(uri) &&
            session.SymbolsDocumentVersion == version &&
            session.CachedDocumentSymbols is not null;

        if (cacheValid)
        {
            session.IsLoading.Value = false;
            session.StatusMessage.Value = null;
            session.Entries.Value = BuildQuickOpenSymbolEntries(uri, session.CachedDocumentSymbols!, parsed);
            return;
        }

        // Reuse active outline symbols immediately if already loaded for the exact same document URI and non-empty.
        if (!session.SymbolsLoaded &&
            outlineDocumentUri is { } loadedOutlineUri &&
            WorkspaceEditTransactionCoordinator.CanonicalUriKey(loadedOutlineUri) ==
                WorkspaceEditTransactionCoordinator.CanonicalUriKey(uri) &&
            outlineSymbols.Peek() is { Count: > 0 } existingOutline)
        {
            session.Entries.Value = BuildQuickOpenSymbolEntries(uri, existingOutline, parsed);
        }

        CancellationTokenSource cts;
        lock (quickOpenGate)
        {
            CancelAndDisposeCtsLocked(ref activeQuickOpenSymbolsCts);
            cts = CancellationTokenSource.CreateLinkedTokenSource(WindowScope.LifetimeToken);
            activeQuickOpenSymbolsCts = cts;
        }

        session.IsLoading.Value = true;
        session.StatusMessage.Value = null;
        var expectedEpoch = WorkspaceEpoch;

        var fetchTask = FetchQuickOpenDocumentSymbolsAsync(session, uri, version, expectedEpoch, cts);
        session.InFlightSymbolsTask = fetchTask;
        Tasks.Track(DiagnosticCategories.Window, "quickopen.symbols", fetchTask, expectedEpoch);
    }

    private async Task FetchQuickOpenDocumentSymbolsAsync(
        QuickOpenSession session,
        Uri uri,
        int version,
        long expectedEpoch,
        CancellationTokenSource cts)
    {
        try
        {
            var symbols = await RequestLspDocumentSymbolsAsync(uri, cts.Token).ConfigureAwait(false);
            if (cts.IsCancellationRequested || !WindowScope.IsActive || WorkspaceEpoch != expectedEpoch)
                return;

            await InvokeOnUiAsync(() =>
            {
                if (cts.IsCancellationRequested ||
                    !ReferenceEquals(quickOpenSession.Peek(), session) ||
                    WorkspaceEpoch != expectedEpoch)
                {
                    return false;
                }

                session.SymbolsDocumentUri = uri;
                session.SymbolsDocumentVersion = version;
                session.CachedDocumentSymbols = symbols;
                session.SymbolsLoaded = true;
                session.IsLoading.Value = false;

                var latestParsed = QuickOpenInputParser.Parse(session.InputText.Peek());
                if (latestParsed.Mode == QuickOpenMode.DocumentSymbol)
                {
                    session.Entries.Value = BuildQuickOpenSymbolEntries(uri, symbols, latestParsed);
                    session.SelectedIndex.Value = 0;
                    session.StatusMessage.Value = symbols.Count == 0 ? L("quickOpen.noDocumentSymbols") : null;
                }

                return true;
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (WindowScope.IsActive && uiDispatcher.IsAlive)
            {
                Post(() =>
                {
                    if (ReferenceEquals(quickOpenSession.Peek(), session))
                    {
                        session.IsLoading.Value = false;
                        session.StatusMessage.Value = L("quickOpen.documentSymbolsFailed", ex.Message);
                    }
                });
            }
        }
        finally
        {
            lock (quickOpenGate)
            {
                if (ReferenceEquals(activeQuickOpenSymbolsCts, cts))
                    activeQuickOpenSymbolsCts = null;
            }
            try { cts.Dispose(); } catch { }
        }
    }

    private IReadOnlyList<QuickOpenEntry> BuildQuickOpenSymbolEntries(
        Uri documentUri,
        IReadOnlyList<LanguageClientDocumentSymbol> roots,
        QuickOpenParsedInput parsed)
    {
        var flattened = new List<(LanguageClientDocumentSymbol Symbol, string? Container, int Ordinal)>();
        int ordinal = 0;

        void Flatten(IReadOnlyList<LanguageClientDocumentSymbol> list, string? container)
        {
            for (int i = 0; i < list.Count; i++)
            {
                var sym = list[i];
                flattened.Add((sym, container, ordinal++));
                if (sym.Children.Count > 0)
                {
                    var nextContainer = string.IsNullOrEmpty(container) ? sym.Name : $"{container}.{sym.Name}";
                    Flatten(sym.Children, nextContainer);
                }
            }
        }

        Flatten(roots, container: null);

        var scored = new List<(LanguageClientDocumentSymbol Symbol, string? Container, int Ordinal, int GroupOrder, string GroupTitle, FuzzyMatchResult Match)>();
        bool hasQuery = !string.IsNullOrEmpty(parsed.Query);

        for (int i = 0; i < flattened.Count; i++)
        {
            var (sym, container, ord) = flattened[i];
            FuzzyMatchResult match;
            if (!hasQuery)
            {
                match = FuzzyMatchResult.EmptyMatch;
            }
            else
            {
                match = FuzzyMatcher.MatchSymbol(parsed.Query, sym.Name);
                if (!match.IsMatch && !string.IsNullOrEmpty(container))
                {
                    var qualifiedMatch = FuzzyMatcher.MatchSymbol(parsed.Query, $"{container}.{sym.Name}");
                    if (qualifiedMatch.IsMatch)
                        match = qualifiedMatch with { Score = qualifiedMatch.Score - 40, MatchedIndices = [] };
                }
            }

            if (!match.IsMatch)
                continue;

            var (_, _, groupTitle, groupOrder) = DocumentSymbolDisplay.DescribeKind(sym.Kind, L);
            scored.Add((sym, container, ord, groupOrder, groupTitle, match));
        }

        scored.Sort((a, b) =>
        {
            if (parsed.GroupSymbolsByKind)
            {
                int groupCmp = a.GroupOrder.CompareTo(b.GroupOrder);
                if (groupCmp != 0) return groupCmp;
                int titleCmp = StringComparer.Ordinal.Compare(a.GroupTitle, b.GroupTitle);
                if (titleCmp != 0) return titleCmp;
            }

            if (hasQuery)
            {
                int scoreCmp = b.Match.Score.CompareTo(a.Match.Score);
                if (scoreCmp != 0) return scoreCmp;
            }

            int lineCmp = a.Symbol.SelectionStartLineNumber.CompareTo(b.Symbol.SelectionStartLineNumber);
            if (lineCmp != 0) return lineCmp;
            int colCmp = a.Symbol.SelectionStartColumn.CompareTo(b.Symbol.SelectionStartColumn);
            if (colCmp != 0) return colCmp;
            return a.Ordinal.CompareTo(b.Ordinal);
        });

        int count = Math.Min(scored.Count, MaxQuickOpenVisibleItems);
        var entries = new List<QuickOpenEntry>(count);
        for (int i = 0; i < count; i++)
        {
            var item = scored[i];
            var sym = item.Symbol;
            int line = sym.SelectionStartLineNumber > 0 ? sym.SelectionStartLineNumber : Math.Max(1, sym.StartLineNumber);
            int col = sym.SelectionStartColumn > 0 ? sym.SelectionStartColumn : Math.Max(1, sym.StartColumn);
            int endLine = sym.SelectionEndLineNumber > 0 ? sym.SelectionEndLineNumber : line;
            int endCol = sym.SelectionEndColumn > 0 ? sym.SelectionEndColumn : col;

            var description = !string.IsNullOrWhiteSpace(item.Container)
                ? item.Container
                : (!string.IsNullOrWhiteSpace(sym.Detail) ? sym.Detail : null);

            entries.Add(new QuickOpenEntry(
                Id: $"sym:{item.Ordinal}:{sym.Name}:{line}:{col}",
                Kind: QuickOpenEntryKind.DocumentSymbol,
                Label: sym.Name,
                Description: description,
                Detail: L("quickOpen.lineDetail", line),
                ResourceUri: documentUri,
                LineNumber: line,
                Column: col,
                EndLineNumber: endLine,
                EndColumn: endCol,
                Symbol: sym,
                Score: item.Match.Score,
                MatchedIndices: item.Match.MatchedIndices,
                GroupLabel: parsed.GroupSymbolsByKind ? item.GroupTitle : null));
        }

        return entries;
    }

    private void UpdateQuickOpenWorkspaceSymbolsOnUi(QuickOpenSession session, QuickOpenParsedInput parsed)
    {
        EnsureQuickOpenWorkspaceFilesReadyOnUi(forceRefresh: false);

        var openDocs = CaptureOpenDocumentsForWorkspaceSymbolsOnUi();
        var workspaceRoots = CollectWorkspaceSearchRootsOnUi();
        var indexedFiles = cachedQuickOpenWorkspaceFiles;

        CancellationTokenSource cts;
        lock (quickOpenGate)
        {
            CancelAndDisposeCtsLocked(ref activeQuickOpenSymbolsCts);
            cts = CancellationTokenSource.CreateLinkedTokenSource(WindowScope.LifetimeToken);
            activeQuickOpenSymbolsCts = cts;
        }

        var localImmediate = CollectLocalWorkspaceSymbols(openDocs, indexedFiles, workspaceRoots, parsed.Query, maxFiles: 64, cts.Token);
        session.Entries.Value = BuildQuickOpenWorkspaceSymbolEntries(localImmediate, [], workspaceRoots, parsed.Query);
        session.IsLoading.Value = true;
        session.StatusMessage.Value = null;

        var expectedEpoch = WorkspaceEpoch;
        var fetchTask = FetchQuickOpenWorkspaceSymbolsAsync(session, parsed.Query, openDocs, indexedFiles, workspaceRoots, expectedEpoch, cts);
        session.InFlightSymbolsTask = fetchTask;
        Tasks.Track(DiagnosticCategories.Window, "quickopen.workspace_symbols", fetchTask, expectedEpoch);
    }

    private Dictionary<string, (Uri CanonicalUri, string Text, string LanguageId)> CaptureOpenDocumentsForWorkspaceSymbolsOnUi()
    {
        var sessions = GetAllOpenSessionsCore();
        var map = new Dictionary<string, (Uri, string, string)>(sessions.Count, Documents.PathComparer);
        for (int i = 0; i < sessions.Count; i++)
        {
            var s = sessions[i];
            if (s.IsDisposed || s.Buffer.IsDisposed || !s.CanonicalUri.IsFile)
                continue;
            map[Path.GetFullPath(s.CanonicalUri.LocalPath)] = (s.CanonicalUri, s.Buffer.GetText(), s.Buffer.LanguageId);
        }
        return map;
    }

    private async Task FetchQuickOpenWorkspaceSymbolsAsync(
        QuickOpenSession session,
        string query,
        Dictionary<string, (Uri CanonicalUri, string Text, string LanguageId)> openDocs,
        IReadOnlyList<IndexedWorkspaceFile> indexedFiles,
        IReadOnlyList<string> workspaceRoots,
        long expectedEpoch,
        CancellationTokenSource cts)
    {
        try
        {
            IReadOnlyList<LspWorkspaceSymbol> lspSymbols = [];
            try
            {
                using var lspCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                lspCts.CancelAfter(1500);
                lspSymbols = await RequestLspWorkspaceSymbolsAsync(query, lspCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cts.IsCancellationRequested)
            {
                lspSymbols = [];
            }

            if (cts.IsCancellationRequested || !WindowScope.IsActive || WorkspaceEpoch != expectedEpoch)
                return;

            var localSymbols = await Task.Run(
                () => CollectLocalWorkspaceSymbols(openDocs, indexedFiles, workspaceRoots, query, maxFiles: 120, cts.Token),
                cts.Token).ConfigureAwait(false);

            if (cts.IsCancellationRequested || !WindowScope.IsActive || WorkspaceEpoch != expectedEpoch)
                return;

            await InvokeOnUiAsync(() =>
            {
                if (cts.IsCancellationRequested ||
                    !ReferenceEquals(quickOpenSession.Peek(), session) ||
                    WorkspaceEpoch != expectedEpoch)
                {
                    return false;
                }

                session.IsLoading.Value = false;
                var latestParsed = QuickOpenInputParser.Parse(session.InputText.Peek());
                if (latestParsed.Mode == QuickOpenMode.WorkspaceSymbol)
                {
                    var entries = BuildQuickOpenWorkspaceSymbolEntries(localSymbols, lspSymbols, workspaceRoots, latestParsed.Query);
                    session.Entries.Value = entries;
                    session.SelectedIndex.Value = 0;
                    session.StatusMessage.Value = entries.Count == 0 ? L("quickOpen.noWorkspaceSymbols") : null;
                }

                return true;
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (WindowScope.IsActive && uiDispatcher.IsAlive)
            {
                Post(() =>
                {
                    if (ReferenceEquals(quickOpenSession.Peek(), session))
                    {
                        session.IsLoading.Value = false;
                        session.StatusMessage.Value = L("quickOpen.workspaceSymbolsFailed", ex.Message);
                    }
                });
            }
        }
        finally
        {
            lock (quickOpenGate)
            {
                if (ReferenceEquals(activeQuickOpenSymbolsCts, cts))
                    activeQuickOpenSymbolsCts = null;
            }
            try { cts.Dispose(); } catch { }
        }
    }

    internal sealed record LocalWorkspaceSymbolItem(
        string Name,
        int Kind,
        Uri ResourceUri,
        string FilePath,
        int LineNumber,
        int Column,
        string? ContainerName);

    internal static List<LocalWorkspaceSymbolItem> CollectLocalWorkspaceSymbols(
        Dictionary<string, (Uri CanonicalUri, string Text, string LanguageId)> openDocs,
        IReadOnlyList<IndexedWorkspaceFile> indexedFiles,
        IReadOnlyList<string> workspaceRoots,
        string query,
        int maxFiles,
        CancellationToken ct,
        Action<string>? onDirectoryVisitedForTesting = null)
    {
        var results = new List<LocalWorkspaceSymbolItem>();
        var scannedPaths = new HashSet<string>(Documents.PathComparer);

        foreach (var (fullPath, info) in openDocs)
        {
            ct.ThrowIfCancellationRequested();
            scannedPaths.Add(fullPath);
            if (!LanguageFeatures.WorkspaceReferenceCodeLensAnalyzer.IsSupportedLanguage(info.LanguageId))
                continue;
            AppendDeclarations(results, info.CanonicalUri, fullPath, info.Text, info.LanguageId, ct);
        }

        int scannedDisk = 0;
        for (int i = 0; i < indexedFiles.Count && scannedDisk < maxFiles; i++)
        {
            ct.ThrowIfCancellationRequested();
            var f = indexedFiles[i];
            if (scannedPaths.Contains(f.FullPath))
                continue;
            var lang = EditorTab.LanguageFor(f.FullPath);
            if (!LanguageFeatures.WorkspaceReferenceCodeLensAnalyzer.IsSupportedLanguage(lang))
                continue;

            scannedPaths.Add(f.FullPath);
            scannedDisk++;
            try
            {
                var fi = new FileInfo(f.FullPath);
                if (!fi.Exists || fi.Length > 256 * 1024)
                    continue;
                var text = File.ReadAllText(f.FullPath);
                var uri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(Path.GetFullPath(f.FullPath)));
                AppendDeclarations(results, uri, f.FullPath, text, lang, ct);
            }
            catch
            {
                // Skip unreadable files.
            }
        }

        // If indexedFiles wasn't built yet, walk workspace directories with an explicit Stack<string>
        // that prunes ignored directories (node_modules, .git, bin, obj, etc.) BEFORE descending.
        if (indexedFiles.Count == 0 && workspaceRoots.Count > 0)
        {
            var pendingDirs = new Stack<string>(16);
            rootLoop: for (int r = 0; r < workspaceRoots.Count && scannedDisk < maxFiles; r++)
            {
                var root = workspaceRoots[r];
                if (!Directory.Exists(root))
                    continue;

                pendingDirs.Clear();
                pendingDirs.Push(root);

                while (pendingDirs.Count > 0 && scannedDisk < maxFiles)
                {
                    ct.ThrowIfCancellationRequested();
                    var currentDir = pendingDirs.Pop();
                    onDirectoryVisitedForTesting?.Invoke(currentDir);

                    IEnumerable<string> files;
                    try
                    {
                        files = Directory.EnumerateFiles(currentDir, "*.*", LocalWorkspaceSymbolWalkOptions);
                    }
                    catch
                    {
                        continue;
                    }

                    foreach (var filePath in files)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (scannedDisk >= maxFiles)
                            break rootLoop;

                        var full = Path.GetFullPath(filePath);
                        if (scannedPaths.Contains(full))
                            continue;
                        var lang = EditorTab.LanguageFor(full);
                        if (!LanguageFeatures.WorkspaceReferenceCodeLensAnalyzer.IsSupportedLanguage(lang))
                            continue;

                        scannedPaths.Add(full);
                        scannedDisk++;
                        try
                        {
                            var fi = new FileInfo(full);
                            if (!fi.Exists || fi.Length > 256 * 1024)
                                continue;
                            var text = File.ReadAllText(full);
                            var uri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(full));
                            AppendDeclarations(results, uri, full, text, lang, ct);
                        }
                        catch
                        {
                            // Skip unreadable files.
                        }
                    }

                    IEnumerable<string> subDirs;
                    try
                    {
                        subDirs = Directory.EnumerateDirectories(currentDir, "*", LocalWorkspaceSymbolWalkOptions);
                    }
                    catch
                    {
                        continue;
                    }

                    foreach (var subDir in subDirs)
                    {
                        ct.ThrowIfCancellationRequested();
                        var dirName = Path.GetFileName(subDir.AsSpan());
                        if (dirName.IsEmpty || LocalWorkspaceSymbolSkippedDirectoriesLookup.Contains(dirName))
                            continue;
                        pendingDirs.Push(subDir);
                    }
                }
            }
        }

        return results;

        static void AppendDeclarations(
            List<LocalWorkspaceSymbolItem> target,
            Uri uri,
            string fullPath,
            string text,
            string languageId,
            CancellationToken token)
        {
            var decls = LanguageFeatures.WorkspaceReferenceCodeLensAnalyzer.ExtractDeclarations(text, languageId, token);
            for (int j = 0; j < decls.Count; j++)
            {
                var d = decls[j];
                target.Add(new LocalWorkspaceSymbolItem(
                    Name: d.SymbolName,
                    Kind: MapCodeLensKindToLspSymbolKind(d.Kind),
                    ResourceUri: uri,
                    FilePath: fullPath,
                    LineNumber: d.LineNumber,
                    Column: d.StartColumn,
                    ContainerName: null));
            }
        }
    }

    private static int MapCodeLensKindToLspSymbolKind(string kind) => kind.ToLowerInvariant() switch
    {
        "class" or "record" => 5,
        "interface" => 11,
        "struct" => 23,
        "enum" => 10,
        "method" => 6,
        "function" => 12,
        "property" => 7,
        "constant" or "const" => 14,
        _ => 13,
    };

    private IReadOnlyList<QuickOpenEntry> BuildQuickOpenWorkspaceSymbolEntries(
        IReadOnlyList<LocalWorkspaceSymbolItem> localSymbols,
        IReadOnlyList<LspWorkspaceSymbol> lspSymbols,
        IReadOnlyList<string> workspaceRoots,
        string query)
    {
        var dedup = new HashSet<string>(StringComparer.Ordinal);
        var scored = new List<(string Name, int Kind, Uri ResourceUri, string? FilePath, int Line, int Col, int EndLine, int EndCol, string? Description, FuzzyMatchResult Match, bool FromLsp, int Ordinal)>();
        bool hasQuery = !string.IsNullOrWhiteSpace(query);
        int ordinal = 0;

        string? FormatRelativeFile(string? filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                return null;
            for (int r = 0; r < workspaceRoots.Count; r++)
            {
                try
                {
                    var rel = Path.GetRelativePath(workspaceRoots[r], filePath);
                    if (!rel.StartsWith("..", StringComparison.Ordinal))
                        return rel.Replace('\\', '/');
                }
                catch { }
            }
            return Path.GetFileName(filePath);
        }

        // 1. Real LSP workspace/symbol results take precedence.
        for (int i = 0; i < lspSymbols.Count; i++)
        {
            var sym = lspSymbols[i];
            if (string.IsNullOrWhiteSpace(sym.Name) || string.IsNullOrWhiteSpace(sym.Uri))
                continue;
            if (!Uri.TryCreate(sym.Uri, UriKind.Absolute, out var uri))
                continue;

            int line = sym.Range is { } r ? r.Start.Line + 1 : 1;
            int col = sym.Range is { } r2 ? r2.Start.Character + 1 : 1;
            int endLine = sym.Range is { } r3 ? Math.Max(line, r3.End.Line + 1) : line;
            int endCol = sym.Range is { } r4 ? Math.Max(1, r4.End.Character + 1) : col;

            var key = $"{WorkspaceEditTransactionCoordinator.CanonicalUriKey(uri)}|{sym.Name}|{line}";
            if (!dedup.Add(key))
                continue;

            var match = hasQuery ? FuzzyMatcher.MatchSymbol(query, sym.Name) : FuzzyMatchResult.EmptyMatch;
            if (!match.IsMatch)
                continue;

            var filePath = uri.IsFile ? uri.LocalPath : null;
            var relFile = FormatRelativeFile(filePath);
            var desc = !string.IsNullOrWhiteSpace(sym.ContainerName) && !string.IsNullOrWhiteSpace(relFile)
                ? $"{sym.ContainerName} · {relFile}"
                : (!string.IsNullOrWhiteSpace(sym.ContainerName) ? sym.ContainerName : relFile);

            scored.Add((sym.Name, sym.Kind, uri, filePath, line, col, endLine, endCol, desc, match, FromLsp: true, ordinal++));
        }

        // 2. Local workspace symbol fallback merged without duplicates.
        for (int i = 0; i < localSymbols.Count; i++)
        {
            var sym = localSymbols[i];
            var key = $"{WorkspaceEditTransactionCoordinator.CanonicalUriKey(sym.ResourceUri)}|{sym.Name}|{sym.LineNumber}";
            if (!dedup.Add(key))
                continue;

            var match = hasQuery ? FuzzyMatcher.MatchSymbol(query, sym.Name) : FuzzyMatchResult.EmptyMatch;
            if (!match.IsMatch)
                continue;

            var relFile = FormatRelativeFile(sym.FilePath);
            scored.Add((sym.Name, sym.Kind, sym.ResourceUri, sym.FilePath, sym.LineNumber, sym.Column, sym.LineNumber, sym.Column, relFile, match, FromLsp: false, ordinal++));
        }

        scored.Sort((a, b) =>
        {
            if (hasQuery)
            {
                int scoreCmp = b.Match.Score.CompareTo(a.Match.Score);
                if (scoreCmp != 0) return scoreCmp;
            }
            if (a.FromLsp != b.FromLsp)
                return a.FromLsp ? -1 : 1;
            int nameCmp = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
            return nameCmp != 0 ? nameCmp : a.Ordinal.CompareTo(b.Ordinal);
        });

        int count = Math.Min(scored.Count, MaxQuickOpenVisibleItems);
        var entries = new List<QuickOpenEntry>(count);
        for (int i = 0; i < count; i++)
        {
            var item = scored[i];
            var docSym = new LanguageClientDocumentSymbol(
                Name: item.Name,
                Detail: item.Description ?? string.Empty,
                Kind: item.Kind,
                StartLineNumber: item.Line,
                StartColumn: item.Col,
                EndLineNumber: item.EndLine,
                EndColumn: item.EndCol,
                SelectionStartLineNumber: item.Line,
                SelectionStartColumn: item.Col,
                SelectionEndLineNumber: item.EndLine,
                SelectionEndColumn: item.EndCol,
                Children: []);
            entries.Add(new QuickOpenEntry(
                Id: $"wsym:{item.Ordinal}:{item.Name}:{item.Line}:{item.Col}",
                Kind: QuickOpenEntryKind.DocumentSymbol,
                Label: item.Name,
                Description: item.Description,
                Detail: L("quickOpen.lineDetail", item.Line),
                FilePath: item.FilePath,
                ResourceUri: item.ResourceUri,
                LineNumber: item.Line,
                Column: item.Col,
                EndLineNumber: item.EndLine,
                EndColumn: item.EndCol,
                Symbol: docSym,
                Score: item.Match.Score,
                MatchedIndices: item.Match.MatchedIndices));
        }

        return entries;
    }

    private IReadOnlyList<QuickOpenEntry> BuildQuickOpenCommandEntriesOnUi(
        QuickOpenSession session,
        QuickOpenParsedInput parsed)
    {
        var svc = CommandService;
        svc.SyncContributions();
        var ctx = MergeLiveConfigIntoQuickOpenContext(session.CapturedContext, svc)
            ?? svc.CaptureContextSnapshotOnUi(explicitTarget: null, forEditorContextMenu: false);

        var scored = new List<(AwA.Code.Core.Commands.CommandDescriptor Desc, string? Shortcut, FuzzyMatchResult Match, int Ordinal)>();
        bool hasQuery = !string.IsNullOrEmpty(parsed.Query);
        int ordinal = 0;

        foreach (var desc in svc.Commands.Snapshot())
        {
            if (desc.Owner.Source == CommandSourceKind.Builtin)
            {
                if (desc.Id is "workbench.action.showCommands" or "undo" or "default:undo" or "redo" or "default:redo")
                    continue;
                if (!svc.Commands.EvaluateEnablement(desc.Id, ctx).IsMatch)
                    continue;
            }

            if (!svc.Menus.IsVisibleInCommandPalette(desc.Id, ctx, out _))
                continue;

            FuzzyMatchResult match;
            if (!hasQuery)
            {
                match = FuzzyMatchResult.EmptyMatch;
            }
            else
            {
                match = FuzzyMatcher.MatchCommand(parsed.Query, desc.Title, desc.Category);
                if (!match.IsMatch)
                {
                    var idMatch = FuzzyMatcher.Match(parsed.Query, desc.Id);
                    if (idMatch.IsMatch)
                        match = idMatch with { Score = idMatch.Score - 50, MatchedIndices = [] };
                }
            }

            if (!match.IsMatch)
                continue;

            scored.Add((desc, svc.GetPrimaryShortcutLabel(desc.Id, ctx), match, ordinal++));
        }

        if (hasQuery)
        {
            scored.Sort(static (a, b) =>
            {
                int scoreCmp = b.Match.Score.CompareTo(a.Match.Score);
                if (scoreCmp != 0) return scoreCmp;
                return a.Ordinal.CompareTo(b.Ordinal);
            });
        }

        int count = Math.Min(scored.Count, MaxQuickOpenVisibleItems);
        var entries = new List<QuickOpenEntry>(count);
        for (int i = 0; i < count; i++)
        {
            var (desc, shortcut, match, _) = scored[i];
            entries.Add(new QuickOpenEntry(
                Id: "cmd:" + desc.Id,
                Kind: QuickOpenEntryKind.Command,
                Label: desc.QualifiedTitle,
                Description: desc.Owner.Source == CommandSourceKind.Builtin ? null : desc.Id,
                CommandId: desc.Id,
                CommandOwnerId: desc.Owner.OwnerId,
                CommandOwnerGeneration: desc.Owner.Generation,
                Shortcut: shortcut,
                Score: match.Score,
                MatchedIndices: match.MatchedIndices));
        }

        return entries;
    }

    private ContextKeySnapshot? MergeLiveConfigIntoQuickOpenContext(
        ContextKeySnapshot? captured,
        WorkbenchCommandService svc)
    {
        if (captured is null)
            return null;

        var merged = new Dictionary<string, ContextValue>(captured.Snapshot(), StringComparer.Ordinal);
        foreach (var key in merged.Keys.Where(static k => k.StartsWith("config.", StringComparison.Ordinal)).ToArray())
            merged.Remove(key);
        merged["config.editor.wordWrap"] = wrap.Peek() ? "on" : "off";
        merged["config.editor.minimap.enabled"] = minimap.Peek();
        svc.CopyConfigContextValuesInto(merged);
        return new ContextKeySnapshot(merged, svc.ContextScope.Version);
    }

    private void RecordRecentFilePathOnUi(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        var full = Path.GetFullPath(path);
        for (int i = recentOpenedFilePaths.Count - 1; i >= 0; i--)
        {
            if (Documents.PathComparer.Equals(recentOpenedFilePaths[i], full))
                recentOpenedFilePaths.RemoveAt(i);
        }

        recentOpenedFilePaths.Insert(0, full);
        if (recentOpenedFilePaths.Count > 100)
            recentOpenedFilePaths.RemoveRange(100, recentOpenedFilePaths.Count - 100);
    }

    private void RestoreFocusAfterQuickOpenOnUi(Element? previousFocus, EditorTab? targetTab)
    {
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive)
            return;

        if (prompt.Peek() is not null ||
            trustPrompt.Peek() is not null ||
            IsWorkspaceTrustPromptOpenOnUi ||
            quickPick.Peek() is not null ||
            palette.Peek() ||
            contextMenu.Peek() is not null ||
            IsCodeActionMenuOpen ||
            IsRenameInputOpen ||
            IsQuickOpenOpenOnUi)
        {
            return;
        }

        if (previousFocus is not null &&
            ReferenceEquals(previousFocus.Root, Root) &&
            previousFocus.IsFocusable &&
            !string.Equals(previousFocus.GetAttribute("data-slot"), "arc-code-editor", StringComparison.Ordinal))
        {
            previousFocus.Focus();
            CommandService.NotifyFocusChanged();
            return;
        }

        if (targetTab is { Session.IsDisposed: false, View: { } targetView } &&
            ReferenceEquals(current.Peek(), targetTab))
        {
            targetView.FocusEditor();
            CommandService.NotifyFocusChanged();
            return;
        }

        if (previousFocus is not null && ReferenceEquals(previousFocus.Root, Root) && previousFocus.IsFocusable)
        {
            previousFocus.Focus();
            CommandService.NotifyFocusChanged();
            return;
        }

        ActiveEditor?.FocusEditor();
        CommandService.NotifyFocusChanged();
    }

    // =========================================================================
    // Public Reflection-Free API — Explorer Collapsible Outline View
    // =========================================================================

    public IReadOnlyList<LanguageClientDocumentSymbol> ActiveOutlineSymbols => outlineSymbols.Peek();

    public bool IsOutlineLoading => outlineLoading.Peek();

    public bool IsOutlineSectionExpanded => outlineExpanded.Peek();

    public void SetOutlineSectionExpanded(bool expanded) => RunSearchUiMutation(() =>
    {
        EnsureSearchAndQuickOpenLifecycleHooked();
        if (outlineExpanded.Peek() != expanded)
            outlineExpanded.Value = expanded;
    });

    public void ToggleOutlineSymbolCollapsed(string symbolKey)
    {
        if (string.IsNullOrWhiteSpace(symbolKey))
            return;

        RunSearchUiMutation(() =>
        {
            var next = new HashSet<string>(outlineCollapsedSymbolKeys.Peek(), StringComparer.Ordinal);
            if (!next.Remove(symbolKey))
                next.Add(symbolKey);
            outlineCollapsedSymbolKeys.Value = next;
        });
    }

    public void CollapseAllOutlineSymbols() => RunSearchUiMutation(() =>
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        CollectExpandableOutlineKeys(outlineSymbols.Peek(), "", keys);
        outlineCollapsedSymbolKeys.Value = keys;
    });

    public void ExpandAllOutlineSymbols() => RunSearchUiMutation(() =>
    {
        if (outlineCollapsedSymbolKeys.Peek().Count > 0)
            outlineCollapsedSymbolKeys.Value = new HashSet<string>(StringComparer.Ordinal);
    });

    public async Task<IReadOnlyList<LanguageClientDocumentSymbol>> RefreshActiveOutlineAsync(CancellationToken ct = default)
    {
        EnsureSearchAndQuickOpenLifecycleHooked();
        if (ct.IsCancellationRequested)
            throw new OperationCanceledException(ct);

        if (!WindowScope.IsActive || !uiDispatcher.IsAlive || IsTeardownStarted)
            return [];

        var expectedEpoch = WorkspaceEpoch;
        long requestId;
        CancellationTokenSource linkedCts;
        lock (outlineGate)
        {
            requestId = Interlocked.Increment(ref nextOutlineRequestId);
            CancelAndDisposeCtsLocked(ref outlineDebounceCts);
            CancelAndDisposeCtsLocked(ref activeOutlineRequestCts);
            Volatile.Write(ref latestOutlineRequestId, requestId);
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(WindowScope.LifetimeToken, ct);
            activeOutlineRequestCts = linkedCts;
        }

        try
        {
            var activeUri = await InvokeOnUiAsync(() =>
            {
                if (linkedCts.IsCancellationRequested ||
                    !WindowScope.IsActive ||
                    WorkspaceEpoch != expectedEpoch ||
                    Volatile.Read(ref latestOutlineRequestId) != requestId)
                {
                    return (Uri?)null;
                }

                var tab = current.Peek();
                if (tab is null || tab.Session.IsDisposed)
                {
                    outlineDocumentUri = null;
                    outlineSymbols.Value = [];
                    outlineLoading.Value = false;
                    outlineSelectedSymbolKey.Value = null;
                    return null;
                }

                outlineLoading.Value = true;
                return tab.Session.CanonicalUri;
            }, linkedCts.Token).ConfigureAwait(false);

            if (activeUri is null)
                return [];

            var symbols = await RequestLspDocumentSymbolsAsync(activeUri, linkedCts.Token).ConfigureAwait(false);

            if (linkedCts.IsCancellationRequested ||
                !WindowScope.IsActive ||
                WorkspaceEpoch != expectedEpoch ||
                Volatile.Read(ref latestOutlineRequestId) != requestId)
            {
                return [];
            }

            await InvokeOnUiAsync(() =>
            {
                if (linkedCts.IsCancellationRequested ||
                    !WindowScope.IsActive ||
                    WorkspaceEpoch != expectedEpoch ||
                    Volatile.Read(ref latestOutlineRequestId) != requestId)
                {
                    return false;
                }

                var currentTab = current.Peek();
                if (currentTab is null ||
                    currentTab.Session.IsDisposed ||
                    WorkspaceEditTransactionCoordinator.CanonicalUriKey(currentTab.Session.CanonicalUri) !=
                        WorkspaceEditTransactionCoordinator.CanonicalUriKey(activeUri))
                {
                    outlineLoading.Value = false;
                    return false;
                }

                bool documentChanged = outlineDocumentUri is null ||
                    WorkspaceEditTransactionCoordinator.CanonicalUriKey(outlineDocumentUri) !=
                        WorkspaceEditTransactionCoordinator.CanonicalUriKey(activeUri);

                outlineDocumentUri = activeUri;
                outlineSymbols.Value = symbols;
                outlineLoading.Value = false;
                if (documentChanged)
                {
                    outlineCollapsedSymbolKeys.Value = new HashSet<string>(StringComparer.Ordinal);
                    outlineSelectedSymbolKey.Value = null;
                }
                return true;
            }, CancellationToken.None).ConfigureAwait(false);

            return symbols;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (WindowScope.IsActive && uiDispatcher.IsAlive)
            {
                Post(() =>
                {
                    if (Volatile.Read(ref latestOutlineRequestId) == requestId)
                        outlineLoading.Value = false;
                });
            }
            return [];
        }
        finally
        {
            lock (outlineGate)
            {
                if (ReferenceEquals(activeOutlineRequestCts, linkedCts))
                    activeOutlineRequestCts = null;
            }
            try { linkedCts.Dispose(); } catch { }
        }
    }

    public async Task<bool> NavigateToOutlineSymbolAsync(
        LanguageClientDocumentSymbol symbol,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(symbol);
        EnsureSearchAndQuickOpenLifecycleHooked();

        if (!WindowScope.IsActive || !uiDispatcher.IsAlive || IsTeardownStarted || ct.IsCancellationRequested)
            return false;

        var targetUri = await InvokeOnUiAsync(() =>
        {
            if (outlineDocumentUri is { } knownUri && FindOpenSessionByCanonicalOrRealUri(knownUri) is { IsDisposed: false } knownSession)
                return knownSession.CanonicalUri;
            return current.Peek() is { Session.IsDisposed: false } activeTab ? activeTab.Session.CanonicalUri : null;
        }, ct).ConfigureAwait(false);

        if (targetUri is null)
            return false;

        int line = symbol.SelectionStartLineNumber > 0 ? symbol.SelectionStartLineNumber : Math.Max(1, symbol.StartLineNumber);
        int col = symbol.SelectionStartColumn > 0 ? symbol.SelectionStartColumn : Math.Max(1, symbol.StartColumn);

        return await NavigateToFileRangeAsync(
            targetUri,
            startLineNumber: line,
            startColumn: col,
            endLineNumber: line,
            endColumn: col,
            selectionSource: "outline",
            ct: ct).ConfigureAwait(false);
    }

    internal Node BuildOutlineSectionOnUi(bool enableDrag = true)
    {
        EnsureSearchAndQuickOpenLifecycleHooked();
        return new OutlineView(this, enableDrag);
    }

    internal void NotifyOutlineActiveTabChangedOnUi(EditorTab? activeTab)
    {
        EnsureSearchAndQuickOpenLifecycleHooked();
        if (activeTab is null || activeTab.Session.IsDisposed)
        {
            CancelOutlineOperationsThreadSafe();
            outlineDocumentUri = null;
            if (outlineSymbols.Peek().Count > 0)
                outlineSymbols.Value = [];
            outlineLoading.Value = false;
            outlineSelectedSymbolKey.Value = null;
            return;
        }

        RecordRecentFilePathOnUi(activeTab.Document.Path);
        ScheduleOutlineRefreshOnUi(immediate: true);
    }

    internal void TriggerRefreshOutlineFromUi()
    {
        EnsureSearchAndQuickOpenLifecycleHooked();
        ScheduleOutlineRefreshOnUi(immediate: true);
    }

    internal void TriggerNavigateToOutlineSymbolFromUi(LanguageClientDocumentSymbol symbol, string symbolKey)
    {
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive)
            return;

        outlineSelectedSymbolKey.Value = symbolKey;
        Tasks.Track(
            DiagnosticCategories.Window,
            "outline.navigate",
            NavigateToOutlineSymbolSafeAsync(symbol),
            WorkspaceEpoch);
    }

    private async Task NavigateToOutlineSymbolSafeAsync(LanguageClientDocumentSymbol symbol)
    {
        try
        {
            await NavigateToOutlineSymbolAsync(symbol, WindowScope.LifetimeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Post(() => error.Value = ex.Message);
        }
    }

    private void ScheduleOutlineRefreshOnUi(bool immediate)
    {
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive || Volatile.Read(ref searchAndQuickOpenDetached) != 0)
            return;

        CancellationTokenSource cts;
        lock (outlineGate)
        {
            CancelAndDisposeCtsLocked(ref outlineDebounceCts);
            cts = CancellationTokenSource.CreateLinkedTokenSource(WindowScope.LifetimeToken);
            outlineDebounceCts = cts;
        }

        var expectedEpoch = WorkspaceEpoch;
        Tasks.Track(
            DiagnosticCategories.Window,
            "outline.refresh",
            RunDebouncedOutlineRefreshAsync(expectedEpoch, immediate, cts),
            expectedEpoch);
    }

    private async Task RunDebouncedOutlineRefreshAsync(
        long expectedEpoch,
        bool immediate,
        CancellationTokenSource debounceCts)
    {
        try
        {
            if (!immediate)
                await Task.Delay(OutlineContentChangeDebounceMs, debounceCts.Token).ConfigureAwait(false);

            lock (outlineGate)
            {
                if (debounceCts.IsCancellationRequested || !ReferenceEquals(outlineDebounceCts, debounceCts))
                    return;
                outlineDebounceCts = null;
            }

            if (!WindowScope.IsActive || WorkspaceEpoch != expectedEpoch)
                return;

            await RefreshActiveOutlineAsync(WindowScope.LifetimeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            lock (outlineGate)
            {
                if (ReferenceEquals(outlineDebounceCts, debounceCts))
                    outlineDebounceCts = null;
            }
            try { debounceCts.Dispose(); } catch { }
        }
    }

    private static void CollectExpandableOutlineKeys(
        IReadOnlyList<LanguageClientDocumentSymbol> symbols,
        string parentPath,
        HashSet<string> keys)
    {
        for (int i = 0; i < symbols.Count; i++)
        {
            var sym = symbols[i];
            var key = DocumentSymbolDisplay.BuildSymbolKey(sym, parentPath, i);
            if (sym.Children.Count > 0)
            {
                keys.Add(key);
                CollectExpandableOutlineKeys(sym.Children, key, keys);
            }
        }
    }

    // =========================================================================
    // Shared Navigation, Lifecycle Hooks & Helpers
    // =========================================================================

    private async Task<bool> NavigateToFileRangeAsync(
        Uri targetUri,
        int? startLineNumber,
        int? startColumn,
        int? endLineNumber,
        int? endColumn,
        string selectionSource,
        CancellationToken ct)
    {
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive || IsTeardownStarted || ct.IsCancellationRequested)
            return false;

        if (!targetUri.IsFile)
            return false;

        var expectedEpoch = WorkspaceEpoch;
        Uri resolvedTargetUri;
        try
        {
            resolvedTargetUri = await InvokeOnUiAsync(
                () => FindOpenSessionByCanonicalOrRealUri(targetUri)?.CanonicalUri
                    ?? WorkspaceEditTransactionCoordinator.CanonicalizeUri(targetUri),
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        if (!WindowScope.IsActive || WorkspaceEpoch != expectedEpoch || ct.IsCancellationRequested)
            return false;

        CoreTextRange? requestedRange = null;
        if (startLineNumber is { } slRaw)
        {
            int sl = Math.Max(1, slRaw);
            int sc = Math.Max(1, startColumn ?? 1);
            int el = Math.Max(1, endLineNumber ?? sl);
            int ec = Math.Max(1, endColumn ?? sc);
            NormalizeRangeOrder(ref sl, ref sc, ref el, ref ec);
            requestedRange = new CoreTextRange(sl, sc, el, ec);
        }

        EditorTab? shown;
        try
        {
            shown = await OpenFileWithLifecycleAsync(
                resolvedTargetUri,
                viewColumn: ExtensionViewColumn.Active,
                preserveFocus: false,
                selection: requestedRange,
                openAsPreview: false,
                cancellation: ct).ConfigureAwait(false);
            if (shown is null)
                return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }

        if (!WindowScope.IsActive || WorkspaceEpoch != expectedEpoch || shown.Session.IsDisposed)
            return false;

        try
        {
            await InvokeOnUiAsync(() =>
            {
                if (shown.Session.IsDisposed || WorkspaceEpoch != expectedEpoch)
                    return false;

                if (requestedRange is { } range)
                {
                    ApplyClampedNavigationOnUi(
                        shown,
                        range.StartLineNumber,
                        range.StartColumn,
                        range.EndLineNumber,
                        range.EndColumn,
                        selectionSource);
                }
                else
                {
                    shown.View?.FocusEditor();
                }

                return true;
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        return shown.EditorId is not null;
    }

    private void ApplyClampedNavigationOnUi(
        EditorTab tab,
        int startLineNumber,
        int startColumn,
        int endLineNumber,
        int endColumn,
        string selectionSource)
    {
        var buffer = tab.Session.Buffer;
        var (clampedStartLine, clampedStartCol) = ClampUtf16Position(buffer, startLineNumber, startColumn);
        var (clampedEndLine, clampedEndCol) = ClampUtf16Position(buffer, endLineNumber, endColumn);
        if (clampedEndLine < clampedStartLine || (clampedEndLine == clampedStartLine && clampedEndCol < clampedStartCol))
        {
            clampedEndLine = clampedStartLine;
            clampedEndCol = clampedStartCol;
        }

        var applied = tab.ApplySelections(
            [new ExtensionSelection(clampedStartLine, clampedStartCol, clampedEndLine, clampedEndCol)],
            source: selectionSource);
        extensions.NotifyTabSelectionsChanged(tab, applied, selectionSource);

        if (tab.View is { } liveEditor)
        {
            if (clampedStartLine == clampedEndLine && clampedStartCol == clampedEndCol)
            {
                liveEditor.RevealPositionInCenterIfOutsideViewport(new TextPosition(clampedStartLine, clampedStartCol));
            }
            else
            {
                liveEditor.RevealRangeInCenterIfOutsideViewport(
                    new AwA.Arc.Editor.TextRange(clampedStartLine, clampedStartCol, clampedEndLine, clampedEndCol));
            }
            liveEditor.FocusEditor();
        }
        else
        {
            tab.RestoreViewState(new EditorViewStateSnapshot(
                Selections: applied,
                RevealLineNumber: clampedStartLine,
                ArcViewState: null));
        }
    }

    private static (int Line, int Column) ClampUtf16Position(EditorDocument buffer, int lineNumber, int column)
    {
        int line = Math.Clamp(lineNumber, 1, Math.Max(1, buffer.LineCount));
        var content = buffer.GetLineContent(line);
        int col = Math.Clamp(column, 1, content.Length + 1);
        int idx = col - 1;
        if (idx > 0 && idx < content.Length && char.IsHighSurrogate(content[idx - 1]) && char.IsLowSurrogate(content[idx]))
            col++;
        return (line, col);
    }

    private void EnsureSearchAndQuickOpenLifecycleHooked()
    {
        if (Volatile.Read(ref searchAndQuickOpenDetached) != 0)
            return;

        if (Interlocked.Exchange(ref searchAndQuickOpenLifecycleHooked, 1) == 0)
        {
            Volatile.Write(ref lastObservedSearchWorkspaceEpoch, WorkspaceEpoch);
            WindowScope.RegisterCleanup(DetachSearchAndQuickOpenOnTeardown, "search_and_quickopen");
            ConfigurationChanged += OnSearchQuickOpenConfigurationChanged;
            LanguageServerStatusChanged += OnOutlineLanguageServerStatusChanged;
            LanguageServerDocumentBound += OnOutlineLanguageServerDocumentBound;

            var registry = EnsureDocumentSessionsInitialized();
            registry.SessionContentChanged += OnOutlineSessionContentChanged;
            registry.SessionDisposed += OnOutlineSessionDisposed;
        }
    }

    private void OnSearchQuickOpenConfigurationChanged(ConfigurationChangeEvent change)
    {
        if (Volatile.Read(ref searchAndQuickOpenDetached) != 0)
            return;

        if (change.WorkspaceEpoch != Volatile.Read(ref lastObservedSearchWorkspaceEpoch))
            OnSearchAndQuickOpenWorkspaceChanged();
    }

    private void OnOutlineLanguageServerStatusChanged(LanguageServerSessionStatus status)
    {
        if (Volatile.Read(ref searchAndQuickOpenDetached) != 0 || status.State != LanguageServerSessionState.Ready)
            return;

        if (!uiDispatcher.IsAlive)
            return;

        Post(() =>
        {
            if (Volatile.Read(ref searchAndQuickOpenDetached) != 0)
                return;
            if (current.Peek() is { Session.IsDisposed: false } && !outlineLoading.Peek())
                ScheduleOutlineRefreshOnUi(immediate: true);
        });
    }

    private void OnOutlineLanguageServerDocumentBound(Uri boundUri)
    {
        if (Volatile.Read(ref searchAndQuickOpenDetached) != 0 || boundUri is null || !uiDispatcher.IsAlive)
            return;

        Post(() =>
        {
            if (Volatile.Read(ref searchAndQuickOpenDetached) != 0)
                return;

            if (current.Peek() is { Session.IsDisposed: false } activeTab &&
                string.Equals(
                    WorkspaceEditTransactionCoordinator.CanonicalUriKey(activeTab.Session.CanonicalUri),
                    WorkspaceEditTransactionCoordinator.CanonicalUriKey(boundUri),
                    StringComparison.Ordinal))
            {
                ScheduleOutlineRefreshOnUi(immediate: true);
            }
        });
    }

    private void OnOutlineSessionContentChanged(EditorSession session, EditorDocumentContentChangedEvent _)
    {
        if (Volatile.Read(ref searchAndQuickOpenDetached) != 0 || !uiDispatcher.IsAlive)
            return;

        Post(() =>
        {
            if (Volatile.Read(ref searchAndQuickOpenDetached) != 0)
                return;
            if (current.Peek() is { } activeTab && ReferenceEquals(activeTab.Session, session))
                ScheduleOutlineRefreshOnUi(immediate: false);
        });
    }

    private void OnOutlineSessionDisposed(EditorSession session)
    {
        if (Volatile.Read(ref searchAndQuickOpenDetached) != 0 || !uiDispatcher.IsAlive)
            return;

        Post(() =>
        {
            if (Volatile.Read(ref searchAndQuickOpenDetached) != 0)
                return;

            if (outlineDocumentUri is { } uri &&
                WorkspaceEditTransactionCoordinator.CanonicalUriKey(uri) ==
                    WorkspaceEditTransactionCoordinator.CanonicalUriKey(session.CanonicalUri))
            {
                outlineDocumentUri = null;
                outlineSymbols.Value = [];
                outlineLoading.Value = false;
                outlineSelectedSymbolKey.Value = null;
            }
        });
    }

    private void CancelWorkspaceSearchOperationsThreadSafe()
    {
        lock (workspaceSearchGate)
        {
            long cancelledId = Interlocked.Increment(ref nextWorkspaceSearchQueryId);
            Volatile.Write(ref latestWorkspaceSearchQueryId, cancelledId);
            CancelAndDisposeCtsLocked(ref searchDebounceCts);
            CancelAndDisposeCtsLocked(ref activeWorkspaceSearchCts);
        }
    }

    private void CancelQuickOpenOperationsThreadSafe()
    {
        lock (quickOpenGate)
        {
            CancelAndDisposeCtsLocked(ref activeQuickOpenFileIndexCts);
            CancelAndDisposeCtsLocked(ref activeQuickOpenSymbolsCts);
            activeQuickOpenFileIndexTask = null;
        }
    }

    private void CancelOutlineOperationsThreadSafe()
    {
        lock (outlineGate)
        {
            long cancelledId = Interlocked.Increment(ref nextOutlineRequestId);
            Volatile.Write(ref latestOutlineRequestId, cancelledId);
            CancelAndDisposeCtsLocked(ref outlineDebounceCts);
            CancelAndDisposeCtsLocked(ref activeOutlineRequestCts);
        }
    }

    private void RunSearchUiMutation(Action action)
    {
        if (uiDispatcher.CheckAccess() || !IsMounted)
            action();
        else
            Post(action);
    }

    private static string TrimRootSeparator(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath);
        if (root is not null && Documents.PathComparer.Equals(fullPath, root))
            return fullPath;
        return fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
}

using System.Globalization;
using System.Runtime.CompilerServices;
using AwA.Arc;
using AwA.Code.Core.Search;
using AwA.Code.Desktop.Commanding;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

internal readonly record struct SearchFileGroupRowData(
    WorkspaceSearchFileResult File,
    int VisibleMatchCount,
    bool IsCollapsed);

internal readonly record struct SearchMatchRowData(
    WorkspaceSearchFileResult File,
    WorkspaceSearchMatch Match);

/// <summary>
/// Zero-boxing C# 15 union representing a flattened visible row in <see cref="SearchPanel"/>.
/// </summary>
[Union]
internal readonly struct SearchVirtualRow : IUnion
{
    private const byte TagNone = 0;
    private const byte TagFileGroup = 1;
    private const byte TagMatch = 2;

    private readonly byte tag;
    private readonly SearchFileGroupRowData fileGroup;
    private readonly SearchMatchRowData match;

    public SearchVirtualRow(SearchFileGroupRowData fileGroup)
    {
        tag = TagFileGroup;
        this.fileGroup = fileGroup;
        match = default;
    }

    public SearchVirtualRow(SearchMatchRowData match)
    {
        tag = TagMatch;
        fileGroup = default;
        this.match = match;
    }

    public object? Value => tag switch
    {
        TagFileGroup => fileGroup,
        TagMatch => match,
        _ => null,
    };

    public bool HasValue => tag != TagNone;

    public bool TryGetValue(out SearchFileGroupRowData value)
    {
        value = fileGroup;
        return tag == TagFileGroup;
    }

    public bool TryGetValue(out SearchMatchRowData value)
    {
        value = match;
        return tag == TagMatch;
    }

    public static implicit operator SearchVirtualRow(SearchFileGroupRowData value) => new(value);
    public static implicit operator SearchVirtualRow(SearchMatchRowData value) => new(value);
}

/// <summary>
/// VS Code-style workspace full-text Search &amp; Cross-File Replace sidebar panel.
/// Mounted via <see cref="Workbench.RenderSearchSidebarOnUi"/>.
/// </summary>
internal sealed partial class SearchPanel(Workbench owner) : Component
{
    internal const int VirtualizationThreshold = 150;
    private const double VirtualRowHeightPx = 22.0;
    private const double DefaultViewportHeightPx = 420.0;
    private const int OverscanRows = 16;

    private Workbench owner = owner;
    private readonly Ref<Element> searchInputRef = new();
    private readonly Ref<Element> replaceInputRef = new();
    private readonly ScrollController resultsScrollController = new() { ScrollAnchoring = false };
    private string lastQuerySignature = string.Empty;
    private long lastWorkspaceEpoch = -1;
    private long lastCompletedQueryId = -1;

    private bool ResetResultsScrollIfQueryChanged(
        string querySignature,
        long workspaceEpoch,
        long completedQueryId,
        bool isSearching)
    {
        bool queryChanged = !string.Equals(lastQuerySignature, querySignature, StringComparison.Ordinal) ||
            lastWorkspaceEpoch != workspaceEpoch;
        bool newResultCompleted = !isSearching && completedQueryId > 0 && lastCompletedQueryId != completedQueryId;

        if (!queryChanged && !newResultCompleted)
            return false;

        lastQuerySignature = querySignature;
        lastWorkspaceEpoch = workspaceEpoch;
        if (!isSearching && completedQueryId > 0)
            lastCompletedQueryId = completedQueryId;

        if (!queryChanged)
            return false;

        resultsScrollController.JumpTo(0, 0);
        return true;
    }

    protected override bool CanAdoptProps(Component other) =>
        other is SearchPanel sp && ReferenceEquals(owner, sp.owner);

    protected override void AdoptProps(Component other) =>
        owner = ((SearchPanel)other).owner;

    protected override void OnMount() => searchInputRef.Current?.Focus();

    private void OnSearchInputKeyDown(KeyEvent e)
    {
        if (DesktopKeyMapper.IsImeOrDeadKey(e) ||
            (searchInputRef.Current is InputElement ie && ie.IsComposing))
        {
            return;
        }

        if ((e.Modifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) != 0)
            return;

        bool handled = e.PhysicalKey switch
        {
            PhysicalKey.ArrowUp => owner.NavigateWorkspaceSearchQueryHistoryOnUi(-1),
            PhysicalKey.ArrowDown => owner.NavigateWorkspaceSearchQueryHistoryOnUi(+1),
            _ => false,
        };

        if (handled)
        {
            e.PreventDefault();
            e.StopPropagation();
        }
    }

    private void OnReplaceInputKeyDown(KeyEvent e)
    {
        if (DesktopKeyMapper.IsImeOrDeadKey(e) ||
            (replaceInputRef.Current is InputElement ie && ie.IsComposing))
        {
            return;
        }

        if ((e.Modifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) != 0)
            return;

        bool handled = e.PhysicalKey switch
        {
            PhysicalKey.ArrowUp => owner.NavigateWorkspaceSearchReplaceHistoryOnUi(-1),
            PhysicalKey.ArrowDown => owner.NavigateWorkspaceSearchReplaceHistoryOnUi(+1),
            _ => false,
        };

        if (handled)
        {
            e.PreventDefault();
            e.StopPropagation();
        }
    }

    protected override Node Build()
    {
        var pattern = owner.WorkspaceSearchPatternState.Value;
        var replaceText = owner.WorkspaceSearchReplaceTextState.Value;
        var replaceExpanded = owner.WorkspaceSearchReplaceExpandedState.Value;
        var detailsExpanded = owner.WorkspaceSearchDetailsExpandedState.Value;
        var matchCase = owner.WorkspaceSearchMatchCaseState.Value;
        var wholeWord = owner.WorkspaceSearchWholeWordState.Value;
        var useRegex = owner.WorkspaceSearchUseRegexState.Value;
        var preserveCase = owner.SearchPreserveCaseState.Value;
        var onlyOpenEditors = owner.WorkspaceSearchOnlyOpenEditorsState.Value;
        var includeGlob = owner.WorkspaceSearchIncludeGlobState.Value;
        var excludeGlob = owner.WorkspaceSearchExcludeGlobState.Value;
        var isSearching = owner.WorkspaceSearchRunningState.Value;
        var isReplacing = owner.WorkspaceSearchReplacingState.Value;
        var latestResult = owner.WorkspaceSearchResultState.Value;
        var streamedFiles = owner.WorkspaceSearchStreamingFilesState.Value;
        var collapsedFiles = owner.WorkspaceSearchCollapsedFilesState.Value;
        var excludedMatchIds = owner.WorkspaceSearchExcludedMatchIdsState.Value;
        var selectedMatchId = owner.WorkspaceSearchSelectedMatchIdState.Value;
        var notice = owner.WorkspaceSearchNoticeState.Value;
        var truncatedWarning = owner.WorkspaceSearchTruncatedWarningState.Value;

        if (latestResult is not null && latestResult.WorkspaceEpoch != owner.WorkspaceEpoch)
            latestResult = null;

        var activeFiles = isSearching
            ? streamedFiles
            : (latestResult?.Files ?? []);

        var querySignature = string.Create(
            CultureInfo.InvariantCulture,
            $"{(matchCase ? 1 : 0)}{(wholeWord ? 1 : 0)}{(useRegex ? 1 : 0)}{(onlyOpenEditors ? 1 : 0)}|{includeGlob}|{excludeGlob}|{pattern}");
        bool queryChanged = ResetResultsScrollIfQueryChanged(
            querySignature,
            owner.WorkspaceEpoch,
            latestResult?.QueryId ?? -1,
            isSearching);

        var rootChildren = new NodeList();

        // 1. Search / Replace compact form
        var searchForm = BuildSearchForm(
            pattern,
            replaceText,
            replaceExpanded,
            detailsExpanded,
            matchCase,
            wholeWord,
            useRegex,
            preserveCase,
            onlyOpenEditors,
            includeGlob,
            excludeGlob,
            isSearching,
            isReplacing,
            latestResult,
            excludedMatchIds);
        searchForm.Key = "search-form";
        rootChildren.Add(searchForm);

        // 2. Pattern error / truncation warning / operation notice banners
        if (latestResult is { HasError: true } errResult)
        {
            var errBanner = new Div
            {
                Key = "search-error",
                Class = "wb-qi-validation wb-qi-validation-error wb-search-error",
                Style = "margin:0 8px 6px;flex-shrink:0;",
                Children =
                [
                    Workbench.Glyph(ArcIcons.CircleAlert, 13),
                    new Text(errResult.InvalidPatternError!) { Class = "wb-qi-validation-text" },
                ],
            };
            errBanner.Attributes["data-slot"] = "search-error";
            rootChildren.Add(errBanner);
        }

        if (!string.IsNullOrWhiteSpace(truncatedWarning))
        {
            var confirmPartialBtn = Workbench.ActionButton(
                owner.L("search.replaceDisplayedOnlyShort"),
                "wb-ext-btn",
                () => owner.TriggerReplaceAllFromUi(allowTruncated: true),
                new Text(owner.L("search.replaceDisplayed")));
            confirmPartialBtn.Attributes["data-slot"] = "search-replace-partial-confirm";

            var warnBanner = new Div
            {
                Key = "search-truncated-warning",
                Class = "wb-qi-validation wb-qi-validation-warning wb-search-truncated",
                Style = "margin:0 8px 6px;flex-direction:column;align-items:flex-start;gap:5px;flex-shrink:0;",
                Children =
                [
                    new Div
                    {
                        Style = "display:flex;flex-direction:row;align-items:flex-start;gap:6px;width:100%;",
                        Children =
                        [
                            Workbench.Glyph(ArcIcons.TriangleAlert, 13),
                            new Text(truncatedWarning!) { Class = "wb-qi-validation-text" },
                        ],
                    },
                    confirmPartialBtn,
                ],
            };
            warnBanner.Attributes["data-slot"] = "search-truncated-warning";
            rootChildren.Add(warnBanner);
        }

        if (!string.IsNullOrWhiteSpace(notice))
        {
            var noticeBanner = new Div
            {
                Key = "search-notice",
                Class = "wb-ext-notice wb-search-notice",
                Style = "margin:0 8px 6px;flex-shrink:0;",
                Children =
                [
                    new Text(notice!) { Class = "wb-truncate" },
                    Workbench.ActionButton(
                        owner.L("search.closeNotice"),
                        "wb-close",
                        () => owner.WorkspaceSearchNoticeState.Value = null,
                        Workbench.Glyph(ArcIcons.X, 12)),
                ],
            };
            noticeBanner.Attributes["data-slot"] = "search-notice";
            rootChildren.Add(noticeBanner);
        }

        // 3. Summary row
        if (BuildSummaryRow(pattern, isSearching, isReplacing, latestResult, activeFiles, excludedMatchIds) is { } summary)
        {
            summary.Key = "search-summary";
            rootChildren.Add(summary);
        }

        // 4. Grouped results tree
        var resultsTree = BuildResultsTree(
            pattern,
            replaceText,
            replaceExpanded,
            useRegex,
            preserveCase,
            isSearching,
            latestResult,
            activeFiles,
            collapsedFiles,
            excludedMatchIds,
            selectedMatchId,
            forceScrollTopZero: queryChanged);
        resultsTree.Key = "search-results";
        rootChildren.Add(resultsTree);

        var panel = new Div
        {
            Class = "wb-search-panel",
            Style = "display:flex;flex-direction:column;flex:1;min-height:0;min-width:0;",
            Children = rootChildren,
        };
        panel.Attributes["data-slot"] = "search-panel";
        return panel;
    }

    private Node BuildSearchForm(
        string pattern,
        string replaceText,
        bool replaceExpanded,
        bool detailsExpanded,
        bool matchCase,
        bool wholeWord,
        bool useRegex,
        bool preserveCase,
        bool onlyOpenEditors,
        string includeGlob,
        string excludeGlob,
        bool isSearching,
        bool isReplacing,
        WorkspaceSearchResult? latestResult,
        HashSet<string> excludedMatchIds)
    {
        var motionLevel = ArcThemeManager.MotionLevel;
        var toggleChevron = new Svg(ArcIcons.ChevronRight)
        {
            Style = WorkbenchMotion.ChevronStyle(replaceExpanded, 13, motionLevel),
        };
        var toggleReplaceBtn = Workbench.ActionButton(
            replaceExpanded ? owner.L("search.collapseReplace") : owner.L("search.expandReplace"),
            "wb-tool wb-search-toggle-replace",
            owner.ToggleWorkspaceSearchReplaceExpandedOnUi,
            toggleChevron);
        toggleReplaceBtn.Style = "width:18px;align-self:stretch;min-height:26px;flex-shrink:0;";
        toggleReplaceBtn.Attributes["data-slot"] = "search-toggle-replace";
        toggleReplaceBtn.Attributes["aria-expanded"] = replaceExpanded ? "true" : "false";

        var flagToggles = new Div
        {
            Class = "wb-search-flags",
            Style = "display:flex;flex-direction:row;align-items:center;gap:2px;flex-shrink:0;",
            Children =
            [
                BuildFlagToggle(
                    slot: "search-toggle-case",
                    label: owner.L("search.matchCase"),
                    text: "Aa",
                    active: matchCase,
                    onClick: () => owner.SetWorkspaceSearchOptions(matchCase: !owner.WorkspaceSearchMatchCase)),
                BuildFlagToggle(
                    slot: "search-toggle-whole-word",
                    label: owner.L("search.wholeWord"),
                    text: "ab",
                    active: wholeWord,
                    onClick: () => owner.SetWorkspaceSearchOptions(wholeWord: !owner.WorkspaceSearchWholeWord)),
                BuildFlagToggle(
                    slot: "search-toggle-regex",
                    label: owner.L("search.useRegex"),
                    text: ".*",
                    active: useRegex,
                    onClick: () => owner.SetWorkspaceSearchOptions(useRegex: !owner.WorkspaceSearchUseRegex)),
            ],
        };

        var searchInputAttrs = new AttributeDictionary
        {
            ["data-slot"] = "search-query-input",
            ["aria-label"] = owner.L("search.aria"),
        };
        var searchInput = new AwA.Arc.Input
        {
            Ref = searchInputRef,
            Size = ControlSize.Small,
            Class = "wb-search-input",
            Value = pattern,
            Placeholder = owner.L("search.placeholder"),
            Trailing = flagToggles,
            ValueChanged = owner.UpdateWorkspaceSearchPatternFromUi,
            OnSubmit = _ => owner.TriggerWorkspaceSearchFromUi(immediate: true),
            Rest = searchInputAttrs,
        };

        var searchInputRow = new Div
        {
            Class = "wb-search-row",
            Style = "display:flex;flex-direction:row;align-items:center;gap:4px;min-width:0;",
            Children =
            [
                new Div
                {
                    Style = "flex:1;min-width:0;",
                    OnKeyDown = OnSearchInputKeyDown,
                    Children = [searchInput],
                },
            ],
        };

        var inputsColumn = new NodeList { searchInputRow };

        if (replaceExpanded)
        {
            var preserveCaseBtn = BuildFlagToggle(
                slot: "search-toggle-preserve-case",
                label: owner.L("search.preserveCase"),
                text: "AB",
                active: preserveCase,
                onClick: owner.ToggleWorkspaceSearchPreserveCaseOnUi);

            var replaceInputAttrs = new AttributeDictionary
            {
                ["data-slot"] = "search-replace-input",
                ["aria-label"] = owner.L("search.replaceWithAria"),
            };
            var replaceInput = new AwA.Arc.Input
            {
                Ref = replaceInputRef,
                Size = ControlSize.Small,
                Class = "wb-search-input",
                Value = replaceText,
                Placeholder = owner.L("search.replacePlaceholder"),
                Trailing = preserveCaseBtn,
                ValueChanged = owner.SetWorkspaceReplaceText,
                OnSubmit = _ =>
                {
                    if (!string.IsNullOrEmpty(owner.WorkspaceReplaceText))
                        owner.RecordWorkspaceSearchReplaceHistoryOnUi(owner.WorkspaceReplaceText);
                    owner.TriggerReplaceAllFromUi(allowTruncated: false);
                },
                Rest = replaceInputAttrs,
            };

            bool hasActiveMatches = latestResult is { HasError: false } &&
                CountRemainingMatches(latestResult.Files, excludedMatchIds) > 0;
            var replaceAllBtn = Workbench.ActionButton(
                owner.L("search.replaceAll"),
                "wb-tool wb-search-replace-all",
                () =>
                {
                    if (!isReplacing && hasActiveMatches)
                        owner.TriggerReplaceAllFromUi(allowTruncated: false);
                },
                Workbench.Glyph(ArcIcons.ReplaceAll, 14));
            replaceAllBtn.Style = hasActiveMatches && !isReplacing
                ? "width:24px;height:24px;flex-shrink:0;border-radius:3px;"
                : "width:24px;height:24px;flex-shrink:0;border-radius:3px;opacity:0.45;";
            replaceAllBtn.Attributes["data-slot"] = "search-replace-all";
            replaceAllBtn.Attributes["data-disabled"] = hasActiveMatches && !isReplacing ? "false" : "true";

            inputsColumn.Add(new Div
            {
                Class = "wb-search-row",
                Style = "display:flex;flex-direction:row;align-items:center;gap:4px;min-width:0;",
                Children =
                [
                    new Div
                    {
                        Style = "flex:1;min-width:0;",
                        OnKeyDown = OnReplaceInputKeyDown,
                        Children = [replaceInput],
                    },
                    replaceAllBtn,
                ],
            });
        }

        var topRow = new Div
        {
            Class = "wb-search-top",
            Style = "display:flex;flex-direction:row;align-items:flex-start;gap:3px;width:100%;min-width:0;",
            Children =
            [
                toggleReplaceBtn,
                new Div
                {
                    Style = "display:flex;flex-direction:column;flex:1;min-width:0;gap:4px;",
                    Children = inputsColumn,
                },
            ],
        };

        var openEditorsToggleBtn = Workbench.ActionButton(
            owner.L("search.onlyOpenEditors"),
            onlyOpenEditors ? "wb-tool wb-problems-toggle-active" : "wb-tool",
            owner.ToggleWorkspaceSearchOnlyOpenEditorsOnUi,
            Workbench.Glyph(ArcIcons.BookOpen, 13));
        openEditorsToggleBtn.Style = onlyOpenEditors
            ? "width:20px;height:18px;border-radius:3px;background:#04395e;border:1px solid #0078d4;color:#ffffff;"
            : "width:20px;height:18px;border-radius:3px;border:1px solid transparent;";
        openEditorsToggleBtn.Attributes["data-slot"] = "search-toggle-open-editors";
        openEditorsToggleBtn.Attributes["aria-pressed"] = onlyOpenEditors ? "true" : "false";

        var detailsToggleBtn = Workbench.ActionButton(
            detailsExpanded ? owner.L("search.hideIncludeExclude") : owner.L("search.toggleIncludeExclude"),
            detailsExpanded ? "wb-tool wb-problems-toggle-active" : "wb-tool",
            owner.ToggleWorkspaceSearchDetailsExpandedOnUi,
            Workbench.Glyph(ArcIcons.Ellipsis, 14));
        detailsToggleBtn.Style = "width:20px;height:18px;border-radius:3px;";
        detailsToggleBtn.Attributes["data-slot"] = "search-toggle-details";
        detailsToggleBtn.Attributes["aria-expanded"] = detailsExpanded ? "true" : "false";

        var formChildren = new NodeList
        {
            topRow,
            new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;justify-content:flex-end;gap:4px;height:18px;",
                Children = [openEditorsToggleBtn, detailsToggleBtn],
            },
        };

        if (detailsExpanded)
        {
            var includeAttrs = new AttributeDictionary
            {
                ["data-slot"] = "search-include-input",
                ["aria-label"] = owner.L("search.includeFilesAria"),
            };
            var excludeAttrs = new AttributeDictionary
            {
                ["data-slot"] = "search-exclude-input",
                ["aria-label"] = owner.L("search.excludeFilesAria"),
            };

            formChildren.Add(new Div
            {
                Class = "wb-search-details",
                Style = "display:flex;flex-direction:column;gap:4px;padding-left:21px;",
                Children =
                [
                    new Text(owner.L("search.includeFilesAria")) { Style = "font-size:11px;color:#9d9d9d;" },
                    new AwA.Arc.Input
                    {
                        Size = ControlSize.Small,
                        Value = includeGlob,
                        Placeholder = owner.L("search.includePlaceholder"),
                        ValueChanged = text => owner.SetWorkspaceSearchOptions(includeGlob: text),
                        OnSubmit = _ => owner.TriggerWorkspaceSearchFromUi(immediate: true),
                        Rest = includeAttrs,
                    },
                    new Text(owner.L("search.excludeFilesAria")) { Style = "font-size:11px;color:#9d9d9d;" },
                    new AwA.Arc.Input
                    {
                        Size = ControlSize.Small,
                        Value = excludeGlob,
                        Placeholder = owner.L("search.excludePlaceholder"),
                        ValueChanged = text => owner.SetWorkspaceSearchOptions(excludeGlob: text),
                        OnSubmit = _ => owner.TriggerWorkspaceSearchFromUi(immediate: true),
                        Rest = excludeAttrs,
                    },
                ],
            });
        }

        if (isSearching || isReplacing)
            formChildren.Add(WorkbenchMotion.BuildProgressBar("search-progress", active: true));

        var form = new Div
        {
            Class = "wb-search-form",
            Style = "display:flex;flex-direction:column;gap:4px;padding:4px 8px 6px;border-bottom:1px solid var(--wb-border);flex-shrink:0;",
            Children = formChildren,
        };
        form.Attributes["data-slot"] = "search-form";
        return form;
    }

    private static Node BuildFlagToggle(string slot, string label, string text, bool active, Action onClick)
    {
        var btn = Workbench.ActionButton(
            label,
            active ? "wb-search-flag wb-problems-toggle-active" : "wb-search-flag",
            onClick,
            new Text(text));
        btn.Style = active
            ? "min-width:22px;height:22px;padding:0 4px;justify-content:center;border-radius:3px;font-size:11px;font-weight:600;background:#04395e;border:1px solid #0078d4;color:#ffffff;"
            : "min-width:22px;height:22px;padding:0 4px;justify-content:center;border-radius:3px;font-size:11px;color:#9d9d9d;border:1px solid transparent;";
        btn.Attributes["data-slot"] = slot;
        btn.Attributes["aria-pressed"] = active ? "true" : "false";
        return btn;
    }

    private Node? BuildSummaryRow(
        string pattern,
        bool isSearching,
        bool isReplacing,
        WorkspaceSearchResult? latestResult,
        IReadOnlyList<WorkspaceSearchFileResult> activeFiles,
        HashSet<string> excludedMatchIds)
    {
        if (string.IsNullOrEmpty(pattern) && !isSearching && latestResult is null)
            return null;

        string summaryText;
        if (isReplacing)
        {
            summaryText = owner.L("search.applyingReplace");
        }
        else if (isSearching)
        {
            int streamedMatches = 0;
            for (int i = 0; i < activeFiles.Count; i++)
                streamedMatches += activeFiles[i].MatchCount;
            summaryText = activeFiles.Count > 0
                ? owner.L("search.progress", activeFiles.Count, streamedMatches)
                : owner.L("search.searching");
        }
        else if (latestResult is { HasError: true })
        {
            summaryText = owner.L("search.syntaxError");
        }
        else
        {
            int remainingMatches = 0;
            int visibleFiles = 0;
            for (int i = 0; i < activeFiles.Count; i++)
            {
                int countInFile = CountRemainingMatchesInFile(activeFiles[i], excludedMatchIds);
                if (countInFile > 0)
                {
                    visibleFiles++;
                    remainingMatches += countInFile;
                }
            }

            summaryText = remainingMatches > 0
                ? owner.L("search.resultsFiles", remainingMatches, visibleFiles)
                : owner.L("search.noResults");
            if (excludedMatchIds.Count > 0)
                summaryText += owner.L("search.excludedCount", excludedMatchIds.Count);
        }

        var rowChildren = new NodeList
        {
            new Text(summaryText) { Class = "wb-truncate", Style = "font-size:11px;color:#9d9d9d;flex:1;" },
        };

        if (excludedMatchIds.Count > 0)
        {
            var restoreBtn = Workbench.ActionButton(
                owner.L("search.restoreAllExcluded"),
                "wb-ext-btn",
                owner.ClearExcludedWorkspaceSearchMatches,
                new Text(owner.L("search.restoreAllExcluded")));
            restoreBtn.Style = "height:18px;padding:0 5px;font-size:10px;";
            restoreBtn.Attributes["data-slot"] = "search-restore-excluded";
            rowChildren.Add(restoreBtn);
        }

        var summary = new Div
        {
            Class = "wb-search-summary",
            Style = "display:flex;flex-direction:row;align-items:center;gap:6px;padding:4px 10px;min-height:22px;flex-shrink:0;",
            Children = rowChildren,
        };
        summary.Attributes["data-slot"] = "search-summary";
        return summary;
    }

    private Node BuildResultsTree(
        string pattern,
        string replaceText,
        bool replaceExpanded,
        bool useRegex,
        bool preserveCase,
        bool isSearching,
        WorkspaceSearchResult? latestResult,
        IReadOnlyList<WorkspaceSearchFileResult> activeFiles,
        HashSet<string> collapsedFiles,
        HashSet<string> excludedMatchIds,
        string? selectedMatchId,
        bool forceScrollTopZero = false)
    {
        if (string.IsNullOrEmpty(pattern) && !isSearching && latestResult is null)
        {
            var hint = new Text(owner.L("search.hint")) { Class = "wb-hint" };
            hint.Attributes["data-slot"] = "search-empty-hint";
            var emptyList = new Div
            {
                Key = "search-results",
                Class = "wb-search-results",
                Style = "display:flex;flex-direction:column;flex:1;min-height:0;overflow-y:auto;overflow-x:hidden;padding-bottom:6px;",
                ScrollController = resultsScrollController,
                Children = [with(capacity: 1), hint],
            };
            emptyList.Attributes["data-slot"] = "search-results";
            return emptyList;
        }

        int estimatedRows = activeFiles.Count;
        for (int f = 0; f < activeFiles.Count; f++)
        {
            if (!collapsedFiles.Contains(activeFiles[f].FilePath))
                estimatedRows += activeFiles[f].Matches.Count;
        }

        List<SearchVirtualRow> flatRows = [with(capacity: Math.Max(1, estimatedRows))];
        bool hasExclusions = excludedMatchIds.Count > 0;

        for (int f = 0; f < activeFiles.Count; f++)
        {
            var file = activeFiles[f];
            int visibleCount = hasExclusions
                ? CountRemainingMatchesInFile(file, excludedMatchIds)
                : file.Matches.Count;
            if (visibleCount == 0)
                continue;

            bool isCollapsed = collapsedFiles.Contains(file.FilePath);
            flatRows.Add(new SearchFileGroupRowData(file, visibleCount, isCollapsed));
            if (isCollapsed)
                continue;

            var matches = file.Matches;
            for (int m = 0; m < matches.Count; m++)
            {
                var match = matches[m];
                if (hasExclusions && excludedMatchIds.Contains(match.MatchId))
                    continue;
                flatRows.Add(new SearchMatchRowData(file, match));
            }
        }

        int totalRows = flatRows.Count;
        bool virtualize = totalRows > VirtualizationThreshold;
        int firstIdx = 0;
        int lastIdx = totalRows;

        if (virtualize)
        {
            // Read the live reactive scroll offset directly so the virtualized window can never
            // drift out of sync with ScrollController.OffsetY (which caused blank panels when scrolled; cf. #55).
            double maxScrollTop = Math.Max(0.0, (totalRows - 1) * VirtualRowHeightPx);
            double liveOffsetY = resultsScrollController.ReactiveOffsetY;
            double scrollTop = forceScrollTopZero
                ? 0.0
                : Math.Clamp(liveOffsetY, 0.0, maxScrollTop);
            double viewportH = resultsScrollController.ViewportSize.Height > 1.0
                ? resultsScrollController.ViewportSize.Height
                : DefaultViewportHeightPx;
            int visibleCount = Math.Max(1, (int)Math.Ceiling(viewportH / VirtualRowHeightPx));
            firstIdx = Math.Clamp((int)Math.Floor(scrollTop / VirtualRowHeightPx) - OverscanRows, 0, Math.Max(0, totalRows - 1));
            lastIdx = Math.Min(totalRows, firstIdx + visibleCount + OverscanRows * 2);
        }

        int renderCapacity = (lastIdx - firstIdx) + (virtualize ? 2 : 0);
        NodeList rows = [with(capacity: Math.Max(1, renderCapacity))];

        if (virtualize && firstIdx > 0)
        {
            double topHeight = firstIdx * VirtualRowHeightPx;
            var topSpacer = new Div
            {
                Key = "search-spacer-top",
                Style = string.Create(CultureInfo.InvariantCulture, $"height:{topHeight:0}px;flex-shrink:0;"),
            };
            topSpacer.Attributes["data-slot"] = "search-spacer-top";
            rows.Add(topSpacer);
        }

        for (int idx = firstIdx; idx < lastIdx; idx++)
        {
            var rowItem = flatRows[idx];
            // Use typed union accessors to avoid .NET 11 union switch IL issues (cf. PR #38).
            if (rowItem.TryGetValue(out SearchFileGroupRowData groupRowData))
            {
                rows.Add(BuildFileGroupRow(groupRowData.File, groupRowData.VisibleMatchCount, groupRowData.IsCollapsed, replaceExpanded));
            }
            else if (rowItem.TryGetValue(out SearchMatchRowData matchRowData))
            {
                bool isSelected = string.Equals(selectedMatchId, matchRowData.Match.MatchId, StringComparison.Ordinal);
                rows.Add(BuildMatchRow(matchRowData.File, matchRowData.Match, replaceExpanded, replaceText, useRegex, preserveCase, isSelected));
            }
        }

        if (virtualize && lastIdx < totalRows)
        {
            double bottomHeight = (totalRows - lastIdx) * VirtualRowHeightPx;
            var bottomSpacer = new Div
            {
                Key = "search-spacer-bottom",
                Style = string.Create(CultureInfo.InvariantCulture, $"height:{bottomHeight:0}px;flex-shrink:0;"),
            };
            bottomSpacer.Attributes["data-slot"] = "search-spacer-bottom";
            rows.Add(bottomSpacer);
        }

        var list = new Div
        {
            Key = "search-results",
            Class = "wb-search-results",
            Style = "display:flex;flex-direction:column;flex:1;min-height:0;overflow-y:auto;overflow-x:hidden;padding-bottom:6px;",
            ScrollController = resultsScrollController,
            Children = rows,
        };
        list.Attributes["data-slot"] = "search-results";
        list.Attributes["data-total-rows"] = totalRows.ToString(CultureInfo.InvariantCulture);
        if (virtualize)
            list.Attributes["data-virtualized"] = "true";
        return list;
    }

    private Node BuildFileGroupRow(
        WorkspaceSearchFileResult file,
        int visibleMatchCount,
        bool isCollapsed,
        bool replaceExpanded)
    {
        var fileName = Path.GetFileName(file.FilePath);
        if (string.IsNullOrEmpty(fileName))
            fileName = file.RelativePath;
        var relDir = Path.GetDirectoryName(file.RelativePath)?.Replace('\\', '/') ?? string.Empty;
        if (relDir == ".")
            relDir = string.Empty;

        var groupChildren = new NodeList
        {
            Workbench.Glyph(isCollapsed ? ArcIcons.ChevronRight : ArcIcons.ChevronDown, 14),
            Workbench.FileIcon(fileName),
            new Text(fileName) { Class = "wb-problem-file-name", Style = "font-size:13px;" },
        };

        if (!string.IsNullOrEmpty(relDir))
            groupChildren.Add(new Text(relDir) { Class = "wb-problem-file-path wb-truncate" });

        if (file.IsDirty)
        {
            var dirtyTag = new Text("M") { Style = "font-size:10px;color:#e2c08d;margin-left:3px;flex-shrink:0;" };
            dirtyTag.Attributes["data-slot"] = "search-file-dirty";
            groupChildren.Add(dirtyTag);
        }

        var badge = new Div
        {
            Class = "wb-problem-count-badge",
            Style = "margin-left:auto;",
            Children = [new Text(visibleMatchCount.ToString(CultureInfo.InvariantCulture))],
        };
        badge.Attributes["data-slot"] = "search-file-count";
        groupChildren.Add(badge);

        var capturedFile = file;
        if (replaceExpanded)
        {
            var fileReplaceBtn = new Button
            {
                Class = "wb-button wb-close wb-search-file-replace",
                Style = "width:18px;height:18px;flex-shrink:0;opacity:0.8;",
                OnClick = e =>
                {
                    e.StopPropagation();
                    owner.TriggerReplaceFileMatchesFromUi(capturedFile);
                },
                Children = [Workbench.Glyph(ArcIcons.ReplaceAll, 12)],
            };
            fileReplaceBtn.Attributes["type"] = "button";
            fileReplaceBtn.Attributes["title"] = owner.L("search.replaceFileAll");
            fileReplaceBtn.Attributes["aria-label"] = owner.L("search.replaceFileAll");
            fileReplaceBtn.Attributes["data-slot"] = "search-file-replace";
            fileReplaceBtn.Attributes["data-path"] = file.RelativePath;
            groupChildren.Add(fileReplaceBtn);
        }

        var capturedPath = file.FilePath;
        var fileDismissBtn = new Button
        {
            Class = "wb-button wb-close wb-search-file-dismiss",
            Style = "width:18px;height:18px;flex-shrink:0;opacity:0.75;",
            OnClick = e =>
            {
                e.StopPropagation();
                owner.ExcludeWorkspaceSearchFile(capturedPath);
            },
            Children = [Workbench.Glyph(ArcIcons.X, 11)],
        };
        fileDismissBtn.Attributes["type"] = "button";
        fileDismissBtn.Attributes["title"] = owner.L("search.excludeFile");
        fileDismissBtn.Attributes["aria-label"] = owner.L("search.excludeFile");
        fileDismissBtn.Attributes["data-slot"] = "search-file-dismiss";
        fileDismissBtn.Attributes["data-path"] = file.RelativePath;
        groupChildren.Add(fileDismissBtn);

        var fileRow = new Button
        {
            Key = "sf:" + file.FilePath,
            Class = "wb-button wb-problem-group wb-search-file",
            OnClick = _ => owner.ToggleWorkspaceSearchFileCollapsed(capturedPath),
            Children = groupChildren,
        };
        fileRow.Attributes["type"] = "button";
        fileRow.Attributes["title"] = file.RelativePath;
        fileRow.Attributes["aria-expanded"] = isCollapsed ? "false" : "true";
        fileRow.Attributes["data-slot"] = "search-file-group";
        fileRow.Attributes["data-path"] = file.RelativePath;
        return fileRow;
    }

    private Node BuildMatchRow(
        WorkspaceSearchFileResult file,
        WorkspaceSearchMatch match,
        bool replaceExpanded,
        string replaceText,
        bool useRegex,
        bool preserveCase,
        bool isSelected)
    {
        var lineText = match.LineText ?? string.Empty;
        int start = Math.Clamp(match.PreviewMatchStart, 0, lineText.Length);
        int length = Math.Clamp(match.PreviewMatchLength, 0, lineText.Length - start);

        var prefix = start > 0 ? lineText[..start].TrimStart() : string.Empty;
        var hit = length > 0 ? lineText.Substring(start, length) : match.MatchedText;
        var suffix = start + length < lineText.Length ? lineText[(start + length)..] : string.Empty;

        bool showReplacePreview = replaceExpanded && !string.IsNullOrEmpty(replaceText);
        string? computedReplacement = showReplacePreview
            ? Workbench.ComputeWorkspaceReplacementText(replaceText, match, useRegex, preserveCase)
            : null;

        var previewNodes = new NodeList();
        if (prefix.Length > 0)
            previewNodes.Add(new Text(prefix) { Style = "color:#cccccc;white-space:pre;" });

        var hitNode = new Text(hit)
        {
            Style = showReplacePreview
                ? "background:rgba(248,81,73,0.25);color:#ffb8b3;text-decoration:line-through;padding:0 1px;white-space:pre;"
                : "background:rgba(234,92,0,0.38);color:#ffffff;padding:0 1px;white-space:pre;",
        };
        if (showReplacePreview)
            hitNode.Attributes["data-slot"] = "search-match-preview-old";
        previewNodes.Add(hitNode);

        if (showReplacePreview)
        {
            var replacementNode = new Text(computedReplacement!)
            {
                Style = "background:rgba(46,160,67,0.28);color:#89d185;padding:0 2px;margin-left:2px;border-radius:2px;white-space:pre;",
            };
            replacementNode.Attributes["data-slot"] = "search-match-preview-new";
            previewNodes.Add(replacementNode);
        }

        if (suffix.Length > 0)
            previewNodes.Add(new Text(suffix) { Style = "color:#cccccc;white-space:pre;" });

        var previewWrap = new Div
        {
            Class = "wb-truncate",
            Style = "display:flex;flex-direction:row;align-items:center;flex:1;min-width:0;overflow:hidden;font-size:12px;pointer-events:none;",
            Children = previewNodes,
        };
        if (showReplacePreview)
        {
            previewWrap.Attributes["data-slot"] = "search-match-preview";
            previewWrap.Attributes["data-replacement"] = computedReplacement!;
        }

        var capturedFile = file;
        var capturedMatch = match;
        var capturedMatchId = match.MatchId;

        var rowChildren = new NodeList
        {
            new Text(match.StartLineNumber.ToString(CultureInfo.InvariantCulture))
            {
                Style = "font-size:11px;color:#8c8c8c;min-width:22px;text-align:right;flex-shrink:0;pointer-events:none;",
            },
            previewWrap,
        };

        if (replaceExpanded)
        {
            var replaceBtn = new Button
            {
                Class = "wb-button wb-close wb-search-match-replace",
                Style = "width:18px;height:18px;flex-shrink:0;opacity:0.8;",
                OnClick = e =>
                {
                    e.StopPropagation();
                    owner.TriggerReplaceSingleMatchFromUi(capturedFile, capturedMatch);
                },
                Children = [Workbench.Glyph(ArcIcons.Replace, 12)],
            };
            replaceBtn.Attributes["type"] = "button";
            replaceBtn.Attributes["title"] = owner.L("search.replaceMatch");
            replaceBtn.Attributes["aria-label"] = owner.L("search.replaceMatch");
            replaceBtn.Attributes["data-slot"] = "search-match-replace";
            replaceBtn.Attributes["data-match-id"] = match.MatchId;
            rowChildren.Add(replaceBtn);
        }

        var dismissBtn = new Button
        {
            Class = "wb-button wb-close wb-search-dismiss",
            Style = "width:18px;height:18px;flex-shrink:0;opacity:0.75;",
            OnClick = e =>
            {
                e.StopPropagation();
                owner.ExcludeWorkspaceSearchMatch(capturedMatchId);
            },
            Children = [Workbench.Glyph(ArcIcons.X, 11)],
        };
        dismissBtn.Attributes["type"] = "button";
        dismissBtn.Attributes["title"] = owner.L("search.excludeMatch");
        dismissBtn.Attributes["aria-label"] = owner.L("search.excludeMatchShort");
        dismissBtn.Attributes["data-slot"] = "search-match-dismiss";
        dismissBtn.Attributes["data-match-id"] = match.MatchId;
        rowChildren.Add(dismissBtn);

        var row = new Button
        {
            Key = "sm:" + match.MatchId,
            Class = isSelected ? "wb-button wb-problem-item wb-problem-item-selected wb-search-match" : "wb-button wb-problem-item wb-search-match",
            Style = "height:22px;padding:0 6px 0 26px;gap:5px;width:100%;",
            OnClick = e =>
            {
                e.StopPropagation();
                owner.TriggerNavigateToSearchMatchFromUi(capturedFile, capturedMatch);
            },
            Children = rowChildren,
        };
        row.Attributes["type"] = "button";
        row.Attributes["title"] = $"{file.RelativePath}:{match.StartLineNumber}:{match.StartColumn} — {lineText.Trim()}";
        row.Attributes["data-slot"] = "search-match-item";
        row.Attributes["data-match-id"] = match.MatchId;
        row.Attributes["data-line"] = match.StartLineNumber.ToString(CultureInfo.InvariantCulture);
        row.Attributes["data-column"] = match.StartColumn.ToString(CultureInfo.InvariantCulture);
        return row;
    }

    private static int CountRemainingMatches(IReadOnlyList<WorkspaceSearchFileResult> files, HashSet<string> excluded)
    {
        int total = 0;
        for (int i = 0; i < files.Count; i++)
            total += CountRemainingMatchesInFile(files[i], excluded);
        return total;
    }

    private static int CountRemainingMatchesInFile(WorkspaceSearchFileResult file, HashSet<string> excluded)
    {
        if (excluded.Count == 0)
            return file.MatchCount;
        int count = 0;
        for (int i = 0; i < file.Matches.Count; i++)
        {
            if (!excluded.Contains(file.Matches[i].MatchId))
                count++;
        }
        return count;
    }
}

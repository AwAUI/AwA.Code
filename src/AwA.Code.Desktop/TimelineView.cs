using System.Globalization;
using AwA.Arc;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Git;
using AwA.Code.Core.Workspace;
using AwAUI;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// VS Code-style collapsible "时间线 (TIMELINE)" accordion section mounted at the bottom of the Explorer sidebar
/// beneath Outline. Displays real per-file Git commit history via <see cref="IGitRepositoryService"/>,
/// and degrades gracefully in non-Git workspaces.
/// </summary>
internal sealed partial class TimelineView(Workbench owner, bool enableDrag = true) : Component
{
    private Workbench owner = owner;
    private bool enableDrag = enableDrag;

    protected override bool CanAdoptProps(Component other) =>
        other is TimelineView tv && ReferenceEquals(owner, tv.owner) && enableDrag == tv.enableDrag;

    protected override void AdoptProps(Component other)
    {
        owner = ((TimelineView)other).owner;
        enableDrag = ((TimelineView)other).enableDrag;
    }

    protected override Node Build()
    {
        _ = owner.AppearanceRevisionState.Value;
        var activeTab = owner.ActiveTabState.Value;
        var isExpanded = owner.TimelineExpandedState.Value;
        var isLoading = owner.TimelineLoadingState.Value;
        var entries = owner.TimelineEntriesState.Value;
        var isLight = owner.IsLightColorThemeOnUi;
        var motionLevel = ArcThemeManager.MotionLevel;
        bool isDragSource = enableDrag && owner.IsExplorerViewDragSourceOnUi(Workbench.ExplorerTimelineViewId);
        bool dropBefore = enableDrag && owner.TryGetExplorerViewDropTargetOnUi(Workbench.ExplorerTimelineViewId, out bool dropAfter) && !dropAfter;
        bool dropAfterTarget = enableDrag && owner.TryGetExplorerViewDropTargetOnUi(Workbench.ExplorerTimelineViewId, out bool after) && after;

        UseEffect(() =>
        {
            if (isExpanded)
                owner.NotifyTimelineRefreshNeededOnUi(activeTab);
            return null;
        }, isExpanded, activeTab?.EditorId, activeTab?.Session.CanonicalUri);

        var chevron = new Svg(ArcIcons.ChevronRight)
        {
            Style = WorkbenchMotion.ChevronStyle(isExpanded, 14, motionLevel),
        };

        var headerToggleBtn = new Button
        {
            Class = "wb-button wb-folder wb-outline-toggle" +
                (enableDrag ? " wb-explorer-view-drag-handle" : string.Empty),
            Style = "flex:1;min-width:0;height:22px;padding-left:4px;gap:3px;font-size:11px;font-weight:600;",
            OnClick = _ =>
            {
                if (enableDrag)
                {
                    owner.HandleExplorerViewHeaderClickOnUi(
                        Workbench.ExplorerTimelineViewId,
                        owner.ToggleTimelineExpandedOnUi);
                }
                else
                {
                    owner.ToggleTimelineExpandedOnUi();
                }
            },
            OnPointerDown = enableDrag ? e => owner.StartExplorerViewDragOnUi(Workbench.ExplorerTimelineViewId, e) : null,
            OnPointerMove = enableDrag ? owner.MoveExplorerViewDragOnUi : null,
            OnPointerUp = enableDrag ? e => owner.EndExplorerViewDragOnUi(e, cancel: false) : null,
            OnPointerCancel = enableDrag ? e => owner.EndExplorerViewDragOnUi(e, cancel: true) : null,
            Children =
            [
                chevron,
                new Text(owner.L("timeline.title")) { Class = "wb-truncate" },
            ],
        };
        headerToggleBtn.Attributes["type"] = "button";
        headerToggleBtn.Attributes["title"] = isExpanded ? owner.L("timeline.collapse") : owner.L("timeline.expand");
        headerToggleBtn.Attributes["aria-label"] = owner.L("timeline.title");
        headerToggleBtn.Attributes["aria-expanded"] = isExpanded ? "true" : "false";
        headerToggleBtn.Attributes["aria-grabbed"] = isDragSource ? "true" : "false";
        headerToggleBtn.Attributes["data-slot"] = "timeline-header";
        if (enableDrag)
            headerToggleBtn.Attributes["data-explorer-view-drag-handle"] = "true";

        var refreshBtn = Workbench.ActionButton(
            owner.L("timeline.refresh"),
            "wb-tool",
            () => owner.TriggerRefreshTimelineFromUi(),
            Workbench.Glyph(ArcIcons.RefreshCw, 13));
        refreshBtn.Style = "width:20px;height:20px;";
        refreshBtn.Attributes["data-slot"] = "timeline-refresh";

        var header = new Div
        {
            Class = "wb-outline-header wb-timeline-header",
            Children = [headerToggleBtn, refreshBtn],
        };

        var sectionChildren = new NodeList();
        if (enableDrag && isExpanded)
            sectionChildren.Add(owner.BuildExplorerSectionSashOnUi(Workbench.ExplorerTimelineViewId, growsDown: false));
        sectionChildren.Add(header);
        if (isExpanded)
        {
            if (isLoading)
                sectionChildren.Add(WorkbenchMotion.BuildProgressBar("timeline-progress", active: true));

            var bodyRows = new NodeList();
            if (activeTab is null || activeTab.Session.IsDisposed)
            {
                var empty = new Text(owner.L("timeline.empty")) { Class = "wb-hint wb-timeline-empty" };
                empty.Attributes["data-slot"] = "timeline-empty";
                bodyRows.Add(empty);
            }
            else if (isLoading && entries.Count == 0)
            {
                var loading = new Div
                {
                    Class = "wb-qp-loading",
                    Style = "padding:6px 14px;font-size:12px;",
                    Children = [Workbench.Glyph(ArcIcons.LoaderCircle, 13, spin: true), new Text(owner.L("timeline.loading"))],
                };
                loading.Attributes["data-slot"] = "timeline-loading";
                bodyRows.Add(loading);
            }
            else if (entries.Count == 0)
            {
                var empty = new Text(owner.L("timeline.empty")) { Class = "wb-hint wb-timeline-empty" };
                empty.Attributes["data-slot"] = "timeline-empty";
                bodyRows.Add(empty);
            }
            else
            {
                var localBadgeStyle = isLight
                    ? "font-size:10px;line-height:14px;padding:0 4px;border-radius:3px;flex-shrink:0;background:rgba(9,105,218,0.10);color:#0969da;border:1px solid rgba(9,105,218,0.24);"
                    : "font-size:10px;line-height:14px;padding:0 4px;border-radius:3px;flex-shrink:0;background:rgba(55,148,255,0.16);color:#75beff;border:1px solid rgba(55,148,255,0.28);";
                var gitBadgeStyle = isLight
                    ? "font-size:10px;line-height:14px;padding:0 4px;border-radius:3px;flex-shrink:0;background:rgba(26,127,55,0.10);color:#1a7f37;border:1px solid rgba(26,127,55,0.24);"
                    : "font-size:10px;line-height:14px;padding:0 4px;border-radius:3px;flex-shrink:0;background:rgba(137,209,133,0.14);color:#89d185;border:1px solid rgba(137,209,133,0.26);";

                for (int i = 0; i < entries.Count; i++)
                {
                    var entry = entries[i];
                    if (entry.Kind == UnifiedTimelineEntryKind.LocalHistory && entry.LocalHistory is { } localEntry)
                    {
                        var capturedLocal = localEntry;
                        var icon = Workbench.Glyph(ArcIcons.Clock, 12);
                        icon.Style = "width:12px;height:12px;flex-shrink:0;pointer-events:none;color:#75beff;";

                        var badge = new Text(owner.L("timeline.localHistory")) { Style = localBadgeStyle };
                        badge.Attributes["data-slot"] = "timeline-source-badge";
                        badge.Attributes["data-source-kind"] = "local-history";

                        var row = new Button
                        {
                            Key = "tl:" + entry.Id,
                            Class = "wb-button wb-timeline-item",
                            Style = "width:100%;text-align:left;",
                            OnClick = _ => owner.TriggerOpenLocalHistoryDiffFromUi(capturedLocal),
                            Children =
                            [
                                icon,
                                badge,
                                new Text(entry.Title) { Class = "wb-timeline-subject wb-truncate" },
                                new Text(FormatRelativeCommitAge(entry.TimestampUtc)) { Class = "wb-timeline-time" },
                            ],
                        };
                        row.Attributes["type"] = "button";
                        row.Attributes["data-slot"] = "timeline-local-history-row";
                        row.Attributes["data-timeline-kind"] = "local-history";
                        row.Attributes["data-local-history-id"] = localEntry.Id;
                        row.Attributes["title"] = owner.L("timeline.compare", entry.Title, entry.Subtitle, localEntry.TimestampUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture));
                        bodyRows.Add(row);
                    }
                    else
                    {
                        var commit = owner.TryGetTimelineCommitByHashOnUi(entry.CommitHash);
                        var capturedCommit = commit;
                        var icon = Workbench.Glyph(ArcIcons.GitBranch, 12);
                        icon.Style = "width:12px;height:12px;flex-shrink:0;pointer-events:none;color:#8c8c8c;";

                        var badge = new Text("Git") { Style = gitBadgeStyle };
                        badge.Attributes["data-slot"] = "timeline-source-badge";
                        badge.Attributes["data-source-kind"] = "git";

                        var subjectText = commit?.Subject ?? entry.Title;
                        var timestamp = commit?.AuthoredAt ?? entry.TimestampUtc;
                        var shortOid = commit?.ShortOid ?? entry.CommitHash ?? string.Empty;

                        var row = new Button
                        {
                            Key = "tl:" + entry.Id,
                            Class = "wb-button wb-timeline-item",
                            Style = "width:100%;text-align:left;",
                            OnClick = _ =>
                            {
                                if (capturedCommit is not null)
                                    owner.TriggerOpenTimelineCommitDiffFromUi(capturedCommit);
                            },
                            Children =
                            [
                                icon,
                                badge,
                                new Text(subjectText) { Class = "wb-timeline-subject wb-truncate" },
                                new Text(FormatRelativeCommitAge(timestamp)) { Class = "wb-timeline-time" },
                            ],
                        };
                        row.Attributes["type"] = "button";
                        row.Attributes["data-slot"] = "timeline-item";
                        row.Attributes["data-timeline-kind"] = "git";
                        row.Attributes["data-commit-hash"] = shortOid;
                        row.Attributes["title"] = commit is not null
                            ? owner.L("timeline.viewCommit", commit.ShortOid, commit.AuthorName, commit.Subject)
                            : entry.Title;
                        bodyRows.Add(row);
                    }
                }
            }

            double? customTimelineHeight = enableDrag
                ? owner.GetExplorerSectionBodyHeightOnUi(Workbench.ExplorerTimelineViewId)
                : null;
            string? timelineListStyle = customTimelineHeight is { } h
                ? FormattableString.Invariant($"height:{h:0.#}px;min-height:56px;max-height:none;")
                : null;

            var list = new Div
            {
                Ref = enableDrag ? owner.GetExplorerSectionBodyRef(Workbench.ExplorerTimelineViewId) : null,
                Class = "wb-timeline-list",
                Style = timelineListStyle,
                Children = bodyRows,
            };
            list.Attributes["data-slot"] = "timeline-list";
            sectionChildren.Add(list);
        }

        if (Workbench.BuildExplorerViewDropOverlayOnUi(dropBefore, dropAfterTarget) is { } dropOverlay)
            sectionChildren.Add(dropOverlay);

        var section = new Div
        {
            Class = BuildSectionClass(),
            Children = sectionChildren,
        };
        section.Attributes["data-slot"] = "timeline-section";
        section.Attributes["data-explorer-view-id"] = Workbench.ExplorerTimelineViewId;
        section.Attributes["data-expanded"] = isExpanded ? "true" : "false";
        section.Attributes["data-drag-source"] = isDragSource ? "true" : "false";
        return section;

        string BuildSectionClass()
        {
            string className = "wb-outline-section wb-timeline-section wb-explorer-view-section";
            if (isDragSource)
                className += " wb-explorer-view-drag-source";
            if (dropBefore)
                className += " wb-explorer-view-drop-before";
            else if (dropAfterTarget)
                className += " wb-explorer-view-drop-after";
            return className;
        }
    }

    private string FormatRelativeCommitAge(DateTimeOffset timestamp)
    {
        var delta = DateTimeOffset.UtcNow - timestamp;
        if (delta.TotalMinutes < 1) return owner.L("timeline.justNow");
        if (delta.TotalHours < 1) return FormatAge((int)delta.TotalMinutes, "timeline.minute", "timeline.minutes");
        if (delta.TotalDays < 1) return FormatAge((int)delta.TotalHours, "timeline.hour", "timeline.hours");
        if (delta.TotalDays < 30) return FormatAge((int)delta.TotalDays, "timeline.day", "timeline.days");
        return timestamp.ToLocalTime().ToString("d", CultureInfo.CurrentCulture);

        string FormatAge(int count, string singular, string plural) => count == 1 ? owner.L(singular) : owner.L(plural, count);
    }
}

public sealed partial class Workbench
{
    private readonly State<bool> timelineExpanded = new(false);
    private readonly State<bool> timelineLoading = new(false);
    private readonly State<IReadOnlyList<GitCommitSummary>> timelineCommits = new(Array.Empty<GitCommitSummary>());
    private readonly State<IReadOnlyList<UnifiedTimelineEntry>> timelineEntries = new(Array.Empty<UnifiedTimelineEntry>());
    private Dictionary<string, GitCommitSummary> timelineCommitsByHash = new(StringComparer.Ordinal);
    private long timelineLoadSequence;

    internal State<bool> TimelineExpandedState => timelineExpanded;
    internal State<bool> TimelineLoadingState => timelineLoading;
    internal State<IReadOnlyList<GitCommitSummary>> TimelineCommitsState => timelineCommits;
    internal State<IReadOnlyList<UnifiedTimelineEntry>> TimelineEntriesState => timelineEntries;

    public bool IsTimelineSectionExpanded => timelineExpanded.Peek();
    public IReadOnlyList<GitCommitSummary> ActiveTimelineCommits => timelineCommits.Peek();
    public IReadOnlyList<UnifiedTimelineEntry> ActiveTimelineEntries => timelineEntries.Peek();

    internal GitCommitSummary? TryGetTimelineCommitByHashOnUi(string? commitHash)
    {
        if (string.IsNullOrWhiteSpace(commitHash))
            return null;
        return timelineCommitsByHash.TryGetValue(commitHash, out var commit) ? commit : null;
    }

    internal Node BuildTimelineSectionOnUi(bool enableDrag = true) => new TimelineView(this, enableDrag) { Key = "timeline-view" };

    internal void ToggleTimelineExpandedOnUi()
    {
        bool next = !timelineExpanded.Peek();
        timelineExpanded.Value = next;
        if (next)
            NotifyTimelineRefreshNeededOnUi(current.Peek());
    }

    internal void TriggerRefreshTimelineFromUi()
    {
        if (!timelineExpanded.Peek())
            timelineExpanded.Value = true;
        NotifyTimelineRefreshNeededOnUi(current.Peek());
    }

    internal void NotifyTimelineRefreshNeededOnUi(EditorTab? activeTab)
    {
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive)
            return;

        if (activeTab is null || activeTab.Session.IsDisposed || string.IsNullOrWhiteSpace(activeTab.Document.Path))
        {
            Interlocked.Increment(ref timelineLoadSequence);
            timelineLoading.Value = false;
            timelineCommitsByHash = new Dictionary<string, GitCommitSummary>(StringComparer.Ordinal);
            timelineCommits.Value = Array.Empty<GitCommitSummary>();
            timelineEntries.Value = Array.Empty<UnifiedTimelineEntry>();
            return;
        }

        var seq = Interlocked.Increment(ref timelineLoadSequence);
        var capturedEpoch = WorkspaceEpoch;
        var filePath = Path.GetFullPath(activeTab.Document.Path);
        timelineLoading.Value = true;

        Tasks.Track(
            DiagnosticCategories.Window,
            "timeline.load_file_entries",
            LoadTimelineEntriesAsync(filePath, seq, capturedEpoch),
            capturedEpoch);
    }

    private async Task LoadTimelineEntriesAsync(string filePath, long seq, long capturedEpoch)
    {
        var ct = WindowScope.LifetimeToken;
        IReadOnlyList<GitCommitSummary> loadedCommits;
        IReadOnlyList<UnifiedTimelineEntry> mergedEntries;

        try
        {
            (loadedCommits, mergedEntries) = await LoadUnifiedTimelineDataForFileAsync(filePath, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            loadedCommits = Array.Empty<GitCommitSummary>();
            mergedEntries = Array.Empty<UnifiedTimelineEntry>();
        }

        var commitLookup = new Dictionary<string, GitCommitSummary>(loadedCommits.Count, StringComparer.Ordinal);
        for (int i = 0; i < loadedCommits.Count; i++)
        {
            var c = loadedCommits[i];
            var key = !string.IsNullOrWhiteSpace(c.Oid) ? c.Oid : c.ShortOid;
            if (!string.IsNullOrEmpty(key))
                commitLookup.TryAdd(key, c);
        }

        Post(() =>
        {
            if (Volatile.Read(ref timelineLoadSequence) != seq || WorkspaceEpoch != capturedEpoch)
                return;
            timelineLoading.Value = false;
            timelineCommitsByHash = commitLookup;
            timelineCommits.Value = loadedCommits;
            timelineEntries.Value = mergedEntries;
        });
    }
}

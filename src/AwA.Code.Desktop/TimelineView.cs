using System.Globalization;
using AwA.Arc;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Git;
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
internal sealed class TimelineView(Workbench owner) : Component
{
    private Workbench owner = owner;

    protected override bool CanAdoptProps(Component other) =>
        other is TimelineView tv && ReferenceEquals(owner, tv.owner);

    protected override void AdoptProps(Component other) =>
        owner = ((TimelineView)other).owner;

    protected override Node Build()
    {
        var activeTab = owner.ActiveTabState.Value;
        var isExpanded = owner.TimelineExpandedState.Value;
        var isLoading = owner.TimelineLoadingState.Value;
        var commits = owner.TimelineCommitsState.Value;
        var motionLevel = ArcThemeManager.MotionLevel;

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
            Class = "wb-button wb-folder wb-outline-toggle",
            Style = "flex:1;min-width:0;height:22px;padding-left:4px;gap:3px;font-size:11px;font-weight:600;",
            OnClick = _ => owner.ToggleTimelineExpandedOnUi(),
            Children =
            [
                chevron,
                new Text("时间线") { Class = "wb-truncate" },
            ],
        };
        headerToggleBtn.Attributes["type"] = "button";
        headerToggleBtn.Attributes["title"] = isExpanded ? "折叠时间线" : "展开时间线";
        headerToggleBtn.Attributes["aria-label"] = "时间线";
        headerToggleBtn.Attributes["aria-expanded"] = isExpanded ? "true" : "false";
        headerToggleBtn.Attributes["data-slot"] = "timeline-header";

        var refreshBtn = Workbench.ActionButton(
            "刷新时间线",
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

        var sectionChildren = new NodeList { header };
        if (isExpanded)
        {
            if (isLoading)
                sectionChildren.Add(WorkbenchMotion.BuildProgressBar("timeline-progress", active: true));

            var bodyRows = new NodeList();
            if (activeTab is null || activeTab.Session.IsDisposed)
            {
                var empty = new Text("暂无时间线记录") { Class = "wb-hint wb-timeline-empty" };
                empty.Attributes["data-slot"] = "timeline-empty";
                bodyRows.Add(empty);
            }
            else if (isLoading && commits.Count == 0)
            {
                var loading = new Div
                {
                    Class = "wb-qp-loading",
                    Style = "padding:6px 14px;font-size:12px;",
                    Children = [Workbench.Glyph(ArcIcons.LoaderCircle, 13), new Text("正在加载时间线…")],
                };
                loading.Attributes["data-slot"] = "timeline-loading";
                bodyRows.Add(loading);
            }
            else if (commits.Count == 0)
            {
                var empty = new Text("暂无时间线记录") { Class = "wb-hint wb-timeline-empty" };
                empty.Attributes["data-slot"] = "timeline-empty";
                bodyRows.Add(empty);
            }
            else
            {
                for (int i = 0; i < commits.Count; i++)
                {
                    var commit = commits[i];
                    var capturedCommit = commit;
                    var dotIcon = Workbench.Glyph(ArcIcons.Clock, 12);
                    dotIcon.Style = "width:12px;height:12px;flex-shrink:0;pointer-events:none;color:#8c8c8c;";

                    var row = new Button
                    {
                        Key = "tl:" + commit.Oid,
                        Class = "wb-button wb-timeline-item",
                        Style = "width:100%;text-align:left;",
                        OnClick = _ => owner.TriggerOpenTimelineCommitDiffFromUi(capturedCommit),
                        Children =
                        [
                            dotIcon,
                            new Text(commit.Subject) { Class = "wb-timeline-subject wb-truncate" },
                            new Text(FormatRelativeCommitAge(commit.AuthoredAt)) { Class = "wb-timeline-time" },
                        ],
                    };
                    row.Attributes["type"] = "button";
                    row.Attributes["data-slot"] = "timeline-item";
                    row.Attributes["data-commit-hash"] = commit.ShortOid;
                    row.Attributes["title"] = $"{commit.ShortOid} · {commit.AuthorName} · {commit.Subject}（点击查看提交差异）";
                    bodyRows.Add(row);
                }
            }

            var list = new Div
            {
                Class = "wb-timeline-list",
                Children = bodyRows,
            };
            list.Attributes["data-slot"] = "timeline-list";
            sectionChildren.Add(list);
        }

        var section = new Div
        {
            Class = "wb-outline-section wb-timeline-section",
            Children = sectionChildren,
        };
        section.Attributes["data-slot"] = "timeline-section";
        section.Attributes["data-expanded"] = isExpanded ? "true" : "false";
        return section;
    }

    private static string FormatRelativeCommitAge(DateTimeOffset timestamp)
    {
        var delta = DateTimeOffset.UtcNow - timestamp.ToUniversalTime();
        if (delta.TotalMinutes < 1) return "刚刚";
        if (delta.TotalHours < 1) return string.Create(CultureInfo.InvariantCulture, $"{(int)delta.TotalMinutes} 分钟前");
        if (delta.TotalDays < 1) return string.Create(CultureInfo.InvariantCulture, $"{(int)delta.TotalHours} 小时前");
        if (delta.TotalDays < 30) return string.Create(CultureInfo.InvariantCulture, $"{(int)delta.TotalDays} 天前");
        return timestamp.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }
}

public sealed partial class Workbench
{
    private readonly State<bool> timelineExpanded = new(false);
    private readonly State<bool> timelineLoading = new(false);
    private readonly State<IReadOnlyList<GitCommitSummary>> timelineCommits = new(Array.Empty<GitCommitSummary>());
    private long timelineLoadSequence;

    internal State<bool> TimelineExpandedState => timelineExpanded;
    internal State<bool> TimelineLoadingState => timelineLoading;
    internal State<IReadOnlyList<GitCommitSummary>> TimelineCommitsState => timelineCommits;

    public bool IsTimelineSectionExpanded => timelineExpanded.Peek();
    public IReadOnlyList<GitCommitSummary> ActiveTimelineCommits => timelineCommits.Peek();

    internal Node BuildTimelineSectionOnUi() => new TimelineView(this) { Key = "timeline-view" };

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
            timelineCommits.Value = Array.Empty<GitCommitSummary>();
            return;
        }

        var seq = Interlocked.Increment(ref timelineLoadSequence);
        var capturedEpoch = WorkspaceEpoch;
        var filePath = Path.GetFullPath(activeTab.Document.Path);
        timelineLoading.Value = true;

        Tasks.Track(
            DiagnosticCategories.Window,
            "timeline.load_file_commits",
            LoadTimelineCommitsAsync(filePath, seq, capturedEpoch),
            capturedEpoch);
    }

    private async Task LoadTimelineCommitsAsync(string filePath, long seq, long capturedEpoch)
    {
        var ct = WindowScope.LifetimeToken;
        IReadOnlyList<GitCommitSummary> loaded = Array.Empty<GitCommitSummary>();

        try
        {
            var service = GetGitService();
            if (service.IsGitAvailable)
            {
                var status = gitStatus.Peek();
                string? repoRoot = status.IsRepository && !string.IsNullOrWhiteSpace(status.RepositoryRoot)
                    ? status.RepositoryRoot
                    : await service.DiscoverRepositoryRootAsync(Path.GetDirectoryName(filePath) ?? filePath, ct).ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(repoRoot) &&
                    TryResolveRepoRelativePath(repoRoot, filePath, out var relPath, out _, out _))
                {
                    loaded = await service.GetFileCommitsAsync(repoRoot, relPath, maxCount: 15, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            loaded = Array.Empty<GitCommitSummary>();
        }

        Post(() =>
        {
            if (Volatile.Read(ref timelineLoadSequence) != seq || WorkspaceEpoch != capturedEpoch)
                return;
            timelineLoading.Value = false;
            timelineCommits.Value = loaded;
        });
    }
}

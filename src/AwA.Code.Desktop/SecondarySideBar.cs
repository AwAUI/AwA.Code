using System.Globalization;
using AwA.Arc;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// Built-in views hosted inside the VS Code-style right-hand Secondary Side Bar (辅助侧栏).
/// </summary>
public enum SecondarySideBarView
{
    Outline = 0,
    Timeline = 1,
    Problems = 2,
    Extensions = 3,
    Hierarchy = 4,
    Sessions = 5,
}

public sealed partial class Workbench
{
    internal const double DefaultSecondarySideBarWidthPx = 280.0;
    internal const double MinSecondarySideBarWidthPx = 170.0;
    internal const double MaxSecondarySideBarWidthPx = 560.0;

    private const long SecondarySideBarSashDoubleClickMs = 350;

    private readonly State<bool> secondarySideBarVisible = new(false);
    private readonly State<double> secondarySideBarWidth = new(DefaultSecondarySideBarWidthPx);
    private readonly State<SecondarySideBarView> secondarySideBarView = new(SecondarySideBarView.Outline);
    private readonly State<bool> secondarySideBarSashDragging = new(false);

    private bool isSecondarySideBarSashPointerActive;
    private long secondarySideBarSashPointerId;
    private double secondarySideBarSashStartX;
    private double secondarySideBarSashStartWidth;
    private long lastSecondarySideBarSashClickTicks;

    internal State<bool> SecondarySideBarVisibleState => secondarySideBarVisible;
    internal State<double> SecondarySideBarWidthState => secondarySideBarWidth;
    internal State<SecondarySideBarView> SecondarySideBarViewState => secondarySideBarView;
    internal State<bool> SecondarySideBarSashDraggingState => secondarySideBarSashDragging;

    /// <summary>Whether the right-hand Secondary Side Bar (辅助侧栏) is currently visible.</summary>
    public bool IsSecondarySideBarVisible => secondarySideBarVisible.Peek();

    /// <summary>Current width of the Secondary Side Bar in logical pixels (clamped to 170..560).</summary>
    public double SecondarySideBarWidth => secondarySideBarWidth.Peek();

    /// <summary>Active view currently displayed in the Secondary Side Bar.</summary>
    public SecondarySideBarView ActiveSecondarySideBarView => secondarySideBarView.Peek();

    /// <summary>Toggles visibility of the Secondary Side Bar.</summary>
    public void ToggleSecondarySideBarOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(ToggleSecondarySideBarOnUi);
            return;
        }

        SetSecondarySideBarVisibleOnUi(!secondarySideBarVisible.Peek());
    }

    /// <summary>Explicitly shows or hides the Secondary Side Bar.</summary>
    public void SetSecondarySideBarVisibleOnUi(bool visible)
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(() => SetSecondarySideBarVisibleOnUi(visible));
            return;
        }

        if (secondarySideBarVisible.Peek() != visible)
            secondarySideBarVisible.Value = visible;

        if (visible)
            EnsureActiveSecondarySideBarViewExpandedOnUi(secondarySideBarView.Peek());
    }

    /// <summary>Switches the active view displayed inside the Secondary Side Bar.</summary>
    public void SelectSecondarySideBarViewOnUi(SecondarySideBarView view)
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(() => SelectSecondarySideBarViewOnUi(view));
            return;
        }

        if (view == SecondarySideBarView.Sessions && !HasChatStageBProbe) return;

        if (secondarySideBarView.Peek() != view)
            secondarySideBarView.Value = view;

        EnsureActiveSecondarySideBarViewExpandedOnUi(view);
    }

    /// <summary>Sets the Secondary Side Bar width clamped strictly to [170, 560] logical pixels.</summary>
    public void SetSecondarySideBarWidthPxOnUi(double widthPx)
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(() => SetSecondarySideBarWidthPxOnUi(widthPx));
            return;
        }

        double clamped = Math.Clamp(Math.Round(widthPx), MinSecondarySideBarWidthPx, MaxSecondarySideBarWidthPx);
        if (Math.Abs(secondarySideBarWidth.Peek() - clamped) >= 0.5)
            secondarySideBarWidth.Value = clamped;
    }

    /// <summary>Resets the Secondary Side Bar width to its default (280px).</summary>
    public void ResetSecondarySideBarWidthPxOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(ResetSecondarySideBarWidthPxOnUi);
            return;
        }

        secondarySideBarWidth.Value = DefaultSecondarySideBarWidthPx;
    }

    /// <summary>
    /// Applies <c>workbench.secondarySideBar.defaultVisibility</c> from effective configuration (<c>hidden</c> or <c>visible</c>).
    /// </summary>
    public void InitializeSecondarySideBarFromConfigOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(InitializeSecondarySideBarFromConfigOnUi);
            return;
        }

        if (HasChatStageBProbe)
        {
            SelectSecondarySideBarViewOnUi(SecondarySideBarView.Sessions);
            SetSecondarySideBarVisibleOnUi(true);
            return;
        }

        var configured = ConfigurationSnapshot.Get<string>("workbench.secondarySideBar.defaultVisibility", fallback: "hidden");
        bool shouldShow = !string.IsNullOrWhiteSpace(configured) &&
                          configured.AsSpan().Trim().Equals("visible", StringComparison.OrdinalIgnoreCase);
        SetSecondarySideBarVisibleOnUi(shouldShow);
    }

    /// <summary>
    /// Builds the Secondary Side Bar container (left-edge resize sash + aside view host) when visible,
    /// or returns <see langword="null"/> when hidden.
    /// </summary>
    public Node? BuildSecondarySideBarOnUi()
    {
        if (!secondarySideBarVisible.Value)
            return null;

        double width = Math.Clamp(secondarySideBarWidth.Value, MinSecondarySideBarWidthPx, MaxSecondarySideBarWidthPx);
        var activeView = secondarySideBarView.Value;
        bool dragging = secondarySideBarSashDragging.Value;
        var problemCountsSnapshot = problemCounts.Value;
        var extensionViews = CollectSecondarySideBarExtensionViewsOnUi();
        bool showExtensionsTab = extensionViews.Count > 0 || activeView == SecondarySideBarView.Extensions;
        bool showHierarchyTab = HierarchyOpenState.Value || ActiveHierarchyRoot is not null || activeView == SecondarySideBarView.Hierarchy;

        // CRITICAL: NEVER set role="separator" on the Secondary Side Bar sash so editor split sash queries remain unique.
        var sash = new Div
        {
            Key = "secondary-sidebar-sash",
            Class = dragging ? "wb-sash wb-secondary-sash wb-secondary-sash-active" : "wb-sash wb-secondary-sash",
            Style = "width:4px;flex-shrink:0;cursor:col-resize;",
            OnPointerDown = OnSecondarySideBarSashPointerDown,
            OnPointerMove = OnSecondarySideBarSashPointerMove,
            OnPointerUp = OnSecondarySideBarSashPointerUp,
            OnPointerCancel = OnSecondarySideBarSashPointerCancel,
        };
        sash.Attributes["data-slot"] = "secondary-sidebar-sash";
        sash.Attributes["aria-orientation"] = "vertical";
    sash.Attributes["aria-label"] = L("secondary.resizeAria");
    sash.Attributes["title"] = L("secondary.resizeTitle");

        NodeList tabs = [with(capacity: 6)];
        if (HasChatStageBProbe)
            tabs.Add(BuildSecondarySideBarTabOnUi(SecondarySideBarView.Sessions, "sessions", "Sessions", activeView == SecondarySideBarView.Sessions, badgeCount: 0));
        tabs.Add(BuildSecondarySideBarTabOnUi(
            SecondarySideBarView.Outline,
            "outline",
                L("secondary.outline"),
            activeView == SecondarySideBarView.Outline,
            badgeCount: 0));
        tabs.Add(BuildSecondarySideBarTabOnUi(
            SecondarySideBarView.Timeline,
            "timeline",
                L("secondary.timeline"),
            activeView == SecondarySideBarView.Timeline,
            badgeCount: 0));
        tabs.Add(BuildSecondarySideBarTabOnUi(
            SecondarySideBarView.Problems,
            "problems",
                L("secondary.problems"),
            activeView == SecondarySideBarView.Problems,
            badgeCount: problemCountsSnapshot.Total));
        if (showHierarchyTab)
        {
            tabs.Add(BuildSecondarySideBarTabOnUi(
                SecondarySideBarView.Hierarchy,
                "hierarchy",
                L("secondary.hierarchy"),
                activeView == SecondarySideBarView.Hierarchy,
                badgeCount: 0));
        }
        if (showExtensionsTab)
        {
            tabs.Add(BuildSecondarySideBarTabOnUi(
                SecondarySideBarView.Extensions,
                "extensions",
                L("secondary.extensions"),
                activeView == SecondarySideBarView.Extensions,
                badgeCount: extensionViews.Count));
        }

        var tabStrip = new Div
        {
            Class = "wb-secondary-tabs",
            Style = "display:flex;flex-direction:row;align-items:center;gap:2px;min-width:0;flex:1;overflow:hidden;",
            Children = tabs,
        };
        tabStrip.Attributes["role"] = "tablist";
        tabStrip.Attributes["aria-label"] = L("secondary.tabAria");

        var closeBtn = ActionButton(
                L("secondary.close"),
            "wb-tool wb-secondary-close",
            () => SetSecondarySideBarVisibleOnUi(false),
            Glyph(ArcIcons.X, 14));
        closeBtn.Style = "width:22px;height:22px;flex-shrink:0;";
        closeBtn.Attributes["data-slot"] = "secondary-sidebar-close";

        var header = new Div
        {
            Class = "wb-section wb-secondary-sidebar-header",
            Style = "display:flex;flex-direction:row;align-items:center;height:35px;padding:0 6px 0 8px;gap:4px;flex-shrink:0;border-bottom:1px solid var(--wb-border);",
            Children = [with(capacity: 2), tabStrip, closeBtn],
        };
        header.Attributes["data-slot"] = "secondary-sidebar-header";

        Node bodyContent = BuildSecondarySideBarViewContentOnUi(activeView, extensionViews);
        var body = new Div
        {
            Class = "wb-secondary-sidebar-body",
            Style = "display:flex;flex-direction:column;flex:1;min-height:0;min-width:0;overflow:auto;",
            Children = [with(capacity: 1), bodyContent],
        };
        body.Attributes["data-slot"] = "secondary-sidebar-body";

        var aside = new Div
        {
            Key = "secondary-sidebar",
            Class = "wb-secondary-sidebar",
            Style = string.Create(
                CultureInfo.InvariantCulture,
                $"width:{width:0}px;display:flex;flex-direction:column;flex-shrink:0;min-height:0;overflow:hidden;border-left:1px solid var(--wb-border);"),
            Children = [with(capacity: 2), header, body],
        };
        aside.Attributes["data-slot"] = "secondary-sidebar";
        aside.Attributes["data-active-view"] = SecondarySideBarViewKey(activeView);
        aside.Attributes["data-width"] = width.ToString("0", CultureInfo.InvariantCulture);
        aside.Attributes["aria-label"] = L("secondary.aria");

        var host = new Div
        {
            Key = "secondary-sidebar-host",
            Class = "wb-secondary-sidebar-host",
            Style = "display:flex;flex-direction:row;flex-shrink:0;min-height:0;align-items:stretch;",
            Children = [with(capacity: 2), sash, aside],
        };
        host.Attributes["data-slot"] = "secondary-sidebar-host";
        return host;
    }

    private Node BuildSecondarySideBarTabOnUi(
        SecondarySideBarView view,
        string viewKey,
        string label,
        bool isActive,
        int badgeCount)
    {
        NodeList children = [with(capacity: badgeCount > 0 ? 2 : 1), new Text(label) { Class = "wb-truncate" }];
        if (badgeCount > 0)
        {
            var badgeText = badgeCount > 99 ? "99+" : badgeCount.ToString(CultureInfo.InvariantCulture);
            var badge = new Div
            {
                Class = "wb-secondary-tab-badge",
                Style = "font-size:10px;line-height:14px;padding:0 4px;border-radius:8px;background:rgba(128,128,128,0.22);flex-shrink:0;",
                Children = [with(capacity: 1), new Text(badgeText)],
            };
            badge.Attributes["data-slot"] = "secondary-sidebar-tab-badge";
            children.Add(badge);
        }

        var capturedView = view;
        var btn = new Button
        {
            Key = "sec-tab:" + viewKey,
            Class = isActive
                ? "wb-button wb-secondary-tab wb-secondary-tab-active"
                : "wb-button wb-secondary-tab",
            OnClick = _ => SelectSecondarySideBarViewOnUi(capturedView),
            Children = children,
        };
        btn.Attributes["type"] = "button";
        btn.Attributes["role"] = "tab";
        btn.Attributes["title"] = label;
        btn.Attributes["aria-label"] = label;
        btn.Attributes["aria-selected"] = isActive ? "true" : "false";
        btn.Attributes["data-slot"] = "secondary-sidebar-tab";
        btn.Attributes["data-view"] = viewKey;
        btn.Attributes["data-active"] = isActive ? "true" : "false";
        return btn;
    }

    private Node BuildSecondarySideBarViewContentOnUi(
        SecondarySideBarView activeView,
        IReadOnlyList<ResolvedExtensionViewDescriptor> extensionViews)
    {
        switch (activeView)
        {
            case SecondarySideBarView.Sessions when HasChatStageBProbe:
                return BuildChatStageBOnUi();
            case SecondarySideBarView.Outline:
            {
                var wrap = new Div
                {
                    Key = "secondary-content-outline",
                    Class = "wb-secondary-view wb-secondary-view-outline",
                    Style = "display:flex;flex-direction:column;flex:1;min-height:0;min-width:0;",
                    Children = [with(capacity: 1), BuildOutlineSectionOnUi(enableDrag: false)],
                };
                wrap.Attributes["data-slot"] = "secondary-sidebar-outline";
                return wrap;
            }
            case SecondarySideBarView.Timeline:
            {
                var wrap = new Div
                {
                    Key = "secondary-content-timeline",
                    Class = "wb-secondary-view wb-secondary-view-timeline",
                    Style = "display:flex;flex-direction:column;flex:1;min-height:0;min-width:0;",
                    Children = [with(capacity: 1), BuildTimelineSectionOnUi(enableDrag: false)],
                };
                wrap.Attributes["data-slot"] = "secondary-sidebar-timeline";
                return wrap;
            }
            case SecondarySideBarView.Problems:
            {
                var wrap = new Div
                {
                    Key = "secondary-content-problems",
                    Class = "wb-secondary-view wb-secondary-view-problems",
                    Style = "display:flex;flex-direction:column;flex:1;min-height:0;min-width:0;",
                    Children = [with(capacity: 1), new ProblemsPanel(this) { Key = "secondary-problems-panel" }],
                };
                wrap.Attributes["data-slot"] = "secondary-sidebar-problems";
                return wrap;
            }
            case SecondarySideBarView.Hierarchy:
            {
                var wrap = new Div
                {
                    Key = "secondary-content-hierarchy",
                    Class = "wb-secondary-view wb-secondary-view-hierarchy",
                    Style = "display:flex;flex-direction:column;flex:1;min-height:0;min-width:0;",
                    Children = [with(capacity: 1), BuildHierarchyViewOnUi()],
                };
                wrap.Attributes["data-slot"] = "secondary-sidebar-hierarchy";
                return wrap;
            }
            case SecondarySideBarView.Extensions:
            {
                NodeList extNodes = [with(capacity: Math.Max(1, extensionViews.Count))];
                if (extensionViews.Count == 0)
                {
            var empty = new Text(L("secondary.noExtensionViews"))
                    {
                        Class = "wb-hint",
                        Style = "padding:10px 12px;font-size:12px;",
                    };
                    empty.Attributes["data-slot"] = "secondary-sidebar-extensions-empty";
                    extNodes.Add(empty);
                }
                else
                {
                    for (int i = 0; i < extensionViews.Count; i++)
                    {
                        var desc = extensionViews[i];
                        extNodes.Add(new ExplorerExtensionViewAccordion(this, desc, defaultExpanded: true)
                        {
                            Key = "secondary-ext-view:" + desc.ViewId,
                        });
                    }
                }

                var wrap = new Div
                {
                    Key = "secondary-content-extensions",
                    Class = "wb-secondary-view wb-secondary-view-extensions",
                    Style = "display:flex;flex-direction:column;flex:1;min-height:0;min-width:0;",
                    Children = extNodes,
                };
                wrap.Attributes["data-slot"] = "secondary-sidebar-extensions";
                return wrap;
            }
            default:
                return new Div();
        }
    }

    private IReadOnlyList<ResolvedExtensionViewDescriptor> CollectSecondarySideBarExtensionViewsOnUi()
    {
        var explorerViews = GetContributedExplorerViewsOnUi();
        var secondary = GetContributedContainersOnUi("secondarySidebar");
        IReadOnlyList<AwA.Code.Core.Extensions.ExtensionViewContainerContribution> containers =
            [.. secondary, .. GetContributedActivityBarContainersOnUi()];
        if (containers.Count == 0)
            return explorerViews;

        List<ResolvedExtensionViewDescriptor> merged = [with(capacity: explorerViews.Count + containers.Count)];
        HashSet<string> seen = [with(StringComparer.Ordinal)];

        for (int i = 0; i < explorerViews.Count; i++)
        {
            if (seen.Add(explorerViews[i].ViewId))
                merged.Add(explorerViews[i]);
        }

        for (int c = 0; c < containers.Count; c++)
        {
            var containerViews = GetContributedViewsForContainerOnUi(containers[c].Id);
            for (int v = 0; v < containerViews.Count; v++)
            {
                if ((c < secondary.Count || containerViews[v].Kind != AwA.Code.Core.Extensions.ExtensionViewKind.Webview) && seen.Add(containerViews[v].ViewId))
                    merged.Add(containerViews[v]);
            }
        }

        return merged;
    }

    private void EnsureActiveSecondarySideBarViewExpandedOnUi(SecondarySideBarView view)
    {
        if (view == SecondarySideBarView.Sessions && HasChatStageBProbe)
            LoadChatStageBOnShowOnUi();
        else if (view == SecondarySideBarView.Outline && !IsOutlineSectionExpanded)
        {
            SetOutlineSectionExpanded(true);
        }
        else if (view == SecondarySideBarView.Timeline && !IsTimelineSectionExpanded)
        {
            ToggleTimelineExpandedOnUi();
        }
    }

    private static string SecondarySideBarViewKey(SecondarySideBarView view) => view switch
    {
        SecondarySideBarView.Outline => "outline",
        SecondarySideBarView.Timeline => "timeline",
        SecondarySideBarView.Problems => "problems",
        SecondarySideBarView.Hierarchy => "hierarchy",
        SecondarySideBarView.Extensions => "extensions",
        SecondarySideBarView.Sessions => "sessions",
        _ => "outline",
    };

    private void OnSecondarySideBarSashPointerDown(PointerEvent e)
    {
        if (e.Button != PointerButtons.Left)
            return;

        e.StopPropagation();
        long now = Environment.TickCount64;
        if (now - lastSecondarySideBarSashClickTicks <= SecondarySideBarSashDoubleClickMs)
        {
            lastSecondarySideBarSashClickTicks = 0;
            isSecondarySideBarSashPointerActive = false;
            secondarySideBarSashDragging.Value = false;
            ResetSecondarySideBarWidthPxOnUi();
            return;
        }
        lastSecondarySideBarSashClickTicks = now;

        isSecondarySideBarSashPointerActive = true;
        secondarySideBarSashPointerId = e.PointerId;
        secondarySideBarSashStartX = e.Position.X;
        secondarySideBarSashStartWidth = secondarySideBarWidth.Peek();
        secondarySideBarSashDragging.Value = true;
        e.CurrentTarget?.SetPointerCapture(e.PointerId);
    }

    private void OnSecondarySideBarSashPointerMove(PointerEvent e)
    {
        if (!isSecondarySideBarSashPointerActive || e.PointerId != secondarySideBarSashPointerId)
            return;

        // Left-edge sash: dragging left (negative deltaX) widens, dragging right (positive deltaX) narrows.
        double deltaX = e.Position.X - secondarySideBarSashStartX;
        SetSecondarySideBarWidthPxOnUi(secondarySideBarSashStartWidth - deltaX);
    }

    private void OnSecondarySideBarSashPointerUp(PointerEvent e)
    {
        if (!isSecondarySideBarSashPointerActive || e.PointerId != secondarySideBarSashPointerId)
            return;

        isSecondarySideBarSashPointerActive = false;
        secondarySideBarSashDragging.Value = false;
        e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
    }

    private void OnSecondarySideBarSashPointerCancel(PointerEvent e)
    {
        if (!isSecondarySideBarSashPointerActive || e.PointerId != secondarySideBarSashPointerId)
            return;

        isSecondarySideBarSashPointerActive = false;
        secondarySideBarSashDragging.Value = false;
        e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
    }
}

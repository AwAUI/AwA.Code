using System.Globalization;
using System.Text;
using AwA.Arc;
using AwA.Code.Core;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.Foundation;
using AwAUI;
using AwAUI.Svg;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Side = AwAUI.Controls.Primitives.Side;
using Svg = AwAUI.UI.Svg;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// Maps VS Code ThemeIcon / codicon IDs (<c>$(tools)</c>, <c>$(beaker)</c>, <c>folder-library</c>, etc.)
/// to crisp reflection-free SVG icons and renders inline codicon + text strips cleanly without showing literal <c>$(...)</c> markup.
/// </summary>
internal static class ExtensionIconResolver
{
    /// <summary>VS Code Testing beaker icon used by the Activity Bar Testing container and <c>beaker</c> ThemeIcon/codicon.</summary>
    internal static readonly SvgDocument BeakerIcon = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M9 3h6"/><path d="M10 3v5.2a2 2 0 0 1-.4 1.2L4.8 16.5A2.5 2.5 0 0 0 6.8 20.5h10.4a2.5 2.5 0 0 0 2-4l-4.8-7.1a2 2 0 0 1-.4-1.2V3"/><path d="M7.5 15h9"/></svg>""");

    internal static (SvgDocument Icon, string? ColorHex) ResolveThemeIcon(string? rawIconId)
    {
        if (string.IsNullOrWhiteSpace(rawIconId))
            return (ArcIcons.Circle, "#9d9d9d");

        var id = NormalizeIconId(rawIconId);
        return id switch
        {
            "project" or "symbol-namespace" or "symbol-module" or "window" or "vm" => (ArcIcons.Box, "#75beff"),
            "folder" or "folder-opened" or "root-folder" or "root-folder-opened" => (ArcIcons.Folder, "#dcb67a"),
            "folder-library" or "library" or "book" or "references" => (ArcIcons.BookOpen, "#75beff"),
            "package" or "archive" or "nuget" => (ArcIcons.Package, "#c586c0"),
            "symbol-interface" => (ArcIcons.CircleDot, "#75beff"),
            "symbol-class" or "symbol-struct" => (ArcIcons.Box, "#ee9d28"),
            "symbol-enum" or "symbol-enum-member" => (ArcIcons.List, "#ee9d28"),
            "symbol-method" or "symbol-function" or "symbol-constructor" => (ArcIcons.Zap, "#b180d7"),
            "symbol-property" or "symbol-field" or "symbol-variable" => (ArcIcons.SlidersHorizontal, "#75beff"),
            "symbol-event" => (ArcIcons.Sparkles, "#ee9d28"),
            "symbol-constant" or "symbol-key" => (ArcIcons.Key, "#4fc1ff"),
            "beaker" or "flask" or "test" or "testing" or "testing-unset-icon" or "testing-queued-icon" => (BeakerIcon, "#4ec9b0"),
            "pass" or "pass-filled" or "check" or "check-all" or "testing-passed-icon" => (ArcIcons.CircleCheck, "#73c991"),
            "error" or "testing-failed-icon" or "testing-error-icon" or "close" or "circle-large-filled" => (ArcIcons.CircleX, "#f14c4c"),
            "warning" or "alert" => (ArcIcons.TriangleAlert, "#cca700"),
            "circle-slash" or "testing-skipped-icon" or "dash" => (ArcIcons.Ban, "#8c8c8c"),
            "loading" or "sync" or "refresh" => (ArcIcons.RefreshCw, "#75beff"),
            "gear" or "settings-gear" or "tools" or "wrench" => (ArcIcons.Wrench, "#c5c5c5"),
            "pulse" or "heart" or "activity" => (ArcIcons.Activity, "#73c991"),
            "file-code" or "code" or "file-binary" => (ArcIcons.FileCode, "#519aba"),
            "file" or "file-text" or "markdown" or "json" => (ArcIcons.FileText, "#cccccc"),
            "extensions" or "layers" or "symbol-misc" => (ArcIcons.Layers, "#75beff"),
            "debug-alt" or "debug" or "bug" => (ArcIcons.Bug, "#f18c65"),
            "play" or "run" or "run-all" or "rocket" => (ArcIcons.Play, "#73c991"),
            "info" or "lightbulb" => (ArcIcons.Info, "#3794ff"),
            "shield" or "verified" => (ArcIcons.ShieldCheck, "#73c991"),
            "terminal" => (ArcIcons.Terminal, "#cccccc"),
            "link" or "go-to-file" => (ArcIcons.Link, "#75beff"),
            "globe" or "cloud" => (ArcIcons.Globe, "#75beff"),
            "search" => (ArcIcons.Search, "#cccccc"),
            "checklist" or "list-tree" => (ArcIcons.ListChecks, "#75beff"),
            "database" => (ArcIcons.Database, "#dcb67a"),
            "clock" or "history" => (ArcIcons.Clock, "#9d9d9d"),
            _ => (ArcIcons.Circle, "#9d9d9d"),
        };
    }

    internal static Node BuildActivityContainerIcon(ExtensionViewContainerContribution container, string? entryDirectory, bool isLight)
    {
        const int size = 22;
        var icon = (isLight ? container.IconLight : container.IconDark) ?? container.IconPath;
        if (!string.IsNullOrEmpty(icon))
        {
            if (icon.StartsWith("$(", StringComparison.Ordinal) && icon.EndsWith(')'))
                return BuildThemeIconGlyph(icon, size, inheritColor: true);

            if (entryDirectory is not null && ExtensionVisualAssets.GetPackageIcon(entryDirectory, icon) is { } asset)
            {
                if (asset.SvgDoc is { } svg)
                    return Workbench.Glyph(svg, size);
                return ExtensionVisualAssets.BuildIconNode(asset, size);
            }
        }
        return Workbench.Glyph(ResolveActivityContainerIcon(container), size);
    }

    private static SvgDocument ResolveActivityContainerIcon(ExtensionViewContainerContribution container)
    {
        var id = container.Id ?? string.Empty;
        var title = container.Title ?? string.Empty;
        if (id.Contains("test", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("beaker", StringComparison.OrdinalIgnoreCase) ||
            title.Contains("测试", StringComparison.OrdinalIgnoreCase) ||
            title.Contains("test", StringComparison.OrdinalIgnoreCase))
        {
            return BeakerIcon;
        }

        if (id.Contains("debug", StringComparison.OrdinalIgnoreCase))
            return ArcIcons.Bug;

        if (id.Contains("database", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("sql", StringComparison.OrdinalIgnoreCase))
            return ArcIcons.Database;

        return ArcIcons.Layers;
    }

    internal static Node BuildThemeIconGlyph(string? iconId, int size = 14, bool inheritColor = false)
    {
        var (doc, color) = ResolveThemeIcon(iconId);
        var style = inheritColor || string.IsNullOrEmpty(color)
            ? $"width:{size}px;height:{size}px;flex-shrink:0;pointer-events:none;"
            : $"width:{size}px;height:{size}px;flex-shrink:0;pointer-events:none;color:{color};";
        var svg = new Svg(doc) { Style = style };
        if (!string.IsNullOrWhiteSpace(iconId))
            svg.Attributes["data-codicon"] = NormalizeIconId(iconId);
        return svg;
    }

    /// <summary>
    /// Parses VS Code codicon markup such as <c>$(tools) Debug Any CPU</c> or <c>$(sync~spin) Restoring...</c>
    /// into inline SVG icons and plain text nodes without leaking raw <c>$(...)</c> syntax.
    /// </summary>
    internal static NodeList BuildCodiconTextNodes(string? rawText, int iconSize = 12, bool inheritIconColor = false)
    {
        var nodes = new NodeList();
        if (string.IsNullOrEmpty(rawText))
            return nodes;

        var text = rawText;
        var sb = new StringBuilder(text.Length);
        int i = 0;

        while (i < text.Length)
        {
            if (text[i] == '\\' && i + 2 < text.Length && text[i + 1] == '$' && text[i + 2] == '(')
            {
                sb.Append("$(");
                i += 3;
                continue;
            }

            if (text[i] == '$' && i + 1 < text.Length && text[i + 1] == '(')
            {
                int close = text.IndexOf(')', i + 2);
                if (close > i + 2)
                {
                    var token = text.Substring(i + 2, close - (i + 2));
                    if (IsValidCodiconToken(token))
                    {
                        FlushText(nodes, sb);
                        nodes.Add(BuildThemeIconGlyph(token, iconSize, inheritColor: inheritIconColor));
                        i = close + 1;
                        // Consume one single separating space immediately after an icon if flex gap already spaces it.
                        if (i < text.Length && text[i] == ' ' && (nodes.Count > 0))
                        {
                            // Keep a clean visual separation via CSS gap instead of double space.
                            i++;
                        }
                        continue;
                    }
                }
            }

            sb.Append(text[i]);
            i++;
        }

        FlushText(nodes, sb);
        return nodes;

        static void FlushText(NodeList target, StringBuilder buffer)
        {
            if (buffer.Length == 0)
                return;
            var s = buffer.ToString();
            buffer.Clear();
            if (s.Length > 0)
                target.Add(new Text(s) { Class = "wb-truncate" });
        }
    }

    /// <summary>Strips VS Code <c>$(icon)</c> tokens for accessible labels and plain text comparisons.</summary>
    internal static string StripCodicons(string? rawText)
    {
        if (string.IsNullOrEmpty(rawText))
            return string.Empty;

        var sb = new StringBuilder(rawText.Length);
        int i = 0;
        while (i < rawText.Length)
        {
            if (rawText[i] == '$' && i + 1 < rawText.Length && rawText[i + 1] == '(')
            {
                int close = rawText.IndexOf(')', i + 2);
                if (close > i + 2 && IsValidCodiconToken(rawText.Substring(i + 2, close - (i + 2))))
                {
                    i = close + 1;
                    continue;
                }
            }
            sb.Append(rawText[i]);
            i++;
        }
        return sb.ToString().Trim();
    }

    internal static string NormalizeIconId(string rawIconId)
    {
        var trimmed = rawIconId.Trim();
        if (trimmed.StartsWith("$(", StringComparison.Ordinal) && trimmed.EndsWith(')') && trimmed.Length > 3)
            trimmed = trimmed[2..^1].Trim();
        int tilde = trimmed.IndexOf('~');
        if (tilde > 0)
            trimmed = trimmed[..tilde];
        return trimmed.ToLowerInvariant();
    }

    private static bool IsValidCodiconToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 64)
            return false;
        for (int i = 0; i < token.Length; i++)
        {
            char c = token[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '~'))
                return false;
        }
        return true;
    }
}

/// <summary>
/// Generic VS Code <c>TreeView</c> UI component backed by <see cref="ExtensionRuntime.GetTreeViewChildrenAsync"/>.
/// Reactively refreshes on <see cref="ExtensionRuntime.TreeViewVersions"/> bumps, lazily loads child nodes on expand,
/// auto-expands <c>CollapsibleState == 2</c> nodes, renders crisp 22px Dark Modern rows with mapped ThemeIcons,
/// and invokes row commands (including built-in <c>vscode.open</c>).
/// </summary>
internal sealed class ExtensionTreeView(Workbench owner, string treeViewId) : Component
{
    private const string RootKey = "";
    private const int MaxAutoExpandDepth = 3;

    private Workbench owner = owner;
    private string treeViewId = treeViewId;

    private readonly State<Dictionary<string, IReadOnlyList<ExtensionTreeItem>>> childrenByParent =
        new(new Dictionary<string, IReadOnlyList<ExtensionTreeItem>>(StringComparer.Ordinal));
    private readonly State<HashSet<string>> expandedHandles =
        new(new HashSet<string>(StringComparer.Ordinal));
    private readonly State<HashSet<string>> userCollapsedHandles =
        new(new HashSet<string>(StringComparer.Ordinal));
    private readonly State<HashSet<string>> loadingParents =
        new(new HashSet<string>(StringComparer.Ordinal));
    private readonly State<string?> loadError = new((string?)null);
    private readonly State<bool> hasLoadedRoot = new(false);

    private CancellationTokenSource? activeFetchCts;
    private long fetchSequence;
    private bool unmounted;

    protected override bool CanAdoptProps(Component other) =>
        other is ExtensionTreeView tv &&
        ReferenceEquals(owner, tv.owner) &&
        string.Equals(treeViewId, tv.treeViewId, StringComparison.Ordinal);

    protected override void AdoptProps(Component other)
    {
        var next = (ExtensionTreeView)other;
        owner = next.owner;
        treeViewId = next.treeViewId;
    }

    protected override void OnUnmount()
    {
        unmounted = true;
        CancelActiveFetch();
    }

    private void CancelActiveFetch()
    {
        var previous = Interlocked.Exchange(ref activeFetchCts, null);
        if (previous is null)
            return;
        try { previous.Cancel(); } catch { }
        try { previous.Dispose(); } catch { }
    }

    private void StartRefreshRootAndExpandedOnUi()
    {
        if (unmounted || owner.IsTeardownStarted)
            return;

        CancelActiveFetch();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(owner.WindowScope.LifetimeToken);
        activeFetchCts = cts;
        var seq = Interlocked.Increment(ref fetchSequence);
        var currentExpanded = new HashSet<string>(expandedHandles.Peek(), StringComparer.Ordinal);

        MarkParentLoadingOnUi(RootKey, loading: true);
        loadError.Value = null;

        owner.Tasks.Run(
            DiagnosticCategories.ExtensionHost,
            "treeview.refresh",
            async _ =>
            {
                try
                {
                    var fetched = new Dictionary<string, IReadOnlyList<ExtensionTreeItem>>(StringComparer.Ordinal);
                    var autoExpand = new HashSet<string>(StringComparer.Ordinal);

                    var roots = await owner.GetExtensionTreeViewChildrenAsync(treeViewId, parentHandle: null, cts.Token)
                        .ConfigureAwait(false);
                    if (cts.IsCancellationRequested || unmounted || Volatile.Read(ref fetchSequence) != seq)
                        return;

                    fetched[RootKey] = roots;
                    await PopulateExpandedDescendantsAsync(
                        roots,
                        depth: 0,
                        currentExpanded,
                        fetched,
                        autoExpand,
                        cts.Token).ConfigureAwait(false);

                    if (cts.IsCancellationRequested || unmounted || Volatile.Read(ref fetchSequence) != seq)
                        return;

                    await owner.InvokeOnUiAsync(() =>
                    {
                        if (unmounted || cts.IsCancellationRequested || Volatile.Read(ref fetchSequence) != seq)
                            return false;

                        childrenByParent.Value = fetched;
                        hasLoadedRoot.Value = true;
                        loadError.Value = null;

                        if (autoExpand.Count > 0)
                        {
                            var mergedExpanded = new HashSet<string>(expandedHandles.Peek(), StringComparer.Ordinal);
                            var collapsedByUser = userCollapsedHandles.Peek();
                            bool changed = false;
                            foreach (var h in autoExpand)
                            {
                                if (!collapsedByUser.Contains(h) && mergedExpanded.Add(h))
                                    changed = true;
                            }
                            if (changed)
                                expandedHandles.Value = mergedExpanded;
                        }

                        MarkParentLoadingOnUi(RootKey, loading: false);
                        return true;
                    }, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    if (unmounted || cts.IsCancellationRequested || Volatile.Read(ref fetchSequence) != seq)
                        return;

                    owner.PostForEpoch(
                        owner.UiDispatcher.CurrentEpoch,
                        () =>
                        {
                            if (unmounted || Volatile.Read(ref fetchSequence) != seq)
                                return;
                            loadError.Value = ex.Message;
                            hasLoadedRoot.Value = true;
                            MarkParentLoadingOnUi(RootKey, loading: false);
                        },
                        DiagnosticCategories.ExtensionHost,
                        "treeview.refresh_error");
                }
            });
    }

    private async Task PopulateExpandedDescendantsAsync(
        IReadOnlyList<ExtensionTreeItem> items,
        int depth,
        HashSet<string> previouslyExpanded,
        Dictionary<string, IReadOnlyList<ExtensionTreeItem>> fetched,
        HashSet<string> autoExpand,
        CancellationToken ct)
    {
        if (depth >= MaxAutoExpandDepth || items.Count == 0)
            return;

        var collapsedByUser = userCollapsedHandles.Peek();
        for (int i = 0; i < items.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var item = items[i];
            if (item.CollapsibleState == 0 || string.IsNullOrEmpty(item.Handle))
                continue;

            bool shouldExpand = previouslyExpanded.Contains(item.Handle) ||
                (item.CollapsibleState == 2 && !collapsedByUser.Contains(item.Handle));
            if (!shouldExpand)
                continue;

            if (item.CollapsibleState == 2)
                autoExpand.Add(item.Handle);

            var children = await owner.GetExtensionTreeViewChildrenAsync(treeViewId, item.Handle, ct)
                .ConfigureAwait(false);
            fetched[item.Handle] = children;

            if (children.Count > 0)
            {
                await PopulateExpandedDescendantsAsync(
                    children,
                    depth + 1,
                    previouslyExpanded,
                    fetched,
                    autoExpand,
                    ct).ConfigureAwait(false);
            }
        }
    }

    private void ToggleNodeOnUi(ExtensionTreeItem item)
    {
        if (item.CollapsibleState == 0 || string.IsNullOrEmpty(item.Handle))
            return;

        var handle = item.Handle;
        var nextExpanded = new HashSet<string>(expandedHandles.Peek(), StringComparer.Ordinal);
        var nextCollapsed = new HashSet<string>(userCollapsedHandles.Peek(), StringComparer.Ordinal);

        if (nextExpanded.Remove(handle))
        {
            nextCollapsed.Add(handle);
            expandedHandles.Value = nextExpanded;
            userCollapsedHandles.Value = nextCollapsed;
            return;
        }

        nextExpanded.Add(handle);
        nextCollapsed.Remove(handle);
        expandedHandles.Value = nextExpanded;
        userCollapsedHandles.Value = nextCollapsed;

        if (!childrenByParent.Peek().ContainsKey(handle))
            FetchSingleParentOnUi(handle);
    }

    private void FetchSingleParentOnUi(string parentHandle)
    {
        if (unmounted || owner.IsTeardownStarted)
            return;

        var seq = Volatile.Read(ref fetchSequence);
        var ct = activeFetchCts?.Token ?? owner.WindowScope.LifetimeToken;
        MarkParentLoadingOnUi(parentHandle, loading: true);

        owner.Tasks.Run(
            DiagnosticCategories.ExtensionHost,
            "treeview.expand",
            async _ =>
            {
                try
                {
                    var children = await owner.GetExtensionTreeViewChildrenAsync(treeViewId, parentHandle, ct)
                        .ConfigureAwait(false);
                    if (unmounted || ct.IsCancellationRequested || Volatile.Read(ref fetchSequence) != seq)
                        return;

                    var extraFetched = new Dictionary<string, IReadOnlyList<ExtensionTreeItem>>(StringComparer.Ordinal)
                    {
                        [parentHandle] = children,
                    };
                    var autoExpand = new HashSet<string>(StringComparer.Ordinal);
                    await PopulateExpandedDescendantsAsync(
                        children,
                        depth: 1,
                        previouslyExpanded: new HashSet<string>(expandedHandles.Peek(), StringComparer.Ordinal),
                        extraFetched,
                        autoExpand,
                        ct).ConfigureAwait(false);

                    if (unmounted || ct.IsCancellationRequested || Volatile.Read(ref fetchSequence) != seq)
                        return;

                    await owner.InvokeOnUiAsync(() =>
                    {
                        if (unmounted || ct.IsCancellationRequested || Volatile.Read(ref fetchSequence) != seq)
                            return false;

                        var merged = new Dictionary<string, IReadOnlyList<ExtensionTreeItem>>(childrenByParent.Peek(), StringComparer.Ordinal);
                        foreach (var (k, v) in extraFetched)
                            merged[k] = v;
                        childrenByParent.Value = merged;

                        if (autoExpand.Count > 0)
                        {
                            var nextExp = new HashSet<string>(expandedHandles.Peek(), StringComparer.Ordinal);
                            var collapsed = userCollapsedHandles.Peek();
                            bool changed = false;
                            foreach (var h in autoExpand)
                            {
                                if (!collapsed.Contains(h) && nextExp.Add(h))
                                    changed = true;
                            }
                            if (changed)
                                expandedHandles.Value = nextExp;
                        }

                        MarkParentLoadingOnUi(parentHandle, loading: false);
                        return true;
                    }, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    if (unmounted || ct.IsCancellationRequested)
                        return;
                    owner.PostForEpoch(
                        owner.UiDispatcher.CurrentEpoch,
                        () =>
                        {
                            if (unmounted) return;
                            loadError.Value = ex.Message;
                            MarkParentLoadingOnUi(parentHandle, loading: false);
                        },
                        DiagnosticCategories.ExtensionHost,
                        "treeview.expand_error");
                }
            });
    }

    private void MarkParentLoadingOnUi(string parentKey, bool loading)
    {
        var current = loadingParents.Peek();
        bool already = current.Contains(parentKey);
        if (already == loading)
            return;

        var next = new HashSet<string>(current, StringComparer.Ordinal);
        if (loading) next.Add(parentKey);
        else next.Remove(parentKey);
        loadingParents.Value = next;
    }

    protected override Node Build()
    {
        var versions = owner.ExtensionTreeViewVersionsState.Value;
        long version = versions.TryGetValue(treeViewId, out var v) ? v : 0;
        var manualRefreshMap = owner.ExtensionTreeViewManualRefreshState.Value;
        long manualRefresh = manualRefreshMap.TryGetValue(treeViewId, out var r) ? r : 0;
        var registration = FindRegistration(owner.ExtensionRegisteredTreeViewsState.Value, treeViewId);
        var hostStatus = owner.ExtensionHostStatusState.Value;

        var map = childrenByParent.Value;
        var expanded = expandedHandles.Value;
        var loading = loadingParents.Value;
        var err = loadError.Value;
        var loadedRoot = hasLoadedRoot.Value;

        UseEffect(() =>
        {
            StartRefreshRootAndExpandedOnUi();
            return null;
        }, treeViewId, version, manualRefresh, hostStatus.Generation, hostStatus.IsRunning);

        var bodyChildren = new NodeList();

        if (!string.IsNullOrWhiteSpace(registration?.Message))
        {
            var msgNode = new Div
            {
                Class = "wb-ext-tree-message",
                Children = [new Text(registration!.Message!) { Class = "wb-truncate" }],
            };
            msgNode.Attributes["data-slot"] = "ext-tree-message";
            bodyChildren.Add(msgNode);
        }

        if (!string.IsNullOrWhiteSpace(err))
        {
            var errNode = new Div
            {
                Class = "wb-ext-tree-error",
                Children =
                [
                    Workbench.Glyph(ArcIcons.CircleAlert, 12),
                    new Text(err!) { Class = "wb-truncate" },
                ],
            };
            errNode.Attributes["data-slot"] = "ext-tree-error";
            bodyChildren.Add(errNode);
        }

        map.TryGetValue(RootKey, out var rootItems);
        bool rootLoading = loading.Contains(RootKey);

        if (rootLoading && (rootItems is null || rootItems.Count == 0))
        {
            var loadingNode = new Div
            {
                Class = "wb-ext-tree-loading",
                Children =
                [
                    Workbench.Glyph(ArcIcons.LoaderCircle, 12, spin: true),
                    new Text(owner.L("extensionHost.loadingView")),
                ],
            };
            loadingNode.Attributes["data-slot"] = "ext-tree-loading";
            bodyChildren.Add(loadingNode);
        }
        else if (rootItems is null || rootItems.Count == 0)
        {
            var hintText = !hostStatus.IsRunning
                ? owner.L("extensionHost.waiting")
                : loadedRoot ? owner.L("extensionHost.noItems") : owner.L("extensionHost.connecting");
            var emptyNode = new Text(hintText) { Class = "wb-hint wb-ext-tree-empty" };
            emptyNode.Attributes["data-slot"] = "ext-tree-empty";
            bodyChildren.Add(emptyNode);
        }
        else
        {
            var motionLevel = ArcThemeManager.MotionLevel;
            AppendItems(bodyChildren, rootItems, depth: 0, map, expanded, loading, motionLevel);
        }

        var container = new Div
        {
            Class = "wb-ext-tree",
            Children = bodyChildren,
        };
        container.Attributes["data-slot"] = "ext-tree-view";
        container.Attributes["data-tree-view-id"] = treeViewId;
        container.Attributes["data-tree-version"] = version.ToString(CultureInfo.InvariantCulture);
        return container;
    }

    private void AppendItems(
        NodeList rows,
        IReadOnlyList<ExtensionTreeItem> items,
        int depth,
        Dictionary<string, IReadOnlyList<ExtensionTreeItem>> map,
        HashSet<string> expanded,
        HashSet<string> loading,
        ArcMotionLevel motionLevel)
    {
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            bool collapsible = item.CollapsibleState != 0;
            bool isExpanded = collapsible && expanded.Contains(item.Handle);
            bool isLoadingChildren = collapsible && loading.Contains(item.Handle);

            var rowChildren = new NodeList();
            if (collapsible)
            {
                var chevron = new Svg(ArcIcons.ChevronRight)
                {
                    Style = WorkbenchMotion.ChevronStyle(isExpanded, 13, motionLevel),
                };
                var toggleBtn = new Button
                {
                    Class = "wb-button wb-outline-node-toggle wb-ext-tree-chevron",
                    OnClick = e =>
                    {
                        e.StopPropagation();
                        ToggleNodeOnUi(item);
                    },
                    Children = [chevron],
                };
                toggleBtn.Attributes["type"] = "button";
                toggleBtn.Attributes["aria-label"] = isExpanded
                    ? owner.L("extensionView.collapse", item.Label)
                    : owner.L("extensionView.expand", item.Label);
                toggleBtn.Attributes["aria-expanded"] = isExpanded ? "true" : "false";
                toggleBtn.Attributes["data-slot"] = "ext-tree-chevron";
                toggleBtn.Attributes["data-item-handle"] = item.Handle;
                rowChildren.Add(toggleBtn);
            }
            else
            {
                rowChildren.Add(new Div { Style = "width:16px;height:16px;flex-shrink:0;" });
            }

            if (!string.IsNullOrWhiteSpace(item.IconId))
            {
                rowChildren.Add(ExtensionIconResolver.BuildThemeIconGlyph(item.IconId, 14));
            }
            else if (!string.IsNullOrWhiteSpace(item.ResourceUri) && !collapsible)
            {
                rowChildren.Add(Workbench.FileIcon(ExtractFileName(item.ResourceUri!)));
            }

            rowChildren.Add(new Text(item.Label) { Class = "wb-ext-tree-label wb-truncate" });

            if (!string.IsNullOrWhiteSpace(item.Description))
            {
                rowChildren.Add(new Text(item.Description!) { Class = "wb-ext-tree-desc wb-truncate" });
            }

            var capturedItem = item;
            var row = new Button
            {
                Key = $"{treeViewId}:{item.Handle}",
                Class = "wb-button wb-file wb-ext-tree-row",
                Style = $"padding-left:{4 + 14 * depth}px;",
                OnClick = _ => OnItemClicked(capturedItem),
                Children = rowChildren,
            };
            row.Attributes["type"] = "button";
            row.Attributes["title"] = !string.IsNullOrWhiteSpace(item.Tooltip)
                ? item.Tooltip!
                : string.IsNullOrWhiteSpace(item.Description) ? item.Label : $"{item.Label} — {item.Description}";
            row.Attributes["aria-label"] = string.IsNullOrWhiteSpace(item.Description)
                ? item.Label
                : $"{item.Label} {item.Description}";
            row.Attributes["data-slot"] = "ext-tree-item";
            row.Attributes["data-tree-view-id"] = treeViewId;
            row.Attributes["data-item-handle"] = item.Handle;
            row.Attributes["data-depth"] = depth.ToString(CultureInfo.InvariantCulture);
            if (!string.IsNullOrEmpty(item.ContextValue))
                row.Attributes["data-context-value"] = item.ContextValue!;
            if (collapsible)
                row.Attributes["aria-expanded"] = isExpanded ? "true" : "false";
            rows.Add(row);

            if (!isExpanded)
                continue;

            if (map.TryGetValue(item.Handle, out var children) && children.Count > 0)
            {
                AppendItems(rows, children, depth + 1, map, expanded, loading, motionLevel);
            }
            else if (isLoadingChildren)
            {
                var childLoading = new Div
                {
                    Key = $"{treeViewId}:{item.Handle}:loading",
                    Class = "wb-ext-tree-loading",
                    Style = $"padding-left:{20 + 14 * (depth + 1)}px;",
                    Children =
                    [
                        Workbench.Glyph(ArcIcons.LoaderCircle, 11, spin: true),
                        new Text(owner.L("extensionHost.loadingShort")),
                    ],
                };
                rows.Add(childLoading);
            }
        }
    }

    private void OnItemClicked(ExtensionTreeItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.CommandId))
        {
            owner.TriggerExtensionCommandFromUi(item.CommandId!, item.CommandArgumentsJson);
            return;
        }

        if (item.CollapsibleState != 0)
        {
            ToggleNodeOnUi(item);
            return;
        }

        if (!string.IsNullOrWhiteSpace(item.ResourceUri))
        {
            owner.TriggerVsCodeOpenUriFromUi(item.ResourceUri!);
        }
    }

    private static ExtensionTreeViewRegistration? FindRegistration(
        IReadOnlyList<ExtensionTreeViewRegistration> list,
        string id)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i].TreeViewId, id, StringComparison.Ordinal))
                return list[i];
        }
        return null;
    }

    private static string ExtractFileName(string uriOrPath)
    {
        if (Uri.TryCreate(uriOrPath, UriKind.Absolute, out var uri) && uri.IsFile)
            return Path.GetFileName(uri.LocalPath);
        return Path.GetFileName(uriOrPath);
    }
}

/// <summary>
/// Descriptor combining manifest view contribution metadata with any live <see cref="ExtensionTreeViewRegistration"/>.
/// </summary>
internal sealed record ResolvedExtensionViewDescriptor(
    string ViewId,
    string Location,
    string Title,
    string? ExtensionId,
    ExtensionTreeViewRegistration? LiveRegistration,
    ExtensionViewKind Kind = ExtensionViewKind.Tree);

/// <summary>
/// Collapsible VS Code Explorer accordion section hosting an extension-contributed <see cref="ExtensionTreeView"/>
/// (for example <c>awacode.csharp.solutionExplorer</c> -> <c>C# 项目详细信息</c>) beneath <c>大纲</c> and <c>时间线</c>.
/// </summary>
internal sealed class ExplorerExtensionViewAccordion(
    Workbench owner,
    ResolvedExtensionViewDescriptor descriptor,
    bool defaultExpanded = false,
    bool enableDrag = false) : Component
{
    private Workbench owner = owner;
    private ResolvedExtensionViewDescriptor descriptor = descriptor;
    private bool defaultExpanded = defaultExpanded;
    private bool enableDrag = enableDrag;

    protected override bool CanAdoptProps(Component other) =>
        other is ExplorerExtensionViewAccordion a &&
        ReferenceEquals(owner, a.owner) &&
        string.Equals(descriptor.ViewId, a.descriptor.ViewId, StringComparison.Ordinal) &&
        enableDrag == a.enableDrag;

    protected override void AdoptProps(Component other)
    {
        var next = (ExplorerExtensionViewAccordion)other;
        owner = next.owner;
        descriptor = next.descriptor;
        defaultExpanded = next.defaultExpanded;
        enableDrag = next.enableDrag;
    }

    protected override Node Build()
    {
        bool isExpanded = owner.IsExtensionViewExpandedOnUi(descriptor.ViewId, defaultExpanded);
        var motionLevel = ArcThemeManager.MotionLevel;
        string sectionViewId = Workbench.ExplorerExtensionViewIdPrefix + descriptor.ViewId;
        bool isDragSource = enableDrag && owner.IsExplorerViewDragSourceOnUi(sectionViewId);
        bool dropBefore = enableDrag && owner.TryGetExplorerViewDropTargetOnUi(sectionViewId, out bool dropAfter) && !dropAfter;
        bool dropAfterTarget = enableDrag && owner.TryGetExplorerViewDropTargetOnUi(sectionViewId, out bool after) && after;

        var chevron = new Svg(ArcIcons.ChevronRight)
        {
            Style = WorkbenchMotion.ChevronStyle(isExpanded, 14, motionLevel),
        };

        var headerChildren = new NodeList
        {
            chevron,
            new Text(descriptor.Title) { Class = "wb-truncate" },
        };

        if (descriptor.LiveRegistration?.BadgeValue is { } badgeVal && badgeVal > 0)
        {
            var badge = new Div
            {
                Class = "wb-problem-count-badge",
                Children = [new Text(badgeVal.ToString(CultureInfo.InvariantCulture))],
            };
            badge.Attributes["data-slot"] = "ext-view-badge";
            headerChildren.Add(badge);
        }

        var toggleBtn = new Button
        {
            Class = "wb-button wb-folder wb-outline-toggle" +
                (enableDrag ? " wb-explorer-view-drag-handle" : string.Empty),
            Style = "flex:1;min-width:0;height:22px;padding-left:4px;gap:3px;font-size:11px;font-weight:600;",
            OnClick = _ =>
            {
                if (enableDrag)
                {
                    owner.HandleExplorerViewHeaderClickOnUi(
                        sectionViewId,
                        () => owner.ToggleExtensionViewExpandedOnUi(descriptor.ViewId, defaultExpanded));
                }
                else
                {
                    owner.ToggleExtensionViewExpandedOnUi(descriptor.ViewId, defaultExpanded);
                }
            },
            OnPointerDown = enableDrag ? e => owner.StartExplorerViewDragOnUi(sectionViewId, e) : null,
            OnPointerMove = enableDrag ? owner.MoveExplorerViewDragOnUi : null,
            OnPointerUp = enableDrag ? e => owner.EndExplorerViewDragOnUi(e, cancel: false) : null,
            OnPointerCancel = enableDrag ? e => owner.EndExplorerViewDragOnUi(e, cancel: true) : null,
            Children = headerChildren,
        };
        toggleBtn.Attributes["type"] = "button";
        toggleBtn.Attributes["title"] = isExpanded
            ? owner.L("extensionView.collapse", descriptor.Title)
            : owner.L("extensionView.expand", descriptor.Title);
        toggleBtn.Attributes["aria-label"] = descriptor.Title;
        toggleBtn.Attributes["aria-expanded"] = isExpanded ? "true" : "false";
        toggleBtn.Attributes["aria-grabbed"] = isDragSource ? "true" : "false";
        toggleBtn.Attributes["data-slot"] = "explorer-ext-view-header";
        toggleBtn.Attributes["data-view-id"] = descriptor.ViewId;
        if (enableDrag)
            toggleBtn.Attributes["data-explorer-view-drag-handle"] = "true";

        var refreshBtn = Workbench.ActionButton(
            owner.L("extensionView.refresh", descriptor.Title),
            "wb-tool",
            () => owner.TriggerRefreshExtensionTreeViewFromUi(descriptor.ViewId),
            Workbench.Glyph(ArcIcons.RefreshCw, 13));
        refreshBtn.Style = "width:20px;height:20px;";
        refreshBtn.Attributes["data-slot"] = "explorer-ext-view-refresh";
        refreshBtn.Attributes["data-view-id"] = descriptor.ViewId;

        var header = new Div
        {
            Class = "wb-outline-header wb-ext-view-header",
            Children =
            [
                toggleBtn,
                new Tooltip
                {
                    Key = "refresh:" + descriptor.ViewId,
                    Content = owner.L("extensionView.refresh", descriptor.Title),
                    Side = Side.Bottom,
                    Children = [refreshBtn],
                },
            ],
        };

        var sectionChildren = new NodeList { header };
        if (isExpanded)
        {
            var viewBody = new Div
            {
                Class = descriptor.Kind == ExtensionViewKind.Webview
                    ? "wb-ext-webview-body"
                    : "wb-outline-tree wb-ext-view-body",
                Children = [descriptor.Kind switch
                {
                    ExtensionViewKind.Webview => new Workbench.SidebarWebview(owner, descriptor) { Key = "webview:" + descriptor.ViewId },
                    ExtensionViewKind.Tree => new ExtensionTreeView(owner, descriptor.ViewId) { Key = "tree:" + descriptor.ViewId },
                    _ => new Text(owner.L("extensionHost.unsupportedView")),
                }],
            };
            sectionChildren.Add(viewBody);
        }

        if (Workbench.BuildExplorerViewDropOverlayOnUi(dropBefore, dropAfterTarget) is { } dropOverlay)
            sectionChildren.Add(dropOverlay);

        var section = new Div
        {
            Class = BuildSectionClass(),
            Children = sectionChildren,
        };
        section.Attributes["data-slot"] = "explorer-ext-view-section";
        section.Attributes["data-view-id"] = descriptor.ViewId;
        section.Attributes["data-explorer-view-id"] = sectionViewId;
        section.Attributes["data-drag-source"] = isDragSource ? "true" : "false";
        return section;

        string BuildSectionClass()
        {
            string className = isExpanded && descriptor.Kind == ExtensionViewKind.Webview
                ? "wb-outline-section wb-ext-view-section wb-ext-webview-expanded wb-explorer-view-section"
                : "wb-outline-section wb-ext-view-section wb-explorer-view-section";
            if (isDragSource)
                className += " wb-explorer-view-drag-source";
            if (dropBefore)
                className += " wb-explorer-view-drop-before";
            else if (dropAfterTarget)
                className += " wb-explorer-view-drop-after";
            return className;
        }
    }
}

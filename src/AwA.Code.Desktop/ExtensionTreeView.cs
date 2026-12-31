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
using Image = AwAUI.UI.Image;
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
            "open-preview" or "preview" or "eye" => (ArcIcons.BookOpen, "#75beff"),
            "split-horizontal" => (ArcIcons.Columns2, "#cccccc"),
            "extensions" or "layers" or "symbol-misc" => (ArcIcons.Layers, "#75beff"),
            "debug-alt" or "debug" or "bug" or "debug-start" => (ArcIcons.Bug, "#f18c65"),
            "play" or "run" or "run-all" or "run-above" or "rocket" => (ArcIcons.Play, "#73c991"),
            "add" or "plus" => (ArcIcons.Plus, "#cccccc"),
            "new-folder" => (ArcIcons.Folder, "#cccccc"),
            "discard" => (ArcIcons.Undo2, "#cccccc"),
            "git-merge" => (ArcIcons.GitBranch, "#cccccc"),
            "sparkle" or "sparkles" => (ArcIcons.Sparkles, "#ee9d28"),
            "comment-discussion" or "comment" => (ArcIcons.MessageSquare, "#75beff"),
            "chevron-down" => (ArcIcons.ChevronDown, "#cccccc"),
            "flame" or "zap" => (ArcIcons.Zap, "#ee9d28"),
            "trash" => (ArcIcons.Trash2, "#cccccc"),
            "device-camera" => (ArcIcons.Image, "#75beff"),
            "info" or "lightbulb" => (ArcIcons.Info, "#3794ff"),
            "shield" or "verified" => (ArcIcons.ShieldCheck, "#73c991"),
            "terminal" or "output" => (ArcIcons.Terminal, "#cccccc"),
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

    internal static Node BuildCommandIcon(
        string? icon,
        string? iconLight,
        string? iconDark,
        string? entryDirectory,
        bool isLight,
        int size = 14,
        bool inheritColor = true,
        SvgDocument? fallbackIcon = null)
    {
        var effectiveIcon = (isLight ? iconLight : iconDark) ?? icon ?? (isLight ? iconDark : iconLight);
        if (!string.IsNullOrWhiteSpace(effectiveIcon))
        {
            var trimmed = effectiveIcon.Trim();
            if (trimmed.StartsWith("$(", StringComparison.Ordinal) && trimmed.EndsWith(')'))
                return BuildThemeIconGlyph(trimmed, size, inheritColor);

            if (!string.IsNullOrWhiteSpace(entryDirectory) &&
                ExtensionVisualAssets.GetPackageIcon(entryDirectory, trimmed) is { } asset)
            {
                if (asset.SvgDoc is { } svgDoc)
                {
                    var svgNode = Workbench.Glyph(svgDoc, size);
                    svgNode.Attributes["data-ext-icon-kind"] = "svg";
                    svgNode.Attributes["data-ext-icon-path"] = trimmed;
                    return svgNode;
                }

                if (asset.RasterSource is { } raster)
                {
                    var imgNode = new Image
                    {
                        Source = raster,
                        Class = "wb-ext-icon-img",
                        Style = $"width:{size}px;height:{size}px;flex-shrink:0;pointer-events:none;",
                    };
                    imgNode.Attributes["data-ext-icon-kind"] = "raster";
                    imgNode.Attributes["data-ext-icon-path"] = trimmed;
                    return imgNode;
                }
            }

            if (!LooksLikeIconFilePath(trimmed))
                return BuildThemeIconGlyph(trimmed, size, inheritColor);
        }

        if (fallbackIcon is not null)
            return Workbench.Glyph(fallbackIcon, size);

        return BuildThemeIconGlyph(null, size, inheritColor);
    }

    private static bool LooksLikeIconFilePath(string value)
    {
        if (value.Contains('/', StringComparison.Ordinal) || value.Contains('\\', StringComparison.Ordinal))
            return true;

        return value.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) ||
               value.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
               value.EndsWith(".webp", StringComparison.OrdinalIgnoreCase) ||
               value.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
               value.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ||
               value.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) ||
               value.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase);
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
/// Flattened visible row entry produced by <see cref="ExtensionTreeView.FlattenVisibleRows"/>
/// for O(1) viewport-virtualized rendering of large extension trees.
/// </summary>
internal readonly record struct ExtensionTreeFlatRow(
    ExtensionTreeItem? Item,
    string ParentHandle,
    int Depth,
    bool Collapsible,
    bool IsExpanded,
    bool IsLoadingPlaceholder);

/// <summary>
/// Generic VS Code <c>TreeView</c> UI component backed by <see cref="ExtensionRuntime.GetTreeViewChildrenAsync"/>.
/// Reactively refreshes on <see cref="ExtensionRuntime.TreeViewVersions"/> bumps, lazily loads child nodes on expand,
/// auto-expands <c>CollapsibleState == 2</c> nodes with bounded parallelism and node caps, virtualizes large trees
/// (> <see cref="VirtualizationThreshold"/> visible rows), renders crisp 22px Dark Modern rows with mapped ThemeIcons,
/// and invokes row commands (including built-in <c>vscode.open</c>).
/// </summary>
internal sealed partial class ExtensionTreeView(Workbench owner, string treeViewId, double? maxHeightPx = null) : Component
{
    private const string RootKey = "";
    internal const int MaxAutoExpandDepth = 3;
    internal const int MaxAutoExpandedNodes = 64;
    internal const int MaxRefreshExpandedNodes = 256;
    internal const int MaxExpandFetchConcurrency = 4;
    internal const int MaxRenderDepth = 64;
    internal const int VirtualizationThreshold = 120;
    internal const double VirtualRowHeightPx = 22.0;
    internal const double DefaultViewportHeightPx = 360.0;
    internal const int OverscanRows = 20;

    private Workbench owner = owner;
    private string treeViewId = treeViewId;
    private double? maxHeightPx = maxHeightPx;

    private readonly State<Dictionary<string, IReadOnlyList<ExtensionTreeItem>>> childrenByParent =
        new(new Dictionary<string, IReadOnlyList<ExtensionTreeItem>>(StringComparer.Ordinal));
    private readonly State<HashSet<string>> expandedHandles =
        new(new HashSet<string>(StringComparer.Ordinal));
    private readonly HashSet<string> userCollapsedHandles = new(StringComparer.Ordinal);
    private readonly State<HashSet<string>> loadingParents =
        new(new HashSet<string>(StringComparer.Ordinal));
    private readonly State<string?> loadError = new((string?)null);
    private readonly State<bool> hasLoadedRoot = new(false);
    private readonly ScrollController scrollController = new();
    private readonly State<double> scrollTopPx = new(0.0);

    private Dictionary<string, IReadOnlyList<ExtensionTreeItem>>? lastFlatMap;
    private HashSet<string>? lastFlatExpanded;
    private HashSet<string>? lastFlatLoading;
    private List<ExtensionTreeFlatRow>? cachedFlatRows;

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
        maxHeightPx = next.maxHeightPx;
    }

    private void HandleScroll(ScrollEvent e)
    {
        double nextY = Math.Max(0.0, e.Offset.Y);
        double currentY = scrollTopPx.Peek();
        if (Math.Abs(nextY - currentY) >= VirtualRowHeightPx * 2.0 ||
            (nextY <= 1.0 && currentY > 1.0))
        {
            scrollTopPx.Value = nextY;
        }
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
        var collapsedSnapshot = new HashSet<string>(userCollapsedHandles, StringComparer.Ordinal);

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
                    await PopulateExpandedDescendantsCoreAsync(
                        roots,
                        startDepth: 0,
                        currentExpanded,
                        collapsedSnapshot,
                        (handle, token) => owner.GetExtensionTreeViewChildrenAsync(treeViewId, handle, token),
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
                            bool changed = false;
                            foreach (var h in autoExpand)
                            {
                                if (!userCollapsedHandles.Contains(h) && mergedExpanded.Add(h))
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

    internal static async Task PopulateExpandedDescendantsCoreAsync(
        IReadOnlyList<ExtensionTreeItem> items,
        int startDepth,
        IReadOnlySet<string> previouslyExpanded,
        IReadOnlySet<string> collapsedByUser,
        Func<string, CancellationToken, Task<IReadOnlyList<ExtensionTreeItem>>> fetchChildren,
        Dictionary<string, IReadOnlyList<ExtensionTreeItem>> fetched,
        HashSet<string> autoExpand,
        CancellationToken ct,
        int maxAutoExpandDepth = MaxAutoExpandDepth,
        int maxAutoExpandedNodes = MaxAutoExpandedNodes,
        int maxTotalExpandedFetches = MaxRefreshExpandedNodes,
        int maxConcurrency = MaxExpandFetchConcurrency)
    {
        if (startDepth >= maxAutoExpandDepth || items.Count == 0 || maxTotalExpandedFetches <= 0)
            return;

        int effectiveConcurrency = Math.Max(1, maxConcurrency);
        int effectiveMaxAuto = Math.Max(0, maxAutoExpandedNodes);
        using var gate = new SemaphoreSlim(effectiveConcurrency, effectiveConcurrency);
        var sync = new Lock();
        HashSet<string> scheduledHandles = [with(StringComparer.Ordinal)];
        int autoExpandedCount = 0;
        int totalFetchedCount = 0;

        async Task PopulateLevelAsync(IReadOnlyList<ExtensionTreeItem> levelItems, int depth)
        {
            if (depth >= maxAutoExpandDepth || levelItems.Count == 0)
                return;

            List<string>? handlesToFetch = null;
            for (int i = 0; i < levelItems.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var item = levelItems[i];
                if (item.CollapsibleState == 0 || string.IsNullOrEmpty(item.Handle))
                    continue;

                bool wasPreviouslyExpanded = previouslyExpanded.Contains(item.Handle);
                bool wantsAutoExpand = !wasPreviouslyExpanded &&
                    item.CollapsibleState == 2 &&
                    !collapsedByUser.Contains(item.Handle);
                if (!wasPreviouslyExpanded && !wantsAutoExpand)
                    continue;

                bool claimed = false;
                lock (sync)
                {
                    if (totalFetchedCount < maxTotalExpandedFetches &&
                        (!wantsAutoExpand || autoExpandedCount < effectiveMaxAuto) &&
                        scheduledHandles.Add(item.Handle))
                    {
                        totalFetchedCount++;
                        if (wantsAutoExpand)
                        {
                            autoExpandedCount++;
                            autoExpand.Add(item.Handle);
                        }
                        else if (item.CollapsibleState == 2 && !collapsedByUser.Contains(item.Handle))
                        {
                            autoExpand.Add(item.Handle);
                        }
                        claimed = true;
                    }
                }

                if (claimed)
                {
                    handlesToFetch ??= [with(capacity: Math.Min(levelItems.Count, maxTotalExpandedFetches))];
                    handlesToFetch.Add(item.Handle);
                }
            }

            if (handlesToFetch is null || handlesToFetch.Count == 0)
                return;

            if (handlesToFetch.Count == 1)
            {
                await FetchAndDescendAsync(handlesToFetch[0], depth).ConfigureAwait(false);
                return;
            }

            var tasks = new Task[handlesToFetch.Count];
            for (int i = 0; i < handlesToFetch.Count; i++)
            {
                tasks[i] = FetchAndDescendAsync(handlesToFetch[i], depth);
            }
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        async Task FetchAndDescendAsync(string handle, int depth)
        {
            IReadOnlyList<ExtensionTreeItem> children;
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                children = await fetchChildren(handle, ct).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }

            lock (sync)
                fetched[handle] = children;

            if (children.Count > 0 && depth + 1 < maxAutoExpandDepth)
                await PopulateLevelAsync(children, depth + 1).ConfigureAwait(false);
        }

        await PopulateLevelAsync(items, startDepth).ConfigureAwait(false);
    }

    private void ToggleNodeOnUi(ExtensionTreeItem item)
    {
        if (item.CollapsibleState == 0 || string.IsNullOrEmpty(item.Handle))
            return;

        var handle = item.Handle;
        var nextExpanded = new HashSet<string>(expandedHandles.Peek(), StringComparer.Ordinal);

        if (nextExpanded.Remove(handle))
        {
            userCollapsedHandles.Add(handle);
            expandedHandles.Value = nextExpanded;
            return;
        }

        nextExpanded.Add(handle);
        userCollapsedHandles.Remove(handle);
        expandedHandles.Value = nextExpanded;

        if (!childrenByParent.Peek().ContainsKey(handle) && !loadingParents.Peek().Contains(handle))
            FetchSingleParentOnUi(handle);
    }

    private void FetchSingleParentOnUi(string parentHandle)
    {
        if (unmounted || owner.IsTeardownStarted)
            return;

        var seq = Volatile.Read(ref fetchSequence);
        var ct = activeFetchCts?.Token ?? owner.WindowScope.LifetimeToken;
        var previouslyExpandedSnapshot = new HashSet<string>(expandedHandles.Peek(), StringComparer.Ordinal);
        var collapsedSnapshot = new HashSet<string>(userCollapsedHandles, StringComparer.Ordinal);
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
                    await PopulateExpandedDescendantsCoreAsync(
                        children,
                        startDepth: 1,
                        previouslyExpandedSnapshot,
                        collapsedSnapshot,
                        (handle, token) => owner.GetExtensionTreeViewChildrenAsync(treeViewId, handle, token),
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
                            bool changed = false;
                            foreach (var h in autoExpand)
                            {
                                if (!userCollapsedHandles.Contains(h) && nextExp.Add(h))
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

    internal static List<ExtensionTreeFlatRow> FlattenVisibleRows(
        IReadOnlyList<ExtensionTreeItem> rootItems,
        IReadOnlyDictionary<string, IReadOnlyList<ExtensionTreeItem>> map,
        IReadOnlySet<string> expanded,
        IReadOnlySet<string> loading)
    {
        List<ExtensionTreeFlatRow> rows = [with(capacity: Math.Max(rootItems.Count, 16))];
        if (rootItems.Count == 0)
            return rows;

        HashSet<string> activeAncestors = [with(StringComparer.Ordinal)];
        FlattenInto(rows, rootItems, depth: 0, map, expanded, loading, activeAncestors);
        return rows;
    }

    private static void FlattenInto(
        List<ExtensionTreeFlatRow> rows,
        IReadOnlyList<ExtensionTreeItem> items,
        int depth,
        IReadOnlyDictionary<string, IReadOnlyList<ExtensionTreeItem>> map,
        IReadOnlySet<string> expanded,
        IReadOnlySet<string> loading,
        HashSet<string> activeAncestors)
    {
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            bool collapsible = item.CollapsibleState != 0 && !string.IsNullOrEmpty(item.Handle);
            bool isExpanded = collapsible && expanded.Contains(item.Handle);

            rows.Add(new ExtensionTreeFlatRow(
                Item: item,
                ParentHandle: item.ParentHandle ?? RootKey,
                Depth: depth,
                Collapsible: collapsible,
                IsExpanded: isExpanded,
                IsLoadingPlaceholder: false));

            if (!isExpanded || depth + 1 >= MaxRenderDepth)
                continue;

            if (!activeAncestors.Add(item.Handle))
                continue;

            try
            {
                if (map.TryGetValue(item.Handle, out var children) && children.Count > 0)
                {
                    FlattenInto(rows, children, depth + 1, map, expanded, loading, activeAncestors);
                }
                else if (loading.Contains(item.Handle))
                {
                    rows.Add(new ExtensionTreeFlatRow(
                        Item: null,
                        ParentHandle: item.Handle,
                        Depth: depth + 1,
                        Collapsible: false,
                        IsExpanded: false,
                        IsLoadingPlaceholder: true));
                }
            }
            finally
            {
                activeAncestors.Remove(item.Handle);
            }
        }
    }

    internal static (int FirstIndex, int LastIndex) ComputeVirtualWindow(
        int totalRows,
        double scrollTop,
        double viewportHeight,
        int overscanRows = OverscanRows)
    {
        if (totalRows <= 0)
            return (0, 0);

        double effectiveViewport = viewportHeight > 1.0 ? viewportHeight : DefaultViewportHeightPx;
        double maxScrollTop = Math.Max(0.0, totalRows * VirtualRowHeightPx - effectiveViewport);
        double clampedScrollTop = Math.Clamp(scrollTop, 0.0, maxScrollTop);
        int visibleCount = Math.Max(1, (int)Math.Ceiling(effectiveViewport / VirtualRowHeightPx));
        int firstIndex = Math.Clamp(
            (int)Math.Floor(clampedScrollTop / VirtualRowHeightPx) - overscanRows,
            0,
            Math.Max(0, totalRows - 1));
        int lastIndex = Math.Min(totalRows, firstIndex + visibleCount + overscanRows * 2);
        return (firstIndex, lastIndex);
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
        bool virtualize = false;
        int totalRows = 0;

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
            List<ExtensionTreeFlatRow> flatRows;
            if (ReferenceEquals(lastFlatMap, map) &&
                ReferenceEquals(lastFlatExpanded, expanded) &&
                ReferenceEquals(lastFlatLoading, loading) &&
                cachedFlatRows is not null)
            {
                flatRows = cachedFlatRows;
            }
            else
            {
                flatRows = FlattenVisibleRows(rootItems, map, expanded, loading);
                lastFlatMap = map;
                lastFlatExpanded = expanded;
                lastFlatLoading = loading;
                cachedFlatRows = flatRows;
            }

            totalRows = flatRows.Count;
            virtualize = totalRows > VirtualizationThreshold;
            int firstIdx = 0;
            int lastIdx = totalRows;

            if (virtualize)
            {
                double scrollTop = scrollTopPx.Value;
                (firstIdx, lastIdx) = ComputeVirtualWindow(
                    totalRows,
                    scrollTop,
                    scrollController.ViewportSize.Height);
            }

            if (virtualize && firstIdx > 0)
            {
                double topHeight = firstIdx * VirtualRowHeightPx;
                var topSpacer = new Div
                {
                    Key = $"{treeViewId}:spacer-top",
                    Style = string.Create(CultureInfo.InvariantCulture, $"height:{topHeight:0}px;flex-shrink:0;"),
                };
                topSpacer.Attributes["data-slot"] = "ext-tree-spacer-top";
                bodyChildren.Add(topSpacer);
            }

            var motionLevel = ArcThemeManager.MotionLevel;
            for (int idx = firstIdx; idx < lastIdx; idx++)
            {
                bodyChildren.Add(BuildFlatRowNode(flatRows[idx], motionLevel));
            }

            if (virtualize && lastIdx < totalRows)
            {
                double bottomHeight = (totalRows - lastIdx) * VirtualRowHeightPx;
                var bottomSpacer = new Div
                {
                    Key = $"{treeViewId}:spacer-bottom",
                    Style = string.Create(CultureInfo.InvariantCulture, $"height:{bottomHeight:0}px;flex-shrink:0;"),
                };
                bottomSpacer.Attributes["data-slot"] = "ext-tree-spacer-bottom";
                bodyChildren.Add(bottomSpacer);
            }
        }

        string containerStyle = maxHeightPx is { } maxH
            ? string.Create(CultureInfo.InvariantCulture, $"flex:1;min-height:0;max-height:{maxH:0}px;overflow-y:auto;overflow-x:hidden;")
            : "flex:1;min-height:0;overflow-y:auto;overflow-x:hidden;";

        var container = new Div
        {
            Class = "wb-ext-tree",
            Style = containerStyle,
            ScrollController = virtualize ? scrollController : null,
            OnScroll = virtualize ? HandleScroll : null,
            Children = bodyChildren,
        };
        container.Attributes["data-slot"] = "ext-tree-view";
        container.Attributes["data-tree-view-id"] = treeViewId;
        container.Attributes["data-tree-version"] = version.ToString(CultureInfo.InvariantCulture);
        if (totalRows > 0)
            container.Attributes["data-total-rows"] = totalRows.ToString(CultureInfo.InvariantCulture);
        if (virtualize)
            container.Attributes["data-virtualized"] = "true";
        return container;
    }

    private Node BuildFlatRowNode(ExtensionTreeFlatRow flatRow, ArcMotionLevel motionLevel)
    {
        if (flatRow.IsLoadingPlaceholder || flatRow.Item is null)
        {
            return new Div
            {
                Key = $"{treeViewId}:{flatRow.ParentHandle}:loading",
                Class = "wb-ext-tree-loading",
                Style = string.Create(
                    CultureInfo.InvariantCulture,
                    $"height:22px;min-height:22px;padding-left:{20 + 14 * flatRow.Depth}px;box-sizing:border-box;"),
                Children =
                [
                    Workbench.Glyph(ArcIcons.LoaderCircle, 11, spin: true),
                    new Text(owner.L("extensionHost.loadingShort")),
                ],
            };
        }

        var item = flatRow.Item;
        bool collapsible = flatRow.Collapsible;
        bool isExpanded = flatRow.IsExpanded;
        int depth = flatRow.Depth;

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
            Style = string.Create(CultureInfo.InvariantCulture, $"padding-left:{4 + 14 * depth}px;"),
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
        return row;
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
internal sealed partial class ExplorerExtensionViewAccordion(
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

        var headerRowChildren = new NodeList { toggleBtn };
        var viewTitleActions = owner.GetViewTitleExtensionActionsOnUi(descriptor.ViewId);
        if (viewTitleActions.Count > 0)
        {
            bool isLight = owner.IsLightColorThemeOnUi;
            for (int i = 0; i < viewTitleActions.Count; i++)
            {
                var action = viewTitleActions[i];
                var capturedAction = action;
                var iconNode = ExtensionIconResolver.BuildCommandIcon(
                    action.Icon,
                    action.IconLight,
                    action.IconDark,
                    action.EntryDirectory,
                    isLight,
                    size: 13,
                    inheritColor: true);
                var actionBtn = Workbench.ActionButton(
                    action.Title,
                    action.IsEnabled ? "wb-tool" : "wb-tool wb-tool-disabled",
                    () =>
                    {
                        if (!capturedAction.IsEnabled) return;
                        owner.InvokeViewTitleExtensionActionOnUi(capturedAction.CommandId);
                    },
                    iconNode);
                actionBtn.Disabled = !action.IsEnabled;
                actionBtn.Style = "width:20px;height:20px;";
                actionBtn.Attributes["data-slot"] = "ext-view-title-action";
                actionBtn.Attributes["data-command"] = action.CommandId;
                actionBtn.Attributes["data-view-id"] = descriptor.ViewId;
                if (!action.IsEnabled)
                {
                    actionBtn.Attributes["data-disabled"] = "true";
                    actionBtn.Attributes["aria-disabled"] = "true";
                }
                headerRowChildren.Add(new Tooltip
                {
                    Key = $"view-title:{descriptor.ViewId}:{action.CommandId}",
                    Content = action.Title,
                    Side = Side.Bottom,
                    Children = [actionBtn],
                });
            }
        }

        var refreshBtn = Workbench.ActionButton(
            owner.L("extensionView.refresh", descriptor.Title),
            "wb-tool",
            () => owner.TriggerRefreshExtensionTreeViewFromUi(descriptor.ViewId),
            Workbench.Glyph(ArcIcons.RefreshCw, 13));
        refreshBtn.Style = "width:20px;height:20px;";
        refreshBtn.Attributes["data-slot"] = "explorer-ext-view-refresh";
        refreshBtn.Attributes["data-view-id"] = descriptor.ViewId;

        headerRowChildren.Add(new Tooltip
        {
            Key = "refresh:" + descriptor.ViewId,
            Content = owner.L("extensionView.refresh", descriptor.Title),
            Side = Side.Bottom,
            Children = [refreshBtn],
        });

        var header = new Div
        {
            Class = "wb-outline-header wb-ext-view-header",
            Children = headerRowChildren,
        };

        bool fillContainerTree = isExpanded &&
            descriptor.Kind == ExtensionViewKind.Tree &&
            !enableDrag &&
            !string.Equals(descriptor.Location, "explorer", StringComparison.OrdinalIgnoreCase);

        var sectionChildren = new NodeList();
        if (enableDrag && isExpanded)
            sectionChildren.Add(owner.BuildExplorerSectionSashOnUi(sectionViewId, growsDown: false));
        sectionChildren.Add(header);
        if (isExpanded)
        {
            double? customExtHeight = enableDrag
                ? owner.GetExplorerSectionBodyHeightOnUi(sectionViewId)
                : null;
            string? viewBodyStyle;
            if (customExtHeight is { } h)
            {
                viewBodyStyle = FormattableString.Invariant(
                    $"display:flex;flex-direction:column;height:{h:0.#}px;min-height:56px;max-height:none;overflow:hidden;padding-bottom:0;");
            }
            else if (descriptor.Kind == ExtensionViewKind.Tree)
            {
                viewBodyStyle = fillContainerTree
                    ? "display:flex;flex-direction:column;flex:1;min-height:0;max-height:none;overflow:hidden;padding-bottom:0;"
                    : "display:flex;flex-direction:column;overflow:hidden;padding-bottom:0;";
            }
            else
            {
                viewBodyStyle = null;
            }

            var viewBody = new Div
            {
                Ref = enableDrag ? owner.GetExplorerSectionBodyRef(sectionViewId) : null,
                Class = descriptor.Kind == ExtensionViewKind.Webview
                    ? "wb-ext-webview-body"
                    : "wb-outline-tree wb-ext-view-body",
                Style = viewBodyStyle,
                Children = [descriptor.Kind switch
                {
                    ExtensionViewKind.Webview => new Workbench.SidebarWebview(owner, descriptor) { Key = "webview:" + descriptor.ViewId },
                    ExtensionViewKind.Tree => new ExtensionTreeView(
                        owner,
                        descriptor.ViewId,
                        maxHeightPx: fillContainerTree ? null : (customExtHeight ?? 280.0)) { Key = "tree:" + descriptor.ViewId },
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
            Style = fillContainerTree ? "flex:1 1 0;min-height:48px;overflow:hidden;" : null,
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

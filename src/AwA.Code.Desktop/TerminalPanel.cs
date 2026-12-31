using System.Globalization;
using System.Text;
using AwA.Arc;
using AwA.Arc.Terminal;
using AwA.Code.Core.Terminal;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Side = AwAUI.Controls.Primitives.Side;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// Theme-reactive chrome palette for the integrated terminal panel (VS Code Dark Modern, Light Modern, High Contrast).
/// </summary>
internal readonly record struct TerminalChromeColors(
    string SurfaceBg,
    string ChromeBg,
    string BarBg,
    string LinksBarBg,
    string Border,
    string ControlBg,
    string ControlBorder,
    string ControlText,
    string Text,
    string TextMuted,
    string TextSubtle,
    string RowActiveBg,
    string RowActiveText,
    string FindToggleActiveBg,
    string FindToggleActiveText,
    string FindNoMatchText,
    string ExitFailBg,
    string ExitFailBorder,
    string ExitFailText,
    string ExitOkBg,
    string ExitOkBorder,
    string ExitOkText,
    string SessionBadgeBg,
    string SessionBadgeFailText,
    string SessionBadgeOkText,
    string LinkBg,
    string LinkBorder,
    string LinkText,
    string PrimaryBtnText,
    string MenuBg,
    string MenuBorder,
    string MenuShadow,
    string MenuSep,
    string MenuItemText,
    string MenuHoverBg,
    string MenuHoverText,
    string SplitHeaderBg,
    string SplitActiveAccent)
{
    public static readonly TerminalChromeColors DarkModern = new(
        SurfaceBg: "#1f1f1f",
        ChromeBg: "#181818",
        BarBg: "#252526",
        LinksBarBg: "#1c1c1e",
        Border: "#2b2b2b",
        ControlBg: "#2d2d30",
        ControlBorder: "#3e3e42",
        ControlText: "#e0e0e0",
        Text: "#cccccc",
        TextMuted: "#9d9d9d",
        TextSubtle: "#858585",
        RowActiveBg: "#37373d",
        RowActiveText: "#ffffff",
        FindToggleActiveBg: "#37373d",
        FindToggleActiveText: "#ffffff",
        FindNoMatchText: "#f48771",
        ExitFailBg: "#3e1f1e",
        ExitFailBorder: "#633131",
        ExitFailText: "#ffb8b3",
        ExitOkBg: "#2d2d30",
        ExitOkBorder: "#3e3e42",
        ExitOkText: "#cccccc",
        SessionBadgeBg: "#252526",
        SessionBadgeFailText: "#f14c4c",
        SessionBadgeOkText: "#9d9d9d",
        LinkBg: "#1f2a38",
        LinkBorder: "#2b4c73",
        LinkText: "#4daafc",
        PrimaryBtnText: "#ffffff",
        MenuBg: "#252526",
        MenuBorder: "#454545",
        MenuShadow: "0 4px 16px rgba(0,0,0,0.45)",
        MenuSep: "#3c3c3c",
        MenuItemText: "#dcdcdc",
        MenuHoverBg: "#04395e",
        MenuHoverText: "#ffffff",
        SplitHeaderBg: "#1c1c1d",
        SplitActiveAccent: "#0078d4");

    public static readonly TerminalChromeColors LightModern = new(
        SurfaceBg: "#ffffff",
        ChromeBg: "#f8f8f8",
        BarBg: "#f3f3f3",
        LinksBarBg: "#f8f8f8",
        Border: "#e5e5e5",
        ControlBg: "#ffffff",
        ControlBorder: "#d0d0d0",
        ControlText: "#1f1f1f",
        Text: "#3b3b3b",
        TextMuted: "#616161",
        TextSubtle: "#6e6e6e",
        RowActiveBg: "#e4e6f1",
        RowActiveText: "#1f1f1f",
        FindToggleActiveBg: "#e4e6f1",
        FindToggleActiveText: "#1f1f1f",
        FindNoMatchText: "#a1260d",
        ExitFailBg: "#fdecec",
        ExitFailBorder: "#e5a6a6",
        ExitFailText: "#a1260d",
        ExitOkBg: "#e8e8e8",
        ExitOkBorder: "#d0d0d0",
        ExitOkText: "#3b3b3b",
        SessionBadgeBg: "#e8e8e8",
        SessionBadgeFailText: "#cd3131",
        SessionBadgeOkText: "#616161",
        LinkBg: "#eef6ff",
        LinkBorder: "#b3d7f7",
        LinkText: "#005fb8",
        PrimaryBtnText: "#ffffff",
        MenuBg: "#ffffff",
        MenuBorder: "#d4d4d4",
        MenuShadow: "0 4px 16px rgba(0,0,0,0.16)",
        MenuSep: "#e5e5e5",
        MenuItemText: "#1f1f1f",
        MenuHoverBg: "#0060c0",
        MenuHoverText: "#ffffff",
        SplitHeaderBg: "#f3f3f3",
        SplitActiveAccent: "#005fb8");

    public static readonly TerminalChromeColors HighContrast = new(
        SurfaceBg: "#000000",
        ChromeBg: "#000000",
        BarBg: "#000000",
        LinksBarBg: "#000000",
        Border: "#6fc3df",
        ControlBg: "#000000",
        ControlBorder: "#6fc3df",
        ControlText: "#ffffff",
        Text: "#ffffff",
        TextMuted: "#e5e5e5",
        TextSubtle: "#d4d4d4",
        RowActiveBg: "#264f78",
        RowActiveText: "#ffffff",
        FindToggleActiveBg: "#264f78",
        FindToggleActiveText: "#ffffff",
        FindNoMatchText: "#ff6b6b",
        ExitFailBg: "#000000",
        ExitFailBorder: "#f48771",
        ExitFailText: "#ff9e9e",
        ExitOkBg: "#000000",
        ExitOkBorder: "#6fc3df",
        ExitOkText: "#ffffff",
        SessionBadgeBg: "#000000",
        SessionBadgeFailText: "#ff6b6b",
        SessionBadgeOkText: "#ffffff",
        LinkBg: "#000000",
        LinkBorder: "#6fc3df",
        LinkText: "#75beff",
        PrimaryBtnText: "#ffffff",
        MenuBg: "#000000",
        MenuBorder: "#6fc3df",
        MenuShadow: "none",
        MenuSep: "#6fc3df",
        MenuItemText: "#ffffff",
        MenuHoverBg: "#264f78",
        MenuHoverText: "#ffffff",
        SplitHeaderBg: "#000000",
        SplitActiveAccent: "#f38518");

    public static TerminalChromeColors ForThemeKind(string themeKind) => themeKind switch
    {
        "light" => LightModern,
        "hc" => HighContrast,
        _ => DarkModern,
    };
}

/// <summary>
/// Header action strip for the integrated Terminal tab inside the bottom panel
/// (<c>+</c> new terminal, clear terminal output, kill active terminal).
/// </summary>
internal sealed partial class TerminalPanelHeaderActions(Workbench owner) : Component
{
    private Workbench owner = owner;

    protected override bool CanAdoptProps(Component other) =>
        other is TerminalPanelHeaderActions h && ReferenceEquals(owner, h.owner);

    protected override void AdoptProps(Component other) =>
        owner = ((TerminalPanelHeaderActions)other).owner;

    protected override Node Build()
    {
        _ = owner.TerminalListRevisionState.Value;
        _ = owner.TerminalSplitGroupsState.Value;
        _ = owner.AppearanceRevisionState.Value;
        var effectiveTheme = owner.EffectivePreviewOrConfiguredThemeIdOnUi;
        var terminalTheme = Workbench.ResolveTerminalThemeKind(effectiveTheme);
        owner.SyncTerminalPalettesForCurrentThemeOnUi();
        var chrome = TerminalChromeColors.ForThemeKind(terminalTheme);

        var activeId = owner.ActiveTerminalIdState.Value;
        var findOpen = owner.TerminalFindOpenState.Value;
        var activeInstance = !string.IsNullOrEmpty(activeId) ? owner.GetActiveTerminalInstance() : null;
        var hasActive = activeInstance is not null;
        var activeShellLabel = activeInstance is not null
            ? (string.IsNullOrWhiteSpace(activeInstance.Title.Value) ? activeInstance.BaseTitle : activeInstance.Title.Value)
            : string.Empty;
        if (hasActive && string.IsNullOrWhiteSpace(activeShellLabel))
            activeShellLabel = "shell";

        var newButton = Workbench.ActionButton(
            owner.L("terminal.new"),
            "wb-tool",
            owner.TriggerCreateTerminalSessionFromUi,
            Workbench.Glyph(ArcIcons.Plus, 15));
        newButton.Style = "border-top-right-radius:0;border-bottom-right-radius:0;width:22px;";
        newButton.Attributes["data-slot"] = "terminal-action-new";

        var profilesButton = Workbench.ActionButton(
            owner.L("terminal.profiles"),
            "wb-tool",
            owner.TriggerSelectShellProfileFromUi,
            Workbench.Glyph(ArcIcons.ChevronDown, 12));
        profilesButton.Style = "border-top-left-radius:0;border-bottom-left-radius:0;width:16px;padding:0;";
        profilesButton.Attributes["data-slot"] = "terminal-action-profiles";

        var newSplitGroup = new Div
        {
            Class = "wb-terminal-new-group",
            Style = "display:flex;flex-direction:row;align-items:center;gap:0;border-radius:4px;",
            Children =
            [
                new Tooltip { Key = "term-new", Content = owner.L("terminal.new"), Side = Side.Top, Children = [newButton] },
                new Tooltip { Key = "term-profiles", Content = owner.L("terminal.profiles"), Side = Side.Top, Children = [profilesButton] },
            ],
        };
        newSplitGroup.Attributes["data-slot"] = "terminal-new-group";

        bool canSplit = activeInstance is not null && owner.CanSplitTerminalOnUi(activeInstance.TerminalId);
        var splitButton = Workbench.ActionButton(
            hasActive
                ? (canSplit ? owner.L("terminal.split") : owner.L("terminal.splitMax"))
                : owner.L("terminal.splitNoActive"),
            "wb-tool",
            () =>
            {
                if (hasActive && canSplit)
                    owner.TriggerSplitActiveTerminalFromUi();
            },
            Workbench.Glyph(ArcIcons.Columns2, 14));
        splitButton.Attributes["data-slot"] = "terminal-split";
        if (!hasActive || !canSplit)
        {
            splitButton.Attributes["aria-disabled"] = "true";
            splitButton.Style = "opacity:0.4;cursor:default;";
        }

        var findButton = Workbench.ActionButton(
            hasActive ? owner.L("terminal.find") : owner.L("terminal.findNoActive"),
            "wb-tool",
            () =>
            {
                if (hasActive)
                    owner.ToggleTerminalFindOnUi();
            },
            Workbench.Glyph(ArcIcons.Search, 14));
        findButton.Attributes["data-slot"] = "terminal-action-find";
        findButton.Attributes["aria-pressed"] = findOpen ? "true" : "false";
        if (!hasActive)
        {
            findButton.Attributes["aria-disabled"] = "true";
            findButton.Style = "opacity:0.4;cursor:default;";
        }
        else if (findOpen)
        {
            findButton.Style = $"background:{chrome.FindToggleActiveBg};color:{chrome.FindToggleActiveText};";
        }

        var clearButton = Workbench.ActionButton(
            hasActive ? owner.L("terminal.clear") : owner.L("terminal.clearNoActive"),
            "wb-tool",
            () =>
            {
                if (hasActive)
                    owner.ClearActiveTerminal();
            },
            Workbench.Glyph(ArcIcons.Eraser, 14));
        clearButton.Attributes["data-slot"] = "terminal-action-clear";
        if (!hasActive)
        {
            clearButton.Attributes["aria-disabled"] = "true";
            clearButton.Style = "opacity:0.4;cursor:default;";
        }

        var killButton = Workbench.ActionButton(
            hasActive ? owner.L("terminal.kill") : owner.L("terminal.killNoActive"),
            "wb-tool",
            () =>
            {
                if (hasActive)
                    owner.TriggerKillActiveTerminalFromUi();
            },
            Workbench.Glyph(ArcIcons.Trash2, 14));
        killButton.Attributes["data-slot"] = "terminal-action-kill";
        if (!hasActive)
        {
            killButton.Attributes["aria-disabled"] = "true";
            killButton.Style = "opacity:0.4;cursor:default;";
        }

        var headerChildren = new NodeList(9);
        if (activeInstance is not null)
        {
            var capturedActiveId = activeInstance.TerminalId;
            var shellPill = Workbench.ActionButton(
                owner.L("terminal.current", activeShellLabel),
                "wb-terminal-shell-pill",
                () => owner.SelectTerminalSession(capturedActiveId),
                Workbench.Glyph(ArcIcons.Terminal, 12),
                new Text(activeShellLabel) { Class = "wb-truncate" });
            shellPill.Attributes["data-slot"] = "terminal-active-shell-pill";
            shellPill.Attributes["data-terminal-id"] = capturedActiveId;
            shellPill.Attributes["data-terminal-shell"] = activeShellLabel;
            shellPill.Attributes["title"] = $"{activeShellLabel} ({activeInstance.WorkingDirectory})";
            headerChildren.Add(shellPill);
        }
        headerChildren.Add(newSplitGroup);
        headerChildren.Add(new Tooltip { Key = "term-split", Content = owner.L("terminal.split"), Side = Side.Top, Children = [splitButton] });
        headerChildren.Add(new Tooltip { Key = "term-find", Content = owner.L("terminal.find"), Side = Side.Top, Children = [findButton] });
        headerChildren.Add(new Tooltip { Key = "term-clear", Content = owner.L("terminal.clear"), Side = Side.Top, Children = [clearButton] });
        headerChildren.Add(new Tooltip { Key = "term-kill", Content = owner.L("terminal.kill"), Side = Side.Top, Children = [killButton] });

        var headerDivider = new Div { Class = "wb-panel-header-divider" };
        headerDivider.Attributes["data-slot"] = "terminal-header-divider";
        headerChildren.Add(headerDivider);

        var container = new Div
        {
            Class = "wb-panel-actions",
            Children = headerChildren,
        };
        container.Attributes["data-slot"] = "terminal-header-actions";
        container.Attributes["data-terminal-theme"] = terminalTheme;
        return container;
    }
}

/// <summary>
/// VS Code Dark Modern integrated terminal panel rendering the active <see cref="ManagedVtBackend"/>
/// through <see cref="TerminalView"/> alongside a compact multi-session right-hand list when multiple
/// terminals exist. Panel unmounting/hiding never terminates PTY sessions or emits 0x0 resize dimensions.
/// </summary>
internal sealed partial class TerminalPanel(Workbench owner) : Component
{
    private const float TerminalFontSize = 13f;
    private const double TerminalLineHeight = 1.25;
    private const float TerminalPadding = 0f;
    private const float ViewportPaddingHorizontal = 26f; // 14px left + 12px right
    private const float ViewportPaddingVertical = 12f;   // 8px top + 4px bottom
    private const long SplitDividerDoubleClickMs = 400;

    private Workbench owner = owner;
    private readonly Ref<Element> viewportRef = new();
    private readonly Ref<Element> splitRowRef = new();
    private readonly Ref<Element> findInputRef = new();
    private readonly Ref<Element> renameInputRef = new();
    private readonly Ref<Element> contextMenuRef = new();
    private readonly State<bool> isViewportFocused = new(false);
    private readonly State<int> draggingSplitDividerIndex = new(-1);
    private readonly State<string?> imePreeditText = new((string?)null);
    private string? imePreeditTerminalId;

    private readonly HashSet<string> realMetricsReportedIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (int Cols, int Rows)> lastSyncedGrids = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Ref<Element>> splitPaneViewportRefs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TerminalSurfaceImeBridge> imeBridges = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TerminalInputGuard> inputGuards = new(StringComparer.Ordinal);
    private string? activeRenderedTerminalId;
    private bool activeRenderedIsSplit;
    private bool isSplitDividerPointerActive;
    private int activeSplitDividerIndex = -1;
    private long splitDividerPointerId;
    private double splitDividerStartX;
    private double splitDividerRowWidth;
    private double splitDividerStartLeftWeight;
    private double splitDividerStartRightWeight;
    private string[] splitDividerGroupIds = [];
    private int lastSplitDividerClickIndex = -1;
    private long lastSplitDividerClickTicks;
    private Element? activeSelectionCaptureTarget;
    private long activeSelectionPointerId;

    private static readonly AwAUI.Svg.SvgDocument SplitTreeTopGlyph = AwAUI.Svg.SvgDocument.Parse(
        "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"10\" height=\"22\" viewBox=\"0 0 10 22\" fill=\"none\">" +
        "<path d=\"M5 22V11H9.5\" stroke=\"currentColor\" stroke-width=\"1.2\" stroke-linecap=\"square\"/></svg>");

    private static readonly AwAUI.Svg.SvgDocument SplitTreeMiddleGlyph = AwAUI.Svg.SvgDocument.Parse(
        "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"10\" height=\"22\" viewBox=\"0 0 10 22\" fill=\"none\">" +
        "<path d=\"M5 0V22M5 11H9.5\" stroke=\"currentColor\" stroke-width=\"1.2\" stroke-linecap=\"square\"/></svg>");

    private static readonly AwAUI.Svg.SvgDocument SplitTreeBottomGlyph = AwAUI.Svg.SvgDocument.Parse(
        "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"10\" height=\"22\" viewBox=\"0 0 10 22\" fill=\"none\">" +
        "<path d=\"M5 0V11H9.5\" stroke=\"currentColor\" stroke-width=\"1.2\" stroke-linecap=\"square\"/></svg>");

    protected override bool CanAdoptProps(Component other) =>
        other is TerminalPanel p && ReferenceEquals(owner, p.owner);

    protected override void AdoptProps(Component other) =>
        owner = ((TerminalPanel)other).owner;

    protected override void OnUnmount()
    {
        activeSelectionCaptureTarget = null;
        ClearAllTerminalImeBridges();
    }

    private void BeginTerminalSelectionPointerCapture(PointerEvent e)
    {
        if (e.Button != PointerButtons.Left ||
            (e.Modifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0 ||
            !IsTerminalInputTarget(e.Target))
        {
            return;
        }

        if (e.Target is { } target)
        {
            activeSelectionCaptureTarget = target;
            activeSelectionPointerId = e.PointerId;
            target.SetPointerCapture(e.PointerId);
        }
    }

    private void EndTerminalSelectionPointerCapture(PointerEvent e)
    {
        if (activeSelectionCaptureTarget is { } target && e.PointerId == activeSelectionPointerId)
        {
            activeSelectionCaptureTarget = null;
            target.ReleasePointerCapture(e.PointerId);
        }
    }

    protected override Node Build()
    {
        var listRev = owner.TerminalListRevisionState.Value;
        _ = owner.ActiveTerminalIdState.Value;
        _ = owner.TerminalSplitGroupsState.Value;
        _ = owner.TerminalSplitRatiosRevisionState.Value;
        _ = owner.AppearanceRevisionState.Value;
        _ = owner.SettingsUiRevisionState.Value;
        var currentImePreedit = imePreeditText.Value;
        var effectiveTheme = owner.EffectivePreviewOrConfiguredThemeIdOnUi;
        var terminalTheme = Workbench.ResolveTerminalThemeKind(effectiveTheme);
        owner.SyncTerminalPalettesForCurrentThemeOnUi();
        var chrome = TerminalChromeColors.ForThemeKind(terminalTheme);

        var focusRequestRev = owner.TerminalFocusRequestRevisionState.Value;
        var findOpen = owner.TerminalFindOpenState.Value;
        var findQuery = owner.TerminalFindQueryState.Value;
        var findMatchCount = owner.TerminalFindMatchCountState.Value;
        var findSelectedIdx = owner.TerminalFindSelectedIndexState.Value;
        var renamingId = owner.RenamingTerminalIdState.Value;
        var renamingDraft = owner.RenamingTerminalDraftState.Value;
        var ctxMenu = owner.TerminalContextMenuState.Value;
        var panelHeight = owner.BottomPanelHeightState.Value;
        var maximized = owner.BottomPanelMaximizedState.Value;
        var fontSize = owner.ResolveTerminalFontSizeOnUi();
        var fontFamily = owner.ResolveTerminalFontFamilyOnUi();
        var cursorStyle = owner.ResolveTerminalCursorStyleOnUi();
        var cursorBlinking = owner.ResolveTerminalCursorBlinkingOnUi();
        var scrollback = owner.ResolveTerminalScrollbackOnUi();

        var instances = owner.GetTerminalInstancesSnapshot();
        var active = owner.GetActiveTerminalInstance();
        var splitGroup = owner.GetActiveTerminalSplitGroupOnUi();
        bool isSplit = splitGroup.Count >= 2;
        activeRenderedTerminalId = active?.TerminalId;
        activeRenderedIsSplit = isSplit;

        var activeState = active is not null ? active.SessionState.Value : TerminalSessionState.Created;
        var activeExitCode = active?.ExitCode.Value;
        var activeTitle = active?.Title.Value ?? string.Empty;

        bool showSidebar = instances.Count >= 2;
        bool showRenameBar = !string.IsNullOrEmpty(renamingId) && !showSidebar;
        bool showExitedBanner = active is not null && activeState is TerminalSessionState.Exited or TerminalSessionState.Faulted;
        IReadOnlyList<TerminalFileLink> detectedLinks = active is not null
            ? owner.GetActiveTerminalFileLinksOnUi(active)
            : Array.Empty<TerminalFileLink>();
        bool showLinksBar = detectedLinks.Count > 0;

        UseEffect(() =>
        {
            if (active is null)
            {
                realMetricsReportedIds.Clear();
                lastSyncedGrids.Clear();
                splitPaneViewportRefs.Clear();
                ClearAllTerminalImeBridges();
                return null;
            }

            PruneClosedTerminalCaches(instances);
            AttachTerminalImeBridges(isSplit ? splitGroup : [active], fontSize);

            if (SyncViewportGeometry(active, fontSize))
                return null;

            // Fallback sync only if TerminalView.OnViewportSizeChanged has not reported real font metrics yet.
            bool cancelled = false;
            var capturedActive = active;
            var capturedFontSize = fontSize;
            IReadOnlyList<ManagedTerminalInstance> capturedPanes = isSplit ? splitGroup : [active];
            Reactive.CurrentThreadDispatcher?.Post(() =>
            {
                if (!cancelled)
                {
                    AttachTerminalImeBridges(capturedPanes, capturedFontSize);
                    SyncViewportGeometry(capturedActive, capturedFontSize);
                }
            });
            return () => cancelled = true;
        }, active?.TerminalId, listRev, splitGroup.Count, panelHeight, maximized, showSidebar, showExitedBanner, findOpen, showLinksBar, fontSize, effectiveTheme);

        UseEffect(() =>
        {
            if (active is null || focusRequestRev <= 0 || findOpen || !string.IsNullOrEmpty(renamingId))
                return null;

            bool cancelled = false;
            Reactive.CurrentThreadDispatcher?.Post(() =>
            {
                if (!cancelled)
                    FocusTerminalSurface();
            });
            return () => cancelled = true;
        }, active?.TerminalId, focusRequestRev);

        UseEffect(() =>
        {
            if (string.IsNullOrEmpty(renamingId))
                return null;

            bool cancelled = false;
            Reactive.CurrentThreadDispatcher?.Post(() =>
            {
                if (!cancelled)
                    renameInputRef.Current?.Focus();
            });
            return () => cancelled = true;
        }, renamingId);

        if (instances.Count == 0 || active is null)
        {
            return BuildEmptyState(chrome, terminalTheme);
        }

        var mainChildren = new NodeList(5);
        if (findOpen)
        {
            mainChildren.Add(BuildFindBar(findQuery, findMatchCount, findSelectedIdx, chrome));
        }
        if (showRenameBar)
        {
            mainChildren.Add(BuildInlineRenameBar(renamingDraft, chrome));
        }
        if (showExitedBanner)
        {
            mainChildren.Add(BuildExitedBanner(active, activeState, activeExitCode, chrome));
        }
        if (showLinksBar)
        {
            mainChildren.Add(BuildDetectedLinksBar(detectedLinks, chrome));
        }

        if (isSplit)
        {
            mainChildren.Add(BuildSplitPanesRow(
                splitGroup,
                active.TerminalId,
                terminalTheme,
                fontSize,
                fontFamily,
                cursorStyle,
                cursorBlinking,
                scrollback,
                chrome));
        }
        else
        {
            var terminalViewRest = new AttributeDictionary
            {
                ["style"] = "background:transparent;width:100%;height:100%;flex:1;min-width:0;min-height:0;",
                ["data-terminal-id"] = active.TerminalId,
                ["data-terminal-theme"] = terminalTheme,
                ["data-terminal-font-size"] = fontSize.ToString(CultureInfo.InvariantCulture),
                ["data-terminal-font-family"] = fontFamily,
                ["data-terminal-cursor-style"] = cursorStyle,
                ["data-terminal-cursor-blinking"] = cursorBlinking ? "true" : "false",
                ["data-terminal-scrollback"] = scrollback.ToString(CultureInfo.InvariantCulture),
            };

            var capturedActive = active;
            // Key includes terminalTheme so TerminalView remounts with a fresh TerminalRowCache on theme change
            // (TerminalRowCache does not hash Palette; TerminalView.OnUnmount leaves externally passed Backend alive).
            var terminalView = new TerminalView
            {
                Key = $"{active.TerminalId}:{effectiveTheme}",
                Backend = active.Backend,
                FontSize = fontSize,
                FontFamily = fontFamily,
                LineHeight = TerminalLineHeight,
                CursorBlink = cursorBlinking ? TerminalCursorBlink.On : TerminalCursorBlink.Off,
                Padding = TerminalPadding,
                ShowHeader = false,
                ShowBorder = false,
                FillContainer = true,
                IsFocused = isViewportFocused.Value,
                ImeCompositionText = string.Equals(imePreeditTerminalId, active.TerminalId, StringComparison.Ordinal)
                    ? currentImePreedit
                    : null,
                Class = "bg-transparent",
                Rest = terminalViewRest,
                OnViewportSizeChanged = (cols, rows) => HandleTerminalViewportSizeChanged(capturedActive, cols, rows),
                // Single write channel: TerminalView encodes keyboard/IME input and emits bytes strictly via OnData.
                OnData = bytes => HandleTerminalViewData(capturedActive, bytes),
            };

            var viewport = new Div
            {
                Ref = viewportRef,
                TabIndex = 0,
                Style = $"display:flex;flex:1;min-width:0;min-height:0;width:100%;height:100%;overflow:hidden;padding:8px 12px 4px 14px;background:{chrome.SurfaceBg};outline:none;",
                OnPointerDownCapture = e =>
                {
                    if (e.Button == PointerButtons.Right)
                    {
                        e.PreventDefault();
                        e.StopPropagation();
                        owner.OpenTerminalContextMenuOnUi(capturedActive.TerminalId, e.Position);
                    }
                    else
                    {
                        BeginTerminalSelectionPointerCapture(e);
                    }
                },
                OnPointerUpCapture = EndTerminalSelectionPointerCapture,
                OnPointerCancel = EndTerminalSelectionPointerCapture,
                OnPointerDown = e =>
                {
                    if (e.Button != PointerButtons.Right)
                    {
                        if (e.Button == PointerButtons.Left &&
                            (e.Modifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0 &&
                            TryOpenTerminalLinkAtPointerOnUi(capturedActive, viewportRef.Current, e.Position, fontSize))
                        {
                            e.PreventDefault();
                            e.StopPropagation();
                            return;
                        }
                        FocusTerminalSurface();
                    }
                },
                OnFocusIn = _ =>
                {
                    AttachTerminalImeBridge(capturedActive, fontSize);
                    if (!isViewportFocused.Peek())
                        isViewportFocused.Value = true;
                },
                OnFocusOut = _ =>
                {
                    ClearTerminalImePreeditOnBlur(capturedActive.TerminalId);
                    if (isViewportFocused.Peek())
                        isViewportFocused.Value = false;
                },
                OnKeyDownCapture = e => HandleViewportKeyDownCapture(e, capturedActive),
                OnKeyUpCapture = e => HandleViewportKeyUpCapture(e, capturedActive),
                OnKeyDown = e => HandleViewportKeyDown(e, capturedActive),
                OnWheel = e => HandleViewportWheel(e, capturedActive),
                Children = [terminalView],
            };
            viewport.Attributes["data-slot"] = "terminal-viewport";
            viewport.Attributes["data-terminal-id"] = active.TerminalId;
            viewport.Attributes["aria-label"] = owner.L("terminal.aria", activeTitle);
            mainChildren.Add(viewport);
        }

        var mainColumn = new Div
        {
            Style = $"display:flex;flex-direction:column;flex:1;min-width:0;min-height:0;overflow:hidden;background:{chrome.SurfaceBg};",
            OnKeyDownCapture = HandlePanelShortcutKeyDownCapture,
            Children = mainChildren,
        };
        mainColumn.Attributes["data-slot"] = "terminal-main";

        var rootChildren = new NodeList(3) { mainColumn };
        if (showSidebar)
        {
            rootChildren.Add(BuildSessionSidebar(instances, active.TerminalId, renamingId, renamingDraft, chrome));
        }

        if (ctxMenu is not null)
        {
            // Keep the menu above the panel resize sash, even when clamped near the top edge.
            rootChildren.Add(new Portal
            {
                Key = "terminal-context-menu",
                Children = [BuildContextMenuOverlay(ctxMenu, chrome, terminalTheme)],
            });
        }

        var root = new Div
        {
            Style = $"display:flex;flex-direction:row;flex:1;min-width:0;min-height:0;width:100%;height:100%;overflow:hidden;background:{chrome.SurfaceBg};color:{chrome.Text};",
            Children = rootChildren,
        };
        root.Attributes["data-slot"] = "terminal-panel";
        root.Attributes["data-terminal-theme"] = terminalTheme;
        root.Attributes["data-active-terminal-id"] = active.TerminalId;
        root.Attributes["data-terminal-count"] = instances.Count.ToString(CultureInfo.InvariantCulture);
        root.Attributes["data-terminal-split-count"] = splitGroup.Count.ToString(CultureInfo.InvariantCulture);
        root.Attributes["data-terminal-state"] = activeState.ToString().ToLowerInvariant();
        if (activeExitCode.HasValue)
            root.Attributes["data-exit-code"] = activeExitCode.Value.ToString(CultureInfo.InvariantCulture);
        return root;
    }

    private Node BuildEmptyState(in TerminalChromeColors chrome, string terminalTheme)
    {
        var createBtn = Workbench.ActionButton(
            owner.L("terminal.new"),
            "wb-primary",
            owner.TriggerCreateTerminalSessionFromUi,
            Workbench.Glyph(ArcIcons.Plus, 13),
            new Text(owner.L("terminal.new")));
        createBtn.Style = $"height:22px;padding:0 10px;border-radius:3px;font-size:12px;color:{chrome.PrimaryBtnText};gap:5px;";
        createBtn.Attributes["data-slot"] = "terminal-empty-new";

        var empty = new Div
        {
            Style = $"display:flex;flex-direction:row;align-items:center;gap:10px;flex:1;min-width:0;min-height:0;padding:12px 16px;background:{chrome.SurfaceBg};color:{chrome.TextMuted};font-size:12px;",
            Children =
            [
                Workbench.Glyph(ArcIcons.Terminal, 15),
                new Text(owner.L("terminal.none")),
                createBtn,
            ],
        };
        empty.Attributes["data-slot"] = "terminal-empty";
        empty.Attributes["data-terminal-theme"] = terminalTheme;
        return empty;
    }

    private Node BuildExitedBanner(
        ManagedTerminalInstance instance,
        TerminalSessionState state,
        int? exitCode,
        in TerminalChromeColors chrome)
    {
        var isFailure = state == TerminalSessionState.Faulted || (exitCode.HasValue && exitCode.Value != 0);
        var badgeText = state == TerminalSessionState.Faulted && !exitCode.HasValue
            ? owner.L("terminal.startFailed")
            : owner.L("terminal.exited", (exitCode ?? 0).ToString(CultureInfo.InvariantCulture));

        var badgeStyle = isFailure
            ? $"display:inline-flex;align-items:center;height:18px;padding:0 6px;border-radius:3px;font-size:11px;background:{chrome.ExitFailBg};border:1px solid {chrome.ExitFailBorder};color:{chrome.ExitFailText};flex-shrink:0;"
            : $"display:inline-flex;align-items:center;height:18px;padding:0 6px;border-radius:3px;font-size:11px;background:{chrome.ExitOkBg};border:1px solid {chrome.ExitOkBorder};color:{chrome.ExitOkText};flex-shrink:0;";

        var badge = new Div
        {
            Style = badgeStyle,
            Children = [new Text(badgeText)],
        };
        badge.Attributes["data-slot"] = "terminal-exit-badge";
        if (exitCode.HasValue)
            badge.Attributes["data-exit-code"] = exitCode.Value.ToString(CultureInfo.InvariantCulture);

        var capturedId = instance.TerminalId;
        var restartBtn = Workbench.ActionButton(
            owner.L("terminal.restart"),
            "",
            () => owner.TriggerRestartTerminalFromUi(capturedId),
            Workbench.Glyph(ArcIcons.RotateCw, 12),
            new Text(owner.L("terminal.restartShort")));
        restartBtn.Style = $"height:20px;padding:0 8px;border-radius:3px;background:{chrome.ControlBg};border:1px solid {chrome.ControlBorder};font-size:11px;color:{chrome.ControlText};gap:4px;";
        restartBtn.Attributes["data-slot"] = "terminal-action-restart";

        var bannerChildren = new NodeList
        {
            badge,
            new Text(owner.L("terminal.ended")) { Class = "wb-truncate" },
            new Div { Class = "wb-fill" },
            restartBtn,
        };

        var banner = new Div
        {
            Style = $"display:flex;flex-direction:row;align-items:center;gap:8px;height:26px;flex-shrink:0;padding:0 10px;background:{chrome.BarBg};border-bottom:1px solid {chrome.Border};font-size:12px;color:{chrome.TextMuted};",
            Children = bannerChildren,
        };
        banner.Attributes["data-slot"] = "terminal-exited-banner";
        banner.Attributes["data-terminal-id"] = instance.TerminalId;
        return banner;
    }

    private Node BuildSplitPanesRow(
        IReadOnlyList<ManagedTerminalInstance> panes,
        string activeTerminalId,
        string terminalTheme,
        float fontSize,
        string fontFamily,
        string cursorStyle,
        bool cursorBlinking,
        int scrollback,
        in TerminalChromeColors chrome)
    {
        var groupIds = new string[panes.Count];
        for (int i = 0; i < panes.Count; i++)
            groupIds[i] = panes[i].TerminalId;

        var weights = owner.GetTerminalSplitWeightsOnUi(groupIds);
        int activeDragIdx = draggingSplitDividerIndex.Value;

        var rowChildren = new NodeList(panes.Count * 2 - 1);
        for (int i = 0; i < panes.Count; i++)
        {
            if (i > 0)
            {
                int dividerIdx = i - 1;
                bool isDraggingThis = activeDragIdx == dividerIdx;
                var capturedGroupIds = groupIds;
                var capturedDividerIdx = dividerIdx;

                // CRITICAL: NEVER set role="separator" on terminal split dividers (reserved for editor split sash).
                var divider = new Div
                {
                    Key = $"split-div:{dividerIdx}",
                    Class = isDraggingThis
                        ? "wb-terminal-split-divider wb-terminal-split-divider-active"
                        : "wb-terminal-split-divider",
                    Style = isDraggingThis
                        ? $"width:5px;flex-shrink:0;cursor:col-resize;background:{chrome.SplitActiveAccent};user-select:none;"
                        : $"width:5px;flex-shrink:0;cursor:col-resize;background:transparent;border-left:1px solid {chrome.Border};box-sizing:border-box;user-select:none;",
                    OnPointerDown = e => OnSplitDividerPointerDown(e, capturedGroupIds, capturedDividerIdx),
                    OnPointerMove = OnSplitDividerPointerMove,
                    OnPointerUp = e => OnSplitDividerPointerEnd(e, cancel: false),
                    OnPointerCancel = e => OnSplitDividerPointerEnd(e, cancel: true),
                };
                divider.Attributes["data-slot"] = "terminal-split-divider";
                divider.Attributes["data-divider-index"] = dividerIdx.ToString(CultureInfo.InvariantCulture);
                divider.Attributes["data-dragging"] = isDraggingThis ? "true" : "false";
                divider.Attributes["title"] = owner.L("terminal.dividerTitle");
                rowChildren.Add(divider);
            }

            var pane = panes[i];
            var paneId = pane.TerminalId;
            var paneTitle = pane.Title.Value;
            var paneState = pane.SessionState.Value;
            var paneExitCode = pane.ExitCode.Value;
            bool isPaneActive = string.Equals(paneId, activeTerminalId, StringComparison.Ordinal);

            if (!splitPaneViewportRefs.TryGetValue(paneId, out var paneRef))
            {
                paneRef = new Ref<Element>();
                splitPaneViewportRefs[paneId] = paneRef;
            }

            var headerChildren = new NodeList(4)
            {
                Workbench.Glyph(ArcIcons.Terminal, 11),
                new Text(paneTitle)
                {
                    Class = "wb-truncate",
                    Style = $"font-size:11px;font-weight:{(isPaneActive ? "600" : "400")};color:{(isPaneActive ? chrome.RowActiveText : chrome.TextMuted)};flex:1;min-width:0;",
                },
            };

            if (paneState is TerminalSessionState.Exited or TerminalSessionState.Faulted)
            {
                var codeText = paneExitCode.HasValue ? paneExitCode.Value.ToString(CultureInfo.InvariantCulture) : "!";
                var codeColor = paneState == TerminalSessionState.Faulted || (paneExitCode.HasValue && paneExitCode.Value != 0)
                    ? chrome.SessionBadgeFailText
                    : chrome.SessionBadgeOkText;
                headerChildren.Add(new Div
                {
                    Style = $"font-size:10px;line-height:1;padding:1px 4px;border-radius:2px;background:{chrome.SessionBadgeBg};color:{codeColor};flex-shrink:0;",
                    Children = [new Text(codeText)],
                });
            }

            var capturedPaneId = paneId;
            var closePaneBtn = Workbench.ActionButton(
                owner.L("terminal.closeSplit", paneTitle),
                "wb-close",
                () => owner.TriggerKillTerminalFromUi(capturedPaneId),
                Workbench.Glyph(ArcIcons.X, 11));
            closePaneBtn.Style = "width:16px;height:16px;flex-shrink:0;";
            closePaneBtn.Attributes["data-slot"] = "terminal-split-pane-close";
            closePaneBtn.Attributes["data-terminal-id"] = capturedPaneId;
            headerChildren.Add(closePaneBtn);

            var paneHeader = new Div
            {
                Class = "wb-terminal-split-pane-header",
                Style = $"display:flex;flex-direction:row;align-items:center;height:22px;flex-shrink:0;padding:0 6px 0 8px;gap:5px;background:{chrome.SplitHeaderBg};border-bottom:1px solid {chrome.Border};border-top:2px solid {(isPaneActive ? chrome.SplitActiveAccent : "transparent")};color:{chrome.TextMuted};",
                OnPointerDown = e =>
                {
                    if (e.Button != PointerButtons.Right)
                        owner.SelectTerminalSession(capturedPaneId);
                },
                Children = headerChildren,
            };
            paneHeader.Attributes["data-slot"] = "terminal-split-pane-header";
            paneHeader.Attributes["data-terminal-id"] = capturedPaneId;
            paneHeader.Attributes["data-active"] = isPaneActive ? "true" : "false";

            var terminalViewRest = new AttributeDictionary
            {
                ["style"] = "background:transparent;width:100%;height:100%;flex:1;min-width:0;min-height:0;",
                ["data-terminal-id"] = paneId,
                ["data-terminal-theme"] = terminalTheme,
                ["data-terminal-font-size"] = fontSize.ToString(CultureInfo.InvariantCulture),
                ["data-terminal-font-family"] = fontFamily,
                ["data-terminal-cursor-style"] = cursorStyle,
                ["data-terminal-cursor-blinking"] = cursorBlinking ? "true" : "false",
                ["data-terminal-scrollback"] = scrollback.ToString(CultureInfo.InvariantCulture),
            };

            var capturedPane = pane;
            var terminalView = new TerminalView
            {
                Key = $"{paneId}:{terminalTheme}",
                Backend = pane.Backend,
                FontSize = fontSize,
                FontFamily = fontFamily,
                LineHeight = TerminalLineHeight,
                CursorBlink = cursorBlinking ? TerminalCursorBlink.On : TerminalCursorBlink.Off,
                Padding = TerminalPadding,
                ShowHeader = false,
                ShowBorder = false,
                FillContainer = true,
                IsFocused = isPaneActive && isViewportFocused.Value,
                ImeCompositionText = string.Equals(imePreeditTerminalId, paneId, StringComparison.Ordinal)
                    ? imePreeditText.Peek()
                    : null,
                Class = "bg-transparent",
                Rest = terminalViewRest,
                OnViewportSizeChanged = (cols, rows) => HandleTerminalViewportSizeChanged(capturedPane, cols, rows),
                OnData = bytes => HandleTerminalViewData(capturedPane, bytes),
            };

            var paneViewport = new Div
            {
                Ref = paneRef,
                TabIndex = 0,
                Style = $"display:flex;flex:1;min-width:0;min-height:0;width:100%;height:100%;overflow:hidden;padding:6px 8px 4px 10px;background:{chrome.SurfaceBg};outline:none;",
                OnPointerDownCapture = e =>
                {
                    if (e.Button == PointerButtons.Right)
                    {
                        e.PreventDefault();
                        e.StopPropagation();
                        owner.OpenTerminalContextMenuOnUi(capturedPane.TerminalId, e.Position);
                    }
                    else
                    {
                        if (!string.Equals(owner.ActiveTerminalId, capturedPane.TerminalId, StringComparison.Ordinal))
                            owner.SelectTerminalSession(capturedPane.TerminalId);
                        BeginTerminalSelectionPointerCapture(e);
                    }
                },
                OnPointerUpCapture = EndTerminalSelectionPointerCapture,
                OnPointerCancel = EndTerminalSelectionPointerCapture,
                OnPointerDown = e =>
                {
                    if (e.Button != PointerButtons.Right)
                    {
                        if (e.Button == PointerButtons.Left &&
                            (e.Modifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0 &&
                            TryOpenTerminalLinkAtPointerOnUi(capturedPane, paneRef.Current, e.Position, fontSize))
                        {
                            e.PreventDefault();
                            e.StopPropagation();
                            return;
                        }
                        FocusTerminalSurface(capturedPane.TerminalId);
                    }
                },
                OnFocusIn = _ =>
                {
                    AttachTerminalImeBridge(capturedPane, fontSize);
                    if (!string.Equals(owner.ActiveTerminalId, capturedPane.TerminalId, StringComparison.Ordinal))
                        owner.SelectTerminalSession(capturedPane.TerminalId);
                    if (!isViewportFocused.Peek())
                        isViewportFocused.Value = true;
                },
                OnFocusOut = _ =>
                {
                    ClearTerminalImePreeditOnBlur(capturedPane.TerminalId);
                    if (isViewportFocused.Peek())
                        isViewportFocused.Value = false;
                },
                OnKeyDownCapture = e => HandleViewportKeyDownCapture(e, capturedPane),
                OnKeyUpCapture = e => HandleViewportKeyUpCapture(e, capturedPane),
                OnKeyDown = e => HandleViewportKeyDown(e, capturedPane),
                OnWheel = e => HandleViewportWheel(e, capturedPane),
                Children = [terminalView],
            };
            paneViewport.Attributes["data-slot"] = "terminal-viewport";
            paneViewport.Attributes["data-terminal-id"] = paneId;
            paneViewport.Attributes["data-active"] = isPaneActive ? "true" : "false";
            paneViewport.Attributes["aria-label"] = owner.L("terminal.aria", paneTitle);

            double paneWeight = i < weights.Count ? weights[i] : 1.0 / panes.Count;
            var weightStr = paneWeight.ToString("0.####", CultureInfo.InvariantCulture);
            var paneWrapper = new Div
            {
                Key = $"split-pane:{paneId}",
                Class = isPaneActive ? "wb-terminal-split-pane wb-terminal-split-pane-active" : "wb-terminal-split-pane",
                Style = $"display:flex;flex-direction:column;flex:{weightStr} 1 0px;min-width:0;min-height:0;height:100%;overflow:hidden;background:{chrome.SurfaceBg};",
                Children = [paneHeader, paneViewport],
            };
            paneWrapper.Attributes["data-slot"] = "terminal-split-pane";
            paneWrapper.Attributes["data-terminal-id"] = paneId;
            paneWrapper.Attributes["data-active"] = isPaneActive ? "true" : "false";
            paneWrapper.Attributes["data-split-weight"] = weightStr;
            rowChildren.Add(paneWrapper);
        }

        var splitRow = new Div
        {
            Ref = splitRowRef,
            Class = "wb-terminal-split-row",
            Style = $"display:flex;flex-direction:row;flex:1;min-width:0;min-height:0;width:100%;height:100%;overflow:hidden;background:{chrome.SurfaceBg};",
            Children = rowChildren,
        };
        splitRow.Attributes["data-slot"] = "terminal-split-row";
        splitRow.Attributes["data-pane-count"] = panes.Count.ToString(CultureInfo.InvariantCulture);
        return splitRow;
    }

    private void OnSplitDividerPointerDown(PointerEvent e, string[] groupIds, int dividerIndex)
    {
        if (e.Button != PointerButtons.Left || groupIds.Length < 2 || dividerIndex < 0 || dividerIndex >= groupIds.Length - 1)
            return;

        e.PreventDefault();
        e.StopPropagation();

        long now = Environment.TickCount64;
        if (lastSplitDividerClickIndex == dividerIndex &&
            now - lastSplitDividerClickTicks <= SplitDividerDoubleClickMs)
        {
            lastSplitDividerClickIndex = -1;
            lastSplitDividerClickTicks = 0;
            isSplitDividerPointerActive = false;
            activeSplitDividerIndex = -1;
            draggingSplitDividerIndex.Value = -1;
            owner.ResetTerminalSplitWeightsOnUi(groupIds);
            return;
        }

        lastSplitDividerClickIndex = dividerIndex;
        lastSplitDividerClickTicks = now;

        var currentWeights = owner.GetTerminalSplitWeightsOnUi(groupIds);
        double rowWidth = splitRowRef.Current is { IsAttached: true } rowEl
            ? rowEl.GetBoundingClientRect().Width
            : 0.0;
        if (!double.IsFinite(rowWidth) || rowWidth < 40.0)
            rowWidth = 800.0;

        isSplitDividerPointerActive = true;
        activeSplitDividerIndex = dividerIndex;
        splitDividerPointerId = e.PointerId;
        splitDividerStartX = e.Position.X;
        splitDividerRowWidth = rowWidth;
        splitDividerStartLeftWeight = currentWeights[dividerIndex];
        splitDividerStartRightWeight = currentWeights[dividerIndex + 1];
        splitDividerGroupIds = groupIds;
        draggingSplitDividerIndex.Value = dividerIndex;
        e.CurrentTarget?.SetPointerCapture(e.PointerId);
    }

    private void OnSplitDividerPointerMove(PointerEvent e)
    {
        if (!isSplitDividerPointerActive || e.PointerId != splitDividerPointerId || activeSplitDividerIndex < 0)
            return;

        double deltaFraction = (e.Position.X - splitDividerStartX) / Math.Max(40.0, splitDividerRowWidth);
        owner.SetTerminalSplitPairRatioOnUi(
            splitDividerGroupIds,
            activeSplitDividerIndex,
            splitDividerStartLeftWeight + deltaFraction,
            splitDividerStartRightWeight - deltaFraction);
    }

    private void OnSplitDividerPointerEnd(PointerEvent e, bool cancel)
    {
        if (!isSplitDividerPointerActive || e.PointerId != splitDividerPointerId)
            return;

        if (cancel)
        {
            owner.SetTerminalSplitPairRatioOnUi(
                splitDividerGroupIds,
                activeSplitDividerIndex,
                splitDividerStartLeftWeight,
                splitDividerStartRightWeight);
        }

        isSplitDividerPointerActive = false;
        activeSplitDividerIndex = -1;
        draggingSplitDividerIndex.Value = -1;
        e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
    }

    private void PruneClosedTerminalCaches(IReadOnlyList<ManagedTerminalInstance> liveInstances)
    {
        if (realMetricsReportedIds.Count == 0 &&
            lastSyncedGrids.Count == 0 &&
            splitPaneViewportRefs.Count == 0 &&
            imeBridges.Count == 0 &&
            inputGuards.Count == 0)
        {
            return;
        }

        HashSet<string> liveIds = [with(capacity: liveInstances.Count, comparer: StringComparer.Ordinal)];
        for (int i = 0; i < liveInstances.Count; i++)
            liveIds.Add(liveInstances[i].TerminalId);

        realMetricsReportedIds.RemoveWhere(id => !liveIds.Contains(id));

        if (lastSyncedGrids.Count > 0)
        {
            List<string>? staleGrids = null;
            foreach (var key in lastSyncedGrids.Keys)
            {
                if (!liveIds.Contains(key))
                    (staleGrids ??= []).Add(key);
            }
            if (staleGrids is not null)
            {
                for (int i = 0; i < staleGrids.Count; i++)
                    lastSyncedGrids.Remove(staleGrids[i]);
            }
        }

        if (splitPaneViewportRefs.Count > 0)
        {
            List<string>? staleRefs = null;
            foreach (var key in splitPaneViewportRefs.Keys)
            {
                if (!liveIds.Contains(key))
                    (staleRefs ??= []).Add(key);
            }
            if (staleRefs is not null)
            {
                for (int i = 0; i < staleRefs.Count; i++)
                    splitPaneViewportRefs.Remove(staleRefs[i]);
            }
        }

        if (imeBridges.Count > 0)
        {
            List<string>? staleBridges = null;
            foreach (var key in imeBridges.Keys)
            {
                if (!liveIds.Contains(key))
                    (staleBridges ??= []).Add(key);
            }
            if (staleBridges is not null)
            {
                for (int i = 0; i < staleBridges.Count; i++)
                {
                    if (imeBridges.Remove(staleBridges[i], out var bridge))
                        bridge.Detach();
                }
            }
        }

        if (inputGuards.Count > 0)
        {
            List<string>? staleGuards = null;
            foreach (var key in inputGuards.Keys)
            {
                if (!liveIds.Contains(key))
                    (staleGuards ??= []).Add(key);
            }
            if (staleGuards is not null)
            {
                for (int i = 0; i < staleGuards.Count; i++)
                    inputGuards.Remove(staleGuards[i]);
            }
        }
    }

    private bool TryOpenTerminalLinkAtPointerOnUi(
        ManagedTerminalInstance instance,
        Element? viewportElement,
        Point pointerPosition,
        float fontSize)
    {
        if (viewportElement is not { IsAttached: true })
            return false;

        var rect = viewportElement.GetBoundingClientRect();
        if (!rect.IsFinite || rect.Height <= 0f)
            return false;

        var metrics = CellMetrics.FromFont(fontSize > 0f ? fontSize : TerminalFontSize, TerminalLineHeight);
        double localY = pointerPosition.Y - rect.Y - 8.0;
        if (localY < 0 || metrics.CellHeight <= 0f)
            return false;

        int rowIndex = (int)Math.Floor(localY / metrics.CellHeight);
        var lineText = instance.CaptureRowPlainText(rowIndex);
        if (string.IsNullOrWhiteSpace(lineText))
            return false;

        int colIndex = metrics.CellWidth > 0f
            ? (int)Math.Floor(Math.Max(0.0, pointerPosition.X - rect.X - 10.0) / metrics.CellWidth)
            : -1;

        var webLinks = Workbench.TryParseTerminalWebLinks(lineText);
        if (webLinks.Count > 0)
        {
            TerminalWebLink? matchedWebLink = null;
            if (colIndex >= 0)
            {
                for (int i = 0; i < webLinks.Count; i++)
                {
                    var candidate = webLinks[i];
                    if (colIndex >= candidate.StartIndex && colIndex < candidate.StartIndex + candidate.Length)
                    {
                        matchedWebLink = candidate;
                        break;
                    }
                }
            }

            // Fallback when the row has a single URL (handles wide characters / leading glyphs like "➜  Local: http://...").
            matchedWebLink ??= webLinks.Count == 1 ? webLinks[0] : null;
            if (matchedWebLink is not null)
            {
                owner.OpenExternalUrlOnUi(matchedWebLink.Url);
                return true;
            }
        }

        var wsRoot = !string.IsNullOrWhiteSpace(instance.WorkingDirectory)
            ? instance.WorkingDirectory
            : owner.WorkspaceFolderPath;
        var links = Workbench.TryParseTerminalFileLinks(lineText, wsRoot);
        for (int i = 0; i < links.Count; i++)
        {
            var candidate = links[i];
            if (File.Exists(candidate.ResolvedPath))
            {
                owner.OpenTerminalFileLinkOnUi(candidate);
                return true;
            }
        }

        return false;
    }

    private Node BuildInlineRenameBar(string draft, in TerminalChromeColors chrome)
    {
        var inputAttrs = new AttributeDictionary
        {
            ["data-slot"] = "terminal-rename-input",
            ["aria-label"] = owner.L("terminal.renameAria"),
        };
        var input = new AwA.Arc.Input
        {
            Ref = renameInputRef,
            Size = ControlSize.Small,
            Value = draft,
            Placeholder = owner.L("terminal.renamePlaceholder"),
            ValueChanged = owner.SetRenamingTerminalDraftOnUi,
            OnSubmit = _ => owner.CommitRenameTerminalOnUi(),
            Rest = inputAttrs,
        };

        var confirmBtn = Workbench.ActionButton(
            owner.L("terminal.confirmRename"),
            "wb-tool",
            owner.CommitRenameTerminalOnUi,
            Workbench.Glyph(ArcIcons.Check, 13));
        confirmBtn.Style = "width:22px;height:22px;";
        confirmBtn.Attributes["data-slot"] = "terminal-rename-confirm";

        var cancelBtn = Workbench.ActionButton(
            owner.L("terminal.cancelRename"),
            "wb-tool",
            owner.CancelRenameTerminalOnUi,
            Workbench.Glyph(ArcIcons.X, 13));
        cancelBtn.Style = "width:22px;height:22px;";
        cancelBtn.Attributes["data-slot"] = "terminal-rename-cancel";

        var bar = new Div
        {
            Key = "terminal-rename-bar",
            Style = $"display:flex;flex-direction:row;align-items:center;gap:6px;height:28px;flex-shrink:0;padding:0 8px;background:{chrome.BarBg};border-bottom:1px solid {chrome.Border};color:{chrome.Text};",
            OnKeyDownCapture = e =>
            {
                if (e.PhysicalKey == PhysicalKey.Escape)
                {
                    e.PreventDefault();
                    e.StopPropagation();
                    owner.CancelRenameTerminalOnUi();
                    FocusTerminalSurface();
                }
            },
            Children =
            [
                Workbench.Glyph(ArcIcons.Pencil, 13),
                new Text(owner.L("terminal.renameAria")) { Style = $"font-size:11px;color:{chrome.TextMuted};flex-shrink:0;" },
                new Div { Style = "width:220px;max-width:45%;min-width:120px;", Children = [input] },
                confirmBtn,
                cancelBtn,
                new Div { Class = "wb-fill" },
            ],
        };
        bar.Attributes["data-slot"] = "terminal-rename-bar";
        return bar;
    }

    private Node BuildContextMenuOverlay(
        TerminalContextMenuRequest ctxMenu,
        in TerminalChromeColors chrome,
        string terminalTheme)
    {
        var rootRect = owner.Root?.RootElement?.GetBoundingClientRect();
        double viewWidth = rootRect is { Width: > 0 } r1 ? r1.Width : 1360;
        double viewHeight = rootRect is { Height: > 0 } r2 ? r2.Height : 814;
        const double menuWidth = 204;
        const double estimatedHeight = 250;
        double left = Math.Clamp(ctxMenu.Position.X, 6, Math.Max(6, viewWidth - menuWidth - 8));
        double top = Math.Clamp(ctxMenu.Position.Y, 6, Math.Max(6, viewHeight - estimatedHeight - 8));

        var capturedTerminalId = ctxMenu.TerminalId;
        bool canSplit = owner.CanSplitTerminalOnUi(capturedTerminalId);

        var sepStyle = $"height:1px;margin:3px 6px;background:{chrome.MenuSep};flex-shrink:0;";
        var menuItems = new NodeList(12)
        {
            BuildContextMenuItem(
                label: owner.L("terminal.copy"),
                slot: "terminal-ctx-copy",
                icon: ArcIcons.Copy,
                chrome: chrome,
                disabled: false,
                onClick: () =>
                {
                    owner.CopyTerminalSelectionOnUi(capturedTerminalId);
                    owner.CloseTerminalContextMenuOnUi();
                }),
            BuildContextMenuItem(
                label: owner.L("terminal.paste"),
                slot: "terminal-ctx-paste",
                icon: ArcIcons.ClipboardPaste,
                chrome: chrome,
                disabled: false,
                onClick: () =>
                {
                    owner.CloseTerminalContextMenuOnUi();
                    owner.TriggerPasteIntoTerminalFromUi(capturedTerminalId);
                }),
            BuildContextMenuItem(
                label: owner.L("terminal.selectAll"),
                slot: "terminal-ctx-select-all",
                icon: ArcIcons.TextSelect,
                chrome: chrome,
                disabled: false,
                onClick: () =>
                {
                    owner.SelectAllTerminalOnUi(capturedTerminalId);
                    owner.CloseTerminalContextMenuOnUi();
                }),
            new Div { Class = "wb-ctx-sep", Style = sepStyle },
            BuildContextMenuItem(
                label: owner.L("terminal.split"),
                slot: "terminal-ctx-split",
                icon: ArcIcons.Columns2,
                chrome: chrome,
                disabled: !canSplit,
                onClick: () =>
                {
                    owner.CloseTerminalContextMenuOnUi();
                    owner.TriggerSplitTerminalFromUi(capturedTerminalId);
                }),
            BuildContextMenuItem(
                label: owner.L("terminal.renameMenu"),
                slot: "terminal-ctx-rename",
                icon: ArcIcons.Pencil,
                chrome: chrome,
                disabled: false,
                onClick: () => owner.BeginRenameTerminalOnUi(capturedTerminalId)),
            BuildContextMenuItem(
                label: owner.L("terminal.clear"),
                slot: "terminal-ctx-clear",
                icon: ArcIcons.Eraser,
                chrome: chrome,
                disabled: false,
                onClick: () =>
                {
                    owner.SelectTerminalSession(capturedTerminalId);
                    owner.ClearActiveTerminalOnUi();
                    owner.CloseTerminalContextMenuOnUi();
                }),
            BuildContextMenuItem(
                label: owner.L("terminal.findMenu"),
                slot: "terminal-ctx-find",
                icon: ArcIcons.Search,
                chrome: chrome,
                disabled: false,
                onClick: () =>
                {
                    owner.SelectTerminalSession(capturedTerminalId);
                    owner.CloseTerminalContextMenuOnUi();
                    owner.OpenTerminalFindOnUi();
                }),
            new Div { Class = "wb-ctx-sep", Style = sepStyle },
            BuildContextMenuItem(
                label: owner.L("terminal.kill"),
                slot: "terminal-ctx-kill",
                icon: ArcIcons.Trash2,
                chrome: chrome,
                disabled: false,
                onClick: () =>
                {
                    owner.CloseTerminalContextMenuOnUi();
                    owner.TriggerKillTerminalFromUi(capturedTerminalId);
                }),
        };

        var menu = new Div
        {
            Ref = contextMenuRef,
            TabIndex = 0,
            Class = "wb-ctx-menu wb-terminal-ctx-menu",
            Style = string.Create(
                CultureInfo.InvariantCulture,
                $"position:fixed;left:{left:0.#}px;top:{top:0.#}px;z-index:81;min-width:196px;padding:4px;background:{chrome.MenuBg};border:1px solid {chrome.MenuBorder};border-radius:4px;box-shadow:{chrome.MenuShadow};color:{chrome.MenuItemText};display:flex;flex-direction:column;gap:1px;outline:none;"),
            OnClick = e => e.StopPropagation(),
            OnPointerDown = e => e.StopPropagation(),
            Children = menuItems,
        };
        menu.Attributes["data-slot"] = "terminal-context-menu";
        menu.Attributes["role"] = "menu";
        menu.Attributes["data-terminal-id"] = capturedTerminalId;
        menu.Attributes["data-terminal-theme"] = terminalTheme;

        var overlay = new Div
        {
            Key = "terminal-ctx-overlay",
            Class = "wb-ctx-overlay wb-terminal-ctx-overlay",
            Style = "position:fixed;inset:0;z-index:80;background:transparent;pointer-events:auto;",
            OnClick = _ => owner.CloseTerminalContextMenuOnUi(),
            OnPointerDown = e =>
            {
                e.PreventDefault();
                e.StopPropagation();
                owner.CloseTerminalContextMenuOnUi();
            },
            OnKeyDownCapture = e =>
            {
                if (e.PhysicalKey == PhysicalKey.Escape)
                {
                    e.PreventDefault();
                    e.StopPropagation();
                    owner.CloseTerminalContextMenuOnUi();
                    FocusTerminalSurface();
                }
            },
            Children = [menu],
        };
        overlay.Attributes["data-slot"] = "terminal-context-menu-overlay";
        return overlay;
    }

    private static Button BuildContextMenuItem(
        string label,
        string slot,
        AwAUI.Svg.SvgDocument icon,
        in TerminalChromeColors chrome,
        bool disabled,
        Action onClick)
    {
        var btn = new Button
        {
            Class = disabled ? "wb-button wb-ctx-item wb-ctx-item-disabled" : "wb-button wb-ctx-item",
            Disabled = disabled,
            Style = disabled
                ? $"height:24px;padding:0 10px;border-radius:3px;font-size:12px;color:{chrome.TextSubtle};opacity:0.55;display:flex;flex-direction:row;align-items:center;gap:8px;width:100%;justify-content:flex-start;cursor:default;"
                : $"height:24px;padding:0 10px;border-radius:3px;font-size:12px;color:{chrome.MenuItemText};display:flex;flex-direction:row;align-items:center;gap:8px;width:100%;justify-content:flex-start;",
            OnClick = e =>
            {
                e.StopPropagation();
                if (!disabled)
                    onClick();
            },
            Children =
            [
                Workbench.Glyph(icon, 13),
                new Text(label) { Class = "wb-ctx-label" },
            ],
        };
        btn.Attributes["type"] = "button";
        btn.Attributes["role"] = "menuitem";
        btn.Attributes["data-slot"] = slot;
        btn.Attributes["aria-label"] = label;
        if (disabled)
            btn.Attributes["aria-disabled"] = "true";
        return btn;
    }

    private Node BuildSessionSidebar(
        IReadOnlyList<ManagedTerminalInstance> instances,
        string activeId,
        string? renamingId,
        string renamingDraft,
        in TerminalChromeColors chrome)
    {
        Dictionary<string, ManagedTerminalInstance> instanceById = [with(capacity: instances.Count, comparer: StringComparer.Ordinal)];
        for (int i = 0; i < instances.Count; i++)
            instanceById[instances[i].TerminalId] = instances[i];

        var splitGroups = owner.TerminalSplitGroupsState.Value;
        List<(ManagedTerminalInstance Instance, int GroupIndex, int PosInGroup, int GroupCount)> orderedEntries = [with(capacity: instances.Count)];
        HashSet<string> placedIds = [with(capacity: instances.Count, comparer: StringComparer.Ordinal)];

        int visualGroupIndex = 0;
        for (int g = 0; g < splitGroups.Count; g++)
        {
            var group = splitGroups[g];
            List<ManagedTerminalInstance> resolved = [with(capacity: group.Count)];
            for (int p = 0; p < group.Count; p++)
            {
                if (instanceById.TryGetValue(group[p], out var inst) && placedIds.Add(inst.TerminalId))
                    resolved.Add(inst);
            }
            if (resolved.Count == 0)
                continue;

            for (int p = 0; p < resolved.Count; p++)
                orderedEntries.Add((resolved[p], visualGroupIndex, p, resolved.Count));
            visualGroupIndex++;
        }

        for (int i = 0; i < instances.Count; i++)
        {
            var inst = instances[i];
            if (placedIds.Add(inst.TerminalId))
                orderedEntries.Add((inst, visualGroupIndex++, 0, 1));
        }

        var rows = new NodeList(orderedEntries.Count);
        for (int i = 0; i < orderedEntries.Count; i++)
        {
            var (inst, groupIdx, posInGroup, groupCount) = orderedEntries[i];
            var title = inst.Title.Value;
            var state = inst.SessionState.Value;
            var exitCode = inst.ExitCode.Value;
            bool isActive = string.Equals(inst.TerminalId, activeId, StringComparison.Ordinal);
            bool isRenaming = string.Equals(inst.TerminalId, renamingId, StringComparison.Ordinal);
            bool isInSplitGroup = groupCount >= 2;
            string splitPos = !isInSplitGroup
                ? "single"
                : posInGroup == 0
                    ? "first"
                    : posInGroup == groupCount - 1
                        ? "last"
                        : "middle";
            var capturedId = inst.TerminalId;

            if (isRenaming)
            {
                var renameAttrs = new AttributeDictionary
                {
                    ["data-slot"] = "terminal-rename-input",
                    ["aria-label"] = owner.L("terminal.renameAria"),
                };
                var renameInput = new AwA.Arc.Input
                {
                    Ref = renameInputRef,
                    Size = ControlSize.Small,
                    Value = renamingDraft,
                    Placeholder = owner.L("terminal.namePlaceholder"),
                    ValueChanged = owner.SetRenamingTerminalDraftOnUi,
                    OnSubmit = _ => owner.CommitRenameTerminalOnUi(),
                    Rest = renameAttrs,
                };

                var confirmBtn = Workbench.ActionButton(
                    owner.L("terminal.confirmRename"),
                    "wb-close",
                    owner.CommitRenameTerminalOnUi,
                    Workbench.Glyph(ArcIcons.Check, 11));
                confirmBtn.Style = "width:18px;height:18px;flex-shrink:0;";
                confirmBtn.Attributes["data-slot"] = "terminal-rename-confirm";

                var renameRow = new Div
                {
                    Key = capturedId,
                    Class = "wb-terminal-session-row wb-terminal-session-row-active",
                    Style = $"display:flex;flex-direction:row;align-items:center;height:24px;flex-shrink:0;gap:2px;padding:0 3px;background:{chrome.RowActiveBg};color:{chrome.RowActiveText};",
                    OnKeyDownCapture = e =>
                    {
                        if (e.PhysicalKey == PhysicalKey.Escape)
                        {
                            e.PreventDefault();
                            e.StopPropagation();
                            owner.CancelRenameTerminalOnUi();
                        }
                    },
                    Children =
                    [
                        new Div { Style = "flex:1;min-width:0;", Children = [renameInput] },
                        confirmBtn,
                    ],
                };
                renameRow.Attributes["data-slot"] = "terminal-session-row";
                renameRow.Attributes["data-terminal-id"] = capturedId;
                renameRow.Attributes["data-active"] = isActive ? "true" : "false";
                renameRow.Attributes["data-split"] = isInSplitGroup ? "true" : "false";
                renameRow.Attributes["data-split-group"] = groupIdx.ToString(CultureInfo.InvariantCulture);
                renameRow.Attributes["data-split-position"] = splitPos;
                renameRow.Attributes["data-renaming"] = "true";
                rows.Add(renameRow);
                continue;
            }

            var selectChildren = new NodeList(4);
            if (isInSplitGroup)
            {
                var treeDoc = splitPos switch
                {
                    "first" => SplitTreeTopGlyph,
                    "last" => SplitTreeBottomGlyph,
                    _ => SplitTreeMiddleGlyph,
                };
                var connector = new AwAUI.UI.Svg(treeDoc)
                {
                    Style = $"width:10px;height:22px;flex-shrink:0;pointer-events:none;color:{chrome.TextSubtle};",
                };
                connector.Attributes["data-slot"] = "terminal-split-connector";
                selectChildren.Add(connector);
            }

            selectChildren.Add(Workbench.Glyph(ArcIcons.Terminal, 13));
            selectChildren.Add(new Text(title) { Class = "wb-truncate" });

            if (state is TerminalSessionState.Exited or TerminalSessionState.Faulted)
            {
                var statusText = exitCode.HasValue
                    ? exitCode.Value.ToString(CultureInfo.InvariantCulture)
                    : "!";
                var statusColor = state == TerminalSessionState.Faulted || (exitCode.HasValue && exitCode.Value != 0)
                    ? chrome.SessionBadgeFailText
                    : chrome.SessionBadgeOkText;
                var statusBadge = new Div
                {
                    Style = $"font-size:10px;line-height:1;padding:1px 4px;border-radius:2px;background:{chrome.SessionBadgeBg};color:{statusColor};flex-shrink:0;margin-left:auto;",
                    Children = [new Text(statusText)],
                };
                statusBadge.Attributes["data-slot"] = "terminal-session-exit-badge";
                if (exitCode.HasValue)
                    statusBadge.Attributes["data-exit-code"] = exitCode.Value.ToString(CultureInfo.InvariantCulture);
                selectChildren.Add(statusBadge);
            }

            var selectBtn = new Button
            {
                Class = "wb-button",
                Style = isInSplitGroup
                    ? "flex:1;min-width:0;height:22px;padding:0 2px 0 4px;gap:4px;font-size:12px;background:transparent;color:inherit;"
                    : "flex:1;min-width:0;height:22px;padding:0 4px 0 8px;gap:5px;font-size:12px;background:transparent;color:inherit;",
                OnClick = _ => owner.SelectTerminalSession(capturedId),
                Children = selectChildren,
            };
            selectBtn.Attributes["type"] = "button";
            selectBtn.Attributes["title"] = $"{title} ({inst.WorkingDirectory})";
            selectBtn.Attributes["aria-label"] = owner.L("terminal.switchTo", title);
            selectBtn.Attributes["aria-selected"] = isActive ? "true" : "false";
            selectBtn.Attributes["data-slot"] = "terminal-session-select";
            selectBtn.Attributes["data-terminal-id"] = capturedId;

            var rowChildren = new NodeList(3) { selectBtn };
            if (isActive && owner.CanSplitTerminalOnUi(capturedId))
            {
                var rowSplitBtn = Workbench.ActionButton(
                    owner.L("terminal.split"),
                    "wb-close",
                    () => owner.TriggerSplitTerminalFromUi(capturedId),
                    Workbench.Glyph(ArcIcons.Columns2, 12));
                rowSplitBtn.Style = "width:18px;height:18px;flex-shrink:0;";
                rowSplitBtn.Attributes["data-slot"] = "terminal-session-split";
                rowSplitBtn.Attributes["data-terminal-id"] = capturedId;
                rowChildren.Add(rowSplitBtn);
            }

            var closeBtn = Workbench.ActionButton(
                owner.L("terminal.close", title),
                "wb-close",
                () => owner.TriggerKillTerminalFromUi(capturedId),
                Workbench.Glyph(ArcIcons.Trash2, 12));
            closeBtn.Style = "width:18px;height:18px;flex-shrink:0;margin-right:3px;";
            closeBtn.Attributes["data-slot"] = "terminal-session-close";
            closeBtn.Attributes["data-terminal-id"] = capturedId;
            rowChildren.Add(closeBtn);

            var rowBg = isActive
                ? $"background:{chrome.RowActiveBg};color:{chrome.RowActiveText};"
                : $"color:{chrome.Text};";
            var row = new Div
            {
                Key = capturedId,
                Class = isActive ? "wb-terminal-session-row wb-terminal-session-row-active" : "wb-terminal-session-row",
                Style = $"display:flex;flex-direction:row;align-items:center;height:22px;flex-shrink:0;gap:2px;{rowBg}",
                OnPointerDownCapture = e =>
                {
                    if (e.Button == PointerButtons.Right)
                    {
                        e.PreventDefault();
                        e.StopPropagation();
                        owner.OpenTerminalContextMenuOnUi(capturedId, e.Position);
                    }
                },
                Children = rowChildren,
            };
            row.Attributes["data-slot"] = "terminal-session-row";
            row.Attributes["data-terminal-id"] = capturedId;
            row.Attributes["data-active"] = isActive ? "true" : "false";
            row.Attributes["data-split"] = isInSplitGroup ? "true" : "false";
            row.Attributes["data-split-group"] = groupIdx.ToString(CultureInfo.InvariantCulture);
            row.Attributes["data-split-position"] = splitPos;
            row.Attributes["data-state"] = state.ToString().ToLowerInvariant();
            rows.Add(row);
        }

        var sidebar = new Div
        {
            Style = $"width:140px;flex-shrink:0;display:flex;flex-direction:column;background:{chrome.ChromeBg};border-left:1px solid {chrome.Border};overflow-y:auto;overflow-x:hidden;padding:4px 0;gap:0;",
            Children = rows,
        };
        sidebar.Attributes["data-slot"] = "terminal-session-list";
        return sidebar;
    }

    private Node BuildFindBar(string query, int matchCount, int selectedIndex, in TerminalChromeColors chrome)
    {
        var countLabel = string.IsNullOrEmpty(query)
            ? string.Empty
            : matchCount > 0 && selectedIndex >= 0
                ? string.Create(CultureInfo.InvariantCulture, $"{selectedIndex + 1} / {matchCount}")
                : "0 / 0";

        var inputAttrs = new AttributeDictionary
        {
            ["data-slot"] = "terminal-find-input",
            ["aria-label"] = owner.L("terminal.findAria"),
        };
        var input = new AwA.Arc.Input
        {
            Ref = findInputRef,
            Size = ControlSize.Small,
            Value = query,
            Placeholder = owner.L("terminal.findPlaceholder"),
            ValueChanged = owner.SetTerminalFindQueryOnUi,
            OnSubmit = _ => owner.FindNextTerminalMatchOnUi(),
            Rest = inputAttrs,
        };

        var countText = new Text(countLabel)
        {
            Style = matchCount == 0 && !string.IsNullOrEmpty(query)
                ? $"font-size:11px;color:{chrome.FindNoMatchText};min-width:42px;text-align:center;flex-shrink:0;"
                : $"font-size:11px;color:{chrome.Text};min-width:42px;text-align:center;flex-shrink:0;",
        };
        countText.Attributes["data-slot"] = "terminal-find-count";

        var prevBtn = Workbench.ActionButton(
            owner.L("terminal.previousMatch"),
            "wb-tool",
            owner.FindPreviousTerminalMatchOnUi,
            Workbench.Glyph(ArcIcons.ArrowUp, 13));
        prevBtn.Style = "width:22px;height:22px;";
        prevBtn.Attributes["data-slot"] = "terminal-find-prev";

        var nextBtn = Workbench.ActionButton(
            owner.L("terminal.nextMatch"),
            "wb-tool",
            owner.FindNextTerminalMatchOnUi,
            Workbench.Glyph(ArcIcons.ArrowDown, 13));
        nextBtn.Style = "width:22px;height:22px;";
        nextBtn.Attributes["data-slot"] = "terminal-find-next";

        var closeBtn = Workbench.ActionButton(
            owner.L("terminal.closeFind"),
            "wb-tool",
            () =>
            {
                owner.CloseTerminalFindOnUi();
                FocusTerminalSurface();
            },
            Workbench.Glyph(ArcIcons.X, 13));
        closeBtn.Style = "width:22px;height:22px;";
        closeBtn.Attributes["data-slot"] = "terminal-find-close";

        var bar = new Div
        {
            Key = "terminal-find-bar",
            Style = $"display:flex;flex-direction:row;align-items:center;gap:4px;height:28px;flex-shrink:0;padding:0 8px;background:{chrome.BarBg};border-bottom:1px solid {chrome.Border};color:{chrome.Text};",
            OnKeyDownCapture = e =>
            {
                if (e.PhysicalKey == PhysicalKey.Escape)
                {
                    e.PreventDefault();
                    e.StopPropagation();
                    owner.CloseTerminalFindOnUi();
                    FocusTerminalSurface();
                }
            },
            Children =
            [
                Workbench.Glyph(ArcIcons.Search, 13),
                new Div { Style = "width:220px;max-width:45%;min-width:120px;", Children = [input] },
                countText,
                prevBtn,
                nextBtn,
                new Div { Class = "wb-fill" },
                closeBtn,
            ],
        };
        bar.Attributes["data-slot"] = "terminal-find-bar";
        bar.Attributes["data-match-count"] = matchCount.ToString(CultureInfo.InvariantCulture);
        return bar;
    }

    private Node BuildDetectedLinksBar(IReadOnlyList<TerminalFileLink> links, in TerminalChromeColors chrome)
    {
        var items = new NodeList(links.Count + 1)
        {
            Workbench.Glyph(ArcIcons.Link, 12),
        };

        for (int i = 0; i < links.Count; i++)
        {
            var link = links[i];
            var capturedLink = link;

            var linkBtn = Workbench.ActionButton(
                owner.L("terminal.gotoLink", link.ResolvedPath, link.Line, link.Column),
                "wb-button",
                () => owner.OpenTerminalFileLinkOnUi(capturedLink),
                new Text(link.DisplayText) { Style = $"text-decoration:underline;font-family:{owner.ResolveTerminalFontFamilyOnUi()};font-size:11px;color:{chrome.LinkText};" });
            linkBtn.Key = $"tlink:{link.ResolvedPath}:{link.Line}:{link.Column}";
            linkBtn.Style = $"height:18px;padding:0 6px;border-radius:3px;background:{chrome.LinkBg};border:1px solid {chrome.LinkBorder};flex-shrink:0;";
            linkBtn.Attributes["data-slot"] = "terminal-file-link";
            linkBtn.Attributes["data-path"] = link.ResolvedPath;
            linkBtn.Attributes["data-line"] = link.Line.ToString(CultureInfo.InvariantCulture);
            linkBtn.Attributes["data-column"] = link.Column.ToString(CultureInfo.InvariantCulture);
            items.Add(linkBtn);
        }

        var bar = new Div
        {
            Key = "terminal-links-bar",
            Style = $"display:flex;flex-direction:row;align-items:center;gap:6px;height:24px;flex-shrink:0;padding:0 10px;background:{chrome.LinksBarBg};border-bottom:1px solid {chrome.Border};overflow-x:auto;overflow-y:hidden;color:{chrome.TextSubtle};",
            Children = items,
        };
        bar.Attributes["data-slot"] = "terminal-links-bar";
        return bar;
    }

    private void HandlePanelShortcutKeyDownCapture(KeyEvent e)
    {
        if (e.DefaultPrevented)
            return;

        if (e.PhysicalKey == PhysicalKey.Escape && owner.ActiveTerminalContextMenu is not null)
        {
            e.PreventDefault();
            e.StopPropagation();
            owner.CloseTerminalContextMenuOnUi();
            FocusTerminalSurface();
            return;
        }

        var primaryMod = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (e.PhysicalKey == PhysicalKey.KeyF &&
            (e.Modifiers & primaryMod) != 0 &&
            (e.Modifiers & KeyModifiers.Alt) == 0 &&
            (e.Modifiers & KeyModifiers.Shift) == 0)
        {
            e.PreventDefault();
            e.StopPropagation();
            owner.OpenTerminalFindOnUi();
            findInputRef.Current?.Focus();
        }
    }

    private void HandleViewportKeyDownCapture(KeyEvent e, ManagedTerminalInstance pane)
    {
        HandlePanelShortcutKeyDownCapture(e);
        if (e.DefaultPrevented || !IsTerminalInputTarget(e.Target))
            return;

        // Bare modifier / lock / dead / IME-process keys must never be encoded into Win32 Input Mode
        // CSI sequences (e.g. VK_LSHIFT=160 -> "\x1b[160;42;0;1;16;1_"), which Windows PowerShell /
        // PSReadLine misinterprets as stray '@' characters.
        if (IsBareModifierKey(e))
        {
            e.PreventDefault();
            e.StopPropagation();
            return;
        }

        if (e.Target is { } target)
        {
            // Suppress raw KeyDown delivery during active IME composition for both AwAUI.Arc.Terminal's
            // built-in TerminalTextInputClient and our fallback TerminalSurfaceImeBridge.
            if (IsTerminalImeComposing(target))
            {
                e.PreventDefault();
                e.StopPropagation();
                return;
            }

            // When the OS platform TextInputMethod is bound to the terminal surface, plain printable
            // keys (including shifted symbols and digits) are committed via WM_CHAR / insertText /
            // GtkIMContext. Deferring KeyDown here prevents double-echo when Windows ConPTY enables
            // Win32 Input Mode (?9001h) or when KeyDown carries e.Text / code-style key names.
            if (ShouldDeferPrintableKeyToTextInput(e, target, pane.Backend.InputModes))
            {
                e.PreventDefault();
                e.StopPropagation();
            }
        }
    }

    private void HandleViewportKeyUpCapture(KeyEvent e, ManagedTerminalInstance pane)
    {
        if (e.DefaultPrevented || !IsTerminalInputTarget(e.Target))
            return;

        if (IsBareModifierKey(e))
        {
            e.PreventDefault();
            e.StopPropagation();
            return;
        }

        if (e.Target is { } target)
        {
            if (IsTerminalImeComposing(target))
            {
                e.PreventDefault();
                e.StopPropagation();
                return;
            }

            if (pane.Backend.InputModes.Win32InputMode &&
                ShouldDeferPrintableKeyToTextInput(e, target, pane.Backend.InputModes))
            {
                e.PreventDefault();
                e.StopPropagation();
            }
        }
    }

    internal static bool IsTerminalInputTarget(Element? target)
    {
        if (target is null)
            return false;

        var slot = target.GetAttribute("data-slot");
        return string.Equals(slot, "arc-terminal-surface", StringComparison.Ordinal) ||
               string.Equals(slot, "terminal-viewport", StringComparison.Ordinal);
    }

    internal static bool IsTerminalImeComposing(Element target)
    {
        if (target.CustomTextInputClient is TerminalSurfaceImeBridge bridge && bridge.IsComposing)
            return true;

        return target.CustomTextInputClient?.Composition is not null;
    }

    internal static bool IsPlatformTextInputActive(Element target) =>
        target.Root?.Input.TextInputMethod is not null &&
        ReferenceEquals(target.Root.Input.ActiveTextInputElement, target);

    internal static bool IsBareModifierKey(KeyEvent e)
    {
        if (!string.IsNullOrEmpty(e.Text))
            return false;

        if (PhysicalKeys.IsModifier(e.PhysicalKey) ||
            e.PhysicalKey is PhysicalKey.CapsLock or PhysicalKey.NumLock or PhysicalKey.ScrollLock)
        {
            return true;
        }

        return IsModifierOrNonTextKeyName(e.Key);
    }

    internal static bool IsModifierOrNonTextKeyName(string? key) => key switch
    {
        "Shift" or "ShiftLeft" or "ShiftRight" => true,
        "Control" or "ControlLeft" or "ControlRight" => true,
        "Alt" or "AltLeft" or "AltRight" or "AltGraph" => true,
        "Meta" or "MetaLeft" or "MetaRight" or "Super" or "SuperLeft" or "SuperRight" => true,
        "CapsLock" or "NumLock" or "ScrollLock" => true,
        "Process" or "Dead" => true,
        _ => false,
    };

    internal static bool IsPlainPrintableKeyEvent(KeyEvent e)
    {
        if ((e.Modifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) != 0)
            return false;

        if (IsBareModifierKey(e))
            return false;

        if (IsPrintableText(e.Text))
            return true;

        if (!string.IsNullOrEmpty(e.Key))
        {
            if (e.Key.Length == 1 && !char.IsControl(e.Key[0]))
                return true;

            if (string.Equals(e.Key, "Space", StringComparison.Ordinal))
                return true;
        }

        return IsAlwaysPrintablePhysicalKey(e.PhysicalKey);
    }

    internal static bool ShouldDeferPrintableKeyToTextInput(
        KeyEvent e,
        Element target,
        TerminalInputModeState inputModes)
    {
        if (!IsPlatformTextInputActive(target) || !IsPlainPrintableKeyEvent(e))
            return false;

        // Under Windows ConPTY Win32 Input Mode (?9001h), Windows still delivers WM_CHAR to the active
        // ITextInputClient, so deferring plain printable keys eliminates double-echo while preserving
        // full Win32 CSI encoding for control combos, navigation, function keys, Enter, Tab, and Backspace.
        if (inputModes.Win32InputMode)
            return true;

        // Outside Win32 Input Mode, preserve Kitty ReportEventTypes/ReportAllKeysAsEscapeCodes when requested.
        const KittyKeyboardFlags RawKittyKeyFlags =
            KittyKeyboardFlags.ReportEventTypes | KittyKeyboardFlags.ReportAllKeysAsEscapeCodes;
        return (inputModes.KittyKeyboard & RawKittyKeyFlags) == 0;
    }

    private static bool IsPrintableText(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        for (int i = 0; i < text.Length; i++)
        {
            if (char.IsControl(text[i]))
                return false;
        }

        return true;
    }

    private static bool IsAlwaysPrintablePhysicalKey(PhysicalKey key) => key switch
    {
        >= PhysicalKey.KeyA and <= PhysicalKey.KeyZ => true,
        >= PhysicalKey.Digit0 and <= PhysicalKey.Digit9 => true,
        PhysicalKey.Space => true,
        >= PhysicalKey.Minus and <= PhysicalKey.Slash => true,
        PhysicalKey.IntlBackslash or PhysicalKey.IntlRo or PhysicalKey.IntlYen => true,
        _ => false,
    };

    private Element? ResolveViewportElement(string? terminalId = null)
    {
        var targetId = terminalId ?? activeRenderedTerminalId ?? owner.ActiveTerminalId;
        if (activeRenderedIsSplit &&
            !string.IsNullOrEmpty(targetId) &&
            splitPaneViewportRefs.TryGetValue(targetId, out var paneRef) &&
            paneRef.Current is { IsAttached: true } paneEl)
        {
            return paneEl;
        }

        return viewportRef.Current is { IsAttached: true } singleEl ? singleEl : null;
    }

    private void FocusTerminalSurface(string? terminalId = null)
    {
        if (ResolveViewportElement(terminalId) is not { IsAttached: true } viewportEl)
            return;

        var targetId = terminalId ?? activeRenderedTerminalId ?? owner.ActiveTerminalId;
        if (!string.IsNullOrEmpty(targetId))
        {
            var instances = owner.GetTerminalInstancesSnapshot();
            for (int i = 0; i < instances.Count; i++)
            {
                if (string.Equals(instances[i].TerminalId, targetId, StringComparison.Ordinal))
                {
                    AttachTerminalImeBridge(instances[i], owner.ResolveTerminalFontSizeOnUi());
                    break;
                }
            }
        }

        var surfaceEl = FindDescendantBySlot(viewportEl, "arc-terminal-surface");
        if (surfaceEl is { IsAttached: true })
        {
            surfaceEl.Focus();
        }
        else
        {
            viewportEl.Focus();
        }

        if (!isViewportFocused.Peek())
            isViewportFocused.Value = true;
    }

    private TerminalInputGuard GetOrCreateInputGuard(string terminalId)
    {
        if (!inputGuards.TryGetValue(terminalId, out var guard))
        {
            guard = new TerminalInputGuard();
            inputGuards[terminalId] = guard;
        }
        return guard;
    }

    private void HandleTerminalViewData(ManagedTerminalInstance pane, byte[] bytes)
    {
        if (bytes is null || bytes.Length == 0)
            return;

        if (imeBridges.TryGetValue(pane.TerminalId, out var bridge))
        {
            if (!bridge.AcceptDirectTerminalData(bytes))
                return;
        }
        else if (!GetOrCreateInputGuard(pane.TerminalId).FilterTerminalViewData(bytes))
        {
            return;
        }

        pane.EnqueueRawInput(bytes);
    }

    private void AttachTerminalImeBridges(IReadOnlyList<ManagedTerminalInstance> panes, float fontSize)
    {
        for (int i = 0; i < panes.Count; i++)
            AttachTerminalImeBridge(panes[i], fontSize);
    }

    private void AttachTerminalImeBridge(ManagedTerminalInstance pane, float fontSize)
    {
        if (ResolveViewportElement(pane.TerminalId) is not { IsAttached: true } viewportEl)
            return;

        if (FindDescendantBySlot(viewportEl, "arc-terminal-surface") is not { IsAttached: true } surfaceEl)
            return;

        // Self-yielding: once upstream AwAUI.Arc.Terminal provides its own ITextInputClient on the surface,
        // do not overwrite it.
        if (surfaceEl.CustomTextInputClient is not null and not TerminalSurfaceImeBridge)
            return;

        if (!imeBridges.TryGetValue(pane.TerminalId, out var bridge))
        {
            bridge = new TerminalSurfaceImeBridge(pane, OnTerminalImePreeditChanged);
            imeBridges[pane.TerminalId] = bridge;
        }

        bridge.Bind(pane, surfaceEl, fontSize > 0f ? fontSize : TerminalFontSize);
    }

    private void OnTerminalImePreeditChanged(string terminalId, string? preedit)
    {
        if (string.IsNullOrEmpty(preedit))
        {
            if (string.Equals(imePreeditTerminalId, terminalId, StringComparison.Ordinal))
            {
                imePreeditTerminalId = null;
                if (imePreeditText.Peek() is not null)
                    imePreeditText.Value = null;
            }
            return;
        }

        imePreeditTerminalId = terminalId;
        if (!string.Equals(imePreeditText.Peek(), preedit, StringComparison.Ordinal))
            imePreeditText.Value = preedit;
    }

    private void ClearTerminalImePreeditOnBlur(string terminalId)
    {
        if (imeBridges.TryGetValue(terminalId, out var bridge))
            bridge.ClearPreedit(resetPlatformComposition: true);
    }

    private void ClearAllTerminalImeBridges()
    {
        foreach (var bridge in imeBridges.Values)
            bridge.Detach();
        imeBridges.Clear();
        inputGuards.Clear();
        imePreeditTerminalId = null;
        if (imePreeditText.Peek() is not null)
            imePreeditText.Value = null;
    }

    /// <summary>
    /// Stateful per-terminal input guard that drops Win32 Input Mode bare-modifier CSI sequences
    /// (preventing <c>VK_LSHIFT</c>/<c>160</c> from leaking as <c>@</c> in Windows PowerShell) and
    /// performs single-use cross-channel deduplication between direct keydown payloads and platform
    /// text commits in both event orderings.
    /// </summary>
    internal sealed class TerminalInputGuard
    {
        internal const long DedupWindowMs = 150;
        private const uint Win32CtrlAltMask = 0x0001 | 0x0002 | 0x0004 | 0x0008; // RIGHT_ALT | LEFT_ALT | RIGHT_CTRL | LEFT_CTRL

        private string? pendingDirectKeyText;
        private long pendingDirectKeyTickMs;
        private string? pendingCommitText;
        private long pendingCommitTickMs;

        public void ResetPendingDedup()
        {
            pendingDirectKeyText = null;
            pendingCommitText = null;
        }

        /// <summary>
        /// Filters bytes emitted via <see cref="TerminalView.OnData"/> when <see cref="TerminalView"/>'s
        /// built-in <see cref="ITextInputClient"/> is active (both Win32 CSI keydowns and UTF-8 commits
        /// flow through <c>OnData</c>).
        /// </summary>
        public bool FilterTerminalViewData(ReadOnlySpan<byte> bytes, long? nowTicksMs = null)
        {
            if (bytes.IsEmpty)
                return false;

            long now = nowTicksMs ?? Environment.TickCount64;

            if (TryParseWin32InputSequence(bytes, out ushort vk, out _, out int uc, out bool isKeyDown, out uint cs))
            {
                if (uc == 0 && IsWin32ModifierVirtualKey(vk))
                    return false;

                if (!isKeyDown)
                    return true;

                if (TryExtractWin32PrintableChar(uc, cs, out char ch))
                {
                    if (TryConsumePendingCommitChar(ch, now))
                        return false;

                    pendingCommitText = null;
                    pendingDirectKeyText = ch.ToString();
                    pendingDirectKeyTickMs = now;
                    return true;
                }

                ResetPendingDedup();
                return true;
            }

            // Control bytes and non-Win32 escape sequences (arrows, Enter, Ctrl+C, bracketed paste, etc.).
            byte first = bytes[0];
            if (first < 0x20 || first == 0x7F)
            {
                ResetPendingDedup();
                return true;
            }

            // Plain UTF-8 text committed by TerminalView.CommitImeText (or legacy VT direct key).
            if (bytes.Length <= 16)
            {
                string text = Encoding.UTF8.GetString(bytes);
                if (TryConsumePendingDirectKey(text, now))
                    return false;

                if (IsSingleHalfWidthPrintableAscii(text))
                {
                    pendingCommitText = text;
                    pendingCommitTickMs = now;
                }
                else
                {
                    pendingCommitText = null;
                }
            }
            else
            {
                pendingCommitText = null;
            }

            return true;
        }

        /// <summary>
        /// Filters and tracks direct keydown bytes emitted by <see cref="TerminalView.OnData"/> when the
        /// fallback <see cref="TerminalSurfaceImeBridge"/> is active. Returns <c>false</c> when the bytes
        /// must be dropped (bare modifier Win32 CSI or duplicate of a preceding reversed-order commit).
        /// </summary>
        public bool AcceptDirectKeyData(ReadOnlySpan<byte> bytes, bool isComposing, long? nowTicksMs = null)
        {
            if (bytes.IsEmpty)
                return false;

            long now = nowTicksMs ?? Environment.TickCount64;

            if (TryParseWin32InputSequence(bytes, out ushort vk, out _, out int uc, out bool isKeyDown, out uint cs))
            {
                if (uc == 0 && IsWin32ModifierVirtualKey(vk))
                    return false;

                if (isComposing || !isKeyDown)
                    return true;

                if (TryExtractWin32PrintableChar(uc, cs, out char ch))
                {
                    if (TryConsumePendingCommitChar(ch, now))
                        return false;

                    pendingCommitText = null;
                    pendingDirectKeyText = ch.ToString();
                    pendingDirectKeyTickMs = now;
                    return true;
                }

                ResetPendingDedup();
                return true;
            }

            if (isComposing)
                return true;

            byte first = bytes[0];
            if (first < 0x20 || first == 0x7F)
            {
                ResetPendingDedup();
                return true;
            }

            if (bytes.Length <= 16)
            {
                string text = Encoding.UTF8.GetString(bytes);
                if (TryConsumePendingCommit(text, now))
                    return false;

                pendingCommitText = null;
                pendingDirectKeyText = text;
                pendingDirectKeyTickMs = now;
            }

            return true;
        }

        /// <summary>
        /// Returns <c>true</c> if a platform text commit duplicates a recently accepted direct keydown.
        /// Otherwise records single half-width printable ASCII commits to deduplicate reversed-order keydowns.
        /// </summary>
        public bool ShouldSuppressCommit(string text, bool hadPreedit, long? nowTicksMs = null)
        {
            if (string.IsNullOrEmpty(text))
                return false;

            if (hadPreedit)
            {
                ResetPendingDedup();
                return false;
            }

            long now = nowTicksMs ?? Environment.TickCount64;
            if (TryConsumePendingDirectKey(text, now))
                return true;

            if (IsSingleHalfWidthPrintableAscii(text))
            {
                pendingCommitText = text;
                pendingCommitTickMs = now;
            }
            else
            {
                pendingCommitText = null;
            }

            return false;
        }

        private bool TryConsumePendingDirectKey(string text, long now)
        {
            if (pendingDirectKeyText is null)
                return false;

            long elapsed = now - pendingDirectKeyTickMs;
            if (elapsed is >= 0 and <= DedupWindowMs &&
                string.Equals(pendingDirectKeyText, text, StringComparison.Ordinal))
            {
                // Single-use token: consume so rapid intentional repeats ("aa") emit normally.
                pendingDirectKeyText = null;
                return true;
            }

            if (elapsed < 0 || elapsed > DedupWindowMs)
                pendingDirectKeyText = null;

            return false;
        }

        private bool TryConsumePendingCommit(string text, long now)
        {
            if (pendingCommitText is null)
                return false;

            long elapsed = now - pendingCommitTickMs;
            if (elapsed is >= 0 and <= DedupWindowMs &&
                string.Equals(pendingCommitText, text, StringComparison.Ordinal))
            {
                pendingCommitText = null;
                return true;
            }

            if (elapsed < 0 || elapsed > DedupWindowMs)
                pendingCommitText = null;

            return false;
        }

        private bool TryConsumePendingCommitChar(char ch, long now)
        {
            if (pendingCommitText is null)
                return false;

            long elapsed = now - pendingCommitTickMs;
            if (elapsed is >= 0 and <= DedupWindowMs &&
                pendingCommitText.Length == 1 &&
                pendingCommitText[0] == ch)
            {
                pendingCommitText = null;
                return true;
            }

            if (elapsed < 0 || elapsed > DedupWindowMs)
                pendingCommitText = null;

            return false;
        }

        private static bool TryExtractWin32PrintableChar(int uc, uint controlKeyState, out char ch)
        {
            if ((controlKeyState & Win32CtrlAltMask) == 0 &&
                uc is >= 0x20 and <= 0xFFFF &&
                uc != 0x7F &&
                !char.IsControl((char)uc))
            {
                ch = (char)uc;
                return true;
            }

            ch = default;
            return false;
        }

        private static bool IsSingleHalfWidthPrintableAscii(string text) =>
            text.Length == 1 && text[0] is >= ' ' and <= '~';

        internal static bool IsWin32ModifierVirtualKey(ushort vk) => vk switch
        {
            16 or 17 or 18 => true,     // VK_SHIFT, VK_CONTROL, VK_MENU
            20 => true,                 // VK_CAPITAL (CapsLock)
            91 or 92 => true,           // VK_LWIN, VK_RWIN
            144 or 145 => true,         // VK_NUMLOCK, VK_SCROLL
            >= 160 and <= 165 => true,  // VK_LSHIFT..VK_RMENU
            _ => false,
        };

        /// <summary>
        /// Zero-allocation parser for Win32 Input Mode CSI sequences:
        /// <c>\x1b[Vk;Sc;Uc;Kd;Cs;Rc_</c>.
        /// </summary>
        internal static bool TryParseWin32InputSequence(
            ReadOnlySpan<byte> bytes,
            out ushort vk,
            out ushort scanCode,
            out int unicodeChar,
            out bool isKeyDown,
            out uint controlKeyState)
        {
            vk = 0;
            scanCode = 0;
            unicodeChar = 0;
            isKeyDown = false;
            controlKeyState = 0;

            if (bytes.Length < 4 || bytes[0] != 0x1B || bytes[1] != (byte)'[' || bytes[^1] != (byte)'_')
                return false;

            var body = bytes.Slice(2, bytes.Length - 3);
            Span<uint> parts = stackalloc uint[6];
            int partIdx = 0;
            uint current = 0;
            bool hasDigit = false;

            for (int i = 0; i < body.Length; i++)
            {
                byte b = body[i];
                if (b == (byte)';')
                {
                    if (partIdx >= 5)
                        return false;
                    parts[partIdx++] = hasDigit ? current : 0;
                    current = 0;
                    hasDigit = false;
                    continue;
                }

                if (b is < (byte)'0' or > (byte)'9')
                    return false;

                uint next = current * 10u + (uint)(b - (byte)'0');
                if (next < current)
                    return false;
                current = next;
                hasDigit = true;
            }

            if (partIdx > 5)
                return false;
            parts[partIdx++] = hasDigit ? current : 0;

            if (partIdx < 4 || parts[0] > ushort.MaxValue || parts[1] > ushort.MaxValue || parts[2] > 0x10FFFF)
                return false;

            vk = (ushort)parts[0];
            scanCode = (ushort)parts[1];
            unicodeChar = (int)parts[2];
            isKeyDown = parts[3] != 0;
            controlKeyState = partIdx > 4 ? parts[4] : 0;
            return true;
        }
    }

    /// <summary>
    /// Fallback <see cref="ITextInputClient"/> bridge attached to <c>arc-terminal-surface</c> when the installed
    /// <see cref="TerminalView"/> does not yet expose a built-in client, enabling native OS IME switching and
    /// CJK composition/commit across Windows, macOS, and Linux.
    /// </summary>
    internal sealed class TerminalSurfaceImeBridge : ITextInputClient
    {
        private ManagedTerminalInstance? instance;
        private readonly string fallbackTerminalId;
        private readonly Action<byte[]>? enqueueOverrideForTesting;
        private readonly Action<string, string?> onPreeditChanged;
        private readonly TerminalInputGuard inputGuard = new();
        private Element? surfaceElement;
        private float fontSize = TerminalFontSize;
        private string preedit = string.Empty;
        private TextInputRange preeditSelection;
        private int lastCursorRow = -1;
        private int lastCursorCol = -1;
        private bool subscribedFrameChanged;

        public TerminalSurfaceImeBridge(
            ManagedTerminalInstance instance,
            Action<string, string?> onPreeditChanged)
        {
            this.instance = instance;
            fallbackTerminalId = instance.TerminalId;
            this.onPreeditChanged = onPreeditChanged;
        }

        internal TerminalSurfaceImeBridge(
            string terminalId,
            Action<byte[]> enqueueRawInput,
            Action<string, string?> onPreeditChanged)
        {
            fallbackTerminalId = terminalId;
            enqueueOverrideForTesting = enqueueRawInput;
            this.onPreeditChanged = onPreeditChanged;
        }

        private string CurrentTerminalId => instance?.TerminalId ?? fallbackTerminalId;

        private void EnqueueInput(byte[] bytes)
        {
            if (enqueueOverrideForTesting is not null)
                enqueueOverrideForTesting(bytes);
            else
                instance?.EnqueueRawInput(bytes);
        }

        public bool IsComposing => preedit.Length > 0;

        public TextInputOptions Options => new(TextInputContentType.Text, multiline: false, autoCorrect: false)
        {
            IsReadOnly = false,
            ShowSuggestions = false,
        };

        public int Length => preedit.Length;

        public TextInputRange Selection
        {
            get => preeditSelection;
            set => preeditSelection = ClampRange(value, preedit.Length);
        }

        public TextInputRange? Composition =>
            preedit.Length > 0 ? new TextInputRange(0, preedit.Length) : null;

        public void Bind(ManagedTerminalInstance nextInstance, Element nextSurface, float nextFontSize)
        {
            if (!ReferenceEquals(instance, nextInstance))
            {
                UnsubscribeBackend();
                instance = nextInstance;
            }

            if (surfaceElement is not null && !ReferenceEquals(surfaceElement, nextSurface))
            {
                if (ReferenceEquals(surfaceElement.CustomTextInputClient, this))
                    surfaceElement.CustomTextInputClient = null;
            }

            surfaceElement = nextSurface;
            fontSize = nextFontSize;
            SubscribeBackend();

            if (!ReferenceEquals(nextSurface.CustomTextInputClient, this))
                nextSurface.CustomTextInputClient = this;
        }

        public void Detach()
        {
            ClearPreedit(resetPlatformComposition: true);
            UnsubscribeBackend();
            if (surfaceElement is not null && ReferenceEquals(surfaceElement.CustomTextInputClient, this))
                surfaceElement.CustomTextInputClient = null;
            surfaceElement = null;
        }

        public string GetText(TextInputRange range)
        {
            if (preedit.Length == 0)
                return string.Empty;

            int start = Math.Clamp(Math.Min(range.Start, range.End), 0, preedit.Length);
            int end = Math.Clamp(Math.Max(range.Start, range.End), start, preedit.Length);
            return end > start ? preedit.Substring(start, end - start) : string.Empty;
        }

        public Rect GetCaretRect() => ComputeCaretRect(preeditSelection.End);

        public Rect GetTextBounds(TextInputRange range)
        {
            if (preedit.Length == 0)
                return GetCaretRect();

            int start = Math.Clamp(Math.Min(range.Start, range.End), 0, preedit.Length);
            int end = Math.Clamp(Math.Max(range.Start, range.End), start, preedit.Length);
            var startRect = ComputeCaretRect(start);
            var endRect = ComputeCaretRect(end);
            float width = MathF.Max(startRect.Width, endRect.Left - startRect.Left);
            return new Rect(startRect.Left, startRect.Top, width, startRect.Height);
        }

        public void SetComposition(string text, TextInputRange selection)
        {
            inputGuard.ResetPendingDedup();
            text ??= string.Empty;
            preedit = text;
            preeditSelection = ClampRange(selection, text.Length);
            onPreeditChanged(CurrentTerminalId, text.Length > 0 ? text : null);
            surfaceElement?.NotifyTextInputStateChanged();
        }

        public void RecordDirectTerminalData(ReadOnlySpan<byte> bytes, long? nowTicksMs = null) =>
            _ = AcceptDirectTerminalData(bytes, nowTicksMs);

        internal bool AcceptDirectTerminalData(ReadOnlySpan<byte> bytes, long? nowTicksMs = null) =>
            inputGuard.AcceptDirectKeyData(bytes, isComposing: preedit.Length > 0, nowTicksMs);

        public void Commit(string text) => CommitAtTick(text, nowTicksMs: null);

        internal void CommitAtTick(string text, long? nowTicksMs)
        {
            bool hadPreedit = preedit.Length > 0;
            ClearPreedit(resetPlatformComposition: false);
            if (!string.IsNullOrEmpty(text) && !inputGuard.ShouldSuppressCommit(text, hadPreedit, nowTicksMs))
                EnqueueInput(Encoding.UTF8.GetBytes(text));
            surfaceElement?.NotifyTextInputStateChanged();
        }

        public void ReplaceRange(TextInputRange range, string text) =>
            ReplaceRangeAtTick(range, text, nowTicksMs: null);

        internal void ReplaceRangeAtTick(TextInputRange range, string text, long? nowTicksMs)
        {
            text ??= string.Empty;
            if (preedit.Length == 0)
            {
                if (text.Length > 0 && !inputGuard.ShouldSuppressCommit(text, hadPreedit: false, nowTicksMs))
                    EnqueueInput(Encoding.UTF8.GetBytes(text));
                surfaceElement?.NotifyTextInputStateChanged();
                return;
            }

            int start = Math.Clamp(Math.Min(range.Start, range.End), 0, preedit.Length);
            int end = Math.Clamp(Math.Max(range.Start, range.End), start, preedit.Length);
            string updated = string.Concat(preedit.AsSpan(0, start), text, preedit.AsSpan(end));
            int caret = start + text.Length;
            SetComposition(updated, new TextInputRange(caret, caret));
        }

        public void ClearPreedit(bool resetPlatformComposition)
        {
            bool hadPreedit = preedit.Length > 0 || preeditSelection.Start != 0 || preeditSelection.End != 0;
            preedit = string.Empty;
            preeditSelection = default;
            if (hadPreedit)
            {
                onPreeditChanged(CurrentTerminalId, null);
                if (resetPlatformComposition)
                    surfaceElement?.ResetTextInputComposition();
            }
        }

        private void SubscribeBackend()
        {
            if (subscribedFrameChanged || instance is null)
                return;

            instance.Backend.FrameChanged += OnBackendFrameChanged;
            subscribedFrameChanged = true;
        }

        private void UnsubscribeBackend()
        {
            if (!subscribedFrameChanged || instance is null)
                return;

            instance.Backend.FrameChanged -= OnBackendFrameChanged;
            subscribedFrameChanged = false;
        }

        private void OnBackendFrameChanged(object? sender, EventArgs e)
        {
            if (instance is null || surfaceElement is not { IsAttached: true } surface)
                return;

            if (!ReferenceEquals(surface.Root?.Input.ActiveTextInputElement, surface))
                return;

            var cursor = instance.Backend.CaptureFrame().Cursor;
            if (cursor.Row == lastCursorRow && cursor.Column == lastCursorCol)
                return;

            lastCursorRow = cursor.Row;
            lastCursorCol = cursor.Column;
            surface.NotifyTextInputStateChanged();
        }

        private Rect ComputeCaretRect(int utf16Index)
        {
            if (instance is null)
                return new Rect(0, 0, 2, fontSize);

            var frame = instance.Backend.CaptureFrame();
            lastCursorRow = frame.Cursor.Row;
            lastCursorCol = frame.Cursor.Column;

            var metrics = CellMetrics.FromFont(fontSize, TerminalLineHeight);
            float cw = MathF.Max(1f, metrics.CellWidth);
            float ch = MathF.Max(1f, metrics.CellHeight);

            float ox = 0f;
            float oy = 0f;
            float maxRight = float.PositiveInfinity;
            float maxBottom = float.PositiveInfinity;
            if (surfaceElement is { IsAttached: true } el)
            {
                var box = el.GetBoundingClientRect();
                if (!box.IsFinite || box.Width <= 0f)
                    box = el.BoundingRect;
                if (box.IsFinite)
                {
                    ox = box.Left;
                    oy = box.Top;
                    if (box.Width > 0f) maxRight = box.Right;
                    if (box.Height > 0f) maxBottom = box.Bottom;
                }
            }

            float preeditCells = MeasurePreeditCells(preedit, utf16Index);
            float x = ox + TerminalPadding + (frame.Cursor.Column + preeditCells) * cw;
            float y = oy + TerminalPadding + frame.Cursor.Row * ch;
            if (float.IsFinite(maxRight))
                x = Math.Clamp(x, ox, maxRight);
            if (float.IsFinite(maxBottom))
                y = Math.Clamp(y, oy, maxBottom);

            return new Rect(x, y, MathF.Max(2f, cw), ch);
        }

        private static float MeasurePreeditCells(string text, int length)
        {
            if (string.IsNullOrEmpty(text) || length <= 0)
                return 0f;

            int end = Math.Clamp(length, 0, text.Length);
            int cells = 0;
            for (int i = 0; i < end; i++)
            {
                int cp;
                if (char.IsHighSurrogate(text[i]) && i + 1 < end && char.IsLowSurrogate(text[i + 1]))
                {
                    cp = char.ConvertToUtf32(text[i], text[i + 1]);
                    i++;
                }
                else
                {
                    cp = text[i];
                }
                cells += cp >= 0x1100 ? 2 : 1;
            }
            return cells;
        }

        private static TextInputRange ClampRange(TextInputRange range, int maxLength)
        {
            int start = Math.Clamp(range.Start, 0, maxLength);
            int end = Math.Clamp(range.End, 0, maxLength);
            return new TextInputRange(start, end);
        }
    }

    private static Element? FindDescendantBySlot(Element root, string slot)
    {
        foreach (var child in root.Children)
        {
            if (string.Equals(child.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
                return child;

            var nested = FindDescendantBySlot(child, slot);
            if (nested is not null)
                return nested;
        }

        return null;
    }

    private void HandleTerminalViewportSizeChanged(ManagedTerminalInstance active, int cols, int rows)
    {
        if (cols < TerminalSessionOptions.MinColumns || rows < TerminalSessionOptions.MinRows)
            return;

        // Preserve final screen output intact once the process has exited (e.g. when the exited banner appears).
        if (active.CurrentState is TerminalSessionState.Exited or TerminalSessionState.Faulted or TerminalSessionState.Disposed)
            return;

        realMetricsReportedIds.Add(active.TerminalId);
        owner.RecordKnownViewportGrid(cols, rows);

        if (lastSyncedGrids.TryGetValue(active.TerminalId, out var prev) &&
            prev.Cols == cols &&
            prev.Rows == rows)
        {
            return;
        }

        lastSyncedGrids[active.TerminalId] = (cols, rows);

        var terminalId = active.TerminalId;
        int targetCols = cols;
        int targetRows = rows;
        if (Reactive.CurrentThreadDispatcher is { } dispatcher)
        {
            dispatcher.Post(() =>
            {
                if (active.CurrentState is TerminalSessionState.Exited or TerminalSessionState.Faulted or TerminalSessionState.Disposed)
                    return;

                if (lastSyncedGrids.TryGetValue(terminalId, out var latest) &&
                    latest.Cols == targetCols &&
                    latest.Rows == targetRows)
                {
                    _ = owner.ResizeTerminalAsync(terminalId, targetCols, targetRows);
                }
            });
        }
        else
        {
            _ = owner.ResizeTerminalAsync(terminalId, targetCols, targetRows);
        }
    }

    private bool SyncViewportGeometry(ManagedTerminalInstance active, float fontSize)
    {
        // Preserve final screen output intact once the process has exited.
        if (active.CurrentState is TerminalSessionState.Exited or TerminalSessionState.Faulted or TerminalSessionState.Disposed)
            return true;

        // Once TerminalView.OnViewportSizeChanged has reported real font metrics for this terminal,
        // avoid overriding those accurate (cols, rows) with approximate fallback font geometry.
        if (realMetricsReportedIds.Contains(active.TerminalId))
            return true;

        if (ResolveViewportElement(active.TerminalId) is not { } viewportEl)
            return false;

        var rect = viewportEl.GetBoundingClientRect();
        // Never forward 0x0 or non-positive hidden-panel dimensions to ManagedVtBackend or the kernel PTY.
        if (!rect.IsFinite || rect.Width <= 0f || rect.Height <= 0f)
            return false;

        var metrics = CellMetrics.FromFont(fontSize > 0f ? fontSize : TerminalFontSize, TerminalLineHeight);
        float usableW = MathF.Max(0f, rect.Width - ViewportPaddingHorizontal - TerminalPadding * 2f);
        float usableH = MathF.Max(0f, rect.Height - ViewportPaddingVertical - TerminalPadding * 2f);
        int cols = (int)MathF.Floor(usableW / metrics.CellWidth);
        int rows = (int)MathF.Floor(usableH / metrics.CellHeight);

        if (cols < TerminalSessionOptions.MinColumns || rows < TerminalSessionOptions.MinRows)
            return true;

        owner.RecordKnownViewportGrid(cols, rows);

        if (!lastSyncedGrids.TryGetValue(active.TerminalId, out var prev) ||
            prev.Cols != cols ||
            prev.Rows != rows)
        {
            lastSyncedGrids[active.TerminalId] = (cols, rows);
            owner.SyncTerminalViewportSizeOnUi(active.TerminalId, cols, rows);
        }

        return true;
    }

    private static void HandleViewportKeyDown(KeyEvent e, ManagedTerminalInstance active)
    {
        if (e.DefaultPrevented)
            return;

        // Avoid double-writing: TerminalView's internal DrawingSurface already encodes keys via OnData
        // when key events target the surface directly.
        if (string.Equals(e.Target?.GetAttribute("data-slot"), "arc-terminal-surface", StringComparison.Ordinal))
            return;

        var bytes = active.EncodeKeyForViewport(e);
        if (bytes.Length == 0)
            return;

        active.EnqueueRawInput(bytes);
        e.PreventDefault();
        e.StopPropagation();
    }

    private static void HandleViewportWheel(WheelEvent e, ManagedTerminalInstance active)
    {
        if (MathF.Abs(e.DeltaY) < 0.01f)
            return;

        int lines = (int)MathF.Round(e.DeltaY / 24f);
        if (lines == 0)
            lines = e.DeltaY > 0f ? 1 : -1;

        active.ScrollByLinesOnUi(lines);
        e.PreventDefault();
    }
}

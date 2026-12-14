using System.Globalization;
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
    string PrimaryBtnText)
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
        PrimaryBtnText: "#ffffff");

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
        PrimaryBtnText: "#ffffff");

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
        PrimaryBtnText: "#ffffff");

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
internal sealed class TerminalPanelHeaderActions(Workbench owner) : Component
{
    private Workbench owner = owner;

    protected override bool CanAdoptProps(Component other) =>
        other is TerminalPanelHeaderActions h && ReferenceEquals(owner, h.owner);

    protected override void AdoptProps(Component other) =>
        owner = ((TerminalPanelHeaderActions)other).owner;

    protected override Node Build()
    {
        _ = owner.TerminalListRevisionState.Value;
        _ = owner.AppearanceRevisionState.Value;
        var effectiveTheme = owner.EffectiveColorThemeIdOnUi;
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
            "新建终端",
            "wb-tool",
            owner.TriggerCreateTerminalSessionFromUi,
            Workbench.Glyph(ArcIcons.Plus, 15));
        newButton.Attributes["data-slot"] = "terminal-action-new";

        var profilesButton = Workbench.ActionButton(
            "选择终端配置文件",
            "wb-tool",
            owner.TriggerSelectShellProfileFromUi,
            Workbench.Glyph(ArcIcons.ChevronDown, 13));
        profilesButton.Attributes["data-slot"] = "terminal-action-profiles";

        var findButton = Workbench.ActionButton(
            hasActive ? "在终端输出中查找 (⌘F)" : "在终端输出中查找（当前无活动终端）",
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
            hasActive ? "清空终端" : "清空终端（当前无活动终端）",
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
            hasActive ? "终止终端" : "终止终端（当前无活动终端）",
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

        var headerChildren = new NodeList(8);
        if (activeInstance is not null)
        {
            var capturedActiveId = activeInstance.TerminalId;
            var shellPill = Workbench.ActionButton(
                $"当前终端 {activeShellLabel}",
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
        headerChildren.Add(new Tooltip { Key = "term-new", Content = "新建终端", Side = Side.Top, Children = [newButton] });
        headerChildren.Add(new Tooltip { Key = "term-profiles", Content = "选择终端配置文件", Side = Side.Top, Children = [profilesButton] });
        headerChildren.Add(new Tooltip { Key = "term-find", Content = "查找终端输出 (⌘F)", Side = Side.Top, Children = [findButton] });
        headerChildren.Add(new Tooltip { Key = "term-clear", Content = "清空终端", Side = Side.Top, Children = [clearButton] });
        headerChildren.Add(new Tooltip { Key = "term-kill", Content = "终止终端", Side = Side.Top, Children = [killButton] });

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
internal sealed class TerminalPanel(Workbench owner) : Component
{
    private const float TerminalFontSize = 13f;
    private const double TerminalLineHeight = 1.25;
    private const float TerminalPadding = 0f;
    private const float ViewportPaddingHorizontal = 26f; // 14px left + 12px right
    private const float ViewportPaddingVertical = 12f;   // 8px top + 4px bottom

    private Workbench owner = owner;
    private readonly Ref<Element> viewportRef = new();
    private readonly Ref<Element> findInputRef = new();
    private readonly State<bool> isViewportFocused = new(false);

    private string? realMetricsReportedForTerminalId;
    private string? lastSyncedTerminalId;
    private int lastSyncedCols;
    private int lastSyncedRows;

    protected override bool CanAdoptProps(Component other) =>
        other is TerminalPanel p && ReferenceEquals(owner, p.owner);

    protected override void AdoptProps(Component other) =>
        owner = ((TerminalPanel)other).owner;

    protected override Node Build()
    {
        _ = owner.TerminalListRevisionState.Value;
        _ = owner.ActiveTerminalIdState.Value;
        _ = owner.AppearanceRevisionState.Value;
        _ = owner.SettingsUiRevisionState.Value;
        _ = owner.TerminalOutputRevisionState.Value;
        var effectiveTheme = owner.EffectiveColorThemeIdOnUi;
        var terminalTheme = Workbench.ResolveTerminalThemeKind(effectiveTheme);
        owner.SyncTerminalPalettesForCurrentThemeOnUi();
        var chrome = TerminalChromeColors.ForThemeKind(terminalTheme);

        var focusRequestRev = owner.TerminalFocusRequestRevisionState.Value;
        var findOpen = owner.TerminalFindOpenState.Value;
        var findQuery = owner.TerminalFindQueryState.Value;
        var findMatchCount = owner.TerminalFindMatchCountState.Value;
        var findSelectedIdx = owner.TerminalFindSelectedIndexState.Value;
        var panelHeight = owner.BottomPanelHeightState.Value;
        var maximized = owner.BottomPanelMaximizedState.Value;
        var fontSize = owner.ResolveTerminalFontSizeOnUi();
        var fontFamily = owner.ResolveTerminalFontFamilyOnUi();
        var cursorStyle = owner.ResolveTerminalCursorStyleOnUi();
        var cursorBlinking = owner.ResolveTerminalCursorBlinkingOnUi();
        var scrollback = owner.ResolveTerminalScrollbackOnUi();

        var instances = owner.GetTerminalInstancesSnapshot();
        var active = owner.GetActiveTerminalInstance();

        var activeState = active is not null ? active.SessionState.Value : TerminalSessionState.Created;
        var activeExitCode = active?.ExitCode.Value;
        var activeTitle = active?.Title.Value ?? string.Empty;

        bool showSidebar = instances.Count >= 2;
        bool showExitedBanner = active is not null && activeState is TerminalSessionState.Exited or TerminalSessionState.Faulted;
        IReadOnlyList<TerminalFileLink> detectedLinks = active is not null
            ? owner.GetActiveTerminalFileLinksOnUi(active)
            : Array.Empty<TerminalFileLink>();
        bool showLinksBar = detectedLinks.Count > 0;

        UseEffect(() =>
        {
            if (active is null)
            {
                realMetricsReportedForTerminalId = null;
                lastSyncedTerminalId = null;
                lastSyncedCols = 0;
                lastSyncedRows = 0;
                return null;
            }

            if (SyncViewportGeometry(active, fontSize))
                return null;

            // Fallback sync only if TerminalView.OnViewportSizeChanged has not reported real font metrics yet.
            bool cancelled = false;
            var capturedActive = active;
            var capturedFontSize = fontSize;
            Reactive.CurrentThreadDispatcher?.Post(() =>
            {
                if (!cancelled)
                    SyncViewportGeometry(capturedActive, capturedFontSize);
            });
            return () => cancelled = true;
        }, active?.TerminalId, panelHeight, maximized, showSidebar, showExitedBanner, findOpen, showLinksBar, fontSize);

        UseEffect(() =>
        {
            if (active is null || focusRequestRev <= 0 || findOpen)
                return null;

            bool cancelled = false;
            Reactive.CurrentThreadDispatcher?.Post(() =>
            {
                if (!cancelled)
                    FocusTerminalSurface();
            });
            return () => cancelled = true;
        }, active?.TerminalId, focusRequestRev);

        if (instances.Count == 0 || active is null)
        {
            return BuildEmptyState(chrome, terminalTheme);
        }

        var mainChildren = new NodeList(4);
        if (findOpen)
        {
            mainChildren.Add(BuildFindBar(findQuery, findMatchCount, findSelectedIdx, chrome));
        }
        if (showExitedBanner)
        {
            mainChildren.Add(BuildExitedBanner(active, activeState, activeExitCode, chrome));
        }
        if (showLinksBar)
        {
            mainChildren.Add(BuildDetectedLinksBar(detectedLinks, chrome));
        }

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
            Key = $"{active.TerminalId}:{terminalTheme}",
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
            Class = "bg-transparent",
            Rest = terminalViewRest,
            OnViewportSizeChanged = (cols, rows) => HandleTerminalViewportSizeChanged(capturedActive, cols, rows),
            // Single write channel: TerminalView encodes keyboard/IME input and emits bytes strictly via OnData.
            OnData = bytes => capturedActive.EnqueueRawInput(bytes),
        };

        var viewport = new Div
        {
            Ref = viewportRef,
            TabIndex = 0,
            Style = $"display:flex;flex:1;min-width:0;min-height:0;width:100%;height:100%;overflow:hidden;padding:8px 12px 4px 14px;background:{chrome.SurfaceBg};outline:none;",
            OnPointerDown = _ => FocusTerminalSurface(),
            OnFocusIn = _ =>
            {
                if (!isViewportFocused.Peek())
                    isViewportFocused.Value = true;
            },
            OnFocusOut = _ =>
            {
                if (isViewportFocused.Peek())
                    isViewportFocused.Value = false;
            },
            OnKeyDownCapture = HandlePanelShortcutKeyDownCapture,
            OnKeyDown = e => HandleViewportKeyDown(e, capturedActive),
            OnWheel = e => HandleViewportWheel(e, capturedActive),
            Children = [terminalView],
        };
        viewport.Attributes["data-slot"] = "terminal-viewport";
        viewport.Attributes["data-terminal-id"] = active.TerminalId;
        viewport.Attributes["aria-label"] = $"终端 {activeTitle}";
        mainChildren.Add(viewport);

        var mainColumn = new Div
        {
            Style = $"display:flex;flex-direction:column;flex:1;min-width:0;min-height:0;overflow:hidden;background:{chrome.SurfaceBg};",
            OnKeyDownCapture = HandlePanelShortcutKeyDownCapture,
            Children = mainChildren,
        };
        mainColumn.Attributes["data-slot"] = "terminal-main";

        var rootChildren = new NodeList(2) { mainColumn };
        if (showSidebar)
        {
            rootChildren.Add(BuildSessionSidebar(instances, active.TerminalId, chrome));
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
        root.Attributes["data-terminal-state"] = activeState.ToString().ToLowerInvariant();
        if (activeExitCode.HasValue)
            root.Attributes["data-exit-code"] = activeExitCode.Value.ToString(CultureInfo.InvariantCulture);
        return root;
    }

    private Node BuildEmptyState(in TerminalChromeColors chrome, string terminalTheme)
    {
        var createBtn = Workbench.ActionButton(
            "新建终端",
            "wb-primary",
            owner.TriggerCreateTerminalSessionFromUi,
            Workbench.Glyph(ArcIcons.Plus, 13),
            new Text("新建终端"));
        createBtn.Style = $"height:22px;padding:0 10px;border-radius:3px;font-size:12px;color:{chrome.PrimaryBtnText};gap:5px;";
        createBtn.Attributes["data-slot"] = "terminal-empty-new";

        var empty = new Div
        {
            Style = $"display:flex;flex-direction:row;align-items:center;gap:10px;flex:1;min-width:0;min-height:0;padding:12px 16px;background:{chrome.SurfaceBg};color:{chrome.TextMuted};font-size:12px;",
            Children =
            [
                Workbench.Glyph(ArcIcons.Terminal, 15),
                new Text("尚未创建终端会话。"),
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
            ? "启动失败"
            : $"已退出 ({(exitCode ?? 0).ToString(CultureInfo.InvariantCulture)})";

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
            "重启终端",
            "",
            () => owner.TriggerRestartTerminalFromUi(capturedId),
            Workbench.Glyph(ArcIcons.RotateCw, 12),
            new Text("重启"));
        restartBtn.Style = $"height:20px;padding:0 8px;border-radius:3px;background:{chrome.ControlBg};border:1px solid {chrome.ControlBorder};font-size:11px;color:{chrome.ControlText};gap:4px;";
        restartBtn.Attributes["data-slot"] = "terminal-action-restart";

        var bannerChildren = new NodeList
        {
            badge,
            new Text("终端进程已结束，输出已保留。") { Class = "wb-truncate" },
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

    private Node BuildSessionSidebar(
        IReadOnlyList<ManagedTerminalInstance> instances,
        string activeId,
        in TerminalChromeColors chrome)
    {
        var rows = new NodeList(instances.Count);
        for (int i = 0; i < instances.Count; i++)
        {
            var inst = instances[i];
            var title = inst.Title.Value;
            var state = inst.SessionState.Value;
            var exitCode = inst.ExitCode.Value;
            bool isActive = string.Equals(inst.TerminalId, activeId, StringComparison.Ordinal);

            var selectChildren = new NodeList
            {
                Workbench.Glyph(ArcIcons.Terminal, 13),
                new Text(title) { Class = "wb-truncate" },
            };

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

            var capturedId = inst.TerminalId;
            var selectBtn = new Button
            {
                Class = "wb-button",
                Style = "flex:1;min-width:0;height:22px;padding:0 4px 0 6px;gap:5px;font-size:12px;background:transparent;color:inherit;",
                OnClick = _ => owner.SelectTerminalSession(capturedId),
                Children = selectChildren,
            };
            selectBtn.Attributes["type"] = "button";
            selectBtn.Attributes["title"] = $"{title} ({inst.WorkingDirectory})";
            selectBtn.Attributes["aria-label"] = $"切换到终端 {title}";
            selectBtn.Attributes["aria-selected"] = isActive ? "true" : "false";
            selectBtn.Attributes["data-slot"] = "terminal-session-select";
            selectBtn.Attributes["data-terminal-id"] = capturedId;

            var closeBtn = Workbench.ActionButton(
                $"关闭终端 {title}",
                "wb-close",
                () => owner.TriggerKillTerminalFromUi(capturedId),
                Workbench.Glyph(ArcIcons.X, 12));
            closeBtn.Style = "width:18px;height:18px;flex-shrink:0;margin-right:3px;";
            closeBtn.Attributes["data-slot"] = "terminal-session-close";
            closeBtn.Attributes["data-terminal-id"] = capturedId;

            var rowBg = isActive
                ? $"background:{chrome.RowActiveBg};color:{chrome.RowActiveText};"
                : $"color:{chrome.Text};";
            var row = new Div
            {
                Key = capturedId,
                Class = isActive ? "wb-terminal-session-row wb-terminal-session-row-active" : "wb-terminal-session-row",
                Style = $"display:flex;flex-direction:row;align-items:center;height:22px;flex-shrink:0;gap:2px;{rowBg}",
                Children = [selectBtn, closeBtn],
            };
            row.Attributes["data-slot"] = "terminal-session-row";
            row.Attributes["data-terminal-id"] = capturedId;
            row.Attributes["data-active"] = isActive ? "true" : "false";
            row.Attributes["data-state"] = state.ToString().ToLowerInvariant();
            rows.Add(row);
        }

        var sidebar = new Div
        {
            Style = $"width:140px;flex-shrink:0;display:flex;flex-direction:column;background:{chrome.ChromeBg};border-left:1px solid {chrome.Border};overflow-y:auto;overflow-x:hidden;padding:4px 0;gap:1px;",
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
            ["aria-label"] = "在终端输出中查找",
        };
        var input = new AwA.Arc.Input
        {
            Ref = findInputRef,
            Size = ControlSize.Small,
            Value = query,
            Placeholder = "查找终端输出…",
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
            "上一个匹配项",
            "wb-tool",
            owner.FindPreviousTerminalMatchOnUi,
            Workbench.Glyph(ArcIcons.ArrowUp, 13));
        prevBtn.Style = "width:22px;height:22px;";
        prevBtn.Attributes["data-slot"] = "terminal-find-prev";

        var nextBtn = Workbench.ActionButton(
            "下一个匹配项",
            "wb-tool",
            owner.FindNextTerminalMatchOnUi,
            Workbench.Glyph(ArcIcons.ArrowDown, 13));
        nextBtn.Style = "width:22px;height:22px;";
        nextBtn.Attributes["data-slot"] = "terminal-find-next";

        var closeBtn = Workbench.ActionButton(
            "关闭终端查找 (Esc)",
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
            var capturedPath = link.ResolvedPath;
            var capturedLine = link.Line;
            var capturedCol = link.Column;

            var linkBtn = Workbench.ActionButton(
                $"跳转到 {link.ResolvedPath}:{link.Line}:{link.Column}",
                "wb-button",
                () => owner.OpenTerminalFileLinkOnUi(capturedPath, capturedLine, capturedCol),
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

    private void FocusTerminalSurface()
    {
        if (viewportRef.Current is not { IsAttached: true } viewportEl)
            return;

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

        realMetricsReportedForTerminalId = active.TerminalId;
        owner.RecordKnownViewportGrid(cols, rows);

        if (string.Equals(lastSyncedTerminalId, active.TerminalId, StringComparison.Ordinal) &&
            lastSyncedCols == cols &&
            lastSyncedRows == rows)
        {
            return;
        }

        lastSyncedTerminalId = active.TerminalId;
        lastSyncedCols = cols;
        lastSyncedRows = rows;

        var terminalId = active.TerminalId;
        int targetCols = cols;
        int targetRows = rows;
        if (Reactive.CurrentThreadDispatcher is { } dispatcher)
        {
            dispatcher.Post(() =>
            {
                if (active.CurrentState is TerminalSessionState.Exited or TerminalSessionState.Faulted or TerminalSessionState.Disposed)
                    return;

                if (string.Equals(lastSyncedTerminalId, terminalId, StringComparison.Ordinal) &&
                    lastSyncedCols == targetCols &&
                    lastSyncedRows == targetRows)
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
        if (string.Equals(realMetricsReportedForTerminalId, active.TerminalId, StringComparison.Ordinal))
            return true;

        if (viewportRef.Current is not { } viewportEl)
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

        if (!string.Equals(lastSyncedTerminalId, active.TerminalId, StringComparison.Ordinal) ||
            lastSyncedCols != cols ||
            lastSyncedRows != rows)
        {
            lastSyncedTerminalId = active.TerminalId;
            lastSyncedCols = cols;
            lastSyncedRows = rows;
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

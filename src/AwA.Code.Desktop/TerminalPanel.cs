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
        var activeId = owner.ActiveTerminalIdState.Value;
        var findOpen = owner.TerminalFindOpenState.Value;
        var hasActive = !string.IsNullOrEmpty(activeId) && owner.GetActiveTerminalInstance() is not null;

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
            findButton.Style = "background:#37373d;color:#ffffff;";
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

        var container = new Div
        {
            Class = "wb-panel-actions",
            Children =
            [
                new Tooltip { Key = "term-new", Content = "新建终端", Side = Side.Top, Children = [newButton] },
                new Tooltip { Key = "term-profiles", Content = "选择终端配置文件", Side = Side.Top, Children = [profilesButton] },
                new Tooltip { Key = "term-find", Content = "查找终端输出 (⌘F)", Side = Side.Top, Children = [findButton] },
                new Tooltip { Key = "term-clear", Content = "清空终端", Side = Side.Top, Children = [clearButton] },
                new Tooltip { Key = "term-kill", Content = "终止终端", Side = Side.Top, Children = [killButton] },
            ],
        };
        container.Attributes["data-slot"] = "terminal-header-actions";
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
    private const float TerminalPadding = 6f;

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

        bool showSidebar = instances.Count > 1;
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
            return BuildEmptyState();
        }

        var mainChildren = new NodeList(4);
        if (findOpen)
        {
            mainChildren.Add(BuildFindBar(findQuery, findMatchCount, findSelectedIdx));
        }
        if (showExitedBanner)
        {
            mainChildren.Add(BuildExitedBanner(active, activeState, activeExitCode));
        }
        if (showLinksBar)
        {
            mainChildren.Add(BuildDetectedLinksBar(detectedLinks));
        }

        var terminalViewRest = new AttributeDictionary
        {
            ["style"] = "background:transparent;width:100%;height:100%;flex:1;min-width:0;min-height:0;",
            ["data-terminal-id"] = active.TerminalId,
            ["data-terminal-font-size"] = fontSize.ToString(CultureInfo.InvariantCulture),
            ["data-terminal-font-family"] = fontFamily,
            ["data-terminal-cursor-style"] = cursorStyle,
            ["data-terminal-cursor-blinking"] = cursorBlinking ? "true" : "false",
            ["data-terminal-scrollback"] = scrollback.ToString(CultureInfo.InvariantCulture),
        };

        var capturedActive = active;
        var terminalView = new TerminalView
        {
            Key = active.TerminalId,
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
            Style = "display:flex;flex:1;min-width:0;min-height:0;width:100%;height:100%;overflow:hidden;background:#1f1f1f;outline:none;",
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
            Style = "display:flex;flex-direction:column;flex:1;min-width:0;min-height:0;overflow:hidden;background:#1f1f1f;",
            OnKeyDownCapture = HandlePanelShortcutKeyDownCapture,
            Children = mainChildren,
        };
        mainColumn.Attributes["data-slot"] = "terminal-main";

        var rootChildren = new NodeList(2) { mainColumn };
        if (showSidebar)
        {
            rootChildren.Add(BuildSessionSidebar(instances, active.TerminalId));
        }

        var root = new Div
        {
            Style = "display:flex;flex-direction:row;flex:1;min-width:0;min-height:0;width:100%;height:100%;overflow:hidden;background:#1f1f1f;",
            Children = rootChildren,
        };
        root.Attributes["data-slot"] = "terminal-panel";
        root.Attributes["data-active-terminal-id"] = active.TerminalId;
        root.Attributes["data-terminal-count"] = instances.Count.ToString(CultureInfo.InvariantCulture);
        root.Attributes["data-terminal-state"] = activeState.ToString().ToLowerInvariant();
        if (activeExitCode.HasValue)
            root.Attributes["data-exit-code"] = activeExitCode.Value.ToString(CultureInfo.InvariantCulture);
        return root;
    }

    private Node BuildEmptyState()
    {
        var createBtn = Workbench.ActionButton(
            "新建终端",
            "wb-primary",
            owner.TriggerCreateTerminalSessionFromUi,
            Workbench.Glyph(ArcIcons.Plus, 13),
            new Text("新建终端"));
        createBtn.Style = "height:22px;padding:0 10px;border-radius:3px;font-size:12px;color:#ffffff;gap:5px;";
        createBtn.Attributes["data-slot"] = "terminal-empty-new";

        var empty = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:10px;flex:1;min-width:0;min-height:0;padding:12px 16px;background:#1f1f1f;color:#9d9d9d;font-size:12px;",
            Children =
            [
                Workbench.Glyph(ArcIcons.Terminal, 15),
                new Text("尚未创建终端会话。"),
                createBtn,
            ],
        };
        empty.Attributes["data-slot"] = "terminal-empty";
        return empty;
    }

    private Node BuildExitedBanner(
        ManagedTerminalInstance instance,
        TerminalSessionState state,
        int? exitCode)
    {
        var isFailure = state == TerminalSessionState.Faulted || (exitCode.HasValue && exitCode.Value != 0);
        var badgeText = state == TerminalSessionState.Faulted && !exitCode.HasValue
            ? "启动失败"
            : $"已退出 ({(exitCode ?? 0).ToString(CultureInfo.InvariantCulture)})";

        var badgeStyle = isFailure
            ? "display:inline-flex;align-items:center;height:18px;padding:0 6px;border-radius:3px;font-size:11px;background:#3e1f1e;border:1px solid #633131;color:#ffb8b3;flex-shrink:0;"
            : "display:inline-flex;align-items:center;height:18px;padding:0 6px;border-radius:3px;font-size:11px;background:#2d2d30;border:1px solid #3e3e42;color:#cccccc;flex-shrink:0;";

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
        restartBtn.Style = "height:20px;padding:0 8px;border-radius:3px;background:#2d2d30;border:1px solid #3e3e42;font-size:11px;color:#e0e0e0;gap:4px;";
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
            Style = "display:flex;flex-direction:row;align-items:center;gap:8px;height:26px;flex-shrink:0;padding:0 10px;background:#252526;border-bottom:1px solid #2b2b2b;font-size:12px;color:#9d9d9d;",
            Children = bannerChildren,
        };
        banner.Attributes["data-slot"] = "terminal-exited-banner";
        banner.Attributes["data-terminal-id"] = instance.TerminalId;
        return banner;
    }

    private Node BuildSessionSidebar(IReadOnlyList<ManagedTerminalInstance> instances, string activeId)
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
                    ? "#f14c4c"
                    : "#9d9d9d";
                var statusBadge = new Div
                {
                    Style = $"font-size:10px;line-height:1;padding:1px 4px;border-radius:2px;background:#252526;color:{statusColor};flex-shrink:0;margin-left:auto;",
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

            var rowBg = isActive ? "background:#37373d;color:#ffffff;" : "background:transparent;color:#cccccc;";
            var row = new Div
            {
                Key = capturedId,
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
            Style = "width:140px;flex-shrink:0;display:flex;flex-direction:column;background:#181818;border-left:1px solid #2b2b2b;overflow-y:auto;overflow-x:hidden;padding:2px 0;",
            Children = rows,
        };
        sidebar.Attributes["data-slot"] = "terminal-session-list";
        return sidebar;
    }

    private Node BuildFindBar(string query, int matchCount, int selectedIndex)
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
                ? "font-size:11px;color:#f48771;min-width:42px;text-align:center;flex-shrink:0;"
                : "font-size:11px;color:#cccccc;min-width:42px;text-align:center;flex-shrink:0;",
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
            Style = "display:flex;flex-direction:row;align-items:center;gap:4px;height:28px;flex-shrink:0;padding:0 8px;background:#252526;border-bottom:1px solid #2b2b2b;",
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

    private Node BuildDetectedLinksBar(IReadOnlyList<TerminalFileLink> links)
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
                new Text(link.DisplayText) { Style = $"text-decoration:underline;font-family:{owner.ResolveTerminalFontFamilyOnUi()};font-size:11px;color:#4daafc;" });
            linkBtn.Key = $"tlink:{link.ResolvedPath}:{link.Line}:{link.Column}";
            linkBtn.Style = "height:18px;padding:0 6px;border-radius:3px;background:#1f2a38;border:1px solid #2b4c73;flex-shrink:0;";
            linkBtn.Attributes["data-slot"] = "terminal-file-link";
            linkBtn.Attributes["data-path"] = link.ResolvedPath;
            linkBtn.Attributes["data-line"] = link.Line.ToString(CultureInfo.InvariantCulture);
            linkBtn.Attributes["data-column"] = link.Column.ToString(CultureInfo.InvariantCulture);
            items.Add(linkBtn);
        }

        var bar = new Div
        {
            Key = "terminal-links-bar",
            Style = "display:flex;flex-direction:row;align-items:center;gap:6px;height:24px;flex-shrink:0;padding:0 10px;background:#1c1c1e;border-bottom:1px solid #2b2b2b;overflow-x:auto;overflow-y:hidden;color:#858585;",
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
        float usableW = MathF.Max(0f, rect.Width - TerminalPadding * 2f);
        float usableH = MathF.Max(0f, rect.Height - TerminalPadding * 2f);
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

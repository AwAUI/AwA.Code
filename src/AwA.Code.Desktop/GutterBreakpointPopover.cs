using System.Globalization;
using AwA.Arc;
using AwA.Code.Core;
using AwA.Code.Core.Debug;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// Active field edited inside the inline gutter breakpoint popover.
/// </summary>
public enum GutterBreakpointEditMode : byte
{
    Condition = 0,
    HitCount = 1,
    LogMessage = 2,
}

/// <summary>
/// Immutable reactive state for the inline gutter Conditional / HitCount / Logpoint breakpoint editor.
/// </summary>
public sealed record GutterBreakpointEditorState(
    long SessionId,
    string FilePath,
    int LineNumber,
    GutterBreakpointEditMode ActiveMode,
    string ConditionDraft,
    string HitConditionDraft,
    string LogMessageDraft)
{
    internal EditorTab? SourceTab { get; init; }

    public string ActiveDraft => ActiveMode switch
    {
        GutterBreakpointEditMode.HitCount => HitConditionDraft,
        GutterBreakpointEditMode.LogMessage => LogMessageDraft,
        _ => ConditionDraft,
    };
}

/// <summary>
/// Theme-reactive chrome palette for the inline gutter breakpoint editor bar.
/// </summary>
internal readonly record struct GutterBreakpointPalette(
    string SurfaceBg,
    string Border,
    string AccentBorder,
    string Text,
    string TextMuted,
    string TabBg,
    string TabActiveBg,
    string TabActiveText,
    string BadgeBg,
    string BadgeText,
    string Shadow)
{
    public static readonly GutterBreakpointPalette DarkModern = new(
        SurfaceBg: "#252526",
        Border: "#454545",
        AccentBorder: "#e51400",
        Text: "#d4d4d4",
        TextMuted: "#9d9d9d",
        TabBg: "transparent",
        TabActiveBg: "#37373d",
        TabActiveText: "#ffffff",
        BadgeBg: "#3c1f1e",
        BadgeText: "#f48771",
        Shadow: "0 6px 20px rgba(0, 0, 0, 0.45)");

    public static readonly GutterBreakpointPalette LightModern = new(
        SurfaceBg: "#f3f3f3",
        Border: "#d0d0d0",
        AccentBorder: "#e51400",
        Text: "#1f1f1f",
        TextMuted: "#616161",
        TabBg: "transparent",
        TabActiveBg: "#e4e6f1",
        TabActiveText: "#1f1f1f",
        BadgeBg: "#fdecec",
        BadgeText: "#a1260d",
        Shadow: "0 6px 18px rgba(0, 0, 0, 0.16)");

    public static readonly GutterBreakpointPalette HighContrast = new(
        SurfaceBg: "#000000",
        Border: "#6fc3df",
        AccentBorder: "#f38518",
        Text: "#ffffff",
        TextMuted: "#e5e5e5",
        TabBg: "#000000",
        TabActiveBg: "#264f78",
        TabActiveText: "#ffffff",
        BadgeBg: "#000000",
        BadgeText: "#ff6b6b",
        Shadow: "none");

    public static GutterBreakpointPalette ForThemeKind(string themeKind) => themeKind switch
    {
        "light" => LightModern,
        "hc" => HighContrast,
        _ => DarkModern,
    };
}

/// <summary>
/// Inline VS Code-style Breakpoint Editor bar anchored inside <see cref="EditorPane"/> for editing
/// conditional expressions, hit-count conditions, and logpoint messages directly at the target line.
/// </summary>
internal sealed partial class GutterBreakpointPopover(
    Workbench owner,
    EditorTab hostTab,
    GutterBreakpointEditorState state) : Component
{
    private const double EstimatedBarHeightPx = 68.0;

    private readonly Ref<Element> inputRef = new();
    private Workbench owner = owner;
    private EditorTab hostTab = hostTab;
    private GutterBreakpointEditorState state = state;

    protected override bool CanAdoptProps(Component other) =>
        other is GutterBreakpointPopover next &&
        ReferenceEquals(owner, next.owner) &&
        ReferenceEquals(hostTab, next.hostTab) &&
        state.SessionId == next.state.SessionId;

    protected override void AdoptProps(Component other)
    {
        var next = (GutterBreakpointPopover)other;
        owner = next.owner;
        hostTab = next.hostTab;
        state = next.state;
    }

    protected override void OnMount()
    {
        Reactive.CurrentThreadDispatcher?.Post(() => inputRef.Current?.Focus());
    }

    private double ComputeTopOffsetPx(int lineNumber)
    {
        var sourceEditor = hostTab.View;
        var viewState = sourceEditor?.CaptureViewState();
        double fontSize = sourceEditor is not null && sourceEditor.FontSize > 0 ? sourceEditor.FontSize : 13.0;
        double lineHeight = sourceEditor is not null && sourceEditor.LineHeightPx > 0
            ? sourceEditor.LineHeightPx
            : Math.Max(19.0, fontSize * 1.45);

        int firstVisibleLine = viewState?.FirstVisiblePosition.LineNumber ?? 1;
        double deltaTop = viewState?.FirstVisibleLineDeltaTop ?? 0.0;
        int relativeLines = Math.Max(0, lineNumber - firstVisibleLine);
        double anchorBottomY = (relativeLines + 1) * lineHeight - deltaTop + 4.0;

        double paneHeight = 0;
        if (hostTab.Group.Bounds.Current is { } groupEl)
        {
            var rect = groupEl.GetBoundingClientRect();
            if (rect.Height > 0)
                paneHeight = Math.Max(0, rect.Height - 57.0);
        }

        if (paneHeight > EstimatedBarHeightPx + 20.0)
            return Math.Clamp(anchorBottomY, 12.0, paneHeight - EstimatedBarHeightPx - 8.0);

        return Math.Clamp(anchorBottomY, 12.0, 140.0);
    }

    protected override Node Build()
    {
        _ = owner.AppearanceRevisionState.Value;
        var live = owner.ActiveGutterBreakpointEditorState.Value;
        if (live is null || live.SessionId != state.SessionId)
            return new Fragment();

        state = live;

        UseEffect(() =>
        {
            bool cancelled = false;
            Reactive.CurrentThreadDispatcher?.Post(() =>
            {
                if (!cancelled)
                    inputRef.Current?.Focus();
            });
            return () => cancelled = true;
        }, live.SessionId, live.ActiveMode);

        var themeKind = Workbench.ResolveTerminalThemeKind(owner.EffectiveColorThemeIdOnUi);
        var palette = GutterBreakpointPalette.ForThemeKind(themeKind);
        double topPx = ComputeTopOffsetPx(live.LineNumber);

        var (modeAttr, placeholder) = live.ActiveMode switch
        {
            GutterBreakpointEditMode.HitCount => ("hitCount", owner.L("breakpoint.hitPlaceholder")),
            GutterBreakpointEditMode.LogMessage => ("logMessage", owner.L("breakpoint.logPlaceholder")),
            _ => ("condition", owner.L("breakpoint.conditionPlaceholder")),
        };

        var condBtn = BuildModeTab(
            label: owner.L("breakpoint.expression"),
            slot: "gutter-breakpoint-mode-condition",
            active: live.ActiveMode == GutterBreakpointEditMode.Condition,
            hasDraft: !string.IsNullOrWhiteSpace(live.ConditionDraft),
            palette: palette,
            onClick: () => owner.SetGutterBreakpointEditorModeOnUi(GutterBreakpointEditMode.Condition));

        var hitBtn = BuildModeTab(
            label: owner.L("breakpoint.hitCount"),
            slot: "gutter-breakpoint-mode-hitcount",
            active: live.ActiveMode == GutterBreakpointEditMode.HitCount,
            hasDraft: !string.IsNullOrWhiteSpace(live.HitConditionDraft),
            palette: palette,
            onClick: () => owner.SetGutterBreakpointEditorModeOnUi(GutterBreakpointEditMode.HitCount));

        var logBtn = BuildModeTab(
            label: owner.L("breakpoint.logMessage"),
            slot: "gutter-breakpoint-mode-logmessage",
            active: live.ActiveMode == GutterBreakpointEditMode.LogMessage,
            hasDraft: !string.IsNullOrEmpty(live.LogMessageDraft),
            palette: palette,
            onClick: () => owner.SetGutterBreakpointEditorModeOnUi(GutterBreakpointEditMode.LogMessage));

        var lineBadge = new Div
        {
            Style = $"display:inline-flex;align-items:center;height:18px;padding:0 6px;border-radius:3px;background:{palette.BadgeBg};color:{palette.BadgeText};font-size:11px;font-weight:600;flex-shrink:0;",
            Children =
            [
                new Text(string.Create(CultureInfo.InvariantCulture, $"L{live.LineNumber}")),
            ],
        };
        lineBadge.Attributes["data-slot"] = "gutter-breakpoint-line";

        var saveBtn = new Button
        {
            Class = "wb-button wb-tool",
            Style = $"height:22px;padding:0 8px;border-radius:3px;font-size:11px;gap:4px;color:{palette.TabActiveText};background:{palette.TabActiveBg};border:1px solid {palette.Border};",
            OnClick = e =>
            {
                e.StopPropagation();
                owner.CommitGutterBreakpointEditorOnUi();
            },
            Children =
            [
                Workbench.Glyph(ArcIcons.Check, 12),
                new Text(owner.L("breakpoint.save")),
            ],
        };
        saveBtn.Attributes["type"] = "button";
        saveBtn.Attributes["title"] = owner.L("breakpoint.saveTitle");
        saveBtn.Attributes["aria-label"] = owner.L("breakpoint.saveAria");
        saveBtn.Attributes["data-slot"] = "gutter-breakpoint-save";

        var closeBtn = new Button
        {
            Class = "wb-button wb-tool",
            Style = $"width:22px;height:22px;justify-content:center;border-radius:3px;color:{palette.TextMuted};",
            OnClick = e =>
            {
                e.StopPropagation();
                owner.CloseGutterBreakpointEditorOnUi(restoreEditorFocus: true);
            },
            Children = [Workbench.Glyph(ArcIcons.X, 13)],
        };
        closeBtn.Attributes["type"] = "button";
        closeBtn.Attributes["title"] = owner.L("breakpoint.cancelTitle");
        closeBtn.Attributes["aria-label"] = owner.L("breakpoint.cancelAria");
        closeBtn.Attributes["data-slot"] = "gutter-breakpoint-close";

        var topRow = new Div
        {
            Class = "wb-gutter-bp-header",
            Style = $"display:flex;flex-direction:row;align-items:center;gap:4px;height:26px;padding:0 8px;border-bottom:1px solid {palette.Border};",
            Children =
            [
                Workbench.Glyph(ArcIcons.CircleDot, 13),
                lineBadge,
                condBtn,
                hitBtn,
                logBtn,
                new Div { Class = "wb-fill" },
                saveBtn,
                closeBtn,
            ],
        };

        var inputAttrs = new AttributeDictionary
        {
            ["data-slot"] = "gutter-breakpoint-input",
            ["aria-label"] = owner.L("breakpoint.inputAria"),
        };
        var input = new AwA.Arc.Input
        {
            Ref = inputRef,
            Size = ControlSize.Small,
            Value = live.ActiveDraft,
            Placeholder = placeholder,
            ValueChanged = owner.SetGutterBreakpointEditorDraftOnUi,
            OnSubmit = _ => owner.CommitGutterBreakpointEditorOnUi(),
            Rest = inputAttrs,
        };

        var inputRow = new Div
        {
            Class = "wb-gutter-bp-input-row",
            Style = "display:flex;flex-direction:row;align-items:center;padding:6px 8px;gap:6px;",
            Children =
            [
                new Div { Style = "flex:1;min-width:0;", Children = [input] },
            ],
        };

        var root = new Div
        {
            Class = "wb-gutter-bp-editor",
            Style = string.Create(
                CultureInfo.InvariantCulture,
                $"position:absolute;left:14px;right:20px;top:{topPx:0.#}px;z-index:43;display:flex;flex-direction:column;background:{palette.SurfaceBg};border:1px solid {palette.Border};border-left:3px solid {palette.AccentBorder};border-radius:4px;box-shadow:{palette.Shadow};color:{palette.Text};overflow:hidden;"),
            OnPointerDown = e => e.StopPropagation(),
            OnKeyDownCapture = e =>
            {
                if (e.PhysicalKey == PhysicalKey.Escape)
                {
                    e.PreventDefault();
                    e.StopPropagation();
                    owner.CloseGutterBreakpointEditorOnUi(restoreEditorFocus: true);
                }
            },
            Children = [topRow, inputRow],
        };
        root.Attributes["data-slot"] = "gutter-breakpoint-editor";
        root.Attributes["data-theme"] = themeKind;
        root.Attributes["data-line"] = live.LineNumber.ToString(CultureInfo.InvariantCulture);
        root.Attributes["data-mode"] = modeAttr;
        root.Attributes["data-path"] = live.FilePath;
        return root;
    }

    private static Button BuildModeTab(
        string label,
        string slot,
        bool active,
        bool hasDraft,
        in GutterBreakpointPalette palette,
        Action onClick)
    {
        var displayLabel = hasDraft ? $"{label} ●" : label;
        var btn = new Button
        {
            Class = active ? "wb-button wb-gutter-bp-mode wb-gutter-bp-mode-active" : "wb-button wb-gutter-bp-mode",
            Style = active
                ? $"height:20px;padding:0 8px;border-radius:3px;font-size:11px;font-weight:600;background:{palette.TabActiveBg};color:{palette.TabActiveText};"
                : $"height:20px;padding:0 8px;border-radius:3px;font-size:11px;background:{palette.TabBg};color:{palette.TextMuted};",
            OnClick = e =>
            {
                e.StopPropagation();
                onClick();
            },
            Children = [new Text(displayLabel)],
        };
        btn.Attributes["type"] = "button";
        btn.Attributes["data-slot"] = slot;
        btn.Attributes["aria-pressed"] = active ? "true" : "false";
        return btn;
    }
}

public sealed partial class Workbench
{
    private readonly State<GutterBreakpointEditorState?> activeGutterBreakpointEditor = new((GutterBreakpointEditorState?)null);
    private long nextGutterBreakpointEditorSessionId;

    internal State<GutterBreakpointEditorState?> ActiveGutterBreakpointEditorState => activeGutterBreakpointEditor;
    public GutterBreakpointEditorState? ActiveGutterBreakpointEditor => activeGutterBreakpointEditor.Peek();
    public bool IsGutterBreakpointEditorOpen => activeGutterBreakpointEditor.Peek() is not null;

    /// <summary>
    /// Opens the inline Conditional / HitCount / Logpoint breakpoint editor bar for <paramref name="filePath"/>
    /// at 1-based <paramref name="lineNumber"/>, pre-populating any existing breakpoint details from <see cref="BreakpointStore"/>.
    /// </summary>
    public void OpenGutterBreakpointEditorOnUi(
        string filePath,
        int lineNumber,
        GutterBreakpointEditMode initialMode = GutterBreakpointEditMode.Condition) =>
        OpenGutterBreakpointEditorOnUi(filePath, lineNumber, initialMode, sourceTab: null);

    /// <summary>
    /// Opens the inline breakpoint editor at the active editor tab's primary cursor line.
    /// </summary>
    public void OpenGutterBreakpointEditorAtActiveEditorOnUi(
        GutterBreakpointEditMode initialMode = GutterBreakpointEditMode.Condition)
    {
        var activeTab = current.Peek();
        if (activeTab is null || activeTab.Session.IsDisposed || string.IsNullOrWhiteSpace(activeTab.Document.Path))
            return;

        int line = GetPrimaryCursorLineNumber(activeTab);
        OpenGutterBreakpointEditorOnUi(activeTab.Document.Path, line, initialMode, activeTab);
    }

    internal void OpenGutterBreakpointEditorOnUi(
        string filePath,
        int lineNumber,
        GutterBreakpointEditMode initialMode,
        EditorTab? sourceTab)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        int safeLine = Math.Max(1, lineNumber);

        void DoOpen()
        {
            EnsureDebugServiceInitialized();
            var existing = BreakpointStore.GetBreakpointsForFile(filePath)
                .FirstOrDefault(b => b.Line == safeLine);

            var resolvedTab = sourceTab ?? ResolveTabForBreakpointEditorOnUi(filePath);

            if (activeGitGutterPeek.Peek() is not null)
                activeGitGutterPeek.Value = null;

            activeGutterBreakpointEditor.Value = new GutterBreakpointEditorState(
                SessionId: Interlocked.Increment(ref nextGutterBreakpointEditorSessionId),
                FilePath: filePath,
                LineNumber: safeLine,
                ActiveMode: initialMode,
                ConditionDraft: existing?.Condition ?? string.Empty,
                HitConditionDraft: existing?.HitCondition ?? string.Empty,
                LogMessageDraft: existing?.LogMessage ?? string.Empty)
            {
                SourceTab = resolvedTab,
            };

            if (resolvedTab is not null && !resolvedTab.Session.IsDisposed)
            {
                resolvedTab.View?.RevealLineInCenterIfOutsideViewport(
                    Math.Clamp(safeLine, 1, Math.Max(1, resolvedTab.Session.LineCountSafe())));
            }
        }

        if (uiDispatcher.CheckAccess() || !uiDispatcher.IsAlive)
            DoOpen();
        else
            RunDebugUiMutation(DoOpen);
    }

    /// <summary>
    /// Switches the active field inside the open gutter breakpoint editor (<c>Condition</c>, <c>HitCount</c>, or <c>LogMessage</c>).
    /// </summary>
    public void SetGutterBreakpointEditorModeOnUi(GutterBreakpointEditMode mode)
    {
        void DoSet()
        {
            if (activeGutterBreakpointEditor.Peek() is not { } currentEditor || currentEditor.ActiveMode == mode)
                return;
            activeGutterBreakpointEditor.Value = currentEditor with { ActiveMode = mode };
        }

        if (uiDispatcher.CheckAccess() || !uiDispatcher.IsAlive)
            DoSet();
        else
            RunDebugUiMutation(DoSet);
    }

    /// <summary>
    /// Updates the draft value for the currently active edit mode inside the inline gutter breakpoint popover.
    /// </summary>
    public void SetGutterBreakpointEditorDraftOnUi(string? text)
    {
        var normalized = text ?? string.Empty;

        void DoSet()
        {
            if (activeGutterBreakpointEditor.Peek() is not { } currentEditor)
                return;

            var updated = currentEditor.ActiveMode switch
            {
                GutterBreakpointEditMode.HitCount => currentEditor with { HitConditionDraft = normalized },
                GutterBreakpointEditMode.LogMessage => currentEditor with { LogMessageDraft = normalized },
                _ => currentEditor with { ConditionDraft = normalized },
            };

            if (updated != currentEditor)
                activeGutterBreakpointEditor.Value = updated;
        }

        if (uiDispatcher.CheckAccess() || !uiDispatcher.IsAlive)
            DoSet();
        else
            RunDebugUiMutation(DoSet);
    }

    /// <summary>
    /// Commits the open inline gutter breakpoint popover: ensures a breakpoint exists at <c>(filePath, lineNumber)</c>
    /// (toggling on if needed), persists Condition / HitCondition / LogMessage via
    /// <see cref="SetDebugBreakpointDetailsOnUi"/>, and closes the popover.
    /// </summary>
    public WorkspaceBreakpoint? CommitGutterBreakpointEditorOnUi()
    {
        var editor = activeGutterBreakpointEditor.Peek();
        if (editor is null)
            return null;

        EnsureDebugServiceInitialized();

        bool exists = false;
        var existingList = BreakpointStore.GetBreakpointsForFile(editor.FilePath);
        for (int i = 0; i < existingList.Count; i++)
        {
            if (existingList[i].Line == editor.LineNumber)
            {
                exists = true;
                break;
            }
        }

        if (!exists)
            ToggleBreakpoint(editor.FilePath, editor.LineNumber);

        var updated = SetDebugBreakpointDetailsOnUi(
            editor.FilePath,
            editor.LineNumber,
            editor.ConditionDraft,
            editor.HitConditionDraft,
            editor.LogMessageDraft);

        CloseGutterBreakpointEditorOnUi(restoreEditorFocus: true);
        return updated;
    }

    /// <summary>
    /// Cancels and closes the inline gutter breakpoint editor cleanly without modifying breakpoints.
    /// </summary>
    public void CloseGutterBreakpointEditorOnUi(bool restoreEditorFocus = false)
    {
        void DoClose()
        {
            var previous = activeGutterBreakpointEditor.Peek();
            if (previous is not null)
                activeGutterBreakpointEditor.Value = null;

            if (restoreEditorFocus &&
                previous?.SourceTab is { } sourceTab &&
                !sourceTab.Session.IsDisposed &&
                !IsTeardownStarted &&
                WindowScope.IsActive)
            {
                sourceTab.View?.FocusEditor();
            }
        }

        if (uiDispatcher.CheckAccess() || !uiDispatcher.IsAlive)
            DoClose();
        else
            RunDebugUiMutation(DoClose);
    }

    internal void OnEditorPaneUnmountedForGutterBreakpointEditorOnUi(EditorTab tab)
    {
        if (activeGutterBreakpointEditor.Peek() is { } editor && ReferenceEquals(editor.SourceTab, tab))
            activeGutterBreakpointEditor.Value = null;
    }

    private EditorTab? ResolveTabForBreakpointEditorOnUi(string filePath)
    {
        var activeTab = current.Peek();
        if (activeTab is not null &&
            !activeTab.Session.IsDisposed &&
            Documents.PathComparer.Equals(activeTab.Document.Path, filePath))
        {
            return activeTab;
        }

        var openTabs = tabs.Peek();
        for (int i = 0; i < openTabs.Length; i++)
        {
            var candidate = openTabs[i];
            if (!candidate.Session.IsDisposed &&
                Documents.PathComparer.Equals(candidate.Document.Path, filePath))
            {
                return candidate;
            }
        }

        return activeTab;
    }
}

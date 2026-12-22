using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Svg = AwAUI.UI.Svg;

namespace AwA.Code.Desktop;

public sealed partial class Workbench
{
    // Lazily parsed per-platform caption glyphs so macOS never parses Windows SVGs and startup never parses unhovered glyphs.
    private static class MacChromeGlyphs
    {
        internal static readonly SvgDocument Close = SvgDocument.Parse(
            "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"8\" height=\"8\" viewBox=\"0 0 8 8\" fill=\"none\">" +
            "<path d=\"M2 2L6 6M6 2L2 6\" stroke=\"currentColor\" stroke-width=\"1.45\" stroke-linecap=\"round\"/></svg>");

        internal static readonly SvgDocument Minimize = SvgDocument.Parse(
            "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"8\" height=\"8\" viewBox=\"0 0 8 8\" fill=\"none\">" +
            "<path d=\"M1.6 4H6.4\" stroke=\"currentColor\" stroke-width=\"1.5\" stroke-linecap=\"round\"/></svg>");

        internal static readonly SvgDocument Expand = SvgDocument.Parse(
            "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"8\" height=\"8\" viewBox=\"0 0 8 8\" fill=\"currentColor\">" +
            "<path d=\"M1.7 5.1V2.2C1.7 1.92 1.92 1.7 2.2 1.7H5.1L1.7 5.1Z\"/>" +
            "<path d=\"M6.3 2.9V5.8C6.3 6.08 6.08 6.3 5.8 6.3H2.9L6.3 2.9Z\"/></svg>");

        internal static readonly SvgDocument Restore = SvgDocument.Parse(
            "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"8\" height=\"8\" viewBox=\"0 0 8 8\" fill=\"currentColor\">" +
            "<path d=\"M1.4 3.8H3.8V1.4L1.4 3.8Z\"/>" +
            "<path d=\"M6.6 4.2H4.2V6.6L6.6 4.2Z\"/></svg>");
    }

    private static class WinChromeGlyphs
    {
        internal static readonly SvgDocument Minimize = SvgDocument.Parse(
            "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"10\" height=\"10\" viewBox=\"0 0 10 10\" fill=\"none\">" +
            "<path d=\"M1 5.5H9\" stroke=\"currentColor\" stroke-width=\"1.1\" stroke-linecap=\"square\"/></svg>");

        internal static readonly SvgDocument Maximize = SvgDocument.Parse(
            "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"10\" height=\"10\" viewBox=\"0 0 10 10\" fill=\"none\">" +
            "<rect x=\"1.5\" y=\"1.5\" width=\"7\" height=\"7\" rx=\"0.75\" stroke=\"currentColor\" stroke-width=\"1.1\"/></svg>");

        internal static readonly SvgDocument Restore = SvgDocument.Parse(
            "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"10\" height=\"10\" viewBox=\"0 0 10 10\" fill=\"none\">" +
            "<rect x=\"1.5\" y=\"3\" width=\"5.5\" height=\"5.5\" rx=\"0.6\" stroke=\"currentColor\" stroke-width=\"1.1\"/>" +
            "<path d=\"M3.2 3V2C3.2 1.72 3.42 1.5 3.7 1.5H8C8.28 1.5 8.5 1.72 8.5 2V6.3C8.5 6.58 8.28 6.8 8 6.8H7\" stroke=\"currentColor\" stroke-width=\"1.1\" stroke-linecap=\"round\"/></svg>");

        internal static readonly SvgDocument Close = SvgDocument.Parse(
            "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"10\" height=\"10\" viewBox=\"0 0 10 10\" fill=\"none\">" +
            "<path d=\"M1.8 1.8L8.2 8.2M8.2 1.8L1.8 8.2\" stroke=\"currentColor\" stroke-width=\"1.15\" stroke-linecap=\"round\"/></svg>");
    }

    private static SvgDocument MacCloseGlyph => MacChromeGlyphs.Close;
    private static SvgDocument MacMinimizeGlyph => MacChromeGlyphs.Minimize;
    private static SvgDocument MacExpandGlyph => MacChromeGlyphs.Expand;
    private static SvgDocument MacRestoreGlyph => MacChromeGlyphs.Restore;
    private static SvgDocument WinMinimizeGlyph => WinChromeGlyphs.Minimize;
    private static SvgDocument WinMaximizeGlyph => WinChromeGlyphs.Maximize;
    private static SvgDocument WinRestoreGlyph => WinChromeGlyphs.Restore;
    private static SvgDocument WinCloseGlyph => WinChromeGlyphs.Close;

    private readonly State<bool> windowActive = new(true);
    private readonly State<bool> windowMaximized = new(false);
    private readonly State<bool> windowFullScreen = new(false);
    private readonly State<bool> trafficLightsHovered = new(false);
    private long lastTitleBarPointerDownTick;
    private Point lastTitleBarPointerDownPos;
    private string? lastScheduledHostWindowTitle;
    private string? lastAppliedHostClearColor;
    private Element? lastAppliedHostClearRoot;
    private Color? lastAppliedHostClearRgb;

    private Window? ActiveHostWindow => window ?? HostWindow;

    internal bool IsCustomWindowChromeEnabled => options.UseCustomWindowChrome;

    internal static WindowDecorations ResolveWindowDecorations(
        bool useCustomChrome,
        bool isWindows,
        bool isWindows11)
    {
        if (!useCustomChrome)
            return WindowDecorations.System;
        // On Windows 11 (build >= 22000), ExtendClientArea preserves WS_OVERLAPPEDWINDOW +
        // WM_NCCALCSIZE (0px top inset) + WM_NCHITTEST so dragging the custom title bar to the
        // top edge auto-maximizes, edge snapping works, and hovering maximize opens Snap Layouts.
        // On Windows 10 (build < 22000), ExtendClientArea leaves a visible DWM non-client border
        // and 1px top inset (without DWMWA_BORDER_COLOR support) that stacks into an extra outer
        // border around our custom frame; use WindowDecorations.None there with interactive grips.
        return isWindows && isWindows11
            ? WindowDecorations.ExtendClientArea
            : WindowDecorations.None;
    }

    internal static WindowDecorations ResolveWindowDecorations(bool useCustomChrome, bool isWindows) =>
        ResolveWindowDecorations(
            useCustomChrome,
            isWindows,
            isWindows11: isWindows && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000));

    internal bool UseMacWindowControls =>
        options.UseMacWindowControlsOverride ?? OperatingSystem.IsMacOS();

    private bool UsesNativeExtendedTitleBarOnUi =>
        IsCustomWindowChromeEnabled &&
        (ActiveHostWindow is { } w
            ? w.Options.Decorations == WindowDecorations.ExtendClientArea
            : OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) && !UseMacWindowControls);

    private bool IsRoundedFrameActiveOnUi
    {
        get
        {
            if (!IsCustomWindowChromeEnabled) return false;
            if (windowMaximized.Value || windowFullScreen.Value) return false;
            if (ActiveHostWindow is { } w)
            {
                return w.Options.TransparentBackground &&
                       w.Capabilities.HasFlag(WindowCapabilities.TransparentBackground);
            }
            return !OperatingSystem.IsWindows();
        }
    }

    private bool IsNativeWindowsRoundedFrameActiveOnUi
    {
        get
        {
            if (!IsCustomWindowChromeEnabled) return false;
            if (windowMaximized.Value || windowFullScreen.Value) return false;
            if (IsRoundedFrameActiveOnUi) return false;
            return OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);
        }
    }

    private bool ShouldRenderWindowResizeGripsOnUi
    {
        get
        {
            if (!IsCustomWindowChromeEnabled) return false;
            if (windowMaximized.Value || windowFullScreen.Value) return false;
            if (options.ShowResizeGripsOverride is { } forced) return forced;
            if (ActiveHostWindow is { } w)
            {
                if (w.Options.Decorations == WindowDecorations.ExtendClientArea)
                    return false;
                return w.Capabilities.HasFlag(WindowCapabilities.InteractiveResize);
            }
            return false;
        }
    }

    private void AttachWindowChromeOnMount(Window attachedWindow)
    {
        attachedWindow.IsActiveChanged += OnHostWindowActiveChanged;
        attachedWindow.StateChanged += OnHostWindowStateChanged;
        SyncWindowChromeStateOnUi(attachedWindow);
    }

    private void DetachWindowChromeEvents(Window attachedWindow)
    {
        attachedWindow.IsActiveChanged -= OnHostWindowActiveChanged;
        attachedWindow.StateChanged -= OnHostWindowStateChanged;
    }

    private void OnHostWindowActiveChanged(Window sender, bool isActive)
    {
        Post(() =>
        {
            windowActive.Value = isActive;
            if (!isActive && trafficLightsHovered.Peek())
                trafficLightsHovered.Value = false;
            HandleHostWindowActiveChangedForMemoryOnUi(isActive);
        });
    }

    private void OnHostWindowStateChanged(Window sender)
    {
        Post(() => SyncWindowChromeStateOnUi(sender));
    }

    private void SyncWindowChromeStateOnUi(Window sender)
    {
        windowActive.Value = sender.IsActive;
        var state = sender.WindowState;
        windowFullScreen.Value = state == WindowState.FullScreen;
        windowMaximized.Value = state == WindowState.Maximized || sender.IsMaximized;
        SyncHostClearColorOnUi(sender);
    }

    private void SyncHostClearColorOnUi(Window? sender = null)
    {
        var w = sender ?? ActiveHostWindow;
        var rootEl = Root?.RootElement;
        bool roundedTransparent = IsCustomWindowChromeEnabled &&
            !windowMaximized.Peek() &&
            !windowFullScreen.Peek() &&
            (w is null
                ? !OperatingSystem.IsWindows()
                : w.Options.TransparentBackground &&
                  w.Capabilities.HasFlag(WindowCapabilities.TransparentBackground));

        string cssColor;
        Color clearColor;
        if (roundedTransparent)
        {
            cssColor = "transparent";
            clearColor = Color.Transparent;
        }
        else
        {
            var themeDesc = BuiltInColorThemeCatalog.ResolveDescriptor(ResolvedActiveColorThemeIdOnUi);
            cssColor = themeDesc.Chrome;
            clearColor = new Color(themeDesc.HostClearRgb.R, themeDesc.HostClearRgb.G, themeDesc.HostClearRgb.B, 255);
        }

        if (rootEl is not null &&
            (!ReferenceEquals(lastAppliedHostClearRoot, rootEl) ||
             !string.Equals(lastAppliedHostClearColor, cssColor, StringComparison.Ordinal)))
        {
            rootEl.SetStyleOverride("background-color", cssColor);
            lastAppliedHostClearRoot = rootEl;
            lastAppliedHostClearColor = cssColor;
        }

        if (w?.Host is { } host && lastAppliedHostClearRgb != clearColor)
        {
            host.ClearColor = clearColor;
            lastAppliedHostClearRgb = clearColor;
        }
    }

    /// <summary>
    /// Applies <c>window.zoomLevel</c> to the whole window, matching VS Code/Electron page zoom: the host lays the
    /// workbench out in a viewport divided by <paramref name="zoomScale"/> and rasterizes it at the DPI scale times
    /// <paramref name="zoomScale"/>, so every px value (sidebar, tabs, menus, status bar, Markdown preview, overlays
    /// and portals) scales together with crisp text and correctly mapped pointer input.
    /// </summary>
    private void SyncHostContentScaleOnUi(double zoomScale)
    {
        if ((Root?.Host ?? ActiveHostWindow?.Host) is { } host)
            host.ContentScale = zoomScale;
    }

    private void SyncHostWindowTitleOnUi()
    {
        var w = ActiveHostWindow;
        if (w is null) return;

        var activeTab = current.Peek();
        var activeFileName = activeTab?.Document.Name;
        var workspaceName = FolderName;
        string nextTitle;
        if (!string.IsNullOrWhiteSpace(activeFileName) && !string.IsNullOrWhiteSpace(workspaceName))
            nextTitle = $"{activeFileName} — {workspaceName} — AwA.Code";
        else if (!string.IsNullOrWhiteSpace(activeFileName))
            nextTitle = $"{activeFileName} — AwA.Code";
        else if (!string.IsNullOrWhiteSpace(workspaceName))
            nextTitle = $"{workspaceName} — AwA.Code";
        else
            nextTitle = "AwA.Code";

        if (string.Equals(lastScheduledHostWindowTitle, nextTitle, StringComparison.Ordinal) ||
            string.Equals(w.Title, nextTitle, StringComparison.Ordinal))
        {
            return;
        }

        // Defer native window title updates out of Build()/RunFrame() so Win32 SetWindowTextW
        // never dispatches synchronous WM_SETTEXT/UIA hooks mid-frame.
        lastScheduledHostWindowTitle = nextTitle;
        Post(() =>
        {
            var targetWindow = ActiveHostWindow;
            var desired = lastScheduledHostWindowTitle;
            if (targetWindow is null || desired is null) return;
            if (!string.Equals(targetWindow.Title, desired, StringComparison.Ordinal))
                targetWindow.Title = desired;
        });
    }

    private static void StopTitleBarDrag(PointerEvent e) => e.StopPropagation();

    private void OnTitleBarPointerDown(PointerEvent e)
    {
        if (!IsCustomWindowChromeEnabled || e.Button != PointerButtons.Left || e.IsSynthetic)
            return;

        long now = Environment.TickCount64;
        var deltaX = e.Position.X - lastTitleBarPointerDownPos.X;
        var deltaY = e.Position.Y - lastTitleBarPointerDownPos.Y;
        bool isDoubleClick = lastTitleBarPointerDownTick > 0 &&
            (now - lastTitleBarPointerDownTick) <= 400 &&
            (deltaX * deltaX + deltaY * deltaY) <= 36f;

        if (isDoubleClick)
        {
            lastTitleBarPointerDownTick = 0;
            ToggleMaximizeWindowOnUi();
            return;
        }

        lastTitleBarPointerDownTick = now;
        lastTitleBarPointerDownPos = e.Position;
        ActiveHostWindow?.BeginDragMove();
    }

    internal void MinimizeWindowOnUi()
    {
        ActiveHostWindow?.Minimize();
    }

    internal void ToggleMaximizeWindowOnUi()
    {
        if (ActiveHostWindow is { } w)
        {
            w.ToggleMaximize();
            windowMaximized.Value = w.IsMaximized || w.WindowState == WindowState.Maximized;
            windowFullScreen.Value = w.WindowState == WindowState.FullScreen;
            SyncHostClearColorOnUi(w);
        }
        else
        {
            windowMaximized.Value = !windowMaximized.Peek();
        }
    }

    internal void CloseWindowFromChromeOnUi()
    {
        ActiveHostWindow?.Close();
    }

    private Node BuildMacTrafficLightsOnUi()
    {
        bool active = windowActive.Value;
        bool hovered = trafficLightsHovered.Value;
        bool maximized = windowMaximized.Value || windowFullScreen.Value;
        bool showMuted = !active && !hovered;

        var closeBtn = new Button
        {
            Class = showMuted ? "wb-tl-btn wb-tl-inactive" : "wb-tl-btn wb-tl-close",
            OnPointerDown = StopTitleBarDrag,
            OnClick = _ => CloseWindowFromChromeOnUi(),
            Children = hovered
                ? [new Svg(MacCloseGlyph) { Class = "wb-tl-glyph wb-tl-glyph-close" }]
                : [],
        };
        closeBtn.Attributes["aria-label"] = L("window.chrome.close");
        closeBtn.Attributes["data-slot"] = "window-chrome-close";

        var minBtn = new Button
        {
            Class = showMuted ? "wb-tl-btn wb-tl-inactive" : "wb-tl-btn wb-tl-min",
            OnPointerDown = StopTitleBarDrag,
            OnClick = _ => MinimizeWindowOnUi(),
            Children = hovered
                ? [new Svg(MacMinimizeGlyph) { Class = "wb-tl-glyph wb-tl-glyph-min" }]
                : [],
        };
        minBtn.Attributes["aria-label"] = L("window.chrome.minimize");
        minBtn.Attributes["data-slot"] = "window-chrome-minimize";

        var maxBtn = new Button
        {
            Class = showMuted ? "wb-tl-btn wb-tl-inactive" : "wb-tl-btn wb-tl-max",
            OnPointerDown = StopTitleBarDrag,
            OnClick = _ => ToggleMaximizeWindowOnUi(),
            Children = hovered
                ? [new Svg(maximized ? MacRestoreGlyph : MacExpandGlyph) { Class = "wb-tl-glyph wb-tl-glyph-max" }]
                : [],
        };
        maxBtn.Attributes["aria-label"] = maximized ? L("window.chrome.restore") : L("window.chrome.maximize");
        maxBtn.Attributes["data-slot"] = "window-chrome-maximize";

        var group = new Div
        {
            Class = hovered ? "wb-traffic-lights wb-traffic-lights-hovered" : "wb-traffic-lights",
            OnPointerDown = StopTitleBarDrag,
            OnPointerEnter = _ => trafficLightsHovered.Value = true,
            OnPointerLeave = _ => trafficLightsHovered.Value = false,
            Children = [closeBtn, minBtn, maxBtn],
        };
        group.Attributes["data-slot"] = "window-chrome-mac-controls";
        group.Attributes["data-window-region"] = "client";
        return group;
    }

    private Node BuildWindowsCaptionControlsOnUi()
    {
        bool maximized = windowMaximized.Value || windowFullScreen.Value;

        var minBtn = new Button
        {
            Class = "wb-win-btn",
            OnPointerDown = StopTitleBarDrag,
            OnClick = _ => MinimizeWindowOnUi(),
            Children = [new Svg(WinMinimizeGlyph) { Class = "wb-win-glyph" }],
        };
        minBtn.Attributes["aria-label"] = L("window.chrome.minimize");
        minBtn.Attributes["data-slot"] = "window-chrome-minimize";
        minBtn.Attributes["data-window-region"] = "minimize";

        var maxBtn = new Button
        {
            Class = "wb-win-btn",
            OnPointerDown = StopTitleBarDrag,
            OnClick = _ => ToggleMaximizeWindowOnUi(),
            Children = [new Svg(maximized ? WinRestoreGlyph : WinMaximizeGlyph) { Class = "wb-win-glyph" }],
        };
        maxBtn.Attributes["aria-label"] = maximized ? L("window.chrome.restore") : L("window.chrome.maximize");
        maxBtn.Attributes["data-slot"] = "window-chrome-maximize";
        maxBtn.Attributes["data-window-region"] = "maximize";

        var closeBtn = new Button
        {
            Class = "wb-win-btn wb-win-btn-close",
            OnPointerDown = StopTitleBarDrag,
            OnClick = _ => CloseWindowFromChromeOnUi(),
            Children = [new Svg(WinCloseGlyph) { Class = "wb-win-glyph" }],
        };
        closeBtn.Attributes["aria-label"] = L("window.chrome.close");
        closeBtn.Attributes["data-slot"] = "window-chrome-close";
        closeBtn.Attributes["data-window-region"] = "close";

        var container = new Div
        {
            Class = "wb-win-controls",
            OnPointerDown = StopTitleBarDrag,
            Children = [minBtn, maxBtn, closeBtn],
        };
        container.Attributes["data-slot"] = "window-chrome-win-controls";
        container.Attributes["data-window-region"] = "client";
        return container;
    }

    private void AppendWindowResizeGripsOnUi(NodeList rootChildren)
    {
        if (!ShouldRenderWindowResizeGripsOnUi)
            return;

        rootChildren.Add(BuildResizeGrip(WindowResizeEdge.North, "wb-resize-grip wb-resize-n", "window-resize-n"));
        rootChildren.Add(BuildResizeGrip(WindowResizeEdge.South, "wb-resize-grip wb-resize-s", "window-resize-s"));
        rootChildren.Add(BuildResizeGrip(WindowResizeEdge.West, "wb-resize-grip wb-resize-w", "window-resize-w"));
        rootChildren.Add(BuildResizeGrip(WindowResizeEdge.East, "wb-resize-grip wb-resize-e", "window-resize-e"));
        rootChildren.Add(BuildResizeGrip(WindowResizeEdge.NorthWest, "wb-resize-grip wb-resize-nw", "window-resize-nw"));
        rootChildren.Add(BuildResizeGrip(WindowResizeEdge.NorthEast, "wb-resize-grip wb-resize-ne", "window-resize-ne"));
        rootChildren.Add(BuildResizeGrip(WindowResizeEdge.SouthWest, "wb-resize-grip wb-resize-sw", "window-resize-sw"));
        rootChildren.Add(BuildResizeGrip(WindowResizeEdge.SouthEast, "wb-resize-grip wb-resize-se", "window-resize-se"));
    }

    private Node BuildResizeGrip(WindowResizeEdge edge, string cssClass, string slot)
    {
        var grip = new Div
        {
            Class = cssClass,
            OnPointerDown = e =>
            {
                if (e.Button != PointerButtons.Left || e.IsSynthetic)
                    return;
                e.StopPropagation();
                ActiveHostWindow?.BeginDragResize(edge);
            },
        };
        grip.Attributes["data-slot"] = slot;
        return grip;
    }

    private string BuildWindowFrameRootClassesOnUi() =>
        ResolveWindowFrameClasses(
            customChrome: IsCustomWindowChromeEnabled,
            transparentRounded: IsRoundedFrameActiveOnUi,
            nativeWindowsRounded: IsNativeWindowsRoundedFrameActiveOnUi,
            maximized: windowMaximized.Value || windowFullScreen.Value,
            inactive: !windowActive.Value,
            nativeExtendedFrame: UsesNativeExtendedTitleBarOnUi);

    internal static string ResolveWindowFrameClasses(
        bool customChrome,
        bool transparentRounded,
        bool nativeWindowsRounded,
        bool maximized,
        bool inactive,
        bool nativeExtendedFrame = false)
    {
        if (!customChrome)
            return string.Empty;

        var parts = new List<string>(5) { "wb-frame-custom" };
        if (nativeExtendedFrame && !maximized)
            parts.Add("wb-frame-extended");
        if (!maximized)
        {
            if (transparentRounded) parts.Add("wb-frame-rounded");
            else if (nativeWindowsRounded) parts.Add("wb-frame-rounded-win");
        }
        if (maximized) parts.Add("wb-frame-maximized");
        if (inactive) parts.Add("wb-frame-inactive");
        return string.Join(' ', parts);
    }

    internal void SetWindowChromeVisualStateForTests(bool active, bool maximized = false, bool fullScreen = false)
    {
        windowActive.Value = active;
        windowMaximized.Value = maximized;
        windowFullScreen.Value = fullScreen;
    }
}

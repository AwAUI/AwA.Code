using System.Globalization;
using AwA.Arc;
using AwA.Arc.Motion;
using AwAUI.UI;

namespace AwA.Code.Desktop;

/// <summary>
/// Centralized Arc spring &amp; micro-motion definitions for the AwA.Code workbench shell.
/// Generates mathematically baked <c>linear(...)</c> spring curves from <see cref="ArcMotionPresets"/>,
/// respects <see cref="ArcThemeManager.MotionLevel"/> (<see cref="ArcMotionLevel.Full"/> /
/// <see cref="ArcMotionLevel.Reduced"/> / <see cref="ArcMotionLevel.Off"/>), and remains purely visual
/// so state changes, focus restoration, and UI tests are never delayed or blocked.
/// </summary>
public static class WorkbenchMotion
{
    public const int OverlayEnterDurationMs = 140;
    public const int BackdropFadeDurationMs = 120;
    public const int MicroTransitionDurationMs = 120;
    public const int ChevronDurationMs = 140;

    /// <summary>Baked CSS <c>linear(...)</c> curve from <see cref="ArcSpring.Snappy"/>.</summary>
    public static string SnappySpringEasing { get; } = ArcMotionPresets.Get(ArcSpring.Snappy).ToCssLinear();

    /// <summary>Baked CSS <c>linear(...)</c> curve from <see cref="ArcSpring.Smooth"/>.</summary>
    public static string SmoothSpringEasing { get; } = ArcMotionPresets.Get(ArcSpring.Smooth).ToCssLinear();

    /// <summary>Baked CSS <c>linear(...)</c> curve from <see cref="ArcSpring.Quick"/>.</summary>
    public static string QuickSpringEasing { get; } = ArcMotionPresets.Get(ArcSpring.Quick).ToCssLinear();

    /// <summary>Baked CSS <c>linear(...)</c> curve from <see cref="ArcSpring.Morph"/>.</summary>
    public static string MorphSpringEasing { get; } = ArcMotionPresets.Get(ArcSpring.Morph).ToCssLinear();

    /// <summary>Baked CSS <c>linear(...)</c> curve from <see cref="ArcSpring.Responsive"/>.</summary>
    public static string ResponsiveSpringEasing { get; } = ArcMotionPresets.Get(ArcSpring.Responsive).ToCssLinear();

    /// <summary>Baked CSS <c>linear(...)</c> curve from <see cref="ArcSpring.Gentle"/>.</summary>
    public static string GentleSpringEasing { get; } = ArcMotionPresets.Get(ArcSpring.Gentle).ToCssLinear();

    /// <summary>Standard Arc cubic-bezier fallback easing for color/opacity micro-transitions.</summary>
    public const string StandardEasing = "cubic-bezier(0.22, 1, 0.36, 1)";

    private static readonly Lazy<string> CachedStyleSheet = new(GenerateStyleSheet, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// Returns the dynamic workbench motion CSS stylesheet containing Arc spring custom properties,
    /// keyframes, and Reduced/Off motion degradation rules.
    /// </summary>
    public static string BuildStyleSheet() => CachedStyleSheet.Value;

    /// <summary>
    /// Returns the root CSS modifier class reflecting <paramref name="level"/>.
    /// </summary>
    public static string MotionRootClass(ArcMotionLevel level) => level switch
    {
        ArcMotionLevel.Reduced => "wb-motion-reduced",
        ArcMotionLevel.Off => "wb-motion-off",
        _ => string.Empty,
    };

    /// <summary>
    /// Returns a compact CSS inline style rotating a right-pointing chevron glyph to 90deg when expanded.
    /// </summary>
    public static string ChevronStyle(bool expanded, int size, ArcMotionLevel level)
    {
        int deg = expanded ? 90 : 0;
        var sz = size.ToString(CultureInfo.InvariantCulture);
        return level switch
        {
            ArcMotionLevel.Off => $"width:{sz}px;height:{sz}px;flex-shrink:0;pointer-events:none;transform:rotate({deg}deg);",
            ArcMotionLevel.Reduced => $"width:{sz}px;height:{sz}px;flex-shrink:0;pointer-events:none;transform:rotate({deg}deg);",
            _ => $"width:{sz}px;height:{sz}px;flex-shrink:0;pointer-events:none;transform:rotate({deg}deg);transition:transform {ChevronDurationMs}ms var(--wb-ease-snappy);",
        };
    }

    /// <summary>
    /// Builds a sleek 2px VS Code indeterminate blue progress bar strip when <paramref name="active"/> is true.
    /// Returns a hidden placeholder node when inactive so surrounding layout stays stable.
    /// </summary>
    internal static Node BuildProgressBar(string slot, bool active)
    {
        if (!active)
        {
            var idle = new Div { Class = "wb-progress-slot wb-progress-idle" };
            idle.Attributes["data-slot"] = slot;
            idle.Attributes["data-active"] = "false";
            return idle;
        }

        var indicator = new Div { Class = "wb-progress-indicator" };
        var bar = new Div
        {
            Class = "wb-progress-slot wb-progress-active",
            Children = [indicator],
        };
        bar.Attributes["data-slot"] = slot;
        bar.Attributes["data-active"] = "true";
        return bar;
    }

    private static string GenerateStyleSheet()
    {
        return $$"""
            .wb-root {
              --wb-ease-snappy: {{SnappySpringEasing}};
              --wb-ease-smooth: {{SmoothSpringEasing}};
              --wb-ease-quick: {{QuickSpringEasing}};
              --wb-ease-morph: {{MorphSpringEasing}};
              --wb-ease-responsive: {{ResponsiveSpringEasing}};
              --wb-ease-gentle: {{GentleSpringEasing}};
              --wb-ease-standard: {{StandardEasing}};
            }

            @keyframes wb-float-in {
              0% { opacity: 0; transform: translateY(-6px); }
              100% { opacity: 1; transform: translateY(0px); }
            }

            @keyframes wb-settings-modal-in {
              0% { opacity: 0; transform: translateY(8px) scale(0.975); }
              100% { opacity: 1; transform: translateY(0px) scale(1); }
            }

            @keyframes wb-popover-in {
              0% { opacity: 0; transform: translateY(6px) scale(0.97); }
              100% { opacity: 1; transform: translateY(0px) scale(1); }
            }

            @keyframes wb-toast-in {
              0% { opacity: 0; transform: translateX(18px); }
              100% { opacity: 1; transform: translateX(0px); }
            }

            @keyframes wb-view-enter {
              0% { opacity: 0; transform: translateY(5px); }
              100% { opacity: 1; transform: translateY(0px); }
            }

            @keyframes wb-panel-slide-up {
              0% { opacity: 0; transform: translateY(10px); }
              100% { opacity: 1; transform: translateY(0px); }
            }

            @keyframes wb-sidebar-enter {
              0% { opacity: 0; transform: translateX(-8px); }
              100% { opacity: 1; transform: translateX(0px); }
            }

            @keyframes wb-secondary-sidebar-enter {
              0% { opacity: 0; transform: translateX(8px); }
              100% { opacity: 1; transform: translateX(0px); }
            }

            @keyframes wb-tab-enter {
              0% { opacity: 0; transform: translateY(3px); }
              100% { opacity: 1; transform: translateY(0px); }
            }

            @keyframes wb-fade-in {
              0% { opacity: 0; }
              100% { opacity: 1; }
            }

            @keyframes wb-spin {
              0% { transform: rotate(0deg); }
              100% { transform: rotate(360deg); }
            }

            @keyframes wb-progress-indeterminate {
              0% { transform: translateX(-100%); }
              50% { transform: translateX(65%); }
              100% { transform: translateX(260%); }
            }

            .wb-command-shade,
            .wb-settings-modal-backdrop {
              animation: wb-fade-in {{BackdropFadeDurationMs}}ms var(--wb-ease-standard) both;
            }
            .wb-palette, .wb-ctx-menu, .wb-ca-menu, .wb-rename-box {
              animation: wb-float-in {{OverlayEnterDurationMs}}ms var(--wb-ease-snappy) both;
            }
            .wb-settings-modal {
              animation: wb-settings-modal-in 165ms var(--wb-ease-snappy) both;
            }
            .wb-popover-enter {
              animation: wb-popover-in 145ms var(--wb-ease-snappy) both;
            }
            .wb-toast-enter {
              animation: wb-toast-in 175ms var(--wb-ease-snappy) both;
            }
            .wb-view-enter,
            .wb-git-graph-view,
            .wb-settings-editor-page {
              animation: wb-view-enter 175ms var(--wb-ease-snappy) both;
            }
            .wb-sidebar {
              animation: wb-sidebar-enter 190ms var(--wb-ease-smooth) both;
            }
            .wb-secondary-sidebar {
              animation: wb-secondary-sidebar-enter 190ms var(--wb-ease-smooth) both;
            }
            .wb-panel,
            .wb-notification-drawer {
              animation: wb-panel-slide-up 190ms var(--wb-ease-smooth) both;
            }
            .wb-tab {
              animation: wb-tab-enter 140ms var(--wb-ease-snappy) both;
            }
            .wb-spin {
              animation: wb-spin 850ms linear infinite;
            }

            .wb-progress-slot {
              position: relative;
              width: 100%;
              height: 2px;
              flex-shrink: 0;
              overflow: hidden;
              background: transparent;
            }
            .wb-progress-idle {
              opacity: 0;
            }
            .wb-progress-active {
              opacity: 1;
              background: rgba(0, 120, 212, 0.16);
            }
            .wb-progress-indicator {
              width: 38%;
              height: 100%;
              background: #0078d4;
              animation: wb-progress-indeterminate 1350ms linear infinite;
            }

            /* Reduced motion: retain gentle opacity fade without spatial displacement */
            .wb-motion-reduced .wb-palette,
            .wb-motion-reduced .wb-ctx-menu,
            .wb-motion-reduced .wb-ca-menu,
            .wb-motion-reduced .wb-rename-box,
            .wb-motion-reduced .wb-settings-modal,
            .wb-motion-reduced .wb-popover-enter,
            .wb-motion-reduced .wb-toast-enter,
            .wb-motion-reduced .wb-view-enter,
            .wb-motion-reduced .wb-git-graph-view,
            .wb-motion-reduced .wb-settings-editor-page,
            .wb-motion-reduced .wb-sidebar,
            .wb-motion-reduced .wb-secondary-sidebar,
            .wb-motion-reduced .wb-panel,
            .wb-motion-reduced .wb-notification-drawer,
            .wb-motion-reduced .wb-tab {
              animation: wb-fade-in 100ms ease both;
            }
            .wb-motion-reduced .wb-welcome-card:hover,
            .wb-motion-reduced .wb-button:active,
            .wb-motion-reduced .wb-activity:active,
            .wb-motion-reduced .wb-tool:active,
            .wb-motion-reduced .wb-git-graph-row:active,
            .wb-motion-reduced .wb-git-graph-filter-pill:active {
              transform: none;
            }
            .wb-motion-reduced .wb-progress-indicator {
              animation: none;
              width: 100%;
              opacity: 0.7;
            }

            /* Motion Off: disable animations and transitions completely */
            .wb-motion-off .wb-command-shade,
            .wb-motion-off .wb-settings-modal-backdrop,
            .wb-motion-off .wb-settings-modal,
            .wb-motion-off .wb-popover-enter,
            .wb-motion-off .wb-toast-enter,
            .wb-motion-off .wb-view-enter,
            .wb-motion-off .wb-git-graph-view,
            .wb-motion-off .wb-settings-editor-page,
            .wb-motion-off .wb-sidebar,
            .wb-motion-off .wb-secondary-sidebar,
            .wb-motion-off .wb-panel,
            .wb-motion-off .wb-notification-drawer,
            .wb-motion-off .wb-tab,
            .wb-motion-off .wb-spin,
            .wb-motion-off .wb-palette,
            .wb-motion-off .wb-ctx-menu,
            .wb-motion-off .wb-ca-menu,
            .wb-motion-off .wb-rename-box,
            .wb-motion-off .wb-progress-indicator {
              animation: none;
            }
            .wb-motion-off .wb-button,
            .wb-motion-off .wb-tab,
            .wb-motion-off .wb-panel-tab,
            .wb-motion-off .wb-activity,
            .wb-motion-off .wb-activity-indicator,
            .wb-motion-off .wb-command,
            .wb-motion-off .wb-welcome-card,
            .wb-motion-off .wb-sash,
            .wb-motion-off .wb-panel-sash,
            .wb-motion-off .wb-file,
            .wb-motion-off .wb-folder,
            .wb-motion-off .wb-folder-root-row,
            .wb-motion-off .wb-scm-row,
            .wb-motion-off .wb-scm-commit-row,
            .wb-motion-off .wb-git-graph-row,
            .wb-motion-off .wb-git-graph-file-row,
            .wb-motion-off .wb-git-graph-filter-pill,
            .wb-motion-off .wb-status-item,
            .wb-motion-off .wb-crumb-seg {
              transition: none;
            }
            .wb-motion-off .wb-welcome-card:hover,
            .wb-motion-off .wb-button:active,
            .wb-motion-off .wb-activity:active,
            .wb-motion-off .wb-tool:active,
            .wb-motion-off .wb-git-graph-row:active,
            .wb-motion-off .wb-git-graph-filter-pill:active {
              transform: none;
            }
            """;
    }
}

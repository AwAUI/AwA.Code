using System.Collections.Frozen;
using AwA.Arc;
using AwA.Arc.Terminal;
using AwA.Arc.Themes.Corners;
using AwA.Code.Core.Foundation;
using AwAUI.UI;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// Immutable descriptor for a built-in AwA.Code workbench color theme.
/// </summary>
public readonly record struct BuiltInColorThemeDescriptor(
    string Id,
    string CssClass,
    string Category,
    string BaseKind,
    string Accent,
    string Bg,
    string Chrome,
    (byte R, byte G, byte B) HostClearRgb)
{
    public bool IsLight => string.Equals(BaseKind, "light", StringComparison.OrdinalIgnoreCase);

    public bool IsHighContrast => string.Equals(BaseKind, "hc", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// AOT-safe O(1) registry of all 9 built-in AwA.Code color themes and their matched terminal palettes.
/// </summary>
public static class BuiltInColorThemeCatalog
{
    public const string DefaultThemeId = "Default Dark Modern";

    private static readonly BuiltInColorThemeDescriptor[] OrderedDescriptors =
    [
        new(
            Id: "Default Dark Modern",
            CssClass: "",
            Category: "深色",
            BaseKind: "dark",
            Accent: "#0078d4",
            Bg: "#1f1f1f",
            Chrome: "#181818",
            HostClearRgb: (0x18, 0x18, 0x18)),
        new(
            Id: "Default Dark+",
            CssClass: "wb-theme-dark-plus",
            Category: "深色",
            BaseKind: "dark",
            Accent: "#007acc",
            Bg: "#1e1e1e",
            Chrome: "#252526",
            HostClearRgb: (0x1e, 0x1e, 0x1e)),
        new(
            Id: "One Dark Pro",
            CssClass: "wb-theme-one-dark-pro",
            Category: "深色",
            BaseKind: "dark",
            Accent: "#61afef",
            Bg: "#282c34",
            Chrome: "#21252b",
            HostClearRgb: (0x21, 0x25, 0x2b)),
        new(
            Id: "GitHub Dark Default",
            CssClass: "wb-theme-github-dark",
            Category: "深色",
            BaseKind: "dark",
            Accent: "#2f81f7",
            Bg: "#0d1117",
            Chrome: "#010409",
            HostClearRgb: (0x01, 0x04, 0x09)),
        new(
            Id: "Tokyo Night",
            CssClass: "wb-theme-tokyo-night",
            Category: "深色",
            BaseKind: "dark",
            Accent: "#7aa2f7",
            Bg: "#1a1b26",
            Chrome: "#16161e",
            HostClearRgb: (0x16, 0x16, 0x1e)),
        new(
            Id: "Catppuccin Mocha",
            CssClass: "wb-theme-catppuccin-mocha",
            Category: "深色",
            BaseKind: "dark",
            Accent: "#89b4fa",
            Bg: "#1e1e2e",
            Chrome: "#181825",
            HostClearRgb: (0x18, 0x18, 0x25)),
        new(
            Id: "Monokai Pro",
            CssClass: "wb-theme-monokai-pro",
            Category: "深色",
            BaseKind: "dark",
            Accent: "#ffd866",
            Bg: "#2d2a2e",
            Chrome: "#221f22",
            HostClearRgb: (0x22, 0x1f, 0x22)),
        new(
            Id: "Default Light Modern",
            CssClass: "wb-theme-light-modern",
            Category: "浅色",
            BaseKind: "light",
            Accent: "#005fb8",
            Bg: "#ffffff",
            Chrome: "#f8f8f8",
            HostClearRgb: (0xf8, 0xf8, 0xf8)),
        new(
            Id: "Default High Contrast",
            CssClass: "wb-theme-hc-dark",
            Category: "高对比度",
            BaseKind: "hc",
            Accent: "#f38518",
            Bg: "#000000",
            Chrome: "#000000",
            HostClearRgb: (0x00, 0x00, 0x00)),
    ];

    private static readonly FrozenDictionary<string, BuiltInColorThemeDescriptor> DescriptorsById =
        BuildDescriptorMap();

    private static class TerminalPalettesHolder
    {
        internal static readonly TerminalPalette DefaultDarkModern = CreateDarkModernPalette();
        internal static readonly FrozenDictionary<string, TerminalPalette> ById = BuildTerminalPaletteMap(DefaultDarkModern);
    }

    /// <summary>All 9 built-in themes in deterministic display order.</summary>
    public static IReadOnlyList<BuiltInColorThemeDescriptor> All => OrderedDescriptors;

    /// <summary>Fallback theme descriptor (<c>Default Dark Modern</c>).</summary>
    public static BuiltInColorThemeDescriptor Default => OrderedDescriptors[0];

    /// <summary>Case-insensitive O(1) lookup table keyed by theme ID.</summary>
    public static FrozenDictionary<string, BuiltInColorThemeDescriptor> ById => DescriptorsById;

    public static bool TryGetDescriptor(string? themeId, out BuiltInColorThemeDescriptor descriptor)
    {
        if (!string.IsNullOrWhiteSpace(themeId) &&
            DescriptorsById.TryGetValue(themeId.Trim(), out descriptor))
        {
            return true;
        }

        descriptor = default;
        return false;
    }

    public static BuiltInColorThemeDescriptor ResolveDescriptor(string? themeId) =>
        TryGetDescriptor(themeId, out var descriptor) ? descriptor : Default;

    public static string ResolveCssClass(string? themeId) =>
        ResolveDescriptor(themeId).CssClass;

    /// <summary>
    /// Resolves the CSS class applied on <c>.wb-root</c>, mapping the default empty class to <c>wb-theme-dark-modern</c>
    /// for full compatibility with existing workbench theme selectors.
    /// </summary>
    public static string ResolveRootCssClass(string? themeId)
    {
        var css = ResolveDescriptor(themeId).CssClass;
        return string.IsNullOrEmpty(css) ? "wb-theme-dark-modern" : css;
    }

    public static TerminalPalette ResolveTerminalPalette(string? themeId)
    {
        var resolved = ResolveDescriptor(themeId);
        return TerminalPalettesHolder.ById.TryGetValue(resolved.Id, out var palette)
            ? palette
            : TerminalPalettesHolder.DefaultDarkModern;
    }

    private static FrozenDictionary<string, BuiltInColorThemeDescriptor> BuildDescriptorMap()
    {
        Dictionary<string, BuiltInColorThemeDescriptor> map = [with(OrderedDescriptors.Length, StringComparer.OrdinalIgnoreCase)];
        for (int i = 0; i < OrderedDescriptors.Length; i++)
        {
            var item = OrderedDescriptors[i];
            map[item.Id] = item;
        }

        return map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private static FrozenDictionary<string, TerminalPalette> BuildTerminalPaletteMap(TerminalPalette defaultDarkModern)
    {
        Dictionary<string, TerminalPalette> map = [with(OrderedDescriptors.Length, StringComparer.OrdinalIgnoreCase)];
        map["Default Dark Modern"] = defaultDarkModern;
        map["Default Dark+"] = CreateDarkPlusPalette();
        map["One Dark Pro"] = CreateOneDarkProPalette();
        map["GitHub Dark Default"] = CreateGitHubDarkDefaultPalette();
        map["Tokyo Night"] = CreateTokyoNightPalette();
        map["Catppuccin Mocha"] = CreateCatppuccinMochaPalette();
        map["Monokai Pro"] = CreateMonokaiProPalette();
        map["Default Light Modern"] = CreateLightModernPalette();
        map["Default High Contrast"] = CreateHighContrastPalette();
        return map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private static TerminalPalette CreatePalette(
        TerminalRgb background,
        TerminalRgb foreground,
        TerminalRgb cursor,
        TerminalRgb selectionBackground,
        ReadOnlySpan<TerminalRgb> ansi16)
    {
        var colors = TerminalPalette.CreateDefault256();
        int count = Math.Min(16, ansi16.Length);
        for (int i = 0; i < count; i++)
            colors[i] = ansi16[i];

        return new TerminalPalette
        {
            Background = background,
            Foreground = foreground,
            Cursor = cursor,
            SelectionBackground = selectionBackground,
            Colors = colors,
        };
    }

    private static TerminalPalette CreateDarkModernPalette() => CreatePalette(
        background: new(0x1F, 0x1F, 0x1F),
        foreground: new(0xCC, 0xCC, 0xCC),
        cursor: new(0xAE, 0xAF, 0xAD),
        selectionBackground: new(0x26, 0x4F, 0x78),
        ansi16:
        [
            new(0x00, 0x00, 0x00), new(0xCD, 0x31, 0x31), new(0x0D, 0xBC, 0x79), new(0xE5, 0xE5, 0x10),
            new(0x24, 0x72, 0xC8), new(0xBC, 0x3F, 0xBC), new(0x11, 0xA8, 0xCD), new(0xE5, 0xE5, 0xE5),
            new(0x66, 0x66, 0x66), new(0xF1, 0x4C, 0x4C), new(0x23, 0xD1, 0x8B), new(0xF5, 0xF5, 0x43),
            new(0x3B, 0x8E, 0xEA), new(0xD6, 0x70, 0xD6), new(0x29, 0xB8, 0xDB), new(0xE5, 0xE5, 0xE5),
        ]);

    private static TerminalPalette CreateDarkPlusPalette() => CreatePalette(
        background: new(0x1E, 0x1E, 0x1E),
        foreground: new(0xD4, 0xD4, 0xD4),
        cursor: new(0xAE, 0xAF, 0xAD),
        selectionBackground: new(0x26, 0x4F, 0x78),
        ansi16:
        [
            new(0x00, 0x00, 0x00), new(0xCD, 0x31, 0x31), new(0x0D, 0xBC, 0x79), new(0xE5, 0xE5, 0x10),
            new(0x24, 0x72, 0xC8), new(0xBC, 0x3F, 0xBC), new(0x11, 0xA8, 0xCD), new(0xE5, 0xE5, 0xE5),
            new(0x66, 0x66, 0x66), new(0xF1, 0x4C, 0x4C), new(0x23, 0xD1, 0x8B), new(0xF5, 0xF5, 0x43),
            new(0x3B, 0x8E, 0xEA), new(0xD6, 0x70, 0xD6), new(0x29, 0xB8, 0xDB), new(0xE5, 0xE5, 0xE5),
        ]);

    private static TerminalPalette CreateOneDarkProPalette() => CreatePalette(
        background: new(0x28, 0x2C, 0x34),
        foreground: new(0xAB, 0xB2, 0xBF),
        cursor: new(0x52, 0x8B, 0xFF),
        selectionBackground: new(0x3E, 0x44, 0x51),
        ansi16:
        [
            new(0x28, 0x2C, 0x34), new(0xE0, 0x6C, 0x75), new(0x98, 0xC3, 0x79), new(0xE5, 0xC0, 0x7B),
            new(0x61, 0xAF, 0xEF), new(0xC6, 0x78, 0xDD), new(0x56, 0xB6, 0xC2), new(0xAB, 0xB2, 0xBF),
            new(0x5C, 0x63, 0x70), new(0xE0, 0x6C, 0x75), new(0x98, 0xC3, 0x79), new(0xE5, 0xC0, 0x7B),
            new(0x61, 0xAF, 0xEF), new(0xC6, 0x78, 0xDD), new(0x56, 0xB6, 0xC2), new(0xFF, 0xFF, 0xFF),
        ]);

    private static TerminalPalette CreateGitHubDarkDefaultPalette() => CreatePalette(
        background: new(0x0D, 0x11, 0x17),
        foreground: new(0xE6, 0xED, 0xF3),
        cursor: new(0x2F, 0x81, 0xF7),
        selectionBackground: new(0x1F, 0x6F, 0xEB),
        ansi16:
        [
            new(0x48, 0x4F, 0x58), new(0xFF, 0x7B, 0x72), new(0x3F, 0xB9, 0x50), new(0xD2, 0x99, 0x22),
            new(0x58, 0xA6, 0xFF), new(0xBC, 0x8C, 0xFF), new(0x39, 0xC5, 0xCF), new(0xB1, 0xBA, 0xC4),
            new(0x6E, 0x76, 0x81), new(0xFF, 0xA1, 0x98), new(0x56, 0xD3, 0x64), new(0xE3, 0xB3, 0x41),
            new(0x79, 0xC0, 0xFF), new(0xD2, 0xA8, 0xFF), new(0x56, 0xD4, 0xDD), new(0xF0, 0xF6, 0xFC),
        ]);

    private static TerminalPalette CreateTokyoNightPalette() => CreatePalette(
        background: new(0x1A, 0x1B, 0x26),
        foreground: new(0xC0, 0xCA, 0xF5),
        cursor: new(0xC0, 0xCA, 0xF5),
        selectionBackground: new(0x33, 0x46, 0x7C),
        ansi16:
        [
            new(0x15, 0x16, 0x1E), new(0xF7, 0x76, 0x8E), new(0x9E, 0xCE, 0x6A), new(0xE0, 0xAF, 0x68),
            new(0x7A, 0xA2, 0xF7), new(0xBB, 0x9A, 0xF7), new(0x7D, 0xCF, 0xFF), new(0xA9, 0xB1, 0xD6),
            new(0x41, 0x48, 0x68), new(0xF7, 0x76, 0x8E), new(0x9E, 0xCE, 0x6A), new(0xE0, 0xAF, 0x68),
            new(0x7A, 0xA2, 0xF7), new(0xBB, 0x9A, 0xF7), new(0x7D, 0xCF, 0xFF), new(0xC0, 0xCA, 0xF5),
        ]);

    private static TerminalPalette CreateCatppuccinMochaPalette() => CreatePalette(
        background: new(0x1E, 0x1E, 0x2E),
        foreground: new(0xCD, 0xD6, 0xF4),
        cursor: new(0xF5, 0xE0, 0xDC),
        selectionBackground: new(0x58, 0x5B, 0x70),
        ansi16:
        [
            new(0x45, 0x47, 0x5A), new(0xF3, 0x8B, 0xA8), new(0xA6, 0xE3, 0xA1), new(0xF9, 0xE2, 0xAF),
            new(0x89, 0xB4, 0xFA), new(0xF5, 0xC2, 0xE7), new(0x94, 0xE2, 0xD5), new(0xBA, 0xC2, 0xDE),
            new(0x58, 0x5B, 0x70), new(0xF3, 0x8B, 0xA8), new(0xA6, 0xE3, 0xA1), new(0xF9, 0xE2, 0xAF),
            new(0x89, 0xB4, 0xFA), new(0xF5, 0xC2, 0xE7), new(0x94, 0xE2, 0xD5), new(0xA6, 0xAD, 0xC8),
        ]);

    private static TerminalPalette CreateMonokaiProPalette() => CreatePalette(
        background: new(0x2D, 0x2A, 0x2E),
        foreground: new(0xFC, 0xFC, 0xFA),
        cursor: new(0xFC, 0xFC, 0xFA),
        selectionBackground: new(0x5B, 0x59, 0x5C),
        ansi16:
        [
            new(0x40, 0x3E, 0x41), new(0xFF, 0x61, 0x88), new(0xA9, 0xDC, 0x76), new(0xFF, 0xD8, 0x66),
            new(0xFC, 0x98, 0x67), new(0xAB, 0x9D, 0xF2), new(0x78, 0xDC, 0xE8), new(0xFC, 0xFC, 0xFA),
            new(0x72, 0x70, 0x72), new(0xFF, 0x61, 0x88), new(0xA9, 0xDC, 0x76), new(0xFF, 0xD8, 0x66),
            new(0xFC, 0x98, 0x67), new(0xAB, 0x9D, 0xF2), new(0x78, 0xDC, 0xE8), new(0xFC, 0xFC, 0xFA),
        ]);

    private static TerminalPalette CreateLightModernPalette() => CreatePalette(
        background: new(0xFF, 0xFF, 0xFF),
        foreground: new(0x3B, 0x3B, 0x3B),
        cursor: new(0x3B, 0x3B, 0x3B),
        selectionBackground: new(0xAD, 0xD6, 0xFF),
        ansi16:
        [
            new(0x00, 0x00, 0x00), new(0xCD, 0x31, 0x31), new(0x10, 0x7C, 0x10), new(0x94, 0x98, 0x00),
            new(0x04, 0x51, 0xA5), new(0xBC, 0x05, 0xBC), new(0x05, 0x98, 0xBC), new(0x55, 0x55, 0x55),
            new(0x66, 0x66, 0x66), new(0xB5, 0x20, 0x0D), new(0x14, 0x8F, 0x14), new(0x9E, 0x82, 0x00),
            new(0x00, 0x66, 0xBF), new(0x9F, 0x00, 0x9F), new(0x00, 0x7E, 0x9E), new(0x71, 0x71, 0x71),
        ]);

    private static TerminalPalette CreateHighContrastPalette() => CreatePalette(
        background: new(0x00, 0x00, 0x00),
        foreground: new(0xFF, 0xFF, 0xFF),
        cursor: new(0xFF, 0xFF, 0xFF),
        selectionBackground: new(0x26, 0x4F, 0x78),
        ansi16:
        [
            new(0x00, 0x00, 0x00), new(0xCD, 0x00, 0x00), new(0x00, 0xCD, 0x00), new(0xCD, 0xCD, 0x00),
            new(0x3B, 0x8E, 0xEA), new(0xCD, 0x00, 0xCD), new(0x00, 0xCD, 0xCD), new(0xE5, 0xE5, 0xE5),
            new(0x7F, 0x7F, 0x7F), new(0xFF, 0x00, 0x00), new(0x00, 0xFF, 0x00), new(0xFF, 0xFF, 0x00),
            new(0x5C, 0x9E, 0xFF), new(0xFF, 0x00, 0xFF), new(0x00, 0xFF, 0xFF), new(0xFF, 0xFF, 0xFF),
        ]);
}

public sealed partial class Workbench
{
    private sealed record ZenModeSavedLayoutSnapshot(
        bool PrimarySidebarOpen,
        View? PrimarySidebarView,
        string? CustomActivityContainerId,
        bool SecondarySidebarOpen,
        bool BottomPanelOpen,
        string BottomPanelTabId,
        bool BottomPanelMaximized,
        bool CenteredEditorLayout);

    private static int nextInternalColorThemePickerSessionId = -29000;

    private readonly State<string?> transientPreviewColorThemeId = new((string?)null);
    private readonly State<bool> zenModeActive = new(false);
    private readonly State<bool> centeredEditorLayout = new(false);
    private ZenModeSavedLayoutSnapshot? zenSavedLayout;

    // ---- Live Transient Color Theme Preview & Picker ----

    internal State<string?> TransientPreviewColorThemeIdState => transientPreviewColorThemeId;

    internal string? TransientPreviewColorThemeId => transientPreviewColorThemeId.Peek();

    internal string ResolvedActiveColorThemeIdOnUi =>
        transientPreviewColorThemeId.Peek() ?? EffectiveColorThemeIdOnUi;

    internal string EffectivePreviewOrConfiguredThemeIdOnUi =>
        transientPreviewColorThemeId.Value ?? EffectiveColorThemeIdOnUi;

    /// <summary>
    /// Previews a color theme live across the workbench, Arc controls, and integrated terminals
    /// without persisting to disk. Passing <see langword="null"/> or whitespace clears the preview.
    /// </summary>
    public void SetTransientPreviewColorThemeOnUi(string? themeId)
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(() => SetTransientPreviewColorThemeOnUi(themeId));
            return;
        }

        if (string.IsNullOrWhiteSpace(themeId))
        {
            ClearTransientPreviewColorThemeOnUi();
            return;
        }

        var resolvedId = BuiltInColorThemeCatalog.TryGetDescriptor(themeId, out var descriptor)
            ? descriptor.Id
            : themeId.Trim();

        if (string.Equals(transientPreviewColorThemeId.Peek(), resolvedId, StringComparison.Ordinal))
            return;

        transientPreviewColorThemeId.Value = resolvedId;
        appearanceRevision.Value = appearanceRevision.Peek() + 1;
        ApplyThemeDescriptorToArcAndTerminalsOnUi(resolvedId);
    }

    /// <summary>
    /// Clears any active transient color theme preview and restores the configured theme cleanly.
    /// </summary>
    public void ClearTransientPreviewColorThemeOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(ClearTransientPreviewColorThemeOnUi);
            return;
        }

        if (transientPreviewColorThemeId.Peek() is null)
            return;

        transientPreviewColorThemeId.Value = null;
        appearanceRevision.Value = appearanceRevision.Peek() + 1;
        ApplyThemeDescriptorToArcAndTerminalsOnUi(EffectiveColorThemeIdOnUi);
    }

    /// <summary>
    /// Opens the interactive Color Theme QuickPick with live preview on highlight and User settings persistence on confirm.
    /// </summary>
    public void OpenColorThemePickerOnUi()
    {
        if (!WindowScope.IsActive || IsTeardownStarted)
            return;

        Tasks.Run(
            DiagnosticCategories.Window,
            "workbench.color_theme_picker",
            async ct => { _ = await OpenColorThemePickerAsync(ct).ConfigureAwait(false); },
            epoch: WindowEpoch);
    }

    /// <summary>
    /// Opens the Color Theme QuickPick and returns the persisted theme ID, or <see langword="null"/> if cancelled or failed.
    /// </summary>
    public async Task<string?> OpenColorThemePickerAsync(CancellationToken ct = default)
    {
        if (!WindowScope.IsActive || IsTeardownStarted || ct.IsCancellationRequested)
            return null;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(WindowScope.LifetimeToken, ct);
        var linkedCt = linkedCts.Token;

        var themes = BuiltInColorThemeCatalog.All;
        var currentThemeId = await RunOnUiOrInlineAsync(() =>
        {
            CloseManageMenuOnUi();
            return BuiltInColorThemeCatalog.ResolveDescriptor(EffectiveColorThemeIdOnUi).Id;
        }, linkedCt).ConfigureAwait(false);

        int currentHandle = 1;
        List<QuickInputPickItem> items = [with(capacity: themes.Count + 3)];
        string? lastCategory = null;
        for (int i = 0; i < themes.Count; i++)
        {
            var theme = themes[i];
            int handle = i + 1;
            bool isCurrent = string.Equals(theme.Id, currentThemeId, StringComparison.OrdinalIgnoreCase);
            if (isCurrent)
                currentHandle = handle;

            if (!string.Equals(lastCategory, theme.Category, StringComparison.Ordinal))
            {
                items.Add(new QuickInputPickItem(
                    Handle: null,
                    Label: LocalizeColorThemeCategory(theme),
                    IsSeparator: true));
                lastCategory = theme.Category;
            }

            items.Add(new QuickInputPickItem(
                Handle: handle,
                Label: theme.Id,
                Description: isCurrent ? L("themes.currentSuffix", LocalizeColorThemeCategory(theme)) : LocalizeColorThemeCategory(theme),
                Picked: isCurrent));
        }

        int sessionId = Interlocked.Decrement(ref nextInternalColorThemePickerSessionId);
        int settled = 0;
        int lastActiveHandle = currentHandle;
        int lastSelectedHandle = 0;
        var selectionTcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var callbacks = new QuickInputPickCallbacks
        {
            OnDidChangeActiveAsync = (_, handles, _) =>
            {
                if (Volatile.Read(ref settled) != 0 || handles.Count == 0)
                    return Task.CompletedTask;

                int handle = handles[0];
                if (handle >= 1 && handle <= themes.Count)
                {
                    Volatile.Write(ref lastActiveHandle, handle);
                    SetTransientPreviewColorThemeOnUi(themes[handle - 1].Id);
                }

                return Task.CompletedTask;
            },
            OnDidChangeSelectionAsync = (_, handles, _) =>
            {
                if (handles.Count > 0)
                    Volatile.Write(ref lastSelectedHandle, handles[0]);
                return Task.CompletedTask;
            },
            OnDidAcceptAsync = async (_, _) =>
            {
                if (Interlocked.Exchange(ref settled, 1) != 0)
                    return;

                int chosenHandle = Volatile.Read(ref lastSelectedHandle);
                if (chosenHandle < 1 || chosenHandle > themes.Count)
                    chosenHandle = Volatile.Read(ref lastActiveHandle);

                string? chosenId = chosenHandle >= 1 && chosenHandle <= themes.Count
                    ? themes[chosenHandle - 1].Id
                    : null;

                await DisposeQuickPickAsync(sessionId, generation: 0, CancellationToken.None).ConfigureAwait(false);
                selectionTcs.TrySetResult(chosenId);
            },
            OnDidHideAsync = async (_, _) =>
            {
                if (Interlocked.Exchange(ref settled, 1) != 0)
                    return;

                ClearTransientPreviewColorThemeOnUi();
                await DisposeQuickPickAsync(sessionId, generation: 0, CancellationToken.None).ConfigureAwait(false);
                selectionTcs.TrySetResult(null);
            },
        };

        var patch = new QuickInputPickPatch
        {
            Id = sessionId,
            Generation = 0,
            Visible = true,
            Title = QuickInputOptional<string?>.Set(L("theme.pickerTitle")),
            Placeholder = QuickInputOptional<string?>.Set(L("theme.pickerPlaceholder", currentThemeId)),
            CanSelectMany = false,
            MatchOnDescription = true,
            MatchOnDetail = false,
            SortByLabel = false,
            Items = QuickInputOptional<IReadOnlyList<QuickInputPickItem>>.Set(items),
            ActiveItemHandles = QuickInputOptional<IReadOnlyList<int>>.Set([currentHandle]),
        };

        await CreateOrUpdateQuickPickAsync(patch, callbacks, linkedCt).ConfigureAwait(false);

        using var cancelReg = linkedCt.Register(() =>
        {
            if (Interlocked.Exchange(ref settled, 1) == 0)
            {
                ClearTransientPreviewColorThemeOnUi();
                selectionTcs.TrySetResult(null);
                _ = DisposeQuickPickAsync(sessionId, generation: 0, CancellationToken.None);
            }
        });

        string? chosenThemeId;
        try
        {
            chosenThemeId = await selectionTcs.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            ClearTransientPreviewColorThemeOnUi();
            return null;
        }

        if (string.IsNullOrWhiteSpace(chosenThemeId))
        {
            ClearTransientPreviewColorThemeOnUi();
            return null;
        }

        await RunOnUiOrInlineAsync(() =>
        {
            transientPreviewColorThemeId.Value = null;
            ApplyLiveThemeOverrideOnUi(chosenThemeId);
            ApplyThemeDescriptorToArcAndTerminalsOnUi(chosenThemeId);
            return true;
        }, CancellationToken.None).ConfigureAwait(false);

        var writeResult = await UpdateSettingValueAsync(
            "workbench.colorTheme",
            AotJson.Element(chosenThemeId),
            SettingsScope.User,
            linkedCt).ConfigureAwait(false);

        if (!WindowScope.IsActive || IsTeardownStarted)
            return writeResult.Succeeded ? chosenThemeId : null;

        await RunOnUiOrInlineAsync(() =>
        {
            if (!writeResult.Succeeded)
            {
                ClearLiveAppearanceOverridesOnUi();
                ApplyThemeDescriptorToArcAndTerminalsOnUi(EffectiveColorThemeIdOnUi);
                ShowNotificationOnUi(
                    NotificationSeverity.Error,
                    writeResult.ErrorMessage ?? L("theme.saveFailed", chosenThemeId),
                    source: L("settings.title"));
                return false;
            }

            ClearLiveAppearanceOverridesOnUi();
            ApplyThemeDescriptorToArcAndTerminalsOnUi(chosenThemeId);
            ShowNotificationOnUi(
                NotificationSeverity.Info,
                L("theme.changed", chosenThemeId),
                source: L("workbench.manage"));
            return true;
        }, CancellationToken.None).ConfigureAwait(false);

        return writeResult.Succeeded ? chosenThemeId : null;
    }

    internal void ApplyThemeDescriptorToArcAndTerminalsOnUi(string themeId)
    {
        var descriptor = BuiltInColorThemeCatalog.ResolveDescriptor(themeId);
        bool isCompact = string.Equals(EffectiveLayoutDensityOnUi, "compact", StringComparison.OrdinalIgnoreCase);
        var arcMotion = ParseConfiguredMotionLevel(CurrentMotionLevel);

        ArcTheme.Apply(t =>
        {
            if (descriptor.IsLight)
                t.Light();
            else
                t.Dark();

            t.Accent(descriptor.Accent).Compact(isCompact).HalfCorners().Motion(arcMotion);
        });

        var palette = BuiltInColorThemeCatalog.ResolveTerminalPalette(descriptor.Id);
        var terminals = GetTerminalInstancesSnapshot();
        for (int i = 0; i < terminals.Count; i++)
            terminals[i].SetPaletteOnUi(palette);
    }

    // ---- Zen Mode & Centered Editor Layout ----

    public bool IsZenModeActive => zenModeActive.Peek();

    internal State<bool> ZenModeActiveState => zenModeActive;

    public bool IsCenteredEditorLayout => centeredEditorLayout.Peek();

    internal State<bool> CenteredEditorLayoutState => centeredEditorLayout;

    internal bool ShouldHideStatusBarForZenModeOnUi =>
        zenModeActive.Peek() && ConfigurationSnapshot.Get<bool>("zenMode.hideStatusBar", fallback: true);

    /// <summary>
    /// Enters Zen Mode, capturing the exact current layout so exiting restores every sidebar, panel, and layout flag.
    /// </summary>
    public void EnterZenModeOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(EnterZenModeOnUi);
            return;
        }

        if (zenModeActive.Peek())
            return;

        var currentSidebarView = sidebar.Peek();
        var currentCustomActivityId = activeCustomActivityContainerId.Peek();
        bool primaryOpen = currentSidebarView is not null || currentCustomActivityId is not null;
        bool secondaryOpen = secondarySideBarVisible.Peek();
        bool panelOpen = bottomPanelOpen.Peek();
        string panelTabId = activeBottomPanelTab.Peek();
        bool panelMaximized = bottomPanelMaximized.Peek();
        bool wasCentered = centeredEditorLayout.Peek();

        zenSavedLayout = new ZenModeSavedLayoutSnapshot(
            PrimarySidebarOpen: primaryOpen,
            PrimarySidebarView: currentSidebarView,
            CustomActivityContainerId: currentCustomActivityId,
            SecondarySidebarOpen: secondaryOpen,
            BottomPanelOpen: panelOpen,
            BottomPanelTabId: panelTabId,
            BottomPanelMaximized: panelMaximized,
            CenteredEditorLayout: wasCentered);

        if (currentSidebarView is not null)
            sidebar.Value = null;
        if (currentCustomActivityId is not null)
            activeCustomActivityContainerId.Value = null;
        if (secondaryOpen)
            SetSecondarySideBarVisibleOnUi(false);
        if (panelOpen)
            CloseBottomPanelOnUi();

        if (ConfigurationSnapshot.Get<bool>("zenMode.centerLayout", fallback: true))
            centeredEditorLayout.Value = true;

        zenModeActive.Value = true;
        appearanceRevision.Value = appearanceRevision.Peek() + 1;
    }

    /// <summary>
    /// Exits Zen Mode and restores the exact pre-Zen primary sidebar, secondary sidebar, bottom panel, and centered layout.
    /// </summary>
    public void ExitZenModeOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(ExitZenModeOnUi);
            return;
        }

        if (!zenModeActive.Peek())
            return;

        var saved = zenSavedLayout;
        zenSavedLayout = null;

        if (saved is not null)
        {
            if (saved.PrimarySidebarOpen)
            {
                activeCustomActivityContainerId.Value = saved.CustomActivityContainerId;
                sidebar.Value = saved.CustomActivityContainerId is null
                    ? (saved.PrimarySidebarView ?? View.Files)
                    : null;
            }
            else
            {
                activeCustomActivityContainerId.Value = null;
                sidebar.Value = null;
            }

            SetSecondarySideBarVisibleOnUi(saved.SecondarySidebarOpen);

            if (saved.BottomPanelOpen)
            {
                OpenBottomPanelOnUi(saved.BottomPanelTabId);
                if (string.Equals(activeBottomPanelTab.Peek(), TerminalBottomPanelTabId, StringComparison.Ordinal))
                    EnsureDefaultTerminalCreatedFromUi();
                if (bottomPanelMaximized.Peek() != saved.BottomPanelMaximized)
                    bottomPanelMaximized.Value = saved.BottomPanelMaximized;
            }
            else
            {
                CloseBottomPanelOnUi();
            }

            centeredEditorLayout.Value = saved.CenteredEditorLayout;
        }

        zenModeActive.Value = false;
        appearanceRevision.Value = appearanceRevision.Peek() + 1;
    }

    /// <summary>Toggles Zen Mode on or off.</summary>
    public void ToggleZenModeOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(ToggleZenModeOnUi);
            return;
        }

        if (zenModeActive.Peek())
            ExitZenModeOnUi();
        else
            EnterZenModeOnUi();
    }

    /// <summary>Toggles Centered Editor Layout independently of Zen Mode.</summary>
    public void ToggleCenteredEditorLayoutOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(ToggleCenteredEditorLayoutOnUi);
            return;
        }

        SetCenteredEditorLayoutOnUi(!centeredEditorLayout.Peek());
    }

    /// <summary>Explicitly enables or disables Centered Editor Layout.</summary>
    public void SetCenteredEditorLayoutOnUi(bool centered)
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(() => SetCenteredEditorLayoutOnUi(centered));
            return;
        }

        if (centeredEditorLayout.Peek() == centered)
            return;

        centeredEditorLayout.Value = centered;
        appearanceRevision.Value = appearanceRevision.Peek() + 1;
    }

    /// <summary>
    /// Returns the display-language label for a built-in theme's category, keyed by its base kind.
    /// </summary>
    private string LocalizeColorThemeCategory(BuiltInColorThemeDescriptor theme) => theme.BaseKind switch
    {
        "dark" => L("themes.category.dark"),
        "light" => L("themes.category.light"),
        "hc" => L("themes.category.highContrast"),
        _ => theme.Category,
    };

    /// <summary>
    /// Renders the minimal floating top-right exit pill when Zen Mode is active, or <see langword="null"/> otherwise.
    /// </summary>
    internal Node? BuildZenModeExitBadgeOnUi()
    {
        if (!zenModeActive.Value)
            return null;

        var exitLabel = L("themes.exitZen");
        var badge = ActionButton(
            exitLabel,
            "wb-zen-exit-badge",
            ExitZenModeOnUi,
            Glyph(ArcIcons.Minimize2, 13),
            new Text(exitLabel));
        badge.Key = "zen-mode-exit-badge";
        badge.Style =
            "position:fixed;top:10px;right:14px;z-index:52;" +
            "height:26px;padding:0 10px;border-radius:13px;gap:6px;" +
            "background:var(--wb-chrome);border:1px solid var(--wb-border);" +
            "color:var(--wb-text-bright);font-size:11px;font-weight:500;" +
            "box-shadow:0 4px 14px rgba(0,0,0,0.35);cursor:pointer;";
        badge.Attributes["data-slot"] = "zen-mode-exit-badge";
        return badge;
    }
}

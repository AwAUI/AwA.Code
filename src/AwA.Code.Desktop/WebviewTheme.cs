using System.Collections.Frozen;
using System.Text.Json;
using AwA.Arc.Terminal;
using AwA.Code.Core.Foundation;
using AwAUI;

namespace AwA.Code.Desktop;

/// <summary>One immutable message per workbench theme, shared by initial navigation and live updates.</summary>
internal sealed class WebviewTheme
{
    private static readonly FrozenDictionary<string, WebviewTheme> Themes = BuiltInColorThemeCatalog.All
        .ToFrozenDictionary(static d => d.Id, static d => new WebviewTheme(d), StringComparer.OrdinalIgnoreCase);

    internal static WebviewTheme Resolve(string? id) => Themes[BuiltInColorThemeCatalog.ResolveDescriptor(id).Id];

    internal string Id { get; }
    internal string Packet { get; }
    internal Color EditorBackground { get; }
    internal Color SidebarBackground { get; }

    private WebviewTheme(BuiltInColorThemeDescriptor descriptor)
    {
        Id = descriptor.Id;
        EditorBackground = Color.Parse(descriptor.Bg);
        SidebarBackground = Color.Parse(descriptor.Chrome);
        Packet = AotJson.WriteElement(descriptor, WriteTheme).GetRawText();
    }

    private static string Hex(TerminalRgb c) => $"#{c.R:x2}{c.G:x2}{c.B:x2}";

    private static void WriteTheme(Utf8JsonWriter writer, BuiltInColorThemeDescriptor theme)
    {
        var palette = BuiltInColorThemeCatalog.ResolveTerminalPalette(theme.Id);
        bool light = theme.IsLight, hc = theme.IsHighContrast;
        var fg = Hex(palette.Foreground);
        var accent = theme.Accent;
        var selection = Hex(palette.SelectionBackground);
        var selectedText = light ? "#1f1f1f" : "#ffffff";
        var muted = light ? "#616161" : hc ? fg : "#9d9d9d";
        var border = light ? "#cecece" : hc ? "#6fc3df" : "#454545";
        var hover = light ? "#0000000d" : hc ? selection : "#ffffff18";
        var menu = theme.Id switch
        {
            "Default Dark Modern" or "Default Dark+" => "#252526",
            _ => light ? theme.Bg : theme.Chrome,
        };
        var input = theme.Id switch
        {
            "Default Dark Modern" => "#313131",
            "Default Dark+" => "#3c3c3c",
            "Default Light Modern" => "#f3f3f3",
            _ => theme.Chrome,
        };
        var buttonText = light || theme.Id is "Default Dark Modern" or "Default Dark+" or "GitHub Dark Default"
            ? "#ffffff" : "#101010";

        writer.WriteStartObject();
        writer.WriteString("action", "theme");
        writer.WriteString("id", theme.Id);
        writer.WriteString("kind", light ? "vscode-light" : hc ? "vscode-high-contrast" : "vscode-dark");
        writer.WriteStartObject("styles");
        writer.WriteString("font-family", "system-ui");
        writer.WriteString("font-size", "13px");
        writer.WriteString("chat-font-family", "system-ui");
        writer.WriteString("chat-font-size", "13px");
        writer.WriteString("editor-font-family", "monospace");
        writer.WriteString("editor-font-size", "14px");
        writer.WriteString("editor-font-weight", "normal");
        writer.WriteString("foreground", fg);
        writer.WriteString("descriptionForeground", muted);
        writer.WriteString("disabledForeground", hc ? fg : fg + "80");
        writer.WriteString("errorForeground", light ? "#a1260d" : "#f48771");
        writer.WriteString("focusBorder", accent);
        writer.WriteString("editor-background", theme.Bg);
        writer.WriteString("editor-foreground", fg);
        writer.WriteString("editor-selectionBackground", selection);
        writer.WriteString("editor-findMatchHighlightBackground", light ? "#ea5c0055" : "#ffcc0044");
        writer.WriteString("editorMarkerNavigationInfo-headerBackground", menu);
        writer.WriteString("sideBar-background", theme.Chrome);
        writer.WriteString("sideBar-foreground", fg);
        writer.WriteString("sideBarActivityBarTop-border", border);
        writer.WriteString("panel-background", theme.Bg);
        writer.WriteString("panel-border", border);
        writer.WriteString("input-background", input);
        writer.WriteString("input-foreground", fg);
        writer.WriteString("input-placeholderForeground", muted);
        writer.WriteString("input-border", border);
        writer.WriteString("inlineChatInput-border", border);
        writer.WriteString("inputOption-activeBorder", accent);
        writer.WriteString("button-background", accent);
        writer.WriteString("button-foreground", buttonText);
        writer.WriteString("button-hoverBackground", light ? "#0258a8" : hc ? accent : "#026ec1");
        writer.WriteString("badge-background", selection);
        writer.WriteString("badge-foreground", selectedText);
        writer.WriteString("list-activeSelectionBackground", selection);
        writer.WriteString("list-activeSelectionForeground", selectedText);
        writer.WriteString("list-dropBackground", selection);
        writer.WriteString("list-hoverBackground", hover);
        writer.WriteString("toolbar-hoverBackground", hover);
        writer.WriteString("progressBar-background", accent);
        writer.WriteString("sash-hoverBorder", accent);
        writer.WriteString("scrollbarSlider-background", light ? "#64646466" : "#79797966");
        writer.WriteString("widget-border", border);
        writer.WriteString("widget-shadow", light ? "#00000029" : "#00000073");
        // Floating surfaces need opaque colors. CSS variables without a value invalidate the entire background rule.
        foreach (var surface in (ReadOnlySpan<string>)["menu", "dropdown", "quickInput", "editorWidget", "editorSuggestWidget", "editorHoverWidget"])
        {
            writer.WriteString(surface + "-background", menu);
            writer.WriteString(surface + "-foreground", fg);
            writer.WriteString(surface + "-border", border);
        }
        writer.WriteString("menu-selectionBackground", selection);
        writer.WriteString("menu-selectionForeground", selectedText);
        writer.WriteString("menu-separatorBackground", border);
        writer.WriteString("textLink-foreground", light ? accent : "#4daafc");
        writer.WriteString("textCodeBlock-background", input);
        writer.WriteString("textPreformat-background", hover);
        writer.WriteString("textPreformat-foreground", fg);
        writer.WriteString("gitDecoration-addedResourceForeground", light ? "#107c10" : "#73c991");
        writer.WriteString("gitDecoration-deletedResourceForeground", light ? "#a1260d" : "#f48771");
        writer.WriteString("charts-foreground", fg);
        ReadOnlySpan<string> colors = ["Black", "Red", "Green", "Yellow", "Blue", "Magenta", "Cyan", "White"];
        for (int i = 0; i < colors.Length; i++)
        {
            writer.WriteString("terminal-ansi" + colors[i], Hex(palette.Colors[i]));
            writer.WriteString("terminal-ansiBright" + colors[i], Hex(palette.Colors[i + 8]));
        }
        writer.WriteString("charts-red", Hex(palette.Colors[9]));
        writer.WriteString("charts-green", Hex(palette.Colors[10]));
        writer.WriteString("charts-yellow", Hex(palette.Colors[11]));
        writer.WriteString("charts-blue", Hex(palette.Colors[12]));
        writer.WriteString("charts-purple", Hex(palette.Colors[13]));
        writer.WriteString("charts-orange", light ? "#c25c00" : "#d18616");
        if (hc)
        {
            writer.WriteString("contrastBorder", border);
            writer.WriteString("contrastActiveBorder", accent);
        }
        writer.WriteEndObject();
        writer.WriteEndObject();
    }
}

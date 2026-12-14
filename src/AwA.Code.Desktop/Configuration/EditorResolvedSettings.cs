namespace AwA.Code.Desktop.Configuration;

/// <summary>
/// Resolved per-tab Arc <see cref="AwA.Arc.CodeEditor"/> settings computed from layered configuration
/// (defaults -> user -> workspace -> folder -> [language] overrides).
/// </summary>
internal sealed record EditorResolvedSettings
{
    public static EditorResolvedSettings Default { get; } = new();

    public bool? MinimapOverride { get; init; }
    public int MinimapScale { get; init; } = 1;
    public string MinimapShowSlider { get; init; } = "always";
    public int MinimapMaxColumn { get; init; } = 120;
    public bool MinimapRenderCharacters { get; init; } = true;
    public bool? WordWrapOverride { get; init; }
    public int TabSize { get; init; } = 4;
    public bool InsertSpaces { get; init; } = true;
    public bool DetectIndentation { get; init; } = true;
    public bool HasExplicitTabSizeOverride { get; init; }
    public bool HasExplicitInsertSpacesOverride { get; init; }
    public double FontSize { get; init; } = 14;
    public double LineHeightPx { get; init; }
    public bool ShowLineNumbers { get; init; } = true;
    public string LineNumbersMode { get; init; } = "on";
    public bool ShowIndentGuides { get; init; } = true;
    public bool SmoothScrolling { get; init; } = true;
    public bool StickyScroll { get; init; } = true;
    public int StickyScrollMaxLineCount { get; init; } = 5;
    public bool ShowCodeLens { get; init; } = true;
    public string CursorStyle { get; init; } = "line";
    public string CursorBlinking { get; init; } = "blink";
    public string CursorSmoothCaretAnimation { get; init; } = "off";
    public string RenderWhitespace { get; init; } = "selection";
    public bool BracketPairColorizationEnabled { get; init; } = true;
    public bool HoverEnabled { get; init; } = true;
    public int HoverDelayMs { get; init; } = 300;
    public bool QuickSuggestions { get; init; } = true;
    public bool SuggestOnTriggerCharacters { get; init; } = true;
    public string AcceptSuggestionOnEnter { get; init; } = "on";
    public string FindSeedSearchStringFromSelection { get; init; } = "always";
    public string FindAutoFindInSelection { get; init; } = "never";
    public int AccessibilityPageSize { get; init; } = 500;
    public bool ColorDecorators { get; init; } = true;
    public bool FormatOnType { get; init; }
    public bool FormatOnPaste { get; init; }
    public bool LinkedEditing { get; init; }
    public bool SemanticHighlighting { get; init; } = true;
    public IReadOnlyList<string>? FontFamily { get; init; }
    public long ConfigurationGeneration { get; init; }
}

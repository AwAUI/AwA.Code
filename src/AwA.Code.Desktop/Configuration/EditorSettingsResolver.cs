using System.Text.Json;
using AwA.Code.Core.Configuration;

namespace AwA.Code.Desktop.Configuration;

/// <summary>
/// Resolves Arc <see cref="AwA.Arc.CodeEditor"/> settings from <see cref="ConfigurationSnapshot"/>
/// for a specific resource URI and language ID (including workspace, folder, and [language] overrides).
/// </summary>
internal static class EditorSettingsResolver
{
    public const string KeyWordWrap = "editor.wordWrap";
    public const string KeyMinimapEnabled = "editor.minimap.enabled";
    public const string KeyMinimapScale = "editor.minimap.scale";
    public const string KeyMinimapShowSlider = "editor.minimap.showSlider";
    public const string KeyMinimapMaxColumn = "editor.minimap.maxColumn";
    public const string KeyMinimapRenderCharacters = "editor.minimap.renderCharacters";
    public const string KeyTabSize = "editor.tabSize";
    public const string KeyInsertSpaces = "editor.insertSpaces";
    public const string KeyDetectIndentation = "editor.detectIndentation";
    public const string KeyFontSize = "editor.fontSize";
    public const string KeyLineHeight = "editor.lineHeight";
    public const string KeyLineNumbers = "editor.lineNumbers";
    public const string KeyIndentGuides = "editor.guides.indentation";
    public const string KeySmoothScrolling = "editor.smoothScrolling";
    public const string KeyStickyScrollEnabled = "editor.stickyScroll.enabled";
    public const string KeyStickyScrollMaxLineCount = "editor.stickyScroll.maxLineCount";
    public const string KeyCodeLens = "editor.codeLens";
    public const string KeyCursorStyle = "editor.cursorStyle";
    public const string KeyCursorBlinking = "editor.cursorBlinking";
    public const string KeyCursorSmoothCaretAnimation = "editor.cursorSmoothCaretAnimation";
    public const string KeyRenderWhitespace = "editor.renderWhitespace";
    public const string KeyBracketPairColorizationEnabled = "editor.bracketPairColorization.enabled";
    public const string KeyHoverEnabled = "editor.hover.enabled";
    public const string KeyHoverDelay = "editor.hover.delay";
    public const string KeyQuickSuggestions = "editor.quickSuggestions";
    public const string KeySuggestOnTriggerCharacters = "editor.suggestOnTriggerCharacters";
    public const string KeyAcceptSuggestionOnEnter = "editor.acceptSuggestionOnEnter";
    public const string KeyFindSeedSearchStringFromSelection = "editor.find.seedSearchStringFromSelection";
    public const string KeyFindAutoFindInSelection = "editor.find.autoFindInSelection";
    public const string KeyAccessibilityPageSize = "editor.accessibilityPageSize";
    public const string KeyColorDecorators = "editor.colorDecorators";
    public const string KeyFormatOnType = "editor.formatOnType";
    public const string KeyFormatOnPaste = "editor.formatOnPaste";
    public const string KeyLinkedEditing = "editor.linkedEditing";
    public const string KeySemanticHighlightingEnabled = "editor.semanticHighlighting.enabled";
    public const string KeyFontFamily = "editor.fontFamily";

    public static bool ResolveWindowWordWrap(ConfigurationSnapshot snapshot) =>
        ParseWordWrap(snapshot.Inspect(KeyWordWrap).EffectiveValue, fallback: false);

    public static bool ResolveWindowMinimap(ConfigurationSnapshot snapshot) =>
        ParseBool(snapshot.Inspect(KeyMinimapEnabled).EffectiveValue, fallback: true);

    public static EditorResolvedSettings ResolveForTab(
        ConfigurationSnapshot snapshot,
        Uri? resourceUri,
        string? languageId)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var wrapInspect = snapshot.Inspect(KeyWordWrap, resourceUri, languageId);
        bool? wrapOverride = IsTabSpecificOverride(wrapInspect)
            ? ParseWordWrap(wrapInspect.EffectiveValue, fallback: false)
            : null;

        var minimapInspect = snapshot.Inspect(KeyMinimapEnabled, resourceUri, languageId);
        bool? minimapOverride = IsTabSpecificOverride(minimapInspect)
            ? ParseBool(minimapInspect.EffectiveValue, fallback: true)
            : null;

        int minimapScale = Math.Clamp(
            ParseInt(snapshot.Inspect(KeyMinimapScale, resourceUri, languageId).EffectiveValue, fallback: 1),
            1,
            3);

        string minimapShowSlider = ParseMinimapShowSlider(
            snapshot.Inspect(KeyMinimapShowSlider, resourceUri, languageId).EffectiveValue,
            fallback: "always");

        int minimapMaxColumn = Math.Clamp(
            ParseInt(snapshot.Inspect(KeyMinimapMaxColumn, resourceUri, languageId).EffectiveValue, fallback: 120),
            40,
            240);

        bool minimapRenderCharacters = ParseBool(
            snapshot.Inspect(KeyMinimapRenderCharacters, resourceUri, languageId).EffectiveValue,
            fallback: true);

        var tabSizeInspect = snapshot.Inspect(KeyTabSize, resourceUri, languageId);
        int tabSize = Math.Clamp(
            ParseInt(tabSizeInspect.EffectiveValue, fallback: 4),
            1,
            32);
        bool hasExplicitTabSize = IsExplicitNonDefaultOverride(tabSizeInspect);

        var insertSpacesInspect = snapshot.Inspect(KeyInsertSpaces, resourceUri, languageId);
        bool insertSpaces = ParseBool(
            insertSpacesInspect.EffectiveValue,
            fallback: true);
        bool hasExplicitInsertSpaces = IsExplicitNonDefaultOverride(insertSpacesInspect);

        bool detectIndentation = ParseBool(
            snapshot.Inspect(KeyDetectIndentation, resourceUri, languageId).EffectiveValue,
            fallback: true);

        double fontSize = Math.Clamp(
            ParseDouble(snapshot.Inspect(KeyFontSize, resourceUri, languageId).EffectiveValue, fallback: 14),
            6,
            100);

        double rawLineHeight = ParseDouble(
            snapshot.Inspect(KeyLineHeight, resourceUri, languageId).EffectiveValue,
            fallback: 0);
        double lineHeightPx = rawLineHeight > 0 ? Math.Clamp(rawLineHeight, 10, 120) : 0;

        string lineNumbersMode = ParseLineNumbersMode(
            snapshot.Inspect(KeyLineNumbers, resourceUri, languageId).EffectiveValue,
            fallback: "on");
        bool showLineNumbers = !string.Equals(lineNumbersMode, "off", StringComparison.Ordinal);

        bool showIndentGuides = ParseBool(
            snapshot.Inspect(KeyIndentGuides, resourceUri, languageId).EffectiveValue,
            fallback: true);

        bool smoothScrolling = ParseBool(
            snapshot.Inspect(KeySmoothScrolling, resourceUri, languageId).EffectiveValue,
            fallback: true);

        bool stickyScroll = ParseBool(
            snapshot.Inspect(KeyStickyScrollEnabled, resourceUri, languageId).EffectiveValue,
            fallback: true);

        int stickyScrollMaxLines = Math.Clamp(
            ParseInt(snapshot.Inspect(KeyStickyScrollMaxLineCount, resourceUri, languageId).EffectiveValue, fallback: 5),
            1,
            20);

        bool showCodeLens = ParseBool(
            snapshot.Inspect(KeyCodeLens, resourceUri, languageId).EffectiveValue,
            fallback: true);

        string cursorStyle = ParseCursorStyle(
            snapshot.Inspect(KeyCursorStyle, resourceUri, languageId).EffectiveValue,
            fallback: "line");

        string cursorBlinking = ParseCursorBlinking(
            snapshot.Inspect(KeyCursorBlinking, resourceUri, languageId).EffectiveValue,
            fallback: "blink");

        string cursorSmoothCaretAnimation = ParseCursorSmoothCaretAnimation(
            snapshot.Inspect(KeyCursorSmoothCaretAnimation, resourceUri, languageId).EffectiveValue,
            fallback: "off");

        string renderWhitespace = ParseRenderWhitespace(
            snapshot.Inspect(KeyRenderWhitespace, resourceUri, languageId).EffectiveValue,
            fallback: "selection");

        bool bracketPairColorizationEnabled = ParseBool(
            snapshot.Inspect(KeyBracketPairColorizationEnabled, resourceUri, languageId).EffectiveValue,
            fallback: true);

        bool hoverEnabled = ParseBool(
            snapshot.Inspect(KeyHoverEnabled, resourceUri, languageId).EffectiveValue,
            fallback: true);

        int hoverDelayMs = Math.Clamp(
            ParseInt(snapshot.Inspect(KeyHoverDelay, resourceUri, languageId).EffectiveValue, fallback: 300),
            0,
            2000);

        bool quickSuggestions = ParseBool(
            snapshot.Inspect(KeyQuickSuggestions, resourceUri, languageId).EffectiveValue,
            fallback: true);

        bool suggestOnTriggerCharacters = ParseBool(
            snapshot.Inspect(KeySuggestOnTriggerCharacters, resourceUri, languageId).EffectiveValue,
            fallback: true);

        string acceptSuggestionOnEnter = ParseAcceptSuggestionOnEnter(
            snapshot.Inspect(KeyAcceptSuggestionOnEnter, resourceUri, languageId).EffectiveValue,
            fallback: "on");

        string findSeedSearchStringFromSelection = ParseFindSeedSearchStringFromSelection(
            snapshot.Inspect(KeyFindSeedSearchStringFromSelection, resourceUri, languageId).EffectiveValue,
            fallback: "always");

        string findAutoFindInSelection = ParseFindAutoFindInSelection(
            snapshot.Inspect(KeyFindAutoFindInSelection, resourceUri, languageId).EffectiveValue,
            fallback: "never");

        int accessibilityPageSize = Math.Clamp(
            ParseInt(snapshot.Inspect(KeyAccessibilityPageSize, resourceUri, languageId).EffectiveValue, fallback: 500),
            1,
            10000);

        bool colorDecorators = ParseBool(
            snapshot.Inspect(KeyColorDecorators, resourceUri, languageId).EffectiveValue,
            fallback: true);

        bool formatOnType = ParseBool(
            snapshot.Inspect(KeyFormatOnType, resourceUri, languageId).EffectiveValue,
            fallback: false);

        bool formatOnPaste = ParseBool(
            snapshot.Inspect(KeyFormatOnPaste, resourceUri, languageId).EffectiveValue,
            fallback: false);

        bool linkedEditing = ParseBool(
            snapshot.Inspect(KeyLinkedEditing, resourceUri, languageId).EffectiveValue,
            fallback: false);

        bool semanticHighlighting = ParseSemanticHighlighting(
            snapshot.Inspect(KeySemanticHighlightingEnabled, resourceUri, languageId).EffectiveValue,
            fallback: true);

        var fontFamily = ParseFontFamily(
            snapshot.Inspect(KeyFontFamily, resourceUri, languageId).EffectiveValue);

        return new EditorResolvedSettings
        {
            MinimapOverride = minimapOverride,
            MinimapScale = minimapScale,
            MinimapShowSlider = minimapShowSlider,
            MinimapMaxColumn = minimapMaxColumn,
            MinimapRenderCharacters = minimapRenderCharacters,
            WordWrapOverride = wrapOverride,
            TabSize = tabSize,
            InsertSpaces = insertSpaces,
            DetectIndentation = detectIndentation,
            HasExplicitTabSizeOverride = hasExplicitTabSize,
            HasExplicitInsertSpacesOverride = hasExplicitInsertSpaces,
            FontSize = fontSize,
            LineHeightPx = lineHeightPx,
            ShowLineNumbers = showLineNumbers,
            LineNumbersMode = lineNumbersMode,
            ShowIndentGuides = showIndentGuides,
            SmoothScrolling = smoothScrolling,
            StickyScroll = stickyScroll,
            StickyScrollMaxLineCount = stickyScrollMaxLines,
            ShowCodeLens = showCodeLens,
            CursorStyle = cursorStyle,
            CursorBlinking = cursorBlinking,
            CursorSmoothCaretAnimation = cursorSmoothCaretAnimation,
            RenderWhitespace = renderWhitespace,
            BracketPairColorizationEnabled = bracketPairColorizationEnabled,
            HoverEnabled = hoverEnabled,
            HoverDelayMs = hoverDelayMs,
            QuickSuggestions = quickSuggestions,
            SuggestOnTriggerCharacters = suggestOnTriggerCharacters,
            AcceptSuggestionOnEnter = acceptSuggestionOnEnter,
            FindSeedSearchStringFromSelection = findSeedSearchStringFromSelection,
            FindAutoFindInSelection = findAutoFindInSelection,
            AccessibilityPageSize = accessibilityPageSize,
            ColorDecorators = colorDecorators,
            FormatOnType = formatOnType,
            FormatOnPaste = formatOnPaste,
            LinkedEditing = linkedEditing,
            SemanticHighlighting = semanticHighlighting,
            FontFamily = fontFamily,
            ConfigurationGeneration = snapshot.Generation,
        };
    }

    private static bool IsTabSpecificOverride(ConfigurationInspectionResult inspection) =>
        inspection.Source is { } source &&
        (source.IsLanguageOverride || source.Layer == ConfigurationLayer.WorkspaceFolder);

    private static bool IsExplicitNonDefaultOverride(ConfigurationInspectionResult inspection) =>
        inspection.Source is { } source &&
        source.Layer != ConfigurationLayer.Default;

    /// <summary>
    /// Detects indentation style (tabs vs 2/4/8 spaces) from file contents.
    /// Returns <see langword="false"/> when the document has no clear indented lines.
    /// </summary>
    public static bool TryDetectFileIndentation(string text, out bool insertSpaces, out int tabSize)
    {
        insertSpaces = true;
        tabSize = 4;
        if (string.IsNullOrEmpty(text))
            return false;

        int tabLines = 0;
        int spaceLines = 0;
        int twoSpaceOddLines = 0;
        int fourSpaceLines = 0;
        int delta2 = 0;
        int delta4 = 0;
        int delta8 = 0;
        int prevSpaces = 0;
        int inspectedLines = 0;
        const int MaxLinesToInspect = 200;

        int pos = 0;
        while (pos < text.Length && inspectedLines < MaxLinesToInspect)
        {
            int lineStart = pos;
            int lineEnd = text.IndexOf('\n', lineStart);
            if (lineEnd < 0)
            {
                lineEnd = text.Length;
                pos = text.Length;
            }
            else
            {
                pos = lineEnd + 1;
                if (lineEnd > lineStart && text[lineEnd - 1] == '\r')
                    lineEnd--;
            }

            if (lineEnd <= lineStart)
                continue;

            int i = lineStart;
            int leadingTabs = 0;
            int leadingSpaces = 0;
            while (i < lineEnd)
            {
                char ch = text[i];
                if (ch == '\t')
                {
                    leadingTabs++;
                    i++;
                }
                else if (ch == ' ')
                {
                    leadingSpaces++;
                    i++;
                }
                else
                {
                    break;
                }
            }

            // Skip whitespace-only lines and block-comment alignment lines like " * ..."
            if (i >= lineEnd)
                continue;

            inspectedLines++;

            if (leadingSpaces == 1 && text[i] == '*')
                continue;

            if (leadingTabs > 0 && leadingSpaces == 0)
            {
                tabLines++;
                prevSpaces = 0;
            }
            else if (leadingSpaces >= 2 && leadingTabs == 0)
            {
                spaceLines++;
                if (leadingSpaces % 4 == 2)
                    twoSpaceOddLines++;
                else if (leadingSpaces % 4 == 0)
                    fourSpaceLines++;

                int diff = Math.Abs(leadingSpaces - prevSpaces);
                if (diff == 2) delta2++;
                else if (diff == 4) delta4++;
                else if (diff == 8) delta8++;

                prevSpaces = leadingSpaces;
            }
            else if (leadingSpaces == 0 && leadingTabs == 0)
            {
                prevSpaces = 0;
            }
        }

        if (tabLines == 0 && spaceLines == 0)
            return false;

        if (tabLines > spaceLines)
        {
            insertSpaces = false;
            tabSize = 4;
            return true;
        }

        insertSpaces = true;
        if (twoSpaceOddLines > 0 || (delta2 > 0 && delta2 >= delta4))
        {
            tabSize = 2;
            return true;
        }
        if (delta4 > 0 || fourSpaceLines > 0)
        {
            tabSize = 4;
            return true;
        }
        if (delta8 > 0)
        {
            tabSize = 8;
            return true;
        }

        return false;
    }

    private static bool ParseWordWrap(JsonElement? element, bool fallback)
    {
        if (element is not { } e)
            return fallback;

        if (e.ValueKind == JsonValueKind.True) return true;
        if (e.ValueKind == JsonValueKind.False) return false;
        if (e.ValueKind == JsonValueKind.String)
        {
            return e.GetString()?.ToLowerInvariant() switch
            {
                "off" => false,
                "on" or "wordwrapcolumn" or "bounded" => true,
                _ => fallback,
            };
        }
        return fallback;
    }

    private static string ParseLineNumbersMode(JsonElement? element, string fallback)
    {
        if (element is not { } e)
            return fallback;

        if (e.ValueKind == JsonValueKind.True) return "on";
        if (e.ValueKind == JsonValueKind.False) return "off";
        if (e.ValueKind == JsonValueKind.String)
        {
            return e.GetString()?.Trim().ToLowerInvariant() switch
            {
                "off" => "off",
                "relative" => "relative",
                "on" or "interval" => "on",
                _ => fallback,
            };
        }
        return fallback;
    }

    private static string ParseCursorSmoothCaretAnimation(JsonElement? element, string fallback) =>
        element is { ValueKind: JsonValueKind.String } e
            ? e.GetString()?.Trim().ToLowerInvariant() switch
            {
                "off" => "off",
                "explicit" => "explicit",
                "on" => "on",
                _ => fallback,
            }
            : fallback;

    private static string ParseAcceptSuggestionOnEnter(JsonElement? element, string fallback) =>
        element is { ValueKind: JsonValueKind.String } e
            ? e.GetString()?.Trim().ToLowerInvariant() switch
            {
                "on" => "on",
                "smart" => "smart",
                "off" => "off",
                _ => fallback,
            }
            : fallback;

    private static string ParseFindSeedSearchStringFromSelection(JsonElement? element, string fallback) =>
        element is { ValueKind: JsonValueKind.String } e
            ? e.GetString()?.Trim().ToLowerInvariant() switch
            {
                "never" => "never",
                "always" => "always",
                "selection" => "selection",
                _ => fallback,
            }
            : fallback;

    private static string ParseFindAutoFindInSelection(JsonElement? element, string fallback) =>
        element is { ValueKind: JsonValueKind.String } e
            ? e.GetString()?.Trim().ToLowerInvariant() switch
            {
                "never" => "never",
                "always" => "always",
                "multiline" => "multiline",
                _ => fallback,
            }
            : fallback;

    private static bool ParseSemanticHighlighting(JsonElement? element, bool fallback)
    {
        if (element is not { } e)
            return fallback;

        if (e.ValueKind == JsonValueKind.True) return true;
        if (e.ValueKind == JsonValueKind.False) return false;
        if (e.ValueKind == JsonValueKind.String)
        {
            return !string.Equals(e.GetString(), "false", StringComparison.OrdinalIgnoreCase);
        }
        return fallback;
    }

    private static bool ParseBool(JsonElement? element, bool fallback)
    {
        if (element is not { } e)
            return fallback;
        return e.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => fallback,
        };
    }

    private static string ParseMinimapShowSlider(JsonElement? element, string fallback) =>
        element is { ValueKind: JsonValueKind.String } e &&
        string.Equals(e.GetString(), "mouseover", StringComparison.OrdinalIgnoreCase)
            ? "mouseover"
            : fallback;

    private static string ParseCursorStyle(JsonElement? element, string fallback) =>
        element is { ValueKind: JsonValueKind.String } e
            ? e.GetString()?.Trim().ToLowerInvariant() switch
            {
                "line" => "line",
                "block" => "block",
                "underline" => "underline",
                "line-thin" => "line-thin",
                "block-outline" => "block-outline",
                "underline-thin" => "underline-thin",
                _ => fallback,
            }
            : fallback;

    private static string ParseCursorBlinking(JsonElement? element, string fallback) =>
        element is { ValueKind: JsonValueKind.String } e
            ? e.GetString()?.Trim().ToLowerInvariant() switch
            {
                "blink" => "blink",
                "smooth" => "smooth",
                "phase" => "phase",
                "expand" => "expand",
                "solid" => "solid",
                _ => fallback,
            }
            : fallback;

    private static string ParseRenderWhitespace(JsonElement? element, string fallback) =>
        element is { ValueKind: JsonValueKind.String } e
            ? e.GetString()?.Trim().ToLowerInvariant() switch
            {
                "none" => "none",
                "boundary" => "boundary",
                "selection" => "selection",
                "trailing" => "trailing",
                "all" => "all",
                _ => fallback,
            }
            : fallback;

    private static int ParseInt(JsonElement? element, int fallback)
    {
        if (element is not { } e || e.ValueKind != JsonValueKind.Number)
            return fallback;
        if (e.TryGetInt32(out var i))
            return i;
        if (e.TryGetDouble(out var d) && double.IsFinite(d))
            return (int)Math.Round(d);
        return fallback;
    }

    private static double ParseDouble(JsonElement? element, double fallback)
    {
        if (element is not { } e || e.ValueKind != JsonValueKind.Number)
            return fallback;
        return e.TryGetDouble(out var d) && double.IsFinite(d) ? d : fallback;
    }

    private static IReadOnlyList<string>? ParseFontFamily(JsonElement? element)
    {
        if (element is not { } e || e.ValueKind != JsonValueKind.String)
            return null;

        var raw = e.GetString();
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var parts = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var list = new List<string>(parts.Length);
        for (int i = 0; i < parts.Length; i++)
        {
            var cleaned = parts[i].Trim('\'', '"', ' ');
            if (cleaned.Length > 0)
                list.Add(cleaned);
        }
        return list.Count > 0 ? list : null;
    }
}

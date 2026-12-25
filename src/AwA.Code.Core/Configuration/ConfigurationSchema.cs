using System.Collections.Frozen;
using System.Text.Json;
using AwA.Code.Core.Foundation;

namespace AwA.Code.Core.Configuration;

[Flags]
public enum ConfigurationValueType
{
    Any = 0,
    Null = 1 << 0,
    Boolean = 1 << 1,
    Integer = 1 << 2,
    Number = 1 << 3,
    String = 1 << 4,
    Array = 1 << 5,
    Object = 1 << 6,
}

/// <summary>
/// Matches VS Code / Code OSS ConfigurationScope numeric values (1..7) for direct Extension Host projection.
/// </summary>
public enum ConfigurationScopeKind
{
    Application = 1,
    Machine = 2,
    ApplicationMachine = 3,
    Window = 4,
    Resource = 5,
    LanguageOverridable = 6,
    MachineOverridable = 7,
}

public enum ConfigurationObjectMergeMode
{
    /// <summary>Higher layer replaces the entire object value.</summary>
    Replace = 0,

    /// <summary>Higher layer merges only fields explicitly listed in <see cref="SettingDefinition.AllowedObjectMergeFields"/>.</summary>
    MergeAllowedFields = 1,

    /// <summary>Higher layer merges all fields of the object map (e.g. files.associations / files.exclude).</summary>
    MergeAllFields = 2,
}

public enum ConfigurationDiagnosticCode
{
    None = 0,
    JsoncSyntaxError = 1,
    UnexpectedRootKind = 2,
    InvalidType = 3,
    InvalidEnumValue = 4,
    NumberOutOfRange = 5,
    WorkspaceFileInvalid = 6,
    IoError = 7,
}

public sealed record SettingDefinition(
    string Key,
    ConfigurationValueType ValueType = ConfigurationValueType.Any,
    JsonElement? DefaultValue = null,
    ConfigurationScopeKind Scope = ConfigurationScopeKind.Window,
    bool RequiresTrust = false,
    bool RequiresRestart = false,
    ConfigurationObjectMergeMode ObjectMergeMode = ConfigurationObjectMergeMode.Replace,
    IReadOnlySet<string>? AllowedObjectMergeFields = null,
    IReadOnlyList<JsonElement>? EnumValues = null,
    double? Minimum = null,
    double? Maximum = null,
    string OwnerId = "builtin",
    long OwnerGeneration = 0,
    string? Description = null)
{
    public bool AllowsWorkspaceOverride => Scope is
        ConfigurationScopeKind.Window or
        ConfigurationScopeKind.Resource or
        ConfigurationScopeKind.LanguageOverridable or
        ConfigurationScopeKind.MachineOverridable;

    public bool AllowsFolderOverride => Scope is
        ConfigurationScopeKind.Resource or
        ConfigurationScopeKind.LanguageOverridable or
        ConfigurationScopeKind.MachineOverridable;

    public bool AllowsLanguageOverride => Scope is
        ConfigurationScopeKind.LanguageOverridable or
        ConfigurationScopeKind.MachineOverridable;

    public bool TryValidate(JsonElement value, out ConfigurationDiagnosticCode failureCode)
    {
        if (!MatchesValueType(value, ValueType))
        {
            failureCode = ConfigurationDiagnosticCode.InvalidType;
            return false;
        }

        if (value.ValueKind == JsonValueKind.Number && (Minimum.HasValue || Maximum.HasValue))
        {
            if (value.TryGetDouble(out var d))
            {
                if ((Minimum.HasValue && d < Minimum.Value) || (Maximum.HasValue && d > Maximum.Value))
                {
                    failureCode = ConfigurationDiagnosticCode.NumberOutOfRange;
                    return false;
                }
            }
        }

        if (EnumValues is { Count: > 0 })
        {
            bool matched = false;
            for (int i = 0; i < EnumValues.Count; i++)
            {
                if (JsonElementEquality.AreEqual(value, EnumValues[i]))
                {
                    matched = true;
                    break;
                }
            }

            if (!matched)
            {
                failureCode = ConfigurationDiagnosticCode.InvalidEnumValue;
                return false;
            }
        }

        failureCode = ConfigurationDiagnosticCode.None;
        return true;
    }

    public static bool MatchesValueType(JsonElement value, ConfigurationValueType expected)
    {
        if (expected == ConfigurationValueType.Any)
            return true;

        return value.ValueKind switch
        {
            JsonValueKind.Null => (expected & ConfigurationValueType.Null) != 0,
            JsonValueKind.True or JsonValueKind.False => (expected & ConfigurationValueType.Boolean) != 0,
            JsonValueKind.String => (expected & ConfigurationValueType.String) != 0,
            JsonValueKind.Array => (expected & ConfigurationValueType.Array) != 0,
            JsonValueKind.Object => (expected & ConfigurationValueType.Object) != 0,
            JsonValueKind.Number => (expected & ConfigurationValueType.Number) != 0 ||
                ((expected & ConfigurationValueType.Integer) != 0 && IsIntegralNumber(value)),
            _ => false,
        };
    }

    private static bool IsIntegralNumber(JsonElement value)
    {
        if (value.TryGetInt64(out _))
            return true;
        if (value.TryGetDouble(out var d))
            return double.IsFinite(d) && Math.Truncate(d) == d;
        return false;
    }
}

public sealed record ConfigurationDefaultOverride(
    IReadOnlyList<string> LanguageIds,
    IReadOnlyDictionary<string, JsonElement> Values,
    string OwnerId = "builtin",
    long OwnerGeneration = 0);

public sealed record ParsedExtensionConfiguration(
    IReadOnlyList<SettingDefinition> Definitions,
    IReadOnlyList<ConfigurationDefaultOverride> DefaultLanguageOverrides);

/// <summary>
/// Generic VS Code <c>contributes.configuration</c> and <c>contributes.configurationDefaults</c> parser.
/// Contains zero extension-specific special cases.
/// </summary>
public static class ConfigurationSchemaParser
{
    public static ParsedExtensionConfiguration ParseExtensionManifest(
        string ownerId,
        JsonElement manifestRoot,
        long ownerGeneration = 0,
        Func<string?, string?>? localizeDisplayText = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);
        if (manifestRoot.ValueKind != JsonValueKind.Object ||
            !manifestRoot.TryGetProperty("contributes", out var contributes) ||
            contributes.ValueKind != JsonValueKind.Object)
        {
            return new ParsedExtensionConfiguration([], []);
        }

        var definitions = new List<SettingDefinition>();
        if (contributes.TryGetProperty("configuration", out var configurationElement))
            ParseConfigurationElement(ownerId, configurationElement, ownerGeneration, definitions, localizeDisplayText);

        var defaultOverrides = new List<ConfigurationDefaultOverride>();
        if (contributes.TryGetProperty("configurationDefaults", out var defaultsElement))
            ParseConfigurationDefaultsElement(ownerId, defaultsElement, ownerGeneration, defaultOverrides);

        return new ParsedExtensionConfiguration(definitions, defaultOverrides);
    }

    public static IReadOnlyList<SettingDefinition> ParseExtensionConfiguration(
        string ownerId,
        JsonElement contributesConfiguration,
        long ownerGeneration = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);
        var definitions = new List<SettingDefinition>();
        ParseConfigurationElement(ownerId, contributesConfiguration, ownerGeneration, definitions);
        return definitions;
    }

    public static bool TryParsePackageJsonFile(
        string ownerId,
        string packageJsonPath,
        out ParsedExtensionConfiguration result,
        long ownerGeneration = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(packageJsonPath);

        if (!File.Exists(packageJsonPath))
        {
            result = new ParsedExtensionConfiguration([], []);
            return false;
        }

        try
        {
            var bytes = File.ReadAllBytes(packageJsonPath);
            var parsed = JsoncParser.ParseBytes(bytes);
            if (!parsed.Succeeded || parsed.RootElement is not { ValueKind: JsonValueKind.Object } root)
            {
                result = new ParsedExtensionConfiguration([], []);
                return false;
            }

            result = ParseExtensionManifest(ownerId, root, ownerGeneration);
            return true;
        }
        catch (IOException)
        {
            result = new ParsedExtensionConfiguration([], []);
            return false;
        }
    }

    private static void ParseConfigurationElement(
        string ownerId,
        JsonElement element,
        long ownerGeneration,
        List<SettingDefinition> output,
        Func<string?, string?>? localizeDisplayText = null)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            ParseConfigurationSection(ownerId, element, ownerGeneration, output, localizeDisplayText);
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object)
                    ParseConfigurationSection(ownerId, item, ownerGeneration, output, localizeDisplayText);
            }
        }
    }

    private static void ParseConfigurationSection(
        string ownerId,
        JsonElement section,
        long ownerGeneration,
        List<SettingDefinition> output,
        Func<string?, string?>? localizeDisplayText)
    {
        if (!section.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object)
            return;

        foreach (var prop in properties.EnumerateObject())
        {
            var key = prop.Name;
            if (!ConfigurationKeyRules.IsValidSettingKey(key) || prop.Value.ValueKind != JsonValueKind.Object)
                continue;

            var schema = prop.Value;
            var valueType = ParseValueType(schema);
            JsonElement? defaultValue = schema.TryGetProperty("default", out var defElem)
                ? defElem.Clone()
                : null;
            var scope = ParseScope(schema);
            bool requiresTrust = schema.TryGetProperty("restricted", out var restricted) &&
                                 restricted.ValueKind == JsonValueKind.True;
            bool requiresRestart = schema.TryGetProperty("requiresRestart", out var restart) &&
                                   restart.ValueKind == JsonValueKind.True;
            string? description = schema.TryGetProperty("description", out var desc) && desc.ValueKind == JsonValueKind.String
                ? desc.GetString()
                : schema.TryGetProperty("markdownDescription", out var markdown) && markdown.ValueKind == JsonValueKind.String
                    ? markdown.GetString()
                    : null;
            if (localizeDisplayText is not null)
                description = localizeDisplayText(description);

            double? minimum = schema.TryGetProperty("minimum", out var minEl) && minEl.ValueKind == JsonValueKind.Number && minEl.TryGetDouble(out var minVal)
                ? minVal
                : null;
            double? maximum = schema.TryGetProperty("maximum", out var maxEl) && maxEl.ValueKind == JsonValueKind.Number && maxEl.TryGetDouble(out var maxVal)
                ? maxVal
                : null;

            List<JsonElement>? enumValues = null;
            if (schema.TryGetProperty("enum", out var enumEl) && enumEl.ValueKind == JsonValueKind.Array)
            {
                enumValues = [];
                foreach (var item in enumEl.EnumerateArray())
                    enumValues.Add(item.Clone());
            }

            var (mergeMode, allowedFields) = ParseObjectMergePolicy(schema, valueType);

            output.Add(new SettingDefinition(
                Key: key,
                ValueType: valueType,
                DefaultValue: defaultValue,
                Scope: scope,
                RequiresTrust: requiresTrust,
                RequiresRestart: requiresRestart,
                ObjectMergeMode: mergeMode,
                AllowedObjectMergeFields: allowedFields,
                EnumValues: enumValues,
                Minimum: minimum,
                Maximum: maximum,
                OwnerId: ownerId,
                OwnerGeneration: ownerGeneration,
                Description: description));
        }
    }

    private static void ParseConfigurationDefaultsElement(
        string ownerId,
        JsonElement element,
        long ownerGeneration,
        List<ConfigurationDefaultOverride> output)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return;

        foreach (var prop in element.EnumerateObject())
        {
            if (!ConfigurationKeyRules.TryParseLanguageOverrideBlockKey(prop.Name, out var languageIds) ||
                prop.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var inner in prop.Value.EnumerateObject())
            {
                if (ConfigurationKeyRules.IsValidSettingKey(inner.Name))
                    values[inner.Name] = inner.Value.Clone();
            }

            if (values.Count > 0)
                output.Add(new ConfigurationDefaultOverride(languageIds, values, ownerId, ownerGeneration));
        }
    }

    private static ConfigurationValueType ParseValueType(JsonElement schema)
    {
        if (!schema.TryGetProperty("type", out var typeProp))
            return ConfigurationValueType.Any;

        if (typeProp.ValueKind == JsonValueKind.String)
            return MapSingleType(typeProp.GetString());

        if (typeProp.ValueKind == JsonValueKind.Array)
        {
            var combined = ConfigurationValueType.Any;
            foreach (var item in typeProp.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                    combined |= MapSingleType(item.GetString());
            }
            return combined;
        }

        return ConfigurationValueType.Any;
    }

    private static ConfigurationValueType MapSingleType(string? typeName)
    {
        if (string.IsNullOrEmpty(typeName))
            return ConfigurationValueType.Any;

        ReadOnlySpan<char> span = typeName.AsSpan().Trim();
        if (span.Equals("null", StringComparison.OrdinalIgnoreCase)) return ConfigurationValueType.Null;
        if (span.Equals("boolean", StringComparison.OrdinalIgnoreCase)) return ConfigurationValueType.Boolean;
        if (span.Equals("integer", StringComparison.OrdinalIgnoreCase)) return ConfigurationValueType.Integer;
        if (span.Equals("number", StringComparison.OrdinalIgnoreCase)) return ConfigurationValueType.Number;
        if (span.Equals("string", StringComparison.OrdinalIgnoreCase)) return ConfigurationValueType.String;
        if (span.Equals("array", StringComparison.OrdinalIgnoreCase)) return ConfigurationValueType.Array;
        if (span.Equals("object", StringComparison.OrdinalIgnoreCase)) return ConfigurationValueType.Object;
        return ConfigurationValueType.Any;
    }

    private static ConfigurationScopeKind ParseScope(JsonElement schema)
    {
        if (!schema.TryGetProperty("scope", out var scopeProp) || scopeProp.ValueKind != JsonValueKind.String)
            return ConfigurationScopeKind.Window;

        var raw = scopeProp.GetString();
        if (string.IsNullOrEmpty(raw))
            return ConfigurationScopeKind.Window;

        ReadOnlySpan<char> span = raw.AsSpan().Trim();
        if (span.Equals("application", StringComparison.OrdinalIgnoreCase)) return ConfigurationScopeKind.Application;
        if (span.Equals("machine", StringComparison.OrdinalIgnoreCase)) return ConfigurationScopeKind.Machine;
        if (span.Equals("application-machine", StringComparison.OrdinalIgnoreCase)) return ConfigurationScopeKind.ApplicationMachine;
        if (span.Equals("window", StringComparison.OrdinalIgnoreCase)) return ConfigurationScopeKind.Window;
        if (span.Equals("resource", StringComparison.OrdinalIgnoreCase)) return ConfigurationScopeKind.Resource;
        if (span.Equals("language-overridable", StringComparison.OrdinalIgnoreCase)) return ConfigurationScopeKind.LanguageOverridable;
        if (span.Equals("machine-overridable", StringComparison.OrdinalIgnoreCase)) return ConfigurationScopeKind.MachineOverridable;
        return ConfigurationScopeKind.Window;
    }

    private static (ConfigurationObjectMergeMode Mode, IReadOnlySet<string>? AllowedFields) ParseObjectMergePolicy(
        JsonElement schema,
        ConfigurationValueType valueType)
    {
        if ((valueType & ConfigurationValueType.Object) == 0 && valueType != ConfigurationValueType.Any)
            return (ConfigurationObjectMergeMode.Replace, null);

        if (schema.TryGetProperty("properties", out var objProps) && objProps.ValueKind == JsonValueKind.Object)
        {
            HashSet<string> allowed = [with(StringComparer.Ordinal)];
            foreach (var prop in objProps.EnumerateObject())
            {
                if (!ConfigurationKeyRules.IsForbiddenPathSegment(prop.Name))
                    allowed.Add(prop.Name);
            }

            if (allowed.Count > 0)
            {
                bool additionalAllowed = schema.TryGetProperty("additionalProperties", out var addProp) &&
                    (addProp.ValueKind == JsonValueKind.True || addProp.ValueKind == JsonValueKind.Object);
                return additionalAllowed
                    ? (ConfigurationObjectMergeMode.MergeAllFields, allowed)
                    : (ConfigurationObjectMergeMode.MergeAllowedFields, allowed);
            }
        }

        if (schema.TryGetProperty("additionalProperties", out var additional) &&
            (additional.ValueKind == JsonValueKind.True || additional.ValueKind == JsonValueKind.Object))
        {
            return (ConfigurationObjectMergeMode.MergeAllFields, null);
        }

        return (ConfigurationObjectMergeMode.Replace, null);
    }
}

/// <summary>
/// Built-in AwA.Code / VS Code core setting definitions.
/// </summary>
public static class BuiltInConfigurationDefinitions
{
    private static readonly SettingDefinition[] AllDefinitions = BuildBuiltInDefinitions();

    public static IReadOnlyList<SettingDefinition> All => AllDefinitions;

    internal static SettingDefinition[] AllArray => AllDefinitions;

    internal static FrozenDictionary<string, SettingDefinition> DefaultFrozenDefinitions => BuiltInCacheHolder.FrozenDefinitions;

    internal static FrozenSet<string> DefaultAllKeys => BuiltInCacheHolder.AllKeys;

    internal static FrozenDictionary<string, string[]> DefaultSectionKeysByPrefix => BuiltInCacheHolder.SectionKeysByPrefix;

    internal static ConfigurationSchemaSnapshot DefaultSchemaSnapshot => BuiltInCacheHolder.SchemaSnapshot;

    private static class BuiltInCacheHolder
    {
        internal static readonly FrozenDictionary<string, SettingDefinition> FrozenDefinitions = BuildFrozenDefinitions();
        internal static readonly FrozenSet<string> AllKeys = FrozenDefinitions.Keys.ToFrozenSet(StringComparer.Ordinal);
        internal static readonly FrozenDictionary<string, string[]> SectionKeysByPrefix =
            ConfigurationSnapshot.BuildSectionPrefixIndex(AllKeys);
        internal static readonly ConfigurationSchemaSnapshot SchemaSnapshot =
            new(1, FrozenDefinitions, []);

        private static FrozenDictionary<string, SettingDefinition> BuildFrozenDefinitions()
        {
            Dictionary<string, SettingDefinition> map = [with(capacity: AllDefinitions.Length, comparer: StringComparer.Ordinal)];
            for (int i = 0; i < AllDefinitions.Length; i++)
            {
                var def = AllDefinitions[i];
                if (ConfigurationKeyRules.IsValidSettingKey(def.Key))
                    map[def.Key] = def;
            }
            return map.ToFrozenDictionary(StringComparer.Ordinal);
        }
    }

    private static SettingDefinition[] BuildBuiltInDefinitions() =>
    [
        // ---- Text Editor: Cursor (editor.cursor) ----
        new("editor.cursorStyle", ConfigurationValueType.String, JsonValue("line"), ConfigurationScopeKind.LanguageOverridable,
            EnumValues: [JsonValue("line"), JsonValue("block"), JsonValue("underline"), JsonValue("line-thin"), JsonValue("block-outline"), JsonValue("underline-thin")],
            Description: "Controls the shape of the editor cursor."),
        new("editor.cursorBlinking", ConfigurationValueType.String, JsonValue("blink"), ConfigurationScopeKind.LanguageOverridable,
            EnumValues: [JsonValue("blink"), JsonValue("smooth"), JsonValue("phase"), JsonValue("expand"), JsonValue("solid")],
            Description: "Controls how the cursor blinks."),
        new("editor.cursorSmoothCaretAnimation", ConfigurationValueType.String, JsonValue("off"), ConfigurationScopeKind.LanguageOverridable,
            EnumValues: [JsonValue("off"), JsonValue("explicit"), JsonValue("on")],
            Description: "Enables smooth animation of caret movements."),

        // ---- Text Editor: Find (editor.find) ----
        new("editor.find.seedSearchStringFromSelection", ConfigurationValueType.String, JsonValue("always"), ConfigurationScopeKind.LanguageOverridable,
            EnumValues: [JsonValue("never"), JsonValue("always"), JsonValue("selection")],
            Description: "Uses the current selection as the initial Find query."),
        new("editor.find.autoFindInSelection", ConfigurationValueType.String, JsonValue("never"), ConfigurationScopeKind.LanguageOverridable,
            EnumValues: [JsonValue("never"), JsonValue("always"), JsonValue("multiline")],
            Description: "Controls when Find in Selection turns on automatically."),

        // ---- Text Editor: Font (editor.font) ----
        new("editor.fontSize", ConfigurationValueType.Number, JsonValue(14), ConfigurationScopeKind.LanguageOverridable,
            Minimum: 8, Maximum: 72,
            Description: "Editor font size in pixels."),
        new("editor.fontFamily", ConfigurationValueType.String, JsonValue(""), ConfigurationScopeKind.LanguageOverridable,
            Description: "Editor font families, separated by commas."),
        new("editor.lineHeight", ConfigurationValueType.Number, JsonValue(0), ConfigurationScopeKind.LanguageOverridable,
            Minimum: 0, Maximum: 100,
            Description: "Line height in pixels. Use 0 to calculate it from the font size."),
        new("editor.fontLigatures", ConfigurationValueType.Boolean, JsonValue(false), ConfigurationScopeKind.LanguageOverridable,
            Description: "Enables font ligatures (the calt and liga font features)."),
        new("editor.allowVariableFonts", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.LanguageOverridable,
            Description: "Allows variable fonts in the editor."),
        new("editor.allowVariableFontsInAccessibilityMode", ConfigurationValueType.Boolean, JsonValue(false), ConfigurationScopeKind.LanguageOverridable,
            Description: "Allows variable fonts in the editor in accessibility mode."),
        new("editor.allowVariableLineHeights", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.LanguageOverridable,
            Description: "Allows variable line heights in the editor."),

        // ---- Text Editor: Formatting (editor.formatting) ----
        new("editor.formatOnSave", ConfigurationValueType.Boolean, JsonValue(false), ConfigurationScopeKind.LanguageOverridable,
            Description: "Formats a document with an available language server or local formatter before saving."),
        new("emmet.triggerExpansionOnTab", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.LanguageOverridable,
            Description: "Expands Emmet abbreviations with Tab in HTML, JSX, TSX, XML, and CSS files."),
        new("editor.formatOnPaste", ConfigurationValueType.Boolean, JsonValue(false), ConfigurationScopeKind.LanguageOverridable,
            Description: "Automatically formats pasted text."),
        new("editor.tabSize", ConfigurationValueType.Integer, JsonValue(4), ConfigurationScopeKind.LanguageOverridable,
            Minimum: 1, Maximum: 16,
            Description: "Number of spaces represented by a tab."),
        new("editor.insertSpaces", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.LanguageOverridable,
            Description: "Inserts spaces instead of tabs when you press Tab."),
        new("editor.detectIndentation", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.LanguageOverridable,
            Description: "Detects Tab Size and Insert Spaces from the file when it is opened."),

        // ---- Text Editor: Diff Editor (editor.diffEditor) ----
        new("diffEditor.renderSideBySide", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.LanguageOverridable,
            Description: "Displays differences side by side or inline."),
        new("diffEditor.ignoreTrimWhitespace", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.LanguageOverridable,
            Description: "Ignores changes in leading and trailing whitespace when comparing files."),
        new("diffEditor.overviewRulerWidth", ConfigurationValueType.Integer, JsonValue(14), ConfigurationScopeKind.LanguageOverridable,
            Minimum: 10, Maximum: 36,
            Description: "Width in pixels of the diff overview ruler showing added, modified, and deleted change markers on the right scrollbar."),

        // ---- Text Editor: Minimap (editor.minimap) ----
        new("editor.minimap.enabled", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.LanguageOverridable,
            Description: "Displays a minimap on the right side of the editor."),
        new("editor.minimap.scale", ConfigurationValueType.Integer, JsonValue(1), ConfigurationScopeKind.LanguageOverridable,
            Minimum: 1, Maximum: 3,
            Description: "Scale of the minimap: 1, 2, or 3."),
        new("editor.minimap.showSlider", ConfigurationValueType.String, JsonValue("always"), ConfigurationScopeKind.LanguageOverridable,
            EnumValues: [JsonValue("always"), JsonValue("mouseover")],
            Description: "Controls when the minimap slider is visible."),
        new("editor.minimap.maxColumn", ConfigurationValueType.Integer, JsonValue(120), ConfigurationScopeKind.LanguageOverridable,
            Minimum: 40, Maximum: 240,
            Description: "Maximum number of columns displayed in the minimap."),
        new("editor.minimap.renderCharacters", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.LanguageOverridable,
            Description: "Renders actual characters in the minimap rather than color blocks."),

        // ---- Text Editor: Suggestions (editor.suggest) ----
        new("editor.quickSuggestions", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.LanguageOverridable,
            Description: "Shows suggestions automatically as you type."),
        new("editor.suggestOnTriggerCharacters", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.LanguageOverridable,
            Description: "Shows suggestions after you type a trigger character."),
        new("editor.acceptSuggestionOnEnter", ConfigurationValueType.String, JsonValue("on"), ConfigurationScopeKind.LanguageOverridable,
            EnumValues: [JsonValue("on"), JsonValue("smart"), JsonValue("off")],
            Description: "Allows Enter, in addition to Tab, to accept a suggestion."),

        // ---- Text Editor: View & Accessibility (editor) ----
        new("editor.accessibilityPageSize", ConfigurationValueType.Integer, JsonValue(500), ConfigurationScopeKind.LanguageOverridable,
            Minimum: 1, Maximum: 10000,
            Description: "Number of editor lines a screen reader can read at once. The default becomes 500 when a screen reader is detected. Larger values may affect performance."),
        new("editor.accessibilitySupport", ConfigurationValueType.String, JsonValue("auto"), ConfigurationScopeKind.LanguageOverridable,
            EnumValues: [JsonValue("auto"), JsonValue("on"), JsonValue("off")],
            Description: "Controls whether the interface is optimized for screen readers."),
        new("editor.lineNumbers", ConfigurationValueType.String, JsonValue("on"), ConfigurationScopeKind.LanguageOverridable,
            EnumValues: [JsonValue("on"), JsonValue("off"), JsonValue("relative"), JsonValue("interval")],
            Description: "Controls how line numbers are displayed in the editor gutter."),
        new("editor.wordWrap", ConfigurationValueType.String, JsonValue("off"), ConfigurationScopeKind.LanguageOverridable,
            EnumValues: [JsonValue("off"), JsonValue("on"), JsonValue("wordWrapColumn"), JsonValue("bounded")],
            Description: "Controls how long lines wrap in the editor."),
        new("editor.renderWhitespace", ConfigurationValueType.String, JsonValue("selection"), ConfigurationScopeKind.LanguageOverridable,
            EnumValues: [JsonValue("none"), JsonValue("boundary"), JsonValue("selection"), JsonValue("trailing"), JsonValue("all")],
            Description: "Controls how whitespace such as spaces and tabs is displayed."),
        new("editor.stickyScroll.enabled", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.LanguageOverridable,
            Description: "Keeps the current nested scopes visible at the top of the editor."),
        new("editor.stickyScroll.maxLineCount", ConfigurationValueType.Integer, JsonValue(5), ConfigurationScopeKind.LanguageOverridable,
            Minimum: 1, Maximum: 20,
            Description: "Maximum number of sticky lines to show at the top of the editor."),
        new("editor.bracketPairColorization.enabled", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.LanguageOverridable,
            Description: "Enables bracket pair colorization."),
        new("editor.smoothScrolling", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.LanguageOverridable,
            Description: "Enables animated scrolling in the editor."),
        new("editor.codeLens", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.LanguageOverridable,
            Description: "Displays CodeLens references and actions inline."),
        new("editor.inlayHints.enabled", ConfigurationValueType.String, JsonValue("on"), ConfigurationScopeKind.LanguageOverridable,
            EnumValues: [JsonValue("on"), JsonValue("off"), JsonValue("offUnlessPressed"), JsonValue("onUnlessPressed")],
            Description: "Enables the inlay hints in the editor."),
        new("editor.hover.enabled", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.LanguageOverridable,
            Description: "Shows information when you hover over a symbol."),
        new("editor.hover.delay", ConfigurationValueType.Integer, JsonValue(300), ConfigurationScopeKind.LanguageOverridable,
            Minimum: 0, Maximum: 2000,
            Description: "Delay in milliseconds before hover information appears."),

        // ---- Text Editor: Files (editor.files) ----
        new("files.autoSave", ConfigurationValueType.String, JsonValue("off"), ConfigurationScopeKind.Resource,
            EnumValues: [JsonValue("off"), JsonValue("afterDelay"), JsonValue("onFocusChange"), JsonValue("onWindowChange")],
            Description: "Controls when editors with unsaved changes are saved automatically."),
        new("files.autoSaveDelay", ConfigurationValueType.Integer, JsonValue(1000), ConfigurationScopeKind.Resource,
            Minimum: 100, Maximum: 60000,
            Description: "Delay in milliseconds before automatically saving editors with unsaved changes."),
        new("files.eol", ConfigurationValueType.String, JsonValue("auto"), ConfigurationScopeKind.LanguageOverridable,
            EnumValues: [JsonValue("\n"), JsonValue("\r\n"), JsonValue("auto")],
            Description: "Default line ending: auto, LF, or CRLF."),
        new("files.trimTrailingWhitespace", ConfigurationValueType.Boolean, JsonValue(false), ConfigurationScopeKind.LanguageOverridable,
            Description: "Removes trailing whitespace from each line when saving a file."),
        new("files.insertFinalNewline", ConfigurationValueType.Boolean, JsonValue(false), ConfigurationScopeKind.LanguageOverridable,
            Description: "Ensures that a file ends with a newline when saving."),
        new("files.encoding", ConfigurationValueType.String, JsonValue("utf8"), ConfigurationScopeKind.LanguageOverridable,
            EnumValues: [JsonValue("utf8"), JsonValue("utf8bom"), JsonValue("utf16le"), JsonValue("utf16be")],
            Description: "Default character encoding for reading and writing files."),
        new("files.exclude", ConfigurationValueType.Object, JsonRaw("{}"), ConfigurationScopeKind.Resource,
            ObjectMergeMode: ConfigurationObjectMergeMode.MergeAllFields),
        new("files.associations", ConfigurationValueType.Object, JsonRaw("{}"), ConfigurationScopeKind.Resource,
            ObjectMergeMode: ConfigurationObjectMergeMode.MergeAllFields),

        // ---- Workbench (workbench) ----
        new("workbench.colorTheme", ConfigurationValueType.String, JsonValue("Default Dark Modern"), ConfigurationScopeKind.Window,
            EnumValues:
            [
                JsonValue("Default Dark Modern"),
                JsonValue("Default Dark+"),
                JsonValue("One Dark Pro"),
                JsonValue("GitHub Dark Default"),
                JsonValue("Tokyo Night"),
                JsonValue("Catppuccin Mocha"),
                JsonValue("Monokai Pro"),
                JsonValue("Default Light Modern"),
                JsonValue("Default High Contrast"),
            ],
            Description: "Color theme used by the workbench."),
        new("zenMode.centerLayout", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.Window,
            Description: "Centers the editor when entering Zen Mode."),
        new("zenMode.hideStatusBar", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.Window,
            Description: "Hides the status bar when entering Zen Mode."),
        new("workbench.layoutDensity", ConfigurationValueType.String, JsonValue("compact"), ConfigurationScopeKind.Application,
            EnumValues: [JsonValue("compact"), JsonValue("default"), JsonValue("comfortable")],
            Description: "Controls workbench spacing and layout density: compact, default, or comfortable."),
        new("workbench.startupEditor", ConfigurationValueType.String, JsonValue("welcomePage"), ConfigurationScopeKind.Application,
            EnumValues: [JsonValue("welcomePage"), JsonValue("none"), JsonValue("readme")],
            Description: "Default page to show at startup if the last session is not restored."),
        new("workbench.statusBar.visible", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.Window,
            Description: "Shows the status bar at the bottom of the workbench."),
        new("workbench.secondarySideBar.defaultVisibility", ConfigurationValueType.String, JsonValue("hidden"), ConfigurationScopeKind.Window,
            EnumValues: [JsonValue("hidden"), JsonValue("visible")],
            Description: "Controls the default initial visibility of the secondary side bar."),
        new("workbench.settings.editor", ConfigurationValueType.String, JsonValue("ui"), ConfigurationScopeKind.Window,
            EnumValues: [JsonValue("ui"), JsonValue("json")],
            Description: "Chooses whether Settings opens as a graphical editor or a JSON file."),
        new("workbench.settings.openMode", ConfigurationValueType.String, JsonValue("modal"), ConfigurationScopeKind.Application,
            EnumValues: [JsonValue("modal"), JsonValue("tab")],
            Description: "Chooses whether Settings opens in a floating window or an editor tab."),
        new("workbench.editor.showTabs", ConfigurationValueType.String, JsonValue("multiple"), ConfigurationScopeKind.Window,
            EnumValues: [JsonValue("multiple"), JsonValue("single"), JsonValue("none")],
            Description: "Controls the editor tab bar: multiple tabs, a single tab, or none."),
        new("workbench.editor.enablePreview", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.Window,
            Description: "Opens files clicked in Explorer as italicized preview tabs. Double-clicking, editing, or pinning keeps the tab open."),
        new("workbench.imagePreview.defaultFitToWindow", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.Application,
            Description: "Opens image previews scaled to fit the editor viewport by default and remembers your last zoom mode preference."),
        new("breadcrumbs.enabled", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.Window,
            Description: "Shows breadcrumbs above the editor."),

        // ---- Window (window) ----
        new("window.menuBarVisibility", ConfigurationValueType.String, JsonValue("classic"), ConfigurationScopeKind.Window,
            EnumValues: [JsonValue("classic"), JsonValue("compact"), JsonValue("hidden")],
            Description: "Controls how the top menu bar is shown (classic = inline menus, compact = a single collapsed menu button, hidden = not shown)."),
        new("window.restoreWindows", ConfigurationValueType.String, JsonValue("all"), ConfigurationScopeKind.Application,
            EnumValues: [JsonValue("preserve"), JsonValue("all"), JsonValue("folders"), JsonValue("one"), JsonValue("none")],
            Description: "Controls which windows reopen after restarting."),
        new("window.zoomLevel", ConfigurationValueType.Number, JsonValue(0), ConfigurationScopeKind.Window,
            Minimum: -3, Maximum: 3,
            Description: "Window zoom level, from -3 to 3."),

        // ---- Features: Terminal, Debug, Search, Git, Problems (features) ----
        new("terminal.integrated.fontSize", ConfigurationValueType.Integer, JsonValue(13), ConfigurationScopeKind.Resource,
            Minimum: 8, Maximum: 36,
            Description: "Integrated terminal font size in pixels."),
        new("terminal.integrated.fontFamily", ConfigurationValueType.String, JsonValue(""), ConfigurationScopeKind.Resource,
            Description: "Integrated terminal font families, separated by commas. Leave empty to use the default monospace code font."),
        new("terminal.integrated.cursorStyle", ConfigurationValueType.String, JsonValue("block"), ConfigurationScopeKind.Resource,
            EnumValues: [JsonValue("block"), JsonValue("line"), JsonValue("underline")],
            Description: "Controls the shape of the integrated terminal cursor."),
        new("terminal.integrated.cursorBlinking", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.Resource,
            Description: "Controls whether the integrated terminal cursor blinks."),
        new("terminal.integrated.scrollback", ConfigurationValueType.Integer, JsonValue(1000), ConfigurationScopeKind.Resource,
            Minimum: 100, Maximum: 50000,
            Description: "Maximum number of lines kept in the terminal scrollback buffer."),
        new("terminal.integrated.shellArgs", ConfigurationValueType.Array, JsonRaw("[]"), ConfigurationScopeKind.Resource, RequiresTrust: true),
        new("terminal.integrated.defaultProfile.windows", ConfigurationValueType.String, JsonValue(""), ConfigurationScopeKind.Window,
            Description: "The default terminal profile used on Windows (e.g., PowerShell, Windows PowerShell, Command Prompt, or a full executable path)."),
        new("terminal.integrated.defaultProfile.osx", ConfigurationValueType.String, JsonValue(""), ConfigurationScopeKind.Window,
            Description: "The default terminal profile used on macOS (e.g., zsh, bash, pwsh, or a full executable path)."),
        new("terminal.integrated.defaultProfile.linux", ConfigurationValueType.String, JsonValue(""), ConfigurationScopeKind.Window,
            Description: "The default terminal profile used on Linux (e.g., bash, zsh, fish, or a full executable path)."),
        new("terminal.integrated.profiles.windows", ConfigurationValueType.Object, JsonRaw("{}"), ConfigurationScopeKind.Window, RequiresTrust: true,
            Description: "Custom terminal profiles available on Windows."),
        new("terminal.integrated.profiles.osx", ConfigurationValueType.Object, JsonRaw("{}"), ConfigurationScopeKind.Window, RequiresTrust: true,
            Description: "Custom terminal profiles available on macOS."),
        new("terminal.integrated.profiles.linux", ConfigurationValueType.Object, JsonRaw("{}"), ConfigurationScopeKind.Window, RequiresTrust: true,
            Description: "Custom terminal profiles available on Linux."),
        new("debug.saveBeforeStart", ConfigurationValueType.String, JsonValue("allEditorsInActiveGroup"), ConfigurationScopeKind.Window,
            EnumValues: [JsonValue("allEditorsInActiveGroup"), JsonValue("nonUntitledEditorsInActiveGroup"), JsonValue("none")],
            Description: "Controls which editors are saved before a debug session starts."),
        new("debug.inlineValues", ConfigurationValueType.String, JsonValue("auto"), ConfigurationScopeKind.Window,
            EnumValues: [JsonValue("auto"), JsonValue("on"), JsonValue("off")],
            Description: "Displays variable values inline while debugging."),
        new("search.followSymlinks", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.Resource,
            Description: "Follows symbolic links when searching the workspace."),
        new("search.useIgnoreFiles", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.Resource,
            Description: "Honors .gitignore and .ignore when searching for files."),
        new("search.smartCase", ConfigurationValueType.Boolean, JsonValue(false), ConfigurationScopeKind.Resource,
            Description: "Searches case-insensitively unless the query contains uppercase letters."),
        new("git.enabled", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.Resource,
            Description: "Enables the built-in Git integration."),
        new("git.autofetch", ConfigurationValueType.Boolean, JsonValue(false), ConfigurationScopeKind.Resource,
            Description: "Periodically fetches changes from the current Git repository's remote."),
        new("git.inlineBlame.enabled", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.Resource,
            Description: "Shows inline Git blame annotations at the end of the active editor line."),
        new("git.repositoryScanMaxDepth", ConfigurationValueType.Integer, JsonValue(1), ConfigurationScopeKind.Resource,
            Minimum: -1, Maximum: 20,
            Description: "Controls how many levels of subdirectories are scanned for Git repositories when opening a workspace (0 disables sub-folder scanning; -1 scans deeply)."),
        new("problems.autoReveal", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.Window,
            Description: "Automatically reveals the current file's problems when the file is opened."),
        new("task.allowAutomaticTasks", ConfigurationValueType.String, JsonValue("off"), ConfigurationScopeKind.Window, RequiresTrust: true,
            EnumValues: [JsonValue("auto"), JsonValue("on"), JsonValue("off")]),

        // ---- Application (application) ----
        new("update.mode", ConfigurationValueType.String, JsonValue("default"), ConfigurationScopeKind.Application,
            EnumValues: [JsonValue("default"), JsonValue("start"), JsonValue("manual"), JsonValue("none")],
            Description: "Controls updates: default checks and downloads in the background, start checks only at launch, manual checks on request, and none disables updates."),
        new("update.channel", ConfigurationValueType.String, JsonValue("stable"), ConfigurationScopeKind.Application,
            EnumValues: [JsonValue("stable"), JsonValue("prerelease")],
            Description: "Update channel: stable releases or prerelease builds."),
        new("update.showReleaseNotes", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.Application,
            Description: "Offers to show release notes after installing an update."),
        new("update.feedUrl", ConfigurationValueType.String, JsonValue(""), ConfigurationScopeKind.Application,
            Description: "Optional feed URL (GitHub Releases API or update-manifest.json). Leave empty to use official GitHub Releases."),
        new("telemetry.telemetryLevel", ConfigurationValueType.String, JsonValue("off"), ConfigurationScopeKind.Application,
            EnumValues: [JsonValue("off"), JsonValue("error"), JsonValue("crash"), JsonValue("all")],
            Description: "Controls the level of telemetry sent to the application maintainers."),

        // ---- Security (security) ----
        new("security.workspace.trust.enabled", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.Application, RequiresRestart: true,
            Description: "Enables Workspace Trust. When disabled, all workspaces are trusted by default."),
        new("security.workspace.trust.startupPrompt", ConfigurationValueType.String, JsonValue("once"), ConfigurationScopeKind.Application,
            EnumValues: [JsonValue("always"), JsonValue("once"), JsonValue("never")],
            Description: "Controls when the Workspace Trust prompt appears for new workspaces."),

        // ---- Extensions & AwA.Code Runtime (extensions) ----
        new("extensions.autoUpdate", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.Application,
            Description: "Controls whether extensions are updated automatically."),
        new("extensions.autoCheckUpdates", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.Application,
            Description: "Automatically checks installed extensions for updates."),
        new("extensions.native.enabled", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.Application,
            Description: "Runs extensions that ship a native (C# NativeAOT) entry point in their own native host. When disabled, dual-entry extensions use the Node host."),
        new("extensions.preferredHost", ConfigurationValueType.Object, JsonRaw("{}"), ConfigurationScopeKind.Application,
            Description: "Per-extension host override, for example { \"publisher.name\": \"node\" }. Values: \"native\" or \"node\"."),
        new("awacode.extensions.openVsxUrl", ConfigurationValueType.String, JsonValue("https://open-vsx.org"), ConfigurationScopeKind.Application,
            Description: "Base URL of the Open VSX registry. Only applies in User settings."),
        new("awacode.extensions.officialFeedUrl", ConfigurationValueType.String, JsonValue(""), ConfigurationScopeKind.Application,
            Description: "Optional official extensions catalog URL (GitHub Releases API or catalog.json). Leave empty to use AwAUI/AwA.Extensions GitHub Releases. Only applies in User settings."),
        new("awacode.motion.level", ConfigurationValueType.String, JsonValue("full"), ConfigurationScopeKind.Application,
            EnumValues: [JsonValue("full"), JsonValue("reduced"), JsonValue("off")],
            Description: "Controls the amount of interface animation: full, reduced, or off."),

        // ---- Protected HTTP Infrastructure ----
        new("http.proxySupport", ConfigurationValueType.String, JsonValue("off"), ConfigurationScopeKind.Application),
        new("http.systemCertificates", ConfigurationValueType.Boolean, JsonValue(false), ConfigurationScopeKind.Application),
        new("http.systemCertificatesNode", ConfigurationValueType.Boolean, JsonValue(false), ConfigurationScopeKind.Application),
        new("http.fetchAdditionalSupport", ConfigurationValueType.Boolean, JsonValue(false), ConfigurationScopeKind.Application),
        new("http.webSocketAdditionalSupport", ConfigurationValueType.Boolean, JsonValue(false), ConfigurationScopeKind.Application),
    ];

    internal static JsonElement JsonValue(bool value) => AotJson.Element(value);
    internal static JsonElement JsonValue(int value) => AotJson.Element(value);
    internal static JsonElement JsonValue(long value) => AotJson.Element(value);
    internal static JsonElement JsonValue(double value) => AotJson.Element(value);
    internal static JsonElement JsonValue(string? value) => AotJson.Element(value);
    internal static JsonElement JsonValue(IReadOnlyList<string> values) => AotJson.Element(values);

    internal static JsonElement JsonRaw(string rawJson)
    {
        using var doc = JsonDocument.Parse(rawJson);
        return doc.RootElement.Clone();
    }
}

/// <summary>
/// Thread-safe registry of built-in and dynamically registered extension setting definitions
/// and default language overrides. Supports owner/generation replacement and idempotent disposal.
/// </summary>
public sealed class ConfigurationSchemaRegistry
{
    private static readonly ConfigurationSchemaSnapshot EmptySnapshot =
        new(0, FrozenDictionary<string, SettingDefinition>.Empty, []);

    private readonly Lock gate = new();
    private Dictionary<string, OwnerRegistration>? registrations;
    private bool hasBuiltInRegistration;
    private ConfigurationSchemaSnapshot cachedSnapshot;
    private long version;

    public ConfigurationSchemaRegistry(bool includeBuiltIns = true)
    {
        if (includeBuiltIns)
        {
            hasBuiltInRegistration = true;
            version = 1;
            cachedSnapshot = BuiltInConfigurationDefinitions.DefaultSchemaSnapshot;
        }
        else
        {
            cachedSnapshot = EmptySnapshot;
        }
    }

    public long Version { get { lock (gate) return version; } }

    public event Action? Changed;

    public IDisposable RegisterOwner(
        string ownerId,
        long ownerGeneration,
        IReadOnlyList<SettingDefinition> definitions,
        IReadOnlyList<ConfigurationDefaultOverride>? defaultOverrides = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);
        ArgumentNullException.ThrowIfNull(definitions);

        var handle = RegisterOwnerInternal(ownerId, ownerGeneration, definitions, defaultOverrides ?? []);
        Changed?.Invoke();
        return handle;
    }

    public bool UnregisterOwner(string ownerId, long? expectedGeneration = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);
        bool removed;
        lock (gate)
        {
            EnsureRegistrationsMaterializedLocked();
            if (!registrations!.TryGetValue(ownerId, out var existing))
                return false;
            if (expectedGeneration.HasValue && existing.Generation != expectedGeneration.Value)
                return false;
            registrations.Remove(ownerId);
            RebuildCompiledLocked();
            removed = true;
        }

        if (removed)
            Changed?.Invoke();
        return removed;
    }

    public SettingDefinition? FindDefinition(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return null;
        return Volatile.Read(ref cachedSnapshot).FindDefinition(key);
    }

    public ConfigurationSchemaSnapshot CaptureSnapshot() => Volatile.Read(ref cachedSnapshot);

    private void EnsureRegistrationsMaterializedLocked()
    {
        if (registrations is not null)
            return;

        registrations = [with(capacity: hasBuiltInRegistration ? 4 : 2, comparer: StringComparer.Ordinal)];
        if (hasBuiltInRegistration)
        {
            registrations["builtin"] = new OwnerRegistration(
                "builtin",
                0,
                BuiltInConfigurationDefinitions.AllArray,
                []);
        }
    }

    private IDisposable RegisterOwnerInternal(
        string ownerId,
        long ownerGeneration,
        IReadOnlyList<SettingDefinition> definitions,
        IReadOnlyList<ConfigurationDefaultOverride> defaultOverrides)
    {
        List<SettingDefinition> normalizedDefList = [with(capacity: definitions.Count)];
        for (int i = 0; i < definitions.Count; i++)
        {
            var d = definitions[i];
            if (ConfigurationKeyRules.IsValidSettingKey(d.Key))
            {
                normalizedDefList.Add(
                    string.Equals(d.OwnerId, ownerId, StringComparison.Ordinal) && d.OwnerGeneration == ownerGeneration
                        ? d
                        : d with { OwnerId = ownerId, OwnerGeneration = ownerGeneration });
            }
        }
        var normalizedDefs = normalizedDefList.Count > 0 ? normalizedDefList.ToArray() : [];

        ConfigurationDefaultOverride[] normalizedDefaults;
        if (defaultOverrides.Count == 0)
        {
            normalizedDefaults = [];
        }
        else
        {
            normalizedDefaults = new ConfigurationDefaultOverride[defaultOverrides.Count];
            for (int i = 0; i < defaultOverrides.Count; i++)
            {
                var d = defaultOverrides[i];
                normalizedDefaults[i] =
                    string.Equals(d.OwnerId, ownerId, StringComparison.Ordinal) && d.OwnerGeneration == ownerGeneration
                        ? d
                        : d with { OwnerId = ownerId, OwnerGeneration = ownerGeneration };
            }
        }

        lock (gate)
        {
            EnsureRegistrationsMaterializedLocked();
            registrations![ownerId] = new OwnerRegistration(ownerId, ownerGeneration, normalizedDefs, normalizedDefaults);
            RebuildCompiledLocked();
        }

        return new RegistrationHandle(this, ownerId, ownerGeneration);
    }

    private void RebuildCompiledLocked()
    {
        var regs = registrations!;
        int estimatedDefs = 0;
        int estimatedDefaults = 0;
        foreach (var reg in regs.Values)
        {
            estimatedDefs += reg.Definitions.Length;
            estimatedDefaults += reg.DefaultOverrides.Length;
        }

        Dictionary<string, SettingDefinition> map = [with(capacity: estimatedDefs, comparer: StringComparer.Ordinal)];
        List<ConfigurationDefaultOverride> defaults = estimatedDefaults > 0 ? [with(capacity: estimatedDefaults)] : [];

        // Built-in definitions always serve as base; later owners fill non-conflicting keys
        // (protected built-in keys like http.* cannot be overwritten by third-party schemas).
        if (regs.TryGetValue("builtin", out var builtin))
        {
            for (int i = 0; i < builtin.Definitions.Length; i++)
            {
                var def = builtin.Definitions[i];
                map[def.Key] = def;
            }
            if (builtin.DefaultOverrides.Length > 0)
                defaults.AddRange(builtin.DefaultOverrides);
        }

        if (regs.Count > (builtin is not null ? 1 : 0))
        {
            List<OwnerRegistration> others = [with(capacity: regs.Count)];
            foreach (var reg in regs.Values)
            {
                if (!string.Equals(reg.OwnerId, "builtin", StringComparison.Ordinal))
                    others.Add(reg);
            }
            others.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.OwnerId, b.OwnerId));

            for (int i = 0; i < others.Count; i++)
            {
                var reg = others[i];
                for (int j = 0; j < reg.Definitions.Length; j++)
                {
                    var def = reg.Definitions[j];
                    if (ConfigurationKeyRules.IsProtectedSettingKey(def.Key))
                        continue;
                    map.TryAdd(def.Key, def);
                }

                if (reg.DefaultOverrides.Length > 0)
                    defaults.AddRange(reg.DefaultOverrides);
            }
        }

        version++;
        var frozenMap = map.Count > 0
            ? map.ToFrozenDictionary(StringComparer.Ordinal)
            : FrozenDictionary<string, SettingDefinition>.Empty;
        var defaultArray = defaults.Count > 0 ? defaults.ToArray() : [];
        Volatile.Write(ref cachedSnapshot, new ConfigurationSchemaSnapshot(version, frozenMap, defaultArray));
    }

    private sealed record OwnerRegistration(
        string OwnerId,
        long Generation,
        SettingDefinition[] Definitions,
        ConfigurationDefaultOverride[] DefaultOverrides);

    private sealed class RegistrationHandle(ConfigurationSchemaRegistry registry, string ownerId, long generation) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
                registry.UnregisterOwner(ownerId, generation);
        }
    }
}

public sealed record ConfigurationSchemaSnapshot(
    long Version,
    IReadOnlyDictionary<string, SettingDefinition> Definitions,
    IReadOnlyList<ConfigurationDefaultOverride> DefaultOverrides)
{
    public SettingDefinition? FindDefinition(string key) =>
        Definitions.TryGetValue(key, out var def) ? def : null;
}

internal static class ConfigurationKeyRules
{
    private static readonly string[] ProtectedPrefixes = ["http"];

    public static bool IsForbiddenPathSegment(ReadOnlySpan<char> segment) =>
        segment.Equals("__proto__", StringComparison.Ordinal) ||
        segment.Equals("constructor", StringComparison.Ordinal) ||
        segment.Equals("prototype", StringComparison.Ordinal);

    public static bool IsProtectedSettingKey(string key)
    {
        foreach (var prefix in ProtectedPrefixes)
        {
            if (string.Equals(key, prefix, StringComparison.Ordinal) ||
                (key.Length > prefix.Length && key[prefix.Length] == '.' && key.StartsWith(prefix, StringComparison.Ordinal)))
            {
                return true;
            }
        }
        return false;
    }

    public static bool IsValidSettingKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return false;
        if (key.StartsWith('[') && key.EndsWith(']'))
            return false;

        var span = key.AsSpan();
        int start = 0;
        for (int i = 0; i <= span.Length; i++)
        {
            if (i == span.Length || span[i] == '.')
            {
                var segment = span.Slice(start, i - start);
                if (segment.Length == 0 || IsForbiddenPathSegment(segment))
                    return false;
                start = i + 1;
            }
        }
        return true;
    }

    /// <summary>
    /// Parses single-language (<c>[csharp]</c>) and multi-language (<c>[csharp][typescript]</c>) override block keys.
    /// </summary>
    public static bool TryParseLanguageOverrideBlockKey(string key, out IReadOnlyList<string> languageIds)
    {
        languageIds = [];
        if (string.IsNullOrEmpty(key) || key[0] != '[' || key[^1] != ']')
            return false;

        var list = new List<string>();
        int i = 0;
        while (i < key.Length)
        {
            if (key[i] != '[')
                return false;
            int close = key.IndexOf(']', i + 1);
            if (close <= i + 1)
                return false;

            var lang = key.AsSpan(i + 1, close - i - 1).Trim();
            if (lang.Length == 0 || lang.IndexOf('[') >= 0)
                return false;

            var normalized = lang.ToString().ToLowerInvariant();
            if (!list.Contains(normalized, StringComparer.Ordinal))
                list.Add(normalized);

            i = close + 1;
        }

        if (list.Count == 0)
            return false;

        languageIds = list;
        return true;
    }

    public static string NormalizeLanguageId(string languageId) =>
        languageId.Trim().ToLowerInvariant();

    public static bool MatchesSectionOrKey(string section, string key)
    {
        if (string.IsNullOrEmpty(section))
            return true;
        if (string.Equals(section, key, StringComparison.Ordinal))
            return true;
        if (key.Length > section.Length && key[section.Length] == '.' && key.StartsWith(section, StringComparison.Ordinal))
            return true;
        if (section.Length > key.Length && section[key.Length] == '.' && section.StartsWith(key, StringComparison.Ordinal))
            return true;
        return false;
    }
}

internal static class JsonElementEquality
{
    public static bool AreEqual(JsonElement? a, JsonElement? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null) return false;
        return AreEqual(a.Value, b.Value);
    }

    public static bool AreEqual(JsonElement a, JsonElement b)
    {
        if (a.ValueKind != b.ValueKind)
            return false;

        return a.ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.True or JsonValueKind.False => true,
            JsonValueKind.String => string.Equals(a.GetString(), b.GetString(), StringComparison.Ordinal),
            JsonValueKind.Number => NumbersEqual(a, b),
            JsonValueKind.Array => ArraysEqual(a, b),
            JsonValueKind.Object => ObjectsEqual(a, b),
            _ => false,
        };
    }

    private static bool NumbersEqual(JsonElement a, JsonElement b)
    {
        if (a.TryGetDecimal(out var da) && b.TryGetDecimal(out var db))
            return da == db;
        if (a.TryGetDouble(out var fa) && b.TryGetDouble(out var fb))
            return fa.Equals(fb);
        return string.Equals(a.GetRawText(), b.GetRawText(), StringComparison.Ordinal);
    }

    private static bool ArraysEqual(JsonElement a, JsonElement b)
    {
        int len = a.GetArrayLength();
        if (len != b.GetArrayLength())
            return false;
        for (int i = 0; i < len; i++)
        {
            if (!AreEqual(a[i], b[i]))
                return false;
        }
        return true;
    }

    private static bool ObjectsEqual(JsonElement a, JsonElement b)
    {
        Dictionary<string, JsonElement>? mapA = null;
        foreach (var prop in a.EnumerateObject())
        {
            mapA ??= [with(capacity: 4, comparer: StringComparer.Ordinal)];
            mapA[prop.Name] = prop.Value;
        }

        if (mapA is null)
        {
            foreach (var _ in b.EnumerateObject())
                return false;
            return true;
        }

        int countB = 0;
        foreach (var prop in b.EnumerateObject())
        {
            countB++;
            if (!mapA.TryGetValue(prop.Name, out var valA) || !AreEqual(valA, prop.Value))
                return false;
        }

        return countB == mapA.Count;
    }
}

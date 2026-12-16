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

    private static ConfigurationValueType MapSingleType(string? typeName) =>
        typeName?.Trim().ToLowerInvariant() switch
        {
            "null" => ConfigurationValueType.Null,
            "boolean" => ConfigurationValueType.Boolean,
            "integer" => ConfigurationValueType.Integer,
            "number" => ConfigurationValueType.Number,
            "string" => ConfigurationValueType.String,
            "array" => ConfigurationValueType.Array,
            "object" => ConfigurationValueType.Object,
            _ => ConfigurationValueType.Any,
        };

    private static ConfigurationScopeKind ParseScope(JsonElement schema)
    {
        if (!schema.TryGetProperty("scope", out var scopeProp) || scopeProp.ValueKind != JsonValueKind.String)
            return ConfigurationScopeKind.Window;

        return scopeProp.GetString()?.Trim().ToLowerInvariant() switch
        {
            "application" => ConfigurationScopeKind.Application,
            "machine" => ConfigurationScopeKind.Machine,
            "application-machine" => ConfigurationScopeKind.ApplicationMachine,
            "window" => ConfigurationScopeKind.Window,
            "resource" => ConfigurationScopeKind.Resource,
            "language-overridable" => ConfigurationScopeKind.LanguageOverridable,
            "machine-overridable" => ConfigurationScopeKind.MachineOverridable,
            _ => ConfigurationScopeKind.Window,
        };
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
    public static IReadOnlyList<SettingDefinition> All { get; } = BuildBuiltInDefinitions();

    private static SettingDefinition[] BuildBuiltInDefinitions() =>
    [
        // ---- Text Editor: Cursor (editor.cursor) ----
        new("editor.cursorStyle", ConfigurationValueType.String, JsonValue("line"), ConfigurationScopeKind.LanguageOverridable,
            EnumValues: [JsonValue("line"), JsonValue("block"), JsonValue("underline"), JsonValue("line-thin"), JsonValue("block-outline"), JsonValue("underline-thin")],
            Description: "控制光标样式。"),
        new("editor.cursorBlinking", ConfigurationValueType.String, JsonValue("blink"), ConfigurationScopeKind.LanguageOverridable,
            EnumValues: [JsonValue("blink"), JsonValue("smooth"), JsonValue("phase"), JsonValue("expand"), JsonValue("solid")],
            Description: "控制光标动画样式。"),
        new("editor.cursorSmoothCaretAnimation", ConfigurationValueType.String, JsonValue("off"), ConfigurationScopeKind.LanguageOverridable,
            EnumValues: [JsonValue("off"), JsonValue("explicit"), JsonValue("on")],
            Description: "控制是否启用平滑插入符号动画。"),

        // ---- Text Editor: Find (editor.find) ----
        new("editor.find.seedSearchStringFromSelection", ConfigurationValueType.String, JsonValue("always"), ConfigurationScopeKind.LanguageOverridable,
            EnumValues: [JsonValue("never"), JsonValue("always"), JsonValue("selection")],
            Description: "控制是否从编辑器选定内容填充查找小组件中的搜索字符串。"),
        new("editor.find.autoFindInSelection", ConfigurationValueType.String, JsonValue("never"), ConfigurationScopeKind.LanguageOverridable,
            EnumValues: [JsonValue("never"), JsonValue("always"), JsonValue("multiline")],
            Description: "控制自动开启“在选定内容中查找”的条件。"),

        // ---- Text Editor: Font (editor.font) ----
        new("editor.fontSize", ConfigurationValueType.Number, JsonValue(14), ConfigurationScopeKind.LanguageOverridable,
            Minimum: 8, Maximum: 72,
            Description: "控制字体大小（像素）。"),
        new("editor.fontFamily", ConfigurationValueType.String, JsonValue(""), ConfigurationScopeKind.LanguageOverridable,
            Description: "控制字体系列。留空时使用系统默认等宽代码字体。"),
        new("editor.lineHeight", ConfigurationValueType.Number, JsonValue(0), ConfigurationScopeKind.LanguageOverridable,
            Minimum: 0, Maximum: 100,
            Description: "控制行高（像素）。使用 0 可根据字体大小自动计算行高。"),
        new("editor.fontLigatures", ConfigurationValueType.Boolean, JsonValue(false), ConfigurationScopeKind.LanguageOverridable,
            Description: "启用或禁用字体连字（'calt' 和 'liga' 字体特性）。"),
        new("editor.allowVariableFonts", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.LanguageOverridable,
            Description: "控制是否允许在编辑器中使用可变字体。"),
        new("editor.allowVariableFontsInAccessibilityMode", ConfigurationValueType.Boolean, JsonValue(false), ConfigurationScopeKind.LanguageOverridable,
            Description: "控制是否允许在辅助功能模式下在编辑器中使用可变字体。"),
        new("editor.allowVariableLineHeights", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.LanguageOverridable,
            Description: "控制是否允许在编辑器中使用可变行高。"),

        // ---- Text Editor: Formatting (editor.formatting) ----
        new("editor.formatOnSave", ConfigurationValueType.Boolean, JsonValue(false), ConfigurationScopeKind.LanguageOverridable,
            Description: "保存文件时自动格式化。格式化程序必须可用，且编辑器不能正在关闭。"),
        new("emmet.triggerExpansionOnTab", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.LanguageOverridable,
            Description: "启用后，在 HTML/JSX/TSX/XML/CSS 文件中按 Tab 键展开 Emmet 缩写。"),
        new("editor.formatOnPaste", ConfigurationValueType.Boolean, JsonValue(false), ConfigurationScopeKind.LanguageOverridable,
            Description: "控制编辑器是否自动格式化粘贴的内容。"),
        new("editor.tabSize", ConfigurationValueType.Integer, JsonValue(4), ConfigurationScopeKind.LanguageOverridable,
            Minimum: 1, Maximum: 16,
            Description: "一个制表符等于的空格数。"),
        new("editor.insertSpaces", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.LanguageOverridable,
            Description: "按 Tab 键时插入空格而非制表符。"),
        new("editor.detectIndentation", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.LanguageOverridable,
            Description: "控制是否在打开文件时根据文件内容自动检测制表符宽度与缩进类型。"),

        // ---- Text Editor: Diff Editor (editor.diffEditor) ----
        new("diffEditor.renderSideBySide", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.LanguageOverridable,
            Description: "控制差异编辑器以并排还是内联方式显示差异。"),
        new("diffEditor.ignoreTrimWhitespace", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.LanguageOverridable,
            Description: "启用后，差异编辑器将忽略前导空格或尾随空格中的更改。"),

        // ---- Text Editor: Minimap (editor.minimap) ----
        new("editor.minimap.enabled", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.LanguageOverridable,
            Description: "控制是否显示代码缩略图。"),
        new("editor.minimap.scale", ConfigurationValueType.Integer, JsonValue(1), ConfigurationScopeKind.LanguageOverridable,
            Minimum: 1, Maximum: 3,
            Description: "缩略图中绘制内容的比例：1、2 或 3。"),
        new("editor.minimap.showSlider", ConfigurationValueType.String, JsonValue("always"), ConfigurationScopeKind.LanguageOverridable,
            EnumValues: [JsonValue("always"), JsonValue("mouseover")],
            Description: "控制何时显示缩略图滑块。"),
        new("editor.minimap.maxColumn", ConfigurationValueType.Integer, JsonValue(120), ConfigurationScopeKind.LanguageOverridable,
            Minimum: 40, Maximum: 240,
            Description: "限制缩略图的宽度，控制其最多显示的列数。"),
        new("editor.minimap.renderCharacters", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.LanguageOverridable,
            Description: "呈现某行上的实际字符，而不是色块。"),

        // ---- Text Editor: Suggestions (editor.suggest) ----
        new("editor.quickSuggestions", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.LanguageOverridable,
            Description: "控制在键入时是否自动显示建议。"),
        new("editor.suggestOnTriggerCharacters", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.LanguageOverridable,
            Description: "控制在键入触发字符后是否自动显示建议。"),
        new("editor.acceptSuggestionOnEnter", ConfigurationValueType.String, JsonValue("on"), ConfigurationScopeKind.LanguageOverridable,
            EnumValues: [JsonValue("on"), JsonValue("smart"), JsonValue("off")],
            Description: "控制除了 Tab 以外，是否还可以通过 Enter 键接受建议。"),

        // ---- Text Editor: View & Accessibility (editor) ----
        new("editor.accessibilityPageSize", ConfigurationValueType.Integer, JsonValue(500), ConfigurationScopeKind.LanguageOverridable,
            Minimum: 1, Maximum: 10000,
            Description: "控制编辑器中可由屏幕阅读器一次读出的行数。我们检测到屏幕阅读器时，会自动将默认值设置为 500。警告: 如果行数大于默认值，可能会影响性能。"),
        new("editor.accessibilitySupport", ConfigurationValueType.String, JsonValue("auto"), ConfigurationScopeKind.LanguageOverridable,
            EnumValues: [JsonValue("auto"), JsonValue("on"), JsonValue("off")],
            Description: "控制 UI 是否应在已针对屏幕阅读器进行优化的模式下运行。"),
        new("editor.lineNumbers", ConfigurationValueType.String, JsonValue("on"), ConfigurationScopeKind.LanguageOverridable,
            EnumValues: [JsonValue("on"), JsonValue("off"), JsonValue("relative"), JsonValue("interval")],
            Description: "控制行号的显示。"),
        new("editor.wordWrap", ConfigurationValueType.String, JsonValue("off"), ConfigurationScopeKind.LanguageOverridable,
            EnumValues: [JsonValue("off"), JsonValue("on"), JsonValue("wordWrapColumn"), JsonValue("bounded")],
            Description: "控制折行的方式。"),
        new("editor.renderWhitespace", ConfigurationValueType.String, JsonValue("selection"), ConfigurationScopeKind.LanguageOverridable,
            EnumValues: [JsonValue("none"), JsonValue("boundary"), JsonValue("selection"), JsonValue("trailing"), JsonValue("all")],
            Description: "控制编辑器在空白字符上显示符号的方式。"),
        new("editor.stickyScroll.enabled", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.LanguageOverridable,
            Description: "在编辑器顶部显示嵌套的当前作用域。"),
        new("editor.stickyScroll.maxLineCount", ConfigurationValueType.Integer, JsonValue(5), ConfigurationScopeKind.LanguageOverridable,
            Minimum: 1, Maximum: 20,
            Description: "定义要显示的粘性行的最大数量。"),
        new("editor.bracketPairColorization.enabled", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.LanguageOverridable,
            Description: "控制是否启用括号对着色。"),
        new("editor.smoothScrolling", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.LanguageOverridable,
            Description: "控制编辑器是否使用动画滚动。"),
        new("editor.codeLens", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.LanguageOverridable,
            Description: "控制编辑器是否显示 CodeLens。"),
        new("editor.hover.enabled", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.LanguageOverridable,
            Description: "控制是否在鼠标悬停在符号上时显示悬停提示卡片。"),
        new("editor.hover.delay", ConfigurationValueType.Integer, JsonValue(300), ConfigurationScopeKind.LanguageOverridable,
            Minimum: 0, Maximum: 2000,
            Description: "控制显示悬停提示前的延迟时间（毫秒）。"),

        // ---- Text Editor: Files (editor.files) ----
        new("files.autoSave", ConfigurationValueType.String, JsonValue("off"), ConfigurationScopeKind.Resource,
            EnumValues: [JsonValue("off"), JsonValue("afterDelay"), JsonValue("onFocusChange"), JsonValue("onWindowChange")],
            Description: "控制已修改编辑器的自动保存方式。"),
        new("files.autoSaveDelay", ConfigurationValueType.Integer, JsonValue(1000), ConfigurationScopeKind.Resource,
            Minimum: 100, Maximum: 60000,
            Description: "控制延迟（毫秒），在该延迟后会自动保存包含未保存更改的编辑器。"),
        new("files.eol", ConfigurationValueType.String, JsonValue("auto"), ConfigurationScopeKind.LanguageOverridable,
            EnumValues: [JsonValue("\n"), JsonValue("\r\n"), JsonValue("auto")],
            Description: "默认行尾字符。"),
        new("files.trimTrailingWhitespace", ConfigurationValueType.Boolean, JsonValue(false), ConfigurationScopeKind.LanguageOverridable,
            Description: "启用后，将在保存文件时剪裁尾随空格。"),
        new("files.insertFinalNewline", ConfigurationValueType.Boolean, JsonValue(false), ConfigurationScopeKind.LanguageOverridable,
            Description: "启用后，保存文件时在文件末尾插入一个最终新行。"),
        new("files.encoding", ConfigurationValueType.String, JsonValue("utf8"), ConfigurationScopeKind.LanguageOverridable,
            EnumValues: [JsonValue("utf8"), JsonValue("utf8bom"), JsonValue("utf16le"), JsonValue("utf16be")],
            Description: "读取和写入文件时将使用的默认字符集编码。"),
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
            Description: "指定在工作台中使用的颜色主题。"),
        new("zenMode.centerLayout", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.Window,
            Description: "进入禅模式时是否自动启用居中编辑器布局。"),
        new("zenMode.hideStatusBar", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.Window,
            Description: "进入禅模式时是否自动隐藏底部状态栏。"),
        new("workbench.layoutDensity", ConfigurationValueType.String, JsonValue("compact"), ConfigurationScopeKind.Application,
            EnumValues: [JsonValue("compact"), JsonValue("default"), JsonValue("comfortable")],
            Description: "控制工作台控件间距与布局密度。"),
        new("workbench.startupEditor", ConfigurationValueType.String, JsonValue("welcomePage"), ConfigurationScopeKind.Application,
            EnumValues: [JsonValue("welcomePage"), JsonValue("none"), JsonValue("readme")],
            Description: "控制在启动时显示哪个编辑器（如果没有从上一个会话中恢复）。"),
        new("workbench.statusBar.visible", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.Window,
            Description: "控制工作台底部状态栏的可见性。"),
        new("workbench.secondarySideBar.defaultVisibility", ConfigurationValueType.String, JsonValue("hidden"), ConfigurationScopeKind.Window,
            EnumValues: [JsonValue("hidden"), JsonValue("visible")],
            Description: "控制工作台辅助侧栏的默认初始可见性。"),
        new("workbench.settings.editor", ConfigurationValueType.String, JsonValue("ui"), ConfigurationScopeKind.Window,
            EnumValues: [JsonValue("ui"), JsonValue("json")],
            Description: "确定默认使用哪个设置编辑器。"),
        new("workbench.settings.openMode", ConfigurationValueType.String, JsonValue("modal"), ConfigurationScopeKind.Application,
            EnumValues: [JsonValue("modal"), JsonValue("tab")],
            Description: "控制打开设置时默认使用悬浮模态窗口还是编辑器标签页。"),
        new("workbench.editor.showTabs", ConfigurationValueType.String, JsonValue("multiple"), ConfigurationScopeKind.Window,
            EnumValues: [JsonValue("multiple"), JsonValue("single"), JsonValue("none")],
            Description: "控制打开的编辑器标签页栏的显示方式（多标签 / 单标签 / 隐藏）。"),
        new("workbench.editor.enablePreview", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.Window,
            Description: "控制资源管理器单击文件时是否以斜体预览标签页打开（再次单击其他文件时复用预览标签页）。"),
        new("breadcrumbs.enabled", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.Window,
            Description: "启用或禁用编辑器顶部的导航痕迹。"),

        // ---- Window (window) ----
        new("window.menuBarVisibility", ConfigurationValueType.String, JsonValue("classic"), ConfigurationScopeKind.Window,
            EnumValues: [JsonValue("classic"), JsonValue("compact"), JsonValue("hidden")],
            Description: "控制顶部菜单栏的显示方式（classic = 经典内联菜单，compact = 单按钮折叠菜单，hidden = 隐藏）。"),
        new("window.restoreWindows", ConfigurationValueType.String, JsonValue("all"), ConfigurationScopeKind.Application,
            EnumValues: [JsonValue("preserve"), JsonValue("all"), JsonValue("folders"), JsonValue("one"), JsonValue("none")],
            Description: "控制重新启动后重新打开窗口的方式。"),
        new("window.zoomLevel", ConfigurationValueType.Number, JsonValue(0), ConfigurationScopeKind.Window,
            Minimum: -3, Maximum: 3,
            Description: "调整窗口的原始缩放级别。"),

        // ---- Features: Terminal, Debug, Search, Git, Problems (features) ----
        new("terminal.integrated.fontSize", ConfigurationValueType.Integer, JsonValue(13), ConfigurationScopeKind.Resource,
            Minimum: 8, Maximum: 36,
            Description: "控制集成终端的字体大小（像素）。"),
        new("terminal.integrated.fontFamily", ConfigurationValueType.String, JsonValue(""), ConfigurationScopeKind.Resource,
            Description: "控制集成终端的字体系列。留空时使用编辑器默认等宽字体。"),
        new("terminal.integrated.cursorStyle", ConfigurationValueType.String, JsonValue("block"), ConfigurationScopeKind.Resource,
            EnumValues: [JsonValue("block"), JsonValue("line"), JsonValue("underline")],
            Description: "控制集成终端的光标样式。"),
        new("terminal.integrated.cursorBlinking", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.Resource,
            Description: "控制集成终端光标是否闪烁。"),
        new("terminal.integrated.scrollback", ConfigurationValueType.Integer, JsonValue(1000), ConfigurationScopeKind.Resource,
            Minimum: 100, Maximum: 50000,
            Description: "控制集成终端在其缓冲区中保留的最大行数。"),
        new("terminal.integrated.shellArgs", ConfigurationValueType.Array, JsonRaw("[]"), ConfigurationScopeKind.Resource, RequiresTrust: true),
        new("debug.saveBeforeStart", ConfigurationValueType.String, JsonValue("allEditorsInActiveGroup"), ConfigurationScopeKind.Window,
            EnumValues: [JsonValue("allEditorsInActiveGroup"), JsonValue("nonUntitledEditorsInActiveGroup"), JsonValue("none")],
            Description: "控制在启动调试会话之前要保存哪些编辑器。"),
        new("debug.inlineValues", ConfigurationValueType.String, JsonValue("auto"), ConfigurationScopeKind.Window,
            EnumValues: [JsonValue("auto"), JsonValue("on"), JsonValue("off")],
            Description: "在调试期间在编辑器中内联显示变量值。"),
        new("search.followSymlinks", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.Resource,
            Description: "控制在搜索时是否跟踪符号链接。"),
        new("search.useIgnoreFiles", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.Resource,
            Description: "控制在搜索文件时是否使用 .gitignore 和 .ignore 文件。"),
        new("search.smartCase", ConfigurationValueType.Boolean, JsonValue(false), ConfigurationScopeKind.Resource,
            Description: "如果搜索模式全部为小写，则不区分大小写地搜索；否则区分大小写地搜索。"),
        new("git.enabled", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.Resource,
            Description: "是否启用 Git 集成。"),
        new("git.autofetch", ConfigurationValueType.Boolean, JsonValue(false), ConfigurationScopeKind.Resource,
            Description: "启用后，定期从当前 Git 仓库的远程仓库获取更改。"),
        new("problems.autoReveal", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.Window,
            Description: "控制打开文件时问题视图是否自动显示该文件的问题。"),
        new("task.allowAutomaticTasks", ConfigurationValueType.String, JsonValue("off"), ConfigurationScopeKind.Window, RequiresTrust: true,
            EnumValues: [JsonValue("auto"), JsonValue("on"), JsonValue("off")]),

        // ---- Application (application) ----
        new("update.mode", ConfigurationValueType.String, JsonValue("default"), ConfigurationScopeKind.Application,
            EnumValues: [JsonValue("default"), JsonValue("start"), JsonValue("manual"), JsonValue("none")],
            Description: "配置是否接收自动更新（default：自动检查并后台下载；start：仅启动时检查；manual：仅手动检查；none：禁用）。"),
        new("update.channel", ConfigurationValueType.String, JsonValue("stable"), ConfigurationScopeKind.Application,
            EnumValues: [JsonValue("stable"), JsonValue("prerelease")],
            Description: "选择更新发布通道（stable：正式版；prerelease：包含预览版）。"),
        new("update.showReleaseNotes", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.Application,
            Description: "更新到新版本后自动提示查看发行说明。"),
        new("update.feedUrl", ConfigurationValueType.String, JsonValue(""), ConfigurationScopeKind.Application,
            Description: "可选的自定义更新源 URL（GitHub Releases API 或 update-manifest.json 地址，仅支持 HTTPS 或本地环回地址）。"),
        new("telemetry.telemetryLevel", ConfigurationValueType.String, JsonValue("off"), ConfigurationScopeKind.Application,
            EnumValues: [JsonValue("off"), JsonValue("error"), JsonValue("crash"), JsonValue("all")],
            Description: "控制发送给应用程序维护者的遥测数据级别。"),

        // ---- Security (security) ----
        new("security.workspace.trust.enabled", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.Application, RequiresRestart: true,
            Description: "控制是否启用工作区信任。如果禁用，则默认信任所有工作区。"),
        new("security.workspace.trust.startupPrompt", ConfigurationValueType.String, JsonValue("once"), ConfigurationScopeKind.Application,
            EnumValues: [JsonValue("always"), JsonValue("once"), JsonValue("never")],
            Description: "控制打开新工作区时何时显示工作区信任启动提示。"),

        // ---- Extensions & AwA.Code Runtime (extensions) ----
        new("extensions.autoUpdate", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.Application,
            Description: "控制扩展的自动更新行为。"),
        new("extensions.autoCheckUpdates", ConfigurationValueType.Boolean, JsonValue(true), ConfigurationScopeKind.Application,
            Description: "启用后，自动检查扩展是否有更新。"),
        new("awacode.extensions.openVsxUrl", ConfigurationValueType.String, JsonValue("https://open-vsx.org"), ConfigurationScopeKind.Application,
            Description: "指定 Open VSX 扩展市场服务的基础 URL（仅用户级生效）。"),
        new("awacode.motion.level", ConfigurationValueType.String, JsonValue("full"), ConfigurationScopeKind.Application,
            EnumValues: [JsonValue("full"), JsonValue("reduced"), JsonValue("off")],
            Description: "控制界面过渡动效与弹簧动画的强度级别。"),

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
    private readonly Lock gate = new();
    private readonly Dictionary<string, OwnerRegistration> registrations = new(StringComparer.Ordinal);
    private Dictionary<string, SettingDefinition> compiledDefinitions = new(StringComparer.Ordinal);
    private List<ConfigurationDefaultOverride> compiledDefaultOverrides = [];
    private long version;

    public ConfigurationSchemaRegistry(bool includeBuiltIns = true)
    {
        if (includeBuiltIns)
            RegisterOwnerInternal("builtin", 0, BuiltInConfigurationDefinitions.All, []);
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
            if (!registrations.TryGetValue(ownerId, out var existing))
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
        lock (gate)
            return compiledDefinitions.TryGetValue(key, out var def) ? def : null;
    }

    public ConfigurationSchemaSnapshot CaptureSnapshot()
    {
        lock (gate)
        {
            return new ConfigurationSchemaSnapshot(
                version,
                new Dictionary<string, SettingDefinition>(compiledDefinitions, StringComparer.Ordinal),
                compiledDefaultOverrides.ToArray());
        }
    }

    private IDisposable RegisterOwnerInternal(
        string ownerId,
        long ownerGeneration,
        IReadOnlyList<SettingDefinition> definitions,
        IReadOnlyList<ConfigurationDefaultOverride> defaultOverrides)
    {
        var normalizedDefs = definitions
            .Where(static d => ConfigurationKeyRules.IsValidSettingKey(d.Key))
            .Select(d => d with { OwnerId = ownerId, OwnerGeneration = ownerGeneration })
            .ToArray();

        var normalizedDefaults = defaultOverrides
            .Select(d => d with { OwnerId = ownerId, OwnerGeneration = ownerGeneration })
            .ToArray();

        lock (gate)
        {
            registrations[ownerId] = new OwnerRegistration(ownerId, ownerGeneration, normalizedDefs, normalizedDefaults);
            RebuildCompiledLocked();
        }

        return new RegistrationHandle(this, ownerId, ownerGeneration);
    }

    private void RebuildCompiledLocked()
    {
        var map = new Dictionary<string, SettingDefinition>(StringComparer.Ordinal);
        var defaults = new List<ConfigurationDefaultOverride>();

        // Built-in definitions always serve as base; later owners fill non-conflicting keys
        // (protected built-in keys like http.* cannot be overwritten by third-party schemas).
        if (registrations.TryGetValue("builtin", out var builtin))
        {
            foreach (var def in builtin.Definitions)
                map[def.Key] = def;
            defaults.AddRange(builtin.DefaultOverrides);
        }

        foreach (var reg in registrations.Values.OrderBy(static r => r.OwnerId, StringComparer.Ordinal))
        {
            if (string.Equals(reg.OwnerId, "builtin", StringComparison.Ordinal))
                continue;

            foreach (var def in reg.Definitions)
            {
                if (ConfigurationKeyRules.IsProtectedSettingKey(def.Key))
                    continue;
                if (!map.ContainsKey(def.Key))
                    map[def.Key] = def;
            }

            defaults.AddRange(reg.DefaultOverrides);
        }

        compiledDefinitions = map;
        compiledDefaultOverrides = defaults;
        version++;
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

    public static bool IsForbiddenPathSegment(string segment) =>
        segment is "__proto__" or "constructor" or "prototype";

    public static bool IsProtectedSettingKey(string key)
    {
        foreach (var prefix in ProtectedPrefixes)
        {
            if (string.Equals(key, prefix, StringComparison.Ordinal) ||
                key.StartsWith(prefix + ".", StringComparison.Ordinal))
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
                if (segment.Length == 0 || IsForbiddenPathSegment(segment.ToString()))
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
        if (key.StartsWith(section + ".", StringComparison.Ordinal))
            return true;
        if (section.StartsWith(key + ".", StringComparison.Ordinal))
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
        var mapA = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var prop in a.EnumerateObject())
            mapA[prop.Name] = prop.Value;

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

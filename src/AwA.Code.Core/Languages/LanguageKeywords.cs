using System.Collections.Frozen;

namespace AwA.Code.Core.Languages;

/// <summary>
/// Offline keyword catalogs per canonical language ID for local code completion.
/// </summary>
public static class LanguageKeywords
{
    private static readonly string[] s_csharp =
    [
        "abstract", "as", "async", "await", "base", "bool", "break", "byte", "case", "catch", "char", "checked",
        "class", "closed", "const", "continue", "decimal", "default", "delegate", "do", "double", "else", "enum",
        "event", "explicit", "extension", "extern", "false", "file", "finally", "fixed", "float", "for", "foreach",
        "get", "global", "goto", "if", "implicit", "in", "init", "int", "interface", "internal", "is", "lock", "long",
        "nameof", "namespace", "new", "nint", "not", "nuint", "null", "object", "operator", "or", "out", "override",
        "params", "partial", "private", "protected", "public", "readonly", "record", "ref", "required", "return",
        "safe", "sbyte", "scoped", "sealed", "set", "short", "sizeof", "stackalloc", "static", "string", "struct",
        "switch", "this", "throw", "true", "try", "typeof", "uint", "ulong", "unchecked", "union", "unsafe", "ushort",
        "using", "var", "virtual", "void", "volatile", "when", "where", "while", "with", "yield",
    ];

    private static readonly string[] s_javascript =
    [
        "async", "await", "break", "case", "catch", "class", "const", "constructor", "continue", "debugger", "default",
        "delete", "do", "else", "export", "extends", "false", "finally", "for", "from", "function", "get", "if",
        "import", "in", "instanceof", "let", "new", "null", "of", "return", "set", "static", "super", "switch", "this",
        "throw", "true", "try", "typeof", "undefined", "var", "void", "while", "with", "yield",
    ];

    private static readonly string[] s_typescript =
    [
        .. s_javascript,
        "abstract", "any", "as", "asserts", "bigint", "boolean", "declare", "enum", "implements", "infer", "interface",
        "is", "keyof", "module", "namespace", "never", "number", "object", "override", "private", "protected", "public",
        "readonly", "satisfies", "string", "symbol", "type", "unique", "unknown",
    ];

    private static readonly string[] s_python =
    [
        "False", "None", "True", "and", "as", "assert", "async", "await", "break", "case", "class", "continue", "def",
        "del", "elif", "else", "except", "finally", "for", "from", "global", "if", "import", "in", "is", "lambda",
        "match", "nonlocal", "not", "or", "pass", "raise", "return", "self", "try", "while", "with", "yield",
        "bool", "dict", "enumerate", "float", "int", "isinstance", "len", "list", "print", "range", "set", "str", "tuple",
    ];

    private static readonly string[] s_json = ["true", "false", "null"];

    private static readonly string[] s_html =
    [
        "DOCTYPE", "a", "article", "aside", "body", "button", "canvas", "code", "div", "footer", "form", "h1", "h2",
        "h3", "head", "header", "html", "img", "input", "label", "li", "link", "main", "meta", "nav", "ol", "option",
        "p", "pre", "script", "section", "select", "span", "style", "table", "tbody", "td", "textarea", "th", "thead",
        "title", "tr", "ul",
    ];

    private static readonly string[] s_css =
    [
        "align-items", "background", "background-color", "border", "border-radius", "box-sizing", "color", "cursor",
        "display", "flex", "flex-direction", "font-family", "font-size", "font-weight", "gap", "grid", "height",
        "justify-content", "line-height", "margin", "max-width", "min-height", "opacity", "overflow", "padding",
        "position", "relative", "absolute", "solid", "transparent", "width", "z-index",
        "@media", "@keyframes", "@import", "@layer", "!important",
    ];

    private static readonly string[] s_markdown =
    [
        "```csharp", "```typescript", "```javascript", "```python", "```json", "```html", "```css", "```bash",
    ];

    private static readonly string[] s_c =
    [
        "auto", "break", "case", "char", "const", "continue", "default", "do", "double", "else", "enum", "extern",
        "float", "for", "goto", "if", "inline", "int", "long", "register", "restrict", "return", "short", "signed",
        "sizeof", "static", "struct", "switch", "typedef", "union", "unsigned", "void", "volatile", "while",
        "#include", "#define", "#ifdef", "#ifndef", "#endif", "NULL", "true", "false", "size_t",
    ];

    private static readonly string[] s_cpp =
    [
        .. s_c,
        "alignas", "alignof", "bool", "catch", "class", "concept", "constexpr", "consteval", "constinit", "co_await",
        "co_return", "co_yield", "decltype", "delete", "explicit", "export", "friend", "module", "mutable", "namespace",
        "new", "noexcept", "nullptr", "operator", "override", "private", "protected", "public", "requires", "static_cast",
        "template", "this", "throw", "try", "typename", "using", "virtual", "std",
    ];

    private static readonly string[] s_go =
    [
        "break", "case", "chan", "const", "continue", "default", "defer", "else", "fallthrough", "for", "func", "go",
        "goto", "if", "import", "interface", "map", "package", "range", "return", "select", "struct", "switch", "type",
        "var", "bool", "byte", "error", "float64", "int", "nil", "string", "true", "false", "append", "len", "make",
    ];

    private static readonly string[] s_rust =
    [
        "as", "async", "await", "break", "const", "continue", "crate", "dyn", "else", "enum", "extern", "false", "fn",
        "for", "if", "impl", "in", "let", "loop", "match", "mod", "move", "mut", "pub", "ref", "return", "self", "Self",
        "static", "struct", "super", "trait", "true", "type", "unsafe", "use", "where", "while", "Option", "Result",
        "String", "Vec", "Some", "None", "Ok", "Err",
    ];

    private static readonly string[] s_java =
    [
        "abstract", "assert", "boolean", "break", "byte", "case", "catch", "char", "class", "continue", "default", "do",
        "double", "else", "enum", "extends", "false", "final", "finally", "float", "for", "if", "implements", "import",
        "instanceof", "int", "interface", "long", "new", "null", "package", "private", "protected", "public", "record",
        "return", "sealed", "short", "static", "super", "switch", "synchronized", "this", "throw", "throws", "true",
        "try", "var", "void", "while",
    ];

    private static readonly string[] s_sql =
    [
        "SELECT", "FROM", "WHERE", "INSERT", "INTO", "VALUES", "UPDATE", "SET", "DELETE", "CREATE", "TABLE", "ALTER",
        "DROP", "JOIN", "INNER", "LEFT", "RIGHT", "ON", "GROUP", "BY", "ORDER", "ASC", "DESC", "HAVING", "LIMIT",
        "DISTINCT", "AS", "AND", "OR", "NOT", "NULL", "IS", "IN", "EXISTS", "CASE", "WHEN", "THEN", "ELSE", "END",
    ];

    private static readonly string[] s_shell =
    [
        "if", "then", "else", "elif", "fi", "for", "in", "do", "done", "while", "until", "case", "esac", "function",
        "return", "local", "export", "readonly", "set", "unset", "echo", "printf", "exit", "true", "false",
    ];

    private static readonly string[] s_yaml = ["true", "false", "null", "yes", "no"];
    private static readonly string[] s_dockerfile =
    [
        "FROM", "RUN", "CMD", "LABEL", "EXPOSE", "ENV", "ADD", "COPY", "ENTRYPOINT", "VOLUME", "USER", "WORKDIR", "ARG",
        "HEALTHCHECK", "SHELL",
    ];

    private static readonly FrozenDictionary<string, IReadOnlyList<string>> s_map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
    {
        ["csharp"] = s_csharp,
        ["typescript"] = s_typescript,
        ["typescriptreact"] = s_typescript,
        ["javascript"] = s_javascript,
        ["javascriptreact"] = s_javascript,
        ["python"] = s_python,
        ["json"] = s_json,
        ["jsonc"] = s_json,
        ["html"] = s_html,
        ["css"] = s_css,
        ["scss"] = s_css,
        ["markdown"] = s_markdown,
        ["c"] = s_c,
        ["cpp"] = s_cpp,
        ["go"] = s_go,
        ["rust"] = s_rust,
        ["java"] = s_java,
        ["sql"] = s_sql,
        ["shell"] = s_shell,
        ["yaml"] = s_yaml,
        ["dockerfile"] = s_dockerfile,
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<string> GetKeywords(string? languageId)
    {
        if (string.IsNullOrWhiteSpace(languageId)) return [];
        var normalized = LanguageRegistry.NormalizeLanguageId(languageId);
        return s_map.TryGetValue(normalized, out var keywords) ? keywords : [];
    }
}

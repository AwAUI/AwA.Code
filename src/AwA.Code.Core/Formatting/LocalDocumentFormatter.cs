using System.Buffers;
using System.Collections.Frozen;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Xml;
using AwA.Code.Core.Languages;

namespace AwA.Code.Core.Formatting;

/// <summary>Formatting options for <see cref="LocalDocumentFormatter"/>.</summary>
public readonly record struct LocalFormatOptions(
    int TabSize = 4,
    bool InsertSpaces = true,
    string Eol = "\n",
    bool TrimTrailingWhitespace = true,
    bool InsertFinalNewline = true);

/// <summary>Result of formatting a document with <see cref="LocalDocumentFormatter"/>.</summary>
public readonly record struct LocalFormatResult(
    string FormattedText,
    bool Changed,
    string FormatterName,
    string? ErrorMessage = null);

/// <summary>Closed hierarchy of local formatting strategies (C# 15 exhaustive dispatch).</summary>
internal closed record class LocalFormatStrategy;

internal sealed record class JsonFormatStrategy : LocalFormatStrategy;
internal sealed record class JsoncFormatStrategy : LocalFormatStrategy;
internal sealed record class XmlFormatStrategy : LocalFormatStrategy;
internal sealed record class BraceFormatStrategy(BraceLanguageProfile Profile) : LocalFormatStrategy;
internal sealed record class WhitespaceOnlyFormatStrategy : LocalFormatStrategy;

[Flags]
internal enum BraceLanguageFeatures
{
    None = 0,
    LineComments = 1 << 0,
    SingleQuotedStrings = 1 << 1,
    CharLiterals = 1 << 2,
    CSharpVerbatimStrings = 1 << 3,
    RawTripleQuoteStrings = 1 << 4,
    BacktickStringsWithEscape = 1 << 5,
    BacktickRawStringsNoEscape = 1 << 6,
    RustRawStringsAndLifetimes = 1 << 7,
    NestedBlockComments = 1 << 8,
    SwitchCaseLabels = 1 << 9,
    ColumnZeroPreprocessor = 1 << 10,
}

internal readonly record struct BraceLanguageProfile(string LanguageId, BraceLanguageFeatures Features);

/// <summary>
/// Built-in, offline, 100% Native AOT-safe document formatter supporting JSON, JSONC, XML/MSBuild/SVG/XAML,
/// brace-based languages, and indentation-preserving whitespace normalization for other text formats.
/// </summary>
public static class LocalDocumentFormatter
{
    private static readonly SearchValues<char> s_lineBreakChars = SearchValues.Create('\r', '\n');
    private static readonly SearchValues<char> s_horizontalWhitespace = SearchValues.Create(' ', '\t');

    private static readonly FrozenSet<string> s_jsoncFilenames = new[]
    {
        "settings.json",
        "launch.json",
        "tasks.json",
        "tsconfig.json",
        "jsconfig.json",
        "keybindings.json",
        "extensions.json",
        "devcontainer.json",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> s_xmlLanguageIds = new[]
    {
        "xml",
        "msbuild",
        "csproj",
        "fsproj",
        "vbproj",
        "props",
        "targets",
        "slnx",
        "svg",
        "xaml",
        "awaui",
        "html",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> s_xmlExtensions = new[]
    {
        ".xml",
        ".msbuild",
        ".csproj",
        ".fsproj",
        ".vbproj",
        ".props",
        ".targets",
        ".slnx",
        ".svg",
        ".xaml",
        ".awaui",
        ".config",
        ".xsd",
        ".xsl",
        ".plist",
        ".xhtml",
        ".html",
        ".htm",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, BraceLanguageProfile> s_braceProfiles =
        new Dictionary<string, BraceLanguageProfile>(StringComparer.OrdinalIgnoreCase)
        {
            ["csharp"] = new(
                "csharp",
                BraceLanguageFeatures.LineComments |
                BraceLanguageFeatures.CharLiterals |
                BraceLanguageFeatures.CSharpVerbatimStrings |
                BraceLanguageFeatures.RawTripleQuoteStrings |
                BraceLanguageFeatures.SwitchCaseLabels),
            ["typescript"] = new(
                "typescript",
                BraceLanguageFeatures.LineComments |
                BraceLanguageFeatures.SingleQuotedStrings |
                BraceLanguageFeatures.BacktickStringsWithEscape |
                BraceLanguageFeatures.SwitchCaseLabels),
            ["typescriptreact"] = new(
                "typescriptreact",
                BraceLanguageFeatures.LineComments |
                BraceLanguageFeatures.SingleQuotedStrings |
                BraceLanguageFeatures.BacktickStringsWithEscape |
                BraceLanguageFeatures.SwitchCaseLabels),
            ["javascript"] = new(
                "javascript",
                BraceLanguageFeatures.LineComments |
                BraceLanguageFeatures.SingleQuotedStrings |
                BraceLanguageFeatures.BacktickStringsWithEscape |
                BraceLanguageFeatures.SwitchCaseLabels),
            ["javascriptreact"] = new(
                "javascriptreact",
                BraceLanguageFeatures.LineComments |
                BraceLanguageFeatures.SingleQuotedStrings |
                BraceLanguageFeatures.BacktickStringsWithEscape |
                BraceLanguageFeatures.SwitchCaseLabels),
            ["go"] = new(
                "go",
                BraceLanguageFeatures.LineComments |
                BraceLanguageFeatures.CharLiterals |
                BraceLanguageFeatures.BacktickRawStringsNoEscape |
                BraceLanguageFeatures.SwitchCaseLabels),
            ["rust"] = new(
                "rust",
                BraceLanguageFeatures.LineComments |
                BraceLanguageFeatures.RustRawStringsAndLifetimes |
                BraceLanguageFeatures.NestedBlockComments),
            ["java"] = new(
                "java",
                BraceLanguageFeatures.LineComments |
                BraceLanguageFeatures.CharLiterals |
                BraceLanguageFeatures.RawTripleQuoteStrings |
                BraceLanguageFeatures.SwitchCaseLabels),
            ["c"] = new(
                "c",
                BraceLanguageFeatures.LineComments |
                BraceLanguageFeatures.CharLiterals |
                BraceLanguageFeatures.SwitchCaseLabels |
                BraceLanguageFeatures.ColumnZeroPreprocessor),
            ["cpp"] = new(
                "cpp",
                BraceLanguageFeatures.LineComments |
                BraceLanguageFeatures.CharLiterals |
                BraceLanguageFeatures.SwitchCaseLabels |
                BraceLanguageFeatures.ColumnZeroPreprocessor),
            ["css"] = new(
                "css",
                BraceLanguageFeatures.SingleQuotedStrings),
            ["scss"] = new(
                "scss",
                BraceLanguageFeatures.LineComments |
                BraceLanguageFeatures.SingleQuotedStrings),
            ["less"] = new(
                "less",
                BraceLanguageFeatures.LineComments |
                BraceLanguageFeatures.SingleQuotedStrings),
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> s_whitespaceSafeLanguageIds = new[]
    {
        "markdown",
        "yaml",
        "python",
        "shell",
        "shellscript",
        "makefile",
        "plaintext",
        "ini",
        "toml",
        "sql",
        "dockerfile",
        "graphql",
        "razor",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> s_binaryExtensions = new[]
    {
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".ico", ".webp",
        ".pdf", ".zip", ".gz", ".tar", ".7z", ".rar",
        ".exe", ".dll", ".so", ".dylib", ".pdb", ".wasm",
        ".ttf", ".otf", ".woff", ".woff2",
        ".mp3", ".mp4", ".wav", ".mov", ".avi",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Determines whether <see cref="LocalDocumentFormatter"/> supports formatting the specified language or file.</summary>
    public static bool CanFormat(string? languageId, string? filePath = null)
    {
        if (string.IsNullOrWhiteSpace(languageId) && string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(filePath))
        {
            var ext = Path.GetExtension(filePath);
            if (!string.IsNullOrEmpty(ext) && s_binaryExtensions.Contains(ext))
            {
                return false;
            }
        }

        if (string.Equals(languageId?.Trim(), "binary", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var normalized = ResolveNormalizedLanguageId(languageId, filePath);
        return normalized is "json" or "jsonc"
            || s_xmlLanguageIds.Contains(normalized)
            || s_braceProfiles.ContainsKey(normalized)
            || s_whitespaceSafeLanguageIds.Contains(normalized);
    }

    /// <summary>Formats <paramref name="text"/> according to <paramref name="languageId"/>, <paramref name="filePath"/>, and <paramref name="options"/>.</summary>
    public static LocalFormatResult Format(
        string text,
        string? languageId,
        LocalFormatOptions options,
        string? filePath = null)
    {
        ArgumentNullException.ThrowIfNull(text);

        var tabSize = Math.Clamp(options.TabSize, 1, 16);
        var indentUnit = options.InsertSpaces ? new string(' ', tabSize) : "\t";
        var eol = NormalizeEolOption(options.Eol);
        var effectiveOptions = options with { TabSize = tabSize, Eol = eol };

        var normalized = ResolveNormalizedLanguageId(languageId, filePath);
        var strategy = ResolveStrategy(normalized);

        return strategy switch
        {
            JsonFormatStrategy => FormatJson(text, indentUnit, effectiveOptions),
            JsoncFormatStrategy => FormatJsonc(text, indentUnit, effectiveOptions),
            XmlFormatStrategy => FormatXml(text, indentUnit, effectiveOptions),
            BraceFormatStrategy(var profile) => FormatBraceLanguage(text, profile, indentUnit, effectiveOptions),
            WhitespaceOnlyFormatStrategy => FormatWhitespaceOnly(text, effectiveOptions),
        };
    }

    private static string ResolveNormalizedLanguageId(string? languageId, string? filePath)
    {
        var raw = languageId?.Trim();

        // Check special JSONC paths/extensions even when caller passes "json" or "plaintext".
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            var fileName = ExtractFileName(filePath);
            var ext = Path.GetExtension(fileName);

            if (string.Equals(ext, ".code-workspace", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ext, ".jsonc", StringComparison.OrdinalIgnoreCase)
                || s_jsoncFilenames.Contains(fileName))
            {
                if (string.IsNullOrEmpty(raw)
                    || string.Equals(raw, "json", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(raw, "jsonc", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(raw, LanguageRegistry.PlaintextId, StringComparison.OrdinalIgnoreCase))
                {
                    return "jsonc";
                }
            }
        }

        if (!string.IsNullOrEmpty(raw) && !string.Equals(raw, LanguageRegistry.PlaintextId, StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(raw, "less", StringComparison.OrdinalIgnoreCase))
            {
                return "less";
            }

            if (s_xmlLanguageIds.Contains(raw))
            {
                return raw.ToLowerInvariant();
            }

            if (string.Equals(raw, "makefile", StringComparison.OrdinalIgnoreCase))
            {
                return "makefile";
            }

            return LanguageRegistry.NormalizeLanguageId(raw);
        }

        if (!string.IsNullOrWhiteSpace(filePath))
        {
            var fileName = ExtractFileName(filePath);
            var ext = Path.GetExtension(fileName);

            if (string.Equals(fileName, "Makefile", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fileName, "GNUmakefile", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ext, ".mk", StringComparison.OrdinalIgnoreCase))
            {
                return "makefile";
            }

            if (string.Equals(ext, ".less", StringComparison.OrdinalIgnoreCase))
            {
                return "less";
            }

            if (!string.IsNullOrEmpty(ext) && s_xmlExtensions.Contains(ext))
            {
                return string.Equals(ext, ".html", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(ext, ".htm", StringComparison.OrdinalIgnoreCase)
                    ? "html"
                    : "xml";
            }

            return LanguageRegistry.ResolveLanguageId(filePath);
        }

        return LanguageRegistry.PlaintextId;
    }

    private static LocalFormatStrategy ResolveStrategy(string normalizedLanguageId)
    {
        if (string.Equals(normalizedLanguageId, "json", StringComparison.OrdinalIgnoreCase))
        {
            return new JsonFormatStrategy();
        }

        if (string.Equals(normalizedLanguageId, "jsonc", StringComparison.OrdinalIgnoreCase))
        {
            return new JsoncFormatStrategy();
        }

        if (s_xmlLanguageIds.Contains(normalizedLanguageId))
        {
            return new XmlFormatStrategy();
        }

        if (s_braceProfiles.TryGetValue(normalizedLanguageId, out var braceProfile))
        {
            return new BraceFormatStrategy(braceProfile);
        }

        return new WhitespaceOnlyFormatStrategy();
    }

    // -------------------------------------------------------------------------
    // 1. Strict JSON Formatter (falls back to JSONC when comments / trailing commas exist)
    // -------------------------------------------------------------------------

    private static LocalFormatResult FormatJson(string text, string indentUnit, LocalFormatOptions options)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return FormatWhitespaceOnly(text, options, "json-local");
        }

        try
        {
            using var document = JsonDocument.Parse(
                text,
                new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Disallow,
                    AllowTrailingCommas = false,
                });

            var sb = new StringBuilder(text.Length + 64);
            WriteJsonElement(sb, document.RootElement, depth: 0, indentUnit, options.Eol);
            if (options.InsertFinalNewline)
            {
                sb.Append(options.Eol);
            }

            var formatted = sb.ToString();
            return new LocalFormatResult(
                formatted,
                !string.Equals(formatted, text, StringComparison.Ordinal),
                "json-local");
        }
        catch (JsonException)
        {
            // Seamless fallthrough to JSONC token-aware formatter for comments / trailing commas.
            return FormatJsonc(text, indentUnit, options);
        }
    }

    private static void WriteJsonElement(
        StringBuilder sb,
        JsonElement element,
        int depth,
        string indentUnit,
        string eol)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var enumerator = element.EnumerateObject();
                if (!enumerator.MoveNext())
                {
                    sb.Append("{}");
                    return;
                }

                sb.Append('{');
                sb.Append(eol);

                var first = true;
                do
                {
                    if (!first)
                    {
                        sb.Append(',');
                        sb.Append(eol);
                    }

                    first = false;
                    var prop = enumerator.Current;
                    AppendIndent(sb, indentUnit, depth + 1);
                    sb.Append('"');
                    sb.Append(JsonEncodedText.Encode(prop.Name, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).Value);
                    sb.Append("\": ");
                    WriteJsonElement(sb, prop.Value, depth + 1, indentUnit, eol);
                } while (enumerator.MoveNext());

                sb.Append(eol);
                AppendIndent(sb, indentUnit, depth);
                sb.Append('}');
                break;
            }
            case JsonValueKind.Array:
            {
                var enumerator = element.EnumerateArray();
                if (!enumerator.MoveNext())
                {
                    sb.Append("[]");
                    return;
                }

                sb.Append('[');
                sb.Append(eol);

                var first = true;
                do
                {
                    if (!first)
                    {
                        sb.Append(',');
                        sb.Append(eol);
                    }

                    first = false;
                    AppendIndent(sb, indentUnit, depth + 1);
                    WriteJsonElement(sb, enumerator.Current, depth + 1, indentUnit, eol);
                } while (enumerator.MoveNext());

                sb.Append(eol);
                AppendIndent(sb, indentUnit, depth);
                sb.Append(']');
                break;
            }
            case JsonValueKind.String:
                sb.Append('"');
                sb.Append(JsonEncodedText.Encode(element.GetString() ?? string.Empty, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).Value);
                sb.Append('"');
                break;
            case JsonValueKind.Number:
                sb.Append(element.GetRawText());
                break;
            case JsonValueKind.True:
                sb.Append("true");
                break;
            case JsonValueKind.False:
                sb.Append("false");
                break;
            case JsonValueKind.Null:
                sb.Append("null");
                break;
            default:
                sb.Append(element.GetRawText());
                break;
        }
    }

    // -------------------------------------------------------------------------
    // 2. JSONC Token-Aware Formatter (preserves comments & trailing commas)
    // -------------------------------------------------------------------------

    private enum JsoncTokenKind
    {
        OpenBrace,
        CloseBrace,
        OpenBracket,
        CloseBracket,
        Colon,
        Comma,
        String,
        Primitive,
        LineComment,
        BlockComment,
    }

    private readonly record struct JsoncToken(
        JsoncTokenKind Kind,
        int Start,
        int Length,
        bool PrecededByNewline);

    private static LocalFormatResult FormatJsonc(string text, string indentUnit, LocalFormatOptions options)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return FormatWhitespaceOnly(text, options, "jsonc-local");
        }

        if (!TryTokenizeJsonc(text.AsSpan(), out var tokens, out var errorMessage))
        {
            return new LocalFormatResult(text, false, "jsonc-local", errorMessage);
        }

        if (!ValidateJsoncStructure(tokens, out errorMessage))
        {
            return new LocalFormatResult(text, false, "jsonc-local", errorMessage);
        }

        if (tokens.Count == 0)
        {
            return FormatWhitespaceOnly(text, options, "jsonc-local");
        }

        var span = text.AsSpan();
        var sb = new StringBuilder(text.Length + 64);
        var depth = 0;
        var atLineStart = true;
        var needsSpaceBeforeToken = false;
        var needsNewlineBeforeNext = false;

        void EmitNewline()
        {
            sb.Append(options.Eol);
            atLineStart = true;
            needsSpaceBeforeToken = false;
            needsNewlineBeforeNext = false;
        }

        void EnsureIndent(int level)
        {
            if (atLineStart)
            {
                AppendIndent(sb, indentUnit, level);
                atLineStart = false;
            }
        }

        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            var raw = span.Slice(token.Start, token.Length);

            switch (token.Kind)
            {
                case JsoncTokenKind.LineComment:
                {
                    if (!atLineStart && !token.PrecededByNewline)
                    {
                        sb.Append(' ');
                        sb.Append(raw);
                        EmitNewline();
                    }
                    else
                    {
                        if (!atLineStart)
                        {
                            EmitNewline();
                        }

                        EnsureIndent(depth);
                        sb.Append(raw);
                        EmitNewline();
                    }

                    break;
                }
                case JsoncTokenKind.BlockComment:
                {
                    var isInline = !atLineStart && !token.PrecededByNewline;
                    if (isInline)
                    {
                        sb.Append(' ');
                        AppendNormalizedLineBreaks(sb, raw, options.Eol);
                        atLineStart = false;
                        if (i + 1 < tokens.Count)
                        {
                            var next = tokens[i + 1];
                            if (next.PrecededByNewline || next.Kind is JsoncTokenKind.CloseBrace or JsoncTokenKind.CloseBracket)
                            {
                                EmitNewline();
                            }
                            else if (next.Kind is not JsoncTokenKind.Comma and not JsoncTokenKind.Colon)
                            {
                                needsSpaceBeforeToken = true;
                            }
                        }
                    }
                    else
                    {
                        if (!atLineStart)
                        {
                            EmitNewline();
                        }

                        EnsureIndent(depth);
                        AppendNormalizedLineBreaks(sb, raw, options.Eol);
                        atLineStart = false;
                        if (i + 1 < tokens.Count)
                        {
                            var next = tokens[i + 1];
                            if (!next.PrecededByNewline && next.Kind is JsoncTokenKind.String or JsoncTokenKind.Primitive or JsoncTokenKind.OpenBrace or JsoncTokenKind.OpenBracket)
                            {
                                needsSpaceBeforeToken = true;
                            }
                            else
                            {
                                EmitNewline();
                            }
                        }
                    }

                    break;
                }
                case JsoncTokenKind.OpenBrace:
                case JsoncTokenKind.OpenBracket:
                {
                    var expectedClose = token.Kind == JsoncTokenKind.OpenBrace
                        ? JsoncTokenKind.CloseBrace
                        : JsoncTokenKind.CloseBracket;

                    if (needsNewlineBeforeNext && !atLineStart)
                    {
                        EmitNewline();
                    }

                    if (atLineStart)
                    {
                        EnsureIndent(depth);
                    }
                    else if (needsSpaceBeforeToken)
                    {
                        sb.Append(' ');
                        needsSpaceBeforeToken = false;
                    }

                    // Keep truly empty {} or [] compact on a single line.
                    if (i + 1 < tokens.Count && tokens[i + 1].Kind == expectedClose)
                    {
                        sb.Append(token.Kind == JsoncTokenKind.OpenBrace ? "{}" : "[]");
                        i++;
                        atLineStart = false;
                        needsNewlineBeforeNext = false;
                        break;
                    }

                    sb.Append(token.Kind == JsoncTokenKind.OpenBrace ? '{' : '[');
                    depth++;
                    atLineStart = false;
                    needsNewlineBeforeNext = true;
                    break;
                }
                case JsoncTokenKind.CloseBrace:
                case JsoncTokenKind.CloseBracket:
                {
                    depth = Math.Max(0, depth - 1);
                    if (!atLineStart)
                    {
                        EmitNewline();
                    }

                    EnsureIndent(depth);
                    sb.Append(token.Kind == JsoncTokenKind.CloseBrace ? '}' : ']');
                    atLineStart = false;
                    needsSpaceBeforeToken = false;
                    needsNewlineBeforeNext = false;
                    break;
                }
                case JsoncTokenKind.Colon:
                {
                    sb.Append(':');
                    atLineStart = false;
                    needsSpaceBeforeToken = true;
                    needsNewlineBeforeNext = false;
                    break;
                }
                case JsoncTokenKind.Comma:
                {
                    sb.Append(',');
                    atLineStart = false;
                    needsSpaceBeforeToken = false;
                    needsNewlineBeforeNext = true;
                    break;
                }
                case JsoncTokenKind.String:
                case JsoncTokenKind.Primitive:
                {
                    if (needsNewlineBeforeNext && !atLineStart)
                    {
                        EmitNewline();
                    }

                    if (atLineStart)
                    {
                        EnsureIndent(depth);
                    }
                    else if (needsSpaceBeforeToken)
                    {
                        sb.Append(' ');
                        needsSpaceBeforeToken = false;
                    }

                    sb.Append(raw);
                    atLineStart = false;
                    needsNewlineBeforeNext = false;
                    break;
                }
            }
        }

        // Remove any trailing newline emitted after a final line comment when InsertFinalNewline is false.
        if (options.InsertFinalNewline)
        {
            if (!atLineStart)
            {
                sb.Append(options.Eol);
            }
        }
        else if (atLineStart && sb.Length >= options.Eol.Length)
        {
            sb.Length -= options.Eol.Length;
        }

        var formatted = sb.ToString();
        return new LocalFormatResult(
            formatted,
            !string.Equals(formatted, text, StringComparison.Ordinal),
            "jsonc-local");
    }

    private static bool TryTokenizeJsonc(
        ReadOnlySpan<char> span,
        out List<JsoncToken> tokens,
        out string? errorMessage)
    {
        tokens = [];
        errorMessage = null;

        var i = 0;
        var sawNewline = false;

        // Skip optional UTF-8 BOM.
        if (span.Length > 0 && span[0] == '\uFEFF')
        {
            i = 1;
        }

        while (i < span.Length)
        {
            var c = span[i];
            if (c is ' ' or '\t')
            {
                i++;
                continue;
            }

            if (c is '\r' or '\n')
            {
                sawNewline = true;
                i++;
                continue;
            }

            switch (c)
            {
                case '{':
                    tokens.Add(new JsoncToken(JsoncTokenKind.OpenBrace, i, 1, sawNewline));
                    sawNewline = false;
                    i++;
                    continue;
                case '}':
                    tokens.Add(new JsoncToken(JsoncTokenKind.CloseBrace, i, 1, sawNewline));
                    sawNewline = false;
                    i++;
                    continue;
                case '[':
                    tokens.Add(new JsoncToken(JsoncTokenKind.OpenBracket, i, 1, sawNewline));
                    sawNewline = false;
                    i++;
                    continue;
                case ']':
                    tokens.Add(new JsoncToken(JsoncTokenKind.CloseBracket, i, 1, sawNewline));
                    sawNewline = false;
                    i++;
                    continue;
                case ':':
                    tokens.Add(new JsoncToken(JsoncTokenKind.Colon, i, 1, sawNewline));
                    sawNewline = false;
                    i++;
                    continue;
                case ',':
                    tokens.Add(new JsoncToken(JsoncTokenKind.Comma, i, 1, sawNewline));
                    sawNewline = false;
                    i++;
                    continue;
                case '"':
                {
                    var start = i;
                    i++;
                    var escaped = false;
                    var closed = false;

                    while (i < span.Length)
                    {
                        var ch = span[i];
                        if (escaped)
                        {
                            escaped = false;
                            i++;
                            continue;
                        }

                        if (ch == '\\')
                        {
                            escaped = true;
                            i++;
                            continue;
                        }

                        if (ch == '"')
                        {
                            i++;
                            closed = true;
                            break;
                        }

                        if (ch is '\r' or '\n')
                        {
                            errorMessage = "Unterminated JSON string literal.";
                            return false;
                        }

                        i++;
                    }

                    if (!closed)
                    {
                        errorMessage = "Unterminated JSON string literal.";
                        return false;
                    }

                    tokens.Add(new JsoncToken(JsoncTokenKind.String, start, i - start, sawNewline));
                    sawNewline = false;
                    continue;
                }
                case '/':
                {
                    if (i + 1 < span.Length && span[i + 1] == '/')
                    {
                        var start = i;
                        i += 2;
                        while (i < span.Length && span[i] is not '\r' and not '\n')
                        {
                            i++;
                        }

                        // Trim trailing horizontal spaces on line comments cleanly.
                        var end = i;
                        while (end > start + 2 && s_horizontalWhitespace.Contains(span[end - 1]))
                        {
                            end--;
                        }

                        tokens.Add(new JsoncToken(JsoncTokenKind.LineComment, start, end - start, sawNewline));
                        sawNewline = false;
                        continue;
                    }

                    if (i + 1 < span.Length && span[i + 1] == '*')
                    {
                        var start = i;
                        i += 2;
                        var closed = false;
                        while (i + 1 < span.Length)
                        {
                            if (span[i] == '*' && span[i + 1] == '/')
                            {
                                i += 2;
                                closed = true;
                                break;
                            }

                            i++;
                        }

                        if (!closed)
                        {
                            errorMessage = "Unterminated block comment in JSONC.";
                            return false;
                        }

                        tokens.Add(new JsoncToken(JsoncTokenKind.BlockComment, start, i - start, sawNewline));
                        sawNewline = false;
                        continue;
                    }

                    errorMessage = $"Unexpected character '/' at position {i}.";
                    return false;
                }
                default:
                {
                    var start = i;
                    while (i < span.Length && IsJsonPrimitiveChar(span[i]))
                    {
                        i++;
                    }

                    if (i == start)
                    {
                        errorMessage = $"Unexpected character '{c}' at position {i}.";
                        return false;
                    }

                    var raw = span[start..i];
                    if (!IsValidJsonPrimitive(raw))
                    {
                        errorMessage = $"Invalid JSON token '{raw}' at position {start}.";
                        return false;
                    }

                    tokens.Add(new JsoncToken(JsoncTokenKind.Primitive, start, i - start, sawNewline));
                    sawNewline = false;
                    continue;
                }
            }
        }

        return true;
    }

    private static bool ValidateJsoncStructure(List<JsoncToken> tokens, out string? errorMessage)
    {
        errorMessage = null;
        Stack<char> containers = [];
        JsoncTokenKind? prevCodeToken = null;
        var rootValueCount = 0;

        for (var i = 0; i < tokens.Count; i++)
        {
            var kind = tokens[i].Kind;
            if (kind is JsoncTokenKind.LineComment or JsoncTokenKind.BlockComment)
            {
                continue;
            }

            switch (kind)
            {
                case JsoncTokenKind.OpenBrace:
                    if (containers.Count == 0)
                    {
                        rootValueCount++;
                    }

                    containers.Push('{');
                    break;
                case JsoncTokenKind.OpenBracket:
                    if (containers.Count == 0)
                    {
                        rootValueCount++;
                    }

                    containers.Push('[');
                    break;
                case JsoncTokenKind.CloseBrace:
                    if (containers.Count == 0 || containers.Pop() != '{')
                    {
                        errorMessage = "Mismatched closing '}' in JSONC.";
                        return false;
                    }

                    if (prevCodeToken == JsoncTokenKind.Colon)
                    {
                        errorMessage = "Expected property value before '}' in JSONC.";
                        return false;
                    }

                    break;
                case JsoncTokenKind.CloseBracket:
                    if (containers.Count == 0 || containers.Pop() != '[')
                    {
                        errorMessage = "Mismatched closing ']' in JSONC.";
                        return false;
                    }

                    if (prevCodeToken == JsoncTokenKind.Colon)
                    {
                        errorMessage = "Unexpected ':' before ']' in JSONC.";
                        return false;
                    }

                    break;
                case JsoncTokenKind.Colon:
                    if (containers.Count == 0 || containers.Peek() != '{' || prevCodeToken != JsoncTokenKind.String)
                    {
                        errorMessage = "Unexpected ':' in JSONC.";
                        return false;
                    }

                    break;
                case JsoncTokenKind.Comma:
                    if (containers.Count == 0
                        || prevCodeToken is null or JsoncTokenKind.OpenBrace or JsoncTokenKind.OpenBracket or JsoncTokenKind.Comma or JsoncTokenKind.Colon)
                    {
                        errorMessage = "Unexpected ',' in JSONC.";
                        return false;
                    }

                    break;
                case JsoncTokenKind.String:
                case JsoncTokenKind.Primitive:
                    if (containers.Count == 0)
                    {
                        rootValueCount++;
                    }

                    if (prevCodeToken is JsoncTokenKind.String or JsoncTokenKind.Primitive or JsoncTokenKind.CloseBrace or JsoncTokenKind.CloseBracket)
                    {
                        errorMessage = "Missing ',' or ':' between JSONC tokens.";
                        return false;
                    }

                    break;
            }

            prevCodeToken = kind;
        }

        if (containers.Count > 0)
        {
            errorMessage = "Unclosed JSONC container.";
            return false;
        }

        if (rootValueCount > 1)
        {
            errorMessage = "Multiple top-level JSONC values are not supported.";
            return false;
        }

        return true;
    }

    private static bool IsJsonPrimitiveChar(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is '-' or '+' or '.';

    private static bool IsValidJsonPrimitive(ReadOnlySpan<char> raw)
    {
        if (raw.SequenceEqual("true") || raw.SequenceEqual("false") || raw.SequenceEqual("null"))
        {
            return true;
        }

        // Strict RFC 8259 JSON number grammar check.
        var i = 0;
        if (i < raw.Length && raw[i] == '-')
        {
            i++;
        }

        if (i >= raw.Length)
        {
            return false;
        }

        if (raw[i] == '0')
        {
            i++;
        }
        else if (raw[i] is >= '1' and <= '9')
        {
            i++;
            while (i < raw.Length && char.IsAsciiDigit(raw[i]))
            {
                i++;
            }
        }
        else
        {
            return false;
        }

        if (i < raw.Length && raw[i] == '.')
        {
            i++;
            if (i >= raw.Length || !char.IsAsciiDigit(raw[i]))
            {
                return false;
            }

            while (i < raw.Length && char.IsAsciiDigit(raw[i]))
            {
                i++;
            }
        }

        if (i < raw.Length && raw[i] is 'e' or 'E')
        {
            i++;
            if (i < raw.Length && raw[i] is '+' or '-')
            {
                i++;
            }

            if (i >= raw.Length || !char.IsAsciiDigit(raw[i]))
            {
                return false;
            }

            while (i < raw.Length && char.IsAsciiDigit(raw[i]))
            {
                i++;
            }
        }

        return i == raw.Length;
    }

    // -------------------------------------------------------------------------
    // 3. XML / MSBuild / SLNX / SVG / XAML / HTML Formatter
    // -------------------------------------------------------------------------

    private static LocalFormatResult FormatXml(string text, string indentUnit, LocalFormatOptions options)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return FormatWhitespaceOnly(text, options, "xml-local");
        }

        var trimmedStart = text.AsSpan().TrimStart("\uFEFF \t\r\n");
        var hasOriginalXmlDecl = trimmedStart.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase);

        try
        {
            var readerSettings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Ignore,
                XmlResolver = null,
                IgnoreWhitespace = true,
                IgnoreComments = false,
                IgnoreProcessingInstructions = false,
                CheckCharacters = true,
            };

            var writerSettings = new XmlWriterSettings
            {
                Indent = true,
                IndentChars = indentUnit,
                NewLineChars = options.Eol,
                NewLineHandling = NewLineHandling.Replace,
                OmitXmlDeclaration = !hasOriginalXmlDecl,
                Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                ConformanceLevel = ConformanceLevel.Document,
            };

            using var stringReader = new StringReader(text);
            using var reader = XmlReader.Create(stringReader, readerSettings);
            using var stream = new MemoryStream(Math.Max(256, text.Length + 64));
            using (var writer = XmlWriter.Create(stream, writerSettings))
            {
                while (reader.Read())
                {
                    switch (reader.NodeType)
                    {
                        case XmlNodeType.XmlDeclaration:
                            // XmlWriter writes the XML declaration automatically when OmitXmlDeclaration is false.
                            break;
                        case XmlNodeType.Element:
                            writer.WriteStartElement(reader.Prefix, reader.LocalName, reader.NamespaceURI);
                            writer.WriteAttributes(reader, defattr: false);
                            if (reader.IsEmptyElement)
                            {
                                writer.WriteEndElement();
                            }

                            break;
                        case XmlNodeType.EndElement:
                            writer.WriteFullEndElement();
                            break;
                        case XmlNodeType.Text:
                            writer.WriteString(reader.Value);
                            break;
                        case XmlNodeType.CDATA:
                            writer.WriteCData(reader.Value);
                            break;
                        case XmlNodeType.Comment:
                            writer.WriteComment(reader.Value);
                            break;
                        case XmlNodeType.ProcessingInstruction:
                            writer.WriteProcessingInstruction(reader.Name, reader.Value);
                            break;
                        case XmlNodeType.SignificantWhitespace:
                            writer.WriteWhitespace(reader.Value);
                            break;
                        case XmlNodeType.DocumentType:
                            writer.WriteDocType(
                                reader.Name,
                                reader.GetAttribute("PUBLIC"),
                                reader.GetAttribute("SYSTEM"),
                                reader.Value);
                            break;
                        case XmlNodeType.EntityReference:
                            writer.WriteEntityRef(reader.Name);
                            break;
                    }
                }
            }

            var formatted = Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
            if (options.InsertFinalNewline && !formatted.EndsWith(options.Eol, StringComparison.Ordinal))
            {
                formatted += options.Eol;
            }

            return new LocalFormatResult(
                formatted,
                !string.Equals(formatted, text, StringComparison.Ordinal),
                "xml-local");
        }
        catch (XmlException ex)
        {
            return new LocalFormatResult(text, false, "xml-local", ex.Message);
        }
    }

    // -------------------------------------------------------------------------
    // 4. Brace-Based Safe Indenter
    // -------------------------------------------------------------------------

    private enum MultilineLexerState
    {
        Normal,
        BlockComment,
        CSharpVerbatimString,
        RawTripleQuoteString,
        BacktickString,
        RustRawString,
    }

    private struct BraceBlockFrame
    {
        public bool HasActiveSwitchCase;
    }

    private static LocalFormatResult FormatBraceLanguage(
        string text,
        BraceLanguageProfile profile,
        string indentUnit,
        LocalFormatOptions options)
    {
        if (text.Length == 0)
        {
            return new LocalFormatResult(text, false, "brace-local");
        }

        var span = text.AsSpan();
        var lines = SplitLines(span, out var hadTrailingNewline);
        var sb = new StringBuilder(text.Length + 64);

        var state = MultilineLexerState.Normal;
        var blockCommentDepth = 0;
        var rawQuoteCount = 0;
        var rustHashCount = 0;
        var switchCaseActiveDepth = 0;

        List<BraceBlockFrame> braceStack = [with(capacity: 16)];
        var features = profile.Features;

        for (var lineIdx = 0; lineIdx < lines.Count; lineIdx++)
        {
            if (lineIdx > 0)
            {
                sb.Append(options.Eol);
            }

            var rawLine = span.Slice(lines[lineIdx].Start, lines[lineIdx].Length);

            // Interior lines of multi-line strings MUST be preserved verbatim.
            if (state is MultilineLexerState.CSharpVerbatimString
                or MultilineLexerState.RawTripleQuoteString
                or MultilineLexerState.BacktickString
                or MultilineLexerState.RustRawString)
            {
                sb.Append(rawLine);
                AdvanceMultilineStateAcrossLine(
                    rawLine,
                    features,
                    ref state,
                    ref blockCommentDepth,
                    ref rawQuoteCount,
                    ref rustHashCount,
                    braceStack,
                    ref switchCaseActiveDepth,
                    leadingClosersConsumed: 0);
                continue;
            }

            var trimmedLeading = TrimLeadingHorizontal(rawLine);
            var effectiveLine = options.TrimTrailingWhitespace
                ? TrimTrailingHorizontal(trimmedLeading)
                : trimmedLeading;

            if (effectiveLine.Length == 0)
            {
                continue;
            }

            // Interior lines of block comments: preserve clean alignment.
            if (state == MultilineLexerState.BlockComment)
            {
                var currentLevel = braceStack.Count + switchCaseActiveDepth;
                AppendIndent(sb, indentUnit, currentLevel);
                if (effectiveLine[0] == '*')
                {
                    sb.Append(' ');
                }

                sb.Append(effectiveLine);
                AdvanceMultilineStateAcrossLine(
                    effectiveLine,
                    features,
                    ref state,
                    ref blockCommentDepth,
                    ref rawQuoteCount,
                    ref rustHashCount,
                    braceStack,
                    ref switchCaseActiveDepth,
                    leadingClosersConsumed: 0);
                continue;
            }

            // Count leading '}' braces on this line before any other code token.
            var leadingClosers = CountLeadingClosingBraces(effectiveLine);
            for (var c = 0; c < leadingClosers && braceStack.Count > 0; c++)
            {
                var popped = braceStack[^1];
                braceStack.RemoveAt(braceStack.Count - 1);
                if (popped.HasActiveSwitchCase)
                {
                    switchCaseActiveDepth = Math.Max(0, switchCaseActiveDepth - 1);
                }
            }

            var isSwitchLabel = (features & BraceLanguageFeatures.SwitchCaseLabels) != 0
                && IsSwitchCaseOrDefaultLabel(effectiveLine);

            int indentLevel;
            if ((features & BraceLanguageFeatures.ColumnZeroPreprocessor) != 0 && effectiveLine[0] == '#')
            {
                indentLevel = 0;
            }
            else if (isSwitchLabel && braceStack.Count > 0)
            {
                // Align case/default directly with the enclosing switch body.
                var top = braceStack[^1];
                indentLevel = braceStack.Count + switchCaseActiveDepth - (top.HasActiveSwitchCase ? 1 : 0);
            }
            else
            {
                indentLevel = braceStack.Count + switchCaseActiveDepth;
            }

            AppendIndent(sb, indentUnit, Math.Max(0, indentLevel));
            sb.Append(effectiveLine);

            // Track brace pushes/pops and multi-line literal/comment transitions on this line.
            var braceCountBefore = braceStack.Count;
            AdvanceMultilineStateAcrossLine(
                effectiveLine,
                features,
                ref state,
                ref blockCommentDepth,
                ref rawQuoteCount,
                ref rustHashCount,
                braceStack,
                ref switchCaseActiveDepth,
                leadingClosersConsumed: leadingClosers);

            // Activate switch-case body indent only when the case/default line did not open its own '{' block.
            if (isSwitchLabel && braceStack.Count == braceCountBefore && braceStack.Count > 0)
            {
                var topIdx = braceStack.Count - 1;
                var top = braceStack[topIdx];
                if (!top.HasActiveSwitchCase)
                {
                    top.HasActiveSwitchCase = true;
                    braceStack[topIdx] = top;
                    switchCaseActiveDepth++;
                }
            }
        }

        if (options.InsertFinalNewline)
        {
            sb.Append(options.Eol);
        }
        else if (hadTrailingNewline && lines.Count > 0)
        {
            // Explicitly respect InsertFinalNewline = false by not appending trailing EOL.
        }

        var formatted = sb.ToString();
        return new LocalFormatResult(
            formatted,
            !string.Equals(formatted, text, StringComparison.Ordinal),
            "brace-local");
    }

    private static int CountLeadingClosingBraces(ReadOnlySpan<char> line)
    {
        var count = 0;
        var i = 0;
        while (i < line.Length)
        {
            if (line[i] == '}')
            {
                count++;
                i++;
                while (i < line.Length && s_horizontalWhitespace.Contains(line[i]))
                {
                    i++;
                }

                continue;
            }

            break;
        }

        return count;
    }

    private static bool IsSwitchCaseOrDefaultLabel(ReadOnlySpan<char> line)
    {
        // Strip any trailing line comment before inspecting the label terminator.
        var code = StripTrailingLineComment(line);
        code = TrimTrailingHorizontal(code);
        if (code.Length == 0 || code[^1] != ':')
        {
            return false;
        }

        if (code.StartsWith("default", StringComparison.Ordinal))
        {
            var rest = TrimHorizontal(code["default".Length..^1]);
            return rest.Length == 0;
        }

        if (code.StartsWith("case", StringComparison.Ordinal) && code.Length > 4)
        {
            var nextChar = code[4];
            if (nextChar is ' ' or '\t' or '(' or '"' or '\'' or '-')
            {
                return true;
            }
        }

        return false;
    }

    private static ReadOnlySpan<char> StripTrailingLineComment(ReadOnlySpan<char> line)
    {
        var inDouble = false;
        var inSingle = false;
        var escaped = false;

        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (escaped)
            {
                escaped = false;
                continue;
            }

            if (inDouble)
            {
                if (c == '\\')
                {
                    escaped = true;
                }
                else if (c == '"')
                {
                    inDouble = false;
                }

                continue;
            }

            if (inSingle)
            {
                if (c == '\\')
                {
                    escaped = true;
                }
                else if (c == '\'')
                {
                    inSingle = false;
                }

                continue;
            }

            if (c == '"')
            {
                inDouble = true;
            }
            else if (c == '\'')
            {
                inSingle = true;
            }
            else if (c == '/' && i + 1 < line.Length && line[i + 1] == '/')
            {
                return line[..i];
            }
        }

        return line;
    }

    private static void AdvanceMultilineStateAcrossLine(
        ReadOnlySpan<char> line,
        BraceLanguageFeatures features,
        ref MultilineLexerState state,
        ref int blockCommentDepth,
        ref int rawQuoteCount,
        ref int rustHashCount,
        List<BraceBlockFrame> braceStack,
        ref int switchCaseActiveDepth,
        int leadingClosersConsumed)
    {
        var i = 0;
        var closersToSkip = leadingClosersConsumed;

        while (i < line.Length)
        {
            switch (state)
            {
                case MultilineLexerState.BlockComment:
                {
                    if ((features & BraceLanguageFeatures.NestedBlockComments) != 0
                        && line[i] == '/' && i + 1 < line.Length && line[i + 1] == '*')
                    {
                        blockCommentDepth++;
                        i += 2;
                        continue;
                    }

                    if (line[i] == '*' && i + 1 < line.Length && line[i + 1] == '/')
                    {
                        blockCommentDepth--;
                        i += 2;
                        if (blockCommentDepth <= 0)
                        {
                            blockCommentDepth = 0;
                            state = MultilineLexerState.Normal;
                        }

                        continue;
                    }

                    i++;
                    continue;
                }
                case MultilineLexerState.CSharpVerbatimString:
                {
                    if (line[i] == '"')
                    {
                        if (i + 1 < line.Length && line[i + 1] == '"')
                        {
                            i += 2;
                            continue;
                        }

                        state = MultilineLexerState.Normal;
                        i++;
                        continue;
                    }

                    i++;
                    continue;
                }
                case MultilineLexerState.RawTripleQuoteString:
                {
                    if (line[i] == '"')
                    {
                        var count = CountRepeatedChar(line, i, '"');
                        if (count >= rawQuoteCount)
                        {
                            i += count;
                            rawQuoteCount = 0;
                            state = MultilineLexerState.Normal;
                            continue;
                        }

                        i += count;
                        continue;
                    }

                    i++;
                    continue;
                }
                case MultilineLexerState.BacktickString:
                {
                    if ((features & BraceLanguageFeatures.BacktickStringsWithEscape) != 0 && line[i] == '\\')
                    {
                        i += Math.Min(2, line.Length - i);
                        continue;
                    }

                    if (line[i] == '`')
                    {
                        state = MultilineLexerState.Normal;
                    }

                    i++;
                    continue;
                }
                case MultilineLexerState.RustRawString:
                {
                    if (line[i] == '"')
                    {
                        var hashes = CountRepeatedChar(line, i + 1, '#');
                        if (hashes >= rustHashCount)
                        {
                            i += 1 + rustHashCount;
                            rustHashCount = 0;
                            state = MultilineLexerState.Normal;
                            continue;
                        }
                    }

                    i++;
                    continue;
                }
                case MultilineLexerState.Normal:
                {
                    var c = line[i];

                    // Line comment
                    if ((features & BraceLanguageFeatures.LineComments) != 0
                        && c == '/' && i + 1 < line.Length && line[i + 1] == '/')
                    {
                        return;
                    }

                    // Block comment
                    if (c == '/' && i + 1 < line.Length && line[i + 1] == '*')
                    {
                        state = MultilineLexerState.BlockComment;
                        blockCommentDepth = 1;
                        i += 2;
                        continue;
                    }

                    // C# verbatim string (@"...", $@"...", @$"...")
                    if ((features & BraceLanguageFeatures.CSharpVerbatimStrings) != 0
                        && TryMatchCSharpVerbatimPrefix(line, i, out var verbatimPrefixLen))
                    {
                        state = MultilineLexerState.CSharpVerbatimString;
                        i += verbatimPrefixLen;
                        continue;
                    }

                    // C# / Java raw triple-quote string ("""...""", $"""...""", $$"""...""")
                    if ((features & BraceLanguageFeatures.RawTripleQuoteStrings) != 0
                        && TryMatchRawTripleQuoteStart(line, i, out var prefixLen, out var quotes))
                    {
                        rawQuoteCount = quotes;
                        state = MultilineLexerState.RawTripleQuoteString;
                        i += prefixLen;
                        continue;
                    }

                    // Rust raw string r#"..."#, r"...", br#"..."#
                    if ((features & BraceLanguageFeatures.RustRawStringsAndLifetimes) != 0
                        && TryMatchRustRawStringStart(line, i, out var rustPrefixLen, out var hashes))
                    {
                        rustHashCount = hashes;
                        state = MultilineLexerState.RustRawString;
                        i += rustPrefixLen;
                        continue;
                    }

                    // Backtick template / raw string
                    if ((features & (BraceLanguageFeatures.BacktickStringsWithEscape | BraceLanguageFeatures.BacktickRawStringsNoEscape)) != 0
                        && c == '`')
                    {
                        state = MultilineLexerState.BacktickString;
                        i++;
                        continue;
                    }

                    // Normal double-quoted string
                    if (c == '"')
                    {
                        i = SkipSingleLineQuotedLiteral(line, i, '"');
                        continue;
                    }

                    // Single-quoted string or char literal
                    if (c == '\'')
                    {
                        if ((features & BraceLanguageFeatures.SingleQuotedStrings) != 0)
                        {
                            i = SkipSingleLineQuotedLiteral(line, i, '\'');
                            continue;
                        }

                        if ((features & BraceLanguageFeatures.CharLiterals) != 0)
                        {
                            i = SkipSingleLineQuotedLiteral(line, i, '\'');
                            continue;
                        }

                        if ((features & BraceLanguageFeatures.RustRawStringsAndLifetimes) != 0)
                        {
                            if (TrySkipRustCharLiteral(line, i, out var afterChar))
                            {
                                i = afterChar;
                                continue;
                            }

                            // Otherwise Rust lifetime ('a, 'static): consume just the quote.
                            i++;
                            continue;
                        }
                    }

                    if (c == '{')
                    {
                        braceStack.Add(default);
                        i++;
                        continue;
                    }

                    if (c == '}')
                    {
                        if (closersToSkip > 0)
                        {
                            closersToSkip--;
                        }
                        else if (braceStack.Count > 0)
                        {
                            var popped = braceStack[^1];
                            braceStack.RemoveAt(braceStack.Count - 1);
                            if (popped.HasActiveSwitchCase)
                            {
                                switchCaseActiveDepth = Math.Max(0, switchCaseActiveDepth - 1);
                            }
                        }

                        i++;
                        continue;
                    }

                    i++;
                    continue;
                }
            }
        }
    }

    private static bool TryMatchCSharpVerbatimPrefix(ReadOnlySpan<char> line, int index, out int prefixLength)
    {
        if (line[index] == '@' && index + 1 < line.Length && line[index + 1] == '"')
        {
            prefixLength = 2;
            return true;
        }

        if (index + 2 < line.Length
            && ((line[index] == '$' && line[index + 1] == '@') || (line[index] == '@' && line[index + 1] == '$'))
            && line[index + 2] == '"')
        {
            prefixLength = 3;
            return true;
        }

        prefixLength = 0;
        return false;
    }

    private static bool TryMatchRawTripleQuoteStart(
        ReadOnlySpan<char> line,
        int index,
        out int prefixLength,
        out int quoteCount)
    {
        var pos = index;
        while (pos < line.Length && line[pos] == '$')
        {
            pos++;
        }

        if (pos < line.Length && line[pos] == '"')
        {
            var quotes = CountRepeatedChar(line, pos, '"');
            if (quotes >= 3)
            {
                prefixLength = (pos - index) + quotes;
                quoteCount = quotes;
                return true;
            }
        }

        prefixLength = 0;
        quoteCount = 0;
        return false;
    }

    private static bool TryMatchRustRawStringStart(
        ReadOnlySpan<char> line,
        int index,
        out int prefixLength,
        out int hashCount)
    {
        if (index > 0 && (char.IsLetterOrDigit(line[index - 1]) || line[index - 1] == '_'))
        {
            prefixLength = 0;
            hashCount = 0;
            return false;
        }

        var pos = index;
        if (line[pos] == 'b' && pos + 1 < line.Length && line[pos + 1] == 'r')
        {
            pos += 2;
        }
        else if (line[pos] == 'r')
        {
            pos += 1;
        }
        else
        {
            prefixLength = 0;
            hashCount = 0;
            return false;
        }

        var hashes = CountRepeatedChar(line, pos, '#');
        if (pos + hashes < line.Length && line[pos + hashes] == '"')
        {
            prefixLength = (pos - index) + hashes + 1;
            hashCount = hashes;
            return true;
        }

        prefixLength = 0;
        hashCount = 0;
        return false;
    }

    private static bool TrySkipRustCharLiteral(ReadOnlySpan<char> line, int index, out int nextIndex)
    {
        // Matches 'a', '\n', '\x7f', '\u{1234}' without misidentifying lifetimes like 'a or 'static.
        if (index + 2 < line.Length && line[index + 1] != '\\' && line[index + 1] != '\'' && line[index + 2] == '\'')
        {
            nextIndex = index + 3;
            return true;
        }

        if (index + 3 < line.Length && line[index + 1] == '\\')
        {
            var p = index + 2;
            var limit = Math.Min(line.Length, index + 12);
            while (p < limit)
            {
                if (line[p] == '\'')
                {
                    nextIndex = p + 1;
                    return true;
                }

                p++;
            }
        }

        nextIndex = index;
        return false;
    }

    private static int SkipSingleLineQuotedLiteral(ReadOnlySpan<char> line, int start, char quote)
    {
        var i = start + 1;
        var escaped = false;
        while (i < line.Length)
        {
            var c = line[i];
            if (escaped)
            {
                escaped = false;
                i++;
                continue;
            }

            if (c == '\\')
            {
                escaped = true;
                i++;
                continue;
            }

            if (c == quote)
            {
                return i + 1;
            }

            i++;
        }

        return line.Length;
    }

    private static int CountRepeatedChar(ReadOnlySpan<char> span, int start, char ch)
    {
        var pos = start;
        while (pos < span.Length && span[pos] == ch)
        {
            pos++;
        }

        return pos - start;
    }

    // -------------------------------------------------------------------------
    // 5. Indentation-Preserving Whitespace & EOL Formatter
    // -------------------------------------------------------------------------

    private static LocalFormatResult FormatWhitespaceOnly(
        string text,
        LocalFormatOptions options,
        string formatterName = "whitespace-local")
    {
        if (text.Length == 0)
        {
            return new LocalFormatResult(text, false, formatterName);
        }

        var span = text.AsSpan();
        var lines = SplitLines(span, out _);
        var sb = new StringBuilder(text.Length + 8);

        for (var i = 0; i < lines.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(options.Eol);
            }

            var line = span.Slice(lines[i].Start, lines[i].Length);
            if (options.TrimTrailingWhitespace)
            {
                line = TrimTrailingHorizontal(line);
            }

            sb.Append(line);
        }

        if (options.InsertFinalNewline && sb.Length > 0)
        {
            sb.Append(options.Eol);
        }

        var formatted = sb.ToString();
        return new LocalFormatResult(
            formatted,
            !string.Equals(formatted, text, StringComparison.Ordinal),
            formatterName);
    }

    // -------------------------------------------------------------------------
    // Shared Helpers
    // -------------------------------------------------------------------------

    private readonly record struct LineSlice(int Start, int Length);

    private static List<LineSlice> SplitLines(ReadOnlySpan<char> span, out bool hadTrailingNewline)
    {
        List<LineSlice> slices = [];
        hadTrailingNewline = false;
        var pos = 0;

        while (pos < span.Length)
        {
            var relBreak = span[pos..].IndexOfAny(s_lineBreakChars);
            if (relBreak < 0)
            {
                slices.Add(new LineSlice(pos, span.Length - pos));
                break;
            }

            var breakIdx = pos + relBreak;
            var eolLen = span[breakIdx] == '\r' && breakIdx + 1 < span.Length && span[breakIdx + 1] == '\n' ? 2 : 1;
            slices.Add(new LineSlice(pos, relBreak));
            pos = breakIdx + eolLen;

            if (pos == span.Length)
            {
                hadTrailingNewline = true;
            }
        }

        return slices;
    }

    private static void AppendIndent(StringBuilder sb, string indentUnit, int level)
    {
        for (var i = 0; i < level; i++)
        {
            sb.Append(indentUnit);
        }
    }

    private static void AppendNormalizedLineBreaks(StringBuilder sb, ReadOnlySpan<char> span, string eol)
    {
        var pos = 0;
        while (pos < span.Length)
        {
            var rel = span[pos..].IndexOfAny(s_lineBreakChars);
            if (rel < 0)
            {
                sb.Append(span[pos..]);
                return;
            }

            sb.Append(span.Slice(pos, rel));
            sb.Append(eol);

            var breakIdx = pos + rel;
            pos = span[breakIdx] == '\r' && breakIdx + 1 < span.Length && span[breakIdx + 1] == '\n'
                ? breakIdx + 2
                : breakIdx + 1;
        }
    }

    private static string NormalizeEolOption(string? eol) =>
        eol is "\r\n" or "\n" or "\r" ? eol : "\n";

    private static string ExtractFileName(string path)
    {
        var span = path.AsSpan().Trim();
        var lastSlash = span.LastIndexOfAny('/', '\\');
        return lastSlash >= 0 ? span[(lastSlash + 1)..].ToString() : span.ToString();
    }

    private static ReadOnlySpan<char> TrimLeadingHorizontal(ReadOnlySpan<char> span)
    {
        var start = 0;
        while (start < span.Length && s_horizontalWhitespace.Contains(span[start]))
        {
            start++;
        }

        return span[start..];
    }

    private static ReadOnlySpan<char> TrimTrailingHorizontal(ReadOnlySpan<char> span)
    {
        var end = span.Length;
        while (end > 0 && s_horizontalWhitespace.Contains(span[end - 1]))
        {
            end--;
        }

        return span[..end];
    }

    private static ReadOnlySpan<char> TrimHorizontal(ReadOnlySpan<char> span) =>
        TrimTrailingHorizontal(TrimLeadingHorizontal(span));
}

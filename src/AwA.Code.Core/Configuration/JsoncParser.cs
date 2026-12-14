using System.Text;
using System.Text.Json;

namespace AwA.Code.Core.Configuration;

public enum JsoncCommentKind
{
    SingleLine = 0,
    Block = 1,
}

public enum JsoncErrorCode
{
    None = 0,
    SyntaxError = 1,
    UnterminatedBlockComment = 2,
    UnterminatedString = 3,
    InvalidControlCharacter = 4,
    InvalidEscapeSequence = 5,
    UnexpectedRootKind = 6,
    MaxDepthExceeded = 7,
    InvalidUtf8 = 8,
}

/// <summary>
/// 1-based line and column location with 0-based UTF-16 character offset in a JSONC document.
/// </summary>
public readonly record struct JsoncLocation(int Line, int Column, int Offset, int Length);

/// <summary>
/// Read-only comment span metadata captured during JSONC parsing.
/// Never stores raw comment text in diagnostics.
/// </summary>
public readonly record struct JsoncCommentSpan(JsoncCommentKind Kind, JsoncLocation Location);

/// <summary>
/// Sanitized JSONC syntax diagnostic containing only error code, location, and optional anonymous source id.
/// Never contains raw source snippets or raw file paths.
/// </summary>
public sealed record JsoncDiagnostic(
    JsoncErrorCode Code,
    int Line,
    int Column,
    int Offset,
    int Length = 1,
    string? AnonymousSourceId = null);

/// <summary>
/// Result of parsing a JSONC document (supports object, array, or scalar roots, comments, and trailing commas).
/// <see cref="RootElement"/> is independently cloned so callers do not manage a <see cref="JsonDocument"/> lifetime.
/// </summary>
public sealed record JsoncParseResult(
    bool Succeeded,
    bool IsEmpty,
    JsonElement? RootElement,
    IReadOnlyList<JsoncDiagnostic> Diagnostics,
    IReadOnlyList<JsoncCommentSpan> Comments,
    IReadOnlyDictionary<string, JsoncLocation> TopLevelPropertyLocations,
    IReadOnlyList<JsoncLocation> TopLevelArrayElementLocations)
{
    public static JsoncParseResult Empty(
        IReadOnlyList<JsoncCommentSpan>? comments = null) =>
        new(
            Succeeded: true,
            IsEmpty: true,
            RootElement: null,
            Diagnostics: [],
            Comments: comments ?? [],
            TopLevelPropertyLocations: EmptyPropertyLocations,
            TopLevelArrayElementLocations: []);

    internal static readonly IReadOnlyDictionary<string, JsoncLocation> EmptyPropertyLocations =
        new Dictionary<string, JsoncLocation>(0, StringComparer.Ordinal);
}

/// <summary>
/// Shared, read-only JSONC parser supporting single-line comments (<c>//</c>), block comments (<c>/* ... */</c>),
/// trailing commas, UTF-8 BOM, and sanitized 1-based line/column diagnostics without leaking raw source text.
/// Shared by layered settings (<c>settings.json</c>, <c>.code-workspace</c>) and user keybindings (<c>keybindings.json</c>).
/// </summary>
public static class JsoncParser
{
    public const int DefaultMaxDepth = 64;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static JsoncParseResult ParseBytes(
        ReadOnlySpan<byte> utf8Bytes,
        string? anonymousSourceId = null,
        int maxDepth = DefaultMaxDepth)
    {
        if (utf8Bytes.Length >= 3 && utf8Bytes[0] == 0xEF && utf8Bytes[1] == 0xBB && utf8Bytes[2] == 0xBF)
            utf8Bytes = utf8Bytes[3..];

        string text;
        try
        {
            text = StrictUtf8.GetString(utf8Bytes);
        }
        catch (DecoderFallbackException ex)
        {
            return new JsoncParseResult(
                Succeeded: false,
                IsEmpty: false,
                RootElement: null,
                Diagnostics: [new JsoncDiagnostic(JsoncErrorCode.InvalidUtf8, 1, 1, Math.Max(0, ex.Index), 1, anonymousSourceId)],
                Comments: [],
                TopLevelPropertyLocations: JsoncParseResult.EmptyPropertyLocations,
                TopLevelArrayElementLocations: []);
        }

        return Parse(text, anonymousSourceId, maxDepth);
    }

    public static JsoncParseResult Parse(
        string jsoncText,
        string? anonymousSourceId = null,
        int maxDepth = DefaultMaxDepth)
    {
        ArgumentNullException.ThrowIfNull(jsoncText);
        if (maxDepth <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxDepth));

        var source = jsoncText.AsSpan();
        if (source.Length > 0 && source[0] == '\uFEFF')
            source = source[1..];

        var comments = new List<JsoncCommentSpan>();
        var diagnostics = new List<JsoncDiagnostic>();
        var stripped = new char[source.Length];
        var tokens = new List<ScannedToken>(Math.Min(source.Length / 2 + 4, 4096));

        int line = 1;
        int col = 1;
        int i = 0;

        while (i < source.Length)
        {
            char c = source[i];

            if (c is ' ' or '\t')
            {
                stripped[i] = c;
                i++;
                col++;
                continue;
            }

            if (c == '\r')
            {
                stripped[i] = '\r';
                i++;
                if (i < source.Length && source[i] == '\n')
                {
                    stripped[i] = '\n';
                    i++;
                }
                line++;
                col = 1;
                continue;
            }

            if (c == '\n')
            {
                stripped[i] = '\n';
                i++;
                line++;
                col = 1;
                continue;
            }

            // Single-line comment //
            if (c == '/' && i + 1 < source.Length && source[i + 1] == '/')
            {
                int startOffset = i;
                int startLine = line;
                int startCol = col;
                stripped[i++] = ' ';
                stripped[i++] = ' ';
                col += 2;

                while (i < source.Length && source[i] is not '\r' and not '\n')
                {
                    stripped[i++] = ' ';
                    col++;
                }

                comments.Add(new JsoncCommentSpan(
                    JsoncCommentKind.SingleLine,
                    new JsoncLocation(startLine, startCol, startOffset, i - startOffset)));
                continue;
            }

            // Block comment /* ... */
            if (c == '/' && i + 1 < source.Length && source[i + 1] == '*')
            {
                int startOffset = i;
                int startLine = line;
                int startCol = col;
                stripped[i++] = ' ';
                stripped[i++] = ' ';
                col += 2;

                bool closed = false;
                while (i < source.Length)
                {
                    if (source[i] == '*' && i + 1 < source.Length && source[i + 1] == '/')
                    {
                        stripped[i++] = ' ';
                        stripped[i++] = ' ';
                        col += 2;
                        closed = true;
                        break;
                    }

                    if (source[i] == '\r')
                    {
                        stripped[i++] = '\r';
                        if (i < source.Length && source[i] == '\n')
                            stripped[i++] = '\n';
                        line++;
                        col = 1;
                    }
                    else if (source[i] == '\n')
                    {
                        stripped[i++] = '\n';
                        line++;
                        col = 1;
                    }
                    else
                    {
                        stripped[i++] = ' ';
                        col++;
                    }
                }

                if (!closed)
                {
                    diagnostics.Add(new JsoncDiagnostic(
                        JsoncErrorCode.UnterminatedBlockComment,
                        startLine,
                        startCol,
                        startOffset,
                        Math.Max(2, i - startOffset),
                        anonymousSourceId));
                }
                else
                {
                    comments.Add(new JsoncCommentSpan(
                        JsoncCommentKind.Block,
                        new JsoncLocation(startLine, startCol, startOffset, i - startOffset)));
                }
                continue;
            }

            // String literal
            if (c == '"')
            {
                int startOffset = i;
                int startLine = line;
                int startCol = col;
                stripped[i++] = '"';
                col++;

                bool closed = false;
                while (i < source.Length)
                {
                    char sc = source[i];
                    if (sc == '"')
                    {
                        stripped[i++] = '"';
                        col++;
                        closed = true;
                        break;
                    }

                    if (sc == '\\')
                    {
                        int escOffset = i;
                        int escCol = col;
                        stripped[i++] = '\\';
                        col++;
                        if (i >= source.Length)
                            break;

                        char next = source[i];
                        if (next is '"' or '\\' or '/' or 'b' or 'f' or 'n' or 'r' or 't')
                        {
                            stripped[i++] = next;
                            col++;
                        }
                        else if (next == 'u')
                        {
                            stripped[i++] = 'u';
                            col++;
                            bool validHex = true;
                            for (int h = 0; h < 4; h++)
                            {
                                if (i >= source.Length || !IsHexDigit(source[i]))
                                {
                                    validHex = false;
                                    break;
                                }
                                stripped[i++] = source[i - 1];
                                col++;
                            }
                            if (!validHex)
                            {
                                diagnostics.Add(new JsoncDiagnostic(
                                    JsoncErrorCode.InvalidEscapeSequence,
                                    line,
                                    escCol,
                                    escOffset,
                                    Math.Max(2, i - escOffset),
                                    anonymousSourceId));
                            }
                        }
                        else
                        {
                            if (next is '\r' or '\n')
                                break;

                            stripped[i++] = next;
                            col++;
                            diagnostics.Add(new JsoncDiagnostic(
                                JsoncErrorCode.InvalidEscapeSequence,
                                line,
                                escCol,
                                escOffset,
                                2,
                                anonymousSourceId));
                        }
                        continue;
                    }

                    if (sc is '\r' or '\n')
                        break;

                    if (sc < 0x20)
                    {
                        diagnostics.Add(new JsoncDiagnostic(
                            JsoncErrorCode.InvalidControlCharacter,
                            line,
                            col,
                            i,
                            1,
                            anonymousSourceId));
                    }

                    stripped[i++] = sc;
                    col++;
                }

                if (!closed)
                {
                    diagnostics.Add(new JsoncDiagnostic(
                        JsoncErrorCode.UnterminatedString,
                        startLine,
                        startCol,
                        startOffset,
                        Math.Max(1, i - startOffset),
                        anonymousSourceId));
                }

                tokens.Add(new ScannedToken(TokenKind.String, startLine, startCol, startOffset, i - startOffset));
                continue;
            }

            // Punctuation tokens
            if (c is '{' or '}' or '[' or ']' or ':' or ',')
            {
                stripped[i] = c;
                tokens.Add(new ScannedToken(ToPunctuationKind(c), line, col, i, 1));
                i++;
                col++;
                continue;
            }

            // Primitive token (number, true, false, null, or invalid bareword)
            {
                int startOffset = i;
                int startLine = line;
                int startCol = col;
                while (i < source.Length && !IsDelimiter(source[i]))
                {
                    if (source[i] == '/' && i + 1 < source.Length && (source[i + 1] is '/' or '*'))
                        break;
                    stripped[i] = source[i];
                    i++;
                    col++;
                }

                if (i == startOffset)
                {
                    stripped[i] = source[i];
                    i++;
                    col++;
                }

                tokens.Add(new ScannedToken(TokenKind.Primitive, startLine, startCol, startOffset, i - startOffset));
            }
        }

        if (diagnostics.Count > 0)
        {
            return new JsoncParseResult(
                Succeeded: false,
                IsEmpty: false,
                RootElement: null,
                Diagnostics: diagnostics,
                Comments: comments,
                TopLevelPropertyLocations: JsoncParseResult.EmptyPropertyLocations,
                TopLevelArrayElementLocations: []);
        }

        if (tokens.Count == 0)
            return JsoncParseResult.Empty(comments);

        // Strip legal trailing commas (comma preceded by a value/closing token and immediately followed by } or ]).
        for (int t = 0; t < tokens.Count; t++)
        {
            if (tokens[t].Kind != TokenKind.Comma)
                continue;

            bool hasPrevValue = t > 0 && tokens[t - 1].Kind is
                TokenKind.String or TokenKind.Primitive or TokenKind.CloseBrace or TokenKind.CloseBracket;
            bool nextClosesContainer = t + 1 < tokens.Count && tokens[t + 1].Kind is
                TokenKind.CloseBrace or TokenKind.CloseBracket;

            if (hasPrevValue && nextClosesContainer)
                stripped[tokens[t].Offset] = ' ';
        }

        // Collect top-level property and array element locations before handing off to JsonDocument.
        var topLevelProps = new Dictionary<string, JsoncLocation>(StringComparer.Ordinal);
        var topLevelArrayElements = new List<JsoncLocation>();
        CollectTopLevelLocations(source, tokens, topLevelProps, topLevelArrayElements);

        var normalizedJson = new string(stripped);
        try
        {
            using var document = JsonDocument.Parse(normalizedJson, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = maxDepth,
            });

            var root = document.RootElement.Clone();
            return new JsoncParseResult(
                Succeeded: true,
                IsEmpty: false,
                RootElement: root,
                Diagnostics: [],
                Comments: comments,
                TopLevelPropertyLocations: topLevelProps,
                TopLevelArrayElementLocations: topLevelArrayElements);
        }
        catch (JsonException ex)
        {
            var (errLine, errCol, errOffset) = MapJsonExceptionLocation(source, ex);
            var code = IsDepthError(tokens, maxDepth) ? JsoncErrorCode.MaxDepthExceeded : JsoncErrorCode.SyntaxError;
            return new JsoncParseResult(
                Succeeded: false,
                IsEmpty: false,
                RootElement: null,
                Diagnostics: [new JsoncDiagnostic(code, errLine, errCol, errOffset, 1, anonymousSourceId)],
                Comments: comments,
                TopLevelPropertyLocations: JsoncParseResult.EmptyPropertyLocations,
                TopLevelArrayElementLocations: []);
        }
    }

    public static JsoncParseResult ParseObject(
        string jsoncText,
        string? anonymousSourceId = null,
        int maxDepth = DefaultMaxDepth)
    {
        var result = Parse(jsoncText, anonymousSourceId, maxDepth);
        if (!result.Succeeded || result.IsEmpty)
            return result;

        if (result.RootElement is { ValueKind: JsonValueKind.Object })
            return result;

        return new JsoncParseResult(
            Succeeded: false,
            IsEmpty: false,
            RootElement: null,
            Diagnostics: [new JsoncDiagnostic(JsoncErrorCode.UnexpectedRootKind, 1, 1, 0, 1, anonymousSourceId)],
            Comments: result.Comments,
            TopLevelPropertyLocations: JsoncParseResult.EmptyPropertyLocations,
            TopLevelArrayElementLocations: []);
    }

    public static JsoncParseResult ParseArray(
        string jsoncText,
        string? anonymousSourceId = null,
        int maxDepth = DefaultMaxDepth)
    {
        var result = Parse(jsoncText, anonymousSourceId, maxDepth);
        if (!result.Succeeded || result.IsEmpty)
            return result;

        if (result.RootElement is { ValueKind: JsonValueKind.Array })
            return result;

        return new JsoncParseResult(
            Succeeded: false,
            IsEmpty: false,
            RootElement: null,
            Diagnostics: [new JsoncDiagnostic(JsoncErrorCode.UnexpectedRootKind, 1, 1, 0, 1, anonymousSourceId)],
            Comments: result.Comments,
            TopLevelPropertyLocations: JsoncParseResult.EmptyPropertyLocations,
            TopLevelArrayElementLocations: []);
    }

    private static void CollectTopLevelLocations(
        ReadOnlySpan<char> source,
        List<ScannedToken> tokens,
        Dictionary<string, JsoncLocation> topLevelProps,
        List<JsoncLocation> topLevelArrayElements)
    {
        if (tokens.Count == 0)
            return;

        if (tokens[0].Kind == TokenKind.OpenBrace)
        {
            int depth = 0;
            for (int t = 0; t < tokens.Count; t++)
            {
                var tok = tokens[t];
                switch (tok.Kind)
                {
                    case TokenKind.OpenBrace or TokenKind.OpenBracket:
                        depth++;
                        break;
                    case TokenKind.CloseBrace or TokenKind.CloseBracket:
                        depth--;
                        break;
                    case TokenKind.String when depth == 1 && t + 1 < tokens.Count && tokens[t + 1].Kind == TokenKind.Colon:
                    {
                        var keyLiteral = source.Slice(tok.Offset, tok.Length);
                        if (TryDecodeJsonString(keyLiteral, out var decodedKey))
                            topLevelProps[decodedKey] = new JsoncLocation(tok.Line, tok.Column, tok.Offset, tok.Length);
                        break;
                    }
                }
            }
        }
        else if (tokens[0].Kind == TokenKind.OpenBracket)
        {
            int depth = 0;
            bool expectElement = true;
            for (int t = 0; t < tokens.Count; t++)
            {
                var tok = tokens[t];
                if (t == 0)
                {
                    depth = 1;
                    continue;
                }

                if (depth == 1)
                {
                    if (tok.Kind == TokenKind.CloseBracket)
                        break;
                    if (tok.Kind == TokenKind.Comma)
                    {
                        expectElement = true;
                        continue;
                    }
                    if (expectElement)
                    {
                        topLevelArrayElements.Add(new JsoncLocation(tok.Line, tok.Column, tok.Offset, tok.Length));
                        expectElement = false;
                    }
                }

                if (tok.Kind is TokenKind.OpenBrace or TokenKind.OpenBracket)
                    depth++;
                else if (tok.Kind is TokenKind.CloseBrace or TokenKind.CloseBracket)
                    depth--;
            }
        }
    }

    private static bool TryDecodeJsonString(ReadOnlySpan<char> jsonStringLiteral, out string value)
    {
        try
        {
            value = JsonSerializer.Deserialize<string>(jsonStringLiteral) ?? string.Empty;
            return true;
        }
        catch (JsonException)
        {
            value = string.Empty;
            return false;
        }
    }

    private static bool IsDepthError(List<ScannedToken> tokens, int maxDepth)
    {
        int depth = 0;
        foreach (var tok in tokens)
        {
            if (tok.Kind is TokenKind.OpenBrace or TokenKind.OpenBracket)
            {
                depth++;
                if (depth > maxDepth)
                    return true;
            }
            else if (tok.Kind is TokenKind.CloseBrace or TokenKind.CloseBracket)
            {
                depth = Math.Max(0, depth - 1);
            }
        }
        return false;
    }

    private static (int Line, int Column, int Offset) MapJsonExceptionLocation(ReadOnlySpan<char> source, JsonException ex)
    {
        int targetLine = ex.LineNumber is >= 0 ? (int)ex.LineNumber + 1 : 1;
        long targetByteCol = ex.BytePositionInLine is >= 0 ? ex.BytePositionInLine.Value : 0;

        int currentLine = 1;
        int lineStart = 0;
        for (int idx = 0; idx < source.Length && currentLine < targetLine; idx++)
        {
            if (source[idx] == '\r')
            {
                if (idx + 1 < source.Length && source[idx + 1] == '\n')
                    idx++;
                currentLine++;
                lineStart = idx + 1;
            }
            else if (source[idx] == '\n')
            {
                currentLine++;
                lineStart = idx + 1;
            }
        }

        int lineEnd = lineStart;
        while (lineEnd < source.Length && source[lineEnd] is not '\r' and not '\n')
            lineEnd++;

        int colOffset = 0;
        long bytesWalked = 0;
        int pos = lineStart;
        while (pos < lineEnd && bytesWalked < targetByteCol)
        {
            if (char.IsHighSurrogate(source[pos]) && pos + 1 < lineEnd && char.IsLowSurrogate(source[pos + 1]))
            {
                bytesWalked += 4;
                pos += 2;
                colOffset += 2;
            }
            else
            {
                bytesWalked += Encoding.UTF8.GetByteCount(source.Slice(pos, 1));
                pos++;
                colOffset++;
            }
        }

        int finalOffset = Math.Clamp(lineStart + colOffset, 0, source.Length);
        return (Math.Max(1, targetLine), Math.Max(1, colOffset + 1), finalOffset);
    }

    private static bool IsHexDigit(char c) =>
        (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');

    private static bool IsDelimiter(char c) =>
        c is ' ' or '\t' or '\r' or '\n' or '{' or '}' or '[' or ']' or ':' or ',' or '"';

    private static TokenKind ToPunctuationKind(char c) => c switch
    {
        '{' => TokenKind.OpenBrace,
        '}' => TokenKind.CloseBrace,
        '[' => TokenKind.OpenBracket,
        ']' => TokenKind.CloseBracket,
        ':' => TokenKind.Colon,
        ',' => TokenKind.Comma,
        _ => TokenKind.Primitive,
    };

    private enum TokenKind
    {
        OpenBrace,
        CloseBrace,
        OpenBracket,
        CloseBracket,
        Colon,
        Comma,
        String,
        Primitive,
    }

    private readonly record struct ScannedToken(TokenKind Kind, int Line, int Column, int Offset, int Length);
}

using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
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
        FrozenDictionary<string, JsoncLocation>.Empty;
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

    private static readonly SearchValues<char> FastPathTriggerChars = SearchValues.Create("/*,\"");
    private static readonly SearchValues<char> SlashOrCommaChars = SearchValues.Create("/,");
    private static readonly SearchValues<char> BlockCommentStopChars = SearchValues.Create("*\r\n");
    private static readonly SearchValues<char> DelimiterOrSlashChars = SearchValues.Create(" \t\r\n{}[]:,\"/");
    private static readonly SearchValues<char> StringStopChars = SearchValues.Create(
        "\"\\\u0000\u0001\u0002\u0003\u0004\u0005\u0006\u0007\u0008\u0009\u000A\u000B\u000C\u000D\u000E\u000F" +
        "\u0010\u0011\u0012\u0013\u0014\u0015\u0016\u0017\u0018\u0019\u001A\u001B\u001C\u001D\u001E\u001F");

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
        int bomOffset = 0;
        if (source.Length > 0 && source[0] == '\uFEFF')
        {
            bomOffset = 1;
            source = source[1..];
        }

        if (source.IsEmpty)
            return JsoncParseResult.Empty();

        bool hasTrigger = source.ContainsAny(FastPathTriggerChars);
        bool mayHaveCommentsOrTrailingCommas = hasTrigger && source.ContainsAny(SlashOrCommaChars);

        List<JsoncCommentSpan>? comments = null;
        List<JsoncDiagnostic>? diagnostics = null;
        int estimatedTokens = Math.Clamp(source.Length / 4 + 8, 16, 4096);
        var tokenBuffer = new PooledTokenBuffer(estimatedTokens);

        char[]? rentedStripped = null;
        try
        {
            int line = 1;
            int col = 1;
            int i = 0;

            scan: while (i < source.Length)
            {
                char c = source[i];

                if (c is ' ' or '\t')
                {
                    int nonWs = source[i..].IndexOfAnyExcept(' ', '\t');
                    if (nonWs < 0)
                        break scan;

                    i += nonWs;
                    col += nonWs;
                    continue;
                }

                if (c == '\r')
                {
                    i++;
                    if (i < source.Length && source[i] == '\n')
                        i++;
                    line++;
                    col = 1;
                    continue;
                }

                if (c == '\n')
                {
                    i++;
                    line++;
                    col = 1;
                    continue;
                }

                if (mayHaveCommentsOrTrailingCommas && c == '/' && i + 1 < source.Length)
                {
                    char next = source[i + 1];

                    // Single-line comment //
                    if (next == '/')
                    {
                        int startOffset = i;
                        int startLine = line;
                        int startCol = col;
                        i += 2;
                        col += 2;

                        int eol = source[i..].IndexOfAny('\r', '\n');
                        if (eol < 0)
                        {
                            col += source.Length - i;
                            i = source.Length;
                        }
                        else
                        {
                            i += eol;
                            col += eol;
                        }

                        (comments ??= [with(capacity: 8)]).Add(new JsoncCommentSpan(
                            JsoncCommentKind.SingleLine,
                            new JsoncLocation(startLine, startCol, startOffset, i - startOffset)));
                        continue;
                    }

                    // Block comment /* ... */
                    if (next == '*')
                    {
                        int startOffset = i;
                        int startLine = line;
                        int startCol = col;
                        i += 2;
                        col += 2;

                        while (i < source.Length)
                        {
                            int stop = source[i..].IndexOfAny(BlockCommentStopChars);
                            if (stop < 0)
                            {
                                col += source.Length - i;
                                i = source.Length;
                                break;
                            }

                            i += stop;
                            col += stop;
                            char bc = source[i];

                            if (bc == '*')
                            {
                                if (i + 1 < source.Length && source[i + 1] == '/')
                                {
                                    i += 2;
                                    col += 2;
                                    (comments ??= [with(capacity: 8)]).Add(new JsoncCommentSpan(
                                        JsoncCommentKind.Block,
                                        new JsoncLocation(startLine, startCol, startOffset, i - startOffset)));
                                    continue scan;
                                }

                                i++;
                                col++;
                            }
                            else if (bc == '\r')
                            {
                                i++;
                                if (i < source.Length && source[i] == '\n')
                                    i++;
                                line++;
                                col = 1;
                            }
                            else
                            {
                                i++;
                                line++;
                                col = 1;
                            }
                        }

                        (diagnostics ??= [with(capacity: 4)]).Add(new JsoncDiagnostic(
                            JsoncErrorCode.UnterminatedBlockComment,
                            startLine,
                            startCol,
                            startOffset,
                            Math.Max(2, i - startOffset),
                            anonymousSourceId));
                        break scan;
                    }
                }

                // String literal
                if (c == '"')
                {
                    int startOffset = i;
                    int startLine = line;
                    int startCol = col;
                    i++;
                    col++;

                    while (i < source.Length)
                    {
                        int stop = source[i..].IndexOfAny(StringStopChars);
                        if (stop < 0)
                        {
                            col += source.Length - i;
                            i = source.Length;
                            break;
                        }

                        i += stop;
                        col += stop;
                        char sc = source[i];

                        if (sc == '"')
                        {
                            i++;
                            col++;
                            tokenBuffer.Add(new ScannedToken(TokenKind.String, startLine, startCol, startOffset, i - startOffset));
                            continue scan;
                        }

                        if (sc == '\\')
                        {
                            int escOffset = i;
                            int escCol = col;
                            i++;
                            col++;
                            if (i >= source.Length)
                                break;

                            char escNext = source[i];
                            if (escNext is '"' or '\\' or '/' or 'b' or 'f' or 'n' or 'r' or 't')
                            {
                                i++;
                                col++;
                            }
                            else if (escNext == 'u')
                            {
                                i++;
                                col++;
                                bool validHex = true;
                                for (int h = 0; h < 4; h++)
                                {
                                    if (i >= source.Length || !IsHexDigit(source[i]))
                                    {
                                        validHex = false;
                                        break;
                                    }
                                    i++;
                                    col++;
                                }
                                if (!validHex)
                                {
                                    (diagnostics ??= [with(capacity: 4)]).Add(new JsoncDiagnostic(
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
                                if (escNext is '\r' or '\n')
                                    break;

                                i++;
                                col++;
                                (diagnostics ??= [with(capacity: 4)]).Add(new JsoncDiagnostic(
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

                        // Control character < 0x20 (other than CR/LF)
                        (diagnostics ??= [with(capacity: 4)]).Add(new JsoncDiagnostic(
                            JsoncErrorCode.InvalidControlCharacter,
                            line,
                            col,
                            i,
                            1,
                            anonymousSourceId));
                        i++;
                        col++;
                    }

                    (diagnostics ??= [with(capacity: 4)]).Add(new JsoncDiagnostic(
                        JsoncErrorCode.UnterminatedString,
                        startLine,
                        startCol,
                        startOffset,
                        Math.Max(1, i - startOffset),
                        anonymousSourceId));
                    tokenBuffer.Add(new ScannedToken(TokenKind.String, startLine, startCol, startOffset, i - startOffset));
                    continue;
                }

                // Punctuation tokens
                if (c is '{' or '}' or '[' or ']' or ':' or ',')
                {
                    tokenBuffer.Add(new ScannedToken(ToPunctuationKind(c), line, col, i, 1));
                    i++;
                    col++;
                    continue;
                }

                // Primitive token (number, true, false, null, or invalid bareword)
                {
                    int startOffset = i;
                    int startLine = line;
                    int startCol = col;

                    while (i < source.Length)
                    {
                        int stop = source[i..].IndexOfAny(DelimiterOrSlashChars);
                        if (stop < 0)
                        {
                            col += source.Length - i;
                            i = source.Length;
                            break;
                        }

                        i += stop;
                        col += stop;
                        if (source[i] == '/')
                        {
                            if (i + 1 < source.Length && source[i + 1] is '/' or '*')
                                break;
                            i++;
                            col++;
                            continue;
                        }
                        break;
                    }

                    if (i == startOffset)
                    {
                        i++;
                        col++;
                    }

                    tokenBuffer.Add(new ScannedToken(TokenKind.Primitive, startLine, startCol, startOffset, i - startOffset));
                }
            }

            IReadOnlyList<JsoncCommentSpan> finalComments = comments is null ? [] : comments;

            if (diagnostics is { Count: > 0 })
            {
                return new JsoncParseResult(
                    Succeeded: false,
                    IsEmpty: false,
                    RootElement: null,
                    Diagnostics: diagnostics,
                    Comments: finalComments,
                    TopLevelPropertyLocations: JsoncParseResult.EmptyPropertyLocations,
                    TopLevelArrayElementLocations: []);
            }

            var tokens = tokenBuffer.AsSpan();
            if (tokens.IsEmpty)
                return JsoncParseResult.Empty(finalComments);

            // Identify legal trailing commas in place on the pooled token buffer (only when input contained '/' or ',').
            bool hasTrailingCommas = false;
            if (mayHaveCommentsOrTrailingCommas)
            {
                for (int t = 0; t < tokens.Length; t++)
                {
                    if (tokens[t].Kind != TokenKind.Comma)
                        continue;

                    bool hasPrevValue = t > 0 && tokens[t - 1].Kind is
                        TokenKind.String or TokenKind.Primitive or TokenKind.CloseBrace or TokenKind.CloseBracket;
                    bool nextClosesContainer = t + 1 < tokens.Length && tokens[t + 1].Kind is
                        TokenKind.CloseBrace or TokenKind.CloseBracket;

                    if (hasPrevValue && nextClosesContainer)
                    {
                        tokens[t] = tokens[t] with { Kind = TokenKind.TrailingComma };
                        hasTrailingCommas = true;
                    }
                }
            }

            // Collect top-level property and array element locations before handing off to JsonDocument.
            IReadOnlyDictionary<string, JsoncLocation> topLevelProps = JsoncParseResult.EmptyPropertyLocations;
            IReadOnlyList<JsoncLocation> topLevelArrayElements = [];
            CollectTopLevelLocations(source, tokens, ref topLevelProps, ref topLevelArrayElements);

            var options = new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = maxDepth,
            };

            // Fast path: zero comments and zero trailing commas -> parse directly from source memory without copying!
            bool needsStripping = comments is not null || hasTrailingCommas;
            try
            {
                ReadOnlyMemory<char> parseMemory;
                if (!needsStripping)
                {
                    parseMemory = bomOffset == 0 ? jsoncText.AsMemory() : jsoncText.AsMemory(bomOffset);
                }
                else
                {
                    rentedStripped = ArrayPool<char>.Shared.Rent(source.Length);
                    var bufSpan = rentedStripped.AsSpan(0, source.Length);
                    source.CopyTo(bufSpan);

                    if (comments is not null)
                    {
                        for (int cIdx = 0; cIdx < comments.Count; cIdx++)
                        {
                            var comment = comments[cIdx];
                            var loc = comment.Location;
                            var slice = bufSpan.Slice(loc.Offset, loc.Length);
                            if (comment.Kind == JsoncCommentKind.SingleLine)
                            {
                                slice.Fill(' ');
                            }
                            else
                            {
                                BlankPreservingLineBreaks(slice);
                            }
                        }
                    }

                    if (hasTrailingCommas)
                    {
                        for (int t = 0; t < tokens.Length; t++)
                        {
                            if (tokens[t].Kind == TokenKind.TrailingComma)
                                bufSpan[tokens[t].Offset] = ' ';
                        }
                    }

                    parseMemory = rentedStripped.AsMemory(0, source.Length);
                }

                using var document = JsonDocument.Parse(parseMemory, options);
                var root = document.RootElement.Clone();
                return new JsoncParseResult(
                    Succeeded: true,
                    IsEmpty: false,
                    RootElement: root,
                    Diagnostics: [],
                    Comments: finalComments,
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
                    Comments: finalComments,
                    TopLevelPropertyLocations: JsoncParseResult.EmptyPropertyLocations,
                    TopLevelArrayElementLocations: []);
            }
        }
        finally
        {
            if (rentedStripped is not null)
                ArrayPool<char>.Shared.Return(rentedStripped);
            tokenBuffer.Dispose();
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

    private static void BlankPreservingLineBreaks(Span<char> slice)
    {
        int pos = 0;
        while (pos < slice.Length)
        {
            int br = slice[pos..].IndexOfAny('\r', '\n');
            if (br < 0)
            {
                slice[pos..].Fill(' ');
                break;
            }
            if (br > 0)
                slice.Slice(pos, br).Fill(' ');
            pos += br + 1;
        }
    }

    private static void CollectTopLevelLocations(
        ReadOnlySpan<char> source,
        ReadOnlySpan<ScannedToken> tokens,
        ref IReadOnlyDictionary<string, JsoncLocation> topLevelProps,
        ref IReadOnlyList<JsoncLocation> topLevelArrayElements)
    {
        if (tokens.IsEmpty)
            return;

        if (tokens[0].Kind == TokenKind.OpenBrace)
        {
            Dictionary<string, JsoncLocation>? props = null;
            int depth = 0;
            for (int t = 0; t < tokens.Length; t++)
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
                    case TokenKind.String when depth == 1 && t + 1 < tokens.Length && tokens[t + 1].Kind == TokenKind.Colon:
                    {
                        var keyLiteral = source.Slice(tok.Offset, tok.Length);
                        if (TryDecodeJsonString(keyLiteral, out var decodedKey))
                        {
                            props ??= new Dictionary<string, JsoncLocation>(Math.Clamp(tokens.Length / 4, 4, 256), StringComparer.Ordinal);
                            props[decodedKey] = new JsoncLocation(tok.Line, tok.Column, tok.Offset, tok.Length);
                        }
                        break;
                    }
                }
            }

            if (props is not null)
                topLevelProps = props;
        }
        else if (tokens[0].Kind == TokenKind.OpenBracket)
        {
            List<JsoncLocation>? elements = null;
            int depth = 1;
            bool expectElement = true;
            for (int t = 1; t < tokens.Length; t++)
            {
                var tok = tokens[t];
                if (depth == 1)
                {
                    if (tok.Kind == TokenKind.CloseBracket)
                        break;
                    if (tok.Kind is TokenKind.Comma or TokenKind.TrailingComma)
                    {
                        expectElement = true;
                        continue;
                    }
                    if (expectElement)
                    {
                        (elements ??= [with(capacity: 8)]).Add(new JsoncLocation(tok.Line, tok.Column, tok.Offset, tok.Length));
                        expectElement = false;
                    }
                }

                if (tok.Kind is TokenKind.OpenBrace or TokenKind.OpenBracket)
                    depth++;
                else if (tok.Kind is TokenKind.CloseBrace or TokenKind.CloseBracket)
                    depth--;
            }

            if (elements is not null)
                topLevelArrayElements = elements;
        }
    }

    /// <summary>
    /// Reflection-free, AOT-safe RFC 8259 JSON string literal decoder with zero-overhead unescaped fast path.
    /// </summary>
    private static bool TryDecodeJsonString(ReadOnlySpan<char> jsonStringLiteral, out string value)
    {
        if (jsonStringLiteral.Length < 2 || jsonStringLiteral[0] != '"' || jsonStringLiteral[^1] != '"')
        {
            value = string.Empty;
            return false;
        }

        var inner = jsonStringLiteral[1..^1];
        if (inner.IsEmpty)
        {
            value = string.Empty;
            return true;
        }

        int firstBackslash = inner.IndexOf('\\');
        if (firstBackslash < 0)
        {
            value = inner.ToString();
            return true;
        }

        char[]? rented = inner.Length > 256 ? ArrayPool<char>.Shared.Rent(inner.Length) : null;
        Span<char> dest = rented is not null ? rented.AsSpan(0, inner.Length) : stackalloc char[inner.Length];
        try
        {
            inner[..firstBackslash].CopyTo(dest);
            int written = firstBackslash;
            int pos = firstBackslash;

            while (pos < inner.Length)
            {
                char ch = inner[pos++];
                if (ch != '\\')
                {
                    dest[written++] = ch;
                    continue;
                }

                if (pos >= inner.Length)
                {
                    value = string.Empty;
                    return false;
                }

                char esc = inner[pos++];
                switch (esc)
                {
                    case '"': dest[written++] = '"'; break;
                    case '\\': dest[written++] = '\\'; break;
                    case '/': dest[written++] = '/'; break;
                    case 'b': dest[written++] = '\b'; break;
                    case 'f': dest[written++] = '\f'; break;
                    case 'n': dest[written++] = '\n'; break;
                    case 'r': dest[written++] = '\r'; break;
                    case 't': dest[written++] = '\t'; break;
                    case 'u':
                        if (pos + 4 > inner.Length ||
                            !ushort.TryParse(inner.Slice(pos, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ushort codeUnit))
                        {
                            value = string.Empty;
                            return false;
                        }
                        dest[written++] = (char)codeUnit;
                        pos += 4;
                        break;
                    default:
                        value = string.Empty;
                        return false;
                }
            }

            value = new string(dest[..written]);
            return true;
        }
        finally
        {
            if (rented is not null)
                ArrayPool<char>.Shared.Return(rented);
        }
    }

    private static bool IsDepthError(ReadOnlySpan<ScannedToken> tokens, int maxDepth)
    {
        int depth = 0;
        for (int i = 0; i < tokens.Length; i++)
        {
            var kind = tokens[i].Kind;
            if (kind is TokenKind.OpenBrace or TokenKind.OpenBracket)
            {
                depth++;
                if (depth > maxDepth)
                    return true;
            }
            else if (kind is TokenKind.CloseBrace or TokenKind.CloseBracket)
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
        TrailingComma,
        String,
        Primitive,
    }

    private readonly record struct ScannedToken(TokenKind Kind, int Line, int Column, int Offset, int Length);

    private ref struct PooledTokenBuffer(int initialCapacity)
    {
        private ScannedToken[]? array = ArrayPool<ScannedToken>.Shared.Rent(initialCapacity);
        private int count = 0;

        public void Add(ScannedToken token)
        {
            var arr = array!;
            if ((uint)count >= (uint)arr.Length)
                arr = Grow(arr);

            arr[count++] = token;
        }

        public readonly Span<ScannedToken> AsSpan() =>
            array is not null ? array.AsSpan(0, count) : Span<ScannedToken>.Empty;

        public void Dispose()
        {
            if (array is not null)
            {
                ArrayPool<ScannedToken>.Shared.Return(array);
                array = null;
            }
        }

        private ScannedToken[] Grow(ScannedToken[] current)
        {
            var next = ArrayPool<ScannedToken>.Shared.Rent(current.Length * 2);
            current.AsSpan(0, count).CopyTo(next);
            ArrayPool<ScannedToken>.Shared.Return(current);
            array = next;
            return next;
        }
    }
}

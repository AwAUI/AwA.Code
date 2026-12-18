using System.Text;
using System.Text.Json;

namespace AwA.Code.Extensibility;

/// <summary>Zero-based line and UTF-16 character offset (same as <c>vscode.Position</c>).</summary>
public readonly record struct Position(int Line, int Character) : IComparable<Position>
{
    public int CompareTo(Position other) => Line != other.Line ? Line.CompareTo(other.Line) : Character.CompareTo(other.Character);
    public static bool operator <(Position a, Position b) => a.CompareTo(b) < 0;
    public static bool operator >(Position a, Position b) => a.CompareTo(b) > 0;
    public static bool operator <=(Position a, Position b) => a.CompareTo(b) <= 0;
    public static bool operator >=(Position a, Position b) => a.CompareTo(b) >= 0;
}

/// <summary>Zero-based, end-exclusive range (same as <c>vscode.Range</c>). Start is always before or equal to End.</summary>
public readonly record struct TextRange
{
    public TextRange(Position start, Position end)
    {
        if (end < start) (start, end) = (end, start);
        Start = start;
        End = end;
    }

    public TextRange(int startLine, int startCharacter, int endLine, int endCharacter)
        : this(new Position(startLine, startCharacter), new Position(endLine, endCharacter))
    {
    }

    public Position Start { get; }
    public Position End { get; }
    public bool IsEmpty => Start == End;
    public bool IsSingleLine => Start.Line == End.Line;
    public bool Contains(Position p) => p >= Start && p <= End;

    // Wire ranges are Monaco style: 1-based lines and columns.
    internal void WriteWire(Utf8JsonWriter w)
    {
        w.WriteStartObject();
        WriteWireProperties(w);
        w.WriteEndObject();
    }

    /// <summary>Writes the four range properties into the object being written (flattened ranges).</summary>
    internal void WriteWireProperties(Utf8JsonWriter w)
    {
        w.WriteNumber("startLineNumber", Start.Line + 1);
        w.WriteNumber("startColumn", Start.Character + 1);
        w.WriteNumber("endLineNumber", End.Line + 1);
        w.WriteNumber("endColumn", End.Character + 1);
    }

    internal static TextRange FromWire(JsonElement e) => new(
        e.GetProperty("startLineNumber").GetInt32() - 1,
        e.GetProperty("startColumn").GetInt32() - 1,
        e.GetProperty("endLineNumber").GetInt32() - 1,
        e.GetProperty("endColumn").GetInt32() - 1);
}

/// <summary>Selection with an anchor (where it started) and an active end (the cursor).</summary>
public readonly record struct Selection(Position Anchor, Position Active)
{
    public Selection(int anchorLine, int anchorCharacter, int activeLine, int activeCharacter)
        : this(new Position(anchorLine, anchorCharacter), new Position(activeLine, activeCharacter))
    {
    }

    public TextRange Range => new(Anchor, Active);
    public bool IsReversed => Active < Anchor;
    public bool IsEmpty => Anchor == Active;

    internal void WriteWire(Utf8JsonWriter w)
    {
        w.WriteStartObject();
        w.WriteNumber("selectionStartLineNumber", Anchor.Line + 1);
        w.WriteNumber("selectionStartColumn", Anchor.Character + 1);
        w.WriteNumber("positionLineNumber", Active.Line + 1);
        w.WriteNumber("positionColumn", Active.Character + 1);
        w.WriteEndObject();
    }

    internal static Selection FromWire(JsonElement e) => new(
        e.GetProperty("selectionStartLineNumber").GetInt32() - 1,
        e.GetProperty("selectionStartColumn").GetInt32() - 1,
        e.GetProperty("positionLineNumber").GetInt32() - 1,
        e.GetProperty("positionColumn").GetInt32() - 1);
}

public enum EndOfLine
{
    LF = 1,
    CRLF = 2,
}

/// <summary>One line of a <see cref="TextDocument"/> (without its line break).</summary>
public readonly record struct TextLine(int LineNumber, string Text)
{
    public TextRange Range => new(LineNumber, 0, LineNumber, Text.Length);
    public bool IsEmptyOrWhitespace => string.IsNullOrWhiteSpace(Text);
    public int FirstNonWhitespaceCharacterIndex
    {
        get
        {
            for (int i = 0; i < Text.Length; i++)
            {
                if (!char.IsWhiteSpace(Text[i]))
                    return i;
            }
            return Text.Length;
        }
    }
}

/// <summary>
/// A document mirrored from AwA.Code. The instance is updated in place on the extension thread as edits arrive;
/// <see cref="Version"/> increases with every change.
/// </summary>
public sealed class TextDocument
{
    private List<string> lines;

    internal TextDocument(Uri uri, string languageId, int version, List<string> lines, EndOfLine eol, bool isDirty, bool isReadOnly)
    {
        Uri = uri;
        LanguageId = languageId;
        Version = version;
        this.lines = lines.Count == 0 ? [""] : lines;
        EndOfLine = eol;
        IsDirty = isDirty;
        IsReadOnly = isReadOnly;
    }

    public Uri Uri { get; }
    public string FileName => Uri.IsFile ? Uri.LocalPath : Uri.AbsoluteUri;
    public string LanguageId { get; internal set; }
    public int Version { get; private set; }
    public bool IsDirty { get; internal set; }
    public bool IsReadOnly { get; }
    public bool IsClosed { get; internal set; }
    public EndOfLine EndOfLine { get; private set; }
    public int LineCount => lines.Count;

    public TextLine LineAt(int line)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(line);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(line, lines.Count);
        return new TextLine(line, lines[line]);
    }

    public TextLine LineAt(Position position) => LineAt(position.Line);

    /// <summary>Full text (or the text of <paramref name="range"/>) joined with the document's line break.</summary>
    public string GetText(TextRange? range = null)
    {
        string eol = EndOfLine == EndOfLine.CRLF ? "\r\n" : "\n";
        if (range is not { } r)
            return string.Join(eol, lines);

        var start = Validate(r.Start);
        var end = Validate(r.End);
        if (start.Line == end.Line)
            return lines[start.Line][start.Character..end.Character];

        var sb = new StringBuilder();
        sb.Append(lines[start.Line], start.Character, lines[start.Line].Length - start.Character);
        for (int i = start.Line + 1; i < end.Line; i++)
            sb.Append(eol).Append(lines[i]);
        sb.Append(eol).Append(lines[end.Line], 0, end.Character);
        return sb.ToString();
    }

    /// <summary>Clamps <paramref name="position"/> to the document.</summary>
    public Position Validate(Position position)
    {
        int line = Math.Clamp(position.Line, 0, lines.Count - 1);
        if (position.Line > line)
            return new Position(line, lines[line].Length);
        return new Position(line, Math.Clamp(position.Character, 0, lines[line].Length));
    }

    public TextRange Validate(TextRange range) => new(Validate(range.Start), Validate(range.End));

    /// <summary>Offset in <see cref="GetText"/> of <paramref name="position"/>.</summary>
    public int OffsetAt(Position position)
    {
        var p = Validate(position);
        int eolLength = EndOfLine == EndOfLine.CRLF ? 2 : 1;
        int offset = 0;
        for (int i = 0; i < p.Line; i++)
            offset += lines[i].Length + eolLength;
        return offset + p.Character;
    }

    public Position PositionAt(int offset)
    {
        int eolLength = EndOfLine == EndOfLine.CRLF ? 2 : 1;
        offset = Math.Max(0, offset);
        for (int i = 0; i < lines.Count; i++)
        {
            if (offset <= lines[i].Length)
                return new Position(i, offset);
            offset -= lines[i].Length + eolLength;
            if (offset < 0)
                return new Position(i, lines[i].Length);
        }
        return new Position(lines.Count - 1, lines[^1].Length);
    }

    /// <summary>Word range around <paramref name="position"/> (letters, digits and underscore).</summary>
    public TextRange? GetWordRangeAtPosition(Position position)
    {
        var p = Validate(position);
        var text = lines[p.Line];
        int start = p.Character, end = p.Character;
        while (start > 0 && IsWordChar(text[start - 1])) start--;
        while (end < text.Length && IsWordChar(text[end])) end++;
        return start == end ? null : new TextRange(p.Line, start, p.Line, end);

        static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';
    }

    // ---- mirror updates (extension thread) ----

    /// <summary>Applies one Monaco content change (ranges relative to the text after previous changes).</summary>
    internal void ApplyChange(TextRange range, string text)
    {
        var start = Validate(range.Start);
        var end = Validate(range.End);
        string prefix = lines[start.Line][..start.Character];
        string suffix = lines[end.Line][end.Character..];
        var inserted = SplitLines(text);
        inserted[0] = prefix + inserted[0];
        inserted[^1] += suffix;
        lines.RemoveRange(start.Line, end.Line - start.Line + 1);
        lines.InsertRange(start.Line, inserted);
    }

    internal void SetVersion(int version) => Version = version;

    internal void SetEndOfLine(EndOfLine eol) => EndOfLine = eol;

    internal static List<string> SplitLines(string text)
    {
        var result = new List<string>();
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                int end = i > start && text[i - 1] == '\r' ? i - 1 : i;
                result.Add(text[start..end]);
                start = i + 1;
            }
        }
        result.Add(text[start..]);
        return result;
    }
}

/// <summary>One change of a <see cref="TextDocumentChangeEvent"/>; <see cref="TextDocumentContentChange.Range"/> is relative to the previous text.</summary>
public readonly record struct TextDocumentContentChange(TextRange Range, int RangeOffset, int RangeLength, string Text);

public sealed record TextDocumentChangeEvent(TextDocument Document, IReadOnlyList<TextDocumentContentChange> ContentChanges, bool IsUndoing, bool IsRedoing);

/// <summary>A visible editor of AwA.Code showing a <see cref="TextDocument"/>.</summary>
public sealed class TextEditor
{
    private readonly NativeHostRuntime runtime;

    internal TextEditor(NativeHostRuntime runtime, string id, TextDocument document, IReadOnlyList<Selection> selections, int? viewColumn)
    {
        this.runtime = runtime;
        Id = id;
        Document = document;
        Selections = selections;
        ViewColumn = viewColumn;
    }

    /// <summary>AwA.Code editor id (stable while the tab stays open).</summary>
    public string Id { get; }
    public TextDocument Document { get; }
    public IReadOnlyList<Selection> Selections { get; internal set; }
    public Selection Selection => Selections.Count > 0 ? Selections[0] : default;
    public int? ViewColumn { get; internal set; }

    /// <summary>Applies edits to this editor's document as one undo step. Returns false when AwA.Code rejected them.</summary>
    public async Task<bool> EditAsync(Action<TextEditorEdit> build, CancellationToken cancellation = default)
    {
        var edit = new TextEditorEdit();
        build(edit);
        var result = await runtime.Connection.InvokeCallbackAsync("applyTextEditorEdits", w =>
        {
            w.WriteString("editorId", Id);
            w.WriteString("documentUri", Document.Uri.AbsoluteUri);
            w.WriteNumber("documentVersionId", Document.Version);
            w.WriteStartArray("edits");
            foreach (var (range, text) in edit.Edits)
            {
                w.WriteStartObject();
                w.WritePropertyName("range");
                range.WriteWire(w);
                w.WriteString("text", text);
                w.WriteBoolean("forceMoveMarkers", false);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteBoolean("undoStopBefore", true);
            w.WriteBoolean("undoStopAfter", true);
            if (edit.NewEndOfLine is { } eol)
                w.WriteString("setEndOfLine", eol == EndOfLine.CRLF ? "crlf" : "lf");
            else
                w.WriteNull("setEndOfLine");
        }, cancellation).ConfigureAwait(false);
        return result.TryGetProperty("applied", out var applied) && applied.ValueKind == JsonValueKind.True;
    }

    /// <summary>Moves the cursor(s) of this editor.</summary>
    public async Task SetSelectionsAsync(IReadOnlyList<Selection> selections, CancellationToken cancellation = default)
    {
        await runtime.Connection.InvokeCallbackAsync("setSelections", w =>
        {
            w.WriteString("editorId", Id);
            w.WriteString("documentUri", Document.Uri.AbsoluteUri);
            w.WriteStartArray("selections");
            foreach (var s in selections) s.WriteWire(w);
            w.WriteEndArray();
        }, cancellation).ConfigureAwait(false);
        Selections = selections;
    }
}

/// <summary>Edit builder for <see cref="TextEditor.EditAsync"/>.</summary>
public sealed class TextEditorEdit
{
    internal List<(TextRange Range, string Text)> Edits { get; } = [];
    internal EndOfLine? NewEndOfLine { get; private set; }

    public void Replace(TextRange range, string text) => Edits.Add((range, text));
    public void Insert(Position position, string text) => Edits.Add((new TextRange(position, position), text));
    public void Delete(TextRange range) => Edits.Add((range, ""));
    public void SetEndOfLine(EndOfLine eol) => NewEndOfLine = eol;
}

/// <summary>Text edits across documents, applied atomically by <see cref="ExtensionWorkspace.ApplyEditAsync"/>.</summary>
public sealed class WorkspaceEdit
{
    internal List<(Uri Uri, TextRange Range, string Text)> Edits { get; } = [];

    public int Count => Edits.Count;
    public void Replace(Uri uri, TextRange range, string text) => Edits.Add((uri, range, text));
    public void Insert(Uri uri, Position position, string text) => Edits.Add((uri, new TextRange(position, position), text));
    public void Delete(Uri uri, TextRange range) => Edits.Add((uri, range, ""));
}

public sealed record ShowTextDocumentOptions
{
    /// <summary>1-based editor column; null opens in the active group.</summary>
    public int? ViewColumn { get; init; }
    public bool PreserveFocus { get; init; }
    public bool? Preview { get; init; }
    public TextRange? Selection { get; init; }
}

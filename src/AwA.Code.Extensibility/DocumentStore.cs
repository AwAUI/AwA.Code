using System.Text.Json;

namespace AwA.Code.Extensibility;

/// <summary>
/// Mirror of the documents and editors AwA.Code syncs into this host (<c>documentSync</c> = <c>selector</c> or
/// <c>all</c>). Mutated only on the extension thread, so extension code reads it without locking.
/// </summary>
internal sealed class DocumentStore(NativeHostRuntime runtime)
{
    private readonly Dictionary<string, TextDocument> documents = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextEditor> editors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<TaskCompletionSource<TextDocument>>> waiters = new(StringComparer.Ordinal);
    private string? activeEditorId;

    public IReadOnlyList<TextDocument> Documents => [.. documents.Values];
    public IReadOnlyList<TextEditor> Editors => [.. editors.Values];
    public TextEditor? ActiveEditor => activeEditorId is not null && editors.TryGetValue(activeEditorId, out var e) ? e : null;

    public event Action<TextDocument>? DocumentOpened;
    public event Action<TextDocument>? DocumentClosed;
    public event Action<TextDocumentChangeEvent>? DocumentChanged;
    public event Action<TextDocument>? DocumentSaved;
    public event Action<TextEditor?>? ActiveEditorChanged;
    public event Action<IReadOnlyList<TextEditor>>? VisibleEditorsChanged;
    public event Action<TextEditor>? SelectionChanged;

    public TextDocument? Find(Uri uri) => documents.GetValueOrDefault(Key(uri));

    /// <summary>Completes when <paramref name="uri"/> is mirrored (AwA.Code syncs it before answering openDocument).</summary>
    public Task<TextDocument> WaitForDocumentAsync(Uri uri)
    {
        if (Find(uri) is { } existing)
            return Task.FromResult(existing);
        var tcs = new TaskCompletionSource<TextDocument>(TaskCreationOptions.RunContinuationsAsynchronously);
        var key = Key(uri);
        if (!waiters.TryGetValue(key, out var list))
            waiters[key] = list = [];
        list.Add(tcs);
        return tcs.Task;
    }

    // ---- protocol handlers (extension thread) ----

    public void ApplyDelta(JsonElement p)
    {
        bool editorsChanged = false;

        if (p.TryGetProperty("removedEditors", out var removedEditors) && removedEditors.ValueKind == JsonValueKind.Array)
        {
            foreach (var id in removedEditors.EnumerateArray())
                editorsChanged |= id.GetString() is { } editorId && editors.Remove(editorId);
        }

        if (p.TryGetProperty("removedDocuments", out var removedDocs) && removedDocs.ValueKind == JsonValueKind.Array)
        {
            foreach (var u in removedDocs.EnumerateArray())
            {
                if (u.GetString() is { } uri && documents.Remove(Key(uri), out var doc))
                {
                    doc.IsClosed = true;
                    editorsChanged |= DropEditorsOf(doc);
                    Raise(DocumentClosed, doc);
                }
            }
        }

        if (p.TryGetProperty("addedDocuments", out var addedDocs) && addedDocs.ValueKind == JsonValueKind.Array)
        {
            foreach (var d in addedDocs.EnumerateArray())
            {
                var uri = new Uri(d.GetProperty("uri").GetString()!);
                var doc = new TextDocument(
                    uri,
                    ReadString(d, "languageId") ?? "plaintext",
                    d.TryGetProperty("versionId", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 1,
                    ReadLines(d),
                    ParseEol(d),
                    d.TryGetProperty("isDirty", out var dirty) && dirty.ValueKind == JsonValueKind.True,
                    d.TryGetProperty("isReadonly", out var ro) && ro.ValueKind == JsonValueKind.True);
                documents[Key(uri)] = doc;
                Raise(DocumentOpened, doc);
                if (waiters.Remove(Key(uri), out var pending))
                {
                    foreach (var w in pending)
                        w.TrySetResult(doc);
                }
            }
        }

        if (p.TryGetProperty("addedEditors", out var addedEditors) && addedEditors.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in addedEditors.EnumerateArray())
            {
                var id = ReadString(e, "id");
                var docUri = ReadString(e, "documentUri");
                if (id is null || docUri is null || Find(new Uri(docUri)) is not { } doc)
                    continue;
                editors[id] = new TextEditor(runtime, id, doc, ReadSelections(e, "selections") ?? [],
                    e.TryGetProperty("viewColumn", out var vc) && vc.ValueKind == JsonValueKind.Number ? vc.GetInt32() : null);
                editorsChanged = true;
            }
        }

        if (p.TryGetProperty("hasNewActiveEditor", out var hasActive) && hasActive.ValueKind == JsonValueKind.True)
        {
            var newActive = ReadString(p, "newActiveEditor");
            if (!string.Equals(newActive, activeEditorId, StringComparison.Ordinal))
            {
                activeEditorId = newActive;
                Raise(ActiveEditorChanged, ActiveEditor);
            }
        }
        else if (activeEditorId is not null && !editors.ContainsKey(activeEditorId))
        {
            activeEditorId = null;
            Raise(ActiveEditorChanged, null);
        }

        if (editorsChanged)
            Raise(VisibleEditorsChanged, Editors);
    }

    public void ApplyOpen(JsonElement p)
    {
        // Legacy single-document open: same shape as an addedDocuments item.
        using var doc = JsonDocument.Parse($"{{\"addedDocuments\":[{p.GetRawText()}]}}");
        ApplyDelta(doc.RootElement);
    }

    public void ApplyClose(JsonElement p)
    {
        if (ReadString(p, "uri") is { } uri && documents.Remove(Key(uri), out var doc))
        {
            doc.IsClosed = true;
            bool editorsChanged = DropEditorsOf(doc);
            Raise(DocumentClosed, doc);
            if (activeEditorId is not null && !editors.ContainsKey(activeEditorId))
            {
                activeEditorId = null;
                Raise(ActiveEditorChanged, null);
            }
            if (editorsChanged)
                Raise(VisibleEditorsChanged, Editors);
        }
    }

    /// <summary>Removes editors still showing a closed document (the host normally removes them in the same delta).</summary>
    private bool DropEditorsOf(TextDocument doc)
    {
        List<string>? stale = null;
        foreach (var (id, editor) in editors)
        {
            if (ReferenceEquals(editor.Document, doc))
                (stale ??= []).Add(id);
        }
        if (stale is null)
            return false;
        foreach (var id in stale)
            editors.Remove(id);
        return true;
    }

    public void ApplyChange(JsonElement p)
    {
        if (ReadString(p, "uri") is not { } uri || !documents.TryGetValue(Key(uri), out var doc))
            return;

        var changes = new List<TextDocumentContentChange>();
        if (p.TryGetProperty("changes", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in arr.EnumerateArray())
            {
                var range = TextRange.FromWire(c.GetProperty("range"));
                var text = ReadString(c, "text") ?? "";
                doc.ApplyChange(range, text);
                changes.Add(new TextDocumentContentChange(
                    range,
                    c.TryGetProperty("rangeOffset", out var ro) && ro.ValueKind == JsonValueKind.Number ? ro.GetInt32() : 0,
                    c.TryGetProperty("rangeLength", out var rl) && rl.ValueKind == JsonValueKind.Number ? rl.GetInt32() : 0,
                    text));
            }
        }

        if (p.TryGetProperty("versionId", out var v) && v.ValueKind == JsonValueKind.Number)
            doc.SetVersion(v.GetInt32());
        if (p.TryGetProperty("eol", out var eolEl) && eolEl.ValueKind == JsonValueKind.String)
            doc.SetEndOfLine(ParseEolValue(eolEl.GetString()));
        doc.IsDirty = p.TryGetProperty("isDirty", out var dirty) && dirty.ValueKind == JsonValueKind.True;

        Raise(DocumentChanged, new TextDocumentChangeEvent(
            doc,
            changes,
            p.TryGetProperty("isUndoing", out var u) && u.ValueKind == JsonValueKind.True,
            p.TryGetProperty("isRedoing", out var r) && r.ValueKind == JsonValueKind.True));
    }

    public void ApplySaved(JsonElement p)
    {
        if (ReadString(p, "uri") is not { } uri || !documents.TryGetValue(Key(uri), out var doc))
            return;
        doc.IsDirty = p.TryGetProperty("isDirty", out var dirty) && dirty.ValueKind == JsonValueKind.True;
        Raise(DocumentSaved, doc);
    }

    public void ApplyEditorProperties(JsonElement p)
    {
        if (ReadString(p, "editorId") is not { } id || !editors.TryGetValue(id, out var editor))
            return;
        if (ReadSelections(p, "selections") is { } selections)
        {
            editor.Selections = selections;
            Raise(SelectionChanged, editor);
        }
    }

    public void ApplyEditorPositions(JsonElement p)
    {
        if (!p.TryGetProperty("positions", out var positions) || positions.ValueKind != JsonValueKind.Object)
            return;
        foreach (var prop in positions.EnumerateObject())
        {
            if (editors.TryGetValue(prop.Name, out var editor) && prop.Value.ValueKind == JsonValueKind.Number)
                editor.ViewColumn = prop.Value.GetInt32();
        }
    }

    // ---- helpers ----

    private static string Key(Uri uri) => Key(uri.AbsoluteUri);

    // AwA.Code canonicalizes file URIs; compare case-insensitively on case-insensitive file systems.
    private static string Key(string uri) =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? uri.ToLowerInvariant() : uri;

    private static List<string> ReadLines(JsonElement d)
    {
        var lines = new List<string>();
        if (d.TryGetProperty("lines", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var l in arr.EnumerateArray())
                lines.Add(l.GetString() ?? "");
        }
        else if (ReadString(d, "text") is { } text)
        {
            lines = TextDocument.SplitLines(text);
        }
        return lines;
    }

    private static EndOfLine ParseEol(JsonElement d) =>
        d.TryGetProperty("eol", out var e) && e.ValueKind == JsonValueKind.String ? ParseEolValue(e.GetString()) : EndOfLine.LF;

    private static EndOfLine ParseEolValue(string? value) =>
        value is "\r\n" or "crlf" or "CRLF" ? EndOfLine.CRLF : EndOfLine.LF;

    private static IReadOnlyList<Selection>? ReadSelections(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return null;
        var list = new List<Selection>();
        foreach (var s in arr.EnumerateArray())
            list.Add(Selection.FromWire(s));
        return list;
    }

    private static string? ReadString(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static void Raise<T>(Action<T>? handler, T arg)
    {
        if (handler is null)
            return;
        foreach (var d in handler.GetInvocationList())
        {
            try
            {
                ((Action<T>)d)(arg);
            }
            catch (Exception ex)
            {
                HostConnection.Log($"Document event handler failed: {ex}");
            }
        }
    }
}

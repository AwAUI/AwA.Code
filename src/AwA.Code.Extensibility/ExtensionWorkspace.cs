using System.Text.Json;

namespace AwA.Code.Extensibility;

public sealed record WorkspaceFolder(Uri Uri, string Name, int Index);

/// <summary>Workspace folders, Workspace Trust and layered configuration as mirrored from AwA.Code.</summary>
public sealed class ExtensionWorkspace
{
    private readonly Lock gate = new();
    private readonly NativeHostRuntime runtime;
    private IReadOnlyList<WorkspaceFolder> folders = [];
    private JsonElement[] layers = [];

    internal ExtensionWorkspace(NativeHostRuntime runtime) => this.runtime = runtime;

    /// <summary>Documents mirrored into this extension (see <c>awa.nativeMain.documentSync</c>).</summary>
    public IReadOnlyList<TextDocument> TextDocuments => runtime.Documents.Documents;

    public event Action<TextDocument>? DidOpenTextDocument
    {
        add => runtime.Documents.DocumentOpened += value;
        remove => runtime.Documents.DocumentOpened -= value;
    }

    public event Action<TextDocument>? DidCloseTextDocument
    {
        add => runtime.Documents.DocumentClosed += value;
        remove => runtime.Documents.DocumentClosed -= value;
    }

    public event Action<TextDocumentChangeEvent>? DidChangeTextDocument
    {
        add => runtime.Documents.DocumentChanged += value;
        remove => runtime.Documents.DocumentChanged -= value;
    }

    public event Action<TextDocument>? DidSaveTextDocument
    {
        add => runtime.Documents.DocumentSaved += value;
        remove => runtime.Documents.DocumentSaved -= value;
    }

    /// <summary>
    /// Opens (or returns the already mirrored) document for <paramref name="uri"/> without showing it.
    /// AwA.Code mirrors explicitly opened documents even when they do not match the extension's selector.
    /// </summary>
    public async Task<TextDocument> OpenTextDocumentAsync(Uri uri, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (runtime.Documents.Find(uri) is { } existing)
            return existing;

        var result = await runtime.Connection.InvokeCallbackAsync("openDocument", w =>
        {
            w.WriteString("uri", uri.AbsoluteUri);
            w.WriteNull("encoding");
        }, cancellation).ConfigureAwait(false);

        if (result.TryGetProperty("rejectionReason", out var reason) && reason.ValueKind == JsonValueKind.String)
            throw new InvalidOperationException(reason.GetString());

        var resolved = result.TryGetProperty("uri", out var u) && u.ValueKind == JsonValueKind.String ? new Uri(u.GetString()!) : uri;
        return await runtime.Documents.WaitForDocumentAsync(resolved).WaitAsync(TimeSpan.FromSeconds(10), cancellation).ConfigureAwait(false);
    }

    public Task<TextDocument> OpenTextDocumentAsync(string path, CancellationToken cancellation = default) =>
        OpenTextDocumentAsync(new Uri(Path.GetFullPath(path)), cancellation);

    /// <summary>Applies <paramref name="edit"/> as one undoable transaction. Returns false when AwA.Code rejected it.</summary>
    public async Task<bool> ApplyEditAsync(WorkspaceEdit edit, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(edit);
        if (edit.Count == 0)
            return true;

        var result = await runtime.Connection.InvokeCallbackAsync("applyWorkspaceEdit", w =>
        {
            w.WriteStartArray("textEdits");
            foreach (var (uri, range, text) in edit.Edits)
            {
                w.WriteStartObject();
                w.WriteString("uri", uri.AbsoluteUri);
                w.WritePropertyName("range");
                range.WriteWire(w);
                w.WriteString("text", text);
                if (runtime.Documents.Find(uri) is { } doc)
                    w.WriteNumber("versionId", doc.Version);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteStartArray("unsupportedOperations");
            w.WriteEndArray();
            w.WriteBoolean("isRefactoring", false);
        }, cancellation).ConfigureAwait(false);

        return result.TryGetProperty("applied", out var applied) && applied.ValueKind == JsonValueKind.True;
    }

    /// <summary>Saves an open document. Returns false when it was not saved.</summary>
    public async Task<bool> SaveAsync(Uri uri, CancellationToken cancellation = default)
    {
        var result = await runtime.Connection.InvokeCallbackAsync("saveDocument", w => w.WriteString("uri", uri.AbsoluteUri), cancellation)
            .ConfigureAwait(false);
        return result.TryGetProperty("saved", out var saved) && saved.ValueKind == JsonValueKind.True;
    }

    public IReadOnlyList<WorkspaceFolder> Folders
    {
        get { lock (gate) return folders; }
    }

    public bool IsTrusted { get; private set; }

    /// <summary>Raised on the extension thread when the user grants Workspace Trust.</summary>
    public event Action? TrustGranted;

    /// <summary>Raised on the extension thread after AwA.Code pushes a configuration change.</summary>
    public event Action? ConfigurationChanged;

    /// <summary>Raised on the extension thread after AwA.Code updates the mounted workspace folders.</summary>
    public event Action<IReadOnlyList<WorkspaceFolder>>? WorkspaceFoldersChanged;

    /// <summary>
    /// Reads a setting by full key (e.g. <c>editor.fontSize</c>). Layers are resolved workspace → user → defaults;
    /// each layer may store keys flat (<c>"editor.fontSize"</c>) or nested (<c>{ "editor": { "fontSize": … } }</c>).
    /// </summary>
    public bool TryGetSetting(string key, out JsonElement value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        JsonElement[] snapshot;
        lock (gate) snapshot = layers;
        for (int i = snapshot.Length - 1; i >= 0; i--)
        {
            if (TryLookup(snapshot[i], key, out value))
                return true;
        }
        value = default;
        return false;
    }

    public string? GetString(string key, string? fallback = null) =>
        TryGetSetting(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : fallback;

    public bool GetBoolean(string key, bool fallback = false) =>
        TryGetSetting(key, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : fallback;

    public double GetNumber(string key, double fallback = 0) =>
        TryGetSetting(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : fallback;

    internal void ApplyInitialize(JsonElement initParams)
    {
        IsTrusted = initParams.TryGetProperty("isWorkspaceTrusted", out var t) && t.ValueKind == JsonValueKind.True;

        var list = new List<WorkspaceFolder>();
        if (initParams.TryGetProperty("workspaceFolders", out var wf) && wf.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in wf.EnumerateArray())
            {
                if (f.TryGetProperty("uri", out var u) && Uri.TryCreate(u.GetString(), UriKind.Absolute, out var uri))
                {
                    string name = f.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                        ? n.GetString() ?? ""
                        : Path.GetFileName(uri.LocalPath.TrimEnd('/', '\\'));
                    int index = f.TryGetProperty("index", out var ix) && ix.ValueKind == JsonValueKind.Number ? ix.GetInt32() : list.Count;
                    list.Add(new WorkspaceFolder(uri, name, index));
                }
            }
        }
        else if (initParams.TryGetProperty("workspaceFolder", out var single) && single.ValueKind == JsonValueKind.String &&
                 single.GetString() is { Length: > 0 } path)
        {
            list.Add(new WorkspaceFolder(new Uri(Path.GetFullPath(path)), Path.GetFileName(path.TrimEnd('/', '\\')), 0));
        }

        lock (gate) folders = list;

        if (initParams.TryGetProperty("initialConfiguration", out var cfg))
            ApplyConfigurationSnapshot(cfg);
    }

    internal void ApplyConfigurationSnapshot(JsonElement snapshot)
    {
        if (snapshot.ValueKind != JsonValueKind.Object)
            return;

        var next = new List<JsonElement>(3);
        foreach (var layerName in (ReadOnlySpan<string>)["defaults", "userLocal", "workspace"])
        {
            if (snapshot.TryGetProperty(layerName, out var layer) && layer.ValueKind == JsonValueKind.Object &&
                layer.TryGetProperty("values", out var values) && values.ValueKind == JsonValueKind.Object)
            {
                next.Add(values.Clone());
            }
        }
        lock (gate) layers = [.. next];
    }

    internal void ApplyWorkspaceFolders(JsonElement paramsEl)
    {
        var list = new List<WorkspaceFolder>();
        if (paramsEl.ValueKind == JsonValueKind.Object &&
            paramsEl.TryGetProperty("workspaceFolders", out var wf) &&
            wf.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in wf.EnumerateArray())
            {
                if (f.TryGetProperty("uri", out var u) && Uri.TryCreate(u.GetString(), UriKind.Absolute, out var uri))
                {
                    string name = f.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                        ? n.GetString() ?? ""
                        : Path.GetFileName(uri.LocalPath.TrimEnd('/', '\\'));
                    int index = f.TryGetProperty("index", out var ix) && ix.ValueKind == JsonValueKind.Number ? ix.GetInt32() : list.Count;
                    list.Add(new WorkspaceFolder(uri, name, index));
                }
            }
        }

        lock (gate) folders = list;
    }

    internal void RaiseWorkspaceFoldersChanged()
    {
        IReadOnlyList<WorkspaceFolder> snapshot;
        lock (gate) snapshot = folders;
        WorkspaceFoldersChanged?.Invoke(snapshot);
    }

    internal void RaiseConfigurationChanged() => ConfigurationChanged?.Invoke();

    internal void GrantTrust()
    {
        if (IsTrusted) return;
        IsTrusted = true;
        TrustGranted?.Invoke();
    }

    private static bool TryLookup(JsonElement layer, string key, out JsonElement value)
    {
        if (layer.TryGetProperty(key, out value))
            return true;

        var current = layer;
        foreach (var segment in key.Split('.'))
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out current))
            {
                value = default;
                return false;
            }
        }
        value = current;
        return true;
    }
}

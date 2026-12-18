using System.Text.Json;

namespace AwA.Code.Extensibility;

public sealed record WorkspaceFolder(Uri Uri, string Name, int Index);

/// <summary>Workspace folders, Workspace Trust and layered configuration as mirrored from AwA.Code.</summary>
public sealed class ExtensionWorkspace
{
    private readonly Lock gate = new();
    private IReadOnlyList<WorkspaceFolder> folders = [];
    private JsonElement[] layers = [];

    internal ExtensionWorkspace()
    {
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

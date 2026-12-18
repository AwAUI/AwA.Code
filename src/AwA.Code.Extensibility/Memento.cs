using System.Text.Json;
using System.Text.Json.Nodes;

namespace AwA.Code.Extensibility;

/// <summary>
/// Persistent key/value state (<c>ExtensionContext.globalState</c> / <c>workspaceState</c>). Values are JSON;
/// updates are written to <c>state.json</c> under the extension's global storage directory.
/// </summary>
public sealed class Memento
{
    private readonly StateFile file;
    private readonly string scope;

    internal Memento(StateFile file, string scope)
    {
        this.file = file;
        this.scope = scope;
    }

    public IReadOnlyList<string> Keys => file.Keys(scope);

    /// <summary>A copy of the stored value, or null when absent.</summary>
    public JsonNode? Get(string key) => file.Get(scope, key);

    public string? GetString(string key, string? fallback = null) =>
        Element(key) is { ValueKind: JsonValueKind.String } e ? e.GetString() : fallback;

    public bool GetBoolean(string key, bool fallback = false) => Element(key) switch
    {
        { ValueKind: JsonValueKind.True } => true,
        { ValueKind: JsonValueKind.False } => false,
        _ => fallback,
    };

    public double GetNumber(string key, double fallback = 0) =>
        Element(key) is { ValueKind: JsonValueKind.Number } e && e.TryGetDouble(out var d) ? d : fallback;

    // Values set in-process are CLR-backed JsonValues (e.g. from an int), while values loaded from disk are
    // element-backed; round-tripping through a JsonElement reads both kinds the same way.
    private JsonElement? Element(string key)
    {
        if (Get(key) is not JsonValue v)
            return null;
        using var doc = JsonDocument.Parse(v.ToJsonString());
        return doc.RootElement.Clone();
    }

    /// <summary>Stores <paramref name="value"/> (null removes the key) and persists the state file.</summary>
    public Task UpdateAsync(string key, JsonNode? value) => file.UpdateAsync(scope, key, value);
}

/// <summary>One JSON file holding the global scope and one scope per workspace folder.</summary>
internal sealed class StateFile
{
    private readonly string? path;
    private readonly Lock gate = new();
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private JsonObject? root;

    public StateFile(string? directory) =>
        path = string.IsNullOrEmpty(directory) ? null : Path.Combine(directory, "state.json");

    public IReadOnlyList<string> Keys(string scope)
    {
        lock (gate)
            return Scope(scope, create: false) is { } obj ? [.. obj.Select(static p => p.Key)] : [];
    }

    public JsonNode? Get(string scope, string key)
    {
        lock (gate)
            return Scope(scope, create: false)?[key]?.DeepClone();
    }

    public async Task UpdateAsync(string scope, string key, JsonNode? value)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        string snapshot;
        lock (gate)
        {
            var obj = Scope(scope, create: true)!;
            if (value is null) obj.Remove(key);
            else obj[key] = value.DeepClone();
            snapshot = root!.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }

        if (path is null)
            return;

        await writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            await File.WriteAllTextAsync(temp, snapshot).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            writeGate.Release();
        }
    }

    private JsonObject? Scope(string scope, bool create)
    {
        root ??= Load();
        if (root[scope] is JsonObject existing)
            return existing;
        if (!create)
            return null;
        var created = new JsonObject();
        root[scope] = created;
        return created;
    }

    private JsonObject Load()
    {
        if (path is null || !File.Exists(path))
            return [];
        try
        {
            return JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? [];
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            HostConnection.Log($"Ignoring unreadable state file {path}: {ex.Message}");
            return [];
        }
    }
}

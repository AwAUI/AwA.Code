using System.Text.Json.Nodes;

namespace AwA.Code.Extensibility;

/// <summary>
/// Supplies debug configurations of one debug type (<c>vscode.DebugConfigurationProvider</c>). Registering a provider
/// advertises the type to AwA.Code; the workbench's DAP engine runs the sessions.
/// </summary>
public abstract class DebugConfigurationProvider
{
    /// <summary>Initial configurations for <c>launch.json</c>.</summary>
    public virtual Task<IReadOnlyList<JsonObject>> ProvideDebugConfigurationsAsync(WorkspaceFolder? folder, CancellationToken cancellation) =>
        Task.FromResult<IReadOnlyList<JsonObject>>([]);

    /// <summary>Fills in a configuration before it starts; return null to cancel the launch.</summary>
    public virtual Task<JsonObject?> ResolveDebugConfigurationAsync(WorkspaceFolder? folder, JsonObject configuration, CancellationToken cancellation) =>
        Task.FromResult<JsonObject?>(configuration);
}

/// <summary><c>vscode.debug</c> subset: provider registration, start/stop and the debug console.</summary>
public sealed class ExtensionDebug
{
    private readonly NativeHostRuntime runtime;
    private readonly Dictionary<string, List<DebugConfigurationProvider>> providers = new(StringComparer.Ordinal);
    private readonly Lock gate = new();

    internal ExtensionDebug(NativeHostRuntime runtime) => this.runtime = runtime;

    public IDisposable RegisterDebugConfigurationProvider(string debugType, DebugConfigurationProvider provider)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(debugType);
        ArgumentNullException.ThrowIfNull(provider);
        string[] types;
        lock (gate)
        {
            if (!providers.TryGetValue(debugType, out var list))
                providers[debugType] = list = [];
            list.Add(provider);
            types = [.. providers.Keys];
        }
        _ = runtime.Connection.SendEventAsync("debugTypesRegistered", w =>
        {
            w.WriteStartArray("debugTypes");
            foreach (var t in types) w.WriteStringValue(t);
            w.WriteEndArray();
        });
        return new Disposable(() =>
        {
            lock (gate)
            {
                if (providers.TryGetValue(debugType, out var list))
                    list.Remove(provider);
            }
        });
    }

    /// <summary>
    /// Starts a debug session from a complete configuration (<c>type</c>, <c>request</c>, <c>name</c>, …).
    /// Returns once AwA.Code accepted the request; the session itself runs in the workbench.
    /// </summary>
    public async Task<bool> StartDebuggingAsync(JsonObject configuration, WorkspaceFolder? folder = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        folder ??= runtime.Workspace.Folders.FirstOrDefault();
        string json = configuration.ToJsonString();
        string? name = configuration["name"]?.GetValueKind() == System.Text.Json.JsonValueKind.String ? configuration["name"]!.GetValue<string>() : null;
        await runtime.Connection.SendEventAsync("debugStartRequested", w =>
        {
            ExtensionWindow.WriteNullable(w, "folderUri", folder?.Uri.AbsoluteUri);
            ExtensionWindow.WriteNullable(w, "name", name);
            w.WriteString("configJson", json);
        }).ConfigureAwait(false);
        return true;
    }

    /// <summary>Starts the <c>launch.json</c> configuration called <paramref name="name"/>.</summary>
    public async Task<bool> StartDebuggingAsync(string name, WorkspaceFolder? folder = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        folder ??= runtime.Workspace.Folders.FirstOrDefault();
        await runtime.Connection.SendEventAsync("debugStartRequested", w =>
        {
            ExtensionWindow.WriteNullable(w, "folderUri", folder?.Uri.AbsoluteUri);
            w.WriteString("name", name);
            w.WriteNull("configJson");
        }).ConfigureAwait(false);
        return true;
    }

    /// <summary>Stops the session <paramref name="sessionId"/>, or every session when null.</summary>
    public Task StopDebuggingAsync(string? sessionId = null) =>
        runtime.Connection.SendEventAsync("debugStopRequested", w => ExtensionWindow.WriteNullable(w, "sessionId", sessionId));

    public void AppendToDebugConsole(string value) =>
        _ = runtime.Connection.SendEventAsync("debugConsoleAppend", w => w.WriteString("value", value ?? ""));

    public void AppendLineToDebugConsole(string value) => AppendToDebugConsole((value ?? "") + "\n");
}

public sealed record TerminalOptions(string? Name = null)
{
    public string? Cwd { get; init; }
    public string? ShellPath { get; init; }
    public IReadOnlyList<string>? ShellArgs { get; init; }
    public IReadOnlyDictionary<string, string?>? Env { get; init; }
}

/// <summary>An integrated terminal created by the extension (<c>vscode.Terminal</c> subset).</summary>
public sealed class Terminal : IDisposable
{
    private static int s_counter;
    private readonly NativeHostRuntime runtime;
    private bool disposed;

    internal Terminal(NativeHostRuntime runtime, TerminalOptions options)
    {
        this.runtime = runtime;
        Id = $"native:{runtime.ExtensionId}:{Interlocked.Increment(ref s_counter)}";
        Name = options.Name ?? runtime.DisplayName;
        _ = runtime.Connection.SendEventAsync("terminalCreated", w =>
        {
            w.WriteString("id", Id);
            w.WriteString("name", Name);
            ExtensionWindow.WriteNullable(w, "cwd", options.Cwd);
            ExtensionWindow.WriteNullable(w, "shellPath", options.ShellPath);
            w.WriteStartArray("shellArgs");
            foreach (var arg in options.ShellArgs ?? []) w.WriteStringValue(arg);
            w.WriteEndArray();
            w.WriteStartObject("env");
            foreach (var (key, value) in options.Env ?? new Dictionary<string, string?>())
                ExtensionWindow.WriteNullable(w, key, value);
            w.WriteEndObject();
        });
    }

    internal string Id { get; }

    public string Name { get; private set; }

    public void SendText(string text, bool addNewLine = true)
    {
        if (disposed) return;
        _ = runtime.Connection.SendEventAsync("terminalSendText", w =>
        {
            w.WriteString("id", Id);
            w.WriteString("text", text ?? "");
            w.WriteBoolean("addNewLine", addNewLine);
        });
    }

    public void Show(bool preserveFocus = false)
    {
        if (disposed) return;
        _ = runtime.Connection.SendEventAsync("terminalShow", w =>
        {
            w.WriteString("id", Id);
            w.WriteBoolean("preserveFocus", preserveFocus);
        });
    }

    public void Hide()
    {
        if (disposed) return;
        _ = runtime.Connection.SendEventAsync("terminalHide", w => w.WriteString("id", Id));
    }

    public void Rename(string name)
    {
        if (disposed || string.IsNullOrWhiteSpace(name)) return;
        Name = name;
        _ = runtime.Connection.SendEventAsync("terminalRenamed", w =>
        {
            w.WriteString("id", Id);
            w.WriteString("name", name);
        });
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        _ = runtime.Connection.SendEventAsync("terminalDisposed", w => w.WriteString("id", Id));
    }
}

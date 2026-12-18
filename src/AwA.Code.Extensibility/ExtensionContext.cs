using System.Text.Json;
using System.Text.Json.Nodes;

namespace AwA.Code.Extensibility;

/// <summary>Entry point of a native AwA.Code extension. Implementations need a public parameterless constructor.</summary>
public interface IAwaExtension
{
    /// <summary>Called once when one of the extension's activation events fires.</summary>
    Task ActivateAsync(ExtensionContext context, CancellationToken cancellation);

    /// <summary>Called during host shutdown, before <see cref="ExtensionContext.Subscriptions"/> are disposed.</summary>
    Task DeactivateAsync(CancellationToken cancellation) => Task.CompletedTask;
}

/// <summary>Per-extension services handed to <see cref="IAwaExtension.ActivateAsync"/>.</summary>
public sealed class ExtensionContext
{
    internal ExtensionContext(NativeHostRuntime runtime, string activationReason)
    {
        Runtime = runtime;
        ActivationReason = activationReason;
        Commands = new CommandRegistry(runtime);
        Window = new ExtensionWindow(runtime);
        Workspace = runtime.Workspace;
        Languages = runtime.Languages;
        Debug = runtime.Debug;
        var state = new StateFile(runtime.GlobalStoragePath);
        GlobalState = new Memento(state, "global");
        var folder = runtime.Workspace.Folders.FirstOrDefault()?.Uri.LocalPath;
        WorkspaceState = new Memento(state, "workspace:" + (folder ?? "(none)"));
    }

    internal NativeHostRuntime Runtime { get; }

    /// <summary>Canonical <c>publisher.name</c> identifier.</summary>
    public string ExtensionId => Runtime.ExtensionId;

    /// <summary>Absolute path of the extension directory (the folder containing <c>package.json</c>).</summary>
    public string ExtensionPath => Runtime.ExtensionPath;

    /// <summary>Per-extension writable directory under the profile, or <see langword="null"/> when none was provided.</summary>
    public string? GlobalStoragePath => Runtime.GlobalStoragePath;

    /// <summary>The activation event that caused activation (e.g. <c>onCommand:my.hello</c>).</summary>
    public string ActivationReason { get; }

    /// <summary>Effective UI locale of the workbench, lower-case BCP 47 (e.g. <c>zh-cn</c>).</summary>
    public string UiLocale => Runtime.UiLocale;

    public CommandRegistry Commands { get; }
    public ExtensionWindow Window { get; }
    public ExtensionWorkspace Workspace { get; }
    public ExtensionLanguages Languages { get; }
    public ExtensionDebug Debug { get; }

    /// <summary>State shared by every workspace (<c>context.globalState</c>).</summary>
    public Memento GlobalState { get; }

    /// <summary>State of the current workspace folder (<c>context.workspaceState</c>).</summary>
    public Memento WorkspaceState { get; }

    /// <summary>Disposed in reverse order when the extension is deactivated.</summary>
    public DisposableCollection Subscriptions { get; } = new();

    /// <summary>Writes a diagnostic line to the extension's AwA.Code output channel (via stderr).</summary>
    public void Log(string message) => Console.Error.WriteLine(message);
}

/// <summary>Arguments passed to a command handler.</summary>
public sealed class CommandArgs
{
    private readonly JsonElement[] values;

    internal CommandArgs(JsonElement[] values) => this.values = values;

    public static CommandArgs Empty { get; } = new([]);

    public int Count => values.Length;

    public JsonElement this[int index] => values[index];

    public string? GetString(int index) =>
        index < values.Length && values[index].ValueKind == JsonValueKind.String ? values[index].GetString() : null;
}

/// <summary>Registers and executes commands.</summary>
public sealed class CommandRegistry
{
    private readonly NativeHostRuntime runtime;

    internal CommandRegistry(NativeHostRuntime runtime) => this.runtime = runtime;

    /// <summary>Registers a command whose handler returns a JSON result (or <see langword="null"/>).</summary>
    public IDisposable Register(string command, Func<CommandArgs, CancellationToken, Task<JsonNode?>> handler) =>
        runtime.RegisterCommand(command, handler);

    public IDisposable Register(string command, Func<CommandArgs, CancellationToken, Task> handler) =>
        runtime.RegisterCommand(command, async (args, ct) =>
        {
            await handler(args, ct);
            return null;
        });

    public IDisposable Register(string command, Func<CancellationToken, Task> handler) =>
        Register(command, (_, ct) => handler(ct));

    /// <summary>Commands registered by this extension.</summary>
    public IReadOnlyCollection<string> Registered => runtime.RegisteredCommands;

    /// <summary>
    /// Executes a workbench command (including commands contributed by other extensions) through AwA.Code.
    /// Returns the command result, or throws <see cref="ExtensionProtocolException"/> when AwA.Code rejects it.
    /// </summary>
    public async Task<JsonElement> ExecuteAsync(string command, IReadOnlyList<JsonNode?>? args = null, CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        var result = await runtime.Connection.InvokeCallbackAsync("executeWorkbenchCommand", writer =>
        {
            writer.WriteString("command", command);
            writer.WriteStartArray("args");
            if (args is not null)
            {
                foreach (var arg in args)
                {
                    if (arg is null) writer.WriteNullValue();
                    else arg.WriteTo(writer);
                }
            }
            writer.WriteEndArray();
        }, cancellation);

        bool handled = result.ValueKind == JsonValueKind.Object &&
            result.TryGetProperty("handled", out var h) && h.ValueKind == JsonValueKind.True;
        if (!handled)
        {
            string reason = result.ValueKind == JsonValueKind.Object &&
                result.TryGetProperty("rejectionReason", out var r) && r.ValueKind == JsonValueKind.String
                    ? r.GetString() ?? "rejected"
                    : "rejected";
            throw new ExtensionProtocolException("COMMAND_REJECTED", $"Workbench command '{command}' was not executed: {reason}");
        }
        return result.TryGetProperty("result", out var value) ? value : default;
    }
}

/// <summary>An <see cref="IDisposable"/> that runs an action once.</summary>
public sealed class Disposable(Action dispose) : IDisposable
{
    private Action? action = dispose;

    public void Dispose() => Interlocked.Exchange(ref action, null)?.Invoke();
}

/// <summary>Collection of disposables released in reverse registration order.</summary>
public sealed class DisposableCollection : IDisposable
{
    private readonly List<IDisposable> items = [];
    private readonly Lock gate = new();
    private bool disposed;

    public void Add(IDisposable item)
    {
        ArgumentNullException.ThrowIfNull(item);
        lock (gate)
        {
            if (!disposed)
            {
                items.Add(item);
                return;
            }
        }
        item.Dispose();
    }

    public void Dispose()
    {
        IDisposable[] snapshot;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            snapshot = [.. items];
            items.Clear();
        }

        for (int i = snapshot.Length - 1; i >= 0; i--)
        {
            try { snapshot[i].Dispose(); }
            catch (Exception ex) { HostConnection.Log($"Disposing subscription failed: {ex.Message}"); }
        }
    }
}

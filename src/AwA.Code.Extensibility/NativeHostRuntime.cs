using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AwA.Code.Extensibility;

/// <summary>Extension side of Protocol v2 for exactly one native extension.</summary>
internal sealed class NativeHostRuntime
{
    public const int ProtocolVersion = 2;
    public const string SdkVersion = "0.1.0";
    private static readonly TimeSpan DeactivateTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Capabilities implemented by this SDK. AwA.Code degrades features whose capability is absent.</summary>
    public static readonly string[] Capabilities =
    [
        "bidirectionalCallbacks",
        "commandLifecycleEvents",
        "requestCancellation",
        "workbenchCommandCallback",
        "workspaceTrust",
        "layeredConfiguration",
        "quickPick",
        "inputBox",
        "statusBar",
        "messages",
        "progress",
        "outputChannels",
        "explicitActivation",
    ];

    private readonly Func<IAwaExtension> factory;
    private readonly ExtensionSynchronizationContext extensionThread = new();
    private readonly ConcurrentDictionary<string, Func<CommandArgs, CancellationToken, Task<JsonNode?>>> commands = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, CancellationTokenSource> progress = new();
    private readonly TaskCompletionSource exitRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim activationGate = new(1, 1);
    private IAwaExtension? extension;
    private ExtensionContext? context;
    private bool initialized;
    private int nextProgressHandle;

    public NativeHostRuntime(HostConnection connection, Func<IAwaExtension> factory)
    {
        Connection = connection;
        this.factory = factory;
        connection.RequestHandler = HandleRequestAsync;
        connection.ResponseWritten = method =>
        {
            if (method == "shutdown")
                exitRequested.TrySetResult();
        };
    }

    public HostConnection Connection { get; }
    public ExtensionWorkspace Workspace { get; } = new();
    public string ExtensionId { get; private set; } = "unknown.extension";
    public string DisplayName { get; private set; } = "extension";
    public string ExtensionPath { get; private set; } = AppContext.BaseDirectory;
    public string? GlobalStoragePath { get; private set; }
    public string UiLocale { get; private set; } = "en";
    public IReadOnlyCollection<string> RegisteredCommands => [.. commands.Keys];

    public async Task<int> RunAsync()
    {
        var readLoop = Task.Run(Connection.RunReadLoopAsync);
        await Task.WhenAny(readLoop, exitRequested.Task).ConfigureAwait(false);
        extensionThread.Complete();
        return 0;
    }

    private async Task<JsonObjectWriter?> HandleRequestAsync(InboundRequest request, CancellationToken cancellation)
    {
        if (!initialized && request.Method != "initialize")
            throw new ExtensionProtocolException("NOT_INITIALIZED", $"'{request.Method}' received before 'initialize'.");

        switch (request.Method)
        {
            case "initialize":
                return Initialize(request.Params);
            case "activate":
                return await ActivateAsync(ReadString(request.Params, "reason") ?? "*", cancellation).ConfigureAwait(false);
            case "executeCommand":
                return await ExecuteCommandAsync(request.Params, cancellation).ConfigureAwait(false);
            case "shutdown":
                await ShutdownAsync().ConfigureAwait(false);
                return static w =>
                {
                    w.WriteNull("extHostExitCode");
                    w.WriteNull("extHostSignal");
                    w.WriteStartArray("unsupportedMainThreadCalls");
                    w.WriteEndArray();
                    w.WriteStartArray("observedMainThreadCalls");
                    w.WriteEndArray();
                };
            case "grantWorkspaceTrust":
                await extensionThread.RunAsync(() =>
                {
                    Workspace.GrantTrust();
                    return Task.CompletedTask;
                }).ConfigureAwait(false);
                return null;
            case "syncConfigurationChanged":
                if (request.Params.ValueKind == JsonValueKind.Object && request.Params.TryGetProperty("configuration", out var cfg))
                    Workspace.ApplyConfigurationSnapshot(cfg);
                await extensionThread.RunAsync(() =>
                {
                    Workspace.RaiseConfigurationChanged();
                    return Task.CompletedTask;
                }).ConfigureAwait(false);
                return null;
            case "progress/cancel":
                if (ReadInt(request.Params, "handle") is { } handle && progress.TryGetValue(handle, out var cts))
                {
                    try { cts.Cancel(); } catch (ObjectDisposedException) { }
                }
                return null;
            case "quickPickItemSelected":
            case "syncDocumentOpen":
            case "syncDocumentChange":
            case "syncDocumentSaved":
            case "syncDocumentClose":
            case "syncDocumentsAndEditorsDelta":
            case "syncEditorProperties":
            case "syncEditorPositions":
            case "editorTabs/sync":
                // documentSync = none in P1: document/editor state is not mirrored into native hosts yet.
                return null;
            default:
                throw new ExtensionProtocolException("UNSUPPORTED_METHOD", $"Native extension host does not implement '{request.Method}'.");
        }
    }

    private JsonObjectWriter Initialize(JsonElement p)
    {
        if (p.ValueKind != JsonValueKind.Object)
            throw new ExtensionProtocolException("INVALID_PARAMS", "initialize requires an object.");

        int clientVersion = ReadInt(p, "clientProtocolVersion") ?? ProtocolVersion;
        if (clientVersion < ProtocolVersion)
            throw new ExtensionProtocolException("PROTOCOL_CAPABILITY_MISMATCH", $"Client protocol v{clientVersion} is older than v{ProtocolVersion}.");

        long generation = p.TryGetProperty("generation", out var g) && g.ValueKind == JsonValueKind.Number ? g.GetInt64() : 0;
        Connection.Generation = generation;

        if (p.TryGetProperty("requiredCapabilities", out var req) && req.ValueKind == JsonValueKind.Array)
        {
            var missing = req.EnumerateArray()
                .Select(static e => e.GetString())
                .Where(c => c is not null && !Capabilities.Contains(c, StringComparer.Ordinal))
                .ToArray();
            if (missing.Length > 0)
                throw new ExtensionProtocolException("PROTOCOL_CAPABILITY_MISMATCH", $"Unsupported required capabilities: {string.Join(", ", missing)}.");
        }

        if (p.TryGetProperty("extensionPaths", out var paths) && paths.ValueKind == JsonValueKind.Array &&
            paths.EnumerateArray().FirstOrDefault().GetString() is { Length: > 0 } extensionPath)
        {
            ExtensionPath = Path.GetFullPath(extensionPath);
        }
        else if (p.TryGetProperty("developmentExtensionPaths", out var devPaths) && devPaths.ValueKind == JsonValueKind.Array &&
                 devPaths.EnumerateArray().FirstOrDefault().GetString() is { Length: > 0 } devPath)
        {
            ExtensionPath = Path.GetFullPath(devPath);
        }

        ReadManifestIdentity();
        UiLocale = ReadString(p, "uiLocale") ?? "en";
        if (ReadString(p, "dataDir") is { Length: > 0 } dataDir)
            GlobalStoragePath = Path.Combine(dataDir, ExtensionId);
        Workspace.ApplyInitialize(p);
        initialized = true;

        return w =>
        {
            w.WriteNumber("protocolVersion", ProtocolVersion);
            w.WriteNumber("generation", generation);
            w.WriteString("hostKind", "native");
            w.WriteString("sdkVersion", SdkVersion);
            w.WriteString("documentSync", "none");
            w.WriteStartArray("capabilities");
            foreach (var c in Capabilities) w.WriteStringValue(c);
            w.WriteEndArray();
            w.WriteNumber("hostPid", Environment.ProcessId);
            w.WriteNumber("bridgePid", Environment.ProcessId);
            w.WriteString("commit", "");
            w.WriteString("version", SdkVersion);
            w.WriteString("nodeVersion", "");
            w.WriteString("nodeModulesAbi", "");
            w.WriteNumber("proxyIdentifierCount", 0);
            w.WriteStartArray("observedMainThreadCalls");
            w.WriteEndArray();
            w.WriteStartArray("unsupportedMainThreadCalls");
            w.WriteEndArray();
        };
    }

    private void ReadManifestIdentity()
    {
        var manifestPath = Path.Combine(ExtensionPath, "package.json");
        if (!File.Exists(manifestPath))
            return;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(manifestPath));
            var root = doc.RootElement;
            string? publisher = ReadString(root, "publisher");
            string? name = ReadString(root, "name");
            if (!string.IsNullOrWhiteSpace(publisher) && !string.IsNullOrWhiteSpace(name))
                ExtensionId = $"{publisher}.{name}".ToLowerInvariant();
            DisplayName = ReadString(root, "displayName") ?? name ?? ExtensionId;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            HostConnection.Log($"Could not read {manifestPath}: {ex.Message}");
        }
    }

    private async Task<JsonObjectWriter?> ActivateAsync(string reason, CancellationToken cancellation)
    {
        await activationGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (extension is null)
            {
                var ctx = new ExtensionContext(this, reason);
                var instance = factory();
                await extensionThread.RunAsync(() => instance.ActivateAsync(ctx, cancellation)).ConfigureAwait(false);
                extension = instance;
                context = ctx;
            }
        }
        finally
        {
            activationGate.Release();
        }

        var registered = RegisteredCommands;
        return w =>
        {
            w.WriteBoolean("activated", true);
            w.WriteStartArray("registeredCommands");
            foreach (var c in registered) w.WriteStringValue(c);
            w.WriteEndArray();
        };
    }

    private async Task<JsonObjectWriter?> ExecuteCommandAsync(JsonElement p, CancellationToken cancellation)
    {
        string command = ReadString(p, "command") ?? throw new ExtensionProtocolException("INVALID_PARAMS", "executeCommand requires 'command'.");
        if (!commands.ContainsKey(command) && extension is null)
            await ActivateAsync($"onCommand:{command}", cancellation).ConfigureAwait(false);

        if (!commands.TryGetValue(command, out var handler))
            throw new ExtensionProtocolException("COMMAND_NOT_FOUND", $"Command '{command}' is not registered by {ExtensionId}.");

        var args = p.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Array
            ? new CommandArgs([.. a.EnumerateArray()])
            : CommandArgs.Empty;

        var result = await extensionThread.RunAsync(() => handler(args, cancellation)).ConfigureAwait(false);
        var registered = RegisteredCommands;
        return w =>
        {
            w.WriteString("command", command);
            w.WritePropertyName("result");
            if (result is null) w.WriteNullValue();
            else result.WriteTo(w);
            w.WriteStartArray("registeredCommands");
            foreach (var c in registered) w.WriteStringValue(c);
            w.WriteEndArray();
        };
    }

    private async Task ShutdownAsync()
    {
        var instance = extension;
        var ctx = context;
        if (instance is null || ctx is null)
            return;

        try
        {
            using var timeout = new CancellationTokenSource(DeactivateTimeout);
            await extensionThread.RunAsync(() => instance.DeactivateAsync(timeout.Token))
                .WaitAsync(DeactivateTimeout).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            HostConnection.Log($"Deactivation failed: {ex.Message}");
        }

        try
        {
            await extensionThread.RunAsync(() =>
            {
                ctx.Subscriptions.Dispose();
                return Task.CompletedTask;
            }).WaitAsync(DeactivateTimeout).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            HostConnection.Log($"Disposing subscriptions failed: {ex.Message}");
        }
    }

    internal IDisposable RegisterCommand(string command, Func<CommandArgs, CancellationToken, Task<JsonNode?>> handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        ArgumentNullException.ThrowIfNull(handler);
        if (!commands.TryAdd(command, handler))
            throw new InvalidOperationException($"Command '{command}' is already registered.");

        _ = Connection.SendEventAsync("commandRegistered", w => w.WriteString("command", command));
        return new Disposable(() =>
        {
            if (commands.TryRemove(command, out _))
                _ = Connection.SendEventAsync("commandUnregistered", w => w.WriteString("command", command));
        });
    }

    internal int NextProgressHandle() => Interlocked.Increment(ref nextProgressHandle);

    internal void RegisterProgress(int handle, CancellationTokenSource cts) => progress[handle] = cts;

    internal void UnregisterProgress(int handle) => progress.TryRemove(handle, out _);

    private static string? ReadString(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static int? ReadInt(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetInt32()
            : null;
}

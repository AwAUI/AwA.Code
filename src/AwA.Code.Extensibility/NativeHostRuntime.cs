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
        "documentsAndEditorsDelta",
        "reverseWorkspaceEdit",
        "reverseTextEditorEdit",
        "showTextDocument",
        "documentOpenCallback",
        "languageFeatures",
        "diagnostics",
        "treeViews",
        "webviews",
        "quickInputSessions",
        "terminalService",
        "debugService",
    ];

    private readonly Func<IAwaExtension> factory;
    private readonly ExtensionSynchronizationContext extensionThread = new();
    private readonly ConcurrentDictionary<string, Func<CommandArgs, CancellationToken, Task<JsonNode?>>> commands = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, CancellationTokenSource> progress = new();
    private readonly ConcurrentDictionary<string, ITreeViewEndpoint> treeViews = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, WebviewPanel> webviews = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, IQuickInputEndpoint> quickInputs = new();
    private readonly ConcurrentDictionary<int, Func<string, Task<string?>>> inputValidators = new();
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
        Documents = new DocumentStore(this);
        Workspace = new ExtensionWorkspace(this);
        Languages = new ExtensionLanguages(this);
        Debug = new ExtensionDebug(this);
        connection.RequestHandler = HandleRequestAsync;
        connection.ResponseWritten = method =>
        {
            if (method == "shutdown")
                exitRequested.TrySetResult();
        };
    }

    public HostConnection Connection { get; }
    public ExtensionWorkspace Workspace { get; }
    internal DocumentStore Documents { get; }
    public ExtensionLanguages Languages { get; }
    public ExtensionDebug Debug { get; }

    /// <summary><c>awa.nativeMain.documentSync</c>: <c>none</c>, <c>selector</c> or <c>all</c>.</summary>
    public string DocumentSync { get; private set; } = "none";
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
            case "updateWorkspaceFolders":
                Workspace.ApplyWorkspaceFolders(request.Params);
                await extensionThread.RunAsync(() =>
                {
                    Workspace.RaiseWorkspaceFoldersChanged();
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
            case "syncDocumentsAndEditorsDelta":
                await OnExtensionThreadAsync(() => Documents.ApplyDelta(request.Params)).ConfigureAwait(false);
                return null;
            case "syncDocumentOpen":
                await OnExtensionThreadAsync(() => Documents.ApplyOpen(request.Params)).ConfigureAwait(false);
                return null;
            case "syncDocumentChange":
                await OnExtensionThreadAsync(() => Documents.ApplyChange(request.Params)).ConfigureAwait(false);
                return null;
            case "syncDocumentSaved":
                await OnExtensionThreadAsync(() => Documents.ApplySaved(request.Params)).ConfigureAwait(false);
                return null;
            case "syncDocumentClose":
                await OnExtensionThreadAsync(() => Documents.ApplyClose(request.Params)).ConfigureAwait(false);
                return null;
            case "syncEditorProperties":
                await OnExtensionThreadAsync(() => Documents.ApplyEditorProperties(request.Params)).ConfigureAwait(false);
                return null;
            case "syncEditorPositions":
                await OnExtensionThreadAsync(() => Documents.ApplyEditorPositions(request.Params)).ConfigureAwait(false);
                return null;
            case "provideCodeLenses":
                return await extensionThread.RunAsync(() => Languages.ProvideCodeLensesAsync(request.Params, cancellation)).ConfigureAwait(false);
            case "provideHover":
                return await extensionThread.RunAsync(() => Languages.ProvideHoverAsync(request.Params, cancellation)).ConfigureAwait(false);
            case "provideDefinition":
                return await extensionThread.RunAsync(() => Languages.ProvideDefinitionAsync(request.Params, cancellation)).ConfigureAwait(false);
            case "treeView/getChildren":
            {
                string treeViewId = ReadString(request.Params, "treeViewId") ?? "";
                if (!treeViews.TryGetValue(treeViewId, out var view))
                    return static w => { w.WriteStartArray("items"); w.WriteEndArray(); };
                string? parentHandle = ReadString(request.Params, "parentHandle");
                return await extensionThread.RunAsync(() => view.GetChildrenAsync(parentHandle, cancellation)).ConfigureAwait(false);
            }
            case "webview/action":
            {
                string webviewHandle = ReadString(request.Params, "handle") ?? "";
                string webviewAction = ReadString(request.Params, "action") ?? "";
                if (webviews.TryGetValue(webviewHandle, out var panel))
                {
                    var cloned = request.Params.Clone();
                    await OnExtensionThreadAsync(() => panel.HandleInboundAction(webviewAction, cloned)).ConfigureAwait(false);
                }
                return null;
            }
            case "quickInputDidChangeValue":
                await OnQuickInputAsync(request.Params, (q, p) => q.OnDidChangeValue(ReadString(p, "value") ?? "")).ConfigureAwait(false);
                return null;
            case "quickInputDidAccept":
                await OnQuickInputAsync(request.Params, static (q, _) => q.OnDidAccept()).ConfigureAwait(false);
                return null;
            case "quickInputDidChangeActive":
                await OnQuickInputAsync(request.Params, static (q, p) => q.OnDidChangeActive(ReadInts(p, "handles"))).ConfigureAwait(false);
                return null;
            case "quickInputDidChangeSelection":
                await OnQuickInputAsync(request.Params, static (q, p) => q.OnDidChangeSelection(ReadInts(p, "handles"))).ConfigureAwait(false);
                return null;
            case "quickInputDidHide":
                await OnQuickInputAsync(request.Params, static (q, _) => q.OnDidHide()).ConfigureAwait(false);
                return null;
            case "quickInputDidTriggerButton":
            case "quickInputDidTriggerItemButton":
                return null; // Buttons are not exposed by the SDK yet.
            case "inputBoxValidate":
                return await ValidateInputAsync(request.Params).ConfigureAwait(false);
            case "quickPickItemSelected":
            case "editorTabs/sync":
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
            w.WriteString("documentSync", DocumentSync);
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
            if (root.TryGetProperty("awa", out var awa) && awa.ValueKind == JsonValueKind.Object &&
                awa.TryGetProperty("nativeMain", out var nativeMain) &&
                ReadString(nativeMain, "documentSync") is { } sync && sync is "none" or "selector" or "all")
            {
                DocumentSync = sync;
            }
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

    // Payload elements are only valid during the request: callers copy what they keep (the store does).
    private Task OnExtensionThreadAsync(Action action) =>
        extensionThread.RunAsync(() =>
        {
            action();
            return Task.CompletedTask;
        });

    internal void RegisterTreeView(string viewId, ITreeViewEndpoint view)
    {
        if (!treeViews.TryAdd(viewId, view))
            throw new InvalidOperationException($"Tree view '{viewId}' is already registered.");
    }

    internal void UnregisterTreeView(string viewId, ITreeViewEndpoint view) =>
        treeViews.TryRemove(new KeyValuePair<string, ITreeViewEndpoint>(viewId, view));

    internal void RegisterWebview(WebviewPanel panel) => webviews[panel.Handle] = panel;

    internal void UnregisterWebview(string handle, WebviewPanel panel) =>
        webviews.TryRemove(new KeyValuePair<string, WebviewPanel>(handle, panel));

    internal void RegisterQuickInput(int sessionId, IQuickInputEndpoint endpoint) => quickInputs[sessionId] = endpoint;

    internal void UnregisterQuickInput(int sessionId) => quickInputs.TryRemove(sessionId, out _);

    internal void RegisterInputValidator(int instance, Func<string, Task<string?>> validator) => inputValidators[instance] = validator;

    internal void UnregisterInputValidator(int instance) => inputValidators.TryRemove(instance, out _);

    private async Task<JsonObjectWriter?> ValidateInputAsync(JsonElement p)
    {
        if (ReadInt(p, "instance") is not { } instance || !inputValidators.TryGetValue(instance, out var validator))
            return static w => w.WriteBoolean("valid", true);
        string value = ReadString(p, "value") ?? "";
        string? message;
        try
        {
            message = await extensionThread.RunAsync(() => validator(value)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            HostConnection.Log($"Input box validator failed: {ex}");
            message = null;
        }
        if (string.IsNullOrEmpty(message))
            return static w => w.WriteBoolean("valid", true);
        return w =>
        {
            w.WriteBoolean("valid", false);
            w.WriteString("message", message);
            w.WriteNumber("severity", 3); // Error
        };
    }

    // Payload elements are only valid during the request: the handler reads what it needs synchronously on the extension thread.
    private Task OnQuickInputAsync(JsonElement p, Action<IQuickInputEndpoint, JsonElement> handle)
    {
        if (ReadInt(p, "sessionId") is not { } sessionId || !quickInputs.TryGetValue(sessionId, out var endpoint))
            return Task.CompletedTask;
        return OnExtensionThreadAsync(() => handle(endpoint, p));
    }

    private static int[] ReadInts(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return [];
        var list = new List<int>(arr.GetArrayLength());
        foreach (var v in arr.EnumerateArray())
        {
            if (v.ValueKind == JsonValueKind.Number)
                list.Add(v.GetInt32());
        }
        return [.. list];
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

using System.Text.Json;
using System.Text.Json.Nodes;
using AwA.Code.Core;
using AwA.Code.Core.Debug;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Terminal;
using AwAUI.UI;

namespace AwA.Code.Desktop;

/// <summary>
/// Bridges Track 28D Extension Host <c>MainThreadTerminalService</c>, <c>MainThreadTesting</c>,
/// and <c>MainThreadDebugService</c> events from <see cref="ExtensionRuntime"/> into real native
/// <see cref="Workbench"/> terminals, DAP debugging sessions, Debug Console, and Testing controllers.
/// 100% reflection-free and Native AOT / Trimming safe.
/// </summary>
public sealed partial class Workbench
{
    private readonly Lock extTtdBridgeSync = new();
    private readonly Dictionary<string, string> extToWorkbenchTerminalIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> extTerminalsCreating = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<(string Text, bool AddNewLine)>> pendingExtTerminalWrites = new(StringComparer.Ordinal);
    private readonly HashSet<string> pendingExtTerminalShows = new(StringComparer.Ordinal);
    private readonly HashSet<string> pendingExtTerminalDisposes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> pendingExtTerminalRenames = new(StringComparer.Ordinal);
    private int extTtdBridgeInitialized;

    /// <summary>
    /// Snapshot of currently registered VS Code extension <c>TestController</c> instances.
    /// </summary>
    public IReadOnlyList<ExtensionTestControllerSnapshot> RegisteredExtensionTestControllers =>
        extensions.RegisteredTestControllers.Peek();

    /// <summary>
    /// Reactive state exposing registered extension test controllers for UI components.
    /// </summary>
    internal State<IReadOnlyList<ExtensionTestControllerSnapshot>> RegisteredExtensionTestControllersState =>
        extensions.RegisteredTestControllers;

    internal State<long> ExtensionTestingRevisionState => extensions.TestingRevision;

    /// <summary>
    /// Registered debug adapter types advertised by extensions via <c>MainThreadDebugService</c>.
    /// </summary>
    public IReadOnlyList<string> RegisteredExtensionDebugTypes =>
        extensions.RegisteredExtensionDebugTypes;

    /// <summary>
    /// Returns the sorted discovered test items owned by an extension test controller.
    /// </summary>
    public IReadOnlyList<ExtensionTestItemData> GetExtensionTestItems(string controllerId) =>
        extensions.GetTestItemsSnapshot(controllerId);

    /// <summary>
    /// Returns the latest observed test execution states keyed by test ID.
    /// </summary>
    public IReadOnlyDictionary<string, ExtensionTestStateEntry> GetExtensionTestStates() =>
        extensions.GetLatestTestStatesSnapshot();

    /// <summary>
    /// Returns recent test run output lines emitted by extensions.
    /// </summary>
    public IReadOnlyList<ExtensionTestRunOutputEvent> GetExtensionTestRunOutputs() =>
        extensions.GetRecentTestRunOutputsSnapshot();

    /// <summary>
    /// Executes extension tests via <c>ExtHostTesting.$runControllerTests</c>.
    /// </summary>
    public Task<ExtensionTestRunResult?> RunExtensionTestsAsync(
        string controllerId,
        int profileId,
        IReadOnlyList<string>? includeIds = null,
        CancellationToken ct = default) =>
        extensions.RunExtensionTestsAsync(controllerId, profileId, includeIds, ct);

    /// <summary>
    /// Resolves the live native <see cref="Workbench"/> terminal ID backing an extension-created terminal.
    /// </summary>
    public bool TryGetWorkbenchTerminalIdForExtensionTerminal(string extensionTerminalId, out string workbenchTerminalId)
    {
        if (string.IsNullOrWhiteSpace(extensionTerminalId))
        {
            workbenchTerminalId = string.Empty;
            return false;
        }

        lock (extTtdBridgeSync)
        {
            if (extToWorkbenchTerminalIds.TryGetValue(extensionTerminalId, out var wbId))
            {
                workbenchTerminalId = wbId;
                return true;
            }
        }

        workbenchTerminalId = string.Empty;
        return false;
    }

    internal void InitializeExtensionTerminalTestingDebugBridge()
    {
        if (Interlocked.Exchange(ref extTtdBridgeInitialized, 1) != 0)
            return;

        extensions.ExtensionTerminalCreated += OnExtensionTerminalCreated;
        extensions.ExtensionTerminalSendText += OnExtensionTerminalSendText;
        extensions.ExtensionTerminalShow += OnExtensionTerminalShow;
        extensions.ExtensionTerminalHide += OnExtensionTerminalHide;
        extensions.ExtensionTerminalDisposed += OnExtensionTerminalDisposed;
        extensions.ExtensionTerminalRenamed += OnExtensionTerminalRenamed;

        extensions.ExtensionDebugStartRequested += OnExtensionDebugStartRequested;
        extensions.ExtensionDebugStopRequested += OnExtensionDebugStopRequested;
        extensions.ExtensionDebugConsoleAppended += OnExtensionDebugConsoleAppended;
    }

    internal void DetachExtensionTerminalTestingDebugBridgeOnTeardown()
    {
        if (Interlocked.Exchange(ref extTtdBridgeInitialized, 0) == 0)
            return;

        extensions.ExtensionTerminalCreated -= OnExtensionTerminalCreated;
        extensions.ExtensionTerminalSendText -= OnExtensionTerminalSendText;
        extensions.ExtensionTerminalShow -= OnExtensionTerminalShow;
        extensions.ExtensionTerminalHide -= OnExtensionTerminalHide;
        extensions.ExtensionTerminalDisposed -= OnExtensionTerminalDisposed;
        extensions.ExtensionTerminalRenamed -= OnExtensionTerminalRenamed;

        extensions.ExtensionDebugStartRequested -= OnExtensionDebugStartRequested;
        extensions.ExtensionDebugStopRequested -= OnExtensionDebugStopRequested;
        extensions.ExtensionDebugConsoleAppended -= OnExtensionDebugConsoleAppended;

        lock (extTtdBridgeSync)
        {
            extToWorkbenchTerminalIds.Clear();
            extTerminalsCreating.Clear();
            pendingExtTerminalWrites.Clear();
            pendingExtTerminalShows.Clear();
            pendingExtTerminalDisposes.Clear();
            pendingExtTerminalRenames.Clear();
        }
    }

    // ---- MainThreadTerminalService -> Native Workbench Terminal ----

    private void OnExtensionTerminalCreated(ExtensionTerminalCreatedEvent evt)
    {
        if (IsTeardownStarted || !WindowScope.IsActive || string.IsNullOrWhiteSpace(evt.Id))
            return;

        lock (extTtdBridgeSync)
        {
            if (extToWorkbenchTerminalIds.ContainsKey(evt.Id) || !extTerminalsCreating.Add(evt.Id))
                return;
        }

        var capturedEpoch = WorkspaceEpoch;
        Tasks.Run(
            DiagnosticCategories.ExtensionHost,
            "ext_terminal.create",
            async ct =>
            {
                string? createdWbId = null;
                try
                {
                    var workingDir = ResolveSafeExtensionTerminalCwd(evt.Cwd);
                    Dictionary<string, string>? filteredEnv = null;
                    if (evt.Env is { Count: > 0 })
                    {
                        filteredEnv = new Dictionary<string, string>(evt.Env.Count, StringComparer.Ordinal);
                        foreach (var kv in evt.Env)
                        {
                            if (!string.IsNullOrEmpty(kv.Key) && kv.Value is not null)
                                filteredEnv[kv.Key] = kv.Value;
                        }
                    }

                    var termOptions = new TerminalSessionOptions
                    {
                        Title = string.IsNullOrWhiteSpace(evt.Name) ? L("ext.terminalDefaultTitle") : evt.Name.Trim(),
                        WorkingDirectory = workingDir,
                        ShellPath = string.IsNullOrWhiteSpace(evt.ShellPath) ? null : evt.ShellPath,
                        Args = evt.ShellArgs is { Count: > 0 } ? evt.ShellArgs : null,
                        Environment = filteredEnv,
                    };

                    createdWbId = await CreateTerminalSessionAsync(termOptions, ct).ConfigureAwait(false);
                }
                catch
                {
                    lock (extTtdBridgeSync)
                    {
                        extTerminalsCreating.Remove(evt.Id);
                        pendingExtTerminalWrites.Remove(evt.Id);
                        pendingExtTerminalShows.Remove(evt.Id);
                        pendingExtTerminalDisposes.Remove(evt.Id);
                        pendingExtTerminalRenames.Remove(evt.Id);
                    }
                    return;
                }

                List<(string Text, bool AddNewLine)>? queuedWrites;
                bool shouldShow;
                bool shouldDispose;
                string? pendingRename;

                lock (extTtdBridgeSync)
                {
                    extTerminalsCreating.Remove(evt.Id);
                    pendingExtTerminalWrites.Remove(evt.Id, out queuedWrites);
                    shouldShow = pendingExtTerminalShows.Remove(evt.Id);
                    shouldDispose = pendingExtTerminalDisposes.Remove(evt.Id);
                    pendingExtTerminalRenames.Remove(evt.Id, out pendingRename);

                    if (!shouldDispose && !IsTeardownStarted && WindowScope.IsActive)
                        extToWorkbenchTerminalIds[evt.Id] = createdWbId;
                }

                if (shouldDispose || IsTeardownStarted || !WindowScope.IsActive)
                {
                    try { await CloseTerminalAsync(createdWbId, CancellationToken.None).ConfigureAwait(false); }
                    catch { }
                    return;
                }

                if (!string.IsNullOrWhiteSpace(pendingRename))
                    Post(() => RenameTerminalOnUi(createdWbId, pendingRename!));

                if (shouldShow)
                {
                    Post(() =>
                    {
                        SelectTerminalSession(createdWbId);
                        OpenTerminalPanel();
                    });
                }

                if (queuedWrites is { Count: > 0 })
                {
                    for (int i = 0; i < queuedWrites.Count; i++)
                    {
                        var (text, addNewLine) = queuedWrites[i];
                        var payload = addNewLine ? text + "\r" : text;
                        try { await WriteToTerminalAsync(createdWbId, payload, ct).ConfigureAwait(false); }
                        catch { break; }
                    }
                }
            },
            epoch: capturedEpoch);
    }

    private void OnExtensionTerminalSendText(ExtensionTerminalSendTextEvent evt)
    {
        if (IsTeardownStarted || !WindowScope.IsActive || string.IsNullOrWhiteSpace(evt.Id))
            return;

        string? wbId;
        lock (extTtdBridgeSync)
        {
            if (!extToWorkbenchTerminalIds.TryGetValue(evt.Id, out wbId))
            {
                if (extTerminalsCreating.Contains(evt.Id))
                {
                    if (!pendingExtTerminalWrites.TryGetValue(evt.Id, out var queue))
                    {
                        queue = [with(capacity: 4)];
                        pendingExtTerminalWrites[evt.Id] = queue;
                    }
                    if (queue.Count < 64)
                        queue.Add((evt.Text ?? string.Empty, evt.AddNewLine));
                }
                return;
            }
        }

        var payload = evt.AddNewLine ? (evt.Text ?? string.Empty) + "\r" : (evt.Text ?? string.Empty);
        var targetId = wbId;
        Tasks.Run(
            DiagnosticCategories.ExtensionHost,
            "ext_terminal.send_text",
            async ct =>
            {
                try { await WriteToTerminalAsync(targetId, payload, ct).ConfigureAwait(false); }
                catch { }
            },
            epoch: WorkspaceEpoch);
    }

    private void OnExtensionTerminalShow(ExtensionTerminalShowEvent evt)
    {
        if (IsTeardownStarted || !WindowScope.IsActive || string.IsNullOrWhiteSpace(evt.Id))
            return;

        string? wbId;
        lock (extTtdBridgeSync)
        {
            if (!extToWorkbenchTerminalIds.TryGetValue(evt.Id, out wbId))
            {
                if (extTerminalsCreating.Contains(evt.Id))
                    pendingExtTerminalShows.Add(evt.Id);
                return;
            }
        }

        var targetId = wbId;
        Post(() =>
        {
            if (IsTeardownStarted || !WindowScope.IsActive)
                return;
            SelectTerminalSession(targetId);
            OpenTerminalPanel();
        });
    }

    private void OnExtensionTerminalHide(ExtensionTerminalHideEvent evt)
    {
        if (IsTeardownStarted || !WindowScope.IsActive || string.IsNullOrWhiteSpace(evt.Id))
            return;

        string? wbId;
        lock (extTtdBridgeSync)
        {
            if (!extToWorkbenchTerminalIds.TryGetValue(evt.Id, out wbId))
            {
                pendingExtTerminalShows.Remove(evt.Id);
                return;
            }
        }

        var targetId = wbId;
        Post(() =>
        {
            if (IsTeardownStarted || !WindowScope.IsActive)
                return;
            if (IsBottomPanelOpen &&
                string.Equals(ActiveBottomPanelTab, TerminalBottomPanelTabId, StringComparison.Ordinal) &&
                string.Equals(ActiveTerminalId, targetId, StringComparison.Ordinal))
            {
                CloseBottomPanel();
            }
        });
    }

    private void OnExtensionTerminalDisposed(ExtensionTerminalDisposedEvent evt)
    {
        if (string.IsNullOrWhiteSpace(evt.Id))
            return;

        string? wbId;
        lock (extTtdBridgeSync)
        {
            if (!extToWorkbenchTerminalIds.Remove(evt.Id, out wbId))
            {
                if (extTerminalsCreating.Contains(evt.Id))
                    pendingExtTerminalDisposes.Add(evt.Id);
                pendingExtTerminalWrites.Remove(evt.Id);
                pendingExtTerminalShows.Remove(evt.Id);
                pendingExtTerminalRenames.Remove(evt.Id);
                return;
            }
        }

        if (IsTeardownStarted || !WindowScope.IsActive)
            return;

        var targetId = wbId;
        Tasks.Run(
            DiagnosticCategories.ExtensionHost,
            "ext_terminal.dispose",
            async ct =>
            {
                try { await CloseTerminalAsync(targetId, ct).ConfigureAwait(false); }
                catch { }
            },
            epoch: WorkspaceEpoch);
    }

    private void OnExtensionTerminalRenamed(ExtensionTerminalRenamedEvent evt)
    {
        if (IsTeardownStarted || !WindowScope.IsActive || string.IsNullOrWhiteSpace(evt.Id) || string.IsNullOrWhiteSpace(evt.Name))
            return;

        string? wbId;
        lock (extTtdBridgeSync)
        {
            if (!extToWorkbenchTerminalIds.TryGetValue(evt.Id, out wbId))
            {
                if (extTerminalsCreating.Contains(evt.Id))
                    pendingExtTerminalRenames[evt.Id] = evt.Name.Trim();
                return;
            }
        }

        var targetId = wbId;
        var newName = evt.Name.Trim();
        Post(() => RenameTerminalOnUi(targetId, newName));
    }

    private string ResolveSafeExtensionTerminalCwd(string? requestedCwd)
    {
        if (!string.IsNullOrWhiteSpace(requestedCwd))
        {
            try
            {
                var full = Path.GetFullPath(requestedCwd.Trim());
                if (Directory.Exists(full))
                    return full;
            }
            catch
            {
                // Fall back below.
            }
        }

        if (WorkspaceFolderPath is { Length: > 0 } wsRoot && Directory.Exists(wsRoot))
            return wsRoot;

        return Environment.CurrentDirectory;
    }

    // ---- MainThreadDebugService -> Native Workbench Debug ----

    private void OnExtensionDebugStartRequested(ExtensionDebugStartRequestedEvent evt)
    {
        if (IsTeardownStarted || !WindowScope.IsActive)
            return;

        var capturedEpoch = WorkspaceEpoch;
        Tasks.Run(
            DiagnosticCategories.ExtensionHost,
            "ext_debug.start",
            async ct =>
            {
                LaunchConfiguration? parsed = TryParseExtensionLaunchConfiguration(evt);
                if (parsed is null && !string.IsNullOrWhiteSpace(evt.Name))
                {
                    var existing = LaunchConfigurations;
                    for (int i = 0; i < existing.Count; i++)
                    {
                        if (string.Equals(existing[i].Name, evt.Name, StringComparison.OrdinalIgnoreCase))
                        {
                            parsed = existing[i];
                            break;
                        }
                    }
                }

                try
                {
                    await StartDebuggingAsync(parsed, preLaunchTaskRunner: null, ct).ConfigureAwait(false);
                }
                catch
                {
                    // StartDebuggingAsync already surfaces feedback to Debug Console.
                }
            },
            epoch: capturedEpoch);
    }

    private void OnExtensionDebugStopRequested(ExtensionDebugStopRequestedEvent evt)
    {
        if (IsTeardownStarted || !WindowScope.IsActive)
            return;

        Tasks.Run(
            DiagnosticCategories.ExtensionHost,
            "ext_debug.stop",
            async ct =>
            {
                try { await StopDebugAsync(ct).ConfigureAwait(false); }
                catch { }
            },
            epoch: WorkspaceEpoch);
    }

    private void OnExtensionDebugConsoleAppended(ExtensionDebugConsoleAppendEvent evt)
    {
        if (IsTeardownStarted || !WindowScope.IsActive || evt.Value is null)
            return;

        var text = evt.Value;
        RunDebugUiMutation(() =>
            AppendDebugConsoleEntryLockedOnUi(DebugConsoleEntryKind.Console, text));
    }

    private static LaunchConfiguration? TryParseExtensionLaunchConfiguration(ExtensionDebugStartRequestedEvent evt)
    {
        if (string.IsNullOrWhiteSpace(evt.ConfigJson))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(evt.ConfigJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            string name = TryGetString(root, "name") ?? evt.Name ?? "Extension Debug";
            string? type = TryGetString(root, "type");
            string request = TryGetString(root, "request") ?? "launch";
            if (string.IsNullOrWhiteSpace(type))
                return null;

            string? program = TryGetString(root, "program");
            string? cwd = TryGetString(root, "cwd");
            if (string.IsNullOrWhiteSpace(cwd) && evt.FolderUri is { IsFile: true } folderUri)
                cwd = folderUri.LocalPath;

            List<string>? args = null;
            if (root.TryGetProperty("args", out var argsEl) && argsEl.ValueKind == JsonValueKind.Array)
            {
                args = [with(capacity: argsEl.GetArrayLength())];
                foreach (var item in argsEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s)
                        args.Add(s);
                }
            }

            Dictionary<string, string>? env = null;
            if (root.TryGetProperty("env", out var envEl) && envEl.ValueKind == JsonValueKind.Object)
            {
                env = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var prop in envEl.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString() is { } val)
                        env[prop.Name] = val;
                }
            }

            bool stopOnEntry = root.TryGetProperty("stopOnEntry", out var soe) && soe.ValueKind == JsonValueKind.True;
            bool noDebug = root.TryGetProperty("noDebug", out var nd) && nd.ValueKind == JsonValueKind.True;
            string? console = TryGetString(root, "console");
            string? preLaunchTask = TryGetString(root, "preLaunchTask");
            string? postDebugTask = TryGetString(root, "postDebugTask");
            var rawObject = JsonNode.Parse(evt.ConfigJson) as JsonObject;

            return new LaunchConfiguration(
                Name: name,
                Type: type,
                Request: request,
                Program: program,
                Args: args,
                Cwd: cwd,
                Env: env,
                StopOnEntry: stopOnEntry,
                Console: console,
                PreLaunchTask: preLaunchTask,
                PostDebugTask: postDebugTask,
                NoDebug: noDebug,
                RawArguments: rawObject);
        }
        catch
        {
            return null;
        }

        static string? TryGetString(JsonElement obj, string propertyName) =>
            obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
                ? prop.GetString()
                : null;
    }
}

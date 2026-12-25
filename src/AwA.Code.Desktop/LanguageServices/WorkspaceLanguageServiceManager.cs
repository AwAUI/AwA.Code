using System.Text.Json;
using AwA.Arc;
using AwA.Arc.Editor.Lsp;
using AwA.Code.Core;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.LanguageServices;

namespace AwA.Code.Desktop.LanguageServices;

/// <summary>
/// Workspace-level LSP session orchestrator for a single <see cref="Workbench"/> window.
/// Owns process startup (lazy on first matching open document), single-binding-per-document across
/// split views, <c>didSave</c> forwarding with actual saved disk snapshots, diagnostics projection and
/// generational invalidation, unexpected disconnect backoff reconnect (1s/2s/4s -> Paused), workspace
/// switch / trust revocation cleanup, and off-UI-thread process reaping on teardown.
/// </summary>
internal sealed class WorkspaceLanguageServiceManager : IAsyncDisposable, IDisposable
{
    private const string DiagnosticCategory = "language.server";

    private readonly Func<ConfigurationSnapshot> getConfigSnapshot;
    private readonly Func<IReadOnlyList<EditorSession>> getOpenSessions;
    private readonly Func<string?> getFallbackWorkspaceRoot;
    private readonly IUiDispatcherGate? uiDispatcher;
    private readonly IDiagnosticSink diagnosticSink;
    private readonly WorkspaceDiagnosticStore diagnosticStore;
    private readonly LspMetadataSourceStore metadataSourceStore;
    private readonly Func<string, long, LanguageClientWorkspaceEdit, CancellationToken, Task<LanguageClientApplyEditResult>>? applyWorkspaceEditHandler;
    private readonly string scopeId;
    private readonly Lock stateLock = new();
    private readonly SemaphoreSlim lifecycleGate = new(1, 1);

    private ILanguageServerTransport transport;
    private LanguageServerRestartPolicy restartPolicy;

    private readonly Dictionary<LanguageServerSessionKey, ManagedServerSession> activeSessions = [];
    private readonly Dictionary<string, DocumentCounterTracker> documentCounters = new(StringComparer.Ordinal);

    private IReadOnlyList<LanguageServerDefinition> currentDefinitions = [];
    // Servers registered at runtime by extensions, keyed by "<extensionId>/<id>" (guarded by stateLock).
    private readonly Dictionary<string, (string ExtensionId, ExtensionLanguageServerRequest Request)> extensionServers =
        new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<LanguageServerConfigDiagnostic> configDiagnostics = [];
    private long currentWorkspaceEpoch;
    private long nextGeneration;
    private bool started;
    private bool detaching;
    private bool disposed;

    public WorkspaceLanguageServiceManager(
        Func<ConfigurationSnapshot> getConfigSnapshot,
        Func<IReadOnlyList<EditorSession>> getOpenSessions,
        Func<string?> getFallbackWorkspaceRoot,
        IUiDispatcherGate? uiDispatcher,
        IDiagnosticSink? diagnosticSink,
        string scopeId,
        WorkspaceDiagnosticStore? diagnosticStore = null,
        Func<string, long, LanguageClientWorkspaceEdit, CancellationToken, Task<LanguageClientApplyEditResult>>? applyWorkspaceEditHandler = null,
        ILanguageServerTransport? transport = null,
        LanguageServerRestartPolicy? restartPolicy = null,
        LspMetadataSourceStore? metadataSourceStore = null)
    {
        this.getConfigSnapshot = getConfigSnapshot ?? throw new ArgumentNullException(nameof(getConfigSnapshot));
        this.getOpenSessions = getOpenSessions ?? throw new ArgumentNullException(nameof(getOpenSessions));
        this.getFallbackWorkspaceRoot = getFallbackWorkspaceRoot ?? throw new ArgumentNullException(nameof(getFallbackWorkspaceRoot));
        this.uiDispatcher = uiDispatcher;
        this.diagnosticSink = diagnosticSink ?? NullDiagnosticSink.Instance;
        this.diagnosticStore = diagnosticStore ?? new WorkspaceDiagnosticStore();
        this.metadataSourceStore = metadataSourceStore ?? new LspMetadataSourceStore(scopeId);
        this.applyWorkspaceEditHandler = applyWorkspaceEditHandler;
        this.scopeId = scopeId;
        this.transport = transport ?? new StdioProcessLanguageServerTransport(this.diagnosticSink);
        this.restartPolicy = restartPolicy ?? new LanguageServerRestartPolicy();
        this.diagnosticStore.Changed += OnDiagnosticStoreChanged;
    }

    public WorkspaceDiagnosticStore DiagnosticStore => diagnosticStore;

    public LspMetadataSourceStore MetadataSourceStore => metadataSourceStore;

    public event Action<Uri, IReadOnlyList<LanguageClientDiagnostic>>? DiagnosticsChanged;
    public event Action<LanguageServerSessionStatus>? SessionStatusChanged;
    public event Action<Uri>? DocumentBound;

    public void ConfigureForTesting(
        ILanguageServerTransport? customTransport = null,
        LanguageServerRestartPolicy? customRestartPolicy = null)
    {
        lock (stateLock)
        {
            if (customTransport is not null)
                transport = customTransport;
            if (customRestartPolicy is not null)
                restartPolicy = customRestartPolicy;
        }
    }

    public IReadOnlyList<LanguageServerConfigDiagnostic> GetConfigDiagnostics()
    {
        lock (stateLock)
            return configDiagnostics;
    }

    public IReadOnlyList<LanguageServerSessionStatus> GetStatuses()
    {
        lock (stateLock)
        {
            if (activeSessions.Count == 0)
            {
                // Report idle/blocked statuses for configured servers so callers can inspect untrusted blocks cleanly.
                var snapshot = getConfigSnapshot();
                var roots = ResolveActiveWorkspaceRoots(snapshot);
                var result = new List<LanguageServerSessionStatus>(currentDefinitions.Count);
                foreach (var def in currentDefinitions)
                {
                    string? blocked = null;
                    if (!def.Enabled)
                        blocked = "Disabled";
                    else if (!snapshot.IsWorkspaceTrusted)
                        blocked = "UntrustedWorkspace";
                    else if (roots.Count == 0 || !roots.Any(r => LanguageServerConfigParser.IsRootAuthorized(def, r, isWorkspaceTrusted: true)))
                        blocked = "RootNotAuthorized";

                    result.Add(new LanguageServerSessionStatus(
                        ServerId: def.Id,
                        State: LanguageServerSessionState.Idle,
                        Generation: 0,
                        WorkspaceEpoch: currentWorkspaceEpoch,
                        RootUri: roots.Count > 0 ? new Uri(roots[0]) : null,
                        Languages: def.Languages,
                        OpenDocumentCount: 0,
                        BlockedReason: blocked));
                }
                return result;
            }

            return activeSessions.Values.Select(static s => s.BuildStatus()).ToArray();
        }
    }

    public bool HasActiveCompletionForDocument(Uri documentUri, string? languageId = null)
    {
        ArgumentNullException.ThrowIfNull(documentUri);
        var key = NormalizeDocumentUriKey(documentUri);
        lock (stateLock)
        {
            foreach (var session in activeSessions.Values)
            {
                if (session.State == LanguageServerSessionState.Ready &&
                    session.Client is { IsRunning: true, SupportsCompletion: true } &&
                    session.HasBoundUriKey(key))
                {
                    return true;
                }
            }
            return false;
        }
    }

    public bool HasActiveCodeLensForDocument(Uri documentUri)
    {
        ArgumentNullException.ThrowIfNull(documentUri);
        var key = NormalizeDocumentUriKey(documentUri);
        lock (stateLock)
        {
            foreach (var session in activeSessions.Values)
            {
                if (session.State == LanguageServerSessionState.Ready &&
                    session.Client is { IsRunning: true, SupportsCodeLens: true } &&
                    session.HasBoundUriKey(key))
                {
                    return true;
                }
            }
            return false;
        }
    }

    public IReadOnlyList<LanguageClientDiagnostic> GetDiagnosticsForDocument(Uri documentUri)
    {
        ArgumentNullException.ThrowIfNull(documentUri);
        var items = diagnosticStore.GetDocumentDiagnostics(documentUri);
        return ToLanguageClientDiagnostics(items);
    }

    public IReadOnlyDictionary<Uri, IReadOnlyList<LanguageClientDiagnostic>> GetAllDiagnostics()
    {
        var snapshot = diagnosticStore.GetSnapshot();
        var map = new Dictionary<Uri, IReadOnlyList<LanguageClientDiagnostic>>(snapshot.FileGroups.Count);
        for (int i = 0; i < snapshot.FileGroups.Count; i++)
        {
            var group = snapshot.FileGroups[i];
            map[group.DocumentUri] = ToLanguageClientDiagnostics(group.Items);
        }
        return map;
    }

    public LanguageServerDocumentCounters? GetDocumentCounters(Uri documentUri)
    {
        ArgumentNullException.ThrowIfNull(documentUri);
        var key = NormalizeDocumentUriKey(documentUri);
        lock (stateLock)
            return documentCounters.TryGetValue(key, out var tracker) ? tracker.ToSnapshot() : null;
    }

    public IReadOnlyList<LanguageServerDocumentCounters> GetAllDocumentCounters()
    {
        lock (stateLock)
            return documentCounters.Values.Select(static t => t.ToSnapshot()).ToArray();
    }

    public void Start(long workspaceEpoch)
    {
        lock (stateLock)
        {
            if (disposed || detaching)
                return;
            started = true;
            currentWorkspaceEpoch = workspaceEpoch;
        }

        _ = ReconcileAllAsync(workspaceEpoch, forceRestartChangedWorkspace: false);
    }

    public void OnWorkspaceChanged(long newWorkspaceEpoch)
    {
        lock (stateLock)
        {
            if (disposed || detaching)
                return;
            currentWorkspaceEpoch = newWorkspaceEpoch;
        }

        diagnosticStore.ClearAll();
        _ = ReconcileAllAsync(newWorkspaceEpoch, forceRestartChangedWorkspace: true);
    }

    /// <summary>
    /// Adds or replaces a language server registered by an extension and reconciles sessions. User-configured servers keep
    /// precedence: extension servers are appended after them, so a user entry for the same language wins.
    /// </summary>
    public void SetExtensionLanguageServer(string extensionId, ExtensionLanguageServerRequest request)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(extensionId);
        ArgumentNullException.ThrowIfNull(request);
        lock (stateLock)
            extensionServers[ExtensionServerKey(extensionId, request.Id)] = (extensionId, request);
        OnConfigurationOrTrustChanged();
    }

    /// <summary>Removes one (or, with <paramref name="id"/> null, every) language server registered by an extension.</summary>
    public void RemoveExtensionLanguageServers(string extensionId, string? id = null)
    {
        bool removed = false;
        lock (stateLock)
        {
            foreach (var key in extensionServers.Keys.ToArray())
            {
                var entry = extensionServers[key];
                if (string.Equals(entry.ExtensionId, extensionId, StringComparison.OrdinalIgnoreCase) &&
                    (id is null || string.Equals(entry.Request.Id, id, StringComparison.Ordinal)))
                {
                    extensionServers.Remove(key);
                    removed = true;
                }
            }
        }
        if (removed)
            OnConfigurationOrTrustChanged();
    }

    private static string ExtensionServerKey(string extensionId, string id) => extensionId.Trim().ToLowerInvariant() + "/" + id.Trim();

    private LanguageServerConfigResolution WithExtensionServers(LanguageServerConfigResolution parsed, IReadOnlyList<string> activeRoots)
    {
        (string ExtensionId, ExtensionLanguageServerRequest Request)[] registrations;
        lock (stateLock)
            registrations = extensionServers.Values.ToArray();
        if (registrations.Length == 0)
            return parsed;

        var definitions = new List<LanguageServerDefinition>(parsed.Definitions);
        var diagnostics = new List<LanguageServerConfigDiagnostic>(parsed.Diagnostics);
        foreach (var (extensionId, request) in registrations)
        {
            if (LanguageServerConfigParser.TryBuildExtensionDefinition(
                    extensionId,
                    request.Id,
                    request.Languages,
                    request.Command,
                    request.Args,
                    request.Environment,
                    request.InitializationOptionsJson,
                    request.RootMarkers,
                    activeRoots,
                    out var definition,
                    out var reason))
            {
                if (!definitions.Any(d => string.Equals(d.Id, definition!.Id, StringComparison.OrdinalIgnoreCase)))
                    definitions.Add(definition!);
            }
            else
            {
                diagnostics.Add(new LanguageServerConfigDiagnostic(ExtensionServerKey(extensionId, request.Id), reason));
            }
        }
        return new LanguageServerConfigResolution(definitions, diagnostics);
    }

    public void OnConfigurationOrTrustChanged()
    {
        long epoch;
        lock (stateLock)
        {
            if (disposed || detaching || !started)
                return;
            epoch = currentWorkspaceEpoch;
        }

        _ = ReconcileAllAsync(epoch, forceRestartChangedWorkspace: false);
    }

    /// <summary>
    /// Notifies running language servers via <c>workspace/didChangeConfiguration</c> when language-relevant
    /// settings (such as <c>awacode.csharp.*</c> or <c>editor.inlayHints.*</c>) change without restarting servers.
    /// </summary>
    public void NotifyRunningServersConfigurationChanged(ConfigurationChangeEvent change)
    {
        ArgumentNullException.ThrowIfNull(change);

        bool affectsCSharp = change.AffectedKeys.Count == 0
            || change.AffectsConfiguration("awacode.csharp")
            || change.AffectsConfiguration("csharp")
            || change.AffectsConfiguration("editor.inlayHints");
        if (!affectsCSharp)
            return;

        LanguageClient[] targets;
        lock (stateLock)
        {
            if (disposed || detaching || !started || activeSessions.Count == 0)
                return;

            List<LanguageClient>? list = null;
            foreach (var session in activeSessions.Values)
            {
                if (session.State == LanguageServerSessionState.Ready &&
                    session.Client is { IsRunning: true } client &&
                    LanguageServerPresets.IsRoslynServer(session.Definition))
                {
                    list ??= [with(capacity: 2)];
                    list.Add(client);
                }
            }

            if (list is null || list.Count == 0)
                return;

            targets = [.. list];
        }

        for (int i = 0; i < targets.Length; i++)
        {
            try { targets[i].NotifyDidChangeConfiguration(AotJson.EmptyObjectElement); }
            catch { }
        }
    }

    public void OnDocumentSessionOpened(EditorSession docSession)
    {
        ArgumentNullException.ThrowIfNull(docSession);
        long epoch;
        lock (stateLock)
        {
            if (disposed || detaching || !started || docSession.IsDisposed)
                return;
            epoch = currentWorkspaceEpoch;
        }

        _ = BindDocumentIfEligibleAsync(docSession, epoch);
    }

    public void OnDocumentSessionSaved(EditorSession docSession, WorkingCopySave save)
    {
        ArgumentNullException.ThrowIfNull(docSession);
        if (docSession.IsDisposed || Volatile.Read(ref disposed) || Volatile.Read(ref detaching))
            return;

        var key = NormalizeDocumentUriKey(docSession.CanonicalUri);
        // Send the actual saved disk snapshot text (not newer in-memory dirty edits if v8 was typed while v7 saved).
        var savedText = docSession.Document.Saved.Text;

        string? docRealPath = null;
        string? docDirRealPath = null;
        if (docSession.CanonicalUri.IsFile)
        {
            try
            {
                docRealPath = LanguageServerConfigParser.NormalizePathWithRealTarget(docSession.CanonicalUri.LocalPath);
                if (Path.GetDirectoryName(docRealPath) is { Length: > 0 } dir)
                    docDirRealPath = LanguageServerConfigParser.NormalizePathWithRealTarget(dir);
            }
            catch
            {
            }
        }

        List<ManagedServerSession> boundTargets = [];
        List<LanguageClient> watchedTargets = [];
        lock (stateLock)
        {
            var epoch = currentWorkspaceEpoch;
            foreach (var server in activeSessions.Values)
            {
                bool isBound = server.HasBoundUriKey(key);
                if (isBound)
                    boundTargets.Add(server);

                if (server.WorkspaceEpoch == epoch &&
                    server.State == LanguageServerSessionState.Ready &&
                    server.Client is { IsRunning: true } runningClient)
                {
                    bool related = isBound || docRealPath is null;
                    if (!related && docRealPath is not null)
                    {
                        var serverRealRoot = LanguageServerConfigParser.NormalizePathWithRealTarget(server.RootPath);
                        related = LanguageServerConfigParser.IsPathEqualOrUnderDirectory(docRealPath, serverRealRoot) ||
                                  (docDirRealPath is not null && LanguageServerConfigParser.IsPathEqualOrUnderDirectory(serverRealRoot, docDirRealPath));
                    }

                    if (related)
                        watchedTargets.Add(runningClient);
                }
            }
        }

        for (int i = 0; i < boundTargets.Count; i++)
            boundTargets[i].NotifyDocumentSaved(key, savedText);

        if (watchedTargets.Count > 0)
        {
            LanguageClientFileEvent[] fileEvents = [new LanguageClientFileEvent(docSession.CanonicalUri, LanguageClientFileChangeType.Changed)];
            for (int i = 0; i < watchedTargets.Count; i++)
            {
                try { watchedTargets[i].NotifyDidChangeWatchedFiles(fileEvents); }
                catch { }
            }
        }
    }

    public void OnDocumentSessionDisposed(EditorSession docSession)
    {
        ArgumentNullException.ThrowIfNull(docSession);
        var key = NormalizeDocumentUriKey(docSession.CanonicalUri);

        List<ManagedServerSession> affected = [];
        lock (stateLock)
        {
            foreach (var server in activeSessions.Values)
            {
                if (server.HasBoundOrQueuedUriKey(key))
                    affected.Add(server);
            }
        }

        foreach (var server in affected)
        {
            server.UnbindDocument(key, docSession.SessionId, sendClose: true);
            diagnosticStore.ClearDocument(docSession.CanonicalUri, providerId: server.Definition.Id);
        }
    }

    /// <summary>
    /// A document's language changed after it opened (for example <c>files.associations</c> or
    /// "Change Language Mode"): close it on all currently bound/queued servers so multi-language
    /// servers receive <c>didClose</c> + <c>didOpen</c> with the new <c>languageId</c> and
    /// higher-priority servers can take over, then rebind it via <see cref="OnDocumentSessionOpened"/>.
    /// </summary>
    public void OnDocumentSessionLanguageChanged(EditorSession docSession)
    {
        ArgumentNullException.ThrowIfNull(docSession);
        if (docSession.IsDisposed)
            return;

        var key = NormalizeDocumentUriKey(docSession.CanonicalUri);
        List<ManagedServerSession> affected = [];
        lock (stateLock)
        {
            if (disposed || detaching)
                return;

            foreach (var server in activeSessions.Values)
            {
                if (server.HasBoundOrQueuedUriKey(key))
                    affected.Add(server);
            }
        }

        foreach (var server in affected)
        {
            server.UnbindDocument(key, docSession.SessionId, sendClose: true);
            diagnosticStore.ClearDocument(docSession.CanonicalUri, providerId: server.Definition.Id);
        }

        OnDocumentSessionOpened(docSession);
    }

    public async Task<bool> WaitForServerReadyAsync(string serverId, CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);
        while (!cancellation.IsCancellationRequested)
        {
            Task? pendingWait = null;
            lock (stateLock)
            {
                if (disposed || detaching)
                    return false;

                foreach (var session in activeSessions.Values)
                {
                    if (!string.Equals(session.Definition.Id, serverId, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (session.State == LanguageServerSessionState.Ready)
                        return true;
                    if (session.State is LanguageServerSessionState.Failed or LanguageServerSessionState.Paused or LanguageServerSessionState.Stopped)
                        return false;
                    pendingWait = session.ReadySignalTask;
                    break;
                }
            }

            if (pendingWait is not null)
            {
                await pendingWait.WaitAsync(cancellation).ConfigureAwait(false);
            }
            else
            {
                await Task.Delay(25, cancellation).ConfigureAwait(false);
            }
        }

        cancellation.ThrowIfCancellationRequested();
        return false;
    }

    public async Task<bool> WaitForDocumentBoundAsync(Uri documentUri, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(documentUri);
        var key = NormalizeDocumentUriKey(documentUri);

        while (!cancellation.IsCancellationRequested)
        {
            lock (stateLock)
            {
                if (disposed || detaching)
                    return false;

                foreach (var session in activeSessions.Values)
                {
                    if (session.State == LanguageServerSessionState.Ready && session.IsDocumentOpenOnServer(key))
                        return true;
                }
            }

            await Task.Delay(25, cancellation).ConfigureAwait(false);
        }

        cancellation.ThrowIfCancellationRequested();
        return false;
    }

    public async Task RestartServerAsync(string serverId, CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);
        List<ManagedServerSession> toStop = [];
        long epoch;

        await lifecycleGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (disposed || detaching)
                return;

            lock (stateLock)
            {
                epoch = currentWorkspaceEpoch;
                foreach (var (key, session) in activeSessions.ToArray())
                {
                    if (string.Equals(session.Definition.Id, serverId, StringComparison.OrdinalIgnoreCase))
                    {
                        activeSessions.Remove(key);
                        toStop.Add(session);
                    }
                }
            }

            foreach (var session in toStop)
                await StopSessionAsync(session, cancellation).ConfigureAwait(false);
        }
        finally
        {
            lifecycleGate.Release();
        }

        await ReconcileAllAsync(epoch, forceRestartChangedWorkspace: false, cancellation).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<LanguageClientCompletionItem>> RequestCompletionsAsync(
        EditorSession docSession,
        int lineNumber,
        int column,
        string? triggerCharacter = null,
        CancellationToken cancellation = default)
    {
        if (TryFindReadyClientForDocument(docSession, out var client))
            return await docSession.Buffer.RequestCompletionsAsync(client, lineNumber, column, triggerCharacter, cancellation).ConfigureAwait(false);
        return [];
    }

    public async Task<LanguageClientHover?> RequestHoverAsync(
        EditorSession docSession,
        int lineNumber,
        int column,
        CancellationToken cancellation = default)
    {
        if (TryFindReadyClientForDocument(docSession, out var client))
            return await docSession.Buffer.RequestHoverAsync(client, lineNumber, column, cancellation).ConfigureAwait(false);
        return null;
    }

    public async Task<LanguageClientSignatureHelp?> RequestSignatureHelpAsync(
        EditorSession docSession,
        int lineNumber,
        int column,
        string? triggerCharacter = null,
        CancellationToken cancellation = default)
    {
        if (TryFindReadyClientForDocument(docSession, out var client))
            return await docSession.Buffer.RequestSignatureHelpAsync(client, lineNumber, column, triggerCharacter, cancellation).ConfigureAwait(false);
        return null;
    }

    public async Task<IReadOnlyList<LanguageClientLocation>> RequestDefinitionAsync(
        EditorSession docSession,
        int lineNumber,
        int column,
        CancellationToken cancellation = default)
    {
        if (!TryFindReadyClientForDocument(docSession, out var client))
            return [];

        var locations = await docSession.Buffer.RequestDefinitionAsync(client, lineNumber, column, cancellation).ConfigureAwait(false);
        return await MaterializeMetadataLocationsAsync(client, locations, cancellation).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<LanguageClientLocation>> RequestTypeDefinitionAsync(
        EditorSession session,
        int lineNumber,
        int column,
        CancellationToken ct = default) =>
        RequestNavigationLocationsForSessionAsync(
            session,
            lineNumber,
            column,
            static (client, uri, pos, token) => client.RequestTypeDefinitionAsync(uri, pos, token),
            ct);

    public Task<IReadOnlyList<LanguageClientLocation>> RequestImplementationAsync(
        EditorSession session,
        int lineNumber,
        int column,
        CancellationToken ct = default) =>
        RequestNavigationLocationsForSessionAsync(
            session,
            lineNumber,
            column,
            static (client, uri, pos, token) => client.RequestImplementationAsync(uri, pos, token),
            ct);

    public Task<IReadOnlyList<LanguageClientLocation>> RequestDeclarationAsync(
        EditorSession session,
        int lineNumber,
        int column,
        CancellationToken ct = default) =>
        RequestNavigationLocationsForSessionAsync(
            session,
            lineNumber,
            column,
            static (client, uri, pos, token) => client.RequestDeclarationAsync(uri, pos, token),
            ct);

    private async Task<IReadOnlyList<LanguageClientLocation>> RequestNavigationLocationsForSessionAsync(
        EditorSession session,
        int lineNumber,
        int column,
        Func<LanguageClient, string, LspPosition, CancellationToken, Task<IReadOnlyList<LspLocation>>> query,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.IsDisposed || session.Buffer.IsDisposed || !TryFindReadyClientForDocument(session, out var client))
            return [];

        var requestVersion = session.Buffer.Version;
        var docUri = session.CanonicalUri.IsAbsoluteUri ? session.CanonicalUri.AbsoluteUri : session.CanonicalUri.OriginalString;
        var lspPos = new LspPosition(Math.Max(0, lineNumber - 1), Math.Max(0, column - 1));
        var rawLocations = await query(client, docUri, lspPos, ct).ConfigureAwait(false);
        if (rawLocations.Count == 0 || session.IsDisposed || session.Buffer.IsDisposed || session.Buffer.Version != requestVersion)
            return [];

        var converted = new LanguageClientLocation[rawLocations.Count];
        for (int i = 0; i < rawLocations.Count; i++)
        {
            var loc = rawLocations[i];
            var normalizedUri = WorkspaceEditTransactionCoordinator.NormalizeFileUriString(loc.Uri);
            var targetUri = Uri.TryCreate(normalizedUri, UriKind.Absolute, out var abs)
                ? abs
                : new Uri(normalizedUri, UriKind.RelativeOrAbsolute);
            converted[i] = new LanguageClientLocation(
                targetUri,
                Math.Max(0, loc.Range.Start.Line) + 1,
                Math.Max(0, loc.Range.Start.Character) + 1,
                Math.Max(0, loc.Range.End.Line) + 1,
                Math.Max(0, loc.Range.End.Character) + 1);
        }

        return await MaterializeMetadataLocationsAsync(client, converted, ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<LanguageClientLocation>> MaterializeMetadataLocationsAsync(
        LanguageClient client,
        IReadOnlyList<LanguageClientLocation> locations,
        CancellationToken cancellation)
    {
        if (locations.Count == 0)
            return locations;

        List<LanguageClientLocation>? resolved = null;
        for (int i = 0; i < locations.Count; i++)
        {
            var loc = locations[i];
            var rawUri = loc.TargetUri.IsAbsoluteUri ? loc.TargetUri.OriginalString : loc.TargetUri.ToString();
            if (!loc.TargetUri.IsFile && metadataSourceStore.IsMetadataUri(rawUri))
            {
                var materializedPath = await metadataSourceStore.ResolveMetadataFilePathCoreAsync(client, rawUri, cancellation).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(materializedPath))
                {
                    resolved ??= [.. locations];
                    var lineOffset = metadataSourceStore.TryGetMetadataInfo(materializedPath, out var metaInfo)
                        ? metaInfo.HeaderLineCount
                        : 0;
                    resolved[i] = loc with
                    {
                        TargetUri = new Uri(materializedPath),
                        StartLineNumber = loc.StartLineNumber + lineOffset,
                        EndLineNumber = loc.EndLineNumber + lineOffset,
                    };
                }
            }
        }

        return resolved ?? locations;
    }

    /// <summary>Queries <c>textDocument/inlayHint</c> for <paramref name="filePath"/> and 0-based <paramref name="range"/>.</summary>
    public async Task<IReadOnlyList<LspInlayHint>> RequestInlayHintsAsync(
        string filePath,
        LspRange range,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(range);
        if (string.IsNullOrWhiteSpace(filePath) || Volatile.Read(ref disposed) || Volatile.Read(ref detaching))
            return [];

        if (!TryFindReadyClientForFilePath(filePath, out var client, out var documentUri))
            return [];

        return await client.RequestInlayHintsAsync(documentUri, range, ct).ConfigureAwait(false);
    }

    /// <summary>Queries <c>textDocument/codeLens</c> for <paramref name="filePath"/>.</summary>
    public async Task<IReadOnlyList<LspCodeLens>> RequestCodeLensesAsync(
        string filePath,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || Volatile.Read(ref disposed) || Volatile.Read(ref detaching))
            return [];

        if (!TryFindReadyClientForFilePath(filePath, out var client, out var documentUri))
            return [];

        return await client.RequestCodeLensesAsync(documentUri, ct).ConfigureAwait(false);
    }

    /// <summary>Resolves a lazy <see cref="LspCodeLens"/> via <c>codeLens/resolve</c> on the server owning <paramref name="filePath"/>.</summary>
    public async Task<LspCodeLens?> ResolveCodeLensAsync(
        string filePath,
        LspCodeLens lens,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lens);
        if (string.IsNullOrWhiteSpace(filePath) || Volatile.Read(ref disposed) || Volatile.Read(ref detaching))
            return null;

        if (!TryFindReadyClientForFilePath(filePath, out var client, out _))
            return null;

        return await client.ResolveCodeLensAsync(lens, ct).ConfigureAwait(false);
    }

    /// <summary>Queries <c>workspace/symbol</c> across all ready language servers supporting workspace symbols.</summary>
    public async Task<IReadOnlyList<LspWorkspaceSymbol>> RequestWorkspaceSymbolsAsync(
        string query,
        CancellationToken ct = default)
    {
        if (Volatile.Read(ref disposed) || Volatile.Read(ref detaching))
            return [];

        List<LanguageClient> targets = [];
        lock (stateLock)
        {
            foreach (var session in activeSessions.Values)
            {
                if (session.State == LanguageServerSessionState.Ready &&
                    session.Client is { IsRunning: true, SupportsWorkspaceSymbol: true } running)
                {
                    targets.Add(running);
                }
            }
        }

        if (targets.Count == 0)
            return [];

        if (targets.Count == 1)
            return await targets[0].RequestWorkspaceSymbolsAsync(query, ct).ConfigureAwait(false);

        var merged = new List<LspWorkspaceSymbol>();
        for (int i = 0; i < targets.Count; i++)
        {
            var items = await targets[i].RequestWorkspaceSymbolsAsync(query, ct).ConfigureAwait(false);
            if (items.Count > 0)
                merged.AddRange(items);
        }

        return merged;
    }

    /// <summary>
    /// Resolves a Roslyn / <c>csharp-ls</c> metadata Go-to-Definition URI (<c>csharp:/metadata/...</c>,
    /// <c>csharp-metadata:/...</c>, <c>roslyn-source-generated:/...</c>, or Roslyn temp <c>file://</c>)
    /// via <see cref="LspMetadataSourceStore"/> to a real readable read-only <c>.cs</c> file path.
    /// </summary>
    public async Task<string?> ResolveMetadataDefinitionAsync(
        string requestingFilePath,
        string targetUri,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(targetUri) || Volatile.Read(ref disposed) || Volatile.Read(ref detaching))
            return null;

        if (!metadataSourceStore.IsMetadataUri(targetUri))
            return null;

        TryFindReadyClientForFilePath(requestingFilePath, out var client, out _, allowCSharpFallback: true);
        return await metadataSourceStore.ResolveMetadataFilePathCoreAsync(client, targetUri, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<LanguageClientCodeAction>> RequestCodeActionsAsync(
        EditorSession docSession,
        int startLine,
        int startColumn,
        int endLine,
        int endColumn,
        string? onlyKind = null,
        int triggerKind = 1,
        CancellationToken cancellation = default)
    {
        if (TryFindReadyClientForDocument(docSession, out var client))
        {
            return await docSession.Buffer.RequestCodeActionsAsync(
                client,
                startLine,
                startColumn,
                endLine,
                endColumn,
                onlyKind,
                triggerKind,
                cancellation).ConfigureAwait(false);
        }
        return [];
    }

    public async Task<LanguageClientCodeAction?> ResolveCodeActionAsync(
        EditorSession docSession,
        LanguageClientCodeAction action,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (TryFindReadyClientForDocument(docSession, out var client))
            return await client.ResolveCodeActionAsync(action, cancellation).ConfigureAwait(false);
        return null;
    }

    public async Task<bool> ExecuteServerCommandAsync(
        EditorSession docSession,
        LanguageClientCommand command,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (TryFindReadyClientForDocument(docSession, out var client))
            return await client.ExecuteServerCommandAsync(command, cancellation).ConfigureAwait(false);
        return false;
    }

    public async Task<bool> ExecuteServerCommandAsync(
        string? serverId,
        LanguageClientCommand command,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        LanguageClient? targetClient = null;
        lock (stateLock)
        {
            foreach (var session in activeSessions.Values)
            {
                if (session.State != LanguageServerSessionState.Ready || session.Client is not { IsRunning: true } running)
                    continue;
                if (!string.IsNullOrWhiteSpace(serverId) &&
                    !string.Equals(session.Definition.Id, serverId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                targetClient = running;
                break;
            }
        }

        return targetClient is not null &&
               await targetClient.ExecuteServerCommandAsync(command, cancellation).ConfigureAwait(false);
    }

    public async Task<LanguageClientPrepareRenameResult?> RequestPrepareRenameAsync(
        EditorSession docSession,
        int lineNumber,
        int column,
        CancellationToken cancellation = default)
    {
        if (TryFindReadyClientForDocument(docSession, out var client))
            return await docSession.Buffer.RequestPrepareRenameAsync(client, lineNumber, column, cancellation).ConfigureAwait(false);
        return null;
    }

    public async Task<LanguageClientRenameResult?> RequestRenameAsync(
        EditorSession docSession,
        int lineNumber,
        int column,
        string newName,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(newName);
        if (TryFindReadyClientForDocument(docSession, out var client))
            return await docSession.Buffer.RequestRenameAsync(client, lineNumber, column, newName, cancellation).ConfigureAwait(false);
        return null;
    }

    public async Task<IReadOnlyList<LanguageClientLocation>> RequestReferencesAsync(
        EditorSession docSession,
        int lineNumber,
        int column,
        bool includeDeclaration = true,
        CancellationToken cancellation = default)
    {
        if (TryFindReadyClientForDocument(docSession, out var client))
            return await docSession.Buffer.RequestReferencesAsync(client, lineNumber, column, includeDeclaration, cancellation).ConfigureAwait(false);
        return [];
    }

    public async Task<IReadOnlyList<LanguageClientDocumentSymbol>> RequestDocumentSymbolsAsync(
        EditorSession docSession,
        CancellationToken cancellation = default)
    {
        if (TryFindReadyClientForDocument(docSession, out var client))
            return await docSession.Buffer.RequestDocumentSymbolsAsync(client, cancellation).ConfigureAwait(false);
        return [];
    }

    public async Task<IReadOnlyList<LanguageClientTextEdit>> RequestFormattingAsync(
        EditorSession docSession,
        int tabSize = 4,
        bool insertSpaces = true,
        CancellationToken cancellation = default)
    {
        if (TryFindReadyClientForDocument(docSession, out var client))
            return await docSession.Buffer.RequestFormattingAsync(client, tabSize, insertSpaces, cancellation).ConfigureAwait(false);
        return [];
    }

    public async Task<IReadOnlyList<LanguageClientDiagnostic>> RequestPullDiagnosticsAsync(
        EditorSession docSession,
        CancellationToken cancellation = default)
    {
        if (TryFindReadyClientForDocument(docSession, out var client))
            return await docSession.Buffer.RequestDiagnosticsAsync(client, cancellation).ConfigureAwait(false);
        return [];
    }

    public async Task<IReadOnlyDictionary<Uri, IReadOnlyList<LanguageClientDiagnostic>>> RequestWorkspaceDiagnosticsAsync(
        string? serverId = null,
        CancellationToken cancellation = default)
    {
        List<LanguageClient> targets = [];
        lock (stateLock)
        {
            foreach (var session in activeSessions.Values)
            {
                if (session.State != LanguageServerSessionState.Ready ||
                    session.Client is not { IsRunning: true, SupportsWorkspaceDiagnostics: true } running)
                {
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(serverId) &&
                    !string.Equals(session.Definition.Id, serverId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                targets.Add(running);
            }
        }

        if (targets.Count == 0)
            return new Dictionary<Uri, IReadOnlyList<LanguageClientDiagnostic>>();

        var merged = new Dictionary<Uri, IReadOnlyList<LanguageClientDiagnostic>>();
        for (int i = 0; i < targets.Count; i++)
        {
            var pulled = await targets[i].RequestWorkspaceDiagnosticsAsync(cancellation).ConfigureAwait(false);
            foreach (var (uri, diags) in pulled)
                merged[uri] = diags;
        }
        return merged;
    }

    public bool TryGetReadySessionStatusForDocument(EditorSession docSession, out LanguageServerSessionStatus status)
    {
        status = null!;
        if (docSession.IsDisposed)
            return false;

        var key = NormalizeDocumentUriKey(docSession.CanonicalUri);
        lock (stateLock)
        {
            foreach (var session in activeSessions.Values)
            {
                if (session.State == LanguageServerSessionState.Ready &&
                    session.Client is { IsRunning: true } &&
                    session.IsDocumentOpenOnServer(key))
                {
                    status = session.BuildStatus();
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Synchronous UI-safe teardown step called from <c>Workbench.DetachLanguageServicesForTeardown()</c>.
    /// Blocks new starts/rebinds and cancels pending reconnects without waiting on child processes on the UI thread.
    /// </summary>
    public void DetachForTeardown()
    {
        List<ManagedServerSession> snapshot;
        lock (stateLock)
        {
            if (detaching)
                return;
            detaching = true;
            started = false;
            snapshot = activeSessions.Values.ToList();
        }

        foreach (var session in snapshot)
            session.CancelPendingLifecycle();
    }

    /// <summary>
    /// Synchronously detaches active sessions and cleans up ephemeral materialized <c>[from metadata]</c> files.
    /// For orderly child-process shutdown, prefer <see cref="DisposeAsync"/>.
    /// </summary>
    public void Dispose()
    {
        DetachForTeardown();
        diagnosticStore.Changed -= OnDiagnosticStoreChanged;
        diagnosticStore.ClearAll();
        metadataSourceStore.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        DetachForTeardown();

        List<ManagedServerSession> toStop;
        await lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed)
                return;
            disposed = true;

            lock (stateLock)
            {
                toStop = activeSessions.Values.ToList();
                activeSessions.Clear();
            }

            diagnosticStore.Changed -= OnDiagnosticStoreChanged;
            diagnosticStore.ClearAll();

            foreach (var session in toStop)
                await StopSessionAsync(session, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            metadataSourceStore.Dispose();
            lifecycleGate.Release();
        }

        lifecycleGate.Dispose();
    }

    private bool TryFindReadyClientForDocument(EditorSession docSession, out LanguageClient client)
    {
        client = null!;
        if (docSession.IsDisposed)
            return false;

        var key = NormalizeDocumentUriKey(docSession.CanonicalUri);
        lock (stateLock)
        {
            foreach (var session in activeSessions.Values)
            {
                if (session.State == LanguageServerSessionState.Ready &&
                    session.Client is { IsRunning: true } running &&
                    session.IsDocumentOpenOnServer(key))
                {
                    client = running;
                    return true;
                }
            }
        }
        return false;
    }

    private bool TryFindReadyClientForFilePath(
        string? filePath,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out LanguageClient? client,
        out string documentUri,
        bool allowCSharpFallback = false)
    {
        client = null;
        documentUri = string.Empty;

        Uri? canonicalUri = null;
        string? uriKey = null;
        string? realFilePath = null;
        string? inferredLang = null;

        if (!string.IsNullOrWhiteSpace(filePath))
        {
            var trimmed = filePath.Trim();
            try
            {
                Uri rawUri = Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed) && parsed.IsFile
                    ? parsed
                    : new Uri(Path.GetFullPath(trimmed));
                canonicalUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(rawUri);
                documentUri = canonicalUri.AbsoluteUri;
                uriKey = NormalizeDocumentUriKey(canonicalUri);
                if (canonicalUri.IsFile)
                {
                    realFilePath = LanguageServerConfigParser.NormalizePathWithRealTarget(canonicalUri.LocalPath);
                    inferredLang = InferLanguageIdFromExtension(realFilePath);
                }
            }
            catch
            {
                documentUri = trimmed;
            }
        }

        lock (stateLock)
        {
            // 1. Exact bound open document match.
            if (uriKey is not null)
            {
                foreach (var session in activeSessions.Values)
                {
                    if (session.State == LanguageServerSessionState.Ready &&
                        session.Client is { IsRunning: true } running &&
                        (session.IsDocumentOpenOnServer(uriKey) || session.HasBoundUriKey(uriKey)))
                    {
                        client = running;
                        return true;
                    }
                }
            }

            // 2. Fallback: ready session owning the file's workspace root (and matching inferred language if known).
            if (realFilePath is not null)
            {
                LanguageClient? bestClient = null;
                int bestRootLen = -1;
                foreach (var session in activeSessions.Values)
                {
                    if (session.State != LanguageServerSessionState.Ready ||
                        session.Client is not { IsRunning: true } running)
                    {
                        continue;
                    }

                    if (inferredLang is not null && !session.Definition.SupportsLanguage(inferredLang))
                        continue;

                    var sessionRealRoot = LanguageServerConfigParser.NormalizePathWithRealTarget(session.RootPath);
                    if (LanguageServerConfigParser.IsPathEqualOrUnderDirectory(realFilePath, sessionRealRoot) &&
                        sessionRealRoot.Length > bestRootLen)
                    {
                        bestClient = running;
                        bestRootLen = sessionRealRoot.Length;
                    }
                }

                if (bestClient is not null)
                {
                    client = bestClient;
                    return true;
                }
            }

            // 3. Optional C# metadata fallback (e.g. nested Go-to-Definition from a materialized [from metadata] file).
            if (allowCSharpFallback)
            {
                foreach (var session in activeSessions.Values)
                {
                    if (session.State == LanguageServerSessionState.Ready &&
                        session.Client is { IsRunning: true } running &&
                        session.Definition.SupportsLanguage("csharp"))
                    {
                        client = running;
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static string? InferLanguageIdFromExtension(string filePath)
    {
        var ext = Path.GetExtension(filePath);
        if (string.IsNullOrEmpty(ext))
            return null;

        return ext.ToLowerInvariant() switch
        {
            ".cs" or ".csx" => "csharp",
            ".ts" => "typescript",
            ".tsx" => "typescriptreact",
            ".js" or ".mjs" or ".cjs" => "javascript",
            ".jsx" => "javascriptreact",
            ".py" or ".pyi" => "python",
            ".c" => "c",
            ".h" or ".hpp" or ".hh" or ".cc" or ".cpp" or ".cxx" => "cpp",
            _ => null,
        };
    }

    private async Task ReconcileAllAsync(
        long expectedWorkspaceEpoch,
        bool forceRestartChangedWorkspace,
        CancellationToken cancellation = default)
    {
        await lifecycleGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (disposed || detaching || !started)
                return;

            var snapshot = getConfigSnapshot();
            var activeRoots = ResolveActiveWorkspaceRoots(snapshot);
            var parsed = WithExtensionServers(LanguageServerConfigParser.ParseFromConfiguration(snapshot, activeRoots), activeRoots);

            lock (stateLock)
            {
                if (disposed || detaching || currentWorkspaceEpoch != expectedWorkspaceEpoch)
                    return;
                currentDefinitions = parsed.Definitions;
                configDiagnostics = parsed.Diagnostics;
            }

            foreach (var diag in parsed.Diagnostics)
            {
                diagnosticSink.RecordEvent(
                    DiagnosticCategory,
                    "config_rejected",
                    DiagnosticSeverity.Warning,
                    scopeId: scopeId,
                    epoch: expectedWorkspaceEpoch,
                    errorKind: diag.Reason.ToString(),
                    anonymousTargetId: diag.ServerId ?? diag.AnonymousTargetId);
            }

            var openDocs = getOpenSessions().Where(static s => !s.IsDisposed).ToArray();
            var desiredBindings = new Dictionary<LanguageServerSessionKey, (LanguageServerDefinition Def, string RootPath, List<EditorSession> Docs)>();

            if (snapshot.IsWorkspaceTrusted && parsed.Definitions.Count > 0 && activeRoots.Count > 0)
            {
                foreach (var doc in openDocs)
                {
                    var docRoot = ResolveDocumentRoot(snapshot, doc.CanonicalUri, activeRoots);
                    if (docRoot is null)
                        continue;

                    if (!TryResolveServerAndEffectiveRoot(
                            parsed.Definitions,
                            doc.Buffer.LanguageId,
                            docRoot,
                            doc.CanonicalUri,
                            out var def,
                            out var effectiveRoot))
                    {
                        continue;
                    }

                    var key = BuildSessionKey(expectedWorkspaceEpoch, def, effectiveRoot);
                    if (!desiredBindings.TryGetValue(key, out var group))
                    {
                        group = (def, effectiveRoot, []);
                        desiredBindings[key] = group;
                    }
                    group.Docs.Add(doc);
                }
            }

            // Stop obsolete sessions (workspace switched, untrusted, config changed, or server removed/disabled).
            List<ManagedServerSession> obsolete = [];
            lock (stateLock)
            {
                foreach (var (key, existing) in activeSessions.ToArray())
                {
                    bool keep = !forceRestartChangedWorkspace &&
                                existing.WorkspaceEpoch == expectedWorkspaceEpoch &&
                                snapshot.IsWorkspaceTrusted &&
                                IsDefinitionStillValid(parsed.Definitions, existing.Definition, existing.RootPath) &&
                                existing.State is not (LanguageServerSessionState.Stopped or LanguageServerSessionState.Failed);

                    if (!keep)
                    {
                        activeSessions.Remove(key);
                        obsolete.Add(existing);
                    }
                }
            }

            foreach (var old in obsolete)
                await StopSessionAsync(old, cancellation).ConfigureAwait(false);

            // Ensure sessions exist and bind all matching open documents.
            foreach (var (key, (def, rootPath, docs)) in desiredBindings)
            {
                var serverSession = GetOrCreateSession(key, def, rootPath, expectedWorkspaceEpoch);
                foreach (var doc in docs)
                    serverSession.EnqueueOrAttachDocument(doc);
                _ = EnsureSessionStartedAsync(serverSession);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            diagnosticSink.RecordException(
                DiagnosticCategory,
                "reconcile_failed",
                ex,
                scopeId: scopeId,
                epoch: expectedWorkspaceEpoch);
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    private async Task BindDocumentIfEligibleAsync(EditorSession docSession, long expectedWorkspaceEpoch)
    {
        if (docSession.IsDisposed || Volatile.Read(ref disposed) || Volatile.Read(ref detaching))
            return;

        await lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed || detaching || !started || docSession.IsDisposed)
                return;

            var snapshot = getConfigSnapshot();
            if (!snapshot.IsWorkspaceTrusted)
                return;

            var activeRoots = ResolveActiveWorkspaceRoots(snapshot);
            if (activeRoots.Count == 0)
                return;

            IReadOnlyList<LanguageServerDefinition> defs;
            lock (stateLock)
            {
                if (currentWorkspaceEpoch != expectedWorkspaceEpoch)
                    return;
                if (currentDefinitions.Count == 0)
                {
                    var parsed = WithExtensionServers(LanguageServerConfigParser.ParseFromConfiguration(snapshot, activeRoots), activeRoots);
                    currentDefinitions = parsed.Definitions;
                    configDiagnostics = parsed.Diagnostics;
                }
                defs = currentDefinitions;
            }

            var docRoot = ResolveDocumentRoot(snapshot, docSession.CanonicalUri, activeRoots);
            if (docRoot is null)
                return;

            if (!TryResolveServerAndEffectiveRoot(
                    defs,
                    docSession.Buffer.LanguageId,
                    docRoot,
                    docSession.CanonicalUri,
                    out var def,
                    out var effectiveRoot))
            {
                return;
            }

            var key = BuildSessionKey(expectedWorkspaceEpoch, def, effectiveRoot);
            var serverSession = GetOrCreateSession(key, def, effectiveRoot, expectedWorkspaceEpoch);
            serverSession.EnqueueOrAttachDocument(docSession);
            _ = EnsureSessionStartedAsync(serverSession);
        }
        catch (Exception ex)
        {
            diagnosticSink.RecordException(DiagnosticCategory, "bind_document_failed", ex, scopeId: scopeId, epoch: expectedWorkspaceEpoch);
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    private ManagedServerSession GetOrCreateSession(
        LanguageServerSessionKey key,
        LanguageServerDefinition definition,
        string rootPath,
        long workspaceEpoch)
    {
        lock (stateLock)
        {
            if (activeSessions.TryGetValue(key, out var existing) &&
                existing.State is not (LanguageServerSessionState.Stopped or LanguageServerSessionState.Failed))
            {
                return existing;
            }

            var generation = Interlocked.Increment(ref nextGeneration);
            var created = new ManagedServerSession(
                this,
                key,
                definition,
                rootPath,
                generation,
                workspaceEpoch);
            activeSessions[key] = created;
            return created;
        }
    }

    private async Task EnsureSessionStartedAsync(ManagedServerSession session)
    {
        if (!session.TryBeginStart(out var startCt))
            return;

        LanguageServerTransportConnection? connection = null;
        LanguageClient? client = null;
        LspNotificationInjectingStream? roslynOutputStream = null;
        try
        {
            ILanguageServerTransport activeTransport;
            lock (stateLock)
                activeTransport = transport;

            connection = await activeTransport.StartAsync(session.Definition, session.RootPath, startCt).ConfigureAwait(false);
            if (startCt.IsCancellationRequested || !IsSessionActive(session))
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                return;
            }

            session.SetInitializing(connection);

            SynchronizationContext? syncCtx = uiDispatcher is { IsAlive: true } gate
                ? new DispatcherSynchronizationContext(gate, () => IsSessionActive(session))
                : null;

            bool isRoslyn = LanguageServerPresets.IsRoslynServer(session.Definition);
            var effectiveInitOptions = string.IsNullOrWhiteSpace(session.Definition.InitializationOptionsJson) &&
                                       isRoslyn
                ? LanguageServerPresets.RoslynDefaultInitializationOptionsJson
                : session.Definition.InitializationOptionsJson;

            var rootUri = new Uri(session.RootPath);
            var workspaceFolderUris = BuildClientWorkspaceFolderUris(rootUri, getConfigSnapshot());
            var clientOptions = new LanguageClientOptions
            {
                Name = $"lsp:{session.Definition.Id}:{session.Generation}",
                ClientName = "AwA.Code",
                ClientVersion = "1.0.0",
                RootUri = rootUri,
                WorkspaceFolders = workspaceFolderUris,
                SynchronizationContext = syncCtx,
                InitializationOptions = effectiveInitOptions,
                ShutdownTimeout = session.Definition.ShutdownTimeout,
                ConfigurationProvider = (section, scopeUri) => ResolveServerConfiguration(session.Definition, section, scopeUri),
                ApplyWorkspaceEditAsync = applyWorkspaceEditHandler is null
                    ? null
                    : (edit, ct) =>
                    {
                        if (!IsSessionActive(session))
                            return Task.FromResult(new LanguageClientApplyEditResult(false, "Language server session is no longer active."));
                        return applyWorkspaceEditHandler(session.Definition.Id, session.WorkspaceEpoch, edit, ct);
                    },
            };

            client = new LanguageClient(clientOptions);
            client.DiagnosticsPublished += (_, args) => OnSessionDiagnosticsPublished(session, args);
            client.ProtocolEvent += evt => OnSessionProtocolEvent(session, evt);
            client.CapabilitiesChanged += (_, _) => OnSessionCapabilitiesChanged(session);
            client.ProjectInitializationCompleted += (_, _) => OnSessionProjectInitializationCompleted(session);
            client.Disconnected += (_, _) => OnSessionDisconnectedUnexpectedly(session);

            if (isRoslyn)
                roslynOutputStream = new LspNotificationInjectingStream(connection.Output);

            await client.StartAsync(connection.Input, roslynOutputStream ?? connection.Output, startCt).ConfigureAwait(false);
            if (startCt.IsCancellationRequested || !IsSessionActive(session))
            {
                await client.DisposeAsync().ConfigureAwait(false);
                try { roslynOutputStream?.Dispose(); } catch { }
                await connection.DisposeAsync().ConfigureAwait(false);
                return;
            }

            session.BindStartedClient(client, roslynOutputStream);
            if (session.Definition.Settings is { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null } settings)
            {
                try { client.NotifyDidChangeConfiguration(settings); }
                catch { }
            }

            if (roslynOutputStream is not null)
            {
                await SendInitialRoslynWorkspaceOpenAsync(session, roslynOutputStream, startCt).ConfigureAwait(false);
                if (startCt.IsCancellationRequested || !IsSessionActive(session))
                    return;
            }

            // Attach queued open documents (on UI thread when mounted so Arc MarkerService/LanguageFeatures stay UI-affine)
            // before publishing Ready status so listeners (and callers polling Ready) see bound documents immediately.
            await RunOnUiIfAliveAsync(() => session.AttachPendingDocumentsOnUiThread(), startCt).ConfigureAwait(false);
            if (startCt.IsCancellationRequested || !IsSessionActive(session))
                return;

            session.MarkReady(client);
            if (session.HasPendingDocuments)
            {
                await RunOnUiIfAliveAsync(() => session.AttachPendingDocumentsOnUiThread(), startCt).ConfigureAwait(false);
            }

            NotifyStatusChanged(session);
        }
        catch (OperationCanceledException)
        {
            if (client is not null)
                try { await client.DisposeAsync().ConfigureAwait(false); } catch { }
            if (roslynOutputStream is not null)
                try { roslynOutputStream.Dispose(); } catch { }
            if (connection is not null)
                try { await connection.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        catch (Exception ex)
        {
            var errorKind = DiagnosticSanitizer.ClassifyError(ex);
            diagnosticSink.RecordException(
                DiagnosticCategory,
                "session_start_failed",
                ex,
                scopeId: scopeId,
                epoch: session.WorkspaceEpoch,
                anonymousTargetId: DiagnosticSanitizer.SanitizeToken(session.Definition.Id));

            if (client is not null)
                try { await client.DisposeAsync().ConfigureAwait(false); } catch { }
            if (roslynOutputStream is not null)
                try { roslynOutputStream.Dispose(); } catch { }
            if (connection is not null)
                try { await connection.DisposeAsync().ConfigureAwait(false); } catch { }

            session.MarkStartFailed(errorKind);
            NotifyStatusChanged(session);
            ScheduleReconnectIfEligible(session, errorKind);
        }
    }

    private async Task SendInitialRoslynWorkspaceOpenAsync(
        ManagedServerSession session,
        LspNotificationInjectingStream stream,
        CancellationToken ct)
    {
        try
        {
            await stream.WaitForInitializedSentAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || !IsSessionActive(session))
                return;

            var openDocPaths = session.SnapshotTrackedDocumentPaths();
            var target = await Task.Run(
                () => RoslynWorkspaceLoader.DiscoverWorkspaceTargets(session.RootPath, openDocPaths),
                ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || !IsSessionActive(session))
                return;

            if (target.HasSolution)
            {
                session.RecordRoslynWorkspaceOpened(target.SolutionPath, []);
                await RoslynWorkspaceLoader.SendSolutionOpenAsync(stream, target.SolutionPath!, ct).ConfigureAwait(false);
            }
            else if (target.HasProjects)
            {
                session.RecordRoslynWorkspaceOpened(null, target.ProjectPaths);
                await RoslynWorkspaceLoader.SendProjectOpenAsync(stream, target.ProjectPaths, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            diagnosticSink.RecordException(
                DiagnosticCategory,
                "roslyn_workspace_open_failed",
                ex,
                scopeId: scopeId,
                epoch: session.WorkspaceEpoch,
                anonymousTargetId: DiagnosticSanitizer.SanitizeToken(session.Definition.Id));
        }
    }

    private void NotifyRoslynDocumentBoundForIncrementalProjectOpen(ManagedServerSession session, Uri documentUri)
    {
        if (!documentUri.IsFile || !IsSessionActive(session))
            return;

        if (!session.TryGetIncrementalRoslynProjectStream(out var stream))
            return;

        var docPath = WorkspaceEditTransactionCoordinator.GetNormalizedLocalPath(documentUri);
        var ct = session.LifecycleToken;
        _ = Task.Run(async () =>
        {
            try
            {
                var projectPath = RoslynWorkspaceLoader.FindNearestProjectForDocument(session.RootPath, docPath);
                if (string.IsNullOrWhiteSpace(projectPath) || ct.IsCancellationRequested || !IsSessionActive(session))
                    return;

                if (!session.TryMarkRoslynProjectOpened(projectPath))
                    return;

                await RoslynWorkspaceLoader.SendProjectOpenAsync(stream, [projectPath], ct).ConfigureAwait(false);
            }
            catch
            {
            }
        }, CancellationToken.None);
    }

    private void OnSessionDisconnectedUnexpectedly(ManagedServerSession session)
    {
        if (!IsSessionActive(session))
            return;

        ClearDiagnosticsForSession(session);
        if (!session.MarkDisconnected("Disconnected"))
            return;

        diagnosticSink.RecordEvent(
            DiagnosticCategory,
            "session_disconnected",
            DiagnosticSeverity.Warning,
            scopeId: scopeId,
            epoch: session.WorkspaceEpoch,
            anonymousTargetId: DiagnosticSanitizer.SanitizeToken(session.Definition.Id));

        NotifyStatusChanged(session);
        ScheduleReconnectIfEligible(session, "Disconnected");
    }

    private void ScheduleReconnectIfEligible(ManagedServerSession crashedSession, string failureKind)
    {
        LanguageServerRestartPolicy policy;
        int nextAttempt;
        lock (stateLock)
        {
            if (disposed || detaching || !started || currentWorkspaceEpoch != crashedSession.WorkspaceEpoch)
                return;
            if (!activeSessions.TryGetValue(crashedSession.Key, out var current) || !ReferenceEquals(current, crashedSession))
                return;

            policy = restartPolicy;
            nextAttempt = crashedSession.RestartAttempt + 1;
            if (nextAttempt > policy.MaxConsecutiveFailures)
            {
                crashedSession.MarkPaused(failureKind);
                NotifyStatusChanged(crashedSession);
                return;
            }
        }

        var delay = policy.GetDelayForAttempt(nextAttempt - 1) ?? TimeSpan.FromSeconds(1);
        crashedSession.MarkReconnecting(nextAttempt, failureKind);
        NotifyStatusChanged(crashedSession);

        var reconnectCt = crashedSession.LifecycleToken;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, reconnectCt).ConfigureAwait(false);
                if (reconnectCt.IsCancellationRequested || Volatile.Read(ref disposed) || Volatile.Read(ref detaching))
                    return;

                // Stop/dispose the crashed transport cleanly first.
                await crashedSession.DisposeResourcesAsync(CancellationToken.None).ConfigureAwait(false);

                ManagedServerSession? replacement = null;
                await lifecycleGate.WaitAsync(reconnectCt).ConfigureAwait(false);
                try
                {
                    if (disposed || detaching || !started)
                        return;

                    var snapshot = getConfigSnapshot();
                    if (!snapshot.IsWorkspaceTrusted)
                        return;

                    var sessionRealRoot = LanguageServerConfigParser.NormalizePathWithRealTarget(crashedSession.RootPath);
                    var liveDocs = getOpenSessions()
                        .Where(d => !d.IsDisposed &&
                                    crashedSession.Definition.SupportsLanguage(d.Buffer.LanguageId) &&
                                    (!d.CanonicalUri.IsFile ||
                                     LanguageServerConfigParser.IsPathEqualOrUnderDirectory(
                                         LanguageServerConfigParser.NormalizePathWithRealTarget(d.CanonicalUri.LocalPath),
                                         sessionRealRoot)))
                        .ToArray();
                    if (liveDocs.Length == 0)
                    {
                        lock (stateLock)
                        {
                            if (activeSessions.TryGetValue(crashedSession.Key, out var cur) && ReferenceEquals(cur, crashedSession))
                                activeSessions.Remove(crashedSession.Key);
                        }
                        return;
                    }

                    lock (stateLock)
                    {
                        if (!activeSessions.TryGetValue(crashedSession.Key, out var cur) || !ReferenceEquals(cur, crashedSession))
                            return;
                        if (currentWorkspaceEpoch != crashedSession.WorkspaceEpoch)
                            return;

                        var newGen = Interlocked.Increment(ref nextGeneration);
                        replacement = new ManagedServerSession(
                            this,
                            crashedSession.Key,
                            crashedSession.Definition,
                            crashedSession.RootPath,
                            newGen,
                            crashedSession.WorkspaceEpoch,
                            initialRestartAttempt: nextAttempt);
                        activeSessions[crashedSession.Key] = replacement;
                        foreach (var doc in liveDocs)
                            replacement.EnqueueOrAttachDocument(doc);
                    }
                }
                finally
                {
                    lifecycleGate.Release();
                }

                if (replacement is not null)
                    await EnsureSessionStartedAsync(replacement).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    private async Task StopSessionAsync(ManagedServerSession session, CancellationToken ct)
    {
        ClearDiagnosticsForSession(session);
        await RunOnUiIfAliveAsync(() => session.DetachBindingsOnUiThread(sendClose: true), ct).ConfigureAwait(false);
        await session.StopAndDisposeAsync(ct).ConfigureAwait(false);
        NotifyStatusChanged(session);
    }

    private void OnSessionCapabilitiesChanged(ManagedServerSession session)
    {
        if (!IsSessionActive(session))
            return;
        NotifyStatusChanged(session);
    }

    private void OnSessionProjectInitializationCompleted(ManagedServerSession session)
    {
        if (!IsSessionActive(session))
            return;
        NotifyStatusChanged(session);
    }

    private void OnSessionDiagnosticsPublished(ManagedServerSession session, LanguageClientDiagnosticsEventArgs args)
    {
        if (!IsSessionActive(session) || !args.AppliedToDocument)
            return;

        var entries = ToWorkspaceDiagnosticEntries(args.Diagnostics);
        diagnosticStore.Publish(
            providerId: session.Definition.Id,
            sessionGeneration: session.Generation,
            documentUri: args.DocumentUri,
            documentVersion: args.Version,
            diagnostics: entries);
    }

    private void OnDiagnosticStoreChanged(WorkspaceDiagnosticChangeEvent evt)
    {
        if (evt.AffectedDocumentUris is not { Count: > 0 } uris)
            return;

        for (int i = 0; i < uris.Count; i++)
        {
            var uri = uris[i];
            var current = GetDiagnosticsForDocument(uri);
            try { DiagnosticsChanged?.Invoke(uri, current); }
            catch { }
        }
    }

    private void OnSessionProtocolEvent(ManagedServerSession session, LanguageClientProtocolEvent evt)
    {
        var uriKey = NormalizeDocumentUriKey(evt.DocumentUri);
        lock (stateLock)
        {
            if (!documentCounters.TryGetValue(uriKey, out var tracker))
            {
                tracker = new DocumentCounterTracker(evt.DocumentUri, session.Definition.Id, session.Generation);
                documentCounters[uriKey] = tracker;
            }

            tracker.Record(session.Definition.Id, session.Generation, evt);
        }
    }

    private void ClearDiagnosticsForSession(ManagedServerSession session)
    {
        diagnosticStore.ClearProvider(session.Definition.Id, maxGeneration: session.Generation);
    }

    internal JsonElement? ResolveServerConfiguration(LanguageServerDefinition definition, string? section, Uri? scopeUri)
    {
        if (definition.Settings is { ValueKind: JsonValueKind.Object } serverSettings)
        {
            if (string.IsNullOrWhiteSpace(section))
                return serverSettings;

            // 1. Exact key match (covers "python", "pyright", "csharp|...", or flat dotted keys).
            if (serverSettings.TryGetProperty(section, out var direct))
                return direct;

            // 2. Recursive dotted path traversal (covers "python.analysis", "typescript.preferences", etc.).
            if (section.Contains('.', StringComparison.Ordinal) &&
                TryResolveDottedProperty(serverSettings, section, out var nested))
            {
                return nested;
            }
        }

        // 3. Fallback to workbench ConfigurationSnapshot (with optional scopeUri).
        if (!string.IsNullOrWhiteSpace(section))
        {
            var snap = getConfigSnapshot();
            if (snap.TryGetRaw(section, out var value, scopeUri) &&
                value.ValueKind != JsonValueKind.Undefined)
            {
                return value;
            }

            // 4. Harmonize awacode.csharp.* settings and Roslyn default options for Roslyn servers.
            if (LanguageServerPresets.IsRoslynServer(definition))
            {
                if (TryResolveHarmonizedRoslynSetting(snap, section, scopeUri, out var harmonized))
                    return harmonized;

                if (LanguageServerPresets.TryGetRoslynDefaultSetting(section, out var roslynDefault))
                    return roslynDefault;
            }
        }

        // 5. Unknown section -> null (preserves 1:1 array length for multi-section queries such as Roslyn).
        return null;
    }

    internal static bool TryResolveHarmonizedRoslynSetting(
        ConfigurationSnapshot snap,
        string section,
        Uri? scopeUri,
        out JsonElement resolved)
    {
        resolved = default;
        if (string.Equals(section, "csharp|code_lens.dotnet_enable_references_code_lens", StringComparison.Ordinal))
        {
            return snap.TryGetRaw("awacode.csharp.enableCodeLensReferences", out resolved, scopeUri) &&
                   resolved.ValueKind is JsonValueKind.True or JsonValueKind.False;
        }

        if (section.StartsWith("csharp|inlay_hints.dotnet_enable_inlay_hints_for_", StringComparison.Ordinal))
        {
            return TryResolveHarmonizedInlayHintFlag(
                snap,
                scopeUri,
                masterKey: "awacode.csharp.inlayHints.enableInlayHintsForParameters",
                legacyMasterKey: "awacode.csharp.enableInlayHintsForParameters",
                specificKey: section switch
                {
                    "csharp|inlay_hints.dotnet_enable_inlay_hints_for_literal_parameters" => "awacode.csharp.inlayHints.enableInlayHintsForLiteralParameters",
                    "csharp|inlay_hints.dotnet_enable_inlay_hints_for_object_creation_parameters" => "awacode.csharp.inlayHints.enableInlayHintsForObjectCreationParameters",
                    _ => null,
                },
                out resolved);
        }

        if (section.StartsWith("csharp|inlay_hints.csharp_enable_inlay_hints_for_", StringComparison.Ordinal))
        {
            return TryResolveHarmonizedInlayHintFlag(
                snap,
                scopeUri,
                masterKey: "awacode.csharp.inlayHints.enableInlayHintsForTypes",
                legacyMasterKey: "awacode.csharp.enableInlayHintsForTypes",
                specificKey: section switch
                {
                    "csharp|inlay_hints.csharp_enable_inlay_hints_for_implicit_variable_types" => "awacode.csharp.inlayHints.enableInlayHintsForImplicitVariableTypes",
                    "csharp|inlay_hints.csharp_enable_inlay_hints_for_lambda_parameter_types" => "awacode.csharp.inlayHints.enableInlayHintsForLambdaParameterTypes",
                    _ => null,
                },
                out resolved);
        }

        if (string.Equals(section, "csharp|background_analysis.dotnet_analyzer_diagnostics_scope", StringComparison.Ordinal) &&
            snap.TryGetRaw("awacode.csharp.enableRoslynAnalyzers", out var analyzerFlag, scopeUri) &&
            analyzerFlag.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            using var doc = JsonDocument.Parse(analyzerFlag.ValueKind == JsonValueKind.True ? "\"fullSolution\"" : "\"none\"");
            resolved = doc.RootElement.Clone();
            return true;
        }

        return false;
    }

    private static bool TryResolveHarmonizedInlayHintFlag(
        ConfigurationSnapshot snap,
        Uri? scopeUri,
        string masterKey,
        string legacyMasterKey,
        string? specificKey,
        out JsonElement resolved)
    {
        resolved = default;
        bool hasMaster = TryReadBooleanSetting(snap, masterKey, scopeUri, out bool masterValue);
        bool hasLegacy = TryReadBooleanSetting(snap, legacyMasterKey, scopeUri, out bool legacyValue);
        bool specificValue = true;
        bool hasSpecific = specificKey is not null && TryReadBooleanSetting(snap, specificKey, scopeUri, out specificValue);
        if (!hasSpecific)
            specificValue = true;

        if (!hasMaster && !hasLegacy && !hasSpecific)
            return false;

        bool effectiveMaster = (!hasMaster || masterValue) && (!hasLegacy || legacyValue);
        bool effective = effectiveMaster && specificValue;
        resolved = AotJson.Element(effective);
        return true;
    }

    private static bool TryReadBooleanSetting(
        ConfigurationSnapshot snap,
        string key,
        Uri? scopeUri,
        out bool value)
    {
        if (snap.TryGetRaw(key, out var raw, scopeUri) &&
            raw.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            value = raw.ValueKind == JsonValueKind.True;
            return true;
        }

        value = false;
        return false;
    }

    private static bool TryResolveDottedProperty(JsonElement root, string section, out JsonElement resolved)
    {
        var current = root;
        int start = 0;
        while (start <= section.Length)
        {
            if (current.ValueKind != JsonValueKind.Object)
            {
                resolved = default;
                return false;
            }

            var remaining = section[start..];
            if (remaining.Length > 0 && current.TryGetProperty(remaining, out var literalMatch))
            {
                resolved = literalMatch;
                return true;
            }

            int dot = section.IndexOf('.', start);
            if (dot < 0)
            {
                resolved = default;
                return false;
            }

            var segment = section[start..dot];
            if (segment.Length == 0 || !current.TryGetProperty(segment, out current))
            {
                resolved = default;
                return false;
            }

            start = dot + 1;
        }

        resolved = default;
        return false;
    }

    private static bool TryResolveServerAndEffectiveRoot(
        IReadOnlyList<LanguageServerDefinition> definitions,
        string languageId,
        string workspaceRoot,
        Uri canonicalDocUri,
        out LanguageServerDefinition definition,
        out string effectiveRoot)
    {
        definition = null!;
        effectiveRoot = string.Empty;

        if (string.IsNullOrWhiteSpace(languageId) || string.IsNullOrWhiteSpace(workspaceRoot))
            return false;

        var normalizedWorkspaceRoot = LanguageServerConfigParser.NormalizePathWithRealTarget(workspaceRoot);

        for (int i = 0; i < definitions.Count; i++)
        {
            var def = definitions[i];
            if (!def.Enabled || !def.SupportsLanguage(languageId))
                continue;

            var markers = def.RootMarkers is { Count: > 0 }
                ? def.RootMarkers
                : ResolvePresetRootMarkers(languageId, def.Languages);

            var candidateRoot = canonicalDocUri.IsFile && markers.Count > 0
                ? ResolveCandidateProjectRoot(def, workspaceRoot, canonicalDocUri.LocalPath, markers)
                : normalizedWorkspaceRoot;

            if (!LanguageServerConfigParser.IsPathEqualOrUnderDirectory(candidateRoot, normalizedWorkspaceRoot))
                candidateRoot = normalizedWorkspaceRoot;

            if (LanguageServerConfigParser.IsRootAuthorized(def, candidateRoot, isWorkspaceTrusted: true))
            {
                definition = def;
                effectiveRoot = candidateRoot;
                return true;
            }
        }

        return false;
    }

    internal static string ResolveCandidateProjectRoot(
        LanguageServerDefinition definition,
        string workspaceRoot,
        string documentPath,
        IReadOnlyList<string> markers)
    {
        if ((LanguageServerPresets.IsRoslynServer(definition) || LanguageServerPresets.IsCSharpLsServer(definition)) &&
            HasSolutionRootMarker(markers) &&
            RoslynWorkspaceLoader.TryResolveNearestSolutionRoot(workspaceRoot, documentPath, out var solutionRoot))
        {
            return solutionRoot;
        }

        return LanguageServerPresets.ResolveEffectiveProjectRoot(workspaceRoot, documentPath, markers);
    }

    private static bool HasSolutionRootMarker(IReadOnlyList<string> markers)
    {
        for (int i = 0; i < markers.Count; i++)
        {
            var m = markers[i]?.Trim();
            if (string.Equals(m, "*.slnx", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(m, "*.sln", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static IReadOnlyList<string> ResolvePresetRootMarkers(string languageId, IReadOnlyList<string> definitionLanguages)
    {
        var byLang = LanguageServerPresets.GetDefaultRootMarkersForLanguages([languageId]);
        return byLang.Count > 0
            ? byLang
            : LanguageServerPresets.GetDefaultRootMarkersForLanguages(definitionLanguages);
    }

    private static WorkspaceDiagnosticEntry[] ToWorkspaceDiagnosticEntries(IReadOnlyList<LanguageClientDiagnostic> diagnostics)
    {
        if (diagnostics.Count == 0)
            return [];

        var entries = new WorkspaceDiagnosticEntry[diagnostics.Count];
        for (int i = 0; i < diagnostics.Count; i++)
        {
            var d = diagnostics[i];
            entries[i] = new WorkspaceDiagnosticEntry(
                StartLineNumber: d.StartLineNumber,
                StartColumn: d.StartColumn,
                EndLineNumber: d.EndLineNumber,
                EndColumn: d.EndColumn,
                Severity: (WorkspaceDiagnosticSeverity)(int)d.Severity,
                Message: d.Message,
                Source: d.Source,
                Code: d.Code);
        }
        return entries;
    }

    private static LanguageClientDiagnostic[] ToLanguageClientDiagnostics(IReadOnlyList<WorkspaceDiagnosticItem> items)
    {
        if (items.Count == 0)
            return [];

        var result = new LanguageClientDiagnostic[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            result[i] = new LanguageClientDiagnostic(
                StartLineNumber: item.StartLineNumber,
                StartColumn: item.StartColumn,
                EndLineNumber: item.EndLineNumber,
                EndColumn: item.EndColumn,
                Severity: (LanguageClientDiagnosticSeverity)(int)item.Severity,
                Message: item.Message,
                Source: item.Source,
                Code: item.Code);
        }
        return result;
    }

    private bool IsSessionActive(ManagedServerSession session)
    {
        lock (stateLock)
        {
            return !disposed &&
                   !detaching &&
                   currentWorkspaceEpoch == session.WorkspaceEpoch &&
                   activeSessions.TryGetValue(session.Key, out var current) &&
                   ReferenceEquals(current, session);
        }
    }

    private IReadOnlyList<string> ResolveActiveWorkspaceRoots(ConfigurationSnapshot snapshot)
    {
        if (snapshot.WorkspaceFolders.Count > 0)
            return snapshot.WorkspaceFolders.Select(static f => f.FullPath).ToArray();

        if (getFallbackWorkspaceRoot() is { Length: > 0 } fallback)
            return [Path.GetFullPath(fallback)];

        return [];
    }

    private static IReadOnlyList<Uri> BuildClientWorkspaceFolderUris(Uri primaryRootUri, ConfigurationSnapshot snapshot)
    {
        if (snapshot.WorkspaceFolders.Count <= 1)
            return [primaryRootUri];

        List<Uri> uris = [with(capacity: snapshot.WorkspaceFolders.Count + 1), primaryRootUri];
        HashSet<string> seen = [with(StringComparer.OrdinalIgnoreCase), primaryRootUri.AbsoluteUri];
        for (int i = 0; i < snapshot.WorkspaceFolders.Count; i++)
        {
            var candidate = snapshot.WorkspaceFolders[i].Uri;
            if (seen.Add(candidate.AbsoluteUri))
                uris.Add(candidate);
        }

        return uris;
    }

    private static string? ResolveDocumentRoot(
        ConfigurationSnapshot snapshot,
        Uri canonicalDocUri,
        IReadOnlyList<string> activeRoots)
    {
        if (snapshot.ResolveOwningFolder(canonicalDocUri) is { } matched)
            return matched.FullPath;

        if (!canonicalDocUri.IsFile)
            return null;

        var normalizedDoc = LanguageServerConfigParser.NormalizePathWithRealTarget(canonicalDocUri.LocalPath);
        string? best = null;
        int bestLen = -1;
        for (int i = 0; i < activeRoots.Count; i++)
        {
            var normalizedRoot = LanguageServerConfigParser.NormalizePathWithRealTarget(activeRoots[i]);
            if (LanguageServerConfigParser.IsPathEqualOrUnderDirectory(normalizedDoc, normalizedRoot) &&
                normalizedRoot.Length > bestLen)
            {
                best = activeRoots[i];
                bestLen = normalizedRoot.Length;
            }
        }
        return best;
    }

    private static bool IsDefinitionStillValid(
        IReadOnlyList<LanguageServerDefinition> currentDefs,
        LanguageServerDefinition existing,
        string rootPath)
    {
        for (int i = 0; i < currentDefs.Count; i++)
        {
            var d = currentDefs[i];
            if (string.Equals(d.Id, existing.Id, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(d.ConfigurationHash, existing.ConfigurationHash, StringComparison.Ordinal) &&
                LanguageServerConfigParser.IsRootAuthorized(d, rootPath, isWorkspaceTrusted: true))
            {
                return true;
            }
        }
        return false;
    }

    private static LanguageServerSessionKey BuildSessionKey(
        long workspaceEpoch,
        LanguageServerDefinition definition,
        string rootPath) =>
        new(
            WorkspaceKey: $"epoch:{workspaceEpoch}",
            ServerId: definition.Id,
            RootSetKey: LanguageServerConfigParser.NormalizePathWithRealTarget(rootPath),
            ConfigurationHash: definition.ConfigurationHash);

    internal static string NormalizeDocumentUriKey(Uri uri)
    {
        var canonical = WorkspaceEditTransactionCoordinator.CanonicalizeUri(uri);
        if (!canonical.IsFile)
            return WorkspaceEditTransactionCoordinator.CanonicalUriKey(canonical);

        var realPath = LanguageServerConfigParser.NormalizePathWithRealTarget(canonical.LocalPath);
        return OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? realPath.ToLowerInvariant()
            : realPath;
    }

    private async Task RunOnUiIfAliveAsync(Action action, CancellationToken ct)
    {
        if (uiDispatcher is not { IsAlive: true } gate)
        {
            action();
            return;
        }

        try
        {
            await gate.InvokeAsync(
                () =>
                {
                    action();
                    return true;
                },
                expectedEpoch: null,
                cancellation: ct,
                category: DiagnosticCategory,
                operationName: "lsp.ui_attach").ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void NotifyStatusChanged(ManagedServerSession session)
    {
        try { SessionStatusChanged?.Invoke(session.BuildStatus()); }
        catch { }
    }

    private void NotifyDocumentBound(Uri canonicalUri)
    {
        if (Volatile.Read(ref detaching) || Volatile.Read(ref disposed))
            return;
        try { DocumentBound?.Invoke(canonicalUri); }
        catch { }
    }

    private sealed class DocumentCounterTracker(Uri uri, string serverId, long generation)
    {
        private Uri documentUri = uri;
        private string serverId = serverId;
        private long sessionGeneration = generation;
        private int didOpenCount;
        private int didChangeCount;
        private int didSaveCount;
        private int didCloseCount;
        private int publishedDiagnosticsCount;
        private int? lastSentVersion;
        private bool isOpen;

        public void Record(string activeServerId, long activeGen, LanguageClientProtocolEvent evt)
        {
            documentUri = evt.DocumentUri;
            serverId = activeServerId;
            sessionGeneration = activeGen;
            if (evt.Version.HasValue)
                lastSentVersion = evt.Version;

            switch (evt.Kind)
            {
                case LanguageClientProtocolEventKind.DidOpen:
                    didOpenCount++;
                    isOpen = true;
                    break;
                case LanguageClientProtocolEventKind.DidChange:
                    didChangeCount++;
                    break;
                case LanguageClientProtocolEventKind.DidSave:
                    didSaveCount++;
                    break;
                case LanguageClientProtocolEventKind.DidClose:
                    didCloseCount++;
                    isOpen = false;
                    break;
                case LanguageClientProtocolEventKind.PublishDiagnostics:
                    publishedDiagnosticsCount++;
                    break;
            }
        }

        public LanguageServerDocumentCounters ToSnapshot() => new(
            documentUri,
            serverId,
            sessionGeneration,
            didOpenCount,
            didChangeCount,
            didSaveCount,
            didCloseCount,
            publishedDiagnosticsCount,
            lastSentVersion,
            isOpen);
    }

    private sealed class ManagedServerSession
    {
        private readonly WorkspaceLanguageServiceManager owner;
        private readonly Lock sessionLock = new();
        private readonly CancellationTokenSource lifecycleCts = new();
        private readonly TaskCompletionSource readySignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Dictionary<string, EditorSession> pendingDocs = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (long SessionId, EditorSession Doc, ILspDocumentBinding Binding)> boundDocs = new(StringComparer.Ordinal);

        private LanguageServerTransportConnection? connection;
        private LanguageClient? client;
        private LspNotificationInjectingStream? roslynOutputStream;
        private string? openedRoslynSolutionPath;
        private HashSet<string>? openedRoslynProjectKeys;
        private LanguageServerSessionState state = LanguageServerSessionState.Idle;
        private int restartAttempt;
        private string? lastFailureKind;

        public ManagedServerSession(
            WorkspaceLanguageServiceManager owner,
            LanguageServerSessionKey key,
            LanguageServerDefinition definition,
            string rootPath,
            long generation,
            long workspaceEpoch,
            int initialRestartAttempt = 0)
        {
            this.owner = owner;
            Key = key;
            Definition = definition;
            RootPath = rootPath;
            Generation = generation;
            WorkspaceEpoch = workspaceEpoch;
            restartAttempt = initialRestartAttempt;
        }

        public LanguageServerSessionKey Key { get; }
        public LanguageServerDefinition Definition { get; }
        public string RootPath { get; }
        public long Generation { get; }
        public long WorkspaceEpoch { get; }
        public CancellationToken LifecycleToken => lifecycleCts.Token;
        public Task ReadySignalTask => readySignal.Task;

        public LanguageServerSessionState State { get { lock (sessionLock) return state; } }
        public LanguageClient? Client { get { lock (sessionLock) return client; } }
        public int RestartAttempt { get { lock (sessionLock) return restartAttempt; } }

        public bool TryBeginStart(out CancellationToken ct)
        {
            lock (sessionLock)
            {
                if (state != LanguageServerSessionState.Idle || lifecycleCts.IsCancellationRequested)
                {
                    ct = CancellationToken.None;
                    return false;
                }
                state = LanguageServerSessionState.Starting;
                ct = lifecycleCts.Token;
                return true;
            }
        }

        public void SetInitializing(LanguageServerTransportConnection conn)
        {
            lock (sessionLock)
            {
                connection = conn;
                if (state == LanguageServerSessionState.Starting)
                    state = LanguageServerSessionState.Initializing;
            }
        }

        public bool HasPendingDocuments
        {
            get
            {
                lock (sessionLock)
                    return pendingDocs.Count > 0;
            }
        }

        public void BindStartedClient(LanguageClient startedClient, LspNotificationInjectingStream? roslynStream = null)
        {
            lock (sessionLock)
            {
                client = startedClient;
                roslynOutputStream = roslynStream;
            }
        }

        public string[] SnapshotTrackedDocumentPaths()
        {
            lock (sessionLock)
            {
                if (pendingDocs.Count == 0 && boundDocs.Count == 0)
                    return [];

                List<string> paths = [with(capacity: pendingDocs.Count + boundDocs.Count)];
                foreach (var doc in pendingDocs.Values)
                {
                    if (!doc.IsDisposed && doc.CanonicalUri.IsFile)
                        paths.Add(WorkspaceEditTransactionCoordinator.GetNormalizedLocalPath(doc.CanonicalUri));
                }
                foreach (var entry in boundDocs.Values)
                {
                    if (!entry.Doc.IsDisposed && entry.Doc.CanonicalUri.IsFile)
                        paths.Add(WorkspaceEditTransactionCoordinator.GetNormalizedLocalPath(entry.Doc.CanonicalUri));
                }
                return [.. paths];
            }
        }

        public void RecordRoslynWorkspaceOpened(string? solutionPath, IReadOnlyList<string> projectPaths)
        {
            lock (sessionLock)
            {
                if (!string.IsNullOrWhiteSpace(solutionPath))
                {
                    openedRoslynSolutionPath = solutionPath;
                    return;
                }

                if (projectPaths.Count > 0)
                {
                    openedRoslynProjectKeys ??= [with(capacity: projectPaths.Count, comparer: StringComparer.Ordinal)];
                    for (int i = 0; i < projectPaths.Count; i++)
                    {
                        var full = Path.GetFullPath(projectPaths[i]);
                        openedRoslynProjectKeys.Add(OperatingSystem.IsLinux() ? full : full.ToLowerInvariant());
                    }
                }
            }
        }

        public bool TryGetIncrementalRoslynProjectStream(
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out LspNotificationInjectingStream? stream)
        {
            lock (sessionLock)
            {
                if (roslynOutputStream is { } active && openedRoslynSolutionPath is null)
                {
                    stream = active;
                    return true;
                }
            }
            stream = null;
            return false;
        }

        public bool TryMarkRoslynProjectOpened(string projectPath)
        {
            var full = Path.GetFullPath(projectPath);
            var key = OperatingSystem.IsLinux() ? full : full.ToLowerInvariant();
            lock (sessionLock)
            {
                if (openedRoslynSolutionPath is not null)
                    return false;
                openedRoslynProjectKeys ??= [with(StringComparer.Ordinal)];
                return openedRoslynProjectKeys.Add(key);
            }
        }

        public void MarkReady(LanguageClient startedClient)
        {
            lock (sessionLock)
            {
                client = startedClient;
                state = LanguageServerSessionState.Ready;
                restartAttempt = 0;
                lastFailureKind = null;
            }
            readySignal.TrySetResult();
        }

        public void MarkStartFailed(string failureKind)
        {
            lock (sessionLock)
            {
                lastFailureKind = failureKind;
                if (state is not (LanguageServerSessionState.Stopping or LanguageServerSessionState.Stopped))
                    state = LanguageServerSessionState.Failed;
            }
            readySignal.TrySetResult();
        }

        public bool MarkDisconnected(string failureKind)
        {
            lock (sessionLock)
            {
                if (state is LanguageServerSessionState.Stopping or LanguageServerSessionState.Stopped or LanguageServerSessionState.Reconnecting or LanguageServerSessionState.Paused)
                    return false;
                lastFailureKind = failureKind;
                boundDocs.Clear();
                state = LanguageServerSessionState.Failed;
                return true;
            }
        }

        public void MarkReconnecting(int attempt, string failureKind)
        {
            lock (sessionLock)
            {
                restartAttempt = attempt;
                lastFailureKind = failureKind;
                if (state is not (LanguageServerSessionState.Stopping or LanguageServerSessionState.Stopped))
                    state = LanguageServerSessionState.Reconnecting;
            }
        }

        public void MarkPaused(string failureKind)
        {
            lock (sessionLock)
            {
                lastFailureKind = failureKind;
                if (state is not (LanguageServerSessionState.Stopping or LanguageServerSessionState.Stopped))
                    state = LanguageServerSessionState.Paused;
            }
            readySignal.TrySetResult();
        }

        public void EnqueueOrAttachDocument(EditorSession doc)
        {
            if (doc.IsDisposed)
                return;

            var uriKey = NormalizeDocumentUriKey(doc.CanonicalUri);
            ILspDocumentBinding? staleBinding = null;
            bool attachNow = false;
            lock (sessionLock)
            {
                if (boundDocs.TryGetValue(uriKey, out var existing))
                {
                    if (existing.SessionId == doc.SessionId)
                        return;

                    // Same URI reopened under a new EditorSession: dispose previous session's binding before reattaching.
                    boundDocs.Remove(uriKey);
                    staleBinding = existing.Binding;
                }

                pendingDocs[uriKey] = doc;
                attachNow = state == LanguageServerSessionState.Ready && client is { IsRunning: true };
            }

            if (staleBinding is not null)
            {
                try { staleBinding.Dispose(); } catch { }
            }

            if (attachNow)
            {
                _ = owner.RunOnUiIfAliveAsync(AttachPendingDocumentsOnUiThread, lifecycleCts.Token);
            }
        }

        public void AttachPendingDocumentsOnUiThread()
        {
            List<(string UriKey, EditorSession Doc)> toAttach;
            LanguageClient? activeClient;
            lock (sessionLock)
            {
                if ((state != LanguageServerSessionState.Ready && state != LanguageServerSessionState.Initializing) ||
                    client is not { IsRunning: true } running ||
                    pendingDocs.Count == 0)
                    return;

                activeClient = running;
                toAttach = [];
                foreach (var (uriKey, doc) in pendingDocs)
                {
                    if (!doc.IsDisposed && !boundDocs.ContainsKey(uriKey))
                        toAttach.Add((uriKey, doc));
                }
                pendingDocs.Clear();
            }

            foreach (var (uriKey, doc) in toAttach)
            {
                if (doc.IsDisposed || !activeClient.IsRunning)
                    continue;

                try
                {
                    var binding = doc.Buffer.AttachLanguageClient(activeClient, doc.CanonicalUri, doc.Buffer.LanguageId);
                    bool bound = false;
                    lock (sessionLock)
                    {
                        if ((state != LanguageServerSessionState.Ready && state != LanguageServerSessionState.Initializing) ||
                            !ReferenceEquals(client, activeClient))
                        {
                            binding.Dispose();
                            continue;
                        }
                        boundDocs[uriKey] = (doc.SessionId, doc, binding);
                        bound = true;
                    }

                    if (bound)
                    {
                        owner.NotifyRoslynDocumentBoundForIncrementalProjectOpen(this, doc.CanonicalUri);
                        owner.NotifyDocumentBound(doc.CanonicalUri);
                    }
                }
                catch (InvalidOperationException)
                {
                    // Document or client transitioned concurrently; ignore safely.
                }
            }
        }

        public void NotifyDocumentSaved(string uriKey, string savedText)
        {
            ILspDocumentBinding? binding;
            lock (sessionLock)
                binding = boundDocs.TryGetValue(uriKey, out var entry) ? entry.Binding : null;

            binding?.NotifyDidSave(savedText);
        }

        public void UnbindDocument(string uriKey, long expectedSessionId, bool sendClose)
        {
            ILspDocumentBinding? binding = null;
            lock (sessionLock)
            {
                if (pendingDocs.TryGetValue(uriKey, out var queued) && queued.SessionId == expectedSessionId)
                    pendingDocs.Remove(uriKey);
                if (boundDocs.TryGetValue(uriKey, out var entry) && entry.SessionId == expectedSessionId)
                {
                    boundDocs.Remove(uriKey);
                    binding = entry.Binding;
                }
            }

            if (binding is not null && sendClose)
            {
                try { binding.Dispose(); } catch { }
            }
        }

        public void DetachBindingsOnUiThread(bool sendClose)
        {
            List<ILspDocumentBinding> toDispose;
            lock (sessionLock)
            {
                pendingDocs.Clear();
                toDispose = boundDocs.Values.Select(static e => e.Binding).ToList();
                boundDocs.Clear();
            }

            if (sendClose)
            {
                foreach (var b in toDispose)
                {
                    try { b.Dispose(); } catch { }
                }
            }
        }

        public bool HasBoundUriKey(string uriKey)
        {
            lock (sessionLock)
                return boundDocs.ContainsKey(uriKey);
        }

        public bool HasBoundOrQueuedUriKey(string uriKey)
        {
            lock (sessionLock)
                return boundDocs.ContainsKey(uriKey) || pendingDocs.ContainsKey(uriKey);
        }

        public bool IsDocumentOpenOnServer(string uriKey)
        {
            lock (sessionLock)
                return boundDocs.TryGetValue(uriKey, out var entry) && entry.Binding.IsOpen;
        }

        public void CancelPendingLifecycle()
        {
            try { lifecycleCts.Cancel(); } catch (ObjectDisposedException) { }
            readySignal.TrySetResult();
        }

        public async Task DisposeResourcesAsync(CancellationToken ct)
        {
            LanguageClient? activeClient;
            LspNotificationInjectingStream? activeRoslynStream;
            LanguageServerTransportConnection? activeConnection;
            lock (sessionLock)
            {
                activeClient = client;
                client = null;
                activeRoslynStream = roslynOutputStream;
                roslynOutputStream = null;
                activeConnection = connection;
                connection = null;
            }

            if (activeClient is not null)
            {
                try { await activeClient.StopAsync(ct).ConfigureAwait(false); } catch { }
                try { activeClient.Dispose(); } catch { }
            }

            if (activeRoslynStream is not null)
            {
                try { activeRoslynStream.Dispose(); } catch { }
            }

            if (activeConnection is not null)
            {
                try { await activeConnection.DisposeAsync().ConfigureAwait(false); } catch { }
            }
        }

        public async Task StopAndDisposeAsync(CancellationToken ct)
        {
            lock (sessionLock)
            {
                if (state == LanguageServerSessionState.Stopped)
                    return;
                state = LanguageServerSessionState.Stopping;
            }

            CancelPendingLifecycle();
            await DisposeResourcesAsync(ct).ConfigureAwait(false);

            lock (sessionLock)
                state = LanguageServerSessionState.Stopped;
            lifecycleCts.Dispose();
        }

        public LanguageServerSessionStatus BuildStatus()
        {
            lock (sessionLock)
            {
                return new LanguageServerSessionStatus(
                    ServerId: Definition.Id,
                    State: state,
                    Generation: Generation,
                    WorkspaceEpoch: WorkspaceEpoch,
                    RootUri: new Uri(RootPath),
                    Languages: Definition.Languages,
                    OpenDocumentCount: boundDocs.Count,
                    ProcessId: connection?.ProcessId,
                    ServerName: client?.ServerName,
                    ServerVersion: client?.ServerVersion,
                    SupportsCompletion: client?.SupportsCompletion ?? false,
                    SupportsHover: client?.SupportsHover ?? false,
                    SupportsSignatureHelp: client?.SupportsSignatureHelp ?? false,
                    SupportsDefinition: client?.SupportsDefinition ?? false,
                    SupportsDidSave: client?.SupportsDidSave ?? false,
                    SupportsDidSaveIncludeText: client?.SupportsDidSaveIncludeText ?? false,
                    SupportsWorkspaceFolders: client?.SupportsWorkspaceFolders ?? false,
                    NegotiatedPositionEncoding: client?.NegotiatedPositionEncoding ?? "utf-16",
                    RestartAttempt: restartAttempt,
                    LastFailureKind: lastFailureKind,
                    SupportsCodeAction: client?.SupportsCodeAction ?? false,
                    SupportsCodeActionResolve: client?.SupportsCodeActionResolve ?? false,
                    SupportsRename: client?.SupportsRename ?? false,
                    SupportsRenamePrepare: client?.SupportsRenamePrepare ?? false,
                    SupportsReferences: client?.SupportsReferences ?? false,
                    SupportsDocumentSymbol: client?.SupportsDocumentSymbol ?? false,
                    SupportsFormatting: client?.SupportsFormatting ?? false,
                    SupportsPullDiagnostics: client?.SupportsPullDiagnostics ?? false);
            }
        }
    }
}

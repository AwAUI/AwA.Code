using AwA.Code.Core;
using AwA.Code.Core.Editing;
using AwAUI.UI;

namespace AwA.Code.Desktop;

/// <summary>
/// Generation-fenced Diagnostics, Language Features, and Text Editor Decorations coordinator
/// for <see cref="ExtensionRuntime"/>.
/// Bridges <c>MainThreadDiagnostics</c>, <c>MainThreadLanguageFeatures</c>, and
/// <c>MainThreadTextEditors</c> decorations from the MIT Code OSS Extension Host into
/// thread-safe state and high-level provider query methods for the Workbench shell.
/// </summary>
internal sealed partial class ExtensionRuntime
{
    private static readonly TimeSpan LanguageFeatureQueryTimeout = TimeSpan.FromSeconds(5);

    private sealed class CanonicalUriEqualityComparer : IEqualityComparer<Uri>
    {
        public static CanonicalUriEqualityComparer Instance { get; } = new();

        public bool Equals(Uri? x, Uri? y)
        {
            if (ReferenceEquals(x, y))
                return true;
            if (x is null || y is null)
                return false;
            return string.Equals(
                WorkspaceEditTransactionCoordinator.CanonicalUriKey(x),
                WorkspaceEditTransactionCoordinator.CanonicalUriKey(y),
                StringComparison.Ordinal);
        }

        public int GetHashCode(Uri obj) =>
            StringComparer.Ordinal.GetHashCode(WorkspaceEditTransactionCoordinator.CanonicalUriKey(obj));
    }

    private readonly Lock langDiagLock = new();
    private readonly Dictionary<string, Dictionary<Uri, IReadOnlyList<ExtensionDiagnosticMarker>>> diagnosticsByOwner = new(StringComparer.Ordinal);
    private readonly Dictionary<int, ExtensionLanguageFeatureRegistration> languageFeaturesByHandle = new();
    private readonly Dictionary<string, ExtensionDecorationTypeOptions> decorationTypesByKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, IReadOnlyList<ExtensionDecorationRange>>> editorDecorationsByUriKey = new(StringComparer.Ordinal);

    private long activeLangDiagGeneration;

    /// <summary>Language features and diagnostics of native hosts (each its own handle space), guarded by <see cref="langDiagLock"/>.</summary>
    private readonly Dictionary<HostSession, NativeLangDiagState> nativeLangDiag = new(ReferenceEqualityComparer.Instance);

    private sealed class NativeLangDiagState(HostSession session)
    {
        public HostSession Session { get; } = session;
        public Dictionary<int, ExtensionLanguageFeatureRegistration> Features { get; } = new();
        /// <summary>Keyed by the namespaced owner (<c>publisher.name/owner</c>).</summary>
        public Dictionary<string, Dictionary<Uri, IReadOnlyList<ExtensionDiagnosticMarker>>> Diagnostics { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>True when any host (Node or native) can answer language feature queries.</summary>
    public bool HasLanguageFeatureHosts
    {
        get
        {
            if (IsHostRunning)
                return true;
            lock (langDiagLock)
                return nativeLangDiag.Count > 0;
        }
    }
    private long languageFeaturesRevisionCounter;
    private long decorationsRevisionCounter;

    /// <summary>
    /// Raised whenever an extension updates or removes diagnostics for a specific (owner, documentUri).
    /// An empty marker list indicates that diagnostics for that document were cleared by that owner.
    /// </summary>
    public event Action<string, Uri, IReadOnlyList<ExtensionDiagnosticMarker>>? ExtensionDiagnosticsUpdated;

    /// <summary>
    /// Raised whenever an extension clears all diagnostics for an owner (or when the host resets/disconnects).
    /// </summary>
    public event Action<string>? ExtensionDiagnosticsCleared;

    /// <summary>
    /// Raised whenever registered extension language features or CodeLens/InlayHints refresh events change.
    /// </summary>
    public event Action? ExtensionLanguageFeaturesUpdated;

    /// <summary>
    /// Raised whenever extension text editor decoration types or applied ranges change.
    /// </summary>
    public event Action? ExtensionDecorationsUpdated;

    /// <summary>
    /// Monotonic revision bumped whenever a language feature provider is registered, unregistered,
    /// emits a refresh event (CodeLens / InlayHints), or resets on host generation change.
    /// </summary>
    public State<long> LanguageFeaturesRevision { get; } = new(0);

    /// <summary>
    /// Monotonic revision bumped whenever a decoration type is registered/removed, editor decorations change,
    /// or host generation resets.
    /// </summary>
    public State<long> DecorationsRevision { get; } = new(0);

    partial void AttachLanguageAndDiagnosticsBridge(HostSession session)
    {
        string[] previouslyTrackedOwners;
        bool hadFeatures;
        bool hadDecorations;

        lock (langDiagLock)
        {
            previouslyTrackedOwners = diagnosticsByOwner.Count > 0 ? [.. diagnosticsByOwner.Keys] : [];
            hadFeatures = languageFeaturesByHandle.Count > 0;
            hadDecorations = decorationTypesByKey.Count > 0 || editorDecorationsByUriKey.Count > 0;

            activeLangDiagGeneration = session.Generation;
            ClearLanguageAndDiagnosticsMapsLocked();

            if (hadFeatures)
                languageFeaturesRevisionCounter++;
            if (hadDecorations)
                decorationsRevisionCounter++;
        }

        NotifyClearedDiagnosticOwners(previouslyTrackedOwners);
        if (hadFeatures)
            PublishLanguageFeaturesRevisionOnUi();
        if (hadDecorations)
            PublishDecorationsRevisionOnUi();

        var client = session.Client;
        client.DiagnosticsChanged += batch => OnHostDiagnosticsChanged(session, batch);
        client.DiagnosticsCleared += ownerName => OnHostDiagnosticsCleared(session, ownerName);
        client.LanguageFeatureRegistered += reg => OnHostLanguageFeatureRegistered(session, reg);
        client.LanguageFeatureUnregistered += handle => OnHostLanguageFeatureUnregistered(session, handle);
        client.LanguageFeatureEventEmitted += (kind, eventHandle) => OnHostLanguageFeatureEvent(session, kind, eventHandle);
        client.DecorationTypeRegistered += opts => OnHostDecorationTypeRegistered(session, opts);
        client.DecorationTypeRemoved += key => OnHostDecorationTypeRemoved(session, key);
        client.EditorDecorationsChanged += evt => OnHostEditorDecorationsChanged(session, evt);
    }

    partial void ResetLanguageAndDiagnosticsForGeneration(long generation)
    {
        string[] clearedOwners;
        bool hadFeatures;
        bool hadDecorations;

        lock (langDiagLock)
        {
            if (activeLangDiagGeneration != generation)
                return;

            clearedOwners = diagnosticsByOwner.Count > 0 ? [.. diagnosticsByOwner.Keys] : [];
            hadFeatures = languageFeaturesByHandle.Count > 0;
            hadDecorations = decorationTypesByKey.Count > 0 || editorDecorationsByUriKey.Count > 0;

            activeLangDiagGeneration = 0;
            ClearLanguageAndDiagnosticsMapsLocked();

            if (hadFeatures)
                languageFeaturesRevisionCounter++;
            if (hadDecorations)
                decorationsRevisionCounter++;
        }

        NotifyClearedDiagnosticOwners(clearedOwners);
        if (hadFeatures)
            PublishLanguageFeaturesRevisionOnUi();
        if (hadDecorations)
            PublishDecorationsRevisionOnUi();
    }

    private void ClearLanguageAndDiagnosticsMapsLocked()
    {
        diagnosticsByOwner.Clear();
        languageFeaturesByHandle.Clear();
        decorationTypesByKey.Clear();
        editorDecorationsByUriKey.Clear();
    }

    private bool IsCurrentLangDiagGeneration(HostSession session) =>
        !disposed
        && !session.Stopping
        && Volatile.Read(ref activeLangDiagGeneration) == session.Generation;

    // ---- Diagnostics ----

    public IReadOnlyDictionary<string, IReadOnlyDictionary<Uri, IReadOnlyList<ExtensionDiagnosticMarker>>> GetAllExtensionDiagnosticsSnapshot()
    {
        lock (langDiagLock)
        {
            var snapshot = new Dictionary<string, IReadOnlyDictionary<Uri, IReadOnlyList<ExtensionDiagnosticMarker>>>(
                diagnosticsByOwner.Count,
                StringComparer.Ordinal);

            foreach (var (ownerId, byUri) in EnumerateAllDiagnosticOwnersLocked())
            {
                var uriCopy = new Dictionary<Uri, IReadOnlyList<ExtensionDiagnosticMarker>>(
                    byUri.Count,
                    CanonicalUriEqualityComparer.Instance);
                foreach (var (uri, markers) in byUri)
                    uriCopy[uri] = markers;
                snapshot[ownerId] = uriCopy;
            }

            return snapshot;
        }
    }

    public IReadOnlyList<ExtensionDiagnosticMarker> GetExtensionDiagnosticsForDocument(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        var canonical = WorkspaceEditTransactionCoordinator.CanonicalizeUri(uri);

        lock (langDiagLock)
        {
            List<ExtensionDiagnosticMarker>? collected = null;
            foreach (var (_, byUri) in EnumerateAllDiagnosticOwnersLocked())
            {
                if (!byUri.TryGetValue(canonical, out var markers) || markers.Count == 0)
                    continue;

                collected ??= [with(capacity: markers.Count)];
                for (int i = 0; i < markers.Count; i++)
                    collected.Add(markers[i]);
            }

            return collected is not null ? collected : [];
        }
    }

    private IEnumerable<KeyValuePair<string, Dictionary<Uri, IReadOnlyList<ExtensionDiagnosticMarker>>>> EnumerateAllDiagnosticOwnersLocked()
    {
        foreach (var entry in diagnosticsByOwner)
            yield return entry;
        foreach (var state in nativeLangDiag.Values)
        {
            foreach (var entry in state.Diagnostics)
                yield return entry;
        }
    }

    private void OnHostDiagnosticsChanged(HostSession session, ExtensionDiagnosticsBatch batch)
    {
        if (!IsCurrentLangDiagGeneration(session) || string.IsNullOrEmpty(batch.Owner))
            return;

        List<(Uri CanonicalUri, IReadOnlyList<ExtensionDiagnosticMarker> Markers)> updates = [with(capacity: batch.Entries.Count)];

        lock (langDiagLock)
        {
            if (!IsCurrentLangDiagGeneration(session))
                return;

            if (!diagnosticsByOwner.TryGetValue(batch.Owner, out var byUri))
            {
                byUri = new Dictionary<Uri, IReadOnlyList<ExtensionDiagnosticMarker>>(CanonicalUriEqualityComparer.Instance);
                diagnosticsByOwner[batch.Owner] = byUri;
            }

            for (int i = 0; i < batch.Entries.Count; i++)
            {
                var entry = batch.Entries[i];
                var canonical = WorkspaceEditTransactionCoordinator.CanonicalizeUri(entry.Uri);
                var markers = entry.Markers;
                if (markers.Count == 0)
                {
                    byUri.Remove(canonical);
                    updates.Add((canonical, []));
                }
                else
                {
                    byUri[canonical] = markers;
                    updates.Add((canonical, markers));
                }
            }

            if (byUri.Count == 0)
                diagnosticsByOwner.Remove(batch.Owner);
        }

        var handler = ExtensionDiagnosticsUpdated;
        if (handler is null)
            return;

        for (int i = 0; i < updates.Count; i++)
        {
            try
            {
                handler(batch.Owner, updates[i].CanonicalUri, updates[i].Markers);
            }
            catch
            {
                // Protect host event pump from subscriber exceptions.
            }
        }
    }

    private void OnHostDiagnosticsCleared(HostSession session, string ownerId)
    {
        if (!IsCurrentLangDiagGeneration(session) || string.IsNullOrEmpty(ownerId))
            return;

        lock (langDiagLock)
        {
            if (!IsCurrentLangDiagGeneration(session))
                return;
            diagnosticsByOwner.Remove(ownerId);
        }

        NotifyClearedDiagnosticOwners([ownerId]);
    }

    private void NotifyClearedDiagnosticOwners(IReadOnlyList<string> owners)
    {
        var handler = ExtensionDiagnosticsCleared;
        if (handler is null || owners.Count == 0)
            return;

        for (int i = 0; i < owners.Count; i++)
        {
            try
            {
                handler(owners[i]);
            }
            catch
            {
                // Protect host event pump from subscriber exceptions.
            }
        }
    }

    // ---- Language Feature Registrations & Queries ----

    public IReadOnlyList<ExtensionLanguageFeatureRegistration> GetRegisteredLanguageFeaturesSnapshot()
    {
        lock (langDiagLock)
        {
            if (languageFeaturesByHandle.Count == 0)
                return [];

            List<ExtensionLanguageFeatureRegistration> list = [with(capacity: languageFeaturesByHandle.Count)];
            foreach (var reg in languageFeaturesByHandle.Values)
                list.Add(reg);
            list.Sort(static (a, b) => a.Handle.CompareTo(b.Handle));
            return list;
        }
    }

    private void OnHostLanguageFeatureRegistered(HostSession session, ExtensionLanguageFeatureRegistration registration)
    {
        if (!IsCurrentLangDiagGeneration(session))
            return;

        lock (langDiagLock)
        {
            if (!IsCurrentLangDiagGeneration(session))
                return;

            languageFeaturesByHandle[registration.Handle] = registration;
            languageFeaturesRevisionCounter++;
        }

        PublishLanguageFeaturesRevisionOnUi();
    }

    private void OnHostLanguageFeatureUnregistered(HostSession session, int handle)
    {
        if (!IsCurrentLangDiagGeneration(session))
            return;

        bool removed;
        lock (langDiagLock)
        {
            if (!IsCurrentLangDiagGeneration(session))
                return;

            removed = languageFeaturesByHandle.Remove(handle);
            if (removed)
                languageFeaturesRevisionCounter++;
        }

        if (removed)
            PublishLanguageFeaturesRevisionOnUi();
    }

    private void OnHostLanguageFeatureEvent(HostSession session, string _kind, int _eventHandle)
    {
        if (!IsCurrentLangDiagGeneration(session))
            return;

        lock (langDiagLock)
        {
            if (!IsCurrentLangDiagGeneration(session))
                return;

            languageFeaturesRevisionCounter++;
        }

        PublishLanguageFeaturesRevisionOnUi();
    }

    public async Task<ExtensionHoverResult?> QueryExtensionHoverAsync(
        Uri uri,
        string languageId,
        int lineNumber,
        int column,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!TryGetLanguageFeatureContext(ExtensionLanguageFeatureKind.Hover, uri, languageId, null, out var canonicalUri, out var targets))
            return null;

        if (targets.Count == 1)
            return await InvokeSingleProviderSafeAsync(
                targets[0],
                (client, h, token) => client.ProvideHoverAsync(h, canonicalUri, lineNumber, column, token),
                (ExtensionHoverResult?)null,
                ct).ConfigureAwait(false);

        var tasks = new Task<ExtensionHoverResult?>[targets.Count];
        for (int i = 0; i < targets.Count; i++)
        {
            tasks[i] = InvokeSingleProviderSafeAsync(
                targets[i],
                (client, h, token) => client.ProvideHoverAsync(h, canonicalUri, lineNumber, column, token),
                (ExtensionHoverResult?)null,
                ct);
        }

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        List<string>? mergedContents = null;
        TextRange? range = null;
        for (int i = 0; i < results.Length; i++)
        {
            var r = results[i];
            if (r is null || r.Contents.Count == 0)
                continue;

            range ??= r.Range;
            mergedContents ??= [with(capacity: r.Contents.Count)];
            for (int j = 0; j < r.Contents.Count; j++)
                mergedContents.Add(r.Contents[j]);
        }

        return mergedContents is { Count: > 0 } ? new ExtensionHoverResult(mergedContents, range) : null;
    }

    public async Task<IReadOnlyList<ExtensionTextEdit>> QueryExtensionDocumentFormattingEditsAsync(
        Uri uri,
        string languageId,
        int tabSize,
        bool insertSpaces,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!TryGetLanguageFeatureContext(ExtensionLanguageFeatureKind.DocumentFormatting, uri, languageId, null, out var canonicalUri, out var targets))
            return [];

        // Query in registration order and return the first formatter that yields edits (VS Code semantics).
        for (int i = 0; i < targets.Count; i++)
        {
            var edits = await InvokeSingleProviderSafeAsync(
                targets[i],
                (client, h, token) => client.ProvideDocumentFormattingEditsAsync(h, canonicalUri, tabSize, insertSpaces, token),
                (IReadOnlyList<ExtensionTextEdit>)[],
                ct).ConfigureAwait(false);

            if (edits.Count > 0)
                return edits;
        }

        return [];
    }

    public async Task<IReadOnlyList<ExtensionCodeActionItem>> QueryExtensionCodeActionsAsync(
        Uri uri,
        string languageId,
        int startLine,
        int startCol,
        int endLine,
        int endCol,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!TryGetLanguageFeatureContext(ExtensionLanguageFeatureKind.CodeActions, uri, languageId, null, out var canonicalUri, out var targets))
            return [];

        return await QueryAggregateProvidersAsync(
            targets,
            (client, h, token) => client.ProvideCodeActionsAsync(h, canonicalUri, startLine, startCol, endLine, endCol, token),
            ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ExtensionCompletionItem>> QueryExtensionCompletionsAsync(
        Uri uri,
        string languageId,
        int lineNumber,
        int column,
        string? triggerCharacter = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!TryGetLanguageFeatureContext(ExtensionLanguageFeatureKind.Completion, uri, languageId, triggerCharacter, out var canonicalUri, out var targets))
            return [];

        return await QueryAggregateProvidersAsync(
            targets,
            (client, h, token) => client.ProvideCompletionItemsAsync(h, canonicalUri, lineNumber, column, triggerCharacter, token),
            ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ExtensionLocationItem>> QueryExtensionDefinitionAsync(
        Uri uri,
        string languageId,
        int lineNumber,
        int column,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!TryGetLanguageFeatureContext(ExtensionLanguageFeatureKind.Definition, uri, languageId, null, out var canonicalUri, out var targets))
            return [];

        return await QueryAggregateProvidersAsync(
            targets,
            (client, h, token) => client.ProvideDefinitionAsync(h, canonicalUri, lineNumber, column, token),
            ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ExtensionLocationItem>> QueryExtensionTypeDefinitionAsync(
        Uri uri,
        string languageId,
        int lineNumber,
        int column,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!TryGetLanguageFeatureContext(ExtensionLanguageFeatureKind.TypeDefinition, uri, languageId, null, out var canonicalUri, out var targets))
            return [];

        return await QueryAggregateProvidersAsync(
            targets,
            (client, h, token) => client.ProvideTypeDefinitionAsync(h, canonicalUri, lineNumber, column, token),
            ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ExtensionLocationItem>> QueryExtensionImplementationAsync(
        Uri uri,
        string languageId,
        int lineNumber,
        int column,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!TryGetLanguageFeatureContext(ExtensionLanguageFeatureKind.Implementation, uri, languageId, null, out var canonicalUri, out var targets))
            return [];

        return await QueryAggregateProvidersAsync(
            targets,
            (client, h, token) => client.ProvideImplementationAsync(h, canonicalUri, lineNumber, column, token),
            ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ExtensionLocationItem>> QueryExtensionDeclarationAsync(
        Uri uri,
        string languageId,
        int lineNumber,
        int column,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!TryGetLanguageFeatureContext(ExtensionLanguageFeatureKind.Declaration, uri, languageId, null, out var canonicalUri, out var targets))
            return [];

        return await QueryAggregateProvidersAsync(
            targets,
            (client, h, token) => client.ProvideDeclarationAsync(h, canonicalUri, lineNumber, column, token),
            ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ExtensionLocationItem>> QueryExtensionReferencesAsync(
        Uri uri,
        string languageId,
        int lineNumber,
        int column,
        bool includeDeclaration = true,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!TryGetLanguageFeatureContext(ExtensionLanguageFeatureKind.References, uri, languageId, null, out var canonicalUri, out var targets))
            return [];

        return await QueryAggregateProvidersAsync(
            targets,
            (client, h, token) => client.ProvideReferencesAsync(h, canonicalUri, lineNumber, column, includeDeclaration, token),
            ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ExtensionDocumentSymbolItem>> QueryExtensionDocumentSymbolsAsync(
        Uri uri,
        string languageId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!TryGetLanguageFeatureContext(ExtensionLanguageFeatureKind.DocumentSymbols, uri, languageId, null, out var canonicalUri, out var targets))
            return [];

        return await QueryAggregateProvidersAsync(
            targets,
            (client, h, token) => client.ProvideDocumentSymbolsAsync(h, canonicalUri, token),
            ct).ConfigureAwait(false);
    }

    public async Task<ExtensionSignatureHelpResult?> QueryExtensionSignatureHelpAsync(
        Uri uri,
        string languageId,
        int lineNumber,
        int column,
        string? triggerCharacter = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!TryGetLanguageFeatureContext(ExtensionLanguageFeatureKind.SignatureHelp, uri, languageId, triggerCharacter, out var canonicalUri, out var targets))
            return null;

        for (int i = 0; i < targets.Count; i++)
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(LanguageFeatureQueryTimeout);
                var res = await targets[i].Host.Client
                    .ProvideSignatureHelpAsync(targets[i].Handle, canonicalUri, lineNumber, column, triggerCharacter, timeoutCts.Token)
                    .ConfigureAwait(false);
                if (res is not null && res.Signatures.Count > 0)
                    return res;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch { }
        }
        return null;
    }

    public async Task<ExtensionPrepareRenameResult?> QueryExtensionPrepareRenameAsync(
        Uri uri,
        string languageId,
        int lineNumber,
        int column,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!TryGetLanguageFeatureContext(ExtensionLanguageFeatureKind.Rename, uri, languageId, null, out var canonicalUri, out var targets))
            return null;

        for (int i = 0; i < targets.Count; i++)
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(LanguageFeatureQueryTimeout);
                var res = await targets[i].Host.Client
                    .ResolveRenameLocationAsync(targets[i].Handle, canonicalUri, lineNumber, column, timeoutCts.Token)
                    .ConfigureAwait(false);
                if (res is not null)
                    return res;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch { }
        }
        return null;
    }

    public async Task<ExtensionRenameResult?> QueryExtensionRenameEditsAsync(
        Uri uri,
        string languageId,
        int lineNumber,
        int column,
        string newName,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentException.ThrowIfNullOrEmpty(newName);
        if (!TryGetLanguageFeatureContext(ExtensionLanguageFeatureKind.Rename, uri, languageId, null, out var canonicalUri, out var targets))
            return null;

        for (int i = 0; i < targets.Count; i++)
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(LanguageFeatureQueryTimeout);
                var res = await targets[i].Host.Client
                    .ProvideRenameEditsAsync(targets[i].Handle, canonicalUri, lineNumber, column, newName, timeoutCts.Token)
                    .ConfigureAwait(false);
                if (res is not null && (!string.IsNullOrWhiteSpace(res.RejectReason) || res.Edits.Count > 0))
                    return res;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch { }
        }
        return null;
    }

    public async Task<IReadOnlyList<ExtensionCodeLensItem>> QueryExtensionCodeLensesAsync(
        Uri uri,
        string languageId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!TryGetLanguageFeatureContext(ExtensionLanguageFeatureKind.CodeLens, uri, languageId, null, out var canonicalUri, out var targets))
            return [];

        return await QueryAggregateProvidersAsync(
            targets,
            (client, h, token) => client.ProvideCodeLensesAsync(h, canonicalUri, token),
            ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ExtensionInlayHintItem>> QueryExtensionInlayHintsAsync(
        Uri uri,
        string languageId,
        int startLine,
        int startCol,
        int endLine,
        int endCol,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!TryGetLanguageFeatureContext(ExtensionLanguageFeatureKind.InlayHints, uri, languageId, null, out var canonicalUri, out var targets))
            return [];

        return await QueryAggregateProvidersAsync(
            targets,
            (client, h, token) => client.ProvideInlayHintsAsync(h, canonicalUri, startLine, startCol, endLine, endCol, token),
            ct).ConfigureAwait(false);
    }

    public async Task<ExtensionSemanticTokensResult?> QueryExtensionDocumentSemanticTokensAsync(
        Uri uri,
        string languageId,
        Func<string, string>? resolveSemanticTokenType = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!TryGetLanguageFeatureContext(
                ExtensionLanguageFeatureKind.DocumentSemanticTokens,
                uri,
                languageId,
                triggerCharacter: null,
                out var canonicalUri,
                out var targets))
        {
            return null;
        }

        for (int i = 0; i < targets.Count; i++)
        {
            var target = targets[i];
            ExtensionSemanticTokensLegend? legend = null;
            lock (langDiagLock)
            {
                if (languageFeaturesByHandle.TryGetValue(target.Handle, out var reg))
                {
                    legend = reg.SemanticTokensLegend;
                }
                else if (nativeLangDiag.TryGetValue(target.Host, out var nativeState) &&
                         nativeState.Features.TryGetValue(target.Handle, out var nativeReg))
                {
                    legend = nativeReg.SemanticTokensLegend;
                }
            }

            if (legend is null || legend.TokenTypes.Count == 0)
                continue;

            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(LanguageFeatureQueryTimeout);
                var (data, resultId) = await target.Host.Client
                    .ProvideDocumentSemanticTokensAsync(target.Handle, canonicalUri, timeoutCts.Token)
                    .ConfigureAwait(false);

                if (data.Length == 0)
                    continue;

                var effectiveLegend = legend;
                if (resolveSemanticTokenType is not null && legend.TokenTypes.Count > 0)
                {
                    var mappedTypes = new string[legend.TokenTypes.Count];
                    for (int t = 0; t < legend.TokenTypes.Count; t++)
                        mappedTypes[t] = resolveSemanticTokenType(legend.TokenTypes[t]);
                    effectiveLegend = new ExtensionSemanticTokensLegend(mappedTypes, legend.TokenModifiers);
                }

                return new ExtensionSemanticTokensResult(effectiveLegend, data, resultId);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Ignore transient provider failure and try remaining matching providers.
            }
        }

        return null;
    }

    public bool HasLanguageFeatureProvider(
        ExtensionLanguageFeatureKind kind,
        Uri uri,
        string languageId) =>
        TryGetLanguageFeatureContext(kind, uri, languageId, triggerCharacter: null, out _, out _);

    public IReadOnlyList<ExtensionLanguageFeatureRegistration> GetMatchingLanguageFeatureRegistrations(
        ExtensionLanguageFeatureKind kind,
        Uri uri,
        string languageId)
    {
        if (!TryGetLanguageFeatureContext(kind, uri, languageId, triggerCharacter: null, out _, out var targets) ||
            targets.Count == 0)
            return [];

        List<ExtensionLanguageFeatureRegistration> matches = [with(capacity: targets.Count)];
        lock (langDiagLock)
        {
            for (int i = 0; i < targets.Count; i++)
            {
                var target = targets[i];
                if (languageFeaturesByHandle.TryGetValue(target.Handle, out var reg))
                {
                    matches.Add(reg);
                }
                else if (nativeLangDiag.TryGetValue(target.Host, out var nativeState) &&
                         nativeState.Features.TryGetValue(target.Handle, out var nativeReg))
                {
                    matches.Add(nativeReg);
                }
            }
        }
        return matches;
    }

    private bool TryGetLanguageFeatureContext(
        ExtensionLanguageFeatureKind kind,
        Uri uri,
        string languageId,
        string? triggerCharacter,
        out Uri canonicalUri,
        out List<ProviderTarget> targets)
    {
        canonicalUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(uri);
        targets = [];

        if (disposed)
            return false;

        var nodeHost = Volatile.Read(ref activeHost);
        if (nodeHost is not null && (nodeHost.Stopping || !nodeHost.Client.IsConnected ||
            (!nodeHost.Client.Info?.SupportsCapability(ExtensionHostCapabilities.LanguageFeatures) ?? true)))
        {
            nodeHost = null;
        }

        lock (langDiagLock)
        {
            // Node host first (registration order), then native hosts.
            if (nodeHost is not null && activeLangDiagGeneration == nodeHost.Generation)
                CollectMatchingHandles(nodeHost, languageFeaturesByHandle, kind, languageId, canonicalUri, triggerCharacter, targets);

            foreach (var state in nativeLangDiag.Values)
            {
                if (!state.Session.Stopping && state.Session.Client.IsConnected)
                    CollectMatchingHandles(state.Session, state.Features, kind, languageId, canonicalUri, triggerCharacter, targets);
            }
        }

        return targets.Count > 0;
    }

    /// <summary>A provider handle together with the host that owns it (handles are only unique per host).</summary>
    private readonly record struct ProviderTarget(HostSession Host, int Handle);

    private static void CollectMatchingHandles(
        HostSession host,
        Dictionary<int, ExtensionLanguageFeatureRegistration> features,
        ExtensionLanguageFeatureKind kind,
        string languageId,
        Uri canonicalUri,
        string? triggerCharacter,
        List<ProviderTarget> targets)
    {
        if (features.Count == 0)
            return;

        int start = targets.Count;
        foreach (var reg in features.Values)
        {
            if (reg.Kind != kind)
                continue;
            if (!MatchesSelector(reg, languageId, canonicalUri))
                continue;
            if (kind == ExtensionLanguageFeatureKind.Completion
                && !string.IsNullOrEmpty(triggerCharacter)
                && reg.TriggerCharacters.Count > 0
                && !ContainsOrdinal(reg.TriggerCharacters, triggerCharacter))
            {
                continue;
            }

            targets.Add(new ProviderTarget(host, reg.Handle));
        }

        targets.Sort(start, targets.Count - start, Comparer<ProviderTarget>.Create(static (a, b) => a.Handle.CompareTo(b.Handle)));
    }

    private static async Task<IReadOnlyList<T>> QueryAggregateProvidersAsync<T>(
        List<ProviderTarget> targets,
        Func<ExtensionHostClient, int, CancellationToken, Task<IReadOnlyList<T>>> invoke,
        CancellationToken ct)
    {
        if (targets.Count == 1)
        {
            return await InvokeSingleProviderSafeAsync(
                targets[0],
                invoke,
                (IReadOnlyList<T>)[],
                ct).ConfigureAwait(false);
        }

        var tasks = new Task<IReadOnlyList<T>>[targets.Count];
        for (int i = 0; i < targets.Count; i++)
            tasks[i] = InvokeSingleProviderSafeAsync(targets[i], invoke, (IReadOnlyList<T>)[], ct);

        var batches = await Task.WhenAll(tasks).ConfigureAwait(false);
        int totalCount = 0;
        for (int i = 0; i < batches.Length; i++)
            totalCount += batches[i].Count;

        if (totalCount == 0)
            return [];

        List<T> merged = [with(capacity: totalCount)];
        for (int i = 0; i < batches.Length; i++)
        {
            var batch = batches[i];
            for (int j = 0; j < batch.Count; j++)
                merged.Add(batch[j]);
        }

        return merged;
    }

    private static async Task<TResult> InvokeSingleProviderSafeAsync<TResult>(
        ProviderTarget target,
        Func<ExtensionHostClient, int, CancellationToken, Task<TResult>> invoke,
        TResult fallback,
        CancellationToken ct)
    {
        var host = target.Host;
        if (host.Stopping || !host.Client.IsConnected || ct.IsCancellationRequested)
            return fallback;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(LanguageFeatureQueryTimeout);
        try
        {
            // Selector hosts only see documents once their sync step ran: publish pending sync first.
            if (host.Kind == ExtensionHostKind.Native)
                await FlushHostSyncAsync(host, timeoutCts.Token).ConfigureAwait(false);
            return await invoke(host.Client, target.Handle, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return fallback;
        }
        catch (TimeoutException)
        {
            return fallback;
        }
        catch (ExtensionHostDisconnectedException)
        {
            return fallback;
        }
        catch (ExtensionHostBridgeException)
        {
            return fallback;
        }
        catch (ObjectDisposedException)
        {
            return fallback;
        }
    }

    // ---- Text Editor Decorations ----

    public IReadOnlyList<(ExtensionDecorationTypeOptions Options, ExtensionDecorationRange Range)> GetDocumentDecorations(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        var canonicalKey = WorkspaceEditTransactionCoordinator.CanonicalUriKey(
            WorkspaceEditTransactionCoordinator.CanonicalizeUri(uri));

        lock (langDiagLock)
        {
            if (!editorDecorationsByUriKey.TryGetValue(canonicalKey, out var byKey) || byKey.Count == 0)
                return [];

            int total = 0;
            foreach (var ranges in byKey.Values)
                total += ranges.Count;

            if (total == 0)
                return [];

            List<(ExtensionDecorationTypeOptions Options, ExtensionDecorationRange Range)> result = [with(capacity: total)];
            foreach (var (decKey, ranges) in byKey)
            {
                if (ranges.Count == 0)
                    continue;

                var typeOpts = decorationTypesByKey.TryGetValue(decKey, out var registered)
                    ? registered
                    : new ExtensionDecorationTypeOptions(decKey);

                for (int i = 0; i < ranges.Count; i++)
                {
                    var range = ranges[i];
                    var mergedBefore = MergeDecorationAttachment(typeOpts.Before, range.Before);
                    var mergedAfter = MergeDecorationAttachment(typeOpts.After, range.After);
                    var effectiveRange = ReferenceEquals(mergedBefore, range.Before) && ReferenceEquals(mergedAfter, range.After)
                        ? range
                        : range with { Before = mergedBefore, After = mergedAfter };
                    result.Add((typeOpts, effectiveRange));
                }
            }

            return result;
        }
    }

    internal static ExtensionDecorationAttachment? MergeDecorationAttachment(
        ExtensionDecorationAttachment? typeLevel,
        ExtensionDecorationAttachment? rangeLevel)
    {
        if (typeLevel is null)
            return rangeLevel;
        if (rangeLevel is null)
            return typeLevel;

        return new ExtensionDecorationAttachment(
            ContentText: rangeLevel.ContentText ?? typeLevel.ContentText,
            Color: rangeLevel.Color ?? typeLevel.Color,
            BackgroundColor: rangeLevel.BackgroundColor ?? typeLevel.BackgroundColor,
            Margin: rangeLevel.Margin ?? typeLevel.Margin);
    }

    private void OnHostDecorationTypeRegistered(HostSession session, ExtensionDecorationTypeOptions options)
    {
        if (!IsCurrentLangDiagGeneration(session) || string.IsNullOrEmpty(options.Key))
            return;

        lock (langDiagLock)
        {
            if (!IsCurrentLangDiagGeneration(session))
                return;

            decorationTypesByKey[options.Key] = options;
            decorationsRevisionCounter++;
        }

        PublishDecorationsRevisionOnUi();
    }

    private void OnHostDecorationTypeRemoved(HostSession session, string key)
    {
        if (!IsCurrentLangDiagGeneration(session) || string.IsNullOrEmpty(key))
            return;

        bool changed = false;
        lock (langDiagLock)
        {
            if (!IsCurrentLangDiagGeneration(session))
                return;

            changed |= decorationTypesByKey.Remove(key);
            if (editorDecorationsByUriKey.Count > 0)
            {
                List<string>? emptyUris = null;
                foreach (var (uriKey, byKey) in editorDecorationsByUriKey)
                {
                    if (byKey.Remove(key))
                    {
                        changed = true;
                        if (byKey.Count == 0)
                        {
                            emptyUris ??= [];
                            emptyUris.Add(uriKey);
                        }
                    }
                }

                if (emptyUris is not null)
                {
                    for (int i = 0; i < emptyUris.Count; i++)
                        editorDecorationsByUriKey.Remove(emptyUris[i]);
                }
            }

            if (changed)
                decorationsRevisionCounter++;
        }

        if (changed)
            PublishDecorationsRevisionOnUi();
    }

    private void OnHostEditorDecorationsChanged(HostSession session, ExtensionEditorDecorationsEvent evt)
    {
        if (!IsCurrentLangDiagGeneration(session) || string.IsNullOrEmpty(evt.DecorationKey))
            return;

        var canonicalKey = WorkspaceEditTransactionCoordinator.CanonicalUriKey(
            WorkspaceEditTransactionCoordinator.CanonicalizeUri(evt.DocumentUri));

        lock (langDiagLock)
        {
            if (!IsCurrentLangDiagGeneration(session))
                return;

            if (evt.Ranges.Count == 0)
            {
                if (editorDecorationsByUriKey.TryGetValue(canonicalKey, out var byKey))
                {
                    byKey.Remove(evt.DecorationKey);
                    if (byKey.Count == 0)
                        editorDecorationsByUriKey.Remove(canonicalKey);
                }
            }
            else
            {
                if (!editorDecorationsByUriKey.TryGetValue(canonicalKey, out var byKey))
                {
                    byKey = new Dictionary<string, IReadOnlyList<ExtensionDecorationRange>>(StringComparer.Ordinal);
                    editorDecorationsByUriKey[canonicalKey] = byKey;
                }
                byKey[evt.DecorationKey] = evt.Ranges;
            }

            decorationsRevisionCounter++;
        }

        PublishDecorationsRevisionOnUi();
    }

    private void PublishLanguageFeaturesRevisionOnUi()
    {
        ExtensionLanguageFeaturesUpdated?.Invoke();
        DispatchToUi("exthost.lang_features.revision", () =>
        {
            long rev;
            lock (langDiagLock)
                rev = languageFeaturesRevisionCounter;
            LanguageFeaturesRevision.Value = rev;
        });
    }

    private void PublishDecorationsRevisionOnUi()
    {
        ExtensionDecorationsUpdated?.Invoke();
        DispatchToUi("exthost.decorations.revision", () =>
        {
            long rev;
            lock (langDiagLock)
                rev = decorationsRevisionCounter;
            DecorationsRevision.Value = rev;
        });
    }

    // ---- Zero-Allocation Document Selector & Glob Matching ----

    internal static bool MatchesSelector(ExtensionLanguageFeatureRegistration registration, string languageId, Uri uri) =>
        MatchesSelector(registration.Selectors, languageId, uri);

    internal static bool MatchesSelector(IReadOnlyList<ExtensionDocumentSelectorFilter> selectors, string languageId, Uri uri)
    {
        if (selectors.Count == 0)
            return false;

        string? normalizedPath = null;
        string scheme = uri.Scheme;

        for (int i = 0; i < selectors.Count; i++)
        {
            var filter = selectors[i];

            if (!string.IsNullOrEmpty(filter.Language)
                && !string.Equals(filter.Language, "*", StringComparison.Ordinal)
                && !string.Equals(filter.Language, languageId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrEmpty(filter.Scheme)
                && !string.Equals(filter.Scheme, "*", StringComparison.Ordinal)
                && !string.Equals(filter.Scheme, scheme, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrEmpty(filter.Pattern))
            {
                normalizedPath ??= NormalizeUriPath(uri);
                if (!MatchesGlob(normalizedPath.AsSpan(), filter.Pattern.AsSpan()))
                    continue;
            }

            return true;
        }

        return false;
    }

    private static string NormalizeUriPath(Uri uri)
    {
        string raw = uri.IsFile ? uri.LocalPath : uri.AbsolutePath;
        return raw.IndexOf('\\') >= 0 ? raw.Replace('\\', '/') : raw;
    }

    internal static bool MatchesGlob(ReadOnlySpan<char> path, ReadOnlySpan<char> pattern)
    {
        if (pattern.IsEmpty)
            return true;

        bool ignoreCase = !OperatingSystem.IsLinux();

        // Normalize Windows backslashes in pattern only if present.
        if (pattern.IndexOf('\\') >= 0)
            return MatchesGlob(path, pattern.ToString().Replace('\\', '/').AsSpan());

        // Handle brace expansion e.g. "**/*.{ts,tsx}"
        int openBrace = pattern.IndexOf('{');
        if (openBrace >= 0)
        {
            int closeBrace = FindMatchingBrace(pattern, openBrace);
            if (closeBrace > openBrace)
            {
                var prefix = pattern[..openBrace];
                var inner = pattern[(openBrace + 1)..closeBrace];
                var suffix = pattern[(closeBrace + 1)..];
                int start = 0;
                int depth = 0;
                for (int i = 0; i <= inner.Length; i++)
                {
                    if (i < inner.Length)
                    {
                        char ch = inner[i];
                        if (ch == '{') depth++;
                        else if (ch == '}') depth--;
                        else if (ch != ',' || depth != 0) continue;
                    }

                    var branch = inner[start..i];
                    var expanded = string.Concat(prefix, branch, suffix);
                    if (MatchesGlob(path, expanded.AsSpan()))
                        return true;
                    start = i + 1;
                }
                return false;
            }
        }

        // Pattern without '/' (e.g. "*.cs" or "Makefile") matches basename or full path.
        if (pattern.IndexOf('/') < 0)
        {
            int lastSlash = path.LastIndexOf('/');
            var basename = lastSlash >= 0 ? path[(lastSlash + 1)..] : path;
            return MatchSegment(basename, pattern, ignoreCase) || MatchSegment(path, pattern, ignoreCase);
        }

        bool anchoredToRoot = pattern[0] == '/';
        var trimmedPattern = TrimSlashes(pattern);
        var trimmedPath = TrimSlashes(path);

        if (anchoredToRoot || trimmedPattern.StartsWith("**".AsSpan(), StringComparison.Ordinal))
            return MatchPathSegments(trimmedPath, trimmedPattern, ignoreCase);

        // Relative multi-segment pattern (e.g. "src/**/*.cs" or "src/*.cs"):
        // match from start of path OR at any '/' segment boundary.
        if (MatchPathSegments(trimmedPath, trimmedPattern, ignoreCase))
            return true;

        int pos = 0;
        while (pos < trimmedPath.Length)
        {
            int slash = trimmedPath[pos..].IndexOf('/');
            if (slash < 0)
                break;
            pos += slash + 1;
            if (pos < trimmedPath.Length && MatchPathSegments(trimmedPath[pos..], trimmedPattern, ignoreCase))
                return true;
        }

        return false;
    }

    private static int FindMatchingBrace(ReadOnlySpan<char> span, int openIndex)
    {
        int depth = 0;
        for (int i = openIndex; i < span.Length; i++)
        {
            if (span[i] == '{') depth++;
            else if (span[i] == '}')
            {
                depth--;
                if (depth == 0)
                    return i;
            }
        }
        return -1;
    }

    private static ReadOnlySpan<char> TrimSlashes(ReadOnlySpan<char> span)
    {
        while (!span.IsEmpty && span[0] == '/')
            span = span[1..];
        while (!span.IsEmpty && span[^1] == '/')
            span = span[..^1];
        return span;
    }

    private static bool MatchPathSegments(ReadOnlySpan<char> path, ReadOnlySpan<char> pattern, bool ignoreCase)
    {
        int pathPos = 0;
        int patPos = 0;
        int starPatPos = -1;
        int starPathPos = -1;

        while (pathPos <= path.Length)
        {
            bool pathDone = pathPos == path.Length;
            bool patDone = patPos == pattern.Length;

            if (pathDone && patDone)
                return true;

            if (!patDone)
            {
                var patSeg = NextSegment(pattern, patPos, out int nextPatPos);
                if (patSeg.SequenceEqual("**".AsSpan()))
                {
                    starPatPos = nextPatPos;
                    starPathPos = pathPos;
                    patPos = nextPatPos;
                    continue;
                }

                if (!pathDone)
                {
                    var pathSeg = NextSegment(path, pathPos, out int nextPathPos);
                    if (MatchSegment(pathSeg, patSeg, ignoreCase))
                    {
                        patPos = nextPatPos;
                        pathPos = nextPathPos;
                        continue;
                    }
                }
            }

            if (starPatPos >= 0 && starPathPos < path.Length)
            {
                NextSegment(path, starPathPos, out int advancedPathPos);
                starPathPos = advancedPathPos;
                pathPos = starPathPos;
                patPos = starPatPos;
                continue;
            }

            return false;
        }

        return false;
    }

    private static ReadOnlySpan<char> NextSegment(ReadOnlySpan<char> span, int start, out int nextStart)
    {
        int relSlash = span[start..].IndexOf('/');
        if (relSlash < 0)
        {
            nextStart = span.Length;
            return span[start..];
        }

        int slashIndex = start + relSlash;
        int after = slashIndex + 1;
        while (after < span.Length && span[after] == '/')
            after++;
        nextStart = after;
        return span[start..slashIndex];
    }

    private static bool MatchSegment(ReadOnlySpan<char> text, ReadOnlySpan<char> pattern, bool ignoreCase)
    {
        int ti = 0;
        int pi = 0;
        int starPi = -1;
        int starTi = -1;

        while (ti < text.Length)
        {
            if (pi < pattern.Length && pattern[pi] == '*')
            {
                while (pi < pattern.Length && pattern[pi] == '*')
                    pi++;
                starPi = pi;
                starTi = ti;
            }
            else if (pi < pattern.Length && (pattern[pi] == '?' || CharsEqual(text[ti], pattern[pi], ignoreCase)))
            {
                ti++;
                pi++;
            }
            else if (starPi >= 0)
            {
                starTi++;
                ti = starTi;
                pi = starPi;
            }
            else
            {
                return false;
            }
        }

        while (pi < pattern.Length && pattern[pi] == '*')
            pi++;

        return pi == pattern.Length;
    }

    private static bool CharsEqual(char a, char b, bool ignoreCase) =>
        a == b || (ignoreCase && char.ToUpperInvariant(a) == char.ToUpperInvariant(b));

    private static bool ContainsOrdinal(IReadOnlyList<string> list, string value)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i], value, StringComparison.Ordinal))
                return true;
        }
        return false;
    }
}

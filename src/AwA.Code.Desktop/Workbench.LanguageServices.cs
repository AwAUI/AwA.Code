using AwA.Arc.Editor.Lsp;
using AwA.Code.Core;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.LanguageServices;
using AwA.Code.Desktop.LanguageServices;
using CoreTextRange = AwA.Code.Core.TextRange;

namespace AwA.Code.Desktop;

/// <summary>
/// Task L workspace-level LSP integration for <see cref="Workbench"/>.
/// Implements the partial lifecycle hooks declared in <c>Workbench.Lifetime.cs</c> without modifying
/// <c>Workbench.cs</c>, <c>Workbench.Lifetime.cs</c>, <c>Workbench.Configuration.cs</c>, or <c>EditorPane.cs</c>.
/// </summary>
public sealed partial class Workbench
{
    private readonly WorkspaceDiagnosticStore diagnosticStore = new();
    private WorkspaceLanguageServiceManager? languageServices;
    private IDisposable? languageServerSchemaRegistration;
    private int languageServicesDetached;

    public WorkspaceDiagnosticStore DiagnosticStore => diagnosticStore;

    public LspMetadataSourceStore? MetadataSourceStore => languageServices?.MetadataSourceStore;

    public bool IsMetadataFile(string? filePath) =>
        languageServices?.MetadataSourceStore.IsMetadataFile(filePath) ?? false;

    public bool TryGetMetadataInfo(string? filePath, out LspMaterializedMetadataInfo info)
    {
        if (languageServices is { } mgr)
            return mgr.MetadataSourceStore.TryGetMetadataInfo(filePath, out info);
        info = null!;
        return false;
    }

    public Task<string?> ResolveMetadataDefinitionAsync(
        string requestingFilePath,
        string targetUri,
        CancellationToken cancellation = default) =>
        languageServices is { } mgr
            ? mgr.ResolveMetadataDefinitionAsync(requestingFilePath, targetUri, cancellation)
            : Task.FromResult<string?>(null);

    public async Task<bool> NavigateToMetadataDefinitionAsync(
        string requestingFilePath,
        string targetUri,
        int lineNumber = 1,
        int column = 1,
        CancellationToken cancellation = default) =>
        await OpenMetadataDefinitionAsync(requestingFilePath, targetUri, lineNumber, column, cancellation)
            .ConfigureAwait(false) is not null;

    internal async Task<EditorTab?> OpenMetadataDefinitionAsync(
        string requestingFilePath,
        string targetUri,
        int lineNumber = 1,
        int column = 1,
        CancellationToken cancellation = default)
    {
        if (languageServices is not { } mgr || string.IsNullOrWhiteSpace(targetUri) || !WindowScope.IsActive)
            return null;

        var materializedPath = await mgr.ResolveMetadataDefinitionAsync(requestingFilePath, targetUri, cancellation)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(materializedPath) || !File.Exists(materializedPath))
            return null;

        int lineOffset = !targetUri.TrimStart().StartsWith("file:", StringComparison.OrdinalIgnoreCase) &&
                         mgr.MetadataSourceStore.TryGetMetadataInfo(materializedPath, out var metaInfo)
            ? metaInfo.HeaderLineCount
            : 0;
        int targetLine = Math.Max(1, lineNumber + lineOffset);
        int targetCol = Math.Max(1, column);
        var targetUriFile = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(Path.GetFullPath(materializedPath)));
        var selection = new CoreTextRange(targetLine, targetCol, targetLine, targetCol);

        var shown = await ShowDocumentFromExtensionCoreAsync(
            targetUriFile,
            viewColumn: ExtensionViewColumn.Active,
            preserveFocus: false,
            selection: selection,
            cancellation: cancellation).ConfigureAwait(false);

        if (uiDispatcher.IsAlive && !shown.Session.IsDisposed)
        {
            await InvokeOnUiAsync(() =>
            {
                if (!shown.Session.IsDisposed && !shown.Session.Buffer.IsDisposed)
                    shown.Session.Buffer.IsReadOnly = true;
                return true;
            }, cancellation).ConfigureAwait(false);
        }

        return shown;
    }

    internal Task<IReadOnlyList<LspCodeLens>> RequestLspCodeLensesForFileAsync(
        string filePath,
        CancellationToken cancellation = default) =>
        languageServices is { } mgr
            ? mgr.RequestCodeLensesAsync(filePath, cancellation)
            : Task.FromResult<IReadOnlyList<LspCodeLens>>([]);

    internal Task<LspCodeLens?> ResolveLspCodeLensForFileAsync(
        string filePath,
        LspCodeLens lens,
        CancellationToken cancellation = default) =>
        languageServices is { } mgr
            ? mgr.ResolveCodeLensAsync(filePath, lens, cancellation)
            : Task.FromResult<LspCodeLens?>(null);

    public event Action<Uri, IReadOnlyList<LanguageClientDiagnostic>>? LanguageDiagnosticsChanged;
    public event Action<LanguageServerSessionStatus>? LanguageServerStatusChanged;
    internal event Action<Uri>? LanguageServerDocumentBound;

    /// <summary>Optional hook invoked immediately before a cross-file/in-file navigation jump with origin <c>(filePath, line, column)</c>.</summary>
    internal Action<string, int, int>? OnBeforeNavigationJump;

    /// <summary>Optional hook invoked immediately after a navigation jump lands with target <c>(filePath, line, column)</c>.</summary>
    internal Action<string, int, int>? OnAfterNavigationJump;

    public IReadOnlyList<LanguageServerSessionStatus> GetLanguageServerStatuses() =>
        languageServices?.GetStatuses() ?? [];

    public IReadOnlyList<LanguageServerConfigDiagnostic> GetLanguageServerConfigDiagnostics() =>
        languageServices?.GetConfigDiagnostics() ?? [];

    public IReadOnlyList<LanguageClientDiagnostic> GetDocumentDiagnostics(Uri documentUri)
    {
        ArgumentNullException.ThrowIfNull(documentUri);
        return languageServices?.GetDiagnosticsForDocument(documentUri) ?? [];
    }

    public IReadOnlyDictionary<Uri, IReadOnlyList<LanguageClientDiagnostic>> GetAllLanguageDiagnostics() =>
        languageServices?.GetAllDiagnostics() ?? new Dictionary<Uri, IReadOnlyList<LanguageClientDiagnostic>>();

    public LanguageServerDocumentCounters? GetLanguageServerDocumentCounters(Uri documentUri)
    {
        ArgumentNullException.ThrowIfNull(documentUri);
        return languageServices?.GetDocumentCounters(documentUri);
    }

    public IReadOnlyList<LanguageServerDocumentCounters> GetAllLanguageServerDocumentCounters() =>
        languageServices?.GetAllDocumentCounters() ?? [];

    /// <summary>
    /// Returns true when <paramref name="documentUri"/> is bound to a ready LSP session supporting completion,
    /// allowing offline local completion providers (Task T) to yield automatically when LSP is active.
    /// </summary>
    public bool HasActiveLspCompletionForDocument(Uri documentUri, string? languageId = null)
    {
        ArgumentNullException.ThrowIfNull(documentUri);
        return languageServices?.HasActiveCompletionForDocument(documentUri, languageId) ?? false;
    }

    /// <summary>
    /// Returns true when <paramref name="documentUri"/> is bound to a ready LSP session supporting CodeLens,
    /// allowing <c>WorkspaceReferenceCodeLensProvider</c> to yield to <c>AwA.Arc</c>'s native LSP CodeLens
    /// provider so reference counts are never rendered twice.
    /// </summary>
    public bool HasActiveLspCodeLensForDocument(Uri documentUri)
    {
        ArgumentNullException.ThrowIfNull(documentUri);
        return languageServices?.HasActiveCodeLensForDocument(documentUri) ?? false;
    }

    public Task<bool> WaitForLanguageServerReadyAsync(string serverId, CancellationToken cancellation = default) =>
        languageServices is { } mgr
            ? mgr.WaitForServerReadyAsync(serverId, cancellation)
            : Task.FromResult(false);

    public Task<bool> WaitForDocumentLanguageBindingAsync(Uri documentUri, CancellationToken cancellation = default) =>
        languageServices is { } mgr
            ? mgr.WaitForDocumentBoundAsync(documentUri, cancellation)
            : Task.FromResult(false);

    public Task RestartLanguageServerAsync(string serverId, CancellationToken cancellation = default) =>
        languageServices is { } mgr
            ? mgr.RestartServerAsync(serverId, cancellation)
            : Task.CompletedTask;

    public Task<IReadOnlyList<LanguageClientCompletionItem>> RequestLspCompletionsAsync(
        Uri documentUri,
        int lineNumber,
        int column,
        string? triggerCharacter = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(documentUri);
        if (languageServices is not { } mgr)
            return Task.FromResult<IReadOnlyList<LanguageClientCompletionItem>>([]);
        var session = FindOpenSessionByCanonicalOrRealUri(documentUri);
        return session is null
            ? Task.FromResult<IReadOnlyList<LanguageClientCompletionItem>>([])
            : mgr.RequestCompletionsAsync(session, lineNumber, column, triggerCharacter, cancellation);
    }

    public Task<IReadOnlyList<LspWorkspaceSymbol>> RequestLspWorkspaceSymbolsAsync(
        string query,
        CancellationToken cancellation = default)
    {
        if (languageServices is not { } mgr || !WindowScope.IsActive || Volatile.Read(ref languageServicesDetached) != 0)
            return Task.FromResult<IReadOnlyList<LspWorkspaceSymbol>>([]);

        return mgr.RequestWorkspaceSymbolsAsync(query ?? string.Empty, cancellation);
    }

    public Task<LanguageClientHover?> RequestLspHoverAsync(
        Uri documentUri,
        int lineNumber,
        int column,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(documentUri);
        if (languageServices is not { } mgr)
            return Task.FromResult<LanguageClientHover?>(null);
        var session = FindOpenSessionByCanonicalOrRealUri(documentUri);
        return session is null
            ? Task.FromResult<LanguageClientHover?>(null)
            : mgr.RequestHoverAsync(session, lineNumber, column, cancellation);
    }

    public async Task<LanguageClientSignatureHelp?> RequestLspSignatureHelpAsync(
        Uri documentUri,
        int lineNumber,
        int column,
        string? triggerCharacter = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(documentUri);
        var session = FindOpenSessionByCanonicalOrRealUri(documentUri);
        if (session is null || session.IsDisposed)
            return null;

        if (languageServices is { } mgr)
        {
            var lsp = await mgr.RequestSignatureHelpAsync(session, lineNumber, column, triggerCharacter, cancellation).ConfigureAwait(false);
            if (lsp is not null && lsp.Signatures.Count > 0)
                return lsp;
        }

        return await QueryExtensionSignatureHelpAsync(
            session.CanonicalUri,
            session.Buffer.LanguageId,
            lineNumber,
            column,
            triggerCharacter,
            cancellation).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<LanguageClientLocation>> RequestLspDefinitionAsync(
        Uri documentUri,
        int lineNumber,
        int column,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(documentUri);
        if (languageServices is not { } mgr)
            return Task.FromResult<IReadOnlyList<LanguageClientLocation>>([]);
        var session = FindOpenSessionByCanonicalOrRealUri(documentUri);
        return session is null
            ? Task.FromResult<IReadOnlyList<LanguageClientLocation>>([])
            : mgr.RequestDefinitionAsync(session, lineNumber, column, cancellation);
    }

    public async Task<IReadOnlyList<LanguageClientLocation>> RequestLspTypeDefinitionAsync(
        Uri documentUri,
        int lineNumber,
        int column,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(documentUri);
        var session = FindOpenSessionByCanonicalOrRealUri(documentUri);
        if (session is null || session.IsDisposed)
            return [];

        if (languageServices is { } mgr)
        {
            var lsp = await mgr.RequestTypeDefinitionAsync(session, lineNumber, column, ct).ConfigureAwait(false);
            if (lsp.Count > 0)
                return lsp;
        }

        return await QueryExtensionTypeDefinitionLocationsAsync(
            session.CanonicalUri, session.Buffer.LanguageId, lineNumber, column, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<LanguageClientLocation>> RequestLspImplementationAsync(
        Uri documentUri,
        int lineNumber,
        int column,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(documentUri);
        var session = FindOpenSessionByCanonicalOrRealUri(documentUri);
        if (session is null || session.IsDisposed)
            return [];

        if (languageServices is { } mgr)
        {
            var lsp = await mgr.RequestImplementationAsync(session, lineNumber, column, ct).ConfigureAwait(false);
            if (lsp.Count > 0)
                return lsp;
        }

        return await QueryExtensionImplementationLocationsAsync(
            session.CanonicalUri, session.Buffer.LanguageId, lineNumber, column, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<LanguageClientLocation>> RequestLspDeclarationAsync(
        Uri documentUri,
        int lineNumber,
        int column,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(documentUri);
        var session = FindOpenSessionByCanonicalOrRealUri(documentUri);
        if (session is null || session.IsDisposed)
            return [];

        if (languageServices is { } mgr)
        {
            var lsp = await mgr.RequestDeclarationAsync(session, lineNumber, column, ct).ConfigureAwait(false);
            if (lsp.Count > 0)
                return lsp;
        }

        return await QueryExtensionDeclarationLocationsAsync(
            session.CanonicalUri, session.Buffer.LanguageId, lineNumber, column, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Populates the bottom References panel with <paramref name="locations"/> under <paramref name="title"/>.
    /// </summary>
    public Task<ReferencesPanelResult> ShowReferencesInPanelAsync(
        string title,
        IReadOnlyList<LanguageClientLocation> locations,
        CancellationToken ct = default) =>
        ShowReferencesInPanelAsync(
            locations,
            originUri: null,
            originLineNumber: 0,
            originColumn: 0,
            symbolLabel: title,
            ct: ct);

    public Task<IReadOnlyList<LanguageClientDiagnostic>> RequestLspPullDiagnosticsAsync(
        Uri documentUri,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(documentUri);
        if (languageServices is not { } mgr)
            return Task.FromResult<IReadOnlyList<LanguageClientDiagnostic>>([]);
        var session = FindOpenSessionByCanonicalOrRealUri(documentUri);
        return session is null
            ? Task.FromResult<IReadOnlyList<LanguageClientDiagnostic>>([])
            : mgr.RequestPullDiagnosticsAsync(session, cancellation);
    }

    public Task<IReadOnlyDictionary<Uri, IReadOnlyList<LanguageClientDiagnostic>>> RequestLspWorkspaceDiagnosticsAsync(
        string? serverId = null,
        CancellationToken cancellation = default)
    {
        return languageServices is { } mgr
            ? mgr.RequestWorkspaceDiagnosticsAsync(serverId, cancellation)
            : Task.FromResult<IReadOnlyDictionary<Uri, IReadOnlyList<LanguageClientDiagnostic>>>(
                new Dictionary<Uri, IReadOnlyList<LanguageClientDiagnostic>>());
    }

    internal Task<string?> ResolveMetadataDefinitionForNavigationAsync(
        string? requestingPath,
        string rawTargetUri,
        CancellationToken ct = default) =>
        languageServices is { } mgr
            ? mgr.ResolveMetadataDefinitionAsync(requestingPath ?? string.Empty, rawTargetUri, ct)
            : Task.FromResult<string?>(null);

    /// <summary>
    /// Navigates from <paramref name="requestingDocumentUri"/> to <paramref name="targetUri"/> at the requested
    /// 1-based UTF-16 range, handling both workspace files and Roslyn <c>[from metadata]</c> URIs,
    /// firing <see cref="OnBeforeNavigationJump"/> / <see cref="OnAfterNavigationJump"/> hooks,
    /// focusing the target editor, applying clamped selection, and revealing the target line in center.
    /// </summary>
    public async Task<bool> NavigateToLocationTargetAsync(
        Uri requestingDocumentUri,
        Uri targetUri,
        int startLine,
        int startCol,
        int endLine,
        int endCol,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(requestingDocumentUri);
        ArgumentNullException.ThrowIfNull(targetUri);

        if (!WindowScope.IsActive || IsTeardownStarted || ct.IsCancellationRequested)
            return false;

        var expectedEpoch = WorkspaceEpoch;

        // 1. Capture exact origin (FilePath, Line, Column) before jumping so back/forward history records it.
        (string Path, int Line, int Column) CaptureOriginOnUi()
        {
            var requestingSession = FindOpenSessionByCanonicalOrRealUri(requestingDocumentUri);
            EditorTab? originTab = current.Peek();
            if (requestingSession is not null &&
                (originTab is null || !ReferenceEquals(originTab.Session, requestingSession)))
            {
                var openTabs = tabs.Peek();
                for (int i = 0; i < openTabs.Length; i++)
                {
                    if (ReferenceEquals(openTabs[i].Session, requestingSession))
                    {
                        originTab = openTabs[i];
                        break;
                    }
                }
            }

            if (originTab is not null && !originTab.Session.IsDisposed)
            {
                var (origLine, origCol) = CaptureTabCursorPositionOnUi(originTab);
                return (originTab.Document.Path, origLine, origCol);
            }

            var fallbackPath = requestingDocumentUri.IsFile
                ? requestingDocumentUri.LocalPath
                : requestingDocumentUri.OriginalString;
            return (fallbackPath, 1, 1);
        }

        (string Path, int Line, int Column) origin;
        if (uiDispatcher.CheckAccess() || !uiDispatcher.IsAlive)
            origin = CaptureOriginOnUi();
        else
            origin = await InvokeOnUiAsync(CaptureOriginOnUi, ct).ConfigureAwait(false);

        if (!WindowScope.IsActive || WorkspaceEpoch != expectedEpoch || ct.IsCancellationRequested)
            return false;

        // 2. Resolve normal file:// targets and Roslyn [from metadata] URIs.
        var rawTargetUri = targetUri.IsAbsoluteUri ? targetUri.OriginalString : targetUri.ToString();
        Uri? effectiveTargetUri = targetUri.IsFile ? targetUri : null;
        int lineOffset = 0;
        bool isMetadataTarget = false;

        if (languageServices is { } mgr && mgr.MetadataSourceStore.IsMetadataUri(rawTargetUri))
        {
            isMetadataTarget = true;
            var requestingPath = requestingDocumentUri.IsFile ? requestingDocumentUri.LocalPath : origin.Path;
            var materializedPath = await mgr.ResolveMetadataDefinitionAsync(requestingPath, rawTargetUri, ct)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(materializedPath) || !File.Exists(materializedPath))
                return false;

            if (!targetUri.IsFile &&
                mgr.MetadataSourceStore.TryGetMetadataInfo(materializedPath, out var metaInfo))
            {
                lineOffset = metaInfo.HeaderLineCount;
            }
            effectiveTargetUri = new Uri(Path.GetFullPath(materializedPath));
        }

        if (effectiveTargetUri is null || !effectiveTargetUri.IsFile)
            return false;

        if (!isMetadataTarget && IsMetadataFile(WorkspaceEditTransactionCoordinator.GetNormalizedLocalPath(effectiveTargetUri)))
            isMetadataTarget = true;

        if (!WindowScope.IsActive || WorkspaceEpoch != expectedEpoch || ct.IsCancellationRequested)
            return false;

        // 3. Notify pre-jump history hook with exact origin cursor position.
        if (!string.IsNullOrWhiteSpace(origin.Path))
        {
            try { OnBeforeNavigationJump?.Invoke(origin.Path, origin.Line, origin.Column); }
            catch { }
        }

        Interlocked.Increment(ref activeNavigationJumpDepth);
        try
        {
            Uri resolvedTargetUri;
            if (uiDispatcher.CheckAccess() || !uiDispatcher.IsAlive)
            {
                resolvedTargetUri = FindOpenSessionByCanonicalOrRealUri(effectiveTargetUri)?.CanonicalUri
                    ?? WorkspaceEditTransactionCoordinator.CanonicalizeUri(effectiveTargetUri);
            }
            else
            {
                resolvedTargetUri = await InvokeOnUiAsync(
                    () => FindOpenSessionByCanonicalOrRealUri(effectiveTargetUri)?.CanonicalUri
                        ?? WorkspaceEditTransactionCoordinator.CanonicalizeUri(effectiveTargetUri),
                    ct).ConfigureAwait(false);
            }

            int targetStartLine = Math.Max(1, startLine + lineOffset);
            int targetStartCol = Math.Max(1, startCol);
            int targetEndLine = Math.Max(targetStartLine, endLine + lineOffset);
            int targetEndCol = targetEndLine == targetStartLine
                ? Math.Max(targetStartCol, endCol)
                : Math.Max(1, endCol);

            var targetRange = new CoreTextRange(targetStartLine, targetStartCol, targetEndLine, targetEndCol);

            EditorTab shown;
            try
            {
                shown = await ShowDocumentFromExtensionCoreAsync(
                    resolvedTargetUri,
                    viewColumn: ExtensionViewColumn.Active,
                    preserveFocus: false,
                    selection: targetRange,
                    cancellation: ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
            catch (FileNotFoundException)
            {
                return false;
            }
            catch (DirectoryNotFoundException)
            {
                return false;
            }

            if (!WindowScope.IsActive || WorkspaceEpoch != expectedEpoch || shown.Session.IsDisposed)
                return false;

            (string Path, int Line, int Column)? landed = null;
            void ApplyTargetOnUi()
            {
                if (shown.Session.IsDisposed || shown.Session.Buffer.IsDisposed || WorkspaceEpoch != expectedEpoch)
                    return;

                if (isMetadataTarget)
                    shown.Session.Buffer.IsReadOnly = true;

                ApplyClampedNavigationOnUi(
                    shown,
                    targetStartLine,
                    targetStartCol,
                    targetEndLine,
                    targetEndCol,
                    selectionSource: "navigation");

                var (clampedLine, clampedCol) = ClampUtf16Position(shown.Session.Buffer, targetStartLine, targetStartCol);
                shown.View?.RevealLineInCenter(clampedLine);
                landed = (shown.Document.Path, clampedLine, clampedCol);
            }

            if (uiDispatcher.CheckAccess() || !uiDispatcher.IsAlive)
                ApplyTargetOnUi();
            else
                await InvokeOnUiAsync(() => { ApplyTargetOnUi(); return true; }, ct).ConfigureAwait(false);

            if (landed is { } finalTarget && !string.IsNullOrWhiteSpace(finalTarget.Path))
            {
                try { OnAfterNavigationJump?.Invoke(finalTarget.Path, finalTarget.Line, finalTarget.Column); }
                catch { }
            }

            return shown.EditorId is not null;
        }
        finally
        {
            Interlocked.Decrement(ref activeNavigationJumpDepth);
        }
    }

    /// <summary>
    /// Queries <c>textDocument/definition</c> for the given document and 1-based cursor position, then opens
    /// and navigates to the first resolved target in this window (verifying window/workspace epoch before committing).
    /// </summary>
    public async Task<bool> NavigateToLspDefinitionAsync(
        Uri documentUri,
        int lineNumber,
        int column,
        CancellationToken cancellation = default)
    {
        var expectedEpoch = WorkspaceEpoch;
        var locations = await RequestLspDefinitionAsync(documentUri, lineNumber, column, cancellation).ConfigureAwait(false);
        if (locations.Count == 0 || !WindowScope.IsActive || WorkspaceEpoch != expectedEpoch)
            return false;

        var target = locations[0];
        return await NavigateToLocationTargetAsync(
            documentUri,
            target.TargetUri,
            target.StartLineNumber,
            target.StartColumn,
            target.EndLineNumber,
            target.EndColumn,
            cancellation).ConfigureAwait(false);
    }

    /// <summary>Queries <c>textDocument/typeDefinition</c> and navigates to the first resolved target.</summary>
    public async Task<bool> NavigateToLspTypeDefinitionAsync(
        Uri documentUri,
        int lineNumber,
        int column,
        CancellationToken ct = default)
    {
        var expectedEpoch = WorkspaceEpoch;
        var locations = await RequestLspTypeDefinitionAsync(documentUri, lineNumber, column, ct).ConfigureAwait(false);
        if (locations.Count == 0 || !WindowScope.IsActive || WorkspaceEpoch != expectedEpoch)
            return false;

        var target = locations[0];
        return await NavigateToLocationTargetAsync(
            documentUri,
            target.TargetUri,
            target.StartLineNumber,
            target.StartColumn,
            target.EndLineNumber,
            target.EndColumn,
            ct).ConfigureAwait(false);
    }

    /// <summary>Queries <c>textDocument/implementation</c> and navigates to the first resolved target.</summary>
    public async Task<bool> NavigateToLspImplementationAsync(
        Uri documentUri,
        int lineNumber,
        int column,
        CancellationToken ct = default)
    {
        var expectedEpoch = WorkspaceEpoch;
        var locations = await RequestLspImplementationAsync(documentUri, lineNumber, column, ct).ConfigureAwait(false);
        if (locations.Count == 0 || !WindowScope.IsActive || WorkspaceEpoch != expectedEpoch)
            return false;

        var target = locations[0];
        return await NavigateToLocationTargetAsync(
            documentUri,
            target.TargetUri,
            target.StartLineNumber,
            target.StartColumn,
            target.EndLineNumber,
            target.EndColumn,
            ct).ConfigureAwait(false);
    }

    /// <summary>Queries <c>textDocument/declaration</c> and navigates to the first resolved target.</summary>
    public async Task<bool> NavigateToLspDeclarationAsync(
        Uri documentUri,
        int lineNumber,
        int column,
        CancellationToken ct = default)
    {
        var expectedEpoch = WorkspaceEpoch;
        var locations = await RequestLspDeclarationAsync(documentUri, lineNumber, column, ct).ConfigureAwait(false);
        if (locations.Count == 0 || !WindowScope.IsActive || WorkspaceEpoch != expectedEpoch)
            return false;

        var target = locations[0];
        return await NavigateToLocationTargetAsync(
            documentUri,
            target.TargetUri,
            target.StartLineNumber,
            target.StartColumn,
            target.EndLineNumber,
            target.EndColumn,
            ct).ConfigureAwait(false);
    }

    private EditorSession? FindOpenSessionByCanonicalOrRealUri(Uri documentUri)
    {
        var canonical = WorkspaceEditTransactionCoordinator.CanonicalizeUri(documentUri);
        if (FindOpenSessionByUriCore(canonical) is { } exact)
            return exact;

        if (!canonical.IsFile)
            return null;

        var targetKey = WorkspaceLanguageServiceManager.NormalizeDocumentUriKey(canonical);
        var openSessions = GetAllOpenSessionsCore();
        for (int i = 0; i < openSessions.Count; i++)
        {
            var candidate = openSessions[i];
            if (!candidate.IsDisposed &&
                string.Equals(
                    WorkspaceLanguageServiceManager.NormalizeDocumentUriKey(candidate.CanonicalUri),
                    targetKey,
                    StringComparison.Ordinal))
            {
                return candidate;
            }
        }
        return null;
    }

    internal void SetExtensionLanguageServer(string extensionId, ExtensionLanguageServerRequest request) =>
        languageServices?.SetExtensionLanguageServer(extensionId, request);

    internal void RemoveExtensionLanguageServers(string extensionId, string? id = null) =>
        languageServices?.RemoveExtensionLanguageServers(extensionId, id);

    internal void ConfigureLanguageServicesForTesting(
        ILanguageServerTransport? transport = null,
        LanguageServerRestartPolicy? restartPolicy = null) =>
        languageServices?.ConfigureForTesting(transport, restartPolicy);

    partial void InitializeLanguageServices()
    {
        if (Configuration is not null)
        {
            languageServerSchemaRegistration = Configuration.RegisterDefinitions(
                "builtin.languageServices",
                0,
                [LanguageServerConfigParser.CreateSettingDefinition()]);
            WindowScope.RegisterDisposable(languageServerSchemaRegistration, "language_server_schema");
        }

        var manager = new WorkspaceLanguageServiceManager(
            getConfigSnapshot: () => ConfigurationSnapshot,
            getOpenSessions: GetAllOpenSessionsCore,
            getFallbackWorkspaceRoot: () => WorkspaceFolderPath,
            uiDispatcher: uiDispatcher,
            diagnosticSink: new LanguageServiceOutputDiagnosticSink(this, Diagnostics),
            scopeId: WindowId.Value,
            diagnosticStore: diagnosticStore,
            applyWorkspaceEditHandler: HandleLspServerApplyWorkspaceEditAsync);

        manager.DiagnosticsChanged += OnLanguageServicesDiagnosticsChanged;
        manager.SessionStatusChanged += OnLanguageServicesStatusChanged;
        manager.DocumentBound += OnLanguageServicesDocumentBound;
        languageServices = manager;

        // Register on WindowScope so async shutdown/process reaping runs off UI thread (LIFO: before config & ephemeral profile cleanup).
        WindowScope.RegisterAsyncDisposable(manager, "language_services");

        var registry = EnsureDocumentSessionsInitialized();
        registry.SessionCreated += OnLanguageServiceSessionCreated;
        registry.SessionDisposed += OnLanguageServiceSessionDisposed;
        registry.SessionSaved += OnLanguageServiceSessionSaved;

        ConfigurationChanged += OnLanguageServiceConfigurationChanged;
        InitializeProblemsPanel();
        InitializeSourceControl();
        InitializeTerminalService();
    }

    partial void StartLanguageServicesOnMount()
    {
        languageServices?.Start(WorkspaceEpoch);
        TriggerRefreshGitStatus();
    }

    partial void DetachLanguageServicesForTeardown()
    {
        if (Interlocked.Exchange(ref languageServicesDetached, 1) != 0)
            return;

        CloseCodeActionAndRenameOverlaysOnTeardown();
        DetachProblemsPanel();
        DetachSourceControlOnTeardown();
        DetachSearchAndQuickOpenOnTeardown();
        DetachTerminalServiceOnTeardown();

        ConfigurationChanged -= OnLanguageServiceConfigurationChanged;

        if (sessionRegistry is { } registry)
        {
            registry.SessionCreated -= OnLanguageServiceSessionCreated;
            registry.SessionDisposed -= OnLanguageServiceSessionDisposed;
            registry.SessionSaved -= OnLanguageServiceSessionSaved;
        }

        KeyValuePair<EditorSession, Action<string>>[] languageHandlersSnapshot;
        lock (languageServiceLanguageHandlersLock)
        {
            languageHandlersSnapshot = languageServiceLanguageHandlers.Count == 0
                ? []
                : [.. languageServiceLanguageHandlers];
            languageServiceLanguageHandlers.Clear();
        }

        for (int i = 0; i < languageHandlersSnapshot.Length; i++)
        {
            var (session, handler) = languageHandlersSnapshot[i];
            try { session.Buffer.LanguageChanged -= handler; }
            catch (ObjectDisposedException) { }
        }

        if (languageServices is { } mgr)
        {
            mgr.DiagnosticsChanged -= OnLanguageServicesDiagnosticsChanged;
            mgr.SessionStatusChanged -= OnLanguageServicesStatusChanged;
            mgr.DocumentBound -= OnLanguageServicesDocumentBound;
            mgr.DetachForTeardown();
        }
    }

    partial void NotifyLanguageServicesWorkspaceChanged(long workspaceEpoch)
    {
        CloseCodeActionAndRenameOverlaysOnTeardown();
        languageServices?.OnWorkspaceChanged(workspaceEpoch);
        OnProblemsWorkspaceChanged(workspaceEpoch);
        OnSourceControlWorkspaceChanged();
        OnSearchAndQuickOpenWorkspaceChanged();
        OnOutputAndReferencesWorkspaceChanged(workspaceEpoch);
    }

    partial void NotifyLanguageServicesConfigurationOrTrustChanged()
    {
        languageServices?.OnConfigurationOrTrustChanged();
    }

    private void OnLanguageServiceConfigurationChanged(ConfigurationChangeEvent change)
    {
        if (change.WorkspaceEpoch != WorkspaceEpoch)
            return;

        if (change.AffectsConfiguration(LanguageServerConfigKeys.LanguageServers))
            languageServices?.OnConfigurationOrTrustChanged();

        languageServices?.NotifyRunningServersConfigurationChanged(change);
    }

    // Language changes after open (files.associations, "Change Language Mode") rebind the document's server.
    private readonly Lock languageServiceLanguageHandlersLock = new();
    private readonly Dictionary<EditorSession, Action<string>> languageServiceLanguageHandlers = new(ReferenceEqualityComparer.Instance);

    private void OnLanguageServiceSessionCreated(EditorSession session)
    {
        if (Volatile.Read(ref languageServicesDetached) != 0 || session.IsDisposed)
            return;

        Action<string> handler = _ => languageServices?.OnDocumentSessionLanguageChanged(session);
        try
        {
            session.Buffer.LanguageChanged += handler;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        bool shouldUnsubscribe = false;
        lock (languageServiceLanguageHandlersLock)
        {
            if (Volatile.Read(ref languageServicesDetached) != 0 || session.IsDisposed)
                shouldUnsubscribe = true;
            else
                languageServiceLanguageHandlers[session] = handler;
        }

        if (shouldUnsubscribe)
        {
            try { session.Buffer.LanguageChanged -= handler; }
            catch (ObjectDisposedException) { }
            return;
        }

        languageServices?.OnDocumentSessionOpened(session);
    }

    private void OnLanguageServiceSessionDisposed(EditorSession session)
    {
        Action<string>? handler;
        lock (languageServiceLanguageHandlersLock)
            languageServiceLanguageHandlers.Remove(session, out handler);
        if (handler is not null)
        {
            try { session.Buffer.LanguageChanged -= handler; }
            catch (ObjectDisposedException) { }
        }
        languageServices?.OnDocumentSessionDisposed(session);
    }

    private void OnLanguageServiceSessionSaved(EditorSession session, WorkingCopySave save)
    {
        languageServices?.OnDocumentSessionSaved(session, save);
        NotifySourceControlDocumentSaved();
    }

    private void OnLanguageServicesDiagnosticsChanged(Uri uri, IReadOnlyList<LanguageClientDiagnostic> diagnostics)
    {
        try { LanguageDiagnosticsChanged?.Invoke(uri, diagnostics); }
        catch { }
    }

    private void OnLanguageServicesStatusChanged(LanguageServerSessionStatus status)
    {
        var summary = FormatLanguageServerStatusOutputLine(status);
        if (!string.IsNullOrEmpty(summary))
            AppendOutputLine(LanguageServicesOutputChannel, summary);

        try { LanguageServerStatusChanged?.Invoke(status); }
        catch { }
    }

    private void OnLanguageServicesDocumentBound(Uri documentUri)
    {
        try { LanguageServerDocumentBound?.Invoke(documentUri); }
        catch { }
    }

    private static string FormatLanguageServerStatusOutputLine(LanguageServerSessionStatus status)
    {
        var langs = status.Languages.Count > 0 ? string.Join(",", status.Languages) : "*";
        var serverInfo = string.IsNullOrWhiteSpace(status.ServerName)
            ? string.Empty
            : string.IsNullOrWhiteSpace(status.ServerVersion)
                ? $" ({status.ServerName})"
                : $" ({status.ServerName} {status.ServerVersion})";

        return status.State switch
        {
            LanguageServerSessionState.Ready =>
                $"[{status.ServerId}] Ready{serverInfo} · gen={status.Generation} · langs={langs}",
            LanguageServerSessionState.Reconnecting =>
                $"[{status.ServerId}] Reconnecting (attempt {status.RestartAttempt}{(string.IsNullOrWhiteSpace(status.LastFailureKind) ? "" : $", reason={status.LastFailureKind}")})",
            LanguageServerSessionState.Failed =>
                $"[{status.ServerId}] Failed{(string.IsNullOrWhiteSpace(status.LastFailureKind) ? "" : $" ({status.LastFailureKind})")}",
            LanguageServerSessionState.Paused =>
                $"[{status.ServerId}] Paused after {status.RestartAttempt} consecutive failures{(string.IsNullOrWhiteSpace(status.LastFailureKind) ? "" : $" ({status.LastFailureKind})")}",
            LanguageServerSessionState.Starting =>
                $"[{status.ServerId}] Starting (gen={status.Generation}, langs={langs})",
            LanguageServerSessionState.Stopped =>
                $"[{status.ServerId}] Stopped (gen={status.Generation})",
            _ when !string.IsNullOrWhiteSpace(status.BlockedReason) =>
                $"[{status.ServerId}] Blocked ({status.BlockedReason})",
            _ => string.Empty,
        };
    }

    private sealed class LanguageServiceOutputDiagnosticSink(Workbench owner, IDiagnosticSink inner) : IDiagnosticSink
    {
        public void Record(DiagnosticEntry entry)
        {
            inner.Record(entry);

            if (!string.Equals(entry.Category, "language.server", StringComparison.Ordinal))
                return;

            if (entry.Severity >= AwA.Code.Core.Foundation.DiagnosticSeverity.Warning ||
                entry.EventName.Contains("log", StringComparison.OrdinalIgnoreCase) ||
                entry.EventName.Contains("disconnect", StringComparison.OrdinalIgnoreCase) ||
                entry.EventName.Contains("restart", StringComparison.OrdinalIgnoreCase))
            {
                var target = string.IsNullOrWhiteSpace(entry.AnonymousTargetId) ? "lsp" : entry.AnonymousTargetId;
                var detail = string.IsNullOrWhiteSpace(entry.ErrorKind) ? string.Empty : $" ({entry.ErrorKind})";
                owner.AppendOutputLine(
                    LanguageServicesOutputChannel,
                    $"[{entry.Severity}] [{target}] {entry.EventName}{detail}");
            }
        }

        public IReadOnlyList<DiagnosticEntry> Snapshot() => inner.Snapshot();
    }

    // Parallel contract hooks implemented by Workbench.Problems.cs (P2-PROBLEMS-UI) and Workbench.CodeActionsAndRename.cs.
    partial void InitializeProblemsPanel();
    partial void DetachProblemsPanel();
    partial void OnProblemsWorkspaceChanged(long workspaceEpoch);
    partial void CloseCodeActionAndRenameOverlaysOnTeardown();
}

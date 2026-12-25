using AwA.Code.Core;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Languages;
using AwA.Code.Desktop.LanguageFeatures;

namespace AwA.Code.Desktop;

/// <summary>
/// T-track language features wiring on <see cref="Workbench"/>:
/// resolves language IDs (including <c>files.associations</c> hot-reload), updates open <see cref="EditorSession"/>
/// buffers and language-overridable tab settings, attaches/disposes live <see cref="WorkspaceReferenceCodeLensProvider"/>
/// registrations cleanly per pane/session/language, and provides overlay/modal suggest suppression guards.
/// </summary>
public sealed partial class Workbench
{
    private int languageFeaturesInitialized;
    private int languageFeaturesDisposed;
    private long lastSyncedAssociationsGeneration = -1;
    private readonly Dictionary<long, SessionCodeLensAttachment> codeLensAttachments = new();

    private sealed class SessionCodeLensAttachment : IDisposable
    {
        private readonly Workbench owner;
        private readonly EditorSession session;
        private readonly Action<string> languageChangedHandler;
        private readonly Action<EditorSession, WorkingCopySave> savedHandler;
        private IDisposable? registration;
        private string? registeredLanguageId;
        private bool disposed;

        public HashSet<EditorPane> AttachedPanes { get; } = new(ReferenceEqualityComparer.Instance);
        public WorkspaceReferenceCodeLensProvider Provider { get; }

        public SessionCodeLensAttachment(Workbench owner, EditorSession session)
        {
            this.owner = owner;
            this.session = session;
            Provider = new WorkspaceReferenceCodeLensProvider(
                owner.CaptureCodeLensContextOnUi,
                owner.RequestLspCodeLensesForFileAsync,
                owner.ResolveLspCodeLensForFileAsync,
                owner.FormatReferenceCodeLensLabel,
                owner.HasActiveLspCodeLensForDocument);
            languageChangedHandler = OnBufferLanguageChanged;
            savedHandler = OnSessionSaved;
            session.Buffer.LanguageChanged += languageChangedHandler;
            session.Saved += savedHandler;
        }

        public void ReconcileLanguage(string languageId)
        {
            if (disposed || session.IsDisposed || session.Buffer.IsDisposed)
            {
                DisposeRegistration();
                return;
            }

            if (!WorkspaceReferenceCodeLensAnalyzer.IsSupportedLanguage(languageId))
            {
                DisposeRegistration();
                return;
            }

            if (registration is not null && string.Equals(registeredLanguageId, languageId, StringComparison.Ordinal))
                return;

            DisposeRegistration();
            registeredLanguageId = languageId;
            registration = session.Buffer.RegisterCodeLensProvider(Provider, languageId);
        }

        private void OnBufferLanguageChanged(string newLanguageId)
        {
            if (disposed) return;
            ReconcileLanguage(newLanguageId);
        }

        private void OnSessionSaved(EditorSession savedSession, WorkingCopySave _)
        {
            if (disposed) return;
            owner.NotifyPeerCodeLensProvidersOnUi(savedSession.SessionId);
        }

        private void DisposeRegistration()
        {
            var reg = Interlocked.Exchange(ref registration, null);
            registeredLanguageId = null;
            try { reg?.Dispose(); }
            catch { }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try { session.Buffer.LanguageChanged -= languageChangedHandler; }
            catch { }
            try { session.Saved -= savedHandler; }
            catch { }
            DisposeRegistration();
            AttachedPanes.Clear();
        }
    }

    /// <summary>Resolves the effective canonical language ID for a file path under current <c>files.associations</c>.</summary>
    public string ResolveLanguageIdForPath(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        Uri? resourceUri = null;
        try
        {
            resourceUri = new Uri(Path.GetFullPath(filePath));
        }
        catch
        {
            // Fall back to path/filename resolution when given a bare filename.
        }
        return FileAssociationsResolver.ResolveLanguageId(filePath, configuration?.Snapshot, resourceUri);
    }

    internal void EnsureLanguageFeaturesInitializedOnUi()
    {
        if (Volatile.Read(ref languageFeaturesDisposed) != 0)
            return;

        if (Interlocked.Exchange(ref languageFeaturesInitialized, 1) != 0)
            return;

        var registry = EnsureDocumentSessionsInitialized();
        registry.SessionCreated += OnLanguageFeaturesSessionCreated;

        ConfigurationChanged += OnLanguageFeaturesConfigurationChanged;
        LanguageServerStatusChanged += OnLanguageFeaturesServerStatusChanged;
        LanguageServerDocumentBound += OnLanguageFeaturesDocumentBound;
        WindowScope.RegisterCleanup(DisposeLanguageFeaturesOnCleanup, "language_features");
        ReconcileOpenSessionsLanguageAssociationsOnUi(force: true);
    }

    internal void AttachEditorPaneLanguageFeaturesOnUi(EditorTab tab, EditorPane? pane = null)
    {
        EnsureLanguageFeaturesInitializedOnUi();
        if (tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
            return;

        ReconcileSessionLanguageAssociationOnUi(tab.Session);
        var currentGen = configuration?.Snapshot.Generation ?? -1;
        if (currentGen != lastSyncedAssociationsGeneration)
        {
            ReconcileOpenSessionsLanguageAssociationsOnUi(force: false);
        }

        EnsureCodeLensProviderAttachedOnUi(tab.Session, pane);
    }

    internal void DetachEditorPaneLanguageFeaturesOnUi(EditorTab tab, EditorPane pane)
    {
        if (!codeLensAttachments.TryGetValue(tab.Session.SessionId, out var attachment))
            return;

        attachment.AttachedPanes.Remove(pane);
        if (attachment.AttachedPanes.Count == 0)
        {
            codeLensAttachments.Remove(tab.Session.SessionId);
            attachment.Dispose();
        }
    }

    private void EnsureCodeLensProviderAttachedOnUi(EditorSession session, EditorPane? pane)
    {
        if (Volatile.Read(ref languageFeaturesDisposed) != 0 ||
            session.IsDisposed ||
            session.Buffer.IsDisposed ||
            session.Document.IsLargeFileReadOnly)
        {
            return;
        }

        if (!codeLensAttachments.TryGetValue(session.SessionId, out var attachment))
        {
            attachment = new SessionCodeLensAttachment(this, session);
            codeLensAttachments[session.SessionId] = attachment;
        }

        if (pane is not null)
            attachment.AttachedPanes.Add(pane);

        attachment.ReconcileLanguage(session.Buffer.LanguageId);
    }

    private void NotifyPeerCodeLensProvidersOnUi(long sourceSessionId)
    {
        if (Volatile.Read(ref languageFeaturesDisposed) != 0 || !WindowScope.IsActive)
            return;

        void Notify()
        {
            foreach (var (sessionId, attachment) in codeLensAttachments)
            {
                if (sessionId == sourceSessionId)
                    continue;
                attachment.Provider.NotifyChanged();
            }
        }

        if (uiDispatcher.CheckAccess())
            Notify();
        else if (uiDispatcher.IsAlive)
            PostForEpoch(uiDispatcher.CurrentEpoch, Notify, DiagnosticCategories.Workspace, "codelens.peer_refresh");
    }

    private void OnLanguageFeaturesServerStatusChanged(AwA.Code.Core.LanguageServices.LanguageServerSessionStatus _) =>
        NotifyPeerCodeLensProvidersOnUi(sourceSessionId: -1);

    private void OnLanguageFeaturesDocumentBound(Uri _) =>
        NotifyPeerCodeLensProvidersOnUi(sourceSessionId: -1);

    private (string? WorkspaceRoot, IReadOnlyDictionary<string, string>? OpenDocumentsByRealPath) CaptureCodeLensContextOnUi()
    {
        var root = WorkspaceFolderPath;
        if (!WindowScope.IsActive || !uiDispatcher.CheckAccess())
            return (root, null);

        var openSessions = GetAllOpenSessionsCore();
        if (openSessions.Count == 0)
            return (root, null);

        const int maxOpenDocCharsForLocalScan = 256 * 1024;
        Dictionary<string, string>? openDocs = null;
        for (int i = 0; i < openSessions.Count; i++)
        {
            var s = openSessions[i];
            if (s.IsDisposed || s.Buffer.IsDisposed || !s.CanonicalUri.IsFile)
                continue;
            if (s.Document.IsLargeFileReadOnly || s.Document.TextLength > maxOpenDocCharsForLocalScan)
                continue;
            if (!WorkspaceReferenceCodeLensAnalyzer.IsSupportedLanguage(s.Buffer.LanguageId))
                continue;

            openDocs ??= [with(capacity: openSessions.Count, comparer: StringComparer.Ordinal)];
            openDocs[WorkspaceReferenceCodeLensAnalyzer.NormalizePathKey(s.CanonicalUri.LocalPath)] =
                !s.Document.Dirty ? s.Document.Text : s.Buffer.GetText();
        }
        return (root, openDocs);
    }

    internal bool ShouldSuppressSuggestOnUi()
    {
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive)
            return true;

        if (comparison.Peek() is not null ||
            prompt.Peek() is not null ||
            trustPrompt.Peek() is not null ||
            IsWorkspaceTrustPromptOpenOnUi ||
            palette.Peek() ||
            manageMenuOpen.Peek() ||
            SettingsModalOpenState.Peek() ||
            SettingsEditorTabOpenState.Peek() ||
            contextMenu.Peek() is not null ||
            IsExplorerOrTabContextMenuOpen ||
            IsAnyQuickInputOpenOnUi ||
            IsFocusedInsideQuickInputOnUi() ||
            IsImeComposingOnUi())
        {
            return true;
        }

        var active = current.Peek();
        if (active is null || active.Session.IsDisposed || IsTabReadOnlyOnUi(active))
            return true;

        return false;
    }

    private void OnLanguageFeaturesSessionCreated(EditorSession session)
    {
        if (!WindowScope.IsActive || session.IsDisposed)
            return;

        if (uiDispatcher.CheckAccess())
        {
            ReconcileSessionLanguageAssociationOnUi(session);
        }
        else
        {
            var expectedEpoch = uiDispatcher.CurrentEpoch;
            PostForEpoch(
                expectedEpoch,
                () => ReconcileSessionLanguageAssociationOnUi(session),
                DiagnosticCategories.Workspace,
                "language_features.session_created");
        }
    }

    private void OnLanguageFeaturesConfigurationChanged(ConfigurationChangeEvent change)
    {
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive)
            return;
        if (change.WorkspaceEpoch != WorkspaceEpoch)
            return;
        if (!change.AffectsConfiguration(FileAssociationsResolver.KeyFilesAssociations))
            return;

        var capturedUiEpoch = uiDispatcher.CurrentEpoch;
        var capturedWorkspaceEpoch = change.WorkspaceEpoch;
        PostForEpoch(
            capturedUiEpoch,
            () =>
            {
                if (!WindowScope.IsActive || WorkspaceEpoch != capturedWorkspaceEpoch)
                    return;
                ReconcileOpenSessionsLanguageAssociationsOnUi(force: true);
            },
            DiagnosticCategories.Workspace,
            "language_features.associations_changed");
    }

    internal void ReconcileOpenSessionsLanguageAssociationsOnUi(bool force)
    {
        if (!WindowScope.IsActive)
            return;

        var snapshot = configuration?.Snapshot;
        if (snapshot is null)
            return;

        if (!force && snapshot.Generation == lastSyncedAssociationsGeneration)
            return;

        lastSyncedAssociationsGeneration = snapshot.Generation;

        bool anyLanguageChanged = false;
        foreach (var session in GetAllOpenSessionsCore())
        {
            if (ReconcileSessionLanguageAssociationOnUi(session, snapshot))
            {
                anyLanguageChanged = true;
            }
        }

        if (anyLanguageChanged)
        {
            SyncConfigurationContextKeysForActiveTabOnUi(snapshot);
            BumpStatusPickerRevisionOnUi();
            extensions.NotifyWorkbenchLayoutChanged();
        }
    }

    private bool ReconcileSessionLanguageAssociationOnUi(EditorSession session, ConfigurationSnapshot? snapshot = null)
    {
        if (session.IsDisposed || session.Buffer.IsDisposed || session.Document.IsLargeFileReadOnly)
            return false;

        var effectiveSnapshot = snapshot ?? configuration?.Snapshot;
        var resolved = FileAssociationsResolver.ResolveLanguageId(
            session.Document.Path,
            effectiveSnapshot,
            session.CanonicalUri);

        if (string.Equals(session.Buffer.LanguageId, resolved, StringComparison.Ordinal))
            return false;

        session.Buffer.SetLanguage(resolved);
        extensions.NotifyLanguageEncountered(resolved);

        // Keep P1-A's [language] overrides in sync for every open tab sharing this session.
        var currentTabs = tabs.Peek();
        for (int i = 0; i < currentTabs.Length; i++)
        {
            var tab = currentTabs[i];
            if (!ReferenceEquals(tab.Session, session) || tab.Session.IsDisposed)
                continue;

            var updatedSettings = ResolveEditorSettingsForTab(session.CanonicalUri, tab.Language);
            if (!Equals(tab.Settings.Peek(), updatedSettings))
            {
                tab.Settings.Value = updatedSettings;
            }
        }

        return true;
    }

    private void DisposeLanguageFeaturesOnCleanup()
    {
        if (Interlocked.Exchange(ref languageFeaturesDisposed, 1) != 0)
            return;

        ConfigurationChanged -= OnLanguageFeaturesConfigurationChanged;
        LanguageServerStatusChanged -= OnLanguageFeaturesServerStatusChanged;
        LanguageServerDocumentBound -= OnLanguageFeaturesDocumentBound;
        if (sessionRegistry is { } registry)
        {
            registry.SessionCreated -= OnLanguageFeaturesSessionCreated;
        }

        foreach (var attachment in codeLensAttachments.Values)
            attachment.Dispose();
        codeLensAttachments.Clear();
    }
}

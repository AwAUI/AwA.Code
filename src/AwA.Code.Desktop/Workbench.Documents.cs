using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Code.Core;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Foundation;
using CoreTextRange = AwA.Code.Core.TextRange;

namespace AwA.Code.Desktop;

/// <summary>
/// P0-E document/session/lease/save lifecycle methods for <see cref="Workbench"/>.
/// Kept in a dedicated partial file so Peer A owns <c>Workbench.cs</c> wiring without merge conflicts.
/// </summary>
public sealed partial class Workbench
{
    private DocumentSessionRegistry? sessionRegistry;
    private readonly Lock autoSaveGate = new();
    private readonly Dictionary<long, CancellationTokenSource> autoSaveTimers = new();

    internal DocumentSessionRegistry DocumentSessions => EnsureDocumentSessionsInitialized();

    internal DocumentSessionRegistry EnsureDocumentSessionsInitialized()
    {
        if (sessionRegistry is not null)
            return sessionRegistry;

        var registry = new DocumentSessionRegistry(
            documents,
            (fn, ct) => InvokeOnUiAsync(fn, ct));
        registry.SessionContentChanged += OnSessionContentChanged;
        registry.SessionSaved += OnSessionSaved;
        sessionRegistry = registry;
        return registry;
    }

    internal void DisposeDocumentSessionsCore()
    {
        CancelAllAutoSaveTimers();
        DetachLanguageServicesForTeardown();

        if (sessionRegistry is { } registry)
        {
            registry.SessionContentChanged -= OnSessionContentChanged;
            registry.SessionSaved -= OnSessionSaved;
            registry.DisposeAll();
        }

        // Also clean up any legacy sessions that were opened directly via Workbench.cs before full cutover.
        foreach (var tab in tabs.Peek().DistinctBy(t => t.Session))
        {
            tab.Lease = null;
            if (!tab.Session.IsDisposed)
                DisposeSession(tab.Session);
        }

        foreach (var session in backgroundSessions.Values.ToArray())
        {
            if (!session.IsDisposed)
                DisposeSession(session);
        }
        backgroundSessions.Clear();
    }

    internal IReadOnlyList<EditorSession> GetAllOpenSessionsCore()
    {
        var seen = new HashSet<long>();
        var list = new List<EditorSession>();
        if (sessionRegistry is { } registry)
        {
            foreach (var session in registry.GetOpenSessions())
            {
                if (!session.IsDisposed && seen.Add(session.SessionId))
                    list.Add(session);
            }
        }

        foreach (var tab in tabs.Peek())
        {
            if (!tab.Session.IsDisposed && seen.Add(tab.Session.SessionId))
                list.Add(tab.Session);
        }

        foreach (var session in backgroundSessions.Values)
        {
            if (!session.IsDisposed && seen.Add(session.SessionId))
                list.Add(session);
        }

        return list;
    }

    internal EditorSession? FindOpenSessionByUriCore(Uri canonicalUri)
    {
        if (sessionRegistry is { } registry && registry.FindByUri(canonicalUri) is { } managed)
            return managed;

        var key = WorkspaceEditTransactionCoordinator.CanonicalUriKey(canonicalUri);
        foreach (var tab in tabs.Peek())
        {
            if (!tab.Session.IsDisposed &&
                WorkspaceEditTransactionCoordinator.CanonicalUriKey(tab.Session.CanonicalUri) == key)
                return tab.Session;
        }

        if (backgroundSessions.TryGetValue(key, out var leased) && !leased.IsDisposed)
            return leased;

        return null;
    }

    internal EditorTab[] GetDirtyOpenTabsCore() =>
        tabs.Peek().DistinctBy(t => t.Session).Where(t => !t.Session.IsDisposed && t.Document.Dirty).ToArray();

    internal bool HasPendingSavesCore() =>
        (sessionRegistry?.HasAnyPendingSaves() ?? false) ||
        tabs.Peek().Any(t => !t.Session.IsDisposed && t.Document.HasPendingSaves);

    internal void OpenDocumentCore(string path)
    {
        var registry = EnsureDocumentSessionsInitialized();
        if (registry.IsShuttingDown) return;

        var group = current.Peek()?.Group ?? groups.Peek()[0];
        var fullPath = Path.GetFullPath(path);
        var uri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(fullPath));

        if (FindOpenSessionByUriCore(uri) is { } existing)
        {
            ShowSessionInGroupCore(existing, group);
            registry.ReleaseBackgroundLease(uri);
            return;
        }

        Run(
            () => Task.Run(() => registry.OpenLeaseAsync(uri, DocumentLeaseKind.View)),
            lease =>
            {
                if (registry.IsShuttingDown || lease.Session.IsDisposed)
                {
                    lease.Release(discard: false);
                    return;
                }

                AttachLeaseToGroup(lease, group, preserveFocus: false);
                registry.ReleaseBackgroundLease(uri);
            });
    }

    internal EditorTab ShowSessionInGroupCore(EditorSession session, EditorGroup group, bool preserveFocus = false)
    {
        if (!session.IsDisposed && !session.Buffer.IsDisposed && IsMetadataFile(session.Document.Path))
            session.Buffer.IsReadOnly = true;

        var existing = tabs.Peek().FirstOrDefault(t => t.Session == session && t.Group == group);
        if (existing is not null)
        {
            FocusOrSelectTab(existing, group, preserveFocus);
            return existing;
        }

        DocumentSessionLease? viewLease = null;
        if (sessionRegistry is { } registry)
            viewLease = registry.TryAcquireLease(session, DocumentLeaseKind.View);

        var tab = new EditorTab(session, group) { Lease = viewLease };
        tab.Settings.Value = ResolveEditorSettingsForTab(session.CanonicalUri, tab.Language);
        tab.SelectionsChanged += OnTabSelectionsChanged;
        tabs.Value = [.. tabs.Peek(), tab];

        FocusOrSelectTab(tab, group, preserveFocus);
        return tab;
    }

    private EditorTab AttachLeaseToGroup(DocumentSessionLease lease, EditorGroup group, bool preserveFocus)
    {
        if (!lease.Session.IsDisposed && !lease.Session.Buffer.IsDisposed && IsMetadataFile(lease.Session.Document.Path))
            lease.Session.Buffer.IsReadOnly = true;

        var existing = tabs.Peek().FirstOrDefault(t => t.Session == lease.Session && t.Group == group);
        if (existing is not null)
        {
            // Existing tab already holds a view lease; release the redundant one cleanly.
            lease.Release(discard: false);
            FocusOrSelectTab(existing, group, preserveFocus);
            return existing;
        }

        var tab = new EditorTab(lease.Session, group) { Lease = lease };
        tab.Settings.Value = ResolveEditorSettingsForTab(lease.Session.CanonicalUri, tab.Language);
        tab.SelectionsChanged += OnTabSelectionsChanged;
        tabs.Value = [.. tabs.Peek(), tab];

        FocusOrSelectTab(tab, group, preserveFocus);
        return tab;
    }

    private void FocusOrSelectTab(EditorTab tab, EditorGroup group, bool preserveFocus)
    {
        if (!preserveFocus || current.Peek() is null || current.Peek()!.Group == group)
        {
            Activate(tab);
        }
        else
        {
            group.Selected.Value = tab;
            if (comparison.Peek()?.Tab == tab) comparison.Value = null;
            TrimInactiveEditorCachesOnUi();
            extensions.NotifyWorkbenchLayoutChanged();
        }
    }

    internal DocumentReleaseStatus CloseTabCore(EditorTab tab, bool discard = false) =>
        CloseTabNestedOnUi(tab, discard);

    internal void SaveTabsCore(EditorTab[] targets, Action? onClean = null, Action? onFailed = null)
    {
        var uniqueTabs = targets.Where(t => !t.Session.IsDisposed).DistinctBy(t => t.Session).ToArray();
        if (uniqueTabs.Length == 0)
        {
            onClean?.Invoke();
            return;
        }

        var registry = EnsureDocumentSessionsInitialized();
        var saveCt = WindowScope.LifetimeToken;
        Run(async () =>
        {
            var outcomes = await Task.WhenAll(uniqueTabs.Select(async tab =>
            {
                await FormatTabBeforeSaveIfEnabledAsync(tab, saveCt).ConfigureAwait(false);
                await ApplyFileSaveTransformationsAsync(tab.Session, saveCt).ConfigureAwait(false);
                var outcome = registry.FindByUri(tab.Session.CanonicalUri) == tab.Session
                    ? await registry.SaveSessionAsync(tab.Session, saveCt).ConfigureAwait(false)
                    : await SaveLegacySessionAsync(tab.Session).ConfigureAwait(false);
                if (outcome.Saved && !tab.Session.IsDisposed)
                {
                    CancelAutoSaveForSession(tab.Session.SessionId);
                    NotifyRecoveryDocumentSaved(tab.Session);
                }
                return outcome;
            })).ConfigureAwait(false);

            foreach (var outcome in outcomes)
            {
                if (outcome.Error is not null)
                    throw outcome.Error;
            }

            return uniqueTabs.All(t => !t.Document.Dirty);
        }, clean =>
        {
            RefreshDirty();
            if (clean && uniqueTabs.All(t => !t.Document.Dirty)) onClean?.Invoke();
            else onFailed?.Invoke();
        }, ex =>
        {
            RefreshDirty();
            if (ex is FileConflictException conflict && uniqueTabs.Length == 1)
            {
                uniqueTabs[0].Group.Selected.Value = uniqueTabs[0];
                current.Value = uniqueTabs[0];
                comparison.Value = new(uniqueTabs[0], conflict.Disk.Text, true);
                extensions.NotifyWorkbenchLayoutChanged();
            }
            onFailed?.Invoke();
        });

        void RefreshDirty()
        {
            foreach (var tab in uniqueTabs)
            {
                if (!tab.Session.IsDisposed)
                    tab.Dirty.Value = tab.Document.Dirty;
            }
        }
    }

    private static async Task<DocumentSessionSaveOutcome> SaveLegacySessionAsync(EditorSession session)
    {
        try
        {
            await session.Document.SaveAsync().ConfigureAwait(false);
            return new DocumentSessionSaveOutcome(!session.Document.Dirty, session.Document.Dirty, null);
        }
        catch (Exception ex)
        {
            return new DocumentSessionSaveOutcome(false, session.Document.Dirty, null, ex);
        }
    }

    internal void ReleaseHostOnlyDocumentLeasesCore()
    {
        Post(() =>
        {
            sessionRegistry?.ReleaseBackgroundLeases();

            if (backgroundSessions.Count == 0)
                return;

            var tabSessionIds = tabs.Peek().Select(static t => t.Session.SessionId).ToHashSet();
            foreach (var (key, session) in backgroundSessions.ToArray())
            {
                if (tabSessionIds.Contains(session.SessionId))
                {
                    backgroundSessions.Remove(key);
                    continue;
                }

                if (!session.Document.Dirty && documents.Close(session.Document, discard: false))
                {
                    backgroundSessions.Remove(key);
                    DisposeSession(session);
                }
            }
        });
    }

    internal Task<EditorSession> OpenDocumentLeaseCoreAsync(Uri canonicalUri, CancellationToken cancellation) =>
        EnsureDocumentSessionsInitialized().EnsureBackgroundLeaseAsync(canonicalUri, cancellation);

    internal async Task<EditorTab> ShowDocumentFromExtensionCoreAsync(
        Uri canonicalUri,
        int? viewColumn,
        bool preserveFocus,
        CoreTextRange? selection,
        CancellationToken cancellation)
    {
        var registry = EnsureDocumentSessionsInitialized();
        var viewLease = await registry.OpenLeaseAsync(canonicalUri, DocumentLeaseKind.View, cancellation).ConfigureAwait(false);

        try
        {
            return await InvokeOnUiAsync(() =>
            {
                if (registry.IsShuttingDown || viewLease.Session.IsDisposed)
                {
                    viewLease.Release(discard: false);
                    throw new ObjectDisposedException(nameof(EditorSession));
                }

                var targetGroup = ResolveTargetGroup(viewColumn);
                var tab = AttachLeaseToGroup(viewLease, targetGroup, preserveFocus);
                registry.ReleaseBackgroundLease(canonicalUri);

                if (selection is not null)
                {
                    var applied = tab.ApplySelections(
                        [new ExtensionSelection(selection.StartLineNumber, selection.StartColumn, selection.EndLineNumber, selection.EndColumn)],
                        source: "api");
                    extensions.NotifyTabSelectionsChanged(tab, applied, "api");
                }

                return tab;
            }, cancellation).ConfigureAwait(false);
        }
        catch
        {
            if (!viewLease.IsReleased)
                viewLease.Release(discard: false);
            throw;
        }
    }

    internal async Task<bool> SaveDocumentFromExtensionCoreAsync(Uri canonicalUri, CancellationToken cancellation)
    {
        var registry = EnsureDocumentSessionsInitialized();
        var session = await InvokeOnUiAsync(() => FindOpenSessionByUriCore(canonicalUri), cancellation).ConfigureAwait(false);
        if (session is null || session.IsDisposed)
            return false;

        await ApplyFileSaveTransformationsAsync(session, cancellation).ConfigureAwait(false);

        if (registry.FindByUri(canonicalUri) == session)
        {
            var outcome = await registry.SaveSessionAsync(session, cancellation).ConfigureAwait(false);
            return outcome.Saved;
        }

        try
        {
            await session.Document.SaveAsync(cancellation).ConfigureAwait(false);
            await InvokeOnUiAsync(() =>
            {
                if (!session.IsDisposed)
                    session.Dirty.Value = session.Document.Dirty;
                return true;
            }, cancellation).ConfigureAwait(false);
            return !session.Document.Dirty;
        }
        catch
        {
            await InvokeOnUiAsync(() =>
            {
                if (!session.IsDisposed)
                    session.Dirty.Value = session.Document.Dirty;
                return false;
            }, cancellation).ConfigureAwait(false);
            return false;
        }
    }

    internal EditorGroup GetPrimaryEditorGroupForLspTest() =>
        current.Peek()?.Group ?? groups.Peek()[0];

    internal EditorTab[] GetTabsForSessionForLspTest(EditorSession session) =>
        tabs.Peek().Where(t => ReferenceEquals(t.Session, session)).ToArray();

    // ---- File save transformations (files.trimTrailingWhitespace, files.insertFinalNewline, files.eol) & files.autoSave ----

    internal async Task ApplyFileSaveTransformationsAsync(EditorSession session, CancellationToken ct = default)
    {
        if (session is null || session.IsDisposed || !WindowScope.IsActive || IsTeardownStarted)
            return;

        if (uiDispatcher.CheckAccess())
        {
            ApplyFileSaveTransformationsOnUi(session);
            return;
        }

        if (!uiDispatcher.IsAlive)
            return;

        try
        {
            await InvokeOnUiAsync(() =>
            {
                ApplyFileSaveTransformationsOnUi(session);
                return true;
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Teardown or cancellation while saving.
        }
    }

    internal void ApplyFileSaveTransformationsOnUi(EditorSession session)
    {
        if (session is null || session.IsDisposed || session.Buffer.IsDisposed)
            return;

        var uri = session.CanonicalUri;
        var lang = session.Buffer.LanguageId;
        var snapshot = configuration?.Snapshot;
        if (snapshot is null)
            return;

        bool trimTrailing = snapshot.Get<bool>("files.trimTrailingWhitespace", uri, lang, fallback: false);
        bool insertFinalNewline = snapshot.Get<bool>("files.insertFinalNewline", uri, lang, fallback: false);
        string eolSetting = snapshot.Get<string>("files.eol", uri, lang, fallback: "auto") ?? "auto";

        string? preferredEol = eolSetting switch
        {
            "\n" => "\n",
            "\r\n" => "\r\n",
            _ => null,
        };
        session.Document.SetPreferredEol(preferredEol);

        EndOfLineSequence? targetBufferEol = preferredEol switch
        {
            "\n" => EndOfLineSequence.LF,
            "\r\n" => EndOfLineSequence.CRLF,
            _ => null,
        };

        var buffer = session.Buffer;
        bool needBufferEolChange = targetBufferEol.HasValue && buffer.EndOfLineSequence != targetBufferEol.Value;

        List<EditorDocumentEdit>? edits = null;
        int lineCount = buffer.LineCount;

        if (trimTrailing && lineCount > 0)
        {
            for (int line = 1; line <= lineCount; line++)
            {
                var content = buffer.GetLineContent(line);
                if (content.Length == 0)
                    continue;

                int end = content.Length;
                while (end > 0 && (content[end - 1] == ' ' || content[end - 1] == '\t'))
                    end--;

                if (end < content.Length)
                {
                    edits ??= [];
                    edits.Add(new EditorDocumentEdit(line, end + 1, line, content.Length + 1, string.Empty));
                }
            }
        }

        if (insertFinalNewline && lineCount > 0)
        {
            var lastLineContent = buffer.GetLineContent(lineCount);
            bool lastLineNonEmptyAfterTrim = lastLineContent.Length > 0;
            if (trimTrailing && lastLineNonEmptyAfterTrim)
            {
                int trimmedEnd = lastLineContent.Length;
                while (trimmedEnd > 0 && (lastLineContent[trimmedEnd - 1] == ' ' || lastLineContent[trimmedEnd - 1] == '\t'))
                    trimmedEnd--;
                lastLineNonEmptyAfterTrim = trimmedEnd > 0;
            }

            // Only append a final newline when the document is non-empty and does not already end with a newline.
            bool documentNonEmpty = lineCount > 1 || lastLineContent.Length > 0;
            if (documentNonEmpty && lastLineContent.Length > 0)
            {
                var newlineText = preferredEol ?? buffer.EndOfLine;
                if (edits is { Count: > 0 } && edits[^1].StartLineNumber == lineCount)
                {
                    // Merge with trailing-whitespace edit on the final line to avoid overlapping ranges.
                    var lastEdit = edits[^1];
                    if (lastLineNonEmptyAfterTrim)
                    {
                        edits[^1] = new EditorDocumentEdit(
                            lastEdit.StartLineNumber,
                            lastEdit.StartColumn,
                            lastEdit.EndLineNumber,
                            lastEdit.EndColumn,
                            newlineText);
                    }
                }
                else if (lastLineNonEmptyAfterTrim)
                {
                    edits ??= [];
                    int endCol = lastLineContent.Length + 1;
                    edits.Add(new EditorDocumentEdit(lineCount, endCol, lineCount, endCol, newlineText));
                }
            }
        }

        if ((edits is { Count: > 0 }) || needBufferEolChange)
        {
            var batch = new EditorDocumentEditBatch(buffer.Version, edits ?? [])
            {
                UndoStopBefore = false,
                UndoStopAfter = false,
                SetEndOfLine = needBufferEolChange ? targetBufferEol : null,
                Source = "files.saveTransform",
            };
            buffer.ApplyEdits(batch);
        }
    }

    internal void ScheduleAutoSaveForSessionOnUi(EditorSession session)
    {
        if (session is null)
            return;

        CancelAutoSaveForSession(session.SessionId);

        if (!WindowScope.IsActive || IsTeardownStarted || session.IsDisposed || !session.Document.Dirty)
            return;

        var snapshot = configuration?.Snapshot;
        if (snapshot is null)
            return;

        var mode = snapshot.Get<string>("files.autoSave", session.CanonicalUri, session.Buffer.LanguageId, fallback: "off") ?? "off";
        if (!string.Equals(mode, "afterDelay", StringComparison.OrdinalIgnoreCase))
            return;

        int delayMs = Math.Clamp(
            snapshot.Get<int>("files.autoSaveDelay", session.CanonicalUri, session.Buffer.LanguageId, fallback: 1000),
            100,
            60000);

        var cts = CancellationTokenSource.CreateLinkedTokenSource(WindowScope.LifetimeToken);
        lock (autoSaveGate)
        {
            if (autoSaveTimers.TryGetValue(session.SessionId, out var prev))
            {
                try { prev.Cancel(); prev.Dispose(); } catch { }
            }
            autoSaveTimers[session.SessionId] = cts;
        }

        var capturedSession = session;
        var capturedEpoch = WorkspaceEpoch;
        var capturedUiEpoch = uiDispatcher.CurrentEpoch;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (cts.IsCancellationRequested || !WindowScope.IsActive || IsTeardownStarted || WorkspaceEpoch != capturedEpoch)
                return;

            PostForEpoch(
                capturedUiEpoch,
                () =>
                {
                    if (cts.IsCancellationRequested || !WindowScope.IsActive || IsTeardownStarted ||
                        WorkspaceEpoch != capturedEpoch || capturedSession.IsDisposed || !capturedSession.Document.Dirty)
                    {
                        return;
                    }

                    var currentMode = configuration?.Snapshot.Get<string>(
                        "files.autoSave",
                        capturedSession.CanonicalUri,
                        capturedSession.Buffer.LanguageId,
                        fallback: "off") ?? "off";
                    if (!string.Equals(currentMode, "afterDelay", StringComparison.OrdinalIgnoreCase))
                        return;

                    var matchingTabs = tabs.Peek().Where(t => ReferenceEquals(t.Session, capturedSession)).ToArray();
                    if (matchingTabs.Length > 0)
                        SaveTabsCore([matchingTabs[0]]);
                    else
                        _ = SaveDocumentFromExtensionCoreAsync(capturedSession.CanonicalUri, WindowScope.LifetimeToken);
                },
                DiagnosticCategories.Workspace,
                "files.auto_save.after_delay");
        }, CancellationToken.None);
    }

    internal void CancelAutoSaveForSession(long sessionId)
    {
        CancellationTokenSource? existing = null;
        lock (autoSaveGate)
        {
            if (autoSaveTimers.TryGetValue(sessionId, out existing))
                autoSaveTimers.Remove(sessionId);
        }

        if (existing is not null)
        {
            try { existing.Cancel(); } catch { }
            try { existing.Dispose(); } catch { }
        }
    }

    internal void CancelAllAutoSaveTimers()
    {
        CancellationTokenSource[] all;
        lock (autoSaveGate)
        {
            if (autoSaveTimers.Count == 0)
                return;
            all = [.. autoSaveTimers.Values];
            autoSaveTimers.Clear();
        }

        for (int i = 0; i < all.Length; i++)
        {
            try { all[i].Cancel(); } catch { }
            try { all[i].Dispose(); } catch { }
        }
    }

    internal void TriggerAutoSaveForFocusChangeOnUi(EditorTab? losingTab)
    {
        if (losingTab is null || losingTab.Session.IsDisposed || !losingTab.Document.Dirty ||
            !WindowScope.IsActive || IsTeardownStarted)
        {
            return;
        }

        var mode = configuration?.Snapshot.Get<string>(
            "files.autoSave",
            losingTab.Session.CanonicalUri,
            losingTab.Language,
            fallback: "off") ?? "off";
        if (string.Equals(mode, "onFocusChange", StringComparison.OrdinalIgnoreCase))
        {
            SaveTabsCore([losingTab]);
        }
    }

    /// <summary>
    /// Notifies the workbench that the host window lost focus, triggering <c>files.autoSave</c>
    /// (<c>onWindowChange</c> / <c>onFocusChange</c>) for dirty open editors.
    /// </summary>
    public void NotifyWindowFocusLostOnUi()
    {
        if (!WindowScope.IsActive || IsTeardownStarted)
            return;

        var dirtyTabs = GetDirtyOpenTabsCore();
        if (dirtyTabs.Length == 0)
            return;

        var snapshot = configuration?.Snapshot;
        if (snapshot is null)
            return;

        var toSave = new List<EditorTab>(dirtyTabs.Length);
        for (int i = 0; i < dirtyTabs.Length; i++)
        {
            var tab = dirtyTabs[i];
            var mode = snapshot.Get<string>("files.autoSave", tab.Session.CanonicalUri, tab.Language, fallback: "off") ?? "off";
            if (string.Equals(mode, "onWindowChange", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(mode, "onFocusChange", StringComparison.OrdinalIgnoreCase))
            {
                toSave.Add(tab);
            }
        }

        if (toSave.Count > 0)
            SaveTabsCore([.. toSave]);
    }
}

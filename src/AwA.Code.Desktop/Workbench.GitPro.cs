using System.Buffers;
using System.Globalization;
using System.Text;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Code.Core;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Git;
using AwA.Code.Core.LanguageServices;
using AwA.Code.Core.Workspace;
using AwAUI;
using AwAUI.UI;
using EditorTextRange = AwA.Arc.Editor.TextRange;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// Status-bar inline Git Blame annotation for the active editor line.
/// Renders hidden placeholder when blame is unavailable, outside a Git repo, or <c>git.enabled == false</c>.
/// </summary>
internal sealed class StatusBarGitBlameLabel(Workbench owner) : Component
{
    private Workbench owner = owner;

    protected override bool CanAdoptProps(Component other) =>
        other is StatusBarGitBlameLabel l && ReferenceEquals(owner, l.owner);

    protected override void AdoptProps(Component other) =>
        owner = ((StatusBarGitBlameLabel)other).owner;

    protected override Node Build()
    {
        _ = owner.AppearanceRevisionState.Value;
        _ = owner.SettingsUiRevisionState.Value;
        var status = owner.GitStatusState.Value;
        var blame = owner.ActiveGitBlameLineState.Value;

        if (!owner.CurrentGitEnabled || !status.IsGitAvailable || !status.IsRepository || blame is null)
        {
            var hidden = new Div { Class = "wb-hidden" };
            hidden.Attributes["data-slot"] = "status-git-blame-empty";
            return hidden;
        }

        var text = owner.FormatStatusBarBlameText(blame);
        var tooltip = blame.IsUncommitted
            ? owner.L("git.blame.uncommittedLine", blame.LineNumber)
            : $"{blame.Author} ({blame.ShortHash}) · {blame.AuthorTime.ToLocalTime():yyyy-MM-dd HH:mm}\n{blame.Summary}";

        var capturedBlame = blame;
        var button = Workbench.ActionButton(
            tooltip,
            "wb-changes wb-status-git-blame",
            () => owner.HandleStatusBarGitBlameClickOnUi(capturedBlame),
            Workbench.Glyph(ArcIcons.Clock, 12),
            new Text(text) { Class = "wb-truncate" });
        button.Style = "height:100%;max-width:340px;padding:0 6px;gap:5px;font-size:11px;opacity:0.88;";
        button.Attributes["data-slot"] = "status-git-blame";
        button.Attributes["data-line"] = blame.LineNumber.ToString(CultureInfo.InvariantCulture);
        button.Attributes["data-commit-hash"] = blame.ShortHash;
        button.Attributes["data-uncommitted"] = blame.IsUncommitted ? "true" : "false";
        return button;
    }
}

/// <summary>
/// Track P15E-GIT-PRO-DESKTOP-AND-GUTTER: Wires Pro Git Core operations (Branches, Stash, Fetch/Pull/Push,
/// Amend/Undo Last Commit, Commit File Diffs, Line-Level Editor Git Gutter + Minimap Change Bars,
/// Live Status Bar Git Blame, and Merge Conflict CodeLens + One-Click Resolution) into <see cref="Workbench"/>.
/// 100% reflection-free / AOT-safe.
/// </summary>
public sealed partial class Workbench
{
    private const int MaxGitBlameCacheEntries = 16;
    private const int MaxBlameSummaryChars = 36;
    private const int ConflictScanDebounceMs = 120;

    private static readonly SearchValues<char> ConflictMarkerTriggerChars = SearchValues.Create("<=>");

    internal const string ConflictAcceptCurrentCommandId = "awacode.git.conflict.acceptCurrent";
    internal const string ConflictAcceptIncomingCommandId = "awacode.git.conflict.acceptIncoming";
    internal const string ConflictAcceptBothCommandId = "awacode.git.conflict.acceptBoth";

    private readonly record struct GitBlameCacheKey(string RealPathKey, string HeadOid);

    private sealed record GitBlameCacheEntry(GitBlameCacheKey Key, IReadOnlyList<GitBlameLine> Lines);

    private sealed class SessionConflictAttachment : IDisposable
    {
        private readonly Workbench owner;
        private readonly EditorSession session;
        private readonly Action<EditorSession, EditorDocumentContentChangedEvent> contentChangedHandler;
        private readonly IDisposable? registration;
        private CancellationTokenSource? debounceCts;
        private long debounceSequence;
        private int cachedVersion = -1;
        private bool hasActiveConflicts;
        private IReadOnlyList<GitMergeConflictBlock> cachedBlocks = Array.Empty<GitMergeConflictBlock>();
        private bool disposed;

        public HashSet<EditorPane> AttachedPanes { get; } = new(ReferenceEqualityComparer.Instance);
        public MergeConflictCodeLensProvider Provider { get; }
        public Workbench Owner => owner;

        public SessionConflictAttachment(Workbench owner, EditorSession session)
        {
            this.owner = owner;
            this.session = session;
            Provider = new MergeConflictCodeLensProvider(this);
            contentChangedHandler = OnSessionContentChanged;
            session.ContentChanged += contentChangedHandler;

            if (!session.IsDisposed && !session.Buffer.IsDisposed)
                registration = session.Buffer.RegisterCodeLensProvider(Provider, languageId: null);
        }

        public IReadOnlyList<GitMergeConflictBlock> GetConflicts()
        {
            if (disposed || session.IsDisposed || session.Buffer.IsDisposed)
                return Array.Empty<GitMergeConflictBlock>();

            int version = session.Buffer.Version;
            if (version == cachedVersion)
                return cachedBlocks;

            cachedBlocks = ScanConflictsLineByLine(session.Buffer);
            hasActiveConflicts = cachedBlocks.Count > 0;
            cachedVersion = version;
            return cachedBlocks;
        }

        public void InvalidateAndNotify()
        {
            CancelPendingDebounce();
            cachedVersion = -1;
            Provider.NotifyChanged();
        }

        private void OnSessionContentChanged(EditorSession _, EditorDocumentContentChangedEvent e)
        {
            if (disposed || session.IsDisposed || session.Buffer.IsDisposed)
                return;

            // Zero-LOH hot-path fast-skip: when no active conflicts exist, skip scanning unless
            // the edited text or touched line(s) contain a conflict marker trigger character ('<', '=', '>').
            if (!hasActiveConflicts && !e.IsFlush && !EditMayIntroduceConflictMarker(session.Buffer, e))
            {
                cachedVersion = session.Buffer.Version;
                return;
            }

            cachedVersion = -1;
            ScheduleDebouncedConflictScan();
        }

        private static bool EditMayIntroduceConflictMarker(EditorDocument buffer, EditorDocumentContentChangedEvent e)
        {
            var changes = e.Changes;
            if (changes is null || changes.Count == 0)
                return true;

            int lineCount = buffer.LineCount;
            for (int i = 0; i < changes.Count; i++)
            {
                var change = changes[i];
                var insertedSpan = change.Text.AsSpan();
                if (insertedSpan.ContainsAny(ConflictMarkerTriggerChars))
                    return true;

                int startLine = Math.Clamp(change.Range.StartLineNumber, 1, Math.Max(1, lineCount));
                int extraLines = CountLineBreaks(insertedSpan);
                int endLine = Math.Clamp(startLine + extraLines, startLine, Math.Max(1, lineCount));
                for (int line = startLine; line <= endLine; line++)
                {
                    if (buffer.GetLineContent(line).AsSpan().ContainsAny(ConflictMarkerTriggerChars))
                        return true;
                }
            }

            return false;
        }

        private static int CountLineBreaks(ReadOnlySpan<char> span)
        {
            int count = 0;
            for (int i = 0; i < span.Length; i++)
            {
                if (span[i] == '\n')
                    count++;
                else if (span[i] == '\r' && (i + 1 >= span.Length || span[i + 1] != '\n'))
                    count++;
            }
            return count;
        }

        private void ScheduleDebouncedConflictScan()
        {
            CancelPendingDebounce();

            if (!owner.UiDispatcher.IsAlive)
            {
                RunConflictScanAndNotifyOnUi();
                return;
            }

            var cts = new CancellationTokenSource();
            debounceCts = cts;
            long seq = Interlocked.Increment(ref debounceSequence);
            var token = cts.Token;

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(ConflictScanDebounceMs, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                if (disposed || token.IsCancellationRequested || Volatile.Read(ref debounceSequence) != seq)
                    return;

                owner.RunSourceControlUiMutation(() =>
                {
                    if (disposed || token.IsCancellationRequested || Volatile.Read(ref debounceSequence) != seq)
                        return;

                    RunConflictScanAndNotifyOnUi();
                });
            }, CancellationToken.None);
        }

        private void RunConflictScanAndNotifyOnUi()
        {
            if (disposed || session.IsDisposed || session.Buffer.IsDisposed)
                return;

            bool hadConflicts = hasActiveConflicts;
            cachedVersion = -1;
            var currentBlocks = GetConflicts();
            bool nowHasConflicts = currentBlocks.Count > 0;
            if (hadConflicts || nowHasConflicts)
            {
                Provider.NotifyChanged();
                owner.BumpGitProConflictsRevisionOnUi();
            }
        }

        private void CancelPendingDebounce()
        {
            Interlocked.Increment(ref debounceSequence);
            var previous = Interlocked.Exchange(ref debounceCts, null);
            if (previous is not null)
            {
                try { previous.Cancel(); }
                catch { }
                try { previous.Dispose(); }
                catch { }
            }
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            CancelPendingDebounce();
            try { session.ContentChanged -= contentChangedHandler; }
            catch { }
            try { registration?.Dispose(); }
            catch { }
            AttachedPanes.Clear();
        }
    }

    private sealed class MergeConflictCodeLensProvider(SessionConflictAttachment attachment) : ICodeEditorCodeLensProvider
    {
        public event Action? Changed;

        public void NotifyChanged() => Changed?.Invoke();

        public ValueTask<IReadOnlyList<CodeEditorCodeLens>?> ProvideCodeLensesAsync(
            EditorDocument document,
            CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested || document.IsDisposed)
                return ValueTask.FromResult<IReadOnlyList<CodeEditorCodeLens>?>(null);

            var blocks = attachment.GetConflicts();
            if (blocks.Count == 0)
                return ValueTask.FromResult<IReadOnlyList<CodeEditorCodeLens>?>(Array.Empty<CodeEditorCodeLens>());

            var uriText = document.Resource.AbsoluteUri;
            var lenses = new List<CodeEditorCodeLens>(blocks.Count * 3);
            for (int i = 0; i < blocks.Count; i++)
            {
                var block = blocks[i];
                int line = Math.Clamp(block.StartLine, 1, Math.Max(1, document.LineCount));
                var range = new EditorTextRange(line, 1, line, 1);

                lenses.Add(new CodeEditorCodeLens(
                    Range: range,
                    Command: new CodeEditorCommand(
                        Id: ConflictAcceptCurrentCommandId,
                        Title: attachment.Owner.L("git.conflict.acceptCurrent"),
                        Arguments: [uriText, block.Index]),
                    Id: $"git-conflict-cur:{block.Index}:{line}"));

                lenses.Add(new CodeEditorCodeLens(
                    Range: range,
                    Command: new CodeEditorCommand(
                        Id: ConflictAcceptIncomingCommandId,
                        Title: attachment.Owner.L("git.conflict.acceptIncoming"),
                        Arguments: [uriText, block.Index]),
                    Id: $"git-conflict-inc:{block.Index}:{line}"));

                lenses.Add(new CodeEditorCodeLens(
                    Range: range,
                    Command: new CodeEditorCommand(
                        Id: ConflictAcceptBothCommandId,
                        Title: attachment.Owner.L("git.conflict.acceptBoth"),
                        Arguments: [uriText, block.Index]),
                    Id: $"git-conflict-both:{block.Index}:{line}"));
            }

            return ValueTask.FromResult<IReadOnlyList<CodeEditorCodeLens>?>(lenses);
        }
    }

    private sealed class SessionInlineBlameAttachment : IDisposable
    {
        private readonly IDisposable? registration;
        private bool disposed;

        public HashSet<EditorPane> AttachedPanes { get; } = new(ReferenceEqualityComparer.Instance);
        public GitInlineBlameInlayHintsProvider Provider { get; }

        public SessionInlineBlameAttachment(Workbench owner, EditorSession session)
        {
            Provider = new GitInlineBlameInlayHintsProvider(owner, session);
            if (!session.IsDisposed && !session.Buffer.IsDisposed)
                registration = session.Buffer.RegisterInlayHintsProvider(Provider);
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            try { registration?.Dispose(); }
            catch { }
            AttachedPanes.Clear();
        }
    }

    private sealed class GitInlineBlameInlayHintsProvider(Workbench owner, EditorSession session) : ICodeEditorInlayHintsProvider
    {
        public event Action? Changed;

        public void NotifyChanged() => Changed?.Invoke();

        public ValueTask<IReadOnlyList<CodeEditorInlayHint>?> ProvideInlayHintsAsync(
            EditorDocument document,
            EditorTextRange range,
            CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested || document.IsDisposed || session.IsDisposed)
                return ValueTask.FromResult<IReadOnlyList<CodeEditorInlayHint>?>(Array.Empty<CodeEditorInlayHint>());

            var hints = owner.ComputeInlineBlameHintsForDocument(session, document, range);
            return ValueTask.FromResult<IReadOnlyList<CodeEditorInlayHint>?>(hints);
        }
    }

    private readonly State<GitBlameLine?> activeGitBlameLine = new((GitBlameLine?)null);
    private readonly State<int> gitProConflictsRevision = new(0);

    private readonly Lock gitProSync = new();
    private readonly List<GitBlameCacheEntry> gitBlameCache = [];
    private readonly Dictionary<string, long> gitGutterSeqByEditorId = new(StringComparer.Ordinal);
    private readonly Dictionary<long, SessionConflictAttachment> conflictAttachments = new();
    private readonly Dictionary<long, SessionInlineBlameAttachment> inlineBlameAttachments = new();
    private readonly Dictionary<long, (string RawPath, string NormalizedKey)> gitBlamePathKeyBySessionId = new();
    private (long SessionId, int LineNumber) lastRenderedBlameTarget = (-1, -1);
    private long gitBlameRequestSequence;
    private bool? gitInlineBlameOverride;
    private bool gitMergeInProgressCached;

    internal State<GitBlameLine?> ActiveGitBlameLineState => activeGitBlameLine;
    internal State<int> GitProConflictsRevisionState => gitProConflictsRevision;

    public GitBlameLine? ActiveGitBlameLine => activeGitBlameLine.Peek();

    internal bool CurrentGitInlineBlameEnabled =>
        gitInlineBlameOverride ?? ConfigurationSnapshot.Get<bool>("git.inlineBlame.enabled", fallback: true);

    public bool IsGitInlineBlameEnabled => CurrentGitInlineBlameEnabled;

    internal bool IsGitMergeInProgressOnUi => gitMergeInProgressCached;

    public bool IsGitMergeInProgress => gitMergeInProgressCached;

    internal Node BuildStatusBarGitBlameOnUi() => new StatusBarGitBlameLabel(this);

    // -------------------------------------------------------------------------
    // Lifecycle & EditorPane Integration Hooks
    // -------------------------------------------------------------------------

    internal void OnEditorPaneReadyForGitProOnUi(EditorTab tab, EditorPane pane, CodeEditor editor)
    {
        if (Volatile.Read(ref sourceControlDetached) != 0 || tab.Session.IsDisposed)
            return;

        AttachConflictCodeLensOnUi(tab.Session, pane);
        AttachInlineBlameOnUi(tab.Session, pane);
        RefreshEditorGitGutterTrackedOnUi(tab);

        if (ReferenceEquals(current.Peek(), tab) || current.Peek() is null)
        {
            int lineNumber = GetPrimaryCursorLineNumber(tab);
            RefreshEditorGitBlameTrackedOnUi(tab, lineNumber, invalidateCache: false);
        }
    }

    internal void OnEditorPaneFocusForGitProOnUi(EditorTab tab, bool focused)
    {
        if (!focused || Volatile.Read(ref sourceControlDetached) != 0 || tab.Session.IsDisposed)
            return;

        RefreshEditorGitGutterTrackedOnUi(tab);
        int lineNumber = GetPrimaryCursorLineNumber(tab);
        RefreshEditorGitBlameTrackedOnUi(tab, lineNumber, invalidateCache: false);
    }

    internal void OnEditorPaneUnmountForGitProOnUi(EditorTab tab, EditorPane pane)
    {
        if (conflictAttachments.TryGetValue(tab.Session.SessionId, out var attachment))
        {
            attachment.AttachedPanes.Remove(pane);
            if (attachment.AttachedPanes.Count == 0)
            {
                conflictAttachments.Remove(tab.Session.SessionId);
                attachment.Dispose();
                lock (gitProSync)
                    gitBlamePathKeyBySessionId.Remove(tab.Session.SessionId);
            }
        }

        if (inlineBlameAttachments.TryGetValue(tab.Session.SessionId, out var blameAttachment))
        {
            blameAttachment.AttachedPanes.Remove(pane);
            if (blameAttachment.AttachedPanes.Count == 0)
            {
                inlineBlameAttachments.Remove(tab.Session.SessionId);
                blameAttachment.Dispose();
            }
        }

        if (lastRenderedBlameTarget.SessionId == tab.Session.SessionId)
            lastRenderedBlameTarget = (-1, -1);

        lock (gitProSync)
            gitGutterSeqByEditorId.Remove(tab.EditorId);
    }

    internal void OnEditorCursorLineChangedForGitBlameOnUi(EditorTab tab, int lineNumber)
    {
        if (Volatile.Read(ref sourceControlDetached) != 0 || tab.Session.IsDisposed)
            return;

        if (!CurrentGitEnabled)
        {
            lastRenderedBlameTarget = (-1, -1);
            if (activeGitBlameLine.Peek() is not null)
                activeGitBlameLine.Value = null;
            NotifyInlineBlameChangedOnUi();
            return;
        }

        var active = current.Peek();
        if (active is not null && !ReferenceEquals(active, tab))
            return;

        int targetLine = Math.Max(1, lineNumber);
        long sessionId = tab.Session.SessionId;
        if (lastRenderedBlameTarget.SessionId == sessionId &&
            lastRenderedBlameTarget.LineNumber == targetLine)
        {
            return;
        }

        // Fast path: serve immediately from the bounded blame cache with ZERO filesystem syscalls.
        if (TryLookupCachedBlameLineNoSyscall(tab.Session, targetLine, out var cachedLine))
        {
            lastRenderedBlameTarget = (sessionId, targetLine);
            if (activeGitBlameLine.Peek() != cachedLine)
                activeGitBlameLine.Value = cachedLine;
            NotifyInlineBlameChangedOnUi();
            return;
        }

        lastRenderedBlameTarget = (sessionId, targetLine);
        NotifyInlineBlameChangedOnUi();
        RefreshEditorGitBlameTrackedOnUi(tab, targetLine, invalidateCache: false);
    }

    internal void HandleEditorGitGutterChangeClickOnUi(EditorTab tab, CodeEditorGitChangeClickEventArgs e)
    {
        if (Volatile.Read(ref sourceControlDetached) != 0 || !CurrentGitEnabled || tab.Session.IsDisposed)
            return;

        OpenGitGutterPeekOnUi(tab, e?.LineNumber);
    }

    internal void HandleStatusBarGitBlameClickOnUi(GitBlameLine blame)
    {
        if (blame.IsUncommitted || string.IsNullOrWhiteSpace(blame.CommitHash))
            return;

        var activeTab = current.Peek();
        if (activeTab is null || activeTab.Session.IsDisposed || string.IsNullOrWhiteSpace(activeTab.Document.Path))
            return;

        TrackSourceControlUiOperation("scm.blame_commit_diff", async ct =>
        {
            var service = GetGitService();
            var repoRoot = await ResolveRepositoryRootForPathAsync(service, activeTab.Document.Path, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(repoRoot))
                return;
            if (!TryResolveRepoRelativePath(repoRoot, activeTab.Document.Path, out var relPath, out _, out _))
                return;
            await OpenGitCommitFileDiffAsync(blame.CommitHash, relPath, blame.Summary, ct).ConfigureAwait(false);
        });
    }

    internal void NotifyGitStatusUpdatedForGitProOnUi(GitRepositorySnapshot snapshot)
    {
        if (Volatile.Read(ref sourceControlDetached) != 0)
            return;

        gitMergeInProgressCached = CurrentGitEnabled &&
            snapshot.IsGitAvailable &&
            snapshot.IsRepository &&
            !string.IsNullOrWhiteSpace(snapshot.RepositoryRoot) &&
            GetGitService().IsMergeInProgress(snapshot.RepositoryRoot);

        if (!CurrentGitEnabled || !snapshot.IsGitAvailable || !snapshot.IsRepository)
        {
            ClearAllEditorsGitGutterAndBlameOnUi();
            return;
        }

        ClearGitBlameCache();
        lastRenderedBlameTarget = (-1, -1);
        RefreshAllOpenEditorsGitGutterAndBlameOnUi(invalidateBlameCache: false);
    }

    internal void NotifyGitProDocumentSavedOnUi()
    {
        if (Volatile.Read(ref sourceControlDetached) != 0)
            return;

        if (!CurrentGitEnabled)
        {
            ClearAllEditorsGitGutterAndBlameOnUi();
            return;
        }

        lastRenderedBlameTarget = (-1, -1);
        RefreshActiveEditorGitGutterAndBlameOnUi(invalidateBlameCache: true);
    }

    internal void OnGitProWorkspaceChangedOnUi()
    {
        gitMergeInProgressCached = false;
        ClearGitBlameCache();
        lastRenderedBlameTarget = (-1, -1);
        lock (gitProSync)
            gitBlamePathKeyBySessionId.Clear();
        Interlocked.Increment(ref gitBlameRequestSequence);
        ClearAllEditorsGitGutterAndBlameOnUi();
    }

    internal void DetachGitProOnTeardown()
    {
        gitMergeInProgressCached = false;
        ClearGitBlameCache();
        lastRenderedBlameTarget = (-1, -1);
        Interlocked.Increment(ref gitBlameRequestSequence);
        lock (gitProSync)
        {
            gitGutterSeqByEditorId.Clear();
            gitBlamePathKeyBySessionId.Clear();
        }

        foreach (var attachment in conflictAttachments.Values)
            attachment.Dispose();
        conflictAttachments.Clear();

        foreach (var blameAttachment in inlineBlameAttachments.Values)
            blameAttachment.Dispose();
        inlineBlameAttachments.Clear();
    }

    internal void ClearAllEditorsGitGutterAndBlameOnUi() => RunSourceControlUiMutation(() =>
    {
        ClearGitBlameCache();
        lastRenderedBlameTarget = (-1, -1);
        Interlocked.Increment(ref gitBlameRequestSequence);
        if (activeGitBlameLine.Peek() is not null)
            activeGitBlameLine.Value = null;
        NotifyInlineBlameChangedOnUi();

        var openTabs = tabs.Peek();
        for (int i = 0; i < openTabs.Length; i++)
        {
            var tab = openTabs[i];
            if (!tab.Session.IsDisposed)
                tab.View?.ClearGitLineChanges();
        }
    });

    internal void RefreshActiveEditorGitGutterAndBlameOnUi(bool invalidateBlameCache = false)
    {
        var activeTab = current.Peek();
        if (activeTab is null || activeTab.Session.IsDisposed)
        {
            if (activeGitBlameLine.Peek() is not null)
                activeGitBlameLine.Value = null;
            return;
        }

        if (!CurrentGitEnabled)
        {
            ClearAllEditorsGitGutterAndBlameOnUi();
            return;
        }

        RefreshEditorGitGutterTrackedOnUi(activeTab);
        int lineNumber = GetPrimaryCursorLineNumber(activeTab);
        RefreshEditorGitBlameTrackedOnUi(activeTab, lineNumber, invalidateBlameCache);
    }

    internal void RefreshAllOpenEditorsGitGutterAndBlameOnUi(bool invalidateBlameCache = false)
    {
        if (!CurrentGitEnabled)
        {
            ClearAllEditorsGitGutterAndBlameOnUi();
            return;
        }

        var openTabs = tabs.Peek();
        for (int i = 0; i < openTabs.Length; i++)
        {
            var tab = openTabs[i];
            if (!tab.Session.IsDisposed && tab.View is not null)
                RefreshEditorGitGutterTrackedOnUi(tab);
        }

        var activeTab = current.Peek();
        if (activeTab is not null && !activeTab.Session.IsDisposed)
        {
            int lineNumber = GetPrimaryCursorLineNumber(activeTab);
            RefreshEditorGitBlameTrackedOnUi(activeTab, lineNumber, invalidateBlameCache);
        }
        else if (activeGitBlameLine.Peek() is not null)
        {
            activeGitBlameLine.Value = null;
        }
    }

    // -------------------------------------------------------------------------
    // Editor Git Gutter & Blame Async Implementations
    // -------------------------------------------------------------------------

    internal async Task RefreshEditorGitGutterAsync(EditorTab tab, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(tab);
        ct.ThrowIfCancellationRequested();

        if (Volatile.Read(ref sourceControlDetached) != 0 || !WindowScope.IsActive || tab.Session.IsDisposed)
            return;

        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;
        var filePath = tab.Document.Path;
        long seq;
        lock (gitProSync)
        {
            gitGutterSeqByEditorId.TryGetValue(tab.EditorId, out seq);
            seq++;
            gitGutterSeqByEditorId[tab.EditorId] = seq;
        }

        var service = GetGitService();
        if (!CurrentGitEnabled || !service.IsGitAvailable || string.IsNullOrWhiteSpace(filePath))
        {
            await InvokeOnUiSoftAsync(() =>
            {
                if (!IsGutterRequestCurrent(tab, seq, capturedWorkspaceId, capturedEpoch))
                    return;
                tab.View?.ClearGitLineChanges();
            }, ct).ConfigureAwait(false);
            return;
        }

        using var linked = CreateLinkedSourceControlTokenSource(ct);
        var token = linked.Token;

        IReadOnlyList<CodeEditorGitLineChange>? mapped = null;
        try
        {
            var repoRoot = await ResolveRepositoryRootForPathAsync(service, filePath, token).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(repoRoot) &&
                TryResolveRepoRelativePath(repoRoot, filePath, out var relPath, out _, out _))
            {
                var lineChanges = await service.GetWorkingTreeLineChangesAsync(repoRoot, relPath, token)
                    .ConfigureAwait(false);
                if (lineChanges.Count > 0)
                {
                    var converted = new CodeEditorGitLineChange[lineChanges.Count];
                    for (int i = 0; i < lineChanges.Count; i++)
                    {
                        var c = lineChanges[i];
                        converted[i] = new CodeEditorGitLineChange(
                            StartLineNumber: c.StartLine,
                            EndLineNumber: c.EndLine,
                            Kind: MapGitLineChangeKind(c.Kind));
                    }
                    mapped = converted;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(GitRepositoryService.DiagnosticCategory, "scm.gutter_failed", ex, WindowId.Value, capturedEpoch);
            return;
        }

        await InvokeOnUiSoftAsync(() =>
        {
            if (!IsGutterRequestCurrent(tab, seq, capturedWorkspaceId, capturedEpoch))
                return;

            if (!CurrentGitEnabled || mapped is null || mapped.Count == 0)
                tab.View?.ClearGitLineChanges();
            else
                tab.View?.SetGitLineChanges(mapped);
        }, ct).ConfigureAwait(false);
    }

    internal async Task<GitBlameLine?> RefreshEditorGitBlameAsync(
        EditorTab tab,
        int? lineNumber = null,
        bool invalidateCache = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(tab);
        ct.ThrowIfCancellationRequested();

        if (Volatile.Read(ref sourceControlDetached) != 0 || !WindowScope.IsActive || tab.Session.IsDisposed)
            return null;

        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;
        var reqSeq = Interlocked.Increment(ref gitBlameRequestSequence);
        var filePath = tab.Document.Path;
        int targetLine = Math.Max(1, lineNumber ?? GetPrimaryCursorLineNumber(tab));

        var service = GetGitService();
        if (!CurrentGitEnabled || !service.IsGitAvailable || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            await ApplyBlameLineOnUiAsync(null, tab, targetLine, reqSeq, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return null;
        }

        var pathKey = GetOrCacheSessionBlamePathKey(tab.Session, filePath);
        if (invalidateCache)
            EvictBlameCacheForPath(pathKey);

        using var linked = CreateLinkedSourceControlTokenSource(ct);
        var token = linked.Token;

        GitBlameLine? resolvedLine = null;
        try
        {
            var headOid = gitStatus.Peek().HeadOid ?? string.Empty;
            var cacheKey = new GitBlameCacheKey(pathKey, headOid);

            if (TryGetCachedBlameLines(cacheKey, out var cachedBlameLines))
            {
                resolvedLine = FindBlameLineForNumber(cachedBlameLines, targetLine);
            }
            else
            {
                var repoRoot = await ResolveRepositoryRootForPathAsync(service, filePath, token).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(repoRoot) &&
                    TryResolveRepoRelativePath(repoRoot, filePath, out var relPath, out _, out _))
                {
                    var blameLines = await service.GetFileBlameAsync(repoRoot, relPath, token).ConfigureAwait(false);
                    PutCachedBlameLines(cacheKey, blameLines);
                    resolvedLine = FindBlameLineForNumber(blameLines, targetLine);
                }
                else
                {
                    PutCachedBlameLines(cacheKey, Array.Empty<GitBlameLine>());
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return activeGitBlameLine.Peek();
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(GitRepositoryService.DiagnosticCategory, "scm.blame_failed", ex, WindowId.Value, capturedEpoch);
            resolvedLine = null;
        }

        await ApplyBlameLineOnUiAsync(resolvedLine, tab, targetLine, reqSeq, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
        return resolvedLine;
    }

    private void RefreshEditorGitGutterTrackedOnUi(EditorTab tab)
    {
        if (Volatile.Read(ref sourceControlDetached) != 0 || !WindowScope.IsActive || !uiDispatcher.IsAlive)
            return;

        var epoch = WorkspaceEpoch;
        Tasks.Track(
            GitRepositoryService.DiagnosticCategory,
            "scm.gutter_refresh",
            RefreshEditorGitGutterAsync(tab, WindowScope.LifetimeToken),
            epoch);
    }

    private void RefreshEditorGitBlameTrackedOnUi(EditorTab tab, int lineNumber, bool invalidateCache)
    {
        if (Volatile.Read(ref sourceControlDetached) != 0 || !WindowScope.IsActive || !uiDispatcher.IsAlive)
            return;

        var epoch = WorkspaceEpoch;
        Tasks.Track(
            GitRepositoryService.DiagnosticCategory,
            "scm.blame_refresh",
            RefreshEditorGitBlameAsync(tab, lineNumber, invalidateCache, WindowScope.LifetimeToken),
            epoch);
    }

    private bool IsGutterRequestCurrent(EditorTab tab, long seq, WorkspaceId? capturedWorkspaceId, long capturedEpoch)
    {
        if (!IsSourceControlEpochValid(capturedWorkspaceId, capturedEpoch) || tab.Session.IsDisposed)
            return false;

        lock (gitProSync)
        {
            return gitGutterSeqByEditorId.TryGetValue(tab.EditorId, out var latest) && latest == seq;
        }
    }

    private async Task ApplyBlameLineOnUiAsync(
        GitBlameLine? line,
        EditorTab tab,
        int targetLine,
        long reqSeq,
        WorkspaceId? capturedWorkspaceId,
        long capturedEpoch,
        CancellationToken ct)
    {
        await InvokeOnUiSoftAsync(() =>
        {
            if (!IsSourceControlEpochValid(capturedWorkspaceId, capturedEpoch))
                return;
            if (reqSeq < Volatile.Read(ref gitBlameRequestSequence))
                return;

            var active = current.Peek();
            if (active is not null && !ReferenceEquals(active, tab))
                return;

            lastRenderedBlameTarget = (tab.Session.SessionId, targetLine);
            var effective = CurrentGitEnabled ? line : null;
            if (activeGitBlameLine.Peek() != effective)
                activeGitBlameLine.Value = effective;
            NotifyInlineBlameChangedOnUi();
        }, ct).ConfigureAwait(false);
    }

    public void ToggleGitInlineBlameOnUi() => RunSourceControlUiMutation(() =>
    {
        bool next = !CurrentGitInlineBlameEnabled;
        gitInlineBlameOverride = next;
        NotifyInlineBlameChangedOnUi();
        if (uiDispatcher.IsAlive && WindowScope.IsActive)
            TriggerUpdateSettingFromUi("git.inlineBlame.enabled", AotJson.Element(next), SettingsScope.User);
        ShowGitProNotificationOnUi(
            NotificationSeverity.Info,
            next ? L("scm.inlineBlameEnabled") : L("scm.inlineBlameDisabled"));
    });

    internal void OnGitInlineBlameSettingChangedOnUi() => RunSourceControlUiMutation(() =>
    {
        gitInlineBlameOverride = null;
        NotifyInlineBlameChangedOnUi();
    });

    private void AttachInlineBlameOnUi(EditorSession session, EditorPane pane)
    {
        if (session.IsDisposed || session.Buffer.IsDisposed)
            return;

        if (!inlineBlameAttachments.TryGetValue(session.SessionId, out var attachment))
        {
            attachment = new SessionInlineBlameAttachment(this, session);
            inlineBlameAttachments[session.SessionId] = attachment;
        }

        attachment.AttachedPanes.Add(pane);
    }

    private void NotifyInlineBlameChangedOnUi()
    {
        foreach (var attachment in inlineBlameAttachments.Values)
            attachment.Provider.NotifyChanged();
    }

    internal IReadOnlyList<CodeEditorInlayHint> ComputeInlineBlameHintsForDocument(
        EditorSession session,
        EditorDocument document,
        EditorTextRange range)
    {
        if (!CurrentGitEnabled || !CurrentGitInlineBlameEnabled || document.IsDisposed || session.IsDisposed)
            return Array.Empty<CodeEditorInlayHint>();

        var status = gitStatus.Peek();
        if (!status.IsGitAvailable || !status.IsRepository)
            return Array.Empty<CodeEditorInlayHint>();

        var activeTab = current.Peek();
        if (activeTab is not null && activeTab.Session.SessionId != session.SessionId)
            return Array.Empty<CodeEditorInlayHint>();

        if (lastRenderedBlameTarget.SessionId != session.SessionId)
            return Array.Empty<CodeEditorInlayHint>();

        var blame = activeGitBlameLine.Peek();
        if (blame is null)
            return Array.Empty<CodeEditorInlayHint>();

        int line = lastRenderedBlameTarget.LineNumber;
        if (line < 1 || line > document.LineCount)
            return Array.Empty<CodeEditorInlayHint>();
        if (line < range.StartLineNumber || line > range.EndLineNumber)
            return Array.Empty<CodeEditorInlayHint>();

        int endColumn = document.GetLineContent(line).Length + 1;
        var label = FormatStatusBarBlameText(blame);
        var tooltip = blame.IsUncommitted
            ? L("git.blame.uncommittedLine", blame.LineNumber)
            : $"{blame.Author} ({blame.ShortHash}) · {blame.AuthorTime.ToLocalTime():yyyy-MM-dd HH:mm}\n{blame.Summary}";

        return
        [
            new CodeEditorInlayHint(
                Position: new TextPosition(line, endColumn),
                Label: label,
                Kind: CodeEditorInlayHintKind.Other,
                PaddingLeft: true,
                PaddingRight: false,
                Tooltip: tooltip),
        ];
    }

    private string GetOrCacheSessionBlamePathKey(EditorSession session, string filePath)
    {
        lock (gitProSync)
        {
            if (gitBlamePathKeyBySessionId.TryGetValue(session.SessionId, out var existing) &&
                string.Equals(existing.RawPath, filePath, StringComparison.Ordinal))
            {
                return existing.NormalizedKey;
            }
        }

        var normalized = NormalizeRealPathKey(filePath);
        lock (gitProSync)
            gitBlamePathKeyBySessionId[session.SessionId] = (filePath, normalized);
        return normalized;
    }

    private bool TryLookupCachedBlameLineNoSyscall(EditorSession session, int lineNumber, out GitBlameLine? blameLine)
    {
        blameLine = null;
        var rawPath = session.Document.Path;
        if (string.IsNullOrWhiteSpace(rawPath))
            return false;

        string? pathKey = null;
        lock (gitProSync)
        {
            if (gitBlamePathKeyBySessionId.TryGetValue(session.SessionId, out var cached) &&
                string.Equals(cached.RawPath, rawPath, StringComparison.Ordinal))
            {
                pathKey = cached.NormalizedKey;
            }
        }

        if (pathKey is null)
            return false;

        var key = new GitBlameCacheKey(pathKey, gitStatus.Peek().HeadOid ?? string.Empty);
        if (!TryGetCachedBlameLines(key, out var lines))
            return false;

        blameLine = FindBlameLineForNumber(lines, lineNumber);
        return true;
    }

    private bool TryGetCachedBlameLines(GitBlameCacheKey key, out IReadOnlyList<GitBlameLine> lines)
    {
        lock (gitProSync)
        {
            for (int i = 0; i < gitBlameCache.Count; i++)
            {
                if (gitBlameCache[i].Key == key)
                {
                    var entry = gitBlameCache[i];
                    if (i != gitBlameCache.Count - 1)
                    {
                        gitBlameCache.RemoveAt(i);
                        gitBlameCache.Add(entry);
                    }
                    lines = entry.Lines;
                    return true;
                }
            }
        }

        lines = Array.Empty<GitBlameLine>();
        return false;
    }

    private void PutCachedBlameLines(GitBlameCacheKey key, IReadOnlyList<GitBlameLine> lines)
    {
        lock (gitProSync)
        {
            for (int i = gitBlameCache.Count - 1; i >= 0; i--)
            {
                if (gitBlameCache[i].Key == key ||
                    string.Equals(gitBlameCache[i].Key.RealPathKey, key.RealPathKey, StringComparison.Ordinal))
                {
                    gitBlameCache.RemoveAt(i);
                }
            }

            gitBlameCache.Add(new GitBlameCacheEntry(key, lines));
            while (gitBlameCache.Count > MaxGitBlameCacheEntries)
                gitBlameCache.RemoveAt(0);
        }
    }

    private void EvictBlameCacheForPath(string realPathKey)
    {
        lock (gitProSync)
        {
            for (int i = gitBlameCache.Count - 1; i >= 0; i--)
            {
                if (string.Equals(gitBlameCache[i].Key.RealPathKey, realPathKey, StringComparison.Ordinal))
                    gitBlameCache.RemoveAt(i);
            }
        }
    }

    private void ClearGitBlameCache()
    {
        lock (gitProSync)
            gitBlameCache.Clear();
    }

    private static GitBlameLine? FindBlameLineForNumber(IReadOnlyList<GitBlameLine> lines, int lineNumber)
    {
        if (lines.Count == 0 || lineNumber <= 0)
            return null;

        int lo = 0;
        int hi = lines.Count - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            int midLine = lines[mid].LineNumber;
            if (midLine == lineNumber)
                return lines[mid];
            if (midLine < lineNumber)
                lo = mid + 1;
            else
                hi = mid - 1;
        }

        return null;
    }

    private static int GetPrimaryCursorLineNumber(EditorTab tab) =>
        tab.Selections.Count > 0 ? Math.Max(1, tab.Selections[0].PositionLineNumber) : 1;

    private static CodeEditorGitChangeKind MapGitLineChangeKind(GitLineChangeKind kind) => kind switch
    {
        GitLineChangeKind.Added => CodeEditorGitChangeKind.Added,
        GitLineChangeKind.Deleted => CodeEditorGitChangeKind.Deleted,
        _ => CodeEditorGitChangeKind.Modified,
    };

    internal string FormatStatusBarBlameText(GitBlameLine blame)
    {
        if (blame.IsUncommitted)
            return L("git.blame.youUncommitted");

        var age = FormatRelativeGitAge(blame.AuthorTime);
        var summary = blame.Summary.Trim();
        if (summary.Length > MaxBlameSummaryChars)
            summary = string.Concat(summary.AsSpan(0, MaxBlameSummaryChars - 1), "…");

        return string.IsNullOrEmpty(summary)
            ? $"{blame.Author}, {age}"
            : $"{blame.Author}, {age} · {summary}";
    }

    internal string FormatRelativeGitAge(DateTimeOffset timestamp)
    {
        if (timestamp == default)
            return L("git.time.unknown");

        var delta = DateTimeOffset.UtcNow - timestamp.ToUniversalTime();
        if (delta.TotalMinutes < 1) return L("git.time.justNow");
        if (delta.TotalHours < 1) return L("git.time.minutesAgo", (int)delta.TotalMinutes);
        if (delta.TotalDays < 1) return L("git.time.hoursAgo", (int)delta.TotalHours);
        if (delta.TotalDays < 30) return L("git.time.daysAgo", (int)delta.TotalDays);
        if (delta.TotalDays < 365) return L("git.time.monthsAgo", (int)(delta.TotalDays / 30));
        return timestamp.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    // -------------------------------------------------------------------------
    // Merge Conflict Detection, CodeLens, & One-Click Resolution
    // -------------------------------------------------------------------------

    private void AttachConflictCodeLensOnUi(EditorSession session, EditorPane pane)
    {
        if (session.IsDisposed || session.Buffer.IsDisposed)
            return;

        if (!conflictAttachments.TryGetValue(session.SessionId, out var attachment))
        {
            attachment = new SessionConflictAttachment(this, session);
            conflictAttachments[session.SessionId] = attachment;
        }

        attachment.AttachedPanes.Add(pane);
    }

    private void BumpGitProConflictsRevisionOnUi() => RunSourceControlUiMutation(() =>
    {
        gitProConflictsRevision.Value = gitProConflictsRevision.Peek() + 1;
    });

    internal IReadOnlyList<GitMergeConflictBlock> GetConflictsForTabOnUi(EditorTab tab)
    {
        if (tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
            return Array.Empty<GitMergeConflictBlock>();

        if (conflictAttachments.TryGetValue(tab.Session.SessionId, out var attachment))
            return attachment.GetConflicts();

        return ScanConflictsLineByLine(tab.Session.Buffer);
    }

    /// <summary>
    /// Zero-LOH line-by-line Git merge conflict scanner reading directly via <see cref="EditorDocument.GetLineContent"/>
    /// instead of allocating a full-file <c>GetText()</c> string. Matches <see cref="GitMergeConflictParser"/> semantics.
    /// </summary>
    internal static IReadOnlyList<GitMergeConflictBlock> ScanConflictsLineByLine(EditorDocument buffer)
    {
        if (buffer.IsDisposed)
            return Array.Empty<GitMergeConflictBlock>();

        int lineCount = buffer.LineCount;
        if (lineCount <= 0)
            return Array.Empty<GitMergeConflictBlock>();

        List<GitMergeConflictBlock>? blocks = null;
        int state = 0; // 0 = outside, 1 = in current, 2 = in base, 3 = in incoming
        int startLine = -1;
        int? baseLine = null;
        int separatorLine = -1;
        string currentLabel = string.Empty;

        for (int line = 1; line <= lineCount; line++)
        {
            var content = buffer.GetLineContent(line);
            if (content.Length < 7)
                continue;

            char first = content[0];
            if (first == '<' && IsConflictStartMarker(content, out var parsedCurrentLabel))
            {
                startLine = line;
                baseLine = null;
                separatorLine = -1;
                currentLabel = parsedCurrentLabel;
                state = 1;
                continue;
            }

            if (state == 1)
            {
                if (first == '|' && IsConflictBaseMarker(content))
                {
                    baseLine = line;
                    state = 2;
                    continue;
                }

                if (first == '=' && IsConflictSeparatorMarker(content))
                {
                    separatorLine = line;
                    state = 3;
                    continue;
                }
            }
            else if (state == 2)
            {
                if (first == '=' && IsConflictSeparatorMarker(content))
                {
                    separatorLine = line;
                    state = 3;
                    continue;
                }
            }
            else if (state == 3)
            {
                if (first == '>' && IsConflictEndMarker(content, out var incomingLabel))
                {
                    var eol = buffer.EndOfLine;
                    int currentEndExclusive = baseLine ?? separatorLine;
                    string currentContent = JoinBufferLines(buffer, startLine + 1, currentEndExclusive - 1, eol);
                    string? baseContent = baseLine.HasValue
                        ? JoinBufferLines(buffer, baseLine.Value + 1, separatorLine - 1, eol)
                        : null;
                    string incomingContent = JoinBufferLines(buffer, separatorLine + 1, line - 1, eol);

                    blocks ??= [with(capacity: 4)];
                    blocks.Add(new GitMergeConflictBlock(
                        Index: blocks.Count,
                        StartLine: startLine,
                        SeparatorLine: separatorLine,
                        EndLine: line,
                        BaseSeparatorLine: baseLine,
                        CurrentLabel: currentLabel,
                        IncomingLabel: incomingLabel,
                        CurrentContent: currentContent,
                        IncomingContent: incomingContent,
                        BaseContent: baseContent));

                    state = 0;
                    startLine = -1;
                    baseLine = null;
                    separatorLine = -1;
                    currentLabel = string.Empty;
                }
            }
        }

        return blocks is { Count: > 0 } ? blocks : Array.Empty<GitMergeConflictBlock>();

        static bool IsConflictStartMarker(string content, out string label)
        {
            if (content.StartsWith("<<<<<<<", StringComparison.Ordinal) &&
                (content.Length == 7 || content[7] == ' '))
            {
                label = content.Length > 7 ? content[7..].Trim() : string.Empty;
                return true;
            }
            label = string.Empty;
            return false;
        }

        static bool IsConflictBaseMarker(string content) =>
            content.StartsWith("|||||||", StringComparison.Ordinal) &&
            (content.Length == 7 || content[7] == ' ');

        static bool IsConflictSeparatorMarker(string content)
        {
            if (!content.StartsWith("=======", StringComparison.Ordinal))
                return false;
            for (int i = 7; i < content.Length; i++)
            {
                if (!char.IsWhiteSpace(content[i]))
                    return false;
            }
            return true;
        }

        static bool IsConflictEndMarker(string content, out string label)
        {
            if (content.StartsWith(">>>>>>>", StringComparison.Ordinal) &&
                (content.Length == 7 || content[7] == ' '))
            {
                label = content.Length > 7 ? content[7..].Trim() : string.Empty;
                return true;
            }
            label = string.Empty;
            return false;
        }

        static string JoinBufferLines(EditorDocument doc, int startInclusive, int endInclusive, string eol)
        {
            if (startInclusive > endInclusive)
                return string.Empty;
            if (startInclusive == endInclusive)
                return doc.GetLineContent(startInclusive);

            var sb = new StringBuilder();
            for (int l = startInclusive; l < endInclusive; l++)
            {
                sb.Append(doc.GetLineContent(l));
                sb.Append(eol);
            }
            sb.Append(doc.GetLineContent(endInclusive));
            return sb.ToString();
        }
    }

    internal bool ResolveGitConflictOnUi(EditorTab tab, int conflictIndex, GitConflictResolutionKind resolution)
    {
        ArgumentNullException.ThrowIfNull(tab);
        if (tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed || tab.IsReadOnly)
            return false;

        var buffer = tab.Session.Buffer;
        var originalText = buffer.GetText();
        var blocks = GitMergeConflictParser.ParseConflicts(originalText);
        if (conflictIndex < 0 || conflictIndex >= blocks.Count)
            return false;

        var resolvedText = GitMergeConflictParser.ResolveConflict(originalText, conflictIndex, resolution);
        return ApplyUndoableFullBufferEditOnUi(tab, resolvedText, "git.mergeConflict");
    }

    internal bool ResolveAllGitConflictsOnUi(EditorTab tab, GitConflictResolutionKind resolution)
    {
        ArgumentNullException.ThrowIfNull(tab);
        if (tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed || tab.IsReadOnly)
            return false;

        var buffer = tab.Session.Buffer;
        var originalText = buffer.GetText();
        if (GitMergeConflictParser.ParseConflicts(originalText).Count == 0)
            return false;

        var resolvedText = GitMergeConflictParser.ResolveAllConflicts(originalText, resolution);
        return ApplyUndoableFullBufferEditOnUi(tab, resolvedText, "git.mergeConflictAll");
    }

    internal bool TryExecuteGitConflictCodeLensCommandOnUi(EditorTab tab, CodeEditorCommand command)
    {
        if (command is null || string.IsNullOrWhiteSpace(command.Id))
            return false;

        GitConflictResolutionKind? kind = command.Id switch
        {
            ConflictAcceptCurrentCommandId => GitConflictResolutionKind.AcceptCurrent,
            ConflictAcceptIncomingCommandId => GitConflictResolutionKind.AcceptIncoming,
            ConflictAcceptBothCommandId => GitConflictResolutionKind.AcceptBoth,
            _ => null,
        };
        if (kind is null)
            return false;

        int conflictIndex = 0;
        if (command.Arguments is { Count: >= 2 } args)
        {
            if (args[1] is int idx)
                conflictIndex = idx;
            else if (args[1] is long lIdx)
                conflictIndex = (int)lIdx;
        }

        return ResolveGitConflictOnUi(tab, conflictIndex, kind.Value);
    }

    internal bool ApplyUndoableFullBufferEditOnUi(EditorTab tab, string nextText, string source)
    {
        var buffer = tab.Session.Buffer;
        if (string.Equals(buffer.GetText(), nextText, StringComparison.Ordinal))
            return false;

        int lastLine = Math.Max(1, buffer.LineCount);
        int lastCol = buffer.GetLineContent(lastLine).Length + 1;
        var edit = new EditorDocumentEdit(1, 1, lastLine, lastCol, nextText);
        var batch = new EditorDocumentEditBatch(buffer.Version, [edit])
        {
            UndoStopBefore = true,
            UndoStopAfter = true,
            Source = source,
        };

        var result = buffer.ApplyEdits(batch);
        if (!result.Applied)
            return false;

        if (conflictAttachments.TryGetValue(tab.Session.SessionId, out var attachment))
            attachment.InvalidateAndNotify();

        BumpGitProConflictsRevisionOnUi();
        return true;
    }

    // -------------------------------------------------------------------------
    // Branch Switcher & Stash QuickPick Flows
    // -------------------------------------------------------------------------

    internal void OpenGitBranchQuickPickOnUi()
    {
        if (!CurrentGitEnabled)
        {
            ShowGitProNotificationOnUi(NotificationSeverity.Warning, L("git.disabledNotification"));
            return;
        }

        TrackSourceControlUiOperation("scm.branch_quickpick", OpenGitBranchQuickPickCoreAsync);
    }

    private async Task OpenGitBranchQuickPickCoreAsync(CancellationToken ct)
    {
        var service = GetGitService();
        if (!service.IsGitAvailable)
        {
            ShowGitProNotificationOnUi(NotificationSeverity.Warning, L("git.noGitExecutable"));
            return;
        }

        var repoRoot = await ResolveActiveRepositoryRootAsync(service, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(repoRoot))
        {
            ShowGitProNotificationOnUi(NotificationSeverity.Warning, L("git.notARepository"));
            return;
        }

        var branches = await service.GetBranchesAsync(repoRoot, ct).ConfigureAwait(false);
        bool mergeInProgress = service.IsMergeInProgress(repoRoot);
        var items = new List<ExtensionQuickPickItem>(branches.Count + 6);
        var branchByHandle = new Dictionary<int, GitBranchInfo>();
        const int createBranchHandle = 1;
        const int mergeBranchHandle = 2;
        const int abortMergeHandle = 3;
        int nextHandle = 4;

        items.Add(new ExtensionQuickPickItem(
            Handle: createBranchHandle,
            Label: L("git.branch.createNew"),
            Description: L("git.branch.createNewDesc"),
            AlwaysShow: true));

        items.Add(new ExtensionQuickPickItem(
            Handle: mergeBranchHandle,
            Label: L("git.branch.mergeAction"),
            Description: L("git.branch.mergeActionDesc"),
            AlwaysShow: true));

        if (mergeInProgress)
        {
            items.Add(new ExtensionQuickPickItem(
                Handle: abortMergeHandle,
                Label: L("git.branch.abortMergeAction"),
                Description: L("git.branch.abortMergeActionDesc"),
                AlwaysShow: true));
        }

        var localBranches = new List<GitBranchInfo>();
        var remoteBranches = new List<GitBranchInfo>();
        for (int i = 0; i < branches.Count; i++)
        {
            if (branches[i].IsRemote)
                remoteBranches.Add(branches[i]);
            else
                localBranches.Add(branches[i]);
        }

        if (localBranches.Count > 0)
        {
            items.Add(new ExtensionQuickPickItem(null, L("git.branch.localBranches"), IsSeparator: true));
            for (int i = 0; i < localBranches.Count; i++)
            {
                var branch = localBranches[i];
                int handle = nextHandle++;
                branchByHandle[handle] = branch;

                var label = branch.IsCurrent ? $"✓ {branch.Name}" : branch.Name;
                var desc = FormatBranchQuickPickDescription(branch);
                var detail = FormatBranchQuickPickDetail(branch);
                items.Add(new ExtensionQuickPickItem(
                    Handle: handle,
                    Label: label,
                    Description: desc,
                    Detail: detail,
                    Picked: branch.IsCurrent));
            }
        }

        if (remoteBranches.Count > 0)
        {
            items.Add(new ExtensionQuickPickItem(null, L("git.branch.remoteBranches"), IsSeparator: true));
            for (int i = 0; i < remoteBranches.Count; i++)
            {
                var branch = remoteBranches[i];
                int handle = nextHandle++;
                branchByHandle[handle] = branch;

                items.Add(new ExtensionQuickPickItem(
                    Handle: handle,
                    Label: branch.Name,
                    Description: L("git.branch.remoteTrackingDesc"),
                    Detail: FormatBranchQuickPickDetail(branch)));
            }
        }

        var pick = await ShowQuickPickAsync(
            new ExtensionQuickPickOptions(
                Title: L("git.branch.switchTitle"),
                PlaceHolder: L("git.branch.switchPlaceholder"),
                MatchOnDescription: true,
                MatchOnDetail: true),
            Task.FromResult<IReadOnlyList<ExtensionQuickPickItem>>(items),
            ct).ConfigureAwait(false);

        if (!pick.Accepted || pick.SelectedHandle is not { } selectedHandle)
            return;

        if (selectedHandle == createBranchHandle)
        {
            var input = await ShowInputBoxAsync(
                new QuickInputBoxOptions(
                    Title: L("git.branch.createTitle"),
                    Prompt: L("git.branch.createPrompt"),
                    PlaceHolder: L("git.branch.createPlaceholder")),
                validateInput: (candidate, _) =>
                {
                    if (string.IsNullOrWhiteSpace(candidate))
                        return Task.FromResult<QuickInputValidationMessage?>(new QuickInputValidationMessage(L("git.branch.nameEmpty"), QuickInputValidationSeverity.Warning));
                    if (!IsValidGitBranchName(candidate, out var err))
                        return Task.FromResult<QuickInputValidationMessage?>(new QuickInputValidationMessage(err ?? L("git.branch.nameInvalid"), QuickInputValidationSeverity.Error));
                    return Task.FromResult<QuickInputValidationMessage?>(null);
                },
                cancellation: ct).ConfigureAwait(false);

            if (!input.Accepted || string.IsNullOrWhiteSpace(input.Value))
                return;

            await CreateAndCheckoutGitBranchAsync(input.Value.Trim(), startPoint: null, ct).ConfigureAwait(false);
            return;
        }

        if (selectedHandle == mergeBranchHandle)
        {
            await OpenGitMergeBranchQuickPickCoreAsync(ct).ConfigureAwait(false);
            return;
        }

        if (selectedHandle == abortMergeHandle)
        {
            await AbortGitMergeAsync(ct).ConfigureAwait(false);
            return;
        }

        if (branchByHandle.TryGetValue(selectedHandle, out var chosen))
        {
            if (chosen.IsCurrent)
                return;
            await CheckoutGitBranchAsync(chosen.Name, ct).ConfigureAwait(false);
        }
    }

    internal void OpenGitMergeBranchQuickPickOnUi()
    {
        if (!CurrentGitEnabled)
        {
            ShowGitProNotificationOnUi(NotificationSeverity.Warning, L("git.disabledNotification"));
            return;
        }

        TrackSourceControlUiOperation("scm.merge_quickpick", OpenGitMergeBranchQuickPickCoreAsync);
    }

    internal void TriggerAbortGitMergeOnUi()
    {
        if (!CurrentGitEnabled)
            return;

        TrackSourceControlUiOperation("scm.abort_merge", ct => AbortGitMergeAsync(ct));
    }

    private async Task OpenGitMergeBranchQuickPickCoreAsync(CancellationToken ct)
    {
        var service = GetGitService();
        if (!service.IsGitAvailable)
        {
            ShowGitProNotificationOnUi(NotificationSeverity.Warning, L("git.noGitExecutable"));
            return;
        }

        var repoRoot = await ResolveActiveRepositoryRootAsync(service, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(repoRoot))
        {
            ShowGitProNotificationOnUi(NotificationSeverity.Warning, L("git.notARepository"));
            return;
        }

        var branches = await service.GetBranchesAsync(repoRoot, ct).ConfigureAwait(false);
        var items = new List<ExtensionQuickPickItem>(branches.Count + 2);
        var branchByHandle = new Dictionary<int, GitBranchInfo>();
        int nextHandle = 1;

        var localCandidates = new List<GitBranchInfo>();
        var remoteCandidates = new List<GitBranchInfo>();
        for (int i = 0; i < branches.Count; i++)
        {
            if (branches[i].IsCurrent)
                continue;
            if (branches[i].IsRemote)
                remoteCandidates.Add(branches[i]);
            else
                localCandidates.Add(branches[i]);
        }

        if (localCandidates.Count == 0 && remoteCandidates.Count == 0)
        {
            ShowGitProNotificationOnUi(NotificationSeverity.Info, L("git.merge.noBranches"));
            return;
        }

        if (localCandidates.Count > 0)
        {
            items.Add(new ExtensionQuickPickItem(null, L("git.branch.localBranches"), IsSeparator: true));
            for (int i = 0; i < localCandidates.Count; i++)
            {
                var branch = localCandidates[i];
                int handle = nextHandle++;
                branchByHandle[handle] = branch;
                items.Add(new ExtensionQuickPickItem(
                    Handle: handle,
                    Label: branch.Name,
                    Description: FormatBranchQuickPickDescription(branch),
                    Detail: FormatBranchQuickPickDetail(branch)));
            }
        }

        if (remoteCandidates.Count > 0)
        {
            items.Add(new ExtensionQuickPickItem(null, L("git.branch.remoteBranches"), IsSeparator: true));
            for (int i = 0; i < remoteCandidates.Count; i++)
            {
                var branch = remoteCandidates[i];
                int handle = nextHandle++;
                branchByHandle[handle] = branch;
                items.Add(new ExtensionQuickPickItem(
                    Handle: handle,
                    Label: branch.Name,
                    Description: L("git.branch.remoteTrackingDesc"),
                    Detail: FormatBranchQuickPickDetail(branch)));
            }
        }

        var pick = await ShowQuickPickAsync(
            new ExtensionQuickPickOptions(
                Title: L("git.merge.title"),
                PlaceHolder: L("git.merge.placeholder"),
                MatchOnDescription: true,
                MatchOnDetail: true),
            Task.FromResult<IReadOnlyList<ExtensionQuickPickItem>>(items),
            ct).ConfigureAwait(false);

        if (!pick.Accepted || pick.SelectedHandle is not { } selectedHandle)
            return;

        if (branchByHandle.TryGetValue(selectedHandle, out var chosen))
            await MergeGitBranchAsync(chosen.Name, ct).ConfigureAwait(false);
    }

    internal void OpenGitStashQuickPickOnUi()
    {
        if (!CurrentGitEnabled)
        {
            ShowGitProNotificationOnUi(NotificationSeverity.Warning, L("git.disabledNotification"));
            return;
        }

        TrackSourceControlUiOperation("scm.stash_quickpick", OpenGitStashQuickPickCoreAsync);
    }

    internal void TriggerGitStashPushFromUi(bool includeUntracked = false)
    {
        if (!CurrentGitEnabled)
            return;

        TrackSourceControlUiOperation("scm.stash_push_ui", ct => PromptAndCreateStashAsync(includeUntracked, ct));
    }

    private async Task OpenGitStashQuickPickCoreAsync(CancellationToken ct)
    {
        var service = GetGitService();
        if (!service.IsGitAvailable)
        {
            ShowGitProNotificationOnUi(NotificationSeverity.Warning, L("git.noGitExecutable"));
            return;
        }

        var repoRoot = await ResolveActiveRepositoryRootAsync(service, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(repoRoot))
        {
            ShowGitProNotificationOnUi(NotificationSeverity.Warning, L("git.notARepository"));
            return;
        }

        var stashes = await service.GetStashesAsync(repoRoot, ct).ConfigureAwait(false);
        var items = new List<ExtensionQuickPickItem>(stashes.Count + 4);
        var stashByHandle = new Dictionary<int, GitStashEntry>();
        const int stashTrackedHandle = 1;
        const int stashAllHandle = 2;
        int nextHandle = 3;

        items.Add(new ExtensionQuickPickItem(
            Handle: stashTrackedHandle,
            Label: L("git.stash.pushTracked"),
            Description: L("git.stash.pushTrackedDesc"),
            AlwaysShow: true));

        items.Add(new ExtensionQuickPickItem(
            Handle: stashAllHandle,
            Label: L("git.stash.pushIncludeUntracked"),
            Description: "git stash push -u",
            AlwaysShow: true));

        if (stashes.Count > 0)
        {
            items.Add(new ExtensionQuickPickItem(null, L("git.stash.existing", stashes.Count), IsSeparator: true));
            for (int i = 0; i < stashes.Count; i++)
            {
                var entry = stashes[i];
                int handle = nextHandle++;
                stashByHandle[handle] = entry;

                var age = entry.CreatedAt.HasValue ? FormatRelativeGitAge(entry.CreatedAt.Value) : string.Empty;
                var desc = string.IsNullOrEmpty(entry.BranchName)
                    ? age
                    : string.IsNullOrEmpty(age) ? entry.BranchName : $"{entry.BranchName} · {age}";
                items.Add(new ExtensionQuickPickItem(
                    Handle: handle,
                    Label: entry.RefName,
                    Description: string.IsNullOrEmpty(desc) ? null : desc,
                    Detail: entry.Message));
            }
        }

        var pick = await ShowQuickPickAsync(
            new ExtensionQuickPickOptions(
                Title: L("git.stash.title"),
                PlaceHolder: L("git.stash.placeholder"),
                MatchOnDescription: true,
                MatchOnDetail: true),
            Task.FromResult<IReadOnlyList<ExtensionQuickPickItem>>(items),
            ct).ConfigureAwait(false);

        if (!pick.Accepted || pick.SelectedHandle is not { } selectedHandle)
            return;

        if (selectedHandle == stashTrackedHandle)
        {
            await PromptAndCreateStashAsync(includeUntracked: false, ct).ConfigureAwait(false);
            return;
        }

        if (selectedHandle == stashAllHandle)
        {
            await PromptAndCreateStashAsync(includeUntracked: true, ct).ConfigureAwait(false);
            return;
        }

        if (stashByHandle.TryGetValue(selectedHandle, out var chosenStash))
        {
            var actionItems = new ExtensionQuickPickItem[]
            {
                new(Handle: 1, Label: L("git.stash.apply"), Description: L("git.stash.applyDesc", chosenStash.RefName)),
                new(Handle: 2, Label: L("git.stash.pop"), Description: L("git.stash.popDesc", chosenStash.RefName)),
                new(Handle: 3, Label: L("git.stash.drop"), Description: L("git.stash.dropDesc", chosenStash.RefName)),
            };

            var actionPick = await ShowQuickPickAsync(
                new ExtensionQuickPickOptions(
                    Title: L("git.stash.manageTitle", chosenStash.RefName),
                    PlaceHolder: chosenStash.Message,
                    MatchOnDescription: true),
                Task.FromResult<IReadOnlyList<ExtensionQuickPickItem>>(actionItems),
                ct).ConfigureAwait(false);

            if (!actionPick.Accepted || actionPick.SelectedHandle is not { } actionHandle)
                return;

            switch (actionHandle)
            {
                case 1:
                    await ApplyGitStashAsync(chosenStash.RefName, ct).ConfigureAwait(false);
                    break;
                case 2:
                    await PopGitStashAsync(chosenStash.RefName, ct).ConfigureAwait(false);
                    break;
                case 3:
                    await DropGitStashAsync(chosenStash.RefName, ct).ConfigureAwait(false);
                    break;
            }
        }
    }

    private async Task PromptAndCreateStashAsync(bool includeUntracked, CancellationToken ct)
    {
        var input = await ShowInputBoxAsync(
            new QuickInputBoxOptions(
                Title: includeUntracked ? L("git.stash.pushTitleIncludeUntracked") : L("git.stash.pushTitle"),
                Prompt: L("git.stash.messagePrompt"),
                PlaceHolder: L("git.stash.messagePlaceholder")),
            cancellation: ct).ConfigureAwait(false);

        if (!input.Accepted)
            return;

        var msg = string.IsNullOrWhiteSpace(input.Value) ? null : input.Value.Trim();
        await CreateGitStashAsync(msg, includeUntracked, ct).ConfigureAwait(false);
    }

    // -------------------------------------------------------------------------
    // UI Triggers for Remote Sync, Commit Management, & Timeline Diff
    // -------------------------------------------------------------------------

    internal void TriggerGitFetchFromUi()
    {
        if (!CurrentGitEnabled) return;
        TrackSourceControlUiOperation("scm.ui_fetch", ct => FetchGitAsync(prune: false, ct));
    }

    internal void TriggerGitPullFromUi()
    {
        if (!CurrentGitEnabled) return;
        TrackSourceControlUiOperation("scm.ui_pull", ct => PullGitAsync(rebase: false, ct));
    }

    internal void TriggerGitPushFromUi()
    {
        if (!CurrentGitEnabled) return;
        TrackSourceControlUiOperation("scm.ui_push", async ct =>
        {
            bool setUpstream = string.IsNullOrWhiteSpace(gitStatus.Peek().UpstreamBranch);
            await PushGitAsync(setUpstream, ct).ConfigureAwait(false);
        });
    }

    internal void TriggerGitAmendCommitFromUi()
    {
        if (!CurrentGitEnabled) return;
        var msg = gitCommitMessage.Peek();
        TrackSourceControlUiOperation("scm.ui_amend", ct => AmendGitCommitAsync(string.IsNullOrWhiteSpace(msg) ? null : msg, ct));
    }

    internal void TriggerGitUndoLastCommitFromUi()
    {
        if (!CurrentGitEnabled) return;
        TrackSourceControlUiOperation("scm.ui_undo_commit", ct => UndoLastGitCommitAsync(ct));
    }

    internal void TriggerOpenTimelineCommitDiffFromUi(GitCommitSummary commit)
    {
        if (!CurrentGitEnabled || commit is null) return;
        TrackSourceControlUiOperation("scm.timeline_commit_diff", ct => OpenTimelineCommitDiffAsync(commit, ct));
    }

    internal bool IsRecentCommitExpandedOnUi(string oid) =>
        !string.IsNullOrWhiteSpace(oid) && expandedRecentCommitOids.Contains(oid);

    internal bool IsRecentCommitLoadingOnUi(string oid) =>
        !string.IsNullOrWhiteSpace(oid) && loadingRecentCommitOids.Contains(oid);

    internal bool TryGetRecentCommitFilesOnUi(string oid, out IReadOnlyList<GitCommitFileChange> files)
    {
        if (!string.IsNullOrWhiteSpace(oid) && recentCommitFilesByOid.TryGetValue(oid, out var cached))
        {
            files = cached;
            return true;
        }
        files = Array.Empty<GitCommitFileChange>();
        return false;
    }

    private readonly State<int> recentCommitStatsRevision = new(0);
    private readonly HashSet<string> failedRecentCommitStatsOids = new(StringComparer.Ordinal);

    internal State<int> RecentCommitStatsRevisionState => recentCommitStatsRevision;

    internal bool IsRecentCommitStatsLoadingOnUi(string oid) =>
        !string.IsNullOrWhiteSpace(oid) && loadingRecentCommitStatsOids.Contains(oid);

    internal bool HasRecentCommitStatsLoadFailedOnUi(string oid) =>
        !string.IsNullOrWhiteSpace(oid) && failedRecentCommitStatsOids.Contains(oid);

    internal bool TryGetRecentCommitStatsOnUi(string oid, out GitCommitStats stats)
    {
        if (!string.IsNullOrWhiteSpace(oid) && recentCommitStatsByOid.TryGetValue(oid, out var cached))
        {
            stats = cached;
            return true;
        }
        stats = default!;
        return false;
    }

    internal void TriggerLoadRecentCommitStatsFromUi(string commitOid)
    {
        if (!CurrentGitEnabled || string.IsNullOrWhiteSpace(commitOid))
            return;

        if (recentCommitStatsByOid.ContainsKey(commitOid) || loadingRecentCommitStatsOids.Contains(commitOid))
            return;

        failedRecentCommitStatsOids.Remove(commitOid);
        loadingRecentCommitStatsOids.Add(commitOid);
        TrackSourceControlUiOperation("scm.recent_commit_stats", ct => LoadRecentCommitStatsCoreAsync(commitOid, ct));
    }

    public async Task<GitCommitStats?> LoadRecentCommitStatsAsync(string commitOid, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commitOid);
        ct.ThrowIfCancellationRequested();

        if (!CurrentGitEnabled)
            return null;

        if (recentCommitStatsByOid.TryGetValue(commitOid, out var existing))
            return existing;

        await InvokeOnUiSoftAsync(() =>
        {
            failedRecentCommitStatsOids.Remove(commitOid);
            loadingRecentCommitStatsOids.Add(commitOid);
        }, ct).ConfigureAwait(false);

        return await LoadRecentCommitStatsCoreAsync(commitOid, ct).ConfigureAwait(false);
    }

    private async Task<GitCommitStats?> LoadRecentCommitStatsCoreAsync(string oid, CancellationToken ct)
    {
        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;
        var service = GetGitService();

        GitCommitStats? stats = null;
        try
        {
            using var linked = CreateLinkedSourceControlTokenSource(ct);
            var repoRoot = await ResolveActiveRepositoryRootAsync(service, linked.Token).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(repoRoot))
                stats = await service.GetCommitStatsAsync(repoRoot, oid, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            // Superseded by workspace switch or teardown.
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(GitRepositoryService.DiagnosticCategory, "scm.recent_commit_stats_failed", ex, WindowId.Value, capturedEpoch);
        }

        await InvokeOnUiSoftAsync(() =>
        {
            loadingRecentCommitStatsOids.Remove(oid);
            if (IsSourceControlEpochValid(capturedWorkspaceId, capturedEpoch))
            {
                if (stats is not null)
                {
                    failedRecentCommitStatsOids.Remove(oid);
                    recentCommitStatsByOid[oid] = stats;
                }
                else
                {
                    failedRecentCommitStatsOids.Add(oid);
                }
            }
            recentCommitStatsRevision.Value = recentCommitStatsRevision.Peek() + 1;
        }, CancellationToken.None).ConfigureAwait(false);

        return stats;
    }

    internal static string FormatFullCommitMessage(GitCommitSummary commit)
    {
        if (string.IsNullOrWhiteSpace(commit.Body))
            return commit.Subject;

        return $"{commit.Subject}\n\n{commit.Body.Trim()}";
    }

    internal void CopyCommitHashOnUi(GitCommitSummary commit, bool shortHash = false)
    {
        if (commit is null)
            return;

        var text = shortHash ? commit.ShortOid : commit.Oid;
        if (string.IsNullOrWhiteSpace(text))
            return;

        CopyScmTextToClipboardOnUi(text);
    }

    internal void CopyCommitMessageOnUi(GitCommitSummary commit)
    {
        if (commit is null)
            return;

        var text = FormatFullCommitMessage(commit);
        if (string.IsNullOrWhiteSpace(text))
            return;

        CopyScmTextToClipboardOnUi(text);
    }

    private void CopyScmTextToClipboardOnUi(string textToCopy)
    {
        LastCopiedClipboardText = textToCopy;

        try
        {
            if (Root?.Input.Clipboard is { } clipboard)
                _ = clipboard.SetTextAsync(textToCopy);
        }
        catch
        {
            // Headless test hosts may not expose a native OS clipboard.
        }
    }

    internal void OpenGitCommitDetailsOnUi(GitCommitSummary commit)
    {
        if (commit is null || string.IsNullOrWhiteSpace(commit.Oid))
            return;

        OpenGitGraphOnUi();
        TriggerSelectGitGraphCommitFromUi(commit.Oid);
    }

    internal void TriggerCreateBranchFromCommitOnUi(GitCommitSummary commit)
    {
        if (!CurrentGitEnabled || commit is null || string.IsNullOrWhiteSpace(commit.Oid))
            return;

        TrackSourceControlUiOperation("scm.commit_create_branch", ct => CreateBranchFromCommitPromptAsync(commit, ct));
    }

    private async Task CreateBranchFromCommitPromptAsync(GitCommitSummary commit, CancellationToken ct)
    {
        var input = await ShowInputBoxAsync(
            new QuickInputBoxOptions(
                Title: L("scm.commitOp.createBranchTitle", commit.ShortOid),
                Prompt: L("scm.commitOp.createBranchPrompt", commit.ShortOid),
                PlaceHolder: L("git.branch.createPlaceholder")),
            validateInput: (candidate, _) =>
            {
                if (string.IsNullOrWhiteSpace(candidate))
                    return Task.FromResult<QuickInputValidationMessage?>(new QuickInputValidationMessage(L("git.branch.nameEmpty"), QuickInputValidationSeverity.Warning));
                if (!IsValidGitBranchName(candidate, out var err))
                    return Task.FromResult<QuickInputValidationMessage?>(new QuickInputValidationMessage(err ?? L("git.branch.nameInvalid"), QuickInputValidationSeverity.Error));
                return Task.FromResult<QuickInputValidationMessage?>(null);
            },
            cancellation: ct).ConfigureAwait(false);

        if (!input.Accepted || string.IsNullOrWhiteSpace(input.Value))
            return;

        await CreateAndCheckoutGitBranchAsync(input.Value.Trim(), startPoint: commit.Oid, ct).ConfigureAwait(false);
    }

    internal void TriggerCheckoutGitCommitFromUi(GitCommitSummary commit)
    {
        if (!CurrentGitEnabled || commit is null || string.IsNullOrWhiteSpace(commit.Oid))
            return;

        TrackSourceControlUiOperation("scm.commit_checkout", ct => CheckoutGitCommitAsync(commit.Oid, ct));
    }

    internal void TriggerCherryPickGitCommitFromUi(GitCommitSummary commit)
    {
        if (!CurrentGitEnabled || commit is null || string.IsNullOrWhiteSpace(commit.Oid))
            return;

        TrackSourceControlUiOperation("scm.commit_cherry_pick", ct => CherryPickGitCommitAsync(commit.Oid, ct));
    }

    internal void TriggerRevertGitCommitFromUi(GitCommitSummary commit)
    {
        if (!CurrentGitEnabled || commit is null || string.IsNullOrWhiteSpace(commit.Oid))
            return;

        TrackSourceControlUiOperation("scm.commit_revert", ct => RevertGitCommitAsync(commit.Oid, ct));
    }

    internal void TriggerResetToGitCommitFromUi(GitCommitSummary commit, GitResetMode mode)
    {
        if (!CurrentGitEnabled || commit is null || string.IsNullOrWhiteSpace(commit.Oid))
            return;

        if (mode == GitResetMode.Hard)
        {
            TrackSourceControlUiOperation("scm.commit_reset_hard", ct => ConfirmAndHardResetToCommitAsync(commit, ct));
            return;
        }

        TrackSourceControlUiOperation("scm.commit_reset", ct => ResetToGitCommitAsync(commit.Oid, mode, ct));
    }

    private async Task ConfirmAndHardResetToCommitAsync(GitCommitSummary commit, CancellationToken ct)
    {
        const int confirmHandle = 1;
        const int cancelHandle = 2;

        IReadOnlyList<ExtensionQuickPickItem> items =
        [
            new ExtensionQuickPickItem(
                Handle: confirmHandle,
                Label: L("scm.commitOp.resetHardConfirmAccept", commit.ShortOid),
                Description: L("scm.commitOp.resetHardConfirmAcceptDesc"),
                AlwaysShow: true),
            new ExtensionQuickPickItem(
                Handle: cancelHandle,
                Label: L("scm.commitOp.resetHardConfirmCancel"),
                Description: L("scm.commitOp.resetHardConfirmCancelDesc"),
                AlwaysShow: true),
        ];

        var pick = await ShowQuickPickAsync(
            new ExtensionQuickPickOptions(
                Title: L("scm.commitOp.resetHardConfirmTitle", commit.ShortOid),
                PlaceHolder: L("scm.commitOp.resetHardConfirmPlaceholder")),
            Task.FromResult(items),
            ct).ConfigureAwait(false);

        if (!pick.Accepted || pick.SelectedHandle != confirmHandle)
            return;

        await ResetToGitCommitAsync(commit.Oid, GitResetMode.Hard, ct).ConfigureAwait(false);
    }

    public Task<GitScmOperationResult> CheckoutGitCommitAsync(string commitHash, CancellationToken ct = default)
    {
        var shortId = commitHash.Length > 7 ? commitHash[..7] : commitHash;
        return RunProGitWriteOperationAsync(
            operationLabel: L("scm.commitOp.checkout", shortId),
            successMessage: L("scm.commitOp.checkedOut", shortId),
            execute: (service, repoRoot, token) => service.CheckoutCommitAsync(repoRoot, commitHash, token),
            reloadChangedCleanSessions: true,
            refreshRecentCommits: true,
            ct: ct);
    }

    public Task<GitScmOperationResult> CherryPickGitCommitAsync(string commitHash, CancellationToken ct = default)
    {
        var shortId = commitHash.Length > 7 ? commitHash[..7] : commitHash;
        return RunProGitWriteOperationAsync(
            operationLabel: L("scm.commitOp.cherryPick", shortId),
            successMessage: L("scm.commitOp.cherryPicked", shortId),
            execute: (service, repoRoot, token) => service.CherryPickCommitAsync(repoRoot, commitHash, token),
            reloadChangedCleanSessions: true,
            refreshRecentCommits: true,
            ct: ct);
    }

    public Task<GitScmOperationResult> RevertGitCommitAsync(string commitHash, CancellationToken ct = default)
    {
        var shortId = commitHash.Length > 7 ? commitHash[..7] : commitHash;
        return RunProGitWriteOperationAsync(
            operationLabel: L("scm.commitOp.revert", shortId),
            successMessage: L("scm.commitOp.reverted", shortId),
            execute: (service, repoRoot, token) => service.RevertCommitAsync(repoRoot, commitHash, token),
            reloadChangedCleanSessions: true,
            refreshRecentCommits: true,
            ct: ct);
    }

    public Task<GitScmOperationResult> ResetToGitCommitAsync(string commitHash, GitResetMode mode, CancellationToken ct = default)
    {
        var shortId = commitHash.Length > 7 ? commitHash[..7] : commitHash;
        var modeLabel = mode switch
        {
            GitResetMode.Soft => "soft",
            GitResetMode.Hard => "hard",
            _ => "mixed",
        };
        return RunProGitWriteOperationAsync(
            operationLabel: L("scm.commitOp.reset", shortId, modeLabel),
            successMessage: L("scm.commitOp.resetDone", shortId, modeLabel),
            execute: (service, repoRoot, token) => service.ResetToCommitAsync(repoRoot, commitHash, mode, token),
            reloadChangedCleanSessions: mode == GitResetMode.Hard,
            refreshRecentCommits: true,
            ct: ct);
    }

    private void ResetRecentCommitExpansionStateOnUi()
    {
        bool expansionChanged = expandedRecentCommitOids.Count > 0 ||
                                recentCommitFilesByOid.Count > 0 ||
                                loadingRecentCommitOids.Count > 0;
        bool statsChanged = recentCommitStatsByOid.Count > 0 ||
                            loadingRecentCommitStatsOids.Count > 0 ||
                            failedRecentCommitStatsOids.Count > 0;

        if (!expansionChanged && !statsChanged)
            return;

        expandedRecentCommitOids.Clear();
        recentCommitFilesByOid.Clear();
        loadingRecentCommitOids.Clear();
        recentCommitStatsByOid.Clear();
        loadingRecentCommitStatsOids.Clear();
        failedRecentCommitStatsOids.Clear();

        if (expansionChanged)
            recentCommitExpansionRevision.Value = recentCommitExpansionRevision.Peek() + 1;
        if (statsChanged)
            recentCommitStatsRevision.Value = recentCommitStatsRevision.Peek() + 1;
    }

    private void PruneRecentCommitExpansionStateOnUi(IReadOnlyList<GitCommitSummary> commits)
    {
        if (expandedRecentCommitOids.Count == 0 &&
            recentCommitFilesByOid.Count == 0 &&
            loadingRecentCommitOids.Count == 0 &&
            recentCommitStatsByOid.Count == 0 &&
            loadingRecentCommitStatsOids.Count == 0 &&
            failedRecentCommitStatsOids.Count == 0)
        {
            return;
        }

        var valid = new HashSet<string>(commits.Count, StringComparer.Ordinal);
        for (int i = 0; i < commits.Count; i++)
            valid.Add(commits[i].Oid);

        bool expansionChanged = false;
        bool statsChanged = false;
        expansionChanged |= expandedRecentCommitOids.RemoveWhere(oid => !valid.Contains(oid)) > 0;
        expansionChanged |= loadingRecentCommitOids.RemoveWhere(oid => !valid.Contains(oid)) > 0;
        statsChanged |= loadingRecentCommitStatsOids.RemoveWhere(oid => !valid.Contains(oid)) > 0;
        statsChanged |= failedRecentCommitStatsOids.RemoveWhere(oid => !valid.Contains(oid)) > 0;
        if (recentCommitFilesByOid.Count > 0)
        {
            List<string>? stale = null;
            foreach (var key in recentCommitFilesByOid.Keys)
            {
                if (!valid.Contains(key))
                    (stale ??= []).Add(key);
            }
            if (stale is not null)
            {
                for (int i = 0; i < stale.Count; i++)
                    recentCommitFilesByOid.Remove(stale[i]);
                expansionChanged = true;
            }
        }
        if (recentCommitStatsByOid.Count > 0)
        {
            List<string>? staleStats = null;
            foreach (var key in recentCommitStatsByOid.Keys)
            {
                if (!valid.Contains(key))
                    (staleStats ??= []).Add(key);
            }
            if (staleStats is not null)
            {
                for (int i = 0; i < staleStats.Count; i++)
                    recentCommitStatsByOid.Remove(staleStats[i]);
                statsChanged = true;
            }
        }

        if (expansionChanged)
            recentCommitExpansionRevision.Value = recentCommitExpansionRevision.Peek() + 1;
        if (statsChanged)
            recentCommitStatsRevision.Value = recentCommitStatsRevision.Peek() + 1;
    }

    internal void TriggerToggleRecentCommitExpandedFromUi(GitCommitSummary commit)
    {
        if (!CurrentGitEnabled || commit is null || string.IsNullOrWhiteSpace(commit.Oid))
            return;

        var oid = commit.Oid;
        if (expandedRecentCommitOids.Remove(oid))
        {
            recentCommitExpansionRevision.Value = recentCommitExpansionRevision.Peek() + 1;
            return;
        }

        expandedRecentCommitOids.Add(oid);
        if (recentCommitFilesByOid.ContainsKey(oid) || loadingRecentCommitOids.Contains(oid))
        {
            recentCommitExpansionRevision.Value = recentCommitExpansionRevision.Peek() + 1;
            return;
        }

        loadingRecentCommitOids.Add(oid);
        recentCommitExpansionRevision.Value = recentCommitExpansionRevision.Peek() + 1;
        TrackSourceControlUiOperation("scm.recent_commit_files", ct => LoadRecentCommitFilesCoreAsync(oid, ct));
    }

    public async Task<IReadOnlyList<GitCommitFileChange>> ToggleRecentCommitExpandedAsync(
        GitCommitSummary commit,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(commit);
        ct.ThrowIfCancellationRequested();

        if (!CurrentGitEnabled || string.IsNullOrWhiteSpace(commit.Oid))
            return Array.Empty<GitCommitFileChange>();

        var oid = commit.Oid;
        bool shouldLoad = false;
        IReadOnlyList<GitCommitFileChange>? cached = null;

        await InvokeOnUiSoftAsync(() =>
        {
            if (expandedRecentCommitOids.Remove(oid))
            {
                recentCommitExpansionRevision.Value = recentCommitExpansionRevision.Peek() + 1;
                return;
            }

            expandedRecentCommitOids.Add(oid);
            if (recentCommitFilesByOid.TryGetValue(oid, out var existing))
            {
                cached = existing;
                recentCommitExpansionRevision.Value = recentCommitExpansionRevision.Peek() + 1;
                return;
            }

            loadingRecentCommitOids.Add(oid);
            shouldLoad = true;
            recentCommitExpansionRevision.Value = recentCommitExpansionRevision.Peek() + 1;
        }, ct).ConfigureAwait(false);

        if (!shouldLoad)
            return cached ?? Array.Empty<GitCommitFileChange>();

        return await LoadRecentCommitFilesCoreAsync(oid, ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<GitCommitFileChange>> LoadRecentCommitFilesCoreAsync(
        string commitOid,
        CancellationToken ct)
    {
        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;
        IReadOnlyList<GitCommitFileChange> files = Array.Empty<GitCommitFileChange>();

        try
        {
            files = await GetGitCommitFilesAsync(commitOid, ct).ConfigureAwait(false);
        }
        finally
        {
            await InvokeOnUiSoftAsync(() =>
            {
                if (!IsSourceControlEpochValid(capturedWorkspaceId, capturedEpoch))
                    return;

                loadingRecentCommitOids.Remove(commitOid);
                if (!ct.IsCancellationRequested)
                    recentCommitFilesByOid[commitOid] = files;
                recentCommitExpansionRevision.Value = recentCommitExpansionRevision.Peek() + 1;
            }, CancellationToken.None).ConfigureAwait(false);
        }

        return files;
    }

    internal void TriggerOpenRecentCommitFileDiffFromUi(GitCommitSummary commit, GitCommitFileChange file)
    {
        if (!CurrentGitEnabled || commit is null || file is null)
            return;

        TrackSourceControlUiOperation("scm.recent_commit_file_diff", ct => OpenRecentCommitFileDiffAsync(commit, file, ct));
    }

    public async Task<GitDiffSnapshot?> OpenRecentCommitFileDiffAsync(
        GitCommitSummary commit,
        GitCommitFileChange file,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(commit);
        ArgumentNullException.ThrowIfNull(file);
        ct.ThrowIfCancellationRequested();

        if (!CurrentGitEnabled || Volatile.Read(ref sourceControlDetached) != 0 || !WindowScope.IsActive)
            return null;

        var service = GetGitService();
        if (!service.IsGitAvailable)
            return null;

        using var linked = CreateLinkedSourceControlTokenSource(ct);
        var repoRoot = await ResolveActiveRepositoryRootAsync(service, linked.Token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(repoRoot))
            return null;

        if (!TryResolveRepoRelativePath(repoRoot, file.RelativePath, out var normalizedRel, out _, out var pathError))
        {
            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Error, pathError ?? L("git.diff.invalidPath"), WorkspaceScope?.Id, WorkspaceEpoch, ct)
                .ConfigureAwait(false);
            return null;
        }

        string parentRel = normalizedRel;
        if (!string.IsNullOrWhiteSpace(file.PreviousPath) &&
            TryResolveRepoRelativePath(repoRoot, file.PreviousPath, out var normalizedPrev, out _, out _))
        {
            parentRel = normalizedPrev;
        }

        return await OpenGitCommitFileDiffCoreAsync(
            service,
            repoRoot,
            commit.Oid,
            commit.ShortOid,
            commit.Subject,
            normalizedRel,
            parentRel,
            ct).ConfigureAwait(false);
    }

    internal void TriggerOpenLocalHistoryDiffFromUi(LocalHistoryEntry entry)
    {
        if (entry is null || IsTeardownStarted || !WindowScope.IsActive)
            return;

        var capturedEpoch = WorkspaceEpoch;
        Tasks.Track(
            DiagnosticCategories.Workspace,
            "timeline.local_history_diff",
            OpenLocalHistoryDiffSafeAsync(entry),
            capturedEpoch);
    }

    private async Task OpenLocalHistoryDiffSafeAsync(LocalHistoryEntry entry)
    {
        try
        {
            await OpenLocalHistoryDiffAsync(entry, WindowScope.LifetimeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(
                DiagnosticCategories.Workspace,
                "timeline.local_history_diff_failed",
                ex,
                WindowId.Value,
                WorkspaceEpoch);
        }
    }

    internal async Task<(IReadOnlyList<GitCommitSummary> GitCommits, IReadOnlyList<UnifiedTimelineEntry> Entries)> LoadUnifiedTimelineDataForFileAsync(
        string filePath,
        CancellationToken ct)
    {
        IReadOnlyList<GitCommitSummary> gitCommits = Array.Empty<GitCommitSummary>();
        IReadOnlyList<LocalHistoryEntry> localEntries = Array.Empty<LocalHistoryEntry>();

        try
        {
            if (CurrentGitEnabled)
            {
                var service = GetGitService();
                if (service.IsGitAvailable)
                {
                    var status = gitStatus.Peek();
                    string? repoRoot = status.IsRepository && !string.IsNullOrWhiteSpace(status.RepositoryRoot)
                        ? status.RepositoryRoot
                        : await service.DiscoverRepositoryRootAsync(Path.GetDirectoryName(filePath) ?? filePath, ct).ConfigureAwait(false);

                    if (!string.IsNullOrWhiteSpace(repoRoot) &&
                        TryResolveRepoRelativePath(repoRoot, filePath, out var relPath, out _, out _))
                    {
                        gitCommits = await service.GetFileCommitsAsync(repoRoot, relPath, maxCount: 15, ct).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            gitCommits = Array.Empty<GitCommitSummary>();
        }

        try
        {
            if (TryGetOrCreateLocalHistoryStore() is { } historyStore)
                localEntries = await historyStore.ListEntriesAsync(filePath, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            localEntries = Array.Empty<LocalHistoryEntry>();
        }

        var merged = UnifiedTimelineMerger.Merge(gitCommits, localEntries, Localizer);
        return (gitCommits, merged);
    }

    public async Task<GitDiffSnapshot?> OpenLocalHistoryDiffAsync(
        LocalHistoryEntry entry,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ct.ThrowIfCancellationRequested();

        if (IsTeardownStarted || !WindowScope.IsActive)
            return null;

        var store = TryGetOrCreateLocalHistoryStore();
        if (store is null)
            return null;

        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;
        var diffSeq = Interlocked.Increment(ref gitDiffRequestSequence);

        var snapshotText = await store.ReadSnapshotTextAsync(entry, ct).ConfigureAwait(false);
        if (snapshotText is null)
        {
            ShowGitProNotificationOnUi(NotificationSeverity.Warning, L("git.history.snapshotMissing"));
            return null;
        }

        var fullPath = entry.FilePath;
        string? currentText = null;
        bool hasUnsavedMemory = false;

        if (uiDispatcher.CheckAccess() || uiDispatcher.IsAlive)
        {
            var openState = await InvokeOnUiAsync(() =>
            {
                try
                {
                    var uri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(Path.GetFullPath(fullPath)));
                    var openSession = FindOpenSessionByUriCore(uri);
                    if (openSession is null || openSession.IsDisposed)
                    {
                        var canonicalTarget = CodeWorkspaceFile.CanonicalizePath(fullPath);
                        foreach (var candidate in GetAllOpenSessionsCore())
                        {
                            if (!candidate.IsDisposed &&
                                Documents.PathComparer.Equals(
                                    CodeWorkspaceFile.CanonicalizePath(candidate.Document.Path),
                                    canonicalTarget))
                            {
                                openSession = candidate;
                                break;
                            }
                        }
                    }

                    if (openSession is not null && !openSession.IsDisposed)
                        return (Found: true, Text: openSession.Document.Text, Dirty: openSession.Document.Dirty);
                }
                catch
                {
                }
                return (Found: false, Text: string.Empty, Dirty: false);
            }, ct).ConfigureAwait(false);

            if (openState.Found)
            {
                currentText = openState.Text;
                hasUnsavedMemory = openState.Dirty;
            }
        }

        if (currentText is null)
        {
            var disk = await ReadWorkingTreeFileForDiffAsync(fullPath, ct).ConfigureAwait(false);
            currentText = disk.Exists && !disk.IsBinary ? disk.Text : string.Empty;
        }

        var workspaceRoot = WorkspaceFolderPath ?? Path.GetDirectoryName(fullPath) ?? string.Empty;
        var fileName = !string.IsNullOrWhiteSpace(entry.FileName) ? entry.FileName : Path.GetFileName(fullPath);
        string relativePath = fileName;
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            try
            {
                var rel = Path.GetRelativePath(workspaceRoot, fullPath);
                if (!string.IsNullOrWhiteSpace(rel) && !rel.StartsWith("..", StringComparison.Ordinal))
                    relativePath = rel.Replace('\\', '/');
            }
            catch
            {
            }
        }

        var stamp = entry.TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var sourceLabel = FormatLocalHistorySourceLabelForDiff(entry.Source);
        var shortId = entry.Id.Length > 6 ? entry.Id[^6..] : entry.Id;
        var leftLabel = L("git.history.leftLabel", sourceLabel, stamp, shortId);
        var rightLabel = hasUnsavedMemory ? L("git.history.rightUnsaved") : L("git.history.right");
        var title = L("git.history.diffTitle", fileName);

        var diffSnapshot = new GitDiffSnapshot(
            Kind: GitDiffKind.Commit,
            RepositoryRoot: workspaceRoot,
            RelativePath: relativePath,
            FullPath: fullPath,
            LanguageId: EditorTab.LanguageFor(fullPath),
            Title: title,
            LeftLabel: leftLabel,
            RightLabel: rightLabel,
            LeftText: snapshotText,
            RightText: currentText,
            IsReadOnly: true,
            IsBinary: false,
            HasUnsavedBufferWarning: false,
            WarningMessage: null);

        return await CommitGitDiffOnUiAsync(diffSnapshot, capturedWorkspaceId, capturedEpoch, diffSeq, ct)
            .ConfigureAwait(false);
    }

    private string FormatLocalHistorySourceLabelForDiff(string? source)
    {
        if (string.IsNullOrWhiteSpace(source))
            return L("git.history.source.saved");

        return source.Trim().ToLowerInvariant() switch
        {
            "save" or "saved" => L("git.history.source.saved"),
            "rename" or "renamed" or "move" or "moved" => L("git.history.source.renamed"),
            "restore" or "restored" or "revert" or "reverted" => L("git.history.source.restored"),
            "delete" or "deleted" => L("git.history.source.deleted"),
            "create" or "created" => L("git.history.source.created"),
            "refactor" or "refactored" => L("git.history.source.refactored"),
            "format" or "formatted" => L("git.history.source.formatted"),
            _ => source.Trim(),
        };
    }

    // -------------------------------------------------------------------------
    // Public Async Pro Git Operations on Workbench
    // -------------------------------------------------------------------------

    public async Task<IReadOnlyList<GitBranchInfo>> GetGitBranchesAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!CurrentGitEnabled)
            return Array.Empty<GitBranchInfo>();

        var service = GetGitService();
        if (!service.IsGitAvailable)
            return Array.Empty<GitBranchInfo>();

        using var linked = CreateLinkedSourceControlTokenSource(ct);
        var repoRoot = await ResolveActiveRepositoryRootAsync(service, linked.Token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(repoRoot))
            return Array.Empty<GitBranchInfo>();

        return await service.GetBranchesAsync(repoRoot, linked.Token).ConfigureAwait(false);
    }

    public Task<GitScmOperationResult> CheckoutGitBranchAsync(string branchName, CancellationToken ct = default) =>
        RunProGitWriteOperationAsync(
            operationLabel: L("git.op.checkoutBranch", branchName),
            successMessage: L("git.op.checkedOut", branchName),
            execute: (service, repoRoot, token) => service.CheckoutBranchAsync(repoRoot, branchName, token),
            reloadChangedCleanSessions: true,
            refreshRecentCommits: true,
            ct: ct);

    public Task<GitScmOperationResult> CreateAndCheckoutGitBranchAsync(
        string branchName,
        string? startPoint = null,
        CancellationToken ct = default) =>
        RunProGitWriteOperationAsync(
            operationLabel: L("git.op.createBranch", branchName),
            successMessage: L("git.op.createdBranch", branchName),
            execute: (service, repoRoot, token) => service.CreateAndCheckoutBranchAsync(repoRoot, branchName, startPoint, token),
            reloadChangedCleanSessions: true,
            refreshRecentCommits: true,
            ct: ct);

    public Task<GitScmOperationResult> DeleteGitBranchAsync(
        string branchName,
        bool force = false,
        CancellationToken ct = default) =>
        RunProGitWriteOperationAsync(
            operationLabel: L("git.op.deleteBranch", branchName),
            successMessage: L("git.op.deletedBranch", branchName),
            execute: (service, repoRoot, token) => service.DeleteBranchAsync(repoRoot, branchName, force, token),
            reloadChangedCleanSessions: false,
            refreshRecentCommits: false,
            ct: ct);

    public Task<GitScmOperationResult> MergeGitBranchAsync(
        string branchName,
        CancellationToken ct = default) =>
        RunProGitWriteOperationAsync(
            operationLabel: L("git.op.mergeBranch", branchName),
            successMessage: L("git.op.mergedBranch", branchName),
            execute: (service, repoRoot, token) => service.MergeBranchAsync(repoRoot, branchName, token),
            reloadChangedCleanSessions: true,
            refreshRecentCommits: true,
            ct: ct);

    public Task<GitScmOperationResult> AbortGitMergeAsync(CancellationToken ct = default) =>
        RunProGitWriteOperationAsync(
            operationLabel: L("git.op.abortMerge"),
            successMessage: L("git.op.abortedMerge"),
            execute: (service, repoRoot, token) => service.AbortMergeAsync(repoRoot, token),
            reloadChangedCleanSessions: true,
            refreshRecentCommits: false,
            ct: ct);

    public async Task<IReadOnlyList<GitStashEntry>> GetGitStashesAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!CurrentGitEnabled)
            return Array.Empty<GitStashEntry>();

        var service = GetGitService();
        if (!service.IsGitAvailable)
            return Array.Empty<GitStashEntry>();

        using var linked = CreateLinkedSourceControlTokenSource(ct);
        var repoRoot = await ResolveActiveRepositoryRootAsync(service, linked.Token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(repoRoot))
            return Array.Empty<GitStashEntry>();

        return await service.GetStashesAsync(repoRoot, linked.Token).ConfigureAwait(false);
    }

    public Task<GitScmOperationResult> CreateGitStashAsync(
        string? message = null,
        bool includeUntracked = false,
        CancellationToken ct = default) =>
        RunProGitWriteOperationAsync(
            operationLabel: L("git.op.stashPush"),
            successMessage: includeUntracked ? L("git.op.stashPushedIncludeUntracked") : L("git.op.stashPushed"),
            execute: (service, repoRoot, token) => service.CreateStashAsync(repoRoot, message, includeUntracked, token),
            reloadChangedCleanSessions: true,
            refreshRecentCommits: false,
            ct: ct);

    public Task<GitScmOperationResult> ApplyGitStashAsync(string stashRef, CancellationToken ct = default) =>
        RunProGitWriteOperationAsync(
            operationLabel: L("git.op.stashApply", stashRef),
            successMessage: L("git.op.stashApplied", stashRef),
            execute: (service, repoRoot, token) => service.ApplyStashAsync(repoRoot, stashRef, token),
            reloadChangedCleanSessions: true,
            refreshRecentCommits: false,
            ct: ct);

    public Task<GitScmOperationResult> PopGitStashAsync(string stashRef, CancellationToken ct = default) =>
        RunProGitWriteOperationAsync(
            operationLabel: L("git.op.stashPop", stashRef),
            successMessage: L("git.op.stashPopped", stashRef),
            execute: (service, repoRoot, token) => service.PopStashAsync(repoRoot, stashRef, token),
            reloadChangedCleanSessions: true,
            refreshRecentCommits: false,
            ct: ct);

    public Task<GitScmOperationResult> DropGitStashAsync(string stashRef, CancellationToken ct = default) =>
        RunProGitWriteOperationAsync(
            operationLabel: L("git.op.stashDrop", stashRef),
            successMessage: L("git.op.stashDropped", stashRef),
            execute: (service, repoRoot, token) => service.DropStashAsync(repoRoot, stashRef, token),
            reloadChangedCleanSessions: false,
            refreshRecentCommits: false,
            ct: ct);

    public Task<GitScmOperationResult> FetchGitAsync(bool prune = false, CancellationToken ct = default) =>
        RunProGitWriteOperationAsync(
            operationLabel: L("git.op.fetch"),
            successMessage: L("git.op.fetched"),
            execute: (service, repoRoot, token) => service.FetchAsync(repoRoot, prune, token),
            reloadChangedCleanSessions: false,
            refreshRecentCommits: false,
            ct: ct);

    public Task<GitScmOperationResult> PullGitAsync(bool rebase = false, CancellationToken ct = default) =>
        RunProGitWriteOperationAsync(
            operationLabel: L("git.op.pull"),
            successMessage: L("git.op.pulled"),
            execute: (service, repoRoot, token) => service.PullAsync(repoRoot, rebase, token),
            reloadChangedCleanSessions: true,
            refreshRecentCommits: true,
            ct: ct);

    public Task<GitScmOperationResult> PushGitAsync(bool setUpstream = false, CancellationToken ct = default) =>
        RunProGitWriteOperationAsync(
            operationLabel: L("git.op.push"),
            successMessage: L("git.op.pushed"),
            execute: (service, repoRoot, token) => service.PushAsync(repoRoot, setUpstream, token),
            reloadChangedCleanSessions: false,
            refreshRecentCommits: false,
            ct: ct);

    public async Task<GitScmOperationResult> AmendGitCommitAsync(string? message = null, CancellationToken ct = default)
    {
        var result = await RunProGitWriteOperationAsync(
            operationLabel: L("git.op.amend"),
            successMessage: L("git.op.amended"),
            execute: (service, repoRoot, token) => service.AmendCommitAsync(repoRoot, message, token),
            reloadChangedCleanSessions: false,
            refreshRecentCommits: true,
            ct: ct).ConfigureAwait(false);

        if (result.Succeeded && !string.IsNullOrWhiteSpace(message))
        {
            await InvokeOnUiSoftAsync(() => gitCommitMessage.Value = "", ct).ConfigureAwait(false);
        }

        return result;
    }

    public Task<GitScmOperationResult> UndoLastGitCommitAsync(CancellationToken ct = default) =>
        RunProGitWriteOperationAsync(
            operationLabel: L("git.op.undoCommit"),
            successMessage: L("git.op.undoneCommit"),
            execute: (service, repoRoot, token) => service.UndoLastCommitAsync(repoRoot, token),
            reloadChangedCleanSessions: false,
            refreshRecentCommits: true,
            ct: ct);

    public async Task<IReadOnlyList<GitCommitFileChange>> GetGitCommitFilesAsync(
        string commitHash,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!CurrentGitEnabled || string.IsNullOrWhiteSpace(commitHash))
            return Array.Empty<GitCommitFileChange>();

        var service = GetGitService();
        if (!service.IsGitAvailable)
            return Array.Empty<GitCommitFileChange>();

        using var linked = CreateLinkedSourceControlTokenSource(ct);
        var repoRoot = await ResolveActiveRepositoryRootAsync(service, linked.Token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(repoRoot))
            return Array.Empty<GitCommitFileChange>();

        return await service.GetCommitFilesAsync(repoRoot, commitHash, linked.Token).ConfigureAwait(false);
    }

    public async Task<GitDiffSnapshot?> OpenTimelineCommitDiffAsync(
        GitCommitSummary commit,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(commit);
        ct.ThrowIfCancellationRequested();

        if (!CurrentGitEnabled)
            return null;

        var service = GetGitService();
        if (!service.IsGitAvailable)
            return null;

        var activeTab = current.Peek();
        string? activePath = activeTab is not null && !activeTab.Session.IsDisposed
            ? activeTab.Document.Path
            : null;

        using var linked = CreateLinkedSourceControlTokenSource(ct);
        var token = linked.Token;

        var repoRoot = !string.IsNullOrWhiteSpace(activePath)
            ? await ResolveRepositoryRootForPathAsync(service, activePath, token).ConfigureAwait(false)
            : await ResolveActiveRepositoryRootAsync(service, token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(repoRoot))
            return null;

        var commitFiles = await service.GetCommitFilesAsync(repoRoot, commit.Oid, token).ConfigureAwait(false);

        string? targetRelPath = null;
        string? parentRelPath = null;

        if (!string.IsNullOrWhiteSpace(activePath) &&
            TryResolveRepoRelativePath(repoRoot, activePath, out var activeRel, out _, out _))
        {
            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            for (int i = 0; i < commitFiles.Count; i++)
            {
                if (string.Equals(commitFiles[i].RelativePath, activeRel, cmp) ||
                    (!string.IsNullOrWhiteSpace(commitFiles[i].PreviousPath) &&
                     string.Equals(commitFiles[i].PreviousPath, activeRel, cmp)))
                {
                    targetRelPath = commitFiles[i].RelativePath;
                    parentRelPath = commitFiles[i].PreviousPath ?? targetRelPath;
                    break;
                }
            }

            if (targetRelPath is null && commitFiles.Count == 0)
            {
                targetRelPath = activeRel;
                parentRelPath = activeRel;
            }
        }

        if (targetRelPath is null && commitFiles.Count > 0)
        {
            targetRelPath = commitFiles[0].RelativePath;
            parentRelPath = commitFiles[0].PreviousPath ?? targetRelPath;
        }

        if (string.IsNullOrWhiteSpace(targetRelPath))
            return null;

        return await OpenGitCommitFileDiffCoreAsync(
            service,
            repoRoot,
            commit.Oid,
            commit.ShortOid,
            commit.Subject,
            targetRelPath,
            parentRelPath ?? targetRelPath,
            ct).ConfigureAwait(false);
    }

    public async Task<GitDiffSnapshot?> OpenGitCommitFileDiffAsync(
        string commitHash,
        string relativePath,
        string? commitSubject = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commitHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        ct.ThrowIfCancellationRequested();

        if (!CurrentGitEnabled || Volatile.Read(ref sourceControlDetached) != 0 || !WindowScope.IsActive)
            return null;

        var service = GetGitService();
        if (!service.IsGitAvailable)
            return null;

        using var linked = CreateLinkedSourceControlTokenSource(ct);
        var repoRoot = await ResolveActiveRepositoryRootAsync(service, linked.Token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(repoRoot))
            return null;

        if (!TryResolveRepoRelativePath(repoRoot, relativePath, out var normalizedRel, out _, out var pathError))
        {
            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Error, pathError ?? L("git.diff.invalidPath"), WorkspaceScope?.Id, WorkspaceEpoch, ct)
                .ConfigureAwait(false);
            return null;
        }

        var shortHash = commitHash.Length > 7 ? commitHash[..7] : commitHash;
        return await OpenGitCommitFileDiffCoreAsync(
            service,
            repoRoot,
            commitHash,
            shortHash,
            commitSubject,
            normalizedRel,
            normalizedRel,
            ct).ConfigureAwait(false);
    }

    private async Task<GitDiffSnapshot?> OpenGitCommitFileDiffCoreAsync(
        IGitRepositoryService service,
        string repoRoot,
        string commitHash,
        string shortHash,
        string? commitSubject,
        string normalizedRelative,
        string parentRelative,
        CancellationToken ct)
    {
        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;
        var diffSeq = Interlocked.Increment(ref gitDiffRequestSequence);

        using var linked = CreateLinkedSourceControlTokenSource(ct);
        var token = linked.Token;

        var parentBlob = await service.ReadCommitParentFileAsync(repoRoot, commitHash, parentRelative, token).ConfigureAwait(false);
        var commitBlob = await service.ReadCommitFileAsync(repoRoot, commitHash, normalizedRelative, token).ConfigureAwait(false);

        var fullPath = CombineRepoPath(repoRoot, normalizedRelative);
        var fileName = Path.GetFileName(fullPath);
        var leftLabel = parentBlob.Exists ? $"{shortHash}^" : L("git.diff.parentNone", shortHash);
        var rightLabel = commitBlob.Exists ? shortHash : L("git.diff.deleted", shortHash);
        var title = string.IsNullOrWhiteSpace(commitSubject)
            ? $"{fileName} ({shortHash})"
            : $"{fileName} ({shortHash} · {commitSubject})";

        var snapshot = new GitDiffSnapshot(
            Kind: GitDiffKind.Commit,
            RepositoryRoot: repoRoot,
            RelativePath: normalizedRelative,
            FullPath: fullPath,
            LanguageId: EditorTab.LanguageFor(fullPath),
            Title: title,
            LeftLabel: leftLabel,
            RightLabel: rightLabel,
            LeftText: parentBlob.IsBinary ? string.Empty : parentBlob.Text,
            RightText: commitBlob.IsBinary ? string.Empty : commitBlob.Text,
            IsReadOnly: true,
            IsBinary: parentBlob.IsBinary || commitBlob.IsBinary,
            HasUnsavedBufferWarning: false,
            WarningMessage: null);

        return await CommitGitDiffOnUiAsync(snapshot, capturedWorkspaceId, capturedEpoch, diffSeq, ct).ConfigureAwait(false);
    }

    private async Task<GitScmOperationResult> RunProGitWriteOperationAsync(
        string operationLabel,
        string successMessage,
        Func<IGitRepositoryService, string, CancellationToken, Task<GitOperationResult>> execute,
        bool reloadChangedCleanSessions,
        bool refreshRecentCommits,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;

        if (!CurrentGitEnabled)
        {
            var disabledMsg = L("git.disabledNotification");
            ShowGitProNotificationOnUi(NotificationSeverity.Warning, disabledMsg);
            return new GitScmOperationResult(false, disabledMsg, gitStatus.Peek());
        }

        var service = GetGitService();
        using var linked = CreateLinkedSourceControlTokenSource(ct);
        var token = linked.Token;

        var repoRoot = await ResolveActiveRepositoryRootAsync(service, token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(repoRoot))
        {
            var notRepo = GitRepositorySnapshot.NotARepository(service.IsGitAvailable);
            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Warning, L("git.notARepository"), capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            ShowGitProNotificationOnUi(NotificationSeverity.Warning, L("git.notARepository"));
            return new GitScmOperationResult(false, L("git.notARepository"), notRepo);
        }

        await SetGitBusyOnUiAsync(true, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
        try
        {
            var opResult = await execute(service, repoRoot, token).ConfigureAwait(false);
            var updated = opResult.UpdatedSnapshot ?? await service.GetStatusAsync(repoRoot, token).ConfigureAwait(false);
            var updateSeq = Interlocked.Increment(ref gitStatusRequestSequence);
            ClearGitBlameCache();
            await TryApplyGitStatusSnapshotOnUiAsync(updated, capturedWorkspaceId, capturedEpoch, updateSeq, ct).ConfigureAwait(false);

            if (!opResult.Succeeded)
            {
                if (updated.HasConflicts && reloadChangedCleanSessions)
                {
                    var changedCleanRelPaths = await FindCleanOpenRepoPathsDifferingFromDiskOnUiAsync(repoRoot, ct).ConfigureAwait(false);
                    if (changedCleanRelPaths.Count > 0)
                    {
                        await ReloadCleanOpenSessionsAfterDiscardAsync(repoRoot, changedCleanRelPaths, capturedWorkspaceId, capturedEpoch, ct)
                            .ConfigureAwait(false);
                    }
                }

                var err = opResult.ErrorMessage ?? L("git.op.failed", operationLabel);
                var severity = updated.HasConflicts ? GitFeedbackSeverity.Warning : GitFeedbackSeverity.Error;
                var notifySeverity = updated.HasConflicts ? NotificationSeverity.Warning : NotificationSeverity.Error;
                await SetGitFeedbackOnUiAsync(severity, err, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
                ShowGitProNotificationOnUi(notifySeverity, err);
                return new GitScmOperationResult(false, err, updated);
            }

            if (reloadChangedCleanSessions)
            {
                var changedCleanRelPaths = await FindCleanOpenRepoPathsDifferingFromDiskOnUiAsync(repoRoot, ct).ConfigureAwait(false);
                if (changedCleanRelPaths.Count > 0)
                {
                    await ReloadCleanOpenSessionsAfterDiscardAsync(repoRoot, changedCleanRelPaths, capturedWorkspaceId, capturedEpoch, ct)
                        .ConfigureAwait(false);
                }
            }

            if (refreshRecentCommits)
                _ = await LoadRecentGitCommitsAsync(DefaultRecentCommitLimit, ct).ConfigureAwait(false);

            await InvokeOnUiSoftAsync(() =>
            {
                if (!IsSourceControlEpochValid(capturedWorkspaceId, capturedEpoch))
                    return;
                gitFeedback.Value = new GitFeedbackBanner(GitFeedbackSeverity.Info, successMessage);
                RefreshAllOpenEditorsGitGutterAndBlameOnUi(invalidateBlameCache: true);
                if (timelineExpanded.Peek())
                    NotifyTimelineRefreshNeededOnUi(current.Peek());
            }, ct).ConfigureAwait(false);

            ShowGitProNotificationOnUi(NotificationSeverity.Info, successMessage);
            return new GitScmOperationResult(true, successMessage, updated);
        }
        finally
        {
            await SetGitBusyOnUiAsync(false, capturedWorkspaceId, capturedEpoch, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task<List<string>> FindCleanOpenRepoPathsDifferingFromDiskOnUiAsync(string repoRoot, CancellationToken ct)
    {
        var candidates = new List<(string RelativePath, string FullPath, string InMemoryText)>();
        var realRoot = NormalizeRealPathKey(repoRoot);
        var canonicalRoot = LanguageServerConfigParser.NormalizePathWithRealTarget(repoRoot);

        await InvokeOnUiSoftAsync(() =>
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var session in GetAllOpenSessionsCore())
            {
                if (session.IsDisposed || session.Document.Dirty || session.HasPendingSaves)
                    continue;

                var realDocPath = LanguageServerConfigParser.NormalizePathWithRealTarget(session.Document.Path);
                var key = NormalizeRealPathKey(realDocPath);
                if (!IsRealPathWithinOrEqual(key, realRoot) || string.Equals(key, realRoot, StringComparison.Ordinal))
                    continue;

                var rel = Path.GetRelativePath(canonicalRoot, realDocPath).Replace('\\', '/');
                if (seen.Add(rel))
                    candidates.Add((rel, realDocPath, session.Document.Text));
            }
        }, ct).ConfigureAwait(false);

        var differing = new List<string>();
        for (int i = 0; i < candidates.Count; i++)
        {
            var (rel, full, memText) = candidates[i];
            if (!File.Exists(full))
                continue;
            var disk = await ReadWorkingTreeFileForDiffAsync(full, ct).ConfigureAwait(false);
            if (disk.Exists && !disk.IsBinary)
            {
                var normalizedDisk = disk.Text.Replace("\r\n", "\n").Replace('\r', '\n');
                if (!string.Equals(normalizedDisk, memText, StringComparison.Ordinal))
                    differing.Add(rel);
            }
        }

        return differing;
    }

    private async Task<string?> ResolveRepositoryRootForPathAsync(
        IGitRepositoryService service,
        string filePath,
        CancellationToken ct)
    {
        var repos = gitRepositories.Peek();
        if (repos.Count > 0)
        {
            var roots = new List<string>(repos.Count);
            for (int i = 0; i < repos.Count; i++)
            {
                if (repos[i].RepositoryRoot is { Length: > 0 } root)
                    roots.Add(root);
            }

            if (roots.Count > 0)
            {
                var matched = GitRepositoryService.MatchLongestRepositoryRoot(filePath, roots);
                if (!string.IsNullOrWhiteSpace(matched))
                    return matched;
            }
        }

        var status = gitStatus.Peek();
        if (status.IsRepository &&
            !string.IsNullOrWhiteSpace(status.RepositoryRoot) &&
            TryResolveRepoRelativePath(status.RepositoryRoot, filePath, out _, out _, out _))
        {
            return status.RepositoryRoot;
        }

        var probeDir = File.Exists(filePath) ? Path.GetDirectoryName(filePath) : filePath;
        if (string.IsNullOrWhiteSpace(probeDir))
            return null;

        return await service.DiscoverRepositoryRootAsync(probeDir, ct).ConfigureAwait(false);
    }

    private void ShowGitProNotificationOnUi(NotificationSeverity severity, string message) => RunSourceControlUiMutation(() =>
    {
        if (!WindowScope.IsActive || string.IsNullOrWhiteSpace(message))
            return;
        ShowNotificationOnUi(severity, message, source: "Git");
    });

    private bool IsValidGitBranchName(string candidate, out string? errorMessage)
    {
        var trimmed = candidate.Trim();
        if (trimmed.Length == 0)
        {
            errorMessage = L("git.branch.nameEmpty");
            return false;
        }
        if (trimmed[0] == '-')
        {
            errorMessage = L("git.branch.nameStartsWithDash");
            return false;
        }
        if (trimmed.StartsWith('/') || trimmed.EndsWith('/') || trimmed.EndsWith('.') ||
            trimmed.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.Contains("//", StringComparison.Ordinal) ||
            trimmed.Contains("@{", StringComparison.Ordinal) ||
            trimmed == "@")
        {
            errorMessage = L("git.branch.nameInvalidNamed", trimmed);
            return false;
        }
        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (c <= 0x20 || c == 0x7F || c is '~' or '^' or ':' or '?' or '*' or '[' or '\\')
            {
                errorMessage = L("git.branch.nameIllegalChars", trimmed);
                return false;
            }
        }
        errorMessage = null;
        return true;
    }

    private string? FormatBranchQuickPickDescription(GitBranchInfo branch)
    {
        var parts = new List<string>(3);
        if (branch.IsCurrent)
            parts.Add(L("git.branch.current"));
        if (!string.IsNullOrWhiteSpace(branch.Upstream))
            parts.Add(branch.Upstream);
        if (branch.Ahead > 0 && branch.Behind > 0)
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"↑{branch.Ahead} ↓{branch.Behind}"));
        else if (branch.Ahead > 0)
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"↑{branch.Ahead}"));
        else if (branch.Behind > 0)
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"↓{branch.Behind}"));

        return parts.Count > 0 ? string.Join(" · ", parts) : null;
    }

    private static string? FormatBranchQuickPickDetail(GitBranchInfo branch)
    {
        var shortHash = !string.IsNullOrWhiteSpace(branch.TipHash) && branch.TipHash.Length > 7
            ? branch.TipHash[..7]
            : branch.TipHash;

        if (!string.IsNullOrWhiteSpace(shortHash) && !string.IsNullOrWhiteSpace(branch.TipSubject))
            return $"{shortHash} · {branch.TipSubject}";
        if (!string.IsNullOrWhiteSpace(branch.TipSubject))
            return branch.TipSubject;
        return shortHash;
    }
}

using System.Text;
using AwA.Arc;
using AwA.Code.Core;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Markdown;
using AwAUI.UI;
using CoreTextRange = AwA.Code.Core.TextRange;

namespace AwA.Code.Desktop;

/// <summary>
/// Immutable reactive session state representing an active VS Code Official Live Markdown Preview pane.
/// </summary>
internal sealed record MarkdownPreviewSession(
    EditorTab SourceTab,
    string FilePath,
    string Title,
    bool IsSplitSide,
    long Revision);

/// <summary>How a Markdown Preview source-line sync surfaces the bound source editor.</summary>
internal enum MarkdownSourceReveal
{
    /// <summary>Move the source cursor/scroll only; never switch tabs (e.g. in-preview anchor links).</summary>
    SyncOnly,

    /// <summary>Bring a hidden source tab to the front of its group but keep focus in the preview.</summary>
    ShowSource,

    /// <summary>Explicit "Go to Source": activate and focus the source editor.</summary>
    GoToSource,
}

/// <summary>
/// Reactive coordinator on <see cref="Workbench"/> for VS Code Official Live Markdown Preview:
/// manages live buffer synchronization (coalesced onto the UI thread with leak-free unsubscribe),
/// source-line sync, safe internal anchor &amp; workspace-relative link navigation, and code-block copy feedback.
/// </summary>
public sealed partial class Workbench
{
    private const long MaxMarkdownLinkTargetBytes = 2 * 1024 * 1024;

    private readonly State<MarkdownPreviewSession?> markdownPreview = new((MarkdownPreviewSession?)null);
    private readonly State<long> markdownPreviewContentRevision = new(0);
    private readonly State<string?> markdownPreviewCopiedCodeKey = new((string?)null);
    private readonly State<string?> markdownPreviewActiveAnchorSlug = new((string?)null);
    private readonly Lock markdownPreviewListenerGate = new();
    private EditorDocument? attachedMarkdownPreviewBuffer;
    private long markdownPreviewSessionRevision;
    private int markdownPreviewRefreshQueued;
    private int markdownPreviewCleanupRegistered;

    internal State<MarkdownPreviewSession?> MarkdownPreviewState => markdownPreview;
    internal State<long> MarkdownPreviewContentRevisionState => markdownPreviewContentRevision;
    internal State<string?> MarkdownPreviewCopiedCodeKeyState => markdownPreviewCopiedCodeKey;
    internal State<string?> MarkdownPreviewActiveAnchorSlugState => markdownPreviewActiveAnchorSlug;

    /// <summary>True while a Live Markdown Preview session is open in this workbench window.</summary>
    public bool IsMarkdownPreviewOpenOnUi => markdownPreview.Peek() is not null;

    /// <summary>Most recent 1-based source line synced from the Markdown Preview into the editor.</summary>
    public int? LastMarkdownPreviewSyncedLine { get; private set; }

    /// <summary>Most recent fenced code block text copied from the Markdown Preview.</summary>
    public string? LastMarkdownPreviewCopiedCode { get; private set; }

    /// <summary>Diagnostic visibility for verifying zero leaked buffer change listeners after close/dispose.</summary>
    internal bool HasAttachedMarkdownPreviewBufferListener
    {
        get
        {
            lock (markdownPreviewListenerGate)
                return attachedMarkdownPreviewBuffer is not null;
        }
    }

    /// <summary>
    /// Returns true when <paramref name="path"/> has a recognized Markdown file extension
    /// (<c>.md</c>, <c>.markdown</c>, <c>.mdx</c>, <c>.mkd</c>).
    /// </summary>
    public static bool IsMarkdownFilePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var ext = Path.GetExtension(path.Trim());
        return ext.Equals(".md", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".markdown", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".mdx", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".mkd", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsMarkdownPreviewSource(EditorTab tab) =>
        IsMarkdownFilePath(tab.Document.Path) ||
        string.Equals(tab.Language, "markdown", StringComparison.OrdinalIgnoreCase);

    private MarkdownPreviewSession? GetInPlaceMarkdownPreviewOnUi(EditorTab? tab) =>
        tab is not null && !wrappedByExternalSettingsHarness && comparison.Value?.Tab != tab &&
        MarkdownPreviewState.Value is { IsSplitSide: false } session && ReferenceEquals(session.SourceTab, tab)
            ? session
            : null;

    private void ReturnFromMarkdownPreviewOnUi(EditorTab tab)
    {
        if (markdownPreview.Peek() is not { IsSplitSide: false } session || !ReferenceEquals(session.SourceTab, tab))
            return;

        CloseMarkdownPreviewOnUi();
        if (!ReferenceEquals(current.Peek(), tab))
            Activate(tab);
    }

    /// <summary>
    /// Opens (or rebinds) the Live Markdown Preview for <paramref name="tab"/> (or the active Markdown tab).
    /// Must be invoked on the UI thread.
    /// </summary>
    internal bool OpenMarkdownPreviewOnUi(EditorTab? tab = null, bool toSide = true)
    {
        if (IsTeardownStarted || !WindowScope.IsActive)
            return false;

        var target = tab ?? current.Peek();
        if (target is null || target.Session.IsDisposed || target.Session.Buffer.IsDisposed)
            return false;

        var filePath = target.Document.Path;
        if (!IsMarkdownPreviewSource(target))
            return false;

        if (!toSide && !ReferenceEquals(current.Peek(), target))
            Activate(target);

        EnsureMarkdownPreviewCleanupRegistered();
        AttachMarkdownPreviewBufferListener(target.Session.Buffer);

        var title = Path.GetFileName(filePath);
        if (string.IsNullOrWhiteSpace(title))
            title = "Untitled.md";

        long rev = Interlocked.Increment(ref markdownPreviewSessionRevision);
        markdownPreviewActiveAnchorSlug.Value = null;
        markdownPreviewCopiedCodeKey.Value = null;
        markdownPreview.Value = new MarkdownPreviewSession(
            SourceTab: target,
            FilePath: filePath,
            Title: title,
            IsSplitSide: toSide,
            Revision: rev);
        markdownPreviewContentRevision.Value = markdownPreviewContentRevision.Peek() + 1;
        return true;
    }

    /// <summary>
    /// Toggles the Live Markdown Preview open or closed on the UI thread.
    /// </summary>
    internal void ToggleMarkdownPreviewOnUi(bool toSide = true)
    {
        if (markdownPreview.Peek() is not null)
        {
            CloseMarkdownPreviewOnUi();
            return;
        }

        OpenMarkdownPreviewOnUi(tab: null, toSide: toSide);
    }

    /// <summary>
    /// Closes the active Live Markdown Preview and detaches its buffer listener cleanly.
    /// </summary>
    internal void CloseMarkdownPreviewOnUi()
    {
        DetachMarkdownPreviewBufferListener();
        Interlocked.Exchange(ref markdownPreviewRefreshQueued, 0);

        if (markdownPreviewActiveAnchorSlug.Peek() is not null)
            markdownPreviewActiveAnchorSlug.Value = null;
        if (markdownPreviewCopiedCodeKey.Peek() is not null)
            markdownPreviewCopiedCodeKey.Value = null;
        if (markdownPreview.Peek() is not null)
            markdownPreview.Value = null;
    }

    /// <summary>
    /// Reveals and centers 1-based <paramref name="lineNumber"/> inside the preview's bound source editor.
    /// <paramref name="reveal"/> controls whether a hidden source tab is brought to the front first.
    /// </summary>
    internal void SyncMarkdownPreviewSourceLineOnUi(
        int lineNumber,
        MarkdownSourceReveal reveal = MarkdownSourceReveal.SyncOnly)
    {
        if (IsTeardownStarted || !WindowScope.IsActive)
            return;

        if (markdownPreview.Peek() is not { } session)
            return;

        var sourceTab = session.SourceTab;
        if (sourceTab.Session.IsDisposed || sourceTab.Session.Buffer.IsDisposed)
            return;

        int lineCount = Math.Max(1, sourceTab.Session.Buffer.LineCount);
        int clampedLine = Math.Clamp(lineNumber, 1, lineCount);
        LastMarkdownPreviewSyncedLine = clampedLine;

        if (reveal != MarkdownSourceReveal.SyncOnly)
            BringMarkdownPreviewSourceToFrontOnUi(session, focusEditor: reveal == MarkdownSourceReveal.GoToSource);

        var applied = sourceTab.ApplySelections(
            [ExtensionSelection.Collapsed(clampedLine, 1)],
            source: "markdown.preview");
        extensions.NotifyTabSelectionsChanged(sourceTab, applied, "markdown.preview");

        sourceTab.RevealLineInCenter(clampedLine);
        if (reveal == MarkdownSourceReveal.GoToSource)
            sourceTab.View?.FocusEditor();
    }

    /// <summary>
    /// Makes a side-by-side preview's source tab the visible tab of its editor group. An in-place
    /// preview already occupies its source tab, so it is left untouched.
    /// </summary>
    private void BringMarkdownPreviewSourceToFrontOnUi(MarkdownPreviewSession session, bool focusEditor)
    {
        var sourceTab = session.SourceTab;
        if (!session.IsSplitSide || !tabs.Peek().Contains(sourceTab))
            return;

        if (focusEditor)
        {
            if (!ReferenceEquals(current.Peek(), sourceTab))
                Activate(sourceTab);
        }
        else if (!ReferenceEquals(sourceTab.Group.Selected.Peek(), sourceTab))
        {
            FocusOrSelectTab(sourceTab, sourceTab.Group, preserveFocus: true);
        }
    }

    /// <summary>
    /// Navigates a Markdown Preview link: resolves internal <c>#slug</c> heading anchors directly
    /// and opens safe workspace-relative file links in <see cref="Workbench"/> via
    /// <see cref="ShowDocumentFromExtensionCoreAsync"/>.
    /// </summary>
    internal async Task<bool> OpenMarkdownPreviewLinkAsync(string url, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url) || !WindowScope.IsActive || IsTeardownStarted || ct.IsCancellationRequested)
            return false;

        var trimmed = url.Trim();

        // 1. Internal `#slug` anchor within the current previewed Markdown document.
        if (trimmed.StartsWith('#'))
        {
            var rawFragment = trimmed[1..];
            string decodedFragment;
            try { decodedFragment = Uri.UnescapeDataString(rawFragment).Trim(); }
            catch { decodedFragment = rawFragment.Trim(); }

            if (string.IsNullOrEmpty(decodedFragment))
                return false;

            if (uiDispatcher.CheckAccess() || !uiDispatcher.IsAlive)
                return NavigateToMarkdownPreviewAnchorOnUi(decodedFragment);

            return await InvokeOnUiAsync(() => NavigateToMarkdownPreviewAnchorOnUi(decodedFragment), ct)
                .ConfigureAwait(false);
        }

        // 2. External links: report safely without spawning OS browser processes in tests/desktop.
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
        {
            if (uiDispatcher.CheckAccess() || !uiDispatcher.IsAlive)
            {
                ShowNotificationOnUi(NotificationSeverity.Info, L("mdPreview.externalLink", trimmed), source: L("mdPreview.source"));
            }
            else
            {
                Post(() => ShowNotificationOnUi(NotificationSeverity.Info, L("mdPreview.externalLink", trimmed), source: L("mdPreview.source")));
            }
            return false;
        }

        // 3. Reject any other explicit URI scheme (javascript:, data:, file:, etc.).
        if (HasExplicitUriScheme(trimmed))
            return false;

        // 4. Relative workspace / sibling file link with optional `#anchor` and `?query`.
        var (sourceFilePath, workspaceRoot) = await CaptureMarkdownLinkContextAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(sourceFilePath))
            return false;

        string pathPart = trimmed;
        string? fragment = null;

        int hashIdx = pathPart.IndexOf('#');
        if (hashIdx >= 0)
        {
            fragment = pathPart[(hashIdx + 1)..];
            pathPart = pathPart[..hashIdx];
        }

        int queryIdx = pathPart.IndexOf('?');
        if (queryIdx >= 0)
            pathPart = pathPart[..queryIdx];

        if (string.IsNullOrWhiteSpace(pathPart))
            return false;

        string decodedPath;
        try { decodedPath = Uri.UnescapeDataString(pathPart); }
        catch { return false; }

        if (string.IsNullOrWhiteSpace(decodedPath) || Path.IsPathRooted(decodedPath))
            return false;

        var sourceDir = Path.GetDirectoryName(sourceFilePath);
        if (string.IsNullOrWhiteSpace(sourceDir))
            return false;

        string normalizedRelative = decodedPath.Replace('/', Path.DirectorySeparatorChar);
        string candidateFullPath;
        try
        {
            candidateFullPath = Path.GetFullPath(Path.Combine(sourceDir, normalizedRelative));
        }
        catch
        {
            return false;
        }

        // Never escape outside the workspace boundary (or source directory if no workspace root is active).
        string? boundaryRoot = ResolveSafeMarkdownLinkBoundary(sourceDir, workspaceRoot);
        if (string.IsNullOrWhiteSpace(boundaryRoot) || !IsPathWithinDirectory(candidateFullPath, boundaryRoot))
            return false;

        if (!File.Exists(candidateFullPath))
            return false;

        CoreTextRange? targetSelection = null;
        if (!string.IsNullOrWhiteSpace(fragment) && IsMarkdownFilePath(candidateFullPath))
        {
            int? headingLine = TryFindHeadingLineInFile(candidateFullPath, fragment);
            if (headingLine is { } line)
                targetSelection = new CoreTextRange(line, 1, line, 1);
        }

        var canonicalUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(candidateFullPath));
        var openedTab = await ShowDocumentFromExtensionCoreAsync(
            canonicalUri,
            viewColumn: null,
            preserveFocus: false,
            selection: targetSelection,
            cancellation: ct).ConfigureAwait(false);

        return openedTab is not null;
    }

    /// <summary>
    /// Fires a tracked async link navigation from a UI click handler in <see cref="MarkdownPreviewView"/>.
    /// </summary>
    internal void TriggerOpenMarkdownPreviewLinkFromUi(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || !WindowScope.IsActive || !uiDispatcher.IsAlive || IsTeardownStarted)
            return;

        Tasks.Track(
            DiagnosticCategories.Window,
            "markdown_preview.open_link",
            OpenMarkdownPreviewLinkSafeAsync(url),
            WorkspaceEpoch);
    }

    /// <summary>
    /// Copies a Markdown fenced code block to the clipboard and records copy feedback safely.
    /// </summary>
    internal void CopyMarkdownCodeBlockOnUi(string code) =>
        CopyMarkdownCodeBlockOnUi(code, blockKey: null);

    internal void CopyMarkdownCodeBlockOnUi(string code, string? blockKey)
    {
        var text = code ?? string.Empty;
        LastCopiedClipboardText = text;
        LastMarkdownPreviewCopiedCode = text;
        markdownPreviewCopiedCodeKey.Value = blockKey ?? text;

        try
        {
            if (Root?.Input.Clipboard is { } clipboard)
                _ = clipboard.SetTextAsync(text);
        }
        catch
        {
            // Headless test hosts may not expose a native OS clipboard.
        }

        if (!IsTeardownStarted && WindowScope.IsActive)
        {
            ShowNotificationOnUi(
                NotificationSeverity.Info,
                L("mdPreview.codeCopied"),
                source: L("mdPreview.source"));
        }
    }

    /// <summary>
    /// Disposes Markdown Preview subscriptions and clears preview state (called on teardown or tab close).
    /// </summary>
    internal void DisposeMarkdownPreviewOnUi() => CloseMarkdownPreviewOnUi();

    internal void OnTabClosedForMarkdownPreviewOnUi(EditorTab closedTab)
    {
        if (markdownPreview.Peek() is { } session && ReferenceEquals(session.SourceTab, closedTab))
            CloseMarkdownPreviewOnUi();
    }

    /// <summary>
    /// Returns the live source text of the currently previewed Markdown tab on the UI thread.
    /// </summary>
    internal string GetMarkdownPreviewSourceTextOnUi()
    {
        if (markdownPreview.Peek() is not { } session)
            return string.Empty;

        var tab = session.SourceTab;
        if (tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
            return string.Empty;

        try
        {
            return tab.Session.Buffer.GetText();
        }
        catch (ObjectDisposedException)
        {
            return string.Empty;
        }
    }

    private void EnsureMarkdownPreviewCleanupRegistered()
    {
        if (Interlocked.Exchange(ref markdownPreviewCleanupRegistered, 1) == 0)
            WindowScope.RegisterCleanup(DisposeMarkdownPreviewOnTeardown, "markdown_preview");
    }

    private void DisposeMarkdownPreviewOnTeardown()
    {
        DetachMarkdownPreviewBufferListener();
        Interlocked.Exchange(ref markdownPreviewRefreshQueued, 0);

        if (uiDispatcher.CheckAccess())
        {
            if (markdownPreviewActiveAnchorSlug.Peek() is not null)
                markdownPreviewActiveAnchorSlug.Value = null;
            if (markdownPreviewCopiedCodeKey.Peek() is not null)
                markdownPreviewCopiedCodeKey.Value = null;
            if (markdownPreview.Peek() is not null)
                markdownPreview.Value = null;
        }
    }

    private void AttachMarkdownPreviewBufferListener(EditorDocument buffer)
    {
        lock (markdownPreviewListenerGate)
        {
            if (ReferenceEquals(attachedMarkdownPreviewBuffer, buffer))
                return;

            if (attachedMarkdownPreviewBuffer is { } previous)
            {
                try { previous.ContentChanged -= OnMarkdownPreviewBufferContentChanged; }
                catch { }
                attachedMarkdownPreviewBuffer = null;
            }

            if (!buffer.IsDisposed)
            {
                buffer.ContentChanged += OnMarkdownPreviewBufferContentChanged;
                attachedMarkdownPreviewBuffer = buffer;
            }
        }
    }

    private void DetachMarkdownPreviewBufferListener()
    {
        EditorDocument? previous;
        lock (markdownPreviewListenerGate)
        {
            previous = attachedMarkdownPreviewBuffer;
            attachedMarkdownPreviewBuffer = null;
        }

        if (previous is not null)
        {
            try { previous.ContentChanged -= OnMarkdownPreviewBufferContentChanged; }
            catch { }
        }
    }

    private void OnMarkdownPreviewBufferContentChanged(EditorDocumentContentChangedEvent _)
    {
        if (IsTeardownStarted || !WindowScope.IsActive)
            return;

        if (!HasAttachedMarkdownPreviewBufferListener)
            return;

        if (Interlocked.CompareExchange(ref markdownPreviewRefreshQueued, 1, 0) != 0)
            return;

        if (uiDispatcher.IsAlive)
        {
            long capturedEpoch = uiDispatcher.CurrentEpoch;
            if (!PostForEpoch(
                    capturedEpoch,
                    FlushPendingMarkdownPreviewRefreshOnUi,
                    DiagnosticCategories.Window,
                    "markdown_preview.content_refresh"))
            {
                Interlocked.Exchange(ref markdownPreviewRefreshQueued, 0);
            }
        }
        else if (uiDispatcher.CheckAccess())
        {
            FlushPendingMarkdownPreviewRefreshOnUi();
        }
        else
        {
            Interlocked.Exchange(ref markdownPreviewRefreshQueued, 0);
        }
    }

    private void FlushPendingMarkdownPreviewRefreshOnUi()
    {
        Interlocked.Exchange(ref markdownPreviewRefreshQueued, 0);

        if (IsTeardownStarted || !WindowScope.IsActive)
            return;

        if (markdownPreview.Peek() is not { } session)
            return;

        if (session.SourceTab.Session.IsDisposed || session.SourceTab.Session.Buffer.IsDisposed)
        {
            CloseMarkdownPreviewOnUi();
            return;
        }

        EditorDocument? attached;
        lock (markdownPreviewListenerGate)
            attached = attachedMarkdownPreviewBuffer;

        if (!ReferenceEquals(attached, session.SourceTab.Session.Buffer))
            return;

        markdownPreviewContentRevision.Value = markdownPreviewContentRevision.Peek() + 1;
    }

    private bool NavigateToMarkdownPreviewAnchorOnUi(string fragment)
    {
        if (markdownPreview.Peek() is null)
            return false;

        var ast = MarkdownBlockParser.Parse(GetMarkdownPreviewSourceTextOnUi());
        var normalizedTarget = MarkdownBlockParser.CreateSlug(fragment);

        MarkdownHeadingBlock? matched = null;
        for (int i = 0; i < ast.Headings.Count; i++)
        {
            var h = ast.Headings[i];
            if (string.Equals(h.Slug, fragment, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(h.Slug, normalizedTarget, StringComparison.OrdinalIgnoreCase))
            {
                matched = h;
                break;
            }
        }

        if (matched is null)
            return false;

        markdownPreviewActiveAnchorSlug.Value = matched.Slug;
        SyncMarkdownPreviewSourceLineOnUi(matched.SourceStartLine);
        return true;
    }

    private async Task<(string? SourceFilePath, string? WorkspaceRoot)> CaptureMarkdownLinkContextAsync(CancellationToken ct)
    {
        if (uiDispatcher.CheckAccess() || !uiDispatcher.IsAlive)
            return (markdownPreview.Peek()?.FilePath, WorkspaceFolderPath);

        return await InvokeOnUiAsync(
            () => (markdownPreview.Peek()?.FilePath, WorkspaceFolderPath),
            ct).ConfigureAwait(false);
    }

    private async Task OpenMarkdownPreviewLinkSafeAsync(string url)
    {
        try
        {
            await OpenMarkdownPreviewLinkAsync(url, WindowScope.LifetimeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(
                DiagnosticCategories.Window,
                "markdown_preview.open_link_failed",
                ex,
                WindowId.Value,
                WorkspaceEpoch);
        }
    }

    private static bool HasExplicitUriScheme(string value)
    {
        int colon = value.IndexOf(':');
        if (colon <= 0)
            return false;

        // Avoid treating Windows drive letters (`C:\...`) as a URI scheme; rooted paths are rejected separately.
        if (colon == 1 && char.IsAsciiLetter(value[0]))
            return false;

        if (!char.IsAsciiLetter(value[0]))
            return false;

        for (int i = 1; i < colon; i++)
        {
            char c = value[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '.'))
                return false;
        }

        return true;
    }

    private static string? ResolveSafeMarkdownLinkBoundary(string sourceDir, string? workspaceRoot)
    {
        try
        {
            var normalizedSourceDir = Path.GetFullPath(sourceDir);
            if (!string.IsNullOrWhiteSpace(workspaceRoot))
            {
                var normalizedWs = Path.GetFullPath(workspaceRoot);
                if (IsPathWithinDirectory(normalizedSourceDir, normalizedWs))
                    return normalizedWs;
            }

            return normalizedSourceDir;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsPathWithinDirectory(string candidatePath, string directoryPath)
    {
        try
        {
            var fullCandidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidatePath));
            var fullDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath));

            if (Documents.PathComparer.Equals(fullCandidate, fullDir))
                return true;

            var dirWithSep = fullDir + Path.DirectorySeparatorChar;
            return fullCandidate.StartsWith(dirWithSep,
                OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static int? TryFindHeadingLineInFile(string filePath, string fragment)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length > MaxMarkdownLinkTargetBytes)
                return null;

            string decoded;
            try { decoded = Uri.UnescapeDataString(fragment).Trim(); }
            catch { decoded = fragment.Trim(); }

            var text = File.ReadAllText(filePath, Encoding.UTF8);
            var ast = MarkdownBlockParser.Parse(text);
            var normalizedTarget = MarkdownBlockParser.CreateSlug(decoded);

            for (int i = 0; i < ast.Headings.Count; i++)
            {
                var h = ast.Headings[i];
                if (string.Equals(h.Slug, decoded, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(h.Slug, normalizedTarget, StringComparison.OrdinalIgnoreCase))
                {
                    return h.SourceStartLine;
                }
            }
        }
        catch
        {
        }

        return null;
    }
}

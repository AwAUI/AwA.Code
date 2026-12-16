using System.Text;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Arc.Editor.Lsp;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.LanguageServices;
using AwA.Code.Desktop.LanguageServices;
using AwAUI;
using AwAUI.UI;

namespace AwA.Code.Desktop;

/// <summary>
/// Immutable, reflection-free result entry displayed in the inline VS Code 2-pane Peek View.
/// All line and column coordinates are 1-based UTF-16 editor positions.
/// </summary>
public sealed record PeekResultItem(
    Uri Uri,
    string FilePath,
    string FileName,
    string RelativeDir,
    int StartLineNumber,
    int StartColumn,
    int EndLineNumber,
    int EndColumn,
    string LineText,
    int MatchStartOffset,
    int MatchLength,
    bool IsMetadata);

/// <summary>
/// Per-file grouping of <see cref="PeekResultItem"/> entries rendered in the Peek View right-hand tree.
/// </summary>
public sealed record PeekFileGroup(
    string FileKey,
    Uri Uri,
    string FilePath,
    string FileName,
    string RelativeDir,
    IReadOnlyList<PeekResultItem> Items);

/// <summary>
/// Immutable reactive state snapshot for an open inline VS Code 2-pane Peek View session.
/// </summary>
internal sealed record PeekViewSession(
    long SessionId,
    EditorTab SourceTab,
    TextPosition AnchorPosition,
    string KindLabel,
    string SymbolName,
    IReadOnlyList<PeekFileGroup> Groups,
    IReadOnlyList<PeekResultItem> FlatItems,
    int SelectedIndex,
    IReadOnlySet<string> ExpandedFileKeys);

/// <summary>
/// Official VS Code 2-pane Inline Peek View coordinator on <see cref="Workbench"/>:
/// manages deduplicated, file-grouped Peek sessions, read-only preview <see cref="EditorDocument"/> caching
/// without mutating or leaking real <c>WorkingCopy</c> leases, keyboard/mouse navigation, jump confirmation,
/// and hand-off to the bottom References panel.
/// </summary>
public sealed partial class Workbench
{
    private const long MaxPeekDiskFileBytes = 4 * 1024 * 1024;
    private const int MaxInitialAdjacentExpandedGroups = 2;
    private const int SmallPeekGroupAutoExpandThreshold = 25;

    private readonly State<PeekViewSession?> activePeekView = new((PeekViewSession?)null);
    private readonly Lock peekPreviewLock = new();
    private readonly Dictionary<string, EditorDocument> peekPreviewDocuments = new(StringComparer.Ordinal);
    private long nextPeekSessionId;
    private long peekPreviewCacheSessionId;
    private int peekViewCleanupRegistered;

    internal State<PeekViewSession?> ActivePeekViewState => activePeekView;

    /// <summary>True while an inline VS Code 2-pane Peek View overlay is open in this window.</summary>
    public bool IsPeekViewOpenOnUi => activePeekView.Peek() is not null;

    /// <summary>
    /// Opens (or replaces) the inline VS Code 2-pane Peek View anchored under <paramref name="anchorPosition"/>
    /// inside <paramref name="sourceTab"/>. Must be invoked on the UI thread.
    /// </summary>
    internal void OpenPeekViewOnUi(
        EditorTab sourceTab,
        TextPosition anchorPosition,
        string kindLabel,
        string symbolName,
        IReadOnlyList<LanguageClientLocation> locations)
    {
        if (sourceTab is null ||
            sourceTab.Session.IsDisposed ||
            IsTeardownStarted ||
            !WindowScope.IsActive ||
            locations is null ||
            locations.Count == 0)
        {
            return;
        }

        EnsurePeekViewCleanupRegistered();

        CloseEditorContextMenu(restoreFocus: false);
        CloseExplorerOrTabContextMenuOnUi();
        CloseManageMenuOnUi();
        sourceTab.View?.HideHover();
        sourceTab.View?.HideSuggest();

        var effectiveKindLabel = string.IsNullOrWhiteSpace(kindLabel) ? L("navigation.references") : kindLabel.Trim();
        var effectiveSymbolName = string.IsNullOrWhiteSpace(symbolName) ? effectiveKindLabel : symbolName.Trim();
        var workspaceRoot = WorkspaceFolderPath ?? string.Empty;
        var sourceFileKey = BuildPeekFileKey(sourceTab.Session.CanonicalUri, sourceTab.Document.Path);
        var openLinesByKey = CaptureOpenSessionLinesOnUi();
        var diskLinesCache = new Dictionary<string, string[]?>(StringComparer.Ordinal);

        var seenCoords = new HashSet<(string FileKey, int StartLine, int StartCol)>();
        var groupOrder = new List<string>();
        var groupBuckets = new Dictionary<string, (Uri Uri, string FilePath, string FileName, string RelativeDir, List<PeekResultItem> Items)>(StringComparer.Ordinal);

        for (int i = 0; i < locations.Count; i++)
        {
            var loc = locations[i];
            if (loc?.TargetUri is null)
                continue;

            var (resolvedUri, filePath, isMetadata) = ResolvePeekLocationUriAndPath(loc.TargetUri);
            if (string.IsNullOrWhiteSpace(filePath))
                continue;

            var fileKey = BuildPeekFileKey(resolvedUri, filePath);
            int startLine = Math.Max(1, loc.StartLineNumber);
            int startCol = Math.Max(1, loc.StartColumn);
            int endLine = Math.Max(startLine, loc.EndLineNumber);
            int endCol = endLine == startLine
                ? Math.Max(startCol, loc.EndColumn)
                : Math.Max(1, loc.EndColumn);

            if (!seenCoords.Add((fileKey, startLine, startCol)))
                continue;

            var rawLine = ResolvePeekLineText(fileKey, filePath, startLine, openLinesByKey, diskLinesCache);
            var (effectiveEndCol, linePreview, matchOffset, matchLength) = BuildPeekLineSnippet(
                rawLine,
                startCol,
                endLine == startLine ? endCol : startCol,
                effectiveSymbolName);

            if (endLine == startLine && endCol <= startCol && effectiveEndCol > startCol)
                endCol = effectiveEndCol;

            var (fileName, relativeDir) = SplitPeekFileLabel(filePath, workspaceRoot, isMetadata);

            if (!groupBuckets.TryGetValue(fileKey, out var bucket))
            {
                bucket = (resolvedUri, filePath, fileName, relativeDir, []);
                groupBuckets[fileKey] = bucket;
                groupOrder.Add(fileKey);
            }

            bucket.Items.Add(new PeekResultItem(
                Uri: resolvedUri,
                FilePath: filePath,
                FileName: fileName,
                RelativeDir: relativeDir,
                StartLineNumber: startLine,
                StartColumn: startCol,
                EndLineNumber: endLine,
                EndColumn: endCol,
                LineText: linePreview,
                MatchStartOffset: matchOffset,
                MatchLength: matchLength,
                IsMetadata: isMetadata));
        }

        if (groupOrder.Count == 0)
            return;

        // Place source file group first (matching VS Code), preserving first-seen order for all other files.
        int sourceGroupIdx = groupOrder.IndexOf(sourceFileKey);
        if (sourceGroupIdx > 0)
        {
            groupOrder.RemoveAt(sourceGroupIdx);
            groupOrder.Insert(0, sourceFileKey);
        }

        var groups = new List<PeekFileGroup>(groupOrder.Count);
        var flatItems = new List<PeekResultItem>();

        for (int g = 0; g < groupOrder.Count; g++)
        {
            var key = groupOrder[g];
            var bucket = groupBuckets[key];
            bucket.Items.Sort(static (a, b) =>
            {
                int lineCmp = a.StartLineNumber.CompareTo(b.StartLineNumber);
                if (lineCmp != 0) return lineCmp;
                int colCmp = a.StartColumn.CompareTo(b.StartColumn);
                if (colCmp != 0) return colCmp;
                int endLineCmp = a.EndLineNumber.CompareTo(b.EndLineNumber);
                if (endLineCmp != 0) return endLineCmp;
                return a.EndColumn.CompareTo(b.EndColumn);
            });

            groups.Add(new PeekFileGroup(
                FileKey: key,
                Uri: bucket.Uri,
                FilePath: bucket.FilePath,
                FileName: bucket.FileName,
                RelativeDir: bucket.RelativeDir,
                Items: bucket.Items));

            for (int i = 0; i < bucket.Items.Count; i++)
                flatItems.Add(bucket.Items[i]);
        }

        if (flatItems.Count == 0)
            return;

        // Pick best initial selection: prefer first non-trigger location if available, else index 0.
        int initialSelectedIndex = 0;
        for (int i = 0; i < flatItems.Count; i++)
        {
            var item = flatItems[i];
            var itemKey = BuildPeekFileKey(item.Uri, item.FilePath);
            bool isAtTrigger =
                string.Equals(itemKey, sourceFileKey, StringComparison.Ordinal) &&
                item.StartLineNumber == anchorPosition.LineNumber &&
                anchorPosition.Column >= item.StartColumn &&
                anchorPosition.Column <= Math.Max(item.StartColumn + 1, item.EndColumn);

            if (!isAtTrigger)
            {
                initialSelectedIndex = i;
                break;
            }
        }

        // Expand owning group of initialSelectedIndex plus up to 2 adjacent small groups initially.
        int selectedGroupIdx = FindGroupIndexForFlatIndex(groups, initialSelectedIndex);
        var expanded = new HashSet<string>(StringComparer.Ordinal);
        if (selectedGroupIdx >= 0 && selectedGroupIdx < groups.Count)
        {
            expanded.Add(groups[selectedGroupIdx].FileKey);
            int adjacentExpanded = 0;
            for (int offset = 1; offset < groups.Count && adjacentExpanded < MaxInitialAdjacentExpandedGroups; offset++)
            {
                int nextIdx = selectedGroupIdx + offset;
                if (nextIdx < groups.Count &&
                    groups[nextIdx].Items.Count <= SmallPeekGroupAutoExpandThreshold &&
                    expanded.Add(groups[nextIdx].FileKey))
                {
                    adjacentExpanded++;
                }

                if (adjacentExpanded >= MaxInitialAdjacentExpandedGroups)
                    break;

                int prevIdx = selectedGroupIdx - offset;
                if (prevIdx >= 0 &&
                    groups[prevIdx].Items.Count <= SmallPeekGroupAutoExpandThreshold &&
                    expanded.Add(groups[prevIdx].FileKey))
                {
                    adjacentExpanded++;
                }
            }

            // If all adjacent groups were large (> threshold), still expand up to 2 nearest neighbors for instant usability.
            for (int offset = 1; offset < groups.Count && adjacentExpanded < MaxInitialAdjacentExpandedGroups; offset++)
            {
                int nextIdx = selectedGroupIdx + offset;
                if (nextIdx < groups.Count && expanded.Add(groups[nextIdx].FileKey))
                    adjacentExpanded++;
                if (adjacentExpanded >= MaxInitialAdjacentExpandedGroups)
                    break;
                int prevIdx = selectedGroupIdx - offset;
                if (prevIdx >= 0 && expanded.Add(groups[prevIdx].FileKey))
                    adjacentExpanded++;
            }
        }

        DisposePeekPreviewDocumentsOnUi();
        long sessionId = Interlocked.Increment(ref nextPeekSessionId);
        lock (peekPreviewLock)
            peekPreviewCacheSessionId = sessionId;

        activePeekView.Value = new PeekViewSession(
            SessionId: sessionId,
            SourceTab: sourceTab,
            AnchorPosition: anchorPosition,
            KindLabel: effectiveKindLabel,
            SymbolName: effectiveSymbolName,
            Groups: groups,
            FlatItems: flatItems,
            SelectedIndex: initialSelectedIndex,
            ExpandedFileKeys: expanded);
    }

    /// <summary>
    /// Returns a session-cached read-only <see cref="EditorDocument"/> for the left preview pane.
    /// Reads live in-memory open buffer text when the target file is open, else metadata/disk UTF-8 text,
    /// without mutating or leaking any live <c>WorkingCopy</c> lease.
    /// </summary>
    internal EditorDocument? GetOrLoadPeekPreviewDocumentOnUi(Uri uri, string filePath, bool isMetadata)
    {
        if (IsTeardownStarted || activePeekView.Peek() is not { } session)
            return null;

        var cacheKey = BuildPeekFileKey(uri, filePath);
        lock (peekPreviewLock)
        {
            if (peekPreviewCacheSessionId != session.SessionId)
            {
                DisposePeekPreviewDocumentsLocked();
                peekPreviewCacheSessionId = session.SessionId;
            }
            else if (peekPreviewDocuments.TryGetValue(cacheKey, out var cached) && !cached.IsDisposed)
            {
                return cached;
            }
        }

        string text = string.Empty;
        string? languageId = null;

        if (uri is not null && FindOpenSessionByCanonicalOrRealUri(uri) is { IsDisposed: false, Buffer.IsDisposed: false } openSession)
        {
            text = openSession.Buffer.GetText();
            languageId = openSession.Buffer.LanguageId;
        }
        else if (!string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
        {
            text = TryReadPeekFileTextFromDisk(filePath) ?? string.Empty;
        }
        else if (isMetadata)
        {
            text = L("misc.loadingMetadataSource");
        }

        var fileName = Path.GetFileName(filePath);
        if (string.IsNullOrEmpty(fileName))
            fileName = "preview.txt";

        if (string.IsNullOrWhiteSpace(languageId))
        {
            languageId = !string.IsNullOrWhiteSpace(filePath)
                ? ResolveLanguageIdForPath(filePath)
                : EditorTab.LanguageFor(fileName);
        }

        if (string.IsNullOrWhiteSpace(languageId))
            languageId = EditorTab.LanguageFor(fileName);

        var previewResource = uri is not null && uri.IsAbsoluteUri
            ? uri
            : new Uri($"inmemory://peek-preview/{session.SessionId}/{Uri.EscapeDataString(fileName)}");

        var doc = new EditorDocument(previewResource, text, languageId)
        {
            IsReadOnly = true,
        };

        lock (peekPreviewLock)
        {
            if (IsTeardownStarted || peekPreviewCacheSessionId != session.SessionId)
            {
                try { doc.Dispose(); } catch { }
                return null;
            }

            if (peekPreviewDocuments.TryGetValue(cacheKey, out var existing) && !existing.IsDisposed)
            {
                try { doc.Dispose(); } catch { }
                return existing;
            }

            peekPreviewDocuments[cacheKey] = doc;
            return doc;
        }
    }

    internal void SelectPeekItemOnUi(int flatIndex)
    {
        if (activePeekView.Peek() is not { } session || session.FlatItems.Count == 0)
            return;

        int clamped = Math.Clamp(flatIndex, 0, session.FlatItems.Count - 1);
        int groupIdx = FindGroupIndexForFlatIndex(session.Groups, clamped);
        var groupKey = groupIdx >= 0 && groupIdx < session.Groups.Count
            ? session.Groups[groupIdx].FileKey
            : null;

        bool needsExpand = groupKey is not null && !session.ExpandedFileKeys.Contains(groupKey);
        if (clamped == session.SelectedIndex && !needsExpand)
            return;

        IReadOnlySet<string> nextExpanded = session.ExpandedFileKeys;
        if (needsExpand && groupKey is not null)
        {
            var expandedSet = new HashSet<string>(session.ExpandedFileKeys, StringComparer.Ordinal) { groupKey };
            nextExpanded = expandedSet;
        }

        activePeekView.Value = session with
        {
            SelectedIndex = clamped,
            ExpandedFileKeys = nextExpanded,
        };
    }

    internal void StepPeekItemOnUi(int delta)
    {
        if (activePeekView.Peek() is not { } session || session.FlatItems.Count == 0)
            return;

        int count = session.FlatItems.Count;
        int next = ((session.SelectedIndex + delta) % count + count) % count;
        SelectPeekItemOnUi(next);
    }

    internal void TogglePeekFileGroupOnUi(string fileKey)
    {
        if (activePeekView.Peek() is not { } session || string.IsNullOrWhiteSpace(fileKey))
            return;

        var nextExpanded = new HashSet<string>(session.ExpandedFileKeys, StringComparer.Ordinal);
        if (!nextExpanded.Remove(fileKey))
            nextExpanded.Add(fileKey);

        activePeekView.Value = session with { ExpandedFileKeys = nextExpanded };
    }

    internal async Task<bool> ConfirmPeekSelectionAsync(int? flatIndex = null, CancellationToken ct = default)
    {
        if (!WindowScope.IsActive || IsTeardownStarted || ct.IsCancellationRequested)
            return false;

        (Uri RequestingUri, PeekResultItem Item)? captured;
        if (uiDispatcher.CheckAccess() || !uiDispatcher.IsAlive)
        {
            captured = CaptureAndClosePeekTargetOnUi(flatIndex);
        }
        else
        {
            captured = await InvokeOnUiAsync(() => CaptureAndClosePeekTargetOnUi(flatIndex), ct).ConfigureAwait(false);
        }

        if (captured is not { } target)
            return false;

        return await NavigateToLocationTargetAsync(
            target.RequestingUri,
            target.Item.Uri,
            target.Item.StartLineNumber,
            target.Item.StartColumn,
            target.Item.EndLineNumber,
            target.Item.EndColumn,
            ct).ConfigureAwait(false);
    }

    internal void TriggerConfirmPeekSelectionFromUi(int? flatIndex = null)
    {
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive || IsTeardownStarted)
            return;

        Tasks.Track(
            DiagnosticCategories.Window,
            "peek.confirm",
            ConfirmPeekSelectionSafeAsync(flatIndex),
            WorkspaceEpoch);
    }

    internal void ClosePeekViewOnUi(bool restoreEditorFocus = true)
    {
        var previous = activePeekView.Peek();
        if (previous is not null)
            activePeekView.Value = null;

        DisposePeekPreviewDocumentsOnUi();

        if (restoreEditorFocus &&
            previous is not null &&
            !previous.SourceTab.Session.IsDisposed &&
            !IsTeardownStarted &&
            WindowScope.IsActive)
        {
            previous.SourceTab.View?.FocusEditor();
        }
    }

    internal void OpenPeekResultsInBottomPanelOnUi()
    {
        if (activePeekView.Peek() is not { } session)
            return;

        var locations = new LanguageClientLocation[session.FlatItems.Count];
        for (int i = 0; i < session.FlatItems.Count; i++)
        {
            var item = session.FlatItems[i];
            locations[i] = new LanguageClientLocation(
                item.Uri,
                item.StartLineNumber,
                item.StartColumn,
                item.EndLineNumber,
                item.EndColumn);
        }

        var symbolLabel = string.IsNullOrWhiteSpace(session.SymbolName) ? session.KindLabel : session.SymbolName;
        var originUri = session.SourceTab.Session.IsDisposed ? null : session.SourceTab.Session.CanonicalUri;
        var anchor = session.AnchorPosition;

        ClosePeekViewOnUi(restoreEditorFocus: false);

        Tasks.Track(
            DiagnosticCategories.Window,
            "peek.open_panel",
            ShowReferencesInPanelAsync(
                locations,
                originUri: originUri,
                originLineNumber: anchor.LineNumber,
                originColumn: anchor.Column,
                symbolLabel: symbolLabel,
                ct: WindowScope.LifetimeToken),
            WorkspaceEpoch);
    }

    internal void ClosePeekViewIfSourceTabInactiveOnUi()
    {
        if (!uiDispatcher.CheckAccess())
            return;

        if (activePeekView.Peek() is not { } session)
            return;

        if (session.SourceTab.Session.IsDisposed ||
            !ReferenceEquals(current.Peek(), session.SourceTab) ||
            !ReferenceEquals(session.SourceTab.Group.Selected.Peek(), session.SourceTab) ||
            ReferenceEquals(comparison.Peek()?.Tab, session.SourceTab))
        {
            ClosePeekViewOnUi(restoreEditorFocus: false);
        }
    }

    internal void OnEditorPaneUnmountedForPeekViewOnUi(EditorTab tab)
    {
        if (activePeekView.Peek() is { } session && ReferenceEquals(session.SourceTab, tab))
            ClosePeekViewOnUi(restoreEditorFocus: false);
    }

    internal void DisposePeekPreviewDocumentsOnUi()
    {
        lock (peekPreviewLock)
            DisposePeekPreviewDocumentsLocked();
    }

    internal void DisposePeekPreviewDocumentsOnTeardown()
    {
        if (uiDispatcher.CheckAccess())
        {
            if (activePeekView.Peek() is not null)
                activePeekView.Value = null;
        }

        DisposePeekPreviewDocumentsOnUi();
    }

    private void EnsurePeekViewCleanupRegistered()
    {
        if (Interlocked.Exchange(ref peekViewCleanupRegistered, 1) == 0)
            WindowScope.RegisterCleanup(DisposePeekPreviewDocumentsOnTeardown, "peek_view");
    }

    private (Uri RequestingUri, PeekResultItem Item)? CaptureAndClosePeekTargetOnUi(int? flatIndex)
    {
        if (activePeekView.Peek() is not { } session || session.FlatItems.Count == 0)
            return null;

        int idx = flatIndex.HasValue
            ? Math.Clamp(flatIndex.Value, 0, session.FlatItems.Count - 1)
            : Math.Clamp(session.SelectedIndex, 0, session.FlatItems.Count - 1);

        var item = session.FlatItems[idx];
        var requestingUri = session.SourceTab.Session.IsDisposed
            ? item.Uri
            : session.SourceTab.Session.CanonicalUri;

        ClosePeekViewOnUi(restoreEditorFocus: false);
        return (requestingUri, item);
    }

    private async Task ConfirmPeekSelectionSafeAsync(int? flatIndex)
    {
        try
        {
            await ConfirmPeekSelectionAsync(flatIndex, WindowScope.LifetimeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Post(() => error.Value = ex.Message);
        }
    }

    private void DisposePeekPreviewDocumentsLocked()
    {
        if (peekPreviewDocuments.Count == 0)
        {
            peekPreviewCacheSessionId = 0;
            return;
        }

        var toDispose = new EditorDocument[peekPreviewDocuments.Count];
        peekPreviewDocuments.Values.CopyTo(toDispose, 0);
        peekPreviewDocuments.Clear();
        peekPreviewCacheSessionId = 0;

        for (int i = 0; i < toDispose.Length; i++)
        {
            try { toDispose[i].Dispose(); }
            catch { }
        }
    }

    private (Uri ResolvedUri, string FilePath, bool IsMetadata) ResolvePeekLocationUriAndPath(Uri targetUri)
    {
        var raw = targetUri.IsAbsoluteUri ? targetUri.OriginalString : targetUri.ToString();
        bool isMetadata = MetadataSourceStore?.IsMetadataUri(raw) == true;

        if (targetUri.IsFile)
        {
            var canonical = WorkspaceEditTransactionCoordinator.CanonicalizeUri(targetUri);
            var localPath = canonical.LocalPath;
            if (!isMetadata && IsMetadataFile(localPath))
                isMetadata = true;
            return (canonical, localPath, isMetadata);
        }

        return (targetUri, raw, isMetadata);
    }

    internal static string BuildPeekFileKey(Uri? uri, string filePath)
    {
        if (uri is not null && uri.IsFile)
            return WorkspaceLanguageServiceManager.NormalizeDocumentUriKey(WorkspaceEditTransactionCoordinator.CanonicalizeUri(uri));
        if (uri is not null && uri.IsAbsoluteUri)
            return uri.OriginalString;
        return filePath ?? string.Empty;
    }

    private static string ResolvePeekLineText(
        string fileKey,
        string filePath,
        int oneBasedLine,
        Dictionary<string, string[]> openLinesByKey,
        Dictionary<string, string[]?> diskLinesCache)
    {
        if (openLinesByKey.TryGetValue(fileKey, out var openLines))
        {
            int idx = oneBasedLine - 1;
            return idx >= 0 && idx < openLines.Length ? openLines[idx] : string.Empty;
        }

        if (!diskLinesCache.TryGetValue(fileKey, out var diskLines))
        {
            diskLines = TryReadPeekLinesFromDisk(filePath);
            diskLinesCache[fileKey] = diskLines;
        }

        if (diskLines is null)
            return string.Empty;

        int diskIdx = oneBasedLine - 1;
        return diskIdx >= 0 && diskIdx < diskLines.Length ? diskLines[diskIdx] : string.Empty;
    }

    private static string[]? TryReadPeekLinesFromDisk(string filePath)
    {
        var text = TryReadPeekFileTextFromDisk(filePath);
        return text is null
            ? null
            : text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
    }

    private static string? TryReadPeekFileTextFromDisk(string filePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return null;
            var info = new FileInfo(filePath);
            if (info.Length > MaxPeekDiskFileBytes)
                return null;
            return File.ReadAllText(filePath, Encoding.UTF8);
        }
        catch
        {
            return null;
        }
    }

    private static (int EffectiveEndCol, string LineText, int MatchStartOffset, int MatchLength) BuildPeekLineSnippet(
        string rawLine,
        int startCol,
        int endCol,
        string symbolName)
    {
        if (string.IsNullOrEmpty(rawLine))
            return (endCol, string.Empty, 0, 0);

        int rawStartIdx = Math.Clamp(startCol - 1, 0, rawLine.Length);
        int rawEndIdx = Math.Clamp(Math.Max(endCol - 1, rawStartIdx), rawStartIdx, rawLine.Length);

        // If location is zero-width, infer exact match span from symbolName or identifier run at startCol.
        if (rawEndIdx == rawStartIdx && rawStartIdx < rawLine.Length)
        {
            if (!string.IsNullOrEmpty(symbolName) &&
                rawStartIdx + symbolName.Length <= rawLine.Length &&
                string.Compare(rawLine, rawStartIdx, symbolName, 0, symbolName.Length, StringComparison.Ordinal) == 0)
            {
                rawEndIdx = rawStartIdx + symbolName.Length;
            }
            else if (char.IsLetterOrDigit(rawLine[rawStartIdx]) || rawLine[rawStartIdx] is '_' or '$')
            {
                int scan = rawStartIdx + 1;
                while (scan < rawLine.Length && (char.IsLetterOrDigit(rawLine[scan]) || rawLine[scan] is '_' or '$'))
                    scan++;
                rawEndIdx = scan;
            }
        }

        int effectiveEndCol = rawEndIdx + 1;

        int leadingTrim = 0;
        while (leadingTrim < rawLine.Length && char.IsWhiteSpace(rawLine[leadingTrim]))
            leadingTrim++;

        var trimmed = rawLine[leadingTrim..].TrimEnd();
        int hlStart = Math.Clamp(rawStartIdx - leadingTrim, 0, trimmed.Length);
        int hlEnd = Math.Clamp(rawEndIdx - leadingTrim, hlStart, trimmed.Length);
        int hlLen = Math.Max(0, hlEnd - hlStart);

        if (trimmed.Length > 180)
        {
            int windowStart = Math.Max(0, hlStart - 36);
            int windowLen = Math.Min(180, trimmed.Length - windowStart);
            var slice = trimmed.Substring(windowStart, windowLen);
            int adjStart = Math.Clamp(hlStart - windowStart, 0, slice.Length);
            int adjLen = Math.Clamp(hlLen, 0, slice.Length - adjStart);
            return (effectiveEndCol, slice, adjStart, adjLen);
        }

        return (effectiveEndCol, trimmed, hlStart, hlLen);
    }

    private static (string FileName, string RelativeDir) SplitPeekFileLabel(
        string filePath,
        string workspaceRoot,
        bool isMetadata)
    {
        if (isMetadata && !File.Exists(filePath) && Uri.TryCreate(filePath, UriKind.Absolute, out var metaUri))
        {
            var metaName = Path.GetFileName(metaUri.AbsolutePath);
            if (string.IsNullOrEmpty(metaName))
                metaName = "Metadata.cs";
            return (metaName, "[from metadata]");
        }

        var (fileName, secondaryPath) = SplitReferenceFileLabel(filePath, workspaceRoot);
        if (isMetadata && string.IsNullOrEmpty(secondaryPath))
            secondaryPath = "[from metadata]";
        return (fileName, secondaryPath);
    }

    private static int FindGroupIndexForFlatIndex(IReadOnlyList<PeekFileGroup> groups, int flatIndex)
    {
        int running = 0;
        for (int g = 0; g < groups.Count; g++)
        {
            int count = groups[g].Items.Count;
            if (flatIndex >= running && flatIndex < running + count)
                return g;
            running += count;
        }
        return -1;
    }
}

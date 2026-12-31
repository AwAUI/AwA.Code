using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AwA.Arc;
using AwA.Code.Core;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Git;
using AwA.Code.Core.LanguageServices;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

public sealed partial class Workbench
{
    private const double DefaultSidebarWidthPx = 248.0;
    private const long ExplorerDoubleClickThresholdMs = 450;
    private const double ExplorerDragThresholdPx = 6.0;
    private const double ExplorerDragThresholdSquaredPx = ExplorerDragThresholdPx * ExplorerDragThresholdPx;
    private const long ExplorerDragClickSuppressWindowMs = 250;

    private enum FolderGitStatus : byte
    {
        None = 0,
        Untracked = 1,
        Modified = 2,
        Conflict = 3,
    }

    private readonly record struct ExplorerDragPending(
        string SourcePath,
        bool IsDirectory,
        long PointerId,
        Point Start);

    private readonly record struct ExplorerDragActive(
        string SourcePath,
        bool IsDirectory,
        long PointerId,
        Point Start);

    /// <summary>
    /// Zero-boxing C# 15 union for Explorer row pointer-drag lifecycle (idle / pending &lt;6px / active &gt;=6px).
    /// </summary>
    [Union]
    private readonly struct ExplorerPointerDragState : IUnion
    {
        private const byte TagNone = 0;
        private const byte TagPending = 1;
        private const byte TagActive = 2;

        private readonly byte tag;
        private readonly string? sourcePath;
        private readonly bool isDirectory;
        private readonly long pointerId;
        private readonly Point start;

        public ExplorerPointerDragState(ExplorerDragPending pending)
        {
            tag = TagPending;
            sourcePath = pending.SourcePath;
            isDirectory = pending.IsDirectory;
            pointerId = pending.PointerId;
            start = pending.Start;
        }

        public ExplorerPointerDragState(ExplorerDragActive active)
        {
            tag = TagActive;
            sourcePath = active.SourcePath;
            isDirectory = active.IsDirectory;
            pointerId = active.PointerId;
            start = active.Start;
        }

        public object? Value => tag switch
        {
            TagPending when sourcePath is not null => new ExplorerDragPending(sourcePath, isDirectory, pointerId, start),
            TagActive when sourcePath is not null => new ExplorerDragActive(sourcePath, isDirectory, pointerId, start),
            _ => null,
        };

        public bool HasValue => tag != TagNone;

        public bool TryGetValue(out ExplorerDragPending value)
        {
            if (tag == TagPending && sourcePath is not null)
            {
                value = new ExplorerDragPending(sourcePath, isDirectory, pointerId, start);
                return true;
            }
            value = default;
            return false;
        }

        public bool TryGetValue(out ExplorerDragActive value)
        {
            if (tag == TagActive && sourcePath is not null)
            {
                value = new ExplorerDragActive(sourcePath, isDirectory, pointerId, start);
                return true;
            }
            value = default;
            return false;
        }
    }

    private readonly struct ExplorerTreeRenderContext(
        Dictionary<string, Entry[]> expandedMap,
        EditorTab[] allTabs,
        Dictionary<string, EditorTab>? tabsByPath,
        EditorSession? activeSession,
        string workspaceRoot,
        ExplorerInlineRenameSession? inlineRename,
        ExplorerInlineCreateSession? inlineCreate,
        ExplorerFileClipboardEntry? fileClipboard,
        string? dragTargetFolder,
        Dictionary<string, FolderGitStatus>? folderGitStatuses,
        ArcMotionLevel motionLevel,
        HashSet<string>? filterVisiblePaths = null)
    {
        public Dictionary<string, Entry[]> ExpandedMap { get; } = expandedMap;
        public EditorTab[] AllTabs { get; } = allTabs;
        public Dictionary<string, EditorTab>? TabsByPath { get; } = tabsByPath;
        public EditorSession? ActiveSession { get; } = activeSession;
        public string WorkspaceRoot { get; } = workspaceRoot;
        public ExplorerInlineRenameSession? InlineRename { get; } = inlineRename;
        public ExplorerInlineCreateSession? InlineCreate { get; } = inlineCreate;
        public ExplorerFileClipboardEntry? FileClipboard { get; } = fileClipboard;
        public string? DragTargetFolder { get; } = dragTargetFolder;
        public Dictionary<string, FolderGitStatus>? FolderGitStatuses { get; } = folderGitStatuses;
        public ArcMotionLevel MotionLevel { get; } = motionLevel;
        public HashSet<string>? FilterVisiblePaths { get; } = filterVisiblePaths;

        public EditorTab? FindTabByPath(string path)
        {
            if (TabsByPath is not null)
                return TabsByPath.TryGetValue(path, out var mapped) ? mapped : null;

            for (int i = 0; i < AllTabs.Length; i++)
            {
                var tab = AllTabs[i];
                if (Documents.PathComparer.Equals(tab.Document.Path, path))
                    return tab;
            }
            return null;
        }
    }

    private static readonly FrozenSet<string> DimmedExplorerFolderNames = new[]
    {
        "bin",
        "obj",
        "node_modules",
        ".git",
        ".vs",
        ".vscode",
        "__pycache__",
        "dist",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> DimmedExplorerFolderNamesLookup =
        DimmedExplorerFolderNames.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly SearchValues<char> DirectorySeparators = SearchValues.Create(['/', '\\']);
    private static readonly StringComparer FolderGitPathComparer =
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private static readonly string[] IndentGuideLeftStyles = BuildCachedIndentGuideStyles(16);
    private static readonly string[] FileRowPaddingStyles = BuildCachedRowPaddingStyles(20, cut: false, 16);
    private static readonly string[] FileRowCutPaddingStyles = BuildCachedRowPaddingStyles(20, cut: true, 16);
    private static readonly string[] FolderRowPaddingStyles = BuildCachedRowPaddingStyles(6, cut: false, 16);
    private static readonly string[] FolderRowCutPaddingStyles = BuildCachedRowPaddingStyles(6, cut: true, 16);

    private static string[] BuildCachedIndentGuideStyles(int count)
    {
        var arr = new string[count];
        for (int i = 0; i < count; i++)
            arr[i] = string.Create(CultureInfo.InvariantCulture, $"left:{22 + 10 * i}px;");
        return arr;
    }

    private static string[] BuildCachedRowPaddingStyles(int basePx, bool cut, int count)
    {
        var arr = new string[count];
        for (int i = 0; i < count; i++)
        {
            arr[i] = cut
                ? string.Create(CultureInfo.InvariantCulture, $"padding-left:{basePx + 10 * i}px;opacity:0.55;")
                : string.Create(CultureInfo.InvariantCulture, $"padding-left:{basePx + 10 * i}px");
        }
        return arr;
    }

    private static string GetIndentGuideLeftStyle(int level) =>
        (uint)level < (uint)IndentGuideLeftStyles.Length
            ? IndentGuideLeftStyles[level]
            : string.Create(CultureInfo.InvariantCulture, $"left:{22 + 10 * level}px;");

    private static string GetFileRowStyle(int depth, bool isCut)
    {
        var table = isCut ? FileRowCutPaddingStyles : FileRowPaddingStyles;
        if ((uint)depth < (uint)table.Length)
            return table[depth];
        return isCut
            ? string.Create(CultureInfo.InvariantCulture, $"padding-left:{20 + 10 * depth}px;opacity:0.55;")
            : string.Create(CultureInfo.InvariantCulture, $"padding-left:{20 + 10 * depth}px");
    }

    private static string GetFolderRowStyle(int depth, bool isCut)
    {
        var table = isCut ? FolderRowCutPaddingStyles : FolderRowPaddingStyles;
        if ((uint)depth < (uint)table.Length)
            return table[depth];
        return isCut
            ? string.Create(CultureInfo.InvariantCulture, $"padding-left:{6 + 10 * depth}px;opacity:0.55;")
            : string.Create(CultureInfo.InvariantCulture, $"padding-left:{6 + 10 * depth}px");
    }

    private readonly State<string> folder = new("");
    private readonly State<Dictionary<string, Entry[]>> expanded = new(new Dictionary<string, Entry[]>(Documents.PathComparer));
    private readonly State<string> query = new("");
    private readonly State<Entry[]> matches = new([]);
    private readonly State<bool> searching = new(false);
    private readonly State<bool> openEditorsExpanded = new(true);
    private readonly State<string> explorerFilterText = new("");
    private readonly State<bool> explorerFilterOpen = new(false);
    private readonly Ref<Element> explorerFilterInputRef = new();
    private readonly State<string?> explorerDragTargetFolder = new((string?)null);
    private readonly Dictionary<string, Ref<Element>> explorerDropTargetRefs = new(Documents.PathComparer);
    private CancellationTokenSource? search;
    private GitRepositorySnapshot? cachedFolderGitSnapshot;
    private string? cachedFolderGitWorkspaceRoot;
    private Dictionary<string, FolderGitStatus>? cachedFolderGitStatuses;
    private string? lastExplorerFileClickPath;
    private long lastExplorerFileClickTick;
    private string? pendingExplorerMiddleClickPath;
    private (long Tick, Point Position)? lastExplorerBlankClick;
    private (long PointerId, Point Position)? explorerBlankPress;
    private ExplorerPointerDragState explorerDrag;
    private string? suppressedExplorerClickPath;
    private long suppressedExplorerClickTick;
    private bool additionalPathsConsumed;

    internal State<bool> OpenEditorsExpandedState => openEditorsExpanded;
    public bool IsOpenEditorsSectionExpanded => openEditorsExpanded.Peek();
    internal void SetOpenEditorsSectionExpandedOnUi(bool expandedState) => openEditorsExpanded.Value = expandedState;
    internal State<string> ExplorerFilterTextState => explorerFilterText;
    internal State<bool> ExplorerFilterOpenState => explorerFilterOpen;
    public string ExplorerFilterText => explorerFilterText.Peek();
    public bool IsExplorerFilterOpen => explorerFilterOpen.Peek();
    internal State<string?> ExplorerDragTargetFolderState => explorerDragTargetFolder;
    internal bool IsExplorerDragActive => explorerDrag is ExplorerDragActive;

    /// <summary>
    /// Toggles the Explorer Filter-on-Type bar. Closing also clears any active filter text so all tree rows reappear.
    /// </summary>
    public void ToggleExplorerFilterOnUi()
    {
        if (explorerFilterOpen.Peek())
        {
            ClearExplorerFilterOnUi();
            return;
        }

        explorerFilterOpen.Value = true;
    }

    /// <summary>
    /// Updates the live Explorer Filter-on-Type query text, opening the filter bar automatically when non-empty.
    /// </summary>
    public void SetExplorerFilterTextOnUi(string? text)
    {
        var normalized = text ?? string.Empty;
        if (normalized.Length > 0 && !explorerFilterOpen.Peek())
            explorerFilterOpen.Value = true;

        if (!string.Equals(explorerFilterText.Peek(), normalized, StringComparison.Ordinal))
            explorerFilterText.Value = normalized;
    }

    /// <summary>
    /// Clears any active Explorer filter text and closes the inline filter bar.
    /// </summary>
    public void ClearExplorerFilterOnUi()
    {
        if (explorerFilterText.Peek().Length > 0)
            explorerFilterText.Value = "";
        if (explorerFilterOpen.Peek())
            explorerFilterOpen.Value = false;
    }

    partial void HandleExplorerFileRowClickOnUi(string path, bool isDoubleClick, ref bool handled);
    partial void QuerySidebarWidthPxOnUi(ref double widthPx);

    private Ref<Element> GetOrCreateExplorerDropTargetRefOnUi(string folderPath)
    {
        if (!explorerDropTargetRefs.TryGetValue(folderPath, out var elRef))
        {
            elRef = new Ref<Element>();
            explorerDropTargetRefs[folderPath] = elRef;
        }
        return elRef;
    }

    private void PruneExplorerDropTargetRefsOnUi()
    {
        if (explorerDropTargetRefs.Count <= 32)
            return;

        List<string>? stale = null;
        foreach (var entry in explorerDropTargetRefs)
        {
            if (entry.Value.Current is not { IsAttached: true })
                (stale ??= [with(capacity: 16)]).Add(entry.Key);
        }

        if (stale is not null)
        {
            for (int i = 0; i < stale.Count; i++)
                explorerDropTargetRefs.Remove(stale[i]);
        }
    }

    private void BeginExplorerDragOnUi(string sourcePath, bool isDirectory, PointerEvent e)
    {
        if (e.Button != PointerButtons.Left || busy.Peek())
            return;

        suppressedExplorerClickPath = null;
        suppressedExplorerClickTick = 0;
        PruneExplorerDropTargetRefsOnUi();
        explorerDrag = new ExplorerDragPending(sourcePath, isDirectory, e.PointerId, e.Position);
        e.CurrentTarget?.SetPointerCapture(e.PointerId);
    }

    private void MoveExplorerDragOnUi(PointerEvent e)
    {
        string sourcePath;
        bool isDirectory;

        switch (explorerDrag)
        {
            case ExplorerDragPending pending:
                if (pending.PointerId != e.PointerId)
                    return;
                double dx = e.Position.X - pending.Start.X;
                double dy = e.Position.Y - pending.Start.Y;
                if (dx * dx + dy * dy < ExplorerDragThresholdSquaredPx)
                    return;
                explorerDrag = new ExplorerDragActive(pending.SourcePath, pending.IsDirectory, pending.PointerId, pending.Start);
                sourcePath = pending.SourcePath;
                isDirectory = pending.IsDirectory;
                break;

            case ExplorerDragActive active:
                if (active.PointerId != e.PointerId)
                    return;
                sourcePath = active.SourcePath;
                isDirectory = active.IsDirectory;
                break;

            case null:
                return;
        }

        var hoveredFolder = ResolveExplorerDropTargetFolderOnUi(e.Position, sourcePath, isDirectory);
        var currentTarget = explorerDragTargetFolder.Peek();
        if (!Documents.PathComparer.Equals(currentTarget, hoveredFolder))
            explorerDragTargetFolder.Value = hoveredFolder;
    }

    private void EndExplorerDragOnUi(PointerEvent e, bool cancel)
    {
        string? dropSourcePath = null;
        bool dropSourceIsDir = false;
        bool wasActivated = false;

        switch (explorerDrag)
        {
            case ExplorerDragPending pending:
                if (pending.PointerId != e.PointerId)
                    return;
                break;

            case ExplorerDragActive active:
                if (active.PointerId != e.PointerId)
                    return;
                wasActivated = true;
                dropSourcePath = active.SourcePath;
                dropSourceIsDir = active.IsDirectory;
                break;

            case null:
                return;
        }

        e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
        explorerDrag = default;

        string? targetFolder = null;
        if (wasActivated && !cancel && dropSourcePath is not null)
            targetFolder = ResolveExplorerDropTargetFolderOnUi(e.Position, dropSourcePath, dropSourceIsDir);

        if (explorerDragTargetFolder.Peek() is not null)
            explorerDragTargetFolder.Value = null;

        if (wasActivated && dropSourcePath is not null)
        {
            suppressedExplorerClickPath = dropSourcePath;
            suppressedExplorerClickTick = Environment.TickCount64;
        }

        if (targetFolder is not null && dropSourcePath is not null)
            TriggerMoveExplorerItemOnUi(dropSourcePath, targetFolder);
    }

    private string? ResolveExplorerDropTargetFolderOnUi(Point point, string sourcePath, bool sourceIsDirectory)
    {
        foreach (var entry in explorerDropTargetRefs)
        {
            if (entry.Value.Current is not { IsAttached: true } el)
                continue;

            var box = el.GetBoundingClientRect();
            if (box.Width <= 0 || box.Height <= 0)
                continue;

            if (point.X < box.X || point.X > box.X + box.Width ||
                point.Y < box.Y || point.Y > box.Y + box.Height)
            {
                continue;
            }

            return CanDropExplorerItemIntoFolderFast(sourcePath, sourceIsDirectory, entry.Key)
                ? entry.Key
                : null;
        }

        return null;
    }

    private static bool CanDropExplorerItemIntoFolderFast(string sourcePath, bool sourceIsDirectory, string targetFolderPath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(targetFolderPath))
            return false;

        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var srcSpan = Path.TrimEndingDirectorySeparator(sourcePath.AsSpan());
        var dstSpan = Path.TrimEndingDirectorySeparator(targetFolderPath.AsSpan());

        if (srcSpan.Equals(dstSpan, comparison))
            return false;

        var srcParent = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(srcSpan));
        if (!srcParent.IsEmpty && srcParent.Equals(dstSpan, comparison))
            return false;

        if (sourceIsDirectory &&
            dstSpan.Length > srcSpan.Length &&
            dstSpan.StartsWith(srcSpan, comparison) &&
            (dstSpan[srcSpan.Length] == '/' || dstSpan[srcSpan.Length] == '\\'))
        {
            return false;
        }

        return true;
    }

    private bool ConsumeSuppressedExplorerClickOnUi(string path)
    {
        if (suppressedExplorerClickPath is null)
            return false;

        long elapsed = Environment.TickCount64 - suppressedExplorerClickTick;
        bool match = elapsed <= ExplorerDragClickSuppressWindowMs &&
            Documents.PathComparer.Equals(suppressedExplorerClickPath, path);

        suppressedExplorerClickPath = null;
        suppressedExplorerClickTick = 0;
        return match;
    }

    private void OnExplorerFileRowActivatedOnUi(string path, PointerEvent e)
    {
        if (ConsumeSuppressedExplorerClickOnUi(path))
            return;

        long nowMs = Environment.TickCount64;
        bool isDoubleClick = !e.IsSynthetic && lastExplorerFileClickPath is not null &&
            Documents.PathComparer.Equals(lastExplorerFileClickPath, path) &&
            (nowMs - lastExplorerFileClickTick) <= ExplorerDoubleClickThresholdMs;

        if (isDoubleClick || e.IsSynthetic)
        {
            lastExplorerFileClickPath = null;
            lastExplorerFileClickTick = 0;
            e.CurrentTarget?.Blur();
        }
        else
        {
            lastExplorerFileClickPath = path;
            lastExplorerFileClickTick = nowMs;
        }

        bool handled = false;
        HandleExplorerFileRowClickOnUi(path, isDoubleClick || e.IsSynthetic, ref handled);
        if (!handled)
            OpenFileFromExplorerMenuOnUi(path);
    }

    private void OnExplorerFileRowMiddleClickedOnUi(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        lastExplorerFileClickPath = null;
        lastExplorerFileClickTick = 0;

        bool handled = false;
        HandleExplorerFileRowClickOnUi(path, isDoubleClick: true, ref handled);
        if (!handled)
            OpenFileFromExplorerMenuOnUi(path);
    }

    private void OnExplorerFolderRowActivatedOnUi(string path)
    {
        if (ConsumeSuppressedExplorerClickOnUi(path))
            return;
        ToggleDirectory(path);
    }

    internal void TriggerMoveExplorerItemOnUi(string sourcePath, string targetFolderPath)
    {
        EnsureSettingsAndExplorerLifecycleHooked();
        Tasks.Run(
            DiagnosticCategories.Workspace,
            "explorer.move",
            async ct =>
            {
                var result = await MoveExplorerItemAsync(sourcePath, targetFolderPath, ct).ConfigureAwait(false);
                if (!result.Succeeded &&
                    !string.Equals(result.ErrorCode, "same_parent", StringComparison.Ordinal) &&
                    !string.IsNullOrWhiteSpace(result.ErrorMessage) &&
                    WindowScope.IsActive)
                {
                    UpdateOnUiOrInline(() =>
                    {
                        error.Value = result.ErrorMessage;
                        ShowNotificationOnUi(NotificationSeverity.Warning, result.ErrorMessage!, source: L("explorer.title"));
                    });
                }
            },
            epoch: WindowEpoch);
    }

    /// <summary>
    /// Safely moves a workspace file or directory into <paramref name="targetFolderPath"/> with strict
    /// workspace boundary checks, self/descendant/same-parent/collision guards, off-UI filesystem move,
    /// clean open-tab path remapping, and Explorer + Git refresh.
    /// </summary>
    public async Task<WorkspaceFileOperationResult> MoveExplorerItemAsync(
        string sourcePath,
        string targetFolderPath,
        CancellationToken ct = default)
    {
        EnsureSettingsAndExplorerLifecycleHooked();

        if (!TryResolveWorkspaceTargetPath(
                sourcePath,
                baseDirectoryOverride: null,
                allowTrailingDirectorySeparator: true,
                out var wsRoot,
                out var sourceFull,
                out var srcReason,
                out var srcCode))
        {
            return WorkspaceFileOperationResult.Failed(sourcePath, srcReason!, srcCode!, previousPath: sourcePath);
        }

        bool sourceIsFile = File.Exists(sourceFull!);
        bool sourceIsDir = !sourceIsFile && Directory.Exists(sourceFull!);
        if (!sourceIsFile && !sourceIsDir)
        {
            return WorkspaceFileOperationResult.Failed(
                sourceFull,
                L("explorer.moveSourceMissing", Path.GetFileName(sourceFull!)),
                "not_found",
                previousPath: sourceFull);
        }

        if (!string.IsNullOrWhiteSpace(targetFolderPath))
        {
            var rawTrimmed = targetFolderPath.Trim();
            try
            {
                var candidateCheck = Path.IsPathRooted(rawTrimmed)
                    ? rawTrimmed
                    : Path.Combine(wsRoot!, rawTrimmed);
                if (File.Exists(candidateCheck))
                {
                    return WorkspaceFileOperationResult.Failed(
                        targetFolderPath,
                        L("explorer.moveRequiresFolder"),
                        "invalid_target",
                        previousPath: sourceFull,
                        isDirectory: sourceIsDir);
                }
            }
            catch
            {
                // Let TryResolveWorkspaceDirectoryInsideRoot report exact invalid_path error.
            }
        }

        if (!TryResolveWorkspaceDirectoryInAnyRoot(targetFolderPath, out var targetRoot, out var targetDirFull, out var targetReason, out var targetCode))
        {
            return WorkspaceFileOperationResult.Failed(
                targetFolderPath,
                targetReason!,
                targetCode!,
                previousPath: sourceFull,
                isDirectory: sourceIsDir);
        }

        var effectiveTargetRoot = targetRoot ?? wsRoot!;

        var sourceReal = LanguageServerConfigParser.NormalizePathWithRealTarget(sourceFull!);
        var targetDirReal = LanguageServerConfigParser.NormalizePathWithRealTarget(targetDirFull!);
        var sourceParent = Path.GetDirectoryName(sourceFull!);
        var sourceParentReal = !string.IsNullOrWhiteSpace(sourceParent)
            ? LanguageServerConfigParser.NormalizePathWithRealTarget(sourceParent)
            : string.Empty;

        if (string.Equals(sourceReal, targetDirReal, SettingsPathComparison))
        {
            return WorkspaceFileOperationResult.Failed(
                targetDirFull,
                L("explorer.moveIntoSelf"),
                "invalid_target",
                previousPath: sourceFull,
                isDirectory: sourceIsDir);
        }

        if (sourceIsDir && LanguageServerConfigParser.IsPathEqualOrUnderDirectory(targetDirReal, sourceReal))
        {
            return WorkspaceFileOperationResult.Failed(
                targetDirFull,
                L("explorer.moveIntoDescendant"),
                "invalid_target",
                previousPath: sourceFull,
                isDirectory: true);
        }

        if (string.Equals(sourceParentReal, targetDirReal, SettingsPathComparison))
        {
            return WorkspaceFileOperationResult.Failed(
                sourceFull,
                L("explorer.moveAlreadyThere"),
                "same_parent",
                previousPath: sourceFull,
                isDirectory: sourceIsDir);
        }

        await explorerFileOpGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var sourceName = Path.GetFileName(sourceFull!);
            var destFull = Path.GetFullPath(Path.Combine(targetDirFull!, sourceName));
            var destReal = LanguageServerConfigParser.NormalizePathWithRealTarget(destFull);
            var rootReal = LanguageServerConfigParser.NormalizePathWithRealTarget(effectiveTargetRoot);

            if (string.Equals(destReal, rootReal, SettingsPathComparison) ||
                !LanguageServerConfigParser.IsPathEqualOrUnderDirectory(destReal, rootReal))
            {
                return WorkspaceFileOperationResult.Failed(
                    destFull,
                    L("explorer.moveOutsideWorkspace"),
                    "outside_workspace",
                    previousPath: sourceFull,
                    isDirectory: sourceIsDir);
            }

            if (File.Exists(destFull) || Directory.Exists(destFull))
            {
                return WorkspaceFileOperationResult.Failed(
                    destFull,
                    L("explorer.moveCollision", sourceName),
                    "already_exists",
                    previousPath: sourceFull,
                    isDirectory: sourceIsDir);
            }

            List<ReopenTabPlan> reopenPlans = [with(capacity: 4)];
            var inspection = await PrepareAffectedOpenSessionsForMutationAsync(
                sourceFull!,
                sourceIsDir,
                destinationRootForRename: destFull,
                reopenPlans,
                ct).ConfigureAwait(false);

            if (!inspection.Allowed)
            {
                return WorkspaceFileOperationResult.Failed(
                    destFull,
                    inspection.FailureMessage!,
                    inspection.FailureCode!,
                    previousPath: sourceFull,
                    isDirectory: sourceIsDir);
            }

            try
            {
                await Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    EnsureDirectoryInsideWorkspace(targetDirFull!, effectiveTargetRoot);
                    EnsurePathStrictlyInsideWorkspace(destFull, effectiveTargetRoot);
                    if (sourceIsDir)
                        Directory.Move(sourceFull!, destFull);
                    else
                        File.Move(sourceFull!, destFull);
                }, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await RestoreTabsAfterRenameAsync(reopenPlans, useNewPath: false, CancellationToken.None).ConfigureAwait(false);
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                await RestoreTabsAfterRenameAsync(reopenPlans, useNewPath: false, ct).ConfigureAwait(false);
                return WorkspaceFileOperationResult.Failed(
                    destFull,
                    L("explorer.moveFailed", ex.Message),
                    "io_error",
                    previousPath: sourceFull,
                    isDirectory: sourceIsDir);
            }

            await RestoreTabsAfterRenameAsync(reopenPlans, useNewPath: true, ct).ConfigureAwait(false);
            SyncExplorerSelectionAfterPathMutation(sourceFull!, destFull, sourceIsDir);

            await RefreshExplorerTreeAfterMutationAsync(
                effectiveTargetRoot,
                pathsToExpand: [targetDirFull!],
                renamedDir: sourceIsDir ? (sourceFull!, destFull) : null,
                ct: ct).ConfigureAwait(false);

            UpdateOnUiOrInline(TriggerRefreshGitStatus);
            return WorkspaceFileOperationResult.Ok(destFull, isDirectory: sourceIsDir, previousPath: sourceFull);
        }
        finally
        {
            explorerFileOpGate.Release();
        }
    }

    private void LoadWorkspace(string path)
    {
        Run(() => Task.Run(() =>
        {
            string? file = Directory.Exists(path) ? null : path;
            var root = Path.TrimEndingDirectorySeparator(file is null ? path : Path.GetDirectoryName(path)!);
            return (root, file, children: WorkspaceFiles.Children(root));
        }), data =>
        {
            explorerDrag = default;
            if (explorerDragTargetFolder.Peek() is not null)
                explorerDragTargetFolder.Value = null;
            explorerDropTargetRefs.Clear();
            ClearExplorerFilterOnUi();

            Volatile.Write(ref workspaceClosedToEmpty, 0);
            folder.Value = data.root;
            StartWorkspaceFileWatcherOnUi(data.root);
            OnLayoutRecoveryWorkspaceChanged(data.root);
            expanded.Value = new(Documents.PathComparer) { [data.root] = data.children };
            SyncWorkspaceRootsOnUi(data.root, CurrentCodeWorkspace);
            if (!hasExplicitInitialView) sidebar.Value = View.Files;
            Search("");
            bool hasUnconsumedAdditionalPaths = !additionalPathsConsumed && options.AdditionalPaths.Count > 0;
            if (data.file is not null)
            {
                Open(data.file);
                if (options.InitialGotoLine is { } gotoLine && gotoLine > 0)
                {
                    int col = Math.Max(1, options.InitialGotoColumn ?? 1);
                    _ = NavigateToFileRangeAsync(
                        new Uri(Path.GetFullPath(data.file)),
                        gotoLine,
                        col,
                        gotoLine,
                        col,
                        selectionSource: "cli.goto",
                        ct: CancellationToken.None);
                }
            }
            else if (options.InitialDiffFiles is null && !hasUnconsumedAdditionalPaths)
            {
                ScheduleAutoRestoreForLoadedWorkspaceOnUi(data.root);
            }

            if (hasUnconsumedAdditionalPaths)
            {
                additionalPathsConsumed = true;
                OpenExternalFilesOnUi(options.AdditionalPaths);
            }

            if (options.InitialDiffFiles is { } diff &&
                File.Exists(diff.LeftPath) &&
                File.Exists(diff.RightPath))
            {
                SelectFileForCompareOnUi(diff.LeftPath);
                CompareFileWithSelectedOnUi(diff.RightPath);
            }
            if (extensionCatalogLoadedOnMount)
                ScheduleWorkspaceCSharpRecommendationCheckOnUi(data.root);
        });
    }

    internal void TryOpenStartupReadmeIfConfiguredOnUi(string? workspaceRoot = null)
    {
        if (startupReadmeAttempted || tabs.Peek().Length > 0 || IsWorkspaceAutoRestoreInFlight)
            return;

        if (!string.Equals(CurrentStartupEditor, "readme", StringComparison.OrdinalIgnoreCase))
            return;

        if (!string.IsNullOrWhiteSpace(initialPath) && File.Exists(initialPath))
            return;

        var root = string.IsNullOrWhiteSpace(workspaceRoot) ? folder.Peek() : workspaceRoot;
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            return;

        try
        {
            foreach (var filePath in Directory.EnumerateFiles(root))
            {
                var fileName = Path.GetFileName(filePath.AsSpan());
                if (fileName.Equals("README.md", StringComparison.OrdinalIgnoreCase) ||
                    fileName.Equals("README.markdown", StringComparison.OrdinalIgnoreCase) ||
                    fileName.Equals("README", StringComparison.OrdinalIgnoreCase))
                {
                    startupReadmeAttempted = true;
                    Open(filePath);
                    return;
                }
            }
        }
        catch
        {
            // Best-effort startup README detection.
        }
    }

    private void ToggleDirectory(string path)
    {
        var currentExpanded = expanded.Peek();
        if (currentExpanded.ContainsKey(path))
        {
            var collapsed = new Dictionary<string, Entry[]>(currentExpanded, Documents.PathComparer);
            collapsed.Remove(path);
            expanded.Value = collapsed;
            return;
        }
        Run(() => Task.Run(() => WorkspaceFiles.Children(path)), entries =>
        {
            var latest = new Dictionary<string, Entry[]>(expanded.Peek(), Documents.PathComparer)
            {
                [path] = entries,
            };
            expanded.Value = latest;
        });
    }

    private void Search(string input)
    {
        search?.Cancel();
        search?.Dispose();
        search = null;
        query.Value = input;
        matches.Value = [];
        var term = input.Trim();
        searching.Value = term.Length > 0;
        if (term.Length == 0) return;
        search = new CancellationTokenSource();
        _ = FindAsync(folder.Peek(), term, search.Token);
    }

    private async Task FindAsync(string root, string term, CancellationToken token)
    {
        try
        {
            await Task.Delay(150, token).ConfigureAwait(false);
            var results = await Task.Run(() => WorkspaceFiles.Find(root, term, token), token).ConfigureAwait(false);
            Post(() =>
            {
                if (token.IsCancellationRequested) return;
                matches.Value = results;
                searching.Value = false;
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Post(() =>
            {
                if (token.IsCancellationRequested) return;
                error.Value = ex.Message;
                searching.Value = false;
            });
        }
    }

    private string FolderName => Path.GetFileName(folder.Value) is { Length: > 0 } name ? name : folder.Value;

    private void CollapseAllExplorerDirectoriesOnUi()
    {
        var root = folder.Peek();
        if (string.IsNullOrEmpty(root))
            return;

        var currentExpanded = expanded.Peek();
        if (currentExpanded.TryGetValue(root, out var rootChildren))
        {
            expanded.Value = new(Documents.PathComparer) { [root] = rootChildren };
        }
        else
        {
            expanded.Value = new(Documents.PathComparer);
        }
    }

    private Dictionary<string, FolderGitStatus>? GetFolderGitStatusMapOnUi()
    {
        var scmStatus = gitStatus.Value;
        if (!scmStatus.IsRepository || !scmStatus.HasChanges)
            return null;

        var wsRoot = folder.Peek();
        if (ReferenceEquals(cachedFolderGitSnapshot, scmStatus) &&
            string.Equals(cachedFolderGitWorkspaceRoot, wsRoot, StringComparison.Ordinal))
        {
            return cachedFolderGitStatuses;
        }

        string wsRootFull = string.Empty;
        string wsRootReal = string.Empty;
        if (!string.IsNullOrWhiteSpace(wsRoot))
        {
            try
            {
                wsRootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(wsRoot));
                wsRootReal = Path.TrimEndingDirectorySeparator(LanguageServerConfigParser.NormalizePathWithRealTarget(wsRoot));
            }
            catch
            {
                wsRootFull = string.Empty;
                wsRootReal = string.Empty;
            }
        }

        bool hasSymlinkedWorkspaceRoot = !string.IsNullOrEmpty(wsRootFull) &&
            !string.IsNullOrEmpty(wsRootReal) &&
            !FolderGitPathComparer.Equals(wsRootFull, wsRootReal);

        var map = new Dictionary<string, FolderGitStatus>(FolderGitPathComparer);
        var lookup = map.GetAlternateLookup<ReadOnlySpan<char>>();
        Accumulate(lookup, scmStatus.UntrackedFiles, FolderGitStatus.Untracked, wsRootFull, wsRootReal, hasSymlinkedWorkspaceRoot);
        Accumulate(lookup, scmStatus.StagedChanges, FolderGitStatus.Modified, wsRootFull, wsRootReal, hasSymlinkedWorkspaceRoot);
        Accumulate(lookup, scmStatus.WorkingTreeChanges, FolderGitStatus.Modified, wsRootFull, wsRootReal, hasSymlinkedWorkspaceRoot);
        Accumulate(lookup, scmStatus.MergeConflicts, FolderGitStatus.Conflict, wsRootFull, wsRootReal, hasSymlinkedWorkspaceRoot);

        cachedFolderGitSnapshot = scmStatus;
        cachedFolderGitWorkspaceRoot = wsRoot;
        cachedFolderGitStatuses = map;
        return map;

        static void Accumulate(
            Dictionary<string, FolderGitStatus>.AlternateLookup<ReadOnlySpan<char>> accLookup,
            IReadOnlyList<GitFileChange> changes,
            FolderGitStatus status,
            string wsRootFull,
            string wsRootReal,
            bool hasSymlinkedWorkspaceRoot)
        {
            var cmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            for (int i = 0; i < changes.Count; i++)
            {
                var fullPath = changes[i].FullPath;
                if (string.IsNullOrWhiteSpace(fullPath))
                    continue;

                // Pre-key by GetFullPath so TreeCore performs 0 syscalls per folder row.
                string logicalFull;
                try { logicalFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullPath)); }
                catch { logicalFull = Path.TrimEndingDirectorySeparator(fullPath); }
                AccumulateAncestors(accLookup, logicalFull.AsSpan(), status);

                // Also pre-key by real resolved path (and workspace-prefixed alias when e.g. /var -> /private/var).
                var realFull = Path.TrimEndingDirectorySeparator(LanguageServerConfigParser.NormalizePathWithRealTarget(fullPath));
                if (!string.Equals(realFull, logicalFull, cmp))
                    AccumulateAncestors(accLookup, realFull.AsSpan(), status);

                if (hasSymlinkedWorkspaceRoot &&
                    realFull.Length > wsRootReal.Length &&
                    realFull.AsSpan().StartsWith(wsRootReal.AsSpan(), cmp) &&
                    (realFull[wsRootReal.Length] == '/' || realFull[wsRootReal.Length] == '\\'))
                {
                    var aliased = string.Concat(wsRootFull, realFull.AsSpan(wsRootReal.Length));
                    AccumulateAncestors(accLookup, aliased.AsSpan(), status);
                }
            }
        }

        static void AccumulateAncestors(
            Dictionary<string, FolderGitStatus>.AlternateLookup<ReadOnlySpan<char>> accLookup,
            ReadOnlySpan<char> currentSpan,
            FolderGitStatus status)
        {
            while (true)
            {
                int sep = currentSpan.LastIndexOfAny(DirectorySeparators);
                if (sep <= 0 || (sep == 2 && currentSpan[1] == ':'))
                    return;

                ReadOnlySpan<char> dirSpan = Path.TrimEndingDirectorySeparator(currentSpan[..sep]);
                if (dirSpan.IsEmpty)
                    return;

                if (accLookup.TryGetValue(dirSpan, out var existing))
                {
                    if (existing >= status)
                        return;
                    accLookup[dirSpan] = status;
                }
                else
                {
                    accLookup[dirSpan] = status;
                }

                currentSpan = dirSpan;
            }
        }
    }

    private static void AppendExplorerIndentGuides(NodeList children, int guideCount)
    {
        for (int level = 0; level < guideCount; level++)
        {
            var guide = new Div
            {
                Class = "wb-tree-indent-guide",
                Style = GetIndentGuideLeftStyle(level),
            };
            guide.Attributes["data-slot"] = "explorer-indent-guide";
            children.Add(guide);
        }
    }

    private ExplorerTreeRenderContext CreateExplorerRenderContextOnUi(HashSet<string>? filterVisiblePaths = null)
    {
        var expandedMap = expanded.Value;
        var allTabs = tabs.Value;
        var activeSession = current.Value?.Session;
        var wsRoot = folder.Value;
        var inlineRename = explorerInlineRename.Value;
        var inlineCreate = explorerInlineCreate.Value;
        var fileClipboard = explorerFileClipboard.Value;
        var dragTarget = explorerDragTargetFolder.Value;
        var folderGitStatuses = GetFolderGitStatusMapOnUi();
        var motionLevel = ArcThemeManager.MotionLevel;

        Dictionary<string, EditorTab>? tabsByPath = null;
        if (allTabs.Length > 4)
        {
            tabsByPath = new Dictionary<string, EditorTab>(allTabs.Length, Documents.PathComparer);
            for (int i = 0; i < allTabs.Length; i++)
            {
                var tab = allTabs[i];
                tabsByPath.TryAdd(tab.Document.Path, tab);
            }
        }

        return new ExplorerTreeRenderContext(
            expandedMap,
            allTabs,
            tabsByPath,
            activeSession,
            wsRoot,
            inlineRename,
            inlineCreate,
            fileClipboard,
            dragTarget,
            folderGitStatuses,
            motionLevel,
            filterVisiblePaths);
    }

    private Node FileRow(string path, int depth, EditorTab? changed = null, bool showPath = false, bool inheritedDimmed = false)
    {
        var allTabs = tabs.Value;
        var ctx = new ExplorerTreeRenderContext(
            expanded.Peek(),
            allTabs,
            tabsByPath: null,
            current.Value?.Session,
            folder.Value,
            explorerInlineRename.Value,
            inlineCreate: null,
            explorerFileClipboard.Value,
            dragTargetFolder: null,
            folderGitStatuses: null,
            ArcThemeManager.MotionLevel);
        return FileRowCore(path, depth, in ctx, changed, showPath, inheritedDimmed);
    }

    private Node FileRowCore(
        string path,
        int depth,
        in ExplorerTreeRenderContext ctx,
        EditorTab? changed = null,
        bool showPath = false,
        bool inheritedDimmed = false)
    {
        if (changed is null &&
            ctx.InlineRename is { } renameSession &&
            Documents.PathComparer.Equals(renameSession.TargetPath, path))
        {
            return new ExplorerInlineRenameBar(this, renameSession, depth) { Key = renameSession };
        }

        var name = Path.GetFileName(path);
        var tab = ctx.FindTabByPath(path);
        bool active = tab is not null && ReferenceEquals(tab.Session, ctx.ActiveSession);
        var label = showPath ? Path.GetRelativePath(ctx.WorkspaceRoot, path) : name;
        var visual = GetFileVisualStatusOnUi(path, tab);

        var labelClass = "wb-truncate";
        if (visual.ErrorCount > 0)
            labelClass += " wb-diag-error";
        else if (visual.WarningCount > 0)
            labelClass += " wb-diag-warning";
        else if (visual.GitStatusLetter == "C")
            labelClass += " wb-diag-error";
        else if (visual.GitStatusLetter == "U")
            labelClass += " wb-git-untracked";
        else if (visual.GitStatusLetter is "M" or "A" or "D" || tab?.Dirty.Value == true)
            labelClass += " wb-git-modified";

        var rowChildren = new NodeList();
        if (changed is null && !showPath && depth > 0)
            AppendExplorerIndentGuides(rowChildren, depth);
        rowChildren.Add(FileIcon(name));
        rowChildren.Add(new Text(label) { Class = labelClass });

        if (visual.ErrorCount > 0)
        {
            var errText = visual.ErrorCount > 9 ? "9+" : visual.ErrorCount.ToString(CultureInfo.InvariantCulture);
            var errBadge = new Text(errText) { Class = "wb-file-badge wb-diag-error" };
            errBadge.Attributes["data-slot"] = "explorer-file-badge";
            errBadge.Attributes["data-severity"] = "error";
            rowChildren.Add(errBadge);
        }
        else if (visual.WarningCount > 0)
        {
            var warnIcon = new Svg(ArcIcons.TriangleAlert)
            {
                Style = "width:12px;height:12px;flex-shrink:0;pointer-events:none;color:#cca700;",
            };
            var warnBadge = new Div
            {
                Class = "wb-file-badge wb-diag-warning",
                Children = [warnIcon],
            };
            warnBadge.Attributes["data-slot"] = "explorer-file-badge";
            warnBadge.Attributes["data-severity"] = "warning";
            warnBadge.Attributes["title"] = L("explorer.warningCount", visual.WarningCount);
            rowChildren.Add(warnBadge);
        }
        else if (!string.IsNullOrEmpty(visual.GitStatusLetter))
        {
            var gitClass = visual.GitStatusLetter switch
            {
                "C" => "wb-file-badge wb-diag-error",
                "U" => "wb-file-badge wb-git-untracked",
                _ => "wb-file-badge wb-git-modified",
            };
            var gitBadge = new Text(visual.GitStatusLetter) { Class = gitClass };
            gitBadge.Attributes["data-slot"] = "explorer-file-git-badge";
            rowChildren.Add(gitBadge);
        }
        else if (tab?.Dirty.Value == true)
        {
            rowChildren.Add(new Text("M") { Class = "wb-file-badge wb-git-modified" });
        }

        var rowClass = active
            ? (inheritedDimmed ? "wb-button wb-file wb-current wb-explorer-dimmed" : "wb-button wb-file wb-current")
            : (inheritedDimmed ? "wb-button wb-file wb-explorer-dimmed" : "wb-button wb-file");

        var isCut = ctx.FileClipboard is { IsCut: true } clip &&
            Documents.PathComparer.Equals(clip.FullPath, path);

        var capturedPath = path;
        var capturedChanged = changed;
        var row = new Button
        {
            Key = path,
            Class = rowClass,
            Style = GetFileRowStyle(depth, isCut),
            OnClick = e =>
            {
                if (capturedChanged is null)
                    OnExplorerFileRowActivatedOnUi(capturedPath, e);
                else
                    Compare(capturedChanged);
            },
            Children = rowChildren,
        };
        row.Attributes["type"] = "button";
        row.Attributes["title"] = path;
        row.Attributes["aria-label"] = path;

        if (changed is null)
        {
            row.Attributes["data-slot"] = "explorer-file-row";
            row.Attributes["data-path"] = path;
            if (inheritedDimmed)
                row.Attributes["data-dimmed"] = "true";

            row.OnPointerDown = e =>
            {
                if (e.Button == PointerButtons.Right)
                {
                    e.PreventDefault();
                    e.StopPropagation();
                    pendingExplorerMiddleClickPath = null;
                    OpenExplorerContextMenuOnUi(
                        targetPath: capturedPath,
                        isDirectory: false,
                        isWorkspaceRoot: false,
                        isEmptyArea: false,
                        anchor: e.Position);
                    return;
                }

                if (e.Button == PointerButtons.Middle)
                {
                    e.PreventDefault();
                    e.StopPropagation();
                    pendingExplorerMiddleClickPath = capturedPath;
                    return;
                }

                if (e.Button == PointerButtons.Left)
                {
                    pendingExplorerMiddleClickPath = null;
                    BeginExplorerDragOnUi(capturedPath, isDirectory: false, e);
                }
            };
            row.OnPointerMove = MoveExplorerDragOnUi;
            row.OnPointerUp = e =>
            {
                if (e.Button == PointerButtons.Middle)
                {
                    e.PreventDefault();
                    e.StopPropagation();
                    var pending = pendingExplorerMiddleClickPath;
                    pendingExplorerMiddleClickPath = null;
                    if (pending is not null && Documents.PathComparer.Equals(pending, capturedPath))
                        OnExplorerFileRowMiddleClickedOnUi(capturedPath);
                    return;
                }
                EndExplorerDragOnUi(e, cancel: false);
            };
            row.OnPointerCancel = e =>
            {
                if (e.Button == PointerButtons.Middle || pendingExplorerMiddleClickPath is not null)
                    pendingExplorerMiddleClickPath = null;
                EndExplorerDragOnUi(e, cancel: true);
            };
        }

        return row;
    }

    private void Tree(
        NodeList rows,
        string path,
        int depth,
        Dictionary<string, FolderGitStatus>? folderGitStatuses = null,
        bool inheritedDimmed = false,
        string? rootDisplayNameOverride = null,
        bool isMultiRoot = false,
        HashSet<string>? filterVisiblePaths = null)
    {
        var ctx = CreateExplorerRenderContextOnUi(filterVisiblePaths);
        if (folderGitStatuses is not null && ctx.FolderGitStatuses is null)
        {
            ctx = new ExplorerTreeRenderContext(
                ctx.ExpandedMap,
                ctx.AllTabs,
                ctx.TabsByPath,
                ctx.ActiveSession,
                ctx.WorkspaceRoot,
                ctx.InlineRename,
                ctx.InlineCreate,
                ctx.FileClipboard,
                ctx.DragTargetFolder,
                folderGitStatuses,
                ctx.MotionLevel,
                filterVisiblePaths);
        }
        TreeCore(rows, path, depth, in ctx, inheritedDimmed, rootDisplayNameOverride, isMultiRoot);
    }

    private void TreeCore(
        NodeList rows,
        string path,
        int depth,
        in ExplorerTreeRenderContext ctx,
        bool inheritedDimmed,
        string? rootDisplayNameOverride = null,
        bool isMultiRoot = false)
    {
        var open = ctx.ExpandedMap.TryGetValue(path, out var children);
        var chevron = new Svg(ArcIcons.ChevronRight)
        {
            Style = WorkbenchMotion.ChevronStyle(open, 14, ctx.MotionLevel),
        };
        bool currentDimmed = inheritedDimmed;

        if (depth == 0)
        {
            // Keep original folder casing (e.g. "ArcGallery") matching modern VS Code Explorer.
            var capturedRootPath = path;
            var rootActions = new NodeList();
            var inlineCreateRows = new NodeList();
            if (!isMultiRoot)
            {
                AppendExplorerCreationToolsOnUi(rootActions, inlineCreateRows);
            }
            else
            {
                var newFileBtn = ActionButton(
                    L("explorer.createFile"),
                    "wb-tool",
                    () => StartInlineExplorerCreateOnUi(isFolder: false, targetDirectory: capturedRootPath),
                    Glyph(ArcIcons.FilePlus, 14));
                newFileBtn.Attributes["data-slot"] = "explorer-root-new-file";
                rootActions.Add(newFileBtn);

                var newFolderBtn = ActionButton(
                    L("explorer.createFolder"),
                    "wb-tool",
                    () => StartInlineExplorerCreateOnUi(isFolder: true, targetDirectory: capturedRootPath),
                    Glyph(ArcIcons.Folder, 14));
                newFolderBtn.Attributes["data-slot"] = "explorer-root-new-folder";
                rootActions.Add(newFolderBtn);

                if (ctx.InlineCreate is { TargetDirectory: { } rootTargetDir } rootCreateSession &&
                    Documents.PathComparer.Equals(rootTargetDir, capturedRootPath))
                {
                    inlineCreateRows.Add(new ExplorerInlineCreateBar(this, rootCreateSession) { Key = rootCreateSession });
                }
            }

            var refreshBtn = ActionButton(
                L("explorer.refresh"),
                "wb-tool",
                TriggerRefreshAllWorkspaceRootsOnUi,
                Glyph(ArcIcons.RefreshCw, 14));
            refreshBtn.Attributes["data-slot"] = "explorer-refresh";
            rootActions.Add(new Tooltip
            {
                Key = "explorer-refresh:" + path,
                Content = L("explorer.refreshExplorer"),
                Side = AwAUI.Controls.Primitives.Side.Bottom,
                Children = [refreshBtn],
            });

            var collapseAllBtn = ActionButton(
                L("explorer.collapseAll"),
                "wb-tool",
                CollapseAllExplorerDirectoriesOnUi,
                Glyph(ArcIcons.ChevronsDownUp, 14));
            collapseAllBtn.Attributes["data-slot"] = "explorer-collapse-all";
            rootActions.Add(new Tooltip
            {
                Key = "explorer-collapse:" + path,
                Content = L("explorer.collapseFolders"),
                Side = AwAUI.Controls.Primitives.Side.Bottom,
                Children = [collapseAllBtn],
            });

            if (isMultiRoot)
            {
                var removeRootBtn = ActionButton(
                    L("explorer.removeFolder"),
                    "wb-tool",
                    () => RemoveFolderFromWorkspaceOnUi(capturedRootPath),
                    Glyph(ArcIcons.X, 13));
                removeRootBtn.Attributes["data-slot"] = "explorer-remove-root";
                removeRootBtn.Attributes["data-path"] = capturedRootPath;
                rootActions.Add(new Tooltip
                {
                    Key = "explorer-remove-root:" + path,
                    Content = L("explorer.removeFolder"),
                    Side = AwAUI.Controls.Primitives.Side.Bottom,
                    Children = [removeRootBtn],
                });
            }

            var displayLabel = !string.IsNullOrWhiteSpace(rootDisplayNameOverride)
                ? rootDisplayNameOverride!
                : FolderName;
            var rootToggle = ActionButton(
                path,
                "wb-folder wb-folder-root-toggle",
                () => ToggleDirectory(capturedRootPath),
                chevron,
                new Text(displayLabel) { Class = "wb-truncate" });
            rootToggle.Attributes["data-slot"] = "explorer-root-toggle";
            rootToggle.Attributes["aria-expanded"] = open ? "true" : "false";

            bool isRootDropTarget = ctx.DragTargetFolder is not null &&
                Documents.PathComparer.Equals(ctx.DragTargetFolder, path);

            var rootClass = isMultiRoot
                ? (isRootDropTarget ? "wb-folder-root-row wb-explorer-multi-root-row wb-explorer-drop-target" : "wb-folder-root-row wb-explorer-multi-root-row")
                : (isRootDropTarget ? "wb-folder-root-row wb-explorer-drop-target" : "wb-folder-root-row");

            var rootRow = new Div
            {
                Key = "root:" + path,
                Ref = GetOrCreateExplorerDropTargetRefOnUi(path),
                Class = rootClass,
                OnPointerDown = e =>
                {
                    if (e.Button != PointerButtons.Right)
                        return;
                    e.PreventDefault();
                    e.StopPropagation();
                    OpenExplorerContextMenuOnUi(
                        targetPath: capturedRootPath,
                        isDirectory: true,
                        isWorkspaceRoot: true,
                        isEmptyArea: false,
                        anchor: e.Position);
                },
                Children =
                [
                    rootToggle,
                    new Div { Class = "wb-folder-root-actions", Children = rootActions },
                ],
            };
            rootRow.Attributes["data-slot"] = "explorer-root-row";
            rootRow.Attributes["data-path"] = path;
            if (isMultiRoot)
                rootRow.Attributes["data-multi-root"] = "true";
            if (isRootDropTarget)
                rootRow.Attributes["data-drop-target"] = "true";
            rows.Add(rootRow);

            for (int i = 0; i < inlineCreateRows.Count; i++)
                rows.Add(inlineCreateRows[i]);
        }
        else if (ctx.InlineRename is { } renameSession &&
                 Documents.PathComparer.Equals(renameSession.TargetPath, path))
        {
            rows.Add(new ExplorerInlineRenameBar(this, renameSession, depth) { Key = renameSession });
        }
        else
        {
            var labelSpan = Path.GetFileName(path.AsSpan());
            currentDimmed = inheritedDimmed || DimmedExplorerFolderNamesLookup.Contains(labelSpan);
            var label = Path.GetFileName(path);

            var folderGitStatus = FolderGitStatus.None;
            if (ctx.FolderGitStatuses is not null)
            {
                var folderKeySpan = Path.TrimEndingDirectorySeparator(path.AsSpan());
                var gitLookup = ctx.FolderGitStatuses.GetAlternateLookup<ReadOnlySpan<char>>();
                gitLookup.TryGetValue(folderKeySpan, out folderGitStatus);
            }

            var labelClass = folderGitStatus switch
            {
                FolderGitStatus.Conflict => "wb-truncate wb-diag-error",
                FolderGitStatus.Modified => "wb-truncate wb-git-modified",
                FolderGitStatus.Untracked => "wb-truncate wb-git-untracked",
                _ => "wb-truncate",
            };

            var rowChildren = new NodeList();
            if (depth > 1)
                AppendExplorerIndentGuides(rowChildren, depth - 1);
            rowChildren.Add(chevron);
            rowChildren.Add(new Text(label) { Class = labelClass });

            string? gitStatusAttr = null;
            if (folderGitStatus != FolderGitStatus.None)
            {
                var (dotClass, statusName, dotTitle) = folderGitStatus switch
                {
                    FolderGitStatus.Conflict => ("wb-explorer-folder-git-dot wb-explorer-folder-git-dot-conflict", "conflict", L("explorer.gitConflict")),
                    FolderGitStatus.Modified => ("wb-explorer-folder-git-dot wb-explorer-folder-git-dot-modified", "modified", L("explorer.gitModified")),
                    _ => ("wb-explorer-folder-git-dot wb-explorer-folder-git-dot-untracked", "untracked", L("explorer.gitUntracked")),
                };
                gitStatusAttr = statusName;
                var dot = new Div { Class = dotClass };
                dot.Attributes["data-slot"] = "explorer-folder-git-dot";
                dot.Attributes["data-git-status"] = statusName;
                dot.Attributes["title"] = dotTitle;
                rowChildren.Add(dot);
            }

            bool isDropTarget = ctx.DragTargetFolder is not null &&
                Documents.PathComparer.Equals(ctx.DragTargetFolder, path);
            var rowClass = (currentDimmed, isDropTarget) switch
            {
                (true, true) => "wb-button wb-file wb-dir-row wb-explorer-dimmed wb-explorer-drop-target",
                (true, false) => "wb-button wb-file wb-dir-row wb-explorer-dimmed",
                (false, true) => "wb-button wb-file wb-dir-row wb-explorer-drop-target",
                (false, false) => "wb-button wb-file wb-dir-row",
            };

            var isCut = ctx.FileClipboard is { IsCut: true } clip &&
                Documents.PathComparer.Equals(clip.FullPath, path);

            var capturedDirPath = path;
            var row = new Button
            {
                Key = path,
                Ref = GetOrCreateExplorerDropTargetRefOnUi(path),
                Class = rowClass,
                Style = GetFolderRowStyle(depth, isCut),
                OnClick = _ => OnExplorerFolderRowActivatedOnUi(capturedDirPath),
                Children = rowChildren,
            };
            row.Attributes["type"] = "button";
            row.Attributes["title"] = path;
            row.Attributes["aria-label"] = path;
            row.Attributes["aria-expanded"] = open ? "true" : "false";
            row.Attributes["data-slot"] = "explorer-folder-row";
            row.Attributes["data-path"] = path;
            if (currentDimmed)
                row.Attributes["data-dimmed"] = "true";
            if (isDropTarget)
                row.Attributes["data-drop-target"] = "true";
            if (gitStatusAttr is not null)
                row.Attributes["data-git-status"] = gitStatusAttr;

            row.OnPointerDown = e =>
            {
                if (e.Button == PointerButtons.Right)
                {
                    e.PreventDefault();
                    e.StopPropagation();
                    OpenExplorerContextMenuOnUi(
                        targetPath: capturedDirPath,
                        isDirectory: true,
                        isWorkspaceRoot: false,
                        isEmptyArea: false,
                        anchor: e.Position);
                    return;
                }

                if (e.Button == PointerButtons.Left)
                    BeginExplorerDragOnUi(capturedDirPath, isDirectory: true, e);
            };
            row.OnPointerMove = MoveExplorerDragOnUi;
            row.OnPointerUp = e => EndExplorerDragOnUi(e, cancel: false);
            row.OnPointerCancel = e => EndExplorerDragOnUi(e, cancel: true);
            rows.Add(row);
        }

        if (children is null) return;
        if (depth > 0 &&
            ctx.InlineCreate is { TargetDirectory: { } targetDir } createSession &&
            Documents.PathComparer.Equals(targetDir, path))
        {
            var nestedWrap = new Div
            {
                Key = createSession,
                Style = string.Create(CultureInfo.InvariantCulture, $"padding-left:{Math.Clamp(10 * depth, 8, 72)}px;"),
                OnPointerDown = e => e.StopPropagation(),
                Children = [new ExplorerInlineCreateBar(this, createSession) { Key = createSession }],
            };
            nestedWrap.Attributes["data-slot"] = "explorer-inline-create-subfolder-host";
            nestedWrap.Attributes["data-target-dir"] = targetDir;
            rows.Add(nestedWrap);
        }

        var filterVisible = ctx.FilterVisiblePaths;
        for (int i = 0; i < children.Length; i++)
        {
            var child = children[i];
            if (filterVisible is not null && !filterVisible.Contains(child.Path))
                continue;

            if (child.IsDirectory)
                TreeCore(rows, child.Path, depth + 1, in ctx, currentDimmed);
            else
                rows.Add(FileRowCore(child.Path, depth, in ctx, inheritedDimmed: currentDimmed));
        }
    }

    private static bool CollectExplorerFilterVisiblePaths(
        string dirPath,
        int depth,
        Dictionary<string, Entry[]> expandedMap,
        ReadOnlySpan<char> filterSpan,
        HashSet<string> visiblePaths,
        ref int matchCount)
    {
        bool selfMatches = depth > 0 &&
            Path.GetFileName(dirPath.AsSpan()).Contains(filterSpan, StringComparison.OrdinalIgnoreCase);
        if (selfMatches)
            matchCount++;

        bool anyChildVisible = false;
        if (expandedMap.TryGetValue(dirPath, out var children) && children is not null)
        {
            for (int i = 0; i < children.Length; i++)
            {
                var child = children[i];
                if (child.IsDirectory)
                {
                    if (CollectExplorerFilterVisiblePaths(child.Path, depth + 1, expandedMap, filterSpan, visiblePaths, ref matchCount))
                        anyChildVisible = true;
                }
                else if (Path.GetFileName(child.Path.AsSpan()).Contains(filterSpan, StringComparison.OrdinalIgnoreCase))
                {
                    visiblePaths.Add(child.Path);
                    matchCount++;
                    anyChildVisible = true;
                }
            }
        }

        if (selfMatches || anyChildVisible)
        {
            visiblePaths.Add(dirPath);
            return true;
        }

        return false;
    }

    private Node BuildExplorerFilterBarOnUi(string rawFilterText, bool hasActiveFilter, int matchCount)
    {
        var inputAttrs = new AttributeDictionary
        {
            ["data-slot"] = "explorer-filter-input",
            ["aria-label"] = L("explorer.filter"),
        };
        var input = new AwA.Arc.Input
        {
            Ref = explorerFilterInputRef,
            Size = ControlSize.Small,
            Value = rawFilterText,
            Placeholder = L("explorer.filterPlaceholder"),
            ValueChanged = SetExplorerFilterTextOnUi,
            Rest = inputAttrs,
        };

        var clearBtn = ActionButton(
            L("explorer.clearFilter"),
            "wb-tool",
            ClearExplorerFilterOnUi,
            Glyph(ArcIcons.X, 12));
        clearBtn.Style = "width:20px;height:20px;flex-shrink:0;";
        clearBtn.Attributes["data-slot"] = "explorer-filter-clear";

        var barChildren = new NodeList(4)
        {
            new Div { Style = "flex:1;min-width:0;", Children = [input] },
        };

        if (hasActiveFilter)
        {
            var countLabel = string.Create(CultureInfo.InvariantCulture, $"{matchCount}");
            var countBadge = new Div
            {
                Class = "wb-problem-count-badge",
                Style = matchCount == 0 ? "color:#f48771;flex-shrink:0;" : "flex-shrink:0;",
                Children = [new Text(countLabel)],
            };
            countBadge.Attributes["data-slot"] = "explorer-filter-count";
            countBadge.Attributes["data-match-count"] = countLabel;
            barChildren.Add(countBadge);
        }

        barChildren.Add(clearBtn);

        var bar = new Div
        {
            Key = "explorer-filter-bar",
            Class = "wb-explorer-filter-bar",
            Style = "display:flex;flex-direction:row;align-items:center;gap:4px;height:32px;min-height:32px;padding:3px 6px;flex-shrink:0;border-bottom:1px solid var(--wb-border);background:var(--wb-chrome);",
            OnPointerDown = e => e.StopPropagation(),
            OnKeyDownCapture = e =>
            {
                if (e.PhysicalKey == PhysicalKey.Escape)
                {
                    e.PreventDefault();
                    e.StopPropagation();
                    ClearExplorerFilterOnUi();
                }
            },
            Children = barChildren,
        };
        bar.Attributes["data-slot"] = "explorer-filter-bar";
        if (hasActiveFilter)
            bar.Attributes["data-match-count"] = matchCount.ToString(CultureInfo.InvariantCulture);
        return bar;
    }

    internal void OpenSearchSidebarFromCommandOnUi(bool expandReplace)
    {
        ClearCustomActivityContainerOnUi();
        bool alreadyOpen = sidebar.Peek() == View.Search;
        if (expandReplace && !workspaceSearchReplaceExpanded.Peek())
            workspaceSearchReplaceExpanded.Value = true;
        if (!alreadyOpen)
            sidebar.Value = View.Search;
        else
            FocusMountedSlotElementOnUi(expandReplace ? "search-replace-input" : "search-query-input");
    }

    internal void OpenSourceControlSidebarFromCommandOnUi()
    {
        ClearCustomActivityContainerOnUi();
        sidebar.Value = View.Changes;
        TriggerRefreshGitStatus();
    }

    internal void OpenDebugSidebarFromCommandOnUi()
    {
        ClearCustomActivityContainerOnUi();
        sidebar.Value = View.Debug;
    }

    internal void OpenSettingsSidebarFromCommandOnUi()
    {
        ClearCustomActivityContainerOnUi();
        sidebar.Value = View.Settings;
    }

    private void HandleExplorerBlankClickOnUi(PointerEvent e)
    {
        var press = explorerBlankPress;
        explorerBlankPress = null;
        if (e.Target != e.CurrentTarget || e.IsSynthetic || e.PointerType != PointerType.Mouse ||
            e.Button != PointerButtons.Left || e.Modifiers != KeyModifiers.None ||
            press is not { } down || down.PointerId != e.PointerId || !IsNearExplorerClick(down.Position, e.Position) ||
            IsInlineExplorerCreateOpen || IsInlineExplorerRenameOpen)
        {
            lastExplorerBlankClick = null;
            return;
        }

        long now = Environment.TickCount64;
        if (lastExplorerBlankClick is { } previous && now - previous.Tick <= ExplorerDoubleClickThresholdMs &&
            IsNearExplorerClick(previous.Position, e.Position))
        {
            lastExplorerBlankClick = null;
            StartInlineExplorerCreateOnUi(isFolder: false);
            return;
        }

        lastExplorerBlankClick = (now, e.Position);
    }

    private static bool IsNearExplorerClick(Point first, Point second)
    {
        double dx = first.X - second.X;
        double dy = first.Y - second.Y;
        return dx * dx + dy * dy <= ExplorerDragThresholdSquaredPx;
    }

    private (string Path, bool IsDirectory)? GetFocusedExplorerEntryOnUi()
    {
        var row = Root?.FocusManager.FocusedElement;
        var slot = row?.GetAttribute("data-slot");
        if (slot is not ("explorer-file-row" or "explorer-folder-row") ||
            row?.GetAttribute("data-path") is not { Length: > 0 } path)
            return null;
        return (path, slot == "explorer-folder-row");
    }

    internal void RunFocusedExplorerActionOnUi(string action)
    {
        if (IsExplorerOrTabContextMenuOpen || GetFocusedExplorerEntryOnUi() is not { } entry)
            return;

        switch (action)
        {
            case "rename":
                StartInlineExplorerRenameOnUi(entry.Path);
                break;
            case "delete":
                Tasks.Run(DiagnosticCategories.Workspace, "explorer.confirmDelete", async ct =>
                {
                    var pick = await ShowQuickPickAsync(
                        new ExtensionQuickPickOptions(
                            Title: L("explorer.deletePermanentTitle", Path.GetFileName(entry.Path)),
                            PlaceHolder: L("explorer.deleteWarning")),
                        Task.FromResult<IReadOnlyList<ExtensionQuickPickItem>>(
                            [new(0, L("explorer.cancel")), new(1, L("explorer.deletePermanent"), Detail: entry.Path)]),
                        ct).ConfigureAwait(false);
                    if (pick.Accepted && pick.SelectedHandle == 1)
                        await InvokeOnUiAsync(() =>
                        {
                            TriggerDeleteWorkspaceEntryOnUi(entry.Path, entry.IsDirectory);
                            return true;
                        }, ct).ConfigureAwait(false);
                }, epoch: WindowEpoch);
                break;
            case "cut":
            case "copy":
                SetExplorerFileClipboardOnUi(entry.Path, isCut: action == "cut");
                break;
            case "paste" when HasExplorerFileClipboard:
                if ((entry.IsDirectory ? entry.Path : Path.GetDirectoryName(entry.Path)) is { } directory)
                    TriggerPasteExplorerFileClipboardOnUi(directory);
                break;
        }
    }

    internal void StartExplorerNewFileFromCommandOnUi()
    {
        ClearCustomActivityContainerOnUi();
        sidebar.Value = View.Files;
        StartInlineExplorerCreateOnUi(isFolder: false);
    }

    internal void StartExplorerNewFolderFromCommandOnUi()
    {
        ClearCustomActivityContainerOnUi();
        sidebar.Value = View.Files;
        StartInlineExplorerCreateOnUi(isFolder: true);
    }

    private void FocusMountedSlotElementOnUi(string slotName)
    {
        if (Root?.RootElement is not { } root)
            return;

        var target = FindFirstBySlot(root, slotName);
        target?.Focus();

        static Element? FindFirstBySlot(Element node, string slot)
        {
            if (string.Equals(node.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
                return node;
            foreach (var child in node.Children)
            {
                if (FindFirstBySlot(child, slot) is { } found)
                    return found;
            }
            return null;
        }
    }

    private Node Sidebar()
    {
        if (TryBuildCustomActivityContainerSidebarOnUi() is { } customSidebar)
            return customSidebar;

        if (sidebar.Value is not { } view) return new Div { Class = "wb-hidden" };
        var label = view switch
        {
            View.Files => L("explorer.title"),
            View.Changes => L("workbench.scm"),
            View.Search => L("workbench.search"),
            View.Debug => L("workbench.debug"),
            View.Testing => L("workbench.testing"),
            View.Extensions => ParseExtensionSearchQuery(OpenVsxSearchQueryState.Value).Mode == ExtensionSidebarFilterMode.MarketplaceSearch
                ? L("workbench.extensionStore")
                : L("workbench.extensions"),
            _ => L("settings.title"),
        };
        var body = new NodeList();
        var heading = new NodeList { new Text(label), new Div { Class = "wb-fill" } };
        Node content;
        switch (view)
        {
            case View.Files:
            {
                var mountedRoots = workspaceRoots.Value;
                var filterOpen = explorerFilterOpen.Value;
                var rawFilter = explorerFilterText.Value;
                var filterSpan = rawFilter.AsSpan().Trim();
                bool hasActiveFilter = !filterSpan.IsEmpty;
                bool hasOpenWorkspace = mountedRoots.Count > 1 || folder.Value.Length > 0;

                if (hasOpenWorkspace)
                {
                    var filterToggleBtn = ActionButton(
                        filterOpen ? L("explorer.closeFilter") : L("explorer.toggleFilter"),
                        "wb-tool",
                        ToggleExplorerFilterOnUi,
                        Glyph(hasActiveFilter ? ArcIcons.FilterX : ArcIcons.Filter, 14));
                    filterToggleBtn.Attributes["data-slot"] = "explorer-filter-toggle";
                    filterToggleBtn.Attributes["aria-pressed"] = filterOpen ? "true" : "false";
                    if (filterOpen || hasActiveFilter)
                        filterToggleBtn.Style = "color:var(--wb-accent);";
                    heading.Add(new Tooltip
                    {
                        Key = "explorer-filter-toggle-tip",
                        Content = filterOpen ? L("explorer.closeFilter") : L("explorer.toggleFilter"),
                        Side = AwAUI.Controls.Primitives.Side.Bottom,
                        Children = [filterToggleBtn],
                    });
                }

                HashSet<string>? filterVisiblePaths = null;
                int filterMatchCount = 0;
                if (hasActiveFilter && hasOpenWorkspace)
                {
                    filterVisiblePaths = [with(Documents.PathComparer)];
                    var expandedSnapshot = expanded.Value;
                    if (mountedRoots.Count > 1)
                    {
                        for (int r = 0; r < mountedRoots.Count; r++)
                        {
                            CollectExplorerFilterVisiblePaths(
                                mountedRoots[r].FullPath,
                                depth: 0,
                                expandedSnapshot,
                                filterSpan,
                                filterVisiblePaths,
                                ref filterMatchCount);
                        }
                    }
                    else if (folder.Value.Length > 0)
                    {
                        CollectExplorerFilterVisiblePaths(
                            folder.Value,
                            depth: 0,
                            expandedSnapshot,
                            filterSpan,
                            filterVisiblePaths,
                            ref filterMatchCount);
                    }
                }

                Node? explorerFilterBar = (filterOpen || hasActiveFilter) && hasOpenWorkspace
                    ? BuildExplorerFilterBarOnUi(rawFilter, hasActiveFilter, filterMatchCount)
                    : null;

                if (mountedRoots.Count > 1)
                {
                    for (int r = 0; r < mountedRoots.Count; r++)
                    {
                        Tree(
                            body,
                            mountedRoots[r].FullPath,
                            0,
                            rootDisplayNameOverride: mountedRoots[r].DisplayName,
                            isMultiRoot: true,
                            filterVisiblePaths: filterVisiblePaths);
                    }
                }
                else if (folder.Value.Length > 0)
                {
                    Tree(body, folder.Value, 0, filterVisiblePaths: filterVisiblePaths);
                }
                else
                {
                    heading.Add(Tool(L("explorer.openFile"), ArcIcons.File, () => Pick(false)));
                    heading.Add(Tool(L("explorer.openFolder"), ArcIcons.FolderOpen, () => Pick(true)));
                    body.Add(new Text(L("explorer.noFolder")) { Class = "wb-hint" });
                }

                if (hasActiveFilter && hasOpenWorkspace && filterMatchCount == 0)
                {
                    var emptyFilterHint = new Text(L("explorer.noMatch"))
                    {
                        Class = "wb-hint",
                    };
                    emptyFilterHint.Attributes["data-slot"] = "explorer-filter-empty";
                    body.Add(emptyFilterHint);
                }
                var explorerFilesBox = new Div
                {
                    Class = "wb-tree wb-explorer-files",
                    OnClick = hasOpenWorkspace ? HandleExplorerBlankClickOnUi : null,
                    OnPointerDownCapture = e =>
                    {
                        if (hasOpenWorkspace && e.Target == e.CurrentTarget && e.Button == PointerButtons.Left &&
                            e.PointerType == PointerType.Mouse && e.Modifiers == KeyModifiers.None)
                            explorerBlankPress = (e.PointerId, e.Position);
                        else
                        {
                            explorerBlankPress = null;
                            lastExplorerBlankClick = null;
                        }
                    },
                    OnPointerUpCapture = e =>
                    {
                        if (e.Target != e.CurrentTarget)
                            explorerBlankPress = null;
                    },
                    OnPointerDown = e =>
                    {
                        if (e.Button != PointerButtons.Right)
                            return;
                        e.PreventDefault();
                        e.StopPropagation();
                        OpenExplorerContextMenuOnUi(
                            targetPath: folder.Peek(),
                            isDirectory: true,
                            isWorkspaceRoot: true,
                            isEmptyArea: true,
                            anchor: e.Position);
                    },
                    Children = body,
                };
                explorerFilesBox.Attributes["data-slot"] = "explorer-files-area";
                var explorerChildren = new NodeList
                {
                    BuildOpenEditorsSectionOnUi(),
                };
                if (explorerFilterBar is not null)
                    explorerChildren.Add(explorerFilterBar);
                explorerChildren.Add(explorerFilesBox);

                IReadOnlyList<ResolvedExtensionViewDescriptor> explorerExtensionViews =
                    GetContributedExplorerViewsOnUi();
                var accordionSections = new Dictionary<string, Node>(
                    explorerExtensionViews.Count + 2,
                    StringComparer.Ordinal)
                {
                    [ExplorerOutlineViewId] = BuildOutlineSectionOnUi(),
                    [ExplorerTimelineViewId] = BuildTimelineSectionOnUi(),
                };
                for (int i = 0; i < explorerExtensionViews.Count; i++)
                {
                    var descriptor = explorerExtensionViews[i];
                    accordionSections[GetExplorerExtensionViewId(descriptor.ViewId)] =
                        new ExplorerExtensionViewAccordion(this, descriptor, defaultExpanded: false, enableDrag: true)
                        {
                            Key = "explorer-ext-view:" + descriptor.ViewId,
                        };
                }

                var orderedAccordionViewIds = GetOrderedExplorerAccordionViewIdsOnUi(explorerExtensionViews);
                for (int i = 0; i < orderedAccordionViewIds.Length; i++)
                {
                    if (accordionSections.TryGetValue(orderedAccordionViewIds[i], out var section))
                        explorerChildren.Add(section);
                }
                var explorerViewStack = new Div
                {
                    Key = view,
                    Ref = explorerSplitRef,
                    Class = "wb-explorer-split wb-view-enter",
                    Children = explorerChildren,
                };
                explorerViewStack.Attributes["data-slot"] = "explorer-view-stack";
                content = explorerViewStack;
                break;
            }
            case View.Search:
                RenderSearchSidebarOnUi(heading, body);
                content = new Div { Key = view, Class = "wb-sidebar-body wb-view-enter", Children = body };
                break;
            case View.Changes:
                RenderSourceControlSidebarOnUi(heading, body);
                content = BuildSourceControlSidebarContentOnUi(body);
                break;
            case View.Debug:
                RenderDebugSidebarOnUi(heading, body);
                content = new Div { Key = view, Class = "wb-tree wb-view-enter", Children = body };
                break;
            case View.Testing:
                RenderTestingSidebarOnUi(heading, body);
                content = new Div
                {
                    Key = view,
                    Class = "wb-view-enter",
                    Style = "flex:1;min-height:0;display:flex;flex-direction:column;overflow:hidden;",
                    Children = body,
                };
                break;
            case View.Extensions:
                ExtensionsSidebar(heading, body);
                content = new Div { Key = view, Class = "wb-sidebar-body wb-view-enter", Children = body };
                break;
            default:
                RenderSettingsSidebarOnUi(heading, body);
                content = new Div { Key = view, Class = "wb-sidebar-body wb-view-enter", Children = body };
                break;
        }
        var sidebarChildren = new NodeList
        {
            new Div { Class = "wb-section", Children = heading },
            content,
        };
        if (RenderExplorerAndTabContextMenuOverlayFallbackForExplorerOnUi() is { } fallbackOverlay)
            sidebarChildren.Add(fallbackOverlay);

        double sidebarWidthPx = DefaultSidebarWidthPx;
        QuerySidebarWidthPxOnUi(ref sidebarWidthPx);

        var sidebarDiv = new Div { Class = "wb-sidebar", Children = sidebarChildren };
        if (Math.Abs(sidebarWidthPx - DefaultSidebarWidthPx) > 0.5)
            sidebarDiv.Style = string.Create(CultureInfo.InvariantCulture, $"width:{sidebarWidthPx:0.#}px;max-width:none;");
        return sidebarDiv;
    }

    private Node BuildOpenEditorsSectionOnUi()
    {
        var isExpanded = openEditorsExpanded.Value;
        var allGroups = groups.Value;
        var allTabs = tabs.Value;
        var activeTab = current.Value;
        var wsRoot = folder.Value;
        var motionLevel = ArcThemeManager.MotionLevel;

        List<EditorTab> orderedTabs = [with(capacity: allTabs.Length)];
        for (int g = 0; g < allGroups.Length; g++)
        {
            var group = allGroups[g];
            for (int t = 0; t < allTabs.Length; t++)
            {
                var candidate = allTabs[t];
                if (ReferenceEquals(candidate.Group, group) && !candidate.Session.IsDisposed)
                    orderedTabs.Add(candidate);
            }
        }

        // Count duplicate filenames so colliding names display a muted relative folder hint.
        var nameCounts = new Dictionary<string, int>(orderedTabs.Count, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < orderedTabs.Count; i++)
        {
            var displayName = GetTabDisplayTitleOnUi(orderedTabs[i]);
            ref int countRef = ref CollectionsMarshal.GetValueRefOrAddDefault(nameCounts, displayName, out _);
            countRef++;
        }

        var chevron = new Svg(ArcIcons.ChevronRight)
        {
            Style = WorkbenchMotion.ChevronStyle(isExpanded, 14, motionLevel),
        };

        var countText = orderedTabs.Count.ToString(CultureInfo.InvariantCulture);
        var countBadge = new Div
        {
            Class = "wb-problem-count-badge",
            Children = [new Text(countText)],
        };
        countBadge.Attributes["data-slot"] = "explorer-open-editors-count";

        var headerToggleBtn = new Button
        {
            Class = "wb-button wb-folder wb-outline-toggle",
            Style = "flex:1;min-width:0;height:22px;padding-left:4px;gap:4px;font-size:11px;font-weight:600;",
            OnClick = _ => openEditorsExpanded.Value = !openEditorsExpanded.Peek(),
            Children =
            [
                chevron,
                new Text(L("explorer.openEditors")) { Class = "wb-truncate" },
                countBadge,
            ],
        };
        headerToggleBtn.Attributes["type"] = "button";
        headerToggleBtn.Attributes["title"] = isExpanded ? L("explorer.collapseOpenEditors") : L("explorer.expandOpenEditors");
        headerToggleBtn.Attributes["aria-label"] = L("explorer.openEditors");
        headerToggleBtn.Attributes["aria-expanded"] = isExpanded ? "true" : "false";
        headerToggleBtn.Attributes["data-slot"] = "explorer-open-editors-header";

        var saveAllBtn = ActionButton(
            L("explorer.saveAll"),
            "wb-tool",
            SaveAllDirtyFromCommandOnUi,
            Glyph(ArcIcons.Download, 13));
        saveAllBtn.Style = "width:20px;height:20px;";
        saveAllBtn.Attributes["data-slot"] = "explorer-open-editors-save-all";

        var closeAllBtn = ActionButton(
            L("explorer.closeAll"),
            "wb-tool",
            CloseAllOpenEditorsOnUi,
            Glyph(ArcIcons.X, 13));
        closeAllBtn.Style = "width:20px;height:20px;";
        closeAllBtn.Attributes["data-slot"] = "explorer-open-editors-close-all";

        var header = new Div
        {
            Class = "wb-outline-header",
            Style = "display:flex;flex-direction:row;align-items:center;height:22px;flex-shrink:0;padding-right:4px;border-top:0;border-bottom:1px solid var(--wb-border);background:var(--wb-chrome);",
            Children =
            [
                headerToggleBtn,
                new Tooltip { Key = "open-editors-save-all", Content = L("explorer.saveAll"), Side = AwAUI.Controls.Primitives.Side.Bottom, Children = [saveAllBtn] },
                new Tooltip { Key = "open-editors-close-all", Content = L("explorer.closeAll"), Side = AwAUI.Controls.Primitives.Side.Bottom, Children = [closeAllBtn] },
            ],
        };

        var sectionChildren = new NodeList { header };

        if (isExpanded)
        {
            var listChildren = new NodeList();
            if (orderedTabs.Count == 0)
            {
                listChildren.Add(new Text(L("explorer.noOpenEditors"))
                {
                    Style = "padding:4px 16px 6px;font-size:11px;color:#8c8c8c;",
                });
            }
            else
            {
                for (int i = 0; i < orderedTabs.Count; i++)
                {
                    var tab = orderedTabs[i];
                    var capturedTab = tab;
                    var path = tab.Document.Path;
                    bool isVirtualExtensionTab = TryGetNonTextTabPayloadOnUi(tab, out var nonTextPayload) &&
                        nonTextPayload.Value is ExtensionWebview or ExtensionDiff;
                    var fileName = GetTabDisplayTitleOnUi(tab);
                    bool isActive = ReferenceEquals(activeTab, tab);
                    bool isDirty = tab.Dirty.Value;
                    var visual = isVirtualExtensionTab ? default : GetFileVisualStatusOnUi(path, tab);

                    var labelClass = "wb-truncate";
                    if (visual.ErrorCount > 0)
                        labelClass += " wb-diag-error";
                    else if (visual.WarningCount > 0)
                        labelClass += " wb-diag-warning";
                    else if (visual.GitStatusLetter == "C")
                        labelClass += " wb-diag-error";
                    else if (visual.GitStatusLetter == "U")
                        labelClass += " wb-git-untracked";
                    else if (visual.GitStatusLetter is "M" or "A" or "D" || isDirty)
                        labelClass += " wb-git-modified";

                    var contentNodes = new NodeList
                    {
                        GetTabIconOnUi(tab, fileName),
                        new Text(fileName) { Class = labelClass, Style = "flex-shrink:1;" },
                    };

                    if (!isVirtualExtensionTab && nameCounts.GetValueOrDefault(fileName) > 1)
                    {
                        var folderHint = FormatOpenEditorFolderHint(wsRoot, path);
                        if (!string.IsNullOrEmpty(folderHint))
                        {
                            contentNodes.Add(new Text(folderHint)
                            {
                                Class = "wb-truncate",
                                Style = "font-size:11px;color:#8c8c8c;margin-left:3px;flex-shrink:2;",
                            });
                        }
                    }

                    contentNodes.Add(new Div { Class = "wb-fill" });

                    if (isDirty)
                    {
                        var dirtyDot = new Text("●")
                        {
                            Style = "font-size:9px;color:#e2c08d;flex-shrink:0;margin-right:2px;",
                        };
                        dirtyDot.Attributes["data-slot"] = "explorer-open-editor-dirty";
                        dirtyDot.Attributes["title"] = L("explorer.unsavedChanges");
                        contentNodes.Add(dirtyDot);
                    }

                    var closeBtn = new Button
                    {
                        Class = "wb-button wb-close",
                        Style = "width:18px;height:18px;flex-shrink:0;",
                        OnClick = e =>
                        {
                            e.StopPropagation();
                            DispatchUiCommand("workbench.action.closeActiveEditor", CommandOrigin.Toolbar, CaptureTabTarget(capturedTab));
                        },
                        Children = [Glyph(ArcIcons.X, 12)],
                    };
                    closeBtn.Attributes["type"] = "button";
                    closeBtn.Attributes["title"] = L("explorer.closeEditor", fileName);
                    closeBtn.Attributes["aria-label"] = L("explorer.removeOpenEditor", fileName);
                    closeBtn.Attributes["data-slot"] = "explorer-open-editor-close";
                    closeBtn.Attributes["data-path"] = path;
                    closeBtn.Attributes["data-editor-id"] = tab.EditorId;
                    contentNodes.Add(closeBtn);

                    var row = new Div
                    {
                        Key = $"open-editor:{tab.EditorId}",
                        Class = isActive ? "wb-open-editor-row wb-current" : "wb-open-editor-row",
                        OnClick = _ => Activate(capturedTab),
                        OnPointerDown = e =>
                        {
                            if (e.Button != PointerButtons.Right)
                                return;
                            e.PreventDefault();
                            e.StopPropagation();
                            OpenTabContextMenuOnUi(capturedTab, e.Position);
                        },
                        Children = contentNodes,
                    };
                    row.Attributes["data-slot"] = "explorer-open-editor-row";
                    row.Attributes["data-path"] = path;
                    row.Attributes["data-editor-id"] = tab.EditorId;
                    row.Attributes["data-active"] = isActive ? "true" : "false";
                    row.Attributes["title"] = isVirtualExtensionTab ? fileName : path;
                    listChildren.Add(row);
                }
            }

            double? customOpenEditorsHeight = GetExplorerSectionBodyHeightOnUi(ExplorerOpenEditorsSectionId);
            string openEditorsListStyle = customOpenEditorsHeight is { } h
                ? FormattableString.Invariant($"display:flex;flex-direction:column;height:{h:0.#}px;min-height:56px;max-height:none;overflow-y:auto;overflow-x:hidden;padding:2px 0 4px;")
                : "display:flex;flex-direction:column;max-height:180px;overflow-y:auto;overflow-x:hidden;padding:2px 0 4px;";

            var list = new Div
            {
                Ref = GetExplorerSectionBodyRef(ExplorerOpenEditorsSectionId),
                Style = openEditorsListStyle,
                Children = listChildren,
            };
            list.Attributes["data-slot"] = "explorer-open-editors-list";
            sectionChildren.Add(list);
            sectionChildren.Add(BuildExplorerSectionSashOnUi(ExplorerOpenEditorsSectionId, growsDown: true));
        }

        var section = new Div
        {
            Key = "explorer-open-editors",
            Class = "wb-outline-section",
            Style = "border-bottom:1px solid var(--wb-border);",
            Children = sectionChildren,
        };
        section.Attributes["data-slot"] = "explorer-open-editors";
        section.Attributes["data-open-count"] = countText;
        return section;
    }

    private static string FormatOpenEditorFolderHint(string workspaceRoot, string filePath)
    {
        try
        {
            var dir = Path.GetDirectoryName(filePath);
            if (string.IsNullOrEmpty(dir))
                return string.Empty;

            if (!string.IsNullOrWhiteSpace(workspaceRoot))
            {
                var rel = Path.GetRelativePath(workspaceRoot, dir);
                if (!string.IsNullOrEmpty(rel) && rel != "." && !rel.StartsWith("..", StringComparison.Ordinal))
                    return rel.Replace('\\', '/');
            }

            return Path.GetFileName(dir);
        }
        catch
        {
            return string.Empty;
        }
    }
}

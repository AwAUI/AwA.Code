using System.Buffers;
using System.IO.Enumeration;
using System.Runtime.CompilerServices;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Unicode;
using AwA.Code.Core.Editing;
using Microsoft.Win32.SafeHandles;

namespace AwA.Code.Core.Search;

/// <summary>
/// Pure domain workspace full-text search engine with:
/// <list type="bullet">
///   <item>In-memory open document overlay precedence (dirty buffers replace disk matches without duplication);</item>
///   <item>Multi-root longest-prefix ownership without re-indexing nested roots;</item>
///   <item>Comma-separated include/exclude globs with early pruning of heavy build/cache directories;</item>
///   <item>Fast 4KB binary probe (NUL / UTF-32 / invalid UTF-8) and large-file skipping before streaming reads;</item>
///   <item>Low-allocation line-by-line streaming via <see cref="StreamReader"/> with bounded parallel file search;</item>
///   <item>Compiled per-query regexes with strict per-line catastrophic-backtracking timeouts;</item>
///   <item>1-based UTF-16 coordinates (surrogate-pair and CJK safe), preview windows, and regex group previews;</item>
///   <item>Streaming <c>onFileMatched</c> notifications, prompt cancellation, and explicit <c>IsTruncated</c> reporting.</item>
/// </list>
/// </summary>
public sealed class WorkspaceSearchService
{
    private const int BinaryProbeBytes = 4096;
    private const int StreamReaderBufferBytes = 16384;
    private const int WholeFileReadLimitBytes = 256 * 1024;
    private const int InitialWorkerReadBufferBytes = 64 * 1024;
    private const int MaxRegexTimeoutsPerSearch = 8;

    // Lower score = rarer in source code; used to choose optimal SIMD pre-filter anchor bytes (ripgrep-style).
    private static ReadOnlySpan<byte> AsciiCodeFrequency =>
    [
        // 0..31 control chars
        5, 5, 5, 5, 5, 5, 5, 5, 5, 160, 220, 5, 5, 180, 5, 5,
        5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5,
        // 32..47: ' ' ! " # $ % & ' ( ) * + , - . /
        255, 28, 100, 32, 24, 22, 38, 92, 145, 145, 72, 58, 130, 88, 142, 112,
        // 48..63: 0-9 : ; < = > ?
        95, 82, 74, 62, 54, 52, 48, 42, 44, 46, 110, 135, 68, 120, 70, 26,
        // 64..79: @ A-O (unused directly since lowercased, mirrored from lowercase)
        25, 210, 120, 160, 155, 240, 130, 125, 115, 205, 45, 90, 170, 135, 200, 195,
        // 80..95: P-Z [ \ ] ^ _
        140, 35, 190, 185, 220, 150, 110, 100, 60, 105, 35, 76, 44, 76, 20, 92,
        // 96..111: ` a-o
        34, 210, 120, 160, 155, 240, 130, 125, 115, 205, 45, 90, 170, 135, 200, 195,
        // 112..127: p-z { | } ~ DEL
        140, 35, 190, 185, 220, 150, 110, 100, 60, 105, 35, 96, 36, 96, 18, 5,
    ];

    private static readonly TimeSpan RegexMatchTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly SearchValues<char> LineBreakChars = SearchValues.Create("\r\n");
    private static readonly SearchValues<byte> LineBreakBytes = SearchValues.Create("\r\n"u8);
    private static readonly SearchValues<char> GlobMetaChars = SearchValues.Create("*?[]{}");
    private static readonly SearchValues<char> MultilineEscapeChars = SearchValues.Create("nrsWDvfxuc0pPAZz");
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly Encoding StrictUtf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);
    private static readonly Encoding StrictUtf16Le = new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true);
    private static readonly Encoding StrictUtf16Be = new UnicodeEncoding(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true);
    private static readonly byte[] Utf32BePreamble = [0x00, 0x00, 0xFE, 0xFF];

    private static readonly EnumerationOptions SingleDirectoryEnumerationOptions = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
        AttributesToSkip = FileAttributes.System,
        ReturnSpecialDirectories = false,
    };

    /// <summary>
    /// Heavy build/cache directories pruned early before recursing when default excludes or ignore files are active.
    /// </summary>
    private static readonly string[] HeavyBuildAndCacheDirectories =
    [
        ".git",
        "node_modules",
        "bin",
        "obj",
        ".vs",
        "TestResults",
        "artifacts",
        "__pycache__",
        ".venv",
    ];

    /// <summary>
    /// Extra default-excluded heavy directories beyond <see cref="SearchGlobFilter.DefaultExcludedDirectories"/>.
    /// </summary>
    private static readonly string[] ExtraDefaultExcludedDirectories =
    [
        "TestResults",
        "artifacts",
        "__pycache__",
        ".venv",
    ];

    public static WorkspaceSearchService Default { get; } = new();

    public Task<WorkspaceSearchResult> SearchAsync(
        IReadOnlyList<string> workspaceRoots,
        WorkspaceSearchQuery query,
        IReadOnlyDictionary<string, OpenDocumentSearchOverlay>? openDocuments = null,
        Action<WorkspaceSearchFileResult>? onFileMatched = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(workspaceRoots);
        ArgumentNullException.ThrowIfNull(query);
        cancellation.ThrowIfCancellationRequested();

        if (string.IsNullOrEmpty(query.Pattern))
        {
            return Task.FromResult(new WorkspaceSearchResult(
                QueryId: query.QueryId,
                WorkspaceEpoch: query.WorkspaceEpoch,
                Files: [],
                TotalMatchCount: 0,
                SearchedFileCount: 0,
                IsTruncated: false,
                InvalidPatternError: null,
                Query: query));
        }

        if (!TryCompilePattern(query, out var compiled, out var patternError))
        {
            return Task.FromResult(new WorkspaceSearchResult(
                QueryId: query.QueryId,
                WorkspaceEpoch: query.WorkspaceEpoch,
                Files: [],
                TotalMatchCount: 0,
                SearchedFileCount: 0,
                IsTruncated: false,
                InvalidPatternError: patternError,
                Query: query));
        }

        return Task.Run(
            () => ExecuteSearch(workspaceRoots, query, compiled!, openDocuments, onFileMatched, cancellation),
            cancellation);
    }

    private static WorkspaceSearchResult ExecuteSearch(
        IReadOnlyList<string> workspaceRoots,
        WorkspaceSearchQuery query,
        CompiledPattern pattern,
        IReadOnlyDictionary<string, OpenDocumentSearchOverlay>? openDocuments,
        Action<WorkspaceSearchFileResult>? onFileMatched,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();

        var normalizedRoots = NormalizeRoots(workspaceRoots);
        if (normalizedRoots.Count == 0)
        {
            return new WorkspaceSearchResult(
                QueryId: query.QueryId,
                WorkspaceEpoch: query.WorkspaceEpoch,
                Files: [],
                TotalMatchCount: 0,
                SearchedFileCount: 0,
                IsTruncated: false,
                InvalidPatternError: null,
                Query: query);
        }

        // Roots ordered longest-first for longest-prefix ownership resolution (design/07).
        var rootsLongestFirst = normalizedRoots
            .OrderByDescending(static r => r.Length)
            .ThenBy(static r => r, StringComparer.Ordinal)
            .ToArray();
        HashSet<string> rootSet = [with(capacity: normalizedRoots.Count, comparer: Documents.PathComparer), .. normalizedRoots];

        var overlayMap = NormalizeOpenDocuments(openDocuments);
        var explicitlyIncludedSegments = CollectExplicitlyIncludedDirectorySegments(query.IncludeGlob);
        bool hasExcludeNegation = HasNegatedGlobRule(query.ExcludeGlob);
        var baseExcludeGlob = BuildEffectiveExcludeGlob(query, explicitlyIncludedSegments);
        var baseFastPrunedDirs = BuildBaseFastPrunedDirectories(query, explicitlyIncludedSegments, hasExcludeNegation);
        var globFilter = SearchGlobFilter.Create(query.IncludeGlob, baseExcludeGlob, query.UseDefaultExcludes);

        int maxResults = Math.Max(0, query.MaxResults);
        int maxFileSizeBytes = Math.Max(0, query.MaxFileSizeBytes);
        int previewMaxLength = Math.Max(32, query.PreviewMaxLength);

        HashSet<string> visitedDirs = [with(Documents.PathComparer)];
        HashSet<string>? visitedRealDirs = query.FollowSymlinks ? [with(Documents.PathComparer)] : null;
        HashSet<string> visitedFiles = [with(Documents.PathComparer)];
        List<SearchCandidate> candidates = [with(capacity: 128)];

        // 1. Walk each workspace root deterministically with early directory pruning and zero FileInfo allocations.
        List<DirEntry> dirFiles = [with(capacity: 64)];
        List<DirEntry> dirSubdirs = [with(capacity: 16)];

        foreach (var root in normalizedRoots)
        {
            cancellation.ThrowIfCancellationRequested();

            if (!Directory.Exists(root))
                continue;

            SearchGlobFilter rootGlobFilter;
            HashSet<string>? rootFastPrunedDirs;
            if (query.UseIgnoreFiles)
            {
                rootGlobFilter = BuildGlobFilterWithIgnoreFiles(
                    root,
                    query.IncludeGlob,
                    baseExcludeGlob,
                    query.UseDefaultExcludes,
                    baseFastPrunedDirs,
                    explicitlyIncludedSegments,
                    hasExcludeNegation,
                    out rootFastPrunedDirs);
            }
            else
            {
                rootGlobFilter = globFilter;
                rootFastPrunedDirs = baseFastPrunedDirs;
            }

            var pending = new Queue<(string FullPath, string RelativePath, string? RealPath)>();
            if (visitedDirs.Add(root))
            {
                string? rootRealPath = null;
                if (visitedRealDirs is not null)
                {
                    rootRealPath = ResolveRealPathSafe(root);
                    visitedRealDirs.Add(rootRealPath);
                }

                pending.Enqueue((root, string.Empty, rootRealPath));
            }

            while (pending.TryDequeue(out var current))
            {
                cancellation.ThrowIfCancellationRequested();

                dirFiles.Clear();
                dirSubdirs.Clear();

                if (!TryEnumerateDirectory(
                        current.FullPath,
                        query.FollowSymlinks,
                        rootFastPrunedDirs,
                        dirFiles,
                        dirSubdirs))
                {
                    continue;
                }

                // Deterministic traversal order: files first sorted by name, then subdirectories sorted by name.
                dirFiles.Sort(CompareDirEntries);
                dirSubdirs.Sort(CompareDirEntries);

                for (int i = 0; i < dirFiles.Count; i++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var entry = dirFiles[i];
                    var fullPath = Path.Join(current.FullPath, entry.Name);
                    if (!visitedFiles.Add(fullPath))
                        continue;

                    string owningRoot;
                    string relativePath;
                    if (rootsLongestFirst.Length == 1)
                    {
                        owningRoot = root;
                        relativePath = current.RelativePath.Length == 0
                            ? entry.Name
                            : $"{current.RelativePath}/{entry.Name}";
                    }
                    else
                    {
                        owningRoot = FindOwningRoot(fullPath, rootsLongestFirst) ?? root;
                        relativePath = Documents.PathComparer.Equals(owningRoot, root)
                            ? (current.RelativePath.Length == 0 ? entry.Name : $"{current.RelativePath}/{entry.Name}")
                            : ComputeRelativePath(owningRoot, fullPath);
                    }

                    if (!rootGlobFilter.MatchesFile(relativePath))
                        continue;

                    // Open document overlay takes strict precedence over disk content.
                    if (overlayMap is not null && overlayMap.TryGetValue(fullPath, out var overlay))
                    {
                        candidates.Add(new SearchCandidate(fullPath, relativePath, owningRoot, overlay, KnownLength: -1));
                    }
                    else
                    {
                        candidates.Add(new SearchCandidate(fullPath, relativePath, owningRoot, Overlay: null, KnownLength: entry.IsSymlink ? -1 : entry.Length));
                    }
                }

                for (int i = 0; i < dirSubdirs.Count; i++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var entry = dirSubdirs[i];
                    var fullPath = Path.Join(current.FullPath, entry.Name);

                    // Do not descend into another explicit workspace root; it is indexed under its own root.
                    if (rootSet.Contains(fullPath))
                        continue;

                    var relDir = current.RelativePath.Length == 0
                        ? entry.Name
                        : $"{current.RelativePath}/{entry.Name}";
                    if (rootGlobFilter.ShouldSkipDirectory(relDir))
                        continue;

                    string? childRealPath = null;
                    if (visitedRealDirs is not null)
                    {
                        if (entry.IsSymlink)
                        {
                            childRealPath = ResolveRealPathSafe(fullPath);
                            if (!Directory.Exists(childRealPath) || !visitedRealDirs.Add(childRealPath))
                                continue;
                        }
                        else
                        {
                            childRealPath = current.RealPath is not null
                                ? Path.Join(current.RealPath, entry.Name)
                                : ResolveRealPathSafe(fullPath);
                            visitedRealDirs.Add(childRealPath);
                        }
                    }

                    if (visitedDirs.Add(fullPath))
                        pending.Enqueue((fullPath, relDir, childRealPath));
                }
            }
        }

        // 2. Append any remaining open documents belonging to the workspace that were not encountered on disk
        // (for example, dirty buffers whose backing file was deleted on disk or not yet saved to disk).
        if (overlayMap is { Count: > 0 })
        {
            List<SearchCandidate> remainingOverlays = [with(capacity: overlayMap.Count)];
            foreach (var (fullPath, overlay) in overlayMap)
            {
                cancellation.ThrowIfCancellationRequested();
                if (visitedFiles.Contains(fullPath))
                    continue;

                var owningRoot = FindOwningRoot(fullPath, rootsLongestFirst);
                if (owningRoot is null)
                    continue;

                var relativePath = ComputeRelativePath(owningRoot, fullPath);
                if (!globFilter.MatchesFile(relativePath))
                    continue;

                remainingOverlays.Add(new SearchCandidate(fullPath, relativePath, owningRoot, overlay, KnownLength: -1));
            }

            remainingOverlays.Sort(static (a, b) =>
            {
                int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.RelativePath, b.RelativePath);
                if (cmp != 0) return cmp;
                cmp = StringComparer.Ordinal.Compare(a.RelativePath, b.RelativePath);
                return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.FullPath, b.FullPath);
            });

            for (int i = 0; i < remainingOverlays.Count; i++)
            {
                if (visitedFiles.Add(remainingOverlays[i].FullPath))
                    candidates.Add(remainingOverlays[i]);
            }
        }

        // 3. Execute file search in ordered batches with bounded parallel degree and deterministic commit.
        var matchedFiles = new List<WorkspaceSearchFileResult>();
        int totalMatchCount = 0;
        int searchedFileCount = 0;
        int skippedBinaryCount = 0;
        int skippedLargeCount = 0;
        bool isTruncated = false;
        int regexTimeoutCount = 0;

        if (candidates.Count > 0)
        {
            // On Windows NTFS, >4 concurrent CreateFileW/ReadFile workers hit kernel VCB / Defender minifilter
            // spinlock contention (doubling kernel CPU for negligible wall gain); 4 workers hits the sweet spot
            // (~65ms wall / ~160ms kernel across 5,000 files). On macOS/Linux, higher concurrency scales cleanly.
            int maxDegree = OperatingSystem.IsWindows()
                ? Math.Clamp(Environment.ProcessorCount / 3, 2, 4)
                : Math.Clamp(Environment.ProcessorCount, 2, 12);
            int firstBatchSize = Math.Max(32, maxDegree * 6);
            int steadyBatchSize = Math.Max(256, maxDegree * 64);
            var parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = maxDegree,
                CancellationToken = cancellation,
            };

            var outcomes = new CandidateSearchOutcome[Math.Min(candidates.Count, steadyBatchSize)];
            int offset = 0;
            bool isFirstBatch = true;

            batches: while (offset < candidates.Count)
            {
                cancellation.ThrowIfCancellationRequested();

                int targetBatchSize = isFirstBatch ? firstBatchSize : steadyBatchSize;
                isFirstBatch = false;
                int batchCount = Math.Min(targetBatchSize, candidates.Count - offset);
                int batchStart = offset;
                offset += batchCount;

                int batchMatchCap = Math.Max(0, maxResults - totalMatchCount);

                if (batchCount <= 2)
                {
                    using var localScratch = new SearchWorkerScratch();
                    for (int i = 0; i < batchCount; i++)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        outcomes[i] = EvaluateCandidate(
                            candidates[batchStart + i],
                            query,
                            pattern,
                            batchMatchCap,
                            maxFileSizeBytes,
                            previewMaxLength,
                            localScratch,
                            ref regexTimeoutCount,
                            cancellation);
                    }
                }
                else
                {
                    Parallel.For(
                        0,
                        batchCount,
                        parallelOptions,
                        static () => new SearchWorkerScratch(),
                        (i, _, scratch) =>
                        {
                            outcomes[i] = EvaluateCandidate(
                                candidates[batchStart + i],
                                query,
                                pattern,
                                batchMatchCap,
                                maxFileSizeBytes,
                                previewMaxLength,
                                scratch,
                                ref regexTimeoutCount,
                                cancellation);
                            return scratch;
                        },
                        static scratch => scratch.Dispose());
                }

                // Commit batch outcomes in strict traversal order so MaxResults truncation and
                // onFileMatched streaming remain 100% deterministic and serialized.
                batchItems: for (int i = 0; i < batchCount; i++)
                {
                    cancellation.ThrowIfCancellationRequested();

                    var candidate = candidates[batchStart + i];
                    var outcome = outcomes[i];

                    switch (outcome.Kind)
                    {
                        case CandidateOutcomeKind.SkippedLarge:
                            skippedLargeCount++;
                            continue batchItems;
                        case CandidateOutcomeKind.SkippedBinary:
                            skippedBinaryCount++;
                            continue batchItems;
                        case CandidateOutcomeKind.IoError:
                            continue batchItems;
                        case CandidateOutcomeKind.Searched:
                            searchedFileCount++;
                            break;
                    }

                    int matchCount = outcome.Matches?.Count ?? 0;
                    if (matchCount > 0 || outcome.HasMoreMatches)
                    {
                        int remaining = maxResults - totalMatchCount;
                        if (remaining <= 0)
                        {
                            isTruncated = true;
                            break batches;
                        }

                        List<WorkspaceSearchMatch> committedMatches;
                        bool fileTruncated = outcome.HasMoreMatches;
                        if (matchCount > remaining)
                        {
                            committedMatches = outcome.Matches!.GetRange(0, remaining);
                            fileTruncated = true;
                        }
                        else
                        {
                            committedMatches = outcome.Matches!;
                        }

                        if (committedMatches.Count > 0)
                        {
                            var fileResult = new WorkspaceSearchFileResult(
                                FilePath: candidate.FullPath,
                                RelativePath: candidate.RelativePath,
                                WorkspaceRoot: candidate.OwningRoot,
                                ResourceUri: WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(candidate.FullPath)),
                                Matches: committedMatches.AsReadOnly(),
                                IsFromOpenDocument: candidate.Overlay is not null,
                                IsDirty: candidate.Overlay?.IsDirty ?? false,
                                DocumentVersion: candidate.Overlay?.Version,
                                SessionId: candidate.Overlay?.SessionId);

                            matchedFiles.Add(fileResult);
                            totalMatchCount += committedMatches.Count;
                            onFileMatched?.Invoke(fileResult);
                            cancellation.ThrowIfCancellationRequested();
                        }

                        if (fileTruncated)
                        {
                            isTruncated = true;
                            break batches;
                        }
                    }

                    if (outcome.TimedOut && Volatile.Read(ref regexTimeoutCount) >= MaxRegexTimeoutsPerSearch)
                    {
                        isTruncated = true;
                        break batches;
                    }
                }

                Array.Clear(outcomes, 0, batchCount);
            }
        }

        // Deterministic sort by relative path (with Ordinal + FullPath tie-breakers for multi-root stability).
        matchedFiles.Sort(static (a, b) =>
        {
            int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.RelativePath, b.RelativePath);
            if (cmp != 0) return cmp;
            cmp = StringComparer.Ordinal.Compare(a.RelativePath, b.RelativePath);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.FilePath, b.FilePath);
        });

        return new WorkspaceSearchResult(
            QueryId: query.QueryId,
            WorkspaceEpoch: query.WorkspaceEpoch,
            Files: matchedFiles.AsReadOnly(),
            TotalMatchCount: totalMatchCount,
            SearchedFileCount: searchedFileCount,
            IsTruncated: isTruncated,
            InvalidPatternError: null,
            Query: query,
            SkippedBinaryFileCount: skippedBinaryCount,
            SkippedLargeFileCount: skippedLargeCount);
    }

    private static bool TryEnumerateDirectory(
        string directoryPath,
        bool followSymlinks,
        HashSet<string>? fastPrunedDirs,
        List<DirEntry> files,
        List<DirEntry> subdirs)
    {
        try
        {
            var enumerable = new FileSystemEnumerable<DirEntry>(
                directoryPath,
                static (ref FileSystemEntry entry) => new DirEntry(
                    Name: entry.FileName.ToString(),
                    IsDirectory: entry.IsDirectory,
                    IsSymlink: (entry.Attributes & FileAttributes.ReparsePoint) != 0,
                    Length: entry.IsDirectory ? 0L : entry.Length),
                SingleDirectoryEnumerationOptions)
            {
                ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                {
                    bool isSymlink = (entry.Attributes & FileAttributes.ReparsePoint) != 0;
                    if (isSymlink && !followSymlinks)
                        return false;
                    if (entry.IsDirectory &&
                        fastPrunedDirs is not null &&
                        fastPrunedDirs.GetAlternateLookup<ReadOnlySpan<char>>().Contains(entry.FileName))
                    {
                        return false;
                    }

                    return true;
                },
            };

            foreach (var item in enumerable)
            {
                if (item.IsDirectory)
                    subdirs.Add(item);
                else
                    files.Add(item);
            }

            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        {
            return false;
        }
    }

    private static int CompareDirEntries(DirEntry a, DirEntry b)
    {
        int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Name, b.Name);
    }

    private static CandidateSearchOutcome EvaluateCandidate(
        SearchCandidate candidate,
        WorkspaceSearchQuery query,
        CompiledPattern pattern,
        int fileMatchCap,
        int maxFileSizeBytes,
        int previewMaxLength,
        SearchWorkerScratch scratch,
        ref int regexTimeoutCount,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();

        if (candidate.Overlay is not null)
        {
            return SearchOpenDocumentOverlay(
                candidate,
                candidate.Overlay,
                query,
                pattern,
                fileMatchCap,
                maxFileSizeBytes,
                previewMaxLength,
                ref regexTimeoutCount,
                cancellation);
        }

        // Fast size rejection using directory-entry metadata before opening the file handle.
        if (candidate.KnownLength >= 0)
        {
            if (candidate.KnownLength > maxFileSizeBytes)
                return CandidateSearchOutcome.SkippedLarge;
            if (candidate.KnownLength == 0)
                return CandidateSearchOutcome.EmptySearched;
        }

        return SearchDiskFile(
            candidate,
            query,
            pattern,
            fileMatchCap,
            maxFileSizeBytes,
            previewMaxLength,
            scratch,
            ref regexTimeoutCount,
            cancellation);
    }

    private static CandidateSearchOutcome SearchOpenDocumentOverlay(
        SearchCandidate candidate,
        OpenDocumentSearchOverlay overlay,
        WorkspaceSearchQuery query,
        CompiledPattern pattern,
        int fileMatchCap,
        int maxFileSizeBytes,
        int previewMaxLength,
        ref int regexTimeoutCount,
        CancellationToken cancellation)
    {
        var text = overlay.Text ?? string.Empty;
        if (text.Contains('\0'))
            return CandidateSearchOutcome.SkippedBinary;

        if (maxFileSizeBytes > 0 && text.Length > maxFileSizeBytes / 3 && Encoding.UTF8.GetByteCount(text) > maxFileSizeBytes)
            return CandidateSearchOutcome.SkippedLarge;

        if (text.Length == 0)
            return CandidateSearchOutcome.EmptySearched;

        if (!pattern.RequiresMultilineText)
        {
            return SearchStringLineByLine(
                text,
                candidate.RelativePath,
                pattern,
                query,
                fileMatchCap,
                previewMaxLength,
                ref regexTimeoutCount,
                cancellation);
        }

        var normalizedText = NormalizeLineEndings(text);
        var matches = FindMatchesInText(
            normalizedText,
            candidate.RelativePath,
            pattern,
            query,
            fileMatchCap,
            previewMaxLength,
            out bool hasMoreMatches,
            out bool timedOut,
            cancellation);

        if (timedOut)
            Interlocked.Increment(ref regexTimeoutCount);

        return CandidateSearchOutcome.FromSearched(matches, hasMoreMatches, timedOut);
    }

    private static CandidateSearchOutcome SearchDiskFile(
        SearchCandidate candidate,
        WorkspaceSearchQuery query,
        CompiledPattern pattern,
        int fileMatchCap,
        int maxFileSizeBytes,
        int previewMaxLength,
        SearchWorkerScratch scratch,
        ref int regexTimeoutCount,
        CancellationToken cancellation)
    {
        try
        {
            // Zero-allocation SafeFileHandle + RandomAccess.Read fast path (avoids FileStream's 16 KB buffer allocation
            // per file, eliminates redundant GetLength/fstat syscalls when directory-entry KnownLength is available,
            // and reads files <= 256 KiB in a single syscall).
            // On Windows, FileOptions.None avoids FILE_FLAG_SEQUENTIAL_SCAN read-ahead overhead on small source files.
            FileOptions openOptions = OperatingSystem.IsWindows() ? FileOptions.None : FileOptions.SequentialScan;
            using SafeFileHandle handle = File.OpenHandle(
                candidate.FullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                openOptions);

            long length;
            byte[]? preReadBuffer = null;
            int preReadBytes = 0;

            if (candidate.KnownLength > 0 && candidate.KnownLength <= WholeFileReadLimitBytes)
            {
                // Read KnownLength + 1 bytes in a single syscall: if fewer than KnownLength + 1 bytes are returned,
                // we have the complete file with zero GetLength/GetFileInformationByHandle syscall!
                int expected = (int)candidate.KnownLength;
                int probeCap = expected + 1;
                byte[] buf = scratch.EnsureReadBuffer(probeCap);
                int firstRead = RandomAccess.Read(handle, buf.AsSpan(0, probeCap), 0);
                if (firstRead == 0)
                    return CandidateSearchOutcome.EmptySearched;

                if (firstRead < probeCap)
                {
                    if (firstRead == expected)
                    {
                        length = firstRead;
                        preReadBuffer = buf;
                        preReadBytes = firstRead;
                    }
                    else
                    {
                        // Short read or file shrank: check remaining bytes or confirm EOF.
                        int total = firstRead;
                        while (total < probeCap)
                        {
                            cancellation.ThrowIfCancellationRequested();
                            int n = RandomAccess.Read(handle, buf.AsSpan(total, probeCap - total), total);
                            if (n == 0)
                                break;
                            total += n;
                        }
                        if (total < probeCap)
                        {
                            length = total;
                            preReadBuffer = buf;
                            preReadBytes = total;
                        }
                        else
                        {
                            length = RandomAccess.GetLength(handle);
                            if (length > maxFileSizeBytes)
                                return CandidateSearchOutcome.SkippedLarge;
                            preReadBuffer = buf;
                            preReadBytes = total;
                        }
                    }
                }
                else
                {
                    // File grew since directory enumeration: fall back to exact length query.
                    length = RandomAccess.GetLength(handle);
                    if (length > maxFileSizeBytes)
                        return CandidateSearchOutcome.SkippedLarge;
                    preReadBuffer = buf;
                    preReadBytes = firstRead;
                }
            }
            else
            {
                length = RandomAccess.GetLength(handle);
                if (length > maxFileSizeBytes)
                    return CandidateSearchOutcome.SkippedLarge;

                if (length == 0)
                    return CandidateSearchOutcome.EmptySearched;
            }

            if (length <= WholeFileReadLimitBytes)
            {
                int targetLen = (int)length;
                byte[] buffer;
                int bytesRead;
                if (preReadBuffer is not null && preReadBytes == targetLen)
                {
                    buffer = preReadBuffer;
                    bytesRead = preReadBytes;
                }
                else
                {
                    buffer = scratch.EnsureReadBuffer(targetLen);
                    bytesRead = 0;
                    if (preReadBuffer is not null && preReadBytes > 0)
                    {
                        int keep = Math.Min(preReadBytes, targetLen);
                        if (!ReferenceEquals(preReadBuffer, buffer))
                            Buffer.BlockCopy(preReadBuffer, 0, buffer, 0, keep);
                        bytesRead = keep;
                    }
                    while (bytesRead < targetLen)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        int n = RandomAccess.Read(handle, buffer.AsSpan(bytesRead, targetLen - bytesRead), bytesRead);
                        if (n == 0)
                            break;
                        bytesRead += n;
                    }
                }

                if (bytesRead == 0)
                    return CandidateSearchOutcome.EmptySearched;

                ReadOnlySpan<byte> fullSpan = buffer.AsSpan(0, bytesRead);
                if (!TryDetectEncodingAndProbeBinary(fullSpan, out var encoding, out int preambleLen))
                    return CandidateSearchOutcome.SkippedBinary;

                bool isUtf8 = ReferenceEquals(encoding, StrictUtf8) || ReferenceEquals(encoding, StrictUtf8Bom);
                if (isUtf8)
                {
                    ReadOnlySpan<byte> payload = fullSpan.Slice(preambleLen);
                    if (!Utf8.IsValid(payload))
                        return CandidateSearchOutcome.SkippedBinary;

                    if (!pattern.RequiresMultilineText && pattern.Regex is null)
                    {
                        return SearchUtf8WholeBufferLiteral(
                            payload,
                            candidate.RelativePath,
                            pattern,
                            query,
                            fileMatchCap,
                            previewMaxLength,
                            scratch,
                            cancellation);
                    }
                }

                using var memStream = new MemoryStream(buffer, preambleLen, bytesRead - preambleLen, writable: false);
                using var reader = new StreamReader(
                    memStream,
                    encoding,
                    detectEncodingFromByteOrderMarks: false,
                    bufferSize: Math.Clamp(bytesRead - preambleLen, 128, StreamReaderBufferBytes),
                    leaveOpen: true);

                return SearchReaderContent(
                    reader,
                    candidate.RelativePath,
                    pattern,
                    query,
                    fileMatchCap,
                    previewMaxLength,
                    ref regexTimeoutCount,
                    cancellation);
            }

            // Large file (> 256 KiB): fast 4 KiB binary probe on handle before streaming.
            byte[] probeBuffer = scratch.EnsureReadBuffer(BinaryProbeBytes);
            int targetProbe = BinaryProbeBytes;
            int probeRead = 0;
            while (probeRead < targetProbe)
            {
                cancellation.ThrowIfCancellationRequested();
                int n = RandomAccess.Read(handle, probeBuffer.AsSpan(probeRead, targetProbe - probeRead), probeRead);
                if (n == 0)
                    break;
                probeRead += n;
            }

            if (!TryDetectEncodingAndProbeBinary(probeBuffer.AsSpan(0, probeRead), out var largeEncoding, out int largePreambleLen))
                return CandidateSearchOutcome.SkippedBinary;

            bool largeIsUtf8 = ReferenceEquals(largeEncoding, StrictUtf8) || ReferenceEquals(largeEncoding, StrictUtf8Bom);
            if (largeIsUtf8 && !pattern.RequiresMultilineText && pattern.Regex is null)
            {
                return SearchUtf8LiteralHandleStreaming(
                    handle,
                    probeBuffer,
                    largePreambleLen,
                    probeRead,
                    length,
                    candidate.RelativePath,
                    pattern,
                    query,
                    fileMatchCap,
                    previewMaxLength,
                    scratch,
                    cancellation);
            }

            using var largeStream = new FileStream(handle, FileAccess.Read, bufferSize: StreamReaderBufferBytes, isAsync: false);
            largeStream.Seek(probeRead, SeekOrigin.Begin);
            using var prebuffered = new PrebufferedStream(probeBuffer, largePreambleLen, probeRead - largePreambleLen, largeStream);
            using var largeReader = new StreamReader(
                prebuffered,
                largeEncoding,
                detectEncodingFromByteOrderMarks: false,
                bufferSize: StreamReaderBufferBytes,
                leaveOpen: true);

            return SearchReaderContent(
                largeReader,
                candidate.RelativePath,
                pattern,
                query,
                fileMatchCap,
                previewMaxLength,
                ref regexTimeoutCount,
                cancellation);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (DecoderFallbackException)
        {
            return CandidateSearchOutcome.SkippedBinary;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return CandidateSearchOutcome.IoError;
        }
    }

    private static CandidateSearchOutcome SearchReaderContent(
        StreamReader reader,
        string relativePath,
        CompiledPattern pattern,
        WorkspaceSearchQuery query,
        int fileMatchCap,
        int previewMaxLength,
        ref int regexTimeoutCount,
        CancellationToken cancellation)
    {
        if (!pattern.RequiresMultilineText)
        {
            return SearchStreamLineByLine(
                reader,
                relativePath,
                pattern,
                query,
                fileMatchCap,
                previewMaxLength,
                ref regexTimeoutCount,
                cancellation);
        }

        var decodedText = reader.ReadToEnd();
        if (decodedText.Contains('\0'))
            return CandidateSearchOutcome.SkippedBinary;

        var normalizedText = NormalizeLineEndings(decodedText);
        var matches = FindMatchesInText(
            normalizedText,
            relativePath,
            pattern,
            query,
            fileMatchCap,
            previewMaxLength,
            out bool hasMoreMatches,
            out bool timedOut,
            cancellation);

        if (timedOut)
            Interlocked.Increment(ref regexTimeoutCount);

        return CandidateSearchOutcome.FromSearched(matches, hasMoreMatches, timedOut);
    }

    /// <summary>
    /// Whole-buffer hardware-SIMD UTF-8 literal search:
    /// runs a single vectorized pre-filter across the entire file buffer before any line splitting or decoding,
    /// rejecting 99%+ non-matching files in nanoseconds with zero heap allocations.
    /// On matching files, jumps directly from match to match via SIMD and counts skipped line breaks via vectorized Count.
    /// </summary>
    private static CandidateSearchOutcome SearchUtf8WholeBufferLiteral(
        ReadOnlySpan<byte> payload,
        string relativePath,
        CompiledPattern pattern,
        WorkspaceSearchQuery query,
        int fileMatchCap,
        int previewMaxLength,
        SearchWorkerScratch scratch,
        CancellationToken cancellation)
    {
        if (payload.IsEmpty)
            return CandidateSearchOutcome.EmptySearched;

        if (pattern.Utf8ExactBytes is null && pattern.Utf8AsciiLowerBytes is null)
        {
            // Non-ASCII case-insensitive UTF-8 literal: decode once into scratch buffer and SIMD-reject whole file.
            int maxChars = StrictUtf8.GetMaxCharCount(payload.Length);
            char[] charBuf = scratch.EnsureDecodeCharBuffer(maxChars);
            int charCount = StrictUtf8.GetChars(payload, charBuf);
            if (charBuf.AsSpan(0, charCount).IndexOf(pattern.Literal!, StringComparison.OrdinalIgnoreCase) < 0)
                return CandidateSearchOutcome.EmptySearched;

            return SearchStringLineByLine(
                new string(charBuf, 0, charCount),
                relativePath,
                pattern,
                query,
                fileMatchCap,
                previewMaxLength,
                ref Unsafe.NullRef<int>(),
                cancellation);
        }

        int hit = FindNextUtf8LiteralMatchOffset(payload, 0, pattern);
        if (hit < 0)
            return CandidateSearchOutcome.EmptySearched;

        List<WorkspaceSearchMatch>? matches = null;
        int matchOrdinal = 0;
        int lineNumber = 1;
        int countedUpTo = 0;
        int iterations = 0;

        while (hit >= 0)
        {
            if ((++iterations & 31) == 0)
                cancellation.ThrowIfCancellationRequested();

            int lineStart;
            if (hit > countedUpTo)
            {
                int prevBreak = payload.Slice(countedUpTo, hit - countedUpTo).LastIndexOfAny(LineBreakBytes);
                lineStart = prevBreak >= 0 ? countedUpTo + prevBreak + 1 : countedUpTo;
            }
            else
            {
                lineStart = countedUpTo;
            }

            if (lineStart > countedUpTo)
                lineNumber += CountLineBreaks(payload.Slice(countedUpTo, lineStart - countedUpTo));

            int relEnd = payload.Slice(lineStart).IndexOfAny(LineBreakBytes);
            int lineEnd = relEnd < 0 ? payload.Length : lineStart + relEnd;
            ReadOnlySpan<byte> lineSlice = payload.Slice(lineStart, lineEnd - lineStart);

            string line = StrictUtf8.GetString(lineSlice);
            FindLiteralMatchesInLine(
                line,
                lineNumber,
                relativePath,
                pattern,
                query,
                fileMatchCap,
                previewMaxLength,
                ref matches,
                ref matchOrdinal,
                out bool hitCap,
                cancellation);

            if (hitCap)
                return CandidateSearchOutcome.FromSearched(matches, hasMoreMatches: true, timedOut: false);

            if (lineEnd >= payload.Length)
                break;

            int nextLineStart = payload[lineEnd] == (byte)'\r' &&
                                lineEnd + 1 < payload.Length &&
                                payload[lineEnd + 1] == (byte)'\n'
                ? lineEnd + 2
                : lineEnd + 1;

            lineNumber++;
            countedUpTo = nextLineStart;
            if (nextLineStart >= payload.Length)
                break;

            hit = FindNextUtf8LiteralMatchOffset(payload, nextLineStart, pattern);
        }

        return CandidateSearchOutcome.FromSearched(matches, hasMoreMatches: false, timedOut: false);
    }

    private static CandidateSearchOutcome SearchUtf8LiteralHandleStreaming(
        SafeFileHandle handle,
        byte[] probeBuffer,
        int preambleLen,
        int probeRead,
        long fileLength,
        string relativePath,
        CompiledPattern pattern,
        WorkspaceSearchQuery query,
        int fileMatchCap,
        int previewMaxLength,
        SearchWorkerScratch scratch,
        CancellationToken cancellation)
    {
        // Stream large (> 256 KiB) UTF-8 files in 64 KiB chunks via RandomAccess with chunk-level SIMD pre-filter.
        const int ChunkSize = 64 * 1024;
        byte[] workBuf = ArrayPool<byte>.Shared.Rent(ChunkSize);
        int initialLen = probeRead - preambleLen;
        if (initialLen > 0)
            Buffer.BlockCopy(probeBuffer, preambleLen, workBuf, 0, initialLen);

        int buffered = initialLen;
        long fileOffset = probeRead;
        bool eof = fileOffset >= fileLength;
        bool trailingCr = false;

        List<WorkspaceSearchMatch>? matches = null;
        bool hasMoreMatches = false;
        int matchOrdinal = 0;
        int lineNumber = 1;

        try
        {
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();

                // Refill chunk up to buffer capacity before scanning.
                while (!eof && buffered < workBuf.Length)
                {
                    int n = RandomAccess.Read(handle, workBuf.AsSpan(buffered, workBuf.Length - buffered), fileOffset);
                    if (n == 0)
                    {
                        eof = true;
                        break;
                    }
                    buffered += n;
                    fileOffset += n;
                    if (fileOffset >= fileLength)
                        eof = true;
                }

                if (buffered == 0)
                    break;

                int scanEnd;
                if (eof)
                {
                    scanEnd = buffered;
                }
                else
                {
                    // Find last newline in chunk so every processed span ends on a complete line boundary.
                    int lastBreak = workBuf.AsSpan(0, buffered).LastIndexOfAny(LineBreakBytes);
                    if (lastBreak < 0)
                    {
                        // Single line longer than current buffer: grow buffer and read more.
                        byte[] grown = ArrayPool<byte>.Shared.Rent(workBuf.Length * 2);
                        Buffer.BlockCopy(workBuf, 0, grown, 0, buffered);
                        ArrayPool<byte>.Shared.Return(workBuf);
                        workBuf = grown;
                        continue;
                    }

                    // Avoid splitting a trailing '\r\n' across chunks.
                    if (workBuf[lastBreak] == (byte)'\r' && lastBreak == buffered - 1)
                    {
                        int earlierBreak = lastBreak > 0
                            ? workBuf.AsSpan(0, lastBreak).LastIndexOfAny(LineBreakBytes)
                            : -1;
                        if (earlierBreak >= 0)
                        {
                            scanEnd = earlierBreak + 1;
                        }
                        else
                        {
                            byte[] grown = ArrayPool<byte>.Shared.Rent(workBuf.Length * 2);
                            Buffer.BlockCopy(workBuf, 0, grown, 0, buffered);
                            ArrayPool<byte>.Shared.Return(workBuf);
                            workBuf = grown;
                            continue;
                        }
                    }
                    else
                    {
                        scanEnd = lastBreak + 1;
                    }
                }

                ReadOnlySpan<byte> chunk = workBuf.AsSpan(0, scanEnd);
                if (trailingCr && chunk.Length > 0 && chunk[0] == (byte)'\n')
                    chunk = chunk.Slice(1);
                trailingCr = false;

                if (chunk.IndexOf((byte)0) >= 0 || !Utf8.IsValid(chunk))
                    return CandidateSearchOutcome.SkippedBinary;

                if (pattern.Utf8ExactBytes is not null || pattern.Utf8AsciiLowerBytes is not null)
                {
                    int hit = FindNextUtf8LiteralMatchOffset(chunk, 0, pattern);
                    if (hit < 0)
                    {
                        lineNumber += CountLineBreaks(chunk);
                    }
                    else
                    {
                        int countedUpTo = 0;
                        while (hit >= 0)
                        {
                            int lineStart;
                            if (hit > countedUpTo)
                            {
                                int prevBreak = chunk.Slice(countedUpTo, hit - countedUpTo).LastIndexOfAny(LineBreakBytes);
                                lineStart = prevBreak >= 0 ? countedUpTo + prevBreak + 1 : countedUpTo;
                            }
                            else
                            {
                                lineStart = countedUpTo;
                            }

                            if (lineStart > countedUpTo)
                                lineNumber += CountLineBreaks(chunk.Slice(countedUpTo, lineStart - countedUpTo));

                            int relEnd = chunk.Slice(lineStart).IndexOfAny(LineBreakBytes);
                            int lineEnd = relEnd < 0 ? chunk.Length : lineStart + relEnd;
                            string line = StrictUtf8.GetString(chunk.Slice(lineStart, lineEnd - lineStart));
                            FindLiteralMatchesInLine(
                                line,
                                lineNumber,
                                relativePath,
                                pattern,
                                query,
                                fileMatchCap,
                                previewMaxLength,
                                ref matches,
                                ref matchOrdinal,
                                out bool hitCap,
                                cancellation);

                            if (hitCap)
                            {
                                hasMoreMatches = true;
                                break;
                            }

                            if (lineEnd >= chunk.Length)
                            {
                                countedUpTo = chunk.Length;
                                break;
                            }

                            int nextLineStart = chunk[lineEnd] == (byte)'\r' &&
                                                lineEnd + 1 < chunk.Length &&
                                                chunk[lineEnd + 1] == (byte)'\n'
                                ? lineEnd + 2
                                : lineEnd + 1;
                            lineNumber++;
                            countedUpTo = nextLineStart;
                            if (nextLineStart >= chunk.Length)
                                break;
                            hit = FindNextUtf8LiteralMatchOffset(chunk, nextLineStart, pattern);
                        }

                        if (hasMoreMatches)
                            break;

                        if (countedUpTo < chunk.Length)
                            lineNumber += CountLineBreaks(chunk.Slice(countedUpTo));
                    }
                }
                else
                {
                    // Non-ASCII case-insensitive chunk fallback.
                    int maxChars = StrictUtf8.GetMaxCharCount(chunk.Length);
                    char[] charBuf = scratch.EnsureDecodeCharBuffer(maxChars);
                    int charCount = StrictUtf8.GetChars(chunk, charBuf);
                    ReadOnlySpan<char> chars = charBuf.AsSpan(0, charCount);
                    if (chars.IndexOf(pattern.Literal!, StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        lineNumber += CountLineBreaks(chunk);
                    }
                    else
                    {
                        int cPos = 0;
                        while (cPos < chars.Length)
                        {
                            int relBreak = chars.Slice(cPos).IndexOfAny(LineBreakChars);
                            int lineLen = relBreak < 0 ? chars.Length - cPos : relBreak;
                            if (lineLen >= pattern.Literal!.Length &&
                                chars.Slice(cPos, lineLen).IndexOf(pattern.Literal, StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                FindLiteralMatchesInLine(
                                    new string(chars.Slice(cPos, lineLen)),
                                    lineNumber,
                                    relativePath,
                                    pattern,
                                    query,
                                    fileMatchCap,
                                    previewMaxLength,
                                    ref matches,
                                    ref matchOrdinal,
                                    out bool hitCap,
                                    cancellation);
                                if (hitCap)
                                {
                                    hasMoreMatches = true;
                                    break;
                                }
                            }

                            if (relBreak < 0)
                                break;

                            int brIdx = cPos + relBreak;
                            cPos = chars[brIdx] == '\r' && brIdx + 1 < chars.Length && chars[brIdx + 1] == '\n'
                                ? brIdx + 2
                                : brIdx + 1;
                            lineNumber++;
                        }

                        if (hasMoreMatches)
                            break;
                    }
                }

                trailingCr = scanEnd > 0 && workBuf[scanEnd - 1] == (byte)'\r';
                int unread = buffered - scanEnd;
                if (unread > 0)
                    Buffer.BlockCopy(workBuf, scanEnd, workBuf, 0, unread);
                buffered = unread;
                if (eof && buffered == 0)
                    break;
            }

            return CandidateSearchOutcome.FromSearched(matches, hasMoreMatches, timedOut: false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(workBuf);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FindNextUtf8LiteralMatchOffset(
        ReadOnlySpan<byte> haystack,
        int startOffset,
        CompiledPattern pattern)
    {
        if (pattern.Utf8ExactBytes is { } exact)
        {
            if (haystack.Length - startOffset < exact.Length)
                return -1;
            int rel = haystack.Slice(startOffset).IndexOf(exact);
            return rel < 0 ? -1 : startOffset + rel;
        }

        if (pattern.Utf8AsciiLowerBytes is { } lower)
            return FindNextAsciiIgnoreCaseRareByte(haystack, startOffset, lower, pattern);

        return -1;
    }

    /// <summary>
    /// Ripgrep-inspired rare-byte SIMD pre-filter for ASCII case-insensitive matching:
    /// scans using the single rarest byte (pure AVX2/NEON memchr when non-letter, or 2-byte SearchValues),
    /// verifies a secondary guard byte in 1 cycle, then runs vectorized Ascii.EqualsIgnoreCase.
    /// </summary>
    private static int FindNextAsciiIgnoreCaseRareByte(
        ReadOnlySpan<byte> haystack,
        int startOffset,
        ReadOnlySpan<byte> lowerNeedle,
        CompiledPattern pattern)
    {
        int needleLen = lowerNeedle.Length;
        int maxStart = haystack.Length - needleLen;
        if (startOffset > maxStart)
            return -1;

        int anchorOffset = pattern.Utf8RareAnchorOffset;
        int secondOffset = pattern.Utf8SecondAnchorOffset;
        byte secondLower = pattern.Utf8SecondAnchorLower;
        bool secondIsLetter = secondLower is >= (byte)'a' and <= (byte)'z';
        int pos = startOffset;

        if (pattern.Utf8RareAnchorExactByte >= 0)
        {
            byte anchorByte = (byte)pattern.Utf8RareAnchorExactByte;
            while (pos <= maxStart)
            {
                int rel = haystack.Slice(pos + anchorOffset, maxStart - pos + 1).IndexOf(anchorByte);
                if (rel < 0)
                    return -1;

                int candidateStart = pos + rel;
                if (needleLen == 1)
                    return candidateStart;

                if (secondOffset >= 0)
                {
                    byte sb = haystack[candidateStart + secondOffset];
                    if (secondIsLetter ? ((sb | 0x20) != secondLower) : (sb != secondLower))
                    {
                        pos = candidateStart + 1;
                        continue;
                    }
                }

                if (Ascii.EqualsIgnoreCase(haystack.Slice(candidateStart, needleLen), lowerNeedle))
                    return candidateStart;

                pos = candidateStart + 1;
            }
            return -1;
        }

        var anchorValues = pattern.Utf8RareAnchorValues!;
        while (pos <= maxStart)
        {
            int rel = haystack.Slice(pos + anchorOffset, maxStart - pos + 1).IndexOfAny(anchorValues);
            if (rel < 0)
                return -1;

            int candidateStart = pos + rel;
            if (needleLen == 1)
                return candidateStart;

            if (secondOffset >= 0)
            {
                byte sb = haystack[candidateStart + secondOffset];
                if (secondIsLetter ? ((sb | 0x20) != secondLower) : (sb != secondLower))
                {
                    pos = candidateStart + 1;
                    continue;
                }
            }

            if (Ascii.EqualsIgnoreCase(haystack.Slice(candidateStart, needleLen), lowerNeedle))
                return candidateStart;

            pos = candidateStart + 1;
        }

        return -1;
    }

    /// <summary>
    /// Hardware-vectorized line-break counter supporting LF, CRLF, and standalone CR.
    /// When no '\r' is present (Unix/LF fast path), runs pure SIMD Span.Count('\n').
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CountLineBreaks(ReadOnlySpan<byte> span)
    {
        if (span.IsEmpty)
            return 0;

        int firstCr = span.IndexOf((byte)'\r');
        if (firstCr < 0)
            return span.Count((byte)'\n');

        // Count all '\n' (covering both LF and CRLF) plus any standalone '\r' not followed by '\n'.
        int count = span.Count((byte)'\n');
        int pos = firstCr;
        while (pos < span.Length)
        {
            int next = pos + 1;
            if (next >= span.Length || span[next] != (byte)'\n')
                count++;

            if (next >= span.Length)
                break;

            int rel = span.Slice(next).IndexOf((byte)'\r');
            if (rel < 0)
                break;
            pos = next + rel;
        }
        return count;
    }

    private static bool TryDetectEncodingAndProbeBinary(
        ReadOnlySpan<byte> probe,
        out Encoding encoding,
        out int preambleLen)
    {
        encoding = StrictUtf8;
        preambleLen = 0;

        if (probe.IsEmpty)
            return true;

        // Reject UTF-32 LE/BE (consistent with LocalTextFiles).
        if (probe.StartsWith(Encoding.UTF32.Preamble) || probe.StartsWith(Utf32BePreamble))
            return false;

        bool checkRawNul;
        if (probe.StartsWith(StrictUtf8Bom.Preamble))
        {
            encoding = StrictUtf8Bom;
            preambleLen = StrictUtf8Bom.Preamble.Length;
            checkRawNul = true;
        }
        else if (probe.StartsWith(StrictUtf16Le.Preamble))
        {
            encoding = StrictUtf16Le;
            preambleLen = StrictUtf16Le.Preamble.Length;
            checkRawNul = false;
        }
        else if (probe.StartsWith(StrictUtf16Be.Preamble))
        {
            encoding = StrictUtf16Be;
            preambleLen = StrictUtf16Be.Preamble.Length;
            checkRawNul = false;
        }
        else
        {
            encoding = StrictUtf8;
            preambleLen = 0;
            checkRawNul = true;
        }

        var payload = probe[preambleLen..];
        if (checkRawNul)
        {
            if (payload.IndexOf((byte)0) >= 0)
                return false;
        }
        else
        {
            // For UTF-16 LE/BE, reject embedded U+0000 code units aligned to 2-byte boundaries.
            for (int i = 0; i + 1 < payload.Length; i += 2)
            {
                if (payload[i] == 0 && payload[i + 1] == 0)
                    return false;
            }
        }

        return true;
    }

    // Legacy per-line UTF-8 literal stream replaced by SearchUtf8WholeBufferLiteral + SearchUtf8LiteralHandleStreaming.

    private static CandidateSearchOutcome SearchStreamLineByLine(
        StreamReader reader,
        string relativePath,
        CompiledPattern pattern,
        WorkspaceSearchQuery query,
        int fileMatchCap,
        int previewMaxLength,
        ref int regexTimeoutCount,
        CancellationToken cancellation)
    {
        List<WorkspaceSearchMatch>? matches = null;
        bool hasMoreMatches = false;
        bool timedOut = false;
        int matchOrdinal = 0;
        int lineNumber = 0;

        while (reader.ReadLine() is { } line)
        {
            lineNumber++;
            if ((lineNumber & 63) == 0)
                cancellation.ThrowIfCancellationRequested();

            if (line.Contains('\0'))
                return CandidateSearchOutcome.SkippedBinary;

            if (pattern.Regex is not null)
            {
                if (Volatile.Read(ref regexTimeoutCount) >= MaxRegexTimeoutsPerSearch)
                {
                    timedOut = true;
                    break;
                }

                FindRegexMatchesInLine(
                    line,
                    lineNumber,
                    relativePath,
                    pattern,
                    query,
                    fileMatchCap,
                    previewMaxLength,
                    ref matches,
                    ref matchOrdinal,
                    out bool hitCap,
                    out bool lineTimedOut,
                    cancellation);

                if (lineTimedOut)
                {
                    Interlocked.Increment(ref regexTimeoutCount);
                    timedOut = true;
                    break;
                }

                if (hitCap)
                {
                    hasMoreMatches = true;
                    break;
                }
            }
            else
            {
                FindLiteralMatchesInLine(
                    line,
                    lineNumber,
                    relativePath,
                    pattern,
                    query,
                    fileMatchCap,
                    previewMaxLength,
                    ref matches,
                    ref matchOrdinal,
                    out bool hitCap,
                    cancellation);

                if (hitCap)
                {
                    hasMoreMatches = true;
                    break;
                }
            }
        }

        return CandidateSearchOutcome.FromSearched(matches, hasMoreMatches, timedOut);
    }

    private static CandidateSearchOutcome SearchStringLineByLine(
        string text,
        string relativePath,
        CompiledPattern pattern,
        WorkspaceSearchQuery query,
        int fileMatchCap,
        int previewMaxLength,
        ref int regexTimeoutCount,
        CancellationToken cancellation)
    {
        // Fast SIMD reject for literal search on open documents when pattern is absent altogether.
        if (pattern.Regex is null && text.IndexOf(pattern.Literal!, pattern.LiteralComparison) < 0)
            return CandidateSearchOutcome.EmptySearched;

        List<WorkspaceSearchMatch>? matches = null;
        bool hasMoreMatches = false;
        bool timedOut = false;
        int matchOrdinal = 0;
        int lineNumber = 0;
        int pos = 0;

        while (pos < text.Length)
        {
            lineNumber++;
            if ((lineNumber & 63) == 0)
                cancellation.ThrowIfCancellationRequested();

            ReadOnlySpan<char> remaining = text.AsSpan(pos);
            int relBreak = remaining.IndexOfAny(LineBreakChars);
            int lineLen = relBreak < 0 ? remaining.Length : relBreak;
            int lineEnd = pos + lineLen;
            int nextPos;
            if (relBreak < 0)
            {
                nextPos = text.Length;
            }
            else if (text[lineEnd] == '\r' && lineEnd + 1 < text.Length && text[lineEnd + 1] == '\n')
            {
                nextPos = lineEnd + 2;
            }
            else
            {
                nextPos = lineEnd + 1;
            }

            if (pattern.Regex is not null)
            {
                if (Volatile.Read(ref regexTimeoutCount) >= MaxRegexTimeoutsPerSearch)
                {
                    timedOut = true;
                    break;
                }

                string line = pos == 0 && lineEnd == text.Length ? text : text.Substring(pos, lineLen);
                FindRegexMatchesInLine(
                    line,
                    lineNumber,
                    relativePath,
                    pattern,
                    query,
                    fileMatchCap,
                    previewMaxLength,
                    ref matches,
                    ref matchOrdinal,
                    out bool hitCap,
                    out bool lineTimedOut,
                    cancellation);

                if (lineTimedOut)
                {
                    Interlocked.Increment(ref regexTimeoutCount);
                    timedOut = true;
                    break;
                }

                if (hitCap)
                {
                    hasMoreMatches = true;
                    break;
                }
            }
            else
            {
                var needle = pattern.Literal!;
                if (lineLen >= needle.Length &&
                    text.AsSpan(pos, lineLen).IndexOf(needle, pattern.LiteralComparison) >= 0)
                {
                    string line = pos == 0 && lineEnd == text.Length ? text : text.Substring(pos, lineLen);
                    FindLiteralMatchesInLine(
                        line,
                        lineNumber,
                        relativePath,
                        pattern,
                        query,
                        fileMatchCap,
                        previewMaxLength,
                        ref matches,
                        ref matchOrdinal,
                        out bool hitCap,
                        cancellation);

                    if (hitCap)
                    {
                        hasMoreMatches = true;
                        break;
                    }
                }
            }

            pos = nextPos;
        }

        return CandidateSearchOutcome.FromSearched(matches, hasMoreMatches, timedOut);
    }

    private static void FindLiteralMatchesInLine(
        string line,
        int lineNumber,
        string relativePath,
        CompiledPattern pattern,
        WorkspaceSearchQuery query,
        int matchCap,
        int previewMaxLength,
        ref List<WorkspaceSearchMatch>? matches,
        ref int matchOrdinal,
        out bool hitCap,
        CancellationToken cancellation)
    {
        hitCap = false;
        var needle = pattern.Literal!;
        if (needle.Length == 0 || line.Length < needle.Length)
            return;

        int pos = line.IndexOf(needle, 0, pattern.LiteralComparison);
        if (pos < 0)
            return;

        int iterations = 0;
        while (pos >= 0)
        {
            if ((++iterations & 63) == 0)
                cancellation.ThrowIfCancellationRequested();

            int end = pos + needle.Length;
            if (IsInsideSurrogatePair(line, pos) || IsInsideSurrogatePair(line, end))
            {
                pos = pos + 1 <= line.Length - needle.Length
                    ? line.IndexOf(needle, pos + 1, pattern.LiteralComparison)
                    : -1;
                continue;
            }

            if (query.WholeWord && !SatisfiesWholeWord(line, pos, end, pattern.CheckStartWordBoundary, pattern.CheckEndWordBoundary))
            {
                pos = pos + 1 <= line.Length - needle.Length
                    ? line.IndexOf(needle, pos + 1, pattern.LiteralComparison)
                    : -1;
                continue;
            }

            if ((matches?.Count ?? 0) >= matchCap)
            {
                hitCap = true;
                return;
            }

            matches ??= [with(capacity: 4)];
            var matchedText = pattern.LiteralComparison == StringComparison.Ordinal
                ? needle
                : line.Substring(pos, needle.Length);

            matches.Add(CreateSingleLineMatch(
                line,
                lineNumber,
                relativePath,
                matchOrdinal++,
                pos,
                end,
                matchedText,
                query.ReplacementPattern,
                useRegexReplacement: false,
                previewMaxLength,
                capturedGroups: null,
                namedCapturedGroups: null));

            pos = end <= line.Length - needle.Length
                ? line.IndexOf(needle, end, pattern.LiteralComparison)
                : -1;
        }
    }

    private static void FindRegexMatchesInLine(
        string line,
        int lineNumber,
        string relativePath,
        CompiledPattern pattern,
        WorkspaceSearchQuery query,
        int matchCap,
        int previewMaxLength,
        ref List<WorkspaceSearchMatch>? matches,
        ref int matchOrdinal,
        out bool hitCap,
        out bool timedOut,
        CancellationToken cancellation)
    {
        hitCap = false;
        timedOut = false;

        var regex = pattern.Regex!;
        Match current;
        try
        {
            current = regex.Match(line);
        }
        catch (RegexMatchTimeoutException)
        {
            timedOut = true;
            return;
        }

        if (!current.Success)
            return;

        int iterations = 0;
        while (current.Success)
        {
            if ((++iterations & 31) == 0)
                cancellation.ThrowIfCancellationRequested();

            int start = current.Index;
            int end = start + current.Length;

            bool validBoundary = !IsInsideSurrogatePair(line, start) && !IsInsideSurrogatePair(line, end);
            if (validBoundary && pattern.PostFilterWholeWord)
                validBoundary = SatisfiesRegexPostWholeWord(line, start, end);

            if (validBoundary)
            {
                if ((matches?.Count ?? 0) >= matchCap)
                {
                    hitCap = true;
                    return;
                }

                matches ??= [with(capacity: 4)];
                ExtractCaptures(current, pattern.NamedGroupNames, out var capturedGroups, out var namedCapturedGroups);

                matches.Add(CreateSingleLineMatch(
                    line,
                    lineNumber,
                    relativePath,
                    matchOrdinal++,
                    start,
                    end,
                    current.Value,
                    query.ReplacementPattern,
                    useRegexReplacement: true,
                    previewMaxLength,
                    capturedGroups,
                    namedCapturedGroups));
            }

            try
            {
                current = current.NextMatch();
            }
            catch (RegexMatchTimeoutException)
            {
                timedOut = true;
                return;
            }
        }
    }

    private static WorkspaceSearchMatch CreateSingleLineMatch(
        string line,
        int lineNumber,
        string relativePath,
        int matchOrdinal,
        int startOffsetInLine,
        int endOffsetInLine,
        string matchedText,
        string? replacementPattern,
        bool useRegexReplacement,
        int previewMaxLength,
        IReadOnlyList<string?>? capturedGroups,
        IReadOnlyDictionary<string, string?>? namedCapturedGroups)
    {
        int startColumn = startOffsetInLine + 1;
        int endColumn = endOffsetInLine + 1;

        BuildPreviewWindow(
            line,
            lineStart: 0,
            lineEnd: line.Length,
            matchStartInLine: startOffsetInLine,
            matchFirstLineLen: endOffsetInLine - startOffsetInLine,
            previewMaxLength,
            out var lineText,
            out var previewMatchStart,
            out var previewMatchLength);

        var matchId = $"{relativePath}:{lineNumber}:{startColumn}-{lineNumber}:{endColumn}#{matchOrdinal}";

        var result = new WorkspaceSearchMatch(
            MatchId: matchId,
            StartLineNumber: lineNumber,
            StartColumn: startColumn,
            EndLineNumber: lineNumber,
            EndColumn: endColumn,
            LineText: lineText,
            PreviewMatchStart: previewMatchStart,
            PreviewMatchLength: previewMatchLength,
            MatchedText: matchedText,
            ReplacementPreview: null,
            CapturedGroups: capturedGroups,
            NamedCapturedGroups: namedCapturedGroups);

        if (replacementPattern is not null)
        {
            var preview = WorkspaceSearchReplacePlanner.ExpandReplacement(replacementPattern, result, useRegexReplacement);
            result = result with { ReplacementPreview = preview };
        }

        return result;
    }

    private static List<WorkspaceSearchMatch> FindMatchesInText(
        string text,
        string relativePath,
        CompiledPattern pattern,
        WorkspaceSearchQuery query,
        int remainingCapacity,
        int previewMaxLength,
        out bool truncated,
        out bool timedOut,
        CancellationToken cancellation)
    {
        truncated = false;
        timedOut = false;
        if (pattern.Regex is not null)
        {
            return FindRegexMatches(
                text,
                relativePath,
                pattern,
                query,
                remainingCapacity,
                previewMaxLength,
                out truncated,
                out timedOut,
                cancellation);
        }

        return FindLiteralMatches(
            text,
            relativePath,
            pattern,
            query,
            remainingCapacity,
            previewMaxLength,
            out truncated,
            cancellation);
    }

    private static List<WorkspaceSearchMatch> FindLiteralMatches(
        string text,
        string relativePath,
        CompiledPattern pattern,
        WorkspaceSearchQuery query,
        int remainingCapacity,
        int previewMaxLength,
        out bool truncated,
        CancellationToken cancellation)
    {
        truncated = false;
        var needle = pattern.Literal!;
        if (needle.Length == 0 || text.Length < needle.Length)
            return [];

        int pos = text.IndexOf(needle, 0, pattern.LiteralComparison);
        if (pos < 0)
            return [];

        var matches = new List<WorkspaceSearchMatch>();
        int[]? lineStarts = null;
        int matchOrdinal = 0;
        int iterations = 0;

        while (pos >= 0)
        {
            if ((++iterations & 63) == 0)
                cancellation.ThrowIfCancellationRequested();

            int end = pos + needle.Length;

            if (IsInsideSurrogatePair(text, pos) || IsInsideSurrogatePair(text, end))
            {
                pos = pos + 1 <= text.Length - needle.Length
                    ? text.IndexOf(needle, pos + 1, pattern.LiteralComparison)
                    : -1;
                continue;
            }

            if (query.WholeWord && !SatisfiesWholeWord(text, pos, end, pattern.CheckStartWordBoundary, pattern.CheckEndWordBoundary))
            {
                pos = pos + 1 <= text.Length - needle.Length
                    ? text.IndexOf(needle, pos + 1, pattern.LiteralComparison)
                    : -1;
                continue;
            }

            if (matches.Count >= remainingCapacity)
            {
                truncated = true;
                break;
            }

            lineStarts ??= BuildLineStarts(text);
            matches.Add(CreateMatch(
                text,
                lineStarts,
                relativePath,
                matchOrdinal++,
                pos,
                end,
                query.ReplacementPattern,
                useRegexReplacement: false,
                previewMaxLength,
                capturedGroups: null,
                namedCapturedGroups: null));

            pos = end <= text.Length - needle.Length
                ? text.IndexOf(needle, end, pattern.LiteralComparison)
                : -1;
        }

        return matches;
    }

    private static List<WorkspaceSearchMatch> FindRegexMatches(
        string text,
        string relativePath,
        CompiledPattern pattern,
        WorkspaceSearchQuery query,
        int remainingCapacity,
        int previewMaxLength,
        out bool truncated,
        out bool timedOut,
        CancellationToken cancellation)
    {
        truncated = false;
        timedOut = false;
        var regex = pattern.Regex!;
        Match current;
        try
        {
            current = regex.Match(text);
        }
        catch (RegexMatchTimeoutException)
        {
            timedOut = true;
            return [];
        }

        if (!current.Success)
            return [];

        var matches = new List<WorkspaceSearchMatch>();
        int[]? lineStarts = null;
        int matchOrdinal = 0;
        int iterations = 0;

        while (current.Success)
        {
            if ((++iterations & 31) == 0)
                cancellation.ThrowIfCancellationRequested();

            int start = current.Index;
            int end = start + current.Length;

            bool validBoundary = !IsInsideSurrogatePair(text, start) && !IsInsideSurrogatePair(text, end);
            if (validBoundary && pattern.PostFilterWholeWord)
            {
                validBoundary = SatisfiesRegexPostWholeWord(text, start, end);
            }

            if (validBoundary)
            {
                if (matches.Count >= remainingCapacity)
                {
                    truncated = true;
                    break;
                }

                lineStarts ??= BuildLineStarts(text);
                ExtractCaptures(current, pattern.NamedGroupNames, out var capturedGroups, out var namedCapturedGroups);

                matches.Add(CreateMatch(
                    text,
                    lineStarts,
                    relativePath,
                    matchOrdinal++,
                    start,
                    end,
                    query.ReplacementPattern,
                    useRegexReplacement: true,
                    previewMaxLength,
                    capturedGroups,
                    namedCapturedGroups));
            }

            try
            {
                current = current.NextMatch();
            }
            catch (RegexMatchTimeoutException)
            {
                timedOut = true;
                break;
            }
        }

        return matches;
    }

    private static void ExtractCaptures(
        Match regexMatch,
        string[] namedGroupNames,
        out IReadOnlyList<string?>? capturedGroups,
        out IReadOnlyDictionary<string, string?>? namedCapturedGroups)
    {
        int groupCount = regexMatch.Groups.Count;
        if (groupCount <= 1)
        {
            capturedGroups = null;
        }
        else
        {
            var array = new string?[groupCount];
            for (int g = 0; g < groupCount; g++)
            {
                var grp = regexMatch.Groups[g];
                array[g] = grp.Success ? grp.Value : null;
            }
            capturedGroups = array;
        }

        if (namedGroupNames.Length == 0)
        {
            namedCapturedGroups = null;
        }
        else
        {
            var dict = new Dictionary<string, string?>(namedGroupNames.Length, StringComparer.Ordinal);
            for (int n = 0; n < namedGroupNames.Length; n++)
            {
                var name = namedGroupNames[n];
                var grp = regexMatch.Groups[name];
                dict[name] = grp.Success ? grp.Value : null;
            }
            namedCapturedGroups = dict;
        }
    }

    private static WorkspaceSearchMatch CreateMatch(
        string text,
        int[] lineStarts,
        string relativePath,
        int matchOrdinal,
        int startOffset,
        int endOffset,
        string? replacementPattern,
        bool useRegexReplacement,
        int previewMaxLength,
        IReadOnlyList<string?>? capturedGroups,
        IReadOnlyDictionary<string, string?>? namedCapturedGroups)
    {
        var (startLineIndex, startLineNumber, startColumn) = OffsetToLineColumn(lineStarts, startOffset);
        var (_, endLineNumber, endColumn) = OffsetToLineColumn(lineStarts, endOffset);

        int lineStart = lineStarts[startLineIndex];
        int lineEnd = startLineIndex + 1 < lineStarts.Length
            ? lineStarts[startLineIndex + 1] - 1
            : text.Length;

        int matchStartInLine = startOffset - lineStart;
        int matchEndOnStartLine = Math.Min(endOffset, lineEnd);
        int matchFirstLineLen = Math.Max(0, matchEndOnStartLine - startOffset);

        BuildPreviewWindow(
            text,
            lineStart,
            lineEnd,
            matchStartInLine,
            matchFirstLineLen,
            previewMaxLength,
            out var lineText,
            out var previewMatchStart,
            out var previewMatchLength);

        var matchedText = text.Substring(startOffset, endOffset - startOffset);
        var matchId = $"{relativePath}:{startLineNumber}:{startColumn}-{endLineNumber}:{endColumn}#{matchOrdinal}";

        var result = new WorkspaceSearchMatch(
            MatchId: matchId,
            StartLineNumber: startLineNumber,
            StartColumn: startColumn,
            EndLineNumber: endLineNumber,
            EndColumn: endColumn,
            LineText: lineText,
            PreviewMatchStart: previewMatchStart,
            PreviewMatchLength: previewMatchLength,
            MatchedText: matchedText,
            ReplacementPreview: null,
            CapturedGroups: capturedGroups,
            NamedCapturedGroups: namedCapturedGroups);

        if (replacementPattern is not null)
        {
            var preview = WorkspaceSearchReplacePlanner.ExpandReplacement(replacementPattern, result, useRegexReplacement);
            result = result with { ReplacementPreview = preview };
        }

        return result;
    }

    private static void BuildPreviewWindow(
        string text,
        int lineStart,
        int lineEnd,
        int matchStartInLine,
        int matchFirstLineLen,
        int previewMaxLength,
        out string lineText,
        out int previewMatchStart,
        out int previewMatchLength)
    {
        int lineLen = lineEnd - lineStart;
        if (lineLen <= previewMaxLength)
        {
            lineText = lineStart == 0 && lineEnd == text.Length
                ? text
                : text.Substring(lineStart, lineLen);
            previewMatchStart = matchStartInLine;
            previewMatchLength = Math.Clamp(matchFirstLineLen, 0, lineLen - matchStartInLine);
            return;
        }

        int contextBefore = Math.Min(60, previewMaxLength / 4);
        int winStart = Math.Max(0, matchStartInLine - contextBefore);
        int winEnd = Math.Min(lineLen, winStart + previewMaxLength);

        // Keep UTF-16 surrogate pairs intact at window boundaries.
        if (winStart > 0 && IsInsideSurrogatePair(text, lineStart + winStart))
            winStart--;
        if (winEnd < lineLen && IsInsideSurrogatePair(text, lineStart + winEnd))
            winEnd--;

        bool hasPrefix = winStart > 0;
        bool hasSuffix = winEnd < lineLen;
        int prefixLen = hasPrefix ? 3 : 0;

        var slice = text.Substring(lineStart + winStart, Math.Max(0, winEnd - winStart));
        lineText = (hasPrefix ? "..." : string.Empty) + slice + (hasSuffix ? "..." : string.Empty);

        previewMatchStart = prefixLen + Math.Max(0, matchStartInLine - winStart);
        int visibleEnd = Math.Min(winEnd, matchStartInLine + matchFirstLineLen);
        previewMatchLength = Math.Max(0, visibleEnd - Math.Max(winStart, matchStartInLine));
    }

    private static int[] BuildLineStarts(string normalizedText)
    {
        List<int> starts = [with(capacity: 64), 0];
        ReadOnlySpan<char> span = normalizedText.AsSpan();
        int offset = 0;
        while (offset < span.Length)
        {
            int rel = span.Slice(offset).IndexOf('\n');
            if (rel < 0)
                break;
            offset += rel + 1;
            starts.Add(offset);
        }
        return [.. starts];
    }

    private static (int LineIndex, int LineNumber, int Column) OffsetToLineColumn(int[] lineStarts, int offset)
    {
        int idx = Array.BinarySearch(lineStarts, offset);
        int lineIndex = idx >= 0 ? idx : (~idx) - 1;
        int lineNumber = lineIndex + 1;
        int column = (offset - lineStarts[lineIndex]) + 1;
        return (lineIndex, lineNumber, column);
    }

    private static string NormalizeLineEndings(string text)
    {
        if (!text.Contains('\r'))
            return text;

        var lf = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        return lf.Contains('\r') ? lf.Replace('\r', '\n') : lf;
    }

    private static bool IsInsideSurrogatePair(string text, int offset) =>
        offset > 0 && offset < text.Length &&
        char.IsHighSurrogate(text[offset - 1]) &&
        char.IsLowSurrogate(text[offset]);

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static bool SatisfiesWholeWord(string text, int start, int end, bool checkStart, bool checkEnd)
    {
        if (checkStart && start > 0 && IsWordChar(text[start - 1]))
            return false;
        if (checkEnd && end < text.Length && IsWordChar(text[end]))
            return false;
        return true;
    }

    private static bool SatisfiesRegexPostWholeWord(string text, int start, int end)
    {
        if (end <= start)
            return true;
        bool checkStart = IsWordChar(text[start]);
        bool checkEnd = IsWordChar(text[end - 1]);
        return SatisfiesWholeWord(text, start, end, checkStart, checkEnd);
    }

    private static bool TryCompilePattern(
        WorkspaceSearchQuery query,
        out CompiledPattern? compiled,
        out string? error)
    {
        if (!query.UseRegex)
        {
            var normalizedNeedle = NormalizeLineEndings(query.Pattern);
            var comparison = query.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            bool checkStart = IsWordChar(normalizedNeedle[0]);
            bool checkEnd = IsWordChar(normalizedNeedle[^1]);
            bool requiresMultiline = normalizedNeedle.Contains('\n');

            byte[]? utf8ExactBytes = null;
            byte[]? utf8AsciiLowerBytes = null;
            int utf8RareAnchorOffset = 0;
            int utf8RareAnchorExactByte = -1;
            SearchValues<byte>? utf8RareAnchorValues = null;
            int utf8SecondAnchorOffset = -1;
            byte utf8SecondAnchorLower = 0;

            if (!requiresMultiline)
            {
                if (query.MatchCase)
                {
                    utf8ExactBytes = StrictUtf8.GetBytes(normalizedNeedle);
                }
                else if (Ascii.IsValid(normalizedNeedle))
                {
                    var lower = new byte[normalizedNeedle.Length];
                    bool hasAsciiLetter = false;
                    for (int i = 0; i < normalizedNeedle.Length; i++)
                    {
                        byte b = (byte)normalizedNeedle[i];
                        if (b is >= (byte)'A' and <= (byte)'Z')
                        {
                            lower[i] = (byte)(b + 32);
                            hasAsciiLetter = true;
                        }
                        else
                        {
                            lower[i] = b;
                            if (b is >= (byte)'a' and <= (byte)'z')
                                hasAsciiLetter = true;
                        }
                    }

                    if (!hasAsciiLetter)
                    {
                        utf8ExactBytes = lower;
                    }
                    else
                    {
                        utf8AsciiLowerBytes = lower;
                        SelectRareAsciiAnchors(
                            lower,
                            out utf8RareAnchorOffset,
                            out utf8RareAnchorExactByte,
                            out utf8RareAnchorValues,
                            out utf8SecondAnchorOffset,
                            out utf8SecondAnchorLower);
                    }
                }
            }

            compiled = new CompiledPattern(
                Literal: normalizedNeedle,
                LiteralComparison: comparison,
                CheckStartWordBoundary: checkStart,
                CheckEndWordBoundary: checkEnd,
                Regex: null,
                PostFilterWholeWord: false,
                RequiresMultilineText: requiresMultiline,
                NamedGroupNames: [],
                Utf8ExactBytes: utf8ExactBytes,
                Utf8AsciiLowerBytes: utf8AsciiLowerBytes,
                Utf8RareAnchorOffset: utf8RareAnchorOffset,
                Utf8RareAnchorExactByte: utf8RareAnchorExactByte,
                Utf8RareAnchorValues: utf8RareAnchorValues,
                Utf8SecondAnchorOffset: utf8SecondAnchorOffset,
                Utf8SecondAnchorLower: utf8SecondAnchorLower);
            error = null;
            return true;
        }

        var options = RegexOptions.Multiline | RegexOptions.CultureInvariant;
        if (!query.MatchCase)
            options |= RegexOptions.IgnoreCase;

        // Always validate the raw user pattern first so invalid-regex error messages reflect user input directly.
        Regex rawRegex;
        try
        {
            rawRegex = new Regex(query.Pattern, options, RegexMatchTimeout);
        }
        catch (ArgumentException ex)
        {
            compiled = null;
            error = ex.Message;
            return false;
        }

        Regex effectiveRegex = rawRegex;
        bool postFilterWholeWord = false;
        if (query.WholeWord)
        {
            try
            {
                effectiveRegex = new Regex($"(?<!\\w)(?:{query.Pattern})(?!\\w)", options, RegexMatchTimeout);
            }
            catch (ArgumentException)
            {
                // Fallback when inline regex flags like (?x) with trailing comments interact with wrapper.
                effectiveRegex = rawRegex;
                postFilterWholeWord = true;
            }
        }

        var namedGroups = effectiveRegex
            .GetGroupNames()
            .Where(static name => !int.TryParse(name, out _))
            .ToArray();

        compiled = new CompiledPattern(
            Literal: null,
            LiteralComparison: StringComparison.Ordinal,
            CheckStartWordBoundary: false,
            CheckEndWordBoundary: false,
            Regex: effectiveRegex,
            PostFilterWholeWord: postFilterWholeWord,
            RequiresMultilineText: PatternMayMatchNewline(query.Pattern),
            NamedGroupNames: namedGroups,
            Utf8ExactBytes: null,
            Utf8AsciiLowerBytes: null,
            Utf8RareAnchorOffset: 0,
            Utf8RareAnchorExactByte: -1,
            Utf8RareAnchorValues: null,
            Utf8SecondAnchorOffset: -1,
            Utf8SecondAnchorLower: 0);
        error = null;
        return true;
    }

    private static void SelectRareAsciiAnchors(
        ReadOnlySpan<byte> lower,
        out int anchorOffset,
        out int anchorExactByte,
        out SearchValues<byte>? anchorValues,
        out int secondOffset,
        out byte secondLower)
    {
        var freq = AsciiCodeFrequency;
        int bestIdx = 0;
        int bestScore = int.MaxValue;
        for (int i = 0; i < lower.Length; i++)
        {
            byte b = lower[i];
            int score = b < freq.Length ? freq[b] : 255;
            bool isLetter = b is >= (byte)'a' and <= (byte)'z';
            if (!isLetter)
                score -= 35; // Single-byte hardware IndexOf(byte) is ~2x faster than 2-byte IndexOfAny.
            if (score < bestScore)
            {
                bestScore = score;
                bestIdx = i;
            }
        }

        anchorOffset = bestIdx;
        byte bestByte = lower[bestIdx];
        if (bestByte is >= (byte)'a' and <= (byte)'z')
        {
            anchorExactByte = -1;
            anchorValues = SearchValues.Create([bestByte, (byte)(bestByte - 32)]);
        }
        else
        {
            anchorExactByte = bestByte;
            anchorValues = null;
        }

        secondOffset = -1;
        secondLower = 0;
        if (lower.Length < 2)
            return;

        int secondBestIdx = -1;
        int secondBestScore = int.MaxValue;
        for (int i = 0; i < lower.Length; i++)
        {
            if (i == bestIdx)
                continue;
            byte b = lower[i];
            int score = b < freq.Length ? freq[b] : 255;
            if (b is < (byte)'a' or > (byte)'z')
                score -= 15;
            if (b == bestByte)
                score += 60; // Prefer a distinct guard byte when possible.
            if (score < secondBestScore)
            {
                secondBestScore = score;
                secondBestIdx = i;
            }
        }

        if (secondBestIdx >= 0)
        {
            secondOffset = secondBestIdx;
            secondLower = lower[secondBestIdx];
        }
    }

    private static bool PatternMayMatchNewline(string pattern)
    {
        for (int i = 0; i < pattern.Length; i++)
        {
            char c = pattern[i];
            if (c is '\n' or '\r')
                return true;

            if (c == '\\' && i + 1 < pattern.Length)
            {
                char next = pattern[++i];
                if (MultilineEscapeChars.Contains(next))
                    return true;
                continue;
            }

            if (c == '[' && i + 1 < pattern.Length && pattern[i + 1] == '^')
                return true;

            if (c == '(' && i + 1 < pattern.Length && pattern[i + 1] == '?')
            {
                int j = i + 2;
                bool negated = false;
                while (j < pattern.Length)
                {
                    char opt = pattern[j];
                    if (opt == '-')
                    {
                        negated = true;
                        j++;
                        continue;
                    }

                    if (opt is 'i' or 'm' or 'n' or 's' or 'x')
                    {
                        if (opt == 's' && !negated)
                            return true;
                        j++;
                        continue;
                    }

                    break;
                }
            }
        }

        return false;
    }

    private static HashSet<string> CollectExplicitlyIncludedDirectorySegments(string? includeGlob)
    {
        HashSet<string> segments = [with(StringComparer.OrdinalIgnoreCase)];
        if (string.IsNullOrWhiteSpace(includeGlob))
            return segments;

        var rawPatterns = SearchGlobFilter.SplitGlobList(includeGlob);
        for (int p = 0; p < rawPatterns.Count; p++)
        {
            var raw = rawPatterns[p];
            if (raw.StartsWith('!'))
                continue;

            var normalized = raw.Replace('\\', '/').Trim();
            while (normalized.StartsWith("./", StringComparison.Ordinal))
                normalized = normalized[2..];
            normalized = normalized.TrimStart('/');

            bool hasSlash = normalized.Contains('/');
            var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                var part = parts[i];
                if (part.AsSpan().IndexOfAny(GlobMetaChars) >= 0)
                    continue;
                if (hasSlash || i < parts.Length - 1 || normalized.EndsWith('/'))
                    segments.Add(part);
                else if (!part.Contains('.') || part.StartsWith('.'))
                    segments.Add(part);
            }
        }

        return segments;
    }

    private static bool HasNegatedGlobRule(string? excludeGlob)
    {
        if (string.IsNullOrWhiteSpace(excludeGlob))
            return false;

        var rules = SearchGlobFilter.SplitGlobList(excludeGlob);
        for (int i = 0; i < rules.Count; i++)
        {
            if (rules[i].StartsWith('!'))
                return true;
        }

        return false;
    }

    private static string? BuildEffectiveExcludeGlob(
        WorkspaceSearchQuery query,
        HashSet<string> explicitlyIncludedSegments)
    {
        if (!query.UseDefaultExcludes && !query.UseIgnoreFiles)
            return query.ExcludeGlob;

        string[] extraDirs = query.UseDefaultExcludes
            ? ExtraDefaultExcludedDirectories
            : HeavyBuildAndCacheDirectories;

        List<string> prefixes = [with(capacity: extraDirs.Length)];
        for (int i = 0; i < extraDirs.Length; i++)
        {
            var dir = extraDirs[i];
            if (!explicitlyIncludedSegments.Contains(dir))
                prefixes.Add(dir + "/");
        }

        if (prefixes.Count == 0)
            return query.ExcludeGlob;

        var extra = string.Join(',', prefixes);
        return string.IsNullOrWhiteSpace(query.ExcludeGlob)
            ? extra
            : $"{extra},{query.ExcludeGlob}";
    }

    private static HashSet<string>? BuildBaseFastPrunedDirectories(
        WorkspaceSearchQuery query,
        HashSet<string> explicitlyIncludedSegments,
        bool hasExcludeNegation)
    {
        if (hasExcludeNegation || (!query.UseDefaultExcludes && !query.UseIgnoreFiles))
            return null;

        HashSet<string> pruned = [with(StringComparer.OrdinalIgnoreCase)];
        if (query.UseDefaultExcludes)
        {
            foreach (var dir in SearchGlobFilter.DefaultExcludedDirectories)
            {
                if (!explicitlyIncludedSegments.Contains(dir))
                    pruned.Add(dir);
            }
        }

        for (int i = 0; i < HeavyBuildAndCacheDirectories.Length; i++)
        {
            var dir = HeavyBuildAndCacheDirectories[i];
            if (!explicitlyIncludedSegments.Contains(dir))
                pruned.Add(dir);
        }

        return pruned.Count > 0 ? pruned : null;
    }

    private static SearchGlobFilter BuildGlobFilterWithIgnoreFiles(
        string root,
        string? includeGlob,
        string? excludeGlob,
        bool useDefaultExcludes,
        HashSet<string>? baseFastPrunedDirs,
        HashSet<string> explicitlyIncludedSegments,
        bool hasExcludeNegation,
        out HashSet<string>? rootFastPrunedDirs)
    {
        var extraExcludes = new List<string>();
        var extraSimpleDirs = !hasExcludeNegation ? new List<string>() : null;
        ReadIgnoreFilePatterns(Path.Combine(root, ".gitignore"), extraExcludes, extraSimpleDirs);
        ReadIgnoreFilePatterns(Path.Combine(root, ".ignore"), extraExcludes, extraSimpleDirs);

        if (extraSimpleDirs is { Count: > 0 })
        {
            rootFastPrunedDirs = baseFastPrunedDirs is not null
                ? [with(capacity: baseFastPrunedDirs.Count + extraSimpleDirs.Count, comparer: StringComparer.OrdinalIgnoreCase), .. baseFastPrunedDirs]
                : [with(capacity: extraSimpleDirs.Count, comparer: StringComparer.OrdinalIgnoreCase)];
            for (int i = 0; i < extraSimpleDirs.Count; i++)
            {
                var dir = extraSimpleDirs[i];
                if (!explicitlyIncludedSegments.Contains(dir))
                    rootFastPrunedDirs.Add(dir);
            }
        }
        else
        {
            rootFastPrunedDirs = baseFastPrunedDirs;
        }

        if (extraExcludes.Count == 0)
            return SearchGlobFilter.Create(includeGlob, excludeGlob, useDefaultExcludes);

        var combined = string.IsNullOrWhiteSpace(excludeGlob)
            ? string.Join(',', extraExcludes)
            : $"{excludeGlob},{string.Join(',', extraExcludes)}";
        return SearchGlobFilter.Create(includeGlob, combined, useDefaultExcludes);
    }

    private static void ReadIgnoreFilePatterns(
        string ignoreFilePath,
        List<string> target,
        List<string>? simpleDirectoryNames)
    {
        if (!File.Exists(ignoreFilePath))
            return;

        try
        {
            using var reader = new StreamReader(ignoreFilePath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            int readLines = 0;
            while (readLines < 512 && reader.ReadLine() is { } rawLine)
            {
                readLines++;
                var line = rawLine.Trim();
                if (line.Length == 0 || line[0] == '#' || line[0] == '!')
                    continue;
                if (line.Contains(',', StringComparison.Ordinal))
                    continue;

                bool dirOnly = line.EndsWith('/');
                var trimmed = line.TrimStart('/').TrimEnd('/');
                if (trimmed.Length == 0)
                    continue;

                if (dirOnly)
                {
                    target.Add($"**/{trimmed}/**");
                    target.Add($"{trimmed}/**");
                    if (simpleDirectoryNames is not null &&
                        !trimmed.Contains('/') &&
                        trimmed.AsSpan().IndexOfAny(GlobMetaChars) < 0)
                    {
                        simpleDirectoryNames.Add(trimmed);
                    }
                }
                else if (trimmed.Contains('/', StringComparison.Ordinal))
                {
                    target.Add(trimmed);
                    target.Add($"{trimmed}/**");
                }
                else
                {
                    target.Add($"**/{trimmed}");
                    target.Add($"**/{trimmed}/**");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            // Ignore unreadable ignore files.
        }
    }

    private static string ResolveRealPathSafe(string fullPath)
    {
        try
        {
            var target = Directory.ResolveLinkTarget(fullPath, returnFinalTarget: true)
                ?? File.ResolveLinkTarget(fullPath, returnFinalTarget: true);
            return target is not null ? NormalizePath(target.FullName) : fullPath;
        }
        catch
        {
            return fullPath;
        }
    }

    private static List<string> NormalizeRoots(IReadOnlyList<string> workspaceRoots)
    {
        HashSet<string> seen = [with(capacity: workspaceRoots.Count, comparer: Documents.PathComparer)];
        List<string> result = [with(capacity: workspaceRoots.Count)];
        for (int i = 0; i < workspaceRoots.Count; i++)
        {
            var raw = workspaceRoots[i];
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var normalized = NormalizeDirectoryRoot(raw);
            if (seen.Add(normalized))
                result.Add(normalized);
        }

        return result;
    }

    private static Dictionary<string, OpenDocumentSearchOverlay>? NormalizeOpenDocuments(
        IReadOnlyDictionary<string, OpenDocumentSearchOverlay>? openDocuments)
    {
        if (openDocuments is null || openDocuments.Count == 0)
            return null;

        var map = new Dictionary<string, OpenDocumentSearchOverlay>(openDocuments.Count, Documents.PathComparer);
        foreach (var (path, overlay) in openDocuments)
        {
            if (string.IsNullOrWhiteSpace(path) || overlay is null)
                continue;
            map[NormalizePath(path)] = overlay;
        }
        return map;
    }

    private static string NormalizePath(string path) => Path.GetFullPath(path);

    private static string NormalizeDirectoryRoot(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full);
        if (root is not null && Documents.PathComparer.Equals(full, root))
            return full;
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static string? FindOwningRoot(string fullPath, string[] rootsLongestFirst)
    {
        for (int i = 0; i < rootsLongestFirst.Length; i++)
        {
            if (IsPathUnderRoot(fullPath, rootsLongestFirst[i]))
                return rootsLongestFirst[i];
        }
        return null;
    }

    private static bool IsPathUnderRoot(string fullPath, string normalizedRoot)
    {
        if (fullPath.Length <= normalizedRoot.Length)
            return false;

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!fullPath.StartsWith(normalizedRoot, comparison))
            return false;

        // If normalizedRoot already ends with a separator (e.g. "/" or "C:\"), any child path under it matches.
        char lastRootChar = normalizedRoot[^1];
        if (lastRootChar == Path.DirectorySeparatorChar || lastRootChar == Path.AltDirectorySeparatorChar)
            return true;

        char boundary = fullPath[normalizedRoot.Length];
        return boundary == Path.DirectorySeparatorChar || boundary == Path.AltDirectorySeparatorChar;
    }

    private static string ComputeRelativePath(string root, string fullPath) =>
        Path.GetRelativePath(root, fullPath).Replace('\\', '/');

    private readonly record struct DirEntry(string Name, bool IsDirectory, bool IsSymlink, long Length);

    private readonly record struct SearchCandidate(
        string FullPath,
        string RelativePath,
        string OwningRoot,
        OpenDocumentSearchOverlay? Overlay,
        long KnownLength);

    private sealed class SearchWorkerScratch : IDisposable
    {
        private byte[]? readBuffer;
        private char[]? decodeCharBuffer;

        public byte[] EnsureReadBuffer(int requiredLength)
        {
            if (readBuffer is null || readBuffer.Length < requiredLength)
            {
                if (readBuffer is not null)
                    ArrayPool<byte>.Shared.Return(readBuffer);
                readBuffer = ArrayPool<byte>.Shared.Rent(Math.Max(InitialWorkerReadBufferBytes, requiredLength));
            }
            return readBuffer;
        }

        public char[] EnsureDecodeCharBuffer(int requiredLength)
        {
            if (decodeCharBuffer is null || decodeCharBuffer.Length < requiredLength)
            {
                if (decodeCharBuffer is not null)
                    ArrayPool<char>.Shared.Return(decodeCharBuffer);
                decodeCharBuffer = ArrayPool<char>.Shared.Rent(Math.Max(4096, requiredLength));
            }
            return decodeCharBuffer;
        }

        public void Dispose()
        {
            if (readBuffer is not null)
            {
                ArrayPool<byte>.Shared.Return(readBuffer);
                readBuffer = null;
            }
            if (decodeCharBuffer is not null)
            {
                ArrayPool<char>.Shared.Return(decodeCharBuffer);
                decodeCharBuffer = null;
            }
        }
    }

    private enum CandidateOutcomeKind : byte
    {
        Searched = 0,
        SkippedBinary = 1,
        SkippedLarge = 2,
        IoError = 3,
    }

    private readonly record struct CandidateSearchOutcome(
        CandidateOutcomeKind Kind,
        List<WorkspaceSearchMatch>? Matches,
        bool HasMoreMatches,
        bool TimedOut)
    {
        public static CandidateSearchOutcome EmptySearched => new(CandidateOutcomeKind.Searched, null, false, false);
        public static CandidateSearchOutcome SkippedBinary => new(CandidateOutcomeKind.SkippedBinary, null, false, false);
        public static CandidateSearchOutcome SkippedLarge => new(CandidateOutcomeKind.SkippedLarge, null, false, false);
        public static CandidateSearchOutcome IoError => new(CandidateOutcomeKind.IoError, null, false, false);

        public static CandidateSearchOutcome FromSearched(
            List<WorkspaceSearchMatch>? matches,
            bool hasMoreMatches,
            bool timedOut) =>
            new(CandidateOutcomeKind.Searched, matches is { Count: > 0 } ? matches : null, hasMoreMatches, timedOut);
    }

    private sealed class PrebufferedStream(byte[] prefix, int offset, int count, Stream inner) : Stream
    {
        private int prefixPos = offset;
        private readonly int prefixEnd = offset + count;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int available = prefixEnd - prefixPos;
            if (available > 0)
            {
                int copy = Math.Min(available, buffer.Length);
                prefix.AsSpan(prefixPos, copy).CopyTo(buffer);
                prefixPos += copy;
                return copy;
            }

            return inner.Read(buffer);
        }
    }

    private sealed record CompiledPattern(
        string? Literal,
        StringComparison LiteralComparison,
        bool CheckStartWordBoundary,
        bool CheckEndWordBoundary,
        Regex? Regex,
        bool PostFilterWholeWord,
        bool RequiresMultilineText,
        string[] NamedGroupNames,
        byte[]? Utf8ExactBytes,
        byte[]? Utf8AsciiLowerBytes,
        int Utf8RareAnchorOffset,
        int Utf8RareAnchorExactByte,
        SearchValues<byte>? Utf8RareAnchorValues,
        int Utf8SecondAnchorOffset,
        byte Utf8SecondAnchorLower);
}

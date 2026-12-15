using System.Buffers;
using System.IO.Enumeration;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Unicode;
using AwA.Code.Core.Editing;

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
    private const int MaxRegexTimeoutsPerSearch = 8;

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
                        candidates.Add(new SearchCandidate(fullPath, relativePath, owningRoot, overlay));
                    }
                    else
                    {
                        candidates.Add(new SearchCandidate(fullPath, relativePath, owningRoot, Overlay: null));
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

                remainingOverlays.Add(new SearchCandidate(fullPath, relativePath, owningRoot, overlay));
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
            int maxDegree = Math.Clamp(Environment.ProcessorCount, 2, 8);
            int firstBatchSize = Math.Max(16, maxDegree * 2);
            int steadyBatchSize = maxDegree * 8;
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
                            ref regexTimeoutCount,
                            cancellation);
                    }
                }
                else
                {
                    Parallel.For(0, batchCount, parallelOptions, i =>
                    {
                        outcomes[i] = EvaluateCandidate(
                            candidates[batchStart + i],
                            query,
                            pattern,
                            batchMatchCap,
                            maxFileSizeBytes,
                            previewMaxLength,
                            ref regexTimeoutCount,
                            cancellation);
                    });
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
                    IsSymlink: (entry.Attributes & FileAttributes.ReparsePoint) != 0),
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

        return SearchDiskFile(
            candidate,
            query,
            pattern,
            fileMatchCap,
            maxFileSizeBytes,
            previewMaxLength,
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
        ref int regexTimeoutCount,
        CancellationToken cancellation)
    {
        try
        {
            using var stream = new FileStream(
                candidate.FullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: StreamReaderBufferBytes,
                FileOptions.SequentialScan);

            long length = stream.Length;
            if (length > maxFileSizeBytes)
                return CandidateSearchOutcome.SkippedLarge;

            if (length == 0)
                return CandidateSearchOutcome.EmptySearched;

            // Fast 4KB binary probe before committing to streaming the rest of the file.
            // Keep probeBuffer rented so we reuse the already-read prefix with zero stream rewind.
            int targetProbe = (int)Math.Min(BinaryProbeBytes, length);
            byte[] probeBuffer = ArrayPool<byte>.Shared.Rent(BinaryProbeBytes);
            try
            {
                int probeRead = 0;
                while (probeRead < targetProbe)
                {
                    cancellation.ThrowIfCancellationRequested();
                    int n = stream.Read(probeBuffer, probeRead, targetProbe - probeRead);
                    if (n == 0)
                        break;
                    probeRead += n;
                }

                if (!TryDetectEncodingAndProbeBinary(probeBuffer.AsSpan(0, probeRead), out var encoding, out int preambleLen))
                    return CandidateSearchOutcome.SkippedBinary;

                bool probeExhausted = probeRead < targetProbe || probeRead == length;
                bool isUtf8 = ReferenceEquals(encoding, StrictUtf8) || ReferenceEquals(encoding, StrictUtf8Bom);

                if (isUtf8 && !pattern.RequiresMultilineText && pattern.Regex is null)
                {
                    return SearchUtf8LiteralStream(
                        stream,
                        probeBuffer,
                        preambleLen,
                        probeRead,
                        probeExhausted,
                        candidate.RelativePath,
                        pattern,
                        query,
                        fileMatchCap,
                        previewMaxLength,
                        cancellation);
                }

                using Stream inputStream = probeExhausted
                    ? new MemoryStream(probeBuffer, preambleLen, probeRead - preambleLen, writable: false)
                    : new PrebufferedStream(probeBuffer, preambleLen, probeRead - preambleLen, stream);

                using var reader = new StreamReader(
                    inputStream,
                    encoding,
                    detectEncodingFromByteOrderMarks: false,
                    bufferSize: probeExhausted ? Math.Max(128, probeRead - preambleLen) : StreamReaderBufferBytes,
                    leaveOpen: true);

                if (!pattern.RequiresMultilineText)
                {
                    return SearchStreamLineByLine(
                        reader,
                        candidate.RelativePath,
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
            finally
            {
                ArrayPool<byte>.Shared.Return(probeBuffer);
            }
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

    private enum Utf8LineOutcome : byte
    {
        Continue = 0,
        HitCap = 1,
        Binary = 2,
    }

    private static CandidateSearchOutcome SearchUtf8LiteralStream(
        Stream stream,
        byte[] probeBuffer,
        int preambleLen,
        int probeRead,
        bool probeExhausted,
        string relativePath,
        CompiledPattern pattern,
        WorkspaceSearchQuery query,
        int fileMatchCap,
        int previewMaxLength,
        CancellationToken cancellation)
    {
        byte[] workBuf;
        bool ownsWorkBuf;
        int pos;
        int buffered;
        bool eof;

        if (probeExhausted)
        {
            workBuf = probeBuffer;
            ownsWorkBuf = false;
            pos = preambleLen;
            buffered = probeRead;
            eof = true;
        }
        else
        {
            int initialLen = probeRead - preambleLen;
            workBuf = ArrayPool<byte>.Shared.Rent(Math.Max(StreamReaderBufferBytes, initialLen));
            ownsWorkBuf = true;
            if (initialLen > 0)
                Buffer.BlockCopy(probeBuffer, preambleLen, workBuf, 0, initialLen);
            pos = 0;
            buffered = initialLen;
            eof = false;
        }

        char[]? decodeCharBuf = null;
        List<WorkspaceSearchMatch>? matches = null;
        bool hasMoreMatches = false;
        int matchOrdinal = 0;
        int lineNumber = 0;

        try
        {
            while (true)
            {
                ReadOnlySpan<byte> remaining = workBuf.AsSpan(pos, buffered - pos);
                int relBreak = remaining.IndexOfAny(LineBreakBytes);

                if (relBreak >= 0)
                {
                    // If '\r' is the final byte in the current buffer and more data may follow,
                    // refill before finalizing so a split '\r\n' is consumed as a single line break.
                    if (remaining[relBreak] == (byte)'\r' && relBreak == remaining.Length - 1 && !eof)
                    {
                        // Fall through to compact & refill.
                    }
                    else
                    {
                        ReadOnlySpan<byte> lineBytes = remaining.Slice(0, relBreak);
                        int advance = remaining[relBreak] == (byte)'\r' &&
                                      relBreak + 1 < remaining.Length &&
                                      remaining[relBreak + 1] == (byte)'\n'
                            ? relBreak + 2
                            : relBreak + 1;
                        pos += advance;

                        var outcome = ProcessUtf8LiteralLine(
                            lineBytes,
                            ref lineNumber,
                            relativePath,
                            pattern,
                            query,
                            fileMatchCap,
                            previewMaxLength,
                            ref matches,
                            ref matchOrdinal,
                            ref decodeCharBuf,
                            cancellation);

                        if (outcome == Utf8LineOutcome.Binary)
                            return CandidateSearchOutcome.SkippedBinary;

                        if (outcome == Utf8LineOutcome.HitCap)
                        {
                            hasMoreMatches = true;
                            break;
                        }

                        continue;
                    }
                }
                else if (eof)
                {
                    if (remaining.Length > 0)
                    {
                        var outcome = ProcessUtf8LiteralLine(
                            remaining,
                            ref lineNumber,
                            relativePath,
                            pattern,
                            query,
                            fileMatchCap,
                            previewMaxLength,
                            ref matches,
                            ref matchOrdinal,
                            ref decodeCharBuf,
                            cancellation);

                        if (outcome == Utf8LineOutcome.Binary)
                            return CandidateSearchOutcome.SkippedBinary;

                        if (outcome == Utf8LineOutcome.HitCap)
                            hasMoreMatches = true;
                    }

                    break;
                }

                int unread = buffered - pos;
                if (unread > 0 && pos > 0)
                    Buffer.BlockCopy(workBuf, pos, workBuf, 0, unread);
                pos = 0;
                buffered = unread;

                if (buffered == workBuf.Length)
                {
                    int nextSize = workBuf.Length * 2;
                    byte[] grown = ArrayPool<byte>.Shared.Rent(nextSize);
                    Buffer.BlockCopy(workBuf, 0, grown, 0, buffered);
                    if (ownsWorkBuf)
                        ArrayPool<byte>.Shared.Return(workBuf);
                    workBuf = grown;
                    ownsWorkBuf = true;
                }

                cancellation.ThrowIfCancellationRequested();
                int read = stream.Read(workBuf, buffered, workBuf.Length - buffered);
                if (read == 0)
                    eof = true;
                else
                    buffered += read;
            }

            return CandidateSearchOutcome.FromSearched(matches, hasMoreMatches, timedOut: false);
        }
        finally
        {
            if (ownsWorkBuf)
                ArrayPool<byte>.Shared.Return(workBuf);
            if (decodeCharBuf is not null)
                ArrayPool<char>.Shared.Return(decodeCharBuf);
        }
    }

    private static Utf8LineOutcome ProcessUtf8LiteralLine(
        ReadOnlySpan<byte> lineBytes,
        ref int lineNumber,
        string relativePath,
        CompiledPattern pattern,
        WorkspaceSearchQuery query,
        int fileMatchCap,
        int previewMaxLength,
        ref List<WorkspaceSearchMatch>? matches,
        ref int matchOrdinal,
        ref char[]? decodeCharBuf,
        CancellationToken cancellation)
    {
        lineNumber++;
        if ((lineNumber & 63) == 0)
            cancellation.ThrowIfCancellationRequested();

        if (lineBytes.IndexOf((byte)0) >= 0 || !Utf8.IsValid(lineBytes))
            return Utf8LineOutcome.Binary;

        string line;
        if (pattern.Utf8ExactBytes is { } exactBytes)
        {
            if (lineBytes.Length < exactBytes.Length || lineBytes.IndexOf(exactBytes) < 0)
                return Utf8LineOutcome.Continue;

            line = StrictUtf8.GetString(lineBytes);
        }
        else if (pattern.Utf8AsciiLowerBytes is { } lowerBytes)
        {
            if (lineBytes.Length < lowerBytes.Length ||
                !ContainsAsciiIgnoreCase(lineBytes, lowerBytes, pattern.Utf8AsciiFirstByteValues!))
            {
                return Utf8LineOutcome.Continue;
            }

            line = StrictUtf8.GetString(lineBytes);
        }
        else
        {
            if (lineBytes.IsEmpty)
                return Utf8LineOutcome.Continue;

            int maxChars = StrictUtf8.GetMaxCharCount(lineBytes.Length);
            if (decodeCharBuf is null || decodeCharBuf.Length < maxChars)
            {
                if (decodeCharBuf is not null)
                    ArrayPool<char>.Shared.Return(decodeCharBuf);
                decodeCharBuf = ArrayPool<char>.Shared.Rent(maxChars);
            }

            int charCount = StrictUtf8.GetChars(lineBytes, decodeCharBuf);
            if (decodeCharBuf.AsSpan(0, charCount).IndexOf(pattern.Literal, StringComparison.OrdinalIgnoreCase) < 0)
                return Utf8LineOutcome.Continue;

            line = new string(decodeCharBuf, 0, charCount);
        }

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

        return hitCap ? Utf8LineOutcome.HitCap : Utf8LineOutcome.Continue;
    }

    private static bool ContainsAsciiIgnoreCase(
        ReadOnlySpan<byte> haystack,
        ReadOnlySpan<byte> lowerNeedle,
        SearchValues<byte> firstByteValues)
    {
        int needleLen = lowerNeedle.Length;
        int maxStart = haystack.Length - needleLen;
        int pos = 0;
        while (pos <= maxStart)
        {
            int rel = haystack.Slice(pos, maxStart - pos + 1).IndexOfAny(firstByteValues);
            if (rel < 0)
                return false;

            if (needleLen == 1)
                return true;

            int idx = pos + rel;
            if (Ascii.EqualsIgnoreCase(haystack.Slice(idx, needleLen), lowerNeedle))
                return true;

            pos = idx + 1;
        }

        return false;
    }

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
            SearchValues<byte>? utf8AsciiFirstByteValues = null;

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
                        byte first = lower[0];
                        utf8AsciiFirstByteValues = first is >= (byte)'a' and <= (byte)'z'
                            ? SearchValues.Create([first, (byte)(first - 32)])
                            : SearchValues.Create([first]);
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
                Utf8AsciiFirstByteValues: utf8AsciiFirstByteValues);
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
            Utf8AsciiFirstByteValues: null);
        error = null;
        return true;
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

    private readonly record struct DirEntry(string Name, bool IsDirectory, bool IsSymlink);

    private readonly record struct SearchCandidate(
        string FullPath,
        string RelativePath,
        string OwningRoot,
        OpenDocumentSearchOverlay? Overlay);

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
        SearchValues<byte>? Utf8AsciiFirstByteValues);
}

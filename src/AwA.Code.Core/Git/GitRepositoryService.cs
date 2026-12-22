using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using AwA.Code.Core.Foundation;

namespace AwA.Code.Core.Git;

/// <summary>
/// Domain service contract for Git repository discovery, status, HEAD/index blob inspection,
/// commit history, and serialized staging/discard/commit operations.
/// </summary>
public interface IGitRepositoryService
{
    bool IsGitAvailable { get; }
    string? GitExecutablePath { get; }

    Task<string?> DiscoverRepositoryRootAsync(string workspacePath, CancellationToken ct = default);
    async Task<IReadOnlyList<string>> DiscoverRepositoriesAsync(string workspacePath, int maxDepth = 1, CancellationToken ct = default)
    {
        var single = await DiscoverRepositoryRootAsync(workspacePath, ct).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(single) ? Array.Empty<string>() : [single];
    }
    Task<GitRepositorySnapshot> GetStatusAsync(string repoRoot, CancellationToken ct = default);
    Task<GitBlobSnapshot> ReadHeadFileAsync(string repoRoot, string relativePath, CancellationToken ct = default);
    Task<GitBlobSnapshot> ReadIndexFileAsync(string repoRoot, string relativePath, CancellationToken ct = default);
    Task<GitBlobSnapshot> ReadIndexStageFileAsync(string repoRoot, string relativePath, int stage, CancellationToken ct = default);
    Task<IReadOnlyList<GitCommitSummary>> GetRecentCommitsAsync(string repoRoot, int maxCount = 20, CancellationToken ct = default);
    async Task<IReadOnlyList<GitCommitSummary>> GetRecentCommitsAsync(
        string repoRoot,
        int maxCount,
        int skip,
        CancellationToken ct = default)
    {
        if (maxCount <= 0)
            return Array.Empty<GitCommitSummary>();
        if (skip <= 0)
            return await GetRecentCommitsAsync(repoRoot, maxCount, ct).ConfigureAwait(false);

        int fetchCount = skip > int.MaxValue - maxCount ? int.MaxValue : skip + maxCount;
        var all = await GetRecentCommitsAsync(repoRoot, fetchCount, ct).ConfigureAwait(false);
        if (skip >= all.Count)
            return Array.Empty<GitCommitSummary>();

        int take = Math.Min(maxCount, all.Count - skip);
        var page = new GitCommitSummary[take];
        for (int i = 0; i < take; i++)
            page[i] = all[skip + i];
        return page;
    }
    Task<IReadOnlyList<GitCommitSummary>> GetFileCommitsAsync(string repoRoot, string relativePath, int maxCount = 20, CancellationToken ct = default) =>
        GetRecentCommitsAsync(repoRoot, maxCount, ct);

    Task<GitOperationResult> StageAsync(string repoRoot, IReadOnlyList<string> relativePaths, CancellationToken ct = default);
    Task<GitOperationResult> StageAllAsync(string repoRoot, CancellationToken ct = default);
    Task<GitOperationResult> UnstageAsync(string repoRoot, IReadOnlyList<string> relativePaths, CancellationToken ct = default);
    Task<GitOperationResult> UnstageAllAsync(string repoRoot, CancellationToken ct = default);
    Task<GitOperationResult> DiscardWorkingTreeChangesAsync(string repoRoot, IReadOnlyList<string> relativePaths, CancellationToken ct = default);
    Task<GitOperationResult> DeleteUntrackedFileAsync(string repoRoot, string relativePath, CancellationToken ct = default);
    Task<GitOperationResult> CommitAsync(string repoRoot, string message, CancellationToken ct = default);

    // Pro Git operations (Track P15B-GIT-PRO-CORE) with safe default implementations for mock/test compatibility.
    Task<IReadOnlyList<GitBranchInfo>> GetBranchesAsync(string repoRoot, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<GitBranchInfo>>(Array.Empty<GitBranchInfo>());

    Task<GitOperationResult> CheckoutBranchAsync(string repoRoot, string branchName, CancellationToken ct = default) =>
        Task.FromResult(GitOperationResult.Failure("Branch checkout is not supported by this Git service."));

    Task<GitOperationResult> CreateAndCheckoutBranchAsync(string repoRoot, string branchName, string? startPoint = null, CancellationToken ct = default) =>
        Task.FromResult(GitOperationResult.Failure("Branch creation is not supported by this Git service."));

    Task<GitOperationResult> DeleteBranchAsync(string repoRoot, string branchName, bool force = false, CancellationToken ct = default) =>
        Task.FromResult(GitOperationResult.Failure("Branch deletion is not supported by this Git service."));

    Task<IReadOnlyList<GitStashEntry>> GetStashesAsync(string repoRoot, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<GitStashEntry>>(Array.Empty<GitStashEntry>());

    Task<GitOperationResult> CreateStashAsync(string repoRoot, string? message = null, bool includeUntracked = false, CancellationToken ct = default) =>
        Task.FromResult(GitOperationResult.Failure("Stash creation is not supported by this Git service."));

    Task<GitOperationResult> ApplyStashAsync(string repoRoot, string stashRef, CancellationToken ct = default) =>
        Task.FromResult(GitOperationResult.Failure("Stash apply is not supported by this Git service."));

    Task<GitOperationResult> PopStashAsync(string repoRoot, string stashRef, CancellationToken ct = default) =>
        Task.FromResult(GitOperationResult.Failure("Stash pop is not supported by this Git service."));

    Task<GitOperationResult> DropStashAsync(string repoRoot, string stashRef, CancellationToken ct = default) =>
        Task.FromResult(GitOperationResult.Failure("Stash drop is not supported by this Git service."));

    Task<GitOperationResult> FetchAsync(string repoRoot, bool prune = false, CancellationToken ct = default) =>
        Task.FromResult(GitOperationResult.Failure("Git fetch is not supported by this Git service."));

    Task<GitOperationResult> PullAsync(string repoRoot, bool rebase = false, CancellationToken ct = default) =>
        Task.FromResult(GitOperationResult.Failure("Git pull is not supported by this Git service."));

    Task<GitOperationResult> PushAsync(string repoRoot, bool setUpstream = false, CancellationToken ct = default) =>
        Task.FromResult(GitOperationResult.Failure("Git push is not supported by this Git service."));

    Task<GitOperationResult> AmendCommitAsync(string repoRoot, string? message = null, CancellationToken ct = default) =>
        Task.FromResult(GitOperationResult.Failure("Commit amend is not supported by this Git service."));

    Task<GitOperationResult> UndoLastCommitAsync(string repoRoot, CancellationToken ct = default) =>
        Task.FromResult(GitOperationResult.Failure("Undo last commit is not supported by this Git service."));

    Task<IReadOnlyList<GitCommitFileChange>> GetCommitFilesAsync(string repoRoot, string commitHash, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<GitCommitFileChange>>(Array.Empty<GitCommitFileChange>());

    Task<GitCommitStats?> GetCommitStatsAsync(string repoRoot, string commitHash, CancellationToken ct = default) =>
        Task.FromResult<GitCommitStats?>(null);

    Task<GitOperationResult> CheckoutCommitAsync(string repoRoot, string commitHash, CancellationToken ct = default) =>
        Task.FromResult(GitOperationResult.Failure("Commit checkout is not supported by this Git service."));

    Task<GitOperationResult> CherryPickCommitAsync(string repoRoot, string commitHash, CancellationToken ct = default) =>
        Task.FromResult(GitOperationResult.Failure("Cherry-pick is not supported by this Git service."));

    Task<GitOperationResult> RevertCommitAsync(string repoRoot, string commitHash, CancellationToken ct = default) =>
        Task.FromResult(GitOperationResult.Failure("Commit revert is not supported by this Git service."));

    Task<GitOperationResult> ResetToCommitAsync(string repoRoot, string commitHash, GitResetMode mode, CancellationToken ct = default) =>
        Task.FromResult(GitOperationResult.Failure("Reset to commit is not supported by this Git service."));

    Task<GitBlobSnapshot> ReadCommitFileAsync(string repoRoot, string commitHash, string relativePath, CancellationToken ct = default) =>
        Task.FromResult(GitBlobSnapshot.Missing);

    Task<GitBlobSnapshot> ReadCommitParentFileAsync(string repoRoot, string commitHash, string relativePath, CancellationToken ct = default) =>
        Task.FromResult(GitBlobSnapshot.Missing);

    Task<IReadOnlyList<GitLineChange>> GetWorkingTreeLineChangesAsync(string repoRoot, string relativePath, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<GitLineChange>>(Array.Empty<GitLineChange>());

    Task<IReadOnlyList<GitBlameLine>> GetFileBlameAsync(string repoRoot, string relativePath, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<GitBlameLine>>(Array.Empty<GitBlameLine>());

    // Wave 27: Per-hunk staging, unstaging, and revert with safe default implementations for mock/test compatibility.
    Task<GitOperationResult> StageHunkAsync(string repositoryRoot, string relativePath, GitDiffHunk hunk, CancellationToken ct = default) =>
        Task.FromResult(GitOperationResult.Failure("Per-hunk staging is not supported by this Git service."));

    Task<GitOperationResult> UnstageHunkAsync(string repositoryRoot, string relativePath, GitDiffHunk hunk, CancellationToken ct = default) =>
        Task.FromResult(GitOperationResult.Failure("Per-hunk unstaging is not supported by this Git service."));

    Task<GitOperationResult> RevertHunkAsync(string repositoryRoot, string relativePath, GitDiffHunk hunk, CancellationToken ct = default) =>
        Task.FromResult(GitOperationResult.Failure("Per-hunk revert is not supported by this Git service."));

    Task<GitOperationResult> MergeBranchAsync(string repoRoot, string branchName, CancellationToken ct = default) =>
        Task.FromResult(GitOperationResult.Failure("Branch merge is not supported by this Git service."));

    Task<GitOperationResult> AbortMergeAsync(string repoRoot, CancellationToken ct = default) =>
        Task.FromResult(GitOperationResult.Failure("Aborting merge is not supported by this Git service."));

    bool IsMergeInProgress(string repoRoot) => false;
}

/// <summary>
/// Pure .NET Git CLI repository service aligned with <c>design/10-scm-terminal-debug.md</c>.
/// Executes the platform <c>git</c> binary strictly without shell execution (<c>UseShellExecute = false</c>,
/// <see cref="ProcessStartInfo.ArgumentList"/>, <c>--</c> path separator), coalesces concurrent read-only
/// status queries per repository, and serializes write operations per repository via <see cref="SemaphoreSlim"/>.
/// </summary>
public sealed partial class GitRepositoryService : IGitRepositoryService
{
    public const string DiagnosticCategory = "git";

    private const int PathBatchSize = 100;
    private const int MaxStderrBytes = 256 * 1024;
    private const int MaxScanDepthCeiling = 20;
    private const int UnlimitedScanDepthCap = 16;
    private const int MaxScannedDirectories = 2048;
    private const int MaxDiscoveredRepositories = 64;

    private static readonly FrozenSet<string> SkippedRepositoryScanDirectories = FrozenSet.ToFrozenSet(
    [
        ".git",
        "node_modules",
        "bin",
        "obj",
        ".vs",
        ".vscode",
        ".idea",
        "target",
        "dist",
        "build",
        "out",
        "artifacts",
        "__pycache__",
        ".venv",
        "venv",
        ".next",
        ".nuxt",
        "TestResults",
    ], StringComparer.OrdinalIgnoreCase);

    private static readonly UTF8Encoding StrictUtf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly UTF8Encoding LenientUtf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
    private static readonly UnicodeEncoding StrictUtf16LeNoBom = new(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);
    private static readonly UnicodeEncoding StrictUtf16BeNoBom = new(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true);
    private static readonly byte[] Utf8BomBytes = [0xEF, 0xBB, 0xBF];
    private static readonly byte[] Utf16LeBomBytes = [0xFF, 0xFE];
    private static readonly byte[] Utf16BeBomBytes = [0xFE, 0xFF];
    private static readonly byte[] Utf32LeBomBytes = [0xFF, 0xFE, 0x00, 0x00];
    private static readonly byte[] Utf32BeBomBytes = [0x00, 0x00, 0xFE, 0xFF];

    private static readonly string[] GitOverrideEnvVars =
    [
        "GIT_DIR",
        "GIT_WORK_TREE",
        "GIT_INDEX_FILE",
        "GIT_COMMON_DIR",
        "GIT_OBJECT_DIRECTORY",
        "GIT_ALTERNATE_OBJECT_DIRECTORIES",
    ];

    private static readonly StringComparer PathKeyComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly GitServiceOptions options;
    private readonly IDiagnosticSink diagnostics;
    private readonly string? gitExecutablePath;
    private readonly ConcurrentDictionary<string, RepositoryGate> repoGates = new(PathKeyComparer);

    public GitRepositoryService(GitServiceOptions? options = null, IDiagnosticSink? diagnostics = null)
    {
        this.options = ValidateOptions(options ?? new GitServiceOptions());
        this.diagnostics = diagnostics ?? NullDiagnosticSink.Instance;
        gitExecutablePath = ResolveConfiguredOrPlatformGit(this.options.GitExecutablePath);
    }

    public bool IsGitAvailable => gitExecutablePath is not null;

    public string? GitExecutablePath => gitExecutablePath;

    /// <summary>
    /// Auto-detects the absolute path of the platform <c>git</c> executable without invoking a shell.
    /// </summary>
    public static string? DiscoverGitExecutable()
    {
        var candidateNames = OperatingSystem.IsWindows()
            ? new[] { "git.exe", "git.cmd" }
            : new[] { "git" };

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var rawSegment in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var segment = rawSegment.Trim().Trim('"');
                if (segment.Length == 0)
                    continue;

                foreach (var name in candidateNames)
                {
                    string candidate;
                    try
                    {
                        candidate = Path.GetFullPath(Path.Combine(segment, name));
                    }
                    catch (Exception)
                    {
                        continue;
                    }

                    if (IsUsableExecutable(candidate))
                        return candidate;
                }
            }
        }

        foreach (var fallback in GetPlatformFallbackGitPaths())
        {
            if (IsUsableExecutable(fallback))
                return Path.GetFullPath(fallback);
        }

        return null;
    }

    /// <summary>
    /// Selects the repository root with the longest matching path-segment prefix for <paramref name="targetPath"/>.
    /// Properly handles nested repositories (inner repo wins over outer repo) and prevents sibling-prefix false matches
    /// (e.g., <c>/repo</c> never matches <c>/repo-other/file.cs</c>).
    /// </summary>
    public static string? MatchLongestRepositoryRoot(string targetPath, IEnumerable<string> repositoryRoots)
    {
        ArgumentNullException.ThrowIfNull(repositoryRoots);
        if (string.IsNullOrWhiteSpace(targetPath))
            return null;

        string normalizedTarget;
        try
        {
            normalizedTarget = ResolveRealPath(targetPath);
        }
        catch (Exception)
        {
            return null;
        }

        string? bestMatch = null;
        int bestLength = -1;

        foreach (var candidate in repositoryRoots)
        {
            if (string.IsNullOrWhiteSpace(candidate))
                continue;

            string normalizedRoot;
            string realRoot;
            try
            {
                normalizedRoot = GitPorcelainV2Parser.NormalizeRepositoryRoot(candidate);
                realRoot = ResolveRealPath(candidate);
            }
            catch (Exception)
            {
                continue;
            }

            if (IsPathWithinOrEqual(normalizedTarget, realRoot) && realRoot.Length > bestLength)
            {
                bestLength = realRoot.Length;
                bestMatch = normalizedRoot;
            }
        }

        return bestMatch;
    }

    public async Task<string?> DiscoverRepositoryRootAsync(string workspacePath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (!IsGitAvailable || string.IsNullOrWhiteSpace(workspacePath))
            return null;

        var timed = diagnostics.BeginTimed(DiagnosticCategory, "git.discover");
        try
        {
            var probeDir = ResolveExistingProbeDirectory(workspacePath);
            if (probeDir is null)
            {
                timed.Complete(DiagnosticSeverity.Debug, count: 0);
                return null;
            }

            var result = await RunGitAsync(
                probeDir,
                ["rev-parse", "--show-toplevel"],
                isReadOnly: true,
                timeout: options.ReadTimeout,
                maxStdoutBytes: 64 * 1024,
                stdinBytes: null,
                ct).ConfigureAwait(false);

            if (result.ExitCode != 0 || result.TimedOut || result.ExecutableUnavailable)
            {
                timed.Complete(DiagnosticSeverity.Debug, count: 0);
                return null;
            }

            var rawRoot = LenientUtf8NoBom.GetString(result.StdoutBytes).TrimEnd('\r', '\n');
            if (rawRoot.Length == 0)
            {
                timed.Complete(DiagnosticSeverity.Debug, count: 0);
                return null;
            }

            var normalized = GitPorcelainV2Parser.NormalizeRepositoryRoot(rawRoot);
            timed.Complete(DiagnosticSeverity.Debug, count: 1);
            return normalized;
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            timed.Fail(ex);
            throw;
        }
        catch (Exception ex)
        {
            timed.Fail(ex);
            return null;
        }
    }

    /// <summary>
    /// Discovers all Git repositories under <paramref name="workspacePath"/> up to <paramref name="maxDepth"/>
    /// subdirectory levels (VS Code <c>git.repositoryScanMaxDepth</c> semantics: <c>0</c> = only check the
    /// workspace path itself/enclosing repo, <c>&gt; 0</c> = scan up to N nested directory levels, <c>-1</c> = deep scan
    /// with safety bounds). Deduplicates by real path and skips common build/dependency directories and symlinks.
    /// </summary>
    public async Task<IReadOnlyList<string>> DiscoverRepositoriesAsync(
        string workspacePath,
        int maxDepth = 1,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (!IsGitAvailable || string.IsNullOrWhiteSpace(workspacePath))
            return Array.Empty<string>();

        var timed = diagnostics.BeginTimed(DiagnosticCategory, "git.discover.multi");
        try
        {
            var probeDir = ResolveExistingProbeDirectory(workspacePath);
            if (probeDir is null)
            {
                timed.Complete(DiagnosticSeverity.Debug, count: 0);
                return Array.Empty<string>();
            }

            var discovered = new List<string>();
            var seenRealRoots = new HashSet<string>(PathKeyComparer);

            void TryAddRoot(string? root)
            {
                if (string.IsNullOrWhiteSpace(root))
                    return;

                string normalized;
                string realKey;
                try
                {
                    normalized = GitPorcelainV2Parser.NormalizeRepositoryRoot(root);
                    realKey = ResolveRealPath(normalized);
                }
                catch
                {
                    return;
                }

                if (seenRealRoots.Add(realKey))
                    discovered.Add(normalized);
            }

            // 1. Always check the workspace path itself (or its enclosing parent repository).
            var rootRepo = await DiscoverRepositoryRootAsync(probeDir, ct).ConfigureAwait(false);
            TryAddRoot(rootRepo);

            // 2. Scan nested directories up to maxDepth when enabled (maxDepth != 0).
            if (maxDepth != 0)
            {
                int effectiveMaxDepth = maxDepth < 0
                    ? UnlimitedScanDepthCap
                    : Math.Min(maxDepth, MaxScanDepthCeiling);

                var candidateDirs = CollectGitCandidateDirectories(probeDir, effectiveMaxDepth, ct);
                for (int i = 0; i < candidateDirs.Count && discovered.Count < MaxDiscoveredRepositories; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var candidate = candidateDirs[i];
                    var candidateReal = SafeResolveRealPath(candidate);
                    if (candidateReal is not null && seenRealRoots.Contains(candidateReal))
                        continue;

                    var resolvedRoot = await DiscoverRepositoryRootAsync(candidate, ct).ConfigureAwait(false);
                    TryAddRoot(resolvedRoot);
                }
            }

            if (discovered.Count > 1)
            {
                // Keep the workspace's own enclosing repository first (if present), then sort remaining deterministically.
                int startSortIndex = !string.IsNullOrWhiteSpace(rootRepo) ? 1 : 0;
                if (discovered.Count - startSortIndex > 1)
                {
                    discovered.Sort(
                        startSortIndex,
                        discovered.Count - startSortIndex,
                        StringComparer.OrdinalIgnoreCase);
                }
            }

            timed.Complete(DiagnosticSeverity.Debug, count: discovered.Count);
            return discovered;
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            timed.Fail(ex);
            throw;
        }
        catch (Exception ex)
        {
            timed.Fail(ex);
            return Array.Empty<string>();
        }
    }

    private static List<string> CollectGitCandidateDirectories(string rootDir, int maxDepth, CancellationToken ct)
    {
        var candidates = new List<string>();
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((rootDir, 0));
        int scanned = 0;

        while (queue.Count > 0 && scanned < MaxScannedDirectories && candidates.Count < MaxDiscoveredRepositories)
        {
            ct.ThrowIfCancellationRequested();
            var (currentDir, depth) = queue.Dequeue();

            if (depth >= maxDepth)
                continue;

            IEnumerable<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(currentDir);
            }
            catch
            {
                continue;
            }

            foreach (var subDir in subDirs)
            {
                if (scanned >= MaxScannedDirectories || candidates.Count >= MaxDiscoveredRepositories)
                    break;

                var name = Path.GetFileName(subDir);
                if (string.IsNullOrEmpty(name) || SkippedRepositoryScanDirectories.Contains(name))
                    continue;

                FileAttributes attrs;
                try
                {
                    attrs = File.GetAttributes(subDir);
                }
                catch
                {
                    continue;
                }

                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    continue;

                scanned++;

                var dotGit = Path.Combine(subDir, ".git");
                if (Directory.Exists(dotGit) || File.Exists(dotGit))
                {
                    candidates.Add(subDir);
                }

                if (depth + 1 < maxDepth)
                {
                    queue.Enqueue((subDir, depth + 1));
                }
            }
        }

        return candidates;
    }

    private static string? SafeResolveRealPath(string path)
    {
        try
        {
            return ResolveRealPath(path);
        }
        catch
        {
            return null;
        }
    }

    public async Task<GitRepositorySnapshot> GetStatusAsync(string repoRoot, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (!IsGitAvailable)
            return GitRepositorySnapshot.GitUnavailable("Git executable was not found.");

        if (string.IsNullOrWhiteSpace(repoRoot))
            return GitRepositorySnapshot.NotARepository(isGitAvailable: true, "Repository path is empty.");

        var effectiveRoot = await ResolveEffectiveRepositoryRootAsync(repoRoot, ct).ConfigureAwait(false);
        if (effectiveRoot is null)
            return GitRepositorySnapshot.NotARepository(isGitAvailable: true);

        var gate = GetRepositoryGate(effectiveRoot);
        Task<GitRepositorySnapshot> statusTask;

        lock (gate.StatusSync)
        {
            var epoch = gate.WriteEpoch;
            if (gate.InFlightStatus is { Task.IsCompleted: false } existing && existing.Epoch == epoch)
            {
                statusTask = existing.Task;
            }
            else
            {
                statusTask = RunCoalescedStatusAsync(gate, effectiveRoot, epoch);
                gate.InFlightStatus = new InFlightStatusEntry(epoch, statusTask);
            }
        }

        return await statusTask.WaitAsync(ct).ConfigureAwait(false);
    }

    public Task<GitBlobSnapshot> ReadHeadFileAsync(string repoRoot, string relativePath, CancellationToken ct = default) =>
        ReadObjectFileAsync(repoRoot, relativePath, "HEAD:", "git.show.head", ct);

    public Task<GitBlobSnapshot> ReadIndexFileAsync(string repoRoot, string relativePath, CancellationToken ct = default) =>
        ReadIndexStageFileAsync(repoRoot, relativePath, stage: 0, ct);

    public Task<GitBlobSnapshot> ReadIndexStageFileAsync(
        string repoRoot,
        string relativePath,
        int stage,
        CancellationToken ct = default)
    {
        if (stage is < 0 or > 3)
            throw new ArgumentOutOfRangeException(nameof(stage), stage, "Git index stage must be between 0 and 3.");

        return ReadObjectFileAsync(repoRoot, relativePath, $":{stage}:", "git.show.index", ct);
    }

    public Task<IReadOnlyList<GitCommitSummary>> GetRecentCommitsAsync(
        string repoRoot,
        int maxCount = 20,
        CancellationToken ct = default) =>
        GetRecentCommitsAsync(repoRoot, maxCount, skip: 0, ct);

    public async Task<IReadOnlyList<GitCommitSummary>> GetRecentCommitsAsync(
        string repoRoot,
        int maxCount,
        int skip,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (maxCount <= 0 || !IsGitAvailable || string.IsNullOrWhiteSpace(repoRoot))
            return Array.Empty<GitCommitSummary>();

        int effectiveSkip = Math.Max(0, skip);
        var timed = diagnostics.BeginTimed(DiagnosticCategory, "git.log");
        try
        {
            var effectiveRoot = await ResolveEffectiveRepositoryRootAsync(repoRoot, ct).ConfigureAwait(false);
            if (effectiveRoot is null)
            {
                timed.Complete(DiagnosticSeverity.Debug, count: 0);
                return Array.Empty<GitCommitSummary>();
            }

            List<string> args =
            [
                with(capacity: effectiveSkip > 0 ? 8 : 7),
                "-c", "i18n.logOutputEncoding=utf-8",
                "log",
            ];
            if (effectiveSkip > 0)
                args.Add(string.Create(CultureInfo.InvariantCulture, $"--skip={effectiveSkip}"));
            args.Add("-n");
            args.Add(maxCount.ToString(CultureInfo.InvariantCulture));
            args.Add("-z");
            args.Add("--format=%H%x1f%h%x1f%an%x1f%ae%x1f%aI%x1f%P%x1f%s%x1f%b");

            var result = await RunGitAsync(
                effectiveRoot,
                args,
                isReadOnly: true,
                timeout: options.ReadTimeout,
                maxStdoutBytes: options.MaxCommandOutputBytes,
                stdinBytes: null,
                ct).ConfigureAwait(false);

            if (result.ExitCode != 0 || result.TimedOut || result.ExecutableUnavailable || result.StdoutBytes.Length == 0)
            {
                timed.Complete(DiagnosticSeverity.Debug, count: 0);
                return Array.Empty<GitCommitSummary>();
            }

            var commits = ParseCommitLog(result.StdoutBytes);
            timed.Complete(DiagnosticSeverity.Info, count: commits.Count);
            return commits;
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            timed.Fail(ex);
            throw;
        }
        catch (Exception ex)
        {
            timed.Fail(ex);
            return Array.Empty<GitCommitSummary>();
        }
    }

    public async Task<IReadOnlyList<GitCommitSummary>> GetFileCommitsAsync(
        string repoRoot,
        string relativePath,
        int maxCount = 20,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (maxCount <= 0 || !IsGitAvailable || string.IsNullOrWhiteSpace(repoRoot) || string.IsNullOrWhiteSpace(relativePath))
            return Array.Empty<GitCommitSummary>();

        var timed = diagnostics.BeginTimed(DiagnosticCategory, "git.log.file");
        try
        {
            var effectiveRoot = await ResolveEffectiveRepositoryRootAsync(repoRoot, ct).ConfigureAwait(false);
            if (effectiveRoot is null ||
                !TryNormalizeRepoRelativePath(effectiveRoot, relativePath, out var normalizedPath, out _))
            {
                timed.Complete(DiagnosticSeverity.Debug, count: 0);
                return Array.Empty<GitCommitSummary>();
            }

            var result = await RunGitAsync(
                effectiveRoot,
                [
                    "-c", "i18n.logOutputEncoding=utf-8",
                    "log",
                    "--follow",
                    "-n", maxCount.ToString(CultureInfo.InvariantCulture),
                    "-z",
                    "--format=%H%x1f%h%x1f%an%x1f%ae%x1f%aI%x1f%P%x1f%s%x1f%b",
                    "--",
                    normalizedPath,
                ],
                isReadOnly: true,
                timeout: options.ReadTimeout,
                maxStdoutBytes: options.MaxCommandOutputBytes,
                stdinBytes: null,
                ct).ConfigureAwait(false);

            if (result.ExitCode != 0 || result.TimedOut || result.ExecutableUnavailable || result.StdoutBytes.Length == 0)
            {
                timed.Complete(DiagnosticSeverity.Debug, count: 0);
                return Array.Empty<GitCommitSummary>();
            }

            var commits = ParseCommitLog(result.StdoutBytes);
            timed.Complete(DiagnosticSeverity.Info, count: commits.Count);
            return commits;
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            timed.Fail(ex);
            throw;
        }
        catch (Exception ex)
        {
            timed.Fail(ex);
            return Array.Empty<GitCommitSummary>();
        }
    }

    public Task<GitOperationResult> StageAsync(
        string repoRoot,
        IReadOnlyList<string> relativePaths,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(relativePaths);

        return ExecuteSerializedWriteAsync(
            repoRoot,
            "git.stage",
            async (effectiveRoot, token) =>
            {
                if (!TryNormalizePathList(effectiveRoot, relativePaths, out var normalizedPaths, out var pathError))
                {
                    var current = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                    return GitOperationResult.Failure(pathError!, current);
                }

                foreach (var batch in BatchPaths(normalizedPaths))
                {
                    var args = new List<string>(batch.Count + 2) { "add", "--" };
                    args.AddRange(batch);

                    var result = await RunGitAsync(
                        effectiveRoot,
                        args,
                        isReadOnly: false,
                        timeout: options.WriteTimeout,
                        maxStdoutBytes: options.MaxCommandOutputBytes,
                        stdinBytes: null,
                        token).ConfigureAwait(false);

                    if (!result.Succeeded)
                    {
                        var failedSnapshot = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                        return GitOperationResult.Failure(FormatGitFailure("Failed to stage files.", result), failedSnapshot);
                    }
                }

                var updated = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                return GitOperationResult.Success(updated);
            },
            ct);
    }

    public Task<GitOperationResult> StageAllAsync(string repoRoot, CancellationToken ct = default) =>
        ExecuteSerializedWriteAsync(
            repoRoot,
            "git.stage.all",
            async (effectiveRoot, token) =>
            {
                var result = await RunGitAsync(
                    effectiveRoot,
                    ["add", "-A"],
                    isReadOnly: false,
                    timeout: options.WriteTimeout,
                    maxStdoutBytes: options.MaxCommandOutputBytes,
                    stdinBytes: null,
                    token).ConfigureAwait(false);

                var updated = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                return result.Succeeded
                    ? GitOperationResult.Success(updated)
                    : GitOperationResult.Failure(FormatGitFailure("Failed to stage all changes.", result), updated);
            },
            ct);

    public Task<GitOperationResult> UnstageAsync(
        string repoRoot,
        IReadOnlyList<string> relativePaths,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(relativePaths);

        return ExecuteSerializedWriteAsync(
            repoRoot,
            "git.unstage",
            async (effectiveRoot, token) =>
            {
                if (!TryNormalizePathList(effectiveRoot, relativePaths, out var normalizedPaths, out var pathError))
                {
                    var current = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                    return GitOperationResult.Failure(pathError!, current);
                }

                var hasHead = await HasHeadCommitAsync(effectiveRoot, token).ConfigureAwait(false);

                foreach (var batch in BatchPaths(normalizedPaths))
                {
                    List<string> args;
                    if (hasHead)
                    {
                        args = new List<string>(batch.Count + 4) { "reset", "-q", "HEAD", "--" };
                    }
                    else
                    {
                        // Before the initial commit there is no HEAD; remove from index only (--cached)
                        // with -f so modified working-tree files are never rejected or overwritten.
                        args = new List<string>(batch.Count + 5) { "rm", "--cached", "-r", "-f", "--" };
                    }

                    args.AddRange(batch);

                    var result = await RunGitAsync(
                        effectiveRoot,
                        args,
                        isReadOnly: false,
                        timeout: options.WriteTimeout,
                        maxStdoutBytes: options.MaxCommandOutputBytes,
                        stdinBytes: null,
                        token).ConfigureAwait(false);

                    if (!result.Succeeded)
                    {
                        var failedSnapshot = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                        return GitOperationResult.Failure(FormatGitFailure("Failed to unstage files.", result), failedSnapshot);
                    }
                }

                var updated = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                return GitOperationResult.Success(updated);
            },
            ct);
    }

    public Task<GitOperationResult> UnstageAllAsync(string repoRoot, CancellationToken ct = default) =>
        ExecuteSerializedWriteAsync(
            repoRoot,
            "git.unstage.all",
            async (effectiveRoot, token) =>
            {
                var hasHead = await HasHeadCommitAsync(effectiveRoot, token).ConfigureAwait(false);
                IReadOnlyList<string> args = hasHead
                    ? ["reset", "-q", "HEAD"]
                    : ["rm", "--cached", "-r", "-f", "--ignore-unmatch", "--", "."];

                var result = await RunGitAsync(
                    effectiveRoot,
                    args,
                    isReadOnly: false,
                    timeout: options.WriteTimeout,
                    maxStdoutBytes: options.MaxCommandOutputBytes,
                    stdinBytes: null,
                    token).ConfigureAwait(false);

                var updated = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                return result.Succeeded
                    ? GitOperationResult.Success(updated)
                    : GitOperationResult.Failure(FormatGitFailure("Failed to unstage all changes.", result), updated);
            },
            ct);

    public Task<GitOperationResult> DiscardWorkingTreeChangesAsync(
        string repoRoot,
        IReadOnlyList<string> relativePaths,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(relativePaths);

        return ExecuteSerializedWriteAsync(
            repoRoot,
            "git.discard",
            async (effectiveRoot, token) =>
            {
                var before = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                if (!before.IsGitAvailable || !before.IsRepository)
                    return GitOperationResult.Failure(before.ErrorMessage ?? "Target is not a Git repository.", before);

                if (!TryNormalizePathList(effectiveRoot, relativePaths, out var normalizedPaths, out var pathError))
                    return GitOperationResult.Failure(pathError!, before);

                var untrackedSet = new HashSet<string>(before.UntrackedFiles.Select(c => c.RelativePath), PathKeyComparer);
                var conflictSet = new HashSet<string>(before.MergeConflicts.Select(c => c.RelativePath), PathKeyComparer);

                foreach (var path in normalizedPaths)
                {
                    if (untrackedSet.Contains(path))
                    {
                        return GitOperationResult.Failure(
                            $"Refusing to silently delete untracked file '{path}'. Use DeleteUntrackedFileAsync after explicit confirmation.",
                            before);
                    }

                    if (conflictSet.Contains(path))
                    {
                        return GitOperationResult.Failure(
                            $"Cannot discard unresolved merge conflict '{path}' via checkout.",
                            before);
                    }
                }

                foreach (var batch in BatchPaths(normalizedPaths))
                {
                    var args = new List<string>(batch.Count + 2) { "checkout", "--" };
                    args.AddRange(batch);

                    var result = await RunGitAsync(
                        effectiveRoot,
                        args,
                        isReadOnly: false,
                        timeout: options.WriteTimeout,
                        maxStdoutBytes: options.MaxCommandOutputBytes,
                        stdinBytes: null,
                        token).ConfigureAwait(false);

                    if (!result.Succeeded)
                    {
                        var failedSnapshot = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                        return GitOperationResult.Failure(FormatGitFailure("Failed to discard working tree changes.", result), failedSnapshot);
                    }
                }

                var updated = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                return GitOperationResult.Success(updated);
            },
            ct);
    }

    public Task<GitOperationResult> DeleteUntrackedFileAsync(
        string repoRoot,
        string relativePath,
        CancellationToken ct = default)
    {
        return ExecuteSerializedWriteAsync(
            repoRoot,
            "git.delete_untracked",
            async (effectiveRoot, token) =>
            {
                var before = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                if (!before.IsGitAvailable || !before.IsRepository)
                    return GitOperationResult.Failure(before.ErrorMessage ?? "Target is not a Git repository.", before);

                if (!TryNormalizeRepoRelativePath(effectiveRoot, relativePath, out var normalizedPath, out var pathError))
                    return GitOperationResult.Failure(pathError!, before);

                bool isUntracked = before.UntrackedFiles.Any(
                    item => string.Equals(item.RelativePath, normalizedPath, PathComparison));

                if (!isUntracked)
                {
                    return GitOperationResult.Failure(
                        $"Refusing to delete '{normalizedPath}' because it is not currently an untracked file.",
                        before);
                }

                var fullPath = GitPorcelainV2Parser.CombineRepositoryPath(effectiveRoot, normalizedPath);
                if (!IsPathStrictlyWithin(fullPath, effectiveRoot))
                    return GitOperationResult.Failure("Target path escapes the repository root.", before);

                if (Directory.Exists(fullPath) && !File.Exists(fullPath))
                    return GitOperationResult.Failure($"Refusing to delete directory '{normalizedPath}'.", before);

                if (!File.Exists(fullPath))
                {
                    var current = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                    return GitOperationResult.Failure($"Untracked file '{normalizedPath}' no longer exists.", current);
                }

                try
                {
                    File.Delete(fullPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    var current = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                    return GitOperationResult.Failure($"Failed to delete untracked file: {ex.Message}", current);
                }

                var updated = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                return GitOperationResult.Success(updated);
            },
            ct);
    }

    public Task<GitOperationResult> CommitAsync(
        string repoRoot,
        string message,
        CancellationToken ct = default)
    {
        return ExecuteSerializedWriteAsync(
            repoRoot,
            "git.commit",
            async (effectiveRoot, token) =>
            {
                var before = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                if (!before.IsGitAvailable || !before.IsRepository)
                    return GitOperationResult.Failure(before.ErrorMessage ?? "Target is not a Git repository.", before);

                if (string.IsNullOrWhiteSpace(message))
                    return GitOperationResult.Failure("Commit message cannot be empty.", before);

                if (before.MergeConflicts.Count > 0)
                    return GitOperationResult.Failure("Cannot commit while unresolved merge conflicts remain.", before);

                if (before.StagedChanges.Count == 0)
                    return GitOperationResult.Failure("There are no staged changes to commit.", before);

                var messageBytes = LenientUtf8NoBom.GetBytes(message);
                var result = await RunGitAsync(
                    effectiveRoot,
                    ["commit", "-F", "-"],
                    isReadOnly: false,
                    timeout: options.WriteTimeout,
                    maxStdoutBytes: options.MaxCommandOutputBytes,
                    stdinBytes: messageBytes,
                    token).ConfigureAwait(false);

                var updated = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                return result.Succeeded
                    ? GitOperationResult.Success(updated)
                    : GitOperationResult.Failure(FormatGitFailure("Failed to create commit.", result), updated);
            },
            ct);
    }

    private async Task<GitBlobSnapshot> ReadObjectFileAsync(
        string repoRoot,
        string relativePath,
        string revisionPrefix,
        string diagnosticEventName,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (!IsGitAvailable)
            return new GitBlobSnapshot(Exists: false, Text: string.Empty, IsBinary: false, ErrorMessage: "Git executable was not found.");

        if (string.IsNullOrWhiteSpace(repoRoot))
            return GitBlobSnapshot.Missing;

        var timed = diagnostics.BeginTimed(DiagnosticCategory, diagnosticEventName);
        try
        {
            var effectiveRoot = await ResolveEffectiveRepositoryRootAsync(repoRoot, ct).ConfigureAwait(false);
            if (effectiveRoot is null)
            {
                timed.Complete(DiagnosticSeverity.Debug, count: 0);
                return GitBlobSnapshot.Missing;
            }

            if (!TryNormalizeRepoRelativePath(effectiveRoot, relativePath, out var normalizedPath, out _))
            {
                timed.Complete(DiagnosticSeverity.Debug, count: 0);
                return GitBlobSnapshot.Missing;
            }

            var objectSpec = revisionPrefix + normalizedPath;
            var result = await RunGitAsync(
                effectiveRoot,
                ["show", objectSpec],
                isReadOnly: true,
                timeout: options.ReadTimeout,
                maxStdoutBytes: options.MaxBlobBytes,
                stdinBytes: null,
                ct).ConfigureAwait(false);

            if (result.ExecutableUnavailable)
            {
                timed.Complete(DiagnosticSeverity.Warning, count: 0);
                return new GitBlobSnapshot(Exists: false, Text: string.Empty, IsBinary: false, ErrorMessage: result.ErrorMessage);
            }

            if (result.TimedOut)
            {
                timed.Complete(DiagnosticSeverity.Warning, count: 0);
                return new GitBlobSnapshot(Exists: false, Text: string.Empty, IsBinary: false, ErrorMessage: "Git show timed out.");
            }

            if (result.StdoutTruncated)
            {
                timed.Complete(DiagnosticSeverity.Info, count: 1);
                return new GitBlobSnapshot(
                    Exists: true,
                    Text: string.Empty,
                    IsBinary: true,
                    ErrorMessage: $"Blob exceeds maximum readable size ({options.MaxBlobBytes} bytes).");
            }

            if (result.ExitCode != 0)
            {
                var stderr = DecodeStderr(result.StderrBytes);
                if (IsExpectedMissingObjectError(stderr))
                {
                    timed.Complete(DiagnosticSeverity.Debug, count: 0);
                    return GitBlobSnapshot.Missing;
                }

                timed.Complete(DiagnosticSeverity.Warning, count: 0);
                return new GitBlobSnapshot(
                    Exists: false,
                    Text: string.Empty,
                    IsBinary: false,
                    ErrorMessage: stderr.Length > 0 ? stderr : $"git show exited with code {result.ExitCode}.");
            }

            var blob = DecodeBlobBytes(result.StdoutBytes);
            timed.Complete(DiagnosticSeverity.Debug, count: 1);
            return blob;
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            timed.Fail(ex);
            throw;
        }
        catch (Exception ex)
        {
            timed.Fail(ex);
            return new GitBlobSnapshot(Exists: false, Text: string.Empty, IsBinary: false, ErrorMessage: ex.Message);
        }
    }

    private async Task<GitOperationResult> ExecuteSerializedWriteAsync(
        string repoRoot,
        string diagnosticEventName,
        Func<string, CancellationToken, Task<GitOperationResult>> operation,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (!IsGitAvailable)
            return GitOperationResult.Failure("Git executable is not available.", GitRepositorySnapshot.GitUnavailable());

        if (string.IsNullOrWhiteSpace(repoRoot))
            return GitOperationResult.Failure("Repository path is empty.", GitRepositorySnapshot.NotARepository());

        var timed = diagnostics.BeginTimed(DiagnosticCategory, diagnosticEventName);
        try
        {
            var effectiveRoot = await ResolveEffectiveRepositoryRootAsync(repoRoot, ct).ConfigureAwait(false);
            if (effectiveRoot is null)
            {
                timed.Complete(DiagnosticSeverity.Warning, count: 0);
                return GitOperationResult.Failure("Target directory is not a Git repository.", GitRepositorySnapshot.NotARepository());
            }

            var gate = GetRepositoryGate(effectiveRoot);
            await gate.WriteLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                gate.InvalidateStatus();
                var result = await operation(effectiveRoot, ct).ConfigureAwait(false);
                gate.InvalidateStatus();

                timed.Complete(
                    result.Succeeded ? DiagnosticSeverity.Info : DiagnosticSeverity.Warning,
                    count: result.UpdatedSnapshot?.TotalChangeCount);
                return result;
            }
            finally
            {
                gate.WriteLock.Release();
            }
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            timed.Fail(ex);
            throw;
        }
        catch (Exception ex)
        {
            timed.Fail(ex);
            return GitOperationResult.Failure(ex.Message);
        }
    }

    private async Task<GitRepositorySnapshot> RunCoalescedStatusAsync(
        RepositoryGate gate,
        string effectiveRoot,
        long epoch)
    {
        try
        {
            return await GetStatusCoreAsync(effectiveRoot, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            lock (gate.StatusSync)
            {
                if (gate.InFlightStatus is { } current && current.Epoch == epoch)
                    gate.InFlightStatus = null;
            }
        }
    }

    private async Task<GitRepositorySnapshot> GetStatusCoreAsync(string effectiveRoot, CancellationToken ct)
    {
        var timed = diagnostics.BeginTimed(DiagnosticCategory, "git.status");
        try
        {
            var result = await RunGitAsync(
                effectiveRoot,
                ["status", "--porcelain=v2", "--branch", "-z", "--untracked-files=all"],
                isReadOnly: true,
                timeout: options.ReadTimeout,
                maxStdoutBytes: options.MaxCommandOutputBytes,
                stdinBytes: null,
                ct).ConfigureAwait(false);

            if (result.ExecutableUnavailable)
            {
                timed.Complete(DiagnosticSeverity.Warning, count: 0);
                return GitRepositorySnapshot.GitUnavailable(result.ErrorMessage);
            }

            if (result.TimedOut)
            {
                timed.Complete(DiagnosticSeverity.Warning, count: 0);
                return GitRepositorySnapshot.NotARepository(isGitAvailable: true, "Git status timed out.");
            }

            if (result.ExitCode != 0)
            {
                var stderr = DecodeStderr(result.StderrBytes);
                if (IsMissingDeveloperToolsError(stderr))
                {
                    timed.Complete(DiagnosticSeverity.Warning, count: 0);
                    return GitRepositorySnapshot.GitUnavailable(stderr);
                }

                timed.Complete(DiagnosticSeverity.Debug, count: 0);
                return GitRepositorySnapshot.NotARepository(
                    isGitAvailable: true,
                    IsNotRepositoryError(stderr) ? null : stderr);
            }

            var snapshot = GitPorcelainV2Parser.Parse(effectiveRoot, result.StdoutBytes);
            timed.Complete(DiagnosticSeverity.Info, count: snapshot.TotalChangeCount);
            return snapshot;
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            timed.Fail(ex);
            throw;
        }
        catch (Exception ex)
        {
            timed.Fail(ex);
            return GitRepositorySnapshot.NotARepository(isGitAvailable: IsGitAvailable, ex.Message);
        }
    }

    private async Task<string?> ResolveEffectiveRepositoryRootAsync(string path, CancellationToken ct)
    {
        var probeDir = ResolveExistingProbeDirectory(path);
        if (probeDir is null)
            return null;

        var dotGit = Path.Combine(probeDir, ".git");
        if (Directory.Exists(dotGit) || File.Exists(dotGit))
            return GitPorcelainV2Parser.NormalizeRepositoryRoot(probeDir);

        return await DiscoverRepositoryRootAsync(probeDir, ct).ConfigureAwait(false);
    }

    private async Task<bool> HasHeadCommitAsync(string effectiveRoot, CancellationToken ct)
    {
        var result = await RunGitAsync(
            effectiveRoot,
            ["rev-parse", "--verify", "-q", "HEAD"],
            isReadOnly: true,
            timeout: options.ReadTimeout,
            maxStdoutBytes: 4096,
            stdinBytes: null,
            ct).ConfigureAwait(false);

        return result.Succeeded && result.StdoutBytes.Length > 0;
    }

    private async Task<GitProcessResult> RunGitAsync(
        string workingDirectory,
        IReadOnlyList<string> args,
        bool isReadOnly,
        TimeSpan timeout,
        int maxStdoutBytes,
        byte[]? stdinBytes,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (gitExecutablePath is null)
            return GitProcessResult.CreateExecutableUnavailable("Git executable was not found.");

        var startInfo = new ProcessStartInfo
        {
            FileName = gitExecutablePath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            StandardInputEncoding = LenientUtf8NoBom,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        startInfo.ArgumentList.Add("-C");
        startInfo.ArgumentList.Add(workingDirectory);
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("core.quotePath=false");
        for (int i = 0; i < args.Count; i++)
            startInfo.ArgumentList.Add(args[i]);

        // Ensure inherited GIT_* override variables cannot redirect commands away from workingDirectory.
        foreach (var key in GitOverrideEnvVars)
            startInfo.Environment.Remove(key);

        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        startInfo.Environment["GCM_INTERACTIVE"] = "never";
        startInfo.Environment["LC_MESSAGES"] = "C";
        if (isReadOnly)
            startInfo.Environment["GIT_OPTIONAL_LOCKS"] = "0";

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
                return GitProcessResult.CreateExecutableUnavailable("Failed to launch Git process.");
        }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException)
        {
            return GitProcessResult.CreateExecutableUnavailable(ex.Message);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        var linkedToken = timeoutCts.Token;

        var stdinTask = WriteAndCloseStdinAsync(process, stdinBytes, linkedToken);
        var stdoutTask = ReadStreamWithLimitAsync(process.StandardOutput.BaseStream, maxStdoutBytes, process, linkedToken);
        var stderrTask = ReadStreamWithLimitAsync(process.StandardError.BaseStream, MaxStderrBytes, process: null, linkedToken);

        try
        {
            await Task.WhenAll(stdinTask, stdoutTask, stderrTask, process.WaitForExitAsync(linkedToken)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            await ObserveBackgroundTasksQuietlyAsync(stdinTask, stdoutTask, stderrTask).ConfigureAwait(false);

            if (ct.IsCancellationRequested)
                throw new OperationCanceledException(ct);

            return GitProcessResult.CreateTimedOut();
        }

        var stdoutResult = await stdoutTask.ConfigureAwait(false);
        var stderrResult = await stderrTask.ConfigureAwait(false);

        return new GitProcessResult(
            ExitCode: process.ExitCode,
            StdoutBytes: stdoutResult.Bytes,
            StderrBytes: stderrResult.Bytes,
            StdoutTruncated: stdoutResult.Truncated,
            TimedOut: false,
            ExecutableUnavailable: false,
            ErrorMessage: null);
    }

    private static async Task WriteAndCloseStdinAsync(Process process, byte[]? stdinBytes, CancellationToken ct)
    {
        try
        {
            if (stdinBytes is { Length: > 0 })
            {
                await process.StandardInput.BaseStream.WriteAsync(stdinBytes, ct).ConfigureAwait(false);
                await process.StandardInput.BaseStream.FlushAsync(ct).ConfigureAwait(false);
            }
        }
        catch (IOException)
        {
            // Process may exit early before consuming stdin; exit code and stderr report the actual failure.
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            try
            {
                process.StandardInput.Close();
            }
            catch (Exception)
            {
            }
        }
    }

    private static async Task<StreamReadResult> ReadStreamWithLimitAsync(
        Stream stream,
        int maxBytes,
        Process? process,
        CancellationToken ct)
    {
        byte[] chunk = ArrayPool<byte>.Shared.Rent(16 * 1024);
        ArrayBufferWriter<byte>? writer = null;
        bool truncated = false;

        try
        {
            try
            {
                while (true)
                {
                    int read = await stream.ReadAsync(chunk.AsMemory(), ct).ConfigureAwait(false);
                    if (read == 0)
                        break;

                    if (!truncated)
                    {
                        int written = writer?.WrittenCount ?? 0;
                        int remaining = maxBytes - written;
                        if (read <= remaining)
                        {
                            writer ??= new ArrayBufferWriter<byte>(Math.Min(Math.Max(read, 4096), maxBytes));
                            writer.Write(chunk.AsSpan(0, read));
                        }
                        else
                        {
                            if (remaining > 0)
                            {
                                writer ??= new ArrayBufferWriter<byte>(Math.Min(Math.Max(remaining, 4096), maxBytes));
                                writer.Write(chunk.AsSpan(0, remaining));
                            }
                            truncated = true;
                            if (process is not null)
                            {
                                TryKillProcessTree(process);
                                break;
                            }
                        }
                    }
                }
            }
            catch (IOException) when (truncated)
            {
                // Killing an oversized stdout stream can close the pipe abruptly.
            }
            catch (ObjectDisposedException) when (truncated)
            {
            }

            byte[] resultBytes = writer is null || writer.WrittenCount == 0
                ? Array.Empty<byte>()
                : writer.WrittenSpan.ToArray();
            return new StreamReadResult(resultBytes, truncated);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    private static async Task ObserveBackgroundTasksQuietlyAsync(params Task[] tasks)
    {
        foreach (var task in tasks)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Intentionally ignored after process termination.
            }
        }
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception)
        {
        }
    }

    internal static GitBlobSnapshot DecodeBlobBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            return new GitBlobSnapshot(Exists: true, Text: string.Empty, IsBinary: false);

        if (bytes.StartsWith(Utf32LeBomBytes) || bytes.StartsWith(Utf32BeBomBytes))
            return GitBlobSnapshot.Binary;

        if (bytes.StartsWith(Utf8BomBytes))
            return TryDecodeStrict(StrictUtf8NoBom, bytes[Utf8BomBytes.Length..]);

        if (bytes.StartsWith(Utf16LeBomBytes))
            return TryDecodeStrict(StrictUtf16LeNoBom, bytes[Utf16LeBomBytes.Length..]);

        if (bytes.StartsWith(Utf16BeBomBytes))
            return TryDecodeStrict(StrictUtf16BeNoBom, bytes[Utf16BeBomBytes.Length..]);

        if (bytes.IndexOf((byte)0) >= 0)
            return GitBlobSnapshot.Binary;

        return TryDecodeStrict(StrictUtf8NoBom, bytes);
    }

    private static GitBlobSnapshot TryDecodeStrict(Encoding encoding, ReadOnlySpan<byte> payload)
    {
        try
        {
            var text = encoding.GetString(payload);
            if (text.Contains('\0'))
                return GitBlobSnapshot.Binary;

            return new GitBlobSnapshot(Exists: true, Text: text, IsBinary: false);
        }
        catch (DecoderFallbackException)
        {
            return GitBlobSnapshot.Binary;
        }
    }

    internal static IReadOnlyList<GitCommitSummary> ParseCommitLog(ReadOnlySpan<byte> rawLogBytes)
    {
        if (rawLogBytes.IsEmpty)
            return Array.Empty<GitCommitSummary>();

        var commits = new List<GitCommitSummary>();
        int start = 0;

        for (int i = 0; i <= rawLogBytes.Length; i++)
        {
            bool atEnd = i == rawLogBytes.Length;
            if (!atEnd && rawLogBytes[i] != 0)
                continue;

            int length = i - start;
            if (length > 0)
            {
                var record = LenientUtf8NoBom.GetString(rawLogBytes.Slice(start, length));
                var parts = record.Split('\x1f', 8);
                if (parts.Length >= 7 && !string.IsNullOrEmpty(parts[0]))
                {
                    var oid = parts[0];
                    var shortOid = parts[1].Length > 0 ? parts[1] : oid[..Math.Min(7, oid.Length)];
                    var authorName = parts[2];
                    var authorEmail = parts[3];
                    DateTimeOffset.TryParse(
                        parts[4],
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind,
                        out var authoredAt);
                    var parents = parts[5].Length == 0
                        ? Array.Empty<string>()
                        : parts[5].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    var subject = parts[6];
                    var rawBody = parts.Length >= 8 ? parts[7].TrimEnd('\r', '\n') : string.Empty;
                    var body = rawBody.Length > 0 ? rawBody : null;

                    commits.Add(new GitCommitSummary(
                        Oid: oid,
                        ShortOid: shortOid,
                        Subject: subject,
                        AuthorName: authorName,
                        AuthorEmail: authorEmail,
                        AuthoredAt: authoredAt,
                        ParentOids: parents,
                        Body: body));
                }
            }

            start = i + 1;
        }

        return commits;
    }

    private static bool TryNormalizePathList(
        string effectiveRoot,
        IReadOnlyList<string> relativePaths,
        out List<string> normalizedPaths,
        out string? errorMessage)
    {
        normalizedPaths = new List<string>(relativePaths.Count);
        if (relativePaths.Count == 0)
        {
            errorMessage = "At least one file path must be specified.";
            return false;
        }

        var seen = new HashSet<string>(PathKeyComparer);
        for (int i = 0; i < relativePaths.Count; i++)
        {
            if (!TryNormalizeRepoRelativePath(effectiveRoot, relativePaths[i], out var normalized, out errorMessage))
                return false;

            if (seen.Add(normalized))
                normalizedPaths.Add(normalized);
        }

        errorMessage = null;
        return true;
    }

    internal static bool TryNormalizeRepoRelativePath(
        string effectiveRoot,
        string? rawPath,
        out string normalizedRelativePath,
        out string? errorMessage)
    {
        normalizedRelativePath = string.Empty;

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            errorMessage = "File path cannot be empty.";
            return false;
        }

        if (rawPath.Contains('\0'))
        {
            errorMessage = "File path cannot contain NUL characters.";
            return false;
        }

        string workingPath = rawPath;

        if (Path.IsPathFullyQualified(workingPath))
        {
            string realCandidate;
            string realRoot;
            try
            {
                realCandidate = ResolveRealPath(workingPath);
                realRoot = ResolveRealPath(effectiveRoot);
            }
            catch (Exception ex)
            {
                errorMessage = $"Invalid path: {ex.Message}";
                return false;
            }

            if (!IsPathStrictlyWithin(realCandidate, realRoot))
            {
                errorMessage = "Path must be located inside the Git repository.";
                return false;
            }

            workingPath = Path.GetRelativePath(realRoot, realCandidate);
        }
        else if (Path.IsPathRooted(workingPath))
        {
            errorMessage = "Rooted path outside the repository is not allowed.";
            return false;
        }

        if (Path.DirectorySeparatorChar != '/')
            workingPath = workingPath.Replace(Path.DirectorySeparatorChar, '/');

        var rawSegments = workingPath.Split('/');
        var segments = new List<string>(rawSegments.Length);

        for (int i = 0; i < rawSegments.Length; i++)
        {
            var segment = rawSegments[i];
            if (segment.Length == 0 || segment == ".")
                continue;

            if (segment == "..")
            {
                errorMessage = "Path traversal segments ('..') are not allowed.";
                return false;
            }

            segments.Add(segment);
        }

        if (segments.Count == 0)
        {
            errorMessage = "Path cannot refer to the repository root itself.";
            return false;
        }

        if (string.Equals(segments[0], ".git", StringComparison.OrdinalIgnoreCase))
        {
            errorMessage = "Paths inside '.git' metadata directory are not allowed.";
            return false;
        }

        normalizedRelativePath = string.Join('/', segments);

        try
        {
            var combined = GitPorcelainV2Parser.CombineRepositoryPath(effectiveRoot, normalizedRelativePath);
            if (!IsPathStrictlyWithin(combined, effectiveRoot))
            {
                errorMessage = "Resolved path escapes the repository root.";
                normalizedRelativePath = string.Empty;
                return false;
            }
        }
        catch (Exception ex)
        {
            errorMessage = $"Invalid path: {ex.Message}";
            normalizedRelativePath = string.Empty;
            return false;
        }

        errorMessage = null;
        return true;
    }

    private static IEnumerable<List<string>> BatchPaths(List<string> paths)
    {
        for (int offset = 0; offset < paths.Count; offset += PathBatchSize)
        {
            int count = Math.Min(PathBatchSize, paths.Count - offset);
            yield return paths.GetRange(offset, count);
        }
    }

    private RepositoryGate GetRepositoryGate(string effectiveRoot)
    {
        var key = NormalizeLockKey(effectiveRoot);
        return repoGates.GetOrAdd(key, static _ => new RepositoryGate());
    }

    private static string NormalizeLockKey(string effectiveRoot) => ResolveRealPath(effectiveRoot);

    private static string ResolveRealPath(string path)
    {
        var normalized = GitPorcelainV2Parser.NormalizeRepositoryRoot(path);
        var root = Path.GetPathRoot(normalized);
        if (string.IsNullOrEmpty(root))
            return normalized;

        var remainder = normalized[root.Length..];
        if (remainder.Length == 0)
            return normalized;

        var segments = remainder.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        var current = root;
        for (int i = 0; i < segments.Length; i++)
        {
            var next = Path.Combine(current, segments[i]);
            try
            {
                if (Directory.Exists(next))
                {
                    var target = Directory.ResolveLinkTarget(next, returnFinalTarget: true);
                    current = target is not null
                        ? GitPorcelainV2Parser.NormalizeRepositoryRoot(target.FullName)
                        : next;
                }
                else if (File.Exists(next))
                {
                    var target = File.ResolveLinkTarget(next, returnFinalTarget: true);
                    current = target is not null
                        ? GitPorcelainV2Parser.NormalizeRepositoryRoot(target.FullName)
                        : next;
                }
                else
                {
                    current = next;
                    for (int j = i + 1; j < segments.Length; j++)
                        current = Path.Combine(current, segments[j]);
                    break;
                }
            }
            catch (Exception)
            {
                current = next;
            }
        }

        return GitPorcelainV2Parser.NormalizeRepositoryRoot(current);
    }

    private static string? ResolveExistingProbeDirectory(string path)
    {
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception)
        {
            return null;
        }

        if (Directory.Exists(full))
            return full;

        if (File.Exists(full))
            return Path.GetDirectoryName(full);

        var current = Path.GetDirectoryName(full);
        while (!string.IsNullOrEmpty(current))
        {
            if (Directory.Exists(current))
                return current;

            var parent = Path.GetDirectoryName(current);
            if (string.Equals(parent, current, PathComparison))
                break;
            current = parent;
        }

        return null;
    }

    private static bool IsPathWithinOrEqual(string candidate, string root)
    {
        if (string.Equals(candidate, root, PathComparison))
            return true;

        var prefix = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, PathComparison);
    }

    private static bool IsPathStrictlyWithin(string candidatePath, string root)
    {
        var normalizedCandidate = GitPorcelainV2Parser.NormalizeRepositoryRoot(candidatePath);
        if (string.Equals(normalizedCandidate, root, PathComparison))
            return false;

        var prefix = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        return normalizedCandidate.StartsWith(prefix, PathComparison);
    }

    private static string? ResolveConfiguredOrPlatformGit(string? configuredPath)
    {
        if (configuredPath is not null)
        {
            if (string.IsNullOrWhiteSpace(configuredPath))
                return null;

            string full;
            try
            {
                full = Path.GetFullPath(configuredPath);
            }
            catch (Exception)
            {
                return null;
            }

            return IsUsableExecutable(full) ? full : null;
        }

        return DiscoverGitExecutable();
    }

    private static IEnumerable<string> GetPlatformFallbackGitPaths()
    {
        if (OperatingSystem.IsMacOS())
        {
            yield return "/opt/homebrew/bin/git";
            yield return "/usr/local/bin/git";
            yield return "/usr/bin/git";
            yield return "/Library/Developer/CommandLineTools/usr/bin/git";
            yield break;
        }

        if (OperatingSystem.IsWindows())
        {
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrWhiteSpace(programFiles))
            {
                yield return Path.Combine(programFiles, "Git", "cmd", "git.exe");
                yield return Path.Combine(programFiles, "Git", "bin", "git.exe");
            }

            var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            if (!string.IsNullOrWhiteSpace(programFilesX86))
            {
                yield return Path.Combine(programFilesX86, "Git", "cmd", "git.exe");
                yield return Path.Combine(programFilesX86, "Git", "bin", "git.exe");
            }

            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
                yield return Path.Combine(localAppData, "Programs", "Git", "cmd", "git.exe");

            yield break;
        }

        yield return "/usr/bin/git";
        yield return "/usr/local/bin/git";
        yield return "/bin/git";
    }

    private static bool IsUsableExecutable(string path)
    {
        if (!File.Exists(path) || Directory.Exists(path))
            return false;

        if (!OperatingSystem.IsWindows())
        {
            try
            {
                var mode = File.GetUnixFileMode(path);
                if ((mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0)
                    return false;
            }
            catch (Exception)
            {
                return false;
            }
        }

        return true;
    }

    private static GitServiceOptions ValidateOptions(GitServiceOptions options)
    {
        if (options.ReadTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "ReadTimeout must be positive.");
        if (options.WriteTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "WriteTimeout must be positive.");
        if (options.MaxBlobBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxBlobBytes must be positive.");
        if (options.MaxCommandOutputBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxCommandOutputBytes must be positive.");
        return options;
    }

    private static bool IsExpectedMissingObjectError(string stderr)
    {
        if (stderr.Length == 0)
            return false;

        return stderr.Contains("invalid object name", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("does not exist", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("exists on disk, but not in", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("not at stage", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("not in the index", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("bad revision", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("unknown revision", StringComparison.OrdinalIgnoreCase)
            || IsNotRepositoryError(stderr);
    }

    private static bool IsNotRepositoryError(string stderr) =>
        stderr.Contains("not a git repository", StringComparison.OrdinalIgnoreCase);

    private static bool IsMissingDeveloperToolsError(string stderr) =>
        stderr.Contains("xcode-select", StringComparison.OrdinalIgnoreCase)
        && stderr.Contains("no developer tools", StringComparison.OrdinalIgnoreCase);

    private static string DecodeStderr(byte[] bytes) =>
        bytes.Length == 0 ? string.Empty : LenientUtf8NoBom.GetString(bytes).Trim();

    private static string FormatGitFailure(string defaultMessage, GitProcessResult result)
    {
        if (result.ExecutableUnavailable)
            return result.ErrorMessage ?? "Git executable is not available.";
        if (result.TimedOut)
            return "Git command timed out.";

        var stderr = DecodeStderr(result.StderrBytes);
        if (stderr.Length > 0)
            return stderr;

        var stdout = DecodeStderr(result.StdoutBytes);
        if (stdout.Length > 0)
            return stdout;

        return $"{defaultMessage} (exit code {result.ExitCode})";
    }

    private sealed class RepositoryGate
    {
        public SemaphoreSlim WriteLock { get; } = new(1, 1);
        public Lock StatusSync { get; } = new();
        public long WriteEpoch;
        public InFlightStatusEntry? InFlightStatus;

        public void InvalidateStatus()
        {
            lock (StatusSync)
            {
                WriteEpoch++;
                InFlightStatus = null;
            }
        }
    }

    private sealed record InFlightStatusEntry(long Epoch, Task<GitRepositorySnapshot> Task);

    private readonly record struct StreamReadResult(byte[] Bytes, bool Truncated);

    private sealed record GitProcessResult(
        int ExitCode,
        byte[] StdoutBytes,
        byte[] StderrBytes,
        bool StdoutTruncated,
        bool TimedOut,
        bool ExecutableUnavailable,
        string? ErrorMessage)
    {
        public bool Succeeded => !TimedOut && !ExecutableUnavailable && ExitCode == 0;

        public static GitProcessResult CreateTimedOut() =>
            new(-1, Array.Empty<byte>(), Array.Empty<byte>(), false, TimedOut: true, ExecutableUnavailable: false, "Git command timed out.");

        public static GitProcessResult CreateExecutableUnavailable(string? message) =>
            new(-1, Array.Empty<byte>(), Array.Empty<byte>(), false, TimedOut: false, ExecutableUnavailable: true, message);
    }
}

using System.Globalization;
using System.Text;

namespace AwA.Code.Core.Git;

/// <summary>
/// Pure, allocation-conscious parser for <c>git status --porcelain=v2 --branch -z --untracked-files=all</c>.
/// Preserves spaces, non-ASCII/UTF-8 paths, rename/copy source paths, simultaneous staged + unstaged
/// states, detached HEAD, unborn initial branches, ahead/behind counts, and merge-conflict stages.
/// </summary>
public static class GitPorcelainV2Parser
{
    private const string BranchOidPrefix = "# branch.oid ";
    private const string BranchHeadPrefix = "# branch.head ";
    private const string BranchUpstreamPrefix = "# branch.upstream ";
    private const string BranchAheadBehindPrefix = "# branch.ab ";

    private static readonly UTF8Encoding Utf8Decoder = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    public static GitRepositorySnapshot Parse(string repositoryRoot, ReadOnlySpan<byte> porcelainV2ZeroDelimitedOutput)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryRoot);

        var tokens = SplitZeroDelimitedBytes(porcelainV2ZeroDelimitedOutput);
        return ParseTokens(repositoryRoot, tokens);
    }

    public static GitRepositorySnapshot Parse(string repositoryRoot, string porcelainV2ZeroDelimitedOutput)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryRoot);
        ArgumentNullException.ThrowIfNull(porcelainV2ZeroDelimitedOutput);

        var tokens = SplitZeroDelimitedString(porcelainV2ZeroDelimitedOutput);
        return ParseTokens(repositoryRoot, tokens);
    }

    private static GitRepositorySnapshot ParseTokens(string repositoryRoot, List<string> tokens)
    {
        var normalizedRoot = NormalizeRepositoryRoot(repositoryRoot);

        string? headOid = null;
        string? rawBranchHead = null;
        string? upstreamBranch = null;
        int aheadCount = 0;
        int behindCount = 0;
        bool isDetachedHead = false;
        bool isInitialBranch = false;

        var staged = new List<GitFileChange>();
        var workingTree = new List<GitFileChange>();
        var untracked = new List<GitFileChange>();
        var conflicts = new List<GitFileChange>();

        for (int i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Length == 0)
                continue;

            if (token.StartsWith("# ", StringComparison.Ordinal))
            {
                ParseBranchHeader(
                    token,
                    ref headOid,
                    ref rawBranchHead,
                    ref upstreamBranch,
                    ref aheadCount,
                    ref behindCount,
                    ref isDetachedHead,
                    ref isInitialBranch);
                continue;
            }

            if (token.StartsWith("1 ", StringComparison.Ordinal))
            {
                ParseOrdinaryChange(token, normalizedRoot, staged, workingTree);
                continue;
            }

            if (token.StartsWith("2 ", StringComparison.Ordinal))
            {
                string? originalPath = null;
                if (i + 1 < tokens.Count)
                    originalPath = tokens[++i];

                ParseRenamedOrCopiedChange(token, originalPath, normalizedRoot, staged, workingTree);
                continue;
            }

            if (token.StartsWith("u ", StringComparison.Ordinal))
            {
                ParseUnmergedEntry(token, normalizedRoot, conflicts);
                continue;
            }

            if (token.StartsWith("? ", StringComparison.Ordinal))
            {
                var path = token[2..];
                if (path.Length > 0)
                {
                    untracked.Add(new GitFileChange(
                        RelativePath: path,
                        FullPath: CombineRepositoryPath(normalizedRoot, path),
                        OriginalRelativePath: null,
                        Kind: GitFileChangeKind.Untracked,
                        IndexCode: '?',
                        WorkTreeCode: '?',
                        IsStaged: false));
                }
            }
            // Ignored entries ("! <path>") and unknown future header types are skipped safely.
        }

        string? branchName;
        if (isDetachedHead)
        {
            branchName = !string.IsNullOrEmpty(headOid)
                ? $"HEAD (detached at {headOid[..Math.Min(7, headOid.Length)]})"
                : "HEAD (detached)";
        }
        else
        {
            branchName = rawBranchHead;
        }

        return new GitRepositorySnapshot(
            IsGitAvailable: true,
            IsRepository: true,
            RepositoryRoot: normalizedRoot,
            BranchName: branchName,
            HeadOid: headOid,
            UpstreamBranch: upstreamBranch,
            AheadCount: aheadCount,
            BehindCount: behindCount,
            StagedChanges: staged,
            WorkingTreeChanges: workingTree,
            UntrackedFiles: untracked,
            MergeConflicts: conflicts,
            IsDetachedHead: isDetachedHead,
            IsInitialBranch: isInitialBranch);
    }

    private static void ParseBranchHeader(
        string token,
        ref string? headOid,
        ref string? rawBranchHead,
        ref string? upstreamBranch,
        ref int aheadCount,
        ref int behindCount,
        ref bool isDetachedHead,
        ref bool isInitialBranch)
    {
        if (token.StartsWith(BranchOidPrefix, StringComparison.Ordinal))
        {
            var value = token[BranchOidPrefix.Length..];
            if (string.Equals(value, "(initial)", StringComparison.Ordinal))
            {
                headOid = null;
                isInitialBranch = true;
            }
            else if (value.Length > 0)
            {
                headOid = value;
                isInitialBranch = false;
            }
            return;
        }

        if (token.StartsWith(BranchHeadPrefix, StringComparison.Ordinal))
        {
            var value = token[BranchHeadPrefix.Length..];
            if (string.Equals(value, "(detached)", StringComparison.Ordinal))
            {
                rawBranchHead = null;
                isDetachedHead = true;
            }
            else if (value.Length > 0)
            {
                rawBranchHead = value;
                isDetachedHead = false;
            }
            return;
        }

        if (token.StartsWith(BranchUpstreamPrefix, StringComparison.Ordinal))
        {
            var value = token[BranchUpstreamPrefix.Length..];
            upstreamBranch = value.Length > 0 ? value : null;
            return;
        }

        if (token.StartsWith(BranchAheadBehindPrefix, StringComparison.Ordinal))
        {
            var value = token[BranchAheadBehindPrefix.Length..];
            var spaceIndex = value.IndexOf(' ');
            if (spaceIndex > 0 && spaceIndex + 1 < value.Length)
            {
                var aheadSpan = value.AsSpan(0, spaceIndex).TrimStart('+');
                var behindSpan = value.AsSpan(spaceIndex + 1).TrimStart('-');

                if (int.TryParse(aheadSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ahead) && ahead >= 0)
                    aheadCount = ahead;
                if (int.TryParse(behindSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out var behind) && behind >= 0)
                    behindCount = behind;
            }
        }
    }

    private static void ParseOrdinaryChange(
        string token,
        string repositoryRoot,
        List<GitFileChange> staged,
        List<GitFileChange> workingTree)
    {
        // Format: 1 <XY> <sub> <mH> <mI> <mW> <hH> <hI> <path>
        if (!TrySplitFixedFieldsAndRemainder(token, fixedFieldCount: 8, out var fields, out var path))
            return;

        var xy = fields[1];
        if (xy.Length < 2 || path.Length == 0)
            return;

        var indexCode = xy[0];
        var workTreeCode = xy[1];
        var fullPath = CombineRepositoryPath(repositoryRoot, path);

        if (indexCode != '.')
        {
            staged.Add(new GitFileChange(
                RelativePath: path,
                FullPath: fullPath,
                OriginalRelativePath: null,
                Kind: MapChangeKind(indexCode),
                IndexCode: indexCode,
                WorkTreeCode: workTreeCode,
                IsStaged: true));
        }

        if (workTreeCode != '.')
        {
            workingTree.Add(new GitFileChange(
                RelativePath: path,
                FullPath: fullPath,
                OriginalRelativePath: null,
                Kind: MapChangeKind(workTreeCode),
                IndexCode: indexCode,
                WorkTreeCode: workTreeCode,
                IsStaged: false));
        }
    }

    private static void ParseRenamedOrCopiedChange(
        string token,
        string? originalPath,
        string repositoryRoot,
        List<GitFileChange> staged,
        List<GitFileChange> workingTree)
    {
        // Format (-z): 2 <XY> <sub> <mH> <mI> <mW> <hH> <hI> <X><score> <path>\0<origPath>\0
        if (!TrySplitFixedFieldsAndRemainder(token, fixedFieldCount: 9, out var fields, out var path))
            return;

        var xy = fields[1];
        if (xy.Length < 2 || path.Length == 0)
            return;

        var indexCode = xy[0];
        var workTreeCode = xy[1];
        var fullPath = CombineRepositoryPath(repositoryRoot, path);
        var normalizedOriginal = string.IsNullOrEmpty(originalPath) ? null : originalPath;

        if (indexCode != '.')
        {
            staged.Add(new GitFileChange(
                RelativePath: path,
                FullPath: fullPath,
                OriginalRelativePath: normalizedOriginal,
                Kind: MapChangeKind(indexCode),
                IndexCode: indexCode,
                WorkTreeCode: workTreeCode,
                IsStaged: true));
        }

        if (workTreeCode != '.')
        {
            workingTree.Add(new GitFileChange(
                RelativePath: path,
                FullPath: fullPath,
                OriginalRelativePath: workTreeCode is 'R' or 'C' ? normalizedOriginal : null,
                Kind: MapChangeKind(workTreeCode),
                IndexCode: indexCode,
                WorkTreeCode: workTreeCode,
                IsStaged: false));
        }
    }

    private static void ParseUnmergedEntry(
        string token,
        string repositoryRoot,
        List<GitFileChange> conflicts)
    {
        // Format: u <XY> <sub> <m1> <m2> <m3> <mW> <h1> <h2> <h3> <path>
        if (!TrySplitFixedFieldsAndRemainder(token, fixedFieldCount: 10, out var fields, out var path))
            return;

        var xy = fields[1];
        if (xy.Length < 2 || path.Length == 0)
            return;

        var indexCode = xy[0];
        var workTreeCode = xy[1];
        var conflict = new GitConflictInfo(
            StatusCode: xy[..2],
            BaseOid: NormalizeStageOid(fields[7]),
            OursOid: NormalizeStageOid(fields[8]),
            TheirsOid: NormalizeStageOid(fields[9]));

        conflicts.Add(new GitFileChange(
            RelativePath: path,
            FullPath: CombineRepositoryPath(repositoryRoot, path),
            OriginalRelativePath: null,
            Kind: GitFileChangeKind.Unmerged,
            IndexCode: indexCode,
            WorkTreeCode: workTreeCode,
            IsStaged: false,
            Conflict: conflict));
    }

    private static bool TrySplitFixedFieldsAndRemainder(
        string token,
        int fixedFieldCount,
        out string[] fields,
        out string remainder)
    {
        fields = new string[fixedFieldCount];
        int start = 0;

        for (int i = 0; i < fixedFieldCount; i++)
        {
            int spaceIndex = token.IndexOf(' ', start);
            if (spaceIndex < 0)
            {
                remainder = string.Empty;
                return false;
            }

            fields[i] = token[start..spaceIndex];
            start = spaceIndex + 1;
        }

        remainder = token[start..];
        return remainder.Length > 0;
    }

    private static List<string> SplitZeroDelimitedBytes(ReadOnlySpan<byte> bytes)
    {
        var tokens = new List<string>();
        int start = 0;

        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] != 0)
                continue;

            tokens.Add(i > start ? Utf8Decoder.GetString(bytes.Slice(start, i - start)) : string.Empty);
            start = i + 1;
        }

        if (start < bytes.Length)
            tokens.Add(Utf8Decoder.GetString(bytes[start..]));

        return tokens;
    }

    private static List<string> SplitZeroDelimitedString(string text)
    {
        var tokens = new List<string>();
        int start = 0;

        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != '\0')
                continue;

            tokens.Add(i > start ? text[start..i] : string.Empty);
            start = i + 1;
        }

        if (start < text.Length)
            tokens.Add(text[start..]);

        return tokens;
    }

    private static GitFileChangeKind MapChangeKind(char code) => code switch
    {
        'M' or 'T' => GitFileChangeKind.Modified,
        'A' => GitFileChangeKind.Added,
        'D' => GitFileChangeKind.Deleted,
        'R' => GitFileChangeKind.Renamed,
        'C' => GitFileChangeKind.Copied,
        '?' => GitFileChangeKind.Untracked,
        'U' => GitFileChangeKind.Unmerged,
        _ => GitFileChangeKind.Modified,
    };

    private static string? NormalizeStageOid(string oid)
    {
        if (string.IsNullOrEmpty(oid))
            return null;

        for (int i = 0; i < oid.Length; i++)
        {
            if (oid[i] != '0')
                return oid;
        }

        return null;
    }

    internal static string NormalizeRepositoryRoot(string repositoryRoot)
    {
        var full = Path.GetFullPath(repositoryRoot);
        var root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.Ordinal))
            return full;
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    internal static string CombineRepositoryPath(string normalizedRepositoryRoot, string gitRelativePath)
    {
        var osRelative = Path.DirectorySeparatorChar == '/'
            ? gitRelativePath
            : gitRelativePath.Replace('/', Path.DirectorySeparatorChar);
        osRelative = osRelative.TrimEnd(Path.DirectorySeparatorChar);
        return Path.Combine(normalizedRepositoryRoot, osRelative);
    }
}

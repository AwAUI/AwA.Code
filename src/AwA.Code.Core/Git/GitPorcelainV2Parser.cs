using System.Buffers;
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
    private const int StackDecodeLimit = 512;

    private static readonly UTF8Encoding Utf8Decoder = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    public static GitRepositorySnapshot Parse(string repositoryRoot, ReadOnlySpan<byte> porcelainV2ZeroDelimitedOutput)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryRoot);

        var normalizedRoot = NormalizeRepositoryRoot(repositoryRoot);
        var state = new ParseState(normalizedRoot, EstimateEntryCapacity(porcelainV2ZeroDelimitedOutput.Length));

        Span<char> stackBuf = stackalloc char[StackDecodeLimit];
        char[]? rentedBuf = null;
        int offset = 0;

        try
        {
            while (TryReadNextZeroDelimitedBytes(porcelainV2ZeroDelimitedOutput, ref offset, out var recordBytes))
            {
                if (recordBytes.IsEmpty)
                    continue;

                // Skip ignored entries ("! <path>") before UTF-8 decoding.
                if (recordBytes.Length >= 2 && recordBytes[0] == (byte)'!' && recordBytes[1] == (byte)' ')
                    continue;

                var token = DecodeRecordToSpan(recordBytes, stackBuf, ref rentedBuf);

                if (token.StartsWith("2 ", StringComparison.Ordinal))
                {
                    string? originalPath = null;
                    if (TryReadNextZeroDelimitedBytes(porcelainV2ZeroDelimitedOutput, ref offset, out var origBytes) &&
                        !origBytes.IsEmpty)
                    {
                        originalPath = Utf8Decoder.GetString(origBytes);
                    }

                    ParseRenamedOrCopiedChange(token, originalPath, ref state);
                    continue;
                }

                ProcessSingleRecord(token, ref state);
            }
        }
        finally
        {
            if (rentedBuf is not null)
                ArrayPool<char>.Shared.Return(rentedBuf);
        }

        return state.BuildSnapshot();
    }

    public static GitRepositorySnapshot Parse(string repositoryRoot, string porcelainV2ZeroDelimitedOutput)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryRoot);
        ArgumentNullException.ThrowIfNull(porcelainV2ZeroDelimitedOutput);

        var normalizedRoot = NormalizeRepositoryRoot(repositoryRoot);
        var span = porcelainV2ZeroDelimitedOutput.AsSpan();
        var state = new ParseState(normalizedRoot, EstimateEntryCapacity(span.Length));
        int offset = 0;

        while (TryReadNextZeroDelimitedChars(span, ref offset, out var token))
        {
            if (token.IsEmpty)
                continue;

            if (token.StartsWith("2 ", StringComparison.Ordinal))
            {
                string? originalPath = null;
                if (TryReadNextZeroDelimitedChars(span, ref offset, out var origSpan) &&
                    !origSpan.IsEmpty)
                {
                    originalPath = origSpan.ToString();
                }

                ParseRenamedOrCopiedChange(token, originalPath, ref state);
                continue;
            }

            ProcessSingleRecord(token, ref state);
        }

        return state.BuildSnapshot();
    }

    private static void ProcessSingleRecord(ReadOnlySpan<char> token, ref ParseState state)
    {
        if (token.Length < 2 || token[1] != ' ')
            return;

        switch (token[0])
        {
            case '#':
                ParseBranchHeader(token, ref state);
                break;

            case '1':
                ParseOrdinaryChange(token, ref state);
                break;

            case 'u':
                ParseUnmergedEntry(token, ref state);
                break;

            case '?':
            {
                var pathSpan = token[2..];
                if (!pathSpan.IsEmpty)
                {
                    string path = pathSpan.ToString();
                    state.GetUntracked().Add(new GitFileChange(
                        RelativePath: path,
                        FullPath: CombineRepositoryPath(state.NormalizedRoot, path),
                        OriginalRelativePath: null,
                        Kind: GitFileChangeKind.Untracked,
                        IndexCode: '?',
                        WorkTreeCode: '?',
                        IsStaged: false));
                }
                break;
            }
            // Ignored entries ("! <path>") and unknown future header types are skipped safely.
        }
    }

    private static void ParseBranchHeader(ReadOnlySpan<char> token, ref ParseState state)
    {
        if (token.StartsWith(BranchOidPrefix, StringComparison.Ordinal))
        {
            var value = token[BranchOidPrefix.Length..];
            if (value.SequenceEqual("(initial)"))
            {
                state.HeadOid = null;
                state.IsInitialBranch = true;
            }
            else if (!value.IsEmpty)
            {
                state.HeadOid = value.ToString();
                state.IsInitialBranch = false;
            }
            return;
        }

        if (token.StartsWith(BranchHeadPrefix, StringComparison.Ordinal))
        {
            var value = token[BranchHeadPrefix.Length..];
            if (value.SequenceEqual("(detached)"))
            {
                state.RawBranchHead = null;
                state.IsDetachedHead = true;
            }
            else if (!value.IsEmpty)
            {
                state.RawBranchHead = value.ToString();
                state.IsDetachedHead = false;
            }
            return;
        }

        if (token.StartsWith(BranchUpstreamPrefix, StringComparison.Ordinal))
        {
            var value = token[BranchUpstreamPrefix.Length..];
            state.UpstreamBranch = !value.IsEmpty ? value.ToString() : null;
            return;
        }

        if (token.StartsWith(BranchAheadBehindPrefix, StringComparison.Ordinal))
        {
            var value = token[BranchAheadBehindPrefix.Length..];
            int spaceIndex = value.IndexOf(' ');
            if (spaceIndex > 0 && spaceIndex + 1 < value.Length)
            {
                var aheadSpan = value[..spaceIndex].TrimStart('+');
                var behindSpan = value[(spaceIndex + 1)..].TrimStart('-');

                if (int.TryParse(aheadSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ahead) && ahead >= 0)
                    state.AheadCount = ahead;
                if (int.TryParse(behindSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out var behind) && behind >= 0)
                    state.BehindCount = behind;
            }
        }
    }

    private static void ParseOrdinaryChange(ReadOnlySpan<char> token, ref ParseState state)
    {
        // Format: 1 <XY> <sub> <mH> <mI> <mW> <hH> <hI> <path>
        if (!TryExtractXYAndRemainder(token, fixedFieldCount: 8, out char indexCode, out char workTreeCode, out var pathSpan))
            return;

        string path = pathSpan.ToString();
        string fullPath = CombineRepositoryPath(state.NormalizedRoot, path);

        if (indexCode != '.')
        {
            state.GetStaged().Add(new GitFileChange(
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
            state.GetWorkingTree().Add(new GitFileChange(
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
        ReadOnlySpan<char> token,
        string? originalPath,
        ref ParseState state)
    {
        // Format (-z): 2 <XY> <sub> <mH> <mI> <mW> <hH> <hI> <X><score> <path>\0<origPath>\0
        if (!TryExtractXYAndRemainder(token, fixedFieldCount: 9, out char indexCode, out char workTreeCode, out var pathSpan))
            return;

        string path = pathSpan.ToString();
        string fullPath = CombineRepositoryPath(state.NormalizedRoot, path);
        string? normalizedOriginal = string.IsNullOrEmpty(originalPath) ? null : originalPath;

        if (indexCode != '.')
        {
            state.GetStaged().Add(new GitFileChange(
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
            state.GetWorkingTree().Add(new GitFileChange(
                RelativePath: path,
                FullPath: fullPath,
                OriginalRelativePath: workTreeCode is 'R' or 'C' ? normalizedOriginal : null,
                Kind: MapChangeKind(workTreeCode),
                IndexCode: indexCode,
                WorkTreeCode: workTreeCode,
                IsStaged: false));
        }
    }

    private static void ParseUnmergedEntry(ReadOnlySpan<char> token, ref ParseState state)
    {
        // Format: u <XY> <sub> <m1> <m2> <m3> <mW> <h1> <h2> <h3> <path>
        if (!TryExtractUnmergedFields(
                token,
                out var xySpan,
                out var baseOidSpan,
                out var oursOidSpan,
                out var theirsOidSpan,
                out var pathSpan))
        {
            return;
        }

        char indexCode = xySpan[0];
        char workTreeCode = xySpan[1];
        var conflict = new GitConflictInfo(
            StatusCode: InternConflictStatusCode(xySpan[..2]),
            BaseOid: NormalizeStageOid(baseOidSpan),
            OursOid: NormalizeStageOid(oursOidSpan),
            TheirsOid: NormalizeStageOid(theirsOidSpan));

        string path = pathSpan.ToString();
        state.GetConflicts().Add(new GitFileChange(
            RelativePath: path,
            FullPath: CombineRepositoryPath(state.NormalizedRoot, path),
            OriginalRelativePath: null,
            Kind: GitFileChangeKind.Unmerged,
            IndexCode: indexCode,
            WorkTreeCode: workTreeCode,
            IsStaged: false,
            Conflict: conflict));
    }

    private static bool TryExtractXYAndRemainder(
        ReadOnlySpan<char> token,
        int fixedFieldCount,
        out char indexCode,
        out char workTreeCode,
        out ReadOnlySpan<char> remainder)
    {
        indexCode = default;
        workTreeCode = default;
        remainder = default;

        int start = 0;
        for (int field = 0; field < fixedFieldCount; field++)
        {
            int relSpace = token[start..].IndexOf(' ');
            if (relSpace < 0)
                return false;

            if (field == 1)
            {
                if (relSpace < 2)
                    return false;
                indexCode = token[start];
                workTreeCode = token[start + 1];
            }

            start += relSpace + 1;
        }

        if (start >= token.Length)
            return false;

        remainder = token[start..];
        return true;
    }

    private static bool TryExtractUnmergedFields(
        ReadOnlySpan<char> token,
        out ReadOnlySpan<char> xySpan,
        out ReadOnlySpan<char> baseOidSpan,
        out ReadOnlySpan<char> oursOidSpan,
        out ReadOnlySpan<char> theirsOidSpan,
        out ReadOnlySpan<char> remainder)
    {
        xySpan = default;
        baseOidSpan = default;
        oursOidSpan = default;
        theirsOidSpan = default;
        remainder = default;

        int start = 0;
        for (int field = 0; field < 10; field++)
        {
            int relSpace = token[start..].IndexOf(' ');
            if (relSpace < 0)
                return false;

            switch (field)
            {
                case 1:
                    xySpan = token.Slice(start, relSpace);
                    if (xySpan.Length < 2)
                        return false;
                    break;
                case 7:
                    baseOidSpan = token.Slice(start, relSpace);
                    break;
                case 8:
                    oursOidSpan = token.Slice(start, relSpace);
                    break;
                case 9:
                    theirsOidSpan = token.Slice(start, relSpace);
                    break;
            }

            start += relSpace + 1;
        }

        if (start >= token.Length)
            return false;

        remainder = token[start..];
        return true;
    }

    private static bool TryReadNextZeroDelimitedBytes(
        ReadOnlySpan<byte> data,
        ref int offset,
        out ReadOnlySpan<byte> record)
    {
        if (offset >= data.Length)
        {
            record = default;
            return false;
        }

        int nulIdx = data[offset..].IndexOf((byte)0);
        if (nulIdx < 0)
        {
            record = data[offset..];
            offset = data.Length;
            return true;
        }

        record = data.Slice(offset, nulIdx);
        offset += nulIdx + 1;
        return true;
    }

    private static bool TryReadNextZeroDelimitedChars(
        ReadOnlySpan<char> data,
        ref int offset,
        out ReadOnlySpan<char> record)
    {
        if (offset >= data.Length)
        {
            record = default;
            return false;
        }

        int nulIdx = data[offset..].IndexOf('\0');
        if (nulIdx < 0)
        {
            record = data[offset..];
            offset = data.Length;
            return true;
        }

        record = data.Slice(offset, nulIdx);
        offset += nulIdx + 1;
        return true;
    }

    private static ReadOnlySpan<char> DecodeRecordToSpan(
        ReadOnlySpan<byte> recordBytes,
        Span<char> stackBuf,
        ref char[]? rentedBuf)
    {
        int maxChars = Utf8Decoder.GetMaxCharCount(recordBytes.Length);
        Span<char> dest;
        if (maxChars <= stackBuf.Length)
        {
            dest = stackBuf;
        }
        else
        {
            if (rentedBuf is null || rentedBuf.Length < maxChars)
            {
                if (rentedBuf is not null)
                    ArrayPool<char>.Shared.Return(rentedBuf);
                rentedBuf = ArrayPool<char>.Shared.Rent(maxChars);
            }
            dest = rentedBuf;
        }

        int written = Utf8Decoder.GetChars(recordBytes, dest);
        return dest[..written];
    }

    private static int EstimateEntryCapacity(int payloadLength) =>
        Math.Clamp(payloadLength / 96, 4, 1024);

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

    private static string InternConflictStatusCode(ReadOnlySpan<char> xy) => xy switch
    {
        "UU" => "UU",
        "AA" => "AA",
        "DD" => "DD",
        "AU" => "AU",
        "UA" => "UA",
        "DU" => "DU",
        "UD" => "UD",
        _ => xy.ToString(),
    };

    private static string? NormalizeStageOid(ReadOnlySpan<char> oid) =>
        oid.IsEmpty || oid.IndexOfAnyExcept('0') < 0
            ? null
            : oid.ToString();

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

    private struct ParseState(string normalizedRoot, int estimatedCapacity)
    {
        public readonly string NormalizedRoot = normalizedRoot;
        private readonly int estimatedCapacity = estimatedCapacity;

        public string? HeadOid;
        public string? RawBranchHead;
        public string? UpstreamBranch;
        public int AheadCount;
        public int BehindCount;
        public bool IsDetachedHead;
        public bool IsInitialBranch;

        private List<GitFileChange>? staged;
        private List<GitFileChange>? workingTree;
        private List<GitFileChange>? untracked;
        private List<GitFileChange>? conflicts;

        public List<GitFileChange> GetStaged() => staged ??= [with(capacity: estimatedCapacity)];
        public List<GitFileChange> GetWorkingTree() => workingTree ??= [with(capacity: estimatedCapacity)];
        public List<GitFileChange> GetUntracked() => untracked ??= [with(capacity: Math.Min(estimatedCapacity, 64))];
        public List<GitFileChange> GetConflicts() => conflicts ??= [with(capacity: 8)];

        public readonly GitRepositorySnapshot BuildSnapshot()
        {
            string? branchName;
            if (IsDetachedHead)
            {
                branchName = !string.IsNullOrEmpty(HeadOid)
                    ? $"HEAD (detached at {HeadOid[..Math.Min(7, HeadOid.Length)]})"
                    : "HEAD (detached)";
            }
            else
            {
                branchName = RawBranchHead;
            }

            return new GitRepositorySnapshot(
                IsGitAvailable: true,
                IsRepository: true,
                RepositoryRoot: NormalizedRoot,
                BranchName: branchName,
                HeadOid: HeadOid,
                UpstreamBranch: UpstreamBranch,
                AheadCount: AheadCount,
                BehindCount: BehindCount,
                StagedChanges: staged ?? (IReadOnlyList<GitFileChange>)Array.Empty<GitFileChange>(),
                WorkingTreeChanges: workingTree ?? (IReadOnlyList<GitFileChange>)Array.Empty<GitFileChange>(),
                UntrackedFiles: untracked ?? (IReadOnlyList<GitFileChange>)Array.Empty<GitFileChange>(),
                MergeConflicts: conflicts ?? (IReadOnlyList<GitFileChange>)Array.Empty<GitFileChange>(),
                IsDetachedHead: IsDetachedHead,
                IsInitialBranch: IsInitialBranch);
        }
    }
}

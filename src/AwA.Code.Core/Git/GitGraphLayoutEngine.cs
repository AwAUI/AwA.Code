using System.Buffers;
using System.Globalization;
using System.Text;

namespace AwA.Code.Core.Git;

/// <summary>
/// Pure, deterministic, AOT-safe parser and topological lane layout engine for Git commit history graphs.
/// Parses <c>\x1e</c>-delimited / <c>\x1f</c>-field-delimited <c>git log</c> byte output via
/// <see cref="ReadOnlySpan{T}"/> without regular expressions or reflection, and assigns compact
/// O(N * activeLanes) DAG lanes, pass-through rails, and merge curves.
/// </summary>
public static class GitGraphLayoutEngine
{
    public const int ColorPaletteSize = 8;

    private const byte NullRecordSeparatorByte = 0x00;
    private const byte RecordSeparatorByte = 0x1E;
    private const byte FieldSeparatorByte = 0x1F;
    private const int MinimumFieldCount = 8;
    private const int ExpectedFieldCount = 9;

    private static readonly UTF8Encoding LenientUtf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
    private static readonly SearchValues<byte> LineBreakBytes = SearchValues.Create("\r\n"u8);

    /// <summary>
    /// Parses raw UTF-8 bytes from
    /// <c>git log --topo-order --format=%H%x1f%h%x1f%P%x1f%an%x1f%ae%x1f%aI%x1f%D%x1f%s%x1f%b%x00</c>.
    /// Uses NUL record framing when present (so literal <c>0x1E</c> bytes in commit messages never
    /// split records), and remains backward-compatible with legacy <c>0x1E</c>-delimited / 8-field records.
    /// </summary>
    public static IReadOnlyList<GitGraphCommit> ParseGitLogOutput(ReadOnlySpan<byte> stdoutBytes)
    {
        if (stdoutBytes.IsEmpty)
            return [];

        byte recordSeparator = stdoutBytes.IndexOf(NullRecordSeparatorByte) >= 0
            ? NullRecordSeparatorByte
            : RecordSeparatorByte;

        List<GitGraphCommit> commits = [with(capacity: EstimateCommitCount(stdoutBytes, recordSeparator))];
        ReadOnlySpan<byte> remaining = stdoutBytes;

        while (!remaining.IsEmpty)
        {
            int rsIndex = remaining.IndexOf(recordSeparator);
            ReadOnlySpan<byte> recordBytes;
            if (rsIndex >= 0)
            {
                recordBytes = remaining[..rsIndex];
                remaining = remaining[(rsIndex + 1)..];
            }
            else
            {
                recordBytes = remaining;
                remaining = ReadOnlySpan<byte>.Empty;
            }

            recordBytes = TrimLineBreaks(recordBytes);
            if (recordBytes.IsEmpty)
                continue;

            if (TryParseCommitRecord(recordBytes, out var commit))
                commits.Add(commit);
        }

        return commits;
    }

    /// <summary>
    /// Parses a comma-separated <c>%D</c> ref decoration string into structured <see cref="GitRefDecoration"/> items.
    /// </summary>
    public static IReadOnlyList<GitRefDecoration> ParseRefDecorations(ReadOnlySpan<char> rawRefs)
    {
        var trimmed = rawRefs.Trim();
        if (trimmed.IsEmpty)
            return [];

        List<GitRefDecoration> refs = [with(capacity: 4)];
        while (!trimmed.IsEmpty)
        {
            int commaIndex = trimmed.IndexOf(',');
            ReadOnlySpan<char> token;
            if (commaIndex >= 0)
            {
                token = trimmed[..commaIndex].Trim();
                trimmed = trimmed[(commaIndex + 1)..].TrimStart();
            }
            else
            {
                token = trimmed.Trim();
                trimmed = ReadOnlySpan<char>.Empty;
            }

            if (token.IsEmpty)
                continue;

            if (TryParseSingleRefDecoration(token, out var decoration))
                refs.Add(decoration);
        }

        return refs.Count > 0 ? refs : [];
    }

    /// <summary>
    /// Computes deterministic O(N * activeLanes) topological lane columns, pass-through rails,
    /// converging incoming edges, and branching/merging outgoing edges for <paramref name="commits"/>.
    /// </summary>
    public static GitGraphSnapshot ComputeLayout(
        string repositoryRoot,
        IReadOnlyList<GitGraphCommit> commits,
        bool hasMore = false,
        string? branchFilter = null,
        string? searchQuery = null)
    {
        ArgumentNullException.ThrowIfNull(commits);

        var normalizedRoot = repositoryRoot ?? string.Empty;
        if (commits.Count == 0)
        {
            return new GitGraphSnapshot(
                RepositoryRoot: normalizedRoot,
                Rows: [],
                MaxLanes: 0,
                HasMore: hasMore,
                ActiveBranchFilter: branchFilter,
                SearchQuery: searchQuery);
        }

        List<(string ExpectedHash, int ColorIndex)?> activeLanes = [with(capacity: 8)];
        List<GitGraphRow> rows = [with(capacity: commits.Count)];
        int nextColor = 0;
        int maxLanes = 0;

        for (int i = 0; i < commits.Count; i++)
        {
            var commit = commits[i];
            int column = -1;
            int colorIndex = 0;

            List<GitGraphEdge>? incomingEdges = null;
            List<(int Column, int ColorIndex)>? passThroughLanes = null;

            for (int lane = 0; lane < activeLanes.Count; lane++)
            {
                var slot = activeLanes[lane];
                if (slot is not { } active)
                    continue;

                if (string.Equals(active.ExpectedHash, commit.Hash, StringComparison.Ordinal))
                {
                    if (column < 0)
                    {
                        column = lane;
                        colorIndex = active.ColorIndex;
                        incomingEdges ??= [with(capacity: 2)];
                        incomingEdges.Add(new GitGraphEdge(lane, lane, active.ColorIndex, IsMerge: false));
                    }
                    else
                    {
                        incomingEdges ??= [with(capacity: 2)];
                        incomingEdges.Add(new GitGraphEdge(lane, column, active.ColorIndex, IsMerge: false));
                        activeLanes[lane] = null;
                    }
                }
                else
                {
                    passThroughLanes ??= [with(capacity: activeLanes.Count)];
                    passThroughLanes.Add((lane, active.ColorIndex));
                }
            }

            if (column < 0)
            {
                column = AllocateLaneSlot(activeLanes);
                colorIndex = nextColor++ % ColorPaletteSize;
                activeLanes[column] = (commit.Hash, colorIndex);
            }

            var parents = commit.ParentHashes;
            List<GitGraphEdge>? outgoingEdges = null;

            if (parents.Count == 0)
            {
                activeLanes[column] = null;
            }
            else
            {
                outgoingEdges = [with(capacity: parents.Count)];

                // First parent: continue straight on current lane unless another lane already expects it.
                var firstParent = parents[0];
                int existingFirstCol = FindLaneExpecting(activeLanes, firstParent, excludeColumn: column);
                if (existingFirstCol >= 0)
                {
                    outgoingEdges.Add(new GitGraphEdge(column, existingFirstCol, colorIndex, IsMerge: false));
                    activeLanes[column] = null;
                }
                else
                {
                    activeLanes[column] = (firstParent, colorIndex);
                    outgoingEdges.Add(new GitGraphEdge(column, column, colorIndex, IsMerge: false));
                }

                // Additional parents (merge / octopus merge parents).
                for (int p = 1; p < parents.Count; p++)
                {
                    var mergeParent = parents[p];
                    int existingMergeCol = FindLaneExpecting(activeLanes, mergeParent, excludeColumn: -1);
                    if (existingMergeCol >= 0)
                    {
                        int mergeColor = activeLanes[existingMergeCol]!.Value.ColorIndex;
                        outgoingEdges.Add(new GitGraphEdge(column, existingMergeCol, mergeColor, IsMerge: true));
                    }
                    else
                    {
                        int newCol = AllocateLaneSlot(activeLanes);
                        int newColor = nextColor++ % ColorPaletteSize;
                        activeLanes[newCol] = (mergeParent, newColor);
                        outgoingEdges.Add(new GitGraphEdge(column, newCol, newColor, IsMerge: true));
                    }
                }
            }

            TrimTrailingNullSlots(activeLanes);

            int rowLaneCount = ComputeRowLaneCount(
                column,
                activeLanes.Count,
                passThroughLanes,
                incomingEdges,
                outgoingEdges);

            if (rowLaneCount > maxLanes)
                maxLanes = rowLaneCount;

            rows.Add(new GitGraphRow(
                Commit: commit,
                Column: column,
                ColorIndex: colorIndex,
                LaneCount: rowLaneCount,
                PassThroughLanes: passThroughLanes is { Count: > 0 } ? passThroughLanes : [],
                IncomingEdges: incomingEdges is { Count: > 0 } ? incomingEdges : [],
                OutgoingEdges: outgoingEdges is { Count: > 0 } ? outgoingEdges : [],
                IsMergeCommit: parents.Count > 1));
        }

        return new GitGraphSnapshot(
            RepositoryRoot: normalizedRoot,
            Rows: rows,
            MaxLanes: maxLanes,
            HasMore: hasMore,
            ActiveBranchFilter: branchFilter,
            SearchQuery: searchQuery);
    }

    /// <summary>
    /// Case-insensitive client-side match across subject, author name/email, full/short commit hash, and ref names.
    /// </summary>
    public static bool MatchesSearchQuery(GitGraphCommit commit, string? searchQuery)
    {
        ArgumentNullException.ThrowIfNull(commit);
        if (string.IsNullOrWhiteSpace(searchQuery))
            return true;

        var needle = searchQuery.AsSpan().Trim();
        if (needle.IsEmpty)
            return true;

        if (commit.Subject.AsSpan().Contains(needle, StringComparison.OrdinalIgnoreCase) ||
            commit.Body.AsSpan().Contains(needle, StringComparison.OrdinalIgnoreCase) ||
            commit.AuthorName.AsSpan().Contains(needle, StringComparison.OrdinalIgnoreCase) ||
            commit.AuthorEmail.AsSpan().Contains(needle, StringComparison.OrdinalIgnoreCase) ||
            commit.ShortHash.AsSpan().Contains(needle, StringComparison.OrdinalIgnoreCase) ||
            commit.Hash.AsSpan().Contains(needle, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var refs = commit.Refs;
        for (int i = 0; i < refs.Count; i++)
        {
            if (refs[i].Name.AsSpan().Contains(needle, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static bool TryParseCommitRecord(ReadOnlySpan<byte> recordBytes, out GitGraphCommit commit)
    {
        commit = null!;

        // Split into up to 9 fields delimited by 0x1F (US). Field 8 (%b) consumes the remainder of the record.
        Span<Range> fieldRanges = stackalloc Range[ExpectedFieldCount];
        int fieldCount = 0;
        int offset = 0;

        while (fieldCount < ExpectedFieldCount - 1)
        {
            int nextSep = recordBytes[offset..].IndexOf(FieldSeparatorByte);
            if (nextSep < 0)
                break;

            fieldRanges[fieldCount++] = new Range(offset, offset + nextSep);
            offset += nextSep + 1;
        }

        fieldRanges[fieldCount++] = new Range(offset, recordBytes.Length);
        if (fieldCount < MinimumFieldCount)
            return false;

        var hashBytes = TrimLineBreaks(recordBytes[fieldRanges[0]]);
        if (hashBytes.IsEmpty)
            return false;

        var hash = LenientUtf8NoBom.GetString(hashBytes).Trim();
        if (hash.Length == 0)
            return false;

        var shortHashRaw = LenientUtf8NoBom.GetString(recordBytes[fieldRanges[1]]).Trim();
        var shortHash = shortHashRaw.Length > 0 ? shortHashRaw : hash[..Math.Min(7, hash.Length)];

        var parentsSpan = recordBytes[fieldRanges[2]];
        IReadOnlyList<string> parents = parentsSpan.IsEmpty
            ? []
            : ParseSpaceSeparatedTokens(LenientUtf8NoBom.GetString(parentsSpan).AsSpan());

        var authorName = LenientUtf8NoBom.GetString(recordBytes[fieldRanges[3]]);
        var authorEmail = LenientUtf8NoBom.GetString(recordBytes[fieldRanges[4]]);

        var dateRaw = LenientUtf8NoBom.GetString(recordBytes[fieldRanges[5]]).Trim();
        DateTimeOffset.TryParse(
            dateRaw,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var authoredAt);

        var refsSpan = recordBytes[fieldRanges[6]];
        IReadOnlyList<GitRefDecoration> refs = refsSpan.IsEmpty
            ? []
            : ParseRefDecorations(LenientUtf8NoBom.GetString(refsSpan).AsSpan());

        var subject = LenientUtf8NoBom.GetString(TrimTrailingLineBreaks(recordBytes[fieldRanges[7]]));
        var body = fieldCount >= ExpectedFieldCount
            ? LenientUtf8NoBom.GetString(TrimTrailingLineBreaks(recordBytes[fieldRanges[8]])).Replace("\r\n", "\n", StringComparison.Ordinal)
            : string.Empty;

        commit = new GitGraphCommit(
            Hash: hash,
            ShortHash: shortHash,
            ParentHashes: parents,
            AuthorName: authorName,
            AuthorEmail: authorEmail,
            AuthoredAt: authoredAt,
            Subject: subject,
            Refs: refs,
            Body: body);
        return true;
    }

    private static bool TryParseSingleRefDecoration(ReadOnlySpan<char> token, out GitRefDecoration decoration)
    {
        const string headArrowPrefix = "HEAD -> ";
        const string tagPrefix = "tag: ";
        const string refsHeadsPrefix = "refs/heads/";
        const string refsRemotesPrefix = "refs/remotes/";
        const string refsTagsPrefix = "refs/tags/";

        if (token.StartsWith(headArrowPrefix, StringComparison.Ordinal))
        {
            var branchName = token[headArrowPrefix.Length..].Trim();
            if (branchName.StartsWith(refsHeadsPrefix, StringComparison.Ordinal))
                branchName = branchName[refsHeadsPrefix.Length..];

            if (!branchName.IsEmpty)
            {
                decoration = new GitRefDecoration(branchName.ToString(), GitRefDecorationKind.LocalBranch, IsCurrentHead: true);
                return true;
            }
        }

        if (token.Equals("HEAD", StringComparison.Ordinal))
        {
            decoration = new GitRefDecoration("HEAD", GitRefDecorationKind.Head, IsCurrentHead: true);
            return true;
        }

        if (token.StartsWith(tagPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var tagName = token[tagPrefix.Length..].Trim();
            if (tagName.StartsWith(refsTagsPrefix, StringComparison.Ordinal))
                tagName = tagName[refsTagsPrefix.Length..];

            if (!tagName.IsEmpty)
            {
                decoration = new GitRefDecoration(tagName.ToString(), GitRefDecorationKind.Tag, IsCurrentHead: false);
                return true;
            }
        }

        if (token.StartsWith(refsHeadsPrefix, StringComparison.Ordinal))
        {
            var localName = token[refsHeadsPrefix.Length..].Trim();
            if (!localName.IsEmpty)
            {
                decoration = new GitRefDecoration(localName.ToString(), GitRefDecorationKind.LocalBranch, IsCurrentHead: false);
                return true;
            }
        }

        if (token.StartsWith(refsRemotesPrefix, StringComparison.Ordinal))
        {
            var remoteName = token[refsRemotesPrefix.Length..].Trim();
            if (!remoteName.IsEmpty)
            {
                decoration = new GitRefDecoration(remoteName.ToString(), GitRefDecorationKind.RemoteBranch, IsCurrentHead: false);
                return true;
            }
        }

        if (token.StartsWith(refsTagsPrefix, StringComparison.Ordinal))
        {
            var tagName = token[refsTagsPrefix.Length..].Trim();
            if (!tagName.IsEmpty)
            {
                decoration = new GitRefDecoration(tagName.ToString(), GitRefDecorationKind.Tag, IsCurrentHead: false);
                return true;
            }
        }

        if (token.IndexOf('/') >= 0 && !token.Equals("HEAD", StringComparison.Ordinal))
        {
            decoration = new GitRefDecoration(token.ToString(), GitRefDecorationKind.RemoteBranch, IsCurrentHead: false);
            return true;
        }

        decoration = new GitRefDecoration(token.ToString(), GitRefDecorationKind.LocalBranch, IsCurrentHead: false);
        return true;
    }

    private static IReadOnlyList<string> ParseSpaceSeparatedTokens(ReadOnlySpan<char> span)
    {
        span = span.Trim();
        if (span.IsEmpty)
            return [];

        List<string> tokens = [with(capacity: 2)];
        while (!span.IsEmpty)
        {
            int spaceIndex = span.IndexOf(' ');
            if (spaceIndex < 0)
            {
                tokens.Add(span.ToString());
                break;
            }

            if (spaceIndex > 0)
                tokens.Add(span[..spaceIndex].ToString());

            span = span[(spaceIndex + 1)..].TrimStart(' ');
        }

        return tokens.Count > 0 ? tokens : [];
    }

    private static int FindLaneExpecting(
        List<(string ExpectedHash, int ColorIndex)?> activeLanes,
        string hash,
        int excludeColumn)
    {
        for (int i = 0; i < activeLanes.Count; i++)
        {
            if (i == excludeColumn)
                continue;

            if (activeLanes[i] is { } slot && string.Equals(slot.ExpectedHash, hash, StringComparison.Ordinal))
                return i;
        }

        return -1;
    }

    private static int AllocateLaneSlot(List<(string ExpectedHash, int ColorIndex)?> activeLanes)
    {
        for (int i = 0; i < activeLanes.Count; i++)
        {
            if (activeLanes[i] is null)
                return i;
        }

        activeLanes.Add(null);
        return activeLanes.Count - 1;
    }

    private static void TrimTrailingNullSlots(List<(string ExpectedHash, int ColorIndex)?> activeLanes)
    {
        int i = activeLanes.Count - 1;
        while (i >= 0 && activeLanes[i] is null)
        {
            activeLanes.RemoveAt(i);
            i--;
        }
    }

    private static int ComputeRowLaneCount(
        int commitColumn,
        int activeCountAfterTrim,
        List<(int Column, int ColorIndex)>? passThroughLanes,
        List<GitGraphEdge>? incomingEdges,
        List<GitGraphEdge>? outgoingEdges)
    {
        int maxCol = Math.Max(commitColumn, activeCountAfterTrim - 1);

        if (passThroughLanes is not null)
        {
            for (int i = 0; i < passThroughLanes.Count; i++)
            {
                if (passThroughLanes[i].Column > maxCol)
                    maxCol = passThroughLanes[i].Column;
            }
        }

        if (incomingEdges is not null)
        {
            for (int i = 0; i < incomingEdges.Count; i++)
            {
                var edge = incomingEdges[i];
                if (edge.FromColumn > maxCol) maxCol = edge.FromColumn;
                if (edge.ToColumn > maxCol) maxCol = edge.ToColumn;
            }
        }

        if (outgoingEdges is not null)
        {
            for (int i = 0; i < outgoingEdges.Count; i++)
            {
                var edge = outgoingEdges[i];
                if (edge.FromColumn > maxCol) maxCol = edge.FromColumn;
                if (edge.ToColumn > maxCol) maxCol = edge.ToColumn;
            }
        }

        return Math.Max(1, maxCol + 1);
    }

    private static ReadOnlySpan<byte> TrimLineBreaks(ReadOnlySpan<byte> span)
    {
        while (!span.IsEmpty && LineBreakBytes.Contains(span[0]))
            span = span[1..];
        return TrimTrailingLineBreaks(span);
    }

    private static ReadOnlySpan<byte> TrimTrailingLineBreaks(ReadOnlySpan<byte> span)
    {
        while (!span.IsEmpty && LineBreakBytes.Contains(span[^1]))
            span = span[..^1];
        return span;
    }

    private static int EstimateCommitCount(ReadOnlySpan<byte> stdoutBytes, byte recordSeparator)
    {
        int count = stdoutBytes.Count(recordSeparator);
        return Math.Clamp(count, 4, 2048);
    }
}

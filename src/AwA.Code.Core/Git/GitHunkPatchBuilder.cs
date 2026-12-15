using System.Buffers;
using System.Globalization;
using System.Text;

namespace AwA.Code.Core.Git;

/// <summary>
/// Deterministic 1-based line diff hunk extracted between an original text snapshot and a modified text snapshot.
/// Suitable for generating <c>git apply --unidiff-zero</c> patches and pure in-memory hunk reverts.
/// </summary>
public sealed record GitDiffHunk(
    int Index,
    int OriginalStartLine,
    int OriginalLineCount,
    int ModifiedStartLine,
    int ModifiedLineCount,
    IReadOnlyList<string> RemovedLines,
    IReadOnlyList<string> AddedLines)
{
    /// <summary>True when this hunk includes the final original line and the original text lacked a trailing newline.</summary>
    public bool OriginalMissingTrailingNewline { get; init; }

    /// <summary>True when this hunk includes the final modified line and the modified text lacked a trailing newline.</summary>
    public bool ModifiedMissingTrailingNewline { get; init; }

    /// <summary>True when the source text for this hunk uses CRLF (<c>\r\n</c>) line endings.</summary>
    public bool UseCrLf { get; init; }
}

/// <summary>
/// Pure, AOT-safe, zero-LINQ C# 15 unified diff hunk extractor, <c>git apply --unidiff-zero</c> patch builder,
/// and text-level hunk reverter.
/// </summary>
public static class GitHunkPatchBuilder
{
    private const long MaxExactLcsCells = 500_000;
    private const int BoundedLookAhead = 32;
    private const string NoNewlineMarker = "\\ No newline at end of file";

    private readonly record struct LineSlice(int Start, int Length);

    private readonly struct SlicedLines(
        string source,
        LineSlice[] buffer,
        int count,
        bool endsWithNewline,
        bool hasCrLf)
    {
        public string Source { get; } = source;
        public LineSlice[] Buffer { get; } = buffer;
        public int Count { get; } = count;
        public bool EndsWithNewline { get; } = endsWithNewline;
        public bool HasCrLf { get; } = hasCrLf;

        public ReadOnlySpan<char> GetLineSpan(int index)
        {
            var slice = Buffer[index];
            return slice.Length == 0 ? ReadOnlySpan<char>.Empty : Source.AsSpan(slice.Start, slice.Length);
        }

        public string GetLineString(int index)
        {
            var slice = Buffer[index];
            return slice.Length == 0 ? string.Empty : Source.Substring(slice.Start, slice.Length);
        }

        public void ReturnToPool()
        {
            if (Buffer.Length > 0)
                ArrayPool<LineSlice>.Shared.Return(Buffer);
        }
    }

    /// <summary>
    /// Computes ordered, deterministic 1-based <see cref="GitDiffHunk"/> entries between
    /// <paramref name="originalText"/> and <paramref name="modifiedText"/>.
    /// Handles empty files, CRLF vs LF, and trailing newline differences cleanly.
    /// </summary>
    public static IReadOnlyList<GitDiffHunk> ComputeHunks(string originalText, string modifiedText)
    {
        var orig = originalText ?? string.Empty;
        var mod = modifiedText ?? string.Empty;

        if (string.Equals(orig, mod, StringComparison.Ordinal))
            return [];

        var origSplit = SplitLineSlices(orig);
        var modSplit = SplitLineSlices(mod);
        try
        {
            int origLen = origSplit.Count;
            int modLen = modSplit.Count;
            bool useCrLf = origSplit.HasCrLf;

            // Fast exact-equality check (e.g. differing only in CRLF vs LF) including trailing newline presence.
            if (origLen == modLen && origSplit.EndsWithNewline == modSplit.EndsWithNewline)
            {
                bool identical = true;
                for (int i = 0; i < origLen; i++)
                {
                    if (!origSplit.GetLineSpan(i).SequenceEqual(modSplit.GetLineSpan(i)))
                    {
                        identical = false;
                        break;
                    }
                }

                if (identical)
                    return [];
            }

            // Compute common prefix (treating the final line as non-equal if its trailing-newline status differs).
            int prefix = 0;
            int minLen = Math.Min(origLen, modLen);
            while (prefix < minLen && LinesEqualForGit(origSplit, prefix, modSplit, prefix))
                prefix++;

            // Compute common suffix without overlapping prefix.
            int suffix = 0;
            while (suffix < (origLen - prefix) &&
                   suffix < (modLen - prefix) &&
                   LinesEqualForGit(origSplit, origLen - 1 - suffix, modSplit, modLen - 1 - suffix))
            {
                suffix++;
            }

            int m = origLen - prefix - suffix;
            int n = modLen - prefix - suffix;

            if (m == 0 && n == 0)
                return [];

            if (m == 0 || n == 0)
            {
                return
                [
                    CreateHunk(
                        index: 0,
                        origZeroStart: prefix,
                        origCount: m,
                        modZeroStart: prefix,
                        modCount: n,
                        origSplit: origSplit,
                        modSplit: modSplit,
                        useCrLf: useCrLf),
                ];
            }

            if ((long)(m + 1) * (n + 1) <= MaxExactLcsCells)
                return ComputeHunksViaLcs(origSplit, modSplit, prefix, m, n, useCrLf);

            return ComputeHunksBoundedWindow(origSplit, modSplit, prefix, m, n, useCrLf);
        }
        finally
        {
            origSplit.ReturnToPool();
            modSplit.ReturnToPool();
        }
    }

    /// <summary>
    /// Produces a valid <c>git apply --unidiff-zero</c> unified diff patch for a single <paramref name="hunk"/>.
    /// When <paramref name="reverse"/> is <c>false</c>, produces a forward patch anchored at
    /// <see cref="GitDiffHunk.OriginalStartLine"/> for applying onto the original/index file.
    /// When <paramref name="reverse"/> is <c>true</c>, produces an inverted patch anchored at
    /// <see cref="GitDiffHunk.ModifiedStartLine"/> for applying directly onto the modified file.
    /// </summary>
    public static string BuildUnifiedPatch(string relativePath, GitDiffHunk hunk, bool reverse = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        ArgumentNullException.ThrowIfNull(hunk);

        var normalizedPath = NormalizeGitPatchPath(relativePath);
        if (!reverse)
        {
            int oldStart = hunk.OriginalStartLine;
            int oldCount = hunk.OriginalLineCount;
            int newCount = hunk.ModifiedLineCount;
            int newStart = ComputeStandaloneCounterpartStart(oldStart, oldCount, newCount);

            return FormatUnifiedPatch(
                normalizedPath,
                oldStart,
                oldCount,
                newStart,
                newCount,
                hunk.RemovedLines,
                hunk.AddedLines,
                oldMissingTrailingNewline: hunk.OriginalMissingTrailingNewline,
                newMissingTrailingNewline: hunk.ModifiedMissingTrailingNewline,
                useCrLf: hunk.UseCrLf,
                isNewFile: false);
        }
        else
        {
            int oldStart = hunk.ModifiedStartLine;
            int oldCount = hunk.ModifiedLineCount;
            int newCount = hunk.OriginalLineCount;
            int newStart = ComputeStandaloneCounterpartStart(oldStart, oldCount, newCount);

            return FormatUnifiedPatch(
                normalizedPath,
                oldStart,
                oldCount,
                newStart,
                newCount,
                hunk.AddedLines,
                hunk.RemovedLines,
                oldMissingTrailingNewline: hunk.ModifiedMissingTrailingNewline,
                newMissingTrailingNewline: hunk.OriginalMissingTrailingNewline,
                useCrLf: hunk.UseCrLf,
                isNewFile: false);
        }
    }

    /// <summary>
    /// Produces a forward-syntax patch whose <c>+</c> coordinates are anchored at
    /// <see cref="GitDiffHunk.ModifiedStartLine"/> so <c>git apply --cached --reverse --unidiff-zero</c>
    /// (which swaps <c>-</c> and <c>+</c>) locates the exact modified line even when earlier hunks shifted line counts.
    /// </summary>
    internal static string BuildUnifiedPatchForGitReverseFlag(string relativePath, GitDiffHunk hunk)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        ArgumentNullException.ThrowIfNull(hunk);

        var normalizedPath = NormalizeGitPatchPath(relativePath);
        int newStart = hunk.ModifiedStartLine;
        int newCount = hunk.ModifiedLineCount;
        int oldCount = hunk.OriginalLineCount;
        int oldStart = ComputeStandaloneCounterpartStart(newStart, newCount, oldCount);

        return FormatUnifiedPatch(
            normalizedPath,
            oldStart,
            oldCount,
            newStart,
            newCount,
            hunk.RemovedLines,
            hunk.AddedLines,
            oldMissingTrailingNewline: hunk.OriginalMissingTrailingNewline,
            newMissingTrailingNewline: hunk.ModifiedMissingTrailingNewline,
            useCrLf: hunk.UseCrLf,
            isNewFile: false);
    }

    /// <summary>
    /// Produces a <c>new file mode 100644</c> unified patch for staging a hunk of an untracked file not yet in the index.
    /// </summary>
    internal static string BuildNewFileUnifiedPatch(string relativePath, GitDiffHunk hunk)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        ArgumentNullException.ThrowIfNull(hunk);

        var normalizedPath = NormalizeGitPatchPath(relativePath);
        return FormatUnifiedPatch(
            normalizedPath,
            oldStart: 0,
            oldCount: 0,
            newStart: 1,
            newCount: hunk.AddedLines.Count,
            removedLines: [],
            addedLines: hunk.AddedLines,
            oldMissingTrailingNewline: false,
            newMissingTrailingNewline: hunk.ModifiedMissingTrailingNewline,
            useCrLf: hunk.UseCrLf,
            isNewFile: true);
    }

    /// <summary>
    /// Returns the new modified file text with <paramref name="hunk"/> cleanly reverted back to
    /// <see cref="GitDiffHunk.RemovedLines"/>, preserving original EOL style (<c>\r\n</c> vs <c>\n</c>)
    /// and trailing newline semantics.
    /// </summary>
    public static string ApplyRevertHunkToText(string modifiedText, GitDiffHunk hunk)
    {
        ArgumentNullException.ThrowIfNull(hunk);

        var text = modifiedText ?? string.Empty;
        var modSplit = SplitLineSlices(text);
        try
        {
            int modLineCount = modSplit.Count;

            string eol = text.Length > 0
                ? (modSplit.HasCrLf ? "\r\n" : "\n")
                : (hunk.UseCrLf ? "\r\n" : "\n");

            int insertIndex;
            int removeCount;
            if (hunk.ModifiedLineCount == 0)
            {
                // Pure deletion in modified text: ModifiedStartLine is the 1-based anchor line preceding the deleted block (0 = top).
                insertIndex = Math.Clamp(hunk.ModifiedStartLine, 0, modLineCount);
                removeCount = 0;
            }
            else
            {
                insertIndex = Math.Clamp(hunk.ModifiedStartLine - 1, 0, modLineCount);
                removeCount = Math.Clamp(hunk.ModifiedLineCount, 0, modLineCount - insertIndex);
            }

            int finalCount = modLineCount - removeCount + hunk.RemovedLines.Count;
            if (finalCount <= 0)
                return string.Empty;

            bool touchesEnd = insertIndex + removeCount >= modLineCount;
            bool trailingNewline;
            if (text.Length == 0)
            {
                trailingNewline = !hunk.OriginalMissingTrailingNewline;
            }
            else if (touchesEnd)
            {
                if (hunk.OriginalMissingTrailingNewline)
                    trailingNewline = false;
                else if (hunk.ModifiedMissingTrailingNewline)
                    trailingNewline = true;
                else
                    trailingNewline = modSplit.EndsWithNewline;
            }
            else
            {
                trailingNewline = modSplit.EndsWithNewline;
            }

            int estimatedChars = finalCount * eol.Length;
            for (int i = 0; i < insertIndex; i++)
                estimatedChars += modSplit.Buffer[i].Length;
            for (int i = 0; i < hunk.RemovedLines.Count; i++)
                estimatedChars += hunk.RemovedLines[i].Length;
            for (int i = insertIndex + removeCount; i < modLineCount; i++)
                estimatedChars += modSplit.Buffer[i].Length;

            var sb = new StringBuilder(estimatedChars);
            bool wroteAny = false;
            for (int i = 0; i < insertIndex; i++)
            {
                if (wroteAny)
                    sb.Append(eol);
                sb.Append(modSplit.GetLineSpan(i));
                wroteAny = true;
            }

            for (int i = 0; i < hunk.RemovedLines.Count; i++)
            {
                if (wroteAny)
                    sb.Append(eol);
                sb.Append(hunk.RemovedLines[i]);
                wroteAny = true;
            }

            for (int i = insertIndex + removeCount; i < modLineCount; i++)
            {
                if (wroteAny)
                    sb.Append(eol);
                sb.Append(modSplit.GetLineSpan(i));
                wroteAny = true;
            }

            if (trailingNewline)
                sb.Append(eol);

            return sb.ToString();
        }
        finally
        {
            modSplit.ReturnToPool();
        }
    }

    private static int ComputeStandaloneCounterpartStart(int anchorStart, int anchorCount, int counterpartCount)
    {
        if (anchorCount == 0)
            return anchorStart + 1;
        if (counterpartCount == 0)
            return Math.Max(0, anchorStart - 1);
        return anchorStart;
    }

    private static string FormatUnifiedPatch(
        string normalizedPath,
        int oldStart,
        int oldCount,
        int newStart,
        int newCount,
        IReadOnlyList<string> removedLines,
        IReadOnlyList<string> addedLines,
        bool oldMissingTrailingNewline,
        bool newMissingTrailingNewline,
        bool useCrLf,
        bool isNewFile)
    {
        string contentEol = useCrLf ? "\r\n" : "\n";
        var sb = new StringBuilder(256 + (removedLines.Count + addedLines.Count) * 48);

        sb.Append("diff --git a/").Append(normalizedPath).Append(" b/").Append(normalizedPath).Append('\n');
        if (isNewFile)
        {
            sb.Append("new file mode 100644\n");
            sb.Append("--- /dev/null\n");
        }
        else
        {
            sb.Append("--- a/").Append(normalizedPath).Append('\n');
        }

        sb.Append("+++ b/").Append(normalizedPath).Append('\n');
        sb.Append("@@ -")
            .Append(oldStart.ToString(CultureInfo.InvariantCulture))
            .Append(',')
            .Append(oldCount.ToString(CultureInfo.InvariantCulture))
            .Append(" +")
            .Append(newStart.ToString(CultureInfo.InvariantCulture))
            .Append(',')
            .Append(newCount.ToString(CultureInfo.InvariantCulture))
            .Append(" @@\n");

        for (int i = 0; i < removedLines.Count; i++)
        {
            sb.Append('-').Append(removedLines[i]);
            bool isLastRemoved = i == removedLines.Count - 1;
            if (isLastRemoved && oldMissingTrailingNewline)
            {
                sb.Append('\n').Append(NoNewlineMarker).Append('\n');
            }
            else
            {
                sb.Append(contentEol);
            }
        }

        for (int i = 0; i < addedLines.Count; i++)
        {
            sb.Append('+').Append(addedLines[i]);
            bool isLastAdded = i == addedLines.Count - 1;
            if (isLastAdded && newMissingTrailingNewline)
            {
                sb.Append('\n').Append(NoNewlineMarker).Append('\n');
            }
            else
            {
                sb.Append(contentEol);
            }
        }

        return sb.ToString();
    }

    private static string NormalizeGitPatchPath(string relativePath)
    {
        var trimmed = relativePath.Trim().Replace('\\', '/');
        while (trimmed.StartsWith("./", StringComparison.Ordinal))
            trimmed = trimmed[2..];
        return trimmed.TrimStart('/');
    }

    private static SlicedLines SplitLineSlices(string text)
    {
        if (text.Length == 0)
            return new SlicedLines(text, Array.Empty<LineSlice>(), count: 0, endsWithNewline: true, hasCrLf: false);

        ReadOnlySpan<char> span = text.AsSpan();
        bool endsWithNewline = span[^1] == '\n';
        bool hasCrLf = false;

        int lineCount = span.Count('\n');
        if (!endsWithNewline)
            lineCount++;

        LineSlice[] buffer = ArrayPool<LineSlice>.Shared.Rent(lineCount);
        int lineIdx = 0;
        int start = 0;

        while (start < span.Length)
        {
            int rel = span.Slice(start).IndexOf('\n');
            if (rel < 0)
            {
                int tailLen = span.Length - start;
                if (tailLen > 0 && span[^1] == '\r')
                    tailLen--;
                buffer[lineIdx++] = new LineSlice(start, tailLen);
                break;
            }

            int nlPos = start + rel;
            int len = rel;
            if (len > 0 && span[nlPos - 1] == '\r')
            {
                hasCrLf = true;
                len--;
            }

            buffer[lineIdx++] = new LineSlice(start, len);
            start = nlPos + 1;
        }

        return new SlicedLines(text, buffer, lineIdx, endsWithNewline, hasCrLf);
    }

    private static bool LinesEqualForGit(in SlicedLines orig, int origIndex, in SlicedLines mod, int modIndex)
    {
        if (!orig.GetLineSpan(origIndex).SequenceEqual(mod.GetLineSpan(modIndex)))
            return false;

        bool origHasNl = origIndex < orig.Count - 1 || orig.EndsWithNewline;
        bool modHasNl = modIndex < mod.Count - 1 || mod.EndsWithNewline;
        return origHasNl == modHasNl;
    }

    private static List<GitDiffHunk> ComputeHunksViaLcs(
        in SlicedLines origSplit,
        in SlicedLines modSplit,
        int prefix,
        int m,
        int n,
        bool useCrLf)
    {
        int stride = n + 1;
        int dpSize = (m + 1) * stride;
        var dp = ArrayPool<int>.Shared.Rent(dpSize);
        try
        {
            dp.AsSpan(0, dpSize).Clear();

            for (int i = m - 1; i >= 0; i--)
            {
                int rowOff = i * stride;
                int nextRowOff = (i + 1) * stride;
                for (int j = n - 1; j >= 0; j--)
                {
                    if (LinesEqualForGit(origSplit, prefix + i, modSplit, prefix + j))
                    {
                        dp[rowOff + j] = dp[nextRowOff + j + 1] + 1;
                    }
                    else
                    {
                        int down = dp[nextRowOff + j];
                        int right = dp[rowOff + j + 1];
                        dp[rowOff + j] = down >= right ? down : right;
                    }
                }
            }

            List<GitDiffHunk> hunks = [with(capacity: 8)];
            int oi = 0;
            int mi = 0;
            bool inHunk = false;
            int hunkOrigStart = 0;
            int hunkModStart = 0;

            while (oi < m || mi < n)
            {
                if (oi < m && mi < n && LinesEqualForGit(origSplit, prefix + oi, modSplit, prefix + mi))
                {
                    if (inHunk)
                    {
                        hunks.Add(CreateHunk(
                            index: hunks.Count,
                            origZeroStart: prefix + hunkOrigStart,
                            origCount: oi - hunkOrigStart,
                            modZeroStart: prefix + hunkModStart,
                            modCount: mi - hunkModStart,
                            origSplit: origSplit,
                            modSplit: modSplit,
                            useCrLf: useCrLf));
                        inHunk = false;
                    }

                    oi++;
                    mi++;
                }
                else
                {
                    if (!inHunk)
                    {
                        inHunk = true;
                        hunkOrigStart = oi;
                        hunkModStart = mi;
                    }

                    if (oi < m && (mi >= n || dp[(oi + 1) * stride + mi] >= dp[oi * stride + mi + 1]))
                    {
                        oi++;
                    }
                    else
                    {
                        mi++;
                    }
                }
            }

            if (inHunk)
            {
                hunks.Add(CreateHunk(
                    index: hunks.Count,
                    origZeroStart: prefix + hunkOrigStart,
                    origCount: oi - hunkOrigStart,
                    modZeroStart: prefix + hunkModStart,
                    modCount: mi - hunkModStart,
                    origSplit: origSplit,
                    modSplit: modSplit,
                    useCrLf: useCrLf));
            }

            return hunks;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(dp);
        }
    }

    private static List<GitDiffHunk> ComputeHunksBoundedWindow(
        in SlicedLines origSplit,
        in SlicedLines modSplit,
        int prefix,
        int m,
        int n,
        bool useCrLf)
    {
        List<GitDiffHunk> hunks = [with(capacity: 8)];
        int oi = 0;
        int mi = 0;
        bool inHunk = false;
        int hunkOrigStart = 0;
        int hunkModStart = 0;

    scan:
        while (oi < m || mi < n)
        {
            if (oi < m && mi < n && LinesEqualForGit(origSplit, prefix + oi, modSplit, prefix + mi))
            {
                if (inHunk)
                {
                    hunks.Add(CreateHunk(
                        index: hunks.Count,
                        origZeroStart: prefix + hunkOrigStart,
                        origCount: oi - hunkOrigStart,
                        modZeroStart: prefix + hunkModStart,
                        modCount: mi - hunkModStart,
                        origSplit: origSplit,
                        modSplit: modSplit,
                        useCrLf: useCrLf));
                    inHunk = false;
                }

                oi++;
                mi++;
                continue;
            }

            if (!inHunk)
            {
                inHunk = true;
                hunkOrigStart = oi;
                hunkModStart = mi;
            }

            for (int step = 1; step <= BoundedLookAhead; step++)
            {
                if (oi + step < m && mi < n && LinesEqualForGit(origSplit, prefix + oi + step, modSplit, prefix + mi))
                {
                    oi += step;
                    continue scan;
                }

                if (mi + step < n && oi < m && LinesEqualForGit(origSplit, prefix + oi, modSplit, prefix + mi + step))
                {
                    mi += step;
                    continue scan;
                }
            }

            if (oi < m) oi++;
            if (mi < n) mi++;
        }

        if (inHunk)
        {
            hunks.Add(CreateHunk(
                index: hunks.Count,
                origZeroStart: prefix + hunkOrigStart,
                origCount: oi - hunkOrigStart,
                modZeroStart: prefix + hunkModStart,
                modCount: mi - hunkModStart,
                origSplit: origSplit,
                modSplit: modSplit,
                useCrLf: useCrLf));
        }

        return hunks;
    }

    private static GitDiffHunk CreateHunk(
        int index,
        int origZeroStart,
        int origCount,
        int modZeroStart,
        int modCount,
        in SlicedLines origSplit,
        in SlicedLines modSplit,
        bool useCrLf)
    {
        // Git unified diff -U0 header line-anchor conventions:
        // - When origCount == 0 (pure insertion), OriginalStartLine is the 1-based anchor line preceding insertion (0 at BOF).
        // - When modCount == 0 (pure deletion), ModifiedStartLine is the 1-based anchor line preceding deletion (0 at BOF).
        // - Otherwise, both are 1-based starting line numbers.
        int origStartLine = origCount == 0 ? origZeroStart : origZeroStart + 1;
        int modStartLine = modCount == 0 ? modZeroStart : modZeroStart + 1;

        string[] removed = origCount == 0 ? [] : new string[origCount];
        for (int i = 0; i < origCount; i++)
            removed[i] = origSplit.GetLineString(origZeroStart + i);

        string[] added = modCount == 0 ? [] : new string[modCount];
        for (int i = 0; i < modCount; i++)
            added[i] = modSplit.GetLineString(modZeroStart + i);

        bool origMissingNl = origCount > 0 &&
                             !origSplit.EndsWithNewline &&
                             origZeroStart + origCount == origSplit.Count;

        bool modMissingNl = modCount > 0 &&
                            !modSplit.EndsWithNewline &&
                            modZeroStart + modCount == modSplit.Count;

        return new GitDiffHunk(
            Index: index,
            OriginalStartLine: origStartLine,
            OriginalLineCount: origCount,
            ModifiedStartLine: modStartLine,
            ModifiedLineCount: modCount,
            RemovedLines: removed,
            AddedLines: added)
        {
            OriginalMissingTrailingNewline = origMissingNl,
            ModifiedMissingTrailingNewline = modMissingNl,
            UseCrLf = useCrLf,
        };
    }
}

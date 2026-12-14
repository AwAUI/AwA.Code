using System.Globalization;

namespace AwA.Code.Core.Git;

/// <summary>
/// Pure, reflection-free parser for <c>git blame --line-porcelain</c> and <c>git blame --porcelain</c>.
/// Preserves per-commit metadata across repeated commit hashes (even when subsequent entries omit headers)
/// and recognizes all-zero uncommitted hashes as <see cref="GitBlameLine.IsUncommitted"/>.
/// </summary>
public static class GitBlameParser
{
    public const string UncommittedLabel = "未提交的更改";

    private sealed class CommitHeaderState
    {
        public string Author = string.Empty;
        public string? AuthorEmail;
        public long AuthorTimeSeconds;
        public string? AuthorTimeZone;
        public string Summary = string.Empty;
    }

    public static IReadOnlyList<GitBlameLine> Parse(string porcelainOutput)
    {
        if (string.IsNullOrEmpty(porcelainOutput))
            return Array.Empty<GitBlameLine>();

        var results = new List<GitBlameLine>();
        var commitCache = new Dictionary<string, CommitHeaderState>(StringComparer.Ordinal);

        string? currentHash = null;
        int currentFinalLine = 0;
        CommitHeaderState? currentMeta = null;

        var span = porcelainOutput.AsSpan();
        int pos = 0;

        while (pos < span.Length)
        {
            int lineEnd = span[pos..].IndexOfAny('\r', '\n');
            ReadOnlySpan<char> line;
            if (lineEnd < 0)
            {
                line = span[pos..];
                pos = span.Length;
            }
            else
            {
                line = span.Slice(pos, lineEnd);
                pos += lineEnd;
                if (pos < span.Length && span[pos] == '\r')
                    pos++;
                if (pos < span.Length && span[pos] == '\n')
                    pos++;
            }

            // Content line starts with TAB and terminates the current blame record.
            if (line.Length > 0 && line[0] == '\t')
            {
                if (currentHash is not null && currentFinalLine > 0)
                {
                    var meta = currentMeta ?? (commitCache.TryGetValue(currentHash, out var cached) ? cached : null);
                    bool isUncommitted = IsAllZeroHash(currentHash);
                    string shortHash = currentHash[..Math.Min(7, currentHash.Length)];
                    DateTimeOffset authorTime = BuildAuthorTime(meta?.AuthorTimeSeconds ?? 0, meta?.AuthorTimeZone);

                    string author;
                    string? authorEmail;
                    string summary;

                    if (isUncommitted)
                    {
                        author = UncommittedLabel;
                        authorEmail = null;
                        summary = UncommittedLabel;
                    }
                    else
                    {
                        author = meta?.Author ?? string.Empty;
                        authorEmail = meta?.AuthorEmail;
                        summary = meta?.Summary ?? string.Empty;
                    }

                    results.Add(new GitBlameLine(
                        LineNumber: currentFinalLine,
                        CommitHash: currentHash,
                        ShortHash: shortHash,
                        Author: author,
                        AuthorEmail: authorEmail,
                        AuthorTime: authorTime,
                        Summary: summary,
                        IsUncommitted: isUncommitted));
                }

                currentHash = null;
                currentFinalLine = 0;
                currentMeta = null;
                continue;
            }

            // If we are not currently inside a blame entry, parse the `<hash> <origLine> <finalLine> [<count>]` header.
            if (currentHash is null)
            {
                if (TryParseEntryHeader(line, out var hash, out int finalLine))
                {
                    currentHash = hash;
                    currentFinalLine = finalLine;
                    if (!commitCache.TryGetValue(hash, out currentMeta))
                    {
                        currentMeta = new CommitHeaderState();
                        commitCache[hash] = currentMeta;
                    }
                }
                continue;
            }

            if (currentMeta is null)
                continue;

            if (line.StartsWith("author ", StringComparison.Ordinal))
            {
                currentMeta.Author = line[7..].ToString();
            }
            else if (line.StartsWith("author-mail ", StringComparison.Ordinal))
            {
                currentMeta.AuthorEmail = NormalizeEmail(line[12..]);
            }
            else if (line.StartsWith("author-time ", StringComparison.Ordinal))
            {
                if (long.TryParse(line[12..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var unixSec))
                    currentMeta.AuthorTimeSeconds = unixSec;
            }
            else if (line.StartsWith("author-tz ", StringComparison.Ordinal))
            {
                currentMeta.AuthorTimeZone = line[10..].Trim().ToString();
            }
            else if (line.StartsWith("summary ", StringComparison.Ordinal))
            {
                currentMeta.Summary = line[8..].ToString();
            }
        }

        return results;
    }

    internal static bool IsAllZeroHash(ReadOnlySpan<char> hash)
    {
        if (hash.Length < 40)
            return false;

        for (int i = 0; i < hash.Length; i++)
        {
            if (hash[i] != '0')
                return false;
        }

        return true;
    }

    private static bool TryParseEntryHeader(ReadOnlySpan<char> line, out string hash, out int finalLine)
    {
        hash = string.Empty;
        finalLine = 0;

        int firstSpace = line.IndexOf(' ');
        if (firstSpace < 40)
            return false;

        var hashSpan = line[..firstSpace];
        if (!IsHexString(hashSpan))
            return false;

        var rest = line[(firstSpace + 1)..];
        int secondSpace = rest.IndexOf(' ');
        if (secondSpace <= 0)
            return false;

        var origSpan = rest[..secondSpace];
        if (!int.TryParse(origSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            return false;

        var afterSecond = rest[(secondSpace + 1)..];
        int thirdSpace = afterSecond.IndexOf(' ');
        var finalSpan = thirdSpace >= 0 ? afterSecond[..thirdSpace] : afterSecond;
        if (!int.TryParse(finalSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out finalLine) || finalLine <= 0)
            return false;

        hash = hashSpan.ToString();
        return true;
    }

    private static bool IsHexString(ReadOnlySpan<char> span)
    {
        for (int i = 0; i < span.Length; i++)
        {
            char c = span[i];
            bool isHex = (c is >= '0' and <= '9') ||
                         (c is >= 'a' and <= 'f') ||
                         (c is >= 'A' and <= 'F');
            if (!isHex)
                return false;
        }
        return span.Length > 0;
    }

    private static string? NormalizeEmail(ReadOnlySpan<char> raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '<' && trimmed[^1] == '>')
            trimmed = trimmed[1..^1].Trim();

        return trimmed.Length == 0 ? null : trimmed.ToString();
    }

    private static DateTimeOffset BuildAuthorTime(long unixSeconds, string? tz)
    {
        DateTimeOffset utc;
        try
        {
            utc = DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return DateTimeOffset.UnixEpoch;
        }

        if (TryParseTimeZoneOffset(tz, out var offset))
            return utc.ToOffset(offset);

        return utc;
    }

    private static bool TryParseTimeZoneOffset(string? tz, out TimeSpan offset)
    {
        offset = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(tz))
            return false;

        var span = tz.AsSpan().Trim();
        if (span.Length != 5)
            return false;

        int sign = span[0] switch
        {
            '+' => 1,
            '-' => -1,
            _ => 0,
        };
        if (sign == 0)
            return false;

        if (!int.TryParse(span.Slice(1, 2), NumberStyles.None, CultureInfo.InvariantCulture, out int hours) ||
            !int.TryParse(span.Slice(3, 2), NumberStyles.None, CultureInfo.InvariantCulture, out int minutes))
        {
            return false;
        }

        if (hours > 14 || minutes >= 60)
            return false;

        var magnitude = new TimeSpan(hours, minutes, 0);
        if (magnitude > TimeSpan.FromHours(14))
            return false;

        offset = sign < 0 ? -magnitude : magnitude;
        return true;
    }
}

using System.Buffers;
using System.Globalization;

namespace AwA.Code.Core.Git;

/// <summary>
/// Pure, reflection-free parser for <c>git blame --line-porcelain</c> and <c>git blame --porcelain</c>.
/// Preserves per-commit metadata across repeated commit hashes (even when subsequent entries omit headers)
/// and recognizes all-zero uncommitted hashes as <see cref="GitBlameLine.IsUncommitted"/>.
/// </summary>
public static class GitBlameParser
{
    // Stable parser value for Author/Summary of all-zero (uncommitted) blame lines; the desktop UI renders
    // uncommitted lines from GitBlameLine.IsUncommitted with localized text, never from this label.
    public const string UncommittedLabel = "Uncommitted Changes";

    private static readonly SearchValues<char> HexChars = SearchValues.Create("0123456789abcdefABCDEF");

    private sealed class CommitHeaderState(string commitHash, string shortHash, bool isUncommitted)
    {
        public readonly string CommitHash = commitHash;
        public readonly string ShortHash = shortHash;
        public readonly bool IsUncommitted = isUncommitted;
        public string Author = string.Empty;
        public string? AuthorEmail;
        public long AuthorTimeSeconds;
        public string? AuthorTimeZone;
        public DateTimeOffset CachedAuthorTime = DateTimeOffset.UnixEpoch;
        public bool AuthorTimeDirty;
        public string Summary = string.Empty;

        public DateTimeOffset GetAuthorTime()
        {
            if (AuthorTimeDirty)
            {
                CachedAuthorTime = BuildAuthorTime(AuthorTimeSeconds, AuthorTimeZone);
                AuthorTimeDirty = false;
            }
            return CachedAuthorTime;
        }
    }

    public static IReadOnlyList<GitBlameLine> Parse(string porcelainOutput)
    {
        if (string.IsNullOrEmpty(porcelainOutput))
            return Array.Empty<GitBlameLine>();

        int estimatedLines = Math.Clamp(porcelainOutput.Length / 220, 8, 4096);
        List<GitBlameLine> results = [with(capacity: estimatedLines)];
        var commitCache = new Dictionary<string, CommitHeaderState>(16, StringComparer.Ordinal);
        var commitCacheLookup = commitCache.GetAlternateLookup<ReadOnlySpan<char>>();

        int currentFinalLine = 0;
        CommitHeaderState? currentMeta = null;

        foreach (var line in porcelainOutput.AsSpan().EnumerateLines())
        {
            // Content line starts with TAB and terminates the current blame record.
            if (!line.IsEmpty && line[0] == '\t')
            {
                if (currentMeta is not null && currentFinalLine > 0)
                {
                    bool isUncommitted = currentMeta.IsUncommitted;
                    DateTimeOffset authorTime = currentMeta.GetAuthorTime();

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
                        author = currentMeta.Author;
                        authorEmail = currentMeta.AuthorEmail;
                        summary = currentMeta.Summary;
                    }

                    results.Add(new GitBlameLine(
                        LineNumber: currentFinalLine,
                        CommitHash: currentMeta.CommitHash,
                        ShortHash: currentMeta.ShortHash,
                        Author: author,
                        AuthorEmail: authorEmail,
                        AuthorTime: authorTime,
                        Summary: summary,
                        IsUncommitted: isUncommitted));
                }

                currentFinalLine = 0;
                currentMeta = null;
                continue;
            }

            // If we are not currently inside a blame entry, parse the `<hash> <origLine> <finalLine> [<count>]` header.
            if (currentMeta is null)
            {
                if (TryParseEntryHeader(line, out var hashSpan, out int finalLine))
                {
                    currentFinalLine = finalLine;
                    if (!commitCacheLookup.TryGetValue(hashSpan, out currentMeta))
                    {
                        string hash = hashSpan.ToString();
                        string shortHash = hash[..Math.Min(7, hash.Length)];
                        currentMeta = new CommitHeaderState(hash, shortHash, IsAllZeroHash(hashSpan));
                        commitCache[hash] = currentMeta;
                    }
                }
                continue;
            }

            if (line.Length < 8)
                continue;

            char firstChar = line[0];
            if (firstChar == 'a')
            {
                if (line.StartsWith("author ", StringComparison.Ordinal))
                {
                    if (!currentMeta.IsUncommitted)
                    {
                        var val = line[7..];
                        if (!currentMeta.Author.AsSpan().SequenceEqual(val))
                            currentMeta.Author = val.ToString();
                    }
                }
                else if (line.StartsWith("author-mail ", StringComparison.Ordinal))
                {
                    if (!currentMeta.IsUncommitted)
                    {
                        var normalized = TrimEmailSpan(line[12..]);
                        if (normalized.IsEmpty)
                        {
                            currentMeta.AuthorEmail = null;
                        }
                        else if (currentMeta.AuthorEmail is null || !currentMeta.AuthorEmail.AsSpan().SequenceEqual(normalized))
                        {
                            currentMeta.AuthorEmail = normalized.ToString();
                        }
                    }
                }
                else if (line.StartsWith("author-time ", StringComparison.Ordinal))
                {
                    if (long.TryParse(line[12..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var unixSec) &&
                        unixSec != currentMeta.AuthorTimeSeconds)
                    {
                        currentMeta.AuthorTimeSeconds = unixSec;
                        currentMeta.AuthorTimeDirty = true;
                    }
                }
                else if (line.StartsWith("author-tz ", StringComparison.Ordinal))
                {
                    var tzSpan = line[10..].Trim();
                    if (currentMeta.AuthorTimeZone is null || !currentMeta.AuthorTimeZone.AsSpan().SequenceEqual(tzSpan))
                    {
                        currentMeta.AuthorTimeZone = tzSpan.ToString();
                        currentMeta.AuthorTimeDirty = true;
                    }
                }
            }
            else if (firstChar == 's' && line.StartsWith("summary ", StringComparison.Ordinal))
            {
                if (!currentMeta.IsUncommitted)
                {
                    var val = line[8..];
                    if (!currentMeta.Summary.AsSpan().SequenceEqual(val))
                        currentMeta.Summary = val.ToString();
                }
            }
        }

        return results;
    }

    internal static bool IsAllZeroHash(ReadOnlySpan<char> hash) =>
        hash.Length >= 40 && hash.IndexOfAnyExcept('0') < 0;

    private static bool TryParseEntryHeader(ReadOnlySpan<char> line, out ReadOnlySpan<char> hashSpan, out int finalLine)
    {
        hashSpan = default;
        finalLine = 0;

        int firstSpace = line.IndexOf(' ');
        if (firstSpace < 40)
            return false;

        var candidateHash = line[..firstSpace];
        if (!IsHexString(candidateHash))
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

        hashSpan = candidateHash;
        return true;
    }

    private static bool IsHexString(ReadOnlySpan<char> span) =>
        !span.IsEmpty && span.IndexOfAnyExcept(HexChars) < 0;

    private static ReadOnlySpan<char> TrimEmailSpan(ReadOnlySpan<char> raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '<' && trimmed[^1] == '>')
            trimmed = trimmed[1..^1].Trim();
        return trimmed;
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

using System.Globalization;

namespace AwA.Code.Core.Extensions;

public readonly record struct SemVer(
    int Major,
    int Minor,
    int Patch,
    string? PreRelease = null,
    string? BuildMetadata = null) : IComparable<SemVer>
{
    public static bool TryParse(string? value, out SemVer version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var span = value.AsSpan().Trim();
        if (span.IsEmpty)
            return false;

        string? build = null;
        int plusIndex = span.IndexOf('+');
        if (plusIndex >= 0)
        {
            var buildSpan = span[(plusIndex + 1)..];
            if (!IsValidDotSeparatedIdentifiers(buildSpan, allowLeadingZeroNumeric: true))
                return false;
            build = buildSpan.ToString();
            span = span[..plusIndex];
        }

        string? preRelease = null;
        int dashIndex = span.IndexOf('-');
        if (dashIndex >= 0)
        {
            var preSpan = span[(dashIndex + 1)..];
            if (!IsValidDotSeparatedIdentifiers(preSpan, allowLeadingZeroNumeric: false))
                return false;
            preRelease = preSpan.ToString();
            span = span[..dashIndex];
        }

        int firstDot = span.IndexOf('.');
        if (firstDot <= 0)
            return false;

        var rest = span[(firstDot + 1)..];
        int secondDot = rest.IndexOf('.');
        if (secondDot <= 0)
            return false;

        var majorSpan = span[..firstDot];
        var minorSpan = rest[..secondDot];
        var patchSpan = rest[(secondDot + 1)..];

        if (!TryParseCoreComponent(majorSpan, out int major) ||
            !TryParseCoreComponent(minorSpan, out int minor) ||
            !TryParseCoreComponent(patchSpan, out int patch))
        {
            return false;
        }

        version = new SemVer(major, minor, patch, preRelease, build);
        return true;
    }

    public int CompareTo(SemVer other)
    {
        int cmp = Major.CompareTo(other.Major);
        if (cmp != 0) return cmp;
        cmp = Minor.CompareTo(other.Minor);
        if (cmp != 0) return cmp;
        cmp = Patch.CompareTo(other.Patch);
        if (cmp != 0) return cmp;

        bool leftHasPre = !string.IsNullOrEmpty(PreRelease);
        bool rightHasPre = !string.IsNullOrEmpty(other.PreRelease);
        if (!leftHasPre && !rightHasPre) return 0;
        if (!leftHasPre) return 1;
        if (!rightHasPre) return -1;

        var leftParts = PreRelease!.Split('.');
        var rightParts = other.PreRelease!.Split('.');
        int count = Math.Min(leftParts.Length, rightParts.Length);
        for (int i = 0; i < count; i++)
        {
            bool leftNum = long.TryParse(leftParts[i], NumberStyles.None, CultureInfo.InvariantCulture, out long l);
            bool rightNum = long.TryParse(rightParts[i], NumberStyles.None, CultureInfo.InvariantCulture, out long r);
            if (leftNum && rightNum)
            {
                cmp = l.CompareTo(r);
                if (cmp != 0) return cmp;
            }
            else if (leftNum != rightNum)
            {
                return leftNum ? -1 : 1;
            }
            else
            {
                cmp = string.CompareOrdinal(leftParts[i], rightParts[i]);
                if (cmp != 0) return cmp;
            }
        }

        return leftParts.Length.CompareTo(rightParts.Length);
    }

    public override string ToString()
    {
        var core = $"{Major}.{Minor}.{Patch}";
        if (!string.IsNullOrEmpty(PreRelease))
            core += $"-{PreRelease}";
        if (!string.IsNullOrEmpty(BuildMetadata))
            core += $"+{BuildMetadata}";
        return core;
    }

    private static bool TryParseCoreComponent(ReadOnlySpan<char> span, out int number)
    {
        number = 0;
        if (span.IsEmpty || (span.Length > 1 && span[0] == '0'))
            return false;

        foreach (char c in span)
        {
            if (c is < '0' or > '9')
                return false;
        }

        return int.TryParse(span, NumberStyles.None, CultureInfo.InvariantCulture, out number);
    }

    private static bool IsValidDotSeparatedIdentifiers(ReadOnlySpan<char> span, bool allowLeadingZeroNumeric)
    {
        if (span.IsEmpty)
            return false;

        int start = 0;
        while (start <= span.Length)
        {
            int nextDot = span[start..].IndexOf('.');
            var part = nextDot < 0 ? span[start..] : span.Slice(start, nextDot);
            if (part.IsEmpty)
                return false;

            bool allDigits = true;
            foreach (char c in part)
            {
                if (!((c is >= '0' and <= '9') || (c is >= 'a' and <= 'z') || (c is >= 'A' and <= 'Z') || c == '-'))
                    return false;
                if (c is < '0' or > '9')
                    allDigits = false;
            }

            if (!allowLeadingZeroNumeric && allDigits && part.Length > 1 && part[0] == '0')
                return false;

            if (nextDot < 0)
                break;
            start += nextDot + 1;
        }

        return true;
    }
}

public sealed class VsCodeEngineRange
{
    private readonly IReadOnlyList<IReadOnlyList<Comparator>> orClauses;

    private VsCodeEngineRange(string raw, IReadOnlyList<IReadOnlyList<Comparator>> orClauses)
    {
        Raw = raw;
        this.orClauses = orClauses;
    }

    public string Raw { get; }

    public static bool TryParse(string? range, out VsCodeEngineRange? parsed)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(range))
            return false;

        var trimmed = range.Trim();
        var rawOrParts = trimmed.Split("||", StringSplitOptions.None);
        var clauses = new List<IReadOnlyList<Comparator>>(rawOrParts.Length);

        foreach (var rawClause in rawOrParts)
        {
            var clauseText = rawClause.Trim();
            if (clauseText.Length == 0)
                return false;

            if (!TryParseAndClause(clauseText, out var comparators))
                return false;

            clauses.Add(comparators);
        }

        parsed = new VsCodeEngineRange(trimmed, clauses);
        return true;
    }

    public bool IsSatisfiedBy(SemVer version)
    {
        foreach (var clause in orClauses)
        {
            bool allMatch = true;
            foreach (var comparator in clause)
            {
                if (!comparator.Matches(version))
                {
                    allMatch = false;
                    break;
                }
            }

            if (allMatch)
                return true;
        }

        return false;
    }

    private static bool TryParseAndClause(string clauseText, out IReadOnlyList<Comparator> comparators)
    {
        comparators = [];
        var list = new List<Comparator>();

        // Handle hyphen range: "<low> - <high>"
        int hyphenIdx = clauseText.IndexOf(" - ", StringComparison.Ordinal);
        if (hyphenIdx >= 0)
        {
            var left = clauseText[..hyphenIdx].Trim();
            var right = clauseText[(hyphenIdx + 3)..].Trim();
            if (right.Contains(" - ", StringComparison.Ordinal))
                return false;

            if (!TryParsePartialVersion(left, out var low) || !TryParsePartialVersion(right, out var high))
                return false;

            if (low.IsWildcardAll)
                list.Add(Comparator.Any);
            else
                list.Add(new Comparator(ComparisonOp.GreaterOrEqual, new SemVer(low.Major!.Value, low.Minor ?? 0, low.Patch ?? 0, low.PreRelease)));

            if (!high.IsWildcardAll)
            {
                if (high.Patch.HasValue)
                    list.Add(new Comparator(ComparisonOp.LessOrEqual, new SemVer(high.Major!.Value, high.Minor!.Value, high.Patch.Value, high.PreRelease)));
                else if (high.Minor.HasValue)
                    list.Add(new Comparator(ComparisonOp.Less, new SemVer(high.Major!.Value, high.Minor.Value + 1, 0)));
                else
                    list.Add(new Comparator(ComparisonOp.Less, new SemVer(high.Major!.Value + 1, 0, 0)));
            }

            comparators = list;
            return true;
        }

        var tokens = clauseText.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
            return false;

        int index = 0;
        while (index < tokens.Length)
        {
            var token = tokens[index++];
            // Support separated operators like ">= 1.150.0"
            if (token is ">=" or "<=" or ">" or "<" or "=" or "^" or "~")
            {
                if (index >= tokens.Length)
                    return false;
                token += tokens[index++];
            }

            if (!TryExpandToken(token, list))
                return false;
        }

        comparators = list;
        return list.Count > 0;
    }

    private static bool TryExpandToken(string token, List<Comparator> target)
    {
        if (token is "*" or "x" or "X")
        {
            target.Add(Comparator.Any);
            return true;
        }

        if (token.StartsWith("^", StringComparison.Ordinal))
        {
            if (!TryParsePartialVersion(token[1..], out var p) || p.IsWildcardAll)
                return false;

            int major = p.Major!.Value;
            int minor = p.Minor ?? 0;
            int patch = p.Patch ?? 0;
            target.Add(new Comparator(ComparisonOp.GreaterOrEqual, new SemVer(major, minor, patch, p.PreRelease)));

            SemVer upper = major > 0
                ? new SemVer(major + 1, 0, 0)
                : p.Minor.HasValue
                    ? (minor > 0
                        ? new SemVer(0, minor + 1, 0)
                        : p.Patch.HasValue
                            ? new SemVer(0, 0, patch + 1)
                            : new SemVer(0, 1, 0))
                    : new SemVer(1, 0, 0);

            target.Add(new Comparator(ComparisonOp.Less, upper));
            return true;
        }

        if (token.StartsWith("~", StringComparison.Ordinal))
        {
            if (!TryParsePartialVersion(token[1..], out var p) || p.IsWildcardAll)
                return false;

            int major = p.Major!.Value;
            int minor = p.Minor ?? 0;
            int patch = p.Patch ?? 0;
            target.Add(new Comparator(ComparisonOp.GreaterOrEqual, new SemVer(major, minor, patch, p.PreRelease)));

            SemVer upper = p.Minor.HasValue
                ? new SemVer(major, minor + 1, 0)
                : new SemVer(major + 1, 0, 0);

            target.Add(new Comparator(ComparisonOp.Less, upper));
            return true;
        }

        if (token.StartsWith(">=", StringComparison.Ordinal))
        {
            if (!TryParsePartialVersion(token[2..], out var p))
                return false;
            if (p.IsWildcardAll)
            {
                target.Add(Comparator.Any);
                return true;
            }
            target.Add(new Comparator(ComparisonOp.GreaterOrEqual, new SemVer(p.Major!.Value, p.Minor ?? 0, p.Patch ?? 0, p.PreRelease)));
            return true;
        }

        if (token.StartsWith("<=", StringComparison.Ordinal))
        {
            if (!TryParsePartialVersion(token[2..], out var p))
                return false;
            if (p.IsWildcardAll)
            {
                target.Add(Comparator.Any);
                return true;
            }
            if (p.Patch.HasValue)
                target.Add(new Comparator(ComparisonOp.LessOrEqual, new SemVer(p.Major!.Value, p.Minor!.Value, p.Patch.Value, p.PreRelease)));
            else if (p.Minor.HasValue)
                target.Add(new Comparator(ComparisonOp.Less, new SemVer(p.Major!.Value, p.Minor.Value + 1, 0)));
            else
                target.Add(new Comparator(ComparisonOp.Less, new SemVer(p.Major!.Value + 1, 0, 0)));
            return true;
        }

        if (token.StartsWith(">", StringComparison.Ordinal))
        {
            if (!TryParsePartialVersion(token[1..], out var p) || p.IsWildcardAll)
                return false;
            if (p.Patch.HasValue)
                target.Add(new Comparator(ComparisonOp.Greater, new SemVer(p.Major!.Value, p.Minor!.Value, p.Patch.Value, p.PreRelease)));
            else if (p.Minor.HasValue)
                target.Add(new Comparator(ComparisonOp.GreaterOrEqual, new SemVer(p.Major!.Value, p.Minor.Value + 1, 0)));
            else
                target.Add(new Comparator(ComparisonOp.GreaterOrEqual, new SemVer(p.Major!.Value + 1, 0, 0)));
            return true;
        }

        if (token.StartsWith("<", StringComparison.Ordinal))
        {
            if (!TryParsePartialVersion(token[1..], out var p) || p.IsWildcardAll)
                return false;
            target.Add(new Comparator(ComparisonOp.Less, new SemVer(p.Major!.Value, p.Minor ?? 0, p.Patch ?? 0, p.PreRelease)));
            return true;
        }

        if (token.StartsWith("=", StringComparison.Ordinal))
            token = token[1..];

        if (!TryParsePartialVersion(token, out var exact))
            return false;

        if (exact.IsWildcardAll)
        {
            target.Add(Comparator.Any);
            return true;
        }

        if (exact.Patch.HasValue)
        {
            target.Add(new Comparator(ComparisonOp.Equal, new SemVer(exact.Major!.Value, exact.Minor!.Value, exact.Patch.Value, exact.PreRelease)));
            return true;
        }

        if (exact.Minor.HasValue)
        {
            target.Add(new Comparator(ComparisonOp.GreaterOrEqual, new SemVer(exact.Major!.Value, exact.Minor.Value, 0)));
            target.Add(new Comparator(ComparisonOp.Less, new SemVer(exact.Major.Value, exact.Minor.Value + 1, 0)));
            return true;
        }

        target.Add(new Comparator(ComparisonOp.GreaterOrEqual, new SemVer(exact.Major!.Value, 0, 0)));
        target.Add(new Comparator(ComparisonOp.Less, new SemVer(exact.Major.Value + 1, 0, 0)));
        return true;
    }

    private static bool TryParsePartialVersion(string raw, out PartialVersion partial)
    {
        partial = default;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var text = raw.Trim();
        if (text.StartsWith('v') || text.StartsWith('V'))
            text = text[1..];
        if (text.Length == 0)
            return false;

        // Strip build metadata if present
        int plusIdx = text.IndexOf('+');
        if (plusIdx >= 0)
            text = text[..plusIdx];

        string? preRelease = null;
        int dashIdx = text.IndexOf('-');
        if (dashIdx >= 0)
        {
            preRelease = text[(dashIdx + 1)..];
            if (preRelease.Length == 0)
                return false;
            text = text[..dashIdx];
        }

        var segments = text.Split('.');
        if (segments.Length is < 1 or > 3)
            return false;

        if (IsWildcard(segments[0]))
        {
            if (segments.Length > 1 && segments.Skip(1).Any(static s => !IsWildcard(s)))
                return false;
            partial = new PartialVersion(null, null, null, null);
            return true;
        }

        if (!TryParsePart(segments[0], out int major))
            return false;

        int? minor = null;
        int? patch = null;

        if (segments.Length >= 2)
        {
            if (IsWildcard(segments[1]))
            {
                if (segments.Length == 3 && !IsWildcard(segments[2]))
                    return false;
            }
            else if (TryParsePart(segments[1], out int m))
            {
                minor = m;
            }
            else
            {
                return false;
            }
        }

        if (segments.Length == 3 && !IsWildcard(segments[2]))
        {
            if (!minor.HasValue)
                return false;
            if (!TryParsePart(segments[2], out int p))
                return false;
            patch = p;
        }

        partial = new PartialVersion(major, minor, patch, patch.HasValue ? preRelease : null);
        return true;
    }

    private static bool IsWildcard(string s) => s is "*" or "x" or "X";

    private static bool TryParsePart(string s, out int value)
    {
        value = 0;
        if (s.Length == 0 || (s.Length > 1 && s[0] == '0'))
            return false;
        foreach (char c in s)
        {
            if (c is < '0' or > '9')
                return false;
        }
        return int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private readonly record struct PartialVersion(int? Major, int? Minor, int? Patch, string? PreRelease)
    {
        public bool IsWildcardAll => !Major.HasValue;
    }

    private enum ComparisonOp
    {
        Any,
        Equal,
        Greater,
        GreaterOrEqual,
        Less,
        LessOrEqual,
    }

    private readonly record struct Comparator(ComparisonOp Op, SemVer Target)
    {
        public static Comparator Any => new(ComparisonOp.Any, default);

        public bool Matches(SemVer candidate) => Op switch
        {
            ComparisonOp.Any => true,
            ComparisonOp.Equal => candidate.CompareTo(Target) == 0,
            ComparisonOp.Greater => candidate.CompareTo(Target) > 0,
            ComparisonOp.GreaterOrEqual => candidate.CompareTo(Target) >= 0,
            ComparisonOp.Less => candidate.CompareTo(Target) < 0,
            ComparisonOp.LessOrEqual => candidate.CompareTo(Target) <= 0,
            _ => false,
        };
    }
}

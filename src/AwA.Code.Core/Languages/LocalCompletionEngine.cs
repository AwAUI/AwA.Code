namespace AwA.Code.Core.Languages;

public enum LocalCompletionCandidateKind
{
    Keyword = 0,
    DocumentWord = 1,
}

public sealed record LocalCompletionCandidate(
    string Label,
    string InsertText,
    LocalCompletionCandidateKind Kind,
    string SortText,
    string FilterText);

public sealed record LocalCompletionRequest(
    string LanguageId,
    string WordPrefix,
    int CursorLineNumber,
    int CursorWordStartColumn,
    int CursorColumn,
    bool IsTriggerCharacter,
    string? TriggerCharacter,
    int LineCount,
    Func<int, string> GetLine);

/// <summary>
/// Pure offline completion engine combining language keywords and document words.
/// Always uses low-priority <c>SortText</c> prefixes (<c>\uFFFF1_</c> / <c>\uFFFF2_</c>) so real LSP items sort ahead
/// and never have their type info obscured.
/// </summary>
public static class LocalCompletionEngine
{
    public const int DefaultMaxResults = 200;

    public static IReadOnlyList<LocalCompletionCandidate> Compute(
        LocalCompletionRequest request,
        int maxResults = DefaultMaxResults)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Do not emit generic keywords or document words on member-access trigger characters (e.g. '.', '->', '::')
        // so LSP member completion remains clean and uncluttered.
        if (request.IsTriggerCharacter)
        {
            return [];
        }

        var normalizedLang = LanguageRegistry.NormalizeLanguageId(request.LanguageId);
        var prefix = request.WordPrefix ?? string.Empty;

        // Pure numeric prefixes (e.g., "123") should not trigger identifier suggestions.
        if (prefix.Length > 0 && IsAllDigits(prefix))
        {
            return [];
        }

        var results = new List<LocalCompletionCandidate>(Math.Min(maxResults, 128));
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // 1. Document words around cursor (collected first with a bounded share so large keyword tables
        // never starve nearby document identifiers on empty-prefix Ctrl+Space).
        bool allowHyphen = LanguageRegistry.AllowsHyphenInIdentifiers(normalizedLang);
        var words = DocumentWordScanner.CollectWords(
            request.LineCount,
            request.GetLine,
            request.CursorLineNumber,
            request.CursorWordStartColumn,
            request.CursorColumn,
            allowHyphen);

        int maxWordBudget = Math.Max(1, maxResults / 2);
        int wordsAdded = 0;
        for (int i = 0; i < words.Count && wordsAdded < maxWordBudget && results.Count < maxResults; i++)
        {
            var entry = words[i];
            if (!MatchesPrefixOrSubsequence(prefix, entry.Word)) continue;
            if (!seen.Add(entry.Word)) continue;

            wordsAdded++;
            results.Add(new LocalCompletionCandidate(
                Label: entry.Word,
                InsertText: entry.Word,
                Kind: LocalCompletionCandidateKind.DocumentWord,
                SortText: $"\uFFFF2_{entry.MinLineDistance:D5}_{entry.Word}",
                FilterText: entry.Word));
        }

        // 2. Language keywords
        var keywords = LanguageKeywords.GetKeywords(normalizedLang);
        for (int i = 0; i < keywords.Count && results.Count < maxResults; i++)
        {
            var kw = keywords[i];
            if (!MatchesPrefixOrSubsequence(prefix, kw)) continue;
            if (!seen.Add(kw)) continue;

            results.Add(new LocalCompletionCandidate(
                Label: kw,
                InsertText: kw,
                Kind: LocalCompletionCandidateKind.Keyword,
                SortText: $"\uFFFF1_{kw}",
                FilterText: kw));
        }

        // 3. Fill any remaining capacity with additional document words when keywords used less than half.
        for (int i = 0; i < words.Count && results.Count < maxResults; i++)
        {
            var entry = words[i];
            if (!MatchesPrefixOrSubsequence(prefix, entry.Word)) continue;
            if (!seen.Add(entry.Word)) continue;

            results.Add(new LocalCompletionCandidate(
                Label: entry.Word,
                InsertText: entry.Word,
                Kind: LocalCompletionCandidateKind.DocumentWord,
                SortText: $"\uFFFF2_{entry.MinLineDistance:D5}_{entry.Word}",
                FilterText: entry.Word));
        }

        return results;
    }

    private static bool IsAllDigits(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (!char.IsAsciiDigit(text[i])) return false;
        }
        return true;
    }

    private static bool MatchesPrefixOrSubsequence(string query, string candidate)
    {
        if (query.Length == 0) return true;
        if (candidate.Length < query.Length) return false;
        if (candidate.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;

        // Require the first query character to align with index 0 or a word/camelCase boundary
        // so unrelated lowercase words (e.g. "stackalloc" for "Calc") are not falsely suggested.
        int startIdx = -1;
        char first = char.ToLowerInvariant(query[0]);
        for (int ci = 0; ci < candidate.Length; ci++)
        {
            bool isBoundary = ci == 0
                || candidate[ci - 1] is '_' or '-'
                || (char.IsUpper(candidate[ci]) && !char.IsUpper(candidate[ci - 1]));
            if (isBoundary && char.ToLowerInvariant(candidate[ci]) == first)
            {
                startIdx = ci;
                break;
            }
        }

        if (startIdx < 0) return false;

        int qi = 1;
        for (int ci = startIdx + 1; ci < candidate.Length && qi < query.Length; ci++)
        {
            if (char.ToLowerInvariant(candidate[ci]) == char.ToLowerInvariant(query[qi]))
            {
                qi++;
            }
        }
        return qi == query.Length;
    }
}

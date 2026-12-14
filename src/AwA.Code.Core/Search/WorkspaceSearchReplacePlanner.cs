using System.Text;
using System.Text.RegularExpressions;
using AwA.Code.Core.Editing;

namespace AwA.Code.Core.Search;

/// <summary>
/// Builds validated cross-file replace plans backed by unified <see cref="WorkspaceEditRequest"/>
/// transactions (targeting <see cref="WorkspaceEditTransactionCoordinator"/>).
/// Enforces the truncation safety redline: truncated search results are never silently treated as a full replace.
/// </summary>
public static class WorkspaceSearchReplacePlanner
{
    public const string DefaultSource = "search.replaceAll";

    /// <summary>
    /// Converts a <see cref="WorkspaceSearchResult"/> into a cross-file replace plan and
    /// <see cref="WorkspaceEditRequest"/> (with <see cref="WorkspaceEditRequest.AllowUnopenedTargets"/> enabled).
    /// </summary>
    /// <param name="searchResult">Completed workspace search result.</param>
    /// <param name="replacePattern">Replacement string (literal or regex substitution template).</param>
    /// <param name="useRegex">When true, expands <c>$1</c>/<c>$2</c>/<c>$&amp;</c>/<c>$0</c>/<c>${name}</c>/<c>$+</c>/<c>$$</c> substitutions.</param>
    /// <param name="windowId">Owning window identifier required by <see cref="WorkspaceEditRequest"/>.</param>
    /// <param name="excludedMatchIds">Optional set of <see cref="WorkspaceSearchMatch.MatchId"/> values dismissed by the user.</param>
    /// <param name="allowPartialReplaceWhenTruncated">
    /// Safety confirmation flag. Must remain <see langword="false"/> unless the user explicitly confirmed
    /// replacing only the truncated subset of matches.
    /// </param>
    /// <param name="undoGroupId">Optional undo group identifier shared across target documents.</param>
    /// <param name="source">Optional edit origin identifier (defaults to <c>search.replaceAll</c>).</param>
    public static WorkspaceSearchReplacePlan BuildReplacePlan(
        WorkspaceSearchResult searchResult,
        string replacePattern,
        bool useRegex,
        string windowId,
        IReadOnlySet<string>? excludedMatchIds = null,
        bool allowPartialReplaceWhenTruncated = false,
        string? undoGroupId = null,
        string? source = DefaultSource)
    {
        ArgumentNullException.ThrowIfNull(searchResult);
        ArgumentNullException.ThrowIfNull(replacePattern);
        ArgumentException.ThrowIfNullOrEmpty(windowId);

        if (searchResult.HasError)
        {
            return new WorkspaceSearchReplacePlan(
                CanExecute: false,
                BlockReason: WorkspaceSearchReplaceBlockReason.SearchHasError,
                WarningMessage: $"Search query contains an error and cannot be replaced: {searchResult.InvalidPatternError}",
                IsPartialReplaceOfTruncatedResults: false,
                EditRequest: null,
                Files: [],
                TotalReplacementCount: 0,
                ExcludedMatchCount: 0,
                QueryId: searchResult.QueryId,
                WorkspaceEpoch: searchResult.WorkspaceEpoch);
        }

        string effectiveUndoGroupId = string.IsNullOrEmpty(undoGroupId)
            ? $"search.replace:{searchResult.WorkspaceEpoch}:{searchResult.QueryId}"
            : undoGroupId;

        var fallbackRegex = useRegex && searchResult.Query is { UseRegex: true } q && !string.IsNullOrEmpty(q.Pattern)
            ? TryCompileFallbackRegex(q)
            : null;

        // Sort files stably by canonical URI key to align with WorkspaceEditTransactionCoordinator lock acquisition order.
        var sortedFiles = searchResult.Files
            .OrderBy(static f => WorkspaceEditTransactionCoordinator.CanonicalUriKey(f.ResourceUri), StringComparer.Ordinal)
            .ToArray();

        var fileSummaries = new List<WorkspaceSearchReplaceFileSummary>(sortedFiles.Length);
        var operations = new List<WorkspaceEditOperation>(searchResult.TotalMatchCount);
        int totalReplacements = 0;
        int totalExcluded = 0;

        foreach (var file in sortedFiles)
        {
            var canonicalUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(file.ResourceUri);
            var fileEdits = new List<WorkspaceTextEdit>(file.Matches.Count);
            int fileExcluded = 0;
            OneBasedPosition? lastEnd = null;

            foreach (var match in file.Matches)
            {
                if (excludedMatchIds is not null && excludedMatchIds.Contains(match.MatchId))
                {
                    fileExcluded++;
                    totalExcluded++;
                    continue;
                }

                var range = match.Range;
                if (!range.IsOrdered || range.StartLineNumber < 1 || range.StartColumn < 1 || range.EndLineNumber < 1 || range.EndColumn < 1)
                {
                    return Blocked(
                        searchResult,
                        WorkspaceSearchReplaceBlockReason.InvalidReplacementText,
                        $"Match '{match.MatchId}' in '{file.RelativePath}' has an invalid 1-based range ({range.StartLineNumber}:{range.StartColumn}-{range.EndLineNumber}:{range.EndColumn}).",
                        totalExcluded);
                }

                if (lastEnd.HasValue && range.Start < lastEnd.Value)
                {
                    return Blocked(
                        searchResult,
                        WorkspaceSearchReplaceBlockReason.OverlappingMatches,
                        $"Match '{match.MatchId}' in '{file.RelativePath}' overlaps a previous match range.",
                        totalExcluded);
                }

                lastEnd = range.End;

                string replacementText = useRegex
                    ? ExpandRegexReplacement(replacePattern, match, fallbackRegex)
                    : replacePattern;

                if (replacementText.Contains('\0'))
                {
                    return Blocked(
                        searchResult,
                        WorkspaceSearchReplaceBlockReason.InvalidReplacementText,
                        $"Replacement text for '{file.RelativePath}' contains an invalid NUL character.",
                        totalExcluded);
                }

                if (TextCoordinateConverter.HasUnpairedSurrogate(replacementText))
                {
                    return Blocked(
                        searchResult,
                        WorkspaceSearchReplaceBlockReason.InvalidReplacementText,
                        $"Replacement text for '{file.RelativePath}' contains an unpaired UTF-16 surrogate code unit.",
                        totalExcluded);
                }

                if (TextCoordinateConverter.HasInvalidOrMixedEndOfLine(replacementText))
                {
                    return Blocked(
                        searchResult,
                        WorkspaceSearchReplaceBlockReason.InvalidReplacementText,
                        $"Replacement text for '{file.RelativePath}' contains lone CR or mixed line endings.",
                        totalExcluded);
                }

                var textEdit = new WorkspaceTextEdit(range, replacementText);
                fileEdits.Add(textEdit);
                operations.Add(WorkspaceEditOperation.Text(new WorkspaceTextEditEntry(
                    Resource: canonicalUri,
                    Edit: textEdit,
                    ExpectedDocumentVersion: file.DocumentVersion,
                    UndoGroupId: effectiveUndoGroupId,
                    ExpectedSessionId: file.SessionId)));
                totalReplacements++;
            }

            if (fileEdits.Count > 0)
            {
                fileSummaries.Add(new WorkspaceSearchReplaceFileSummary(
                    FilePath: file.FilePath,
                    RelativePath: file.RelativePath,
                    ResourceUri: canonicalUri,
                    ReplacementCount: fileEdits.Count,
                    ExcludedCount: fileExcluded,
                    IsCurrentlyOpen: file.IsFromOpenDocument,
                    IsDirty: file.IsDirty,
                    ExpectedDocumentVersion: file.DocumentVersion,
                    Edits: fileEdits.AsReadOnly()));
            }
        }

        // Safety redline (design/07 line 32): never silently treat truncated search results as a full replace.
        if (searchResult.IsTruncated && !allowPartialReplaceWhenTruncated)
        {
            return new WorkspaceSearchReplacePlan(
                CanExecute: false,
                BlockReason: WorkspaceSearchReplaceBlockReason.SearchResultTruncated,
                WarningMessage: $"Search results were truncated at {searchResult.TotalMatchCount} match(es) across {searchResult.MatchedFileCount} file(s). Refine the search query or explicitly confirm partial replacement before applying.",
                IsPartialReplaceOfTruncatedResults: false,
                EditRequest: null,
                Files: fileSummaries.AsReadOnly(),
                TotalReplacementCount: totalReplacements,
                ExcludedMatchCount: totalExcluded,
                QueryId: searchResult.QueryId,
                WorkspaceEpoch: searchResult.WorkspaceEpoch);
        }

        if (totalReplacements == 0)
        {
            return new WorkspaceSearchReplacePlan(
                CanExecute: false,
                BlockReason: WorkspaceSearchReplaceBlockReason.NoMatchesToReplace,
                WarningMessage: "No matches are selected for replacement.",
                IsPartialReplaceOfTruncatedResults: searchResult.IsTruncated,
                EditRequest: null,
                Files: [],
                TotalReplacementCount: 0,
                ExcludedMatchCount: totalExcluded,
                QueryId: searchResult.QueryId,
                WorkspaceEpoch: searchResult.WorkspaceEpoch);
        }

        var editRequest = new WorkspaceEditRequest
        {
            WindowId = windowId,
            Operations = operations.AsReadOnly(),
            UndoStopBefore = true,
            UndoStopAfter = true,
            Source = string.IsNullOrWhiteSpace(source) ? DefaultSource : source,
            UndoGroupId = effectiveUndoGroupId,
            RequireExpectedVersion = false,
            AllowUnopenedTargets = true,
        };

        string? partialWarning = searchResult.IsTruncated
            ? $"Confirmed partial replacement of truncated search results ({totalReplacements} replacement(s) across {fileSummaries.Count} file(s)). Additional matches in the workspace were not included."
            : null;

        return new WorkspaceSearchReplacePlan(
            CanExecute: true,
            BlockReason: WorkspaceSearchReplaceBlockReason.None,
            WarningMessage: partialWarning,
            IsPartialReplaceOfTruncatedResults: searchResult.IsTruncated,
            EditRequest: editRequest,
            Files: fileSummaries.AsReadOnly(),
            TotalReplacementCount: totalReplacements,
            ExcludedMatchCount: totalExcluded,
            QueryId: searchResult.QueryId,
            WorkspaceEpoch: searchResult.WorkspaceEpoch);
    }

    /// <summary>
    /// Expands a replacement string for a single search match. When <paramref name="useRegex"/> is false,
    /// returns <paramref name="replacePattern"/> literally without interpreting <c>$</c> sequences.
    /// </summary>
    public static string ExpandReplacement(string replacePattern, WorkspaceSearchMatch match, bool useRegex)
    {
        ArgumentNullException.ThrowIfNull(replacePattern);
        ArgumentNullException.ThrowIfNull(match);
        return useRegex ? ExpandRegexReplacement(replacePattern, match, fallbackRegex: null) : replacePattern;
    }

    internal static string ExpandRegexReplacement(
        string replacePattern,
        WorkspaceSearchMatch match,
        Regex? fallbackRegex = null)
    {
        if (replacePattern.Length == 0 || !replacePattern.Contains('$'))
            return replacePattern;

        IReadOnlyList<string?>? groups = match.CapturedGroups;
        IReadOnlyDictionary<string, string?>? namedGroups = match.NamedCapturedGroups;

        // If a caller constructed WorkspaceSearchMatch manually without CapturedGroups, try re-matching MatchedText.
        if (groups is null && fallbackRegex is not null)
        {
            try
            {
                var reMatch = fallbackRegex.Match(match.MatchedText);
                if (reMatch.Success && reMatch.Index == 0 && reMatch.Length == match.MatchedText.Length)
                    return reMatch.Result(replacePattern);
            }
            catch (RegexMatchTimeoutException)
            {
                // Fall through to substitution with match text only.
            }
        }

        int groupCount = groups?.Count ?? 1;
        var sb = new StringBuilder(replacePattern.Length + 16);

        for (int i = 0; i < replacePattern.Length; i++)
        {
            char c = replacePattern[i];
            if (c != '$' || i + 1 >= replacePattern.Length)
            {
                sb.Append(c);
                continue;
            }

            char next = replacePattern[i + 1];
            if (next == '$')
            {
                sb.Append('$');
                i++;
                continue;
            }

            if (next == '&')
            {
                sb.Append(GetGroupValue(groups, match.MatchedText, 0));
                i++;
                continue;
            }

            if (next == '+')
            {
                if (groupCount > 1 && groups is not null)
                {
                    for (int g = groupCount - 1; g >= 1; g--)
                    {
                        if (groups[g] is { } captured)
                        {
                            sb.Append(captured);
                            break;
                        }
                    }
                }
                else
                {
                    sb.Append("$+");
                }
                i++;
                continue;
            }

            if (next == '{')
            {
                int close = replacePattern.IndexOf('}', i + 2);
                if (close > i + 2)
                {
                    var token = replacePattern.Substring(i + 2, close - i - 2);
                    if (TryResolveBracedToken(token, groups, namedGroups, match.MatchedText, groupCount, out var resolved))
                    {
                        sb.Append(resolved);
                        i = close;
                        continue;
                    }
                }

                sb.Append('$');
                continue;
            }

            if (next is >= '0' and <= '9')
            {
                int maxGroupIndex = groupCount - 1;

                // Match up to 2 digits if that forms a valid capture group index, else fall back to 1 digit.
                if (i + 2 < replacePattern.Length && replacePattern[i + 2] is >= '0' and <= '9')
                {
                    int twoDigit = (next - '0') * 10 + (replacePattern[i + 2] - '0');
                    if (twoDigit <= maxGroupIndex)
                    {
                        sb.Append(GetGroupValue(groups, match.MatchedText, twoDigit));
                        i += 2;
                        continue;
                    }
                }

                int oneDigit = next - '0';
                if (oneDigit <= maxGroupIndex)
                {
                    sb.Append(GetGroupValue(groups, match.MatchedText, oneDigit));
                    i++;
                    continue;
                }

                // Non-existent group reference remains literal (matches .NET Regex.Result semantics).
                sb.Append('$');
                continue;
            }

            sb.Append('$');
        }

        return sb.ToString();
    }

    private static bool TryResolveBracedToken(
        string token,
        IReadOnlyList<string?>? groups,
        IReadOnlyDictionary<string, string?>? namedGroups,
        string matchedText,
        int groupCount,
        out string value)
    {
        if (int.TryParse(token, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int num) &&
            num >= 0 && num < groupCount)
        {
            value = GetGroupValue(groups, matchedText, num);
            return true;
        }

        if (namedGroups is not null && namedGroups.TryGetValue(token, out var named))
        {
            value = named ?? string.Empty;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static string GetGroupValue(IReadOnlyList<string?>? groups, string matchedText, int index)
    {
        if (index == 0)
            return groups is { Count: > 0 } ? (groups[0] ?? matchedText) : matchedText;
        if (groups is null || index < 0 || index >= groups.Count)
            return string.Empty;
        return groups[index] ?? string.Empty;
    }

    private static Regex? TryCompileFallbackRegex(WorkspaceSearchQuery query)
    {
        try
        {
            var options = RegexOptions.Multiline | RegexOptions.CultureInvariant;
            if (!query.MatchCase)
                options |= RegexOptions.IgnoreCase;
            return new Regex(query.Pattern, options, TimeSpan.FromSeconds(2));
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static WorkspaceSearchReplacePlan Blocked(
        WorkspaceSearchResult searchResult,
        WorkspaceSearchReplaceBlockReason reason,
        string message,
        int excludedCount) =>
        new(
            CanExecute: false,
            BlockReason: reason,
            WarningMessage: message,
            IsPartialReplaceOfTruncatedResults: false,
            EditRequest: null,
            Files: [],
            TotalReplacementCount: 0,
            ExcludedMatchCount: excludedCount,
            QueryId: searchResult.QueryId,
            WorkspaceEpoch: searchResult.WorkspaceEpoch);
}

using AwA.Code.Core.Search;

namespace AwA.Code.Core.Extensions;

/// <summary>
/// Evaluates <c>workspaceContains:&lt;pattern&gt;</c> activation events against a workspace folder.
/// Literal paths are probed directly; glob patterns walk the folder (default search excludes apply)
/// within a file budget and a time limit, stopping at the first match.
/// </summary>
public static class WorkspaceContainsScanner
{
    public const string ActivationPrefix = "workspaceContains:";
    public const int DefaultMaxFiles = 20_000;
    public static readonly TimeSpan DefaultTimeLimit = TimeSpan.FromSeconds(3);

    /// <summary>The <c>workspaceContains</c> patterns of an activation event list.</summary>
    public static IReadOnlyList<string> GetPatterns(IEnumerable<string> activationEvents)
    {
        List<string>? patterns = null;
        foreach (var activationEvent in activationEvents)
        {
            if (activationEvent.StartsWith(ActivationPrefix, StringComparison.Ordinal) &&
                activationEvent.Length > ActivationPrefix.Length)
            {
                (patterns ??= []).Add(activationEvent[ActivationPrefix.Length..].Trim());
            }
        }
        return patterns ?? (IReadOnlyList<string>)[];
    }

    /// <summary>Returns the first pattern that matches something inside <paramref name="workspaceFolder"/>, or null.</summary>
    public static string? FindFirstMatch(
        string workspaceFolder,
        IReadOnlyList<string> patterns,
        int maxFiles = DefaultMaxFiles,
        TimeSpan? timeLimit = null,
        CancellationToken cancellation = default)
    {
        if (patterns.Count == 0 || !Directory.Exists(workspaceFolder))
            return null;

        List<(string Pattern, SearchGlobFilter Filter)>? globs = null;
        foreach (var pattern in patterns)
        {
            if (pattern.Length == 0)
                continue;
            if (!IsGlob(pattern))
            {
                var relative = pattern.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
                var candidate = Path.GetFullPath(Path.Combine(workspaceFolder, relative));
                if (IsInside(workspaceFolder, candidate) && (File.Exists(candidate) || Directory.Exists(candidate)))
                    return pattern;
                continue;
            }
            (globs ??= []).Add((pattern, SearchGlobFilter.Create(pattern, excludeGlob: null)));
        }

        if (globs is null)
            return null;

        var deadline = DateTime.UtcNow + (timeLimit ?? DefaultTimeLimit);
        int visited = 0;
        var pending = new Stack<string>();
        pending.Push(workspaceFolder);
        var enumeration = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            RecurseSubdirectories = false,
        };

        while (pending.Count > 0)
        {
            cancellation.ThrowIfCancellationRequested();
            var dir = pending.Pop();
            List<FileSystemInfo> entries;
            try
            {
                entries = [.. new DirectoryInfo(dir).EnumerateFileSystemInfos("*", enumeration)];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var entry in entries)
            {
                var relative = Path.GetRelativePath(workspaceFolder, entry.FullName).Replace('\\', '/');
                if (entry is DirectoryInfo)
                {
                    if (!globs[0].Filter.ShouldSkipDirectory(relative))
                        pending.Push(entry.FullName);
                    continue;
                }

                foreach (var (pattern, filter) in globs)
                {
                    if (filter.MatchesFile(relative))
                        return pattern;
                }

                if (++visited >= maxFiles || DateTime.UtcNow > deadline)
                    return null;
            }
        }
        return null;
    }

    private static bool IsGlob(string pattern) => pattern.AsSpan().IndexOfAny("*?[{") >= 0;

    private static bool IsInside(string root, string candidate)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return candidate.StartsWith(fullRoot, comparison) ||
               string.Equals(candidate + Path.DirectorySeparatorChar, fullRoot, comparison);
    }
}

using System.Buffers;
using System.Collections.Frozen;
using System.IO.Enumeration;
using System.Runtime.InteropServices;

namespace AwA.Code.Core;

public sealed record Entry(string Path, bool IsDirectory)
{
    public string Name => System.IO.Path.GetFileName(Path);
}

public static class WorkspaceFiles
{
    private const int MaxFindResults = 200;

    private static readonly EnumerationOptions DirectoryEnumerationOptions = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
        AttributesToSkip = FileAttributes.System,
        ReturnSpecialDirectories = false,
    };

    private static readonly FrozenSet<string> PrunedFindDirectories = CreatePrunedFindDirectories();
    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> PrunedFindDirectoriesLookup =
        PrunedFindDirectories.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly SearchValues<char> PathSeparators = SearchValues.Create(['/', '\\']);
    private static readonly SearchValues<char> FileNameSeparators = OperatingSystem.IsWindows()
        ? SearchValues.Create(['/', '\\', ':'])
        : SearchValues.Create(['/']);
    private static readonly SearchValues<char> InvalidPathCharacters = CreateInvalidPathCharacters();

    private static readonly FileSystemEnumerable<Entry>.FindTransform ChildrenTransform =
        static (ref FileSystemEntry item) => new Entry(item.ToFullPath(), item.IsDirectory);

    private static readonly FileSystemEnumerable<Entry>.FindPredicate ExcludeReparsePointsPredicate =
        static (ref FileSystemEntry item) => (item.Attributes & FileAttributes.ReparsePoint) == 0;

    private static readonly FileSystemEnumerable<FindScanItem>.FindTransform FindItemTransform =
        static (ref FileSystemEntry item) => new FindScanItem(item.ToFullPath(), item.IsDirectory);

    private static readonly FileSystemEnumerable<FindScanItem>.FindPredicate FindAllIncludePredicate =
        static (ref FileSystemEntry item) =>
        {
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                return false;

            if (item.IsDirectory)
                return !PrunedFindDirectoriesLookup.Contains(item.FileName);

            return true;
        };

    private static FrozenSet<string> CreatePrunedFindDirectories()
    {
        HashSet<string> directories =
        [
            with(StringComparer.OrdinalIgnoreCase),
            ".git",
            "node_modules",
            "bin",
            "obj",
            "TestResults",
            "__pycache__",
            ".vs",
            ".venv",
        ];
        return directories.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    }

    private static SearchValues<char> CreateInvalidPathCharacters()
    {
        var invalidChars = Path.GetInvalidPathChars();
        if (invalidChars.AsSpan().Contains('\0'))
            return SearchValues.Create(invalidChars);

        List<char> chars = [with(capacity: invalidChars.Length + 1), .. invalidChars, '\0'];
        return SearchValues.Create(CollectionsMarshal.AsSpan(chars));
    }

    internal static bool IsPrunedDirectoryName(ReadOnlySpan<char> directoryName) =>
        !directoryName.IsEmpty && PrunedFindDirectoriesLookup.Contains(directoryName);

    internal static bool HasInvalidPathChars(ReadOnlySpan<char> path) =>
        path.ContainsAny(InvalidPathCharacters);

    internal static bool ContainsPrunedDirectorySegment(ReadOnlySpan<char> path)
    {
        var remaining = path;
        while (!remaining.IsEmpty)
        {
            int sepIndex = remaining.IndexOfAny(PathSeparators);
            ReadOnlySpan<char> segment;
            if (sepIndex < 0)
            {
                segment = remaining;
                remaining = ReadOnlySpan<char>.Empty;
            }
            else
            {
                segment = remaining[..sepIndex];
                remaining = remaining[(sepIndex + 1)..];
            }

            if (!segment.IsEmpty && PrunedFindDirectoriesLookup.Contains(segment))
                return true;
        }

        return false;
    }

    internal static bool TryFormatRelativePath(
        ReadOnlySpan<char> rootPath,
        ReadOnlySpan<char> fullPath,
        Span<char> destination,
        out int charsWritten)
    {
        charsWritten = 0;
        // LastIndexOfAnyExcept avoids the per-call allocation the TrimEnd(['/', '\\']) collection-expression overload incurs.
        var trimmedRoot = rootPath[..(rootPath.LastIndexOfAnyExcept('/', '\\') + 1)];
        if (trimmedRoot.IsEmpty)
            return false;

        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!fullPath.StartsWith(trimmedRoot, comparison))
            return false;

        var relative = fullPath[trimmedRoot.Length..];
        if (!relative.IsEmpty)
        {
            if (relative[0] is not ('/' or '\\'))
                return false;

            while (!relative.IsEmpty && relative[0] is '/' or '\\')
                relative = relative[1..];
        }

        if (relative.Length > destination.Length)
            return false;

        if (relative.Contains('\\'))
        {
            for (int i = 0; i < relative.Length; i++)
            {
                char c = relative[i];
                destination[i] = c == '\\' ? '/' : c;
            }
        }
        else
        {
            relative.CopyTo(destination);
        }

        charsWritten = relative.Length;
        return true;
    }

    internal static ReadOnlySpan<char> GetFileNameSpan(ReadOnlySpan<char> path)
    {
        int lastSep = path.LastIndexOfAny(FileNameSeparators);
        return lastSep >= 0 ? path[(lastSep + 1)..] : path;
    }

    public static Entry[] Children(string folder)
    {
        List<Entry> entries = [with(capacity: 32)];
        var enumerable = new FileSystemEnumerable<Entry>(
            folder,
            ChildrenTransform,
            DirectoryEnumerationOptions)
        {
            ShouldIncludePredicate = ExcludeReparsePointsPredicate,
        };

        foreach (var entry in enumerable)
            entries.Add(entry);

        CollectionsMarshal.AsSpan(entries).Sort(EntryComparer.Instance);
        return [.. entries];
    }

    public static Entry[] Find(string root, string query, CancellationToken token)
    {
        List<Entry> matches = [with(capacity: Math.Min(MaxFindResults, 64))];
        var pending = new Queue<string>(32);
        List<string> folderFiles = [with(capacity: 32)];
        List<string> folderDirs = [with(capacity: 16)];
        string effectiveQuery = query ?? string.Empty;

        FileSystemEnumerable<FindScanItem>.FindPredicate includePredicate = effectiveQuery.Length == 0
            ? FindAllIncludePredicate
            : (ref FileSystemEntry item) =>
            {
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                    return false;

                if (item.IsDirectory)
                    return !PrunedFindDirectoriesLookup.Contains(item.FileName);

                return item.FileName.Contains(effectiveQuery, StringComparison.OrdinalIgnoreCase);
            };

        pending.Enqueue(root);
        folderWalk: while (pending.TryDequeue(out var folder))
        {
            token.ThrowIfCancellationRequested();
            folderFiles.Clear();
            folderDirs.Clear();

            try
            {
                var enumerable = new FileSystemEnumerable<FindScanItem>(
                    folder,
                    FindItemTransform,
                    DirectoryEnumerationOptions)
                {
                    ShouldIncludePredicate = includePredicate,
                };

                foreach (var item in enumerable)
                {
                    token.ThrowIfCancellationRequested();
                    if (item.IsDirectory)
                        folderDirs.Add(item.FullPath);
                    else
                        folderFiles.Add(item.FullPath);
                }
            }
            catch (UnauthorizedAccessException) when (folder != root)
            {
                continue;
            }
            catch (IOException) when (folder != root)
            {
                continue;
            }

            if (folderFiles.Count > 1)
                CollectionsMarshal.AsSpan(folderFiles).Sort(FullPathFileNameComparer.Instance);

            for (int i = 0; i < folderFiles.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                matches.Add(new Entry(folderFiles[i], IsDirectory: false));
                if (matches.Count == MaxFindResults)
                    break folderWalk;
            }

            if (folderDirs.Count > 1)
                CollectionsMarshal.AsSpan(folderDirs).Sort(FullPathFileNameComparer.Instance);

            for (int i = 0; i < folderDirs.Count; i++)
                pending.Enqueue(folderDirs[i]);
        }

        return [.. matches];
    }

    private sealed class EntryComparer : IComparer<Entry>
    {
        public static readonly EntryComparer Instance = new();

        public int Compare(Entry? x, Entry? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;
            if (x.IsDirectory != y.IsDirectory)
                return x.IsDirectory ? -1 : 1;

            return GetFileNameSpan(x.Path.AsSpan()).CompareTo(
                GetFileNameSpan(y.Path.AsSpan()),
                StringComparison.OrdinalIgnoreCase);
        }
    }

    private sealed class FullPathFileNameComparer : IComparer<string>
    {
        public static readonly FullPathFileNameComparer Instance = new();

        public int Compare(string? x, string? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;

            return GetFileNameSpan(x.AsSpan()).CompareTo(
                GetFileNameSpan(y.AsSpan()),
                StringComparison.OrdinalIgnoreCase);
        }
    }

    private readonly record struct FindScanItem(string FullPath, bool IsDirectory);
}

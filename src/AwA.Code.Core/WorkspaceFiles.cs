using System.IO.Enumeration;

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

    private static readonly HashSet<string> PrunedFindDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        "node_modules",
        "bin",
        "obj",
        "TestResults",
        "__pycache__",
        ".vs",
        ".venv",
    };

    public static Entry[] Children(string folder)
    {
        var entries = new List<Entry>(32);
        var enumerable = new FileSystemEnumerable<Entry>(
            folder,
            static (ref FileSystemEntry item) => new Entry(item.ToFullPath(), item.IsDirectory),
            DirectoryEnumerationOptions)
        {
            ShouldIncludePredicate = static (ref FileSystemEntry item) =>
                (item.Attributes & FileAttributes.ReparsePoint) == 0,
        };

        foreach (var entry in enumerable)
            entries.Add(entry);

        entries.Sort(CompareEntries);
        return [.. entries];
    }

    public static Entry[] Find(string root, string query, CancellationToken token)
    {
        var matches = new List<Entry>(Math.Min(MaxFindResults, 64));
        var pending = new Queue<string>();
        var folderFiles = new List<(string Name, string FullPath)>(32);
        var folderDirs = new List<(string Name, string FullPath)>(16);
        string effectiveQuery = query ?? string.Empty;

        pending.Enqueue(root);
        while (pending.TryDequeue(out var folder))
        {
            token.ThrowIfCancellationRequested();
            folderFiles.Clear();
            folderDirs.Clear();

            try
            {
                var enumerable = new FileSystemEnumerable<FindScanItem>(
                    folder,
                    static (ref FileSystemEntry item) => new FindScanItem(
                        item.FileName.ToString(),
                        item.ToFullPath(),
                        item.IsDirectory),
                    DirectoryEnumerationOptions)
                {
                    ShouldIncludePredicate = (ref FileSystemEntry item) =>
                    {
                        if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                            return false;

                        if (item.IsDirectory)
                            return !PrunedFindDirectories.GetAlternateLookup<ReadOnlySpan<char>>().Contains(item.FileName);

                        return item.FileName.Contains(effectiveQuery, StringComparison.OrdinalIgnoreCase);
                    },
                };

                foreach (var item in enumerable)
                {
                    token.ThrowIfCancellationRequested();
                    if (item.IsDirectory)
                        folderDirs.Add((item.Name, item.FullPath));
                    else
                        folderFiles.Add((item.Name, item.FullPath));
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

            folderFiles.Sort(CompareNamedPaths);
            for (int i = 0; i < folderFiles.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                matches.Add(new Entry(folderFiles[i].FullPath, IsDirectory: false));
                if (matches.Count == MaxFindResults)
                    return [.. matches];
            }

            folderDirs.Sort(CompareNamedPaths);
            for (int i = 0; i < folderDirs.Count; i++)
                pending.Enqueue(folderDirs[i].FullPath);
        }

        return [.. matches];
    }

    private static int CompareEntries(Entry a, Entry b)
    {
        if (a.IsDirectory != b.IsDirectory)
            return a.IsDirectory ? -1 : 1;
        return StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
    }

    private static int CompareNamedPaths((string Name, string FullPath) a, (string Name, string FullPath) b) =>
        StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);

    private readonly record struct FindScanItem(string Name, string FullPath, bool IsDirectory);
}

using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AwA.Code.Core.Editing;
using AwA.Code.Core.LanguageServices;

namespace AwA.Code.Desktop.LanguageServices;

/// <summary>
/// Discovered Roslyn workspace load target (<c>solution/open</c> for <c>.slnx</c>/<c>.sln</c>,
/// or <c>project/open</c> for standalone <c>.csproj</c> files).
/// </summary>
internal sealed record RoslynWorkspaceTarget(
    string? SolutionPath,
    IReadOnlyList<string> ProjectPaths)
{
    public static RoslynWorkspaceTarget Empty { get; } = new(null, []);

    public bool HasSolution => !string.IsNullOrWhiteSpace(SolutionPath);
    public bool HasProjects => ProjectPaths.Count > 0;
}

/// <summary>
/// Thread-safe, frame-atomic LSP output stream wrapper that allows injecting JSON-RPC notifications
/// (such as Roslyn's <c>solution/open</c> and <c>project/open</c>) without interleaving frames written
/// by <c>AwA.Arc.Editor.Lsp.LanguageClient</c>. Zero reflection and 100% Native AOT safe.
/// </summary>
internal sealed class LspNotificationInjectingStream(Stream inner) : Stream
{
    private static ReadOnlySpan<byte> InitializedMethodPattern => "\"method\":\"initialized\""u8;

    private readonly Stream inner = inner ?? throw new ArgumentNullException(nameof(inner));
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private readonly TaskCompletionSource initializedSent = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int disposed;

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => Volatile.Read(ref disposed) == 0 && inner.CanWrite;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Flush()
    {
        if (Volatile.Read(ref disposed) != 0)
            return;

        writeGate.Wait();
        try
        {
            if (Volatile.Read(ref disposed) == 0)
                inner.Flush();
        }
        finally
        {
            writeGate.Release();
        }
    }

    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref disposed) != 0)
            return;

        await writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref disposed) == 0)
                await inner.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            writeGate.Release();
        }
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        Write(buffer.AsSpan(offset, count));
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        bool sawInitialized = ContainsInitializedMethod(buffer);

        writeGate.Wait();
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            inner.Write(buffer);
        }
        finally
        {
            writeGate.Release();
        }

        if (sawInitialized)
            initializedSent.TrySetResult();
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(new ReadOnlyMemory<byte>(buffer, offset, count), cancellationToken).AsTask();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        bool sawInitialized = ContainsInitializedMethod(buffer.Span);

        await writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            writeGate.Release();
        }

        if (sawInitialized)
            initializedSent.TrySetResult();
    }

    /// <summary>
    /// Waits until the LSP <c>initialized</c> notification written by <c>LanguageClient</c> has been
    /// flushed to the underlying transport stream (bounded by <paramref name="timeout"/>).
    /// </summary>
    public async Task<bool> WaitForInitializedSentAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (initializedSent.Task.IsCompletedSuccessfully)
            return true;

        try
        {
            await initializedSent.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>
    /// Frames and writes a JSON-RPC 2.0 notification atomically onto the wrapped LSP output stream.
    /// </summary>
    public async Task SendNotificationAsync(
        string method,
        Action<Utf8JsonWriter> writeParams,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ArgumentNullException.ThrowIfNull(writeParams);

        if (Volatile.Read(ref disposed) != 0)
            return;

        var frame = BuildNotificationFrame(method, writeParams);

        await writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref disposed) != 0)
                return;
            await inner.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
            await inner.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            writeGate.Release();
        }
    }

    internal static byte[] BuildNotificationFrame(string method, Action<Utf8JsonWriter> writeParams)
    {
        var bodyBuffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(bodyBuffer))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WriteString("method", method);
            writer.WritePropertyName("params");
            writeParams(writer);
            writer.WriteEndObject();
        }

        var bodySpan = bodyBuffer.WrittenSpan;
        var header = string.Create(CultureInfo.InvariantCulture, $"Content-Length: {bodySpan.Length}\r\n\r\n");
        int headerByteCount = Encoding.ASCII.GetByteCount(header);
        var frame = new byte[headerByteCount + bodySpan.Length];
        Encoding.ASCII.GetBytes(header, frame.AsSpan(0, headerByteCount));
        bodySpan.CopyTo(frame.AsSpan(headerByteCount));
        return frame;
    }

    private static bool ContainsInitializedMethod(ReadOnlySpan<byte> frame) =>
        frame.IndexOf(InitializedMethodPattern) >= 0;

    protected override void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        initializedSent.TrySetCanceled();
        if (disposing)
        {
            // Leave the underlying transport stream open; LanguageServerTransportConnection owns its lifecycle.
            writeGate.Dispose();
        }
        base.Dispose(disposing);
    }
}

/// <summary>
/// Discovers Roslyn <c>.slnx</c>/<c>.sln</c> solutions and standalone <c>.csproj</c> files and sends
/// Roslyn's <c>solution/open</c> and <c>project/open</c> notifications without reflection.
/// </summary>
internal static class RoslynWorkspaceLoader
{
    private const int MaxDiscoveredProjects = 64;
    private const int MaxProjectSearchDepth = 6;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    private static readonly FrozenSet<string> IgnoredDirectoryNames = new[]
    {
        ".git", ".vs", ".vscode", ".idea", ".venv", "venv",
        "bin", "obj", "node_modules", "dist", "build", "out",
        "artifacts", "__pycache__", ".next", "TestResults",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> IgnoredDirectoryNamesLookup =
        IgnoredDirectoryNames.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly EnumerationOptions SafeDirEnumOptions = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    /// <summary>
    /// Walks upward from <paramref name="documentPath"/> within <paramref name="workspaceRoot"/> looking
    /// exclusively for an enclosing <c>.slnx</c> or <c>.sln</c> directory so multi-project solutions share
    /// a single Roslyn language server rooted at the solution folder instead of splitting per <c>.csproj</c>.
    /// </summary>
    public static bool TryResolveNearestSolutionRoot(
        string workspaceRoot,
        string documentPath,
        out string solutionRoot)
    {
        solutionRoot = string.Empty;
        if (string.IsNullOrWhiteSpace(workspaceRoot) || string.IsNullOrWhiteSpace(documentPath))
            return false;

        string normalizedWorkspaceRoot;
        string normalizedDocPath;
        try
        {
            normalizedWorkspaceRoot = LanguageServerConfigParser.NormalizePathWithRealTarget(workspaceRoot);
            normalizedDocPath = LanguageServerConfigParser.NormalizePathWithRealTarget(documentPath);
        }
        catch
        {
            return false;
        }

        if (!LanguageServerConfigParser.IsPathEqualOrUnderDirectory(normalizedDocPath, normalizedWorkspaceRoot))
            return false;

        string? startDir = Directory.Exists(normalizedDocPath)
            ? normalizedDocPath
            : Path.GetDirectoryName(normalizedDocPath);
        if (string.IsNullOrWhiteSpace(startDir))
            return false;

        var current = LanguageServerConfigParser.NormalizePathWithRealTarget(startDir);
        while (!string.IsNullOrEmpty(current) &&
               LanguageServerConfigParser.IsPathEqualOrUnderDirectory(current, normalizedWorkspaceRoot))
        {
            if (Directory.Exists(current) && DirectoryContainsSolutionFile(current))
            {
                solutionRoot = current;
                return true;
            }

            if (string.Equals(current, normalizedWorkspaceRoot, PathComparison))
                break;

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent))
                break;

            var normalizedParent = LanguageServerConfigParser.NormalizePathWithRealTarget(parent);
            if (string.Equals(normalizedParent, current, PathComparison))
                break;

            current = normalizedParent;
        }

        return false;
    }

    /// <summary>
    /// Discovers the best <c>.slnx</c>/<c>.sln</c> solution or standalone <c>.csproj</c> project list
    /// under <paramref name="rootPath"/> to send to Roslyn LSP via <c>solution/open</c> or <c>project/open</c>.
    /// </summary>
    public static RoslynWorkspaceTarget DiscoverWorkspaceTargets(
        string rootPath,
        IReadOnlyList<string>? openDocumentPaths = null)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
            return RoslynWorkspaceTarget.Empty;

        string normalizedRoot;
        try
        {
            normalizedRoot = LanguageServerConfigParser.NormalizePathWithRealTarget(rootPath);
        }
        catch
        {
            normalizedRoot = Path.GetFullPath(rootPath);
        }

        // 1. Prefer a solution file directly inside rootPath.
        var directSolutions = CollectSolutionFilesInDirectory(normalizedRoot);
        if (directSolutions.Count > 0)
            return new RoslynWorkspaceTarget(SelectPreferredSolution(directSolutions, normalizedRoot), []);

        // 2. Discover standalone .csproj files, prioritizing any project enclosing open documents.
        var projects = DiscoverProjectFiles(normalizedRoot, openDocumentPaths);
        if (projects.Count > 0)
            return new RoslynWorkspaceTarget(null, projects);

        // 3. If no direct solution and no projects were found in immediate tree, check 1-level subdirs for a solution.
        List<string>? childSolutions = null;
        try
        {
            foreach (var subDir in Directory.EnumerateDirectories(normalizedRoot, "*", SafeDirEnumOptions))
            {
                var name = Path.GetFileName(subDir.AsSpan());
                if (name.IsEmpty || IgnoredDirectoryNamesLookup.Contains(name))
                    continue;

                var found = CollectSolutionFilesInDirectory(subDir);
                if (found.Count > 0)
                {
                    childSolutions ??= [];
                    childSolutions.AddRange(found);
                }
            }
        }
        catch
        {
        }

        if (childSolutions is { Count: > 0 })
            return new RoslynWorkspaceTarget(SelectPreferredSolution(childSolutions, normalizedRoot), []);

        return RoslynWorkspaceTarget.Empty;
    }

    /// <summary>
    /// Finds the nearest enclosing <c>.csproj</c> file for <paramref name="documentPath"/> within
    /// <paramref name="rootPath"/> (used for incremental <c>project/open</c> when no solution exists).
    /// </summary>
    public static string? FindNearestProjectForDocument(string rootPath, string documentPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || string.IsNullOrWhiteSpace(documentPath))
            return null;

        string normalizedRoot;
        string normalizedDoc;
        try
        {
            normalizedRoot = LanguageServerConfigParser.NormalizePathWithRealTarget(rootPath);
            normalizedDoc = LanguageServerConfigParser.NormalizePathWithRealTarget(documentPath);
        }
        catch
        {
            return null;
        }

        if (!LanguageServerConfigParser.IsPathEqualOrUnderDirectory(normalizedDoc, normalizedRoot))
            return null;

        var current = Directory.Exists(normalizedDoc) ? normalizedDoc : Path.GetDirectoryName(normalizedDoc);
        while (!string.IsNullOrWhiteSpace(current) &&
               LanguageServerConfigParser.IsPathEqualOrUnderDirectory(current, normalizedRoot))
        {
            var proj = FindFirstCsprojInDirectory(current);
            if (proj is not null)
                return proj;

            if (string.Equals(current, normalizedRoot, PathComparison))
                break;

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrWhiteSpace(parent))
                break;

            var normalizedParent = LanguageServerConfigParser.NormalizePathWithRealTarget(parent);
            if (string.Equals(normalizedParent, current, PathComparison))
                break;

            current = normalizedParent;
        }

        return null;
    }

    /// <summary>Sends Roslyn's <c>solution/open</c> notification with a canonical file URI.</summary>
    public static Task SendSolutionOpenAsync(
        LspNotificationInjectingStream stream,
        string solutionPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentException.ThrowIfNullOrWhiteSpace(solutionPath);

        var solutionUri = ToCanonicalFileUriString(solutionPath);
        return stream.SendNotificationAsync(
            "solution/open",
            writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("solution", solutionUri);
                writer.WriteEndObject();
            },
            cancellationToken);
    }

    /// <summary>Sends Roslyn's <c>project/open</c> notification with canonical file URIs.</summary>
    public static Task SendProjectOpenAsync(
        LspNotificationInjectingStream stream,
        IReadOnlyList<string> projectPaths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(projectPaths);
        if (projectPaths.Count == 0)
            return Task.CompletedTask;

        var uris = new string[projectPaths.Count];
        for (int i = 0; i < projectPaths.Count; i++)
            uris[i] = ToCanonicalFileUriString(projectPaths[i]);

        return stream.SendNotificationAsync(
            "project/open",
            writer =>
            {
                writer.WriteStartObject();
                writer.WriteStartArray("projects");
                for (int i = 0; i < uris.Length; i++)
                    writer.WriteStringValue(uris[i]);
                writer.WriteEndArray();
                writer.WriteEndObject();
            },
            cancellationToken);
    }

    private static string ToCanonicalFileUriString(string filePath)
    {
        var full = Path.GetFullPath(filePath);
        return WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(full)).AbsoluteUri;
    }

    private static bool DirectoryContainsSolutionFile(string directory)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*", SafeDirEnumOptions))
            {
                var name = Path.GetFileName(file.AsSpan());
                if (IsSolutionFileName(name))
                    return true;
            }
        }
        catch
        {
        }

        return false;
    }

    private static List<string> CollectSolutionFilesInDirectory(string directory)
    {
        List<string> results = [];
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*", SafeDirEnumOptions))
            {
                var name = Path.GetFileName(file.AsSpan());
                if (IsSolutionFileName(name))
                    results.Add(Path.GetFullPath(file));
            }
        }
        catch
        {
        }

        return results;
    }

    private static bool IsSolutionFileName(ReadOnlySpan<char> fileName)
    {
        if (fileName.Length > ".slnx".Length && fileName.EndsWith(".slnx", PathComparison))
            return true;
        if (fileName.Length > ".sln".Length && fileName.EndsWith(".sln", PathComparison))
            return true;
        return false;
    }

    private static string SelectPreferredSolution(List<string> candidates, string rootPath)
    {
        if (candidates.Count == 1)
            return candidates[0];

        var rootDirName = Path.GetFileName(rootPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        candidates.Sort((a, b) =>
        {
            bool aMatchesRoot = !string.IsNullOrEmpty(rootDirName) &&
                string.Equals(Path.GetFileNameWithoutExtension(a), rootDirName, StringComparison.OrdinalIgnoreCase);
            bool bMatchesRoot = !string.IsNullOrEmpty(rootDirName) &&
                string.Equals(Path.GetFileNameWithoutExtension(b), rootDirName, StringComparison.OrdinalIgnoreCase);
            if (aMatchesRoot != bMatchesRoot)
                return aMatchesRoot ? -1 : 1;

            bool aIsSlnx = a.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase);
            bool bIsSlnx = b.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase);
            if (aIsSlnx != bIsSlnx)
                return aIsSlnx ? -1 : 1;

            return StringComparer.OrdinalIgnoreCase.Compare(a, b);
        });

        return candidates[0];
    }

    private static List<string> DiscoverProjectFiles(string normalizedRoot, IReadOnlyList<string>? openDocumentPaths)
    {
        List<string> projects = [];
        HashSet<string> seen = [with(StringComparer.Ordinal)];

        void TryAddProject(string path)
        {
            if (projects.Count >= MaxDiscoveredProjects)
                return;
            var full = Path.GetFullPath(path);
            var key = OperatingSystem.IsLinux() ? full : full.ToLowerInvariant();
            if (seen.Add(key))
                projects.Add(full);
        }

        // Prioritize projects enclosing currently open documents.
        if (openDocumentPaths is { Count: > 0 })
        {
            for (int i = 0; i < openDocumentPaths.Count; i++)
            {
                var docPath = openDocumentPaths[i];
                if (string.IsNullOrWhiteSpace(docPath))
                    continue;
                if (FindNearestProjectForDocument(normalizedRoot, docPath) is { } nearest)
                    TryAddProject(nearest);
            }
        }

        // Bounded BFS under rootPath for remaining .csproj files.
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((normalizedRoot, 0));

        while (queue.Count > 0 && projects.Count < MaxDiscoveredProjects)
        {
            var (dir, depth) = queue.Dequeue();

            try
            {
                foreach (var file in Directory.EnumerateFiles(dir, "*", SafeDirEnumOptions))
                {
                    var name = Path.GetFileName(file.AsSpan());
                    if (name.Length > ".csproj".Length && name.EndsWith(".csproj", PathComparison))
                    {
                        TryAddProject(file);
                        if (projects.Count >= MaxDiscoveredProjects)
                            return projects;
                    }
                }
            }
            catch
            {
            }

            if (depth >= MaxProjectSearchDepth)
                continue;

            try
            {
                foreach (var subDir in Directory.EnumerateDirectories(dir, "*", SafeDirEnumOptions))
                {
                    var name = Path.GetFileName(subDir.AsSpan());
                    if (name.IsEmpty || IgnoredDirectoryNamesLookup.Contains(name))
                        continue;
                    queue.Enqueue((subDir, depth + 1));
                }
            }
            catch
            {
            }
        }

        return projects;
    }

    private static string? FindFirstCsprojInDirectory(string directory)
    {
        try
        {
            string? best = null;
            foreach (var file in Directory.EnumerateFiles(directory, "*", SafeDirEnumOptions))
            {
                var name = Path.GetFileName(file.AsSpan());
                if (name.Length > ".csproj".Length && name.EndsWith(".csproj", PathComparison))
                {
                    var full = Path.GetFullPath(file);
                    if (best is null || StringComparer.OrdinalIgnoreCase.Compare(full, best) < 0)
                        best = full;
                }
            }
            return best;
        }
        catch
        {
            return null;
        }
    }
}

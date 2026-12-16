using System.Text;
using AwA.Code.Core;

namespace AwA.Code.Tests;

public sealed class DocumentTests : IDisposable
{
    private readonly DirectoryInfo workspace = Directory.CreateTempSubdirectory("awacode-files-");
    private readonly Documents documents = new(new LocalTextFiles());
    private string PathIn(string name) => Path.Combine(workspace.FullName, name.Replace('/', Path.DirectorySeparatorChar));

    [Theory]
    [InlineData("utf8", "\n")]
    [InlineData("utf8-bom", "\r\n")]
    [InlineData("utf16-le", "\r\n")]
    [InlineData("utf16-be", "\n")]
    public async Task RoundTripPreservesEncodingAndNewlines(string format, string newline)
    {
        var encoding = format switch
        {
            "utf8-bom" => Encoding.UTF8, "utf16-le" => Encoding.Unicode,
            "utf16-be" => Encoding.BigEndianUnicode, _ => new UTF8Encoding(false),
        };
        string path = PathIn("中文.cs");
        await File.WriteAllTextAsync(path, "one" + newline + "two", encoding);
        var doc = await documents.OpenAsync(path);
        Assert.Equal("one\ntwo", doc.Text);
        doc.Edit("你好\n世界\n");
        Assert.True(doc.Dirty);
        await doc.SaveAsync();
        Assert.False(doc.Dirty);
        var expected = encoding.GetPreamble().Concat(encoding.GetBytes($"你好{newline}世界{newline}"));
        Assert.Equal(expected.ToArray(), await File.ReadAllBytesAsync(path));
        doc.Edit("other");
        doc.Edit("你好\n世界\n");
        Assert.False(doc.Dirty);
    }

    [Fact]
    public async Task CanonicalOpenJoinsAndCloseProtectsDirtyCopy()
    {
        var path = PathIn("a.md");
        await Assert.ThrowsAsync<FileNotFoundException>(() => documents.OpenAsync(path));
        await File.WriteAllTextAsync(path, "");
        var pair = await Task.WhenAll(documents.OpenAsync(path), documents.OpenAsync(PathIn("./a.md")));
        Assert.Same(pair[0], pair[1]);
        pair[0].Edit("draft");
        Assert.False(documents.Close(pair[0]));
        Assert.Same(pair[0], await documents.OpenAsync(path));
        Assert.True(documents.Close(pair[0], discard: true));
        var reopened = await documents.OpenAsync(path);
        Assert.NotSame(pair[0], reopened);
        Assert.Equal("", reopened.Text);
        Assert.Throws<ObjectDisposedException>(() => pair[0].Edit("stale"));
    }

    [Fact]
    public async Task ExternalChangesAndDeletionNeverSilentlyOverwrite()
    {
        var path = PathIn("notes.txt");
        await File.WriteAllTextAsync(path, "old");
        var doc = await documents.OpenAsync(path);
        doc.Edit("draft");
        await File.WriteAllTextAsync(path, "new");
        var conflict = await Assert.ThrowsAsync<FileConflictException>(() => doc.SaveAsync());
        Assert.Equal("new", conflict.Disk.Text);
        Assert.Equal("new", await File.ReadAllTextAsync(path));
        Assert.Equal("draft", doc.Text);
        Assert.Equal("old", doc.Saved.Text);
        File.Delete(path);
        await Assert.ThrowsAsync<FileNotFoundException>(() => doc.SaveAsync());
        Assert.True(doc.Dirty);
        Assert.Empty(workspace.EnumerateFiles());
    }

    [Fact]
    public async Task SaveDoesNotClearNewerEditsAndQueuedSavesUseUpdatedBaseline()
    {
        var store = new SlowStore();
        var registry = new Documents(store);
        var doc = await registry.OpenAsync(PathIn("example"));
        doc.Edit("v1");
        var first = doc.SaveAsync();
        doc.Edit("v2");
        var second = doc.SaveAsync();
        doc.Edit("v3");
        Assert.False(registry.Close(doc, discard: true));
        Assert.Single(store.Writes);
        store.AllowFirst.TrySetResult();
        await Task.WhenAll(first, second);
        Assert.Equal([("v0", "v1"), ("v1", "v2")], store.Writes);
        Assert.Equal("v2", doc.Saved.Text);
        Assert.Equal("v3", doc.Text);
        Assert.True(doc.Dirty);
    }

    [Fact]
    public async Task InvalidOrOversizeInputIsRejectedWithoutWriting()
    {
        var path = PathIn("data");
        foreach (var bytes in new byte[][] { [1, 0, 2], [0xfe, 1], new byte[LocalTextFiles.MaxBytes + 1] })
        {
            await File.WriteAllBytesAsync(path, bytes);
            await Assert.ThrowsAsync<InvalidDataException>(() => documents.OpenAsync(path));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        }
    }

    [Fact]
    public async Task MixedAndCrOnlyLineEndingsOpenCleanlyWithoutModifyingDisk()
    {
        // Mixed CRLF + LF (predominantly CRLF)
        var mixedCrlfPath = PathIn("mixed-crlf.txt");
        byte[] mixedCrlfBytes = "a\r\nb\r\nc\nd"u8.ToArray();
        await File.WriteAllBytesAsync(mixedCrlfPath, mixedCrlfBytes);
        var mixedCrlfDoc = await documents.OpenAsync(mixedCrlfPath);
        Assert.Equal("a\nb\nc\nd", mixedCrlfDoc.Text);
        Assert.Equal("\r\n", mixedCrlfDoc.Saved.Eol);
        Assert.False(mixedCrlfDoc.Dirty);
        Assert.Equal(mixedCrlfBytes, await File.ReadAllBytesAsync(mixedCrlfPath));

        // Mixed LF + CRLF (predominantly LF)
        var mixedLfPath = PathIn("mixed-lf.txt");
        byte[] mixedLfBytes = "a\nb\nc\r\nd"u8.ToArray();
        await File.WriteAllBytesAsync(mixedLfPath, mixedLfBytes);
        var mixedLfDoc = await documents.OpenAsync(mixedLfPath);
        Assert.Equal("a\nb\nc\nd", mixedLfDoc.Text);
        Assert.Equal("\n", mixedLfDoc.Saved.Eol);
        Assert.False(mixedLfDoc.Dirty);
        Assert.Equal(mixedLfBytes, await File.ReadAllBytesAsync(mixedLfPath));

        // Classic CR-only
        var crOnlyPath = PathIn("cr-only.txt");
        byte[] crOnlyBytes = "x\ry\rz"u8.ToArray();
        await File.WriteAllBytesAsync(crOnlyPath, crOnlyBytes);
        var crOnlyDoc = await documents.OpenAsync(crOnlyPath);
        Assert.Equal("x\ny\nz", crOnlyDoc.Text);
        Assert.Equal("\n", crOnlyDoc.Saved.Eol);
        Assert.False(crOnlyDoc.Dirty);
        Assert.Equal(crOnlyBytes, await File.ReadAllBytesAsync(crOnlyPath));
    }

    [Fact]
    public async Task UnixPermissionsSurviveSave()
    {
        if (OperatingSystem.IsWindows()) return;
        string path = PathIn("run.sh");
        await File.WriteAllTextAsync(path, "one");
        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        File.SetUnixFileMode(path, mode);
        var doc = await documents.OpenAsync(path);
        doc.Edit("two");
        await doc.SaveAsync();
        Assert.Equal(mode, File.GetUnixFileMode(path));
    }

    [Fact]
    public void SearchSkipsBuildOutputAndSupportsCancellation()
    {
        foreach (var folder in new[] { "src", "bin", ".git", "obj", "node_modules" })
        {
            Directory.CreateDirectory(PathIn(folder));
            File.WriteAllText(PathIn($"{folder}/Example.cs"), "");
        }
        var match = Assert.Single(WorkspaceFiles.Find(workspace.FullName, "example", default));
        Assert.Equal(PathIn("src/Example.cs"), match.Path);
        Assert.Throws<OperationCanceledException>(() => WorkspaceFiles.Find(workspace.FullName, "e", new(true)));
    }

    private sealed class SlowStore : ITextFiles
    {
        public readonly TaskCompletionSource AllowFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<(string, string)> Writes = [];
        public Task<TextFile> ReadAsync(string path, CancellationToken cancellation = default) =>
            Task.FromResult(new TextFile("v0", Encoding.UTF8, "\n", "0"));

        public async Task<TextFile> WriteAsync(string path, TextFile baseline, string text, CancellationToken cancellation = default)
        {
            Writes.Add((baseline.Text, text));
            await AllowFirst.Task;
            return baseline with { Text = text };
        }
    }

    public void Dispose() => workspace.Delete(true);
}

using System.Collections.Concurrent;
using System.Text;
using AwA.Code.Core;
using AwA.Code.Core.Localization;
using AwA.Code.Core.Workspace;
using AwA.Code.Desktop.Localization;

namespace AwA.Code.Tests;

public sealed class WorkspaceWatcherAndEncodingTests : IDisposable
{
    private readonly DirectoryInfo workspace = Directory.CreateTempSubdirectory("awacode-track26a-");
    private readonly LocalTextFiles files = new();

    private string PathIn(string relative) => Path.Combine(workspace.FullName, relative.Replace('/', Path.DirectorySeparatorChar));

    public void Dispose()
    {
        try
        {
            if (workspace.Exists)
                workspace.Delete(recursive: true);
        }
        catch
        {
        }
    }

    // -------------------------------------------------------------------------
    // WorkspaceFileWatcher: ShouldIgnorePath + Zero-Alloc + Live FSW Behavior
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("/repo", "/repo/node_modules/pkg/index.js", true, false)]
    [InlineData("/repo", "/repo/src/NODE_MODULES/a.ts", true, false)]
    [InlineData("/repo", "/repo/src/bin/Debug/app.dll", true, false)]
    [InlineData("/repo", "/repo/src/obj/project.assets.json", true, false)]
    [InlineData("/repo", "/repo/.next/cache/webpack/a", true, false)]
    [InlineData("/repo", "/repo/.nuxt/types.d.ts", true, false)]
    [InlineData("/repo", "/repo/.vs/slnx.sqlite", true, false)]
    [InlineData("/repo", "/repo/.idea/workspace.xml", true, false)]
    [InlineData("/repo", "/repo/pkg/__pycache__/mod.pyc", true, false)]
    [InlineData("/repo", "/repo/target/debug/main", true, false)]
    [InlineData("/repo", "/repo/src/.awacode-0123456789abcdef.tmp", true, false)]
    [InlineData("/repo", "/repo/src/.awacode-enc-1234.tmp", true, false)]
    [InlineData("/repo", "/repo/.git", true, false)]
    [InlineData("/repo", "/repo/.git/objects/ab/cdef0123", true, false)]
    [InlineData("/repo", "/repo/.git/logs/HEAD", true, false)]
    [InlineData("/repo", "/repo/.git/logs/refs/heads/main", true, false)]
    [InlineData("/repo", "/repo/.git/index.lock", true, false)]
    [InlineData("/repo", "/repo/.git/HEAD.lock", true, false)]
    [InlineData("/repo", "/repo/.git/refs/heads/main.lock", true, false)]
    [InlineData("/repo", "/repo/.git/COMMIT_EDITMSG", true, false)]
    [InlineData("/repo", "/repo/.git/HEAD", false, true)]
    [InlineData("/repo", "/repo/.git/index", false, true)]
    [InlineData("/repo", "/repo/.git/MERGE_HEAD", false, true)]
    [InlineData("/repo", "/repo/.git/REBASE_HEAD", false, true)]
    [InlineData("/repo", "/repo/.git/packed-refs", false, true)]
    [InlineData("/repo", "/repo/.git/refs/heads/main", false, true)]
    [InlineData("/repo", "/repo/.git/refs/remotes/origin/main", false, true)]
    [InlineData("/repo", "/repo/.git/refs/tags/v1.0.0", false, true)]
    [InlineData("/repo", "/repo/src/Program.cs", false, false)]
    [InlineData("/repo", "/repo/src/bin_utils.cs", false, false)]
    [InlineData("/repo", "/repo/src/objective.txt", false, false)]
    [InlineData("/repo", "/repo/src/.awacode-config.json", false, false)]
    [InlineData("/repo", "/repo/src/notes.tmp", false, false)]
    [InlineData("/tmp/target/myrepo", "/tmp/target/myrepo/src/main.rs", false, false)]
    [InlineData(@"C:\repo", @"C:\repo\node_modules\pkg\index.js", true, false)]
    [InlineData(@"C:\repo", @"C:\repo\.git\refs\heads\main", false, true)]
    [InlineData(@"C:\repo", @"C:\repo\src\App.cs", false, false)]
    public void ShouldIgnorePathClassifiesWorkspaceAndGitPaths(
        string root,
        string fullPath,
        bool expectedIgnored,
        bool expectedGitMetadata)
    {
        bool ignored = WorkspaceFileWatcher.ShouldIgnorePath(root, fullPath, out bool isGit);
        Assert.Equal(expectedIgnored, ignored);
        Assert.Equal(expectedGitMetadata, isGit);
    }

    [Fact]
    public void ShouldIgnorePathIsZeroAllocation()
    {
        const string root = "/Users/dev/target/project";
        string[] samples =
        [
            "/Users/dev/target/project/src/Editor/TextBuffer.cs",
            "/Users/dev/target/project/node_modules/vite/dist/index.js",
            "/Users/dev/target/project/src/bin/Release/net11.0/app.dll",
            "/Users/dev/target/project/.git/index",
            "/Users/dev/target/project/.git/refs/heads/main",
            "/Users/dev/target/project/.git/objects/ab/1234567890",
            "/Users/dev/target/project/.git/index.lock",
            "/Users/dev/target/project/src/.awacode-abcdef012345.tmp",
        ];

        // The loop is a separate method. Compile it once at the optimized tier
        // so the measured pass cannot trigger on-stack replacement.
        [System.Runtime.CompilerServices.MethodImpl(
            System.Runtime.CompilerServices.MethodImplOptions.NoInlining |
            System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        static int CountVisible(string[] paths)
        {
            int count = 0;
            for (int iter = 0; iter < 500; iter++)
            {
                foreach (string path in paths)
                    if (!WorkspaceFileWatcher.ShouldIgnorePath(root, path, out _))
                        count++;
            }
            return count;
        }

        _ = CountVisible(samples);
        long before = GC.GetAllocatedBytesForCurrentThread();
        int nonIgnored = CountVisible(samples);
        long after = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(500 * 3, nonIgnored);
        Assert.Equal(0, after - before);
    }

    [Fact]
    public void WatcherStartReturnsFalseForMissingDirectoryWithoutThrowing()
    {
        var missing = PathIn("does-not-exist-dir");
        using var watcher = new WorkspaceFileWatcher(missing, TimeSpan.FromMilliseconds(30));
        Assert.False(watcher.Start());

        using var emptyWatcher = new WorkspaceFileWatcher("   ");
        Assert.False(emptyWatcher.Start());
    }

    [Fact]
    public async Task WatcherReportsCreateModifyRenameDeleteAndGitMetadataWhileIgnoringNoise()
    {
        Directory.CreateDirectory(PathIn(".git"));
        Directory.CreateDirectory(PathIn("node_modules/pkg"));
        Directory.CreateDirectory(PathIn("src"));
        var existingFile = PathIn("src/existing.txt");
        await File.WriteAllTextAsync(existingFile, "v1");

        // Let initial setup FS events settle before starting the watcher.
        await Task.Delay(150);

        var batches = new ConcurrentQueue<WorkspaceFileWatchBatch>();
        var batchSignal = new SemaphoreSlim(0);

        using var watcher = new WorkspaceFileWatcher(workspace.FullName, TimeSpan.FromMilliseconds(80));
        watcher.BatchReady += batch =>
        {
            batches.Enqueue(batch);
            batchSignal.Release();
        };

        Assert.True(watcher.Start());
        Assert.True(watcher.Start()); // Idempotent

        // 1. Ignored paths should never surface, while a real created file surfaces in CreatedPaths.
        var ignoredModuleFile = PathIn("node_modules/pkg/ignored.js");
        var ignoredTempFile = PathIn("src/.awacode-deadbeef.tmp");
        var createdFile = PathIn("src/hello.cs");
        await File.WriteAllTextAsync(ignoredModuleFile, "export default 1;");
        await File.WriteAllTextAsync(ignoredTempFile, "temp");
        await File.WriteAllTextAsync(createdFile, "class Hello {}");

        var createBatches = await WaitForConditionAsync(
            batches,
            batchSignal,
            list => list.Any(b => b.CreatedPaths.Any(p => PathsMatch(p, createdFile)) || b.ModifiedPaths.Any(p => PathsMatch(p, createdFile))),
            TimeSpan.FromSeconds(8));

        Assert.Contains(createBatches, b => b.StructureChanged);
        Assert.DoesNotContain(createBatches, b =>
            b.CreatedPaths.Any(p => p.Contains("node_modules", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) ||
            b.ModifiedPaths.Any(p => p.Contains("node_modules", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)));

        // 2. Modify existing file.
        await File.WriteAllTextAsync(existingFile, "v2-updated-content");
        var modifyBatches = await WaitForConditionAsync(
            batches,
            batchSignal,
            list => list.Any(b => b.ModifiedPaths.Any(p => PathsMatch(p, existingFile))),
            TimeSpan.FromSeconds(8));
        Assert.NotEmpty(modifyBatches);

        // 3. Rename file.
        var renamedFile = PathIn("src/renamed.cs");
        File.Move(createdFile, renamedFile);
        var renameBatches = await WaitForConditionAsync(
            batches,
            batchSignal,
            list => list.Any(b =>
                b.RenamedEntries.Any(r => PathsMatch(r.OldPath, createdFile) && PathsMatch(r.NewPath, renamedFile)) ||
                (b.DeletedPaths.Any(p => PathsMatch(p, createdFile)) && b.CreatedPaths.Any(p => PathsMatch(p, renamedFile))) ||
                b.CreatedPaths.Any(p => PathsMatch(p, renamedFile))),
            TimeSpan.FromSeconds(8));
        Assert.Contains(renameBatches, b => b.StructureChanged);

        // 4. Delete file.
        File.Delete(renamedFile);
        var deleteBatches = await WaitForConditionAsync(
            batches,
            batchSignal,
            list => list.Any(b => b.DeletedPaths.Any(p => PathsMatch(p, renamedFile))),
            TimeSpan.FromSeconds(8));
        Assert.Contains(deleteBatches, b => b.StructureChanged);

        // 5. Git metadata update (.git/index).
        var gitIndex = PathIn(".git/index");
        await File.WriteAllBytesAsync(gitIndex, [1, 2, 3, 4]);
        var gitBatches = await WaitForConditionAsync(
            batches,
            batchSignal,
            list => list.Any(b => b.GitMetadataChanged),
            TimeSpan.FromSeconds(8));
        Assert.Contains(gitBatches, b => b.GitMetadataChanged);

        // 6. Clean idempotent Dispose produces zero callbacks afterward.
        int countAtDispose = 0;
        watcher.Dispose();
        watcher.Dispose();
        while (batches.TryDequeue(out _)) { }
        countAtDispose = batches.Count;

        await File.WriteAllTextAsync(PathIn("src/after-dispose.txt"), "ignored-after-dispose");
        await Task.Delay(250);
        Assert.Equal(countAtDispose, batches.Count);
        Assert.False(watcher.Start()); // Cannot restart after Dispose
    }

    [Fact]
    public async Task WatcherSetsOverflowWhenBatchExceedsMaxTrackedPaths()
    {
        Directory.CreateDirectory(PathIn("burst"));
        await Task.Delay(120);

        var batches = new ConcurrentQueue<WorkspaceFileWatchBatch>();
        var signal = new SemaphoreSlim(0);

        using var watcher = new WorkspaceFileWatcher(
            workspace.FullName,
            debounceDelay: TimeSpan.FromMilliseconds(150),
            maxTrackedPathsPerBatch: 2);
        watcher.BatchReady += b =>
        {
            batches.Enqueue(b);
            signal.Release();
        };

        Assert.True(watcher.Start());

        for (int i = 0; i < 8; i++)
            await File.WriteAllTextAsync(PathIn($"burst/file-{i}.txt"), $"content-{i}");

        var received = await WaitForConditionAsync(
            batches,
            signal,
            list => list.Any(b => b.Overflowed),
            TimeSpan.FromSeconds(8));

        var overflowBatch = Assert.Single(received.Where(b => b.Overflowed).Take(1));
        Assert.True(overflowBatch.Overflowed);
        Assert.True(overflowBatch.StructureChanged);
        int tracked = overflowBatch.CreatedPaths.Count +
                      overflowBatch.ModifiedPaths.Count +
                      overflowBatch.DeletedPaths.Count +
                      overflowBatch.RenamedEntries.Count;
        Assert.True(tracked <= 2);
    }

    // -------------------------------------------------------------------------
    // TextFileEncodings, LocalTextFiles.InspectAndReadAsync, WriteNewFileAsync
    // -------------------------------------------------------------------------

    [Fact]
    public void TextFileEncodingsProvidesCatalogAndZeroAllocLookup()
    {
        string[] requiredIds =
        [
            "utf8", "utf8bom", "utf16le", "utf16be",
            "gb18030", "gbk", "big5", "shiftjis", "windows1252", "iso88591",
        ];

        foreach (var id in requiredIds)
        {
            Assert.True(TextFileEncodings.TryGetById(id.AsSpan(), out var enc), $"Missing encoding '{id}'.");
            Assert.NotNull(enc);
            Assert.Equal(id, enc!.Id);
            Assert.True(TextFileEncodings.TryGetById($"  {id.ToUpperInvariant()}  ", out var byString));
            Assert.Same(enc, byString);
            Assert.Contains(TextFileEncodings.All, x => x.Id == id);
        }

        Assert.False(TextFileEncodings.TryGetById("nonexistent".AsSpan(), out _));
        Assert.False(TextFileEncodings.TryGetById((string?)null, out _));

        Assert.Equal("UTF-8", TextFileEncodings.GetLabel(new UTF8Encoding(false)));
        Assert.Equal("UTF-8 BOM", TextFileEncodings.GetLabel(Encoding.UTF8));
        Assert.Equal("UTF-16 LE", TextFileEncodings.GetLabel(Encoding.Unicode));
        Assert.Equal("UTF-16 BE", TextFileEncodings.GetLabel(Encoding.BigEndianUnicode));
        Assert.Equal("GB18030", TextFileEncodings.GetLabel(Encoding.GetEncoding(54936)));
        Assert.Equal("GBK", TextFileEncodings.GetLabel(Encoding.GetEncoding(936)));
        Assert.Equal("Big5", TextFileEncodings.GetLabel(Encoding.GetEncoding(950)));
        Assert.Equal("Shift JIS", TextFileEncodings.GetLabel(Encoding.GetEncoding(932)));
        Assert.Equal("Windows-1252", TextFileEncodings.GetLabel(Encoding.GetEncoding(1252)));
        Assert.Equal("ISO 8859-1", TextFileEncodings.GetLabel(Encoding.Latin1));
    }

    [Theory]
    [InlineData("photo.png", true)]
    [InlineData("PHOTO.JPG", true)]
    [InlineData("dir/image.jpeg", true)]
    [InlineData("anim.gif", true)]
    [InlineData("pic.webp", true)]
    [InlineData("bitmap.bmp", true)]
    [InlineData("favicon.ico", true)]
    [InlineData("vector.svg", true)]
    [InlineData("Program.cs", false)]
    [InlineData("README", false)]
    [InlineData("", false)]
    public void IsImageExtensionRecognizesAllSupportedFormats(string path, bool expected)
    {
        Assert.Equal(expected, LocalTextFiles.IsImageExtension(path.AsSpan()));
        Assert.Equal(expected, LocalTextFiles.IsImageExtension(path));
    }

    [Fact]
    public async Task InspectAndReadAutoDetectsGb18030AndRoundTripsGbkAndShiftJis()
    {
        Assert.True(TextFileEncodings.TryGetById("gb18030", out var gb18030));
        Assert.True(TextFileEncodings.TryGetById("gbk", out var gbk));
        Assert.True(TextFileEncodings.TryGetById("shiftjis", out var shiftJis));

        // 1. GB18030 auto-detect + roundtrip save via WriteAsync
        var gbPath = PathIn("gb18030.txt");
        const string chineseSource = "你好，世界！\r\n这是 GB18030 编码测试。\r\n";
        await File.WriteAllBytesAsync(gbPath, gb18030!.Encoding.GetBytes(chineseSource));

        var payload = await files.InspectAndReadAsync(gbPath);
        Assert.Equal("text", ClassifyPayloadExhaustive(payload));
        var textPayload = Assert.IsType<TextPayload>(payload);
        Assert.False(textPayload.IsLargeFileReadOnly);
        Assert.Null(textPayload.Notice);
        Assert.Equal("GB18030", textPayload.File.EncodingLabel);
        Assert.Equal("\r\n", textPayload.File.Eol);
        Assert.Equal("你好，世界！\n这是 GB18030 编码测试。\n", textPayload.File.Text);

        var updatedGb = await files.WriteAsync(gbPath, textPayload.File, "更新后的中文内容\n第二行\n");
        Assert.Equal("GB18030", updatedGb.EncodingLabel);
        Assert.Equal(
            gb18030.Encoding.GetBytes("更新后的中文内容\r\n第二行\r\n"),
            await File.ReadAllBytesAsync(gbPath));

        // 2. GBK explicit read + WriteAsync roundtrip
        var gbkPath = PathIn("legacy-gbk.txt");
        await File.WriteAllBytesAsync(gbkPath, gbk!.Encoding.GetBytes("中文GBK测试\nhello"));
        var gbkFile = await files.ReadWithEncodingAsync(gbkPath, gbk.Encoding);
        Assert.Equal("GBK", gbkFile.EncodingLabel);
        Assert.Equal("中文GBK测试\nhello", gbkFile.Text);
        await files.WriteAsync(gbkPath, gbkFile, "保存GBK成功\nworld");
        Assert.Equal(gbk.Encoding.GetBytes("保存GBK成功\nworld"), await File.ReadAllBytesAsync(gbkPath));

        // 3. Shift JIS explicit read & InspectAndReadAsync + WriteNewFileAsync roundtrip
        var sjisPath = PathIn("japanese.txt");
        const string japaneseText = "こんにちは世界\n日本語テスト";
        await File.WriteAllBytesAsync(sjisPath, shiftJis!.Encoding.GetBytes(japaneseText));

        var sjisPayload = await files.InspectAndReadAsync(sjisPath, explicitEncoding: shiftJis.Encoding);
        var sjisTextPayload = Assert.IsType<TextPayload>(sjisPayload);
        Assert.Equal("Shift JIS", sjisTextPayload.File.EncodingLabel);
        Assert.Equal(japaneseText, sjisTextPayload.File.Text);

        var sjisCopyPath = PathIn("sub/japanese-copy.txt");
        var writtenCopy = await files.WriteNewFileAsync(sjisCopyPath, sjisTextPayload.File, japaneseText);
        Assert.Equal(shiftJis.Encoding.GetBytes(japaneseText), await File.ReadAllBytesAsync(sjisCopyPath));
        Assert.Equal(sjisTextPayload.File.Fingerprint, writtenCopy.Fingerprint);
    }

    [Fact]
    public async Task InspectAndReadAutoDetectsWindows1252WithoutMisclassifyingAsGb18030()
    {
        Assert.True(TextFileEncodings.TryGetById("windows1252", out var win1252));

        var path = PathIn("western.txt");
        const string western = "café résumé € naïve über straße\n";
        await File.WriteAllBytesAsync(path, win1252!.Encoding.GetBytes(western));

        var payload = await files.InspectAndReadAsync(path);
        var textPayload = Assert.IsType<TextPayload>(payload);
        Assert.Equal("Windows-1252", textPayload.File.EncodingLabel);
        Assert.Equal(western, textPayload.File.Text);
    }

    [Fact]
    public async Task InspectAndReadHandlesPngSvgBinaryLargeAndOversizeFiles()
    {
        // 1. PNG raster image
        var pngPath = PathIn("logo.png");
        byte[] pngHeader = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00];
        await File.WriteAllBytesAsync(pngPath, pngHeader);

        var pngPayload = await files.InspectAndReadAsync(pngPath);
        Assert.Equal("image", ClassifyPayloadExhaustive(pngPayload));
        var pngImage = Assert.IsType<ImagePayload>(pngPayload);
        Assert.Equal(pngPath, pngImage.Path);
        Assert.Equal(pngHeader.Length, pngImage.ByteLength);
        Assert.Equal("PNG", pngImage.FormatLabel);
        Assert.False(pngImage.IsSvg);
        Assert.Null(pngImage.SvgSourceText);

        // 2. SVG image with normalized source text
        var svgPath = PathIn("icon.svg");
        const string svgRaw = "<svg xmlns=\"http://www.w3.org/2000/svg\">\r\n  <circle r=\"5\" />\r\n</svg>";
        await File.WriteAllTextAsync(svgPath, svgRaw, new UTF8Encoding(false));

        var svgPayload = await files.InspectAndReadAsync(svgPath);
        var svgImage = Assert.IsType<ImagePayload>(svgPayload);
        Assert.Equal("SVG", svgImage.FormatLabel);
        Assert.True(svgImage.IsSvg);
        Assert.Equal("<svg xmlns=\"http://www.w3.org/2000/svg\">\n  <circle r=\"5\" />\n</svg>", svgImage.SvgSourceText);

        // 3. Binary NUL detection (both small and > 8 KiB with late NUL byte)
        var binPath = PathIn("payload.bin");
        await File.WriteAllBytesAsync(binPath, [0x41, 0x42, 0x00, 0x43]);
        var binPayload = await files.InspectAndReadAsync(binPath);
        Assert.Equal("binary", ClassifyPayloadExhaustive(binPayload));
        var binary = Assert.IsType<BinaryPayload>(binPayload);
        Assert.Equal(4, binary.ByteLength);
        Assert.Equal("This file is binary and cannot be displayed in the text editor.", binary.Reason);

        var lateNulPath = PathIn("late-nul.dat");
        byte[] lateNulBytes = new byte[16 * 1024];
        Array.Fill(lateNulBytes, (byte)'A');
        lateNulBytes[12000] = 0;
        await File.WriteAllBytesAsync(lateNulPath, lateNulBytes);
        var lateNulPayload = Assert.IsType<BinaryPayload>(await files.InspectAndReadAsync(lateNulPath));
        Assert.Equal("This file is binary and cannot be displayed in the text editor.", lateNulPayload.Reason);

        // 4. UTF-16 LE BOM is NOT rejected as binary despite 0x00 bytes
        var utf16Path = PathIn("utf16.txt");
        await File.WriteAllTextAsync(utf16Path, "ASCII+中文", Encoding.Unicode);
        var utf16Payload = Assert.IsType<TextPayload>(await files.InspectAndReadAsync(utf16Path));
        Assert.Equal("UTF-16 LE", utf16Payload.File.EncodingLabel);
        Assert.Equal("ASCII+中文", utf16Payload.File.Text);

        // 5. Large text file (> 4 MiB, <= 32 MiB) opens in large read-only mode
        var largePath = PathIn("large.log");
        int largeSize = LocalTextFiles.MaxBytes + 4096;
        byte[] largeBytes = new byte[largeSize];
        Array.Fill(largeBytes, (byte)'x');
        largeBytes[^1] = (byte)'\n';
        await File.WriteAllBytesAsync(largePath, largeBytes);

        var largePayload = Assert.IsType<TextPayload>(await files.InspectAndReadAsync(largePath));
        Assert.True(largePayload.IsLargeFileReadOnly);
        Assert.Equal(
            "Large-file read-only mode (over 4 MiB); syntax highlighting, minimap, and auto save are disabled for responsiveness.",
            largePayload.Notice);
        Assert.Equal(largeSize, largePayload.File.Text.Length);

        // 6. Huge binary file (> 32 MiB, sparse all-NUL) is detected as BinaryPayload via the fast 8 KiB probe
        var oversizeBinaryPath = PathIn("huge-binary.dat");
        using (var fs = new FileStream(oversizeBinaryPath, FileMode.Create, FileAccess.Write, FileShare.None))
            fs.SetLength(LocalTextFiles.MaxLargeReadOnlyBytes + 1);

        var oversizeBinaryPayload = Assert.IsType<BinaryPayload>(await files.InspectAndReadAsync(oversizeBinaryPath));
        Assert.Equal(LocalTextFiles.MaxLargeReadOnlyBytes + 1, oversizeBinaryPayload.ByteLength);
        Assert.Equal(BinaryPayloadKind.Binary, oversizeBinaryPayload.Kind);
        Assert.Equal("This file is binary and cannot be displayed in the text editor.", oversizeBinaryPayload.Reason);
    }

    [Fact]
    public async Task WriteNewFileAsyncCreatesAndReplacesAtomicallyWithoutLeavingTempFiles()
    {
        var baseline = new TextFile(string.Empty, TextFileEncodings.Utf8, "\r\n", string.Empty);
        var newPath = PathIn("nested/save-as.txt");

        var first = await files.WriteNewFileAsync(newPath, baseline, "line1\nline2");
        Assert.Equal("line1\nline2", first.Text);
        Assert.Equal("line1\r\nline2"u8.ToArray(), await File.ReadAllBytesAsync(newPath));

        var second = await files.WriteNewFileAsync(newPath, first, "replaced\ncontent");
        Assert.NotEqual(first.Fingerprint, second.Fingerprint);
        Assert.Equal("replaced\r\ncontent"u8.ToArray(), await File.ReadAllBytesAsync(newPath));

        var remainingFiles = Directory.GetFiles(PathIn("nested"));
        Assert.Single(remainingFiles);
        Assert.Equal(newPath, remainingFiles[0]);
    }

    [Fact]
    public async Task LocalTextFiles_UsesInjectedUiCatalogForMessages_AndFallsBackToEnglish()
    {
        var catalog = WorkbenchCatalog.Instance;
        var zh = new LocalTextFiles(new UiLocalizer(UiLocaleResolver.Resolve("zh-CN", default, [], catalog.Languages), catalog));

        var binaryPath = PathIn("blob.dat");
        await File.WriteAllBytesAsync(binaryPath, [(byte)'a', 0, (byte)'b']);
        var zhBinary = await Assert.ThrowsAsync<InvalidDataException>(() => zh.ReadAsync(binaryPath));
        Assert.Equal("不能以文本方式编辑二进制文件。", zhBinary.Message);
        var enBinary = await Assert.ThrowsAsync<InvalidDataException>(() => files.ReadAsync(binaryPath));
        Assert.Equal("Binary files cannot be edited as text.", enBinary.Message);

        var utf32Path = PathIn("utf32.txt");
        await File.WriteAllBytesAsync(utf32Path, [0xFF, 0xFE, 0x00, 0x00, (byte)'a', 0, 0, 0]);
        var utf32 = await Assert.ThrowsAsync<InvalidDataException>(() => zh.ReadAsync(utf32Path));
        Assert.Equal("暂不支持 UTF-32 文件。", utf32.Message);

        var invalidUtf8Path = PathIn("invalid.txt");
        await File.WriteAllBytesAsync(invalidUtf8Path, [0xC3, 0x28]);
        var decode = await Assert.ThrowsAsync<InvalidDataException>(
            () => zh.ReadWithEncodingAsync(invalidUtf8Path, TextFileEncodings.Utf8));
        Assert.Equal($"无法使用 {TextFileEncodings.GetLabel(TextFileEncodings.Utf8)} 解码文件。", decode.Message);

        var textPath = PathIn("plain.txt");
        await File.WriteAllTextAsync(textPath, "hello\n");
        var baseline = await zh.ReadAsync(textPath);
        var nul = await Assert.ThrowsAsync<InvalidDataException>(() => zh.WriteAsync(textPath, baseline, "a\0b"));
        Assert.Equal("文本含有空字符，未写入文件。", nul.Message);

        var largePath = PathIn("large-zh.log");
        byte[] largeBytes = new byte[LocalTextFiles.MaxBytes + 1];
        Array.Fill(largeBytes, (byte)'x');
        await File.WriteAllBytesAsync(largePath, largeBytes);
        var large = Assert.IsType<TextPayload>(await zh.InspectAndReadAsync(largePath));
        Assert.True(catalog.TryGetMessage(UiLocaleResolver.SimplifiedChinese, "file.largeReadOnly", out var zhNotice));
        Assert.Equal(zhNotice, large.Notice);
    }

    [Fact]
    public void NormalizeLineEndingsSinglePassIsZeroCopyForPureLfAndHandlesAllEndings()
    {
        // Zero-copy guarantee on pure LF
        string pureLf = "alpha\nbeta\ngamma\n";
        var (lfOut, lfEol) = LocalTextFiles.NormalizeLineEndings(pureLf);
        Assert.Same(pureLf, lfOut);
        Assert.Equal("\n", lfEol);

        // Zero-copy guarantee on no line breaks
        string noBreaks = "single line without breaks";
        var (noBreakOut, noBreakEol) = LocalTextFiles.NormalizeLineEndings(noBreaks);
        Assert.Same(noBreaks, noBreakOut);
        Assert.Equal("\n", noBreakEol);

        // Pure CRLF
        var (crlfOut, crlfEol) = LocalTextFiles.NormalizeLineEndings("a\r\nb\r\nc\r\n");
        Assert.Equal("a\nb\nc\n", crlfOut);
        Assert.Equal("\r\n", crlfEol);

        // Mixed CRLF + LF (predominant CRLF)
        var (mixed1Out, mixed1Eol) = LocalTextFiles.NormalizeLineEndings("1\r\n2\r\n3\n4");
        Assert.Equal("1\n2\n3\n4", mixed1Out);
        Assert.Equal("\r\n", mixed1Eol);

        // Mixed LF + CRLF (predominant LF)
        var (mixed2Out, mixed2Eol) = LocalTextFiles.NormalizeLineEndings("1\n2\n3\r\n4");
        Assert.Equal("1\n2\n3\n4", mixed2Out);
        Assert.Equal("\n", mixed2Eol);

        // Classic CR-only and consecutive CR/CRLF edge cases
        var (crOut, crEol) = LocalTextFiles.NormalizeLineEndings("x\ry\rz\r");
        Assert.Equal("x\ny\nz\n", crOut);
        Assert.Equal("\n", crEol);

        var (edgeOut, edgeEol) = LocalTextFiles.NormalizeLineEndings("\r\r\n\r");
        Assert.Equal("\n\n\n", edgeOut);
        Assert.Equal("\r\n", edgeEol);
    }

    // -------------------------------------------------------------------------
    // WorkingCopy: CreateUntitled, CreateReadOnlyLarge, TryReloadFromDisk, RevertToDisk
    // -------------------------------------------------------------------------

    [Fact]
    public void WorkingCopyCreateUntitledAndCreateReadOnlyLargeExposeMetadata()
    {
        var untitled = WorkingCopy.CreateUntitled("untitled:Untitled-1", "Untitled-1", files);
        Assert.True(untitled.IsUntitled);
        Assert.False(untitled.IsLargeFileReadOnly);
        Assert.Equal("Untitled-1", untitled.Name);
        Assert.Equal("untitled:Untitled-1", untitled.Path);
        Assert.False(untitled.Dirty);
        Assert.Equal(string.Empty, untitled.Text);

        untitled.Edit("draft content");
        Assert.True(untitled.Dirty);
        Assert.Equal("draft content", untitled.Text);

        untitled.Edit(string.Empty);
        Assert.False(untitled.Dirty);

        var largeFile = new TextFile("big-body", TextFileEncodings.Utf8, "\n", "ABC123");
        var largeDoc = WorkingCopy.CreateReadOnlyLarge(PathIn("huge.txt"), largeFile, files);
        Assert.False(largeDoc.IsUntitled);
        Assert.True(largeDoc.IsLargeFileReadOnly);
        Assert.Equal("huge.txt", largeDoc.Name);
        Assert.False(largeDoc.Dirty);
        Assert.Equal("big-body", largeDoc.Text);
    }

    [Fact]
    public async Task WorkingCopyTryReloadFromDiskAndRevertToDiskHandleCleanAndDirtyStates()
    {
        var path = PathIn("reload.txt");
        await File.WriteAllTextAsync(path, "v1\n");
        var documents = new Documents(files);
        var doc = await documents.OpenAsync(path);

        Assert.False(doc.IsUntitled);
        Assert.False(doc.IsLargeFileReadOnly);

        List<WorkingCopyChange> changes = [with(capacity: 4)];
        doc.Changed += changes.Add;

        // 1. Clean document reloads cleanly from disk and raises Changed.
        var diskV2 = new TextFile("v2-from-disk\n", TextFileEncodings.Utf8, "\n", "FP2");
        int versionBeforeReload = doc.Version;
        Assert.True(doc.TryReloadFromDisk(diskV2));
        Assert.Equal("v2-from-disk\n", doc.Text);
        Assert.Equal(diskV2, doc.Saved);
        Assert.False(doc.Dirty);
        Assert.Equal(versionBeforeReload + 1, doc.Version);
        var reloadChange = Assert.Single(changes);
        Assert.Equal("v1\n", reloadChange.PreviousText);
        Assert.Equal("v2-from-disk\n", reloadChange.CurrentText);
        Assert.False(reloadChange.Dirty);

        // 2. Dirty document preserves unsaved edits on TryReloadFromDisk while updating Saved.
        doc.Edit("unsaved-local-edit\n");
        doc.SetPreferredEol("\r\n");
        Assert.True(doc.Dirty);
        int versionWhileDirty = doc.Version;
        int changeCountWhileDirty = changes.Count;

        var diskV3 = new TextFile("v3-external\n", TextFileEncodings.Utf8, "\n", "FP3");
        Assert.False(doc.TryReloadFromDisk(diskV3));
        Assert.Equal(diskV3, doc.Saved);
        Assert.Equal("unsaved-local-edit\n", doc.Text);
        Assert.True(doc.Dirty);
        Assert.Equal(versionWhileDirty, doc.Version);
        Assert.Equal(changeCountWhileDirty, changes.Count);

        // 3. RevertToDisk discards unsaved edits, clears dirty & preferredEol, and raises Changed.
        doc.RevertToDisk(diskV3);
        Assert.Equal(diskV3, doc.Saved);
        Assert.Equal("v3-external\n", doc.Text);
        Assert.False(doc.Dirty);
        Assert.Equal(versionWhileDirty + 1, doc.Version);
        Assert.Equal(changeCountWhileDirty + 1, changes.Count);
        var revertChange = changes[^1];
        Assert.Equal("unsaved-local-edit\n", revertChange.PreviousText);
        Assert.Equal("v3-external\n", revertChange.CurrentText);
        Assert.False(revertChange.Dirty);

        // Confirm preferredEol was reset to null: SaveAsync should be a no-op (disk still has "v1\n").
        await doc.SaveAsync();
        Assert.Equal("v1\n", await File.ReadAllTextAsync(path));
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    // Cross-assembly exhaustive switch expression on C# 15 closed record class FileOpenPayload (no `_ =>` needed!).
    private static string ClassifyPayloadExhaustive(FileOpenPayload payload) => payload switch
    {
        TextPayload => "text",
        ImagePayload => "image",
        BinaryPayload => "binary",
    };

    private static bool PathsMatch(string a, string b)
    {
        var na = NormalizeMacTempPrefix(Path.GetFullPath(a));
        var nb = NormalizeMacTempPrefix(Path.GetFullPath(b));
        return OperatingSystem.IsWindows()
            ? string.Equals(na, nb, StringComparison.OrdinalIgnoreCase)
            : string.Equals(na, nb, StringComparison.Ordinal);
    }

    private static string NormalizeMacTempPrefix(string path) =>
        OperatingSystem.IsMacOS() && path.StartsWith("/private/var/", StringComparison.Ordinal)
            ? path["/private".Length..]
            : path;

    private static async Task<List<WorkspaceFileWatchBatch>> WaitForConditionAsync(
        ConcurrentQueue<WorkspaceFileWatchBatch> queue,
        SemaphoreSlim signal,
        Func<List<WorkspaceFileWatchBatch>, bool> predicate,
        TimeSpan timeout)
    {
        List<WorkspaceFileWatchBatch> collected = [with(capacity: 8)];
        var deadline = DateTime.UtcNow + timeout;

        while (true)
        {
            while (queue.TryDequeue(out var item))
                collected.Add(item);

            if (predicate(collected))
                return collected;

            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
                throw new TimeoutException($"Timed out after {timeout.TotalSeconds:F1}s waiting for watcher batch (collected {collected.Count} batch(es)).");

            await signal.WaitAsync(remaining);
        }
    }
}

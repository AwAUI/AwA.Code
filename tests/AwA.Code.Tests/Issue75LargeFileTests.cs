using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using AwA.Arc;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Localization;
using AwA.Code.Desktop;
using AwA.Code.Desktop.Localization;
using AwAUI;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class Issue75LargeFileTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-issue75-");

    [Fact]
    public async Task InspectAndReadAsync_Opens40MiBJsonlInBoundedWindowedMode_WithoutLoadingFullFile()
    {
        var jsonlPath = PathIn("huge-session.jsonl");
        const long targetBytes = 40L * 1024 * 1024;
        int recordCount = WriteLargeJsonlFile(jsonlPath, targetBytes);
        long actualLength = new FileInfo(jsonlPath).Length;
        Assert.True(actualLength > LocalTextFiles.MaxLargeReadOnlyBytes);
        Assert.True(actualLength >= targetBytes);

        // 1. Default English localizer
        var files = new LocalTextFiles();
        var payload = await files.InspectAndReadAsync(jsonlPath);
        var textPayload = Assert.IsType<TextPayload>(payload);
        Assert.True(textPayload.IsLargeFileReadOnly);
        Assert.NotNull(textPayload.Window);

        var window = textPayload.Window!;
        Assert.Equal(actualLength, window.TotalBytes);
        Assert.Equal(0, window.DataStartOffset);
        Assert.Equal(0, window.StartOffset);
        Assert.True(window.EndOffset > 0);
        Assert.True(window.ByteLength <= LargeFileWindowReader.DefaultWindowBytes);
        Assert.False(window.HasPrevious);
        Assert.True(window.HasNext);
        Assert.Equal("UTF-8", window.EncodingLabel);
        Assert.StartsWith("{\"idx\":0,", textPayload.File.Text, StringComparison.Ordinal);
        Assert.DoesNotContain('\uFFFD', textPayload.File.Text);
        Assert.NotNull(textPayload.Notice);
        Assert.DoesNotContain("binary", textPayload.Notice!, StringComparison.OrdinalIgnoreCase);

        // 2. Simplified Chinese localizer
        var catalog = WorkbenchCatalog.Instance;
        var zhFiles = new LocalTextFiles(
            new UiLocalizer(UiLocaleResolver.Resolve("zh-CN", default, [], catalog.Languages), catalog));
        var zhPayload = Assert.IsType<TextPayload>(await zhFiles.InspectAndReadAsync(jsonlPath));
        Assert.True(catalog.TryGetMessage(UiLocaleResolver.SimplifiedChinese, "file.largeChunkedReadOnly", out var expectedZhNotice));
        Assert.Equal(expectedZhNotice, zhPayload.Notice);
        Assert.DoesNotContain("二进制", zhPayload.Notice!, StringComparison.Ordinal);

        // 3. Navigate Next, Prev, End, and Jump across the 40 MiB file cleanly
        var second = await LargeFileWindowReader.ReadWindowFromOffsetAsync(jsonlPath, window.EndOffset);
        Assert.Equal(window.EndOffset, second.StartOffset);
        Assert.True(second.HasPrevious);
        Assert.True(second.HasNext);
        Assert.True(second.ByteLength <= LargeFileWindowReader.DefaultWindowBytes);
        Assert.DoesNotContain('\uFFFD', second.Text);

        var backToFirst = await LargeFileWindowReader.ReadWindowEndingAtAsync(jsonlPath, second.StartOffset);
        Assert.Equal(0, backToFirst.StartOffset);
        Assert.Equal(window.EndOffset, backToFirst.EndOffset);
        Assert.Equal(window.Text, backToFirst.Text);

        var tail = await LargeFileWindowReader.ReadWindowEndingAtAsync(jsonlPath, actualLength);
        Assert.Equal(actualLength, tail.EndOffset);
        Assert.False(tail.HasNext);
        Assert.True(tail.HasPrevious);
        Assert.DoesNotContain('\uFFFD', tail.Text);
        Assert.Contains($"\"idx\":{recordCount - 1},", tail.Text, StringComparison.Ordinal);

        Assert.True(LargeFileWindowReader.TryParseJumpTarget("50%", actualLength, 0, out long midOffset, out bool jumpToEnd));
        Assert.False(jumpToEnd);
        var mid = await LargeFileWindowReader.ReadWindowFromOffsetAsync(jsonlPath, midOffset);
        Assert.True(mid.StartOffset >= midOffset - 4 && mid.StartOffset <= midOffset + 4);
        Assert.DoesNotContain('\uFFFD', mid.Text);
    }

    [Fact]
    public async Task LargeFileWindowReader_PreservesUtf8MultiByteBoundaries_AcrossForwardBackwardAndArbitraryJumps()
    {
        // Case 1: Continuous multi-byte UTF-8 without newlines so chunk cuts MUST happen inside 2/3/4-byte sequences.
        var noNewlinePath = PathIn("multibyte-continuous.txt");
        var sb = new StringBuilder(32 * 1024);
        for (int i = 0; i < 650; i++)
            sb.Append($"[{i:D4}:中文测试é🚀🎉]");
        string expectedContinuous = sb.ToString();
        await File.WriteAllTextAsync(noNewlinePath, expectedContinuous, Utf8NoBom);
        long continuousLen = new FileInfo(noNewlinePath).Length;
        Assert.True(continuousLen > LargeFileWindowReader.MinWindowBytes * 3);

        // Step forward from 0 to EOF with 4 KiB windows: exact reconstruction, zero \uFFFD.
        var forwardBuilder = new StringBuilder(expectedContinuous.Length);
        long pos = 0;
        int forwardChunks = 0;
        while (pos < continuousLen)
        {
            var chunk = await LargeFileWindowReader.ReadWindowFromOffsetAsync(
                noNewlinePath, pos, windowBytes: LargeFileWindowReader.MinWindowBytes);
            Assert.Equal(pos, chunk.StartOffset);
            Assert.True(chunk.EndOffset > chunk.StartOffset);
            Assert.DoesNotContain('\uFFFD', chunk.Text);
            forwardBuilder.Append(chunk.Text);
            pos = chunk.EndOffset;
            forwardChunks++;
            Assert.True(forwardChunks < 64, "Forward pagination must strictly advance.");
        }
        Assert.True(forwardChunks >= 3);
        Assert.Equal(expectedContinuous, forwardBuilder.ToString());

        // Step backward from EOF to 0 with 4 KiB windows: exact reconstruction, zero \uFFFD.
        List<string> reverseParts = [with(capacity: 16)];
        long endPos = continuousLen;
        int backwardChunks = 0;
        while (endPos > 0)
        {
            var chunk = await LargeFileWindowReader.ReadWindowEndingAtAsync(
                noNewlinePath, endPos, windowBytes: LargeFileWindowReader.MinWindowBytes);
            Assert.Equal(endPos, chunk.EndOffset);
            Assert.True(chunk.StartOffset < chunk.EndOffset);
            Assert.DoesNotContain('\uFFFD', chunk.Text);
            reverseParts.Add(chunk.Text);
            endPos = chunk.StartOffset;
            backwardChunks++;
            Assert.True(backwardChunks < 64, "Backward pagination must strictly retreat.");
        }
        reverseParts.Reverse();
        Assert.Equal(expectedContinuous, string.Concat(reverseParts));

        // Arbitrary byte-offset jump into EVERY byte of a 3-byte CJK char ('中') and 4-byte emoji ('🚀').
        byte[] rawBytes = await File.ReadAllBytesAsync(noNewlinePath);
        byte[] cjkBytes = Utf8NoBom.GetBytes("中");
        byte[] emojiBytes = Utf8NoBom.GetBytes("🚀");
        int cjkOffset = rawBytes.AsSpan().IndexOf(cjkBytes);
        int emojiOffset = rawBytes.AsSpan().IndexOf(emojiBytes);
        Assert.True(cjkOffset > 0);
        Assert.True(emojiOffset > 0);

        for (int delta = 0; delta < cjkBytes.Length; delta++)
        {
            var w = await LargeFileWindowReader.ReadWindowFromOffsetAsync(
                noNewlinePath, cjkOffset + delta, windowBytes: LargeFileWindowReader.MinWindowBytes);
            Assert.Equal(cjkOffset, w.StartOffset);
            Assert.StartsWith("中", w.Text, StringComparison.Ordinal);
            Assert.DoesNotContain('\uFFFD', w.Text);
        }

        for (int delta = 0; delta < emojiBytes.Length; delta++)
        {
            var w = await LargeFileWindowReader.ReadWindowFromOffsetAsync(
                noNewlinePath, emojiOffset + delta, windowBytes: LargeFileWindowReader.MinWindowBytes);
            Assert.Equal(emojiOffset, w.StartOffset);
            Assert.StartsWith("🚀", w.Text, StringComparison.Ordinal);
            Assert.DoesNotContain('\uFFFD', w.Text);
        }

        // Case 2: CRLF multiline file with CJK + emoji verifies exact line-snapped forward & backward reconstruction.
        var multilinePath = PathIn("multibyte-lines.jsonl");
        var rawLines = new StringBuilder(32 * 1024);
        var normalizedLines = new StringBuilder(32 * 1024);
        for (int i = 0; i < 400; i++)
        {
            string line = $"{{\"line\":{i},\"msg\":\"日志条目-{i}-中文内容-🚀\"}}\r\n";
            rawLines.Append(line);
            normalizedLines.Append(line.Replace("\r\n", "\n", StringComparison.Ordinal));
        }
        await File.WriteAllTextAsync(multilinePath, rawLines.ToString(), Utf8NoBom);
        long multiLen = new FileInfo(multilinePath).Length;

        var multiForward = new StringBuilder(normalizedLines.Length);
        pos = 0;
        while (pos < multiLen)
        {
            var chunk = await LargeFileWindowReader.ReadWindowFromOffsetAsync(
                multilinePath, pos, windowBytes: LargeFileWindowReader.MinWindowBytes);
            Assert.Equal("\r\n", chunk.Eol);
            Assert.DoesNotContain('\uFFFD', chunk.Text);
            multiForward.Append(chunk.Text);
            pos = chunk.EndOffset;
        }
        Assert.Equal(normalizedLines.ToString(), multiForward.ToString());
    }

    [Fact]
    public void LargeFileWindowReader_TryParseJumpTarget_HandlesPercentagesSizesOffsetsAndKeywords()
    {
        const long total = 200L * 1024 * 1024;

        Assert.True(LargeFileWindowReader.TryParseJumpTarget("start", total, 0, out var startOff, out var startEnd));
        Assert.Equal(0, startOff);
        Assert.False(startEnd);

        Assert.True(LargeFileWindowReader.TryParseJumpTarget("end", total, 0, out var endOff, out var isEnd));
        Assert.Equal(total, endOff);
        Assert.True(isEnd);

        Assert.True(LargeFileWindowReader.TryParseJumpTarget("50%", total, 0, out var halfOff, out var halfEnd));
        Assert.Equal(100L * 1024 * 1024, halfOff);
        Assert.False(halfEnd);

        Assert.True(LargeFileWindowReader.TryParseJumpTarget("100%", total, 0, out var fullOff, out var fullEnd));
        Assert.Equal(total, fullOff);
        Assert.True(fullEnd);

        Assert.True(LargeFileWindowReader.TryParseJumpTarget("64 MiB", total, 0, out var mibOff, out var mibEnd));
        Assert.Equal(64L * 1024 * 1024, mibOff);
        Assert.False(mibEnd);

        Assert.True(LargeFileWindowReader.TryParseJumpTarget("512KB", total, 0, out var kbOff, out var kbEnd));
        Assert.Equal(512L * 1024, kbOff);
        Assert.False(kbEnd);

        Assert.True(LargeFileWindowReader.TryParseJumpTarget("1048576", total, 0, out var rawOff, out var rawEnd));
        Assert.Equal(1048576L, rawOff);
        Assert.False(rawEnd);

        Assert.False(LargeFileWindowReader.TryParseJumpTarget("", total, 0, out _, out _));
        Assert.False(LargeFileWindowReader.TryParseJumpTarget("not-a-number", total, 0, out _, out _));
        Assert.False(LargeFileWindowReader.TryParseJumpTarget("150%", total, 0, out _, out _));
        Assert.False(LargeFileWindowReader.TryParseJumpTarget("-10%", total, 0, out _, out _));
    }

    [Fact]
    public async Task InspectAndReadAsync_Over32MiBBinaryFileWithNulBytes_StillDetectedAsBinary()
    {
        var files = new LocalTextFiles();

        // 1. > 32 MiB binary file with NUL bytes inside the first 8 KiB probe
        var hugeBinPath = PathIn("huge-elf.bin");
        using (var fs = new FileStream(hugeBinPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            byte[] header = [0x7F, 0x45, 0x4C, 0x46, 0x02, 0x01, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00];
            fs.Write(header);
            fs.SetLength(LocalTextFiles.MaxLargeReadOnlyBytes + 4L * 1024 * 1024);
        }

        var binPayload = await files.InspectAndReadAsync(hugeBinPath);
        var bin = Assert.IsType<BinaryPayload>(binPayload);
        Assert.Equal(BinaryPayloadKind.Binary, bin.Kind);
        Assert.Equal(LocalTextFiles.MaxLargeReadOnlyBytes + 4L * 1024 * 1024, bin.ByteLength);
        Assert.Equal("This file is binary and cannot be displayed in the text editor.", bin.Reason);

        // 2. > 32 MiB UTF-32 LE BOM file is also rejected as binary
        var hugeUtf32Path = PathIn("huge-utf32.txt");
        using (var fs = new FileStream(hugeUtf32Path, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(Encoding.UTF32.Preamble);
            fs.Write("A\0\0\0"u8);
            fs.SetLength(LocalTextFiles.MaxLargeReadOnlyBytes + 1024);
        }

        var utf32Payload = await files.InspectAndReadAsync(hugeUtf32Path);
        var utf32Bin = Assert.IsType<BinaryPayload>(utf32Payload);
        Assert.Equal(BinaryPayloadKind.Binary, utf32Bin.Kind);
    }

    [Fact]
    public Task Workbench_Opens40MiBJsonlWithChunkNavigationBar_AndRendersBinaryAndOversizeAccurately() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("issue75-desktop");
            var readmePath = WriteFile(wsDir, "README.md", "# Issue 75\n");

            // Create a 40 MiB JSONL file with CJK + emoji records.
            var hugeJsonlPath = Path.Combine(wsDir, "349c12e3-719a-4c15-afe4-194ff678a48e.jsonl");
            const long targetBytes = 40L * 1024 * 1024;
            int totalRecords = WriteLargeJsonlFile(hugeJsonlPath, targetBytes);
            long totalFileBytes = new FileInfo(hugeJsonlPath).Length;
            Assert.True(totalFileBytes > LocalTextFiles.MaxLargeReadOnlyBytes);

            // Create a > 32 MiB binary file (with NUL bytes in header).
            var hugeBinPath = Path.Combine(wsDir, "archive-40mb.bin");
            using (var fs = new FileStream(hugeBinPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write([0x50, 0x4B, 0x03, 0x04, 0x00, 0x00, 0xFF, 0xFE]);
                fs.SetLength(LocalTextFiles.MaxLargeReadOnlyBytes + 2L * 1024 * 1024);
            }

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateShell(readmePath, profileDir);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);

            // 1. Open 40 MiB .jsonl -> MUST open in chunked read-only CodeEditor, NEVER binary placeholder!
            shell.OpenDocumentWithLifecycleOnUi(hugeJsonlPath);
            await ui.WaitUntilAsync(
                host,
                () => shell.ActiveDocument?.Name == "349c12e3-719a-4c15-afe4-194ff678a48e.jsonl" &&
                      host.FindAllBySlot("large-file-readonly-banner").Count == 1,
                timeoutMs: 10_000);

            Assert.Empty(host.FindAllBySlot("binary-file-placeholder"));
            Assert.NotNull(shell.ActiveEditor);
            Assert.True(shell.ActiveDocument!.IsLargeFileReadOnly);
            Assert.True(shell.ActiveEditor!.IsReadOnly);
            Assert.False(shell.ActiveEditor.ShowMinimap);
            Assert.False(shell.ActiveEditor.WordWrap);

            // Verify syntax highlighting & LSP are disabled (language stays plaintext even after mount/reconcile).
            var activeTab = shell.ActiveTab!;
            Assert.Equal("plaintext", activeTab.Language);

            var banner = Assert.Single(host.FindAllBySlot("large-file-readonly-banner"));
            Assert.Equal("true", banner.GetAttribute("data-chunked"));
            Assert.Equal("0", banner.GetAttribute("data-start-offset"));
            Assert.Equal(totalFileBytes.ToString(CultureInfo.InvariantCulture), banner.GetAttribute("data-total-bytes"));
            Assert.Single(host.FindAllBySlot("large-file-nav-start"));
            Assert.Single(host.FindAllBySlot("large-file-nav-prev"));
            Assert.Single(host.FindAllBySlot("large-file-nav-next"));
            Assert.Single(host.FindAllBySlot("large-file-nav-end"));
            Assert.Single(host.FindAllBySlot("large-file-jump-input"));
            Assert.Single(host.FindAllBySlot("large-file-nav-jump"));

            var initialState = shell.GetLargeFileWindowStateForTabOnUi(activeTab);
            Assert.NotNull(initialState);
            Assert.Equal(0, initialState!.Window.StartOffset);
            Assert.True(initialState.Window.ByteLength <= LargeFileWindowReader.DefaultWindowBytes);
            Assert.StartsWith("{\"idx\":0,", shell.ActiveDocument.Text, StringComparison.Ordinal);
            Assert.DoesNotContain('\uFFFD', shell.ActiveDocument.Text);
            int gen0 = activeTab.Session.BufferGeneration;

            // 2. Click the UI Next button -> buffer swaps cleanly (BufferGeneration increments), offset advances.
            var nextBtn = Assert.Single(host.FindAllBySlot("large-file-nav-next"));
            host.Click(nextBtn);
            await ui.WaitUntilAsync(
                host,
                () => shell.GetLargeFileWindowStateForTabOnUi(activeTab) is { IsLoading: false } st &&
                      st.Window.StartOffset == initialState.Window.EndOffset,
                timeoutMs: 8000);
            await ui.DrainUiAsync(host, shell);

            var secondState = shell.GetLargeFileWindowStateForTabOnUi(activeTab)!;
            Assert.Equal(initialState.Window.EndOffset, secondState.Window.StartOffset);
            Assert.True(secondState.Window.HasPrevious);
            Assert.True(secondState.Window.HasNext);
            Assert.True(activeTab.Session.BufferGeneration > gen0);
            Assert.DoesNotContain('\uFFFD', shell.ActiveDocument.Text);
            Assert.DoesNotContain("{\"idx\":0,", shell.ActiveDocument.Text, StringComparison.Ordinal);

            // 3. Click the UI Previous button -> returns to byte 0 cleanly.
            var prevBtn = Assert.Single(host.FindAllBySlot("large-file-nav-prev"));
            host.Click(prevBtn);
            await ui.WaitUntilAsync(
                host,
                () => shell.GetLargeFileWindowStateForTabOnUi(activeTab) is { IsLoading: false } st &&
                      st.Window.StartOffset == 0,
                timeoutMs: 8000);
            await ui.DrainUiAsync(host, shell);

            var backState = shell.GetLargeFileWindowStateForTabOnUi(activeTab)!;
            Assert.Equal(0, backState.Window.StartOffset);
            Assert.StartsWith("{\"idx\":0,", shell.ActiveDocument.Text, StringComparison.Ordinal);

            // 4. Click the UI End button -> loads final chunk containing the last JSONL record.
            var endBtn = Assert.Single(host.FindAllBySlot("large-file-nav-end"));
            host.Click(endBtn);
            await ui.WaitUntilAsync(
                host,
                () => shell.GetLargeFileWindowStateForTabOnUi(activeTab) is { IsLoading: false } st &&
                      st.Window.EndOffset == totalFileBytes,
                timeoutMs: 8000);
            await ui.DrainUiAsync(host, shell);

            var endState = shell.GetLargeFileWindowStateForTabOnUi(activeTab)!;
            Assert.Equal(totalFileBytes, endState.Window.EndOffset);
            Assert.False(endState.Window.HasNext);
            Assert.Contains($"\"idx\":{totalRecords - 1},", shell.ActiveDocument.Text, StringComparison.Ordinal);
            Assert.DoesNotContain('\uFFFD', shell.ActiveDocument.Text);

            // 5. Jump to 50% -> lands near midpoint cleanly, then click UI Start button to return to 0.
            bool jumpOk = await ui.PumpWhileWaitingAsync(host, shell.NavigateLargeFileJumpInputAsync(activeTab, "50%"), timeoutMs: 8000);
            Assert.True(jumpOk);
            await ui.DrainUiAsync(host, shell);

            var midState = shell.GetLargeFileWindowStateForTabOnUi(activeTab)!;
            long expectedMid = totalFileBytes / 2;
            Assert.InRange(midState.Window.StartOffset, expectedMid - 8, expectedMid + 8);
            Assert.DoesNotContain('\uFFFD', shell.ActiveDocument.Text);

            var startBtn = Assert.Single(host.FindAllBySlot("large-file-nav-start"));
            host.Click(startBtn);
            await ui.WaitUntilAsync(
                host,
                () => shell.GetLargeFileWindowStateForTabOnUi(activeTab) is { IsLoading: false } st &&
                      st.Window.StartOffset == 0,
                timeoutMs: 8000);

            // 6. Open > 32 MiB binary file -> shows binary placeholder with binary reason.
            shell.OpenDocumentWithLifecycleOnUi(hugeBinPath);
            await ui.WaitUntilAsync(
                host,
                () => shell.ActiveDocument?.Name == "archive-40mb.bin" &&
                      host.FindAllBySlot("binary-file-placeholder").Count == 1,
                timeoutMs: 8000);
            var binReasonEl = Assert.Single(host.FindAllBySlot("binary-file-reason"));
            Assert.Equal("此文件为二进制文件，无法在文本编辑器中显示。", CollectText(binReasonEl).Trim());

            // Close binary tab before testing synthetic Oversize placeholder so only one placeholder is mounted.
            _ = shell.CloseTabCore(shell.ActiveTab!, discard: true);
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("binary-file-placeholder").Count == 0, timeoutMs: 4000);

            // 7. Verify BinaryPayloadKind.Oversize (if ever dispatched) renders the Oversize notice, NOT binary!
            var syntheticOversizePath = Path.Combine(wsDir, "oversize-synthetic.log");
            var oversizeUri = new Uri(syntheticOversizePath);
            shell.ApplyInspectedFilePayloadOnUi(
                syntheticOversizePath,
                oversizeUri,
                new BinaryPayload(syntheticOversizePath, 216_907_776, "oversize", BinaryPayloadKind.Oversize),
                activeTab.Group,
                openAsPreview: false);
            await ui.WaitUntilAsync(
                host,
                () => shell.ActiveDocument?.Name == "oversize-synthetic.log" &&
                      host.FindAllBySlot("binary-file-reason").Count == 1,
                timeoutMs: 4000);
            var oversizeReasonEl = Assert.Single(host.FindAllBySlot("binary-file-reason"));
            Assert.Equal("文件超过 32 MiB，暂不支持直接预览。", CollectText(oversizeReasonEl).Trim());
            Assert.DoesNotContain("二进制", CollectText(oversizeReasonEl), StringComparison.Ordinal);

            await shell.DisposeAsync();
        });

    private static int WriteLargeJsonlFile(string path, long minBytes)
    {
        // Repeated payload with ASCII JSON + 3-byte CJK + 4-byte emoji (~200 bytes/line) so writing 40 MiB takes <150ms.
        const string suffix = ",\"role\":\"assistant\",\"msg\":\"大文件测试数据 JSONL payload 🚀🔥 — 0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef\"}\n";
        long written = 0;
        int idx = 0;

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 128 * 1024);
        using var writer = new StreamWriter(fs, Utf8NoBom, bufferSize: 128 * 1024);
        while (written < minBytes)
        {
            string line = string.Create(CultureInfo.InvariantCulture, $"{{\"idx\":{idx}{suffix}");
            writer.Write(line);
            written += Utf8NoBom.GetByteCount(line);
            idx++;
        }
        writer.Flush();
        return idx;
    }

    private string PathIn(string rel)
    {
        var full = Path.Combine(tempRoot.FullName, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        return full;
    }

    private static Workbench CreateShell(string initialPath, string profileDir) =>
        new(new WorkbenchOptions
        {
            DisplayLocaleOverride = "zh-CN",
            InitialPath = initialPath,
            ProfileDirectory = profileDir,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            IsWorkspaceTrusted = true,
        });

    private (string ProfileDir, string WorkspaceDir) CreateWorkspace(string name)
    {
        var baseDir = Path.Combine(tempRoot.FullName, name);
        var profileDir = Path.Combine(baseDir, "profile");
        var wsDir = Path.Combine(baseDir, "workspace");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsDir);
        return (profileDir, wsDir);
    }

    private static string WriteFile(string root, string relPath, string content)
    {
        var full = Path.Combine(root, relPath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, Utf8NoBom);
        return full;
    }

    private static string CollectText(Element element)
    {
        var sb = new StringBuilder();
        Walk(element, sb);
        return sb.ToString();

        static void Walk(Element el, StringBuilder acc)
        {
            if (el is TextElement te && !string.IsNullOrEmpty(te.Content))
                acc.Append(te.Content);
            for (int i = 0; i < el.Children.Count; i++)
                Walk(el.Children[i], acc);
        }
    }

    private static Task RunOnSingleUiThreadAsync(Func<SingleUiThreadContext, Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var queue = new BlockingCollection<Action>();
            var syncContext = new QueuedSyncContext(queue);
            var dispatcher = new QueueDispatcher(queue, Thread.CurrentThread.ManagedThreadId);
            var prevSync = SynchronizationContext.Current;
            var prevDispatcher = Reactive.CurrentThreadDispatcher;
            SynchronizationContext.SetSynchronizationContext(syncContext);
            Reactive.CurrentThreadDispatcher = dispatcher;
            var ctx = new SingleUiThreadContext(queue);

            try
            {
                var task = body(ctx);
                while (!task.IsCompleted)
                {
                    if (queue.TryTake(out var work, 10))
                        work();
                }
                task.GetAwaiter().GetResult();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
            finally
            {
                while (queue.TryTake(out var leftover))
                    try { leftover(); } catch { }
                Reactive.CurrentThreadDispatcher = prevDispatcher;
                SynchronizationContext.SetSynchronizationContext(prevSync);
            }
        })
        {
            IsBackground = true,
            Name = "Issue75LargeFileUiThread",
        };
        thread.Start();
        return tcs.Task;
    }

    private sealed class QueuedSyncContext(BlockingCollection<Action> queue) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => queue.Add(() => d(state));
        public override void Send(SendOrPostCallback d, object? state) => d(state);
    }

    private sealed class QueueDispatcher(BlockingCollection<Action> queue, int threadId) : IDispatcher
    {
        public bool CheckAccess() => Environment.CurrentManagedThreadId == threadId;
        public void Post(Action action) => queue.Add(action);
        public void PostDelayed(Action action, TimeSpan delay)
        {
            _ = Task.Delay(delay).ContinueWith(_ =>
            {
                try { queue.Add(action); } catch { }
            }, TaskScheduler.Default);
        }
    }

    private sealed class SingleUiThreadContext(BlockingCollection<Action> queue)
    {
        public void Pump(ArcTestHost host, int maxItems = 64)
        {
            int count = 0;
            while (count++ < maxItems && queue.TryTake(out var action))
                action();
            host.Frame();
        }

        public async Task DrainUiAsync(ArcTestHost host, Workbench shell, int frames = 4)
        {
            for (int i = 0; i < frames; i++)
            {
                Pump(host);
                await Task.Delay(10);
            }
            Pump(host);
            _ = shell.TabCount;
        }

        public async Task WaitUntilAsync(ArcTestHost host, Func<bool> predicate, int timeoutMs = 4000)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                Pump(host);
                if (predicate())
                    return;
                await Task.Delay(15);
            }
            Pump(host);
            Assert.True(predicate(), $"Timed out after {timeoutMs}ms waiting for condition.");
        }

        public async Task<T> PumpWhileWaitingAsync<T>(ArcTestHost host, Task<T> task, int timeoutMs = 6000)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            while (!task.IsCompleted && Environment.TickCount64 < deadline)
            {
                Pump(host);
                await Task.Delay(10);
            }
            Pump(host);
            return await task;
        }
    }

    public void Dispose()
    {
        try
        {
            if (tempRoot.Exists)
                tempRoot.Delete(recursive: true);
        }
        catch { }
    }
}

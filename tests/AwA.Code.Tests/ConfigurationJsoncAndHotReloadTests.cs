using System.Text;
using System.Text.Json;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Foundation;

namespace AwA.Code.Tests;

public sealed class ConfigurationJsoncAndHotReloadTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-jsonc-hotreload-");
    private string PathIn(params string[] parts) => Path.Combine([tempRoot.FullName, .. parts]);

    [Fact]
    public void JsoncParserHandlesCommentsTrailingCommasBomStringsAndLocations()
    {
        const string jsonc = "\uFEFF" + """
            // top line comment
            {
              /* multi-line
                 block comment */
              "editor.tabSize": 2,
              "url": "https://example.com/a//b /* not a comment */ \"quoted\"",
              "arr": [
                1, // inline comment
                2, /* trailing comma next */
              ],
            }
            """;

        var parsed = JsoncParser.ParseObject(jsonc, "src:settings");
        Assert.True(parsed.Succeeded);
        Assert.False(parsed.IsEmpty);
        Assert.Empty(parsed.Diagnostics);
        Assert.True(parsed.Comments.Count >= 4);
        Assert.True(parsed.RootElement.HasValue);

        var root = parsed.RootElement.Value;
        Assert.Equal(2, root.GetProperty("editor.tabSize").GetInt32());
        Assert.Equal("https://example.com/a//b /* not a comment */ \"quoted\"", root.GetProperty("url").GetString());
        Assert.Equal(2, root.GetProperty("arr").GetArrayLength());

        Assert.True(parsed.TopLevelPropertyLocations.TryGetValue("editor.tabSize", out var tabSizeLoc));
        Assert.Equal(5, tabSizeLoc.Line);
    }

    [Fact]
    public void JsoncParserSupportsArrayRootForKeybindingsAndEmptyCommentOnlyFiles()
    {
        const string keybindingsJsonc = """
            // User keybindings
            [
              { "key": "f9", "command": "sortLines.sortLines", "when": "editorTextFocus", },
              /* second binding */
              { "key": "ctrl+k ctrl+s", "command": "-workbench.action.openGlobalKeybindings" },
            ]
            """;

        var arrayResult = JsoncParser.ParseArray(keybindingsJsonc, "src:keybindings");
        Assert.True(arrayResult.Succeeded);
        Assert.False(arrayResult.IsEmpty);
        Assert.NotNull(arrayResult.RootElement);
        Assert.Equal(2, arrayResult.RootElement!.Value.GetArrayLength());
        Assert.Equal(2, arrayResult.TopLevelArrayElementLocations.Count);
        Assert.Equal(3, arrayResult.TopLevelArrayElementLocations[0].Line);
        Assert.Equal(5, arrayResult.TopLevelArrayElementLocations[1].Line);

        var commentOnly = JsoncParser.ParseObject("  // only comments\n  /* nothing here */\n");
        Assert.True(commentOnly.Succeeded);
        Assert.True(commentOnly.IsEmpty);
        Assert.Null(commentOnly.RootElement);
        Assert.Equal(2, commentOnly.Comments.Count);
    }

    [Fact]
    public void JsoncParserReportsExactLocationsAndNeverLeaksRawSourceText()
    {
        const string secretMarker = "SUPER_SECRET_TOKEN_XYZ_98765";

        // 1. Unterminated block comment
        var unterminatedComment = JsoncParser.Parse("{\n  /* " + secretMarker + "\n  \"a\": 1\n}", "path:anon1");
        Assert.False(unterminatedComment.Succeeded);
        var d1 = Assert.Single(unterminatedComment.Diagnostics);
        Assert.Equal(JsoncErrorCode.UnterminatedBlockComment, d1.Code);
        Assert.Equal(2, d1.Line);
        Assert.DoesNotContain(secretMarker, d1.ToString(), StringComparison.Ordinal);

        // 2. Unterminated string
        var unterminatedStr = JsoncParser.Parse("{\n  \"k\": \"" + secretMarker + "\n}", "path:anon2");
        Assert.False(unterminatedStr.Succeeded);
        var d2 = Assert.Single(unterminatedStr.Diagnostics);
        Assert.Equal(JsoncErrorCode.UnterminatedString, d2.Code);
        Assert.Equal(2, d2.Line);
        Assert.DoesNotContain(secretMarker, d2.ToString(), StringComparison.Ordinal);

        // 3. Invalid double comma (must NOT be silently stripped as trailing comma)
        var doubleComma = JsoncParser.Parse("[\n  1,,\n  2\n]", "path:anon3");
        Assert.False(doubleComma.Succeeded);
        var d3 = Assert.Single(doubleComma.Diagnostics);
        Assert.Equal(JsoncErrorCode.SyntaxError, d3.Code);
        Assert.Equal(2, d3.Line);

        // 4. Leading comma inside array
        var leadingComma = JsoncParser.Parse("[, 1]", "path:anon4");
        Assert.False(leadingComma.Succeeded);
        Assert.Equal(JsoncErrorCode.SyntaxError, Assert.Single(leadingComma.Diagnostics).Code);

        // 5. Wrong root kind
        var wrongRoot = JsoncParser.ParseObject("[1, 2, 3]", "path:anon5");
        Assert.False(wrongRoot.Succeeded);
        Assert.Equal(JsoncErrorCode.UnexpectedRootKind, Assert.Single(wrongRoot.Diagnostics).Code);

        // 6. Invalid UTF-8 bytes
        var invalidUtf8 = JsoncParser.ParseBytes([0xFF, 0xFE, 0xFD], "path:anon6");
        Assert.False(invalidUtf8.Succeeded);
        Assert.Equal(JsoncErrorCode.InvalidUtf8, Assert.Single(invalidUtf8.Diagnostics).Code);
    }

    [Fact]
    public async Task HotReloadChannelHandlesMissingParentCreateAtomicRenameSyntaxErrorDeleteAndRecreate()
    {
        var profileDir = PathIn("uncreated-profile");
        var keybindingsPath = Path.Combine(profileDir, "keybindings.json");
        var sink = new InMemoryDiagnosticSink();

        await using var channel = new FileHotReloadChannel<IReadOnlyList<string>>(
            keybindingsPath,
            emptySnapshot: [],
            parser: content =>
            {
                var parsed = JsoncParser.ParseBytes(content.Utf8Bytes!, content.AnonymousSourceId);
                if (!parsed.Succeeded)
                    return FileParseResult<IReadOnlyList<string>>.Failed(parsed.Diagnostics, "JsoncSyntaxError");
                if (parsed.IsEmpty)
                    return FileParseResult<IReadOnlyList<string>>.Ok([]);
                if (parsed.RootElement is not { ValueKind: JsonValueKind.Array } arr)
                {
                    return FileParseResult<IReadOnlyList<string>>.Failed(
                        [new JsoncDiagnostic(JsoncErrorCode.UnexpectedRootKind, 1, 1, 0, 1, content.AnonymousSourceId)],
                        "UnexpectedRootKind");
                }

                var cmds = new List<string>();
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object &&
                        item.TryGetProperty("command", out var cmd) &&
                        cmd.ValueKind == JsonValueKind.String)
                    {
                        cmds.Add(cmd.GetString()!);
                    }
                }
                return FileParseResult<IReadOnlyList<string>>.Ok(cmds);
            },
            options: new ReliableFileWatcherOptions
            {
                DebounceDelay = TimeSpan.FromMilliseconds(35),
                Diagnostics = sink,
            });

        // 1. Startup with missing parent directory MUST NOT create the directory or file!
        var initial = await channel.LoadAsync(startWatching: true);
        Assert.IsType<FileReloadApplied<IReadOnlyList<string>>>(initial);
        Assert.False(Directory.Exists(profileDir));
        Assert.Empty(channel.CurrentSnapshot);
        Assert.Empty(channel.CurrentDiagnostics);

        // 2. Create parent directory and write initial JSONC keybindings file.
        Directory.CreateDirectory(profileDir);
        await File.WriteAllTextAsync(
            keybindingsPath,
            "// initial\n[{\"key\":\"f9\",\"command\":\"cmd.first\",},]",
            new UTF8Encoding(false));

        await WaitUntilAsync(() => channel.CurrentSnapshot.SequenceEqual(["cmd.first"]));
        Assert.Empty(channel.CurrentDiagnostics);

        // 3. Atomic rename/replace (write tmp + File.Move overwrite).
        var tmpPath = Path.Combine(profileDir, "keybindings.json.tmp");
        await File.WriteAllTextAsync(
            tmpPath,
            "[{\"key\":\"f10\",\"command\":\"cmd.second\"}]",
            new UTF8Encoding(false));
        File.Move(tmpPath, keybindingsPath, overwrite: true);

        await WaitUntilAsync(() => channel.CurrentSnapshot.SequenceEqual(["cmd.second"]));
        Assert.Empty(channel.CurrentDiagnostics);

        // 4. Write broken syntax with secret string -> retains ["cmd.second"] and reports sanitized diagnostics.
        const string secret = "PRIVATE_KEYBINDING_SECRET_42";
        await File.WriteAllTextAsync(
            keybindingsPath,
            "[\n  { \"command\": \"" + secret + "\" BROKEN \n]",
            new UTF8Encoding(false));

        await WaitUntilAsync(() => channel.CurrentDiagnostics.Count > 0);
        Assert.Equal(["cmd.second"], channel.CurrentSnapshot);
        Assert.All(channel.CurrentDiagnostics, d =>
        {
            Assert.True(d.Line >= 1);
            Assert.DoesNotContain(secret, d.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(profileDir, d.ToString(), StringComparison.Ordinal);
        });
        Assert.All(sink.Snapshot(), entry =>
        {
            Assert.DoesNotContain(secret, entry.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(profileDir, entry.ToString(), StringComparison.Ordinal);
        });

        // 5. Delete file -> resets cleanly to empty and clears stale syntax diagnostics.
        File.Delete(keybindingsPath);
        await WaitUntilAsync(() => channel.CurrentSnapshot.Count == 0 && channel.CurrentDiagnostics.Count == 0);

        // 6. Recreate file -> reloads cleanly again.
        await File.WriteAllTextAsync(
            keybindingsPath,
            "[{\"key\":\"f8\",\"command\":\"cmd.recreated\"}]",
            new UTF8Encoding(false));
        await WaitUntilAsync(() => channel.CurrentSnapshot.SequenceEqual(["cmd.recreated"]));

        // 7. DisposeAsync stops watching cleanly; post-dispose edits do not mutate snapshot.
        await channel.DisposeAsync();
        await channel.DisposeAsync(); // idempotent
        await File.WriteAllTextAsync(
            keybindingsPath,
            "[{\"key\":\"f7\",\"command\":\"cmd.afterDispose\"}]",
            new UTF8Encoding(false));
        await Task.Delay(120);
        Assert.Equal(["cmd.recreated"], channel.CurrentSnapshot);
    }

    [Fact]
    public async Task HotReloadChannelDebouncesRapidBurstsAndConvergesToFinalGeneration()
    {
        var dir = PathIn("burst");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "settings.json");
        int parseCount = 0;

        await using var channel = new FileHotReloadChannel<int>(
            path,
            emptySnapshot: 0,
            parser: content =>
            {
                Interlocked.Increment(ref parseCount);
                var parsed = JsoncParser.ParseBytes(content.Utf8Bytes!, content.AnonymousSourceId);
                if (!parsed.Succeeded || parsed.RootElement is null)
                    return FileParseResult<int>.Failed(parsed.Diagnostics);
                return FileParseResult<int>.Ok(parsed.RootElement.Value.GetProperty("n").GetInt32());
            },
            options: new ReliableFileWatcherOptions
            {
                DebounceDelay = TimeSpan.FromMilliseconds(60),
            });

        await channel.LoadAsync(startWatching: true);

        const int totalWrites = 15;
        for (int i = 1; i <= totalWrites; i++)
        {
            var tmp = Path.Combine(dir, $"settings.{i}.tmp");
            await File.WriteAllTextAsync(tmp, $"{{\"n\": {i}}}", new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
        }

        await WaitUntilAsync(() => channel.CurrentSnapshot == totalWrites);
        Assert.Equal(totalWrites, channel.CurrentSnapshot);
        Assert.True(Volatile.Read(ref parseCount) < totalWrites, $"Expected debounced reloads (< {totalWrites}), got {parseCount}.");
    }

    [Fact]
    public async Task ReliableFileWatcherCancelsOlderInFlightReloadWhenNewerGenerationArrives()
    {
        var dir = PathIn("gen-cancel");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "settings.json");
        await File.WriteAllTextAsync(path, "{\"v\": 1}", new UTF8Encoding(false));

        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var committed = new List<string>();
        var gate = new Lock();

        await using var watcher = new ReliableFileWatcher(
            path,
            async (snapshot, ct) =>
            {
                var text = snapshot.Utf8Bytes is null ? "" : Encoding.UTF8.GetString(snapshot.Utf8Bytes);
                if (text.Contains("\"v\": 1", StringComparison.Ordinal))
                {
                    firstEntered.TrySetResult();
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(10), ct);
                    }
                    catch (OperationCanceledException)
                    {
                        firstCancelled.TrySetResult();
                        throw;
                    }
                }

                lock (gate)
                    committed.Add(text);
            },
            new ReliableFileWatcherOptions { DebounceDelay = TimeSpan.FromMilliseconds(25) });

        var firstReload = watcher.TriggerImmediateReloadAsync().AsTask();
        await firstEntered.Task;

        // Trigger a newer generation while generation 1 is blocked inside its async handler.
        await File.WriteAllTextAsync(path, "{\"v\": 2}", new UTF8Encoding(false));
        watcher.ScheduleReload(FileReloadReason.FileChanged);

        await firstCancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await firstReload;

        await WaitUntilAsync(() =>
        {
            lock (gate)
                return committed.Count == 1 && committed[0].Contains("\"v\": 2", StringComparison.Ordinal);
        });
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (predicate())
                return;
            await Task.Delay(25);
        }

        Assert.True(predicate(), $"Condition did not become true within {timeoutMs}ms.");
    }

    public void Dispose()
    {
        try { tempRoot.Delete(true); }
        catch { }
    }
}

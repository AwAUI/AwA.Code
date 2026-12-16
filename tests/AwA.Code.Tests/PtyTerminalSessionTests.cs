using System.Diagnostics;
using System.Text;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Terminal;

namespace AwA.Code.Tests;

public sealed class PtyTerminalSessionTests : IDisposable
{
    private readonly string tempDir;

    public PtyTerminalSessionTests()
    {
        tempDir = Path.Combine(Path.GetTempPath(), $"awa-pty-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
        catch (Exception)
        {
        }
    }

    [UnixPtyFact]
    public async Task UnixPty_RealKernelTty_Utf8Chinese_WorkingDirectory_AndDefaultEnv()
    {
        if (!TerminalSessionFactory.IsNativePtySupported)
            return;

        var diagnostics = new InMemoryDiagnosticSink();
        var factory = new TerminalSessionFactory(diagnostics);
        Assert.True(factory.IsPtySupported);

        await using var session = factory.Create(new TerminalSessionOptions
        {
            ShellPath = "/bin/sh",
            Args = ["-i"],
            WorkingDirectory = tempDir,
            InitialColumns = 90,
            InitialRows = 28,
            Environment = new Dictionary<string, string>
            {
                ["AWA_CUSTOM_MARKER"] = "phase3-pty-ok",
            },
        });

        Assert.True(session.IsPty);
        Assert.Equal(TerminalSessionState.Created, session.State);
        Assert.Null(session.ProcessId);
        Assert.Null(session.ExitCode);
        Assert.Equal(90, session.Columns);
        Assert.Equal(28, session.Rows);

        var capture = new OutputCapture(session);
        await session.StartAsync();

        Assert.Equal(TerminalSessionState.Running, session.State);
        Assert.NotNull(session.ProcessId);
        Assert.True(session.ProcessId.Value > 0);

        // 1. Prove stdin is a genuine OS kernel TTY (not a plain pipe).
        await session.WriteAsync("test -t 0 && printf 'IS_TTY_%s\\n' YES\n");
        Assert.True(await capture.WaitForTextAsync("IS_TTY_YES", TimeSpan.FromSeconds(5)), capture.Snapshot());

        // 2. Verify UTF-8 Chinese input & echo roundtrip.
        await session.WriteAsync("echo \"你好AwA终端\"\n");
        Assert.True(await capture.WaitForLineAsync("你好AwA终端", TimeSpan.FromSeconds(5)), capture.Snapshot());

        // 3. Verify working directory matches exactly (accounting for macOS /var -> /private/var symlink).
        await session.WriteAsync("pwd -P\n");
        var physicalTempDir = ResolvePhysicalDirectoryPath(tempDir);
        Assert.True(await capture.WaitForTextAsync(physicalTempDir, TimeSpan.FromSeconds(5)), capture.Snapshot());

        // 4. Verify custom environment override and automatic TERM/COLORTERM/LANG population.
        await session.WriteAsync("printf 'ENV=%s|%s|%s|%s\\n' \"$AWA_CUSTOM_MARKER\" \"$TERM\" \"$COLORTERM\" \"$LANG\"\n");
        Assert.True(await capture.WaitForTextAsync("ENV=phase3-pty-ok|", TimeSpan.FromSeconds(5)), capture.Snapshot());
        var snapshot = capture.Snapshot();
        var envLine = ExtractLines(snapshot).FirstOrDefault(l => l.StartsWith("ENV=phase3-pty-ok|", StringComparison.Ordinal));
        Assert.NotNull(envLine);
        var parts = envLine.Split('|');
        Assert.Equal(4, parts.Length);
        Assert.False(string.IsNullOrWhiteSpace(parts[1])); // TERM
        Assert.False(string.IsNullOrWhiteSpace(parts[2])); // COLORTERM
        Assert.False(string.IsNullOrWhiteSpace(parts[3])); // LANG

        // Diagnostics must never leak terminal output or filesystem paths.
        var entries = diagnostics.Snapshot();
        Assert.Contains(entries, e => e.Category == UnixPtyTerminalSession.DiagnosticCategory && e.EventName == "pty.started");
        Assert.DoesNotContain(entries, e =>
            (e.ScopeId?.Contains(tempDir, StringComparison.Ordinal) ?? false) ||
            (e.ErrorKind?.Contains("你好AwA终端", StringComparison.Ordinal) ?? false));
    }

    [UnixPtyFact]
    public async Task UnixPty_Resize_AppliesRealTiocswinsz_AndIgnoresNonPositiveHiddenPanelDimensions()
    {
        if (!TerminalSessionFactory.IsNativePtySupported)
            return;

        await using var session = new UnixPtyTerminalSession(new TerminalSessionOptions
        {
            ShellPath = "/bin/sh",
            Args = ["-i"],
            WorkingDirectory = tempDir,
            InitialColumns = 80,
            InitialRows = 24,
        });

        var capture = new OutputCapture(session);
        await session.StartAsync();

        // Wait until shell is responsive.
        await session.WriteAsync("printf 'READY_%s\\n' ONE\n");
        Assert.True(await capture.WaitForTextAsync("READY_ONE", TimeSpan.FromSeconds(5)), capture.Snapshot());

        // Real TIOCSWINSZ resize to 105 cols x 33 rows -> stty size prints "<rows> <cols>" = "33 105".
        session.Resize(105, 33);
        Assert.Equal(105, session.Columns);
        Assert.Equal(33, session.Rows);

        await session.WriteAsync("stty size\n");
        Assert.True(await capture.WaitForLineAsync("33 105", TimeSpan.FromSeconds(5)), capture.Snapshot());

        // Hidden panel dimensions (<= 0) MUST be ignored and never written to the kernel PTY.
        session.Resize(0, 0);
        session.Resize(-10, 40);
        session.Resize(80, 0);
        session.Resize(-1, -1);
        Assert.Equal(105, session.Columns);
        Assert.Equal(33, session.Rows);

        await session.WriteAsync("printf 'AFTER_ZERO='; stty size\n");
        Assert.True(await capture.WaitForTextAsync("AFTER_ZERO=33 105", TimeSpan.FromSeconds(5)), capture.Snapshot());

        // Out-of-bounds positive dimensions are clamped to [2..500] x [2..200].
        session.Resize(999, 1);
        Assert.Equal(TerminalSessionOptions.MaxColumns, session.Columns);
        Assert.Equal(TerminalSessionOptions.MinRows, session.Rows);

        await session.WriteAsync("printf 'CLAMPED='; stty size\n");
        Assert.True(await capture.WaitForTextAsync("CLAMPED=2 500", TimeSpan.FromSeconds(5)), capture.Snapshot());
    }

    [UnixPtyFact]
    public async Task UnixPty_CtrlC_InterruptsForegroundProcess_AndKeepsShellAlive()
    {
        if (!TerminalSessionFactory.IsNativePtySupported)
            return;

        await using var session = new UnixPtyTerminalSession(new TerminalSessionOptions
        {
            ShellPath = "/bin/bash",
            Args = ["--noprofile", "--norc", "-i"],
            WorkingDirectory = tempDir,
        });

        var capture = new OutputCapture(session);
        await session.StartAsync();

        await session.WriteAsync("printf 'SHELL_%s\\n' READY\n");
        Assert.True(await capture.WaitForTextAsync("SHELL_READY", TimeSpan.FromSeconds(5)), capture.Snapshot());

        // Launch a long foreground sleep and wait until the command begins executing.
        // Use `&&` so SLEEP_COMPLETED only prints if sleep 30 exits 0 (uninterrupted),
        // and print the real exit status (130 = 128 + SIGINT) on interruption.
        await session.WriteAsync("printf 'SLEEP_%s\\n' STARTED; sleep 30 && printf 'SLEEP_%s\\n' COMPLETED || printf 'SLEEP_%s=%d\\n' RC $?\n");
        Assert.True(await capture.WaitForTextAsync("SLEEP_STARTED", TimeSpan.FromSeconds(5)), capture.Snapshot());

        // Give the shell a moment to exec sleep 30 into the foreground process group.
        await Task.Delay(250);

        // Send Ctrl+C (ETX = 0x03) over the PTY master.
        var sw = Stopwatch.StartNew();
        await session.WriteAsync(new byte[] { 0x03 });
        Assert.True(await capture.WaitForTextAsync("SLEEP_RC=", TimeSpan.FromSeconds(5)), capture.Snapshot());

        // Verify the shell survived SIGINT and executes subsequent commands immediately.
        await session.WriteAsync("printf 'POST_SIGINT_%s\\n' ALIVE\n");
        Assert.True(await capture.WaitForTextAsync("POST_SIGINT_ALIVE", TimeSpan.FromSeconds(5)), capture.Snapshot());
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"Ctrl+C did not interrupt sleep 30 promptly (elapsed {sw.Elapsed}).");
        Assert.DoesNotContain("SLEEP_COMPLETED", capture.Snapshot(), StringComparison.Ordinal);
        Assert.Equal(130, ParseIntMarker(capture.Snapshot(), "SLEEP_RC="));
        Assert.Equal(TerminalSessionState.Running, session.State);
    }

    [UnixPtyFact]
    public async Task UnixPty_Exit42_ReportsExactExitCode_DrainsFinalOutput_AndTransitionsToExited()
    {
        if (!TerminalSessionFactory.IsNativePtySupported)
            return;

        await using var session = new UnixPtyTerminalSession(new TerminalSessionOptions
        {
            ShellPath = "/bin/sh",
            Args = ["-i"],
            WorkingDirectory = tempDir,
        });

        var capture = new OutputCapture(session);
        var exitCount = 0;
        var outputSawFinalMarkerBeforeExit = false;
        var exitedTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        session.Exited += code =>
        {
            Interlocked.Increment(ref exitCount);
            outputSawFinalMarkerBeforeExit = capture.Snapshot().Contains("FINAL_OUTPUT_DRAINED", StringComparison.Ordinal);
            exitedTcs.TrySetResult(code);
        };

        await session.StartAsync();
        await session.WriteAsync("printf 'FINAL_%s\\n' OUTPUT_DRAINED; exit 42\n");

        var code = await exitedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(42, code);
        Assert.Equal(42, session.ExitCode);
        Assert.Equal(TerminalSessionState.Exited, session.State);
        Assert.Equal(1, Volatile.Read(ref exitCount));
        Assert.True(outputSawFinalMarkerBeforeExit, $"Final output was not drained before Exited fired.\n{capture.Snapshot()}");
    }

    [UnixPtyFact]
    public async Task UnixPty_DisposeAsync_TerminatesAndReapsProcessGroupWithZeroResidue()
    {
        if (!TerminalSessionFactory.IsNativePtySupported)
            return;

        var session = new UnixPtyTerminalSession(new TerminalSessionOptions
        {
            ShellPath = "/bin/sh",
            Args = ["-i"],
            WorkingDirectory = tempDir,
            GracefulShutdownTimeout = TimeSpan.FromMilliseconds(400),
        });

        var capture = new OutputCapture(session);
        await session.StartAsync();

        var shellPid = session.ProcessId!.Value;
        Assert.True(IsOsProcessPresent(shellPid), $"Expected shell PID {shellPid} to be running.");

        // Start a foreground child subshell that prints its PID and execs a long sleep 60.
        // Split the marker token via %s so command echo cannot trigger a false match.
        await session.WriteAsync("/bin/sh -c 'printf \"FG_CHILD_%s=%d\\n\" \"PID\" \"$$\"; exec sleep 60'\n");
        Assert.True(await capture.WaitForTextAsync("FG_CHILD_PID=", TimeSpan.FromSeconds(5)), capture.Snapshot());

        var fgChildPid = ParseIntMarker(capture.Snapshot(), "FG_CHILD_PID=");
        Assert.True(fgChildPid > 0 && fgChildPid != shellPid, $"Unexpected child PID {fgChildPid} (shell {shellPid}).\n{capture.Snapshot()}");

        // Give exec sleep 60 a brief moment to settle.
        await Task.Delay(150);
        Assert.True(IsOsProcessPresent(fgChildPid), $"Expected foreground child PID {fgChildPid} to be running before dispose.");

        // Dispose directly while long-running foreground child is active.
        await session.DisposeAsync();
        // Idempotent second dispose must succeed without throwing.
        await session.DisposeAsync();

        Assert.Equal(TerminalSessionState.Disposed, session.State);

        // Both the shell PID and its foreground sleep child must be completely gone (not alive and not zombie).
        Assert.True(
            await WaitUntilProcessGoneAsync(shellPid, TimeSpan.FromSeconds(5)),
            $"Shell PID {shellPid} is still present (alive or zombie) after DisposeAsync.");
        Assert.True(
            await WaitUntilProcessGoneAsync(fgChildPid, TimeSpan.FromSeconds(5)),
            $"Foreground child PID {fgChildPid} leaked after DisposeAsync.");
    }

    [UnixPtyFact]
    public async Task UnixPty_KillAsync_TerminatesAndReapsProcess_TransitionsToExited_AndIsIdempotent()
    {
        if (!TerminalSessionFactory.IsNativePtySupported)
            return;

        await using var session = new UnixPtyTerminalSession(new TerminalSessionOptions
        {
            ShellPath = "/bin/sh",
            Args = ["-i"],
            WorkingDirectory = tempDir,
            GracefulShutdownTimeout = TimeSpan.FromMilliseconds(400),
        });

        var exitCount = 0;
        var exitedTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Exited += code =>
        {
            Interlocked.Increment(ref exitCount);
            exitedTcs.TrySetResult(code);
        };

        await session.StartAsync();
        var pid = session.ProcessId!.Value;
        Assert.True(IsOsProcessPresent(pid));

        await session.KillAsync();
        await session.KillAsync(); // idempotent

        var exitCode = await exitedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(exitCode, session.ExitCode);
        Assert.Equal(TerminalSessionState.Exited, session.State);
        Assert.Equal(1, Volatile.Read(ref exitCount));
        Assert.True(await WaitUntilProcessGoneAsync(pid, TimeSpan.FromSeconds(5)), $"PID {pid} still present after KillAsync.");
    }

    [UnixPtyFact]
    public async Task UnixPty_DefaultPlatformShell_AndNonInteractiveCommandArgs_WorkEndToEnd()
    {
        if (!TerminalSessionFactory.IsNativePtySupported)
            return;

        // Verify default platform shell resolution works and starts cleanly in a real PTY.
        var defaultShell = TerminalShellResolver.ResolveDefaultShellPath();
        Assert.True(Path.IsPathFullyQualified(defaultShell));
        Assert.True(File.Exists(defaultShell));

        await using var session = new UnixPtyTerminalSession(new TerminalSessionOptions
        {
            ShellPath = null, // Auto-detect platform shell (e.g., /bin/zsh on macOS)
            Args = ["-c", "test -t 0 && printf 'AUTO_SHELL_TTY=%s\\n' OK; exit 7"],
            WorkingDirectory = tempDir,
        });

        var capture = new OutputCapture(session);
        var exitedTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Exited += code => exitedTcs.TrySetResult(code);

        await session.StartAsync();
        var exitCode = await exitedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(7, exitCode);
        Assert.Equal(7, session.ExitCode);
        Assert.Contains("AUTO_SHELL_TTY=OK", capture.Snapshot(), StringComparison.Ordinal);
    }

    [UnixPtyFact]
    public async Task UnixPty_SerializedWriteQueue_HandlesConcurrentWritesWithoutCorruption()
    {
        if (!TerminalSessionFactory.IsNativePtySupported)
            return;

        await using var session = new UnixPtyTerminalSession(new TerminalSessionOptions
        {
            ShellPath = "/bin/sh",
            Args = ["-i"],
            WorkingDirectory = tempDir,
        });

        var capture = new OutputCapture(session);
        await session.StartAsync();

        // Concurrently submit complete lines from multiple tasks (simulating keyboard + paste + OutputReady).
        var writeTasks = Enumerable.Range(0, 12)
            .Select(i => session.WriteAsync($"printf 'CONCURRENT_MSG_%d\\n' {i}\n").AsTask())
            .ToArray();
        await Task.WhenAll(writeTasks);

        for (int i = 0; i < 12; i++)
        {
            Assert.True(
                await capture.WaitForTextAsync($"CONCURRENT_MSG_{i}", TimeSpan.FromSeconds(5)),
                $"Missing CONCURRENT_MSG_{i}.\n{capture.Snapshot()}");
        }
    }

    [Fact]
    public async Task PipeFallbackSession_ReportsIsPtyFalse_AndRunsNonInteractiveCommandsCleanly()
    {
        var factory = new TerminalSessionFactory();
        await using var session = factory.CreatePipeFallback(new TerminalSessionOptions
        {
            ShellPath = TestShell.Sh,
            Args = ["-c", "test -t 0 && echo IS_TTY_YES || echo IS_TTY_NO; echo \"管道UTF8测试\"; exit 19"],
            WorkingDirectory = tempDir,
        });

        Assert.False(session.IsPty);

        var capture = new OutputCapture(session);
        var exitedTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Exited += code => exitedTcs.TrySetResult(code);

        await session.StartAsync();
        var code = await exitedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(19, code);
        Assert.Equal(19, session.ExitCode);
        Assert.Equal(TerminalSessionState.Exited, session.State);
        Assert.Contains("IS_TTY_NO", capture.Snapshot(), StringComparison.Ordinal);
        Assert.Contains("管道UTF8测试", capture.Snapshot(), StringComparison.Ordinal);

        // Non-positive resize ignored on pipe session too.
        session.Resize(0, 0);
        Assert.Equal(TerminalSessionOptions.DefaultColumns, session.Columns);
        Assert.Equal(TerminalSessionOptions.DefaultRows, session.Rows);
    }

    [Fact]
    public void OptionsValidation_ClampsDimensions_PopulatesDefaultEnv_AndRejectsUnsafeInputs()
    {
        // Dimension clamping boundaries
        Assert.Equal(TerminalSessionOptions.MinColumns, TerminalSessionOptions.ClampColumns(-50));
        Assert.Equal(TerminalSessionOptions.MinColumns, TerminalSessionOptions.ClampColumns(0));
        Assert.Equal(TerminalSessionOptions.MaxColumns, TerminalSessionOptions.ClampColumns(9999));
        Assert.Equal(TerminalSessionOptions.MinRows, TerminalSessionOptions.ClampRows(0));
        Assert.Equal(TerminalSessionOptions.MaxRows, TerminalSessionOptions.ClampRows(9999));

        if (!OperatingSystem.IsWindows() && TerminalSessionFactory.IsNativePtySupported)
        {
            var clampedSession = new UnixPtyTerminalSession(new TerminalSessionOptions
            {
                ShellPath = TestShell.Sh,
                WorkingDirectory = tempDir,
                InitialColumns = 0,
                InitialRows = -3,
            });
            Assert.Equal(TerminalSessionOptions.MinColumns, clampedSession.Columns);
            Assert.Equal(TerminalSessionOptions.MinRows, clampedSession.Rows);
        }

        // Unsafe WorkingDirectory rejection
        Assert.Throws<ArgumentException>(() => TerminalShellResolver.ValidateWorkingDirectory(""));
        Assert.Throws<ArgumentException>(() => TerminalShellResolver.ValidateWorkingDirectory("relative/dir"));
        Assert.Throws<ArgumentException>(() => TerminalShellResolver.ValidateWorkingDirectory(Path.Combine(tempDir, "..")));
        Assert.Throws<ArgumentException>(() => TerminalShellResolver.ValidateWorkingDirectory(tempDir + "\0injected"));
        Assert.Throws<DirectoryNotFoundException>(() =>
            TerminalShellResolver.ValidateWorkingDirectory(Path.Combine(tempDir, "does-not-exist")));

        // Unsafe ShellPath rejection
        Assert.Throws<ArgumentException>(() => TerminalShellResolver.ValidateShellPath("sh"));
        Assert.Throws<ArgumentException>(() => TerminalShellResolver.ValidateShellPath("/bin/../bin/sh"));
        Assert.Throws<ArgumentException>(() => TerminalShellResolver.ValidateShellPath("/bin/sh\0"));
        Assert.Throws<FileNotFoundException>(() => TerminalShellResolver.ValidateShellPath(Path.Combine(tempDir, "no-such-shell")));

        if (!OperatingSystem.IsWindows() && TerminalSessionFactory.IsNativePtySupported)
        {
            var nonExecFile = Path.Combine(tempDir, "not-executable.txt");
            File.WriteAllText(nonExecFile, "hello");
            Assert.Throws<UnauthorizedAccessException>(() => TerminalShellResolver.ValidateShellPath(nonExecFile));
        }

        // Unsafe Args & Environment rejection
        Assert.Throws<ArgumentException>(() => TerminalShellResolver.ValidateArgs(["ok", "bad\0arg"]));
        Assert.Throws<ArgumentException>(() => TerminalShellResolver.BuildEnvironment(new Dictionary<string, string> { ["BAD=NAME"] = "1" }));
        Assert.Throws<ArgumentException>(() => TerminalShellResolver.BuildEnvironment(new Dictionary<string, string> { ["GOOD"] = "bad\0val" }));

        // Default TERM/COLORTERM/LANG population
        var env = TerminalShellResolver.BuildEnvironment(null, tempDir);
        Assert.False(string.IsNullOrWhiteSpace(env["TERM"]));
        Assert.False(string.IsNullOrWhiteSpace(env["COLORTERM"]));
        Assert.False(string.IsNullOrWhiteSpace(env["LANG"]));
        Assert.Equal(tempDir, env["PWD"]);

        // Explicit TERM override is respected
        var customEnv = TerminalShellResolver.BuildEnvironment(new Dictionary<string, string> { ["TERM"] = "vt100" }, tempDir);
        Assert.Equal("vt100", customEnv["TERM"]);
    }

    private sealed class OutputCapture
    {
        private readonly Lock gate = new();
        private readonly MemoryStream bytes = new();
        private readonly SemaphoreSlim updated = new(0, int.MaxValue);

        public OutputCapture(ITerminalSession session)
        {
            session.OutputReceived += chunk =>
            {
                lock (gate)
                {
                    bytes.Write(chunk.Span);
                }

                updated.Release();
            };
        }

        public string Snapshot()
        {
            lock (gate)
                return Encoding.UTF8.GetString(bytes.ToArray());
        }

        public async Task<bool> WaitForTextAsync(string needle, TimeSpan timeout)
        {
            var deadline = Stopwatch.StartNew();
            while (true)
            {
                if (Snapshot().Contains(needle, StringComparison.Ordinal))
                    return true;

                var remaining = timeout - deadline.Elapsed;
                if (remaining <= TimeSpan.Zero)
                    return false;

                await updated.WaitAsync(remaining);
            }
        }

        public async Task<bool> WaitForLineAsync(string expectedTrimmedLine, TimeSpan timeout)
        {
            var deadline = Stopwatch.StartNew();
            while (true)
            {
                foreach (var line in ExtractLines(Snapshot()))
                {
                    if (string.Equals(line, expectedTrimmedLine, StringComparison.Ordinal))
                        return true;
                }

                var remaining = timeout - deadline.Elapsed;
                if (remaining <= TimeSpan.Zero)
                    return false;

                await updated.WaitAsync(remaining);
            }
        }
    }

    private static IEnumerable<string> ExtractLines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n')
            .Select(line => line.Trim());

    private static int ParseIntMarker(string text, string prefix)
    {
        foreach (var line in ExtractLines(text))
        {
            var idx = line.IndexOf(prefix, StringComparison.Ordinal);
            if (idx < 0)
                continue;

            var tail = line[(idx + prefix.Length)..].Trim();
            var digits = new string(tail.TakeWhile(char.IsAsciiDigit).ToArray());
            if (int.TryParse(digits, out var value))
                return value;
        }

        return -1;
    }

    private static string ResolvePhysicalDirectoryPath(string path)
    {
        // On macOS, /var and /tmp are symlinks to /private/var and /private/tmp.
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = "/bin/sh",
            ArgumentList = { "-c", "pwd -P" },
            WorkingDirectory = path,
            UseShellExecute = false,
            RedirectStandardOutput = true,
        })!;
        var output = proc.StandardOutput.ReadToEnd().Trim();
        proc.WaitForExit();
        return string.IsNullOrEmpty(output) ? path : output;
    }

    private static bool IsOsProcessPresent(int pid)
    {
        // Query `ps -o stat= -p <pid>` directly so even a zombie process is caught as still present.
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = "/bin/ps",
            ArgumentList = { "-o", "stat=", "-p", pid.ToString() },
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var stat = proc.StandardOutput.ReadToEnd().Trim();
        proc.WaitForExit();
        return proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(stat);
    }

    private static async Task<bool> WaitUntilProcessGoneAsync(int pid, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (!IsOsProcessPresent(pid))
                return true;

            await Task.Delay(50);
        }

        return !IsOsProcessPresent(pid);
    }
    [Fact]
    public async Task WindowsConPty_NativeSessionReturnsOutputAndExitCode()
    {
        if (!OperatingSystem.IsWindows() || !TerminalSessionFactory.IsNativePtySupported) return;
        var factory = new TerminalSessionFactory();
        await using var session = factory.Create(new TerminalSessionOptions
        {
            ShellPath = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            Args = ["/d", "/q"],
            WorkingDirectory = tempDir,
        });
        Assert.True(session.IsPty);
        var capture = new OutputCapture(session);
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Exited += code => exited.TrySetResult(code);
        await session.StartAsync();
        await session.WriteAsync(TestShell.Print("AWA_CONPTY_", "OK"));
        Assert.True(await capture.WaitForTextAsync("AWA_CONPTY_OK", TimeSpan.FromSeconds(10)), capture.Snapshot());
        await session.WriteAsync("exit 19\r");
        Assert.Equal(19, await exited.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }
}

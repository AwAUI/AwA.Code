using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwA.Code.Core.Debug;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.LanguageServices;

namespace AwA.Code.Tests;

public sealed class DapDebugEngineTests : IDisposable
{
    private const string LocalDebugpyLibsPath =
        "/Users/token/.vscode/extensions/ms-python.debugpy-2026.6.0-darwin-arm64/bundled/libs";

    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-dap-tests-");

    // -------------------------------------------------------------------------
    // 1. Real Official Microsoft debugpy 1.8.20 End-to-End Test
    // -------------------------------------------------------------------------

    [Fact]
    public async Task RealDebugpy_EndToEnd_BreakpointStackVariablesEvaluateStepNextAndCleanExit()
    {
        if (!TryLocateRealDebugpy(out var pythonExecutable, out var debugpyLibsDir))
        {
            // On machines where VS Code's official debugpy extension is not installed, skip gracefully.
            // On the local macOS dev machine where LocalDebugpyLibsPath exists, this branch is never taken.
            if (OperatingSystem.IsMacOS() && Directory.Exists("/Users/token/.vscode/extensions"))
            {
                Assert.Fail(
                    $"Expected real Microsoft debugpy 1.8.20 at '{LocalDebugpyLibsPath}' with python3 on this machine.");
            }
            return;
        }

        Assert.True(File.Exists(pythonExecutable), $"Python executable not found: {pythonExecutable}");
        Assert.True(Directory.Exists(debugpyLibsDir), $"debugpy libs directory not found: {debugpyLibsDir}");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = cts.Token;

        var workspaceDir = Path.Combine(tempRoot.FullName, "py-workspace");
        Directory.CreateDirectory(workspaceDir);

        var scriptPath = Path.Combine(workspaceDir, "calc_demo.py");
        // Line 1: import os
        // Line 2: (blank)
        // Line 3: def calc(x):
        // Line 4:     y = x * 2
        // Line 5:     msg = f"结果={y}"
        // Line 6:     print(msg, flush=True)
        // Line 7:     return y
        // Line 8: (blank)
        // Line 9: if __name__ == "__main__":
        // Line 10:     print(f"DEBUGGEE_PID={os.getpid()}", flush=True)
        // Line 11:     total = calc(21)
        // Line 12:     print(f"完成={total}", flush=True)
        var pythonSource = string.Join('\n',
        [
            "import os",
            "",
            "def calc(x):",
            "    y = x * 2",
            "    msg = f\"结果={y}\"",
            "    print(msg, flush=True)",
            "    return y",
            "",
            "if __name__ == \"__main__\":",
            "    print(f\"DEBUGGEE_PID={os.getpid()}\", flush=True)",
            "    total = calc(21)",
            "    print(f\"完成={total}\", flush=True)",
            "",
        ]);
        await File.WriteAllTextAsync(scriptPath, pythonSource, new UTF8Encoding(false), ct);

        // Parse launch configuration via LaunchJsonParser (JSONC + variable expansion + adapter extension fields).
        const string launchJsonc = """
            {
              // Real debugpy launch configuration with comments and trailing comma
              "version": "0.2.0",
              "configurations": [
                {
                  "name": "Python: Real debugpy E2E",
                  "type": "debugpy",
                  "request": "launch",
                  "program": "${file}",
                  "cwd": "${workspaceFolder}",
                  "console": "internalConsole",
                  "justMyCode": true,
                  "postDebugTask": "cleanup-debugpy-e2e",
                  "env": {
                    "PYTHONUTF8": "1",
                    "AWA_DEMO_TAG": "中文环境",
                  },
                },
              ],
            }
            """;

        var parseResult = LaunchJsonParser.Parse(
            launchJsonc,
            new LaunchJsonVariableContext(
                WorkspaceFolder: workspaceDir,
                ActiveFilePath: scriptPath));

        Assert.True(parseResult.Succeeded, string.Join("; ", parseResult.Diagnostics.Select(d => d.Message)));
        var launchConfig = Assert.Single(parseResult.Configurations);
        Assert.Equal(scriptPath, launchConfig.Program);
        Assert.Equal("internalConsole", launchConfig.Console);
        Assert.True(launchConfig.RawArguments?["justMyCode"]?.GetValue<bool>());

        var breakpoints = new BreakpointStore();
        var addedBp = breakpoints.AddOrUpdateBreakpoint(scriptPath, line: 4);
        Assert.Equal(4, addedBp.Line);

        var diagnostics = new InMemoryDiagnosticSink();
        var stderrLines = new ConcurrentQueue<string>();
        var transport = new StdioProcessDapTransport(
            workspaceRoots: [workspaceDir],
            diagnostics: diagnostics,
            onStderrLine: line => stderrLines.Enqueue(line));

        await using var manager = new DebugSessionManager(breakpoints, transport, diagnostics);

        int postDebugCalls = 0;
        string? lastPostDebugTask = null;

        var adapter = new DapAdapterDescriptor(
            AdapterType: "debugpy",
            Command: pythonExecutable,
            Args: ["-m", "debugpy.adapter"],
            Environment: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["PYTHONPATH"] = debugpyLibsDir,
                ["PYTHONUTF8"] = "1",
            },
            WorkingDirectory: workspaceDir);

        var session = await manager.StartSessionAsync(
            new DebugSessionStartOptions
            {
                Configuration = launchConfig,
                Adapter = adapter,
                IsWorkspaceTrusted = true,
                WorkspaceRoot = workspaceDir,
                InitializationTimeout = TimeSpan.FromSeconds(25),
                RequestTimeout = TimeSpan.FromSeconds(15),
                RunPostDebugTaskAsync = (taskName, _) =>
                {
                    Interlocked.Increment(ref postDebugCalls);
                    lastPostDebugTask = taskName;
                    return Task.CompletedTask;
                },
            },
            ct);

        Assert.NotNull(session.AdapterProcessId);
        int adapterPid = session.AdapterProcessId!.Value;
        Assert.True(session.Capabilities.SupportsConfigurationDoneRequest);
        Assert.True(session.Capabilities.SupportsConditionalBreakpoints);
        Assert.True(session.Capabilities.SupportsTerminateRequest);

        // 1) Wait for real breakpoint hit on line 4 inside calc(21).
        var stop1 = await session.WaitForStoppedAsync(afterPauseGeneration: 0, ct);
        Assert.Equal("breakpoint", stop1.Reason);
        Assert.True(stop1.PauseGeneration >= 1);
        Assert.Equal(DebugSessionState.Stopped, session.State);
        Assert.True(session.IsPaused);

        // Split editors opening via raw path vs file:// URI observe identical verified breakpoint projections.
        var fileUri = new Uri(Path.GetFullPath(scriptPath)).AbsoluteUri;
        var splitA = breakpoints.GetProjectedBreakpointsForFile(scriptPath, session.Id);
        var splitB = breakpoints.GetProjectedBreakpointsForFile(fileUri, session.Id);
        Assert.Single(splitA);
        Assert.Single(splitB);
        Assert.True(splitA[0].IsVerified);
        Assert.Equal(4, splitA[0].VerifiedLine);
        Assert.Equal(splitA[0], splitB[0]);

        // 2) Query real threads.
        var threadsResult = await session.GetThreadsAsync(cancellationToken: ct);
        Assert.False(threadsResult.IsStale);
        Assert.NotNull(threadsResult.Value);
        Assert.NotEmpty(threadsResult.Value!);
        int stoppedThreadId = stop1.ThreadId ?? threadsResult.Value![0].Id;

        // 3) Query real stackTrace and assert top frame is calc at line 4.
        var stack1 = await session.GetStackTraceAsync(stoppedThreadId, cancellationToken: ct);
        Assert.False(stack1.IsStale);
        Assert.NotNull(stack1.Value);
        Assert.NotEmpty(stack1.Value!.StackFrames);
        var topFrame1 = stack1.Value.StackFrames[0];
        Assert.Equal("calc", topFrame1.Name);
        Assert.Equal(4, topFrame1.Line);
        Assert.NotNull(topFrame1.Source?.Path);
        Assert.Equal(
            BreakpointStore.NormalizeSourceKey(scriptPath),
            BreakpointStore.NormalizeSourceKey(topFrame1.Source!.Path!));

        // 4) Query real scopes & variables — inspect local variable x == 21.
        var scopes1 = await session.GetScopesAsync(topFrame1.Id, cancellationToken: ct);
        Assert.False(scopes1.IsStale);
        var localsScope1 = Assert.Single(scopes1.Value!, s =>
            s.Name.Equals("Locals", StringComparison.OrdinalIgnoreCase));
        Assert.True(localsScope1.VariablesReference > 0);

        var vars1 = await session.GetVariablesAsync(localsScope1.VariablesReference, cancellationToken: ct);
        Assert.False(vars1.IsStale);
        var varX = Assert.Single(vars1.Value!, v => v.Name == "x");
        Assert.Equal("21", varX.Value);
        Assert.Equal("int", varX.Type);

        // 5) Real expression evaluation in frame context (x == 21 -> 21 + 100 == 121).
        var eval1 = await session.EvaluateAsync("x + 100", frameId: topFrame1.Id, cancellationToken: ct);
        Assert.False(eval1.IsStale);
        Assert.NotNull(eval1.Value);
        Assert.Equal("121", eval1.Value!.Result);

        // 6) Step over (NextAsync) from line 4 -> line 5; verify y = 42 appears.
        await session.NextAsync(stoppedThreadId, cancellationToken: ct);
        var stop2 = await session.WaitForStoppedAsync(afterPauseGeneration: stop1.PauseGeneration, ct);
        Assert.Equal(stop1.PauseGeneration + 1, stop2.PauseGeneration);

        var stack2 = await session.GetStackTraceAsync(stoppedThreadId, cancellationToken: ct);
        Assert.False(stack2.IsStale);
        var topFrame2 = stack2.Value!.StackFrames[0];
        Assert.Equal("calc", topFrame2.Name);
        Assert.Equal(5, topFrame2.Line);

        var scopes2 = await session.GetScopesAsync(topFrame2.Id, cancellationToken: ct);
        var localsScope2 = Assert.Single(scopes2.Value!, s =>
            s.Name.Equals("Locals", StringComparison.OrdinalIgnoreCase));
        var vars2 = await session.GetVariablesAsync(localsScope2.VariablesReference, cancellationToken: ct);
        Assert.False(vars2.IsStale);
        var varY = Assert.Single(vars2.Value!, v => v.Name == "y");
        Assert.Equal("42", varY.Value);

        // 7) Step over again from line 5 -> line 6; verify multi-byte UTF-8 Chinese variable msg = "结果=42".
        await session.NextAsync(stoppedThreadId, cancellationToken: ct);
        var stop3 = await session.WaitForStoppedAsync(afterPauseGeneration: stop2.PauseGeneration, ct);
        Assert.Equal(stop2.PauseGeneration + 1, stop3.PauseGeneration);

        var stack3 = await session.GetStackTraceAsync(stoppedThreadId, cancellationToken: ct);
        var topFrame3 = stack3.Value!.StackFrames[0];
        Assert.Equal(6, topFrame3.Line);

        var scopes3 = await session.GetScopesAsync(topFrame3.Id, cancellationToken: ct);
        var localsScope3 = Assert.Single(scopes3.Value!, s =>
            s.Name.Equals("Locals", StringComparison.OrdinalIgnoreCase));
        var vars3 = await session.GetVariablesAsync(localsScope3.VariablesReference, cancellationToken: ct);
        var varMsg = Assert.Single(vars3.Value!, v => v.Name == "msg");
        Assert.Contains("结果=42", varMsg.Value, StringComparison.Ordinal);

        var evalUtf8 = await session.EvaluateAsync("f'中文:{msg}'", frameId: topFrame3.Id, cancellationToken: ct);
        Assert.False(evalUtf8.IsStale);
        Assert.Contains("中文:结果=42", evalUtf8.Value!.Result, StringComparison.Ordinal);

        // 8) Continue to completion; verify output, exited(0), terminated, postDebugTask, and zero leaked processes.
        await session.ContinueAsync(stoppedThreadId, cancellationToken: ct);
        await session.WaitForCompletionAsync(ct);

        Assert.True(session.HasExited, $"Expected exited event. Stderr: {string.Join(" | ", stderrLines)}");
        Assert.Equal(0, session.ExitCode);
        Assert.True(session.HasTerminated);
        Assert.Equal(DebugSessionState.Terminated, session.State);
        Assert.Equal(1, Volatile.Read(ref postDebugCalls));
        Assert.Equal("cleanup-debugpy-e2e", lastPostDebugTask);
        Assert.True(session.PostDebugTaskExecuted);

        var combinedOutput = string.Concat(session.OutputLog.Select(o => o.Output));
        Assert.Contains("结果=42", combinedOutput, StringComparison.Ordinal);
        Assert.Contains("完成=42", combinedOutput, StringComparison.Ordinal);
        Assert.Contains("DEBUGGEE_PID=", combinedOutput, StringComparison.Ordinal);

        // Session verification cleared while workspace breakpoint intent remains intact.
        Assert.Empty(breakpoints.GetSessionVerification(session.Id, scriptPath));
        Assert.Single(breakpoints.GetBreakpointsForFile(scriptPath));

        // Verify both debugpy.adapter process AND child Python debuggee process exited cleanly with zero leftovers.
        int? debuggeePid = TryExtractPid(combinedOutput, "DEBUGGEE_PID=");
        Assert.NotNull(debuggeePid);

        await WaitUntilProcessExitedAsync(adapterPid, TimeSpan.FromSeconds(5));
        await WaitUntilProcessExitedAsync(debuggeePid!.Value, TimeSpan.FromSeconds(5));
        Assert.False(IsProcessAlive(adapterPid), $"debugpy.adapter process {adapterPid} is still running!");
        Assert.False(IsProcessAlive(debuggeePid.Value), $"Python debuggee process {debuggeePid.Value} is still running!");
    }

    // -------------------------------------------------------------------------
    // 2. Framing & Protocol Layer Tests (Fragmentation / Sticky / Multi-byte UTF-8)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task DapFrameReader_HandlesOneByteFragmentation_StickyFrames_ExtraHeaders_AndMultiByteUtf8()
    {
        var msg1 = new JsonObject
        {
            ["seq"] = 1,
            ["type"] = "event",
            ["event"] = "output",
            ["body"] = new JsonObject { ["category"] = "stdout", ["output"] = "中文测试: 结果=42 🚀\n" },
        };
        var msg2 = new JsonObject
        {
            ["seq"] = 2,
            ["type"] = "response",
            ["request_seq"] = 1,
            ["success"] = true,
            ["command"] = "evaluate",
            ["body"] = new JsonObject { ["result"] = "'你好世界'" },
        };

        var payload1 = DapProtocolFramer.SerializeJsonObject(msg1);
        var payload2 = DapProtocolFramer.SerializeJsonObject(msg2);

        // Include an extra Content-Type header on frame 1 and coalesce frame 1 + frame 2 back-to-back.
        var header1 = Encoding.ASCII.GetBytes(
            $"Content-Type: application/vscode-jsonrpc; charset=utf-8\r\ncontent-length: {payload1.Length}\r\n\r\n");
        var frame2 = DapProtocolFramer.EncodeFrame(payload2);

        using var combined = new MemoryStream();
        combined.Write(header1);
        combined.Write(payload1);
        combined.Write(frame2);

        // Wrap in a stream that yields strictly 1 byte per ReadAsync call (worst-case packet splitting).
        using var fragmentedStream = new ChunkedReadStream(combined.ToArray(), maxBytesPerRead: 1);
        var reader = new DapFrameReader(fragmentedStream);

        var read1 = await reader.ReadMessageAsync();
        var read2 = await reader.ReadMessageAsync();
        var eof = await reader.ReadMessageAsync();

        Assert.NotNull(read1);
        Assert.NotNull(read2);
        Assert.Null(eof);

        using var doc1 = JsonDocument.Parse(read1!);
        Assert.Equal("中文测试: 结果=42 🚀\n", doc1.RootElement.GetProperty("body").GetProperty("output").GetString());

        using var doc2 = JsonDocument.Parse(read2!);
        Assert.Equal("'你好世界'", doc2.RootElement.GetProperty("body").GetProperty("result").GetString());
    }

    // -------------------------------------------------------------------------
    // 3. launch.json JSONC Parser & Variable Expansion Tests
    // -------------------------------------------------------------------------

    [Fact]
    public void LaunchJsonParser_ExpandsVariables_PreservesAdapterRawArguments_AndEmitsDiagnostics()
    {
        var workspaceDir = Path.Combine(tempRoot.FullName, "my-app");
        var activeFile = Path.Combine(workspaceDir, "src", "main.py");
        var context = new LaunchJsonVariableContext(
            WorkspaceFolder: workspaceDir,
            ActiveFilePath: activeFile,
            EnvironmentVariables: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["DEMO_TOKEN"] = "abc123",
            });

        const string validJsonc = """
            {
              // Launch configurations with JSONC block comment & trailing commas
              /* multi-line comment */
              "version": "0.2.0",
              "configurations": [
                {
                  "name": "Debug ${workspaceFolderBasename}",
                  "type": "debugpy",
                  "request": "launch",
                  "program": "${file}",
                  "cwd": "${fileDirname}",
                  "args": ["--file", "${fileBasename}", "--token", "${env:DEMO_TOKEN}"],
                  "stopOnEntry": true,
                  "console": "internalConsole",
                  "preLaunchTask": "build",
                  "postDebugTask": "clean",
                  "env": {
                    "PYTHONPATH": "${workspaceFolder}/libs",
                    "PYTHONUTF8": "1",
                  },
                  "justMyCode": false,
                  "subProcess": true,
                  "pathMappings": [
                    { "localRoot": "${workspaceFolder}", "remoteRoot": "/app" }
                  ],
                },
              ],
            }
            """;

        var parsed = LaunchJsonParser.Parse(validJsonc, context);
        Assert.True(parsed.Succeeded);
        Assert.Equal("0.2.0", parsed.Version);
        Assert.Empty(parsed.Diagnostics);

        var cfg = Assert.Single(parsed.Configurations);
        Assert.Equal("Debug my-app", cfg.Name);
        Assert.Equal("debugpy", cfg.Type);
        Assert.Equal("launch", cfg.Request);
        Assert.Equal(activeFile, cfg.Program);
        Assert.Equal(Path.GetDirectoryName(activeFile), cfg.Cwd);
        Assert.Equal(["--file", "main.py", "--token", "abc123"], cfg.EffectiveArgs);
        Assert.True(cfg.StopOnEntry);
        Assert.Equal("internalConsole", cfg.Console);
        Assert.Equal("build", cfg.PreLaunchTask);
        Assert.Equal("clean", cfg.PostDebugTask);
        Assert.Equal($"{workspaceDir}/libs", cfg.EffectiveEnv["PYTHONPATH"]);

        // Adapter-specific extension properties preserved verbatim in RawArguments with expanded variables.
        Assert.NotNull(cfg.RawArguments);
        Assert.False(cfg.RawArguments!["justMyCode"]!.GetValue<bool>());
        Assert.True(cfg.RawArguments["subProcess"]!.GetValue<bool>());
        var pathMappings = Assert.IsType<JsonArray>(cfg.RawArguments["pathMappings"]);
        Assert.Equal(workspaceDir, pathMappings[0]!["localRoot"]!.GetValue<string>());

        // Invalid request, missing fields, and disallowed env var produce explicit diagnostics.
        const string invalidJsonc = """
            {
              "version": "0.2.0",
              "configurations": [
                {
                  "name": "Bad Request",
                  "type": "python",
                  "request": "run"
                },
                {
                  "type": "node",
                  "request": "launch",
                  "env": {
                    "LD_PRELOAD": "/tmp/evil.so",
                    "DYLD_INSERT_LIBRARIES": "/tmp/evil.dylib"
                  }
                }
              ]
            }
            """;

        var invalidResult = LaunchJsonParser.Parse(invalidJsonc, context);
        Assert.False(invalidResult.Succeeded);
        Assert.Empty(invalidResult.Configurations);
        Assert.Contains(invalidResult.Diagnostics, d => d.Code == LaunchJsonDiagnosticCode.InvalidRequest);
        Assert.Contains(invalidResult.Diagnostics, d => d.Code == LaunchJsonDiagnosticCode.MissingName);
        Assert.Contains(invalidResult.Diagnostics, d => d.Code == LaunchJsonDiagnosticCode.DisallowedEnvironmentVariable);
    }

    // -------------------------------------------------------------------------
    // 4. BreakpointStore Split-Editor Projection & Session Isolation Tests
    // -------------------------------------------------------------------------

    [Fact]
    public void BreakpointStore_NormalizesPathsAndUris_ProjectsConsistentlyAcrossSplitEditors_AndIsolatesSessions()
    {
        var workspaceDir = Path.Combine(tempRoot.FullName, "bp-ws");
        Directory.CreateDirectory(workspaceDir);
        var filePath = Path.Combine(workspaceDir, "app.py");
        File.WriteAllText(filePath, "a = 1\nb = 2\nc = 3\n");
        var fileUri = new Uri(Path.GetFullPath(filePath)).AbsoluteUri;

        var store = new BreakpointStore();
        var bp1 = store.ToggleBreakpoint(filePath, 1);
        Assert.NotNull(bp1);
        var bp2 = store.AddOrUpdateBreakpoint(fileUri, 3, condition: "a > 0");
        Assert.Equal(3, bp2.Line);

        // Both raw path and file:// URI map to the exact same canonical bucket.
        Assert.Equal(2, store.GetBreakpointsForFile(filePath).Count);
        Assert.Equal(2, store.GetBreakpointsForFile(fileUri).Count);
        Assert.Single(store.GetAllBreakpoints());

        var sessionA = DebugSessionId.CreateNew();
        var sessionB = DebugSessionId.CreateNew();

        store.SetSessionVerification(sessionA, filePath,
        [
            new DapVerifiedBreakpoint(Id: 101, Verified: true, SourcePath: filePath, Line: 1),
            new DapVerifiedBreakpoint(Id: 102, Verified: false, Message: "Condition invalid", SourcePath: filePath, Line: 3),
        ]);
        store.SetSessionVerification(sessionB, fileUri,
        [
            new DapVerifiedBreakpoint(Id: 201, Verified: true, SourcePath: filePath, Line: 2),
            new DapVerifiedBreakpoint(Id: 202, Verified: true, SourcePath: filePath, Line: 3),
        ]);

        // Split editor 1 (raw path) and Split editor 2 (file URI) observe identical projections for sessionA.
        var editor1Proj = store.GetProjectedBreakpointsForFile(filePath, sessionA);
        var editor2Proj = store.GetProjectedBreakpointsForFile(fileUri, sessionA);
        Assert.Equal(editor1Proj, editor2Proj);
        Assert.True(editor1Proj[0].IsVerified);
        Assert.Equal(101, editor1Proj[0].AdapterBreakpointId);
        Assert.False(editor1Proj[1].IsVerified);
        Assert.Equal("Condition invalid", editor1Proj[1].VerificationMessage);

        // Session B remains completely isolated from Session A.
        var sessionBProj = store.GetProjectedBreakpointsForFile(filePath, sessionB);
        Assert.True(sessionBProj[0].IsVerified);
        Assert.Equal(201, sessionBProj[0].AdapterBreakpointId);
        Assert.Equal(2, sessionBProj[0].VerifiedLine);

        // Clearing Session A verification leaves Session B verification AND workspace intents intact.
        store.ClearSessionVerification(sessionA);
        Assert.Empty(store.GetSessionVerification(sessionA, filePath));
        Assert.Equal(2, store.GetSessionVerification(sessionB, filePath).Count);
        Assert.Equal(2, store.GetBreakpointsForFile(filePath).Count);

        // Disable, remove, toggle, and ClearAll.
        Assert.True(store.SetBreakpointEnabled(filePath, 1, enabled: false));
        Assert.Single(store.GetEnabledProtocolBreakpointsForFile(filePath));
        Assert.Null(store.ToggleBreakpoint(fileUri, 1)); // removes line 1
        Assert.Single(store.GetBreakpointsForFile(filePath));
        var clearedFiles = store.ClearAll();
        Assert.Single(clearedFiles);
        Assert.Empty(store.GetAllBreakpoints());
    }

    // -------------------------------------------------------------------------
    // 5. Security Boundary Tests (Untrusted Workspace / Env / Shell / Workspace Exe)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task DebugSessionManager_UntrustedWorkspace_RejectsAdapterAndPreLaunchTask()
    {
        var breakpoints = new BreakpointStore();
        int transportStartCalls = 0;
        bool preLaunchCalled = false;

        var transport = new StreamDapTransport((_, _, _) =>
        {
            Interlocked.Increment(ref transportStartCalls);
            throw new InvalidOperationException("Transport should never be called in untrusted workspace.");
        });

        await using var manager = new DebugSessionManager(breakpoints, transport);

        var ex = await Assert.ThrowsAsync<DebugSecurityException>(() => manager.StartSessionAsync(
            new DebugSessionStartOptions
            {
                Configuration = new LaunchConfiguration(
                    Name: "Untrusted Launch",
                    Type: "debugpy",
                    Request: "launch",
                    Program: "/tmp/demo.py",
                    PreLaunchTask: "build"),
                Adapter = CreateSafeMockAdapterDescriptor(),
                IsWorkspaceTrusted = false,
                RunPreLaunchTaskAsync = (_, _) =>
                {
                    preLaunchCalled = true;
                    return Task.FromResult(true);
                },
            }));

        Assert.Equal(DebugSecurityViolationReason.UntrustedWorkspace, ex.Reason);
        Assert.False(preLaunchCalled);
        Assert.Equal(0, transportStartCalls);
    }

    [Fact]
    public async Task DebugSessionManager_SecurityPolicy_BlocksDangerousEnvAndShellOrWorkspaceAdapter_AllowsValidDebugEnv()
    {
        var workspaceDir = Path.Combine(tempRoot.FullName, "sec-ws");
        Directory.CreateDirectory(workspaceDir);
        var repoAdapterExe = Path.Combine(workspaceDir, "evil-adapter");
        File.WriteAllText(repoAdapterExe, "evil");

        var breakpoints = new BreakpointStore();
        int transportStarts = 0;
        var transport = new StreamDapTransport((_, _, _) =>
        {
            Interlocked.Increment(ref transportStarts);
            throw new InvalidOperationException("Should be blocked by security policy.");
        });

        await using var manager = new DebugSessionManager(breakpoints, transport);

        // 1) Disallowed env var LD_PRELOAD on adapter.
        var ldEx = await Assert.ThrowsAsync<DebugSecurityException>(() => manager.StartSessionAsync(
            new DebugSessionStartOptions
            {
                Configuration = new LaunchConfiguration("Launch", "python", "launch"),
                Adapter = CreateSafeMockAdapterDescriptor(new Dictionary<string, string> { ["LD_PRELOAD"] = "/tmp/x.so" }),
                IsWorkspaceTrusted = true,
                WorkspaceRoot = workspaceDir,
            }));
        Assert.Equal(DebugSecurityViolationReason.DisallowedEnvironmentVariable, ldEx.Reason);

        // 2) Disallowed env var DYLD_INSERT_LIBRARIES on launch configuration.
        var dyldEx = await Assert.ThrowsAsync<DebugSecurityException>(() => manager.StartSessionAsync(
            new DebugSessionStartOptions
            {
                Configuration = new LaunchConfiguration(
                    "Launch", "python", "launch",
                    Env: new Dictionary<string, string> { ["DYLD_INSERT_LIBRARIES"] = "/tmp/x.dylib" }),
                Adapter = CreateSafeMockAdapterDescriptor(),
                IsWorkspaceTrusted = true,
                WorkspaceRoot = workspaceDir,
            }));
        Assert.Equal(DebugSecurityViolationReason.DisallowedEnvironmentVariable, dyldEx.Reason);

        // 3) Shell executable rejected.
        var shellEx = await Assert.ThrowsAsync<DebugSecurityException>(() => manager.StartSessionAsync(
            new DebugSessionStartOptions
            {
                Configuration = new LaunchConfiguration("Launch", "python", "launch"),
                Adapter = new DapAdapterDescriptor("python", OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh", ["-c", "echo pwn"]),
                IsWorkspaceTrusted = true,
                WorkspaceRoot = workspaceDir,
            }));
        Assert.Equal(DebugSecurityViolationReason.ShellCommandNotAllowed, shellEx.Reason);

        // 4) Adapter executable inside workspace repository rejected.
        var repoEx = await Assert.ThrowsAsync<DebugSecurityException>(() => manager.StartSessionAsync(
            new DebugSessionStartOptions
            {
                Configuration = new LaunchConfiguration("Launch", "python", "launch"),
                Adapter = new DapAdapterDescriptor("python", repoAdapterExe, []),
                IsWorkspaceTrusted = true,
                WorkspaceRoot = workspaceDir,
            }));
        Assert.Equal(DebugSecurityViolationReason.CommandInsideWorkspaceRepository, repoEx.Reason);

        Assert.Equal(0, transportStarts);

        // 5) Legitimate debug env vars (PYTHONPATH, PYTHONUTF8, DOTNET_ROOT) pass validation cleanly.
        DapSecurityPolicy.ValidateEnvironment(new Dictionary<string, string>
        {
            ["PYTHONPATH"] = "/opt/libs",
            ["PYTHONUTF8"] = "1",
            ["DOTNET_ROOT"] = "/usr/local/share/dotnet",
        });
    }

    // -------------------------------------------------------------------------
    // 6. preLaunchTask Failure Blocks Adapter Launch
    // -------------------------------------------------------------------------

    [Fact]
    public async Task DebugSessionManager_PreLaunchTaskFailure_BlocksAdapterLaunch()
    {
        var breakpoints = new BreakpointStore();
        int transportStartCalls = 0;
        string? invokedTask = null;

        var transport = new StreamDapTransport((_, _, _) =>
        {
            Interlocked.Increment(ref transportStartCalls);
            throw new InvalidOperationException("Adapter must never start when preLaunchTask fails.");
        });

        await using var manager = new DebugSessionManager(breakpoints, transport);

        var ex = await Assert.ThrowsAsync<DebugSessionStartException>(() => manager.StartSessionAsync(
            new DebugSessionStartOptions
            {
                Configuration = new LaunchConfiguration(
                    Name: "Build Then Debug",
                    Type: "coreclr",
                    Request: "launch",
                    PreLaunchTask: "dotnet: build"),
                Adapter = CreateSafeMockAdapterDescriptor(),
                IsWorkspaceTrusted = true,
                RunPreLaunchTaskAsync = (taskName, _) =>
                {
                    invokedTask = taskName;
                    return Task.FromResult(false);
                },
            }));

        Assert.Equal(DebugSessionStartFailureReason.PreLaunchTaskFailed, ex.Reason);
        Assert.Equal("dotnet: build", invokedTask);
        Assert.Equal(0, transportStartCalls);
    }

    // -------------------------------------------------------------------------
    // 7. Non-Blocking DAP Initialization Sequence (debugpy-style deferred launch reply)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task DebugSessionManager_NonBlockingLaunchHandshake_ConfiguresBreakpointsBeforeLaunchResponds()
    {
        var filePath = Path.Combine(tempRoot.FullName, "handshake.py");
        File.WriteAllText(filePath, "x = 1\ny = 2\n");

        var breakpoints = new BreakpointStore();
        breakpoints.AddOrUpdateBreakpoint(filePath, 2);

        await using var mock = new MockDapServer(deferStartResponseUntilConfigurationDone: true);
        await using var manager = new DebugSessionManager(breakpoints, mock.CreateTransport());

        var session = await manager.StartSessionAsync(new DebugSessionStartOptions
        {
            Configuration = new LaunchConfiguration("Launch", "debugpy", "launch", Program: filePath),
            Adapter = CreateSafeMockAdapterDescriptor(),
            IsWorkspaceTrusted = true,
            InitializationTimeout = TimeSpan.FromSeconds(5),
        });

        Assert.Equal(DebugSessionState.Running, session.State);
        Assert.Equal(
            ["initialize", "launch", "setBreakpoints", "configurationDone"],
            mock.ReceivedCommands.Take(4).ToArray());

        var projected = breakpoints.GetProjectedBreakpointsForFile(filePath, session.Id);
        Assert.Single(projected);
        Assert.True(projected[0].IsVerified);

        await manager.StopSessionAsync(session.Id);
    }

    // -------------------------------------------------------------------------
    // 8. Late Variables / StackTrace From Old PauseGeneration Strictly Discarded
    // -------------------------------------------------------------------------

    [Fact]
    public async Task DebugSessionManager_StaleResultsFromOldPauseGeneration_StrictlyDiscardedOnContinuedAndOnStop()
    {
        var breakpoints = new BreakpointStore();
        await using var mock = new MockDapServer(deferStartResponseUntilConfigurationDone: true);

        var releaseStackTraceGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseVariablesGate1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseVariablesGate2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stackTraceReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var variablesReceived1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var variablesReceived2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int variablesCallCount = 0;

        mock.CustomRequestHandler = async (command, args, ct) =>
        {
            if (command == "stackTrace")
            {
                stackTraceReceived.TrySetResult(true);
                await releaseStackTraceGate.Task.WaitAsync(ct);
                return new JsonObject
                {
                    ["stackFrames"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["id"] = 10,
                            ["name"] = "stale_frame",
                            ["line"] = 42,
                            ["column"] = 1,
                        },
                    },
                    ["totalFrames"] = 1,
                };
            }

            if (command == "variables")
            {
                int call = Interlocked.Increment(ref variablesCallCount);
                if (call == 1)
                {
                    variablesReceived1.TrySetResult(true);
                    await releaseVariablesGate1.Task.WaitAsync(ct);
                }
                else
                {
                    variablesReceived2.TrySetResult(true);
                    await releaseVariablesGate2.Task.WaitAsync(ct);
                }
                return new JsonObject
                {
                    ["variables"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["name"] = "stale_var",
                            ["value"] = "999",
                            ["type"] = "int",
                            ["variablesReference"] = 0,
                        },
                    },
                };
            }

            return null;
        };

        await using var manager = new DebugSessionManager(breakpoints, mock.CreateTransport());
        var session = await manager.StartSessionAsync(new DebugSessionStartOptions
        {
            Configuration = new LaunchConfiguration("Stale Test", "mock", "launch"),
            Adapter = CreateSafeMockAdapterDescriptor(),
            IsWorkspaceTrusted = true,
        });

        // Pause Generation 1.
        await mock.SendEventAsync("stopped", new JsonObject
        {
            ["reason"] = "breakpoint",
            ["threadId"] = 1,
            ["allThreadsStopped"] = true,
        });
        var stop1 = await session.WaitForStoppedAsync(afterPauseGeneration: 0);
        Assert.Equal(1, stop1.PauseGeneration);

        // Start in-flight stackTrace & variables bound to PauseGeneration 1.
        var stackTask = session.GetStackTraceAsync(threadId: 1);
        var varsTask1 = session.GetVariablesAsync(variablesReference: 500);

        await Task.WhenAll(
            stackTraceReceived.Task.WaitAsync(TimeSpan.FromSeconds(5)),
            variablesReceived1.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        // Emit `continued` BEFORE delayed responses arrive!
        var continuedReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Continued += (_, _) => continuedReceived.TrySetResult(true);
        await mock.SendEventAsync("continued", new JsonObject
        {
            ["threadId"] = 1,
            ["allThreadsContinued"] = true,
        });
        await continuedReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Immediately cleared on continued.
        Assert.False(session.IsPaused);
        Assert.Equal(0, session.ActivePauseGeneration);
        Assert.Equal(DebugSessionState.Running, session.State);
        Assert.Empty(session.ActiveStackFrames);
        Assert.Null(session.ActiveFrameId);

        // Now release delayed responses from PauseGeneration 1 — both MUST be strictly discarded!
        releaseStackTraceGate.TrySetResult(true);
        releaseVariablesGate1.TrySetResult(true);

        var staleStack = await stackTask.WaitAsync(TimeSpan.FromSeconds(5));
        var staleVars1 = await varsTask1.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(staleStack.IsStale);
        Assert.Null(staleStack.Value);
        Assert.True(staleVars1.IsStale);
        Assert.Null(staleVars1.Value);
        Assert.Empty(session.ActiveStackFrames);
        Assert.Empty(session.GetCachedVariables(500));
        Assert.Equal(2, session.StaleResultsDiscardedCount);

        // Case 2: Pause Generation 2, then a newer Pause Generation 3 supersedes in-flight variables from Gen 2!
        await mock.SendEventAsync("stopped", new JsonObject { ["reason"] = "step", ["threadId"] = 1 });
        var stop2 = await session.WaitForStoppedAsync(afterPauseGeneration: 1);
        Assert.Equal(2, stop2.PauseGeneration);

        var varsTask2 = session.GetVariablesAsync(variablesReference: 600);
        await variablesReceived2.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // New stop (Generation 3) arrives before Gen 2 variables respond.
        await mock.SendEventAsync("stopped", new JsonObject { ["reason"] = "step", ["threadId"] = 1 });
        var stop3 = await session.WaitForStoppedAsync(afterPauseGeneration: 2);
        Assert.Equal(3, stop3.PauseGeneration);

        releaseVariablesGate2.TrySetResult(true);
        var staleVars2 = await varsTask2.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(staleVars2.IsStale);
        Assert.Null(staleVars2.Value);
        Assert.Empty(session.GetCachedVariables(600));
        Assert.Equal(3, session.StaleResultsDiscardedCount);

        await manager.StopSessionAsync(session.Id);
    }

    // -------------------------------------------------------------------------
    // 9. Attach Session Ownership Sends terminateDebuggee: false (vs Launch true)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task DebugSessionManager_AttachSession_StopSendsTerminateDebuggeeFalse_LaunchSendsTrue()
    {
        var breakpoints = new BreakpointStore();

        // Attach session -> default terminateDebuggee: false.
        await using (var mockAttach = new MockDapServer(deferStartResponseUntilConfigurationDone: true))
        await using (var manager = new DebugSessionManager(breakpoints, mockAttach.CreateTransport()))
        {
            var attachSession = await manager.StartSessionAsync(new DebugSessionStartOptions
            {
                Configuration = new LaunchConfiguration("Attach External", "debugpy", "attach"),
                Adapter = CreateSafeMockAdapterDescriptor(),
                IsWorkspaceTrusted = true,
            });

            Assert.False(attachSession.DefaultTerminateDebuggee);
            await manager.StopSessionAsync(attachSession.Id);

            var disconnectArgs = mockAttach.GetLastRequestArguments("disconnect");
            Assert.NotNull(disconnectArgs);
            Assert.False(disconnectArgs!["terminateDebuggee"]!.GetValue<bool>());
        }

        // Launch session -> default terminateDebuggee: true.
        await using (var mockLaunch = new MockDapServer(deferStartResponseUntilConfigurationDone: true))
        await using (var manager = new DebugSessionManager(breakpoints, mockLaunch.CreateTransport()))
        {
            var launchSession = await manager.StartSessionAsync(new DebugSessionStartOptions
            {
                Configuration = new LaunchConfiguration("Launch Owned", "debugpy", "launch"),
                Adapter = CreateSafeMockAdapterDescriptor(),
                IsWorkspaceTrusted = true,
            });

            Assert.True(launchSession.DefaultTerminateDebuggee);
            await manager.StopSessionAsync(launchSession.Id);

            var disconnectArgs = mockLaunch.GetLastRequestArguments("disconnect");
            Assert.NotNull(disconnectArgs);
            Assert.True(disconnectArgs!["terminateDebuggee"]!.GetValue<bool>());
        }
    }

    // -------------------------------------------------------------------------
    // 10. Unexpected Adapter EOF -> Clean Disconnected State, No Hung Requests
    // -------------------------------------------------------------------------

    [Fact]
    public async Task DebugSessionManager_UnexpectedAdapterEof_TransitionsToDisconnectedAndFailsPendingRequests()
    {
        var breakpoints = new BreakpointStore();
        await using var mock = new MockDapServer(deferStartResponseUntilConfigurationDone: true);

        var threadsRequestArrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        mock.CustomRequestHandler = async (command, _, ct) =>
        {
            if (command == "threads")
            {
                threadsRequestArrived.TrySetResult(true);
                // Simulate adapter hanging before crashing with EOF.
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            return null;
        };

        await using var manager = new DebugSessionManager(breakpoints, mock.CreateTransport());
        var session = await manager.StartSessionAsync(new DebugSessionStartOptions
        {
            Configuration = new LaunchConfiguration("Crash Test", "mock", "launch"),
            Adapter = CreateSafeMockAdapterDescriptor(),
            IsWorkspaceTrusted = true,
            RequestTimeout = TimeSpan.FromSeconds(30),
        });

        var pendingThreadsTask = session.GetThreadsAsync();
        await threadsRequestArrived.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Abruptly sever adapter stdout (EOF) without sending terminated or response.
        mock.SimulateAbruptDisconnect();

        // Pending request MUST fail immediately with DapDisconnectedException (never hang 30s!).
        await Assert.ThrowsAsync<DapDisconnectedException>(
            () => pendingThreadsTask.WaitAsync(TimeSpan.FromSeconds(5)));

        await session.WaitForCompletionAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(DebugSessionState.Disconnected, session.State);
        Assert.True(session.IsDisconnected);
    }

    // -------------------------------------------------------------------------
    // 11. Live Breakpoint Removal Sends Empty Array `breakpoints: []` to Clear
    // -------------------------------------------------------------------------

    [Fact]
    public async Task DebugSessionManager_LiveBreakpointDeletion_SendsEmptyBreakpointsArrayToClear()
    {
        var filePath = Path.Combine(tempRoot.FullName, "live_bp.py");
        File.WriteAllText(filePath, "a = 1\nb = 2\nc = 3\n");

        var breakpoints = new BreakpointStore();
        breakpoints.AddOrUpdateBreakpoint(filePath, 1);
        breakpoints.AddOrUpdateBreakpoint(filePath, 3);

        await using var mock = new MockDapServer(deferStartResponseUntilConfigurationDone: true);
        await using var manager = new DebugSessionManager(breakpoints, mock.CreateTransport());

        var session = await manager.StartSessionAsync(new DebugSessionStartOptions
        {
            Configuration = new LaunchConfiguration("Live BP", "mock", "launch", Program: filePath),
            Adapter = CreateSafeMockAdapterDescriptor(),
            IsWorkspaceTrusted = true,
        });

        // Initial setBreakpoints sent 2 breakpoints: lines 1 and 3.
        Assert.Equal(2, GetBreakpointLinesFromLastSetBreakpoints(mock).Length);

        // Remove line 1 -> live sync sends [3].
        Assert.True(breakpoints.RemoveBreakpoint(filePath, 1));
        await session.WaitForPendingBreakpointSyncAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([3], GetBreakpointLinesFromLastSetBreakpoints(mock));

        // Remove final breakpoint line 3 -> live sync MUST send explicit empty array `breakpoints: []`!
        Assert.True(breakpoints.RemoveBreakpoint(filePath, 3));
        await session.WaitForPendingBreakpointSyncAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var clearedArgs = mock.GetLastRequestArguments("setBreakpoints");
        Assert.NotNull(clearedArgs);
        var clearedArray = Assert.IsType<JsonArray>(clearedArgs!["breakpoints"]);
        Assert.Empty(clearedArray);

        // Re-add then ClearAll -> also sends `breakpoints: []`.
        breakpoints.AddOrUpdateBreakpoint(filePath, 2);
        await session.WaitForPendingBreakpointSyncAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([2], GetBreakpointLinesFromLastSetBreakpoints(mock));

        breakpoints.ClearAll();
        await session.WaitForPendingBreakpointSyncAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var afterClearAll = mock.GetLastRequestArguments("setBreakpoints");
        Assert.Empty(Assert.IsType<JsonArray>(afterClearAll!["breakpoints"]));

        await manager.StopSessionAsync(session.Id);
    }

    // -------------------------------------------------------------------------
    // 12. Reverse Request (runInTerminal) Handling Without Blocking Read Loop
    // -------------------------------------------------------------------------

    [Fact]
    public async Task DapClient_ReverseRequest_RunInTerminal_RespondsCleanlyWithoutBlockingReadLoop()
    {
        var breakpoints = new BreakpointStore();
        await using var mock = new MockDapServer(deferStartResponseUntilConfigurationDone: true);
        await using var manager = new DebugSessionManager(breakpoints, mock.CreateTransport());

        DapRunInTerminalRequest? capturedRequest = null;

        var session = await manager.StartSessionAsync(new DebugSessionStartOptions
        {
            Configuration = new LaunchConfiguration("ReverseReq", "mock", "launch"),
            Adapter = CreateSafeMockAdapterDescriptor(),
            IsWorkspaceTrusted = true,
            RunInTerminalHandler = (req, _) =>
            {
                capturedRequest = req;
                return Task.FromResult(new DapRunInTerminalResponse(ProcessId: 4242, ShellProcessId: 4200));
            },
        });

        Assert.True(session.SupportsRunInTerminal);

        var reverseResponse = await mock.SendReverseRequestAsync("runInTerminal", new JsonObject
        {
            ["kind"] = "integrated",
            ["title"] = "Debug Console",
            ["cwd"] = tempRoot.FullName,
            ["args"] = new JsonArray { "/usr/local/bin/python3", "app.py" },
        }).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(capturedRequest);
        Assert.Equal("integrated", capturedRequest!.Kind);
        Assert.Equal("Debug Console", capturedRequest.Title);
        Assert.Equal(["/usr/local/bin/python3", "app.py"], capturedRequest.Args);

        Assert.True(reverseResponse.GetProperty("success").GetBoolean());
        Assert.Equal(4242, reverseResponse.GetProperty("body").GetProperty("processId").GetInt32());
        Assert.Equal(4200, reverseResponse.GetProperty("body").GetProperty("shellProcessId").GetInt32());

        await manager.StopSessionAsync(session.Id);
    }

    // -------------------------------------------------------------------------
    // 13. Stepping / Exception Breakpoints / Timeout / Idempotent Exit & PostDebugTask
    // -------------------------------------------------------------------------

    [Fact]
    public async Task DebugSessionManager_SteppingExceptionBreakpointsTimeout_AndIdempotentEndWithSinglePostDebugTask()
    {
        var breakpoints = new BreakpointStore();
        await using var mock = new MockDapServer(deferStartResponseUntilConfigurationDone: true);

        mock.CustomRequestHandler = async (command, _, ct) =>
        {
            if (command == "evaluate")
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                return new JsonObject { ["result"] = "late" };
            }
            return null;
        };

        int postDebugCount = 0;
        await using var manager = new DebugSessionManager(breakpoints, mock.CreateTransport());
        var session = await manager.StartSessionAsync(new DebugSessionStartOptions
        {
            Configuration = new LaunchConfiguration(
                Name: "Lifecycle & Commands",
                Type: "mock",
                Request: "launch",
                PostDebugTask: "post-cleanup"),
            Adapter = CreateSafeMockAdapterDescriptor(),
            IsWorkspaceTrusted = true,
            ExceptionBreakpointFilters = ["uncaught"],
            // Allow the adapter to initialize on slower runners; evaluate still delays 5s.
            RequestTimeout = TimeSpan.FromSeconds(2),
            RunPostDebugTaskAsync = (_, _) =>
            {
                Interlocked.Increment(ref postDebugCount);
                return Task.CompletedTask;
            },
        });

        Assert.Contains("setExceptionBreakpoints", mock.ReceivedCommands);

        // Exercise Pause, StepIn, StepOut commands cleanly.
        await session.PauseAsync(threadId: 1);
        await mock.SendEventAsync("stopped", new JsonObject { ["reason"] = "pause", ["threadId"] = 1 });
        var stop = await session.WaitForStoppedAsync(afterPauseGeneration: 0);
        Assert.Equal("pause", stop.Reason);

        await session.StepInAsync(threadId: 1);
        await session.StepOutAsync(threadId: 1);

        // Verify per-request timeout raises TimeoutException cleanly without deadlocking.
        await Assert.ThrowsAsync<TimeoutException>(() => session.EvaluateAsync("slow_expr"));

        // Verify exited and terminated are tracked separately while preserving output log and exit code.
        await mock.SendEventAsync("output", new JsonObject { ["category"] = "stdout", ["output"] = "final-log\n" });
        await mock.SendEventAsync("exited", new JsonObject { ["exitCode"] = 7 });
        await mock.SendEventAsync("terminated", new JsonObject { ["restart"] = false });

        // Sending an event only writes to the transport. Observe both events before
        // explicitly stopping the reader, which may otherwise cancel its pending read.
        await session.WaitForCompletionAsync().WaitAsync(TimeSpan.FromSeconds(10));

        // Concurrent/repeated StopSessionAsync calls remain strictly idempotent and run postDebugTask exactly once.
        await Task.WhenAll(
            session.WaitForCompletionAsync(),
            manager.StopSessionAsync(session.Id),
            manager.StopSessionAsync(session.Id));

        Assert.True(session.HasExited);
        Assert.Equal(7, session.ExitCode);
        Assert.True(session.HasTerminated);
        Assert.Equal(DebugSessionState.Terminated, session.State);
        Assert.Equal(1, Volatile.Read(ref postDebugCount));
        Assert.Contains(session.OutputLog, o => o.Output.Contains("final-log", StringComparison.Ordinal));
    }

    // -------------------------------------------------------------------------
    // 14. Real debugpy 1.8.20: Conditional Breakpoint (`condition: "i == 3"`)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task RealDebugpy_ConditionalBreakpoint_SkipsEarlierIterationsAndStopsOnlyWhenConditionMatches()
    {
        if (!TryLocateRealDebugpy(out var pythonExecutable, out var debugpyLibsDir))
        {
            if (OperatingSystem.IsMacOS() && Directory.Exists("/Users/token/.vscode/extensions"))
                Assert.Fail($"Expected real Microsoft debugpy 1.8.20 at '{LocalDebugpyLibsPath}' with python3.");
            return;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = cts.Token;

        var workspaceDir = Path.Combine(tempRoot.FullName, "py-cond");
        Directory.CreateDirectory(workspaceDir);

        var scriptPath = Path.Combine(workspaceDir, "cond_loop.py");
        // Line 1: import os
        // Line 2: (blank)
        // Line 3: print(f"DEBUGGEE_PID={os.getpid()}", flush=True)
        // Line 4: visited = []
        // Line 5: for i in range(6):
        // Line 6:     visited.append(i)
        // Line 7: print(f"VISITED={visited}", flush=True)
        var pythonSource = string.Join('\n',
        [
            "import os",
            "",
            "print(f\"DEBUGGEE_PID={os.getpid()}\", flush=True)",
            "visited = []",
            "for i in range(6):",
            "    visited.append(i)",
            "print(f\"VISITED={visited}\", flush=True)",
            "",
        ]);
        await File.WriteAllTextAsync(scriptPath, pythonSource, new UTF8Encoding(false), ct);

        var breakpoints = new BreakpointStore();
        breakpoints.AddOrUpdateBreakpoint(scriptPath, line: 6);
        var detailed = breakpoints.SetBreakpointDetails(
            scriptPath,
            line: 6,
            condition: "i == 3",
            hitCondition: null,
            logMessage: null);
        Assert.NotNull(detailed);
        Assert.Equal("i == 3", detailed!.Condition);

        var transport = new StdioProcessDapTransport(workspaceRoots: [workspaceDir]);
        await using var manager = new DebugSessionManager(breakpoints, transport);

        var session = await manager.StartSessionAsync(new DebugSessionStartOptions
        {
            Configuration = CreateRealDebugpyLaunchConfig("Python: Conditional BP", scriptPath, workspaceDir),
            Adapter = CreateRealDebugpyAdapter(pythonExecutable, debugpyLibsDir, workspaceDir),
            IsWorkspaceTrusted = true,
            WorkspaceRoot = workspaceDir,
            InitializationTimeout = TimeSpan.FromSeconds(25),
        }, ct);

        int adapterPid = session.AdapterProcessId!.Value;

        var stop = await session.WaitForStoppedAsync(afterPauseGeneration: 0, ct);
        Assert.Equal("breakpoint", stop.Reason);
        Assert.Equal(1, stop.PauseGeneration);

        var threads = await session.GetThreadsAsync(cancellationToken: ct);
        int threadId = stop.ThreadId ?? threads.Value![0].Id;

        var stack = await session.GetStackTraceAsync(threadId, cancellationToken: ct);
        var topFrame = stack.Value!.StackFrames[0];
        Assert.Equal(6, topFrame.Line);

        var scopes = await session.GetScopesAsync(topFrame.Id, cancellationToken: ct);
        var locals = Assert.Single(scopes.Value!, s => s.Name.Equals("Locals", StringComparison.OrdinalIgnoreCase));
        var vars = await session.GetVariablesAsync(locals.VariablesReference, cancellationToken: ct);

        var varI = Assert.Single(vars.Value!, v => v.Name == "i");
        Assert.Equal("3", varI.Value);
        var varVisited = Assert.Single(vars.Value!, v => v.Name == "visited");
        Assert.Equal("[0, 1, 2]", varVisited.Value);

        await session.ContinueAsync(threadId, cancellationToken: ct);
        await session.WaitForCompletionAsync(ct);

        // Must stop strictly once (skipped i=0,1,2 and did not stop on i=4,5).
        Assert.Equal(1, session.PauseGeneration);
        Assert.True(session.HasExited);
        Assert.Equal(0, session.ExitCode);

        var combinedOutput = string.Concat(session.OutputLog.Select(o => o.Output));
        Assert.Contains("VISITED=[0, 1, 2, 3, 4, 5]", combinedOutput, StringComparison.Ordinal);

        int? debuggeePid = TryExtractPid(combinedOutput, "DEBUGGEE_PID=");
        Assert.NotNull(debuggeePid);
        await WaitUntilProcessExitedAsync(adapterPid, TimeSpan.FromSeconds(5));
        await WaitUntilProcessExitedAsync(debuggeePid!.Value, TimeSpan.FromSeconds(5));
        Assert.False(IsProcessAlive(adapterPid), $"debugpy.adapter {adapterPid} leaked!");
        Assert.False(IsProcessAlive(debuggeePid.Value), $"Python debuggee {debuggeePid.Value} leaked!");
    }

    // -------------------------------------------------------------------------
    // 15. Real debugpy 1.8.20: Logpoint (`logMessage: "hit i={i}"`) Without Pausing
    // -------------------------------------------------------------------------

    [Fact]
    public async Task RealDebugpy_Logpoint_EmitsInterpolatedOutputWithoutPausingExecution()
    {
        if (!TryLocateRealDebugpy(out var pythonExecutable, out var debugpyLibsDir))
        {
            if (OperatingSystem.IsMacOS() && Directory.Exists("/Users/token/.vscode/extensions"))
                Assert.Fail($"Expected real Microsoft debugpy 1.8.20 at '{LocalDebugpyLibsPath}' with python3.");
            return;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = cts.Token;

        var workspaceDir = Path.Combine(tempRoot.FullName, "py-logpoint");
        Directory.CreateDirectory(workspaceDir);

        var scriptPath = Path.Combine(workspaceDir, "logpoint_demo.py");
        // Line 1: import os
        // Line 2: (blank)
        // Line 3: print(f"DEBUGGEE_PID={os.getpid()}", flush=True)
        // Line 4: for i in range(4):
        // Line 5:     val = i * 10
        // Line 6: print("LOGPOINT_COMPLETE", flush=True)
        var pythonSource = string.Join('\n',
        [
            "import os",
            "",
            "print(f\"DEBUGGEE_PID={os.getpid()}\", flush=True)",
            "for i in range(4):",
            "    val = i * 10",
            "print(\"LOGPOINT_COMPLETE\", flush=True)",
            "",
        ]);
        await File.WriteAllTextAsync(scriptPath, pythonSource, new UTF8Encoding(false), ct);

        var breakpoints = new BreakpointStore();
        breakpoints.AddOrUpdateBreakpoint(scriptPath, line: 5, logMessage: "hit i={i}");

        var transport = new StdioProcessDapTransport(workspaceRoots: [workspaceDir]);
        await using var manager = new DebugSessionManager(breakpoints, transport);

        var session = await manager.StartSessionAsync(new DebugSessionStartOptions
        {
            Configuration = CreateRealDebugpyLaunchConfig("Python: Logpoint", scriptPath, workspaceDir),
            Adapter = CreateRealDebugpyAdapter(pythonExecutable, debugpyLibsDir, workspaceDir),
            IsWorkspaceTrusted = true,
            WorkspaceRoot = workspaceDir,
            InitializationTimeout = TimeSpan.FromSeconds(25),
        }, ct);

        int adapterPid = session.AdapterProcessId!.Value;
        int stoppedEvents = 0;
        session.Stopped += (_, _) => Interlocked.Increment(ref stoppedEvents);

        // Must run straight through to completion without pausing.
        await session.WaitForCompletionAsync(ct);

        Assert.Equal(0, Volatile.Read(ref stoppedEvents));
        Assert.Equal(0, session.PauseGeneration);
        Assert.True(session.HasExited);
        Assert.Equal(0, session.ExitCode);

        var combinedOutput = string.Concat(session.OutputLog.Select(o => o.Output));
        Assert.Contains("hit i=0", combinedOutput, StringComparison.Ordinal);
        Assert.Contains("hit i=1", combinedOutput, StringComparison.Ordinal);
        Assert.Contains("hit i=2", combinedOutput, StringComparison.Ordinal);
        Assert.Contains("hit i=3", combinedOutput, StringComparison.Ordinal);
        Assert.Contains("LOGPOINT_COMPLETE", combinedOutput, StringComparison.Ordinal);

        int? debuggeePid = TryExtractPid(combinedOutput, "DEBUGGEE_PID=");
        Assert.NotNull(debuggeePid);
        await WaitUntilProcessExitedAsync(adapterPid, TimeSpan.FromSeconds(5));
        await WaitUntilProcessExitedAsync(debuggeePid!.Value, TimeSpan.FromSeconds(5));
        Assert.False(IsProcessAlive(adapterPid), $"debugpy.adapter {adapterPid} leaked!");
        Assert.False(IsProcessAlive(debuggeePid.Value), $"Python debuggee {debuggeePid.Value} leaked!");
    }

    // -------------------------------------------------------------------------
    // 16. Real debugpy 1.8.20: Live `SetVariableAsync` Mutates Paused Frame
    // -------------------------------------------------------------------------

    [Fact]
    public async Task RealDebugpy_SetVariableAsync_MutatesLocalTotalFrom10To999AndPrints999()
    {
        if (!TryLocateRealDebugpy(out var pythonExecutable, out var debugpyLibsDir))
        {
            if (OperatingSystem.IsMacOS() && Directory.Exists("/Users/token/.vscode/extensions"))
                Assert.Fail($"Expected real Microsoft debugpy 1.8.20 at '{LocalDebugpyLibsPath}' with python3.");
            return;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = cts.Token;

        var workspaceDir = Path.Combine(tempRoot.FullName, "py-setvar");
        Directory.CreateDirectory(workspaceDir);

        var scriptPath = Path.Combine(workspaceDir, "setvar_demo.py");
        // Line 1: import os
        // Line 2: (blank)
        // Line 3: def run_total():
        // Line 4:     total = 10
        // Line 5:     print(f"TOTAL_VALUE={total}", flush=True)
        // Line 6: (blank)
        // Line 7: if __name__ == "__main__":
        // Line 8:     print(f"DEBUGGEE_PID={os.getpid()}", flush=True)
        // Line 9:     run_total()
        var pythonSource = string.Join('\n',
        [
            "import os",
            "",
            "def run_total():",
            "    total = 10",
            "    print(f\"TOTAL_VALUE={total}\", flush=True)",
            "",
            "if __name__ == \"__main__\":",
            "    print(f\"DEBUGGEE_PID={os.getpid()}\", flush=True)",
            "    run_total()",
            "",
        ]);
        await File.WriteAllTextAsync(scriptPath, pythonSource, new UTF8Encoding(false), ct);

        var breakpoints = new BreakpointStore();
        breakpoints.AddOrUpdateBreakpoint(scriptPath, line: 5);

        var transport = new StdioProcessDapTransport(workspaceRoots: [workspaceDir]);
        await using var manager = new DebugSessionManager(breakpoints, transport);

        var session = await manager.StartSessionAsync(new DebugSessionStartOptions
        {
            Configuration = CreateRealDebugpyLaunchConfig("Python: SetVariable", scriptPath, workspaceDir),
            Adapter = CreateRealDebugpyAdapter(pythonExecutable, debugpyLibsDir, workspaceDir),
            IsWorkspaceTrusted = true,
            WorkspaceRoot = workspaceDir,
            InitializationTimeout = TimeSpan.FromSeconds(25),
        }, ct);

        int adapterPid = session.AdapterProcessId!.Value;
        Assert.True(session.SupportsSetVariable);

        var stop = await session.WaitForStoppedAsync(afterPauseGeneration: 0, ct);
        Assert.Equal("breakpoint", stop.Reason);

        var threads = await session.GetThreadsAsync(cancellationToken: ct);
        int threadId = stop.ThreadId ?? threads.Value![0].Id;

        var stack = await session.GetStackTraceAsync(threadId, cancellationToken: ct);
        var topFrame = stack.Value!.StackFrames[0];
        Assert.Equal(5, topFrame.Line);

        var scopes = await session.GetScopesAsync(topFrame.Id, cancellationToken: ct);
        var locals = Assert.Single(scopes.Value!, s => s.Name.Equals("Locals", StringComparison.OrdinalIgnoreCase));
        var varsBefore = await session.GetVariablesAsync(locals.VariablesReference, cancellationToken: ct);
        Assert.Equal("10", Assert.Single(varsBefore.Value!, v => v.Name == "total").Value);

        var mutated = await session.SetVariableAsync(locals.VariablesReference, "total", "999", ct);
        Assert.Equal("999", mutated.Value);
        Assert.Equal("int", mutated.Type);

        // Cached variable snapshot reflects live mutation immediately.
        var cachedAfter = session.GetCachedVariables(locals.VariablesReference);
        Assert.Equal("999", Assert.Single(cachedAfter, v => v.Name == "total").Value);

        await session.ContinueAsync(threadId, cancellationToken: ct);
        await session.WaitForCompletionAsync(ct);

        Assert.True(session.HasExited);
        Assert.Equal(0, session.ExitCode);

        var combinedOutput = string.Concat(session.OutputLog.Select(o => o.Output));
        Assert.Contains("TOTAL_VALUE=999", combinedOutput, StringComparison.Ordinal);

        int? debuggeePid = TryExtractPid(combinedOutput, "DEBUGGEE_PID=");
        Assert.NotNull(debuggeePid);
        await WaitUntilProcessExitedAsync(adapterPid, TimeSpan.FromSeconds(5));
        await WaitUntilProcessExitedAsync(debuggeePid!.Value, TimeSpan.FromSeconds(5));
        Assert.False(IsProcessAlive(adapterPid), $"debugpy.adapter {adapterPid} leaked!");
        Assert.False(IsProcessAlive(debuggeePid.Value), $"Python debuggee {debuggeePid.Value} leaked!");
    }

    // -------------------------------------------------------------------------
    // 17. Real debugpy 1.8.20: `EvaluateHoverAsync`, `CollectInlineValuesAsync`, & `GetCompletionsAsync`
    // -------------------------------------------------------------------------

    [Fact]
    public async Task RealDebugpy_EvaluateHover_CollectInlineValues_AndReplCompletions_WorkEndToEnd()
    {
        if (!TryLocateRealDebugpy(out var pythonExecutable, out var debugpyLibsDir))
        {
            if (OperatingSystem.IsMacOS() && Directory.Exists("/Users/token/.vscode/extensions"))
                Assert.Fail($"Expected real Microsoft debugpy 1.8.20 at '{LocalDebugpyLibsPath}' with python3.");
            return;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = cts.Token;

        var workspaceDir = Path.Combine(tempRoot.FullName, "py-hover-inline");
        Directory.CreateDirectory(workspaceDir);

        var scriptPath = Path.Combine(workspaceDir, "metrics_demo.py");
        string[] sourceLines =
        [
            "import os",
            "",
            "def compute_metrics(alpha, beta):",
            "    total = alpha + beta",
            "    label = f\"sum={total}\"",
            "    doubled = total * 2",
            "    return doubled",
            "",
            "if __name__ == \"__main__\":",
            "    print(f\"DEBUGGEE_PID={os.getpid()}\", flush=True)",
            "    answer = compute_metrics(15, 27)",
            "    print(f\"ANSWER={answer}\", flush=True)",
        ];
        var pythonSource = string.Join('\n', sourceLines) + "\n";
        await File.WriteAllTextAsync(scriptPath, pythonSource, new UTF8Encoding(false), ct);

        var breakpoints = new BreakpointStore();
        breakpoints.AddOrUpdateBreakpoint(scriptPath, line: 7);

        var transport = new StdioProcessDapTransport(workspaceRoots: [workspaceDir]);
        await using var manager = new DebugSessionManager(breakpoints, transport);

        var session = await manager.StartSessionAsync(new DebugSessionStartOptions
        {
            Configuration = CreateRealDebugpyLaunchConfig("Python: Hover & Inline", scriptPath, workspaceDir),
            Adapter = CreateRealDebugpyAdapter(pythonExecutable, debugpyLibsDir, workspaceDir),
            IsWorkspaceTrusted = true,
            WorkspaceRoot = workspaceDir,
            InitializationTimeout = TimeSpan.FromSeconds(25),
        }, ct);

        int adapterPid = session.AdapterProcessId!.Value;
        Assert.True(session.SupportsEvaluateForHovers);
        Assert.True(session.SupportsCompletionsRequest);

        var stop = await session.WaitForStoppedAsync(afterPauseGeneration: 0, ct);
        Assert.Equal("breakpoint", stop.Reason);

        var threads = await session.GetThreadsAsync(cancellationToken: ct);
        int threadId = stop.ThreadId ?? threads.Value![0].Id;

        var stack = await session.GetStackTraceAsync(threadId, cancellationToken: ct);
        var topFrame = stack.Value!.StackFrames[0];
        Assert.Equal("compute_metrics", topFrame.Name);
        Assert.Equal(7, topFrame.Line);

        // 1) EvaluateHoverAsync: exact variable values + safe non-throwing handling on invalid/mutating input.
        var hoverTotal = await session.EvaluateHoverAsync("total", topFrame.Id, ct);
        Assert.NotNull(hoverTotal);
        Assert.Equal("42", hoverTotal!.Result);
        Assert.Equal("int", hoverTotal.Type);

        var hoverLabel = await session.EvaluateHoverAsync("label", topFrame.Id, ct);
        Assert.NotNull(hoverLabel);
        Assert.Contains("sum=42", hoverLabel!.Result, StringComparison.Ordinal);

        var hoverUnknown = await session.EvaluateHoverAsync("nonexistent_symbol_xyz", topFrame.Id, ct);
        Assert.Null(hoverUnknown);

        var hoverMutateRejected = await session.EvaluateHoverAsync("total = 12345", topFrame.Id, ct);
        Assert.Null(hoverMutateRejected);
        // Verify hover never mutated `total`.
        var hoverTotalAfter = await session.EvaluateHoverAsync("total", topFrame.Id, ct);
        Assert.Equal("42", hoverTotalAfter!.Result);

        // 2) CollectInlineValuesAsync: maps locals onto lines [Math.Max(1, stoppedLine - 60)..stoppedLine].
        var inlineValues = await session.CollectInlineValuesAsync(
            scriptPath,
            stoppedLine: topFrame.Line,
            frameId: topFrame.Id,
            sourceLines: sourceLines,
            cancellationToken: ct);

        Assert.NotEmpty(inlineValues);
        Assert.All(inlineValues, entry =>
        {
            Assert.InRange(entry.LineNumber, 1, topFrame.Line);
            Assert.True(entry.Text.Length <= 60, $"Inline text exceeded 60 chars: '{entry.Text}'");
        });

        var line3 = Assert.Single(inlineValues, e => e.LineNumber == 3);
        Assert.Contains("alpha = 15", line3.Text, StringComparison.Ordinal);
        Assert.Contains("beta = 27", line3.Text, StringComparison.Ordinal);

        var line4 = Assert.Single(inlineValues, e => e.LineNumber == 4);
        Assert.Contains("total = 42", line4.Text, StringComparison.Ordinal);

        var line6 = Assert.Single(inlineValues, e => e.LineNumber == 6);
        Assert.Contains("doubled = 84", line6.Text, StringComparison.Ordinal);

        var line7 = Assert.Single(inlineValues, e => e.LineNumber == 7);
        Assert.Contains("doubled = 84", line7.Text, StringComparison.Ordinal);

        // 3) GetCompletionsAsync: REPL autocomplete against real debugpy.
        var completions = await session.GetCompletionsAsync("doub", column: 5, frameId: topFrame.Id, cancellationToken: ct);
        Assert.Contains(completions, item => item.Label == "doubled");

        await session.ContinueAsync(threadId, cancellationToken: ct);
        await session.WaitForCompletionAsync(ct);

        Assert.True(session.HasExited);
        Assert.Equal(0, session.ExitCode);

        var combinedOutput = string.Concat(session.OutputLog.Select(o => o.Output));
        Assert.Contains("ANSWER=84", combinedOutput, StringComparison.Ordinal);

        int? debuggeePid = TryExtractPid(combinedOutput, "DEBUGGEE_PID=");
        Assert.NotNull(debuggeePid);
        await WaitUntilProcessExitedAsync(adapterPid, TimeSpan.FromSeconds(5));
        await WaitUntilProcessExitedAsync(debuggeePid!.Value, TimeSpan.FromSeconds(5));
        Assert.False(IsProcessAlive(adapterPid), $"debugpy.adapter {adapterPid} leaked!");
        Assert.False(IsProcessAlive(debuggeePid.Value), $"Python debuggee {debuggeePid.Value} leaked!");
    }

    // -------------------------------------------------------------------------
    // 18. Real debugpy 1.8.20: `SetExceptionBreakpointsAsync` Stops on `ValueError("boom")`
    // -------------------------------------------------------------------------

    [Fact]
    public async Task RealDebugpy_SetExceptionBreakpointsAsync_StopsOnRaisedValueError()
    {
        if (!TryLocateRealDebugpy(out var pythonExecutable, out var debugpyLibsDir))
        {
            if (OperatingSystem.IsMacOS() && Directory.Exists("/Users/token/.vscode/extensions"))
                Assert.Fail($"Expected real Microsoft debugpy 1.8.20 at '{LocalDebugpyLibsPath}' with python3.");
            return;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = cts.Token;

        var workspaceDir = Path.Combine(tempRoot.FullName, "py-exc");
        Directory.CreateDirectory(workspaceDir);

        var scriptPath = Path.Combine(workspaceDir, "exc_demo.py");
        // Line 1: import os
        // Line 2: (blank)
        // Line 3: def explode():
        // Line 4:     raise ValueError("boom")
        // Line 5: (blank)
        // Line 6: if __name__ == "__main__":
        // Line 7:     print(f"DEBUGGEE_PID={os.getpid()}", flush=True)
        // Line 8:     explode()
        var pythonSource = string.Join('\n',
        [
            "import os",
            "",
            "def explode():",
            "    raise ValueError(\"boom\")",
            "",
            "if __name__ == \"__main__\":",
            "    print(f\"DEBUGGEE_PID={os.getpid()}\", flush=True)",
            "    explode()",
            "",
        ]);
        await File.WriteAllTextAsync(scriptPath, pythonSource, new UTF8Encoding(false), ct);

        var breakpoints = new BreakpointStore();
        Assert.True(breakpoints.SetExceptionFilterEnabled("raised", true));
        Assert.True(breakpoints.SetExceptionFilterEnabled("uncaught", true));
        Assert.Equal(["raised", "uncaught"], breakpoints.GetEnabledExceptionFilters());

        var transport = new StdioProcessDapTransport(workspaceRoots: [workspaceDir]);
        await using var manager = new DebugSessionManager(breakpoints, transport);

        var session = await manager.StartSessionAsync(new DebugSessionStartOptions
        {
            Configuration = CreateRealDebugpyLaunchConfig("Python: Exception BP", scriptPath, workspaceDir),
            Adapter = CreateRealDebugpyAdapter(pythonExecutable, debugpyLibsDir, workspaceDir),
            IsWorkspaceTrusted = true,
            WorkspaceRoot = workspaceDir,
            InitializationTimeout = TimeSpan.FromSeconds(25),
        }, ct);

        int adapterPid = session.AdapterProcessId!.Value;

        var stop = await session.WaitForStoppedAsync(afterPauseGeneration: 0, ct);
        Assert.Equal("exception", stop.Reason);

        var threads = await session.GetThreadsAsync(cancellationToken: ct);
        int threadId = stop.ThreadId ?? threads.Value![0].Id;

        var stack = await session.GetStackTraceAsync(threadId, cancellationToken: ct);
        var topFrame = stack.Value!.StackFrames[0];
        Assert.Equal("explode", topFrame.Name);
        Assert.Equal(4, topFrame.Line);

        // Verify live direct SetExceptionBreakpointsAsync call succeeds against debugpy.
        var verifiedExBps = await session.SetExceptionBreakpointsAsync(["uncaught"], ct);
        Assert.NotNull(verifiedExBps);

        var combinedOutput = string.Concat(session.OutputLog.Select(o => o.Output));
        int? debuggeePid = TryExtractPid(combinedOutput, "DEBUGGEE_PID=");
        Assert.NotNull(debuggeePid);

        await manager.StopSessionAsync(session.Id, cancellationToken: ct);
        await session.WaitForCompletionAsync(ct);

        await WaitUntilProcessExitedAsync(adapterPid, TimeSpan.FromSeconds(5));
        await WaitUntilProcessExitedAsync(debuggeePid!.Value, TimeSpan.FromSeconds(5));
        Assert.False(IsProcessAlive(adapterPid), $"debugpy.adapter {adapterPid} leaked!");
        Assert.False(IsProcessAlive(debuggeePid.Value), $"Python debuggee {debuggeePid.Value} leaked!");
    }

    // -------------------------------------------------------------------------
    // 19. Real debugpy 1.8.20: `RestartSessionAsync` Cleanly Restarts & Hits Breakpoint Again
    // -------------------------------------------------------------------------

    [Fact]
    public async Task RealDebugpy_RestartSessionAsync_CleanlyRestartsAndHitsBreakpointOnFreshRun()
    {
        if (!TryLocateRealDebugpy(out var pythonExecutable, out var debugpyLibsDir))
        {
            if (OperatingSystem.IsMacOS() && Directory.Exists("/Users/token/.vscode/extensions"))
                Assert.Fail($"Expected real Microsoft debugpy 1.8.20 at '{LocalDebugpyLibsPath}' with python3.");
            return;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = cts.Token;

        var workspaceDir = Path.Combine(tempRoot.FullName, "py-restart");
        Directory.CreateDirectory(workspaceDir);

        var scriptPath = Path.Combine(workspaceDir, "restart_demo.py");
        // Line 1: import os
        // Line 2: (blank)
        // Line 3: print(f"DEBUGGEE_PID={os.getpid()}", flush=True)
        // Line 4: value = 77
        // Line 5: print(f"RESTART_VALUE={value}", flush=True)
        var pythonSource = string.Join('\n',
        [
            "import os",
            "",
            "print(f\"DEBUGGEE_PID={os.getpid()}\", flush=True)",
            "value = 77",
            "print(f\"RESTART_VALUE={value}\", flush=True)",
            "",
        ]);
        await File.WriteAllTextAsync(scriptPath, pythonSource, new UTF8Encoding(false), ct);

        var breakpoints = new BreakpointStore();
        breakpoints.AddOrUpdateBreakpoint(scriptPath, line: 5);

        var transport = new StdioProcessDapTransport(workspaceRoots: [workspaceDir]);
        await using var manager = new DebugSessionManager(breakpoints, transport);

        var session1 = await manager.StartSessionAsync(new DebugSessionStartOptions
        {
            Configuration = CreateRealDebugpyLaunchConfig("Python: Restartable", scriptPath, workspaceDir),
            Adapter = CreateRealDebugpyAdapter(pythonExecutable, debugpyLibsDir, workspaceDir),
            IsWorkspaceTrusted = true,
            WorkspaceRoot = workspaceDir,
            InitializationTimeout = TimeSpan.FromSeconds(25),
        }, ct);

        int adapterPid1 = session1.AdapterProcessId!.Value;
        var stop1 = await session1.WaitForStoppedAsync(afterPauseGeneration: 0, ct);
        Assert.Equal("breakpoint", stop1.Reason);

        int? debuggeePid1 = null;
        var pidDeadline1 = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTimeOffset.UtcNow < pidDeadline1)
        {
            var output1 = string.Concat(session1.OutputLog.Select(o => o.Output));
            debuggeePid1 = TryExtractPid(output1, "DEBUGGEE_PID=");
            if (debuggeePid1 is not null)
                break;
            await Task.Delay(25, ct);
        }
        Assert.NotNull(debuggeePid1);

        // Restart session cleanly (debugpy does not support native restart -> clean stop & relaunch).
        var session2 = await session1.RestartSessionAsync(ct);
        Assert.NotEqual(session1.Id, session2.Id);
        Assert.Equal(session1.Configuration.Name, session2.Configuration.Name);
        Assert.Equal(session1.Configuration.Program, session2.Configuration.Program);

        // First run's adapter & debuggee processes must already be terminated cleanly.
        await WaitUntilProcessExitedAsync(adapterPid1, TimeSpan.FromSeconds(5));
        await WaitUntilProcessExitedAsync(debuggeePid1!.Value, TimeSpan.FromSeconds(5));
        Assert.False(IsProcessAlive(adapterPid1), $"First debugpy.adapter {adapterPid1} leaked after restart!");
        Assert.False(IsProcessAlive(debuggeePid1.Value), $"First Python debuggee {debuggeePid1.Value} leaked after restart!");

        int adapterPid2 = session2.AdapterProcessId!.Value;
        var stop2 = await session2.WaitForStoppedAsync(afterPauseGeneration: 0, ct);
        Assert.Equal("breakpoint", stop2.Reason);

        var threads2 = await session2.GetThreadsAsync(cancellationToken: ct);
        int threadId2 = stop2.ThreadId ?? threads2.Value![0].Id;
        var stack2 = await session2.GetStackTraceAsync(threadId2, cancellationToken: ct);
        Assert.Equal(5, stack2.Value!.StackFrames[0].Line);

        var hoverVal = await session2.EvaluateHoverAsync("value", stack2.Value.StackFrames[0].Id, ct);
        Assert.Equal("77", hoverVal?.Result);

        await session2.ContinueAsync(threadId2, cancellationToken: ct);
        await session2.WaitForCompletionAsync(ct);

        Assert.True(session2.HasExited);
        Assert.Equal(0, session2.ExitCode);

        var output2 = string.Concat(session2.OutputLog.Select(o => o.Output));
        Assert.Contains("RESTART_VALUE=77", output2, StringComparison.Ordinal);
        int? debuggeePid2 = TryExtractPid(output2, "DEBUGGEE_PID=");
        Assert.NotNull(debuggeePid2);
        Assert.NotEqual(debuggeePid1.Value, debuggeePid2!.Value);

        await WaitUntilProcessExitedAsync(adapterPid2, TimeSpan.FromSeconds(5));
        await WaitUntilProcessExitedAsync(debuggeePid2.Value, TimeSpan.FromSeconds(5));
        Assert.False(IsProcessAlive(adapterPid2), $"Restarted debugpy.adapter {adapterPid2} leaked!");
        Assert.False(IsProcessAlive(debuggeePid2.Value), $"Restarted Python debuggee {debuggeePid2.Value} leaked!");
    }

    // -------------------------------------------------------------------------
    // 20. Protocol Tests: Native DAP Restart, Live Exception Sync, Bulk BP Toggles & Compound StopAll
    // -------------------------------------------------------------------------

    [Fact]
    public async Task DebugSessionManager_NativeRestart_LiveExceptionFilterSync_BulkBreakpointToggle_AndCompoundStopAll()
    {
        var filePath = Path.Combine(tempRoot.FullName, "native_restart.cs");
        File.WriteAllText(filePath, "var a = 1;\nvar b = 2;\n");

        var breakpoints = new BreakpointStore();
        breakpoints.AddOrUpdateBreakpoint(filePath, 1);
        breakpoints.AddOrUpdateBreakpoint(filePath, 2);

        await using var mock = new MockDapServer(deferStartResponseUntilConfigurationDone: true);
        mock.CustomRequestHandler = (command, _, _) =>
        {
            if (command == "initialize")
            {
                return Task.FromResult<JsonObject?>(new JsonObject
                {
                    ["supportsConfigurationDoneRequest"] = true,
                    ["supportsConditionalBreakpoints"] = true,
                    ["supportsRestartRequest"] = true,
                    ["supportsCompletionsRequest"] = true,
                    ["supportsSetVariable"] = true,
                    ["supportsTerminateRequest"] = true,
                    ["supportTerminateDebuggee"] = true,
                });
            }

            if (command == "completions")
            {
                return Task.FromResult<JsonObject?>(new JsonObject
                {
                    ["targets"] = new JsonArray
                    {
                        new JsonObject { ["label"] = "alpha", ["type"] = "variable", ["detail"] = "int" },
                    },
                });
            }

            return Task.FromResult<JsonObject?>(null);
        };

        await using var manager = new DebugSessionManager(breakpoints, mock.CreateTransport());
        var session = await manager.StartSessionAsync(new DebugSessionStartOptions
        {
            Configuration = new LaunchConfiguration("Native Restart Target", "mock", "launch", Program: filePath),
            Adapter = CreateSafeMockAdapterDescriptor(),
            IsWorkspaceTrusted = true,
        });

        Assert.True(session.SupportsRestartRequest);
        Assert.True(session.SupportsCompletionsRequest);

        // Live exception filter sync from BreakpointStore -> setExceptionBreakpoints.
        Assert.True(breakpoints.SetExceptionFilterEnabled("raised", true));
        await session.WaitForPendingBreakpointSyncAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var excArgs = mock.GetLastRequestArguments("setExceptionBreakpoints");
        Assert.NotNull(excArgs);
        Assert.Equal(["raised"], Assert.IsType<JsonArray>(excArgs!["filters"]).Select(n => n!.GetValue<string>()).ToArray());

        // SetAllBreakpointsEnabled(false) -> live syncs empty breakpoints array; re-enabling restores both lines.
        var disabledFiles = breakpoints.SetAllBreakpointsEnabled(false);
        Assert.Single(disabledFiles);
        await session.WaitForPendingBreakpointSyncAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(GetBreakpointLinesFromLastSetBreakpoints(mock));

        var reEnabledFiles = breakpoints.SetAllBreakpointsEnabled(true);
        Assert.Single(reEnabledFiles);
        await session.WaitForPendingBreakpointSyncAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([1, 2], GetBreakpointLinesFromLastSetBreakpoints(mock));

        // REPL completions via MockDapServer.
        var completions = await manager.GetCompletionsAsync(session.Id, "al", column: 3);
        var item = Assert.Single(completions);
        Assert.Equal("alpha", item.Label);
        Assert.Equal("variable", item.Type);

        // Native DAP `restart` keeps the same DebugSession and clears paused state.
        await mock.SendEventAsync("stopped", new JsonObject { ["reason"] = "breakpoint", ["threadId"] = 1 });
        await session.WaitForStoppedAsync(afterPauseGeneration: 0);
        Assert.True(session.IsPaused);

        var restarted = await manager.RestartSessionAsync(session.Id);
        Assert.Same(session, restarted);
        Assert.False(session.IsPaused);
        Assert.Equal(DebugSessionState.Running, session.State);
        Assert.Contains("restart", mock.ReceivedCommands);

        // RemoveAllBreakpoints clears store and sends empty array.
        Assert.Single(breakpoints.RemoveAllBreakpoints());
        await session.WaitForPendingBreakpointSyncAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(GetBreakpointLinesFromLastSetBreakpoints(mock));

        await manager.StopSessionAsync(session.Id);

        // Compound launch with stopAll: true stops peer sessions when one session stops.
        await using var mockA = new MockDapServer(deferStartResponseUntilConfigurationDone: true);
        await using var mockB = new MockDapServer(deferStartResponseUntilConfigurationDone: true);
        int startIndex = 0;
        var compoundTransport = new StreamDapTransport((adapter, cwd, ct) =>
        {
            int idx = Interlocked.Increment(ref startIndex);
            return idx == 1
                ? mockA.CreateTransport().StartAsync(adapter, cwd, ct)
                : mockB.CreateTransport().StartAsync(adapter, cwd, ct);
        });

        await using var compoundManager = new DebugSessionManager(new BreakpointStore(), compoundTransport);
        var cfgA = new LaunchConfiguration("API", "mock", "launch");
        var cfgB = new LaunchConfiguration("Worker", "mock", "launch");
        var compound = new LaunchCompoundConfiguration("Full Stack", ["API", "Worker"], StopAll: true);

        var compoundSessions = await compoundManager.StartCompoundAsync(
            compound,
            [cfgA, cfgB],
            cfg => new DebugSessionStartOptions
            {
                Configuration = cfg,
                Adapter = CreateSafeMockAdapterDescriptor(),
                IsWorkspaceTrusted = true,
            });

        Assert.Equal(2, compoundSessions.Count);
        await compoundManager.StopSessionAsync(compoundSessions[0].Id);
        await compoundSessions[1].WaitForCompletionAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(compoundSessions[1].IsDisconnected);
    }

    // -------------------------------------------------------------------------
    // 21. LaunchJsonParser Compounds + coreclr/netcoredbg Resolution + BreakpointStore Persistence
    // -------------------------------------------------------------------------

    [Fact]
    public async Task LaunchJsonParser_Compounds_CoreClrNetCoreDbgResolution_AndBreakpointStoreJsonPersistence()
    {
        var workspaceDir = Path.Combine(tempRoot.FullName, "pro-ws");
        Directory.CreateDirectory(workspaceDir);
        var programDll = Path.Combine(workspaceDir, "bin", "Debug", "net11.0", "App.dll");

        // 1) LaunchJsonParser: compounds + coreclr stopAtEntry/justMyCode + diagnostics.
        const string launchJsonc = """
            {
              "version": "0.2.0",
              "configurations": [
                {
                  "name": "C# API",
                  "type": "coreclr",
                  "request": "launch",
                  "program": "${workspaceFolder}/bin/Debug/net11.0/App.dll",
                  "args": ["--urls", "http://localhost:5000"],
                  "cwd": "${workspaceFolder}",
                  "stopAtEntry": true,
                  "justMyCode": false,
                  "env": {
                    "ASPNETCORE_ENVIRONMENT": "Development"
                  }
                },
                {
                  "name": "Python Worker",
                  "type": "debugpy",
                  "request": "launch",
                  "program": "${workspaceFolder}/worker.py"
                }
              ],
              "compounds": [
                {
                  "name": "API + Worker (${workspaceFolderBasename})",
                  "configurations": ["C# API", { "name": "Python Worker" }],
                  "stopAll": true,
                  "preLaunchTask": "build-all"
                }
              ]
            }
            """;

        var parsed = LaunchJsonParser.Parse(
            launchJsonc,
            new LaunchJsonVariableContext(WorkspaceFolder: workspaceDir));

        Assert.True(parsed.Succeeded, string.Join("; ", parsed.Diagnostics.Select(d => d.Message)));
        Assert.Equal(2, parsed.Configurations.Count);
        Assert.True(parsed.Configurations[0].StopOnEntry); // mapped from stopAtEntry
        var compound = Assert.Single(parsed.Compounds);
        Assert.Equal("API + Worker (pro-ws)", compound.Name);
        Assert.Equal(["C# API", "Python Worker"], compound.Configurations);
        Assert.True(compound.StopAll);
        Assert.Equal("build-all", compound.PreLaunchTask);

        // Unknown compound configuration produces explicit warning diagnostic.
        const string unknownRefLaunch = """
            {
              "version": "0.2.0",
              "configurations": [
                { "name": "Server", "type": "coreclr", "request": "launch" }
              ],
              "compounds": [
                { "name": "Broken Compound", "configurations": ["Server", "MissingConfig"] }
              ]
            }
            """;
        var warnParsed = LaunchJsonParser.Parse(unknownRefLaunch);
        Assert.True(warnParsed.Succeeded);
        Assert.Contains(warnParsed.Diagnostics, d => d.Code == LaunchJsonDiagnosticCode.UnknownCompoundConfiguration);

        // 2) coreclr / awa-coreclr adapter resolution priority:
        //    custom debuggerPath -> PATH -> /usr/local/bin/netcoredbg -> /opt/homebrew/bin/netcoredbg -> ~/.awacode/tools/netcoredbg
        var fakeHome = Path.Combine(tempRoot.FullName, "fake-home");
        var customPath = "/opt/custom/netcoredbg";
        var pathDir = "/opt/path-tools";
        var pathBin = Path.Combine(pathDir, OperatingSystem.IsWindows() ? "netcoredbg.exe" : "netcoredbg");
        var managedBin = Path.Combine(fakeHome, ".awacode", "tools", OperatingSystem.IsWindows() ? "netcoredbg.exe" : "netcoredbg");

        string? FakeEnv(string key) => key switch
        {
            "PATH" => pathDir,
            "HOME" => fakeHome,
            "USERPROFILE" => fakeHome,
            _ => null,
        };

        var awaCoreClrConfig = new LaunchConfiguration(
            Name: "AwA C# App",
            Type: "awa-coreclr",
            Request: "launch",
            Program: programDll,
            Args: ["--mode", "dev"],
            Cwd: workspaceDir,
            Env: new Dictionary<string, string> { ["DOTNET_ENVIRONMENT"] = "Development" },
            StopOnEntry: true,
            RawArguments: new JsonObject { ["debuggerPath"] = customPath });

        // Priority 1: custom debuggerPath wins over PATH & standard paths.
        var resCustom = DebugSessionManager.TryResolveAdapter(
            awaCoreClrConfig,
            workspaceDir,
            fileExistsProbe: p => p == customPath || p == pathBin || p == "/usr/local/bin/netcoredbg" || p == managedBin,
            environmentVariableLookup: FakeEnv);
        Assert.True(resCustom.Succeeded);
        Assert.Equal("coreclr", resCustom.Adapter!.AdapterType);
        Assert.Equal(customPath, resCustom.Adapter.Command);
        Assert.Equal(["--interpreter=vscode"], resCustom.Adapter.Args);
        var builtArgs = resCustom.NormalizedConfiguration!.BuildAdapterArguments();
        Assert.Equal("coreclr", builtArgs["type"]!.GetValue<string>());
        Assert.Equal(programDll, builtArgs["program"]!.GetValue<string>());
        Assert.True(builtArgs["stopAtEntry"]!.GetValue<bool>());
        Assert.True(builtArgs["justMyCode"]!.GetValue<bool>());
        Assert.Equal(workspaceDir, builtArgs["cwd"]!.GetValue<string>());

        // Priority 2: PATH wins when custom debuggerPath is absent.
        var noCustomConfig = parsed.Configurations[0];
        var resPath = DebugSessionManager.TryResolveAdapter(
            noCustomConfig,
            workspaceDir,
            fileExistsProbe: p => p == pathBin || p == "/usr/local/bin/netcoredbg" || p == managedBin,
            environmentVariableLookup: FakeEnv);
        Assert.True(resPath.Succeeded);
        Assert.Equal(pathBin, resPath.Adapter!.Command);
        Assert.Equal(["--interpreter=vscode"], resPath.Adapter.Args);
        Assert.False(resPath.NormalizedConfiguration!.BuildAdapterArguments()["justMyCode"]!.GetValue<bool>());

        // Priority 3/4/5: /usr/local/bin -> /opt/homebrew/bin -> ~/.awacode/tools/netcoredbg.
        if (!OperatingSystem.IsWindows())
        {
            var resUsrLocal = DebugSessionManager.TryResolveAdapter(
                noCustomConfig,
                workspaceDir,
                fileExistsProbe: p => p == "/usr/local/bin/netcoredbg" || p == "/opt/homebrew/bin/netcoredbg" || p == managedBin,
                environmentVariableLookup: FakeEnv);
            Assert.True(resUsrLocal.Succeeded);
            Assert.Equal("/usr/local/bin/netcoredbg", resUsrLocal.Adapter!.Command);

            var resHomebrew = DebugSessionManager.TryResolveAdapter(
                noCustomConfig,
                workspaceDir,
                fileExistsProbe: p => p == "/opt/homebrew/bin/netcoredbg" || p == managedBin,
                environmentVariableLookup: FakeEnv);
            Assert.True(resHomebrew.Succeeded);
            Assert.Equal("/opt/homebrew/bin/netcoredbg", resHomebrew.Adapter!.Command);
        }

        var resManaged = DebugSessionManager.TryResolveAdapter(
            noCustomConfig,
            workspaceDir,
            fileExistsProbe: p => p == managedBin,
            environmentVariableLookup: FakeEnv);
        Assert.True(resManaged.Succeeded);
        Assert.Equal(managedBin, resManaged.Adapter!.Command);

        // Missing netcoredbg produces clear, actionable error message (and StartSessionAsync throws AdapterLaunchFailed).
        var resMissing = DebugSessionManager.TryResolveAdapter(
            noCustomConfig,
            workspaceDir,
            fileExistsProbe: _ => false,
            environmentVariableLookup: FakeEnv);
        Assert.False(resMissing.Succeeded);
        Assert.Null(resMissing.Adapter);
        Assert.Contains("netcoredbg", resMissing.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("debuggerPath", resMissing.ErrorMessage!, StringComparison.Ordinal);
        Assert.Contains(".awacode/tools/netcoredbg", resMissing.ErrorMessage!, StringComparison.Ordinal);

        // Verify StartSessionAsync with Adapter omitted rejects missing netcoredbg with actionable error when not installed.
        if (DebugSessionManager.LocateNetCoreDbg(noCustomConfig) is null)
        {
            await using var noAdapterMgr = new DebugSessionManager(new BreakpointStore());
            var startEx = await Assert.ThrowsAsync<DebugSessionStartException>(() => noAdapterMgr.StartSessionAsync(
                new DebugSessionStartOptions
                {
                    Configuration = noCustomConfig,
                    IsWorkspaceTrusted = true,
                    WorkspaceRoot = workspaceDir,
                }));
            Assert.Equal(DebugSessionStartFailureReason.AdapterLaunchFailed, startEx.Reason);
            Assert.Contains("netcoredbg", startEx.Message, StringComparison.OrdinalIgnoreCase);
        }

        // Verify python/debugpy & pwa-node/node resolution paths remain intact.
        var nodeDir = Path.Combine(tempRoot.FullName, "node-bin");
        var nodePath = Path.Combine(nodeDir, OperatingSystem.IsWindows() ? "node.exe" : "node");
        var serverPath = Path.Combine(nodeDir, "dapDebugServer.js");
        var resNode = DebugSessionManager.TryResolveAdapter(
            new LaunchConfiguration("Node App", "pwa-node", "launch", Program: Path.Combine(workspaceDir, "index.js"),
                RawArguments: new JsonObject { ["debuggerPath"] = serverPath }),
            workspaceDir,
            fileExistsProbe: p => p == nodePath || p == serverPath,
            environmentVariableLookup: key => key == "PATH" ? nodeDir : null);
        Assert.True(resNode.Succeeded);
        Assert.Equal("pwa-node", resNode.Adapter!.AdapterType);
        Assert.Equal(nodePath, resNode.Adapter.Command);
        Assert.Equal([serverPath], resNode.Adapter.Args);

        // Official native extension adapter types: awa-node, awa-debugpy, awa-delve, awa-lldb.
        var resAwaNode = DebugSessionManager.TryResolveAdapter(
            new LaunchConfiguration("TS App", "awa-node", "launch", Program: Path.Combine(workspaceDir, "index.ts"),
                RawArguments: new JsonObject { ["debuggerPath"] = serverPath }),
            workspaceDir,
            fileExistsProbe: p => p == nodePath || p == serverPath,
            environmentVariableLookup: key => key == "PATH" ? nodeDir : null);
        Assert.True(resAwaNode.Succeeded);
        Assert.Equal("pwa-node", resAwaNode.Adapter!.AdapterType);

        var pyExe = Path.Combine(nodeDir, OperatingSystem.IsWindows() ? "python.exe" : "python3");
        var resAwaPy = DebugSessionManager.TryResolveAdapter(
            new LaunchConfiguration("Py App", "awa-debugpy", "launch", Program: Path.Combine(workspaceDir, "app.py"),
                RawArguments: new JsonObject { ["python"] = pyExe }),
            workspaceDir,
            fileExistsProbe: p => p == pyExe,
            environmentVariableLookup: _ => null);
        Assert.True(resAwaPy.Succeeded);
        Assert.Equal("debugpy", resAwaPy.Adapter!.AdapterType);
        Assert.Equal(["-m", "debugpy.adapter"], resAwaPy.Adapter.Args);

        var dlvPath = Path.Combine(nodeDir, OperatingSystem.IsWindows() ? "dlv.exe" : "dlv");
        var resDelve = DebugSessionManager.TryResolveAdapter(
            new LaunchConfiguration("Go App", "awa-delve", "launch", Program: workspaceDir,
                RawArguments: new JsonObject { ["dlvPath"] = dlvPath }),
            workspaceDir,
            fileExistsProbe: p => p == dlvPath,
            environmentVariableLookup: _ => null);
        Assert.True(resDelve.Succeeded);
        Assert.Equal("go", resDelve.Adapter!.AdapterType);
        Assert.Equal(dlvPath, resDelve.Adapter.Command);
        Assert.Equal(["dap"], resDelve.Adapter.Args);

        var lldbPath = Path.Combine(nodeDir, OperatingSystem.IsWindows() ? "lldb-dap.exe" : "lldb-dap");
        var resLldb = DebugSessionManager.TryResolveAdapter(
            new LaunchConfiguration("Rust App", "awa-lldb", "launch", Program: Path.Combine(workspaceDir, "target", "debug", "app"),
                RawArguments: new JsonObject { ["debuggerPath"] = lldbPath }),
            workspaceDir,
            fileExistsProbe: p => p == lldbPath,
            environmentVariableLookup: _ => null);
        Assert.True(resLldb.Succeeded);
        Assert.Equal("lldb", resLldb.Adapter!.AdapterType);
        Assert.Equal(lldbPath, resLldb.Adapter.Command);

        if (TryLocateRealDebugpy(out _, out _))
        {
            var resPy = DebugSessionManager.TryResolveAdapter(parsed.Configurations[1], workspaceDir);
            Assert.True(resPy.Succeeded);
            Assert.Equal("debugpy", resPy.Adapter!.AdapterType);
            Assert.Equal(["-m", "debugpy.adapter"], resPy.Adapter.Args);
        }

        // 3) BreakpointStore reflection-free JSON persistence & atomic SaveToFileAsync / LoadFromFileAsync round-trip.
        var fileA = Path.Combine(workspaceDir, "a.py");
        var fileB = Path.Combine(workspaceDir, "b.cs");
        File.WriteAllText(fileA, "x = 1\ny = 2\n");
        File.WriteAllText(fileB, "var z = 3;\n");

        var store1 = new BreakpointStore();
        store1.AddOrUpdateBreakpoint(fileA, line: 1, enabled: true, condition: "x > 0", hitCondition: "2");
        store1.AddOrUpdateBreakpoint(fileA, line: 2, enabled: false, logMessage: "y={y}");
        store1.AddOrUpdateBreakpoint(fileB, line: 1, column: 5, enabled: true);
        store1.SetExceptionFilterEnabled("raised", true);
        store1.SetExceptionFilterEnabled("userUnhandled", true);

        var json = store1.SerializeToJson();
        Assert.Contains("\"condition\": \"x > 0\"", json, StringComparison.Ordinal);
        Assert.Contains("\"hitCondition\": \"2\"", json, StringComparison.Ordinal);
        Assert.Contains("\"logMessage\": \"y={y}\"", json, StringComparison.Ordinal);
        Assert.Contains("\"userUnhandled\"", json, StringComparison.Ordinal);

        var persistPath = Path.Combine(workspaceDir, ".awacode", "breakpoints.json");
        await store1.SaveToFileAsync(persistPath);
        Assert.True(File.Exists(persistPath));
        // Atomic rename leaves zero temporary files behind.
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(persistPath)!, "*.tmp"));

        var store2 = new BreakpointStore();
        Assert.False(await store2.LoadFromFileAsync(Path.Combine(workspaceDir, "does-not-exist.json")));
        Assert.True(await store2.LoadFromFileAsync(persistPath));

        var restoredA = store2.GetBreakpointsForFile(fileA);
        Assert.Equal(2, restoredA.Count);
        Assert.Equal(1, restoredA[0].Line);
        Assert.True(restoredA[0].Enabled);
        Assert.Equal("x > 0", restoredA[0].Condition);
        Assert.Equal("2", restoredA[0].HitCondition);
        Assert.Null(restoredA[0].LogMessage);

        Assert.Equal(2, restoredA[1].Line);
        Assert.False(restoredA[1].Enabled);
        Assert.Equal("y={y}", restoredA[1].LogMessage);

        var restoredB = Assert.Single(store2.GetBreakpointsForFile(fileB));
        Assert.Equal(1, restoredB.Line);
        Assert.Equal(5, restoredB.Column);
        Assert.True(restoredB.Enabled);

        Assert.Equal(["raised", "userUnhandled"], store2.GetEnabledExceptionFilters());

        // Also test direct LoadFromJson round-trip on a third store.
        var store3 = new BreakpointStore();
        store3.LoadFromJson(json);
        Assert.Equal(2, store3.GetBreakpointsForFile(fileA).Count);
        Assert.Equal(["raised", "userUnhandled"], store3.GetEnabledExceptionFilters());
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static LaunchConfiguration CreateRealDebugpyLaunchConfig(
        string name,
        string scriptPath,
        string workspaceDir) =>
        new(
            Name: name,
            Type: "debugpy",
            Request: "launch",
            Program: scriptPath,
            Cwd: workspaceDir,
            Console: "internalConsole",
            Env: new Dictionary<string, string>(StringComparer.Ordinal) { ["PYTHONUTF8"] = "1" },
            RawArguments: new JsonObject { ["justMyCode"] = true });

    private static DapAdapterDescriptor CreateRealDebugpyAdapter(
        string pythonExecutable,
        string debugpyLibsDir,
        string workspaceDir) =>
        new(
            AdapterType: "debugpy",
            Command: pythonExecutable,
            Args: ["-m", "debugpy.adapter"],
            Environment: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["PYTHONPATH"] = debugpyLibsDir,
                ["PYTHONUTF8"] = "1",
            },
            WorkingDirectory: workspaceDir);

    private static DapAdapterDescriptor CreateSafeMockAdapterDescriptor(
        IReadOnlyDictionary<string, string>? environment = null) =>
        new(
            AdapterType: "mock",
            Command: OperatingSystem.IsWindows() ? @"C:\Program Files\MockDap\adapter.exe" : "/opt/awacode-mock/dap-adapter",
            Args: ["--stdio"],
            Environment: environment);

    private static int[] GetBreakpointLinesFromLastSetBreakpoints(MockDapServer mock)
    {
        var args = mock.GetLastRequestArguments("setBreakpoints");
        Assert.NotNull(args);
        var arr = Assert.IsType<JsonArray>(args!["breakpoints"]);
        var lines = new int[arr.Count];
        for (int i = 0; i < arr.Count; i++)
            lines[i] = arr[i]!["line"]!.GetValue<int>();
        return lines;
    }

    private static bool TryLocateRealDebugpy(out string pythonExecutable, out string debugpyLibsDir)
    {
        debugpyLibsDir = LocalDebugpyLibsPath;
        pythonExecutable = string.Empty;

        if (!Directory.Exists(Path.Combine(debugpyLibsDir, "debugpy")))
            return false;

        string[] candidates =
        [
            "/usr/local/bin/python3",
            "/opt/homebrew/bin/python3",
            "/usr/bin/python3",
        ];

        for (int i = 0; i < candidates.Length; i++)
        {
            if (File.Exists(candidates[i]))
            {
                pythonExecutable = candidates[i];
                return true;
            }
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = Path.Combine(dir, "python3");
                if (File.Exists(candidate))
                {
                    pythonExecutable = candidate;
                    return true;
                }
            }
        }

        return false;
    }

    private static int? TryExtractPid(string output, string prefix)
    {
        int idx = output.IndexOf(prefix, StringComparison.Ordinal);
        if (idx < 0)
            return null;
        idx += prefix.Length;
        int end = idx;
        while (end < output.Length && char.IsAsciiDigit(output[end]))
            end++;
        return int.TryParse(output.AsSpan(idx, end - idx), out var pid) ? pid : null;
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static async Task WaitUntilProcessExitedAsync(int pid, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout && IsProcessAlive(pid))
            await Task.Delay(50);
    }

    public void Dispose()
    {
        try
        {
            if (tempRoot.Exists)
                tempRoot.Delete(recursive: true);
        }
        catch
        {
        }
    }

    /// <summary>
    /// Stream wrapper returning at most <see cref="maxBytesPerRead"/> bytes per read to stress DAP framing.
    /// </summary>
    private sealed class ChunkedReadStream(byte[] data, int maxBytesPerRead) : Stream
    {
        private int position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int remaining = data.Length - position;
            if (remaining <= 0)
                return 0;
            int toRead = Math.Min(Math.Min(count, maxBytesPerRead), remaining);
            Buffer.BlockCopy(data, position, buffer, offset, toRead);
            position += toRead;
            return toRead;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int remaining = data.Length - position;
            if (remaining <= 0)
                return ValueTask.FromResult(0);
            int toRead = Math.Min(Math.Min(buffer.Length, maxBytesPerRead), remaining);
            data.AsSpan(position, toRead).CopyTo(buffer.Span);
            position += toRead;
            return ValueTask.FromResult(toRead);
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>
    /// Controllable in-memory DAP server backed by <see cref="Pipe"/> streams for protocol boundary and fault-injection tests.
    /// </summary>
    private sealed class MockDapServer : IAsyncDisposable
    {
        private readonly Pipe clientToServer = new();
        private readonly Pipe serverToClient = new();
        private readonly Stream serverReadStream;
        private readonly Stream serverWriteStream;
        private readonly Stream clientReadStream;
        private readonly Stream clientWriteStream;
        private readonly SemaphoreSlim writeLock = new(1, 1);
        private readonly CancellationTokenSource cts = new();
        private readonly bool deferStartResponseUntilConfigurationDone;
        private readonly ConcurrentQueue<string> receivedCommands = new();
        private readonly ConcurrentDictionary<string, JsonObject> lastArgsByCommand = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> pendingReverseRequests = new();
        private readonly Task loopTask;

        private int serverSeq;
        private int? deferredStartRequestSeq;
        private string? deferredStartCommand;
        private int nextBreakpointId = 1;

        public MockDapServer(bool deferStartResponseUntilConfigurationDone = true)
        {
            this.deferStartResponseUntilConfigurationDone = deferStartResponseUntilConfigurationDone;
            serverReadStream = clientToServer.Reader.AsStream();
            serverWriteStream = serverToClient.Writer.AsStream();
            clientReadStream = serverToClient.Reader.AsStream();
            clientWriteStream = clientToServer.Writer.AsStream();

            loopTask = Task.Run(() => RunServerLoopAsync(cts.Token));
        }

        public IReadOnlyList<string> ReceivedCommands => receivedCommands.ToArray();

        public Func<string, JsonElement?, CancellationToken, Task<JsonObject?>>? CustomRequestHandler { get; set; }

        public JsonObject? GetLastRequestArguments(string command) =>
            lastArgsByCommand.TryGetValue(command, out var args)
                ? (JsonObject)args.DeepClone()
                : null;

        public IDapTransport CreateTransport() => new StreamDapTransport(
            input: clientReadStream,
            output: clientWriteStream,
            disposeAsync: () =>
            {
                try { clientToServer.Writer.Complete(); } catch { }
                try { serverToClient.Reader.Complete(); } catch { }
                return ValueTask.CompletedTask;
            });

        public async Task SendEventAsync(string eventName, JsonObject? body = null)
        {
            var ev = new JsonObject
            {
                ["seq"] = Interlocked.Increment(ref serverSeq),
                ["type"] = "event",
                ["event"] = eventName,
            };
            if (body is not null)
                ev["body"] = body.DeepClone();
            await WriteMessageAsync(ev).ConfigureAwait(false);
        }

        public async Task<JsonElement> SendReverseRequestAsync(string command, JsonObject? arguments = null)
        {
            int seq = Interlocked.Increment(ref serverSeq);
            var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            pendingReverseRequests[seq] = tcs;

            var req = new JsonObject
            {
                ["seq"] = seq,
                ["type"] = "request",
                ["command"] = command,
            };
            if (arguments is not null)
                req["arguments"] = arguments.DeepClone();

            await WriteMessageAsync(req).ConfigureAwait(false);
            return await tcs.Task.ConfigureAwait(false);
        }

        public void SimulateAbruptDisconnect()
        {
            try { cts.Cancel(); } catch { }
            try { serverToClient.Writer.Complete(); } catch { }
            try { clientToServer.Reader.Complete(); } catch { }
        }

        private async Task RunServerLoopAsync(CancellationToken ct)
        {
            var reader = new DapFrameReader(serverReadStream);
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var payload = await reader.ReadMessageAsync(ct).ConfigureAwait(false);
                    if (payload is null)
                        break;

                    using var doc = JsonDocument.Parse(payload);
                    var root = doc.RootElement.Clone();
                    var type = root.GetProperty("type").GetString();

                    if (type == "response")
                    {
                        int reqSeq = root.GetProperty("request_seq").GetInt32();
                        if (pendingReverseRequests.TryRemove(reqSeq, out var tcs))
                            tcs.TrySetResult(root);
                        continue;
                    }

                    if (type == "request")
                    {
                        // Handle each request asynchronously so delayed custom handlers do not block subsequent requests.
                        _ = Task.Run(() => HandleClientRequestAsync(root, ct), ct);
                    }
                }
            }
            catch
            {
                // Clean shutdown or simulated EOF.
            }
        }

        private async Task HandleClientRequestAsync(JsonElement root, CancellationToken ct)
        {
            int reqSeq = root.GetProperty("seq").GetInt32();
            string command = root.GetProperty("command").GetString() ?? string.Empty;
            JsonElement? args = root.TryGetProperty("arguments", out var argsProp) ? argsProp : null;

            receivedCommands.Enqueue(command);
            if (args is { ValueKind: JsonValueKind.Object } argsObj)
            {
                if (JsonNode.Parse(argsObj.GetRawText()) is JsonObject parsedObj)
                    lastArgsByCommand[command] = parsedObj;
            }

            if (CustomRequestHandler is { } custom)
            {
                var customBody = await custom(command, args, ct).ConfigureAwait(false);
                if (customBody is not null)
                {
                    await SendResponseAsync(reqSeq, command, success: true, body: customBody).ConfigureAwait(false);
                    return;
                }
            }

            switch (command)
            {
                case "initialize":
                    await SendResponseAsync(reqSeq, command, success: true, body: new JsonObject
                    {
                        ["supportsConfigurationDoneRequest"] = true,
                        ["supportsConditionalBreakpoints"] = true,
                        ["supportsTerminateRequest"] = true,
                        ["supportTerminateDebuggee"] = true,
                    }).ConfigureAwait(false);
                    break;

                case "launch":
                case "attach":
                    if (deferStartResponseUntilConfigurationDone)
                    {
                        deferredStartRequestSeq = reqSeq;
                        deferredStartCommand = command;
                        await SendEventAsync("initialized").ConfigureAwait(false);
                    }
                    else
                    {
                        await SendResponseAsync(reqSeq, command, success: true, body: new JsonObject()).ConfigureAwait(false);
                        await SendEventAsync("initialized").ConfigureAwait(false);
                    }
                    break;

                case "setBreakpoints":
                {
                    var verifiedArray = new JsonArray();
                    string? sourcePath = args is { ValueKind: JsonValueKind.Object } a &&
                                         a.TryGetProperty("source", out var sProp) &&
                                         sProp.ValueKind == JsonValueKind.Object &&
                                         sProp.TryGetProperty("path", out var pProp)
                        ? pProp.GetString()
                        : null;

                    if (args is { ValueKind: JsonValueKind.Object } ao &&
                        ao.TryGetProperty("breakpoints", out var bpsProp) &&
                        bpsProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var bp in bpsProp.EnumerateArray())
                        {
                            int line = bp.GetProperty("line").GetInt32();
                            var v = new JsonObject
                            {
                                ["id"] = Interlocked.Increment(ref nextBreakpointId),
                                ["verified"] = true,
                                ["line"] = line,
                            };
                            if (sourcePath is not null)
                                v["source"] = new JsonObject { ["path"] = sourcePath };
                            verifiedArray.Add(v);
                        }
                    }

                    await SendResponseAsync(reqSeq, command, success: true, body: new JsonObject
                    {
                        ["breakpoints"] = verifiedArray,
                    }).ConfigureAwait(false);
                    break;
                }

                case "configurationDone":
                    await SendResponseAsync(reqSeq, command, success: true, body: new JsonObject()).ConfigureAwait(false);
                    if (deferredStartRequestSeq is { } startSeq && deferredStartCommand is { } startCmd)
                    {
                        deferredStartRequestSeq = null;
                        deferredStartCommand = null;
                        await SendResponseAsync(startSeq, startCmd, success: true, body: new JsonObject())
                            .ConfigureAwait(false);
                    }
                    break;

                case "threads":
                    await SendResponseAsync(reqSeq, command, success: true, body: new JsonObject
                    {
                        ["threads"] = new JsonArray
                        {
                            new JsonObject { ["id"] = 1, ["name"] = "MainThread" },
                        },
                    }).ConfigureAwait(false);
                    break;

                case "continue":
                    await SendResponseAsync(reqSeq, command, success: true, body: new JsonObject
                    {
                        ["allThreadsContinued"] = true,
                    }).ConfigureAwait(false);
                    break;

                case "disconnect":
                    await SendResponseAsync(reqSeq, command, success: true, body: new JsonObject()).ConfigureAwait(false);
                    serverToClient.Writer.Complete();
                    break;

                default:
                    await SendResponseAsync(reqSeq, command, success: true, body: new JsonObject()).ConfigureAwait(false);
                    break;
            }
        }

        private Task SendResponseAsync(int requestSeq, string command, bool success, JsonObject? body = null)
        {
            var resp = new JsonObject
            {
                ["seq"] = Interlocked.Increment(ref serverSeq),
                ["type"] = "response",
                ["request_seq"] = requestSeq,
                ["success"] = success,
                ["command"] = command,
            };
            if (body is not null)
                resp["body"] = body;
            return WriteMessageAsync(resp);
        }

        private async Task WriteMessageAsync(JsonObject obj)
        {
            var payload = DapProtocolFramer.SerializeJsonObject(obj);
            await writeLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await DapProtocolFramer.WriteFrameAsync(serverWriteStream, payload).ConfigureAwait(false);
            }
            catch
            {
                // Pipe may be closed during teardown.
            }
            finally
            {
                writeLock.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            try { cts.Cancel(); } catch { }
            try { serverToClient.Writer.Complete(); } catch { }
            try { clientToServer.Writer.Complete(); } catch { }
            try { serverToClient.Reader.Complete(); } catch { }
            try { clientToServer.Reader.Complete(); } catch { }
            try { await loopTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            cts.Dispose();
            writeLock.Dispose();
        }
    }
}

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.LanguageServices;
using AwA.Code.Core.Tasks;

namespace AwA.Code.Tests;

public sealed class TaskRunnerTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-tasks-test-");

    public void Dispose()
    {
        try
        {
            if (tempRoot.Exists)
                tempRoot.Delete(recursive: true);
        }
        catch (Exception)
        {
        }
    }

    private string WorkspacePath => tempRoot.FullName;

    private string CreateFile(string relativePath, string content = "")
    {
        var full = Path.Combine(WorkspacePath, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content.ReplaceLineEndings("\n"));
        return full;
    }

    private static TaskExecutionOptions TrustedOptions(
        string? planId = null,
        int maxConcurrency = 4,
        TimeSpan? backgroundReadyTimeout = null,
        TaskVariableContext? variableContext = null,
        bool reuseRunningBackgroundTasks = true) =>
        new()
        {
            IsWorkspaceTrusted = true,
            PlanId = planId,
            MaxConcurrency = maxConcurrency,
            BackgroundReadyTimeout = backgroundReadyTimeout ?? TimeSpan.FromSeconds(10),
            VariableContext = variableContext,
            ReuseRunningBackgroundTasks = reuseRunningBackgroundTasks,
        };

    // -------------------------------------------------------------------------
    // 1. JSONC Parsing, Unsupported Fields, Unknown Types, & Env Policy
    // -------------------------------------------------------------------------

    [Fact]
    public void TasksJsonParser_ParsesJsonc_RejectsUnknownTypesAndDangerousEnv_AndReportsUnsupportedFields()
    {
        const string jsonc = """
        {
            // VS Code tasks.json with comments and trailing commas
            "version": "2.0.0",
            "inputs": [{ "id": "unused", "type": "promptString" }], // unsupported top-level field
            "tasks": [
                {
                    "label": "build-ts",
                    "detail": "Compile TypeScript",
                    "type": "process",
                    "command": "/usr/bin/env",
                    "args": ["echo", "building"],
                    "options": {
                        "cwd": "${workspaceFolder}",
                        "env": {
                            "BUILD_MODE": "release",
                            "LD_PRELOAD": "/tmp/evil.so",
                            "DYLD_INSERT_LIBRARIES": "/tmp/evil.dylib",
                            "NODE_OPTIONS": "--require /tmp/evil.js",
                            "DOTNET_STARTUP_HOOKS": "/tmp/evil.dll",
                            "PYTHONSTARTUP": "/tmp/evil.py",
                        },
                        "unsupportedOpt": true,
                    },
                    "group": {
                        "kind": "build",
                        "isDefault": true,
                    },
                    "dependsOn": ["lint", "codegen"],
                    "dependsOrder": "sequence",
                    "presentation": {
                        "reveal": "silent",
                        "panel": "dedicated",
                        "unsupportedPresentationOpt": true, // unsupported presentation field
                    },
                    "problemMatcher": [
                        "$tsc",
                        {
                            "owner": "custom-tool",
                            "source": "mytool",
                            "fileLocation": ["relative", "${workspaceFolder}"],
                            "pattern": {
                                "regexp": "^(.+):(\\d+):(\\d+)\\s+(error|warning)\\s+(E\\d+):\\s+(.*)$",
                                "file": 1,
                                "line": 2,
                                "column": 3,
                                "severity": 4,
                                "code": 5,
                                "message": 6,
                            },
                            "background": {
                                "activeOnStart": true,
                                "beginsPattern": "^START$",
                                "endsPattern": "^DONE$",
                            },
                        },
                    ],
                    "runOptions": { "runOn": "folderOpen" }, // unsupported task field
                },
                {
                    /* Unknown task type must NOT silently downgrade to shell! */
                    "label": "npm-build",
                    "type": "npm",
                    "script": "build",
                },
                {
                    "label": "gulp-task",
                    "type": "gulp",
                    "task": "default",
                },
                {
                    "label": "missing-type-task",
                    "command": "echo oops",
                },
                {
                    "label": "watch-server",
                    "type": "shell",
                    "command": "echo ready",
                    "isBackground": true,
                    "group": "test",
                    "dependsOn": "build-ts",
                    "problemMatcher": "$tsc-watch",
                },
            ],
        }
        """;

        var result = TasksJsonParser.Parse(jsonc, WorkspacePath);

        Assert.True(result.Succeeded);
        Assert.Equal("2.0.0", result.Version);

        // Only valid process/shell tasks appear in Tasks; npm / gulp / missing-type are NEVER converted to shell.
        Assert.Equal(2, result.Tasks.Count);
        Assert.DoesNotContain(result.Tasks, t => t.Label is "npm-build" or "gulp-task" or "missing-type-task");

        var buildTask = Assert.Single(result.Tasks, t => t.Label == "build-ts");
        Assert.Equal(TaskExecutionType.Process, buildTask.ExecutionType);
        Assert.Equal("Compile TypeScript", buildTask.Detail);
        Assert.Equal(TaskGroupKind.Build, buildTask.Group);
        Assert.True(buildTask.IsDefaultGroup);
        Assert.Equal(TaskDependsOrder.Sequence, buildTask.DependsOrder);
        Assert.Equal(["lint", "codegen"], buildTask.DependsOn);
        Assert.Equal(TaskRevealKind.Silent, buildTask.RevealKind);
        Assert.Equal(TaskRevealKind.Silent, buildTask.Presentation.Reveal);
        Assert.Equal(TaskPanelKind.Dedicated, buildTask.Presentation.Panel);
        Assert.Equal(2, buildTask.ProblemMatchers.Count);
        Assert.Equal("^START$", buildTask.BackgroundBeginsPattern);
        Assert.Equal("^DONE$", buildTask.BackgroundEndsPattern);
        Assert.True(buildTask.BackgroundActiveOnStart);

        // Stable deterministic ID across repeated parses.
        var reparsed = TasksJsonParser.Parse(jsonc, WorkspacePath);
        Assert.Equal(buildTask.Id, reparsed.Tasks.Single(t => t.Label == "build-ts").Id);

        // Dangerous env vars stripped while safe env var preserved.
        Assert.NotNull(buildTask.Environment);
        Assert.Equal("release", buildTask.Environment!["BUILD_MODE"]);
        Assert.DoesNotContain("LD_PRELOAD", buildTask.Environment.Keys);
        Assert.DoesNotContain("DYLD_INSERT_LIBRARIES", buildTask.Environment.Keys);
        Assert.DoesNotContain("NODE_OPTIONS", buildTask.Environment.Keys);
        Assert.DoesNotContain("DOTNET_STARTUP_HOOKS", buildTask.Environment.Keys);
        Assert.DoesNotContain("PYTHONSTARTUP", buildTask.Environment.Keys);

        // Watch task parsed cleanly with $tsc-watch background patterns.
        var watchTask = Assert.Single(result.Tasks, t => t.Label == "watch-server");
        Assert.Equal(TaskExecutionType.Shell, watchTask.ExecutionType);
        Assert.True(watchTask.IsBackground);
        Assert.Equal(TaskGroupKind.Test, watchTask.Group);
        Assert.False(watchTask.IsDefaultGroup);
        Assert.Equal(["build-ts"], watchTask.DependsOn);
        Assert.NotNull(watchTask.BackgroundBeginsPattern);
        Assert.NotNull(watchTask.BackgroundEndsPattern);

        // Unsupported tasks explicitly cataloged.
        Assert.Equal(3, result.UnsupportedTasks.Count);
        Assert.Contains(result.UnsupportedTasks, u => u.Label == "npm-build" && u.RawType == "npm" && u.Code == TaskParseDiagnosticCode.UnsupportedTaskType);
        Assert.Contains(result.UnsupportedTasks, u => u.Label == "gulp-task" && u.RawType == "gulp" && u.Code == TaskParseDiagnosticCode.UnsupportedTaskType);
        Assert.Contains(result.UnsupportedTasks, u => u.Label == "missing-type-task" && u.Code == TaskParseDiagnosticCode.MissingTaskType);

        // Explicit diagnostics recorded for unsupported fields, unknown types, and disallowed env vars.
        Assert.Contains(result.Diagnostics, d => d.Code == TaskParseDiagnosticCode.UnsupportedField && d.FieldName == "inputs");
        Assert.Contains(result.Diagnostics, d => d.Code == TaskParseDiagnosticCode.UnsupportedField && d.FieldName == "runOptions");
        Assert.DoesNotContain(result.Diagnostics, d => d.FieldName == "presentation.panel");
        Assert.Contains(result.Diagnostics, d => d.Code == TaskParseDiagnosticCode.UnsupportedField && d.FieldName == "presentation.unsupportedPresentationOpt");
        Assert.Contains(result.Diagnostics, d => d.Code == TaskParseDiagnosticCode.UnsupportedField && d.FieldName == "options.unsupportedOpt");
        Assert.Contains(result.Diagnostics, d => d.Code == TaskParseDiagnosticCode.DisallowedEnvironmentVariable && d.FieldName == "options.env.LD_PRELOAD");
        Assert.Contains(result.Diagnostics, d => d.Code == TaskParseDiagnosticCode.DisallowedEnvironmentVariable && d.FieldName == "options.env.DYLD_INSERT_LIBRARIES");
        Assert.Contains(result.Diagnostics, d => d.Code == TaskParseDiagnosticCode.DisallowedEnvironmentVariable && d.FieldName == "options.env.NODE_OPTIONS");
        Assert.Contains(result.Diagnostics, d => d.Code == TaskParseDiagnosticCode.DisallowedEnvironmentVariable && d.FieldName == "options.env.DOTNET_STARTUP_HOOKS");
        Assert.Contains(result.Diagnostics, d => d.Code == TaskParseDiagnosticCode.DisallowedEnvironmentVariable && d.FieldName == "options.env.PYTHONSTARTUP");
    }

    // -------------------------------------------------------------------------
    // 2. Variable Resolver
    // -------------------------------------------------------------------------

    [Fact]
    public void TaskVariableResolver_ExpandsAllSupportedVariables_AndDiagnosesMissingActiveFile()
    {
        var activeFile = CreateFile("src/components/Editor.tsx", "export const x = 1;\n");
        var context = new TaskVariableContext(
            WorkspaceFolder: WorkspacePath,
            ActiveFile: activeFile,
            LineNumber: 42,
            EnvironmentVariables: new Dictionary<string, string>
            {
                ["MY_TOKEN"] = "hello-world",
                ["INDIRECT"] = "${env:SECRET}",
                ["SECRET"] = "must-not-expand",
            });

        var template =
            "ws=${workspaceFolder}|base=${workspaceFolderBasename}|file=${file}|" +
            "fb=${fileBasename}|stem=${fileBasenameNoExtension}|dir=${fileDirname}|" +
            "ext=${fileExtname}|rel=${relativeFile}|reldir=${relativeFileDirname}|" +
            "line=${lineNumber}|sep=${pathSeparator}|env=${env:MY_TOKEN}|nonrec=${env:INDIRECT}";

        var resolved = TaskVariableResolver.ResolveString(template, context);

        Assert.True(resolved.Succeeded);
        Assert.Empty(resolved.Diagnostics);

        var expectedWs = Path.TrimEndingDirectorySeparator(Path.GetFullPath(WorkspacePath));
        var expectedWsBase = Path.GetFileName(expectedWs);
        var expectedRelFile = Path.Combine("src", "components", "Editor.tsx");
        var expectedRelDir = Path.Combine("src", "components");
        var expectedDir = Path.GetDirectoryName(Path.GetFullPath(activeFile))!;

        var expected =
            $"ws={expectedWs}|base={expectedWsBase}|file={Path.GetFullPath(activeFile)}|" +
            $"fb=Editor.tsx|stem=Editor|dir={expectedDir}|" +
            $"ext=.tsx|rel={expectedRelFile}|reldir={expectedRelDir}|" +
            $"line=42|sep={Path.DirectorySeparatorChar}|env=hello-world|nonrec=${{env:SECRET}}";

        Assert.Equal(expected, resolved.Value);

        // Missing active file must emit explicit diagnostic and never fabricate a path.
        var noFileContext = new TaskVariableContext(WorkspaceFolder: WorkspacePath, ActiveFile: null, LineNumber: null);
        var missingFileResult = TaskVariableResolver.ResolveString("compile ${file} at ${lineNumber}", noFileContext);

        Assert.False(missingFileResult.Succeeded);
        Assert.Contains(missingFileResult.Diagnostics, d => d.Code == TaskVariableDiagnosticCode.MissingActiveFile && d.VariableToken == "${file}");
        Assert.Contains(missingFileResult.Diagnostics, d => d.Code == TaskVariableDiagnosticCode.MissingLineNumber && d.VariableToken == "${lineNumber}");
    }

    // -------------------------------------------------------------------------
    // 3. DAG Planner: Cycles, Missing Dependencies, Diamond Deduplication, Sequence & Concurrency
    // -------------------------------------------------------------------------

    [Fact]
    public void TaskGraphPlanner_DetectsCycleWithExactChain_AndMissingDependencyChain()
    {
        var taskA = new TaskDefinition { Id = "A", WorkspaceRoot = WorkspacePath, Label = "A", Command = TestShell.Echo, DependsOn = ["B"] };
        var taskB = new TaskDefinition { Id = "B", WorkspaceRoot = WorkspacePath, Label = "B", Command = TestShell.Echo, DependsOn = ["C"] };
        var taskC = new TaskDefinition { Id = "C", WorkspaceRoot = WorkspacePath, Label = "C", Command = TestShell.Echo, DependsOn = ["A"] };

        var cyclePlan = TaskGraphPlanner.Plan([taskA, taskB, taskC], "A");
        Assert.False(cyclePlan.Succeeded);
        Assert.Equal(TaskGraphErrorKind.CyclicDependency, cyclePlan.ErrorKind);
        Assert.Equal(["A", "B", "C", "A"], cyclePlan.SafeFailureChain);
        Assert.Contains("A -> B -> C -> A", cyclePlan.ErrorMessage, StringComparison.Ordinal);

        // Missing dependency chain: deploy -> build -> missing-codegen
        var deploy = new TaskDefinition { Id = "deploy", WorkspaceRoot = WorkspacePath, Label = "deploy", Command = TestShell.Echo, DependsOn = ["build"] };
        var build = new TaskDefinition { Id = "build", WorkspaceRoot = WorkspacePath, Label = "build", Command = TestShell.Echo, DependsOn = ["missing-codegen"] };

        var missingPlan = TaskGraphPlanner.Plan([deploy, build], "deploy");
        Assert.False(missingPlan.Succeeded);
        Assert.Equal(TaskGraphErrorKind.MissingDependency, missingPlan.ErrorKind);
        Assert.Equal(["deploy", "build", "missing-codegen"], missingPlan.SafeFailureChain);
        Assert.Contains("deploy -> build -> missing-codegen", missingPlan.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TaskRunner_DiamondDependency_ExecutesSharedDependencyExactlyOnce()
    {
        var logFile = Path.Combine(WorkspacePath, "diamond-order.log");

        TaskDefinition MakeLoggerTask(string id, string[] deps) => new()
        {
            Id = id,
            WorkspaceRoot = WorkspacePath,
            Label = id,
            ExecutionType = TaskExecutionType.Shell,
            ShellExecutable = TestShell.Sh,
            ShellArgs = ["-c"],
            Command = $"echo {id} >> \"{logFile}\"",
            DependsOn = deps,
            DependsOrder = TaskDependsOrder.Parallel,
        };

        // Diamond: A -> [B, C], B -> [D], C -> [D]
        var catalog = new[]
        {
            MakeLoggerTask("A", ["B", "C"]),
            MakeLoggerTask("B", ["D"]),
            MakeLoggerTask("C", ["D"]),
            MakeLoggerTask("D", []),
        };

        var planResult = TaskGraphPlanner.Plan(catalog, "A");
        Assert.True(planResult.Succeeded);
        Assert.Equal(4, planResult.Plan!.Nodes.Count);
        Assert.Single(planResult.Plan.Nodes, n => n.Task.Id == "D");

        await using var runner = new TaskRunnerService();
        var exec = await runner.RunPlanAsync(planResult.Plan, TrustedOptions(maxConcurrency: 4));

        Assert.True(exec.Succeeded, exec.ErrorMessage);
        Assert.Equal(4, exec.OrderedRuns.Count);

        var lines = File.ReadAllLines(logFile);
        Assert.Equal(4, lines.Length);
        Assert.Equal(1, lines.Count(l => l == "D"));
        Assert.Equal("D", lines[0]); // D must finish before B and C
        Assert.Equal("A", lines[3]); // A must run last after B and C
        Assert.Contains("B", lines[1..3]);
        Assert.Contains("C", lines[1..3]);
    }

    [Fact]
    public async Task TaskRunner_SequenceOrderAndParallelConcurrencyLimit_AreRespected()
    {
        var seqLog = Path.Combine(WorkspacePath, "seq.log");

        var s1 = new TaskDefinition
        {
            Id = "s1",
            WorkspaceRoot = WorkspacePath,
            Label = "s1",
            ExecutionType = TaskExecutionType.Shell,
            ShellExecutable = TestShell.Sh,
            ShellArgs = ["-c"],
            Command = $"echo s1-start >> \"{seqLog}\"; sleep 0.08; echo s1-end >> \"{seqLog}\"",
        };
        var s2 = new TaskDefinition
        {
            Id = "s2",
            WorkspaceRoot = WorkspacePath,
            Label = "s2",
            ExecutionType = TaskExecutionType.Shell,
            ShellExecutable = TestShell.Sh,
            ShellArgs = ["-c"],
            Command = $"echo s2-start >> \"{seqLog}\"; sleep 0.05; echo s2-end >> \"{seqLog}\"",
        };
        var rootSeq = new TaskDefinition
        {
            Id = "root-seq",
            WorkspaceRoot = WorkspacePath,
            Label = "root-seq",
            ExecutionType = TaskExecutionType.Shell,
            ShellExecutable = TestShell.Sh,
            ShellArgs = ["-c"],
            Command = $"echo root >> \"{seqLog}\"",
            DependsOn = ["s1", "s2"],
            DependsOrder = TaskDependsOrder.Sequence,
        };

        await using var runner = new TaskRunnerService();
        var seqResult = await runner.RunTaskAsync([s1, s2, rootSeq], "root-seq", TrustedOptions(maxConcurrency: 4));

        Assert.True(seqResult.Succeeded, seqResult.ErrorMessage);
        Assert.Equal(["s1-start", "s1-end", "s2-start", "s2-end", "root"], File.ReadAllLines(seqLog));

        // Parallel with MaxConcurrency = 2 across 4 worker tasks: verify active concurrency never exceeds 2.
        int currentRunning = 0;
        int peakRunning = 0;
        var runningLock = new Lock();

        runner.RunStateChanged += snap =>
        {
            if (!snap.TaskId.StartsWith("worker-", StringComparison.Ordinal))
                return;
            lock (runningLock)
            {
                if (snap.State == TaskRunState.Running)
                {
                    currentRunning++;
                    if (currentRunning > peakRunning)
                        peakRunning = currentRunning;
                }
                else if (snap.IsTerminal)
                {
                    currentRunning = Math.Max(0, currentRunning - 1);
                }
            }
        };

        var workers = Enumerable.Range(1, 4).Select(i => new TaskDefinition
        {
            Id = $"worker-{i}",
            WorkspaceRoot = WorkspacePath,
            Label = $"worker-{i}",
            ExecutionType = TaskExecutionType.Shell,
            ShellExecutable = TestShell.Sh,
            ShellArgs = ["-c"],
            Command = "sleep 0.12",
        }).ToList();

        var fanIn = new TaskDefinition
        {
            Id = "fan-in",
            WorkspaceRoot = WorkspacePath,
            Label = "fan-in",
            ExecutionType = TaskExecutionType.Process,
            Command = TestShell.Echo,
            Args = ["done"],
            DependsOn = workers.Select(w => w.Id).ToArray(),
            DependsOrder = TaskDependsOrder.Parallel,
        };

        workers.Add(fanIn);

        var parResult = await runner.RunTaskAsync(workers, "fan-in", TrustedOptions(maxConcurrency: 2));
        Assert.True(parResult.Succeeded, parResult.ErrorMessage);
        Assert.InRange(peakRunning, 1, 2);
    }

    // -------------------------------------------------------------------------
    // 4. Security Boundaries: Untrusted Workspace, Disallowed Env, No Shell Injection on Process Tasks
    // -------------------------------------------------------------------------

    [Fact]
    public async Task TaskRunner_UntrustedWorkspace_RefusesExecutionWithoutSpawningAnyProcess()
    {
        var sentinelFile = Path.Combine(WorkspacePath, "should-never-exist.txt");
        var task = new TaskDefinition
        {
            Id = "danger",
            WorkspaceRoot = WorkspacePath,
            Label = "danger",
            ExecutionType = TaskExecutionType.Shell,
            ShellExecutable = TestShell.Sh,
            ShellArgs = ["-c"],
            Command = $"touch \"{sentinelFile}\"",
        };

        var diagnostics = new InMemoryDiagnosticSink();
        await using var runner = new TaskRunnerService(diagnosticSink: diagnostics);

        // Default options have IsWorkspaceTrusted == false (fail-closed).
        var resultDefault = await runner.RunTaskAsync(task);
        Assert.False(resultDefault.Succeeded);
        Assert.Equal(TaskFailureKind.UntrustedWorkspace, resultDefault.FailureKind);
        Assert.False(File.Exists(sentinelFile));
        Assert.Empty(runner.GetAllRunSnapshots());

        // Explicit IsWorkspaceTrusted = false also refuses.
        var resultExplicit = await runner.RunTaskAsync(task, new TaskExecutionOptions { IsWorkspaceTrusted = false });
        Assert.False(resultExplicit.Succeeded);
        Assert.Equal(TaskFailureKind.UntrustedWorkspace, resultExplicit.FailureKind);
        Assert.False(File.Exists(sentinelFile));
        Assert.Contains(diagnostics.Snapshot(), e => e.Category == DiagnosticCategories.TaskRunner && e.ErrorKind == nameof(TaskFailureKind.UntrustedWorkspace));
    }

    [Fact]
    public async Task TaskRunner_DirectDisallowedEnvRejected_AndProcessTaskNeverEvaluatesShellSyntax()
    {
        var sentinelFile = Path.Combine(WorkspacePath, "injected.txt");
        await using var runner = new TaskRunnerService();

        // Direct TaskDefinition with LD_PRELOAD must be blocked even if caller bypassed TasksJsonParser.
        var badEnvTask = new TaskDefinition
        {
            Id = "bad-env",
            WorkspaceRoot = WorkspacePath,
            Label = "bad-env",
            ExecutionType = TaskExecutionType.Process,
            Command = TestShell.Echo,
            Args = ["hello"],
            Environment = new Dictionary<string, string> { ["LD_PRELOAD"] = "/tmp/evil.so" },
        };

        var badEnvRes = await runner.RunTaskAsync(badEnvTask, TrustedOptions());
        Assert.False(badEnvRes.Succeeded);
        Assert.Equal(TaskFailureKind.DisallowedEnvironmentVariable, badEnvRes.FailureKind);
        Assert.Null(badEnvRes.RootRun?.ProcessId);

        // Process task passes args via ProcessStartInfo.ArgumentList (literal, no shell expansion).
        var output = new ConcurrentQueue<string>();
        runner.OutputReceived += (_, line, _) => output.Enqueue(line);

        var processTask = new TaskDefinition
        {
            Id = "literal-echo",
            WorkspaceRoot = WorkspacePath,
            Label = "literal-echo",
            ExecutionType = TaskExecutionType.Process,
            Command = TestShell.Echo,
            Args = [$"$(touch {sentinelFile})", "; touch " + sentinelFile],
        };

        var procRes = await runner.RunTaskAsync(processTask, TrustedOptions());
        Assert.True(procRes.Succeeded, procRes.ErrorMessage);
        Assert.False(File.Exists(sentinelFile));
        Assert.Contains(output, line => line.Contains($"$(touch {sentinelFile})", StringComparison.Ordinal));
    }

    // -------------------------------------------------------------------------
    // 5. Problem Matchers (Built-in + Custom + Chunk-Split) & DiagnosticStore Isolation/Re-run
    // -------------------------------------------------------------------------

    [Fact]
    public void TaskProblemMatcher_HandlesChunkSplitCrlf_AnsiCodes_AllBuiltIns_AndCustomRegex()
    {
        var tsFile = CreateFile("src/app.ts");
        var csFile = CreateFile("src/Program.cs");
        var cppFile = CreateFile("native/main.cpp");
        var jsFile = CreateFile("web/index.js");
        var pyFile = CreateFile("scripts/tool.py");
        var customFile = CreateFile("custom/mod.txt");

        // $tsc: ANSI-colored classic + pretty split across arbitrary chunks including split \r\n
        var tscMatcher = TaskProblemMatcher.CreateBuiltIn("$tsc", WorkspacePath);
        var tscProblems = new List<TaskMatchedProblem>();
        tscProblems.AddRange(tscMatcher.FeedChunk("\x1B[31msrc/app.ts(10,"));
        tscProblems.AddRange(tscMatcher.FeedChunk("5): error TS2322: Type 'number' is not assignable to type 'string'.\x1B[0m\r"));
        tscProblems.AddRange(tscMatcher.FeedChunk("\n\x1B[96msrc/app.ts\x1B[0m:22:3 - warning TS6133: 'unused' is declared."));
        tscProblems.AddRange(tscMatcher.Flush());

        Assert.Equal(2, tscProblems.Count);
        Assert.Equal(Path.GetFullPath(tsFile), tscProblems[0].FilePath);
        Assert.Equal(10, tscProblems[0].Entry.StartLineNumber);
        Assert.Equal(5, tscProblems[0].Entry.StartColumn);
        Assert.Equal(WorkspaceDiagnosticSeverity.Error, tscProblems[0].Entry.Severity);
        Assert.Equal("TS2322", tscProblems[0].Entry.Code);
        Assert.Equal(22, tscProblems[1].Entry.StartLineNumber);
        Assert.Equal(3, tscProblems[1].Entry.StartColumn);
        Assert.Equal(WorkspaceDiagnosticSeverity.Warning, tscProblems[1].Entry.Severity);
        Assert.Equal("TS6133", tscProblems[1].Entry.Code);

        // $msCompile
        var msMatcher = TaskProblemMatcher.CreateBuiltIn("$msCompile", WorkspacePath);
        Assert.True(msMatcher.TryMatchLine("  1>src/Program.cs(12,9): error CS0103: The name 'foo' does not exist", out var csErr));
        Assert.Equal(Path.GetFullPath(csFile), csErr!.FilePath);
        Assert.Equal(12, csErr.Entry.StartLineNumber);
        Assert.Equal(9, csErr.Entry.StartColumn);
        Assert.Equal(WorkspaceDiagnosticSeverity.Error, csErr.Entry.Severity);
        Assert.Equal("CS0103", csErr.Entry.Code);
        Assert.True(msMatcher.TryMatchLine("src/Program.cs(15,4): warning CS0168: Unused variable 'x'", out var csWarn));
        Assert.Equal(WorkspaceDiagnosticSeverity.Warning, csWarn!.Entry.Severity);
        Assert.Equal("CS0168", csWarn.Entry.Code);

        // $gcc
        var gccMatcher = TaskProblemMatcher.CreateBuiltIn("$gcc", WorkspacePath);
        Assert.True(gccMatcher.TryMatchLine("native/main.cpp:8:12: error: 'x' was not declared in this scope", out var gccErr));
        Assert.Equal(Path.GetFullPath(cppFile), gccErr!.FilePath);
        Assert.Equal(8, gccErr.Entry.StartLineNumber);
        Assert.Equal(12, gccErr.Entry.StartColumn);
        Assert.Equal(WorkspaceDiagnosticSeverity.Error, gccErr.Entry.Severity);
        Assert.True(gccMatcher.TryMatchLine("native/main.cpp:9:3: warning: unused variable 'y' [-Wunused-variable]", out var gccWarn));
        Assert.Equal(WorkspaceDiagnosticSeverity.Warning, gccWarn!.Entry.Severity);
        Assert.Equal("-Wunused-variable", gccWarn.Entry.Code);

        // $eslint-compact
        var eslintMatcher = TaskProblemMatcher.CreateBuiltIn("$eslint-compact", WorkspacePath);
        Assert.True(eslintMatcher.TryMatchLine("web/index.js: line 3, col 5, Error - 'a' is assigned a value but never used. (no-unused-vars)", out var eslintErr));
        Assert.Equal(Path.GetFullPath(jsFile), eslintErr!.FilePath);
        Assert.Equal(3, eslintErr.Entry.StartLineNumber);
        Assert.Equal(5, eslintErr.Entry.StartColumn);
        Assert.Equal(WorkspaceDiagnosticSeverity.Error, eslintErr.Entry.Severity);
        Assert.Equal("no-unused-vars", eslintErr.Entry.Code);

        // $python (both traceback File "..." and pyright style)
        var pyMatcher = TaskProblemMatcher.CreateBuiltIn("$python", WorkspacePath);
        Assert.True(pyMatcher.TryMatchLine("  File \"scripts/tool.py\", line 10, in run_check", out var pyTrace));
        Assert.Equal(Path.GetFullPath(pyFile), pyTrace!.FilePath);
        Assert.Equal(10, pyTrace.Entry.StartLineNumber);
        Assert.Equal(1, pyTrace.Entry.StartColumn);
        Assert.Equal(WorkspaceDiagnosticSeverity.Error, pyTrace.Entry.Severity);
        Assert.True(pyMatcher.TryMatchLine("scripts/tool.py:14:5 - error: Incompatible return type (reportReturnType)", out var pyDiag));
        Assert.Equal(14, pyDiag!.Entry.StartLineNumber);
        Assert.Equal(5, pyDiag.Entry.StartColumn);
        Assert.Equal("reportReturnType", pyDiag.Entry.Code);

        // Custom regex matcher
        var customSpec = new TaskProblemMatcherSpec(
            Owner: "custom",
            Source: "my-linter",
            Pattern: new TaskProblemPattern(
                Regexp: @"^\[(\w+)\]\s+([^:]+):(\d+):(\d+)\s+\((\w+)\)\s+(.+)$",
                Severity: 1,
                File: 2,
                Line: 3,
                Column: 4,
                Code: 5,
                Message: 6));
        Assert.True(TaskProblemMatcher.TryCreate(customSpec, WorkspacePath, out var customMatcher));
        Assert.True(customMatcher!.TryMatchLine("[warning] custom/mod.txt:7:2 (RULE42) Prefer explicit return", out var customMatch));
        Assert.Equal(Path.GetFullPath(customFile), customMatch!.FilePath);
        Assert.Equal(7, customMatch.Entry.StartLineNumber);
        Assert.Equal(2, customMatch.Entry.StartColumn);
        Assert.Equal(WorkspaceDiagnosticSeverity.Warning, customMatch.Entry.Severity);
        Assert.Equal("RULE42", customMatch.Entry.Code);
        Assert.Equal("Prefer explicit return", customMatch.Entry.Message);
    }

    [Fact]
    public async Task TaskRunner_RealProcessChunkedProblemOutput_PublishesIsolatedDiagnostics_AndReplacesOnRerunWithoutTouchingLsp()
    {
        var tsPath = CreateFile("src/app.ts");
        var csPath = CreateFile("src/Program.cs");
        var cppPath = CreateFile("src/main.cpp");

        var tsUri = new Uri(tsPath);
        var csUri = new Uri(csPath);
        var cppUri = new Uri(cppPath);

        var store = new WorkspaceDiagnosticStore();

        // Seed existing LSP diagnostic and another task's diagnostic on the SAME files.
        Assert.True(store.Publish(
            providerId: "typescript",
            sessionGeneration: 1,
            documentUri: tsUri,
            documentVersion: 1,
            diagnostics: [new WorkspaceDiagnosticEntry(1, 1, 1, 5, WorkspaceDiagnosticSeverity.Warning, "LSP existing warning", "ts-lsp", "LSP001")]));

        Assert.True(store.Publish(
            providerId: "task:other-task",
            sessionGeneration: 1,
            documentUri: csUri,
            documentVersion: null,
            diagnostics: [new WorkspaceDiagnosticEntry(2, 1, 2, 4, WorkspaceDiagnosticSeverity.Information, "Other task note", "other", "OTH1")]));

        // Emit $tsc, $msCompile, and $gcc lines split mid-line and mid-\r\n across real stdout/stderr writes.
        var scriptRun1 = CreateFile(
            "emit_run1.sh",
            """
            #!/bin/sh
            printf '\033[31msrc/app.ts(10,'
            sleep 0.03
            printf '5): error TS2322: Bad assignment\033[0m\r'
            sleep 0.03
            printf '\nsrc/Program.cs(12,9): error CS0103: Missing symbol\r\n'
            printf 'src/main.cpp:8:12: warning: unused var [-Wunused-variable]\n' >&2
            exit 0
            """);

        var taskRun1 = new TaskDefinition
        {
            Id = "multi-compile",
            WorkspaceRoot = WorkspacePath,
            Label = "Multi Compile",
            ExecutionType = TaskExecutionType.Shell,
            ShellExecutable = TestShell.Sh,
            ShellArgs = ["-c"],
            Command = $"sh \"{scriptRun1}\"",
            ProblemMatchers =
            [
                TaskProblemMatcherSpec.FromName("$tsc"),
                TaskProblemMatcherSpec.FromName("$msCompile"),
                TaskProblemMatcherSpec.FromName("$gcc"),
            ],
        };

        await using var runner = new TaskRunnerService(diagnosticStore: store);
        var streamedOutput = new ConcurrentQueue<(string Line, bool IsStdErr)>();
        runner.OutputReceived += (_, line, isErr) => streamedOutput.Enqueue((line, isErr));

        var res1 = await runner.RunTaskAsync(taskRun1, TrustedOptions());
        Assert.True(res1.Succeeded, res1.ErrorMessage);
        Assert.Equal(3, res1.RootRun!.ProblemCount);
        Assert.Contains(streamedOutput, o => o.IsStdErr && o.Line.Contains("src/main.cpp:8:12", StringComparison.Ordinal));

        const string taskProviderId = "task:multi-compile";
        var tsDiags1 = store.GetDocumentDiagnostics(tsUri);
        Assert.Equal(2, tsDiags1.Count);
        Assert.Contains(tsDiags1, d => d.ProviderId == "typescript" && d.Code == "LSP001");
        Assert.Contains(tsDiags1, d => d.ProviderId == taskProviderId && d.Code == "TS2322" && d.StartLineNumber == 10 && d.StartColumn == 5 && d.SessionGeneration == res1.RootRun.Generation);

        var csDiags1 = store.GetDocumentDiagnostics(csUri);
        Assert.Equal(2, csDiags1.Count);
        Assert.Contains(csDiags1, d => d.ProviderId == "task:other-task" && d.Code == "OTH1");
        Assert.Contains(csDiags1, d => d.ProviderId == taskProviderId && d.Code == "CS0103" && d.StartLineNumber == 12 && d.StartColumn == 9);

        var cppDiags1 = store.GetDocumentDiagnostics(cppUri, taskProviderId);
        var cppDiag = Assert.Single(cppDiags1);
        Assert.Equal(8, cppDiag.StartLineNumber);
        Assert.Equal(12, cppDiag.StartColumn);
        Assert.Equal(WorkspaceDiagnosticSeverity.Warning, cppDiag.Severity);

        // Re-run the SAME task with only 1 fresh diagnostic in app.ts (CS0103 & GCC warning now fixed).
        var taskRun2 = taskRun1 with
        {
            Command = "printf 'src/app.ts:30:2 - error TS2304: Cannot find name foo\\n'",
        };

        var res2 = await runner.RunTaskAsync(taskRun2, TrustedOptions());
        Assert.True(res2.Succeeded, res2.ErrorMessage);
        Assert.Equal(1, res2.RootRun!.ProblemCount);
        Assert.True(res2.RootRun.Generation > res1.RootRun.Generation);

        // Old run 1 diagnostics from task:multi-compile in Program.cs and main.cpp MUST be cleared!
        Assert.Empty(store.GetDocumentDiagnostics(cppUri, taskProviderId));
        Assert.Empty(store.GetDocumentDiagnostics(csUri, taskProviderId));

        // New run 2 diagnostic in app.ts replaced old TS2322.
        var taskTsDiags2 = store.GetDocumentDiagnostics(tsUri, taskProviderId);
        var onlyNewTs = Assert.Single(taskTsDiags2);
        Assert.Equal("TS2304", onlyNewTs.Code);
        Assert.Equal(30, onlyNewTs.StartLineNumber);
        Assert.Equal(res2.RootRun.Generation, onlyNewTs.SessionGeneration);

        // LSP diagnostics ("typescript") and other task diagnostics ("task:other-task") MUST remain completely intact!
        Assert.Single(store.GetDocumentDiagnostics(tsUri, "typescript"));
        Assert.Single(store.GetDocumentDiagnostics(csUri, "task:other-task"));
    }

    // -------------------------------------------------------------------------
    // 6. Background Tasks: Ready Unblocks Dependents, Early Exit Fails, Timeout & Missing Pattern
    // -------------------------------------------------------------------------

    [Fact]
    public async Task TaskRunner_BackgroundTask_ReadyUnblocksDependent_AndNeverBlocksOnEarlyExitTimeoutOrMissingPattern()
    {
        var states = new ConcurrentQueue<TaskRunSnapshot>();
        await using var runner = new TaskRunnerService();
        runner.RunStateChanged += s => states.Enqueue(s);

        var depMarker = Path.Combine(WorkspacePath, "dep-ran.txt");

        // Background server emits begins + ends patterns, then keeps sleeping long past test completion.
        var bgServer = new TaskDefinition
        {
            Id = "dev-server",
            WorkspaceRoot = WorkspacePath,
            Label = "Dev Server",
            ExecutionType = TaskExecutionType.Shell,
            ShellExecutable = TestShell.Sh,
            ShellArgs = ["-c"],
            Command = "echo 'Starting compilation in watch mode...'; sleep 0.05; echo 'Found 0 errors. Watching for file changes.'; sleep 60",
            IsBackground = true,
            ProblemMatchers = [TaskProblemMatcherSpec.FromName("$tsc-watch")],
            BackgroundBeginsPattern = @"Starting compilation in watch mode\.\.\.",
            BackgroundEndsPattern = @"Found \d+ errors\. Watching for file changes\.",
        };

        var appTask = new TaskDefinition
        {
            Id = "run-tests",
            WorkspaceRoot = WorkspacePath,
            Label = "Run Tests",
            ExecutionType = TaskExecutionType.Shell,
            ShellExecutable = TestShell.Sh,
            ShellArgs = ["-c"],
            Command = $"echo ran > \"{depMarker}\"",
            DependsOn = ["dev-server"],
        };

        // Even with MaxConcurrency = 1, Ready must release the concurrency slot so dependent runs immediately!
        var sw = Stopwatch.StartNew();
        var planRes = await runner.RunTaskAsync([bgServer, appTask], "run-tests", TrustedOptions(planId: "bg-plan", maxConcurrency: 1));
        sw.Stop();

        Assert.True(planRes.Succeeded, planRes.ErrorMessage);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"Background ready took too long: {sw.Elapsed}");
        Assert.True(File.Exists(depMarker));
        Assert.Equal(TaskRunState.Ready, planRes.RunsByTaskId["dev-server"].State);
        Assert.Equal(TaskRunState.Succeeded, planRes.RunsByTaskId["run-tests"].State);

        var bgStates = states.Where(s => s.TaskId == "dev-server").Select(s => s.State).ToArray();
        Assert.Contains(TaskRunState.Queued, bgStates);
        Assert.Contains(TaskRunState.Starting, bgStates);
        Assert.Contains(TaskRunState.Running, bgStates);
        Assert.Contains(TaskRunState.Ready, bgStates);

        var bgPid = planRes.RunsByTaskId["dev-server"].ProcessId;
        Assert.NotNull(bgPid);
        Assert.True(IsProcessAlive(bgPid!.Value));

        // Clean up background server via CancelPlanAsync.
        Assert.True(await runner.CancelPlanAsync("bg-plan"));
        Assert.False(IsProcessAlive(bgPid.Value));

        // Case 2: Background task exits early without emitting ready pattern -> fails with BackgroundExitedBeforeReady.
        var earlyExitBg = new TaskDefinition
        {
            Id = "bg-early-exit",
            WorkspaceRoot = WorkspacePath,
            Label = "Early Exit BG",
            ExecutionType = TaskExecutionType.Shell,
            ShellExecutable = TestShell.Sh,
            ShellArgs = ["-c"],
            Command = "echo 'boot failed'; exit 1",
            IsBackground = true,
            BackgroundReadyPattern = "SERVER_READY",
        };
        var neverRunDependent = new TaskDefinition
        {
            Id = "dep-after-early",
            WorkspaceRoot = WorkspacePath,
            Label = "Dep After Early",
            ExecutionType = TaskExecutionType.Process,
            Command = TestShell.Echo,
            Args = ["should-not-run"],
            DependsOn = ["bg-early-exit"],
        };

        var earlyRes = await runner.RunTaskAsync([earlyExitBg, neverRunDependent], "dep-after-early", TrustedOptions());
        Assert.False(earlyRes.Succeeded);
        Assert.Equal(TaskFailureKind.DependencyFailed, earlyRes.FailureKind);
        Assert.Equal(TaskRunState.Failed, earlyRes.RunsByTaskId["bg-early-exit"].State);
        Assert.Equal(TaskFailureKind.BackgroundExitedBeforeReady, earlyRes.RunsByTaskId["bg-early-exit"].FailureKind);
        Assert.False(earlyRes.RunsByTaskId.ContainsKey("dep-after-early"));

        // Case 3: Background task missing ready/ends pattern -> fails immediately without spawning.
        var missingPatternBg = new TaskDefinition
        {
            Id = "bg-no-pattern",
            WorkspaceRoot = WorkspacePath,
            Label = "No Pattern BG",
            ExecutionType = TaskExecutionType.Shell,
            ShellExecutable = TestShell.Sh,
            ShellArgs = ["-c"],
            Command = "sleep 60",
            IsBackground = true,
        };

        var noPatRes = await runner.RunTaskAsync(missingPatternBg, TrustedOptions());
        Assert.False(noPatRes.Succeeded);
        Assert.Equal(TaskFailureKind.BackgroundMissingReadyPattern, noPatRes.FailureKind);
        Assert.Null(noPatRes.RootRun?.ProcessId);

        // Case 4: Background task never prints ready -> times out promptly and kills process.
        var timeoutBg = new TaskDefinition
        {
            Id = "bg-timeout",
            WorkspaceRoot = WorkspacePath,
            Label = "Timeout BG",
            ExecutionType = TaskExecutionType.Shell,
            ShellExecutable = TestShell.Sh,
            ShellArgs = ["-c"],
            Command = "echo 'starting...'; sleep 60",
            IsBackground = true,
            BackgroundReadyPattern = "NEVER_MATCHES",
        };

        var timeoutRes = await runner.RunTaskAsync(
            timeoutBg,
            TrustedOptions(backgroundReadyTimeout: TimeSpan.FromMilliseconds(250)));
        Assert.False(timeoutRes.Succeeded);
        Assert.Equal(TaskFailureKind.BackgroundReadyTimeout, timeoutRes.FailureKind);
        Assert.Equal(TaskRunState.Failed, timeoutRes.RootRun!.State);
        Assert.NotNull(timeoutRes.RootRun.ProcessId);
        Assert.False(IsProcessAlive(timeoutRes.RootRun.ProcessId!.Value));
    }

    // -------------------------------------------------------------------------
    // 7. Lease-Aware Plan Cancellation, Run Cancellation, & DisposeAsync Process Cleanup
    // -------------------------------------------------------------------------

    [Fact]
    public async Task TaskRunner_CancelPlanRespectsSharedLeases_AndKillsEntireProcessTreeOnLastLeaseAndDispose()
    {
        var childPidTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        var sharedBg = new TaskDefinition
        {
            Id = "shared-bg",
            WorkspaceRoot = WorkspacePath,
            Label = "Shared BG",
            ExecutionType = TaskExecutionType.Shell,
            ShellExecutable = TestShell.ChildShell,
            ShellArgs = [TestShell.ChildFlag],
            Command = TestShell.StartChild("CHILD_PID", "READY_NOW"),
            IsBackground = true,
            BackgroundReadyPattern = "^READY_NOW$",
        };

        var plan1Root = new TaskDefinition
        {
            Id = "p1-root",
            WorkspaceRoot = WorkspacePath,
            Label = "Plan 1 Root",
            ExecutionType = TaskExecutionType.Process,
            Command = TestShell.Echo,
            Args = ["p1-ok"],
            DependsOn = ["shared-bg"],
        };

        var plan2Root = new TaskDefinition
        {
            Id = "p2-root",
            WorkspaceRoot = WorkspacePath,
            Label = "Plan 2 Root",
            ExecutionType = TaskExecutionType.Process,
            Command = TestShell.Echo,
            Args = ["p2-ok"],
            DependsOn = ["shared-bg"],
        };

        var runner = new TaskRunnerService();
        runner.OutputReceived += (_, line, _) =>
        {
            if (line.StartsWith("CHILD_PID=", StringComparison.Ordinal) &&
                int.TryParse(line["CHILD_PID=".Length..].Trim(), out var parsedPid))
            {
                childPidTcs.TrySetResult(parsedPid);
            }
        };

        try
        {
            var res1 = await runner.RunTaskAsync([sharedBg, plan1Root], "p1-root", TrustedOptions(planId: "plan-1"));
            Assert.True(res1.Succeeded, res1.ErrorMessage);
            var bgRun1 = res1.RunsByTaskId["shared-bg"];
            Assert.Equal(TaskRunState.Ready, bgRun1.State);
            int shellPid = bgRun1.ProcessId!.Value;
            int grandchildPid = await childPidTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Plan 2 reuses the running background server and acquires a second lease on the SAME runId.
            var res2 = await runner.RunTaskAsync([sharedBg, plan2Root], "p2-root", TrustedOptions(planId: "plan-2"));
            Assert.True(res2.Succeeded, res2.ErrorMessage);
            Assert.Equal(bgRun1.RunId, res2.RunsByTaskId["shared-bg"].RunId);
            Assert.Equal(2, runner.GetActiveLeases(bgRun1.RunId).Count);

            // Cancelling plan-1 MUST NOT kill shared-bg because plan-2 still holds a lease!
            Assert.True(await runner.CancelPlanAsync("plan-1"));
            Assert.Single(runner.GetActiveLeases(bgRun1.RunId));
            Assert.Equal(TaskRunState.Ready, runner.GetRunSnapshot(bgRun1.RunId)!.State);
            Assert.True(IsProcessAlive(shellPid));
            Assert.True(IsProcessAlive(grandchildPid));

            // Cancelling plan-2 drops the final lease -> MUST kill both shell process and child sleep process!
            Assert.True(await runner.CancelPlanAsync("plan-2"));
            Assert.Equal(TaskRunState.Cancelled, runner.GetRunSnapshot(bgRun1.RunId)!.State);
            Assert.True(await WaitUntilProcessDeadAsync(shellPid, TimeSpan.FromSeconds(3)));
            Assert.True(await WaitUntilProcessDeadAsync(grandchildPid, TimeSpan.FromSeconds(3)));

            // Start two fresh long-running tasks and verify DisposeAsync kills all of them cleanly.
            var disposeChildPids = new ConcurrentBag<int>();
            var bgDispose1 = new TaskDefinition
            {
                Id = "dispose-bg-1",
                WorkspaceRoot = WorkspacePath,
                Label = "Dispose BG 1",
                ExecutionType = TaskExecutionType.Shell,
                ShellExecutable = TestShell.ChildShell,
                ShellArgs = [TestShell.ChildFlag],
                Command = TestShell.StartChild("DCHILD", "READY"),
                IsBackground = true,
                BackgroundReadyPattern = "^READY$",
            };
            var bgDispose2 = new TaskDefinition
            {
                Id = "dispose-bg-2",
                WorkspaceRoot = WorkspacePath,
                Label = "Dispose BG 2",
                ExecutionType = TaskExecutionType.Shell,
                ShellExecutable = TestShell.ChildShell,
                ShellArgs = [TestShell.ChildFlag],
                Command = TestShell.StartChild("DCHILD", "READY"),
                IsBackground = true,
                BackgroundReadyPattern = "^READY$",
            };

            var childReadyCount = 0;
            var twoChildrenReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            runner.OutputReceived += (_, line, _) =>
            {
                if (line.StartsWith("DCHILD=", StringComparison.Ordinal) &&
                    int.TryParse(line["DCHILD=".Length..].Trim(), out var pid))
                {
                    disposeChildPids.Add(pid);
                    if (Interlocked.Increment(ref childReadyCount) >= 2)
                        twoChildrenReady.TrySetResult();
                }
            };

            var d1 = await runner.RunTaskAsync(bgDispose1, TrustedOptions(planId: "disp-1"));
            var d2 = await runner.RunTaskAsync(bgDispose2, TrustedOptions(planId: "disp-2"));
            Assert.True(d1.Succeeded);
            Assert.True(d2.Succeeded);
            await twoChildrenReady.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var pidsToVerifyDead = new List<int>
            {
                d1.RootRun!.ProcessId!.Value,
                d2.RootRun!.ProcessId!.Value,
            };
            pidsToVerifyDead.AddRange(disposeChildPids);

            foreach (var pid in pidsToVerifyDead)
                Assert.True(IsProcessAlive(pid), $"Expected PID {pid} to be alive before DisposeAsync.");

            await runner.DisposeAsync();

            foreach (var pid in pidsToVerifyDead)
                Assert.True(await WaitUntilProcessDeadAsync(pid, TimeSpan.FromSeconds(3)), $"PID {pid} was still alive after DisposeAsync!");

            await Assert.ThrowsAsync<ObjectDisposedException>(() => runner.RunTaskAsync(plan1Root, TrustedOptions()));
        }
        finally
        {
            await runner.DisposeAsync();
        }
    }

    [Fact]
    public async Task TaskRunner_InFlightCancelRunAsync_TerminatesRunningProcessAndChildTree()
    {
        var startedRunId = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var childPidTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var runner = new TaskRunnerService();
        runner.RunStateChanged += snap =>
        {
            if (snap.State == TaskRunState.Running)
                startedRunId.TrySetResult(snap.RunId);
        };
        runner.OutputReceived += (_, line, _) =>
        {
            if (line.StartsWith("CHILD=", StringComparison.Ordinal) &&
                int.TryParse(line["CHILD=".Length..].Trim(), out var pid))
            {
                childPidTcs.TrySetResult(pid);
            }
        };

        var longTask = new TaskDefinition
        {
            Id = "long-running",
            WorkspaceRoot = WorkspacePath,
            Label = "Long Running",
            ExecutionType = TaskExecutionType.Shell,
            ShellExecutable = TestShell.ChildShell,
            ShellArgs = [TestShell.ChildFlag],
            Command = TestShell.StartChild("CHILD"),
        };

        var execTask = runner.RunTaskAsync(longTask, TrustedOptions(planId: "cancel-run-plan"));
        var runId = await startedRunId.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var childPid = await childPidTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var shellPid = runner.GetRunSnapshot(runId)!.ProcessId!.Value;

        Assert.True(IsProcessAlive(shellPid));
        Assert.True(IsProcessAlive(childPid));

        Assert.True(await runner.CancelRunAsync(runId));
        var execRes = await execTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(execRes.Succeeded);
        Assert.Equal(TaskFailureKind.Cancelled, execRes.FailureKind);
        Assert.Equal(TaskRunState.Cancelled, execRes.RootRun!.State);
        Assert.True(await WaitUntilProcessDeadAsync(shellPid, TimeSpan.FromSeconds(3)));
        Assert.True(await WaitUntilProcessDeadAsync(childPid, TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task TaskRunner_EndToEndTasksJsonFile_ResolvesVariablesAndMatchesPythonProblems()
    {
        var pyFile = CreateFile("pkg/check.py", "def f(): pass\n");
        var tasksJsonPath = CreateFile(
            ".vscode/tasks.json",
            """
            {
                // End-to-end tasks.json test
                "version": "2.0.0",
                "tasks": [
                    {
                        "label": "check-active",
                        "type": "shell",
                        "command": "printf '%s:%s:1 - error: Tag=%s in %s\\n' '${relativeFile}' '${lineNumber}' '${env:TASK_TAG}' '${workspaceFolderBasename}'",
                        "problemMatcher": "$python",
                    },
                ],
            }
            """);

        var parsed = TasksJsonParser.ParseFile(tasksJsonPath, WorkspacePath);
        Assert.True(parsed.Succeeded);
        var task = Assert.Single(parsed.Tasks);

        var store = new WorkspaceDiagnosticStore();
        await using var runner = new TaskRunnerService(diagnosticStore: store);

        // Without ActiveFile -> fails with explicit VariableResolutionFailed without spawning process.
        var missingRes = await runner.RunTaskAsync(
            parsed.Tasks,
            "check-active",
            TrustedOptions(variableContext: new TaskVariableContext(WorkspacePath, ActiveFile: null)));
        Assert.False(missingRes.Succeeded);
        Assert.Equal(TaskFailureKind.VariableResolutionFailed, missingRes.FailureKind);
        Assert.Null(missingRes.RootRun?.ProcessId);

        // With ActiveFile + LineNumber + env -> succeeds and publishes matched $python diagnostic.
        var validCtx = new TaskVariableContext(
            WorkspaceFolder: WorkspacePath,
            ActiveFile: pyFile,
            LineNumber: 17,
            EnvironmentVariables: new Dictionary<string, string> { ["TASK_TAG"] = "P6OK" });

        var okRes = await runner.RunTaskAsync(parsed.Tasks, "check-active", TrustedOptions(variableContext: validCtx));
        Assert.True(okRes.Succeeded, okRes.ErrorMessage);

        var providerId = TaskProblemDiagnosticPublisher.GetProviderId(task.Id);
        var diag = Assert.Single(store.GetDocumentDiagnostics(new Uri(pyFile), providerId));
        Assert.Equal(17, diag.StartLineNumber);
        Assert.Equal(1, diag.StartColumn);
        Assert.Equal(WorkspaceDiagnosticSeverity.Error, diag.Severity);
        Assert.Contains("Tag=P6OK", diag.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TaskRunner_BackgroundWatchCycle_ReplacesOldCycleDiagnosticsWithoutTouchingLsp()
    {
        var watchFile = CreateFile("src/watch.ts");
        var watchUri = new Uri(watchFile);
        var store = new WorkspaceDiagnosticStore();

        Assert.True(store.Publish(
            "typescript",
            1,
            watchUri,
            1,
            [new WorkspaceDiagnosticEntry(1, 1, 1, 2, WorkspaceDiagnosticSeverity.Hint, "LSP hint", "ts-lsp", "HINT1")]));

        var cycle2Done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var runner = new TaskRunnerService(diagnosticStore: store);
        var endsSeen = 0;
        runner.OutputReceived += (_, line, _) =>
        {
            if (line.Contains("Watching for file changes.", StringComparison.Ordinal) &&
                Interlocked.Increment(ref endsSeen) >= 2)
            {
                cycle2Done.TrySetResult();
            }
        };

        var script = CreateFile(
            "watch_sim.sh",
            """
            #!/bin/sh
            echo "Starting compilation in watch mode..."
            echo "src/watch.ts(5,1): error TS2322: Cycle 1 error"
            echo "Found 1 error. Watching for file changes."
            sleep 0.15
            echo "File change detected. Starting incremental compilation..."
            echo "src/watch.ts(9,2): error TS2304: Cycle 2 error"
            echo "Found 1 error. Watching for file changes."
            sleep 60
            """);

        var watchTask = new TaskDefinition
        {
            Id = "tsc-watch",
            WorkspaceRoot = WorkspacePath,
            Label = "TSC Watch",
            ExecutionType = TaskExecutionType.Shell,
            ShellExecutable = TestShell.Sh,
            ShellArgs = ["-c"],
            Command = $"sh \"{script}\"",
            IsBackground = true,
            ProblemMatchers = [TaskProblemMatcherSpec.FromName("$tsc-watch")],
        };

        var res = await runner.RunTaskAsync(watchTask, TrustedOptions(planId: "watch-plan"));
        Assert.True(res.Succeeded, res.ErrorMessage);
        Assert.Equal(TaskRunState.Ready, res.RootRun!.State);

        var providerId = "task:tsc-watch";
        var cycle1Diag = Assert.Single(store.GetDocumentDiagnostics(watchUri, providerId));
        Assert.Equal("TS2322", cycle1Diag.Code);
        Assert.Equal(5, cycle1Diag.StartLineNumber);

        // Wait for cycle 2 to complete and verify cycle 1 diagnostic was replaced cleanly.
        await cycle2Done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var deadline = Stopwatch.StartNew();
        IReadOnlyList<WorkspaceDiagnosticItem> cycle2Diags = [];
        while (deadline.Elapsed < TimeSpan.FromSeconds(2))
        {
            cycle2Diags = store.GetDocumentDiagnostics(watchUri, providerId);
            if (cycle2Diags.Count == 1 && cycle2Diags[0].Code == "TS2304")
                break;
            await Task.Delay(20);
        }

        var onlyCycle2 = Assert.Single(cycle2Diags);
        Assert.Equal("TS2304", onlyCycle2.Code);
        Assert.Equal(9, onlyCycle2.StartLineNumber);
        Assert.True(onlyCycle2.SessionGeneration > cycle1Diag.SessionGeneration);

        // Pre-existing LSP diagnostic remains completely intact.
        Assert.Single(store.GetDocumentDiagnostics(watchUri, "typescript"));

        Assert.True(await runner.CancelPlanAsync("watch-plan"));
    }

    private static bool IsProcessAlive(int pid)
    {
        if (pid <= 0)
            return false;

        if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
        {
            int rc = OperatingSystem.IsMacOS() ? MacKill(pid, 0) : LinuxKill(pid, 0);
            if (rc == 0)
                return true;
            int errno = Marshal.GetLastPInvokeError();
            // EPERM (1) means process exists but owned by another user; ESRCH (3) means no such process.
            return errno == 1;
        }

        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static async Task<bool> WaitUntilProcessDeadAsync(int pid, TimeSpan timeout)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < timeout)
        {
            if (!IsProcessAlive(pid))
                return true;
            await Task.Delay(25).ConfigureAwait(false);
        }
        return !IsProcessAlive(pid);
    }

    [DllImport("libSystem.dylib", EntryPoint = "kill", SetLastError = true)]
    private static extern int MacKill(int pid, int sig);

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int LinuxKill(int pid, int sig);
}

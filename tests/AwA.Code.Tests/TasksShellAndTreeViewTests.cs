using AwA.Code.Core;
using AwA.Code.Core.Tasks;
using AwA.Code.Desktop;

namespace AwA.Code.Tests;

public sealed class TasksShellAndTreeViewTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-issue31-32-");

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

    // -------------------------------------------------------------------------
    // Issue #31: tasks.json presentation fields & ShellQuotedString args
    // -------------------------------------------------------------------------

    [Fact]
    public void TasksJsonParser_SupportsAllStandardPresentationFields_WithoutDiagnostics()
    {
        const string jsonc = """
        {
            "version": "2.0.0",
            "tasks": [
                {
                    "label": "publish-app",
                    "type": "shell",
                    "command": "dotnet",
                    "args": [
                        "publish",
                        { "value": "D:\\My Workspace\\App.csproj", "quoting": "strong" },
                        { "value": "hello $env:USERNAME", "quoting": "weak" },
                        { "value": "a b;c", "quoting": "escape" }
                    ],
                    "presentation": {
                        "reveal": "silent",
                        "echo": false,
                        "focus": true,
                        "panel": "dedicated",
                        "showReuseMessage": false,
                        "clear": true,
                        "group": "build-group",
                        "close": true,
                        "revealProblems": "onProblem"
                    }
                }
            ]
        }
        """;

        var result = TasksJsonParser.Parse(jsonc, WorkspacePath);

        Assert.True(result.Succeeded);
        Assert.Empty(result.Diagnostics);
        Assert.Empty(result.UnsupportedTasks);

        var task = Assert.Single(result.Tasks);
        Assert.Equal(TaskRevealKind.Silent, task.RevealKind);
        Assert.Equal(TaskRevealKind.Silent, task.Presentation.Reveal);
        Assert.False(task.Presentation.Echo);
        Assert.True(task.Presentation.Focus);
        Assert.Equal(TaskPanelKind.Dedicated, task.Presentation.Panel);
        Assert.False(task.Presentation.ShowReuseMessage);
        Assert.True(task.Presentation.Clear);
        Assert.Equal("build-group", task.Presentation.Group);
        Assert.True(task.Presentation.Close);
        Assert.Equal(TaskRevealProblemsKind.OnProblem, task.Presentation.RevealProblems);

        Assert.NotNull(task.ArgQuotings);
        Assert.Equal(
            [TaskShellQuoting.Default, TaskShellQuoting.Strong, TaskShellQuoting.Weak, TaskShellQuoting.Escape],
            task.ArgQuotings!);
    }

    [Fact]
    public void TasksJsonParser_ValidatesInvalidPresentationValues_AndReportsUnknownPresentationFields()
    {
        const string jsonc = """
        {
            "version": "2.0.0",
            "tasks": [
                {
                    "label": "bad-presentation",
                    "type": "shell",
                    "command": "echo hi",
                    "args": [
                        { "value": "x", "quoting": "bogus" }
                    ],
                    "presentation": {
                        "reveal": "sometimes",
                        "echo": "yes",
                        "focus": 1,
                        "panel": "floating",
                        "showReuseMessage": "no",
                        "clear": 0,
                        "group": 42,
                        "close": "true",
                        "revealProblems": "maybe",
                        "customUnknown": true
                    }
                }
            ]
        }
        """;

        var result = TasksJsonParser.Parse(jsonc, WorkspacePath);

        Assert.True(result.Succeeded);
        var task = Assert.Single(result.Tasks);
        Assert.Equal(TaskPresentationOptions.Default, task.Presentation);

        Assert.Contains(result.Diagnostics, d => d.Code == TaskParseDiagnosticCode.InvalidFieldValue && d.FieldName == "args[0].quoting");
        Assert.Contains(result.Diagnostics, d => d.Code == TaskParseDiagnosticCode.InvalidFieldValue && d.FieldName == "presentation.reveal");
        Assert.Contains(result.Diagnostics, d => d.Code == TaskParseDiagnosticCode.InvalidFieldValue && d.FieldName == "presentation.echo");
        Assert.Contains(result.Diagnostics, d => d.Code == TaskParseDiagnosticCode.InvalidFieldValue && d.FieldName == "presentation.focus");
        Assert.Contains(result.Diagnostics, d => d.Code == TaskParseDiagnosticCode.InvalidFieldValue && d.FieldName == "presentation.panel");
        Assert.Contains(result.Diagnostics, d => d.Code == TaskParseDiagnosticCode.InvalidFieldValue && d.FieldName == "presentation.showReuseMessage");
        Assert.Contains(result.Diagnostics, d => d.Code == TaskParseDiagnosticCode.InvalidFieldValue && d.FieldName == "presentation.clear");
        Assert.Contains(result.Diagnostics, d => d.Code == TaskParseDiagnosticCode.InvalidFieldValue && d.FieldName == "presentation.group");
        Assert.Contains(result.Diagnostics, d => d.Code == TaskParseDiagnosticCode.InvalidFieldValue && d.FieldName == "presentation.close");
        Assert.Contains(result.Diagnostics, d => d.Code == TaskParseDiagnosticCode.InvalidFieldValue && d.FieldName == "presentation.revealProblems");
        Assert.Contains(result.Diagnostics, d => d.Code == TaskParseDiagnosticCode.UnsupportedField && d.FieldName == "presentation.customUnknown");
    }

    // -------------------------------------------------------------------------
    // Issue #31: Windows PowerShell default shell & command composition
    // -------------------------------------------------------------------------

    [Fact]
    public void TaskRunner_ResolveWindowsDefaultShell_PrefersPwshThenWindowsPowerShellThenCmd()
    {
        const string sysDir = @"C:\Windows\System32";
        const string pathEnv = @"C:\Tools;C:\Program Files\PowerShell\7;C:\Windows\System32";
        const string pwshPath = @"C:\Program Files\PowerShell\7\pwsh.exe";
        const string winPsPath = @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe";
        const string comSpec = @"C:\Windows\System32\cmd.exe";

        // 1. Prefers pwsh.exe on PATH when installed.
        Assert.Equal(
            pwshPath,
            TaskRunnerService.ResolveWindowsDefaultShell(
                p => string.Equals(p, pwshPath, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(p, winPsPath, StringComparison.OrdinalIgnoreCase),
                pathEnv,
                sysDir,
                comSpec));

        // 2. Falls back to Windows PowerShell in System32\WindowsPowerShell\v1.0.
        Assert.Equal(
            winPsPath,
            TaskRunnerService.ResolveWindowsDefaultShell(
                p => string.Equals(p, winPsPath, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(p, comSpec, StringComparison.OrdinalIgnoreCase),
                pathEnv,
                sysDir,
                comSpec));

        // 3. Falls back to COMSPEC/cmd.exe only when PowerShell is unavailable.
        Assert.Equal(
            comSpec,
            TaskRunnerService.ResolveWindowsDefaultShell(
                p => string.Equals(p, comSpec, StringComparison.OrdinalIgnoreCase),
                pathEnv,
                sysDir,
                comSpec));
    }

    [Fact]
    public void TaskRunner_ClassifyShellExecutable_IdentifiesPowerShellCmdAndPosix()
    {
        Assert.Equal(TaskShellKind.PowerShell, TaskRunnerService.ClassifyShellExecutable(@"C:\Program Files\PowerShell\7\pwsh.exe"));
        Assert.Equal(TaskShellKind.PowerShell, TaskRunnerService.ClassifyShellExecutable(@"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe"));
        Assert.Equal(TaskShellKind.PowerShell, TaskRunnerService.ClassifyShellExecutable("/usr/local/bin/pwsh"));
        Assert.Equal(TaskShellKind.Cmd, TaskRunnerService.ClassifyShellExecutable(@"C:\Windows\System32\cmd.exe"));
        Assert.Equal(TaskShellKind.Cmd, TaskRunnerService.ClassifyShellExecutable("CMD.EXE"));
        Assert.Equal(TaskShellKind.Posix, TaskRunnerService.ClassifyShellExecutable("/bin/sh"));
        Assert.Equal(TaskShellKind.Posix, TaskRunnerService.ClassifyShellExecutable(@"C:\Program Files\Git\bin\bash.exe"));
    }

    [Fact]
    public void TaskRunner_ComposeShellCommandLine_PowerShellPreservesPublishDirAndSemicolonChaining_WhileQuotingPathsWithSpaces()
    {
        var composed = TaskRunnerService.ComposeShellCommandLine(
            "dotnet",
            [
                "publish",
                @"D:\My Workspace\MyApp\MyApp.csproj",
                "-p:PublishProfile=FolderProfile",
                "-p:PublishDir=\"D:\\Workspace\\MySolution\\MyApp\\bin\\publish\";",
                "if ($LASTEXITCODE -eq 0) { Write-Host 'OK' }",
            ],
            TaskShellKind.PowerShell);

        Assert.Equal(
            "dotnet publish 'D:\\My Workspace\\MyApp\\MyApp.csproj' -p:PublishProfile=FolderProfile " +
            "-p:PublishDir=\"D:\\Workspace\\MySolution\\MyApp\\bin\\publish\"; " +
            "if ($LASTEXITCODE -eq 0) { Write-Host 'OK' }",
            composed);

        // Executable path with spaces uses PowerShell call operator `& '...'`.
        var quotedExe = TaskRunnerService.ComposeShellCommandLine(
            @"C:\Program Files\dotnet\dotnet.exe",
            ["publish", @"-p:PublishDir=D:\My Workspace\publish"],
            TaskShellKind.PowerShell);

        Assert.Equal(
            "& 'C:\\Program Files\\dotnet\\dotnet.exe' publish '-p:PublishDir=D:\\My Workspace\\publish'",
            quotedExe);

        // Explicit ShellQuotedString modes.
        var explicitQuoting = TaskRunnerService.ComposeShellCommandLine(
            "tool",
            ["Bob's Folder", "say \"hi\"", "a b;c"],
            TaskShellKind.PowerShell,
            [TaskShellQuoting.Strong, TaskShellQuoting.Weak, TaskShellQuoting.Escape]);

        Assert.Equal("tool 'Bob''s Folder' \"say `\"hi`\"\" a` b`;c", explicitQuoting);
    }

    [Fact]
    public void TaskRunner_TryBuildProcessStartInfo_UsesPowerShellNoProfileCommand_AndProtectsCmdQuotes()
    {
        var psTask = new TaskDefinition
        {
            Id = "ps-publish",
            WorkspaceRoot = WorkspacePath,
            Label = "Publish (PowerShell)",
            ExecutionType = TaskExecutionType.Shell,
            ShellExecutable = @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe",
            Command = "dotnet",
            Args =
            [
                "publish",
                @"D:\Workspace\MySolution\MyApp\MyApp.csproj",
                "-p:PublishDir=\"D:\\Workspace\\MySolution\\MyApp\\bin\\publish\";",
                "if ($LASTEXITCODE -eq 0) { echo ok }",
            ],
        };

        Assert.True(TaskRunnerService.TryBuildProcessStartInfo(
            psTask,
            WorkspacePath,
            new TaskExecutionOptions { IsWorkspaceTrusted = true },
            out var psStartInfo,
            out var psErr), psErr);

        Assert.NotNull(psStartInfo);
        Assert.Equal(@"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe", psStartInfo!.FileName);
        Assert.Equal(3, psStartInfo.ArgumentList.Count);
        Assert.Equal("-NoProfile", psStartInfo.ArgumentList[0]);
        Assert.Equal("-Command", psStartInfo.ArgumentList[1]);
        Assert.Equal(
            "dotnet publish D:\\Workspace\\MySolution\\MyApp\\MyApp.csproj " +
            "-p:PublishDir=\"D:\\Workspace\\MySolution\\MyApp\\bin\\publish\"; " +
            "if ($LASTEXITCODE -eq 0) { echo ok }",
            psStartInfo.ArgumentList[2]);

        // Explicit cmd.exe task with quoted PublishDir must NOT escape internal quotes as \".
        var cmdTask = new TaskDefinition
        {
            Id = "cmd-publish",
            WorkspaceRoot = WorkspacePath,
            Label = "Publish (CMD)",
            ExecutionType = TaskExecutionType.Shell,
            ShellExecutable = @"C:\Windows\System32\cmd.exe",
            Command = "dotnet",
            Args =
            [
                "publish",
                @"D:\My Workspace\MyApp.csproj",
                "-p:PublishDir=\"D:\\My Workspace\\bin\\publish\"",
            ],
        };

        Assert.True(TaskRunnerService.TryBuildProcessStartInfo(
            cmdTask,
            WorkspacePath,
            new TaskExecutionOptions { IsWorkspaceTrusted = true },
            out var cmdStartInfo,
            out var cmdErr), cmdErr);

        Assert.NotNull(cmdStartInfo);
        Assert.Equal(@"C:\Windows\System32\cmd.exe", cmdStartInfo!.FileName);
        Assert.DoesNotContain("\\\"", cmdStartInfo.Arguments, StringComparison.Ordinal);
        Assert.Equal(
            "/d /s /c \"dotnet publish \"D:\\My Workspace\\MyApp.csproj\" -p:PublishDir=\"D:\\My Workspace\\bin\\publish\"\"",
            cmdStartInfo.Arguments);

        // POSIX shell preserves balanced quotes while quoting plain paths with spaces.
        var posixCmd = TaskRunnerService.ComposeShellCommandLine(
            "dotnet",
            ["publish", "/tmp/my app/App.csproj", "-p:PublishDir=\"/tmp/my app/out\""],
            TaskShellKind.Posix);
        Assert.Equal("dotnet publish '/tmp/my app/App.csproj' -p:PublishDir=\"/tmp/my app/out\"", posixCmd);
    }

    // -------------------------------------------------------------------------
    // Issue #32: ExtensionTreeView large tree flattening, windowing & bounded auto-expand
    // -------------------------------------------------------------------------

    private static ExtensionTreeItem MakeTreeItem(
        string handle,
        string? parentHandle,
        string label,
        int collapsibleState) =>
        new(
            Handle: handle,
            ParentHandle: parentHandle,
            Label: label,
            Description: null,
            Tooltip: null,
            CollapsibleState: collapsibleState,
            ContextValue: null,
            IconId: null,
            CommandId: null,
            CommandTitle: null,
            CommandArgumentsJson: null,
            ResourceUri: null);

    [Fact]
    public void ExtensionTreeView_FlattenVisibleRows_HandlesLargeTestTreeLoadingAndCycles()
    {
        const int classCount = 100;
        const int testsPerClass = 50; // 5,000 leaf tests + 100 classes + 1 assembly = 5,101 rows
        var map = new Dictionary<string, IReadOnlyList<ExtensionTreeItem>>(StringComparer.Ordinal);
        var expanded = new HashSet<string>(StringComparer.Ordinal) { "asm:0" };
        var loading = new HashSet<string>(StringComparer.Ordinal);

        var root = MakeTreeItem("asm:0", null, "UnitTests.dll", collapsibleState: 2);
        var classes = new List<ExtensionTreeItem>(classCount);
        for (int c = 0; c < classCount; c++)
        {
            var classHandle = $"cls:{c}";
            classes.Add(MakeTreeItem(classHandle, "asm:0", $"TestSuite{c}", collapsibleState: 2));
            expanded.Add(classHandle);

            var tests = new List<ExtensionTreeItem>(testsPerClass);
            for (int t = 0; t < testsPerClass; t++)
                tests.Add(MakeTreeItem($"test:{c}:{t}", classHandle, $"ShouldWork_{t}", collapsibleState: 0));
            map[classHandle] = tests;
        }
        map["asm:0"] = classes;

        var rows = ExtensionTreeView.FlattenVisibleRows([root], map, expanded, loading);
        Assert.Equal(1 + classCount + classCount * testsPerClass, rows.Count);
        Assert.Equal(0, rows[0].Depth);
        Assert.True(rows[0].IsExpanded);
        Assert.Equal(1, rows[1].Depth);
        Assert.Equal(2, rows[2].Depth);
        Assert.False(rows[2].Collapsible);

        // Collapsing cls:0 immediately hides its 50 children without modifying map.
        expanded.Remove("cls:0");
        var afterCollapse = ExtensionTreeView.FlattenVisibleRows([root], map, expanded, loading);
        Assert.Equal(rows.Count - testsPerClass, afterCollapse.Count);

        // Expanded node with no cached children but marked loading emits a loading placeholder row.
        var loadingNode = MakeTreeItem("lazy:1", null, "LazySuite", collapsibleState: 1);
        var loadingRows = ExtensionTreeView.FlattenVisibleRows(
            [loadingNode],
            new Dictionary<string, IReadOnlyList<ExtensionTreeItem>>(StringComparer.Ordinal),
            new HashSet<string>(StringComparer.Ordinal) { "lazy:1" },
            new HashSet<string>(StringComparer.Ordinal) { "lazy:1" });
        Assert.Equal(2, loadingRows.Count);
        Assert.True(loadingRows[1].IsLoadingPlaceholder);
        Assert.Equal("lazy:1", loadingRows[1].ParentHandle);
        Assert.Equal(1, loadingRows[1].Depth);

        // Cycle protection prevents infinite recursion.
        var cyclicA = MakeTreeItem("cyc:a", null, "A", collapsibleState: 2);
        var cyclicB = MakeTreeItem("cyc:b", "cyc:a", "B", collapsibleState: 2);
        var cyclicMap = new Dictionary<string, IReadOnlyList<ExtensionTreeItem>>(StringComparer.Ordinal)
        {
            ["cyc:a"] = [cyclicB],
            ["cyc:b"] = [cyclicA],
        };
        var cyclicRows = ExtensionTreeView.FlattenVisibleRows(
            [cyclicA],
            cyclicMap,
            new HashSet<string>(StringComparer.Ordinal) { "cyc:a", "cyc:b" },
            new HashSet<string>(StringComparer.Ordinal));
        Assert.Equal(3, cyclicRows.Count); // A -> B -> A (stopped before expanding A again)
    }

    [Fact]
    public void ExtensionTreeView_ComputeVirtualWindow_BoundsRenderedSliceAndClampsOverflowScroll()
    {
        const int totalRows = 5000;
        const double viewportHeight = 440.0; // 20 visible rows at 22px each

        // Top of list
        var (firstTop, lastTop) = ExtensionTreeView.ComputeVirtualWindow(totalRows, scrollTop: 0.0, viewportHeight);
        Assert.Equal(0, firstTop);
        Assert.Equal(20 + ExtensionTreeView.OverscanRows * 2, lastTop);
        Assert.True((lastTop - firstTop) <= 80);

        // Middle of list (row ~2500)
        var (firstMid, lastMid) = ExtensionTreeView.ComputeVirtualWindow(
            totalRows,
            scrollTop: 2500 * ExtensionTreeView.VirtualRowHeightPx,
            viewportHeight);
        Assert.Equal(2500 - ExtensionTreeView.OverscanRows, firstMid);
        Assert.Equal(firstMid + 20 + ExtensionTreeView.OverscanRows * 2, lastMid);

        // Overscrolled past shrunken tree height -> clamps cleanly to bottom viewport
        var (firstClamped, lastClamped) = ExtensionTreeView.ComputeVirtualWindow(
            totalRows: 300,
            scrollTop: 999_999.0,
            viewportHeight);
        Assert.Equal(300, lastClamped);
        Assert.InRange(lastClamped - firstClamped, 20, 60);

        // Pre-layout zero viewport height falls back to DefaultViewportHeightPx
        var (firstFallback, lastFallback) = ExtensionTreeView.ComputeVirtualWindow(totalRows, scrollTop: 0.0, viewportHeight: 0.0);
        Assert.Equal(0, firstFallback);
        Assert.True(lastFallback > 0 && lastFallback < 100);
    }

    [Fact]
    public async Task ExtensionTreeView_PopulateExpandedDescendants_CapsAutoExpandNodesAndBoundsConcurrency()
    {
        // 200 root nodes all marked CollapsibleState == 2 (Expanded), plus 1 user-collapsed node.
        var roots = Enumerable.Range(0, 200)
            .Select(i => MakeTreeItem($"node:{i}", null, $"Suite {i}", collapsibleState: 2))
            .ToArray();

        var collapsedByUser = new HashSet<string>(StringComparer.Ordinal) { "node:0" };
        var previouslyExpanded = new HashSet<string>(StringComparer.Ordinal) { "node:150" };
        var fetched = new Dictionary<string, IReadOnlyList<ExtensionTreeItem>>(StringComparer.Ordinal);
        var autoExpand = new HashSet<string>(StringComparer.Ordinal);

        int inFlight = 0;
        int peakConcurrency = 0;
        int totalCalls = 0;
        var gateLock = new Lock();

        async Task<IReadOnlyList<ExtensionTreeItem>> FakeFetchAsync(string handle, CancellationToken ct)
        {
            lock (gateLock)
            {
                totalCalls++;
                inFlight++;
                if (inFlight > peakConcurrency)
                    peakConcurrency = inFlight;
            }

            await Task.Delay(15, ct).ConfigureAwait(false);

            lock (gateLock)
                inFlight--;

            // Return leaf children so depth doesn't consume extra budget.
            return [MakeTreeItem($"{handle}:leaf", handle, "TestMethod", collapsibleState: 0)];
        }

        const int maxAutoNodes = 24;
        const int maxConcurrency = 4;

        await ExtensionTreeView.PopulateExpandedDescendantsCoreAsync(
            roots,
            startDepth: 0,
            previouslyExpanded: previouslyExpanded,
            collapsedByUser: collapsedByUser,
            fetchChildren: FakeFetchAsync,
            fetched: fetched,
            autoExpand: autoExpand,
            ct: CancellationToken.None,
            maxAutoExpandDepth: 3,
            maxAutoExpandedNodes: maxAutoNodes,
            maxTotalExpandedFetches: 64,
            maxConcurrency: maxConcurrency);

        // User-collapsed node:0 must NOT be fetched or auto-expanded.
        Assert.False(fetched.ContainsKey("node:0"));
        Assert.DoesNotContain("node:0", autoExpand);

        // Previously expanded node:150 MUST be restored even beyond the first 24 auto-expanded nodes.
        Assert.True(fetched.ContainsKey("node:150"));

        // Total fetches = 24 auto-expanded + 1 previously expanded = 25 (never 200!).
        Assert.Equal(maxAutoNodes + 1, totalCalls);
        Assert.Equal(maxAutoNodes + 1, fetched.Count);

        // Concurrency was bounded to <= 4 and actually ran in parallel (> 1).
        Assert.InRange(peakConcurrency, 2, maxConcurrency);
    }
}

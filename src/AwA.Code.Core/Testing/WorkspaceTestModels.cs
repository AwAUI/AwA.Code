namespace AwA.Code.Core.Testing;

/// <summary>Supported native and extension test frameworks in the workspace testing engine.</summary>
public enum WorkspaceTestFramework
{
    DotNet,
    Node,
    Python,
    Go,
    Rust,
    Extension,
}

/// <summary>Execution state of a test case or test container node.</summary>
public enum WorkspaceTestRunState
{
    Idle,
    Queued,
    Running,
    Passed,
    Failed,
    Skipped,
    Errored,
}

/// <summary>Clickable source location parsed from a test failure stack trace.</summary>
public readonly record struct TestStackFrame(string FilePath, int LineNumber, string DisplayText);

/// <summary>Immutable node in the workspace test tree (framework root, project/file/suite container, or leaf test case).</summary>
public sealed record WorkspaceTestNode(
    string Id,
    string Label,
    string? Detail,
    WorkspaceTestFramework Framework,
    string? ProjectOrSuitePath,
    string? FilePath,
    int LineNumber,
    string? FullyQualifiedName,
    bool IsContainer,
    IReadOnlyList<WorkspaceTestNode> Children,
    WorkspaceTestRunState State = WorkspaceTestRunState.Idle,
    double? DurationMs = null,
    string? ErrorMessage = null,
    IReadOnlyList<TestStackFrame>? StackFrames = null);

/// <summary>Aggregated leaf test counts for a <see cref="WorkspaceTestSnapshot"/>.</summary>
public sealed record WorkspaceTestRunSummary(int Total, int Passed, int Failed, int Skipped, int Running)
{
    public static WorkspaceTestRunSummary Empty { get; } = new(0, 0, 0, 0, 0);

    /// <summary>Computes leaf-node summary counts across <paramref name="roots"/>.</summary>
    public static WorkspaceTestRunSummary FromRoots(IReadOnlyList<WorkspaceTestNode> roots)
    {
        ArgumentNullException.ThrowIfNull(roots);

        var total = 0;
        var passed = 0;
        var failed = 0;
        var skipped = 0;
        var running = 0;

        Accumulate(roots, ref total, ref passed, ref failed, ref skipped, ref running);
        return new WorkspaceTestRunSummary(total, passed, failed, skipped, running);
    }

    private static void Accumulate(
        IReadOnlyList<WorkspaceTestNode> nodes,
        ref int total,
        ref int passed,
        ref int failed,
        ref int skipped,
        ref int running)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (node.IsContainer)
            {
                if (node.Children.Count > 0)
                {
                    Accumulate(node.Children, ref total, ref passed, ref failed, ref skipped, ref running);
                }

                continue;
            }

            total++;
            switch (node.State)
            {
                case WorkspaceTestRunState.Passed:
                    passed++;
                    break;
                case WorkspaceTestRunState.Failed:
                case WorkspaceTestRunState.Errored:
                    failed++;
                    break;
                case WorkspaceTestRunState.Skipped:
                    skipped++;
                    break;
                case WorkspaceTestRunState.Running:
                case WorkspaceTestRunState.Queued:
                    running++;
                    break;
            }
        }
    }
}

/// <summary>Immutable snapshot of discovered workspace tests and their latest execution results.</summary>
public sealed record WorkspaceTestSnapshot(
    string WorkspaceRoot,
    IReadOnlyList<WorkspaceTestNode> Roots,
    WorkspaceTestRunSummary Summary,
    DateTimeOffset UpdatedAtUtc)
{
    public static WorkspaceTestSnapshot Empty(string workspaceRoot) =>
        new(workspaceRoot, [], WorkspaceTestRunSummary.Empty, DateTimeOffset.UtcNow);
}

/// <summary>Normalized execution outcome for a single test parsed from TRX or runner stdout/stderr.</summary>
public sealed record WorkspaceTestOutcome(
    string TestName,
    string? FullyQualifiedName,
    WorkspaceTestRunState State,
    double? DurationMs = null,
    string? ErrorMessage = null,
    string? StackTrace = null,
    IReadOnlyList<TestStackFrame>? StackFrames = null);

/// <summary>Process invocation specification for running external test commands.</summary>
public sealed record TestProcessRequest(
    string FileName,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    IReadOnlyDictionary<string, string>? EnvironmentVariables = null);

/// <summary>Captured process execution result from <see cref="ITestProcessRunner"/>.</summary>
public sealed record TestProcessResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    TimeSpan Elapsed,
    bool Cancelled = false);

/// <summary>Abstraction for running test runner processes with live output streaming and cancellation.</summary>
public interface ITestProcessRunner
{
    Task<TestProcessResult> RunAsync(TestProcessRequest request, Action<string>? onOutputLine, CancellationToken ct);
}

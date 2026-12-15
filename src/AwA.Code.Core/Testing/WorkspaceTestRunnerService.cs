using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Xml;

namespace AwA.Code.Core.Testing;

/// <summary>
/// Default <see cref="ITestProcessRunner"/> that executes OS child processes with concurrent stdout/stderr
/// streaming and terminates the entire process tree on cancellation so zero child processes leak.
/// </summary>
public sealed class SystemTestProcessRunner : ITestProcessRunner
{
    public async Task<TestProcessResult> RunAsync(
        TestProcessRequest request,
        Action<string>? onOutputLine,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var startInfo = new ProcessStartInfo
        {
            FileName = request.FileName,
            WorkingDirectory = string.IsNullOrWhiteSpace(request.WorkingDirectory)
                ? Environment.CurrentDirectory
                : request.WorkingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        for (var i = 0; i < request.Arguments.Count; i++)
        {
            startInfo.ArgumentList.Add(request.Arguments[i]);
        }

        if (request.EnvironmentVariables is not null)
        {
            foreach (var (key, value) in request.EnvironmentVariables)
            {
                startInfo.Environment[key] = value;
            }
        }

        var sw = Stopwatch.StartNew();
        using var process = new Process { StartInfo = startInfo };

        if (ct.IsCancellationRequested)
        {
            return new TestProcessResult(-1, string.Empty, "Cancelled before start.", TimeSpan.Zero, Cancelled: true);
        }

        try
        {
            if (!process.Start())
            {
                return new TestProcessResult(-1, string.Empty, $"Failed to start process '{request.FileName}'.", sw.Elapsed);
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return new TestProcessResult(-1, string.Empty, ex.Message, sw.Elapsed);
        }

        var stdoutBuilder = new StringBuilder();
        var stderrBuilder = new StringBuilder();
        var cancelled = false;

        using var reg = ct.Register(() =>
        {
            cancelled = true;
            TryKillProcessTree(process);
        });

        try
        {
            var stdoutTask = DrainStreamAsync(process.StandardOutput, stdoutBuilder, onOutputLine);
            var stderrTask = DrainStreamAsync(process.StandardError, stderrBuilder, onOutputLine);

            try
            {
                await process.WaitForExitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
                TryKillProcessTree(process);
            }

            // Wait briefly for stream readers to finish draining after exit or tree-kill.
            var drainAll = Task.WhenAll(stdoutTask, stderrTask);
            if (cancelled)
            {
                await Task.WhenAny(drainAll, Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None)).ConfigureAwait(false);
            }
            else
            {
                await drainAll.ConfigureAwait(false);
            }

            sw.Stop();
            var exitCode = SafeGetExitCode(process);
            return new TestProcessResult(
                exitCode,
                stdoutBuilder.ToString(),
                stderrBuilder.ToString(),
                sw.Elapsed,
                Cancelled: cancelled);
        }
        finally
        {
            TryKillProcessTree(process);
        }
    }

    private static async Task DrainStreamAsync(
        StreamReader reader,
        StringBuilder buffer,
        Action<string>? onOutputLine)
    {
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (buffer.Length > 0)
                {
                    buffer.Append('\n');
                }

                buffer.Append(line);
                onOutputLine?.Invoke(line);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
        }
    }

    private static int SafeGetExitCode(Process process)
    {
        try
        {
            return process.HasExited ? process.ExitCode : -1;
        }
        catch
        {
            return -1;
        }
    }
}

/// <summary>
/// Native multi-language test execution engine supporting .NET (TRX), JS/TS (Vitest/Jest/npm),
/// Python (pytest), Go (go test), and Rust (cargo test) with live progress snapshots and clickable stack frames.
/// </summary>
public sealed class WorkspaceTestRunnerService
{
    private static readonly SearchValues<char> s_lineBreakChars = SearchValues.Create('\r', '\n');

    private readonly ITestProcessRunner _processRunner;

    public WorkspaceTestRunnerService(ITestProcessRunner? processRunner = null)
    {
        _processRunner = processRunner ?? new SystemTestProcessRunner();
    }

    // -------------------------------------------------------------------------
    // Public Run API
    // -------------------------------------------------------------------------

    /// <summary>
    /// Runs the selected test nodes (or all tests when <paramref name="targetNodeIds"/> is null or empty),
    /// emitting incremental snapshots to <paramref name="onProgress"/> and process output lines to <paramref name="onOutputLine"/>.
    /// </summary>
    public async Task<WorkspaceTestSnapshot> RunAsync(
        WorkspaceTestSnapshot current,
        IReadOnlyList<string>? targetNodeIds,
        Action<WorkspaceTestSnapshot>? onProgress,
        Action<string>? onOutputLine,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(current);

        var selectedLeaves = ResolveSelectedLeaves(current.Roots, targetNodeIds, out var explicitlyTargetedContainerFqns);
        if (selectedLeaves.Count == 0)
        {
            return current;
        }

        Dictionary<string, LeafExecutionState> stateById = [with(capacity: selectedLeaves.Count, StringComparer.Ordinal)];
        foreach (var leaf in selectedLeaves)
        {
            stateById[leaf.Id] = new LeafExecutionState(WorkspaceTestRunState.Queued, null, null, null);
        }

        var snapshot = RebuildSnapshot(current, stateById);
        onProgress?.Invoke(snapshot);

        // Group selected leaves into execution batches by (Framework, ProjectOrSuitePath).
        var allLeavesByGroup = GroupAllLeaves(current.Roots);
        var batches = GroupSelectedLeaves(selectedLeaves);

        for (var b = 0; b < batches.Count; b++)
        {
            var batch = batches[b];
            if (ct.IsCancellationRequested)
            {
                RevertPendingToIdle(batches, b, stateById);
                snapshot = RebuildSnapshot(current, stateById);
                onProgress?.Invoke(snapshot);
                return snapshot;
            }

            foreach (var leaf in batch.Leaves)
            {
                stateById[leaf.Id] = new LeafExecutionState(WorkspaceTestRunState.Running, null, null, null);
            }

            snapshot = RebuildSnapshot(current, stateById);
            onProgress?.Invoke(snapshot);

            var groupTotalCount = allLeavesByGroup.TryGetValue((batch.Framework, batch.ProjectOrSuitePath), out var totalInGroup)
                ? totalInGroup
                : batch.Leaves.Count;
            var isFullGroupRun = batch.Leaves.Count >= groupTotalCount;

            var batchCancelled = batch.Framework switch
            {
                WorkspaceTestFramework.DotNet => await RunDotNetBatchAsync(
                    current.WorkspaceRoot,
                    batch,
                    isFullGroupRun,
                    explicitlyTargetedContainerFqns,
                    stateById,
                    onOutputLine,
                    ct).ConfigureAwait(false),
                WorkspaceTestFramework.Node => await RunNodeBatchAsync(
                    current.WorkspaceRoot,
                    batch,
                    isFullGroupRun,
                    stateById,
                    onOutputLine,
                    ct).ConfigureAwait(false),
                WorkspaceTestFramework.Python => await RunPythonBatchAsync(
                    current.WorkspaceRoot,
                    batch,
                    isFullGroupRun,
                    stateById,
                    onOutputLine,
                    ct).ConfigureAwait(false),
                WorkspaceTestFramework.Go => await RunGoBatchAsync(
                    current.WorkspaceRoot,
                    batch,
                    isFullGroupRun,
                    stateById,
                    onOutputLine,
                    ct).ConfigureAwait(false),
                WorkspaceTestFramework.Rust => await RunRustBatchAsync(
                    current.WorkspaceRoot,
                    batch,
                    isFullGroupRun,
                    stateById,
                    onOutputLine,
                    ct).ConfigureAwait(false),
                _ => ApplyUnsupportedFramework(batch, stateById),
            };

            if (batchCancelled || ct.IsCancellationRequested)
            {
                RevertPendingToIdle(batches, b + 1, stateById);
                snapshot = RebuildSnapshot(current, stateById);
                onProgress?.Invoke(snapshot);
                return snapshot;
            }

            snapshot = RebuildSnapshot(current, stateById);
            onProgress?.Invoke(snapshot);
        }

        return snapshot;
    }

    // -------------------------------------------------------------------------
    // TRX XML Parser (100% Native AOT-Safe via XmlReader)
    // -------------------------------------------------------------------------

    private readonly record struct RawTrxResult(
        string? TestId,
        string TestName,
        WorkspaceTestRunState State,
        double? DurationMs,
        string? ErrorMessage,
        string? StackTrace);

    /// <summary>
    /// Parses a VSTest <c>.trx</c> XML document into normalized <see cref="WorkspaceTestOutcome"/> items,
    /// including clickable Unix and Windows <see cref="TestStackFrame"/> entries.
    /// </summary>
    public static IReadOnlyList<WorkspaceTestOutcome> ParseTrxXml(string trxXml)
    {
        if (string.IsNullOrWhiteSpace(trxXml))
        {
            return [];
        }

        List<RawTrxResult> rawResults = [];
        Dictionary<string, string> fqnByTestId = [with(StringComparer.OrdinalIgnoreCase)];

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
            IgnoreWhitespace = true,
            IgnoreComments = true,
        };

        try
        {
            using var stringReader = new StringReader(trxXml);
            using var reader = XmlReader.Create(stringReader, settings);

            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element)
                {
                    continue;
                }

                if (string.Equals(reader.LocalName, "UnitTestResult", StringComparison.Ordinal))
                {
                    var testId = reader.GetAttribute("testId");
                    var testName = reader.GetAttribute("testName") ?? string.Empty;
                    var outcomeStr = reader.GetAttribute("outcome");
                    var durationStr = reader.GetAttribute("duration");

                    var state = ParseTrxOutcomeState(outcomeStr);
                    double? durationMs = ParseTrxDurationMs(durationStr);
                    string? errorMessage = null;
                    string? stackTrace = null;

                    if (!reader.IsEmptyElement)
                    {
                        var depth = reader.Depth;
                        var hasNode = reader.Read();
                        while (hasNode)
                        {
                            if (reader.NodeType == XmlNodeType.EndElement
                                && reader.Depth == depth
                                && string.Equals(reader.LocalName, "UnitTestResult", StringComparison.Ordinal))
                            {
                                break;
                            }

                            if (reader.NodeType == XmlNodeType.Element)
                            {
                                if (string.Equals(reader.LocalName, "Message", StringComparison.Ordinal))
                                {
                                    errorMessage = reader.ReadElementContentAsString();
                                    // ReadElementContentAsString leaves the reader positioned on the next sibling node.
                                    continue;
                                }

                                if (string.Equals(reader.LocalName, "StackTrace", StringComparison.Ordinal))
                                {
                                    stackTrace = reader.ReadElementContentAsString();
                                    continue;
                                }
                            }

                            hasNode = reader.Read();
                        }
                    }

                    rawResults.Add(new RawTrxResult(testId, testName, state, durationMs, errorMessage, stackTrace));
                }
                else if (string.Equals(reader.LocalName, "UnitTest", StringComparison.Ordinal))
                {
                    var id = reader.GetAttribute("id");
                    var unitName = reader.GetAttribute("name");
                    string? className = null;
                    string? methodName = null;

                    if (!reader.IsEmptyElement)
                    {
                        var depth = reader.Depth;
                        while (reader.Read())
                        {
                            if (reader.NodeType == XmlNodeType.EndElement
                                && reader.Depth == depth
                                && string.Equals(reader.LocalName, "UnitTest", StringComparison.Ordinal))
                            {
                                break;
                            }

                            if (reader.NodeType == XmlNodeType.Element
                                && string.Equals(reader.LocalName, "TestMethod", StringComparison.Ordinal))
                            {
                                className = reader.GetAttribute("className");
                                methodName = reader.GetAttribute("name");
                            }
                        }
                    }

                    if (!string.IsNullOrEmpty(id))
                    {
                        var fqn = BuildTrxFqn(className, methodName, unitName);
                        if (!string.IsNullOrEmpty(fqn))
                        {
                            fqnByTestId[id] = fqn;
                        }
                    }
                }
            }
        }
        catch (XmlException)
        {
            return [];
        }

        List<WorkspaceTestOutcome> outcomes = [with(capacity: rawResults.Count)];
        foreach (var raw in rawResults)
        {
            var fqn = (!string.IsNullOrEmpty(raw.TestId) && fqnByTestId.TryGetValue(raw.TestId, out var resolved))
                ? resolved
                : StripTheoryParameters(raw.TestName);
            var frames = ParseStackFrames(raw.StackTrace);

            outcomes.Add(new WorkspaceTestOutcome(
                TestName: raw.TestName,
                FullyQualifiedName: fqn,
                State: raw.State,
                DurationMs: raw.DurationMs,
                ErrorMessage: string.IsNullOrWhiteSpace(raw.ErrorMessage) ? null : raw.ErrorMessage.Trim(),
                StackTrace: string.IsNullOrWhiteSpace(raw.StackTrace) ? null : raw.StackTrace.Trim(),
                StackFrames: frames.Count > 0 ? frames : null));
        }

        return outcomes;
    }

    // -------------------------------------------------------------------------
    // Multi-Language Stack Frame Parser (Pure Span, Zero RegexOptions.Compiled)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Extracts clickable <see cref="TestStackFrame"/> items from .NET, JS/TS, Python, Go, and Rust stack traces.
    /// </summary>
    public static IReadOnlyList<TestStackFrame> ParseStackFrames(string? stackTrace)
    {
        if (string.IsNullOrWhiteSpace(stackTrace))
        {
            return [];
        }

        List<TestStackFrame> frames = [];
        var span = stackTrace.AsSpan();
        var pos = 0;

        while (pos < span.Length)
        {
            var relBreak = span[pos..].IndexOfAny(s_lineBreakChars);
            ReadOnlySpan<char> line;
            if (relBreak < 0)
            {
                line = span[pos..];
                pos = span.Length;
            }
            else
            {
                line = span.Slice(pos, relBreak);
                var breakIdx = pos + relBreak;
                pos = span[breakIdx] == '\r' && breakIdx + 1 < span.Length && span[breakIdx + 1] == '\n'
                    ? breakIdx + 2
                    : breakIdx + 1;
            }

            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (TryParseDotNetStackFrame(trimmed, out var frame)
                || TryParsePythonStackFrame(trimmed, out frame)
                || TryParseJsStackFrame(trimmed, out frame)
                || TryParseGoStackFrame(trimmed, out frame)
                || TryParseRustStackFrame(trimmed, out frame))
            {
                frames.Add(frame);
            }
        }

        return frames;
    }

    private static bool TryParseDotNetStackFrame(ReadOnlySpan<char> line, out TestStackFrame frame)
    {
        // Format: "at Ns.Type.Method() in /path/to/File.cs:line 42"
        // or Windows: "at Ns.Type.Method() in C:\repo\File.cs:line 42"
        frame = default;
        const string marker = ":line ";
        var lineIdx = line.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (lineIdx <= 0)
        {
            return false;
        }

        var numSpan = line[(lineIdx + marker.Length)..].Trim();
        var numEnd = 0;
        while (numEnd < numSpan.Length && char.IsAsciiDigit(numSpan[numEnd]))
        {
            numEnd++;
        }

        if (numEnd == 0 || !int.TryParse(numSpan[..numEnd], NumberStyles.None, CultureInfo.InvariantCulture, out var lineNumber) || lineNumber <= 0)
        {
            return false;
        }

        var beforeMarker = line[..lineIdx];
        const string inMarker = " in ";
        var inIdx = beforeMarker.LastIndexOf(inMarker, StringComparison.Ordinal);
        var pathSpan = (inIdx >= 0 ? beforeMarker[(inIdx + inMarker.Length)..] : beforeMarker).Trim();
        if (pathSpan.Length == 0)
        {
            return false;
        }

        frame = new TestStackFrame(pathSpan.ToString(), lineNumber, line.ToString());
        return true;
    }

    private static bool TryParsePythonStackFrame(ReadOnlySpan<char> line, out TestStackFrame frame)
    {
        // Format: File "/path/test_math.py", line 27, in test_add
        // or Windows: File "C:\path\test_math.py", line 27, in test_add
        frame = default;
        const string prefix = "File \"";
        var start = line.IndexOf(prefix, StringComparison.Ordinal);
        if (start < 0)
        {
            return false;
        }

        var pathStart = start + prefix.Length;
        var rest = line[pathStart..];
        var endQuote = rest.IndexOf('"');
        if (endQuote <= 0)
        {
            return false;
        }

        var pathSpan = rest[..endQuote];
        var afterQuote = rest[(endQuote + 1)..];
        const string lineMarker = "line ";
        var lineIdx = afterQuote.IndexOf(lineMarker, StringComparison.OrdinalIgnoreCase);
        if (lineIdx < 0)
        {
            return false;
        }

        var numSpan = afterQuote[(lineIdx + lineMarker.Length)..];
        var numEnd = 0;
        while (numEnd < numSpan.Length && char.IsAsciiDigit(numSpan[numEnd]))
        {
            numEnd++;
        }

        if (numEnd == 0 || !int.TryParse(numSpan[..numEnd], NumberStyles.None, CultureInfo.InvariantCulture, out var lineNumber) || lineNumber <= 0)
        {
            return false;
        }

        frame = new TestStackFrame(pathSpan.ToString(), lineNumber, line.ToString());
        return true;
    }

    private static bool TryParseJsStackFrame(ReadOnlySpan<char> line, out TestStackFrame frame)
    {
        // Formats:
        //   at Object.<anonymous> (/Users/dev/math.test.ts:15:12)
        //   at fn (C:\dev\math.test.ts:15:12)
        //   at file:///Users/dev/math.test.ts:15:12
        //   at /Users/dev/math.test.ts:15:12
        frame = default;
        if (!line.StartsWith("at ", StringComparison.Ordinal))
        {
            return false;
        }

        var candidate = line[3..].Trim();
        var openParen = candidate.LastIndexOf('(');
        var closeParen = candidate.LastIndexOf(')');
        if (openParen >= 0 && closeParen > openParen)
        {
            candidate = candidate[(openParen + 1)..closeParen].Trim();
        }

        if (candidate.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
        {
            candidate = candidate[7..];
            // Normalize Windows file:///C:/... -> C:/...
            if (candidate.Length >= 3 && candidate[0] == '/' && char.IsAsciiLetter(candidate[1]) && candidate[2] == ':')
            {
                candidate = candidate[1..];
            }
        }

        if (!TrySplitTrailingPathLineCol(candidate, out var pathSpan, out var lineNumber))
        {
            return false;
        }

        if (pathSpan.StartsWith("node:", StringComparison.OrdinalIgnoreCase)
            || pathSpan.StartsWith("internal/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        frame = new TestStackFrame(pathSpan.ToString(), lineNumber, line.ToString());
        return true;
    }

    private static bool TryParseGoStackFrame(ReadOnlySpan<char> line, out TestStackFrame frame)
    {
        // Formats:
        //   calc_test.go:19: expected 4, got 5
        //   /Users/dev/calc_test.go:19 +0x45
        //   C:\dev\calc_test.go:19
        frame = default;
        var goIdx = line.IndexOf(".go:", StringComparison.OrdinalIgnoreCase);
        if (goIdx <= 0)
        {
            return false;
        }

        var pathEnd = goIdx + 3; // includes ".go"
        var pathStart = goIdx;
        while (pathStart > 0 && !char.IsWhiteSpace(line[pathStart - 1]) && line[pathStart - 1] is not ('(' or '"' or '\''))
        {
            pathStart--;
        }

        var numStart = goIdx + 4;
        var numEnd = numStart;
        while (numEnd < line.Length && char.IsAsciiDigit(line[numEnd]))
        {
            numEnd++;
        }

        if (numEnd == numStart
            || !int.TryParse(line[numStart..numEnd], NumberStyles.None, CultureInfo.InvariantCulture, out var lineNumber)
            || lineNumber <= 0)
        {
            return false;
        }

        var pathSpan = line[pathStart..pathEnd];
        if (pathSpan.Length == 0)
        {
            return false;
        }

        frame = new TestStackFrame(pathSpan.ToString(), lineNumber, line.ToString());
        return true;
    }

    private static bool TryParseRustStackFrame(ReadOnlySpan<char> line, out TestStackFrame frame)
    {
        // Format: "panicked at src/lib.rs:42:9:" or "at src/lib.rs:42:9"
        frame = default;
        var rsIdx = line.IndexOf(".rs:", StringComparison.OrdinalIgnoreCase);
        if (rsIdx <= 0)
        {
            return false;
        }

        var pathEnd = rsIdx + 3;
        var pathStart = rsIdx;
        while (pathStart > 0 && !char.IsWhiteSpace(line[pathStart - 1]) && line[pathStart - 1] is not ('(' or '"' or '\''))
        {
            pathStart--;
        }

        var numStart = rsIdx + 4;
        var numEnd = numStart;
        while (numEnd < line.Length && char.IsAsciiDigit(line[numEnd]))
        {
            numEnd++;
        }

        if (numEnd == numStart
            || !int.TryParse(line[numStart..numEnd], NumberStyles.None, CultureInfo.InvariantCulture, out var lineNumber)
            || lineNumber <= 0)
        {
            return false;
        }

        var pathSpan = line[pathStart..pathEnd];
        if (pathSpan.Length == 0)
        {
            return false;
        }

        frame = new TestStackFrame(pathSpan.ToString(), lineNumber, line.ToString());
        return true;
    }

    private static bool TrySplitTrailingPathLineCol(
        ReadOnlySpan<char> candidate,
        out ReadOnlySpan<char> pathSpan,
        out int lineNumber)
    {
        pathSpan = default;
        lineNumber = 0;

        var lastColon = candidate.LastIndexOf(':');
        if (lastColon <= 0)
        {
            return false;
        }

        var tail1 = candidate[(lastColon + 1)..];
        if (!TryParsePositiveInt(tail1, out var num1))
        {
            return false;
        }

        var beforeLast = candidate[..lastColon];
        var prevColon = beforeLast.LastIndexOf(':');

        // Handle :line:col (preferring line over col when both are numeric and prevColon is not a Windows drive colon C:).
        if (prevColon > 1 && TryParsePositiveInt(beforeLast[(prevColon + 1)..], out var num2))
        {
            pathSpan = beforeLast[..prevColon];
            lineNumber = num2;
            return pathSpan.Length > 0 && LooksLikeFilePath(pathSpan);
        }

        if (lastColon == 1 && char.IsAsciiLetter(candidate[0]))
        {
            return false;
        }

        pathSpan = beforeLast;
        lineNumber = num1;
        return pathSpan.Length > 0 && LooksLikeFilePath(pathSpan);
    }

    private static bool LooksLikeFilePath(ReadOnlySpan<char> span) =>
        span.Contains('/') || span.Contains('\\') || span.Contains('.');

    private static bool TryParsePositiveInt(ReadOnlySpan<char> span, out int value)
    {
        if (span.Length == 0)
        {
            value = 0;
            return false;
        }

        for (var i = 0; i < span.Length; i++)
        {
            if (!char.IsAsciiDigit(span[i]))
            {
                value = 0;
                return false;
            }
        }

        return int.TryParse(span, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value > 0;
    }

    // -------------------------------------------------------------------------
    // Multi-Language Output Parsers (Node, Python, Go, Rust)
    // -------------------------------------------------------------------------

    /// <summary>Parses Vitest/Jest/Node test runner output lines into <see cref="WorkspaceTestOutcome"/> items.</summary>
    public static IReadOnlyList<WorkspaceTestOutcome> ParseNodeOutput(string stdout, string? stderr = null)
    {
        var combined = CombineOutput(stdout, stderr);
        if (string.IsNullOrWhiteSpace(combined))
        {
            return [];
        }

        List<WorkspaceTestOutcome> outcomes = [];
        var allFrames = ParseStackFrames(combined);
        var span = combined.AsSpan();
        var pos = 0;

        while (pos < span.Length)
        {
            var line = ReadNextLine(span, ref pos).Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (TryParsePrefixedNodeResult(line, out var state, out var name, out var durationMs))
            {
                outcomes.Add(new WorkspaceTestOutcome(
                    TestName: name,
                    FullyQualifiedName: name,
                    State: state,
                    DurationMs: durationMs,
                    ErrorMessage: state == WorkspaceTestRunState.Failed ? $"Test '{name}' failed." : null,
                    StackTrace: null,
                    StackFrames: state == WorkspaceTestRunState.Failed && allFrames.Count > 0 ? allFrames : null));
            }
        }

        return outcomes;
    }

    private static bool TryParsePrefixedNodeResult(
        ReadOnlySpan<char> line,
        out WorkspaceTestRunState state,
        out string name,
        out double? durationMs)
    {
        state = WorkspaceTestRunState.Idle;
        name = string.Empty;
        durationMs = null;

        ReadOnlySpan<char> rest;
        if (line.StartsWith("✓ ", StringComparison.Ordinal) || line.StartsWith("√ ", StringComparison.Ordinal))
        {
            state = WorkspaceTestRunState.Passed;
            rest = line[2..].Trim();
        }
        else if (line.StartsWith("PASS ", StringComparison.Ordinal))
        {
            state = WorkspaceTestRunState.Passed;
            rest = line[5..].Trim();
        }
        else if (line.StartsWith("× ", StringComparison.Ordinal)
            || line.StartsWith("✕ ", StringComparison.Ordinal)
            || line.StartsWith("✖ ", StringComparison.Ordinal))
        {
            state = WorkspaceTestRunState.Failed;
            rest = line[2..].Trim();
        }
        else if (line.StartsWith("FAIL ", StringComparison.Ordinal))
        {
            state = WorkspaceTestRunState.Failed;
            rest = line[5..].Trim();
        }
        else if (line.StartsWith("○ ", StringComparison.Ordinal) || line.StartsWith("↓ ", StringComparison.Ordinal))
        {
            state = WorkspaceTestRunState.Skipped;
            rest = line[2..].Trim();
        }
        else if (line.StartsWith("SKIP ", StringComparison.Ordinal))
        {
            state = WorkspaceTestRunState.Skipped;
            rest = line[5..].Trim();
        }
        else
        {
            return false;
        }

        if (rest.StartsWith("skipped ", StringComparison.OrdinalIgnoreCase) && state == WorkspaceTestRunState.Skipped)
        {
            rest = rest[8..].Trim();
        }

        // Extract optional trailing duration e.g. "(12 ms)" or "12ms" or "(0.5 s)".
        if (TryStripTrailingDuration(rest, out var stripped, out var ms))
        {
            rest = stripped;
            durationMs = ms;
        }

        // Strip Vitest file prefix "file.test.ts > suite > test" to keep clean matching text.
        if (rest.Length == 0)
        {
            return false;
        }

        name = rest.ToString();
        return true;
    }

    /// <summary>Parses pytest output lines into <see cref="WorkspaceTestOutcome"/> items.</summary>
    public static IReadOnlyList<WorkspaceTestOutcome> ParsePytestOutput(string stdout, string? stderr = null)
    {
        var combined = CombineOutput(stdout, stderr);
        if (string.IsNullOrWhiteSpace(combined))
        {
            return [];
        }

        Dictionary<string, WorkspaceTestOutcome> byKey = [with(StringComparer.OrdinalIgnoreCase)];
        var allFrames = ParseStackFrames(combined);
        var span = combined.AsSpan();
        var pos = 0;

        while (pos < span.Length)
        {
            var line = ReadNextLine(span, ref pos).Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (TryParsePytestLine(line, out var nodeId, out var state, out var message))
            {
                var shortName = ExtractAfterLastDoubleColon(nodeId);
                var frames = state is WorkspaceTestRunState.Failed or WorkspaceTestRunState.Errored && allFrames.Count > 0
                    ? allFrames
                    : null;
                byKey[nodeId] = new WorkspaceTestOutcome(
                    TestName: shortName,
                    FullyQualifiedName: nodeId,
                    State: state,
                    DurationMs: null,
                    ErrorMessage: message,
                    StackTrace: null,
                    StackFrames: frames);
            }
        }

        return [.. byKey.Values];
    }

    private static bool TryParsePytestLine(
        ReadOnlySpan<char> line,
        out string nodeId,
        out WorkspaceTestRunState state,
        out string? errorMessage)
    {
        nodeId = string.Empty;
        state = WorkspaceTestRunState.Idle;
        errorMessage = null;

        // Format A (short test summary): "FAILED test_math.py::test_sub - AssertionError: ..."
        if (TryMatchPytestPrefix(line, "PASSED ", WorkspaceTestRunState.Passed, out nodeId, out state, out errorMessage)
            || TryMatchPytestPrefix(line, "FAILED ", WorkspaceTestRunState.Failed, out nodeId, out state, out errorMessage)
            || TryMatchPytestPrefix(line, "SKIPPED ", WorkspaceTestRunState.Skipped, out nodeId, out state, out errorMessage)
            || TryMatchPytestPrefix(line, "ERROR ", WorkspaceTestRunState.Errored, out nodeId, out state, out errorMessage))
        {
            return true;
        }

        // Format B (verbose): "test_math.py::TestCalc::test_add PASSED [ 50%]"
        var sepIdx = line.IndexOf("::", StringComparison.Ordinal);
        if (sepIdx <= 0)
        {
            return false;
        }

        var spaceIdx = line.IndexOf(' ');
        if (spaceIdx <= sepIdx)
        {
            return false;
        }

        var candidateId = line[..spaceIdx].Trim();
        var afterId = line[(spaceIdx + 1)..].Trim();

        if (afterId.StartsWith("PASSED", StringComparison.Ordinal))
        {
            state = WorkspaceTestRunState.Passed;
        }
        else if (afterId.StartsWith("FAILED", StringComparison.Ordinal))
        {
            state = WorkspaceTestRunState.Failed;
        }
        else if (afterId.StartsWith("SKIPPED", StringComparison.Ordinal))
        {
            state = WorkspaceTestRunState.Skipped;
        }
        else if (afterId.StartsWith("ERROR", StringComparison.Ordinal))
        {
            state = WorkspaceTestRunState.Errored;
        }
        else
        {
            return false;
        }

        nodeId = candidateId.ToString();
        return true;
    }

    private static bool TryMatchPytestPrefix(
        ReadOnlySpan<char> line,
        string prefix,
        WorkspaceTestRunState targetState,
        out string nodeId,
        out WorkspaceTestRunState state,
        out string? errorMessage)
    {
        nodeId = string.Empty;
        state = WorkspaceTestRunState.Idle;
        errorMessage = null;

        if (!line.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var rest = line[prefix.Length..].Trim();
        if (!rest.Contains("::", StringComparison.Ordinal))
        {
            return false;
        }

        var dashIdx = rest.IndexOf(" - ", StringComparison.Ordinal);
        if (dashIdx > 0)
        {
            nodeId = rest[..dashIdx].Trim().ToString();
            errorMessage = rest[(dashIdx + 3)..].Trim().ToString();
        }
        else
        {
            var spaceIdx = rest.IndexOf(' ');
            nodeId = (spaceIdx > 0 ? rest[..spaceIdx] : rest).Trim().ToString();
        }

        state = targetState;
        return nodeId.Length > 0;
    }

    /// <summary>Parses <c>go test -v</c> output into <see cref="WorkspaceTestOutcome"/> items.</summary>
    public static IReadOnlyList<WorkspaceTestOutcome> ParseGoTestOutput(string stdout, string? stderr = null)
    {
        var combined = CombineOutput(stdout, stderr);
        if (string.IsNullOrWhiteSpace(combined))
        {
            return [];
        }

        List<WorkspaceTestOutcome> outcomes = [];
        var currentRunTest = string.Empty;
        var currentLog = new StringBuilder();
        var span = combined.AsSpan();
        var pos = 0;

        while (pos < span.Length)
        {
            var rawLine = ReadNextLine(span, ref pos);
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (trimmed.StartsWith("=== RUN", StringComparison.Ordinal))
            {
                currentRunTest = trimmed["=== RUN".Length..].Trim().ToString();
                currentLog.Clear();
                continue;
            }

            if (TryParseGoResultLine(trimmed, out var state, out var testName, out var durationMs))
            {
                string? errorMsg = null;
                IReadOnlyList<TestStackFrame>? frames = null;

                if (state == WorkspaceTestRunState.Failed && currentLog.Length > 0)
                {
                    var logText = currentLog.ToString().Trim();
                    errorMsg = logText;
                    var parsedFrames = ParseStackFrames(logText);
                    if (parsedFrames.Count > 0)
                    {
                        frames = parsedFrames;
                    }
                }

                outcomes.Add(new WorkspaceTestOutcome(
                    TestName: testName,
                    FullyQualifiedName: testName,
                    State: state,
                    DurationMs: durationMs,
                    ErrorMessage: errorMsg,
                    StackTrace: state == WorkspaceTestRunState.Failed && currentLog.Length > 0 ? currentLog.ToString().Trim() : null,
                    StackFrames: frames));

                if (string.Equals(currentRunTest, testName, StringComparison.Ordinal))
                {
                    currentRunTest = string.Empty;
                    currentLog.Clear();
                }

                continue;
            }

            if (!string.IsNullOrEmpty(currentRunTest))
            {
                if (currentLog.Length > 0)
                {
                    currentLog.Append('\n');
                }

                currentLog.Append(trimmed);
            }
        }

        return outcomes;
    }

    private static bool TryParseGoResultLine(
        ReadOnlySpan<char> line,
        out WorkspaceTestRunState state,
        out string testName,
        out double? durationMs)
    {
        state = WorkspaceTestRunState.Idle;
        testName = string.Empty;
        durationMs = null;

        ReadOnlySpan<char> rest;
        if (line.StartsWith("--- PASS:", StringComparison.Ordinal))
        {
            state = WorkspaceTestRunState.Passed;
            rest = line["--- PASS:".Length..].Trim();
        }
        else if (line.StartsWith("--- FAIL:", StringComparison.Ordinal))
        {
            state = WorkspaceTestRunState.Failed;
            rest = line["--- FAIL:".Length..].Trim();
        }
        else if (line.StartsWith("--- SKIP:", StringComparison.Ordinal))
        {
            state = WorkspaceTestRunState.Skipped;
            rest = line["--- SKIP:".Length..].Trim();
        }
        else
        {
            return false;
        }

        if (TryStripTrailingDuration(rest, out var stripped, out var ms))
        {
            rest = stripped;
            durationMs = ms;
        }

        if (rest.Length == 0)
        {
            return false;
        }

        testName = rest.ToString();
        return true;
    }

    /// <summary>Parses <c>cargo test</c> output into <see cref="WorkspaceTestOutcome"/> items.</summary>
    public static IReadOnlyList<WorkspaceTestOutcome> ParseCargoTestOutput(string stdout, string? stderr = null)
    {
        var combined = CombineOutput(stdout, stderr);
        if (string.IsNullOrWhiteSpace(combined))
        {
            return [];
        }

        List<(string Name, WorkspaceTestRunState State)> parsed = [];
        Dictionary<string, string> failureDetailsByTest = [with(StringComparer.Ordinal)];

        var span = combined.AsSpan();
        var pos = 0;
        string? activeFailureName = null;
        var activeFailureLog = new StringBuilder();

        while (pos < span.Length)
        {
            var line = ReadNextLine(span, ref pos);
            var trimmed = line.Trim();

            if (trimmed.StartsWith("---- ", StringComparison.Ordinal) && trimmed.EndsWith(" stdout ----", StringComparison.Ordinal))
            {
                FlushCargoFailure(activeFailureName, activeFailureLog, failureDetailsByTest);
                activeFailureName = trimmed[5..^" stdout ----".Length].Trim().ToString();
                activeFailureLog.Clear();
                continue;
            }

            if (activeFailureName is not null)
            {
                if (trimmed.StartsWith("failures:", StringComparison.Ordinal) || trimmed.StartsWith("test result:", StringComparison.Ordinal))
                {
                    FlushCargoFailure(activeFailureName, activeFailureLog, failureDetailsByTest);
                    activeFailureName = null;
                    activeFailureLog.Clear();
                }
                else
                {
                    if (activeFailureLog.Length > 0)
                    {
                        activeFailureLog.Append('\n');
                    }

                    activeFailureLog.Append(line);
                }

                continue;
            }

            if (trimmed.StartsWith("test ", StringComparison.Ordinal))
            {
                var rest = trimmed[5..];
                var dotsIdx = rest.IndexOf(" ... ", StringComparison.Ordinal);
                if (dotsIdx > 0)
                {
                    var name = rest[..dotsIdx].Trim().ToString();
                    var statusSpan = rest[(dotsIdx + 5)..].Trim();

                    if (statusSpan.StartsWith("ok", StringComparison.Ordinal))
                    {
                        parsed.Add((name, WorkspaceTestRunState.Passed));
                    }
                    else if (statusSpan.StartsWith("FAILED", StringComparison.Ordinal))
                    {
                        parsed.Add((name, WorkspaceTestRunState.Failed));
                    }
                    else if (statusSpan.StartsWith("ignored", StringComparison.Ordinal))
                    {
                        parsed.Add((name, WorkspaceTestRunState.Skipped));
                    }
                }
            }
        }

        FlushCargoFailure(activeFailureName, activeFailureLog, failureDetailsByTest);

        List<WorkspaceTestOutcome> outcomes = [with(capacity: parsed.Count)];
        foreach (var (name, state) in parsed)
        {
            failureDetailsByTest.TryGetValue(name, out var detail);
            var frames = !string.IsNullOrWhiteSpace(detail) ? ParseStackFrames(detail) : [];
            outcomes.Add(new WorkspaceTestOutcome(
                TestName: ExtractAfterLastDoubleColon(name),
                FullyQualifiedName: name,
                State: state,
                DurationMs: null,
                ErrorMessage: string.IsNullOrWhiteSpace(detail) ? null : detail.Trim(),
                StackTrace: string.IsNullOrWhiteSpace(detail) ? null : detail.Trim(),
                StackFrames: frames.Count > 0 ? frames : null));
        }

        return outcomes;
    }

    private static void FlushCargoFailure(string? name, StringBuilder log, Dictionary<string, string> map)
    {
        if (!string.IsNullOrEmpty(name) && log.Length > 0)
        {
            map[name] = log.ToString().Trim();
        }
    }

    // -------------------------------------------------------------------------
    // Per-Framework Execution Batches
    // -------------------------------------------------------------------------

    private readonly record struct ExecutionBatch(
        WorkspaceTestFramework Framework,
        string ProjectOrSuitePath,
        List<WorkspaceTestNode> Leaves);

    private readonly record struct LeafExecutionState(
        WorkspaceTestRunState State,
        double? DurationMs,
        string? ErrorMessage,
        IReadOnlyList<TestStackFrame>? StackFrames);

    private async Task<bool> RunDotNetBatchAsync(
        string workspaceRoot,
        ExecutionBatch batch,
        bool isFullGroupRun,
        IReadOnlyList<string> explicitlyTargetedContainerFqns,
        Dictionary<string, LeafExecutionState> stateById,
        Action<string>? onOutputLine,
        CancellationToken ct)
    {
        var tempTrxDir = Path.Combine(Path.GetTempPath(), $"awacode-trx-{Guid.NewGuid():N}");
        var tempTrxPath = Path.Combine(tempTrxDir, "results.trx");

        try
        {
            Directory.CreateDirectory(tempTrxDir);

            var targetProject = batch.ProjectOrSuitePath;
            var workingDir = targetProject.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                ? (Path.GetDirectoryName(targetProject) ?? workspaceRoot)
                : (Directory.Exists(targetProject) ? targetProject : workspaceRoot);

            List<string> args =
            [
                "test",
                targetProject,
                "--no-restore",
                "--results-directory",
                tempTrxDir,
                "--logger",
                $"trx;LogFileName={tempTrxPath}",
            ];

            if (!isFullGroupRun)
            {
                var filterExpr = BuildDotNetFilter(batch.Leaves, explicitlyTargetedContainerFqns);
                if (!string.IsNullOrEmpty(filterExpr))
                {
                    args.Add("--filter");
                    args.Add(filterExpr);
                }
            }

            var request = new TestProcessRequest("dotnet", args, workingDir);
            var result = await _processRunner.RunAsync(request, onOutputLine, ct).ConfigureAwait(false);
            if (result.Cancelled)
            {
                MarkBatchCancelled(batch.Leaves, stateById);
                return true;
            }

            var trxFileToRead = File.Exists(tempTrxPath)
                ? tempTrxPath
                : FindFirstTrxFile(tempTrxDir);

            IReadOnlyList<WorkspaceTestOutcome> outcomes = [];
            if (!string.IsNullOrEmpty(trxFileToRead) && File.Exists(trxFileToRead))
            {
                var xml = await File.ReadAllTextAsync(trxFileToRead, ct).ConfigureAwait(false);
                outcomes = ParseTrxXml(xml);
            }

            ApplyDotNetOutcomes(batch.Leaves, outcomes, result, stateById);
            return false;
        }
        finally
        {
            TryDeleteFile(tempTrxPath);
            TryDeleteDirectory(tempTrxDir);
        }
    }

    private static string? BuildDotNetFilter(
        List<WorkspaceTestNode> leaves,
        IReadOnlyList<string> containerFqns)
    {
        // Prefer concise class-level filter when a single class container was explicitly targeted.
        if (containerFqns.Count == 1 && !string.IsNullOrWhiteSpace(containerFqns[0]))
        {
            var prefix = containerFqns[0];
            var allUnderContainer = true;
            foreach (var leaf in leaves)
            {
                if (leaf.FullyQualifiedName is null || !leaf.FullyQualifiedName.StartsWith(prefix, StringComparison.Ordinal))
                {
                    allUnderContainer = false;
                    break;
                }
            }

            if (allUnderContainer)
            {
                return $"FullyQualifiedName~{prefix}";
            }
        }

        List<string> clauses = [with(capacity: leaves.Count)];
        HashSet<string> seen = [with(StringComparer.Ordinal)];
        foreach (var leaf in leaves)
        {
            var fqn = leaf.FullyQualifiedName ?? leaf.Label;
            if (!string.IsNullOrWhiteSpace(fqn) && seen.Add(fqn))
            {
                clauses.Add($"FullyQualifiedName~{fqn}");
            }
        }

        return clauses.Count == 0 ? null : string.Join('|', clauses);
    }

    private static void ApplyDotNetOutcomes(
        List<WorkspaceTestNode> leaves,
        IReadOnlyList<WorkspaceTestOutcome> outcomes,
        TestProcessResult result,
        Dictionary<string, LeafExecutionState> stateById)
    {
        if (outcomes.Count == 0)
        {
            ApplyFallbackProcessResult(leaves, result, stateById);
            return;
        }

        foreach (var leaf in leaves)
        {
            List<WorkspaceTestOutcome> matched = [];
            foreach (var outcome in outcomes)
            {
                if (MatchesDotNetLeaf(leaf, outcome))
                {
                    matched.Add(outcome);
                }
            }

            if (matched.Count == 0)
            {
                stateById[leaf.Id] = result.ExitCode == 0
                    ? new LeafExecutionState(WorkspaceTestRunState.Skipped, null, null, null)
                    : new LeafExecutionState(WorkspaceTestRunState.Errored, null, ExtractFallbackError(result), ParseStackFramesOrNull(result));
                continue;
            }

            stateById[leaf.Id] = AggregateLeafOutcomes(matched);
        }
    }

    private static bool MatchesDotNetLeaf(WorkspaceTestNode leaf, WorkspaceTestOutcome outcome)
    {
        var leafFqn = leaf.FullyQualifiedName;
        var outFqn = outcome.FullyQualifiedName;

        if (!string.IsNullOrEmpty(leafFqn) && !string.IsNullOrEmpty(outFqn))
        {
            if (string.Equals(leafFqn, outFqn, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // Support xUnit Theory display names like Ns.Type.Method(a: 1, b: 2).
            if (outFqn.StartsWith(leafFqn, StringComparison.OrdinalIgnoreCase)
                && outFqn.Length > leafFqn.Length
                && outFqn[leafFqn.Length] == '(')
            {
                return true;
            }

            if (string.Equals(StripTheoryParameters(outFqn), leafFqn, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        var strippedTestName = StripTheoryParameters(outcome.TestName);
        if (!string.IsNullOrEmpty(leafFqn)
            && string.Equals(strippedTestName, leafFqn, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return string.Equals(strippedTestName, leaf.Label, StringComparison.OrdinalIgnoreCase)
            || strippedTestName.EndsWith($".{leaf.Label}", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<bool> RunNodeBatchAsync(
        string workspaceRoot,
        ExecutionBatch batch,
        bool isFullGroupRun,
        Dictionary<string, LeafExecutionState> stateById,
        Action<string>? onOutputLine,
        CancellationToken ct)
    {
        var workingDir = Directory.Exists(batch.ProjectOrSuitePath) ? batch.ProjectOrSuitePath : workspaceRoot;
        var (fileName, args) = BuildNodeCommand(workingDir, batch.Leaves, isFullGroupRun);

        var request = new TestProcessRequest(fileName, args, workingDir);
        var result = await _processRunner.RunAsync(request, onOutputLine, ct).ConfigureAwait(false);
        if (result.Cancelled)
        {
            MarkBatchCancelled(batch.Leaves, stateById);
            return true;
        }

        var outcomes = ParseNodeOutput(result.StandardOutput, result.StandardError);
        ApplyGenericOutcomes(batch.Leaves, outcomes, result, stateById, MatchesNodeLeaf);
        return false;
    }

    private static (string FileName, List<string> Args) BuildNodeCommand(
        string workingDir,
        List<WorkspaceTestNode> leaves,
        bool isFullGroupRun)
    {
        var runnerKind = DetectNodeRunner(workingDir);
        if (runnerKind == "vitest")
        {
            List<string> args = ["vitest", "run"];
            if (!isFullGroupRun)
            {
                AppendSingleFileOrPatternFilter(workingDir, leaves, args, useDashT: true);
            }

            return ("npx", args);
        }

        if (runnerKind == "jest")
        {
            List<string> args = ["jest"];
            if (!isFullGroupRun)
            {
                AppendSingleFileOrPatternFilter(workingDir, leaves, args, useDashT: true);
            }

            return ("npx", args);
        }

        return ("npm", ["test"]);
    }

    private static void AppendSingleFileOrPatternFilter(
        string workingDir,
        List<WorkspaceTestNode> leaves,
        List<string> args,
        bool useDashT)
    {
        HashSet<string> files = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (var leaf in leaves)
        {
            if (!string.IsNullOrEmpty(leaf.FilePath))
            {
                files.Add(Path.GetRelativePath(workingDir, leaf.FilePath).Replace('\\', '/'));
            }
        }

        if (files.Count == 1)
        {
            args.Add(files.First());
        }

        if (useDashT && leaves.Count == 1)
        {
            args.Add("-t");
            args.Add(leaves[0].Label);
        }
    }

    private static string DetectNodeRunner(string workingDir)
    {
        try
        {
            var pkgPath = Path.Combine(workingDir, "package.json");
            if (!File.Exists(pkgPath))
            {
                return "npm";
            }

            var text = File.ReadAllText(pkgPath);
            if (text.Contains("\"vitest\"", StringComparison.OrdinalIgnoreCase))
            {
                return "vitest";
            }

            if (text.Contains("\"jest\"", StringComparison.OrdinalIgnoreCase))
            {
                return "jest";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return "npm";
    }

    private static bool MatchesNodeLeaf(WorkspaceTestNode leaf, WorkspaceTestOutcome outcome)
    {
        var outName = outcome.FullyQualifiedName ?? outcome.TestName;
        if (!string.IsNullOrEmpty(leaf.FullyQualifiedName)
            && string.Equals(outName, leaf.FullyQualifiedName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(outName, leaf.Label, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return outName.EndsWith($"> {leaf.Label}", StringComparison.OrdinalIgnoreCase)
            || outName.EndsWith($" {leaf.Label}", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<bool> RunPythonBatchAsync(
        string workspaceRoot,
        ExecutionBatch batch,
        bool isFullGroupRun,
        Dictionary<string, LeafExecutionState> stateById,
        Action<string>? onOutputLine,
        CancellationToken ct)
    {
        var workingDir = Directory.Exists(batch.ProjectOrSuitePath) ? batch.ProjectOrSuitePath : workspaceRoot;
        List<string> args = ["-q"];

        if (!isFullGroupRun)
        {
            foreach (var leaf in batch.Leaves)
            {
                if (!string.IsNullOrWhiteSpace(leaf.FullyQualifiedName))
                {
                    args.Add(leaf.FullyQualifiedName);
                }
            }
        }

        var request = new TestProcessRequest("pytest", args, workingDir);
        var result = await _processRunner.RunAsync(request, onOutputLine, ct).ConfigureAwait(false);
        if (result.Cancelled)
        {
            MarkBatchCancelled(batch.Leaves, stateById);
            return true;
        }

        var outcomes = ParsePytestOutput(result.StandardOutput, result.StandardError);
        ApplyGenericOutcomes(batch.Leaves, outcomes, result, stateById, MatchesPythonLeaf);
        return false;
    }

    private static bool MatchesPythonLeaf(WorkspaceTestNode leaf, WorkspaceTestOutcome outcome)
    {
        if (!string.IsNullOrEmpty(leaf.FullyQualifiedName)
            && !string.IsNullOrEmpty(outcome.FullyQualifiedName))
        {
            var normalizedLeaf = leaf.FullyQualifiedName.Replace('\\', '/');
            var normalizedOut = outcome.FullyQualifiedName.Replace('\\', '/');
            if (string.Equals(normalizedLeaf, normalizedOut, StringComparison.OrdinalIgnoreCase)
                || normalizedOut.EndsWith(normalizedLeaf, StringComparison.OrdinalIgnoreCase)
                || normalizedLeaf.EndsWith(normalizedOut, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return string.Equals(outcome.TestName, leaf.Label, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<bool> RunGoBatchAsync(
        string workspaceRoot,
        ExecutionBatch batch,
        bool isFullGroupRun,
        Dictionary<string, LeafExecutionState> stateById,
        Action<string>? onOutputLine,
        CancellationToken ct)
    {
        var workingDir = Directory.Exists(batch.ProjectOrSuitePath) ? batch.ProjectOrSuitePath : workspaceRoot;
        List<string> args = ["test", "-v"];

        if (!isFullGroupRun)
        {
            var pattern = $"^({string.Join('|', batch.Leaves.Select(static l => l.Label).Distinct(StringComparer.Ordinal))})$";
            args.Add("-run");
            args.Add(pattern);
        }

        args.Add("./...");

        var request = new TestProcessRequest("go", args, workingDir);
        var result = await _processRunner.RunAsync(request, onOutputLine, ct).ConfigureAwait(false);
        if (result.Cancelled)
        {
            MarkBatchCancelled(batch.Leaves, stateById);
            return true;
        }

        var outcomes = ParseGoTestOutput(result.StandardOutput, result.StandardError);
        ApplyGenericOutcomes(batch.Leaves, outcomes, result, stateById, MatchesGoLeaf);
        return false;
    }

    private static bool MatchesGoLeaf(WorkspaceTestNode leaf, WorkspaceTestOutcome outcome) =>
        string.Equals(outcome.TestName, leaf.Label, StringComparison.Ordinal)
        || string.Equals(outcome.FullyQualifiedName, leaf.FullyQualifiedName, StringComparison.Ordinal);

    private async Task<bool> RunRustBatchAsync(
        string workspaceRoot,
        ExecutionBatch batch,
        bool isFullGroupRun,
        Dictionary<string, LeafExecutionState> stateById,
        Action<string>? onOutputLine,
        CancellationToken ct)
    {
        var workingDir = Directory.Exists(batch.ProjectOrSuitePath) ? batch.ProjectOrSuitePath : workspaceRoot;
        List<string> args = ["test"];

        if (!isFullGroupRun && batch.Leaves.Count == 1)
        {
            var filter = batch.Leaves[0].FullyQualifiedName ?? batch.Leaves[0].Label;
            if (!string.IsNullOrWhiteSpace(filter))
            {
                args.Add(filter);
            }
        }

        var request = new TestProcessRequest("cargo", args, workingDir);
        var result = await _processRunner.RunAsync(request, onOutputLine, ct).ConfigureAwait(false);
        if (result.Cancelled)
        {
            MarkBatchCancelled(batch.Leaves, stateById);
            return true;
        }

        var outcomes = ParseCargoTestOutput(result.StandardOutput, result.StandardError);
        ApplyGenericOutcomes(batch.Leaves, outcomes, result, stateById, MatchesRustLeaf);
        return false;
    }

    private static bool MatchesRustLeaf(WorkspaceTestNode leaf, WorkspaceTestOutcome outcome)
    {
        if (!string.IsNullOrEmpty(leaf.FullyQualifiedName)
            && !string.IsNullOrEmpty(outcome.FullyQualifiedName)
            && (string.Equals(outcome.FullyQualifiedName, leaf.FullyQualifiedName, StringComparison.Ordinal)
                || outcome.FullyQualifiedName.EndsWith($"::{leaf.FullyQualifiedName}", StringComparison.Ordinal)))
        {
            return true;
        }

        return string.Equals(outcome.TestName, leaf.Label, StringComparison.Ordinal);
    }

    private static bool ApplyUnsupportedFramework(
        ExecutionBatch batch,
        Dictionary<string, LeafExecutionState> stateById)
    {
        foreach (var leaf in batch.Leaves)
        {
            stateById[leaf.Id] = new LeafExecutionState(
                WorkspaceTestRunState.Skipped,
                null,
                $"Framework '{batch.Framework}' requires an extension test runner.",
                null);
        }

        return false;
    }

    private static void ApplyGenericOutcomes(
        List<WorkspaceTestNode> leaves,
        IReadOnlyList<WorkspaceTestOutcome> outcomes,
        TestProcessResult result,
        Dictionary<string, LeafExecutionState> stateById,
        Func<WorkspaceTestNode, WorkspaceTestOutcome, bool> matcher)
    {
        if (outcomes.Count == 0)
        {
            ApplyFallbackProcessResult(leaves, result, stateById);
            return;
        }

        foreach (var leaf in leaves)
        {
            List<WorkspaceTestOutcome> matched = [];
            foreach (var outcome in outcomes)
            {
                if (matcher(leaf, outcome))
                {
                    matched.Add(outcome);
                }
            }

            if (matched.Count > 0)
            {
                stateById[leaf.Id] = AggregateLeafOutcomes(matched);
            }
            else if (result.ExitCode == 0)
            {
                stateById[leaf.Id] = new LeafExecutionState(WorkspaceTestRunState.Passed, null, null, null);
            }
            else
            {
                stateById[leaf.Id] = new LeafExecutionState(
                    WorkspaceTestRunState.Failed,
                    null,
                    ExtractFallbackError(result),
                    ParseStackFramesOrNull(result));
            }
        }
    }

    private static void ApplyFallbackProcessResult(
        List<WorkspaceTestNode> leaves,
        TestProcessResult result,
        Dictionary<string, LeafExecutionState> stateById)
    {
        var fallbackState = result.ExitCode == 0
            ? WorkspaceTestRunState.Passed
            : WorkspaceTestRunState.Errored;
        var error = fallbackState == WorkspaceTestRunState.Passed ? null : ExtractFallbackError(result);
        var frames = fallbackState == WorkspaceTestRunState.Passed ? null : ParseStackFramesOrNull(result);
        double? perLeafDuration = leaves.Count > 0 ? result.Elapsed.TotalMilliseconds / leaves.Count : null;

        foreach (var leaf in leaves)
        {
            stateById[leaf.Id] = new LeafExecutionState(fallbackState, perLeafDuration, error, frames);
        }
    }

    private static LeafExecutionState AggregateLeafOutcomes(List<WorkspaceTestOutcome> matched)
    {
        var state = WorkspaceTestRunState.Passed;
        double totalDuration = 0;
        var hasDuration = false;
        string? firstError = null;
        IReadOnlyList<TestStackFrame>? firstFrames = null;
        var sawPassed = false;
        var sawSkipped = false;

        foreach (var m in matched)
        {
            if (m.DurationMs.HasValue)
            {
                totalDuration += m.DurationMs.Value;
                hasDuration = true;
            }

            if (m.State is WorkspaceTestRunState.Failed or WorkspaceTestRunState.Errored)
            {
                state = m.State;
                firstError ??= m.ErrorMessage;
                firstFrames ??= m.StackFrames;
            }
            else if (m.State == WorkspaceTestRunState.Passed)
            {
                sawPassed = true;
            }
            else if (m.State == WorkspaceTestRunState.Skipped)
            {
                sawSkipped = true;
            }
        }

        if (state is not (WorkspaceTestRunState.Failed or WorkspaceTestRunState.Errored))
        {
            state = sawPassed ? WorkspaceTestRunState.Passed : (sawSkipped ? WorkspaceTestRunState.Skipped : WorkspaceTestRunState.Idle);
        }

        return new LeafExecutionState(
            state,
            hasDuration ? totalDuration : null,
            firstError,
            firstFrames);
    }

    private static void MarkBatchCancelled(
        List<WorkspaceTestNode> leaves,
        Dictionary<string, LeafExecutionState> stateById)
    {
        foreach (var leaf in leaves)
        {
            stateById[leaf.Id] = new LeafExecutionState(WorkspaceTestRunState.Idle, null, "Test run cancelled.", null);
        }
    }

    private static void RevertPendingToIdle(
        List<ExecutionBatch> batches,
        int startIndex,
        Dictionary<string, LeafExecutionState> stateById)
    {
        for (var i = startIndex; i < batches.Count; i++)
        {
            foreach (var leaf in batches[i].Leaves)
            {
                stateById[leaf.Id] = new LeafExecutionState(WorkspaceTestRunState.Idle, null, "Test run cancelled.", null);
            }
        }
    }

    // -------------------------------------------------------------------------
    // Tree Selection, Batching, and Immutable Snapshot Reconstruction
    // -------------------------------------------------------------------------

    private static List<WorkspaceTestNode> ResolveSelectedLeaves(
        IReadOnlyList<WorkspaceTestNode> roots,
        IReadOnlyList<string>? targetNodeIds,
        out List<string> targetedContainerFqns)
    {
        targetedContainerFqns = [];
        List<WorkspaceTestNode> selected = [];
        HashSet<string> addedIds = [with(StringComparer.Ordinal)];

        if (targetNodeIds is null || targetNodeIds.Count == 0)
        {
            CollectAllLeaves(roots, selected, addedIds);
            return selected;
        }

        HashSet<string> targets = [with(StringComparer.Ordinal), .. targetNodeIds];
        CollectTargetedLeaves(roots, targets, ancestorMatched: false, selected, addedIds, targetedContainerFqns);
        return selected;
    }

    private static void CollectAllLeaves(
        IReadOnlyList<WorkspaceTestNode> nodes,
        List<WorkspaceTestNode> output,
        HashSet<string> addedIds)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (node.IsContainer)
            {
                CollectAllLeaves(node.Children, output, addedIds);
            }
            else if (addedIds.Add(node.Id))
            {
                output.Add(node);
            }
        }
    }

    private static void CollectTargetedLeaves(
        IReadOnlyList<WorkspaceTestNode> nodes,
        HashSet<string> targets,
        bool ancestorMatched,
        List<WorkspaceTestNode> output,
        HashSet<string> addedIds,
        List<string> targetedContainerFqns)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            var matched = ancestorMatched || targets.Contains(node.Id);
            if (!ancestorMatched && matched && node.IsContainer && !string.IsNullOrWhiteSpace(node.FullyQualifiedName))
            {
                targetedContainerFqns.Add(node.FullyQualifiedName);
            }

            if (node.IsContainer)
            {
                CollectTargetedLeaves(node.Children, targets, matched, output, addedIds, targetedContainerFqns);
            }
            else if (matched && addedIds.Add(node.Id))
            {
                output.Add(node);
            }
        }
    }

    private static Dictionary<(WorkspaceTestFramework, string), int> GroupAllLeaves(IReadOnlyList<WorkspaceTestNode> roots)
    {
        List<WorkspaceTestNode> all = [];
        HashSet<string> seen = [with(StringComparer.Ordinal)];
        CollectAllLeaves(roots, all, seen);

        Dictionary<(WorkspaceTestFramework, string), int> counts = [];
        foreach (var leaf in all)
        {
            var key = (leaf.Framework, leaf.ProjectOrSuitePath ?? string.Empty);
            counts[key] = counts.TryGetValue(key, out var existing) ? existing + 1 : 1;
        }

        return counts;
    }

    private static List<ExecutionBatch> GroupSelectedLeaves(List<WorkspaceTestNode> selected)
    {
        Dictionary<(WorkspaceTestFramework, string), List<WorkspaceTestNode>> map = [];
        List<(WorkspaceTestFramework, string)> order = [];

        foreach (var leaf in selected)
        {
            var key = (leaf.Framework, leaf.ProjectOrSuitePath ?? string.Empty);
            if (!map.TryGetValue(key, out var list))
            {
                list = [];
                map[key] = list;
                order.Add(key);
            }

            list.Add(leaf);
        }

        List<ExecutionBatch> batches = [with(capacity: order.Count)];
        foreach (var key in order)
        {
            batches.Add(new ExecutionBatch(key.Item1, key.Item2, map[key]));
        }

        return batches;
    }

    private static WorkspaceTestSnapshot RebuildSnapshot(
        WorkspaceTestSnapshot baseline,
        Dictionary<string, LeafExecutionState> updates)
    {
        List<WorkspaceTestNode> roots = [with(capacity: baseline.Roots.Count)];
        for (var i = 0; i < baseline.Roots.Count; i++)
        {
            roots.Add(RebuildNode(baseline.Roots[i], updates));
        }

        var summary = WorkspaceTestRunSummary.FromRoots(roots);
        return new WorkspaceTestSnapshot(baseline.WorkspaceRoot, roots, summary, DateTimeOffset.UtcNow);
    }

    private static WorkspaceTestNode RebuildNode(
        WorkspaceTestNode node,
        Dictionary<string, LeafExecutionState> updates)
    {
        if (!node.IsContainer)
        {
            if (updates.TryGetValue(node.Id, out var update))
            {
                return node with
                {
                    State = update.State,
                    DurationMs = update.DurationMs,
                    ErrorMessage = update.ErrorMessage,
                    StackFrames = update.StackFrames,
                };
            }

            return node;
        }

        List<WorkspaceTestNode> children = [with(capacity: node.Children.Count)];
        var anyRunning = false;
        var anyFailed = false;
        var anyPassed = false;
        var anySkipped = false;
        var allSkipped = node.Children.Count > 0;
        double durationSum = 0;
        var hasDuration = false;

        for (var i = 0; i < node.Children.Count; i++)
        {
            var updatedChild = RebuildNode(node.Children[i], updates);
            children.Add(updatedChild);

            if (updatedChild.DurationMs.HasValue)
            {
                durationSum += updatedChild.DurationMs.Value;
                hasDuration = true;
            }

            switch (updatedChild.State)
            {
                case WorkspaceTestRunState.Running:
                case WorkspaceTestRunState.Queued:
                    anyRunning = true;
                    allSkipped = false;
                    break;
                case WorkspaceTestRunState.Failed:
                case WorkspaceTestRunState.Errored:
                    anyFailed = true;
                    allSkipped = false;
                    break;
                case WorkspaceTestRunState.Passed:
                    anyPassed = true;
                    allSkipped = false;
                    break;
                case WorkspaceTestRunState.Skipped:
                    anySkipped = true;
                    break;
                default:
                    allSkipped = false;
                    break;
            }
        }

        var containerState = anyRunning
            ? WorkspaceTestRunState.Running
            : anyFailed
                ? WorkspaceTestRunState.Failed
                : anyPassed
                    ? WorkspaceTestRunState.Passed
                    : (allSkipped && anySkipped ? WorkspaceTestRunState.Skipped : WorkspaceTestRunState.Idle);

        return node with
        {
            Children = children,
            State = containerState,
            DurationMs = hasDuration ? durationSum : null,
        };
    }

    // -------------------------------------------------------------------------
    // Helper Utilities
    // -------------------------------------------------------------------------

    private static WorkspaceTestRunState ParseTrxOutcomeState(string? outcome)
    {
        if (string.IsNullOrWhiteSpace(outcome))
        {
            return WorkspaceTestRunState.Idle;
        }

        if (outcome.Equals("Passed", StringComparison.OrdinalIgnoreCase))
        {
            return WorkspaceTestRunState.Passed;
        }

        if (outcome.Equals("Failed", StringComparison.OrdinalIgnoreCase)
            || outcome.Equals("Timeout", StringComparison.OrdinalIgnoreCase)
            || outcome.Equals("Aborted", StringComparison.OrdinalIgnoreCase)
            || outcome.Equals("Error", StringComparison.OrdinalIgnoreCase))
        {
            return WorkspaceTestRunState.Failed;
        }

        if (outcome.Equals("NotExecuted", StringComparison.OrdinalIgnoreCase)
            || outcome.Equals("Skipped", StringComparison.OrdinalIgnoreCase)
            || outcome.Equals("Inconclusive", StringComparison.OrdinalIgnoreCase)
            || outcome.Equals("Pending", StringComparison.OrdinalIgnoreCase))
        {
            return WorkspaceTestRunState.Skipped;
        }

        return WorkspaceTestRunState.Idle;
    }

    private static double? ParseTrxDurationMs(string? duration)
    {
        if (string.IsNullOrWhiteSpace(duration))
        {
            return null;
        }

        return TimeSpan.TryParse(duration, CultureInfo.InvariantCulture, out var ts)
            ? ts.TotalMilliseconds
            : null;
    }

    private static string? BuildTrxFqn(string? className, string? methodName, string? fallbackUnitName)
    {
        if (!string.IsNullOrWhiteSpace(className) && !string.IsNullOrWhiteSpace(methodName))
        {
            var commaIdx = className.IndexOf(',');
            var cleanClass = (commaIdx >= 0 ? className[..commaIdx] : className).Trim();
            return $"{cleanClass}.{methodName.Trim()}";
        }

        return string.IsNullOrWhiteSpace(fallbackUnitName) ? null : StripTheoryParameters(fallbackUnitName);
    }

    private static string StripTheoryParameters(string name)
    {
        var parenIdx = name.IndexOf('(');
        return parenIdx > 0 ? name[..parenIdx].Trim() : name.Trim();
    }

    private static string ExtractAfterLastDoubleColon(string text)
    {
        var idx = text.LastIndexOf("::", StringComparison.Ordinal);
        return idx >= 0 ? text[(idx + 2)..] : text;
    }

    private static ReadOnlySpan<char> ReadNextLine(ReadOnlySpan<char> span, ref int pos)
    {
        var rel = span[pos..].IndexOfAny(s_lineBreakChars);
        if (rel < 0)
        {
            var line = span[pos..];
            pos = span.Length;
            return line;
        }

        var result = span.Slice(pos, rel);
        var breakIdx = pos + rel;
        pos = span[breakIdx] == '\r' && breakIdx + 1 < span.Length && span[breakIdx + 1] == '\n'
            ? breakIdx + 2
            : breakIdx + 1;
        return result;
    }

    private static bool TryStripTrailingDuration(
        ReadOnlySpan<char> span,
        out ReadOnlySpan<char> stripped,
        out double durationMs)
    {
        stripped = span;
        durationMs = 0;

        var trimmed = span.TrimEnd();
        if (trimmed.Length < 4 || trimmed[^1] != ')')
        {
            return false;
        }

        var openIdx = trimmed.LastIndexOf('(');
        if (openIdx <= 0)
        {
            return false;
        }

        var inside = trimmed[(openIdx + 1)..^1].Trim();
        if (inside.EndsWith("ms", StringComparison.OrdinalIgnoreCase))
        {
            var numSpan = inside[..^2].Trim();
            if (double.TryParse(numSpan, NumberStyles.Float, CultureInfo.InvariantCulture, out var ms))
            {
                durationMs = ms;
                stripped = trimmed[..openIdx].TrimEnd();
                return true;
            }
        }
        else if (inside.EndsWith("s", StringComparison.OrdinalIgnoreCase))
        {
            var numSpan = inside[..^1].Trim();
            if (double.TryParse(numSpan, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
            {
                durationMs = seconds * 1000.0;
                stripped = trimmed[..openIdx].TrimEnd();
                return true;
            }
        }

        return false;
    }

    private static string CombineOutput(string stdout, string? stderr)
    {
        if (string.IsNullOrEmpty(stderr))
        {
            return stdout ?? string.Empty;
        }

        if (string.IsNullOrEmpty(stdout))
        {
            return stderr;
        }

        return string.Concat(stdout, "\n", stderr);
    }

    private static string ExtractFallbackError(TestProcessResult result)
    {
        if (!string.IsNullOrWhiteSpace(result.StandardError))
        {
            return result.StandardError.Trim();
        }

        if (!string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            return result.StandardOutput.Trim();
        }

        return $"Test process exited with code {result.ExitCode}.";
    }

    private static IReadOnlyList<TestStackFrame>? ParseStackFramesOrNull(TestProcessResult result)
    {
        var frames = ParseStackFrames(CombineOutput(result.StandardOutput, result.StandardError));
        return frames.Count > 0 ? frames : null;
    }

    private static string? FindFirstTrxFile(string dir)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*.trx", SearchOption.AllDirectories))
            {
                return file;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return null;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

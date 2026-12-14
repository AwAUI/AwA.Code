using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using AwA.Code.Core.Foundation;

namespace AwA.Code.Core.Debug;

public delegate Task<JsonObject?> DapReverseRequestHandler(
    string command,
    JsonElement? arguments,
    CancellationToken cancellationToken);

public sealed record DapClientOptions
{
    public TimeSpan DefaultRequestTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public int MaxHeaderBytes { get; init; } = DapProtocolFramer.DefaultMaxHeaderBytes;
    public int MaxBodyBytes { get; init; } = DapProtocolFramer.DefaultMaxBodyBytes;
}

/// <summary>
/// Full-featured, reflection-free Microsoft Debug Adapter Protocol (DAP) client over any bidirectional stream pair.
/// Serializes outgoing frames with a single write lock, correlates requests by monotonically increasing <c>seq</c>,
/// never blocks the read loop on event callbacks or reverse requests, and fails all pending requests immediately on EOF.
/// </summary>
public sealed class DapClient : IAsyncDisposable
{
    private sealed record PendingRequest(
        string Command,
        TaskCompletionSource<JsonElement?> Completion);

    private readonly DapTransportConnection connection;
    private readonly DapClientOptions options;
    private readonly IDiagnosticSink diagnostics;
    private readonly DapFrameReader frameReader;
    private readonly SemaphoreSlim writeLock = new(1, 1);
    private readonly ConcurrentDictionary<int, PendingRequest> pendingRequests = new();
    private readonly Channel<DapEventEnvelope> eventChannel = Channel.CreateUnbounded<DapEventEnvelope>(
        new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true,
            AllowSynchronousContinuations = false,
        });
    private readonly CancellationTokenSource lifetimeCts = new();
    private readonly TaskCompletionSource<Exception?> disconnectedTcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private int nextSeq;
    private int started;
    private int disconnectedFlag;
    private int disposed;
    private Exception? disconnectFailure;
    private Task? readLoopTask;
    private Task? eventDispatchTask;

    public DapClient(
        DapTransportConnection connection,
        DapClientOptions? options = null,
        IDiagnosticSink? diagnostics = null)
    {
        this.connection = connection ?? throw new ArgumentNullException(nameof(connection));
        this.options = options ?? new DapClientOptions();
        this.diagnostics = diagnostics ?? NullDiagnosticSink.Instance;
        frameReader = new DapFrameReader(
            connection.Input,
            maxHeaderBytes: this.options.MaxHeaderBytes,
            maxBodyBytes: this.options.MaxBodyBytes);
    }

    public static DapClient FromStreams(
        Stream input,
        Stream output,
        Func<ValueTask>? disposeAsync = null,
        DapClientOptions? options = null,
        IDiagnosticSink? diagnostics = null)
    {
        var conn = new DapTransportConnection(
            input,
            output,
            processId: null,
            disposeAsync: disposeAsync ?? (() => ValueTask.CompletedTask));
        return new DapClient(conn, options, diagnostics);
    }

    public int? ProcessId => connection.ProcessId;
    public bool IsDisconnected => Volatile.Read(ref disconnectedFlag) != 0;
    public Task<Exception?> DisconnectedTask => disconnectedTcs.Task;

    /// <summary>
    /// Raised sequentially (in wire order) on a dedicated dispatcher outside the read loop.
    /// </summary>
    public event Action<DapEventEnvelope>? EventReceived;

    /// <summary>
    /// Raised once after the transport reaches EOF or encounters a fatal read error and all preceding events have been dispatched.
    /// </summary>
    public event Action<Exception?>? Disconnected;

    /// <summary>
    /// Optional typed handler for the <c>runInTerminal</c> reverse request.
    /// </summary>
    public Func<DapRunInTerminalRequest, CancellationToken, Task<DapRunInTerminalResponse>>? RunInTerminalHandler { get; set; }

    /// <summary>
    /// Optional generic handler for any DAP reverse request (e.g., <c>runInTerminal</c>, <c>startDebugging</c>).
    /// </summary>
    public DapReverseRequestHandler? ReverseRequestHandler { get; set; }

    public void Start()
    {
        if (Volatile.Read(ref disposed) != 0)
            throw new ObjectDisposedException(nameof(DapClient));

        if (Interlocked.CompareExchange(ref started, 1, 0) != 0)
            return;

        eventDispatchTask = Task.Run(() => RunEventDispatchLoopAsync());
        readLoopTask = Task.Run(() => RunReadLoopAsync(lifetimeCts.Token));
    }

    public async Task<JsonElement?> SendRequestAsync(
        string command,
        JsonObject? arguments = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        if (Volatile.Read(ref disposed) != 0)
            throw new ObjectDisposedException(nameof(DapClient));

        Start();

        if (IsDisconnected)
            throw new DapDisconnectedException($"Cannot send DAP request '{command}' because the debug adapter is disconnected.");

        int seq = Interlocked.Increment(ref nextSeq);
        var tcs = new TaskCompletionSource<JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new PendingRequest(command, tcs);
        pendingRequests[seq] = pending;

        // Re-check disconnect after registering to avoid racing with EOF cleanup.
        if (IsDisconnected)
        {
            pendingRequests.TryRemove(seq, out _);
            throw new DapDisconnectedException($"Cannot send DAP request '{command}' because the debug adapter is disconnected.");
        }

        var message = new JsonObject
        {
            ["seq"] = seq,
            ["type"] = "request",
            ["command"] = command,
        };
        if (arguments is not null)
            message["arguments"] = arguments.DeepClone();

        var payload = DapProtocolFramer.SerializeJsonObject(message);

        try
        {
            await WritePayloadSerializedAsync(payload, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            pendingRequests.TryRemove(seq, out _);
            throw;
        }
        catch (Exception ex)
        {
            pendingRequests.TryRemove(seq, out _);
            throw new DapDisconnectedException($"Failed to write DAP request '{command}' to adapter transport.", ex);
        }

        var effectiveTimeout = timeout ?? options.DefaultRequestTimeout;
        using var timeoutCts = effectiveTimeout > TimeSpan.Zero && effectiveTimeout != Timeout.InfiniteTimeSpan
            ? new CancellationTokenSource(effectiveTimeout)
            : null;
        using var linkedCts = timeoutCts is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token, lifetimeCts.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetimeCts.Token);

        using var registration = linkedCts.Token.Register(() =>
        {
            if (!pendingRequests.TryRemove(seq, out var removed))
                return;

            if (timeoutCts is not null && timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                removed.Completion.TrySetException(
                    new TimeoutException($"DAP request '{command}' timed out after {effectiveTimeout.TotalMilliseconds:F0} ms."));
            }
            else if (lifetimeCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                removed.Completion.TrySetException(
                    new DapDisconnectedException($"DAP request '{command}' aborted because the client was disposed."));
            }
            else
            {
                removed.Completion.TrySetCanceled(cancellationToken);
            }
        });

        return await tcs.Task.ConfigureAwait(false);
    }

    public async Task<DapCapabilities> InitializeAsync(
        DapInitializeArguments arguments,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var body = await SendRequestAsync("initialize", arguments.ToJsonObject(), cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return DapCapabilities.FromJson(body);
    }

    public async Task LaunchAsync(
        JsonObject arguments,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        await SendRequestAsync("launch", arguments, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task AttachAsync(
        JsonObject arguments,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        await SendRequestAsync("attach", arguments, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DapVerifiedBreakpoint>> SetBreakpointsAsync(
        string sourcePath,
        IReadOnlyList<DapSourceBreakpoint> breakpoints,
        bool sourceModified = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentNullException.ThrowIfNull(breakpoints);

        var sourceObj = new JsonObject
        {
            ["name"] = Path.GetFileName(sourcePath),
            ["path"] = sourcePath,
        };

        var bpArray = new JsonArray();
        for (int i = 0; i < breakpoints.Count; i++)
        {
            var bp = breakpoints[i];
            var bpObj = new JsonObject
            {
                ["line"] = bp.Line,
            };
            if (bp.Column is { } column)
                bpObj["column"] = column;
            if (!string.IsNullOrEmpty(bp.Condition))
                bpObj["condition"] = bp.Condition;
            if (!string.IsNullOrEmpty(bp.HitCondition))
                bpObj["hitCondition"] = bp.HitCondition;
            if (!string.IsNullOrEmpty(bp.LogMessage))
                bpObj["logMessage"] = bp.LogMessage;
            bpArray.Add((JsonNode?)bpObj);
        }

        var args = new JsonObject
        {
            ["source"] = sourceObj,
            ["breakpoints"] = bpArray,
            ["sourceModified"] = sourceModified,
        };

        var body = await SendRequestAsync("setBreakpoints", args, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (body is not { ValueKind: JsonValueKind.Object } obj ||
            !obj.TryGetProperty("breakpoints", out var bpsProp) ||
            bpsProp.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var verified = new List<DapVerifiedBreakpoint>();
        foreach (var item in bpsProp.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object)
                verified.Add(DapJsonHelpers.ParseVerifiedBreakpoint(item, sourcePath));
        }

        return verified;
    }

    public async Task<IReadOnlyList<DapVerifiedBreakpoint>> SetExceptionBreakpointsAsync(
        IReadOnlyList<string> filters,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filters);

        var filtersArray = new JsonArray();
        for (int i = 0; i < filters.Count; i++)
            filtersArray.Add((JsonNode?)JsonValue.Create(filters[i]));

        var args = new JsonObject
        {
            ["filters"] = filtersArray,
        };

        var body = await SendRequestAsync("setExceptionBreakpoints", args, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (body is not { ValueKind: JsonValueKind.Object } obj ||
            !obj.TryGetProperty("breakpoints", out var bpsProp) ||
            bpsProp.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var verified = new List<DapVerifiedBreakpoint>();
        foreach (var item in bpsProp.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object)
                verified.Add(DapJsonHelpers.ParseVerifiedBreakpoint(item));
        }

        return verified;
    }

    public async Task ConfigurationDoneAsync(CancellationToken cancellationToken = default)
    {
        await SendRequestAsync("configurationDone", new JsonObject(), cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DapThread>> ThreadsAsync(CancellationToken cancellationToken = default)
    {
        var body = await SendRequestAsync("threads", cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (body is not { ValueKind: JsonValueKind.Object } obj ||
            !obj.TryGetProperty("threads", out var threadsProp) ||
            threadsProp.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var threads = new List<DapThread>();
        foreach (var item in threadsProp.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;
            threads.Add(new DapThread(
                Id: DapJsonHelpers.GetInt32(item, "id"),
                Name: DapJsonHelpers.GetString(item, "name") ?? string.Empty));
        }

        return threads;
    }

    public async Task<DapStackTraceResult> StackTraceAsync(
        int threadId,
        int? startFrame = null,
        int? levels = null,
        CancellationToken cancellationToken = default)
    {
        var args = new JsonObject
        {
            ["threadId"] = threadId,
        };
        if (startFrame is { } sf)
            args["startFrame"] = sf;
        if (levels is { } lv)
            args["levels"] = lv;

        var body = await SendRequestAsync("stackTrace", args, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (body is not { ValueKind: JsonValueKind.Object } obj)
            return new DapStackTraceResult([], null);

        var frames = new List<DapStackFrame>();
        if (obj.TryGetProperty("stackFrames", out var framesProp) && framesProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in framesProp.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object)
                    frames.Add(DapJsonHelpers.ParseStackFrame(item));
            }
        }

        return new DapStackTraceResult(frames, DapJsonHelpers.GetNullableInt32(obj, "totalFrames"));
    }

    public async Task<IReadOnlyList<DapScope>> ScopesAsync(
        int frameId,
        CancellationToken cancellationToken = default)
    {
        var args = new JsonObject
        {
            ["frameId"] = frameId,
        };

        var body = await SendRequestAsync("scopes", args, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (body is not { ValueKind: JsonValueKind.Object } obj ||
            !obj.TryGetProperty("scopes", out var scopesProp) ||
            scopesProp.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var scopes = new List<DapScope>();
        foreach (var item in scopesProp.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object)
                scopes.Add(DapJsonHelpers.ParseScope(item));
        }

        return scopes;
    }

    public async Task<IReadOnlyList<DapVariable>> VariablesAsync(
        int variablesReference,
        string? filter = null,
        int? start = null,
        int? count = null,
        CancellationToken cancellationToken = default)
    {
        var args = new JsonObject
        {
            ["variablesReference"] = variablesReference,
        };
        if (!string.IsNullOrEmpty(filter))
            args["filter"] = filter;
        if (start is { } s)
            args["start"] = s;
        if (count is { } c)
            args["count"] = c;

        var body = await SendRequestAsync("variables", args, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (body is not { ValueKind: JsonValueKind.Object } obj ||
            !obj.TryGetProperty("variables", out var varsProp) ||
            varsProp.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var variables = new List<DapVariable>();
        foreach (var item in varsProp.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object)
                variables.Add(DapJsonHelpers.ParseVariable(item));
        }

        return variables;
    }

    public static readonly TimeSpan DefaultHoverTimeout = TimeSpan.FromSeconds(2);

    public async Task<DapEvaluateResult> EvaluateAsync(
        string expression,
        int? frameId = null,
        string? context = "repl",
        CancellationToken cancellationToken = default)
    {
        return await EvaluateCoreAsync(expression, frameId, context, timeout: null, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Evaluates an expression with DAP <c>context: "hover"</c> under a bounded timeout and safe error handling
    /// (returns <see langword="null"/> instead of throwing on adapter errors, timeouts, or disconnection).
    /// </summary>
    public Task<DapEvaluateResult?> EvaluateHoverAsync(
        string expression,
        int? frameId = null,
        CancellationToken cancellationToken = default) =>
        EvaluateHoverAsync(expression, frameId, DefaultHoverTimeout, cancellationToken);

    public async Task<DapEvaluateResult?> EvaluateHoverAsync(
        string expression,
        int? frameId,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(expression) || IsDisconnected || Volatile.Read(ref disposed) != 0)
            return null;

        var effectiveTimeout = timeout > TimeSpan.Zero ? timeout : DefaultHoverTimeout;
        try
        {
            return await EvaluateCoreAsync(
                expression.Trim(),
                frameId,
                context: "hover",
                timeout: effectiveTimeout,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DapRequestException or TimeoutException or DapDisconnectedException or OperationCanceledException or ObjectDisposedException)
        {
            return null;
        }
    }

    private async Task<DapEvaluateResult> EvaluateCoreAsync(
        string expression,
        int? frameId,
        string? context,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expression);

        var args = new JsonObject
        {
            ["expression"] = expression,
        };
        if (frameId is { } fid)
            args["frameId"] = fid;
        if (!string.IsNullOrEmpty(context))
            args["context"] = context;

        var body = await SendRequestAsync("evaluate", args, timeout: timeout, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return DapJsonHelpers.ParseEvaluateResult(body);
    }

    public async Task<DapSetVariableResult> SetVariableAsync(
        int variablesReference,
        string name,
        string value,
        CancellationToken cancellationToken = default)
    {
        if (variablesReference <= 0)
            throw new ArgumentOutOfRangeException(nameof(variablesReference), variablesReference, "Variables reference must be positive.");
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(value);

        var args = new JsonObject
        {
            ["variablesReference"] = variablesReference,
            ["name"] = name,
            ["value"] = value,
        };

        var body = await SendRequestAsync("setVariable", args, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return DapJsonHelpers.ParseSetVariableResult(body);
    }

    public async Task<IReadOnlyList<DapCompletionItem>> GetCompletionsAsync(
        string text,
        int column,
        int? frameId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);

        var args = new JsonObject
        {
            ["text"] = text,
            ["column"] = Math.Max(1, column),
        };
        if (frameId is { } fid)
            args["frameId"] = fid;

        var body = await SendRequestAsync("completions", args, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (body is not { ValueKind: JsonValueKind.Object } obj ||
            !obj.TryGetProperty("targets", out var targetsProp) ||
            targetsProp.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var items = new List<DapCompletionItem>();
        foreach (var item in targetsProp.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object)
            {
                var parsed = DapJsonHelpers.ParseCompletionItem(item);
                if (!string.IsNullOrEmpty(parsed.Label))
                    items.Add(parsed);
            }
        }

        return items;
    }

    public async Task RestartAsync(
        JsonObject? arguments = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var args = new JsonObject();
        if (arguments is not null)
            args["arguments"] = arguments.DeepClone();

        await SendRequestAsync("restart", args, timeout: timeout, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<DapContinueResult> ContinueAsync(
        int threadId,
        bool singleThread = false,
        CancellationToken cancellationToken = default)
    {
        var args = new JsonObject
        {
            ["threadId"] = threadId,
        };
        if (singleThread)
            args["singleThread"] = true;

        var body = await SendRequestAsync("continue", args, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        bool allThreadsContinued = body is { ValueKind: JsonValueKind.Object } obj
            ? DapJsonHelpers.GetBool(obj, "allThreadsContinued", defaultValue: true)
            : true;
        return new DapContinueResult(allThreadsContinued);
    }

    public async Task NextAsync(
        int threadId,
        string? granularity = null,
        bool singleThread = false,
        CancellationToken cancellationToken = default)
    {
        var args = new JsonObject
        {
            ["threadId"] = threadId,
        };
        if (!string.IsNullOrEmpty(granularity))
            args["granularity"] = granularity;
        if (singleThread)
            args["singleThread"] = true;

        await SendRequestAsync("next", args, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task StepInAsync(
        int threadId,
        int? targetId = null,
        string? granularity = null,
        bool singleThread = false,
        CancellationToken cancellationToken = default)
    {
        var args = new JsonObject
        {
            ["threadId"] = threadId,
        };
        if (targetId is { } tid)
            args["targetId"] = tid;
        if (!string.IsNullOrEmpty(granularity))
            args["granularity"] = granularity;
        if (singleThread)
            args["singleThread"] = true;

        await SendRequestAsync("stepIn", args, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task StepOutAsync(
        int threadId,
        string? granularity = null,
        bool singleThread = false,
        CancellationToken cancellationToken = default)
    {
        var args = new JsonObject
        {
            ["threadId"] = threadId,
        };
        if (!string.IsNullOrEmpty(granularity))
            args["granularity"] = granularity;
        if (singleThread)
            args["singleThread"] = true;

        await SendRequestAsync("stepOut", args, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task PauseAsync(
        int threadId,
        CancellationToken cancellationToken = default)
    {
        var args = new JsonObject
        {
            ["threadId"] = threadId,
        };
        await SendRequestAsync("pause", args, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task DisconnectAsync(
        bool? terminateDebuggee = null,
        bool? suspendDebuggee = null,
        bool restart = false,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var args = new JsonObject
        {
            ["restart"] = restart,
        };
        if (terminateDebuggee is { } td)
            args["terminateDebuggee"] = td;
        if (suspendDebuggee is { } sd)
            args["suspendDebuggee"] = sd;

        await SendRequestAsync("disconnect", args, timeout: timeout, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task TerminateAsync(
        bool restart = false,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var args = new JsonObject
        {
            ["restart"] = restart,
        };
        await SendRequestAsync("terminate", args, timeout: timeout, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task WritePayloadSerializedAsync(byte[] payload, CancellationToken cancellationToken)
    {
        await writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await DapProtocolFramer.WriteFrameAsync(connection.Output, payload, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            writeLock.Release();
        }
    }

    private async Task RunReadLoopAsync(CancellationToken cancellationToken)
    {
        Exception? readFailure = null;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var payload = await frameReader.ReadMessageAsync(cancellationToken).ConfigureAwait(false);
                if (payload is null)
                    break; // Clean or unexpected EOF.

                ProcessIncomingMessage(payload);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Expected during disposal.
        }
        catch (Exception ex)
        {
            readFailure = ex;
            diagnostics.RecordException("debug.dap", "read_loop_failed", ex);
        }
        finally
        {
            if (readFailure is not null)
                Volatile.Write(ref disconnectFailure, readFailure);
            Volatile.Write(ref disconnectedFlag, 1);
            FailAllPendingRequests(readFailure);
            eventChannel.Writer.TryComplete();
        }
    }

    private void ProcessIncomingMessage(byte[] payload)
    {
        using var doc = JsonDocument.Parse(payload);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return;

        var type = DapJsonHelpers.GetString(root, "type");
        switch (type)
        {
            case "response":
                HandleResponseMessage(root);
                break;

            case "event":
                HandleEventMessage(root);
                break;

            case "request":
                HandleReverseRequestMessage(root);
                break;
        }
    }

    private void HandleResponseMessage(JsonElement root)
    {
        int requestSeq = DapJsonHelpers.GetInt32(root, "request_seq");
        if (!pendingRequests.TryRemove(requestSeq, out var pending))
            return;

        bool success = DapJsonHelpers.GetBool(root, "success");
        if (success)
        {
            JsonElement? body = root.TryGetProperty("body", out var bodyProp)
                ? bodyProp.Clone()
                : null;
            pending.Completion.TrySetResult(body);
        }
        else
        {
            var command = DapJsonHelpers.GetString(root, "command") ?? pending.Command;
            var message = DapJsonHelpers.GetString(root, "message") ?? "Unknown DAP error.";
            int? errorId = null;
            string? errorFormat = null;
            if (root.TryGetProperty("body", out var bodyProp) &&
                bodyProp.ValueKind == JsonValueKind.Object &&
                bodyProp.TryGetProperty("error", out var errorProp) &&
                errorProp.ValueKind == JsonValueKind.Object)
            {
                errorId = DapJsonHelpers.GetNullableInt32(errorProp, "id");
                errorFormat = DapJsonHelpers.GetString(errorProp, "format");
                if (!string.IsNullOrWhiteSpace(errorFormat))
                    message = errorFormat;
            }

            pending.Completion.TrySetException(new DapRequestException(command, message, errorId, errorFormat));
        }
    }

    private void HandleEventMessage(JsonElement root)
    {
        var eventName = DapJsonHelpers.GetString(root, "event");
        if (string.IsNullOrEmpty(eventName))
            return;

        int seq = DapJsonHelpers.GetInt32(root, "seq");
        JsonElement? body = root.TryGetProperty("body", out var bodyProp)
            ? bodyProp.Clone()
            : null;

        // Non-blocking O(1) handoff so the read loop NEVER blocks on user event callbacks.
        eventChannel.Writer.TryWrite(new DapEventEnvelope(seq, eventName, body));
    }

    private void HandleReverseRequestMessage(JsonElement root)
    {
        int requestSeq = DapJsonHelpers.GetInt32(root, "seq");
        var command = DapJsonHelpers.GetString(root, "command") ?? string.Empty;
        JsonElement? arguments = root.TryGetProperty("arguments", out var argsProp)
            ? argsProp.Clone()
            : null;

        // Run reverse request off the read loop so it may freely perform async I/O and write its response.
        _ = Task.Run(() => ExecuteReverseRequestAsync(requestSeq, command, arguments, lifetimeCts.Token));
    }

    private async Task ExecuteReverseRequestAsync(
        int requestSeq,
        string command,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        bool success = false;
        string? errorMessage = null;
        JsonObject? body = null;

        try
        {
            if (string.Equals(command, "runInTerminal", StringComparison.Ordinal) &&
                RunInTerminalHandler is { } runHandler)
            {
                var req = DapJsonHelpers.ParseRunInTerminalRequest(arguments);
                var resp = await runHandler(req, cancellationToken).ConfigureAwait(false);
                body = new JsonObject();
                if (resp.ProcessId is { } pid)
                    body["processId"] = pid;
                if (resp.ShellProcessId is { } spid)
                    body["shellProcessId"] = spid;
                success = true;
            }
            else if (ReverseRequestHandler is { } genericHandler)
            {
                body = await genericHandler(command, arguments, cancellationToken).ConfigureAwait(false);
                success = true;
            }
            else
            {
                errorMessage = $"Reverse request '{command}' is not supported by this client.";
            }
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            diagnostics.RecordException("debug.dap", "reverse_request_failed", ex,
                anonymousTargetId: DiagnosticSanitizer.SanitizeToken(command));
        }

        if (IsDisconnected || Volatile.Read(ref disposed) != 0)
            return;

        int seq = Interlocked.Increment(ref nextSeq);
        var response = new JsonObject
        {
            ["seq"] = seq,
            ["type"] = "response",
            ["request_seq"] = requestSeq,
            ["success"] = success,
            ["command"] = command,
        };
        if (!success && !string.IsNullOrEmpty(errorMessage))
            response["message"] = errorMessage;
        if (body is not null)
            response["body"] = body;

        try
        {
            var payload = DapProtocolFramer.SerializeJsonObject(response);
            await WritePayloadSerializedAsync(payload, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Transport may already have closed while sending the reverse response.
        }
    }

    private async Task RunEventDispatchLoopAsync()
    {
        try
        {
            await foreach (var envelope in eventChannel.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    EventReceived?.Invoke(envelope);
                }
                catch (Exception ex)
                {
                    diagnostics.RecordException("debug.dap", "event_handler_failed", ex,
                        anonymousTargetId: DiagnosticSanitizer.SanitizeToken(envelope.Event));
                }
            }
        }
        finally
        {
            var failure = Volatile.Read(ref disconnectFailure);
            disconnectedTcs.TrySetResult(failure);
            try
            {
                Disconnected?.Invoke(failure);
            }
            catch (Exception ex)
            {
                diagnostics.RecordException("debug.dap", "disconnect_handler_failed", ex);
            }
        }
    }

    private void FailAllPendingRequests(Exception? readFailure)
    {
        foreach (var entry in pendingRequests)
        {
            if (pendingRequests.TryRemove(entry.Key, out var pending))
            {
                pending.Completion.TrySetException(new DapDisconnectedException(
                    $"Debug adapter disconnected before responding to '{pending.Command}'.",
                    readFailure));
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        Volatile.Write(ref disconnectedFlag, 1);

        try { lifetimeCts.Cancel(); } catch { }

        FailAllPendingRequests(null);

        try
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
        }

        if (readLoopTask is not null)
        {
            try { await readLoopTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }

        eventChannel.Writer.TryComplete();

        if (eventDispatchTask is not null)
        {
            try { await eventDispatchTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }

        disconnectedTcs.TrySetResult(null);
        lifetimeCts.Dispose();
        writeLock.Dispose();
    }
}

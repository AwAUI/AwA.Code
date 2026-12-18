using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace AwA.Code.Extensibility;

/// <summary>Writes the <c>result</c> object of a protocol response or the <c>params</c> object of an outbound message.</summary>
public delegate void JsonObjectWriter(Utf8JsonWriter writer);

/// <summary>A protocol-level failure that is reported back to AwA.Code as <c>{ ok: false, error: { code, message } }</c>.</summary>
public sealed class ExtensionProtocolException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>An inbound <c>request</c> from AwA.Code. <see cref="Params"/> is only valid until the handler returns its first await.</summary>
internal readonly record struct InboundRequest(int Id, string Method, JsonElement Params);

/// <summary>
/// Protocol v2 transport for the extension side: UTF-8 NDJSON on stdin/stdout.
/// Inbound kinds: <c>request</c>, <c>callbackResponse</c>, <c>cancel</c>, <c>notification</c>.
/// Outbound kinds: <c>response</c>, <c>callback</c>, <c>event</c>.
/// </summary>
internal sealed class HostConnection : IAsyncDisposable
{
    private const int MaxRetainedBufferBytes = 64 * 1024;

    private readonly Stream output;
    private readonly TextReader input;
    private readonly Lock writeLock = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> pendingCallbacks = new();
    private readonly ConcurrentDictionary<int, CancellationTokenSource> inflightRequests = new();
    private readonly CancellationTokenSource lifetime = new();
    private ArrayBufferWriter<byte> buffer = new(4096);
    private int nextCallbackId;
    private int disposed;

    public HostConnection(Stream output, TextReader input)
    {
        this.output = output;
        this.input = input;
    }

    /// <summary>Generation negotiated by <c>initialize</c>; echoed on every outbound message.</summary>
    public long Generation { get; set; }

    /// <summary>Cancelled when stdin closes or the connection is disposed.</summary>
    public CancellationToken Lifetime => lifetime.Token;

    /// <summary>Handles a request. Returns the result writer (or <see langword="null"/> for an empty result object).</summary>
    public Func<InboundRequest, CancellationToken, Task<JsonObjectWriter?>>? RequestHandler { get; set; }

    /// <summary>Handles a fire-and-forget notification.</summary>
    public Action<string, JsonElement>? NotificationHandler { get; set; }

    /// <summary>Reads stdin until it closes. Requests are dispatched without blocking the read loop.</summary>
    public async Task RunReadLoopAsync()
    {
        try
        {
            while (await input.ReadLineAsync(lifetime.Token).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                JsonDocument doc;
                try
                {
                    doc = JsonDocument.Parse(line);
                }
                catch (JsonException ex)
                {
                    Log($"Ignoring malformed protocol line: {ex.Message}");
                    continue;
                }

                using (doc)
                    Dispatch(doc.RootElement);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        finally
        {
            FailPendingCallbacks();
            lifetime.Cancel();
        }
    }

    private void Dispatch(JsonElement root)
    {
        string? kind = root.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
        switch (kind)
        {
            case "request":
            {
                int id = root.GetProperty("id").GetInt32();
                string method = root.GetProperty("method").GetString() ?? "";
                // Clone: the handler runs asynchronously after this JsonDocument is disposed.
                JsonElement parameters = root.TryGetProperty("params", out var p) ? p.Clone() : default;
                var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                inflightRequests[id] = cts;
                _ = Task.Run(() => HandleRequestAsync(new InboundRequest(id, method, parameters), cts));
                break;
            }
            case "callbackResponse":
            {
                int id = root.GetProperty("id").GetInt32();
                if (!pendingCallbacks.TryRemove(id, out var tcs))
                    return;
                bool ok = root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
                if (ok)
                {
                    tcs.TrySetResult(root.TryGetProperty("result", out var r) ? r.Clone() : default);
                }
                else
                {
                    var (code, message) = ReadError(root);
                    tcs.TrySetException(new ExtensionProtocolException(code, message));
                }
                break;
            }
            case "cancel":
            {
                if (root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number &&
                    inflightRequests.TryGetValue(idEl.GetInt32(), out var cts))
                {
                    try { cts.Cancel(); } catch (ObjectDisposedException) { }
                }
                break;
            }
            case "notification":
            {
                string method = root.TryGetProperty("method", out var m) ? m.GetString() ?? "" : "";
                JsonElement parameters = root.TryGetProperty("params", out var p) ? p.Clone() : default;
                NotificationHandler?.Invoke(method, parameters);
                break;
            }
            default:
                Log($"Ignoring protocol message of unknown kind '{kind}'.");
                break;
        }
    }

    private async Task HandleRequestAsync(InboundRequest request, CancellationTokenSource cts)
    {
        try
        {
            var handler = RequestHandler ?? throw new ExtensionProtocolException("NOT_READY", "No request handler is installed.");
            var resultWriter = await handler(request, cts.Token).ConfigureAwait(false);
            await WriteResponseAsync(request.Id, resultWriter, error: null).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            await WriteResponseAsync(request.Id, null, ("CANCELLED", "Request was cancelled.")).ConfigureAwait(false);
        }
        catch (ExtensionProtocolException ex)
        {
            await WriteResponseAsync(request.Id, null, (ex.Code, ex.Message)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await WriteResponseAsync(request.Id, null, ("EXTENSION_ERROR", ex.ToString())).ConfigureAwait(false);
        }
        finally
        {
            inflightRequests.TryRemove(request.Id, out _);
            cts.Dispose();
            ResponseWritten?.Invoke(request.Method);
        }
    }

    /// <summary>Invoked (on a pool thread) after the response for a request with the given method was written.</summary>
    public Action<string>? ResponseWritten { get; set; }

    private Task WriteResponseAsync(int id, JsonObjectWriter? result, (string Code, string Message)? error) =>
        WriteMessageAsync(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("kind", "response");
            writer.WriteNumber("generation", Generation);
            writer.WriteNumber("id", id);
            writer.WriteBoolean("ok", error is null);
            if (error is { } e)
            {
                writer.WriteStartObject("error");
                writer.WriteString("code", e.Code);
                writer.WriteString("message", e.Message);
                writer.WriteEndObject();
            }
            else
            {
                writer.WriteStartObject("result");
                result?.Invoke(writer);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        });

    /// <summary>Sends a one-way <c>event</c> to AwA.Code.</summary>
    public Task SendEventAsync(string eventName, JsonObjectWriter writeParams) =>
        WriteMessageAsync(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("kind", "event");
            writer.WriteNumber("generation", Generation);
            writer.WriteString("event", eventName);
            writer.WriteStartObject("params");
            writeParams(writer);
            writer.WriteEndObject();
            writer.WriteEndObject();
        });

    /// <summary>
    /// Writes a reverse <c>callback</c> and returns once it is on the wire. The returned inner task completes with the
    /// callback result. Splitting the two lets callers emit follow-up events (e.g. <c>quickPickItems</c>) strictly after
    /// the callback, which AwA.Code requires.
    /// </summary>
    public async Task<Task<JsonElement>> SendCallbackAsync(string method, JsonObjectWriter writeParams, CancellationToken cancellation)
    {
        int id = Interlocked.Increment(ref nextCallbackId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        pendingCallbacks[id] = tcs;
        if (lifetime.IsCancellationRequested)
        {
            pendingCallbacks.TryRemove(id, out _);
            throw new OperationCanceledException("Connection to AwA.Code is closed.");
        }

        await WriteMessageAsync(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("kind", "callback");
            writer.WriteNumber("generation", Generation);
            writer.WriteNumber("id", id);
            writer.WriteString("method", method);
            writer.WriteStartObject("params");
            writeParams(writer);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }).ConfigureAwait(false);

        if (!cancellation.CanBeCanceled)
            return tcs.Task;

        var registration = cancellation.Register(static state =>
        {
            var (connection, callbackId) = ((HostConnection, int))state!;
            if (connection.pendingCallbacks.TryRemove(callbackId, out var pending))
                pending.TrySetCanceled();
        }, (this, id));
        _ = tcs.Task.ContinueWith(static (_, r) => ((CancellationTokenRegistration)r!).Dispose(), registration,
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return tcs.Task;
    }

    /// <summary>Sends a callback and awaits its result.</summary>
    public async Task<JsonElement> InvokeCallbackAsync(string method, JsonObjectWriter writeParams, CancellationToken cancellation)
    {
        var pending = await SendCallbackAsync(method, writeParams, cancellation).ConfigureAwait(false);
        return await pending.ConfigureAwait(false);
    }

    /// <summary>
    /// Serializes and writes one NDJSON line synchronously under a lock. Synchronous writes keep messages from the
    /// same thread in strict program order (e.g. <c>commandRegistered</c> always precedes the activation response),
    /// which an async semaphore would not guarantee.
    /// </summary>
    private Task WriteMessageAsync(Action<Utf8JsonWriter> write)
    {
        lock (writeLock)
        {
            if (Volatile.Read(ref disposed) != 0)
                return Task.CompletedTask;

            try
            {
                buffer.ResetWrittenCount();
                using (var writer = new Utf8JsonWriter(buffer))
                    write(writer);
                buffer.Write("\n"u8);
                output.Write(buffer.WrittenSpan);
                output.Flush();
                if (buffer.Capacity > MaxRetainedBufferBytes)
                    buffer = new ArrayBufferWriter<byte>(4096);
            }
            catch (IOException)
            {
                // AwA.Code closed the pipe; the read loop will observe EOF and shut the host down.
                try { lifetime.Cancel(); } catch (ObjectDisposedException) { }
            }
        }
        return Task.CompletedTask;
    }

    private void FailPendingCallbacks()
    {
        foreach (var id in pendingCallbacks.Keys)
        {
            if (pendingCallbacks.TryRemove(id, out var tcs))
                tcs.TrySetException(new OperationCanceledException("Connection to AwA.Code closed."));
        }
    }

    private static (string Code, string Message) ReadError(JsonElement root)
    {
        string code = "HOST_ERROR";
        string message = "AwA.Code reported an error.";
        if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
        {
            if (err.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String)
                code = c.GetString() ?? code;
            if (err.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                message = m.GetString() ?? message;
        }
        return (code, message);
    }

    internal static void Log(string message) => Console.Error.WriteLine($"[awa-ext] {message}");

    public async ValueTask DisposeAsync()
    {
        lock (writeLock)
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
                return;
        }
        lifetime.Cancel();
        FailPendingCallbacks();
        await Task.CompletedTask.ConfigureAwait(false);
    }

    internal static UTF8Encoding Utf8NoBom { get; } = new(encoderShouldEmitUTF8Identifier: false);
}

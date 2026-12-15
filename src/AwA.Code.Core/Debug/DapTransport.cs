using System.Buffers;
using System.Buffers.Text;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.LanguageServices;

namespace AwA.Code.Core.Debug;

/// <summary>
/// Process launch descriptor for a DAP debug adapter (e.g., <c>python3 -m debugpy.adapter</c>).
/// </summary>
public sealed record DapAdapterDescriptor(
    string AdapterType,
    string Command,
    IReadOnlyList<string> Args,
    IReadOnlyDictionary<string, string>? Environment = null,
    string? WorkingDirectory = null);

/// <summary>
/// Core security policy for debug sessions, adapter executables, and environment variables.
/// Enforces workspace trust, absolute non-shell adapter executables outside workspace repositories,
/// and blocks dangerous loader/runtime injection environment variables while allowing standard
/// debugging variables such as <c>PYTHONPATH</c>, <c>PYTHONUTF8</c>, and <c>DOTNET_ROOT</c>.
/// </summary>
public static class DapSecurityPolicy
{
    public static void ValidateWorkspaceTrust(bool isWorkspaceTrusted)
    {
        if (!isWorkspaceTrusted)
        {
            throw new DebugSecurityException(
                DebugSecurityViolationReason.UntrustedWorkspace,
                "Debug adapters and preLaunch tasks cannot start in an untrusted workspace.");
        }
    }

    public static void ValidateEnvironment(IReadOnlyDictionary<string, string>? environment)
    {
        if (environment is null || environment.Count == 0)
            return;

        foreach (var (key, value) in environment)
        {
            var safeKey = DiagnosticSanitizer.SanitizeToken(key);
            if (!LanguageServerConfigParser.IsValidEnvironmentVariableName(key))
            {
                throw new DebugSecurityException(
                    DebugSecurityViolationReason.InvalidEnvironmentVariable,
                    "Debug configuration contains an invalid environment variable name.",
                    safeKey);
            }

            if (LanguageServerConfigParser.IsDisallowedEnvironmentVariable(key))
            {
                throw new DebugSecurityException(
                    DebugSecurityViolationReason.DisallowedEnvironmentVariable,
                    $"Debug configuration contains disallowed environment variable '{key}'.",
                    safeKey);
            }

            if (!LanguageServerConfigParser.IsValidEnvironmentVariableValue(value))
            {
                throw new DebugSecurityException(
                    DebugSecurityViolationReason.InvalidEnvironmentVariable,
                    $"Debug configuration contains an invalid environment variable value for '{key}'.",
                    safeKey);
            }
        }
    }

    public static void ValidateAdapterDescriptor(
        DapAdapterDescriptor adapter,
        IReadOnlyList<string>? workspaceRoots = null)
    {
        ArgumentNullException.ThrowIfNull(adapter);

        if (string.IsNullOrWhiteSpace(adapter.Command))
        {
            throw new DebugSecurityException(
                DebugSecurityViolationReason.CommandMissing,
                "Debug adapter command must be specified.");
        }

        var rawCommand = adapter.Command.Trim();
        var anonCommand = DiagnosticSanitizer.AnonymizePath(rawCommand);
        if (rawCommand.IndexOfAny(['\0', '\r', '\n']) >= 0 || !Path.IsPathFullyQualified(rawCommand))
        {
            throw new DebugSecurityException(
                DebugSecurityViolationReason.CommandNotAbsolutePath,
                "Debug adapter command must be a fully qualified absolute path.",
                anonCommand);
        }

        if (LanguageServerConfigParser.HasParentTraversalSegment(rawCommand))
        {
            throw new DebugSecurityException(
                DebugSecurityViolationReason.CommandContainsTraversal,
                "Debug adapter command must not contain parent directory traversal segments.",
                anonCommand);
        }

        string canonicalCommand;
        try
        {
            canonicalCommand = Path.GetFullPath(rawCommand);
        }
        catch (Exception)
        {
            throw new DebugSecurityException(
                DebugSecurityViolationReason.CommandNotAbsolutePath,
                "Debug adapter command path is invalid.",
                anonCommand);
        }

        var resolvedCommand = LanguageServerConfigParser.NormalizePathWithRealTarget(canonicalCommand);
        if (LanguageServerConfigParser.IsDisallowedShellExecutable(canonicalCommand) ||
            LanguageServerConfigParser.IsDisallowedShellExecutable(resolvedCommand))
        {
            throw new DebugSecurityException(
                DebugSecurityViolationReason.ShellCommandNotAllowed,
                "Shell interpreters are not allowed as debug adapter commands.",
                anonCommand);
        }

        if (workspaceRoots is { Count: > 0 })
        {
            for (int i = 0; i < workspaceRoots.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(workspaceRoots[i]))
                    continue;
                var normalizedRoot = LanguageServerConfigParser.NormalizePathWithRealTarget(workspaceRoots[i]);
                if (LanguageServerConfigParser.IsPathEqualOrUnderDirectory(resolvedCommand, normalizedRoot))
                {
                    throw new DebugSecurityException(
                        DebugSecurityViolationReason.CommandInsideWorkspaceRepository,
                        "Debug adapter executable must not reside inside a workspace repository.",
                        anonCommand);
                }
            }
        }

        if (adapter.Args is not null)
        {
            for (int i = 0; i < adapter.Args.Count; i++)
            {
                var arg = adapter.Args[i];
                if (arg is null || arg.IndexOf('\0') >= 0)
                {
                    throw new DebugSecurityException(
                        DebugSecurityViolationReason.InvalidAdapterArguments,
                        "Debug adapter arguments must be non-null strings without NUL characters.");
                }
            }
        }

        ValidateEnvironment(adapter.Environment);
    }
}

/// <summary>
/// DAP base protocol framing utilities (<c>Content-Length: N\r\n\r\n&lt;UTF-8 JSON&gt;</c>).
/// Reflection-free; uses <see cref="Utf8JsonWriter"/> directly.
/// </summary>
public static class DapProtocolFramer
{
    public const int DefaultMaxHeaderBytes = 16 * 1024;
    public const int DefaultMaxBodyBytes = 64 * 1024 * 1024;

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = false,
    };

    public static byte[] SerializeJsonObject(JsonObject obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            obj.WriteTo(writer);
        }
        return buffer.WrittenSpan.ToArray();
    }

    private static ReadOnlySpan<byte> ContentLengthPrefix => "Content-Length: "u8;
    private static ReadOnlySpan<byte> HeaderTerminator => "\r\n\r\n"u8;

    private static int FormatHeader(int contentLength, Span<byte> destination)
    {
        ContentLengthPrefix.CopyTo(destination);
        int offset = ContentLengthPrefix.Length;
        if (!Utf8Formatter.TryFormat(contentLength, destination[offset..], out int digitsWritten))
            throw new InvalidOperationException("Failed to format DAP Content-Length header.");
        offset += digitsWritten;
        HeaderTerminator.CopyTo(destination[offset..]);
        return offset + HeaderTerminator.Length;
    }

    public static byte[] EncodeFrame(ReadOnlySpan<byte> utf8Payload)
    {
        Span<byte> header = stackalloc byte[64];
        int headerLen = FormatHeader(utf8Payload.Length, header);
        var frame = new byte[headerLen + utf8Payload.Length];
        header[..headerLen].CopyTo(frame);
        utf8Payload.CopyTo(frame.AsSpan(headerLen));
        return frame;
    }

    public static byte[] EncodeJsonObjectFrame(JsonObject obj) =>
        EncodeFrame(SerializeJsonObject(obj));

    public static async ValueTask WriteFrameAsync(
        Stream output,
        ReadOnlyMemory<byte> utf8Payload,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        byte[] headerBuffer = ArrayPool<byte>.Shared.Rent(64);
        try
        {
            int headerLen = FormatHeader(utf8Payload.Length, headerBuffer);
            await output.WriteAsync(headerBuffer.AsMemory(0, headerLen), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(headerBuffer);
        }

        if (utf8Payload.Length > 0)
            await output.WriteAsync(utf8Payload, cancellationToken).ConfigureAwait(false);
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// Stateful byte-oriented DAP protocol frame reader that handles arbitrary packet fragmentation (拆包),
/// coalesced frames (粘包), extra headers, multi-byte UTF-8 sequences split across chunks, and EOF.
/// </summary>
public sealed class DapFrameReader
{
    private readonly Stream input;
    private readonly int maxHeaderBytes;
    private readonly int maxBodyBytes;
    private byte[] buffer;
    private int readPos;
    private int writePos;

    public DapFrameReader(
        Stream input,
        int initialBufferSize = 8192,
        int maxHeaderBytes = DapProtocolFramer.DefaultMaxHeaderBytes,
        int maxBodyBytes = DapProtocolFramer.DefaultMaxBodyBytes)
    {
        this.input = input ?? throw new ArgumentNullException(nameof(input));
        if (initialBufferSize < 256)
            throw new ArgumentOutOfRangeException(nameof(initialBufferSize));
        if (maxHeaderBytes < 64)
            throw new ArgumentOutOfRangeException(nameof(maxHeaderBytes));
        if (maxBodyBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxBodyBytes));

        this.maxHeaderBytes = maxHeaderBytes;
        this.maxBodyBytes = maxBodyBytes;
        buffer = new byte[initialBufferSize];
    }

    /// <summary>
    /// Reads the next framed UTF-8 JSON message payload, or returns <see langword="null"/> on EOF.
    /// </summary>
    public async ValueTask<byte[]?> ReadMessageAsync(CancellationToken cancellationToken = default)
    {
        int headerRelEnd;
        while (true)
        {
            var availableSpan = buffer.AsSpan(readPos, writePos - readPos);
            if (TryFindHeaderTerminator(availableSpan, out headerRelEnd))
                break;

            int buffered = writePos - readPos;
            if (buffered > maxHeaderBytes)
                throw new InvalidDataException($"DAP header exceeded maximum allowed size of {maxHeaderBytes} bytes.");

            if (readPos > 0)
            {
                if (buffered > 0)
                    Buffer.BlockCopy(buffer, readPos, buffer, 0, buffered);
                readPos = 0;
                writePos = buffered;
            }

            if (writePos == buffer.Length)
            {
                int newSize = Math.Min(buffer.Length * 2, maxHeaderBytes + 4096);
                if (newSize <= buffer.Length)
                    throw new InvalidDataException($"DAP header exceeded maximum allowed size of {maxHeaderBytes} bytes.");
                Array.Resize(ref buffer, newSize);
            }

            int bytesRead = await input.ReadAsync(
                buffer.AsMemory(writePos, buffer.Length - writePos),
                cancellationToken).ConfigureAwait(false);
            if (bytesRead == 0)
                return null;

            writePos += bytesRead;
        }

        int contentLength = ParseContentLength(buffer.AsSpan(readPos, headerRelEnd));
        if (contentLength < 0 || contentLength > maxBodyBytes)
            throw new InvalidDataException($"Invalid DAP Content-Length: {contentLength}.");

        readPos += headerRelEnd + 4; // skip \r\n\r\n

        var payload = new byte[contentLength];
        int copied = 0;
        int bufferedAfterHeader = writePos - readPos;
        if (bufferedAfterHeader > 0)
        {
            int toCopy = Math.Min(contentLength, bufferedAfterHeader);
            Buffer.BlockCopy(buffer, readPos, payload, 0, toCopy);
            readPos += toCopy;
            copied = toCopy;
        }

        if (readPos == writePos)
        {
            readPos = 0;
            writePos = 0;
        }

        while (copied < contentLength)
        {
            int bytesRead = await input.ReadAsync(
                payload.AsMemory(copied, contentLength - copied),
                cancellationToken).ConfigureAwait(false);
            if (bytesRead == 0)
                return null; // Unexpected EOF mid-frame -> clean disconnect.
            copied += bytesRead;
        }

        return payload;
    }

    private static bool TryFindHeaderTerminator(ReadOnlySpan<byte> span, out int headerEndIndex)
    {
        headerEndIndex = span.IndexOf("\r\n\r\n"u8);
        return headerEndIndex >= 0;
    }

    private static int ParseContentLength(ReadOnlySpan<byte> headerBytes)
    {
        int contentLength = -1;
        ReadOnlySpan<byte> remaining = headerBytes;

        while (!remaining.IsEmpty)
        {
            int lineEnd = remaining.IndexOf("\r\n"u8);
            ReadOnlySpan<byte> line;
            if (lineEnd >= 0)
            {
                line = remaining[..lineEnd];
                remaining = remaining[(lineEnd + 2)..];
            }
            else
            {
                line = remaining;
                remaining = ReadOnlySpan<byte>.Empty;
            }

            int colon = line.IndexOf((byte)':');
            if (colon <= 0)
                continue;

            var name = TrimAsciiWhitespace(line[..colon]);
            if (!EqualsAsciiIgnoreCase(name, "Content-Length"u8))
                continue;

            var valueSpan = TrimAsciiWhitespace(line[(colon + 1)..]);
            if (valueSpan.IsEmpty ||
                !Utf8Parser.TryParse(valueSpan, out int parsed, out int consumed) ||
                consumed != valueSpan.Length ||
                parsed < 0)
            {
                throw new InvalidDataException("Malformed DAP Content-Length header.");
            }

            contentLength = parsed;
        }

        if (contentLength < 0)
            throw new InvalidDataException("Missing required DAP Content-Length header.");

        return contentLength;
    }

    private static ReadOnlySpan<byte> TrimAsciiWhitespace(ReadOnlySpan<byte> span)
    {
        int start = 0;
        while (start < span.Length && IsAsciiWhitespace(span[start]))
            start++;

        int end = span.Length - 1;
        while (end >= start && IsAsciiWhitespace(span[end]))
            end--;

        return start <= end ? span.Slice(start, end - start + 1) : ReadOnlySpan<byte>.Empty;
    }

    private static bool IsAsciiWhitespace(byte b) => b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n';

    private static bool EqualsAsciiIgnoreCase(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        if (a.Length != b.Length)
            return false;

        for (int i = 0; i < a.Length; i++)
        {
            byte ca = a[i];
            byte cb = b[i];
            if (ca == cb)
                continue;
            if ((uint)(ca - 'A') <= ('Z' - 'A'))
                ca = (byte)(ca + 32);
            if ((uint)(cb - 'A') <= ('Z' - 'A'))
                cb = (byte)(cb + 32);
            if (ca != cb)
                return false;
        }

        return true;
    }
}

/// <summary>
/// Active bidirectional stream pair for a DAP debug adapter process or in-memory test transport.
/// <see cref="Input"/> carries bytes from adapter to client; <see cref="Output"/> carries bytes from client to adapter.
/// </summary>
public sealed class DapTransportConnection : IAsyncDisposable
{
    private readonly Func<ValueTask> disposeAsync;
    private readonly Func<bool>? hasExitedProbe;
    private int disposed;

    public DapTransportConnection(
        Stream input,
        Stream output,
        int? processId,
        Func<ValueTask> disposeAsync,
        Func<bool>? hasExitedProbe = null)
    {
        Input = input ?? throw new ArgumentNullException(nameof(input));
        Output = output ?? throw new ArgumentNullException(nameof(output));
        ProcessId = processId;
        this.disposeAsync = disposeAsync ?? throw new ArgumentNullException(nameof(disposeAsync));
        this.hasExitedProbe = hasExitedProbe;
    }

    public Stream Input { get; }
    public Stream Output { get; }
    public int? ProcessId { get; }
    public bool HasExited => hasExitedProbe?.Invoke() ?? Volatile.Read(ref disposed) != 0;

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return ValueTask.CompletedTask;
        return disposeAsync();
    }
}

public interface IDapTransport
{
    Task<DapTransportConnection> StartAsync(
        DapAdapterDescriptor adapter,
        string workingDirectory,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Production stdio subprocess launcher for DAP debug adapters.
/// Enforces <see cref="DapSecurityPolicy"/>, disables shell execution, passes explicit arguments via
/// <see cref="ProcessStartInfo.ArgumentList"/>, scrubs dangerous inherited environment variables,
/// drains stderr asynchronously, and cleans up the entire process tree on disposal with zero orphans.
/// </summary>
public sealed class StdioProcessDapTransport : IDapTransport
{
    private readonly IReadOnlyList<string>? workspaceRoots;
    private readonly IDiagnosticSink diagnostics;
    private readonly Action<string>? onStderrLine;
    private readonly TimeSpan gracefulExitTimeout;

    public StdioProcessDapTransport(
        IReadOnlyList<string>? workspaceRoots = null,
        IDiagnosticSink? diagnostics = null,
        Action<string>? onStderrLine = null,
        TimeSpan? gracefulExitTimeout = null)
    {
        this.workspaceRoots = workspaceRoots;
        this.diagnostics = diagnostics ?? NullDiagnosticSink.Instance;
        this.onStderrLine = onStderrLine;
        this.gracefulExitTimeout = gracefulExitTimeout ?? TimeSpan.FromSeconds(2);
    }

    public ProcessStartInfo CreateProcessStartInfo(
        DapAdapterDescriptor adapter,
        string workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        DapSecurityPolicy.ValidateAdapterDescriptor(adapter, workspaceRoots);

        var candidateWorkDir = !string.IsNullOrWhiteSpace(adapter.WorkingDirectory)
            ? adapter.WorkingDirectory
            : workingDirectory;
        var effectiveWorkDir = !string.IsNullOrWhiteSpace(candidateWorkDir) && Directory.Exists(candidateWorkDir)
            ? Path.GetFullPath(candidateWorkDir)
            : Path.GetDirectoryName(adapter.Command) ?? Environment.CurrentDirectory;

        var startInfo = new ProcessStartInfo
        {
            FileName = Path.GetFullPath(adapter.Command.Trim()),
            WorkingDirectory = effectiveWorkDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        for (int i = 0; i < adapter.Args.Count; i++)
            startInfo.ArgumentList.Add(adapter.Args[i]);

        // Scrub dangerous inherited loader/runtime injection environment variables.
        List<string>? disallowedInheritedKeys = null;
        foreach (var existingKey in startInfo.Environment.Keys)
        {
            if (LanguageServerConfigParser.IsDisallowedEnvironmentVariable(existingKey))
            {
                disallowedInheritedKeys ??= [];
                disallowedInheritedKeys.Add(existingKey);
            }
        }

        if (disallowedInheritedKeys is not null)
        {
            for (int i = 0; i < disallowedInheritedKeys.Count; i++)
                startInfo.Environment.Remove(disallowedInheritedKeys[i]);
        }

        if (adapter.Environment is { Count: > 0 })
        {
            foreach (var (key, value) in adapter.Environment)
                startInfo.Environment[key] = value;
        }

        return startInfo;
    }

    public Task<DapTransportConnection> StartAsync(
        DapAdapterDescriptor adapter,
        string workingDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        cancellationToken.ThrowIfCancellationRequested();

        var startInfo = CreateProcessStartInfo(adapter, workingDirectory);
        if (!File.Exists(startInfo.FileName))
            throw new FileNotFoundException("Configured debug adapter executable does not exist.");

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException("Failed to start debug adapter process.");
        }

        int pid = process.Id;
        var stderrCts = new CancellationTokenSource();
        var stderrDrainTask = DrainStderrAsync(process, onStderrLine, stderrCts.Token);
        int processDisposed = 0;

        var connection = new DapTransportConnection(
            input: process.StandardOutput.BaseStream,
            output: process.StandardInput.BaseStream,
            processId: pid,
            disposeAsync: async () =>
            {
                try { stderrCts.Cancel(); } catch { }
                try { process.StandardInput.Close(); } catch { }

                try
                {
                    if (!process.HasExited)
                    {
                        using var waitCts = new CancellationTokenSource(gracefulExitTimeout);
                        try
                        {
                            await process.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            if (!process.HasExited)
                            {
                                try { process.Kill(entireProcessTree: true); } catch { }
                                using var killWait = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                                try { await process.WaitForExitAsync(killWait.Token).ConfigureAwait(false); } catch { }
                            }
                        }
                    }
                }
                catch
                {
                    // Process may already have exited or been reaped.
                }
                finally
                {
                    try { await stderrDrainTask.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); } catch { }
                    stderrCts.Dispose();
                    Interlocked.Exchange(ref processDisposed, 1);
                    process.Dispose();
                }
            },
            hasExitedProbe: () =>
            {
                if (Volatile.Read(ref processDisposed) != 0)
                    return true;
                try
                {
                    return process.HasExited;
                }
                catch
                {
                    return true;
                }
            });

        diagnostics.RecordEvent(
            "debug.dap",
            "adapter_process_started",
            DiagnosticSeverity.Info,
            anonymousTargetId: DiagnosticSanitizer.SanitizeToken(adapter.AdapterType));

        return Task.FromResult(connection);
    }

    private static async Task DrainStderrAsync(
        Process process,
        Action<string>? onStderrLine,
        CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await process.StandardError.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                    break;
                try
                {
                    onStderrLine?.Invoke(line);
                }
                catch
                {
                    // Never allow diagnostic callbacks to abort stderr draining.
                }
            }
        }
        catch
        {
            // Ignore stream closure / cancellation during shutdown.
        }
    }
}

/// <summary>
/// Stream-injected DAP transport for deterministic in-memory protocol boundary and fault-injection testing.
/// </summary>
public sealed class StreamDapTransport : IDapTransport
{
    private readonly Func<DapAdapterDescriptor, string, CancellationToken, Task<DapTransportConnection>> factory;

    public StreamDapTransport(
        Func<DapAdapterDescriptor, string, CancellationToken, Task<DapTransportConnection>> factory)
    {
        this.factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    public StreamDapTransport(Stream input, Stream output, Func<ValueTask>? disposeAsync = null)
        : this((_, _, _) => Task.FromResult(new DapTransportConnection(
            input,
            output,
            processId: null,
            disposeAsync: disposeAsync ?? (() => ValueTask.CompletedTask))))
    {
    }

    public Task<DapTransportConnection> StartAsync(
        DapAdapterDescriptor adapter,
        string workingDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        cancellationToken.ThrowIfCancellationRequested();
        return factory(adapter, workingDirectory, cancellationToken);
    }
}

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Unicode;
using System.Threading.Channels;
using AwA.Code.Core.Foundation;

namespace AwA.Code.Core.Terminal;

/// <summary>
/// Non-PTY fallback terminal session backed by redirected standard I/O pipes (<see cref="IsPty"/> is always <c>false</c>).
/// Intended for platforms without native PTY support or non-interactive tasks; never impersonates an interactive PTY.
/// </summary>
public sealed class PipeTerminalSession : ITerminalSession
{
    public const string DiagnosticCategory = "terminal";

    private const int ReadBufferSize = 4096;

    private readonly ValidatedTerminalLaunchConfig config;
    private readonly IDiagnosticSink diagnostics;
    private readonly Lock stateLock = new();

    private TerminalSessionState state = TerminalSessionState.Created;
    private int columns;
    private int rows;
    private int? processId;
    private int? exitCode;

    private int exitedEventRaised;
    private int disposeStarted;

    private Process? process;
    private Channel<ReadOnlyMemory<byte>>? inputChannel;
    private Channel<ReadOnlyMemory<byte>>? outputChannel;
    private CancellationTokenSource? shutdownCts;

    private Task? writerTask;
    private Task? outputDispatcherTask;
    private Task? monitorTask;

    public PipeTerminalSession(TerminalSessionOptions options, IDiagnosticSink? diagnostics = null)
    {
        config = TerminalShellResolver.ValidateAndNormalize(options);
        this.diagnostics = diagnostics ?? NullDiagnosticSink.Instance;
        columns = config.InitialColumns;
        rows = config.InitialRows;
    }

    public string TerminalId => config.TerminalId;

    public string Title => config.Title;

    public string WorkingDirectory => config.WorkingDirectory;

    public bool IsPty => false;

    public int Columns
    {
        get
        {
            lock (stateLock)
                return columns;
        }
    }

    public int Rows
    {
        get
        {
            lock (stateLock)
                return rows;
        }
    }

    public int? ProcessId
    {
        get
        {
            lock (stateLock)
                return processId;
        }
    }

    public TerminalSessionState State
    {
        get
        {
            lock (stateLock)
                return state;
        }
    }

    public int? ExitCode
    {
        get
        {
            lock (stateLock)
                return exitCode;
        }
    }

    public event Action<ReadOnlyMemory<byte>>? OutputReceived;

    public event Action<int>? Exited;

    public Task StartAsync(CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();

        lock (stateLock)
        {
            if (state == TerminalSessionState.Disposed)
                throw new ObjectDisposedException(nameof(PipeTerminalSession));
            if (state != TerminalSessionState.Created)
                throw new InvalidOperationException($"Cannot start terminal session from state '{state}'.");
        }

        Process? startedProcess = null;
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = config.ShellPath,
                WorkingDirectory = config.WorkingDirectory,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            foreach (var arg in config.Args)
                startInfo.ArgumentList.Add(arg);

            startInfo.Environment.Clear();
            foreach (var kv in config.Environment)
                startInfo.Environment[kv.Key] = kv.Value;

            startedProcess = new Process
            {
                StartInfo = startInfo,
                EnableRaisingEvents = false,
            };

            if (!startedProcess.Start())
                throw new InvalidOperationException("Failed to start pipe terminal process.");

            var pid = startedProcess.Id;
            var cts = new CancellationTokenSource();
            var inChannel = Channel.CreateBounded<ReadOnlyMemory<byte>>(new BoundedChannelOptions(config.InputQueueCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait,
            });
            var outChannel = Channel.CreateBounded<ReadOnlyMemory<byte>>(new BoundedChannelOptions(config.OutputQueueCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait,
            });

            lock (stateLock)
            {
                if (state == TerminalSessionState.Disposed)
                {
                    cts.Dispose();
                    TryKillProcessTree(startedProcess);
                    startedProcess.Dispose();
                    throw new ObjectDisposedException(nameof(PipeTerminalSession));
                }

                process = startedProcess;
                shutdownCts = cts;
                inputChannel = inChannel;
                outputChannel = outChannel;
                processId = pid;
                state = TerminalSessionState.Running;
                startedProcess = null;
            }

            var procRef = process;
            var localDispatcher = Task.Run(() => RunOutputDispatcherAsync(outChannel));
            var localStdoutReader = Task.Run(() => PumpStreamAsync(procRef.StandardOutput.BaseStream, outChannel, cts.Token));
            var localStderrReader = Task.Run(() => PumpStreamAsync(procRef.StandardError.BaseStream, outChannel, cts.Token));
            var localWriter = Task.Run(() => RunWriteLoopAsync(procRef.StandardInput.BaseStream, inChannel, cts.Token));
            var localMonitor = Task.Run(() => RunMonitorAsync(procRef, outChannel, localStdoutReader, localStderrReader, localDispatcher));

            lock (stateLock)
            {
                outputDispatcherTask = localDispatcher;
                writerTask = localWriter;
                monitorTask = localMonitor;
            }

            diagnostics.RecordEvent(
                DiagnosticCategory,
                "pipe.started",
                DiagnosticSeverity.Info,
                scopeId: TerminalId);

            return Task.CompletedTask;
        }
        catch (Exception ex) when (ex is not ObjectDisposedException)
        {
            if (startedProcess is not null)
            {
                TryKillProcessTree(startedProcess);
                startedProcess.Dispose();
            }

            lock (stateLock)
            {
                if (state == TerminalSessionState.Created)
                    state = TerminalSessionState.Faulted;
            }

            diagnostics.RecordException(DiagnosticCategory, "pipe.start.failed", ex, scopeId: TerminalId);
            throw;
        }
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellation = default)
    {
        Channel<ReadOnlyMemory<byte>>? channel;
        lock (stateLock)
        {
            switch (state)
            {
                case TerminalSessionState.Disposed:
                    throw new ObjectDisposedException(nameof(PipeTerminalSession));
                case TerminalSessionState.Created:
                    throw new InvalidOperationException("Terminal session has not been started.");
                case TerminalSessionState.Exited:
                case TerminalSessionState.Faulted:
                    return ValueTask.CompletedTask;
                default:
                    channel = inputChannel;
                    break;
            }
        }

        if (data.IsEmpty || channel is null)
            return ValueTask.CompletedTask;

        var ownedCopy = data.ToArray();
        return EnqueueWriteAsync(channel, ownedCopy, cancellation);
    }

    public void Resize(int columns, int rows)
    {
        if (columns <= 0 || rows <= 0)
            return;

        var clampedCols = TerminalSessionOptions.ClampColumns(columns);
        var clampedRows = TerminalSessionOptions.ClampRows(rows);

        lock (stateLock)
        {
            if (state is TerminalSessionState.Exited or TerminalSessionState.Faulted or TerminalSessionState.Disposed)
                return;

            this.columns = clampedCols;
            this.rows = clampedRows;
        }
    }

    public async Task KillAsync(CancellationToken cancellation = default)
    {
        Process? localProcess;
        Task? localMonitor;
        lock (stateLock)
        {
            if (state is TerminalSessionState.Created or TerminalSessionState.Faulted)
                return;

            localProcess = process;
            localMonitor = monitorTask;
        }

        inputChannel?.Writer.TryComplete();

        if (localProcess is not null)
            TryKillProcessTree(localProcess);

        if (localMonitor is not null)
            await localMonitor.WaitAsync(cancellation).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposeStarted, 1) != 0)
            return;

        Process? localProcess;
        Task? localWriter;
        Task? localDispatcher;
        Task? localMonitor;
        CancellationTokenSource? localCts;

        lock (stateLock)
        {
            localProcess = process;
            localWriter = writerTask;
            localDispatcher = outputDispatcherTask;
            localMonitor = monitorTask;
            localCts = shutdownCts;
        }

        inputChannel?.Writer.TryComplete();

        if (localProcess is not null)
            TryKillProcessTree(localProcess);

        if (localCts is not null)
        {
            try
            {
                await localCts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        await AwaitQuietlyAsync(localWriter).ConfigureAwait(false);
        await AwaitQuietlyAsync(localMonitor).ConfigureAwait(false);
        await AwaitQuietlyAsync(localDispatcher).ConfigureAwait(false);

        localProcess?.Dispose();
        localCts?.Dispose();

        lock (stateLock)
        {
            state = TerminalSessionState.Disposed;
        }

        diagnostics.RecordEvent(DiagnosticCategory, "pipe.disposed", DiagnosticSeverity.Info, scopeId: TerminalId);
    }

    private static async ValueTask EnqueueWriteAsync(
        Channel<ReadOnlyMemory<byte>> channel,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellation)
    {
        try
        {
            await channel.Writer.WriteAsync(payload, cancellation).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
        }
    }

    private async Task PumpStreamAsync(
        Stream stream,
        Channel<ReadOnlyMemory<byte>> outChannel,
        CancellationToken shutdownToken)
    {
        var buffer = new byte[ReadBufferSize];
        try
        {
            while (!shutdownToken.IsCancellationRequested)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), shutdownToken).ConfigureAwait(false);
                if (read <= 0)
                    break;

                var chunk = NormalizeOutputChunk(buffer, read);
                await outChannel.Writer.WriteAsync(chunk, shutdownToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            diagnostics.RecordException(DiagnosticCategory, "pipe.read.exception", ex, scopeId: TerminalId);
        }
    }

    private async Task RunOutputDispatcherAsync(Channel<ReadOnlyMemory<byte>> outChannel)
    {
        try
        {
            await foreach (var chunk in outChannel.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
            {
                var handler = OutputReceived;
                if (handler is null)
                    continue;

                try
                {
                    handler(chunk);
                }
                catch (Exception ex)
                {
                    diagnostics.RecordException(DiagnosticCategory, "pipe.output.subscriber", ex, scopeId: TerminalId);
                }
            }
        }
        catch (Exception ex)
        {
            diagnostics.RecordException(DiagnosticCategory, "pipe.output.dispatcher", ex, scopeId: TerminalId);
        }
    }

    private async Task RunWriteLoopAsync(
        Stream stdinStream,
        Channel<ReadOnlyMemory<byte>> inChannel,
        CancellationToken shutdownToken)
    {
        try
        {
            await foreach (var payload in inChannel.Reader.ReadAllAsync(shutdownToken).ConfigureAwait(false))
            {
                await stdinStream.WriteAsync(payload, shutdownToken).ConfigureAwait(false);
                await stdinStream.FlushAsync(shutdownToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            diagnostics.RecordException(DiagnosticCategory, "pipe.write.exception", ex, scopeId: TerminalId);
        }
    }

    private async Task RunMonitorAsync(
        Process proc,
        Channel<ReadOnlyMemory<byte>> outChannel,
        Task stdoutReader,
        Task stderrReader,
        Task dispatcher)
    {
        var resolvedExitCode = -1;
        try
        {
            await proc.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            resolvedExitCode = proc.ExitCode;
        }
        catch (Exception ex)
        {
            diagnostics.RecordException(DiagnosticCategory, "pipe.monitor.exception", ex, scopeId: TerminalId);
        }
        finally
        {
            inputChannel?.Writer.TryComplete();
        }

        await AwaitQuietlyAsync(stdoutReader).ConfigureAwait(false);
        await AwaitQuietlyAsync(stderrReader).ConfigureAwait(false);
        outChannel.Writer.TryComplete();
        await AwaitQuietlyAsync(dispatcher).ConfigureAwait(false);

        lock (stateLock)
        {
            exitCode = resolvedExitCode;
            if (state == TerminalSessionState.Running)
                state = TerminalSessionState.Exited;
        }

        diagnostics.RecordEvent(
            DiagnosticCategory,
            "pipe.exited",
            DiagnosticSeverity.Info,
            scopeId: TerminalId,
            count: resolvedExitCode);

        if (Interlocked.Exchange(ref exitedEventRaised, 1) == 0)
        {
            var handler = Exited;
            if (handler is not null)
            {
                try
                {
                    handler(resolvedExitCode);
                }
                catch (Exception ex)
                {
                    diagnostics.RecordException(DiagnosticCategory, "pipe.exited.subscriber", ex, scopeId: TerminalId);
                }
            }
        }
    }

    private static void TryKillProcessTree(Process proc)
    {
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
        }
        catch (NotSupportedException)
        {
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }

    private static byte[] NormalizeOutputChunk(byte[] buffer, int count)
    {
        var raw = new byte[count];
        Buffer.BlockCopy(buffer, 0, raw, 0, count);
        if (!OperatingSystem.IsWindows() || Utf8.IsValid(raw))
            return raw;

        // Windows non-PTY fallback processes (e.g. cmd.exe on localized Windows) often emit OEM code page bytes (e.g. CP936 GBK).
        // Transcode via native kernel32 MultiByteToWideChar(CP_OEMCP) so UTF-8 VT renderers display crisp localized text (100% Native AOT safe).
        try
        {
            const uint CpOemCp = 1;
            int wideLen = MultiByteToWideChar(CpOemCp, 0, raw, raw.Length, null, 0);
            if (wideLen > 0)
            {
                var wide = new char[wideLen];
                int written = MultiByteToWideChar(CpOemCp, 0, raw, raw.Length, wide, wide.Length);
                if (written > 0)
                    return Encoding.UTF8.GetBytes(wide, 0, written);
            }
        }
        catch
        {
        }

        return raw;
    }

    [DllImport("kernel32.dll", SetLastError = false)]
    private static extern int MultiByteToWideChar(
        uint codePage,
        uint dwFlags,
        [In] byte[] lpMultiByteStr,
        int cbMultiByte,
        [Out] char[]? lpWideCharStr,
        int cchWideChar);

    private static async Task AwaitQuietlyAsync(Task? task)
    {
        if (task is null)
            return;

        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }
}

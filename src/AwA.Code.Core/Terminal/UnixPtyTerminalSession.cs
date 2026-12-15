using System.Runtime.InteropServices;
using System.Threading.Channels;
using AwA.Code.Core.Foundation;

namespace AwA.Code.Core.Terminal;

/// <summary>
/// Real OS kernel PTY terminal session for macOS and Linux built on <c>openpty</c> + <c>posix_spawn</c>
/// (never calling <c>fork()</c> / <c>forkpty()</c> inside the multithreaded .NET host process).
/// Provides bounded backpressure output delivery, a single serialized write channel, safe <c>TIOCSWINSZ</c>
/// resizing, and race-free process-group teardown with zero zombie or orphan residue.
/// </summary>
public sealed class UnixPtyTerminalSession : ITerminalSession
{
    public const string DiagnosticCategory = "terminal";

    private const int ReadBufferSize = 4096;
    private const int PostExitDrainIdleTimeoutMs = 250;

    private readonly ValidatedTerminalLaunchConfig config;
    private readonly IDiagnosticSink diagnostics;
    private readonly Lock stateLock = new();
    private readonly Lock fdLock = new();
    private readonly Lock processSignalLock = new();

    private readonly TaskCompletionSource<int> processReapedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private TerminalSessionState state = TerminalSessionState.Created;
    private int columns;
    private int rows;
    private int? processId;
    private int? exitCode;

    private int masterFd = -1;
    private int slaveFd = -1;
    private int wakeReadFd = -1;
    private int wakeWriteFd = -1;
    private int childPid = -1;
    private bool processReaped;
    private bool fdsClosed;

    private int childExitedFlag;
    private int exitedEventRaised;
    private int disposeStarted;

    private Channel<ReadOnlyMemory<byte>>? inputChannel;
    private Channel<ReadOnlyMemory<byte>>? outputChannel;
    private CancellationTokenSource? shutdownCts;

    private Task? readerTask;
    private Task? outputDispatcherTask;
    private Task? writerTask;
    private Task? monitorTask;

    public UnixPtyTerminalSession(TerminalSessionOptions options, IDiagnosticSink? diagnostics = null)
    {
        if (!UnixPtyNative.IsSupportedUnix)
            throw new PlatformNotSupportedException("UnixPtyTerminalSession is only supported on macOS and Linux.");

        config = TerminalShellResolver.ValidateAndNormalize(options);
        this.diagnostics = diagnostics ?? NullDiagnosticSink.Instance;
        columns = config.InitialColumns;
        rows = config.InitialRows;
    }

    public string TerminalId => config.TerminalId;

    public string Title => config.Title;

    public string WorkingDirectory => config.WorkingDirectory;

    public bool IsPty => true;

    public int Columns
    {
        get
        {
            lock (fdLock)
                return columns;
        }
    }

    public int Rows
    {
        get
        {
            lock (fdLock)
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

        int initialCols;
        int initialRows;
        lock (stateLock)
        {
            if (state == TerminalSessionState.Disposed)
                throw new ObjectDisposedException(nameof(UnixPtyTerminalSession));
            if (state != TerminalSessionState.Created)
                throw new InvalidOperationException($"Cannot start terminal session from state '{state}'.");

            lock (fdLock)
            {
                initialCols = columns;
                initialRows = rows;
            }
        }

        var localMasterFd = -1;
        var localSlaveFd = -1;
        var localWakeReadFd = -1;
        var localWakeWriteFd = -1;

        try
        {
            UnixPtyNative.OpenPty(initialCols, initialRows, out localMasterFd, out localSlaveFd, out var slavePath);
            UnixPtyNative.CreateWakePipe(out localWakeReadFd, out localWakeWriteFd);

            // Keep parent's slaveFd (FD_CLOEXEC) open until RunReadLoop drains buffered output
            // after child exit: on macOS (Darwin XNU), closing the final slave fd invokes
            // ttyclose/ttyflush, which discards unread bytes from t_outq if the child exits
            // before the reader thread has drained masterFd.
            var pid = UnixPtyNative.SpawnProcessInPty(
                config.ShellPath,
                config.Args,
                config.WorkingDirectory,
                config.Environment,
                slavePath,
                localMasterFd,
                localSlaveFd);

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
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.Wait,
            });

            int localMasterFdForLoops;
            int localWakeReadFdForLoops;
            lock (stateLock)
            {
                if (state == TerminalSessionState.Disposed)
                {
                    cts.Dispose();
                    CleanupSpawnedChildBeforeRunning(pid, ref localMasterFd, ref localSlaveFd, ref localWakeReadFd, ref localWakeWriteFd);
                    throw new ObjectDisposedException(nameof(UnixPtyTerminalSession));
                }

                localMasterFdForLoops = localMasterFd;
                localWakeReadFdForLoops = localWakeReadFd;

                lock (fdLock)
                {
                    masterFd = localMasterFd;
                    slaveFd = localSlaveFd;
                    wakeReadFd = localWakeReadFd;
                    wakeWriteFd = localWakeWriteFd;
                    fdsClosed = false;
                }

                lock (processSignalLock)
                {
                    childPid = pid;
                    processReaped = false;
                }

                shutdownCts = cts;
                inputChannel = inChannel;
                outputChannel = outChannel;
                processId = pid;
                state = TerminalSessionState.Running;

                localMasterFd = -1;
                localSlaveFd = -1;
                localWakeReadFd = -1;
                localWakeWriteFd = -1;
            }

            var localDispatcher = Task.Run(() => RunOutputDispatcherAsync(outChannel));
            var localReader = Task.Factory.StartNew(
                () => RunReadLoop(localMasterFdForLoops, localWakeReadFdForLoops, outChannel, cts.Token),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            var localWriter = Task.Factory.StartNew(
                () => RunWriteLoop(localMasterFdForLoops, localWakeReadFdForLoops, inChannel, cts.Token),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            var localMonitor = Task.Factory.StartNew(
                () => RunProcessMonitorLoop(pid, localReader, localDispatcher),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);

            lock (stateLock)
            {
                outputDispatcherTask = localDispatcher;
                readerTask = localReader;
                writerTask = localWriter;
                monitorTask = localMonitor;
            }

            diagnostics.RecordEvent(
                DiagnosticCategory,
                "pty.started",
                DiagnosticSeverity.Info,
                scopeId: TerminalId,
                count: initialCols * initialRows);

            return Task.CompletedTask;
        }
        catch (Exception ex) when (ex is not ObjectDisposedException)
        {
            UnixPtyNative.CloseSafe(ref localSlaveFd);
            UnixPtyNative.CloseSafe(ref localMasterFd);
            UnixPtyNative.CloseSafe(ref localWakeReadFd);
            UnixPtyNative.CloseSafe(ref localWakeWriteFd);

            lock (stateLock)
            {
                if (state == TerminalSessionState.Created)
                    state = TerminalSessionState.Faulted;
            }

            diagnostics.RecordException(DiagnosticCategory, "pty.start.failed", ex, scopeId: TerminalId);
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
                    throw new ObjectDisposedException(nameof(UnixPtyTerminalSession));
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

        // Defensive copy so pooled or mutated caller buffers cannot corrupt queued writes.
        var ownedCopy = data.ToArray();
        return EnqueueWriteAsync(channel, ownedCopy, cancellation);
    }

    public void Resize(int columns, int rows)
    {
        // Ignore hidden/collapsed panel dimensions (<= 0) and never write zero cols/rows to the PTY.
        if (columns <= 0 || rows <= 0)
            return;

        var clampedCols = TerminalSessionOptions.ClampColumns(columns);
        var clampedRows = TerminalSessionOptions.ClampRows(rows);

        int? ioctlErr = null;
        lock (fdLock)
        {
            if (fdsClosed)
                return;

            var currentState = State;
            if (currentState is TerminalSessionState.Exited or TerminalSessionState.Faulted or TerminalSessionState.Disposed)
                return;

            if (this.columns == clampedCols && this.rows == clampedRows)
                return;

            this.columns = clampedCols;
            this.rows = clampedRows;

            if (currentState == TerminalSessionState.Running && masterFd >= 0)
            {
                var err = UnixPtyNative.SetWindowSize(masterFd, clampedCols, clampedRows);
                if (err != 0 && err != UnixPtyNative.EBADF && err != UnixPtyNative.EIO)
                    ioctlErr = err;
            }
        }

        if (ioctlErr.HasValue)
        {
            diagnostics.RecordEvent(
                DiagnosticCategory,
                "pty.resize.failed",
                DiagnosticSeverity.Warning,
                scopeId: TerminalId,
                errorKind: $"errno:{ioctlErr.Value}");
        }
    }

    public async Task KillAsync(CancellationToken cancellation = default)
    {
        Task? localMonitor;
        int pid;
        lock (stateLock)
        {
            if (state == TerminalSessionState.Created || state == TerminalSessionState.Faulted)
                return;

            localMonitor = monitorTask;
            pid = childPid;
        }

        if (pid <= 0)
            return;

        inputChannel?.Writer.TryComplete();
        await TerminateAndReapChildAsync(pid, cancellation).ConfigureAwait(false);

        if (localMonitor is not null)
        {
            try
            {
                await localMonitor.WaitAsync(cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                diagnostics.RecordException(DiagnosticCategory, "pty.kill.monitor", ex, scopeId: TerminalId);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposeStarted, 1) != 0)
            return;

        Task? localReader;
        Task? localWriter;
        Task? localDispatcher;
        Task? localMonitor;
        CancellationTokenSource? localCts;
        int pid;

        lock (stateLock)
        {
            localReader = readerTask;
            localWriter = writerTask;
            localDispatcher = outputDispatcherTask;
            localMonitor = monitorTask;
            localCts = shutdownCts;
            pid = childPid;
        }

        // Complete input queue and wake background loops without closing fds yet so no thread can hit a recycled fd.
        inputChannel?.Writer.TryComplete();

        if (pid > 0)
        {
            await TerminateAndReapChildAsync(pid, CancellationToken.None).ConfigureAwait(false);
        }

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

        SignalWakePipe();

        await AwaitQuietlyAsync(localWriter).ConfigureAwait(false);
        await AwaitQuietlyAsync(localReader).ConfigureAwait(false);
        await AwaitQuietlyAsync(localDispatcher).ConfigureAwait(false);
        await AwaitQuietlyAsync(localMonitor).ConfigureAwait(false);

        lock (fdLock)
        {
            fdsClosed = true;
            UnixPtyNative.CloseSafe(ref slaveFd);
            UnixPtyNative.CloseSafe(ref masterFd);
            UnixPtyNative.CloseSafe(ref wakeReadFd);
            UnixPtyNative.CloseSafe(ref wakeWriteFd);
        }

        localCts?.Dispose();

        lock (stateLock)
        {
            state = TerminalSessionState.Disposed;
        }

        diagnostics.RecordEvent(DiagnosticCategory, "pty.disposed", DiagnosticSeverity.Info, scopeId: TerminalId);
    }

    private async ValueTask EnqueueWriteAsync(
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
            // Session exited concurrently while write was enqueued.
        }
    }

    private enum DrainResult
    {
        WouldBlock = 0,
        EndOfStream = 1,
        Cancelled = 2,
    }

    private void RunReadLoop(
        int localMaster,
        int localWakeRead,
        Channel<ReadOnlyMemory<byte>> outChannel,
        CancellationToken shutdownToken)
    {
        var buffer = new byte[ReadBufferSize];
        var pollFds = new UnixPtyNative.PollFd[2];
        var slaveReleasedAfterExit = false;

        try
        {
            // Proactively drain any bytes already buffered in the kernel PTY before entering poll(),
            // covering short-lived commands that wrote output before this thread was scheduled.
            var initialDrain = DrainMasterAvailableBytes(localMaster, buffer, outChannel, shutdownToken, out _);
            if (initialDrain != DrainResult.WouldBlock)
                return;

            while (!shutdownToken.IsCancellationRequested)
            {
                var childExited = Volatile.Read(ref childExitedFlag) != 0;
                if (childExited && !slaveReleasedAfterExit)
                {
                    // Drain all kernel-buffered output BEFORE releasing parent's slave fd reference:
                    // on macOS (Darwin XNU), closing the final slave fd triggers ttyclose/ttyflush
                    // which discards unread bytes from t_outq.
                    var preCloseDrain = DrainMasterAvailableBytes(localMaster, buffer, outChannel, shutdownToken, out _);
                    CloseSlaveFd();
                    slaveReleasedAfterExit = true;

                    if (preCloseDrain != DrainResult.WouldBlock)
                        break;

                    // Drain once more after releasing slave fd so immediate EOF/EIO completes without waiting for poll timeout.
                    var postCloseDrain = DrainMasterAvailableBytes(localMaster, buffer, outChannel, shutdownToken, out _);
                    if (postCloseDrain != DrainResult.WouldBlock)
                        break;
                }

                var timeoutMs = childExited ? PostExitDrainIdleTimeoutMs : -1;

                pollFds[0] = new UnixPtyNative.PollFd { Fd = localMaster, Events = UnixPtyNative.POLLIN, Revents = 0 };
                pollFds[1] = new UnixPtyNative.PollFd { Fd = localWakeRead, Events = UnixPtyNative.POLLIN, Revents = 0 };

                var pr = UnixPtyNative.Poll(pollFds, 2, timeoutMs, out var pollErr);
                if (pr < 0)
                {
                    if (pollErr == UnixPtyNative.EINTR)
                        continue;
                    _ = DrainMasterAvailableBytes(localMaster, buffer, outChannel, shutdownToken, out _);
                    break;
                }

                if (pr == 0)
                {
                    // Always drain non-blocking before exiting on post-exit idle timeout in case
                    // Darwin poll() did not report POLLIN after slave hangup.
                    var timeoutDrain = DrainMasterAvailableBytes(localMaster, buffer, outChannel, shutdownToken, out var readAny);
                    if (timeoutDrain != DrainResult.WouldBlock)
                        break;

                    if (readAny)
                        continue;

                    if (Volatile.Read(ref childExitedFlag) != 0 && slaveReleasedAfterExit)
                        break;

                    continue;
                }

                var wakeTriggered = (pollFds[1].Revents & UnixPtyNative.POLLIN) != 0;
                if (wakeTriggered)
                {
                    // Never drain the wake pipe during shutdown so any concurrent writer poll stays woken.
                    if (shutdownToken.IsCancellationRequested)
                        break;
                    UnixPtyNative.DrainWakePipe(localWakeRead);
                }

                var masterRevents = pollFds[0].Revents;
                if ((masterRevents & UnixPtyNative.POLLNVAL) != 0)
                    break;

                if (wakeTriggered ||
                    (masterRevents & (UnixPtyNative.POLLIN | UnixPtyNative.POLLHUP | UnixPtyNative.POLLERR)) != 0)
                {
                    var drainResult = DrainMasterAvailableBytes(localMaster, buffer, outChannel, shutdownToken, out _);
                    if (drainResult != DrainResult.WouldBlock)
                        break;

                    if ((masterRevents & UnixPtyNative.POLLHUP) != 0 &&
                        Volatile.Read(ref childExitedFlag) != 0 &&
                        slaveReleasedAfterExit)
                    {
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            diagnostics.RecordException(DiagnosticCategory, "pty.read.exception", ex, scopeId: TerminalId);
        }
        finally
        {
            CloseSlaveFd();
            outChannel.Writer.TryComplete();
        }
    }

    private DrainResult DrainMasterAvailableBytes(
        int localMaster,
        byte[] buffer,
        Channel<ReadOnlyMemory<byte>> outChannel,
        CancellationToken shutdownToken,
        out bool readAnyBytes)
    {
        readAnyBytes = false;
        while (!shutdownToken.IsCancellationRequested)
        {
            var bytesRead = UnixPtyNative.Read(localMaster, buffer, buffer.Length, out var readErr);
            if (bytesRead > 0)
            {
                readAnyBytes = true;
                var count = checked((int)bytesRead);
                var chunk = new byte[count];
                Buffer.BlockCopy(buffer, 0, chunk, 0, count);

                if (!WriteOutputWithBackpressure(outChannel, chunk, shutdownToken))
                    return DrainResult.Cancelled;

                continue;
            }

            if (bytesRead == 0)
                return DrainResult.EndOfStream;

            if (readErr == UnixPtyNative.EINTR)
                continue;

            if (readErr == UnixPtyNative.EAGAIN)
                return DrainResult.WouldBlock;

            if (readErr == UnixPtyNative.EIO || readErr == UnixPtyNative.EBADF)
                return DrainResult.EndOfStream;

            diagnostics.RecordEvent(
                DiagnosticCategory,
                "pty.read.error",
                DiagnosticSeverity.Warning,
                scopeId: TerminalId,
                errorKind: $"errno:{readErr}");
            return DrainResult.EndOfStream;
        }

        return DrainResult.Cancelled;
    }

    private void CloseSlaveFd()
    {
        lock (fdLock)
        {
            UnixPtyNative.CloseSafe(ref slaveFd);
        }
    }

    private static bool WriteOutputWithBackpressure(
        Channel<ReadOnlyMemory<byte>> outChannel,
        byte[] chunk,
        CancellationToken shutdownToken)
    {
        if (outChannel.Writer.TryWrite(chunk))
            return true;

        try
        {
            outChannel.Writer.WriteAsync(chunk, shutdownToken).AsTask().GetAwaiter().GetResult();
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (ChannelClosedException)
        {
            return false;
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
                    diagnostics.RecordException(DiagnosticCategory, "pty.output.subscriber", ex, scopeId: TerminalId);
                }
            }
        }
        catch (Exception ex)
        {
            diagnostics.RecordException(DiagnosticCategory, "pty.output.dispatcher", ex, scopeId: TerminalId);
        }
    }

    private void RunWriteLoop(
        int localMaster,
        int localWakeRead,
        Channel<ReadOnlyMemory<byte>> inChannel,
        CancellationToken shutdownToken)
    {
        var pollFds = new UnixPtyNative.PollFd[2];

        try
        {
            var reader = inChannel.Reader;
            while (!shutdownToken.IsCancellationRequested)
            {
                if (!reader.WaitToReadAsync(shutdownToken).AsTask().GetAwaiter().GetResult())
                    break;

                while (reader.TryRead(out var payload))
                {
                    if (shutdownToken.IsCancellationRequested)
                        return;

                    byte[] bytes;
                    int baseOffset;
                    int length;
                    if (MemoryMarshal.TryGetArray(payload, out var segment) && segment.Array is not null)
                    {
                        bytes = segment.Array;
                        baseOffset = segment.Offset;
                        length = segment.Count;
                    }
                    else
                    {
                        bytes = payload.ToArray();
                        baseOffset = 0;
                        length = bytes.Length;
                    }

                    var offset = 0;
                    while (offset < length && !shutdownToken.IsCancellationRequested)
                    {
                        var written = UnixPtyNative.Write(localMaster, bytes, baseOffset + offset, length - offset, out var writeErr);
                        if (written > 0)
                        {
                            offset += checked((int)written);
                            continue;
                        }

                        if (written < 0 && writeErr == UnixPtyNative.EINTR)
                            continue;

                        if (written < 0 && writeErr == UnixPtyNative.EAGAIN)
                        {
                            pollFds[0] = new UnixPtyNative.PollFd { Fd = localMaster, Events = UnixPtyNative.POLLOUT, Revents = 0 };
                            pollFds[1] = new UnixPtyNative.PollFd { Fd = localWakeRead, Events = UnixPtyNative.POLLIN, Revents = 0 };
                            var pr = UnixPtyNative.Poll(pollFds, 2, -1, out var pollErr);
                            if (pr < 0)
                            {
                                if (pollErr == UnixPtyNative.EINTR)
                                    continue;
                                return;
                            }

                            if ((pollFds[1].Revents & UnixPtyNative.POLLIN) != 0)
                            {
                                if (shutdownToken.IsCancellationRequested)
                                    return;
                                UnixPtyNative.DrainWakePipe(localWakeRead);
                            }

                            if ((pollFds[0].Revents & (UnixPtyNative.POLLERR | UnixPtyNative.POLLHUP | UnixPtyNative.POLLNVAL)) != 0)
                                return;

                            continue;
                        }

                        if (writeErr is UnixPtyNative.EIO or UnixPtyNative.EBADF or UnixPtyNative.EPIPE)
                            return;

                        diagnostics.RecordEvent(
                            DiagnosticCategory,
                            "pty.write.error",
                            DiagnosticSeverity.Warning,
                            scopeId: TerminalId,
                            errorKind: $"errno:{writeErr}");
                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            diagnostics.RecordException(DiagnosticCategory, "pty.write.exception", ex, scopeId: TerminalId);
        }
    }

    private void RunProcessMonitorLoop(int pid, Task localReaderTask, Task localDispatcherTask)
    {
        var resolvedExitCode = -1;
        try
        {
            // Block in kernel until the child exits without releasing its PID (WNOWAIT),
            // eliminating any PID-reuse window with concurrent KillAsync calls.
            _ = UnixPtyNative.WaitForExitNoReap(pid, out _);

            int waitStatus = 0;
            int reapedPid;
            lock (processSignalLock)
            {
                processReaped = true;
                reapedPid = UnixPtyNative.WaitPid(pid, out waitStatus, UnixPtyNative.WNOHANG, out var err);
                if (reapedPid == 0)
                {
                    reapedPid = UnixPtyNative.WaitPid(pid, out waitStatus, 0, out _);
                }
                else if (reapedPid < 0 && err != UnixPtyNative.ECHILD)
                {
                    diagnostics.RecordEvent(
                        DiagnosticCategory,
                        "pty.waitpid.error",
                        DiagnosticSeverity.Warning,
                        scopeId: TerminalId,
                        errorKind: $"errno:{err}");
                }
            }

            if (reapedPid == pid)
                resolvedExitCode = UnixPtyNative.DecodeExitCode(waitStatus);
        }
        catch (Exception ex)
        {
            diagnostics.RecordException(DiagnosticCategory, "pty.monitor.exception", ex, scopeId: TerminalId);
        }
        finally
        {
            Volatile.Write(ref childExitedFlag, 1);
            inputChannel?.Writer.TryComplete();
            SignalWakePipe();
            processReapedTcs.TrySetResult(resolvedExitCode);
        }

        // Wait for buffered PTY output to drain and deliver before firing Exited.
        try
        {
            localReaderTask.GetAwaiter().GetResult();
        }
        catch (Exception)
        {
        }

        try
        {
            localDispatcherTask.GetAwaiter().GetResult();
        }
        catch (Exception)
        {
        }

        lock (stateLock)
        {
            exitCode = resolvedExitCode;
            if (state == TerminalSessionState.Running)
                state = TerminalSessionState.Exited;
        }

        diagnostics.RecordEvent(
            DiagnosticCategory,
            "pty.exited",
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
                    diagnostics.RecordException(DiagnosticCategory, "pty.exited.subscriber", ex, scopeId: TerminalId);
                }
            }
        }
    }

    private async Task TerminateAndReapChildAsync(int pid, CancellationToken cancellation)
    {
        if (processReapedTcs.Task.IsCompleted)
            return;

        SignalSessionProcessGroups(pid, UnixPtyNative.SIGHUP, UnixPtyNative.SIGTERM);

        if (config.GracefulShutdownTimeout > TimeSpan.Zero)
        {
            try
            {
                await processReapedTcs.Task.WaitAsync(config.GracefulShutdownTimeout, cancellation).ConfigureAwait(false);
                return;
            }
            catch (TimeoutException)
            {
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                // Still escalate to SIGKILL if caller cancelled a kill wait? No, honor caller cancellation on KillAsync.
                throw;
            }
        }

        if (!processReapedTcs.Task.IsCompleted)
        {
            SignalSessionProcessGroups(pid, UnixPtyNative.SIGKILL);
            await processReapedTcs.Task.WaitAsync(cancellation).ConfigureAwait(false);
        }
    }

    private void SignalSessionProcessGroups(int pid, params int[] signals)
    {
        int fgPgrp = -1;
        lock (fdLock)
        {
            if (!fdsClosed && masterFd >= 0)
            {
                var candidate = UnixPtyNative.TryGetForegroundProcessGroup(masterFd);
                // Verify the foreground process group actually belongs to our PTY session (sid == pid)
                // so we can never signal an unrelated process group.
                if (candidate > 0 && candidate != pid && UnixPtyNative.TryGetSessionId(candidate) == pid)
                    fgPgrp = candidate;
            }
        }

        lock (processSignalLock)
        {
            if (processReaped)
                return;

            foreach (var signal in signals)
            {
                if (fgPgrp > 0)
                    _ = UnixPtyNative.Kill(-fgPgrp, signal, out _);

                _ = UnixPtyNative.Kill(-pid, signal, out _);
                _ = UnixPtyNative.Kill(pid, signal, out _);
            }
        }
    }

    private void SignalWakePipe()
    {
        lock (fdLock)
        {
            if (!fdsClosed && wakeWriteFd >= 0)
                UnixPtyNative.WriteWakeByte(wakeWriteFd);
        }
    }

    private static void CleanupSpawnedChildBeforeRunning(
        int pid,
        ref int localMasterFd,
        ref int localSlaveFd,
        ref int localWakeReadFd,
        ref int localWakeWriteFd)
    {
        _ = UnixPtyNative.Kill(-pid, UnixPtyNative.SIGKILL, out _);
        _ = UnixPtyNative.Kill(pid, UnixPtyNative.SIGKILL, out _);
        _ = UnixPtyNative.WaitPid(pid, out _, 0, out _);
        UnixPtyNative.CloseSafe(ref localSlaveFd);
        UnixPtyNative.CloseSafe(ref localMasterFd);
        UnixPtyNative.CloseSafe(ref localWakeReadFd);
        UnixPtyNative.CloseSafe(ref localWakeWriteFd);
    }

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

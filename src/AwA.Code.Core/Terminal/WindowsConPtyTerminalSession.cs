using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using AwA.Code.Core.Foundation;
using Microsoft.Win32.SafeHandles;

namespace AwA.Code.Core.Terminal;

/// <summary>
/// Real OS kernel PTY terminal session for Windows 10 (1809+) and Windows 11 built on Windows ConPTY
/// (<c>CreatePseudoConsole</c>, <c>ResizePseudoConsole</c>, <c>ClosePseudoConsole</c>, and
/// <c>CreateProcessW</c> with <c>PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE</c>).
/// 100% reflection-free, Native AOT compatible, and requires no <c>unsafe</c> blocks.
/// </summary>
public sealed class WindowsConPtyTerminalSession : ITerminalSession
{
    public const string DiagnosticCategory = "terminal";

    private const int ReadBufferSize = 4096;
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint CreateNewConsole = 0x00000010;
    private const uint InfiniteWait = 0xFFFFFFFF;
    private static readonly IntPtr ProcThreadAttributePseudoConsole = new(0x00020016);
    private static readonly Lazy<bool> ConPtySupported = new(DetectConPtySupport);

    private readonly ValidatedTerminalLaunchConfig config;
    private readonly IDiagnosticSink diagnostics;
    private readonly Lock stateLock = new();
    private readonly Lock ptyLock = new();

    private TerminalSessionState state = TerminalSessionState.Created;
    private int columns;
    private int rows;
    private int? processId;
    private int? exitCode;

    private IntPtr pseudoConsole = IntPtr.Zero;
    private IntPtr processHandle = IntPtr.Zero;
    private SafeFileHandle? inputWriteHandle;
    private SafeFileHandle? outputReadHandle;
    private FileStream? inputStream;
    private FileStream? outputStream;

    private int pseudoConsoleClosed;
    private int exitedEventRaised;
    private int disposeStarted;

    private Channel<ReadOnlyMemory<byte>>? inputChannel;
    private Channel<ReadOnlyMemory<byte>>? outputChannel;
    private CancellationTokenSource? shutdownCts;

    private Task? readerTask;
    private Task? outputDispatcherTask;
    private Task? writerTask;
    private Task? monitorTask;

    public static bool IsSupported => ConPtySupported.Value;

    public WindowsConPtyTerminalSession(TerminalSessionOptions options, IDiagnosticSink? diagnostics = null)
    {
        if (!IsSupported)
            throw new PlatformNotSupportedException("Windows ConPTY (CreatePseudoConsole) is not supported on this platform.");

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
            lock (ptyLock)
                return columns;
        }
    }

    public int Rows
    {
        get
        {
            lock (ptyLock)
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
                throw new ObjectDisposedException(nameof(WindowsConPtyTerminalSession));
            if (state != TerminalSessionState.Created)
                throw new InvalidOperationException($"Cannot start terminal session from state '{state}'.");
        }

        IntPtr ptyInRead = IntPtr.Zero;
        IntPtr ptyInWrite = IntPtr.Zero;
        IntPtr ptyOutRead = IntPtr.Zero;
        IntPtr ptyOutWrite = IntPtr.Zero;
        IntPtr hPc = IntPtr.Zero;
        IntPtr attrList = IntPtr.Zero;
        bool attrListInitialized = false;
        IntPtr hProcess = IntPtr.Zero;
        IntPtr hThread = IntPtr.Zero;
        GCHandle envPin = default;

        try
        {
            if (!CreatePipe(out ptyInRead, out ptyInWrite, IntPtr.Zero, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreatePipe (ConPTY input) failed.");

            if (!CreatePipe(out ptyOutRead, out ptyOutWrite, IntPtr.Zero, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreatePipe (ConPTY output) failed.");

            var size = new COORD
            {
                X = (short)Math.Clamp(columns, 1, short.MaxValue),
                Y = (short)Math.Clamp(rows, 1, short.MaxValue),
            };

            int hr = CreatePseudoConsole(size, ptyInRead, ptyOutWrite, 0, out hPc);
            if (hr != 0 || hPc == IntPtr.Zero)
                throw new Win32Exception(hr, $"CreatePseudoConsole failed (HRESULT 0x{hr:X8}).");

            nuint attrListSize = 0;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attrListSize);
            if (attrListSize == 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "InitializeProcThreadAttributeList size query failed.");

            attrList = Marshal.AllocHGlobal((nint)attrListSize);
            if (!InitializeProcThreadAttributeList(attrList, 1, 0, ref attrListSize))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "InitializeProcThreadAttributeList failed.");
            attrListInitialized = true;

            // MSDN ConPTY requirement: pass hPC directly as lpValue (NOT a pointer to hPC).
            if (!UpdateProcThreadAttribute(
                    attrList,
                    0,
                    ProcThreadAttributePseudoConsole,
                    hPc,
                    (nuint)IntPtr.Size,
                    IntPtr.Zero,
                    IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "UpdateProcThreadAttribute (PSEUDOCONSOLE) failed.");
            }

            var startupInfo = new STARTUPINFOEXW
            {
                StartupInfo = new STARTUPINFOW
                {
                    cb = Unsafe.SizeOf<STARTUPINFOEXW>(),
                },
                lpAttributeList = attrList,
            };

            var commandLineChars = BuildCommandLine(config.ShellPath, config.Args);
            var envBlockChars = BuildUnicodeEnvironmentBlock(config.Environment);
            envPin = GCHandle.Alloc(envBlockChars, GCHandleType.Pinned);

            if (!CreateProcessW(
                    lpApplicationName: null,
                    lpCommandLine: commandLineChars,
                    lpProcessAttributes: IntPtr.Zero,
                    lpThreadAttributes: IntPtr.Zero,
                    bInheritHandles: false,
                    // Initialize standard handles from the supplied pseudoconsole even when
                // our launcher (for example, testhost) has redirected stdin/stdout.
                dwCreationFlags: ExtendedStartupInfoPresent | CreateUnicodeEnvironment | CreateNewConsole,
                    lpEnvironment: envPin.AddrOfPinnedObject(),
                    lpCurrentDirectory: config.WorkingDirectory,
                    lpStartupInfo: ref startupInfo,
                    lpProcessInformation: out var procInfo))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"CreateProcessW failed for '{config.ShellPath}'.");
            }

            hProcess = procInfo.hProcess;
            hThread = procInfo.hThread;
            int childPid = procInfo.dwProcessId;

            if (hThread != IntPtr.Zero)
            {
                CloseHandle(hThread);
                hThread = IntPtr.Zero;
            }

            // Close the ConPTY-owned pipe ends in the parent immediately after spawn so closing hPC triggers clean EOF.
            CloseHandleIfValid(ref ptyInRead);
            CloseHandleIfValid(ref ptyOutWrite);

            var safeInWrite = new SafeFileHandle(ptyInWrite, ownsHandle: true);
            ptyInWrite = IntPtr.Zero;
            var safeOutRead = new SafeFileHandle(ptyOutRead, ownsHandle: true);
            ptyOutRead = IntPtr.Zero;

            var inFs = new FileStream(safeInWrite, FileAccess.Write, ReadBufferSize, isAsync: false);
            var outFs = new FileStream(safeOutRead, FileAccess.Read, ReadBufferSize, isAsync: false);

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
                    inFs.Dispose();
                    outFs.Dispose();
                    TryTerminateProcessTree(childPid, hProcess);
                    ClosePseudoConsole(hPc);
                    CloseHandle(hProcess);
                    throw new ObjectDisposedException(nameof(WindowsConPtyTerminalSession));
                }

                lock (ptyLock)
                {
                    pseudoConsole = hPc;
                    hPc = IntPtr.Zero;
                }

                processHandle = hProcess;
                hProcess = IntPtr.Zero;
                inputWriteHandle = safeInWrite;
                outputReadHandle = safeOutRead;
                inputStream = inFs;
                outputStream = outFs;
                shutdownCts = cts;
                inputChannel = inChannel;
                outputChannel = outChannel;
                processId = childPid;
                state = TerminalSessionState.Running;
            }

            var localDispatcher = Task.Run(() => RunOutputDispatcherAsync(outChannel));
            var localReader = Task.Factory.StartNew(
                () => RunReadLoop(outFs, outChannel),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            var localWriter = Task.Run(() => RunWriteLoopAsync(inFs, inChannel, cts.Token));
            var localMonitor = RunMonitorAsync(processHandle, childPid, outChannel, localReader, localDispatcher);

            lock (stateLock)
            {
                outputDispatcherTask = localDispatcher;
                readerTask = localReader;
                writerTask = localWriter;
                monitorTask = localMonitor;
            }

            diagnostics.RecordEvent(
                DiagnosticCategory,
                "conpty.started",
                DiagnosticSeverity.Info,
                scopeId: TerminalId);

            return Task.CompletedTask;
        }
        catch (Exception ex) when (ex is not ObjectDisposedException)
        {
            if (hThread != IntPtr.Zero) CloseHandle(hThread);
            if (hProcess != IntPtr.Zero)
            {
                TerminateProcess(hProcess, 1);
                CloseHandle(hProcess);
            }
            if (hPc != IntPtr.Zero) ClosePseudoConsole(hPc);
            CloseHandleIfValid(ref ptyInRead);
            CloseHandleIfValid(ref ptyInWrite);
            CloseHandleIfValid(ref ptyOutRead);
            CloseHandleIfValid(ref ptyOutWrite);

            lock (stateLock)
            {
                if (state == TerminalSessionState.Created)
                    state = TerminalSessionState.Faulted;
            }

            diagnostics.RecordException(DiagnosticCategory, "conpty.start.failed", ex, scopeId: TerminalId);
            throw;
        }
        finally
        {
            if (envPin.IsAllocated) envPin.Free();
            if (attrListInitialized) DeleteProcThreadAttributeList(attrList);
            if (attrList != IntPtr.Zero) Marshal.FreeHGlobal(attrList);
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
                    throw new ObjectDisposedException(nameof(WindowsConPtyTerminalSession));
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

        lock (ptyLock)
        {
            if (pseudoConsole == IntPtr.Zero || Volatile.Read(ref pseudoConsoleClosed) != 0)
                return;

            this.columns = clampedCols;
            this.rows = clampedRows;

            var coord = new COORD
            {
                X = (short)Math.Clamp(clampedCols, 1, short.MaxValue),
                Y = (short)Math.Clamp(clampedRows, 1, short.MaxValue),
            };
            _ = ResizePseudoConsole(pseudoConsole, coord);
        }
    }

    public async Task KillAsync(CancellationToken cancellation = default)
    {
        int? pid;
        IntPtr hProc;
        Task? localMonitor;
        lock (stateLock)
        {
            if (state is TerminalSessionState.Created or TerminalSessionState.Faulted)
                return;

            pid = processId;
            hProc = processHandle;
            localMonitor = monitorTask;
        }

        inputChannel?.Writer.TryComplete();
        TryTerminateProcessTree(pid, hProc);
        ClosePseudoConsoleOnce();

        if (localMonitor is not null)
            await localMonitor.WaitAsync(cancellation).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposeStarted, 1) != 0)
            return;

        int? pid;
        IntPtr hProc;
        Task? localWriter;
        Task? localMonitor;
        Task? localReader;
        Task? localDispatcher;
        CancellationTokenSource? localCts;
        FileStream? localInStream;
        FileStream? localOutStream;

        lock (stateLock)
        {
            pid = processId;
            hProc = processHandle;
            localWriter = writerTask;
            localMonitor = monitorTask;
            localReader = readerTask;
            localDispatcher = outputDispatcherTask;
            localCts = shutdownCts;
            localInStream = inputStream;
            localOutStream = outputStream;
        }

        inputChannel?.Writer.TryComplete();
        if (localCts is not null)
        {
            try { await localCts.CancelAsync().ConfigureAwait(false); }
            catch (ObjectDisposedException) { }
        }

        TryTerminateProcessTree(pid, hProc);

        // ClosePseudoConsole while readerTask is still draining ptyOutRead so conhost.exe never deadlocks on a full pipe.
        var closeTask = Task.Run(ClosePseudoConsoleOnce);

        await AwaitQuietlyAsync(localWriter, 2000).ConfigureAwait(false);
        await AwaitQuietlyAsync(closeTask, 2000).ConfigureAwait(false);
        await AwaitQuietlyAsync(localMonitor, 3000).ConfigureAwait(false);
        await AwaitQuietlyAsync(localReader, 1000).ConfigureAwait(false);
        await AwaitQuietlyAsync(localDispatcher, 1000).ConfigureAwait(false);

        try { localInStream?.Dispose(); } catch { }
        try { localOutStream?.Dispose(); } catch { }
        try { inputWriteHandle?.Dispose(); } catch { }
        try { outputReadHandle?.Dispose(); } catch { }
        try { localCts?.Dispose(); } catch { }

        lock (stateLock)
        {
            if (processHandle != IntPtr.Zero)
            {
                CloseHandle(processHandle);
                processHandle = IntPtr.Zero;
            }
            state = TerminalSessionState.Disposed;
        }

        diagnostics.RecordEvent(DiagnosticCategory, "conpty.disposed", DiagnosticSeverity.Info, scopeId: TerminalId);
    }

    private void ClosePseudoConsoleOnce()
    {
        if (Interlocked.Exchange(ref pseudoConsoleClosed, 1) != 0)
            return;

        IntPtr hPc;
        lock (ptyLock)
        {
            hPc = pseudoConsole;
            pseudoConsole = IntPtr.Zero;
        }

        if (hPc != IntPtr.Zero)
        {
            try { ClosePseudoConsole(hPc); }
            catch { }
        }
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

    private void RunReadLoop(FileStream outFs, Channel<ReadOnlyMemory<byte>> outChannel)
    {
        var buffer = new byte[ReadBufferSize];
        try
        {
            while (true)
            {
                int read = outFs.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                    break;

                var chunk = new byte[read];
                Buffer.BlockCopy(buffer, 0, chunk, 0, read);
                if (!outChannel.Writer.TryWrite(chunk))
                    outChannel.Writer.WriteAsync(chunk, CancellationToken.None).AsTask().GetAwaiter().GetResult();
            }
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (ChannelClosedException)
        {
        }
        catch (Exception ex)
        {
            diagnostics.RecordException(DiagnosticCategory, "conpty.read.exception", ex, scopeId: TerminalId);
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
                    diagnostics.RecordException(DiagnosticCategory, "conpty.output.subscriber", ex, scopeId: TerminalId);
                }
            }
        }
        catch (Exception ex)
        {
            diagnostics.RecordException(DiagnosticCategory, "conpty.output.dispatcher", ex, scopeId: TerminalId);
        }
    }

    private async Task RunWriteLoopAsync(
        FileStream inFs,
        Channel<ReadOnlyMemory<byte>> inChannel,
        CancellationToken shutdownToken)
    {
        try
        {
            await foreach (var payload in inChannel.Reader.ReadAllAsync(shutdownToken).ConfigureAwait(false))
            {
                inFs.Write(payload.Span);
                inFs.Flush();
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
            diagnostics.RecordException(DiagnosticCategory, "conpty.write.exception", ex, scopeId: TerminalId);
        }
    }

    private async Task RunMonitorAsync(
        IntPtr hProc,
        int childPid,
        Channel<ReadOnlyMemory<byte>> outChannel,
        Task localReader,
        Task localDispatcher)
    {
        int resolvedExitCode = -1;
        try
        {
            if (hProc != IntPtr.Zero)
            {
                await WaitForProcessExitAsync(hProc).ConfigureAwait(false);
                if (GetExitCodeProcess(hProc, out uint code))
                    resolvedExitCode = unchecked((int)code);
            }
        }
        catch (Exception ex)
        {
            diagnostics.RecordException(DiagnosticCategory, "conpty.monitor.exception", ex, scopeId: TerminalId);
        }
        finally
        {
            inputChannel?.Writer.TryComplete();
            // Closing ConPTY after the child exits signals EOF on ptyOutRead so localReader drains remaining bytes and exits.
            ClosePseudoConsoleOnce();
        }

        await AwaitQuietlyAsync(localReader, 3000).ConfigureAwait(false);
        outChannel.Writer.TryComplete();
        await AwaitQuietlyAsync(localDispatcher, 2000).ConfigureAwait(false);

        lock (stateLock)
        {
            exitCode = resolvedExitCode;
            if (state == TerminalSessionState.Running)
                state = TerminalSessionState.Exited;
        }

        diagnostics.RecordEvent(
            DiagnosticCategory,
            "conpty.exited",
            DiagnosticSeverity.Info,
            scopeId: TerminalId,
            count: resolvedExitCode);

        if (Interlocked.Exchange(ref exitedEventRaised, 1) == 0)
        {
            try
            {
                Exited?.Invoke(resolvedExitCode);
            }
            catch (Exception ex)
            {
                diagnostics.RecordException(DiagnosticCategory, "conpty.exited.subscriber", ex, scopeId: TerminalId);
            }
        }

        _ = childPid;
    }

    private static async Task WaitForProcessExitAsync(IntPtr hProc)
    {
        using var safeWaitHandle = new SafeWaitHandle(hProc, ownsHandle: false);
        if (!safeWaitHandle.IsInvalid && !safeWaitHandle.IsClosed)
        {
            using var waitHandle = new ProcessWaitHandle(safeWaitHandle);
            var exitTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            RegisteredWaitHandle? registered = null;
            try
            {
                registered = ThreadPool.RegisterWaitForSingleObject(
                    waitHandle,
                    static (state, _) => ((TaskCompletionSource<bool>)state!).TrySetResult(true),
                    exitTcs,
                    Timeout.Infinite,
                    executeOnlyOnce: true);

                await exitTcs.Task.ConfigureAwait(false);
                return;
            }
            catch
            {
                // Fall back to a dedicated LongRunning thread if wait registration fails.
            }
            finally
            {
                registered?.Unregister(null);
            }
        }

        await Task.Factory.StartNew(
            () => _ = WaitForSingleObject(hProc, InfiniteWait),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).ConfigureAwait(false);
    }

    private sealed class ProcessWaitHandle : WaitHandle
    {
        public ProcessWaitHandle(SafeWaitHandle safeWaitHandle)
        {
            SafeWaitHandle = safeWaitHandle;
        }
    }

    private static void TryTerminateProcessTree(int? pid, IntPtr hProcess)
    {
        if (pid is > 0)
        {
            try
            {
                using var proc = Process.GetProcessById(pid.Value);
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
                return;
            }
            catch
            {
            }
        }

        if (hProcess != IntPtr.Zero)
        {
            try { _ = TerminateProcess(hProcess, 1); }
            catch { }
        }
    }

    private static async Task AwaitQuietlyAsync(Task? task, int timeoutMs)
    {
        if (task is null) return;
        try
        {
            await task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs)).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static bool DetectConPtySupport()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
            return false;
        try
        {
            if (!NativeLibrary.TryLoad("kernel32.dll", out var lib))
                return false;
            return NativeLibrary.TryGetExport(lib, "CreatePseudoConsole", out _)
                && NativeLibrary.TryGetExport(lib, "ResizePseudoConsole", out _)
                && NativeLibrary.TryGetExport(lib, "ClosePseudoConsole", out _);
        }
        catch
        {
            return false;
        }
    }

    private static char[] BuildCommandLine(string shellPath, IReadOnlyList<string> args)
    {
        var sb = new StringBuilder(shellPath.Length + 64);
        AppendWindowsArgument(sb, shellPath);
        for (int i = 0; i < args.Count; i++)
        {
            sb.Append(' ');
            AppendWindowsArgument(sb, args[i]);
        }
        sb.Append('\0');
        var chars = new char[sb.Length];
        sb.CopyTo(0, chars, 0, sb.Length);
        return chars;
    }

    private static void AppendWindowsArgument(StringBuilder sb, string arg)
    {
        if (arg.Length == 0)
        {
            sb.Append("\"\"");
            return;
        }

        bool needsQuotes = false;
        for (int i = 0; i < arg.Length; i++)
        {
            char c = arg[i];
            if (char.IsWhiteSpace(c) || c == '"')
            {
                needsQuotes = true;
                break;
            }
        }

        if (!needsQuotes)
        {
            sb.Append(arg);
            return;
        }

        sb.Append('"');
        int backslashes = 0;
        for (int i = 0; i < arg.Length; i++)
        {
            char c = arg[i];
            if (c == '\\')
            {
                backslashes++;
            }
            else if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }
                sb.Append(c);
            }
        }
        if (backslashes > 0)
            sb.Append('\\', backslashes * 2);
        sb.Append('"');
    }

    private static char[] BuildUnicodeEnvironmentBlock(IReadOnlyDictionary<string, string> environment)
    {
        var sorted = new List<KeyValuePair<string, string>>(environment.Count);
        foreach (var kv in environment)
            sorted.Add(kv);
        sorted.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Key, b.Key));

        int totalChars = 1; // Final terminating NUL
        for (int i = 0; i < sorted.Count; i++)
            totalChars += sorted[i].Key.Length + 1 + sorted[i].Value.Length + 1;

        var block = new char[Math.Max(2, totalChars)];
        int offset = 0;
        for (int i = 0; i < sorted.Count; i++)
        {
            var k = sorted[i].Key;
            var v = sorted[i].Value;
            k.CopyTo(0, block, offset, k.Length);
            offset += k.Length;
            block[offset++] = '=';
            v.CopyTo(0, block, offset, v.Length);
            offset += v.Length;
            block[offset++] = '\0';
        }
        block[offset] = '\0';
        return block;
    }

    private static void CloseHandleIfValid(ref IntPtr handle)
    {
        if (handle != IntPtr.Zero)
        {
            CloseHandle(handle);
            handle = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct COORD
    {
        public short X;
        public short Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOW
    {
        public int cb;
        public IntPtr lpReserved;
        public IntPtr lpDesktop;
        public IntPtr lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOEXW
    {
        public STARTUPINFOW StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreatePipe(out IntPtr hReadPipe, out IntPtr hWritePipe, IntPtr lpPipeAttributes, uint nSize);

    [DllImport("kernel32.dll", SetLastError = false)]
    private static extern int CreatePseudoConsole(COORD size, IntPtr hInput, IntPtr hOutput, uint dwFlags, out IntPtr phPC);

    [DllImport("kernel32.dll", SetLastError = false)]
    private static extern int ResizePseudoConsole(IntPtr hPC, COORD size);

    [DllImport("kernel32.dll", SetLastError = false)]
    private static extern void ClosePseudoConsole(IntPtr hPC);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref nuint lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(
        IntPtr lpAttributeList,
        uint dwFlags,
        IntPtr attribute,
        IntPtr lpValue,
        nuint cbSize,
        IntPtr lpPreviousValue,
        IntPtr lpReturnSize);

    [DllImport("kernel32.dll", SetLastError = false)]
    private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(
        string? lpApplicationName,
        [In, Out] char[] lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFOEXW lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}

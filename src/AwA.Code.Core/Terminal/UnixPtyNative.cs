using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace AwA.Code.Core.Terminal;

/// <summary>
/// Pure P/Invoke POSIX PTY and <c>posix_spawn</c> interop layer for macOS (<c>libSystem.dylib</c>)
/// and Linux (<c>libc</c> / <c>libutil.so.1</c>).
/// Strictly avoids <c>fork()</c> and <c>forkpty()</c> so multithreaded .NET CoreCLR locks can never deadlock.
/// Requires no <c>unsafe</c> blocks.
/// </summary>
internal static class UnixPtyNative
{
    private const string MacLibSystem = "libSystem.dylib";
    private const string LinuxLibC = "libc";
    private const string LinuxLibUtil = "libutil.so.1";

    private const int SpawnStructBufferBytes = 512;
    private const int SigSetBufferBytes = 128;
    private const int SigInfoBufferBytes = 256;
    private const int TermiosBufferBytes = 128;

    internal const int F_GETFD = 1;
    internal const int F_SETFD = 2;
    internal const int F_GETFL = 3;
    internal const int F_SETFL = 4;
    internal const int FD_CLOEXEC = 1;

    internal const int O_RDWR = 0x0002;
    internal static int O_NONBLOCK => OperatingSystem.IsMacOS() ? 0x0004 : 0x0800;

    internal static ulong TIOCSWINSZ => OperatingSystem.IsMacOS() ? 0x80087467UL : 0x5414UL;
    internal static ulong TIOCGWINSZ => OperatingSystem.IsMacOS() ? 0x40087468UL : 0x5413UL;

    internal const short POLLIN = 0x0001;
    internal const short POLLOUT = 0x0004;
    internal const short POLLERR = 0x0008;
    internal const short POLLHUP = 0x0010;
    internal const short POLLNVAL = 0x0020;

    internal const int EINTR = 4;
    internal const int EIO = 5;
    internal const int EBADF = 9;
    internal const int ECHILD = 10;
    internal const int ESRCH = 3;
    internal const int EPERM = 1;
    internal const int EPIPE = 32;
    internal static int EAGAIN => OperatingSystem.IsMacOS() ? 35 : 11;

    internal const int SIGHUP = 1;
    internal const int SIGINT = 2;
    internal const int SIGKILL = 9;
    internal const int SIGTERM = 15;

    internal const int WNOHANG = 1;
    internal const int P_PID = 1;
    internal const int WEXITED = 0x4;
    internal static int WNOWAIT => OperatingSystem.IsMacOS() ? 0x20 : 0x01000000;

    internal const int X_OK = 1;
    internal const uint IUTF8 = 0x4000;
    internal const int TCSANOW = 0;

    private const short PosixSpawnSetSigDef = 0x0004;
    private const short PosixSpawnSetSigMask = 0x0008;
    private const short MacPosixSpawnSetSid = 0x0400;
    private const short MacPosixSpawnCloexecDefault = 0x4000;
    private const short LinuxPosixSpawnSetSid = 0x0080;

    [StructLayout(LayoutKind.Sequential)]
    internal struct Winsize
    {
        public ushort Row;
        public ushort Col;
        public ushort XPixel;
        public ushort YPixel;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    internal static bool IsSupportedUnix => OperatingSystem.IsMacOS() || OperatingSystem.IsLinux();

    internal static bool IsExecutable(string path)
    {
        if (!IsSupportedUnix)
            return false;

        var pathPtr = AllocUtf8String(path);
        try
        {
            var rc = OperatingSystem.IsMacOS()
                ? MacAccess(pathPtr, X_OK)
                : LinuxAccess(pathPtr, X_OK);
            return rc == 0;
        }
        finally
        {
            Marshal.FreeHGlobal(pathPtr);
        }
    }

    internal static void OpenPty(
        int columns,
        int rows,
        out int masterFd,
        out int slaveFd,
        out string slavePath)
    {
        EnsureSupportedUnix();

        masterFd = -1;
        slaveFd = -1;
        slavePath = string.Empty;

        var ws = CreateWinsize(columns, rows);
        int rc;
        if (OperatingSystem.IsMacOS())
        {
            rc = MacOpenPty(out masterFd, out slaveFd, IntPtr.Zero, IntPtr.Zero, ref ws);
        }
        else
        {
            rc = LinuxOpenPtyWithFallback(out masterFd, out slaveFd, IntPtr.Zero, IntPtr.Zero, ref ws);
        }

        if (rc != 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            throw new Win32Exception(errno, $"openpty failed with errno {errno}.");
        }

        try
        {
            SetCloseOnExec(masterFd);
            SetCloseOnExec(slaveFd);
            TryEnableUtf8InputMode(slaveFd);
            slavePath = GetSlavePath(masterFd);
            SetNonBlocking(masterFd);
        }
        catch
        {
            CloseSafe(ref slaveFd);
            CloseSafe(ref masterFd);
            throw;
        }
    }

    internal static void CreateWakePipe(out int readFd, out int writeFd)
    {
        EnsureSupportedUnix();

        var fds = new int[2];
        var rc = OperatingSystem.IsMacOS() ? MacPipe(fds) : LinuxPipe(fds);
        if (rc != 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            throw new Win32Exception(errno, $"pipe failed with errno {errno}.");
        }

        readFd = fds[0];
        writeFd = fds[1];
        try
        {
            SetCloseOnExec(readFd);
            SetCloseOnExec(writeFd);
            SetNonBlocking(readFd);
            SetNonBlocking(writeFd);
        }
        catch
        {
            CloseSafe(ref readFd);
            CloseSafe(ref writeFd);
            throw;
        }
    }

    internal static int SetWindowSize(int masterFd, int columns, int rows)
    {
        var ws = CreateWinsize(columns, rows);
        int rc;
        if (OperatingSystem.IsMacOS())
        {
            rc = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? MacArm64IoctlWinsize(masterFd, TIOCSWINSZ, 0, 0, 0, 0, 0, 0, ref ws)
                : MacIoctlWinsize(masterFd, TIOCSWINSZ, ref ws);
        }
        else
        {
            rc = LinuxIoctlWinsize(masterFd, TIOCSWINSZ, ref ws);
        }

        return rc == 0 ? 0 : Marshal.GetLastPInvokeError();
    }

    internal static bool TryGetWindowSize(int masterFd, out int columns, out int rows)
    {
        var ws = default(Winsize);
        int rc;
        if (OperatingSystem.IsMacOS())
        {
            rc = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? MacArm64IoctlWinsize(masterFd, TIOCGWINSZ, 0, 0, 0, 0, 0, 0, ref ws)
                : MacIoctlWinsize(masterFd, TIOCGWINSZ, ref ws);
        }
        else
        {
            rc = LinuxIoctlWinsize(masterFd, TIOCGWINSZ, ref ws);
        }

        if (rc == 0)
        {
            columns = ws.Col;
            rows = ws.Row;
            return true;
        }

        columns = 0;
        rows = 0;
        return false;
    }

    /// <summary>
    /// Spawns <paramref name="executablePath"/> directly via <c>posix_spawn</c> with <c>POSIX_SPAWN_SETSID</c>
    /// and <c>posix_spawn_file_actions_addopen</c> on <paramref name="slavePath"/> (without <c>O_NOCTTY</c>)
    /// so the new session leader automatically acquires the PTY slave as its controlling terminal (<c>ctty</c>)
    /// without ever invoking <c>fork()</c> in the .NET process.
    /// </summary>
    internal static int SpawnProcessInPty(
        string executablePath,
        IReadOnlyList<string> args,
        string workingDirectory,
        IReadOnlyDictionary<string, string> environment,
        string slavePath,
        int masterFd,
        int slaveFd)
    {
        EnsureSupportedUnix();

        var actionsPtr = AllocZeroed(SpawnStructBufferBytes);
        var attrPtr = AllocZeroed(SpawnStructBufferBytes);
        var emptySigSet = AllocZeroed(SigSetBufferBytes);
        var fullSigSet = AllocZeroed(SigSetBufferBytes);
        var actionsInit = false;
        var attrInit = false;

        var nativeStrings = new List<IntPtr>(args.Count + environment.Count + 4);
        var argvPtr = IntPtr.Zero;
        var envpPtr = IntPtr.Zero;

        try
        {
            CheckSpawnRc(
                OperatingSystem.IsMacOS() ? MacSpawnFileActionsInit(actionsPtr) : LinuxSpawnFileActionsInit(actionsPtr),
                "posix_spawn_file_actions_init");
            actionsInit = true;

            var slavePathPtr = TrackUtf8(slavePath, nativeStrings);
            var chdirPtr = TrackUtf8(workingDirectory, nativeStrings);
            var execPathPtr = TrackUtf8(executablePath, nativeStrings);

            // Open the PTY slave path as fd 0 WITHOUT O_NOCTTY after POSIX_SPAWN_SETSID:
            // per POSIX rules, opening a terminal device in a session leader with no ctty
            // automatically assigns it as the controlling terminal for job control, SIGINT, and SIGWINCH.
            CheckSpawnRc(
                OperatingSystem.IsMacOS()
                    ? MacSpawnFileActionsAddOpen(actionsPtr, 0, slavePathPtr, O_RDWR, 0)
                    : LinuxSpawnFileActionsAddOpen(actionsPtr, 0, slavePathPtr, O_RDWR, 0),
                "posix_spawn_file_actions_addopen");

            CheckSpawnRc(
                OperatingSystem.IsMacOS()
                    ? MacSpawnFileActionsAddDup2(actionsPtr, 0, 1)
                    : LinuxSpawnFileActionsAddDup2(actionsPtr, 0, 1),
                "posix_spawn_file_actions_adddup2(stdout)");

            CheckSpawnRc(
                OperatingSystem.IsMacOS()
                    ? MacSpawnFileActionsAddDup2(actionsPtr, 0, 2)
                    : LinuxSpawnFileActionsAddDup2(actionsPtr, 0, 2),
                "posix_spawn_file_actions_adddup2(stderr)");

            if (masterFd > 2)
            {
                CheckSpawnRc(
                    OperatingSystem.IsMacOS()
                        ? MacSpawnFileActionsAddClose(actionsPtr, masterFd)
                        : LinuxSpawnFileActionsAddClose(actionsPtr, masterFd),
                    "posix_spawn_file_actions_addclose(master)");
            }

            if (slaveFd > 2 && slaveFd != masterFd)
            {
                CheckSpawnRc(
                    OperatingSystem.IsMacOS()
                        ? MacSpawnFileActionsAddClose(actionsPtr, slaveFd)
                        : LinuxSpawnFileActionsAddClose(actionsPtr, slaveFd),
                    "posix_spawn_file_actions_addclose(slave)");
            }

            CheckSpawnRc(
                AddChdirFileAction(actionsPtr, chdirPtr),
                "posix_spawn_file_actions_addchdir_np");

            CheckSpawnRc(
                OperatingSystem.IsMacOS() ? MacSpawnAttrInit(attrPtr) : LinuxSpawnAttrInit(attrPtr),
                "posix_spawnattr_init");
            attrInit = true;

            short flags = OperatingSystem.IsMacOS()
                ? (short)(MacPosixSpawnSetSid | MacPosixSpawnCloexecDefault | PosixSpawnSetSigDef | PosixSpawnSetSigMask)
                : (short)(LinuxPosixSpawnSetSid | PosixSpawnSetSigDef | PosixSpawnSetSigMask);

            CheckSpawnRc(
                OperatingSystem.IsMacOS() ? MacSpawnAttrSetFlags(attrPtr, flags) : LinuxSpawnAttrSetFlags(attrPtr, flags),
                "posix_spawnattr_setflags");

            var emptyRc = OperatingSystem.IsMacOS() ? MacSigEmptySet(emptySigSet) : LinuxSigEmptySet(emptySigSet);
            if (emptyRc != 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "sigemptyset failed.");

            var fillRc = OperatingSystem.IsMacOS() ? MacSigFillSet(fullSigSet) : LinuxSigFillSet(fullSigSet);
            if (fillRc != 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "sigfillset failed.");

            CheckSpawnRc(
                OperatingSystem.IsMacOS()
                    ? MacSpawnAttrSetSigMask(attrPtr, emptySigSet)
                    : LinuxSpawnAttrSetSigMask(attrPtr, emptySigSet),
                "posix_spawnattr_setsigmask");

            CheckSpawnRc(
                OperatingSystem.IsMacOS()
                    ? MacSpawnAttrSetSigDefault(attrPtr, fullSigSet)
                    : LinuxSpawnAttrSetSigDefault(attrPtr, fullSigSet),
                "posix_spawnattr_setsigdefault");

            argvPtr = BuildPointerArray(args.Count + 1, i => i == 0 ? execPathPtr : TrackUtf8(args[i - 1], nativeStrings));

            var envPairs = new List<string>(environment.Count);
            foreach (var kv in environment)
                envPairs.Add($"{kv.Key}={kv.Value}");

            envpPtr = BuildPointerArray(envPairs.Count, i => TrackUtf8(envPairs[i], nativeStrings));

            var spawnRc = OperatingSystem.IsMacOS()
                ? MacPosixSpawn(out var pid, execPathPtr, actionsPtr, attrPtr, argvPtr, envpPtr)
                : LinuxPosixSpawn(out pid, execPathPtr, actionsPtr, attrPtr, argvPtr, envpPtr);

            CheckSpawnRc(spawnRc, "posix_spawn");
            return pid;
        }
        finally
        {
            if (actionsInit)
            {
                _ = OperatingSystem.IsMacOS()
                    ? MacSpawnFileActionsDestroy(actionsPtr)
                    : LinuxSpawnFileActionsDestroy(actionsPtr);
            }

            if (attrInit)
            {
                _ = OperatingSystem.IsMacOS()
                    ? MacSpawnAttrDestroy(attrPtr)
                    : LinuxSpawnAttrDestroy(attrPtr);
            }

            if (argvPtr != IntPtr.Zero)
                Marshal.FreeHGlobal(argvPtr);
            if (envpPtr != IntPtr.Zero)
                Marshal.FreeHGlobal(envpPtr);

            for (int i = 0; i < nativeStrings.Count; i++)
                Marshal.FreeHGlobal(nativeStrings[i]);

            Marshal.FreeHGlobal(actionsPtr);
            Marshal.FreeHGlobal(attrPtr);
            Marshal.FreeHGlobal(emptySigSet);
            Marshal.FreeHGlobal(fullSigSet);
        }
    }

    internal static int Poll(PollFd[] fds, int count, int timeoutMs, out int errno)
    {
        var rc = OperatingSystem.IsMacOS()
            ? MacPoll(fds, (uint)count, timeoutMs)
            : LinuxPoll(fds, (nuint)count, timeoutMs);

        errno = rc < 0 ? Marshal.GetLastPInvokeError() : 0;
        return rc;
    }

    internal static nint Read(int fd, byte[] buffer, int count, out int errno)
    {
        var rc = OperatingSystem.IsMacOS()
            ? MacRead(fd, buffer, (nuint)count)
            : LinuxRead(fd, buffer, (nuint)count);

        errno = rc < 0 ? Marshal.GetLastPInvokeError() : 0;
        return rc;
    }

    internal static nint Write(int fd, byte[] buffer, int offset, int count, out int errno)
    {
        var handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try
        {
            var ptr = IntPtr.Add(handle.AddrOfPinnedObject(), offset);
            var rc = OperatingSystem.IsMacOS()
                ? MacWrite(fd, ptr, (nuint)count)
                : LinuxWrite(fd, ptr, (nuint)count);

            errno = rc < 0 ? Marshal.GetLastPInvokeError() : 0;
            return rc;
        }
        finally
        {
            handle.Free();
        }
    }

    internal static void WriteWakeByte(int writeFd)
    {
        if (writeFd < 0)
            return;

        byte[] one = [1];
        _ = Write(writeFd, one, 0, 1, out _);
    }

    internal static void DrainWakePipe(int readFd)
    {
        if (readFd < 0)
            return;

        var buf = new byte[64];
        while (true)
        {
            var n = Read(readFd, buf, buf.Length, out var errno);
            if (n > 0)
                continue;
            if (n < 0 && errno == EINTR)
                continue;
            break;
        }
    }

    internal static void CloseSafe(ref int fd)
    {
        var value = fd;
        if (value < 0)
            return;
        fd = -1;
        _ = OperatingSystem.IsMacOS() ? MacClose(value) : LinuxClose(value);
    }

    /// <summary>
    /// Blocks in the kernel until <paramref name="pid"/> exits without reaping it (<c>WNOWAIT</c>),
    /// so <paramref name="pid"/> remains reserved against PID reuse until the caller acquires its
    /// synchronization lock and explicitly reaps via <see cref="WaitPid"/>.
    /// </summary>
    internal static int WaitForExitNoReap(int pid, out int errno)
    {
        var sigInfoPtr = AllocZeroed(SigInfoBufferBytes);
        try
        {
            while (true)
            {
                var rc = OperatingSystem.IsMacOS()
                    ? MacWaitId(P_PID, (uint)pid, sigInfoPtr, WEXITED | WNOWAIT)
                    : LinuxWaitId(P_PID, (uint)pid, sigInfoPtr, WEXITED | WNOWAIT);

                if (rc == 0)
                {
                    errno = 0;
                    return 0;
                }

                var err = Marshal.GetLastPInvokeError();
                if (err == EINTR)
                    continue;

                errno = err;
                return rc;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(sigInfoPtr);
        }
    }

    internal static int WaitPid(int pid, out int status, int options, out int errno)
    {
        while (true)
        {
            var rc = OperatingSystem.IsMacOS()
                ? MacWaitPid(pid, out status, options)
                : LinuxWaitPid(pid, out status, options);

            if (rc >= 0)
            {
                errno = 0;
                return rc;
            }

            var err = Marshal.GetLastPInvokeError();
            if (err == EINTR)
                continue;

            errno = err;
            return rc;
        }
    }

    internal static int DecodeExitCode(int waitStatus)
    {
        var sig = waitStatus & 0x7F;
        if (sig == 0)
            return (waitStatus >> 8) & 0xFF;

        if (sig != 0x7F)
            return 128 + sig;

        return -1;
    }

    internal static int Kill(int pidOrNegPgrp, int signal, out int errno)
    {
        var rc = OperatingSystem.IsMacOS()
            ? MacKill(pidOrNegPgrp, signal)
            : LinuxKill(pidOrNegPgrp, signal);

        errno = rc < 0 ? Marshal.GetLastPInvokeError() : 0;
        return rc;
    }

    internal static int TryGetForegroundProcessGroup(int masterFd)
    {
        if (masterFd < 0)
            return -1;

        return OperatingSystem.IsMacOS()
            ? MacTcGetPgrp(masterFd)
            : LinuxTcGetPgrp(masterFd);
    }

    internal static int TryGetSessionId(int pid)
    {
        if (pid <= 0)
            return -1;

        return OperatingSystem.IsMacOS()
            ? MacGetSid(pid)
            : LinuxGetSid(pid);
    }

    internal static int GetFcntlFlags(int fd, int cmd)
    {
        return OperatingSystem.IsMacOS()
            ? MacFcntlNoArg(fd, cmd)
            : LinuxFcntlNoArg(fd, cmd);
    }

    private static void SetCloseOnExec(int fd)
    {
        var flags = GetFcntlFlags(fd, F_GETFD);
        if (flags < 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "fcntl(F_GETFD) failed.");

        var rc = SetFcntlInt(fd, F_SETFD, flags | FD_CLOEXEC);
        if (rc < 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "fcntl(F_SETFD, FD_CLOEXEC) failed.");
    }

    private static void SetNonBlocking(int fd)
    {
        var flags = GetFcntlFlags(fd, F_GETFL);
        if (flags < 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "fcntl(F_GETFL) failed.");

        var rc = SetFcntlInt(fd, F_SETFL, flags | O_NONBLOCK);
        if (rc < 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "fcntl(F_SETFL, O_NONBLOCK) failed.");
    }

    private static int SetFcntlInt(int fd, int cmd, int arg)
    {
        if (OperatingSystem.IsMacOS())
        {
            return RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? MacArm64FcntlInt(fd, cmd, 0, 0, 0, 0, 0, 0, arg)
                : MacFcntlInt(fd, cmd, arg);
        }

        return LinuxFcntlInt(fd, cmd, arg);
    }

    private static void TryEnableUtf8InputMode(int slaveFd)
    {
        var termiosPtr = AllocZeroed(TermiosBufferBytes);
        try
        {
            var getRc = OperatingSystem.IsMacOS()
                ? MacTcGetAttr(slaveFd, termiosPtr)
                : LinuxTcGetAttr(slaveFd, termiosPtr);
            if (getRc != 0)
                return;

            if (OperatingSystem.IsMacOS())
            {
                // On macOS, tcflag_t is 64-bit unsigned long at offset 0 (c_iflag).
                var iflag = (ulong)Marshal.ReadInt64(termiosPtr, 0);
                iflag |= IUTF8;
                Marshal.WriteInt64(termiosPtr, 0, (long)iflag);
                _ = MacTcSetAttr(slaveFd, TCSANOW, termiosPtr);
            }
            else
            {
                // On Linux, tcflag_t is 32-bit unsigned int at offset 0 (c_iflag).
                var iflag = (uint)Marshal.ReadInt32(termiosPtr, 0);
                iflag |= IUTF8;
                Marshal.WriteInt32(termiosPtr, 0, (int)iflag);
                _ = LinuxTcSetAttr(slaveFd, TCSANOW, termiosPtr);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(termiosPtr);
        }
    }

    private static string GetSlavePath(int masterFd)
    {
        var buffer = new byte[256];
        var rc = OperatingSystem.IsMacOS()
            ? MacPtsNameR(masterFd, buffer, (nuint)buffer.Length)
            : LinuxPtsNameR(masterFd, buffer, (nuint)buffer.Length);

        if (rc != 0)
            throw new Win32Exception(rc, $"ptsname_r failed with error {rc}.");

        var zeroIndex = Array.IndexOf(buffer, (byte)0);
        if (zeroIndex <= 0)
            throw new IOException("ptsname_r returned an empty PTY slave device path.");

        return Encoding.UTF8.GetString(buffer, 0, zeroIndex);
    }

    private static int AddChdirFileAction(IntPtr actionsPtr, IntPtr pathPtr)
    {
        if (OperatingSystem.IsMacOS())
        {
            try
            {
                return MacSpawnFileActionsAddChdirNp(actionsPtr, pathPtr);
            }
            catch (EntryPointNotFoundException)
            {
                return MacSpawnFileActionsAddChdir(actionsPtr, pathPtr);
            }
        }

        return LinuxSpawnFileActionsAddChdirNp(actionsPtr, pathPtr);
    }

    private static int LinuxOpenPtyWithFallback(
        out int masterFd,
        out int slaveFd,
        IntPtr name,
        IntPtr termp,
        ref Winsize winp)
    {
        try
        {
            return LinuxLibCOpenPty(out masterFd, out slaveFd, name, termp, ref winp);
        }
        catch (EntryPointNotFoundException)
        {
            return LinuxLibUtilOpenPty(out masterFd, out slaveFd, name, termp, ref winp);
        }
    }

    private static Winsize CreateWinsize(int columns, int rows) =>
        new()
        {
            Row = checked((ushort)TerminalSessionOptions.ClampRows(rows)),
            Col = checked((ushort)TerminalSessionOptions.ClampColumns(columns)),
            XPixel = 0,
            YPixel = 0,
        };

    private static void CheckSpawnRc(int rc, string operation)
    {
        if (rc != 0)
            throw new Win32Exception(rc, $"{operation} failed with error {rc}.");
    }

    private static IntPtr AllocZeroed(int byteCount)
    {
        var ptr = Marshal.AllocHGlobal(byteCount);
        for (int i = 0; i < byteCount; i++)
            Marshal.WriteByte(ptr, i, 0);
        return ptr;
    }

    private static IntPtr AllocUtf8String(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var ptr = Marshal.AllocHGlobal(bytes.Length + 1);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        Marshal.WriteByte(ptr, bytes.Length, 0);
        return ptr;
    }

    private static IntPtr TrackUtf8(string value, List<IntPtr> tracker)
    {
        var ptr = AllocUtf8String(value);
        tracker.Add(ptr);
        return ptr;
    }

    private static IntPtr BuildPointerArray(int count, Func<int, IntPtr> elementFactory)
    {
        var arrayPtr = Marshal.AllocHGlobal((count + 1) * IntPtr.Size);
        for (int i = 0; i < count; i++)
            Marshal.WriteIntPtr(arrayPtr, i * IntPtr.Size, elementFactory(i));
        Marshal.WriteIntPtr(arrayPtr, count * IntPtr.Size, IntPtr.Zero);
        return arrayPtr;
    }

    private static void EnsureSupportedUnix()
    {
        if (!IsSupportedUnix)
            throw new PlatformNotSupportedException("Unix PTY native interop is only supported on macOS and Linux.");
    }

    // ---- macOS (libSystem.dylib) P/Invokes ----

    [DllImport(MacLibSystem, EntryPoint = "openpty", SetLastError = true)]
    private static extern int MacOpenPty(out int amaster, out int aslave, IntPtr name, IntPtr termp, ref Winsize winp);

    [DllImport(MacLibSystem, EntryPoint = "ptsname_r", SetLastError = false)]
    private static extern int MacPtsNameR(int fd, byte[] buf, nuint buflen);

    [DllImport(MacLibSystem, EntryPoint = "ioctl", SetLastError = true)]
    private static extern int MacIoctlWinsize(int fd, ulong request, ref Winsize winsize);

    [DllImport(MacLibSystem, EntryPoint = "ioctl", SetLastError = true)]
    private static extern int MacArm64IoctlWinsize(
        int fd,
        ulong request,
        nint r2,
        nint r3,
        nint r4,
        nint r5,
        nint r6,
        nint r7,
        ref Winsize winsize);

    [DllImport(MacLibSystem, EntryPoint = "fcntl", SetLastError = true)]
    private static extern int MacFcntlNoArg(int fd, int cmd);

    [DllImport(MacLibSystem, EntryPoint = "fcntl", SetLastError = true)]
    private static extern int MacFcntlInt(int fd, int cmd, int arg);

    [DllImport(MacLibSystem, EntryPoint = "fcntl", SetLastError = true)]
    private static extern int MacArm64FcntlInt(
        int fd,
        int cmd,
        nint r2,
        nint r3,
        nint r4,
        nint r5,
        nint r6,
        nint r7,
        int arg);

    [DllImport(MacLibSystem, EntryPoint = "pipe", SetLastError = true)]
    private static extern int MacPipe(int[] fds);

    [DllImport(MacLibSystem, EntryPoint = "poll", SetLastError = true)]
    private static extern int MacPoll([In, Out] PollFd[] fds, uint nfds, int timeout);

    [DllImport(MacLibSystem, EntryPoint = "read", SetLastError = true)]
    private static extern nint MacRead(int fd, [Out] byte[] buf, nuint count);

    [DllImport(MacLibSystem, EntryPoint = "write", SetLastError = true)]
    private static extern nint MacWrite(int fd, IntPtr buf, nuint count);

    [DllImport(MacLibSystem, EntryPoint = "close", SetLastError = true)]
    private static extern int MacClose(int fd);

    [DllImport(MacLibSystem, EntryPoint = "access", SetLastError = true)]
    private static extern int MacAccess(IntPtr path, int mode);

    [DllImport(MacLibSystem, EntryPoint = "waitid", SetLastError = true)]
    private static extern int MacWaitId(int idtype, uint id, IntPtr infop, int options);

    [DllImport(MacLibSystem, EntryPoint = "waitpid", SetLastError = true)]
    private static extern int MacWaitPid(int pid, out int status, int options);

    [DllImport(MacLibSystem, EntryPoint = "kill", SetLastError = true)]
    private static extern int MacKill(int pid, int sig);

    [DllImport(MacLibSystem, EntryPoint = "tcgetpgrp", SetLastError = true)]
    private static extern int MacTcGetPgrp(int fd);

    [DllImport(MacLibSystem, EntryPoint = "getsid", SetLastError = true)]
    private static extern int MacGetSid(int pid);

    [DllImport(MacLibSystem, EntryPoint = "tcgetattr", SetLastError = true)]
    private static extern int MacTcGetAttr(int fd, IntPtr termios);

    [DllImport(MacLibSystem, EntryPoint = "tcsetattr", SetLastError = true)]
    private static extern int MacTcSetAttr(int fd, int optionalActions, IntPtr termios);

    [DllImport(MacLibSystem, EntryPoint = "sigemptyset", SetLastError = true)]
    private static extern int MacSigEmptySet(IntPtr sigset);

    [DllImport(MacLibSystem, EntryPoint = "sigfillset", SetLastError = true)]
    private static extern int MacSigFillSet(IntPtr sigset);

    [DllImport(MacLibSystem, EntryPoint = "posix_spawn_file_actions_init")]
    private static extern int MacSpawnFileActionsInit(IntPtr actions);

    [DllImport(MacLibSystem, EntryPoint = "posix_spawn_file_actions_destroy")]
    private static extern int MacSpawnFileActionsDestroy(IntPtr actions);

    [DllImport(MacLibSystem, EntryPoint = "posix_spawn_file_actions_addopen")]
    private static extern int MacSpawnFileActionsAddOpen(IntPtr actions, int fildes, IntPtr path, int oflag, ushort mode);

    [DllImport(MacLibSystem, EntryPoint = "posix_spawn_file_actions_adddup2")]
    private static extern int MacSpawnFileActionsAddDup2(IntPtr actions, int fildes, int newfildes);

    [DllImport(MacLibSystem, EntryPoint = "posix_spawn_file_actions_addclose")]
    private static extern int MacSpawnFileActionsAddClose(IntPtr actions, int fildes);

    [DllImport(MacLibSystem, EntryPoint = "posix_spawn_file_actions_addchdir_np")]
    private static extern int MacSpawnFileActionsAddChdirNp(IntPtr actions, IntPtr path);

    [DllImport(MacLibSystem, EntryPoint = "posix_spawn_file_actions_addchdir")]
    private static extern int MacSpawnFileActionsAddChdir(IntPtr actions, IntPtr path);

    [DllImport(MacLibSystem, EntryPoint = "posix_spawnattr_init")]
    private static extern int MacSpawnAttrInit(IntPtr attr);

    [DllImport(MacLibSystem, EntryPoint = "posix_spawnattr_destroy")]
    private static extern int MacSpawnAttrDestroy(IntPtr attr);

    [DllImport(MacLibSystem, EntryPoint = "posix_spawnattr_setflags")]
    private static extern int MacSpawnAttrSetFlags(IntPtr attr, short flags);

    [DllImport(MacLibSystem, EntryPoint = "posix_spawnattr_setsigmask")]
    private static extern int MacSpawnAttrSetSigMask(IntPtr attr, IntPtr sigmask);

    [DllImport(MacLibSystem, EntryPoint = "posix_spawnattr_setsigdefault")]
    private static extern int MacSpawnAttrSetSigDefault(IntPtr attr, IntPtr sigdefault);

    [DllImport(MacLibSystem, EntryPoint = "posix_spawn")]
    private static extern int MacPosixSpawn(
        out int pid,
        IntPtr path,
        IntPtr fileActions,
        IntPtr attrp,
        IntPtr argv,
        IntPtr envp);

    // ---- Linux (libc / libutil.so.1) P/Invokes ----

    [DllImport(LinuxLibC, EntryPoint = "openpty", SetLastError = true)]
    private static extern int LinuxLibCOpenPty(out int amaster, out int aslave, IntPtr name, IntPtr termp, ref Winsize winp);

    [DllImport(LinuxLibUtil, EntryPoint = "openpty", SetLastError = true)]
    private static extern int LinuxLibUtilOpenPty(out int amaster, out int aslave, IntPtr name, IntPtr termp, ref Winsize winp);

    [DllImport(LinuxLibC, EntryPoint = "ptsname_r", SetLastError = false)]
    private static extern int LinuxPtsNameR(int fd, byte[] buf, nuint buflen);

    [DllImport(LinuxLibC, EntryPoint = "ioctl", SetLastError = true)]
    private static extern int LinuxIoctlWinsize(int fd, ulong request, ref Winsize winsize);

    [DllImport(LinuxLibC, EntryPoint = "fcntl", SetLastError = true)]
    private static extern int LinuxFcntlNoArg(int fd, int cmd);

    [DllImport(LinuxLibC, EntryPoint = "fcntl", SetLastError = true)]
    private static extern int LinuxFcntlInt(int fd, int cmd, int arg);

    [DllImport(LinuxLibC, EntryPoint = "pipe", SetLastError = true)]
    private static extern int LinuxPipe(int[] fds);

    [DllImport(LinuxLibC, EntryPoint = "poll", SetLastError = true)]
    private static extern int LinuxPoll([In, Out] PollFd[] fds, nuint nfds, int timeout);

    [DllImport(LinuxLibC, EntryPoint = "read", SetLastError = true)]
    private static extern nint LinuxRead(int fd, [Out] byte[] buf, nuint count);

    [DllImport(LinuxLibC, EntryPoint = "write", SetLastError = true)]
    private static extern nint LinuxWrite(int fd, IntPtr buf, nuint count);

    [DllImport(LinuxLibC, EntryPoint = "close", SetLastError = true)]
    private static extern int LinuxClose(int fd);

    [DllImport(LinuxLibC, EntryPoint = "access", SetLastError = true)]
    private static extern int LinuxAccess(IntPtr path, int mode);

    [DllImport(LinuxLibC, EntryPoint = "waitid", SetLastError = true)]
    private static extern int LinuxWaitId(int idtype, uint id, IntPtr infop, int options);

    [DllImport(LinuxLibC, EntryPoint = "waitpid", SetLastError = true)]
    private static extern int LinuxWaitPid(int pid, out int status, int options);

    [DllImport(LinuxLibC, EntryPoint = "kill", SetLastError = true)]
    private static extern int LinuxKill(int pid, int sig);

    [DllImport(LinuxLibC, EntryPoint = "tcgetpgrp", SetLastError = true)]
    private static extern int LinuxTcGetPgrp(int fd);

    [DllImport(LinuxLibC, EntryPoint = "getsid", SetLastError = true)]
    private static extern int LinuxGetSid(int pid);

    [DllImport(LinuxLibC, EntryPoint = "tcgetattr", SetLastError = true)]
    private static extern int LinuxTcGetAttr(int fd, IntPtr termios);

    [DllImport(LinuxLibC, EntryPoint = "tcsetattr", SetLastError = true)]
    private static extern int LinuxTcSetAttr(int fd, int optionalActions, IntPtr termios);

    [DllImport(LinuxLibC, EntryPoint = "sigemptyset", SetLastError = true)]
    private static extern int LinuxSigEmptySet(IntPtr sigset);

    [DllImport(LinuxLibC, EntryPoint = "sigfillset", SetLastError = true)]
    private static extern int LinuxSigFillSet(IntPtr sigset);

    [DllImport(LinuxLibC, EntryPoint = "posix_spawn_file_actions_init")]
    private static extern int LinuxSpawnFileActionsInit(IntPtr actions);

    [DllImport(LinuxLibC, EntryPoint = "posix_spawn_file_actions_destroy")]
    private static extern int LinuxSpawnFileActionsDestroy(IntPtr actions);

    [DllImport(LinuxLibC, EntryPoint = "posix_spawn_file_actions_addopen")]
    private static extern int LinuxSpawnFileActionsAddOpen(IntPtr actions, int fildes, IntPtr path, int oflag, uint mode);

    [DllImport(LinuxLibC, EntryPoint = "posix_spawn_file_actions_adddup2")]
    private static extern int LinuxSpawnFileActionsAddDup2(IntPtr actions, int fildes, int newfildes);

    [DllImport(LinuxLibC, EntryPoint = "posix_spawn_file_actions_addclose")]
    private static extern int LinuxSpawnFileActionsAddClose(IntPtr actions, int fildes);

    [DllImport(LinuxLibC, EntryPoint = "posix_spawn_file_actions_addchdir_np")]
    private static extern int LinuxSpawnFileActionsAddChdirNp(IntPtr actions, IntPtr path);

    [DllImport(LinuxLibC, EntryPoint = "posix_spawnattr_init")]
    private static extern int LinuxSpawnAttrInit(IntPtr attr);

    [DllImport(LinuxLibC, EntryPoint = "posix_spawnattr_destroy")]
    private static extern int LinuxSpawnAttrDestroy(IntPtr attr);

    [DllImport(LinuxLibC, EntryPoint = "posix_spawnattr_setflags")]
    private static extern int LinuxSpawnAttrSetFlags(IntPtr attr, short flags);

    [DllImport(LinuxLibC, EntryPoint = "posix_spawnattr_setsigmask")]
    private static extern int LinuxSpawnAttrSetSigMask(IntPtr attr, IntPtr sigmask);

    [DllImport(LinuxLibC, EntryPoint = "posix_spawnattr_setsigdefault")]
    private static extern int LinuxSpawnAttrSetSigDefault(IntPtr attr, IntPtr sigdefault);

    [DllImport(LinuxLibC, EntryPoint = "posix_spawn")]
    private static extern int LinuxPosixSpawn(
        out int pid,
        IntPtr path,
        IntPtr fileActions,
        IntPtr attrp,
        IntPtr argv,
        IntPtr envp);
}

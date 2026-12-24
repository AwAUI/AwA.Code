using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.Threading;

namespace AwA.Code.Desktop.Foundation;

/// <summary>
/// Linux Wayland / X11 system clipboard bridge for <see cref="AwAUI.UI.InputManager.Clipboard"/>.
/// <para>
/// When <c>AwA.Code</c> runs under <c>AwAUI.Linux.Gtk.GtkPlatform</c> on Wayland (required for WebKitGTK),
/// the host platform does not provide a built-in <see cref="Clipboard"/> implementation. This bridge routes
/// clipboard operations directly through the active GTK4 (<c>libgtk-4.so.1</c>) or GTK3 (<c>libgtk-3.so.0</c>)
/// Wayland/X11 clipboard APIs on the UI thread, falling back cleanly to any inner platform clipboard and to
/// standard Linux clipboard utilities (<c>wl-copy</c>/<c>wl-paste</c>, <c>xclip</c>, <c>xsel</c>).
/// </para>
/// </summary>
internal sealed class LinuxSystemClipboard : Clipboard
{
    private const int ReadTimeoutMs = 2000;
    private const int WriteTimeoutMs = 1000;

    private readonly Clipboard? inner;
    private readonly IDispatcher? uiDispatcher;
    private readonly Func<string, Task<bool>>? customWriteAsync;
    private readonly Func<Task<string?>>? customReadAsync;
    private readonly bool allowNativeGtk;
    private readonly bool allowCliFallback;
    private string? fallbackMemoryText;

    public LinuxSystemClipboard(
        Clipboard? inner,
        IDispatcher? uiDispatcher,
        bool allowNativeGtk = true,
        bool allowCliFallback = true)
    {
        this.inner = inner;
        this.uiDispatcher = uiDispatcher;
        this.allowNativeGtk = allowNativeGtk;
        this.allowCliFallback = allowCliFallback;
    }

    internal LinuxSystemClipboard(
        Clipboard? inner,
        Func<string, Task<bool>>? customWriteAsync,
        Func<Task<string?>>? customReadAsync)
    {
        this.inner = inner;
        this.customWriteAsync = customWriteAsync;
        this.customReadAsync = customReadAsync;
        this.allowNativeGtk = false;
        this.allowCliFallback = false;
    }

    public override bool IsSupported => true;

    public override ClipboardFormats SupportedFormats =>
        inner is { IsSupported: true }
            ? inner.SupportedFormats | ClipboardFormats.Text
            : ClipboardFormats.Text;

    public override async Task<string?> GetTextAsync()
    {
        if (customReadAsync is not null)
        {
            var custom = await TryRunWithTimeoutAsync(customReadAsync(), ReadTimeoutMs).ConfigureAwait(false);
            if (custom is not null)
                return NormalizeAndLimit(custom);
        }

        if (allowNativeGtk && OperatingSystem.IsLinux() && GtkClipboardNative.TryEnsureLoaded())
        {
            var gtkText = await ReadGtkTextAsync().ConfigureAwait(false);
            if (gtkText is not null)
                return NormalizeAndLimit(gtkText);
        }

        if (inner is { IsSupported: true })
        {
            var innerText = await TryRunWithTimeoutAsync(inner.GetTextAsync(), ReadTimeoutMs).ConfigureAwait(false);
            if (innerText is not null)
                return NormalizeAndLimit(innerText);
        }

        if (allowCliFallback && OperatingSystem.IsLinux())
        {
            var cliText = await TryReadViaLinuxCliAsync().ConfigureAwait(false);
            if (cliText is not null)
                return NormalizeAndLimit(cliText);
        }

        return Volatile.Read(ref fallbackMemoryText);
    }

    public override async Task<bool> SetTextAsync(string text)
    {
        var bounded = LimitLength(text ?? string.Empty);
        Volatile.Write(ref fallbackMemoryText, bounded);

        bool wroteSystemClipboard = false;

        if (customWriteAsync is not null)
        {
            wroteSystemClipboard |= await TryRunBoolWithTimeoutAsync(customWriteAsync(bounded), WriteTimeoutMs).ConfigureAwait(false);
        }

        if (allowNativeGtk && OperatingSystem.IsLinux() && GtkClipboardNative.TryEnsureLoaded())
        {
            wroteSystemClipboard |= await WriteGtkTextAsync(bounded).ConfigureAwait(false);
        }

        if (inner is { IsSupported: true })
        {
            wroteSystemClipboard |= await TryRunBoolWithTimeoutAsync(inner.SetTextAsync(bounded), WriteTimeoutMs).ConfigureAwait(false);
        }

        // If native GTK / platform clipboard did not confirm a write (e.g. headless Wayland or stale serial),
        // also publish via wl-copy / xclip / xsel so external applications see the copied text.
        if (!wroteSystemClipboard && allowCliFallback && OperatingSystem.IsLinux())
        {
            wroteSystemClipboard |= await TryWriteViaLinuxCliAsync(bounded).ConfigureAwait(false);
        }

        return wroteSystemClipboard;
    }

    public override Task<string?> GetHtmlAsync() =>
        inner is { IsSupported: true } ? inner.GetHtmlAsync() : Task.FromResult<string?>(null);

    public override Task<bool> SetHtmlAsync(string html) =>
        inner is { IsSupported: true } ? inner.SetHtmlAsync(html) : Task.FromResult(false);

    public override Task<Bitmap?> GetImageAsync() =>
        inner is { IsSupported: true } ? inner.GetImageAsync() : Task.FromResult<Bitmap?>(null);

    public override Task<bool> SetImageAsync(Bitmap image) =>
        inner is { IsSupported: true } ? inner.SetImageAsync(image) : Task.FromResult(false);

    public override Task<IReadOnlyList<StorageFile>> GetFilesAsync() =>
        inner is { IsSupported: true } ? inner.GetFilesAsync() : Task.FromResult<IReadOnlyList<StorageFile>>([]);

    public override Task<bool> SetFilesAsync(IReadOnlyList<StorageFile> files) =>
        inner is { IsSupported: true } ? inner.SetFilesAsync(files) : Task.FromResult(false);

    public override Task<byte[]?> GetDataAsync(string format) =>
        inner is { IsSupported: true } ? inner.GetDataAsync(format) : Task.FromResult<byte[]?>(null);

    public override Task<bool> SetDataAsync(string format, byte[] data, string? text = null) =>
        inner is { IsSupported: true } ? inner.SetDataAsync(format, data, text) : Task.FromResult(false);

    private static string NormalizeAndLimit(string text) => LimitLength(NormalizeNewlines(text));

    private static async Task<string?> TryRunWithTimeoutAsync(Task<string?> task, int timeoutMs)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            return await task.WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<bool> TryRunBoolWithTimeoutAsync(Task<bool> task, int timeoutMs)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            return await task.WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch
        {
            return false;
        }
    }

    private Task<bool> WriteGtkTextAsync(string text)
    {
        if (uiDispatcher is null || uiDispatcher.CheckAccess())
            return Task.FromResult(GtkClipboardNative.TrySetTextOnGtkThread(text));

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        uiDispatcher.Post(() =>
        {
            try { tcs.TrySetResult(GtkClipboardNative.TrySetTextOnGtkThread(text)); }
            catch { tcs.TrySetResult(false); }
        });
        return TryRunBoolWithTimeoutAsync(tcs.Task, WriteTimeoutMs);
    }

    private Task<string?> ReadGtkTextAsync()
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        void BeginRead()
        {
            try
            {
                if (!GtkClipboardNative.TryBeginReadTextOnGtkThread(tcs))
                    tcs.TrySetResult(null);
            }
            catch
            {
                tcs.TrySetResult(null);
            }
        }

        if (uiDispatcher is null || uiDispatcher.CheckAccess())
            BeginRead();
        else
            uiDispatcher.Post(BeginRead);

        return TryRunWithTimeoutAsync(tcs.Task, ReadTimeoutMs);
    }

    internal static IReadOnlyList<(string Command, string[] Args)> SelectLinuxCliWriteCandidates(
        string? waylandDisplay,
        string? x11Display)
    {
        List<(string Command, string[] Args)> candidates = [with(capacity: 3)];
        if (!string.IsNullOrWhiteSpace(waylandDisplay))
            candidates.Add(("wl-copy", ["--type", "text/plain;charset=utf-8"]));
        if (!string.IsNullOrWhiteSpace(x11Display))
        {
            candidates.Add(("xclip", ["-selection", "clipboard", "-in"]));
            candidates.Add(("xsel", ["--clipboard", "--input"]));
        }
        return candidates;
    }

    internal static IReadOnlyList<(string Command, string[] Args)> SelectLinuxCliReadCandidates(
        string? waylandDisplay,
        string? x11Display)
    {
        List<(string Command, string[] Args)> candidates = [with(capacity: 4)];
        if (!string.IsNullOrWhiteSpace(waylandDisplay))
        {
            candidates.Add(("wl-paste", ["--no-newline", "--type", "text/plain;charset=utf-8"]));
            candidates.Add(("wl-paste", ["--no-newline"]));
        }
        if (!string.IsNullOrWhiteSpace(x11Display))
        {
            candidates.Add(("xclip", ["-selection", "clipboard", "-out"]));
            candidates.Add(("xsel", ["--clipboard", "--output"]));
        }
        return candidates;
    }

    private static async Task<bool> TryWriteViaLinuxCliAsync(string text)
    {
        var candidates = SelectLinuxCliWriteCandidates(
            Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"),
            Environment.GetEnvironmentVariable("DISPLAY"));

        for (int i = 0; i < candidates.Count; i++)
        {
            var (command, args) = candidates[i];
            if (await TryRunWriteToolAsync(command, args, text).ConfigureAwait(false))
                return true;
        }

        return false;
    }

    private static async Task<string?> TryReadViaLinuxCliAsync()
    {
        var candidates = SelectLinuxCliReadCandidates(
            Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"),
            Environment.GetEnvironmentVariable("DISPLAY"));

        for (int i = 0; i < candidates.Count; i++)
        {
            var (command, args) = candidates[i];
            var text = await TryRunReadToolAsync(command, args).ConfigureAwait(false);
            if (text is not null)
                return text;
        }

        return null;
    }

    private static async Task<bool> TryRunWriteToolAsync(string fileName, string[] args, string text)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                // Do NOT redirect stdout/stderr: wl-copy and xclip fork background servers to hold the Wayland/X11
                // selection offer, and redirecting stdout/stderr keeps inherited pipes open indefinitely.
                RedirectStandardOutput = false,
                RedirectStandardError = false,
            };
            for (int i = 0; i < args.Length; i++)
                psi.ArgumentList.Add(args[i]);

            using var process = Process.Start(psi);
            if (process is null)
                return false;

            var utf8Bytes = Encoding.UTF8.GetBytes(text);
            await process.StandardInput.BaseStream.WriteAsync(utf8Bytes).ConfigureAwait(false);
            await process.StandardInput.BaseStream.FlushAsync().ConfigureAwait(false);
            process.StandardInput.Close();

            using var cts = new CancellationTokenSource(WriteTimeoutMs);
            try
            {
                await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                return process.ExitCode == 0;
            }
            catch (OperationCanceledException)
            {
                // Some clipboard daemons (e.g. xclip without fork) stay resident while holding selection;
                // treat input write as delivered without hanging the UI.
                return true;
            }
        }
        catch
        {
            return false;
        }
    }

    private static async Task<string?> TryRunReadToolAsync(string fileName, string[] args)
    {
        Process? process = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            for (int i = 0; i < args.Length; i++)
                psi.ArgumentList.Add(args[i]);

            process = Process.Start(psi);
            if (process is null)
                return null;

            using var cts = new CancellationTokenSource(ReadTimeoutMs);
            var readTask = process.StandardOutput.ReadToEndAsync(cts.Token);
            var stderrDrainTask = process.StandardError.ReadToEndAsync(cts.Token);
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            var output = await readTask.ConfigureAwait(false);
            _ = await stderrDrainTask.ConfigureAwait(false);

            return process.ExitCode == 0 ? output : null;
        }
        catch
        {
            try
            {
                if (process is { HasExited: false })
                    process.Kill(entireProcessTree: true);
            }
            catch
            {
            }
            return null;
        }
        finally
        {
            process?.Dispose();
        }
    }

    /// <summary>
    /// Native AOT-safe dynamic bindings for GTK4 (<c>GdkClipboard</c>) and GTK3 (<c>GtkClipboard</c>).
    /// Uses already-loaded GTK symbols inside the running <c>GtkPlatform</c> process so Wayland/X11
    /// clipboard requests use the active compositor seat directly with zero external tool dependencies.
    /// </summary>
    private static unsafe class GtkClipboardNative
    {
        private static readonly Lock Gate = new();
        private static bool probed;
        private static int gtkMajor; // 0 = unavailable, 3 = GTK3, 4 = GTK4

        // Shared GLib
        private static delegate* unmanaged[Cdecl]<IntPtr, void> g_free;

        // GTK4 (libgtk-4.so.1)
        private static delegate* unmanaged[Cdecl]<IntPtr> gdk_display_get_default_v4;
        private static delegate* unmanaged[Cdecl]<IntPtr, IntPtr> gdk_display_get_clipboard_v4;
        private static delegate* unmanaged[Cdecl]<IntPtr, byte*, void> gdk_clipboard_set_text_v4;
        private static delegate* unmanaged[Cdecl]<IntPtr, IntPtr, delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, void>, IntPtr, void> gdk_clipboard_read_text_async_v4;
        private static delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr*, IntPtr> gdk_clipboard_read_text_finish_v4;

        // GTK3 (libgtk-3.so.0 + libgdk-3.so.0)
        private static delegate* unmanaged[Cdecl]<byte*, int, IntPtr> gdk_atom_intern_v3;
        private static delegate* unmanaged[Cdecl]<IntPtr, IntPtr> gtk_clipboard_get_v3;
        private static delegate* unmanaged[Cdecl]<IntPtr, byte*, int, void> gtk_clipboard_set_text_v3;
        private static delegate* unmanaged[Cdecl]<IntPtr, void> gtk_clipboard_store_v3;
        private static delegate* unmanaged[Cdecl]<IntPtr, delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, void>, IntPtr, void> gtk_clipboard_request_text_v3;
        private static IntPtr gtk3ClipboardAtom;

        public static bool TryEnsureLoaded()
        {
            if (probed)
                return gtkMajor != 0;

            lock (Gate)
            {
                if (probed)
                    return gtkMajor != 0;
                probed = true;

                if (!OperatingSystem.IsLinux())
                    return false;

                if (NativeLibrary.TryLoad("libglib-2.0.so.0", out var glib) &&
                    NativeLibrary.TryGetExport(glib, "g_free", out var pFree))
                {
                    g_free = (delegate* unmanaged[Cdecl]<IntPtr, void>)pFree;
                }

                // Prefer GTK4 when GtkPlatform initialized libgtk-4.so.1 (gdk_display_get_default() != 0).
                if (NativeLibrary.TryLoad("libgtk-4.so.1", out var gtk4) &&
                    TryBindGtk4(gtk4) &&
                    gdk_display_get_default_v4() != IntPtr.Zero)
                {
                    gtkMajor = 4;
                    return true;
                }

                // Fall back to GTK3 when GtkPlatform initialized libgtk-3.so.0.
                if (NativeLibrary.TryLoad("libgtk-3.so.0", out var gtk3) &&
                    NativeLibrary.TryLoad("libgdk-3.so.0", out var gdk3) &&
                    TryBindGtk3(gtk3, gdk3))
                {
                    gtkMajor = 3;
                    return true;
                }

                return false;
            }
        }

        private static bool TryBindGtk4(IntPtr gtk4)
        {
            if (!NativeLibrary.TryGetExport(gtk4, "gdk_display_get_default", out var pDisplay) ||
                !NativeLibrary.TryGetExport(gtk4, "gdk_display_get_clipboard", out var pClip) ||
                !NativeLibrary.TryGetExport(gtk4, "gdk_clipboard_set_text", out var pSet) ||
                !NativeLibrary.TryGetExport(gtk4, "gdk_clipboard_read_text_async", out var pReadAsync) ||
                !NativeLibrary.TryGetExport(gtk4, "gdk_clipboard_read_text_finish", out var pReadFinish))
            {
                return false;
            }

            gdk_display_get_default_v4 = (delegate* unmanaged[Cdecl]<IntPtr>)pDisplay;
            gdk_display_get_clipboard_v4 = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)pClip;
            gdk_clipboard_set_text_v4 = (delegate* unmanaged[Cdecl]<IntPtr, byte*, void>)pSet;
            gdk_clipboard_read_text_async_v4 = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, void>, IntPtr, void>)pReadAsync;
            gdk_clipboard_read_text_finish_v4 = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr*, IntPtr>)pReadFinish;
            return true;
        }

        private static bool TryBindGtk3(IntPtr gtk3, IntPtr gdk3)
        {
            if (!NativeLibrary.TryGetExport(gdk3, "gdk_atom_intern", out var pAtom) ||
                !NativeLibrary.TryGetExport(gtk3, "gtk_clipboard_get", out var pGet) ||
                !NativeLibrary.TryGetExport(gtk3, "gtk_clipboard_set_text", out var pSet) ||
                !NativeLibrary.TryGetExport(gtk3, "gtk_clipboard_request_text", out var pReq))
            {
                return false;
            }

            gdk_atom_intern_v3 = (delegate* unmanaged[Cdecl]<byte*, int, IntPtr>)pAtom;
            gtk_clipboard_get_v3 = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)pGet;
            gtk_clipboard_set_text_v3 = (delegate* unmanaged[Cdecl]<IntPtr, byte*, int, void>)pSet;
            gtk_clipboard_request_text_v3 = (delegate* unmanaged[Cdecl]<IntPtr, delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, void>, IntPtr, void>)pReq;
            if (NativeLibrary.TryGetExport(gtk3, "gtk_clipboard_store", out var pStore))
                gtk_clipboard_store_v3 = (delegate* unmanaged[Cdecl]<IntPtr, void>)pStore;

            ReadOnlySpan<byte> atomName = "CLIPBOARD\0"u8;
            fixed (byte* pName = atomName)
                gtk3ClipboardAtom = gdk_atom_intern_v3(pName, 0);

            return gtk3ClipboardAtom != IntPtr.Zero && gtk_clipboard_get_v3(gtk3ClipboardAtom) != IntPtr.Zero;
        }

        public static bool TrySetTextOnGtkThread(string text)
        {
            if (gtkMajor == 4)
            {
                var display = gdk_display_get_default_v4();
                if (display == IntPtr.Zero) return false;
                var clipboard = gdk_display_get_clipboard_v4(display);
                if (clipboard == IntPtr.Zero) return false;

                int byteCount = Encoding.UTF8.GetByteCount(text);
                byte[] utf8 = new byte[byteCount + 1];
                Encoding.UTF8.GetBytes(text, utf8);
                fixed (byte* p = utf8)
                    gdk_clipboard_set_text_v4(clipboard, p);
                return true;
            }

            if (gtkMajor == 3)
            {
                var clipboard = gtk_clipboard_get_v3(gtk3ClipboardAtom);
                if (clipboard == IntPtr.Zero) return false;

                byte[] utf8 = Encoding.UTF8.GetBytes(text);
                if (utf8.Length == 0)
                {
                    byte empty = 0;
                    gtk_clipboard_set_text_v3(clipboard, &empty, 0);
                }
                else
                {
                    fixed (byte* p = utf8)
                        gtk_clipboard_set_text_v3(clipboard, p, utf8.Length);
                }

                if (gtk_clipboard_store_v3 != null)
                    gtk_clipboard_store_v3(clipboard);
                return true;
            }

            return false;
        }

        public static bool TryBeginReadTextOnGtkThread(TaskCompletionSource<string?> tcs)
        {
            if (gtkMajor == 4)
            {
                var display = gdk_display_get_default_v4();
                if (display == IntPtr.Zero) return false;
                var clipboard = gdk_display_get_clipboard_v4(display);
                if (clipboard == IntPtr.Zero) return false;

                var handle = GCHandle.Alloc(tcs);
                gdk_clipboard_read_text_async_v4(clipboard, IntPtr.Zero, &OnGtk4ReadTextReady, GCHandle.ToIntPtr(handle));
                return true;
            }

            if (gtkMajor == 3)
            {
                var clipboard = gtk_clipboard_get_v3(gtk3ClipboardAtom);
                if (clipboard == IntPtr.Zero) return false;

                var handle = GCHandle.Alloc(tcs);
                gtk_clipboard_request_text_v3(clipboard, &OnGtk3TextReceived, GCHandle.ToIntPtr(handle));
                return true;
            }

            return false;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void OnGtk4ReadTextReady(IntPtr sourceObject, IntPtr asyncResult, IntPtr userData)
        {
            if (userData == IntPtr.Zero)
                return;

            var handle = GCHandle.FromIntPtr(userData);
            try
            {
                if (handle.Target is not TaskCompletionSource<string?> tcs)
                    return;

                IntPtr error = IntPtr.Zero;
                IntPtr textPtr = gdk_clipboard_read_text_finish_v4(sourceObject, asyncResult, &error);
                if (textPtr != IntPtr.Zero)
                {
                    try
                    {
                        tcs.TrySetResult(Marshal.PtrToStringUTF8(textPtr));
                    }
                    finally
                    {
                        if (g_free != null)
                            g_free(textPtr);
                    }
                }
                else
                {
                    tcs.TrySetResult(null);
                }
            }
            catch
            {
                if (handle.Target is TaskCompletionSource<string?> tcs)
                    tcs.TrySetResult(null);
            }
            finally
            {
                if (handle.IsAllocated)
                    handle.Free();
            }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void OnGtk3TextReceived(IntPtr clipboard, IntPtr textPtr, IntPtr userData)
        {
            if (userData == IntPtr.Zero)
                return;

            var handle = GCHandle.FromIntPtr(userData);
            try
            {
                if (handle.Target is not TaskCompletionSource<string?> tcs)
                    return;

                tcs.TrySetResult(textPtr != IntPtr.Zero ? Marshal.PtrToStringUTF8(textPtr) : null);
            }
            catch
            {
                if (handle.Target is TaskCompletionSource<string?> tcs)
                    tcs.TrySetResult(null);
            }
            finally
            {
                if (handle.IsAllocated)
                    handle.Free();
            }
        }
    }
}

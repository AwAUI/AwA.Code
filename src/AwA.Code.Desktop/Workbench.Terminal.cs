using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using AwA.Arc.Terminal;
using AwA.Code.Core;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Terminal;
using AwAUI.Platform;
using AwAUI.UI;

namespace AwA.Code.Desktop;

/// <summary>
/// Detected clickable file location link extracted from terminal output text.
/// </summary>
public sealed record TerminalFileLink(
    string DisplayText,
    string RawPath,
    string ResolvedPath,
    int Line,
    int Column,
    int StartIndex,
    int Length);

/// <summary>
/// Detected OS shell profile selectable from the integrated terminal profile picker.
/// </summary>
public sealed record TerminalShellProfile(
    string Id,
    string Name,
    string ShellPath,
    IReadOnlyList<string>? Args = null,
    bool IsDefault = false);

/// <summary>
/// Reflection-free immutable snapshot of an integrated terminal instance managed by <see cref="Workbench"/>.
/// </summary>
public sealed record WorkbenchTerminalSummary(
    string TerminalId,
    string Title,
    string WorkingDirectory,
    bool IsPty,
    TerminalSessionState State,
    int? ExitCode,
    int? ProcessId,
    bool IsActive);

/// <summary>
/// Owns a single terminal instance's PTY session, VT emulation backend, serialized write channel,
/// and coalesced output feed independently of bottom-panel visibility.
/// </summary>
internal sealed class ManagedTerminalInstance : IAsyncDisposable
{
    private const int MaxCoalescedFeedBatchBytes = 64 * 1024;
    private const int MaxBatchesPerUiDrain = 4;
    private const int WriteChannelCapacity = 256;
    private const int MaxSanitizedTitleLength = 80;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private readonly record struct SerializedWriteItem(
        byte[] Payload,
        TaskCompletionSource<bool>? Completion,
        CancellationToken Cancellation);

    private readonly Workbench owner;
    private readonly Lock backendGate = new();
    private readonly Lock metadataGate = new();
    private readonly ConcurrentQueue<byte[]> pendingOutputChunks = new();
    private readonly Channel<SerializedWriteItem> writeChannel;
    private readonly CancellationTokenSource instanceCts = new();
    private readonly Task writePumpTask;

    private string currentTitle;
    private TerminalSessionState currentState;
    private int? currentExitCode;
    private int outputDrainScheduled;
    private int eventsDetached;
    private int backendDisposed;
    private long outputSequence;
    private long lastNotifiedOutputSequence;
    private Task? disposeTask;

    public ManagedTerminalInstance(
        Workbench owner,
        string terminalId,
        int sequenceNumber,
        string baseTitle,
        string initialDisplayTitle,
        string workingDirectory,
        TerminalSessionOptions launchOptions,
        ITerminalSession session,
        ManagedVtBackend backend)
    {
        this.owner = owner;
        TerminalId = terminalId;
        SequenceNumber = sequenceNumber;
        BaseTitle = baseTitle;
        WorkingDirectory = workingDirectory;
        LaunchOptions = launchOptions;
        Session = session;
        Backend = backend;

        currentTitle = initialDisplayTitle;
        currentState = session.State;
        currentExitCode = session.ExitCode;

        SessionState = new State<TerminalSessionState>(currentState);
        ExitCode = new State<int?>(currentExitCode);
        Title = new State<string>(initialDisplayTitle);

        writeChannel = Channel.CreateBounded<SerializedWriteItem>(new BoundedChannelOptions(WriteChannelCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });

        Session.OutputReceived += OnSessionOutputReceived;
        Session.Exited += OnSessionExited;
        Backend.OutputReady += OnBackendOutputReady;
        Backend.TitleChanged += OnBackendTitleChanged;

        writePumpTask = Task.Run(RunWritePumpAsync);
    }

    public string TerminalId { get; }
    public int SequenceNumber { get; }
    public string BaseTitle { get; }
    public string WorkingDirectory { get; }
    public TerminalSessionOptions LaunchOptions { get; }
    public ITerminalSession Session { get; }
    public ManagedVtBackend Backend { get; }

    public State<TerminalSessionState> SessionState { get; }
    public State<int?> ExitCode { get; }
    public State<string> Title { get; }

    public bool IsPty => Session.IsPty;
    public int? ProcessId => Session.ProcessId;
    public long OutputSequence => Volatile.Read(ref outputSequence);

    public string CurrentTitle
    {
        get
        {
            lock (metadataGate)
                return currentTitle;
        }
    }

    public TerminalSessionState CurrentState
    {
        get
        {
            var sessionState = Session.State;
            lock (metadataGate)
            {
                if (sessionState != TerminalSessionState.Created && sessionState != currentState)
                    currentState = sessionState;
                return currentState;
            }
        }
    }

    public int? CurrentExitCode
    {
        get
        {
            var sessionExit = Session.ExitCode;
            lock (metadataGate)
            {
                if (sessionExit.HasValue)
                    currentExitCode = sessionExit;
                return currentExitCode;
            }
        }
    }

    public bool IsAliveForInput => CurrentState == TerminalSessionState.Running;

    public void MarkStarted()
    {
        var sessionState = Session.State;
        var sessionExit = Session.ExitCode;
        lock (metadataGate)
        {
            currentState = sessionState;
            if (sessionExit.HasValue)
                currentExitCode = sessionExit;
        }

        owner.RunTerminalUiMutation(() =>
        {
            if (SessionState.Peek() != sessionState)
                SessionState.Value = sessionState;
            if (ExitCode.Peek() != sessionExit)
                ExitCode.Value = sessionExit;
        });
    }

    /// <summary>
    /// Enqueues raw input bytes (from <see cref="TerminalView.OnData"/> or <see cref="ITerminalBackend.OutputReady"/>)
    /// onto the single serialized write pipeline without blocking the UI thread.
    /// </summary>
    public void EnqueueRawInput(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty || !IsAliveForInput || instanceCts.IsCancellationRequested)
            return;

        var payload = data.ToArray();
        var item = new SerializedWriteItem(payload, Completion: null, CancellationToken.None);
        if (writeChannel.Writer.TryWrite(item))
            return;

        if (!owner.WindowScope.IsActive)
            return;

        owner.Tasks.Run(
            UnixPtyTerminalSession.DiagnosticCategory,
            "terminal.write_backpressure",
            async ct =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, instanceCts.Token);
                try
                {
                    await writeChannel.Writer.WriteAsync(item, linked.Token).ConfigureAwait(false);
                }
                catch (ChannelClosedException)
                {
                }
                catch (OperationCanceledException)
                {
                }
            },
            epoch: owner.WorkspaceEpoch);
    }

    /// <summary>
    /// Writes UTF-8 text through the same serialized write channel shared with keyboard input and protocol replies.
    /// </summary>
    public async Task<bool> WriteTextAsync(string text, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!IsAliveForInput || instanceCts.IsCancellationRequested)
            return false;
        if (text.Length == 0)
            return true;

        var payload = Utf8NoBom.GetBytes(text);
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = new SerializedWriteItem(payload, completion, ct);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, instanceCts.Token);
        try
        {
            await writeChannel.Writer.WriteAsync(item, linked.Token).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            return false;
        }
        catch (OperationCanceledException) when (instanceCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return false;
        }

        try
        {
            return await completion.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (instanceCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return false;
        }
    }

    public byte[] EncodeKeyForViewport(KeyEvent e)
    {
        var mods = TerminalKeyModifiers.None;
        if ((e.Modifiers & KeyModifiers.Shift) != 0) mods |= TerminalKeyModifiers.Shift;
        if ((e.Modifiers & KeyModifiers.Alt) != 0) mods |= TerminalKeyModifiers.Alt;
        if ((e.Modifiers & KeyModifiers.Control) != 0) mods |= TerminalKeyModifiers.Control;
        if ((e.Modifiers & KeyModifiers.Meta) != 0) mods |= TerminalKeyModifiers.Meta;

        lock (backendGate)
        {
            if (Volatile.Read(ref backendDisposed) != 0)
                return [];

            return Backend.EncodeKey(new TerminalKeyEvent(e.Key, mods, e.Text));
        }
    }

    public bool Resize(int columns, int rows)
    {
        // Hidden or zero-sized panels must never emit non-positive dimensions to VT or kernel PTY.
        if (columns <= 0 || rows <= 0)
            return false;

        int clampedCols = TerminalSessionOptions.ClampColumns(columns);
        int clampedRows = TerminalSessionOptions.ClampRows(rows);

        if (Volatile.Read(ref backendDisposed) != 0)
            return false;

        if (owner.UiDispatcher.CheckAccess() || !owner.UiDispatcher.IsAlive)
        {
            lock (backendGate)
            {
                if (Volatile.Read(ref backendDisposed) == 0)
                    Backend.Resize(clampedCols, clampedRows);
            }
        }
        else
        {
            owner.RunTerminalUiMutation(() =>
            {
                lock (backendGate)
                {
                    if (Volatile.Read(ref backendDisposed) == 0)
                        Backend.Resize(clampedCols, clampedRows);
                }
            });
        }

        Session.Resize(clampedCols, clampedRows);
        return true;
    }

    public void ClearScreenOnUi()
    {
        if (Volatile.Read(ref backendDisposed) != 0)
            return;

        DrainPendingOutputIntoBackend(drainAll: true);
        lock (backendGate)
        {
            if (Volatile.Read(ref backendDisposed) != 0)
                return;

            // Clear scrollback (3J), clear active viewport (2J), reset cursor home (H), preserve shell modes.
            Backend.ClearSelection();
            Backend.Feed("\x1b[0m\x1b[3J\x1b[2J\x1b[H");
            Backend.Scroll(ViewportScroll.Bottom);
            Interlocked.Increment(ref outputSequence);
        }
    }

    public (int TotalMatches, int SelectedIndex) ApplySearchOnUi(string? query)
    {
        if (Volatile.Read(ref backendDisposed) != 0)
            return (0, -1);

        if (owner.UiDispatcher.CheckAccess() || !owner.UiDispatcher.IsAlive)
            DrainPendingOutputIntoBackend(drainAll: true);

        SearchHighlights? highlights;
        lock (backendGate)
        {
            if (Volatile.Read(ref backendDisposed) != 0)
                return (0, -1);

            Backend.Search(string.IsNullOrEmpty(query) ? null : query);
            highlights = Backend.CaptureFrame().Search;
        }

        if (highlights is null || highlights.TotalMatches <= 0)
            return (0, -1);

        return ((int)highlights.TotalMatches, (int)(highlights.SelectedIndex ?? 0));
    }

    public (int TotalMatches, int SelectedIndex) NavigateSearchMatchOnUi(bool forward)
    {
        if (Volatile.Read(ref backendDisposed) != 0)
            return (0, -1);

        SearchHighlights? highlights;
        lock (backendGate)
        {
            if (Volatile.Read(ref backendDisposed) != 0)
                return (0, -1);

            // In ManagedVtBackend, matches are ordered top-to-bottom:
            // PreviousMatch() increments index (down/forward), NextMatch() decrements index (up/previous).
            if (forward)
                Backend.PreviousMatch();
            else
                Backend.NextMatch();

            highlights = Backend.CaptureFrame().Search;
        }

        if (highlights is null || highlights.TotalMatches <= 0)
            return (0, -1);

        return ((int)highlights.TotalMatches, (int)(highlights.SelectedIndex ?? 0));
    }

    public void ClearSearchOnUi()
    {
        if (Volatile.Read(ref backendDisposed) != 0)
            return;

        lock (backendGate)
        {
            if (Volatile.Read(ref backendDisposed) == 0)
                Backend.Search(null);
        }
    }

    public void ScrollByLinesOnUi(int deltaLines)
    {
        if (deltaLines == 0 || Volatile.Read(ref backendDisposed) != 0)
            return;

        lock (backendGate)
        {
            if (Volatile.Read(ref backendDisposed) == 0)
                Backend.Scroll(ViewportScroll.Lines(deltaLines));
        }
    }

    public bool SetPaletteOnUi(TerminalPalette palette)
    {
        ArgumentNullException.ThrowIfNull(palette);
        if (Volatile.Read(ref backendDisposed) != 0)
            return false;

        lock (backendGate)
        {
            if (Volatile.Read(ref backendDisposed) != 0)
                return false;

            if (ReferenceEquals(Backend.Palette, palette))
                return false;

            Backend.Palette = palette;
            return true;
        }
    }

    public string CaptureScreenText()
    {
        if (Volatile.Read(ref backendDisposed) != 0)
            return string.Empty;

        // Flush queued PTY output immediately when called on the UI thread (or before UI mount).
        if (owner.UiDispatcher.CheckAccess() || !owner.UiDispatcher.IsAlive)
            DrainPendingOutputIntoBackend(drainAll: true);

        FrameSnapshot frame;
        lock (backendGate)
        {
            if (Volatile.Read(ref backendDisposed) != 0)
                return string.Empty;

            frame = Backend.CaptureFrame();
        }

        if (frame.Rows.Length == 0)
            return string.Empty;

        var lines = new string[frame.Rows.Length];
        int lastNonEmpty = -1;
        for (int i = 0; i < frame.Rows.Length; i++)
        {
            lines[i] = frame.Rows[i].GetPlainText();
            if (lines[i].Length > 0)
                lastNonEmpty = i;
        }

        if (lastNonEmpty < 0)
            return string.Empty;

        var sb = new StringBuilder();
        for (int i = 0; i <= lastNonEmpty; i++)
        {
            if (i > 0 && (frame.Rows[i - 1].Flags & RowFlags.SoftWrapped) == 0)
                sb.Append('\n');
            sb.Append(lines[i]);
        }

        return sb.ToString();
    }

    public void DetachCallbacksSynchronously()
    {
        if (Interlocked.Exchange(ref eventsDetached, 1) != 0)
            return;

        Session.OutputReceived -= OnSessionOutputReceived;
        Session.Exited -= OnSessionExited;
        Backend.OutputReady -= OnBackendOutputReady;
        Backend.TitleChanged -= OnBackendTitleChanged;

        writeChannel.Writer.TryComplete();
        try { instanceCts.Cancel(); } catch { }
    }

    public async Task KillAndDisposeAsync(CancellationToken ct = default)
    {
        DetachCallbacksSynchronously();

        try
        {
            await Session.KillAsync(ct).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            owner.Diagnostics.RecordException(
                UnixPtyTerminalSession.DiagnosticCategory,
                "terminal.kill.failed",
                ex,
                scopeId: TerminalId);
        }

        await DisposeAsync().ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        var existing = Volatile.Read(ref disposeTask);
        if (existing is not null)
            return new ValueTask(existing);

        var created = DisposeCoreAsync();
        var raced = Interlocked.CompareExchange(ref disposeTask, created, null);
        return new ValueTask(raced ?? created);
    }

    private async Task DisposeCoreAsync()
    {
        DetachCallbacksSynchronously();

        lock (metadataGate)
        {
            currentState = TerminalSessionState.Disposed;
        }

        try
        {
            await Session.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            owner.Diagnostics.RecordException(
                UnixPtyTerminalSession.DiagnosticCategory,
                "terminal.dispose.failed",
                ex,
                scopeId: TerminalId);
        }

        try
        {
            await writePumpTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            // Ignore write-pump cancellation or shutdown timeout.
        }

        lock (backendGate)
        {
            if (Interlocked.Exchange(ref backendDisposed, 1) == 0)
                Backend.Dispose();
        }

        try { instanceCts.Dispose(); } catch { }
    }

    private void OnSessionOutputReceived(ReadOnlyMemory<byte> chunk)
    {
        if (chunk.IsEmpty || Volatile.Read(ref eventsDetached) != 0 || Volatile.Read(ref backendDisposed) != 0)
            return;

        pendingOutputChunks.Enqueue(chunk.ToArray());

        if (owner.UiDispatcher.IsAlive)
        {
            ScheduleUiOutputDrain();
            return;
        }

        // Pre-mount / headless fallback without a mounted UI tree: keep VT screen updated safely.
        DrainPendingOutputIntoBackend(drainAll: true);
    }

    private void ScheduleUiOutputDrain()
    {
        if (Volatile.Read(ref eventsDetached) != 0 || !owner.UiDispatcher.IsAlive)
            return;

        if (Interlocked.Exchange(ref outputDrainScheduled, 1) != 0)
            return;

        if (!owner.UiDispatcher.TryPost(
            DrainPendingOutputOnUi,
            expectedEpoch: null,
            category: UnixPtyTerminalSession.DiagnosticCategory,
            operationName: "terminal.output_drain"))
        {
            Interlocked.Exchange(ref outputDrainScheduled, 0);
        }
    }

    private void DrainPendingOutputOnUi()
    {
        Interlocked.Exchange(ref outputDrainScheduled, 0);
        if (Volatile.Read(ref eventsDetached) != 0 || Volatile.Read(ref backendDisposed) != 0)
            return;

        bool moreRemaining = DrainPendingOutputIntoBackend(drainAll: false);
        long currentSeq = Volatile.Read(ref outputSequence);
        if (currentSeq != Interlocked.Exchange(ref lastNotifiedOutputSequence, currentSeq))
            owner.OnTerminalOutputChangedOnUi(TerminalId);
        if (moreRemaining || !pendingOutputChunks.IsEmpty)
            ScheduleUiOutputDrain();
    }

    private bool DrainPendingOutputIntoBackend(bool drainAll)
    {
        int batches = 0;
        while (!pendingOutputChunks.IsEmpty)
        {
            if (!drainAll && batches >= MaxBatchesPerUiDrain)
                return true;

            var coalesced = DequeueCoalescedBatch(MaxCoalescedFeedBatchBytes);
            if (coalesced.Length == 0)
                break;

            lock (backendGate)
            {
                if (Volatile.Read(ref backendDisposed) != 0)
                    return false;

                Backend.Feed(coalesced);
                Interlocked.Increment(ref outputSequence);
            }

            batches++;
        }

        return !pendingOutputChunks.IsEmpty;
    }

    private byte[] DequeueCoalescedBatch(int maxBytes)
    {
        if (!pendingOutputChunks.TryDequeue(out var first))
            return [];

        if (pendingOutputChunks.IsEmpty || first.Length >= maxBytes)
            return first;

        using var ms = new MemoryStream(Math.Min(maxBytes, first.Length * 2));
        ms.Write(first, 0, first.Length);

        while (ms.Length < maxBytes && pendingOutputChunks.TryDequeue(out var next))
        {
            ms.Write(next, 0, next.Length);
        }

        return ms.ToArray();
    }

    private void OnBackendOutputReady(object? sender, byte[] replyBytes)
    {
        if (replyBytes is null || replyBytes.Length == 0 || Volatile.Read(ref eventsDetached) != 0)
            return;

        // Route VT protocol replies (e.g. DSR/CPR) into the exact same serialized write channel as user input.
        EnqueueRawInput(replyBytes);
    }

    private void OnBackendTitleChanged(object? sender, string rawTitle)
    {
        if (Volatile.Read(ref eventsDetached) != 0)
            return;

        // Treat OSC window titles as untrusted terminal data: strip control chars and clamp length.
        var sanitized = NormalizeOscTitleForDisplay(SanitizeUntrustedTitle(rawTitle));
        if (string.IsNullOrEmpty(sanitized))
            return;

        bool changed;
        lock (metadataGate)
        {
            changed = !string.Equals(currentTitle, sanitized, StringComparison.Ordinal);
            currentTitle = sanitized;
        }

        if (!changed)
            return;

        owner.RunTerminalUiMutation(() =>
        {
            if (Volatile.Read(ref eventsDetached) != 0)
                return;

            if (!string.Equals(Title.Peek(), sanitized, StringComparison.Ordinal))
                Title.Value = sanitized;
            owner.NotifyTerminalListChangedOnUi();
        });
    }

    private void OnSessionExited(int code)
    {
        lock (metadataGate)
        {
            currentState = TerminalSessionState.Exited;
            currentExitCode = code;
        }

        if (!owner.UiDispatcher.IsAlive)
        {
            DrainPendingOutputIntoBackend(drainAll: true);
            return;
        }

        owner.RunTerminalUiMutation(() =>
        {
            // Drain all trailing output bytes into ManagedVtBackend before flipping UI state to Exited.
            DrainPendingOutputIntoBackend(drainAll: true);

            if (Volatile.Read(ref eventsDetached) != 0)
                return;

            ExitCode.Value = code;
            SessionState.Value = TerminalSessionState.Exited;
            owner.NotifyTerminalListChangedOnUi();
        });
    }

    private async Task RunWritePumpAsync()
    {
        var reader = writeChannel.Reader;
        var token = instanceCts.Token;

        try
        {
            while (await reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                while (reader.TryRead(out var item))
                {
                    if (item.Cancellation.IsCancellationRequested)
                    {
                        item.Completion?.TrySetCanceled(item.Cancellation);
                        continue;
                    }

                    if (!IsAliveForInput)
                    {
                        item.Completion?.TrySetResult(false);
                        continue;
                    }

                    try
                    {
                        using var linked = item.Cancellation.CanBeCanceled
                            ? CancellationTokenSource.CreateLinkedTokenSource(token, item.Cancellation)
                            : null;
                        var writeToken = linked?.Token ?? token;
                        await Session.WriteAsync(item.Payload, writeToken).ConfigureAwait(false);
                        item.Completion?.TrySetResult(true);
                    }
                    catch (OperationCanceledException) when (item.Cancellation.IsCancellationRequested)
                    {
                        item.Completion?.TrySetCanceled(item.Cancellation);
                    }
                    catch (OperationCanceledException)
                    {
                        item.Completion?.TrySetResult(false);
                    }
                    catch (ObjectDisposedException)
                    {
                        item.Completion?.TrySetResult(false);
                    }
                    catch (Exception ex)
                    {
                        owner.Diagnostics.RecordException(
                            UnixPtyTerminalSession.DiagnosticCategory,
                            "terminal.write.failed",
                            ex,
                            scopeId: TerminalId);
                        item.Completion?.TrySetResult(false);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            while (reader.TryRead(out var remaining))
            {
                if (remaining.Cancellation.IsCancellationRequested)
                    remaining.Completion?.TrySetCanceled(remaining.Cancellation);
                else
                    remaining.Completion?.TrySetResult(false);
            }
        }
    }

    internal static string SanitizeUntrustedTitle(string? rawTitle)
    {
        if (string.IsNullOrWhiteSpace(rawTitle))
            return string.Empty;

        var sb = new StringBuilder(Math.Min(rawTitle.Length, MaxSanitizedTitleLength));
        for (int i = 0; i < rawTitle.Length && sb.Length < MaxSanitizedTitleLength; i++)
        {
            char c = rawTitle[i];
            if (char.IsControl(c))
                continue;
            sb.Append(c);
        }

        return sb.ToString().Trim();
    }

    internal static string NormalizeOscTitleForDisplay(string sanitized)
    {
        if (string.IsNullOrEmpty(sanitized))
            return string.Empty;

        // Windows ConPTY shells (cmd.exe / powershell.exe / pwsh.exe) often emit full executable paths
        // such as "C:\WINDOWS\system32\cmd.exe" as their OSC 0 title; display the clean file name instead.
        if (sanitized.Length >= 7 &&
            char.IsAsciiLetter(sanitized[0]) &&
            sanitized[1] == ':' &&
            (sanitized[2] == '\\' || sanitized[2] == '/') &&
            sanitized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            int sep = sanitized.LastIndexOfAny(['\\', '/']);
            if (sep >= 0 && sep + 1 < sanitized.Length)
                return sanitized[(sep + 1)..];
        }

        return sanitized;
    }
}

public sealed partial class Workbench
{
    private const int DefaultTerminalScrollbackLines = 4000;
    private const int MaxTerminalLinkScanLineLength = 2048;
    private const int MaxTerminalLinksPerLine = 16;
    private const int MaxVisibleTerminalLinks = 6;
    private static readonly TimeSpan TerminalLinkRegexTimeout = TimeSpan.FromMilliseconds(150);

    private static readonly Regex PythonFileLineRegex = new(
        @"File\s+[""'](?<path>[^""'\r\n]+)[""'],\s*line\s+(?<line>\d+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TerminalLinkRegexTimeout);

    private static readonly Regex DotnetStackTraceRegex = new(
        @"\bin\s+(?<path>(?:[A-Za-z]:[\\/]|[\\/\.])?[^\s:*?""<>|\r\n]+?\.[A-Za-z0-9_]{1,12}):line\s+(?<line>\d+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TerminalLinkRegexTimeout);

    private static readonly Regex MsBuildParenRegex = new(
        @"(?<![A-Za-z0-9_./\\-])(?<path>(?:[A-Za-z]:[\\/]|[\\/]|\.{1,2}[\\/])?(?:[^\s():*?""<>|\r\n]+[\\/])*[^\s():*?""<>|\r\n]+\.[A-Za-z0-9_]{1,12})\((?<line>\d+)(?:,(?<col>\d+)(?:,\d+,\d+)?)?\)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TerminalLinkRegexTimeout);

    private static readonly Regex ColonFileLineRegex = new(
        @"(?<![A-Za-z0-9_./\\:-])(?<path>(?:[A-Za-z]:[\\/]|[\\/]|\.{1,2}[\\/])?(?:[^\s():*?""<>|\r\n]+[\\/])*[^\s():*?""<>|\r\n]+\.[A-Za-z0-9_]{1,12}):(?<line>\d+)(?::(?<col>\d+))?(?![A-Za-z0-9_])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TerminalLinkRegexTimeout);

    private static readonly TerminalPalette VsCodeDarkModernTerminalPalette = CreateVsCodeDarkModernTerminalPalette();
    private static readonly TerminalPalette VsCodeLightModernTerminalPalette = CreateVsCodeLightModernTerminalPalette();
    private static readonly TerminalPalette VsCodeHighContrastTerminalPalette = CreateVsCodeHighContrastTerminalPalette();

    private readonly Lock terminalSync = new();
    private readonly List<ManagedTerminalInstance> terminalInstances = [];
    private readonly State<long> terminalListRevision = new(0);
    private readonly State<string?> activeTerminalIdState = new((string?)null);
    private readonly State<bool> terminalFindOpen = new(false);
    private readonly State<string> terminalFindQuery = new("");
    private readonly State<int> terminalFindMatchCount = new(0);
    private readonly State<int> terminalFindSelectedIndex = new(-1);
    private readonly State<long> terminalOutputRevision = new(0);
    private readonly State<long> terminalFocusRequestRevision = new(0);
    private (string TerminalId, long OutputSeq, string? WorkspaceRoot, IReadOnlyList<TerminalFileLink> Links)? cachedTerminalFileLinks;

    private Func<TerminalSessionOptions, ITerminalSession>? terminalSessionFactoryOverride;
    private TerminalSessionFactory? defaultTerminalSessionFactory;
    private string? activeTerminalId;
    private int lastKnownTerminalViewportCols;
    private int lastKnownTerminalViewportRows;
    private int nextTerminalSequence;

    internal float ResolveTerminalFontSizeOnUi() =>
        Math.Clamp(ConfigurationSnapshot.Get<int>("terminal.integrated.fontSize", fallback: 13), 8, 36);

    internal string ResolveTerminalFontFamilyOnUi()
    {
        var configured = ConfigurationSnapshot.Get<string>("terminal.integrated.fontFamily", fallback: null);
        if (!string.IsNullOrWhiteSpace(configured))
            return configured.Trim();

        return string.Join(", ", Core.Languages.CodeFontPreferences.DefaultFontFamilies);
    }

    internal string ResolveTerminalCursorStyleOnUi()
    {
        var raw = ConfigurationSnapshot.Get<string>("terminal.integrated.cursorStyle", fallback: "block") ?? "block";
        return raw.Trim().ToLowerInvariant() switch
        {
            "line" => "line",
            "underline" => "underline",
            _ => "block",
        };
    }

    internal bool ResolveTerminalCursorBlinkingOnUi() =>
        ConfigurationSnapshot.Get<bool>("terminal.integrated.cursorBlinking", fallback: true);

    internal int ResolveTerminalScrollbackOnUi() =>
        Math.Clamp(ConfigurationSnapshot.Get<int>("terminal.integrated.scrollback", fallback: 1000), 100, 50000);

    internal static string ResolveTerminalThemeKind(string? themeId)
    {
        var trimmed = themeId?.Trim();
        if (string.Equals(trimmed, "Default Light Modern", StringComparison.OrdinalIgnoreCase))
            return "light";
        if (string.Equals(trimmed, "Default High Contrast", StringComparison.OrdinalIgnoreCase))
            return "hc";
        return "dark";
    }

    internal TerminalPalette ResolveTerminalPaletteForTheme(string? themeId) =>
        ResolveTerminalThemeKind(themeId) switch
        {
            "light" => VsCodeLightModernTerminalPalette,
            "hc" => VsCodeHighContrastTerminalPalette,
            _ => VsCodeDarkModernTerminalPalette,
        };

    internal void SyncTerminalPalettesForCurrentThemeOnUi()
    {
        var expectedPalette = ResolveTerminalPaletteForTheme(EffectiveColorThemeIdOnUi);
        var snapshot = GetTerminalInstancesSnapshot();
        for (int i = 0; i < snapshot.Count; i++)
        {
            snapshot[i].SetPaletteOnUi(expectedPalette);
        }
    }

    internal void ApplyTerminalSettingsToOpenInstancesOnUi()
    {
        var style = ResolveTerminalCursorStyleOnUi();
        var blinking = ResolveTerminalCursorBlinkingOnUi();
        var palette = ResolveTerminalPaletteForTheme(EffectiveColorThemeIdOnUi);
        var snapshot = GetTerminalInstancesSnapshot();
        for (int i = 0; i < snapshot.Count; i++)
        {
            var inst = snapshot[i];
            try
            {
                inst.SetPaletteOnUi(palette);
                ApplyTerminalCursorStyleToBackend(inst.Backend, style, blinking);
            }
            catch
            {
                // Ignore if backend was concurrently disposed.
            }
        }
    }

    private static void ApplyTerminalCursorStyleToBackend(ManagedVtBackend backend, string cursorStyle, bool cursorBlinking)
    {
        // DECSCUSR CSI Ps SP q: 1/2 block (blink/steady), 3/4 underline, 5/6 bar/line.
        int ps = (cursorStyle, cursorBlinking) switch
        {
            ("line", true) => 5,
            ("line", false) => 6,
            ("underline", true) => 3,
            ("underline", false) => 4,
            (_, false) => 2,
            _ => 1,
        };
        backend.Feed($"\x1b[{ps} q");
    }
    private long nextTerminalListRevision;
    private int terminalServiceInitialized;
    private int terminalServiceDetached;
    private int autoCreateTerminalInFlight;
    private Task? terminalTeardownTask;

    // ---- Internal reactive state accessors for TerminalPanel.cs ----

    internal State<long> TerminalListRevisionState => terminalListRevision;
    internal State<string?> ActiveTerminalIdState => activeTerminalIdState;
    internal State<bool> TerminalFindOpenState => terminalFindOpen;
    internal State<string> TerminalFindQueryState => terminalFindQuery;
    internal State<int> TerminalFindMatchCountState => terminalFindMatchCount;
    internal State<int> TerminalFindSelectedIndexState => terminalFindSelectedIndex;
    internal State<long> TerminalOutputRevisionState => terminalOutputRevision;
    internal State<long> TerminalFocusRequestRevisionState => terminalFocusRequestRevision;

    public bool IsTerminalFindOpen => terminalFindOpen.Peek();
    public string TerminalFindQuery => terminalFindQuery.Peek();
    public int TerminalFindMatchCount => terminalFindMatchCount.Peek();
    public int TerminalFindSelectedMatchIndex => terminalFindSelectedIndex.Peek();

    // ---- Public reflection-free Terminal API ----

    public IReadOnlyList<WorkbenchTerminalSummary> TerminalSessions
    {
        get
        {
            lock (terminalSync)
            {
                if (terminalInstances.Count == 0)
                    return Array.Empty<WorkbenchTerminalSummary>();

                var active = activeTerminalId;
                var result = new WorkbenchTerminalSummary[terminalInstances.Count];
                for (int i = 0; i < terminalInstances.Count; i++)
                {
                    var inst = terminalInstances[i];
                    result[i] = new WorkbenchTerminalSummary(
                        TerminalId: inst.TerminalId,
                        Title: inst.CurrentTitle,
                        WorkingDirectory: inst.WorkingDirectory,
                        IsPty: inst.IsPty,
                        State: inst.CurrentState,
                        ExitCode: inst.CurrentExitCode,
                        ProcessId: inst.ProcessId,
                        IsActive: string.Equals(inst.TerminalId, active, StringComparison.Ordinal));
                }

                return result;
            }
        }
    }

    public string? ActiveTerminalId
    {
        get
        {
            lock (terminalSync)
                return activeTerminalId;
        }
    }

    /// <summary>
    /// Injects a custom <see cref="ITerminalSession"/> factory (e.g. for deterministic unit tests).
    /// Passing <c>null</c> restores the default <see cref="TerminalSessionFactory"/> (real kernel PTY on macOS/Linux).
    /// </summary>
    public void ConfigureTerminalSessionFactory(Func<TerminalSessionOptions, ITerminalSession>? factory)
    {
        lock (terminalSync)
        {
            terminalSessionFactoryOverride = factory;
        }
    }

    public async Task<string> CreateTerminalSessionAsync(
        TerminalSessionOptions? options = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        EnsureTerminalServiceInitialized();

        if (!WindowScope.IsActive || Volatile.Read(ref terminalServiceDetached) != 0)
            throw new ObjectDisposedException(nameof(Workbench));

        var sequence = Interlocked.Increment(ref nextTerminalSequence);
        var normalizedOptions = BuildNormalizedTerminalOptions(options, sequence);

        var session = CreateTerminalSessionFromFactory(normalizedOptions);
        var backend = new ManagedVtBackend(
            columns: TerminalSessionOptions.ClampColumns(session.Columns),
            rows: TerminalSessionOptions.ClampRows(session.Rows),
            maxScrollback: ResolveTerminalScrollbackOnUi())
        {
            Palette = ResolveTerminalPaletteForTheme(EffectiveColorThemeIdOnUi),
        };
        ApplyTerminalCursorStyleToBackend(backend, ResolveTerminalCursorStyleOnUi(), ResolveTerminalCursorBlinkingOnUi());

        var baseTitle = ResolveBaseTerminalTitle(normalizedOptions, session);
        var displayTitle = FormatInitialTerminalTitle(baseTitle, sequence, explicitTitle: !string.IsNullOrWhiteSpace(options?.Title));

        var instance = new ManagedTerminalInstance(
            owner: this,
            terminalId: session.TerminalId,
            sequenceNumber: sequence,
            baseTitle: baseTitle,
            initialDisplayTitle: displayTitle,
            workingDirectory: session.WorkingDirectory,
            launchOptions: normalizedOptions,
            session: session,
            backend: backend);

        try
        {
            await session.StartAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await instance.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        instance.MarkStarted();

        bool accepted = false;
        lock (terminalSync)
        {
            if (WindowScope.IsActive && Volatile.Read(ref terminalServiceDetached) == 0)
            {
                terminalInstances.Add(instance);
                activeTerminalId = instance.TerminalId;
                accepted = true;
            }
        }

        if (!accepted)
        {
            await instance.DisposeAsync().ConfigureAwait(false);
            throw new ObjectDisposedException(nameof(Workbench));
        }

        RunTerminalUiMutation(() =>
        {
            if (Volatile.Read(ref terminalServiceDetached) != 0)
                return;

            activeTerminalIdState.Value = instance.TerminalId;
            NotifyTerminalListChangedOnUi();
            RequestTerminalViewportFocusOnUi();
        });

        return instance.TerminalId;
    }

    public void SelectTerminalSession(string terminalId)
    {
        if (string.IsNullOrWhiteSpace(terminalId))
            return;

        string? resolvedId = null;
        lock (terminalSync)
        {
            for (int i = 0; i < terminalInstances.Count; i++)
            {
                if (string.Equals(terminalInstances[i].TerminalId, terminalId, StringComparison.Ordinal))
                {
                    activeTerminalId = terminalInstances[i].TerminalId;
                    resolvedId = activeTerminalId;
                    break;
                }
            }
        }

        if (resolvedId is null)
            return;

        RunTerminalUiMutation(() =>
        {
            if (Volatile.Read(ref terminalServiceDetached) != 0)
                return;

            if (!string.Equals(activeTerminalIdState.Peek(), resolvedId, StringComparison.Ordinal))
                activeTerminalIdState.Value = resolvedId;
            if (terminalFindOpen.Peek())
                SyncTerminalFindOnActiveInstanceOnUi();
            NotifyTerminalListChangedOnUi();
        });
    }

    public Task<bool> WriteToTerminalAsync(string terminalId, string text, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (string.IsNullOrWhiteSpace(terminalId))
            return Task.FromResult(false);

        var instance = FindTerminalInstance(terminalId);
        if (instance is null)
            return Task.FromResult(false);

        return instance.WriteTextAsync(text, ct);
    }

    public Task<bool> ResizeTerminalAsync(string terminalId, int columns, int rows)
    {
        if (string.IsNullOrWhiteSpace(terminalId) || columns <= 0 || rows <= 0)
            return Task.FromResult(false);

        var instance = FindTerminalInstance(terminalId);
        if (instance is null)
            return Task.FromResult(false);

        return Task.FromResult(instance.Resize(columns, rows));
    }

    public string CaptureTerminalText(string terminalId)
    {
        if (string.IsNullOrWhiteSpace(terminalId))
            return string.Empty;

        var instance = FindTerminalInstance(terminalId);
        return instance?.CaptureScreenText() ?? string.Empty;
    }

    public async Task<bool> KillTerminalSessionAsync(string terminalId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(terminalId))
            return false;

        ManagedTerminalInstance? removed = null;
        string? nextActiveId = null;

        lock (terminalSync)
        {
            var idx = FindTerminalIndexLocked(terminalId);
            if (idx < 0)
                return false;

            removed = terminalInstances[idx];
            terminalInstances.RemoveAt(idx);

            if (string.Equals(activeTerminalId, removed.TerminalId, StringComparison.Ordinal))
            {
                if (terminalInstances.Count == 0)
                {
                    activeTerminalId = null;
                }
                else
                {
                    int nextIdx = Math.Min(idx, terminalInstances.Count - 1);
                    activeTerminalId = terminalInstances[nextIdx].TerminalId;
                }
            }

            nextActiveId = activeTerminalId;
        }

        RunTerminalUiMutation(() =>
        {
            if (Volatile.Read(ref terminalServiceDetached) != 0)
                return;

            activeTerminalIdState.Value = nextActiveId;
            NotifyTerminalListChangedOnUi();
        });

        await removed.KillAndDisposeAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Restarts an existing (typically exited) terminal by spawning a brand-new session with a new <c>TerminalId</c>
    /// using the previous launch configuration, and disposing the old session.
    /// </summary>
    public async Task<string?> RestartTerminalSessionAsync(string terminalId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(terminalId))
            return null;

        ct.ThrowIfCancellationRequested();
        EnsureTerminalServiceInitialized();

        if (!WindowScope.IsActive || Volatile.Read(ref terminalServiceDetached) != 0)
            return null;

        ManagedTerminalInstance? oldInstance;
        lock (terminalSync)
        {
            var idx = FindTerminalIndexLocked(terminalId);
            if (idx < 0)
                return null;
            oldInstance = terminalInstances[idx];
        }

        var restartOptions = oldInstance.LaunchOptions with
        {
            TerminalId = null,
            Title = null,
        };

        var sequence = Interlocked.Increment(ref nextTerminalSequence);
        var normalizedOptions = BuildNormalizedTerminalOptions(restartOptions, sequence);
        var session = CreateTerminalSessionFromFactory(normalizedOptions);
        var backend = new ManagedVtBackend(
            columns: TerminalSessionOptions.ClampColumns(session.Columns),
            rows: TerminalSessionOptions.ClampRows(session.Rows),
            maxScrollback: ResolveTerminalScrollbackOnUi())
        {
            Palette = ResolveTerminalPaletteForTheme(EffectiveColorThemeIdOnUi),
        };
        ApplyTerminalCursorStyleToBackend(backend, ResolveTerminalCursorStyleOnUi(), ResolveTerminalCursorBlinkingOnUi());

        var baseTitle = ResolveBaseTerminalTitle(normalizedOptions, session);
        var displayTitle = FormatInitialTerminalTitle(baseTitle, sequence, explicitTitle: false);

        var replacement = new ManagedTerminalInstance(
            owner: this,
            terminalId: session.TerminalId,
            sequenceNumber: sequence,
            baseTitle: baseTitle,
            initialDisplayTitle: displayTitle,
            workingDirectory: session.WorkingDirectory,
            launchOptions: normalizedOptions,
            session: session,
            backend: backend);

        try
        {
            await session.StartAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await replacement.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        replacement.MarkStarted();

        bool accepted = false;
        ManagedTerminalInstance? toDispose = null;
        lock (terminalSync)
        {
            if (WindowScope.IsActive && Volatile.Read(ref terminalServiceDetached) == 0)
            {
                var idx = FindTerminalIndexLocked(oldInstance.TerminalId);
                if (idx >= 0)
                {
                    toDispose = terminalInstances[idx];
                    terminalInstances[idx] = replacement;
                }
                else
                {
                    terminalInstances.Add(replacement);
                }

                activeTerminalId = replacement.TerminalId;
                accepted = true;
            }
        }

        if (!accepted)
        {
            await replacement.DisposeAsync().ConfigureAwait(false);
            return null;
        }

        RunTerminalUiMutation(() =>
        {
            if (Volatile.Read(ref terminalServiceDetached) != 0)
                return;

            activeTerminalIdState.Value = replacement.TerminalId;
            NotifyTerminalListChangedOnUi();
        });

        if (toDispose is not null)
            await toDispose.DisposeAsync().ConfigureAwait(false);

        return replacement.TerminalId;
    }

    public void ClearActiveTerminal()
    {
        var active = GetActiveTerminalInstance();
        if (active is null)
            return;

        void DoClear()
        {
            active.ClearScreenOnUi();
            OnTerminalOutputChangedOnUi(active.TerminalId);
        }

        if (uiDispatcher.CheckAccess() || !uiDispatcher.IsAlive)
            DoClear();
        else
            RunTerminalUiMutation(DoClear);
    }

    // ---- Pro Terminal: Output Find, Clickable file:line(:col) Links & Shell Profiles ----

    public void OpenTerminalFindOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            RunTerminalUiMutation(OpenTerminalFindOnUi);
            return;
        }

        if (!terminalFindOpen.Peek())
            terminalFindOpen.Value = true;
        SyncTerminalFindOnActiveInstanceOnUi();
    }

    public void ToggleTerminalFindOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            RunTerminalUiMutation(ToggleTerminalFindOnUi);
            return;
        }

        if (terminalFindOpen.Peek())
            CloseTerminalFindOnUi();
        else
            OpenTerminalFindOnUi();
    }

    public void CloseTerminalFindOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            RunTerminalUiMutation(CloseTerminalFindOnUi);
            return;
        }

        if (terminalFindOpen.Peek())
            terminalFindOpen.Value = false;

        GetActiveTerminalInstance()?.ClearSearchOnUi();
        terminalFindMatchCount.Value = 0;
        terminalFindSelectedIndex.Value = -1;
    }

    public void SetTerminalFindQueryOnUi(string? query)
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            RunTerminalUiMutation(() => SetTerminalFindQueryOnUi(query));
            return;
        }

        var normalized = query ?? string.Empty;
        if (!string.Equals(terminalFindQuery.Peek(), normalized, StringComparison.Ordinal))
            terminalFindQuery.Value = normalized;

        SyncTerminalFindOnActiveInstanceOnUi();
    }

    public void FindNextTerminalMatchOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            RunTerminalUiMutation(FindNextTerminalMatchOnUi);
            return;
        }

        var active = GetActiveTerminalInstance();
        var query = terminalFindQuery.Peek();
        if (active is null || string.IsNullOrEmpty(query))
            return;

        if (terminalFindMatchCount.Peek() <= 0)
        {
            SyncTerminalFindOnActiveInstanceOnUi();
            return;
        }

        var (total, selected) = active.NavigateSearchMatchOnUi(forward: true);
        terminalFindMatchCount.Value = total;
        terminalFindSelectedIndex.Value = selected;
    }

    public void FindPreviousTerminalMatchOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            RunTerminalUiMutation(FindPreviousTerminalMatchOnUi);
            return;
        }

        var active = GetActiveTerminalInstance();
        var query = terminalFindQuery.Peek();
        if (active is null || string.IsNullOrEmpty(query))
            return;

        if (terminalFindMatchCount.Peek() <= 0)
        {
            SyncTerminalFindOnActiveInstanceOnUi();
            return;
        }

        var (total, selected) = active.NavigateSearchMatchOnUi(forward: false);
        terminalFindMatchCount.Value = total;
        terminalFindSelectedIndex.Value = selected;
    }

    internal void OnTerminalOutputChangedOnUi(string terminalId)
    {
        if (Volatile.Read(ref terminalServiceDetached) != 0)
            return;

        terminalOutputRevision.Value = terminalOutputRevision.Peek() + 1;
        if (terminalFindOpen.Peek() &&
            !string.IsNullOrEmpty(terminalFindQuery.Peek()) &&
            string.Equals(ActiveTerminalId, terminalId, StringComparison.Ordinal))
        {
            SyncTerminalFindOnActiveInstanceOnUi();
        }
    }

    private void SyncTerminalFindOnActiveInstanceOnUi()
    {
        var active = GetActiveTerminalInstance();
        var query = terminalFindQuery.Peek();
        if (active is null || string.IsNullOrEmpty(query))
        {
            active?.ClearSearchOnUi();
            terminalFindMatchCount.Value = 0;
            terminalFindSelectedIndex.Value = -1;
            return;
        }

        var (total, selected) = active.ApplySearchOnUi(query);
        terminalFindMatchCount.Value = total;
        terminalFindSelectedIndex.Value = selected;
    }

    /// <summary>
    /// Pure, bounded, reflection-free scanner extracting clickable <c>file:line(:col)</c> links from a terminal
    /// output line across .NET/MSBuild, .NET stack traces, GCC/TypeScript/Node/Rust/Go, and Python tracebacks.
    /// Relative paths are resolved against <paramref name="workspaceRoot"/> when provided.
    /// </summary>
    public static IReadOnlyList<TerminalFileLink> TryParseTerminalFileLinks(string? line, string? workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(line))
            return Array.Empty<TerminalFileLink>();

        string slice = line.Length > MaxTerminalLinkScanLineLength
            ? line[..MaxTerminalLinkScanLineLength]
            : line;

        var links = new List<TerminalFileLink>();
        var occupiedSpans = new List<(int Start, int End)>();

        void TryCollect(Regex regex, bool includeColGroup)
        {
            MatchCollection matches;
            try
            {
                matches = regex.Matches(slice);
            }
            catch (RegexMatchTimeoutException)
            {
                return;
            }

            for (int i = 0; i < matches.Count && links.Count < MaxTerminalLinksPerLine; i++)
            {
                var m = matches[i];
                if (!m.Success)
                    continue;

                int spanStart = m.Index;
                int spanEnd = m.Index + m.Length;
                if (HasSpanOverlap(occupiedSpans, spanStart, spanEnd))
                    continue;

                var rawPath = m.Groups["path"].Value.Trim();
                if (string.IsNullOrWhiteSpace(rawPath) ||
                    rawPath.Contains("://", StringComparison.Ordinal))
                {
                    continue;
                }

                // Skip URL authority segments like http://localhost:5000/file.js:12:3.
                if (spanStart >= 3 && slice.AsSpan(Math.Max(0, spanStart - 3), Math.Min(3, spanStart)).EndsWith("://", StringComparison.Ordinal))
                    continue;

                if (!int.TryParse(m.Groups["line"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int lineNum) ||
                    lineNum < 1)
                {
                    continue;
                }

                int colNum = 1;
                if (includeColGroup &&
                    m.Groups["col"].Success &&
                    int.TryParse(m.Groups["col"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedCol) &&
                    parsedCol >= 1)
                {
                    colNum = parsedCol;
                }

                var resolvedPath = ResolveTerminalLinkPath(rawPath, workspaceRoot);
                var display = colNum > 1
                    ? string.Create(CultureInfo.InvariantCulture, $"{Path.GetFileName(rawPath)}:{lineNum}:{colNum}")
                    : string.Create(CultureInfo.InvariantCulture, $"{Path.GetFileName(rawPath)}:{lineNum}");

                occupiedSpans.Add((spanStart, spanEnd));
                links.Add(new TerminalFileLink(
                    DisplayText: display,
                    RawPath: rawPath,
                    ResolvedPath: resolvedPath,
                    Line: lineNum,
                    Column: colNum,
                    StartIndex: spanStart,
                    Length: m.Length));
            }
        }

        // Priority order prevents partial colon matches from shadowing richer Python/.NET/MSBuild formats.
        TryCollect(PythonFileLineRegex, includeColGroup: false);
        TryCollect(DotnetStackTraceRegex, includeColGroup: false);
        TryCollect(MsBuildParenRegex, includeColGroup: true);
        TryCollect(ColonFileLineRegex, includeColGroup: true);

        if (links.Count > 1)
            links.Sort(static (a, b) => a.StartIndex.CompareTo(b.StartIndex));

        return links;
    }

    private static bool HasSpanOverlap(List<(int Start, int End)> occupied, int start, int end)
    {
        for (int i = 0; i < occupied.Count; i++)
        {
            if (start < occupied[i].End && end > occupied[i].Start)
                return true;
        }
        return false;
    }

    private static string ResolveTerminalLinkPath(string rawPath, string? workspaceRoot)
    {
        bool isWindowsDriveRooted = rawPath.Length >= 3 &&
            char.IsAsciiLetter(rawPath[0]) &&
            rawPath[1] == ':' &&
            (rawPath[2] == '\\' || rawPath[2] == '/');

        if (isWindowsDriveRooted || Path.IsPathRooted(rawPath))
            return rawPath;

        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            try
            {
                return Path.GetFullPath(Path.Combine(workspaceRoot, rawPath));
            }
            catch
            {
                return rawPath;
            }
        }

        return rawPath;
    }

    internal IReadOnlyList<TerminalFileLink> GetActiveTerminalFileLinksOnUi(ManagedTerminalInstance active)
    {
        var outputSeq = active.OutputSequence;
        var wsRoot = !string.IsNullOrWhiteSpace(active.WorkingDirectory)
            ? active.WorkingDirectory
            : WorkspaceFolderPath;

        if (cachedTerminalFileLinks is { } cached &&
            string.Equals(cached.TerminalId, active.TerminalId, StringComparison.Ordinal) &&
            cached.OutputSeq == outputSeq &&
            string.Equals(cached.WorkspaceRoot, wsRoot, StringComparison.Ordinal))
        {
            return cached.Links;
        }

        var screenText = active.CaptureScreenText();
        outputSeq = active.OutputSequence;
        if (string.IsNullOrWhiteSpace(screenText))
        {
            cachedTerminalFileLinks = (active.TerminalId, outputSeq, wsRoot, Array.Empty<TerminalFileLink>());
            return Array.Empty<TerminalFileLink>();
        }

        var lines = screenText.Split('\n');
        var collected = new List<TerminalFileLink>();
        HashSet<(string Path, int Line, int Col)> seen = new();

        for (int i = 0; i < lines.Length; i++)
        {
            var parsed = TryParseTerminalFileLinks(lines[i], wsRoot);
            for (int j = 0; j < parsed.Count; j++)
            {
                var link = parsed[j];
                if (!File.Exists(link.ResolvedPath))
                    continue;

                var fullResolved = Path.GetFullPath(link.ResolvedPath);
                if (seen.Add((fullResolved, link.Line, link.Column)))
                {
                    collected.Add(link with { ResolvedPath = fullResolved });
                }
            }
        }

        IReadOnlyList<TerminalFileLink> result = collected.Count <= MaxVisibleTerminalLinks
            ? collected
            : collected.GetRange(collected.Count - MaxVisibleTerminalLinks, MaxVisibleTerminalLinks);

        cachedTerminalFileLinks = (active.TerminalId, outputSeq, wsRoot, result);
        return result;
    }

    internal void OpenTerminalFileLinkOnUi(string resolvedPath, int line, int column)
    {
        if (string.IsNullOrWhiteSpace(resolvedPath) || !WindowScope.IsActive || !uiDispatcher.IsAlive)
            return;

        string fullPath;
        try { fullPath = Path.GetFullPath(resolvedPath); }
        catch { return; }

        if (!File.Exists(fullPath))
            return;

        int safeLine = Math.Max(1, line);
        int safeCol = Math.Max(1, column);

        Tasks.Track(
            UnixPtyTerminalSession.DiagnosticCategory,
            "terminal.open_file_link",
            NavigateToFileRangeAsync(
                new Uri(fullPath),
                startLineNumber: safeLine,
                startColumn: safeCol,
                endLineNumber: safeLine,
                endColumn: safeCol,
                selectionSource: "terminal.file_link",
                ct: WindowScope.LifetimeToken),
            WorkspaceEpoch);
    }

    /// <summary>
    /// Detects available shell executables on the current operating system for the Shell Profile picker.
    /// </summary>
    public static IReadOnlyList<TerminalShellProfile> DetectAvailableShellProfiles()
    {
        var profiles = new List<TerminalShellProfile>();
        var comparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var seenPaths = new HashSet<string>(comparer);

        void TryAdd(string? rawPath, string? displayNameOverride = null, IReadOnlyList<string>? args = null, bool isDefault = false)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
                return;

            string full;
            try { full = Path.GetFullPath(rawPath.Trim()); }
            catch { return; }

            if (!File.Exists(full) || !seenPaths.Add(full))
                return;

            var name = displayNameOverride ?? Path.GetFileNameWithoutExtension(full);
            if (string.IsNullOrWhiteSpace(name))
                name = Path.GetFileName(full);

            profiles.Add(new TerminalShellProfile(
                Id: $"{name}:{full}",
                Name: name,
                ShellPath: full,
                Args: args,
                IsDefault: isDefault));
        }

        if (OperatingSystem.IsWindows())
        {
            var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            var dirs = pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
            string[] names = ["pwsh.exe", "powershell.exe", "cmd.exe"];
            for (int n = 0; n < names.Length; n++)
            {
                for (int d = 0; d < dirs.Length; d++)
                {
                    var candidate = Path.Combine(dirs[d].Trim(), names[n]);
                    if (File.Exists(candidate))
                    {
                        TryAdd(candidate, isDefault: profiles.Count == 0);
                        break;
                    }
                }
            }
        }
        else
        {
            var envShell = Environment.GetEnvironmentVariable("SHELL");
            TryAdd(envShell, isDefault: true);

            string[] unixCandidates =
            [
                "/bin/zsh",
                "/usr/bin/zsh",
                "/opt/homebrew/bin/zsh",
                "/bin/bash",
                "/usr/bin/bash",
                "/opt/homebrew/bin/bash",
                "/bin/sh",
                "/usr/local/bin/pwsh",
                "/opt/homebrew/bin/pwsh",
                "/usr/bin/pwsh",
                "/opt/homebrew/bin/fish",
                "/usr/local/bin/fish",
                "/usr/bin/fish",
            ];

            for (int i = 0; i < unixCandidates.Length; i++)
                TryAdd(unixCandidates[i], isDefault: profiles.Count == 0);
        }

        return profiles;
    }

    internal void TriggerSelectShellProfileFromUi()
    {
        EnsureTerminalServiceInitialized();
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive || Volatile.Read(ref terminalServiceDetached) != 0)
            return;

        Tasks.Track(
            UnixPtyTerminalSession.DiagnosticCategory,
            "terminal.select_shell_profile",
            ShowShellProfileQuickPickCoreAsync(),
            WorkspaceEpoch);
    }

    private async Task ShowShellProfileQuickPickCoreAsync()
    {
        try
        {
            var profiles = DetectAvailableShellProfiles();
            if (profiles.Count == 0)
            {
                await CreateTerminalSessionAsync(options: null, WindowScope.LifetimeToken).ConfigureAwait(false);
                return;
            }

            var items = new ExtensionQuickPickItem[profiles.Count];
            for (int i = 0; i < profiles.Count; i++)
            {
                var p = profiles[i];
                items[i] = new ExtensionQuickPickItem(
                    Handle: i,
                    Label: p.Name,
                    Description: p.IsDefault ? "默认 Shell" : null,
                    Detail: p.ShellPath);
            }

            var pickResult = await ShowQuickPickAsync(
                new ExtensionQuickPickOptions(
                    Title: "选择终端配置文件",
                    PlaceHolder: "选择要启动的 Shell",
                    MatchOnDescription: true,
                    MatchOnDetail: true),
                Task.FromResult<IReadOnlyList<ExtensionQuickPickItem>>(items),
                WindowScope.LifetimeToken).ConfigureAwait(false);

            if (!pickResult.Accepted || pickResult.SelectedHandle is not { } handle ||
                handle < 0 || handle >= profiles.Count)
            {
                return;
            }

            var chosen = profiles[handle];
            OpenTerminalPanel();
            await CreateTerminalSessionAsync(
                new TerminalSessionOptions
                {
                    ShellPath = chosen.ShellPath,
                    Args = chosen.Args,
                    Title = chosen.Name,
                },
                WindowScope.LifetimeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(
                UnixPtyTerminalSession.DiagnosticCategory,
                "terminal.select_shell_profile_failed",
                ex,
                scopeId: WindowId.Value,
                epoch: WorkspaceEpoch);
            Post(() => error.Value = $"启动所选 Shell 失败: {ex.Message}");
        }
    }

    public void OpenTerminalPanel()
    {
        EnsureTerminalServiceInitialized();
        OpenBottomPanelTab(TerminalBottomPanelTabId);
    }

    public void ToggleTerminalPanel()
    {
        EnsureTerminalServiceInitialized();
        ToggleBottomPanelTab(TerminalBottomPanelTabId);
    }

    // ---- Parallel P5-SHELL-WIRING partial hook implementations ----

    partial void InitializeTerminalService()
    {
        EnsureTerminalServiceInitialized();
    }

    partial void DetachTerminalServiceOnTeardown()
    {
        if (Interlocked.Exchange(ref terminalServiceDetached, 1) != 0)
            return;

        ManagedTerminalInstance[] snapshot;
        lock (terminalSync)
        {
            snapshot = terminalInstances.ToArray();
        }

        for (int i = 0; i < snapshot.Length; i++)
            snapshot[i].DetachCallbacksSynchronously();
    }

    partial void BuildTerminalPanelBody(ref Node? body)
    {
        EnsureTerminalServiceInitialized();
        body = new TerminalPanel(this);
    }

    partial void BuildTerminalPanelHeaderActions(ref Node? actions)
    {
        EnsureTerminalServiceInitialized();
        actions = new TerminalPanelHeaderActions(this);
    }

    partial void EnsureDefaultTerminalCreatedFromUi() => EnsureDefaultTerminalCreatedCoreOnUi();

    internal void EnsureDefaultTerminalCreatedCoreOnUi()
    {
        EnsureTerminalServiceInitialized();
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive || Volatile.Read(ref terminalServiceDetached) != 0)
            return;

        if (GetTerminalSessionCount() == 0)
        {
            if (Interlocked.CompareExchange(ref autoCreateTerminalInFlight, 1, 0) == 0)
                TriggerCreateTerminalSessionCore(clearAutoCreateFlag: true);
        }
        else
        {
            RunTerminalUiMutation(RequestTerminalViewportFocusOnUi);
        }
    }

    partial void HandleToggleTerminalCommand()
    {
        EnsureTerminalServiceInitialized();
        RunTerminalUiMutation(() =>
        {
            ToggleBottomPanelTab(TerminalBottomPanelTabId);
            if (IsBottomPanelOpen &&
                string.Equals(ActiveBottomPanelTab, TerminalBottomPanelTabId, StringComparison.Ordinal))
            {
                EnsureDefaultTerminalCreatedCoreOnUi();
            }
        });
    }

    partial void HandleNewTerminalCommand()
    {
        EnsureTerminalServiceInitialized();
        RunTerminalUiMutation(() =>
        {
            OpenBottomPanelTab(TerminalBottomPanelTabId);
            TriggerCreateTerminalSessionCore(clearAutoCreateFlag: false);
        });
    }

    // ---- Internal helpers for TerminalPanel.cs ----

    internal IReadOnlyList<ManagedTerminalInstance> GetTerminalInstancesSnapshot()
    {
        lock (terminalSync)
            return terminalInstances.Count == 0 ? Array.Empty<ManagedTerminalInstance>() : terminalInstances.ToArray();
    }

    internal ManagedTerminalInstance? GetActiveTerminalInstance()
    {
        lock (terminalSync)
        {
            if (terminalInstances.Count == 0)
                return null;

            if (!string.IsNullOrEmpty(activeTerminalId))
            {
                for (int i = 0; i < terminalInstances.Count; i++)
                {
                    if (string.Equals(terminalInstances[i].TerminalId, activeTerminalId, StringComparison.Ordinal))
                        return terminalInstances[i];
                }
            }

            return terminalInstances[0];
        }
    }

    internal void RecordKnownViewportGrid(int columns, int rows)
    {
        if (columns <= 0 || rows <= 0)
            return;

        lock (terminalSync)
        {
            lastKnownTerminalViewportCols = TerminalSessionOptions.ClampColumns(columns);
            lastKnownTerminalViewportRows = TerminalSessionOptions.ClampRows(rows);
        }
    }

    internal void SyncTerminalViewportSizeOnUi(string terminalId, int columns, int rows)
    {
        if (columns <= 0 || rows <= 0 || string.IsNullOrWhiteSpace(terminalId))
            return;

        var instance = FindTerminalInstance(terminalId);
        instance?.Resize(columns, rows);
    }

    internal void TriggerCreateTerminalSessionFromUi() =>
        TriggerCreateTerminalSessionCore(clearAutoCreateFlag: false);

    internal void TriggerKillActiveTerminalFromUi()
    {
        var activeId = ActiveTerminalId;
        if (!string.IsNullOrEmpty(activeId))
            TriggerKillTerminalFromUi(activeId);
    }

    internal void TriggerCloseActiveTerminalFromUi() => TriggerKillActiveTerminalFromUi();

    internal void RequestTerminalViewportFocusOnUi()
    {
        if (Volatile.Read(ref terminalServiceDetached) != 0)
            return;

        terminalFocusRequestRevision.Value = terminalFocusRequestRevision.Peek() + 1;
    }

    internal void TriggerKillTerminalFromUi(string terminalId)
    {
        if (string.IsNullOrWhiteSpace(terminalId) || !WindowScope.IsActive || !uiDispatcher.IsAlive)
            return;

        Tasks.Track(
            UnixPtyTerminalSession.DiagnosticCategory,
            "terminal.kill",
            KillTerminalSessionSafeAsync(terminalId),
            WorkspaceEpoch);
    }

    internal void TriggerRestartTerminalFromUi(string terminalId)
    {
        if (string.IsNullOrWhiteSpace(terminalId) || !WindowScope.IsActive || !uiDispatcher.IsAlive)
            return;

        Tasks.Track(
            UnixPtyTerminalSession.DiagnosticCategory,
            "terminal.restart",
            RestartTerminalSessionSafeAsync(terminalId),
            WorkspaceEpoch);
    }

    internal void NotifyTerminalListChangedOnUi()
    {
        if (Volatile.Read(ref terminalServiceDetached) != 0)
            return;

        terminalListRevision.Value = Interlocked.Increment(ref nextTerminalListRevision);
    }

    internal void RunTerminalUiMutation(Action action)
    {
        if (uiDispatcher.CheckAccess())
            action();
        else if (uiDispatcher.IsAlive)
            Post(action);
    }

    // ---- Private lifecycle, factory & normalization helpers ----

    private void EnsureTerminalServiceInitialized()
    {
        if (Interlocked.Exchange(ref terminalServiceInitialized, 1) != 0)
            return;

        ArcTerminalControls.Register();
        WindowScope.RegisterAsyncDisposable(new TerminalServiceAsyncDisposable(this), "terminal_service");
    }

    private void TriggerCreateTerminalSessionCore(bool clearAutoCreateFlag)
    {
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive || Volatile.Read(ref terminalServiceDetached) != 0)
        {
            if (clearAutoCreateFlag)
                Interlocked.Exchange(ref autoCreateTerminalInFlight, 0);
            return;
        }

        Tasks.Track(
            UnixPtyTerminalSession.DiagnosticCategory,
            "terminal.create",
            CreateTerminalSessionSafeAsync(clearAutoCreateFlag),
            WorkspaceEpoch);
    }

    private async Task CreateTerminalSessionSafeAsync(bool clearAutoCreateFlag)
    {
        try
        {
            await CreateTerminalSessionAsync(options: null, WindowScope.LifetimeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(
                UnixPtyTerminalSession.DiagnosticCategory,
                "terminal.create.failed",
                ex,
                scopeId: WindowId.Value,
                epoch: WorkspaceEpoch);
            Post(() => error.Value = $"无法启动终端: {ex.Message}");
        }
        finally
        {
            if (clearAutoCreateFlag)
                Interlocked.Exchange(ref autoCreateTerminalInFlight, 0);
        }
    }

    private async Task KillTerminalSessionSafeAsync(string terminalId)
    {
        try
        {
            var killed = await KillTerminalSessionAsync(terminalId, WindowScope.LifetimeToken).ConfigureAwait(false);
            if (killed && GetTerminalSessionCount() == 0 && WindowScope.IsActive && uiDispatcher.IsAlive)
            {
                RunTerminalUiMutation(() =>
                {
                    if (GetTerminalSessionCount() == 0 &&
                        bottomPanelOpen.Peek() &&
                        string.Equals(activeBottomPanelTab.Peek(), TerminalBottomPanelTabId, StringComparison.Ordinal))
                    {
                        CloseBottomPanel();
                    }
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(
                UnixPtyTerminalSession.DiagnosticCategory,
                "terminal.kill.ui_failed",
                ex,
                scopeId: terminalId);
            Post(() => error.Value = $"终止终端失败: {ex.Message}");
        }
    }

    private async Task RestartTerminalSessionSafeAsync(string terminalId)
    {
        try
        {
            await RestartTerminalSessionAsync(terminalId, WindowScope.LifetimeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(
                UnixPtyTerminalSession.DiagnosticCategory,
                "terminal.restart.failed",
                ex,
                scopeId: terminalId);
            Post(() => error.Value = $"重启终端失败: {ex.Message}");
        }
    }

    private ITerminalSession CreateTerminalSessionFromFactory(TerminalSessionOptions normalizedOptions)
    {
        Func<TerminalSessionOptions, ITerminalSession>? factoryOverride;
        TerminalSessionFactory? defaultFactory;

        lock (terminalSync)
        {
            factoryOverride = terminalSessionFactoryOverride;
            defaultFactory = defaultTerminalSessionFactory ??= new TerminalSessionFactory(Diagnostics);
        }

        return factoryOverride is not null
            ? factoryOverride(normalizedOptions)
            : defaultFactory.Create(normalizedOptions);
    }

    private TerminalSessionOptions BuildNormalizedTerminalOptions(TerminalSessionOptions? input, int sequence)
    {
        var workingDirectory = ResolveTerminalWorkingDirectory(input?.WorkingDirectory);

        int defaultCols;
        int defaultRows;
        lock (terminalSync)
        {
            defaultCols = lastKnownTerminalViewportCols > 0
                ? lastKnownTerminalViewportCols
                : TerminalSessionOptions.DefaultColumns;
            defaultRows = lastKnownTerminalViewportRows > 0
                ? lastKnownTerminalViewportRows
                : TerminalSessionOptions.DefaultRows;
        }

        int initialCols = input is not null
            ? TerminalSessionOptions.ClampColumns(input.InitialColumns)
            : defaultCols;
        int initialRows = input is not null
            ? TerminalSessionOptions.ClampRows(input.InitialRows)
            : defaultRows;

        var terminalId = string.IsNullOrWhiteSpace(input?.TerminalId)
            ? $"term-{sequence.ToString(CultureInfo.InvariantCulture)}-{Guid.NewGuid().ToString("N")[..8]}"
            : input.TerminalId.Trim();

        return new TerminalSessionOptions
        {
            TerminalId = terminalId,
            Title = input?.Title,
            ShellPath = input?.ShellPath,
            Args = input?.Args,
            WorkingDirectory = workingDirectory,
            InitialColumns = initialCols,
            InitialRows = initialRows,
            Environment = input?.Environment,
            OutputQueueCapacity = input?.OutputQueueCapacity ?? TerminalSessionOptions.DefaultOutputQueueCapacity,
            InputQueueCapacity = input?.InputQueueCapacity ?? TerminalSessionOptions.DefaultInputQueueCapacity,
            GracefulShutdownTimeout = input?.GracefulShutdownTimeout ?? TimeSpan.FromMilliseconds(1500),
        };
    }

    private string ResolveTerminalWorkingDirectory(string? explicitDirectory)
    {
        if (!string.IsNullOrWhiteSpace(explicitDirectory))
            return TerminalShellResolver.ValidateWorkingDirectory(explicitDirectory);

        string?[] candidates =
        [
            WorkspaceFolderPath,
            WorkspaceScope?.WorkspaceRootPath,
            ResolveDirectoryFromInitialPath(initialPath),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Directory.GetCurrentDirectory(),
        ];

        for (int i = 0; i < candidates.Length; i++)
        {
            var candidate = candidates[i];
            if (string.IsNullOrWhiteSpace(candidate))
                continue;

            try
            {
                return TerminalShellResolver.ValidateWorkingDirectory(candidate);
            }
            catch
            {
                // Fall through to the next safe directory candidate.
            }
        }

        return TerminalShellResolver.ValidateWorkingDirectory(Path.GetTempPath());
    }

    private static string? ResolveDirectoryFromInitialPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        try
        {
            var full = Path.GetFullPath(path);
            if (Directory.Exists(full))
                return full;
            return Path.GetDirectoryName(full);
        }
        catch
        {
            return null;
        }
    }

    private static string ResolveBaseTerminalTitle(TerminalSessionOptions normalizedOptions, ITerminalSession session)
    {
        if (!string.IsNullOrWhiteSpace(normalizedOptions.Title))
        {
            var sanitized = ManagedTerminalInstance.SanitizeUntrustedTitle(normalizedOptions.Title);
            if (!string.IsNullOrEmpty(sanitized))
                return sanitized;
        }

        if (!string.IsNullOrWhiteSpace(session.Title))
        {
            var sanitized = ManagedTerminalInstance.SanitizeUntrustedTitle(session.Title);
            if (!string.IsNullOrEmpty(sanitized))
                return sanitized;
        }

        if (!string.IsNullOrWhiteSpace(normalizedOptions.ShellPath))
        {
            var name = Path.GetFileName(normalizedOptions.ShellPath);
            if (!string.IsNullOrWhiteSpace(name))
                return name;
        }

        return "terminal";
    }

    private static string FormatInitialTerminalTitle(string baseTitle, int sequence, bool explicitTitle) =>
        explicitTitle || sequence <= 1
            ? baseTitle
            : $"{baseTitle} ({sequence.ToString(CultureInfo.InvariantCulture)})";

    private int GetTerminalSessionCount()
    {
        lock (terminalSync)
            return terminalInstances.Count;
    }

    private ManagedTerminalInstance? FindTerminalInstance(string terminalId)
    {
        lock (terminalSync)
        {
            var idx = FindTerminalIndexLocked(terminalId);
            return idx >= 0 ? terminalInstances[idx] : null;
        }
    }

    private int FindTerminalIndexLocked(string terminalId)
    {
        for (int i = 0; i < terminalInstances.Count; i++)
        {
            if (string.Equals(terminalInstances[i].TerminalId, terminalId, StringComparison.Ordinal))
                return i;
        }

        return -1;
    }

    private Task DisposeAllTerminalsAsync()
    {
        var existing = Volatile.Read(ref terminalTeardownTask);
        if (existing is not null)
            return existing;

        var created = DisposeAllTerminalsCoreAsync();
        var raced = Interlocked.CompareExchange(ref terminalTeardownTask, created, null);
        return raced ?? created;
    }

    private async Task DisposeAllTerminalsCoreAsync()
    {
        Interlocked.Exchange(ref terminalServiceDetached, 1);

        ManagedTerminalInstance[] toDispose;
        lock (terminalSync)
        {
            toDispose = terminalInstances.ToArray();
            terminalInstances.Clear();
            activeTerminalId = null;
        }

        if (toDispose.Length == 0)
            return;

        var disposeTasks = new Task[toDispose.Length];
        for (int i = 0; i < toDispose.Length; i++)
            disposeTasks[i] = toDispose[i].DisposeAsync().AsTask();

        try
        {
            await Task.WhenAll(disposeTasks).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(
                UnixPtyTerminalSession.DiagnosticCategory,
                "terminal.teardown.failed",
                ex,
                scopeId: WindowId.Value,
                epoch: WindowEpoch);
        }
    }

    private static TerminalPalette CreateVsCodeDarkModernTerminalPalette()
    {
        var colors = TerminalPalette.CreateDefault256();
        // VS Code Dark Modern ANSI 16 palette.
        colors[0] = new TerminalRgb(0x00, 0x00, 0x00);
        colors[1] = new TerminalRgb(0xCD, 0x31, 0x31);
        colors[2] = new TerminalRgb(0x0D, 0xBC, 0x79);
        colors[3] = new TerminalRgb(0xE5, 0xE5, 0x10);
        colors[4] = new TerminalRgb(0x24, 0x72, 0xC8);
        colors[5] = new TerminalRgb(0xBC, 0x3F, 0xBC);
        colors[6] = new TerminalRgb(0x11, 0xA8, 0xCD);
        colors[7] = new TerminalRgb(0xE5, 0xE5, 0xE5);
        colors[8] = new TerminalRgb(0x66, 0x66, 0x66);
        colors[9] = new TerminalRgb(0xF1, 0x4C, 0x4C);
        colors[10] = new TerminalRgb(0x23, 0xD1, 0x8B);
        colors[11] = new TerminalRgb(0xF5, 0xF5, 0x43);
        colors[12] = new TerminalRgb(0x3B, 0x8E, 0xEA);
        colors[13] = new TerminalRgb(0xD6, 0x70, 0xD6);
        colors[14] = new TerminalRgb(0x29, 0xB8, 0xDB);
        colors[15] = new TerminalRgb(0xE5, 0xE5, 0xE5);

        return new TerminalPalette
        {
            Background = new TerminalRgb(0x1F, 0x1F, 0x1F),
            Foreground = new TerminalRgb(0xCC, 0xCC, 0xCC),
            Cursor = new TerminalRgb(0xAE, 0xAF, 0xAD),
            SelectionBackground = new TerminalRgb(0x26, 0x4F, 0x78),
            Colors = colors,
        };
    }

    private static TerminalPalette CreateVsCodeLightModernTerminalPalette()
    {
        var colors = TerminalPalette.CreateDefault256();
        // Official VS Code Light Modern ANSI 16 palette (high-contrast on #ffffff).
        colors[0] = new TerminalRgb(0x00, 0x00, 0x00);  // Black
        colors[1] = new TerminalRgb(0xCD, 0x31, 0x31);  // Red
        colors[2] = new TerminalRgb(0x10, 0x7C, 0x10);  // Green
        colors[3] = new TerminalRgb(0x94, 0x98, 0x00);  // Yellow
        colors[4] = new TerminalRgb(0x04, 0x51, 0xA5);  // Blue
        colors[5] = new TerminalRgb(0xBC, 0x05, 0xBC);  // Magenta
        colors[6] = new TerminalRgb(0x05, 0x98, 0xBC);  // Cyan
        colors[7] = new TerminalRgb(0x55, 0x55, 0x55);  // White
        colors[8] = new TerminalRgb(0x66, 0x66, 0x66);  // Bright Black
        colors[9] = new TerminalRgb(0xB5, 0x20, 0x0D);  // Bright Red
        colors[10] = new TerminalRgb(0x14, 0x8F, 0x14); // Bright Green
        colors[11] = new TerminalRgb(0x9E, 0x82, 0x00); // Bright Yellow
        colors[12] = new TerminalRgb(0x00, 0x66, 0xBF); // Bright Blue
        colors[13] = new TerminalRgb(0x9F, 0x00, 0x9F); // Bright Magenta
        colors[14] = new TerminalRgb(0x00, 0x7E, 0x9E); // Bright Cyan
        colors[15] = new TerminalRgb(0x71, 0x71, 0x71); // Bright White

        return new TerminalPalette
        {
            Background = new TerminalRgb(0xFF, 0xFF, 0xFF),
            Foreground = new TerminalRgb(0x3B, 0x3B, 0x3B),
            Cursor = new TerminalRgb(0x3B, 0x3B, 0x3B),
            SelectionBackground = new TerminalRgb(0xAD, 0xD6, 0xFF),
            Colors = colors,
        };
    }

    private static TerminalPalette CreateVsCodeHighContrastTerminalPalette()
    {
        var colors = TerminalPalette.CreateDefault256();
        // Official VS Code High Contrast Dark ANSI 16 palette (vibrant on #000000).
        colors[0] = new TerminalRgb(0x00, 0x00, 0x00);  // Black
        colors[1] = new TerminalRgb(0xCD, 0x00, 0x00);  // Red
        colors[2] = new TerminalRgb(0x00, 0xCD, 0x00);  // Green
        colors[3] = new TerminalRgb(0xCD, 0xCD, 0x00);  // Yellow
        colors[4] = new TerminalRgb(0x3B, 0x8E, 0xEA);  // Blue
        colors[5] = new TerminalRgb(0xCD, 0x00, 0xCD);  // Magenta
        colors[6] = new TerminalRgb(0x00, 0xCD, 0xCD);  // Cyan
        colors[7] = new TerminalRgb(0xE5, 0xE5, 0xE5);  // White
        colors[8] = new TerminalRgb(0x7F, 0x7F, 0x7F);  // Bright Black
        colors[9] = new TerminalRgb(0xFF, 0x00, 0x00);  // Bright Red
        colors[10] = new TerminalRgb(0x00, 0xFF, 0x00); // Bright Green
        colors[11] = new TerminalRgb(0xFF, 0xFF, 0x00); // Bright Yellow
        colors[12] = new TerminalRgb(0x5C, 0x9E, 0xFF); // Bright Blue
        colors[13] = new TerminalRgb(0xFF, 0x00, 0xFF); // Bright Magenta
        colors[14] = new TerminalRgb(0x00, 0xFF, 0xFF); // Bright Cyan
        colors[15] = new TerminalRgb(0xFF, 0xFF, 0xFF); // Bright White

        return new TerminalPalette
        {
            Background = new TerminalRgb(0x00, 0x00, 0x00),
            Foreground = new TerminalRgb(0xFF, 0xFF, 0xFF),
            Cursor = new TerminalRgb(0xFF, 0xFF, 0xFF),
            SelectionBackground = new TerminalRgb(0x26, 0x4F, 0x78),
            Colors = colors,
        };
    }

    private sealed class TerminalServiceAsyncDisposable(Workbench owner) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => new(owner.DisposeAllTerminalsAsync());
    }
}

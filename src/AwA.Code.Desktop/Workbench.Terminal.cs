using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using AwA.Arc.Terminal;
using AwA.Code.Core;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Terminal;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;

namespace AwA.Code.Desktop;

/// <summary>
/// Request payload for opening the integrated terminal right-click context menu.
/// </summary>
public sealed record TerminalContextMenuRequest(string TerminalId, Point Position);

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
/// Detected clickable HTTP/HTTPS URL link extracted from terminal output text.
/// </summary>
public sealed record TerminalWebLink(
    string Url,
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
    internal const int MaxPendingOutputBytes = 4 * 1024 * 1024;
    private const int WriteChannelCapacity = 256;
    private const int MaxSanitizedTitleLength = 80;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private readonly record struct PooledChunk(byte[] Buffer, int Length);

    private readonly record struct SerializedWriteItem(
        byte[] Payload,
        TaskCompletionSource<bool>? Completion,
        CancellationToken Cancellation);

    private readonly Workbench owner;
    private readonly Lock backendGate = new();
    private readonly Lock metadataGate = new();
    private readonly ConcurrentQueue<PooledChunk> pendingOutputChunks = new();
    private readonly Channel<SerializedWriteItem> writeChannel;
    private readonly CancellationTokenSource instanceCts = new();
    private readonly Task writePumpTask;

    private string currentTitle;
    private bool hasCustomTitle;
    private TerminalSessionState currentState;
    private int? currentExitCode;
    private int outputDrainScheduled;
    private int eventsDetached;
    private int backendDisposed;
    private long pendingOutputBytes;
    private int droppedOutputChunkCount;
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
    internal long PendingOutputBytes => Volatile.Read(ref pendingOutputBytes);
    internal int DroppedOutputChunkCount => Volatile.Read(ref droppedOutputChunkCount);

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
        if (TerminalPanel.IsBareModifierKey(e))
            return [];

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

    public void SelectAllOnUi()
    {
        if (Volatile.Read(ref backendDisposed) != 0)
            return;

        if (owner.UiDispatcher.CheckAccess() || !owner.UiDispatcher.IsAlive)
            DrainPendingOutputIntoBackend(drainAll: true);

        lock (backendGate)
        {
            if (Volatile.Read(ref backendDisposed) == 0)
                Backend.Select(SelectionRequest.All());
        }
    }

    public string GetSelectedOrActiveLineTextOnUi()
    {
        if (Volatile.Read(ref backendDisposed) != 0)
            return string.Empty;

        if (owner.UiDispatcher.CheckAccess() || !owner.UiDispatcher.IsAlive)
            DrainPendingOutputIntoBackend(drainAll: true);

        lock (backendGate)
        {
            if (Volatile.Read(ref backendDisposed) != 0)
                return string.Empty;

            var selected = Backend.GetSelectedText(TextFormat.Plain);
            if (!string.IsNullOrEmpty(selected))
                return selected;

            var frame = Backend.CaptureFrame();
            if (frame.Rows.Length == 0)
                return string.Empty;

            int cursorRow = Math.Clamp(frame.Cursor.Row, 0, frame.Rows.Length - 1);
            for (int r = cursorRow; r >= 0; r--)
            {
                var lineText = frame.Rows[r].GetPlainText().TrimEnd();
                if (lineText.Length > 0)
                    return lineText;
            }

            return string.Empty;
        }
    }

    public void SetCustomTitleOnUi(string? newTitle)
    {
        var sanitized = SanitizeUntrustedTitle(newTitle);
        string resolvedTitle;
        lock (metadataGate)
        {
            if (string.IsNullOrEmpty(sanitized))
            {
                hasCustomTitle = false;
                resolvedTitle = SequenceNumber <= 1
                    ? BaseTitle
                    : $"{BaseTitle} ({SequenceNumber.ToString(CultureInfo.InvariantCulture)})";
            }
            else
            {
                hasCustomTitle = true;
                resolvedTitle = sanitized;
            }

            currentTitle = resolvedTitle;
        }

        owner.RunTerminalUiMutation(() =>
        {
            if (Volatile.Read(ref eventsDetached) != 0)
                return;

            if (!string.Equals(Title.Peek(), resolvedTitle, StringComparison.Ordinal))
                Title.Value = resolvedTitle;
            owner.NotifyTerminalListChangedOnUi();
        });
    }

    public string CaptureScreenText()
    {
        if (Volatile.Read(ref backendDisposed) != 0)
            return string.Empty;

        // Flush queued PTY output immediately when called on the UI thread (or before UI mount).
        if (owner.UiDispatcher.CheckAccess() || !owner.UiDispatcher.IsAlive)
        {
            DrainPendingOutputIntoBackend(drainAll: true);
            if (owner.UiDispatcher.CheckAccess())
            {
                long currentSeq = Volatile.Read(ref outputSequence);
                if (currentSeq != Interlocked.Exchange(ref lastNotifiedOutputSequence, currentSeq))
                    owner.OnTerminalOutputChangedOnUi(TerminalId);
            }
        }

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

    public string CaptureRowPlainText(int rowIndex)
    {
        if (rowIndex < 0 || Volatile.Read(ref backendDisposed) != 0)
            return string.Empty;

        lock (backendGate)
        {
            if (Volatile.Read(ref backendDisposed) != 0)
                return string.Empty;

            var frame = Backend.CaptureFrame();
            if ((uint)rowIndex >= (uint)frame.Rows.Length)
                return string.Empty;

            return frame.Rows[rowIndex].GetPlainText();
        }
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

        DiscardPendingOutputChunks();

        try { instanceCts.Dispose(); } catch { }
    }

    private void OnSessionOutputReceived(ReadOnlyMemory<byte> chunk)
    {
        if (chunk.IsEmpty || Volatile.Read(ref eventsDetached) != 0 || Volatile.Read(ref backendDisposed) != 0)
            return;

        var span = chunk.Span;
        if (span.Length > MaxPendingOutputBytes)
            span = span.Slice(span.Length - MaxPendingOutputBytes);

        var rented = ArrayPool<byte>.Shared.Rent(span.Length);
        span.CopyTo(rented.AsSpan(0, span.Length));
        pendingOutputChunks.Enqueue(new PooledChunk(rented, span.Length));

        long totalBytes = Interlocked.Add(ref pendingOutputBytes, span.Length);
        while (totalBytes > MaxPendingOutputBytes && pendingOutputChunks.TryDequeue(out var dropped))
        {
            totalBytes = Interlocked.Add(ref pendingOutputBytes, -dropped.Length);
            ArrayPool<byte>.Shared.Return(dropped.Buffer);
            Interlocked.Increment(ref droppedOutputChunkCount);
        }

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

            int batchBytes = 0;
            bool fedAny = false;
            lock (backendGate)
            {
                if (Volatile.Read(ref backendDisposed) != 0)
                {
                    DiscardPendingOutputChunks();
                    return false;
                }

                while (batchBytes < MaxCoalescedFeedBatchBytes &&
                       pendingOutputChunks.TryDequeue(out var chunk))
                {
                    Interlocked.Add(ref pendingOutputBytes, -chunk.Length);
                    try
                    {
                        Backend.Feed(chunk.Buffer.AsSpan(0, chunk.Length));
                        batchBytes += chunk.Length;
                        fedAny = true;
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(chunk.Buffer);
                    }
                }

                if (fedAny)
                    Interlocked.Increment(ref outputSequence);
            }

            if (!fedAny)
                break;

            batches++;
        }

        return !pendingOutputChunks.IsEmpty;
    }

    private void DiscardPendingOutputChunks()
    {
        while (pendingOutputChunks.TryDequeue(out var leftover))
        {
            Interlocked.Add(ref pendingOutputBytes, -leftover.Length);
            ArrayPool<byte>.Shared.Return(leftover.Buffer);
        }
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
            if (hasCustomTitle)
                return;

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
    private const int MaxTerminalsPerSplitGroup = 4;
    private const int MaxTerminalLinkScanLineLength = 2048;
    private const int MaxTerminalLinksPerLine = 16;
    private const int MaxVisibleTerminalLinks = 6;
    internal const int TerminalLinkScanDebounceMs = 300;
    internal const double MinTerminalSplitPaneWeight = 0.15;
    internal const double MaxTerminalSplitPaneWeight = 0.85;

    [GeneratedRegex(
        @"File\s+[""'](?<path>[^""'\r\n]+)[""'],\s*line\s+(?<line>\d+)",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 150)]
    private static partial Regex PythonFileLineRegex();

    [GeneratedRegex(
        @"\bin\s+(?<path>(?:[A-Za-z]:[\\/]|[\\/\.])?[^\s:*?""<>|\r\n]+?\.[A-Za-z0-9_]{1,12}):line\s+(?<line>\d+)",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 150)]
    private static partial Regex DotnetStackTraceRegex();

    [GeneratedRegex(
        @"(?<![A-Za-z0-9_./\\-])(?<path>(?:[A-Za-z]:[\\/]|[\\/]|\.{1,2}[\\/])?(?:[^\s():*?""<>|\r\n]+[\\/])*[^\s():*?""<>|\r\n]+\.[A-Za-z0-9_]{1,12})\((?<line>\d+)(?:,(?<col>\d+)(?:,\d+,\d+)?)?\)",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 150)]
    private static partial Regex MsBuildParenRegex();

    [GeneratedRegex(
        @"(?<![A-Za-z0-9_./\\:-])(?<path>(?:[A-Za-z]:[\\/]|[\\/]|\.{1,2}[\\/])?(?:[^\s():*?""<>|\r\n]+[\\/])*[^\s():*?""<>|\r\n]+\.[A-Za-z0-9_]{1,12}):(?<line>\d+)(?::(?<col>\d+))?(?![A-Za-z0-9_])",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 150)]
    private static partial Regex ColonFileLineRegex();

    [GeneratedRegex(
        @"https?://[^\s<>""'`\x00-\x1f]+",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        matchTimeoutMilliseconds: 150)]
    private static partial Regex WebUrlRegex();

    private static readonly TerminalPalette VsCodeDarkModernTerminalPalette = CreateVsCodeDarkModernTerminalPalette();
    private static readonly TerminalPalette VsCodeLightModernTerminalPalette = CreateVsCodeLightModernTerminalPalette();
    private static readonly TerminalPalette VsCodeHighContrastTerminalPalette = CreateVsCodeHighContrastTerminalPalette();

    private readonly Lock terminalSync = new();
    private readonly List<ManagedTerminalInstance> terminalInstances = [];
    private readonly List<List<string>> terminalSplitGroups = [];
    private readonly Dictionary<string, double[]> terminalSplitWeightsByGroupKey = new(StringComparer.Ordinal);
    private readonly State<long> terminalListRevision = new(0);
    private readonly State<string?> activeTerminalIdState = new((string?)null);
    private readonly State<IReadOnlyList<IReadOnlyList<string>>> terminalSplitGroupsState = new(Array.Empty<IReadOnlyList<string>>());
    private readonly State<long> terminalSplitRatiosRevision = new(0);
    private readonly State<string?> renamingTerminalId = new((string?)null);
    private readonly State<string> renamingTerminalDraft = new("");
    private readonly State<TerminalContextMenuRequest?> terminalContextMenu = new((TerminalContextMenuRequest?)null);
    private readonly State<bool> terminalFindOpen = new(false);
    private readonly State<string> terminalFindQuery = new("");
    private readonly State<int> terminalFindMatchCount = new(0);
    private readonly State<int> terminalFindSelectedIndex = new(-1);
    private readonly State<long> terminalOutputRevision = new(0);
    private readonly State<long> terminalFocusRequestRevision = new(0);
    private readonly State<IReadOnlyList<TerminalFileLink>> activeTerminalFileLinks = new(Array.Empty<TerminalFileLink>());
    private readonly Dictionary<string, (long OutputSeq, string? WorkspaceRoot, IReadOnlyList<TerminalFileLink> Links)> terminalFileLinksById = new(StringComparer.Ordinal);
    private CancellationTokenSource? terminalLinkScanDebounceCts;
    private long terminalLinkScanSequence;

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

    internal static string ResolveTerminalThemeKind(string? themeId) =>
        BuiltInColorThemeCatalog.ResolveDescriptor(themeId).BaseKind;

    internal TerminalPalette ResolveTerminalPaletteForTheme(string? themeId) =>
        BuiltInColorThemeCatalog.ResolveTerminalPalette(themeId);

    internal void SyncTerminalPalettesForCurrentThemeOnUi()
    {
        var expectedPalette = ResolveTerminalPaletteForTheme(ResolvedActiveColorThemeIdOnUi);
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
        var palette = ResolveTerminalPaletteForTheme(ResolvedActiveColorThemeIdOnUi);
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
    internal State<IReadOnlyList<IReadOnlyList<string>>> TerminalSplitGroupsState => terminalSplitGroupsState;
    internal State<long> TerminalSplitRatiosRevisionState => terminalSplitRatiosRevision;
    internal State<string?> RenamingTerminalIdState => renamingTerminalId;
    internal State<string> RenamingTerminalDraftState => renamingTerminalDraft;
    internal State<TerminalContextMenuRequest?> TerminalContextMenuState => terminalContextMenu;
    internal State<bool> TerminalFindOpenState => terminalFindOpen;
    internal State<string> TerminalFindQueryState => terminalFindQuery;
    internal State<int> TerminalFindMatchCountState => terminalFindMatchCount;
    internal State<int> TerminalFindSelectedIndexState => terminalFindSelectedIndex;
    internal State<long> TerminalOutputRevisionState => terminalOutputRevision;
    internal State<long> TerminalFocusRequestRevisionState => terminalFocusRequestRevision;
    internal State<IReadOnlyList<TerminalFileLink>> ActiveTerminalFileLinksState => activeTerminalFileLinks;

    public IReadOnlyList<TerminalFileLink> ActiveTerminalFileLinks => activeTerminalFileLinks.Peek();

    public bool IsTerminalFindOpen => terminalFindOpen.Peek();
    public string TerminalFindQuery => terminalFindQuery.Peek();
    public int TerminalFindMatchCount => terminalFindMatchCount.Peek();
    public int TerminalFindSelectedMatchIndex => terminalFindSelectedIndex.Peek();
    public IReadOnlyList<IReadOnlyList<string>> TerminalSplitGroups => terminalSplitGroupsState.Peek();
    public string? RenamingTerminalId => renamingTerminalId.Peek();
    public TerminalContextMenuRequest? ActiveTerminalContextMenu => terminalContextMenu.Peek();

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
            Palette = ResolveTerminalPaletteForTheme(ResolvedActiveColorThemeIdOnUi),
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
        IReadOnlyList<IReadOnlyList<string>> splitGroupsSnapshot = Array.Empty<IReadOnlyList<string>>();
        lock (terminalSync)
        {
            if (WindowScope.IsActive && Volatile.Read(ref terminalServiceDetached) == 0)
            {
                terminalInstances.Add(instance);
                terminalSplitGroups.Add([instance.TerminalId]);
                activeTerminalId = instance.TerminalId;
                splitGroupsSnapshot = CaptureSplitGroupsSnapshotLocked();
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
            terminalSplitGroupsState.Value = splitGroupsSnapshot;
            SyncActiveTerminalFileLinksAfterSwitchOnUi(instance.TerminalId);
            NotifyTerminalListChangedOnUi();
            RequestTerminalViewportFocusOnUi();
        });

        return instance.TerminalId;
    }

    public Task<string?> SplitActiveTerminalAsync(CancellationToken ct = default) =>
        SplitTerminalAsync(sourceTerminalId: null, ct);

    public async Task<string?> SplitTerminalAsync(string? sourceTerminalId = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        EnsureTerminalServiceInitialized();

        if (!WindowScope.IsActive || Volatile.Read(ref terminalServiceDetached) != 0)
            return null;

        ManagedTerminalInstance? sourceInstance = null;
        bool atSplitLimit = false;
        lock (terminalSync)
        {
            var resolvedSourceId = !string.IsNullOrWhiteSpace(sourceTerminalId)
                ? sourceTerminalId
                : activeTerminalId;
            if (!string.IsNullOrWhiteSpace(resolvedSourceId))
            {
                int idx = FindTerminalIndexLocked(resolvedSourceId);
                if (idx >= 0)
                    sourceInstance = terminalInstances[idx];
            }

            if (sourceInstance is null && terminalInstances.Count > 0)
                sourceInstance = terminalInstances[^1];

            if (sourceInstance is not null)
            {
                var group = FindSplitGroupContainingLocked(sourceInstance.TerminalId);
                if (group is not null && group.Count >= MaxTerminalsPerSplitGroup)
                    atSplitLimit = true;
            }
        }

        if (atSplitLimit)
            return null;

        if (sourceInstance is null)
            return await CreateTerminalSessionAsync(options: null, ct).ConfigureAwait(false);

        var splitOptions = sourceInstance.LaunchOptions with
        {
            TerminalId = null,
            Title = null,
            WorkingDirectory = sourceInstance.WorkingDirectory,
        };

        var sequence = Interlocked.Increment(ref nextTerminalSequence);
        var normalizedOptions = BuildNormalizedTerminalOptions(splitOptions, sequence);
        var session = CreateTerminalSessionFromFactory(normalizedOptions);
        var backend = new ManagedVtBackend(
            columns: TerminalSessionOptions.ClampColumns(session.Columns),
            rows: TerminalSessionOptions.ClampRows(session.Rows),
            maxScrollback: ResolveTerminalScrollbackOnUi())
        {
            Palette = ResolveTerminalPaletteForTheme(ResolvedActiveColorThemeIdOnUi),
        };
        ApplyTerminalCursorStyleToBackend(backend, ResolveTerminalCursorStyleOnUi(), ResolveTerminalCursorBlinkingOnUi());

        var baseTitle = ResolveBaseTerminalTitle(normalizedOptions, session);
        var displayTitle = FormatInitialTerminalTitle(baseTitle, sequence, explicitTitle: false);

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
        IReadOnlyList<IReadOnlyList<string>> splitGroupsSnapshot = Array.Empty<IReadOnlyList<string>>();
        lock (terminalSync)
        {
            if (WindowScope.IsActive && Volatile.Read(ref terminalServiceDetached) == 0)
            {
                var group = FindSplitGroupContainingLocked(sourceInstance.TerminalId);
                if (group is not null && group.Count >= MaxTerminalsPerSplitGroup)
                {
                    accepted = false;
                }
                else
                {
                    int srcInstanceIdx = FindTerminalIndexLocked(sourceInstance.TerminalId);
                    if (srcInstanceIdx >= 0)
                        terminalInstances.Insert(srcInstanceIdx + 1, instance);
                    else
                        terminalInstances.Add(instance);
                    if (group is not null)
                    {
                        int srcPos = group.IndexOf(sourceInstance.TerminalId);
                        int insertPos = srcPos >= 0 ? srcPos + 1 : group.Count;
                        group.Insert(insertPos, instance.TerminalId);
                    }
                    else
                    {
                        terminalSplitGroups.Add([instance.TerminalId]);
                    }

                    activeTerminalId = instance.TerminalId;
                    PruneTerminalSplitWeightsLocked();
                    splitGroupsSnapshot = CaptureSplitGroupsSnapshotLocked();
                    accepted = true;
                }
            }
        }

        if (!accepted)
        {
            await instance.DisposeAsync().ConfigureAwait(false);
            return null;
        }

        RunTerminalUiMutation(() =>
        {
            if (Volatile.Read(ref terminalServiceDetached) != 0)
                return;

            activeTerminalIdState.Value = instance.TerminalId;
            terminalSplitGroupsState.Value = splitGroupsSnapshot;
            if (terminalContextMenu.Peek() is not null)
                terminalContextMenu.Value = null;
            SyncActiveTerminalFileLinksAfterSwitchOnUi(instance.TerminalId);
            NotifyTerminalListChangedOnUi();
            RequestTerminalViewportFocusOnUi();
        });

        return instance.TerminalId;
    }

    public Task<bool> CloseTerminalAsync(string terminalId, CancellationToken ct = default) =>
        KillTerminalSessionAsync(terminalId, ct);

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
            SyncActiveTerminalFileLinksAfterSwitchOnUi(resolvedId);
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
        IReadOnlyList<IReadOnlyList<string>> splitGroupsSnapshot = Array.Empty<IReadOnlyList<string>>();

        lock (terminalSync)
        {
            var idx = FindTerminalIndexLocked(terminalId);
            if (idx < 0)
                return false;

            removed = terminalInstances[idx];
            terminalInstances.RemoveAt(idx);

            string? adjacentSplitSiblingId = null;
            for (int g = 0; g < terminalSplitGroups.Count; g++)
            {
                var group = terminalSplitGroups[g];
                int posInGroup = group.IndexOf(removed.TerminalId);
                if (posInGroup < 0)
                    continue;

                group.RemoveAt(posInGroup);
                if (group.Count == 0)
                {
                    terminalSplitGroups.RemoveAt(g);
                }
                else
                {
                    int siblingIdx = Math.Min(posInGroup, group.Count - 1);
                    adjacentSplitSiblingId = group[siblingIdx];
                }
                break;
            }

            if (string.Equals(activeTerminalId, removed.TerminalId, StringComparison.Ordinal))
            {
                if (adjacentSplitSiblingId is not null)
                {
                    activeTerminalId = adjacentSplitSiblingId;
                }
                else if (terminalInstances.Count == 0)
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
            PruneTerminalSplitWeightsLocked();
            splitGroupsSnapshot = CaptureSplitGroupsSnapshotLocked();
        }

        RunTerminalUiMutation(() =>
        {
            if (Volatile.Read(ref terminalServiceDetached) != 0)
                return;

            terminalFileLinksById.Remove(removed.TerminalId);

            if (terminalContextMenu.Peek() is { } ctx &&
                string.Equals(ctx.TerminalId, removed.TerminalId, StringComparison.Ordinal))
            {
                terminalContextMenu.Value = null;
            }

            if (string.Equals(renamingTerminalId.Peek(), removed.TerminalId, StringComparison.Ordinal))
            {
                renamingTerminalId.Value = null;
                renamingTerminalDraft.Value = "";
            }

            activeTerminalIdState.Value = nextActiveId;
            terminalSplitGroupsState.Value = splitGroupsSnapshot;
            SyncActiveTerminalFileLinksAfterSwitchOnUi(nextActiveId);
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
            Palette = ResolveTerminalPaletteForTheme(ResolvedActiveColorThemeIdOnUi),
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
        IReadOnlyList<IReadOnlyList<string>> splitGroupsSnapshot = Array.Empty<IReadOnlyList<string>>();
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

                bool replacedInGroup = false;
                for (int g = 0; g < terminalSplitGroups.Count; g++)
                {
                    var group = terminalSplitGroups[g];
                    int pos = group.IndexOf(oldInstance.TerminalId);
                    if (pos >= 0)
                    {
                        group[pos] = replacement.TerminalId;
                        replacedInGroup = true;
                        break;
                    }
                }

                if (!replacedInGroup)
                    terminalSplitGroups.Add([replacement.TerminalId]);

                activeTerminalId = replacement.TerminalId;
                PruneTerminalSplitWeightsLocked();
                splitGroupsSnapshot = CaptureSplitGroupsSnapshotLocked();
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

            terminalFileLinksById.Remove(oldInstance.TerminalId);
            activeTerminalIdState.Value = replacement.TerminalId;
            terminalSplitGroupsState.Value = splitGroupsSnapshot;
            SyncActiveTerminalFileLinksAfterSwitchOnUi(replacement.TerminalId);
            NotifyTerminalListChangedOnUi();
        });

        if (toDispose is not null)
            await toDispose.DisposeAsync().ConfigureAwait(false);

        return replacement.TerminalId;
    }

    public void ClearActiveTerminalOnUi() => ClearActiveTerminal();

    public void ClearActiveTerminal()
    {
        var active = GetActiveTerminalInstance();
        if (active is null)
            return;

        void DoClear()
        {
            active.ClearScreenOnUi();
            CancelPendingTerminalLinkScan();
            terminalFileLinksById.Remove(active.TerminalId);
            if (activeTerminalFileLinks.Peek().Count > 0)
                activeTerminalFileLinks.Value = Array.Empty<TerminalFileLink>();

            terminalOutputRevision.Value = terminalOutputRevision.Peek() + 1;
            if (terminalFindOpen.Peek() && !string.IsNullOrEmpty(terminalFindQuery.Peek()))
                SyncTerminalFindOnActiveInstanceOnUi();
        }

        if (uiDispatcher.CheckAccess() || !uiDispatcher.IsAlive)
            DoClear();
        else
            RunTerminalUiMutation(DoClear);
    }

    // ---- Wave 27: Inline Terminal Rename, Context Menu & Clipboard ----

    public void RenameTerminalOnUi(string terminalId, string newTitle)
    {
        if (string.IsNullOrWhiteSpace(terminalId))
            return;

        var instance = FindTerminalInstance(terminalId);
        if (instance is null)
            return;

        instance.SetCustomTitleOnUi(newTitle);
        RunTerminalUiMutation(() =>
        {
            if (string.Equals(renamingTerminalId.Peek(), terminalId, StringComparison.Ordinal))
            {
                renamingTerminalId.Value = null;
                renamingTerminalDraft.Value = "";
            }
        });
    }

    public void BeginRenameTerminalOnUi(string terminalId)
    {
        if (string.IsNullOrWhiteSpace(terminalId))
            return;

        var instance = FindTerminalInstance(terminalId);
        if (instance is null)
            return;

        RunTerminalUiMutation(() =>
        {
            if (Volatile.Read(ref terminalServiceDetached) != 0)
                return;

            if (terminalContextMenu.Peek() is not null)
                terminalContextMenu.Value = null;

            renamingTerminalDraft.Value = instance.CurrentTitle;
            renamingTerminalId.Value = instance.TerminalId;
        });
    }

    internal void SetRenamingTerminalDraftOnUi(string? draft) => RunTerminalUiMutation(() =>
    {
        var normalized = draft ?? string.Empty;
        if (!string.Equals(renamingTerminalDraft.Peek(), normalized, StringComparison.Ordinal))
            renamingTerminalDraft.Value = normalized;
    });

    public void CommitRenameTerminalOnUi() => RunTerminalUiMutation(() =>
    {
        var id = renamingTerminalId.Peek();
        var draft = renamingTerminalDraft.Peek();
        renamingTerminalId.Value = null;
        renamingTerminalDraft.Value = "";
        if (!string.IsNullOrWhiteSpace(id))
            RenameTerminalOnUi(id, draft);
    });

    public void CancelRenameTerminalOnUi() => RunTerminalUiMutation(() =>
    {
        if (renamingTerminalId.Peek() is not null)
            renamingTerminalId.Value = null;
        if (renamingTerminalDraft.Peek().Length > 0)
            renamingTerminalDraft.Value = "";
    });

    public void OpenTerminalContextMenuOnUi(string terminalId, Point position)
    {
        if (string.IsNullOrWhiteSpace(terminalId))
            return;

        var instance = FindTerminalInstance(terminalId);
        if (instance is null)
            return;

        SelectTerminalSession(instance.TerminalId);
        RunTerminalUiMutation(() =>
        {
            if (Volatile.Read(ref terminalServiceDetached) != 0)
                return;

            terminalContextMenu.Value = new TerminalContextMenuRequest(instance.TerminalId, position);
        });
    }

    public void CloseTerminalContextMenuOnUi() => RunTerminalUiMutation(() =>
    {
        if (terminalContextMenu.Peek() is not null)
            terminalContextMenu.Value = null;
    });

    public string CopyTerminalSelectionOnUi(string? terminalId = null)
    {
        var target = string.IsNullOrWhiteSpace(terminalId)
            ? GetActiveTerminalInstance()
            : FindTerminalInstance(terminalId);
        if (target is null)
            return string.Empty;

        var text = target.GetSelectedOrActiveLineTextOnUi();
        if (text.Length == 0)
            return string.Empty;

        LastCopiedClipboardText = text;
        try
        {
            if (Root?.Input.Clipboard is { } clipboard)
                _ = clipboard.SetTextAsync(text);
        }
        catch
        {
            // Headless test hosts may not expose a native OS clipboard.
        }

        return text;
    }

    public async Task<bool> PasteIntoTerminalAsync(
        string? terminalId = null,
        string? fallbackText = null,
        CancellationToken ct = default)
    {
        var target = string.IsNullOrWhiteSpace(terminalId)
            ? GetActiveTerminalInstance()
            : FindTerminalInstance(terminalId);
        if (target is null)
            return false;

        string? textToPaste = null;
        try
        {
            if (Root?.Input.Clipboard is { } clipboard)
                textToPaste = await clipboard.GetTextAsync().WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Headless test hosts may not expose a native OS clipboard.
        }

        if (string.IsNullOrEmpty(textToPaste))
            textToPaste = !string.IsNullOrEmpty(fallbackText) ? fallbackText : LastCopiedClipboardText;

        if (string.IsNullOrEmpty(textToPaste))
            return false;

        return await target.WriteTextAsync(textToPaste, ct).ConfigureAwait(false);
    }

    public void SelectAllTerminalOnUi(string? terminalId = null)
    {
        var target = string.IsNullOrWhiteSpace(terminalId)
            ? GetActiveTerminalInstance()
            : FindTerminalInstance(terminalId);
        if (target is null)
            return;

        void DoSelectAll()
        {
            target.SelectAllOnUi();
            terminalOutputRevision.Value = terminalOutputRevision.Peek() + 1;
        }

        if (uiDispatcher.CheckAccess() || !uiDispatcher.IsAlive)
            DoSelectAll();
        else
            RunTerminalUiMutation(DoSelectAll);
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
        bool isActive = string.Equals(ActiveTerminalId, terminalId, StringComparison.Ordinal);
        if (isActive)
        {
            ScheduleActiveTerminalFileLinksScanOnUi(terminalId);
            if (terminalFindOpen.Peek() && !string.IsNullOrEmpty(terminalFindQuery.Peek()))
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
    /// Pure, bounded, reflection-free scanner extracting clickable <c>http://</c> / <c>https://</c> URLs
    /// from a terminal output line, trimming trailing sentence punctuation while preserving balanced brackets.
    /// </summary>
    public static IReadOnlyList<TerminalWebLink> TryParseTerminalWebLinks(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return Array.Empty<TerminalWebLink>();

        string slice = line.Length > MaxTerminalLinkScanLineLength
            ? line[..MaxTerminalLinkScanLineLength]
            : line;

        MatchCollection matches;
        try
        {
            matches = WebUrlRegex().Matches(slice);
        }
        catch (RegexMatchTimeoutException)
        {
            return Array.Empty<TerminalWebLink>();
        }

        if (matches.Count == 0)
            return Array.Empty<TerminalWebLink>();

        var links = new List<TerminalWebLink>(Math.Min(matches.Count, MaxTerminalLinksPerLine));
        for (int i = 0; i < matches.Count && links.Count < MaxTerminalLinksPerLine; i++)
        {
            var match = matches[i];
            if (!match.Success || match.Length == 0)
                continue;

            var candidate = TrimTrailingUrlPunctuation(match.Value);
            if (candidate.Length == 0)
                continue;

            if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                continue;
            }

            links.Add(new TerminalWebLink(candidate, match.Index, candidate.Length));
        }

        return links;
    }

    private static string TrimTrailingUrlPunctuation(string raw)
    {
        int end = raw.Length;
        while (end > 0)
        {
            char ch = raw[end - 1];
            if (ch is '.' or ',' or ';' or ':' or '!' or '?' or '\'' or '"' or '>')
            {
                end--;
                continue;
            }

            if (ch is ')' or ']' or '}')
            {
                char open = ch switch
                {
                    ')' => '(',
                    ']' => '[',
                    _ => '{',
                };
                int openCount = 0;
                int closeCount = 0;
                for (int i = 0; i < end; i++)
                {
                    if (raw[i] == open) openCount++;
                    else if (raw[i] == ch) closeCount++;
                }
                if (closeCount > openCount)
                {
                    end--;
                    continue;
                }
            }

            break;
        }

        return end == raw.Length ? raw : raw[..end];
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
        TryCollect(PythonFileLineRegex(), includeColGroup: false);
        TryCollect(DotnetStackTraceRegex(), includeColGroup: false);
        TryCollect(MsBuildParenRegex(), includeColGroup: true);
        TryCollect(ColonFileLineRegex(), includeColGroup: true);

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

    /// <summary>
    /// Returns the cached reactive detected file links for <paramref name="active"/> without performing
    /// any screen capture, regex matching, or filesystem syscalls inside <c>Build()</c>.
    /// </summary>
    internal IReadOnlyList<TerminalFileLink> GetActiveTerminalFileLinksOnUi(ManagedTerminalInstance active)
    {
        _ = active;
        return activeTerminalFileLinks.Value;
    }

    /// <summary>
    /// Synchronously scans the active terminal's screen buffer for clickable file:line(:col) links and publishes
    /// the updated reactive link list immediately (useful for deterministic synchronous callers/tests).
    /// </summary>
    public IReadOnlyList<TerminalFileLink> RefreshActiveTerminalFileLinksNowOnUi()
    {
        CancelPendingTerminalLinkScan();

        var active = GetActiveTerminalInstance();
        if (active is null)
        {
            if (activeTerminalFileLinks.Peek().Count > 0)
                activeTerminalFileLinks.Value = Array.Empty<TerminalFileLink>();
            return Array.Empty<TerminalFileLink>();
        }

        var wsRoot = !string.IsNullOrWhiteSpace(active.WorkingDirectory)
            ? active.WorkingDirectory
            : WorkspaceFolderPath;
        var screenText = active.CaptureScreenText();
        var outputSeq = active.OutputSequence;
        var result = ScanTerminalScreenTextForFileLinks(screenText, wsRoot);

        terminalFileLinksById[active.TerminalId] = (outputSeq, wsRoot, result);
        if (!AreTerminalFileLinksEqual(activeTerminalFileLinks.Peek(), result))
            activeTerminalFileLinks.Value = result;

        return result;
    }

    private void SyncActiveTerminalFileLinksAfterSwitchOnUi(string? nextActiveTerminalId)
    {
        CancelPendingTerminalLinkScan();

        if (string.IsNullOrWhiteSpace(nextActiveTerminalId))
        {
            if (activeTerminalFileLinks.Peek().Count > 0)
                activeTerminalFileLinks.Value = Array.Empty<TerminalFileLink>();
            return;
        }

        var active = FindTerminalInstance(nextActiveTerminalId);
        if (active is null)
        {
            if (activeTerminalFileLinks.Peek().Count > 0)
                activeTerminalFileLinks.Value = Array.Empty<TerminalFileLink>();
            return;
        }

        var wsRoot = !string.IsNullOrWhiteSpace(active.WorkingDirectory)
            ? active.WorkingDirectory
            : WorkspaceFolderPath;
        var currentSeq = active.OutputSequence;

        if (terminalFileLinksById.TryGetValue(nextActiveTerminalId, out var cached) &&
            cached.OutputSeq == currentSeq &&
            string.Equals(cached.WorkspaceRoot, wsRoot, StringComparison.Ordinal))
        {
            if (!AreTerminalFileLinksEqual(activeTerminalFileLinks.Peek(), cached.Links))
                activeTerminalFileLinks.Value = cached.Links;
            return;
        }

        if (activeTerminalFileLinks.Peek().Count > 0)
            activeTerminalFileLinks.Value = Array.Empty<TerminalFileLink>();

        if (currentSeq > 0)
            ScheduleActiveTerminalFileLinksScanOnUi(nextActiveTerminalId);
    }

    private void ScheduleActiveTerminalFileLinksScanOnUi(string terminalId)
    {
        if (Volatile.Read(ref terminalServiceDetached) != 0 || !WindowScope.IsActive)
            return;

        CancelPendingTerminalLinkScan();

        var cts = CancellationTokenSource.CreateLinkedTokenSource(WindowScope.LifetimeToken);
        terminalLinkScanDebounceCts = cts;
        long seq = Interlocked.Increment(ref terminalLinkScanSequence);
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TerminalLinkScanDebounceMs, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (token.IsCancellationRequested ||
                Volatile.Read(ref terminalServiceDetached) != 0 ||
                Volatile.Read(ref terminalLinkScanSequence) != seq ||
                !WindowScope.IsActive)
            {
                return;
            }

            if (!string.Equals(ActiveTerminalId, terminalId, StringComparison.Ordinal))
                return;

            var instance = FindTerminalInstance(terminalId);
            if (instance is null)
                return;

            var wsRoot = !string.IsNullOrWhiteSpace(instance.WorkingDirectory)
                ? instance.WorkingDirectory
                : WorkspaceFolderPath;
            var outputSeq = instance.OutputSequence;
            var screenText = instance.CaptureScreenText();
            var scanned = ScanTerminalScreenTextForFileLinks(screenText, wsRoot);

            if (token.IsCancellationRequested ||
                Volatile.Read(ref terminalServiceDetached) != 0 ||
                Volatile.Read(ref terminalLinkScanSequence) != seq)
            {
                return;
            }

            RunTerminalUiMutation(() =>
            {
                if (Volatile.Read(ref terminalServiceDetached) != 0 ||
                    Volatile.Read(ref terminalLinkScanSequence) != seq ||
                    !string.Equals(ActiveTerminalId, terminalId, StringComparison.Ordinal))
                {
                    return;
                }

                terminalFileLinksById[terminalId] = (outputSeq, wsRoot, scanned);
                if (!AreTerminalFileLinksEqual(activeTerminalFileLinks.Peek(), scanned))
                    activeTerminalFileLinks.Value = scanned;
            });
        }, CancellationToken.None);
    }

    private void CancelPendingTerminalLinkScan()
    {
        Interlocked.Increment(ref terminalLinkScanSequence);
        var previous = Interlocked.Exchange(ref terminalLinkScanDebounceCts, null);
        if (previous is not null)
        {
            try { previous.Cancel(); }
            catch { }
            try { previous.Dispose(); }
            catch { }
        }
    }

    internal static IReadOnlyList<TerminalFileLink> ScanTerminalScreenTextForFileLinks(string? screenText, string? workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(screenText))
            return Array.Empty<TerminalFileLink>();

        var lines = screenText.Split('\n');
        var collected = new List<TerminalFileLink>();
        HashSet<(string Path, int Line, int Col)> seen = new();

        for (int i = 0; i < lines.Length; i++)
        {
            var parsed = TryParseTerminalFileLinks(lines[i], workspaceRoot);
            for (int j = 0; j < parsed.Count; j++)
            {
                var link = parsed[j];
                if (!File.Exists(link.ResolvedPath))
                    continue;

                var fullResolved = Path.GetFullPath(link.ResolvedPath);
                if (seen.Add((fullResolved, link.Line, link.Column)))
                    collected.Add(link with { ResolvedPath = fullResolved });
            }
        }

        return collected.Count <= MaxVisibleTerminalLinks
            ? collected
            : collected.GetRange(collected.Count - MaxVisibleTerminalLinks, MaxVisibleTerminalLinks);
    }

    private static bool AreTerminalFileLinksEqual(
        IReadOnlyList<TerminalFileLink> a,
        IReadOnlyList<TerminalFileLink> b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a.Count != b.Count)
            return false;

        for (int i = 0; i < a.Count; i++)
        {
            if (a[i] != b[i])
                return false;
        }
        return true;
    }

    /// <summary>
    /// Opens a detected <see cref="TerminalFileLink"/> in the editor and reveals its exact <c>(Line, Column)</c> location.
    /// </summary>
    public Task<bool> OpenTerminalFileLinkAsync(TerminalFileLink link, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(link);
        return OpenTerminalFileLinkCoreAsync(link.ResolvedPath, link.Line, link.Column, ct);
    }

    internal void OpenTerminalFileLinkOnUi(TerminalFileLink link)
    {
        if (link is null)
            return;
        OpenTerminalFileLinkOnUi(link.ResolvedPath, link.Line, link.Column);
    }

    internal void OpenTerminalFileLinkOnUi(string resolvedPath, int line, int column)
    {
        if (string.IsNullOrWhiteSpace(resolvedPath) || !WindowScope.IsActive || !uiDispatcher.IsAlive)
            return;

        Tasks.Track(
            UnixPtyTerminalSession.DiagnosticCategory,
            "terminal.open_file_link",
            OpenTerminalFileLinkCoreAsync(resolvedPath, line, column, WindowScope.LifetimeToken),
            WorkspaceEpoch);
    }

    private Task<bool> OpenTerminalFileLinkCoreAsync(
        string resolvedPath,
        int line,
        int column,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(resolvedPath) || !WindowScope.IsActive || !uiDispatcher.IsAlive)
            return Task.FromResult(false);

        string fullPath;
        try { fullPath = Path.GetFullPath(resolvedPath); }
        catch { return Task.FromResult(false); }

        if (!File.Exists(fullPath))
            return Task.FromResult(false);

        int safeLine = Math.Max(1, line);
        int safeCol = Math.Max(1, column);

        return NavigateToFileRangeAsync(
            new Uri(fullPath),
            startLineNumber: safeLine,
            startColumn: safeCol,
            endLineNumber: safeLine,
            endColumn: safeCol,
            selectionSource: "terminal.file_link",
            ct: ct);
    }

    // ---- Wave 28: Draggable Split Terminal Pane Ratios ----

    internal static string BuildTerminalSplitGroupKey(IReadOnlyList<string> groupTerminalIds)
    {
        if (groupTerminalIds.Count == 0)
            return string.Empty;
        if (groupTerminalIds.Count == 1)
            return groupTerminalIds[0];
        return string.Join('|', groupTerminalIds);
    }

    /// <summary>
    /// Returns normalized flex weights summing to <c>1.0</c> for each terminal pane in <paramref name="groupTerminalIds"/>
    /// (defaulting to equal weights <c>1.0 / count</c>).
    /// </summary>
    public IReadOnlyList<double> GetTerminalSplitWeightsOnUi(IReadOnlyList<string> groupTerminalIds)
    {
        ArgumentNullException.ThrowIfNull(groupTerminalIds);
        int count = groupTerminalIds.Count;
        if (count <= 0)
            return Array.Empty<double>();
        if (count == 1)
            return [1.0];

        var key = BuildTerminalSplitGroupKey(groupTerminalIds);
        lock (terminalSync)
        {
            if (terminalSplitWeightsByGroupKey.TryGetValue(key, out var existing) && existing.Length == count)
                return existing;
        }

        return CreateEqualTerminalSplitWeights(count);
    }

    /// <summary>
    /// Adjusts the adjacent pane weights on either side of <paramref name="dividerIndex"/> inside a split terminal group,
    /// clamping each resized pane cleanly within <c>[0.15, 0.85]</c>.
    /// </summary>
    public void SetTerminalSplitPairRatioOnUi(
        IReadOnlyList<string> groupTerminalIds,
        int dividerIndex,
        double desiredLeftWeight,
        double desiredRightWeight)
    {
        ArgumentNullException.ThrowIfNull(groupTerminalIds);
        int count = groupTerminalIds.Count;
        if (count < 2 || dividerIndex < 0 || dividerIndex >= count - 1)
            return;

        if (!double.IsFinite(desiredLeftWeight) || !double.IsFinite(desiredRightWeight))
            return;

        var key = BuildTerminalSplitGroupKey(groupTerminalIds);
        bool changed = false;

        lock (terminalSync)
        {
            if (!terminalSplitWeightsByGroupKey.TryGetValue(key, out var existing) || existing.Length != count)
                existing = CreateEqualTerminalSplitWeights(count);

            double pairSum = existing[dividerIndex] + existing[dividerIndex + 1];
            if (pairSum <= 0.0001)
                pairSum = 2.0 / count;

            double minPane = Math.Min(MinTerminalSplitPaneWeight, pairSum * 0.45);
            double minLeft = Math.Max(minPane, pairSum - MaxTerminalSplitPaneWeight);
            double maxLeft = Math.Min(MaxTerminalSplitPaneWeight, pairSum - minPane);
            if (maxLeft < minLeft)
            {
                minLeft = pairSum * 0.5;
                maxLeft = minLeft;
            }

            double nextLeft = Math.Clamp(desiredLeftWeight, minLeft, maxLeft);
            double nextRight = Math.Max(minPane, pairSum - nextLeft);

            if (Math.Abs(existing[dividerIndex] - nextLeft) > 0.0005 ||
                Math.Abs(existing[dividerIndex + 1] - nextRight) > 0.0005)
            {
                var updated = (double[])existing.Clone();
                updated[dividerIndex] = nextLeft;
                updated[dividerIndex + 1] = nextRight;
                terminalSplitWeightsByGroupKey[key] = updated;
                changed = true;
            }
        }

        if (changed)
        {
            RunTerminalUiMutation(() =>
            {
                if (Volatile.Read(ref terminalServiceDetached) == 0)
                    terminalSplitRatiosRevision.Value = terminalSplitRatiosRevision.Peek() + 1;
            });
        }
    }

    /// <summary>
    /// Resets all pane flex weights for the given split terminal group back to equal proportions (<c>1.0 / count</c>).
    /// </summary>
    public void ResetTerminalSplitWeightsOnUi(IReadOnlyList<string> groupTerminalIds)
    {
        ArgumentNullException.ThrowIfNull(groupTerminalIds);
        if (groupTerminalIds.Count < 2)
            return;

        var key = BuildTerminalSplitGroupKey(groupTerminalIds);
        bool removed;
        lock (terminalSync)
            removed = terminalSplitWeightsByGroupKey.Remove(key);

        if (removed)
        {
            RunTerminalUiMutation(() =>
            {
                if (Volatile.Read(ref terminalServiceDetached) == 0)
                    terminalSplitRatiosRevision.Value = terminalSplitRatiosRevision.Peek() + 1;
            });
        }
    }

    private static double[] CreateEqualTerminalSplitWeights(int count)
    {
        var weights = new double[count];
        double each = 1.0 / count;
        for (int i = 0; i < count; i++)
            weights[i] = each;
        return weights;
    }

    private void PruneTerminalSplitWeightsLocked()
    {
        if (terminalSplitWeightsByGroupKey.Count == 0)
            return;

        HashSet<string> activeGroupKeys = [with(capacity: terminalSplitGroups.Count, comparer: StringComparer.Ordinal)];
        for (int g = 0; g < terminalSplitGroups.Count; g++)
        {
            if (terminalSplitGroups[g].Count >= 2)
                activeGroupKeys.Add(BuildTerminalSplitGroupKey(terminalSplitGroups[g]));
        }

        List<string>? stale = null;
        foreach (var existingKey in terminalSplitWeightsByGroupKey.Keys)
        {
            if (!activeGroupKeys.Contains(existingKey))
                (stale ??= []).Add(existingKey);
        }

        if (stale is not null)
        {
            for (int i = 0; i < stale.Count; i++)
                terminalSplitWeightsByGroupKey.Remove(stale[i]);
        }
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
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var systemDir = Environment.SystemDirectory;
            var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            var dirs = pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);

            string? FindOnPath(string exeName)
            {
                for (int d = 0; d < dirs.Length; d++)
                {
                    var dir = dirs[d].Trim().Trim('"');
                    if (string.IsNullOrWhiteSpace(dir))
                        continue;
                    try
                    {
                        var candidate = Path.Combine(dir, exeName);
                        if (File.Exists(candidate))
                            return candidate;
                    }
                    catch
                    {
                        // Ignore malformed PATH entries.
                    }
                }
                return null;
            }

            // 1. PowerShell 7+ (pwsh.exe)
            string? pwsh =
                (!string.IsNullOrWhiteSpace(programFiles) && File.Exists(Path.Combine(programFiles, "PowerShell", "7", "pwsh.exe"))
                    ? Path.Combine(programFiles, "PowerShell", "7", "pwsh.exe")
                    : null)
                ?? (!string.IsNullOrWhiteSpace(programFiles) && File.Exists(Path.Combine(programFiles, "PowerShell", "7-preview", "pwsh.exe"))
                    ? Path.Combine(programFiles, "PowerShell", "7-preview", "pwsh.exe")
                    : null)
                ?? (!string.IsNullOrWhiteSpace(localAppData) && File.Exists(Path.Combine(localAppData, "Microsoft", "WindowsApps", "pwsh.exe"))
                    ? Path.Combine(localAppData, "Microsoft", "WindowsApps", "pwsh.exe")
                    : null)
                ?? FindOnPath("pwsh.exe");
            TryAdd(pwsh, displayNameOverride: "PowerShell", isDefault: profiles.Count == 0);

            // 2. Windows PowerShell (powershell.exe)
            var winPs = Path.Combine(systemDir, "WindowsPowerShell", "v1.0", "powershell.exe");
            TryAdd(File.Exists(winPs) ? winPs : FindOnPath("powershell.exe"),
                displayNameOverride: "Windows PowerShell",
                isDefault: profiles.Count == 0);

            // 3. Command Prompt (cmd.exe)
            var cmdExe = Path.Combine(systemDir, "cmd.exe");
            TryAdd(File.Exists(cmdExe) ? cmdExe : (Environment.GetEnvironmentVariable("COMSPEC") ?? FindOnPath("cmd.exe")),
                displayNameOverride: "Command Prompt",
                isDefault: profiles.Count == 0);

            // 4. Git Bash (if installed)
            if (!string.IsNullOrWhiteSpace(programFiles))
            {
                var gitBash = Path.Combine(programFiles, "Git", "bin", "bash.exe");
                TryAdd(gitBash, displayNameOverride: "Git Bash", isDefault: false);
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

    internal IReadOnlyList<TerminalShellProfile> DetectConfiguredShellProfiles() =>
        MergeConfiguredShellProfiles(
            ConfigurationSnapshot,
            DetectAvailableShellProfiles(),
            OperatingSystem.IsWindows(),
            OperatingSystem.IsMacOS(),
            File.Exists);

    internal static IReadOnlyList<TerminalShellProfile> MergeConfiguredShellProfiles(
        ConfigurationSnapshot snapshot,
        IReadOnlyList<TerminalShellProfile> detectedProfiles,
        bool isWindows,
        bool isMacOS,
        Func<string, bool>? fileExists = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(detectedProfiles);
        fileExists ??= File.Exists;

        var platformSuffix = isWindows ? "windows" : (isMacOS ? "osx" : "linux");
        var profilesKey = "terminal.integrated.profiles." + platformSuffix;
        var defaultProfileKey = "terminal.integrated.defaultProfile." + platformSuffix;
        var defaultProfileName = snapshot.Get<string>(defaultProfileKey, fallback: null)?.Trim();

        var merged = new List<TerminalShellProfile>(detectedProfiles.Count + 4);
        var byName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < detectedProfiles.Count; i++)
        {
            var p = detectedProfiles[i];
            byName[p.Name] = merged.Count;
            merged.Add(p);
        }

        if (snapshot.TryGetRaw(profilesKey, out var profilesElem) && profilesElem.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in profilesElem.EnumerateObject())
            {
                var name = prop.Name?.Trim();
                if (string.IsNullOrWhiteSpace(name))
                    continue;

                if (prop.Value.ValueKind == JsonValueKind.Null)
                {
                    if (byName.TryGetValue(name, out var removeIdx))
                    {
                        merged[removeIdx] = null!;
                        byName.Remove(name);
                    }
                    continue;
                }

                if (prop.Value.ValueKind != JsonValueKind.Object)
                    continue;

                string? resolvedPath = ResolveProfilePathFromJson(prop.Value, fileExists);
                IReadOnlyList<string>? profileArgs = ReadStringArrayProperty(prop.Value, "args");

                if (string.IsNullOrWhiteSpace(resolvedPath))
                {
                    if (byName.TryGetValue(name, out var existingIdx) && merged[existingIdx] is { } existing)
                    {
                        merged[existingIdx] = existing with { Args = profileArgs ?? existing.Args };
                    }
                    continue;
                }

                var custom = new TerminalShellProfile(
                    Id: $"{name}:{resolvedPath}",
                    Name: name,
                    ShellPath: resolvedPath,
                    Args: profileArgs,
                    IsDefault: false);

                if (byName.TryGetValue(name, out var idx))
                    merged[idx] = custom;
                else
                {
                    byName[name] = merged.Count;
                    merged.Add(custom);
                }
            }
        }

        var result = new List<TerminalShellProfile>(merged.Count);
        for (int i = 0; i < merged.Count; i++)
        {
            if (merged[i] is not null)
                result.Add(merged[i]);
        }

        if (!string.IsNullOrWhiteSpace(defaultProfileName))
        {
            int matchedIdx = FindMatchingProfileIndex(result, defaultProfileName, isWindows);
            if (matchedIdx >= 0)
            {
                for (int i = 0; i < result.Count; i++)
                    result[i] = result[i] with { IsDefault = i == matchedIdx };
            }
        }

        return result;
    }

    internal static (string? ShellPath, IReadOnlyList<string>? Args) ResolveConfiguredDefaultShell(
        ConfigurationSnapshot snapshot,
        IReadOnlyList<TerminalShellProfile> detectedProfiles,
        bool isWindows,
        bool isMacOS,
        Func<string, bool>? fileExists = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(detectedProfiles);
        fileExists ??= File.Exists;

        var platformSuffix = isWindows ? "windows" : (isMacOS ? "osx" : "linux");
        var defaultProfileKey = "terminal.integrated.defaultProfile." + platformSuffix;
        var defaultProfileName = snapshot.Get<string>(defaultProfileKey, fallback: null)?.Trim();
        var globalShellArgs = ReadConfiguredShellArgs(snapshot);

        var profiles = MergeConfiguredShellProfiles(snapshot, detectedProfiles, isWindows, isMacOS, fileExists);

        if (!string.IsNullOrWhiteSpace(defaultProfileName))
        {
            int matchedIdx = FindMatchingProfileIndex(profiles, defaultProfileName, isWindows);
            if (matchedIdx >= 0)
            {
                var matched = profiles[matchedIdx];
                return (matched.ShellPath, matched.Args is { Count: > 0 } ? matched.Args : globalShellArgs);
            }

            if (Path.IsPathFullyQualified(defaultProfileName) && fileExists(defaultProfileName))
            {
                return (defaultProfileName, globalShellArgs);
            }
        }

        for (int i = 0; i < profiles.Count; i++)
        {
            if (profiles[i].IsDefault)
                return (profiles[i].ShellPath, profiles[i].Args is { Count: > 0 } ? profiles[i].Args : globalShellArgs);
        }

        return (null, globalShellArgs);
    }

    private static int FindMatchingProfileIndex(
        IReadOnlyList<TerminalShellProfile> profiles,
        string requestedName,
        bool isWindows)
    {
        // 1. Exact profile name match (case-insensitive)
        for (int i = 0; i < profiles.Count; i++)
        {
            if (string.Equals(profiles[i].Name, requestedName, StringComparison.OrdinalIgnoreCase))
                return i;
        }

        // 2. Match by executable file name or stem (e.g. "pwsh", "pwsh.exe", "powershell", "cmd")
        for (int i = 0; i < profiles.Count; i++)
        {
            var fileName = ExtractShellFileName(profiles[i].ShellPath, isWindows);
            var stem = Path.GetFileNameWithoutExtension(fileName);
            if (string.Equals(fileName, requestedName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(stem, requestedName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(profiles[i].ShellPath, requestedName, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        // 3. Common Windows friendly aliases (e.g. "PowerShell 7", "Windows PowerShell 7", "PowerShell Core", "Command Prompt")
        if (isWindows)
        {
            var normalized = requestedName.Trim().ToLowerInvariant();
            string? targetExe = null;
            if (normalized.Contains("pwsh", StringComparison.Ordinal) ||
                normalized.Contains("powershell 7", StringComparison.Ordinal) ||
                normalized.Contains("powershell7", StringComparison.Ordinal) ||
                normalized.Contains("powershell core", StringComparison.Ordinal) ||
                normalized is "powershell")
            {
                targetExe = "pwsh.exe";
            }
            else if (normalized.Contains("windows powershell", StringComparison.Ordinal) ||
                     normalized.Contains("powershell 5", StringComparison.Ordinal))
            {
                targetExe = "powershell.exe";
            }
            else if (normalized.Contains("command prompt", StringComparison.Ordinal) ||
                     normalized.Contains("windows command", StringComparison.Ordinal) ||
                     normalized is "cmd" or "cmd.exe")
            {
                targetExe = "cmd.exe";
            }
            else if (normalized.Contains("git bash", StringComparison.Ordinal))
            {
                targetExe = "bash.exe";
            }

            if (targetExe is not null)
            {
                for (int i = 0; i < profiles.Count; i++)
                {
                    if (string.Equals(ExtractShellFileName(profiles[i].ShellPath, isWindows), targetExe, StringComparison.OrdinalIgnoreCase))
                        return i;
                }
            }
        }

        return -1;
    }

    private static string ExtractShellFileName(string shellPath, bool isWindows)
    {
        if (string.IsNullOrEmpty(shellPath))
            return string.Empty;
        int sep = isWindows ? shellPath.LastIndexOfAny(['\\', '/']) : shellPath.LastIndexOf('/');
        return sep >= 0 ? shellPath[(sep + 1)..] : shellPath;
    }

    private static string? ResolveProfilePathFromJson(JsonElement profileObj, Func<string, bool> fileExists)
    {
        if (!profileObj.TryGetProperty("path", out var pathProp))
            return null;

        if (pathProp.ValueKind == JsonValueKind.String)
        {
            var candidate = ExpandProfileEnvVars(pathProp.GetString());
            return !string.IsNullOrWhiteSpace(candidate) && fileExists(candidate) ? candidate : null;
        }

        if (pathProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in pathProp.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                    continue;
                var candidate = ExpandProfileEnvVars(item.GetString());
                if (!string.IsNullOrWhiteSpace(candidate) && fileExists(candidate))
                    return candidate;
            }
        }

        return null;
    }

    private static string? ExpandProfileEnvVars(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var expanded = Environment.ExpandEnvironmentVariables(raw.Trim());
        return string.IsNullOrWhiteSpace(expanded) ? null : expanded;
    }

    private static IReadOnlyList<string>? ReadStringArrayProperty(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var prop) || prop.ValueKind != JsonValueKind.Array)
            return null;

        List<string>? list = null;
        foreach (var item in prop.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s)
                (list ??= []).Add(s);
        }
        return list;
    }

    private static IReadOnlyList<string>? ReadConfiguredShellArgs(ConfigurationSnapshot snapshot)
    {
        if (!snapshot.TryGetRaw("terminal.integrated.shellArgs", out var elem) || elem.ValueKind != JsonValueKind.Array)
            return null;

        List<string>? list = null;
        foreach (var item in elem.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s)
                (list ??= []).Add(s);
        }
        return list is { Count: > 0 } ? list : null;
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
            var profiles = DetectConfiguredShellProfiles();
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
                    Description: p.IsDefault ? L("terminal.defaultShell") : null,
                    Detail: p.ShellPath);
            }

            var pickResult = await ShowQuickPickAsync(
                new ExtensionQuickPickOptions(
                    Title: L("terminal.chooseProfile"),
                    PlaceHolder: L("terminal.chooseShell"),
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
            Post(() => error.Value = L("terminal.startSelectedFailed", ex.Message));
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

        CancelPendingTerminalLinkScan();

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

    internal IReadOnlyList<ManagedTerminalInstance> GetActiveTerminalSplitGroupOnUi()
    {
        lock (terminalSync)
        {
            if (terminalInstances.Count == 0)
                return Array.Empty<ManagedTerminalInstance>();

            ManagedTerminalInstance? active = null;
            if (!string.IsNullOrEmpty(activeTerminalId))
            {
                int idx = FindTerminalIndexLocked(activeTerminalId);
                if (idx >= 0)
                    active = terminalInstances[idx];
            }

            active ??= terminalInstances[0];
            var group = FindSplitGroupContainingLocked(active.TerminalId);
            if (group is null || group.Count <= 1)
                return [active];

            List<ManagedTerminalInstance> result = [with(capacity: group.Count)];
            for (int i = 0; i < group.Count; i++)
            {
                int idx = FindTerminalIndexLocked(group[i]);
                if (idx >= 0)
                    result.Add(terminalInstances[idx]);
            }

            return result.Count > 0 ? result : [active];
        }
    }

    internal bool CanSplitTerminalOnUi(string terminalId)
    {
        if (string.IsNullOrWhiteSpace(terminalId))
            return false;

        lock (terminalSync)
        {
            var group = FindSplitGroupContainingLocked(terminalId);
            return group is null || group.Count < MaxTerminalsPerSplitGroup;
        }
    }

    internal bool IsTerminalInMultiPaneSplitGroupOnUi(string terminalId)
    {
        if (string.IsNullOrWhiteSpace(terminalId))
            return false;

        lock (terminalSync)
        {
            var group = FindSplitGroupContainingLocked(terminalId);
            return group is { Count: >= 2 };
        }
    }

    internal void TriggerSplitActiveTerminalFromUi()
    {
        var activeId = ActiveTerminalId;
        if (!string.IsNullOrEmpty(activeId))
            TriggerSplitTerminalFromUi(activeId);
    }

    internal void TriggerSplitTerminalFromUi(string terminalId)
    {
        if (string.IsNullOrWhiteSpace(terminalId) || !WindowScope.IsActive || !uiDispatcher.IsAlive || Volatile.Read(ref terminalServiceDetached) != 0)
            return;

        Tasks.Track(
            UnixPtyTerminalSession.DiagnosticCategory,
            "terminal.split",
            SplitTerminalSafeAsync(terminalId),
            WorkspaceEpoch);
    }

    internal void TriggerPasteIntoTerminalFromUi(string terminalId)
    {
        if (string.IsNullOrWhiteSpace(terminalId) || !WindowScope.IsActive || !uiDispatcher.IsAlive || Volatile.Read(ref terminalServiceDetached) != 0)
            return;

        Tasks.Track(
            UnixPtyTerminalSession.DiagnosticCategory,
            "terminal.paste",
            PasteIntoTerminalSafeAsync(terminalId),
            WorkspaceEpoch);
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
            Post(() => error.Value = L("terminal.startFailedWithReason", ex.Message));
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
            Post(() => error.Value = L("terminal.killFailed", ex.Message));
        }
    }

    private async Task SplitTerminalSafeAsync(string sourceTerminalId)
    {
        try
        {
            await SplitTerminalAsync(sourceTerminalId, WindowScope.LifetimeToken).ConfigureAwait(false);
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
                "terminal.split.failed",
                ex,
                scopeId: sourceTerminalId,
                epoch: WorkspaceEpoch);
            Post(() => error.Value = L("terminal.splitFailed", ex.Message));
        }
    }

    private async Task PasteIntoTerminalSafeAsync(string terminalId)
    {
        try
        {
            await PasteIntoTerminalAsync(terminalId, fallbackText: null, WindowScope.LifetimeToken).ConfigureAwait(false);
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
                "terminal.paste.failed",
                ex,
                scopeId: terminalId,
                epoch: WorkspaceEpoch);
        }
    }

    private List<string>? FindSplitGroupContainingLocked(string terminalId)
    {
        for (int g = 0; g < terminalSplitGroups.Count; g++)
        {
            var group = terminalSplitGroups[g];
            for (int i = 0; i < group.Count; i++)
            {
                if (string.Equals(group[i], terminalId, StringComparison.Ordinal))
                    return group;
            }
        }

        return null;
    }

    private IReadOnlyList<IReadOnlyList<string>> CaptureSplitGroupsSnapshotLocked()
    {
        if (terminalSplitGroups.Count == 0)
            return Array.Empty<IReadOnlyList<string>>();

        var result = new IReadOnlyList<string>[terminalSplitGroups.Count];
        for (int g = 0; g < terminalSplitGroups.Count; g++)
            result[g] = terminalSplitGroups[g].ToArray();
        return result;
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
            Post(() => error.Value = L("terminal.restartFailed", ex.Message));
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

        string? resolvedShellPath = input?.ShellPath;
        IReadOnlyList<string>? resolvedArgs = input?.Args;
        if (string.IsNullOrWhiteSpace(resolvedShellPath))
        {
            var (configuredShell, configuredArgs) = ResolveConfiguredDefaultShell(
                ConfigurationSnapshot,
                DetectAvailableShellProfiles(),
                OperatingSystem.IsWindows(),
                OperatingSystem.IsMacOS());
            if (!string.IsNullOrWhiteSpace(configuredShell))
                resolvedShellPath = configuredShell;
            if (resolvedArgs is null && configuredArgs is { Count: > 0 })
                resolvedArgs = configuredArgs;
        }

        return new TerminalSessionOptions
        {
            TerminalId = terminalId,
            Title = input?.Title,
            ShellPath = resolvedShellPath,
            Args = resolvedArgs,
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

        string? activeEditorRoot = null;
        var activeTab = current.Peek();
        if (activeTab is not null &&
            !activeTab.Session.IsDisposed &&
            !string.IsNullOrWhiteSpace(activeTab.Document.Path) &&
            TryFindOwningWorkspaceRoot(activeTab.Document.Path, out var owningRoot))
        {
            activeEditorRoot = owningRoot;
        }

        string?[] candidates =
        [
            activeEditorRoot,
            WorkspaceFolderPath,
            WorkspaceScope?.WorkspaceRootPath,
            IsWorkspaceExplicitlyClosed ? null : ResolveDirectoryFromInitialPath(initialPath),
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
        CancelPendingTerminalLinkScan();

        ManagedTerminalInstance[] toDispose;
        lock (terminalSync)
        {
            toDispose = terminalInstances.ToArray();
            terminalInstances.Clear();
            terminalSplitGroups.Clear();
            terminalSplitWeightsByGroupKey.Clear();
            activeTerminalId = null;
        }
        terminalFileLinksById.Clear();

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

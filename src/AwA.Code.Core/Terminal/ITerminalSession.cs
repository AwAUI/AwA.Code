using System.Text;

namespace AwA.Code.Core.Terminal;

/// <summary>
/// Manages the lifecycle and raw byte I/O of a terminal shell or task process.
/// Real kernel PTY implementations set <see cref="IsPty"/> to <c>true</c>; pipe-based fallbacks
/// set <see cref="IsPty"/> to <c>false</c> and never impersonate an interactive PTY.
/// </summary>
public interface ITerminalSession : IAsyncDisposable
{
    string TerminalId { get; }
    string Title { get; }
    string WorkingDirectory { get; }

    /// <summary>
    /// <c>true</c> when backed by a real OS kernel PTY; <c>false</c> for non-PTY pipe fallbacks.
    /// </summary>
    bool IsPty { get; }

    int Columns { get; }
    int Rows { get; }
    int? ProcessId { get; }
    TerminalSessionState State { get; }
    int? ExitCode { get; }

    /// <summary>
    /// Delivers raw UTF-8 / VT100 output bytes sequentially from a bounded read queue.
    /// </summary>
    event Action<ReadOnlyMemory<byte>>? OutputReceived;

    /// <summary>
    /// Raised once when the underlying process exits, carrying its real OS exit code.
    /// </summary>
    event Action<int>? Exited;

    Task StartAsync(CancellationToken cancellation = default);

    /// <summary>
    /// Enqueues raw input bytes onto the serialized write channel shared by keyboard input,
    /// paste, and terminal protocol replies (<c>OutputReady</c>).
    /// </summary>
    ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellation = default);

    /// <summary>
    /// Resizes the terminal dimensions. Non-positive dimensions (<c>&lt;= 0</c>, such as hidden panels)
    /// are ignored and never written to the kernel PTY.
    /// </summary>
    void Resize(int columns, int rows);

    /// <summary>
    /// Terminates the session process group gracefully (<c>SIGHUP</c>/<c>SIGTERM</c>), escalating to
    /// <c>SIGKILL</c> on timeout, and ensures the child process is fully reaped.
    /// </summary>
    Task KillAsync(CancellationToken cancellation = default);
}

/// <summary>
/// Convenience helpers for writing UTF-8 text into an <see cref="ITerminalSession"/>.
/// </summary>
public static class TerminalSessionExtensions
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    public static ValueTask WriteAsync(
        this ITerminalSession session,
        string text,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(text);

        if (text.Length == 0)
            return ValueTask.CompletedTask;

        var bytes = Utf8NoBom.GetBytes(text);
        return session.WriteAsync(bytes, cancellation);
    }
}

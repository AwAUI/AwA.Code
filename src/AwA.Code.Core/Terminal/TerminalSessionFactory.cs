using AwA.Code.Core.Foundation;

namespace AwA.Code.Core.Terminal;

/// <summary>
/// Creates <see cref="ITerminalSession"/> instances appropriate for the host platform.
/// </summary>
public interface ITerminalSessionFactory
{
    /// <summary>
    /// <c>true</c> when the current platform supports a real OS kernel PTY session (<see cref="ITerminalSession.IsPty"/> = <c>true</c>).
    /// </summary>
    bool IsPtySupported { get; }

    /// <summary>
    /// Creates a real kernel PTY session on macOS/Linux, or explicitly falls back to a non-PTY
    /// <see cref="PipeTerminalSession"/> (<see cref="ITerminalSession.IsPty"/> = <c>false</c>) on platforms without PTY support.
    /// </summary>
    ITerminalSession Create(TerminalSessionOptions options);

    /// <summary>
    /// Explicitly creates a non-PTY pipe session (<see cref="ITerminalSession.IsPty"/> = <c>false</c>),
    /// e.g. for non-interactive tasks or platforms without PTY support.
    /// </summary>
    ITerminalSession CreatePipeFallback(TerminalSessionOptions options);
}

/// <summary>
/// Default cross-platform <see cref="ITerminalSessionFactory"/> that instantiates
/// <see cref="UnixPtyTerminalSession"/> on macOS/Linux and falls back to <see cref="PipeTerminalSession"/> elsewhere.
/// </summary>
public sealed class TerminalSessionFactory : ITerminalSessionFactory
{
    private readonly IDiagnosticSink diagnostics;

    public TerminalSessionFactory(IDiagnosticSink? diagnostics = null)
    {
        this.diagnostics = diagnostics ?? NullDiagnosticSink.Instance;
    }

    public static bool IsNativePtySupported =>
        UnixPtyNative.IsSupportedUnix || WindowsConPtyTerminalSession.IsSupported;

    public bool IsPtySupported => IsNativePtySupported;

    public ITerminalSession Create(TerminalSessionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (UnixPtyNative.IsSupportedUnix)
            return new UnixPtyTerminalSession(options, diagnostics);

        if (WindowsConPtyTerminalSession.IsSupported)
            return new WindowsConPtyTerminalSession(options, diagnostics);

        return new PipeTerminalSession(options, diagnostics);
    }

    public ITerminalSession CreatePipeFallback(TerminalSessionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new PipeTerminalSession(options, diagnostics);
    }
}

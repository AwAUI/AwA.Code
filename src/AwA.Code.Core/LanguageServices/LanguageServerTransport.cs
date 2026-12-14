using System.Diagnostics;
using AwA.Code.Core.Foundation;

namespace AwA.Code.Core.LanguageServices;

/// <summary>
/// Active bidirectional stream pair for a language server process or in-memory test transport.
/// <see cref="Input"/> is read by <c>LanguageClient</c> (server stdout); <see cref="Output"/> is written by <c>LanguageClient</c> (server stdin).
/// </summary>
public sealed class LanguageServerTransportConnection : IAsyncDisposable
{
    private readonly Func<ValueTask> disposeAsync;
    private int disposed;

    public LanguageServerTransportConnection(
        Stream input,
        Stream output,
        int? processId,
        Func<ValueTask> disposeAsync)
    {
        Input = input ?? throw new ArgumentNullException(nameof(input));
        Output = output ?? throw new ArgumentNullException(nameof(output));
        ProcessId = processId;
        this.disposeAsync = disposeAsync ?? throw new ArgumentNullException(nameof(disposeAsync));
    }

    public Stream Input { get; }
    public Stream Output { get; }
    public int? ProcessId { get; }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return ValueTask.CompletedTask;
        return disposeAsync();
    }
}

public interface ILanguageServerTransport
{
    Task<LanguageServerTransportConnection> StartAsync(
        LanguageServerDefinition definition,
        string workingDirectory,
        CancellationToken cancellation = default);
}

/// <summary>
/// Production stdio process launcher for language servers.
/// Strictly disables shell execution (<c>UseShellExecute = false</c>), passes arguments via
/// <see cref="ProcessStartInfo.ArgumentList"/>, drains stderr asynchronously to prevent pipe deadlocks,
/// and terminates/reaps the process tree cleanly on disposal.
/// </summary>
public sealed class StdioProcessLanguageServerTransport : ILanguageServerTransport
{
    private readonly IDiagnosticSink diagnostics;

    public StdioProcessLanguageServerTransport(IDiagnosticSink? diagnostics = null)
    {
        this.diagnostics = diagnostics ?? NullDiagnosticSink.Instance;
    }

    public static ProcessStartInfo CreateProcessStartInfo(
        LanguageServerDefinition definition,
        string workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(definition);

        if (!Path.IsPathFullyQualified(definition.Command) ||
            LanguageServerConfigParser.HasParentTraversalSegment(definition.Command))
        {
            throw new InvalidOperationException("Language server command must be a validated absolute path.");
        }

        var resolvedCommand = LanguageServerConfigParser.NormalizePathWithRealTarget(definition.Command);
        if (LanguageServerConfigParser.IsDisallowedShellExecutable(definition.Command) ||
            LanguageServerConfigParser.IsDisallowedShellExecutable(resolvedCommand))
        {
            throw new InvalidOperationException("Shell interpreters are not allowed as language server commands.");
        }

        if (definition.Environment is { Count: > 0 })
        {
            foreach (var (key, value) in definition.Environment)
            {
                if (!LanguageServerConfigParser.IsValidEnvironmentVariableName(key))
                    throw new InvalidOperationException("Language server definition contains an invalid environment variable name.");
                if (LanguageServerConfigParser.IsDisallowedEnvironmentVariable(key))
                    throw new InvalidOperationException("Language server definition contains a disallowed environment variable.");
                if (!LanguageServerConfigParser.IsValidEnvironmentVariableValue(value))
                    throw new InvalidOperationException("Language server definition contains an invalid environment variable value.");
            }
        }

        var effectiveWorkDir = !string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory)
            ? Path.GetFullPath(workingDirectory)
            : Path.GetDirectoryName(definition.Command) ?? Environment.CurrentDirectory;

        var startInfo = new ProcessStartInfo
        {
            FileName = definition.Command,
            WorkingDirectory = effectiveWorkDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        foreach (var arg in definition.Args)
            startInfo.ArgumentList.Add(arg);

        // Preserve safe parent environment variables while scrubbing high-risk loader/runtime injection variables.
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

        if (definition.Environment is { Count: > 0 })
        {
            foreach (var (key, value) in definition.Environment)
                startInfo.Environment[key] = value;
        }

        return startInfo;
    }

    public Task<LanguageServerTransportConnection> StartAsync(
        LanguageServerDefinition definition,
        string workingDirectory,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(definition);
        cancellation.ThrowIfCancellationRequested();

        var startInfo = CreateProcessStartInfo(definition, workingDirectory);
        if (!File.Exists(definition.Command))
            throw new FileNotFoundException("Configured language server executable does not exist.");

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException("Failed to start language server process.");
        }

        int pid = process.Id;
        var stderrCts = new CancellationTokenSource();
        var stderrDrainTask = DrainStderrAsync(process, stderrCts.Token);

        var connection = new LanguageServerTransportConnection(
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
                        using var waitCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
                        try
                        {
                            await process.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            if (!process.HasExited)
                            {
                                try { process.Kill(entireProcessTree: true); } catch { }
                                using var killWait = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                                try { await process.WaitForExitAsync(killWait.Token).ConfigureAwait(false); } catch { }
                            }
                        }
                    }
                }
                catch
                {
                }
                finally
                {
                    try { await stderrDrainTask.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); } catch { }
                    stderrCts.Dispose();
                    process.Dispose();
                }
            });

        diagnostics.RecordEvent(
            "language.server",
            "process_started",
            DiagnosticSeverity.Info,
            anonymousTargetId: DiagnosticSanitizer.SanitizeToken(definition.Id));

        return Task.FromResult(connection);
    }

    private static async Task DrainStderrAsync(Process process, CancellationToken ct)
    {
        try
        {
            var buffer = new char[2048];
            while (!ct.IsCancellationRequested)
            {
                int read = await process.StandardError.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                if (read <= 0)
                    break;
            }
        }
        catch
        {
            // Ignore stream closure / cancellation during shutdown.
        }
    }
}

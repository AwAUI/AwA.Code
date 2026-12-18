using System.Diagnostics;

namespace AwA.Code.Extensibility;

/// <summary>Process entry point for native AwA.Code extensions.</summary>
/// <example>
/// <code>
/// return await AwaExtensionHost.RunAsync&lt;MyExtension&gt;(args);
/// </code>
/// </example>
public static class AwaExtensionHost
{
    /// <summary>Environment variable that makes the host wait for a debugger before the protocol handshake.</summary>
    public const string WaitForDebuggerVariable = "AWA_EXT_WAIT_FOR_DEBUGGER";

    public static Task<int> RunAsync<TExtension>(string[] args)
        where TExtension : IAwaExtension, new() =>
        RunAsync(static () => new TExtension(), args);

    /// <summary>
    /// Runs the extension host loop on stdin/stdout until AwA.Code sends <c>shutdown</c> or closes the pipe.
    /// Returns the process exit code.
    /// </summary>
    public static async Task<int> RunAsync(Func<IAwaExtension> factory, string[] args)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _ = args;

        // stdout carries protocol frames only; route stray Console.Write* calls to stderr so they cannot corrupt it.
        var protocolOut = Console.OpenStandardOutput();
        Console.SetOut(Console.Error);
        var protocolIn = new StreamReader(Console.OpenStandardInput(), HostConnection.Utf8NoBom, detectEncodingFromByteOrderMarks: false);

        if (IsTruthy(Environment.GetEnvironmentVariable(WaitForDebuggerVariable)))
        {
            HostConnection.Log($"Waiting for a debugger to attach to process {Environment.ProcessId}...");
            while (!Debugger.IsAttached)
                Thread.Sleep(100);
        }

        await using var connection = new HostConnection(protocolOut, protocolIn);
        var runtime = new NativeHostRuntime(connection, factory);
        return await runtime.RunAsync().ConfigureAwait(false);
    }

    private static bool IsTruthy(string? value) =>
        value is "1" || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
}

using System.Collections;

namespace AwA.Code.Core.Terminal;

/// <summary>
/// Lifecycle state of an <see cref="ITerminalSession"/>.
/// </summary>
public enum TerminalSessionState
{
    Created = 0,
    Running = 1,
    Exited = 2,
    Faulted = 3,
    Disposed = 4,
}

/// <summary>
/// Configuration for creating an <see cref="ITerminalSession"/>.
/// Dimensions are clamped to safe positive PTY ranges (<c>[2..500] x [2..200]</c>) so zero dimensions
/// are never forwarded to the kernel PTY.
/// </summary>
public sealed record TerminalSessionOptions
{
    public const int MinColumns = 2;
    public const int MaxColumns = 500;
    public const int DefaultColumns = 80;

    public const int MinRows = 2;
    public const int MaxRows = 200;
    public const int DefaultRows = 24;

    public const int DefaultOutputQueueCapacity = 256;
    public const int DefaultInputQueueCapacity = 256;

    /// <summary>
    /// Optional stable terminal identifier. When omitted, a unique identifier is generated.
    /// </summary>
    public string? TerminalId { get; init; }

    /// <summary>
    /// Optional human-readable session title. Defaults to the executable file name.
    /// </summary>
    public string? Title { get; init; }

    /// <summary>
    /// Absolute path to the shell or executable to launch. When <c>null</c> or empty,
    /// the platform's safe interactive shell is auto-detected.
    /// </summary>
    public string? ShellPath { get; init; }

    /// <summary>
    /// Explicit argument vector passed directly to <c>posix_spawn</c> / <c>ProcessStartInfo.ArgumentList</c>
    /// without shell interpolation.
    /// </summary>
    public IReadOnlyList<string>? Args { get; init; }

    /// <summary>
    /// Required existing absolute working directory for the terminal process.
    /// Relative paths, traversal segments (<c>..</c>), and non-existent directories are rejected.
    /// </summary>
    public string WorkingDirectory { get; init; } = string.Empty;

    /// <summary>
    /// Initial terminal column count. Clamped to <c>[2..500]</c>.
    /// </summary>
    public int InitialColumns { get; init; } = DefaultColumns;

    /// <summary>
    /// Initial terminal row count. Clamped to <c>[2..200]</c>.
    /// </summary>
    public int InitialRows { get; init; } = DefaultRows;

    /// <summary>
    /// Optional environment variable overrides merged on top of the inherited process environment.
    /// Missing defaults for <c>TERM</c>, <c>COLORTERM</c>, and <c>LANG</c> are populated automatically.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Environment { get; init; }

    /// <summary>
    /// Capacity of the bounded output delivery queue providing backpressure between the PTY read loop
    /// and downstream subscribers.
    /// </summary>
    public int OutputQueueCapacity { get; init; } = DefaultOutputQueueCapacity;

    /// <summary>
    /// Capacity of the bounded serialized input write queue shared by user input, paste, and terminal
    /// protocol responses (<c>OutputReady</c>).
    /// </summary>
    public int InputQueueCapacity { get; init; } = DefaultInputQueueCapacity;

    /// <summary>
    /// Grace window after sending <c>SIGHUP</c>/<c>SIGTERM</c> during <see cref="ITerminalSession.KillAsync"/>
    /// or <see cref="IAsyncDisposable.DisposeAsync"/> before escalating to <c>SIGKILL</c>.
    /// </summary>
    public TimeSpan GracefulShutdownTimeout { get; init; } = TimeSpan.FromMilliseconds(1500);

    public static int ClampColumns(int columns) => Math.Clamp(columns, MinColumns, MaxColumns);

    public static int ClampRows(int rows) => Math.Clamp(rows, MinRows, MaxRows);
}

/// <summary>
/// Validated, immutable snapshot of normalized terminal launch parameters.
/// </summary>
internal sealed record ValidatedTerminalLaunchConfig(
    string TerminalId,
    string Title,
    string ShellPath,
    IReadOnlyList<string> Args,
    string WorkingDirectory,
    int InitialColumns,
    int InitialRows,
    IReadOnlyDictionary<string, string> Environment,
    int OutputQueueCapacity,
    int InputQueueCapacity,
    TimeSpan GracefulShutdownTimeout);

/// <summary>
/// Safe platform shell detection, working-directory validation, and environment normalization helpers.
/// </summary>
public static class TerminalShellResolver
{
    public const string DefaultTerm = "xterm-256color";
    public const string DefaultColorTerm = "truecolor";
    public const string DefaultLang = "en_US.UTF-8";

    /// <summary>
    /// Detects the safest available platform shell executable without performing shell command evaluation.
    /// On macOS, prefers a validated <c>SHELL</c> environment variable, then <c>/bin/zsh</c>, <c>/bin/bash</c>, <c>/bin/sh</c>.
    /// On Linux, prefers a validated <c>SHELL</c> environment variable, then <c>/bin/bash</c>, <c>/bin/sh</c>.
    /// </summary>
    public static string ResolveDefaultShellPath()
    {
        if (OperatingSystem.IsMacOS())
        {
            if (TryValidateCandidateShell(Environment.GetEnvironmentVariable("SHELL"), out var envShell))
                return envShell;

            ReadOnlySpan<string> macCandidates = ["/bin/zsh", "/bin/bash", "/bin/sh"];
            foreach (var candidate in macCandidates)
            {
                if (TryValidateCandidateShell(candidate, out var valid))
                    return valid;
            }

            throw new InvalidOperationException("No usable macOS shell executable was found (/bin/zsh, /bin/bash, /bin/sh).");
        }

        if (OperatingSystem.IsLinux())
        {
            if (TryValidateCandidateShell(Environment.GetEnvironmentVariable("SHELL"), out var envShell))
                return envShell;

            ReadOnlySpan<string> linuxCandidates = ["/bin/bash", "/usr/bin/bash", "/bin/sh", "/usr/bin/sh"];
            foreach (var candidate in linuxCandidates)
            {
                if (TryValidateCandidateShell(candidate, out var valid))
                    return valid;
            }

            throw new InvalidOperationException("No usable Linux shell executable was found (/bin/bash, /bin/sh).");
        }

        if (OperatingSystem.IsWindows())
        {
            if (TryFindWindowsShellExecutable("pwsh.exe", out var pwshPath))
                return pwshPath;

            var systemDir = Environment.SystemDirectory;
            string[] winCandidates =
            [
                Path.Combine(systemDir, "WindowsPowerShell", "v1.0", "powershell.exe"),
                Environment.GetEnvironmentVariable("COMSPEC") ?? string.Empty,
                Path.Combine(systemDir, "cmd.exe"),
            ];
            foreach (var candidate in winCandidates)
            {
                if (TryValidateCandidateShell(candidate, out var valid))
                    return valid;
            }

            if (TryFindWindowsShellExecutable("powershell.exe", out var psPath))
                return psPath;
            if (TryFindWindowsShellExecutable("cmd.exe", out var cmdPath))
                return cmdPath;

            throw new InvalidOperationException("No usable Windows shell executable was found.");
        }

        throw new PlatformNotSupportedException("Unsupported operating system for default shell resolution.");
    }

    internal static bool TryFindWindowsShellExecutable(string executableName, out string resolvedPath)
    {
        resolvedPath = string.Empty;
        if (string.IsNullOrWhiteSpace(executableName))
            return false;

        if (string.Equals(executableName, "pwsh.exe", StringComparison.OrdinalIgnoreCase))
        {
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string[] knownPwshPaths =
            [
                !string.IsNullOrWhiteSpace(programFiles) ? Path.Combine(programFiles, "PowerShell", "7", "pwsh.exe") : string.Empty,
                !string.IsNullOrWhiteSpace(programFiles) ? Path.Combine(programFiles, "PowerShell", "7-preview", "pwsh.exe") : string.Empty,
                !string.IsNullOrWhiteSpace(localAppData) ? Path.Combine(localAppData, "Microsoft", "WindowsApps", "pwsh.exe") : string.Empty,
            ];
            for (int i = 0; i < knownPwshPaths.Length; i++)
            {
                if (TryValidateCandidateShell(knownPwshPaths[i], out resolvedPath))
                    return true;
            }
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            var dirs = pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < dirs.Length; i++)
            {
                var dir = dirs[i].Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(dir))
                    continue;
                try
                {
                    var candidate = Path.Combine(dir, executableName);
                    if (TryValidateCandidateShell(candidate, out resolvedPath))
                        return true;
                }
                catch
                {
                    // Ignore malformed PATH entries.
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Validates that <paramref name="workingDirectory"/> is an existing, fully qualified directory
    /// free of NUL/control characters and relative traversal (<c>..</c>) segments.
    /// </summary>
    public static string ValidateWorkingDirectory(string? workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory))
            throw new ArgumentException("Working directory must be a non-empty absolute directory path.", nameof(workingDirectory));

        if (ContainsForbiddenPathChars(workingDirectory))
            throw new ArgumentException("Working directory contains forbidden control or NUL characters.", nameof(workingDirectory));

        if (!Path.IsPathFullyQualified(workingDirectory))
            throw new ArgumentException("Working directory must be an absolute path.", nameof(workingDirectory));

        if (ContainsParentTraversalSegment(workingDirectory))
            throw new ArgumentException("Working directory must not contain relative '..' traversal segments.", nameof(workingDirectory));

        var fullPath = TrimTrailingSeparatorsUnlessRoot(Path.GetFullPath(workingDirectory));
        if (!Directory.Exists(fullPath))
            throw new DirectoryNotFoundException($"Working directory does not exist: '{fullPath}'.");

        return fullPath;
    }

    /// <summary>
    /// Validates an explicit <paramref name="shellPath"/> or resolves the platform default when omitted.
    /// Explicit paths must be fully qualified, free of traversal/control characters, exist on disk,
    /// and be executable on Unix platforms.
    /// </summary>
    public static string ValidateShellPath(string? shellPath)
    {
        if (string.IsNullOrWhiteSpace(shellPath))
            return ResolveDefaultShellPath();

        if (shellPath.Length != shellPath.Trim().Length)
            throw new ArgumentException("Shell path must not contain leading or trailing whitespace.", nameof(shellPath));

        if (ContainsForbiddenPathChars(shellPath))
            throw new ArgumentException("Shell path contains forbidden control or NUL characters.", nameof(shellPath));

        if (!Path.IsPathFullyQualified(shellPath))
            throw new ArgumentException("Shell path must be an absolute executable path.", nameof(shellPath));

        if (ContainsParentTraversalSegment(shellPath))
            throw new ArgumentException("Shell path must not contain relative '..' traversal segments.", nameof(shellPath));

        var fullPath = Path.GetFullPath(shellPath);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"Shell executable does not exist: '{fullPath}'.", fullPath);

        if ((OperatingSystem.IsMacOS() || OperatingSystem.IsLinux()) && !UnixPtyNative.IsExecutable(fullPath))
            throw new UnauthorizedAccessException($"Shell path is not executable: '{fullPath}'.");

        return fullPath;
    }

    /// <summary>
    /// Validates and defensively copies an explicit argument vector.
    /// </summary>
    public static IReadOnlyList<string> ValidateArgs(IReadOnlyList<string>? args)
    {
        if (args is null || args.Count == 0)
            return [];

        var copy = new string[args.Count];
        for (int i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg is null)
                throw new ArgumentException($"Terminal argument at index {i} must not be null.", nameof(args));
            if (arg.Contains('\0'))
                throw new ArgumentException($"Terminal argument at index {i} must not contain NUL characters.", nameof(args));
            copy[i] = arg;
        }

        return copy;
    }

    /// <summary>
    /// Builds the child environment dictionary by inheriting the current process environment,
    /// aligning <c>PWD</c> with <paramref name="workingDirectory"/>, merging validated overrides,
    /// and ensuring <c>TERM</c>, <c>COLORTERM</c>, and <c>LANG</c> defaults are populated when unset.
    /// </summary>
    public static IReadOnlyDictionary<string, string> BuildEnvironment(
        IReadOnlyDictionary<string, string>? overrides,
        string? workingDirectory = null)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var env = new Dictionary<string, string>(comparer);

        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key &&
                entry.Value is string value &&
                key.Length > 0 &&
                !key.Contains('=') &&
                !key.Contains('\0') &&
                !value.Contains('\0'))
            {
                env[key] = value;
            }
        }

        if (!string.IsNullOrEmpty(workingDirectory))
            env["PWD"] = workingDirectory;

        var explicitKeys = new HashSet<string>(comparer);
        if (overrides is not null)
        {
            foreach (var pair in overrides)
            {
                if (string.IsNullOrEmpty(pair.Key))
                    throw new ArgumentException("Environment variable name must not be null or empty.", nameof(overrides));
                if (pair.Key.Contains('=') || pair.Key.Contains('\0'))
                    throw new ArgumentException($"Environment variable name '{pair.Key}' contains invalid characters.", nameof(overrides));
                if (pair.Value is null)
                    throw new ArgumentException($"Environment variable '{pair.Key}' must not have a null value.", nameof(overrides));
                if (pair.Value.Contains('\0'))
                    throw new ArgumentException($"Environment variable '{pair.Key}' value must not contain NUL characters.", nameof(overrides));

                env[pair.Key] = pair.Value;
                explicitKeys.Add(pair.Key);
            }
        }

        if (!explicitKeys.Contains("TERM") &&
            (!env.TryGetValue("TERM", out var existingTerm) ||
             string.IsNullOrWhiteSpace(existingTerm) ||
             string.Equals(existingTerm, "dumb", StringComparison.OrdinalIgnoreCase)))
        {
            env["TERM"] = DefaultTerm;
        }

        if (!explicitKeys.Contains("COLORTERM") &&
            (!env.TryGetValue("COLORTERM", out var existingColorTerm) ||
             string.IsNullOrWhiteSpace(existingColorTerm)))
        {
            env["COLORTERM"] = DefaultColorTerm;
        }

        if (!explicitKeys.Contains("LANG") &&
            (!env.TryGetValue("LANG", out var existingLang) ||
             string.IsNullOrWhiteSpace(existingLang)))
        {
            env["LANG"] = DefaultLang;
        }

        return env;
    }

    internal static ValidatedTerminalLaunchConfig ValidateAndNormalize(TerminalSessionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var workingDirectory = ValidateWorkingDirectory(options.WorkingDirectory);
        var shellPath = ValidateShellPath(options.ShellPath);
        var args = ValidateArgs(options.Args);
        var environment = BuildEnvironment(options.Environment, workingDirectory);

        if (options.OutputQueueCapacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "OutputQueueCapacity must be a positive integer.");
        if (options.InputQueueCapacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "InputQueueCapacity must be a positive integer.");
        if (options.GracefulShutdownTimeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "GracefulShutdownTimeout must not be negative.");

        var terminalId = string.IsNullOrWhiteSpace(options.TerminalId)
            ? $"term-{Guid.NewGuid():N}"
            : options.TerminalId.Trim();

        var title = string.IsNullOrWhiteSpace(options.Title)
            ? ResolveDefaultTitle(shellPath)
            : SanitizeTitle(options.Title);

        return new ValidatedTerminalLaunchConfig(
            TerminalId: terminalId,
            Title: title,
            ShellPath: shellPath,
            Args: args,
            WorkingDirectory: workingDirectory,
            InitialColumns: TerminalSessionOptions.ClampColumns(options.InitialColumns),
            InitialRows: TerminalSessionOptions.ClampRows(options.InitialRows),
            Environment: environment,
            OutputQueueCapacity: options.OutputQueueCapacity,
            InputQueueCapacity: options.InputQueueCapacity,
            GracefulShutdownTimeout: options.GracefulShutdownTimeout);
    }

    private static bool TryValidateCandidateShell(string? candidate, out string validatedPath)
    {
        validatedPath = string.Empty;
        if (string.IsNullOrWhiteSpace(candidate))
            return false;

        var trimmed = candidate.Trim();
        if (trimmed.Length != candidate.Length ||
            ContainsForbiddenPathChars(trimmed) ||
            !Path.IsPathFullyQualified(trimmed) ||
            ContainsParentTraversalSegment(trimmed))
        {
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(trimmed);
        }
        catch (Exception)
        {
            return false;
        }

        if (!File.Exists(fullPath))
            return false;

        if ((OperatingSystem.IsMacOS() || OperatingSystem.IsLinux()) && !UnixPtyNative.IsExecutable(fullPath))
            return false;

        validatedPath = fullPath;
        return true;
    }

    private static string ResolveDefaultTitle(string shellPath)
    {
        var fileName = Path.GetFileName(shellPath);
        return string.IsNullOrWhiteSpace(fileName) ? "terminal" : fileName;
    }

    private static string SanitizeTitle(string title)
    {
        var trimmed = title.Trim();
        return trimmed.Replace('\r', ' ').Replace('\n', ' ').Replace('\0', ' ');
    }

    private static bool ContainsForbiddenPathChars(string path)
    {
        for (int i = 0; i < path.Length; i++)
        {
            char c = path[i];
            if (c == '\0' || c == '\r' || c == '\n')
                return true;
        }

        return false;
    }

    private static bool ContainsParentTraversalSegment(string path)
    {
        var start = 0;
        for (int i = 0; i <= path.Length; i++)
        {
            if (i == path.Length || path[i] == '/' || path[i] == '\\')
            {
                if (i - start == 2 && path[start] == '.' && path[start + 1] == '.')
                    return true;
                start = i + 1;
            }
        }

        return false;
    }

    private static string TrimTrailingSeparatorsUnlessRoot(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath);
        if (!string.IsNullOrEmpty(root) && string.Equals(fullPath, root, StringComparison.Ordinal))
            return fullPath;

        return Path.TrimEndingDirectorySeparator(fullPath);
    }
}

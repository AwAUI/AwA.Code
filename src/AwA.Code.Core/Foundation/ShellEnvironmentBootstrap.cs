using System.Diagnostics;
using System.Text;
using AwA.Code.Core.Localization;

namespace AwA.Code.Core.Foundation;

/// <summary>
/// Bootstraps the desktop process environment when launched from OS GUI launchers
/// (such as macOS Finder / Spotlight / Dock or Linux desktop entries) where <c>PATH</c>
/// is typically stripped down to <c>/usr/bin:/bin:/usr/sbin:/sbin</c>, and resolves
/// developer runtimes such as Node.js for the Extension Host and language tools.
/// </summary>
public static class ShellEnvironmentBootstrap
{
    private const string SentinelStart = "__AWA_CODE_SHELL_ENV_START__";
    private const string SentinelEnd = "__AWA_CODE_SHELL_ENV_END__";
    private const int DefaultShellProbeTimeoutMs = 2_000;

    private static readonly string[] AllowedShellNames = ["zsh", "bash", "sh", "fish", "ksh"];

    private static readonly string[] InheritedDeveloperEnvKeys =
    [
        "DOTNET_ROOT",
        "DOTNET_ROOT_X64",
        "DOTNET_ROOT_ARM64",
        "NVM_DIR",
        "NVM_BIN",
        "VOLTA_HOME",
        "FNM_DIR",
        "FNM_MULTISHELL_PATH",
        "ASDF_DIR",
        "ASDF_DATA_DIR",
        "MISE_DATA_DIR",
        "GOPATH",
        "GOROOT",
        "CARGO_HOME",
        "RUSTUP_HOME",
        "JAVA_HOME",
        "PYENV_ROOT",
        "HOMEBREW_PREFIX",
        "HOMEBREW_CELLAR",
        "HOMEBREW_REPOSITORY",
        "HTTP_PROXY",
        "HTTPS_PROXY",
        "ALL_PROXY",
        "NO_PROXY",
        "http_proxy",
        "https_proxy",
        "all_proxy",
        "no_proxy",
        "LANG",
        "LC_ALL",
        "LC_CTYPE",
    ];

    private static int bootstrapped;
    private static string? terminalSearchPath;
    private static Dictionary<string, string>? extensionShellDefaults;
    private static Task<string?>? backgroundLoadTask;

    /// <summary>
    /// Starts desktop environment bootstrapping on a background thread so GUI window creation
    /// and first-frame presentation never block on login shell initialization (<c>zsh -i -l</c>).
    /// Consumers that require the enriched environment (<see cref="ResolveNodeExecutable"/>,
    /// <see cref="BuildEnrichedPathForChildProcess"/>, <see cref="PrepareExtensionHostEnvironment"/>)
    /// await completion on demand.
    /// </summary>
    public static Task<string?> StartDesktopEnvironmentLoadInBackground()
    {
        if (Volatile.Read(ref bootstrapped) != 0)
            return Volatile.Read(ref backgroundLoadTask) ?? Task.FromResult(terminalSearchPath);

        terminalSearchPath ??= Environment.GetEnvironmentVariable("PATH");
        var existing = Volatile.Read(ref backgroundLoadTask);
        if (existing is not null)
            return existing;

        var created = Task.Run(EnsureDesktopEnvironmentLoaded);
        var raced = Interlocked.CompareExchange(ref backgroundLoadTask, created, null);
        return raced ?? created;
    }

    /// <summary>
    /// Waits for any in-flight background environment load started by
    /// <see cref="StartDesktopEnvironmentLoadInBackground"/> (up to <paramref name="timeout"/>).
    /// Returns immediately if no background load is active or it has already completed.
    /// </summary>
    public static string? WaitForDesktopEnvironment(TimeSpan? timeout = null)
    {
        var task = Volatile.Read(ref backgroundLoadTask);
        if (task is null)
            return terminalSearchPath;
        if (task.IsCompleted)
            return task.IsCompletedSuccessfully ? task.Result : terminalSearchPath;

        try
        {
            var effectiveTimeout = timeout ?? TimeSpan.FromMilliseconds(DefaultShellProbeTimeoutMs + 250);
            if (task.Wait(effectiveTimeout))
                return task.Result;
        }
        catch
        {
            // Environment bootstrap is strictly best-effort.
        }

        return terminalSearchPath;
    }

    /// <summary>
    /// Asynchronously waits for any in-flight background environment load started by
    /// <see cref="StartDesktopEnvironmentLoadInBackground"/>.
    /// </summary>
    public static async Task<string?> WaitForDesktopEnvironmentAsync(CancellationToken cancellation = default)
    {
        var task = Volatile.Read(ref backgroundLoadTask);
        if (task is null)
            return terminalSearchPath;
        if (task.IsCompleted)
            return task.IsCompletedSuccessfully ? task.Result : terminalSearchPath;

        try
        {
            return await task.WaitAsync(cancellation).ConfigureAwait(false);
        }
        catch
        {
            return terminalSearchPath;
        }
    }

    /// <summary>
    /// Idempotently enriches the current process <c>PATH</c> and key developer runtime
    /// environment variables from the user's login shell (on Unix) and well-known
    /// platform installation directories. Returns the terminal's PATH before adding app-only
    /// fallback directories. Safe to call once early in <c>Main</c>.
    /// </summary>
    public static string? EnsureDesktopEnvironmentLoaded()
    {
        if (Interlocked.Exchange(ref bootstrapped, 1) != 0)
            return terminalSearchPath;

        terminalSearchPath = Environment.GetEnvironmentVariable("PATH");
        try
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            Dictionary<string, string>? shellEnv = null;

            if ((OperatingSystem.IsMacOS() || OperatingSystem.IsLinux()) &&
                !IsTruthy(Environment.GetEnvironmentVariable("AWACODE_SKIP_SHELL_ENV")))
            {
                shellEnv = TryCaptureUnixShellEnvironment(TimeSpan.FromMilliseconds(DefaultShellProbeTimeoutMs));
            }

            if (shellEnv is not null)
            {
                // Keep shell-only exports local to extension launches, not every desktop subprocess.
                extensionShellDefaults = GetExtensionShellDefaults(shellEnv, Environment.GetEnvironmentVariable);
                foreach (var key in InheritedDeveloperEnvKeys)
                {
                    if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(key)) &&
                        shellEnv.TryGetValue(key, out var val) &&
                        !string.IsNullOrEmpty(val))
                    {
                        Environment.SetEnvironmentVariable(key, val);
                    }
                }
            }

            var currentPath = Environment.GetEnvironmentVariable("PATH");
            string? shellPath = null;
            shellEnv?.TryGetValue("PATH", out shellPath);
            if (!string.IsNullOrWhiteSpace(shellPath))
                terminalSearchPath = shellPath;

            var fallbackDirs = EnumerateWellKnownToolDirectories(
                home,
                isWindows: OperatingSystem.IsWindows(),
                isMacOS: OperatingSystem.IsMacOS(),
                directoryExists: Directory.Exists);

            var mergedPath = MergePathEntries(
                shellPath,
                currentPath,
                fallbackDirs,
                home,
                Path.PathSeparator,
                isWindows: OperatingSystem.IsWindows());

            if (!string.IsNullOrEmpty(mergedPath) &&
                !string.Equals(mergedPath, currentPath, StringComparison.Ordinal))
            {
                Environment.SetEnvironmentVariable("PATH", mergedPath);
            }
        }
        catch
        {
            // Environment bootstrap is strictly best-effort and must never crash startup.
        }

        return terminalSearchPath;
    }

    internal static Dictionary<string, string> GetExtensionShellDefaults(
        Dictionary<string, string> shell, Func<string, string?> inherited)
    {
        Dictionary<string, string> defaults = [with(StringComparer.Ordinal)];
        foreach (var (key, value) in shell)
        {
            // Exclude probe overrides, shell bookkeeping and the separately merged PATH.
            if (key is "PATH" or "TERM" or "ZSH_DISABLE_COMPFIX" or "NONINTERACTIVE" or
                "PWD" or "OLDPWD" or "SHLVL" or "_" || inherited(key) is not null)
                continue;

            defaults[key] = value;
        }
        return defaults;
    }

    internal static void PrepareExtensionHostEnvironment(IDictionary<string, string?> environment, bool isolated)
    {
        if (!isolated)
            _ = WaitForDesktopEnvironment();

        if (!isolated && extensionShellDefaults is { } defaults)
        {
            foreach (var (key, value) in defaults)
                environment.TryAdd(key, value);
        }

        // The bridge is itself a Node process. Apply Code OSS removeDangerousEnvVariables
        // before Node starts, and don't let it attach to a parent Node IPC channel.
        List<string>? keysToRemove = null;
        foreach (var key in environment.Keys)
        {
            if (IsDangerousNodeEnvKey(key.AsSpan()))
                (keysToRemove ??= [with(capacity: 4)]).Add(key);
        }
        if (keysToRemove is not null)
        {
            for (int i = 0; i < keysToRemove.Count; i++)
                environment.Remove(keysToRemove[i]);
        }
    }

    /// <summary>
    /// Environment for native (NativeAOT) extension hosts: the same shell defaults and Node scrubbing as the bridge,
    /// plus removal of dynamic-loader and .NET injection hooks (<c>DYLD_*</c>, <c>LD_PRELOAD</c>,
    /// <c>DOTNET_STARTUP_HOOKS</c>, CoreCLR profiler variables).
    /// </summary>
    internal static void PrepareNativeExtensionHostEnvironment(IDictionary<string, string?> environment)
    {
        PrepareExtensionHostEnvironment(environment, isolated: false);
        List<string>? keysToRemove = null;
        foreach (var key in environment.Keys)
        {
            var span = key.AsSpan();
            if (span.StartsWith("DYLD_", StringComparison.OrdinalIgnoreCase) ||
                span.Equals("LD_PRELOAD", StringComparison.OrdinalIgnoreCase) ||
                span.Equals("LD_AUDIT", StringComparison.OrdinalIgnoreCase) ||
                span.Equals("DOTNET_STARTUP_HOOKS", StringComparison.OrdinalIgnoreCase) ||
                span.StartsWith("CORECLR_ENABLE_PROFILING", StringComparison.OrdinalIgnoreCase) ||
                span.StartsWith("CORECLR_PROFILER", StringComparison.OrdinalIgnoreCase) ||
                span.StartsWith("DOTNET_PROFILER", StringComparison.OrdinalIgnoreCase))
            {
                (keysToRemove ??= [with(capacity: 4)]).Add(key);
            }
        }
        if (keysToRemove is not null)
        {
            for (int i = 0; i < keysToRemove.Count; i++)
                environment.Remove(keysToRemove[i]);
        }
    }

    private static bool IsDangerousNodeEnvKey(ReadOnlySpan<char> key) =>
        key.Equals("DEBUG", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("NODE_OPTIONS", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("VSCODE_NODE_OPTIONS", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("LD_PRELOAD", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("DYLD_INSERT_LIBRARIES", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("NODE_CHANNEL_FD", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("NODE_CHANNEL_SERIALIZATION_MODE", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Resolves the Node.js executable path for starting the Extension Host.
    /// Explicit paths (containing a directory separator or rooted) are returned verbatim;
    /// bare <c>"node"</c> / <c>"node.exe"</c> is resolved against <c>PATH</c> and standard
    /// platform installation locations (Homebrew, official installer, nvm, Volta, fnm, asdf, mise).
    /// </summary>
    public static string ResolveNodeExecutable(string? configuredExecutable, UiLocalizer? localizer = null)
    {
        _ = WaitForDesktopEnvironment();
        var requested = string.IsNullOrWhiteSpace(configuredExecutable) ? "node" : configuredExecutable.Trim();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        var nvmBin = Environment.GetEnvironmentVariable("NVM_BIN");

        if (TryResolveNodeExecutable(
                requested,
                pathEnv,
                home,
                nvmBin,
                isWindows: OperatingSystem.IsWindows(),
                isMacOS: OperatingSystem.IsMacOS(),
                fileExists: File.Exists,
                directoryExists: Directory.Exists,
                out var resolved))
        {
            return resolved;
        }

        if (IsBareNodeName(requested))
        {
            throw new FileNotFoundException(
                localizer.Text("core.shell.nodeNotFound",
                    "Node.js runtime (node) not found, so the extension host cannot start. Install Node.js (v20+ recommended), or specify the node path with the --node argument or the AWACODE_NODE_EXECUTABLE environment variable."),
                requested);
        }

        return requested;
    }

    /// <summary>
    /// Builds an enriched <c>PATH</c> value suitable for child processes (such as the Extension Host)
    /// ensuring the resolved Node.js directory and standard developer tool directories are present.
    /// </summary>
    public static string BuildEnrichedPathForChildProcess(string? resolvedNodeExecutable = null)
    {
        _ = WaitForDesktopEnvironment();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var currentPath = Environment.GetEnvironmentVariable("PATH");
        string? nodeDir = null;
        if (!string.IsNullOrWhiteSpace(resolvedNodeExecutable) && Path.IsPathRooted(resolvedNodeExecutable))
            nodeDir = Path.GetDirectoryName(resolvedNodeExecutable);

        var fallbackDirs = EnumerateWellKnownToolDirectories(
            home,
            isWindows: OperatingSystem.IsWindows(),
            isMacOS: OperatingSystem.IsMacOS(),
            directoryExists: Directory.Exists);

        return MergePathEntries(
            nodeDir,
            currentPath,
            fallbackDirs,
            home,
            Path.PathSeparator,
            isWindows: OperatingSystem.IsWindows());
    }

    internal static bool TryResolveNodeExecutable(
        string requested,
        string? pathEnv,
        string? homeDirectory,
        string? nvmBinEnv,
        bool isWindows,
        bool isMacOS,
        Func<string, bool> fileExists,
        Func<string, bool> directoryExists,
        out string resolved)
    {
        if (string.IsNullOrWhiteSpace(requested))
            requested = isWindows ? "node.exe" : "node";

        // Respect explicit paths (rooted or relative with directory separators).
        if (Path.IsPathRooted(requested) ||
            requested.Contains('/') ||
            requested.Contains('\\'))
        {
            resolved = requested;
            return true;
        }

        var pathSeparator = isWindows ? ';' : ':';
        var candidateNames = isWindows
            ? (requested.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? [requested]
                : new[] { requested + ".exe", requested + ".cmd", requested })
            : new[] { requested };

        // 1. Search current PATH entries first.
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var rawDir in pathEnv.Split(pathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var dir = ExpandLeadingTilde(rawDir, homeDirectory);
                if (string.IsNullOrWhiteSpace(dir))
                    continue;

                for (int i = 0; i < candidateNames.Length; i++)
                {
                    var candidate = isWindows ? Path.Combine(dir, candidateNames[i]) : dir.TrimEnd('/') + "/" + candidateNames[i];
                    if (fileExists(candidate))
                    {
                        resolved = candidate;
                        return true;
                    }
                }
            }
        }

        if (!IsBareNodeName(requested))
        {
            resolved = requested;
            return false;
        }

        // 2. Check NVM_BIN if exported.
        var binaryName = isWindows ? "node.exe" : "node";
        if (!string.IsNullOrWhiteSpace(nvmBinEnv))
        {
            var expanded = ExpandLeadingTilde(nvmBinEnv.Trim(), homeDirectory);
            var candidate = Path.Combine(expanded, binaryName);
            if (fileExists(candidate))
            {
                resolved = candidate;
                return true;
            }
        }

        // 3. Search well-known Node.js & developer tool directories (covers macOS Finder / Spotlight launches).
        foreach (var dir in EnumerateWellKnownToolDirectories(homeDirectory, isWindows, isMacOS, directoryExists))
        {
            var candidate = isWindows ? Path.Combine(dir, binaryName) : dir.TrimEnd('/') + "/" + binaryName;
            if (fileExists(candidate))
            {
                resolved = candidate;
                return true;
            }
        }

        resolved = requested;
        return false;
    }

    internal static IReadOnlyList<string> EnumerateWellKnownToolDirectories(
        string? homeDirectory,
        bool isWindows,
        bool isMacOS,
        Func<string, bool> directoryExists)
    {
        List<string> dirs = [with(capacity: 24)];
        HashSet<string> seen = [with(capacity: 24, comparer: isWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)];

        void AddIfExists(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir))
                return;
            var normalized = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (normalized.Length == 0)
                normalized = dir;
            if (seen.Add(normalized) && directoryExists(normalized))
                dirs.Add(normalized);
        }

        if (isWindows)
        {
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

            AddIfExists(Environment.GetEnvironmentVariable("NVM_SYMLINK"));
            AddIfExists(Path.Combine(programFiles, "nodejs"));
            AddIfExists(Path.Combine(programFilesX86, "nodejs"));
            if (!string.IsNullOrWhiteSpace(localAppData))
                AddIfExists(Path.Combine(localAppData, "Programs", "nodejs"));
            if (!string.IsNullOrWhiteSpace(appData))
                AddIfExists(Path.Combine(appData, "nvm", "current"));

            var voltaHome = Environment.GetEnvironmentVariable("VOLTA_HOME");
            if (!string.IsNullOrWhiteSpace(voltaHome))
                AddIfExists(Path.Combine(voltaHome, "bin"));
            if (!string.IsNullOrWhiteSpace(homeDirectory))
            {
                AddIfExists(Path.Combine(homeDirectory, ".volta", "bin"));
                AddIfExists(Path.Combine(homeDirectory, ".dotnet", "tools"));
                AddIfExists(Path.Combine(homeDirectory, ".cargo", "bin"));
            }

            AddIfExists(Path.Combine(programFiles, "dotnet"));
            return dirs;
        }

        // Unix (macOS / Linux)
        if (isMacOS)
        {
            AddIfExists("/opt/homebrew/bin");
            AddIfExists("/opt/homebrew/sbin");
        }

        AddIfExists("/usr/local/bin");
        AddIfExists("/usr/local/sbin");
        AddIfExists("/usr/local/share/dotnet");
        AddIfExists("/usr/local/go/bin");

        if (!string.IsNullOrWhiteSpace(homeDirectory))
        {
            AddIfExists(Path.Combine(homeDirectory, ".local", "bin"));
            AddIfExists(Path.Combine(homeDirectory, ".volta", "bin"));
            AddIfExists(Path.Combine(homeDirectory, ".fnm", "aliases", "default", "bin"));
            AddIfExists(Path.Combine(homeDirectory, ".asdf", "shims"));
            AddIfExists(Path.Combine(homeDirectory, ".local", "share", "mise", "shims"));
            AddIfExists(Path.Combine(homeDirectory, ".npm-global", "bin"));

            var nvmDir = Environment.GetEnvironmentVariable("NVM_DIR");
            var nvmRoot = !string.IsNullOrWhiteSpace(nvmDir)
                ? ExpandLeadingTilde(nvmDir.Trim(), homeDirectory)
                : Path.Combine(homeDirectory, ".nvm");
            var nvmVersionsDir = Path.Combine(nvmRoot, "versions", "node");
            if (directoryExists(nvmVersionsDir))
            {
                foreach (var binDir in EnumerateNvmNodeBinDirectoriesDescending(nvmVersionsDir, directoryExists))
                    AddIfExists(binDir);
            }

            AddIfExists(Path.Combine(homeDirectory, ".dotnet"));
            AddIfExists(Path.Combine(homeDirectory, ".dotnet", "tools"));
            AddIfExists(Path.Combine(homeDirectory, ".cargo", "bin"));
            AddIfExists(Path.Combine(homeDirectory, "go", "bin"));
        }

        if (isMacOS)
            AddIfExists("/opt/local/bin");

        AddIfExists("/usr/bin");
        AddIfExists("/bin");
        AddIfExists("/usr/sbin");
        AddIfExists("/sbin");

        return dirs;
    }

    internal static IReadOnlyList<string> EnumerateNvmNodeBinDirectoriesDescending(
        string nvmVersionsNodeDir,
        Func<string, bool> directoryExists)
    {
        try
        {
            var entries = Directory.GetDirectories(nvmVersionsNodeDir);
            var parsed = new List<(Version Version, string BinDir)>(entries.Length);
            for (int i = 0; i < entries.Length; i++)
            {
                var name = Path.GetFileName(entries[i]);
                if (string.IsNullOrWhiteSpace(name))
                    continue;

                var verText = name.StartsWith('v') || name.StartsWith('V') ? name[1..] : name;
                int dashIdx = verText.IndexOf('-');
                if (dashIdx > 0)
                    verText = verText[..dashIdx];

                if (!Version.TryParse(verText, out var parsedVer))
                    parsedVer = new Version(0, 0, 0);

                var binDir = Path.Combine(entries[i], "bin");
                if (directoryExists(binDir))
                    parsed.Add((parsedVer, binDir));
            }

            parsed.Sort(static (a, b) => b.Version.CompareTo(a.Version));
            var result = new List<string>(parsed.Count);
            for (int i = 0; i < parsed.Count; i++)
                result.Add(parsed[i].BinDir);
            return result;
        }
        catch
        {
            return [];
        }
    }

    internal static string MergePathEntries(
        string? primaryPath,
        string? secondaryPath,
        IReadOnlyList<string> fallbackDirectories,
        string? homeDirectory,
        char pathSeparator,
        bool isWindows)
    {
        List<string> result = [with(capacity: 32)];
        HashSet<string> seen = [with(capacity: 32, comparer: isWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)];

        void AddSegment(ReadOnlySpan<char> raw)
        {
            var trimmed = raw.Trim();
            if (trimmed.IsEmpty)
                return;

            var expanded = ExpandLeadingTilde(trimmed.ToString(), homeDirectory);
            if (string.IsNullOrWhiteSpace(expanded))
                return;

            // Compare according to the target shell, even for a Unix PATH on Windows.
            var comparable = !isWindows && OperatingSystem.IsWindows() ? expanded.Replace('\\', '/') : expanded;
            var key = comparable.Length > 1
                ? comparable.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                : comparable;
            if (seen.Add(key))
                result.Add(expanded);
        }

        void AddPathString(string? pathString)
        {
            if (string.IsNullOrWhiteSpace(pathString))
                return;
            var span = pathString.AsSpan();
            foreach (var range in span.Split(pathSeparator))
                AddSegment(span[range]);
        }

        AddPathString(primaryPath);
        AddPathString(secondaryPath);
        for (int i = 0; i < fallbackDirectories.Count; i++)
            AddSegment(fallbackDirectories[i].AsSpan());

        return string.Join(pathSeparator, result);
    }

    internal static Dictionary<string, string>? ParseCapturedEnvironmentOutput(string rawOutput)
    {
        if (string.IsNullOrEmpty(rawOutput))
            return null;

        int startIdx = rawOutput.IndexOf(SentinelStart, StringComparison.Ordinal);
        if (startIdx < 0)
            return null;
        startIdx += SentinelStart.Length;

        int endIdx = rawOutput.IndexOf(SentinelEnd, startIdx, StringComparison.Ordinal);
        if (endIdx < 0)
            return null;

        var payload = rawOutput.AsSpan(startIdx, endIdx - startIdx);
        if (payload.IsEmpty)
            return null;

        Dictionary<string, string> map = [with(capacity: 48, comparer: StringComparer.Ordinal)];
        char delimiter = payload.Contains('\0') ? '\0' : '\n';
        foreach (var range in payload.Split(delimiter))
        {
            var entry = payload[range];
            if (entry.IsEmpty)
                continue;
            var trimmed = delimiter == '\n' ? entry.TrimEnd('\r') : entry;
            int eq = trimmed.IndexOf('=');
            if (eq <= 0)
                continue;

            var key = trimmed[..eq].ToString();
            var value = trimmed[(eq + 1)..].ToString();
            map[key] = value;
        }

        return map.Count > 0 ? map : null;
    }

    private static Dictionary<string, string>? TryCaptureUnixShellEnvironment(TimeSpan timeout)
    {
        var shell = ResolveUnixLoginShell();
        if (shell is null)
            return null;

        var shellName = Path.GetFileName(shell);
        bool isFish = string.Equals(shellName, "fish", StringComparison.OrdinalIgnoreCase);

        var startInfo = new ProcessStartInfo
        {
            FileName = shell,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        if (isFish)
        {
            startInfo.ArgumentList.Add("-l");
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add($"printf '%s' '{SentinelStart}'; /usr/bin/env -0 2>/dev/null; or /usr/bin/env; printf '%s' '{SentinelEnd}'");
        }
        else
        {
            // Interactive login shell reads both .zprofile/.bash_profile and .zshrc/.bashrc
            // where Homebrew, nvm, Volta, fnm, ~/.local/bin, and dotnet are commonly configured.
            startInfo.ArgumentList.Add("-i");
            startInfo.ArgumentList.Add("-l");
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add($"printf '%s' '{SentinelStart}'; /usr/bin/env -0 2>/dev/null || /usr/bin/env; printf '%s' '{SentinelEnd}'");
        }

        startInfo.Environment["TERM"] = "xterm-256color";
        startInfo.Environment["ZSH_DISABLE_COMPFIX"] = "true";
        startInfo.Environment["NONINTERACTIVE"] = "1";

        Process? proc = null;
        try
        {
            proc = Process.Start(startInfo);
            if (proc is null)
                return null;

            // Close stdin immediately so any interactive prompt gets EOF instead of blocking.
            try { proc.StandardInput.Close(); } catch { }

            using var cts = new CancellationTokenSource(timeout);
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(cts.Token);

            if (!proc.WaitForExit((int)timeout.TotalMilliseconds))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return null;
            }

            var output = stdoutTask.GetAwaiter().GetResult();
            try { _ = stderrTask.GetAwaiter().GetResult(); } catch { }
            return ParseCapturedEnvironmentOutput(output);
        }
        catch
        {
            if (proc is not null)
            {
                try
                {
                    if (!proc.HasExited)
                        proc.Kill(entireProcessTree: true);
                }
                catch
                {
                }
            }

            return null;
        }
        finally
        {
            proc?.Dispose();
        }
    }

    private static string? ResolveUnixLoginShell()
    {
        var envShell = Environment.GetEnvironmentVariable("SHELL");
        if (!string.IsNullOrWhiteSpace(envShell) &&
            Path.IsPathRooted(envShell) &&
            File.Exists(envShell))
        {
            var name = Path.GetFileName(envShell);
            for (int i = 0; i < AllowedShellNames.Length; i++)
            {
                if (string.Equals(name, AllowedShellNames[i], StringComparison.OrdinalIgnoreCase))
                    return envShell;
            }
        }

        string[] fallbacks = OperatingSystem.IsMacOS()
            ? ["/bin/zsh", "/bin/bash", "/bin/sh"]
            : ["/bin/bash", "/bin/zsh", "/bin/sh"];

        for (int i = 0; i < fallbacks.Length; i++)
        {
            if (File.Exists(fallbacks[i]))
                return fallbacks[i];
        }

        return null;
    }

    private static string ExpandLeadingTilde(string path, string? homeDirectory)
    {
        if (string.IsNullOrEmpty(homeDirectory) || !path.StartsWith('~'))
            return path;

        if (path.Length == 1)
            return homeDirectory;

        if (path[1] == '/' || path[1] == '\\')
            return Path.Combine(homeDirectory, path[2..]);

        return path;
    }

    private static bool IsBareNodeName(string value) =>
        string.Equals(value, "node", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "node.exe", StringComparison.OrdinalIgnoreCase);

    private static bool IsTruthy(string? value) =>
        string.Equals(value, "1", StringComparison.Ordinal) ||
        string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
}

using System.Diagnostics;
using System.Runtime.InteropServices;
using AwA.Code.Core.Localization;

namespace AwA.Code.Core.Foundation;

public sealed record ShellCommandOperationResult(
    bool Success,
    string Message,
    string? InstalledPath = null,
    bool RequiresShellRestart = false);

/// <summary>
/// Cross-platform installer/uninstaller for the <c>awacode</c> shell command in <c>PATH</c>
/// (VS Code <c>Shell Command: Install 'code' command in PATH</c> parity).
/// 100% Native AOT compatible and safe against overwriting unrelated binaries.
/// </summary>
public static class ShellCommandInstaller
{
    public const string CommandName = "awacode";
    internal const string LauncherMarker = "# AwA.Code CLI launcher";

    public static ShellCommandOperationResult Install(
        string? processPathOverride = null,
        string? profileDirectory = null,
        string? targetDirectoryOverride = null,
        UiLocalizer? localizer = null)
    {
        var processPath = string.IsNullOrWhiteSpace(processPathOverride)
            ? Environment.ProcessPath
            : processPathOverride;

        if (string.IsNullOrWhiteSpace(processPath))
            return new ShellCommandOperationResult(false, localizer.Text("core.shell.executableNotFound", "Unable to locate the AwA Code executable."));

        if (OperatingSystem.IsWindows())
            return InstallOnWindows(processPath, targetDirectoryOverride, localizer);

        if (OperatingSystem.IsMacOS())
            return InstallOnMacOS(processPath, profileDirectory, targetDirectoryOverride, localizer);

        return InstallOnLinux(processPath, targetDirectoryOverride, localizer);
    }

    public static ShellCommandOperationResult Uninstall(
        string? processPathOverride = null,
        string? targetDirectoryOverride = null,
        UiLocalizer? localizer = null)
    {
        var processPath = string.IsNullOrWhiteSpace(processPathOverride)
            ? Environment.ProcessPath
            : processPathOverride;

        if (OperatingSystem.IsWindows())
            return UninstallOnWindows(processPath, targetDirectoryOverride, localizer);

        return UninstallOnUnix(targetDirectoryOverride, localizer);
    }

    public static string BuildPosixLauncherScript(string executablePath)
    {
        var escaped = EscapePosixSingleQuoted(executablePath);
        return $$"""
            #!/bin/sh
            {{LauncherMarker}}
            EXE='{{escaped}}'
            if [ ! -x "$EXE" ]; then
              echo "awacode: executable not found at $EXE" >&2
              exit 1
            fi
            WAIT=0
            for arg in "$@"; do
              case "$arg" in
                -h|--help|-v|--version|-w|--wait)
                  WAIT=1
                  ;;
              esac
            done
            if [ "$WAIT" = "1" ]; then
              exec "$EXE" "$@"
            else
              nohup "$EXE" "$@" >/dev/null 2>&1 </dev/null &
            fi
            """;
    }

    public static string BuildWindowsCmdShim() =>
        "@echo off\r\nsetlocal\r\n" +
        "for %%A in (%*) do (\r\n" +
        "  if /I \"%%~A\"==\"-h\" goto :fg\r\n" +
        "  if /I \"%%~A\"==\"--help\" goto :fg\r\n" +
        "  if /I \"%%~A\"==\"-v\" goto :fg\r\n" +
        "  if /I \"%%~A\"==\"--version\" goto :fg\r\n" +
        "  if /I \"%%~A\"==\"-w\" goto :fg\r\n" +
        "  if /I \"%%~A\"==\"--wait\" goto :fg\r\n" +
        ")\r\n" +
        "start \"\" \"%~dp0..\\AwA Code.exe\" %*\r\n" +
        "exit /b 0\r\n" +
        ":fg\r\n" +
        "\"%~dp0..\\AwA Code.exe\" %*\r\n" +
        "exit /b %ERRORLEVEL%\r\n";

    public static string BuildWindowsGitBashShim() =>
        "#!/bin/sh\n" +
        $"{LauncherMarker}\n" +
        "DIR=\"$(CDPATH= cd -- \"$(dirname -- \"$0\")\" && pwd -P)\"\n" +
        "EXE=\"$DIR/../AwA Code.exe\"\n" +
        "WAIT=0\n" +
        "for arg in \"$@\"; do\n" +
        "  case \"$arg\" in\n" +
        "    -h|--help|-v|--version|-w|--wait) WAIT=1 ;;\n" +
        "  esac\n" +
        "done\n" +
        "if [ \"$WAIT\" = \"1\" ]; then\n" +
        "  exec \"$EXE\" \"$@\"\n" +
        "else\n" +
        "  \"$EXE\" \"$@\" >/dev/null 2>&1 &\n" +
        "fi\n";

    /// <summary>
    /// Adds <paramref name="directory"/> to a semicolon-separated Windows PATH string if not already present.
    /// </summary>
    internal static (string UpdatedPath, bool Changed) AddDirectoryToWindowsPathValue(string? currentPath, string directory)
    {
        var cleanDir = TrimTrailingSlashes(directory);
        if (string.IsNullOrWhiteSpace(cleanDir))
            return (currentPath ?? string.Empty, false);

        var existing = currentPath ?? string.Empty;
        var entries = existing.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var entry in entries)
        {
            if (string.Equals(TrimTrailingSlashes(entry), cleanDir, StringComparison.OrdinalIgnoreCase))
                return (existing, false);
        }

        var updated = string.IsNullOrEmpty(existing)
            ? cleanDir
            : existing.EndsWith(';')
                ? existing + cleanDir
                : existing + ";" + cleanDir;
        return (updated, true);
    }

    /// <summary>
    /// Removes <paramref name="directory"/> from a semicolon-separated Windows PATH string.
    /// </summary>
    internal static (string UpdatedPath, bool Changed) RemoveDirectoryFromWindowsPathValue(string? currentPath, string directory)
    {
        var cleanDir = TrimTrailingSlashes(directory);
        if (string.IsNullOrWhiteSpace(currentPath) || string.IsNullOrWhiteSpace(cleanDir))
            return (currentPath ?? string.Empty, false);

        var entries = currentPath.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var kept = new List<string>(entries.Length);
        bool removed = false;
        foreach (var entry in entries)
        {
            if (string.Equals(TrimTrailingSlashes(entry), cleanDir, StringComparison.OrdinalIgnoreCase))
            {
                removed = true;
                continue;
            }
            kept.Add(entry);
        }

        return removed ? (string.Join(';', kept), true) : (currentPath, false);
    }

    private static ShellCommandOperationResult InstallOnMacOS(
        string processPath,
        string? profileDirectory,
        string? targetDirectoryOverride,
        UiLocalizer? localizer)
    {
        var launcherSource = ResolveOrCreateMacLauncherSource(processPath, profileDirectory);
        if (string.IsNullOrWhiteSpace(launcherSource))
            return new ShellCommandOperationResult(false, localizer.Text("core.shell.macLauncherPrepareFailed", "Unable to prepare the macOS 'awacode' launcher script."));

        if (!string.IsNullOrWhiteSpace(targetDirectoryOverride))
        {
            return InstallSymlinkIntoDirectory(launcherSource, targetDirectoryOverride, localizer);
        }

        // Prefer user-writable standard macOS PATH directories first so no admin prompt is needed
        // on Apple Silicon Homebrew setups or writable /usr/local/bin.
        string[] writableCandidates = ["/usr/local/bin", "/opt/homebrew/bin"];
        foreach (var dir in writableCandidates)
        {
            if (Directory.Exists(dir) && IsDirectoryWritable(dir))
            {
                var result = InstallSymlinkIntoDirectory(launcherSource, dir, localizer);
                if (result.Success)
                    return result;
            }
        }

        // Fall back to /usr/local/bin with macOS administrator privileges dialog (VS Code parity).
        const string systemTargetDir = "/usr/local/bin";
        var systemLinkPath = Path.Combine(systemTargetDir, CommandName);
        if (TryRunMacOsAdminShell($"mkdir -p '{systemTargetDir}' && ln -sf '{EscapePosixSingleQuoted(launcherSource)}' '{systemLinkPath}'"))
        {
            return new ShellCommandOperationResult(
                true,
                localizer.Text("core.shell.installedInPath", "Installed the '{0}' command in PATH: {1}", CommandName, systemLinkPath),
                InstalledPath: systemLinkPath);
        }

        // If user declined admin prompt, offer clean user-local fallback in ~/.local/bin.
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            var localBin = Path.Combine(home, ".local", "bin");
            var fallback = InstallSymlinkIntoDirectory(launcherSource, localBin, localizer);
            if (fallback.Success)
            {
                bool onPath = IsDirectoryInCurrentPath(localBin);
                var msg = onPath
                    ? localizer.Text("core.shell.installedInPath", "Installed the '{0}' command in PATH: {1}", CommandName, fallback.InstalledPath)
                    : localizer.Text("core.shell.installedAddLocalBinToPath", "Installed the '{0}' command to {1}. Add ~/.local/bin to your shell PATH, then restart the terminal.", CommandName, fallback.InstalledPath);
                return fallback with { Message = msg, RequiresShellRestart = !onPath };
            }
        }

        return new ShellCommandOperationResult(false, localizer.Text("core.shell.installFailedPermission", "Failed to install the '{0}' command (permission was denied or the target directory is not writable).", CommandName));
    }

    private static ShellCommandOperationResult InstallOnLinux(string processPath, string? targetDirectoryOverride, UiLocalizer? localizer)
    {
        var targetDir = !string.IsNullOrWhiteSpace(targetDirectoryOverride)
            ? targetDirectoryOverride
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin");

        if (string.IsNullOrWhiteSpace(targetDir))
            return new ShellCommandOperationResult(false, localizer.Text("core.shell.localBinNotFound", "Unable to determine the user's local bin directory."));

        try
        {
            Directory.CreateDirectory(targetDir);
            var targetPath = Path.Combine(targetDir, CommandName);
            if (File.Exists(targetPath) && !IsOwnedByAwACode(targetPath))
            {
                return new ShellCommandOperationResult(
                    false,
                    localizer.Text("core.shell.foreignFileExists", "A file not created by AwA Code already exists at the target path; skipped overwriting it: {0}", targetPath));
            }

            if (PathExistsOrSymlink(targetPath))
                File.Delete(targetPath);

            var script = BuildPosixLauncherScript(Path.GetFullPath(processPath));
            File.WriteAllText(targetPath, script, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            SetUnixExecutableMode(targetPath);

            bool onPath = IsDirectoryInCurrentPath(targetDir);
            var message = onPath
                ? localizer.Text("core.shell.installedInPath", "Installed the '{0}' command in PATH: {1}", CommandName, targetPath)
                : localizer.Text("core.shell.installedAddDirToPath", "Installed the '{0}' command to {1}. If your terminal does not recognize it yet, add {2} to PATH.", CommandName, targetPath, targetDir);
            return new ShellCommandOperationResult(true, message, InstalledPath: targetPath, RequiresShellRestart: !onPath);
        }
        catch (Exception ex)
        {
            return new ShellCommandOperationResult(false, localizer.Text("core.shell.installFailed", "Failed to install the '{0}' command: {1}", CommandName, ex.Message));
        }
    }

    private static ShellCommandOperationResult InstallOnWindows(string processPath, string? targetDirectoryOverride, UiLocalizer? localizer)
    {
        try
        {
            var exeDir = Path.GetDirectoryName(Path.GetFullPath(processPath));
            var binDir = !string.IsNullOrWhiteSpace(targetDirectoryOverride)
                ? Path.GetFullPath(targetDirectoryOverride)
                : !string.IsNullOrWhiteSpace(exeDir)
                    ? Path.Combine(exeDir, "bin")
                    : null;

            if (string.IsNullOrWhiteSpace(binDir))
                return new ShellCommandOperationResult(false, localizer.Text("core.shell.installDirNotFound", "Unable to determine the AwA Code installation directory."));

            Directory.CreateDirectory(binDir);
            var cmdPath = Path.Combine(binDir, $"{CommandName}.cmd");
            File.WriteAllText(cmdPath, BuildWindowsCmdShim(), new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            var bashPath = Path.Combine(binDir, CommandName);
            File.WriteAllText(bashPath, BuildWindowsGitBashShim(), new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            bool pathChanged = false;
            if (string.IsNullOrWhiteSpace(targetDirectoryOverride))
            {
                var currentUserPath = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User);
                var (updatedPath, changed) = AddDirectoryToWindowsPathValue(currentUserPath, binDir);
                if (changed)
                {
                    Environment.SetEnvironmentVariable("Path", updatedPath, EnvironmentVariableTarget.User);
                    pathChanged = true;
                }
            }

            var message = pathChanged
                ? localizer.Text("core.shell.installedInUserPath", "Installed the '{0}' command in the user PATH ({1}). Reopen your terminal for the change to take effect.", CommandName, cmdPath)
                : localizer.Text("core.shell.commandReady", "The '{0}' command is ready: {1}", CommandName, cmdPath);
            return new ShellCommandOperationResult(true, message, InstalledPath: cmdPath, RequiresShellRestart: pathChanged);
        }
        catch (Exception ex)
        {
            return new ShellCommandOperationResult(false, localizer.Text("core.shell.installFailed", "Failed to install the '{0}' command: {1}", CommandName, ex.Message));
        }
    }

    private static ShellCommandOperationResult UninstallOnWindows(string? processPath, string? targetDirectoryOverride, UiLocalizer? localizer)
    {
        try
        {
            var exeDir = string.IsNullOrWhiteSpace(processPath) ? null : Path.GetDirectoryName(Path.GetFullPath(processPath));
            var binDir = !string.IsNullOrWhiteSpace(targetDirectoryOverride)
                ? Path.GetFullPath(targetDirectoryOverride)
                : !string.IsNullOrWhiteSpace(exeDir)
                    ? Path.Combine(exeDir, "bin")
                    : null;

            if (string.IsNullOrWhiteSpace(binDir))
                return new ShellCommandOperationResult(false, localizer.Text("core.shell.binDirNotFound", "Unable to determine the AwA Code bin directory."));

            bool removedAny = false;
            if (string.IsNullOrWhiteSpace(targetDirectoryOverride))
            {
                var currentUserPath = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User);
                var (updatedPath, changed) = RemoveDirectoryFromWindowsPathValue(currentUserPath, binDir);
                if (changed)
                {
                    Environment.SetEnvironmentVariable("Path", updatedPath, EnvironmentVariableTarget.User);
                    removedAny = true;
                }
            }
            else
            {
                var cmdPath = Path.Combine(binDir, $"{CommandName}.cmd");
                if (File.Exists(cmdPath))
                {
                    File.Delete(cmdPath);
                    removedAny = true;
                }
                var bashPath = Path.Combine(binDir, CommandName);
                if (File.Exists(bashPath) && IsOwnedByAwACode(bashPath))
                {
                    File.Delete(bashPath);
                    removedAny = true;
                }
            }

            return removedAny
                ? new ShellCommandOperationResult(true, localizer.Text("core.shell.uninstalledFromPath", "Uninstalled the '{0}' command from PATH.", CommandName), RequiresShellRestart: true)
                : new ShellCommandOperationResult(true, localizer.Text("core.shell.notInstalledInPath", "No installed '{0}' command was found in PATH.", CommandName));
        }
        catch (Exception ex)
        {
            return new ShellCommandOperationResult(false, localizer.Text("core.shell.uninstallFailed", "Failed to uninstall the '{0}' command: {1}", CommandName, ex.Message));
        }
    }

    private static ShellCommandOperationResult UninstallOnUnix(string? targetDirectoryOverride, UiLocalizer? localizer)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(targetDirectoryOverride))
        {
            candidates.Add(Path.Combine(targetDirectoryOverride, CommandName));
        }
        else
        {
            if (OperatingSystem.IsMacOS())
            {
                candidates.Add(Path.Combine("/usr/local/bin", CommandName));
                candidates.Add(Path.Combine("/opt/homebrew/bin", CommandName));
            }
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(home))
                candidates.Add(Path.Combine(home, ".local", "bin", CommandName));
        }

        var removed = new List<string>();
        foreach (var path in candidates)
        {
            if (!PathExistsOrSymlink(path))
                continue;

            if (!IsOwnedByAwACode(path))
                continue;

            try
            {
                File.Delete(path);
                removed.Add(path);
            }
            catch (UnauthorizedAccessException) when (OperatingSystem.IsMacOS())
            {
                if (TryRunMacOsAdminShell($"rm -f '{EscapePosixSingleQuoted(path)}'"))
                    removed.Add(path);
            }
            catch (IOException) when (OperatingSystem.IsMacOS())
            {
                if (TryRunMacOsAdminShell($"rm -f '{EscapePosixSingleQuoted(path)}'"))
                    removed.Add(path);
            }
        }

        return removed.Count > 0
            ? new ShellCommandOperationResult(true, localizer.Text("core.shell.uninstalled", "Uninstalled the '{0}' command: {1}", CommandName, string.Join(", ", removed)), InstalledPath: removed[0])
            : new ShellCommandOperationResult(true, localizer.Text("core.shell.notInstalledByAwACode", "No '{0}' command installed by AwA Code was found.", CommandName));
    }

    private static string? ResolveOrCreateMacLauncherSource(string processPath, string? profileDirectory)
    {
        var fullExe = Path.GetFullPath(processPath);
        // Packaged macOS bundle: AwA Code.app/Contents/MacOS/AwA Code -> Contents/Resources/bin/awacode
        var macOsDir = Path.GetDirectoryName(fullExe);
        if (!string.IsNullOrWhiteSpace(macOsDir) &&
            string.Equals(Path.GetFileName(macOsDir), "MacOS", StringComparison.OrdinalIgnoreCase))
        {
            var contentsDir = Path.GetDirectoryName(macOsDir);
            if (!string.IsNullOrWhiteSpace(contentsDir))
            {
                var bundledLauncher = Path.Combine(contentsDir, "Resources", "bin", CommandName);
                if (File.Exists(bundledLauncher))
                {
                    TryEnsureUnixExecutable(bundledLauncher);
                    return bundledLauncher;
                }
            }
        }

        // Fallback for dev builds or older .app bundles without Resources/bin/awacode
        var baseDir = !string.IsNullOrWhiteSpace(profileDirectory)
            ? profileDirectory
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AwA.Code", "profile");

        try
        {
            var binDir = Path.Combine(baseDir, "bin");
            Directory.CreateDirectory(binDir);
            var scriptPath = Path.Combine(binDir, CommandName);
            File.WriteAllText(scriptPath, BuildPosixLauncherScript(fullExe), new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            SetUnixExecutableMode(scriptPath);
            return scriptPath;
        }
        catch
        {
            return null;
        }
    }

    private static ShellCommandOperationResult InstallSymlinkIntoDirectory(string launcherSource, string targetDirectory, UiLocalizer? localizer)
    {
        try
        {
            Directory.CreateDirectory(targetDirectory);
            var linkPath = Path.Combine(targetDirectory, CommandName);
            if (PathExistsOrSymlink(linkPath))
            {
                if (!IsOwnedByAwACode(linkPath))
                {
                    return new ShellCommandOperationResult(
                        false,
                        localizer.Text("core.shell.foreignCommandExists", "A command not created by AwA Code already exists at the target path; skipped overwriting it: {0}", linkPath));
                }
                File.Delete(linkPath);
            }

            File.CreateSymbolicLink(linkPath, launcherSource);
            return new ShellCommandOperationResult(
                true,
                localizer.Text("core.shell.installedInPath", "Installed the '{0}' command in PATH: {1}", CommandName, linkPath),
                InstalledPath: linkPath);
        }
        catch (Exception ex)
        {
            return new ShellCommandOperationResult(false, localizer.Text("core.shell.symlinkFailed", "Failed to create the symbolic link: {0}", ex.Message));
        }
    }

    internal static bool IsOwnedByAwACode(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.LinkTarget is { Length: > 0 } linkTarget)
            {
                if (linkTarget.Contains("AwA Code", StringComparison.OrdinalIgnoreCase) ||
                    linkTarget.Contains("AwA.Code", StringComparison.OrdinalIgnoreCase) ||
                    linkTarget.Contains("awa-code", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                var resolved = File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName;
                if (!string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved))
                    return FileContainsLauncherMarker(resolved);

                // Dangling symlink whose target contains awacode
                return linkTarget.Contains(CommandName, StringComparison.OrdinalIgnoreCase);
            }

            return File.Exists(path) && FileContainsLauncherMarker(path);
        }
        catch
        {
            return false;
        }
    }

    private static bool FileContainsLauncherMarker(string filePath)
    {
        try
        {
            using var reader = new StreamReader(filePath);
            for (int i = 0; i < 6 && !reader.EndOfStream; i++)
            {
                var line = reader.ReadLine();
                if (line is not null && line.Contains(LauncherMarker, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static bool PathExistsOrSymlink(string path)
    {
        try
        {
            return File.Exists(path) || new FileInfo(path).LinkTarget is not null;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsDirectoryWritable(string directory)
    {
        try
        {
            var probe = Path.Combine(directory, $".awacode-write-test-{Environment.ProcessId}-{Guid.NewGuid():N}");
            using (File.Create(probe)) { }
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsDirectoryInCurrentPath(string directory)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
            return false;

        var target = TrimTrailingSlashes(Path.GetFullPath(directory));
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        foreach (var part in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                if (string.Equals(TrimTrailingSlashes(Path.GetFullPath(part)), target, comparison))
                    return true;
            }
            catch
            {
                // Ignore malformed PATH entries.
            }
        }
        return false;
    }

    private static void SetUnixExecutableMode(string filePath)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                filePath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
    }

    private static void TryEnsureUnixExecutable(string filePath)
    {
        try
        {
            SetUnixExecutableMode(filePath);
        }
        catch
        {
            // Bundle may be read-only; bundled file already carries +x mode.
        }
    }

    private static bool TryRunMacOsAdminShell(string shellCommand)
    {
        if (!OperatingSystem.IsMacOS())
            return false;

        try
        {
            var appleScriptEscaped = shellCommand.Replace("\\", "\\\\").Replace("\"", "\\\"");
            var psi = new ProcessStartInfo("/usr/bin/osascript")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add($"do shell script \"{appleScriptEscaped}\" with administrator privileges");
            using var proc = Process.Start(psi);
            if (proc is null)
                return false;
            proc.WaitForExit();
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static string EscapePosixSingleQuoted(string value) =>
        value.Replace("'", "'\\''");

    private static string TrimTrailingSlashes(string value) =>
        value.Trim().TrimEnd('\\', '/');
}

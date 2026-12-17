using AwA.Code.Core.Localization;

namespace AwA.Code.Core.Foundation;

/// <summary>Registers the bundled CLI once for an installed macOS app, without elevation.</summary>
public static class MacShellCommandFirstRun
{
    public static ShellCommandOperationResult? TryInstall(string profileDirectory, string? terminalPath, UiLocalizer? localizer = null) =>
        OperatingSystem.IsMacOS()
            ? TryInstall(Environment.ProcessPath,
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "/Applications", profileDirectory, terminalPath, localizer)
            : null;

    internal static ShellCommandOperationResult? TryInstall(
        string? executable, string home, string systemApplications, string profileDirectory, string? terminalPath,
        UiLocalizer? localizer = null)
    {
        if (string.IsNullOrEmpty(executable) || string.IsNullOrEmpty(home))
            return null;

        var macOs = Path.GetDirectoryName(executable);
        var contents = Path.GetDirectoryName(macOs);
        var bundle = Path.GetDirectoryName(contents);
        var applications = Path.GetDirectoryName(bundle);
        // Never install a persistent link to a development build, a mounted DMG, or a translocated app.
        if (Path.GetFileName(macOs) != "MacOS" || Path.GetFileName(contents) != "Contents" ||
            !string.Equals(Path.GetExtension(bundle), ".app", StringComparison.OrdinalIgnoreCase) ||
            !(string.Equals(applications, systemApplications, StringComparison.OrdinalIgnoreCase) ||
              string.Equals(applications, Path.Combine(home, "Applications"), StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var command = ShellCommandInstaller.CommandName;
        var launcher = Path.Combine(contents!, "Resources", "bin", command);
        if (!File.Exists(launcher) || !TryClaimFirstRun(profileDirectory))
            return null;

        var localBin = Path.Combine(home, ".local", "bin");
        var link = Path.Combine(localBin, command);
        bool localBinOnPath = false;
        if (terminalPath is not null)
        {
            foreach (var directory in terminalPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                // Ignore relative entries: their meaning changes with the terminal's working directory.
                if (!Path.IsPathFullyQualified(directory))
                    continue;
                if (File.Exists(Path.Combine(directory, command)))
                    return null; // Already available, including installations made by the user.
                if (string.Equals(Path.TrimEndingDirectorySeparator(directory), localBin, StringComparison.Ordinal))
                    localBinOnPath = true;
            }
        }

        try
        {
            // CreateSymbolicLink never replaces an existing entry, even a dangling link.
            Directory.CreateDirectory(localBin);
            File.CreateSymbolicLink(link, launcher);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(false, localizer.Text("core.shell.firstRunRegisterFailed",
                "Could not register awacode in ~/.local/bin (the target may already exist or is not writable). You can install it manually from the Command Palette."));
        }

        return localBinOnPath
            ? new(true, localizer.Text("core.shell.firstRunInstalled", "Installed awacode for the current user."), link)
            : new(true, localizer.Text("core.shell.firstRunInstalledAddToPath",
                    "Installed awacode to ~/.local/bin. To use it in a terminal, add that directory to PATH and reopen the terminal."),
                link, RequiresShellRestart: true);
    }

    private static bool TryClaimFirstRun(string profileDirectory)
    {
        try
        {
            Directory.CreateDirectory(profileDirectory);
            // Claim once across launches. Keep the marker after uninstall so opting out sticks.
            using var marker = new FileStream(Path.Combine(profileDirectory, "mac-shell-command-first-run"),
                FileMode.CreateNew, FileAccess.Write, FileShare.None);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

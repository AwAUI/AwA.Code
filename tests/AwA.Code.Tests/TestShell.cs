namespace AwA.Code.Tests;

// ConPTY is a different implementation and does not expose Unix signals,
// termios, foreground process groups or the /bin/sh command language.
internal sealed class UnixPtyFactAttribute : FactAttribute
{
    public UnixPtyFactAttribute()
    {
        if (OperatingSystem.IsWindows()) Skip = "Requires a Unix kernel PTY.";
    }
}

internal static class TestShell
{
    public static string Enter => OperatingSystem.IsWindows() ? "\r" : "\n";
    public static string Sh => Tool("sh");
    public static string Echo => Tool("echo");

    // MSYS PIDs differ from the native identifiers used by Process.GetProcessById.
    public static string StartChild(string marker, string continuation)
    {
        var pid = OperatingSystem.IsWindows() ? "$(cat /proc/$child/winpid)" : "$child";
        return $"sleep 60 & child=$!; echo {marker}={pid}; {continuation}";
    }

    private static string Tool(string name)
    {
        if (!OperatingSystem.IsWindows()) return "/bin/" + name;
        // The Git for Windows distribution used by the Actions runners includes
        // sh and coreutils. Prefer a configured install for custom runner images.
        string git = Environment.GetEnvironmentVariable("GIT_INSTALL_ROOT")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git");
        return Path.Combine(git, "usr", "bin", name + ".exe");
    }
}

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
    public static string Interactive => OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : Sh;
    // The Windows test runner redirects its standard streams. Bind the interactive
    // shell to the actual pseudoconsole devices, not testhost's redirected handles.
    // The outer cmd waits for the interactive shell and forwards its exit code.
    public static string[] InteractiveArgs => OperatingSystem.IsWindows()
        ? ["/d", "/s", "/c", @"set PROMPT=$G& %SystemRoot%\System32\cmd.exe /d /q /k chcp 65001 <CONIN$ >CONOUT$ 2>&1"]
        : ["-i"];

    // Split the marker so PTY input echo cannot satisfy the output assertion.
    public static string Print(string prefix, string suffix, bool exit = false) => OperatingSystem.IsWindows()
        ? $"echo {prefix}^{suffix}{(exit ? " & exit 7" : "")}\r"
        : $"printf '{prefix}%s\\n' {suffix}{(exit ? "; exit 7" : "")}\n";

    public static string Sh => Tool("sh");
    public static string Echo => Tool("echo");

    // Keep a native parent/child pair on Windows. MSYS background jobs may be
    // reparented, so their POSIX process group is not the Windows process tree.
    public static string ChildShell => OperatingSystem.IsWindows() ? "node.exe" : Sh;
    public static string ChildFlag => OperatingSystem.IsWindows() ? "-e" : "-c";

    public static string StartChild(string marker, string? ready = null)
    {
        if (OperatingSystem.IsWindows())
        {
            string signal = ready is null ? "" : $"console.log('{ready}');";
            return "const child = require('node:child_process').spawn(process.execPath, ['-e', 'setTimeout(()=>{},60000)']);"
                + $"console.log('{marker}=' + child.pid);{signal}";
        }

        string notify = ready is null ? "" : $"echo {ready}; ";
        return $"sleep 60 & echo {marker}=$!; {notify}wait";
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

using AwA.Code.Core.Foundation;

namespace AwA.Code.Tests;

public sealed class MacShellCommandFirstRunTests : IDisposable
{
    private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("awacode-cli-first-run-");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InstallsUserLinkOnceAndDoesNotReinstallAfterRemoval(bool localBinOnPath)
    {
        if (OperatingSystem.IsWindows())
            return;

        var (home, applications, profile, executable, launcher) = CreateLayout();
        var bin = Path.Combine(home, ".local", "bin");
        var result = Assert.IsType<ShellCommandOperationResult>(MacShellCommandFirstRun.TryInstall(
            executable, home, applications, profile, localBinOnPath ? bin : null));

        Assert.True(result.Success, result.Message);
        Assert.Equal(!localBinOnPath, result.RequiresShellRestart);
        var link = Path.Combine(bin, "awacode");
        Assert.Equal(link, result.InstalledPath);
        Assert.Equal(launcher, new FileInfo(link).LinkTarget);
        Assert.False(File.Exists(Path.Combine(home, ".zshrc")));
        File.Delete(link);

        Assert.Null(MacShellCommandFirstRun.TryInstall(executable, home, applications, profile, bin));
        Assert.Null(new FileInfo(link).LinkTarget);
    }

    [Fact]
    public void LeavesExistingLocalCommandUntouched()
    {
        if (OperatingSystem.IsWindows())
            return;

        var (home, applications, profile, executable, _) = CreateLayout();
        var bin = Directory.CreateDirectory(Path.Combine(home, ".local", "bin")).FullName;
        var link = Path.Combine(bin, "awacode");
        var target = Path.Combine(home, "unrelated-missing-command");
        File.CreateSymbolicLink(link, target);

        var result = Assert.IsType<ShellCommandOperationResult>(MacShellCommandFirstRun.TryInstall(
            executable, home, applications, profile, terminalPath: null));
        Assert.False(result.Success);
        Assert.Equal(target, new FileInfo(link).LinkTarget);
    }

    [Fact]
    public void DoesNotShadowCommandAlreadyOnTerminalPath()
    {
        var (home, applications, profile, executable, _) = CreateLayout();
        var bin = temp.CreateSubdirectory("external-bin").FullName;
        File.WriteAllText(Path.Combine(bin, "awacode"), "existing command");

        Assert.Null(MacShellCommandFirstRun.TryInstall(executable, home, applications, profile, bin));
        Assert.False(Directory.Exists(Path.Combine(home, ".local")));
    }

    [Fact]
    public void IgnoresBundlesOutsideApplications()
    {
        var (home, applications, profile, executable, _) = CreateLayout();
        Assert.Null(MacShellCommandFirstRun.TryInstall(
            executable, home, temp.CreateSubdirectory("different-applications-folder").FullName, profile, null));
        Assert.False(Directory.Exists(profile));
    }

    private (string Home, string Applications, string Profile, string Executable, string Launcher) CreateLayout()
    {
        var home = temp.CreateSubdirectory("home").FullName;
        var applications = temp.CreateSubdirectory("Applications").FullName;
        var contents = Path.Combine(applications, "AwA Code.app", "Contents");
        var bin = Directory.CreateDirectory(Path.Combine(contents, "Resources", "bin")).FullName;
        var launcher = Path.Combine(bin, "awacode");
        File.WriteAllText(launcher, "#!/bin/sh\n");
        return (home, applications, Path.Combine(home, "awacode-profile"),
            Path.Combine(contents, "MacOS", "AwA Code"), launcher);
    }

    public void Dispose() => temp.Delete(recursive: true);
}

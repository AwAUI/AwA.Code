using AwA.Code.Core.Foundation;
using AwA.Code.Desktop;

namespace AwA.Code.Tests;

public sealed class ShellCommandAndCliTests
{
    [Fact]
    public void FromArgs_ParsesVersionAndHelpFlags()
    {
        Assert.True(WorkbenchOptions.FromArgs(["-v"]).ShowVersion);
        Assert.True(WorkbenchOptions.FromArgs(["--version"]).ShowVersion);
        Assert.True(WorkbenchOptions.FromArgs(["-h"]).ShowHelp);
        Assert.True(WorkbenchOptions.FromArgs(["--help"]).ShowHelp);

        Assert.Contains("awacode", WorkbenchOptions.FormatHelpText(), StringComparison.Ordinal);
        Assert.Contains("AwA Code", WorkbenchOptions.FormatVersionText(), StringComparison.Ordinal);
    }

    [Fact]
    public void FromArgs_ParsesGotoLineAndColumnAndPreservesWindowsDriveLetter()
    {
        var (unixPath, unixLine, unixCol) = WorkbenchOptions.ParseGotoLocation("/tmp/foo.cs:42:10");
        Assert.Equal("/tmp/foo.cs", unixPath);
        Assert.Equal(42, unixLine);
        Assert.Equal(10, unixCol);

        var (lineOnlyPath, lineOnly, colOnly) = WorkbenchOptions.ParseGotoLocation("src/Program.cs:15");
        Assert.Equal("src/Program.cs", lineOnlyPath);
        Assert.Equal(15, lineOnly);
        Assert.Null(colOnly);

        var (winPath, winLine, winCol) = WorkbenchOptions.ParseGotoLocation(@"C:\work\App.cs:128:4");
        Assert.Equal(@"C:\work\App.cs", winPath);
        Assert.Equal(128, winLine);
        Assert.Equal(4, winCol);

        var (winNoLine, noLine, noCol) = WorkbenchOptions.ParseGotoLocation(@"C:\work\App.cs");
        Assert.Equal(@"C:\work\App.cs", winNoLine);
        Assert.Null(noLine);
        Assert.Null(noCol);

        var opts = WorkbenchOptions.FromArgs(["-g", "src/Program.cs:42:10"]);
        Assert.Equal(Path.GetFullPath("src/Program.cs"), opts.InitialPath);
        Assert.Equal(42, opts.InitialGotoLine);
        Assert.Equal(10, opts.InitialGotoColumn);
    }

    [Fact]
    public void FromArgs_ParsesDiffNewWindowAndMultipleFiles()
    {
        var diffOpts = WorkbenchOptions.FromArgs(["--diff", "a.txt", "b.txt"]);
        Assert.NotNull(diffOpts.InitialDiffFiles);
        Assert.Equal(Path.GetFullPath("a.txt"), diffOpts.InitialDiffFiles!.Value.LeftPath);
        Assert.Equal(Path.GetFullPath("b.txt"), diffOpts.InitialDiffFiles!.Value.RightPath);

        var newWinOpts = WorkbenchOptions.FromArgs(["-n"]);
        Assert.True(newWinOpts.StartEmptyWindow);
        Assert.False(newWinOpts.RestorePreviousWorkspaceOnStartup);

        var multiOpts = WorkbenchOptions.FromArgs(["first.cs", "second.cs", "third.cs"]);
        Assert.Equal(Path.GetFullPath("first.cs"), multiOpts.InitialPath);
        Assert.Equal(2, multiOpts.AdditionalPaths.Count);
        Assert.Equal(Path.GetFullPath("second.cs"), multiOpts.AdditionalPaths[0]);
        Assert.Equal(Path.GetFullPath("third.cs"), multiOpts.AdditionalPaths[1]);
    }

    [Fact]
    public void ImplicitLaunch_IgnoresApplicationDirectoryButNotASiblingWithTheSamePrefix()
    {
        var app = Path.Combine(Path.GetTempPath(), "AwA Code");
        Assert.True(WorkbenchOptions.IsNonWorkspaceLaunchDirectory(app + Path.DirectorySeparatorChar, app));
        Assert.True(WorkbenchOptions.IsNonWorkspaceLaunchDirectory(Path.Combine(app, "bin"), app));
        Assert.False(WorkbenchOptions.IsNonWorkspaceLaunchDirectory(app + " Projects", app));
    }

    [Theory]
    [InlineData("all", true)]
    [InlineData("none", false)]
    public async Task ImplicitLaunch_RestoresAnExistingWorkspaceUnlessDisabled(string setting, bool restore)
    {
        var temp = Directory.CreateTempSubdirectory("awacode-startup-");
        try
        {
            var profile = temp.CreateSubdirectory("profile").FullName;
            var workspace = temp.CreateSubdirectory("project").FullName;
            var file = Path.Combine(workspace, "readme.txt");
            File.WriteAllText(file, "hello");
            using (var history = new RecentWorkspacesStore(profile))
            {
                await history.RecordOpenedAsync(workspace, RecentEntryKind.Folder);
                await history.RecordOpenedAsync(file, RecentEntryKind.File);
                await history.RecordOpenedAsync(Path.Combine(temp.FullName, "missing"), RecentEntryKind.Folder);
            }
            File.WriteAllText(Path.Combine(profile, "settings.json"),
                $$"""
                { // JSONC
                    "window.restoreWindows": "{{setting}}",
                }
                """);

            var options = new WorkbenchOptions
            {
                ProfileDirectory = profile,
                StartEmptyWindow = true,
                RestorePreviousWorkspaceOnStartup = true,
            };
            var resolved = options.ResolveStartupWorkspaceRestore();
            Assert.Equal(restore ? workspace : null, resolved.InitialPath);
            Assert.Equal(!restore, resolved.StartEmptyWindow);
            Assert.Equal(file, (options with { InitialPath = file }).ResolveStartupWorkspaceRestore().InitialPath);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void ShellCommandInstaller_InstallsAndUninstallsSafelyInIsolatedDirectory()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"awacode-cli-test-{Guid.NewGuid():N}");
        var fakeAppDir = Path.Combine(tempRoot, "app");
        var targetBinDir = Path.Combine(tempRoot, "bin");
        var profileDir = Path.Combine(tempRoot, "profile");
        Directory.CreateDirectory(fakeAppDir);
        Directory.CreateDirectory(targetBinDir);

        try
        {
            var fakeExe = Path.Combine(fakeAppDir, OperatingSystem.IsWindows() ? "AwA Code.exe" : "AwA Code");
            File.WriteAllText(fakeExe, "#!/bin/sh\necho ok\n");

            var install = ShellCommandInstaller.Install(
                processPathOverride: fakeExe,
                profileDirectory: profileDir,
                targetDirectoryOverride: targetBinDir);

            Assert.True(install.Success, install.Message);
            Assert.NotNull(install.InstalledPath);
            Assert.True(File.Exists(install.InstalledPath!));

            if (!OperatingSystem.IsWindows())
            {
                Assert.True(ShellCommandInstaller.IsOwnedByAwACode(install.InstalledPath!));
            }

            var uninstall = ShellCommandInstaller.Uninstall(
                processPathOverride: fakeExe,
                targetDirectoryOverride: targetBinDir);

            Assert.True(uninstall.Success, uninstall.Message);
            Assert.False(File.Exists(install.InstalledPath!));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ShellCommandInstaller_DoesNotOverwriteUnrelatedBinaryOnUnix()
    {
        if (OperatingSystem.IsWindows())
            return;

        var tempRoot = Path.Combine(Path.GetTempPath(), $"awacode-cli-guard-{Guid.NewGuid():N}");
        var targetBinDir = Path.Combine(tempRoot, "bin");
        var profileDir = Path.Combine(tempRoot, "profile");
        Directory.CreateDirectory(targetBinDir);

        try
        {
            var existingOther = Path.Combine(targetBinDir, ShellCommandInstaller.CommandName);
            File.WriteAllText(existingOther, "#!/bin/sh\necho unrelated-tool\n");

            var install = ShellCommandInstaller.Install(
                processPathOverride: Path.Combine(tempRoot, "AwA Code"),
                profileDirectory: profileDir,
                targetDirectoryOverride: targetBinDir);

            Assert.False(install.Success);
            Assert.Contains("unrelated-tool", File.ReadAllText(existingOther), StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ShellCommandInstaller_WindowsPathHelpers_AddAndRemoveIdempotently()
    {
        var (added, changed1) = ShellCommandInstaller.AddDirectoryToWindowsPathValue(
            @"C:\Windows\System32;C:\Tools\",
            @"C:\Users\me\AppData\Local\Programs\AwA Code\bin\");
        Assert.True(changed1);
        Assert.EndsWith(@"AwA Code\bin", added, StringComparison.OrdinalIgnoreCase);

        var (dup, changed2) = ShellCommandInstaller.AddDirectoryToWindowsPathValue(
            added,
            @"c:\users\me\appdata\local\programs\awa code\bin");
        Assert.False(changed2);
        Assert.Equal(added, dup);

        var (removed, changed3) = ShellCommandInstaller.RemoveDirectoryFromWindowsPathValue(
            added,
            @"C:\Users\me\AppData\Local\Programs\AwA Code\bin\");
        Assert.True(changed3);
        Assert.DoesNotContain("AwA Code", removed, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WorkbenchCommandService_RegistersInstallAndUninstallShellCommands()
    {
        var wsDir = Path.Combine(Path.GetTempPath(), $"awacode-cmd-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(wsDir);
        try
        {
            var wb = new Workbench(new WorkbenchOptions
            {
                InitialPath = wsDir,
                DisableExtensionHost = true,
                EnableAutoUpdateChecks = false,
                EnableFirstRunImportPrompt = false,
                EnableWorkspaceTrustStartupPrompt = false,
            });
            Assert.True(wb.CommandService.Commands.TryGetDescriptor("workbench.action.installCommandLine", out var installDesc));
            Assert.Contains("awacode", installDesc!.Title, StringComparison.OrdinalIgnoreCase);
            Assert.True(wb.CommandService.Commands.TryGetDescriptor("workbench.action.uninstallCommandLine", out var uninstallDesc));
            Assert.Contains("awacode", uninstallDesc!.Title, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(wsDir, recursive: true); } catch { }
        }
    }
}

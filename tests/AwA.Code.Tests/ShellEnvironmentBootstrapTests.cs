using AwA.Code.Core;
using AwA.Code.Core.Foundation;
using AwA.Code.Desktop;
using Xunit;

namespace AwA.Code.Tests;

public sealed class ShellEnvironmentBootstrapTests
{
    [Theory]
    [InlineData(null, null, false)]
    [InlineData("", "wayland", false)]
    [InlineData("wayland-0", null, true)]
    [InlineData("wayland-0", "", true)]
    [InlineData("wayland-0", "other", true)]
    [InlineData("wayland-0", "wayland", false)]
    [InlineData("wayland-0", "Wayland", false)]
    [InlineData("wayland-0", "x11", false)]
    [InlineData("wayland-0", "X11", false)]
    public void LinuxHostSelectionHonorsExplicitBackends(string? display, string? backend, bool preferGtk)
    {
        Assert.Equal(preferGtk, CodeApplication.ShouldPreferGtkHost(display, backend));
    }

    [Fact]
    public void ExtensionShellDefaultsKeepCustomExportsAndRespectParentAndProbeBoundaries()
    {
        var defaults = ShellEnvironmentBootstrap.GetExtensionShellDefaults(new()
        {
            ["CUSTOM_PROFILE"] = "custom=value",
            ["EXPLICIT"] = "shell",
            ["PATH"] = "/bin",
            ["NONINTERACTIVE"] = "1",
            ["SHLVL"] = "3",
        }, key => key == "EXPLICIT" ? "parent" : null);
        Assert.Equal("custom=value", Assert.Single(defaults).Value);
    }

    [Fact]
    public void BridgeRemovesNodeStartupOverridesBeforeProcessLaunch()
    {
        Dictionary<string, string?> environment = new()
        {
            ["HOME"] = "/profile",
            ["Node_Options"] = "--inspect",
            ["LD_PRELOAD"] = "example",
            ["NODE_CHANNEL_FD"] = "4",
        };
        ShellEnvironmentBootstrap.PrepareExtensionHostEnvironment(environment, isolated: true);
        Assert.Equal("/profile", Assert.Single(environment).Value);
    }

    [Fact]
    public void TryResolveNodeExecutable_FindsHomebrewAndUsrLocalNode_WhenFinderPathIsMinimal()
    {
        var minimalMacPath = "/usr/bin:/bin:/usr/sbin:/sbin";

        // Homebrew on Apple Silicon preferred over /usr/local/bin when both exist.
        Assert.True(ShellEnvironmentBootstrap.TryResolveNodeExecutable(
            requested: "node",
            pathEnv: minimalMacPath,
            homeDirectory: "/Users/tester",
            nvmBinEnv: null,
            isWindows: false,
            isMacOS: true,
            fileExists: p => p is "/opt/homebrew/bin/node" or "/usr/local/bin/node",
            directoryExists: d => d is "/opt/homebrew/bin" or "/usr/local/bin" or "/usr/bin",
            out var homebrewResolved));
        Assert.Equal("/opt/homebrew/bin/node", homebrewResolved);

        // Falls back to /usr/local/bin/node (official Node.js macOS pkg installer).
        Assert.True(ShellEnvironmentBootstrap.TryResolveNodeExecutable(
            requested: "node",
            pathEnv: minimalMacPath,
            homeDirectory: "/Users/tester",
            nvmBinEnv: null,
            isWindows: false,
            isMacOS: true,
            fileExists: p => p == "/usr/local/bin/node",
            directoryExists: d => d is "/usr/local/bin" or "/usr/bin",
            out var usrLocalResolved));
        Assert.Equal("/usr/local/bin/node", usrLocalResolved);
    }

    [Fact]
    public void TryResolveNodeExecutable_RespectsExplicitPathAndNvmBin()
    {
        Assert.True(ShellEnvironmentBootstrap.TryResolveNodeExecutable(
            requested: "/custom/runtime/node",
            pathEnv: "/usr/bin",
            homeDirectory: "/Users/tester",
            nvmBinEnv: null,
            isWindows: false,
            isMacOS: true,
            fileExists: _ => false,
            directoryExists: _ => false,
            out var explicitResolved));
        Assert.Equal("/custom/runtime/node", explicitResolved);

        Assert.True(ShellEnvironmentBootstrap.TryResolveNodeExecutable(
            requested: "node",
            pathEnv: "/usr/bin",
            homeDirectory: "/Users/tester",
            nvmBinEnv: "~/.nvm/versions/node/v22.14.0/bin",
            isWindows: false,
            isMacOS: true,
            fileExists: p => p == Path.Combine("/Users/tester", ".nvm/versions/node/v22.14.0/bin", "node"),
            directoryExists: _ => false,
            out var nvmResolved));
        Assert.Equal(Path.Combine("/Users/tester", ".nvm/versions/node/v22.14.0/bin", "node"), nvmResolved);
    }

    [Fact]
    public void EnumerateNvmNodeBinDirectoriesDescending_PicksHighestSemVerFirst()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"awa-nvm-test-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(tempRoot, "v18.20.4", "bin"));
            Directory.CreateDirectory(Path.Combine(tempRoot, "v24.16.0", "bin"));
            Directory.CreateDirectory(Path.Combine(tempRoot, "v20.11.1", "bin"));

            var ordered = ShellEnvironmentBootstrap.EnumerateNvmNodeBinDirectoriesDescending(tempRoot, Directory.Exists);
            Assert.Equal(3, ordered.Count);
            Assert.Equal(Path.Combine(tempRoot, "v24.16.0", "bin"), ordered[0]);
            Assert.Equal(Path.Combine(tempRoot, "v20.11.1", "bin"), ordered[1]);
            Assert.Equal(Path.Combine(tempRoot, "v18.20.4", "bin"), ordered[2]);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void MergePathEntries_ExpandsTildeDeduplicatesAndPreservesOrder()
    {
        var merged = ShellEnvironmentBootstrap.MergePathEntries(
            primaryPath: "~/.local/bin:/usr/local/bin:/opt/homebrew/bin/",
            secondaryPath: "/usr/bin:/usr/local/bin:/bin",
            fallbackDirectories: ["/opt/homebrew/bin", "/Users/tester/.local/bin", "/usr/local/share/dotnet"],
            homeDirectory: "/Users/tester",
            pathSeparator: ':',
            isWindows: false);

        Assert.Equal(
            string.Join(':', [
                Path.Combine("/Users/tester", ".local/bin"),
                "/usr/local/bin",
                "/opt/homebrew/bin/",
                "/usr/bin",
                "/bin",
                "/usr/local/share/dotnet",
            ]),
            merged);
    }

    [Fact]
    public void ParseCapturedEnvironmentOutput_HandlesNulAndNewlineDelimitedOutputWithNoise()
    {
        var nulRaw = "Welcome to zsh!\n__AWA_CODE_SHELL_ENV_START__PATH=/opt/homebrew/bin:/usr/local/bin\0DOTNET_ROOT=/Users/tester/.dotnet\0__AWA_CODE_SHELL_ENV_END__\nbye";
        var nulMap = ShellEnvironmentBootstrap.ParseCapturedEnvironmentOutput(nulRaw);
        Assert.NotNull(nulMap);
        Assert.Equal("/opt/homebrew/bin:/usr/local/bin", nulMap!["PATH"]);
        Assert.Equal("/Users/tester/.dotnet", nulMap["DOTNET_ROOT"]);

        var lineRaw = "motd\n__AWA_CODE_SHELL_ENV_START__PATH=/usr/local/bin:/usr/bin\nLANG=en_US.UTF-8\n__AWA_CODE_SHELL_ENV_END__";
        var lineMap = ShellEnvironmentBootstrap.ParseCapturedEnvironmentOutput(lineRaw);
        Assert.NotNull(lineMap);
        Assert.Equal("/usr/local/bin:/usr/bin", lineMap!["PATH"]);
        Assert.Equal("en_US.UTF-8", lineMap["LANG"]);
    }

    [Fact]
    public void IsNonWorkspaceLaunchDirectory_DetectsFilesystemRootAndMacAppBundle()
    {
        Assert.True(WorkbenchOptions.IsNonWorkspaceLaunchDirectory(Path.GetPathRoot(Path.GetTempPath())));
        Assert.False(WorkbenchOptions.IsNonWorkspaceLaunchDirectory(Path.GetTempPath()));

        if (OperatingSystem.IsMacOS())
        {
            Assert.True(WorkbenchOptions.IsNonWorkspaceLaunchDirectory("/"));
            Assert.True(WorkbenchOptions.IsNonWorkspaceLaunchDirectory("/Applications/AwA Code.app/Contents/MacOS"));
            Assert.False(WorkbenchOptions.IsNonWorkspaceLaunchDirectory("/Users/tester/code/my-project"));
        }
    }

    [Fact]
    public void ResolveNodeExecutable_FindsInstalledNodeOnHostMachine()
    {
        var resolved = ShellEnvironmentBootstrap.ResolveNodeExecutable("node");
        Assert.True(Path.IsPathRooted(resolved), $"Expected rooted node path, got '{resolved}'.");
        Assert.True(File.Exists(resolved), $"Expected resolved node binary to exist: '{resolved}'.");
    }
}

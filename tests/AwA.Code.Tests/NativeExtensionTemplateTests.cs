using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using AwA.Arc.Tests;
using AwA.Code.Core.Extensions;
using AwA.Code.Desktop;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

/// <summary>
/// Template → product round trip: pack the SDK and the <c>dotnet new awaext</c> template, generate an extension,
/// publish it with NativeAOT as a platform VSIX, then install, trust and run it in a real workbench.
/// Slow (NativeAOT publish), so it only runs with <c>AWACODE_RUN_TEMPLATE_E2E=1</c>.
/// </summary>
[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class NativeExtensionTemplateTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-template-e2e-");
    private readonly IDispatcher? previousDispatcher = Reactive.CurrentThreadDispatcher;
    private readonly TestDispatcher queue = new();

    public NativeExtensionTemplateTests()
    {
        Reactive.CurrentThreadDispatcher = queue;
    }

    public sealed class TemplateE2EFactAttribute : FactAttribute
    {
        public TemplateE2EFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("AWACODE_RUN_TEMPLATE_E2E") != "1")
                Skip = "Set AWACODE_RUN_TEMPLATE_E2E=1 to pack the awaext template and NativeAOT-publish a generated extension.";
        }
    }

    [TemplateE2EFact]
    public void DotnetNewAwaextProducesPlatformVsixThatRunsOnTheNativeHost()
    {
        var repo = LocateRepoRoot();
        string feed = tempRoot.CreateSubdirectory("feed").FullName;
        string hive = tempRoot.CreateSubdirectory("hive").FullName;
        string generated = tempRoot.CreateSubdirectory("generated").FullName;
        // A run-unique SDK version keeps the global NuGet cache from serving an older pack of the same version.
        string sdkVersion = $"0.0.0-e2e.{Guid.NewGuid():N}";
        var env = new Dictionary<string, string> { ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1" };
        try
        {
            RunTemplateRoundTrip(repo, feed, hive, generated, sdkVersion, env);
        }
        finally
        {
            string cached = Path.Combine(
                Environment.GetEnvironmentVariable("NUGET_PACKAGES") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages"),
                "awa.code.extensibility", sdkVersion);
            try { Directory.Delete(cached, recursive: true); } catch (DirectoryNotFoundException) { }
        }
    }

    private void RunTemplateRoundTrip(string repo, string feed, string hive, string generated, string sdkVersion, Dictionary<string, string> env)
    {
        RunDotnet(repo, env, "pack", "src/AwA.Code.Extensibility/AwA.Code.Extensibility.csproj", "-c", "Release", "-o", feed, $"-p:AwACodeVersion={sdkVersion}");
        RunDotnet(repo, env, "pack", "templates/AwA.Code.Extensibility.Templates/AwA.Code.Extensibility.Templates.csproj", "-c", "Release", "-o", feed, $"-p:AwACodeVersion={sdkVersion}");
        var templatePackage = Assert.Single(Directory.GetFiles(feed, "AwA.Code.Extensibility.Templates.*.nupkg"));

        RunDotnet(generated, env, "new", "install", templatePackage, "--debug:custom-hive", hive);
        RunDotnet(generated, env, "new", "awaext", "-n", "Contoso.Greeter", "--publisher", "contoso",
            "--displayName", "Contoso Greeter", "--debug:custom-hive", hive);
        string project = Path.Combine(generated, "Contoso.Greeter");
        File.WriteAllText(Path.Combine(project, "nuget.config"), $"""
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <add key="awacode-local" value="{feed}" />
              </packageSources>
            </configuration>
            """);

        string platform = ExtensionTargetPlatform.Current();
        RunDotnet(project, env, "publish", "-c", "Release", "-r", RuntimeIdentifierFor(platform), "-p:PackVsix=true");
        var vsix = Assert.Single(Directory.GetFiles(project, $"contoso.contoso-greeter-0.0.1-{platform}.vsix", SearchOption.AllDirectories));
        using (var zip = ZipFile.OpenRead(vsix))
            Assert.Contains(zip.Entries, static e => e.FullName.StartsWith("extension/dist/Contoso.Greeter", StringComparison.Ordinal));

        const string extensionId = "contoso.contoso-greeter";
        var workspace = tempRoot.CreateSubdirectory("workspace");
        using var host = new ArcTestHost(1280, 760);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = workspace.FullName,
            ProfileDirectory = Path.Combine(tempRoot.FullName, "profile"),
            DisplayLocaleOverride = "en",
            DisableExtensionHost = false,
            ExtensionHostDirectory = Path.Combine(tempRoot.FullName, "no-node-host"),
        });
        host.Mount(shell);
        Pump(host, () => true);
        try
        {
            var installed = RunAndPump(host, () => shell.InstallVsixAsync(vsix));
            Assert.True(installed.Succeeded, installed.FailureMessage);
            Assert.True(installed.Extension!.HasNativeMainEntry);
            Assert.False(installed.Extension.HasNodeMainEntry);
            Assert.True(RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(extensionId)).Succeeded);

            // activationEvents is empty: running the contributed command starts the host and activates it.
            Assert.Empty(shell.RunningNativeExtensions);
            _ = shell.ExecuteExtensionCommandAsync("contoso-greeter.helloWorld");
            Pump(host, () => shell.Notifications.Any(static n => n.Message.Contains("Hello World from Contoso Greeter!", StringComparison.Ordinal)));
            Assert.Contains(extensionId, shell.RunningNativeExtensions);
            Assert.Contains(shell.ExtensionOutputChannels.Values, static c => c.Label == "Contoso Greeter");
            Assert.False(shell.IsExtensionHostRunning);
        }
        finally
        {
            RunAndPump(host, async () => { await shell.BeginTeardownAsync(); return true; });
        }
        Assert.Empty(shell.RunningNativeExtensions);
    }

    private static string RuntimeIdentifierFor(string platform) => platform switch
    {
        "darwin-arm64" => "osx-arm64",
        "darwin-x64" => "osx-x64",
        "linux-x64" => "linux-x64",
        "linux-arm64" => "linux-arm64",
        "win32-x64" => "win-x64",
        "win32-arm64" => "win-arm64",
        _ => throw new PlatformNotSupportedException(platform),
    };

    private static string LocateRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AwA.Code.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static void RunDotnet(string workingDirectory, IReadOnlyDictionary<string, string> env, params string[] args)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        foreach (var (key, value) in env)
            psi.Environment[key] = value;

        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromMinutes(8)))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            Assert.Fail($"dotnet {string.Join(' ', args)} timed out.");
        }
        process.WaitForExit();
        Assert.True(process.ExitCode == 0,
            $"dotnet {string.Join(' ', args)} exited with {process.ExitCode}:\n{stdout.GetAwaiter().GetResult()}\n{stderr.GetAwaiter().GetResult()}");
    }

    private void Pump(ArcTestHost host, Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        do
        {
            if (queue.Actions.TryTake(out var action, TimeSpan.FromMilliseconds(20)))
                action();
            host.Frame();
        }
        while (!condition() && DateTime.UtcNow < deadline);
        Assert.True(condition(), "Condition timed out.");
        while (queue.Actions.TryTake(out var action))
        {
            action();
            host.Frame();
        }
    }

    private T RunAndPump<T>(ArcTestHost host, Func<Task<T>> work)
    {
        var task = Task.Run(work);
        Pump(host, () => task.IsCompleted);
        return task.GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        Reactive.CurrentThreadDispatcher = previousDispatcher;
        queue.Actions.Dispose();
        try { tempRoot.Delete(recursive: true); } catch { }
    }

    private sealed class TestDispatcher : IDispatcher
    {
        private readonly int owner = Environment.CurrentManagedThreadId;
        public readonly BlockingCollection<Action> Actions = new();
        public bool CheckAccess() => Environment.CurrentManagedThreadId == owner;
        public void Post(Action action) => Actions.Add(action);
    }
}

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using AwA.Arc.Tests;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Debug;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Terminal;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class NetCoreDbgInstallerAndTerminalProTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-p15g-tests-");

    // -------------------------------------------------------------------------
    // 1. NetCoreDbgInstaller: Asset Mapping, Loopback HTTP .zip/.tar.gz & ZipSlip
    // -------------------------------------------------------------------------

    [Fact]
    public void NetCoreDbgInstaller_PlatformAssetMapping_AndDefaultInstallDirectory()
    {
        Assert.Equal("netcoredbg-osx-arm64.zip", NetCoreDbgInstaller.ResolvePlatformAssetName(OSPlatform.OSX, Architecture.Arm64));
        Assert.Equal("netcoredbg-linux-arm64.tar.gz", NetCoreDbgInstaller.ResolvePlatformAssetName(OSPlatform.Linux, Architecture.Arm64));
        Assert.Equal("netcoredbg-linux-amd64.tar.gz", NetCoreDbgInstaller.ResolvePlatformAssetName(OSPlatform.Linux, Architecture.X64));
        Assert.Equal("netcoredbg-win64.zip", NetCoreDbgInstaller.ResolvePlatformAssetName(OSPlatform.Windows, Architecture.X64));

        var defaultDir = NetCoreDbgInstaller.GetDefaultInstallDirectory();
        var expectedSuffix = Path.Combine(".awacode", "tools", "netcoredbg");
        Assert.EndsWith(expectedSuffix, defaultDir, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NetCoreDbgInstaller_LoopbackHttpZipAndTarGz_FlattensSetsExecutableBit_AndRejectsZipSlip()
    {
        string exeName = OperatingSystem.IsWindows() ? "netcoredbg.exe" : "netcoredbg";
        var validZipBytes = CreateInMemoryZip(
            ($"netcoredbg/{exeName}", "#!/bin/sh\necho netcoredbg-test-stub\n"),
            ("netcoredbg/ManagedPart.dll", "managed-part-bytes"));
        var zipSlipBytes = CreateInMemoryZip(
            ($"netcoredbg/{exeName}", "#!/bin/sh\necho stub\n"),
            ("../evil.txt", "pwned"));
        var validTarGzBytes = CreateInMemoryTarGz(
            ($"netcoredbg/{exeName}", "#!/bin/sh\necho tar-stub\n"),
            ("netcoredbg/libdbgshim.so", "shim-bytes"));

        using var server = new LoopbackArchiveHttpServer(new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["/valid/netcoredbg-osx-arm64.zip"] = validZipBytes,
            ["/zipslip/netcoredbg-evil.zip"] = zipSlipBytes,
            ["/valid/netcoredbg-linux-arm64.tar.gz"] = validTarGzBytes,
        });

        // 1) Valid .zip: extracts, flattens single top-level netcoredbg/ folder, sets Unix +x bit.
        var zipInstallDir = Path.Combine(tempRoot.FullName, "install-zip", "netcoredbg");
        var progressMessages = new ConcurrentQueue<string>();
        var progress = new SyncProgress(msg => progressMessages.Enqueue(msg));

        var zipResult = await NetCoreDbgInstaller.InstallAsync(
            installDirectory: zipInstallDir,
            archiveDownloadUriOverride: new Uri(server.BaseUri, "/valid/netcoredbg-osx-arm64.zip"),
            progress: progress);

        Assert.True(zipResult.Succeeded, zipResult.ErrorMessage);
        Assert.NotNull(zipResult.ExecutablePath);
        Assert.Equal(Path.Combine(zipInstallDir, exeName), zipResult.ExecutablePath);
        Assert.True(File.Exists(zipResult.ExecutablePath));
        Assert.True(File.Exists(Path.Combine(zipInstallDir, "ManagedPart.dll")));
        Assert.False(Directory.Exists(Path.Combine(zipInstallDir, "netcoredbg")));
        Assert.NotEmpty(progressMessages);

        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(zipResult.ExecutablePath!);
            Assert.True((mode & UnixFileMode.UserExecute) != 0, $"Expected UserExecute bit on {zipResult.ExecutablePath}, got {mode}");
        }

        // 2) Valid .tar.gz: extracts, flattens, and sets Unix +x bit.
        var tarInstallDir = Path.Combine(tempRoot.FullName, "install-tar", "netcoredbg");
        var tarResult = await NetCoreDbgInstaller.InstallAsync(
            installDirectory: tarInstallDir,
            archiveDownloadUriOverride: new Uri(server.BaseUri, "/valid/netcoredbg-linux-arm64.tar.gz"));

        Assert.True(tarResult.Succeeded, tarResult.ErrorMessage);
        Assert.Equal(Path.Combine(tarInstallDir, exeName), tarResult.ExecutablePath);
        Assert.True(File.Exists(tarResult.ExecutablePath));
        Assert.True(File.Exists(Path.Combine(tarInstallDir, "libdbgshim.so")));
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(tarResult.ExecutablePath!);
            Assert.True((mode & UnixFileMode.UserExecute) != 0);
        }

        // 3) Malicious ZipSlip .zip: MUST reject and MUST NOT write ../evil.txt or clobber existing install.
        var zipSlipParentDir = Path.Combine(tempRoot.FullName, "install-zip");
        var evilEscapedFile = Path.Combine(zipSlipParentDir, "evil.txt");
        Assert.False(File.Exists(evilEscapedFile));

        var evilResult = await NetCoreDbgInstaller.InstallAsync(
            installDirectory: zipInstallDir,
            archiveDownloadUriOverride: new Uri(server.BaseUri, "/zipslip/netcoredbg-evil.zip"));

        Assert.False(evilResult.Succeeded);
        Assert.NotNull(evilResult.ErrorMessage);
        Assert.Contains("ZipSlip", evilResult.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(evilEscapedFile));
        Assert.Empty(Directory.GetFiles(tempRoot.FullName, "evil.txt", SearchOption.AllDirectories));
        // Existing valid installation must remain intact after failed ZipSlip attempt.
        Assert.True(File.Exists(Path.Combine(zipInstallDir, exeName)));
    }

    // -------------------------------------------------------------------------
    // 2. Real .NET 11 netcoredbg End-to-End Test + Exception Filter Guard
    // -------------------------------------------------------------------------

    [Fact]
    public async Task RealNetCoreDbg_DotNet11_EndToEnd_BreakpointStackVariables_AndExceptionFilterGuard()
    {
        string exeName = OperatingSystem.IsWindows() ? "netcoredbg.exe" : "netcoredbg";
        var managedNetCoreDbg = Path.Combine(NetCoreDbgInstaller.GetDefaultInstallDirectory(), exeName);
        if (!File.Exists(managedNetCoreDbg))
        {
            // Gracefully skip on machines without ~/.awacode/tools/netcoredbg installed.
            return;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = cts.Token;

        var wsDir = Path.Combine(tempRoot.FullName, "dotnet11-e2e");
        Directory.CreateDirectory(wsDir);

        var csprojPath = Path.Combine(wsDir, "NetCoreDbgDemo.csproj");
        await File.WriteAllTextAsync(csprojPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net11.0</TargetFramework>
                <ImplicitUsings>disable</ImplicitUsings>
                <Nullable>enable</Nullable>
                <DebugType>portable</DebugType>
                <Optimize>false</Optimize>
              </PropertyGroup>
            </Project>
            """, new UTF8Encoding(false), ct);

        var programCsPath = Path.Combine(wsDir, "Program.cs");
        // Line 1: using System;
        // Line 2: (blank)
        // Line 3: int a = 40;
        // Line 4: int b = 2;
        // Line 5: int sum = a + b;
        // Line 6: Console.WriteLine($"RESULT={sum}");
        var programCs = string.Join('\n',
        [
            "using System;",
            "",
            "int a = 40;",
            "int b = 2;",
            "int sum = a + b;",
            "Console.WriteLine($\"RESULT={sum}\");",
            "",
        ]);
        await File.WriteAllTextAsync(programCsPath, programCs, new UTF8Encoding(false), ct);

        // Build the tiny .NET 11 console app.
        var buildPsi = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = wsDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        buildPsi.ArgumentList.Add("build");
        buildPsi.ArgumentList.Add(csprojPath);
        buildPsi.ArgumentList.Add("-c");
        buildPsi.ArgumentList.Add("Debug");
        buildPsi.ArgumentList.Add("-m:1");
        buildPsi.ArgumentList.Add("--nologo");

        using (var buildProc = Process.Start(buildPsi)!)
        {
            var stdoutTask = buildProc.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = buildProc.StandardError.ReadToEndAsync(ct);
            await buildProc.WaitForExitAsync(ct);
            var buildOut = await stdoutTask;
            var buildErr = await stderrTask;
            Assert.True(buildProc.ExitCode == 0, $"dotnet build failed ({buildProc.ExitCode}):\n{buildOut}\n{buildErr}");
        }

        var dllPath = Path.Combine(wsDir, "bin", "Debug", "net11.0", "NetCoreDbgDemo.dll");
        Assert.True(File.Exists(dllPath), $"Expected built assembly at '{dllPath}'.");

        var launchConfig = new LaunchConfiguration(
            Name: ".NET 启动: NetCoreDbgDemo",
            Type: "coreclr",
            Request: "launch",
            Program: dllPath,
            Cwd: wsDir);

        var resolution = DebugSessionManager.TryResolveAdapter(launchConfig, wsDir);
        Assert.True(resolution.Succeeded, resolution.ErrorMessage);
        Assert.NotNull(resolution.Adapter);

        var breakpoints = new BreakpointStore();
        breakpoints.AddOrUpdateBreakpoint(programCsPath, line: 5);
        // Enable an incompatible Python filter ("raised") alongside a valid netcoredbg filter ("user-unhandled")
        // to prove DebugSessionManager filters exception filters against Capabilities.ExceptionBreakpointFilters.
        breakpoints.SetExceptionFilterEnabled("raised", true);
        breakpoints.SetExceptionFilterEnabled("user-unhandled", true);

        var diagnostics = new InMemoryDiagnosticSink();
        var transport = new StdioProcessDapTransport(workspaceRoots: [wsDir], diagnostics: diagnostics);

        int? adapterPid = null;
        await using (var manager = new DebugSessionManager(breakpoints, transport, diagnostics))
        {
            var session = await manager.StartSessionAsync(
                new DebugSessionStartOptions
                {
                    Configuration = resolution.NormalizedConfiguration ?? launchConfig,
                    Adapter = resolution.Adapter,
                    IsWorkspaceTrusted = true,
                    WorkspaceRoot = wsDir,
                    InitializationTimeout = TimeSpan.FromSeconds(25),
                    RequestTimeout = TimeSpan.FromSeconds(15),
                },
                ct);

            adapterPid = session.AdapterProcessId;
            Assert.NotNull(adapterPid);

            var stopEvent = await session.WaitForStoppedAsync(afterPauseGeneration: 0, ct);
            Assert.Equal(DebugSessionState.Stopped, session.State);
            Assert.True(session.IsPaused);

            var threadsResult = await session.GetThreadsAsync(cancellationToken: ct);
            Assert.False(threadsResult.IsStale);
            Assert.NotNull(threadsResult.Value);
            Assert.NotEmpty(threadsResult.Value!);
            int stoppedThreadId = stopEvent.ThreadId ?? threadsResult.Value![0].Id;

            var stackResult = await session.GetStackTraceAsync(stoppedThreadId, cancellationToken: ct);
            Assert.False(stackResult.IsStale);
            Assert.NotNull(stackResult.Value);
            Assert.NotEmpty(stackResult.Value!.StackFrames);

            var topFrame = stackResult.Value.StackFrames[0];
            Assert.Equal(5, topFrame.Line);

            var scopesResult = await session.GetScopesAsync(topFrame.Id, cancellationToken: ct);
            Assert.False(scopesResult.IsStale);
            Assert.NotNull(scopesResult.Value);
            Assert.NotEmpty(scopesResult.Value!);

            DapVariable? varA = null;
            foreach (var scope in scopesResult.Value!)
            {
                if (scope.VariablesReference <= 0)
                    continue;
                var varsResult = await session.GetVariablesAsync(scope.VariablesReference, cancellationToken: ct);
                if (varsResult.IsStale || varsResult.Value is null)
                    continue;
                varA = varsResult.Value.FirstOrDefault(v => string.Equals(v.Name, "a", StringComparison.Ordinal));
                if (varA is not null)
                    break;
            }

            Assert.NotNull(varA);
            Assert.Equal("40", varA!.Value);

            await manager.StopSessionAsync(session.Id, terminateDebuggeeOverride: true, cancellationToken: ct);
        }

        if (adapterPid is { } pid && !OperatingSystem.IsWindows())
        {
            Assert.True(
                await WaitUntilProcessGoneAsync(pid, TimeSpan.FromSeconds(8)),
                $"netcoredbg adapter PID {pid} leaked after stop/dispose.");
        }
    }

    // -------------------------------------------------------------------------
    // 3. Terminal File:Line(:Col) Link Parser Unit Tests
    // -------------------------------------------------------------------------

    [Fact]
    public void TryParseTerminalFileLinks_ParsesMsBuildDotNetStackTraceClangTsAndPython_AndIgnoresUrls()
    {
        var wsRoot = Path.Combine(tempRoot.FullName, "link-ws");

        // MSBuild relative path with (line,col)
        var msbuildLinks = Workbench.TryParseTerminalFileLinks(
            "src/App/File.cs(42,10): error CS0103: The name 'foo' does not exist",
            wsRoot);
        var msb = Assert.Single(msbuildLinks);
        Assert.Equal("src/App/File.cs", msb.RawPath);
        Assert.Equal(Path.GetFullPath(Path.Combine(wsRoot, "src/App/File.cs")), msb.ResolvedPath);
        Assert.Equal(42, msb.Line);
        Assert.Equal(10, msb.Column);

        // .NET stack trace "in /path/File.cs:line 42"
        var dotnetLinks = Workbench.TryParseTerminalFileLinks(
            "   at Demo.Program.Main() in /path/File.cs:line 42",
            wsRoot);
        var dn = Assert.Single(dotnetLinks);
        Assert.Equal("/path/File.cs", dn.RawPath);
        Assert.Equal("/path/File.cs", dn.ResolvedPath);
        Assert.Equal(42, dn.Line);
        Assert.Equal(1, dn.Column);

        // TypeScript / GCC / Clang / Rust colon format (path:line:col and path:line)
        var tsLinks = Workbench.TryParseTerminalFileLinks(
            "src/app.ts:15:3 - error TS2322: Type 'string' is not assignable",
            wsRoot);
        var ts = Assert.Single(tsLinks);
        Assert.Equal("src/app.ts", ts.RawPath);
        Assert.Equal(Path.GetFullPath(Path.Combine(wsRoot, "src/app.ts")), ts.ResolvedPath);
        Assert.Equal(15, ts.Line);
        Assert.Equal(3, ts.Column);

        var rustLinks = Workbench.TryParseTerminalFileLinks(
            " --> src/main.rs:88",
            wsRoot);
        var rs = Assert.Single(rustLinks);
        Assert.Equal("src/main.rs", rs.RawPath);
        Assert.Equal(88, rs.Line);
        Assert.Equal(1, rs.Column);

        // Python traceback format
        var pyLinks = Workbench.TryParseTerminalFileLinks(
            "  File \"/tmp/a.py\", line 7, in <module>",
            wsRoot);
        var py = Assert.Single(pyLinks);
        Assert.Equal("/tmp/a.py", py.RawPath);
        Assert.Equal("/tmp/a.py", py.ResolvedPath);
        Assert.Equal(7, py.Line);
        Assert.Equal(1, py.Column);

        // HTTP/HTTPS URLs must not be misidentified as local file links
        var urlLinks = Workbench.TryParseTerminalFileLinks(
            "Now listening on: http://localhost:5000/api and https://example.com:8443/v1",
            wsRoot);
        Assert.Empty(urlLinks);
    }

    [Fact]
    public void TryParseTerminalWebLinks_ParsesViteUrlsAndTrimsTrailingPunctuation()
    {
        var viteLocal = Workbench.TryParseTerminalWebLinks("  ➜  Local:   http://localhost:5173/");
        var local = Assert.Single(viteLocal);
        Assert.Equal("http://localhost:5173/", local.Url);

        var viteNet = Workbench.TryParseTerminalWebLinks("  ➜  Network: http://192.168.1.118:5173/    以太网");
        var net = Assert.Single(viteNet);
        Assert.Equal("http://192.168.1.118:5173/", net.Url);

        var punctuated = Workbench.TryParseTerminalWebLinks(
            "Docs: (https://example.com/path_(v1)), and http://127.0.0.1:8080/health.");
        Assert.Equal(2, punctuated.Count);
        Assert.Equal("https://example.com/path_(v1)", punctuated[0].Url);
        Assert.Equal("http://127.0.0.1:8080/health", punctuated[1].Url);

        Assert.Empty(Workbench.TryParseTerminalWebLinks("javascript:alert(1) file:///tmp/a.txt"));
    }

    [Fact]
    public async Task ResolveConfiguredDefaultShell_HonorsWindowsDefaultProfileAndCustomProfiles()
    {
        var detected = new TerminalShellProfile[]
        {
            new("PowerShell:C:\\Program Files\\PowerShell\\7\\pwsh.exe", "PowerShell", @"C:\Program Files\PowerShell\7\pwsh.exe", IsDefault: true),
            new("Windows PowerShell:C:\\Windows\\System32\\WindowsPowerShell\\v1.0\\powershell.exe", "Windows PowerShell", @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe"),
            new("Command Prompt:C:\\Windows\\System32\\cmd.exe", "Command Prompt", @"C:\Windows\System32\cmd.exe"),
        };

        async Task<ConfigurationSnapshot> BuildSnapshotAsync(string name, string json)
        {
            var profileDir = Path.Combine(tempRoot.FullName, "shell-profile-cfg-" + name);
            Directory.CreateDirectory(profileDir);
            File.WriteAllText(Path.Combine(profileDir, "settings.json"), json);
            await using var service = new ConfigurationService(new ConfigurationServiceOptions
            {
                ProfileDirectory = profileDir,
                InitialWorkspaceEpoch = 1,
                IsWorkspaceTrusted = true,
                SchemaRegistry = new ConfigurationSchemaRegistry(includeBuiltIns: true),
            });
            await service.LoadAsync(startWatching: false);
            return service.Snapshot;
        }

        // Default PowerShell 7 alias ("PowerShell 7" / "pwsh" / "PowerShell")
        var ps7Snap = await BuildSnapshotAsync("ps7", """{ "terminal.integrated.defaultProfile.windows": "PowerShell 7" }""");
        var (ps7Path, _) = Workbench.ResolveConfiguredDefaultShell(ps7Snap, detected, isWindows: true, isMacOS: false, _ => true);
        Assert.Equal(@"C:\Program Files\PowerShell\7\pwsh.exe", ps7Path);

        // Switching default profile to Command Prompt works
        var cmdSnap = await BuildSnapshotAsync("cmd", """{ "terminal.integrated.defaultProfile.windows": "Command Prompt" }""");
        var (cmdPath, _) = Workbench.ResolveConfiguredDefaultShell(cmdSnap, detected, isWindows: true, isMacOS: false, _ => true);
        Assert.Equal(@"C:\Windows\System32\cmd.exe", cmdPath);

        // Custom profile definition with args in terminal.integrated.profiles.windows
        var customSnap = await BuildSnapshotAsync("custom", """
            {
              "terminal.integrated.defaultProfile.windows": "MyPwsh7",
              "terminal.integrated.profiles.windows": {
                "MyPwsh7": {
                  "path": "D:\\Tools\\pwsh7\\pwsh.exe",
                  "args": ["-NoLogo"]
                }
              }
            }
            """);
        var (customPath, customArgs) = Workbench.ResolveConfiguredDefaultShell(
            customSnap,
            detected,
            isWindows: true,
            isMacOS: false,
            p => string.Equals(p, @"D:\Tools\pwsh7\pwsh.exe", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(@"D:\Tools\pwsh7\pwsh.exe", customPath);
        Assert.NotNull(customArgs);
        Assert.Equal(["-NoLogo"], customArgs!);
    }

    // -------------------------------------------------------------------------
    // 4. Terminal Pro UI Tests (Find Bar, Next/Prev, File Links, Clear, Profiles)
    // -------------------------------------------------------------------------

    [Fact]
    public Task TerminalPro_FindBarNavigation_ClickableFileLinks_ClearTerminal_AndShellProfilePicker_WorkInWorkbenchUi() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = Path.Combine(tempRoot.FullName, "terminal-pro-ui");
            Directory.CreateDirectory(Path.Combine(wsDir, "src"));
            var entryFile = Path.Combine(wsDir, "README.md");
            var sampleCs = Path.Combine(wsDir, "src", "Sample.cs");
            File.WriteAllText(entryFile, "# Terminal Pro Test\n");
            File.WriteAllText(sampleCs, string.Join('\n',
            [
                "namespace Demo;",
                "public static class Sample",
                "{",
                "    public static int Value => 42;",
                "}",
                "",
            ]));

            FakeTerminalSession? createdSession = null;
            using var host = new ArcTestHost(1360, 814);
            var shell = new Workbench(entryFile);
            shell.ConfigureTerminalSessionFactory(opts =>
            {
                createdSession = new FakeTerminalSession(opts);
                return createdSession;
            });

            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            shell.OpenTerminalPanel();
            await ui.DrainUiAsync(host, shell);

            var termId = await shell.CreateTerminalSessionAsync();
            await ui.DrainUiAsync(host, shell);
            Assert.NotNull(createdSession);

            // Emit deterministic output containing 3 matches of "alpha" and a real workspace file:line:col link.
            createdSession!.EmitOutput(
                "alpha one\r\n" +
                "alpha two\r\n" +
                "alpha three\r\n" +
                "src/Sample.cs(3,5): error CS1002: ; expected\r\n");

            await ui.WaitUntilAsync(
                host,
                () => shell.CaptureTerminalText(termId).Contains("Sample.cs(3,5)", StringComparison.Ordinal) &&
                      host.FindAllBySlot("terminal-file-link").Count == 1,
                TimeSpan.FromSeconds(5),
                () =>
                {
                    var txt = shell.CaptureTerminalText(termId);
                    var linksCount = host.FindAllBySlot("terminal-file-link").Count;
                    var barCount = host.FindAllBySlot("terminal-links-bar").Count;
                    var panelCount = host.FindAllBySlot("terminal-panel").Count;
                    var ws = shell.TerminalSessions.FirstOrDefault()?.WorkingDirectory;
                    var diags = string.Join(" | ", host.Diagnostics.Select(d => d.ToString()));
                    return $"txt=[{txt}] links={linksCount} bar={barCount} panel={panelCount} wd=[{ws}] diags=[{diags}]";
                });

            // Header actions contain profiles, find, clear.
            Assert.Single(host.FindAllBySlot("terminal-action-profiles"));
            var findBtn = Assert.Single(host.FindAllBySlot("terminal-action-find"));
            var clearBtn = Assert.Single(host.FindAllBySlot("terminal-action-clear"));

            // 1) Open Find bar via header button & search "alpha".
            host.Click(findBtn);
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.IsTerminalFindOpen);
            Assert.Single(host.FindAllBySlot("terminal-find-bar"));
            Assert.Single(host.FindAllBySlot("terminal-find-input"));

            shell.SetTerminalFindQueryOnUi("alpha");
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(3, shell.TerminalFindMatchCount);
            Assert.Equal(2, shell.TerminalFindSelectedMatchIndex);
            var countEl = Assert.Single(host.FindAllBySlot("terminal-find-count"));
            Assert.Equal("3 / 3", CollectText(countEl));

            // 2) Navigate Previous (↑) -> "2 / 3", then Next (↓) -> "3 / 3".
            var prevBtn = Assert.Single(host.FindAllBySlot("terminal-find-prev"));
            host.Click(prevBtn);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(1, shell.TerminalFindSelectedMatchIndex);
            Assert.Equal("2 / 3", CollectText(Assert.Single(host.FindAllBySlot("terminal-find-count"))));

            var nextBtn = Assert.Single(host.FindAllBySlot("terminal-find-next"));
            host.Click(nextBtn);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(2, shell.TerminalFindSelectedMatchIndex);
            Assert.Equal("3 / 3", CollectText(Assert.Single(host.FindAllBySlot("terminal-find-count"))));

            // 3) Click detected clickable file:line(:col) link -> navigates editor to src/Sample.cs!
            var linkBtn = Assert.Single(host.FindAllBySlot("terminal-file-link"));
            Assert.Equal(Path.GetFullPath(sampleCs), linkBtn.GetAttribute("data-path"));
            Assert.Equal("3", linkBtn.GetAttribute("data-line"));
            Assert.Equal("5", linkBtn.GetAttribute("data-column"));

            host.Click(linkBtn);
            await ui.WaitUntilAsync(
                host,
                () => shell.ActiveDocument is { } activeDoc &&
                      string.Equals(
                          Path.GetFullPath(activeDoc.Path),
                          Path.GetFullPath(sampleCs),
                          OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase),
                TimeSpan.FromSeconds(5));

            // 4) Clear Terminal button wipes screen buffer, resets find matches to 0 / 0, and clears link bar.
            host.Click(clearBtn);
            await ui.DrainUiAsync(host, shell);

            Assert.DoesNotContain("alpha one", shell.CaptureTerminalText(termId), StringComparison.Ordinal);
            Assert.Equal(0, shell.TerminalFindMatchCount);
            Assert.Equal("0 / 0", CollectText(Assert.Single(host.FindAllBySlot("terminal-find-count"))));
            Assert.Empty(host.FindAllBySlot("terminal-file-link"));

            // 5) Close Find bar cleanly.
            var closeFindBtn = Assert.Single(host.FindAllBySlot("terminal-find-close"));
            host.Click(closeFindBtn);
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.IsTerminalFindOpen);
            Assert.Empty(host.FindAllBySlot("terminal-find-bar"));

            // 6) Shell Profile picker detects shells and opens QuickPick.
            var detectedProfiles = Workbench.DetectAvailableShellProfiles();
            Assert.NotEmpty(detectedProfiles);

            var profilesBtn = Assert.Single(host.FindAllBySlot("terminal-action-profiles"));
            host.Click(profilesBtn);
            await ui.WaitUntilAsync(
                host,
                () => host.FindAllBySlot("quickpick").Count == 1 && host.FindAllBySlot("quickpick-item").Count >= 1,
                TimeSpan.FromSeconds(5));

            Assert.Empty(host.Diagnostics);
            Assert.True(await shell.RequestCloseAsync(force: true));
            host.Dispose();
        });

    // -------------------------------------------------------------------------
    // 5. DebugPanel One-Click netcoredbg Install CTA UI Test
    // -------------------------------------------------------------------------

    [Fact]
    public Task DebugPanel_RendersOneClickNetCoreDbgInstallButton_WhenFeedbackMentionsNetCoreDbg() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = Path.Combine(tempRoot.FullName, "debug-netcoredbg-ui");
            Directory.CreateDirectory(Path.Combine(wsDir, ".vscode"));
            var csFile = Path.Combine(wsDir, "Program.cs");
            File.WriteAllText(csFile, "Console.WriteLine(42);\n");
            File.WriteAllText(Path.Combine(wsDir, ".vscode", "launch.json"), """
                {
                  "version": "0.2.0",
                  "configurations": [
                    {
                      "name": ".NET 启动: Demo",
                      "type": "coreclr",
                      "request": "launch",
                      "program": "${workspaceFolder}/bin/Debug/net11.0/Demo.dll",
                      "cwd": "${workspaceFolder}"
                    }
                  ]
                }
                """);

            var profileDir = Path.Combine(tempRoot.FullName, "debug-profile");
            Directory.CreateDirectory(profileDir);

            using var host = new ArcTestHost(1360, 814);
            var shell = new Workbench(new WorkbenchOptions
            {
                DisplayLocaleOverride = "zh-CN",
                InitialPath = csFile,
                ProfileDirectory = profileDir,
                InitialSidebarView = "debug",
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
                IsWorkspaceTrusted = true,
                EnableWorkspaceTrustStartupPrompt = false,
            });
            host.Mount(shell);
            shell.InitializeDebugService();
            await ui.DrainUiAsync(host, shell);

            shell.DebugFeedbackMessageState.Value = "未找到 C#/.NET 调试器 netcoredbg。请安装后重试。";
            await ui.DrainUiAsync(host, shell);

            var installBtn = Assert.Single(host.FindAllBySlot("debug-install-netcoredbg-btn"));
            Assert.Contains("一键下载安装 netcoredbg 并调试", CollectText(installBtn), StringComparison.Ordinal);
            Assert.Single(host.FindAllBySlot("debug-banner-open-launch-btn"));

            Assert.Empty(host.Diagnostics);
            Assert.True(await shell.RequestCloseAsync(force: true));
            host.Dispose();
        });

    // -------------------------------------------------------------------------
    // Test Helpers
    // -------------------------------------------------------------------------

    private static byte[] CreateInMemoryZip(params (string EntryName, string Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (entryName, content) in entries)
            {
                var entry = zip.CreateEntry(entryName);
                using var stream = entry.Open();
                var bytes = Encoding.UTF8.GetBytes(content);
                stream.Write(bytes, 0, bytes.Length);
            }
        }
        return ms.ToArray();
    }

    private static byte[] CreateInMemoryTarGz(params (string EntryName, string Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gz, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var (entryName, content) in entries)
            {
                var bytes = Encoding.UTF8.GetBytes(content);
                var entry = new PaxTarEntry(TarEntryType.RegularFile, entryName)
                {
                    DataStream = new MemoryStream(bytes, writable: false),
                };
                tar.WriteEntry(entry);
            }
        }
        return ms.ToArray();
    }

    private static bool IsOsProcessPresent(int pid)
    {
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = "/bin/ps",
            ArgumentList = { "-o", "stat=", "-p", pid.ToString() },
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var stat = proc.StandardOutput.ReadToEnd().Trim();
        proc.WaitForExit();
        return proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(stat);
    }

    private static async Task<bool> WaitUntilProcessGoneAsync(int pid, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (!IsOsProcessPresent(pid))
                return true;
            await Task.Delay(50);
        }
        return !IsOsProcessPresent(pid);
    }

    private static string CollectText(Element element)
    {
        var parts = new List<string>();
        Collect(element, parts);
        return string.Concat(parts);

        static void Collect(Element el, List<string> acc)
        {
            if (el is TextElement te && !string.IsNullOrEmpty(te.Content))
                acc.Add(te.Content);
            foreach (var child in el.Children)
                Collect(child, acc);
        }
    }

    private static Task RunOnSingleUiThreadAsync(Func<UiTestContext, Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var ui = new UiTestContext();
            try
            {
                var task = body(ui);
                ui.PumpContinuationsUntilDone(task);
                task.GetAwaiter().GetResult();
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "P15GNetCoreDbgAndTerminalUiTestThread",
        };
        thread.Start();
        return tcs.Task;
    }

    public void Dispose()
    {
        try { tempRoot.Delete(true); }
        catch { }
    }

    private sealed class SyncProgress(Action<string> callback) : IProgress<string>
    {
        public void Report(string value) => callback(value);
    }

    private sealed class LoopbackArchiveHttpServer : IDisposable
    {
        private readonly TcpListener listener;
        private readonly IReadOnlyDictionary<string, byte[]> routes;
        private readonly CancellationTokenSource cts = new();
        private readonly Task acceptLoopTask;

        public LoopbackArchiveHttpServer(IReadOnlyDictionary<string, byte[]> routes)
        {
            this.routes = routes;
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            BaseUri = new Uri($"http://127.0.0.1:{port}");
            acceptLoopTask = Task.Run(AcceptLoopAsync);
        }

        public Uri BaseUri { get; }

        private async Task AcceptLoopAsync()
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(cts.Token).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                _ = Task.Run(() => HandleClientAsync(client));
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    await using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
                    var requestLine = await reader.ReadLineAsync(cts.Token).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(requestLine))
                        return;

                    // Drain headers until blank line.
                    while (await reader.ReadLineAsync(cts.Token).ConfigureAwait(false) is { Length: > 0 })
                    {
                    }

                    var parts = requestLine.Split(' ');
                    var path = parts.Length >= 2 ? parts[1] : "/";

                    if (routes.TryGetValue(path, out var payload))
                    {
                        var headers = Encoding.ASCII.GetBytes(
                            $"HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(headers, cts.Token).ConfigureAwait(false);
                        await stream.WriteAsync(payload, cts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        var body = Encoding.UTF8.GetBytes("Not Found");
                        var headers = Encoding.ASCII.GetBytes(
                            $"HTTP/1.1 404 Not Found\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(headers, cts.Token).ConfigureAwait(false);
                        await stream.WriteAsync(body, cts.Token).ConfigureAwait(false);
                    }
                    await stream.FlushAsync(cts.Token).ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }

        public void Dispose()
        {
            try { cts.Cancel(); } catch { }
            try { listener.Stop(); } catch { }
            try { acceptLoopTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
            cts.Dispose();
        }
    }

    private sealed class FakeTerminalSession(TerminalSessionOptions options) : ITerminalSession
    {
        public string TerminalId { get; } = options.TerminalId ?? "fake-term-1";
        public string Title { get; } = options.Title ?? "fake-shell";
        public string WorkingDirectory { get; } = options.WorkingDirectory ?? Environment.CurrentDirectory;
        public bool IsPty => true;
        public int Columns { get; private set; } = options.InitialColumns;
        public int Rows { get; private set; } = options.InitialRows;
        public int? ProcessId => null;
        public TerminalSessionState State { get; private set; } = TerminalSessionState.Created;
        public int? ExitCode { get; private set; }

        public event Action<ReadOnlyMemory<byte>>? OutputReceived;
        public event Action<int>? Exited;

        public Task StartAsync(CancellationToken cancellation = default)
        {
            State = TerminalSessionState.Running;
            return Task.CompletedTask;
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellation = default) =>
            ValueTask.CompletedTask;

        public void Resize(int columns, int rows)
        {
            if (columns > 0 && rows > 0)
            {
                Columns = columns;
                Rows = rows;
            }
        }

        public void EmitOutput(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            OutputReceived?.Invoke(bytes);
        }

        public Task KillAsync(CancellationToken cancellation = default)
        {
            if (State == TerminalSessionState.Running)
            {
                State = TerminalSessionState.Exited;
                ExitCode = 0;
                Exited?.Invoke(0);
            }
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            State = TerminalSessionState.Disposed;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class UiTestContext : IDispatcher, IDisposable
    {
        private readonly int uiThreadId = Environment.CurrentManagedThreadId;
        private readonly BlockingCollection<Action> uiQueue = new();
        private readonly IDispatcher? previousDispatcher;
        private readonly SynchronizationContext? previousSyncCtx;
        private readonly QueueSynchronizationContext syncContext;
        private ArcTestHost? activeHost;

        public UiTestContext()
        {
            previousDispatcher = Reactive.CurrentThreadDispatcher;
            previousSyncCtx = SynchronizationContext.Current;
            syncContext = new QueueSynchronizationContext(uiQueue);
            Reactive.CurrentThreadDispatcher = this;
            SynchronizationContext.SetSynchronizationContext(syncContext);
        }

        public bool CheckAccess() => Environment.CurrentManagedThreadId == uiThreadId;

        public void Post(Action action)
        {
            try
            {
                uiQueue.Add(() =>
                {
                    action();
                    activeHost?.Frame();
                });
            }
            catch (InvalidOperationException)
            {
            }
        }

        public async Task DrainUiAsync(ArcTestHost host, Workbench shell)
        {
            activeHost = host;
            var deadline = Environment.TickCount64 + 5000;
            while (shell.IsBusy && Environment.TickCount64 < deadline)
            {
                await YieldOnUiAsync();
                host.Frame();
                await Task.Delay(10);
            }

            for (int i = 0; i < 4; i++)
            {
                await YieldOnUiAsync();
                host.Frame();
            }
            host.AdvanceClock(25);
        }

        public async Task WaitUntilAsync(
            ArcTestHost host,
            Func<bool> condition,
            TimeSpan? timeout = null,
            Func<string>? diagnosticDetail = null)
        {
            activeHost = host;
            var deadline = Environment.TickCount64 + (long)(timeout ?? TimeSpan.FromSeconds(6)).TotalMilliseconds;
            while (Environment.TickCount64 < deadline)
            {
                await YieldOnUiAsync();
                host.Frame();
                if (condition())
                    return;
                await Task.Delay(15);
            }
            await YieldOnUiAsync();
            host.Frame();
            var detail = diagnosticDetail is not null ? $" Detail: {diagnosticDetail()}" : string.Empty;
            Assert.True(condition(), $"Condition did not become true before timeout.{detail}");
        }

        private Task YieldOnUiAsync()
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            syncContext.Post(static state => ((TaskCompletionSource)state!).TrySetResult(), tcs);
            return tcs.Task;
        }

        public void PumpContinuationsUntilDone(Task bodyTask)
        {
            _ = bodyTask.ContinueWith(
                static (_, state) => ((BlockingCollection<Action>)state!).CompleteAdding(),
                uiQueue,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            foreach (var work in uiQueue.GetConsumingEnumerable())
                work();
        }

        public void Dispose()
        {
            activeHost = null;
            SynchronizationContext.SetSynchronizationContext(previousSyncCtx);
            Reactive.CurrentThreadDispatcher = previousDispatcher;
            uiQueue.Dispose();
        }

        private sealed class QueueSynchronizationContext(BlockingCollection<Action> queue) : SynchronizationContext
        {
            public override void Post(SendOrPostCallback d, object? state)
            {
                try
                {
                    queue.Add(() => d(state));
                }
                catch (InvalidOperationException)
                {
                }
            }
        }
    }
}

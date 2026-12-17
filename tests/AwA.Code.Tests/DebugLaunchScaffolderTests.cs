using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using AwA.Arc.Tests;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Debug;
using AwA.Code.Core.Tasks;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class DebugLaunchScaffolderTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-debug-scaffold-");

    // -------------------------------------------------------------------------
    // 1. Executable .csproj Detection (Exe / WinExe / Web SDK) vs Libraries/Tests
    // -------------------------------------------------------------------------

    [Fact]
    public void DetectTemplates_DetectsExecutableCsprojVariants_IgnoresLibrariesAndBuildDirs()
    {
        var ws = CreateSubdir("dotnet-multi");

        // 1) Console Exe at root with custom AssemblyName & multi-target TargetFrameworks.
        WriteFile(ws, "RootApp.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFrameworks>net10.0;net11.0</TargetFrameworks>
                <AssemblyName>MyCustomRoot</AssemblyName>
              </PropertyGroup>
            </Project>
            """);

        // 2) WinExe desktop app in subdirectory.
        WriteFile(ws, "src/DesktopGui/DesktopGui.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>WinExe</OutputType>
                <TargetFramework>net11.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);

        // 3) ASP.NET Core Web SDK app (implicit Exe without <OutputType>).
        WriteFile(ws, "src/WebApi/WebApi.csproj", """
            <Project Sdk="Microsoft.NET.Sdk.Web">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);

        // 4) Class library (explicit Library) -> MUST be ignored.
        WriteFile(ws, "src/CoreLib/CoreLib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Library</OutputType>
                <TargetFramework>net11.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);

        // 5) Test project without <OutputType>Exe</OutputType> -> MUST be ignored.
        WriteFile(ws, "tests/MyTests/MyTests.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <IsTestProject>true</IsTestProject>
              </PropertyGroup>
            </Project>
            """);

        // 6) Skipped directory (`bin/`, `obj/`, `artifacts/`) -> MUST be ignored.
        WriteFile(ws, "obj/Ignored/Ignored.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net11.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);

        var templates = LaunchConfigurationScaffolder.DetectTemplates(ws);
        var dotnetLaunches = templates.Where(static t => t.Kind == DebugTemplateKind.DotnetCoreClrLaunch).ToList();

        Assert.Equal(3, dotnetLaunches.Count);
        Assert.DoesNotContain(dotnetLaunches, static t => t.ConfigName.Contains("CoreLib", StringComparison.Ordinal));
        Assert.DoesNotContain(dotnetLaunches, static t => t.ConfigName.Contains("MyTests", StringComparison.Ordinal));
        Assert.DoesNotContain(dotnetLaunches, static t => t.ConfigName.Contains("Ignored", StringComparison.Ordinal));

        var rootApp = Assert.Single(dotnetLaunches, static t => t.ConfigName == ".NET: Launch RootApp");
        Assert.Equal("coreclr", rootApp.AdapterType);
        Assert.Equal("launch", rootApp.Request);
        Assert.Equal("${workspaceFolder}/bin/Debug/net10.0/MyCustomRoot.dll", rootApp.Program);
        Assert.Equal("${workspaceFolder}", rootApp.Cwd);
        Assert.Equal("build:RootApp", rootApp.PreLaunchTaskLabel);
        Assert.Equal("RootApp.csproj", rootApp.CsprojRelativePath);

        var desktopApp = Assert.Single(dotnetLaunches, static t => t.ConfigName == ".NET: Launch DesktopGui");
        Assert.Equal("${workspaceFolder}/src/DesktopGui/bin/Debug/net11.0/DesktopGui.dll", desktopApp.Program);
        Assert.Equal("${workspaceFolder}/src/DesktopGui", desktopApp.Cwd);
        Assert.Equal("build:DesktopGui", desktopApp.PreLaunchTaskLabel);
        Assert.Equal("src/DesktopGui/DesktopGui.csproj", desktopApp.CsprojRelativePath);

        var webApp = Assert.Single(dotnetLaunches, static t => t.ConfigName == ".NET: Launch WebApi");
        Assert.Equal("${workspaceFolder}/src/WebApi/bin/Debug/net11.0/WebApi.dll", webApp.Program);
        Assert.Equal("${workspaceFolder}/src/WebApi", webApp.Cwd);

        // Attach template + Python fallback are always included when .csproj exists.
        Assert.Contains(templates, static t => t.Kind == DebugTemplateKind.DotnetCoreClrAttach && t.Request == "attach");
        Assert.Contains(templates, static t => t.Kind == DebugTemplateKind.PythonCurrentFile && t.AdapterType == "debugpy");
    }

    // -------------------------------------------------------------------------
    // 2. launchSettings.json Env Extraction, Active File Prioritization & Node/Python
    // -------------------------------------------------------------------------

    [Fact]
    public void DetectTemplates_ReadsLaunchSettingsEnv_PrioritizesOwningProject_AndDetectsNodeAndPython()
    {
        var ws = CreateSubdir("dotnet-prioritize");

        WriteFile(ws, "src/AppAlpha/AppAlpha.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net11.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        WriteFile(ws, "src/AppAlpha/Program.cs", "Console.WriteLine(\"alpha\");\n");

        WriteFile(ws, "src/AppBeta/AppBeta.csproj", """
            <Project Sdk="Microsoft.NET.Sdk.Web">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        var betaController = WriteFile(ws, "src/AppBeta/Controllers/HomeController.cs", "class HomeController {}\n");
        WriteFile(ws, "src/AppBeta/Properties/launchSettings.json", """
            {
              // JSONC comment + trailing comma supported
              "profiles": {
                "http": {
                  "commandName": "Project",
                  "applicationUrl": "http://localhost:5123",
                  "environmentVariables": {
                    "ASPNETCORE_ENVIRONMENT": "Development",
                    "FEATURE_FLAG": "on",
                  },
                },
              },
            }
            """);

        // When active file is inside src/AppBeta, AppBeta MUST be prioritized FIRST!
        var betaTemplates = LaunchConfigurationScaffolder.DetectTemplates(ws, betaController);
        Assert.NotEmpty(betaTemplates);
        Assert.Equal(".NET: Launch AppBeta", betaTemplates[0].ConfigName);
        Assert.NotNull(betaTemplates[0].EnvironmentVariables);
        Assert.Equal("Development", betaTemplates[0].EnvironmentVariables!["ASPNETCORE_ENVIRONMENT"]);
        Assert.Equal("on", betaTemplates[0].EnvironmentVariables!["FEATURE_FLAG"]);
        Assert.Equal("http://localhost:5123", betaTemplates[0].EnvironmentVariables!["ASPNETCORE_URLS"]);

        // When active file is a .py file, PythonCurrentFile MUST be prioritized FIRST!
        var pyFile = WriteFile(ws, "scripts/helper.py", "print('hi')\n");
        var pyTemplates = LaunchConfigurationScaffolder.DetectTemplates(ws, pyFile);
        Assert.Equal(DebugTemplateKind.PythonCurrentFile, pyTemplates[0].Kind);
        Assert.Equal("debugpy", pyTemplates[0].AdapterType);
        Assert.Equal("${file}", pyTemplates[0].Program);

        // Separate workspace with package.json `main` entry -> detects NodeJsLaunch.
        var nodeWs = CreateSubdir("node-ws");
        WriteFile(nodeWs, "package.json", """
            {
              "name": "demo-node",
              "main": "./dist/server.js"
            }
            """);
        var nodeTemplates = LaunchConfigurationScaffolder.DetectTemplates(nodeWs);
        Assert.Equal(DebugTemplateKind.NodeJsLaunch, nodeTemplates[0].Kind);
        Assert.Equal("pwa-node", nodeTemplates[0].AdapterType);
        Assert.Equal("${workspaceFolder}/dist/server.js", nodeTemplates[0].Program);

        // Separate workspace with pyproject.toml -> PythonCurrentFile is prioritized first & recommended.
        var pyWs = CreateSubdir("py-ws");
        WriteFile(pyWs, "pyproject.toml", "[project]\nname = \"demo\"\n");
        var pyWsTemplates = LaunchConfigurationScaffolder.DetectTemplates(pyWs);
        Assert.Equal(DebugTemplateKind.PythonCurrentFile, pyWsTemplates[0].Kind);
        Assert.NotNull(LaunchConfigurationScaffolder.TryGetRecommendedTemplate(pyWs, null, pyWsTemplates));
    }

    // -------------------------------------------------------------------------
    // 3. ScaffoldAsync: Creates Valid launch.json + tasks.json & Appends Safely
    // -------------------------------------------------------------------------

    [Fact]
    public async Task ScaffoldAsync_CreatesParseableLaunchAndTasksJson_AndAppendsWithoutClobberingOrDuplicatingTasks()
    {
        var ws = CreateSubdir("scaffold-merge");
        WriteFile(ws, "src/DemoApp/DemoApp.csproj", """
            <Project Sdk="Microsoft.NET.Sdk.Web">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        WriteFile(ws, "src/DemoApp/Properties/launchSettings.json", """
            {
              "profiles": {
                "DemoApp": {
                  "commandName": "Project",
                  "applicationUrl": "http://localhost:5055",
                  "environmentVariables": {
                    "ASPNETCORE_ENVIRONMENT": "Development"
                  }
                }
              }
            }
            """);

        var templates = LaunchConfigurationScaffolder.DetectTemplates(ws);
        var dotnetTemplate = Assert.Single(templates, static t => t.Kind == DebugTemplateKind.DotnetCoreClrLaunch);
        var pythonTemplate = Assert.Single(templates, static t => t.Kind == DebugTemplateKind.PythonCurrentFile);

        // First scaffold: creates brand-new .vscode/launch.json + .vscode/tasks.json.
        var first = await LaunchConfigurationScaffolder.ScaffoldAsync(ws, dotnetTemplate);
        Assert.True(first.Succeeded, first.ErrorMessage);
        Assert.True(first.CreatedNewLaunchJson);
        Assert.Equal(".NET: Launch DemoApp", first.AddedConfigurationName);
        Assert.NotNull(first.LaunchJsonPath);
        Assert.NotNull(first.TasksJsonPath);
        Assert.True(File.Exists(first.LaunchJsonPath!));
        Assert.True(File.Exists(first.TasksJsonPath!));

        // Both generated files MUST parse cleanly with 0 errors and 0 warnings via LaunchJsonParser & TasksJsonParser!
        var launchParsed1 = LaunchJsonParser.ParseFile(
            first.LaunchJsonPath!,
            new LaunchJsonVariableContext(WorkspaceFolder: ws));
        Assert.True(launchParsed1.Succeeded);
        Assert.Empty(launchParsed1.Diagnostics);
        var cfg1 = Assert.Single(launchParsed1.Configurations);
        Assert.Equal(".NET: Launch DemoApp", cfg1.Name);
        Assert.Equal("coreclr", cfg1.Type);
        Assert.Equal("launch", cfg1.Request);
        Assert.Equal("build:DemoApp", cfg1.PreLaunchTask);
        Assert.EndsWith("src/DemoApp/bin/Debug/net11.0/DemoApp.dll", cfg1.Program?.Replace('\\', '/'), StringComparison.Ordinal);
        Assert.Equal("Development", cfg1.EffectiveEnv["ASPNETCORE_ENVIRONMENT"]);
        Assert.Equal("http://localhost:5055", cfg1.EffectiveEnv["ASPNETCORE_URLS"]);

        var tasksParsed1 = TasksJsonParser.ParseFile(first.TasksJsonPath!, ws);
        Assert.True(tasksParsed1.Succeeded);
        Assert.Empty(tasksParsed1.Diagnostics);
        var task1 = Assert.Single(tasksParsed1.Tasks);
        Assert.Equal("build:DemoApp", task1.Label);
        Assert.Equal(TaskExecutionType.Process, task1.ExecutionType);
        Assert.Equal("dotnet", task1.Command);
        Assert.Equal(TaskGroupKind.Build, task1.Group);
        Assert.Contains("build", task1.Args);
        Assert.Contains("${workspaceFolder}/src/DemoApp/DemoApp.csproj", task1.Args);
        Assert.Contains(task1.ProblemMatchers, static m => string.Equals(m.Name, "$msCompile", StringComparison.OrdinalIgnoreCase));

        // Inject JSONC comments + a custom compound entry into launch.json to prove merge preserves everything!
        var existingLaunchText = await File.ReadAllTextAsync(first.LaunchJsonPath!, Utf8NoBom);
        using (var doc = JsonDocument.Parse(existingLaunchText))
        {
            Assert.Equal("0.2.0", doc.RootElement.GetProperty("version").GetString());
        }
        WriteFile(ws, ".vscode/launch.json", """
            {
              // User comment preserved safely during JSONC parse
              "version": "0.2.0",
              "configurations": [
                {
                  "name": ".NET: Launch DemoApp",
                  "type": "coreclr",
                  "request": "launch",
                  "preLaunchTask": "build:DemoApp",
                  "program": "${workspaceFolder}/src/DemoApp/bin/Debug/net11.0/DemoApp.dll",
                  "cwd": "${workspaceFolder}/src/DemoApp",
                  "stopAtEntry": false,
                },
              ],
              "compounds": [
                {
                  "name": "Demo Compound",
                  "configurations": [".NET: Launch DemoApp"],
                }
              ],
            }
            """);

        // Second scaffold with the SAME .NET template:
        // - Appends deduplicated config name ".NET: Launch DemoApp (2)"
        // - Preserves existing config and compounds
        // - Does NOT duplicate "build:DemoApp" in tasks.json!
        var second = await LaunchConfigurationScaffolder.ScaffoldAsync(ws, dotnetTemplate);
        Assert.True(second.Succeeded, second.ErrorMessage);
        Assert.False(second.CreatedNewLaunchJson);
        Assert.Equal(".NET: Launch DemoApp (2)", second.AddedConfigurationName);

        // Third scaffold with Python template appends cleanly as well.
        var third = await LaunchConfigurationScaffolder.ScaffoldAsync(ws, pythonTemplate);
        Assert.True(third.Succeeded, third.ErrorMessage);
        Assert.Equal("Python: Current File", third.AddedConfigurationName);

        var launchParsedFinal = LaunchJsonParser.ParseFile(
            first.LaunchJsonPath!,
            new LaunchJsonVariableContext(WorkspaceFolder: ws, ActiveFilePath: Path.Combine(ws, "app.py")));
        Assert.True(launchParsedFinal.Succeeded);
        Assert.Equal(3, launchParsedFinal.Configurations.Count);
        Assert.Equal(".NET: Launch DemoApp", launchParsedFinal.Configurations[0].Name);
        Assert.Equal(".NET: Launch DemoApp (2)", launchParsedFinal.Configurations[1].Name);
        Assert.Equal("Python: Current File", launchParsedFinal.Configurations[2].Name);
        Assert.Single(launchParsedFinal.Compounds);
        Assert.Equal("Demo Compound", launchParsedFinal.Compounds[0].Name);

        var tasksParsedFinal = TasksJsonParser.ParseFile(first.TasksJsonPath!, ws);
        Assert.True(tasksParsedFinal.Succeeded);
        Assert.Empty(tasksParsedFinal.Diagnostics);
        Assert.Single(tasksParsedFinal.Tasks);
        Assert.Equal("build:DemoApp", tasksParsedFinal.Tasks[0].Label);
    }

    // -------------------------------------------------------------------------
    // 4. Zero-Config Resolution (.cs/.csproj, .py, .js, and null for plain .txt)
    // -------------------------------------------------------------------------

    [Fact]
    public void TryBuildZeroConfigLaunch_ResolvesDotnetPythonNode_AndReturnsNullForPlainTxtWorkspace()
    {
        // A) C# / .NET workspace
        var dotnetWs = CreateSubdir("zero-dotnet");
        WriteFile(dotnetWs, "src/Worker/Worker.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net11.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        WriteFile(dotnetWs, "src/Worker/Properties/launchSettings.json", """
            {
              "profiles": {
                "Worker": {
                  "commandName": "Project",
                  "environmentVariables": { "DOTNET_ENVIRONMENT": "Development" }
                }
              }
            }
            """);
        var csFile = WriteFile(dotnetWs, "src/Worker/Program.cs", "Console.WriteLine(1);\n");

        var dotnetZero = LaunchConfigurationScaffolder.TryBuildZeroConfigLaunch(dotnetWs, csFile);
        Assert.NotNull(dotnetZero);
        Assert.Equal("coreclr", dotnetZero!.Type);
        Assert.Equal("launch", dotnetZero.Request);
        Assert.False(dotnetZero.StopOnEntry);
        Assert.Null(dotnetZero.PreLaunchTask);
        Assert.Equal(
            Path.GetFullPath(Path.Combine(dotnetWs, "src", "Worker", "bin", "Debug", "net11.0", "Worker.dll")),
            dotnetZero.Program);
        Assert.Equal(Path.GetFullPath(Path.Combine(dotnetWs, "src", "Worker")), dotnetZero.Cwd);
        Assert.Equal("Development", dotnetZero.EffectiveEnv["DOTNET_ENVIRONMENT"]);

        // Also resolves .csproj even when activeFilePath is null (workspace has executable .csproj).
        var dotnetWorkspaceOnly = LaunchConfigurationScaffolder.TryBuildZeroConfigLaunch(dotnetWs, activeFilePath: null);
        Assert.NotNull(dotnetWorkspaceOnly);
        Assert.Equal("coreclr", dotnetWorkspaceOnly!.Type);

        // B) Python active file (takes priority even inside a .NET workspace)
        var pyFile = WriteFile(dotnetWs, "tool.py", "print(42)\n");
        var pyZero = LaunchConfigurationScaffolder.TryBuildZeroConfigLaunch(dotnetWs, pyFile);
        Assert.NotNull(pyZero);
        Assert.Equal("debugpy", pyZero!.Type);
        Assert.Equal(Path.GetFullPath(pyFile), pyZero.Program);

        // C) Node.js active file (.js / .mjs / .cjs)
        var jsWs = CreateSubdir("zero-node");
        var jsFile = WriteFile(jsWs, "index.mjs", "console.log('hi');\n");
        var nodeZero = LaunchConfigurationScaffolder.TryBuildZeroConfigLaunch(jsWs, jsFile);
        Assert.NotNull(nodeZero);
        Assert.Equal("pwa-node", nodeZero!.Type);
        Assert.Equal(Path.GetFullPath(jsFile), nodeZero.Program);

        // D) Plain text workspace with no executable projects -> MUST return null!
        var txtWs = CreateSubdir("zero-txt");
        var txtFile = WriteFile(txtWs, "notes.txt", "just plain text\n");
        Assert.Null(LaunchConfigurationScaffolder.TryBuildZeroConfigLaunch(txtWs, txtFile));
        Assert.Null(LaunchConfigurationScaffolder.TryGetRecommendedTemplate(txtWs, txtFile));
    }

    // -------------------------------------------------------------------------
    // 5. ArcTestHost UI Test: One-Click Generate CTA, Header Actions, Commands & Banner
    // -------------------------------------------------------------------------

    [Fact]
    public Task DebugPanel_EmptyCsharpWorkspace_OneClickQuickGenerateCreatesLaunchAndTasksJsonAndOpensEditor() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profileDir = CreateSubdir("profile-ui-dotnet");
            var wsDir = CreateSubdir("ws-ui-dotnet");
            WriteFile(wsDir, "src/SampleApp/SampleApp.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net11.0</TargetFramework>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(wsDir, "src/SampleApp/Program.cs", "Console.WriteLine(\"Hello\");\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, isTrusted: true, initialSidebarView: "debug");
            host.Mount(shell);
            shell.InitializeDebugService();
            await ui.DrainUiAsync(host, shell);

            // Header tools + empty-config CTA + one-click recommended button all render cleanly.
            Assert.Empty(host.Diagnostics);
            Assert.Single(host.FindAllBySlot("debug-action-configure"));
            Assert.Single(host.FindAllBySlot("debug-action-add-config"));
            Assert.Single(host.FindAllBySlot("debug-empty-config-cta"));
            Assert.Single(host.FindAllBySlot("debug-create-launch-json-btn"));
            var quickBtn = Assert.Single(host.FindAllBySlot("debug-quick-generate-btn"));

            // Click one-click recommended button -> creates .vscode/launch.json + .vscode/tasks.json,
            // reloads LaunchConfigs, selects the localized ".NET: Launch SampleApp", hides empty CTA, and opens launch.json!
            host.Click(quickBtn);

            var expectedLaunchPath = Path.GetFullPath(Path.Combine(wsDir, ".vscode", "launch.json"));
            var expectedTasksPath = Path.GetFullPath(Path.Combine(wsDir, ".vscode", "tasks.json"));

            await ui.WaitUntilAsync(host, () =>
                File.Exists(expectedLaunchPath) &&
                File.Exists(expectedTasksPath) &&
                shell.LaunchConfigurations.Count == 1 &&
                shell.SelectedLaunchConfigName.Peek() == shell.L("core.debug.dotnetLaunchName", "SampleApp") &&
                host.FindAllBySlot("debug-empty-config-cta").Count == 0 &&
                shell.ActiveDocument is { } activeDoc &&
                string.Equals(Path.GetFullPath(activeDoc.Path), expectedLaunchPath, StringComparison.OrdinalIgnoreCase));
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(shell.L("core.debug.dotnetLaunchName", "SampleApp"), shell.LaunchConfigurations[0].Name);
            Assert.Equal("coreclr", shell.LaunchConfigurations[0].Type);
            Assert.Equal("build:SampleApp", shell.LaunchConfigurations[0].PreLaunchTask);
            Assert.Single(shell.WorkspaceTasks, static t => t.Label == "build:SampleApp");

            // Registered Command Palette entries exist for configure & addConfiguration.
            var registered = shell.GetRegisteredCommands();
            Assert.Contains(registered, static c => c.Id == "workbench.action.debug.configure");
            Assert.Contains(registered, static c => c.Id == "debug.addConfiguration");

            // Running debug.addConfiguration opens QuickPick with detected templates; picking an item appends to launch.json!
            await ui.PumpWhileWaitingAsync(host, shell.DispatchCommandAsync("debug.addConfiguration", CommandOrigin.Palette).AsTask());
            await ui.WaitUntilAsync(host, () =>
                host.FindAllBySlot("quickpick").Count == 1 &&
                host.FindAllBySlot("quickpick-item").Count >= 2);
            await ui.DrainUiAsync(host, shell);

            var quickPickItems = host.FindAllBySlot("quickpick-item");
            host.Click(quickPickItems[^1]); // Select last template (Python: Current File) to append to launch.json
            await ui.WaitUntilAsync(host, () =>
                host.FindAllBySlot("quickpick").Count == 0 &&
                shell.LaunchConfigurations.Count == 2);
            await ui.DrainUiAsync(host, shell);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task DebugPanel_PlainTxtWorkspace_MissingConfigFeedbackShowsInlineCreateLaunchJsonButton() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profileDir = CreateSubdir("profile-ui-txt");
            var wsDir = CreateSubdir("ws-ui-txt");
            var txtPath = WriteFile(wsDir, "notes.txt", "hello world\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, txtPath, isTrusted: true, initialSidebarView: "debug");
            host.Mount(shell);
            shell.InitializeDebugService();
            await ui.DrainUiAsync(host, shell);

            // Plain .txt workspace has empty CTA + "创建 launch.json 文件", and NO workspace-specific quick-generate button.
            Assert.Single(host.FindAllBySlot("debug-empty-config-cta"));
            Assert.Single(host.FindAllBySlot("debug-create-launch-json-btn"));
            Assert.Empty(host.FindAllBySlot("debug-quick-generate-btn"));

            // Attempting to start debugging fails gracefully with missing config message & inline CTA button in feedback banner!
            var started = await ui.PumpWhileWaitingAsync(host, shell.StartDebuggingAsync());
            Assert.False(started);
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("debug-banner-create-launch-btn").Count == 1);
            Assert.Contains(shell.L("debug.noConfigFound"), shell.DebugFeedbackMessageState.Peek() ?? string.Empty, StringComparison.Ordinal);

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private string CreateSubdir(string relativePath)
    {
        var full = Path.Combine(tempRoot.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(full);
        return full;
    }

    private static string WriteFile(string root, string relativePath, string content)
    {
        var full = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, Utf8NoBom);
        return full;
    }

    private static Workbench CreateWorkbench(
        string profileDir,
        string initialPath,
        bool isTrusted = true,
        string? initialSidebarView = "debug") =>
        new(new WorkbenchOptions
        {
            InitialPath = initialPath,
            ProfileDirectory = profileDir,
            InitialSidebarView = initialSidebarView,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            IsWorkspaceTrusted = isTrusted,
            EnableWorkspaceTrustStartupPrompt = false,
            ConfigurationDebounceDelay = TimeSpan.FromMilliseconds(20),
        });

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
            Name = "DebugScaffoldUiTestThread",
        };
        thread.Start();
        return tcs.Task;
    }

    public void Dispose()
    {
        try { tempRoot.Delete(true); }
        catch { }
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
            for (int i = 0; i < 4; i++)
            {
                await YieldOnUiAsync();
                host.Frame();
            }
            host.AdvanceClock(25);
        }

        public async Task<T> PumpWhileWaitingAsync<T>(ArcTestHost host, Task<T> task, TimeSpan? timeout = null)
        {
            activeHost = host;
            var result = await task.WaitAsync(timeout ?? TimeSpan.FromSeconds(10));
            await YieldOnUiAsync();
            host.Frame();
            return result;
        }

        public async Task WaitUntilAsync(ArcTestHost host, Func<bool> condition, TimeSpan? timeout = null)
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
            Assert.True(condition(), "Condition did not become true before timeout.");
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

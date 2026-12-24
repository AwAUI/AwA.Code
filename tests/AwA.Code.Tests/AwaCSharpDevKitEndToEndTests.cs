using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwA.Arc;
using AwA.Arc.Editor.Lsp;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.LanguageServices;
using AwA.Code.Desktop;
using AwA.Code.Desktop.LanguageFeatures;
using AwA.Code.Desktop.LanguageServices;
using AwAUI;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

/// <summary>
/// Wave 12C End-to-End tests proving:
/// - Genuine <c>awacode.csharp-*-&lt;platform&gt;.vsix</c> (newest platform artifact) installs, enables, and activates its
///   NativeAOT C# host inside a real mounted <see cref="Workbench"/>;
/// - Live Status Bar items (<c>Debug Any CPU</c>, <c>解决方案: ...</c>, <c>C# Doctor</c>), Explorer accordion
///   (<c>C# 项目详细信息</c> with Solution -> Project -> 依赖项 -> 框架/包/分析器), Testing Activity Bar container
///   (<c>C# 测试资源管理器</c> discovering <c>[Fact]</c>), OutputChannel (<c>AwA C# (.NET &amp; Roslyn)</c>),
///   Settings Modal (<c>扩展</c> 22 settings), <c>organizeUsings</c>, <c>generateXmlDoc</c>, and <c>doctor</c>;
/// - Official <c>../AwA.Extensions/registry/catalog.json</c> discovery, C# workspace recommendation toast,
///   <c>vscode.open</c> built-in command, and Roslyn <c>csharp/metadata</c> read-only <c>[from metadata]</c> + LSP CodeLens merge.
/// </summary>
[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class AwaCSharpDevKitEndToEndTests : IDisposable
{
    private const string OfficialArtifactsDirectory = "/Users/token/code/AwA.Extensions/artifacts";

    // View names are localized through package.nls*.json; the raw manifest may carry the %key% placeholder.
    private static bool IsViewName(string? name, string key, string zh) => name == zh || name == $"%{key}%";
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-csharp-e2e-");

    /// <summary>
    /// The Dev Kit scenario against the platform VSIX of awacode.csharp (official extensions ship only as NativeAOT C#
    /// hosts): AwA.Code must run it in a native host without starting the Node extension host.
    /// Build it with <c>npm run pack:native</c> in AwA.Extensions.
    /// </summary>
    [NativeCSharpVsixFact]
    public Task NativeHost_AwaCSharpPlatformVsix_RendersStatusBarTreeViewsRefactorsAndDoctor() =>
        RunDevKitScenarioAsync(FindNativeCSharpVsix()!);

    /// <summary>Skips when no platform VSIX of the native port has been built (set AWACODE_REQUIRE_NATIVE_CSHARP=1 to require it).</summary>
    private sealed class NativeCSharpVsixFactAttribute : FactAttribute
    {
        public NativeCSharpVsixFactAttribute()
        {
            bool required = Environment.GetEnvironmentVariable("AWACODE_REQUIRE_NATIVE_CSHARP") == "1";
            if (!required && FindNativeCSharpVsix() is null)
                Skip = $"No awacode.csharp-*-{ExtensionTargetPlatform.Current()}.vsix in {OfficialArtifactsDirectory} (run `npm run pack:native` in AwA.Extensions).";
        }
    }

    internal static string? FindNativeCSharpVsix()
    {
        if (!Directory.Exists(OfficialArtifactsDirectory))
            return null;
        return Directory.EnumerateFiles(OfficialArtifactsDirectory, $"awacode.csharp-*-{ExtensionTargetPlatform.Current()}.vsix")
            .OrderByDescending(static p => File.GetLastWriteTimeUtc(p))
            .FirstOrDefault();
    }

    private Task RunDevKitScenarioAsync(string vsixPath) =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            Assert.True(
                File.Exists(vsixPath),
                $"Expected official VSIX artifact at '{vsixPath}'.");

            var wsDir = Path.Combine(tempRoot.FullName, "csharp-ws");
            var profileDir = Path.Combine(tempRoot.FullName, "csharp-profile");
            Directory.CreateDirectory(wsDir);
            Directory.CreateDirectory(profileDir);

            // Create realistic C# solution with .slnx, app .csproj, obj/project.assets.json (package + analyzer + framework),
            // Properties/launchSettings.json, Program.cs (unsorted/unused usings + undocumented class), and xUnit test project.
            WriteFile(wsDir, "DemoApp.slnx", """
                <Solution>
                  <Project Path="src/DemoApp/DemoApp.csproj" />
                  <Project Path="tests/DemoApp.Tests/DemoApp.Tests.csproj" />
                </Solution>
                """);

            WriteFile(wsDir, "src/DemoApp/DemoApp.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net11.0</TargetFramework>
                    <Nullable>enable</Nullable>
                    <ImplicitUsings>disable</ImplicitUsings>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="Newtonsoft.Json" Version="13.0.3" />
                    <PackageReference Include="StyleCop.Analyzers" Version="1.2.0" PrivateAssets="all" />
                  </ItemGroup>
                </Project>
                """);

            WriteFile(wsDir, "src/DemoApp/obj/project.assets.json", """
                {
                  "version": 3,
                  "targets": {
                    "net11.0": {
                      "Newtonsoft.Json/13.0.3": {
                        "type": "package",
                        "compile": { "lib/net6.0/Newtonsoft.Json.dll": {} }
                      },
                      "StyleCop.Analyzers/1.2.0": {
                        "type": "package"
                      }
                    }
                  },
                  "libraries": {
                    "Newtonsoft.Json/13.0.3": {
                      "type": "package",
                      "path": "newtonsoft.json/13.0.3",
                      "files": ["lib/net6.0/Newtonsoft.Json.dll"]
                    },
                    "StyleCop.Analyzers/1.2.0": {
                      "type": "package",
                      "path": "stylecop.analyzers/1.2.0",
                      "files": ["analyzers/dotnet/cs/StyleCop.Analyzers.dll"]
                    }
                  },
                  "projectFileDependencyGroups": {
                    "net11.0": [
                      "Newtonsoft.Json >= 13.0.3",
                      "StyleCop.Analyzers >= 1.2.0"
                    ]
                  },
                  "packageFolders": {},
                  "project": {
                    "version": "1.0.0",
                    "restore": {
                      "projectName": "DemoApp",
                      "sources": { "https://api.nuget.org/v3/index.json": {} }
                    },
                    "frameworks": {
                      "net11.0": {
                        "targetAlias": "net11.0",
                        "frameworkReferences": {
                          "Microsoft.NETCore.App": { "privateAssets": "all" }
                        },
                        "dependencies": {
                          "Newtonsoft.Json": { "target": "Package", "version": "[13.0.3, )" },
                          "StyleCop.Analyzers": { "target": "Package", "version": "[1.2.0, )" }
                        }
                      }
                    }
                  }
                }
                """);

            WriteFile(wsDir, "src/DemoApp/Properties/launchSettings.json", """
                {
                  "profiles": {
                    "DemoApp": {
                      "commandName": "Project",
                      "environmentVariables": { "ASPNETCORE_ENVIRONMENT": "Development" }
                    }
                  }
                }
                """);

            var programPath = WriteFile(wsDir, "src/DemoApp/Program.cs", string.Join('\n',
            [
                "using System.Text;",
                "using System.Linq;",
                "using System;",
                "",
                "namespace DemoApp;",
                "",
                "public class Greeter",
                "{",
                "    public string Greet(string name)",
                "    {",
                "        Console.WriteLine(name);",
                "        return $\"Hello, {name}\";",
                "    }",
                "}",
            ]) + "\n");

            WriteFile(wsDir, "tests/DemoApp.Tests/DemoApp.Tests.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net11.0</TargetFramework>
                    <IsTestProject>true</IsTestProject>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="xunit" Version="2.9.3" />
                    <ProjectReference Include="../../src/DemoApp/DemoApp.csproj" />
                  </ItemGroup>
                </Project>
                """);

            WriteFile(wsDir, "tests/DemoApp.Tests/SampleTests.cs", string.Join('\n',
            [
                "using Xunit;",
                "using DemoApp;",
                "",
                "namespace DemoApp.Tests;",
                "",
                "public sealed class SampleTests",
                "{",
                "    [Fact]",
                "    public void ShouldGreet()",
                "    {",
                "        var greeter = new Greeter();",
                "        Assert.Equal(\"Hello, AwA\", greeter.Greet(\"AwA\"));",
                "    }",
                "}",
            ]) + "\n");

            // 1. Inspect genuine VSIX via LocalVsixExtensionManager: ViewContainers, Views, and 22 settings!
            using (var inspector = new LocalVsixExtensionManager(new VsixProfileOptions
            {
                ProfileDirectory = Path.Combine(tempRoot.FullName, "inspect-only-profile"),
            }))
            {
                var inspection = await inspector.InspectVsixAsync(vsixPath, CancellationToken.None);
                Assert.True(inspection.Succeeded, inspection.FailureMessage);
                Assert.NotNull(inspection.Manifest);
                var manifest = inspection.Manifest!;
                Assert.Equal("awacode.csharp", manifest.ExtensionId);
                Assert.Contains(manifest.ViewContainers, vc => vc.Location == "activitybar" && vc.Id == "awacode-csharp-testing");
                Assert.Contains(manifest.Views, v => v.Location == "explorer" && v.Id == "awacode.csharp.solutionExplorer" && IsViewName(v.Name, "csharp.solutionExplorer.name", "C# 项目详细信息"));
                Assert.Contains(manifest.Views, v => v.Location == "awacode-csharp-testing" && v.Id == "awacode.csharp.testExplorer" && IsViewName(v.Name, "csharp.testExplorer.name", "C# 测试资源管理器"));
            }

            // 2. Mount real Workbench, install & trust-enable the newest awacode.csharp platform VSIX (NativeAOT host)!
            using var host = new ArcTestHost(1440, 900);
            var shell = new Workbench(new WorkbenchOptions
            {
                DisplayLocaleOverride = "zh-CN",
                InitialPath = wsDir,
                ProfileDirectory = profileDir,
                DisableExtensionHost = false,
                IsWorkspaceTrusted = true,
                ConfigurationDebounceDelay = TimeSpan.FromMilliseconds(20),
            });

            host.Mount(shell);
            try
            {
                await ui.DrainUiAsync(host, shell);
                shell.OpenDocumentCore(programPath);
                await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null, TimeSpan.FromSeconds(15));
                await ui.DrainUiAsync(host, shell);

                var installed = await ui.PumpWhileWaitingAsync(host, shell.InstallVsixAsync(vsixPath), TimeSpan.FromSeconds(20));
                Assert.True(installed.Succeeded, installed.FailureMessage);
                Assert.NotNull(installed.Extension);

                var enabled = await ui.PumpWhileWaitingAsync(
                    host,
                    shell.TrustAndEnableExtensionAsync(
                        installed.Extension!.ExtensionId,
                        installed.Extension.PackageSha256,
                        installed.Extension.EntryDirectory),
                    TimeSpan.FromSeconds(30));
                Assert.True(enabled.Succeeded, enabled.FailureMessage);

                // Verify the awacode.csharp.* settings (22+) were registered into Configuration & appear in Settings Modal under 扩展!
                await ui.WaitUntilAsync(
                    host,
                    () => shell.ConfigurationSnapshot.Schema.Definitions.Keys.Count(k => k.StartsWith("awacode.csharp.", StringComparison.Ordinal)) >= 22,
                    TimeSpan.FromSeconds(10));
                int csharpSettingCount = shell.ConfigurationSnapshot.Schema.Definitions.Keys.Count(k => k.StartsWith("awacode.csharp.", StringComparison.Ordinal));
                Assert.True(csharpSettingCount >= 22, $"Expected >= 22 awacode.csharp settings, found {csharpSettingCount}.");

                shell.OpenSettingsModalOnUi();
                await ui.DrainUiAsync(host, shell);
                var settingsModal = Assert.Single(host.FindAllBySlot("settings-modal"));
                Assert.Contains("扩展", CollectText(settingsModal));
                shell.CloseSettingsModalOnUi();
                await ui.DrainUiAsync(host, shell);

                // Trigger activation / verify the native host activates awacode.csharp with 0 errors and populates 3 Status Bar items!
                await ui.WaitUntilAsync(
                    host,
                    () => shell.RunningNativeExtensions.Contains("awacode.csharp") &&
                          shell.ExtensionStatusBarEntries.Count >= 3,
                    TimeSpan.FromSeconds(25));
                // The workspace scan runs in the background after activation; wait for the solution to be found.
                await ui.WaitUntilAsync(
                    host,
                    () => shell.ExtensionStatusBarEntries.Any(e => e.Text.Contains("DemoApp.slnx", StringComparison.Ordinal)),
                    TimeSpan.FromSeconds(15));
                Assert.False(shell.IsExtensionHostRunning, "The native awacode.csharp must not start the Node extension host.");
                await ui.DrainUiAsync(host, shell);

                var sbEntries = shell.ExtensionStatusBarEntries;
                Assert.Contains(sbEntries, e => e.Text.Contains("Debug Any CPU", StringComparison.Ordinal));
                Assert.Contains(sbEntries, e => e.Text.Contains("解决方案:", StringComparison.Ordinal) && e.Text.Contains("DemoApp.slnx", StringComparison.Ordinal));
                Assert.Contains(sbEntries, e => e.Text.Contains("C# Doctor", StringComparison.Ordinal));

                // Verify the 3 status bar items are actually rendered in the mounted Workbench Status Bar without raw $(...) tokens!
                var renderedSbItems = host.FindAllBySlot("ext-status-bar-item");
                Assert.True(renderedSbItems.Count >= 3, $"Expected >= 3 rendered extension status bar items, found {renderedSbItems.Count}.");
                var statusBarText = string.Join(" | ", renderedSbItems.Select(CollectText));
                Assert.Contains("Debug Any CPU", statusBarText);
                Assert.Contains("DemoApp.slnx", statusBarText);
                Assert.Contains("C# Doctor", statusBarText);
                Assert.DoesNotContain("$(", statusBarText);

                // 3. Verify C# 项目详细信息 (awacode.csharp.solutionExplorer) Explorer accordion & live Solution -> Project -> 依赖项 -> 框架/包/分析器 tree!
                await ui.WaitUntilAsync(
                    host,
                    () => shell.RegisteredExtensionTreeViews.Any(t => t.TreeViewId == "awacode.csharp.solutionExplorer"),
                    TimeSpan.FromSeconds(15));
                await ui.DrainUiAsync(host, shell);

                var solAccordionHeader = Assert.Single(
                    host.FindAllBySlot("explorer-ext-view-header"),
                    e => e.GetAttribute("data-view-id") == "awacode.csharp.solutionExplorer");
                Assert.Contains("C# 项目详细信息", CollectText(solAccordionHeader));

                // Expand Explorer accordion -> mounts ExtensionTreeView and auto-expands Solution node!
                host.Click(solAccordionHeader);
                await ui.WaitUntilAsync(
                    host,
                    () => host.FindAllBySlot("ext-tree-item").Any(e => e.GetAttribute("data-tree-view-id") == "awacode.csharp.solutionExplorer"),
                    TimeSpan.FromSeconds(15));

                // Walk the real Solution Explorer tree via GetExtensionTreeViewChildrenAsync:
                // Solution -> DemoApp project -> 依赖项 -> 框架 / 包 / 分析器
                var solRoots = await ui.PumpWhileWaitingAsync(
                    host,
                    shell.GetExtensionTreeViewChildrenAsync("awacode.csharp.solutionExplorer", null),
                    TimeSpan.FromSeconds(15));
                var slnNode = Assert.Single(solRoots, n => n.Label.Contains("DemoApp", StringComparison.Ordinal));
                Assert.Equal(2, slnNode.CollapsibleState); // Expanded

                var slnChildren = await ui.PumpWhileWaitingAsync(
                    host,
                    shell.GetExtensionTreeViewChildrenAsync("awacode.csharp.solutionExplorer", slnNode.Handle),
                    TimeSpan.FromSeconds(15));
                var appProjNode = Assert.Single(slnChildren, n => n.Label == "DemoApp");

                var appChildren = await ui.PumpWhileWaitingAsync(
                    host,
                    shell.GetExtensionTreeViewChildrenAsync("awacode.csharp.solutionExplorer", appProjNode.Handle),
                    TimeSpan.FromSeconds(15));
                var depsNode = Assert.Single(appChildren, n => n.Label.Contains("依赖项", StringComparison.Ordinal));

                var depsChildren = await ui.PumpWhileWaitingAsync(
                    host,
                    shell.GetExtensionTreeViewChildrenAsync("awacode.csharp.solutionExplorer", depsNode.Handle),
                    TimeSpan.FromSeconds(15));
                // Single-TFM or TFM group -> unwrap if nested under net11.0 group
                IReadOnlyList<ExtensionTreeItem> depCategoryNodes = depsChildren;
                if (depsChildren.Count == 1 && depsChildren[0].Label.Contains("net11.0", StringComparison.OrdinalIgnoreCase))
                {
                    depCategoryNodes = await ui.PumpWhileWaitingAsync(
                        host,
                        shell.GetExtensionTreeViewChildrenAsync("awacode.csharp.solutionExplorer", depsChildren[0].Handle),
                        TimeSpan.FromSeconds(15));
                }

                Assert.Contains(depCategoryNodes, n => n.Label.Contains("框架", StringComparison.Ordinal));
                var packagesGroup = Assert.Single(depCategoryNodes, n => n.Label.Contains("包", StringComparison.Ordinal));
                var analyzersGroup = Assert.Single(depCategoryNodes, n => n.Label.Contains("分析器", StringComparison.Ordinal));

                var pkgItems = await ui.PumpWhileWaitingAsync(
                    host,
                    shell.GetExtensionTreeViewChildrenAsync("awacode.csharp.solutionExplorer", packagesGroup.Handle),
                    TimeSpan.FromSeconds(15));
                Assert.Contains(pkgItems, p => p.Label.Contains("Newtonsoft.Json", StringComparison.Ordinal));

                var analyzerItems = await ui.PumpWhileWaitingAsync(
                    host,
                    shell.GetExtensionTreeViewChildrenAsync("awacode.csharp.solutionExplorer", analyzersGroup.Handle),
                    TimeSpan.FromSeconds(15));
                Assert.NotEmpty(analyzerItems);

                // 4. Verify Testing Activity Bar container (awacode-csharp-testing) & C# 测试资源管理器 discovering [Fact] ShouldGreet!
                var testingContainerBtn = Assert.Single(
                    host.FindAllBySlot("activity-custom-container"),
                    e => e.GetAttribute("data-container-id") == "awacode-csharp-testing");
                host.Click(testingContainerBtn);
                await ui.DrainUiAsync(host, shell);

                Assert.Equal("awacode-csharp-testing", shell.ActiveCustomActivityContainerId);
                Assert.Single(host.FindAllBySlot("custom-activity-sidebar"));

                await ui.PumpWhileWaitingAsync(
                    host,
                    shell.ExecuteCommandAsync("awacode.csharp.test.discover"),
                    TimeSpan.FromSeconds(15));

                await ui.WaitUntilAsync(
                    host,
                    () => shell.RegisteredExtensionTreeViews.Any(t => t.TreeViewId == "awacode.csharp.testExplorer"),
                    TimeSpan.FromSeconds(15));

                var testTreeLabels = new List<string>();
                await CollectTreeLabelsRecursiveAsync(ui, host, shell, "awacode.csharp.testExplorer", null, 0, testTreeLabels);
                Assert.Contains(testTreeLabels, l => l.Contains("ShouldGreet", StringComparison.Ordinal));

                // 5. Verify extension OutputChannel ("AwA C# (.NET & Roslyn)") appears in Output panel channels!
                await ui.WaitUntilAsync(
                    host,
                    () => shell.OutputChannels.Any(c => c.Contains("AwA C#", StringComparison.Ordinal)),
                    TimeSpan.FromSeconds(10));
                var csharpOutputChannel = shell.OutputChannels.First(c => c.Contains("AwA C#", StringComparison.Ordinal));
                Assert.NotEmpty(shell.GetOutputLines(csharpOutputChannel));

                // 6. Execute awacode.csharp.organizeUsings & awacode.csharp.generateXmlDoc via the native host -> applies real WorkspaceEdit to Program.cs!
                var programUri = new Uri(Path.GetFullPath(programPath)).AbsoluteUri;
                using var orgArgDoc = JsonDocument.Parse($$"""{"targetUri":{{JsonSerializer.Serialize(programUri)}}}""");
                var orgRes = await ui.PumpWhileWaitingAsync(
                    host,
                    shell.ExecuteCommandAsync("awacode.csharp.organizeUsings", [orgArgDoc.RootElement.Clone()]),
                    TimeSpan.FromSeconds(15));
                Assert.NotNull(orgRes);
                await ui.WaitUntilAsync(
                    host,
                    () => shell.ActiveDocument is { } d &&
                          !d.Text.Contains("using System.Linq;", StringComparison.Ordinal) &&
                          d.Text.Contains("using System;", StringComparison.Ordinal),
                    TimeSpan.FromSeconds(10));

                // Locate current 0-based line of `public class Greeter` and run generateXmlDoc!
                var linesAfterOrganize = shell.ActiveDocument!.Text.Replace("\r\n", "\n").Split('\n');
                int greeterZeroLine = Array.FindIndex(linesAfterOrganize, static l => l.Contains("public class Greeter", StringComparison.Ordinal));
                Assert.True(greeterZeroLine >= 0, "Could not find Greeter class declaration after organizeUsings.");

                using var xmlArgDoc = JsonDocument.Parse(
                    $$"""{"targetUri":{{JsonSerializer.Serialize(programUri)}},"cursorLine":{{greeterZeroLine}}}""");
                var xmlRes = await ui.PumpWhileWaitingAsync(
                    host,
                    shell.ExecuteCommandAsync("awacode.csharp.generateXmlDoc", [xmlArgDoc.RootElement.Clone()]),
                    TimeSpan.FromSeconds(15));
                Assert.NotNull(xmlRes);
                await ui.WaitUntilAsync(
                    host,
                    () => shell.ActiveDocument is { } d && d.Text.Contains("/// <summary>", StringComparison.Ordinal),
                    TimeSpan.FromSeconds(10));

                // 7. Execute awacode.csharp.doctor (non-interactive) -> verifies real .NET SDK + Roslyn LS / csharp-ls detection!
                using var doctorArgDoc = JsonDocument.Parse("""{"nonInteractive":true}""");
                var doctorObj = await ui.PumpWhileWaitingAsync(
                    host,
                    shell.ExecuteCommandAsync("awacode.csharp.doctor", [doctorArgDoc.RootElement.Clone()]),
                    TimeSpan.FromSeconds(20));
                var doctorCmdResult = Assert.IsType<ExtensionCommandResult>(doctorObj);
                var doctorJson = doctorCmdResult.Result;
                Assert.True(doctorJson.GetProperty("ok").GetBoolean());
                var report = doctorJson.GetProperty("report");
                var tooling = report.GetProperty("tooling");
                Assert.True(tooling.GetProperty("dotnet").GetProperty("available").GetBoolean());
                Assert.True(tooling.TryGetProperty("roslyn", out _));
                Assert.True(tooling.TryGetProperty("csharpLs", out _));

                Assert.Empty(host.Diagnostics);
            }
            finally
            {
                host.Dispose();
                await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(15));
            }
        });

    [Fact]
    public Task OfficialCatalogDiscovery_WorkspaceCSharpRecommendationToast_And_VsCodeOpenCommand_WorkEndToEnd() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            // Provide the same registry layout on a clean checkout without a sibling repository.
            var registry = Directory.CreateDirectory(Path.Combine(tempRoot.FullName, "registry"));
            var catalogPath = Path.Combine(registry.FullName, "catalog.json");
            var entries = new[] { "csharp", "typescript", "python" }.Select(language => new
            {
                id = $"awacode.{language}", publisher = "awacode", name = language,
                displayName = language == "csharp" ? "AwA C# (Dev Kit)" : language,
                version = "0.3.0", vsixRelativePath = $"artifacts/{language}.vsix",
                languages = new[] { language }, commandCount = 50, settingCount = 28,
            }).ToArray();
            Directory.CreateDirectory(Path.Combine(tempRoot.FullName, "artifacts"));
            foreach (var entry in entries)
                File.WriteAllBytes(Path.Combine(tempRoot.FullName, entry.vsixRelativePath), []);
            File.WriteAllText(catalogPath, JsonSerializer.Serialize(new { extensions = entries }));

            var snapshot = OfficialExtensionCatalogLoader.TryLoad(catalogPath);
            Assert.Equal(catalogPath, snapshot.CatalogPath);
            var csharpEntry = snapshot.FindById("awacode.csharp");
            Assert.NotNull(csharpEntry);
            Assert.Equal("0.3.0", csharpEntry!.Version);
            Assert.True(csharpEntry.VsixExists);
            Assert.Equal(50, csharpEntry.CommandCount);
            Assert.Equal(28, csharpEntry.SettingCount);

            // 2. Opening a C# workspace (.csproj) when awacode.csharp is NOT installed triggers ONE non-intrusive
            //    bottom-right recommendation toast with [安装] and [暂不],!
            var wsDir = Path.Combine(tempRoot.FullName, "rec-ws");
            var profileDir = Path.Combine(tempRoot.FullName, "rec-profile");
            Directory.CreateDirectory(wsDir);
            Directory.CreateDirectory(profileDir);

            WriteFile(wsDir, "App.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
                </Project>
                """);
            var targetCs = WriteFile(wsDir, "Target.cs", "namespace Demo;\npublic class Target\n{\n    public int Value => 42;\n}\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = new Workbench(new WorkbenchOptions
            {
                DisplayLocaleOverride = "zh-CN",
                InitialPath = wsDir,
                ProfileDirectory = profileDir,
                InitialSidebarView = "extensions",
                DisableExtensionHost = true,
                IsWorkspaceTrusted = true,
                ConfigurationDebounceDelay = TimeSpan.FromMilliseconds(20),
            });

            using var marketClient = new AwA.Code.Core.Extensions.OpenVsxRegistryClient(new EmptyRegistryHandler());
            shell.SetOpenVsxClientForTesting(marketClient);
            host.Mount(shell);
            try
            {
                shell.RefreshOfficialExtensionCatalog(catalogPath);
                await ui.WaitUntilAsync(
                    host,
                    () => shell.ActiveToastNotifications.Any(n => n.Message.Contains("AwA C# (Dev Kit)", StringComparison.Ordinal)),
                    TimeSpan.FromSeconds(10));
                await ui.DrainUiAsync(host, shell);

                var recToast = Assert.Single(
                    shell.ActiveToastNotifications,
                    n => n.Message.Contains("AwA C# (Dev Kit)", StringComparison.Ordinal));
                Assert.Contains(recToast.Actions, a => a.Label == shell.L("extensions.install") && a.IsPrimary);
                Assert.Contains(recToast.Actions, a => a.Label == shell.L("extui.notNow") && !a.IsPrimary);

                // The recommendation is now a toast rather than an Extensions sidebar banner.
                var catalog = shell.OfficialExtensionCatalog;
                Assert.Equal(catalogPath, catalog.CatalogPath);
                Assert.Equal(3, catalog.Extensions.Count);
                Assert.All(catalog.Extensions, e => Assert.True(e.VsixExists));
                Assert.NotNull(catalog.FindById("awacode.csharp"));
                Assert.NotNull(catalog.FindById("awacode.typescript"));
                Assert.NotNull(catalog.FindById("awacode.python"));

                // 3. Built-in `vscode.open` command opens workspace file with VS Code serialized Uri + 0-based selection!
                using var openUriDoc = JsonDocument.Parse(
                    $$"""{"scheme":"file","fsPath":{{JsonSerializer.Serialize(targetCs)}}}""");
                using var openOptsDoc = JsonDocument.Parse(
                    """{"selection":{"start":{"line":3,"character":4},"end":{"line":3,"character":15}}}""");
                var openResult = await ui.PumpWhileWaitingAsync(
                    host,
                    shell.DispatchCommandAsync(
                        "vscode.open",
                        CommandOrigin.Api,
                        args: [openUriDoc.RootElement.Clone(), openOptsDoc.RootElement.Clone()]).AsTask(),
                    TimeSpan.FromSeconds(10));
                Assert.True(openResult.Succeeded, openResult.Message);
                await ui.WaitUntilAsync(
                    host,
                    () => shell.ActiveDocument is { } d && string.Equals(Path.GetFullPath(d.Path), Path.GetFullPath(targetCs), StringComparison.OrdinalIgnoreCase),
                    TimeSpan.FromSeconds(10));
                await ui.DrainUiAsync(host, shell);

                Assert.NotNull(shell.ActiveEditor);
                Assert.Equal(4, shell.ActiveEditor!.GetPosition()!.Value.LineNumber);

                Assert.Empty(host.Diagnostics);
            }
            finally
            {
                host.Dispose();
                await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        });

    [Fact]
    public Task RoslynMetadataGoToDefinition_OpensDecompiledSourceReadOnly_WithMetadataBadges_AndMergesLspCodeLens() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = Path.Combine(tempRoot.FullName, "meta-ws");
            var profileDir = Path.Combine(tempRoot.FullName, "meta-profile");
            var toolsDir = Path.Combine(tempRoot.FullName, "meta-tools");
            Directory.CreateDirectory(wsDir);
            Directory.CreateDirectory(profileDir);
            Directory.CreateDirectory(toolsDir);

            var roslynExe = Path.Combine(toolsDir, "Microsoft.CodeAnalysis.LanguageServer");
            File.WriteAllText(roslynExe, "mock-roslyn-binary", Utf8NoBom);

            var programPath = WriteFile(wsDir, "Program.cs", string.Join('\n',
            [
                "using System;",
                "public static class Program",
                "{",
                "    public static void Main() => Console.WriteLine(string.Empty);",
                "}",
            ]) + "\n");

            // Configure mock Roslyn language server for csharp in profile settings.json.
            WriteFile(profileDir, "settings.json", $$"""
                {
                  "awacode.languageServers": {
                    "mock-roslyn": {
                      "enabled": true,
                      "languages": ["csharp"],
                      "command": {{JsonSerializer.Serialize(roslynExe)}},
                      "args": ["--stdio"],
                      "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}]
                    }
                  }
                }
                """);

            const string metadataUri = "csharp:/metadata/projects/Demo/assemblies/System.Runtime/symbols/System.String.cs";
            var transport = new PipeLspTransport(server =>
            {
                server.OnRequest("textDocument/definition", _ => new JsonObject
                {
                    ["uri"] = metadataUri,
                    ["range"] = new JsonObject
                    {
                        ["start"] = new JsonObject { ["line"] = 2, ["character"] = 24 },
                        ["end"] = new JsonObject { ["line"] = 2, ["character"] = 30 },
                    },
                });
                server.OnRequest("csharp/metadata", _ => new JsonObject
                {
                    ["projectName"] = "Demo",
                    ["assemblyName"] = "System.Runtime",
                    ["symbolName"] = "System.String",
                    ["source"] = "namespace System\n{\n    public sealed class String {}\n}\n",
                });
                server.OnRequest("textDocument/codeLens", _ => new JsonArray
                {
                    new JsonObject
                    {
                        ["range"] = new JsonObject
                        {
                            ["start"] = new JsonObject { ["line"] = 3, ["character"] = 23 },
                            ["end"] = new JsonObject { ["line"] = 3, ["character"] = 27 },
                        },
                        ["command"] = new JsonObject
                        {
                            ["title"] = "Run Main (LSP)",
                            ["command"] = "awacode.csharp.dotnetBuild",
                        },
                    },
                });
            });

            using var host = new ArcTestHost(1360, 840);
            var shell = new Workbench(new WorkbenchOptions
            {
                DisplayLocaleOverride = "zh-CN",
                InitialPath = programPath,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                IsWorkspaceTrusted = true,
                ConfigurationDebounceDelay = TimeSpan.FromMilliseconds(20),
            });
            shell.ConfigureLanguageServicesForTesting(transport: transport);

            host.Mount(shell);
            try
            {
                await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null, TimeSpan.FromSeconds(10));
                var programUri = new Uri(Path.GetFullPath(programPath));
                Assert.True(await ui.PumpWhileWaitingAsync(host, shell.WaitForLanguageServerReadyAsync("mock-roslyn"), TimeSpan.FromSeconds(10)));
                Assert.True(await ui.PumpWhileWaitingAsync(host, shell.WaitForDocumentLanguageBindingAsync(programUri), TimeSpan.FromSeconds(10)));

                // 1. Verify LSP textDocument/codeLens merges cleanly alongside local reference CodeLenses!
                var editor = shell.ActiveEditor!;
                await ui.PumpWhileWaitingAsync(host, editor.RefreshCodeLensesAsync());
                await ui.WaitUntilAsync(
                    host,
                    () => editor.GetVisibleCodeLenses().Any(l => l.Command?.Title == "Run Main (LSP)"),
                    TimeSpan.FromSeconds(10));
                var lenses = editor.GetVisibleCodeLenses();
                Assert.Contains(lenses, static l => l.Command?.Title == "Run Main (LSP)");
                Assert.Contains(lenses, static l => l.Command?.Title is { } t && t.Contains("个引用", StringComparison.Ordinal));

                // 2. Go-to-Definition returning csharp:/metadata/... materializes decompiled source & opens read-only with [from metadata] badges!
                var navigated = await ui.PumpWhileWaitingAsync(
                    host,
                    shell.NavigateToLspDefinitionAsync(programUri, lineNumber: 4, column: 53),
                    TimeSpan.FromSeconds(10));
                Assert.True(navigated);
                await ui.WaitUntilAsync(
                    host,
                    () => shell.ActiveDocument is { } d && shell.IsMetadataFile(d.Path),
                    TimeSpan.FromSeconds(10));
                await ui.DrainUiAsync(host, shell);

                Assert.NotNull(shell.ActiveDocument);
                Assert.True(shell.IsMetadataFile(shell.ActiveDocument!.Path));
                Assert.Contains("// [from metadata]", shell.ActiveDocument.Text);
                Assert.Contains("public sealed class String", shell.ActiveDocument.Text);
                Assert.NotNull(shell.ActiveEditor);
                Assert.True(shell.ActiveEditor!.IsReadOnly || shell.ActiveEditor.Document?.IsReadOnly == true);

                // Verify [from metadata] badge renders on both the tab and breadcrumbs bar!
                var tabBadge = Assert.Single(host.FindAllBySlot("tab-metadata-badge"));
                Assert.Contains("[from metadata]", CollectText(tabBadge));
                var crumbBadge = Assert.Single(host.FindAllBySlot("breadcrumb-metadata-badge"));
                Assert.Contains("[from metadata]", CollectText(crumbBadge));

                Assert.Empty(host.Diagnostics);
            }
            finally
            {
                host.Dispose();
                await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        });

    [Fact]
    public void WindowsPercentEncodedFileUri_NormalizesCleanlyForNavigation()
    {
        Assert.Equal(
            "file:///c:/Users/dev/QuickLook/SettingHelper.cs",
            AwA.Code.Core.Editing.WorkspaceEditTransactionCoordinator.NormalizeFileUriString(
                "file:///c%3A/Users/dev/QuickLook/SettingHelper.cs"));
        Assert.Equal(
            "file:///D:/Work/App.xaml.cs",
            AwA.Code.Core.Editing.WorkspaceEditTransactionCoordinator.NormalizeFileUriString(
                "file:///D%3a/Work/App.xaml.cs"));
        Assert.Equal(
            "file://localhost/c:/Repo/Program.cs",
            AwA.Code.Core.Editing.WorkspaceEditTransactionCoordinator.NormalizeFileUriString(
                "file://localhost/c%3A/Repo/Program.cs"));

        Assert.Equal(
            @"c:\Users\dev\SettingHelper.cs",
            AwA.Code.Core.Editing.WorkspaceEditTransactionCoordinator.NormalizeWindowsDriveLocalPath(
                @"\c:\Users\dev\SettingHelper.cs",
                isWindows: true));
        Assert.Equal(
            @"D:\Work\App.xaml.cs",
            AwA.Code.Core.Editing.WorkspaceEditTransactionCoordinator.NormalizeWindowsDriveLocalPath(
                "/D:/Work/App.xaml.cs",
                isWindows: true));
        Assert.Equal(
            "/Users/dev/Program.cs",
            AwA.Code.Core.Editing.WorkspaceEditTransactionCoordinator.NormalizeWindowsDriveLocalPath(
                "/Users/dev/Program.cs",
                isWindows: false));
    }

    [Fact]
    public Task CtrlClickGoToDefinition_WithActiveLspServer_DeduplicatesAndJumpsDirectly() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = Path.Combine(tempRoot.FullName, "ctrl-click-lsp-ws");
            var profileDir = Path.Combine(tempRoot.FullName, "ctrl-click-lsp-profile");
            var toolsDir = Path.Combine(tempRoot.FullName, "ctrl-click-lsp-tools");
            Directory.CreateDirectory(wsDir);
            Directory.CreateDirectory(profileDir);
            Directory.CreateDirectory(toolsDir);

            var roslynExe = Path.Combine(toolsDir, "Microsoft.CodeAnalysis.LanguageServer");
            File.WriteAllText(roslynExe, "mock-roslyn-binary", Utf8NoBom);

            var helperPath = WriteFile(wsDir, "SettingHelper.cs", string.Join('\n',
            [
                "namespace QuickLook;",
                "public static class SettingHelper",
                "{",
                "    public static string Get(string key) => key;",
                "}",
            ]) + "\n");

            var appPath = WriteFile(wsDir, "App.xaml.cs", string.Join('\n',
            [
                "namespace QuickLook;",
                "public partial class App",
                "{",
                "    static App()",
                "    {",
                "        var mode = SettingHelper.Get(\"ProcessRenderMode\");",
                "    }",
                "}",
            ]) + "\n");

            WriteFile(profileDir, "settings.json", $$"""
                {
                  "awacode.languageServers": {
                    "mock-roslyn": {
                      "enabled": true,
                      "languages": ["csharp"],
                      "command": {{JsonSerializer.Serialize(roslynExe)}},
                      "args": ["--stdio"],
                      "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}]
                    }
                  }
                }
                """);

            var helperUri = new Uri(Path.GetFullPath(helperPath)).AbsoluteUri;
            var transport = new PipeLspTransport(server =>
            {
                server.OnRequest("textDocument/definition", _ => new JsonArray
                {
                    new JsonObject
                    {
                        ["uri"] = helperUri,
                        ["range"] = new JsonObject
                        {
                            ["start"] = new JsonObject { ["line"] = 1, ["character"] = 20 },
                            ["end"] = new JsonObject { ["line"] = 1, ["character"] = 33 },
                        },
                    },
                });
            });

            using var host = new ArcTestHost(1360, 840);
            var shell = new Workbench(new WorkbenchOptions
            {
                DisplayLocaleOverride = "zh-CN",
                InitialPath = appPath,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                IsWorkspaceTrusted = true,
                ConfigurationDebounceDelay = TimeSpan.FromMilliseconds(20),
            });
            shell.ConfigureLanguageServicesForTesting(transport: transport);

            host.Mount(shell);
            try
            {
                await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null, TimeSpan.FromSeconds(10));
                var appUri = new Uri(Path.GetFullPath(appPath));
                Assert.True(await ui.PumpWhileWaitingAsync(host, shell.WaitForLanguageServerReadyAsync("mock-roslyn"), TimeSpan.FromSeconds(10)));
                Assert.True(await ui.PumpWhileWaitingAsync(host, shell.WaitForDocumentLanguageBindingAsync(appUri), TimeSpan.FromSeconds(10)));

                var editor = shell.ActiveEditor!;
                editor.SetPosition(new AwA.Arc.Editor.TextPosition(6, 24)); // Inside `SettingHelper`
                await ui.DrainUiAsync(host, shell);

                // Exercise the exact Ctrl+Click path (`CodeEditor.GoToDefinitionAsync(peek: false)`),
                // where BOTH LspProviders and ArcDefinitionProviderAdapter are registered on the buffer.
                await ui.PumpWhileWaitingAsync(host, editor.GoToDefinitionAsync(peek: false), TimeSpan.FromSeconds(10));
                await ui.WaitUntilAsync(
                    host,
                    () => shell.ActiveDocument is not null &&
                          string.Equals(Path.GetFileName(shell.ActiveDocument.Path), "SettingHelper.cs", StringComparison.OrdinalIgnoreCase),
                    TimeSpan.FromSeconds(10));
                await ui.DrainUiAsync(host, shell);

                Assert.False(shell.IsPeekViewOpenOnUi);
                Assert.Empty(host.FindAllBySlot("code-editor-peek"));
                Assert.Equal(2, shell.ActiveEditor!.GetPosition()!.Value.LineNumber);
                Assert.Empty(host.Diagnostics);
            }
            finally
            {
                host.Dispose();
                await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        });

    [Fact]
    public Task RoslynLsp_MultiProjectSlnxWorkspace_SendsSolutionOpenAfterInitializedAndSharesSolutionRoot() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = Path.Combine(tempRoot.FullName, "roslyn-slnx-ws");
            var profileDir = Path.Combine(tempRoot.FullName, "roslyn-slnx-profile");
            var toolsDir = Path.Combine(tempRoot.FullName, "roslyn-slnx-tools");
            Directory.CreateDirectory(wsDir);
            Directory.CreateDirectory(profileDir);
            Directory.CreateDirectory(toolsDir);

            var roslynExe = Path.Combine(toolsDir, "Microsoft.CodeAnalysis.LanguageServer");
            File.WriteAllText(roslynExe, "mock-roslyn-binary", Utf8NoBom);

            var slnxPath = WriteFile(wsDir, "QuickLook.slnx", """
                <Solution>
                  <Project Path="QuickLook/QuickLook.csproj" />
                  <Project Path="QuickLook.Plugin.Extra/QuickLook.Plugin.Extra.csproj" />
                </Solution>
                """);
            WriteFile(wsDir, "QuickLook/QuickLook.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>");
            WriteFile(wsDir, "QuickLook.Plugin.Extra/QuickLook.Plugin.Extra.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>");
            WriteFile(wsDir, "QuickLook.Plugin.Extra/Extra.cs", "namespace Extra; public class Plugin {}");

            var helperPath = WriteFile(wsDir, "QuickLook/Helpers/SettingHelper.cs", string.Join('\n',
            [
                "namespace QuickLook;",
                "public static class SettingHelper",
                "{",
                "    public static bool IsPortableVersion() => true;",
                "}",
            ]) + "\n");

            var appPath = WriteFile(wsDir, "QuickLook/App.xaml.cs", string.Join('\n',
            [
                "namespace QuickLook;",
                "public partial class App",
                "{",
                "    public static readonly bool IsPortable = SettingHelper.IsPortableVersion();",
                "}",
            ]) + "\n");

            WriteFile(profileDir, "settings.json", $$"""
                {
                  "awacode.languageServers": {
                    "roslyn": {
                      "enabled": true,
                      "languages": ["csharp"],
                      "command": {{JsonSerializer.Serialize(roslynExe)}},
                      "args": ["--stdio"],
                      "rootMarkers": ["*.slnx", "*.sln", "*.csproj", "global.json"],
                      "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}]
                    }
                  }
                }
                """);

            var expectedSlnxUri = new Uri(LanguageServerConfigParser.NormalizePathWithRealTarget(slnxPath)).AbsoluteUri;
            var helperUri = new Uri(Path.GetFullPath(helperPath)).AbsoluteUri;
            var startedWorkingDirs = new ConcurrentQueue<string>();
            var receivedOrder = new ConcurrentQueue<string>();
            var solutionOpenTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

            var transport = new PipeLspTransport(
                configure: server =>
                {
                    server.OnNotification("initialized", _ => receivedOrder.Enqueue("initialized"));
                    server.OnNotification("solution/open", p =>
                    {
                        receivedOrder.Enqueue("solution/open");
                        if (p.ValueKind == JsonValueKind.Object &&
                            p.TryGetProperty("solution", out var sol) &&
                            sol.ValueKind == JsonValueKind.String)
                        {
                            solutionOpenTcs.TrySetResult(sol.GetString()!);
                        }
                    });
                    server.OnNotification("textDocument/didOpen", _ => receivedOrder.Enqueue("textDocument/didOpen"));
                    server.OnRequest("textDocument/codeLens", _ => new JsonArray
                    {
                        new JsonObject
                        {
                            ["range"] = new JsonObject
                            {
                                ["start"] = new JsonObject { ["line"] = 3, ["character"] = 32 },
                                ["end"] = new JsonObject { ["line"] = 3, ["character"] = 42 },
                            },
                            ["command"] = new JsonObject
                            {
                                ["title"] = "3 个引用",
                                ["command"] = "roslyn.client.peekReferences",
                            },
                        },
                    });
                    server.OnRequest("textDocument/definition", _ =>
                    {
                        if (!solutionOpenTcs.Task.IsCompletedSuccessfully)
                            return new JsonArray();
                        return new JsonArray
                        {
                            new JsonObject
                            {
                                ["uri"] = helperUri,
                                ["range"] = new JsonObject
                                {
                                    ["start"] = new JsonObject { ["line"] = 3, ["character"] = 23 },
                                    ["end"] = new JsonObject { ["line"] = 3, ["character"] = 40 },
                                },
                            },
                        };
                    });
                },
                onStart: wd => startedWorkingDirs.Enqueue(wd));

            using var host = new ArcTestHost(1360, 840);
            var shell = new Workbench(new WorkbenchOptions
            {
                DisplayLocaleOverride = "zh-CN",
                InitialPath = wsDir,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                IsWorkspaceTrusted = true,
                ConfigurationDebounceDelay = TimeSpan.FromMilliseconds(20),
            });
            shell.ConfigureLanguageServicesForTesting(transport: transport);

            host.Mount(shell);
            try
            {
                await ui.DrainUiAsync(host, shell);
                shell.OpenDocumentCore(appPath);
                await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null, TimeSpan.FromSeconds(10));
                await ui.DrainUiAsync(host, shell);

                var appUri = new Uri(Path.GetFullPath(appPath));
                Assert.True(await ui.PumpWhileWaitingAsync(host, shell.WaitForLanguageServerReadyAsync("roslyn"), TimeSpan.FromSeconds(10)));
                Assert.True(await ui.PumpWhileWaitingAsync(host, shell.WaitForDocumentLanguageBindingAsync(appUri), TimeSpan.FromSeconds(10)));

                var openedSolutionUri = await ui.PumpWhileWaitingAsync(host, solutionOpenTcs.Task, TimeSpan.FromSeconds(5));
                Assert.Equal(expectedSlnxUri, openedSolutionUri, ignoreCase: !OperatingSystem.IsLinux());

                // Roslyn root must be the solution directory (wsDir), not the inner QuickLook/ csproj directory.
                Assert.True(startedWorkingDirs.TryDequeue(out var startedRoot));
                Assert.Equal(
                    LanguageServerConfigParser.NormalizePathWithRealTarget(wsDir),
                    LanguageServerConfigParser.NormalizePathWithRealTarget(startedRoot),
                    ignoreCase: !OperatingSystem.IsLinux());

                // Verify strict ordering: initialized arrives before solution/open.
                var order = receivedOrder.ToArray();
                int idxInitialized = Array.IndexOf(order, "initialized");
                int idxSolutionOpen = Array.IndexOf(order, "solution/open");
                Assert.True(idxInitialized >= 0 && idxSolutionOpen > idxInitialized,
                    $"Expected initialized before solution/open, got: [{string.Join(", ", order)}]");

                // Active LSP with codeLensProvider must cause WorkspaceReferenceCodeLensProvider to yield
                // so reference CodeLenses appear ONCE ("3 个引用"), never twice ("3 个引用 | 3 个引用").
                Assert.True(shell.HasActiveLspCodeLensForDocument(appUri));
                var editor = shell.ActiveEditor!;
                await ui.PumpWhileWaitingAsync(host, editor.RefreshCodeLensesAsync());
                await ui.WaitUntilAsync(
                    host,
                    () => editor.GetVisibleCodeLenses().Any(l => l.Command?.Title == "3 个引用"),
                    TimeSpan.FromSeconds(10));
                var refLensesOnLine4 = editor.GetVisibleCodeLenses()
                    .Where(l => l.Range.StartLineNumber == 4)
                    .ToArray();
                Assert.Single(refLensesOnLine4);
                Assert.Equal("3 个引用", refLensesOnLine4[0].Command?.Title);

                // Go to definition on SettingHelper.IsPortableVersion() works without SettingHelper.cs being open.
                editor.SetPosition(new AwA.Arc.Editor.TextPosition(4, 62));
                await ui.DrainUiAsync(host, shell);

                await ui.PumpWhileWaitingAsync(host, editor.GoToDefinitionAsync(peek: false), TimeSpan.FromSeconds(10));
                await ui.WaitUntilAsync(
                    host,
                    () => shell.ActiveDocument is not null &&
                          string.Equals(Path.GetFileName(shell.ActiveDocument.Path), "SettingHelper.cs", StringComparison.OrdinalIgnoreCase),
                    TimeSpan.FromSeconds(10));

                Assert.Equal(4, shell.ActiveEditor!.GetPosition()!.Value.LineNumber);
                Assert.Empty(host.Diagnostics);
            }
            finally
            {
                host.Dispose();
                await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        });

    [Fact]
    public Task RoslynLsp_StandaloneCsprojWorkspaceWithoutSolution_SendsProjectOpen() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = Path.Combine(tempRoot.FullName, "roslyn-csproj-ws");
            var profileDir = Path.Combine(tempRoot.FullName, "roslyn-csproj-profile");
            var toolsDir = Path.Combine(tempRoot.FullName, "roslyn-csproj-tools");
            Directory.CreateDirectory(wsDir);
            Directory.CreateDirectory(profileDir);
            Directory.CreateDirectory(toolsDir);

            var roslynExe = Path.Combine(toolsDir, "Microsoft.CodeAnalysis.LanguageServer");
            File.WriteAllText(roslynExe, "mock-roslyn-binary", Utf8NoBom);

            var csprojPath = WriteFile(wsDir, "App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>");
            var programPath = WriteFile(wsDir, "App/Program.cs", "namespace App; public class Program { static void Main() {} }\n");

            WriteFile(profileDir, "settings.json", $$"""
                {
                  "awacode.languageServers": {
                    "roslyn": {
                      "enabled": true,
                      "languages": ["csharp"],
                      "command": {{JsonSerializer.Serialize(roslynExe)}},
                      "args": ["--stdio"],
                      "rootMarkers": ["*.slnx", "*.sln", "*.csproj", "global.json"],
                      "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}]
                    }
                  }
                }
                """);

            var expectedProjUri = new Uri(LanguageServerConfigParser.NormalizePathWithRealTarget(csprojPath)).AbsoluteUri;
            var projectOpenTcs = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);

            var transport = new PipeLspTransport(server =>
            {
                server.OnNotification("project/open", p =>
                {
                    if (p.ValueKind == JsonValueKind.Object &&
                        p.TryGetProperty("projects", out var projs) &&
                        projs.ValueKind == JsonValueKind.Array)
                    {
                        var list = new List<string>();
                        foreach (var el in projs.EnumerateArray())
                        {
                            if (el.ValueKind == JsonValueKind.String && el.GetString() is { } s)
                                list.Add(s);
                        }
                        projectOpenTcs.TrySetResult([.. list]);
                    }
                });
            });

            using var host = new ArcTestHost(1360, 840);
            var shell = new Workbench(new WorkbenchOptions
            {
                DisplayLocaleOverride = "zh-CN",
                InitialPath = wsDir,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                IsWorkspaceTrusted = true,
                ConfigurationDebounceDelay = TimeSpan.FromMilliseconds(20),
            });
            shell.ConfigureLanguageServicesForTesting(transport: transport);

            host.Mount(shell);
            try
            {
                await ui.DrainUiAsync(host, shell);
                shell.OpenDocumentCore(programPath);
                await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null, TimeSpan.FromSeconds(10));
                await ui.DrainUiAsync(host, shell);

                var progUri = new Uri(Path.GetFullPath(programPath));
                Assert.True(await ui.PumpWhileWaitingAsync(host, shell.WaitForLanguageServerReadyAsync("roslyn"), TimeSpan.FromSeconds(10)));
                Assert.True(await ui.PumpWhileWaitingAsync(host, shell.WaitForDocumentLanguageBindingAsync(progUri), TimeSpan.FromSeconds(10)));

                var openedProjects = await ui.PumpWhileWaitingAsync(host, projectOpenTcs.Task, TimeSpan.FromSeconds(5));
                Assert.Contains(openedProjects, uri =>
                    string.Equals(uri, expectedProjUri, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                host.Dispose();
                await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        });

    [Fact]
    public void LocalFallbackNavigation_LargeMultiProjectWorkspace_FindsUnopenedSameProjectTargetWithoutOpeningFile()
    {
        var wsDir = Path.Combine(tempRoot.FullName, "large-multi-proj-fallback");
        Directory.CreateDirectory(wsDir);

        // Create 260 dummy C# files across 26 sibling plugin directories that sort before QuickLook/,
        // exceeding the old 200-file root DFS cap that hid QuickLook/Helpers/SettingHelper.cs until manually opened.
        for (int p = 0; p < 26; p++)
        {
            for (int f = 0; f < 10; f++)
            {
                WriteFile(wsDir, $"AAA_Plugin_{p:D2}/File_{f:D2}.cs", $"namespace Plugin{p:D2}; public class Dummy{f:D2} {{ }}\n");
            }
        }

        WriteFile(wsDir, "QuickLook/QuickLook.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var helperPath = WriteFile(wsDir, "QuickLook/Helpers/SettingHelper.cs", string.Join('\n',
        [
            "namespace QuickLook;",
            "public static class SettingHelper",
            "{",
            "    /// <summary>Checks whether portable mode is enabled.</summary>",
            "    public static bool IsPortableVersion() => true;",
            "}",
        ]) + "\n");

        var appText = string.Join('\n',
        [
            "namespace QuickLook;",
            "public partial class App",
            "{",
            "    public static readonly bool IsPortable = SettingHelper.IsPortableVersion();",
            "}",
        ]) + "\n";
        var appPath = WriteFile(wsDir, "QuickLook/App.xaml.cs", appText);
        var appUri = new Uri(Path.GetFullPath(appPath));
        var helperUri = new Uri(Path.GetFullPath(helperPath));

        int colStart = appText.Split('\n')[3].IndexOf("IsPortableVersion", StringComparison.Ordinal) + 1;
        var originRange = new AwA.Arc.Editor.TextRange(4, colStart, 4, colStart + "IsPortableVersion".Length);

        var defs = WorkspaceSymbolNavigationAnalyzer.FindDefinitions(
            "IsPortableVersion",
            originRange,
            new AwA.Arc.Editor.TextPosition(4, colStart + 2),
            appText,
            appUri,
            "csharp",
            wsDir,
            openDocs: null,
            preferHeadersFirst: false,
            CancellationToken.None);

        var singleDef = Assert.Single(defs);
        Assert.Equal(
            LanguageServerConfigParser.NormalizePathWithRealTarget(helperPath),
            LanguageServerConfigParser.NormalizePathWithRealTarget(singleDef.TargetUri.LocalPath),
            ignoreCase: !OperatingSystem.IsLinux());
        Assert.Equal(5, singleDef.TargetSelectionRange.StartLineNumber);

        var hover = WorkspaceSymbolNavigationAnalyzer.BuildLocalHover(
            "IsPortableVersion",
            originRange,
            appText,
            appUri,
            "csharp",
            wsDir,
            openDocs: null,
            CancellationToken.None);

        Assert.NotNull(hover);
        Assert.Contains("IsPortableVersion", hover!.Markdown, StringComparison.Ordinal);
        Assert.Contains("SettingHelper.cs:5", hover.Markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WorkspaceReferenceCodeLensProvider_YieldsWhenActiveLspCodeLensHandlesDocument()
    {
        var wsDir = Path.Combine(tempRoot.FullName, "codelens-yield-ws");
        Directory.CreateDirectory(wsDir);
        var filePath = WriteFile(wsDir, "Sample.cs", "public class Sample { public void Run() {} }\n");
        var docUri = new Uri(Path.GetFullPath(filePath));
        using var doc = new EditorDocument(docUri, "public class Sample { public void Run() {} }\n", "csharp");

        int contextCalls = 0;
        int lspFetchCalls = 0;
        bool activeLspCodeLens = true;
        IReadOnlyList<LspCodeLens> returnedLspLenses =
        [
            new LspCodeLens(
                new LspRange(new LspPosition(0, 13), new LspPosition(0, 19)),
                new LspCommand("2 个引用", "roslyn.client.peekReferences", null),
                null),
        ];

        var provider = new WorkspaceReferenceCodeLensProvider(
            contextProvider: () =>
            {
                Interlocked.Increment(ref contextCalls);
                return (wsDir, null);
            },
            lspCodeLensFetcher: (_, _) =>
            {
                Interlocked.Increment(ref lspFetchCalls);
                return Task.FromResult(returnedLspLenses);
            },
            shouldYieldToActiveLspCodeLens: _ => activeLspCodeLens);

        // 1. When AwA.Arc's native LSP CodeLens provider is active AND LSP already returns reference lenses,
        //    WorkspaceReferenceCodeLensProvider yields [] (no duplicate "2 个引用 | 2 个引用").
        var yielded = await provider.ProvideCodeLensesAsync(doc, CancellationToken.None);
        Assert.NotNull(yielded);
        Assert.Empty(yielded!);
        Assert.Equal(1, Volatile.Read(ref lspFetchCalls));
        Assert.Equal(0, Volatile.Read(ref contextCalls));

        // 2. When AwA.Arc's native LSP CodeLens provider is active but LSP only returns non-reference action lenses,
        //    WorkspaceReferenceCodeLensProvider omits the LSP lens (avoiding duplicates) and supplies local reference counts.
        returnedLspLenses =
        [
            new LspCodeLens(
                new LspRange(new LspPosition(0, 13), new LspPosition(0, 19)),
                new LspCommand("Run Sample (LSP)", "awacode.csharp.dotnetBuild", null),
                null),
        ];
        var mergedLocalOnly = await provider.ProvideCodeLensesAsync(doc, CancellationToken.None);
        Assert.NotNull(mergedLocalOnly);
        Assert.DoesNotContain(mergedLocalOnly!, l => l.Command?.Title == "Run Sample (LSP)");
        Assert.Contains(mergedLocalOnly!, l => l.Command?.Title is { } t && t.Contains("reference", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, Volatile.Read(ref contextCalls));

        // 3. When LSP CodeLens is inactive, local fallback resumes cleanly.
        activeLspCodeLens = false;
        returnedLspLenses = [];
        var fallback = await provider.ProvideCodeLensesAsync(doc, CancellationToken.None);
        Assert.NotNull(fallback);
        Assert.NotEmpty(fallback!);
        Assert.Equal(2, Volatile.Read(ref contextCalls));
    }

    private sealed class RealRoslynFactAttribute : FactAttribute
    {
        public RealRoslynFactAttribute()
        {
            if (FindLocalRoslynLanguageServer() is null)
                Skip = "No local Microsoft.CodeAnalysis.LanguageServer binary installed.";
        }
    }

    private static string? FindLocalRoslynLanguageServer()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
            return null;

        var exeName = OperatingSystem.IsWindows()
            ? "Microsoft.CodeAnalysis.LanguageServer.exe"
            : "Microsoft.CodeAnalysis.LanguageServer";

        foreach (var parent in new[]
        {
            Path.Combine(home, ".vscode", "extensions"),
            Path.Combine(home, ".cursor", "extensions"),
            Path.Combine(home, ".windsurf", "extensions"),
        })
        {
            if (!Directory.Exists(parent))
                continue;

            try
            {
                foreach (var dir in Directory.EnumerateDirectories(parent, "ms-dotnettools.csharp-*")
                    .OrderByDescending(static d => d, StringComparer.OrdinalIgnoreCase))
                {
                    var candidate = Path.Combine(dir, ".roslyn", exeName);
                    if (File.Exists(candidate))
                        return candidate;
                }
            }
            catch
            {
            }
        }

        return null;
    }

    [RealRoslynFact]
    public Task RealRoslynLsp_MultiProjectSlnx_JumpsToUnopenedProjectFileAndDeduplicatesCodeLens() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var roslynExe = FindLocalRoslynLanguageServer();
            Assert.NotNull(roslynExe);

            var wsDir = LanguageServerConfigParser.NormalizePathWithRealTarget(
                Directory.CreateDirectory(Path.Combine(tempRoot.FullName, "real-roslyn-slnx-ws")).FullName);
            var profileDir = LanguageServerConfigParser.NormalizePathWithRealTarget(
                Directory.CreateDirectory(Path.Combine(tempRoot.FullName, "real-roslyn-slnx-profile")).FullName);

            var slnxPath = WriteFile(wsDir, "QuickLook.slnx", """
                <Solution>
                  <Project Path="QuickLook.Core/QuickLook.Core.csproj" />
                  <Project Path="QuickLook/QuickLook.csproj" />
                </Solution>
                """);

            WriteFile(wsDir, "QuickLook.Core/QuickLook.Core.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net11.0</TargetFramework>
                    <Nullable>enable</Nullable>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                </Project>
                """);

            var helperPath = WriteFile(wsDir, "QuickLook.Core/Helpers/SettingHelper.cs", string.Join('\n',
            [
                "namespace QuickLook.Core.Helpers;",
                "public static class SettingHelper",
                "{",
                "    /// <summary>Returns whether portable mode is active.</summary>",
                "    public static bool IsPortableVersion() => true;",
                "}",
            ]) + "\n");

            WriteFile(wsDir, "QuickLook/QuickLook.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net11.0</TargetFramework>
                    <Nullable>enable</Nullable>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="../QuickLook.Core/QuickLook.Core.csproj" />
                  </ItemGroup>
                </Project>
                """);

            var appPath = WriteFile(wsDir, "QuickLook/App.xaml.cs", string.Join('\n',
            [
                "using QuickLook.Core.Helpers;",
                "namespace QuickLook;",
                "public partial class App",
                "{",
                "    public static readonly bool IsPortable = SettingHelper.IsPortableVersion();",
                "}",
            ]) + "\n");

            // Pre-restore the temp solution (mirroring a normal developer workspace) so Roslyn loads immediately
            // without spending 25s running implicit dotnet restore sequentially across both projects.
            using (var restoreProc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "dotnet",
                Arguments = $"restore \"{slnxPath}\" --nologo -v q",
                WorkingDirectory = wsDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            })!)
            {
                await restoreProc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                Assert.Equal(0, restoreProc.ExitCode);
            }

            WriteFile(profileDir, "settings.json", $$"""
                {
                  "awacode.languageServers": {
                    "roslyn": {
                      "enabled": true,
                      "languages": ["csharp"],
                      "command": {{JsonSerializer.Serialize(roslynExe)}},
                      "args": ["--stdio"],
                      "rootMarkers": ["*.slnx", "*.sln", "*.csproj", "global.json"],
                      "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}]
                    }
                  }
                }
                """);

            using var host = new ArcTestHost(1360, 840);
            var shell = new Workbench(new WorkbenchOptions
            {
                DisplayLocaleOverride = "zh-CN",
                InitialPath = wsDir,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                IsWorkspaceTrusted = true,
                ConfigurationDebounceDelay = TimeSpan.FromMilliseconds(20),
            });

            host.Mount(shell);
            try
            {
                await ui.DrainUiAsync(host, shell);
                shell.OpenDocumentCore(appPath);
                await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null, TimeSpan.FromSeconds(10));
                await ui.DrainUiAsync(host, shell);

                var appUri = new Uri(Path.GetFullPath(appPath));
                Assert.True(await ui.PumpWhileWaitingAsync(host, shell.WaitForLanguageServerReadyAsync("roslyn"), TimeSpan.FromSeconds(20)));
                Assert.True(await ui.PumpWhileWaitingAsync(host, shell.WaitForDocumentLanguageBindingAsync(appUri), TimeSpan.FromSeconds(20)));

                // Wait for real Roslyn to finish loading QuickLook.slnx & resolving SettingHelper.IsPortableVersion() via LSP
                // (without SettingHelper.cs ever being opened!).
                IReadOnlyList<LanguageClientLocation> lspDefs = [];
                var deadline = Environment.TickCount64 + 30_000;
                while (Environment.TickCount64 < deadline)
                {
                    lspDefs = await ui.PumpWhileWaitingAsync(
                        host,
                        shell.RequestLspDefinitionAsync(appUri, lineNumber: 5, column: 64),
                        TimeSpan.FromSeconds(10));
                    if (lspDefs.Count > 0)
                        break;
                    await Task.Delay(300);
                }

                Assert.NotEmpty(lspDefs);
                Assert.Equal(
                    LanguageServerConfigParser.NormalizePathWithRealTarget(helperPath),
                    LanguageServerConfigParser.NormalizePathWithRealTarget(AwA.Code.Core.Editing.WorkspaceEditTransactionCoordinator.GetNormalizedLocalPath(lspDefs[0].TargetUri)),
                    ignoreCase: !OperatingSystem.IsLinux());

                // Verify live GoToDefinitionAsync (Ctrl+Click path) jumps across projects to the unopened SettingHelper.cs!
                var editor = shell.ActiveEditor!;
                editor.SetPosition(new AwA.Arc.Editor.TextPosition(5, 64));
                await ui.DrainUiAsync(host, shell);

                await ui.PumpWhileWaitingAsync(host, editor.GoToDefinitionAsync(peek: false), TimeSpan.FromSeconds(10));
                await ui.WaitUntilAsync(
                    host,
                    () => shell.ActiveDocument is not null &&
                          string.Equals(Path.GetFileName(shell.ActiveDocument.Path), "SettingHelper.cs", StringComparison.OrdinalIgnoreCase),
                    TimeSpan.FromSeconds(10));
                await ui.DrainUiAsync(host, shell);

                Assert.Equal(5, shell.ActiveEditor!.GetPosition()!.Value.LineNumber);
                Assert.False(shell.IsPeekViewOpenOnUi);
                Assert.Empty(host.Diagnostics);
            }
            finally
            {
                host.Dispose();
                await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(15));
            }
        });

    // ---- Helpers ----

    private static async Task CollectTreeLabelsRecursiveAsync(
        UiTestContext ui,
        ArcTestHost host,
        Workbench shell,
        string treeViewId,
        string? parentHandle,
        int depth,
        List<string> labels)
    {
        if (depth > 5)
            return;
        var items = await ui.PumpWhileWaitingAsync(
            host,
            shell.GetExtensionTreeViewChildrenAsync(treeViewId, parentHandle),
            TimeSpan.FromSeconds(15));
        for (int i = 0; i < items.Count; i++)
        {
            labels.Add(items[i].Label);
            if (items[i].CollapsibleState != 0)
                await CollectTreeLabelsRecursiveAsync(ui, host, shell, treeViewId, items[i].Handle, depth + 1, labels);
        }
    }

    private static string WriteFile(string root, string relativePath, string content)
    {
        var full = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, Utf8NoBom);
        return full;
    }

    private static string CollectText(Element root)
    {
        var sb = new StringBuilder();
        Walk(root, sb);
        return sb.ToString();

        static void Walk(Element el, StringBuilder acc)
        {
            if (el is TextElement t && !string.IsNullOrEmpty(t.Content))
                acc.Append(t.Content);
            foreach (var child in el.Children)
                Walk(child, acc);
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
            Name = "AwaCSharpE2EUiThread",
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

        public async Task PumpWhileWaitingAsync(ArcTestHost host, Task task, TimeSpan? timeout = null)
        {
            activeHost = host;
            await task.WaitAsync(timeout ?? TimeSpan.FromSeconds(15));
            await YieldOnUiAsync();
            host.Frame();
        }

        public async Task<T> PumpWhileWaitingAsync<T>(ArcTestHost host, Task<T> task, TimeSpan? timeout = null)
        {
            activeHost = host;
            var result = await task.WaitAsync(timeout ?? TimeSpan.FromSeconds(15));
            await YieldOnUiAsync();
            host.Frame();
            return result;
        }

        public async Task WaitUntilAsync(ArcTestHost host, Func<bool> condition, TimeSpan? timeout = null)
        {
            activeHost = host;
            var deadline = Environment.TickCount64 + (long)(timeout ?? TimeSpan.FromSeconds(10)).TotalMilliseconds;
            while (Environment.TickCount64 < deadline)
            {
                await YieldOnUiAsync();
                host.Frame();
                if (condition())
                    return;
                await Task.Delay(20);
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

    // ---- Lightweight in-process Pipe LSP server for Roslyn metadata & CodeLens merge test ----

    private sealed class PipeLspTransport(Action<PipeLspServer> configure, Action<string>? onStart = null) : ILanguageServerTransport
    {
        public Task<LanguageServerTransportConnection> StartAsync(
            LanguageServerDefinition definition,
            string workingDirectory,
            CancellationToken cancellation = default)
        {
            onStart?.Invoke(workingDirectory);
            var server = new PipeLspServer();
            configure(server);
            server.StartBackgroundLoop();

            var conn = new LanguageServerTransportConnection(
                input: server.ClientInputStream,
                output: server.ClientOutputStream,
                processId: 4242,
                disposeAsync: server.DisposeAsync);
            return Task.FromResult(conn);
        }
    }

    private sealed class PipeLspServer : IAsyncDisposable
    {
        private readonly Pipe clientToServer = new();
        private readonly Pipe serverToClient = new();
        private readonly Stream clientInput;
        private readonly Stream clientOutput;
        private readonly Stream serverInput;
        private readonly Stream serverOutput;
        private readonly ConcurrentDictionary<string, Func<JsonElement, JsonNode?>> requestHandlers = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, Action<JsonElement>> notificationHandlers = new(StringComparer.Ordinal);
        private readonly CancellationTokenSource cts = new();
        private readonly Lock writeLock = new();
        private Task? readLoop;

        public PipeLspServer()
        {
            clientInput = serverToClient.Reader.AsStream();
            clientOutput = clientToServer.Writer.AsStream();
            serverInput = clientToServer.Reader.AsStream();
            serverOutput = serverToClient.Writer.AsStream();
        }

        public Stream ClientInputStream => clientInput;
        public Stream ClientOutputStream => clientOutput;

        public void OnRequest(string method, Func<JsonElement, JsonNode?> handler) =>
            requestHandlers[method] = handler;

        public void OnNotification(string method, Action<JsonElement> handler) =>
            notificationHandlers[method] = handler;

        public void StartBackgroundLoop() =>
            readLoop ??= Task.Run(() => ReadLoopAsync(cts.Token));

        private async Task ReadLoopAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var body = await ReadFrameAsync(serverInput, ct).ConfigureAwait(false);
                    if (body is null)
                        break;

                    using var doc = JsonDocument.Parse(body);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("method", out var methodProp) || methodProp.ValueKind != JsonValueKind.String)
                        continue;

                    var method = methodProp.GetString()!;
                    var hasId = root.TryGetProperty("id", out var idEl);
                    var idClone = hasId ? idEl.Clone() : default;
                    var paramsClone = root.TryGetProperty("params", out var paramsEl) ? paramsEl.Clone() : default;

                    HandleMessage(method, hasId, idClone, paramsClone);
                }
            }
            catch
            {
            }
        }

        private void HandleMessage(string method, bool hasId, JsonElement id, JsonElement parameters)
        {
            if (method == "initialize")
            {
                SendResult(id, new JsonObject
                {
                    ["serverInfo"] = new JsonObject { ["name"] = "mock-roslyn", ["version"] = "1.0.0" },
                    ["capabilities"] = new JsonObject
                    {
                        ["textDocumentSync"] = new JsonObject
                        {
                            ["openClose"] = true,
                            ["change"] = 2,
                        },
                        ["definitionProvider"] = true,
                        ["codeLensProvider"] = new JsonObject { ["resolveProvider"] = false },
                    },
                });
                return;
            }

            if (method == "shutdown")
            {
                SendResult(id, null);
                return;
            }

            if (!hasId)
            {
                if (notificationHandlers.TryGetValue(method, out var notifHandler))
                    notifHandler(parameters);
                return;
            }

            if (requestHandlers.TryGetValue(method, out var handler))
                SendResult(id, handler(parameters));
            else
                SendResult(id, null);
        }

        private void SendResult(JsonElement id, JsonNode? result)
        {
            var payload = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = JsonNode.Parse(id.GetRawText()),
                ["result"] = result,
            };
            var jsonBytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
            var headerBytes = Encoding.ASCII.GetBytes($"Content-Length: {jsonBytes.Length}\r\n\r\n");

            lock (writeLock)
            {
                serverOutput.Write(headerBytes, 0, headerBytes.Length);
                serverOutput.Write(jsonBytes, 0, jsonBytes.Length);
                serverOutput.Flush();
            }
        }

        private static async Task<string?> ReadFrameAsync(Stream stream, CancellationToken ct)
        {
            var headerBuf = new List<byte>(128);
            var single = new byte[1];
            while (true)
            {
                int read = await stream.ReadAsync(single, ct).ConfigureAwait(false);
                if (read == 0)
                    return null;
                headerBuf.Add(single[0]);
                int n = headerBuf.Count;
                if (n >= 4 &&
                    headerBuf[n - 4] == '\r' && headerBuf[n - 3] == '\n' &&
                    headerBuf[n - 2] == '\r' && headerBuf[n - 1] == '\n')
                {
                    break;
                }
            }

            var headerText = Encoding.ASCII.GetString(headerBuf.ToArray());
            int contentLength = 0;
            foreach (var line in headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                {
                    _ = int.TryParse(line["Content-Length:".Length..].Trim(), out contentLength);
                }
            }

            if (contentLength <= 0)
                return null;

            var body = new byte[contentLength];
            int offset = 0;
            while (offset < contentLength)
            {
                int read = await stream.ReadAsync(body.AsMemory(offset, contentLength - offset), ct).ConfigureAwait(false);
                if (read == 0)
                    return null;
                offset += read;
            }
            return Encoding.UTF8.GetString(body);
        }

        public async ValueTask DisposeAsync()
        {
            try { cts.Cancel(); } catch { }
            try { clientToServer.Writer.Complete(); } catch { }
            try { serverToClient.Writer.Complete(); } catch { }
            if (readLoop is not null)
            {
                try { await readLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
                catch { }
            }
            cts.Dispose();
        }
    }
}

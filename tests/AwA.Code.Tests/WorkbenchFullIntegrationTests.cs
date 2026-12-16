using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwA.Arc;
using AwA.Arc.Editor.Lsp;
using AwA.Arc.Tests;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Git;
using AwA.Code.Core.LanguageServices;
using AwA.Code.Core.Layout;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class WorkbenchFullIntegrationTests : IDisposable
{
    private readonly List<DirectoryInfo> tempDirectories = [];

    private DirectoryInfo CreateTempDirectory(string prefix)
    {
        var dir = Directory.CreateTempSubdirectory(prefix);
        tempDirectories.Add(dir);
        return dir;
    }

    private static string WriteFile(string root, string relativePath, string content)
    {
        var fullPath = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        var parent = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);
        File.WriteAllText(fullPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return Path.GetFullPath(fullPath);
    }

    private static Uri CanonicalUri(string path) =>
        WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(Path.GetFullPath(path)));

    private string InitTempGitRepo(string branchName)
    {
        var dir = CreateTempDirectory("awacode-full-git-");
        RunGitRaw(dir.FullName, "init", "-b", branchName);
        RunGitRaw(dir.FullName, "config", "user.name", "AwA Integration");
        RunGitRaw(dir.FullName, "config", "user.email", "integration@awacode.local");
        RunGitRaw(dir.FullName, "config", "commit.gpgsign", "false");
        RunGitRaw(dir.FullName, "config", "tag.gpgsign", "false");
        return dir.FullName;
    }

    private static string RunGitRaw(string workingDirectory, params string[] args)
    {
        var gitPath = GitRepositoryService.DiscoverGitExecutable();
        Assert.False(string.IsNullOrWhiteSpace(gitPath), "Platform git executable must be installed.");

        var psi = new ProcessStartInfo
        {
            FileName = gitPath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(workingDirectory);
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        psi.Environment.Remove("GIT_DIR");
        psi.Environment.Remove("GIT_WORK_TREE");
        psi.Environment.Remove("GIT_INDEX_FILE");
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["LC_MESSAGES"] = "C";

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git.");
        proc.StandardInput.Close();
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        proc.WaitForExit();
        var stdout = stdoutTask.GetAwaiter().GetResult();
        var stderr = stderrTask.GetAwaiter().GetResult();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed ({proc.ExitCode}): {stderr}\n{stdout}");
        return stdout;
    }

    private void WriteUserLspConfig(string profileDir, string serverId, string[] languages, params string[] allowedRoots)
    {
        var fakeBinDir = Path.Combine(profileDir, "fake-bins");
        Directory.CreateDirectory(fakeBinDir);
        var fakeBin = Path.Combine(fakeBinDir, serverId + "-bin");
        if (!File.Exists(fakeBin))
            File.WriteAllText(fakeBin, "mock-bin");

        File.WriteAllText(Path.Combine(profileDir, "settings.json"), $$"""
            {
              "awacode.languageServers": [
                {
                  "id": {{JsonSerializer.Serialize(serverId)}},
                  "languages": {{JsonSerializer.Serialize(languages)}},
                  "command": {{JsonSerializer.Serialize(fakeBin)}},
                  "args": ["--stdio"],
                  "allowedRoots": {{JsonSerializer.Serialize(allowedRoots)}}
                }
              ]
            }
            """, new UTF8Encoding(false));
    }

    [Fact]
    public Task BottomPanelMultiTab_SwitchesFreelyBetweenProblemsOutputReferencesTerminal_WithoutRebuildingDocumentsOrLosingState() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-full-panel-").FullName;
            var profileDir = CreateTempDirectory("awacode-full-panel-prof-").FullName;
            var filePath = WriteFile(wsDir, "Main.cs", "public class MainApp\n{\n    public int Value = 1;\n}\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = new Workbench(new WorkbenchOptions
            {
                DisplayLocaleOverride = "zh-CN",
                InitialPath = filePath,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
            });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var editorBefore = shell.ActiveEditor;
            Assert.NotNull(editorBefore);
            var docBefore = editorBefore!.Document;
            Assert.NotNull(docBefore);

            // Edit buffer to verify dirty state & undo stack survive all bottom-panel tab switches and collapses.
            editorBefore.FocusEditor();
            host.TypeText("// keep-me\n");
            await ui.DrainUiAsync(host, shell);
            var editedText = editorBefore.GetText();
            Assert.True(shell.ActiveDocument!.Dirty);

            // Seed Problems, Output (including >1000 lines for ring-buffer cap), and References state.
            var mainUri = CanonicalUri(filePath);
            shell.DiagnosticStore.Publish("csharp", 1, mainUri, 1,
            [
                new WorkspaceDiagnosticEntry(3, 16, 3, 21, WorkspaceDiagnosticSeverity.Warning, "Sample warning", "CS", "CS0169"),
            ]);

            for (int i = 1; i <= 1050; i++)
                shell.AppendOutputLine(Workbench.WorkbenchOutputChannel, $"workbench-line-{i}");

            var wbLines = shell.GetOutputLines(Workbench.WorkbenchOutputChannel);
            Assert.Equal(Workbench.MaxOutputLinesPerChannel, wbLines.Count);
            Assert.Contains("workbench-line-51", wbLines[0]);
            Assert.Contains("workbench-line-1050", wbLines[^1]);

            await ui.PumpWhileWaitingAsync(host, shell.ShowReferencesInPanelAsync(
                [new LanguageClientLocation(mainUri, 3, 16, 3, 21)],
                originUri: mainUri,
                originLineNumber: 3,
                originColumn: 16,
                symbolLabel: "Value"));
            await ui.DrainUiAsync(host, shell);

            // Verify all 5 tabs render in bottom panel header (VS Code order including Debug Console).
            Assert.True(shell.IsBottomPanelOpen);
            Assert.Equal("references", shell.ActiveBottomPanelTab);
            var panelTabs = host.FindAllBySlot("panel-tab");
            Assert.Equal(["problems", "output", "debug-console", "references", "terminal"],
                panelTabs.Select(static el => el.GetAttribute("data-panel-tab") ?? string.Empty).ToArray());

            // Switch to Debug Console tab via UI click & verify Debug Console renders cleanly.
            host.Click(panelTabs.Single(e => e.GetAttribute("data-panel-tab") == "debug-console"));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("debug-console", shell.ActiveBottomPanelTab);
            Assert.Single(host.FindAllBySlot("debug-console-panel"));

            // Switch to Output tab via UI click & verify channel switching and clearing.
            host.Click(host.FindAllBySlot("panel-tab").Single(e => e.GetAttribute("data-panel-tab") == "output"));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("output", shell.ActiveBottomPanelTab);

            var wbChannelBtn = host.FindAllBySlot("output-channel-btn")
                .Single(e => e.GetAttribute("data-channel") == Workbench.WorkbenchOutputChannel);
            host.Click(wbChannelBtn);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(Workbench.WorkbenchOutputChannel, shell.ActiveOutputChannel);
            Assert.Single(host.FindAllBySlot("output-panel"));

            // Switch to Terminal tab via API.
            shell.OpenBottomPanelTab("terminal");
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("terminal", shell.ActiveBottomPanelTab);

            // Switch back to Problems tab via UI click.
            host.Click(host.FindAllBySlot("panel-tab").Single(e => e.GetAttribute("data-panel-tab") == "problems"));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("problems", shell.ActiveBottomPanelTab);
            Assert.Single(host.FindAllBySlot("problem-item"));

            // Toggle Output command collapses/re-opens panel without clearing state or rebuilding editor!
            var toggleOut1 = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("workbench.action.output.toggleOutput", CommandOrigin.Palette).AsTask());
            Assert.True(toggleOut1.Succeeded);
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.IsBottomPanelOpen);
            Assert.Equal("output", shell.ActiveBottomPanelTab);

            var toggleOut2 = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("workbench.action.output.toggleOutput", CommandOrigin.Palette).AsTask());
            Assert.True(toggleOut2.Succeeded);
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.IsBottomPanelOpen);

            // Re-open References tab: state preserved, editor & document instances 100% identical!
            shell.OpenBottomPanelTab("references");
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.IsBottomPanelOpen);
            Assert.NotNull(shell.ActiveReferencesResult);
            Assert.Equal(1, shell.ActiveReferencesResult!.TotalCount);
            Assert.Equal(Workbench.MaxOutputLinesPerChannel, shell.GetOutputLines(Workbench.WorkbenchOutputChannel).Count);
            Assert.Equal(1, shell.ProblemCounts.Warnings);
            Assert.Same(editorBefore, shell.ActiveEditor);
            Assert.Same(docBefore, shell.ActiveEditor!.Document);
            Assert.Equal(editedText, shell.ActiveEditor.GetText());
            Assert.True(shell.ActiveDocument!.Dirty);

            // Clear output channel via UI button.
            shell.OpenBottomPanelTab("output");
            await ui.DrainUiAsync(host, shell);
            host.Click(Assert.Single(host.FindAllBySlot("output-clear")));
            await ui.DrainUiAsync(host, shell);
            Assert.Empty(shell.GetOutputLines(Workbench.WorkbenchOutputChannel));

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task QuickOpenCommands_OpenFloatingOverlayAndNavigateFileLineAndLspSymbols_AndExplorerShowsOutline() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-full-qo-").FullName;
            var profileDir = CreateTempDirectory("awacode-full-qo-prof-").FullName;
            var mainPath = WriteFile(wsDir, "src/App.ts", string.Join('\n',
            [
                "export class AppController {",
                "  runStartup() {",
                "    return 42;",
                "  }",
                "}",
                "export const appVersion = '1.0';",
            ]) + "\n");
            WriteFile(wsDir, "src/Helper.ts", "// helper 1\n// helper 2\nexport const targetLine = 3;\n");
            WriteUserLspConfig(profileDir, "full-qo-lsp", ["typescript"], wsDir);

            var transport = new IntegrationLspTransport();
            transport.ConfigureServer = server =>
            {
                server.OnDocumentSymbol = _ => new JsonArray
                {
                    new JsonObject
                    {
                        ["name"] = "AppController",
                        ["detail"] = "class",
                        ["kind"] = 5,
                        ["range"] = LspRange(0, 0, 4, 1),
                        ["selectionRange"] = LspRange(0, 13, 0, 26),
                        ["children"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["name"] = "runStartup",
                                ["detail"] = "()",
                                ["kind"] = 6,
                                ["range"] = LspRange(1, 2, 3, 3),
                                ["selectionRange"] = LspRange(1, 2, 1, 12),
                            },
                        },
                    },
                    new JsonObject
                    {
                        ["name"] = "appVersion",
                        ["detail"] = "string",
                        ["kind"] = 14,
                        ["range"] = LspRange(5, 0, 5, 32),
                        ["selectionRange"] = LspRange(5, 13, 5, 23),
                    },
                };
            };

            using var host = new ArcTestHost(1360, 840);
            var shell = new Workbench(new WorkbenchOptions
            {
                DisplayLocaleOverride = "zh-CN",
                InitialPath = mainPath,
                ProfileDirectory = profileDir,
                IsWorkspaceTrusted = true,
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
            });
            shell.ConfigureLanguageServicesForTesting(transport);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var mainUri = CanonicalUri(mainPath);
            await ui.WaitUntilAsync(host, () => shell.GetLanguageServerDocumentCounters(mainUri) is { DidOpenCount: 1, IsCurrentlyOpen: true });

            // Status bar displays VS Code language name ("TypeScript") and detected active indentation ("空格: 2").
            var statusBarText = CollectText(host.FindAll(e => e.Classes.Contains("wb-status")).Single());
            Assert.Contains("TypeScript", statusBarText);
            Assert.Contains("空格: 2", statusBarText);

            // Explorer sidebar natively renders bottom collapsible Outline section with real LSP symbols!
            var outlineSection = Assert.Single(host.FindAllBySlot("outline-section"));
            var outlineRect = outlineSection.GetBoundingClientRect();
            Assert.True(outlineRect.Height > 20 && outlineRect.Width > 100, $"Unexpected outline rect: {outlineRect}");
            var outlineRefreshBtn = Assert.Single(host.FindAllBySlot("outline-refresh"));
            var btnRect = outlineRefreshBtn.GetBoundingClientRect();
            Assert.True(btnRect.Width > 0 && btnRect.Height > 0, $"Unexpected outline-refresh rect: {btnRect}");
            var directSymbols = await ui.PumpWhileWaitingAsync(host, shell.RefreshActiveOutlineAsync());
            Assert.Equal(2, directSymbols.Count);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(2, shell.ActiveOutlineSymbols.Count);
            Assert.True(host.FindAllBySlot("outline-item").Count >= 2);

            // 1. workbench.action.gotoLine opens floating Quick Open with ":" and jumps to line 6, col 14.
            var gotoLineRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("workbench.action.gotoLine", CommandOrigin.Keybinding).AsTask());
            Assert.True(gotoLineRes.Succeeded);
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.IsQuickOpenOpen);
            Assert.Equal(":", shell.QuickOpenQuery);
            Assert.Single(host.FindAllBySlot("quickopen-overlay"));
            // Focus protection: Quick Open input keeps focus rather than losing it to the editor!
            Assert.Equal("quickopen-input", shell.Root?.FocusManager.FocusedElement?.GetAttribute("data-slot"));

            shell.SetQuickOpenInput(":6:14");
            await ui.DrainUiAsync(host, shell);
            Assert.True(await ui.PumpWhileWaitingAsync(host, shell.AcceptQuickOpenSelectionAsync()));
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.IsQuickOpenOpen);
            Assert.Equal(6, shell.ActiveEditor!.GetPosition()!.Value.LineNumber);
            Assert.Equal(14, shell.ActiveEditor!.GetPosition()!.Value.Column);

            // 2. workbench.action.gotoSymbol opens Quick Open with "@" and jumps to runStartup (line 2, col 3).
            var gotoSymRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("workbench.action.gotoSymbol", CommandOrigin.Keybinding).AsTask());
            Assert.True(gotoSymRes.Succeeded);
            await ui.WaitUntilAsync(host, () => shell.VisibleQuickOpenEntries.Any(static e => e.Label == "runStartup"));
            shell.SetQuickOpenInput("@runStartup");
            await ui.DrainUiAsync(host, shell);
            Assert.True(await ui.PumpWhileWaitingAsync(host, shell.AcceptQuickOpenSelectionAsync()));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(2, shell.ActiveEditor!.GetPosition()!.Value.LineNumber);
            Assert.Equal(3, shell.ActiveEditor!.GetPosition()!.Value.Column);

            // 3. workbench.action.quickOpen opens Quick Open and navigates to unopened Helper.ts:3:14.
            var quickOpenRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("workbench.action.quickOpen", CommandOrigin.Toolbar).AsTask());
            Assert.True(quickOpenRes.Succeeded);
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.IsQuickOpenOpen);
            shell.SetQuickOpenInput("Helper:3:14");
            await ui.DrainUiAsync(host, shell);
            Assert.True(await ui.PumpWhileWaitingAsync(host, shell.AcceptQuickOpenSelectionAsync()));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("Helper.ts", shell.ActiveDocument!.Name);
            Assert.Equal(3, shell.ActiveEditor!.GetPosition()!.Value.LineNumber);
            Assert.Equal(14, shell.ActiveEditor!.GetPosition()!.Value.Column);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task LspOutputAndShiftF12References_LogsStatusToOutputAndNavigatesToUnopenedReferencedFile() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-full-lsp-refs-").FullName;
            var profileDir = CreateTempDirectory("awacode-full-lsp-refs-prof-").FullName;
            var defPath = WriteFile(wsDir, "src/Model.ts", "export function computePrice(n: number) {\n  return n * 2;\n}\n");
            var callerPath = WriteFile(wsDir, "src/Caller.ts", "import { computePrice } from './Model';\nexport const total = computePrice(21);\n");
            WriteUserLspConfig(profileDir, "refs-lsp", ["typescript"], wsDir);

            var defUri = CanonicalUri(defPath);
            var callerUri = CanonicalUri(callerPath);

            var transport = new IntegrationLspTransport();
            transport.ConfigureServer = server =>
            {
                server.OnReferences = _ => new JsonArray
                {
                    new JsonObject
                    {
                        ["uri"] = defUri.AbsoluteUri,
                        ["range"] = LspRange(0, 16, 0, 28),
                    },
                    new JsonObject
                    {
                        ["uri"] = callerUri.AbsoluteUri,
                        ["range"] = LspRange(1, 21, 1, 33),
                    },
                };
            };

            using var host = new ArcTestHost(1360, 840);
            var shell = new Workbench(new WorkbenchOptions
            {
                DisplayLocaleOverride = "zh-CN",
                InitialPath = defPath,
                ProfileDirectory = profileDir,
                IsWorkspaceTrusted = true,
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
            });
            shell.ConfigureLanguageServicesForTesting(transport);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            await ui.WaitUntilAsync(host, () => shell.GetLanguageServerDocumentCounters(defUri) is { DidOpenCount: 1, IsCurrentlyOpen: true });

            // Output channel "语言服务" must record real LSP Ready lifecycle event!
            var lspOutputLines = shell.GetOutputLines(Workbench.LanguageServicesOutputChannel);
            Assert.NotEmpty(lspOutputLines);
            Assert.Contains(lspOutputLines, static line => line.Contains("refs-lsp", StringComparison.Ordinal) && line.Contains("Ready", StringComparison.Ordinal));

            // Keep Caller.ts unopened before invoking editor.action.goToReferences (Shift+F12).
            Assert.Null(shell.FindOpenSessionByUriCore(callerUri));

            // Position cursor on computePrice in Model.ts (line 1, col 17) and dispatch editor.action.goToReferences.
            shell.ActiveEditor!.FocusEditor();
            shell.ActiveEditor.SetSelections([new AwA.Arc.Editor.TextSelection(1, 17, 1, 17)], "mouse");
            await ui.DrainUiAsync(host, shell);

            var cmdRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("editor.action.goToReferences", CommandOrigin.Keybinding).AsTask());
            Assert.True(cmdRes.Succeeded);
            await ui.DrainUiAsync(host, shell);

            // Bottom panel automatically opens onto "引用" tab with both grouped files and real line previews!
            Assert.True(shell.IsBottomPanelOpen);
            Assert.Equal("references", shell.ActiveBottomPanelTab);
            var refResult = shell.ActiveReferencesResult;
            Assert.NotNull(refResult);
            Assert.Equal(2, refResult!.TotalCount);
            Assert.Equal(2, refResult.FileGroups.Count);
            Assert.Equal(2, host.FindAllBySlot("reference-file-group").Count);
            Assert.Equal(2, host.FindAllBySlot("reference-item").Count);

            var callerGroup = Assert.Single(refResult.FileGroups, static g => g.FileName == "Caller.ts");
            var callerRef = Assert.Single(callerGroup.Items);
            Assert.Contains("computePrice(21)", callerRef.LinePreview);

            // Close Caller.ts if auto-navigated, then click the reference item in the References panel to open unopened Caller.ts!
            if (shell.ActiveDocument?.Name == "Caller.ts")
            {
                var closeRes = await ui.PumpWhileWaitingAsync(
                    host,
                    shell.DispatchCommandAsync("workbench.action.closeActiveEditor", CommandOrigin.Api).AsTask());
                Assert.True(closeRes.Succeeded);
                await ui.DrainUiAsync(host, shell);
            }
            Assert.Null(shell.FindOpenSessionByUriCore(callerUri));

            var callerRow = host.FindAllBySlot("reference-item")
                .Single(el => el.GetAttribute("data-uri-key") == callerRef.CanonicalUriKey);
            host.Click(callerRow);
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument?.Name == "Caller.ts");
            await ui.DrainUiAsync(host, shell);

            var sel = Assert.Single(shell.ActiveEditor!.GetSelections());
            Assert.Equal(2, sel.SelectionStartLineNumber);
            Assert.Equal(22, sel.SelectionStartColumn);
            Assert.Equal(2, sel.PositionLineNumber);
            Assert.Equal(34, sel.PositionColumn);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task SearchScmAndGitCommands_RealGitShowsBranchAndDiffPreservesEditor_NonGitShowsNoFakeBranch() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repoRoot = InitTempGitRepo("feature/integration");
            var appPath = WriteFile(repoRoot, "App.cs", "public class App\n{\n    public int Version = 1;\n}\n");
            RunGitRaw(repoRoot, "add", "App.cs");
            RunGitRaw(repoRoot, "commit", "-m", "initial commit");
            WriteFile(repoRoot, "App.cs", "public class App\n{\n    public int Version = 2;\n}\n");

            var profileDir = CreateTempDirectory("awacode-full-scm-prof-").FullName;

            using var host = new ArcTestHost(1360, 840);
            var shell = new Workbench(new WorkbenchOptions
            {
                DisplayLocaleOverride = "zh-CN",
                InitialPath = appPath,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
            });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            // Real Git repo automatically shows real branch name in status bar and SCM badge on activity bar.
            await ui.WaitUntilAsync(host, () =>
                shell.GitStatus.IsRepository &&
                shell.GitStatus.BranchName == "feature/integration");

            var branchBtn = Assert.Single(host.FindAllBySlot("status-git-branch"));
            Assert.Contains("feature/integration", CollectText(branchBtn));
            var scmBadge = Assert.Single(host.FindAllBySlot("activity-scm-badge"));
            Assert.Equal("1", CollectText(scmBadge).Trim());

            // 1. workbench.action.findInFiles opens Search sidebar.
            var findRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("workbench.action.findInFiles", CommandOrigin.Keybinding).AsTask());
            Assert.True(findRes.Succeeded);
            await ui.DrainUiAsync(host, shell);
            Assert.Single(host.FindAllBySlot("search-panel"));
            Assert.Empty(host.FindAllBySlot("search-replace-input"));

            // 2. workbench.action.replaceInFiles opens Search sidebar with replace input expanded.
            var replaceRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("workbench.action.replaceInFiles", CommandOrigin.Keybinding).AsTask());
            Assert.True(replaceRes.Succeeded);
            await ui.DrainUiAsync(host, shell);
            Assert.Single(host.FindAllBySlot("search-panel"));
            Assert.Single(host.FindAllBySlot("search-replace-input"));

            // 3. workbench.view.scm opens Source Control sidebar.
            var scmViewRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("workbench.view.scm", CommandOrigin.Keybinding).AsTask());
            Assert.True(scmViewRes.Succeeded);
            await ui.DrainUiAsync(host, shell);
            Assert.Single(host.FindAllBySlot("scm-commit-box"));

            // 4. Opening Git Diff overlays editor stage; closing restores exact editor instance & dirty buffer!
            var editorBefore = shell.ActiveEditor;
            Assert.NotNull(editorBefore);
            editorBefore!.FocusEditor();
            host.TypeText("// unsaved\n");
            await ui.DrainUiAsync(host, shell);
            var editedText = editorBefore.GetText();

            var diff = await ui.PumpWhileWaitingAsync(host, shell.OpenGitWorkingTreeDiffAsync("App.cs"));
            Assert.NotNull(diff);
            await ui.DrainUiAsync(host, shell);
            Assert.Single(host.FindAllBySlot("git-diff-view"));

            host.Click(Assert.Single(host.FindAllBySlot("git-diff-close")));
            await ui.DrainUiAsync(host, shell);
            Assert.Null(shell.ActiveGitDiff);
            Assert.Empty(host.FindAllBySlot("git-diff-view"));
            Assert.Same(editorBefore, shell.ActiveEditor);
            Assert.Equal(editedText, shell.ActiveEditor!.GetText());
            Assert.True(shell.ActiveDocument!.Dirty);

            // 5. git.refresh, git.stageAll, git.unstageAll dispatch cleanly and log to Output ("Git").
            var gitRefreshRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("git.refresh", CommandOrigin.Palette).AsTask());
            Assert.True(gitRefreshRes.Succeeded);

            var stageAllRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("git.stageAll", CommandOrigin.Palette).AsTask());
            Assert.True(stageAllRes.Succeeded);
            Assert.Single(shell.GitStatus.StagedChanges);

            var unstageAllRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("git.unstageAll", CommandOrigin.Palette).AsTask());
            Assert.True(unstageAllRes.Succeeded);
            Assert.Empty(shell.GitStatus.StagedChanges);
            Assert.Single(shell.GitStatus.WorkingTreeChanges);
            Assert.NotEmpty(shell.GetOutputLines(Workbench.GitOutputChannel));

            // 6. Switch to a non-Git directory -> status bar shows ZERO fake branch!
            var nonGitDir = CreateTempDirectory("awacode-full-nongit-").FullName;
            WriteFile(nonGitDir, "Plain.txt", "hello non-git\n");
            await ui.PumpWhileWaitingAsync(host, shell.SwitchWorkspaceAsync(nonGitDir));
            await ui.WaitUntilAsync(host, () => !shell.GitStatus.IsRepository);
            await ui.DrainUiAsync(host, shell);

            Assert.Empty(host.FindAllBySlot("status-git-branch"));
            Assert.Single(host.FindAllBySlot("status-git-branch-empty"));

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task Wave8_ActivityBarSidebars_BottomPanelFiveTabs_AndCommandShortcuts_IntegrateEndToEnd() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-w8-shell-").FullName;
            var profileDir = CreateTempDirectory("awacode-w8-shell-prof-").FullName;
            var appPath = WriteFile(wsDir, "Program.cs", "class Program { static void Main() {} }\n");

            // Malicious workspace settings attempt to hijack awacode.extensions.openVsxUrl.
            WriteFile(wsDir, ".vscode/settings.json", """
                {
                  "awacode.extensions.openVsxUrl": "https://evil.workspace.invalid"
                }
                """);

            // Real default build task in .vscode/tasks.json triggered by Ctrl/Cmd+Shift+B.
            WriteFile(wsDir, ".vscode/tasks.json", """
                {
                  "version": "2.0.0",
                  "tasks": [
                    {
                      "label": "Wave8 Build",
                      "type": "shell",
                      "command": "echo WAVE8_BUILD_MARKER",
                      "group": { "kind": "build", "isDefault": true }
                    }
                  ]
                }
                """);

            using var host = new ArcTestHost(1360, 840);
            var shell = new Workbench(new WorkbenchOptions
            {
                DisplayLocaleOverride = "zh-CN",
                InitialPath = appPath,
                ProfileDirectory = profileDir,
                IsWorkspaceTrusted = true,
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
            });
            using var registry = new AwA.Code.Core.Extensions.OpenVsxRegistryClient(new EmptyRegistryHandler());
            shell.SetOpenVsxClientForTesting(registry);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);
            await ui.PumpWhileWaitingAsync(host, shell.ReloadConfigurationAsync());
            await ui.DrainUiAsync(host, shell);

            // 1. Open VSX URL schema is registered as Application-scoped (workspace override strictly rejected).
            Assert.True(shell.ConfigurationSnapshot.Schema.Definitions.TryGetValue(Workbench.OpenVsxUrlSettingKey, out var openVsxDef));
            Assert.Equal(ConfigurationScopeKind.Application, openVsxDef!.Scope);
            Assert.False(openVsxDef.AllowsWorkspaceOverride);
            Assert.Equal("https://open-vsx.org", shell.OpenVsxRegistryBaseUrl);

            // 2. Explorer sidebar includes Wave 7 inline creation tools ("新建文件" / "新建文件夹").
            Assert.Single(host.FindAllBySlot("explorer-new-file"));
            Assert.Single(host.FindAllBySlot("explorer-new-folder"));

            // 3. Activity Bar switches cleanly between Run & Debug, Extensions (with Open VSX), and Settings.
            var debugActivityBtn = host.FindAll(e => e.GetAttribute("aria-label") == "运行和调试").Single();
            host.Click(debugActivityBtn);
            await ui.DrainUiAsync(host, shell);
            Assert.Single(host.FindAllBySlot("debug-action-start"));

            var extActivityBtn = host.FindAll(e => e.GetAttribute("aria-label") == "扩展").Single();
            host.Click(extActivityBtn);
            await ui.DrainUiAsync(host, shell);
            Assert.Single(host.FindAllBySlot("openvsx-search-bar"));
            Assert.Single(host.FindAllBySlot("extensions-installed-section"));
            Assert.Single(host.FindAllBySlot("extensions-recommended-section"));

            var manageActivityBtn = host.FindAll(e => e.GetAttribute("aria-label") == "管理").Single();
            host.Click(manageActivityBtn);
            await ui.DrainUiAsync(host, shell);
            Assert.Single(host.FindAllBySlot("manage-menu"));
            var manageSettingsItem = host.FindAll(e =>
                e.GetAttribute("data-slot") == "manage-menu-item" &&
                e.GetAttribute("data-action-id") == "settings").Single();
            host.Click(manageSettingsItem);
            await ui.DrainUiAsync(host, shell);
            Assert.Single(host.FindAllBySlot("settings-modal"));
            shell.CloseSettingsModalOnUi();
            await ui.DrainUiAsync(host, shell);
            Assert.Empty(host.FindAllBySlot("settings-modal"));

            // Settings sidebar view also stays 100% intact when invoked directly.
            shell.OpenSettingsSidebarFromCommandOnUi();
            await ui.DrainUiAsync(host, shell);
            Assert.Single(host.FindAllBySlot("settings-panel"));

            // 4. Bottom panel toggleRepl opens 5-tab bottom panel directly onto "调试控制台".
            var replRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("workbench.debug.action.toggleRepl", CommandOrigin.Palette).AsTask());
            Assert.True(replRes.Succeeded);
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.IsBottomPanelOpen);
            Assert.Equal(Workbench.DebugConsoleBottomPanelTabId, shell.ActiveBottomPanelTab);
            Assert.Single(host.FindAllBySlot("debug-console-panel"));
            Assert.Equal(
                ["problems", "output", "debug-console", "references", "terminal"],
                host.FindAllBySlot("panel-tab").Select(static el => el.GetAttribute("data-panel-tab") ?? string.Empty).ToArray());

            // 5. Real keyboard shortcuts dispatch through KeybindingPlatform:
            //    - Ctrl/Cmd+Shift+D -> Run & Debug sidebar
            //    - Ctrl/Cmd+, -> Centered Floating Settings Modal (Escape closes back cleanly)
            //    - Ctrl/Cmd+Shift+B -> Default build task -> streams to "任务" Output channel
            shell.ActiveEditor!.FocusEditor();
            await ui.DrainUiAsync(host, shell);

            host.KeyDown(host.Focused, PhysicalKey.KeyD, "D", Shortcuts.PrimaryModifier | KeyModifiers.Shift);
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("debug-action-start").Count == 1);
            Assert.Single(host.FindAllBySlot("debug-action-start"));

            host.KeyDown(host.Focused, PhysicalKey.Comma, ",", Shortcuts.PrimaryModifier);
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("settings-modal").Count == 1);
            Assert.Single(host.FindAllBySlot("settings-modal"));

            host.KeyDown(host.FindAllBySlot("settings-search-input").Single(), PhysicalKey.Escape);
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("settings-modal").Count == 0);
            shell.ActiveEditor!.FocusEditor();
            await ui.DrainUiAsync(host, shell);

            host.KeyDown(host.Focused, PhysicalKey.KeyB, "B", Shortcuts.PrimaryModifier | KeyModifiers.Shift);
            await ui.WaitUntilAsync(
                host,
                () => shell.LastExecutedTaskLabel == "Wave8 Build" &&
                      shell.GetOutputLines(Workbench.TasksOutputChannel).Any(static l => l.Contains("WAVE8_BUILD_MARKER", StringComparison.Ordinal)),
                TimeSpan.FromSeconds(10));
            Assert.Equal(Workbench.OutputBottomPanelTabId, shell.ActiveBottomPanelTab);
            Assert.Equal(Workbench.TasksOutputChannel, shell.ActiveOutputChannel);

            // 6. Explorer command explorer.newFile switches back to Files sidebar and opens inline creation bar.
            var newFileCmdRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("explorer.newFile", CommandOrigin.Palette).AsTask());
            Assert.True(newFileCmdRes.Succeeded);
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.IsInlineExplorerCreateOpen);
            Assert.Single(host.FindAllBySlot("explorer-inline-create-bar"));

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task Wave8_ThreeGroupNestedSplit_GutterBreakpointSync_AndCommands_KeepStateIntact() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-w8-nested-").FullName;
            var profileDir = CreateTempDirectory("awacode-w8-nested-prof-").FullName;
            var scriptPath = WriteFile(wsDir, "calc.py", "a = 1\nb = 2\nc = a + b\nprint(c)\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = new Workbench(new WorkbenchOptions
            {
                DisplayLocaleOverride = "zh-CN",
                InitialPath = scriptPath,
                ProfileDirectory = profileDir,
                IsWorkspaceTrusted = true,
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
            });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            // 1. Create a 3-group orthogonal nested layout X(Group1, Y(Group2, Group3)) directly inside Workbench!
            var splitRightRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("workbench.action.splitEditorRight", CommandOrigin.Toolbar).AsTask());
            Assert.True(splitRightRes.Succeeded);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(2, shell.GroupCount);

            var splitDownRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("workbench.action.splitEditorDown", CommandOrigin.Toolbar).AsTask());
            Assert.True(splitDownRes.Succeeded);
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(3, shell.GroupCount);
            Assert.Equal(3, host.FindAllBySlot("editor-group").Count);
            Assert.Equal(2, host.FindAllBySlot("editor-sash").Count);
            var outerSplit = Assert.IsType<SplitLayoutNode>(shell.LayoutGridStateSnapshot.Root);
            Assert.Equal(SplitAxis.Horizontal, outerSplit.Axis);
            Assert.Equal(SplitAxis.Vertical, Assert.IsType<SplitLayoutNode>(outerSplit.Second).Axis);

            // 2. Click directly on the live CodeEditor glyph gutter ->
            //    EditorPane's GutterLineClicked wiring toggles breakpoint and syncs ALL 3 split CodeEditors + badges!
            var visibleTabs = shell.GetVisibleTabsWithColumns();
            Assert.Equal(3, visibleTabs.Count);
            var firstEditor = visibleTabs[0].Tab.View!;
            var secondEditor = visibleTabs[1].Tab.View!;
            var thirdEditor = visibleTabs[2].Tab.View!;

            var firstEditorEl = host.FindAllBySlot("arc-code-editor").First();
            var editorRect = firstEditorEl.GetBoundingClientRect();
            var glyphX = editorRect.X + 19f;
            var glyphY = editorRect.Y + 16f;
            host.ClickAt(new Point(glyphX, glyphY));
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(1, shell.DebugBreakpointCount);
            int clickedLine = Assert.Single(firstEditor.BreakpointMarkers).LineNumber;
            Assert.InRange(clickedLine, 1, 4);
            Assert.Equal(clickedLine, Assert.Single(secondEditor.BreakpointMarkers).LineNumber);
            Assert.Equal(clickedLine, Assert.Single(thirdEditor.BreakpointMarkers).LineNumber);
            Assert.Equal("1", CollectText(Assert.Single(host.FindAllBySlot("activity-debug-badge"))).Trim());
            Assert.Contains("断点 1", CollectText(Assert.Single(host.FindAllBySlot("status-debug-indicator"))));

            // 3. Pressing bare F9 MUST NOT toggle breakpoints (preserves bare F9 for Sort Lines / extensions).
            int otherLine = clickedLine == 4 ? 2 : 4;
            thirdEditor.FocusEditor();
            thirdEditor.SetSelections([new AwA.Arc.Editor.TextSelection(otherLine, 1, otherLine, 1)], "mouse");
            await ui.DrainUiAsync(host, shell);
            host.KeyDown(host.Focused, PhysicalKey.F9);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(1, shell.DebugBreakpointCount);

            // 4. Invoking editor.debug.action.toggleBreakpoint explicitly toggles otherLine across all 3 split views.
            var toggleBpRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("editor.debug.action.toggleBreakpoint", CommandOrigin.Palette).AsTask());
            Assert.True(toggleBpRes.Succeeded);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(2, shell.DebugBreakpointCount);
            Assert.Equal(2, firstEditor.BreakpointMarkers.Count);
            Assert.Equal(2, secondEditor.BreakpointMarkers.Count);
            Assert.Equal(2, thirdEditor.BreakpointMarkers.Count);

            // 5. Maximize/restore & equalize commands work seamlessly on the 3-group nested shell.
            var maxRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("workbench.action.toggleMaximizeEditorGroup", CommandOrigin.Palette).AsTask());
            Assert.True(maxRes.Succeeded);
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.IsActiveGroupMaximized);
            Assert.Single(host.FindAllBySlot("editor-group"));

            var restoreRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("workbench.action.toggleMaximizeEditorGroup", CommandOrigin.Palette).AsTask());
            Assert.True(restoreRes.Succeeded);
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.IsActiveGroupMaximized);
            Assert.Equal(3, host.FindAllBySlot("editor-group").Count);

            var evenRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.DispatchCommandAsync("workbench.action.evenEditorWidths", CommandOrigin.Palette).AsTask());
            Assert.True(evenRes.Succeeded);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(0.5, Assert.IsType<SplitLayoutNode>(shell.LayoutGridStateSnapshot.Root).FirstShare, 4);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task Wave9_DarkModernEditor_WelcomeView_ExplorerRootCasing_AndTitleBarHistoryNavigation_WorkEndToEnd() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var outerTemp = CreateTempDirectory("awacode-w9-welcome-").FullName;
            var wsDir = Path.Combine(outerTemp, "ArcGalleryMixed");
            Directory.CreateDirectory(wsDir);
            var profileDir = CreateTempDirectory("awacode-w9-welcome-prof-").FullName;
            var csPath = WriteFile(wsDir, "src/GalleryModules.cs", "namespace Demo;\npublic class GalleryModules { public string MediaBackend { get; } = \"skia\"; }\n");
            var mdPath = WriteFile(wsDir, "AGENTS.md", "# ArcGallery agent guide\n\nWelcome.\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = wsDir,
                ProfileDirectory = profileDir,
                DisplayLocaleOverride = "zh-CN",
                IsWorkspaceTrusted = true,
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
            });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            // 1. Empty editor renders VS Code Dark Modern WelcomeView with Start, Recent, and 4 Walkthrough cards.
            Assert.Equal(0, shell.TabCount);
            var welcome = Assert.Single(host.FindAllBySlot("welcome-view"));
            var welcomeText = CollectText(welcome);
            Assert.Contains("AwA.Code", welcomeText);
            Assert.Contains("启动", welcomeText);
            Assert.Contains("最近", welcomeText);
            Assert.Contains("演练", welcomeText);
            Assert.Equal(4, host.FindAllBySlot("welcome-walkthrough-card").Count);
            Assert.Single(host.FindAll(e => e.GetAttribute("aria-label") == "打开文件"));
            Assert.Single(host.FindAll(e => e.GetAttribute("aria-label") == "打开文件夹"));

            // 2. Explorer root preserves original mixed-case directory name & inline root actions.
            var rootToggle = Assert.Single(host.FindAllBySlot("explorer-root-toggle"));
            Assert.Equal("ArcGalleryMixed", CollectText(rootToggle).Trim());
            Assert.Single(host.FindAllBySlot("explorer-new-file"));
            Assert.Single(host.FindAllBySlot("explorer-new-folder"));
            Assert.Single(host.FindAllBySlot("explorer-refresh"));
            Assert.Single(host.FindAllBySlot("explorer-collapse-all"));

            // 3. Activity Bar includes Account icon above Settings.
            Assert.Single(host.FindAllBySlot("activity-account"));

            // 4. Clicking Walkthrough card ("运行与调试 (DAP)") actually opens Run & Debug sidebar.
            var debugCard = host.FindAllBySlot("welcome-walkthrough-card")
                .Single(e => e.GetAttribute("data-card-id") == "welcome-card-debug");
            host.Click(debugCard);
            await ui.DrainUiAsync(host, shell);
            Assert.Single(host.FindAllBySlot("debug-action-start"));

            // Switch back to Explorer sidebar.
            host.Click(host.FindAll(e => e.GetAttribute("aria-label") == "资源管理器").Single());
            await ui.DrainUiAsync(host, shell);

            // 5. Open GalleryModules.cs -> verify Dark Modern borderless CodeEditor flags enabled.
            var srcDirBtn = host.FindAll(e => e.GetAttribute("aria-label") == Path.Combine(wsDir, "src")).Single();
            host.Click(srcDirBtn);
            await ui.DrainUiAsync(host, shell);
            var csRow = host.FindAll(e => e.GetAttribute("aria-label") == csPath).Single();
            host.Click(csRow);
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument?.Path == csPath);
            await ui.DrainUiAsync(host, shell);

            var editor = shell.ActiveEditor!;
            Assert.True(editor.UseVsCodeDarkModernPalette);
            Assert.True(editor.Borderless);
            Assert.True(editor.StickyScroll);
            Assert.True(editor.SmoothScrolling);
            Assert.Empty(host.FindAllBySlot("welcome-view"));

            // Back/Forward history buttons start disabled with only 1 visited file.
            Assert.False(shell.CanNavigateBack);
            Assert.False(shell.CanNavigateForward);
            Assert.Equal("true", Assert.Single(host.FindAllBySlot("titlebar-nav-back")).GetAttribute("aria-disabled"));
            Assert.Equal("true", Assert.Single(host.FindAllBySlot("titlebar-nav-forward")).GetAttribute("aria-disabled"));

            // 6. Open AGENTS.md -> TitleBar Back navigates to GalleryModules.cs, Forward returns to AGENTS.md.
            var mdRow = host.FindAll(e => e.GetAttribute("aria-label") == mdPath).Single();
            host.Click(mdRow);
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument?.Path == mdPath);
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.CanNavigateBack);
            Assert.False(shell.CanNavigateForward);

            host.Click(Assert.Single(host.FindAllBySlot("titlebar-nav-back")));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(csPath, shell.ActiveDocument?.Path);
            Assert.False(shell.CanNavigateBack);
            Assert.True(shell.CanNavigateForward);

            host.Click(Assert.Single(host.FindAllBySlot("titlebar-nav-forward")));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(mdPath, shell.ActiveDocument?.Path);
            Assert.True(shell.CanNavigateBack);
            Assert.False(shell.CanNavigateForward);

            // 7. Close both tabs -> WelcomeView returns and lists recently opened files.
            host.Click(host.FindAll(e => e.GetAttribute("aria-label") == "关闭 AGENTS.md").Single());
            await ui.DrainUiAsync(host, shell);
            host.Click(host.FindAll(e => e.GetAttribute("aria-label") == "关闭 GalleryModules.cs").Single());
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(0, shell.TabCount);
            Assert.Single(host.FindAllBySlot("welcome-view"));
            var recentItems = host.FindAllBySlot("welcome-recent-item");
            Assert.True(recentItems.Count >= 2);
            var recentCombined = string.Join(" | ", recentItems.Select(CollectText));
            Assert.Contains("AGENTS.md", recentCombined);
            Assert.Contains("GalleryModules.cs", recentCombined);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task Wave9_BreadcrumbsPathAndSymbols_DiagnosticBadges_AndTimelineGitAndNonGit_WorkEndToEnd() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var repoDir = InitTempGitRepo("main");
            var profileDir = CreateTempDirectory("awacode-w9-crumbs-prof-").FullName;

            var csPath = WriteFile(repoDir, "src/Core/GalleryModules.cs", string.Join('\n',
            [
                "namespace AwA.Gallery;",
                "public sealed class GalleryModules",
                "{",
                "    public string MediaBackend => \"skia\";",
                "}",
            ]) + "\n");
            var mdPath = WriteFile(repoDir, "AGENTS.md", string.Join('\n',
            [
                "# ArcGallery agent guide",
                "",
                "Overview paragraph.",
                "",
                "## Architecture Notes",
                "Details here.",
            ]) + "\n");

            RunGitRaw(repoDir, "add", ".");
            RunGitRaw(repoDir, "commit", "-m", "Initial gallery modules");

            // Make a second commit specifically touching GalleryModules.cs so Timeline has 2 real entries.
            WriteFile(repoDir, "src/Core/GalleryModules.cs", string.Join('\n',
            [
                "namespace AwA.Gallery;",
                "public sealed class GalleryModules",
                "{",
                "    public string MediaBackend => \"metal\";",
                "}",
            ]) + "\n");
            RunGitRaw(repoDir, "add", "src/Core/GalleryModules.cs");
            RunGitRaw(repoDir, "commit", "-m", "Add MediaBackend property");

            WriteUserLspConfig(profileDir, "w9-csharp-lsp", ["csharp"], repoDir);
            var transport = new IntegrationLspTransport();
            transport.ConfigureServer = server =>
            {
                server.OnDocumentSymbol = _ => new JsonArray
                {
                    new JsonObject
                    {
                        ["name"] = "GalleryModules",
                        ["detail"] = "class",
                        ["kind"] = 5,
                        ["range"] = LspRange(1, 0, 4, 1),
                        ["selectionRange"] = LspRange(1, 20, 1, 34),
                        ["children"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["name"] = "MediaBackend",
                                ["detail"] = "string",
                                ["kind"] = 7,
                                ["range"] = LspRange(3, 4, 3, 42),
                                ["selectionRange"] = LspRange(3, 18, 3, 30),
                            },
                        },
                    },
                };
            };

            using var host = new ArcTestHost(1360, 840);
            var shell = new Workbench(new WorkbenchOptions
            {
                DisplayLocaleOverride = "zh-CN",
                InitialPath = repoDir,
                ProfileDirectory = profileDir,
                IsWorkspaceTrusted = true,
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
            });
            shell.ConfigureLanguageServicesForTesting(transport);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            // Expand src -> Core in Explorer and open GalleryModules.cs.
            host.Click(host.FindAll(e => e.GetAttribute("aria-label") == Path.Combine(repoDir, "src")).Single());
            await ui.DrainUiAsync(host, shell);
            host.Click(host.FindAll(e => e.GetAttribute("aria-label") == Path.Combine(repoDir, "src", "Core")).Single());
            await ui.DrainUiAsync(host, shell);
            host.Click(host.FindAll(e => e.GetAttribute("aria-label") == csPath).Single());
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument?.Path == csPath);
            await ui.DrainUiAsync(host, shell);

            // Wait for Git status and LSP outline symbols to arrive.
            await ui.WaitUntilAsync(host, () => shell.GitStatus.IsRepository && shell.GitStatus.BranchName == "main");
            await ui.WaitUntilAsync(host, () => shell.GetLanguageServerDocumentCounters(CanonicalUri(csPath)) is { DidOpenCount: 1, IsCurrentlyOpen: true });
            await ui.PumpWhileWaitingAsync(host, shell.RefreshActiveOutlineAsync());
            await ui.DrainUiAsync(host, shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveOutlineSymbols.Count > 0);
            Assert.Single(shell.ActiveOutlineSymbols);

            // Move cursor onto line 4 (MediaBackend property) -> Breadcrumbs show src > Core > GalleryModules.cs > GalleryModules > MediaBackend.
            shell.ActiveEditor!.SetSelections([new AwA.Arc.Editor.TextSelection(4, 18, 4, 18)], "mouse");
            await ui.DrainUiAsync(host, shell);

            var breadcrumbs = Assert.Single(host.FindAllBySlot("editor-breadcrumbs"));
            var segTexts = host.FindAllBySlot("breadcrumb-segment").Select(CollectText).ToArray();
            Assert.Equal(["src", "Core"], segTexts);
            Assert.Contains("GalleryModules.cs", CollectText(Assert.Single(host.FindAllBySlot("breadcrumb-file"))));
            var symNames = host.FindAllBySlot("breadcrumb-symbol").Select(static e => e.GetAttribute("data-symbol-name") ?? string.Empty).ToArray();
            Assert.Equal(["GalleryModules", "MediaBackend"], symNames);

            // Status bar: clean Git repo hides redundant "未保存的更改", displays Git branch & "{}" + "C#".
            Assert.Empty(host.FindAll(e => e.GetAttribute("aria-label") == "未保存的更改"));
            Assert.Contains("main", CollectText(Assert.Single(host.FindAllBySlot("status-git-branch"))));
            var statusLang = CollectText(Assert.Single(host.FindAllBySlot("status-language")));
            Assert.Contains("{}", statusLang);
            Assert.Contains("C#", statusLang);

            // Publish a Warning diagnostic on GalleryModules.cs -> both Tab and Explorer tree show warning badge!
            var csUri = CanonicalUri(csPath);
            shell.DiagnosticStore.Publish(
                "w9-diag",
                1,
                csUri,
                1,
                [new WorkspaceDiagnosticEntry(4, 18, 4, 30, WorkspaceDiagnosticSeverity.Warning, "Unused property", "CS0169", "CS0169")]);
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("tab-diagnostic-badge").Count == 1 &&
                host.FindAllBySlot("explorer-file-badge").Count == 1);

            var tabBadge = Assert.Single(host.FindAllBySlot("tab-diagnostic-badge"));
            Assert.Equal("warning", tabBadge.GetAttribute("data-severity"));
            var treeBadge = Assert.Single(host.FindAllBySlot("explorer-file-badge"));
            Assert.Equal("warning", treeBadge.GetAttribute("data-severity"));

            // Expand Timeline accordion -> real Git commit history for GalleryModules.cs loads!
            Assert.False(shell.IsTimelineSectionExpanded);
            host.Click(Assert.Single(host.FindAllBySlot("timeline-header")));
            await ui.WaitUntilAsync(host, () => shell.ActiveTimelineCommits.Count >= 2, TimeSpan.FromSeconds(8));
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.IsTimelineSectionExpanded);
            var timelineItems = host.FindAllBySlot("timeline-item");
            Assert.True(timelineItems.Count >= 2);
            var timelineText = string.Join("\n", timelineItems.Select(CollectText));
            Assert.Contains("Add MediaBackend property", timelineText);
            Assert.Contains("Initial gallery modules", timelineText);

            // Open AGENTS.md -> Markdown heading fallback populates breadcrumb-symbol & status language shows Markdown.
            host.Click(host.FindAll(e => e.GetAttribute("aria-label") == mdPath).Single());
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument?.Path == mdPath);
            shell.ActiveEditor!.SetSelections([new AwA.Arc.Editor.TextSelection(6, 1, 6, 1)], "mouse");
            await ui.DrainUiAsync(host, shell);

            var mdSymbol = Assert.Single(host.FindAllBySlot("breadcrumb-symbol"));
            Assert.Equal("Architecture Notes", mdSymbol.GetAttribute("data-symbol-name"));
            Assert.Contains("Markdown", CollectText(Assert.Single(host.FindAllBySlot("status-language"))));

            // Switch to non-Git folder -> Timeline gracefully falls back to "暂无时间线记录".
            var nonGitDir = CreateTempDirectory("awacode-w9-nongit-").FullName;
            var plainPath = WriteFile(nonGitDir, "notes.txt", "hello world\n");
            await ui.PumpWhileWaitingAsync(host, shell.SwitchWorkspaceAsync(nonGitDir));
            await ui.WaitUntilAsync(host, () => !shell.GitStatus.IsRepository);
            await ui.DrainUiAsync(host, shell);

            host.Click(host.FindAll(e => e.GetAttribute("aria-label") == plainPath).Single());
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument?.Path == plainPath);
            await ui.DrainUiAsync(host, shell);

            var timelineEmpty = Assert.Single(host.FindAllBySlot("timeline-empty"));
            Assert.Contains(shell.L("timeline.empty"), CollectText(timelineEmpty));

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task Wave9_WorkbenchMotion_GeneratesArcSpringCss_AndRespectsMotionLevelDegradation() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            // 1. Baked Arc spring curves and dynamic stylesheet verification.
            Assert.StartsWith("linear(", WorkbenchMotion.SnappySpringEasing, StringComparison.Ordinal);
            Assert.StartsWith("linear(", WorkbenchMotion.SmoothSpringEasing, StringComparison.Ordinal);
            Assert.StartsWith("linear(", WorkbenchMotion.QuickSpringEasing, StringComparison.Ordinal);

            var css = WorkbenchMotion.BuildStyleSheet();
            Assert.Contains("--wb-ease-snappy: linear(", css, StringComparison.Ordinal);
            Assert.Contains("@keyframes wb-float-in", css, StringComparison.Ordinal);
            Assert.Contains("@keyframes wb-progress-indeterminate", css, StringComparison.Ordinal);
            Assert.Contains(".wb-motion-reduced", css, StringComparison.Ordinal);
            Assert.Contains(".wb-motion-off", css, StringComparison.Ordinal);

            Assert.Equal(string.Empty, WorkbenchMotion.MotionRootClass(ArcMotionLevel.Full));
            Assert.Equal("wb-motion-reduced", WorkbenchMotion.MotionRootClass(ArcMotionLevel.Reduced));
            Assert.Equal("wb-motion-off", WorkbenchMotion.MotionRootClass(ArcMotionLevel.Off));

            Assert.Contains("transition:transform", WorkbenchMotion.ChevronStyle(true, 14, ArcMotionLevel.Full), StringComparison.Ordinal);
            Assert.Contains("rotate(90deg)", WorkbenchMotion.ChevronStyle(true, 14, ArcMotionLevel.Full), StringComparison.Ordinal);
            Assert.DoesNotContain("transition:", WorkbenchMotion.ChevronStyle(true, 14, ArcMotionLevel.Off), StringComparison.Ordinal);

            // 2. Runtime ArcThemeManager.MotionLevel updates root modifier class cleanly with zero AwAUI diagnostics.
            var previousTheme = ArcThemeManager.Peek();
            var wsDir = CreateTempDirectory("awacode-w9-motion-").FullName;
            var profileDir = CreateTempDirectory("awacode-w9-motion-prof-").FullName;
            var appPath = WriteFile(wsDir, "App.cs", "class App {}\n");

            try
            {
                ArcThemeManager.Apply(previousTheme with { MotionLevel = ArcMotionLevel.Full });

                using var host = new ArcTestHost(1360, 840);
                var shell = new Workbench(new WorkbenchOptions
                {
                    DisplayLocaleOverride = "zh-CN",
                    InitialPath = appPath,
                    ProfileDirectory = profileDir,
                    IsWorkspaceTrusted = true,
                    DisableExtensionHost = true,
                    DisableConfigurationWatching = true,
                });
                host.Mount(shell);
                await ui.DrainUiAsync(host, shell);

                var wbRoot = host.FindAll(e => e.Classes.Contains("wb-root")).First();
                Assert.DoesNotContain("wb-motion-reduced", wbRoot.Classes);
                Assert.DoesNotContain("wb-motion-off", wbRoot.Classes);

                ArcThemeManager.Apply(ArcThemeManager.Peek() with { MotionLevel = ArcMotionLevel.Reduced });
                await ui.DrainUiAsync(host, shell);
                wbRoot = host.FindAll(e => e.Classes.Contains("wb-root")).First();
                Assert.Contains("wb-motion-reduced", wbRoot.Classes);

                ArcThemeManager.Apply(ArcThemeManager.Peek() with { MotionLevel = ArcMotionLevel.Off });
                await ui.DrainUiAsync(host, shell);
                wbRoot = host.FindAll(e => e.Classes.Contains("wb-root")).First();
                Assert.Contains("wb-motion-off", wbRoot.Classes);

                Assert.Empty(host.Diagnostics);
                host.Dispose();
                await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                ArcThemeManager.Apply(previousTheme);
            }
        });

    private static JsonObject LspRange(int sl, int sc, int el, int ec) => new()
    {
        ["start"] = new JsonObject { ["line"] = sl, ["character"] = sc },
        ["end"] = new JsonObject { ["line"] = el, ["character"] = ec },
    };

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

    public void Dispose()
    {
        foreach (var dir in tempDirectories)
        {
            try
            {
                if (dir.Exists)
                {
                    foreach (var file in dir.EnumerateFiles("*", SearchOption.AllDirectories))
                    {
                        try
                        {
                            if ((file.Attributes & FileAttributes.ReadOnly) != 0)
                                file.Attributes &= ~FileAttributes.ReadOnly;
                        }
                        catch { }
                    }
                    dir.Delete(recursive: true);
                }
            }
            catch { }
        }
    }

    private sealed class IntegrationLspTransport : ILanguageServerTransport
    {
        public Action<IntegrationLspServer>? ConfigureServer { get; set; }

        public Task<LanguageServerTransportConnection> StartAsync(
            LanguageServerDefinition definition,
            string workingDirectory,
            CancellationToken cancellation = default)
        {
            var c2s = new AnonymousPipeServerStream(PipeDirection.Out);
            var c2sClient = new AnonymousPipeClientStream(PipeDirection.In, c2s.GetClientHandleAsString());
            var s2c = new AnonymousPipeServerStream(PipeDirection.Out);
            var s2cClient = new AnonymousPipeClientStream(PipeDirection.In, s2c.GetClientHandleAsString());

            var server = new IntegrationLspServer(c2sClient, s2c);
            ConfigureServer?.Invoke(server);
            server.Start();

            var conn = new LanguageServerTransportConnection(
                input: s2cClient,
                output: c2s,
                processId: 94000,
                disposeAsync: async () =>
                {
                    await server.DisposeAsync().ConfigureAwait(false);
                    try { c2s.Dispose(); } catch { }
                    try { s2cClient.Dispose(); } catch { }
                });
            return Task.FromResult(conn);
        }
    }

    private sealed class IntegrationLspServer(Stream inputFromClient, Stream outputToClient) : IAsyncDisposable
    {
        private readonly Lock writeLock = new();
        private readonly CancellationTokenSource cts = new();
        private Task? readLoop;

        public Func<JsonElement, JsonArray>? OnDocumentSymbol { get; set; }
        public Func<JsonElement, JsonArray>? OnReferences { get; set; }

        public void Start() => readLoop = Task.Run(ReadLoopAsync);

        private async Task ReadLoopAsync()
        {
            var ct = cts.Token;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var body = await ReadFrameAsync(inputFromClient, ct).ConfigureAwait(false);
                    if (body is null)
                        break;

                    using var doc = JsonDocument.Parse(body);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("method", out var methodProp) || methodProp.ValueKind != JsonValueKind.String)
                        continue;

                    var method = methodProp.GetString()!;
                    var hasId = root.TryGetProperty("id", out var idEl);
                    var hasParams = root.TryGetProperty("params", out var paramsEl);

                    switch (method)
                    {
                        case "initialize" when hasId:
                            SendResult(idEl, new JsonObject
                            {
                                ["serverInfo"] = new JsonObject { ["name"] = "integration-lsp", ["version"] = "1.0" },
                                ["capabilities"] = new JsonObject
                                {
                                    ["textDocumentSync"] = new JsonObject
                                    {
                                        ["openClose"] = true,
                                        ["change"] = 2,
                                        ["save"] = new JsonObject { ["includeText"] = true },
                                    },
                                    ["documentSymbolProvider"] = true,
                                    ["referencesProvider"] = true,
                                },
                            });
                            break;

                        case "textDocument/documentSymbol" when hasId:
                            SendResult(idEl, OnDocumentSymbol?.Invoke(hasParams ? paramsEl : default) ?? new JsonArray());
                            break;

                        case "textDocument/references" when hasId:
                            SendResult(idEl, OnReferences?.Invoke(hasParams ? paramsEl : default) ?? new JsonArray());
                            break;

                        case "shutdown" when hasId:
                            SendResult(idEl, null);
                            break;

                        case "exit":
                            cts.Cancel();
                            break;
                    }
                }
            }
            catch
            {
            }
        }

        private void SendResult(JsonElement id, JsonNode? result)
        {
            var payload = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = JsonNode.Parse(id.GetRawText()),
                ["result"] = result,
            };
            var body = Encoding.UTF8.GetBytes(payload.ToJsonString());
            var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
            lock (writeLock)
            {
                try
                {
                    outputToClient.Write(header);
                    outputToClient.Write(body);
                    outputToClient.Flush();
                }
                catch { }
            }
        }

        private static async Task<string?> ReadFrameAsync(Stream stream, CancellationToken ct)
        {
            var headerBytes = new List<byte>(64);
            var one = new byte[1];
            while (true)
            {
                int n = await stream.ReadAsync(one, ct).ConfigureAwait(false);
                if (n <= 0)
                    return null;
                headerBytes.Add(one[0]);
                int c = headerBytes.Count;
                if (c >= 4 && headerBytes[c - 4] == '\r' && headerBytes[c - 3] == '\n' && headerBytes[c - 2] == '\r' && headerBytes[c - 1] == '\n')
                    break;
            }

            var headerText = Encoding.ASCII.GetString(headerBytes.ToArray());
            int contentLength = 0;
            foreach (var line in headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(line["Content-Length:".Length..].Trim(), out var parsed))
                {
                    contentLength = parsed;
                    break;
                }
            }
            if (contentLength <= 0)
                return null;

            var body = new byte[contentLength];
            int read = 0;
            while (read < contentLength)
            {
                int n = await stream.ReadAsync(body.AsMemory(read, contentLength - read), ct).ConfigureAwait(false);
                if (n <= 0)
                    return null;
                read += n;
            }
            return Encoding.UTF8.GetString(body);
        }

        public async ValueTask DisposeAsync()
        {
            try { cts.Cancel(); } catch { }
            try { outputToClient.Dispose(); } catch { }
            try { inputFromClient.Dispose(); } catch { }
            if (readLoop is not null)
            {
                try { await readLoop.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }
            }
            cts.Dispose();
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
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "AwA.Code.FullIntegration.UI",
        };
        thread.Start();
        return tcs.Task;
    }

    private sealed class UiTestContext : IDispatcher, IDisposable
    {
        private readonly int uiThreadId = Environment.CurrentManagedThreadId;
        private readonly BlockingCollection<Action> uiQueue = [];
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
            while ((shell.IsBusy || shell.IsGitBusy) && Environment.TickCount64 < deadline)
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

        public async Task<T> PumpWhileWaitingAsync<T>(ArcTestHost host, Task<T> task, TimeSpan? timeout = null)
        {
            activeHost = host;
            var result = await task.WaitAsync(timeout ?? TimeSpan.FromSeconds(10));
            await YieldOnUiAsync();
            host.Frame();
            return result;
        }

        public async Task PumpWhileWaitingAsync(ArcTestHost host, Task task, TimeSpan? timeout = null)
        {
            activeHost = host;
            await task.WaitAsync(timeout ?? TimeSpan.FromSeconds(10));
            await YieldOnUiAsync();
            host.Frame();
        }

        public async Task WaitUntilAsync(ArcTestHost host, Func<bool> condition, TimeSpan? timeout = null)
        {
            activeHost = host;
            var deadline = Environment.TickCount64 + (long)(timeout ?? TimeSpan.FromSeconds(8)).TotalMilliseconds;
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

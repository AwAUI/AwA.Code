using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Extensions;
using AwA.Code.Desktop;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class EditorTitleExtensionButtonTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-editor-title-ext-");
    private readonly IDispatcher? previousDispatcher = Reactive.CurrentThreadDispatcher;
    private readonly TestDispatcher queue = new();

    private string WorkspaceDir => Path.Combine(tempRoot.FullName, "workspace");
    private string ProfileDir => Path.Combine(tempRoot.FullName, "profile");
    private string PackagesDir => Path.Combine(tempRoot.FullName, "vsix");

    // Exact SVG patterns used by Anthropic.claude-code (1em dimensions + <title> + fill-rule)
    // and openai.chatgpt (quadratic Bezier curves + light/dark fills).
    private const string ClaudeStyleSvg =
        """<svg height="1em" style="flex:none;line-height:1" viewBox="0 0 24 24" width="1em" xmlns="http://www.w3.org/2000/svg"><title>Claude</title><path d="M4.709 15.955l4.72-2.647.08-.23-.08-.128H9.2l-.79-.048-2.698-.073-2.339-.097-2.266-.122-.571-.121L0 11.784l.055-.352.48-.321.686.06 1.52.103 2.278.158 1.652.097 2.449.255h.389l.055-.157-.134-.098-.103-.097-2.358-1.596-2.552-1.688-1.336-.972-.724-.491-.364-.462-.158-1.008.656-.722.881.06.225.061.893.686 1.908 1.476 2.491 1.833.365.304.145-.103.019-.073-.164-.274-1.355-2.446-1.446-2.49-.644-1.032-.17-.619a2.97 2.97 0 01-.104-.729L6.283.134 6.696 0l.996.134.42.364.62 1.414 1.002 2.229 1.555 3.03.456.898.243.832.091.255h.158V9.01l.128-1.706.237-2.095.23-2.695.08-.76.376-.91.747-.492.584.28.48.685-.067.444-.286 1.851-.559 2.903-.364 1.942h.212l.243-.242.985-1.306 1.652-2.064.73-.82.85-.904.547-.431h1.033l.76 1.129-.34 1.166-1.064 1.347-.881 1.142-1.264 1.7-.79 1.36.073.11.188-.02 2.856-.606 1.543-.28 1.841-.315.833.388.091.395-.328.807-1.969.486-2.309.462-3.439.813-.042.03.049.061 1.549.146.662.036h1.622l3.02.225.79.522.474.638-.079.485-1.215.62-1.64-.389-3.829-.91-1.312-.329h-.182v.11l1.093 1.068 2.006 1.81 2.509 2.33.127.578-.322.455-.34-.049-2.205-1.657-.851-.747-1.926-1.62h-.128v.17l.444.649 2.345 3.521.122 1.08-.17.353-.608.213-.668-.122-1.374-1.925-1.415-2.167-1.143-1.943-.14.08-.674 7.254-.316.37-.729.28-.607-.461-.322-.747.322-1.476.389-1.924.315-1.53.286-1.9.17-.632-.012-.042-.14.018-1.434 1.967-2.18 2.945-1.726 1.845-.414.164-.717-.37.067-.662.401-.589 2.388-3.036 1.44-1.882.93-1.086-.006-.158h-.055L4.132 18.56l-1.13.146-.487-.456.061-.746.231-.243 1.908-1.312-.006.006z" fill="#D97757" fill-rule="nonzero"></path></svg>""";

    private const string BlossomDarkSvg =
        """<svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" fill="none" viewBox="0 0 24 24"><path d="M13.798 23.976a5.7 5.7 0 0 1-2.26-.456 6.1 6.1 0 0 1-1.903-1.27 5.7 5.7 0 0 1-1.88.311 5.75 5.75 0 0 1-2.95-.79 6.2 6.2 0 0 1-2.188-2.159q-.81-1.366-.809-3.045 0-.695.19-1.51a6.4 6.4 0 0 1-1.475-2.038A5.95 5.95 0 0 1 0 10.573Q0 9.278.547 8.08q.547-1.2 1.523-2.062a5.5 5.5 0 0 1 2.307-1.223A5.7 5.7 0 0 1 5.472 2.35 6.1 6.1 0 0 1 7.565.623 5.8 5.8 0 0 1 10.206 0q1.19 0 2.26.456a6.1 6.1 0 0 1 1.903 1.27 5.7 5.7 0 0 1 1.88-.311q1.594 0 2.95.79a6 6 0 0 1 2.165 2.159q.832 1.366.832 3.045 0 .695-.19 1.51a6.3 6.3 0 0 1 1.475 2.062q.523 1.15.523 2.422a5.9 5.9 0 0 1-.547 2.493q-.547 1.2-1.546 2.086a5.4 5.4 0 0 1-2.284 1.199 5.56 5.56 0 0 1-1.118 2.445 5.9 5.9 0 0 1-2.07 1.727 5.8 5.8 0 0 1-2.64.623z" fill="white" /></svg>""";

    private const string BlossomLightSvg =
        """<svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" fill="none" viewBox="0 0 24 24"><path d="M13.795 23.856q-1.188 0-2.256-.448a6.1 6.1 0 0 1-1.9-1.247 5.8 5.8 0 0 1-1.875.306 5.8 5.8 0 0 1-2.944-.777 6.1 6.1 0 0 1-2.184-2.12q-.807-1.34-.808-2.99 0-.682.19-1.482a6.3 6.3 0 0 1-1.472-2.002 5.76 5.76 0 0 1 .024-4.85q.546-1.177 1.52-2.024a5.5 5.5 0 0 1 2.303-1.2z" fill="black" /></svg>""";

    private const string SasRunDarkSvg =
        """<svg xmlns="http://www.w3.org/2000/svg" width="16" height="16" viewBox="0 0 16 16"><path d="M4 3l9 5-9 5z" fill="#89D185"/></svg>""";

    private const string SasRunLightSvg =
        """<svg xmlns="http://www.w3.org/2000/svg" width="16" height="16" viewBox="0 0 16 16"><path d="M4 3l9 5-9 5z" fill="#388A34"/></svg>""";

    public EditorTitleExtensionButtonTests()
    {
        Reactive.CurrentThreadDispatcher = queue;
        Directory.CreateDirectory(WorkspaceDir);
        Directory.CreateDirectory(ProfileDir);
        Directory.CreateDirectory(PackagesDir);
    }

    [Fact]
    public void EditorTitleRendersPackageSvgIconsWithThemeSwitchingConfigTogglingAndWelcomeTabSupport()
    {
        var mdFile = Path.Combine(WorkspaceDir, "CHANGELOG.md");
        File.WriteAllText(mdFile, "# Changelog\n");

        var claudeVsix = CreateClaudeLikeVsix("anthropic.claude-demo-1.0.0.vsix");
        var codexVsix = CreateCodexLikeVsix("openai.codex-demo-1.0.0.vsix");

        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = WorkspaceDir,
            ProfileDirectory = ProfileDir,
            DisableExtensionHost = true,
        });
        host.Mount(shell);
        DrainUi(host, shell);

        var installedClaude = RunAndPump(host, () => shell.InstallVsixAsync(claudeVsix));
        Assert.True(installedClaude.Succeeded, installedClaude.FailureMessage);
        Assert.True(RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(installedClaude.Extension!.ExtensionId)).Succeeded);

        var installedCodex = RunAndPump(host, () => shell.InstallVsixAsync(codexVsix));
        Assert.True(installedCodex.Succeeded, installedCodex.FailureMessage);
        Assert.True(RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(installedCodex.Extension!.ExtensionId)).Succeeded);

        // Even on the initial Welcome tab (before opening a file), unconditional/config editor/title buttons render.
        var welcomeButtons = host.FindAllBySlot("tabstrip-ext-action");
        Assert.Contains(welcomeButtons, b => b.GetAttribute("data-command") == "claude-vscode.editor.openLast");
        Assert.Contains(welcomeButtons, b => b.GetAttribute("data-command") == "chatgpt.openSidebar");

        // Open CHANGELOG.md -> both Claude (!config.claudeCode.useTerminal) and Codex (unconditional) register in editor/title.
        ClickByAriaLabel(host, shell, mdFile);
        Assert.Equal("CHANGELOG.md", shell.ActiveDocument?.Name);

        var extButtons = host.FindAllBySlot("tabstrip-ext-action");
        Assert.Contains(extButtons, b => b.GetAttribute("data-command") == "claude-vscode.editor.openLast");
        Assert.DoesNotContain(extButtons, b => b.GetAttribute("data-command") == "claude-vscode.terminal.open");
        Assert.Contains(extButtons, b => b.GetAttribute("data-command") == "chatgpt.openSidebar");

        // Verify both buttons render true package SVG icons (NOT fallback codicon circles!) and dark theme selects blossom-white.svg.
        var claudeBtn = extButtons.Single(b => b.GetAttribute("data-command") == "claude-vscode.editor.openLast");
        var codexBtn = extButtons.Single(b => b.GetAttribute("data-command") == "chatgpt.openSidebar");
        Assert.Equal("svg", FindDescendantAttribute(claudeBtn, "data-ext-icon-kind"));
        Assert.Equal("resources/claude-logo.svg", FindDescendantAttribute(claudeBtn, "data-ext-icon-path"));
        Assert.Equal("svg", FindDescendantAttribute(codexBtn, "data-ext-icon-kind"));
        Assert.Equal("resources/blossom-white.svg", FindDescendantAttribute(codexBtn, "data-ext-icon-path"));

        // Switching to Light theme immediately switches Codex icon to resources/blossom-black.svg.
        shell.ApplyLiveThemeOverrideOnUi("Default Light Modern");
        host.Frame();
        codexBtn = host.FindAllBySlot("tabstrip-ext-action").Single(b => b.GetAttribute("data-command") == "chatgpt.openSidebar");
        Assert.Equal("resources/blossom-black.svg", FindDescendantAttribute(codexBtn, "data-ext-icon-path"));

        // Toggling config.claudeCode.useTerminal reactively swaps editor.openLast -> terminal.open.
        shell.ApplyConfigurationContextKeys(new Dictionary<string, ContextValue>(StringComparer.Ordinal)
        {
            ["claudeCode.useTerminal"] = true,
        });
        host.Frame();
        DrainUi(host, shell);

        extButtons = host.FindAllBySlot("tabstrip-ext-action");
        Assert.DoesNotContain(extButtons, b => b.GetAttribute("data-command") == "claude-vscode.editor.openLast");
        Assert.Contains(extButtons, b => b.GetAttribute("data-command") == "claude-vscode.terminal.open");
        Assert.Empty(host.Diagnostics);
    }

    [Fact]
    public void EditorTitleRunRendersSingleSasButtonWithRegexWhenAndEnablementAndSplitMenuWhenMultipleRunnersMatch()
    {
        var sasFile = Path.Combine(WorkspaceDir, "F1.sas");
        var pyFile = Path.Combine(WorkspaceDir, "script.py");
        File.WriteAllText(sasFile, "proc print data=sashelp.class;\nrun;\n");
        File.WriteAllText(pyFile, "print('hi')\n");

        var sasVsix = CreateSasRunVsix("sas.sas-demo-1.0.0.vsix");
        var pyVsix = CreateMultiRunnerVsix("py.runner-demo-1.0.0.vsix");

        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = WorkspaceDir,
            ProfileDirectory = ProfileDir,
            DisableExtensionHost = true,
        });
        host.Mount(shell);
        DrainUi(host, shell);

        var installedSas = RunAndPump(host, () => shell.InstallVsixAsync(sasVsix));
        Assert.True(installedSas.Succeeded, installedSas.FailureMessage);
        Assert.True(RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(installedSas.Extension!.ExtensionId)).Succeeded);

        var installedPy = RunAndPump(host, () => shell.InstallVsixAsync(pyVsix));
        Assert.True(installedPy.Succeeded, installedPy.FailureMessage);
        Assert.True(RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(installedPy.Extension!.ExtensionId)).Succeeded);

        // Opening F1.sas activates SAS language + SAS.runSelected in editor/title/run (no 'group' required, regex '=~' supported).
        ClickByAriaLabel(host, shell, sasFile);
        Assert.Equal("F1.sas", shell.ActiveDocument?.Name);

        var runBtn = Assert.Single(host.FindAllBySlot("tabstrip-ext-action"), b => b.GetAttribute("data-command") == "SAS.runSelected");
        Assert.Equal(MenuIds.EditorTitleRun, runBtn.GetAttribute("data-menu-id"));
        Assert.Equal("svg", FindDescendantAttribute(runBtn, "data-ext-icon-kind"));
        Assert.Equal("icons/dark/submitSASCode.svg", FindDescendantAttribute(runBtn, "data-ext-icon-path"));
        Assert.Null(runBtn.GetAttribute("data-disabled"));
        Assert.Empty(host.FindAllBySlot("tabstrip-ext-run-dropdown"));

        // Enablement '!SAS.running' disables (rather than hides) the button while SAS is running.
        using (var runningJson = JsonDocument.Parse("""["SAS.running", true]"""))
        {
            shell.SetExtensionContextOnUi(1, [.. runningJson.RootElement.EnumerateArray()]);
        }
        host.Frame();
        runBtn = Assert.Single(host.FindAllBySlot("tabstrip-ext-action"), b => b.GetAttribute("data-command") == "SAS.runSelected");
        Assert.Equal("true", runBtn.GetAttribute("data-disabled"));

        // Setting SAS.hideRunMenuItem hides the button via 'when'.
        using (var hideJson = JsonDocument.Parse("""["SAS.hideRunMenuItem", true]"""))
        {
            shell.SetExtensionContextOnUi(1, [.. hideJson.RootElement.EnumerateArray()]);
        }
        host.Frame();
        Assert.DoesNotContain(host.FindAllBySlot("tabstrip-ext-action"), b => b.GetAttribute("data-command") == "SAS.runSelected");

        // Opening script.py matches 2 commands in editor/title/run via resourceLangId == python && shellExecutionSupported -> split button!
        ClickByAriaLabel(host, shell, pyFile);
        Assert.Equal("script.py", shell.ActiveDocument?.Name);

        var pyPrimary = Assert.Single(host.FindAllBySlot("tabstrip-ext-action"), b => b.GetAttribute("data-menu-id") == MenuIds.EditorTitleRun);
        Assert.Equal("py.runFile", pyPrimary.GetAttribute("data-command"));
        var dropdownTrigger = Assert.Single(host.FindAllBySlot("tabstrip-ext-run-dropdown"));

        // Clicking the chevron opens the split run menu with both run commands.
        host.Click(dropdownTrigger);
        host.Frame();
        var menuItems = host.FindAllBySlot("tabstrip-ext-menu-item");
        Assert.Equal(["py.runFile", "py.debugFile"], menuItems.Select(e => e.GetAttribute("data-command") ?? "").ToArray());

        // Clicking py.debugFile closes the dropdown and promotes py.debugFile as the preferred primary runner for python.
        var debugItem = menuItems.Single(e => e.GetAttribute("data-command") == "py.debugFile");
        host.Click(debugItem);
        host.Frame();
        DrainUi(host, shell);
        Assert.Empty(host.FindAllBySlot("tabstrip-ext-menu-item"));
        pyPrimary = Assert.Single(host.FindAllBySlot("tabstrip-ext-action"), b => b.GetAttribute("data-menu-id") == MenuIds.EditorTitleRun);
        Assert.Equal("py.debugFile", pyPrimary.GetAttribute("data-command"));
        Assert.Empty(host.Diagnostics);
    }

    [Fact]
    public void EditorTitleSubmenuAndViewTitleRegexActionsRegisterAndRenderProperly()
    {
        var mdFile = Path.Combine(WorkspaceDir, "README.md");
        File.WriteAllText(mdFile, "# Demo\n");

        var vsixPath = Path.Combine(PackagesDir, "acme.submenu-viewtitle-1.0.0.vsix");
        if (File.Exists(vsixPath)) File.Delete(vsixPath);

        const string packageJson = """
            {
              "name": "submenu-viewtitle",
              "publisher": "acme",
              "version": "1.0.0",
              "displayName": "Submenu and ViewTitle Demo",
              "engines": { "vscode": "^1.94.0" },
              "contributes": {
                "commands": [
                  { "command": "acme.sub.one", "title": "Sub Action One", "icon": "$(play)" },
                  { "command": "acme.sub.two", "title": "Sub Action Two", "icon": "$(beaker)" },
                  { "command": "acme.view.history", "title": "Session History", "icon": "$(history)" }
                ],
                "submenus": [
                  { "id": "acme.editorSub", "label": "Acme Tools", "icon": { "light": "resources/claude-logo.svg", "dark": "resources/claude-logo.svg" } }
                ],
                "views": {
                  "explorer": [
                    { "id": "claudeVSCodeSidebarMain", "name": "Claude Sidebar" }
                  ]
                },
                "menus": {
                  "editor/title": [
                    { "submenu": "acme.editorSub", "group": "navigation@1", "when": "resourceLangId == markdown" }
                  ],
                  "acme.editorSub": [
                    { "command": "acme.sub.one", "group": "1_a@1" },
                    { "command": "acme.sub.two", "group": "2_b@1" }
                  ],
                  "view/title": [
                    { "command": "acme.view.history", "group": "navigation@1", "when": "view =~ /^claudeVSCodeSidebar/ && acme.showHistory" }
                  ]
                }
              }
            }
            """;

        using (var archive = ZipFile.Open(vsixPath, ZipArchiveMode.Create))
        {
            WriteEntry(archive, "extension/package.json", packageJson);
            WriteEntry(archive, "extension/resources/claude-logo.svg", ClaudeStyleSvg);
        }

        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = WorkspaceDir,
            ProfileDirectory = ProfileDir,
            DisableExtensionHost = true,
        });
        host.Mount(shell);
        DrainUi(host, shell);

        var installed = RunAndPump(host, () => shell.InstallVsixAsync(vsixPath));
        Assert.True(installed.Succeeded, installed.FailureMessage);
        Assert.True(RunAndPump(host, () => shell.TrustAndEnableExtensionAsync(installed.Extension!.ExtensionId)).Succeeded);

        // Open README.md -> editor/title submenu renders with package SVG icon and opens its dropdown items.
        ClickByAriaLabel(host, shell, mdFile);
        var submenuBtn = Assert.Single(host.FindAllBySlot("tabstrip-ext-submenu"));
        Assert.Equal("acme.editorSub", submenuBtn.GetAttribute("data-submenu-id"));
        Assert.Equal("svg", FindDescendantAttribute(submenuBtn, "data-ext-icon-kind"));

        host.Click(submenuBtn);
        host.Frame();
        var subItems = host.FindAllBySlot("tabstrip-ext-menu-item");
        Assert.Equal(["acme.sub.one", "acme.sub.two"], subItems.Select(e => e.GetAttribute("data-command") ?? "").ToArray());

        // view/title button is hidden until acme.showHistory context key is set, then matches via regex 'view =~ /^claudeVSCodeSidebar/'.
        Assert.Empty(host.FindAllBySlot("ext-view-title-action"));
        using (var ctxJson = JsonDocument.Parse("""["acme.showHistory", true]"""))
        {
            shell.SetExtensionContextOnUi(1, [.. ctxJson.RootElement.EnumerateArray()]);
        }
        host.Frame();

        var viewBtn = Assert.Single(host.FindAllBySlot("ext-view-title-action"));
        Assert.Equal("acme.view.history", viewBtn.GetAttribute("data-command"));
        Assert.Equal("claudeVSCodeSidebarMain", viewBtn.GetAttribute("data-view-id"));
        Assert.Empty(host.Diagnostics);
    }

    [Fact]
    public async Task LegacyV3StateWithoutCommandIconLightDarkHydratesFromPackageJsonOnLoad()
    {
        var codexVsix = CreateCodexLikeVsix("openai.codex-hydrate-1.0.0.vsix");
        using (var manager = new LocalVsixExtensionManager(new VsixProfileOptions { ProfileDirectory = ProfileDir }))
        {
            var res = await manager.InstallAsync(codexVsix, new VsixInstallOptions { EnableOnInstall = true });
            Assert.True(res.Succeeded, res.FailureMessage);
        }

        // Simulate a pre-fix schema v3 state.json that only stored Icon (dark) with IconLight/IconDark null.
        var statePath = Path.Combine(ProfileDir, "state.json");
        var loaded = await ProfileStateStore.LoadAndRecoverAsync(ProfileDir, default);
        var ext = Assert.Single(loaded.State.Extensions);
        var strippedCommands = ext.Manifest.Commands
            .Select(c => c with { IconLight = null, IconDark = null })
            .ToArray();
        await ProfileStateStore.SaveAtomicAsync(
            ProfileDir,
            loaded.State with { Extensions = [ext with { Manifest = ext.Manifest with { Commands = strippedCommands } }] },
            default);

        using (var reloadedManager = new LocalVsixExtensionManager(new VsixProfileOptions { ProfileDirectory = ProfileDir }))
        {
            var snap = await reloadedManager.LoadAsync();
            var cmd = snap.FindAvailableCommand("chatgpt.openSidebar");
            Assert.NotNull(cmd);
            Assert.Equal("resources/blossom-black.svg", cmd!.IconLight);
            Assert.Equal("resources/blossom-white.svg", cmd.IconDark);
        }
    }

    private string CreateClaudeLikeVsix(string fileName)
    {
        var vsixPath = Path.Combine(PackagesDir, fileName);
        if (File.Exists(vsixPath)) File.Delete(vsixPath);

        const string packageJson = """
            {
              "name": "claude-demo",
              "publisher": "anthropic",
              "version": "1.0.0",
              "displayName": "Claude Code Demo",
              "engines": { "vscode": "^1.94.0" },
              "contributes": {
                "configuration": {
                  "title": "Claude Code",
                  "properties": {
                    "claudeCode.useTerminal": {
                      "type": "boolean",
                      "default": false
                    }
                  }
                },
                "commands": [
                  {
                    "command": "claude-vscode.editor.openLast",
                    "title": "Claude Code: Open",
                    "icon": { "light": "resources/claude-logo.svg", "dark": "resources/claude-logo.svg" }
                  },
                  {
                    "command": "claude-vscode.terminal.open",
                    "title": "Claude Code: Open in Terminal",
                    "icon": { "light": "resources/claude-logo.svg", "dark": "resources/claude-logo.svg" }
                  }
                ],
                "menus": {
                  "editor/title": [
                    { "command": "claude-vscode.editor.openLast", "when": "!config.claudeCode.useTerminal", "group": "navigation" },
                    { "command": "claude-vscode.terminal.open", "when": "config.claudeCode.useTerminal", "group": "navigation" }
                  ]
                }
              }
            }
            """;

        using var archive = ZipFile.Open(vsixPath, ZipArchiveMode.Create);
        WriteEntry(archive, "extension/package.json", packageJson);
        WriteEntry(archive, "extension/resources/claude-logo.svg", ClaudeStyleSvg);
        return vsixPath;
    }

    private string CreateCodexLikeVsix(string fileName)
    {
        var vsixPath = Path.Combine(PackagesDir, fileName);
        if (File.Exists(vsixPath)) File.Delete(vsixPath);

        const string packageJson = """
            {
              "name": "codex-demo",
              "publisher": "openai",
              "version": "1.0.0",
              "displayName": "Codex Demo",
              "engines": { "vscode": "^1.96.0" },
              "contributes": {
                "commands": [
                  {
                    "command": "chatgpt.openSidebar",
                    "title": "Open Codex Sidebar",
                    "category": "Codex",
                    "icon": { "light": "resources/blossom-black.svg", "dark": "resources/blossom-white.svg" }
                  }
                ],
                "menus": {
                  "editor/title": [
                    { "command": "chatgpt.openSidebar", "group": "navigation" }
                  ]
                }
              }
            }
            """;

        using var archive = ZipFile.Open(vsixPath, ZipArchiveMode.Create);
        WriteEntry(archive, "extension/package.json", packageJson);
        WriteEntry(archive, "extension/resources/blossom-white.svg", BlossomDarkSvg);
        WriteEntry(archive, "extension/resources/blossom-black.svg", BlossomLightSvg);
        return vsixPath;
    }

    private string CreateSasRunVsix(string fileName)
    {
        var vsixPath = Path.Combine(PackagesDir, fileName);
        if (File.Exists(vsixPath)) File.Delete(vsixPath);

        const string packageJson = """
            {
              "name": "sas-demo",
              "publisher": "sas",
              "version": "1.0.0",
              "displayName": "SAS Demo",
              "engines": { "vscode": "^1.85.0" },
              "contributes": {
                "languages": [
                  { "id": "sas", "extensions": [".sas"] }
                ],
                "commands": [
                  {
                    "command": "SAS.runSelected",
                    "title": "Run Selected or All SAS Code",
                    "enablement": "!SAS.running",
                    "icon": { "light": "icons/light/submitSASCode.svg", "dark": "icons/dark/submitSASCode.svg" }
                  }
                ],
                "menus": {
                  "editor/title/run": [
                    {
                      "when": "(editorLangId == sas || (editorLangId =~ /^(python|r|sql)$/ && resourceScheme =~ /^sas(Content|Server).*/)) && !SAS.hideRunMenuItem",
                      "command": "SAS.runSelected"
                    }
                  ]
                }
              }
            }
            """;

        using var archive = ZipFile.Open(vsixPath, ZipArchiveMode.Create);
        WriteEntry(archive, "extension/package.json", packageJson);
        WriteEntry(archive, "extension/icons/dark/submitSASCode.svg", SasRunDarkSvg);
        WriteEntry(archive, "extension/icons/light/submitSASCode.svg", SasRunLightSvg);
        return vsixPath;
    }

    private string CreateMultiRunnerVsix(string fileName)
    {
        var vsixPath = Path.Combine(PackagesDir, fileName);
        if (File.Exists(vsixPath)) File.Delete(vsixPath);

        const string packageJson = """
            {
              "name": "runner-demo",
              "publisher": "py",
              "version": "1.0.0",
              "displayName": "Python Runner Demo",
              "engines": { "vscode": "^1.85.0" },
              "contributes": {
                "commands": [
                  { "command": "py.runFile", "title": "Run Python File", "icon": "$(play)" },
                  { "command": "py.debugFile", "title": "Debug Python File", "icon": "$(debug-alt)" }
                ],
                "menus": {
                  "editor/title/run": [
                    { "command": "py.runFile", "group": "navigation@0", "when": "resourceLangId == python && !isInDiffEditor && shellExecutionSupported" },
                    { "command": "py.debugFile", "group": "1_debug@1", "when": "resourceLangId == python && !isInDiffEditor && shellExecutionSupported" }
                  ]
                }
              }
            }
            """;

        using var archive = ZipFile.Open(vsixPath, ZipArchiveMode.Create);
        WriteEntry(archive, "extension/package.json", packageJson);
        return vsixPath;
    }

    private static string? FindDescendantAttribute(Element root, string attrName)
    {
        var stack = new Stack<Element>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            if (cur.GetAttribute(attrName) is { Length: > 0 } val)
                return val;
            foreach (var child in cur.Children)
                stack.Push(child);
        }
        return null;
    }

    private static void WriteEntry(ZipArchive archive, string path, string content)
    {
        var entry = archive.CreateEntry(path, CompressionLevel.Fastest);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(content);
    }

    private void DrainUi(ArcTestHost host, Workbench shell)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (shell.IsBusy || queue.Actions.Count > 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out draining Workbench UI queue.");
            if (queue.Actions.TryTake(out var action, TimeSpan.FromMilliseconds(20)))
            {
                action();
                host.Frame();
            }
        }
        host.AdvanceClock(50);
    }

    private T RunAndPump<T>(ArcTestHost host, Func<Task<T>> work)
    {
        var task = Task.Run(work);
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!task.IsCompleted)
        {
            Assert.True(DateTime.UtcNow < deadline, "Async Workbench operation timed out.");
            if (queue.Actions.TryTake(out var action, TimeSpan.FromMilliseconds(20)))
            {
                action();
                host.Frame();
            }
        }
        while (queue.Actions.TryTake(out var action))
        {
            action();
            host.Frame();
        }
        return task.GetAwaiter().GetResult();
    }

    private static Element? FindByAriaLabel(ArcTestHost host, string label) =>
        host.FindAll(e => e.GetAttribute("aria-label") == label).LastOrDefault();

    private void ClickByAriaLabel(ArcTestHost host, Workbench shell, string label)
    {
        var target = FindByAriaLabel(host, label);
        Assert.NotNull(target);
        host.Click(target!);
        DrainUi(host, shell);
    }

    public void Dispose()
    {
        Reactive.CurrentThreadDispatcher = previousDispatcher;
        queue.Actions.Dispose();
        try { tempRoot.Delete(true); } catch { }
    }

    private sealed class TestDispatcher : IDispatcher
    {
        private readonly int owner = Environment.CurrentManagedThreadId;
        public readonly BlockingCollection<Action> Actions = new();
        public bool CheckAccess() => Environment.CurrentManagedThreadId == owner;
        public void Post(Action action) => Actions.Add(action);
    }
}

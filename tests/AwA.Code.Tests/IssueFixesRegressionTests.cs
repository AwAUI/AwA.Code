using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Foundation;
using AwA.Code.Desktop;
using AwA.Code.Desktop.Foundation;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;

namespace AwA.Code.Tests;

public sealed class IssueFixesRegressionTests
{
    [Fact]
    public async Task EmptyWindowStartupDoesNotInheritProcessWorkingDirectoryForWorkspaceTrust()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var profileDir = Path.Combine(tempRoot, "profile");
            var options = new WorkbenchOptions
            {
                InitialPath = null,
                StartEmptyWindow = true,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                EnableWorkspaceTrustStartupPrompt = true,
                EnableFirstRunImportPrompt = false,
                EnableAutoUpdateChecks = false,
            };

            await using var workbench = new Workbench(options);
            Assert.Null(workbench.WorkspaceFolderPath);
            Assert.Null(workbench.InitialWorkspaceTargetPathForReuse);
            Assert.Null(workbench.GetCurrentWorkspaceTrustRoot());
            Assert.Empty(workbench.ConfigurationSnapshot.WorkspaceFolders);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task SecondaryInstanceReusesExistingWindowForSameFolderAndOpensEmptyWindowWhenNoFolderSpecified()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var profileDir = Path.Combine(tempRoot, "profile");
            var projectA = Path.Combine(tempRoot, "ProjectA");
            var projectB = Path.Combine(tempRoot, "ProjectB");
            Directory.CreateDirectory(projectA);
            Directory.CreateDirectory(projectB);

            var baseOptions = new WorkbenchOptions
            {
                InitialPath = projectA,
                StartEmptyWindow = false,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                EnableWorkspaceTrustStartupPrompt = false,
                EnableFirstRunImportPrompt = false,
                EnableAutoUpdateChecks = false,
                IsWorkspaceTrusted = true,
            };

            await using var scope = WorkbenchCompositionRoot.CreateApplicationScope();
            var coordinator = new MultiWindowCoordinator(scope, baseOptions);
            List<Workbench> focused = [];
            List<WorkbenchOptions> spawnedOptions = [];
            List<Workbench> spawnedWorkbenches = [];
            coordinator.WindowFocusOverride = (wb, _) => focused.Add(wb);
            coordinator.WindowSpawnerOverride = opts =>
            {
                spawnedOptions.Add(opts);
                var wb = new Workbench(opts);
                spawnedWorkbenches.Add(wb);
                return Task.FromResult<Workbench?>(wb);
            };

            var primary = new Workbench(baseOptions with { ApplicationScope = scope });
            coordinator.RegisterWindow(primary);

            // 1. Secondary launch with same folder (with trailing separator) focuses existing window, no duplicate (#35).
            var projectAWithTrailing = projectA + Path.DirectorySeparatorChar;
            Assert.True(await coordinator.HandleSecondaryInstanceArgumentsAsync([projectAWithTrailing]));
            Assert.Empty(spawnedWorkbenches);
            Assert.Single(focused);
            Assert.Same(primary, focused[0]);

            // 2. Secondary launch with NO arguments while workspace is open spawns an empty new window (#36).
            Assert.True(await coordinator.HandleSecondaryInstanceArgumentsAsync([]));
            Assert.Single(spawnedWorkbenches);
            Assert.True(spawnedOptions[0].StartEmptyWindow);
            Assert.Null(spawnedOptions[0].InitialPath);
            Assert.Null(spawnedWorkbenches[0].GetCurrentWorkspaceTrustRoot());
            Assert.Equal(2, coordinator.OpenWindowCount);

            // 3. Explicit --new-window without folder also opens a new empty window (#36, #37).
            Assert.True(await coordinator.HandleSecondaryInstanceArgumentsAsync(["--new-window"]));
            Assert.Equal(2, spawnedWorkbenches.Count);
            Assert.True(spawnedOptions[1].StartEmptyWindow);
            Assert.Null(spawnedWorkbenches[1].GetCurrentWorkspaceTrustRoot());

            // 4. Secondary launch with a DIFFERENT folder opens a new window for ProjectB (#35).
            Assert.True(await coordinator.HandleSecondaryInstanceArgumentsAsync(["--new-window", projectB]));
            Assert.Equal(3, spawnedWorkbenches.Count);
            Assert.Equal(Path.GetFullPath(projectB), spawnedOptions[2].InitialPath);

            // 5. Opening ProjectB again reuses and focuses ProjectB's window (#35).
            focused.Clear();
            Assert.True(await coordinator.HandleSecondaryInstanceArgumentsAsync([projectB]));
            Assert.Equal(3, spawnedWorkbenches.Count);
            Assert.Single(focused);
            Assert.Same(spawnedWorkbenches[2], focused[0]);

            // 6. Selecting ProjectA from Recent list inside ProjectB's window focuses ProjectA instead of duplicating (#35).
            focused.Clear();
            spawnedWorkbenches[2].OpenRecentEntryOnUi(new RecentWorkspaceEntry(
                projectA,
                "ProjectA",
                tempRoot,
                RecentEntryKind.Folder,
                DateTimeOffset.UtcNow,
                false));
            Assert.Single(focused);
            Assert.Same(primary, focused[0]);

            await coordinator.DrainAllWorkbenchesAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task CodeApplicationQueuesAndPumpsSecondaryInstanceActivationsOnceReady()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var profileDir = Path.Combine(tempRoot, "profile");
            var projectA = Path.Combine(tempRoot, "ProjectA");
            Directory.CreateDirectory(projectA);

            var baseOptions = new WorkbenchOptions
            {
                InitialPath = projectA,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                EnableWorkspaceTrustStartupPrompt = false,
                EnableFirstRunImportPrompt = false,
                EnableAutoUpdateChecks = false,
                IsWorkspaceTrusted = true,
            };

            await using var scope = WorkbenchCompositionRoot.CreateApplicationScope();
            var coordinator = new MultiWindowCoordinator(scope, baseOptions);
            List<Workbench> spawned = [];
            coordinator.WindowSpawnerOverride = opts =>
            {
                var wb = new Workbench(opts);
                spawned.Add(wb);
                return Task.FromResult<Workbench?>(wb);
            };

            var primary = new Workbench(baseOptions with { ApplicationScope = scope });
            coordinator.RegisterWindow(primary);

            var app = new CodeApplication();
            app.ConfigureOptionsForTesting(baseOptions);
            app.AttachForTesting(scope, coordinator, primary);

            // Deliver before ready -> buffered until MarkExternalActivationReadyForTesting().
            app.DeliverSecondaryInstanceForTesting([]);
            Assert.Empty(spawned);

            app.MarkExternalActivationReadyForTesting();
            await app.LastExternalActivationTaskForTesting.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Single(spawned);
            Assert.Null(spawned[0].GetCurrentWorkspaceTrustRoot());
            Assert.True(app.DrainShutdownOnExit(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void SingleInstanceForwardingResolvesRelativePathsAndScopesAppIdByProfile()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var subDir = Path.Combine(tempRoot, "workspace");
            Directory.CreateDirectory(subDir);

            var forwarded = WorkbenchOptions.PrepareArgumentsForSingleInstanceForwarding(
                ["-g", "src/App.cs:42:5", "--diff", "a.txt", "b.txt", "."],
                subDir);

            Assert.Equal("-g", forwarded[0]);
            Assert.Equal($"{Path.Combine(subDir, "src", "App.cs")}:42:5", forwarded[1]);
            Assert.Equal("--diff", forwarded[2]);
            Assert.Equal(Path.Combine(subDir, "a.txt"), forwarded[3]);
            Assert.Equal(Path.Combine(subDir, "b.txt"), forwarded[4]);
            Assert.Equal(subDir, forwarded[5]);

            Assert.Equal("com.awa.code", WorkbenchOptions.BuildSingleInstanceAppId(WorkbenchOptions.DefaultApplicationProfileDirectory));
            var customId1 = WorkbenchOptions.BuildSingleInstanceAppId(Path.Combine(tempRoot, "profile-1"));
            var customId2 = WorkbenchOptions.BuildSingleInstanceAppId(Path.Combine(tempRoot, "profile-2"));
            Assert.StartsWith("com.awa.code.", customId1, StringComparison.Ordinal);
            Assert.NotEqual("com.awa.code", customId1);
            Assert.NotEqual(customId1, customId2);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task LightModernThemeRendersLightSurfacesAndReadableTextInSettingsDebugScmAndContextMenu()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var profileDir = Path.Combine(tempRoot, "profile");
            var workspaceDir = Path.Combine(tempRoot, "repo");
            Directory.CreateDirectory(profileDir);
            Directory.CreateDirectory(workspaceDir);
            var sampleFile = Path.Combine(workspaceDir, "main.cs");
            File.WriteAllText(sampleFile, "Console.WriteLine(\"hi\");\n");
            File.WriteAllText(
                Path.Combine(profileDir, "settings.json"),
                """{ "workbench.colorTheme": "Default Light Modern" }""");

            var options = new WorkbenchOptions
            {
                InitialPath = workspaceDir,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                EnableWorkspaceTrustStartupPrompt = false,
                EnableFirstRunImportPrompt = false,
                EnableAutoUpdateChecks = false,
                IsWorkspaceTrusted = true,
                InitialSidebarView = "debug",
            };

            using var host = new ArcTestHost(width: 1280, height: 800);
            await using var wb = new Workbench(options);
            host.Mount(wb);
            wb.SetTransientPreviewColorThemeOnUi("Default Light Modern");
            host.Frame();
            host.AdvanceClock(250);
            host.Frame();

            var pngDir = Environment.GetEnvironmentVariable("AWACODE_SAVE_LIGHT_THEME_PNG_DIR");

            // 1. Debug panel: config selector, launch.json card, and breakpoint checkboxes must be light (not #252526).
            var debugConfig = host.FindAll(e => e.GetAttribute("data-slot") == "debug-config-selector").FirstOrDefault();
            Assert.NotNull(debugConfig);
            Assert.Equal(Color.Parse("#f3f3f3"), debugConfig!.ComputedStyle!.BackgroundColor.Value);

            var bpToggle = host.FindAll(e => e.GetAttribute("data-slot") == "debug-exception-filter-toggle").FirstOrDefault();
            Assert.NotNull(bpToggle);
            Assert.Equal(Color.Parse("#ffffff"), bpToggle!.ComputedStyle!.BackgroundColor.Value);

            if (!string.IsNullOrWhiteSpace(pngDir))
                host.SavePng(Path.Combine(pngDir, "light-debug.png"));

            // 2. Settings modal: modal surface must be light (#ffffff), not dark (#1f1f1f).
            wb.OpenSettingsModalOnUi();
            host.Frame();
            var settingsModal = host.FindAll(e => e.GetAttribute("data-slot") == "settings-modal").FirstOrDefault();
            Assert.NotNull(settingsModal);
            Assert.Equal(Color.Parse("#ffffff"), settingsModal!.ComputedStyle!.BackgroundColor.Value);
            var modalHeading = host.FindAll(e => e.GetAttribute("data-slot") == "settings-category-heading").FirstOrDefault();
            Assert.NotNull(modalHeading);
            Assert.Equal(Color.Parse("#1f1f1f"), modalHeading!.ComputedStyle!.Color.Value);

            if (!string.IsNullOrWhiteSpace(pngDir))
                host.SavePng(Path.Combine(pngDir, "light-settings-modal.png"));

            wb.CloseSettingsModalOnUi();
            host.Frame();

            // 3. Context menu: rendered .wb-ctx-menu under .wb-theme-light-modern must have light background.
            wb.OpenExplorerContextMenuOnUi(sampleFile, isDirectory: false, isWorkspaceRoot: false, isEmptyArea: false, new Point(220, 140));
            host.Frame();
            var ctxMenu = host.FindAll(e => e.Classes.Contains("wb-ctx-menu")).FirstOrDefault();
            Assert.NotNull(ctxMenu);
            Assert.Equal(Color.Parse("#f8f8f8"), ctxMenu!.ComputedStyle!.BackgroundColor.Value);

            if (!string.IsNullOrWhiteSpace(pngDir))
                host.SavePng(Path.Combine(pngDir, "light-ctx-menu.png"));
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void LightModernThemeCssAndViewsUseSemanticTokensForMenusSettingsScmAndDebug()
    {
        using var stream = typeof(Workbench).Assembly.GetManifestResourceStream("Workbench.css");
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream!);
        var css = reader.ReadToEnd();

        Assert.Contains(".wb-theme-light-modern .wb-ctx-menu", css, StringComparison.Ordinal);
        Assert.Contains(".wb-theme-light-modern .wb-ext-badge-muted", css, StringComparison.Ordinal);
        Assert.Contains(".wb-theme-light-modern .wb-scm-commit-row", css, StringComparison.Ordinal);
        Assert.Contains("--wb-surface: #f3f3f3;", css, StringComparison.Ordinal);
        Assert.Contains("--wb-checkbox-bg: #ffffff;", css, StringComparison.Ordinal);
    }

    private static string CreateTempDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"awacode-issue-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }
}

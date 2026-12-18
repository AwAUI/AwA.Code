using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading.Channels;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Foundation;
using AwA.Code.Desktop;
using AwA.Code.Desktop.Foundation;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class ExternalFileActivationTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-ext-act-");

    [Fact]
    public Task ExternalActivation_SingleMarkdownFile_OpensInRunningWorkbench() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("hot-md");
            _ = WriteFile(wsDir, "app.cs", "Console.WriteLine(\"hi\");\n");
            var outsideDir = Directory.CreateDirectory(Path.Combine(tempRoot.FullName, "outside-md")).FullName;
            var mdFile = WriteFile(outsideDir, "notes.md", "# Hello Markdown\n\nOpened via Finder.\n");

            await using var appScope = WorkbenchCompositionRoot.CreateApplicationScope();
            var baseOptions = CreateBaseOptions(wsDir, profileDir, appScope);
            var coordinator = new MultiWindowCoordinator(appScope, baseOptions);

            using var host = new ArcTestHost(1280, 760);
            var workbench = new Workbench(baseOptions);
            coordinator.RegisterWindow(workbench);
            host.Mount(workbench);
            await ui.DrainUiAsync(host, workbench);

            var activation = new DesktopAppActivationService(ui);
            var app = new CodeApplication();
            app.ConfigureOptionsForTesting(baseOptions);
            app.AttachForTesting(appScope, coordinator, workbench);
            app.AttachExternalActivationForTesting(activation, markReady: true);

            try
            {
                activation.NotifyFiles([mdFile]);
                await ui.WaitUntilAsync(host, () =>
                    workbench.ActiveDocument is { } doc &&
                    Documents.PathComparer.Equals(Path.GetFullPath(doc.Path), Path.GetFullPath(mdFile)));
                await ui.DrainUiAsync(host, workbench);

                Assert.NotNull(workbench.ActiveDocument);
                Assert.Equal(Path.GetFullPath(mdFile), Path.GetFullPath(workbench.ActiveDocument!.Path));
                Assert.Contains("Opened via Finder.", workbench.ActiveDocument.Text, StringComparison.Ordinal);
                // Existing workspace stays intact when opening a standalone markdown file.
                Assert.Equal(Path.TrimEndingDirectorySeparator(wsDir), Path.TrimEndingDirectorySeparator(workbench.WorkspaceFolderPath ?? ""));
            }
            finally
            {
                Assert.True(app.DrainShutdownOnExit(TimeSpan.FromSeconds(5)));
            }
        });

    [Fact]
    public Task ExternalActivation_ColdLaunchBeforeWindowReady_AndMultipleFiles_AllOpenWithoutDropping() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("cold-multi-md");
            var md1 = WriteFile(wsDir, "first.md", "# First\n");
            var md2 = WriteFile(wsDir, "second.md", "# Second\n");

            await using var appScope = WorkbenchCompositionRoot.CreateApplicationScope();
            var baseOptions = CreateBaseOptions(wsDir, profileDir, appScope) with
            {
                RestorePreviousWorkspaceOnStartup = true,
            };
            var coordinator = new MultiWindowCoordinator(appScope, baseOptions);

            using var host = new ArcTestHost(1280, 760);
            var workbench = new Workbench(baseOptions);
            coordinator.RegisterWindow(workbench);

            // Simulate macOS Finder cold launch where InitialActivation arrives before Activated subscription
            // and another file activation arrives before mainWindow.Opened fires.
            var activation = new DesktopAppActivationService(ui);
            activation.NotifyFiles([md1]);

            var app = new CodeApplication();
            app.ConfigureOptionsForTesting(baseOptions);
            app.AttachForTesting(appScope, coordinator, workbench);
            app.AttachExternalActivationForTesting(activation, markReady: false);

            try
            {
                // Queue a second file while window is not marked ready yet.
                activation.NotifyFiles([md2]);

                host.Mount(workbench);
                // Trigger flush right as window opens (even while LoadWorkspace for restored workspace is still in flight!).
                app.MarkExternalActivationReadyForTesting();

                await ui.WaitUntilAsync(host, () => workbench.TabCount >= 2);
                await ui.DrainUiAsync(host, workbench);

                var openPaths = workbench.GetAllOpenSessionsCore()
                    .Select(static s => Path.GetFullPath(s.Document.Path))
                    .ToArray();
                Assert.Contains(Path.GetFullPath(md1), openPaths, Documents.PathComparer);
                Assert.Contains(Path.GetFullPath(md2), openPaths, Documents.PathComparer);
            }
            finally
            {
                Assert.True(app.DrainShutdownOnExit(TimeSpan.FromSeconds(5)));
            }
        });

    [Fact]
    public Task ExternalActivation_OnEmptyWindow_OpensMarkdownAndSuppressesFirstRunWelcome() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, _) = CreateWorkspace("empty-first-run-md");
            var outsideDir = Directory.CreateDirectory(Path.Combine(tempRoot.FullName, "docs-md")).FullName;
            var mdFile = WriteFile(outsideDir, "README.md", "# Welcome Bypass\n");

            await using var appScope = WorkbenchCompositionRoot.CreateApplicationScope();
            var emptyOptions = new WorkbenchOptions
            {
                InitialPath = null,
                StartEmptyWindow = true,
                RestorePreviousWorkspaceOnStartup = true,
                ProfileDirectory = profileDir,
                DisplayLocaleOverride = "en",
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
                IsWorkspaceTrusted = true,
                EnableFirstRunImportPrompt = true,
                FirstRunImportConfigRootOverrideForTesting = Path.Combine(tempRoot.FullName, "no-editors"),
                ApplicationScope = appScope,
            };
            var coordinator = new MultiWindowCoordinator(appScope, emptyOptions);

            using var host = new ArcTestHost(1280, 760);
            var workbench = new Workbench(emptyOptions);
            coordinator.RegisterWindow(workbench);
            host.Mount(workbench);
            await ui.DrainUiAsync(host, workbench);

            var activation = new DesktopAppActivationService(ui);
            var app = new CodeApplication();
            app.ConfigureOptionsForTesting(emptyOptions);
            app.AttachForTesting(appScope, coordinator, workbench);
            app.AttachExternalActivationForTesting(activation, markReady: true);

            try
            {
                activation.NotifyFiles([mdFile]);
                await ui.WaitUntilAsync(host, () =>
                    workbench.ActiveDocument is { } doc &&
                    Documents.PathComparer.Equals(Path.GetFullPath(doc.Path), Path.GetFullPath(mdFile)));
                await ui.DrainUiAsync(host, workbench);

                Assert.False(workbench.IsFirstRunWelcomeOpenOnUi);
                Assert.False(workbench.FirstRunOnboardingStore.IsCompleted());
                Assert.Equal(Path.GetFullPath(mdFile), Path.GetFullPath(workbench.ActiveDocument!.Path));
            }
            finally
            {
                Assert.True(app.DrainShutdownOnExit(TimeSpan.FromSeconds(5)));
            }
        });

    [Fact]
    public Task ExternalActivation_Folder_ReusesEmptyWindow_AndSpawnsNewWindowWhenWorkspaceAlreadyOpen() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsA) = CreateWorkspace("folder-a");
            var wsB = Directory.CreateDirectory(Path.Combine(tempRoot.FullName, "folder-b")).FullName;
            _ = WriteFile(wsA, "a.md", "# A\n");
            _ = WriteFile(wsB, "b.md", "# B\n");

            await using var appScope = WorkbenchCompositionRoot.CreateApplicationScope();
            var emptyOptions = new WorkbenchOptions
            {
                InitialPath = null,
                StartEmptyWindow = true,
                RestorePreviousWorkspaceOnStartup = false,
                ProfileDirectory = profileDir,
                DisplayLocaleOverride = "en",
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
                IsWorkspaceTrusted = true,
                ApplicationScope = appScope,
            };
            var spawnedWorkbenches = new List<Workbench>();
            var spawnedHosts = new List<ArcTestHost>();
            var coordinator = new MultiWindowCoordinator(appScope, emptyOptions)
            {
                WindowSpawnerOverride = childOpts =>
                {
                    var childHost = new ArcTestHost(1280, 760);
                    var childWb = new Workbench(childOpts);
                    childHost.Mount(childWb);
                    spawnedHosts.Add(childHost);
                    spawnedWorkbenches.Add(childWb);
                    return Task.FromResult<Workbench?>(childWb);
                },
            };

            CodeApplication? app = null;
            try
            {
                using var host = new ArcTestHost(1280, 760);
                var workbench = new Workbench(emptyOptions);
                coordinator.RegisterWindow(workbench);
                host.Mount(workbench);
                await ui.DrainUiAsync(host, workbench);

                var activation = new DesktopAppActivationService(ui);
                app = new CodeApplication();
                app.ConfigureOptionsForTesting(emptyOptions);
                app.AttachForTesting(appScope, coordinator, workbench);
                app.AttachExternalActivationForTesting(activation, markReady: true);

                // 1. Opening folder A on an empty window reuses that window (no extra window spawned).
                activation.NotifyFiles([wsA]);
                await ui.WaitUntilAsync(host, () =>
                    string.Equals(
                        Path.TrimEndingDirectorySeparator(workbench.WorkspaceFolderPath ?? ""),
                        Path.TrimEndingDirectorySeparator(wsA),
                        StringComparison.OrdinalIgnoreCase));
                await ui.DrainUiAsync(host, workbench);
                Assert.Empty(spawnedWorkbenches);

                // 2. Opening folder B while folder A is open spawns a second window.
                activation.NotifyFiles([wsB]);
                await ui.WaitUntilAsync(host, () => spawnedWorkbenches.Count == 1);
                await ui.DrainUiAsync(spawnedHosts[0], spawnedWorkbenches[0]);

                Assert.Equal(
                    Path.TrimEndingDirectorySeparator(wsB),
                    Path.TrimEndingDirectorySeparator(spawnedWorkbenches[0].WorkspaceFolderPath ?? ""));
            }
            finally
            {
                if (app is not null)
                    Assert.True(app.DrainShutdownOnExit(TimeSpan.FromSeconds(5)));
                foreach (var h in spawnedHosts)
                    h.Dispose();
            }
        });

    [Fact]
    public Task ExternalDrop_MultipleMarkdownFiles_OpensAllFiles() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("drop-multi-md");
            var md1 = WriteFile(wsDir, "one.md", "# One\n");
            var md2 = WriteFile(wsDir, "two.md", "# Two\n");
            var md3 = WriteFile(wsDir, "three.md", "# Three\n");

            await using var appScope = WorkbenchCompositionRoot.CreateApplicationScope();
            var baseOptions = CreateBaseOptions(wsDir, profileDir, appScope);

            using var host = new ArcTestHost(1280, 760);
            var workbench = new Workbench(baseOptions);
            host.Mount(workbench);
            try
            {
                await ui.DrainUiAsync(host, workbench);

                workbench.HandleExternalDroppedPathsOnUi([md1, md2, md3]);
                await ui.WaitUntilAsync(host, () => workbench.TabCount >= 3);
                await ui.DrainUiAsync(host, workbench);

                var openPaths = workbench.GetAllOpenSessionsCore()
                    .Select(static s => Path.GetFullPath(s.Document.Path))
                    .ToArray();
                Assert.Contains(Path.GetFullPath(md1), openPaths, Documents.PathComparer);
                Assert.Contains(Path.GetFullPath(md2), openPaths, Documents.PathComparer);
                Assert.Contains(Path.GetFullPath(md3), openPaths, Documents.PathComparer);
            }
            finally
            {
                await workbench.DisposeAsync();
            }
        });

    [Fact]
    public Task ExternalActivation_CliUserDataDirArg_DoesNotOpenProfileDirAsWorkspace() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, _) = CreateWorkspace("cli-user-data-dir");
            var outsideDir = Directory.CreateDirectory(Path.Combine(tempRoot.FullName, "cli-live-file")).FullName;
            var liveFile = WriteFile(outsideDir, "live.md", "# Live\n");

            // Simulate CLI launch: `awacode --user-data-dir <profileDir> -n`
            // AwAppBuilder passes raw args to DesktopAppActivationService.SetInitialArguments(args),
            // which parses `<profileDir>` into InitialActivation because `--user-data-dir` starts with '-'.
            string[] cliArgs = ["--user-data-dir", profileDir, "-n"];
            var parsedOptions = WorkbenchOptions.FromArgs(cliArgs) with
            {
                DisplayLocaleOverride = "en",
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
                IsWorkspaceTrusted = true,
                EnableFirstRunImportPrompt = false,
                EnableWorkspaceTrustStartupPrompt = false,
                EnableAutoUpdateChecks = false,
            };

            await using var appScope = WorkbenchCompositionRoot.CreateApplicationScope();
            var options = parsedOptions with { ApplicationScope = appScope };
            var coordinator = new MultiWindowCoordinator(appScope, options);

            using var host = new ArcTestHost(1280, 760);
            var workbench = new Workbench(options);
            coordinator.RegisterWindow(workbench);
            host.Mount(workbench);
            await ui.DrainUiAsync(host, workbench);

            var activation = new DesktopAppActivationService(ui, initialArguments: cliArgs);
            Assert.NotNull(activation.InitialActivation);

            var app = new CodeApplication();
            app.ConfigureOptionsForTesting(options);
            app.AttachForTesting(appScope, coordinator, workbench);
            app.AttachExternalActivationForTesting(activation, markReady: true);

            try
            {
                await ui.DrainUiAsync(host, workbench);
                await app.LastExternalActivationTaskForTesting.WaitAsync(TimeSpan.FromSeconds(5));
                await ui.DrainUiAsync(host, workbench);

                // The profile directory passed to --user-data-dir MUST NOT be opened as a workspace.
                Assert.True(string.IsNullOrWhiteSpace(workbench.WorkspaceFolderPath));

                // Subsequent live external activation (e.g. Finder "Open With") still works normally.
                activation.NotifyFiles([liveFile]);
                await ui.WaitUntilAsync(host, () =>
                    workbench.ActiveDocument is { } doc &&
                    Documents.PathComparer.Equals(Path.GetFullPath(doc.Path), Path.GetFullPath(liveFile)));
            }
            finally
            {
                Assert.True(app.DrainShutdownOnExit(TimeSpan.FromSeconds(5)));
            }
        });

    [Fact]
    public Task ExternalActivation_NonExistentFile_DoesNotDismissFirstRunWelcome() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, _) = CreateWorkspace("missing-file-welcome");
            var missingFile = Path.Combine(tempRoot.FullName, "does-not-exist.md");

            await using var appScope = WorkbenchCompositionRoot.CreateApplicationScope();
            var emptyOptions = new WorkbenchOptions
            {
                InitialPath = null,
                StartEmptyWindow = true,
                RestorePreviousWorkspaceOnStartup = false,
                ProfileDirectory = profileDir,
                DisplayLocaleOverride = "en",
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
                IsWorkspaceTrusted = true,
                EnableFirstRunImportPrompt = true,
                FirstRunImportConfigRootOverrideForTesting = Path.Combine(tempRoot.FullName, "no-editors-missing"),
                ApplicationScope = appScope,
            };
            var coordinator = new MultiWindowCoordinator(appScope, emptyOptions);

            using var host = new ArcTestHost(1280, 760);
            var workbench = new Workbench(emptyOptions);
            coordinator.RegisterWindow(workbench);
            host.Mount(workbench);

            var activation = new DesktopAppActivationService(ui);
            var app = new CodeApplication();
            app.ConfigureOptionsForTesting(emptyOptions);
            app.AttachForTesting(appScope, coordinator, workbench);
            app.AttachExternalActivationForTesting(activation, markReady: true);

            try
            {
                await ui.WaitUntilAsync(host, () => workbench.IsFirstRunWelcomeOpenOnUi);
                await ui.DrainUiAsync(host, workbench);

                // External activation with a non-existent path must NOT dismiss First-Run Welcome.
                activation.NotifyFiles([missingFile]);
                await app.LastExternalActivationTaskForTesting.WaitAsync(TimeSpan.FromSeconds(5));
                await ui.DrainUiAsync(host, workbench);
                Assert.True(workbench.IsFirstRunWelcomeOpenOnUi);

                // Direct UI & async helpers with non-existent / malformed paths also must NOT dismiss First-Run Welcome.
                workbench.OpenExternalFilesOnUi([missingFile, "bad\0path.md"]);
                int opened = await workbench.OpenExternalFilesAsync([missingFile, "bad\0path.md"]);
                await ui.DrainUiAsync(host, workbench);

                Assert.Equal(0, opened);
                Assert.True(workbench.IsFirstRunWelcomeOpenOnUi);
            }
            finally
            {
                Assert.True(app.DrainShutdownOnExit(TimeSpan.FromSeconds(5)));
            }
        });

    [Fact]
    public Task ExternalActivation_FolderOpenAndDrop_DismissesFirstRunWelcome() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir1, ws1) = CreateWorkspace("folder-welcome-act");
            var (profileDir2, ws2) = CreateWorkspace("folder-welcome-drop");
            _ = WriteFile(ws1, "readme.txt", "hello\n");
            _ = WriteFile(ws2, "readme.txt", "world\n");

            await using var appScope = WorkbenchCompositionRoot.CreateApplicationScope();

            // 1. External folder activation reusing an empty window dismisses First-Run Welcome.
            var opts1 = new WorkbenchOptions
            {
                InitialPath = null,
                StartEmptyWindow = true,
                RestorePreviousWorkspaceOnStartup = false,
                ProfileDirectory = profileDir1,
                DisplayLocaleOverride = "en",
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
                IsWorkspaceTrusted = true,
                EnableFirstRunImportPrompt = true,
                FirstRunImportConfigRootOverrideForTesting = Path.Combine(tempRoot.FullName, "no-editors-f1"),
                ApplicationScope = appScope,
            };
            var coordinator = new MultiWindowCoordinator(appScope, opts1);
            using var host1 = new ArcTestHost(1280, 760);
            var wb1 = new Workbench(opts1);
            coordinator.RegisterWindow(wb1);
            host1.Mount(wb1);

            var activation = new DesktopAppActivationService(ui);
            var app = new CodeApplication();
            app.ConfigureOptionsForTesting(opts1);
            app.AttachForTesting(appScope, coordinator, wb1);
            app.AttachExternalActivationForTesting(activation, markReady: true);

            try
            {
                await ui.WaitUntilAsync(host1, () => wb1.IsFirstRunWelcomeOpenOnUi);

                activation.NotifyFiles([ws1]);
                await ui.WaitUntilAsync(host1, () =>
                    !wb1.IsFirstRunWelcomeOpenOnUi &&
                    string.Equals(
                        Path.TrimEndingDirectorySeparator(wb1.WorkspaceFolderPath ?? ""),
                        Path.TrimEndingDirectorySeparator(ws1),
                        StringComparison.OrdinalIgnoreCase));
                await ui.DrainUiAsync(host1, wb1);
                Assert.False(wb1.IsFirstRunWelcomeOpenOnUi);
            }
            finally
            {
                Assert.True(app.DrainShutdownOnExit(TimeSpan.FromSeconds(5)));
            }

            // 2. Dropping a single folder onto an empty window dismisses First-Run Welcome,
            //    and dropping a malformed path does not throw on the UI thread.
            await using var appScope2 = WorkbenchCompositionRoot.CreateApplicationScope();
            var opts2 = new WorkbenchOptions
            {
                InitialPath = null,
                StartEmptyWindow = true,
                RestorePreviousWorkspaceOnStartup = false,
                ProfileDirectory = profileDir2,
                DisplayLocaleOverride = "en",
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
                IsWorkspaceTrusted = true,
                EnableFirstRunImportPrompt = true,
                FirstRunImportConfigRootOverrideForTesting = Path.Combine(tempRoot.FullName, "no-editors-f2"),
                ApplicationScope = appScope2,
            };
            using var host2 = new ArcTestHost(1280, 760);
            var wb2 = new Workbench(opts2);
            host2.Mount(wb2);
            try
            {
                await ui.WaitUntilAsync(host2, () => wb2.IsFirstRunWelcomeOpenOnUi);

                wb2.HandleExternalDroppedPathsOnUi(["bad\0drop-path"]);
                Assert.True(wb2.IsFirstRunWelcomeOpenOnUi);

                wb2.HandleExternalDroppedPathsOnUi([ws2]);
                await ui.WaitUntilAsync(host2, () =>
                    !wb2.IsFirstRunWelcomeOpenOnUi &&
                    string.Equals(
                        Path.TrimEndingDirectorySeparator(wb2.WorkspaceFolderPath ?? ""),
                        Path.TrimEndingDirectorySeparator(ws2),
                        StringComparison.OrdinalIgnoreCase));
                await ui.DrainUiAsync(host2, wb2);
                Assert.False(wb2.IsFirstRunWelcomeOpenOnUi);
            }
            finally
            {
                await wb2.DisposeAsync();
            }
        });

    [Fact]
    public Task ExternalActivation_SameBatchFolderAndFile_RoutesFileToTargetWorkspaceWindow() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsA) = CreateWorkspace("batch-folder-a");
            var fileA = WriteFile(wsA, "inside-a.md", "# Inside A\n");
            var wsB = Directory.CreateDirectory(Path.Combine(tempRoot.FullName, "batch-folder-b")).FullName;
            var fileB = WriteFile(wsB, "inside-b.md", "# Inside B\n");

            await using var appScope = WorkbenchCompositionRoot.CreateApplicationScope();
            var emptyOptions = new WorkbenchOptions
            {
                InitialPath = null,
                StartEmptyWindow = true,
                RestorePreviousWorkspaceOnStartup = false,
                ProfileDirectory = profileDir,
                DisplayLocaleOverride = "en",
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
                IsWorkspaceTrusted = true,
                ApplicationScope = appScope,
            };
            var spawnedWorkbenches = new List<Workbench>();
            var spawnedHosts = new List<ArcTestHost>();
            var coordinator = new MultiWindowCoordinator(appScope, emptyOptions)
            {
                WindowSpawnerOverride = childOpts =>
                {
                    var childHost = new ArcTestHost(1280, 760);
                    var childWb = new Workbench(childOpts);
                    childHost.Mount(childWb);
                    spawnedHosts.Add(childHost);
                    spawnedWorkbenches.Add(childWb);
                    return Task.FromResult<Workbench?>(childWb);
                },
            };

            CodeApplication? app = null;
            try
            {
                using var host = new ArcTestHost(1280, 760);
                var workbench = new Workbench(emptyOptions);
                coordinator.RegisterWindow(workbench);
                host.Mount(workbench);
                await ui.DrainUiAsync(host, workbench);

                var activation = new DesktopAppActivationService(ui);
                app = new CodeApplication();
                app.ConfigureOptionsForTesting(emptyOptions);
                app.AttachForTesting(appScope, coordinator, workbench);
                app.AttachExternalActivationForTesting(activation, markReady: true);

                // 1. Reused empty window: [wsA, fileA] in one batch opens wsA AND fileA cleanly.
                activation.NotifyFiles([wsA, fileA]);
                await ui.WaitUntilAsync(host, () =>
                    string.Equals(
                        Path.TrimEndingDirectorySeparator(workbench.WorkspaceFolderPath ?? ""),
                        Path.TrimEndingDirectorySeparator(wsA),
                        StringComparison.OrdinalIgnoreCase) &&
                    workbench.ActiveDocument is { } doc &&
                    Documents.PathComparer.Equals(Path.GetFullPath(doc.Path), Path.GetFullPath(fileA)));
                await ui.DrainUiAsync(host, workbench);
                Assert.Empty(spawnedWorkbenches);

                // 2. Spawned window: [wsB, fileB] in one batch while wsA is open routes fileB to the NEW wsB window.
                activation.NotifyFiles([wsB, fileB]);
                await ui.WaitUntilAsync(host, () => spawnedWorkbenches.Count == 1);
                await ui.WaitUntilAsync(spawnedHosts[0], () =>
                    string.Equals(
                        Path.TrimEndingDirectorySeparator(spawnedWorkbenches[0].WorkspaceFolderPath ?? ""),
                        Path.TrimEndingDirectorySeparator(wsB),
                        StringComparison.OrdinalIgnoreCase) &&
                    spawnedWorkbenches[0].ActiveDocument is { } doc &&
                    Documents.PathComparer.Equals(Path.GetFullPath(doc.Path), Path.GetFullPath(fileB)));
                await ui.DrainUiAsync(spawnedHosts[0], spawnedWorkbenches[0]);

                // Window A must not have opened fileB.
                Assert.DoesNotContain(
                    workbench.GetAllOpenSessionsCore(),
                    s => Documents.PathComparer.Equals(Path.GetFullPath(s.Document.Path), Path.GetFullPath(fileB)));
            }
            finally
            {
                if (app is not null)
                    Assert.True(app.DrainShutdownOnExit(TimeSpan.FromSeconds(5)));
                foreach (var h in spawnedHosts)
                    h.Dispose();
            }
        });

    [Fact]
    public void IsPathWithinDirectory_HandlesFilesystemRootsAndBoundaries()
    {
        var fsRoot = Path.GetPathRoot(tempRoot.FullName)!;
        var nestedFile = Path.Combine(tempRoot.FullName, "sub", "file.md");
        var siblingDir = Path.TrimEndingDirectorySeparator(tempRoot.FullName) + "-sibling";
        var siblingFile = Path.Combine(siblingDir, "file.md");

        Assert.True(MultiWindowCoordinator.IsPathWithinDirectory(nestedFile, fsRoot));
        Assert.True(MultiWindowCoordinator.IsPathWithinDirectory(fsRoot, fsRoot));
        Assert.True(MultiWindowCoordinator.IsPathWithinDirectory(nestedFile, tempRoot.FullName));
        Assert.False(MultiWindowCoordinator.IsPathWithinDirectory(siblingFile, tempRoot.FullName));

        if (OperatingSystem.IsWindows())
        {
            Assert.True(MultiWindowCoordinator.IsPathWithinDirectory(@"C:\repo\notes.md", @"C:\"));
            Assert.False(MultiWindowCoordinator.IsPathWithinDirectory(@"D:\repo\notes.md", @"C:\"));
        }
        else
        {
            Assert.True(MultiWindowCoordinator.IsPathWithinDirectory("/tmp/notes.md", "/"));
        }
    }

    private static WorkbenchOptions CreateBaseOptions(string initialPath, string profileDir, ApplicationScope appScope) =>
        new()
        {
            InitialPath = initialPath,
            ProfileDirectory = profileDir,
            DisplayLocaleOverride = "en",
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            IsWorkspaceTrusted = true,
            ApplicationScope = appScope,
        };

    private (string ProfileDir, string WorkspaceDir) CreateWorkspace(string name)
    {
        var baseDir = Path.Combine(tempRoot.FullName, name);
        var profileDir = Path.Combine(baseDir, "profile");
        var wsDir = Path.Combine(baseDir, "workspace");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsDir);
        return (profileDir, wsDir);
    }

    private static string WriteFile(string root, string relPath, string content)
    {
        var full = Path.Combine(root, relPath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, Utf8NoBom);
        return full;
    }

    public void Dispose()
    {
        try { tempRoot.Delete(true); } catch { }
    }

    private static Task RunOnSingleUiThreadAsync(Func<UiTestContext, Task> body)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var previousDispatcher = Reactive.CurrentThreadDispatcher;
            var previousSyncContext = SynchronizationContext.Current;
            using var ui = new UiTestContext();
            Reactive.CurrentThreadDispatcher = ui;
            SynchronizationContext.SetSynchronizationContext(ui.SyncContext);
            try
            {
                ui.PumpContinuationsUntilDone(body(ui));
                completion.TrySetResult();
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousSyncContext);
                Reactive.CurrentThreadDispatcher = previousDispatcher;
            }
        })
        {
            IsBackground = true,
            Name = "ExternalFileActivationTests.UiThread",
        };
        thread.Start();
        return completion.Task;
    }

    private sealed class UiTestContext : IDispatcher, IDisposable
    {
        private readonly int uiThreadId = Environment.CurrentManagedThreadId;
        private readonly BlockingCollection<Action> continuationQueue = new();
        private readonly Channel<Action> dispatcherChannel = Channel.CreateUnbounded<Action>();

        public UiTestContext()
        {
            SyncContext = new UiContinuationSyncContext(continuationQueue);
        }

        public SynchronizationContext SyncContext { get; }

        public bool CheckAccess() => Environment.CurrentManagedThreadId == uiThreadId;

        public void Post(Action action) => dispatcherChannel.Writer.TryWrite(action);

        public async Task DrainUiAsync(ArcTestHost host, Workbench shell)
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (shell.IsBusy)
            {
                PumpOnce(host);
                await Task.Delay(5, timeoutCts.Token);
            }

            for (int i = 0; i < 6; i++)
            {
                PumpOnce(host);
                await Task.Delay(5, timeoutCts.Token);
            }
        }

        public async Task WaitUntilAsync(ArcTestHost host, Func<bool> predicate, int timeoutMs = 5000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                PumpOnce(host);
                if (predicate())
                    return;
                await Task.Delay(5);
            }

            PumpOnce(host);
            Assert.True(predicate(), $"Timed out after {timeoutMs}ms waiting for expected UI state.");
        }

        public void PumpOnce(ArcTestHost host)
        {
            while (dispatcherChannel.Reader.TryRead(out var action))
                action();
            host.Frame();
            while (dispatcherChannel.Reader.TryRead(out var action))
                action();
        }

        public void PumpContinuationsUntilDone(Task task)
        {
            task.ContinueWith(
                static (_, state) => ((BlockingCollection<Action>)state!).CompleteAdding(),
                continuationQueue,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            foreach (var work in continuationQueue.GetConsumingEnumerable())
            {
                while (dispatcherChannel.Reader.TryRead(out var dispatched))
                    dispatched();
                work();
                while (dispatcherChannel.Reader.TryRead(out var dispatched))
                    dispatched();
            }

            while (dispatcherChannel.Reader.TryRead(out var tail))
                tail();

            if (task.IsFaulted && task.Exception is { } agg)
                ExceptionDispatchInfo.Capture(agg.Flatten().InnerException ?? agg).Throw();
            task.GetAwaiter().GetResult();
        }

        public void Dispose()
        {
            dispatcherChannel.Writer.TryComplete();
            continuationQueue.Dispose();
        }

        private sealed class UiContinuationSyncContext(BlockingCollection<Action> queue) : SynchronizationContext
        {
            public override void Post(SendOrPostCallback d, object? state)
            {
                try { queue.Add(() => d(state)); }
                catch (InvalidOperationException) { }
            }

            public override void Send(SendOrPostCallback d, object? state) => d(state);
        }
    }
}

using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using AwA.Arc;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Git;
using AwA.Code.Core.LanguageServices;
using AwA.Code.Desktop;
using AwA.Code.Desktop.Localization;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class UxIssues46_44_49Tests
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    // Minimal valid 1x1 PNG (transparent RGBA pixel).
    private static readonly byte[] MinimalPngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");

    // =========================================================================
    // Issue #46: Close Folder (workbench.action.closeFolder, File menu, chord, dirty guard, clean unload)
    // =========================================================================

    [Fact]
    public Task Issue46_CloseFolder_CommandKeybindingMenuAndCleanEmptyWindowUnload() =>
        RunOnDedicatedUiThreadAsync(async ui =>
        {
            var tempRoot = CreateTempDirectory("issue46-close-folder");
            try
            {
                var profileDir = Path.Combine(tempRoot, "profile");
                var wsDir = Path.Combine(tempRoot, "workspace");
                Directory.CreateDirectory(profileDir);
                Directory.CreateDirectory(wsDir);
                var fileA = WriteFile(wsDir, "alpha.cs", "class Alpha {}\n");
                var fileB = WriteFile(wsDir, "beta.cs", "class Beta {}\n");

                using var host = new ArcTestHost(1280, 800);
                var shell = CreateShell(wsDir, profileDir);
                host.Mount(shell);
                await ui.WaitUntilAsync(host, () =>
                    !string.IsNullOrWhiteSpace(shell.WorkspaceFolderPath) &&
                    shell.HasOpenWorkspace);

                // 1. Verify command registration, localization, and default chord primary+k f.
                Assert.True(shell.CommandService.Commands.TryGetDescriptor("workbench.action.closeFolder", out var descriptor));
                Assert.NotNull(descriptor);
                Assert.True(WorkbenchCatalog.Instance.TryGetMessage("en", "command.workbench.action.closeFolder", out var cmdEn));
                Assert.Equal("File: Close Folder", cmdEn);
                Assert.True(WorkbenchCatalog.Instance.TryGetMessage("zh-CN", "command.workbench.action.closeFolder", out var cmdZh));
                Assert.Equal("文件: 关闭文件夹", cmdZh);
                Assert.True(WorkbenchCatalog.Instance.TryGetMessage("en", "topMenu.file.closeFolder", out var menuEn));
                Assert.Equal("Close Folder", menuEn);
                Assert.True(WorkbenchCatalog.Instance.TryGetMessage("zh-CN", "topMenu.file.closeFolder", out var menuZh));
                Assert.Equal("关闭文件夹", menuZh);

                var matchingRules = shell.CommandService.Keybindings.Snapshot()
                    .Where(r => string.Equals(r.CommandId, "workbench.action.closeFolder", StringComparison.Ordinal))
                    .ToArray();
                Assert.Single(matchingRules);
                Assert.True(matchingRules[0].Sequence.HasValue);
                var seq = matchingRules[0].Sequence!.Value;
                Assert.Equal(KeyCode.K, seq.First.Key);
                Assert.True(seq.Second.HasValue);
                Assert.Equal(KeyCode.F, seq.Second!.Value.Key);

                // 2. Verify File top menu exposes Close Folder and it is enabled while a folder is open.
                var fileCategory = Assert.Single(Workbench.TopMenuCategories, c => c.Id == "file");
                var closeFolderMenuItem = fileCategory.Items
                    .OfType<TopMenuActionItem>()
                    .Single(i => i.Id == "file.closeFolder");
                Assert.Equal("workbench.action.closeFolder", closeFolderMenuItem.CommandId);
                Assert.True(shell.IsTopMenuActionEnabled(closeFolderMenuItem));

                // Open two clean tabs before closing the folder.
                shell.OpenFileFromExplorerMenuOnUi(fileA);
                await ui.WaitUntilAsync(host, () => shell.TabCount == 1 && !shell.IsBusy);
                shell.OpenFileFromExplorerMenuOnUi(fileB);
                await ui.WaitUntilAsync(host, () => shell.TabCount == 2 && !shell.IsBusy);

                var previousLeaseScope = shell.WorkspaceScope;
                Assert.NotNull(previousLeaseScope);
                Assert.False(string.IsNullOrWhiteSpace(previousLeaseScope!.WorkspaceRootPath));

                // 3. Execute Close Folder command.
                var result = await ui.PumpWhileWaitingAsync(
                    host,
                    shell.DispatchCommandAsync("workbench.action.closeFolder").AsTask());
                Assert.True(result.Succeeded);

                await ui.WaitUntilAsync(host, () =>
                    !shell.HasOpenWorkspace &&
                    shell.WorkspaceFolderPath is null &&
                    shell.WorkspaceRoots.Count == 0 &&
                    shell.TabCount == 0);

                // Verify clean Empty Workspace state with zero trust prompts and disabled File -> Close Folder item.
                Assert.Null(shell.CurrentCodeWorkspace);
                Assert.Null(shell.WorkspaceScope?.WorkspaceRootPath);
                Assert.False(shell.IsWorkspaceTrustPromptOpenOnUi);
                Assert.Null(shell.GetCurrentWorkspaceTrustRoot());
                Assert.False(shell.IsTopMenuActionEnabled(closeFolderMenuItem));
                Assert.False(shell.GitStatus.IsRepository);
                Assert.Empty(shell.GitRepositories);

                // Verify File menu dropdown renders Close Folder disabled in empty window.
                shell.OpenTopMenuOnUi("file");
                await ui.DrainUiAsync(host, shell);
                var renderedCloseFolderBtn = host.FindAll(e =>
                    e.GetAttribute("data-slot") == "top-menu-item" &&
                    e.GetAttribute("data-item-id") == "file.closeFolder").FirstOrDefault();
                Assert.NotNull(renderedCloseFolderBtn);
                Assert.Equal("true", renderedCloseFolderBtn!.GetAttribute("data-disabled"));
                shell.CloseTopMenuOnUi();

                await shell.DisposeAsync();
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        });

    [Fact]
    public Task Issue46_CloseFolder_WithDirtyDocument_PromptsInsteadOfSilentlyDiscarding() =>
        RunOnDedicatedUiThreadAsync(async ui =>
        {
            var tempRoot = CreateTempDirectory("issue46-dirty-guard");
            try
            {
                var profileDir = Path.Combine(tempRoot, "profile");
                var wsDir = Path.Combine(tempRoot, "workspace");
                Directory.CreateDirectory(profileDir);
                Directory.CreateDirectory(wsDir);
                var fileA = WriteFile(wsDir, "dirty.cs", "int x = 1;\n");

                using var host = new ArcTestHost(1280, 800);
                var shell = CreateShell(fileA, profileDir);
                host.Mount(shell);
                await ui.WaitUntilAsync(host, () =>
                    shell.ActiveTab is not null &&
                    !string.IsNullOrWhiteSpace(shell.WorkspaceFolderPath));

                var tab = shell.ActiveTab!;
                tab.Session.Buffer.ApplyEdits(new EditorDocumentEditBatch(
                    tab.Session.Buffer.Version,
                    [new EditorDocumentEdit(1, 1, 1, 1, "// unsaved edit\n")]));
                await ui.WaitUntilAsync(host, () => tab.Dirty.Peek());

                // Attempt Close Folder while dirty -> must NOT close silently, must display save confirmation dialog.
                var closed = await ui.PumpWhileWaitingAsync(host, shell.CloseFolderAsync(discardDirty: false));
                Assert.False(closed);
                await ui.DrainUiAsync(host, shell);

                Assert.True(shell.HasOpenWorkspace);
                Assert.Equal(1, shell.TabCount);
                Assert.True(tab.Dirty.Peek());

                // Cancel button should keep workspace and dirty document intact.
                var cancelBtn = host.FindAll(e => e.GetAttribute("aria-label") == shell.L("explorer.cancel")).FirstOrDefault();
                Assert.NotNull(cancelBtn);
                host.Click(cancelBtn!);
                await ui.DrainUiAsync(host, shell);
                Assert.True(shell.HasOpenWorkspace);
                Assert.Equal(1, shell.TabCount);

                // Trigger Close Folder again and choose "Don't Save" -> cleanly unloads workspace.
                var closedAgain = await ui.PumpWhileWaitingAsync(host, shell.CloseFolderAsync(discardDirty: false));
                Assert.False(closedAgain);
                await ui.DrainUiAsync(host, shell);

                var dontSaveBtn = host.FindAll(e => e.GetAttribute("aria-label") == shell.L("layout.dontSave")).FirstOrDefault();
                Assert.NotNull(dontSaveBtn);
                host.Click(dontSaveBtn!);

                await ui.WaitUntilAsync(host, () =>
                    !shell.HasOpenWorkspace &&
                    shell.TabCount == 0 &&
                    shell.WorkspaceFolderPath is null);

                // Disk file was NOT overwritten when user chose Don't Save.
                Assert.Equal("int x = 1;\n", File.ReadAllText(fileA, Utf8NoBom));

                await shell.DisposeAsync();
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        });

    // =========================================================================
    // Issue #44 (2A): Middle-click editor tab closes target tab
    // =========================================================================

    [Fact]
    public Task Issue44_MiddleClickEditorTab_ClosesTargetTabWithHistoryAndDirtyGuard() =>
        RunOnDedicatedUiThreadAsync(async ui =>
        {
            var tempRoot = CreateTempDirectory("issue44-middle-click-tab");
            try
            {
                var profileDir = Path.Combine(tempRoot, "profile");
                var wsDir = Path.Combine(tempRoot, "workspace");
                Directory.CreateDirectory(profileDir);
                Directory.CreateDirectory(wsDir);
                var fileA = WriteFile(wsDir, "a.cs", "class A {}\n");
                var fileB = WriteFile(wsDir, "b.cs", "class B {}\n");
                var fileC = WriteFile(wsDir, "c.cs", "class C {}\n");

                using var host = new ArcTestHost(1280, 800);
                var shell = CreateShell(wsDir, profileDir);
                host.Mount(shell);
                await ui.WaitUntilAsync(host, () => !string.IsNullOrWhiteSpace(shell.WorkspaceFolderPath));

                shell.OpenFileFromExplorerMenuOnUi(fileA);
                await ui.WaitUntilAsync(host, () => shell.TabCount == 1 && !shell.IsBusy);
                shell.OpenFileFromExplorerMenuOnUi(fileB);
                await ui.WaitUntilAsync(host, () => shell.TabCount == 2 && !shell.IsBusy);
                shell.OpenFileFromExplorerMenuOnUi(fileC);
                await ui.WaitUntilAsync(host, () =>
                    shell.TabCount == 3 &&
                    !shell.IsBusy &&
                    shell.ActiveDocument is not null &&
                    Documents.PathComparer.Equals(shell.ActiveDocument.Path, fileC));

                // 1. Middle-down on tab A, middle-up on tab B -> must NOT close either tab.
                var tabElA = FindTabElementByPath(host, fileA);
                var tabElB = FindTabElementByPath(host, fileB);
                Assert.NotNull(tabElA);
                Assert.NotNull(tabElB);

                host.PointerDown(tabElA!.GetBoundingClientRect().Center, PointerButtons.Middle);
                host.PointerUp(tabElB!.GetBoundingClientRect().Center, PointerButtons.Middle);
                await ui.DrainUiAsync(host, shell);
                Assert.Equal(3, shell.TabCount);

                // 2. Middle-click (down + up) on inactive tab A -> closes tab A while keeping tab C active!
                tabElA = FindTabElementByPath(host, fileA);
                Assert.NotNull(tabElA);
                var centerA = tabElA!.GetBoundingClientRect().Center;
                host.PointerDown(centerA, PointerButtons.Middle);
                host.PointerUp(centerA, PointerButtons.Middle);
                await ui.WaitUntilAsync(host, () => shell.TabCount == 2);

                Assert.NotNull(shell.ActiveDocument);
                Assert.True(Documents.PathComparer.Equals(shell.ActiveDocument!.Path, fileC));
                Assert.Null(FindTabElementByPath(host, fileA));

                // Reopen Closed Editor verifies full closeActiveEditor history semantics were preserved.
                var reopen = await ui.PumpWhileWaitingAsync(
                    host,
                    shell.DispatchCommandAsync("workbench.action.reopenClosedEditor").AsTask());
                Assert.True(reopen.Succeeded);
                await ui.WaitUntilAsync(host, () =>
                    shell.TabCount == 3 &&
                    FindTabElementByPath(host, fileA) is not null);

                // 3. Make tab B dirty and middle-click tab B -> must trigger save confirmation dialog instead of silently closing.
                shell.OpenFileFromExplorerMenuOnUi(fileB);
                await ui.WaitUntilAsync(host, () =>
                    shell.ActiveTab is not null &&
                    Documents.PathComparer.Equals(shell.ActiveTab.Document.Path, fileB));
                var tabB = shell.ActiveTab!;
                tabB.Session.Buffer.ApplyEdits(new EditorDocumentEditBatch(
                    tabB.Session.Buffer.Version,
                    [new EditorDocumentEdit(1, 1, 1, 1, "// dirty\n")]));
                await ui.WaitUntilAsync(host, () => tabB.Dirty.Peek());

                tabElB = FindTabElementByPath(host, fileB);
                Assert.NotNull(tabElB);
                var centerB = tabElB!.GetBoundingClientRect().Center;
                host.PointerDown(centerB, PointerButtons.Middle);
                host.PointerUp(centerB, PointerButtons.Middle);
                await ui.DrainUiAsync(host, shell);

                Assert.Equal(3, shell.TabCount);
                var dontSaveBtn = host.FindAll(e => e.GetAttribute("aria-label") == shell.L("layout.dontSave")).FirstOrDefault();
                Assert.NotNull(dontSaveBtn);
                host.Click(dontSaveBtn!);
                await ui.WaitUntilAsync(host, () => shell.TabCount == 2);

                await shell.DisposeAsync();
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        });

    // =========================================================================
    // Issue #44 (2B): Image preview defaults to Fit to Window and remembers preference
    // =========================================================================

    [Fact]
    public Task Issue44_ImagePreview_DefaultsToFitToWindow_AndPersistsPreferenceAcrossImagesAndSessions() =>
        RunOnDedicatedUiThreadAsync(async ui =>
        {
            var tempRoot = CreateTempDirectory("issue44-image-fit");
            try
            {
                var profileDir = Path.Combine(tempRoot, "profile");
                var wsDir = Path.Combine(tempRoot, "workspace");
                Directory.CreateDirectory(profileDir);
                Directory.CreateDirectory(wsDir);
                var img1Path = Path.Combine(wsDir, "one.png");
                var img2Path = Path.Combine(wsDir, "two.png");
                var img3Path = Path.Combine(wsDir, "three.png");
                File.WriteAllBytes(img1Path, MinimalPngBytes);
                File.WriteAllBytes(img2Path, MinimalPngBytes);
                File.WriteAllBytes(img3Path, MinimalPngBytes);

                ImagePreviewView.ResetInMemoryPreferencesForTesting();

                // Verify ConfigurationSchema registers workbench.imagePreview.defaultFitToWindow with default=true.
                var schema = new ConfigurationSchemaRegistry(includeBuiltIns: true);
                var def = schema.FindDefinition(ImagePreviewView.FitToWindowSettingKey);
                Assert.NotNull(def);
                Assert.Equal(ConfigurationValueType.Boolean, def!.ValueType);
                Assert.Equal(JsonValueKind.True, def.DefaultValue?.ValueKind);

                // Session 1: open first image -> defaults to Fit to Window = true.
                using (var host1 = new ArcTestHost(1280, 800))
                {
                    var shell1 = CreateShell(wsDir, profileDir);
                    host1.Mount(shell1);
                    await ui.WaitUntilAsync(host1, () => !string.IsNullOrWhiteSpace(shell1.WorkspaceFolderPath));

                    shell1.OpenFileFromExplorerMenuOnUi(img1Path);
                    await ui.WaitUntilAsync(host1, () => FindImagePreviewByPath(host1, img1Path) is not null);

                    var preview1 = FindImagePreviewByPath(host1, img1Path)!;
                    Assert.Equal("true", preview1.GetAttribute("data-fit-to-window"));
                    var fitBtn1 = FindDescendantBySlot(preview1, "image-preview-zoom-fit");
                    Assert.NotNull(fitBtn1);
                    Assert.Equal("true", fitBtn1!.GetAttribute("data-active"));

                    // Switch to actual size (100%) -> disables fit-to-window and persists preference = false.
                    var resetBtn1 = FindDescendantBySlot(preview1, "image-preview-zoom-label");
                    Assert.NotNull(resetBtn1);
                    host1.Click(resetBtn1!);
                    await ui.WaitUntilAsync(host1, () =>
                        FindImagePreviewByPath(host1, img1Path)?.GetAttribute("data-fit-to-window") == "false");

                    // Wait for user settings.json persistence to complete.
                    var settingsJsonPath = Path.Combine(profileDir, "settings.json");
                    await ui.WaitUntilAsync(host1, () =>
                        File.Exists(settingsJsonPath) &&
                        File.ReadAllText(settingsJsonPath, Utf8NoBom).Contains(ImagePreviewView.FitToWindowSettingKey, StringComparison.Ordinal));

                    // Open a second image in the SAME session -> automatically inherits fit-to-window = false.
                    shell1.OpenFileFromExplorerMenuOnUi(img2Path);
                    await ui.WaitUntilAsync(host1, () => FindImagePreviewByPath(host1, img2Path) is not null);

                    var preview2 = FindImagePreviewByPath(host1, img2Path)!;
                    Assert.Equal("false", preview2.GetAttribute("data-fit-to-window"));

                    await shell1.DisposeAsync();
                }

                // Clear in-memory preference cache to prove Session 2 loads the persisted preference from settings.json.
                ImagePreviewView.ResetInMemoryPreferencesForTesting();

                using (var host2 = new ArcTestHost(1280, 800))
                {
                    var shell2 = CreateShell(wsDir, profileDir);
                    host2.Mount(shell2);
                    await ui.WaitUntilAsync(host2, () => !string.IsNullOrWhiteSpace(shell2.WorkspaceFolderPath));

                    shell2.OpenFileFromExplorerMenuOnUi(img3Path);
                    await ui.WaitUntilAsync(host2, () => FindImagePreviewByPath(host2, img3Path) is not null);

                    var preview3 = FindImagePreviewByPath(host2, img3Path)!;
                    Assert.Equal("false", preview3.GetAttribute("data-fit-to-window"));

                    // Switch back to Fit to Window -> remembers true again.
                    var fitBtn3 = FindDescendantBySlot(preview3, "image-preview-zoom-fit");
                    Assert.NotNull(fitBtn3);
                    host2.Click(fitBtn3!);
                    await ui.WaitUntilAsync(host2, () =>
                        FindImagePreviewByPath(host2, img3Path)?.GetAttribute("data-fit-to-window") == "true");

                    await shell2.DisposeAsync();
                }
            }
            finally
            {
                ImagePreviewView.ResetInMemoryPreferencesForTesting();
                TryDeleteDirectory(tempRoot);
            }
        });

    // =========================================================================
    // Issue #49: Notification auto-dismiss, hover pause/resume, teardown cleanup, and noise filtering
    // =========================================================================

    [Fact]
    public Task Issue49_Notifications_AutoDismissHoverPauseAndPersistentRules() =>
        RunOnDedicatedUiThreadAsync(async ui =>
        {
            var tempRoot = CreateTempDirectory("issue49-notifications");
            try
            {
                var profileDir = Path.Combine(tempRoot, "profile");
                var wsDir = Path.Combine(tempRoot, "workspace");
                Directory.CreateDirectory(profileDir);
                Directory.CreateDirectory(wsDir);

                using var host = new ArcTestHost(1280, 800);
                var shell = CreateShell(wsDir, profileDir);
                shell.InfoToastAutoDismissDelayOverrideForTesting = TimeSpan.FromMilliseconds(160);
                shell.WarningToastAutoDismissDelayOverrideForTesting = TimeSpan.FromMilliseconds(220);
                host.Mount(shell);
                await ui.WaitUntilAsync(host, () => !string.IsNullOrWhiteSpace(shell.WorkspaceFolderPath));

                // 1. Info & Warning toasts without actions auto-dismiss, while remaining in drawer history.
                var infoItem = shell.ShowNotificationOnUi(NotificationSeverity.Info, "Transient info notice", source: "Test");
                var warnItem = shell.ShowNotificationOnUi(NotificationSeverity.Warning, "Transient warning notice", source: "Test");

                // 2. Error toast and Info toast WITH action button stay persistent.
                var errItem = shell.ShowNotificationOnUi(NotificationSeverity.Error, "Persistent error notice", source: "Test");
                var actionItem = shell.ShowNotificationOnUi(
                    NotificationSeverity.Info,
                    "Actionable notice",
                    source: "Test",
                    actions: [new WorkbenchNotificationAction("Inspect", IsPrimary: true, OnInvoke: () => { })]);

                await ui.DrainUiAsync(host, shell);

                await ui.WaitUntilAsync(host, () =>
                    !shell.ActiveToastNotifications.Any(n => n.Id == infoItem.Id) &&
                    !shell.ActiveToastNotifications.Any(n => n.Id == warnItem.Id),
                    timeoutMs: 3000);

                // Auto-dismissed items stay in history with Dismissed == true.
                Assert.True(shell.Notifications.Single(n => n.Id == infoItem.Id).Dismissed);
                Assert.True(shell.Notifications.Single(n => n.Id == warnItem.Id).Dismissed);

                // Error and actionable notifications remain active toasts!
                Assert.Contains(shell.ActiveToastNotifications, n => n.Id == errItem.Id);
                Assert.Contains(shell.ActiveToastNotifications, n => n.Id == actionItem.Id);

                // 3. Hovering a toast pauses auto-dismiss; moving pointer away resumes and dismisses it.
                shell.ClearAllNotificationsOnUi();
                shell.InfoToastAutoDismissDelayOverrideForTesting = TimeSpan.FromMilliseconds(200);
                var hoverItem = shell.ShowNotificationOnUi(NotificationSeverity.Info, "Hover pause test", source: "Test");
                await ui.DrainUiAsync(host, shell);

                var toastCard = host.FindAll(e =>
                    e.GetAttribute("data-slot") == "notification-toast" &&
                    e.GetAttribute("data-notification-id") == hoverItem.Id).FirstOrDefault();
                Assert.NotNull(toastCard);
                Assert.Equal("true", toastCard!.GetAttribute("data-auto-dismiss"));

                // Move pointer onto the toast -> pauses auto-dismiss past the normal duration.
                host.MoveTo(toastCard);
                await Task.Delay(340);
                await ui.DrainUiAsync(host, shell);
                Assert.Contains(shell.ActiveToastNotifications, n => n.Id == hoverItem.Id);

                // Move pointer away from the toast -> resumes and auto-dismisses cleanly.
                host.MoveTo(new Point(10, 10));
                await ui.WaitUntilAsync(host, () =>
                    !shell.ActiveToastNotifications.Any(n => n.Id == hoverItem.Id),
                    timeoutMs: 3000);
                Assert.True(shell.Notifications.Single(n => n.Id == hoverItem.Id).Dismissed);

                // 4. Disposing window cancels all pending auto-dismiss timers without leaking or throwing.
                shell.InfoToastAutoDismissDelayOverrideForTesting = TimeSpan.FromSeconds(30);
                _ = shell.ShowNotificationOnUi(NotificationSeverity.Info, "Pending timer on dispose", source: "Test");
                await ui.DrainUiAsync(host, shell);
                Assert.True(shell.ActiveNotificationAutoDismissTimerCount > 0);

                await shell.DisposeAsync();
                Assert.Equal(0, shell.ActiveNotificationAutoDismissTimerCount);
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        });

    [Fact]
    public Task Issue49_NoisyClipboardAndRoutineFileOperations_DoNotEmitToasts() =>
        RunOnDedicatedUiThreadAsync(async ui =>
        {
            var tempRoot = CreateTempDirectory("issue49-noise-filter");
            try
            {
                var profileDir = Path.Combine(tempRoot, "profile");
                var wsDir = Path.Combine(tempRoot, "workspace");
                Directory.CreateDirectory(profileDir);
                Directory.CreateDirectory(wsDir);
                var fileA = WriteFile(wsDir, "sample.cs", "class Sample {}\n");

                using var host = new ArcTestHost(1280, 800);
                var shell = CreateShell(wsDir, profileDir);
                host.Mount(shell);
                await ui.WaitUntilAsync(host, () => !string.IsNullOrWhiteSpace(shell.WorkspaceFolderPath));

                shell.ClearAllNotificationsOnUi();
                await ui.DrainUiAsync(host, shell);

                // 1. Explorer copy file / cut file -> no toast.
                shell.SetExplorerFileClipboardOnUi(fileA, isCut: false);
                Assert.True(shell.HasExplorerFileClipboard);
                Assert.Empty(shell.Notifications);

                // 2. Copy absolute path & relative path -> updates clipboard silently with no toast.
                shell.CopyPathToClipboardOnUi(fileA, relative: false);
                Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(fileA)), shell.LastCopiedClipboardText);
                Assert.Empty(shell.Notifications);

                shell.CopyPathToClipboardOnUi(fileA, relative: true);
                Assert.Equal("sample.cs", shell.LastCopiedClipboardText);
                Assert.Empty(shell.Notifications);

                // 3. Select file for compare -> no toast.
                shell.SelectFileForCompareOnUi(fileA);
                Assert.Empty(shell.Notifications);

                // 4. Copy problem message -> updates clipboard silently with no toast.
                var diagUri = new Uri(fileA);
                var diagItem = new WorkspaceDiagnosticItem(
                    DocumentUri: diagUri,
                    CanonicalUriKey: WorkspaceEditTransactionCoordinator.CanonicalUriKey(diagUri),
                    ProviderId: "csharp",
                    SessionGeneration: 1,
                    DocumentVersion: 1,
                    IsVersionVerified: true,
                    StartLineNumber: 1,
                    StartColumn: 1,
                    EndLineNumber: 1,
                    EndColumn: 5,
                    Severity: WorkspaceDiagnosticSeverity.Warning,
                    Message: "Unused local variable",
                    Code: "CS0168",
                    Source: "csharp");
                var copiedDiag = shell.CopyProblemMessageOnUi(diagItem);
                Assert.Contains("Unused local variable", copiedDiag, StringComparison.Ordinal);
                Assert.Empty(shell.Notifications);

                // 5. Copy Git commit hash / message -> updates clipboard silently with no toast.
                var commit = new GitCommitSummary(
                    Oid: "0123456789abcdef0123456789abcdef01234567",
                    ShortOid: "0123456",
                    Subject: "feat: polish UX",
                    AuthorName: "Dev",
                    AuthorEmail: "dev@example.com",
                    AuthoredAt: DateTimeOffset.UtcNow,
                    ParentOids: [],
                    Body: "Details");
                shell.CopyCommitHashOnUi(commit, shortHash: true);
                Assert.Equal("0123456", shell.LastCopiedClipboardText);
                shell.CopyCommitMessageOnUi(commit);
                Assert.Contains("feat: polish UX", shell.LastCopiedClipboardText, StringComparison.Ordinal);
                Assert.Empty(shell.Notifications);

                // 6. Copy Markdown code block -> updates clipboard silently with no toast.
                shell.CopyMarkdownCodeBlockOnUi("Console.WriteLine(42);", "block-1");
                Assert.Equal("Console.WriteLine(42);", shell.LastCopiedClipboardText);
                Assert.Empty(shell.Notifications);

                // 7. Revert clean file from disk -> succeeds silently with no toast.
                shell.OpenFileFromExplorerMenuOnUi(fileA);
                await ui.WaitUntilAsync(host, () => shell.ActiveTab is not null);
                var reverted = await ui.PumpWhileWaitingAsync(host, shell.RevertActiveTabFromDiskAsync());
                Assert.True(reverted);
                Assert.Empty(shell.Notifications);

                // 8. Error/Warning notifications still work as expected (e.g. revealing a missing path).
                shell.RevealInOsFileManagerOnUi(Path.Combine(wsDir, "does-not-exist.txt"));
                await ui.DrainUiAsync(host, shell);
                Assert.Contains(shell.Notifications, n => n.Severity == NotificationSeverity.Warning);

                await shell.DisposeAsync();
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        });

    // =========================================================================
    // Helpers
    // =========================================================================

    private static Workbench CreateShell(string path, string profileDir) =>
        new(new WorkbenchOptions
        {
            InitialPath = path,
            ProfileDirectory = profileDir,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
        });

    private static string WriteFile(string dir, string relativePath, string content)
    {
        var full = Path.Combine(dir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, Utf8NoBom);
        return full;
    }

    private static string CreateTempDirectory(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"awacode-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            return;
        try { Directory.Delete(path, recursive: true); } catch { }
    }

    private static Element? FindTabElementByPath(ArcTestHost host, string path) =>
        host.FindAll(e =>
            e.GetAttribute("data-slot") == "editor-tab" &&
            e.GetAttribute("data-tab-path") is { } tabPath &&
            Documents.PathComparer.Equals(tabPath, path)).FirstOrDefault();

    private static Element? FindImagePreviewByPath(ArcTestHost host, string path) =>
        host.FindAll(e =>
            e.GetAttribute("data-slot") == "image-preview-view" &&
            e.GetAttribute("data-file-path") is { } filePath &&
            Documents.PathComparer.Equals(filePath, path)).FirstOrDefault();

    private static Element? FindDescendantBySlot(Element root, string slotName)
    {
        if (string.Equals(root.GetAttribute("data-slot"), slotName, StringComparison.Ordinal))
            return root;
        for (int i = 0; i < root.Children.Count; i++)
        {
            var found = FindDescendantBySlot(root.Children[i], slotName);
            if (found is not null)
                return found;
        }
        return null;
    }

    private static Task RunOnDedicatedUiThreadAsync(Func<DedicatedUiThreadHarness, Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var queue = new BlockingCollection<Action>();
            var uiThreadId = Environment.CurrentManagedThreadId;
            var dispatcher = new QueueDispatcher(queue, uiThreadId);
            var previousDispatcher = Reactive.CurrentThreadDispatcher;
            var previousSync = SynchronizationContext.Current;
            Reactive.CurrentThreadDispatcher = dispatcher;
            SynchronizationContext.SetSynchronizationContext(new QueuedSyncContext(queue));

            try
            {
                var harness = new DedicatedUiThreadHarness(queue, dispatcher, uiThreadId);
                var task = body(harness);
                while (!task.IsCompleted)
                {
                    if (queue.TryTake(out var work, 10))
                        work();
                }
                while (queue.TryTake(out var remaining))
                    remaining();
                task.GetAwaiter().GetResult();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
            finally
            {
                while (queue.TryTake(out var leftover))
                {
                    try { leftover(); } catch { }
                }
                Reactive.CurrentThreadDispatcher = previousDispatcher;
                SynchronizationContext.SetSynchronizationContext(previousSync);
            }
        })
        {
            IsBackground = true,
            Name = "AwA.Code.UxIssues46_44_49Tests.UI",
        };
        thread.Start();
        return tcs.Task;
    }

    private sealed class QueuedSyncContext(BlockingCollection<Action> queue) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            try { queue.Add(() => d(state)); }
            catch (InvalidOperationException) { }
        }

        public override void Send(SendOrPostCallback d, object? state) => d(state);
    }

    private sealed class DedicatedUiThreadHarness(
        BlockingCollection<Action> queue,
        IDispatcher dispatcher,
        int uiThreadId)
    {
        public IDispatcher Dispatcher => dispatcher;
        public int UiThreadId => uiThreadId;

        public void DrainQueue()
        {
            while (queue.TryTake(out var work))
                work();
        }

        public async Task DrainUiAsync(ArcTestHost host, Workbench shell)
        {
            for (int i = 0; i < 4; i++)
            {
                DrainQueue();
                host.Frame();
                await Task.Yield();
            }
            DrainQueue();
            host.Frame();
        }

        public async Task WaitUntilAsync(ArcTestHost host, Func<bool> condition, int timeoutMs = 8000)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                DrainQueue();
                host.Frame();
                if (condition())
                    return;
                await Task.Delay(15);
            }
            DrainQueue();
            host.Frame();
            Assert.True(condition(), $"Condition was not satisfied within {timeoutMs}ms.");
        }

        public async Task<T> PumpWhileWaitingAsync<T>(ArcTestHost host, Task<T> pending, int timeoutMs = 8000)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            while (!pending.IsCompleted && Environment.TickCount64 < deadline)
            {
                DrainQueue();
                host.Frame();
                await Task.Delay(10);
            }
            DrainQueue();
            host.Frame();
            return await pending.WaitAsync(TimeSpan.FromMilliseconds(Math.Max(200, deadline - Environment.TickCount64)));
        }
    }

    private sealed class QueueDispatcher(BlockingCollection<Action> queue, int threadId) : IDispatcher
    {
        public bool CheckAccess() => Environment.CurrentManagedThreadId == threadId;

        public void Post(Action action)
        {
            ArgumentNullException.ThrowIfNull(action);
            try { queue.Add(action); }
            catch (InvalidOperationException) { }
        }
    }
}

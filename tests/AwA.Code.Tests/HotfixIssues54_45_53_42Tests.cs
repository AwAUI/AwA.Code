using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using AwA.Arc;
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
public sealed partial class HotfixIssues54_45_53_42Tests
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    // =========================================================================
    // Issue #54: Untitled Save / Save As & Platform.Files UI-thread marshaling
    // =========================================================================

    [Fact]
    public Task Issue54_UntitledFile_SaveAndSaveAs_InvokeStorageProviderOnUiThread_AndReplaceTab() =>
        RunOnDedicatedUiThreadAsync(async ui =>
        {
            var tempRoot = CreateTempDirectory("issue54-untitled");
            try
            {
                var profileDir = Path.Combine(tempRoot, "profile");
                var wsDir = Path.Combine(tempRoot, "ws");
                Directory.CreateDirectory(profileDir);
                Directory.CreateDirectory(wsDir);
                var existingPath = WriteFile(wsDir, "existing.cs", "Console.WriteLine(0);\n");
                var saveTarget1 = Path.Combine(wsDir, "saved-via-ctrl-s.txt");
                var saveTarget2 = Path.Combine(wsDir, "saved-via-save-as.txt");

                var storage = new UiThreadEnforcingStorageProvider(ui.UiThreadId);
                using var host = new ArcTestHost(1280, 800);
                var shell = CreateShell(existingPath, profileDir);
                shell.StorageProviderOverrideForTesting = storage;
                host.Mount(shell);
                await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);

                // 1. Create Untitled-1, type text, trigger Ctrl/Cmd+S (SaveTabsCore -> background -> SaveActiveTabAsAsync).
                storage.NextSavePath = saveTarget1;
                var untitled1 = shell.CreateNewUntitledFileOnUi();
                Assert.NotNull(untitled1);
                Assert.True(untitled1!.Document.IsUntitled);
                await ui.DrainUiAsync(host, shell);

                untitled1.Session.Buffer.ApplyEdits(new EditorDocumentEditBatch(
                    untitled1.Session.Buffer.Version,
                    [new EditorDocumentEdit(1, 1, 1, 1, "saved via Ctrl+S\n")]));
                await ui.DrainUiAsync(host, shell);

                var saveCmd = await ui.PumpWhileWaitingAsync(
                    host,
                    shell.DispatchCommandAsync("workbench.action.files.save").AsTask());
                Assert.True(saveCmd.Succeeded);

                await ui.WaitUntilAsync(host, () =>
                    File.Exists(saveTarget1) &&
                    shell.ActiveDocument is { IsUntitled: false } d &&
                    d.Name == "saved-via-ctrl-s.txt");

                Assert.Equal(1, storage.SaveDialogUiThreadCalls);
                Assert.Equal(0, storage.OffUiThreadViolations);
                Assert.Equal("saved via Ctrl+S\n", File.ReadAllText(saveTarget1, Utf8NoBom));

                // 2. Create Untitled-2, type text, invoke SaveActiveTabAsAsync from a background thread.
                storage.NextSavePath = saveTarget2;
                var untitled2 = shell.CreateNewUntitledFileOnUi();
                Assert.NotNull(untitled2);
                Assert.True(untitled2!.Document.IsUntitled);
                await ui.DrainUiAsync(host, shell);

                untitled2.Session.Buffer.ApplyEdits(new EditorDocumentEditBatch(
                    untitled2.Session.Buffer.Version,
                    [new EditorDocumentEdit(1, 1, 1, 1, "saved via Save As\n")]));
                await ui.DrainUiAsync(host, shell);

                bool savedAs = await ui.PumpWhileWaitingAsync(
                    host,
                    Task.Run(() => shell.SaveActiveTabAsAsync(untitled2)));
                Assert.True(savedAs);

                await ui.WaitUntilAsync(host, () =>
                    File.Exists(saveTarget2) &&
                    shell.ActiveDocument is { IsUntitled: false } d &&
                    d.Name == "saved-via-save-as.txt");

                Assert.Equal(2, storage.SaveDialogUiThreadCalls);
                Assert.Equal(0, storage.OffUiThreadViolations);
                Assert.Equal("saved via Save As\n", File.ReadAllText(saveTarget2, Utf8NoBom));

                await shell.DisposeAsync();
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        });

    [Fact]
    public Task Issue54_WorkspaceFileAndFolderDialogs_InvokeStorageProviderOnUiThread() =>
        RunOnDedicatedUiThreadAsync(async ui =>
        {
            var tempRoot = CreateTempDirectory("issue54-dialogs");
            try
            {
                var profileDir = Path.Combine(tempRoot, "profile");
                var rootA = Path.Combine(tempRoot, "rootA");
                var rootB = Path.Combine(tempRoot, "rootB");
                Directory.CreateDirectory(profileDir);
                Directory.CreateDirectory(rootA);
                Directory.CreateDirectory(rootB);
                WriteFile(rootA, "a.txt", "a\n");
                WriteFile(rootB, "b.txt", "b\n");
                var savedWorkspaceFile = Path.Combine(tempRoot, "saved.code-workspace");
                var existingWorkspaceFile = Path.Combine(tempRoot, "existing.code-workspace");
                File.WriteAllText(
                    existingWorkspaceFile,
                    "{\n  \"folders\": [{ \"path\": \"rootA\" }]\n}\n",
                    Utf8NoBom);

                var storage = new UiThreadEnforcingStorageProvider(ui.UiThreadId)
                {
                    NextOpenFilePath = existingWorkspaceFile,
                    NextOpenFolderPath = rootB,
                    NextSavePath = savedWorkspaceFile,
                };

                using var host = new ArcTestHost(1280, 800);
                var shell = CreateShell(rootA, profileDir);
                shell.StorageProviderOverrideForTesting = storage;
                host.Mount(shell);
                await ui.WaitUntilAsync(host, () => !string.IsNullOrWhiteSpace(shell.WorkspaceFolderPath));

                // 1. Commands.cs: OpenCodeWorkspaceFileFromCommandAsync called from background thread.
                var openedWs = await ui.PumpWhileWaitingAsync(
                    host,
                    Task.Run(() => shell.OpenCodeWorkspaceFileFromCommandAsync(arguments: null, CancellationToken.None)));
                Assert.NotNull(openedWs);
                Assert.Equal(1, storage.OpenFileDialogUiThreadCalls);
                Assert.Equal(0, storage.OffUiThreadViolations);

                // 2. Workbench.MultiRootWorkspace.cs: PickAndAddFolderToWorkspaceOnUi (runs inside Tasks.Run).
                shell.PickAndAddFolderToWorkspaceOnUi();
                await ui.WaitUntilAsync(host, () => storage.OpenFolderDialogUiThreadCalls == 1 && shell.WorkspaceRoots.Count >= 2);
                Assert.Equal(0, storage.OffUiThreadViolations);

                // 3. Workbench.MultiRootWorkspace.cs: PickAndSaveWorkspaceAsOnUi (runs inside Tasks.Run).
                shell.PickAndSaveWorkspaceAsOnUi();
                await ui.WaitUntilAsync(host, () => storage.SaveDialogUiThreadCalls == 1 && File.Exists(savedWorkspaceFile));
                Assert.Equal(0, storage.OffUiThreadViolations);

                await shell.DisposeAsync();
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        });

    // =========================================================================
    // Issue #45 / #48 / #46: Secondary instance UI dispatcher scheduling
    // =========================================================================

    [Fact]
    public Task Issue45_SecondaryInstanceActivation_FromBackgroundThread_DispatchesSpawnAndFocusToUiThread_WithoutWindowSpawnerOverride() =>
        RunOnDedicatedUiThreadAsync(async ui =>
        {
            var tempRoot = CreateTempDirectory("issue45-dispatch");
            var previousDefaultDispatcher = Reactive.DefaultDispatcher;
            try
            {
                // Explicitly clear Reactive.DefaultDispatcher to reproduce the exact desktop bug where
                // secondary-instance pump threads see Reactive.CurrentThreadDispatcher == null AND
                // Reactive.DefaultDispatcher == null unless the coordinator captured the UI dispatcher.
                Reactive.DefaultDispatcher = null;

                var profileDir = Path.Combine(tempRoot, "profile");
                var projectA = Path.Combine(tempRoot, "ProjectA");
                var projectB = Path.Combine(tempRoot, "ProjectB");
                Directory.CreateDirectory(profileDir);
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
                // Constructed on UI thread (where Reactive.CurrentThreadDispatcher == ui.Dispatcher),
                // WITHOUT setting WindowSpawnerOverride!
                var coordinator = new MultiWindowCoordinator(scope, baseOptions);
                Assert.Null(coordinator.WindowSpawnerOverride);
                Assert.Same(ui.Dispatcher, coordinator.AttachedUiDispatcher);

                ConcurrentQueue<(int ThreadId, bool OnUi)> spawnThreads = new();
                ConcurrentQueue<(int ThreadId, bool OnUi, Workbench Target)> focusThreads = new();

                coordinator.DesktopWindowSpawnerOnUiForTesting = opts =>
                {
                    spawnThreads.Enqueue((Environment.CurrentManagedThreadId, ui.Dispatcher.CheckAccess()));
                    return new Workbench(opts);
                };
                coordinator.WindowFocusOverride = (wb, _) =>
                {
                    focusThreads.Enqueue((Environment.CurrentManagedThreadId, ui.Dispatcher.CheckAccess(), wb));
                };

                var primary = new Workbench(baseOptions with { ApplicationScope = scope });
                coordinator.RegisterWindow(primary);

                // 1. Secondary launch with NO arguments from a background thread (double-click icon).
                bool openedEmpty = await ui.PumpWhileWaitingAsync(
                    Task.Run(async () =>
                    {
                        Assert.Null(Reactive.CurrentThreadDispatcher);
                        Assert.False(ui.Dispatcher.CheckAccess());
                        return await coordinator.HandleSecondaryInstanceArgumentsAsync([]);
                    }));
                Assert.True(openedEmpty);
                await ui.WaitUntilAsync(() => spawnThreads.Count == 1 && focusThreads.Count == 1);

                // 2. Secondary launch targeting ProjectA from a background thread -> focus existing primary on UI thread.
                bool reusedA = await ui.PumpWhileWaitingAsync(
                    Task.Run(async () =>
                    {
                        Assert.Null(Reactive.CurrentThreadDispatcher);
                        Assert.False(ui.Dispatcher.CheckAccess());
                        return await coordinator.HandleSecondaryInstanceArgumentsAsync([projectA]);
                    }));
                Assert.True(reusedA);
                await ui.WaitUntilAsync(() => focusThreads.Count == 2);
                Assert.Single(spawnThreads);

                // 3. Secondary launch targeting ProjectB with --new-window from a background thread (Jump List / CLI) -> spawn + focus on UI thread.
                bool openedB = await ui.PumpWhileWaitingAsync(
                    Task.Run(async () =>
                    {
                        Assert.Null(Reactive.CurrentThreadDispatcher);
                        Assert.False(ui.Dispatcher.CheckAccess());
                        return await coordinator.HandleSecondaryInstanceArgumentsAsync(["--new-window", projectB]);
                    }));
                Assert.True(openedB);
                await ui.WaitUntilAsync(() => spawnThreads.Count == 2 && focusThreads.Count == 3);

                foreach (var (tid, onUi) in spawnThreads)
                {
                    Assert.Equal(ui.UiThreadId, tid);
                    Assert.True(onUi);
                }
                foreach (var (tid, onUi, _) in focusThreads)
                {
                    Assert.Equal(ui.UiThreadId, tid);
                    Assert.True(onUi);
                }

                await coordinator.DrainAllWorkbenchesAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                Reactive.DefaultDispatcher = previousDefaultDispatcher;
                TryDeleteDirectory(tempRoot);
            }
        });

    [Fact]
    public async Task Issue45_OpenNewWindowWithoutOverride_AndNoUiDispatcher_ThrowsInsteadOfSpawningOffUiThread()
    {
        var previousCurrent = Reactive.CurrentThreadDispatcher;
        var previousDefault = Reactive.DefaultDispatcher;
        var tempRoot = CreateTempDirectory("issue45-nodispatcher");
        try
        {
            Reactive.CurrentThreadDispatcher = null;
            Reactive.DefaultDispatcher = null;

            var baseOptions = new WorkbenchOptions
            {
                InitialPath = tempRoot,
                ProfileDirectory = Path.Combine(tempRoot, "profile"),
                DisableExtensionHost = true,
                EnableWorkspaceTrustStartupPrompt = false,
                EnableFirstRunImportPrompt = false,
                EnableAutoUpdateChecks = false,
                IsWorkspaceTrusted = true,
            };

            await using var scope = WorkbenchCompositionRoot.CreateApplicationScope();
            var coordinator = new MultiWindowCoordinator(scope, baseOptions);
            bool spawnerInvoked = false;
            coordinator.DesktopWindowSpawnerOnUiForTesting = opts =>
            {
                spawnerInvoked = true;
                return new Workbench(opts);
            };

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => coordinator.OpenNewWindowAsync(requestedPath: null));
            Assert.Contains("UI dispatcher", ex.Message, StringComparison.Ordinal);
            Assert.False(spawnerInvoked);
        }
        finally
        {
            Reactive.CurrentThreadDispatcher = previousCurrent;
            Reactive.DefaultDispatcher = previousDefault;
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void Issue45_FormatActivationFailureDiag_IncludesSanitizedMessageAndInnerException()
    {
        var inner = new ArgumentException("bad\r\nvalue \"quoted\"");
        var outer = new InvalidOperationException("Windows must be created on the UI thread.\nLine 2", inner);

        var formatted = CodeApplication.FormatActivationFailureDiag("activation.secondary_instance_failed", outer);
        Assert.Contains("activation.secondary_instance_failed", formatted, StringComparison.Ordinal);
        Assert.Contains("error=InvalidOperationException", formatted, StringComparison.Ordinal);
        Assert.Contains("Windows must be created on the UI thread. Line 2", formatted, StringComparison.Ordinal);
        Assert.Contains("inner=ArgumentException", formatted, StringComparison.Ordinal);
        Assert.Contains("bad value 'quoted'", formatted, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', formatted);
        Assert.DoesNotContain('\r', formatted);
    }

    // =========================================================================
    // Issue #53: Windows 10 extra border vs Windows 11 ExtendClientArea
    // =========================================================================

    [Fact]
    public void Issue53_ResolveWindowDecorations_UsesNoneOnWindows10_AndExtendClientAreaOnWindows11()
    {
        // Windows 11 (build >= 22000): ExtendClientArea keeps Aero Snap + Snap Layouts.
        Assert.Equal(
            WindowDecorations.ExtendClientArea,
            Workbench.ResolveWindowDecorations(useCustomChrome: true, isWindows: true, isWindows11: true));

        // Windows 10 (build < 22000): Borderless custom frame avoids Win10 DWM outer border + 1px top inset.
        Assert.Equal(
            WindowDecorations.None,
            Workbench.ResolveWindowDecorations(useCustomChrome: true, isWindows: true, isWindows11: false));

        // macOS / Linux custom chrome.
        Assert.Equal(
            WindowDecorations.None,
            Workbench.ResolveWindowDecorations(useCustomChrome: true, isWindows: false, isWindows11: false));

        // Native OS frame (--native-frame) always uses System decorations.
        Assert.Equal(
            WindowDecorations.System,
            Workbench.ResolveWindowDecorations(useCustomChrome: false, isWindows: true, isWindows11: true));
        Assert.Equal(
            WindowDecorations.System,
            Workbench.ResolveWindowDecorations(useCustomChrome: false, isWindows: true, isWindows11: false));
        Assert.Equal(
            WindowDecorations.System,
            Workbench.ResolveWindowDecorations(useCustomChrome: false, isWindows: false, isWindows11: false));
    }

    [Fact]
    public void Issue53_ResolveWindowFrameClasses_HandlesWin10SingleBorderAndWin11ExtendedNoStacking()
    {
        // Windows 10 custom borderless frame: single 1px CSS border, no rounded-win, no extended class.
        Assert.Equal(
            "wb-frame-custom",
            Workbench.ResolveWindowFrameClasses(
                customChrome: true,
                transparentRounded: false,
                nativeWindowsRounded: false,
                maximized: false,
                inactive: false,
                nativeExtendedFrame: false));

        // Windows 11 ExtendClientArea: adds wb-frame-extended to suppress duplicate CSS border over DWM frame.
        Assert.Equal(
            "wb-frame-custom wb-frame-extended wb-frame-rounded-win",
            Workbench.ResolveWindowFrameClasses(
                customChrome: true,
                transparentRounded: false,
                nativeWindowsRounded: true,
                maximized: false,
                inactive: false,
                nativeExtendedFrame: true));

        // Maximized Windows 11 drops extended and rounding classes.
        Assert.Equal(
            "wb-frame-custom wb-frame-maximized",
            Workbench.ResolveWindowFrameClasses(
                customChrome: true,
                transparentRounded: false,
                nativeWindowsRounded: true,
                maximized: true,
                inactive: false,
                nativeExtendedFrame: true));
    }

    // =========================================================================
    // Issue #42 (follow-up): Markdown Live Editor inline multi-line sizing
    // =========================================================================

    [Fact]
    public void Issue42_MarkdownInlineEditor_EstimatesSoftWrappingAndCjkLinesAccurately()
    {
        // Short single line stays at minimum height (44px).
        Assert.Equal(1, MarkdownPreviewView.EstimateInlineEditorVisualLineCount("Hello world", 520));
        Assert.Equal(44, MarkdownPreviewView.ComputeInlineEditorHeightPx("Hello world", 520));

        // Single very long ASCII paragraph with ZERO hard newlines must expand to fit soft-wrapped lines.
        var longParagraph = new string('a', 320);
        int wrappedLines = MarkdownPreviewView.EstimateInlineEditorVisualLineCount(longParagraph, 400);
        int wrappedHeight = MarkdownPreviewView.ComputeInlineEditorHeightPx(longParagraph, 400);
        Assert.True(wrappedLines >= 6, $"Expected >= 6 visual lines for 320 chars in 400px, got {wrappedLines}");
        Assert.True(wrappedHeight >= 140, $"Expected >= 140px height for wrapped paragraph, got {wrappedHeight}");

        // CJK wide characters count as 2 columns each so Chinese paragraphs without '\n' do not get clipped.
        var cjkParagraph = string.Concat(Enumerable.Repeat("这是一段较长的中文测试段落用于验证软折行高度计算。", 5));
        int cjkLines = MarkdownPreviewView.EstimateInlineEditorVisualLineCount(cjkParagraph, 400);
        int cjkHeight = MarkdownPreviewView.ComputeInlineEditorHeightPx(cjkParagraph, 400);
        Assert.True(cjkLines >= 4, $"Expected >= 4 visual lines for CJK paragraph, got {cjkLines}");
        Assert.True(cjkHeight >= 100, $"Expected >= 100px height for CJK paragraph, got {cjkHeight}");

        // Very tall 60-line code block caps cleanly at 640px (scrolling vertically via overflow-y:auto).
        var hugeCodeBlock = string.Join('\n', Enumerable.Range(1, 60).Select(i => $"Console.WriteLine({i});"));
        Assert.Equal(60, MarkdownPreviewView.EstimateInlineEditorVisualLineCount(hugeCodeBlock, 600));
        Assert.Equal(640, MarkdownPreviewView.ComputeInlineEditorHeightPx(hugeCodeBlock, 600));
    }

    [Fact]
    public Task Issue42_MarkdownLiveEditor_MultiLineAndWrappedBlocks_AreNotClippedByOuterWrapper() =>
        RunOnDedicatedUiThreadAsync(async ui =>
        {
            var tempRoot = CreateTempDirectory("issue42-md");
            try
            {
                var profileDir = Path.Combine(tempRoot, "profile");
                var wsDir = Path.Combine(tempRoot, "ws");
                Directory.CreateDirectory(profileDir);
                Directory.CreateDirectory(wsDir);

                var longCjkLine = string.Concat(Enumerable.Repeat("实时编辑多行文本与超长中文段落不应被外层容器裁切显示不全，", 6));
                var codeLines = string.Join('\n', Enumerable.Range(1, 14).Select(i => $"var line{i} = \"multiline code block content {i}\";"));
                var markdown = $"# Title\n\n{longCjkLine}\n\n```csharp\n{codeLines}\n```\n";
                var mdPath = WriteFile(wsDir, "LongLines.md", markdown);

                using var host = new ArcTestHost(1280, 840);
                var shell = CreateShell(mdPath, profileDir);
                host.Mount(new MarkdownPreviewTestHostHarness(shell));
                await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
                await ui.DrainUiAsync(host, shell);

                Assert.True(shell.OpenMarkdownEditorOnUi(tab: null, toSide: true));
                await ui.DrainUiAsync(host, shell);

                // 1. Click long soft-wrapped CJK paragraph (1 hard line, multiple visual lines).
                var paragraph = Assert.Single(host.FindAllBySlot("md-paragraph"));
                host.Click(paragraph);
                await ui.DrainUiAsync(host, shell);

                var wrapper = Assert.Single(host.FindAllBySlot("md-inline-editor"));
                var input = Assert.Single(host.FindAllBySlot("md-inline-editor-input"));

                int visualLines = int.Parse(input.GetAttribute("data-visual-lines")!, CultureInfo.InvariantCulture);
                int editorHeightPx = int.Parse(input.GetAttribute("data-editor-height-px")!, CultureInfo.InvariantCulture);
                Assert.True(visualLines >= 4, $"Expected >= 4 wrapped visual lines, got {visualLines}");
                Assert.True(editorHeightPx >= 100, $"Expected >= 100px height, got {editorHeightPx}");

                var inputStyle = input.GetAttribute("style") ?? string.Empty;
                var wrapperStyle = wrapper.GetAttribute("style") ?? string.Empty;
                Assert.Contains("overflow-y:auto", inputStyle, StringComparison.Ordinal);
                Assert.Contains($"height:{editorHeightPx}px", inputStyle, StringComparison.Ordinal);
                Assert.DoesNotContain("overflow:hidden", wrapperStyle, StringComparison.Ordinal);

                var wrapperRect = wrapper.GetBoundingClientRect();
                var inputRect = input.GetBoundingClientRect();
                Assert.True(inputRect.Height >= 100f, $"Expected laid-out TextArea height >= 100px, got {inputRect.Height}");
                Assert.True(wrapperRect.Height >= inputRect.Height, $"Wrapper ({wrapperRect.Height}) must not clip TextArea ({inputRect.Height})");

                shell.CommitMarkdownInlineEditOnUi();
                await ui.DrainUiAsync(host, shell);

                // 2. Click 16-line fenced code block and verify full height is laid out without clipping.
                var codeBlock = Assert.Single(host.FindAllBySlot("md-code-block"));
                host.Click(codeBlock);
                await ui.DrainUiAsync(host, shell);

                var codeWrapper = Assert.Single(host.FindAllBySlot("md-inline-editor"));
                var codeInput = Assert.Single(host.FindAllBySlot("md-inline-editor-input"));
                var codeWrapperRect = codeWrapper.GetBoundingClientRect();
                var codeInputRect = codeInput.GetBoundingClientRect();
                Assert.True(codeInputRect.Height >= 320f, $"Expected >= 320px height for 16-line code block, got {codeInputRect.Height}");
                Assert.True(codeWrapperRect.Height >= codeInputRect.Height, $"Code wrapper ({codeWrapperRect.Height}) must not clip TextArea ({codeInputRect.Height})");

                shell.DisposeMarkdownPreviewOnUi();
                await ui.DrainUiAsync(host, shell);
                await shell.DisposeAsync();
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        });

    // =========================================================================
    // Test Infrastructure
    // =========================================================================

    private static Workbench CreateShell(string initialPath, string profileDir) =>
        new(new WorkbenchOptions
        {
            InitialPath = initialPath,
            ProfileDirectory = profileDir,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            EnableWorkspaceTrustStartupPrompt = false,
            EnableFirstRunImportPrompt = false,
            EnableAutoUpdateChecks = false,
            IsWorkspaceTrusted = true,
        });

    private static string WriteFile(string directory, string name, string content)
    {
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, content, Utf8NoBom);
        return path;
    }

    private static string CreateTempDirectory(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"awa-hotfix-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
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

    private sealed class UiThreadEnforcingStorageProvider(int uiThreadId) : StorageProvider
    {
        private int saveDialogUiCalls;
        private int openFileDialogUiCalls;
        private int openFolderDialogUiCalls;
        private int offUiThreadViolations;

        public string? NextSavePath { get; set; }
        public string? NextOpenFilePath { get; set; }
        public string? NextOpenFolderPath { get; set; }

        public int SaveDialogUiThreadCalls => Volatile.Read(ref saveDialogUiCalls);
        public int OpenFileDialogUiThreadCalls => Volatile.Read(ref openFileDialogUiCalls);
        public int OpenFolderDialogUiThreadCalls => Volatile.Read(ref openFolderDialogUiCalls);
        public int OffUiThreadViolations => Volatile.Read(ref offUiThreadViolations);

        private void AssertUiThread(string apiName)
        {
            if (Environment.CurrentManagedThreadId != uiThreadId)
            {
                Interlocked.Increment(ref offUiThreadViolations);
                throw new InvalidOperationException(
                    $"{apiName} must be called on UI thread {uiThreadId}, but was called on thread {Environment.CurrentManagedThreadId}.");
            }
        }

        public override Task<StorageFile?> SaveFileAsync(FilePickerOptions options)
        {
            AssertUiThread(nameof(SaveFileAsync));
            Interlocked.Increment(ref saveDialogUiCalls);
            var target = NextSavePath;
            return Task.FromResult<StorageFile?>(string.IsNullOrWhiteSpace(target) ? null : new FakeStorageFile(target));
        }

        public override Task<IReadOnlyList<StorageFile>> OpenFilesAsync(FilePickerOptions options)
        {
            AssertUiThread(nameof(OpenFilesAsync));
            Interlocked.Increment(ref openFileDialogUiCalls);
            var target = NextOpenFilePath;
            IReadOnlyList<StorageFile> result = string.IsNullOrWhiteSpace(target)
                ? Array.Empty<StorageFile>()
                : [new FakeStorageFile(target)];
            return Task.FromResult(result);
        }

        public override Task<StorageFolder?> OpenFolderAsync(FilePickerOptions options)
        {
            AssertUiThread(nameof(OpenFolderAsync));
            Interlocked.Increment(ref openFolderDialogUiCalls);
            var target = NextOpenFolderPath;
            return Task.FromResult<StorageFolder?>(string.IsNullOrWhiteSpace(target) ? null : new FakeStorageFolder(target));
        }
    }

    private sealed class FakeStorageFile(string path) : StorageFile
    {
        public override string Name => System.IO.Path.GetFileName(path);
        public override string Path => path;
        public override Task<Stream> OpenReadAsync() => Task.FromResult<Stream>(File.OpenRead(path));
        public override Task<Stream> OpenWriteAsync() => Task.FromResult<Stream>(File.Create(path));
    }

    private sealed class FakeStorageFolder(string path) : StorageFolder
    {
        public override string Name => System.IO.Path.GetFileName(path);
        public override string Path => path;
        public override Task<IReadOnlyList<StorageFile>> GetFilesAsync() => Task.FromResult<IReadOnlyList<StorageFile>>(Array.Empty<StorageFile>());
        public override Task<IReadOnlyList<StorageFolder>> GetFoldersAsync() => Task.FromResult<IReadOnlyList<StorageFolder>>(Array.Empty<StorageFolder>());
    }

    private sealed partial class MarkdownPreviewTestHostHarness(Workbench shell) : Component
    {
        protected override Node Build() =>
            new Div
            {
                Style = "display:flex;flex-direction:row;width:100%;height:100%;min-width:0;min-height:0;overflow:hidden;",
                Children =
                [
                    new Div
                    {
                        Style = "flex:1;min-width:0;min-height:0;display:flex;flex-direction:column;",
                        Children = [shell],
                    },
                    new Div
                    {
                        Style = "width:540px;flex-shrink:0;min-height:0;display:flex;flex-direction:column;",
                        Children = [new MarkdownPreviewView(shell)],
                    },
                ],
            };
    }

    private static Task RunOnDedicatedUiThreadAsync(Func<DedicatedUiThreadHarness, Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var queue = new BlockingCollection<Action>();
            var uiThreadId = Environment.CurrentManagedThreadId;
            var syncContext = new QueuedSyncContext(queue);
            var dispatcher = new QueueDispatcher(queue, uiThreadId);
            var previousSync = SynchronizationContext.Current;
            var previousDispatcher = Reactive.CurrentThreadDispatcher;
            SynchronizationContext.SetSynchronizationContext(syncContext);
            Reactive.CurrentThreadDispatcher = dispatcher;
            try
            {
                var harness = new DedicatedUiThreadHarness(queue, dispatcher, uiThreadId);
                var task = body(harness);
                while (!task.IsCompleted)
                {
                    if (queue.TryTake(out var work, millisecondsTimeout: 10))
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
            Name = "AwA.Code.HotfixTests.UI",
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

        public async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 8000)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                DrainQueue();
                if (condition())
                    return;
                await Task.Delay(15);
            }
            DrainQueue();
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

        public async Task<T> PumpWhileWaitingAsync<T>(Task<T> pending, int timeoutMs = 8000)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            while (!pending.IsCompleted && Environment.TickCount64 < deadline)
            {
                DrainQueue();
                await Task.Delay(10);
            }
            DrainQueue();
            return await pending.WaitAsync(TimeSpan.FromMilliseconds(Math.Max(200, deadline - Environment.TickCount64)));
        }
    }

    private sealed class QueueDispatcher(BlockingCollection<Action> queue, int threadId) : IDispatcher
    {
        public bool CheckAccess() => Environment.CurrentManagedThreadId == threadId;

        public void Post(Action action)
        {
            ArgumentNullException.ThrowIfNull(action);
            try
            {
                queue.Add(action);
            }
            catch (InvalidOperationException)
            {
                // Queue completed during teardown.
            }
        }
    }
}

using System.Collections.Concurrent;
using System.Text;
using AwA.Arc;
using AwA.Arc.Tests;
using AwA.Code.Core.Workspace;
using AwA.Code.Desktop;
using AwAUI.Threading;
using AwAUI.UI;
using Xunit;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class FirstRunEditorImportTests : IDisposable
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
    private readonly DirectoryInfo tempRoot;
    private readonly TestDispatcher queue = new();
    private readonly IDispatcher? previousDispatcher;

    public FirstRunEditorImportTests()
    {
        previousDispatcher = Reactive.CurrentThreadDispatcher;
        Reactive.CurrentThreadDispatcher = queue;
        tempRoot = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), $"awacode-first-run-import-{Guid.NewGuid():N}"));
    }

    public void Dispose()
    {
        Reactive.CurrentThreadDispatcher = previousDispatcher;
        queue.Actions.Dispose();
        try
        {
            if (tempRoot.Exists)
                tempRoot.Delete(recursive: true);
        }
        catch
        {
            // Ignore temp cleanup races.
        }
    }

    [Fact]
    public void DetectInstalledEditorProfiles_DiscoversAllSupportedIdes_AndSkipsEmptyFolders()
    {
        var fakeAppData = Path.Combine(tempRoot.FullName, "AppData");
        CreateFakeEditorUserDir(fakeAppData, "Code", settingsJson: """{"editor.tabSize": 4}""");
        CreateFakeEditorUserDir(fakeAppData, "Cursor",
            settingsJson: """{"editor.fontSize": 15}""",
            keybindingsJson: """[{"key": "ctrl+k ctrl+i", "command": "editor.action.showHover"}]""",
            snippets: [("csharp.json", """{"Log":{"prefix":"cwlog","body":["Console.WriteLine($1);"]}}""")]);
        CreateFakeEditorUserDir(fakeAppData, "Windsurf", settingsJson: """{"editor.wordWrap": "on"}""");
        CreateFakeEditorUserDir(fakeAppData, "Trae", settingsJson: """{"files.autoSave": "afterDelay"}""");
        CreateFakeEditorUserDir(fakeAppData, "Antigravity", settingsJson: """{"editor.minimap.enabled": false}""");
        CreateFakeEditorUserDir(fakeAppData, "Kiro", snippets: [("global.code-snippets", """{"Todo":{"prefix":"todo","body":["// TODO: $1"]}}""")]);
        // Empty Positron/User should be ignored automatically.
        Directory.CreateDirectory(Path.Combine(fakeAppData, "Positron", "User"));

        var detected = VsCodeProfileImporter.DetectInstalledEditorProfiles(platformConfigRootOverride: fakeAppData);

        Assert.Equal(6, detected.Count);
        Assert.Equal(["vscode", "cursor", "windsurf", "trae", "antigravity", "kiro"], detected.Select(d => d.Id).ToArray());

        var cursor = detected.Single(d => d.Id == "cursor");
        Assert.Equal(EditorImportSourceKind.Cursor, cursor.Kind);
        Assert.Equal("Cursor", cursor.DisplayName);
        Assert.Equal("CR", cursor.ShortBadge);
        Assert.True(cursor.HasSettingsFile);
        Assert.True(cursor.HasKeybindingsFile);
        Assert.Equal(1, cursor.SnippetFileCount);
        Assert.NotNull(cursor.LastModifiedUtc);

        var kiro = detected.Single(d => d.Id == "kiro");
        Assert.False(kiro.HasSettingsFile);
        Assert.Equal(1, kiro.SnippetFileCount);
    }

    [Fact]
    public async Task ImportAsync_MergesSettingsKeybindingsAndSnippetsIdempotently_AndDescendsFromAppRoot()
    {
        var fakeAppData = Path.Combine(tempRoot.FullName, "AppData2");
        var cursorAppRoot = Path.Combine(fakeAppData, "Cursor");
        var cursorUserDir = CreateFakeEditorUserDir(
            fakeAppData,
            "Cursor",
            settingsJson: """{"editor.fontSize": 16, "editor.wordWrap": "on"}""",
            keybindingsJson: """[{"key": "ctrl+alt+p", "command": "workbench.action.quickOpen"}]""",
            snippets:
            [
                ("csharp.json", """{"CursorLog":{"prefix":"clog","body":["Console.WriteLine(\"cursor\");"]}}"""),
                ("global.code-snippets", """{"CursorBanner":{"prefix":"cban","body":["// Cursor Banner"]}}"""),
            ]);

        // Passing the app root (`.../Cursor`) automatically resolves to `.../Cursor/User`.
        Assert.Equal(Path.GetFullPath(cursorUserDir), VsCodeProfileImporter.TryDetectVsCodeUserDirectory(cursorAppRoot));
        Assert.Equal("Cursor", VsCodeProfileImporter.InferSourceDisplayName(cursorUserDir));

        var targetProfile = Path.Combine(tempRoot.FullName, "target-profile");
        Directory.CreateDirectory(targetProfile);

        var preview = await VsCodeProfileImporter.InspectAsync(cursorUserDir, targetProfile);
        Assert.Equal("Cursor", preview.SourceDisplayName);
        Assert.Equal(2, preview.ImportableSettingsCount);
        Assert.Equal(1, preview.ImportableKeybindingsCount);
        Assert.Equal(2, preview.ImportableSnippetFilesCount);
        Assert.Equal(0, preview.ExistingSnippetFilesCount);

        var first = await VsCodeProfileImporter.ImportAsync(
            cursorUserDir,
            targetProfile,
            new VsCodeImportOptions(ImportSettings: true, ImportKeybindings: true, OverwriteExistingSettings: false, ImportSnippets: true));
        Assert.True(first.Succeeded);
        Assert.Equal(2, first.ImportedSettingsCount);
        Assert.Equal(1, first.ImportedKeybindingsCount);
        Assert.Equal(2, first.ImportedSnippetFilesCount);
        Assert.Equal(0, first.SkippedSnippetFilesCount);
        Assert.True(File.Exists(Path.Combine(targetProfile, "snippets", "csharp.json")));
        Assert.True(File.Exists(Path.Combine(targetProfile, "snippets", "global.code-snippets")));

        // Second run without overwrite skips existing snippets cleanly.
        var second = await VsCodeProfileImporter.ImportAsync(
            cursorUserDir,
            targetProfile,
            new VsCodeImportOptions(ImportSettings: true, ImportKeybindings: true, OverwriteExistingSettings: false, ImportSnippets: true));
        Assert.True(second.Succeeded);
        Assert.Equal(0, second.ImportedSnippetFilesCount);
        Assert.Equal(2, second.SkippedSnippetFilesCount);

        // Overwrite run replaces existing snippets.
        var overwrite = await VsCodeProfileImporter.ImportAsync(
            cursorUserDir,
            targetProfile,
            new VsCodeImportOptions(ImportSettings: false, ImportKeybindings: false, OverwriteExistingSettings: true, ImportSnippets: true));
        Assert.True(overwrite.Succeeded);
        Assert.Equal(2, overwrite.ImportedSnippetFilesCount);
        Assert.Equal(0, overwrite.SkippedSnippetFilesCount);
    }

    [Fact]
    public void FirstRunOnboardingStore_PersistsAtomically_AndRecoversFromCorruptJson()
    {
        var profileDir = Path.Combine(tempRoot.FullName, "onboarding-profile");
        var store = new FirstRunOnboardingStore(profileDir);

        Assert.False(store.IsCompleted());
        Assert.Null(store.TryLoadSnapshot());

        Assert.True(store.MarkCompleted("imported", "cursor", "Cursor", "/fake/Cursor/User"));
        Assert.True(store.IsCompleted());

        var snap = store.TryLoadSnapshot();
        Assert.NotNull(snap);
        Assert.True(snap!.Completed);
        Assert.Equal("imported", snap.Action);
        Assert.Equal("cursor", snap.ImportedFromId);
        Assert.Equal("Cursor", snap.ImportedFromName);
        Assert.Equal("/fake/Cursor/User", snap.ImportedFromPath);
        Assert.NotNull(snap.CompletedAtUtc);

        // Corrupt JSON recovers safely without throwing.
        File.WriteAllText(store.StoreFilePath, "{ broken json !!!", Utf8NoBom);
        Assert.False(store.IsCompleted());
        Assert.Null(store.TryLoadSnapshot());

        Assert.True(store.MarkCompleted("skipped"));
        Assert.True(store.IsCompleted());
        Assert.Equal("skipped", store.TryLoadSnapshot()?.Action);

        Assert.True(store.Reset());
        Assert.False(store.IsCompleted());
    }

    [Fact]
    public void Workbench_FirstRunLaunch_AutoOpensMultiIdeWizard_ImportsFromCursor_AndNeverReopensOnSecondLaunch()
    {
        var workspaceDir = Path.Combine(tempRoot.FullName, "first-run-ws");
        var profileDir = Path.Combine(tempRoot.FullName, "first-run-profile");
        var fakeAppData = Path.Combine(tempRoot.FullName, "first-run-appdata");
        Directory.CreateDirectory(workspaceDir);
        Directory.CreateDirectory(profileDir);

        var filePath = Path.Combine(workspaceDir, "Program.cs");
        File.WriteAllText(filePath, "Console.WriteLine(1);\n", Utf8NoBom);

        CreateFakeEditorUserDir(fakeAppData, "Code", settingsJson: """{"editor.tabSize": 4}""");
        CreateFakeEditorUserDir(
            fakeAppData,
            "Cursor",
            settingsJson: """{"editor.fontSize": 17, "editor.wordWrap": "on"}""",
            keybindingsJson: """[{"key": "ctrl+alt+m", "command": "workbench.action.toggleMinimap"}]""",
            snippets: [("csharp.json", """{"CursorQuick":{"prefix":"cqk","body":["Console.WriteLine(\"from-cursor\");"]}}""")]);
        CreateFakeEditorUserDir(fakeAppData, "Windsurf", settingsJson: """{"editor.tabSize": 2}""");

        using (var host = new ArcTestHost(1280, 760))
        {
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = filePath,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
                IsWorkspaceTrusted = true,
                EnableFirstRunImportPrompt = true,
                FirstRunImportConfigRootOverrideForTesting = fakeAppData,
            });
            host.Mount(shell);

            // First launch automatically displays the First-Run Import Wizard with VS Code, Cursor & Windsurf cards!
            WaitUiCondition(host, () =>
                shell.IsFirstRunImportOnboardingActiveOnUi
                && !shell.VsCodeImportBusyState.Peek()
                && shell.VsCodeImportPreviewState.Peek() is not null);

            var sources = shell.VsCodeImportDetectedSourcesState.Peek();
            Assert.Equal(3, sources.Count);
            Assert.Equal("vscode", shell.VsCodeImportSelectedSourceState.Peek()?.Id);

            var rendered = shell.RenderVsCodeImportDialogOnUi();
            Assert.NotNull(rendered);
            var dialogCard = FindNodeBySlot(rendered!, "vscode-import-dialog");
            Assert.NotNull(dialogCard);
            Assert.Equal("true", dialogCard!.Attributes["data-first-run"]);
            Assert.NotNull(FindNodeBySlot(rendered!, "vscode-import-first-run-badge"));
            Assert.NotNull(FindNodeBySlot(rendered!, "vscode-import-source-vscode"));
            Assert.NotNull(FindNodeBySlot(rendered!, "vscode-import-source-cursor"));
            Assert.NotNull(FindNodeBySlot(rendered!, "vscode-import-source-windsurf"));
            Assert.IsType<Image>(FindNodeBySlot(rendered!, "vscode-import-source-logo-vscode"));
            Assert.IsType<Image>(FindNodeBySlot(rendered!, "vscode-import-source-logo-cursor"));
            Assert.IsType<Image>(FindNodeBySlot(rendered!, "vscode-import-source-logo-windsurf"));
            Assert.NotNull(FindNodeBySlot(rendered!, "vscode-import-snippets-checkbox"));

            // Switch source card to Cursor and verify live re-inspection!
            var cursorSource = sources.Single(s => s.Id == "cursor");
            shell.SelectImportSourceOnUi(cursorSource);
            WaitUiCondition(host, () =>
                !shell.VsCodeImportBusyState.Peek()
                && shell.VsCodeImportSelectedSourceState.Peek()?.Id == "cursor"
                && shell.VsCodeImportPreviewState.Peek()?.SourceDisplayName == "Cursor");

            var cursorPreview = shell.VsCodeImportPreviewState.Peek()!;
            Assert.Equal(2, cursorPreview.ImportableSettingsCount);
            Assert.Equal(1, cursorPreview.ImportableKeybindingsCount);
            Assert.Equal(1, cursorPreview.ImportableSnippetFilesCount);

            // Execute one-click import from Cursor!
            var result = RunAndPump(host, () => shell.ExecuteVsCodeImportAsync());
            Assert.True(result.Succeeded, result.ErrorMessage);
            Assert.Equal(2, result.ImportedSettingsCount);
            Assert.Equal(1, result.ImportedKeybindingsCount);
            Assert.Equal(1, result.ImportedSnippetFilesCount);

            DrainUi(host, shell);

            Assert.False(shell.IsVsCodeImportDialogOpenOnUi);
            Assert.Equal(17, shell.ConfigurationSnapshot.Get<int>("editor.fontSize", fallback: 14));
            Assert.Equal("on", shell.ConfigurationSnapshot.Get<string>("editor.wordWrap", fallback: "off"));
            Assert.Contains(shell.UserKeybindingsSnapshot.Rules, r => r.CommandId == "workbench.action.toggleMinimap");
            Assert.Contains(shell.GetSnippetsForLanguage("csharp"), s => s.Prefixes.Contains("cqk"));
            Assert.Contains(shell.Notifications, n => n.Source == "Cursor 导入" && n.Severity == NotificationSeverity.Info);

            // Onboarding completion persisted cleanly.
            var persisted = shell.FirstRunOnboardingStore.TryLoadSnapshot();
            Assert.NotNull(persisted);
            Assert.True(persisted!.Completed);
            Assert.Equal("imported", persisted.Action);
            Assert.Equal("cursor", persisted.ImportedFromId);
            Assert.Equal("Cursor", persisted.ImportedFromName);
        }

        // Second launch with the SAME profile directory must NOT re-open the First-Run Import Wizard!
        using (var host2 = new ArcTestHost(1280, 760))
        {
            var shell2 = new Workbench(new WorkbenchOptions
            {
                InitialPath = filePath,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
                IsWorkspaceTrusted = true,
                EnableFirstRunImportPrompt = true,
                FirstRunImportConfigRootOverrideForTesting = fakeAppData,
            });
            host2.Mount(shell2);
            DrainUi(host2, shell2);
            for (int i = 0; i < 8; i++)
            {
                if (queue.Actions.TryTake(out var work, TimeSpan.FromMilliseconds(20)))
                    work();
                host2.Frame();
            }

            Assert.False(shell2.IsVsCodeImportDialogOpenOnUi);
            Assert.Equal(17, shell2.ConfigurationSnapshot.Get<int>("editor.fontSize", fallback: 14));
        }
    }

    [Fact]
    public void Workbench_FirstRunSkip_PersistsCompleted_AndSequencesWorkspaceTrustWithoutStacking()
    {
        var workspaceDir = Path.Combine(tempRoot.FullName, "untrusted-ws");
        var profileDir = Path.Combine(tempRoot.FullName, "untrusted-profile");
        var fakeAppData = Path.Combine(tempRoot.FullName, "untrusted-appdata");
        Directory.CreateDirectory(workspaceDir);
        Directory.CreateDirectory(profileDir);
        File.WriteAllText(Path.Combine(workspaceDir, "index.ts"), "export const x = 1;\n", Utf8NoBom);
        CreateFakeEditorUserDir(fakeAppData, "Cursor", settingsJson: """{"editor.tabSize": 2}""");

        using var host = new ArcTestHost(1280, 760);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = workspaceDir,
            ProfileDirectory = profileDir,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            IsWorkspaceTrusted = false,
            EnableWorkspaceTrustStartupPrompt = true,
            EnableFirstRunImportPrompt = true,
            FirstRunImportConfigRootOverrideForTesting = fakeAppData,
        });
        host.Mount(shell);

        // First-Run Import opens FIRST; Workspace Trust modal is cleanly deferred (never stacked!).
        WaitUiCondition(host, () =>
            shell.IsFirstRunImportOnboardingActiveOnUi
            && !shell.VsCodeImportBusyState.Peek());
        Assert.False(shell.IsWorkspaceTrustPromptOpenOnUi);

        // User clicks "跳过，从零开始" -> onboarding marked skipped, then Workspace Trust opens cleanly!
        shell.CloseVsCodeImportDialogOnUi();
        Assert.False(shell.IsVsCodeImportDialogOpenOnUi);
        Assert.Equal("skipped", shell.FirstRunOnboardingStore.TryLoadSnapshot()?.Action);

        WaitUiCondition(host, () => shell.IsWorkspaceTrustPromptOpenOnUi);
        Assert.True(shell.IsWorkspaceTrustPromptOpenOnUi);
    }

    [Fact]
    public void WorkbenchOptions_FromArgs_EnablesFirstRunImportByDefault_AndRespectsDisableFlags()
    {
        var prev = Environment.GetEnvironmentVariable("AWACODE_DISABLE_FIRST_RUN_IMPORT");
        try
        {
            Environment.SetEnvironmentVariable("AWACODE_DISABLE_FIRST_RUN_IMPORT", null);
            var defaultOpts = WorkbenchOptions.FromArgs([]);
            Assert.True(defaultOpts.EnableFirstRunImportPrompt);

            var disabledByArg = WorkbenchOptions.FromArgs(["--no-first-run-import"]);
            Assert.False(disabledByArg.EnableFirstRunImportPrompt);

            var disabledByAlias = WorkbenchOptions.FromArgs(["--skip-import-prompt"]);
            Assert.False(disabledByAlias.EnableFirstRunImportPrompt);
        }
        finally
        {
            Environment.SetEnvironmentVariable("AWACODE_DISABLE_FIRST_RUN_IMPORT", prev);
        }
    }

    private static string CreateFakeEditorUserDir(
        string appDataRoot,
        string productFolderName,
        string? settingsJson = null,
        string? keybindingsJson = null,
        IReadOnlyList<(string FileName, string Content)>? snippets = null)
    {
        var userDir = Path.Combine(appDataRoot, productFolderName, "User");
        Directory.CreateDirectory(userDir);

        if (settingsJson is not null)
            File.WriteAllText(Path.Combine(userDir, "settings.json"), settingsJson, Utf8NoBom);
        if (keybindingsJson is not null)
            File.WriteAllText(Path.Combine(userDir, "keybindings.json"), keybindingsJson, Utf8NoBom);
        if (snippets is { Count: > 0 })
        {
            var snippetsDir = Path.Combine(userDir, "snippets");
            Directory.CreateDirectory(snippetsDir);
            for (int i = 0; i < snippets.Count; i++)
                File.WriteAllText(Path.Combine(snippetsDir, snippets[i].FileName), snippets[i].Content, Utf8NoBom);
        }

        return userDir;
    }

    private void DrainUi(ArcTestHost host, Workbench shell)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (shell.IsBusy || queue.Actions.Count > 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out draining Workbench UI queue.");
            if (queue.Actions.TryTake(out var work, TimeSpan.FromMilliseconds(50)))
            {
                work();
                host.Frame();
            }
        }
        host.AdvanceClock(50);
    }

    private void WaitUiCondition(ArcTestHost host, Func<bool> condition, int timeoutMs = 10_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for UI condition.");
            if (queue.Actions.TryTake(out var work, TimeSpan.FromMilliseconds(20)))
            {
                work();
                host.Frame();
            }
        }

        while (queue.Actions.TryTake(out var remaining))
        {
            remaining();
            host.Frame();
        }
    }

    private T RunAndPump<T>(ArcTestHost host, Func<Task<T>> action, int timeoutMs = 15_000)
    {
        var task = action();
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!task.IsCompleted)
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for async operation.");
            if (queue.Actions.TryTake(out var work, TimeSpan.FromMilliseconds(20)))
            {
                work();
                host.Frame();
            }
        }

        while (queue.Actions.TryTake(out var remaining))
        {
            remaining();
            host.Frame();
        }
        return task.GetAwaiter().GetResult();
    }

    private static ElementNode? FindNodeBySlot(Node root, string slot)
    {
        if (root is not ElementNode el)
            return null;

        if (string.Equals(el.Attributes["data-slot"], slot, StringComparison.Ordinal))
            return el;

        foreach (var child in el.Children)
        {
            if (FindNodeBySlot(child, slot) is { } found)
                return found;
        }
        return null;
    }

    private sealed class TestDispatcher : IDispatcher
    {
        private readonly int owner = Environment.CurrentManagedThreadId;
        public readonly BlockingCollection<Action> Actions = new();
        public bool CheckAccess() => Environment.CurrentManagedThreadId == owner;
        public void Post(Action action) => Actions.Add(action);
    }
}

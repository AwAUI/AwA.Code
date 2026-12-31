using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Editing;
using AwA.Code.Core.LanguageServices;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed partial class WorkbenchSettingsAndExplorerTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-p7-settings-exp-");

    [Fact]
    public Task SettingsUi_RendersWithZeroDiagnostics_FiltersAndPersistsPreservingUnknownKeys_HotReloadsAndResets() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("settings-ui-full");
            var csFile = WriteFile(wsDir, "Program.cs", "class Program {}\n");

            var userSettingsPath = Path.Combine(profileDir, "settings.json");
            File.WriteAllText(
                userSettingsPath,
                """
                {
                  // User custom comment and unrelated extension keys
                  "custom.extension.keepMe": { "nested": [1, 2, 3], "flag": true },
                  "other.unknownKey": "preserve-me",
                }
                """,
                Utf8NoBom);

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: csFile, isTrusted: false, initialSidebarView: "settings");
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);
            await shell.ReloadConfigurationAsync();
            await ui.DrainUiAsync(host, shell);

            // 1. Settings UI renders cleanly with zero AwAUI diagnostics and covers core catalog + trust card.
            Assert.Empty(host.Diagnostics);
            Assert.Single(host.FindAllBySlot("settings-panel"));
            Assert.Single(host.FindAllBySlot("settings-workspace-trust"));
            var initialItems = host.FindAllBySlot("settings-item");
            Assert.True(initialItems.Count >= 12);

            // 2. Real-time search filters settings by key, Chinese title, and clears back cleanly.
            shell.SetSettingsSearchQuery("formatOnSave");
            await ui.DrainUiAsync(host, shell);
            var formatOnly = host.FindAllBySlot("settings-item");
            var singleFmt = Assert.Single(formatOnly);
            Assert.Equal("editor.formatOnSave", singleFmt.GetAttribute("data-setting-key"));

            // Toggle editor.formatOnSave directly through the rendered Arc Switch!
            var fmtSwitch = host.FindAll(e =>
                e.GetAttribute("data-slot") == "arc-switch" &&
                e.GetAttribute("data-setting-key") == "editor.formatOnSave").Single();
            Assert.Equal("false", fmtSwitch.GetAttribute("aria-checked"));
            host.Click(fmtSwitch);
            await ui.WaitUntilAsync(host, () => shell.GetConfigurationValue<bool>("editor.formatOnSave"));
            await ui.DrainUiAsync(host, shell);

            // 3. Modify editor.tabSize via rendered NumberField stepper & editor.wordWrap via rendered Select dropdown!
            shell.SetSettingsSearchQuery("editor.tabSize");
            await ui.DrainUiAsync(host, shell);
            host.AdvanceClock(300);
            var tabIncBtn = host.FindAllBySlot("arc-number-increment").Single();
            host.Click(tabIncBtn);
            await ui.WaitUntilAsync(host, () => shell.GetConfigurationValue<int>("editor.tabSize") == 5);
            await ui.DrainUiAsync(host, shell);

            // Also update editor.tabSize via API to 2 and editor.wordWrap via Select dropdown to "on".
            var tabWrite = await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("editor.tabSize", 2, SettingsScope.User));
            Assert.True(tabWrite.Succeeded, tabWrite.ErrorMessage);

            shell.SetSettingsSearchQuery("editor.wordWrap");
            await ui.DrainUiAsync(host, shell);
            var wrapTrigger = host.FindAll(e =>
                e.GetAttribute("data-slot") == "arc-select-trigger" &&
                e.GetAttribute("data-setting-key") == "editor.wordWrap").Single();
            host.Click(wrapTrigger);
            await ui.DrainUiAsync(host, shell);
            var selectOptions = host.FindAllBySlot("arc-select-item");
            Assert.True(selectOptions.Count >= 4);
            host.Click(selectOptions[1]); // "on"
            await ui.WaitUntilAsync(host, () => shell.GetConfigurationValue<string>("editor.wordWrap") == "on");
            await ui.DrainUiAsync(host, shell);

            // Clear search to view all settings again.
            shell.SetSettingsSearchQuery("");
            await ui.DrainUiAsync(host, shell);
            Assert.True(host.FindAllBySlot("settings-item").Count >= 12);

            // Verify hot reload applied directly to active editor & snapshot.
            Assert.Equal(2, shell.GetConfigurationValue<int>("editor.tabSize"));
            Assert.Equal("on", shell.GetConfigurationValue<string>("editor.wordWrap"));
            Assert.True(shell.GetConfigurationValue<bool>("editor.formatOnSave"));
            Assert.NotNull(shell.ActiveEditor);
            Assert.Equal(2, shell.ActiveEditor!.TabSize);
            Assert.True(shell.ActiveEditor.WordWrap);

            // Verify settings.json is UTF-8 without BOM, formatted indented, and preserves unknown keys intact!
            var rawBytes = await File.ReadAllBytesAsync(userSettingsPath);
            Assert.False(rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF);
            var jsonText = Utf8NoBom.GetString(rawBytes);
            Assert.Contains("\n", jsonText, StringComparison.Ordinal);

            using (var parsed = JsonDocument.Parse(jsonText))
            {
                var root = parsed.RootElement;
                Assert.Equal(2, root.GetProperty("editor.tabSize").GetInt32());
                Assert.Equal("on", root.GetProperty("editor.wordWrap").GetString());
                Assert.True(root.GetProperty("editor.formatOnSave").GetBoolean());
                Assert.Equal("preserve-me", root.GetProperty("other.unknownKey").GetString());
                Assert.True(root.GetProperty("custom.extension.keepMe").GetProperty("flag").GetBoolean());
                Assert.Equal(3, root.GetProperty("custom.extension.keepMe").GetProperty("nested").GetArrayLength());
            }

            // Filter to editor.tabSize so card is visible at top of viewport -> check modified marker & click Reset!
            shell.SetSettingsSearchQuery("editor.tabSize");
            await ui.DrainUiAsync(host, shell);
            var tabCard = host.FindAll(e =>
                e.GetAttribute("data-slot") == "settings-item" &&
                e.GetAttribute("data-setting-key") == "editor.tabSize").Single();
            Assert.Equal("true", tabCard.GetAttribute("data-modified"));

            var tabResetBtn = host.FindAll(e =>
                e.GetAttribute("data-slot") == "settings-item-reset" &&
                e.GetAttribute("data-setting-key") == "editor.tabSize").Single();
            host.Click(tabResetBtn);
            await ui.WaitUntilAsync(host, () => shell.GetConfigurationValue<int>("editor.tabSize") == 4);
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(4, shell.ActiveEditor.TabSize);
            Assert.Null(shell.InspectConfiguration("editor.tabSize").UserValue);
            using (var parsedAfterReset = JsonDocument.Parse(await File.ReadAllTextAsync(userSettingsPath)))
            {
                var root = parsedAfterReset.RootElement;
                Assert.False(root.TryGetProperty("editor.tabSize", out _));
                Assert.Equal("on", root.GetProperty("editor.wordWrap").GetString());
                Assert.Equal("preserve-me", root.GetProperty("other.unknownKey").GetString());
            }

            // 4. Filter to "信任" -> Workspace trust card is visible in viewport and explicit authorization toggle works!
            shell.SetSettingsSearchQuery("信任");
            await ui.DrainUiAsync(host, shell);
            var trustBtn = host.FindAllBySlot("settings-trust-toggle").Single();
            Assert.False(shell.IsWorkspaceTrusted);
            host.Click(trustBtn);
            await ui.WaitUntilAsync(host, () =>
                shell.IsWorkspaceTrusted &&
                host.FindAllBySlot("settings-trust-badge").Single().GetAttribute("data-trusted") == "true");
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("true", host.FindAllBySlot("settings-trust-badge").Single().GetAttribute("data-trusted"));
            shell.SetSettingsSearchQuery("");
            await ui.DrainUiAsync(host, shell);

            // 5. Workspace scope writes strictly to <workspace>/.vscode/settings.json without touching user settings.
            host.Click(host.FindAllBySlot("settings-scope-workspace").Single());
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(SettingsScope.Workspace, shell.ActiveSettingsScope);

            var wsTabWrite = await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("editor.tabSize", 6, SettingsScope.Workspace));
            Assert.True(wsTabWrite.Succeeded, wsTabWrite.ErrorMessage);
            await ui.DrainUiAsync(host, shell);

            var wsSettingsPath = Path.Combine(wsDir, ".vscode", "settings.json");
            Assert.True(File.Exists(wsSettingsPath));
            Assert.Equal(6, shell.GetConfigurationValue<int>("editor.tabSize"));
            Assert.Equal(6, shell.ActiveEditor.TabSize);

            // 6. No-workspace state disables Workspace scope and shows clear explanation.
            shell.ClearWorkspaceForEmptySettingsScopeTestOnUi();
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(SettingsScope.User, shell.ActiveSettingsScope);
            Assert.Equal("true", host.FindAllBySlot("settings-scope-workspace").Single().GetAttribute("data-disabled"));
            Assert.Single(host.FindAllBySlot("settings-workspace-disabled-reason"));

            var blockedWsWrite = await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("editor.tabSize", 8, SettingsScope.Workspace));
            Assert.False(blockedWsWrite.Succeeded);
            Assert.False(string.IsNullOrWhiteSpace(blockedWsWrite.ErrorMessage));

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task SettingsWrite_CorruptSettingsJson_RefusesOverwriteAndPreservesOriginalFile() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("settings-corrupt");
            var userSettingsPath = Path.Combine(profileDir, "settings.json");
            const string corruptJson = "{ \"editor.tabSize\": 2, \"broken\": [1, 2, ";
            File.WriteAllText(userSettingsPath, corruptJson, Utf8NoBom);

            using var host = new ArcTestHost(1280, 760);
            var shell = CreateWorkbench(profileDir, wsDir, isTrusted: true, initialSidebarView: "settings");
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            // Attempt to update a setting against corrupt settings.json -> MUST refuse and preserve bytes verbatim!
            var writeResult = await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("editor.wordWrap", "on", SettingsScope.User));
            await ui.DrainUiAsync(host, shell);

            Assert.False(writeResult.Succeeded);
            Assert.True(writeResult.FilePreserved);
            Assert.False(string.IsNullOrWhiteSpace(writeResult.ErrorMessage));
            Assert.Equal(corruptJson, await File.ReadAllTextAsync(userSettingsPath));

            // Feedback banner is displayed in Settings UI with explicit error status.
            Assert.True(shell.SettingsFeedbackIsError);
            var feedbackBanner = Assert.Single(host.FindAllBySlot("settings-feedback"));
            Assert.Equal("true", feedbackBanner.GetAttribute("data-error"));

            // Also refuse non-object root (e.g., JSON array in settings.json) without overwriting!
            const string arrayRootJson = "[\"not-an-object\"]\n";
            File.WriteAllText(userSettingsPath, arrayRootJson, Utf8NoBom);

            var arrayWriteResult = await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("editor.tabSize", 2, SettingsScope.User));
            Assert.False(arrayWriteResult.Succeeded);
            Assert.True(arrayWriteResult.FilePreserved);
            Assert.Equal(arrayRootJson, await File.ReadAllTextAsync(userSettingsPath));

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task OpenSettingsAndKeybindingsJsonInEditor_CreatesEmptyTemplatesWhenMissingAndOpensInEditor() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("settings-open-json");
            var userSettingsPath = Path.Combine(profileDir, "settings.json");
            var wsSettingsPath = Path.Combine(wsDir, ".vscode", "settings.json");
            var keybindingsPath = Path.Combine(profileDir, "keybindings.json");

            Assert.False(File.Exists(userSettingsPath));
            Assert.False(File.Exists(wsSettingsPath));
            Assert.False(File.Exists(keybindingsPath));

            using var host = new ArcTestHost(1280, 760);
            var shell = CreateWorkbench(profileDir, wsDir, isTrusted: true);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            // 1. Open user settings.json -> creates {} template and opens in editor.
            shell.OpenSettingsJsonInEditorOnUi(workspaceScope: false);
            await ui.WaitUntilAsync(host, () =>
                shell.ActiveDocument is not null &&
                Documents.PathComparer.Equals(Path.GetFullPath(shell.ActiveDocument.Path), Path.GetFullPath(userSettingsPath)));
            await ui.DrainUiAsync(host, shell);

            Assert.True(File.Exists(userSettingsPath));
            Assert.Equal("{}", (await File.ReadAllTextAsync(userSettingsPath)).Trim());

            // 2. Open workspace .vscode/settings.json -> creates .vscode dir + {} template and opens in editor.
            shell.OpenSettingsJsonInEditorOnUi(workspaceScope: true);
            await ui.WaitUntilAsync(host, () =>
                shell.ActiveDocument is not null &&
                Documents.PathComparer.Equals(Path.GetFullPath(shell.ActiveDocument.Path), Path.GetFullPath(wsSettingsPath)));
            await ui.DrainUiAsync(host, shell);

            Assert.True(File.Exists(wsSettingsPath));
            Assert.Equal("{}", (await File.ReadAllTextAsync(wsSettingsPath)).Trim());

            // 3. Open user keybindings.json -> creates [] template and opens in editor.
            shell.OpenKeybindingsJsonInEditorOnUi();
            await ui.WaitUntilAsync(host, () =>
                shell.ActiveDocument is not null &&
                Documents.PathComparer.Equals(Path.GetFullPath(shell.ActiveDocument.Path), Path.GetFullPath(keybindingsPath)));
            await ui.DrainUiAsync(host, shell);

            Assert.True(File.Exists(keybindingsPath));
            Assert.Equal("[]", (await File.ReadAllTextAsync(keybindingsPath)).Trim());

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task ExplorerFileOperations_CreateRenameDeleteAndStrictSecurityBoundaries() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("explorer-ops");
            var existingFile = WriteFile(wsDir, "existing.cs", "// existing\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, isTrusted: true, initialSidebarView: "files");
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            // 1. Create folder + create nested file (auto-creating missing parent directories and opening in editor).
            var folderRes = await ui.PumpWhileWaitingAsync(host, shell.CreateWorkspaceFolderAsync("src/domain"));
            Assert.True(folderRes.Succeeded, folderRes.ErrorMessage);
            Assert.True(folderRes.IsDirectory);
            Assert.True(Directory.Exists(Path.Combine(wsDir, "src", "domain")));

            var fileRes = await ui.PumpWhileWaitingAsync(host, shell.CreateWorkspaceFileAsync("src/domain/Model.cs", openAfterCreate: true));
            Assert.True(fileRes.Succeeded, fileRes.ErrorMessage);
            Assert.False(fileRes.IsDirectory);
            var modelPath = Path.Combine(wsDir, "src", "domain", "Model.cs");
            Assert.True(File.Exists(modelPath));
            Assert.NotNull(shell.ActiveDocument);
            Assert.Equal("Model.cs", shell.ActiveDocument!.Name);

            // Refuses to overwrite existing file!
            var dupRes = await ui.PumpWhileWaitingAsync(host, shell.CreateWorkspaceFileAsync("existing.cs", openAfterCreate: false));
            Assert.False(dupRes.Succeeded);
            Assert.Equal("already_exists", dupRes.ErrorCode);
            Assert.Equal("// existing\n", await File.ReadAllTextAsync(existingFile));

            // 2. Rename clean open file -> disk renamed AND open tab smoothly synced to new path!
            var renameCleanRes = await ui.PumpWhileWaitingAsync(host, shell.RenameWorkspaceEntryAsync("src/domain/Model.cs", "Entity.cs"));
            await ui.DrainUiAsync(host, shell);
            Assert.True(renameCleanRes.Succeeded, renameCleanRes.ErrorMessage);
            var entityPath = Path.Combine(wsDir, "src", "domain", "Entity.cs");
            Assert.False(File.Exists(modelPath));
            Assert.True(File.Exists(entityPath));
            Assert.NotNull(shell.ActiveDocument);
            Assert.Equal("Entity.cs", shell.ActiveDocument!.Name);
            Assert.Null(shell.FindOpenSessionByUriCore(CanonicalUri(modelPath)));
            Assert.NotNull(shell.FindOpenSessionByUriCore(CanonicalUri(entityPath)));

            // Rename colliding with existing target -> strictly rejected!
            var renameCollideRes = await ui.PumpWhileWaitingAsync(host, shell.RenameWorkspaceEntryAsync("src/domain/Entity.cs", existingFile));
            Assert.False(renameCollideRes.Succeeded);
            Assert.Equal("already_exists", renameCollideRes.ErrorCode);
            Assert.True(File.Exists(entityPath));

            // 3. Make open Entity.cs DIRTY -> BOTH rename and delete MUST be strictly refused without data loss!
            var entitySession = shell.FindOpenSessionByUriCore(CanonicalUri(entityPath))!;
            var dirtyEdit = entitySession.Buffer.ApplyEdits(new EditorDocumentEditBatch(
                entitySession.Buffer.Version,
                [new EditorDocumentEdit(1, 1, 1, 1, "public sealed class Entity {}\n")]));
            Assert.True(dirtyEdit.Applied);
            Assert.True(entitySession.Document.Dirty);

            var renameDirtyRes = await ui.PumpWhileWaitingAsync(host, shell.RenameWorkspaceEntryAsync("src/domain/Entity.cs", "Entity2.cs"));
            Assert.False(renameDirtyRes.Succeeded);
            Assert.Equal("dirty_document", renameDirtyRes.ErrorCode);
            Assert.True(File.Exists(entityPath));
            Assert.Contains("public sealed class Entity", entitySession.Buffer.GetText(), StringComparison.Ordinal);

            var deleteDirtyRes = await ui.PumpWhileWaitingAsync(host, shell.DeleteWorkspaceEntryAsync("src/domain/Entity.cs"));
            Assert.False(deleteDirtyRes.Succeeded);
            Assert.Equal("dirty_document", deleteDirtyRes.ErrorCode);
            Assert.True(File.Exists(entityPath));

            // Deleting parent folder recursively while it contains a dirty open file MUST also be refused!
            var deleteDirtyFolderRes = await ui.PumpWhileWaitingAsync(host, shell.DeleteWorkspaceEntryAsync("src", recursive: true));
            Assert.False(deleteDirtyFolderRes.Succeeded);
            Assert.Equal("dirty_document", deleteDirtyFolderRes.ErrorCode);
            Assert.True(File.Exists(entityPath));

            // Save dirty file so it becomes clean, then delete file and delete folder cleanly.
            await entitySession.Document.SaveAsync();
            Assert.False(entitySession.Document.Dirty);

            var deleteCleanFileRes = await ui.PumpWhileWaitingAsync(host, shell.DeleteWorkspaceEntryAsync("src/domain/Entity.cs"));
            await ui.DrainUiAsync(host, shell);
            Assert.True(deleteCleanFileRes.Succeeded, deleteCleanFileRes.ErrorMessage);
            Assert.False(File.Exists(entityPath));
            Assert.Null(shell.FindOpenSessionByUriCore(CanonicalUri(entityPath)));

            // Non-empty folder without recursive=true is refused, then recursive=true succeeds!
            var deleteNonEmptyNoRecurse = await ui.PumpWhileWaitingAsync(host, shell.DeleteWorkspaceEntryAsync("src", recursive: false));
            Assert.False(deleteNonEmptyNoRecurse.Succeeded);
            Assert.Equal("directory_not_empty", deleteNonEmptyNoRecurse.ErrorCode);

            var deleteRecursiveRes = await ui.PumpWhileWaitingAsync(host, shell.DeleteWorkspaceEntryAsync("src", recursive: true));
            Assert.True(deleteRecursiveRes.Succeeded, deleteRecursiveRes.ErrorMessage);
            Assert.False(Directory.Exists(Path.Combine(wsDir, "src")));

            // 4. Strict security boundary checks: path traversal (../escape.txt) and deleting workspace root MUST reject!
            var escapedOutsidePath = Path.GetFullPath(Path.Combine(wsDir, "..", "escape.txt"));
            var createEscape = await ui.PumpWhileWaitingAsync(host, shell.CreateWorkspaceFileAsync("../escape.txt", openAfterCreate: false));
            Assert.False(createEscape.Succeeded);
            Assert.Equal("outside_workspace", createEscape.ErrorCode);
            Assert.False(File.Exists(escapedOutsidePath));

            var folderEscape = await ui.PumpWhileWaitingAsync(host, shell.CreateWorkspaceFolderAsync("../escape-dir"));
            Assert.False(folderEscape.Succeeded);
            Assert.Equal("outside_workspace", folderEscape.ErrorCode);

            var renameEscape = await ui.PumpWhileWaitingAsync(host, shell.RenameWorkspaceEntryAsync("existing.cs", "../escape.txt"));
            Assert.False(renameEscape.Succeeded);
            Assert.Equal("outside_workspace", renameEscape.ErrorCode);
            Assert.True(File.Exists(existingFile));
            Assert.False(File.Exists(escapedOutsidePath));

            var deleteRootByAbs = await ui.PumpWhileWaitingAsync(host, shell.DeleteWorkspaceEntryAsync(wsDir, recursive: true));
            Assert.False(deleteRootByAbs.Succeeded);
            Assert.Equal("workspace_root_protected", deleteRootByAbs.ErrorCode);
            Assert.True(Directory.Exists(wsDir));

            var deleteRootByDot = await ui.PumpWhileWaitingAsync(host, shell.DeleteWorkspaceEntryAsync(".", recursive: true));
            Assert.False(deleteRootByDot.Succeeded);
            Assert.Equal("workspace_root_protected", deleteRootByDot.ErrorCode);
            Assert.True(Directory.Exists(wsDir));

            var outsideFile = Path.Combine(tempRoot.FullName, "outside-precious.txt");
            File.WriteAllText(outsideFile, "do-not-delete", Utf8NoBom);
            var deleteOutside = await ui.PumpWhileWaitingAsync(host, shell.DeleteWorkspaceEntryAsync("../outside-precious.txt"));
            Assert.False(deleteOutside.Succeeded);
            Assert.Equal("outside_workspace", deleteOutside.ErrorCode);
            Assert.True(File.Exists(outsideFile));

            // 5. Inline Explorer Creation UI: click tool -> Esc cancels -> click tool -> invalid traversal shows error -> valid path creates & opens!
            var newFileBtn = host.FindAllBySlot("explorer-new-file").Single();
            host.Click(newFileBtn);
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.IsInlineExplorerCreateOpen);
            Assert.Single(host.FindAllBySlot("explorer-inline-create-bar"));

            var inlineInput = host.FindAllBySlot("explorer-inline-create-input").Single();
            host.KeyDown(inlineInput, PhysicalKey.Escape);
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.IsInlineExplorerCreateOpen);
            Assert.Empty(host.FindAllBySlot("explorer-inline-create-bar"));

            // Re-open inline create, submit traversal -> inline error displayed and bar stays open.
            host.Click(host.FindAllBySlot("explorer-new-file").Single());
            await ui.DrainUiAsync(host, shell);
            shell.SetInlineExplorerCreateText("../nope.txt");
            await ui.DrainUiAsync(host, shell);
            host.KeyDown(host.FindAllBySlot("explorer-inline-create-input").Single(), PhysicalKey.Enter);
            await ui.WaitUntilAsync(host, () => !string.IsNullOrWhiteSpace(shell.InlineExplorerCreateError));
            await ui.DrainUiAsync(host, shell);
            Assert.Single(host.FindAllBySlot("explorer-inline-create-error"));
            Assert.True(shell.IsInlineExplorerCreateOpen);

            // Enter valid relative path -> creates file, closes bar, and opens file in editor!
            shell.SetInlineExplorerCreateText("notes/inline.md");
            await ui.DrainUiAsync(host, shell);
            host.KeyDown(host.FindAllBySlot("explorer-inline-create-input").Single(), PhysicalKey.Enter);
            await ui.WaitUntilAsync(host, () => !shell.IsInlineExplorerCreateOpen && shell.ActiveDocument?.Name == "inline.md");
            await ui.DrainUiAsync(host, shell);
            Assert.True(File.Exists(Path.Combine(wsDir, "notes", "inline.md")));

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task ExplorerAccordionViews_DragHeadersToReorder_AndClickStillTogglesSection() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("explorer-view-drag");
            WriteFile(wsDir, "Program.cs", "class Program {}\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, isTrusted: true, initialSidebarView: "files");
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var outlineSection = Assert.Single(host.FindAllBySlot("outline-section"));
            var timelineSection = Assert.Single(host.FindAllBySlot("timeline-section"));
            Assert.True(outlineSection.GetBoundingClientRect().Y < timelineSection.GetBoundingClientRect().Y);
            bool outlineExpandedBeforeDrag = shell.IsOutlineSectionExpanded;
            bool timelineExpandedBeforeDrag = shell.IsTimelineSectionExpanded;

            var outlineHeader = Assert.Single(host.FindAllBySlot("outline-header"));
            var timelineRect = timelineSection.GetBoundingClientRect();
            var dropPoint = new Point(timelineRect.Center.X, timelineRect.Y + timelineRect.Height * 0.75f);

            host.PointerDown(outlineHeader.GetBoundingClientRect().Center);
            host.PointerMove(dropPoint);
            await ui.DrainUiAsync(host, shell);
            Assert.Contains(
                "wb-explorer-view-drop-after",
                Assert.Single(host.FindAllBySlot("timeline-section")).Classes);
            Assert.Contains(
                "wb-explorer-view-drop-overlay-after",
                Assert.Single(host.FindAll(e => e.Classes.Contains("wb-explorer-view-drop-overlay"))).Classes);
            host.PointerUp(dropPoint);
            await ui.DrainUiAsync(host, shell);

            var reorderedSections = host.FindAll(e =>
                e.GetAttribute("data-slot") is "outline-section" or "timeline-section");
            Assert.Equal(2, reorderedSections.Count);
            Assert.Equal("timeline-section", reorderedSections[0].GetAttribute("data-slot"));
            Assert.Equal("outline-section", reorderedSections[1].GetAttribute("data-slot"));
            Assert.Equal(outlineExpandedBeforeDrag, shell.IsOutlineSectionExpanded);
            Assert.Equal(timelineExpandedBeforeDrag, shell.IsTimelineSectionExpanded);

            // Moving back above Timeline must use the upper-half insertion target.
            var movedOutlineHeader = Assert.Single(host.FindAllBySlot("outline-header"));
            var movedTimelineRect = Assert.Single(host.FindAllBySlot("timeline-section")).GetBoundingClientRect();
            var beforePoint = new Point(
                movedTimelineRect.Center.X,
                movedTimelineRect.Y + movedTimelineRect.Height * 0.25f);
            host.PointerDown(movedOutlineHeader.GetBoundingClientRect().Center);
            host.PointerMove(beforePoint);
            await ui.DrainUiAsync(host, shell);
            Assert.Contains(
                "wb-explorer-view-drop-before",
                Assert.Single(host.FindAllBySlot("timeline-section")).Classes);
            Assert.Contains(
                "wb-explorer-view-drop-overlay-before",
                Assert.Single(host.FindAll(e => e.Classes.Contains("wb-explorer-view-drop-overlay"))).Classes);
            host.PointerUp(beforePoint);
            await ui.DrainUiAsync(host, shell);

            var restoredSections = host.FindAll(e =>
                e.GetAttribute("data-slot") is "outline-section" or "timeline-section");
            Assert.Equal("outline-section", restoredSections[0].GetAttribute("data-slot"));
            Assert.Equal("timeline-section", restoredSections[1].GetAttribute("data-slot"));
            Assert.Equal(outlineExpandedBeforeDrag, shell.IsOutlineSectionExpanded);
            Assert.Equal(timelineExpandedBeforeDrag, shell.IsTimelineSectionExpanded);

            // Dropping outside the Explorer view stack cancels the move and must not toggle the source section.
            var cancelHeader = Assert.Single(host.FindAllBySlot("outline-header"));
            var outsidePoint = new Point(700, 300);
            host.PointerDown(cancelHeader.GetBoundingClientRect().Center);
            host.PointerMove(outsidePoint);
            host.PointerUp(outsidePoint);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(outlineExpandedBeforeDrag, shell.IsOutlineSectionExpanded);
            var afterCancelSections = host.FindAll(e =>
                e.GetAttribute("data-slot") is "outline-section" or "timeline-section");
            Assert.Equal("outline-section", afterCancelSections[0].GetAttribute("data-slot"));
            Assert.Equal("timeline-section", afterCancelSections[1].GetAttribute("data-slot"));

            host.Click(Assert.Single(host.FindAllBySlot("outline-header")));
            await ui.DrainUiAsync(host, shell);
            Assert.NotEqual(outlineExpandedBeforeDrag, shell.IsOutlineSectionExpanded);
            Assert.Empty(host.Diagnostics);

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task FormatTabBeforeSaveIfEnabledAsync_HonorsConfig_AppliesLspFormatting_AndNeverBlocksOnNoServerOrTimeout() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("format-on-save");
            var tsFile = WriteFile(wsDir, "app.ts", "const   x=1;\n");
            var txtFile = WriteFile(wsDir, "plain.txt", "hello   world\n");

            var fakeBinDir = Path.Combine(tempRoot.FullName, "fake-bins");
            Directory.CreateDirectory(fakeBinDir);
            var fakeBin = Path.Combine(fakeBinDir, "ts-fmt-test-bin");
            File.WriteAllText(fakeBin, "mock-bin", Utf8NoBom);

            var userSettingsPath = Path.Combine(profileDir, "settings.json");
            File.WriteAllText(
                userSettingsPath,
                $$"""
                {
                  "awacode.languageServers": [
                    {
                      "id": "ts-fmt-test",
                      "languages": ["typescript"],
                      "command": {{JsonSerializer.Serialize(fakeBin)}},
                      "args": ["--stdio"],
                      "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}]
                    }
                  ]
                }
                """,
                Utf8NoBom);

            var wsSettingsPath = Path.Combine(wsDir, ".vscode", "settings.json");
            Directory.CreateDirectory(Path.GetDirectoryName(wsSettingsPath)!);
            File.WriteAllText(
                wsSettingsPath,
                """
                {
                  "editor.formatOnSave": false
                }
                """,
                Utf8NoBom);

            var delayFormattingMs = 0;
            var transport = new FormattingLspTestTransport
            {
                ConfigureServer = server =>
                {
                    server.OnFormattingAsync = async ct =>
                    {
                        if (delayFormattingMs > 0)
                            await Task.Delay(delayFormattingMs, ct).ConfigureAwait(false);

                        return new JsonArray
                        {
                            new JsonObject
                            {
                                ["range"] = new JsonObject
                                {
                                    ["start"] = new JsonObject { ["line"] = 0, ["character"] = 0 },
                                    ["end"] = new JsonObject { ["line"] = 0, ["character"] = 12 },
                                },
                                ["newText"] = "const x = 1;",
                            },
                        };
                    };
                },
            };

            using var host = new ArcTestHost(1280, 760);
            var shell = CreateWorkbench(profileDir, wsDir, isTrusted: true, transport: transport);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);
            await shell.ReloadConfigurationAsync();
            await ui.DrainUiAsync(host, shell);

            var tsUri = CanonicalUri(tsFile);
            var tsSession = await ui.PumpWhileWaitingAsync(host, shell.OpenDocumentLeaseCoreAsync(tsUri, CancellationToken.None));
            var tsTab = shell.ShowSessionInGroupCore(tsSession, shell.GetPrimaryEditorGroupForLspTest());
            await ui.DrainUiAsync(host, shell);
            await ui.WaitUntilAsync(host, () => shell.GetLanguageServerDocumentCounters(tsUri) is { DidOpenCount: 1, IsCurrentlyOpen: true });

            // 1. editor.formatOnSave = false -> skips formatting completely.
            var skipped = await ui.PumpWhileWaitingAsync(host, shell.FormatTabBeforeSaveIfEnabledAsync(tsTab));
            Assert.False(skipped);
            Assert.Equal("const   x=1;\n", tsSession.Buffer.GetText());
            Assert.Equal(0, transport.LatestServer!.FormattingRequestCount);

            // 2. Enable editor.formatOnSave = true -> formats document cleanly before save!
            var enableRes = await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("editor.formatOnSave", true, SettingsScope.Workspace));
            Assert.True(enableRes.Succeeded, enableRes.ErrorMessage);
            await ui.DrainUiAsync(host, shell);

            var formatted = await ui.PumpWhileWaitingAsync(host, shell.FormatTabBeforeSaveIfEnabledAsync(tsTab));
            Assert.True(formatted);
            Assert.Equal("const x = 1;\n", tsSession.Buffer.GetText());
            Assert.Equal(1, transport.LatestServer!.FormattingRequestCount);

            // 3. No LSP server for plain.txt -> safely returns false silently without throwing.
            var txtUri = CanonicalUri(txtFile);
            var txtSession = await ui.PumpWhileWaitingAsync(host, shell.OpenDocumentLeaseCoreAsync(txtUri, CancellationToken.None));
            var txtTab = shell.ShowSessionInGroupCore(txtSession, shell.GetPrimaryEditorGroupForLspTest());
            await ui.DrainUiAsync(host, shell);

            var noServerResult = await ui.PumpWhileWaitingAsync(host, shell.FormatTabBeforeSaveIfEnabledAsync(txtTab));
            Assert.False(noServerResult);
            Assert.Equal("hello   world\n", txtSession.Buffer.GetText());

            // 4. Slow / hung LSP formatting server -> bounded timeout cancels safely without throwing or blocking!
            delayFormattingMs = 2000;
            shell.FormatOnSaveTimeout = TimeSpan.FromMilliseconds(120);
            var timedOutResult = await ui.PumpWhileWaitingAsync(host, shell.FormatTabBeforeSaveIfEnabledAsync(tsTab), TimeSpan.FromSeconds(5));
            Assert.False(timedOutResult);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task SettingsModal_OpenMaximizePopOutToEditorTabAndClose_RendersOfficialLayoutWithZeroDiagnostics() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("p10-modal-lifecycle");
            WriteFile(wsDir, "App.cs", "class App {}\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, isTrusted: true);
            host.Mount(new SettingsModalAndTabTestHarness(shell));
            await ui.DrainUiAsync(host, shell);

            // Initially closed.
            Assert.False(shell.SettingsModalOpenState.Peek());
            Assert.False(shell.SettingsEditorTabOpenState.Peek());
            Assert.Empty(host.FindAllBySlot("settings-modal"));

            // 1. Open floating Settings modal -> renders centered modal card, 4 titlebar buttons, TOC, and #图2 top editor settings.
            shell.OpenSettingsModalOnUi();
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.SettingsModalOpenState.Peek());
            var modal = Assert.Single(host.FindAllBySlot("settings-modal"));
            Assert.Equal("false", modal.GetAttribute("data-maximized"));
            Assert.Single(host.FindAllBySlot("settings-modal-open-json"));
            Assert.Single(host.FindAllBySlot("settings-modal-popout"));
            Assert.Single(host.FindAllBySlot("settings-modal-maximize"));
            Assert.Single(host.FindAllBySlot("settings-modal-close"));
            Assert.Single(host.FindAllBySlot("settings-backup-btn"));
            Assert.Single(host.FindAllBySlot("settings-toc"));

            // Default active category is "editor" (expanded), with #图2 Accessibility & Variable Font settings first!
            Assert.Equal("editor", shell.SettingsActiveCategoryState.Peek());
            var visibleKeys = host.FindAllBySlot("settings-item")
                .Select(static e => e.GetAttribute("data-setting-key"))
                .ToArray();
            Assert.True(visibleKeys.Length >= 5);
            Assert.Equal("editor.accessibilityPageSize", visibleKeys[0]);
            Assert.Equal("editor.accessibilitySupport", visibleKeys[1]);
            Assert.Equal("editor.allowVariableFonts", visibleKeys[2]);
            Assert.Equal("editor.allowVariableFontsInAccessibilityMode", visibleKeys[3]);
            Assert.Equal("editor.allowVariableLineHeights", visibleKeys[4]);

            // Toggle inline boolean Checkbox for editor.allowVariableFontsInAccessibilityMode directly inside modal!
            var varFontCheckbox = host.FindAll(e =>
                e.GetAttribute("data-slot") == "arc-checkbox" &&
                e.GetAttribute("data-setting-key") == "editor.allowVariableFontsInAccessibilityMode").Single();
            Assert.Equal("false", varFontCheckbox.GetAttribute("aria-checked"));
            host.Click(varFontCheckbox);
            await ui.WaitUntilAsync(host, () => shell.GetConfigurationValue<bool>("editor.allowVariableFontsInAccessibilityMode"));
            await ui.DrainUiAsync(host, shell);

            // 2. Maximize and restore modal via titlebar maximize button.
            host.Click(host.FindAllBySlot("settings-modal-maximize").Single());
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.SettingsModalMaximizedState.Peek());
            Assert.Equal("true", Assert.Single(host.FindAllBySlot("settings-modal")).GetAttribute("data-maximized"));

            host.Click(host.FindAllBySlot("settings-modal-maximize").Single());
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.SettingsModalMaximizedState.Peek());
            Assert.Equal("false", Assert.Single(host.FindAllBySlot("settings-modal")).GetAttribute("data-maximized"));

            // 3. Pop out modal to full-pane Editor Tab -> closes modal, mounts RenderSettingsEditorPageOnUi().
            host.Click(host.FindAllBySlot("settings-modal-popout").Single());
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.SettingsModalOpenState.Peek());
            Assert.True(shell.SettingsEditorTabOpenState.Peek());
            Assert.Empty(host.FindAllBySlot("settings-modal"));
            Assert.Single(host.FindAllBySlot("settings-editor-page"));

            // Close Editor Tab cleanly.
            host.Click(host.FindAllBySlot("settings-tab-close").Single());
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.SettingsEditorTabOpenState.Peek());
            Assert.Empty(host.FindAllBySlot("settings-editor-page"));

            // 4. Re-open modal and close via Escape key, then re-open and close via close button.
            shell.OpenSettingsModalOnUi(initialCategory: "workbench.appearance");
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.SettingsModalOpenState.Peek());
            Assert.Equal("workbench.appearance", shell.SettingsActiveCategoryState.Peek());

            var searchInput = host.FindAllBySlot("settings-search-input").Single();
            host.KeyDown(searchInput, PhysicalKey.Escape);
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.SettingsModalOpenState.Peek());
            Assert.Empty(host.FindAllBySlot("settings-modal"));

            shell.OpenSettingsModalOnUi();
            await ui.DrainUiAsync(host, shell);
            host.Click(host.FindAllBySlot("settings-modal-close").Single());
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.SettingsModalOpenState.Peek());

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task SettingsTocNavigationAndAdvancedFilters_SelectCategoriesAndEvaluateFilterTokensAccurately() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("p10-toc-filters");
            WriteFile(wsDir, "Main.cs", "class Main {}\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, isTrusted: true);
            host.Mount(new SettingsModalAndTabTestHarness(shell));
            await ui.DrainUiAsync(host, shell);

            shell.OpenSettingsModalOnUi();
            await ui.DrainUiAsync(host, shell);

            // 1. Click "editor.minimap" child node in TOC -> right pane shows strictly minimap settings!
            var minimapToc = host.FindAll(e =>
                e.GetAttribute("data-slot") == "settings-toc-item" &&
                e.GetAttribute("data-category-id") == "editor.minimap").Single();
            host.Click(minimapToc);
            await ui.DrainUiAsync(host, shell);

            Assert.Equal("editor.minimap", shell.SettingsActiveCategoryState.Peek());
            var minimapKeys = host.FindAllBySlot("settings-item")
                .Select(static e => e.GetAttribute("data-setting-key"))
                .ToArray();
            Assert.Contains("editor.minimap.enabled", minimapKeys);
            Assert.Contains("editor.minimap.scale", minimapKeys);
            Assert.Contains("editor.minimap.showSlider", minimapKeys);
            Assert.Contains("editor.minimap.maxColumn", minimapKeys);
            Assert.Contains("editor.minimap.renderCharacters", minimapKeys);
            Assert.DoesNotContain("workbench.colorTheme", minimapKeys);

            // 2. Expand "workbench" in TOC and select "workbench.appearance".
            var workbenchToggle = host.FindAll(e =>
                e.GetAttribute("data-slot") == "settings-toc-toggle" &&
                e.GetAttribute("data-category-id") == "workbench").Single();
            host.Click(workbenchToggle);
            await ui.DrainUiAsync(host, shell);

            var appearanceToc = host.FindAll(e =>
                e.GetAttribute("data-slot") == "settings-toc-item" &&
                e.GetAttribute("data-category-id") == "workbench.appearance").Single();
            host.Click(appearanceToc);
            await ui.DrainUiAsync(host, shell);

            var appearanceKeys = host.FindAllBySlot("settings-item")
                .Select(static e => e.GetAttribute("data-setting-key"))
                .ToArray();
            Assert.Contains("workbench.colorTheme", appearanceKeys);
            Assert.Contains("workbench.layoutDensity", appearanceKeys);
            Assert.Contains("workbench.statusBar.visible", appearanceKeys);

            // 3. Select "security" in TOC -> shows security settings + Workspace Trust card!
            shell.SelectSettingsCategoryOnUi("security");
            await ui.DrainUiAsync(host, shell);
            Assert.Single(host.FindAllBySlot("settings-workspace-trust"));
            var secKeys = host.FindAllBySlot("settings-item")
                .Select(static e => e.GetAttribute("data-setting-key"))
                .ToArray();
            Assert.Contains("security.workspace.trust.enabled", secKeys);
            Assert.Contains("security.workspace.trust.startupPrompt", secKeys);

            // 4. Filter menu button opens preset menu, and @modified / @id: / @feature: tokens work accurately.
            host.Click(host.FindAllBySlot("settings-filter-menu-btn").Single());
            await ui.DrainUiAsync(host, shell);
            Assert.Single(host.FindAllBySlot("settings-filter-menu"));

            // Modify editor.minimap.scale -> @modified filter isolates strictly modified keys!
            var scaleWrite = await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("editor.minimap.scale", 2, SettingsScope.User));
            Assert.True(scaleWrite.Succeeded, scaleWrite.ErrorMessage);
            await ui.DrainUiAsync(host, shell);

            shell.SetSettingsSearchQuery("@modified");
            await ui.DrainUiAsync(host, shell);
            var modifiedKeys = host.FindAllBySlot("settings-item")
                .Select(static e => e.GetAttribute("data-setting-key"))
                .ToArray();
            var singleMod = Assert.Single(modifiedKeys);
            Assert.Equal("editor.minimap.scale", singleMod);

            // @id: exact filter
            shell.SetSettingsSearchQuery("@id:editor.accessibilityPageSize");
            await ui.DrainUiAsync(host, shell);
            var idOnly = Assert.Single(host.FindAllBySlot("settings-item"));
            Assert.Equal("editor.accessibilityPageSize", idOnly.GetAttribute("data-setting-key"));

            // @feature:terminal & @feature:debug filters
            shell.SetSettingsSearchQuery("@feature:terminal");
            await ui.DrainUiAsync(host, shell);
            var termKeys = host.FindAllBySlot("settings-item")
                .Select(static e => e.GetAttribute("data-setting-key"))
                .ToArray();
            Assert.Contains("terminal.integrated.fontSize", termKeys);
            Assert.Contains("terminal.integrated.cursorStyle", termKeys);
            Assert.Contains("terminal.integrated.scrollback", termKeys);
            Assert.DoesNotContain("debug.saveBeforeStart", termKeys);

            shell.SetSettingsSearchQuery("@feature:debug");
            await ui.DrainUiAsync(host, shell);
            var debugKeys = host.FindAllBySlot("settings-item")
                .Select(static e => e.GetAttribute("data-setting-key"))
                .ToArray();
            Assert.Contains("debug.saveBeforeStart", debugKeys);
            Assert.Contains("debug.inlineValues", debugKeys);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task DynamicExtensionSettings_ProjectUnderExtensionsToc_FilterByExtTokenAndPersistSafely() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("p10-ext-settings");
            WriteFile(wsDir, "Index.ts", "export const ok = true;\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, isTrusted: true);
            host.Mount(new SettingsModalAndTabTestHarness(shell));
            await ui.DrainUiAsync(host, shell);

            using var extSchemaReg = shell.Configuration.RegisterDefinitions(
                "acme.linter",
                ownerGeneration: 1,
                [
                    new SettingDefinition(
                        Key: "acmeLinter.enable",
                        ValueType: ConfigurationValueType.Boolean,
                        DefaultValue: JsonSerializer.SerializeToElement(true),
                        Scope: ConfigurationScopeKind.Resource,
                        Description: "启用 Acme Linter 实时检查。"),
                    new SettingDefinition(
                        Key: "acmeLinter.severity",
                        ValueType: ConfigurationValueType.String,
                        DefaultValue: JsonSerializer.SerializeToElement("warning"),
                        Scope: ConfigurationScopeKind.Resource,
                        EnumValues: [JsonSerializer.SerializeToElement("error"), JsonSerializer.SerializeToElement("warning"), JsonSerializer.SerializeToElement("info")],
                        Description: "控制 Acme Linter 诊断严重级别。"),
                    new SettingDefinition(
                        Key: "acmeLinter.maxIssues",
                        ValueType: ConfigurationValueType.Integer,
                        DefaultValue: JsonSerializer.SerializeToElement(100),
                        Scope: ConfigurationScopeKind.Resource,
                        Minimum: 1,
                        Maximum: 500,
                        Description: "单文件最多报告的诊断数量。"),
                    new SettingDefinition(
                        Key: "acmeLinter.rules",
                        ValueType: ConfigurationValueType.Object,
                        DefaultValue: JsonDocument.Parse("{}").RootElement.Clone(),
                        Scope: ConfigurationScopeKind.Resource,
                        Description: "自定义规则映射表。"),
                ]);

            shell.OpenSettingsModalOnUi();
            await ui.DrainUiAsync(host, shell);

            // 1. TOC dynamically contains "extensions.acme.linter" under "extensions".
            var toc = shell.BuildSettingsTocTree();
            var extNode = Assert.Single(toc, static n => n.Id == "extensions");
            Assert.Contains(extNode.Children, static c => c.Id == "extensions.acme.linter" && c.IsExtensionNode);

            // 2. Selecting "extensions.acme.linter" renders all 4 extension settings (including JSON fallback control!).
            shell.SelectSettingsCategoryOnUi("extensions.acme.linter");
            await ui.DrainUiAsync(host, shell);

            var extItemKeys = host.FindAllBySlot("settings-item")
                .Select(static e => e.GetAttribute("data-setting-key"))
                .ToArray();
            Assert.Contains("acmeLinter.enable", extItemKeys);
            Assert.Contains("acmeLinter.severity", extItemKeys);
            Assert.Contains("acmeLinter.maxIssues", extItemKeys);
            Assert.Contains("acmeLinter.rules", extItemKeys);
            Assert.Single(host.FindAll(e =>
                e.GetAttribute("data-slot") == "settings-item-json-btn" &&
                e.GetAttribute("data-setting-key") == "acmeLinter.rules"));

            // 3. @ext:acme.linter filters strictly to this extension's contributed settings.
            shell.SetSettingsSearchQuery("@ext:acme.linter");
            await ui.DrainUiAsync(host, shell);
            var extFilteredKeys = host.FindAllBySlot("settings-item")
                .Select(static e => e.GetAttribute("data-setting-key"))
                .ToArray();
            Assert.Equal(4, extFilteredKeys.Length);

            // 4. Persisting valid value succeeds & hot-reloads; invalid value fails schema validation safely!
            var validWrite = await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("acmeLinter.severity", "error", SettingsScope.User));
            Assert.True(validWrite.Succeeded, validWrite.ErrorMessage);
            Assert.Equal("error", shell.GetConfigurationValue<string>("acmeLinter.severity"));

            var invalidWrite = await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("acmeLinter.maxIssues", 9999, SettingsScope.User));
            Assert.False(invalidWrite.Succeeded);
            Assert.Equal(100, shell.GetConfigurationValue<int>("acmeLinter.maxIssues"));

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task OfficialVsCodeBuiltInSchemas_ValidateBoundsScopesAndLiveTypedAccessors() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("p10-builtin-schemas");
            WriteFile(wsDir, "Demo.cs", "class Demo {}\n");

            using var host = new ArcTestHost(1280, 760);
            var shell = CreateWorkbench(profileDir, wsDir, isTrusted: true);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            // Defaults via Wave 10.2 typed accessors.
            Assert.Equal("Default Dark Modern", shell.CurrentColorThemeId);
            Assert.Equal("compact", shell.CurrentLayoutDensity);
            Assert.True(shell.CurrentBreadcrumbsEnabled);
            Assert.True(shell.CurrentStatusBarVisible);
            Assert.Equal("full", shell.CurrentMotionLevel);
            Assert.Equal("modal", shell.CurrentSettingsOpenMode);
            Assert.Equal(500, shell.GetConfigurationValue<int>("editor.accessibilityPageSize"));

            // Valid writes across new official built-in schemas.
            Assert.True((await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("workbench.colorTheme", "Default Light Modern", SettingsScope.User))).Succeeded);
            Assert.True((await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("workbench.layoutDensity", "comfortable", SettingsScope.User))).Succeeded);
            Assert.True((await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("editor.minimap.scale", 3, SettingsScope.User))).Succeeded);
            Assert.True((await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("editor.codeLens", false, SettingsScope.User))).Succeeded);
            Assert.True((await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("editor.accessibilityPageSize", 1000, SettingsScope.User))).Succeeded);
            Assert.True((await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("breadcrumbs.enabled", false, SettingsScope.User))).Succeeded);
            Assert.True((await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("workbench.statusBar.visible", false, SettingsScope.User))).Succeeded);
            Assert.True((await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("awacode.motion.level", "reduced", SettingsScope.User))).Succeeded);
            Assert.True((await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("workbench.settings.openMode", "tab", SettingsScope.User))).Succeeded);
            await ui.DrainUiAsync(host, shell);

            Assert.Equal("Default Light Modern", shell.CurrentColorThemeId);
            Assert.Equal("comfortable", shell.CurrentLayoutDensity);
            Assert.Equal(3, shell.GetConfigurationValue<int>("editor.minimap.scale"));
            Assert.False(shell.GetConfigurationValue<bool>("editor.codeLens"));
            Assert.Equal(1000, shell.GetConfigurationValue<int>("editor.accessibilityPageSize"));
            Assert.False(shell.CurrentBreadcrumbsEnabled);
            Assert.False(shell.CurrentStatusBarVisible);
            Assert.Equal("reduced", shell.CurrentMotionLevel);
            Assert.Equal("tab", shell.CurrentSettingsOpenMode);

            // Validation rejects invalid enum values and out-of-range numbers!
            Assert.False((await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("workbench.colorTheme", "Invalid Theme", SettingsScope.User))).Succeeded);
            Assert.False((await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("editor.minimap.scale", 5, SettingsScope.User))).Succeeded);
            Assert.False((await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("editor.accessibilityPageSize", 0, SettingsScope.User))).Succeeded);
            Assert.False((await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("awacode.motion.level", "turbo", SettingsScope.User))).Succeeded);

            // Application-scoped settings MUST be rejected when writing to Workspace scope!
            var wsLayoutAttempt = await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("workbench.layoutDensity", "default", SettingsScope.Workspace));
            Assert.False(wsLayoutAttempt.Succeeded);
            var wsMotionAttempt = await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("awacode.motion.level", "off", SettingsScope.Workspace));
            Assert.False(wsMotionAttempt.Succeeded);
            var wsOpenVsxAttempt = await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("awacode.extensions.openVsxUrl", "https://evil.example", SettingsScope.Workspace));
            Assert.False(wsOpenVsxAttempt.Succeeded);
            Assert.False(File.Exists(Path.Combine(wsDir, ".vscode", "settings.json")));

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task ExportSettingsBackupAsync_WritesValidBackupJsonInsideProfileBackupsWithoutTouchingOriginals() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("p10-backup");
            var userSettingsPath = Path.Combine(profileDir, "settings.json");
            var userKeybindingsPath = Path.Combine(profileDir, "keybindings.json");

            const string originalSettingsJsonc = """
                {
                  // Keep user settings untouched
                  "editor.tabSize": 2,
                  "workbench.colorTheme": "Default Dark+"
                }
                """;
            const string originalKeybindingsJsonc = """
                [
                  { "key": "ctrl+k ctrl+s", "command": "workbench.action.openGlobalKeybindings" }
                ]
                """;
            File.WriteAllText(userSettingsPath, originalSettingsJsonc, Utf8NoBom);
            File.WriteAllText(userKeybindingsPath, originalKeybindingsJsonc, Utf8NoBom);

            var notifications = new List<(string Title, string Message, bool IsError)>();
            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, isTrusted: true);
            shell.NotifySettingsEventOnUi = (title, message, isError) => notifications.Add((title, message, isError));
            host.Mount(new SettingsModalAndTabTestHarness(shell));
            await ui.DrainUiAsync(host, shell);

            var backupRes = await ui.PumpWhileWaitingAsync(host, shell.ExportSettingsBackupAsync());
            await ui.DrainUiAsync(host, shell);

            Assert.True(backupRes.Succeeded, backupRes.ErrorMessage);
            Assert.NotNull(backupRes.FilePath);
            var backupsDir = Path.Combine(profileDir, "backups");
            Assert.StartsWith(Path.GetFullPath(backupsDir), Path.GetFullPath(backupRes.FilePath!), StringComparison.Ordinal);
            Assert.True(File.Exists(backupRes.FilePath!));

            // Original user settings.json and keybindings.json MUST remain untouched byte-for-byte!
            Assert.Equal(originalSettingsJsonc, await File.ReadAllTextAsync(userSettingsPath));
            Assert.Equal(originalKeybindingsJsonc, await File.ReadAllTextAsync(userKeybindingsPath));

            // Backup file is valid JSON containing both userSettings and userKeybindings.
            using (var doc = JsonDocument.Parse(await File.ReadAllTextAsync(backupRes.FilePath!)))
            {
                var root = doc.RootElement;
                Assert.Equal(1, root.GetProperty("version").GetInt32());
                Assert.True(root.GetProperty("userSettingsValid").GetBoolean());
                Assert.Equal(2, root.GetProperty("userSettings").GetProperty("editor.tabSize").GetInt32());
                Assert.Equal("Default Dark+", root.GetProperty("userSettings").GetProperty("workbench.colorTheme").GetString());
                Assert.True(root.GetProperty("userKeybindingsValid").GetBoolean());
                Assert.Equal(1, root.GetProperty("userKeybindings").GetArrayLength());
            }

            // Notification callback received success event.
            var notif = Assert.Single(notifications);
            Assert.False(notif.IsError);
            Assert.Contains("备份", notif.Title, StringComparison.Ordinal);

            // Also verify clicking the modal's "备份和同步设置" button triggers another backup cleanly!
            shell.OpenSettingsModalOnUi();
            await ui.DrainUiAsync(host, shell);
            host.Click(host.FindAllBySlot("settings-backup-btn").Single());
            await ui.WaitUntilAsync(host, () => notifications.Count >= 2);
            await ui.DrainUiAsync(host, shell);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    private sealed partial class SettingsModalAndTabTestHarness(Workbench workbench) : Component
    {
        protected override Node Build()
        {
            var children = new NodeList
            {
                new Div
                {
                    Style = "display:flex;flex-direction:column;flex:1;min-width:0;min-height:0;",
                    Children = [workbench],
                },
            };

            if (workbench.SettingsEditorTabOpenState.Value)
            {
                children.Add(new Div
                {
                    Style = "position:fixed;inset:0;z-index:50;display:flex;flex-direction:column;background:#1f1f1f;",
                    Children = [workbench.RenderSettingsEditorPageOnUi()],
                });
            }

            if (workbench.RenderSettingsModalOverlayOnUi() is { } modalOverlay)
                children.Add(modalOverlay);

            return new Div
            {
                Style = "display:flex;flex-direction:column;width:100%;height:100%;overflow:hidden;",
                Children = children,
            };
        }
    }

    // ---- Helpers ----

    [Fact]
    public Task SettingsUi_FontFamilyPicker_FiltersInstalledFonts_AndReplacesPrimaryFamily() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("settings-font-picker");
            var csFile = WriteFile(wsDir, "Program.cs", "class Program {}\n");
            File.WriteAllText(
                Path.Combine(profileDir, "settings.json"),
                """{ "editor.fontFamily": "Menlo, 'Courier New', monospace" }""",
                Utf8NoBom);

            var fontsDir = Directory.CreateDirectory(Path.Combine(tempRoot.FullName, "settings-font-picker-fonts")).FullName;
            var monoFont = Path.Combine(fontsDir, "AcmeMono.ttf");
            var sansFont = Path.Combine(fontsDir, "AcmeSans.ttf");
            File.WriteAllBytes(monoFont, FontFamilyPickerTests.BuildFace([(3, 1, 0x0409, 1, "Acme Mono")], isFixedPitch: true));
            File.WriteAllBytes(sansFont, FontFamilyPickerTests.BuildFace([(3, 1, 0x0409, 1, "Acme Sans")], isFixedPitch: false));
            InstalledFontFamilies.ResetForTests(() => [monoFont, sansFont]);
            try
            {
                using var host = new ArcTestHost(1360, 840);
                var shell = CreateWorkbench(profileDir, wsDir, initialPath: csFile, initialSidebarView: "settings");
                host.Mount(shell);
                await ui.DrainUiAsync(host, shell);
                await shell.ReloadConfigurationAsync();
                await ui.DrainUiAsync(host, shell);

                shell.SetSettingsSearchQuery("editor.fontFamily");
                await ui.DrainUiAsync(host, shell);
                var vm = Assert.Single(shell.BuildSettingsItemViewModels(SettingsScope.User, "editor.fontFamily"));
                Assert.Equal(SettingInputHint.FontFamily, vm.Descriptor.InputHint);

                // Fonts are enumerated in the background once the control mounts; Settings itself never waits for it.
                await ui.WaitUntilAsync(host, () => shell.PeekInstalledFontFamiliesOnUi() is { InstalledFamilyCount: 2 });
                Element Trigger() => host.FindAll(e =>
                    e.GetAttribute("data-slot") == "settings-font-picker-trigger" &&
                    e.GetAttribute("data-setting-key") == "editor.fontFamily").Single();
                Assert.Equal("listbox", Trigger().GetAttribute("aria-haspopup"));

                // Open the list: installed monospaced families first, flagged, with the current primary checked.
                host.Click(Trigger());
                await ui.DrainUiAsync(host, shell);
                Assert.Single(host.FindAllBySlot("settings-font-picker-list"));
                var items = host.FindAllBySlot("settings-font-picker-item");
                Assert.Equal("Acme Mono", items[0].GetAttribute("data-font-family"));
                Assert.Equal("true", items[0].GetAttribute("data-monospace"));
                Assert.Equal("option", items[0].GetAttribute("role"));
                var menlo = items.Single(e => e.GetAttribute("data-font-family") == "Menlo");
                Assert.Equal("not-installed", menlo.GetAttribute("data-origin"));
                Assert.Equal("true", menlo.GetAttribute("aria-selected"));
                Assert.Equal("true", menlo.GetAttribute("data-active"));

                // Typing filters; arrow keys move the highlight; Enter picks and replaces only the primary family.
                host.TypeText("acme");
                await ui.DrainUiAsync(host, shell);
                Assert.Equal(
                    ["Acme Mono", "Acme Sans"],
                    host.FindAllBySlot("settings-font-picker-item").Select(e => e.GetAttribute("data-font-family")));
                var filter = host.FindAllBySlot("settings-font-picker-filter").First();
                host.KeyDown(filter, PhysicalKey.ArrowDown);
                await ui.DrainUiAsync(host, shell);
                Assert.Equal("true", host.FindAllBySlot("settings-font-picker-item")[1].GetAttribute("data-active"));
                Assert.Single(host.FindAllBySlot("settings-font-picker-preview"));
                host.KeyDown(filter, PhysicalKey.Enter);
                await ui.WaitUntilAsync(host, () =>
                    shell.GetConfigurationValue<string>("editor.fontFamily") == "'Acme Sans', 'Courier New', monospace");
                await ui.DrainUiAsync(host, shell);
                Assert.Empty(host.FindAllBySlot("settings-font-picker-list"));
                Assert.Equal(["Acme Sans", "Courier New", "monospace"], shell.ActiveEditor!.FontFamily);

                // Clicking an entry works the same way and the free-text field shows the new stack.
                host.Click(Trigger());
                await ui.DrainUiAsync(host, shell);
                host.Click(host.FindAllBySlot("settings-font-picker-item").Single(e => e.GetAttribute("data-font-family") == "Acme Mono"));
                await ui.WaitUntilAsync(host, () =>
                    shell.GetConfigurationValue<string>("editor.fontFamily") == "'Acme Mono', 'Courier New', monospace");
                await ui.DrainUiAsync(host, shell);
                Assert.Equal(["Acme Mono", "Courier New", "monospace"], shell.ActiveEditor!.FontFamily);

                Assert.Empty(host.Diagnostics);
                host.Dispose();
                await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                InstalledFontFamilies.ResetForTests(null);
            }
        });

    private (string ProfileDir, string WorkspaceDir) CreateWorkspace(string name)
    {
        var baseDir = Path.Combine(tempRoot.FullName, name);
        var profileDir = Path.Combine(baseDir, "profile");
        var wsDir = Path.Combine(baseDir, "ws");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsDir);
        return (profileDir, wsDir);
    }

    private static string WriteFile(string root, string relativePath, string content)
    {
        var full = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, Utf8NoBom);
        return full;
    }

    private static Uri CanonicalUri(string path) =>
        WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(Path.GetFullPath(path)));

    private static Workbench CreateWorkbench(
        string profileDir,
        string workspaceDir,
        string? initialPath = null,
        bool isTrusted = false,
        ILanguageServerTransport? transport = null,
        string? initialSidebarView = null)
    {
        var wb = new Workbench(new WorkbenchOptions
        {
            DisplayLocaleOverride = "zh-CN",
            InitialPath = initialPath ?? workspaceDir,
            ProfileDirectory = profileDir,
            InitialSidebarView = initialSidebarView,
            DisableExtensionHost = true,
            IsWorkspaceTrusted = isTrusted,
            ConfigurationDebounceDelay = TimeSpan.FromMilliseconds(20),
        });
        if (transport is not null)
            wb.ConfigureLanguageServicesForTesting(transport: transport);
        return wb;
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
            Name = "SettingsAndExplorerUiTestThread",
        };
        thread.Start();
        return tcs.Task;
    }

    public void Dispose()
    {
        try { tempRoot.Delete(true); }
        catch { }
    }

    // ---- Minimal In-Memory Formatting LSP Transport ----

    private sealed class FormattingLspTestTransport : ILanguageServerTransport
    {
        public Action<FormattingLspServerInstance>? ConfigureServer { get; set; }
        public FormattingLspServerInstance? LatestServer { get; private set; }

        public Task<LanguageServerTransportConnection> StartAsync(
            LanguageServerDefinition definition,
            string workingDirectory,
            CancellationToken cancellation = default)
        {
            var c2s = new AnonymousPipeServerStream(PipeDirection.Out);
            var c2sClient = new AnonymousPipeClientStream(PipeDirection.In, c2s.GetClientHandleAsString());
            var s2c = new AnonymousPipeServerStream(PipeDirection.Out);
            var s2cClient = new AnonymousPipeClientStream(PipeDirection.In, s2c.GetClientHandleAsString());

            var server = new FormattingLspServerInstance(c2sClient, s2c);
            ConfigureServer?.Invoke(server);
            LatestServer = server;
            server.Start();

            var conn = new LanguageServerTransportConnection(
                input: s2cClient,
                output: c2s,
                processId: 92000,
                disposeAsync: async () =>
                {
                    await server.DisposeAsync().ConfigureAwait(false);
                    try { c2s.Dispose(); } catch { }
                    try { s2cClient.Dispose(); } catch { }
                });
            return Task.FromResult(conn);
        }
    }

    private sealed class FormattingLspServerInstance(Stream inputFromClient, Stream outputToClient) : IAsyncDisposable
    {
        private readonly Lock writeLock = new();
        private readonly CancellationTokenSource cts = new();
        private int formattingRequestCount;
        private Task? readLoop;

        public Func<CancellationToken, Task<JsonArray>>? OnFormattingAsync { get; set; }
        public int FormattingRequestCount => Volatile.Read(ref formattingRequestCount);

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
                    var idClone = hasId ? idEl.Clone() : default;

                    if (method == "textDocument/formatting")
                    {
                        Interlocked.Increment(ref formattingRequestCount);
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                var edits = OnFormattingAsync is not null
                                    ? await OnFormattingAsync(ct).ConfigureAwait(false)
                                    : new JsonArray();
                                SendResult(idClone, edits);
                            }
                            catch (OperationCanceledException) { }
                        }, ct);
                    }
                    else
                    {
                        HandleSyncMessage(method, idClone);
                    }
                }
            }
            catch
            {
            }
        }

        private void HandleSyncMessage(string method, JsonElement id)
        {
            switch (method)
            {
                case "initialize":
                    SendResult(id, new JsonObject
                    {
                        ["serverInfo"] = new JsonObject { ["name"] = "fmt-lsp", ["version"] = "1.0" },
                        ["capabilities"] = new JsonObject
                        {
                            ["textDocumentSync"] = new JsonObject
                            {
                                ["openClose"] = true,
                                ["change"] = 2,
                                ["save"] = new JsonObject { ["includeText"] = true },
                            },
                            ["documentFormattingProvider"] = true,
                        },
                    });
                    break;

                case "shutdown":
                    SendResult(id, null);
                    break;

                case "exit":
                    cts.Cancel();
                    break;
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
            var jsonBytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
            var headerBytes = Encoding.ASCII.GetBytes($"Content-Length: {jsonBytes.Length}\r\n\r\n");
            lock (writeLock)
            {
                outputToClient.Write(headerBytes);
                outputToClient.Write(jsonBytes);
                outputToClient.Flush();
            }
        }

        private static async Task<string?> ReadFrameAsync(Stream stream, CancellationToken ct)
        {
            var headerBuf = new List<byte>(64);
            var single = new byte[1];
            while (true)
            {
                int n = await stream.ReadAsync(single, ct).ConfigureAwait(false);
                if (n <= 0)
                    return null;
                headerBuf.Add(single[0]);
                int c = headerBuf.Count;
                if (c >= 4 &&
                    headerBuf[c - 4] == (byte)'\r' &&
                    headerBuf[c - 3] == (byte)'\n' &&
                    headerBuf[c - 2] == (byte)'\r' &&
                    headerBuf[c - 1] == (byte)'\n')
                {
                    break;
                }
            }

            var headerText = Encoding.ASCII.GetString(headerBuf.ToArray());
            int contentLength = 0;
            foreach (var line in headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    int.TryParse(line["Content-Length:".Length..].Trim(), out contentLength);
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

    // ---- Single-Thread UI Test Dispatcher ----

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

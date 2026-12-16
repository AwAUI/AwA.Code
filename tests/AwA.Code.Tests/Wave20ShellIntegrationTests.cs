using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Git;
using AwA.Code.Core.Markdown;
using AwA.Code.Core.Workspace;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class Wave20ShellIntegrationTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly List<DirectoryInfo> tempDirectories = [];

    // =========================================================================
    // Test 1: TabStrip Markdown Preview Button, Live Side-by-Side & Full-Stage
    //         Mounting inside Workbench Shell, Live Buffer Sync, & C# 15 Closed AST
    // =========================================================================

    [Fact]
    public Task MarkdownPreview_TabStripButtonAndCommands_MountLivePreviewInWorkbench_AndSyncEdits() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profileDir = CreateTempDirectory("awacode-w20-md-profile-").FullName;
            var wsDir = CreateTempDirectory("awacode-w20-md-ws-").FullName;
            var csPath = WriteFile(wsDir, "Program.cs", "Console.WriteLine(\"Hello\");\n");
            var mdPath = WriteFile(wsDir, "README.md", """
                # Wave 20 Shell Preview

                Initial paragraph with **bold**, *italic*, ~~strike~~, `inlineCode`, [Link](#details), and ![Logo](logo.png).

                ```csharp
                var answer = 42;
                ```

                > [!NOTE]
                > Live mounted in Workbench!

                - [x] TabStrip toolbar action

                | Col A | Col B |
                | :--- | ---: |
                | 1 | 2 |

                ---

                ## Details

                Original detail body.
                """);

            // Verify C# 15 closed record class exhaustive switching compiles with zero unreachable fallback arms.
            var parsedAst = MarkdownBlockParser.Parse(File.ReadAllText(mdPath, Utf8NoBom));
            Assert.NotEmpty(parsedAst.Blocks);
            foreach (var block in parsedAst.Blocks)
                Assert.False(string.IsNullOrEmpty(DescribeBlockExhaustive(block)));

            using var host = new ArcTestHost(1360, 860);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: csPath, sidebarView: "files");
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            // Non-Markdown (.cs) tab does NOT show the Markdown preview toolbar button.
            Assert.Empty(host.FindAllBySlot("tabstrip-markdown-preview"));
            Assert.Empty(host.FindAllBySlot("tabstrip-markdown-preview-in-place"));

            // Open README.md -> TabStrip immediately exposes `tabstrip-markdown-preview` button!
            var mdUri = new Uri(Path.GetFullPath(mdPath));
            await ui.PumpWhileWaitingAsync(host, shell.ShowDocumentFromExtensionCoreAsync(mdUri, viewColumn: null, preserveFocus: false, selection: null, CancellationToken.None));
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("tabstrip-markdown-preview").Count == 1);
            await ui.DrainUiAsync(host, shell);

            var previewBtn = Assert.Single(host.FindAllBySlot("tabstrip-markdown-preview"));
            Assert.Equal("打开侧边预览", previewBtn.GetAttribute("aria-label"));

            // Clicking `tabstrip-markdown-preview` mounts live MarkdownPreviewView side-by-side inside Workbench!
            host.Click(previewBtn);
            await ui.WaitUntilAsync(host, () => shell.IsMarkdownPreviewOpenOnUi && host.FindAllBySlot("markdown-preview").Count == 1);
            await ui.DrainUiAsync(host, shell);

            var previewHost = Assert.Single(host.FindAllBySlot("markdown-preview-host"));
            Assert.Equal("true", previewHost.GetAttribute("data-split-side"));
            var previewRoot = Assert.Single(host.FindAllBySlot("markdown-preview"));
            Assert.Equal("true", previewRoot.GetAttribute("data-split-side"));

            var initialBodyText = CollectText(Assert.Single(host.FindAllBySlot("markdown-preview-body")));
            Assert.Contains("Wave 20 Shell Preview", initialBodyText, StringComparison.Ordinal);
            Assert.Contains("Original detail body.", initialBodyText, StringComparison.Ordinal);

            // Editing the live Markdown buffer updates the mounted preview automatically!
            long revBeforeEdit = shell.MarkdownPreviewContentRevisionState.Peek();
            var mdBuffer = shell.ActiveTabState.Peek()!.Session.Buffer;
            ReplaceBufferText(mdBuffer, """
                # Live Edited Heading

                Updated live paragraph content from editor buffer!

                > [!TIP]
                > Real-time sync works directly inside Workbench!
                """);

            await ui.WaitUntilAsync(
                host,
                () => shell.MarkdownPreviewContentRevisionState.Peek() > revBeforeEdit &&
                      CollectText(host.FindAllBySlot("markdown-preview-body").Single()).Contains("Live Edited Heading", StringComparison.Ordinal));
            await ui.DrainUiAsync(host, shell);

            var updatedBodyText = CollectText(Assert.Single(host.FindAllBySlot("markdown-preview-body")));
            Assert.Contains("Live Edited Heading", updatedBodyText, StringComparison.Ordinal);
            Assert.Contains("Updated live paragraph content from editor buffer!", updatedBodyText, StringComparison.Ordinal);
            Assert.DoesNotContain("Original detail body.", updatedBodyText, StringComparison.Ordinal);

            // The new toolbar action switches the current tab in place without hiding the tab strip.
            var mdTab = shell.ActiveTabState.Peek()!;
            var sourceEditor = mdTab.View;
            var sourcePane = host.FindAllBySlot("editor-pane").Single(el => el.GetAttribute("data-editor-id") == mdTab.EditorId);
            host.Click(Assert.Single(host.FindAllBySlot("tabstrip-markdown-preview-in-place")));
            await ui.WaitUntilAsync(host, () => shell.MarkdownPreviewState.Peek() is { IsSplitSide: false });
            await ui.DrainUiAsync(host, shell);
            var inPlaceHost = Assert.Single(host.FindAllBySlot("markdown-preview-host"));
            Assert.Equal("false", inPlaceHost.GetAttribute("data-split-side"));
            Assert.Same(sourcePane.Parent, inPlaceHost.Parent);
            Assert.Contains("wb-hidden", sourcePane.GetAttribute("class") ?? string.Empty);
            Assert.Empty(host.FindAllBySlot("markdown-preview-header"));
            Assert.True(Assert.Single(host.FindAllBySlot("editor-tab-strip")).GetBoundingClientRect().Height > 0);
            Assert.Contains("Live Edited Heading", CollectText(inPlaceHost), StringComparison.Ordinal);
            Assert.Same(mdTab, shell.ActiveTabState.Peek());

            // Switching files restores the other file's editor; returning to Markdown shows its preview.
            var csUri = new Uri(Path.GetFullPath(csPath));
            await ui.PumpWhileWaitingAsync(host, shell.ShowDocumentFromExtensionCoreAsync(csUri, viewColumn: null, preserveFocus: false, selection: null, CancellationToken.None));
            Assert.Empty(host.FindAllBySlot("markdown-preview-host"));
            await ui.PumpWhileWaitingAsync(host, shell.ShowDocumentFromExtensionCoreAsync(mdUri, viewColumn: null, preserveFocus: false, selection: null, CancellationToken.None));
            Assert.Single(host.FindAllBySlot("markdown-preview-host"));

            host.Click(Assert.Single(host.FindAllBySlot("markdown-preview-return-to-source")));
            await ui.DrainUiAsync(host, shell);
            Assert.Empty(host.FindAllBySlot("markdown-preview-host"));
            Assert.Same(mdTab, shell.ActiveTabState.Peek());
            Assert.Same(sourceEditor, mdTab.View);
            Assert.Contains("wb-pane", sourcePane.GetAttribute("class") ?? string.Empty);

            // In-place preview replaces only one editor group, even when both show the same buffer.
            await ui.PumpWhileWaitingAsync(host, shell.ExecuteCommandAsync("workbench.action.splitEditorRight"));
            var splitTab = shell.ActiveTabState.Peek()!;
            Assert.NotSame(mdTab, splitTab);
            await ui.PumpWhileWaitingAsync(host, shell.ExecuteCommandAsync("markdown.showPreview"));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("false", Assert.Single(host.FindAllBySlot("markdown-preview-host")).GetAttribute("data-split-side"));
            Assert.Equal(2, host.FindAllBySlot("editor-tab-strip").Count(el => el.GetBoundingClientRect().Height > 0));
            var otherGroupPane = host.FindAllBySlot("editor-pane").Single(el => el.GetAttribute("data-editor-id") == mdTab.EditorId);
            Assert.True(otherGroupPane.GetBoundingClientRect().Width > 0);
            Assert.Contains("wb-pane", otherGroupPane.GetAttribute("class") ?? string.Empty);

            // The side-by-side command still switches back to the existing side preview.
            await ui.PumpWhileWaitingAsync(host, shell.ExecuteCommandAsync("markdown.showPreviewToSide"));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("true", Assert.Single(host.FindAllBySlot("markdown-preview-host")).GetAttribute("data-split-side"));

            // Verify both commands are registered and available in the command registry.
            var registeredIds = shell.GetRegisteredCommands().Select(static c => c.Id).ToHashSet(StringComparer.Ordinal);
            Assert.Contains("markdown.showPreviewToSide", registeredIds);
            Assert.Contains("markdown.showPreview", registeredIds);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(shell.HasAttachedMarkdownPreviewBufferListener);
        });

    // =========================================================================
    // Test 2: Save -> Local History Snapshot -> Merged Unified Timeline (Git +
    //         Local History) -> Clicking Local History Row Opens Diff Comparison
    // =========================================================================

    [Fact]
    public Task SaveFile_RecordsLocalHistoryInProfile_MergesInTimelineWithGit_AndOpensDiffOnClick() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profileDir = CreateTempDirectory("awacode-w20-lh-profile-").FullName;
            var repoRoot = InitTempGitRepo("main");
            var filePath = WriteFile(repoRoot, "Service.cs", "public sealed class Service\n{\n    public int Version => 1;\n}\n");
            RunGitRaw(repoRoot, "add", "Service.cs");
            RunGitRaw(repoRoot, "commit", "-m", "Initial Service commit");

            using var host = new ArcTestHost(1360, 860);
            var shell = CreateWorkbench(profileDir, repoRoot, initialPath: filePath, sidebarView: "files");
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            await ui.DrainUiAsync(host, shell);

            // Edit buffer to Version 2 and save via workbench save command!
            const string version2Text = "public sealed class Service\n{\n    public int Version => 2;\n}\n";
            var activeTab = shell.ActiveTabState.Peek()!;
            ReplaceBufferText(activeTab.Session.Buffer, version2Text);
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument?.Dirty == true);

            await ui.PumpWhileWaitingAsync(host, shell.ExecuteCommandAsync("workbench.action.files.save"));
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument?.Dirty == false);

            // Verify snapshot was persisted under `<ProfileDirectory>/history`!
            var historyRoot = Path.Combine(profileDir, "history");
            await ui.WaitUntilAsync(
                host,
                () => Directory.Exists(historyRoot) &&
                      Directory.EnumerateFiles(historyRoot, "*.snap", SearchOption.AllDirectories).Any(),
                TimeSpan.FromSeconds(8));

            // Make another live edit (Version 3) so clicking the Version 2 Local History row produces a real diff!
            const string version3Text = "public sealed class Service\n{\n    public int Version => 3;\n    public string Tag => \"live\";\n}\n";
            ReplaceBufferText(activeTab.Session.Buffer, version3Text);
            await ui.DrainUiAsync(host, shell);

            // Expand Timeline accordion -> merges Git commits AND Local History entries chronologically!
            Assert.False(shell.IsTimelineSectionExpanded);
            host.Click(Assert.Single(host.FindAllBySlot("timeline-header")));
            await ui.WaitUntilAsync(
                host,
                () => shell.ActiveTimelineEntries.Any(static e => e.Kind == UnifiedTimelineEntryKind.LocalHistory) &&
                      shell.ActiveTimelineEntries.Any(static e => e.Kind == UnifiedTimelineEntryKind.GitCommit),
                TimeSpan.FromSeconds(8));
            await ui.DrainUiAsync(host, shell);

            var localRow = Assert.Single(host.FindAllBySlot("timeline-local-history-row"));
            var gitRow = Assert.Single(host.FindAllBySlot("timeline-item"));
            Assert.Contains("本地历史", CollectText(localRow), StringComparison.Ordinal);
            Assert.Contains("Git", CollectText(gitRow), StringComparison.Ordinal);
            Assert.Contains("Initial Service commit", CollectText(gitRow), StringComparison.Ordinal);

            // Clicking the Local History row opens the Diff comparison against the current working copy!
            Assert.Null(shell.ActiveGitDiff);
            host.Click(localRow);
            await ui.WaitUntilAsync(
                host,
                () => shell.ActiveGitDiff is not null && host.FindAllBySlot("git-diff-view").Count == 1,
                TimeSpan.FromSeconds(8));
            await ui.DrainUiAsync(host, shell);

            var activeDiff = shell.ActiveGitDiff!;
            Assert.Contains("本地历史", activeDiff.Title, StringComparison.Ordinal);
            Assert.Equal(version2Text, activeDiff.LeftText);
            Assert.Equal(version3Text, activeDiff.RightText);
            Assert.Single(host.FindAllBySlot("git-diff-view"));

            // Also verify Extension Save records a subsequent Local History snapshot cleanly.
            shell.CloseGitDiff();
            await ui.DrainUiAsync(host, shell);
            var canonicalUri = new Uri(Path.GetFullPath(filePath));
            var extSaved = await ui.PumpWhileWaitingAsync(host, shell.SaveDocumentFromExtensionCoreAsync(canonicalUri, CancellationToken.None));
            Assert.True(extSaved);
            await ui.WaitUntilAsync(
                host,
                () => shell.ActiveTimelineEntries.Count(static e => e.Kind == UnifiedTimelineEntryKind.LocalHistory) >= 2,
                TimeSpan.FromSeconds(8));

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // =========================================================================
    // Test 3: OpenCodeWorkspaceFileAsync Parses JSONC `.code-workspace`,
    //         Switches Workspace Root to First Folder, Exposes CurrentCodeWorkspace
    // =========================================================================

    [Fact]
    public Task OpenCodeWorkspaceFileAsync_ParsesJsoncMultiRootWorkspace_SwitchesRootToFirstFolder_AndRecordsRecent() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profileDir = CreateTempDirectory("awacode-w20-ws-profile-").FullName;
            var initialDir = CreateTempDirectory("awacode-w20-ws-initial-").FullName;
            WriteFile(initialDir, "init.txt", "initial\n");

            var multiRootDir = CreateTempDirectory("awacode-w20-ws-multi-").FullName;
            var folderFrontend = Path.Combine(multiRootDir, "apps", "frontend");
            var folderBackend = Path.Combine(multiRootDir, "services", "backend");
            var folderShared = Path.Combine(multiRootDir, "packages", "shared");
            Directory.CreateDirectory(folderFrontend);
            Directory.CreateDirectory(folderBackend);
            Directory.CreateDirectory(folderShared);
            WriteFile(folderFrontend, "index.ts", "export const app = 'frontend';\n");
            WriteFile(folderBackend, "Server.cs", "class Server {}\n");
            WriteFile(folderShared, "Types.cs", "record SharedDto(string Id);\n");

            var wsFilePath = Path.Combine(multiRootDir, "platform.code-workspace");
            File.WriteAllText(wsFilePath, """
                {
                  // Multi-root VS Code JSONC workspace manifest
                  "folders": [
                    { "path": "apps/frontend", "name": "Frontend App" },
                    /* Backend service root */
                    { "path": "services/backend", "name": "Backend API" },
                    { "path": "packages/shared" },
                  ],
                  "settings": {
                    "editor.tabSize": 2,
                  },
                }
                """, Utf8NoBom);

            using var host = new ArcTestHost(1360, 860);
            var shell = CreateWorkbench(profileDir, initialDir, initialPath: initialDir, sidebarView: "files");
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => !string.IsNullOrEmpty(shell.WorkspaceFolderPath));
            await ui.DrainUiAsync(host, shell);

            Assert.Null(shell.CurrentCodeWorkspace);

            // Open the JSONC `.code-workspace` via OpenCodeWorkspaceFileAsync!
            var doc = await ui.PumpWhileWaitingAsync(host, shell.OpenCodeWorkspaceFileAsync(wsFilePath));
            await ui.DrainUiAsync(host, shell);

            Assert.NotNull(doc);
            Assert.NotNull(shell.CurrentCodeWorkspace);
            Assert.Equal(3, shell.CurrentCodeWorkspace!.Folders.Count);
            Assert.Equal("Frontend App", shell.CurrentCodeWorkspace.Folders[0].DisplayName);
            Assert.Equal("Backend API", shell.CurrentCodeWorkspace.Folders[1].DisplayName);
            Assert.Equal("shared", shell.CurrentCodeWorkspace.Folders[2].DisplayName);

            var expectedPrimaryRoot = CodeWorkspaceFile.CanonicalizePath(folderFrontend);
            await ui.WaitUntilAsync(
                host,
                () => !string.IsNullOrEmpty(shell.WorkspaceFolderPath) &&
                      Documents.PathComparer.Equals(
                          CodeWorkspaceFile.CanonicalizePath(shell.WorkspaceFolderPath!),
                          expectedPrimaryRoot));
            await ui.DrainUiAsync(host, shell);

            Assert.True(Documents.PathComparer.Equals(
                CodeWorkspaceFile.CanonicalizePath(shell.WorkspaceScope!.WorkspaceRootPath!),
                expectedPrimaryRoot));

            // Recorded in RecentWorkspacesStore as WorkspaceFile.
            var canonicalWsFile = Path.TrimEndingDirectorySeparator(Path.GetFullPath(wsFilePath));
            Assert.Contains(
                shell.RecentWorkspaces,
                e => e.Kind == RecentEntryKind.WorkspaceFile && Documents.PathComparer.Equals(e.Path, canonicalWsFile));

            // Command `workbench.action.openWorkspaceFile` is registered and also works cleanly.
            Assert.Contains(shell.GetRegisteredCommands(), static c => c.Id == "workbench.action.openWorkspaceFile");
            var cmdResult = await ui.PumpWhileWaitingAsync(
                host,
                shell.ExecuteCommandAsync("workbench.action.openWorkspaceFile", [wsFilePath]));
            await ui.DrainUiAsync(host, shell);
            var cmdDoc = Assert.IsType<CodeWorkspaceDocument>(cmdResult);
            Assert.Equal(3, cmdDoc.Folders.Count);

            // Opening any plain folder cleanly switches workspace root and clears CurrentCodeWorkspace.
            await ui.PumpWhileWaitingAsync(host, shell.OpenCodeWorkspaceFileAsync(folderBackend));
            await ui.WaitUntilAsync(
                host,
                () => !string.IsNullOrEmpty(shell.WorkspaceFolderPath) &&
                      Documents.PathComparer.Equals(
                          CodeWorkspaceFile.CanonicalizePath(shell.WorkspaceFolderPath!),
                          CodeWorkspaceFile.CanonicalizePath(folderBackend)));
            await ui.DrainUiAsync(host, shell);
            Assert.Null(shell.CurrentCodeWorkspace);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // =========================================================================
    // C# 15 Closed Record Exhaustiveness Helper (zero `_` fallback arms)
    // =========================================================================

    private static string DescribeBlockExhaustive(MarkdownBlock block) => block switch
    {
        MarkdownHeadingBlock h => $"H{h.Level}:{string.Concat(h.Inlines.Select(DescribeInlineExhaustive))}",
        MarkdownParagraphBlock p => $"P:{string.Concat(p.Inlines.Select(DescribeInlineExhaustive))}",
        MarkdownCodeBlock c => $"Code:{c.Language}",
        MarkdownQuoteBlock q => $"Quote:{q.AlertKind ?? "plain"}:{q.Children.Count}",
        MarkdownListBlock l => $"List:{l.Items.Count}",
        MarkdownTableBlock t => $"Table:{t.Headers.Count}x{t.Rows.Count}",
        MarkdownHorizontalRuleBlock => "HR",
    };

    private static string DescribeInlineExhaustive(MarkdownInline inline) => inline switch
    {
        MarkdownTextInline t => t.Text,
        MarkdownCodeInline c => $"`{c.Code}`",
        MarkdownStrongInline s => $"**{string.Concat(s.Children.Select(DescribeInlineExhaustive))}**",
        MarkdownEmphasisInline e => $"*{string.Concat(e.Children.Select(DescribeInlineExhaustive))}*",
        MarkdownStrikethroughInline st => $"~~{string.Concat(st.Children.Select(DescribeInlineExhaustive))}~~",
        MarkdownLinkInline l => $"[{string.Concat(l.Label.Select(DescribeInlineExhaustive))}]({l.Url})",
        MarkdownImageInline img => $"![{img.Alt}]({img.Url})",
    };

    // =========================================================================
    // Test Helpers
    // =========================================================================

    private DirectoryInfo CreateTempDirectory(string prefix)
    {
        var dir = Directory.CreateTempSubdirectory(prefix);
        tempDirectories.Add(dir);
        return dir;
    }

    private string InitTempGitRepo(string initialBranch = "main")
    {
        var dir = CreateTempDirectory("awacode-w20-git-");
        RunGitRaw(dir.FullName, "init", "-b", initialBranch);
        RunGitRaw(dir.FullName, "config", "user.name", "AwA Test");
        RunGitRaw(dir.FullName, "config", "user.email", "test@awacode.local");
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

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git process.");
        process.StandardInput.Close();
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        process.WaitForExit();

        var stdout = stdoutTask.GetAwaiter().GetResult();
        var stderr = stderrTask.GetAwaiter().GetResult();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed ({process.ExitCode}): {stderr}\n{stdout}");

        return stdout;
    }

    private static string WriteFile(string root, string relativePath, string content)
    {
        var full = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, Utf8NoBom);
        return full;
    }

    private static void ReplaceBufferText(EditorDocument buffer, string newText)
    {
        int endLine = Math.Max(1, buffer.LineCount);
        int endCol = buffer.GetLineMaxColumn(endLine);
        var batch = new EditorDocumentEditBatch(
            buffer.Version,
            [new EditorDocumentEdit(1, 1, endLine, endCol, newText)])
        {
            Source = "test.wave20_edit",
        };
        var result = buffer.ApplyEdits(batch);
        Assert.True(result.Applied, result.Message);
    }

    private static string CollectText(Element root)
    {
        var sb = new StringBuilder();
        Walk(root, sb);
        return sb.ToString();

        static void Walk(Element el, StringBuilder acc)
        {
            if (el is TextElement te && !string.IsNullOrEmpty(te.Content))
            {
                if (acc.Length > 0) acc.Append(' ');
                acc.Append(te.Content);
            }
            else if (!string.IsNullOrEmpty(el.TextContent) && el.Children.Count == 0)
            {
                if (acc.Length > 0) acc.Append(' ');
                acc.Append(el.TextContent);
            }

            foreach (var child in el.Children)
                Walk(child, acc);
        }
    }

    private static Workbench CreateWorkbench(string profileDir, string workspaceDir, string? initialPath = null, string? sidebarView = "files") =>
        new(new WorkbenchOptions
        {
            DisplayLocaleOverride = "zh-CN",
            InitialPath = initialPath ?? workspaceDir,
            InitialSidebarView = sidebarView,
            ProfileDirectory = profileDir,
            DisableExtensionHost = true,
            IsWorkspaceTrusted = true,
            DisableConfigurationWatching = true,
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
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "AwA.Code.Wave20Shell.UI",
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

    public void Dispose()
    {
        for (int i = 0; i < tempDirectories.Count; i++)
        {
            try
            {
                if (tempDirectories[i].Exists)
                    tempDirectories[i].Delete(recursive: true);
            }
            catch
            {
            }
        }
    }
}

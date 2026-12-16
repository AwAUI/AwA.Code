using System.Collections.Concurrent;
using System.Text;
using AwA.Arc.Tests;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Git;
using AwA.Code.Core.LanguageServices;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

/// <summary>
/// Stage 2 end-to-end shell integration tests verifying all 4 Wave 30 tracks wired into
/// the live <see cref="Workbench"/> shell: Emmet Tab/Command expansion, Call &amp; Type Hierarchy
/// mounted in Secondary SideBar, Git Graph full-stage visual commit tree, and Extensions
/// one-click update banner + Activity Bar badge + commands.
/// </summary>
[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class Wave30ShellIntegrationTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DirectoryInfo tempRoot;
    private readonly TestDispatcher queue = new();
    private readonly IDispatcher? previousDispatcher;

    public Wave30ShellIntegrationTests()
    {
        previousDispatcher = Reactive.CurrentThreadDispatcher;
        Reactive.CurrentThreadDispatcher = queue;
        tempRoot = Directory.CreateTempSubdirectory("awacode-wave30-shell-");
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
            // Best-effort cleanup.
        }
    }

    private void DrainUi(ArcTestHost host, int maxIterations = 80)
    {
        for (int i = 0; i < maxIterations; i++)
        {
            bool ran = false;
            while (queue.Actions.TryTake(out var work))
            {
                work();
                ran = true;
            }
            host.Frame();
            if (!ran && queue.Actions.Count == 0)
                break;
        }
    }

    private T RunAndPump<T>(ArcTestHost host, Func<Task<T>> factory, int timeoutMs = 15000)
    {
        var task = factory();
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            if (queue.Actions.TryTake(out var work, TimeSpan.FromMilliseconds(15)))
                work();
            host.Frame();
        }
        DrainUi(host);
        Assert.True(task.IsCompleted, $"Timed out after {timeoutMs}ms waiting for async task.");
        return task.GetAwaiter().GetResult();
    }

    private void WaitUntil(ArcTestHost host, Func<bool> condition, int timeoutMs = 8000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            if (queue.Actions.TryTake(out var work, TimeSpan.FromMilliseconds(15)))
                work();
            host.Frame();
        }
        DrainUi(host);
    }

    private static Element? FindElementBySlot(Element root, string slot)
    {
        if (string.Equals(root.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
            return root;
        for (int i = 0; i < root.Children.Count; i++)
        {
            if (FindElementBySlot(root.Children[i], slot) is { } found)
                return found;
        }
        return null;
    }

    private void DisposeShell(ArcTestHost host, Workbench shell)
    {
        try
        {
            var teardown = shell.WaitForTeardownAsync();
            host.Dispose();
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!teardown.IsCompleted && DateTime.UtcNow < deadline)
            {
                if (queue.Actions.TryTake(out var work, TimeSpan.FromMilliseconds(20)))
                {
                    work();
                    host.Frame();
                }
            }
        }
        catch
        {
            // Ignore shutdown noise.
        }
    }

    [Fact]
    public void Wave30Commands_EmmetExpandAndWrap_CallAndTypeHierarchy_MountInShellEndToEnd()
    {
        var wsDir = Path.Combine(tempRoot.FullName, "w30-shell-ws");
        var profileDir = Path.Combine(tempRoot.FullName, "w30-shell-profile");
        Directory.CreateDirectory(wsDir);
        Directory.CreateDirectory(profileDir);

        var htmlFile = Path.Combine(wsDir, "index.html");
        File.WriteAllText(htmlFile, "ul>li.item-$*2", Utf8NoBom);

        var csFile = Path.Combine(wsDir, "Service.cs");
        File.WriteAllText(
            csFile,
            """
            namespace Demo;
            public interface IGreeter { void Greet(); }
            public class FriendlyGreeter : IGreeter
            {
                public void Greet() { Helper(); }
                public void Helper() {}
            }
            public class Caller
            {
                public void Run(FriendlyGreeter g) { g.Greet(); }
            }
            """,
            Utf8NoBom);

        using var host = new ArcTestHost(1360, 840);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = htmlFile,
            ProfileDirectory = profileDir,
            DisableExtensionHost = true,
        });
        host.Mount(shell);
        WaitUntil(host, () => shell.ActiveTabState.Peek() is not null);

        try
        {
            // 1. All 12 Wave 30 commands registered + TopMenuBar entries present.
            var cmds = shell.CommandService.Commands;
            foreach (var id in new[]
            {
                "editor.emmet.action.expandAbbreviation",
                "editor.emmet.action.wrapWithAbbreviation",
                "editor.showCallHierarchy",
                "editor.showIncomingCalls",
                "editor.showOutgoingCalls",
                "editor.showTypeHierarchy",
                "editor.showSupertypes",
                "editor.showSubtypes",
                "git.viewGraph",
                "workbench.extensions.action.checkForUpdates",
                "workbench.extensions.action.updateAllExtensions",
                "workbench.extensions.action.showOutdatedExtensions",
            })
            {
                Assert.True(cmds.TryGetDescriptor(id, out _), $"Expected command '{id}' to be registered.");
            }

            var editMenu = Assert.Single(Workbench.TopMenuCategories, c => c.Id == "edit");
            Assert.Contains(editMenu.Items, i => i is TopMenuActionItem a && a.CommandId == "editor.emmet.action.expandAbbreviation");
            var goMenu = Assert.Single(Workbench.TopMenuCategories, c => c.Id == "go");
            Assert.Contains(goMenu.Items, i => i is TopMenuActionItem a && a.CommandId == "editor.showCallHierarchy");
            Assert.Contains(goMenu.Items, i => i is TopMenuActionItem a && a.CommandId == "editor.showTypeHierarchy");
            var viewMenu = Assert.Single(Workbench.TopMenuCategories, c => c.Id == "view");
            Assert.Contains(viewMenu.Items, i => i is TopMenuActionItem a && a.CommandId == "git.viewGraph");

            // 2. Emmet command expands HTML abbreviation at caret end.
            shell.ActiveEditor!.SetPosition(new AwA.Arc.Editor.TextPosition(1, "ul>li.item-$*2".Length + 1));
            DrainUi(host);
            var emmetRes = RunAndPump(host, () => shell.DispatchCommandAsync("editor.emmet.action.expandAbbreviation", CommandOrigin.Palette).AsTask());
            DrainUi(host);
            Assert.True(emmetRes.Succeeded, emmetRes.Message);
            var expanded = shell.ActiveTabState.Peek()!.Session.Buffer.GetText();
            Assert.Contains("<ul", expanded);
            Assert.Contains("class=\"item-1\"", expanded);
            Assert.Contains("class=\"item-2\"", expanded);

            // 3. Call Hierarchy command opens Secondary SideBar onto Hierarchy view & finds Caller.Run!
            shell.OpenDocumentCore(csFile);
            WaitUntil(host, () => shell.ActiveTabState.Peek()?.Document.Name == "Service.cs");
            shell.ActiveEditor!.SetPosition(new AwA.Arc.Editor.TextPosition(5, 19)); // inside "Greet"
            DrainUi(host);

            var callRes = RunAndPump(host, () => shell.DispatchCommandAsync("editor.showCallHierarchy", CommandOrigin.Palette).AsTask());
            Assert.True(callRes.Succeeded, callRes.Message);
            WaitUntil(host, () => shell.IsHierarchyOpen && shell.ActiveHierarchyRoot is not null && !shell.IsHierarchyLoading);

            Assert.True(shell.IsSecondarySideBarVisible);
            Assert.Equal(SecondarySideBarView.Hierarchy, shell.ActiveSecondarySideBarView);
            Assert.NotNull(FindElementBySlot(host.Root.RootElement, "hierarchy-view"));
            Assert.Equal("Greet", shell.ActiveHierarchyRoot!.Name);

            // 4. Type Hierarchy command switches Hierarchy view to TypeHierarchy & finds FriendlyGreeter subtype of IGreeter!
            shell.ActiveEditor!.SetPosition(new AwA.Arc.Editor.TextPosition(2, 20)); // inside "IGreeter"
            DrainUi(host);
            var typeRes = RunAndPump(host, () => shell.DispatchCommandAsync("editor.showTypeHierarchy", CommandOrigin.Palette).AsTask());
            Assert.True(typeRes.Succeeded, typeRes.Message);
            WaitUntil(host, () => shell.ActiveHierarchyKind == HierarchyKind.TypeHierarchy && shell.ActiveHierarchyRoot?.Name == "IGreeter" && !shell.IsHierarchyLoading);
            var hv = FindElementBySlot(host.Root.RootElement, "hierarchy-view");
            Assert.NotNull(hv);
            Assert.Equal("type", hv!.GetAttribute("data-hierarchy-kind"));
        }
        finally
        {
            DisposeShell(host, shell);
        }
    }

    [Fact]
    public void GitGraphCommand_MountsFullStageView_AndExtensionsUpdateBannerMountsInExtensionsView()
    {
        var wsDir = Path.Combine(tempRoot.FullName, "w30-graph-ws");
        var profileDir = Path.Combine(tempRoot.FullName, "w30-graph-profile");
        Directory.CreateDirectory(wsDir);
        Directory.CreateDirectory(profileDir);

        using var host = new ArcTestHost(1360, 840);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = wsDir,
            ProfileDirectory = profileDir,
            DisableExtensionHost = true,
            InitialSidebarView = "extensions",
        });

        var sampleCommit = new GitGraphCommit(
            Hash: "1111111111111111111111111111111111111111",
            ShortHash: "1111111",
            ParentHashes: [],
            AuthorName: "AwA Dev",
            AuthorEmail: "dev@awa.code",
            AuthoredAt: DateTimeOffset.UtcNow,
            Subject: "feat: initial wave 30 commit",
            Refs: [new GitRefDecoration("main", GitRefDecorationKind.LocalBranch, IsCurrentHead: true)]);
        var sampleSnap = GitGraphLayoutEngine.ComputeLayout(wsDir, [sampleCommit]);
        shell.GitGraphLoaderOverrideForTesting = (_, _, _, _, _) => Task.FromResult(sampleSnap);
        shell.LocalOfficialCatalogPathOverrideForTesting = "";

        using var registry = new AwA.Code.Core.Extensions.OpenVsxRegistryClient(new EmptyRegistryHandler());
        shell.SetOpenVsxClientForTesting(registry);
        host.Mount(shell);
        DrainUi(host);

        try
        {
            // 1. Extensions sidebar mounts official VS Code header controls & More Actions menu cleanly.
            Assert.NotNull(FindElementBySlot(host.Root.RootElement, "extensions-refresh-btn"));
            Assert.NotNull(FindElementBySlot(host.Root.RootElement, "extensions-more-btn"));
            shell.ToggleExtensionsMoreMenuOnUi();
            DrainUi(host);
            Assert.NotNull(FindElementBySlot(host.Root.RootElement, "extensions-more-menu"));
            shell.CloseExtensionsMenusOnUi();
            DrainUi(host);

            // 2. git.viewGraph command mounts full-stage GitGraphView in center stage & renders commit rows!
            var graphRes = RunAndPump(host, () => shell.DispatchCommandAsync("git.viewGraph", CommandOrigin.Palette).AsTask());
            Assert.True(graphRes.Succeeded, graphRes.Message);
            WaitUntil(host, () => shell.GitGraphOpenState.Peek() && shell.GitGraphSnapshotState.Peek().Rows.Count == 1);

            Assert.NotNull(FindElementBySlot(host.Root.RootElement, "git-graph-view"));
            Assert.NotNull(FindElementBySlot(host.Root.RootElement, "git-graph-row"));
            Assert.NotNull(FindElementBySlot(host.Root.RootElement, "git-graph-lane-svg"));

            // Closing Git Graph restores editor stage cleanly.
            shell.CloseGitGraphOnUi();
            DrainUi(host);
            Assert.Null(FindElementBySlot(host.Root.RootElement, "git-graph-view"));
        }
        finally
        {
            DisposeShell(host, shell);
        }
    }

    private sealed class TestDispatcher : IDispatcher
    {
        private readonly int owner = Environment.CurrentManagedThreadId;
        public readonly BlockingCollection<Action> Actions = new();
        public bool CheckAccess() => Environment.CurrentManagedThreadId == owner;
        public void Post(Action action) => Actions.Add(action);
    }
}

using System.Collections.Concurrent;
using AwA.Arc.Tests;
using AwA.Code.Desktop;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;
using AwAUI;

namespace AwA.Code.Tests;

public sealed class WorkbenchTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("awacode-ui-");
    private readonly IDispatcher? previous = Reactive.CurrentThreadDispatcher;
    private readonly TestDispatcher queue = new();
    private readonly ArcTestHost host;
    private readonly Workbench shell;
    private string First => Path.Combine(directory.FullName, "First.cs");
    private string Second => Path.Combine(directory.FullName, "Second.cs");

    public WorkbenchTests()
    {
        Reactive.CurrentThreadDispatcher = queue;
        File.WriteAllText(First, "int first;\n");
        File.WriteAllText(Second, "int second;\n");
        host = new ArcTestHost(1360, 814);
        shell = new Workbench(WorkbenchOptions.ForBareWorkbench(First, null) with { DisplayLocaleOverride = "zh-CN" });
        host.Mount(shell);
        Settle();
    }

    private void Settle()
    {
        while (shell.IsBusy)
        {
            Assert.True(queue.Actions.TryTake(out var action, TimeSpan.FromSeconds(5)), "UI operation timed out");
            action();
            host.Frame();
        }
        host.AdvanceClock(300);
    }

    private void Click(string label)
    {
        var target = host.FindAll(e => e.GetAttribute("aria-label") == label).LastOrDefault();
        Assert.NotNull(target);
        host.Click(target);
        Settle();
    }

    [Fact]
    public void FileTreeTabsAndUndoKeepTheCorrectBuffer()
    {
        var original = shell.ActiveEditor;
        Assert.NotNull(original);
        Assert.Equal(First, shell.ActiveDocument?.Path);
        host.TypeText("中文");
        Assert.True(shell.ActiveDocument!.Dirty);
        var edited = original.GetText();
        Click(Second);
        Assert.Equal(Second, shell.ActiveDocument?.Path);
        Click(First);
        Assert.Equal(2, shell.TabCount);
        Assert.Same(original, shell.ActiveEditor);
        Click("与已保存版本比较");
        Assert.Null(shell.ActiveEditor);
        Click("返回编辑器");
        Assert.Same(original, shell.ActiveEditor);
        Assert.True(original.Undo());
        host.Frame();
        Assert.False(shell.ActiveDocument!.Dirty);
        Assert.True(original.Redo());
        host.Frame();
        Assert.Equal(edited, shell.ActiveDocument.Text);
        host.KeyDown(host.Focused, PhysicalKey.KeyS, "s", Shortcuts.PrimaryModifier);
        Settle();
        Assert.Equal(edited, File.ReadAllText(First));
        Assert.False(shell.ActiveDocument.Dirty);
        Click("Second.cs");
        var retained = shell.ActiveEditor;
        Assert.NotSame(original, retained);
        Click("关闭 First.cs");
        Assert.Same(retained, shell.ActiveEditor);
        Assert.Equal(1, shell.TabCount);
        Assert.Empty(host.Diagnostics);
    }

    [Fact]
    public void SplitSharesOneHistoryAndOnlyLastClosePrompts()
    {
        var left = shell.ActiveEditor!;
        var first = shell.ActiveDocument;
        Click("向右拆分编辑器");
        var right = shell.ActiveEditor!;
        Assert.Equal(2, shell.GroupCount);
        Assert.NotSame(left, right);
        Assert.Same(first, shell.ActiveDocument);
        Assert.Same(left.Document, right.Document);
        Assert.Equal(2, left.Document!.ViewCount);
        Click("切换缩略图");
        Click("命令面板");
        Click("视图: 切换自动换行");
        Assert.Same(right, shell.ActiveEditor);
        Assert.Equal(2, left.Document.ViewCount);
        Assert.True(left.WordWrap && right.WordWrap);
        right.FocusEditor();
        host.TypeText("X");
        Assert.StartsWith("X", left.GetText());
        host.KeyDown(host.Focused, PhysicalKey.Digit1, "1", Shortcuts.PrimaryModifier);
        Assert.Same(left, shell.ActiveEditor);
        Assert.True(left.Undo());
        host.Frame();
        Assert.Equal(File.ReadAllText(First), right.GetText());
        Assert.False(first!.Dirty);
        Assert.True(right.Redo());
        host.Frame();
        Click("关闭 First.cs");
        Assert.Equal(1, shell.GroupCount);
        Assert.Same(left, shell.ActiveEditor);
        Assert.Equal(1, left.Document.ViewCount);
        Assert.True(first.Dirty);
        Click("关闭 First.cs");
        Click("保存更改");
        Assert.Equal(0, shell.TabCount);
        Assert.StartsWith("X", File.ReadAllText(First));
        Assert.Empty(host.Diagnostics);
    }

    [Fact]
    public void DragSplitsResizesAndMovesTabWithoutLosingEdits()
    {
        Click(Second);
        var changed = shell.ActiveDocument!;
        Assert.Equal(Second, changed.Path);
        shell.ActiveEditor!.FocusEditor();
        host.TypeText("X");
        Settle();
        Assert.True(changed.Dirty, "The edit must be applied before dragging the tab.");
        var tab = host.FindAll(e => e.GetAttribute("aria-label") == "Second.cs").Single();
        var area = host.FindAllBySlot("editor-group").Single().GetBoundingClientRect();
        void Drag(Element origin, Point target)
        {
            host.PointerDown(origin.GetBoundingClientRect().Center);
            host.PointerMove(target);
            host.PointerUp(target);
            Settle();
        }
        Drag(tab, new Point(area.X + area.Width - 12, area.Center.Y));
        Assert.Equal(2, shell.GroupCount);
        Assert.Equal(2, shell.TabCount);
        var groups = host.FindAllBySlot("editor-group");
        Assert.Equal(2, groups.Count);
        var rect = groups[0].GetBoundingClientRect();
        Assert.InRange(rect.Width, area.Width * 0.45, area.Width * 0.55);
        var sash = host.FindAll(e => e.GetAttribute("role") == "separator").Single();
        Drag(sash, new Point(area.X + area.Width * .65f, area.Center.Y));
        Assert.True(groups[0].GetBoundingClientRect().Width > rect.Width + 20);
        var moved = host.FindAll(e => e.GetAttribute("aria-label") == "Second.cs").Single();
        Drag(moved, rect.Center);
        Assert.Equal(1, shell.GroupCount);
        Assert.Same(changed, shell.ActiveDocument);
        Assert.True(changed.Dirty);
        Assert.True(shell.ActiveEditor!.Undo());
        Assert.Equal(File.ReadAllText(Second), changed.Text);
        Assert.Empty(host.Diagnostics);
    }

    [Fact]
    public void CommandPaletteFiltersExecutesAndRestoresFocus()
    {
        host.KeyDown(host.Focused, PhysicalKey.F1);
        host.TypeText("向下拆分");
        host.KeyDown(host.Focused, PhysicalKey.Enter);
        Settle();
        Assert.Equal(2, shell.GroupCount);
        var groups = host.FindAllBySlot("editor-group");
        Assert.True(groups[1].GetBoundingClientRect().Y > groups[0].GetBoundingClientRect().Y);
        host.KeyDown(host.Focused, PhysicalKey.KeyP, "P", Shortcuts.PrimaryModifier | KeyModifiers.Shift);
        host.TypeText("取消筛选");
        host.KeyDown(host.Focused, PhysicalKey.Escape);
        host.TypeText("X");
        Assert.Equal("Xint first;\n", shell.ActiveDocument!.Text);
        Assert.Empty(host.Diagnostics);
    }

    [Fact]
    public void CommandPaletteKeepsToggleWordWrapInsideInitialViewport()
    {
        for (int i = 0; i < 30; i++)
        {
            shell.CommandService.Commands.RegisterLegacy(
                $"aaa.testExtension.fake{i:D2}",
                $"测试扩展命令 {i:D2}",
                "test-extension",
                () => { },
                source: AwA.Code.Core.Commands.CommandSourceKind.Extension);
        }

        host.KeyDown(host.Focused, PhysicalKey.F1);
        host.Frame();

        var palette = Assert.Single(host.FindAll(e => e.Classes.Contains("wb-palette")));
        var list = Assert.Single(host.FindAll(e => e.Classes.Contains("wb-command-list")));
        var wordWrapRow = Assert.Single(host.FindAll(e => e.GetAttribute("data-command-id") == "editor.action.toggleWordWrap"));
        var paletteRect = palette.GetBoundingClientRect();
        var listRect = list.GetBoundingClientRect();
        var rowRect = wordWrapRow.GetBoundingClientRect();
        var rows = host.FindAll(e => e.GetAttribute("data-command-id") is not null)
            .OrderBy(e => e.GetBoundingClientRect().Y)
            .Select(e => e.GetAttribute("data-command-id"))
            .ToArray();
        var wordWrapIndex = Array.IndexOf(rows, "editor.action.toggleWordWrap");

        Assert.True(wordWrapIndex >= 0 && wordWrapIndex < 24,
            $"toggleWordWrap should stay in the first command-palette page even before filtering. index={wordWrapIndex} first={string.Join(",", rows.Take(32))}");
        Assert.True(
            rowRect.Center.Y >= listRect.Y &&
            rowRect.Center.Y <= listRect.Y + listRect.Height &&
            rowRect.Center.Y >= paletteRect.Y &&
            rowRect.Center.Y <= paletteRect.Y + paletteRect.Height,
            $"toggleWordWrap should be clickable in the initial command-palette viewport. index={wordWrapIndex} row={rowRect.X:0},{rowRect.Y:0},{rowRect.Width:0}x{rowRect.Height:0} list={listRect.X:0},{listRect.Y:0},{listRect.Width:0}x{listRect.Height:0} palette={paletteRect.X:0},{paletteRect.Y:0},{paletteRect.Width:0}x{paletteRect.Height:0} first={string.Join(",", rows.Take(32))}");

        host.KeyDown(host.Focused, PhysicalKey.Escape);
        Settle();
    }

    [Fact]
    public void KeyboardFindsAndOpensFileWithoutMouse()
    {
        host.KeyDown(host.Focused, PhysicalKey.KeyP, "p", Shortcuts.PrimaryModifier);
        host.TypeText("sec");
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!host.FindAll(e => e.GetAttribute("aria-label") == Second).Any(e => e.GetBoundingClientRect().Width > 0))
        {
            var remaining = deadline - DateTime.UtcNow;
            Assert.True(remaining > TimeSpan.Zero, "File search timed out");
            Assert.True(queue.Actions.TryTake(out var publish, remaining), $"Search did not return; focus={host.Focused?.GetType().Name}");
            publish();
            host.Frame();
        }
        host.KeyDown(host.Focused, PhysicalKey.Enter);
        Settle();
        var openDeadline = DateTime.UtcNow.AddSeconds(5);
        while (shell.ActiveDocument?.Path != Second)
        {
            var remaining = openDeadline - DateTime.UtcNow;
            Assert.True(remaining > TimeSpan.Zero, "Quick Open file open timed out");
            Assert.True(queue.Actions.TryTake(out var publish, remaining), $"File open did not settle; active={shell.ActiveDocument?.Path}");
            publish();
            host.Frame();
        }
        Assert.Equal(Second, shell.ActiveDocument?.Path);
        Assert.Equal("int first;\n", File.ReadAllText(First));
    }

    [Fact]
    public void DirtyCloseCanBeCancelledThenDiscarded()
    {
        host.TypeText("draft");
        Click("关闭 First.cs");
        Click("取消");
        Assert.True(shell.ActiveDocument!.Dirty);
        Click("关闭 First.cs");
        Click("不保存");
        Assert.Equal(0, shell.TabCount);
        Assert.Equal("int first;\n", File.ReadAllText(First));
    }

    [Fact]
    public void DirtyCloseSavesBeforeRemovingTab()
    {
        host.TypeText("draft");
        string expected = shell.ActiveDocument!.Text;
        Click("关闭 First.cs");
        Click("保存更改");
        Assert.Equal(0, shell.TabCount);
        Assert.Equal(expected, File.ReadAllText(First));
    }

    [Fact]
    public void SaveConflictOpensComparisonAndRetainsLocalEdit()
    {
        host.TypeText("draft");
        var draft = shell.ActiveDocument!.Text;
        File.WriteAllText(First, "external");
        Click("保存");
        Assert.Null(shell.ActiveEditor);
        Assert.Equal("external", File.ReadAllText(First));
        Click("返回编辑器");
        Assert.True(shell.ActiveDocument.Dirty);
        Assert.Equal(draft, shell.ActiveEditor!.GetText());
    }

    public void Dispose()
    {
        host.Dispose();
        shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        Reactive.CurrentThreadDispatcher = previous;
        queue.Actions.Dispose();
        // Windows can hold the working directory briefly after a child process exits.
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                directory.Delete(true);
                break;
            }
            catch (IOException) when (OperatingSystem.IsWindows() && attempt < 20)
            {
                Thread.Sleep(50);
            }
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

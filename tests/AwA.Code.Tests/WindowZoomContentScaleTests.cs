using System.Collections.Concurrent;
using System.Text;
using AwA.Arc;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.Text.Testing;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

/// <summary>
/// GitHub issue #6: <c>window.zoomLevel</c> (Ctrl+= / Ctrl+- / Ctrl+0) must scale the entire workbench, not only the
/// code editor and whatever inherits the root font size. The workbench applies the zoom once, through
/// <see cref="UIHost.ContentScale"/>, so every px value (sidebar, tabs, status bar, Markdown preview, overlays) scales
/// together and nothing is scaled twice.
/// </summary>
[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class WindowZoomContentScaleTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-window-zoom-");

    [Theory]
    [InlineData(0, 1.0)]
    [InlineData(1, 1.1)]
    [InlineData(2, 1.21)]
    [InlineData(-1, 0.909)]
    [InlineData(3, 1.331)]
    [InlineData(9, 1.331)]
    [InlineData(-9, 0.751)]
    [InlineData(double.NaN, 1.0)]
    public void ZoomLevelToScale_MatchesTenPercentSteps_AndClamps(double level, double expected) =>
        Assert.Equal(expected, Workbench.ZoomLevelToScale(level), 3);

    [Fact]
    public Task WindowZoom_ScalesTheWholeWindowThroughHostContentScale_WithoutDoubleScalingTheEditor() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profileDir = Path.Combine(tempRoot.FullName, "profile");
            var wsDir = Path.Combine(tempRoot.FullName, "workspace");
            Directory.CreateDirectory(profileDir);
            Directory.CreateDirectory(wsDir);
            var codeFile = Path.Combine(wsDir, "App.cs");
            File.WriteAllText(codeFile, "public class App { }\n", Utf8NoBom);
            File.WriteAllText(
                Path.Combine(profileDir, "settings.json"),
                """
                {
                  "editor.fontSize": 14,
                  "window.zoomLevel": 0
                }
                """,
                Utf8NoBom);

            ArcControls.Register();
            ArcTheme.Register();
            using var window = new TestWindow(new Size(1360, 840), renderScale: 2.0);
            using var backend = new SoftwareRenderBackend();
            using var host = new UIHost(window, backend, new TestTextEngine(), ui);
            ArcTheme.Attach(host.Root);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = codeFile,
                ProfileDirectory = profileDir,
                DisplayLocaleOverride = "en",
                IsWorkspaceTrusted = true,
                DisableConfigurationWatching = true,
                DisableExtensionHost = true,
                UseCustomWindowChrome = true,
                UseMacWindowControlsOverride = false,
                ShowResizeGripsOverride = true,
                ConfigurationDebounceDelay = TimeSpan.FromMilliseconds(20),
            });
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.PumpWhileWaitingAsync(host, shell.ReloadConfigurationAsync());

            Assert.Equal(1.0, host.ContentScale);
            Assert.Equal(new Size(1360, 840), host.Pipeline.Viewport);
            Assert.Equal(2f, host.Pipeline.Scale);
            Assert.Equal(14, shell.ActiveEditor!.FontSize);
            Assert.Equal(4f, GripThickness(host, "window-resize-n"), 2);
            Assert.Equal(14f, GripThickness(host, "window-resize-nw"), 2);

            // Ctrl+= twice: zoom level 2 => 1.21x for the whole window.
            await ui.PumpWhileWaitingAsync(host, shell.DispatchCommandAsync("workbench.action.zoomIn", AwA.Code.Core.Commands.CommandOrigin.Keybinding).AsTask());
            await ui.PumpWhileWaitingAsync(host, shell.DispatchCommandAsync("workbench.action.zoomIn", AwA.Code.Core.Commands.CommandOrigin.Keybinding).AsTask());
            await ui.WaitUntilAsync(host, () => Math.Abs(host.ContentScale - 1.21) < 1e-9);

            Assert.Equal(2.0, shell.EffectiveZoomLevelOnUi, 3);
            Assert.Equal(1360 / 1.21, host.Pipeline.Viewport.Width, 2);
            Assert.Equal(840 / 1.21, host.Pipeline.Viewport.Height, 2);
            Assert.Equal(2 * 1.21, host.Pipeline.Scale, 4);
            Assert.Equal(2 * 1.21, host.EffectiveRenderScale, 6);

            var wbRoot = FindAll(host.Root.RootElement, e => e.Classes.Contains("wb-root")).First();
            Assert.Equal("2", wbRoot.GetAttribute("data-zoom-level"));
            Assert.Equal("1.21", wbRoot.GetAttribute("data-zoom-scale"));
            // The zoom is no longer emulated through the root font size (that only reached text inheriting it,
            // e.g. Open Editors) and the editor font is not multiplied a second time on top of the host scale.
            Assert.Equal(13f, wbRoot.ComputedStyle!.FontSize);
            Assert.Equal(14, shell.ActiveEditor!.FontSize);
            // Window resize grips stand in for the native frame and keep their on-screen size.
            Assert.Equal(4 / 1.21, GripThickness(host, "window-resize-n"), 1);
            Assert.Equal(14 / 1.21, GripThickness(host, "window-resize-nw"), 1);

            // Window-space pointer input is mapped into workbench content coordinates.
            Assert.Equal(new Point(121, 242), host.ContentToWindow(new Point(100, 200)));
            Assert.Equal(new Point(100, 200), host.WindowToContent(new Point(121, 242)));

            // Ctrl+0 restores 1:1.
            await ui.PumpWhileWaitingAsync(host, shell.DispatchCommandAsync("workbench.action.zoomReset", AwA.Code.Core.Commands.CommandOrigin.Keybinding).AsTask());
            await ui.WaitUntilAsync(host, () => host.ContentScale == 1.0);
            Assert.Equal(new Size(1360, 840), host.Pipeline.Viewport);
            Assert.Equal(2f, host.Pipeline.Scale);
            Assert.Equal(14, shell.ActiveEditor!.FontSize);

            await shell.BeginTeardownAsync();
        });

    private static float GripThickness(UIHost host, string slot) =>
        FindAll(host.Root.RootElement, e => e.GetAttribute("data-slot") == slot).Single().BoundingRect.Height;

    private static IEnumerable<Element> FindAll(Element root, Func<Element, bool> predicate)
    {
        if (predicate(root)) yield return root;
        for (int i = 0; i < root.Children.Count; i++)
            foreach (var match in FindAll(root.Children[i], predicate))
                yield return match;
    }

    public void Dispose()
    {
        try
        {
            if (tempRoot.Exists)
                tempRoot.Delete(recursive: true);
        }
        catch
        {
        }
    }

    /// <summary>Minimal in-memory window: a software framebuffer surface with a fixed client size and DPI scale.</summary>
    private sealed class TestWindow : WindowImpl
    {
        private readonly FramebufferSurface surface;

        public TestWindow(Size clientSize, double renderScale)
        {
            ClientSize = clientSize;
            RenderScale = renderScale;
            surface = new FramebufferSurface(this);
        }

        public override NativeSurface Surface => surface;
        public override Size ClientSize { get; }
        public override double RenderScale { get; }
        public override void Show() { }
        public override void Close() { }
        public override void SetTitle(string title) { }
        public override void RequestFrame() { }

        public override void Dispose()
        {
            surface.Dispose();
            base.Dispose();
        }

        private sealed class FramebufferSurface(TestWindow owner) : NativeSurface, IFramebufferSurface, IDisposable
        {
            private Bitmap? bitmap;

            public override PixelSize Size => PixelSize.FromSize(owner.ClientSize, owner.RenderScale);
            public override double Scale => owner.RenderScale;

            public ILockedFramebuffer Lock()
            {
                if (bitmap is null || bitmap.Size != Size)
                {
                    bitmap?.Dispose();
                    bitmap = new Bitmap(Size);
                }
                return new Locked(bitmap);
            }

            public void Dispose() => bitmap?.Dispose();

            private sealed class Locked(Bitmap target) : ILockedFramebuffer
            {
                public IntPtr Address => target.Address;
                public PixelSize Size => target.Size;
                public int RowBytes => target.RowBytes;
                public PixelFormat Format => target.Format;
                public void Dispose() { }
            }
        }
    }

    private static Task RunOnSingleUiThreadAsync(Func<SingleThreadUiRunner, Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var runner = new SingleThreadUiRunner();
            try
            {
                var task = body(runner);
                runner.PumpContinuationsUntilDone(task);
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
            Name = "AwA.Code.WindowZoom.UiTest",
        };
        thread.Start();
        return tcs.Task;
    }

    private sealed class SingleThreadUiRunner : IDispatcher, IDisposable
    {
        private readonly int uiThreadId = Environment.CurrentManagedThreadId;
        private readonly BlockingCollection<Action> uiQueue = new();
        private readonly IDispatcher? previousDispatcher;
        private readonly SynchronizationContext? previousSyncCtx;
        private readonly QueueSynchronizationContext syncContext;
        private UIHost? activeHost;

        public SingleThreadUiRunner()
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
                    activeHost?.RunFrame();
                });
            }
            catch (InvalidOperationException)
            {
            }
        }

        public async Task PumpWhileWaitingAsync(UIHost host, Task task, TimeSpan? timeout = null)
        {
            activeHost = host;
            await task.WaitAsync(timeout ?? TimeSpan.FromSeconds(10));
            await YieldOnUiAsync();
            host.RunFrame();
        }

        public async Task WaitUntilAsync(UIHost host, Func<bool> condition, TimeSpan? timeout = null)
        {
            activeHost = host;
            var deadline = Environment.TickCount64 + (long)(timeout ?? TimeSpan.FromSeconds(6)).TotalMilliseconds;
            while (Environment.TickCount64 < deadline)
            {
                await YieldOnUiAsync();
                host.RunFrame();
                if (condition())
                    return;
                await Task.Delay(15);
            }
            await YieldOnUiAsync();
            host.RunFrame();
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

using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.Text.Testing;
using AwAUI.UI;

namespace AwA.Arc.Tests;

internal sealed partial class ArcTestHostRoot : Component
{
    public Func<Node>? Render { get; set; }

    protected override Node Build() => Render?.Invoke() ?? new Fragment();
}

/// <summary>
/// Headless AwAUI + AwA.Arc integration test host wrapping <see cref="UIRoot"/>, <see cref="RenderPipeline"/>,
/// <see cref="ManualUIClock"/>, <see cref="SoftwareRenderBackend"/>, and <see cref="TestTextEngine"/>.
/// </summary>
public sealed class ArcTestHost : IDisposable
{
    private TimeSpan _inputTime;
    private bool _disposed;

    public UIRoot Root { get; }
    public RenderPipeline Pipeline { get; }
    public ManualUIClock Clock { get; }
    public SoftwareRenderBackend Backend { get; }
    public List<UIDiagnostic> Diagnostics { get; } = new();

    public ArcTestHost(float width = 960f, float height = 720f, float scale = 1f, bool resetTheme = true)
    {
        ArcControls.Register();
        ArcTheme.Register();
        if (resetTheme)
        {
            ArcThemeManager.Apply(ArcThemeState.Default);
        }

        Pipeline = new RenderPipeline(new TestTextEngine())
        {
            IncludeAppStyleSheets = true,
        };
        Pipeline.SetViewport(new Size(width, height), scale);

        Clock = new ManualUIClock();
        Backend = new SoftwareRenderBackend();
        Root = new UIRoot
        {
            Pipeline = Pipeline,
            Clock = Clock,
        };
        Root.SnapshotProvider = scaleOverride => CaptureSnapshotCore(scaleOverride);
        Root.ElementSnapshotProvider = (element, scaleOverride) => CaptureElementSnapshotCore(element, scaleOverride);
        Root.SubtreeSnapshotProvider = (element, scaleOverride, clear, exclude) => CaptureSubtreeSnapshotCore(element, scaleOverride, clear, exclude);
        Root.Diagnostic += Diagnostics.Add;

        ArcTheme.Attach(Root);
    }

    public Element? Focused => Root.FocusManager.FocusedElement;

    /// <summary>Mounts a static <see cref="Node"/> tree and executes initial frames.</summary>
    public void Mount(Node node)
    {
        ArgumentNullException.ThrowIfNull(node);
        Root.Mount(node);
        Frame();
    }

    /// <summary>Mounts a dynamic render delegate inside a host component and executes initial frames.</summary>
    public void Mount(Func<Node> render)
    {
        ArgumentNullException.ThrowIfNull(render);
        Root.Mount(new ArcTestHostRoot { Render = render });
        Frame();
    }

    /// <summary>Updates the viewport dimensions and executes layout/paint frames.</summary>
    public void Layout(float width, float height, float scale = 1f)
    {
        Pipeline.SetViewport(new Size(width, height), scale);
        Frame();
    }

    /// <summary>Runs frames until no work remains (up to 20 frames).</summary>
    public void Frame()
    {
        for (int i = 0; i < 20; i++)
        {
            Root.RunFrame();
            if (!Root.NeedsFrame)
            {
                return;
            }
        }
    }

    /// <summary>Rasterizes the current frame using <see cref="SoftwareRenderBackend"/> into a standalone <see cref="Bitmap"/>.</summary>
    public Bitmap RenderBitmap(Color? clear = null)
    {
        Frame();
        return CaptureSnapshotCore(null, clear ?? Color.White);
    }

    /// <summary>Rasterizes the current frame and writes a PNG file to <paramref name="outputPath"/> for visual inspection.</summary>
    public void SavePng(string outputPath, Color? clear = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        string? dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        using var bmp = RenderBitmap(clear);
        File.WriteAllBytes(outputPath, AwAUI.Imaging.PngCodec.Encode(bmp));
    }

    private Bitmap CaptureSnapshotCore(float? scaleOverride, Color? clear = null)
    {
        float effectiveScale = scaleOverride is > 0f ? scaleOverride.Value : Pipeline.Scale;
        var px = PixelSize.FromSize(Pipeline.Viewport, effectiveScale);
        using var target = (BitmapRenderTarget)Backend.CreateOffscreenTarget(px, effectiveScale);
        target.Render(Pipeline.Frame, new RenderOptions(clear ?? Color.White, visualSlots: Pipeline.VisualSlots));
        var copy = new Bitmap(px);
        target.Bitmap.CopyTo(copy);
        return copy;
    }

    private Bitmap? CaptureElementSnapshotCore(Element element, float? scaleOverride, Color? clear = null)
    {
        if (element is null)
        {
            return null;
        }
        var rect = element.GetBoundingClientRect();
        var viewport = new Rect(0, 0, Pipeline.Viewport.Width, Pipeline.Viewport.Height);
        var region = rect.IsFinite ? rect.Intersect(viewport) : Rect.Empty;
        if (region.IsEmpty)
        {
            return null;
        }
        float effectiveScale = scaleOverride is > 0f ? scaleOverride.Value : Pipeline.Scale;
        var px = PixelSize.FromSize(new Size(region.Width, region.Height), effectiveScale);
        if (px.IsEmpty)
        {
            return null;
        }
        using var dc = new DrawingContext(64);
        dc.Translate(-region.X, -region.Y);
        dc.DrawDisplayList(Pipeline.Frame);
        var translated = dc.Finish();
        using var target = (BitmapRenderTarget)Backend.CreateOffscreenTarget(px, effectiveScale);
        target.Render(translated, new RenderOptions(clear ?? Color.White, visualSlots: Pipeline.VisualSlots));
        var copy = new Bitmap(px);
        target.Bitmap.CopyTo(copy);
        return copy;
    }

    private Bitmap? CaptureSubtreeSnapshotCore(Element element, float? scaleOverride, Color? clear, IReadOnlySet<Element>? exclude)
    {
        if (element is null)
        {
            return null;
        }
        var list = Pipeline.TryRecordSubtreeDisplayList(element, exclude, out var bounds);
        if (list is null || list.IsEmpty || bounds.IsEmpty)
        {
            return null;
        }
        float effectiveScale = scaleOverride is > 0f ? scaleOverride.Value : Pipeline.Scale;
        var px = PixelSize.FromSize(new Size(bounds.Width, bounds.Height), effectiveScale);
        if (px.IsEmpty)
        {
            return null;
        }
        using var target = (BitmapRenderTarget)Backend.CreateOffscreenTarget(px, effectiveScale);
        target.Render(list, new RenderOptions(clear ?? Color.Transparent, visualSlots: Pipeline.VisualSlots));
        var copy = new Bitmap(px);
        target.Bitmap.CopyTo(copy);
        return copy;
    }

    public Element? FindById(string id)
    {
        var matches = FindAll(e => string.Equals(e.Id, id, StringComparison.Ordinal));
        return matches.Count > 0 ? matches[0] : null;
    }

    public Element? FindBySlot(string slot)
    {
        var matches = FindAll(e => string.Equals(e.GetAttribute("data-slot"), slot, StringComparison.Ordinal));
        return matches.Count > 0 ? matches[0] : null;
    }

    public List<Element> FindAllBySlot(string slot)
        => FindAll(e => string.Equals(e.GetAttribute("data-slot"), slot, StringComparison.Ordinal));

    public List<Element> FindAll(Func<Element, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        var result = new List<Element>();
        var stack = new Stack<Element>();
        stack.Push(Root.RootElement);
        while (stack.Count > 0)
        {
            var e = stack.Pop();
            if (predicate(e))
            {
                result.Add(e);
            }
            for (int i = e.Children.Count - 1; i >= 0; i--)
            {
                stack.Push(e.Children[i]);
            }
        }
        return result;
    }

    public void Click(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        ClickAt(element.GetBoundingClientRect().Center);
    }

    public void ClickAt(Point point)
    {
        Root.Input.DispatchPointer(Pointer(RawPointerEventType.Move, point, PointerButtons.None, PointerButtons.None));
        Root.Input.DispatchPointer(Pointer(RawPointerEventType.Down, point, PointerButtons.Left, PointerButtons.Left));
        Root.Input.DispatchPointer(Pointer(RawPointerEventType.Up, point, PointerButtons.Left, PointerButtons.None));
        Frame();
    }

    public void MoveTo(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        MoveTo(element.GetBoundingClientRect().Center);
    }

    public void MoveTo(Point point)
    {
        Root.Input.DispatchPointer(Pointer(RawPointerEventType.Move, point, PointerButtons.None, PointerButtons.None));
        Frame();
    }

    public void PointerDown(Point point, PointerButtons button = PointerButtons.Left, KeyModifiers mods = KeyModifiers.None)
    {
        Root.Input.DispatchPointer(Pointer(RawPointerEventType.Move, point, PointerButtons.None, PointerButtons.None, mods));
        Root.Input.DispatchPointer(Pointer(RawPointerEventType.Down, point, button, button, mods));
        Frame();
    }

    public void PointerMove(Point point, PointerButtons buttons = PointerButtons.Left, KeyModifiers mods = KeyModifiers.None)
    {
        Root.Input.DispatchPointer(Pointer(RawPointerEventType.Move, point, PointerButtons.None, buttons, mods));
        Frame();
    }

    public void PointerUp(Point point, PointerButtons button = PointerButtons.Left, KeyModifiers mods = KeyModifiers.None)
    {
        Root.Input.DispatchPointer(Pointer(RawPointerEventType.Up, point, button, PointerButtons.None, mods));
        Frame();
    }

    public void TypeText(string text)
    {
        _inputTime += TimeSpan.FromMilliseconds(16);
        Root.Input.DispatchTextInput(text);
        Frame();
    }

    public void KeyDown(Element? element, PhysicalKey key, string? logical = null, KeyModifiers mods = KeyModifiers.None)
    {
        if (element is not null && !ReferenceEquals(Focused, element))
        {
            element.Focus();
            Frame();
        }

        _inputTime += TimeSpan.FromMilliseconds(16);
        string resolvedLogical = logical ?? DefaultLogicalKey(key);
        Root.Input.DispatchKey(new RawKeyEvent(RawKeyEventType.Down, key, mods, false, 0, _inputTime, resolvedLogical));
        Root.Input.DispatchKey(new RawKeyEvent(RawKeyEventType.Up, key, mods, false, 0, _inputTime, resolvedLogical));
        Frame();
    }

    public void KeyDown(Element? element, string key, KeyModifiers mods = KeyModifiers.None)
    {
        ArgumentNullException.ThrowIfNull(key);
        var physical = MapPhysicalKey(key);
        KeyDown(element, physical, key, mods);
    }

    /// <summary>Advances the manual clock by <paramref name="ms"/> milliseconds and runs pending UI frames.</summary>
    public void AdvanceClock(double ms)
    {
        var delta = TimeSpan.FromMilliseconds(ms);
        Clock.Advance(delta);
        if (Clock.Now > _inputTime)
        {
            _inputTime = Clock.Now;
        }
        Frame();
    }

    public static int CountNonColorPixels(Bitmap bitmap, Color background, byte tolerance = 2)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        byte bgR = (byte)Math.Clamp((int)MathF.Round(background.R * 255f), 0, 255);
        byte bgG = (byte)Math.Clamp((int)MathF.Round(background.G * 255f), 0, 255);
        byte bgB = (byte)Math.Clamp((int)MathF.Round(background.B * 255f), 0, 255);

        int count = 0;
        for (int y = 0; y < bitmap.Height; y++)
        {
            var row = bitmap.GetRow(y);
            for (int x = 0; x < row.Length; x += 4)
            {
                byte r = bitmap.Format == PixelFormat.Bgra8888 ? row[x + 2] : row[x];
                byte g = row[x + 1];
                byte b = bitmap.Format == PixelFormat.Bgra8888 ? row[x] : row[x + 2];
                if (Math.Abs(r - bgR) > tolerance || Math.Abs(g - bgG) > tolerance || Math.Abs(b - bgB) > tolerance)
                {
                    count++;
                }
            }
        }
        return count;
    }

    public static int CountDifferentPixels(Bitmap a, Bitmap b, byte tolerance = 2)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        if (a.Width != b.Width || a.Height != b.Height)
        {
            throw new ArgumentException("Bitmaps must have identical dimensions.");
        }

        int diff = 0;
        for (int y = 0; y < a.Height; y++)
        {
            var rowA = a.GetRow(y);
            var rowB = b.GetRow(y);
            for (int x = 0; x < rowA.Length; x += 4)
            {
                if (Math.Abs(rowA[x] - rowB[x]) > tolerance ||
                    Math.Abs(rowA[x + 1] - rowB[x + 1]) > tolerance ||
                    Math.Abs(rowA[x + 2] - rowB[x + 2]) > tolerance ||
                    Math.Abs(rowA[x + 3] - rowB[x + 3]) > tolerance)
                {
                    diff++;
                }
            }
        }
        return diff;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        Root.Unmount();
        Backend.Dispose();
    }

    private RawPointerEvent Pointer(RawPointerEventType type, Point p, PointerButtons changed, PointerButtons buttons, KeyModifiers mods = KeyModifiers.None)
    {
        _inputTime += TimeSpan.FromMilliseconds(16);
        return new RawPointerEvent(type, PointerType.Mouse, 1, p, changed, buttons, mods, _inputTime);
    }

    private static string DefaultLogicalKey(PhysicalKey key) => key switch
    {
        PhysicalKey.ArrowLeft => "ArrowLeft",
        PhysicalKey.ArrowRight => "ArrowRight",
        PhysicalKey.ArrowUp => "ArrowUp",
        PhysicalKey.ArrowDown => "ArrowDown",
        PhysicalKey.Enter => "Enter",
        PhysicalKey.Escape => "Escape",
        PhysicalKey.Backspace => "Backspace",
        PhysicalKey.Tab => "Tab",
        PhysicalKey.Space => " ",
        PhysicalKey.Home => "Home",
        PhysicalKey.End => "End",
        PhysicalKey.PageUp => "PageUp",
        PhysicalKey.PageDown => "PageDown",
        PhysicalKey.Comma => ",",
        _ => key.ToString(),
    };

    private static PhysicalKey MapPhysicalKey(string key) => key switch
    {
        "ArrowLeft" => PhysicalKey.ArrowLeft,
        "ArrowRight" => PhysicalKey.ArrowRight,
        "ArrowUp" => PhysicalKey.ArrowUp,
        "ArrowDown" => PhysicalKey.ArrowDown,
        "Enter" => PhysicalKey.Enter,
        "Escape" => PhysicalKey.Escape,
        "Backspace" => PhysicalKey.Backspace,
        "Tab" => PhysicalKey.Tab,
        " " or "Space" => PhysicalKey.Space,
        "Home" => PhysicalKey.Home,
        "End" => PhysicalKey.End,
        "PageUp" => PhysicalKey.PageUp,
        "PageDown" => PhysicalKey.PageDown,
        "," => PhysicalKey.Comma,
        _ => PhysicalKey.Unknown,
    };
}

using System.Runtime.InteropServices;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;

namespace AwA.Code.Desktop;

/// <summary>One paint-only layer over the welcome mesh. Navigation never resets the field.</summary>
internal sealed partial class FirstRunParticles : Component
{
    private const long FrameTicks = TimeSpan.TicksPerSecond / 60;
    private readonly Ref<Element> surface = new();
    private IDisposable? pendingFrame;
    private TimeSpan? start;
    private Action? frameCallback;
    private Bitmap? layer;
    private List<Spark>? sparks;

    public bool Animated { get; set; }
    public bool Light { get; set; }

    protected override Node Build()
    {
        if (Animated && Root?.Clock is { } clock)
        {
            start ??= clock.Now;
            ScheduleFrame();
        }
        else
        {
            Stop();
        }

        var canvas = new DrawingSurface(Paint)
        {
            Ref = surface,
            Class = "wb-first-run-particles",
            Style = "position:absolute;display:block;left:0;top:0;right:0;bottom:0;width:100%;height:100%;pointer-events:none;",
            PaintVersion = (Animated ? 2 : 0) + (Light ? 1 : 0),
        };
        canvas.Attributes["data-slot"] = "first-run-particles";
        canvas.Attributes["aria-hidden"] = "true";
        return canvas;
    }

    protected override void OnUnmount()
    {
        Stop();
        layer?.Dispose();
        layer = null;
        sparks = null;
    }

    private void Stop()
    {
        pendingFrame?.Dispose();
        pendingFrame = null;
        start = null;
    }

    private void ScheduleFrame()
    {
        if (pendingFrame is not null || start is not { } origin || Root?.Clock is not { } clock)
            return;

        // Anchor deadlines to the cycle: a late callback skips missed frames without
        // slowing the animation or queuing a burst of catch-up paints.
        long delay = FrameTicks - (clock.Now - origin).Ticks % FrameTicks;
        if (delay < FrameTicks / 2) delay += FrameTicks;
        pendingFrame = clock.Schedule(TimeSpan.FromTicks(delay), frameCallback ??= Tick);
    }

    private void Tick()
    {
        pendingFrame = null;
        if (!Animated || surface.Current is not DrawingSurfaceElement canvas)
            return;
        canvas.InvalidatePaint();
        ScheduleFrame();
    }

    private readonly record struct Spark(float X, float Y, float Phase, float Orbit, float Size, float WaveOffset, Color Color);

    // Use the shipped mark as the target field, including the shading of its folds.
    private static List<Spark> SampleLogo()
    {
        using var bitmap = AppBranding.DecodeLogo();
        if (bitmap is null) return [];

        const int grid = 112;
        var random = new Random(731);
        List<Spark> sparks = [with(capacity: 4096)];
        for (int y = 0; y < grid; y++)
        {
            for (int x = 0; x < grid; x++)
            {
                float u = (x + 0.12f + 0.76f * random.NextSingle()) / grid;
                float v = (y + 0.12f + 0.76f * random.NextSingle()) / grid;
                var color = bitmap.GetPixel((int)(u * bitmap.Width), (int)(v * bitmap.Height));
                if (color.A < 0.5f) continue;
                float phase = random.NextSingle() * MathF.Tau;
                float offset = 0.36f * MathF.Sin(phase) - 2.1f * (u - 0.5f);
                sparks.Add(new Spark(u - 0.5f, v - 0.5f, phase,
                    random.NextSingle(), random.NextSingle(), offset, color));
            }
        }
        return sparks;
    }

    private void Paint(DrawingSurfacePaintContext context)
    {
        var box = context.ContentBox;
        float scale = MathF.Min(box.Width * 0.78f, box.Height * 0.92f);
        if (!(scale > 0) || !float.IsFinite(box.Width) || !float.IsFinite(box.Height)) return;

        const double cycleSeconds = 7;
        float cycle = start is { } origin && Root?.Clock is { } clock
            ? MathF.Tau * (float)(((clock.Now - origin).TotalSeconds % cycleSeconds) / cycleSeconds)
            : MathF.PI;
        // Draw all particles into one reusable layer. FillCircle records a separate
        // vector path per disc, including both rings of each glow.
        const int maxSide = 640;
        float density = MathF.Min(context.Scale, maxSide / MathF.Max(box.Width, box.Height));
        int width = Math.Clamp((int)MathF.Round(box.Width * density), 1, maxSide);
        int height = Math.Clamp((int)MathF.Round(box.Height * density), 1, maxSide);
        if (layer is null || layer.Width != width || layer.Height != height)
        {
            layer?.Dispose();
            layer = new Bitmap(new PixelSize(width, height));
        }
        else
        {
            for (int y = 0; y < height; y++) layer.GetRow(y).Clear();
        }

        float cx = width * 0.5f;
        float cy = height * 0.5f;
        float sweep = 0.67f * MathF.Sin(cycle - MathF.PI);
        float pointScale = Math.Clamp(scale / 340f, 0.5f, 1.2f) * density;
        scale *= density;
        foreach (ref readonly var spark in CollectionsMarshal.AsSpan(sparks ??= SampleLogo()))
        {
            // Stagger release across the mark. A few motes stay loose to soften its silhouette.
            float wave = MathF.Cos(cycle + spark.WaveOffset);
            float t = Math.Clamp((wave + 0.24f) / 1.24f, 0, 1);
            float drift = t * t * (3 - 2 * t);
            float freedom = spark.Orbit * spark.Orbit;
            float scatter = drift * (0.12f + 0.88f * freedom);
            if (spark.Orbit > 0.935f) scatter = 0.18f + 0.82f * scatter;

            // Sweep into the target along curved paths, rather than straight radial spokes.
            var (sin, cos) = MathF.SinCos(spark.Phase + cycle + 1.8f * scatter);
            float x = spark.X + scatter * (0.44f * cos - 0.52f * spark.Y);
            float y = spark.Y + scatter * (0.34f * sin + 0.44f * spark.X);
            float edge = MathF.Min(cx - MathF.Abs(x) * scale,
                cy - MathF.Abs(y) * scale);
            if (edge <= 0) continue;

            float glint = MathF.Max(0, 1 - 9 * MathF.Abs(spark.X - 0.26f * spark.Y - sweep));
            float pulse = 0.5f + 0.5f * MathF.Sin(3 * cycle + spark.Phase);
            float alpha = (0.55f + 0.3f * pulse + 0.15f * glint) * (1 - 0.43f * scatter)
                * MathF.Min(1, edge / (scale * 0.12f));
            float size = pointScale * (0.64f + 0.82f * spark.Size + 0.29f * glint);
            var point = new Point(cx + x * scale, cy + y * scale);
            var ink = spark.Color;
            float flash = 0.36f * glint;
            var tint = Light
                ? new Color(0.02f, ink.G * 0.56f, 0.12f + ink.B * 0.53f)
                : new Color(MathF.Min(1, 0.1f + ink.R * 0.84f + flash), 0.23f + ink.G * 0.77f,
                    MathF.Min(1, 0.22f + ink.B * 0.76f + flash));
            if (spark.Size > 0.86f)
            {
                DrawDisc(layer, point, size * 4.2f, tint, alpha * 0.07f);
                DrawDisc(layer, point, size * 2.1f, tint, alpha * 0.17f);
            }
            DrawDisc(layer, point, size, tint, alpha);
        }
        layer.Invalidate();
        // Nearest preserves the antialiased pixels at native size. A capped layer on
        // a high-DPI display needs linear filtering to keep subpixel motion smooth.
        bool native = MathF.Abs(width - box.Width * context.Scale) < 0.01f
            && MathF.Abs(height - box.Height * context.Scale) < 0.01f;
        context.DrawingContext.DrawImage(layer, box, native ? ImageSampling.Nearest : ImageSampling.Linear);
    }

    // One pixel of antialiasing around a disc, composited into premultiplied RGBA.
    private static void DrawDisc(Bitmap target, Point center, float radius, Color color, float opacity)
    {
        float outer = radius + 0.5f;
        float limit = outer * outer;
        int left = Math.Max(0, (int)(center.X - outer));
        int right = Math.Min(target.Width, (int)MathF.Ceiling(center.X + outer));
        int top = Math.Max(0, (int)(center.Y - outer));
        int bottom = Math.Min(target.Height, (int)MathF.Ceiling(center.Y + outer));
        for (int y = top; y < bottom; y++)
        {
            var row = target.GetRow(y);
            float dy = y + 0.5f - center.Y;
            for (int x = left; x < right; x++)
            {
                float dx = x + 0.5f - center.X;
                float distanceSq = dx * dx + dy * dy;
                if (distanceSq >= limit) continue;
                float alpha = opacity * MathF.Min(1f, outer - MathF.Sqrt(distanceSq));
                float keep = 1f - alpha;
                float add = alpha * 255f;
                var pixel = row.Slice(x * 4, 4);
                pixel[0] = (byte)(pixel[0] * keep + color.R * add + 0.5f);
                pixel[1] = (byte)(pixel[1] * keep + color.G * add + 0.5f);
                pixel[2] = (byte)(pixel[2] * keep + color.B * add + 0.5f);
                pixel[3] = (byte)(pixel[3] * keep + add + 0.5f);
            }
        }
    }
}

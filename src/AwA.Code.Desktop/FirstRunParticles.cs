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
    private List<CircleInstance>? instances;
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
        instances = null;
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

        float halfW = box.Width * 0.5f;
        float halfH = box.Height * 0.5f;
        float cx = box.Left + halfW;
        float cy = box.Top + halfH;
        float sweep = 0.67f * MathF.Sin(cycle - MathF.PI);
        float pointScale = Math.Clamp(scale / 340f, 0.5f, 1.2f);
        var sparkList = sparks ??= SampleLogo();
        var batch = instances ??= new List<CircleInstance>(sparkList.Count + (sparkList.Count >> 2));
        batch.Clear();

        foreach (ref readonly var spark in CollectionsMarshal.AsSpan(sparkList))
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
            float edge = MathF.Min(halfW - MathF.Abs(x) * scale, halfH - MathF.Abs(y) * scale);
            if (edge <= 0) continue;

            float glint = MathF.Max(0, 1 - 9 * MathF.Abs(spark.X - 0.26f * spark.Y - sweep));
            float pulse = 0.5f + 0.5f * MathF.Sin(3 * cycle + spark.Phase);
            float alpha = (0.55f + 0.3f * pulse + 0.15f * glint) * (1 - 0.43f * scatter)
                * MathF.Min(1, edge / (scale * 0.12f));
            float size = pointScale * (0.64f + 0.82f * spark.Size + 0.29f * glint);
            if (!(size > 0f) || !float.IsFinite(size) || !(alpha > 0f) || !float.IsFinite(alpha)) continue;

            var point = new Point(cx + x * scale, cy + y * scale);
            var ink = spark.Color;
            float flash = 0.36f * glint;
            var tint = Light
                ? new Color(0.02f, ink.G * 0.56f, 0.12f + ink.B * 0.53f)
                : new Color(MathF.Min(1, 0.1f + ink.R * 0.84f + flash), 0.23f + ink.G * 0.77f,
                    MathF.Min(1, 0.22f + ink.B * 0.76f + flash));
            if (spark.Size > 0.86f)
            {
                float outerAlpha = alpha * 0.07f;
                if (outerAlpha > 0.02f)
                {
                    var outer = tint.WithAlpha(outerAlpha);
                    if (!outer.IsTransparent) batch.Add(new CircleInstance(point, size * 4.2f, outer));
                }
                float innerAlpha = alpha * 0.17f;
                if (innerAlpha > 0.015f)
                {
                    var inner = tint.WithAlpha(innerAlpha);
                    if (!inner.IsTransparent) batch.Add(new CircleInstance(point, size * 2.1f, inner));
                }
            }
            var core = tint.WithAlpha(alpha);
            if (!core.IsTransparent) batch.Add(new CircleInstance(point, size, core));
        }

        if (batch.Count > 0)
            context.DrawingContext.FillCircles(CollectionsMarshal.AsSpan(batch));
    }
}

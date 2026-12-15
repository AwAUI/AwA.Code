using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;

namespace AwA.Code.Desktop;

/// <summary>One paint-only layer over the welcome mesh. Navigation never resets the field.</summary>
internal sealed partial class FirstRunParticles : Component
{
    private static readonly TimeSpan FrameInterval = TimeSpan.FromSeconds(1.0 / 30);
    private readonly Ref<Element> surface = new();
    private IDisposable? pendingFrame;
    private TimeSpan? start;

    public bool Animated { get; set; }
    public bool Light { get; set; }

    protected override Node Build()
    {
        if (Animated && Root?.Clock is { } clock)
        {
            start ??= clock.Now;
            pendingFrame ??= clock.Schedule(FrameInterval, Tick);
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

    protected override void OnUnmount() => Stop();

    private void Stop()
    {
        pendingFrame?.Dispose();
        pendingFrame = null;
        start = null;
    }

    private void Tick()
    {
        pendingFrame = null;
        if (!Animated || Root?.Clock is not { } clock || surface.Current is not DrawingSurfaceElement canvas)
            return;
        canvas.InvalidatePaint();
        pendingFrame = clock.Schedule(FrameInterval, Tick);
    }

    // Sample the same seeds after a resize. All positions are analytic, so missed frames
    // don't accumulate simulation work or change the density of the two strands.
    private readonly record struct Seed(float X, float Offset, float Depth, float Phase);
    private static readonly Seed[] Seeds = CreateSeeds();

    private static Seed[] CreateSeeds()
    {
        var random = new Random(731);
        var seeds = new Seed[1152];
        for (int i = 0; i < seeds.Length; i++)
            seeds[i] = new(random.NextSingle(), random.NextSingle() * 2 - 1,
                random.NextSingle(), random.NextSingle() * MathF.Tau);
        return seeds;
    }

    private void Paint(DrawingSurfacePaintContext context)
    {
        Rect box = context.ContentBox;
        if (box.Width <= 0 || box.Height <= 0)
            return;

        float time = start is { } origin && Root?.Clock is { } clock ? (float)(clock.Now - origin).TotalSeconds : 0;
        int count = (int)Math.Clamp(box.Width * box.Height / 1024f, 360, Seeds.Length);
        var dc = context.DrawingContext;
        for (int i = 0; i < count; i++)
        {
            ref readonly var particle = ref Seeds[i];
            bool dust = i % 4 == 0;
            float depth = particle.Depth;
            float x = particle.X + time * (dust ? 0.004f : 0.016f) * (1 + 1.8f * depth);
            x -= MathF.Floor(x);
            float phase = particle.Phase + time * (0.8f + depth);
            float y;
            if (dust)
            {
                y = 0.5f + particle.Offset * 0.5f + 0.018f * MathF.Sin(phase);
            }
            else
            {
                // Two intertwined currents crest outside the opaque form, where they stay visible.
                float wave = MathF.Tau * x + 0.12f * MathF.Sin(time * 0.65f);
                float strand = (i & 1) == 0 ? 1 : -1;
                y = 0.5f + 0.385f * MathF.Sin(wave) + strand * 0.044f * MathF.Sin(3 * wave - time)
                    + 0.095f * particle.Offset * particle.Offset * particle.Offset + 0.009f * MathF.Sin(phase);
            }
            float edge = MathF.Min(MathF.Min(x, 1 - x), MathF.Min(y, 1 - y));
            if (edge <= 0) continue;
            float alpha = MathF.Min(1, edge * 22) * (0.38f + 0.27f * MathF.Sin(phase) + 0.28f * depth);
            var color = Light
                ? new Color(0.04f, 0.52f - 0.27f * x, 0.52f + 0.28f * x)
                : new Color(0.32f + 0.44f * x, 1 - 0.2f * x, 0.8f + 0.2f * x);
            var center = new Point(box.Left + x * box.Width, box.Top + y * box.Height);
            float radius = 0.55f + depth * depth * (dust ? 0.8f : 1.35f);
            if (depth > 0.85f)
            {
                dc.FillCircle(center, radius * 3.5f, color.WithAlpha(alpha * 0.06f));
                dc.FillCircle(center, radius * 1.9f, color.WithAlpha(alpha * 0.18f));
            }
            dc.FillCircle(center, radius, color.WithAlpha(alpha));
        }
    }
}

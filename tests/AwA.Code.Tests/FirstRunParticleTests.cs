using AwA.Arc.Tests;
using AwA.Code.Desktop;
using AwAUI.Graphics;
using AwAUI.UI;

namespace AwA.Code.Tests;

public sealed class FirstRunParticleTests
{
    [Theory]
    [InlineData(true, 1f)]
    [InlineData(true, 2f)]
    [InlineData(false, 1f)]
    public void ParticlesRespectMotionAndStopWhenRemoved(bool animated, float scale)
    {
        using var host = new ArcTestHost(500, 380, scale);
        host.Mount(new Div
        {
            Style = "position:relative;width:100%;height:100%;",
            Children = [new FirstRunParticles { Animated = animated }],
        });
        using var first = host.RenderBitmap();
        host.AdvanceClock(17);
        using var next = host.RenderBitmap();
        Assert.Equal(animated, Changed(first, next));

        // A stalled UI thread should resume at the current phase, with no backlog.
        host.AdvanceClock(700);
        using var resumed = host.RenderBitmap();
        Assert.Equal(animated, Changed(next, resumed));
        host.Mount(new Div());
        Assert.Equal(0, host.Clock.PendingCount);
    }

    private static bool Changed(Bitmap a, Bitmap b)
    {
        for (int y = 0; y < a.Height; y++)
            if (!a.GetRow(y).SequenceEqual(b.GetRow(y))) return true;
        return false;
    }
}

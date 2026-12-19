using AwA.Code.Desktop;
using AwAUI.Svg;
using AwAUI.UI;

namespace AwA.Code.Tests;

public sealed class ImagePreviewDimensionsTests
{
    [Theory]
    [InlineData(640, 480, true)]
    [InlineData(0, 480, false)]
    [InlineData(640, -1, false)]
    public void RasterRequiresTwoPositivePixelDimensions(int width, int height, bool valid)
    {
        var payload = new RasterPreviewPayload(ImageSource.FromResource("preview.png"), width, height);
        AssertDimensions(new ImagePreviewLoadResult(payload), valid, width, height);
    }

    [Theory]
    [InlineData(12.5, 9.75, true)]
    [InlineData(-1, 9.75, false)]
    [InlineData(12.5, 0, false)]
    public void SvgPreservesFractionalIntrinsicDimensions(double width, double height, bool valid)
    {
        var document = SvgDocument.Parse("""<svg xmlns="http://www.w3.org/2000/svg" width="12.5" height="9.75"/>""");
        var payload = new SvgPreviewPayload(document, width, height);
        AssertDimensions(new ImagePreviewLoadResult(payload), valid, width, height);
    }

    [Fact]
    public void NonImageStatesHaveNoDimensions()
    {
        AssertDimensions(default, false);
        AssertDimensions(new ImagePreviewLoadResult(new ImagePreviewLoadingState()), false);
        AssertDimensions(new ImagePreviewLoadResult(new PreviewErrorPayload("Decode failed")), false);
    }

    private static void AssertDimensions(ImagePreviewLoadResult state, bool valid, double width = 0, double height = 0)
    {
        Assert.Equal(valid, ImagePreviewView.TryGetNaturalDimensions(state, out double actualWidth, out double actualHeight));
        Assert.Equal(valid ? width : 0, actualWidth);
        Assert.Equal(valid ? height : 0, actualHeight);
    }
}

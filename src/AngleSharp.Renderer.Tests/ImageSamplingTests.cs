namespace AngleSharp.Renderer.Tests;

using AngleSharp;
using AngleSharp.Css;
using SkiaSharp;

public sealed class ImageSamplingTests
{
    [Fact]
    public async Task EnlargedImageUsesSmoothSampling()
    {
        var imageUri = CreateEdgeImageDataUri();
        var bitmap = await RenderAsync($"<img src=\"{imageUri}\" style=\"display:block;width:40px;height:40px\">");

        AssertSmoothEdge(bitmap, 19, 20);
    }

    [Fact]
    public async Task EnlargedBackgroundImageUsesSmoothSampling()
    {
        var imageUri = CreateEdgeImageDataUri();
        var bitmap = await RenderAsync($"<div style=\"width:40px;height:40px;background-image:url({imageUri});background-size:40px 40px;background-repeat:no-repeat\"></div>");

        AssertSmoothEdge(bitmap, 19, 20);
    }

    [Fact]
    public async Task BackgroundImageEnlargedByCanvasTransformUsesSmoothSampling()
    {
        var imageUri = CreateEdgeImageDataUri();
        var bitmap = await RenderAsync($"<div style=\"width:2px;height:2px;background-image:url({imageUri});background-size:2px 2px;background-repeat:no-repeat;transform:scale(2);transform-origin:top left\"></div>");

        AssertSmoothEdge(bitmap, 1, 1);
    }

    [Fact]
    public async Task DownscaledBackgroundImageRetainsNearestSampling()
    {
        var imageUri = CreateEdgeImageDataUri();
        var bitmap = await RenderAsync($"<div style=\"width:1px;height:1px;background-image:url({imageUri});background-size:1px 1px;background-repeat:no-repeat\"></div>", 1, 1);

        using (bitmap)
        {
            var red = bitmap.GetPixel(0, 0).Red;
            Assert.True(red is 0 or 255, $"Expected nearest-sampled edge color, got {red}.");
        }
    }

    [Fact]
    public async Task EnlargedTiledBackgroundUsesSmoothSampling()
    {
        var imageUri = CreateEdgeImageDataUri();
        var bitmap = await RenderAsync($"<div style=\"width:40px;height:40px;background-image:url({imageUri});background-size:20px 20px;background-repeat:space\"></div>");

        AssertSmoothEdge(bitmap, 9, 10);
    }

    private static async Task<SKBitmap> RenderAsync(string body, int width = 40, int height = 40)
    {
        var device = new DefaultRenderDevice
        {
            ViewPortWidth = width,
            ViewPortHeight = height,
        };
        var context = BrowsingContext.New(Configuration.Default.WithCss().WithRenderDevice(device));
        var document = await context.OpenAsync(request => request.Content($"<html><body style=\"margin:0\">{body}</body></html>"));
        var image = new HtmlRenderer().RenderToPng(document, device);
        return SKBitmap.Decode(image.Data)!;
    }

    private static string CreateEdgeImageDataUri()
    {
        using var bitmap = new SKBitmap(2, 2);
        bitmap.Erase(SKColors.Black);
        bitmap.SetPixel(1, 0, SKColors.White);
        bitmap.SetPixel(1, 1, SKColors.White);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        return $"data:image/png;base64,{Convert.ToBase64String(encoded.ToArray())}";
    }

    private static void AssertSmoothEdge(SKBitmap bitmap, int x, int y)
    {
        using (bitmap)
        {
            var red = bitmap.GetPixel(x, y).Red;
            Assert.True(red > 0 && red < 255, $"Expected interpolated edge color, got {red}.");
        }
    }
}

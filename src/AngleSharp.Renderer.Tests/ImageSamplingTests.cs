namespace AngleSharp.Renderer.Tests;

using AngleSharp;
using AngleSharp.Css;
using SkiaSharp;
using System.Text;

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
    public async Task IntegerScaledBackgroundImageKeepsSharpEdges()
    {
        var imageUri = CreateEdgeImageDataUri();
        var bitmap = await RenderAsync($"<div style=\"width:40px;height:40px;background-image:url({imageUri});background-size:40px 40px;background-repeat:no-repeat\"></div>");

        AssertSharpEdge(bitmap, 19, 20);
    }

    [Fact]
    public async Task IntegerScaledBackgroundImageEnlargedByCanvasTransformKeepsSharpEdges()
    {
        var imageUri = CreateEdgeImageDataUri();
        var bitmap = await RenderAsync($"<div style=\"width:2px;height:2px;background-image:url({imageUri});background-size:2px 2px;background-repeat:no-repeat;transform:scale(2);transform-origin:top left\"></div>");

        AssertSharpEdge(bitmap, 1, 2);
    }

    [Fact]
    public async Task DownscaledBackgroundImageUsesSmoothSampling()
    {
        var imageUri = CreateEdgeImageDataUri();
        var bitmap = await RenderAsync($"<div style=\"width:1px;height:1px;background-image:url({imageUri});background-size:1px 1px;background-repeat:no-repeat\"></div>", 1, 1);

        using (bitmap)
        {
            var red = bitmap.GetPixel(0, 0).Red;
            Assert.True(red is > 0 and < 255, $"Expected interpolated edge color, got {red}.");
        }
    }

    [Fact]
    public async Task IntegerScaledTiledBackgroundKeepsSharpEdges()
    {
        var imageUri = CreateEdgeImageDataUri();
        var bitmap = await RenderAsync($"<div style=\"width:40px;height:40px;background-image:url({imageUri});background-size:20px 20px;background-repeat:space\"></div>");

        AssertSharpEdge(bitmap, 9, 10);
    }

    [Theory]
    [InlineData("background-size:40px 40px;background-repeat:no-repeat", 19, 20)]
    [InlineData("background-size:20px 20px;background-repeat:space", 9, 10)]
    [InlineData("background-size:2px 2px;background-repeat:no-repeat;transform:scale(20);transform-origin:top left", 19, 20)]
    public async Task EnlargedCssGradientKeepsSharpEdge(string style, int blackX, int whiteX)
    {
        using var bitmap = await RenderAsync($"<div style=\"width:40px;height:40px;background-image:linear-gradient(to right, black 50%, white 50%);{style}\"></div>");

        Assert.Equal(SKColors.Black, bitmap.GetPixel(blackX, 1));
        Assert.Equal(SKColors.White, bitmap.GetPixel(whiteX, 1));
    }

    [Theory]
    [InlineData("background-size:40px 40px;background-repeat:no-repeat", 19, 20)]
    [InlineData("background-size:20px 20px;background-repeat:space", 9, 10)]
    [InlineData("background-size:2px 2px;background-repeat:no-repeat;transform:scale(20);transform-origin:top left", 19, 20)]
    public async Task EnlargedSvgBackgroundKeepsSharpEdge(string style, int blackX, int whiteX)
    {
        const string svg = """<svg xmlns="http://www.w3.org/2000/svg" width="2" height="2"><rect width="2" height="2" fill="white"/><rect width="1" height="2" fill="black"/></svg>""";
        var imageUri = $"data:image/svg+xml;base64,{Convert.ToBase64String(Encoding.UTF8.GetBytes(svg))}";
        using var bitmap = await RenderAsync($"<div style=\"width:40px;height:40px;background-image:url({imageUri});{style}\"></div>");

        Assert.Equal(SKColors.Black, bitmap.GetPixel(blackX, 1));
        Assert.Equal(SKColors.White, bitmap.GetPixel(whiteX, 1));
    }

    [Fact]
    [Trait("Category", "Visual")]
    public async Task RenderToPng_EnlargesIssue74ReproductionSmoothly()
    {
        const string imageUri = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAABgAAAAYCAAAAADFHGIkAAABmElEQVR42mWSvWtTcRiFn/feGxUEg6A1tdhKTUpLKRVBUKiLIIiDg66uOqtTR53EwX/A0tmPtoOWgDh0UCuFOJTqaotQGhBFmhQT7u/jONzECp7x4T3L+xwTAAoZRXxqAJgAYoJf/9JUZfLsQUJa3Eryaj0aLwrVBz/lJQlJXitj/M1IXV6SiZA+vxVg+ELVNte2gKe3QwryepekVOZaktRemKBEXV7E2D5tTH+TvHMdNa7PYAM/YsDpMenAtvIoOX04zNVawqwcMR815pVLclotky3XsRN7Qp9gqBNiny8qH4MVJWzApUMyfPbx2m724ma3dBlbJ2EHqlKf33AZZ1CTBIGxz0tgIBIqsGnhH84WVgGtwchvvS+TLSmXFMIkvBWxO2wsNY70uVMdO9YSTg+x0YvYYo+3awl35Yjx10lj6lxdHeectHuF9GgzBuT1hhK15a4k+VfjHOClfPH2uTvAxEzNvq5+Bp7c9xmFqNdD+6KOP5PvGZTX99lTBR68t12oLcYQUvYaGzsanDpf7o3B/ptPkgDwB6EqDyIL8KTxAAAAAElFTkSuQmCC";
        var device = new DefaultRenderDevice
        {
            ViewPortWidth = 600,
            ViewPortHeight = 300,
        };
        var context = BrowsingContext.New(Configuration.Default.WithCss().WithRenderDevice(device));
        var document = await context.OpenAsync(request => request.Content($"""
            <!doctype html>
            <html>
            <body>
            <img width="192" height="192" src="{imageUri}">
            </body>
            </html>
            """));
        var image = new HtmlRenderer().RenderToPng(document, device);

        VisualSnapshotVerifier.VerifyOrCreate(
            snapshotName: "enlarges-image-issue-74.png",
            actualPng: image.Data);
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

    private static void AssertSharpEdge(SKBitmap bitmap, int blackX, int whiteX)
    {
        using (bitmap)
        {
            Assert.Equal(0, bitmap.GetPixel(blackX, 1).Red);
            Assert.Equal(255, bitmap.GetPixel(whiteX, 1).Red);
        }
    }
}

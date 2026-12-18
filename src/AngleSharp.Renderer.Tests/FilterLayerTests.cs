using System.Reflection;

using AngleSharp.Css;
using AngleSharp.Dom;
using AngleSharp.Renderer.Rendering;
using AngleSharp.Renderer.Skia;

namespace AngleSharp.Renderer.Tests;

/// <summary>
/// The layer of a blur or a drop shadow is kept once it is painted again as it was (the glows and
/// stacked cards of a page, in every frame of a scroll or an animation), which must not show.
/// </summary>
// (the budget is the process's: a test filling it would have the layers looked for here dropped)
[Collection("RasterBudget")]
public sealed class FilterLayerTests
{
    [Theory]
    [InlineData("filter: blur(8px)")]
    [InlineData("filter: blur(1px) grayscale(50%)")]
    [InlineData("filter: drop-shadow(3px 4px 5px red)")]
    [InlineData("filter: blur(40px); left: 20.3px; top: 10.7px")]
    [InlineData("filter: blur(3px); transform: scale(1.5)")]
    [InlineData("filter: blur(3px); opacity: 0.5")]
    [InlineData("filter: blur(30px); left: -40px")]
    public async Task AKeptLayerLooksLikeANewOne(string style)
    {
        var (document, harness) = await OpenAsync($"""<div id="box" style="position: relative; width: 120px; height: 60px; background: linear-gradient(red, blue); {style}"><p>Some text</p></div>""");
        var frame = harness.PrepareFrame();
        var first = frame.Rasterize().Data;

        Assert.Null(GetKeptLayer(frame));
        Assert.Equal(first, frame.Rasterize().Data);
        Assert.NotNull(GetKeptLayer(frame));
        Assert.Equal(first, frame.Rasterize().Data);

        // at another scroll position
        var scrolled = frame.Reposition(13).Rasterize().Data;
        harness.SetScrollTop(document.DocumentElement!, 13, double.MaxValue);
        Assert.Equal(harness.PrepareFrame().Rasterize().Data, scrolled);
    }

    [Fact]
    public async Task ALayerIsNotKeptOnceItsContentChanged()
    {
        var (document, harness) = await OpenAsync("""<div style="width: 120px; height: 60px; background: white; filter: blur(2px)"><p id="text" style="color: red">Some text</p></div>""");
        PaintOften(harness.PrepareFrame());

        document.GetElementById("text")!.SetAttribute("style", "color: blue");
        var patched = harness.UpdateFrame()!;
        var actual = PaintOften(patched);

        Assert.Equal(harness.PrepareFrame().Rasterize().Data, actual);
    }

    [Fact]
    public async Task ATurningBoxKeepsItsLayer()
    {
        var (document, harness) = await OpenAsync("""<div id="box" style="position: absolute; left: 60px; top: 60px; width: 120px; height: 60px; background: linear-gradient(red, blue); filter: blur(20px); transform: rotate(10deg)"></div>""");
        var frame = harness.PrepareFrame();
        PaintOften(frame);
        var kept = GetKeptLayer(frame);
        Assert.NotNull(kept);

        document.GetElementById("box")!.SetAttribute("style", document.GetElementById("box")!.GetAttribute("style")!.Replace("10deg", "35deg"));
        frame = harness.UpdateFrame()!;
        var actual = frame.Rasterize().Data;
        Assert.Same(kept, GetKeptLayer(frame));

        // a blur is smooth, so turning its pixels is as good as blurring what was turned
        var expected = harness.PrepareFrame().Rasterize().Data;
        Assert.True(Enumerable.Range(0, actual.Length).Max(index => Math.Abs(actual[index] - expected[index])) <= 4);
    }

    [Theory]
    [InlineData("background: rgb(200, 30, 0)", "")]
    [InlineData("background: rgba(200, 30, 0, 0.5); border-radius: 12px", "")]
    [InlineData("background: linear-gradient(90deg, red, rgba(0, 0, 255, 0.3))", "")]
    [InlineData("overflow: hidden; border-radius: 9px; transform: translate(3.5px, 2px)", "<img>")]
    [InlineData("transform: rotate(20deg)", "<img>")]
    [InlineData("background: rgb(200, 30, 0)", "<img>")]
    [InlineData("background: rgb(200, 30, 0)", "<p>Some text</p>")]
    public async Task ABoxIsFadedAsAWhole(string style, string content)
    {
        // (a single image or background needs no layer of its own for that, others do)
        const string Svg = "<svg xmlns='http://www.w3.org/2000/svg' width='80' height='40'><rect width='60' height='30' fill='rgb(0,90,0)'/><circle cx='50' cy='20' r='18' fill='rgb(90,0,90)'/></svg>";
        content = content.Replace("<img>", $"""<img style="display: block" src="data:image/svg+xml;base64,{Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(Svg))}">""");

        var opaque = await PaintAsync("1");
        var faded = await PaintAsync("0.4");

        for (var index = 0; index < opaque.Length; index++)
        {
            var expected = 255f + ((opaque[index] - 255f) * 0.4f);
            Assert.True(Math.Abs(expected - faded[index]) <= 2f, $"{expected} instead of {faded[index]} at {index}");
        }

        async Task<byte[]> PaintAsync(string opacity)
        {
            var (_, harness) = await OpenAsync($"""<div style="background: white; height: 200px"><div style="width: 120px; height: 60px; opacity: {opacity}; {style}">{content}</div></div>""");
            return harness.PrepareFrame().Rasterize().Data;
        }
    }

    [Fact]
    public async Task ABoxThatIsTransparentIsNotPaintedAtAll()
    {
        var (_, harness) = await OpenAsync("""<div style="width: 120px; height: 60px; background: red; opacity: 0; filter: blur(20px)"><p>Text</p></div><p>After</p>""");
        var (_, other) = await OpenAsync("""<div style="width: 120px; height: 60px"></div><p>After</p>""");
        var frame = harness.PrepareFrame();

        Assert.Equal(other.PrepareFrame().Rasterize().Data, PaintOften(frame));
        Assert.Null(GetKeptLayer(frame));
    }

    [Theory]
    [InlineData("overflow: hidden")]
    [InlineData("overflow: hidden; border-radius: 20px")]
    [InlineData("clip-path: inset(5px)")]
    public async Task ALayerIsAsLargeAsWhatIsShownInIt(string clip)
    {
        // (a raster as large as the text was too large to be kept)
        var text = string.Join(" ", Enumerable.Repeat("long text", 1000));
        var (_, harness) = await OpenAsync($"""<div style="filter: blur(2px)"><div style="width: 200px; height: 100px; background: yellow; {clip}"><p style="white-space: nowrap; margin-left: -50px">{text}</p></div></div>""");
        var frame = harness.PrepareFrame();
        var first = frame.Rasterize().Data;

        Assert.Equal(first, PaintOften(frame));
        Assert.NotNull(GetKeptLayer(frame));
    }

    [Theory]
    [InlineData("filter: blur(0px) grayscale(0%)")]
    [InlineData("filter: brightness(1) contrast(100%) saturate(1) hue-rotate(360deg) invert(0) sepia(0) opacity(1)")]
    public async Task AFilterWithoutAnEffectOnlyIsolatesWhatIsInIt(string filter)
    {
        const string Content = """<div style="width: 120px; height: 60px; background: linear-gradient(red, blue); border-radius: 10px"><p>Some text</p></div>""";
        const string Blended = """<div style="width: 50px; height: 50px; background: rgb(0, 200, 200); mix-blend-mode: multiply"></div>""";

        var actual = await PaintAsync(filter, Content);
        Assert.Equal(await PaintAsync("position: relative", Content), actual);

        var blended = await PaintAsync(filter, Blended);
        Assert.Equal(await PaintAsync("isolation: isolate", Blended), blended);
        Assert.NotEqual(await PaintAsync("position: static", Blended), blended);

        static async Task<byte[]> PaintAsync(string style, string content)
        {
            var (_, harness) = await OpenAsync($"""<div style="background: rgb(250, 120, 0)"><div style="{style}">{content}</div></div>""");
            return harness.PrepareFrame().Rasterize().Data;
        }
    }

    [Fact]
    public async Task ABackdropIsFilteredAnewOnceItChanged()
    {
        // (a fixed header over a page being scrolled, or with an animation behind it)
        var (document, harness) = await OpenAsync("""<div style="position: fixed; left: 10px; top: 5px; width: 200px; height: 50px; border-radius: 12px; background: rgba(255, 255, 255, 0.3); backdrop-filter: blur(6px)">Header</div><p id="text" style="font-size: 40px; color: red">Some text behind it that is <b>long</b> enough</p>""");
        var frame = harness.PrepareFrame();
        var first = frame.Rasterize().Data;

        Assert.False(HasKeptBackdrop(frame));
        Assert.Equal(first, frame.Rasterize().Data);
        Assert.True(HasKeptBackdrop(frame));
        Assert.Equal(first, frame.Rasterize().Data);

        var scrolled = PaintOften(frame.Reposition(13));
        Assert.Equal(first, PaintOften(frame));

        document.GetElementById("text")!.SetAttribute("style", "font-size: 40px; color: blue");
        var patched = PaintOften(harness.UpdateFrame()!);
        Assert.NotEqual(first, patched);
        Assert.Equal(harness.PrepareFrame().Rasterize().Data, patched);

        document.GetElementById("text")!.SetAttribute("style", "font-size: 40px; color: red");
        harness.SetScrollTop(document.DocumentElement!, 13, double.MaxValue);
        Assert.Equal(harness.PrepareFrame().Rasterize().Data, scrolled);
    }

    private static byte[] PaintOften(RenderedFrame frame)
    {
        frame.Rasterize();
        frame.Rasterize();
        return frame.Rasterize().Data;
    }

    // What is kept cannot be seen from the outside, as it looks the same.
    private static object? GetKeptLayer(RenderedFrame frame)
    {
        var list = (DisplayList)typeof(RenderedFrame).GetField("_displayList", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(frame)!;
        var layers = typeof(SkiaRenderBackend).GetField("s_filterLayers", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var arguments = new object?[] { list.Commands.OfType<PushFilterCommand>().Single(), null };
        return (bool)layers.GetType().GetMethod("TryGetValue")!.Invoke(layers, arguments)! ? arguments[1]!.GetType().GetProperty("Raster")!.GetValue(arguments[1]) : null;
    }

    private static bool HasKeptBackdrop(RenderedFrame frame)
    {
        var list = (DisplayList)typeof(RenderedFrame).GetField("_displayList", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(frame)!;
        var backdrops = typeof(SkiaRenderBackend).GetField("s_backdrops", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var arguments = new object?[] { list.Commands.OfType<DrawBackdropFilterCommand>().Single(), null };
        return (bool)backdrops.GetType().GetMethod("TryGetValue")!.Invoke(backdrops, arguments)! && arguments[1]!.GetType().GetProperty("Filtered")!.GetValue(arguments[1]) is not null;
    }

    private static async Task<(IDocument Document, IDomHarness Harness)> OpenAsync(string body)
    {
        var device = new DefaultRenderDevice { ViewPortWidth = 300, ViewPortHeight = 200, FontSize = 16 };
        var context = BrowsingContext.New(Configuration.Default.WithCss().WithRenderDevice(device).WithRendering());
        var document = await context.OpenAsync(request => request.Content($$"""
            <!doctype html>
            <html><head><style>html, body { margin: 0; font: 16px sans-serif; } p { margin: 0; }</style></head><body><div style="height: 1000px">{{body}}</div></body></html>
            """));
        return (document, context.GetDomHarness());
    }
}

using AngleSharp;
using AngleSharp.Css;
using AngleSharp.Css.Dom;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Io;
using AngleSharp.Renderer.Rendering;

using SkiaSharp;

using System.Diagnostics;
using System.Net;
using System.Threading;

namespace AngleSharp.Renderer.Tests;

/// <summary>
/// Regressions found while hosting the renderer in an interactive browser (AngleSharp.Browser).
/// </summary>
public sealed class BrowserIntegrationTests
{
    private static DefaultRenderDevice CreateDevice() => new()
    {
        ViewPortWidth = 800,
        ViewPortHeight = 600,
        DeviceWidth = 800,
        DeviceHeight = 600,
        FontSize = 16,
    };

    private static async Task<IDocument> LoadAsync(string html, IConfiguration? configuration = null)
    {
        var context = BrowsingContext.New(configuration ?? Configuration.Default.WithCss().WithRendering().WithRenderDevice(CreateDevice()));
        return await context.OpenAsync(request => request.Content(html));
    }

    private static byte[] Render(IDocument document) => new HtmlRenderer().RenderToPng(document, CreateDevice()).Data;

    [Theory]
    [InlineData("<span style='float: left'>A</span>")]
    [InlineData("<ul><li style='display: inline; float: left'><a href='#'>A</a></li><li style='display: inline; float: left'><a href='#'>B</a></li></ul>")]
    [InlineData("<span style='display: inline-flex; float: right'>A</span>")]
    [InlineData("<span style='display: inline-grid; float: left'>A</span>")]
    [InlineData("<span style='display: inline-table; float: left'>A</span>")]
    [InlineData("<a style='float: left'><img style='float: right' width=10 height=10></a>")]
    [InlineData("<span style='position: absolute; top: 10px'>A</span>")]
    [InlineData("<span style='position: fixed; display: inline-flex'>A</span>")]
    public async Task FloatedAndPositionedInlineBoxesAreBlockified(string html)
    {
        var document = await LoadAsync(html);

        Assert.NotEmpty(Render(document));
    }

    private static string Used(IDocument document, string id, string property)
    {
        _ = document.GetElementById(id)!.GetBoundingClientRect();
        return document.DefaultView!.GetComputedStyleOfScript(document.GetElementById(id)!).GetPropertyValue(property);
    }

    [Theory]
    [InlineData("width", "260px")]
    [InlineData("height", "50px")]
    [InlineData("padding-left", "10px")]
    [InlineData("padding-top", "4px")]
    [InlineData("border-left-width", "2px")]
    [InlineData("position", "static")]
    public async Task ScriptSeesWhatLayoutFound(string property, string expected)
    {
        var document = await LoadAsync("<style>body { margin: 0 }</style><div style='width: 500px'><div id=d style='width: calc(50% + 10px); height: 50px; padding: 4px 10px; border: 2px solid red'></div></div>");

        Assert.Equal(expected, Used(document, "d", property));
    }

    [Fact]
    public async Task ScriptSeesUsedMarginsAndMarginShorthand()
    {
        var document = await LoadAsync("<style>body { margin: 0 }</style><div style='width: 400px'><p id=p style='width: 100px; margin: 0 auto'></p><div id=q style='margin-left: 10%'></div><span id=i style='margin-left: 10%; margin-top: 5px'>x</span></div>");

        Assert.Equal("150px", Used(document, "p", "margin-left"));
        Assert.Equal("150px", Used(document, "p", "margin-right"));
        Assert.Equal("0px 150px", Used(document, "p", "margin"));
        Assert.Equal("40px", Used(document, "q", "margin-left"));
        Assert.Equal("40px", Used(document, "i", "margin-left"));
        Assert.Equal("5px", Used(document, "i", "margin-top"));
        Assert.Equal("5px 0px 0px 40px", Used(document, "i", "margin"));
    }

    [Fact]
    public async Task FlexAndGridItemsExposeTheirAutoMargins()
    {
        var document = await LoadAsync("<style>body { margin: 0 }</style><div style='width: 400px'><div style='display: flex; width: 400px'><div id=f style='width: 100px; height: 20px; margin-left: auto'></div></div><div style='display: grid; width: 400px; grid-template-columns: 400px'><div id=g style='width: 100px; height: 20px; margin: auto'></div></div></div>");

        Assert.Equal("300px", Used(document, "f", "margin-left"));
        Assert.Equal("150px", Used(document, "g", "margin-left"));
        Assert.Equal("150px", Used(document, "g", "margin-right"));
    }

    [Fact]
    public async Task CollapsedMarginsReportTheirOwnUsedValue()
    {
        var document = await LoadAsync("<style>body { margin: 0 }</style><div id=parent><div id=child style='margin-top: 20px'></div></div>");

        Assert.Equal("20px", Used(document, "child", "margin-top"));
    }

    [Fact]
    public async Task OverconstrainedBlockReportsItsAdjustedRightMargin()
    {
        var document = await LoadAsync("<style>body { margin: 0 }</style><div style='width: 100px'><div id=child style='width: 120px; margin-left: 20px; margin-right: 30px'></div></div>");

        Assert.Equal("-40px", Used(document, "child", "margin-right"));
    }

    [Fact]
    public async Task ScriptSeesUsedPositionedInsetsRelativeToThePaddingBox()
    {
        var document = await LoadAsync("<style>body { margin: 0 }</style><div style='position: relative; transform: translateX(50px); width: 400px; height: 300px; border: 10px solid'><div id=a style='position: absolute; left: 10%; top: 20%; width: 100px; height: 50px'></div></div>");

        Assert.Equal("40px", Used(document, "a", "left"));
        Assert.Equal("260px", Used(document, "a", "right"));
        Assert.Equal("60px", Used(document, "a", "top"));
        Assert.Equal("190px", Used(document, "a", "bottom"));
        Assert.Equal("60px 260px 190px 40px", Used(document, "a", "inset"));
    }

    [Fact]
    public async Task AbsolutelyPositionedAutoMarginsAreResolved()
    {
        var document = await LoadAsync("<style>body { margin: 0 }</style><div style='position: relative; width: 400px'><div id=a style='position: absolute; left: 0; right: 0; width: 100px; height: 20px; margin: 0 auto'></div></div>");

        Assert.Equal("150px", Used(document, "a", "margin-left"));
        Assert.Equal("150px", Used(document, "a", "margin-right"));
        Assert.Equal("0px", Used(document, "a", "left"));
        Assert.Equal("0px", Used(document, "a", "right"));
    }

    [Fact]
    public async Task RelativeInsetAutoUsesTheOppositeSide()
    {
        var document = await LoadAsync("<style>body { margin: 0 }</style><div id=r style='position: relative; top: 10px'></div>");

        Assert.Equal("10px", Used(document, "r", "top"));
        Assert.Equal("-10px", Used(document, "r", "bottom"));
    }

    [Fact]
    public async Task StaticAndStickyInsetsRemainComputedValues()
    {
        var document = await LoadAsync("<style>body { margin: 0 }</style><div id=s style='left: 5px'></div><div id=t style='position: sticky; top: 10%'></div>");

        Assert.Equal("5px", Used(document, "s", "left"));
        Assert.Equal("10%", Used(document, "t", "top"));
    }

    [Fact]
    public async Task FixedInsetsDoNotChangeWhenThePageScrolls()
    {
        var document = await LoadAsync("<style>body { margin: 0 }</style><div style='height: 1000px'></div><div id=f style='position: fixed; left: 25px; top: 30px; width: 10px; height: 10px'></div>");

        document.DocumentElement!.SetScrollTop(200);

        Assert.Equal("25px", Used(document, "f", "left"));
        Assert.Equal("30px", Used(document, "f", "top"));
    }

    [Fact]
    public async Task AbsoluteInsetsAccountForContainingBlockScroll()
    {
        var document = await LoadAsync("<style>body { margin: 0 }</style><div id=cb style='position: relative; overflow: auto; width: 200px; height: 100px'><div style='height: 400px'></div><div id=a style='position: absolute; top: 25%; left: 10%; width: 10px; height: 10px'></div></div>");
        var containingBlock = document.GetElementById("cb")!;
        containingBlock.SetScrollTop(40);

        Assert.Equal("25px", Used(document, "a", "top"));
        Assert.Equal("20px", Used(document, "a", "left"));
    }

    [Fact]
    public async Task UsedSizeOfABorderBoxIncludesPaddingAndBorder()
    {
        var document = await LoadAsync("<style>body { margin: 0 }</style><div id=d style='box-sizing: border-box; width: 100px; padding: 10px; border: 1px solid red'></div>");

        Assert.Equal("100px", Used(document, "d", "width"));
    }

    [Fact]
    public async Task UsedSizeIsWhatTheBoxHasWithoutAWidth()
    {
        var document = await LoadAsync("<style>body { margin: 0 }</style><div style='width: 300px'><div id=d></div></div>");

        Assert.Equal("300px", Used(document, "d", "width"));
    }

    [Fact]
    public async Task AnInlineBoxAndWhatIsNotDisplayedKeepTheirComputedSize()
    {
        var document = await LoadAsync("<span id=s>x</span><div id=n style='display: none; position: absolute; width: 50%; margin-left: auto; left: 10%'></div>");

        Assert.Equal("auto", Used(document, "s", "width"));
        Assert.Equal("50%", Used(document, "n", "width"));
        Assert.Equal("auto", Used(document, "n", "margin-left"));
        Assert.Equal("10%", Used(document, "n", "left"));
    }

    [Fact]
    public async Task ScriptSeesInheritedTextProperties()
    {
        var document = await LoadAsync("<div style='font-size: 20px; color: red'><span id=s>x</span></div>");

        Assert.Equal("20px", Used(document, "s", "font-size"));
        Assert.NotEqual(string.Empty, Used(document, "s", "color"));
    }

    [Fact]
    public async Task ElementFromPointFindsTheTopmostElement()
    {
        var document = await LoadAsync("<style>body { margin: 0 }</style><div id=a style='width: 100px; height: 100px'><div id=b style='width: 50px; height: 50px'></div></div><div id=c style='position: absolute; left: 10px; top: 10px; width: 10px; height: 10px'></div>");

        Assert.Equal("c", document.ElementFromPoint(15, 15)!.Id);
        Assert.Equal("b", document.ElementFromPoint(30, 30)!.Id);
        Assert.Equal("a", document.ElementFromPoint(80, 80)!.Id);
        Assert.NotEqual("a", document.ElementFromPoint(500, 500)?.Id);
    }

    [Fact]
    public async Task ElementsFromPointGoesFromTheTopToTheRoot()
    {
        var document = await LoadAsync("<style>body { margin: 0 }</style><div id=a style='width: 100px; height: 100px'><div id=b style='width: 50px; height: 50px'></div></div>");

        var names = document.ElementsFromPoint(30, 30).Select(m => m.Id is { Length: > 0 } id ? id : m.LocalName).ToArray();

        Assert.Equal(new[] { "b", "a", "body", "html" }, names);
    }

    [Fact]
    public async Task MouseEventKnowsItsPositionInTheTarget()
    {
        var document = await LoadAsync("<style>body { margin: 0 }</style><div id=d style='position: absolute; left: 10px; top: 20px; width: 100px; height: 100px; border: 1px solid red'></div>");
        var target = document.GetElementById("d")!;
        var ev = new AngleSharp.Html.Dom.Events.MouseEvent("click", true, true, document.DefaultView, 0, 0, 0, 40, 50);
        target.Dispatch(ev);

        Assert.Equal(29d, ev.GetOffsetX());
        Assert.Equal(29d, ev.GetOffsetY());
        Assert.Equal(40d, ev.GetPageX());
        Assert.Equal(50d, ev.GetPageY());
    }

    [Fact]
    public async Task FloatedSpanGetsBlockBoxBeforeFollowingText()
    {
        var document = await LoadAsync("<style>body { margin: 0 }</style><div><span id=s style='float: left; width: 100px; height: 20px; background: red'>A</span>Text</div>");

        var rect = document.GetElementById("s")!.GetBoundingClientRect();

        Assert.Equal(100d, rect.Width, 1);
        Assert.Equal(20d, rect.Height, 1);
    }

    private sealed class PngRequester(byte[] png) : BaseRequester
    {
        public override bool SupportsProtocol(string protocol) => true;

        protected override Task<IResponse?> PerformRequestAsync(Request request, CancellationToken cancel) =>
            Task.FromResult<IResponse?>(new DefaultResponse
            {
                Address = request.Address,
                StatusCode = HttpStatusCode.OK,
                Headers = new Dictionary<string, string> { ["Content-Type"] = "image/png" },
                Content = new MemoryStream(png),
            });
    }

    [Fact]
    public async Task LoadedImagesCanBePainted()
    {
        using var bitmap = new SKBitmap(20, 20);
        bitmap.Erase(SKColors.Red);
        var png = bitmap.Encode(SKEncodedImageFormat.Png, 100).ToArray();
        var configuration = Configuration.Default
            .WithCss()
            .WithRendering()
            .WithRenderDevice(CreateDevice())
            .WithDefaultLoader(new LoaderOptions { IsResourceLoadingEnabled = true })
            .With(new PngRequester(png));
        var document = await LoadAsync("<style>body { margin: 0 }</style><img src='http://localhost/red.png' width=20 height=20>", configuration);
        await document.WaitForReadyAsync();

        var data = Render(document);

        using var rendered = SKBitmap.Decode(data);
        Assert.Equal(SKColors.Red, rendered.GetPixel(10, 10));
    }

    /// <summary>
    /// Serves an image whose body arrives only once the gate opens, as a slow network does
    /// after the headers.
    /// </summary>
    [Fact]
    public async Task ImageRequestsOnlyTheCandidateItShows()
    {
        // the tractor store's machines: an image of 300px showed its 200w candidate, scaled up
        var requester = new RecordingPngRequester();
        var configuration = Configuration.Default
            .WithCss()
            .WithRendering()
            .WithRenderDevice(CreateDevice())
            .WithDefaultLoader(new LoaderOptions { IsResourceLoadingEnabled = true })
            .With(requester);
        var document = await LoadAsync("""
            <style>body { margin: 0 }</style>
            <img srcset="http://localhost/a-200.png 200w, http://localhost/a-400.png 400w, http://localhost/a-800.png 800w" sizes="300px">
            <img src="http://localhost/hidden.png" style="display: none">
            """, configuration);

        // the image element requests nothing by itself
        Assert.Empty(requester.Addresses);

        using var rendered = SKBitmap.Decode(Render(document));

        Assert.Equal(["http://localhost/a-400.png"], requester.Addresses);
        Assert.Equal(SKColors.Red, rendered.GetPixel(10, 10));
    }

    [Theory]
    [InlineData("srcset='http://localhost/red.png 2x'", 20, 10)]
    [InlineData("srcset='http://localhost/red.png 400w' sizes='100px'", 10, 5)]
    [InlineData("srcset='http://localhost/red.png 0.5x'", 80, 40)]
    [InlineData("src='http://localhost/red.png'", 40, 20)]
    public async Task ImageIsAsLargeAsItsPixelsAtTheirDensity(string sources, double width, double height)
    {
        var configuration = Configuration.Default
            .WithCss()
            .WithRendering()
            .WithRenderDevice(CreateDevice())
            .WithDefaultLoader(new LoaderOptions { IsResourceLoadingEnabled = true })
            .With(new RecordingPngRequester());
        var document = await LoadAsync($"<style>body {{ margin: 0 }}</style><img {sources}>", configuration);

        using var rendered = SKBitmap.Decode(Render(document));
        var rect = document.QuerySelector("img")!.GetBoundingClientRect();

        Assert.Equal((width, height), (rect.Width, rect.Height));
        Assert.Equal(SKColors.Red, rendered.GetPixel((int)width - 1, (int)height - 1));
        Assert.Equal(SKColors.White, rendered.GetPixel((int)width + 1, (int)height + 1));
    }

    [Fact]
    public async Task LazyImageLoadsOnceScrolledNearTheViewport()
    {
        var requester = new RecordingPngRequester();
        var configuration = Configuration.Default
            .WithCss()
            .WithRendering()
            .WithRenderDevice(CreateDevice())
            .WithDefaultLoader(new LoaderOptions { IsResourceLoadingEnabled = true })
            .With(requester)
            .With(new NoScripts());
        var document = await LoadAsync("""
            <style>body { margin: 0 } img { display: block; width: 40px; height: 20px }</style>
            <img loading=lazy src="http://localhost/near.png">
            <div style="height: 1700px"></div>
            <img loading=lazy src="http://localhost/below.png">
            <div style="height: 3000px"></div>
            <img loading=lazy src="http://localhost/far.png">
            <div style="height: 3000px"></div>
            """, configuration);
        var harness = document.Context.GetDomHarness();

        harness.PrepareFrame();

        // the one in view and the one within the margin below it, not the far one
        Assert.Equal(["http://localhost/near.png", "http://localhost/below.png"], requester.Addresses);

        // scrolling needs no layout, but the lazy images coming near load
        harness.SetScrollTop(document.DocumentElement!, 4000, double.MaxValue);

        Assert.Equal(["http://localhost/near.png", "http://localhost/below.png", "http://localhost/far.png"], requester.Addresses);
    }

    [Fact]
    public async Task LazyImageInAScrollContainerLoadsOnceNearItsVisibleArea()
    {
        var requester = new RecordingPngRequester();
        var configuration = Configuration.Default
            .WithCss()
            .WithRendering()
            .WithRenderDevice(CreateDevice())
            .WithDefaultLoader(new LoaderOptions { IsResourceLoadingEnabled = true })
            .With(requester)
            .With(new NoScripts());
        // a carousel, and a list of its own height: their far ends are within the margin of the
        // viewport, but not of the scroll containers showing them
        var document = await LoadAsync("""
            <style>body { margin: 0 } img { display: block; width: 40px; height: 20px }</style>
            <div style="width: 200px; overflow-x: auto; white-space: nowrap; display: flex">
              <img loading=lazy src="http://localhost/first.png">
              <div style="flex: none; width: 1700px"></div>
              <img loading=lazy src="http://localhost/last.png">
            </div>
            <div id=list style="height: 100px; overflow-y: auto">
              <img loading=lazy src="http://localhost/top.png">
              <div style="height: 1500px"></div>
              <img loading=lazy src="http://localhost/bottom.png">
            </div>
            """, configuration);
        var harness = document.Context.GetDomHarness();

        harness.PrepareFrame();

        Assert.Equal(["http://localhost/first.png", "http://localhost/top.png"], requester.Addresses);

        // scrolling the list lays it out anew, with the bottom one near
        harness.SetScrollTop(document.GetElementById("list")!, 600, double.MaxValue);
        harness.PrepareFrame();

        Assert.Equal(["http://localhost/first.png", "http://localhost/top.png", "http://localhost/bottom.png"], requester.Addresses);

        // scrolling the carousel brings its last one near, before any frame
        harness.SetScrollLeft(document.QuerySelector("div")!, 1000, double.MaxValue);

        Assert.Equal(["http://localhost/first.png", "http://localhost/top.png", "http://localhost/bottom.png", "http://localhost/last.png"], requester.Addresses);
    }

    [Fact]
    public async Task NaturalSizeOfAPickedImageIsDividedByItsDensity()
    {
        var configuration = Configuration.Default
            .WithCss()
            .WithRendering()
            .WithRenderDevice(CreateDevice())
            .WithDefaultLoader(new LoaderOptions { IsResourceLoadingEnabled = true })
            .With(new RecordingPngRequester());
        var document = await LoadAsync("<img srcset='http://localhost/red.png 2x'>", configuration);
        var image = (IHtmlImageElement)document.QuerySelector("img")!;

        Render(document);

        Assert.Equal((20, 10), (image.OriginalWidth, image.OriginalHeight));
    }

    [Fact]
    public async Task LazyImageLoadsAsAnyOtherWithoutScripting()
    {
        var requester = new RecordingPngRequester();
        var configuration = Configuration.Default
            .WithCss()
            .WithRendering()
            .WithRenderDevice(CreateDevice())
            .WithDefaultLoader(new LoaderOptions { IsResourceLoadingEnabled = true })
            .With(requester);
        var document = await LoadAsync("""
            <style>body { margin: 0 } img { display: block; width: 40px; height: 20px }</style>
            <div style="height: 5000px"></div>
            <img loading=lazy src="http://localhost/far.png">
            """, configuration);

        document.Context.GetDomHarness().PrepareFrame();

        Assert.Equal(["http://localhost/far.png"], requester.Addresses);
    }

    [Fact]
    public async Task LazyImageLoadsInARender()
    {
        var requester = new RecordingPngRequester();
        var configuration = Configuration.Default
            .WithCss()
            .WithRendering()
            .WithRenderDevice(CreateDevice())
            .WithDefaultLoader(new LoaderOptions { IsResourceLoadingEnabled = true })
            .With(requester)
            .With(new NoScripts());
        var document = await LoadAsync("<style>body { margin: 0 }</style><img loading=lazy src='http://localhost/red.png'>", configuration);

        using var rendered = SKBitmap.Decode(Render(document));

        Assert.Equal(["http://localhost/red.png"], requester.Addresses);
        Assert.Equal(SKColors.Red, rendered.GetPixel(10, 10));
    }

    // makes a context one of scripting (lazy images need it), without running anything
    private sealed class NoScripts : AngleSharp.Scripting.IScriptingService
    {
        public bool SupportsType(string mimeType) => false;

        public Task EvaluateScriptAsync(IResponse response, AngleSharp.Scripting.ScriptOptions options, CancellationToken cancel) => Task.CompletedTask;
    }

    [Fact]
    public async Task FrameShowsAnImageOnceItHasLoaded()
    {
        var requester = new GatedPngRequester(Png(SKColors.Red));
        var configuration = Configuration.Default
            .WithCss()
            .WithRendering()
            .WithRenderDevice(CreateDevice())
            .WithDefaultLoader(new LoaderOptions { IsResourceLoadingEnabled = true })
            .With(requester);
        var document = await LoadAsync("<style>body { margin: 0 }</style><img src='http://localhost/red.png' width=40 height=20>", configuration);
        var harness = document.Context.GetDomHarness();
        var invalidated = 0;
        harness.PaintInvalidated += (_, _) => Interlocked.Increment(ref invalidated);

        // the frame goes on without the image, which it requested
        var first = harness.PrepareFrame().Rasterize();
        Assert.NotEqual(SKColors.Red, PixelOf(first, 10, 10));
        Assert.NotNull(((ILoadableElement)document.QuerySelector("img")!).CurrentDownload);

        requester.Gate.Set();
        var watch = Stopwatch.StartNew();

        while (Volatile.Read(ref invalidated) == 0 && watch.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Delay(10);
        }

        Assert.True(invalidated > 0);
        Assert.Equal(SKColors.Red, PixelOf(harness.PrepareFrame().Rasterize(), 10, 10));
    }

    [Theory]
    // of a given size, as a block, inline, in a flex container, and out of the flow
    [InlineData("<img id=image style='display: block; width: 40px; height: 20px'>", true)]
    [InlineData("<p style='margin: 0'>Text <img id=image width=40 height=20> and more</p>", true)]
    [InlineData("<div style='display: flex'><img id=image width=40 height=20><b>Beside</b></div>", true)]
    [InlineData("<div style='position: absolute; right: 0; top: 50px'><img id=image></div>", true)]
    [InlineData("<div style='height: 60px'><img id=image alt=Missing></div>", true)]
    // which moves what is below of it
    [InlineData("<img id=image style='display: block'>", false)]
    [InlineData("<div><p>Text <img id=image> and more</p></div>", false)]
    public async Task AnImageThatLoadedOnlyLaysOutItsBox(string html, bool isPatched)
    {
        foreach (var isFound in new[] { true, false })
        {
            var requester = new GatedPngRequester(isFound ? Png(SKColors.Red) : []);
            var configuration = Configuration.Default
                .WithCss()
                .WithRendering()
                .WithRenderDevice(CreateDevice())
                .WithDefaultLoader(new LoaderOptions { IsResourceLoadingEnabled = true })
                .With(requester);
            var document = await LoadAsync($"<!doctype html><style>body {{ margin: 0; font: 16px sans-serif }}</style><p>Before</p>{html.Replace("<img", "<img src='http://localhost/red.png'")}<p id=after>After</p>", configuration);
            var harness = document.Context.GetDomHarness();
            var invalidated = 0;
            harness.PaintInvalidated += (_, _) => Interlocked.Increment(ref invalidated);
            harness.PrepareFrame();

            requester.Gate.Set();
            var watch = Stopwatch.StartNew();

            while (Volatile.Read(ref invalidated) == 0 && watch.Elapsed < TimeSpan.FromSeconds(10))
            {
                await Task.Delay(10);
            }

            Assert.True(invalidated > 0);
            var patched = harness.UpdateFrame();

            if (isPatched)
            {
                Assert.NotNull(patched);
            }

            var after = document.GetElementById("after")!.GetBoundingClientRect();
            var rect = document.GetElementById("image")!.GetBoundingClientRect();
            var actual = patched?.Rasterize().Data;
            var expected = harness.PrepareFrame().Rasterize();

            if (patched is not null)
            {
                Assert.Equal(expected.Data, actual);
            }

            Assert.Equal(document.GetElementById("after")!.GetBoundingClientRect().Y, after.Y, 3);
            var expectedRect = document.GetElementById("image")!.GetBoundingClientRect();
            Assert.Equal((expectedRect.X, expectedRect.Y, expectedRect.Width, expectedRect.Height), (rect.X, rect.Y, rect.Width, rect.Height));

            if (isFound)
            {
                Assert.Equal(SKColors.Red, PixelOf(expected, (int)rect.X + 10, (int)rect.Y + 10));
            }
        }
    }

    [Fact]
    public async Task ImageNotInTheDocumentLoadsOnceItHasASource()
    {
        // Spaceshoot preloads its sprites like this, and starts once all of them fired load
        var requester = new RecordingPngRequester();
        var loop = new ManualEventLoop();
        var configuration = Configuration.Default
            .WithCss()
            .WithRendering()
            .WithRenderDevice(CreateDevice())
            .WithDefaultLoader(new LoaderOptions { IsResourceLoadingEnabled = true })
            .With(requester)
            .WithOnly<AngleSharp.Browser.IEventLoop>(loop);
        var document = await LoadAsync("<img src='http://localhost/parsed.png'>", configuration);
        var sprite = (IHtmlImageElement)document.CreateElement("img");
        var loaded = new TaskCompletionSource();
        sprite.AddEventListener("load", (_, _) => loaded.TrySetResult());
        sprite.Source = "http://localhost/sprite.png";

        loop.RunAll();
        await ((ILoadableElement)sprite).CurrentDownload!.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var watch = Stopwatch.StartNew();

        while (!loaded.Task.IsCompleted && watch.Elapsed < TimeSpan.FromSeconds(10))
        {
            loop.RunAll();
            await Task.Delay(10);
        }

        // the parsed one waits for a layout
        Assert.Equal(["http://localhost/sprite.png"], requester.Addresses);
        Assert.True(loaded.Task.IsCompleted);
        Assert.Equal(40, sprite.OriginalWidth);
    }

    private static byte[] Png(SKColor color)
    {
        using var bitmap = new SKBitmap(40, 20);
        bitmap.Erase(color);
        return bitmap.Encode(SKEncodedImageFormat.Png, 100).ToArray();
    }

    private static SKColor PixelOf(RenderedPixels pixels, int x, int y)
    {
        var index = (y * pixels.Width + x) * 4;
        return new SKColor(pixels.Data[index], pixels.Data[index + 1], pixels.Data[index + 2], pixels.Data[index + 3]);
    }

    private sealed class RecordingPngRequester : BaseRequester
    {
        private readonly byte[] _png = Png(SKColors.Red);

        public List<string> Addresses { get; } = [];

        public override bool SupportsProtocol(string protocol) => true;

        protected override Task<IResponse?> PerformRequestAsync(Request request, CancellationToken cancel)
        {
            lock (Addresses)
            {
                Addresses.Add(request.Address.Href);
            }

            return Task.FromResult<IResponse?>(new DefaultResponse
            {
                Address = request.Address,
                StatusCode = HttpStatusCode.OK,
                Headers = new Dictionary<string, string> { ["Content-Type"] = "image/png" },
                Content = new MemoryStream(_png),
            });
        }
    }

    // runs what was queued when asked, as the event loop of a browser runs it after the parser
    private sealed class ManualEventLoop : AngleSharp.Browser.IEventLoop
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<Action<CancellationToken>> _queue = new();

        public AngleSharp.Common.ICancellable Enqueue(Action<CancellationToken> action, AngleSharp.Browser.TaskPriority priority)
        {
            _queue.Enqueue(action);
            return new Done();
        }

        public void RunAll()
        {
            while (_queue.TryDequeue(out var action))
            {
                action(CancellationToken.None);
            }
        }

        public void Spin() => RunAll();

        public void CancelAll() => _queue.Clear();

        private sealed class Done : AngleSharp.Common.ICancellable
        {
            public bool IsCompleted => true;

            public bool IsRunning => false;

            public void Cancel()
            {
            }
        }
    }

    private sealed class GatedPngRequester(byte[] png) : BaseRequester
    {
        public ManualResetEventSlim Gate { get; } = new(false);

        public ManualResetEventSlim CopyStarted { get; } = new(false);

        public override bool SupportsProtocol(string protocol) => true;

        protected override Task<IResponse?> PerformRequestAsync(Request request, CancellationToken cancel) =>
            Task.FromResult<IResponse?>(new DefaultResponse
            {
                Address = request.Address,
                StatusCode = HttpStatusCode.OK,
                Headers = new Dictionary<string, string> { ["Content-Type"] = "image/png" },
                Content = new GatedStream(png, Gate, CopyStarted),
            });

        // continues off the test's thread, as a stream of the network does: xunit runs what is
        // posted to a test's thread on as many threads as there are cores, which other tests
        // keep busy on a runner of 2 cores (the image's load sat there for more than 10 seconds)
        private sealed class GatedStream(byte[] data, ManualResetEventSlim gate, ManualResetEventSlim copyStarted) : MemoryStream(data)
        {
            public override void CopyTo(Stream destination, int bufferSize)
            {
                gate.Wait();
                base.CopyTo(destination, bufferSize);
            }

            public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
            {
                copyStarted.Set();
                await Task.Run(() => gate.Wait(cancellationToken), cancellationToken).ConfigureAwait(false);
                await base.CopyToAsync(destination, bufferSize, cancellationToken).ConfigureAwait(false);
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                gate.Wait();
                return base.Read(buffer, offset, count);
            }

            public override int Read(Span<byte> buffer)
            {
                gate.Wait();
                return base.Read(buffer);
            }

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                await Task.Run(() => gate.Wait(cancellationToken), cancellationToken).ConfigureAwait(false);
                return await base.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
            }

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                await Task.Run(() => gate.Wait(cancellationToken), cancellationToken).ConfigureAwait(false);
                return await base.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    [Fact]
    public async Task FrameBeforeTheImageIsProcessedLeavesItsResponseToTheImageService()
    {
        // the tractor store: a frame between the download and the image service took the
        // response stream, so the image had no natural size (and was laid out as a broken one)
        using var bitmap = new SKBitmap(40, 20);
        bitmap.Erase(SKColors.Red);
        var png = bitmap.Encode(SKEncodedImageFormat.Png, 100).ToArray();
        var requester = new GatedPngRequester(png);
        var configuration = Configuration.Default
            .WithCss()
            .WithRendering()
            .WithRenderDevice(CreateDevice())
            .WithDefaultLoader(new LoaderOptions { IsResourceLoadingEnabled = true })
            .With(requester);
        var document = await LoadAsync("<style>body { margin: 0 }</style>", configuration);
        var image = (IHtmlImageElement)document.CreateElement("img");
        image.Source = "http://localhost/red.png";
        document.Body!.AppendChild(image);
        // a render loads the image (it requests nothing by itself) and waits for it
        var first = Task.Run(() => Render(document));
        Assert.True(await Task.Run(() => requester.CopyStarted.Wait(TimeSpan.FromSeconds(10))));

        // the image service waits for the body now; another render must not read it, but wait
        var render = Task.Run(() => Render(document));
        requester.Gate.Set();
        await render.WaitAsync(TimeSpan.FromSeconds(30));
        await first.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(40, image.OriginalWidth);
        using var rendered = SKBitmap.Decode(Render(document));
        Assert.Equal(SKColors.Red, rendered.GetPixel(30, 10));
    }

    [Fact]
    public async Task LoadedImagesWithoutTheRenderingServicesDoNotFailThePaint()
    {
        using var bitmap = new SKBitmap(20, 20);
        bitmap.Erase(SKColors.Red);
        var png = bitmap.Encode(SKEncodedImageFormat.Png, 100).ToArray();
        var configuration = Configuration.Default
            .WithCss()
            .WithRenderDevice(CreateDevice())
            .WithDefaultLoader(new LoaderOptions { IsResourceLoadingEnabled = true })
            .With(new PngRequester(png));
        var document = await LoadAsync("<img src='http://localhost/red.png' width=20 height=20><p>Text</p>", configuration);
        await document.WaitForReadyAsync();

        Assert.NotEmpty(Render(document));
    }

    [Fact]
    public async Task HarnessDoesNotMultiplyPaintCost()
    {
        // The cost is counted in what this thread allocates rather than timed: running the cascade
        // again for each property of each element allocates hundreds of times more. Below 200
        // elements, the style maps are all created on this thread.
        var rules = string.Concat(Enumerable.Range(0, 2000).Select(i => $".c{i} {{ color: red; margin: {i % 7}px }}\n"));
        var body = string.Concat(Enumerable.Range(0, 90).Select(i => $"<div class='c{i}'><span>Item {i}</span></div>"));
        var html = $"<style>{rules}</style>{body}";

        var plain = await LoadAsync(html);
        var interactive = await LoadAsync(html);
        interactive.Context.GetDomHarness();

        var renderer = new HtmlRenderer();
        renderer.RenderToPng(plain, CreateDevice());
        renderer.RenderToPng(interactive, CreateDevice());
        var start = GC.GetAllocatedBytesForCurrentThread();
        renderer.RenderToPng(plain, CreateDevice());
        var plainBytes = GC.GetAllocatedBytesForCurrentThread() - start;
        start = GC.GetAllocatedBytesForCurrentThread();
        renderer.RenderToPng(interactive, CreateDevice());
        var interactiveBytes = GC.GetAllocatedBytesForCurrentThread() - start;

        Assert.True(interactiveBytes < plainBytes * 2, $"plain {plainBytes / 1024} KiB, interactive {interactiveBytes / 1024} KiB");
    }

    [Fact]
    public async Task SvgBackgroundImage_IsDrawnAtItsNaturalSize()
    {
        // an SVG is rasterized oversampled, which must not make it larger (dev.to's check marks)
        var document = await LoadAsync("""
            <style>body { margin: 0 }</style>
            <div style="width: 40px; height: 40px; background: rgb(255, 0, 0) url(&quot;data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' width='10' height='10'%3E%3Crect width='10' height='10' fill='%2300f'/%3E%3C/svg%3E&quot;) no-repeat"></div>
            """);

        using var rendered = SKBitmap.Decode(Render(document));

        Assert.Equal(new SKColor(0, 0, 255), rendered.GetPixel(5, 5));
        Assert.Equal(new SKColor(255, 0, 0), rendered.GetPixel(15, 15));
    }

    [Fact]
    public async Task HarnessStillAppliesAnimations()
    {
        var document = await LoadAsync("""
            <style>
                body { margin: 0 }
                @keyframes fade { from { background-color: rgb(255, 0, 0) } to { background-color: rgb(0, 0, 255) } }
                #a { width: 50px; height: 50px; background-color: rgb(0, 255, 0); animation: fade 1s linear forwards }
            </style>
            <div id=a></div>
            """);
        var harness = document.Context.GetDomHarness();
        harness.AdvanceTime(TimeSpan.FromSeconds(2));

        using var rendered = SKBitmap.Decode(Render(document));

        Assert.Equal(new SKColor(0, 0, 255), rendered.GetPixel(25, 25));
    }

    [Fact]
    public async Task InputValuePropertyIsPainted()
    {
        var empty = await LoadAsync("<input id=i>");
        var typed = await LoadAsync("<input id=i>");
        ((IHtmlInputElement)typed.GetElementById("i")!).Value = "Hello";

        Assert.NotEqual(Render(empty), Render(typed));
    }

    [Fact]
    public async Task InputValuePropertyBeatsAttribute()
    {
        var attribute = await LoadAsync("<input id=i value=Hello>");
        var property = await LoadAsync("<input id=i value=Hello>");
        ((IHtmlInputElement)property.GetElementById("i")!).Value = "";

        Assert.NotEqual(Render(attribute), Render(property));
    }

    [Fact]
    public async Task CheckedPropertyIsPainted()
    {
        var unchecked_ = await LoadAsync("<input id=c type=checkbox>");
        var checked_ = await LoadAsync("<input id=c type=checkbox>");
        ((IHtmlInputElement)checked_.GetElementById("c")!).IsChecked = true;

        Assert.NotEqual(Render(unchecked_), Render(checked_));
    }

    [Fact]
    public async Task SelectedPropertyIsPainted()
    {
        const string html = "<select id=s><option>First</option><option id=o>Second option</option></select>";
        var first = await LoadAsync(html);
        var second = await LoadAsync(html);
        ((IHtmlOptionElement)second.GetElementById("o")!).IsSelected = true;

        Assert.NotEqual(Render(first), Render(second));
    }

    [Fact]
    public async Task TextAreaValuePropertyIsPainted()
    {
        var empty = await LoadAsync("<textarea id=t></textarea>");
        var typed = await LoadAsync("<textarea id=t></textarea>");
        ((IHtmlTextAreaElement)typed.GetElementById("t")!).Value = "Hello";

        Assert.NotEqual(Render(empty), Render(typed));
    }

    [Fact]
    public async Task BodyPaddingIsApplied()
    {
        var document = await LoadAsync("<style>body { margin: 0; padding: 100px 0 0 50px }</style><p id=p>Text</p>");

        var rect = document.GetElementById("p")!.GetBoundingClientRect();

        Assert.Equal(100d + 16d, rect.Top, 1);
        Assert.Equal(50d, rect.Left, 1);
    }

    [Fact]
    public async Task BodyBoxIsLaidOut()
    {
        var document = await LoadAsync("<style>body { margin: 10px auto; max-width: 400px; padding: 20px; border: 2px solid black }</style><div id=d>Text</div>");

        var body = document.Body!.GetBoundingClientRect();
        var div = document.GetElementById("d")!.GetBoundingClientRect();

        Assert.Equal(444d, body.Width, 1);
        Assert.Equal((800d - 444d) / 2d, body.Left, 1);
        Assert.Equal(10d, body.Top, 1);
        Assert.Equal(400d, div.Width, 1);
        Assert.Equal(body.Left + 22d, div.Left, 1);
        Assert.Equal(32d, div.Top, 1);
    }

    [Fact]
    public async Task RootBackgroundPaintsCanvas()
    {
        var document = await LoadAsync("<style>html { background: rgb(0, 128, 0) }</style><p>Text</p>");

        using var bitmap = SKBitmap.Decode(Render(document));

        Assert.Equal(new SKColor(0, 128, 0), bitmap.GetPixel(2, 590));
    }

    [Fact]
    public async Task BodyBackgroundPropagatesToCanvasWhenRootHasNone()
    {
        var document = await LoadAsync("<style>body { background: rgb(0, 0, 128); height: 10px }</style><p>Text</p>");

        using var bitmap = SKBitmap.Decode(Render(document));

        Assert.Equal(new SKColor(0, 0, 128), bitmap.GetPixel(2, 590));
    }

    [Fact]
    public async Task BodyBackgroundPaintsItsBoxWhenRootHasOne()
    {
        var document = await LoadAsync("<style>html { background: rgb(0, 128, 0) } body { background: rgb(0, 0, 128); margin: 20px; height: 100px }</style>");

        using var bitmap = SKBitmap.Decode(Render(document));

        Assert.Equal(new SKColor(0, 128, 0), bitmap.GetPixel(5, 5));
        Assert.Equal(new SKColor(0, 0, 128), bitmap.GetPixel(50, 50));
        Assert.Equal(new SKColor(0, 128, 0), bitmap.GetPixel(50, 300));
    }

    [Theory]
    [InlineData("200px")]
    [InlineData("12.5em")]
    public async Task MaxWidthWithAutoMarginsCenters(string maxWidth)
    {
        var document = await LoadAsync($"<style>body {{ margin: 0 }}</style><div id=d style='max-width: {maxWidth}; margin: 0 auto'>Text</div>");

        var rect = document.GetElementById("d")!.GetBoundingClientRect();

        Assert.Equal(200d, rect.Width, 1);
        Assert.Equal((800d - 200d) / 2d, rect.Left, 1);
    }

    [Fact]
    public async Task FloatsLineUpHorizontally()
    {
        var document = await LoadAsync("<div id=a style='float: left'>A</div><div id=b style='float: left'>B</div>");

        var a = document.GetElementById("a")!.GetBoundingClientRect();
        var b = document.GetElementById("b")!.GetBoundingClientRect();

        Assert.True(b.Left >= a.Right - 0.5, $"a.Right {a.Right}, b.Left {b.Left}");
        Assert.Equal(a.Top, b.Top, 1);
    }

    [Fact]
    public async Task FloatedInlineListItemsLineUpHorizontally()
    {
        var document = await LoadAsync("<ul><li id=a style='display: inline; float: left'><a href='#'>A</a></li><li id=b style='display: inline; float: left'><a href='#'>B</a></li></ul>");

        var a = document.GetElementById("a")!.GetBoundingClientRect();
        var b = document.GetElementById("b")!.GetBoundingClientRect();

        Assert.True(b.Left >= a.Right - 0.5, $"a.Right {a.Right}, b.Left {b.Left}");
        Assert.Equal(a.Top, b.Top, 1);
    }

    [Fact]
    public async Task PlaceholderIsPainted()
    {
        var without = Render(await LoadAsync("<input>"));
        var with = Render(await LoadAsync("<input placeholder='Your name'>"));

        Assert.NotEqual(without, with);
    }

    [Fact]
    public async Task PlaceholderIsHiddenByValue()
    {
        var value = Render(await LoadAsync("<input value='Hi'>"));
        var both = Render(await LoadAsync("<input value='Hi' placeholder='Your name'>"));

        Assert.Equal(value, both);
    }

    [Fact]
    public async Task AFloatIsHitAboveALaterBlockOverlappingIt()
    {
        // Tower Defense: the block of buttons after the floated tower buttons covers them, as it
        // starts where the floats do; floats are painted (and hit) above the in-flow blocks
        var document = await LoadAsync("<style>body { margin: 0 }</style><div><button id=f style='float: left; width: 100px; height: 60px'>A</button></div><div id=b style='height: 140px'></div>");

        Assert.Equal("f", document.ElementFromPoint(50, 30)!.Id);
        Assert.Equal("f", document.Context.GetDomHarness().PrepareFrame().HitTestMap.HitTest(50, 30)?.Element.Id);
        Assert.Equal("b", document.ElementFromPoint(150, 30)!.Id);
    }

    [Fact]
    public async Task AFloatIsPaintedAboveALaterBlockOverlappingIt()
    {
        var document = await LoadAsync("<style>body { margin: 0 }</style><div style='float: left; width: 100px; height: 100px; background: red'></div><div style='height: 120px'></div><div style='height: 50px; margin-top: -40px; background: blue'></div><p id=p style='position: relative; margin: 0'>A</p>");

        using var rendered = SKBitmap.Decode(Render(document));
        Assert.Equal(SKColors.Red, rendered.GetPixel(50, 90));
        Assert.Equal(SKColors.Blue, rendered.GetPixel(150, 90));
    }

    [Theory]
    [InlineData("float: left")]
    [InlineData("display: inline-block")]
    [InlineData("")]
    public async Task APositionedBoxInABoxOfTheFlowIsPaintedAboveALaterBlock(string style)
    {
        // Tower Defense: the card shown for a floated tower button is painted above the buttons
        // after it, with the positioned boxes of the flow around it (CSS 2.2 Appendix E)
        var document = await LoadAsync($"<style>body {{ margin: 0; background: white }}</style><div style='height: 40px'><div style='{style}; width: 100px; height: 40px'><div style='position: relative; width: 100px; height: 100px; background: red'></div></div></div><div style='height: 50px; background: blue'></div>");

        using var rendered = SKBitmap.Decode(Render(document));
        Assert.Equal(SKColors.Red, rendered.GetPixel(50, 60));
        Assert.Equal(SKColors.Blue, rendered.GetPixel(150, 60));
    }

    [Fact]
    public async Task APositionedBoxPaintedWithTheFlowStaysInTheEffectsOfItsBox()
    {
        // only boxes opening no scope (e.g. an opacity) let it paint with the flow around them
        var document = await LoadAsync("<style>body { margin: 0; background: white }</style><div style='float: left; opacity: 0.5; width: 100px; height: 40px'><div style='position: relative; width: 100px; height: 100px; background: red'></div></div>");

        using var rendered = SKBitmap.Decode(Render(document));
        var color = rendered.GetPixel(50, 60);
        Assert.Equal(255, color.Red);
        Assert.InRange(color.Green, 100, 160);
    }

    [Fact]
    public async Task APositionedBoxShownInAFloatIsPaintedAboveALaterBlockInTheNextFrame()
    {
        var document = await LoadAsync("<style>body { margin: 0; background: white } #card { display: none; position: relative; width: 100px; height: 100px; background: red } .shown #card { display: block }</style><div style='height: 40px'><div id=f style='float: left; width: 100px; height: 40px'><div id=card></div></div></div><div style='height: 50px; background: blue'></div>");
        var harness = document.Context.GetDomHarness();
        harness.PrepareFrame();

        document.GetElementById("f")!.ClassList.Add("shown");
        var frame = harness.UpdateFrame() ?? harness.PrepareFrame();
        var pixels = frame.Rasterize();
        var offset = ((60 + frame.OverscanTop) * pixels.Width + 50) * 4;

        Assert.Equal(new byte[] { 255, 0, 0, 255 }, pixels.Data.Skip(offset).Take(4).ToArray());
    }

    [Fact]
    public async Task AnAbsoluteBoxAtItsStaticPositionKeepsItsMargins()
    {
        var document = await LoadAsync("<style>body { margin: 0 }</style><div style='position: relative; padding: 8px'><div style='height: 24px'></div><div id=a style='position: absolute; width: 32px; height: 40px; margin: 8px'></div><div id=b style='position: absolute; left: 50px; width: 32px; height: 40px; margin: 8px 4px'></div></div>");

        var a = document.GetElementById("a")!.GetBoundingClientRect();
        var b = document.GetElementById("b")!.GetBoundingClientRect();

        Assert.Equal(16d, a.Left, 1);
        Assert.Equal(40d, a.Top, 1);
        Assert.Equal(54d, b.Left, 1);
        Assert.Equal(40d, b.Top, 1);
    }

    [Fact]
    public async Task AReplacedElementWithAPercentageWidthPrefersItsNaturalWidth()
    {
        // a logo with width: 100% in a shrink-to-fit box (a flex item) is not as wide as the row
        var document = await LoadAsync("<style>body { margin: 0 }</style><div style='display: flex; width: 600px'><div id=w><svg id=s style='display: block; width: 100%; height: auto' width='132' height='36' viewBox='0 0 132 36'><rect width='132' height='36'/></svg></div><div>Menu</div></div>");

        Assert.Equal(132d, document.GetElementById("w")!.GetBoundingClientRect().Width, 1);
        Assert.Equal(132d, document.GetElementById("s")!.GetBoundingClientRect().Width, 1);
    }

    [Fact]
    public async Task AReplacedElementWithAPercentageHeightIsPaintedInItsBox()
    {
        // the height referred to the width of the containing block when painted, so the image
        // was painted taller than its box
        var document = await LoadAsync("<style>body { margin: 0; background: white }</style><div style='width: 60px; height: 40px'><svg style='display: block; width: 100%; height: 100%' viewBox='0 0 30 20'><rect width='30' height='20' fill='red'/></svg></div>");

        using var rendered = SKBitmap.Decode(Render(document));
        Assert.Equal(SKColors.Red, rendered.GetPixel(30, 35));
        Assert.Equal(SKColors.White, rendered.GetPixel(30, 50));
    }

    [Fact]
    public async Task AnSvgInABoxOfAnotherShapeFitsItsViewBox()
    {
        // a narrow caret icon in a square box is centered, not stretched (xMidYMid meet)
        var document = await LoadAsync("<style>body { margin: 0; background: white }</style><svg style='display: block; width: 40px; height: 40px' viewBox='0 0 10 20'><rect width='10' height='20' fill='red'/></svg>");

        using var rendered = SKBitmap.Decode(Render(document));
        Assert.Equal(SKColors.White, rendered.GetPixel(5, 20));
        Assert.Equal(SKColors.Red, rendered.GetPixel(20, 20));
        Assert.Equal(SKColors.White, rendered.GetPixel(35, 20));
    }

    [Theory]
    [InlineData("display: flex; flex-direction: column")]
    [InlineData("display: flex")]
    [InlineData("display: grid")]
    public async Task FlexAndGridItemsTakePercentagesFromTheirContainer(string container)
    {
        // found on anglesharp.github.io: a full-bleed banner (left: 50%; margin-left: -50vw) in a
        // column flex container kept a margin, as 50% was taken of the item's own width
        var document = await LoadAsync($"<style>body {{ margin: 0 }}</style><div style='width: 600px; {container}'><div id=i style='position: relative; left: 50%; width: 200px; padding-left: 10%; height: 20px'></div></div>");

        var rect = document.GetElementById("i")!.GetBoundingClientRect();

        Assert.Equal(300d, rect.Left, 1);
        Assert.Equal(260d, rect.Width, 1);
    }

    [Fact]
    public async Task InheritedTextPropertiesAndStaticInsetsNeedNoLayout()
    {
        // found on smapiot.com: jQuery reading font-size or visibility laid the page out each time
        var document = await LoadAsync("<style>body { margin: 0; font-size: 20px }</style><div id=d>x</div>");
        var element = document.GetElementById("d")!;
        _ = element.GetBoundingClientRect();
        var style = document.CreateElement("style");
        style.TextContent = "div { padding: 5px }";
        document.Head!.AppendChild(style);

        var computed = document.DefaultView!.GetComputedStyleOfScript(element);

        Assert.Equal("20px", computed.GetPropertyValue("font-size"));
        Assert.Equal("visible", computed.GetPropertyValue("visibility"));
        Assert.Equal("auto", computed.GetPropertyValue("top"));
        var harness = document.Context.GetDomHarness();
        var metrics = harness!.GetType().GetField("_metrics", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(harness);
        Assert.Null(metrics);
        // a size still needs the layout
        Assert.Equal("5px", computed.GetPropertyValue("padding-left"));
        Assert.NotNull(harness.GetType().GetField("_metrics", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(harness));
    }

    [Fact]
    public async Task RenderingLeavesTheStyleAttributeAsItIs()
    {
        // the transform was moved out of it once, which scripts reading el.style.transform saw
        var document = await LoadAsync("<style>body { margin: 0 }</style><div id=d style='transform: translateX(10px); width: 50px; height: 10px'></div>");
        var element = document.GetElementById("d")!;

        Assert.NotEmpty(Render(document));

        Assert.Equal("transform: translateX(10px); width: 50px; height: 10px", element.GetAttribute("style"));
        Assert.Null(element.GetAttribute("data-render-transform"));
        Assert.Equal(10d, element.GetBoundingClientRect().Left, 1);
    }

    private static SKBitmap RenderBitmap(IDocument document) => SKBitmap.Decode(Render(document));

    [Fact]
    public async Task FilteredBoxesOutsideOfTheViewportPaintNothingIntoIt()
    {
        const string Visible = "<div style='width: 100px; height: 100px; background: rgb(0, 0, 255)'></div>";
        var plain = await LoadAsync($"<style>body {{ margin: 0 }}</style>{Visible}");
        var filtered = await LoadAsync($"<style>body {{ margin: 0 }}</style>{Visible}<div style='margin-top: 1500px; width: 300px; height: 300px; background: rgb(0, 128, 0); filter: blur(20px)'></div>");

        Assert.Equal(Render(plain), Render(filtered));
    }

    [Fact]
    public async Task ABlurReachingIntoTheViewportIsPainted()
    {
        // the box is just below the viewport (600px), its blur reaches up into it
        var document = await LoadAsync("<style>body { margin: 0 }</style><div style='margin-top: 610px; width: 300px; height: 300px; background: rgb(0, 128, 0); filter: blur(20px)'></div>");
        using var bitmap = RenderBitmap(document);

        // white tinted by the green of the blur, but not far above it
        Assert.True(bitmap.GetPixel(150, 598).Red < 250);
        Assert.Equal(SKColors.White, bitmap.GetPixel(150, 400));
    }

    [Fact]
    public async Task ALargeImageDrawnSmallerAndRotatedIsPainted()
    {
        using var source = new SKBitmap(400, 400);
        source.Erase(new SKColor(0, 128, 0));
        using var encoded = SKImage.FromBitmap(source).Encode(SKEncodedImageFormat.Png, 100);
        var url = "data:image/png;base64," + Convert.ToBase64String(encoded.ToArray());
        var document = await LoadAsync($"<style>body {{ margin: 0 }}</style><img src='{url}' style='display: block; margin: 50px; width: 100px; height: 100px; transform: rotate(30deg)'>");
        using var bitmap = RenderBitmap(document);

        var center = bitmap.GetPixel(100, 100);
        Assert.InRange(center.Green, 120, 136);
        Assert.Equal(0, center.Red);
    }
}

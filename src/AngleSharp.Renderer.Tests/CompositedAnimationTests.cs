using AngleSharp;
using AngleSharp.Css;
using AngleSharp.Css.Dom;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Renderer.Rendering;

namespace AngleSharp.Renderer.Tests;

/// <summary>
/// An animation or transition changing only the transform or the opacity of a box brings the last
/// frame to the time now without a layout, painting the box under its new values; the frame looks
/// like a full layout at that time would.
/// </summary>
public sealed class CompositedAnimationTests
{
    [Theory]
    [InlineData("@keyframes spin { to { transform: rotate(360deg) } } #box { animation: spin 2s linear infinite }")]
    [InlineData("@keyframes fade { from { opacity: 0.2 } to { opacity: 0.9 } } #box { animation: fade 2s linear infinite alternate }")]
    [InlineData("@keyframes slide { from { transform: translateX(5px) } to { transform: translateX(80px) } } #box { animation: slide 2s ease-in-out infinite }")]
    [InlineData("#box { filter: blur(1px); transition: filter 2s linear } #box.on { filter: blur(6px) }")]
    [InlineData("@keyframes spin { to { transform: rotate(360deg) } } #box::after { content: ''; position: absolute; inset: 10px; background: rgb(0, 0, 255); animation: spin 2s linear infinite }")]
    public async Task AnimationFramesNeedNoLayoutAndLookLikeOne(string css)
    {
        var (document, harness) = await OpenAsync(css);
        var last = harness.PrepareFrame();

        if (css.Contains(".on"))
        {
            document.GetElementById("box")!.ClassList.Add("on");
            last = harness.UpdateFrame() ?? harness.PrepareFrame();
        }

        Assert.True(last.IsAnimating, "first frame animating");

        for (var tick = 1; tick <= 5; tick++)
        {
            harness.AdvanceTime(TimeSpan.FromMilliseconds(130));
            var patched = harness.UpdateFrame();

            Assert.NotNull(patched);
            Assert.True(patched!.IsAnimating, $"tick {tick} animating");
            Assert.True(patched.Metrics.IsIncremental, $"tick {tick} incremental, same frame: {ReferenceEquals(patched, last)}");
            var pixels = patched.Rasterize();
            last = harness.PrepareFrame();
            var full = last.Rasterize();
            Assert.True(Differences(pixels, full) == 0, $"tick {tick}: {Differences(pixels, full)} pixels differ from a layout");
        }
    }

    [Fact]
    public async Task AnimationFramesPaintTheBoxOnTheWay()
    {
        var (document, harness) = await OpenAsync("@keyframes slide { from { transform: translateX(0px) } to { transform: translateX(100px) } } #box { animation: slide 1s linear forwards; transform: translateX(1px) }");
        var before = harness.PrepareFrame();
        var y = (int)document.GetElementById("box")!.GetBoundingClientRect().Top + 30;
        var start = Color(before.Rasterize(), 15, y);

        harness.AdvanceTime(TimeSpan.FromMilliseconds(500));
        var halfway = harness.UpdateFrame()!.Rasterize();

        Assert.Equal(((byte)255, (byte)0, (byte)0), start);
        Assert.Equal(((byte)255, (byte)255, (byte)255), Color(halfway, 15, y));
        Assert.Equal(((byte)255, (byte)0, (byte)0), Color(halfway, 15 + 50, y));
    }

    [Theory]
    [InlineData("@keyframes spin { to { transform: rotate(360deg) } }", "rotate(90deg)")]
    [InlineData("@keyframes spin { from { transform: rotate(40deg) } }", "rotate(30deg)")]
    [InlineData("@keyframes spin { 50% { transform: rotate(80deg) } }", "rotate(40deg)")]
    public async Task KeyframesMissingAtAnEndAnimateFromTheElementsOwnValue(string keyframes, string expected)
    {
        var (document, harness) = await OpenAsync(keyframes + " #box { animation: spin 2s linear infinite }");
        harness.PrepareFrame();

        harness.AdvanceTime(TimeSpan.FromMilliseconds(500));

        Assert.Equal(expected, harness.GetAnimatedValue(document.GetElementById("box")!, "transform"));
    }

    [Fact]
    public async Task AnAnimationOfTheLayoutLaysItOutAgain()
    {
        var (_, harness) = await OpenAsync("@keyframes grow { from { width: 40px } to { width: 120px } } #box { animation: grow 2s linear infinite }");
        harness.PrepareFrame();

        harness.AdvanceTime(TimeSpan.FromMilliseconds(500));

        Assert.Null(harness.UpdateFrame());
    }

    [Theory]
    // the line under a link of a menu growing to its width, in a transition and in an animation
    [InlineData("#box::after { content: ''; position: absolute; left: 0; bottom: 0; width: 0; height: 4px; background: rgb(0, 0, 255); transition: width 2s linear } #box.on::after { width: 100% }")]
    [InlineData("@keyframes grow { from { width: 10px } to { width: 50px } } #box::after { content: ''; position: absolute; left: 0; bottom: 0; height: 4px; background: rgb(0, 0, 255); animation: grow 2s linear infinite }")]
    [InlineData("@keyframes grow { from { width: 40px } to { width: 120px } } #box { position: absolute; animation: grow 2s linear infinite }")]
    // with something inside of it that only changes its scopes
    [InlineData("@keyframes grow { from { width: 40px } to { width: 120px } } @keyframes fade { from { opacity: 0.2 } to { opacity: 0.9 } } #box { position: absolute; animation: grow 2s linear infinite } #inner { height: 10px; background: rgb(0, 0, 255); animation: fade 2s linear infinite }")]
    // hidden boxes paint nothing of their own, but what is visible in them
    [InlineData("@keyframes fade { from { opacity: 0.2; transform: none } to { opacity: 0.9; transform: translateY(20px) } } #box { visibility: hidden; animation: fade 2s linear infinite }")]
    [InlineData("@keyframes fade { from { opacity: 0.2; transform: none } to { opacity: 0.9; transform: translateY(20px) } } #box { visibility: hidden; animation: fade 2s linear infinite } #inner { visibility: visible; height: 10px; background: rgb(0, 0, 255) }")]
    [InlineData("@keyframes fade { from { opacity: 0.2; background-color: rgb(0, 0, 255) } to { opacity: 0.9; background-color: rgb(0, 255, 0) } } #box { display: flex; visibility: hidden; animation: fade 2s linear infinite } #inner { visibility: visible; width: 20px; height: 10px; background: rgb(0, 0, 255) }")]
    // a box getting its first scopes
    [InlineData("#box { position: absolute; opacity: 0.7; transition: transform 2s linear } #box.on { transform: translateY(20px) }")]
    [InlineData("#box { transition: transform 2s linear, opacity 2s linear } #box.on { transform: rotate(40deg); opacity: 0.2 } #inner { position: absolute; left: 5px; top: 5px; width: 20px; height: 20px; background: rgb(0, 0, 255) }")]
    [InlineData("#box { transition: filter 2s linear } #box.on { filter: blur(4px) }")]
    public async Task AnAnimationOfABoxStayingTheSameFromOutsideOnlyLaysOutThatBox(string css)
    {
        var (document, harness) = await OpenAsync(css);
        harness.PrepareFrame();

        if (css.Contains(".on"))
        {
            document.GetElementById("box")!.ClassList.Add("on");
            Assert.NotNull(harness.UpdateFrame());
        }

        for (var tick = 1; tick <= 5; tick++)
        {
            harness.AdvanceTime(TimeSpan.FromMilliseconds(130));
            var patched = harness.UpdateFrame();
            Assert.True(patched is not null, $"tick {tick} needs a layout");
            Assert.True(patched!.IsAnimating, $"tick {tick} animating");

            // every other frame is patched again
            if (tick % 2 == 0)
            {
                var pixels = patched.Rasterize();
                var full = harness.PrepareFrame().Rasterize();
                Assert.True(Differences(pixels, full) == 0, $"tick {tick}: {Differences(pixels, full)} pixels differ from a layout");
            }
        }
    }

    [Fact]
    public async Task AHiddenBoxRestyledWhileItIsAnimatedStaysHidden()
    {
        var (document, harness) = await OpenAsync("@keyframes fade { from { opacity: 0.2 } to { opacity: 0.9 } } #box { visibility: hidden; animation: fade 2s linear infinite } #box.on { background: rgb(0, 0, 255) }");
        harness.PrepareFrame();

        document.GetElementById("box")!.ClassList.Add("on");
        harness.AdvanceTime(TimeSpan.FromMilliseconds(130));

        var actual = (harness.UpdateFrame() ?? harness.PrepareFrame()).Rasterize();
        Assert.Equal(0, Differences(actual, harness.PrepareFrame().Rasterize()));
        Assert.Equal(((byte)255, (byte)255, (byte)255), Color(actual, 30, (int)document.GetElementById("box")!.GetBoundingClientRect().Top + 30));
    }

    [Fact]
    public async Task AFinishedAnimationEndsTheFramesToCome()
    {
        var (_, harness) = await OpenAsync("@keyframes spin { to { transform: rotate(90deg) } } #box { animation: spin 300ms linear; transform: rotate(10deg) }");
        harness.PrepareFrame();

        harness.AdvanceTime(TimeSpan.FromMilliseconds(400));
        var frame = harness.UpdateFrame();
        var full = harness.PrepareFrame();

        Assert.NotNull(frame);
        Assert.False(frame!.IsAnimating);
        Assert.Equal(0, Differences(frame.Rasterize(), full.Rasterize()));
    }

    [Theory]
    [InlineData("document removal")]
    [InlineData("display: none")]
    public async Task AnAnimationWhoseElementIsGoneEndsTheFramesToCome(string how)
    {
        var (document, harness) = await OpenAsync("@keyframes spin { to { transform: rotate(360deg) } } #box { position: absolute; animation: spin 2s linear infinite }");
        Assert.True(harness.PrepareFrame().IsAnimating);

        if (how == "display: none")
        {
            document.GetElementById("box")!.SetAttribute("style", how);
        }
        else
        {
            document.GetElementById("box")!.Remove();
        }

        // a host paints frames for as long as the last one was animating
        var frame = harness.UpdateFrame() ?? harness.PrepareFrame();

        for (var tick = 0; tick < 3 && frame.IsAnimating; tick++)
        {
            harness.AdvanceTime(TimeSpan.FromMilliseconds(16));
            frame = harness.UpdateFrame() ?? harness.PrepareFrame();
        }

        Assert.False(frame.IsAnimating);
    }

    [Fact]
    public async Task ATransitionOfTheTransformNeedsNoLayout()
    {
        var (document, harness) = await OpenAsync("#box { transform: translateX(2px); transition: transform 1s linear } #box.moved { transform: translateX(60px) }");
        harness.PrepareFrame();

        document.GetElementById("box")!.ClassList.Add("moved");
        harness.UpdateFrame();
        harness.AdvanceTime(TimeSpan.FromMilliseconds(400));
        var frame = harness.UpdateFrame();
        var full = harness.PrepareFrame();

        Assert.NotNull(frame);
        Assert.True(frame!.Metrics.IsIncremental);
        Assert.Equal(0, Differences(frame.Rasterize(), full.Rasterize()));
    }

    private const string RegisteredColor = "@property --c { syntax: '<color>'; inherits: false; initial-value: rgb(255, 0, 0) }";

    [Fact]
    public async Task AnAnimationOfARegisteredCustomPropertyChangesWhatUsesIt()
    {
        var (document, harness) = await OpenAsync(RegisteredColor + " @keyframes k { from { --c: rgb(255, 0, 0) } to { --c: rgb(0, 0, 255) } } #box { animation: k 1s linear forwards; background: var(--c) }");
        var box = document.GetElementById("box")!;
        harness.PrepareFrame();
        var y = (int)box.GetBoundingClientRect().Top + 30;

        harness.AdvanceTime(TimeSpan.FromMilliseconds(500));
        var (r, _, b) = Color((harness.UpdateFrame() ?? harness.PrepareFrame()).Rasterize(), 30, y);

        Assert.InRange(r, 100, 155);
        Assert.InRange(b, 100, 155);
    }

    [Fact]
    public async Task ATransitionOfARegisteredCustomPropertyChangesWhatUsesIt()
    {
        var (document, harness) = await OpenAsync(RegisteredColor + " #box { --c: rgb(255, 0, 0); background: var(--c); transition: --c 1s linear } #box.on { --c: rgb(0, 0, 255) }");
        var box = document.GetElementById("box")!;
        harness.PrepareFrame();
        var y = (int)box.GetBoundingClientRect().Top + 30;

        box.ClassList.Add("on");
        harness.UpdateFrame();
        // a run found between frames starts with the next one
        harness.AdvanceTime(TimeSpan.FromMilliseconds(16));
        harness.UpdateFrame();
        harness.AdvanceTime(TimeSpan.FromMilliseconds(500));
        var (r, _, b) = Color((harness.UpdateFrame() ?? harness.PrepareFrame()).Rasterize(), 30, y);
        harness.AdvanceTime(TimeSpan.FromMilliseconds(1000));
        var end = Color((harness.UpdateFrame() ?? harness.PrepareFrame()).Rasterize(), 30, y);

        Assert.InRange(r, 30, 225);
        Assert.InRange(b, 30, 225);
        Assert.Equal(((byte)0, (byte)0, (byte)255), end);
    }

    [Fact]
    public async Task ACustomPropertyThatIsNotRegisteredHasNoTransition()
    {
        var (document, harness) = await OpenAsync("#box { --c: rgb(255, 0, 0); background: var(--c); transition: --c 1s linear } #box.on { --c: rgb(0, 0, 255) }");
        var box = document.GetElementById("box")!;
        harness.PrepareFrame();
        var y = (int)box.GetBoundingClientRect().Top + 30;

        box.ClassList.Add("on");
        harness.UpdateFrame();
        harness.AdvanceTime(TimeSpan.FromMilliseconds(300));

        Assert.Equal(((byte)0, (byte)0, (byte)255), Color((harness.UpdateFrame() ?? harness.PrepareFrame()).Rasterize(), 30, y));
    }

    [Theory]
    [InlineData("other sheet")]
    [InlineData("other text")]
    [InlineData("other rule")]
    [InlineData("other keyframe")]
    [InlineData("removed")]
    public async Task AScriptReadsTheValuesOfTheKeyframesThereAre(string change)
    {
        // (the keyframes found are kept between frames, as scripts read styles all the time)
        var (document, _) = await OpenAsync("#box { animation: k 1s linear forwards paused; --c: none }");
        var head = document.Head!;
        head.AppendChild(CreateStyle("from { --c: first } to { --c: first }"));
        document.Context.GetDomHarness().PrepareFrame();
        Assert.Equal("first", Read());
        Assert.Equal("first", Read());
        var style = (IHtmlStyleElement)head.LastElementChild!;
        var sheet = (ICssStyleSheet)style.Sheet!;

        switch (change)
        {
            case "other sheet":
                style.Remove();
                head.AppendChild(CreateStyle("from { --c: second } to { --c: second }"));
                break;
            case "other text":
                style.TextContent = "@keyframes k { from { --c: second } to { --c: second } }";
                break;
            case "other rule":
                sheet.RemoveAt(0);
                sheet.Insert("@keyframes k { from { --c: second } to { --c: second } }", 0);
                break;
            case "other keyframe":
                ((ICssKeyframeRule)((ICssKeyframesRule)sheet.Rules[0]).Rules[0]).Style.SetProperty("--c", "second");
                break;
            case "removed":
                style.Remove();
                break;
        }

        Assert.Equal(change == "removed" ? "none" : "second", Read());

        string Read() => document.DefaultView!.GetComputedStyle(document.GetElementById("box")!).GetPropertyValue("--c").Trim();

        IElement CreateStyle(string keyframes)
        {
            var element = document.CreateElement("style");
            element.TextContent = $"@keyframes k {{ {keyframes} }}";
            return element;
        }
    }

    [Theory]
    [InlineData("#box { animation: spin 2s linear infinite }", "class", "on", "#box.on { background: rgb(0, 200, 0) }")]
    [InlineData("#box { animation: spin 2s linear infinite }", "class", "on", "#box.on { animation-duration: 3s; translate: 10px }")]
    [InlineData("#box { animation: spin 2s linear infinite }", "style", "opacity: 0.5; background: rgb(0, 0, 200)", "")]
    [InlineData("#box::after { content: ''; position: absolute; inset: 10px; background: rgb(0, 0, 255); animation: spin 2s linear infinite }", "class", "on", "#box.on::after { background: rgb(0, 200, 0) }")]
    [InlineData("#box::after { content: ''; position: absolute; inset: 10px; background: currentcolor; animation: spin 2s linear infinite }", "style", "color: rgb(0, 200, 0)", "")]
    [InlineData("#box::after { content: ''; position: absolute; inset: 10px; background: var(--c); animation: spin 2s linear infinite } #box { --c: blue }", "style", "--c: rgb(0, 200, 0)", "")]
    [InlineData("#inner { height: 20px; background: rgb(0, 0, 255); animation: tint 2s linear infinite } @keyframes tint { from { color: red } to { color: blue } }", "class", "on", "#box.on #inner { border: 2px solid currentcolor }")]
    [InlineData("#box { animation: k 2s linear infinite } #inner { height: 20px; background: var(--c); animation: spin 2s linear infinite } @keyframes k { from { --c: rgb(255, 0, 0) } to { --c: rgb(0, 0, 255) } }", "class", "on", "#box.on { opacity: 0.5 }")]
    public async Task AnAnimatedBoxIsStyledAnewOnceItChanges(string css, string attribute, string value, string rule)
    {
        var (document, harness) = await OpenAsync($"@property --c {{ syntax: '<color>'; inherits: true; initial-value: rgb(255, 0, 0) }} @keyframes spin {{ to {{ transform: rotate(360deg) }} }} {css} {rule}");
        var box = document.GetElementById("box")!;
        harness.PrepareFrame();

        for (var tick = 1; tick <= 9; tick++)
        {
            harness.AdvanceTime(TimeSpan.FromMilliseconds(70));

            if (tick == 4)
            {
                box.SetAttribute(attribute, value);
            }
            else if (tick == 7)
            {
                box.RemoveAttribute(attribute);
            }

            var patched = (harness.UpdateFrame() ?? harness.PrepareFrame()).Rasterize();

            // (a full layout now and then, so that the others start from patched frames)
            if (tick % 3 != 1)
            {
                Assert.True(Differences(patched, harness.PrepareFrame().Rasterize()) == 0, $"tick {tick}");
            }
        }
    }

    [Theory]
    [InlineData("#box::after", "#outer { display: none }", false)]
    [InlineData("#box::after", "#outer.off { display: none }", true)]
    [InlineData("#box::after", "#box { display: none }", false)]
    [InlineData("#box::after", "#outer.off #box { display: none }", true)]
    [InlineData("#box", "#outer { display: none }", false)]
    [InlineData("#box", "#outer.off { display: none }", true)]
    [InlineData("#box", "#box { display: none }", false)]
    [InlineData("#box", "#outer.off #box { display: none }", true)]
    public async Task AnAnimationOfABoxThatIsNotRenderedNeedsNoLayout(string animated, string css, bool hidesLater)
    {
        // (a layout for a script reads the styles of a large page ahead, also those of what is not rendered)
        var (document, harness) = await OpenAsync($"@keyframes spin {{ to {{ transform: rotate(360deg) }} }} #box::after {{ content: ''; position: absolute; inset: 10px; background: blue }} {animated}, #seen {{ animation: spin 2s linear infinite }} #seen {{ height: 20px; background: green }} #box.active, #box.active::after {{ background: red }} {css}",
            "<div id=outer><div id=box></div></div><div id=seen></div>" + string.Concat(Enumerable.Repeat("<p>more</p>", 600)));
        harness.PrepareFrame();
        harness.AdvanceTime(TimeSpan.FromMilliseconds(70));
        Assert.NotNull(harness.UpdateFrame());

        if (hidesLater)
        {
            document.GetElementById("outer")!.ClassName = "off";
        }

        // the script has the next frame laid out
        document.Head!.AppendChild(document.CreateElement("style")).TextContent = "@layer a { p { margin: 1px } }";
        document.GetElementById("seen")!.GetBoundingClientRect();

        for (var tick = 1; tick <= 8; tick++)
        {
            harness.AdvanceTime(TimeSpan.FromMilliseconds(70));

            // (e.g. a carousel goes on in a section that is hidden at this width)
            if (tick is 3 or 6)
            {
                document.GetElementById("box")!.ClassName = tick == 3 ? "active" : "";
            }

            var frame = harness.UpdateFrame();
            Assert.True(frame is not null, $"tick {tick}");
            var patched = frame!.Rasterize();

            if (tick % 4 == 0)
            {
                Assert.Equal(0, Differences(patched, harness.PrepareFrame().Rasterize()));
            }
        }
    }

    private static int Differences(RenderedPixels a, RenderedPixels b)
    {
        var count = 0;

        for (var i = 0; i < a.Data.Length; i += 4)
        {
            if (Math.Abs(a.Data[i] - b.Data[i]) > 2 || Math.Abs(a.Data[i + 1] - b.Data[i + 1]) > 2 || Math.Abs(a.Data[i + 2] - b.Data[i + 2]) > 2)
            {
                count++;
            }
        }

        return count;
    }

    private static (byte R, byte G, byte B) Color(RenderedPixels pixels, int x, int y)
    {
        var offset = (y * pixels.RowBytes) + (x * 4);
        return (pixels.Data[offset], pixels.Data[offset + 1], pixels.Data[offset + 2]);
    }

    private static async Task<(IDocument Document, IDomHarness Harness)> OpenAsync(string css, string body = """<p>text before</p><div id="box"><div id="inner"></div></div><p>text after</p>""")
    {
        var context = BrowsingContext.New(Configuration.Default
            .WithCss()
            .WithRenderDevice(new DefaultRenderDevice { ViewPortWidth = 300, ViewPortHeight = 200, DeviceWidth = 300, DeviceHeight = 200, FontSize = 16 }));
        var document = await context.OpenAsync(request => request.Content($$"""
            <html><head><style>
              html, body { margin: 0 }
              #box { position: relative; margin: 10px; width: 60px; height: 60px; background: rgb(255, 0, 0) }
              {{css}}
            </style></head><body>{{body}}</body></html>
            """));
        return (document, document.Context.GetDomHarness());
    }
}

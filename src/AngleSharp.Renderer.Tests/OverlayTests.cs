namespace AngleSharp.Renderer.Tests;

using System.Linq;
using AngleSharp;
using AngleSharp.Css;
using AngleSharp.Dom;

/// <summary>
/// Tooltips, dialogs and link previews are boxes out of the flow that scripts add to the body and
/// show: nothing else of the page changes by them, so the frame is patched, with the box where it
/// paints among the positioned boxes of the page.
/// </summary>
public sealed class OverlayTests
{
    private const string Style = """
        html, body { margin: 0; padding: 0; font: 16px sans-serif; }
        p { margin: 0; }
        .relative { position: relative; height: 30px; background: rgb(200, 200, 0); }
        .below { position: relative; z-index: -1; height: 20px; background: rgb(0, 200, 200); }
        .header { position: sticky; top: 0; z-index: 5; height: 20px; background: rgb(200, 0, 200); }
        .above { position: absolute; z-index: 100; left: 60px; top: 10px; width: 60px; height: 60px; background: rgb(0, 0, 0); }
        .overlay { width: 100px; height: 80px; left: 30px; top: 15px; background: rgb(0, 0, 200); color: rgb(255, 255, 255); }
        .absolute { position: absolute; }
        .fixed { position: fixed; }
        .cover { position: fixed; inset: 0; background: rgba(0, 0, 0, 0.5); }
        """;

    public static TheoryData<string, string, string> Overlays()
    {
        var data = new TheoryData<string, string, string>();

        foreach (var body in new[] { "", "position: relative", "position: relative; z-index: 0", "margin: 8px; padding: 4px", "overflow: hidden", "opacity: 0.5", "transform: translateX(5px)", "display: flex; flex-direction: column", "display: grid", "display: flex; position: relative" })
        {
            foreach (var (classes, style) in new[] { ("absolute", ""), ("fixed", ""), ("absolute", "z-index: 1"), ("absolute", "z-index: 100"), ("fixed", "z-index: 110"), ("cover", ""), ("absolute", "z-index: -1"), ("absolute", "left: auto; right: 5px; top: auto; bottom: 5px") })
            {
                data.Add(body, classes, style);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Overlays))]
    public async Task ABoxAddedToTheBodyLooksLikeInAFullFrame(string body, string classes, string style)
    {
        var (document, harness) = await OpenAsync(body);
        // what opens a scope around its content keeps the box in it, which only a layout of it knows
        var isPatched = !style.Contains("-1", StringComparison.Ordinal) && !body.Contains("opacity", StringComparison.Ordinal) && !body.Contains("transform", StringComparison.Ordinal);
        var overlay = Create(document, classes, $"{style}; display: none");

        AssertIsPatched(harness, () => document.Body!.AppendChild(overlay), isSeen: false, isPatched: true);
        AssertIsPatched(harness, () => overlay.SetAttribute("style", style), isSeen: null, isPatched);
        AssertIsPatched(harness, () => overlay.SetAttribute("style", $"{style}; margin: 3px"), isSeen: null, isPatched);
        AssertIsPatched(harness, () => overlay.SetAttribute("style", $"{style}; display: none"), isSeen: null, isPatched);
        AssertIsPatched(harness, () => overlay.SetAttribute("style", style), isSeen: null, isPatched);
        AssertIsPatched(harness, () => overlay.Remove(), isSeen: null, isPatched);
        AssertIsPatched(harness, () => document.Body!.AppendChild(overlay), isSeen: null, isPatched);
    }

    [Fact]
    public async Task ChangesWithoutAFullFrameInBetweenLookLikeOne()
    {
        var (document, harness) = await OpenAsync("");
        var first = Create(document, "absolute", "z-index: 110");
        var second = Create(document, "fixed", "z-index: 110; left: 50px; top: 25px; background: rgb(0, 200, 0)");
        var third = Create(document, "absolute", "left: 70px; top: 30px; background: rgb(200, 0, 0)");
        var changes = new Action[]
        {
            () => document.Body!.AppendChild(first),
            () => document.Body!.AppendChild(second),
            () => document.Body!.InsertBefore(third, first),
            () => first.SetAttribute("style", "display: none"),
            () => { first.SetAttribute("style", "z-index: 110"); third.SetAttribute("style", "left: 75px; top: 33px; background: rgb(200, 0, 0)"); },
            () => second.Remove(),
            () => { document.Body!.AppendChild(second); second.SetAttribute("style", "display: none"); },
            () => { second.SetAttribute("style", "z-index: 100; left: 50px; top: 25px; background: rgb(0, 200, 0)"); second.InnerHtml = "<p>Later</p><p class=relative></p>"; },
            () => harness.SetHoveredElement(document.GetElementById("text")),
            () => { first.Remove(); document.Body!.AppendChild(first); },
        };

        foreach (var change in changes)
        {
            change();
            var frame = harness.UpdateFrame();
            Assert.True(frame is not null, $"change {Array.IndexOf(changes, change)}");

            // (a frame of another document that went through the same, to not start anew here)
            var rects = document.QuerySelectorAll("body *").Select(Describe).ToList();
            var expected = await RenderAnewAsync(document);
            Assert.Equal(expected.Pixels, frame!.Rasterize().Data);
            Assert.Equal(expected.Rects, rects);
        }
    }

    [Fact]
    public async Task ABoxIsMeasuredWithoutAFullLayoutRightAfterItWasAdded()
    {
        var (document, harness) = await OpenAsync("");
        var overlay = Create(document, "absolute", "width: auto; height: auto");

        document.Body!.AppendChild(overlay);
        var width = overlay.GetBoundingClientRect().Width;
        overlay.SetAttribute("style", $"left: {(int)width}px; width: auto; height: auto");

        Assert.Equal((int)width, overlay.GetBoundingClientRect().Left);
        Assert.NotNull(harness.UpdateFrame());
        Assert.Equal((await RenderAnewAsync(document)).Pixels, harness.UpdateFrame()!.Rasterize().Data);
    }

    [Theory]
    [InlineData("<div id='x'>In the flow</div>")]
    [InlineData("<span id='x'>Inline</span>")]
    [InlineData("<div id='x' class='absolute'>Where it would be in the flow</div>")]
    [InlineData("<div id='x' style='float: left'>Floating</div>")]
    [InlineData("<div id='x' class='header'>Sticky</div>")]
    [InlineData("<div id='x' class='relative'>Relative</div>")]
    [InlineData("<div id='x' class='overlay absolute' style='counter-increment: c'>Counting</div>")]
    public async Task AnyOtherBoxAddedToTheBodyLooksLikeInAFullFrame(string html)
    {
        var (document, harness) = await OpenAsync("", "body > :last-child { outline: 1px solid rgb(9, 9, 9); } body > div + .absolute { color: rgb(200, 0, 0); } #last::after { content: counter(c); }");
        var template = document.CreateElement("div");
        template.InnerHtml = html;
        var added = template.FirstElementChild!;

        AssertIsPatched(harness, () => document.Body!.AppendChild(added), isSeen: null, isPatched: false);
        AssertIsPatched(harness, () => document.Body!.InsertBefore(added, document.Body.FirstChild), isSeen: null, isPatched: false);
        AssertIsPatched(harness, () => added.Remove(), isSeen: null, isPatched: false);
    }

    [Theory]
    [InlineData("body > :last-child { color: rgb(200, 0, 0); }", true)]
    [InlineData("body > p:last-of-type, body > div:last-child { color: rgb(200, 0, 0); }", true)]
    [InlineData("body > *:not(:last-child) { color: rgb(200, 0, 0); } :first-child { text-indent: 1px; } * + * { word-spacing: 2px; }", true)]
    [InlineData(":is(p, section):last-child { color: rgb(200, 0, 0); }", true)]
    [InlineData("body > p:nth-last-child(2) { color: rgb(200, 0, 0); }", true)]
    [InlineData("body > p:nth-last-of-type(1) { color: rgb(200, 0, 0); } :empty { color: rgb(0, 200, 0); }", true)]
    [InlineData("body:last-child > p { color: rgb(200, 0, 0); }", true)]
    [InlineData("p:has(+ .overlay) { color: rgb(200, 0, 0); }", false)]
    [InlineData("#text:has(~ div.overlay.absolute) { color: rgb(200, 0, 0); }", false)]
    [InlineData("body:has(> .overlay) #text { color: rgb(200, 0, 0); }", false)]
    [InlineData("p:not(body > :last-child) { color: rgb(200, 0, 0); }", false)]
    [InlineData("#last:last-child { display: none; }", false)]
    public async Task ABoxAddedAfterOthersPatchesWhatWasTheLastOne(string css, bool isPatched)
    {
        var (document, harness) = await OpenAsync("", css);
        var overlay = Create(document, "absolute", "");

        AssertIsPatched(harness, () => document.Body!.AppendChild(overlay), isSeen: null, isPatched);
        AssertIsPatched(harness, () => overlay.Remove(), isSeen: null, isPatched);
        AssertIsPatched(harness, () => document.Body!.AppendChild(document.CreateElement("script")), isSeen: null, isPatched);
        AssertIsPatched(harness, () => document.Body!.AppendChild(overlay), isSeen: null, isPatched);
        AssertIsPatched(harness, () => document.Body!.InsertBefore(document.CreateElement("script"), document.Body.FirstChild), isSeen: null, isPatched: false);
        AssertIsPatched(harness, () => { overlay.Remove(); document.Body!.AppendChild(overlay); }, isSeen: null, isPatched);
        AssertIsPatched(harness, () => { document.Body!.AppendChild(Create(document, "fixed", "left: 5px")); overlay.Remove(); }, isSeen: null, isPatched: false);
    }

    [Theory]
    [InlineData("z-index: 1", "z-index: 101")]
    [InlineData("z-index: 101", "z-index: 1")]
    [InlineData("z-index: 101", "z-index: -1")]
    public async Task ABoxGivenAnotherZIndexPaintsInItsOrder(string before, string after)
    {
        var (document, harness) = await OpenAsync("");
        var overlay = Create(document, "absolute", before);
        document.Body!.AppendChild(overlay);
        harness.PrepareFrame();

        AssertIsPatched(harness, () => overlay.SetAttribute("style", after), isSeen: true, isPatched: false);
    }

    private static IElement Create(IDocument document, string classes, string style)
    {
        var overlay = document.CreateElement("div");
        overlay.ClassName = $"overlay {classes}";
        overlay.SetAttribute("style", style);
        overlay.InnerHtml = "<p>Preview</p>";
        return overlay;
    }

    private static string Describe(IElement element)
    {
        var rect = element.GetBoundingClientRect();
        return FormattableString.Invariant($"{element.LocalName} {rect.Left:F2},{rect.Top:F2},{rect.Width:F2},{rect.Height:F2}");
    }

    private static void AssertIsPatched(IDomHarness harness, Action change, bool? isSeen, bool isPatched)
    {
        var before = (harness.UpdateFrame() ?? harness.PrepareFrame()).Rasterize().Data;
        change();
        var frame = harness.UpdateFrame();

        if (isPatched)
        {
            Assert.NotNull(frame);
        }

        frame ??= harness.PrepareFrame();
        var actual = frame.Rasterize().Data;

        if (isSeen is { } seen)
        {
            Assert.Equal(seen, !actual.SequenceEqual(before));
        }

        Assert.Equal(harness.PrepareFrame().Rasterize().Data, actual);
    }

    private static async Task<(byte[] Pixels, List<string> Rects)> RenderAnewAsync(IDocument document)
    {
        var copy = await NewContext().OpenAsync(request => request.Content(document.ToHtml()));
        var harness = copy.Context.GetDomHarness();
        return (harness.PrepareFrame().Rasterize().Data, copy.QuerySelectorAll("body *").Select(Describe).ToList());
    }

    private static IBrowsingContext NewContext() => BrowsingContext.New(Configuration.Default
        .WithCss()
        .WithRenderDevice(new DefaultRenderDevice
        {
            ViewPortWidth = 300,
            ViewPortHeight = 200,
            DeviceWidth = 300,
            DeviceHeight = 200,
            FontSize = 16,
        }));

    private static async Task<(IDocument Document, IDomHarness Harness)> OpenAsync(string body, string css = "")
    {
        var context = NewContext();
        var document = await context.OpenAsync(request => request.Content(
            $"""<!doctype html><html><head><style>{Style}{css}</style></head><body style="{body}"><div class="header"></div><div class="relative"><p>Relative</p></div><div class="below"></div><p id="text">Text</p><div><div class="above"></div><p>Text</p></div><p id="last">Last</p></body></html>"""));
        var harness = context.GetDomHarness();
        harness.PrepareFrame();
        return (document, harness);
    }
}

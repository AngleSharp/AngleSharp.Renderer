namespace AngleSharp.Renderer.Tests;

using AngleSharp;
using AngleSharp.Css;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Renderer.Rendering;

/// <summary>
/// A change of an element's state that the DOM does not see (hover, focus) only styles and lays
/// out again what a selector of that state refers to, and the frame is patched (see
/// <see cref="IDomHarness.UpdateFrame"/>) when that is confined to the element and its descendants.
/// </summary>
public sealed class StateInvalidationTests
{
    private const string Style = """
        html, body { margin: 0; padding: 0; font-family: sans-serif; }
        .card { margin: 10px; padding: 8px; width: 200px; }
        .title { color: rgb(0, 0, 0); }
        p { margin: 0; }
        """;

    [Theory]
    [InlineData(".card:hover .title { color: rgb(200, 0, 0); }")]
    [InlineData(".card:hover { background: rgb(0, 0, 200); }")]
    [InlineData(":is(.card:hover, .card:focus-within) .title { color: rgb(200, 0, 0); }")]
    [InlineData(".card:not(:hover) .title { color: rgb(0, 200, 0); }")]
    public async Task HoveringPatchesTheFrameToWhatALayoutShows(string rule)
    {
        var (document, harness) = await OpenAsync(rule, """<div class="card" id="card"><p class="title">Title</p></div><div class="card"><p>Other</p></div>""");
        var before = harness.PrepareFrame();

        harness.SetHoveredElement(document.GetElementById("card")!.FirstElementChild);
        var patched = harness.UpdateFrame();

        Assert.NotNull(patched);
        Assert.NotSame(before, patched);
        Assert.True(patched!.Metrics.IsIncremental);
        Assert.Equal(harness.PrepareFrame().Rasterize().Data, patched.Rasterize().Data);
        Assert.NotEqual(before.Rasterize().Data, patched.Rasterize().Data);
    }

    [Theory]
    [InlineData(".card:hover { background-color: rgb(0, 0, 200); border-color: rgb(200, 0, 0); }")]
    [InlineData(".card:hover { outline: 3px solid rgb(0, 200, 0); box-shadow: 2px 2px 4px rgb(0, 0, 0); }")]
    [InlineData(".card:hover .title { color: rgb(200, 0, 0); }")]
    [InlineData(".card:hover .title { text-decoration: underline; }")]
    [InlineData(".card:hover::before { background-color: rgb(0, 0, 200); }")]
    public async Task APaintOnlyChangeRepaintsTheFrameWithoutLayingItOut(string rule)
    {
        var (document, harness) = await OpenAsync(
            ".card { border: 2px solid rgb(0, 0, 0); } .card::before { content: 'x'; display: block; background-color: rgb(0, 200, 0); } " + rule,
            """<div class="card" id="card"><p class="title">Title</p></div><div class="card"><p>Other</p></div>""");
        var before = harness.PrepareFrame();

        harness.SetHoveredElement(document.GetElementById("card")!.FirstElementChild);
        var patched = harness.UpdateFrame();

        Assert.NotNull(patched);
        Assert.True(patched!.Metrics.IsIncremental);
        // the boxes stayed where they were: the frame's map of them, too
        Assert.Same(before.HitTestMap, patched.HitTestMap);
        Assert.Equal(harness.PrepareFrame().Rasterize().Data, patched.Rasterize().Data);
        Assert.NotEqual(before.Rasterize().Data, patched.Rasterize().Data);
    }

    [Fact]
    public async Task ACursorChangeMapsTheBoxesAgain()
    {
        var (document, harness) = await OpenAsync(".card:hover { cursor: pointer; background-color: rgb(0, 0, 200); }", """<div class="card" id="card"><p class="title">Title</p></div>""");
        var before = harness.PrepareFrame();

        harness.SetHoveredElement(document.GetElementById("card"));
        var patched = harness.UpdateFrame();

        Assert.NotNull(patched);
        Assert.NotSame(before.HitTestMap, patched!.HitTestMap);
        Assert.Equal("pointer", patched.HitTestMap.HitTest(20, 20)?.Cursor);
    }

    [Theory]
    [InlineData(":where(.link):hover { color: rgb(200, 0, 0); }")]
    [InlineData(":is(a.link, span.link):hover { color: rgb(200, 0, 0); }")]
    [InlineData("[data-a=\"1\"] :where(.link):where([data-b]):hover { color: rgb(200, 0, 0); }")]
    [InlineData(".suggester .card:hover .title { color: rgb(200, 0, 0); }")]
    [InlineData(".suggester > div:hover p { color: rgb(200, 0, 0); }")]
    public async Task HoveringWhatTheArgumentsOfASelectorRuleOutKeepsTheFrame(string rule)
    {
        var (document, harness) = await OpenAsync(rule, """<div class="card" id="card" data-a="1"><p class="title">Title</p></div>""");
        var frame = harness.PrepareFrame();

        harness.SetHoveredElement(document.GetElementById("card")!.FirstElementChild);

        Assert.Same(frame, harness.UpdateFrame());
    }

    [Fact]
    public async Task HoveringWhatIsNotRenderedKeepsTheFrame()
    {
        var (document, harness) = await OpenAsync("a:hover { color: rgb(200, 0, 0); background: rgb(0, 0, 200); }", """<div style="display: none"><ul><li><a id="link" href="#">Hidden</a></li></ul></div><p>Shown</p>""");
        var frame = harness.PrepareFrame();

        harness.SetHoveredElement(document.GetElementById("link"));

        Assert.Same(frame, harness.UpdateFrame());
    }

    [Fact]
    public async Task HoveringWhatNoSelectorRefersToKeepsTheFrame()
    {
        var (document, harness) = await OpenAsync(".other:hover { color: red; }", """<div class="card" id="card"><p class="title">Title</p></div>""");
        var frame = harness.PrepareFrame();

        harness.SetHoveredElement(document.GetElementById("card"));

        Assert.Same(frame, harness.UpdateFrame());
    }

    [Theory]
    [InlineData("summary:has(a:hover) { color: rgb(200, 0, 0); }")]
    [InlineData(":is(.list summary):hover:has(a:hover) { color: rgb(200, 0, 0); }")]
    public async Task HoveringWhatARelationalSelectorLooksForOutsideOfItsSubjectKeepsTheFrame(string rule)
    {
        var (document, harness) = await OpenAsync(rule, """<div class="card"><a id="link" href="#">Link</a></div><details><summary>S</summary></details>""");
        var frame = harness.PrepareFrame();

        harness.SetHoveredElement(document.GetElementById("link"));

        Assert.Same(frame, harness.UpdateFrame());
    }

    [Theory]
    [InlineData("summary:has(a:hover) { color: rgb(200, 0, 0); }")]
    [InlineData("details:not(:has(a:hover)) { color: rgb(200, 0, 0); }")]
    [InlineData("summary:has(+ a:hover) { color: rgb(200, 0, 0); }")]
    public async Task HoveringWhatARelationalSelectorLooksForNeedsALayout(string rule)
    {
        var (document, harness) = await OpenAsync(rule, """<details open><summary><a id="link" href="#">Link</a></summary><a href="#">Next</a></details>""");
        harness.PrepareFrame();
        var link = rule.Contains('+') ? document.QuerySelectorAll("a")[1] : document.GetElementById("link");

        harness.SetHoveredElement(link);

        Assert.Null(harness.UpdateFrame());
    }

    [Theory]
    // the lines of a link are painted across the text of everything in it
    [InlineData("a { text-decoration: none; } a:hover { text-decoration: underline; }")]
    [InlineData("a { text-decoration: underline; } a:hover { text-decoration: none; }")]
    [InlineData("a { text-decoration: none; } a:hover { text-decoration: underline; color: rgb(200, 0, 0); }")]
    [InlineData("a { text-decoration: none; } a:hover { text-decoration-line: line-through; text-decoration-style: wavy; text-decoration-color: rgb(0, 200, 0); text-decoration-thickness: 2px; } i { font-size: 30px; }")]
    [InlineData("a { text-decoration: none; } a:hover { text-decoration: underline; } i { text-decoration: none; }")]
    [InlineData("a { text-decoration: none; } a:hover { text-decoration: underline; } i { text-decoration: overline; color: rgb(0, 200, 0); }")]
    [InlineData(".card { text-decoration: overline; } a { text-decoration: none; } a:hover { text-decoration: underline; }")]
    [InlineData("a { text-decoration: none; } a:hover { text-decoration: underline; } .card { width: 80px; }")]
    [InlineData("a { text-decoration: none; } a:hover { text-decoration: underline; } .card { width: 80px; text-align: justify; }")]
    [InlineData("a { text-decoration: none; } a:hover { text-decoration: underline; } .card { word-spacing: 4px; }")]
    [InlineData("a { text-decoration: none; } a:hover { text-decoration: underline; } .card { direction: rtl; }")]
    [InlineData("a { text-decoration: none; } a:hover { text-decoration: underline; } i { display: inline-block; padding: 2px; }")]
    public async Task HoveringALinkRepaintsTheLinesAcrossTheElementsInIt(string rule)
    {
        var (document, harness) = await OpenAsync(rule, $"""<div class="card">Text <a id="link" href="#">See <i>this fi</i> other <b>one</b> <img src="{Pixel}" width="10" height="10"> here </a> and more</div>""");
        var before = harness.PrepareFrame();

        AssertIsRepainted(harness, before, document.GetElementById("link"));
    }

    [Theory]
    [InlineData("::after { content: ''; display: block; height: 2px; }")]
    [InlineData("::after { content: ''; display: block; height: 2px; background-color: currentcolor; }")]
    [InlineData("::before { content: '>'; }")]
    [InlineData("::before { content: '> '; display: inline-block; padding: 2px; border: 1px solid; }")]
    [InlineData("::after { content: 'more'; position: absolute; }")]
    public async Task HoveringAnElementRepaintsWhatItsPseudoElementsInherit(string pseudo)
    {
        var rule = "#link { color: rgb(0, 0, 200); } #link:hover { color: rgb(200, 0, 0); text-decoration: underline; } #link" + pseudo;
        var (document, harness) = await OpenAsync(rule, """<div class="card"><a id="link" href="#">Link</a> and more</div>""");
        var before = harness.PrepareFrame();

        AssertIsRepainted(harness, before, document.GetElementById("link"));
    }

    [Theory]
    [InlineData(".box:hover + .tip { color: rgb(200, 0, 0); }")]
    [InlineData(".box:hover ~ .tip { color: rgb(200, 0, 0); }")]
    [InlineData(".box:hover + .tip + p { color: rgb(200, 0, 0); }")]
    [InlineData(".box:hover ~ p i { background-color: rgb(200, 0, 0); }")]
    [InlineData(":is(.box:hover, .box:focus) + .tip { color: rgb(200, 0, 0); }")]
    [InlineData(":is(.box:hover + .tip) + p { color: rgb(200, 0, 0); }")]
    [InlineData(".box:not(:hover) + .tip { color: rgb(200, 0, 0); }")]
    [InlineData(".box:hover + .tip::before { background-color: rgb(200, 0, 0); } .tip::before { content: ''; display: block; height: 4px; }")]
    public async Task HoveringWhatStylesItsSiblingsRepaintsThem(string rule)
    {
        var (document, harness) = await OpenAsync(rule, """<div class="box" id="box">Box</div><div class="tip">Tip</div><p>Other <i>text</i></p>""");
        var before = harness.PrepareFrame();

        AssertIsRepainted(harness, before, document.GetElementById("box"));
    }

    [Theory]
    [InlineData("a:hover { background-color: rgb(200, 200, 0); }")]
    [InlineData("a:hover { background-color: rgb(200, 200, 0); } a { border-radius: 4px; padding: 2px; }")]
    [InlineData("a { border: 1px solid; background-color: rgb(200, 200, 0); } a:hover { background: none; border-color: rgb(200, 0, 0); color: rgb(0, 0, 200); }")]
    [InlineData("a:hover { background-color: rgb(200, 200, 0); } a { position: relative; top: 2px; }")]
    [InlineData("a:hover i { background-color: rgb(200, 200, 0); } i { border-right: 2px solid rgb(0, 200, 0); }")]
    [InlineData("a:hover { background-color: rgb(200, 200, 0); } .card { direction: rtl; }")]
    [InlineData("a:hover { background-image: linear-gradient(rgb(200, 0, 0), rgb(0, 0, 200)); }")]
    public async Task HoveringAnInlineBoxRepaintsItsDecorationsOnEachLine(string rule)
    {
        var (document, harness) = await OpenAsync(rule, """<div class="card">Some text with <a id="link" href="#">a link <i>on several</i> lines of it</a> and more</div>""");
        var before = harness.PrepareFrame();

        AssertIsRepainted(harness, before, document.GetElementById("link"));
    }

    [Fact]
    public async Task HoveringWhatResizesASiblingPatchesTheFrame()
    {
        var (document, harness) = await OpenAsync(".box:hover + .tip { padding: 10px; } .tip { position: absolute; }", """<div class="box" id="box">Box</div><div class="tip">Tip</div><p>Other</p>""");
        var before = harness.PrepareFrame();

        harness.SetHoveredElement(document.GetElementById("box"));
        var patched = harness.UpdateFrame();

        Assert.NotNull(patched);
        Assert.NotEqual(before.Rasterize().Data, patched!.Rasterize().Data);
        Assert.Equal(harness.PrepareFrame().Rasterize().Data, patched.Rasterize().Data);
    }

    [Theory]
    [InlineData(".box:hover + .other { color: rgb(200, 0, 0); }")]
    [InlineData(".box:hover + p { color: rgb(200, 0, 0); }")]
    public async Task HoveringWhatHasNoSiblingToStyleKeepsTheFrame(string rule)
    {
        var (document, harness) = await OpenAsync(rule, """<div class="box" id="box">Box</div><div class="tip">Tip</div><p>Other <i>text</i></p>""");
        var frame = harness.PrepareFrame();

        harness.SetHoveredElement(document.GetElementById("box"));

        Assert.Same(frame, harness.UpdateFrame());
    }

    [Fact]
    public async Task HoveringWhatShowsAHiddenSiblingPatchesTheFrame()
    {
        // a menu shown by hovering the box before it
        var (document, harness) = await OpenAsync(".card { position: relative; } #menu { display: none; position: absolute; top: 20px; left: 10px; } .box:hover + #menu { display: block; }", """<div class="card"><div class="box" id="box">Box</div><div id="menu">Entries</div></div><p>Text</p>""");
        var before = harness.PrepareFrame();

        harness.SetHoveredElement(document.GetElementById("box"));
        var patched = harness.UpdateFrame();

        Assert.NotNull(patched);
        Assert.NotEqual(before.Rasterize().Data, patched!.Rasterize().Data);
        Assert.Equal(harness.PrepareFrame().Rasterize().Data, patched.Rasterize().Data);
    }

    [Fact]
    public async Task FocusingWhatStylesItsSiblingsPatchesTheFrame()
    {
        var (document, harness) = await OpenAsync("input:focus + .hint { color: rgb(200, 0, 0); }", """<div class="card"><input id="field"><span class="hint">Hint</span></div>""");
        harness.PrepareFrame();
        var field = (IHtmlInputElement)document.GetElementById("field")!;

        field.DoFocus();
        harness.NotifyStateChanged(field);
        var patched = harness.UpdateFrame();

        Assert.NotNull(patched);
        Assert.Equal(harness.PrepareFrame().Rasterize().Data, patched!.Rasterize().Data);
    }

    // hovers the element, leaves it and hovers it again: each time the frame is painted again
    // without a layout, to what a layout shows
    private static void AssertIsRepainted(IDomHarness harness, RenderedFrame before, IElement? element)
    {
        Assert.NotNull(element);
        var resting = before.Rasterize().Data;
        var frames = new List<RenderedFrame>();

        foreach (var hovered in new[] { element, null, element })
        {
            harness.SetHoveredElement(hovered);
            var patched = harness.UpdateFrame();

            Assert.NotNull(patched);
            Assert.Same(before.HitTestMap, patched!.HitTestMap);
            frames.Add(patched);
        }

        Assert.NotEqual(resting, frames[0].Rasterize().Data);
        Assert.Equal(resting, frames[1].Rasterize().Data);
        Assert.Equal(frames[0].Rasterize().Data, frames[2].Rasterize().Data);
        Assert.Equal(harness.PrepareFrame().Rasterize().Data, frames[2].Rasterize().Data);
    }

    // a red pixel
    private const string Pixel = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8DwHwAFBQIAX8jx0gAAAABJRU5ErkJggg==";

    [Theory]
    [InlineData("body:has(.card:hover) .card { color: rgb(200, 0, 0); }")]
    public async Task HoveringWhatStylesOtherElementsNeedsALayout(string rule)
    {
        var (document, harness) = await OpenAsync(rule, """<div class="card" id="card"><p class="title">Title</p></div><div class="card"><p>Other</p></div>""");
        harness.PrepareFrame();

        harness.SetHoveredElement(document.GetElementById("card"));

        Assert.Null(harness.UpdateFrame());
    }

    [Theory]
    [InlineData("<style>p:hover { color: rgb(200, 0, 0); }</style><p id=\"inner\">Shadow</p>")]
    [InlineData("<style>:host(:hover) p { color: rgb(200, 0, 0); }</style><p id=\"inner\">Shadow</p>")]
    public async Task HoveringInAShadowTreeWhoseRulesReferToTheStateIsLaidOutAgain(string shadowTree)
    {
        var (document, harness) = await OpenAsync(string.Empty, $"""<div class="card" id="host"><template shadowrootmode="open">{shadowTree}</template></div>""");
        harness.PrepareFrame();
        var host = document.GetElementById("host")!;

        harness.SetHoveredElement(host.ShadowRoot!.GetElementById("inner") ?? host);

        Assert.Null(harness.UpdateFrame());
    }

    [Fact]
    public async Task AFocusChangeToldToTheHarnessPatchesTheFrame()
    {
        var (document, harness) = await OpenAsync("input:focus { background: rgb(0, 0, 200); } .card:focus-within { background: rgb(0, 200, 0); }", """<div class="card"><input id="field"></div>""");
        var before = harness.PrepareFrame();
        var field = (IHtmlInputElement)document.GetElementById("field")!;

        field.DoFocus();
        harness.NotifyStateChanged(field);
        var patched = harness.UpdateFrame();

        Assert.NotNull(patched);
        Assert.Equal(harness.PrepareFrame().Rasterize().Data, patched!.Rasterize().Data);
        Assert.NotEqual(before.Rasterize().Data, patched.Rasterize().Data);
    }

    [Fact]
    public async Task AStateInAnArgumentOfNotOnlyConcernsTheElementsItsCompoundMatches()
    {
        // as Codex (MediaWiki) has it: the state is of a radio button, not of the field focused
        var rule = ".radio:enabled:not(.error .radio:active) + .icon { color: rgb(200, 0, 0); } input:focus { background: rgb(0, 0, 200); }";
        var (document, harness) = await OpenAsync(rule, """<div class="card"><input id="field"></div><div class="error"><input type="radio" class="radio"><span class="icon">icon</span></div>""");
        harness.PrepareFrame();
        var field = (IHtmlInputElement)document.GetElementById("field")!;

        field.DoFocus();
        harness.NotifyStateChanged(field);
        var patched = harness.UpdateFrame();

        Assert.NotNull(patched);
        Assert.Equal(harness.PrepareFrame().Rasterize().Data, patched!.Rasterize().Data);
    }

    [Fact]
    public async Task FocusingALinkRecolorsTheUnderlineAcrossTheTextOfABoxInIt()
    {
        // e.g. the entries of Wikipedia's table of contents: the text is in a box in the link
        var rule = "a { display: block; color: rgb(0, 0, 200); text-decoration: underline; } a:focus { color: rgb(200, 0, 0); } a div { font-size: 30px; }";
        var (document, harness) = await OpenAsync(rule, """<a id="link" href="#"><div>Contents</div></a>""");
        var before = harness.PrepareFrame().Rasterize();
        var link = (IHtmlAnchorElement)document.GetElementById("link")!;

        link.DoFocus();
        harness.NotifyStateChanged(link);
        var patched = harness.UpdateFrame();

        Assert.NotNull(patched);
        Assert.NotEqual(before.Data, patched!.Rasterize().Data);
        Assert.Equal(harness.PrepareFrame().Rasterize().Data, patched.Rasterize().Data);
    }

    private static async Task<(IDocument Document, IDomHarness Harness)> OpenAsync(string rule, string body)
    {
        var context = BrowsingContext.New(Configuration.Default.WithCss().WithRenderDevice(new DefaultRenderDevice { ViewPortWidth = 400, ViewPortHeight = 300, FontSize = 16 }));
        var document = await context.OpenAsync(request => request.Content($"<html><head><style>{Style} {rule}</style></head><body>{body}</body></html>"));
        return (document, document.Context.GetDomHarness());
    }
}

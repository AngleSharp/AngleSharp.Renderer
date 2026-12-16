namespace AngleSharp.Renderer.Tests;

using System.Linq;
using AngleSharp;
using AngleSharp.Css;
using AngleSharp.Dom;

/// <summary>
/// Scripts add style sheets and toggle classes of the root element or the body long after a page
/// is shown. Only the elements the rules concerned match look different by it, so the frame is
/// patched for them (see <see cref="IDomHarness.UpdateFrame"/>) instead of laying out everything.
/// </summary>
public sealed class RuleChangeTests
{
    private const string Style = """
        html, body { margin: 0; padding: 0; font-family: sans-serif; }
        .card { margin: 4px; padding: 4px; }
        .title { margin: 0; color: rgb(0, 0, 0); }
        .menu { --accent: rgb(0, 0, 0); position: absolute; left: 200px; top: 0; width: 100px; }
        .menu p { margin: 0; color: var(--accent); }
        .dark #first .title { color: rgb(200, 0, 0); }
        .wide #menu { padding: 12px; }
        body.narrow > #menu { width: 50px; background: rgb(0, 0, 200); }
        html:not(.ready) #second .title { color: rgb(0, 0, 200); }
        .open + #second { background-color: rgb(0, 200, 0); }
        .marked[data-kind] #first .title { color: rgb(0, 200, 0); }
        .holder:has(.filled) .title { color: rgb(200, 0, 0); }
        .card:not(:has(.hollow)) ~ #third .title { text-decoration: underline; }
        """;

    public static TheoryData<string> SheetsOfFewElements => new()
    {
        "#first .title { color: rgb(200, 0, 0); }",
        "#first { background: rgb(0, 200, 0); } #menu { border: 1px solid rgb(200, 0, 0); }",
        "#menu { display: none; }",
        "#menu > p { font-size: 30px; }",
        "#menu::before { content: 'before'; display: block; }",
        "#menu { --accent: rgb(200, 0, 0); }",
        "@media (min-width: 100px) { #second .title { text-decoration: underline; } }",
        "@keyframes unused { from { opacity: 0; } to { opacity: 1; } } #menu { width: 50px; background: rgb(0, 0, 200); }",
        "#first:first-child .title { letter-spacing: 2px; }",
        "#third .title, .nothing { color: rgb(200, 0, 0); } #third .title { color: rgb(0, 200, 0); }",
    };

    [Theory]
    [MemberData(nameof(SheetsOfFewElements))]
    public async Task AnAddedStyleSheetPatchesTheElementsItsRulesMatch(string css)
    {
        var (document, harness) = await OpenAsync();
        AssertIsPatched(harness, () => AddStyleSheet(document, css), isSeen: true);
    }

    [Theory]
    [InlineData("")]
    [InlineData(".nothing:hover > a { color: rgb(200, 0, 0); } .nothing::before { content: 'x'; }")]
    [InlineData("@media (min-width: 5000px) { .card { display: none; } }")]
    [InlineData("@keyframes unused { from { opacity: 0; } to { opacity: 1; } }")]
    [InlineData("p::-moz-unknown { color: rgb(200, 0, 0); } .title:unknown-state { color: rgb(200, 0, 0); }")]
    public async Task AnAddedStyleSheetOfNoElementChangesNothing(string css)
    {
        var (document, harness) = await OpenAsync();
        AssertIsPatched(harness, () => AddStyleSheet(document, css), isSeen: false);
    }

    [Fact]
    public async Task RulesOfAnAddedStyleSheetAreThoseOfTheChangesToCome()
    {
        var (document, harness) = await OpenAsync();
        AssertIsPatched(harness, () => AddStyleSheet(document, ".late #first .title { color: rgb(200, 0, 0); } .card:hover { background: rgb(0, 200, 0); } .card > p:first-child { text-indent: 5px; } [data-late] p { color: rgb(0, 0, 200); }", "#second .title { color: rgb(9, 9, 9); }"), isSeen: null, isPatched: false);
        harness.PrepareFrame();

        AssertIsPatched(harness, () => AddStyleSheet(document, ".later #first .title { color: rgb(0, 200, 200); } #second:hover { background: rgb(0, 200, 0); } #third[data-late] p { color: rgb(0, 0, 200); }"), isSeen: false);
        AssertIsPatched(harness, () => document.Body!.ClassName = "later", isSeen: true);
        AssertIsPatched(harness, () => harness.SetHoveredElement(document.GetElementById("second")), isSeen: true);
        AssertIsPatched(harness, () => document.GetElementById("third")!.SetAttribute("data-late", "1"), isSeen: true);
        AssertIsPatched(harness, () => document.Body!.ClassName = "", isSeen: true);
    }

    [Theory]
    [InlineData("@layer late { #first { display: none; } }")]
    [InlineData("#first { & .title { color: rgb(200, 0, 0); } }")]
    [InlineData(".card { .title { color: rgb(200, 0, 0); } }")]
    [InlineData("#first::first-line { color: rgb(200, 0, 0); }")]
    [InlineData("#first:has(.title) { background: rgb(200, 0, 0); }")]
    [InlineData("@property --accent { syntax: '<color>'; inherits: false; initial-value: rgb(0, 200, 0); }")]
    [InlineData("p { color: rgb(200, 0, 0); }")]
    [InlineData("#first { display: none; }")]
    [InlineData("#first > .title { font-size: 30px; }")]
    [InlineData("#first::before { content: 'before'; display: block; }")]
    [InlineData("#first { opacity: 0.5; }")]
    [InlineData("#menu { opacity: 0.5; }")]
    [InlineData("* { padding: 1px; }")]
    [InlineData(":root { color: rgb(200, 0, 0); font-size: 20px; }")]
    [InlineData("@scope (#first) { .title { color: rgb(200, 0, 0); } }")]
    public async Task AnAddedStyleSheetOfAnyRulesLooksLikeAFullFrame(string css)
    {
        var (document, harness) = await OpenAsync();
        AssertIsPatched(harness, () => AddStyleSheet(document, css), isSeen: null, isPatched: false);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AChangedOrRemovedStyleSheetLooksLikeAFullFrame(bool isRemoved)
    {
        var (document, harness) = await OpenAsync();
        AddStyleSheet(document, "#first .title { color: rgb(200, 0, 0); }", "@keyframes a { from { color: rgb(1, 2, 3); } }");
        harness.PrepareFrame();
        var sheet = document.Head!.QuerySelectorAll("style").First(style => style.TextContent.Contains("#first .title { color: rgb(200, 0, 0); }", StringComparison.Ordinal) && style.TextContent.Length < 60);

        AssertIsPatched(harness, () =>
        {
            if (isRemoved)
            {
                sheet.Remove();
            }
            else
            {
                sheet.TextContent = "#first .title { color: rgb(0, 200, 0); }";
            }
        }, isSeen: true, isPatched: false);
    }

    [Fact]
    public async Task AnAnimationStartsWithTheKeyframesAddedForIt()
    {
        var (document, harness) = await OpenAsync("#first { animation: late 1s linear both; }");
        harness.PrepareFrame();
        AddStyleSheet(document, "@keyframes late { from { background-color: rgb(200, 0, 0); } to { background-color: rgb(200, 0, 0); } }");

        var frame = harness.UpdateFrame() ?? harness.PrepareFrame();

        Assert.Equal(harness.PrepareFrame().Rasterize().Data, frame.Rasterize().Data);
        var pixels = frame.Rasterize();
        var offset = ((6 * pixels.Width) + 150) * 4;
        Assert.Equal((200, 0, 0), (pixels.Data[offset], pixels.Data[offset + 1], pixels.Data[offset + 2]));
    }

    [Theory]
    [InlineData("html", "unknown another-one", false)]
    [InlineData("body", "unknown", false)]
    [InlineData("main", "unknown", false)]
    [InlineData("html", "dark", true)]
    [InlineData("body", "dark", true)]
    [InlineData("main", "dark", true)]
    [InlineData("body", "wide", true)]
    [InlineData("body", "narrow", true)]
    [InlineData("main", "narrow", false)]
    [InlineData("html", "ready", true)]
    [InlineData("body", "ready", false)]
    [InlineData("#first", "open", true)]
    [InlineData("#second", "open", false)]
    [InlineData("main", "marked", false)]
    [InlineData("#first", "holder", false)]
    [InlineData("#first > p", "filled", false)]
    public async Task AClassOfABoxWithMuchInItPatchesTheElementsItsRulesMatch(string selector, string classes, bool isSeen)
    {
        var (document, harness) = await OpenAsync();
        var element = document.QuerySelector(selector)!;
        var before = element.ClassName;

        AssertIsPatched(harness, () => element.ClassName = $"{before} {classes}", isSeen);
        AssertIsPatched(harness, () => element.ClassName = before, isSeen);
    }

    [Fact]
    public async Task AClassInARelationalSelectorPatchesWhatItMatches()
    {
        var (document, harness) = await OpenAsync();
        var first = document.GetElementById("first")!;
        var title = first.FirstElementChild!;

        AssertIsPatched(harness, () => first.ClassList.Add("holder"), isSeen: false);
        AssertIsPatched(harness, () => title.ClassList.Add("filled"), isSeen: true);
        AssertIsPatched(harness, () => first.AppendChild(document.CreateComment("x")), isSeen: false);
        // (known by what it matches since the class was added)
        AssertIsPatched(harness, () => title.Remove(), isSeen: true, isPatched: false);
        AssertIsPatched(harness, () => first.AppendChild(title), isSeen: true, isPatched: false);
        AssertIsPatched(harness, () => title.ClassList.Remove("filled"), isSeen: true);
        AssertIsPatched(harness, () => document.Body!.ClassList.Add("holder"), isSeen: false);
        AssertIsPatched(harness, () => document.GetElementById("card99")!.FirstElementChild!.ClassList.Add("filled"), isSeen: true);
    }

    [Fact]
    public async Task AClassGoneWithAnAttributeItsRulesAskForPatchesWhatTheyMatched()
    {
        var (document, harness) = await OpenAsync();
        document.Body!.SetAttribute("data-kind", "1");
        document.Body.ClassName = "marked";
        harness.PrepareFrame();

        AssertIsPatched(harness, () =>
        {
            document.Body.RemoveAttribute("data-kind");
            document.Body.ClassName = "";
        }, isSeen: true);
    }

    [Theory]
    [InlineData(":has(.dark) #first .title { color: rgb(0, 200, 0); }", "dark")]
    [InlineData("[class*=ar] #first .title { color: rgb(0, 200, 0); }", "dark")]
    [InlineData("[class*=oth] #first { color: rgb(0, 200, 0); }", "other")]
    [InlineData("#third:nth-child(3 of .other) { background: rgb(0, 200, 0); }", "other")]
    [InlineData(".other { --accent: rgb(200, 0, 0); } #first .title { color: var(--accent); }", "other")]
    [InlineData(".other { font-size: 30px; }", "other")]
    [InlineData("body.other > #menu { display: none; }", "other")]
    [InlineData(".other p { font-size: 30px; }", "other")]
    [InlineData(".o\\74 her #first .title { color: rgb(0, 200, 0); }", "other")]
    [InlineData(".card:not(.other *) .title { color: rgb(0, 200, 0); }", "other")]
    [InlineData(".card:is(.other > *, .nothing) { background: rgb(0, 200, 0); }", "other")]
    [InlineData(".other { #first { background: rgb(0, 200, 0); } }", "other")]
    [InlineData("@scope (.other) { #first { background: rgb(0, 200, 0); } }", "other")]
    [InlineData("body.other { counter-reset: c 5; } .title::before { counter-increment: c; content: counter(c); }", "other")]
    [InlineData("@media (min-width: 100px) { .other #first { background: rgb(0, 200, 0); } }", "other")]
    public async Task AClassOfAnyRulesLooksLikeAFullFrame(string css, string classes)
    {
        var (document, harness) = await OpenAsync(css);

        foreach (var element in new[] { document.DocumentElement, document.Body!, document.QuerySelector("main")! })
        {
            var before = element.ClassName;
            AssertIsPatched(harness, () => element.ClassName = $"{before} {classes}", isSeen: null, isPatched: false);
            AssertIsPatched(harness, () => element.ClassName = before, isSeen: null, isPatched: false);
        }
    }

    [Fact]
    public async Task ASiblingWhoseClassAndItselfAreGoneLooksLikeAFullFrame()
    {
        var (document, harness) = await OpenAsync();
        document.GetElementById("first")!.ClassList.Add("open");
        harness.PrepareFrame();

        AssertIsPatched(harness, () =>
        {
            document.GetElementById("first")!.ClassList.Remove("open");
            document.GetElementById("first")!.Remove();
        }, isSeen: true, isPatched: false);
    }

    [Fact]
    public async Task ANodeInsertedAndRemovedAgainChangesNothing()
    {
        var (document, harness) = await OpenAsync();

        AssertIsPatched(harness, () =>
        {
            var test = document.CreateElement("fieldset");
            document.DocumentElement.AppendChild(test);
            test.SetAttribute("id", "sizzle");
            test.InnerHtml = "<a class=dark></a><select><option></option></select>";
            test.FirstElementChild!.Remove();
            test.Remove();
        }, isSeen: false);
    }

    [Fact]
    public async Task ANodeMovedThroughOneInsertedAndRemovedAgainIsGone()
    {
        var (document, harness) = await OpenAsync();

        AssertIsPatched(harness, () =>
        {
            var wrapper = document.CreateElement("div");
            document.Body!.AppendChild(wrapper);
            wrapper.AppendChild(document.GetElementById("first")!);
            wrapper.Remove();
        }, isSeen: true, isPatched: false);
    }

    [Fact]
    public async Task ASeriesOfChangesLooksLikeAFullFrame()
    {
        var (document, harness) = await OpenAsync();
        var first = document.GetElementById("first")!;
        var title = first.FirstElementChild!;
        var changes = new Action[]
        {
            () => first.ClassList.Add("holder"),
            () => title.ClassList.Add("filled"),
            () => AddStyleSheet(document, ".late #second .title, .holder:has(.filled) + #second { color: rgb(0, 200, 0); background: rgb(200, 200, 200); }"),
            () => document.Body!.ClassList.Add("late"),
            () => title.ClassList.Remove("filled"),
            () => harness.SetHoveredElement(title),
            () => AddStyleSheet(document, "#first:hover { background: rgb(0, 0, 200); }"),
            () => harness.SetHoveredElement(null),
            () => document.Body!.ClassName = "wide dark",
            () => document.DocumentElement.ClassName = "ready",
        };

        foreach (var change in changes)
        {
            change();
            Assert.NotNull(harness.UpdateFrame());
        }

        var actual = harness.UpdateFrame()!.Rasterize().Data;
        Assert.Equal(harness.PrepareFrame().Rasterize().Data, actual);
    }

    private static void AddStyleSheet(IDocument document, params string[] sheets)
    {
        foreach (var css in sheets)
        {
            var style = document.CreateElement("style");
            style.TextContent = css;
            document.Head!.AppendChild(style);
        }
    }

    // the frame after the change looks like one prepared anew, and the next change finds it so
    private static void AssertIsPatched(IDomHarness harness, Action change, bool? isSeen, bool isPatched = true)
    {
        var before = (harness.UpdateFrame() ?? harness.PrepareFrame()).Rasterize().Data;
        change();

        var frame = harness.UpdateFrame();

        // (null if it needs a full one)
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

    private static async Task<(IDocument Document, IDomHarness Harness)> OpenAsync(string css = "")
    {
        var context = BrowsingContext.New(Configuration.Default
            .WithCss()
            .WithRenderDevice(new DefaultRenderDevice
            {
                ViewPortWidth = 400,
                ViewPortHeight = 300,
                DeviceWidth = 400,
                DeviceHeight = 300,
                FontSize = 16,
            }));
        // (enough elements that a class isn't just worth laying out the box again)
        var cards = string.Concat(new[] { "first", "second", "third" }.Concat(Enumerable.Range(4, 200).Select(index => $"card{index}"))
            .Select(id => $"""<div class="card" id="{id}"><p class="title">Title {id}</p></div>"""));
        var document = await context.OpenAsync(request => request.Content(
            $"""<!doctype html><html><head><style>{Style}{css}</style></head><body><main>{cards}</main><div class="menu" id="menu"><p>Menu</p></div></body></html>"""));
        var harness = context.GetDomHarness();
        harness.PrepareFrame();
        return (document, harness);
    }
}

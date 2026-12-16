namespace AngleSharp.Renderer.Tests;

using AngleSharp;
using AngleSharp.Css;
using AngleSharp.Dom;
using AngleSharp.Renderer;
using AngleSharp.Renderer.Rendering;
using AngleSharp.Renderer.Skia;

/// <summary>
/// The height of a content-sized row comes from laying out its tallest item, which is done for
/// real where possible instead of by a trial before (e.g. the article of a page in nested grids):
/// the outcome has to be the same as if its row had been sized first.
/// </summary>
public sealed class GridItemLayoutTests
{
    private static readonly DefaultRenderDevice Device = new() { ViewPortWidth = 400, ViewPortHeight = 3000, FontSize = 16f };

    [Theory]
    [InlineData("grid-template-columns: 1fr")]
    [InlineData("grid-template-columns: 100px 1fr; grid-template-areas: 'side main'")]
    [InlineData("grid-template: auto 1fr / 100px 1fr; grid-template-areas: 'head head' 'side main'")]
    public async Task ContentInNestedGridsIsMeasuredAsOftenAsInBlocks(string grid)
    {
        var paragraphs = string.Concat(Enumerable.Range(0, 40).Select(i => $"<p>needle {i}</p>"));

        string Nest(string style) => $"""
            <style>section {style} aside, nav {"{ height: 10px }"} main {"{ min-width: 0 }"}</style>
            <section><nav style="grid-area: head"></nav><aside style="grid-area: side"></aside><main style="grid-area: main"><section><main style="grid-area: main"><section><main style="grid-area: main">{paragraphs}</main></section></main></section></main></section>
            """;

        var inBlocks = await CountAsync(Nest("{ display: block }"));
        var inGrids = await CountAsync(Nest($"{{ display: grid; {grid} }}"));

        Assert.Equal(inBlocks, inGrids);

        static async Task<int> CountAsync(string html)
        {
            var measurer = new CountingTextMeasurer("needle");
            var document = await OpenAsync(html);
            new HtmlRenderer(new SkiaRenderBackend(), measurer).BuildDisplayList(document, Device);
            return measurer.Count;
        }
    }

    [Fact]
    public async Task ItemsPaintInTheirOrderWhereverTheirRowsAre()
    {
        var document = await OpenAsync("""
            <style>div { margin: 0 } #grid > * { margin-bottom: -10px; line-height: 20px }</style>
            <div id="grid" style="display: grid; grid-template-columns: 100px 1fr">
              <div id="c" style="grid-row: 3; grid-column: 1 / 3; background: red"><p style="margin: 0">third</p><p style="margin: 0">row</p></div>
              <div id="b" style="grid-row: 2; grid-column: 1 / 3; background: lime"><div style="position: relative">second</div></div>
              <div id="a" style="grid-row: 1; grid-column: 1 / 3; background: blue">first</div>
            </div>
            """);

        var commands = Layout(document);

        // positioned content is painted last
        Assert.Equal(["third", "row", "first", "second"], commands.OfType<DrawTextCommand>().Select(command => command.Text));
        Assert.Equal([20f, 10f, 0f], commands.OfType<FillRectCommand>().Where(command => command.Rect.Width == 400f && command.Rect.Height is 20f or 40f).Select(command => command.Rect.Y));
    }

    [Theory]
    [InlineData("", "<aside style=\"height: 2000px\"></aside>")]
    [InlineData("min-height: 2000px", "<aside></aside>")]
    [InlineData("grid-template-rows: minmax(2000px, auto)", "<aside></aside>")]
    public async Task AnItemShorterThanItsRowIsStretched(string style, string aside)
    {
        var document = await OpenAsync($$"""
            <div style="position: relative">
              <div style="display: grid; grid-template-columns: 100px 1fr; {{style}}">
                {{aside}}
                <main id="main" style="background: lime">
                  {{string.Concat(Enumerable.Range(0, 40).Select(i => $"<p>p{i}</p>"))}}
                  <div style="position: absolute; top: 50%; left: 0">held back</div>
                  <div style="position: sticky; top: 0">sticky</div>
                </main>
              </div>
            </div>
            """);

        var commands = Layout(document);
        var texts = commands.OfType<DrawTextCommand>().Select(command => command.Text).ToList();

        Assert.Equal(2000f, Assert.Single(commands.OfType<FillRectCommand>(), command => command.Rect.X == 100f).Rect.Height);
        Assert.Equal(42, texts.Count);
        Assert.Equal(42, texts.Distinct().Count());
        Assert.Equal(1000f, commands.OfType<DrawTextCommand>().Single(command => command.Text == "held back").Y, tolerance: 20f);
    }

    [Fact]
    public async Task AnItemOfAShortColumnHoldsBackItsBoxesOnce()
    {
        // laid out as filling the min-height first, and again as it doesn't (see LayoutFlexContainer)
        var document = await OpenAsync("""
            <div style="position: relative">
              <div style="display: flex; flex-direction: column; min-height: 200px">
                <main style="flex-grow: 1"><p>text</p><div style="position: absolute; top: 50%">held back</div></main>
              </div>
            </div>
            """);

        Assert.Equal(["text", "held back"], Layout(document).OfType<DrawTextCommand>().Select(command => command.Text));
    }

    [Theory]
    [InlineData("Other words", true)]
    [InlineData("Words that take more than a line in an item this wide, so that the row of it is taller than before", false)]
    public async Task AChangeInAnItemGivesTheFrameOfAFullLayout(string text, bool isPatched)
    {
        var document = await OpenAsync("""
            <style>p { margin: 0 }</style>
            <div style="display: grid; grid-template: auto 1fr auto / 100px 1fr">
              <header style="grid-column: 1 / 3">Head</header>
              <aside>Side</aside>
              <main id="main" style="background: #eee"><div id="inner" style="display: grid"><span id="label">Label</span><p>Text</p></div></main>
              <footer id="footer">Foot</footer>
            </div>
            """);
        var harness = document.Context.GetDomHarness();
        harness.PrepareFrame();

        document.GetElementById("label")!.TextContent = text;

        var patched = harness.UpdateFrame();
        var incremental = Describe();
        var expected = harness.PrepareFrame();

        Assert.Equal(isPatched, patched is { Metrics.IsIncremental: true });
        Assert.Equal(Describe(), incremental);

        if (patched is not null)
        {
            Assert.Equal(expected.Rasterize().Data, patched.Rasterize().Data);
        }

        string Describe() => string.Join("; ", new[] { "main", "inner", "label", "footer" }.Select(id => document.GetElementById(id)!.GetBoundingClientRect())
            .Select(rect => $"{rect.Left:0.00},{rect.Top:0.00},{rect.Width:0.00},{rect.Height:0.00}"));
    }

    [Fact]
    public async Task ABoxOutOfTheFlowPaintsAboveThePositionedItemsBeforeIt()
    {
        var document = await OpenAsync("""
            <div style="display: grid">
              <div>item</div>
              <div style="position: relative">first</div>
              <div style="position: relative">second</div>
              <div style="position: absolute; left: 0; top: 0">last</div>
            </div>
            """);

        Assert.Equal(["item", "first", "second", "last"], Layout(document).OfType<DrawTextCommand>().Select(command => command.Text));
    }

    private static IReadOnlyList<RenderCommand> Layout(IDocument document) => new HtmlRenderer().BuildDisplayList(document, Device).Commands;

    private static Task<IDocument> OpenAsync(string html) =>
        BrowsingContext.New(Configuration.Default.WithCss().WithRenderDevice(Device)).OpenAsync(request => request.Content(
            $"<!doctype html><style>html, body {{ margin: 0; font: 16px/1.25 sans-serif }}</style>{html}"));

    private sealed class CountingTextMeasurer(string word) : ITextMeasurer
    {
        private readonly SkiaTextMeasurer _inner = new();

        public int Count { get; private set; }

        public float MeasureWidth(string text, RenderFont font)
        {
            Count += text.Contains(word, StringComparison.Ordinal) ? 1 : 0;
            return _inner.MeasureWidth(text, font);
        }
    }
}

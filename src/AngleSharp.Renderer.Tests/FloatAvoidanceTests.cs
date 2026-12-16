namespace AngleSharp.Renderer.Tests;

using AngleSharp;
using AngleSharp.Css;
using AngleSharp.Renderer.Rendering;

/// <summary>
/// In-flow boxes with a formatting context of their own beside floats (CSS 2.1 section 9.5): they
/// sit next to a float as a whole, or below it when they do not fit. The expected boxes are those
/// of Chromium. Tables are covered by <see cref="TableLayoutTests"/>.
/// </summary>
public sealed class FloatAvoidanceTests
{
    private const string LeftFloat = "<div style=\"float:left; width:100px; height:20px\"></div>";
    private const string FullFloat = "<div style=\"float:left; width:100%; height:20px\"></div>";
    private const string StackedFloats = "<div style=\"float:left; width:300px; height:20px\"></div><div style=\"float:right; width:100px; height:50px\"></div>";

    private static readonly string[] s_contexts = ["overflow:hidden", "display:flow-root", "display:flex", "display:grid"];

    public static TheoryData<string, string, string, float, float, float> Cases()
    {
        (string Floats, string Style, float X, float Y, float Width)[] cases =
        [
            (LeftFloat, "width:300px", 100f, 0f, 300f),
            (LeftFloat, "width:301px", 0f, 20f, 301f),
            // percentages refer to the containing block
            (LeftFloat, "width:50%", 100f, 0f, 200f),
            (LeftFloat, "width:100%", 0f, 20f, 400f),
            (LeftFloat, "width:100%; box-sizing:border-box; padding:0 5px", 0f, 20f, 400f),
            (LeftFloat, "width:200px; margin-left:10%", 100f, 0f, 200f),
            // an auto width takes what the float leaves over
            (LeftFloat, "", 100f, 0f, 300f),
            (LeftFloat, "padding:0 10%", 100f, 0f, 300f),
            (LeftFloat, "max-width:200px", 100f, 0f, 200f),
            (LeftFloat, "min-width:301px", 0f, 20f, 400f),
            (LeftFloat, "width:min-content", 100f, 0f, 30f),
            // margins may overlap the float
            (LeftFloat, "margin-left:20px", 100f, 0f, 300f),
            (LeftFloat, "margin-right:20px", 100f, 0f, 280f),
            (LeftFloat, "width:290px; margin-left:20px", 100f, 0f, 290f),
            (LeftFloat, "width:290px; margin-right:20px", 100f, 0f, 290f),
            (LeftFloat, "width:250px; margin-left:120px", 120f, 0f, 250f),
            (LeftFloat, "width:400px; margin-left:-50px", -50f, 20f, 400f),
            (LeftFloat, "width:200px; margin:0 auto", 150f, 0f, 200f),
            (LeftFloat, "width:200px; margin-left:auto", 200f, 0f, 200f),
            // the top margin counts from the content before the box, not from the float
            (LeftFloat, "width:100px; margin-top:8px", 100f, 8f, 100f),
            (LeftFloat, "width:400px; margin-top:8px", 0f, 20f, 400f),
            (LeftFloat, "width:400px; margin-top:30px", 0f, 30f, 400f),
            ("<div style=\"margin-bottom:12px; height:5px\"></div>" + LeftFloat, "width:400px; margin-top:8px", 0f, 37f, 400f),
            (LeftFloat.Replace("left", "right"), "width:301px", 0f, 20f, 301f),
            (FullFloat, "width:50px", 0f, 20f, 50f),
            (StackedFloats, "width:250px", 0f, 20f, 250f),
        ];
        var data = new TheoryData<string, string, string, float, float, float>();

        foreach (var context in s_contexts)
        {
            foreach (var (floats, style, x, y, width) in cases)
            {
                data.Add(context, floats, style, x, y, width);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task BoxWithItsOwnFormattingContext_AvoidsFloats(string formattingContext, string floats, string style, float x, float y, float width)
    {
        var context = BrowsingContext.New(Configuration.Default.WithCss());
        var document = await context.OpenAsync(request => request.Content($$"""
            <!doctype html>
            <html><body style="margin:0"><div style="overflow:hidden">{{floats}}<div style="{{formattingContext}}; background-color:#00ff00; {{style}}"><div style="width:30px; height:10px"></div></div></div></body></html>
            """));
        var displayList = new HtmlRenderer().BuildDisplayList(document, new DefaultRenderDevice
        {
            ViewPortWidth = 400,
            ViewPortHeight = 300,
            FontSize = 16f,
        });

        var fill = Assert.Single(displayList.Commands.OfType<FillRectCommand>().Where(fill => fill.Color.Equals(new RenderColor(0, 255, 0))));
        Assert.Equal(x, fill.Rect.X, precision: 2);
        Assert.Equal(y, fill.Rect.Y, precision: 2);
        Assert.Equal(width, fill.Rect.Width, precision: 2);
        Assert.Equal(10f, fill.Rect.Height, precision: 2);
    }
}

namespace AngleSharp.Renderer;

using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Css;
using AngleSharp.Css.Dom;
using AngleSharp.Css.RenderTree;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Renderer.Rendering;
using AngleSharp.Renderer.Skia;

/// <summary>
/// Incremental layout metrics. Scripts often change a box and read its geometry right after,
/// for many boxes in a row (dev.to shows each of its 60 hidden dropdowns, measures and hides it
/// again on every scroll), and every read after a change used to be a full layout. A change
/// confined to the subtree of a box that does not take part in the layout of anything else (an
/// absolutely positioned box, or one that was and is not rendered) only lays out that subtree
/// again, with what its layout started from in the last full layout. So does a change of a
/// block of an ordinary block flow (see <see cref="IsInFlowEntry"/>), as long as it comes out the
/// same from outside: its box, its intrinsic widths where its container is sized by them, and
/// what it leaves for the boxes after it. A flex or grid item is laid out on its own as well, as
/// long as all its container read of it is the same (see <see cref="ItemLayout"/>). Else the
/// enclosing box is laid out instead.
/// </summary>
public sealed partial class HtmlRenderer
{
    private static readonly Regex s_selectorTokens = new(@"[.#](?:[\w-]|\\.)+|:[\w-]+", RegexOptions.CultureInvariant);
    private static readonly Regex s_attributeSelectors = new(@"\[\s*([\w-]+)\s*(?:([~|^$*]?=)\s*(?:""([^""]*)""|'([^']*)'|([^\s\]]*))\s*([iIsS])?\s*)?\]", RegexOptions.CultureInvariant);

    // the pseudo-classes depending on attributes (e.g. input:checked + label)
    private static readonly HashSet<string> s_attributeStatePseudoClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        ":checked", ":disabled", ":enabled", ":required", ":optional", ":read-only", ":read-write", ":placeholder-shown",
        ":default", ":open", ":indeterminate", ":valid", ":invalid", ":in-range", ":out-of-range", ":target", ":link",
        ":any-link", ":lang", ":dir", ":empty",
    };

    // the pseudo-classes depending on the value of a text field, besides :placeholder-shown (which only needs it to be empty or not)
    private static readonly string[] s_valueStatePseudoClasses = [":valid", ":invalid", ":in-range", ":out-of-range", ":user-valid", ":user-invalid", ":blank"];

    /// <summary>
    /// Where the layout of an out-of-flow (or not rendered) element started in a full layout:
    /// the arguments of its <see cref="LayoutElement"/> call. <paramref name="DeferContainer"/>
    /// is the block that holds the box back until its height is known (see
    /// <see cref="PositionedScope"/>), if it would. Without <paramref name="HasStaticPosition"/>,
    /// the entry is made up from its parent's <see cref="ContainerEntry"/> for a box that
    /// never reached its layout (e.g. not rendered in inline content), which is only right for a
    /// box placed by its insets alone. An <paramref name="IsInFlow"/> entry is a block of an
    /// ordinary block flow (see <see cref="IsInFlowEntry"/>), which also needs the margins it
    /// collapsed with, and leaves a <paramref name="Result"/> for the boxes after it.
    /// </summary>
    private sealed record LayoutEntry(
        ElementRenderNode Node,
        float ContainingX,
        float ContainingY,
        float ContainingWidth,
        float CursorY,
        bool TextIndentConsumed,
        RenderTextStyle TextStyle,
        float MaxY,
        float ContainingHeight,
        float PositionedContainingX,
        float PositionedContainingY,
        float PositionedContainingWidth,
        float PositionedContainingHeight,
        IElement? DeferContainer,
        bool HasBox,
        bool HasStaticPosition = true,
        bool IsInFlow = false,
        MarginStrut PreviousBlockMarginBottom = default,
        bool SuppressNextBlockTopMargin = false,
        FlowResult? Result = null,
        ItemLayout? Item = null,
        float AbsorbedTopMargin = 0f);

    /// <summary>
    /// How a flex or grid item was laid out by its container, which is laid out again the same
    /// way as long as nothing the container read of the item changed.
    /// </summary>
    private sealed record ItemLayout(bool IsRowDirection, float? MainSize, float? CrossSize, bool CrossMarginsPlaced, EdgeSizes UsedMargins)
    {
        public FlexItemContribution? Flex { get; init; }

        public GridItemContribution? Grid { get; init; }

        /// <summary>The main size an item got by being laid out (see <see cref="FlexItemLayoutInfo.HasDeferredMainSize"/>).</summary>
        public float DeferredMainSize { get; init; } = float.NaN;

        /// <summary>The width the item's percentages of margins, paddings and offsets refer to.</summary>
        public float PercentageBasisWidth { get; init; } = float.NaN;
    }

    /// <summary>
    /// All a flex container reads of an item to size and place its items: what it resolved of
    /// the item (without the references to it), and what the item would like as its cross size
    /// at its final main size (NaN if it has a definite one).
    /// </summary>
    private sealed record GridItemContribution(Dictionary<string, string> Properties, float AreaWidth, float MaxY, float MeasuredHeight);

    private sealed record FlexItemContribution(FlexItemLayoutInfo Info, float RelativeTo, float HeightRelativeTo, string? DeferringAlignItems, float FinalMainSize, float EstimatedCrossSize, float CrossAvailable);

    // the top margin of a block with those collapsing through it from its first children (see LayoutElement)
    private static float GetCollapsedTopMargin(ElementRenderNode node, float containingWidth, LayoutContext context)
    {
        var styleMap = GetOrCreateStyleMap(context, node.Ref, node.ComputedStyle);
        var box = ResolveBoxStyle(styleMap, node.Ref);
        var marginTop = ParseLength(styleMap, "margin-top", containingWidth, box.Margin.Top, allowAuto: false);
        var paddingTop = ParseLength(styleMap, "padding-top", containingWidth, box.Padding.Top, allowAuto: false);

        return box.BorderWidth.Top <= 0f && paddingTop <= 0f && !EstablishesBlockFormattingContext(styleMap, false, false, false, false) &&
            TryGetFirstCollapsibleChildTopMargin(node, containingWidth, context, out var firstChildTopMargin)
            ? MarginStrut.From(marginTop).Append(firstChildTopMargin).Value
            : marginTop;
    }

    /// <summary>
    /// Lets a flex or grid item be laid out again on its own (see <see cref="RecordLink"/>, which
    /// decided if its container may be left alone), from the arguments of its layout, which
    /// starts next.
    /// </summary>
    private static void RecordItemEntry(ElementRenderNode node, float x, float y, float width, RenderTextStyle textStyle, float maxY,
        float positionedX, float positionedY, float positionedWidth, float positionedHeight, ItemLayout item, LayoutContext context)
    {
        if (s_layoutCapture.Value is { Entries: not null, Links: { } links } capture)
        {
            if (links.Contains(node.Ref))
            {
                RecordContributionIfRead(node, textStyle, context);
            }

            capture.NextItem = links.Contains(node.Ref)
                ? new LayoutEntry(node, x, y, width, y, false, textStyle, maxY, float.NaN, positionedX, positionedY, positionedWidth, positionedHeight, null, HasBox: true, Item: item)
                : null;
        }
    }

    // what a grid reads of an item to place it and size its tracks, besides its contribution
    private static readonly string[] s_gridItemProperties =
    [
        "display", "grid-area", "grid-column", "grid-column-start", "grid-column-end", "grid-row", "grid-row-start", "grid-row-end", "order", "align-self", "justify-self",
        "width", "min-width", "max-width", "height", "min-height", "max-height", "box-sizing", "aspect-ratio",
        "margin-top", "margin-right", "margin-bottom", "margin-left", "padding-top", "padding-right", "padding-bottom", "padding-left",
        "border-top-width", "border-right-width", "border-bottom-width", "border-left-width",
    ];

    private static Dictionary<string, string> ReadGridItemProperties(Dictionary<string, string> styleMap)
    {
        var properties = new Dictionary<string, string>(s_gridItemProperties.Length, StringComparer.Ordinal);

        foreach (var property in s_gridItemProperties)
        {
            if (styleMap.TryGetValue(property, out var value))
            {
                properties[property] = value;
            }
        }

        return properties;
    }

    private static GridItemContribution CreateGridItemContribution(ElementRenderNode node, Dictionary<string, string> styleMap, float areaWidth, float maxY, LayoutContext context) =>
        new(ReadGridItemProperties(styleMap), areaWidth, maxY, context.GridItemHeights.TryGetValue((node.Ref, areaWidth, maxY), out var height) ? height : float.NaN);

    /// <summary>
    /// A box whose parent's width was read may have been read along with it, without a record of
    /// its own (inline content is measured as text runs), so what it contributes is taken now,
    /// before anything changes: the box may be laid out on its own later (see LayoutSnapshot).
    /// </summary>
    private static void RecordContributionIfRead(ElementRenderNode node, RenderTextStyle textStyle, LayoutContext context)
    {
        if (s_layoutPass.Value is { } pass && !pass.Contributions.ContainsKey(node.Ref) && node.Parent is ElementRenderNode parent &&
            (pass.Contributions.TryGetValue(parent.Ref, out var read) || pass.ContentWidths.TryGetValue(parent.Ref, out read)))
        {
            ComputeOuterIntrinsicWidths(node, textStyle, read.PercentageBase, context);
        }
    }

    private static bool TakeItemEntry(LayoutCapture capture, ElementRenderNode node)
    {
        if (capture.NextItem is { } entry && ReferenceEquals(entry.Node, node))
        {
            capture.NextItem = null;
            capture.Entries![node.Ref] = entry;
            return true;
        }

        return false;
    }

    private static void RecordDeferredMainSize(ElementRenderNode node, float mainSize)
    {
        if (s_layoutCapture.Value is { Entries: { } entries } && entries.TryGetValue(node.Ref, out var entry) && entry.Item is { } item)
        {
            entries[node.Ref] = entry with { Item = item with { DeferredMainSize = mainSize } };
        }
    }

    /// <summary>
    /// What an in-flow block left for the boxes after it: where they start, the margin they
    /// collapse with, and if it left no floats reaching down to them.
    /// </summary>
    private sealed record FlowResult(float CursorY, MarginStrut PreviousBlockMarginBottom, bool SuppressNextBlockTopMargin, bool TextIndentConsumed, bool LeftNoFloats);

    /// <summary>A child of a flow painted after its in-flow content (positioned or z-indexed).</summary>
    private sealed record RaisedChild(IElement Element, int ZIndex, RenderCommand First, int Count);

    /// <summary>
    /// Where the not rendered children of a flow would paint: among its <paramref name="Raised"/>
    /// children, in the order they paint, or after <paramref name="End"/>, the flow's last command.
    /// Those shown since are put among them.
    /// </summary>
    private sealed record PaintLayer(List<RaisedChild> Raised, RenderCommand End);

    /// <summary>
    /// What a block gave its children to start their layouts from: its content box, its text
    /// style, and the containing block of their absolutely positioned boxes.
    /// </summary>
    private sealed record ContainerEntry(
        ElementRenderNode Node,
        float ContentX,
        float ContentY,
        float ContentWidth,
        RenderTextStyle TextStyle,
        float MaxY,
        float ContentHeight,
        float PositionedContainingX,
        float PositionedContainingY,
        float PositionedContainingWidth,
        float PositionedContainingHeight,
        float PaddingBoxHeight = float.NaN,
        bool IsFlow = false);

    private static void RecordLayoutEntry(
        LayoutCapture capture,
        ElementRenderNode node,
        Dictionary<string, string> styleMap,
        float containingX,
        float containingY,
        float containingWidth,
        float cursorY,
        float previousBlockMarginBottom,
        bool suppressNextBlockTopMargin,
        FloatArea floats,
        bool textIndentConsumed,
        RenderTextStyle textStyle,
        LayoutContext context,
        float maxY,
        bool isPlain,
        bool isItem,
        float containingHeight,
        float positionedContainingX,
        float positionedContainingY,
        float positionedContainingWidth,
        float positionedContainingHeight)
    {
        var hasBox = GeneratesBoxes(node);

        var isInFlow = hasBox && !IsOutOfFlowPositioned(styleMap);

        // a float or sticky box of a chained block passes the entries on to its content, as an item
        // does (a sticky one, too: its container decided on it already, see RecordLink)
        if (hasBox && !isItem && capture.Links is { } links && (IsFloated(styleMap) || IsStickyPositioned(styleMap)))
        {
            if (isPlain && node.Parent is ElementRenderNode floatParent && IsChained(capture, floatParent))
            {
                links.Add(node.Ref);
            }
            else
            {
                links.Remove(node.Ref);
            }
        }

        // only boxes not taking part in the layout of the others, or blocks of a block flow, laid out the ordinary way
        if (!isPlain || (isInFlow && !IsInFlowEntry(capture, node, styleMap, floats, cursorY, previousBlockMarginBottom, context)))
        {
            capture.Entries!.Remove(node.Ref);
            return;
        }

        if (isInFlow)
        {
            RecordContributionIfRead(node, textStyle, context);
            capture.Entries![node.Ref] = new LayoutEntry(node, containingX, containingY, containingWidth, cursorY, textIndentConsumed, textStyle, maxY,
                containingHeight, positionedContainingX, positionedContainingY, positionedContainingWidth, positionedContainingHeight, null, HasBox: true,
                IsInFlow: true, PreviousBlockMarginBottom: previousBlockMarginBottom, SuppressNextBlockTopMargin: suppressNextBlockTopMargin,
                AbsorbedTopMargin: suppressNextBlockTopMargin ? GetCollapsedTopMargin(node, containingWidth, context) : 0f);
            return;
        }

        var deferContainer = float.IsNaN(positionedContainingHeight)
            ? FindContainingBlockScope(positionedContainingX, positionedContainingY, context)?.Container?.Ref
            : null;

        capture.Entries![node.Ref] = new LayoutEntry(
            node,
            containingX,
            containingY,
            containingWidth,
            cursorY,
            textIndentConsumed,
            textStyle,
            maxY,
            containingHeight,
            positionedContainingX,
            positionedContainingY,
            positionedContainingWidth,
            positionedContainingHeight,
            deferContainer,
            hasBox,
            // its static position is below the margin of the block before it
            PreviousBlockMarginBottom: previousBlockMarginBottom,
            SuppressNextBlockTopMargin: suppressNextBlockTopMargin);
    }

    /// <summary>
    /// If a block can be laid out again on its own from where its flow laid it out: a block of
    /// the ordinary flow of a block that is one itself (or the root element, or a flex or grid
    /// item of one, see <see cref="RecordLink"/>), with no floats beside it.
    /// </summary>
    private static bool IsInFlowEntry(LayoutCapture capture, ElementRenderNode node, Dictionary<string, string> styleMap, FloatArea floats, float cursorY, float previousBlockMarginBottom, LayoutContext context)
    {
        // floats ending above it don't get in its way, unless a negative margin takes it back up to them
        if ((!floats.IsEmpty && (floats.HasFloatsBelow(cursorY) || previousBlockMarginBottom < 0f || ParseLength(styleMap, "margin-top", 0f, 0f, allowAuto: false) < 0f)) ||
            node.Parent is not ElementRenderNode parent || IsFloated(styleMap) || IsStickyPositioned(styleMap) ||
            ClassifyFlowChild(node, context) != FlowChildKind.Block)
        {
            return false;
        }

        // laid out through the parent's block flow, in this layout
        if (capture.Containers is not { } containers || !containers.TryGetValue(parent.Ref, out var container) || !container.IsFlow ||
            !ReferenceEquals(container.Node, parent))
        {
            return false;
        }

        // (the block around it may have lost its entry since the layout, see PaintOrder.ForgetRanges)
        return ReferenceEquals(capture.InFlowRoot, node.Ref) || IsChained(capture, parent);
    }

    // a box whose blocks have in-flow entries: the root element, a block with one, or a link
    private static bool IsChained(LayoutCapture capture, ElementRenderNode node) =>
        node.Ref.ParentElement is null || capture.Links?.Contains(node.Ref) == true ||
        capture.Entries!.TryGetValue(node.Ref, out var entry) && entry.IsInFlow && ReferenceEquals(entry.Node, node);

    /// <summary>
    /// Lets a flex or grid item of a chained container pass the in-flow entries on to its
    /// content (see <see cref="IsInFlowEntry"/>), unless it is aligned by its baseline, which a
    /// block inside could move without changing its box.
    /// </summary>
    private static void RecordLink(ElementRenderNode container, ElementRenderNode item, Dictionary<string, string> containerStyleMap, Dictionary<string, string> itemStyleMap, LayoutContext context)
    {
        if (s_layoutCapture.Value is not { Links: { } links } capture)
        {
            return;
        }

        if (IsChained(capture, container) && !IsBaseline(containerStyleMap.GetValueOrDefault("align-items")) && !IsBaseline(itemStyleMap.GetValueOrDefault("align-self")))
        {
            links.Add(item.Ref);
        }
        else
        {
            links.Remove(item.Ref);
        }

        static bool IsBaseline(string? value) => value?.Contains("baseline", StringComparison.OrdinalIgnoreCase) == true;
    }

    /// <summary>
    /// The layout metrics of a document, kept up to date by laying out again only the boxes that
    /// changed, as long as nothing else can have changed (see <see cref="TryUpdate"/>).
    /// </summary>
    internal sealed partial class LayoutSnapshot
    {
        private readonly IDocument _document;
        private readonly IRenderDevice _renderDevice;
        // the caches of the last full layout: still right for everything outside the changed
        // subtrees, whose entries are removed before they are laid out again
        private readonly LayoutContext _context;
        private readonly Dictionary<IElement, LayoutEntry> _entries;
        private readonly Dictionary<IElement, ContainerEntry> _containers;
        private readonly HashSet<IElement> _links;
        // what the layout resolved from the page (e.g. the page styles of inline SVGs), which
        // stays right outside the changed subtrees as well
        private readonly LayoutPass _pass;

        /// <summary>
        /// Gets what the layouts since the last frame took (the full one, or the boxes laid out
        /// again since), and starts collecting anew for the next frame.
        /// </summary>
        public RenderMetricsRecorder TakeMetrics()
        {
            var metrics = _pass.Metrics;
            _pass.Metrics = new RenderMetricsRecorder();
            return metrics;
        }
        private readonly Dictionary<IElement, StickyRecord> _stickies;
        // the boxes as laid out, scrolled by _layoutScrollY (a frame's layout is scrolled), and
        // the same in page coordinates (the same instance when the layout is unscrolled)
        private readonly float _layoutScrollY;
        private readonly Dictionary<IElement, ElementLayoutMetrics> _metrics;
        private readonly Dictionary<IElement, ElementLayoutMetrics> _pageMetrics;
        // for a frame's layout: where the boxes are in its display list, and the boxes laid out
        // again since (see TryPatch)
        private readonly bool _isFrameLayout;
        private readonly Dictionary<IElement, (RenderCommand First, int Count)> _ranges;
        private readonly Dictionary<IElement, PaintLayer> _layers;
        private readonly PaintLayer? _pageLayer;
        private readonly PaintLayer? _bodyLayer;
        // the boxes laid out again since: if they had a box in the frame and have one now, and
        // each layout with where the box was in the display list before and its commands after
        private readonly Dictionary<IElement, (bool Before, bool Now)> _rendered = new(ReferenceEqualityComparer.Instance);
        private readonly List<(IElement Root, (RenderCommand First, int Count)? Before, IReadOnlyList<RenderCommand> After)> _relayouts = [];
        // the out-of-flow boxes removed from the document since, whose commands are taken out of
        // the frame, with the parent they had (see TryRemoveOutOfFlow)
        private readonly List<(IElement Element, IElement Parent, (RenderCommand First, int Count) Range)> _removals = [];
        // the compounds that match by the siblings of an element (null if one may match any element)
        private List<StructuralGroup>? _structuralGroups;
        private bool _hasStructuralCompounds;
        // the boxes whose decorations are painted again with their new style map (see TryRepaint)
        private readonly Dictionary<object, Dictionary<string, string>> _repaints = [];

        // the inline SVGs whose content changed since the frame, with the image the frame shows
        private readonly Dictionary<IElement, SvgVectorImage?> _svgRepaints = new(ReferenceEqualityComparer.Instance);

        // the inline SVGs changed by the records of the current update
        private readonly HashSet<IElement> _svgRootsChanged = new(ReferenceEqualityComparer.Instance);

        // per inline SVG of _svgRepaints, its elements whose page style may have changed since the
        // frame, or null if all may have (see NoteSvgStyleChange)
        private readonly Dictionary<IElement, HashSet<IElement>?> _svgStyleChanges = new(ReferenceEqualityComparer.Instance);

        // tells the content of an inline SVG painted again from what it was before
        private static long s_svgChangeCount;

        // the selectors of _relationalMatches, parsed once
        private readonly Dictionary<string, ISelector?> _parsedSelectors = new(StringComparer.Ordinal);
        // if a repaint changed a cursor or what can be hit (see TryRepaint)
        private bool _repaintsChangeHitTesting;
        // the boxes whose transform or opacity changed alone (e.g. by an animation), by their paint
        // key: the box as laid out, the style map the frame shows and the one to show (see TryApplyEffects)
        private readonly Dictionary<object, (IElement Element, Dictionary<string, string> Before, Dictionary<string, string> After)> _effects = [];
        // the elements whose boxes (or pseudo-elements) are transformed otherwise since the last patch,
        // which are hit elsewhere
        private readonly HashSet<IElement> _transformedSincePatch = new(ReferenceEqualityComparer.Instance);
        // the pseudo-elements of the layout by their paint key, which later renders create anew
        private Dictionary<object, IElement>? _laidOutPseudoElements;
        // the boxes moved by their insets since the layout (see TryMove): how far, the transform
        // their commands are wrapped into in the frame, and the ones moved since the last patch
        private readonly Dictionary<IElement, (float X, float Y)> _moves = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<IElement, PushTransformCommand> _moveTransforms = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<IElement> _movedSincePatch = new(ReferenceEqualityComparer.Instance);

        /// <summary>
        /// Gets if all that changed since the frame is painted again only (see TryRepaint), which
        /// leaves the boxes and what can be hit where they are.
        /// </summary>
        public bool IsRepaintOnly => _relayouts.Count == 0 && !_repaintsChangeHitTesting && _rendered.Count == 0 && _movedSincePatch.Count == 0 && _transformedSincePatch.Count == 0;

        /// <summary>
        /// Gets the boxes moved since the frame was patched last (see TryMove) if nothing else
        /// changed where boxes are, else null.
        /// </summary>
        public IReadOnlyCollection<IElement>? GetMovedOnly() =>
            (_movedSincePatch.Count > 0 || _transformedSincePatch.Count > 0) && _relayouts.Count == 0 && _rendered.Count == 0 && !_repaintsChangeHitTesting
                ? _movedSincePatch.Concat(_transformedSincePatch).Distinct(ReferenceEqualityComparer.Instance).Cast<IElement>().ToArray()
                : null;

        // the elements whose own text is painted again in a new style (see TryRepaint), the one their
        // style maps and those of their ancestors (whose lines cross it) have by then
        private readonly HashSet<IElement> _recolors = new(ReferenceEqualityComparer.Instance);
        // the text generated for the pseudo-elements among them, which has no parent telling
        private readonly Dictionary<IText, IElement> _recoloredGeneratedText = new(ReferenceEqualityComparer.Instance);
        private SiblingSelectors? _siblingSelectors;
        // the elements each compound with `:has()` matched as laid out (null if it cannot be matched)
        private readonly List<(string Compound, HashSet<IElement>? Matches)> _relationalMatches;

        private LayoutSnapshot(IDocument document, IRenderDevice renderDevice, LayoutContext context, LayoutPass pass, LayoutCapture capture, IReadOnlyDictionary<IElement, ElementLayoutMetrics> metrics, float layoutScrollY, bool isFrameLayout)
        {
            _pass = pass;
            _isFrameLayout = isFrameLayout;
            _document = document;
            AddStyleSheets(document.StyleSheets);
            _renderDevice = renderDevice;
            _context = context;
            _entries = capture.Entries!;
            _containers = capture.Containers!;
            _links = capture.Links!;
            _stickies = capture.Stickies!;
            _ranges = capture.Ranges!;
            _layers = capture.Layers!;
            _pageLayer = capture.PageLayer;
            _bodyLayer = capture.BodyLayer;
            _layoutScrollY = layoutScrollY;
            _metrics = new Dictionary<IElement, ElementLayoutMetrics>(metrics, ReferenceEqualityComparer.Instance);
            _pageMetrics = layoutScrollY == 0f ? _metrics : new Dictionary<IElement, ElementLayoutMetrics>(_metrics.Count, ReferenceEqualityComparer.Instance);
            // a partial layout is never updated (see TryUpdate), which compares them
            _relationalMatches = pass.IsCutOff || pass.BuiltNodes is not null ? [] : GetSiblingSelectors().RelationalCompounds
                .Select(compound => (compound, TryQuerySelectorAll(document, compound)))
                .ToList();

            if (!ReferenceEquals(_pageMetrics, _metrics))
            {
                foreach (var (element, elementMetrics) in _metrics)
                {
                    _pageMetrics[element] = ToPage(elementMetrics);
                }
            }
        }

        /// <summary>Gets the boxes in page coordinates, i.e., unscrolled (except in fixed boxes).</summary>
        public IReadOnlyDictionary<IElement, ElementLayoutMetrics> Metrics => _pageMetrics;

        /// <summary>
        /// Gets if this is a frame's layout that still looks the same: all boxes laid out again
        /// since were not rendered in the frame and are not now.
        /// </summary>
        public bool IsUnchangedSinceFrame => _isFrameLayout && _repaints.Count == 0 && _svgRepaints.Count == 0 && _recolors.Count == 0 && _movedSincePatch.Count == 0 && _effects.Count == 0 && _rendered.Values.All(rendered => !rendered.Before && !rendered.Now);

        /// <summary>Gets if this is a frame's layout (see <see cref="TryPatch"/>).</summary>
        public bool IsFrameLayout => _isFrameLayout;

        /// <summary>Gets if the layout ends below the viewport, leaving out the rest of the page.</summary>
        public bool IsPartial => _pass.IsCutOff || _pass.BuiltNodes is not null;

        /// <summary>
        /// Takes the boxes laid out again since the frame into its display list, layout by
        /// layout: their commands replace those they had, or are inserted where a box shown since
        /// paints (see <see cref="PaintLayer"/>). A layout of a box inside one laid out later is
        /// part of that one already.
        /// </summary>
        /// <param name="displayList">A copy of the frame's display list (or of the last patched one).</param>
        /// <returns>True if the display list shows the document now, false if a new frame is needed.</returns>
        public bool TryPatch(DisplayList displayList)
        {
            if (!_isFrameLayout)
            {
                return false;
            }

            foreach (var (element, parent, range) in _removals)
            {
                // gone with a box laid out again (its commands are replaced as a whole, as they
                // were in the frame), or already
                if (_relayouts.Any(relayout => relayout.Root == parent || relayout.Root.Contains(parent)) ||
                    IndexOf(displayList, range.First) is not (>= 0 and var start))
                {
                    continue;
                }

                if (start + range.Count > displayList.Commands.Count)
                {
                    return false;
                }

                var next = start + range.Count < displayList.Commands.Count ? displayList.Commands[start + range.Count] : null;

                if (!TryResizeEnclosingRanges(displayList, element, start, range.Count, -range.Count, next, parent))
                {
                    return false;
                }

                displayList.ReplaceRange(start, range.Count, []);
            }

            for (var index = 0; index < _relayouts.Count; index++)
            {
                var (root, before, after) = _relayouts[index];

                if (_relayouts.Skip(index + 1).Any(later => later.Root != root && later.Root.Contains(root)))
                {
                    continue;
                }

                if (before is { } range)
                {
                    if (IndexOf(displayList, range.First) is not (>= 0 and var start) || start + range.Count > displayList.Commands.Count)
                    {
                        return false;
                    }

                    if (!TryResizeEnclosingRanges(displayList, root, start, range.Count, after.Count - range.Count, after.Count > 0 ? after[0] : null))
                    {
                        return false;
                    }

                    displayList.ReplaceRange(start, range.Count, after);

                    if (after.Count == 0)
                    {
                        FindPaintLayer(root)?.Raised.RemoveAll(raised => ReferenceEquals(raised.Element, root));
                    }
                }
                else if (after.Count > 0)
                {
                    if (FindPaintPosition(displayList, root, after) is not (>= 0 and var position))
                    {
                        return false;
                    }

                    // the boxes around it paint it as well (e.g. a world moved by its inset, whose
                    // translation has to include a figure shown in it since)
                    if (!TryResizeEnclosingRanges(displayList, root, position, 0, after.Count, after[0]))
                    {
                        return false;
                    }

                    displayList.InsertRange(position, after);
                }
            }

            if (!TryApplyMoves(displayList))
            {
                return false;
            }

            if (!TryApplyRepaints(displayList) || !TryApplySvgRepaints(displayList))
            {
                return false;
            }

            if (!TryApplyEffects(displayList))
            {
                return false;
            }

            // the patched display list is the frame from now on
            _rendered.Clear();
            _relayouts.Clear();
            _removals.Clear();
            _repaints.Clear();
            _svgRepaints.Clear();
            _svgStyleChanges.Clear();
            _recolors.Clear();
            _recoloredGeneratedText.Clear();
            _effects.Clear();
            _transformedSincePatch.Clear();
            _repaintsChangeHitTesting = false;
            return true;
        }

        // The commands of a moved box are wrapped into a translation by how far it moved since the
        // layout, which a later move only changes.
        private bool TryApplyMoves(DisplayList displayList)
        {
            foreach (var root in _movedSincePatch)
            {
                // laid out again since
                if (!_moves.TryGetValue(root, out var offset))
                {
                    continue;
                }

                if (!_ranges.TryGetValue(root, out var range) || IndexOf(displayList, range.First) is not (>= 0 and var start) || start + range.Count > displayList.Commands.Count)
                {
                    return false;
                }

                var transform = new PushTransformCommand(RenderTransform2D.Translate(offset.X, offset.Y));

                if (_moveTransforms.TryGetValue(root, out var existing) && ReferenceEquals(range.First, existing))
                {
                    displayList.ReplaceRange(start, 1, [transform]);
                    _ranges[root] = (transform, range.Count);
                    ReplaceRangeStarts(existing, transform);
                }
                else
                {
                    // the boxes it is in (also one starting with it) take the transform in
                    if (!TryResizeEnclosingRanges(displayList, root, start, range.Count, 2, transform))
                    {
                        return false;
                    }

                    displayList.InsertRange(start + range.Count, [new PopTransformCommand()]);
                    displayList.InsertRange(start, [transform]);
                    _ranges[root] = (transform, range.Count + 2);
                }

                _moveTransforms[root] = transform;
            }

            _movedSincePatch.Clear();
            return true;
        }

        private static bool IsRaisedInFlow(Dictionary<string, string> styleMap) =>
            IsOutOfFlowPositioned(styleMap) || IsRelativePositioned(styleMap) || HasExplicitZIndex(styleMap);

        private static bool HasOpenScopeBefore(DisplayList displayList, int end)
        {
            var depth = 0;

            for (var index = 0; index < end; index++)
            {
                var name = displayList.Commands[index].GetType().Name;
                depth += name.StartsWith("Push", StringComparison.Ordinal) ? 1 : name.StartsWith("Pop", StringComparison.Ordinal) ? -1 : 0;
            }

            return depth != 0;
        }

        // The boxes around one whose commands (at the index given, before they are changed) become
        // that many more or fewer: their ranges grow or shrink, and one starting with the same
        // command starts with the new first one (false if there is none).
        private bool TryResizeEnclosingRanges(DisplayList displayList, IElement root, int start, int count, int difference, RenderCommand? first, IElement? parent = null)
        {
            for (var ancestor = parent ?? root.ParentElement; ancestor is not null; ancestor = ancestor.ParentElement)
            {
                if (_ranges.TryGetValue(ancestor, out var range) && IndexOf(displayList, range.First) is >= 0 and var ancestorStart &&
                    ancestorStart <= start && ancestorStart + range.Count >= start + count)
                {
                    if (ancestorStart == start)
                    {
                        if (first is null)
                        {
                            return false;
                        }

                        _ranges[ancestor] = (first, range.Count + difference);
                    }
                    else
                    {
                        _ranges[ancestor] = (range.First, range.Count + difference);
                    }
                }
            }

            return true;
        }

        // a range starting with a command replaced starts with its replacement
        private void ReplaceRangeStarts(RenderCommand before, RenderCommand after)
        {
            foreach (var (element, range) in _ranges.ToList())
            {
                if (ReferenceEquals(range.First, before))
                {
                    _ranges[element] = (after, range.Count);
                }
            }
        }

        /// <summary>
        /// Moves a box that only changed where its insets place it (e.g. the world of a game
        /// scrolled by its <c>left</c>, or a sprite placed by its <c>bottom</c>): an absolutely
        /// positioned box whose changed insets have the opposite one auto, in pixels before and
        /// after, is the same box elsewhere. Its commands are translated in the frame and its
        /// boxes moved, instead of laying it out again.
        /// </summary>
        /// <param name="element">The element whose style attribute changed.</param>
        private bool TryMove(IElement element)
        {
            if (!_isFrameLayout || !_context.RecordsPaintAnchors || !_ranges.ContainsKey(element) || !_metrics.ContainsKey(element) ||
                !_context.StyleMapCache.TryGetValue(element, out var before) || _context.BoxSystems.ContainsKey(element) ||
                before.GetValueOrDefault("position")?.Trim() is not ("absolute" or "fixed") ||
                element.ParentElement is not { } parent || !_pass.ComputedStyles.TryGetValue(element, out var laidOut) ||
                // what transitions or animates is not just elsewhere, it gets there
                CssTransitionTracker.HasTransition(laidOut) || laidOut.GetPropertyValue("animation-name")?.Trim() is not (null or "" or "none"))
            {
                return false;
            }

            // what changed of the style: of the style attribute, when it is known how it was (and that
            // its insets were the ones laid out), else of the computed style (a cascade of the element)
            var inline = element.GetStyle();
            var computed = default(ICssStyleDeclaration);
            List<string> changed;

            if (inline is null || !_inlineStyles.TryGetValue(element, out var seen) || !TryCompareInline(inline, seen, out changed))
            {
                if (!_pass.ComputedStyles.TryGetValue(parent, out var parentStyle) || ComputeStyle(element, parentStyle) is not { } cascaded)
                {
                    return false;
                }

                computed = cascaded;
                changed = CompareComputed(computed, laidOut);
                seen = null;
            }

            var moved = new Dictionary<string, string>(before, StringComparer.OrdinalIgnoreCase);
            var x = 0f;
            var y = 0f;

            foreach (var name in changed)
            {
                var to = computed is not null ? computed.GetPropertyValue(name) : inline!.GetPropertyValue(name);
                var opposite = name switch { "left" => "right", "right" => "left", "top" => "bottom", "bottom" => "top", _ => null };

                // the box is placed by the inset alone (its size does not depend on it), which is in
                // pixels: it moves by how far it is from where it was laid out (or moved to)
                if (opposite is null || before.GetValueOrDefault(opposite)?.Trim() is not (null or "" or "auto") ||
                    (computed is not null ? computed.GetPropertyValue(opposite) : inline!.GetPropertyValue(opposite))?.Trim() is not (null or "" or "auto") ||
                    !TryParsePixels(before.GetValueOrDefault(name), out var fromPixels) || !TryParsePixels(to, out var toPixels))
                {
                    // what the style attribute tells is not enough: the cascade tells
                    if (seen is not null)
                    {
                        _inlineStyles.Remove(element);
                        return TryMove(element);
                    }

                    return false;
                }

                switch (name)
                {
                    case "left":
                        x += toPixels - fromPixels;
                        break;
                    case "right":
                        x += fromPixels - toPixels;
                        break;
                    case "top":
                        y += toPixels - fromPixels;
                        break;
                    default:
                        y += fromPixels - toPixels;
                        break;
                }

                moved[name] = to;
            }

            if (changed.Count == 0)
            {
                return false;
            }

            _context.StyleMapCache[element] = moved;

            if (computed is not null)
            {
                _pass.ComputedStyles[element] = computed;
            }

            // the style attribute as it is now, which the next move compares with (its insets are the
            // ones of the box, unless a rule overrides them)
            if (inline is not null && (seen is not null || InsetsAreInline(inline, computed!)))
            {
                _inlineStyles[element] = SnapshotInline(inline);
            }
            else
            {
                _inlineStyles.Remove(element);
            }

            ApplyMove(element, x, y);
            return true;

            static bool TryParsePixels(string? value, out float pixels)
            {
                pixels = 0f;
                var trimmed = value?.Trim();
                return trimmed is not null && trimmed.EndsWith("px", StringComparison.Ordinal) &&
                    float.TryParse(trimmed[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out pixels);
            }

            static bool InsetsAreInline(ICssStyleDeclaration inline, ICssStyleDeclaration computed)
            {
                foreach (var name in s_insets)
                {
                    var declared = inline.GetPropertyValue(name);

                    if (!string.IsNullOrEmpty(declared) && !string.Equals(declared.Trim(), computed.GetPropertyValue(name)?.Trim(), StringComparison.Ordinal))
                    {
                        return false;
                    }
                }

                return true;
            }
        }

        private static readonly string[] s_insets = ["left", "top", "right", "bottom"];

        // The box (with what is in it) is somewhere else by the given offset: its boxes are, and its
        // commands are translated once the frame is patched (see TryApplyMoves).
        private void ApplyMove(IElement element, float x, float y)
        {
            foreach (var box in EnumerateBoxes(element))
            {
                if (_metrics.TryGetValue(box, out var metrics))
                {
                    var shifted = metrics with { BorderBoxX = metrics.BorderBoxX + x, BorderBoxY = metrics.BorderBoxY + y };
                    _metrics[box] = shifted;
                    _pageMetrics[box] = ToPage(shifted);
                }
            }

            var offset = _moves.GetValueOrDefault(element);
            _moves[element] = (offset.X + x, offset.Y + y);
            _movedSincePatch.Add(element);
        }

        // If the box may be moved instead of laid out again when its inset changed: it is placed by
        // its insets, has a range of commands of its own, and does not transition or animate.
        private bool CanMove(IElement element, Dictionary<string, string> before, ICssStyleDeclaration computed) =>
            _isFrameLayout && _context.RecordsPaintAnchors && _ranges.ContainsKey(element) && _metrics.ContainsKey(element) &&
            !_context.BoxSystems.ContainsKey(element) &&
            before.GetValueOrDefault("position")?.Trim() is "absolute" or "fixed" &&
            !CssTransitionTracker.HasTransition(computed) && computed.GetPropertyValue("animation-name")?.Trim() is null or "" or "none";

        // How far a changed inset moves the box (if it alone places it, in pixels before and after).
        private static bool TryGetInsetMove(string name, Dictionary<string, string> before, Dictionary<string, string> after, ref float x, ref float y)
        {
            var opposite = name switch { "left" => "right", "right" => "left", "top" => "bottom", "bottom" => "top", _ => null };

            if (opposite is null || before.GetValueOrDefault(opposite)?.Trim() is not (null or "" or "auto") ||
                after.GetValueOrDefault(opposite)?.Trim() is not (null or "" or "auto") ||
                !TryParsePixelValue(before.GetValueOrDefault(name), out var from) || !TryParsePixelValue(after.GetValueOrDefault(name), out var to))
            {
                return false;
            }

            switch (name)
            {
                case "left":
                    x += to - from;
                    break;
                case "right":
                    x += from - to;
                    break;
                case "top":
                    y += to - from;
                    break;
                default:
                    y += from - to;
                    break;
            }

            return true;
        }

        private static bool TryParsePixelValue(string? value, out float pixels)
        {
            pixels = 0f;
            var trimmed = value?.Trim();
            return trimmed is not null && trimmed.EndsWith("px", StringComparison.Ordinal) &&
                float.TryParse(trimmed[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out pixels);
        }

        // the style attributes of moved boxes as they were last seen (see TryMove)
        private readonly Dictionary<IElement, Dictionary<string, (ICssValue? Value, bool IsImportant)>> _inlineStyles = new(ReferenceEqualityComparer.Instance);

        private static Dictionary<string, (ICssValue? Value, bool IsImportant)> SnapshotInline(ICssStyleDeclaration inline)
        {
            var snapshot = new Dictionary<string, (ICssValue? Value, bool IsImportant)>(StringComparer.Ordinal);

            foreach (var property in inline)
            {
                snapshot[property.Name] = (property.RawValue, property.IsImportant);
            }

            return snapshot;
        }

        // The declarations of the style attribute that are not as they were (values are immutable,
        // usually the same instance); false if anything but a value changed, e.g. a declaration removed.
        private static bool TryCompareInline(ICssStyleDeclaration inline, Dictionary<string, (ICssValue? Value, bool IsImportant)> seen, out List<string> changed)
        {
            changed = new List<string>(2);

            if (inline.Length != seen.Count)
            {
                return false;
            }

            foreach (var property in inline)
            {
                if (!seen.TryGetValue(property.Name, out var before))
                {
                    return false;
                }

                if (before.IsImportant != property.IsImportant ||
                    !(ReferenceEquals(before.Value, property.RawValue) || (property.RawValue is { } value && value.Equals(before.Value))))
                {
                    changed.Add(property.Name);
                }
            }

            return true;
        }

        // what changed of the computed style, compared with the one of the layout (the values are
        // compared as they are: serializing all of them costs more than the move saves)
        private static List<string> CompareComputed(ICssStyleDeclaration computed, ICssStyleDeclaration laidOut)
        {
            var changed = new List<string>(2);

            foreach (var property in computed)
            {
                if (!IsSameValue(property, laidOut.GetProperty(property.Name)))
                {
                    changed.Add(property.Name);
                }
            }

            if (computed.Length != laidOut.Length)
            {
                foreach (var property in laidOut)
                {
                    if (computed.GetProperty(property.Name) is null)
                    {
                        changed.Add(property.Name);
                    }
                }
            }

            return changed;
        }

        // the element, its descendants, and their pseudo-elements, which have boxes of their own
        private IEnumerable<IElement> EnumerateBoxes(IElement root)
        {
            foreach (var element in root.DescendantsAndSelf<IElement>())
            {
                yield return element;

                if (_pass.Nodes.TryGetValue(element, out var node))
                {
                    foreach (var child in node.Children)
                    {
                        if (child is ElementRenderNode { Ref: IPseudoElement pseudo })
                        {
                            yield return pseudo;
                        }
                    }
                }
            }
        }

        private static bool IsSameValue(ICssProperty property, ICssProperty? other) =>
            other is not null && (ReferenceEquals(property.RawValue, other.RawValue) || (property.RawValue is { } value && value.Equals(other.RawValue)));

        private static bool IsInSubtree(IElement root, IElement element) =>
            ReferenceEquals(root, element) || root.Contains(element) ||
            (element is IPseudoElement && HitTesting.GetOriginatingElement(element) is var host && (ReferenceEquals(root, host) || root.Contains(host)));

        // how far the boxes around one were moved since the layout, which its own layout does not know of
        private (float X, float Y) GetMovedOffset(IElement element)
        {
            var x = 0f;
            var y = 0f;

            if (_moves.Count > 0)
            {
                for (var ancestor = element.ParentElement; ancestor is not null; ancestor = ancestor.ParentElement)
                {
                    if (_moves.TryGetValue(ancestor, out var offset))
                    {
                        x += offset.X;
                        y += offset.Y;
                    }
                }
            }

            return (x, y);
        }

        // the properties that change what a box paints of its own, but not where anything is
        private static readonly HashSet<string> s_decorationProperties = new(StringComparer.Ordinal)
        {
            "background-color", "background-image", "background-position", "background-size", "background-repeat", "background-origin", "background-attachment",
            "background-blend-mode", "background-clip", "border-top-color", "border-right-color", "border-bottom-color", "border-left-color",
            "outline-color", "outline-style", "outline-width", "outline-offset", "box-shadow",
        };

        // the properties a box is painted under as a whole, without changing where anything is
        private static readonly HashSet<string> s_effectProperties = new(StringComparer.Ordinal)
        {
            "transform", "translate", "rotate", "scale", "transform-origin", "opacity", "filter",
        };

        // the properties that change neither the layout nor the paint (but the cursor of the frame's map)
        private static readonly HashSet<string> s_inertProperties = new(StringComparer.Ordinal) { "cursor", "pointer-events" };

        /// <summary>
        /// Styles the subtree of the element anew, and if that only changed what its boxes paint
        /// of their own (e.g. a background or a border color by hovering) or the color of their
        /// text, keeps that to paint again in the frame (see <see cref="TryPatch"/>), instead of
        /// laying out anything.
        /// </summary>
        /// <param name="window">The window of the document.</param>
        /// <param name="element">The element whose style may have changed.</param>
        /// <param name="reachesDescendants">If the styles of its descendants may have changed, too (else only by inheriting changed values).</param>
        /// <param name="pseudoElementsOnly">If only the element and its pseudo-elements are looked at (e.g. for animated pseudo-elements).</param>
        /// <param name="keepsStyles">If only time has passed, i.e. the computed styles are the ones there are (see TryAnimate).</param>
        /// <returns>True if nothing but that changed, false if the subtree is to be laid out again.</returns>
        private bool TryRepaint(IWindow window, IElement element, bool reachesDescendants, bool pseudoElementsOnly = false, bool keepsStyles = false)
        {
            if (!_isFrameLayout || !_context.RecordsPaintAnchors || element.ParentElement is not { } parent ||
                !_pass.Nodes.TryGetValue(parent, out var parentNode) || !_context.StyleMapCache.ContainsKey(element))
            {
                return false;
            }

            // the nodes as rendered before, whose pseudo-elements were created with them
            var previousNodes = new Dictionary<IElement, ElementRenderNode>(ReferenceEqualityComparer.Instance);

            foreach (var descendant in keepsStyles ? [element] : element.DescendantsAndSelf<IElement>())
            {
                if (_pass.Nodes.TryGetValue(descendant, out var previousNode))
                {
                    previousNodes[descendant] = previousNode;
                }
            }

            if (keepsStyles && !previousNodes.ContainsKey(element))
            {
                return false;
            }

            // the children are only styled if they may have changed, the rules are the ones of the layout
            var node = keepsStyles ? previousNodes[element] : _context.GetStyleCollection(element) is { } styleCollection ? window.RenderPartial(element, parentNode, styleCollection) : window.Render(element, parentNode, _renderDevice);
            var styles = new List<(IElement Element, Dictionary<string, string> StyleMap)>();
            var repaints = new List<(object Key, Dictionary<string, string> StyleMap)>();
            var recolors = new List<IElement>();
            var generatedText = new List<(IText Text, IElement Element)>();
            var effects = new List<(object Key, IElement Previous, Dictionary<string, string> Before, Dictionary<string, string> After, bool IsTransformed)>();
            var changesHitTesting = false;
            // the element may also have moved by its insets (e.g. a sprite showing another frame elsewhere)
            var moveX = 0f;
            var moveY = 0f;
            var hasMoved = false;

            if (!Compare(node, reachesDescendants || pseudoElementsOnly))
            {
                return false;
            }

            foreach (var (changed, styleMap) in styles)
            {
                // a pseudo-element rendered again stands for the one laid out (see LaidOut)
                _context.StyleMapCache[LaidOut(changed)] = styleMap;
                _pass.PlaceholderStyles.Remove(changed);
            }

            foreach (var (changed, styleMap) in repaints)
            {
                _repaints[changed] = styleMap;
            }

            _recolors.UnionWith(recolors);

            foreach (var (text, pseudoElement) in generatedText)
            {
                _recoloredGeneratedText[text] = pseudoElement;
            }

            foreach (var (key, previous, before, after, isTransformed) in effects)
            {
                // the frame shows what the first change started from
                _effects[key] = (previous, _effects.TryGetValue(key, out var pending) ? pending.Before : before, after);

                if (isTransformed)
                {
                    _transformedSincePatch.Add(previous is IPseudoElement pseudo && CssAnimationTracker.GetHost(pseudo) is { } host ? host : previous);
                }
            }

            _repaintsChangeHitTesting |= changesHitTesting;
            _inlineStyles.Remove(element);

            if (hasMoved)
            {
                ApplyMove(element, moveX, moveY);
            }

            return true;

            bool Compare(IRenderNode current, bool visitsChildren)
            {
                // (an element whose pseudo-elements are the animated ones stays as it is)
                if (current is ElementRenderNode elementNode && !(keepsStyles && pseudoElementsOnly && ReferenceEquals(current, node)))
                {
                    var target = elementNode.Ref;

                    // the styles of the nodes looked at, as CollectSpecifiedStyles takes them for a layout
                    _context.SpecifiedStyles[target] = elementNode.SpecifiedStyle;
                    _pass.ComputedStyles[target] = elementNode.ComputedStyle;
                    _pass.Nodes[target] = elementNode;

                    var after = keepsStyles ? CreateStyleMapNow(elementNode) : CreateStyleMap(elementNode.ComputedStyle, target, _context);
                    var isHidden = string.Equals(after.GetValueOrDefault("display")?.Trim(), "none", StringComparison.OrdinalIgnoreCase);
                    var previous = keepsStyles ? LaidOut(target)
                        : target is IPseudoElement pseudo && elementNode.Parent is { } host && previousNodes.TryGetValue(host.Ref, out var previousHost)
                        ? previousHost.Children.OfType<ElementRenderNode>().FirstOrDefault(child => child.Ref is IPseudoElement other && other.PseudoName == pseudo.PseudoName)?.Ref
                        : target;

                    // a pseudo-element rendered again since the layout is no box of the frame: the
                    // laid out one is, and what was kept for the one in between goes
                    if (previous is IPseudoElement && !ReferenceEquals(previous, target) && !_metrics.ContainsKey(previous))
                    {
                        _context.SpecifiedStyles.Remove(previous);
                        _pass.ComputedStyles.Remove(previous);
                        _pass.Nodes.Remove(previous);
                        previous = LaidOut(previous);
                    }

                    if (previous is null || !_context.StyleMapCache.TryGetValue(previous, out var before))
                    {
                        // a box that was not laid out (and is not now) paints nothing; any other (e.g. of a
                        // pseudo-element, which is created anew) is laid out
                        return isHidden && target is not IPseudoElement;
                    }

                    if (_context.BoxSystems.TryGetValue(target, out var boxSystem))
                    {
                        RemapStyleMapToLogical(after, boxSystem);
                    }

                    var isDecorated = false;
                    var isRecolored = false;
                    var changesDecorationLines = false;
                    var hasEffect = false;
                    var isTransformed = false;

                    foreach (var name in before.Keys.Union(after.Keys))
                    {
                        if (string.Equals(before.GetValueOrDefault(name), after.GetValueOrDefault(name), StringComparison.Ordinal))
                        {
                            continue;
                        }

                        // what the children inherit changed (custom properties are none of the style map's)
                        visitsChildren |= s_inheritedProperties.Contains(name);

                        if (keepsStyles && visitsChildren)
                        {
                            return false;
                        }

                        if (ReferenceEquals(target, element) && s_insets.Contains(name) && CanMove(element, before, elementNode.ComputedStyle) &&
                            TryGetInsetMove(name, before, after, ref moveX, ref moveY))
                        {
                            hasMoved = true;
                            continue;
                        }

                        if (s_inertProperties.Contains(name))
                        {
                            changesHitTesting = true;
                            continue;
                        }

                        // composited: the box is painted in its scopes as before (see TryApplyEffects)
                        if (s_effectProperties.Contains(name))
                        {
                            hasEffect = true;
                            isTransformed |= name is not ("opacity" or "filter");
                            continue;
                        }

                        if (s_decorationProperties.Contains(name) && !string.Equals(after.GetValueOrDefault("background-clip")?.Trim(), "text", StringComparison.OrdinalIgnoreCase))
                        {
                            isDecorated = true;
                        }
                        else if (name == "color" || s_textDecorationProperties.Contains(name))
                        {
                            isRecolored = true;
                            changesDecorationLines |= name != "color";
                        }
                        else
                        {
                            return false;
                        }
                    }

                    // a paint() image is drawn from custom properties of the box (e.g. animated ones),
                    // which the style map doesn't have
                    if (!isDecorated && HasPaintImage(after) && previousNodes.TryGetValue(target, out var previousNode) &&
                        !HaveSameCustomProperties(previousNode.ComputedStyle, elementNode.ComputedStyle))
                    {
                        isDecorated = true;
                    }

                    styles.Add((target, after));

                    // a box that is not rendered (e.g. in a hidden menu), and is not now, paints nothing
                    if (isHidden || (target is not IPseudoElement && !_metrics.ContainsKey(target)))
                    {
                        return true;
                    }

                    // (a hidden box has no decorations, and stays hidden here)
                    if (isDecorated && !IsInvisible(after))
                    {
                        repaints.Add((GetPaintKey(elementNode), after));
                    }

                    if (hasEffect)
                    {
                        if (!KeepsEffectScopes(previous!, after))
                        {
                            return false;
                        }

                        effects.Add((GetPaintKey(elementNode), previous!, before, after, isTransformed));
                    }

                    if (isRecolored && !TryRecolor(elementNode, after, changesDecorationLines))
                    {
                        return false;
                    }
                }

                if (!visitsChildren)
                {
                    return true;
                }

                foreach (var child in current.Children)
                {
                    // the pseudo-elements of the element alone (e.g. animated ones), not its subtree
                    if (pseudoElementsOnly && ReferenceEquals(current, node) && child is not ElementRenderNode { Ref: IPseudoElement })
                    {
                        continue;
                    }

                    if (!Compare(child, visitsChildren: reachesDescendants))
                    {
                        return false;
                    }
                }

                return true;
            }

            static bool HasPaintImage(Dictionary<string, string> styleMap) =>
                styleMap.GetValueOrDefault("background-image")?.Contains("paint(", StringComparison.OrdinalIgnoreCase) == true ||
                styleMap.GetValueOrDefault("border-image-source")?.Contains("paint(", StringComparison.OrdinalIgnoreCase) == true;

            static bool HaveSameCustomProperties(ICssStyleDeclaration before, ICssStyleDeclaration after)
            {
                foreach (var property in before.Concat(after))
                {
                    if (property.Name.StartsWith("--", StringComparison.Ordinal) &&
                        !string.Equals(before.GetPropertyValue(property.Name), after.GetPropertyValue(property.Name), StringComparison.Ordinal))
                    {
                        return false;
                    }
                }

                return true;
            }

            // keeps the text of the box to be painted again; with the lines crossing it (which the
            // lines of a box do with the text of its descendants, too) also that in it
            bool TryRecolor(ElementRenderNode current, Dictionary<string, string> styleMap, bool changesLines)
            {
                if (!CanRestyleText(current, styleMap) ||
                    (changesLines && (_context.BoxSystems.ContainsKey(current.Ref) || _context.ContentSystems.ContainsKey(current.Ref))))
                {
                    return false;
                }

                var laidOut = LaidOut(current.Ref);

                if (current.Ref is IPseudoElement)
                {
                    foreach (var text in _pass.Nodes.TryGetValue(laidOut, out var laidOutNode) ? laidOutNode.Children.OfType<TextRenderNode>() : [])
                    {
                        generatedText.Add((text.Ref, laidOut));
                    }
                }

                recolors.Add(laidOut);

                foreach (var child in changesLines ? current.Children.OfType<ElementRenderNode>().Where(GeneratesBoxes) : [])
                {
                    if (!_context.StyleMapCache.TryGetValue(LaidOut(child.Ref), out var childStyle) || !TryRecolor(child, childStyle, changesLines))
                    {
                        return false;
                    }
                }

                return true;
            }

            // text of the element's own, painted by the layout with its fragments (no shadows, no
            // markers, no small caps, nothing a replaced element or a control paints of its own)
            static bool CanRestyleText(ElementRenderNode node, Dictionary<string, string> styleMap) =>
                (!IsReplacedElement(node.Ref) || PaintsNoText(node.Ref)) && ResolveFormControlKind(node) == FormControlKind.None &&
                styleMap.GetValueOrDefault("display")?.Contains("list-item", StringComparison.OrdinalIgnoreCase) != true &&
                styleMap.GetValueOrDefault("text-shadow")?.Trim() is null or "" or "none" &&
                styleMap.GetValueOrDefault("font-variant-caps")?.Trim() is null or "" or "normal";

            // an image has nothing in its color, unless it could not be loaded and shows its alt text
            static bool PaintsNoText(IElement replaced) =>
                replaced is IPseudoElement || (replaced is IHtmlImageElement && !IsBrokenImage(replaced));
        }

        /// <summary>
        /// Gets if the inherited property is one of a style map, whose change is looked at in the
        /// children of a box painted again (see TryRepaint).
        /// </summary>
        public static bool IsComparedInChildren(string name) => s_inheritedProperties.Contains(name);

        // the inherited properties of a style map, whose change the children of the box take
        private static readonly HashSet<string> s_inheritedProperties = new(StringComparer.Ordinal)
        {
            "color", "cursor", "visibility", "pointer-events", "font-size", "font-family", "font-weight", "font-style", "font-stretch",
            "font-variant-caps", "font-feature-settings", "font-kerning", "font-variant-ligatures", "font-variant-numeric", "font-variant-east-asian",
            "line-height", "letter-spacing", "word-spacing", "text-align", "text-align-last", "text-indent", "text-transform", "text-shadow",
            "white-space", "word-break", "overflow-wrap", "word-wrap", "hyphens", "tab-size", "direction", "lang", "list-style-type",
            "list-style-position", "writing-mode", "text-orientation", "accent-color", "border-collapse", "border-spacing", "caption-side",
            "empty-cells", "text-decoration", "text-decoration-line", "text-decoration-color", "text-decoration-style", "text-decoration-thickness",
        };

        // the properties of the lines painted with text (see ResolveTextStyle)
        private static readonly HashSet<string> s_textDecorationProperties = new(StringComparer.Ordinal)
        {
            "text-decoration", "text-decoration-line", "text-decoration-color", "text-decoration-style", "text-decoration-thickness",
        };

        /// <summary>
        /// Paints the boxes whose transform or opacity alone changed (see TryRepaint) under their
        /// new ones: the scopes a box opens right before its own decorations (see
        /// OpenElementEffectScopes) get the new values. The scopes have to be the ones the frame
        /// shows, with the values the frame was painted with, else the frame needs a layout (e.g.
        /// for a box that only gets a transform now, which changes the order of painting).
        /// </summary>
        /// <returns>True if all of them were painted so, false if the frame needs a layout.</returns>
        private bool TryApplyEffects(DisplayList displayList)
        {
            if (_effects.Count == 0)
            {
                return true;
            }

            var commands = displayList.Commands;
            var foundKeys = new HashSet<object>();

            for (var index = 0; index < commands.Count && foundKeys.Count < _effects.Count; index++)
            {
                if (commands[index] is not PaintAnchorCommand anchor || !_effects.TryGetValue(anchor.Key, out var effect))
                {
                    continue;
                }

                foundKeys.Add(anchor.Key);

                if (!TryApplyEffect(displayList, index, anchor, effect.Before, effect.After))
                {
                    return false;
                }
            }

            // a hidden pseudo-element (e.g. a glow shown on hover) paints nothing, so it has no
            // decorations to find it by, and nothing that changes under its scopes either
            foreach (var (key, effect) in _effects)
            {
                if (!foundKeys.Contains(key) && !(effect.Element is IPseudoElement && IsInvisible(effect.Before) && IsInvisible(effect.After)))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsInvisible(Dictionary<string, string> styleMap) =>
            styleMap.GetValueOrDefault("visibility")?.Trim().ToLowerInvariant() is "hidden" or "collapse";

        /// <summary>
        /// Gets if the box is painted under the scopes it opened in its new style, too. One it gets
        /// now (e.g. its first transform, or a filter) also changes how it is painted with the boxes
        /// around it, and what it is the containing block of, so the box is laid out again for it;
        /// it keeps the one it had at the identity, e.g. while it animates.
        /// </summary>
        private bool KeepsEffectScopes(IElement laidOut, Dictionary<string, string> after)
        {
            if (!_metrics.TryGetValue(laidOut, out var box))
            {
                return true;
            }

            var scopes = _pass.EffectScopes.GetValueOrDefault(laidOut);
            var fontSize = TryParsePixelValue(after.GetValueOrDefault("font-size"), out var size) ? size : 16f;
            return (scopes.Transform || ParseCssTransform(after, box.BorderBoxX, box.BorderBoxY, box.BorderBoxWidth, box.BorderBoxHeight, fontSize).IsIdentity) &&
                (scopes.Opacity || ParseCssOpacity(after) >= 1f) && scopes.Filter == ParseCssFilter(after).Count > 0;
        }

        private bool TryApplyEffect(DisplayList displayList, int anchorIndex, PaintAnchorCommand anchor, Dictionary<string, string> before, Dictionary<string, string> after)
        {
            var box = anchor.BorderBox;
            var fontSize = TryParsePixelValue(before.GetValueOrDefault("font-size"), out var size) ? size : 16f;
            var oldTransform = ParseCssTransform(before, box.X, box.Y, box.Width, box.Height, fontSize);
            var newTransform = ParseCssTransform(after, box.X, box.Y, box.Width, box.Height, fontSize);
            var oldOpacity = ParseCssOpacity(before);
            var newOpacity = ParseCssOpacity(after);
            // the scopes the box opened, outermost first: transform, blend mode, opacity, filter,
            // clip path, mask, then its backdrop filter
            var start = anchorIndex;

            while (start > 0 && displayList.Commands[start - 1] is PushTransformCommand or PushBlendModeCommand or PushOpacityCommand or PushFilterCommand or PushClipShapeCommand or PushMaskCommand or DrawBackdropFilterCommand)
            {
                start--;
            }

            var transformIndex = -1;
            var opacityIndex = -1;
            var filterIndex = -1;

            for (var index = start; index < anchorIndex; index++)
            {
                switch (displayList.Commands[index])
                {
                    // the box's own one has the transform it was painted with (one before it may be
                    // of the box around it, e.g. the scroll position of its content)
                    case PushTransformCommand push when IsAlike(push.Transform, oldTransform):
                        transformIndex = index;
                        break;
                    case PushOpacityCommand:
                        opacityIndex = index;
                        break;
                    case PushFilterCommand:
                        filterIndex = index;
                        break;
                }
            }

            // a filter (e.g. a blur getting stronger) is a scope of its own as well, which the box
            // has to keep
            var oldFilters = ParseCssFilter(before);
            var newFilters = ParseCssFilter(after);

            if (oldFilters.Count > 0 != newFilters.Count > 0 || filterIndex >= 0 != oldFilters.Count > 0 ||
                filterIndex >= 0 && !((PushFilterCommand)displayList.Commands[filterIndex]).Functions.SequenceEqual(oldFilters))
            {
                return false;
            }

            if (filterIndex >= 0 && !oldFilters.SequenceEqual(newFilters))
            {
                Replace(filterIndex, new PushFilterCommand(newFilters));
            }

            // a scope the box gets now changes how it is painted with the boxes around it (a box
            // keeps the one it had, e.g. at the identity while it animates)
            if (transformIndex < 0 && !newTransform.IsIdentity || opacityIndex < 0 && newOpacity < 1f ||
                transformIndex < 0 && !oldTransform.IsIdentity || opacityIndex < 0 && oldOpacity < 1f ||
                opacityIndex >= 0 && (transformIndex > opacityIndex || MathF.Abs(((PushOpacityCommand)displayList.Commands[opacityIndex]).Alpha - oldOpacity) > 1e-4f))
            {
                return false;
            }

            if (transformIndex >= 0 && !IsAlike(oldTransform, newTransform))
            {
                Replace(transformIndex, new PushTransformCommand(newTransform));
            }

            if (opacityIndex >= 0 && oldOpacity != newOpacity)
            {
                Replace(opacityIndex, new PushOpacityCommand(newOpacity));
            }

            return true;

            void Replace(int index, RenderCommand replacement)
            {
                var replaced = displayList.Commands[index];
                displayList.ReplaceRange(index, 1, [replacement]);
                ReplaceRangeStarts(replaced, replacement);
            }

            static bool IsAlike(RenderTransform2D a, RenderTransform2D b) =>
                MathF.Abs(a.A - b.A) < 1e-4f && MathF.Abs(a.B - b.B) < 1e-4f && MathF.Abs(a.C - b.C) < 1e-4f &&
                MathF.Abs(a.D - b.D) < 1e-4f && MathF.Abs(a.E - b.E) < 1e-2f && MathF.Abs(a.F - b.F) < 1e-2f;
        }

        // the pseudo-element of the layout with the paint key (host and name)
        private IElement? FindLaidOutPseudoElement(object key)
        {
            if (_laidOutPseudoElements is null)
            {
                _laidOutPseudoElements = [];

                foreach (var element in _metrics.Keys)
                {
                    if (element is IPseudoElement pseudo && CssAnimationTracker.GetHost(pseudo) is { } host)
                    {
                        _laidOutPseudoElements[(host, pseudo.PseudoName)] = element;
                    }
                }
            }

            return _laidOutPseudoElements.GetValueOrDefault(key);
        }

        // the pseudo-element of the layout the one given stands for (the element itself otherwise)
        private IElement LaidOut(IElement element) =>
            element is IPseudoElement pseudo && !_metrics.ContainsKey(element) && CssAnimationTracker.GetHost(pseudo) is { } host
                ? FindLaidOutPseudoElement((host, pseudo.PseudoName)) ?? element
                : element;

        // The style maps of animated elements without what animates them, and the styles they are of.
        // A style computed anew (after any change) is another one.
        private readonly Dictionary<IElement, (ICssStyleDeclaration Style, StyleMap Map)> _naturalStyleMaps = new(ReferenceEqualityComparer.Instance);

        // the style map of the node under its transitions and animations now
        private StyleMap CreateStyleMapNow(ElementRenderNode node)
        {
            if (!_naturalStyleMaps.TryGetValue(node.Ref, out var natural) || !ReferenceEquals(natural.Style, node.ComputedStyle))
            {
                _naturalStyleMaps[node.Ref] = natural = (node.ComputedStyle, CreateComputedStyleMap(node.ComputedStyle, node.Ref, _context));
            }

            var map = new StyleMap(natural.Map);
            ApplyActiveTransitionAndAnimationOverrides(map, node.ComputedStyle, node.Ref);
            return map;
        }

        /// <summary>
        /// Brings the boxes of animated elements to the time now (see the CSS animation and
        /// transition trackers): those of which only the transform or the opacity changes are painted
        /// under the new ones, without a layout (see TryApplyEffects), and the others (e.g. of an
        /// animated width) are laid out again, if they stay the same from outside.
        /// </summary>
        /// <param name="window">The window of the document.</param>
        /// <param name="elements">The animated elements, and if one of their pseudo-elements is the one animated.</param>
        /// <param name="keepsStyles">If nothing animated is part of the cascade (a custom property), so that the computed styles are the ones of the last frame.</param>
        /// <returns>True if that is all that changed, false if the document is to be laid out again.</returns>
        public bool TryAnimate(IWindow window, IReadOnlyCollection<(IElement Element, bool IsPseudo)> elements, bool keepsStyles)
        {
            // the style maps are created as for a layout of the pass (e.g. with the rules of its
            // style elements read once, not for every animated element in every frame)
            var previousPass = s_layoutPass.Value;
            s_layoutPass.Value = _pass;
            var laidOut = new List<IElement>();

            // those of animations that ended (or of elements removed) are not kept
            if (_naturalStyleMaps.Count > 4 * elements.Count)
            {
                _naturalStyleMaps.Clear();
            }

            try
            {
                foreach (var (element, isPseudo) in elements)
                {
                    if (!_metrics.ContainsKey(element) && !isPseudo)
                    {
                        return false;
                    }

                    // (what is inherited has to be computed)
                    if (!(keepsStyles && TryRepaint(window, element, reachesDescendants: false, isPseudo, keepsStyles)) &&
                        !TryRepaint(window, element, reachesDescendants: false, isPseudo))
                    {
                        laidOut.Add(element);
                    }
                }
            }
            finally
            {
                s_layoutPass.Value = previousPass;
            }

            return laidOut.Count == 0 || TryUpdate([], replaced: laidOut);
        }

        /// <summary>
        /// Keeps a change of the content of an inline SVG (e.g. a Lottie animation setting the
        /// transforms of its layers in every frame) to paint the SVG again (see
        /// <see cref="TryApplySvgRepaints"/>): its box is sized by the root's attributes and style
        /// alone, so nothing has to be laid out.
        /// </summary>
        /// <returns>True if the change was kept, false if it is to be looked at otherwise.</returns>
        private bool TryKeepSvgContentChange(IMutationRecord record)
        {
            var target = record.Target as IElement ?? record.Target?.ParentElement;

            if (target is null || !_isFrameLayout || target.NamespaceUri != NamespaceNames.SvgUri)
            {
                return false;
            }

            // the outermost svg, the replaced element of the HTML around it
            var root = default(IElement);

            for (var current = target; current is not null && current.NamespaceUri == NamespaceNames.SvgUri; current = current.ParentElement)
            {
                if (current.LocalName == "svg")
                {
                    root = current;
                }
            }

            // the root's attributes size its box; one that is no box of the frame (e.g. hidden) is left to the rest
            if (root?.ParentElement is null || (ReferenceEquals(target, root) && record.Type == "attributes") || !_metrics.ContainsKey(root))
            {
                return false;
            }

            // whether a `:has()` outside of it matches otherwise is looked at once for all changes
            _svgRootsChanged.Add(root);
            NoteSvgStyleChange(root, record);

            if (!_svgRepaints.ContainsKey(root))
            {
                _svgRepaints[root] = s_inlineSvgCacheByElement.TryGetValue(root, out var cached) ? cached.Resource.VectorImage : null;
            }

            return true;
        }

        /// <summary>
        /// Notes which elements of an inline SVG the page may style otherwise after the change: only
        /// the element of an attribute no rule selects by (e.g. the transforms and the `display` in
        /// the `style` of the layers of a Lottie animation, in every frame), else any of them.
        /// </summary>
        private void NoteSvgStyleChange(IElement root, IMutationRecord record)
        {
            var hadChanges = _svgStyleChanges.TryGetValue(root, out var changed);

            if (hadChanges && changed is null)
            {
                return;
            }

            if (record is { Type: "attributes", Target: IElement element, AttributeName: { } name } &&
                name is not ("class" or "id") && !IsStyledByAttributeChange(element, name, record.PreviousValue, element.GetAttribute(name)))
            {
                (changed ??= new HashSet<IElement>(ReferenceEqualityComparer.Instance)).Add(element);
                _svgStyleChanges[root] = changed;
            }
            else
            {
                _svgStyleChanges[root] = null;
            }
        }

        /// <summary>
        /// Records the inline SVGs kept by <see cref="TryKeepSvgContentChange"/> anew and draws them
        /// in place of their images in the frame.
        /// </summary>
        /// <returns>True if all of them were found, false if the frame needs a layout.</returns>
        private bool TryApplySvgRepaints(DisplayList displayList)
        {
            if (_svgRepaints.Count == 0)
            {
                return true;
            }

            var replacements = new Dictionary<SvgVectorImage, CachedImageResource>(ReferenceEqualityComparer.Instance);
            var previousPass = s_layoutPass.Value;
            s_layoutPass.Value = _pass;

            try
            {
                foreach (var (root, previous) in _svgRepaints)
                {
                    // the page's styles of its elements are resolved anew, too: only those of the
                    // elements that may have changed, if it is known which, and as it is known that
                    // the content changed, without telling it from the one before by its markup
                    if (_svgStyleChanges.TryGetValue(root, out var changed) && changed is not null &&
                        _pass.Styles.TryGetValue(root, out var before) && before.PageStyle is { } pageStyle)
                    {
                        _pass.Styles[root] = (UpdateSvgPageStyle(root, pageStyle, changed), $"\u0001changed {System.Threading.Interlocked.Increment(ref s_svgChangeCount)}");
                    }
                    else
                    {
                        _pass.Styles.Remove(root);
                    }

                    if (previous is null || !_document.Contains(root) || !TryGetOrLoadInlineSvgResource(root, out var resource) || resource?.VectorImage is null ||
                        resource.NaturalWidth != previous.NaturalWidth || resource.NaturalHeight != previous.NaturalHeight)
                    {
                        return false;
                    }

                    resource.VectorImage.IsChanging = true;
                    replacements[previous] = resource;
                }
            }
            finally
            {
                s_layoutPass.Value = previousPass;
            }

            var commands = displayList.Commands;
            var found = 0;

            for (var i = 0; i < commands.Count; i++)
            {
                if (commands[i] is DrawImageCommand { Image.VectorImage: { } vector } draw && replacements.TryGetValue(vector, out var replacement))
                {
                    displayList.ReplaceRange(i, 1, [draw with { Image = replacement.CreateImage(draw.Image.Width, draw.Image.Height) }]);
                    found++;
                }
            }

            return found >= replacements.Count;
        }

        /// <summary>
        /// Paints the decorations of the boxes kept by <see cref="TryRepaint"/> in their new style,
        /// in place of their old ones, and the text of the recolored elements in its new color.
        /// </summary>
        /// <returns>True if all of them were found, false if the frame needs a layout.</returns>
        private bool TryApplyRepaints(DisplayList displayList)
        {
            if (_repaints.Count == 0 && _recolors.Count == 0)
            {
                return true;
            }

            var commands = displayList.Commands;
            var repainted = new HashSet<object>();
            var replacements = new List<(int Start, int Count, IReadOnlyList<RenderCommand> Commands)>();
            var fragment = default(TextFragment);
            var fragmentOwner = default(IElement);
            var textLines = new Dictionary<IElement, TextLines?>(ReferenceEqualityComparer.Instance);

            for (var i = 0; i < commands.Count; i++)
            {
                switch (commands[i])
                {
                    case PaintAnchorCommand { IsHidden: true }:
                        break;
                    case PaintAnchorCommand anchor when _repaints.TryGetValue(anchor.Key, out var styleMap):
                    {
                        var end = i + 1;

                        while (end < commands.Count && commands[end] is not PaintAnchorEndCommand)
                        {
                            end++;
                        }

                        if (end == commands.Count)
                        {
                            return false;
                        }

                        var buffer = new DisplayList { Fonts = displayList.Fonts };
                        var bounds = anchor.BorderBox;
                        var box = ResolveBoxStyle(styleMap, anchor.Element);
                        box = box with { BorderRadius = ResolveBorderRadii(styleMap, bounds.Width, bounds.Height) };
                        var context = _context with { RecordsPaintAnchors = false };
                        // the paint() images of the background are drawn with the style of the box now
                        var outerPaintedNode = s_paintedNode;
                        s_paintedNode = _pass.Nodes.TryGetValue(anchor.Element, out var paintedNode) ? paintedNode : null;

                        try
                        {
                            PaintBoxDecorations(buffer, context, styleMap, anchor.Element, anchor.Key, box, bounds,
                                new EdgeSizes(anchor.Border.Y, anchor.Border.Width, anchor.Border.Height, anchor.Border.X),
                                new EdgeSizes(anchor.Padding.Y, anchor.Padding.Width, anchor.Padding.Height, anchor.Padding.X),
                                anchor.FillsTransparentBackground);
                        }
                        finally
                        {
                            s_paintedNode = outerPaintedNode;
                        }
                        replacements.Add((i + 1, end - i - 1, buffer.Commands.ToList()));
                        repainted.Add(anchor.Key);
                        i = end;
                        break;
                    }
                    case InlinePaintAnchorCommand anchor when _repaints.TryGetValue(anchor.Key, out var styleMap):
                    {
                        var buffer = new DisplayList { Fonts = displayList.Fonts };
                        PaintAnchoredInlineBox(buffer, anchor, ResolveBoxStyle(styleMap, anchor.Element));
                        replacements.Add((i, 1 + anchor.Count, buffer.Commands));
                        repainted.Add(anchor.Key);
                        i += anchor.Count;
                        break;
                    }
                    case PushTextFragmentCommand push when _recolors.Count > 0:
                        fragment = push.Fragment;
                        fragmentOwner = null;

                        for (var segment = 0; segment < fragment.Segments.Length; segment++)
                        {
                            var node = fragment.Segments[segment].Node;
                            var owner = node.ParentElement;
                            var restyled = owner is not null && _recolors.Contains(owner) ? owner : _recoloredGeneratedText.GetValueOrDefault(node);

                            // a run of the text of several elements of which some are restyled
                            if (segment > 0 && restyled != fragmentOwner)
                            {
                                return false;
                            }

                            fragmentOwner = restyled;
                        }

                        break;
                    case PopTextFragmentCommand:
                        fragmentOwner = null;
                        break;
                    case DrawTextCommand text when fragmentOwner is not null:
                        if (RestyleText(text, fragment!, fragmentOwner) is not { } restyledText)
                        {
                            return false;
                        }

                        replacements.Add((i, 1, [restyledText]));
                        break;
                    case DrawTextShadowCommand when fragmentOwner is not null:
                        return false;
                }
            }

            // the text in the new style: its color, and the lines across it, or null if they cannot
            // be told
            DrawTextCommand? RestyleText(DrawTextCommand text, TextFragment fragment, IElement owner)
            {
                if (GetColor(owner) is not { } color || GetTextLines(owner) is not { } lines)
                {
                    return null;
                }

                if (!lines.Underline && !lines.Overline && !lines.StrikeThrough)
                {
                    return text with { Color = color, Underline = false, Overline = false, StrikeThrough = false };
                }

                // the spaces at its edges, which the layout leaves out without lines to cross them
                if (fragment.Decorated is { } decorated && StripSoftHyphens(decorated.Text) is var decoratedText && text.Text != decoratedText)
                {
                    if (text.Text != StripSoftHyphens(fragment.Text))
                    {
                        return null;
                    }

                    text = text with { Text = decoratedText, X = text.X + decorated.X - fragment.X };
                }

                return text with
                {
                    Color = color,
                    Underline = lines.Underline,
                    Overline = lines.Overline,
                    StrikeThrough = lines.StrikeThrough,
                    DecorationColor = lines.Color,
                    DecorationStyle = lines.Style,
                    DecorationThickness = lines.Thickness,
                };
            }

            // the lines across the text of the element as styled now, as ResolveTextStyle has them:
            // looking as the nearest box declaring any says, from the styles of all boxes around it
            TextLines? GetTextLines(IElement element)
            {
                if (!textLines.TryGetValue(element, out var lines))
                {
                    var inherited = HitTesting.GetParentBox(element) is { } parent ? GetTextLines(parent) : new TextLines();
                    lines = inherited is { } around && _context.StyleMapCache.TryGetValue(element, out var map) ? Resolve(map, around) : null;
                    textLines[element] = lines;
                }

                return lines;

                TextLines? Resolve(Dictionary<string, string> map, TextLines around)
                {
                    var (underline, overline, strikeThrough) = ParseTextDecoration(map, around.Underline, around.Overline, around.StrikeThrough);

                    if (!HasOwnTextDecorationLines(map))
                    {
                        return around with { Underline = underline, Overline = overline, StrikeThrough = strikeThrough };
                    }

                    return GetColor(element) is { } color
                        ? new TextLines(underline, overline, strikeThrough,
                            ParseColor(map.GetValueOrDefault("text-decoration-color"), color),
                            ParseTextDecorationStyle(map, RenderTextDecorationStyle.Solid),
                            ParseLength(map, "text-decoration-thickness", ParseLength(map, "font-size", 0f, 0f, allowAuto: false), float.NaN, allowAuto: true))
                        : null;
                }
            }

            // the color of the element as styled now, inherited unless its style map has one
            RenderColor? GetColor(IElement element)
            {
                for (var current = element; current is not null; current = HitTesting.GetParentBox(current))
                {
                    if (!_context.StyleMapCache.TryGetValue(current, out var map))
                    {
                        return null;
                    }

                    if (map.TryGetValue("color", out var value) && !string.IsNullOrWhiteSpace(value))
                    {
                        return ParseColor(value, RenderColor.Black);
                    }
                }

                return _context.TextColor;
            }

            // a box that is painted nowhere (e.g. in a trial only) is not known to look the same
            if (repainted.Count != _repaints.Count)
            {
                return false;
            }

            // the boxes whose commands these are in have as many more or fewer
            if (!TryAdjustRanges(commands, replacements))
            {
                return false;
            }

            for (var i = replacements.Count - 1; i >= 0; i--)
            {
                var (start, count, replacement) = replacements[i];
                displayList.ReplaceRange(start, count, replacement);
            }

            return true;
        }

        // the lines across some text, and how they look
        private readonly record struct TextLines(bool Underline, bool Overline, bool StrikeThrough, RenderColor Color, RenderTextDecorationStyle Style, float Thickness);

        // Makes the ranges of the boxes fit the commands once the given ones are replaced (a box
        // painted again may paint more or fewer of them); false if a replacement cuts a range.
        private bool TryAdjustRanges(IReadOnlyList<RenderCommand> commands, List<(int Start, int Count, IReadOnlyList<RenderCommand> Commands)> replacements)
        {
            if (replacements.TrueForAll(static replacement => replacement.Count == replacement.Commands.Count && replacement.Count != 1))
            {
                return true;
            }

            var positions = new Dictionary<RenderCommand, int>(commands.Count, ReferenceEqualityComparer.Instance);

            for (var index = 0; index < commands.Count; index++)
            {
                positions[commands[index]] = index;
            }

            foreach (var (element, range) in _ranges.ToList())
            {
                if (!positions.TryGetValue(range.First, out var start))
                {
                    continue;
                }

                var end = start + range.Count;
                var first = range.First;
                var count = range.Count;

                foreach (var (replacedStart, replacedCount, replacement) in replacements)
                {
                    var replacedEnd = replacedStart + replacedCount;

                    if (replacedEnd <= start || replacedStart >= end)
                    {
                        continue;
                    }

                    if (replacedStart < start || replacedEnd > end || (replacedStart == start && replacement.Count == 0))
                    {
                        return false;
                    }

                    count += replacement.Count - replacedCount;

                    if (replacedStart == start)
                    {
                        first = replacement[0];
                    }
                }

                _ranges[element] = (first, count);
            }

            return true;
        }

        /// <summary>
        /// Gets where a box that isn't painted yet would paint: with the flow of its parent, or with
        /// the one of the page for a child of the body (e.g. a tooltip), whose positioned boxes all
        /// paint there unless it keeps them (see <see cref="PaintOrder"/>).
        /// </summary>
        private PaintLayer? FindPaintLayer(IElement root)
        {
            if (root.ParentElement is not { } parent || !ReferenceEquals(parent, _document.Body) || !_context.StyleMapCache.TryGetValue(parent, out var bodyStyle))
            {
                return _layers.GetValueOrDefault(root);
            }

            if (IsRaisedInFlow(bodyStyle))
            {
                return _layers.GetValueOrDefault(root) ?? _bodyLayer;
            }

            return !OpensScope(bodyStyle) && _context.StyleMapCache.TryGetValue(_document.DocumentElement, out var rootStyle) && !IsRaisedInFlow(rootStyle) && !OpensScope(rootStyle) ? _pageLayer : null;
        }

        // the properties that keep what a box contains together, with the values that don't
        private static readonly (string Name, string Initial)[] s_scopeProperties =
        [
            ("transform", "none"), ("translate", "none"), ("rotate", "none"), ("scale", "none"), ("opacity", "1"), ("filter", "none"), ("backdrop-filter", "none"),
            ("clip-path", "none"), ("mask-image", "none"), ("mix-blend-mode", "normal"), ("isolation", "auto"), ("position", "static"), ("float", "none"),
            ("column-count", "auto"), ("column-width", "auto"), ("writing-mode", "horizontal-tb"),
        ];

        private static bool OpensScope(Dictionary<string, string> styleMap) => ShouldClipOverflow(styleMap) ||
            s_scopeProperties.Any(property => styleMap.GetValueOrDefault(property.Name)?.Trim() is { Length: > 0 } value && !value.Equals(property.Initial, StringComparison.OrdinalIgnoreCase));

        // Where a box shown since the frame paints: among the children of its flow painted after
        // the in-flow content (by z-index, then document order), as they are now, else after the flow.
        private int FindPaintPosition(DisplayList displayList, IElement root, IReadOnlyList<RenderCommand> shown)
        {
            var zIndex = _context.StyleMapCache.TryGetValue(root, out var styleMap) ? ParseZIndex(styleMap) : 0;

            if (zIndex < 0 || FindPaintLayer(root) is not { } layer)
            {
                return -1;
            }

            layer.Raised.RemoveAll(raised => ReferenceEquals(raised.Element, root));
            var starts = new Dictionary<RenderCommand, int>(ReferenceEqualityComparer.Instance) { [layer.End] = -1 };
            var painted = new List<(RenderCommand First, int Count)>(layer.Raised.Count);

            foreach (var raised in layer.Raised)
            {
                // laid out again since (or hidden, or removed) or as in the frame
                var (first, count) = _ranges.TryGetValue(raised.Element, out var range) ? range
                    : _entries.ContainsKey(raised.Element) || HitTesting.GetOriginatingElement(raised.Element).GetRoot() is not (IDocument or IShadowRoot) ? (null!, 0)
                    : (raised.First, raised.Count);

                painted.Add((first, count));

                if (first is not null)
                {
                    starts[first] = -1;
                }
            }

            for (var index = 0; index < displayList.Commands.Count; index++)
            {
                if (starts.ContainsKey(displayList.Commands[index]))
                {
                    starts[displayList.Commands[index]] = index;
                }
            }

            var position = -1;
            var order = layer.Raised.Count;

            for (var index = 0; index < layer.Raised.Count; index++)
            {
                var raised = layer.Raised[index];

                if (painted[index].First is not { } first)
                {
                    continue;
                }

                if (starts[first] is not (>= 0 and var start))
                {
                    return -1;
                }

                if (raised.ZIndex > zIndex || (raised.ZIndex == zIndex && root.CompareDocumentPosition(raised.Element).HasFlag(DocumentPositions.Following)))
                {
                    position = start;
                    order = index;
                    break;
                }

                position = start + painted[index].Count;
            }

            if (position < 0 && starts[layer.End] is >= 0 and var last)
            {
                position = last + 1;
            }

            // (what is around all of a page's boxes, e.g. its canvas, opens no scope)
            if (position >= 0 && ReferenceEquals(layer, _pageLayer) && HasOpenScopeBefore(displayList, position))
            {
                return -1;
            }

            layer.Raised.Insert(order, new RaisedChild(root, zIndex, shown[0], shown.Count));
            return position;
        }

        private static int IndexOf(DisplayList list, RenderCommand command)
        {
            var commands = list.Commands;

            for (var index = 0; index < commands.Count; index++)
            {
                if (ReferenceEquals(commands[index], command))
                {
                    return index;
                }
            }

            return -1;
        }

        /// <summary>Gets the boxes as laid out (scrolled like the layout).</summary>
        public IReadOnlyDictionary<IElement, ElementLayoutMetrics> LayoutMetrics => _metrics;

        /// <summary>Gets the viewport size the layout was made for.</summary>
        public (int Width, int Height) Viewport => (_context.Width, _context.Height);

        /// <summary>Gets the style maps of the laid out elements.</summary>
        public IReadOnlyDictionary<IElement, Dictionary<string, string>> StyleMaps => _context.StyleMapCache;

        internal IReadOnlyDictionary<IElement, SubframeEntry> Subframes => _context.Subframes;

        internal void ResolveSubframes() => HtmlRenderer.ResolveSubframes(_document, _context);

        public static LayoutSnapshot Capture(IDocument document, IRenderDevice renderDevice) =>
            LayOut(document, renderDevice, s_defaultTextMeasurer, 0f, 0, isFrame: false, out _);

        /// <summary>
        /// Lays out the whole document scrolled by <paramref name="scrollOffsetY"/> (unculled, as
        /// geometry reads and hit testing need all of it), on a surface that many rows taller
        /// than the viewport, or, for <paramref name="viewportOnly"/>, just as much of it as
        /// the surface shows (see <see cref="IsPartial"/>).
        /// </summary>
        public static LayoutSnapshot LayOut(IDocument document, IRenderDevice renderDevice, ITextMeasurer textMeasurer, float scrollOffsetY, int surfaceExtraHeight, bool isFrame, out DisplayList displayList, bool viewportOnly = false)
        {
            var pass = new LayoutPass();
            var setupStart = RenderMetricsRecorder.Now;
            var context = CreateLayoutContext(document, renderDevice, textMeasurer) with { RecordsPaintAnchors = isFrame };

            // the lazy images of a frame load once near its viewport (see TakeNearImages)
            if (isFrame)
            {
                pass.CollectsLazyImages = true;
                pass.LazyLoadScrollY = scrollOffsetY;
            }
            pass.Metrics.Setup += RenderMetricsRecorder.Since(setupStart);
            var viewport = new RenderViewport(context.Width, context.Height);
            var capture = new LayoutCapture
            {
                Entries = new Dictionary<IElement, LayoutEntry>(ReferenceEqualityComparer.Instance),
                Containers = new Dictionary<IElement, ContainerEntry>(ReferenceEqualityComparer.Instance),
                Links = new HashSet<IElement>(ReferenceEqualityComparer.Instance),
                Stickies = new Dictionary<IElement, StickyRecord>(ReferenceEqualityComparer.Instance),
                Ranges = new Dictionary<IElement, (RenderCommand First, int Count)>(ReferenceEqualityComparer.Instance),
                Layers = new Dictionary<IElement, PaintLayer>(ReferenceEqualityComparer.Instance),
            };
            var previous = s_layoutCapture.Value;
            s_layoutCapture.Value = capture;

            try
            {
                displayList = BuildDisplayList(document, viewport, context, renderDevice, scrollOffsetY, measureFullExtent: !viewportOnly, surfaceExtraHeight: surfaceExtraHeight, pass: pass);
                var hitTestingStart = RenderMetricsRecorder.Now;
                var metrics = AddHitTestLayers(capture.Snapshot(), context);
                pass.Metrics.HitTesting += RenderMetricsRecorder.Since(hitTestingStart);
                return new LayoutSnapshot(document, renderDevice, context, pass, capture, metrics, scrollOffsetY, isFrame);
            }
            finally
            {
                s_layoutCapture.Value = previous;
            }
        }

        /// <summary>
        /// Takes the lazy images laid out (see <see cref="DefersLazyImage"/>) that are near the
        /// given area of the page now (the viewport, grown by the margin): within the margin of
        /// the box of every scroll container around them, too (e.g. not the far end of a
        /// carousel), as browsers do. The others stay until the page is scrolled (scrolling a
        /// container lays it out anew).
        /// </summary>
        internal List<DeferredImage> TakeNearImages(RenderRect area)
        {
            var near = new List<DeferredImage>();

            foreach (var entry in _pass.DeferredImages.Values)
            {
                if (IsNear(entry, area))
                {
                    near.Add(entry);
                }
            }

            foreach (var entry in near)
            {
                _pass.DeferredImages.Remove(entry.Image);
            }

            return near;
        }

        // the content of a scroll container is laid out unscrolled and moved when painted, so
        // the box of the image is moved by the scroll offsets of the containers around it, each
        // checked with what is inside of it moved
        private bool IsNear(DeferredImage entry, RenderRect area)
        {
            var root = entry.Image.Owner?.DocumentElement;
            var body = entry.Image.Owner?.Body;
            var box = entry.Box;

            for (var ancestor = entry.Image.ParentElement; ancestor is not null; ancestor = ancestor.ParentElement)
            {
                // the overflow of these is the viewport's
                if (ReferenceEquals(ancestor, root) || ReferenceEquals(ancestor, body) ||
                    !_context.StyleMapCache.TryGetValue(ancestor, out var styleMap) ||
                    !_pageMetrics.TryGetValue(ancestor, out var metrics) || metrics.IsViewportAnchored)
                {
                    continue;
                }

                var clipsX = Clips(styleMap, "overflow-x");
                var clipsY = Clips(styleMap, "overflow-y");

                if (!clipsX && !clipsY)
                {
                    continue;
                }

                var (scrollX, scrollY) = GetContentScrollOffset(ancestor);
                box = box with { X = box.X - scrollX, Y = box.Y - scrollY };

                if (!Overlaps(new RenderRect(metrics.BorderBoxX - LazyLoadMargin, metrics.BorderBoxY - LazyLoadMargin, metrics.BorderBoxWidth + 2f * LazyLoadMargin, metrics.BorderBoxHeight + 2f * LazyLoadMargin),
                    box, clipsX, clipsY))
                {
                    return false;
                }
            }

            return Overlaps(area, box, horizontally: true, vertically: true);

            static bool Clips(Dictionary<string, string> styleMap, string property) =>
                (styleMap.TryGetValue(property, out var value) || styleMap.TryGetValue("overflow", out value)) &&
                !string.IsNullOrWhiteSpace(value) && !value.Trim().Equals("visible", StringComparison.OrdinalIgnoreCase);
        }

        // a box of no size (an image before it loaded) at the edge counts as overlapping
        private static bool Overlaps(RenderRect area, RenderRect box, bool horizontally, bool vertically) =>
            (!horizontally || (box.X <= area.X + area.Width && box.X + box.Width >= area.X)) &&
            (!vertically || (box.Y <= area.Y + area.Height && box.Y + box.Height >= area.Y));

        private ElementLayoutMetrics ToPage(ElementLayoutMetrics metrics) =>
            metrics.IsViewportAnchored ? metrics : metrics with { BorderBoxY = metrics.BorderBoxY + _layoutScrollY };

        /// <summary>
        /// Gets the box of the element (in page coordinates, see <see cref="Metrics"/>) as seen in
        /// the viewport when the page is scrolled by the given offsets: the page moves, boxes in
        /// fixed boxes stay, and sticky boxes (with their content) stick anew.
        /// </summary>
        /// <summary>
        /// Gets the sticky boxes of a frame laid out with this layout, to stick anew at another
        /// scroll position (null if there is a sticky box that cannot).
        /// </summary>
        public IStickyFrame? GetStickyFrame(DisplayList displayList, HitTestMap hitTestMap, double scrollTop, int stickyCount) =>
            _isFrameLayout ? StickyFrame.Create(_stickies, _metrics, stickyCount, GetStickyViewport(_context), scrollTop, displayList, hitTestMap) : null;

        public ElementLayoutMetrics ToViewport(ElementLayoutMetrics metrics, double scrollX, double scrollY)
        {
            if (metrics.IsViewportAnchored)
            {
                return metrics;
            }

            var offsetX = (float)-scrollX;
            var offsetY = (float)-scrollY;
            // the sticky boxes are as laid out, scrolled by _layoutScrollY
            var viewport = GetStickyViewport(_context);
            viewport = new RenderRect(viewport.X + (float)scrollX, viewport.Y + (float)scrollY - _layoutScrollY, viewport.Width, viewport.Height);

            for (var sticky = metrics.Sticky; sticky is not null && _stickies.TryGetValue(sticky, out var record); sticky = record.Box.EnclosingSticky)
            {
                var (stickX, stickY) = ComputeStickyOffset(record.Box, record.ContainingBlock, viewport);
                offsetX += stickX - record.OffsetX;
                offsetY += stickY - record.OffsetY;
            }

            return metrics with { BorderBoxX = metrics.BorderBoxX + offsetX, BorderBoxY = metrics.BorderBoxY + offsetY };
        }

        /// <summary>
        /// Gets the boxes of all elements as seen in the viewport (see <see cref="ToViewport(ElementLayoutMetrics, double, double)"/>).
        /// </summary>
        public IReadOnlyDictionary<IElement, ElementLayoutMetrics> ToViewport(double scrollX, double scrollY)
        {
            if (scrollX == 0d && scrollY == 0d && _layoutScrollY == 0f && _stickies.Count == 0)
            {
                return _pageMetrics;
            }

            var result = new Dictionary<IElement, ElementLayoutMetrics>(_pageMetrics.Count, ReferenceEqualityComparer.Instance);

            foreach (var (element, metrics) in _pageMetrics)
            {
                result[element] = ToViewport(metrics, scrollX, scrollY);
            }

            return result;
        }

        /// <summary>
        /// Takes the changes of the document into the metrics. Changes are confined to the
        /// subtree of the element they are made to (its inline style, a class or attribute no
        /// selector with a sibling combinator or <c>:has()</c> refers to, or content changing no
        /// match of a <c>:has()</c> around it), and they only change the metrics of that subtree
        /// when its nearest box out of the flow (or not rendered) stays out of it, or its nearest
        /// in-flow block (or one of the next few around it) stays the same from outside. Anything
        /// else needs a full layout.
        /// </summary>
        /// <param name="records">The changes since the metrics were taken.</param>
        /// <param name="restyled">
        /// The elements whose styles changed since without a change of the DOM, e.g. by hovering
        /// (see <see cref="GetStateEffect"/>): their subtrees are styled and laid out again, too.
        /// </param>
        /// <param name="replaced">The replaced elements showing something else since, e.g. an image that has loaded.</param>
        /// <returns>True if the metrics are up to date, false if a full layout is needed.</returns>
        public bool TryUpdate(IReadOnlyList<IMutationRecord> records, IReadOnlyDictionary<IElement, bool>? restyled = null, IReadOnlyCollection<IElement>? replaced = null)
        {
            // how many enclosing roots a change may be laid out with, before a full layout is cheaper
            const int MaxEscalations = 3;
            // how many elements are not worth a full layout, whatever the size of the document
            const int MinElementsLaidOutAnyway = 200;

            // what is below the viewport was never laid out
            if (IsPartial || _document.DefaultView is not { } window)
            {
                return false;
            }

            var roots = new List<IElement>();
            _svgRootsChanged.Clear();

            // a changed style attribute may only paint differently (e.g. a sprite showing another
            // frame by its background-position), which is looked at once the roots are known
            var restyledByAttribute = new List<IElement>();
            var unchanged = GetUnchangedAttributes(records);
            var transient = GetTransientNodes(records);

            // what rules style anew, as they are new themselves or ask for a class that changed
            var restyledByRules = new RestyledElements(_document, _context.IsQuirksMode);
            var classes = GetChangedClasses(records);
            _takesStyleSheets = false;
            _structuralChanges.Clear();

            if (records.Any(record => IsStyleSheetChange(record) && !IsTransient(record, transient)))
            {
                if (!TryTakeStyleSheets(window, restyledByRules))
                {
                    return false;
                }

                _takesStyleSheets = true;
            }

            foreach (var record in records)
            {
                if (IsTransient(record, transient))
                {
                    continue;
                }

                // (with all changes of the attribute looked at once)
                if (record is { Type: "attributes", AttributeName: "class", Target: IElement classified })
                {
                    ref var change = ref CollectionsMarshal.GetValueRefOrNullRef(classes.Elements, classified);
                    change.IsTaken ??= TryRestyleByClass(classified, change.Before, (classes.Changed, classes.Removed), restyledByRules);

                    if (change.IsTaken == true)
                    {
                        continue;
                    }
                }

                if (TryAddOutOfFlow(window, record) is { } shown)
                {
                    foreach (var element in shown)
                    {
                        if (!AddRoot(element))
                        {
                            return false;
                        }
                    }

                    continue;
                }

                if (TryRemoveOutOfFlow(record) || IsChangeOfNothingRendered(record) || TryKeepSvgContentChange(record) ||
                    unchanged is not null && record is { Type: "attributes", AttributeName: { } attribute } && unchanged.Contains((record.Target, attribute)) ||
                    IsInertAttributeChange(record))
                {
                    continue;
                }

                if (GetChangedSubtree(record) is not { } changed)
                {
                    _svgRootsChanged.Clear();
                    return false;
                }

                if (record is { Type: "attributes", AttributeName: "style" } && ReferenceEquals(changed, record.Target))
                {
                    restyledByAttribute.Add(changed);
                }
                else if (!AddRoot(changed))
                {
                    return false;
                }
            }

            if (classes.Changed.Count > 0)
            {
                UpdateRelationalMatches(classes.Changed);
            }

            foreach (var element in _structuralChanges)
            {
                restyledByRules.Elements[element] = true;
            }

            // the content of an SVG matched by a `:has()` around it (the elements inside are styled
            // anew when it is recorded again)
            foreach (var svgRoot in _svgRootsChanged)
            {
                if (!KeepsRelationalMatches(svgRoot))
                {
                    _svgRootsChanged.Clear();
                    return false;
                }
            }

            _svgRootsChanged.Clear();

            // the style maps of what is painted again are created as for a layout of the pass (e.g.
            // with the rules of its style elements read once)
            var passBefore = s_layoutPass.Value;
            s_layoutPass.Value = _pass;

            try
            {
                if (!TryRestyle())
                {
                    return false;
                }
            }
            finally
            {
                s_layoutPass.Value = passBefore;
            }

            bool TryRestyle()
            {
                // shows something else in the same style (what left the document since is gone with its subtree)
                foreach (var element in replaced ?? [])
                {
                    if (element.Owner == _document && _document.Contains(element) && !AddRoot(element))
                    {
                        return false;
                    }
                }

                foreach (var element in restyledByAttribute)
                {
                    // laid out with its root anyway, or gone with its subtree (e.g. a coin of a game
                    // removed after its style changed), which the record of its removal lays out
                    if (roots.Any(root => root.Contains(element)) || element.Owner != _document || !_document.Contains(element))
                    {
                        continue;
                    }

                    if (!TryMove(element) && !TryRepaint(window, element, reachesDescendants: false) && !AddRoot(element))
                    {
                        return false;
                    }
                }

                foreach (var element in restyledByRules.LaidOut)
                {
                    if (!AddRoot(element))
                    {
                        return false;
                    }
                }

                // an element the rules hide or show, or whose box changes, is laid out with what is in it
                foreach (var (element, reachesDescendants) in restyledByRules.GetInOrder())
                {
                    if (!roots.Any(root => root.Contains(element)) && !TryRestyleElement(element, reachesDescendants))
                    {
                        return false;
                    }
                }

                foreach (var (element, reachesDescendants) in restyled ?? new Dictionary<IElement, bool>())
                {
                    if (!TryRestyleElement(element, reachesDescendants))
                    {
                        return false;
                    }
                }

                return true;

                bool TryRestyleElement(IElement element, bool reachesDescendants)
                {
                    // what has no box (e.g. in a hidden menu) gets none by its own style, unless that
                    // hides it (e.g. the menu, shown by the state of a sibling): the ancestor hiding
                    // it would have to change (which is restyled itself), only the children of a
                    // box with `display: contents` have boxes; what is not rendered at all has none of
                    // its own either (the content of an SVG is painted from the document)
                    if (!_metrics.ContainsKey(element) && element is not AngleSharp.Svg.Dom.ISvgElement &&
                        (!_pass.ComputedStyles.TryGetValue(element, out var computed) ||
                        computed.GetDisplay()?.Trim().ToLowerInvariant() is not ("contents" or "none")))
                    {
                        return true;
                    }

                    // what left the document since is gone with its subtree; what only paints differently is painted again
                    return element.Owner != _document || !_document.Contains(element) || TryRepaint(window, element, reachesDescendants) || AddRoot(element);
                }
            }

            bool AddRoot(IElement changed)
            {
                if (FindLayoutRoot(changed) is not { } root)
                {
                    return false;
                }

                if (!roots.Any(other => other == root || other.Contains(root)))
                {
                    roots.RemoveAll(root.Contains);
                    roots.Add(root);
                }

                return true;
            }

            var previousPass = s_layoutPass.Value;
            s_layoutPass.Value = _pass;

            try
            {
                var laidOut = new List<IElement>();

                foreach (var root in roots)
                {
                    // laid out with an enclosing root already
                    if (laidOut.Any(other => other.Contains(root)))
                    {
                        continue;
                    }

                    var current = root;
                    var attempted = 0;

                    for (var attempt = 0; !TryLayOutAgain(window, current, out var escalates); attempt++)
                    {
                        if (!escalates || attempt == MaxEscalations || current.ParentElement is not { } parentElement ||
                            FindLayoutRoot(parentElement) is not { } enclosing)
                        {
                            return false;
                        }

                        // the attempts must not cost more than the full layout they try to avoid
                        attempted += current.DescendantsAndSelf<IElement>().Count();
                        var next = attempted + enclosing.DescendantsAndSelf<IElement>().Count();

                        if (next > MinElementsLaidOutAnyway && next * 2 > _document.DocumentElement.DescendantsAndSelf<IElement>().Count())
                        {
                            return false;
                        }

                        current = enclosing;
                    }

                    laidOut.Add(current);
                    UpdateRelationalMatches(current);
                }
            }
            finally
            {
                s_layoutPass.Value = previousPass;
            }

            return true;
        }

        /// <summary>
        /// Gets the boxes a script added to the body, if they are out of the flow (or not rendered
        /// yet), e.g. a tooltip, a dialog or the preview of a link: they change nothing of the boxes
        /// of the page, unless a selector matching by the siblings of an element applies.
        /// </summary>
        /// <returns>The elements to lay out on their own, or null if it is another change.</returns>
        private List<IElement>? TryAddOutOfFlow(IWindow window, IMutationRecord record)
        {
            if (record.Type != "childList" || record.Target is not IElement parent || !ReferenceEquals(parent, _document.Body) || record.Removed is { Length: > 0 } ||
                record.Added is not { Length: > 0 } added || ChangesStyleSheets(record) || _context.StyleCollection is not { } styles ||
                !_pass.Nodes.TryGetValue(parent, out var parentNode) || !_containers.TryGetValue(parent, out var container))
            {
                return null;
            }

            var entries = new List<LayoutEntry>();

            foreach (var node in added)
            {
                if (node is IComment)
                {
                    continue;
                }

                // (one that was in the page is moved, and one added may be somewhere else since)
                if (node is not IElement element || element is AngleSharp.Svg.Dom.ISvgElement || !ReferenceEquals(element.ParentElement, parent) ||
                    element.DescendantsAndSelf<IElement>().Any(_metrics.ContainsKey) ||
                    window.RenderPartial(element, parentNode, styles) is not { } rendered ||
                    (GeneratesBoxes(rendered) && rendered.ComputedStyle.GetPropertyValue("position")?.Trim().ToLowerInvariant() is not ("absolute" or "fixed")))
                {
                    return null;
                }

                // as a child that wasn't rendered in the layout (see FindLayoutRoot)
                entries.Add(CreateEntry(rendered, parent, container));
            }

            if (!KeepsRelationalMatches(parent) || !TryFindStructuralChanges(record, parent, []))
            {
                return null;
            }

            foreach (var entry in entries)
            {
                _entries[entry.Node.Ref] = entry;
            }

            return entries.ConvertAll(static entry => entry.Node.Ref);
        }

        // An out-of-flow box (or one without a box) removed from its parent changes nothing of the
        // boxes around it (e.g. a coin of a game, of hundreds of sprites in the same parent), unless
        // a selector matching by the siblings of an element applies: its commands are taken out.
        private bool TryRemoveOutOfFlow(IMutationRecord record)
        {
            if (record.Type != "childList" || record.Target is not IElement parent || record.Added is { Length: > 0 } ||
                record.Removed is not { Length: > 0 } removed || ChangesStyleSheets(record) || !_metrics.ContainsKey(parent))
            {
                return false;
            }

            var elements = new List<IElement>();

            foreach (var node in removed)
            {
                switch (node)
                {
                    // (or put at the end of the body again, which adds it by another record)
                    case IElement element when (element.Parent is null || ReferenceEquals(element.Parent, _document.Body)) && IsRemovableOutOfFlow(element):
                        elements.Add(element);
                        break;
                    case IText text when string.IsNullOrWhiteSpace(text.Data):
                    case IComment:
                        break;
                    default:
                        return false;
                }
            }

            if (!KeepsRelationalMatches(parent) || !TryFindStructuralChanges(record, parent, elements))
            {
                return false;
            }

            foreach (var element in elements)
            {
                if (_ranges.TryGetValue(element, out var range))
                {
                    _removals.Add((element, parent, range));
                }

                if (_entries.TryGetValue(element, out var entry))
                {
                    Forget(entry.Node);
                }

                foreach (var gone in element.DescendantsAndSelf<IElement>())
                {
                    _entries.Remove(gone);
                    _layers.Remove(gone);
                    _ranges.Remove(gone);
                    _metrics.Remove(gone);
                    _pageMetrics.Remove(gone);
                    _moves.Remove(gone);
                    _moveTransforms.Remove(gone);
                    _movedSincePatch.Remove(gone);
                    _inlineStyles.Remove(gone);
                }

                _rendered[element] = (true, false);
            }

            return true;
        }

        // laid out on its own (out of the flow), or not rendered at all
        private bool IsRemovableOutOfFlow(IElement element)
        {
            if (!_metrics.ContainsKey(element) && !_ranges.ContainsKey(element))
            {
                return !element.DescendantsAndSelf<IElement>().Any(_metrics.ContainsKey);
            }

            return _entries.TryGetValue(element, out var entry) && !entry.IsInFlow && entry.Item is null && entry.HasBox &&
                _context.StyleMapCache.TryGetValue(element, out var styleMap) && IsOutOfFlowPositioned(styleMap) && !IsStickyPositioned(styleMap) &&
                // the counters of the boxes after it count it
                !element.DescendantsAndSelf<IElement>().Any(UsesCounters);

            bool UsesCounters(IElement candidate) =>
                _context.StyleMapCache.TryGetValue(candidate, out var map) &&
                new[] { "counter-increment", "counter-reset", "counter-set" }.Any(name => map.GetValueOrDefault(name)?.Trim() is { Length: > 0 } value && !value.Equals("none", StringComparison.OrdinalIgnoreCase));
        }

        // if no selector matching by the siblings of an element (e.g. :nth-child, :last-child,
        // + or ~) or by its children (:empty) may match the parent or one of its children
        private bool KeepsStructuralMatches(IElement parent, List<IElement> removed)
        {
            if (!_hasStructuralCompounds)
            {
                _structuralGroups = StructuralGroup.Collect(_document);
                _hasStructuralCompounds = true;
            }

            if (_structuralGroups is not { } groups)
            {
                return false;
            }

            if (groups.Count == 0)
            {
                return true;
            }

            var children = parent.Children.Concat(removed).ToList();
            var tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var classes = new HashSet<string>(StringComparer.Ordinal);
            var ids = new HashSet<string>(StringComparer.Ordinal);

            foreach (var child in children)
            {
                tags.Add(child.LocalName);
                classes.UnionWith(child.ClassList);

                if (child.Id is { Length: > 0 } id)
                {
                    ids.Add(id);
                }
            }

            bool MayMatchAChild(StructuralCompound compound) =>
                (compound.Tag is not { } tag || tags.Contains(tag)) && compound.Classes.All(classes.Contains) && compound.Ids.All(ids.Contains) &&
                children.Any(child => TryMatches(child, compound.Selector) != false);

            foreach (var group in groups)
            {
                // a compound of an element's own structure (e.g. :empty, :nth-child) may match the
                // parent or a child; compounds related by sibling combinators all have to match children
                if (group.Compounds.Count == 1 && TryMatches(parent, group.Compounds[0].Selector) != false)
                {
                    return false;
                }

                if (group.Compounds.All(MayMatchAChild))
                {
                    return false;
                }
            }

            return true;
        }

        private IElement? GetChangedSubtree(IMutationRecord record)
        {
            // style sheets come and go with style and link elements, which styles everything anew
            if (ChangesStyleSheets(record))
            {
                return null;
            }

            switch (record.Type)
            {
                case "attributes" when record.Target is IElement element && record.AttributeName is { } name:
                    return IsConfinedAttributeChange(element, name, record.PreviousValue) ? element : null;
                case "childList" when record.Target is IElement parent:
                    return KeepsRelationalMatches(parent) ? parent : null;
                case "characterData" when record.Target.Parent is IElement parent:
                    return KeepsRelationalMatches(parent) ? parent : null;
                default:
                    return null;
            }
        }

        /// <summary>
        /// Gets the attributes that have the value they had for the layout again (e.g. a script
        /// setting the same style on every pointer move), or null if there are none: the value
        /// before the first change of each is compared with its value now.
        /// </summary>
        private static HashSet<(INode Target, string Name)>? GetUnchangedAttributes(IReadOnlyList<IMutationRecord> records)
        {
            HashSet<(INode, string)>? seen = null;
            HashSet<(INode, string)>? unchanged = null;

            foreach (var record in records)
            {
                if (record is { Type: "attributes", Target: IElement element, AttributeName: { } name } && (seen ??= []).Add((element, name)) &&
                    string.Equals(record.PreviousValue, element.GetAttribute(name), StringComparison.Ordinal))
                {
                    (unchanged ??= []).Add((element, name));
                }
            }

            return unchanged;
        }

        /// <summary>
        /// Gets if the change is of an attribute that no element renders differently by (e.g. the
        /// title of a link, which link previews take away while it is hovered), and no style rule
        /// selects by or shows (with <c>attr()</c> in its content), so it changes nothing.
        /// </summary>
        private bool IsInertAttributeChange(IMutationRecord record) =>
            record is { Type: "attributes", Target: IElement { ShadowRoot: null } element, AttributeName: { } name } &&
            IsInertAttribute(name) && element.GetRoot() is IDocument && !ChangesStyleSheets(record) && !IsStyledByAttribute(element, name);

        // attributes of no meaning for how elements are rendered (unlike e.g. src, colspan or hidden)
        private static bool IsInertAttribute(string name) =>
            name.StartsWith("data-", StringComparison.OrdinalIgnoreCase) || name.StartsWith("aria-", StringComparison.OrdinalIgnoreCase) ||
            name.Length > 2 && name.StartsWith("on", StringComparison.OrdinalIgnoreCase) && name.Skip(2).All(char.IsAsciiLetterLower) ||
            name.ToLowerInvariant() is "title" or "role" or "tabindex" or "accesskey" or "draggable" or "spellcheck" or "translate" or
                "autocomplete" or "autocapitalize" or "enterkeyhint" or "inputmode" or "target" or "download" or "ping" or
                "referrerpolicy" or "hreflang" or "nonce" or "itemprop" or "itemscope" or "itemtype" or "itemid" or "itemref";

        // by attribute name, the keys of the compounds of the rules of the layout (with the user
        // agent's) selecting by it (null for one any element may match), and if any shows it by attr()
        private readonly Dictionary<string, (List<(CompoundKeys? Keys, List<AttributeSelector> Tests)> Compounds, bool IsShown)> _attributeRules = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Gets if a rule may style the element differently by the attribute: a compound selecting
        /// by it (e.g. <c>abbr[title]</c>) whose tag, classes and ids the element has, or content
        /// showing it. What else the compound asks for is not looked at, so it may only be too many.
        /// </summary>
        private bool IsStyledByAttribute(IElement element, string name)
        {
            var rules = GetAttributeRules(name);
            return rules.IsShown || rules.Compounds.Any(compound => compound.Keys is null || compound.Keys.Matches(element));
        }

        /// <summary>
        /// Gets if a rule may style the element differently after the attribute changed from one
        /// value to another: as <see cref="IsStyledByAttribute"/>, but only by compounds whose
        /// tests of the attribute tell the values apart (e.g. not <c>[style*="border-color"]</c>
        /// for a `style` going from `display: none` to `display: block`).
        /// </summary>
        private bool IsStyledByAttributeChange(IElement element, string name, string? before, string? after)
        {
            var rules = GetAttributeRules(name);
            return rules.IsShown || rules.Compounds.Any(compound => (compound.Keys is null || compound.Keys.Matches(element)) &&
                (compound.Tests.Count == 0 || compound.Tests.Any(test =>
                    test.Matches(before, test.IgnoresCase) != test.Matches(after, test.IgnoresCase) ||
                    test.Matches(before, ignoreCase: true) != test.Matches(after, ignoreCase: true))));
        }

        private (List<(CompoundKeys? Keys, List<AttributeSelector> Tests)> Compounds, bool IsShown) GetAttributeRules(string name)
        {
            if (!_attributeRules.TryGetValue(name, out var rules))
            {
                rules = FindAttributeRules(name);
                _attributeRules[name] = rules;
            }

            return rules;
        }

        /// <summary>The tag, classes and ids a compound selector asks for (outside of any arguments).</summary>
        private sealed record CompoundKeys(string? Tag, List<string> Classes, List<string> Ids)
        {
            public bool Matches(IElement element) =>
                (Tag is null || string.Equals(Tag, element.LocalName, StringComparison.OrdinalIgnoreCase)) &&
                Classes.All(element.ClassList.Contains) && Ids.All(id => string.Equals(element.Id, id, StringComparison.Ordinal));

            // null if the keys cannot be told (escapes, namespaces), as for a compound matching anything
            public static CompoundKeys? Parse(string compound)
            {
                if (compound.Contains('\\') || compound.Contains('|'))
                {
                    return null;
                }

                string? tag = null;
                var classes = new List<string>();
                var ids = new List<string>();
                var depth = 0;

                for (var i = 0; i < compound.Length; i++)
                {
                    var c = compound[i];

                    if (c is '(' or '[')
                    {
                        depth++;
                    }
                    else if (c is ')' or ']')
                    {
                        depth--;
                    }
                    else if (depth == 0 && (c is '.' or '#' || i == 0 && IsNameCharacter(c)))
                    {
                        var start = c is '.' or '#' ? i + 1 : i;
                        var end = start;

                        while (end < compound.Length && IsNameCharacter(compound[end]))
                        {
                            end++;
                        }

                        var key = compound[start..end];
                        (c == '.' ? classes : c == '#' ? ids : null)?.Add(key);
                        tag = c is '.' or '#' ? tag : key;
                        i = end - 1;
                    }
                }

                return new CompoundKeys(tag, classes, ids);
            }

            private static bool IsNameCharacter(char c) => char.IsLetterOrDigit(c) || c is '-' or '_' || c > 127;
        }

        private (List<(CompoundKeys? Keys, List<AttributeSelector> Tests)> Compounds, bool IsShown) FindAttributeRules(string name)
        {
            var escaped = Regex.Escape(name);
            var selector = new Regex(@"\[\s*(?:[^\s\]|]*\|)?" + escaped + @"\s*(?:[~|^$*]?=\s*(?:""[^""]*""|'[^']*'|[^\s\]]*)\s*[is]?\s*)?\]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            var content = new Regex(@"attr\(\s*" + escaped + @"\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            var compounds = new List<(CompoundKeys?, List<AttributeSelector>)>();
            var isShown = false;

            // the rules of the layout (with the user agent's), or the document's without them
            if (_context.StyleCollection is { } styles)
            {
                Add(styles);
            }
            else
            {
                foreach (var sheet in _document.StyleSheets.OfType<ICssStyleSheet>())
                {
                    Add(sheet.Rules);
                }
            }

            return (compounds, isShown);

            void Add(IEnumerable<ICssRule> rules)
            {
                foreach (var rule in rules)
                {
                    switch (rule)
                    {
                        case ICssStyleRule style:
                            if (style.SelectorText is { } text && text.Contains('['))
                            {
                                foreach (var compound in SiblingSelectors.SplitCompounds(text))
                                {
                                    var matches = selector.Matches(compound);

                                    if (matches.Count > 0)
                                    {
                                        // one testing another element (e.g. `:has([title])` or `:not([title] *)`) may style any element
                                        compounds.Add((matches.Any(match => !TestsCompoundElement(compound, match.Index)) ? null : CompoundKeys.Parse(compound), ParseAttributeTests(compound, name, matches.Count)));
                                    }
                                }
                            }

                            isShown |= style.Style?.GetPropertyValue("content") is { Length: > 0 } value && content.IsMatch(value);

                            if (style.Rules is { } nested)
                            {
                                Add(nested);
                            }

                            break;
                        case ICssGroupingRule group:
                            Add(group.Rules);
                            break;
                        case ICssImportRule { Sheet: { } sheet }:
                            Add(sheet.Rules);
                            break;
                    }
                }
            }
        }

        // the tests of the attribute in the compound, or none if not all of its tests can be told
        // (e.g. with a namespace prefix)
        private static List<AttributeSelector> ParseAttributeTests(string compound, string name, int count)
        {
            var tests = new List<AttributeSelector>();

            foreach (Match match in s_attributeSelectors.Matches(compound))
            {
                if (string.Equals(match.Groups[1].Value, name, StringComparison.OrdinalIgnoreCase))
                {
                    var expected = match.Groups[3].Success ? match.Groups[3].Value : match.Groups[4].Success ? match.Groups[4].Value : match.Groups[5].Value;
                    tests.Add(new AttributeSelector(match.Groups[2].Value, expected, match.Groups[6].Value is "i" or "I"));
                }
            }

            return tests.Count == count ? tests : [];
        }

        /// <summary>
        /// Gets if what is at the index of the compound tests the element the compound matches: it
        /// is outside of any argument, or each argument around it is a compound selector of a
        /// pseudo-class matching that element (e.g. <c>:where([dir])</c>, <c>:not(.a[title])</c>),
        /// not one of <c>:has()</c> or with a combinator (e.g. <c>:not([title] *)</c>).
        /// </summary>
        private static bool TestsCompoundElement(string compound, int index)
        {
            // a string may hold parentheses: then only what is outside of any argument
            if (compound.IndexOfAny(['"', '\'']) >= 0)
            {
                return compound[..index].Count(c => c == '(') <= compound[..index].Count(c => c == ')');
            }

            var depth = 0;

            for (var start = index - 1; start >= 0; start--)
            {
                var c = compound[start];

                if (c is ')' or ']')
                {
                    depth++;
                }
                else if (c == '[' && depth > 0)
                {
                    depth--;
                }
                else if (c == '(' && depth > 0)
                {
                    depth--;
                }
                else if (c == '(')
                {
                    // the argument around it, from this parenthesis to its closing one
                    var name = compound[..start];
                    var nameStart = name.LastIndexOf(':') + 1;

                    if (name[nameStart..].Trim().ToLowerInvariant() is not ("is" or "where" or "not" or "matches" or "any" or "-webkit-any" or "-moz-any") ||
                        !IsCompoundArgument(compound, start + 1, index))
                    {
                        return false;
                    }
                }
            }

            return true;

            // whether the selector of the argument list holding the index has no combinator
            static bool IsCompoundArgument(string text, int argumentStart, int index)
            {
                var from = argumentStart;
                var nesting = 0;

                for (var i = argumentStart; i < text.Length; i++)
                {
                    var c = text[i];

                    if (c is '(' or '[')
                    {
                        nesting++;
                    }
                    else if (c is ')' or ']')
                    {
                        if (nesting == 0)
                        {
                            return IsCompound(text[from..i]);
                        }

                        nesting--;
                    }
                    else if (c == ',' && nesting == 0)
                    {
                        if (i > index)
                        {
                            return IsCompound(text[from..i]);
                        }

                        from = i + 1;
                    }
                }

                return false;
            }

            static bool IsCompound(string selector)
            {
                var nesting = 0;

                foreach (var c in selector.Trim())
                {
                    if (c is '(' or '[')
                    {
                        nesting++;
                    }
                    else if (c is ')' or ']')
                    {
                        nesting--;
                    }
                    else if (nesting == 0 && (char.IsWhiteSpace(c) || c is '>' or '+' or '~'))
                    {
                        return false;
                    }
                }

                return true;
            }
        }

        // (unless their rules are taken in by the update already)
        private bool ChangesStyleSheets(IMutationRecord record) => !_takesStyleSheets && IsStyleSheetChange(record);

        private static bool IsStyleSheetChange(IMutationRecord record)
        {
            return IsSheetOwner(record.Target as IElement) || IsSheetOwner(record.Target.Parent as IElement) ||
                ContainsSheetOwner(record.Added) || ContainsSheetOwner(record.Removed);

            static bool IsSheetOwner(IElement? element) => element?.LocalName is "style" or "link";

            static bool ContainsSheetOwner(INodeList? nodes) =>
                nodes is not null && nodes.OfType<IElement>().Any(element => IsSheetOwner(element) || element.QuerySelector("style, link") is not null);
        }

        private bool IsConfinedAttributeChange(IElement element, string name, string? previousValue)
        {
            var selectors = GetSiblingSelectors();

            var value = element.GetAttribute(name);

            // e.g. :not([class*="ltag"] *) is only of interest when it matches one of the values only
            if (!selectors.MatchesAlike(name, previousValue, value))
            {
                return false;
            }

            switch (name)
            {
                case "style":
                    return true;
                case "class":
                    var before = (previousValue ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    var after = (value ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    return !before.Except(after).Concat(after.Except(before)).Any(token => selectors.Refers("." + token));
                case "id":
                    return !selectors.Refers("#" + previousValue) && !selectors.Refers("#" + value);
                // what is typed into a text field only matters to the states of its value
                case "value" when element is AngleSharp.Html.Dom.IHtmlInputElement:
                    return !s_valueStatePseudoClasses.Any(selectors.Refers) &&
                        (string.IsNullOrEmpty(previousValue) == string.IsNullOrEmpty(value) || !selectors.Refers(":placeholder-shown"));
                default:
                    // the states an attribute may change (e.g. checked for :checked), none for most
                    // (e.g. the src or a data- attribute of a script)
                    return !(s_attributeStates.TryGetValue(name, out var states) ? states : s_unknownAttributeStates).Any(selectors.Refers);
            }
        }

        // the pseudo-classes whose match depends on an attribute
        private static readonly Dictionary<string, string[]> s_attributeStates = new(StringComparer.OrdinalIgnoreCase)
        {
            ["checked"] = [":checked", ":default", ":indeterminate", ":valid", ":invalid"],
            ["selected"] = [":checked", ":default", ":valid", ":invalid"],
            ["disabled"] = [":disabled", ":enabled", ":valid", ":invalid", ":read-only", ":read-write"],
            ["required"] = [":required", ":optional", ":valid", ":invalid"],
            ["readonly"] = [":read-only", ":read-write", ":valid", ":invalid"],
            ["contenteditable"] = [":read-only", ":read-write"],
            ["placeholder"] = [":placeholder-shown"],
            ["open"] = [":open"],
            ["href"] = [":link", ":any-link", ":target"],
            ["lang"] = [":lang"],
            ["dir"] = [":dir"],
            ["name"] = [":target", ":checked", ":valid", ":invalid"],
            ["type"] = [":checked", ":default", ":indeterminate", ":valid", ":invalid", ":in-range", ":out-of-range", ":placeholder-shown", ":read-only", ":read-write"],
            ["value"] = [":valid", ":invalid", ":in-range", ":out-of-range", ":placeholder-shown", ":checked"],
            ["min"] = [":valid", ":invalid", ":in-range", ":out-of-range"],
            ["max"] = [":valid", ":invalid", ":in-range", ":out-of-range"],
            ["step"] = [":valid", ":invalid"],
            ["pattern"] = [":valid", ":invalid"],
            ["minlength"] = [":valid", ":invalid"],
            ["maxlength"] = [":valid", ":invalid"],
            ["multiple"] = [":valid", ":invalid"],
            ["form"] = [":valid", ":invalid", ":default"],
        };

        private static readonly string[] s_unknownAttributeStates = [];

        // elements that have no box, nor anything in them (unless a page shows them, e.g. a script
        // with display: block, which then has a box)
        private bool IsNeverRendered(IElement element)
        {
            for (var current = element; current is not null; current = current.ParentElement)
            {
                if (IsUnrenderedKind(current))
                {
                    return !_metrics.ContainsKey(current);
                }
            }

            return false;
        }

        private static bool IsUnrenderedKind(IElement element) =>
            element.LocalName is "head" or "script" or "template" or "meta" or "title" or "base" or "style" or "link" && element.NamespaceUri == NamespaceNames.HtmlUri;

        // e.g. scripts inserted into the body (only the siblings they have may match otherwise now)
        private bool AddsOrRemovesUnrenderedOnly(IMutationRecord record, IElement parent)
        {
            var nodes = (record.Added?.ToList() ?? []).Concat(record.Removed?.ToList() ?? []).ToList();

            if (nodes.Count == 0 || !nodes.All(node => node is IElement element && IsUnrenderedKind(element) && !_metrics.ContainsKey(element)))
            {
                return false;
            }

            return KeepsRelationalMatches(parent) && TryFindStructuralChanges(record, parent, record.Removed?.OfType<IElement>().ToList() ?? []);
        }

        /// <summary>
        /// Gets if the change is to what never has a box (e.g. a script loaded later, as WP Rocket
        /// does it, by changing its type and src), and styles nothing else.
        /// </summary>
        private bool IsChangeOfNothingRendered(IMutationRecord record)
        {
            if (ChangesStyleSheets(record))
            {
                return false;
            }

            return record.Type switch
            {
                // the states of an attribute (e.g. :checked by type) are none of such an element
                "attributes" => record.Target is IElement element && record.AttributeName is { } name && name != "style" && IsNeverRendered(element) &&
                    (name is "class" or "id" ? IsConfinedAttributeChange(element, name, record.PreviousValue) : GetSiblingSelectors().MatchesAlike(name, record.PreviousValue, element.GetAttribute(name))),
                "childList" => record.Target is IElement parent && (IsNeverRendered(parent) && KeepsRelationalMatches(parent) || AddsOrRemovesUnrenderedOnly(record, parent)),
                "characterData" => record.Target.Parent is IElement parent && IsNeverRendered(parent),
                _ => false,
            };
        }

        private SiblingSelectors GetSiblingSelectors() => _siblingSelectors ??= SiblingSelectors.Create(_document);

        /// <summary>
        /// Gets what a change of the given state (a pseudo-class like hover) of the element does to
        /// the styles of the document (see <see cref="SiblingSelectors.GetStateEffect"/>).
        /// </summary>
        public StateEffect GetStateEffect(IElement element, string pseudoClass, List<(IElement Element, bool ReachesDescendants)>? siblings = null)
        {
            // the rules of shadow trees are not looked into: what they may style in the state (an
            // element of the tree or its host, also from outside by `::part()`) is laid out again
            if ((element.ShadowRoot is { } shadowRoot && MentionsState(shadowRoot, pseudoClass, partsOnly: false)) ||
                (element.GetRoot() is IShadowRoot root && (MentionsState(root, pseudoClass, partsOnly: false) || StylesPartsInState(pseudoClass))))
            {
                return StateEffect.Unconfined;
            }

            return GetSiblingSelectors().GetStateEffect(element, pseudoClass, siblings);
        }

        // if a style rule of the tree (or one of a shadow tree in it, for parts) refers to the state
        private readonly Dictionary<(INode Root, string PseudoClass, bool PartsOnly), bool> _stateMentions = new();

        private bool MentionsState(INode root, string pseudoClass, bool partsOnly)
        {
            if (!_stateMentions.TryGetValue((root, pseudoClass, partsOnly), out var mentions))
            {
                var sheets = root is IShadowRoot shadowRoot ? shadowRoot.GetEffectiveStyleSheets() : ((IDocument)root).GetEffectiveStyleSheets();
                mentions = sheets.Any(sheet => Mentions(sheet.Rules));
                _stateMentions[(root, pseudoClass, partsOnly)] = mentions;
            }

            return mentions;

            bool Mentions(ICssRuleList rules) => rules.Any(rule => rule switch
            {
                ICssStyleRule style => (style.SelectorText.Contains(":" + pseudoClass, StringComparison.OrdinalIgnoreCase) &&
                    (!partsOnly || style.SelectorText.Contains("::part", StringComparison.OrdinalIgnoreCase))) || Mentions(style.Rules),
                ICssGroupingRule group => Mentions(group.Rules),
                ICssImportRule { Sheet: { } sheet } => Mentions(sheet.Rules),
                _ => false,
            });
        }

        // if a part of a shadow tree may be styled in the state from outside of it
        private bool StylesPartsInState(string pseudoClass)
        {
            return InTree(_document);

            bool InTree(INode root)
            {
                if (MentionsState(root, pseudoClass, partsOnly: true))
                {
                    return true;
                }

                foreach (var element in root.Descendants<IElement>())
                {
                    if (element.ShadowRoot is { } shadowRoot && InTree(shadowRoot))
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        /// <summary>
        /// Gets the computed style of the element as of the layout (kept up to date with the
        /// changes taken in since), if it was rendered.
        /// </summary>
        public ICssStyleDeclaration? GetComputedStyle(IElement element) => _pass.ComputedStyles.GetValueOrDefault(element);

        /// <summary>
        /// Computes the style of the element as it is now, inheriting from the given computed style
        /// of its parent, with the rules gathered for the layout (a cascade of the element only).
        /// </summary>
        public ICssStyleDeclaration? ComputeStyle(IElement element, ICssStyleDeclaration parentStyle) =>
            _context.GetStyleCollection(element) is { } styles ? styles.ComputeDeclarationsWithParent(element, parentStyle) : null;

        // If the content of the element changed without changing which elements a `:has()`
        // matches outside of it: the element and its ancestors, whose `:has()` looks into it.
        private bool KeepsRelationalMatches(IElement element)
        {
            foreach (var (compound, matches) in _relationalMatches)
            {
                if (matches is null)
                {
                    return false;
                }

                for (var current = element; current is not null; current = current.ParentElement)
                {
                    if (TryMatches(current, compound) is not { } isMatch || isMatch != matches.Contains(current))
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        // the content of a root laid out again may match differently now
        private void UpdateRelationalMatches(IElement root)
        {
            foreach (var (compound, matches) in _relationalMatches)
            {
                foreach (var element in root.DescendantsAndSelf<IElement>())
                {
                    if (TryMatches(element, compound) == true)
                    {
                        matches!.Add(element);
                    }
                    else
                    {
                        matches!.Remove(element);
                    }
                }
            }
        }

        private static HashSet<IElement>? TryQuerySelectorAll(IDocument document, string selector)
        {
            try
            {
                return new HashSet<IElement>(document.QuerySelectorAll(selector), ReferenceEqualityComparer.Instance);
            }
            catch (DomException)
            {
                return null;
            }
        }

        private bool? TryMatches(IElement element, string selector)
        {
            // parsed once instead of for every element of a root laid out again
            if (!_parsedSelectors.TryGetValue(selector, out var parsed))
            {
                parsed = element.Owner?.Context.GetService<AngleSharp.Css.Parser.ICssSelectorParser>()?.ParseSelector(selector);
                _parsedSelectors[selector] = parsed;
            }

            if (parsed is null)
            {
                return null;
            }

            return parsed.Match(element, element);
        }

        // the nearest element whose layout started in the last full layout (out of the flow, not
        // rendered, or a block of a block flow) below the body, or a not rendered child of a block
        private IElement? FindLayoutRoot(IElement element)
        {
            // laying out the body again is no cheaper than a full layout
            for (var current = element; current is not null && current != _document.Body; current = current.ParentElement)
            {
                if (_entries.ContainsKey(current))
                {
                    return current;
                }

                if (current.ParentElement is { } parent && _containers.TryGetValue(parent, out var container) &&
                    container.Node.Children.OfType<ElementRenderNode>().FirstOrDefault(child => child.Ref == current) is { } node &&
                    !GeneratesBoxes(node))
                {
                    _entries[current] = CreateEntry(node, parent, container);
                    return current;
                }
            }

            return null;
        }

        // the entry of a child without a box, as laid out from the inline content of the block, as most of them are
        private static LayoutEntry CreateEntry(ElementRenderNode node, IElement parent, ContainerEntry container) =>
            new(node, container.ContentX, container.ContentY, container.ContentWidth, container.ContentY, false,
                container.TextStyle, container.MaxY, container.ContentHeight, container.PositionedContainingX, container.PositionedContainingY,
                container.PositionedContainingWidth, container.PositionedContainingHeight,
                float.IsNaN(container.PositionedContainingHeight) ? parent : null, HasBox: false, HasStaticPosition: false);

        // Lays out a root again on its own. An in-flow block has to come out as it was (its box,
        // and what it leaves for the boxes after it), else (or when a box enters the flow) the
        // enclosing root is to be laid out instead (`escalates`).
        private bool TryLayOutAgain(IWindow window, IElement root, out bool escalates)
        {
            var entry = _entries[root];
            escalates = false;

            // a subtree of its own shadow tree, or in a vertical writing mode, is not taken apart
            if (entry.Node.Parent is not { } parent || root.GetRoot() is not IDocument ||
                entry.TextStyle.WritingMode != WritingModeKind.HorizontalTb || entry.TextStyle.FlowMode != WritingModeKind.HorizontalTb)
            {
                return false;
            }

            // an in-flow block with nothing reaching out of its subtree (or into it from above)
            var result = entry.Result;
            ElementLayoutMetrics laidOutBefore = default;

            if (entry.Item is not null && (!_metrics.TryGetValue(root, out laidOutBefore) || !TryGetStickyShift(root, out _, out _) || ReachesOutOfItsSubtree(entry.Node)))
            {
                escalates = true;
                return false;
            }

            if (entry.IsInFlow && (result is not { LeftNoFloats: true } || !_metrics.TryGetValue(root, out laidOutBefore) ||
                !TryGetStickyShift(root, out _, out _) || ReachesOutOfItsSubtree(entry.Node)))
            {
                escalates = true;
                return false;
            }

            // what the layout read of it for sizing the boxes around it, as it can't be asked for
            // anymore: the text in the DOM has changed, as have the styles after a failed attempt
            (float PercentageBase, IntrinsicWidths Widths)? contribution = _pass.Contributions.TryGetValue(root, out var read) ? read : null;
            (float PercentageBase, IntrinsicWidths Widths)? contentWidths = _pass.ContentWidths.TryGetValue(root, out var readContent) ? readContent : null;

            // what the display list shows of it, before it is forgotten
            var raisedBefore = _context.StyleMapCache.TryGetValue(root, out var styleBefore) && IsRaisedInFlow(styleBefore) ? ParseZIndex(styleBefore) : (int?)null;
            var hadBox = _rendered.TryGetValue(root, out var rendered) ? rendered.Before : entry.HasBox;
            (RenderCommand First, int Count)? before = _ranges.TryGetValue(root, out var range) ? range : null;

            Forget(entry.Node);
            var styleStart = RenderMetricsRecorder.Now;

            // the rules are the ones of the layout (changing them needs a full layout, see GetChangedSubtree)
            var node = _context.GetStyleCollection(root) is { } styleCollection ? window.RenderPartial(root, parent, styleCollection) : window.Render(root, parent, _renderDevice);
            BuildAnonymousTableBoxes(node);
            CollectSpecifiedStyles(node, _context);
            ResolveWritingModeSystems(node, WritingModeKind.HorizontalTb, _context);
            _pass.Metrics.Style += RenderMetricsRecorder.Since(styleStart);
            var layoutStart = RenderMetricsRecorder.Now;
            ProcessCounters(node, _context);

            var styleMap = GetOrCreateStyleMap(_context, root, node.ComputedStyle);

            // a positioned box shown now paints with the flow around its parent, unless that is
            // positioned itself (see PaintOrder), which only a layout of that flow knows
            if (before is null && GeneratesBoxes(node) && IsRaisedInFlow(styleMap) && FindPaintLayer(root) is null &&
                (root.ParentElement is not { } parentElement || !_context.StyleMapCache.TryGetValue(parentElement, out var parentStyle) || !IsRaisedInFlow(parentStyle)))
            {
                return false;
            }

            // a box given another z-index (or positioned since) paints elsewhere than it did
            var isReordered = before is not null && GeneratesBoxes(node) && raisedBefore != (IsRaisedInFlow(styleMap) ? ParseZIndex(styleMap) : null);

            if (isReordered && (raisedBefore is not >= 0 || !IsRaisedInFlow(styleMap) || ParseZIndex(styleMap) < 0 || FindPaintLayer(root) is null))
            {
                return false;
            }

            if (entry.Item is { } item)
            {
                // the container is left alone if it would see the same item
                if (!GeneratesBoxes(node) || IsOutOfFlowPositioned(styleMap) || IsStickyPositioned(styleMap) || ReachesOutOfItsSubtree(node) ||
                    !LooksTheSameToContainer(node, entry, item))
                {
                    escalates = true;
                    return false;
                }
            }
            else if (entry.IsInFlow)
            {
                // the block has to stay one of the flow
                if (!GeneratesBoxes(node) || IsOutOfFlowPositioned(styleMap) || IsFloated(styleMap) || IsStickyPositioned(styleMap) ||
                    ClassifyFlowChild(node, _context) != FlowChildKind.Block || ReachesOutOfItsSubtree(node))
                {
                    escalates = true;
                    return false;
                }
            }
            else if (GeneratesBoxes(node) && !IsOutOfFlowPositioned(styleMap))
            {
                // a box entering the flow moves the boxes after it
                escalates = true;
                return false;
            }
            else if (GeneratesBoxes(node) && !entry.HasStaticPosition && !IsPlacedByInsets(styleMap))
            {
                // without a static position to start from, the box has to be placed by its insets
                return false;
            }

            var positionedContainingHeight = entry.PositionedContainingHeight;
            var textIndentConsumed = entry.TextIndentConsumed;

            // a box waiting for the height of its parent is laid out once that is known (see LayoutElement)
            if (entry.DeferContainer is { } container && DependsOnContainingBlockHeight(styleMap))
            {
                if (!_containers.TryGetValue(container, out var containerEntry) || float.IsNaN(containerEntry.PaddingBoxHeight))
                {
                    return false;
                }

                positionedContainingHeight = containerEntry.PaddingBoxHeight;
                textIndentConsumed = true;
            }

            var capture = new LayoutCapture { Entries = _entries, Containers = _containers, Links = _links, Stickies = _stickies, Ranges = _ranges, Layers = _layers };
            var displayList = new DisplayList { Fonts = _context.Fonts };
            var previous = s_layoutCapture.Value;
            s_layoutCapture.Value = capture;

            _context.HoistCandidates.Clear();
            var cursorY = entry.CursorY;
            var previousBlockMarginBottom = entry.PreviousBlockMarginBottom;
            var suppressNextBlockTopMargin = entry.SuppressNextBlockTopMargin;
            var floats = new FloatArea();
            var enclosingSticky = s_stickyElement;

            try
            {
                // laid out inside its sticky ancestors, which moved it after their layouts
                s_stickyElement = FindStickyAncestor(root);

                if (entry.Item is not null)
                {
                    capture.NextItem = entry with { Node = node };
                }
                else if (entry.IsInFlow)
                {
                    capture.InFlowRoot = root;
                }

                LayoutNode(
                    node,
                    entry.ContainingX,
                    entry.ContainingY,
                    entry.ContainingWidth,
                    ref cursorY,
                    ref previousBlockMarginBottom,
                    ref suppressNextBlockTopMargin,
                    floats,
                    ref textIndentConsumed,
                    entry.TextStyle,
                    _context,
                    displayList,
                    entry.MaxY,
                    isFlexItem: entry.Item is not null,
                    isRowDirection: entry.Item?.IsRowDirection ?? true,
                    flexMainSize: entry.Item?.MainSize,
                    flexCrossSize: entry.Item?.CrossSize,
                    containingHeight: entry.ContainingHeight,
                    positionedContainingX: entry.PositionedContainingX,
                    positionedContainingY: entry.PositionedContainingY,
                    positionedContainingWidth: entry.PositionedContainingWidth,
                    positionedContainingHeight: positionedContainingHeight,
                    mainAxisMarginsPlaced: entry.Item is not null,
                    crossAxisMarginsPlaced: entry.Item?.CrossMarginsPlaced ?? false,
                    percentageBasisWidth: entry.Item?.PercentageBasisWidth ?? float.NaN);

                if (entry.Item is { } placedItem)
                {
                    SetUsedMargins(root, placedItem.UsedMargins);
                }

                if (TryGetStickyShift(root, out var stickyX, out var stickyY) && (stickyX != 0f || stickyY != 0f))
                {
                    MoveRecorded(capture, stickyX, stickyY);
                }

                // the scroll containers around it move its metrics as they did in the full layout
                for (var ancestor = root.ParentElement; ancestor is not null; ancestor = ancestor.ParentElement)
                {
                    if (_context.StyleMapCache.TryGetValue(ancestor, out var ancestorStyleMap) && ShouldClipOverflow(ancestorStyleMap) &&
                        GetContentScrollOffset(ancestor) is var scroll && scroll != default)
                    {
                        MoveScrolledContent(capture, 0, ancestor, scroll);
                    }
                }
            }
            finally
            {
                s_stickyElement = enclosingSticky;
                s_layoutCapture.Value = previous;
                _pass.Metrics.Layout += RenderMetricsRecorder.Since(layoutStart);
            }

            // a positioned box in it that paints with the flow around it (see PaintOrder), which it
            // would in a full layout if it is no stacking context or clip (a new one, as the root
            // of one there was not laid out on its own)
            if (!IsRaisedInFlow(styleMap) && !IsStickyPositioned(styleMap) &&
                // (inline content lifted above a float leaves no entry to start from, see PaintOrder)
                _context.HoistCandidates.Any(candidate => candidate.Z != InlineContentLayer && ReferenceEquals(candidate.DisplayList, displayList) && root.Contains(HitTesting.GetOriginatingElement(candidate.Element)) &&
                    displayList.Commands.IndexOf(candidate.First) is >= 0 and var position && !HasOpenScopeBefore(displayList, position)))
            {
                _context.HoistCandidates.Clear();
                return false;
            }

            _context.HoistCandidates.Clear();

            // an item that got its main size by being laid out has to keep it, and so its box
            if (entry.Item is { } sameItem && ((!float.IsNaN(sameItem.DeferredMainSize) && Math.Max(0f, cursorY - entry.CursorY) != sameItem.DeferredMainSize) ||
                !capture.TryGet(root, out var laidOutAsItem) || !HasSameBox(laidOutAsItem, laidOutBefore) || !ContributesTheSame(contribution, contentWidths, node, entry)))
            {
                escalates = true;
                return false;
            }

            // the boxes after an in-flow block are where they were if it is the same from outside
            if (entry.IsInFlow && (cursorY != result!.CursorY || previousBlockMarginBottom != result.PreviousBlockMarginBottom ||
                suppressNextBlockTopMargin != result.SuppressNextBlockTopMargin || textIndentConsumed != result.TextIndentConsumed || floats.HasFloatsBelow(cursorY) ||
                !capture.TryGet(root, out var laidOut) || !HasSameBox(laidOut, laidOutBefore) ||
                !ContributesTheSame(contribution, contentWidths, node, entry) ||
                (entry.SuppressNextBlockTopMargin && GetCollapsedTopMargin(node, entry.ContainingWidth, _context) != entry.AbsorbedTopMargin)))
            {
                escalates = true;
                return false;
            }

            var hitTestingStart = RenderMetricsRecorder.Now;

            // laid out where it was before the boxes around it moved, which its commands are
            // translated by in the frame (see TryApplyMoves), as are its boxes here
            var movedOffset = GetMovedOffset(root);

            foreach (var (element, metrics) in AddHitTestLayers(capture.Snapshot(), _context))
            {
                var placed = movedOffset == default ? metrics : metrics with { BorderBoxX = metrics.BorderBoxX + movedOffset.X, BorderBoxY = metrics.BorderBoxY + movedOffset.Y };
                _metrics[element] = placed;
                _pageMetrics[element] = ToPage(placed);
            }

            // what moved in it is laid out where it is now, with what its style is now
            if (_moves.Count > 0)
            {
                foreach (var moved in _moves.Keys.Where(moved => IsInSubtree(root, moved)).ToList())
                {
                    _moves.Remove(moved);
                    _moveTransforms.Remove(moved);
                }
            }

            if (_inlineStyles.Count > 0)
            {
                foreach (var seen in _inlineStyles.Keys.Where(seen => IsInSubtree(root, seen)).ToList())
                {
                    _inlineStyles.Remove(seen);
                }
            }

            _pass.Metrics.HitTesting += RenderMetricsRecorder.Since(hitTestingStart);

            _rendered[root] = (hadBox, GeneratesBoxes(node));

            if (isReordered)
            {
                _relayouts.Add((root, before, []));
                before = null;
            }

            _relayouts.Add((root, before, displayList.Commands.ToList()));

            return true;
        }

        // what the box around it read of it (if anything) comes out the same
        private bool ContributesTheSame((float PercentageBase, IntrinsicWidths Widths)? contribution, (float PercentageBase, IntrinsicWidths Widths)? contentWidths, ElementRenderNode node, LayoutEntry entry) =>
            (contribution is not { } outer || ComputeOuterIntrinsicWidths(node, entry.TextStyle, outer.PercentageBase, _context) == outer.Widths) &&
            (contentWidths is not { } content || ComputeContentIntrinsicWidths(node, ResolveTextStyle(GetOrCreateStyleMap(_context, node.Ref, node.ComputedStyle), entry.TextStyle, _context), content.PercentageBase, _context) == content.Widths);

        /// <summary>
        /// Whether a flex or grid container would size and place its items as it did: what it reads
        /// of the item is the same, including the size the item would like at its main size.
        /// </summary>
        private bool LooksTheSameToContainer(ElementRenderNode node, LayoutEntry entry, ItemLayout item)
        {
            if (item.Grid is { } grid)
            {
                // measured for its row, if at all, which the row has to get again
                var styleMap = GetOrCreateStyleMap(_context, node.Ref, node.ComputedStyle);
                var properties = ReadGridItemProperties(styleMap);
                return properties.Count == grid.Properties.Count && properties.All(property => grid.Properties.GetValueOrDefault(property.Key) == property.Value) &&
                    (float.IsNaN(grid.MeasuredHeight) || Math.Abs(MeasureGridItemHeight(node, grid.AreaWidth, entry.TextStyle, _context, grid.MaxY) - grid.MeasuredHeight) <= GridRowTolerance);
            }

            if (item.Flex is not { } flex)
            {
                return false;
            }

            // an item whose automatic minimum its line resolved is compared with it resolved
            var info = CreateFlexItemLayoutInfo(node, item.IsRowDirection, flex.RelativeTo, flex.HeightRelativeTo, entry.TextStyle, _context, flex.DeferringAlignItems, resolvesMinimum: !flex.Info.DefersMinimum);

            return info with { Node = null!, Style = null! } == flex.Info &&
                (float.IsNaN(flex.EstimatedCrossSize) || EstimateFlexItemCrossSize(node, flex.FinalMainSize, item.IsRowDirection, entry.TextStyle, _context, flex.CrossAvailable, flex.RelativeTo) == flex.EstimatedCrossSize);
        }

        // (what its text extends to is in it, as its box is laid out again)
        private static bool HasSameBox(ElementLayoutMetrics first, ElementLayoutMetrics second) =>
            first with { Layer = default, Sticky = null, TextRight = 0f, TextBottom = 0f } == second with { Layer = default, Sticky = null, TextRight = 0f, TextBottom = 0f };

        // The nearest sticky ancestor, which is what the metrics of a box in it name.
        private IElement? FindStickyAncestor(IElement element)
        {
            for (var ancestor = element.ParentElement; ancestor is not null; ancestor = ancestor.ParentElement)
            {
                if (_context.StyleMapCache.TryGetValue(ancestor, out var styleMap) && IsStickyPositioned(styleMap))
                {
                    return ancestor;
                }
            }

            return null;
        }

        // Sticky boxes move what they contain (and its metrics) after its layout: how far they
        // moved the element, unless not known (e.g. waiting for a writing-mode system).
        private bool TryGetStickyShift(IElement element, out float x, out float y)
        {
            x = 0f;
            y = 0f;

            for (var ancestor = element.ParentElement; ancestor is not null; ancestor = ancestor.ParentElement)
            {
                if (_context.StyleMapCache.TryGetValue(ancestor, out var styleMap) && IsStickyPositioned(styleMap))
                {
                    if (!_stickies.TryGetValue(ancestor, out var sticky))
                    {
                        return false;
                    }

                    x += sticky.OffsetX;
                    y += sticky.OffsetY;
                }
            }

            return true;
        }

        private static void MoveRecorded(LayoutCapture capture, float x, float y)
        {
            foreach (var element in capture.RecordOrder.Distinct<IElement>(ReferenceEqualityComparer.Instance))
            {
                if (capture.TryGet(element, out var recorded) && !recorded.IsViewportAnchored)
                {
                    capture.Replace(element, recorded with { BorderBoxX = recorded.BorderBoxX + x, BorderBoxY = recorded.BorderBoxY + y });
                }
            }
        }

        // What a subtree lays out beyond itself: a sticky root (stuck by its parent, as the ones in
        // it are by theirs), content with a negative z-index (painted below the in-flow content of
        // its stacking context), counters (counted through the whole document), and absolutely
        // positioned boxes placed against an ancestor outside of it (which may wait for the height
        // of that one).
        private bool ReachesOutOfItsSubtree(ElementRenderNode root) =>
            IsStickyPositioned(GetOrCreateStyleMap(_context, root.Ref, root.ComputedStyle)) || ReachesOutOfItsSubtree(root, hasContainingBlock: false, hasStackingContext: false);

        private bool ReachesOutOfItsSubtree(IRenderNode node, bool hasContainingBlock, bool hasStackingContext)
        {
            if (node is ElementRenderNode element)
            {
                var styleMap = GetOrCreateStyleMap(_context, element.Ref, element.ComputedStyle);

                if (!hasContainingBlock && string.Equals(GetPosition(styleMap), "absolute", StringComparison.OrdinalIgnoreCase) && DependsOnContainingBlockHeight(styleMap))
                {
                    return true;
                }

                hasContainingBlock |= ActsAsContainingBlock(styleMap, 0f);

                // a box behind the content of a stacking context in it is painted there (see PaintElementBox)
                if ((!hasStackingContext && HasExplicitZIndex(styleMap) && ParseZIndex(styleMap) < 0) ||
                    IsCounting("counter-increment") || IsCounting("counter-reset") || IsCounting("counter-set") ||
                    (element.Ref is IPseudoElement && element.ComputedStyle.GetPropertyValue("content")?.Contains("counter", StringComparison.OrdinalIgnoreCase) == true))
                {
                    return true;
                }

                hasStackingContext |= HasExplicitZIndex(styleMap) || string.Equals(styleMap.GetValueOrDefault("isolation")?.Trim(), "isolate", StringComparison.OrdinalIgnoreCase);

                bool IsCounting(string property) => styleMap.TryGetValue(property, out var value) && !string.IsNullOrWhiteSpace(value) &&
                    !string.Equals(value.Trim(), "none", StringComparison.OrdinalIgnoreCase);
            }

            foreach (var child in node.Children)
            {
                if (ReachesOutOfItsSubtree(child, hasContainingBlock, hasStackingContext))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsPlacedByInsets(Dictionary<string, string> styleMap)
        {
            return IsOutOfFlowPositioned(styleMap) &&
                (IsSet("top") || IsSet("bottom")) && (IsSet("left") || IsSet("right"));

            bool IsSet(string inset) => styleMap.TryGetValue(inset, out var value) && !string.IsNullOrWhiteSpace(value) &&
                !string.Equals(value.Trim(), "auto", StringComparison.OrdinalIgnoreCase);
        }

        // Drops what is known about the elements of the old subtree (pseudo-elements included,
        // which belong to no DOM subtree); its layout starts from the entry of its root again.
        private void Forget(ElementRenderNode root)
        {
            var elements = new HashSet<IElement>(ReferenceEqualityComparer.Instance);
            Collect(root, elements);

            foreach (var element in elements)
            {
                _metrics.Remove(element);
                _pageMetrics.Remove(element);
                _context.StyleMapCache.Remove(element);
                _context.SpecifiedStyles.Remove(element);
                _context.TableStructures.Remove(element);
                _context.BoxSystems.Remove(element);
                _context.ContentSystems.Remove(element);
                _containers.Remove(element);
                _stickies.Remove(element);
                _ranges.Remove(element);
                _pass.Styles.Remove(element);
                _pass.ComputedStyles.Remove(element);
                _pass.PercentageHeights.Remove(element);
                _pass.PlaceholderStyles.Remove(element);
                _pass.EffectScopes.Remove(element);

                // painted in its style now with its root, not again
                object key = element is IPseudoElement pseudo && CssAnimationTracker.GetHost(pseudo) is { } host ? (host, pseudo.PseudoName) : element;
                _effects.Remove(key);
                _repaints.Remove(key);

                // where the root starts and paints is known from outside the subtree
                if (element != root.Ref)
                {
                    _entries.Remove(element);
                    _layers.Remove(element);
                }
            }

            // whether a subtree has percentage heights is known for the ancestors as well
            for (var ancestor = root.Ref.ParentElement; ancestor is not null; ancestor = ancestor.ParentElement)
            {
                _pass.PercentageHeights.Remove(ancestor);
            }

            RemoveKeys(_context.MeasuredHeights, key => elements.Contains(key.Element));
            // a trial holds the layout of its whole subtree, so any change can make one stale
            _context.TrialLayouts.Clear();
            RemoveKeys(_context.GridItemHeights, key => elements.Contains(key.Element));

            static void Collect(IRenderNode node, HashSet<IElement> elements)
            {
                if (node is ElementRenderNode element)
                {
                    elements.Add(element.Ref);
                }

                foreach (var child in node.Children)
                {
                    Collect(child, elements);
                }
            }

            static void RemoveKeys<TKey, TValue>(Dictionary<TKey, TValue> dictionary, Func<TKey, bool> predicate)
                where TKey : notnull
            {
                foreach (var key in dictionary.Keys.Where(predicate).ToList())
                {
                    dictionary.Remove(key);
                }
            }
        }
    }

    /// <summary>
    /// A compound of a selector that matches an element by its siblings or children (with a
    /// structural pseudo-class, or next to a sibling combinator), without its pseudo-classes: what
    /// it matches may be affected by adding or removing a sibling, or a child.
    /// </summary>
    private sealed record StructuralGroup(IReadOnlyList<StructuralCompound> Compounds)
    {
        /// <summary>
        /// Gets the compounds of the document's rules: each one of an element's own structure,
        /// or those related by sibling combinators together; null if one of the former may match
        /// any element.
        /// </summary>
        public static List<StructuralGroup>? Collect(IDocument document) => StructuralCompound.Collect(document);
    }

    private sealed record StructuralCompound(string Selector, string? Tag, IReadOnlyList<string> Classes, IReadOnlyList<string> Ids)
    {
        private static readonly string[] s_structural = [":nth-", ":first-child", ":last-child", ":only-child", ":first-of-type", ":last-of-type", ":only-of-type", ":empty"];

        /// <summary>
        /// Gets the compounds of the document's rules, or null if one of them may match any element.
        /// </summary>
        public static List<StructuralGroup>? Collect(IDocument document)
        {
            var compounds = new List<StructuralGroup>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var sheet in document.StyleSheets.OfType<ICssStyleSheet>())
            {
                if (!Add(sheet.Rules, compounds, seen))
                {
                    return null;
                }
            }

            return compounds;
        }

        private static bool Add(ICssRuleList rules, List<StructuralGroup> compounds, HashSet<string> seen)
        {
            foreach (var rule in rules)
            {
                var added = rule switch
                {
                    ICssStyleRule style => Add(style.SelectorText, compounds, seen) && Add(style.Rules, compounds, seen),
                    ICssGroupingRule group => Add(group.Rules, compounds, seen),
                    ICssImportRule { Sheet: { } sheet } => Add(sheet.Rules, compounds, seen),
                    _ => true,
                };

                if (!added)
                {
                    return false;
                }
            }

            return true;
        }

        private static bool Add(string? selectorText, List<StructuralGroup> compounds, HashSet<string> seen)
        {
            if (string.IsNullOrEmpty(selectorText) || (!selectorText.Contains('+') && !selectorText.Contains('~') && !s_structural.Any(selectorText.Contains)))
            {
                return true;
            }

            foreach (var complex in Split(selectorText, ","))
            {
                var parts = SplitCompounds(complex);
                var chain = new List<StructuralCompound>();
                var chainIsUniversal = true;

                for (var index = 0; index < parts.Count; index++)
                {
                    var (compound, combinatorBefore) = parts[index];
                    var continuesChain = index + 1 < parts.Count && parts[index + 1].CombinatorBefore is '+' or '~';
                    var isInChain = combinatorBefore is '+' or '~' || continuesChain;
                    var selector = StripPseudo(compound);
                    var isUniversal = selector.Length == 0 || selector == "*";

                    if (isInChain)
                    {
                        chain.Add(Parse(isUniversal ? "*" : selector));
                        chainIsUniversal &= isUniversal;

                        if (!continuesChain)
                        {
                            // siblings any element may be are no structure of a parent's own
                            if (chainIsUniversal)
                            {
                                return false;
                            }

                            if (seen.Add(string.Join(" ~ ", chain.Select(item => item.Selector))))
                            {
                                compounds.Add(new StructuralGroup(chain.ToArray()));
                            }

                            chain.Clear();
                            chainIsUniversal = true;
                        }
                    }
                    else if (s_structural.Any(compound.Contains))
                    {
                        if (isUniversal)
                        {
                            return false;
                        }

                        if (seen.Add(selector))
                        {
                            compounds.Add(new StructuralGroup([Parse(selector)]));
                        }
                    }
                }
            }

            return true;
        }

        // the compounds with the combinator before each, split outside of parentheses, brackets and strings
        private static List<(string Compound, char CombinatorBefore)> SplitCompounds(string complex)
        {
            var parts = new List<(string, char)>();
            var depth = 0;
            var quote = '\0';
            var current = new System.Text.StringBuilder();
            var combinator = '\0';
            var pending = '\0';

            foreach (var c in complex.Trim())
            {
                if (quote != '\0')
                {
                    quote = c == quote ? '\0' : quote;
                }
                else if (c is '"' or '\'')
                {
                    quote = c;
                }
                else if (c is '(' or '[')
                {
                    depth++;
                }
                else if (c is ')' or ']')
                {
                    depth--;
                }
                else if (depth == 0 && (c is '>' or '+' or '~' || char.IsWhiteSpace(c)))
                {
                    if (current.Length > 0)
                    {
                        parts.Add((current.ToString(), combinator));
                        current.Clear();
                        pending = ' ';
                    }

                    if (c is '>' or '+' or '~')
                    {
                        pending = c;
                    }

                    continue;
                }

                if (current.Length == 0)
                {
                    combinator = pending;
                    pending = '\0';
                }

                current.Append(c);
            }

            if (current.Length > 0)
            {
                parts.Add((current.ToString(), combinator));
            }

            return parts;
        }

        private static IEnumerable<string> Split(string text, string separator)
        {
            var depth = 0;
            var start = 0;

            for (var index = 0; index < text.Length; index++)
            {
                var c = text[index];
                depth += c is '(' or '[' ? 1 : c is ')' or ']' ? -1 : 0;

                if (depth == 0 && string.CompareOrdinal(text, index, separator, 0, separator.Length) == 0)
                {
                    yield return text[start..index];
                    start = index + separator.Length;
                }
            }

            yield return text[start..];
        }

        // the compound without its pseudo-classes and pseudo-elements, which matches at least what it does
        internal static string StripPseudo(string compound)
        {
            var result = new System.Text.StringBuilder();
            var depth = 0;
            var inPseudo = false;

            for (var index = 0; index < compound.Length; index++)
            {
                var c = compound[index];

                if (c == '\\' && index + 1 < compound.Length)
                {
                    if (!inPseudo)
                    {
                        result.Append(c).Append(compound[index + 1]);
                    }

                    index++;
                    continue;
                }

                if (depth == 0 && c == ':')
                {
                    inPseudo = true;
                    continue;
                }

                if (inPseudo)
                {
                    if (c == '(')
                    {
                        depth++;
                    }
                    else if (c == ')')
                    {
                        depth--;
                    }
                    else if (depth == 0 && c is '.' or '#' or '[')
                    {
                        inPseudo = false;
                        result.Append(c);
                    }

                    continue;
                }

                result.Append(c);
            }

            return result.ToString().Trim();
        }

        private static StructuralCompound Parse(string selector)
        {
            // escaped or namespaced names are matched as they are, without looking for them first
            if (selector.Contains('\\') || selector.Contains('|'))
            {
                return new StructuralCompound(selector, null, [], []);
            }

            var classes = new List<string>();
            var ids = new List<string>();
            string? tag = null;
            var index = 0;

            while (index < selector.Length && (char.IsLetterOrDigit(selector[index]) || selector[index] is '-' or '_'))
            {
                index++;
            }

            if (index > 0)
            {
                tag = selector[..index];
            }

            while (index < selector.Length)
            {
                var c = selector[index];

                if (c == '[')
                {
                    // the value of an attribute selector may hold anything
                    index = selector.IndexOf(']', index) is >= 0 and var end ? end + 1 : selector.Length;
                    continue;
                }

                if (c is '.' or '#')
                {
                    var start = ++index;

                    while (index < selector.Length && (char.IsLetterOrDigit(selector[index]) || selector[index] is '-' or '_'))
                    {
                        index++;
                    }

                    (c == '.' ? classes : ids).Add(selector[start..index]);
                    continue;
                }

                index++;
            }

            return new StructuralCompound(selector, tag, classes, ids);
        }
    }

    /// <summary>
    /// What the selectors relating an element to others than its descendants (with a sibling
    /// combinator or <c>:has()</c>) refer to: changing anything else of an element only changes
    /// the style of its own subtree.
    /// </summary>
    private sealed class SiblingSelectors
    {
        private readonly HashSet<string> _tokens = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<AttributeSelector>> _attributes = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Gets if a selector with <c>:has()</c> exists, which may depend on anything.</summary>
        public bool HasRelational { get; private set; }

        /// <summary>Gets the compound selectors with <c>:has()</c> (without pseudo-elements), whose matches a change may flip.</summary>
        public List<string> RelationalCompounds { get; } = [];

        /// <summary>Gets if such a selector has a pseudo-class depending on an attribute (e.g. <c>:checked</c>).</summary>
        public bool RefersToAttributeState { get; private set; }

        public bool Refers(string token) => _tokens.Contains(token);

        /// <summary>
        /// Gets if the attribute selectors on the attribute match both values or neither, with
        /// and without case (HTML compares the values of some attributes, e.g. type, without).
        /// </summary>
        public bool MatchesAlike(string name, string? before, string? after) =>
            !_attributes.TryGetValue(name, out var selectors) || selectors.All(selector =>
                selector.Matches(before, selector.IgnoresCase) == selector.Matches(after, selector.IgnoresCase) &&
                selector.Matches(before, ignoreCase: true) == selector.Matches(after, ignoreCase: true));

        // the compounds of a selector list, split at the combinators outside of any parentheses,
        // brackets or strings; a pseudo-element is left out (it is matched by its originating element)
        internal static IEnumerable<string> SplitCompounds(string selector)
        {
            var depth = 0;
            var quote = '\0';
            var start = 0;

            for (var index = 0; index <= selector.Length; index++)
            {
                var c = index < selector.Length ? selector[index] : ',';

                if (quote != '\0')
                {
                    quote = c == quote ? '\0' : quote;
                }
                else if (c is '"' or '\'')
                {
                    quote = c;
                }
                else if (c is '(' or '[')
                {
                    depth++;
                }
                else if (c is ')' or ']')
                {
                    depth--;
                }
                else if (depth == 0 && (c is ',' or '>' or '+' or '~' || char.IsWhiteSpace(c)))
                {
                    if (Compound(selector[start..index]) is { Length: > 0 } compound)
                    {
                        yield return compound;
                    }

                    start = index + 1;
                }
            }

            static string Compound(string text)
            {
                var pseudoElement = text.IndexOf("::", StringComparison.Ordinal);
                var compound = (pseudoElement >= 0 ? text[..pseudoElement] : text).Trim();
                return compound.Length == 0 && pseudoElement >= 0 ? "*" : compound;
            }
        }

        public static SiblingSelectors Create(IDocument document)
        {
            var selectors = new SiblingSelectors();

            foreach (var sheet in document.StyleSheets.OfType<ICssStyleSheet>())
            {
                selectors.Add(sheet.Rules);
            }

            return selectors;
        }

        private void Add(ICssRuleList rules)
        {
            foreach (var rule in rules)
            {
                switch (rule)
                {
                    case ICssStyleRule style:
                        Add(style);
                        Add(style.Rules);
                        break;
                    case ICssGroupingRule group:
                        Add(group.Rules);
                        break;
                    case ICssImportRule { Sheet: { } sheet }:
                        Add(sheet.Rules);
                        break;
                }
            }
        }

        // What a selector tells, kept with it: the selectors of all rules are looked at for every
        // layout of a document, and serializing them (e.g. tens of thousands on GitHub) was a large
        // part of what a layout allocated. A rule given another selector text gets another selector.
        private static readonly ConditionalWeakTable<ISelector, SelectorKind> s_selectorKinds = new();

        /// <param name="Text">The selector, if it has <c>:has()</c> or sibling combinators, else null.</param>
        /// <param name="States">The compounds with a pseudo-class of an element's state (e.g. <c>:hover</c>), if any.</param>
        private sealed record SelectorKind(string? Text, List<StateCompound>? States = null);

        // the compounds of each pseudo-class of state, by a key an element needs to match them
        private readonly Dictionary<string, StateCompoundIndex> _states = new(StringComparer.Ordinal);

        /// <summary>
        /// Gets what a change of the given state (a pseudo-class like hover or focus) of the element
        /// does: nothing, if no selector refers to it for an element like this one; else the styles of
        /// the element and its descendants may change (confined), or those of other elements too, e.g.
        /// with <c>:has(:hover)</c>. The siblings that are styled with it, e.g. by <c>:hover + .tip</c>,
        /// are added to the given list (with if their descendants may be, too); without a list they
        /// are other elements.
        /// </summary>
        public StateEffect GetStateEffect(IElement element, string pseudoClass, List<(IElement Element, bool ReachesDescendants)>? siblings = null)
        {
            var effect = StateEffect.None;

            if (_states.TryGetValue(pseudoClass, out var index))
            {
                foreach (var compound in index.GetCandidates(element))
                {
                    if (compound.Matches(element))
                    {
                        if (compound.Siblings is { } target)
                        {
                            var distance = 0;

                            for (var sibling = element.NextElementSibling; sibling is not null && (target.Distance == 0 || distance < target.Distance); sibling = sibling.NextElementSibling)
                            {
                                distance++;

                                if ((target.Distance != 0 && distance != target.Distance) || !target.Compound.Matches(sibling))
                                {
                                    continue;
                                }

                                if (siblings is null)
                                {
                                    return StateEffect.Unconfined;
                                }

                                siblings.Add((sibling, target.Compound.ReachesDescendants));
                            }

                            continue;
                        }

                        if (!compound.IsConfined)
                        {
                            // e.g. `summary:has(a:hover)`, and hovering a link outside of a summary
                            if (compound.Ancestor is { } ancestor && !HasAncestor(element, ancestor))
                            {
                                continue;
                            }

                            return StateEffect.Unconfined;
                        }

                        effect = compound.ReachesDescendants || effect == StateEffect.Confined ? StateEffect.Confined : StateEffect.Self;
                    }
                }
            }

            return effect;
        }

        private static bool HasAncestor(IElement element, StateCompound compound)
        {
            for (var ancestor = element.ParentElement; ancestor is not null; ancestor = ancestor.ParentElement)
            {
                if (compound.Matches(ancestor))
                {
                    return true;
                }
            }

            return false;
        }

        private void Add(ICssStyleRule rule)
        {
            var kind = rule.Selector is { } selector
                ? s_selectorKinds.GetValue(selector, _ => Classify(rule.SelectorText, rule))
                : Classify(rule.SelectorText, rule);

            if (kind.Text is { } text)
            {
                Add(text);
            }

            if (kind.States is { } states)
            {
                foreach (var state in states)
                {
                    if (!_states.TryGetValue(state.PseudoClass, out var index))
                    {
                        _states[state.PseudoClass] = index = new StateCompoundIndex();
                    }

                    index.Add(state);
                }
            }
        }

        private static SelectorKind Classify(string? selector, ICssStyleRule rule)
        {
            if (string.IsNullOrEmpty(selector))
            {
                return new SelectorKind(null);
            }

            // a '+' in an argument (e.g. :nth-child(2n+1)) is taken for a combinator, which only costs a full layout
            var isRelevant = selector.Contains(":has(", StringComparison.OrdinalIgnoreCase) || selector.Contains('+') || selector.Contains('~');
            return new SelectorKind(isRelevant ? selector : null, StateCompound.Find(selector, rule));
        }

        private void Add(string selector)
        {
            var hasRelational = selector.Contains(":has(", StringComparison.OrdinalIgnoreCase);

            HasRelational |= hasRelational;

            if (hasRelational)
            {
                foreach (var compound in SplitCompounds(selector).Where(compound => compound.Contains(":has(", StringComparison.OrdinalIgnoreCase)))
                {
                    if (!RelationalCompounds.Contains(compound))
                    {
                        RelationalCompounds.Add(compound);
                    }
                }
            }

            foreach (Match match in s_attributeSelectors.Matches(selector))
            {
                var name = match.Groups[1].Value;
                var expected = match.Groups[3].Success ? match.Groups[3].Value : match.Groups[4].Success ? match.Groups[4].Value : match.Groups[5].Value;

                if (!_attributes.TryGetValue(name, out var list))
                {
                    _attributes[name] = list = [];
                }

                list.Add(new AttributeSelector(match.Groups[2].Value, expected, match.Groups[6].Value is "i" or "I"));
            }

            foreach (Match match in s_selectorTokens.Matches(selector))
            {
                var token = match.Value.Replace("\\", string.Empty);
                _tokens.Add(token);
                RefersToAttributeState |= token[0] == ':' && s_attributeStatePseudoClasses.Contains(token);
            }
        }
    }

    /// <summary>What a change of an element's state does to the styles (see <see cref="SiblingSelectors.GetStateEffect"/>).</summary>
    internal enum StateEffect
    {
        // no selector refers to the state for the element
        None,
        // only the style of the element itself may change
        Self,
        // the styles of the element and its descendants may change
        Confined,
        // the styles of other elements may change, too
        Unconfined,
    }

    /// <summary>
    /// The compounds of a pseudo-class of state by one of the keys an element needs to match them:
    /// an id, else a class, else a tag name, else an attribute; those of none are candidates for all.
    /// </summary>
    private sealed class StateCompoundIndex
    {
        private readonly Dictionary<string, List<StateCompound>> _ids = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<StateCompound>> _classes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<StateCompound>> _tags = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<StateCompound>> _attributes = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<StateCompound> _others = [];

        public void Add(StateCompound compound)
        {
            var (map, key) = compound.GetKey();

            if (key is null)
            {
                _others.Add(compound);
                return;
            }

            var keyed = map switch { 0 => _ids, 1 => _classes, 2 => _tags, _ => _attributes };

            if (!keyed.TryGetValue(key, out var list))
            {
                keyed[key] = list = [];
            }

            list.Add(compound);
        }

        public IEnumerable<StateCompound> GetCandidates(IElement element)
        {
            if (element.Id is { Length: > 0 } id && _ids.TryGetValue(id, out var byId))
            {
                foreach (var compound in byId)
                {
                    yield return compound;
                }
            }

            if (_classes.Count > 0 && element.HasAttribute("class"))
            {
                var classes = element.ClassList;

                for (var i = 0; i < classes.Length; i++)
                {
                    if (classes[i] is { } name && _classes.TryGetValue(name, out var byClass))
                    {
                        foreach (var compound in byClass)
                        {
                            yield return compound;
                        }
                    }
                }
            }

            if (_tags.TryGetValue(element.LocalName, out var byTag))
            {
                foreach (var compound in byTag)
                {
                    yield return compound;
                }
            }

            if (_attributes.Count > 0)
            {
                foreach (var attribute in element.Attributes)
                {
                    if (_attributes.TryGetValue(attribute.Name, out var byAttribute))
                    {
                        foreach (var compound in byAttribute)
                        {
                            yield return compound;
                        }
                    }
                }
            }

            foreach (var compound in _others)
            {
                yield return compound;
            }
        }
    }

    /// <summary>
    /// A compound selector with a pseudo-class of an element's state, e.g. the <c>.card:hover</c> of
    /// <c>.card:hover .title</c>, by what an element needs to have to match it (any element may if it
    /// has none of these). It is confined if only the element and its descendants are styled by it.
    /// </summary>
    private sealed class StateCompound
    {
        // the pseudo-classes of state that change without the DOM changing
        private static readonly string[] s_pseudoClasses =
        [
            "hover", "active", "focus", "focus-visible", "focus-within", "checked", "indeterminate",
            "placeholder-shown", "valid", "invalid", "user-valid", "user-invalid", "autofill", "default",
        ];

        /// <summary>Gets if the text (the name of a pseudo-class, or a selector) mentions a state that changes without the DOM.</summary>
        internal static bool MentionsState(string text) => text.Length > 0 && s_pseudoClasses.Any(name => text == name || text.Contains(":" + name, StringComparison.OrdinalIgnoreCase));

        private static readonly string[] s_legacyPseudoElements = [":before", ":after", ":first-line", ":first-letter"];

        // the text of the compound, the selector up to it (if more), and that without the state (see Matches)
        private string? _text;
        private string? _matchText;
        private ISelector? _selector;
        private bool _isParsed;

        private StateCompound(string pseudoClass, bool isConfined)
        {
            PseudoClass = pseudoClass;
            IsConfined = isConfined;
        }

        public string PseudoClass { get; }

        public bool IsConfined { get; }

        /// <summary>
        /// Gets the siblings following the element in the state that are styled with it (they or
        /// what is in them), if it is not confined just for that: those matching the compound, at
        /// the distance given (e.g. 1 for <c>:hover + .tip</c>), or at any if that is 0.
        /// </summary>
        public (StateCompound Compound, int Distance)? Siblings { get; private set; }

        /// <summary>Gets if the compound with the state is the subject of the selector (the element styled).</summary>
        public bool IsSubject { get; private set; }

        /// <summary>The rule of the selector, whose declarations tell what the descendants may inherit.</summary>
        private ICssStyleRule? Rule { get; set; }

        /// <summary>
        /// Gets if the descendants of a matching element may be styled differently with the state,
        /// whatever the element's own style: they are the subject, or they may inherit a custom
        /// property the rule declares (which no style map has). The pseudo-elements of the element,
        /// e.g. by <c>:hover::before</c>, are its children. What else they inherit is only looked
        /// at in the children when it changed (see TryRepaint), as far as a style map has it.
        /// </summary>
        public bool ReachesDescendants => !IsSubject || Rule is null || HasPseudoElement || Rule.Style.Any(static property =>
            property.Name.StartsWith("--", StringComparison.Ordinal) || property.Name is "all" ||
            (property.CanBeInherited && !LayoutSnapshot.IsComparedInChildren(property.Name)));

        public string Source { get; private set; } = string.Empty;

        /// <summary>
        /// Gets the compound with the <c>:has()</c> the compound is in, if any, whose match is an
        /// ancestor of the element in the state (see Analyze).
        /// </summary>
        public StateCompound? Ancestor { get; private set; }

        // if the compound styles a pseudo-element of the element in the state
        private bool HasPseudoElement => _text is { } text &&
            (text.Contains("::", StringComparison.Ordinal) || s_legacyPseudoElements.Any(name => text.Contains(name, StringComparison.OrdinalIgnoreCase)));

        private string? Tag { get; set; }

        private List<string> Ids { get; } = [];

        private List<string> Classes { get; } = [];

        private List<string> Attributes { get; } = [];

        /// <summary>Gets one key an element needs to match (0: id, 1: class, 2: tag, 3: attribute), if any.</summary>
        public (int Map, string? Key) GetKey() =>
            Ids.Count > 0 ? (0, Ids[0]) : Classes.Count > 0 ? (1, Classes[0]) : Tag is not null ? (2, Tag) : Attributes.Count > 0 ? (3, Attributes[0]) : (0, null);

        public bool Matches(IElement element)
        {
            if (Tag is not null && !string.Equals(Tag, element.LocalName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            foreach (var id in Ids)
            {
                if (!string.Equals(element.Id, id, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            foreach (var name in Classes)
            {
                if (!element.ClassList.Contains(name))
                {
                    return false;
                }
            }

            foreach (var name in Attributes)
            {
                if (!element.HasAttribute(name))
                {
                    return false;
                }
            }

            // the keys are only what every match has: what else the compound asks for, e.g. in
            // `:where(.link):hover`, is matched by the selector without the state
            if (!_isParsed)
            {
                _isParsed = true;
                _selector = ParseWithoutState(element);
            }

            return _selector is null || _selector.Match(element, element);
        }

        // the compound's selector without its pseudo-class of state (null if that isn't the same
        // to match in either state, or there is nothing else to match)
        private ISelector? ParseWithoutState(IElement element)
        {
            if ((_matchText ?? _text) is not { } text)
            {
                return null;
            }

            var rest = new StringBuilder();
            var depth = 0;

            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];

                if (c == '\\' && i + 1 < text.Length)
                {
                    rest.Append(c).Append(text[++i]);
                    continue;
                }

                if (c is '(' or '[')
                {
                    depth++;
                }
                else if (c is ')' or ']')
                {
                    depth--;
                }
                else if (depth == 0 && c == ':' && (i == 0 || text[i - 1] != ':') && (i + 1 == text.Length || text[i + 1] != ':') &&
                    string.Compare(text, i + 1, PseudoClass, 0, PseudoClass.Length, StringComparison.OrdinalIgnoreCase) == 0 &&
                    (i + 1 + PseudoClass.Length == text.Length || !IsNameCharacter(text[i + 1 + PseudoClass.Length])))
                {
                    i += PseudoClass.Length;
                    continue;
                }

                rest.Append(c);
            }

            var selector = rest.ToString().Trim();

            // the state in an argument (e.g. `:not(:hover)`) matches differently, a pseudo-element
            // is no element to match
            if (selector.Length == 0 || selector.Contains(":" + PseudoClass, StringComparison.OrdinalIgnoreCase) ||
                selector.Contains("::", StringComparison.Ordinal) || s_legacyPseudoElements.Any(name => selector.Contains(name, StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }

            try
            {
                return element.Owner?.Context.GetService<AngleSharp.Css.Parser.ICssSelectorParser>()?.ParseSelector(selector);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>The compounds of the selector (list) with a pseudo-class of state, if any.</summary>
        public static List<StateCompound>? Find(string selector, ICssStyleRule rule)
        {
            if (selector.IndexOf(':') < 0)
            {
                return null;
            }

            List<StateCompound>? result = null;

            foreach (var pseudoClass in s_pseudoClasses)
            {
                if (selector.IndexOf(pseudoClass, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    Analyze(selector, pseudoClass, default, null, isRelational: false, isOuterSubject: true, ref result);
                }
            }

            foreach (var compound in result ?? [])
            {
                compound.Source = selector;
                compound.Rule = rule;

                if (compound.Siblings is { Compound: var sibling })
                {
                    sibling.Rule = rule;
                }
            }

            return result;
        }

        /// <summary>
        /// Finds the compounds of the selector list with the pseudo-class. An element in that state
        /// only styles itself and its descendants, unless a sibling combinator follows the compound
        /// with it (the compound being the subject of an argument of <c>:is()</c>, the combinator after
        /// that), or it is in the argument of <c>:has()</c>, which styles an ancestor or a sibling.
        /// </summary>
        /// <param name="list">The selector list, e.g. the arguments of <c>:is()</c>.</param>
        /// <param name="pseudoClass">The pseudo-class.</param>
        /// <param name="following">The combinator following the compound around the list, if any, with the siblings it leads to.</param>
        /// <param name="around">The compound around the list, whose keys the subjects of the list have, too.</param>
        /// <param name="isRelational">If the list is in the argument of <c>:has()</c>.</param>
        /// <param name="result">The compounds found.</param>
        /// <param name="isOuterSubject">If the compound around the list is the subject of the selector.</param>
        private static void Analyze(string list, string pseudoClass, (char Combinator, (StateCompound, int)? Siblings) following, string? around, bool isRelational, bool isOuterSubject, ref List<StateCompound>? result)
        {
            foreach (var complex in SplitTopLevel(list))
            {
                var compounds = SplitComplex(complex.Trim());

                for (var i = 0; i < compounds.Count; i++)
                {
                    var (text, combinator) = compounds[i];
                    var isSubject = i == compounds.Count - 1;
                    var next = isSubject ? following : (Combinator: combinator, Siblings: combinator is '+' or '~' && !isRelational ? FindSiblings(i) : null);
                    var isConfined = !isRelational && next.Combinator is not '+' and not '~';

                    if (HasOwnPseudoClass(text, pseudoClass))
                    {
                        var compound = Create(pseudoClass, text, isConfined);
                        compound.IsSubject = isSubject && isOuterSubject;
                        compound.Siblings = isRelational ? null : next.Siblings;

                        // the element has to match what is before it, too (`.menu li:hover a`), unless
                        // that is relative to the element of a `:has()`
                        if (!isRelational && i > 0)
                        {
                            compound._matchText = string.Concat(compounds.Take(i).Select(part => part.Text + (part.Combinator == ' ' ? " " : $" {part.Combinator} "))) + text;
                        }

                        if (isSubject && around is not null)
                        {
                            compound.AddKeys(around);
                        }

                        (result ??= []).Add(compound);
                    }

                    foreach (var (name, arguments) in GetFunctions(text))
                    {
                        if (arguments.IndexOf(pseudoClass, StringComparison.OrdinalIgnoreCase) < 0)
                        {
                            continue;
                        }

                        // what a state changes is the same for :not() (a match turns into a mismatch): the
                        // compounds in the state of an argument with combinators (e.g. `.a:not(.b .c:active)`),
                        // which are of the element itself or of what is around it, as in :is()
                        if (name is "is" or "where" or "matches" or "-webkit-any" ||
                            name is "not" && !arguments.Contains(":has(", StringComparison.OrdinalIgnoreCase) &&
                            SplitTopLevel(arguments).Any(argument => SplitComplex(argument.Trim()).Count > 1))
                        {
                            Analyze(arguments, pseudoClass, next, isSubject && around is not null ? around + " " + text : text, isRelational, isSubject && isOuterSubject, ref result);
                        }
                        else if (name is "has")
                        {
                            var first = result?.Count ?? 0;
                            Analyze(arguments, pseudoClass, default, null, isRelational: true, isOuterSubject: false, ref result);

                            // an element in the state below the compound only styles one of its
                            // ancestors anew, unless the argument refers to a sibling (e.g. `:has(+ a)`,
                            // serialized as `:has(:scope+a)`)
                            if (result is not null && !SplitTopLevel(arguments).Any(argument => SplitComplex(argument.Trim()).Any(part => part.Combinator is '+' or '~')))
                            {
                                var outer = Create(pseudoClass, text, isConfined: true);

                                for (var j = first; j < result.Count; j++)
                                {
                                    result[j].Ancestor ??= outer;
                                }
                            }
                        }
                        else
                        {
                            // e.g. :not(:hover): the element itself, by the keys of the compound only
                            var compound = Create(pseudoClass, text, isConfined);
                            compound.IsSubject = isSubject && isOuterSubject;
                            compound.Siblings = isRelational ? null : next.Siblings;

                            if (isSubject && around is not null)
                            {
                                compound.AddKeys(around);
                            }

                            // an argument with combinators (or `:has()`) may refer to the state of another element
                            if (name is not "not" || arguments.Contains(":has(", StringComparison.OrdinalIgnoreCase) ||
                                SplitTopLevel(arguments).Any(argument => SplitComplex(argument.Trim()).Count > 1))
                            {
                                compound = new StateCompound(pseudoClass, isConfined: false);
                            }

                            (result ??= []).Add(compound);
                        }
                    }
                }

                // where the sibling combinators from the compound on lead to, e.g. to the second
                // sibling for `:hover + .a + .b i`; what follows then is in there
                (StateCompound, int)? FindSiblings(int index)
                {
                    var distance = 0;
                    var isAnywhere = false;

                    for (; compounds[index].Combinator is '+' or '~' && index + 1 < compounds.Count; index++)
                    {
                        distance++;
                        isAnywhere |= compounds[index].Combinator == '~';
                    }

                    if (index == compounds.Count - 1 && following.Combinator is '+' or '~')
                    {
                        return following.Siblings is var (outer, outerDistance) ? (outer, isAnywhere || outerDistance == 0 ? 0 : distance + outerDistance) : null;
                    }

                    var target = Create(pseudoClass, compounds[index].Text, isConfined: true);
                    target.IsSubject = index == compounds.Count - 1 && isOuterSubject;
                    return (target, isAnywhere ? 0 : distance);
                }
            }
        }

        // if the compound has the pseudo-class itself, not in an argument of another one
        private static bool HasOwnPseudoClass(string compound, string pseudoClass)
        {
            var depth = 0;

            for (var i = 0; i < compound.Length; i++)
            {
                var c = compound[i];

                if (c == '\\')
                {
                    i++;
                }
                else if (c is '(' or '[')
                {
                    depth++;
                }
                else if (c is ')' or ']')
                {
                    depth--;
                }
                else if (depth == 0 && c == ':' && (i == 0 || compound[i - 1] != ':') &&
                    string.Compare(compound, i + 1, pseudoClass, 0, pseudoClass.Length, StringComparison.OrdinalIgnoreCase) == 0 &&
                    (i + 1 + pseudoClass.Length == compound.Length || !IsNameCharacter(compound[i + 1 + pseudoClass.Length])))
                {
                    return true;
                }
            }

            return false;
        }

        // the functional pseudo-classes of the compound with their arguments, e.g. ("is", ".a, .b")
        internal static IEnumerable<(string Name, string Arguments)> GetFunctions(string compound)
        {
            for (var i = 0; i < compound.Length; i++)
            {
                var c = compound[i];

                if (c == '\\')
                {
                    i++;
                }
                else if (c == '[')
                {
                    while (i + 1 < compound.Length && compound[i + 1] != ']')
                    {
                        i++;
                    }
                }
                else if (c == ':' && i + 1 < compound.Length && compound[i + 1] != ':')
                {
                    var start = i + 1;
                    var end = start;

                    while (end < compound.Length && IsNameCharacter(compound[end]) && compound[end] != '(')
                    {
                        end++;
                    }

                    if (end < compound.Length && compound[end] == '(')
                    {
                        var depth = 0;
                        var close = end;

                        for (; close < compound.Length; close++)
                        {
                            if (compound[close] == '(')
                            {
                                depth++;
                            }
                            else if (compound[close] == ')' && --depth == 0)
                            {
                                break;
                            }
                        }

                        yield return (compound[start..end].ToLowerInvariant(), compound[(end + 1)..Math.Min(close, compound.Length)]);
                        i = close;
                    }
                }
            }
        }

        private void AddKeys(string compound)
        {
            var keys = Create(PseudoClass, compound, IsConfined);
            Tag ??= keys.Tag;
            Ids.AddRange(keys.Ids);
            Classes.AddRange(keys.Classes);
            Attributes.AddRange(keys.Attributes);
        }

        // the selectors of a list (split at the commas outside of any parentheses, brackets or strings)
        internal static List<string> SplitTopLevel(string selector)
        {
            var parts = new List<string>();
            var depth = 0;
            var quote = '\0';
            var start = 0;

            for (var i = 0; i < selector.Length; i++)
            {
                var c = selector[i];

                if (c == '\\')
                {
                    i++;
                }
                else if (quote != '\0')
                {
                    quote = c == quote ? '\0' : quote;
                }
                else if (c is '"' or '\'')
                {
                    quote = c;
                }
                else if (c is '(' or '[')
                {
                    depth++;
                }
                else if (c is ')' or ']')
                {
                    depth--;
                }
                else if (c == ',' && depth == 0)
                {
                    parts.Add(selector[start..i]);
                    start = i + 1;
                }
            }

            parts.Add(selector[start..]);
            return parts;
        }

        // the compounds of a complex selector with the combinator following each ('\0' for the subject)
        internal static List<(string Text, char Combinator)> SplitComplex(string complex)
        {
            var compounds = new List<(string, char)>();
            var current = new StringBuilder();
            var depth = 0;
            var quote = '\0';
            var combinator = '\0';

            for (var i = 0; i < complex.Length; i++)
            {
                var c = complex[i];

                if (depth == 0 && quote == '\0' && (char.IsWhiteSpace(c) || c is '>' or '+' or '~'))
                {
                    combinator = c is '>' or '+' or '~' ? c : combinator == '\0' ? ' ' : combinator;
                    continue;
                }

                if (combinator != '\0' && current.Length > 0)
                {
                    compounds.Add((current.ToString(), combinator));
                    current.Clear();
                }

                combinator = '\0';
                current.Append(c);

                if (c == '\\' && i + 1 < complex.Length)
                {
                    current.Append(complex[++i]);
                }
                else if (quote != '\0')
                {
                    quote = c == quote ? '\0' : quote;
                }
                else if (c is '"' or '\'')
                {
                    quote = c;
                }
                else if (c is '(' or '[')
                {
                    depth++;
                }
                else if (c is ')' or ']')
                {
                    depth--;
                }
            }

            if (current.Length > 0)
            {
                compounds.Add((current.ToString(), '\0'));
            }

            return compounds;
        }

        private static bool IsNameCharacter(char c) => char.IsLetterOrDigit(c) || c is '-' or '_' or '(' || c > 127;

        // what an element needs to match the compound, from what is outside of any parentheses
        private static StateCompound Create(string pseudoClass, string compound, bool isConfined)
        {
            var result = new StateCompound(pseudoClass, isConfined) { _text = compound };
            var depth = 0;

            for (var i = 0; i < compound.Length; i++)
            {
                var c = compound[i];

                if (c == '(')
                {
                    depth++;
                }
                else if (c == ')')
                {
                    depth--;
                }
                else if (depth > 0)
                {
                    continue;
                }
                else if (c is '.' or '#' or '[')
                {
                    var name = ReadName(compound, i + 1, out var end);

                    // a name escaped by a code point is left out: an element without it might match
                    if (name is not null)
                    {
                        (c == '.' ? result.Classes : c == '#' ? result.Ids : result.Attributes).Add(name);
                    }

                    i = end - 1;

                    if (c == '[')
                    {
                        // skip to the end of the attribute selector
                        while (i + 1 < compound.Length && compound[i + 1] != ']')
                        {
                            i++;
                        }
                    }
                }
                else if (i == 0 && char.IsLetter(c))
                {
                    var name = ReadName(compound, 0, out var end);

                    if (name is not null && end < compound.Length && compound[end] == '|')
                    {
                        name = null;
                    }

                    result.Tag = name;
                    i = end - 1;
                }
                else if (c == ':')
                {
                    // the name of a pseudo-class, or a pseudo-element, is no key
                    while (i + 1 < compound.Length && (IsNameCharacter(compound[i + 1]) || compound[i + 1] == ':') && compound[i + 1] != '(')
                    {
                        i++;
                    }
                }
            }

            // what the one selector of `:is(a .link)` asks of its subject, the element has, too
            foreach (var (name, arguments) in GetFunctions(compound))
            {
                if (name is "is" or "where" or "matches" or "-webkit-any" && SplitTopLevel(arguments) is [var single] &&
                    SplitComplex(single.Trim()) is { Count: > 0 } parts)
                {
                    var keys = Create(pseudoClass, parts[^1].Text, isConfined);
                    result.Tag ??= keys.Tag;
                    result.Ids.AddRange(keys.Ids);
                    result.Classes.AddRange(keys.Classes);
                    result.Attributes.AddRange(keys.Attributes);
                }
            }

            return result;
        }

        private static string? ReadName(string text, int start, out int end)
        {
            var name = new StringBuilder();
            var isExact = true;
            end = start;

            while (end < text.Length)
            {
                var c = text[end];

                if (c == '\\' && end + 1 < text.Length)
                {
                    isExact &= !Uri.IsHexDigit(text[end + 1]);
                    name.Append(text[end + 1]);
                    end += 2;
                }
                else if (char.IsLetterOrDigit(c) || c is '-' or '_' || c > 127)
                {
                    name.Append(c);
                    end++;
                }
                else
                {
                    break;
                }
            }

            return isExact && name.Length > 0 ? name.ToString() : null;
        }
    }

    /// <summary>An attribute selector (e.g. <c>[class*="ltag"]</c>), evaluated against a value of the attribute.</summary>
    private sealed record AttributeSelector(string Operator, string Value, bool IgnoresCase)
    {
        public bool Matches(string? actual, bool ignoreCase)
        {
            if (actual is null)
            {
                return false;
            }

            var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

            return Operator switch
            {
                "" => true,
                "=" => string.Equals(actual, Value, comparison),
                "~=" => Value.Length > 0 && !Value.Any(char.IsWhiteSpace) &&
                    actual.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Any(word => string.Equals(word, Value, comparison)),
                "|=" => string.Equals(actual, Value, comparison) || actual.StartsWith(Value + "-", comparison),
                "^=" => Value.Length > 0 && actual.StartsWith(Value, comparison),
                "$=" => Value.Length > 0 && actual.EndsWith(Value, comparison),
                "*=" => Value.Length > 0 && actual.Contains(Value, comparison),
                _ => true,
            };
        }
    }
}

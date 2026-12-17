namespace AngleSharp.Renderer;

using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;

using AngleSharp.Css.Dom;
using AngleSharp.Css.RenderTree;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Renderer.Rendering;

/// <summary>
/// Flow layout of a block container's children and the inline formatting context (line boxes).
/// </summary>
/// <remarks>
/// A block container's children are split into runs: block-level children are stacked by
/// <see cref="LayoutNode"/>, while each maximal run of inline-level content (text, inline
/// elements, inline-blocks, replaced elements, <c>&lt;br&gt;</c>) is flattened into a list of
/// <see cref="InlinePiece"/>s and broken into line boxes by <see cref="LayoutInlineFormattingContext"/>.
/// Whitespace collapsing, break opportunities and baselines are resolved across element
/// boundaries, so nested inline styles keep their own font, color and decorations.
/// </remarks>
public sealed partial class HtmlRenderer
{
    /// <summary>
    /// Lays out the in-flow children of a block container (or of the page itself), merging every
    /// run of inline-level siblings into shared line boxes.
    /// </summary>
    private static void LayoutFlowChildren(
        IReadOnlyList<IRenderNode> children,
        float contentX,
        float contentY,
        float contentWidth,
        ref float cursorY,
        ref MarginStrut previousBlockMarginBottom,
        ref bool suppressNextBlockTopMargin,
        FloatArea floats,
        ref bool textIndentConsumed,
        RenderTextStyle textStyle,
        LayoutContext context,
        DisplayList displayList,
        float maxY,
        float containingHeight,
        float positionedContainingX,
        float positionedContainingY,
        float positionedContainingWidth,
        float positionedContainingHeight,
        List<(int StartIndex, int Count)> negativeZIndexRanges)
    {
        var run = new List<IRenderNode>();
        var runHasInlineContent = false;
        var paintOrder = new PaintOrder();

        void FlushRun(ref float cursorY, ref MarginStrut previousBlockMarginBottom, ref bool suppressNextBlockTopMargin, FloatArea floats, ref bool textIndentConsumed)
        {
            if (run.Count == 0)
            {
                return;
            }

            var outerColumnParagraph = BeginColumnParagraph(run[0]);

            if (run.All(static node => node is TextRenderNode) && !floats.HasFloatsBelow(cursorY))
            {
                // A run of bare text keeps the dedicated paragraph path, which also implements
                // `text-overflow: ellipsis` and `-webkit-line-clamp`. Adjacent text nodes (e.g.
                // "Picture ", "4", " of 4" inserted by a script) are one paragraph, laid out
                // from the first of them (see GetTextRunData).
                HashSet<IText>? covered = null;

                foreach (var textNode in run.Cast<TextRenderNode>())
                {
                    if (covered?.Contains(textNode.Ref) == true)
                    {
                        continue;
                    }

                    if (textNode.Ref.NextSibling is IText or IComment)
                    {
                        covered ??= [];
                        AddFollowingTextRun(textNode.Ref, covered);
                    }

                    LayoutTextNode(textNode.Ref, contentX, contentWidth, ref cursorY, ref previousBlockMarginBottom, ref suppressNextBlockTopMargin, floats, ref textIndentConsumed, textStyle, context, displayList, maxY, asTextRun: true);
                }
            }
            else
            {
                LayoutInlineFormattingContext(
                    run,
                    contentX,
                    contentWidth,
                    ref cursorY,
                    ref previousBlockMarginBottom,
                    ref suppressNextBlockTopMargin,
                    floats,
                    ref textIndentConsumed,
                    textStyle,
                    context,
                    displayList,
                    maxY,
                    containingHeight,
                    positionedContainingX,
                    positionedContainingY,
                    positionedContainingWidth,
                    positionedContainingHeight,
                    negativeZIndexRanges,
                    paintOrder);
            }

            EndColumnParagraph(outerColumnParagraph);
            run.Clear();
            runHasInlineContent = false;
        }

        for (var index = 0; index < children.Count; index++)
        {
            var child = children[index];
            var classification = ClassifyFlowChild(child, context);

            if (classification == FlowChildKind.Ignored)
            {
                continue;
            }

            if (classification == FlowChildKind.Inline)
            {
                run.Add(child);
                runHasInlineContent = true;
                continue;
            }

            // An absolutely positioned child does not interrupt a line in progress; it is laid out
            // at the static position of the line it appears in. Neither does a float, which is
            // placed on the line it appears in if it fits there (CSS 2.1 §9.5.1).
            if ((classification == FlowChildKind.OutOfFlow || (classification == FlowChildKind.Block && IsFloatedNode(child, context))) &&
                runHasInlineContent && (classification == FlowChildKind.OutOfFlow || HasVisibleInlineContent(run)))
            {
                run.Add(child);
                continue;
            }

            FlushRun(ref cursorY, ref previousBlockMarginBottom, ref suppressNextBlockTopMargin, floats, ref textIndentConsumed);

            var blockTextIndentConsumed = false;
            var childRangeStart = displayList.Commands.Count;
            var childTop = cursorY;

            LayoutNode(
                node: child,
                containingX: contentX,
                containingY: contentY,
                containingWidth: contentWidth,
                cursorY: ref cursorY,
                previousBlockMarginBottom: ref previousBlockMarginBottom,
                suppressNextBlockTopMargin: ref suppressNextBlockTopMargin,
                floats: floats,
                textIndentConsumed: ref blockTextIndentConsumed,
                textStyle: textStyle,
                context: context,
                displayList: displayList,
                maxY: maxY,
                containingHeight: containingHeight,
                positionedContainingX: positionedContainingX,
                positionedContainingY: positionedContainingY,
                positionedContainingWidth: positionedContainingWidth,
                positionedContainingHeight: positionedContainingHeight);

            RecordColumnBreakCandidate(cursorY);
            RecordColumnBlockBreaks(child, childTop, cursorY);

            if (IsNegativeZIndexChild(child, context) && !IsStickyElement(child, context))
            {
                negativeZIndexRanges.Add((childRangeStart, displayList.Commands.Count - childRangeStart));
            }

            paintOrder.Track(child, displayList, childRangeStart, context, isBlockFlow: true);

            // `text-indent` only applies to the first formatted line of the container.
            if (classification == FlowChildKind.Block)
            {
                textIndentConsumed = true;
            }

            // Content below the viewport is not laid out, unless a `bottom`-sticky box further
            // down could still be pulled up into view.
            if (cursorY > maxY && !ContainsBottomStickyBox(children.Skip(index + 1), context))
            {
                if (index < children.Count - 1)
                {
                    NoteCutOff(maxY);
                }

                paintOrder.Apply(displayList);
                RecordPaintLayer(paintOrder, children, displayList);
                return;
            }
        }

        FlushRun(ref cursorY, ref previousBlockMarginBottom, ref suppressNextBlockTopMargin, floats, ref textIndentConsumed);
        paintOrder.Apply(displayList);
        RecordPaintLayer(paintOrder, children, displayList);
    }

    /// <summary>
    /// Notes where the not rendered children of a flow would paint once shown: among the
    /// children moved to the end (by z-index, then document order), else after the flow.
    /// </summary>
    private static void RecordPaintLayer(PaintOrder paintOrder, IEnumerable<IRenderNode> children, DisplayList displayList)
    {
        if (s_layoutCapture.Value is not { Layers: { } layers } capture || displayList.Commands.Count == 0)
        {
            return;
        }

        PaintLayer? layer = null;

        foreach (var child in children)
        {
            if (child is not ElementRenderNode element)
            {
                continue;
            }

            if (!GeneratesBoxes(element))
            {
                layers[element.Ref] = Get();
            }

            // where a child added to the body later on would paint, too
            if (capture.PageLayer is null && element.Ref is not IPseudoElement && element.Ref.ParentElement is null)
            {
                capture.PageLayer = Get();
            }
            else if (capture.BodyLayer is null && element.Parent is ElementRenderNode { Ref: IHtmlBodyElement })
            {
                capture.BodyLayer = Get();
            }
        }

        PaintLayer Get() => layer ??= new PaintLayer([.. paintOrder.Applied], displayList.Commands[^1]);
    }

    private enum FlowChildKind
    {
        Ignored,
        Inline,
        Block,
        OutOfFlow,
    }

    private static FlowChildKind ClassifyFlowChild(IRenderNode child, LayoutContext context)
    {
        if (child is TextRenderNode)
        {
            return FlowChildKind.Inline;
        }

        if (child is not ElementRenderNode element)
        {
            return FlowChildKind.Ignored;
        }

        if (!GeneratesBoxes(element))
        {
            return FlowChildKind.Ignored;
        }

        var styleMap = GetOrCreateStyleMap(context, element.Ref, element.ComputedStyle);

        if (IsOutOfFlowPositioned(styleMap))
        {
            return FlowChildKind.OutOfFlow;
        }

        return IsInlineLevelElement(element, styleMap) ? FlowChildKind.Inline : FlowChildKind.Block;
    }

    private static bool IsFloated(Dictionary<string, string> styleMap) => GetFloat(styleMap) is "left" or "right";

    private static bool IsFloatedNode(IRenderNode node, LayoutContext context) =>
        node is ElementRenderNode element && IsFloated(GetOrCreateStyleMap(context, element.Ref, element.ComputedStyle));

    // Inline content that makes a line: more than collapsible white space.
    private static bool HasVisibleInlineContent(List<IRenderNode> run) =>
        run.Exists(static node => node is not TextRenderNode text || !string.IsNullOrWhiteSpace(text.Ref.Data));

    /// <summary>
    /// Whether an element participates in an inline formatting context: <c>display: inline</c>
    /// (including the unstyled semantic inline tags), the atomic inline displays, and the
    /// replaced elements, which are inline unless explicitly made block-level.
    /// </summary>
    private static bool IsInlineLevelElement(ElementRenderNode element, Dictionary<string, string> styleMap)
    {
        if (string.Equals(element.Ref.LocalName, "br", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (IsAtomicInlineDisplay(element.ComputedStyle))
        {
            return true;
        }

        if (IsReplacedElement(element.Ref))
        {
            var display = GetDisplay(styleMap)?.Trim().ToLowerInvariant();
            return string.IsNullOrEmpty(display) || display is "inline" or "inline-block";
        }

        return !ShouldRenderAsBlock(element.ComputedStyle);
    }

    /// <summary>
    /// <c>inline-block</c>, <c>inline-flex</c>, <c>inline-grid</c> and <c>inline-table</c>: boxes
    /// that sit on a line as one unbreakable unit but lay out their own contents as a block.
    /// </summary>
    private static bool IsAtomicInlineDisplay(ICssStyleDeclaration computedStyle)
    {
        var display = computedStyle.GetDisplay()?.Trim();
        return string.Equals(display, "inline-block", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(display, "inline-flex", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(display, "inline-grid", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(display, "inline-table", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAtomicInlineElement(ElementRenderNode element, Dictionary<string, string> styleMap) =>
        IsAtomicInlineDisplay(element.ComputedStyle) ||
        ResolveFormControlKind(element) != FormControlKind.None ||
        (IsReplacedElement(element.Ref) && IsInlineLevelElement(element, styleMap));

    private enum InlinePieceKind
    {
        Text,
        Space,
        Atomic,
        BoxStart,
        BoxEnd,
        ForcedBreak,
        OutOfFlow,
        BlockInInline,
    }

    /// <summary>
    /// An inline (non-atomic) element's box, shared by every piece it contains. Its decorations
    /// are painted per line fragment, the way <c>box-decoration-break: slice</c> does.
    /// </summary>
    private sealed class InlineBox
    {
        public required ElementRenderNode Node { get; init; }

        public required BoxStyle Box { get; init; }

        public required RenderTextStyle TextStyle { get; init; }

        public required InlineBox? Parent { get; init; }

        public float MarginLeft { get; init; }

        public float MarginRight { get; init; }

        public bool IsDecorated { get; init; }

        /// <summary>Whether its end edge is at the left on the current line, its start edge at the right.</summary>
        public bool EdgesReversed { get; set; }

        public float FragmentLeft { get; set; }

        public float FragmentRight { get; set; }

        public bool HasFragment { get; set; }

        public bool StartsOnLine { get; set; }

        public bool EndsOnLine { get; set; }

        public float BoundsLeft { get; set; } = float.MaxValue;

        public float BoundsTop { get; set; } = float.MaxValue;

        public float BoundsRight { get; set; } = float.MinValue;

        public float BoundsBottom { get; set; } = float.MinValue;

        /// <summary>Its border box on each line it is on (CSSOM View: its client rects).</summary>
        public List<RenderRect>? LineFragments { get; set; }

        /// <summary>How far its baseline is below that of its parent (`vertical-align`).</summary>
        public float BaselineShift { get; init; }

        /// <summary>`top` or `bottom`: placed at that edge of the line once its height is known.</summary>
        public string? LineEdge { get; init; }

        /// <summary>Its `position: relative` offset and those of the boxes around it.</summary>
        public float RelativeX { get; init; }

        /// <inheritdoc cref="RelativeX"/>
        public float RelativeY { get; init; }

        public float InsetLeft { get; init; } = float.NaN;

        public float InsetRight { get; init; } = float.NaN;

        public float InsetTop { get; init; } = float.NaN;

        public float InsetBottom { get; init; } = float.NaN;

        public bool IsOnLine { get; set; }

        public bool IsBrokenImage { get; init; }

        /// <summary>`background-clip: text`: the background shows only through the glyphs of the box's content.</summary>
        public bool ClipsBackgroundToText { get; init; }

        /// <summary>Positioned, itself or by a box around it: painted above what else is on the line.</summary>
        public bool IsPositioned { get; init; }

        /// <summary>What a box at a line edge and all within it need of the line, around its baseline.</summary>
        public float EdgeAbove { get; set; }

        /// <inheritdoc cref="EdgeAbove"/>
        public float EdgeBelow { get; set; }

        public float EdgeBaselineY { get; set; }
    }

    private sealed class InlinePiece
    {
        public InlinePieceKind Kind { get; init; }

        public string Text { get; init; } = string.Empty;

        // set again for the first line, which ::first-line styles
        public RenderTextStyle Style { get; set; }

        /// <summary>Identifies pieces that share one resolved text style, so they can be painted as one run.</summary>
        public int StyleId { get; init; }

        public float Width { get; set; }

        /// <summary>A soft wrap opportunity directly after this piece.</summary>
        public bool BreakAfter { get; set; }

        /// <summary>A collapsible space, dropped at the start and end of a line.</summary>
        public bool Collapsible { get; init; }

        /// <summary>Set once a piece was produced by splitting an overlong word, so it is never split again.</summary>
        public bool IsSplitResult { get; init; }

        /// <summary>The innermost inline box containing this piece, or the box itself for BoxStart/BoxEnd.</summary>
        public InlineBox? Box { get; init; }

        public ElementRenderNode? Element { get; init; }

        public AtomicInlineMeasurement Atomic { get; init; }

        public float X { get; set; }

        public bool Trimmed { get; set; }

        /// <summary>
        /// Gets if this out-of-flow piece is a float, which is placed beside the line it is on.
        /// </summary>
        public bool IsFloat { get; init; }

        /// <summary>
        /// Gets or sets if the float of this piece has its place already.
        /// </summary>
        public bool IsFloatPlaced { get; set; }

        /// <summary>
        /// The bidi formatting characters a BoxStart/BoxEnd stands for (from `unicode-bidi`), or
        /// <see langword="null"/> when the box does not affect the bidi ordering.
        /// </summary>
        public string? BidiControl { get; init; }

        /// <summary>
        /// The width of the hyphen painted when a line breaks at the soft hyphen after this
        /// piece, or 0 when no soft hyphen follows.
        /// </summary>
        public float HyphenWidth { get; init; }

        /// <summary>A preserved tab: a space piece whose width reaches the next tab stop.</summary>
        public bool IsTab { get; init; }

        /// <summary>The text node this piece is from, when a harness wants to know for selecting it.</summary>
        public IText? Source { get; init; }

        /// <summary>Where in <see cref="Source"/> this piece starts.</summary>
        public int SourceStart { get; init; }

        public InlinePiece WithText(string text, float width, RenderTextStyle? style = null, int textOffset = 0) => new()
        {
            Source = Source,
            SourceStart = Source is not null && textOffset > 0 ? TextSourceMap.Align(Source.Data, SourceStart, Text.AsSpan(0, textOffset), default) : SourceStart,
            Kind = Kind,
            Text = text,
            Style = style ?? Style,
            StyleId = StyleId,
            Width = width,
            BreakAfter = BreakAfter,
            Collapsible = Collapsible,
            IsSplitResult = IsSplitResult,
            Box = Box,
            Element = Element,
            Atomic = Atomic,
            Trimmed = Trimmed,
            BidiControl = BidiControl,
            HyphenWidth = HyphenWidth,
            IsTab = IsTab,
        };

        public bool CountsAsContent => Kind is InlinePieceKind.Text or InlinePieceKind.Atomic ||
                                       (Kind is InlinePieceKind.Space && !Collapsible) ||
                                       (Kind is InlinePieceKind.BoxStart or InlinePieceKind.BoxEnd && Box is { IsDecorated: true });
    }

    /// <summary>
    /// The outer size of an atomic inline, measured by a trial layout. <see cref="BorderBoxOffsetY"/>
    /// is where the border box starts below the top of the margin box, and <see cref="Baseline"/>
    /// is the distance from the top of the margin box to the baseline that aligns with the line.
    /// </summary>
    private readonly record struct AtomicInlineMeasurement(
        float BorderBoxWidth,
        float BorderBoxHeight,
        float MarginLeft,
        float MarginRight,
        float BorderBoxOffsetY,
        float MarginBottom,
        float Baseline,
        string VerticalAlign,
        float RaisedBy = 0f)
    {
        public float OuterWidth => MarginLeft + BorderBoxWidth + MarginRight;

        public float OuterHeight => BorderBoxOffsetY + BorderBoxHeight + MarginBottom;
    }

    /// <summary>
    /// Flattens an inline subtree into pieces, collapsing whitespace across element boundaries.
    /// </summary>
    private sealed class InlineContentCollector
    {
        private readonly LayoutContext _context;
        private readonly float _containingWidth;
        private readonly Dictionary<object, int> _styleIds = new(ReferenceEqualityComparer.Instance);
        private bool _previousWasCollapsibleSpace = true;
        private bool _previousEndsWord;

        public InlineContentCollector(LayoutContext context, float containingWidth)
        {
            _context = context;
            _containingWidth = containingWidth;
        }

        public List<InlinePiece> Pieces { get; } = [];

        public List<InlineBox> Boxes { get; } = [];

        public int GetStyleId(object owner)
        {
            if (!_styleIds.TryGetValue(owner, out var id))
            {
                id = _styleIds.Count + 1;
                _styleIds[owner] = id;
            }

            return id;
        }

        public void Collect(IRenderNode node, RenderTextStyle style, int styleId, InlineBox? parentBox)
        {
            switch (node)
            {
                case TextRenderNode textNode:
                    CollectText(textNode.Ref.Data, style, styleId, parentBox, _context.RecordsTextFragments ? textNode.Ref : null);
                    break;
                case ElementRenderNode element:
                    CollectElement(element, style, parentBox);
                    break;
            }
        }

        private void CollectElement(ElementRenderNode element, RenderTextStyle parentStyle, InlineBox? parentBox)
        {
            // a deep subtree is left out once the stack runs low (see LayoutNode)
            if (!GeneratesBoxes(element) || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
            {
                return;
            }

            if (string.Equals(element.Ref.LocalName, "br", StringComparison.OrdinalIgnoreCase))
            {
                Pieces.Add(new InlinePiece { Kind = InlinePieceKind.ForcedBreak, Style = parentStyle, Box = parentBox });
                _previousWasCollapsibleSpace = true;
                _previousEndsWord = false;
                return;
            }

            var styleMap = GetOrCreateStyleMap(_context, element.Ref, element.ComputedStyle);

            if (IsOutOfFlowPositioned(styleMap))
            {
                Pieces.Add(new InlinePiece { Kind = InlinePieceKind.OutOfFlow, Style = parentStyle, Box = parentBox, Element = element });
                return;
            }

            // a float takes no room on the line, it is placed beside it (see PlaceLineFloats)
            if (IsFloated(styleMap))
            {
                Pieces.Add(new InlinePiece { Kind = InlinePieceKind.OutOfFlow, IsFloat = true, Style = parentStyle, Box = parentBox, Element = element });
                return;
            }

            if (!IsInlineLevelElement(element, styleMap))
            {
                Pieces.Add(new InlinePiece { Kind = InlinePieceKind.BlockInInline, Style = parentStyle, Box = parentBox, Element = element });
                _previousWasCollapsibleSpace = true;
                _previousEndsWord = false;
                return;
            }

            // a broken image is its alternative text, next to an icon
            if (ResolveBrokenImageText(element, styleMap) is { } brokenImageText)
            {
                var brokenStyle = ResolveTextStyle(styleMap, parentStyle, _context);
                var brokenBox = new InlineBox
                {
                    Node = element,
                    Box = ResolveBoxStyle(styleMap, element.Ref),
                    TextStyle = brokenStyle,
                    Parent = parentBox,
                    IsBrokenImage = true,
                    RelativeX = parentBox?.RelativeX ?? 0f,
                    RelativeY = parentBox?.RelativeY ?? 0f,
                    IsPositioned = parentBox?.IsPositioned ?? false,
                };
                Boxes.Add(brokenBox);
                Pieces.Add(new InlinePiece { Kind = InlinePieceKind.BoxStart, Style = brokenStyle, StyleId = GetStyleId(element), Box = brokenBox, Width = BrokenImageIconSize });
                CollectText(brokenImageText, brokenStyle, GetStyleId(element), brokenBox);
                Pieces.Add(new InlinePiece { Kind = InlinePieceKind.BoxEnd, Style = brokenStyle, StyleId = GetStyleId(element), Box = brokenBox });
                return;
            }

            if (IsAtomicInlineElement(element, styleMap))
            {
                var measurement = MeasureAtomicInline(element, _containingWidth, parentStyle, _context);
                var canWrap = !IsNoWrapWhiteSpace(parentStyle.WhiteSpace);

                // Atomic inlines are break opportunities on both sides.
                if (canWrap && Pieces.Count > 0)
                {
                    Pieces[^1].BreakAfter = true;
                }

                Pieces.Add(new InlinePiece
                {
                    Kind = InlinePieceKind.Atomic,
                    Style = parentStyle,
                    Box = parentBox,
                    Element = element,
                    Atomic = measurement,
                    Width = measurement.OuterWidth,
                    BreakAfter = canWrap,
                });
                _previousWasCollapsibleSpace = false;
                _previousEndsWord = false;
                return;
            }

            var style = ResolveTextStyle(styleMap, parentStyle, _context);
            var styleId = GetStyleId(element);
            var children = OrderChildrenForPainting(element.Children, _context);

            if (string.Equals(GetDisplay(styleMap)?.Trim(), "contents", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var child in children)
                {
                    Collect(child, style, styleId, parentBox);
                }

                return;
            }

            var box = ResolveBoxStyle(styleMap, element.Ref);
            var marginLeft = ParseLength(styleMap, "margin-left", _containingWidth, 0f, allowAuto: true);
            var marginRight = ParseLength(styleMap, "margin-right", _containingWidth, 0f, allowAuto: true);
            var (relativeX, relativeY) = ResolveInlineRelativeOffset(styleMap, _containingWidth);
            var inlineLeft = ParseLength(styleMap, "left", _containingWidth, float.NaN, allowAuto: true);
            var inlineRight = ParseLength(styleMap, "right", _containingWidth, float.NaN, allowAuto: true);
            var inlineTop = IsPercentageValue(styleMap.GetValueOrDefault("top")) ? float.NaN : ParseLength(styleMap, "top", 0f, float.NaN, allowAuto: true);
            var inlineBottom = IsPercentageValue(styleMap.GetValueOrDefault("bottom")) ? float.NaN : ParseLength(styleMap, "bottom", 0f, float.NaN, allowAuto: true);
            var inlineBox = new InlineBox
            {
                Node = element,
                Box = box,
                TextStyle = style,
                Parent = parentBox,
                MarginLeft = float.IsNaN(marginLeft) ? 0f : marginLeft,
                MarginRight = float.IsNaN(marginRight) ? 0f : marginRight,
                IsDecorated = HasInlineDecorations(box),
                ClipsBackgroundToText = HasTextBackgroundClip(box, styleMap),
                BaselineShift = ResolveInlineBaselineShift(styleMap, style, parentStyle, _context, out var lineEdge),
                LineEdge = lineEdge,
                RelativeX = (parentBox?.RelativeX ?? 0f) + relativeX,
                RelativeY = (parentBox?.RelativeY ?? 0f) + relativeY,
                InsetLeft = float.IsNaN(inlineLeft) ? float.IsNaN(inlineRight) ? 0f : -inlineRight : inlineLeft,
                InsetRight = float.IsNaN(inlineRight) ? float.IsNaN(inlineLeft) ? 0f : -inlineLeft : inlineRight,
                InsetTop = float.IsNaN(inlineTop) ? float.IsNaN(inlineBottom) ? 0f : -inlineBottom : inlineTop,
                InsetBottom = float.IsNaN(inlineBottom) ? float.IsNaN(inlineTop) ? 0f : -inlineTop : inlineBottom,
                IsPositioned = (parentBox?.IsPositioned ?? false) || string.Equals(GetPosition(styleMap), "relative", StringComparison.OrdinalIgnoreCase),
            };

            // The first fragment of a box has its start edge: the right one of a right-to-left box.
            var leftEdgeWidth = inlineBox.MarginLeft + box.BorderWidth.Left + box.Padding.Left;
            var rightEdgeWidth = box.Padding.Right + box.BorderWidth.Right + inlineBox.MarginRight;
            var isRightToLeftBox = style.Direction == TextDirection.Rtl;

            Boxes.Add(inlineBox);
            var (bidiStart, bidiEnd) = GetBidiControls(styleMap, style.Direction);
            Pieces.Add(new InlinePiece
            {
                Kind = InlinePieceKind.BoxStart,
                Style = style,
                StyleId = styleId,
                Box = inlineBox,
                Width = isRightToLeftBox ? rightEdgeWidth : leftEdgeWidth,
                BidiControl = bidiStart,
            });

            foreach (var child in children)
            {
                Collect(child, style, styleId, inlineBox);
            }

            Pieces.Add(new InlinePiece
            {
                Kind = InlinePieceKind.BoxEnd,
                Style = style,
                StyleId = styleId,
                Box = inlineBox,
                Width = isRightToLeftBox ? leftEdgeWidth : rightEdgeWidth,
                BidiControl = bidiEnd,
            });
        }

        private void CollectText(string data, RenderTextStyle style, int styleId, InlineBox? box, IText? source = null)
        {
            var sourcePosition = 0;

            // the source of a piece, which the next piece goes on from
            int NextSource(string pieceText)
            {
                var start = sourcePosition;

                if (source is not null)
                {
                    sourcePosition = TextSourceMap.Align(source.Data, start, pieceText, default);
                }

                return start;
            }

            if (data.Length == 0)
            {
                return;
            }

            var whiteSpace = style.WhiteSpace;
            var collapse = whiteSpace is WhiteSpaceMode.Normal or WhiteSpaceMode.Nowrap or WhiteSpaceMode.PreLine;
            var preserveNewlines = whiteSpace is WhiteSpaceMode.Pre or WhiteSpaceMode.PreWrap or WhiteSpaceMode.PreLine or WhiteSpaceMode.BreakSpaces;
            var canWrap = !IsNoWrapWhiteSpace(whiteSpace);
            var breakAll = style.WordBreak == WordBreakMode.BreakAll && canWrap;
            var text = ApplyTextTransform(data.Replace("\r\n", "\n").Replace('\r', '\n'), style.TextTransform, _previousEndsWord);
            var word = new StringBuilder();
            var column = 0f;

            void FlushWord()
            {
                if (word.Length == 0)
                {
                    return;
                }

                var value = word.ToString();
                word.Clear();

                // Soft hyphens are break opportunities between syllables (unless `hyphens: none`)
                // and are never painted themselves.
                if (canWrap && !breakAll && style.Hyphens != HyphensMode.None && value.Contains(SoftHyphen))
                {
                    var syllables = value.Split(SoftHyphen, StringSplitOptions.RemoveEmptyEntries);
                    var hyphenWidth = MeasureTextWidth(_context, HyphenText, style);

                    for (var index = 0; index < syllables.Length; index++)
                    {
                        var isLast = index == syllables.Length - 1;
                        Pieces.Add(new InlinePiece
                        {
                            Kind = InlinePieceKind.Text,
                            Text = syllables[index],
                            Source = source,
                            SourceStart = NextSource(syllables[index]),
                            Style = style,
                            StyleId = styleId,
                            Box = box,
                            Width = MeasureTextWidth(_context, syllables[index], style),
                            BreakAfter = !isLast,
                            HyphenWidth = isLast ? 0f : hyphenWidth,
                        });
                    }

                    return;
                }

                value = StripSoftHyphens(value);

                if (value.Length == 0)
                {
                    return;
                }

                if (breakAll)
                {
                    foreach (var rune in value.EnumerateRunes())
                    {
                        var piece = rune.ToString();
                        Pieces.Add(new InlinePiece { Kind = InlinePieceKind.Text, Text = piece, Source = source, SourceStart = NextSource(piece), Style = style, StyleId = styleId, Box = box, Width = MeasureTextWidth(_context, piece, style), BreakAfter = true });
                    }

                    return;
                }

                Pieces.Add(new InlinePiece { Kind = InlinePieceKind.Text, Text = value, Source = source, SourceStart = NextSource(value), Style = style, StyleId = styleId, Box = box, Width = MeasureTextWidth(_context, value, style) });
            }

            void AddSpace(string value, bool collapsible, float? tabWidth = null)
            {
                FlushWord();
                Pieces.Add(new InlinePiece
                {
                    Kind = InlinePieceKind.Space,
                    Text = value,
                    Source = source,
                    SourceStart = NextSource(value),
                    Style = style,
                    StyleId = styleId,
                    Box = box,
                    Width = tabWidth ?? MeasureTextWidth(_context, value, style) + (style.WordSpacing * value.Length),
                    BreakAfter = canWrap,
                    Collapsible = collapsible,
                    IsTab = tabWidth.HasValue,
                });
            }

            foreach (var c in text)
            {
                if (c == '\n' && preserveNewlines)
                {
                    FlushWord();
                    NextSource("\n");
                    Pieces.Add(new InlinePiece { Kind = InlinePieceKind.ForcedBreak, Style = style, StyleId = styleId, Box = box });
                    _previousWasCollapsibleSpace = true;
                    _previousEndsWord = false;
                    column = 0;
                    continue;
                }

                if (char.IsWhiteSpace(c) && c != ' ')
                {
                    _previousEndsWord = false;

                    if (collapse)
                    {
                        if (!_previousWasCollapsibleSpace)
                        {
                            AddSpace(" ", collapsible: true);
                            _previousWasCollapsibleSpace = true;
                        }

                        continue;
                    }

                    // Preserved white space: a tab advances to the next tab stop (`tab-size`),
                    // counted in space advances from the start of the text.
                    if (c == '\t')
                    {
                        var spaceWidth = MeasureTextWidth(_context, " ", style) + style.WordSpacing;
                        var stop = ResolveTabStopWidth(_context, style);
                        var position = column * spaceWidth;
                        var tabWidth = stop > 0f ? ((MathF.Floor((position + 0.001f) / stop) + 1f) * stop) - position : 0f;
                        AddSpace(" ", collapsible: false, tabWidth);
                        column += spaceWidth > 0f ? tabWidth / spaceWidth : 0f;
                    }
                    else
                    {
                        AddSpace(" ", collapsible: false);
                        column++;
                    }

                    _previousWasCollapsibleSpace = false;
                    continue;
                }

                word.Append(c);
                column++;
                _previousWasCollapsibleSpace = false;
                _previousEndsWord = true;
            }

            FlushWord();
        }
    }

    /// <summary>
    /// Lays out a run of inline-level content as line boxes, starting at <paramref name="cursorY"/>.
    /// </summary>
    private static void LayoutInlineFormattingContext(
        IReadOnlyList<IRenderNode> nodes,
        float contentX,
        float contentWidth,
        ref float cursorY,
        ref MarginStrut previousBlockMarginBottom,
        ref bool suppressNextBlockTopMargin,
        FloatArea floats,
        ref bool textIndentConsumed,
        RenderTextStyle textStyle,
        LayoutContext context,
        DisplayList displayList,
        float maxY,
        float containingHeight,
        float positionedContainingX,
        float positionedContainingY,
        float positionedContainingWidth,
        float positionedContainingHeight,
        List<(int StartIndex, int Count)> negativeZIndexRanges,
        PaintOrder? sharedPaintOrder = null)
    {
        var collector = new InlineContentCollector(context, contentWidth);
        var rootStyleId = collector.GetStyleId(nodes);
        var paintOrder = sharedPaintOrder ?? new PaintOrder();

        foreach (var node in nodes)
        {
            collector.Collect(node, textStyle, rootStyleId, parentBox: null);
        }

        var pieces = collector.Pieces;
        // the bottom margin of the block before is still to come: the first line box (or a float
        // or a block before it) is below it
        var pendingBlockMargin = previousBlockMarginBottom;

        if (pieces.Count == 0)
        {
            return;
        }

        ApplySpaceKerning(pieces, context);
        ApplyShapingContext(pieces, context);

        var lineStartIndex = 0;
        var emittedAnyLine = false;
        var lineTop = cursorY;
        var lineCount = 0;
        var deferredFloats = new List<InlinePiece>();

        // A float is placed at the top of the line it is on, if it fits beside what is before it
        // there (which then moves aside for a left float), else at the top of the next line.
        bool PlaceLineFloats(int start, int end, float available)
        {
            var used = 0f;

            for (var index = start; index < end; index++)
            {
                var piece = pieces[index];

                if (piece.IsFloat)
                {
                    if (piece.IsFloatPlaced)
                    {
                        continue;
                    }

                    piece.IsFloatPlaced = true;

                    if (used <= 0f || used + MeasureFloatWidth(piece) <= available + 0.01f)
                    {
                        PlaceFloat(piece);
                        return true;
                    }

                    deferredFloats.Add(piece);
                }
                else if (piece.Kind != InlinePieceKind.OutOfFlow && !piece.Trimmed)
                {
                    used += piece.Width;
                }
            }

            return false;
        }

        float MeasureFloatWidth(InlinePiece piece)
        {
            var (bandLeft, bandRight) = floats.GetBand(lineTop, textStyle.FontSize * textStyle.LineHeightMultiplier, contentX, contentX + contentWidth);
            var outer = ComputeOuterIntrinsicWidths(piece.Element!, piece.Style, contentWidth, context);
            return Math.Min(Math.Max(outer.Min, bandRight - bandLeft), outer.Max);
        }

        void PlaceFloat(InlinePiece piece)
        {
            var floatCursorY = lineTop + pendingBlockMargin;
            var floatPreviousMarginBottom = MarginStrut.Zero;
            var floatSuppressTopMargin = false;
            var floatTextIndentConsumed = false;
            var rangeStart = displayList.Commands.Count;

            LayoutNode(
                node: piece.Element!,
                containingX: contentX,
                containingY: floatCursorY,
                containingWidth: contentWidth,
                cursorY: ref floatCursorY,
                previousBlockMarginBottom: ref floatPreviousMarginBottom,
                suppressNextBlockTopMargin: ref floatSuppressTopMargin,
                floats: floats,
                textIndentConsumed: ref floatTextIndentConsumed,
                textStyle: piece.Style,
                context: context,
                displayList: displayList,
                maxY: maxY,
                containingHeight: containingHeight,
                positionedContainingX: positionedContainingX,
                positionedContainingY: positionedContainingY,
                positionedContainingWidth: positionedContainingWidth,
                positionedContainingHeight: positionedContainingHeight);

            paintOrder.Track(piece.Element!, displayList, rangeStart, context);
        }

        while (lineStartIndex < pieces.Count)
        {
            // Each line box is shortened by the floats beside it.
            var (lineLeft, lineRight) = floats.GetBand(lineTop, textStyle.FontSize * textStyle.LineHeightMultiplier, contentX, contentX + contentWidth);
            var lineAvailable = Math.Max(0f, lineRight - lineLeft);
            var indent = !textIndentConsumed ? textStyle.TextIndent + textStyle.MarkerIndent : 0f;
            var available = Math.Max(0f, lineAvailable - indent);

            // A line whose first unbreakable unit does not fit beside the floats moves down to
            // where one of them ends, until it fits or no float is left beside it (CSS 2.1 §9.5).
            if (lineAvailable < contentWidth && pieces[lineStartIndex].Kind != InlinePieceKind.BlockInInline)
            {
                var firstUnitWidth = MeasureFirstLineUnit(pieces, lineStartIndex);

                while (firstUnitWidth > available + 0.01f && lineAvailable < contentWidth && floats.NextBottomBelow(lineTop) is var nextBottom && !float.IsNaN(nextBottom))
                {
                    lineTop = nextBottom;
                    (lineLeft, lineRight) = floats.GetBand(lineTop, textStyle.FontSize * textStyle.LineHeightMultiplier, contentX, contentX + contentWidth);
                    lineAvailable = Math.Max(0f, lineRight - lineLeft);
                    available = Math.Max(0f, lineAvailable - indent);
                }
            }

            // A block-level box nested in inline content gets a line of its own.
            if (pieces[lineStartIndex].Kind == InlinePieceKind.BlockInInline)
            {
                var piece = pieces[lineStartIndex];
                var blockCursorY = lineTop;
                var blockPreviousMarginBottom = pendingBlockMargin;
                var blockSuppressTopMargin = false;
                var blockTextIndentConsumed = false;

                LayoutNode(
                    node: piece.Element!,
                    containingX: contentX,
                    containingY: lineTop,
                    containingWidth: contentWidth,
                    cursorY: ref blockCursorY,
                    previousBlockMarginBottom: ref blockPreviousMarginBottom,
                    suppressNextBlockTopMargin: ref blockSuppressTopMargin,
                    floats: floats,
                    textIndentConsumed: ref blockTextIndentConsumed,
                    textStyle: piece.Style,
                    context: context,
                    displayList: displayList,
                    maxY: maxY,
                    containingHeight: containingHeight,
                    positionedContainingX: positionedContainingX,
                    positionedContainingY: positionedContainingY,
                    positionedContainingWidth: positionedContainingWidth,
                    positionedContainingHeight: positionedContainingHeight);

                lineTop = blockCursorY;
                // its bottom margin is still to come, and collapses with the next one
                pendingBlockMargin = blockPreviousMarginBottom;
                lineStartIndex++;
                emittedAnyLine = true;
                textIndentConsumed = true;
                continue;
            }

            var lineEnd = BuildLine(pieces, lineStartIndex, available, context, out var forcedBreak);

            // a float placed beside the line takes some of its room: it is built again
            if (PlaceLineFloats(lineStartIndex, lineEnd, available))
            {
                for (var index = lineStartIndex; index < lineEnd && index < pieces.Count; index++)
                {
                    pieces[index].Trimmed = false;
                }

                continue;
            }

            var linePieces = new List<InlinePiece>(lineEnd - lineStartIndex);

            for (var index = lineStartIndex; index < lineEnd; index++)
            {
                if (!pieces[index].Trimmed)
                {
                    linePieces.Add(pieces[index]);
                }
            }

            var hasLineBox = forcedBreak || linePieces.Any(static piece => piece.CountsAsContent);
            lineStartIndex = forcedBreak ? lineEnd + 1 : lineEnd;

            if (!forcedBreak && lineEnd < pieces.Count && pieces[lineEnd].Kind != InlinePieceKind.BlockInInline)
            {
                AppendHyphenAtSoftBreak(linePieces);
            }

            // `-webkit-line-clamp` ends the content after its last line, which shows an ellipsis
            // when anything was cut; `text-overflow: ellipsis` truncates every overflowing line.
            var isLastLine = forcedBreak || !HasContentBeforeNextBlock(pieces, lineStartIndex);
            var lineClamp = context.LineClampScopes.TryPeek(out var scope) ? scope : null;
            var isClampLine = lineClamp is not null ? lineClamp.Remaining == 1 : textStyle.LineClamp > 0 && lineCount + 1 >= textStyle.LineClamp;
            var clamped = hasLineBox && isClampLine &&
                          (pieces.Skip(lineStartIndex).Any(static piece => !piece.Trimmed && (piece.CountsAsContent || piece.Kind == InlinePieceKind.BlockInInline)) ||
                           lineClamp is not null && nodes.Count > 0 && HasRenderedContentAfter(lineClamp.Root, nodes[^1].Ref));

            if (clamped || (hasLineBox && textStyle.TextOverflow == TextOverflowMode.Ellipsis && MeasureLinePieces(linePieces) > available + 0.01f))
            {
                // what the ellipsis cuts off still overflows the box (scrollWidth)
                NoteTextExtent(lineLeft + indent + MeasureLinePieces(linePieces), lineTop + pendingBlockMargin);
                TruncateLineWithEllipsis(linePieces, available, textStyle, context, forceEllipsis: clamped);
            }

            if (!hasLineBox)
            {
                LayoutOutOfFlowPieces(linePieces, false, 0f, contentX, lineTop + pendingBlockMargin, contentWidth, context, displayList, maxY, containingHeight, positionedContainingX, positionedContainingY, positionedContainingWidth, positionedContainingHeight, paintOrder);
                continue;
            }

            lineTop += pendingBlockMargin;
            pendingBlockMargin = MarginStrut.Zero;

            if (lineCount == 0 && textStyle.FirstLineColor is { } firstLineColor)
            {
                ApplyFirstLineColor(linePieces, textStyle.Color, firstLineColor);
            }

            var lineHeight = EmitLine(
                linePieces,
                lineLeft + indent,
                available,
                lineTop,
                textStyle,
                isLastLine,
                forcedBreak,
                context,
                displayList,
                contentWidth,
                containingHeight,
                positionedContainingX,
                positionedContainingY,
                positionedContainingWidth,
                positionedContainingHeight,
                negativeZIndexRanges);

            LayoutOutOfFlowPieces(linePieces, true, lineHeight, contentX, lineTop, contentWidth, context, displayList, maxY, containingHeight, positionedContainingX, positionedContainingY, positionedContainingWidth, positionedContainingHeight, paintOrder);

            lineTop += lineHeight;
            emittedAnyLine = true;
            textIndentConsumed = true;
            lineCount++;

            // the floats that did not fit beside the line are below it
            foreach (var deferred in deferredFloats)
            {
                PlaceFloat(deferred);
            }

            deferredFloats.Clear();

            if (lineClamp is not null)
            {
                lineClamp.Remaining--;
            }

            if (lineTop > maxY || clamped || lineClamp is { Remaining: <= 0 })
            {
                if (lineTop > maxY && lineStartIndex < pieces.Count)
                {
                    NoteCutOff(maxY);
                }

                break;
            }
        }

        foreach (var deferred in deferredFloats)
        {
            PlaceFloat(deferred);
        }

        if (sharedPaintOrder is null)
        {
            paintOrder.Apply(displayList);
        }

        foreach (var inlineBox in collector.Boxes)
        {
            if (inlineBox.BoundsRight >= inlineBox.BoundsLeft)
            {
                RecordLayoutMetrics(
                    inlineBox.Node.Ref,
                    inlineBox.BoundsLeft,
                    inlineBox.BoundsTop,
                    inlineBox.BoundsRight - inlineBox.BoundsLeft,
                    inlineBox.BoundsBottom - inlineBox.BoundsTop,
                    inlineBox.Box.BorderWidth.Left,
                    inlineBox.Box.BorderWidth.Right,
                    inlineBox.Box.BorderWidth.Top,
                    inlineBox.Box.BorderWidth.Bottom,
                    inlineBox.Box.Padding.Left,
                    inlineBox.Box.Padding.Right,
                    inlineBox.Box.Padding.Top,
                    inlineBox.Box.Padding.Bottom,
                    inlineBox.MarginLeft,
                    inlineBox.MarginRight,
                    insetLeft: inlineBox.InsetLeft,
                    insetRight: inlineBox.InsetRight,
                    insetTop: inlineBox.InsetTop,
                    insetBottom: inlineBox.InsetBottom,
                    fragments: inlineBox.LineFragments is { Count: > 1 } lineFragments
                        ? lineFragments.ConvertAll(fragment => new RenderRect(fragment.X - inlineBox.BoundsLeft, fragment.Y - inlineBox.BoundsTop, fragment.Width, fragment.Height))
                        : null);
            }
        }

        if (emittedAnyLine)
        {
            cursorY = Math.Max(cursorY, lineTop);
            previousBlockMarginBottom = pendingBlockMargin;
            suppressNextBlockTopMargin = false;
        }
    }

    /// <summary>
    /// Greedily fills one line starting at <paramref name="start"/> and returns the index after
    /// its last piece. A line always takes at least one breakable unit, so an overlong unit
    /// overflows instead of looping forever.
    /// </summary>
    /// <summary>
    /// The width of the unbreakable unit a line starting at <paramref name="start"/> begins with,
    /// i.e. what has to fit beside the floats, without changing the pieces as BuildLine does.
    /// </summary>
    private static float MeasureFirstLineUnit(List<InlinePiece> pieces, int start)
    {
        var index = start;

        while (index < pieces.Count && pieces[index].Kind == InlinePieceKind.Space && pieces[index].Collapsible)
        {
            index++;
        }

        var width = 0f;

        for (; index < pieces.Count; index++)
        {
            var piece = pieces[index];

            if (piece.Kind is InlinePieceKind.ForcedBreak or InlinePieceKind.BlockInInline or InlinePieceKind.Space)
            {
                break;
            }

            width += piece.Width;

            if (piece.BreakAfter)
            {
                break;
            }
        }

        return width;
    }

    private static int BuildLine(List<InlinePiece> pieces, int start, float available, LayoutContext context, out bool forcedBreak)
    {
        forcedBreak = false;
        var lineWidth = 0f;
        var lineHasContent = false;
        var index = start;

        while (index < pieces.Count)
        {
            var piece = pieces[index];

            if (piece.Kind == InlinePieceKind.ForcedBreak)
            {
                forcedBreak = true;
                break;
            }

            if (piece.Kind == InlinePieceKind.BlockInInline)
            {
                break;
            }

            // Collapsible spaces at the start of a line vanish.
            if (!lineHasContent && piece.Kind == InlinePieceKind.Space && piece.Collapsible)
            {
                piece.Trimmed = true;
                index++;
                continue;
            }

            // The next unbreakable unit: everything up to and including the next soft wrap
            // opportunity.
            var unitEnd = index;
            var unitWidth = 0f;

            while (unitEnd < pieces.Count && pieces[unitEnd].Kind is not (InlinePieceKind.ForcedBreak or InlinePieceKind.BlockInInline))
            {
                unitWidth += pieces[unitEnd].Width;

                if (pieces[unitEnd].BreakAfter)
                {
                    unitEnd++;
                    break;
                }

                unitEnd++;
            }

            var trailingSpaceWidth = 0f;

            for (var back = unitEnd - 1; back >= index; back--)
            {
                var candidate = pieces[back];

                if (candidate.Kind == InlinePieceKind.Space && IsHangingSpace(candidate))
                {
                    trailingSpaceWidth += candidate.Width;
                    continue;
                }

                if (candidate.Kind is InlinePieceKind.BoxEnd or InlinePieceKind.OutOfFlow)
                {
                    continue;
                }

                break;
            }

            var fits = lineWidth + unitWidth - trailingSpaceWidth <= available + 0.01f;

            // Breaking at a soft hyphen paints a hyphen, which must fit too - unless the rest of
            // the word fits as well, so the line does not break there at all.
            var hyphenWidth = pieces[unitEnd - 1].HyphenWidth;

            if (fits && hyphenWidth > 0f && lineWidth + unitWidth + hyphenWidth > available + 0.01f)
            {
                var wordWidth = unitWidth;

                for (var rest = unitEnd; rest < pieces.Count && pieces[rest].Kind is not (InlinePieceKind.ForcedBreak or InlinePieceKind.BlockInInline or InlinePieceKind.Space); rest++)
                {
                    wordWidth += pieces[rest].Width;

                    if (pieces[rest].BreakAfter && pieces[rest].HyphenWidth == 0f)
                    {
                        break;
                    }
                }

                fits = lineWidth + wordWidth <= available + 0.01f;
            }

            if (!fits && lineHasContent)
            {
                break;
            }

            if (!fits && TrySplitOverlongUnit(pieces, index, unitEnd, available - lineWidth, context))
            {
                continue;
            }

            for (var unitIndex = index; unitIndex < unitEnd; unitIndex++)
            {
                lineHasContent |= pieces[unitIndex].CountsAsContent;
            }

            lineWidth += unitWidth;
            index = unitEnd;
        }

        // Trailing collapsible (and hanging pre-wrap) spaces take no part in alignment.
        for (var back = index - 1; back >= start; back--)
        {
            var piece = pieces[back];

            if (piece.Kind == InlinePieceKind.Space && IsHangingSpace(piece))
            {
                piece.Trimmed = true;
                continue;
            }

            if (piece.Kind is InlinePieceKind.BoxEnd or InlinePieceKind.OutOfFlow || piece.Trimmed)
            {
                continue;
            }

            break;
        }

        return index;
    }

    // the text of some pieces in a run; a right-to-left one is shaped from its logical text: its
    // pieces in reverse
    private static string GetRunText(List<InlinePiece> visualOrder, int first, int last)
    {
        var run = new StringBuilder();

        for (var index = first; index <= last; index++)
        {
            run.Append(visualOrder[visualOrder[first].Style.IsRightToLeftRun ? first + last - index : index].Text);
        }

        return run.ToString();
    }

    private static bool IsHangingSpace(InlinePiece piece) =>
        piece.Collapsible || piece.Style.WhiteSpace is WhiteSpaceMode.PreWrap;

    /// <summary>
    /// Breaks the single word of an overlong unit, as a last resort, at hyphens/slashes or (for
    /// <c>overflow-wrap: break-word</c>/<c>anywhere</c>) anywhere. Returns whether anything was split.
    /// </summary>
    private static bool TrySplitOverlongUnit(List<InlinePiece> pieces, int start, int end, float available, LayoutContext context)
    {
        var textIndex = -1;
        var otherWidth = 0f;

        for (var index = start; index < end; index++)
        {
            var piece = pieces[index];

            if (piece.Kind == InlinePieceKind.Text)
            {
                if (textIndex >= 0)
                {
                    return false;
                }

                textIndex = index;
            }
            else if (piece.Kind != InlinePieceKind.Space)
            {
                otherWidth += piece.Width;
            }
        }

        if (textIndex < 0)
        {
            return false;
        }

        var word = pieces[textIndex];

        if (word.IsSplitResult)
        {
            return false;
        }

        var limit = Math.Max(0f, available - otherWidth);
        List<string> chunks;

        if (word.Style.OverflowWrap == OverflowWrapMode.BreakWord)
        {
            chunks = SplitOverlongWord(context, word.Text, limit, word.Style);
        }
        else if (word.Text.Contains('-') || word.Text.Contains('/'))
        {
            chunks = [.. SplitBreakableWord(word.Text)];
        }
        else
        {
            return false;
        }

        if (chunks.Count <= 1)
        {
            return false;
        }

        var replacement = new List<InlinePiece>(chunks.Count);
        var chunkSource = word.SourceStart;

        for (var index = 0; index < chunks.Count; index++)
        {
            var chunkStart = chunkSource;
            chunkSource = word.Source is { } wordSource ? TextSourceMap.Align(wordSource.Data, chunkStart, chunks[index], default) : chunkStart;
            replacement.Add(new InlinePiece
            {
                Kind = InlinePieceKind.Text,
                Text = chunks[index],
                Source = word.Source,
                SourceStart = chunkStart,
                Style = word.Style,
                StyleId = word.StyleId,
                Box = word.Box,
                Width = MeasureTextWidth(context, chunks[index], word.Style),
                BreakAfter = index < chunks.Count - 1 || word.BreakAfter,
                IsSplitResult = true,
            });
        }

        pieces.RemoveAt(textIndex);
        pieces.InsertRange(textIndex, replacement);
        return true;
    }

    /// <summary>
    /// `text-align: justify`: distributes the free space of a line evenly over its word
    /// separators (the untrimmed space pieces), widening them in place. Returns false when the
    /// line has no separator or no free space, in which case it stays start-aligned.
    /// </summary>
    private static bool AreAdjacent(List<InlinePiece> lineOrder, InlinePiece previous, InlinePiece next)
    {
        var index = lineOrder.IndexOf(previous);
        return index >= 0 && index + 1 < lineOrder.Count && ReferenceEquals(lineOrder[index + 1], next);
    }

    private static bool JustifySpaces(List<InlinePiece> visualOrder, float freeSpace)
    {
        if (freeSpace <= 0f)
        {
            return false;
        }

        var spaces = 0;

        foreach (var piece in visualOrder)
        {
            if (piece.Kind == InlinePieceKind.Space)
            {
                spaces++;
            }
        }

        if (spaces == 0)
        {
            return false;
        }

        var extra = freeSpace / spaces;

        foreach (var piece in visualOrder)
        {
            if (piece.Kind == InlinePieceKind.Space)
            {
                piece.Width += extra;
            }
        }

        return true;
    }

    private static float MeasureLinePieces(List<InlinePiece> linePieces)
    {
        var width = 0f;

        foreach (var piece in linePieces)
        {
            if (piece.Kind != InlinePieceKind.OutOfFlow)
            {
                width += piece.Width;
            }
        }

        return width;
    }

    /// <summary>
    /// Cuts a line so that its content plus an ellipsis (in the block's own font) fits into
    /// <paramref name="available"/>, cutting the text piece at the edge by grapheme. Inline box
    /// edges stay, so boxes still close; atomic inlines past the cut are dropped whole. With
    /// <paramref name="forceEllipsis"/> the ellipsis is shown even when the line fits.
    /// </summary>
    private static void TruncateLineWithEllipsis(List<InlinePiece> linePieces, float available, RenderTextStyle blockStyle, LayoutContext context, bool forceEllipsis)
    {
        if (!forceEllipsis && MeasureLinePieces(linePieces) <= available + 0.01f)
        {
            return;
        }

        var ellipsisWidth = MeasureTextWidth(context, EllipsisCharacter, blockStyle);
        var budget = available - ellipsisWidth;
        var used = 0f;
        var cut = false;
        var insertAt = 0;

        for (var index = 0; index < linePieces.Count; index++)
        {
            var piece = linePieces[index];

            if (piece.Kind is InlinePieceKind.OutOfFlow)
            {
                continue;
            }

            if (piece.Kind is InlinePieceKind.BoxStart or InlinePieceKind.BoxEnd)
            {
                used += piece.Width;

                if (!cut && piece.Kind == InlinePieceKind.BoxStart)
                {
                    insertAt = index + 1;
                }

                continue;
            }

            if (cut)
            {
                linePieces.RemoveAt(index);
                index--;
                continue;
            }

            if (used + piece.Width <= budget + 0.01f)
            {
                used += piece.Width;
                insertAt = index + 1;
                continue;
            }

            cut = true;

            if (piece.Kind == InlinePieceKind.Text)
            {
                var prefix = FitTextPrefix(context, piece.Text, budget - used, piece.Style);

                if (prefix.Length > 0)
                {
                    var prefixWidth = MeasureTextWidth(context, prefix, piece.Style);
                    linePieces[index] = piece.WithText(prefix, prefixWidth);
                    used += prefixWidth;
                    insertAt = index + 1;
                    continue;
                }
            }

            linePieces.RemoveAt(index);
            index--;
        }

        // Spaces directly before the ellipsis are dropped, as at the end of any line.
        while (insertAt > 0 && linePieces[insertAt - 1].Kind == InlinePieceKind.Space)
        {
            linePieces.RemoveAt(insertAt - 1);
            insertAt--;
        }

        var owner = insertAt > 0 ? linePieces[insertAt - 1] : null;
        var style = owner is { Kind: InlinePieceKind.Text } ? owner.Style : blockStyle;
        linePieces.Insert(insertAt, new InlinePiece
        {
            Kind = InlinePieceKind.Text,
            Text = EllipsisCharacter,
            Style = style,
            StyleId = owner is { Kind: InlinePieceKind.Text } ? owner.StyleId : -1,
            Box = owner?.Box,
            Width = MeasureTextWidth(context, EllipsisCharacter, style),
        });
    }

    /// <summary>
    /// The longest cluster prefix of <paramref name="text"/> that fits into <paramref name="width"/>.
    /// </summary>
    private static string FitTextPrefix(LayoutContext context, string text, float width, RenderTextStyle style)
    {
        var boundaries = GetClusterEnds(context, text, style);

        var low = 0;
        var high = boundaries.Count;

        while (low < high)
        {
            var mid = (low + high + 1) / 2;

            if (MeasureTextWidth(context, text[..boundaries[mid - 1]], style) <= width + 0.01f)
            {
                low = mid;
            }
            else
            {
                high = mid - 1;
            }
        }

        return low == 0 ? string.Empty : text[..boundaries[low - 1]];
    }

    /// <summary>
    /// A line that ends inside a word at a soft hyphen shows a hyphen after its last syllable.
    /// </summary>
    private static void AppendHyphenAtSoftBreak(List<InlinePiece> linePieces)
    {
        for (var index = linePieces.Count - 1; index >= 0; index--)
        {
            var piece = linePieces[index];

            if (piece.Kind is InlinePieceKind.BoxEnd or InlinePieceKind.OutOfFlow)
            {
                continue;
            }

            if (piece.Kind == InlinePieceKind.Text && piece.HyphenWidth > 0f)
            {
                linePieces[index] = piece.WithText(piece.Text + HyphenText, piece.Width + piece.HyphenWidth);
            }

            return;
        }
    }

    /// <summary>
    /// Whether another line box follows before the end of the run or the next block-level box,
    /// i.e. whether the current line is not the last one for `text-align-last`.
    /// </summary>
    private static bool HasContentBeforeNextBlock(List<InlinePiece> pieces, int startIndex)
    {
        for (var index = startIndex; index < pieces.Count; index++)
        {
            var piece = pieces[index];

            if (piece.Kind == InlinePieceKind.BlockInInline)
            {
                return false;
            }

            if (!piece.Trimmed && piece.CountsAsContent)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Positions and paints one line box and returns its height.
    /// </summary>
    /// <summary>
    /// The color of `::first-line` for the text of the first line, which inherits it (CSS
    /// Pseudo-Elements 4 §2.1); what has a color of its own keeps it.
    /// </summary>
    private static void ApplyFirstLineColor(List<InlinePiece> linePieces, RenderColor blockColor, RenderColor color)
    {
        foreach (var piece in linePieces)
        {
            if (piece.Style.Color == blockColor)
            {
                piece.Style = piece.Style with
                {
                    Color = color,
                    DecorationColor = piece.Style.DecorationColor == blockColor ? color : piece.Style.DecorationColor,
                };
            }
        }
    }

    private static float EmitLine(
        List<InlinePiece> linePieces,
        float lineLeft,
        float available,
        float lineTop,
        RenderTextStyle blockStyle,
        bool isLastLine,
        bool endsWithForcedBreak,
        LayoutContext context,
        DisplayList displayList,
        float contentWidth,
        float containingHeight,
        float positionedContainingX,
        float positionedContainingY,
        float positionedContainingWidth,
        float positionedContainingHeight,
        List<(int StartIndex, int Count)> negativeZIndexRanges)
    {
        var visualOrder = ReorderLine(linePieces, blockStyle.Direction == TextDirection.Rtl, context);
        PlaceInlineBoxEdges(visualOrder);

        var lineWidth = 0f;

        foreach (var piece in visualOrder)
        {
            if (piece.Kind != InlinePieceKind.OutOfFlow)
            {
                lineWidth += piece.Width;
            }
        }

        var align = ResolveLineAlign(blockStyle, isLastLine);
        var justified = align == TextAlign.Justify && JustifySpaces(visualOrder, available - lineWidth);
        var x = lineLeft + (justified ? 0f : ResolveTextAlignmentOffset(ResolveStartIfJustify(align, blockStyle.Direction), available, lineWidth));

        foreach (var piece in visualOrder)
        {
            piece.X = x;

            if (piece.Kind != InlinePieceKind.OutOfFlow)
            {
                x += piece.Width;
            }
        }

        var lineRight = x;

        // Vertical metrics: the block's own strut, the line-height box of every inline box and of
        // its text, and every atomic inline's margin box, all aligned on one baseline, each shifted
        // by its `vertical-align`. Boxes at the top or bottom edge of the line are aligned among
        // themselves, and placed once the height of the line is known (CSS 2.1 §10.8).
        // In the quirks mode only what has text in it gives a line its height (Quirks Mode Standard 3.6).
        var isQuirky = context.IsQuirksMode;
        var (maxAbove, maxBelow) = isQuirky && !linePieces.Exists(piece => piece.Box is null && piece.Kind == InlinePieceKind.Text) &&
            !(endsWithForcedBreak && !linePieces.Exists(piece => piece.Kind is InlinePieceKind.Text or InlinePieceKind.Atomic))
            ? (0f, 0f)
            : ResolveLineHeightBox(blockStyle, context);
        var edgeAlignedHeight = 0f;
        var boxesOnLine = new List<InlineBox>();
        var lastStyleId = -1;

        void AddExtent(InlineBox? box, float above, float below)
        {
            var shift = ResolveLineShift(box, out var edgeBox);

            if (edgeBox is null)
            {
                maxAbove = Math.Max(maxAbove, above - shift);
                maxBelow = Math.Max(maxBelow, below + shift);
            }
            else
            {
                edgeBox.EdgeAbove = Math.Max(edgeBox.EdgeAbove, above - shift);
                edgeBox.EdgeBelow = Math.Max(edgeBox.EdgeBelow, below + shift);
            }
        }

        foreach (var piece in linePieces)
        {
            if (piece.Kind != InlinePieceKind.OutOfFlow)
            {
                for (var box = piece.Box; box is not null && !box.IsOnLine; box = box.Parent)
                {
                    box.IsOnLine = true;
                    box.EdgeAbove = 0f;
                    box.EdgeBelow = 0f;
                    boxesOnLine.Add(box);

                    if (!isQuirky || box.IsDecorated || box.MarginLeft != 0f || box.MarginRight != 0f)
                    {
                        var (above, below) = ResolveLineHeightBox(box.TextStyle, context);
                        AddExtent(box, above, below);
                    }
                }
            }

            switch (piece.Kind)
            {
                case InlinePieceKind.Text:
                case InlinePieceKind.Space:
                {
                    if (piece.StyleId != lastStyleId && (!isQuirky || piece.Kind == InlinePieceKind.Text))
                    {
                        lastStyleId = piece.StyleId;
                        var (above, below) = ResolveLineHeightBox(piece.Style, context);
                        AddExtent(piece.Box, above, below);
                    }

                    break;
                }
                case InlinePieceKind.Atomic:
                {
                    var measurement = piece.Atomic;

                    if (measurement.VerticalAlign is "top" or "bottom")
                    {
                        edgeAlignedHeight = Math.Max(edgeAlignedHeight, measurement.OuterHeight);
                        break;
                    }

                    var above = ResolveAtomicAscent(measurement, piece.Style, context);
                    AddExtent(piece.Box, above, measurement.OuterHeight - above);
                    break;
                }
            }
        }

        foreach (var box in boxesOnLine)
        {
            box.IsOnLine = false;

            if (box.LineEdge is not null)
            {
                edgeAlignedHeight = Math.Max(edgeAlignedHeight, box.EdgeAbove + box.EdgeBelow);
            }
        }

        var lineHeight = Math.Max(maxAbove + maxBelow, edgeAlignedHeight);
        var baselineY = lineTop + maxAbove;
        RecordColumnLine(lineTop, lineTop + lineHeight);

        foreach (var box in boxesOnLine)
        {
            if (box.LineEdge is not null)
            {
                box.EdgeBaselineY = box.LineEdge == "top" ? lineTop + box.EdgeAbove : lineTop + lineHeight - box.EdgeBelow;
            }
        }

        var textClippedBackgrounds = new List<TextClippedInlineBackground>();
        var paintedRuns = new List<(InlineBox? Box, int Start, int End)>();
        PaintInlineBoxFragments(visualOrder, baselineY, context, displayList, positioned: false, textClippedBackgrounds);

        // what is positioned goes above the rest of the line; the pieces around it, which then
        // follow each other, are still painted where they are (not as one run)
        var lineOrder = visualOrder;

        if (boxesOnLine.Exists(static box => box.IsPositioned))
        {
            visualOrder = visualOrder.OrderBy(static piece => piece.Box?.IsPositioned == true ? 1 : 0).ToList();
        }

        var isReordered = !ReferenceEquals(lineOrder, visualOrder);

        var firstPositioned = visualOrder.FindIndex(static piece => piece.Box?.IsPositioned == true);
        var index = 0;

        while (index < visualOrder.Count)
        {
            var piece = visualOrder[index];

            if (index == firstPositioned)
            {
                PaintInlineBoxFragments(visualOrder, baselineY, context, displayList, positioned: true, textClippedBackgrounds);
            }

            if (piece.Kind is InlinePieceKind.Text or InlinePieceKind.Space)
            {
                // Adjacent pieces of the same text style are painted as one run, so glyphs are
                // shaped together and decorations run continuously. A text run cannot express
                // word spacing, so with it every word is painted on its own.
                var runEnd = index + 1;
                var splitAtSpaces = justified || piece.Style.WordSpacing != 0f;

                while (runEnd < visualOrder.Count &&
                       (!isReordered || AreAdjacent(lineOrder, visualOrder[runEnd - 1], visualOrder[runEnd])) &&
                       visualOrder[runEnd].Kind is InlinePieceKind.Text or InlinePieceKind.Space &&
                       visualOrder[runEnd].StyleId == piece.StyleId &&
                       visualOrder[runEnd].Style.IsRightToLeftRun == piece.Style.IsRightToLeftRun &&
                       ReferenceEquals(visualOrder[runEnd].Box, piece.Box) &&
                       !(splitAtSpaces && (visualOrder[runEnd].Kind == InlinePieceKind.Space || visualOrder[runEnd - 1].Kind == InlinePieceKind.Space)) &&
                       !visualOrder[runEnd].IsTab && !visualOrder[runEnd - 1].IsTab)
                {
                    runEnd++;
                }

                // Spaces at the edges of a run are only visible through text decorations; without
                // any they are left out of the painted text and only advance the pen.
                var first = index;
                var last = runEnd - 1;

                if (!piece.Style.Underline && !piece.Style.Overline && !piece.Style.StrikeThrough)
                {
                    while (first <= last && visualOrder[first].Kind == InlinePieceKind.Space)
                    {
                        first++;
                    }

                    while (last >= first && visualOrder[last].Kind == InlinePieceKind.Space)
                    {
                        last--;
                    }
                }

                var text = GetRunText(visualOrder, first, last);

                // the spaces left out are not painted, but can be selected
                for (var spaceIndex = index; spaceIndex < first; spaceIndex++)
                {
                    RecordSpaceFragment(context, displayList, visualOrder[spaceIndex], lineTop, lineHeight);
                }

                // A run that is nothing but a space has no glyphs to paint (DrawText rejects it).
                if (string.IsNullOrWhiteSpace(text))
                {
                    for (var spaceIndex = first; spaceIndex <= last; spaceIndex++)
                    {
                        RecordSpaceFragment(context, displayList, visualOrder[spaceIndex], lineTop, lineHeight);
                    }
                }
                else
                {
                    var runX = visualOrder[first].X + (piece.Box?.RelativeX ?? 0f);
                    var textBaseline = ResolveBoxBaseline(piece.Box, baselineY) + (piece.Box?.RelativeY ?? 0f);

                    // shaped with the context of its logically first and last pieces
                    var logicalFirst = visualOrder[piece.Style.IsRightToLeftRun ? last : first];
                    var logicalLast = visualOrder[piece.Style.IsRightToLeftRun ? first : last];
                    var runStyle = piece.Style with
                    {
                        ShapingContextBefore = logicalFirst.Style.ShapingContextBefore,
                        ShapingContextAfter = logicalLast.Style.ShapingContextAfter,
                    };

                    var fragment = CreateRunFragment(context, visualOrder, first, last, text, runX, lineTop + (piece.Box?.RelativeY ?? 0f), lineHeight, runStyle);

                    // what a change of the lines alone has to paint (see LayoutSnapshot.TryRepaint)
                    if (fragment is not null && (first > index || last < runEnd - 1))
                    {
                        fragment.Decorated = (GetRunText(visualOrder, index, runEnd - 1), visualOrder[index].X + (piece.Box?.RelativeX ?? 0f));
                    }

                    var runStart = displayList.Commands.Count;
                    DrawTextFragment(context, displayList, text, runX, textBaseline, runStyle, fragment);
                    paintedRuns.Add((piece.Box, runStart, displayList.Commands.Count));
                }

                for (var spaceIndex = Math.Max(last + 1, first); spaceIndex < runEnd; spaceIndex++)
                {
                    RecordSpaceFragment(context, displayList, visualOrder[spaceIndex], lineTop, lineHeight);
                }

                index = runEnd;
                continue;
            }

            if (piece.Kind == InlinePieceKind.Atomic)
            {
                var measurement = piece.Atomic;
                var marginBoxTop = measurement.VerticalAlign switch
                {
                    "top" => lineTop,
                    "bottom" => lineTop + lineHeight - measurement.OuterHeight,
                    _ => ResolveBoxBaseline(piece.Box, baselineY) - ResolveAtomicAscent(measurement, piece.Style, context),
                } + (piece.Box?.RelativeY ?? 0f);

                var atomicCursorY = marginBoxTop;
                var atomicPreviousMarginBottom = MarginStrut.Zero;
                var atomicSuppressTopMargin = false;
                var atomicFloats = new FloatArea();
                var atomicTextIndentConsumed = false;
                var rangeStart = displayList.Commands.Count;

                LayoutNode(
                    node: piece.Element!,
                    containingX: piece.X + (piece.Box?.RelativeX ?? 0f),
                    containingY: marginBoxTop,
                    containingWidth: contentWidth,
                    cursorY: ref atomicCursorY,
                    previousBlockMarginBottom: ref atomicPreviousMarginBottom,
                    suppressNextBlockTopMargin: ref atomicSuppressTopMargin,
                    floats: atomicFloats,
                    textIndentConsumed: ref atomicTextIndentConsumed,
                    textStyle: piece.Style,
                    context: context,
                    displayList: displayList,
                    maxY: float.MaxValue,
                    containingHeight: containingHeight,
                    positionedContainingX: positionedContainingX,
                    positionedContainingY: positionedContainingY,
                    positionedContainingWidth: positionedContainingWidth,
                    positionedContainingHeight: positionedContainingHeight,
                    forcedBorderBoxWidth: measurement.BorderBoxWidth,
                    isAtomicInline: true);

                paintedRuns.Add((piece.Box, rangeStart, displayList.Commands.Count));

                if (IsNegativeZIndexChild(piece.Element!, context))
                {
                    negativeZIndexRanges.Add((rangeStart, displayList.Commands.Count - rangeStart));
                }
                else if (displayList.Commands.Count > rangeStart)
                {
                    // painted above the floats of the flow it is in, where it overlaps one of them
                    context.HoistCandidates.Add(new HoistCandidate(displayList, InlineContentLayer, displayList.Commands[rangeStart], displayList.Commands.Count - rangeStart, piece.Element!.Ref,
                        new RenderRect(piece.X, marginBoxTop, measurement.BorderBoxWidth, measurement.OuterHeight)));
                }
            }

            index++;
        }

        PaintTextClippedInlineBackgrounds(displayList, textClippedBackgrounds, paintedRuns, negativeZIndexRanges);

        // Recorded after the atomic children so it is this line's baseline - not one they recorded
        // while being laid out - that an enclosing inline-block aligns with.
        RecordTextBaseline(baselineY);
        NoteTextExtent(lineRight, lineTop + lineHeight);
        return lineHeight;
    }

    /// <summary>
    /// The bidi formatting characters that open and close an inline box with `unicode-bidi`
    /// (CSS Writing Modes 3, section 2.4.2): `embed` and `bidi-override` are embeddings, `isolate`
    /// and `isolate-override` are isolates, `plaintext` is a first-strong isolate.
    /// </summary>
    private static (string? Start, string? End) GetBidiControls(Dictionary<string, string> styleMap, TextDirection direction)
    {
        if (!styleMap.TryGetValue("unicode-bidi", out var value) || string.IsNullOrWhiteSpace(value))
        {
            return (null, null);
        }

        var isRightToLeft = direction == TextDirection.Rtl;
        var embedding = isRightToLeft ? BidiAlgorithm.RightToLeftEmbedding : BidiAlgorithm.LeftToRightEmbedding;
        var isolate = isRightToLeft ? BidiAlgorithm.RightToLeftIsolate : BidiAlgorithm.LeftToRightIsolate;
        var @override = isRightToLeft ? BidiAlgorithm.RightToLeftOverride : BidiAlgorithm.LeftToRightOverride;

        return value.Trim().ToLowerInvariant() switch
        {
            "embed" => (embedding.ToString(), BidiAlgorithm.PopDirectionalFormatting.ToString()),
            "isolate" => (isolate.ToString(), BidiAlgorithm.PopDirectionalIsolate.ToString()),
            "bidi-override" => (@override.ToString(), BidiAlgorithm.PopDirectionalFormatting.ToString()),
            "isolate-override" => ($"{isolate}{@override}", $"{BidiAlgorithm.PopDirectionalFormatting}{BidiAlgorithm.PopDirectionalIsolate}"),
            "plaintext" => ("\u2068", BidiAlgorithm.PopDirectionalIsolate.ToString()),
            _ => (null, null),
        };
    }

    /// <summary>
    /// The pieces of one line in visual order (UAX #9). The line's text is the pieces' text, with
    /// atomic inlines as object replacement characters and box edges as their bidi controls (or a
    /// neutral placeholder); text pieces are split where their embedding level changes, and the
    /// parts at an odd (right-to-left) level are reversed and mirrored.
    /// </summary>
    private static List<InlinePiece> ReorderLine(List<InlinePiece> linePieces, bool isRightToLeft, LayoutContext context)
    {
        var text = new StringBuilder();
        var owners = new List<int>();
        var outOfFlow = new List<InlinePiece>();

        for (var index = 0; index < linePieces.Count; index++)
        {
            var piece = linePieces[index];
            var content = piece.Kind switch
            {
                InlinePieceKind.Text or InlinePieceKind.Space => piece.Text,
                InlinePieceKind.Atomic => BidiAlgorithm.ObjectReplacement.ToString(),
                InlinePieceKind.OutOfFlow => null,
                _ => piece.BidiControl ?? BidiAlgorithm.Placeholder.ToString(),
            };

            if (content is null)
            {
                outOfFlow.Add(piece);
                continue;
            }

            text.Append(content);

            for (var unit = 0; unit < content.Length; unit++)
            {
                owners.Add(index);
            }
        }

        var lineText = text.ToString();

        if (!BidiAlgorithm.RequiresReordering(lineText, isRightToLeft))
        {
            return linePieces;
        }

        var levels = BidiAlgorithm.GetLevels(lineText, isRightToLeft);
        var order = BidiAlgorithm.GetVisualOrder(levels);
        var pieceStarts = new int[linePieces.Count];

        for (var unit = owners.Count - 1; unit >= 0; unit--)
        {
            pieceStarts[owners[unit]] = unit;
        }

        var result = new List<InlinePiece>(linePieces.Count + 4);
        var position = 0;

        while (position < order.Length)
        {
            // A fragment is a run of visually adjacent units of one piece at one level, which is
            // also a contiguous range of that piece's text.
            var owner = owners[order[position]];
            var level = levels[order[position]];
            var end = position;

            while (end + 1 < order.Length && owners[order[end + 1]] == owner && levels[order[end + 1]] == level)
            {
                end++;
            }

            var piece = linePieces[owner];

            if (piece.Kind is InlinePieceKind.Text or InlinePieceKind.Space)
            {
                var first = Math.Min(order[position], order[end]) - pieceStarts[owner];
                var last = Math.Max(order[position], order[end]) - pieceStarts[owner];
                var fragment = piece.Text.Substring(first, last - first + 1);

                // A right-to-left fragment stays in logical order; shaping reverses and mirrors it.
                var fragmentIsRightToLeft = (level & 1) == 1;

                if (first == 0 && last == piece.Text.Length - 1 && fragmentIsRightToLeft == piece.Style.IsRightToLeftRun)
                {
                    result.Add(piece);
                }
                else
                {
                    var style = piece.Style with { IsRightToLeftRun = fragmentIsRightToLeft };
                    var width = piece.Kind == InlinePieceKind.Space && fragment.Length == piece.Text.Length
                        ? piece.Width
                        : MeasureTextWidth(context, fragment, style) + (piece.Kind == InlinePieceKind.Space ? style.WordSpacing * fragment.Length : 0f);
                    result.Add(piece.WithText(fragment, width, style, first));
                }
            }
            else if (position == end || !result.Contains(piece))
            {
                result.Add(piece);
            }

            position = end + 1;
        }

        result.AddRange(outOfFlow);
        return result;
    }

    /// <summary>
    /// Gives the spaces between pieces of one style, which are painted as one run, their width in
    /// that run, so that the widths of the pieces add up to what is painted.
    /// </summary>
    private static void ApplySpaceKerning(List<InlinePiece> pieces, LayoutContext context)
    {
        for (var index = 1; index < pieces.Count - 1; index++)
        {
            var piece = pieces[index];

            if (piece.Kind == InlinePieceKind.Space && !piece.IsTab && IsSameRunText(pieces[index - 1], piece) && IsSameRunText(pieces[index + 1], piece))
            {
                piece.Width = MeasureSpaceBetween(context, pieces[index - 1].Text, pieces[index + 1].Text, piece.Style);
            }
        }

        static bool IsSameRunText(InlinePiece neighbour, InlinePiece space) =>
            neighbour.Kind is InlinePieceKind.Text or InlinePieceKind.Space && !neighbour.IsTab && neighbour.StyleId == space.StyleId && neighbour.Text.Length > 0;
    }

    /// <summary>
    /// Gives every text piece that touches another one across an inline box edge (no space or
    /// anything else between them, e.g. <c>ab&lt;b&gt;cd&lt;/b&gt;</c>) a few characters of its
    /// neighbours as shaping context, so contextual forms such as Arabic joining continue across
    /// the element boundary, and measures it again with that context.
    /// </summary>
    private static void ApplyShapingContext(List<InlinePiece> pieces, LayoutContext context)
    {
        // HarfBuzz looks at no more than a handful of characters of context
        const int ContextLength = 8;
        var before = new string?[pieces.Count];
        var after = new string?[pieces.Count];
        var previous = -1;
        var any = false;

        for (var index = 0; index < pieces.Count; index++)
        {
            var piece = pieces[index];

            if (piece.Kind is InlinePieceKind.BoxStart or InlinePieceKind.BoxEnd)
            {
                continue;
            }

            if (piece.Kind != InlinePieceKind.Text || piece.Text.Length == 0)
            {
                previous = -1;
                continue;
            }

            if (previous >= 0 && !ReferenceEquals(pieces[previous].Box, piece.Box))
            {
                var previousText = pieces[previous].Text;
                before[index] = previousText[Math.Max(0, previousText.Length - ContextLength)..];
                after[previous] = piece.Text[..Math.Min(piece.Text.Length, ContextLength)];
                any = true;
            }

            previous = index;
        }

        if (!any)
        {
            return;
        }

        for (var index = 0; index < pieces.Count; index++)
        {
            if (before[index] is null && after[index] is null)
            {
                continue;
            }

            var piece = pieces[index];
            var style = piece.Style with { ShapingContextBefore = before[index], ShapingContextAfter = after[index] };
            pieces[index] = piece.WithText(piece.Text, MeasureTextWidth(context, piece.Text, style), style);
        }
    }

    /// <summary>
    /// Distance from the top of an atomic inline's margin box to the baseline of its parent.
    /// </summary>
    /// <remarks>
    /// `middle` centers the box on that baseline raised by half the x-height of the parent's font;
    /// `text-top` and `text-bottom` align it with the edges of that font's content area.
    /// </remarks>
    private static float ResolveAtomicAscent(AtomicInlineMeasurement measurement, RenderTextStyle parentStyle, LayoutContext context) =>
        measurement.VerticalAlign switch
        {
            "-webkit-baseline-middle" => measurement.OuterHeight / 2f,
            "middle" => (measurement.OuterHeight / 2f) + (context.TextMeasurer.MeasureXHeight(ToRenderFont(parentStyle, context.Fonts)) / 2f),
            "text-top" => ResolveFontHeights(parentStyle, context).Ascent,
            "text-bottom" => measurement.OuterHeight - ResolveFontHeights(parentStyle, context).Descent,
            _ => measurement.Baseline + measurement.RaisedBy,
        };

    private const float BrokenImageIconSize = 16f;

    /// <summary>
    /// The alternative text an image shows as it could not be loaded, as inline content (HTML
    /// 15.4.3); empty without an `alt`, as there is only an icon. Null for an image that has
    /// something else to show: its pixels, a size of its own box, or nothing at all (`alt=""`).
    /// </summary>
    private static string? ResolveBrokenImageText(ElementRenderNode element, Dictionary<string, string> styleMap)
    {
        if (!IsBrokenImage(element.Ref) || !IsInlineLevelElement(element, styleMap))
        {
            return null;
        }

        if (element.Ref.GetAttribute("alt") is { } alt)
        {
            return alt.Length > 0 ? alt : null;
        }

        return string.IsNullOrWhiteSpace(styleMap.GetValueOrDefault("width")) || styleMap.GetValueOrDefault("width")!.Trim() == "auto" ? string.Empty : null;
    }

    // one without a source, or whose image could not be loaded (not one still loading, nor a
    // lazy one that is to load later)
    private static bool IsBrokenImage(IElement element) =>
        element is IHtmlImageElement image && element is not IPseudoElement &&
        image.GetImageSource() is var source && !DefersLazyImage(image, source) &&
        GetElementImage(image, source, out _) == ElementImageState.Missing;

    // a plain outline where browsers show their icon of a broken image
    private static void PaintBrokenImageMark(DisplayList displayList, float x, float y, float width, float height)
    {
        var color = new RenderColor(0xC0, 0xC0, 0xC0);
        displayList.FillRect(new RenderRect(x, y, width, 1f), color);
        displayList.FillRect(new RenderRect(x, y + height - 1f, width, 1f), color);
        displayList.FillRect(new RenderRect(x, y, 1f, height), color);
        displayList.FillRect(new RenderRect(x + width - 1f, y, 1f, height), color);
    }

    /// <summary>
    /// The ascent and descent of the font of some text, which is what its content area spans.
    /// </summary>
    private static (float Ascent, float Descent) ResolveFontHeights(RenderTextStyle style, LayoutContext context) =>
        context.TextMeasurer is IFontMetricsMeasurer measurer && style.FontSize > 0f
            ? measurer.MeasureFontHeights(ToRenderFont(style, context.Fonts))
            : (style.FontSize * FormControlTextAscentRatio, style.FontSize * FormControlTextDescentRatio);

    /// <summary>
    /// The line-height box of some text around its baseline: its content area with half the
    /// leading on either side, which is negative for a line height smaller than the font. As in
    /// Blink, the half above the baseline is a whole number of pixels.
    /// </summary>
    private static (float Above, float Below) ResolveLineHeightBox(RenderTextStyle style, LayoutContext context)
    {
        var lineHeight = style.FontSize * style.LineHeightMultiplier;
        var (ascent, descent) = ResolveFontHeights(style, context);
        var above = ascent + MathF.Floor((lineHeight - ascent - descent) / 2f);
        return (above, lineHeight - above);
    }

    /// <summary>
    /// How far the baseline of an inline box is below that of its parent. As in Blink, `sub` and
    /// `super` depend on the size of the parent's font only.
    /// </summary>
    private static float ResolveInlineBaselineShift(Dictionary<string, string> styleMap, RenderTextStyle style, RenderTextStyle parentStyle, LayoutContext context, out string? lineEdge)
    {
        lineEdge = null;
        var value = styleMap.GetValueOrDefault("vertical-align")?.Trim().ToLowerInvariant();

        switch (value)
        {
            case null or "" or "baseline":
                return 0f;
            case "sub":
                return (parentStyle.FontSize / 5f) + 1f;
            case "super":
                return -((parentStyle.FontSize / 3f) + 1f);
            case "top" or "bottom":
                lineEdge = value;
                return 0f;
            case "middle":
            {
                var (above, below) = ResolveLineHeightBox(style, context);
                return ((above - below) / 2f) - (context.TextMeasurer.MeasureXHeight(ToRenderFont(parentStyle, context.Fonts)) / 2f);
            }
            case "-webkit-baseline-middle":
            {
                var (above, below) = ResolveLineHeightBox(style, context);
                return (above - below) / 2f;
            }
            case "text-top":
                return ResolveLineHeightBox(style, context).Above - ResolveFontHeights(parentStyle, context).Ascent;
            case "text-bottom":
                return ResolveFontHeights(parentStyle, context).Descent - ResolveLineHeightBox(style, context).Below;
        }

        if (value.EndsWith('%') && float.TryParse(value[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var percent))
        {
            return -(percent / 100f * style.FontSize * style.LineHeightMultiplier);
        }

        var length = ParseLengthValue(value, float.NaN, allowAuto: false);
        return float.IsNaN(length) ? 0f : -length;
    }

    /// <summary>
    /// The `position: relative` offset of an inline box, which moves what it holds and nothing
    /// else. A percentage of `top` or `bottom` has no definite height to refer to and is auto.
    /// </summary>
    private static (float X, float Y) ResolveInlineRelativeOffset(Dictionary<string, string> styleMap, float containingWidth)
    {
        if (!string.Equals(GetPosition(styleMap), "relative", StringComparison.OrdinalIgnoreCase))
        {
            return (0f, 0f);
        }

        var left = ParseLength(styleMap, "left", containingWidth, float.NaN, allowAuto: true);
        var right = ParseLength(styleMap, "right", containingWidth, float.NaN, allowAuto: true);
        var top = ParseVertical("top");
        var bottom = ParseVertical("bottom");
        return (!float.IsNaN(left) ? left : float.IsNaN(right) ? 0f : -right, !float.IsNaN(top) ? top : float.IsNaN(bottom) ? 0f : -bottom);

        float ParseVertical(string property) =>
            IsPercentageValue(styleMap.GetValueOrDefault(property))
                ? float.NaN
                : ParseLength(styleMap, property, 0f, float.NaN, allowAuto: true);
    }

    /// <summary>
    /// How far the baseline of an inline box is below that of the line, or of the box at a line
    /// edge it is in.
    /// </summary>
    private static float ResolveLineShift(InlineBox? box, out InlineBox? edgeBox)
    {
        var shift = 0f;

        for (; box is not null; box = box.Parent)
        {
            if (box.LineEdge is not null)
            {
                edgeBox = box;
                return shift;
            }

            shift += box.BaselineShift;
        }

        edgeBox = null;
        return shift;
    }

    /// <summary>
    /// Where the baseline of an inline box is on its line.
    /// </summary>
    private static float ResolveBoxBaseline(InlineBox? box, float lineBaselineY)
    {
        var shift = ResolveLineShift(box, out var edgeBox);
        return (edgeBox?.EdgeBaselineY ?? lineBaselineY) + shift;
    }

    /// <summary>
    /// Paints the background and border of every inline box on the current line, outermost first.
    /// A box broken across lines only gets its left edge on its first fragment and its right edge
    /// on its last one.
    /// </summary>
    /// <summary>
    /// Decides for every inline box on a line which of its edges is at the left. With just one of
    /// them on the line that follows from the box's <c>direction</c>; with both it is how they
    /// were reordered, which <c>direction</c> alone does not do, so their widths may have to change places.
    /// </summary>
    private static void PlaceInlineBoxEdges(List<InlinePiece> visualOrder)
    {
        Dictionary<InlineBox, InlinePiece>? firstEdges = null;

        foreach (var piece in visualOrder)
        {
            if (piece.Kind is not (InlinePieceKind.BoxStart or InlinePieceKind.BoxEnd) || piece.Box is not { } box)
            {
                continue;
            }

            firstEdges ??= [];

            if (!firstEdges.TryGetValue(box, out var first))
            {
                firstEdges[box] = piece;
                box.EdgesReversed = box.TextStyle.Direction == TextDirection.Rtl;
                continue;
            }

            var reversed = first.Kind == InlinePieceKind.BoxEnd;

            if (reversed != box.EdgesReversed)
            {
                (first.Width, piece.Width) = (piece.Width, first.Width);
                box.EdgesReversed = reversed;
            }
        }
    }

    /// <summary>
    /// The background of an inline box fragment with `background-clip: text`, which is masked by
    /// the glyphs painted inside the box on the line: those are only known once the line's text
    /// is painted, so it is inserted at <see cref="InsertIndex"/> (below the box's border) then.
    /// </summary>
    private sealed record TextClippedInlineBackground(InlineBox Box, RenderRect Rect, RenderCornerRadii Radii, int InsertIndex);

    private static void PaintInlineBoxFragments(List<InlinePiece> linePieces, float baselineY, LayoutContext context, DisplayList displayList, bool positioned, List<TextClippedInlineBackground> textClippedBackgrounds)
    {
        var boxes = new List<InlineBox>();

        foreach (var piece in linePieces)
        {
            for (var box = piece.Box; box is not null; box = box.Parent)
            {
                if (!box.HasFragment)
                {
                    box.HasFragment = true;
                    box.FragmentLeft = float.MaxValue;
                    box.FragmentRight = float.MinValue;
                    box.StartsOnLine = false;
                    box.EndsOnLine = false;
                    boxes.Add(box);
                }

                var left = piece.X;
                var right = piece.X + (piece.Kind == InlinePieceKind.OutOfFlow ? 0f : piece.Width);

                if (ReferenceEquals(piece.Box, box) && piece.Kind is InlinePieceKind.BoxStart or InlinePieceKind.BoxEnd)
                {
                    var isStart = piece.Kind == InlinePieceKind.BoxStart;

                    if (isStart != box.EdgesReversed)
                    {
                        left += box.MarginLeft;
                    }
                    else
                    {
                        right -= box.MarginRight;
                    }

                    box.StartsOnLine |= isStart;
                    box.EndsOnLine |= !isStart;
                }

                box.FragmentLeft = Math.Min(box.FragmentLeft, Math.Min(left, right));
                box.FragmentRight = Math.Max(box.FragmentRight, Math.Max(left, right));
            }
        }

        // Outer boxes paint first, so nested decorations sit on top of their parents'.
        boxes.Sort(static (a, b) => Depth(a).CompareTo(Depth(b)));

        foreach (var box in boxes)
        {
            box.HasFragment = false;
            var (ascent, descent) = ResolveFontHeights(box.TextStyle, context);
            var boxBaseline = ResolveBoxBaseline(box, baselineY) + box.RelativeY;
            var top = boxBaseline - ascent - box.Box.Padding.Top - box.Box.BorderWidth.Top;
            var bottom = boxBaseline + descent + box.Box.Padding.Bottom + box.Box.BorderWidth.Bottom;
            var width = Math.Max(0f, box.FragmentRight - box.FragmentLeft);
            var height = bottom - top;
            var left = box.FragmentLeft + box.RelativeX;

            box.BoundsLeft = Math.Min(box.BoundsLeft, left);
            box.BoundsRight = Math.Max(box.BoundsRight, left + width);
            box.BoundsTop = Math.Min(box.BoundsTop, top);
            box.BoundsBottom = Math.Max(box.BoundsBottom, bottom);

            if (!positioned)
            {
                (box.LineFragments ??= []).Add(new RenderRect(left, top, width, height));
            }

            if (box.IsBrokenImage && box.StartsOnLine && !box.TextStyle.IsHidden && box.IsPositioned == positioned)
            {
                PaintBrokenImageMark(displayList, left, boxBaseline - ascent + ((height - BrokenImageIconSize) / 2f), BrokenImageIconSize, BrokenImageIconSize);
            }

            var isAnchored = context.RecordsPaintAnchors && s_trialDepth == 0 && !box.ClipsBackgroundToText && !box.IsBrokenImage;

            if (!(box.IsDecorated || isAnchored) || width <= 0f || box.TextStyle.IsHidden || box.IsPositioned != positioned)
            {
                continue;
            }

            var isWhole = box.StartsOnLine && box.EndsOnLine;
            var rect = new RenderRect(left, top, width, height);
            var borderWidths = new EdgeSizes(
                box.Box.BorderWidth.Top,
                (box.EdgesReversed ? box.StartsOnLine : box.EndsOnLine) ? box.Box.BorderWidth.Right : 0f,
                box.Box.BorderWidth.Bottom,
                (box.EdgesReversed ? box.EndsOnLine : box.StartsOnLine) ? box.Box.BorderWidth.Left : 0f);

            if (isAnchored)
            {
                var border = new RenderRect(borderWidths.Left, borderWidths.Top, borderWidths.Right, borderWidths.Bottom);
                PaintAnchoredInlineBox(displayList, new InlinePaintAnchorCommand(box.Node.Ref, GetPaintKey(box.Node), rect, border, isWhole, 0), box.Box);
                continue;
            }

            if (box.ClipsBackgroundToText)
            {
                textClippedBackgrounds.Add(new TextClippedInlineBackground(box, rect, isWhole ? box.Box.BorderRadius : RenderCornerRadii.Zero, displayList.Commands.Count));
            }

            PaintInlineBoxDecorations(displayList, box.Box, rect, borderWidths, isWhole, paintsBackground: !box.ClipsBackgroundToText);
        }

        static int Depth(InlineBox box)
        {
            var depth = 0;

            for (var current = box.Parent; current is not null; current = current.Parent)
            {
                depth++;
            }

            return depth;
        }
    }

    private static void PaintInlineBoxDecorations(DisplayList displayList, BoxStyle box, RenderRect rect, EdgeSizes borderWidths, bool isWhole, bool paintsBackground = true)
    {
        var radii = isWhole ? box.BorderRadius : RenderCornerRadii.Zero;

        if (paintsBackground)
        {
            PaintBackground(displayList, box.BackgroundPaint, rect.X, rect.Y, rect.Width, rect.Height, radii);
        }

        PaintBorder(displayList, box.BorderColor, rect.X, rect.Y, rect.Width, rect.Height, borderWidths, radii, box.BorderStyle);
    }

    /// <summary>
    /// Paints the decorations of an inline box on a line behind what marks them in a frame, for
    /// painting them again in another style (see LayoutSnapshot.TryRepaint).
    /// </summary>
    private static void PaintAnchoredInlineBox(DisplayList displayList, InlinePaintAnchorCommand anchor, BoxStyle box)
    {
        var decorations = new DisplayList();

        if (HasInlineDecorations(box))
        {
            PaintInlineBoxDecorations(decorations, box, anchor.Rect, new EdgeSizes(anchor.Border.Y, anchor.Border.Width, anchor.Border.Height, anchor.Border.X), anchor.IsWhole);
        }

        displayList.Add(anchor with { Count = decorations.Commands.Count });
        displayList.InsertRange(displayList.Commands.Count, decorations.Commands);
    }

    private static bool HasInlineDecorations(BoxStyle box) =>
        box.BorderWidth.Top > 0f || box.BorderWidth.Right > 0f || box.BorderWidth.Bottom > 0f || box.BorderWidth.Left > 0f ||
        box.Padding.Top > 0f || box.Padding.Right > 0f || box.Padding.Bottom > 0f || box.Padding.Left > 0f ||
        box.BackgroundPaint is not RenderColorPaint { Color.A: 0 };

    /// <summary>
    /// Inserts the backgrounds of the line's `background-clip: text` fragments, each masked by the
    /// glyphs painted on the line within its box (nested boxes and atomic inlines included), as
    /// <see cref="PaintBoxBackground"/> does for block boxes.
    /// </summary>
    private static void PaintTextClippedInlineBackgrounds(DisplayList displayList, List<TextClippedInlineBackground> backgrounds, List<(InlineBox? Box, int Start, int End)> paintedRuns, List<(int StartIndex, int Count)> negativeZIndexRanges)
    {
        if (backgrounds.Count == 0)
        {
            return;
        }

        // the glyphs are collected before anything is inserted, which would move the ranges
        var masked = new List<(int InsertIndex, DisplayList Commands)>(backgrounds.Count);

        foreach (var background in backgrounds)
        {
            var texts = new List<DrawTextCommand>();

            foreach (var (runBox, start, end) in paintedRuns)
            {
                if (!IsWithin(runBox, background.Box))
                {
                    continue;
                }

                for (var index = start; index < end; index++)
                {
                    if (displayList.Commands[index] is DrawTextCommand text)
                    {
                        texts.Add(text);
                    }
                }
            }

            var commands = new DisplayList();

            if (texts.Count > 0)
            {
                commands.PushMask([new RenderMaskLayer(new RenderTextMaskPaint(texts), background.Rect, background.Rect, false)]);
                PaintBackground(commands, background.Box.Box.BackgroundPaint, background.Rect.X, background.Rect.Y, background.Rect.Width, background.Rect.Height, background.Radii);
                commands.PopMask();
            }

            masked.Add((background.InsertIndex, commands));
        }

        // from the back, so the earlier insertion points stay where they are
        foreach (var (insertIndex, commands) in masked.OrderByDescending(static entry => entry.InsertIndex))
        {
            if (commands.Commands.Count > 0)
            {
                displayList.InsertRange(insertIndex, commands.Commands);

                // ranges of the line recorded by index move along
                for (var index = 0; index < negativeZIndexRanges.Count; index++)
                {
                    if (negativeZIndexRanges[index].StartIndex >= insertIndex)
                    {
                        negativeZIndexRanges[index] = (negativeZIndexRanges[index].StartIndex + commands.Commands.Count, negativeZIndexRanges[index].Count);
                    }
                }
            }
        }

        static bool IsWithin(InlineBox? box, InlineBox ancestor)
        {
            for (var current = box; current is not null; current = current.Parent)
            {
                if (ReferenceEquals(current, ancestor))
                {
                    return true;
                }
            }

            return false;
        }
    }

    // an out-of-flow box computes to a block, but in the flow it would be what it was declared as
    private static bool IsBlockLevelOutOfFlow(ElementRenderNode element, LayoutContext context)
    {
        var display = GetExplicitDeclarations(context, element.Ref)?.GetPropertyValue("display")?.Trim().ToLowerInvariant();
        return !string.IsNullOrEmpty(display) && !display.StartsWith("inline", StringComparison.Ordinal);
    }

    private static void LayoutOutOfFlowPieces(
        List<InlinePiece> linePieces,
        bool hasLineBox,
        float lineHeight,
        float contentX,
        float lineTop,
        float contentWidth,
        LayoutContext context,
        DisplayList displayList,
        float maxY,
        float containingHeight,
        float positionedContainingX,
        float positionedContainingY,
        float positionedContainingWidth,
        float positionedContainingHeight,
        PaintOrder paintOrder)
    {
        foreach (var piece in linePieces)
        {
            if (piece.Kind != InlinePieceKind.OutOfFlow || piece.IsFloat)
            {
                continue;
            }

            var rangeStart = displayList.Commands.Count;
            var staticCursorY = lineTop;
            var previousMarginBottom = MarginStrut.Zero;
            var suppressTopMargin = false;
            var localFloats = new FloatArea();
            var textIndentConsumed = false;
            // Where it would be in the flow: inline-level, where it is on the line; block-level, on
            // its own below what is on the line before it (CSS 2.1 §10.3.7, §10.6.4).
            var staticX = contentX;
            var isBlockLevel = IsBlockLevelOutOfFlow(piece.Element!, context);

            if (!isBlockLevel && hasLineBox)
            {
                staticX = piece.X;
            }
            else if (isBlockLevel && hasLineBox && linePieces.TakeWhile(other => !ReferenceEquals(other, piece)).Any(other => other.Kind is InlinePieceKind.Text or InlinePieceKind.Atomic && !other.Trimmed))
            {
                staticCursorY = lineTop + lineHeight;
            }

            var (blockX, blockY, blockWidth, blockHeight) = ResolveInlineContainingBlock(piece.Box, context) ??
                (positionedContainingX, positionedContainingY, positionedContainingWidth, positionedContainingHeight);

            LayoutNode(
                node: piece.Element!,
                containingX: staticX,
                containingY: lineTop,
                containingWidth: contentWidth,
                cursorY: ref staticCursorY,
                previousBlockMarginBottom: ref previousMarginBottom,
                suppressNextBlockTopMargin: ref suppressTopMargin,
                floats: localFloats,
                textIndentConsumed: ref textIndentConsumed,
                textStyle: piece.Style,
                context: context,
                displayList: displayList,
                maxY: maxY,
                containingHeight: containingHeight,
                positionedContainingX: blockX,
                positionedContainingY: blockY,
                positionedContainingWidth: blockWidth,
                positionedContainingHeight: blockHeight);
            paintOrder.Track(piece.Element!, displayList, rangeStart, context);
        }
    }

    /// <summary>
    /// The padding box of the nearest positioned inline box around a piece, as far as its lines
    /// are laid out already, if there is one.
    /// </summary>
    private static (float X, float Y, float Width, float Height)? ResolveInlineContainingBlock(InlineBox? inlineBox, LayoutContext context)
    {
        for (var box = inlineBox; box is not null; box = box.Parent)
        {
            if (box.BoundsRight >= box.BoundsLeft && box.BoundsBottom >= box.BoundsTop &&
                ActsAsContainingBlock(GetOrCreateStyleMap(context, box.Node.Ref, box.Node.ComputedStyle), 0f))
            {
                var border = box.Box.BorderWidth;
                return (box.BoundsLeft + border.Left, box.BoundsTop + border.Top,
                    Math.Max(0f, box.BoundsRight - box.BoundsLeft - border.Left - border.Right),
                    Math.Max(0f, box.BoundsBottom - box.BoundsTop - border.Top - border.Bottom));
            }
        }

        return null;
    }

    /// <summary>
    /// Measures an atomic inline by laying it out once into a scratch display list: its width is
    /// the authored one or, when <c>width</c> is auto, its shrink-to-fit width.
    /// </summary>
    private static AtomicInlineMeasurement MeasureAtomicInline(ElementRenderNode element, float containingWidth, RenderTextStyle inheritedStyle, LayoutContext context)
    {
        var styleMap = GetOrCreateStyleMap(context, element.Ref, element.ComputedStyle);
        var borderBoxWidth = ResolveShrinkToFitBorderBoxWidth(element, containingWidth, inheritedStyle, context, out var marginLeft, out var marginRight);
        var verticalAlign = styleMap.TryGetValue("vertical-align", out var verticalAlignValue)
            ? verticalAlignValue.Trim().ToLowerInvariant()
            : "baseline";

        var trial = TrialLayout(element, containingWidth, inheritedStyle, context, borderBoxWidth, isAtomicInline: true);

        if (trial.Metrics is not { } metrics)
        {
            return new AtomicInlineMeasurement(0f, 0f, 0f, 0f, 0f, 0f, 0f, verticalAlign);
        }

        var box = ResolveBoxStyle(styleMap, element.Ref);
        var marginBottom = ParseLength(styleMap, "margin-bottom", containingWidth, box.Margin.Bottom, allowAuto: false);
        var borderBoxOffsetY = Math.Max(0f, metrics.BorderBoxY);
        var outerHeight = borderBoxOffsetY + metrics.BorderBoxHeight + marginBottom;

        // The baseline of an inline-block is that of its last line box, unless it has none or
        // clips its overflow, in which case it is the bottom margin edge.
        var baseline = trial.LastBaselineY is { } lastBaseline && !ShouldClipOverflow(styleMap)
            ? Math.Clamp(lastBaseline, 0f, outerHeight)
            : outerHeight;

        // That of a flex or grid container comes from its first item.
        if (GetDisplay(styleMap)?.Trim().ToLowerInvariant() is "inline-flex" or "inline-grid" && ResolveFormControlKind(element) == FormControlKind.None)
        {
            baseline = ResolveItemsBaseline(element, trial, context) ?? outerHeight;
        }

        // A control without any text has its baseline where browsers define it, in its border box.
        if (ResolveControlBaseline(element, metrics.BorderBoxHeight) is { } controlBaseline)
        {
            baseline = borderBoxOffsetY + controlBaseline;
        }

        var fontSize = ParseLength(styleMap, "font-size", inheritedStyle.FontSize, inheritedStyle.FontSize, allowAuto: false);

        return new AtomicInlineMeasurement(
            metrics.BorderBoxWidth,
            metrics.BorderBoxHeight,
            marginLeft,
            marginRight,
            borderBoxOffsetY,
            marginBottom,
            baseline,
            verticalAlign,
            ParseVerticalAlignLength(verticalAlign, fontSize, fontSize * inheritedStyle.LineHeightMultiplier));
    }

    /// <summary>
    /// The baseline of a flex or grid container that was laid out for a trial: that of its first
    /// item, or the bottom edge of that item's border box when it has no line of text (CSS Flexbox
    /// 1 §8.5, CSS Grid 1 §10.7). Null without any item.
    /// </summary>
    private static float? ResolveItemsBaseline(ElementRenderNode element, (ElementLayoutMetrics? Metrics, float? LastBaselineY, float? FirstBaselineY, IReadOnlyDictionary<IElement, ElementLayoutMetrics> Laidout, float? AutoContentHeight) trial, LayoutContext context)
    {
        foreach (var child in OrderChildrenForLayout(element.Children, context))
        {
            switch (child)
            {
                case TextRenderNode text when !string.IsNullOrWhiteSpace(text.Ref.Data):
                    return trial.FirstBaselineY;
                case ElementRenderNode item when GeneratesBoxes(item) && !IsOutOfFlowPositioned(GetOrCreateStyleMap(context, item.Ref, item.ComputedStyle)):
                    if (!IsReplacedElement(item.Ref) && HoldsLineContent(item, context) && trial.FirstBaselineY is { } first)
                    {
                        return first;
                    }

                    return trial.Laidout.TryGetValue(item.Ref, out var metrics) ? metrics.BorderBoxY + metrics.BorderBoxHeight : null;
            }
        }

        return null;
    }

    // whether a line box will be somewhere in it
    private static bool HoldsLineContent(ElementRenderNode element, LayoutContext context) =>
        element.Children.Any(child => child switch
        {
            TextRenderNode text => !string.IsNullOrWhiteSpace(text.Ref.Data),
            ElementRenderNode inner when GeneratesBoxes(inner) && !IsOutOfFlowPositioned(GetOrCreateStyleMap(context, inner.Ref, inner.ComputedStyle)) =>
                IsReplacedElement(inner.Ref) || ResolveFormControlKind(inner) != FormControlKind.None || HoldsLineContent(inner, context),
            _ => false,
        });

    /// <summary>
    /// The baseline of a control that has no line of text giving it one, from the top of its
    /// border box, else null.
    /// </summary>
    private static float? ResolveControlBaseline(ElementRenderNode element, float borderBoxHeight) =>
        ResolveFormControlKind(element) switch
        {
            FormControlKind.Checkbox or FormControlKind.Radio or FormControlKind.Range or FormControlKind.Progress or FormControlKind.Meter or FormControlKind.Media => borderBoxHeight,
            FormControlKind.Color => Math.Max(0f, borderBoxHeight - 6f),
            FormControlKind.ListBox => Math.Max(0f, borderBoxHeight - 3f),
            FormControlKind.Button when string.Equals(element.Ref.LocalName, "button", StringComparison.OrdinalIgnoreCase) && ResolveFormControlLabel(FormControlKind.Button, element.Ref).Length == 0 => borderBoxHeight / 2f,
            _ => null,
        };

    /// <summary>
    /// How far a length or percentage of `vertical-align` raises an atomic inline (0 for a keyword).
    /// </summary>
    private static float ParseVerticalAlignLength(string value, float fontSize, float lineHeight)
    {
        float Parse(string number) => float.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0f;

        return value switch
        {
            _ when value.EndsWith("rem", StringComparison.Ordinal) => 0f,
            _ when value.EndsWith("px", StringComparison.Ordinal) => Parse(value[..^2]),
            _ when value.EndsWith("em", StringComparison.Ordinal) => Parse(value[..^2]) * fontSize,
            _ when value.EndsWith('%') => Parse(value[..^1]) / 100f * lineHeight,
            _ => 0f,
        };
    }

    /// <summary>
    /// What a trial layout of an element depends on: the style map it is laid out with (a
    /// container in a writing-mode system of its own swaps it), the space and style it gets,
    /// and how it is measured.
    /// </summary>
    private readonly record struct TrialLayoutKey(
        Dictionary<string, string> StyleMap,
        float ContainingWidth,
        RenderTextStyle InheritedStyle,
        float ForcedBorderBoxWidth,
        bool IsAtomicInline,
        bool IsFlexOrGridItem,
        float MaxY,
        bool IsHeightOnly,
        float PercentageBasisWidth);

    private readonly record struct TrialLayoutResult(
        ElementLayoutMetrics? Metrics,
        float? LastBaselineY,
        float? FirstBaselineY,
        IReadOnlyDictionary<IElement, ElementLayoutMetrics> Laidout,
        float? AutoContentHeight);

    /// <summary>
    /// A kept trial layout of an element, and the one kept before it for other inputs.
    /// </summary>
    private sealed class TrialLayoutEntry(TrialLayoutKey key)
    {
        public TrialLayoutKey Key { get; } = key;

        public TrialLayoutResult Result { get; set; }

        public TrialLayoutEntry? Next { get; set; }
    }

    /// <summary>
    /// Finds the kept trial layout of an element for these inputs (<paramref name="found"/>), or
    /// gives a new entry to keep the trial in when it runs inside another trial: only those are
    /// repeated by the layout around them. Nothing is kept inside a line-clamped box, whose
    /// lines are counted. Not inlined, so that the large inputs stay out of the frame of
    /// <see cref="TrialLayout"/>, which is on the stack once per nesting level.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static TrialLayoutEntry? FindTrialLayout(
        ElementRenderNode element,
        float containingWidth,
        in RenderTextStyle inheritedStyle,
        in LayoutContext context,
        float forcedBorderBoxWidth,
        bool isAtomicInline,
        bool isFlexOrGridItem,
        float maxY,
        bool isHeightOnly,
        float percentageBasisWidth,
        out bool found)
    {
        found = false;

        if (context.LineClampScopes.TryPeek(out _))
        {
            return null;
        }

        var key = new TrialLayoutKey(GetOrCreateStyleMap(context, element.Ref, element.ComputedStyle), containingWidth, inheritedStyle,
            forcedBorderBoxWidth, isAtomicInline, isFlexOrGridItem, maxY, isHeightOnly, percentageBasisWidth);

        for (var entry = context.TrialLayouts.GetValueOrDefault(element.Ref); entry is not null; entry = entry.Next)
        {
            if (entry.Key == key)
            {
                found = true;
                return entry;
            }
        }

        return s_trialDepth > 0 ? new TrialLayoutEntry(key) : null;
    }

    /// <summary>
    /// Lays out <paramref name="element"/> at the origin into a throwaway display list, capturing
    /// its own border box and the last text baseline painted inside it. Layout metrics recorded
    /// during the trial never reach a real <see cref="CaptureLayoutMetrics"/> capture. A flex or
    /// grid item is blockified and lays out its contents as a block of its own (e.g. a
    /// <c>&lt;span&gt;</c> item gets the height of its line boxes, not of its inline box).
    /// </summary>
    private static (ElementLayoutMetrics? Metrics, float? LastBaselineY, float? FirstBaselineY, IReadOnlyDictionary<IElement, ElementLayoutMetrics> Laidout, float? AutoContentHeight) TrialLayout(
        ElementRenderNode element,
        float containingWidth,
        RenderTextStyle inheritedStyle,
        LayoutContext context,
        float forcedBorderBoxWidth,
        bool isAtomicInline,
        bool isFlexOrGridItem = false,
        float maxY = float.MaxValue,
        bool isHeightOnly = false,
        float percentageBasisWidth = float.NaN)
    {
        // A trial is laid out on its own (at the origin, with floats, positioned and sticky boxes
        // of its own), so the same inputs give the same result within a render. Without reusing
        // it, nested trials (cells of nested tables, nested inline-blocks) lay out every level
        // again for each level above it (see FindTrialLayout).
        var entry = FindTrialLayout(element, containingWidth, inheritedStyle, context, forcedBorderBoxWidth, isAtomicInline, isFlexOrGridItem, maxY, isHeightOnly, percentageBasisWidth, out var found);

        if (found)
        {
            var cached = entry!.Result;
            return (cached.Metrics, cached.LastBaselineY, cached.FirstBaselineY, cached.Laidout, cached.AutoContentHeight);
        }

        var pass = s_layoutPass.Value;
        // a trial asking for more (e.g., the baseline of an inline-block) needs all of its boxes
        var wasHeightOnly = s_measuringHeightOnly;
        s_measuringHeightOnly = isHeightOnly;
        var capture = new LayoutCapture();
        var previous = s_layoutCapture.Value;
        s_layoutCapture.Value = capture;

        s_trialDepth++;

        if (pass is not null)
        {
            pass.Metrics.TrialLayouts++;
        }

        // a trial is laid out elsewhere, so its lines are no column break candidates
        var previousColumnBreaks = s_columnBreakCapture.Value;
        s_columnBreakCapture.Value = null;

        // a trial must not use up the lines of a clamped box it is measured in
        var lineClamp = context.LineClampScopes.TryPeek(out var scope) ? scope : null;

        if (lineClamp is not null)
        {
            context.LineClampScopes.Push(lineClamp.Clone());
        }

        // the sticky boxes of a trial are never placed
        context.StickyFlows.Push([]);
        // nor is anything of it held back by what is around it, which is laid out for real
        context.PositionedScopes.Push(new PositionedScope(element, IsBarrier: true));

        try
        {
            var cursorY = 0f;
            var previousMarginBottom = MarginStrut.Zero;
            var suppressTopMargin = false;
            var localFloats = new FloatArea();
            var textIndentConsumed = false;

            LayoutNode(
                node: element,
                containingX: 0f,
                containingY: 0f,
                containingWidth: containingWidth,
                cursorY: ref cursorY,
                previousBlockMarginBottom: ref previousMarginBottom,
                suppressNextBlockTopMargin: ref suppressTopMargin,
                floats: localFloats,
                textIndentConsumed: ref textIndentConsumed,
                textStyle: inheritedStyle,
                context: context,
                displayList: new DisplayList { Fonts = context.Fonts },
                maxY: maxY,
                forcedBorderBoxWidth: forcedBorderBoxWidth,
                isAtomicInline: isAtomicInline,
                isFlexItem: isFlexOrGridItem,
                percentageBasisWidth: percentageBasisWidth);

            var snapshot = capture.Snapshot();
            var result = new TrialLayoutResult(snapshot.TryGetValue(element.Ref, out var metrics) ? metrics : null, capture.LastBaselineY, capture.FirstBaselineY, snapshot, capture.AutoContentHeights.TryGetValue(element.Ref, out var autoHeight) ? autoHeight : null);

            if (entry is not null)
            {
                entry.Result = result;
                entry.Next = context.TrialLayouts.GetValueOrDefault(element.Ref);
                context.TrialLayouts[element.Ref] = entry;
            }

            return (result.Metrics, result.LastBaselineY, result.FirstBaselineY, result.Laidout, result.AutoContentHeight);
        }
        finally
        {
            s_trialDepth--;
            s_measuringHeightOnly = wasHeightOnly;
            context.PositionedScopes.Pop();
            s_layoutCapture.Value = previous;
            s_columnBreakCapture.Value = previousColumnBreaks;

            context.StickyFlows.Pop();

            if (lineClamp is not null)
            {
                context.LineClampScopes.Pop();
            }
        }
    }

    /// <summary>
    /// Notes the baseline of a line of text that was just laid out, so a trial layout of an
    /// inline-block can find the baseline it aligns with.
    /// </summary>
    private static void RecordTextBaseline(float baselineY)
    {
        if (s_layoutCapture.Value is { } capture)
        {
            capture.LastBaselineY = baselineY;
            capture.FirstBaselineY ??= baselineY;
        }
    }

    /// <summary>
    /// Keeps the baselines noted so far while an out-of-flow box is laid out: its lines are no
    /// part of the lines its container aligns by (an inline-block's baseline is that of its last
    /// in-flow line box, CSS 2.1 §10.8.1).
    /// </summary>
    private readonly struct BaselineScope : IDisposable
    {
        private readonly LayoutCapture? _capture;
        private readonly float? _firstBaselineY;
        private readonly float? _lastBaselineY;

        private BaselineScope(LayoutCapture capture)
        {
            _capture = capture;
            _firstBaselineY = capture.FirstBaselineY;
            _lastBaselineY = capture.LastBaselineY;
        }

        public static BaselineScope Begin() => s_layoutCapture.Value is { } capture ? new BaselineScope(capture) : default;

        public void Dispose()
        {
            if (_capture is not null)
            {
                _capture.FirstBaselineY = _firstBaselineY;
                _capture.LastBaselineY = _lastBaselineY;
            }
        }
    }

    /// <summary>
    /// The border-box width of a box whose <c>width</c> is auto but which must not simply fill its
    /// container (inline-blocks, floats, absolutely positioned boxes): its authored width when it
    /// has one, else <c>min(max(min-content, available), max-content)</c>.
    /// </summary>
    private static float ResolveShrinkToFitBorderBoxWidth(ElementRenderNode element, float containingWidth, RenderTextStyle inheritedStyle, LayoutContext context, out float marginLeft, out float marginRight)
    {
        var styleMap = GetOrCreateStyleMap(context, element.Ref, element.ComputedStyle);
        var formControlKind = ResolveFormControlKind(element);
        var textStyle = ResolveTextStyle(styleMap, inheritedStyle, context);

        if (formControlKind != FormControlKind.None)
        {
            ApplyFormControlDefaults(formControlKind, element.Ref, styleMap, textStyle, context);
        }

        if (IsTableDisplay(styleMap))
        {
            GetTableStructure(element, context);
        }

        var box = ResolveBoxStyle(styleMap, element.Ref);
        marginLeft = ParseLength(styleMap, "margin-left", containingWidth, 0f, allowAuto: true);
        marginRight = ParseLength(styleMap, "margin-right", containingWidth, 0f, allowAuto: true);
        marginLeft = float.IsNaN(marginLeft) ? 0f : marginLeft;
        marginRight = float.IsNaN(marginRight) ? 0f : marginRight;

        var paddingLeft = ParseLength(styleMap, "padding-left", containingWidth, box.Padding.Left, allowAuto: false);
        var paddingRight = ParseLength(styleMap, "padding-right", containingWidth, box.Padding.Right, allowAuto: false);
        var horizontalExtras = box.BorderWidth.Left + box.BorderWidth.Right + paddingLeft + paddingRight;
        var authored = ResolveAuthoredDimension(styleMap, "width", containingWidth, float.NaN, horizontalExtras);
        float contentWidth;

        if (!float.IsNaN(authored))
        {
            contentWidth = authored;
        }
        else if (GetContentSizeKeyword(styleMap, "width") is "min-content" or "max-content" && !IsReplacedElement(element.Ref))
        {
            var contentWidths = ComputeContentIntrinsicWidths(element, textStyle, containingWidth, context);
            contentWidth = GetContentSizeKeyword(styleMap, "width") == "min-content" ? contentWidths.Min : contentWidths.Max;
        }
        else if (TryResolveReplacedContentWidth(element, styleMap, containingWidth, out var replacedWidth))
        {
            contentWidth = replacedWidth;
        }
        else
        {
            var intrinsic = ComputeContentIntrinsicWidths(element, textStyle, containingWidth, context);
            var available = Math.Max(0f, containingWidth - marginLeft - marginRight - horizontalExtras);
            contentWidth = Math.Min(Math.Max(intrinsic.Min, available), intrinsic.Max);
        }

        contentWidth = ClampToMinMaxWidth(styleMap, contentWidth, containingWidth, horizontalExtras);
        return contentWidth + horizontalExtras;
    }

    /// <summary>
    /// The used width of a replaced element (<c>&lt;img&gt;</c>, inline <c>&lt;svg&gt;</c>), which
    /// comes from its natural size when no width is authored.
    /// </summary>
    /// <summary>
    /// The style of a box for its intrinsic size: percentages of its width would refer to the very
    /// size being computed, so they count as auto (and none), e.g. an image with <c>width: 100%</c>
    /// in a shrink-to-fit box contributes its natural width, not the width of the containing block.
    /// </summary>
    private static Dictionary<string, string> WithoutPercentageWidths(Dictionary<string, string> styleMap)
    {
        var hasPercentageWidth = styleMap.TryGetValue("width", out var width) && IsPercentageValue(width);
        var hasPercentageMaxWidth = styleMap.TryGetValue("max-width", out var maxWidth) && IsPercentageValue(maxWidth);
        var hasPercentageMinWidth = styleMap.TryGetValue("min-width", out var minWidth) && IsPercentageValue(minWidth);

        if (!hasPercentageWidth && !hasPercentageMaxWidth && !hasPercentageMinWidth)
        {
            return styleMap;
        }

        var intrinsicStyle = new Dictionary<string, string>(styleMap, styleMap.Comparer);

        if (hasPercentageWidth)
        {
            intrinsicStyle.Remove("width");
        }

        if (hasPercentageMaxWidth)
        {
            intrinsicStyle.Remove("max-width");
        }

        if (hasPercentageMinWidth)
        {
            intrinsicStyle.Remove("min-width");
        }

        return intrinsicStyle;
    }

    private static bool TryResolveReplacedContentWidth(ElementRenderNode element, Dictionary<string, string> styleMap, float containingWidth, out float width)
    {
        width = 0f;

        if (!IsReplacedElement(element.Ref) ||
            !TryResolveReplacedElementImage(element, styleMap, containingWidth, 0f, 0f, out _, out var imageRect, out var objectFitClip, isPlaced: false))
        {
            return false;
        }

        width = objectFitClip?.Width ?? imageRect.Width;
        return true;
    }

    /// <summary>
    /// An auto content height within <c>min-height</c> and <c>max-height</c>, as LayoutElement
    /// clamps it once the content is laid out.
    /// </summary>
    private static float ClampToMinMaxHeight(Dictionary<string, string> styleMap, float contentHeight, float heightReference, float verticalExtras)
    {
        // max-height first, then min-height, which wins over it (CSS 2.1, 10.7)
        var maxHeight = ResolveAuthoredDimension(styleMap, "max-height", heightReference, float.NaN, verticalExtras);
        contentHeight = float.IsNaN(maxHeight) ? contentHeight : Math.Min(contentHeight, maxHeight);
        return Math.Max(contentHeight, ResolveAuthoredDimension(styleMap, "min-height", heightReference, 0f, verticalExtras));
    }

    private static float ClampToMinMaxWidth(Dictionary<string, string> styleMap, float contentWidth, float containingWidth, float horizontalExtras)
    {
        var maxWidth = ResolveAuthoredDimension(styleMap, "max-width", containingWidth, float.NaN, horizontalExtras);
        var minWidth = ResolveAuthoredDimension(styleMap, "min-width", containingWidth, float.NaN, horizontalExtras);

        if (!float.IsNaN(maxWidth))
        {
            contentWidth = Math.Min(contentWidth, maxWidth);
        }

        if (!float.IsNaN(minWidth))
        {
            contentWidth = Math.Max(contentWidth, minWidth);
        }

        return Math.Max(0f, contentWidth);
    }

    /// <summary>
    /// The min-content and max-content widths of a box.
    /// </summary>
    private readonly record struct IntrinsicWidths(float Min, float Max)
    {
        public static IntrinsicWidths Zero => new(0f, 0f);
    }

    /// <summary>
    /// The min-content/max-content contribution of an element to its parent: its content's
    /// intrinsic widths (or its authored width) plus its horizontal border, padding and margins.
    /// </summary>
    private static IntrinsicWidths ComputeOuterIntrinsicWidths(ElementRenderNode element, RenderTextStyle inheritedStyle, float percentageBase, LayoutContext context)
    {
        var widths = ComputeElementContribution(element, inheritedStyle, percentageBase, context);

        if (s_layoutPass.Value is { } pass)
        {
            pass.Contributions[element.Ref] = (percentageBase, widths);
        }

        return widths;
    }

    private static IntrinsicWidths ComputeElementContribution(ElementRenderNode element, RenderTextStyle inheritedStyle, float percentageBase, LayoutContext context)
    {
        if (!GeneratesBoxes(element))
        {
            return IntrinsicWidths.Zero;
        }

        var formControlKind = ResolveFormControlKind(element);

        var styleMap = GetOrCreateStyleMap(context, element.Ref, element.ComputedStyle);

        if (IsOutOfFlowPositioned(styleMap))
        {
            return IntrinsicWidths.Zero;
        }

        var textStyle = ResolveTextStyle(styleMap, inheritedStyle, context);

        if (formControlKind != FormControlKind.None)
        {
            ApplyFormControlDefaults(formControlKind, element.Ref, styleMap, textStyle, context);
        }

        if (IsTableDisplay(styleMap))
        {
            // Resolves a collapsed table's borders before its box is read.
            GetTableStructure(element, context);
        }

        var box = ResolveBoxStyle(styleMap, element.Ref);
        var marginLeft = ParseLength(styleMap, "margin-left", percentageBase, 0f, allowAuto: true);
        var marginRight = ParseLength(styleMap, "margin-right", percentageBase, 0f, allowAuto: true);
        var horizontalExtras = box.BorderWidth.Left + box.BorderWidth.Right +
                               ParseLength(styleMap, "padding-left", percentageBase, box.Padding.Left, allowAuto: false) +
                               ParseLength(styleMap, "padding-right", percentageBase, box.Padding.Right, allowAuto: false);
        var margins = (float.IsNaN(marginLeft) ? 0f : marginLeft) + (float.IsNaN(marginRight) ? 0f : marginRight);
        // A percentage width would refer to the very size being computed, so it counts as auto in
        // an intrinsic contribution.
        var authored = styleMap.TryGetValue("width", out var rawWidth) && IsPercentageValue(rawWidth)
            ? float.NaN
            : ResolveAuthoredDimension(styleMap, "width", percentageBase, float.NaN, horizontalExtras);
        IntrinsicWidths content;

        if (!float.IsNaN(authored))
        {
            content = new IntrinsicWidths(authored, authored);
        }
        else if (HasRatioOnly(element.Ref) && IsReplacedElement(element.Ref))
        {
            // its width is the one of its containing block, which is the size being computed
            content = new IntrinsicWidths(0f, 0f);
        }
        else if (TryResolveReplacedContentWidth(element, WithoutPercentageWidths(styleMap), percentageBase, out var replacedWidth))
        {
            // with a percentage width or max-width, a replaced element can shrink to nothing,
            // e.g. an image with width: 100% in a 1fr grid track (compressible replaced
            // elements, CSS Sizing 3 §5.2.2), while it prefers its natural size
            var isCompressible = (rawWidth is not null && IsPercentageValue(rawWidth)) ||
                (styleMap.TryGetValue("max-width", out var rawMaxWidth) && IsPercentageValue(rawMaxWidth));
            content = new IntrinsicWidths(isCompressible ? 0f : replacedWidth, replacedWidth);
        }
        else if (formControlKind is FormControlKind.TextLike or FormControlKind.TextArea)
        {
            // a percentage width: a text field can shrink to nothing, but it still prefers its
            // default size (compressible replaced elements, CSS Sizing 3 §5.2.2)
            content = new IntrinsicWidths(0f, ResolveTextControlWidth(formControlKind, element.Ref, styleMap, textStyle, context));
        }
        else
        {
            content = ComputeContentIntrinsicWidths(element, textStyle, percentageBase, context);

            // a keyword settles which of its intrinsic widths it has
            content = GetContentSizeKeyword(styleMap, "width") switch
            {
                "min-content" => new IntrinsicWidths(content.Min, content.Min),
                "max-content" => new IntrinsicWidths(content.Max, content.Max),
                _ => content,
            };
        }

        var intrinsicStyleMap = styleMap;

        if (styleMap.TryGetValue("min-width", out var rawMinWidth) && IsPercentageValue(rawMinWidth))
        {
            // A percentage min-width depends on the containing size being computed, so it is auto
            // in an intrinsic contribution.
            intrinsicStyleMap = new Dictionary<string, string>(styleMap, styleMap.Comparer);
            intrinsicStyleMap.Remove("min-width");
        }

        var min = ClampToMinMaxWidth(intrinsicStyleMap, content.Min, percentageBase, horizontalExtras);
        var max = ClampToMinMaxWidth(intrinsicStyleMap, content.Max, percentageBase, horizontalExtras);
        return new IntrinsicWidths(min + horizontalExtras + margins, Math.Max(min, max) + horizontalExtras + margins);
    }

    /// <summary>
    /// The intrinsic widths of an element's content: the widest unbreakable piece (min-content)
    /// and the widest line it produces without any soft wrapping (max-content).
    /// </summary>
    private static IntrinsicWidths ComputeContentIntrinsicWidths(ElementRenderNode element, RenderTextStyle textStyle, float percentageBase, LayoutContext context)
    {
        // a deep subtree is left out once the stack runs low (see LayoutNode)
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            return new IntrinsicWidths(0f, 0f);
        }

        var widths = ApplyColumnIntrinsicWidths(
            GetOrCreateStyleMap(context, element.Ref, element.ComputedStyle),
            ComputeElementContentWidths(element, textStyle, percentageBase, context),
            textStyle.FontSize);

        if (s_layoutPass.Value is { } pass)
        {
            pass.ContentWidths[element.Ref] = (percentageBase, widths);
        }

        return widths;
    }

    /// <summary>
    /// The intrinsic widths of a multi-column container, as Blink computes them: a column is at
    /// least as wide as `column-width` at max-content, and there are `column-count` of them (one
    /// when only `column-width` is given) with their gaps; e.g. a footer menu with
    /// `column-width: 300px` in a row flexbox is 300px wide, not as wide as its longest link.
    /// </summary>
    private static IntrinsicWidths ApplyColumnIntrinsicWidths(Dictionary<string, string> styleMap, IntrinsicWidths widths, float fontSize)
    {
        var count = styleMap.TryGetValue("column-count", out var countValue) &&
                    int.TryParse(countValue.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCount) &&
                    parsedCount > 0
            ? parsedCount
            : 0;
        var width = styleMap.TryGetValue("column-width", out var widthValue)
            ? ParseLengthValue(widthValue, float.NaN, allowAuto: true)
            : float.NaN;
        var hasWidth = !float.IsNaN(width) && width > 0f;

        if (count == 0 && !hasWidth)
        {
            return widths;
        }

        var min = widths.Min;
        var max = hasWidth ? Math.Max(widths.Max, width) : widths.Max;
        var columns = Math.Max(1, count);

        if (columns > 1)
        {
            // `column-gap: normal` is 1em for multi-column containers
            var gap = fontSize;

            if (styleMap.TryGetValue("column-gap", out var gapValue) && !string.Equals(gapValue.Trim(), "normal", StringComparison.OrdinalIgnoreCase))
            {
                var parsedGap = ParseLengthValue(gapValue, float.NaN, allowAuto: false);
                gap = float.IsNaN(parsedGap) ? gap : Math.Max(0f, parsedGap);
            }

            min = (min * columns) + (gap * (columns - 1));
            max = (max * columns) + (gap * (columns - 1));
        }

        return new IntrinsicWidths(min, Math.Max(min, max));
    }

    private static IntrinsicWidths ComputeElementContentWidths(ElementRenderNode element, RenderTextStyle textStyle, float percentageBase, LayoutContext context)
    {
        var styleMap = GetOrCreateStyleMap(context, element.Ref, element.ComputedStyle);
        var children = OrderChildrenForPainting(element.Children, context).ToList();
        var formControlKind = ResolveFormControlKind(element);

        if (element.Ref is not IPseudoElement &&
            (HidesChildren(element.Ref) ||
             PaintsOwnContent(formControlKind)))
        {
            children = [];
        }

        if (IsTableDisplay(styleMap))
        {
            return ComputeTableIntrinsicWidths(element, styleMap, textStyle, percentageBase, context);
        }

        // An orthogonal flow is as wide as its content's block size.
        if (IsVerticalMode(textStyle.WritingMode) != IsVerticalMode(textStyle.FlowMode) && formControlKind == FormControlKind.None &&
            !IsReplacedElement(element.Ref))
        {
            var blockSize = MeasureOrthogonalBlockSize(element, styleMap, textStyle, percentageBase, context);
            return new IntrinsicWidths(blockSize, blockSize);
        }

        if (formControlKind == FormControlKind.Button)
        {
            // A button's label is painted by PaintFormControl rather than laid out as children.
            var label = ResolveFormControlLabel(formControlKind, element.Ref);
            var labelWidth = label.Length > 0 ? MeasureTextWidth(context, label, textStyle) : 0f;
            return new IntrinsicWidths(labelWidth, labelWidth);
        }

        if (IsGridContainer(styleMap) && TryComputeGridIntrinsicWidths(element, styleMap, textStyle, percentageBase, context, out var gridWidths))
        {
            return gridWidths;
        }

        if (IsFlexContainer(styleMap) && !(GetFlexDirection(styleMap) ?? string.Empty).StartsWith("column", StringComparison.OrdinalIgnoreCase))
        {
            // A row flex container lays its items side by side.
            var min = 0f;
            var max = 0f;
            var wraps = !string.Equals(GetFlexWrap(styleMap), "nowrap", StringComparison.OrdinalIgnoreCase);
            // `column-gap` or the `gap` shorthand; percentage gaps contribute nothing here.
            var gap = ResolveColumnGap(styleMap, 0f) ?? 0f;
            var itemCount = 0;

            foreach (var child in children)
            {
                var item = child switch
                {
                    ElementRenderNode childElement => ComputeOuterIntrinsicWidths(childElement, textStyle, percentageBase, context),
                    // a run of text nodes is one anonymous item, as when laid out
                    TextRenderNode textNode when !ContinuesTextRun(textNode.Ref) && GetTextRunData(textNode.Ref) is var runData &&
                        !IsCollapsibleWhiteSpaceOnly(runData) => ComputeTextIntrinsicWidths(runData, textStyle, context, out _),
                    _ => IntrinsicWidths.Zero,
                };

                if (item.Max <= 0f)
                {
                    continue;
                }

                min = wraps ? Math.Max(min, item.Min) : min + item.Min;
                max += item.Max;
                itemCount++;
            }

            var gaps = Math.Max(0, itemCount - 1) * (float.IsNaN(gap) ? 0f : gap);
            return new IntrinsicWidths(wraps ? min : min + gaps, max + gaps);
        }

        var resultMin = 0f;
        var resultMax = 0f;
        var lineMax = 0f;
        var lineHasContent = false;
        // A collapsible space only counts between two pieces of content of a line, never at its
        // start or end, and a run of them across elements is one space (CSS Text 3 §4.1).
        var pendingSpace = 0f;

        void FlushLine()
        {
            resultMax = Math.Max(resultMax, lineMax);
            lineMax = 0f;
            lineHasContent = false;
            pendingSpace = 0f;
        }

        void AddContent(float width)
        {
            lineMax += pendingSpace + width;
            pendingSpace = 0f;
            lineHasContent = true;
        }

        void AccumulateInline(IRenderNode node, RenderTextStyle style)
        {
            switch (node)
            {
                case TextRenderNode textNode:
                {
                    var data = textNode.Ref.Data;

                    if (data.Length == 0)
                    {
                        break;
                    }

                    var collapses = style.WhiteSpace is WhiteSpaceMode.Normal or WhiteSpaceMode.Nowrap or WhiteSpaceMode.PreLine;
                    var spaceWidth = collapses ? MeasureTextWidth(context, " ", style) + style.WordSpacing : 0f;

                    // of a run of spaces the first one stays (with its font)
                    if (collapses && IsCollapsibleWhiteSpace(data[0]) && lineHasContent && pendingSpace == 0f)
                    {
                        pendingSpace = spaceWidth;
                    }

                    if (collapses && IsCollapsibleWhiteSpaceOnly(data))
                    {
                        break;
                    }

                    var widths = ComputeTextIntrinsicWidths(data, style, context, out var forcedLines);

                    for (var index = 0; index < forcedLines.Count; index++)
                    {
                        if (index > 0)
                        {
                            FlushLine();
                        }

                        AddContent(forcedLines[index]);
                    }

                    if (collapses && IsCollapsibleWhiteSpace(data[^1]))
                    {
                        pendingSpace = spaceWidth;
                    }

                    resultMin = Math.Max(resultMin, widths.Min);
                    break;
                }
                case ElementRenderNode child:
                {
                    if (!GeneratesBoxes(child))
                    {
                        break;
                    }

                    if (string.Equals(child.Ref.LocalName, "br", StringComparison.OrdinalIgnoreCase))
                    {
                        FlushLine();
                        break;
                    }

                    var childStyleMap = GetOrCreateStyleMap(context, child.Ref, child.ComputedStyle);

                    if (IsOutOfFlowPositioned(childStyleMap))
                    {
                        break;
                    }

                    var isInline = IsInlineLevelElement(child, childStyleMap);

                    if (ResolveBrokenImageText(child, childStyleMap) is { } brokenImageText)
                    {
                        AddContent(BrokenImageIconSize + MeasureTextWidth(context, brokenImageText, style));
                        break;
                    }

                    if (isInline && !IsAtomicInlineElement(child, childStyleMap))
                    {
                        var childStyle = ResolveTextStyle(childStyleMap, style, context);
                        var childBox = ResolveBoxStyle(childStyleMap, child.Ref);
                        lineMax += childBox.BorderWidth.Left + childBox.BorderWidth.Right + childBox.Padding.Left + childBox.Padding.Right;

                        foreach (var grandChild in child.Children)
                        {
                            AccumulateInline(grandChild, childStyle);
                        }

                        break;
                    }

                    var outer = ComputeOuterIntrinsicWidths(child, style, percentageBase, context);

                    if (isInline)
                    {
                        AddContent(outer.Max);
                    }
                    else if (IsFloated(childStyleMap))
                    {
                        // a float has its place on the line next to what is around it
                        AddContent(outer.Max);
                        resultMin = Math.Max(resultMin, outer.Min);
                    }
                    else
                    {
                        // Block-level children sit on lines of their own.
                        FlushLine();
                        resultMax = Math.Max(resultMax, outer.Max);
                    }

                    resultMin = Math.Max(resultMin, outer.Min);
                    break;
                }
            }
        }

        foreach (var child in children)
        {
            AccumulateInline(child, textStyle);
        }

        FlushLine();
        return new IntrinsicWidths(resultMin, Math.Max(resultMin, resultMax));
    }

    /// <summary>
    /// The intrinsic widths of one text node, plus the max-content width of each line its
    /// preserved newlines force.
    /// </summary>
    /// <summary>
    /// The intrinsic widths of a grid with several columns: the sum of its columns, a fixed one
    /// as wide as its size, any other as wide as the items placed in it alone (by a named area,
    /// grid-column or in order), plus the gaps between them.
    /// </summary>
    private static bool TryComputeGridIntrinsicWidths(ElementRenderNode element, Dictionary<string, string> styleMap, RenderTextStyle textStyle, float percentageBase, LayoutContext context, out IntrinsicWidths widths)
    {
        widths = IntrinsicWidths.Zero;
        var items = FlattenDisplayContents(element.Children, context).OfType<ElementRenderNode>().ToList();
        var columns = ParseGridTrackListStructured(styleMap.GetValueOrDefault("grid-template-columns") ?? string.Empty, percentageBase, 0f, items.Count);
        var areas = ParseGridTemplateAreas(styleMap.GetValueOrDefault("grid-template-areas"));
        var columnCount = Math.Max(columns.Count, areas.Count > 0 ? areas.Values.Max(area => area.Column + area.ColumnSpan) : 0);

        if (columnCount < 2)
        {
            return false;
        }

        var min = new float[columnCount];
        var max = new float[columnCount];
        var nextColumn = 0;

        foreach (var item in items)
        {
            var itemStyle = GetOrCreateStyleMap(context, item.Ref, item.ComputedStyle);

            if (string.Equals(itemStyle.GetValueOrDefault("display"), "none", StringComparison.OrdinalIgnoreCase) || IsOutOfFlowPositioned(itemStyle))
            {
                continue;
            }

            GridPlacement placement;

            if (itemStyle.TryGetValue("grid-area", out var areaName) && areas.TryGetValue(areaName.Trim().Trim('"', '\''), out var area))
            {
                placement = new GridPlacement(area.Column, area.ColumnSpan);
            }
            else if (HasGridPlacement(itemStyle, "grid-column"))
            {
                placement = ResolveGridPlacementFromMap(itemStyle, "grid-column", 0);
            }
            else
            {
                placement = new GridPlacement(nextColumn, 1);
                nextColumn = (nextColumn + 1) % columnCount;
            }

            // spanning items are left to the layout, which grows their tracks
            if (placement.Span == 1 && placement.LineIndex >= 0 && placement.LineIndex < columnCount)
            {
                var itemWidths = ComputeOuterIntrinsicWidths(item, textStyle, percentageBase, context);
                min[placement.LineIndex] = Math.Max(min[placement.LineIndex], itemWidths.Min);
                max[placement.LineIndex] = Math.Max(max[placement.LineIndex], itemWidths.Max);
            }
        }

        for (var index = 0; index < columns.Count && index < columnCount; index++)
        {
            if (columns[index].Kind == GridTrackSizeKind.Fixed)
            {
                min[index] = max[index] = columns[index].Pixels;
            }
        }

        var gap = ResolveColumnGap(styleMap, 0f) ?? 0f;
        var gaps = (columnCount - 1) * (float.IsNaN(gap) ? 0f : gap);
        widths = new IntrinsicWidths(min.Sum() + gaps, max.Sum() + gaps);
        return true;
    }

    private static IntrinsicWidths ComputeTextIntrinsicWidths(string data, RenderTextStyle style, LayoutContext context, out List<float> forcedLines)
    {
        forcedLines = [];
        var collapses = style.WhiteSpace is WhiteSpaceMode.Normal or WhiteSpaceMode.Nowrap or WhiteSpaceMode.PreLine;
        var text = ExpandTabs(context, ApplyTextTransform(NormalizeWhitespace(data, style.WhiteSpace), style.TextTransform, previousEndsWord: false), style);
        var spaceWidth = MeasureTextWidth(context, " ", style) + style.WordSpacing;

        if (text.Trim().Length == 0)
        {
            // A collapsible space between two inline elements still separates them.
            var width = collapses && data.Length > 0 ? spaceWidth : MeasureTextWidth(context, text, style);
            forcedLines.Add(width);
            return new IntrinsicWidths(0f, width);
        }

        var noWrap = IsNoWrapWhiteSpace(style.WhiteSpace);
        var min = 0f;
        var max = 0f;
        var paragraphs = text.Split('\n');

        for (var paragraphIndex = 0; paragraphIndex < paragraphs.Length; paragraphIndex++)
        {
            var paragraph = paragraphs[paragraphIndex];
            var words = paragraph.Split(' ');
            var paragraphWidth = 0f;
            // spaces at the edges and in a row have no words on both sides to measure them with
            var keepsSpaces = Array.IndexOf(words, string.Empty) >= 0;

            if (keepsSpaces)
            {
                paragraphWidth = MeasureTextWidth(context, paragraph, style) + (CountSpaces(paragraph) * style.WordSpacing);
            }

            for (var index = 0; index < words.Length; index++)
            {
                var wordWidth = words[index].Length > 0 ? MeasureTextWidth(context, words[index], style) : 0f;

                if (!keepsSpaces)
                {
                    paragraphWidth += wordWidth + (index > 0 ? MeasureSpaceBetween(context, StripSoftHyphens(words[index - 1]), StripSoftHyphens(words[index]), style) : 0f);
                }

                if (style.WordBreak == WordBreakMode.BreakAll || style.OverflowWrap == OverflowWrapMode.BreakWord)
                {
                    foreach (var rune in words[index].EnumerateRunes())
                    {
                        min = Math.Max(min, MeasureTextWidth(context, rune.ToString(), style));
                    }
                }
                else if (style.Hyphens != HyphensMode.None && words[index].Contains(SoftHyphen))
                {
                    // Every syllable but the last ends at a soft hyphen and carries the hyphen.
                    var syllables = words[index].Split(SoftHyphen);

                    for (var syllable = 0; syllable < syllables.Length; syllable++)
                    {
                        var piece = syllable < syllables.Length - 1 ? syllables[syllable] + HyphenText : syllables[syllable];
                        min = Math.Max(min, MeasureTextWidth(context, piece, style));
                    }
                }
                else
                {
                    min = Math.Max(min, wordWidth);
                }
            }

            // NormalizeWhitespace trims a collapsed text node; whether its leading and trailing
            // spaces separate it from neighbouring content is up to the line holding it.
            forcedLines.Add(paragraphWidth);
            max = Math.Max(max, paragraphWidth);
        }

        return new IntrinsicWidths(noWrap ? max : min, max);
    }

    /// <summary>
    /// The CSS <c>text-transform</c> keywords this renderer applies.
    /// </summary>
    private enum TextTransformMode
    {
        None,
        Uppercase,
        Lowercase,
        Capitalize,
    }

    private static TextTransformMode ParseTextTransform(Dictionary<string, string> styleMap, TextTransformMode inherited)
    {
        if (!styleMap.TryGetValue("text-transform", out var value) || string.IsNullOrWhiteSpace(value))
        {
            return inherited;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "uppercase" => TextTransformMode.Uppercase,
            "lowercase" => TextTransformMode.Lowercase,
            "capitalize" => TextTransformMode.Capitalize,
            _ => TextTransformMode.None,
        };
    }

    /// <summary>
    /// <c>word-spacing</c> adds extra space to every space character; <c>normal</c> is zero.
    /// </summary>
    private static float ParseWordSpacing(Dictionary<string, string> styleMap, float fontSize, float inherited)
    {
        if (!styleMap.TryGetValue("word-spacing", out var value) || string.IsNullOrWhiteSpace(value))
        {
            return inherited;
        }

        var trimmed = value.Trim();

        if (string.Equals(trimmed, "normal", StringComparison.OrdinalIgnoreCase))
        {
            return 0f;
        }

        if (trimmed.EndsWith("em", StringComparison.OrdinalIgnoreCase) && !trimmed.EndsWith("rem", StringComparison.OrdinalIgnoreCase) &&
            float.TryParse(trimmed[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var ems))
        {
            return ems * fontSize;
        }

        var parsed = ParseLengthValue(trimmed, float.NaN, allowAuto: false);
        return float.IsNaN(parsed) ? inherited : parsed;
    }

    /// <summary>
    /// Applies <c>text-transform</c>. <c>capitalize</c> upper-cases the first letter of every
    /// word; <paramref name="previousEndsWord"/> carries word state across inline element
    /// boundaries, so <c>&lt;b&gt;foo&lt;/b&gt;bar</c> stays one word.
    /// </summary>
    private static string ApplyTextTransform(string text, TextTransformMode mode, bool previousEndsWord)
    {
        switch (mode)
        {
            case TextTransformMode.Uppercase:
                return text.ToUpperInvariant();
            case TextTransformMode.Lowercase:
                return text.ToLowerInvariant();
            case TextTransformMode.Capitalize:
            {
                var sb = new StringBuilder(text.Length);
                var atWordStart = !previousEndsWord;

                foreach (var c in text)
                {
                    if (char.IsWhiteSpace(c))
                    {
                        atWordStart = true;
                        sb.Append(c);
                        continue;
                    }

                    sb.Append(atWordStart && char.IsLetter(c) ? char.ToUpperInvariant(c) : c);

                    if (char.IsLetterOrDigit(c))
                    {
                        atWordStart = false;
                    }
                }

                return sb.ToString();
            }
            default:
                return text;
        }
    }
}

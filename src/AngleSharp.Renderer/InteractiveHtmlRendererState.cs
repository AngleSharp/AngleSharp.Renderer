using AngleSharp.Css;
using AngleSharp.Css.Dom;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Renderer.Rendering;
using System.Linq;
using System.Runtime.CompilerServices;

namespace AngleSharp.Renderer;

/// <summary>
/// Stores interactive renderer state (scroll positions, hover state, and render device) per browsing context.
/// </summary>
internal sealed partial class InteractiveHtmlRendererState : IDomHarness, AngleSharp.Css.IAnimatedValueProvider
{
    private readonly ConditionalWeakTable<IElement, ElementInteractionState> _elementStates = new();
    private readonly HtmlRenderer _renderer;
    private readonly List<IElement> _forcedHoverChain = [];
    private readonly CssTransitionTracker _transitionTracker = new();
    private readonly CssAnimationTracker _animationTracker = new();
    private double _clockMs;
    // if the clock moved since the layout was brought up to date with it (see TryAdvanceAnimations)
    private bool _hasTimeAdvanced;
    // if anything was still playing when the animations were brought up to date since the last
    // frame was given out (null if they were not)
    private bool? _isPlayingSinceFrame;
    private IElement? _hoveredElement;
    private IDocument? _frameDocument;
    private bool _isFrameScrollShiftable;
    private (double X, double Y) _mousePosition;
    private IDocument? _metricsDocument;
    private MutationObserver? _metricsObserver;
    private HtmlRenderer.LayoutSnapshot? _metrics;
    // the last frame and its layout (see UpdateFrame)
    private RenderedFrame? _lastFrame;
    private HtmlRenderer.LayoutSnapshot? _lastFrameLayout;
    // the changes the observer delivered on its own, which the metrics have not seen yet
    private readonly PendingMutationList _pendingMutations = new();
    // the elements whose styles changed with their state (e.g. hovered) since the metrics were taken
    // (with if the styles of their descendants may have changed, too)
    private readonly Dictionary<IElement, bool> _pendingRestyles = new(ReferenceEqualityComparer.Instance);
    // the replaced elements showing something else since the layout started (see OnReplaced); an
    // image loads on any thread, also while a layout is going on that has not seen it
    private readonly HashSet<IElement> _pendingReplacements = new(ReferenceEqualityComparer.Instance);
    private const int MaxPendingMutations = 256;
    private (int Width, int Height) _metricsViewport;

    private sealed class ElementInteractionState
    {
        public double ScrollLeft { get; set; }

        public double ScrollTop { get; set; }
    }

    public InteractiveHtmlRendererState(IBrowsingContext context, IRenderDevice renderDevice)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(renderDevice);

        Context = context;
        RenderDevice = renderDevice;
        _renderer = new HtmlRenderer();
        // the animated custom properties are part of the cascade (see GetAnimatedValues)
        AngleSharp.Css.BrowsingContextExtensions.SetAnimatedValueProvider(context, this);
    }

    private readonly HashSet<InteractiveHtmlRendererState> _subframes = [];
    private readonly HashSet<IElement> _watchedFrames = new(ReferenceEqualityComparer.Instance);
    // weakly: games create (and drop) many images
    private readonly ConditionalWeakTable<IElement, object> _watchedImages = new();
    private bool _isPreparingFrame;
    private bool _hasChangedSinceFrame;

    public event EventHandler? PaintInvalidated;

    /// <summary>
    /// Raised when a frame was laid out or brought up to date, i.e., boxes may be somewhere else.
    /// </summary>
    internal event EventHandler? FrameUpdated;

    public IBrowsingContext Context { get; }

    /// <summary>
    /// Gets the render device used for interactive measurements.
    /// </summary>
    public IRenderDevice RenderDevice { get; }

    /// <summary>
    /// Gets the currently hovered element, if any.
    /// </summary>
    public IElement? HoveredElement => _hoveredElement;

    /// <summary>
    /// Gets or sets the current mouse cursor position.
    /// </summary>
    public (double X, double Y) MousePosition
    {
        get => _mousePosition;
        set
        {
            if (Math.Abs(_mousePosition.X - value.X) < double.Epsilon &&
                Math.Abs(_mousePosition.Y - value.Y) < double.Epsilon)
            {
                return;
            }

            _mousePosition = value;
            var hoverChanged = UpdateHoveredElementFromMousePosition();

            // the hover state is what styles (and so the layout) depend on
            if (!hoverChanged)
            {
                OnPaintInvalidated(keepsMetrics: true);
            }
        }
    }

    /// <summary>
    /// Gets the horizontal scroll position for an element, clamped to the supplied maximum.
    /// </summary>
    public double GetScrollLeft(IElement element, double maxLeft)
    {
        ArgumentNullException.ThrowIfNull(element);

        var state = _elementStates.GetValue(element, static _ => new ElementInteractionState());
        state.ScrollLeft = Clamp(state.ScrollLeft, 0d, maxLeft);
        return state.ScrollLeft;
    }

    /// <summary>
    /// Sets the horizontal scroll position for an element with clamping.
    /// </summary>
    public void SetScrollLeft(IElement element, double value, double maxLeft)
    {
        ArgumentNullException.ThrowIfNull(element);

        var state = _elementStates.GetValue(element, static _ => new ElementInteractionState());
        var next = Clamp(value, 0d, maxLeft);
        if (Math.Abs(state.ScrollLeft - next) < double.Epsilon)
        {
            return;
        }

        state.ScrollLeft = next;
        OnPaintInvalidated(keepsMetrics: IsPage(element));
        LoadDeferredImages();
    }

    /// <summary>
    /// Gets the vertical scroll position for an element, clamped to the supplied maximum.
    /// </summary>
    public double GetScrollTop(IElement element, double maxTop)
    {
        ArgumentNullException.ThrowIfNull(element);

        var state = _elementStates.GetValue(element, static _ => new ElementInteractionState());
        state.ScrollTop = Clamp(state.ScrollTop, 0d, maxTop);
        return state.ScrollTop;
    }

    /// <summary>
    /// Sets the vertical scroll position for an element with clamping.
    /// </summary>
    public void SetScrollTop(IElement element, double value, double maxTop)
    {
        ArgumentNullException.ThrowIfNull(element);

        var state = _elementStates.GetValue(element, static _ => new ElementInteractionState());
        var next = Clamp(value, 0d, maxTop);
        if (Math.Abs(state.ScrollTop - next) < double.Epsilon)
        {
            return;
        }

        state.ScrollTop = next;
        OnPaintInvalidated(keepsMetrics: IsPage(element));
        // a frame of a scrolled page needs no layout, so the lazy images coming near load now
        LoadDeferredImages();
    }

    public void SetHoveredElement(IElement? element)
    {
        if (ReferenceEquals(_hoveredElement, element))
        {
            return;
        }

        _hoveredElement = element;
        InvalidateStates(UpdateForcedHoverChain(element), "hover");
    }

    private bool UpdateHoveredElementFromMousePosition()
    {
        var targetDocument = Context.Active;
        IElement? nextHovered = null;

        if (targetDocument is not null)
        {
            var metrics = GetLayoutMetrics(targetDocument);
            nextHovered = HitTesting.FindTopMostElementAt(metrics, _mousePosition.X, _mousePosition.Y);
        }

        if (ReferenceEquals(_hoveredElement, nextHovered))
        {
            return false;
        }

        _hoveredElement = nextHovered;
        InvalidateStates(UpdateForcedHoverChain(nextHovered), "hover");
        return true;
    }

    // AngleSharp.Css's `SetPseudoClass` forces `:hover` for exactly the element it is called on -
    // it deliberately does not propagate to ancestors (see AngleSharp.Css's own
    // PseudoClassForcingTests.ForcingIsExplicitAndDoesNotPropagateToAncestors), unlike how a real
    // pointer device makes every ancestor of the physically-hovered element match `:hover` too
    // (`.card:hover .title` relies on this). So this renderer has to walk the ancestor chain
    // itself and force each element individually, then clear the previous chain when the hovered
    // element changes - there is no document-wide "clear every forced :hover" API to lean on
    // instead, so this class tracks exactly which elements it forced.
    private List<IElement> UpdateForcedHoverChain(IElement? nextHovered)
    {
        var previousChain = _forcedHoverChain.ToList();
        var newChain = new List<IElement>();
        var probe = nextHovered;

        while (probe is not null)
        {
            newChain.Add(probe);
            probe = probe.ParentElement;
        }

        // the elements both chains have stay hovered (e.g. the body)
        var affectedElements = previousChain.Except(newChain, ReferenceEqualityComparer.Instance).Concat(newChain.Except(previousChain, ReferenceEqualityComparer.Instance))
            .Cast<IElement>().Where(element => GetStateEffect(element, "hover") != HtmlRenderer.StateEffect.None).ToList();

        // The natural values before the change are those of the last layout, if there is one: they
        // are known after the change still, and only an element with a transition needs them.
        var snapshot = _metrics;

        // there is no way to ask AngleSharp.Css what the value used to be once :hover is forced
        // (some values, like a transform, are read from the cascade of the element as it is), so
        // the elements with a transition before are captured now; what the layout did not render
        // (e.g. a hidden menu) shows no transition
        if (snapshot is null)
        {
            _transitionTracker.CaptureNaturalValuesBeforeChange(affectedElements);
        }
        else if (affectedElements.Where(element => snapshot.GetComputedStyle(element) is { } before && HasTransition(before)).ToList() is { Count: > 0 } transitionedBefore)
        {
            _transitionTracker.CaptureNaturalValuesBeforeChange(transitionedBefore, element => snapshot.GetComputedStyle(element)!);
        }

        foreach (var element in _forcedHoverChain)
        {
            element.RemovePseudoClass("hover");
        }

        _forcedHoverChain.Clear();

        var current = nextHovered;

        while (current is not null)
        {
            current.SetPseudoClass("hover");
            _forcedHoverChain.Add(current);
            current = current.ParentElement;
        }

        // Every element that either lost or gained :hover may now have a different natural
        // computed style than a moment ago (the union, since an element leaving :hover needs its
        // own "fade back to resting" transition considered too).
        if (snapshot is null)
        {
            _transitionTracker.NotifyElementsMayHaveChanged(affectedElements);
            return affectedElements;
        }

        // Every element that either lost or gained :hover may now have a different natural
        // computed style - those with a transition (before or after) start animating toward it.
        // What the layout did not render (e.g. a hidden menu) shows no transition.
        var computeNow = ComputeStylesNow(affectedElements, snapshot);
        var transitioning = affectedElements
            .Where(element => snapshot.GetComputedStyle(element) is { } before && (HasTransition(before) || HasTransition(computeNow(element))))
            .ToList();

        if (transitioning.Count > 0)
        {
            // those with a transition only now: as of the layout, as far as it knows
            _transitionTracker.CaptureNaturalValuesBeforeChange(transitioning.Where(element => !HasTransition(snapshot.GetComputedStyle(element)!)), element => snapshot.GetComputedStyle(element)!);
            _transitionTracker.NotifyElementsMayHaveChanged(transitioning, computeNow);
        }

        return affectedElements;
    }

    // if a transition-duration of the style is more than 0
    private static bool HasTransition(ICssStyleDeclaration style) =>
        HtmlRenderer.SplitTopLevelCommaList(style.GetPropertyValue("transition-duration"))
            .Any(static duration => CssValueInterpolation.ParseTimeValue(duration) > 0d);

    /// <summary>
    /// Gets the computed styles of the elements as they are now, each from the style of its
    /// parent: as computed here for a parent among them (they are ancestors of each other along
    /// the hover chain), else as of the last layout.
    /// </summary>
    private static Func<IElement, ICssStyleDeclaration> ComputeStylesNow(List<IElement> elements, HtmlRenderer.LayoutSnapshot? snapshot)
    {
        var computed = new Dictionary<IElement, ICssStyleDeclaration>(ReferenceEqualityComparer.Instance);
        return Compute;

        ICssStyleDeclaration Compute(IElement element)
        {
            if (computed.TryGetValue(element, out var style))
            {
                return style;
            }

            var parent = element.ParentElement;
            var parentStyle = parent is null ? null : elements.Contains(parent) ? Compute(parent) : snapshot?.GetComputedStyle(parent);
            style = (parentStyle is not null ? snapshot?.ComputeStyle(element, parentStyle) : null) ?? element.ComputeCurrentStyle();
            computed[element] = style;
            return style;
        }
    }

    /// <summary>
    /// Gets what a change of the given state of the element does to the styles (see
    /// <see cref="HtmlRenderer.LayoutSnapshot.GetStateEffect"/>), as far as the layout of the
    /// last frame knows; without one, any element may be styled differently.
    /// </summary>
    private HtmlRenderer.StateEffect GetStateEffect(IElement element, string pseudoClass, List<(IElement, bool)>? siblings = null) =>
        _metrics is { } metrics ? metrics.GetStateEffect(element, pseudoClass, siblings) : HtmlRenderer.StateEffect.Unconfined;

    /// <summary>
    /// Takes the elements whose given state changed into the next frame: styled and laid out
    /// again with their subtrees if a selector refers to it for them, anything else needs a
    /// full layout. Nothing changes if no selector refers to it.
    /// </summary>
    private void InvalidateStates(IEnumerable<IElement> elements, string pseudoClass)
    {
        var restyled = new List<(IElement, bool)>();

        foreach (var element in elements)
        {
            switch (GetStateEffect(element, pseudoClass, restyled))
            {
                case HtmlRenderer.StateEffect.Unconfined:
                    OnPaintInvalidated();
                    return;
                case HtmlRenderer.StateEffect.Confined:
                    restyled.Add((element, true));
                    break;
                case HtmlRenderer.StateEffect.Self:
                    restyled.Add((element, false));
                    break;
            }
        }

        if (restyled.Count > 0)
        {
            Restyle(restyled);
            OnPaintInvalidated(keepsMetrics: true);
        }
    }

    private void Restyle(IEnumerable<(IElement Element, bool ReachesDescendants)> elements)
    {
        foreach (var (element, reachesDescendants) in elements)
        {
            _pendingRestyles[element] = reachesDescendants || _pendingRestyles.GetValueOrDefault(element);
        }
    }

    // the states an element itself may be in, besides hover (see NotifyStateChanged)
    private static readonly string[] s_ownStates =
    [
        "focus", "focus-visible", "active", "checked", "indeterminate", "placeholder-shown",
        "valid", "invalid", "user-valid", "user-invalid", "autofill", "default",
    ];

    /// <summary>
    /// Takes a change of the element's state (e.g. it got the focus or another value) into the
    /// next frame: the element is laid out again, and the elements whose styles may change with
    /// it (e.g. by <c>:focus-within</c> of an ancestor) are styled again.
    /// </summary>
    internal void OnStateChanged(IElement element)
    {
        if (_metrics is null)
        {
            OnPaintInvalidated();
            return;
        }

        // the element itself may show something else (e.g. its value), its subtree is looked at
        var restyled = new List<(IElement, bool)> { (element, true) };

        foreach (var state in s_ownStates)
        {
            if (GetStateEffect(element, state, restyled) == HtmlRenderer.StateEffect.Unconfined)
            {
                OnPaintInvalidated();
                return;
            }
        }

        for (var ancestor = element.ParentElement; ancestor is not null; ancestor = ancestor.ParentElement)
        {
            switch (GetStateEffect(ancestor, "focus-within", restyled))
            {
                case HtmlRenderer.StateEffect.Unconfined:
                    OnPaintInvalidated();
                    return;
                case HtmlRenderer.StateEffect.Confined:
                    restyled.Add((ancestor, true));
                    break;
                case HtmlRenderer.StateEffect.Self:
                    restyled.Add((ancestor, false));
                    break;
            }
        }

        Restyle(restyled);
        OnPaintInvalidated(keepsMetrics: true);
    }


    public void AdvanceTime(TimeSpan delta)
    {
        _clockMs += delta.TotalMilliseconds;
        _transitionTracker.AdvanceTime(delta);
        AdvanceScriptAnimations();

        foreach (var subframe in _subframes)
        {
            subframe.AdvanceTime(delta);
        }

        // the layout stays, as long as the animations only transform their boxes or change how
        // they paint (see TryAdvanceAnimations)
        _hasTimeAdvanced = true;
        OnPaintInvalidated(keepsMetrics: true);
    }

    /// <summary>
    /// Makes what changes the document of an iframe in the page change the page.
    /// </summary>
    internal void AttachSubframe(InteractiveHtmlRendererState subframe)
    {
        if (_subframes.Add(subframe))
        {
            subframe.PaintInvalidated += (_, _) => OnPaintInvalidated();
        }
    }

    private bool HasChangedSinceFrame()
    {
        if (_metricsObserver is { } observer)
        {
            KeepMutations(observer.Flush());
        }

        return _hasChangedSinceFrame || !ReferenceEquals(Context.Active, _frameDocument) || _subframes.Any(static subframe => subframe.HasChangedSinceFrame());
    }

    /// <summary>
    /// Has the page painted again once an iframe without a document yet got one.
    /// </summary>
    internal void WatchFrameLoad(IElement element)
    {
        if (_watchedFrames.Add(element))
        {
            element.AddEventListener("load", (_, _) => OnPaintInvalidated());
        }
    }

    /// <summary>
    /// Loads the lazy images of the last frame that are near the viewport now (it was scrolled,
    /// or they were laid out away from it), which lays out the page anew once they have loaded.
    /// </summary>
    internal void LoadDeferredImages()
    {
        if (_lastFrameLayout is not { } layout || _frameDocument is not { DocumentElement: { } root })
        {
            return;
        }

        var scrollTop = (float)GetScrollTop(root, double.MaxValue);
        var margin = HtmlRenderer.LazyLoadMargin;
        var area = new RenderRect(-margin, scrollTop - margin, RenderDevice.ViewPortWidth + 2f * margin, RenderDevice.ViewPortHeight + 2f * margin);

        foreach (var entry in layout.TakeNearImages(area))
        {
            WatchImageLoad(entry.Image);
            _ = ImageLoads.Load(entry.Image, entry.Source.Url, entry.Source.Density);
        }
    }

    /// <summary>
    /// Has an image of the page laid out again once it has loaded (or failed to).
    /// </summary>
    internal void WatchImageLoad(IElement element)
    {
        if (!_watchedImages.TryAdd(element, element))
        {
            return;
        }

        element.AddEventListener("load", (_, _) => OnReplaced(element));
        element.AddEventListener("error", (_, _) => OnReplaced(element));
    }

    // Its style is the same, so only the box showing it is laid out again, and what is around it if
    // that comes out of another size: a page scrolled through loads its lazy images one by one.
    private void OnReplaced(IElement element)
    {
        lock (_pendingReplacements)
        {
            _pendingReplacements.Add(element);
        }

        OnPaintInvalidated(keepsMetrics: true);
    }

    private bool HasPendingReplacements
    {
        get
        {
            lock (_pendingReplacements)
            {
                return _pendingReplacements.Count > 0;
            }
        }
    }

    // Taken before a layout, so one that comes in meanwhile is left for the next.
    private IElement[] TakeReplacements()
    {
        lock (_pendingReplacements)
        {
            IElement[] elements = [.. _pendingReplacements];
            _pendingReplacements.Clear();
            return elements;
        }
    }

    private bool HasPendingChanges => _pendingMutations.Count > 0 || _pendingRestyles.Count > 0 || HasPendingReplacements;

    /// <summary>
    /// Sets the size of the viewport of the document of an iframe.
    /// </summary>
    internal void SetViewport(int width, int height)
    {
        if (RenderDevice is DefaultRenderDevice device && (device.ViewPortWidth != width || device.ViewPortHeight != height))
        {
            device.ViewPortWidth = width;
            device.ViewPortHeight = height;
            device.DeviceWidth = width;
            device.DeviceHeight = height;
        }
    }

    public TimeSpan CurrentTime => TimeSpan.FromMilliseconds(_clockMs);

    public string? GetTransitioningValue(IElement element, string property)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(property);

        return _transitionTracker.GetTransitioningValue(element, property);
    }

    public string? GetAnimatedValue(IElement element, string property)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(property);

        return _animationTracker.GetAnimatedValue(element, property, _clockMs);
    }

    /// <summary>
    /// Gets the animated value of a property, given the element's computed style.
    /// </summary>
    internal string? GetAnimatedValue(IElement element, string property, ICssStyleDeclaration computedStyle) =>
        _animationTracker.GetAnimatedValue(element, property, _clockMs, computedStyle);

    public RenderedImage PaintToPng()
    {
        var targetDocument = Context.Active;
        if (targetDocument is null)
        {
            throw new InvalidOperationException("No active document is available for painting.");
        }

        _metrics = null;
        PresentCanvases();

        try
        {
            using (_animationTracker.BeginFrame(targetDocument))
            {
                _transitionTracker.BeginFrame();
                var image = _renderer.RenderToPng(targetDocument, RenderDevice);
                _transitionTracker.EndFrame();
                return image;
            }
        }
        finally
        {
            DispatchAnimationEvents();
        }
    }

    public RenderedFrame PrepareFrame(int overscan = 0) => PrepareFrame(overscan, viewportOnly: false);

    /// <summary>
    /// Prepares the next frame (see <see cref="PrepareFrame(int)"/>), for <paramref name="viewportOnly"/>
    /// laying out just what the viewport shows (see <see cref="RenderedFrame.IsPartial"/>).
    /// </summary>
    internal RenderedFrame PrepareFrame(int overscan, bool viewportOnly)
    {
        var targetDocument = Context.Active
            ?? throw new InvalidOperationException("No active document is available for painting.");
        PresentCanvases();

        // Overscan is only right for pages scrolling as a whole: boxes attached to the viewport
        // would be painted relative to the surface instead. Whether a page has any is only known
        // once it is laid out, so the previous frame decides and a wrong guess is laid out again.
        if (!ReferenceEquals(_frameDocument, targetDocument))
        {
            _frameDocument = targetDocument;
            _isFrameScrollShiftable = false;
        }

        var scrollTop = targetDocument.DocumentElement is { } root ? GetScrollTop(root, double.MaxValue) : 0d;
        _metrics = null;
        _ = TakeReplacements();
        _isPreparingFrame = true;
        _hasChangedSinceFrame = false;
        _hasTimeAdvanced = false;
        _isPlayingSinceFrame = null;

        try
        {
        using (_animationTracker.BeginFrame(targetDocument))
        {
            _transitionTracker.BeginFrame();
            var frame = _renderer.PrepareFrame(targetDocument, RenderDevice, scrollTop, _isFrameScrollShiftable ? overscan : 0, out var snapshot, viewportOnly);

            if (frame.OverscanTop > 0 && !frame.IsScrollShiftable)
            {
                frame = _renderer.PrepareFrame(targetDocument, RenderDevice, scrollTop, 0, out snapshot, viewportOnly);
            }

            _transitionTracker.EndFrame();

            // the frame's layout answers the geometry reads until something changes it
            WatchMutations(targetDocument);
            _metricsObserver!.Flush();
            _pendingMutations.Clear();
            _pendingRestyles.Clear();
            // a frame of the viewport only answers no geometry reads and is not patched (the
            // next one lays out the whole page), and the observers wait for that one
            _metrics = frame.IsPartial ? null : snapshot;
            _metricsViewport = (RenderDevice.ViewPortWidth, RenderDevice.ViewPortHeight);
            _lastFrame = frame;
            _lastFrameLayout = snapshot;
            _isFrameScrollShiftable = frame.IsScrollShiftable;

            if (!frame.IsPartial)
            {
                CancelUnrenderedAnimations(snapshot);
            }

            frame.IsAnimating = frame.IsPartial || _animationTracker.IsAnimating || _transitionTracker.HasRunningTransitions || HasRunningScriptAnimations || HasAnimatingSubframe(snapshot);

            if (!frame.IsPartial)
            {
                FrameUpdated?.Invoke(this, EventArgs.Empty);
            }

            // the page may have been scrolled while it was laid out
            LoadDeferredImages();
            return ShowSelection(frame);
        }
        }
        finally
        {
            _isPreparingFrame = false;
            DispatchAnimationEvents();
        }
    }

    /// <summary>
    /// Gets the layout metrics of the given document, laid out again only when something may
    /// have changed them. Script reads geometry (getBoundingClientRect, offsetTop, scrollHeight)
    /// over and over, often for many elements in a row, and every capture is a full layout.
    /// </summary>
    /// <remarks>
    /// The metrics follow the mutations of the document (taken synchronously, so a script
    /// changing a class and reading geometry right after sees the change): a change confined to
    /// an out-of-flow box lays out only that box again (see <see cref="HtmlRenderer.LayoutSnapshot"/>),
    /// anything else all of the page. They are dropped by anything that invalidates the paint
    /// here (hovering, time; not scrolling or moving the pointer) and by a changed viewport. A
    /// frame being prepared (which happens after resources such as style sheets, images, or
    /// fonts arrived) replaces them with its own layout.
    /// </remarks>
    internal IReadOnlyDictionary<IElement, HtmlRenderer.ElementLayoutMetrics> GetLayoutMetrics(IDocument document) =>
        GetLayoutSnapshot(document).Metrics;

    /// <summary>
    /// Gets the layout of the given document (see <see cref="GetLayoutMetrics"/>), which also
    /// maps its boxes into the viewport.
    /// </summary>
    internal HtmlRenderer.LayoutSnapshot GetLayoutSnapshot(IDocument document) => GetLayoutSnapshot(document, canLayOut: true)!;

    /// <summary>
    /// Gets the layout of the given document if it is there without laying the document out
    /// (patched by what changed since, if that can be done), e.g. for values a layout knows but
    /// does not have to find, such as the inherited font of an element.
    /// </summary>
    internal HtmlRenderer.LayoutSnapshot? TryGetCurrentLayoutSnapshot(IDocument document) => GetLayoutSnapshot(document, canLayOut: false);

    private HtmlRenderer.LayoutSnapshot? GetLayoutSnapshot(IDocument document, bool canLayOut)
    {
        ArgumentNullException.ThrowIfNull(document);

        var viewport = (RenderDevice.ViewPortWidth, RenderDevice.ViewPortHeight);

        WatchMutations(document);
        KeepMutations(_metricsObserver!.Flush());
        var metrics = _metrics;

        if (HasPendingChanges && metrics is not null && (_metricsViewport != viewport || !TryUpdateLayout(metrics)))
        {
            metrics = null;
        }

        // geometry read by a script follows the time, too
        if (metrics is not null && _hasTimeAdvanced && !TryAdvanceAnimations(document, metrics))
        {
            metrics = null;
        }

        if ((metrics is null || _metricsViewport != viewport) && !canLayOut)
        {
            // a layout that could not be patched is not taken again (it may be patched halfway)
            if (metrics is null)
            {
                _metrics = null;
            }

            return null;
        }

        if (metrics is null || _metricsViewport != viewport)
        {
            _ = TakeReplacements();

            // a document shown in frames is laid out as the next frame, which that frame then is
            // (a capture would leave it to be laid out once more, and could not be patched)
            metrics = TryLayOutNextFrame(document, viewport) ?? _renderer.CaptureLayout(document, RenderDevice);
            _metricsViewport = viewport;
        }

        // what changed before the layout is in it already
        _metricsObserver.Flush();
        _pendingMutations.Clear();
        _pendingRestyles.Clear();
        _metrics = metrics;
        return metrics;
    }

    // Takes the pending changes into the layout, if that is possible without a full one.
    private bool TryUpdateLayout(HtmlRenderer.LayoutSnapshot layout)
    {
        if (!layout.TryUpdate(_pendingMutations, _pendingRestyles, TakeReplacements()))
        {
            return false;
        }

        CancelUnrenderedAnimations(layout);
        return true;
    }

    /// <summary>
    /// Lays out the document as the next frame (see <see cref="PrepareFrame(int, bool)"/>) for a
    /// read of its geometry, without telling anyone: the frame is the one <see cref="UpdateFrame"/>
    /// gives next, and the events of its animations wait for that one. Null if the document is
    /// not the one shown in frames (e.g. before its first frame).
    /// </summary>
    private HtmlRenderer.LayoutSnapshot? TryLayOutNextFrame(IDocument document, (int Width, int Height) viewport)
    {
        if (_isPreparingFrame || _lastFrame is not { IsPartial: false } last || !ReferenceEquals(document, _frameDocument) || !ReferenceEquals(document, Context.Active) ||
            last.Width != viewport.Width || _subframes.Count > 0)
        {
            return null;
        }

        var scrollTop = document.DocumentElement is { } root ? GetScrollTop(root, double.MaxValue) : 0d;
        _isPreparingFrame = true;

        try
        {
            using (_animationTracker.BeginFrame(document))
            {
                _transitionTracker.BeginFrame();
                var frame = _renderer.PrepareFrame(document, RenderDevice, scrollTop, _isFrameScrollShiftable ? last.OverscanTop : 0, out var snapshot, viewportOnly: false);
                _transitionTracker.EndFrame();

                if (frame.IsScrollShiftable != _isFrameScrollShiftable)
                {
                    return null;
                }

                // (its style maps were created ahead for what is not rendered, too)
                CancelUnrenderedAnimations(snapshot);
                frame.IsAnimating = _animationTracker.IsAnimating || _transitionTracker.HasRunningTransitions || HasRunningScriptAnimations;
                _lastFrame = frame;
                _lastFrameLayout = snapshot;
                _hasTimeAdvanced = false;
                _isPlayingSinceFrame = null;
                return snapshot;
            }
        }
        finally
        {
            _isPreparingFrame = false;
        }
    }

    public RenderedFrame? UpdateFrame()
    {
        RenderedFrame? frame;
        PresentCanvases();
        _transitionTracker.DeferStarts = true;

        try
        {
            frame = UpdateLastFrame();
        }
        finally
        {
            _transitionTracker.DeferStarts = false;
        }

        if (frame is not null)
        {
            // an animation or transition started by the changes needs the frames to come, one
            // that ended since does not
            frame.IsAnimating = _animationTracker.HasRunningAnimations || _transitionTracker.HasRunningTransitions ||
                (_isPlayingSinceFrame is { } isPlaying ? isPlaying || HasAnimatingSubframe(_lastFrameLayout) : frame.IsAnimating);
            _isPlayingSinceFrame = null;
            FrameUpdated?.Invoke(this, EventArgs.Empty);
        }

        DispatchAnimationEvents();
        return frame;
    }

    private static bool HasAnimatingSubframe(HtmlRenderer.LayoutSnapshot? layout) =>
        layout is not null && layout.Subframes.Values.Any(static entry => entry.Frame?.IsAnimating == true);

    private RenderedFrame? UpdateLastFrame()
    {
        var document = Context.Active;

        // what an iframe shows is in the frame, and only a new one has it change
        if (_subframes.Any(static subframe => subframe.HasChangedSinceFrame()))
        {
            return null;
        }

        if (document is null || _lastFrame is null || !ReferenceEquals(document, _metricsDocument) || _metricsObserver is null ||
            _metricsViewport != (RenderDevice.ViewPortWidth, RenderDevice.ViewPortHeight))
        {
            return null;
        }

        KeepMutations(_metricsObserver.Flush());

        // only the frame's own layout (kept up to date since) knows where its boxes are painted
        if (_metrics is not { } metrics || !ReferenceEquals(metrics, _lastFrameLayout))
        {
            return null;
        }

        if (HasPendingChanges && !TryUpdateLayout(metrics))
        {
            _metrics = null;
            _pendingMutations.Clear();
            _pendingRestyles.Clear();
            return null;
        }

        _pendingMutations.Clear();
        _pendingRestyles.Clear();

        if (_hasTimeAdvanced && !TryAdvanceAnimations(document, metrics))
        {
            _metrics = null;
            return null;
        }
        _lastFrame = _renderer.UpdateFrame(document, _lastFrame, metrics);
        LoadDeferredImages();
        return _lastFrame is { } updated ? ShowSelection(updated) : null;
    }

    /// <summary>
    /// Brings the layout to the time now, if that is what changed: the animated boxes are styled
    /// anew, which only paints them again when just their transform, opacity or decorations
    /// changed (see LayoutSnapshot.TryAnimate). False if the document is to be laid out again,
    /// e.g. for an animation of a width, or of anything by script.
    /// </summary>
    private bool TryAdvanceAnimations(IDocument document, HtmlRenderer.LayoutSnapshot metrics)
    {
        if (document.DefaultView is not { } window || !metrics.IsFrameLayout && !ReferenceEquals(metrics, _lastFrameLayout) || HasRunningScriptAnimations ||
            _transitionTracker.GetTransitionedElements() is not { } transitioned)
        {
            return false;
        }

        var elements = _animationTracker.GetRunningElements().Concat(transitioned).Distinct().ToList();

        if (elements.Count > 0)
        {
            using (_animationTracker.BeginFrame(document))
            {
                if (!metrics.TryAnimate(window, elements, keepsStyles: !_animationTracker.AnimatesCustomProperties && !_transitionTracker.AnimatesCustomProperties))
                {
                    return false;
                }
            }
        }

        // without a running element nothing plays anymore (e.g. the only one was hidden since)
        _isPlayingSinceFrame = elements.Count > 0 && _animationTracker.IsAnimating;
        _hasTimeAdvanced = false;
        return true;
    }

    private void WatchMutations(IDocument document)
    {
        if (!ReferenceEquals(_metricsDocument, document))
        {
            _metricsObserver?.Disconnect();
            _metricsObserver = new MutationObserver((records, _) => KeepMutations(records));
            _metricsObserver.Connect(document, childList: true, subtree: true, attributes: true, characterData: true, attributeOldValue: true);
            _metricsDocument = document;
            _metrics = null;
        }
    }

    // Many changes before the next read are cheaper laid out all at once, and kept around
    // without one they would only pile up.
    private void KeepMutations(IEnumerable<IMutationRecord> records)
    {
        // the document of an iframe has nobody else watching it
        if (Context.Parent is not null && !_isPreparingFrame && records.Any())
        {
            _hasChangedSinceFrame = true;
            OnPaintInvalidated(keepsMetrics: true);
        }

        if (_metrics is not null)
        {
            foreach (var record in records)
            {
                _pendingMutations.Add(record);
            }

            if (_pendingMutations.Count > MaxPendingMutations)
            {
                _metrics = null;
                _pendingMutations.Clear();
                _pendingRestyles.Clear();
            }
        }
    }

    // the page scrolls in the viewport, other scroll containers move their content in the layout
    private static bool IsPage(IElement element) => ReferenceEquals(element, element.Owner?.DocumentElement);

    // the metrics are laid out unscrolled and only depend on the hovered element, not on where
    // the pointer is (see GetLayoutMetrics), so scrolling the page and moving the pointer keep them
    private void OnPaintInvalidated(bool keepsMetrics = false)
    {
        if (!keepsMetrics)
        {
            _metrics = null;
            _pendingRestyles.Clear();
        }

        PaintInvalidated?.Invoke(this, EventArgs.Empty);
    }

    internal void OnFontsChanged() => OnPaintInvalidated();

    private static double Clamp(double value, double min, double max)
    {
        if (value < min)
        {
            return min;
        }

        if (value > max)
        {
            return max;
        }

        return value;
    }

    /// <summary>
    /// The mutations since the layout was taken. A script changing the same attribute over and
    /// over (e.g. a game moving its sprites by their style many times between two frames) leaves
    /// one record of it: the oldest, which has the value the layout saw, while the value now is
    /// read from the element.
    /// </summary>
    private sealed class PendingMutationList : List<IMutationRecord>
    {
        private readonly HashSet<(INode Target, string Name)> _attributes = new(TargetComparer.Instance);

        public new void Add(IMutationRecord record)
        {
            if (record.Type == "attributes" && record.AttributeName is { } name && record.AttributeNamespace is null && !_attributes.Add((record.Target, name)))
            {
                return;
            }

            base.Add(record);
        }

        public new void Clear()
        {
            _attributes.Clear();
            base.Clear();
        }

        // nodes compare by identity (Equals of a node tells if it is alike)
        private sealed class TargetComparer : IEqualityComparer<(INode Target, string Name)>
        {
            public static readonly TargetComparer Instance = new();

            public bool Equals((INode Target, string Name) x, (INode Target, string Name) y) =>
                ReferenceEquals(x.Target, y.Target) && string.Equals(x.Name, y.Name, StringComparison.Ordinal);

            public int GetHashCode((INode Target, string Name) obj) =>
                HashCode.Combine(RuntimeHelpers.GetHashCode(obj.Target), obj.Name);
        }
    }
}

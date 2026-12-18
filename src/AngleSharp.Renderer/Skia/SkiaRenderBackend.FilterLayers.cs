using AngleSharp.Renderer.Rendering;

using System.Linq;
using System.Runtime.CompilerServices;

using SkiaSharp;

namespace AngleSharp.Renderer.Skia;

/// <summary>
/// Layers of blurs and drop shadows, and filtered backdrops, that are kept.
/// </summary>
public sealed partial class SkiaRenderBackend
{
    // the same for what is at the same place but for the last bits of a float
    private const float PlacementTolerance = 1f / 256f;

    private static readonly ConditionalWeakTable<PushFilterCommand, FilterLayer> s_filterLayers = new();
    private static readonly ConditionalWeakTable<DrawBackdropFilterCommand, Backdrop> s_backdrops = new();

    /// <summary>
    /// Draws the layer of a filter from its raster, if it is painted again as it was: a blur costs
    /// more than most of a page, and the glows and stacked cards of one are the same in every
    /// frame of a scroll or of an animation around them. The commands of a box stay the same ones
    /// from frame to frame until it changes, so they tell. The raster is only made once a layer
    /// comes up again, as one that changes in every frame would pay for it in vain.
    /// </summary>
    /// <returns>False if the layer has to be drawn from its commands.</returns>
    private static bool TryDrawKeptFilterLayer(SKCanvas canvas, PushFilterCommand filter, IReadOnlyList<RenderCommand> commands, int start, int end, SKRect content, SKRect reach, FontFaceSet fonts)
    {
        if (!filter.Functions.Any(static function => function.Kind is RenderFilterFunctionKind.Blur or RenderFilterFunctionKind.DropShadow && function.Amount > 0f) ||
            FilterLayerPlacement.Create(canvas.TotalMatrix, reach) is not { } placement)
        {
            return false;
        }

        var layer = s_filterLayers.GetValue(filter, static _ => new FilterLayer());

        if (layer.GetRaster(placement, commands, start, end, fonts, () => Rasterize(filter, placement, commands, start, end, content, fonts)) is not { } raster)
        {
            return false;
        }

        canvas.Save();

        if (placement.IsAligned)
        {
            // pixel by pixel
            canvas.ResetMatrix();
            canvas.DrawImage(raster, placement.DeviceLeft, placement.DeviceTop, new SKSamplingOptions(SKFilterMode.Nearest));
        }
        else
        {
            // (as Skia does on its own: it blurs a turned layer before it turns it)
            canvas.Scale(1f / placement.ScaleX, 1f / placement.ScaleY);
            canvas.DrawImage(raster, placement.Left, placement.Top, new SKSamplingOptions(SKFilterMode.Linear));
        }

        canvas.Restore();
        return true;
    }

    private static SKImage? Rasterize(PushFilterCommand filter, FilterLayerPlacement placement, IReadOnlyList<RenderCommand> commands, int start, int end, SKRect content, FontFaceSet fonts)
    {
        using var surface = SKSurface.Create(new SKImageInfo(placement.Width, placement.Height, SKColorType.Rgba8888, SKAlphaType.Premul));

        if (surface is null)
        {
            return null;
        }

        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.SetMatrix(new SKMatrix(placement.ScaleX, 0f, placement.PhaseX - placement.Left, 0f, placement.ScaleY, placement.PhaseY - placement.Top, 0f, 0f, 1f));
        PushLayer(canvas, filter, content);
        DrawCommands(canvas, commands, start + 1, end - start - 1, fonts, new DrawState(surface) { KeepsFilterLayers = false });
        canvas.Restore();
        return surface.Snapshot();
    }

    /// <summary>
    /// Where the raster of a layer is: its pixels are those of the device, unless the layer is
    /// turned or skewed; then it is as large as it is shown, but upright.
    /// </summary>
    private sealed record FilterLayerPlacement(bool IsAligned, float ScaleX, float ScaleY, float PhaseX, float PhaseY, int Left, int Top, int Width, int Height, int OffsetX, int OffsetY)
    {
        /// <summary>The position on the device, if aligned.</summary>
        public int DeviceLeft => OffsetX + Left;

        /// <summary>The position on the device, if aligned.</summary>
        public int DeviceTop => OffsetY + Top;

        public static FilterLayerPlacement? Create(SKMatrix matrix, SKRect reach)
        {
            var isAligned = matrix is { SkewX: 0f, SkewY: 0f, ScaleX: > 0f, ScaleY: > 0f };
            var scaleX = isAligned ? matrix.ScaleX : GetLength(matrix.ScaleX, matrix.SkewY);
            var scaleY = isAligned ? matrix.ScaleY : GetLength(matrix.SkewX, matrix.ScaleY);
            var (offsetX, phaseX) = isAligned ? Split(matrix.TransX) : default;
            var (offsetY, phaseY) = isAligned ? Split(matrix.TransY) : default;
            var left = MathF.Floor((reach.Left * scaleX) + phaseX) - 1f;
            var top = MathF.Floor((reach.Top * scaleY) + phaseY) - 1f;
            var width = MathF.Ceiling((reach.Right * scaleX) + phaseX) + 1f - left;
            var height = MathF.Ceiling((reach.Bottom * scaleY) + phaseY) + 1f - top;

            // (also false for a size that is no number)
            if (!(scaleX > 0f && scaleY > 0f && (double)width * height <= RasterBudget.MaxRasterPixels) ||
                Math.Max(Math.Max(Math.Abs(left), Math.Abs(top)), Math.Max(Math.Abs(offsetX), Math.Abs(offsetY))) > int.MaxValue / 4)
            {
                return null;
            }

            return new FilterLayerPlacement(isAligned, scaleX, scaleY, phaseX, phaseY, (int)left, (int)top, (int)width, (int)height, (int)offsetX, (int)offsetY);

            // the same at every angle: the last bits of a float would move a box far down the page
            static float GetLength(float x, float y) => MathF.Round(MathF.Sqrt((x * x) + (y * y)) * 65536f) / 65536f;

            static (float Offset, float Phase) Split(float translation)
            {
                var offset = MathF.Floor(translation + PlacementTolerance);
                var phase = translation - offset;
                return (offset, phase < PlacementTolerance ? 0f : phase);
            }
        }

        /// <summary>If a raster made for the other placement shows the same pixels, maybe elsewhere.</summary>
        public bool HasSamePixels(FilterLayerPlacement other) =>
            IsAligned == other.IsAligned && Left == other.Left && Top == other.Top && Width == other.Width && Height == other.Height &&
            Math.Abs(PhaseX - other.PhaseX) <= PlacementTolerance && Math.Abs(PhaseY - other.PhaseY) <= PlacementTolerance &&
            ScaleX == other.ScaleX && ScaleY == other.ScaleY;
    }

    /// <summary>
    /// What a filter was applied to when it was last drawn, and the result, if it was drawn like
    /// that before.
    /// </summary>
    private sealed class FilterLayer : RasterBudget.IOwner
    {
        private readonly object _lock = new();
        private FilterLayerPlacement? _placement;
        private RenderCommand[] _commands = [];
        private FontFaceSet? _fonts;
        private RasterBudget.Ticket? _ticket;

        public SKImage? Raster { get; private set; }

        public SKImage? GetRaster(FilterLayerPlacement placement, IReadOnlyList<RenderCommand> commands, int start, int end, FontFaceSet fonts, Func<SKImage?> rasterize)
        {
            SKImage? raster;
            List<RasterBudget.Ticket> evicted;

            lock (_lock)
            {
                if (_placement?.HasSamePixels(placement) != true || !ReferenceEquals(_fonts, fonts) || !HasSameCommands(commands, start, end))
                {
                    Forget();
                    var isFixed = true;

                    for (var index = start + 1; index < end; index++)
                    {
                        isFixed &= IsFixed(commands[index]);
                    }

                    _placement = isFixed ? placement : null;
                    _fonts = fonts;
                    _commands = isFixed ? [.. commands.Skip(start + 1).Take(end - start - 1)] : [];
                    return null;
                }

                if (Raster is not null)
                {
                    RasterBudget.Touch(_ticket!);
                    return Raster;
                }

                raster = Raster = rasterize();

                if (raster is null)
                {
                    return null;
                }

                _ticket = new RasterBudget.Ticket(this, placement.Width, placement.Height);
                evicted = RasterBudget.Add(_ticket);
            }

            RasterBudget.Drop(evicted);
            return raster;
        }

        void RasterBudget.IOwner.DropRaster(RasterBudget.Ticket ticket)
        {
            lock (_lock)
            {
                if (ReferenceEquals(_ticket, ticket))
                {
                    // not disposed: another thread may be drawing it, the finalizer takes care of it
                    Raster = null;
                    _ticket = null;
                }
            }
        }

        private void Forget()
        {
            if (_ticket is not null)
            {
                RasterBudget.Remove(_ticket);
                _ticket = null;
            }

            Raster = null;
        }

        private bool HasSameCommands(IReadOnlyList<RenderCommand> commands, int start, int end)
        {
            if (_commands.Length != end - start - 1)
            {
                return false;
            }

            for (var index = 0; index < _commands.Length; index++)
            {
                var command = commands[start + 1 + index];

                // (the transforms of sticky boxes are made anew for each scroll position)
                if (!ReferenceEquals(_commands[index], command) && !(command is PushTransformCommand && command.Equals(_commands[index])))
                {
                    return false;
                }
            }

            return true;
        }

        // what a command draws is the same as long as it is the same one, unless it shows something
        // that changes by itself, or what is behind the layer
        private static bool IsFixed(RenderCommand command) => command is not (DrawSubframeCommand or DrawBackdropFilterCommand or DrawImageCommand { Image.Canvas: not null });
    }

    /// <summary>
    /// What was behind a box with a `backdrop-filter` when it was last drawn, and what the filter
    /// made of it, if it looked like that before: a header fixed over a page is painted in every
    /// frame of an animation anywhere on it. Comparing the pixels is next to nothing compared with
    /// blurring them.
    /// </summary>
    private sealed class Backdrop : RasterBudget.IOwner
    {
        private readonly object _lock = new();
        private byte[] _pixels = [];
        private SKRectI _bounds;
        private RasterBudget.Ticket? _ticket;

        public SKImage? Filtered { get; private set; }

        /// <summary>
        /// Gets the filtered backdrop; null if it is not the one seen last, and is to be filtered
        /// while drawing it.
        /// </summary>
        public SKImage? Filter(SKImage source, SKRectI bounds, SKImageFilter filter)
        {
            using var pixmap = source.PeekPixels();

            if (pixmap is null)
            {
                return null;
            }

            var pixels = pixmap.GetPixelSpan();
            SKImage? filtered;
            List<RasterBudget.Ticket> evicted;

            lock (_lock)
            {
                if (_bounds != bounds || !pixels.SequenceEqual(_pixels))
                {
                    if (_ticket is not null)
                    {
                        RasterBudget.Remove(_ticket);
                        _ticket = null;
                    }

                    // not disposed: another thread may be drawing it, the finalizer takes care of it
                    Filtered = null;
                    _bounds = bounds;

                    if (_pixels.Length != pixels.Length)
                    {
                        _pixels = new byte[pixels.Length];
                    }

                    pixels.CopyTo(_pixels);
                    return null;
                }

                if (Filtered is not null)
                {
                    RasterBudget.Touch(_ticket!);
                    return Filtered;
                }

                using var surface = SKSurface.Create(new SKImageInfo(bounds.Width, bounds.Height, SKColorType.Rgba8888, SKAlphaType.Premul));

                if (surface is null)
                {
                    return null;
                }

                surface.Canvas.Clear(SKColors.Transparent);
                using var paint = new SKPaint { ImageFilter = filter };
                surface.Canvas.DrawImage(source, 0f, 0f, new SKSamplingOptions(SKFilterMode.Linear), paint);
                filtered = Filtered = surface.Snapshot();
                _ticket = new RasterBudget.Ticket(this, bounds.Width, bounds.Height);
                evicted = RasterBudget.Add(_ticket);
            }

            RasterBudget.Drop(evicted);
            return filtered;
        }

        void RasterBudget.IOwner.DropRaster(RasterBudget.Ticket ticket)
        {
            lock (_lock)
            {
                if (ReferenceEquals(_ticket, ticket))
                {
                    Filtered = null;
                    _ticket = null;
                }
            }
        }
    }
}

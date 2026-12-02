using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Platform;
using SimdSkia.Cpu;

namespace SimdSkia.Avalonia;

internal interface IRasterInteropFeature
{
    Type FeatureType { get; }
    object Create(DrawingContext context);
}

// Flush publishes all preceding drawing to the target. PixelsChanged makes
// the next GPU command or presentation consume an external raster write.
internal interface IWritableRasterBackend : ICanvasBackend
{
    void PixelsChanged();
}

internal sealed partial class DrawingContext
{
    private readonly IRasterInteropFeature? interop =
        (AvaloniaLocator.Current.GetService<IPlatformRenderInterface>() as RenderInterface)?.RasterInterop;
    private object? interopFeature;
    private List<RasterClip>? interopClips;
    private bool rasterLeased;

    internal readonly record struct RasterClip(PathGeometry Path, Matrix3 Matrix, bool Antialias, int Depth);

    private bool CanLeasePixels => target.Alpha != SimdSkia.AlphaFormat.Straight &&
        canvas is RasterCanvas or CpuOpacityLayer or IWritableRasterBackend;

    public object? GetFeature(Type type)
    {
        if (interop is null || type != interop.FeatureType || !CanLeasePixels) return null;
        Check();
        return interopFeature ??= interop.Create(this);
    }

    internal sealed class RasterLease : IDisposable
    {
        private DrawingContext? owner;
        private readonly RectF area;
        internal PixelBuffer Pixels { get; }
        internal int OffsetX { get; }
        internal int OffsetY { get; }
        internal RectF Clip { get; }
        internal Matrix3 Transform { get; }
        internal ReadOnlySpan<RasterClip> GeometryClips => owner is { } context
            ? CollectionsMarshal.AsSpan(context.interopClips)[(context.groups.TryPeek(out var group) ? group.InteropClipCount : 0)..]
            : throw new ObjectDisposedException(nameof(RasterLease));

        internal RasterLease(DrawingContext context)
        {
            context.Check();
            if (!context.CanLeasePixels) throw new NotSupportedException("This render target cannot be leased for raster drawing.");
            area = Intersect(context.clip, new(0, 0, context.target.Width, context.target.Height));
            Transform = context.DeviceMatrix;
            if (area.IsEmpty)
            {
                Pixels = PixelBuffer.Rent(1, 1);
                Clip = default;
            }
            else
            {
                context.canvas.Flush();
                var backing = context.target;
                if (context.canvas is CpuOpacityLayer compact)
                {
                    backing = compact.GetWritablePixels(area, out var x, out var y);
                    OffsetX = x;
                    OffsetY = y;
                }
                Pixels = backing.Share();
                Clip = CpuOpacityLayer.Offset(area, -OffsetX, -OffsetY);
            }
            owner = context;
            context.rasterLeased = true;
        }

        public void Dispose()
        {
            var context = Interlocked.Exchange(ref owner, null);
            if (context is null) return;
            try
            {
                if (area.IsEmpty) return;
                if (context.canvas is IWritableRasterBackend gpu) gpu.PixelsChanged();
                if (context.groups.Count != 0)
                    context.dirty = context.dirty is { } r ? new(Math.Min(r.Left, area.Left), Math.Min(r.Top, area.Top),
                        Math.Max(r.Right, area.Right), Math.Max(r.Bottom, area.Bottom)) : area;
            }
            finally { context.rasterLeased = false; Pixels.Dispose(); }
        }
    }
}

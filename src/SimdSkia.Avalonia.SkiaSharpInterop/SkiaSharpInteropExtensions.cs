#if SIMDSKIA_MANAGED_CANVAS
using CanvasFeature = SimdSkia.Avalonia.IManagedCanvasLeaseFeature;
using CanvasLeaseApi = SimdSkia.Avalonia.IManagedCanvasLease;
#else
using Avalonia.Skia;
using CanvasFeature = Avalonia.Skia.ISkiaSharpApiLeaseFeature;
using CanvasLeaseApi = Avalonia.Skia.ISkiaSharpApiLease;
#endif
using SkiaSharp;

namespace SimdSkia.Avalonia;

#if SIMDSKIA_MANAGED_CANVAS
public static class ManagedCanvasExtensions
#else
public static class SkiaSharpInteropExtensions
#endif
{
#if SIMDSKIA_MANAGED_CANVAS
    /// <summary>Exposes the active render target to custom operations compiled against SimdSkia.Compatibility.</summary>
    public static void UseManagedCanvasLease(this SimdSkiaOptions options)
#else
    /// <summary>Enables native SkiaSharp raster canvases for Avalonia custom draw operations.</summary>
    public static void UseSkiaSharpApiLease(this SimdSkiaOptions options)
#endif
    {
        ArgumentNullException.ThrowIfNull(options);
        options.RasterInterop = Factory.Instance;
    }

    private sealed class Factory : IRasterInteropFeature
    {
        internal static readonly Factory Instance = new();
        public Type FeatureType => typeof(CanvasFeature);
        public object Create(DrawingContext context) => new Feature(context);
    }

    private sealed class Feature(DrawingContext context) : CanvasFeature
    {
        public CanvasLeaseApi Lease() => new CanvasLease(context);
    }

    private sealed class CanvasLease : CanvasLeaseApi
    {
        private readonly DrawingContext.RasterLease lease;
        private SKSurface? surface;

        internal CanvasLease(DrawingContext context)
        {
            lease = new(context);
            try
            {
                var pixels = lease.Pixels;
                var format = pixels.Format switch
                {
                    PixelFormat.Bgra8888 => SKColorType.Bgra8888,
                    PixelFormat.Rgba8888 => SKColorType.Rgba8888,
                    PixelFormat.Alpha8 => SKColorType.Alpha8,
                    _ => throw new NotSupportedException("Unsupported native canvas pixel format.")
                };
                var info = new SKImageInfo(pixels.Width, pixels.Height, format,
                    pixels.Alpha == AlphaFormat.Opaque ? SKAlphaType.Opaque : SKAlphaType.Premul);
#if SIMDSKIA_MANAGED_CANVAS
                surface = SKSurface.SharePixels(info, pixels);
#else
                var pin = pixels.Pin();
                try
                {
                    surface = SKSurface.Create(info, pin.Address, pixels.RowBytes,
                        static (_, state) => ((PixelBufferPin)state).Dispose(), pin)
                        ?? throw new InvalidOperationException("SkiaSharp could not wrap the render target.");
                }
                catch { pin.Dispose(); throw; }
#endif
                var canvas = surface.Canvas;
                var r = lease.Clip;
                canvas.ClipRect(new(r.Left, r.Top, r.Right, r.Bottom));
                foreach (ref readonly var clip in lease.GeometryClips)
                {
                    SetMatrix(canvas, clip.Matrix);
#if SIMDSKIA_MANAGED_CANVAS
                    using var path = new SKPath(clip.Path);
#else
                    using var path = new SKPath { FillType = (SKPathFillType)clip.Path.FillRule };
                    AppendPath(path, clip.Path);
#endif
                    canvas.ClipPath(path, SKClipOperation.Intersect, clip.Antialias);
                }
                SetMatrix(canvas, lease.Transform);
                canvas.Save();
            }
            catch { surface?.Dispose(); lease.Dispose(); throw; }
        }

        private void SetMatrix(SKCanvas canvas, Matrix3 m)
        {
            var local = lease.OffsetX == 0 && lease.OffsetY == 0 ? m :
                new Matrix3(1, 0, -lease.OffsetX, 0, 1, -lease.OffsetY, 0, 0, 1) * m;
            var matrix = new SKMatrix(local.M00, local.M01, local.M02, local.M10, local.M11,
                local.M12, local.M20, local.M21, local.M22);
            canvas.SetMatrix(in matrix);
        }

#if !SIMDSKIA_MANAGED_CANVAS
        private static void AppendPath(SKPath path, PathGeometry source)
        {
            foreach (ref readonly var s in source.Segments)
            {
                switch (s.Verb)
                {
                    case PathVerb.Move: path.MoveTo(s.A.X, s.A.Y); break;
                    case PathVerb.Line: path.LineTo(s.A.X, s.A.Y); break;
                    case PathVerb.Quadratic: path.QuadTo(s.A.X, s.A.Y, s.B.X, s.B.Y); break;
                    case PathVerb.Conic: path.ConicTo(s.A.X, s.A.Y, s.B.X, s.B.Y, s.ConicWeight); break;
                    case PathVerb.Cubic: path.CubicTo(s.A.X, s.A.Y, s.B.X, s.B.Y, s.C.X, s.C.Y); break;
                    case PathVerb.Close: path.Close(); break;
                }
            }
        }

#endif
        public SKCanvas SkCanvas => SkSurface.Canvas;
        public SKSurface SkSurface => surface ?? throw new ObjectDisposedException(nameof(CanvasLease));
#if !SIMDSKIA_MANAGED_CANVAS
        public GRContext? GrContext => null;
        public ISkiaSharpPlatformGraphicsApiLease? TryLeasePlatformGraphicsApi() => null;
#endif
        // SimdSkia applies the parent group's opacity when it restores that layer.
        public double CurrentOpacity => 1;

        public void Dispose()
        {
            var held = Interlocked.Exchange(ref surface, null);
            if (held is null) return;
            try { held.Canvas.RestoreToCount(1); held.Flush(); }
            finally { try { held.Dispose(); } finally { lease.Dispose(); } }
        }
    }
}

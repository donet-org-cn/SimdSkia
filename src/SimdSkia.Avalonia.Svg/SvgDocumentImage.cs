using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Svg;
using Svg;
using Svg.Model;
using Svg.Model.Services;

namespace SimdSkia.Avalonia.Svg;

/// <summary>A static SVG document. Parsing is independent of the UI thread.
/// Draw and dispose on the same thread. Local fragment and embedded data references are allowed.</summary>
public sealed class SvgDocumentImage : IImage, IDisposable
{
    private static readonly SvgParameters Parameters = new(null, null, null,
        new SvgDocumentLoadOptions { ExternalResources = SvgExternalResourcePolicy.SameDocumentAndDataOnly });
    private ShimSkiaSharp.SKPicture? model;
    private readonly Point origin;
    private AvaloniaPicture? picture;
    private bool disposed;

    private SvgDocumentImage(ShimSkiaSharp.SKPicture model)
    {
        this.model = AlignGradientTransforms(model);
        origin = new(model.CullRect.Left, model.CullRect.Top);
        Size = new(model.CullRect.Width, model.CullRect.Height);
    }

    public Size Size { get; }

    // Svg.Controls.Avalonia 12.2 converts a shader's absolute SVG matrix into a brush transform
    // with a relative TopLeft origin. Undo that pivot so an offset path gets the same gradient as the SVG.
    private static ShimSkiaSharp.SKPicture AlignGradientTransforms(ShimSkiaSharp.SKPicture picture)
    {
        if (picture.Commands is not { } commands) return picture;
        ShimSkiaSharp.CanvasCommand[]? changed = null;
        for (int i = 0; i < commands.Count; i++)
        {
            var item = commands[i];
            if (item is ShimSkiaSharp.DrawPictureCanvasCommand { Picture: { } child } nested)
            {
                var next = AlignGradientTransforms(child);
                if (!ReferenceEquals(next, child)) (changed ??= commands.ToArray())[i] = nested with { Picture = next };
                continue;
            }
            if (item is not ShimSkiaSharp.DrawPathCanvasCommand { Path: { } path, Paint: { } paint } draw) continue;
            var bounds = path.Bounds;
            if (bounds.Left == 0 && bounds.Top == 0) continue;
            ShimSkiaSharp.SKMatrix Adjust(ShimSkiaSharp.SKMatrix matrix) =>
                ShimSkiaSharp.SKMatrix.CreateTranslation(-bounds.Left, -bounds.Top) * matrix *
                ShimSkiaSharp.SKMatrix.CreateTranslation(bounds.Left, bounds.Top);
            ShimSkiaSharp.SKShader? shader = paint.Shader switch
            {
                ShimSkiaSharp.LinearGradientShader { LocalMatrix: { IsIdentity: false } m } g => g with { LocalMatrix = Adjust(m) },
                ShimSkiaSharp.RadialGradientShader { LocalMatrix: { IsIdentity: false } m } g => g with { LocalMatrix = Adjust(m) },
                ShimSkiaSharp.TwoPointConicalGradientShader { LocalMatrix: { IsIdentity: false } m } g => g with { LocalMatrix = Adjust(m) },
                _ => null
            };
            if (shader is null) continue;
            var copy = paint.Clone();
            copy.Shader = shader;
            (changed ??= commands.ToArray())[i] = draw with { Paint = copy };
        }
        return changed is null ? picture : picture with { Commands = changed };
    }

    public static SvgDocumentImage? Load(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var document = SvgService.Open(stream, Parameters);
        var model = global::Svg.Skia.SvgSceneRuntime.CreateModel(document, SvgAssetLoader.Instance);
        if (model is null) return null;
        var b = model.CullRect;
        return float.IsFinite(b.Left) && float.IsFinite(b.Top) && float.IsFinite(b.Width) &&
            float.IsFinite(b.Height) && b.Width > 0 && b.Height > 0 ? new(model) : null;
    }

    public void Draw(global::Avalonia.Media.DrawingContext context, Rect sourceRect, Rect destRect)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (sourceRect.Width <= 0 || sourceRect.Height <= 0 || destRect.Width <= 0 || destRect.Height <= 0) return;
        if (model is { } source)
        {
            picture = AvaloniaPicture.Record(source);
            model = null;
        }
        var scale = Matrix.CreateScale(destRect.Width / sourceRect.Width, destRect.Height / sourceRect.Height);
        var matrix = Matrix.CreateTranslation(-origin.X - sourceRect.X, -origin.Y - sourceRect.Y)
            * scale * Matrix.CreateTranslation(destRect.X, destRect.Y);
        using var clip = context.PushClip(destRect);
        using var transform = context.PushTransform(matrix);
        picture?.Draw(context);
    }

    /// <summary>Rasterizes onto a transparent target of the requested dimensions.</summary>
    public RenderTargetBitmap Rasterize(PixelSize size)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (size.Width <= 0 || size.Height <= 0) throw new ArgumentOutOfRangeException(nameof(size));
        var result = new RenderTargetBitmap(size, new Vector(96, 96));
        try
        {
            using var drawing = result.CreateDrawingContext();
            Draw(drawing, new Rect(Size), new Rect(0, 0, size.Width, size.Height));
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        model = null;
        picture?.Dispose();
        picture = null;
    }
}

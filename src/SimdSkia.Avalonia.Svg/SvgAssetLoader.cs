using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Svg;
using ShimSkiaSharp;
using Svg.Model;
using SimdSkia.Imaging;

namespace SimdSkia.Avalonia.Svg;

internal sealed class SvgAssetLoader : ISvgAssetLoader
{
    internal static readonly SvgAssetLoader Instance = new();
    private readonly AvaloniaSvgAssetLoader assets = new();
    public bool EnableSvgFonts => assets.EnableSvgFonts;
    public SKImage LoadImage(Stream stream)
    {
        byte[] data = SKImage.FromStream(stream);
        if (ImageCodec.DetectFormat(data) != ImageFileFormat.Unknown)
        {
            var info = CodecBackend.ReadInfo(data);
            return new SKImage { Data = data, Width = info.Width, Height = info.Height };
        }
        using var encoded = new MemoryStream(data, writable: false);
        using var bitmap = new Bitmap(encoded);
        return new SKImage { Data = data, Width = bitmap.PixelSize.Width, Height = bitmap.PixelSize.Height };
    }
    public List<TypefaceSpan> FindTypefaces(string? text, SKPaint paint) => assets.FindTypefaces(text, paint);
    public SKPath? GetTextPath(string? text, SKPaint paint, float x, float y) => assets.GetTextPath(text, paint, x, y);

    public SKFontMetrics GetFontMetrics(SKPaint paint)
    {
        var metrics = (paint.Typeface.ToTypeface() ?? Typeface.Default).GlyphTypeface.Metrics;
        float scale = paint.TextSize / metrics.DesignEmHeight;
        return new SKFontMetrics { Top = metrics.Ascent * scale, Ascent = metrics.Ascent * scale,
            Descent = metrics.Descent * scale, Bottom = metrics.Descent * scale, Leading = metrics.LineGap * scale };
    }

    public float MeasureText(string? text, SKPaint paint, ref SKRect bounds)
    {
        float width = assets.MeasureText(text, paint, ref bounds);
        if (string.IsNullOrEmpty(text)) return width;
        var metrics = GetFontMetrics(paint);
        bounds = new(0, metrics.Ascent, width, metrics.Descent);
        return width;
    }
}

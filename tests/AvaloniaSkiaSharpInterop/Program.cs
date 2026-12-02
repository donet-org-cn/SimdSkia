using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SimdSkia.Avalonia;
using SimdSkia.ControlValidation;
using SkiaSharp;

bool enabled = !args.Contains("--disabled");
AppBuilder.Configure<Application>().UseStandardRuntimePlatformSubsystem().UseManagedHeadless()
    .UseSimdSkia(o =>
    {
        o.FontFiles.Add(Path.GetFullPath("baseline/fonts/ZCOOLXiaoWei-Regular.ttf"));
        if (enabled) o.UseSkiaSharpApiLease();
    }).SetupWithoutStarting();

using var target = new RenderTargetBitmap(new PixelSize(540, 400), new Vector(144, 144));
using (var drawing = target.CreateDrawingContext())
{
    drawing.FillRectangle(Brushes.Blue, new Rect(0, 0, 360, 267));
    using (drawing.PushTransform(Matrix.CreateTranslation(14, 10)))
    using (drawing.PushClip(new Rect(0, 0, 300, 220)))
    using (drawing.PushOpacity(.5))
    using (drawing.PushGeometryClip(new EllipseGeometry(new Rect(10, 10, 160, 90))))
    {
        drawing.Custom(new Operation(enabled));
    }
    drawing.FillRectangle(Brushes.Yellow, new Rect(35, 30, 3, 3));
}
using var stream = new MemoryStream();
target.Save(stream, PngBitmapEncoderOptions.Default);
stream.Position = 0;
using var image = SKBitmap.Decode(stream);
var center = image.GetPixel(120, 75);
if (enabled ? center is not { Red: >= 126 and <= 129, Green: 0, Blue: >= 126 and <= 129, Alpha: 255 }
            : center != SKColors.Blue)
    throw new InvalidOperationException($"Unexpected group color {center}.");
if (image.GetPixel(38, 32) != SKColors.Blue || image.GetPixel(5, 5) != SKColors.Blue ||
    image.GetPixel(54, 47) != SKColors.Yellow)
    throw new InvalidOperationException("Clip, DPI transform or subsequent managed drawing failed.");
Console.WriteLine($"PASS native lease enabled={enabled}, clip, DPI, compact opacity layer, disposal and draw order.");

sealed class Operation(bool enabled) : ICustomDrawOperation
{
    public Rect Bounds => new(0, 0, 260, 180);
    public bool HitTest(Point p) => false;
    public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);
    public void Dispose() { }
    public void Render(ImmediateDrawingContext context)
    {
        var feature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
        if ((feature is not null) != enabled) throw new InvalidOperationException("Incorrect feature registration.");
        if (feature is null) return;
        using var lease = feature.Lease();
        if (lease.GrContext is not null || lease.TryLeasePlatformGraphicsApi() is not null || lease.CurrentOpacity != 1)
            throw new InvalidOperationException("Incorrect raster lease capabilities or opacity.");
        bool rejected = false;
        try { using var nested = feature.Lease(); }
        catch (InvalidOperationException) { rejected = true; }
        if (!rejected) throw new InvalidOperationException("Two simultaneous leases succeeded.");
        using var paint = new SKPaint { Color = SKColors.Red };
        lease.SkCanvas.DrawRect(0, 0, 260, 180, paint);
        lease.Dispose();
        using var second = feature.Lease();
    }
}

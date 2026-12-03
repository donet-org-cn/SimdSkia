using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Svg;
using SimdSkia;
using SimdSkia.Cpu;
#if !AVALONIA11
using SimdSkia.Avalonia;
using SimdSkia.ControlValidation;
#endif

var builder = AppBuilder.Configure<Application>();
#if AVALONIA11
builder.UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia();
#else
builder.UseStandardRuntimePlatformSubsystem().UseManagedHeadless().UseSimdSkia();
#endif
builder.SetupWithoutStarting();

// Exercise the SVG document parser, paint conversion and the active renderer.
// Pixel checks also detect renderers that quietly discard unsupported commands.
const string svg = """
    <svg xmlns="http://www.w3.org/2000/svg" width="80" height="40" viewBox="0 0 40 20">
      <defs><linearGradient id="g" gradientUnits="userSpaceOnUse" x1="2" y1="2" x2="22" y2="2">
        <stop offset="0" stop-color="red"/><stop offset="1" stop-color="blue"/>
      </linearGradient></defs>
      <rect x="2" y="2" width="20" height="10" fill="url(#g)"/>
      <g transform="translate(26,3)"><path d="M0 0h10v10H0z" fill="#00ff00"/></g>
    </svg>
    """;
using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(svg));
IImage image = new SvgImage { Source = SvgSource.Load(input) };
if (image.Size != new Size(80,40)) throw new InvalidOperationException("Incorrect SVG viewport.");
using var rendered = new RenderTargetBitmap(new(80,40),new(96,96));
// SimdSkia.Core/Cpu can also supply images to an application using the Avalonia 11 renderer.
using var pixels = new PixelBuffer(5,5,SimdSkia.PixelFormat.Bgra8888,SimdSkia.AlphaFormat.Premultiplied);
using var raster = new RasterCanvas(pixels);
raster.Execute(DrawingCommand.Clear(new Rgba32(255,200,0,255)));
using var pin = pixels.Pin();
using var marker = new Bitmap(PixelFormats.Bgra8888, Avalonia.Platform.AlphaFormat.Premul, pin.Address, new(5,5), new(96,96), pixels.RowBytes);
using (var draw = rendered.CreateDrawingContext())
{
    draw.DrawImage(image, new Rect(image.Size));
    draw.DrawImage(marker, new Rect(74,33,5,5));
}

// Normalize the platform bitmap format before comparing channels.
var buffer = new byte[80*40*4];
var pinned = GCHandle.Alloc(buffer, GCHandleType.Pinned);
try { rendered.CopyPixels(default, pinned.AddrOfPinnedObject(), buffer.Length, 80*4); }
finally { pinned.Free(); }
if (rendered.Format != PixelFormats.Bgra8888 && rendered.Format != PixelFormats.Rgba8888)
    throw new InvalidOperationException($"Unexpected pixel format {rendered.Format}.");
int red = rendered.Format == PixelFormats.Bgra8888 ? 2 : 0;
Color Pixel(int x, int y)
{
    int i = (80*y+x)*4;
    return Color.FromArgb(buffer[i+3], buffer[i+red], buffer[i+1], buffer[i+2-red]);
}
if (Pixel(0,0).A != 0 || Pixel(7,10).R <= 200 || Pixel(40,10).B <= 200 ||
    Pixel(60,12) != Colors.Lime || Pixel(76,35) != Color.FromRgb(255,200,0))
    throw new InvalidOperationException($"SVG or bitmap mismatch: {Pixel(0,0)}, {Pixel(7,10)}, {Pixel(40,10)}, {Pixel(60,12)}, {Pixel(76,35)}.");
Console.WriteLine($"PASS Avalonia {typeof(Application).Assembly.GetName().Version}, SVG document gradient, transformed path, transparency and SimdSkia bitmap.");

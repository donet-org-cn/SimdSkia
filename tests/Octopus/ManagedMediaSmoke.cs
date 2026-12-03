#if OCTOPUS_MANAGED_DRAWING
using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.VisualTree;
using Octopus.App.Files.Images;
using Octopus.App.Services;
using Octopus.App.Updates;
using SimdSkia.Animation;
using SkiaSharp;
using StreamMark.Avalonia.Rendering;

namespace Octopus.App;

internal static class ManagedMediaSmoke
{
    internal static async Task RunAsync(string output)
    {
        await Task.Run(() => { CheckThumbnails(output); CheckLottie(); CheckLargeAnimations(); });
        const string markdown = "# Architecture\n\n```mermaid\nflowchart LR\n    A[Client] --> B[Host]\n```";
        var view = new UpdateNotesView(markdown);
        var window = new Window { Width = 600, Height = 360, Content = view, ShowInTaskbar = false,
            RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Light };
        window.Show();
        try
        {
            var sw = Stopwatch.StartNew();
            while (!view.GetVisualDescendants().OfType<DiagramBlockView>().Any(d => d.IsShowingDiagram))
            {
                if (sw.Elapsed.TotalSeconds > 12) throw new InvalidDataException("Markdown did not switch to the Mermaid diagram.");
                await Task.Delay(30);
            }
            using var screen = new RenderTargetBitmap(new(600, 360), new(96, 96));
            screen.Render(window);
            screen.Save(Path.Combine(output, "mermaid.png"), PngBitmapEncoderOptions.Default);
        }
        finally { window.Close(); }
        await Task.Run(() => CheckSvg(output));
        using var process = Process.GetCurrentProcess();
        string[] modules = process.Modules.Cast<ProcessModule>().Select(m => m.ModuleName).ToArray();
        File.WriteAllLines(Path.Combine(output,"modules.txt"),modules);
        if (modules.Any(m => m.Contains("libSkiaSharp",StringComparison.OrdinalIgnoreCase) ||
            m.Contains("libSkottie",StringComparison.OrdinalIgnoreCase))) throw new InvalidDataException("Native Skia loaded.");
    }

    private static void CheckSvg(string output)
    {
        const string svg = """
            <svg xmlns="http://www.w3.org/2000/svg" xmlns:xlink="http://www.w3.org/1999/xlink" width="50" height="25" viewBox="5 10 50 25">
              <defs><linearGradient id="g"><stop stop-color="red"/><stop offset="1" stop-color="blue"/></linearGradient>
                <clipPath id="cut"><rect x="8" y="13" width="25" height="12"/></clipPath></defs>
              <g clip-path="url(#cut)"><rect x="8" y="13" width="25" height="16" fill="url(#g)"/></g>
              <path d="M38 14h8v8h-8z" fill="#00ff00"/>
              <text x="8" y="33" font-family="Arial" font-size="6" fill="black">SVG</text>
              <image x="47" y="13" width="5" height="5" xlink:href="EMBEDDED"/>
              <image x="47" y="23" width="5" height="5" xlink:href="EXTERNAL"/>
            </svg>
            """;
        string local = Path.Combine(output, "external.png");
        string embedded;
        using (var marker = new SKBitmap(4,4))
        {
            marker.Erase(SKColors.Magenta);
            using var data = marker.Encode(SKEncodedImageFormat.Png,100);
            var png = data.ToArray();
            File.WriteAllBytes(local,png);
            embedded = "data:image/png;base64," + Convert.ToBase64String(png);
        }
        var preview = ImageDecoders.DecodeSvg(Encoding.UTF8.GetBytes(svg.Replace("EXTERNAL",new Uri(local).AbsoluteUri).Replace("EMBEDDED",embedded)))
            ?? throw new InvalidDataException("SVG preview failed.");
        using var bitmap = preview.Bitmap;
        if (preview.Info.Width != 50 || preview.Info.Height != 25 || bitmap.PixelSize != new PixelSize(400,200))
            throw new InvalidDataException("SVG viewport or preview scale changed.");
        bitmap.Save(Path.Combine(output,"svg.png"),PngBitmapEncoderOptions.Default);
        var red = Pixel(bitmap,36,55); var blue = Pixel(bitmap,205,55); var green = Pixel(bitmap,286,54);
        if (red.Red < 190 || blue.Blue < 180 || green.Green < 230 || Pixel(bitmap,180,140).Alpha != 0 ||
            Pixel(bitmap,352,40) != SKColors.Magenta ||
            Pixel(bitmap,352,120).Alpha != 0) throw new InvalidDataException($"SVG paint, clipping or external resource policy failed ({red}, {blue}, {green}).");
    }

    private static unsafe SKColor Pixel(Bitmap bitmap, int x, int y)
    {
        byte* p = stackalloc byte[4];
        bitmap.CopyPixels(new PixelRect(x,y,1,1),(nint)p,4,4);
        return bitmap.Format == PixelFormats.Bgra8888 ? new(p[2],p[1],p[0],p[3]) : new(p[0],p[1],p[2],p[3]);
    }

    private static void CheckThumbnails(string output)
    {
        SKColor[] colors = [SKColors.Red, SKColors.Lime, SKColors.Blue, SKColors.Yellow];
        using var bitmap = new SKBitmap(256,128,SKColorType.Rgba8888,SKAlphaType.Opaque);
        using (var canvas = new SKCanvas(bitmap))
        using (var paint = new SKPaint())
            for (int i=0;i<4;i++) { paint.Color=colors[i]; canvas.DrawRect((i%2)*128,(i/2)*64,128,64,paint); }
        using var data = bitmap.Encode(SKEncodedImageFormat.Jpeg,98);
        byte[] jpeg = data.ToArray();
        int[][] expected = [[0,1,2,3],[1,0,3,2],[3,2,1,0],[2,3,0,1],[0,2,1,3],[2,0,3,1],[3,1,2,0],[1,3,0,2]];
        for (byte orientation = 1; orientation <= 8; orientation++)
        {
            byte[] exif = [0xff,0xe1,0,34,69,120,105,102,0,0,73,73,42,0,8,0,0,0,1,0,0x12,1,3,0,1,0,0,0,orientation,0,0,0,0,0,0,0];
            string file = Path.Combine(output,$"orientation-{orientation}.jpg");
            File.WriteAllBytes(file,[..jpeg.AsSpan(0,2),..exif,..jpeg.AsSpan(2)]);
            using var icon = ProjectIconStore.MakeThumbnail(file,32) ?? throw new InvalidDataException("Project icon decode failed.");
            using var result = SKBitmap.FromImage(icon);
            for (int i=0;i<4;i++)
            {
                var actual = result.GetPixel(8+(i%2)*16,8+(i/2)*16);
                var want = colors[expected[orientation-1][i]];
                if (Math.Abs(actual.Red-want.Red)+Math.Abs(actual.Green-want.Green)+Math.Abs(actual.Blue-want.Blue)>65)
                    throw new InvalidDataException($"EXIF orientation {orientation} corner {i}: {actual} vs {want}.");
            }
        }
    }

    private static void CheckLottie()
    {
        using var input = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "floating-circle.json"));
        using var animation = LottieShapeAnimation.Load(input);
        using var surface = SKSurface.Create(new SKImageInfo(100,100))!;
        foreach (var (seconds, y, empty) in new[] { (0d, 80, 17), (1d, 18, 80) })
        {
            surface.Canvas.Clear(SKColors.Transparent);
            animation.Render(surface.Canvas,new(0,0,100,100),TimeSpan.FromSeconds(seconds));
            using var snapshot = surface.Snapshot(); using var bmp = SKBitmap.FromImage(snapshot);
            if (bmp.GetPixel(50,y).Blue < 200 || bmp.GetPixel(50,empty).Alpha != 0) throw new InvalidDataException("Lottie timeline differs.");
        }
        using var unsupported = new MemoryStream("""{"fr":30,"ip":0,"op":10,"w":10,"h":10,"layers":[{"ty":2}]}"""u8.ToArray());
        try { using var ignored = LottieShapeAnimation.Load(unsupported); }
        catch (NotSupportedException) { return; }
        throw new InvalidDataException("Unsupported Lottie image layer was silently accepted.");
    }

    private static void CheckLargeAnimations()
    {
        foreach (string encoded in new[] {
            "R0lGODlhBAAEAIEAAP8AAAAAAAAAAAAAACH/C05FVFNDQVBFMi4wAwECAAAh+QQAAwAAACwAAAAABAAEAAAICQABCBxIsCCAgAAh+QQBBwABACwAAAAABAAEAIEA/wAAAAAAAAAAAAAICQABCBxIsCCAgAA7",
            "UklGRoQAAABXRUJQVlA4WAoAAAACAAAAAwAAAwAAQU5JTQYAAAAAAAAAAgBBTk1GKAAAAAAAAAAAAAMAAAMAAB4AAAJWUDhMDwAAAC8DwAAABxD9j/4HIqL/AQBBTk1GKAAAAAAAAAAAAAMAAAMAAEYAAABWUDhMDwAAAC8DwAAAB9D/iP4HIqL/AQA=" })
        {
            byte[] b=Convert.FromBase64String(encoded);
            bool gif=b[0]=='G'; int offset=gif?6:24; int width=gif?1320:1319;
            b[offset]=(byte)width; b[offset+1]=(byte)(width>>8);
            if (!ManagedAnimationPreview.TryDecode(b,out var a) || a is null) throw new InvalidDataException("Scaled animation was declined.");
            try
            {
                if(a.OriginalSize!=new PixelSize(1320,4) || a.Frames.Any(f => f.PixelSize!=new PixelSize(1280,4)) ||
                    Pixel(a.Frames[0],1,1).Red<240 || Pixel(a.Frames[1],1,1).Green<240)
                    throw new InvalidDataException("Scaled frame content or original dimensions differ.");
            }
            finally { foreach(var frame in a.Frames) frame.Dispose(); }
        }
    }
}
#endif

using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using SimdSkia;
using SimdSkia.Pdf;
using SkiaSharp;

var first = PathGeometry.Rectangle(new(0, 0, 64, 64));
var second = PathGeometry.Rectangle(new(19, 17, 80, 82));
var curve = new PathGeometry([new(PathVerb.Move, new(0, 0)),
    new(PathVerb.Cubic, new(0, 100), new(100, 100), new(100, 0)), new(PathVerb.Close, default)]);
var star = new PathGeometry([new(PathVerb.Move, new(50, 0)), new(PathVerb.Line, new(80, 90)),
    new(PathVerb.Line, new(0, 35)), new(PathVerb.Line, new(100, 35)), new(PathVerb.Line, new(20, 90)), new(PathVerb.Close, default)], FillRule.EvenOdd);
byte[] pdf = File.ReadAllBytes(args[0]);
using var source = new SKBitmap(256,256);
new Random(193).NextBytes(source.GetPixelSpan());
using var encoded = source.Encode(SKEncodedImageFormat.Png,100);
byte[] png = encoded.ToArray();
using var reader = PdfReader.Open(pdf);
var measurements = new List<Measurement>();
int sink = 0;
Measure("rectangle-intersect", () => PathBoolean.Combine(first, second, 1).Segments.Length);
Measure("curve-intersect", () => PathBoolean.Combine(curve, second, 1).Segments.Length);
Measure("self-crossing-xor", () => PathBoolean.Combine(star, second, 3).Segments.Length);
#if EXTRA_GEOMETRY
int sequence = 0;
Measure("fresh-crossing-mixed", () =>
{
    int sample = sequence++;
    float dx = (sample & 127) / 8f, dy = ((sample >> 7) & 127) / 16f;
    var polygon = new PathGeometry([new(PathVerb.Move, new(50 + dx, dy)),
        new(PathVerb.Line, new(80, 90)), new(PathVerb.Line, new(0, 35 + dy)),
        new(PathVerb.Line, new(100, 35)), new(PathVerb.Line, new(20 + dx, 90)), new(PathVerb.Close, default)],
        (sample & 1) == 0 ? FillRule.EvenOdd : FillRule.Winding);
    var rectangle = PathGeometry.Rectangle(new(19 + dy,17,80,82 - dx));
    return PathBoolean.Combine(polygon,rectangle,(sample & int.MaxValue) % 5).Segments.Length;
});
#endif
Measure("curve-hit-miss", () => PathBoolean.Contains(curve, 120, 90) ? 1 : 0);
Measure("png-stream-decode", () => { using var stream = new MemoryStream(png,0,png.Length,false,true);
    using var bitmap=SKBitmap.Decode(stream); return bitmap.Width; });
Measure("png-bounds-span", () => SKBitmap.DecodeBounds(png.AsSpan()).Width);
Measure("pdf-open", () => { using var document = PdfReader.Open(pdf); return document.PageCount; });
Measure("pdf-render-144dpi", () => { using var page = reader.RenderPage(1, 144); return page.Bitmap.GetPixel(60, 60).Red; });
Measure("pdf-open-and-render-144dpi", () => { using var document=PdfReader.Open(pdf);
    using var page=document.RenderPage(1,144); return page.Bitmap.GetPixel(60,60).Red; });
File.WriteAllText(args[1], JsonSerializer.Serialize(new Results(measurements,sink), BenchJson.Default.Results));

void Measure(string name, Func<int> action)
{
    if (args.Length > 2 && !args.AsSpan(2).Contains(name)) return;
    var watch = Stopwatch.StartNew();
    do { sink ^= action(); } while (watch.ElapsedMilliseconds < 400);
    for (int round = 0; round < 5; round++)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        using var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        long start = GC.GetAllocatedBytesForCurrentThread();
        int count = 0;
        watch.Restart();
        do { sink ^= action(); count++; } while (watch.ElapsedMilliseconds < 350);
        watch.Stop();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        measurements.Add(new(name, round, count, watch.Elapsed.TotalMicroseconds / count,
            (process.TotalProcessorTime - cpu).TotalMicroseconds / count, (double)bytes / count));
    }
}

internal record Measurement(string Name, int Round, int Count, double Us, double CpuUs, double Bytes);
internal record Results(List<Measurement> Measurements, int Sink);
[JsonSourceGenerationOptions(PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase, WriteIndented=true)]
[JsonSerializable(typeof(Results))]
internal partial class BenchJson : JsonSerializerContext;

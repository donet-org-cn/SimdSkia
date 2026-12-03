using System.Text;
using SimdSkia.Animation;
using SkiaSharp;

const string json = """
    {"fr":10,"ip":5,"op":25,"w":40,"h":20,"layers":[
      {"ty":4,"ip":5,"op":25,"ks":{"o":{"k":50},"p":{"k":[0,0]}},
       "shapes":[{"ty":"gr","it":[
         {"ty":"rc","p":{"k":[0,0]},"s":{"k":[8,8]},"r":{"k":2}},
         {"ty":"fl","c":{"k":[1,0,0]},"o":{"k":100}},
         {"ty":"tr","p":{"a":1,"k":[{"t":5,"s":[5,8],"e":[29,8],"h":1},{"t":15,"s":[29,8]}]}}
       ]}]},
      {"ty":4,"ks":{},"shapes":[
        {"ty":"sh","ks":{"k":{"c":false,"v":[[3,16],[15,16]],"i":[[0,0],[-3,-8]],"o":[[3,-8],[0,0]]}}},
        {"ty":"st","w":{"k":2},"c":{"k":[0,0,1]},"o":{"k":100},"lc":2}
      ]}
    ]}
    """;
using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
using var animation = LottieShapeAnimation.Load(stream);
if (animation.Duration != TimeSpan.FromSeconds(2)) throw new Exception("Composition in/out points.");
using var surface = SKSurface.Create(new SKImageInfo(80,60))!;
foreach (var (t, center, empty) in new[] { (0.9,10,58), (1.0,58,10) })
{
    surface.Canvas.Clear(SKColors.Transparent);
    animation.Render(surface.Canvas,new(0,0,80,60),TimeSpan.FromSeconds(t));
    using var image = surface.Snapshot();
    using var pixels = SKBitmap.FromImage(image);
    var box = pixels.GetPixel(center,26);
    if (box.Red < 245 || box.Alpha is < 126 or > 129 || pixels.GetPixel(empty,26).Alpha != 0 ||
        pixels.GetPixel(18,30).Blue < 230 || pixels.GetPixel(10,2).Alpha != 0)
        throw new Exception($"Lottie group transform, hold, opacity, cubic stroke or aspect fit at {t}: {box}.");
}
foreach (var invalid in new[] { json.Replace("\"ty\":\"rc\"", "\"ty\":\"tm\""), json.Replace("\"ks\":{}", "\"parent\":1,\"ks\":{}") })
{
    using var input = new MemoryStream(Encoding.UTF8.GetBytes(invalid));
    try { using var ignored = LottieShapeAnimation.Load(input); }
    catch (NotSupportedException) { continue; }
    throw new Exception("An unsupported animation was accepted.");
}
Console.WriteLine("PASS group, rounded rectangle, Bezier stroke, hold keyframe, in point, aspect fit, group opacity and unsupported operators.");

using System.Numerics;
using System.Text.Json;
using SkiaSharp;

namespace SimdSkia.Animation;

/// <summary>Renders self-contained 2D Lottie shape animations onto a managed canvas.
/// Unsupported layer types, effects and shape operators are reported when loading the document.</summary>
public sealed partial class LottieShapeAnimation : IDisposable
{
    private readonly record struct Layer(float From, float To, float Start, float Stretch, Transform Transform, Group Shapes);
    private readonly Layer[] layers;
    private readonly float firstFrame, lastFrame, rate;
    private bool disposed;
    public SKSize Size { get; }
    public TimeSpan Duration { get; }

    public static LottieShapeAnimation Load(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        try
        {
            using var json = JsonDocument.Parse(stream);
            return new(json.RootElement);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException)
        {
            throw new InvalidDataException("Invalid Lottie shape animation.", e);
        }
    }

    private LottieShapeAnimation(JsonElement root)
    {
        firstFrame = Num(root, "ip", 0);
        lastFrame = Num(root, "op", 0);
        rate = Num(root, "fr", 0);
        Size = new(Num(root, "w", 0), Num(root, "h", 0));
        if (firstFrame >= lastFrame || rate <= 0 || Size.Width <= 0 || Size.Height <= 0)
            throw new InvalidDataException("Invalid Lottie viewport or timeline.");
        Duration = TimeSpan.FromSeconds(((double)lastFrame - firstFrame) / rate);
        List<Layer> parsed = [];
        try
        {
            foreach (var layer in root.GetProperty("layers").EnumerateArray())
            {
                if (Hidden(layer)) continue;
                if (Num(layer, "ty", -1) != 4 || Num(layer, "ddd", 0) != 0 || Num(layer, "bm", 0) != 0 ||
                    Num(layer, "tt", 0) != 0 || Num(layer, "td", 0) != 0 || Num(layer, "ao", 0) != 0 ||
                    layer.TryGetProperty("parent", out _) || NonEmpty(layer, "masksProperties") || NonEmpty(layer, "ef"))
                    throw new NotSupportedException("Only independent 2D Lottie shape layers with normal blending are supported.");
                float stretch = Num(layer, "sr", 1);
                if (stretch == 0) throw new InvalidDataException("Invalid Lottie layer time stretch.");
                parsed.Add(new(Num(layer, "ip", firstFrame), Num(layer, "op", lastFrame), Num(layer, "st", 0), stretch,
                    new(layer.GetProperty("ks")), new(layer.GetProperty("shapes"))));
            }
            layers = parsed.ToArray();
        }
        catch { foreach (var layer in parsed) layer.Shapes.Dispose(); throw; }
    }

    /// <summary>Draws one frame, fitting the composition inside the destination and preserving its aspect ratio.</summary>
    public void Render(SKCanvas canvas, SKRect destination, TimeSpan time)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(canvas);
        if (destination.Width <= 0 || destination.Height <= 0) return;
        float frame = (float)Math.Clamp(firstFrame + time.TotalSeconds * rate, firstFrame, MathF.BitDecrement(lastFrame));
        int saved = canvas.Save();
        try
        {
            float scale = Math.Min(destination.Width / Size.Width, destination.Height / Size.Height);
            canvas.Translate(destination.MidX - Size.Width * scale / 2, destination.MidY - Size.Height * scale / 2);
            canvas.Scale(scale);
            canvas.ClipRect(new(0, 0, Size.Width, Size.Height));
            for (int i = layers.Length - 1; i >= 0; i--)
            {
                ref readonly var layer = ref layers[i];
                if (frame < layer.From || frame >= layer.To) continue;
                int count = canvas.Save();
                try
                {
                    // Layer transform keys use composition time. Shape keys use the layer's local clock.
                    if (layer.Transform.Apply(canvas, frame))
                        layer.Shapes.Draw(canvas, (frame - layer.Start) / layer.Stretch);
                }
                finally { canvas.RestoreToCount(count); }
            }
        }
        finally { canvas.RestoreToCount(saved); }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        foreach (var layer in layers) layer.Shapes.Dispose();
    }

    private static float Num(JsonElement e, string key, float fallback) =>
        e.TryGetProperty(key, out var v) ? AnimatedVector.Number(v) : fallback;
    private static bool NonEmpty(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.GetArrayLength() > 0;
    private static bool Hidden(JsonElement e) => e.TryGetProperty("hd", out var v) && v.ValueKind == JsonValueKind.True;
    private static byte Byte(float value) => (byte)Math.Clamp(MathF.Round(value * 255), 0, 255);

    private sealed class Transform
    {
        private readonly AnimatedVector anchor, position, scale, rotation, opacity;
        internal Transform(JsonElement e)
        {
            if (e.TryGetProperty("rx", out _) || e.TryGetProperty("or", out _) ||
                e.TryGetProperty("sk", out var skew) && (!skew.TryGetProperty("k", out var s) ||
                    s.ValueKind != JsonValueKind.Number || AnimatedVector.Number(s) != 0))
                throw new NotSupportedException("Lottie 3D and skew transforms are unsupported.");
            anchor = AnimatedVector.Read(e, "a");
            position = AnimatedVector.Read(e, "p");
            scale = AnimatedVector.Read(e, "s", new(100));
            rotation = AnimatedVector.Read(e, "r");
            opacity = AnimatedVector.Read(e, "o", new(100));
        }

        internal bool Apply(SKCanvas c, float t)
        {
            byte alpha = Byte(opacity.At(t).X / 100);
            if (alpha == 0) return false;
            var p = position.At(t); var a = anchor.At(t); var s = scale.At(t);
            c.Translate(p.X, p.Y);
            c.RotateDegrees(rotation.At(t).X);
            c.Scale(s.X / 100, s.Y / 100);
            c.Translate(-a.X, -a.Y);
            if (alpha < 255)
            {
                using var paint = new SKPaint { Color = SKColors.White.WithAlpha(alpha) };
                c.SaveLayer(paint);
            }
            return true;
        }
    }

    private interface IDrawing : IDisposable { void Draw(SKCanvas canvas, float frame); }

    private sealed class Group : IDrawing
    {
        private readonly List<IDrawing> drawings = [];
        private readonly Transform? transform;
        internal Group(JsonElement shapes)
        {
            List<Shape> paths = [];
            bool nested = false;
            try
            {
                foreach (var shape in shapes.EnumerateArray())
                {
                    if (Hidden(shape)) continue;
                    if (Num(shape, "bm", 0) != 0) throw new NotSupportedException("Unsupported Lottie shape blend mode.");
                    string? kind = shape.GetProperty("ty").GetString();
                    switch (kind)
                    {
                        case "tr": transform = new(shape); break;
                        case "gr": drawings.Add(new Group(shape.GetProperty("it"))); nested = true; break;
                        case "el": case "rc": case "sh": paths.Add(new(kind, shape)); break;
                        case "fl": case "st":
                            if (nested) throw new NotSupportedException("Lottie paints inherited by nested groups are unsupported.");
                            drawings.Add(new PaintedShape(paths.ToArray(), shape, kind == "st")); break;
                        default: throw new NotSupportedException($"Unsupported Lottie shape operator '{kind}'.");
                    }
                }
            }
            catch { Dispose(); throw; }
        }
        public void Draw(SKCanvas canvas, float t)
        {
            int count = canvas.Save();
            try
            {
                if (transform is not null && !transform.Apply(canvas,t)) return;
                for (int i = drawings.Count - 1; i >= 0; i--) drawings[i].Draw(canvas,t);
            }
            finally { canvas.RestoreToCount(count); }
        }
        public void Dispose() { foreach (var d in drawings) d.Dispose(); }
    }
}

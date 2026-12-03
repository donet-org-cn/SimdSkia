using System.Numerics;
using System.Text.Json;
using SkiaSharp;

namespace SimdSkia.Animation;

public sealed partial class LottieShapeAnimation
{
    private sealed class Shape
    {
        private readonly string kind;
        private readonly AnimatedVector position, size, radius;
        private readonly SKPoint[]? vertices, incoming, outgoing;
        private readonly bool closed;
        private readonly SKPathDirection direction;
        internal bool IsStatic => position.IsStatic && size.IsStatic && radius.IsStatic;

        internal Shape(string kind, JsonElement data)
        {
            this.kind = kind;
            direction = Num(data, "d", 1) == 3 ? SKPathDirection.CounterClockwise : SKPathDirection.Clockwise;
            if (kind == "sh")
            {
                var ks = data.GetProperty("ks");
                var path = ks.GetProperty("k");
                if (path.ValueKind != JsonValueKind.Object || ks.TryGetProperty("x", out _))
                    throw new NotSupportedException("Animated Lottie path morphs are unsupported.");
                static SKPoint[] Points(JsonElement p) => p.EnumerateArray().Select(item =>
                {
                    var v = AnimatedVector.Vector(item); return new SKPoint(v.X, v.Y);
                }).ToArray();
                vertices = Points(path.GetProperty("v"));
                incoming = Points(path.GetProperty("i")); outgoing = Points(path.GetProperty("o"));
                if (vertices.Length != incoming.Length || vertices.Length != outgoing.Length)
                    throw new InvalidDataException("Lottie path handles do not match its vertices.");
                closed = path.GetProperty("c").GetBoolean();
            }
            else
            {
                position = AnimatedVector.Read(data, "p"); size = AnimatedVector.Read(data, "s");
                radius = AnimatedVector.Read(data, "r");
            }
        }

        internal void Append(SKPath path, float t)
        {
            if (vertices is { } v)
            {
                if (v.Length == 0) return;
                path.MoveTo(v[0]);
                for (int i = 1; i < v.Length + (closed ? 1 : 0); i++)
                {
                    int next = i % v.Length, previous = i - 1;
                    path.CubicTo(v[previous] + outgoing![previous], v[next] + incoming![next], v[next]);
                }
                if (closed) path.Close();
                return;
            }
            var p = position.At(t); var s = size.At(t);
            var bounds = new SKRect(p.X-s.X/2, p.Y-s.Y/2, p.X+s.X/2, p.Y+s.Y/2);
            if (kind == "el") path.AddOval(bounds, direction);
            else
            {
                float r = Math.Clamp(radius.At(t).X, 0, Math.Max(0, Math.Min(s.X, s.Y)/2));
                if (r == 0) path.AddRect(bounds, direction); else path.AddRoundRect(bounds, r, r, direction);
            }
        }
    }

    private sealed class PaintedShape : IDrawing
    {
        private readonly Shape[] shapes;
        private readonly SKPath? cached;
        private readonly AnimatedVector color, opacity, width;
        private readonly bool stroke;
        private readonly SKStrokeCap cap;
        private readonly SKStrokeJoin join;
        private readonly float miter;
        private readonly SKPathFillType fill;

        internal PaintedShape(Shape[] shapes, JsonElement style, bool stroke)
        {
            if (stroke && NonEmpty(style,"d")) throw new NotSupportedException("Dashed Lottie strokes are unsupported.");
            this.shapes = shapes; this.stroke = stroke;
            color = AnimatedVector.Read(style, "c"); opacity = AnimatedVector.Read(style, "o", new(100));
            width = AnimatedVector.Read(style, "w", new(1));
            cap = Num(style,"lc",1) switch { 2 => SKStrokeCap.Round, 3 => SKStrokeCap.Square, _ => SKStrokeCap.Butt };
            join = Num(style,"lj",1) switch { 2 => SKStrokeJoin.Round, 3 => SKStrokeJoin.Bevel, _ => SKStrokeJoin.Miter };
            miter = Num(style, "ml", 4);
            fill = Num(style,"r",1) == 2 ? SKPathFillType.EvenOdd : SKPathFillType.Winding;
            if (shapes.All(s => s.IsStatic)) cached = MakePath(0);
        }
        private SKPath MakePath(float t)
        {
            var path = new SKPath { FillType = fill };
            try { foreach (var shape in shapes) shape.Append(path, t); return path; }
            catch { path.Dispose(); throw; }
        }
        public void Draw(SKCanvas canvas, float frame)
        {
            Vector4 c = color.At(frame);
            using var paint = new SKPaint { Color = new SKColor(Byte(c.X),Byte(c.Y),Byte(c.Z),Byte(opacity.At(frame).X / 100)),
                IsAntialias = true, Style = stroke ? SKPaintStyle.Stroke : SKPaintStyle.Fill,
                StrokeCap = cap, StrokeJoin = join, StrokeMiter = miter, StrokeWidth = Math.Max(0, width.At(frame).X) };
            if (paint.Color.Alpha == 0 || stroke && paint.StrokeWidth == 0) return;
            using var temporary = cached is null ? MakePath(frame) : null;
            canvas.DrawPath(cached ?? temporary!, paint);
        }
        public void Dispose() => cached?.Dispose();
    }
}

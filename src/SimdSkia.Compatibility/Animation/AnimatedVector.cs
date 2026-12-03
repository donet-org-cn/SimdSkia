using System.Numerics;
using System.Text.Json;

namespace SimdSkia.Animation;

internal readonly struct AnimatedVector
{
    private readonly Vector4 value;
    private readonly Key[]? keys;
    private readonly record struct Key(float Time, Vector4 Start, Vector4 End, bool Hold,
        Vector4 OutX, Vector4 OutY, Vector4 InX, Vector4 InY, Vector4? SpatialOut, Vector4? SpatialIn);

    internal AnimatedVector(Vector4 value) => this.value = value;
    private AnimatedVector(Key[] keys) => this.keys = keys;
    internal bool IsStatic => keys is null;

    internal static AnimatedVector Read(JsonElement obj, string property, Vector4 fallback = default)
    {
        if (!obj.TryGetProperty(property, out var p)) return new(fallback);
        if (p.TryGetProperty("x", out _) || !p.TryGetProperty("k", out var k))
            throw new NotSupportedException($"Unsupported Lottie property '{property}'.");
        if (k.ValueKind != JsonValueKind.Array || k.GetArrayLength() == 0 || k[0].ValueKind != JsonValueKind.Object)
            return new(Vector(k));
        var frames = k.EnumerateArray().ToArray();
        var result = new Key[frames.Length];
        Vector4 previous = default;
        for (int i = 0; i < result.Length; i++)
        {
            var v = frames[i];
            float time = Number(v.GetProperty("t"));
            if (i > 0 && time <= result[i - 1].Time) throw new InvalidDataException("Lottie keyframes must advance in time.");
            var start = v.TryGetProperty("s", out var s) ? Vector(s) : previous;
            var end = v.TryGetProperty("e", out var e) ? Vector(e) :
                i + 1 < result.Length && frames[i+1].TryGetProperty("s", out var next) ? Vector(next) : start;
            (Vector4 X, Vector4 Y) Handle(string name, float linear) => v.TryGetProperty(name, out var h)
                ? (Vector(h.GetProperty("x"), true), Vector(h.GetProperty("y"), true))
                : (new(linear), new(linear));
            var o = Handle("o", 0); var incoming = Handle("i", 1);
            result[i] = new(time, start, end, v.TryGetProperty("h", out var hold) && Number(hold) == 1,
                o.X, o.Y, incoming.X, incoming.Y, v.TryGetProperty("to", out var to) ? Vector(to) : null,
                v.TryGetProperty("ti", out var ti) ? Vector(ti) : null);
            previous = end;
        }
        return new(result);
    }

    internal static float Number(JsonElement v)
    {
        if (!v.TryGetSingle(out var n) || !float.IsFinite(n)) throw new InvalidDataException("Invalid Lottie number.");
        return n;
    }

    internal static Vector4 Vector(JsonElement v, bool repeat = false)
    {
        if (v.ValueKind == JsonValueKind.Number) return new(Number(v));
        if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() is < 1 or > 4)
            throw new InvalidDataException("Invalid Lottie vector.");
        Vector4 result = repeat ? new(Number(v[0])) : default;
        for (int i = 0; i < v.GetArrayLength(); i++) result[i] = Number(v[i]);
        return result;
    }

    internal Vector4 At(float frame)
    {
        if (keys is null) return value;
        int first = 0, last = keys.Length - 1;
        while (first < last)
        {
            int mid = (first + last + 1) / 2;
            if (keys[mid].Time <= frame) first = mid; else last = mid - 1;
        }
        ref readonly var k = ref keys[first];
        if (frame <= k.Time || k.Hold || first == keys.Length - 1) return k.Start;
        float t = (frame - k.Time) / (keys[first + 1].Time - k.Time);
        if (k.SpatialOut is { } o && k.SpatialIn is { } incoming)
        {
            float u = Ease(t, k.OutX.X, k.OutY.X, k.InX.X, k.InY.X), v = 1 - u;
            return v*v*v*k.Start + 3*v*v*u*(k.Start + o) + 3*v*u*u*(k.End + incoming) + u*u*u*k.End;
        }
        Vector4 output = k.Start;
        for (int i = 0; i < 4; i++)
            if (k.End[i] != k.Start[i])
                output[i] += (k.End[i] - k.Start[i]) * Ease(t, k.OutX[i], k.OutY[i], k.InX[i], k.InY[i]);
        return output;
    }

    private static float Ease(float t, float x1, float y1, float x2, float y2)
    {
        if (x1 == y1 && x2 == y2) return t;
        static float Cubic(float u, float a, float b) => ((1 + 3*a - 3*b)*u*u + (3*b - 6*a)*u + 3*a)*u;
        float lo = 0, hi = 1;
        for (int i = 0; i < 16; i++)
        {
            float mid = (lo + hi)*0.5f;
            if (Cubic(mid, x1, x2) < t) lo = mid; else hi = mid;
        }
        return Cubic((lo + hi)*0.5f, y1, y2);
    }
}

namespace SimdSkia;

public static partial class StrokeGeometry
{
    // A round stroke is the union of its segment capsules. At each internal
    // vertex both capsules contain the entire same disk, so subtracting one
    // copy leaves the nonzero fill unchanged. The two semicircles minus that
    // disk reduce to opposite signed turns on the two sides of the polyline.
    // This also works at reversals and self-crossings. Treat a closed contour
    // as an open chain ending at its start so its last disk is retained.
    internal static PathGeometry CreateRoundFill(PointF[][] contours, float width)
    {
        if (!float.IsFinite(width) || width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        float radius = width * .5f;
        var output = new List<PathSegment>();
        foreach (var points in contours)
        {
            if (points.Length < 2) continue;
            var previous = default(PointF);
            bool started = false;
            for (int side = 0; side < 2; side++)
            {
                int step = side == 0 ? 1 : -1;
                int start = side == 0 ? 0 : points.Length - 1;
                int end = points.Length - 1 - start;
                bool first = true;
                for (int i = start; i != end; i += step)
                {
                    var a = points[i];
                    var b = points[i + step];
                    if (a == b) continue;
                    double dx = (double)b.X - a.X, dy = (double)b.Y - a.Y;
                    double length = Math.Sqrt(dx * dx + dy * dy);
                    var normal = new PointF((float)(dy / length), (float)(-dx / length));
                    if (!started)
                    {
                        output.Add(new(PathVerb.Move, a + normal * radius));
                        started = true;
                    }
                    else
                    {
                        double cross = (double)previous.X * normal.Y - (double)previous.Y * normal.X;
                        int turn = first ? 1 : cross == 0 ? step : Math.Sign(cross);
                        Arc(a, previous, normal, turn);
                    }
                    output.Add(new(PathVerb.Line, b + normal * radius));
                    previous = normal;
                    first = false;
                }
            }
            if (started)
            {
                Arc(points[0], previous, previous * -1, 1);
                output.Add(new(PathVerb.Close, default));
            }
            else
            {
                var disk = new PathSegment[6];
                WriteDisk(disk, points[0], radius);
                output.AddRange(disk);
            }
            if (output.Count > 1_000_000) throw new InvalidOperationException("Stroke geometry budget exceeded.");
        }
        return PathGeometry.FromOwnedSegments(output.ToArray());

        void Arc(PointF center, PointF from, PointF to, int turn)
        {
            if (from == to) return;
            if ((double)from.X * to.X + (double)from.Y * to.Y < 0)
            {
                var mid = new PointF(-turn * from.Y, turn * from.X);
                Conic(center, from, mid);
                from = mid;
            }
            if (from != to) Conic(center, from, to);
        }

        void Conic(PointF center, PointF from, PointF to)
        {
            double divisor = 1 + Math.Clamp((double)from.X * to.X + (double)from.Y * to.Y, -1, 1);
            output.Add(PathSegment.Conic(center + (from + to) * (float)(radius / divisor),
                center + to * radius, (float)Math.Sqrt(divisor * .5)));
        }
    }
}

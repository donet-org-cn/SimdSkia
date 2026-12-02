using System.Buffers;
using System.Runtime.CompilerServices;
namespace SimdSkia;

/// <summary>Managed polygon Boolean geometry. Curves are adaptively flattened at
/// 1/1024 source units. General intersections use a six-decimal grid. Result paths
/// use line segments and preserve inverse-fill semantics, not Skia curve verbs.</summary>
public static class PathBoolean
{
    private sealed class Shape(PointF[][] contours)
    {
        internal readonly PointF[][] Contours=contours;
        internal PathGeometry? Normalized;
        internal bool? Convex;
    }
    private static readonly ConditionalWeakTable<PathGeometry,Shape> shapes=new();
    private static Shape Flatten(PathGeometry path)=>shapes.GetValue(path,static p=>
    {
        var contours=p.Flatten(Matrix3.Identity,1f/1024);
        ValidateContours(contours);
        return new(contours);
    });
    private static void ValidateContours(PointF[][] contours)
    {
        long points=0;
        foreach (var contour in contours) points+=contour.Length;
        if(points>1_000_000)throw new NotSupportedException("Path queries/Boolean operations are limited to one million flattened points.");
        foreach(var contour in contours)foreach(var point in contour)if(MathF.Abs(point.X)>1_000_000_000||MathF.Abs(point.Y)>1_000_000_000)throw new NotSupportedException("Boolean path coordinates exceed +/-1e9 source units.");
    }
    private static readonly PathGeometry Empty = PathGeometry.FromOwnedSegments([]);

    internal static PathGeometry SimplifyStroke(PathGeometry stroke)
    {
        var contours=stroke.Flatten(Matrix3.Identity,1f/64);
        ValidateContours(contours);
        return PolygonBoolean.Execute(contours,stroke.FillRule,[],FillRule.Winding,2);
    }
    public static PathGeometry Simplify(PathGeometry path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var shape = Flatten(path);
        lock (shape)
        {
            if (shape.Normalized is { } cached) return cached;
            var result = PolygonBoolean.Execute(shape.Contours, path.FillRule, [], FillRule.Winding, 2);
            if (result.SegmentCount <= 8192) shape.Normalized = result;
            return result;
        }
    }

    public static PathGeometry Combine(PathGeometry first, PathGeometry second, int operation)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        if ((uint)operation > 4) throw new ArgumentOutOfRangeException(nameof(operation));
        var a = Flatten(first);
        var b = Flatten(second);
        if (operation == 1 && (int)first.FillRule < 2 && (int)second.FillRule < 2)
        {
            var left = first.ControlBounds;
            var right = second.ControlBounds;
            var intersection = new RectF(Math.Max(left.Left, right.Left), Math.Max(left.Top, right.Top),
                Math.Min(left.Right, right.Right), Math.Min(left.Bottom, right.Bottom));
            if (intersection.Left >= intersection.Right || intersection.Top >= intersection.Bottom) return Empty;
            bool rectA = IsRectangle(first), rectB = IsRectangle(second);
            if (rectA && rectB) return PathGeometry.Rectangle(intersection);
            if (rectB && a.Contours.Length == 1 && IsConvex(first) && ClipConvex(a.Contours[0], right) is { } clippedFirst) return clippedFirst;
            if (rectA && b.Contours.Length == 1 && IsConvex(second) && ClipConvex(b.Contours[0], left) is { } clippedSecond) return clippedSecond;
        }
        return PolygonBoolean.Execute(a.Contours, first.FillRule, b.Contours, second.FillRule, operation);
    }

    private static bool IsRectangle(PathGeometry path)
    {
        var s = path.Segments;
        if (s.Length != 5 || s[0].Verb != PathVerb.Move || s[4].Verb != PathVerb.Close) return false;
        for (int i = 1; i <= 3; i++) if (s[i].Verb != PathVerb.Line) return false;
        var a = s[0].A; var b = s[1].A; var c = s[2].A; var d = s[3].A;
        return a != c && b != d && ((a.X == b.X && b.Y == c.Y && c.X == d.X && d.Y == a.Y)
            || (a.Y == b.Y && b.X == c.X && c.Y == d.Y && d.X == a.X));
    }

    private static PathGeometry? ClipConvex(PointF[] contour, RectF box)
    {
        int count = contour.Length;
        if (count < 3) return Empty;
        if (contour[0] == contour[count - 1]) count--;
        int capacity = count + 4;
        var scratch = ArrayPool<PointF>.Shared.Rent(capacity * 2);
        try
        {
            Span<PointF> input = scratch.AsSpan(0, capacity), output = scratch.AsSpan(capacity, capacity);
            contour.AsSpan(0, count).CopyTo(input);
            for (int side = 0; side < 4 && count > 0; side++)
            {
                bool vertical = side < 2, lower = (side & 1) == 0;
                float limit = side switch { 0 => box.Left, 1 => box.Right, 2 => box.Top, _ => box.Bottom };
                int written = 0;
                var previous = input[count - 1];
                foreach (var point in input[..count])
                {
                    double p = vertical ? previous.X : previous.Y, q = vertical ? point.X : point.Y;
                    bool inP = lower ? p >= limit : p <= limit, inQ = lower ? q >= limit : q <= limit;
                    if (inP != inQ && p != limit && q != limit)
                    {
                        // IsConvex also accepts degenerate collinear contours.
                        // A retraced edge can cross one plane repeatedly.
                        if (written == capacity) return null;
                        double t = (limit - p) / (q - p);
                        output[written++] = vertical ? new(limit, (float)(previous.Y + t * ((double)point.Y - previous.Y)))
                            : new((float)(previous.X + t * ((double)point.X - previous.X)), limit);
                    }
                    if (inQ)
                    {
                        if (written == capacity) return null;
                        output[written++] = point;
                    }
                    previous = point;
                }
                count = written;
                var swap = input; input = output; output = swap;
            }
            if (count < 3) return Empty;
            double area = 0;
            for (int i = 2; i < count; i++)
                area += ((double)input[i-1].X-input[0].X)*((double)input[i].Y-input[0].Y)
                    - ((double)input[i-1].Y-input[0].Y)*((double)input[i].X-input[0].X);
            if (area == 0) return Empty;
            var segments = new PathSegment[count + 1];
            for (int i = 0; i < count; i++) segments[i] = new(i == 0 ? PathVerb.Move : PathVerb.Line, input[i]);
            segments[count] = new(PathVerb.Close, default);
            return PathGeometry.FromOwnedSegments(segments);
        }
        finally { ArrayPool<PointF>.Shared.Return(scratch); }
    }
    public static bool Contains(PathGeometry path,float x,float y)
    {
        if(!float.IsFinite(x)||!float.IsFinite(y))return false;int winding=0;bool boundary=false;
        var shape=Flatten(path);
        var bounds=path.ControlBounds;
        if(x<bounds.Left||x>bounds.Right||y<bounds.Top||y>bounds.Bottom)return (int)path.FillRule>=2;
        foreach(var contour in shape.Contours)
        {
            if (contour.Length < 2) continue;
            var a = contour[^1];
            foreach (var b in contour)
            {
                double cross=((double)b.X-a.X)*((double)y-a.Y)-((double)b.Y-a.Y)*((double)x-a.X);
                if(cross==0&&x>=Math.Min(a.X,b.X)&&x<=Math.Max(a.X,b.X)&&y>=Math.Min(a.Y,b.Y)&&y<=Math.Max(a.Y,b.Y)&&a!=b)boundary=true;
                if(a.Y<=y&&b.Y>y&&cross>0)winding++;
                else if(a.Y>y&&b.Y<=y&&cross<0)winding--;
                a=b;
            }
        }
        bool filled=boundary||((int)path.FillRule&1)==0&&winding!=0||((int)path.FillRule&1)!=0&&(winding&1)!=0;
        return (int)path.FillRule>=2?!filled:filled;
    }
    public static bool IsConvex(PathGeometry path)
    {
        var shape=Flatten(path);lock(shape)
        {
            if(shape.Convex is {} known)return known;
            var contours=shape.Contours.Where(c=>c.Length>1).ToArray();if(contours.Length==0)return (shape.Convex=true).Value;if(contours.Length>1)return (shape.Convex=false).Value;
            var points=contours[0];int count=points.Length;if(points[0]==points[^1])count--;if(count<3)return (shape.Convex=true).Value;
            int sign=0;double turning=0;
            for(int i=0;i<count;i++)
            {
                var p=points[(i+count-1)%count];var q=points[i];var r=points[(i+1)%count];double ax=(double)q.X-p.X,ay=(double)q.Y-p.Y,bx=(double)r.X-q.X,by=(double)r.Y-q.Y,cross=ax*by-ay*bx;
                if(cross==0)continue;int s=Math.Sign(cross);if(sign!=0&&s!=sign)return (shape.Convex=false).Value;sign=s;turning+=Math.Atan2(cross,ax*bx+ay*by);
            }
            return (shape.Convex=sign==0||Math.Abs(Math.Abs(turning)-2*Math.PI)<1e-5).Value;
        }
    }
}

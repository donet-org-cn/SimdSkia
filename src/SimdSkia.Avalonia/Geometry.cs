using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Media.Immutable;
using SPath=SimdSkia.PathGeometry;
using AFill=Avalonia.Media.FillRule;

namespace SimdSkia.Avalonia;

internal class Geometry : IGeometryImpl
{
    internal SPath Path {get;set;}
    internal SPath StrokePath {get;set;}
    private readonly record struct StrokeKey(double Width,PenLineCap Cap,PenLineJoin Join,double Miter,ImmutableDashStyle? Dash);
    private readonly record struct SharedStrokeKey(PathCacheKey Path, StrokeKey Pen);
    private const int SharedStrokeBudget = 2 * 1024 * 1024;
    private static readonly object sharedStrokeGate = new();
    private static readonly Dictionary<SharedStrokeKey, LinkedListNode<(SharedStrokeKey Key, Geometry Value, long Bytes)>> sharedStrokes = [];
    private static readonly LinkedList<(SharedStrokeKey Key, Geometry Value, long Bytes)> sharedStrokeOrder = [];
    private static long sharedStrokeBytes;
    private readonly object strokeGate=new();
    private sealed class FirstStroke(StrokeKey key,Geometry geometry)
    {
        internal readonly StrokeKey Key=key;
        internal readonly Geometry Geometry=geometry;
        internal Dictionary<StrokeKey,Geometry>? Other;
    }
    private FirstStroke? strokes;
    private WeakReference<PointF[][]>? hitContours;
    private sealed record CachedBounds(SPath Path,Rect Bounds);
    private CachedBounds? bounds;
    internal void Replace(SPath path,SPath stroke)
    {
        lock(strokeGate){Path=path;StrokePath=stroke;Volatile.Write(ref strokes,null);hitContours=null;Volatile.Write(ref bounds,null);}
    }
    internal Geometry(SPath path,SPath? stroke=null){Path=path;StrokePath=stroke??path;}
    internal virtual void Validate() { }
    public Rect Bounds
    {
        get
        {
            Validate();var path=StrokePath;var cached=Volatile.Read(ref bounds);
            if(cached is not null&&ReferenceEquals(cached.Path,path))return cached.Bounds;
            var value=ConvertTo.Rect(path.GetTightBounds(Matrix3.Identity));
            Volatile.Write(ref bounds,new(path,value));return value;
        }
    }
    internal PointF[][] Contours=>StrokePath.Flatten(Matrix3.Identity,0.015625f);
    public double ContourLength=>Edges().Sum(e=>e.Length);
    private IEnumerable<(PointF A,PointF B,double Length)> Edges()
    {foreach(var contour in Contours)for(int i=1;i<contour.Length;i++){var a=contour[i-1];var b=contour[i];yield return(a,b,Math.Sqrt((b.X-a.X)*(b.X-a.X)+(b.Y-a.Y)*(b.Y-a.Y)));}}
    public Rect GetRenderBounds(IPen? pen)=>pen is null||pen.Thickness==0?Bounds:GetStrokeFill(pen).Bounds.Union(Bounds);
    public IGeometryImpl GetWidenedGeometry(IPen pen) => GetStrokeFill(pen).WidenedOutline();
    private protected virtual Geometry WidenedOutline() => this;

    // A single winding fill paints the compact capsule outline. Explicit
    // geometry queries still receive the normalized boundary of the union.
    private sealed class RoundStroke(SPath source, StrokeKey key, SPath outline) : Geometry(outline)
    {
        private WeakReference<Geometry>? boundary;
        private protected override Geometry WidenedOutline()
        {
            lock (strokeGate)
            {
                if (boundary is not null && boundary.TryGetTarget(out var cached)) return cached;
                var result = CreateStroke(source, key, normalize: true);
                boundary = new(result);
                return result;
            }
        }
    }

    internal Geometry GetStrokeFill(IPen pen)
    {
        Validate();
        if(!double.IsFinite(pen.Thickness)||pen.Thickness<0)throw new ArgumentOutOfRangeException(nameof(pen));
        if(!double.IsFinite(pen.MiterLimit)||pen.MiterLimit<0)throw new ArgumentOutOfRangeException(nameof(pen));
        var dashSnapshot=pen.DashStyle is ImmutableDashStyle immutable?immutable:pen.DashStyle is {} mutable?new ImmutableDashStyle(mutable.Dashes,mutable.Offset):null;
        var key=new StrokeKey(pen.Thickness,pen.LineCap,pen.LineJoin,pen.MiterLimit,dashSnapshot);
        // Composition and immediate bitmap rendering can read the same stroke.
        // The first key/value is immutable, including when a new path replaces it.
        if(Volatile.Read(ref strokes) is {} hit && key==hit.Key)return hit.Geometry;
        lock(strokeGate)
        {
            if(strokes is {} first)
            {
                if(key==first.Key)return first.Geometry;
                if(first.Other is {} other&&other.TryGetValue(key,out var cached))return cached;
            }
            var result=GetSharedStroke(StrokePath,key);
            if(strokes is null||strokes.Other?.Count>=31)Volatile.Write(ref strokes,new(key,result));
            else (strokes.Other??=[]).Add(key,result);
            return result;
        }
    }
    private static Geometry GetSharedStroke(SPath path, StrokeKey pen)
    {
        if (path.SegmentCount > PathCacheKey.ContentLimit || pen.Dash?.Dashes?.Count > 32)
            return CreateStroke(path, pen);

        var key = new SharedStrokeKey(new(path), pen);
        lock (sharedStrokeGate)
        {
            if (sharedStrokes.TryGetValue(key, out var existing))
            {
                sharedStrokeOrder.Remove(existing);
                sharedStrokeOrder.AddLast(existing);
                return existing.Value.Value;
            }
        }

        var stroke = CreateStroke(path, pen);
        long bytes = ((long)path.SegmentCount + stroke.Path.SegmentCount) * 32 + 256;
        if (bytes > SharedStrokeBudget / 4)
            return stroke;

        lock (sharedStrokeGate)
        {
            if (sharedStrokes.TryGetValue(key, out var existing))
                return existing.Value.Value;
            while (sharedStrokes.Count >= 128 || sharedStrokeBytes + bytes > SharedStrokeBudget)
            {
                var oldest = sharedStrokeOrder.First!;
                sharedStrokes.Remove(oldest.Value.Key);
                sharedStrokeBytes -= oldest.Value.Bytes;
                sharedStrokeOrder.RemoveFirst();
            }
            sharedStrokes.Add(key, sharedStrokeOrder.AddLast((key, stroke, bytes)));
            sharedStrokeBytes += bytes;
            return stroke;
        }
    }

    private static Geometry CreateStroke(SPath path, StrokeKey key, bool normalize = false)
    {
        if (TryCreateFlatAxisStroke(path, key) is { } aligned)
            return aligned;

        if (key.Width <= 0) return new Geometry(SPath.FromOwnedSegments([]));
        var contours = path.Flatten(Matrix3.Identity, 0.015625f);
        if (key.Dash is { Dashes.Count: > 0 } dash)
        {
            var pieces = new List<PointF[]>();
            foreach (var contour in contours)
                if (contour.Length >= 2) Dash(contour, dash, key.Width, key.Cap, pieces);
            contours = pieces.ToArray();
        }
        var cap = key.Cap switch { PenLineCap.Flat => StrokeCap.Butt, PenLineCap.Round => StrokeCap.Round,
            PenLineCap.Square => StrokeCap.Square, _ => throw new NotSupportedException("Unknown line cap.") };
        var join = key.Join switch { PenLineJoin.Miter => StrokeJoin.Miter, PenLineJoin.Round => StrokeJoin.Round,
            PenLineJoin.Bevel => StrokeJoin.Bevel, _ => throw new NotSupportedException("Unknown line join.") };
        if (!normalize && cap == StrokeCap.Round && join == StrokeJoin.Round)
            return new RoundStroke(path, key, StrokeGeometry.CreateRoundFill(contours, (float)key.Width));
        var outline = cap == StrokeCap.Round && join == StrokeJoin.Miter
            ? StrokeGeometry.TryOpenRoundCappedMiter(contours, (float)key.Width, (float)key.Miter) : null;
        outline ??= StrokeGeometry.Create(contours, (float)key.Width, (float)key.Miter, cap, join);
        if (cap != StrokeCap.Round && contours is [{ Length: 2 } segment] && segment[0] != segment[1])
            return new Geometry(outline);
        return new Geometry(PathBoolean.SimplifyStroke(outline));
    }

    private static Geometry? TryCreateFlatAxisStroke(SPath path, StrokeKey pen)
    {
        var segments = path.Segments;
        if (pen.Cap != PenLineCap.Flat || pen.Join is not (PenLineJoin.Miter or PenLineJoin.Bevel or PenLineJoin.Round) ||
            segments.Length < 2 ||
            segments[0].Verb != PathVerb.Move || segments[1].Verb != PathVerb.Line)
            return null;

        var start = segments[0].A;
        var end = segments[1].A;
        for (int i = 2; i < segments.Length; i++)
            if (segments[i].Verb != PathVerb.Line || segments[i].A != end) return null;
        bool horizontal = start.Y == end.Y;
        if (start == end || (!horizontal && start.X != end.X))
            return null;

        // Keep the established subpixel rounding for axis-aligned strokes.
        const double offsetScale = 100_000;
        double half = pen.Width / 2 * offsetScale;
        if (half < 1 || half != Math.Truncate(half) ||
            Math.Max(Math.Max(Math.Abs(start.X), Math.Abs(end.X)), Math.Max(Math.Abs(start.Y), Math.Abs(end.Y))) +
            pen.Width / 2 > 1_000_000)
            return null;

        static double OffsetCoordinate(double coordinate) => Math.Round(coordinate * offsetScale, MidpointRounding.AwayFromZero);
        static float FinalCoordinate(double coordinate) => (float)(Math.Round(coordinate * (1 / offsetScale) * 100,
            MidpointRounding.AwayFromZero) * .01);

        double axis = OffsetCoordinate(horizontal ? start.Y : start.X);
        float near = FinalCoordinate(axis - half), far = FinalCoordinate(axis + half);
        var rectangles = new List<RectF>();
        bool Add(double begin, double finish)
        {
            double first = OffsetCoordinate(begin), last = OffsetCoordinate(finish);
            if (first == last) return false;
            float low = FinalCoordinate(Math.Min(first, last)), high = FinalCoordinate(Math.Max(first, last));
            if (low == high || near == far) return true;
            var box = horizontal ? new RectF(low, near, high, far) : new RectF(near, low, far, high);
            if (rectangles.Count > 0)
            {
                var previous = rectangles[^1];
                if (previous.Left <= box.Right && box.Left <= previous.Right &&
                    previous.Top <= box.Bottom && box.Top <= previous.Bottom)
                {
                    rectangles[^1] = new RectF(Math.Min(previous.Left, box.Left), Math.Min(previous.Top, box.Top),
                        Math.Max(previous.Right, box.Right), Math.Max(previous.Bottom, box.Bottom));
                    return true;
                }
            }
            rectangles.Add(box);
            return true;
        }

        double origin = horizontal ? start.X : start.Y;
        double finish = horizontal ? end.X : end.Y;
        if (pen.Dash is { Dashes.Count: > 0 } dash)
        {
            var cursor = new DashCursor(dash, pen.Width);
            double delta = finish - origin, length = Math.Sqrt(delta * delta);
            if (dash.Dashes is { Count: 2 } pattern && pattern[0] > 0 && pattern[1] > 0)
            {
                double capacity = Math.Ceiling(length / ((pattern[0] + pattern[1]) * pen.Width)) + 1;
                if (capacity <= 4096) rectangles.EnsureCapacity((int)capacity);
            }
            for (double at = 0; at < length;)
            {
                double take = Math.Min(cursor.Remaining, length - at);
                double begin = at;
                at += take;
                if (cursor.IsOn && take > 0 && !Add(origin + delta * begin / length, origin + delta * at / length))
                    return null;
                cursor.Consume(take);
            }
        }
        else if (!Add(origin, finish))
            return null;

        return new Geometry(SPath.FromAxisRectangles(rectangles));
    }

    private struct DashCursor
    {
        private readonly double[] pattern;
        private int index;
        internal double Remaining { get; private set; }
        internal bool IsOn => (index & 1) == 0;

        internal DashCursor(IDashStyle dash, double width)
        {
            pattern = dash.Dashes!.Select(length => length * width).ToArray();
            if (pattern.Any(length => !double.IsFinite(length) || length < 0) || !double.IsFinite(dash.Offset))
                throw new ArgumentException("Dash lengths must be nonnegative and finite, and the offset must be finite.");
            if ((pattern.Length & 1) != 0) pattern = pattern.Concat(pattern).ToArray();
            double total = pattern.Sum();
            if (total <= 0 || !double.IsFinite(total) || !double.IsFinite(dash.Offset * width))
                throw new ArgumentException("The dash pattern must have a positive finite period.");

            double phase = ((dash.Offset * width) % total + total) % total;
            index = 0;
            while (phase > 0 && phase >= pattern[index])
            {
                phase -= pattern[index];
                index = (index + 1) % pattern.Length;
            }
            Remaining = pattern[index] - phase;
        }

        internal bool Consume(double length)
        {
            Remaining -= length;
            if (Remaining < 1e-10)
            {
                index = (index + 1) % pattern.Length;
                Remaining = pattern[index];
                return true;
            }
            return false;
        }
    }

    private static void Dash(PointF[] points, IDashStyle dash, double width, PenLineCap cap, List<PointF[]> output)
    {
        var cursor = new DashCursor(dash, width);
        var pieces = new List<List<PointF>>();
        List<PointF>? piece = null;
        for (int i = 1; i < points.Length; i++)
        {
            var a = points[i - 1]; var b = points[i];
            double dx = (double)b.X - a.X, dy = (double)b.Y - a.Y, length = Math.Sqrt(dx * dx + dy * dy);
            PointF At(double t) => new((float)(a.X + dx * t / length), (float)(a.Y + dy * t / length));
            for (double at = 0; at < length;)
            {
                double take = Math.Min(cursor.Remaining, length - at);
                if (cursor.IsOn && (take > 0 || cap != PenLineCap.Flat))
                {
                    if (piece is null) { piece = [At(at)]; pieces.Add(piece); }
                    piece.Add(At(at + take));
                }
                at += take;
                if (cursor.Consume(take)) piece = null;
            }
        }
        if (cursor.Remaining == 0 && cursor.IsOn && cap != PenLineCap.Flat)
            pieces.Add([points[^1], points[^1]]);
        if (points[0] == points[^1] && pieces.Count > 1 && pieces[0][0] == pieces[^1][^1])
        {
            for (int i = 1; i < pieces[0].Count; i++) pieces[^1].Add(pieces[0][i]);
            pieces.RemoveAt(0);
        }
        foreach (var p in pieces) output.Add(p.ToArray());
    }

    internal static SPath Combine(SPath a, SPath b, GeometryCombineMode mode) =>
        PathBoolean.Combine(a, b, mode switch { GeometryCombineMode.Union => 2, GeometryCombineMode.Intersect => 1,
            GeometryCombineMode.Xor => 3, GeometryCombineMode.Exclude => 0, _ => throw new NotSupportedException("Unknown geometry operation.") });
    public bool FillContains(Point point)
    {
        Validate();
        var contours=GetHitContours(out var rule);int winding=0;bool odd=false;
        foreach(var contour in contours)
        {
            if(contour.Length<3)continue;
            var previous=contour[^1];
            foreach(var current in contour)
            {
                double ax=previous.X,ay=previous.Y,bx=current.X,by=current.Y;
                double cross=(bx-ax)*(point.Y-ay)-(point.X-ax)*(by-ay);
                if(Math.Abs(cross)<1e-8&&point.X>=Math.Min(ax,bx)&&point.X<=Math.Max(ax,bx)&&point.Y>=Math.Min(ay,by)&&point.Y<=Math.Max(ay,by))return true;
                if(ay<=point.Y&&by>point.Y&&cross>0){winding++;odd=!odd;}
                else if(ay>point.Y&&by<=point.Y&&cross<0){winding--;odd=!odd;}
                previous=current;
            }
        }
        return rule==SimdSkia.FillRule.EvenOdd?odd:winding!=0;
    }
    private PointF[][] GetHitContours(out SimdSkia.FillRule rule)
    {
        lock(strokeGate)
        {
            rule=Path.FillRule;
            if(hitContours is not null&&hitContours.TryGetTarget(out var cached))return cached;
            // Nearby pointer events share the identical subdivision. The UI can
            // keep the geometry alive without permanently retaining its contour arrays.
            var contours=Path.Flatten(Matrix3.Identity,0.015625f);
            if(hitContours is null)hitContours=new(contours);
            else hitContours.SetTarget(contours);
            return contours;
        }
    }
    public IGeometryImpl? Intersect(IGeometryImpl geometry)=>new Geometry(Combine(Path,((Geometry)geometry).Path,GeometryCombineMode.Intersect));
#if AVALONIA_12_2
    public IntersectionResult GetFillIntersectionResult(IGeometryImpl geometry)
    {
        if(geometry is not Geometry other)return IntersectionResult.Empty;
        Validate();
        other.Validate();
        if (PathBoolean.Combine(Path, other.Path, 1).SegmentCount == 0) return IntersectionResult.Empty;
        if (PathBoolean.Combine(other.Path, Path, 0).SegmentCount == 0) return IntersectionResult.FullyInside;
        if (PathBoolean.Combine(Path, other.Path, 0).SegmentCount == 0) return IntersectionResult.FullyContains;
        return IntersectionResult.Intersects;
    }
#endif
    public bool StrokeContains(IPen? pen,Point point)=>pen is not null&&GetWidenedGeometry(pen).FillContains(point);
    public ITransformedGeometryImpl WithTransform(Matrix transform)=>new Transformed(this,transform);
    public bool TryGetPointAtDistance(double distance,out Point point)=>TryGetPointAndTangentAtDistance(distance,out point,out _);
    public bool TryGetPointAndTangentAtDistance(double distance,out Point point,out Point tangent)
    {
        point=tangent=default;if(!double.IsFinite(distance)||distance<0)return false;
        foreach(var e in Edges()){if(e.Length==0)continue;if(distance<=e.Length){double t=distance/e.Length;point=new(e.A.X+(e.B.X-e.A.X)*t,e.A.Y+(e.B.Y-e.A.Y)*t);tangent=new((e.B.X-e.A.X)/e.Length,(e.B.Y-e.A.Y)/e.Length);return true;}distance-=e.Length;}return false;
    }
    public bool TryGetSegment(double start,double stop,bool startOnBeginFigure,[NotNullWhen(true)] out IGeometryImpl? segmentGeometry)
    {
        segmentGeometry=null;if(!double.IsFinite(start)||!double.IsFinite(stop)||start<0||stop<=start)return false;
        var segments=new List<PathSegment>();double at=0;PointF? previous=null;
        foreach(var e in Edges())
        {
            double end=at+e.Length;if(end>start&&at<stop&&e.Length>0)
            {
                PointF Lerp(double value)=>e.A+(e.B-e.A)*(float)((value-at)/e.Length);
                var a=Lerp(Math.Max(start,at));var b=Lerp(Math.Min(stop,end));
                if(previous!=a)segments.Add(new(startOnBeginFigure?PathVerb.Move:PathVerb.Line,a));
                segments.Add(new(PathVerb.Line,b));previous=b;
            }
            at=end;if(at>=stop)break;
        }
        if(segments.Count==0)return false;segmentGeometry=new Geometry(new SPath(segments));return true;
    }
    private sealed class Transformed:Geometry,ITransformedGeometryImpl
    {
        public IGeometryImpl SourceGeometry {get;}
        public Matrix Transform {get;}
        internal Transformed(Geometry source,Matrix transform):base(source.Path.Transform(ConvertTo.Matrix(transform)),
            ReferenceEquals(source.Path,source.StrokePath)?null:source.StrokePath.Transform(ConvertTo.Matrix(transform)))
        {SourceGeometry=source;Transform=transform;}
    }
    internal static Geometry Rectangle(Rect rect)=>new(SPath.Rectangle(ConvertTo.Rect(rect)));
    internal static Geometry Ellipse(Rect r)
    {
        const double k=.5522847498307936;double cx=r.Center.X,cy=r.Center.Y,rx=r.Width/2,ry=r.Height/2;
        var s=new StreamGeometry();using var c=s.Open();c.BeginFigure(new(cx+rx,cy),true);
        c.CubicBezierTo(new(cx+rx,cy+k*ry),new(cx+k*rx,cy+ry),new(cx,cy+ry));c.CubicBezierTo(new(cx-k*rx,cy+ry),new(cx-rx,cy+k*ry),new(cx-rx,cy));
        c.CubicBezierTo(new(cx-rx,cy-k*ry),new(cx-k*rx,cy-ry),new(cx,cy-ry));c.CubicBezierTo(new(cx+k*rx,cy-ry),new(cx+rx,cy-k*ry),new(cx+rx,cy));c.EndFigure(true);return s;
    }
    internal static Geometry Rounded(RoundedRect r)
    {
        var s=new StreamGeometry();var rect=r.Rect;var tl=r.RadiiTopLeft;var tr=r.RadiiTopRight;var br=r.RadiiBottomRight;var bl=r.RadiiBottomLeft;
        double scale=Math.Min(1,Math.Min(Math.Min(rect.Width/Math.Max(tl.X+tr.X,bl.X+br.X),rect.Height/Math.Max(tl.Y+bl.Y,tr.Y+br.Y)),1));
        if(!double.IsFinite(scale))scale=1;tl*=scale;tr*=scale;br*=scale;bl*=scale;
        using var c=s.Open();c.BeginFigure(new(rect.Left+tl.X,rect.Top),true);c.LineTo(new(rect.Right-tr.X,rect.Top));c.ArcTo(new(rect.Right,rect.Top+tr.Y),new(tr.X,tr.Y),0,false,SweepDirection.Clockwise);
        c.LineTo(new(rect.Right,rect.Bottom-br.Y));c.ArcTo(new(rect.Right-br.X,rect.Bottom),new(br.X,br.Y),0,false,SweepDirection.Clockwise);
        c.LineTo(new(rect.Left+bl.X,rect.Bottom));c.ArcTo(new(rect.Left,rect.Bottom-bl.Y),new(bl.X,bl.Y),0,false,SweepDirection.Clockwise);
        c.LineTo(new(rect.Left,rect.Top+tl.Y));c.ArcTo(new(rect.Left+tl.X,rect.Top),new(tl.X,tl.Y),0,false,SweepDirection.Clockwise);c.EndFigure(true);return s;
    }
}

internal sealed class StreamGeometry : Geometry
#if !AVALONIA_12_2
    , IStreamGeometryImpl
#endif
{
    private bool editing;
    private static readonly SPath empty = new([]);
    internal StreamGeometry():base(empty) { }
#if !AVALONIA_12_2
    public IStreamGeometryImpl Clone()=>new StreamGeometry{Path=Path,StrokePath=StrokePath};
    public IStreamGeometryContextImpl Open()=>OpenContext();
#else
    internal IGeometryContext Open()=>OpenContext();
#endif
    private Context OpenContext()
    {
        if(editing)throw new InvalidOperationException("Geometry is already open.");
        editing=true;
        return new Context(this);
    }
    internal override void Validate(){if(editing)throw new InvalidOperationException("Dispose the geometry context before using its geometry.");}
#if AVALONIA_12_2
    internal sealed class Context : IStreamGeometryBuilder
#else
    private sealed class Context : IStreamGeometryContextImpl
#endif
    {
        private readonly StreamGeometry? owner;
        [ThreadStatic] private static List<PathSegment>? spareStroke;
        [ThreadStatic] private static List<PathSegment>? spareFill;
        private List<PathSegment> stroke = Rent(ref spareStroke);
        // Both streams share the common prefix until a fill/stroke flag or a
        // closing edge requires different geometry.
        private List<PathSegment>? fill;
        private SimdSkia.FillRule rule;private bool disposed,figure,filled;private Point current,start;
#if AVALONIA_12_2
        internal Context(StreamGeometry? owner, Geometry? source = null)
        {
            this.owner=owner;
            rule=source?.Path.FillRule??SimdSkia.FillRule.EvenOdd;
            if(source is null)return;
            source.Validate();
            stroke.AddRange(source.StrokePath.Segments);
            if(!ReferenceEquals(source.Path,source.StrokePath))
            {
                fill = Rent(ref spareFill);
                fill.AddRange(source.Path.Segments);
            }
        }

        public IGeometryImpl ToGeometry()
        {
            var paths=Finish();
            return new Geometry(paths.Fill,paths.Stroke);
        }
#else
        internal Context(StreamGeometry owner) => this.owner=owner;
#endif
        private void Check(){ObjectDisposedException.ThrowIf(disposed,this);}
        private static List<PathSegment> Rent(ref List<PathSegment>? spare)
        {
            var list = spare;
            spare = null;
            return list ?? [];
        }
        private List<PathSegment> SplitFill()
        {
            if (fill is null)
            {
                fill = Rent(ref spareFill);
                fill.AddRange(stroke);
            }
            return fill;
        }
        private static void Return(List<PathSegment>? list, ref List<PathSegment>? spare)
        {
            // Retain scratch for icons and short contours. Large plots keep no thread-local backing array.
            if (list is { Capacity: > 0 and <= 256 } && spare is null)
            {
                list.Clear();
                spare = list;
            }
        }
        private void ReleaseBuffers()
        {
            Return(stroke, ref spareStroke);
            Return(fill, ref spareFill);
            stroke = null!;
            fill = null;
            disposed = true;
        }
        public void SetFillRule(AFill value){Check();rule=value==AFill.EvenOdd?SimdSkia.FillRule.EvenOdd:SimdSkia.FillRule.Winding;}
        public void BeginFigure(Point p, bool isFilled = true)
        {
            Check();
            // A move starts a separate contour and leaves any preceding figure open.
            var move = new PathSegment(PathVerb.Move, ConvertTo.Point(p));
            figure = true;
            filled = isFilled;
            current = start = p;
            if (!filled) SplitFill();
            else fill?.Add(move);
            stroke.Add(move);
        }
        private void Add(PathSegment segment,Point end,bool isStroked)
        {
            Check();if(!figure)throw new InvalidOperationException("BeginFigure is required.");
            if (!isStroked) SplitFill();
            if (filled) fill?.Add(segment);
            stroke.Add(isStroked?segment:new(PathVerb.Move,ConvertTo.Point(end)));current=end;
        }
        public void LineTo(Point p,bool isStroked=true)=>Add(new(PathVerb.Line,ConvertTo.Point(p)),p,isStroked);
        public void QuadraticBezierTo(Point a,Point b,bool isStroked=true)=>Add(new(PathVerb.Quadratic,ConvertTo.Point(a),ConvertTo.Point(b)),b,isStroked);
        public void CubicBezierTo(Point a,Point b,Point c,bool isStroked=true)=>Add(new(PathVerb.Cubic,ConvertTo.Point(a),ConvertTo.Point(b),ConvertTo.Point(c)),c,isStroked);
        public void ArcTo(Point p,Size size,double rotation,bool large,SweepDirection sweep,bool isStroked=true)
        {
            Check();if(!figure)throw new InvalidOperationException("BeginFigure is required.");
            if(!double.IsFinite(rotation)||!double.IsFinite(size.Width)||!double.IsFinite(size.Height)||!double.IsFinite(p.X)||!double.IsFinite(p.Y))throw new ArgumentException("Arc parameters must be finite.");
            double rx=Math.Abs(size.Width),ry=Math.Abs(size.Height);if(current==p)return;if(rx==0||ry==0){LineTo(p,isStroked);return;}
            double angle=rotation*Math.PI/180,cos=Math.Cos(angle),sin=Math.Sin(angle),dx=(current.X-p.X)/2,dy=(current.Y-p.Y)/2,x=cos*dx+sin*dy,y=-sin*dx+cos*dy;
            double factor=x*x/(rx*rx)+y*y/(ry*ry);if(factor>1){rx*=Math.Sqrt(factor);ry*=Math.Sqrt(factor);}
            double q=Math.Sqrt(Math.Max(0,(rx*rx*ry*ry-rx*rx*y*y-ry*ry*x*x)/(rx*rx*y*y+ry*ry*x*x)))*(large==(sweep==SweepDirection.Clockwise)?-1:1);
            double cx=q*rx*y/ry,cy=-q*ry*x/rx,centerX=cos*cx-sin*cy+(current.X+p.X)/2,centerY=sin*cx+cos*cy+(current.Y+p.Y)/2;
            double t0=Math.Atan2((y-cy)/ry,(x-cx)/rx),t1=Math.Atan2((-y-cy)/ry,(-x-cx)/rx),delta=t1-t0;
            if(sweep==SweepDirection.Clockwise&&delta<0)delta+=2*Math.PI;if(sweep==SweepDirection.CounterClockwise&&delta>0)delta-=2*Math.PI;
            int count=(int)Math.Ceiling(Math.Abs(delta)/(Math.PI/2));
            Point Map(double a,double b)=>new(centerX+cos*rx*a-sin*ry*b,centerY+sin*rx*a+cos*ry*b);
            for(int i=0;i<count;i++){double a=t0+i*delta/count,b=t0+(i+1)*delta/count,k=4.0/3*Math.Tan((b-a)/4);CubicBezierTo(Map(Math.Cos(a)-k*Math.Sin(a),Math.Sin(a)+k*Math.Cos(a)),Map(Math.Cos(b)+k*Math.Sin(b),Math.Sin(b)-k*Math.Cos(b)),i==count-1?p:Map(Math.Cos(b),Math.Sin(b)),isStroked);}
        }
        public void EndFigure(bool closed)
        {
            Check();if(!figure)throw new InvalidOperationException("No open figure.");
            if(closed)
            {
                var fillSegments = SplitFill();
                if(filled)fillSegments.Add(new(PathVerb.Close,default));
                stroke.Add(new(PathVerb.Line,ConvertTo.Point(start)));
            }
            figure=false;
        }
        private (SPath Fill, SPath Stroke) Finish()
        {
            Check();
            if(figure)EndFigure(false);
            var strokePath=new SPath(stroke,rule);
            var fillPath = fill is null ? strokePath : new SPath(fill,rule);
            ReleaseBuffers();
            return (fillPath,strokePath);
        }
        public void Dispose()
        {
            if(disposed)return;
            try
            {
                if(owner is not null)
                {
                    var paths=Finish();
                    owner.Replace(paths.Fill,paths.Stroke);
                }
            }
            finally
            {
                if(!disposed)ReleaseBuffers();
                if(owner is not null)owner.editing=false;
            }
        }
    }
}

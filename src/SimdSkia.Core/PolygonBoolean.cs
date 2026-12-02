using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SimdSkia;

// Nodes live on the public path operation's six-decimal grid. Exact orientation
// and midpoint tests keep coincident boundaries and narrow holes distinguishable.
internal static partial class PolygonBoolean
{
    private const double Scale = 1_000_000;
    private readonly record struct Node(long X, long Y) : IComparable<Node>
    {
        internal Node(PointF p) : this((long)Math.Round(p.X * Scale), (long)Math.Round(p.Y * Scale)) { }
        internal PointF ToPoint() => new((float)(X / Scale), (float)(Y / Scale));
        public int CompareTo(Node p) => X != p.X ? X.CompareTo(p.X) : Y.CompareTo(p.Y);
    }

    private readonly record struct Line(Node A, Node B)
    {
        internal long Dx => B.X - A.X;
        internal long Dy => B.Y - A.Y;
        internal long MinY => Math.Min(A.Y, B.Y);
        internal long MaxY => Math.Max(A.Y, B.Y);
    }

    private readonly record struct Winding(int A, int B)
    {
        internal Winding Add(Winding value, int sign = 1) => new(A + sign * value.A, B + sign * value.B);
    }

    private sealed class Edge(Line line, Winding winding)
    {
        internal readonly Line Line = line;
        internal readonly Winding Winding = winding;
        internal List<Node>? Cuts;
        internal void Cut(Node p)
        {
            if (p != Line.A && p != Line.B) (Cuts ??= []).Add(p);
        }
    }

    internal static PathGeometry Execute(PointF[][] first, FillRule firstRule,
        PointF[][] second, FillRule secondRule, int op)
    {
        if (TrySmall(first, firstRule, second, secondRule, op) is { } small) return small;
        var source = new Dictionary<Line, Winding>();
        AddContours(first, false, source);
        AddContours(second, true, source);
        bool exterior = Evaluate(default);
        var edges = source.Where(e => e.Value != default).Select(e => new Edge(e.Key, e.Value)).ToArray();
        bool sweepY=PreferY(edges);
        if(sweepY) Array.Sort(edges,static (a,b)=>a.Line.MinY.CompareTo(b.Line.MinY));
        else Array.Sort(edges, static (a, b) => a.Line.A.CompareTo(b.Line.A));
        bool split = false;
        for (int i = 0; i < edges.Length; i++)
        {
            var a = edges[i];
            for (int j = i + 1; j < edges.Length; j++)
            {
                var b = edges[j];
                if(sweepY ? b.Line.MinY>a.Line.MaxY : b.Line.A.X>a.Line.B.X) break;
                if (a.Line.A.X<=b.Line.B.X && b.Line.A.X<=a.Line.B.X &&
                    a.Line.MinY <= b.Line.MaxY && b.Line.MinY <= a.Line.MaxY) Intersect(a, b);
            }
            split |= a.Cuts is not null;
        }
        if (split)
        {
            source.Clear();
            foreach (var edge in edges)
            {
                var p = edge.Line.A;
                if (edge.Cuts is { } cuts)
                {
                    cuts.Sort();
                    foreach (var q in cuts)
                    {
                        if (p != q) Accumulate(source, new(p, q), edge.Winding);
                        p = q;
                    }
                }
                if (p != edge.Line.B) Accumulate(source, new(p, edge.Line.B), edge.Winding);
            }
            edges = source.Where(e => e.Value != default).Select(e => new Edge(e.Key, e.Value)).ToArray();
        }

        var boundary = new List<Line>();
        Classify(false);
        Classify(true);
        var result = Trace(CollectionsMarshal.AsSpan(boundary), exterior);
        if (result is not null) return result;
        // Two sub-grid crossings can round onto different sides of a third
        // edge. Classify on the exact arrangement before rounding its output.
        source.Clear();
        AddContours(first, false, source);
        AddContours(second, true, source);
        return ExactBoundary(source, Evaluate, exterior);

        bool Evaluate(Winding w)
        {
            return Result(w,firstRule,secondRule,op);
        }

        // Sweep only active edges at the test segment's midpoint. Horizontal
        // segments use the transposed sweep. No epsilon offsets or raster grid.
        void Classify(bool horizontal)
        {
            long Low(Line e) => horizontal ? e.A.X : e.MinY;
            long High(Line e) => horizontal ? e.B.X : e.MaxY;
            long Middle(Line e) => horizontal ? e.A.X + e.B.X : e.A.Y + e.B.Y;
            var queries = edges.Where(e => (e.Line.Dy == 0) == horizontal).ToArray();
            if (queries.Length == 0) return;
            Array.Sort(queries, (x, y) => Middle(x.Line).CompareTo(Middle(y.Line)));
            Array.Sort(edges, (x, y) => Low(x.Line).CompareTo(Low(y.Line)));
            var active = new List<Edge>();
            int next = 0;
            foreach (var edge in queries)
            {
                Line line = edge.Line;
                long ordinate = Middle(line);
                while (next < edges.Length && 2 * Low(edges[next].Line) <= ordinate)
                {
                    var candidate = edges[next++];
                    if (2 * High(candidate.Line) > ordinate) active.Add(candidate);
                }
                Winding before = default;
                for (int i = active.Count - 1; i >= 0; i--)
                {
                    var candidate = active[i];
                    var c = candidate.Line;
                    if (2 * High(c) <= ordinate)
                    {
                        active[i] = active[^1];
                        active.RemoveAt(active.Count - 1);
                        continue;
                    }
                    var side = Cross(c.Dx, c.Dy, line.A.X + line.B.X - 2 * c.A.X, line.A.Y + line.B.Y - 2 * c.A.Y);
                    int sign = horizontal ? Math.Sign(c.Dx) : -Math.Sign(c.Dy);
                    if (side != 0 && (side > 0) == (sign > 0)) before = before.Add(candidate.Winding, sign);
                }
                int step = horizontal ? Math.Sign(line.Dx) : -Math.Sign(line.Dy);
                bool insideBefore = Evaluate(before) != exterior;
                bool insideAfter = Evaluate(before.Add(edge.Winding, step)) != exterior;
                if (insideBefore != insideAfter)
                    boundary.Add((step > 0) == insideAfter ? line : new(line.B, line.A));
            }
        }
    }

    private static bool Inside(int winding, FillRule rule) =>
        (((int)rule & 1) == 0 ? winding != 0 : (winding & 1) != 0) != ((int)rule >= 2);

    private static bool PreferY(Edge[] edges)
    {
        if(edges.Length<64)return false;
        long x0=long.MaxValue,y0=long.MaxValue,x1=long.MinValue,y1=long.MinValue;
        double spansX=0,spansY=0;
        foreach(var edge in edges)
        {
            var l=edge.Line;
            x0=Math.Min(x0,l.A.X);x1=Math.Max(x1,l.B.X);y0=Math.Min(y0,l.MinY);y1=Math.Max(y1,l.MaxY);
            spansX+=l.Dx;spansY+=l.MaxY-l.MinY;
        }
        return spansY*(x1-x0)<spansX*(y1-y0);
    }

    private static bool Result(Winding w,FillRule first,FillRule second,int op)
    {
        bool a=Inside(w.A,first), b=Inside(w.B,second);
        return op switch { 0 => a && !b, 1 => a && b, 2 => a || b, 3 => a != b, _ => b && !a };
    }

    private readonly record struct Atom(Line Line, Winding Count);
    private readonly record struct Cut(Node Point, int Next);
    private const int SmallVertexLimit = 20;
    private const int SmallPartLimit = 96;

    // Small UI polygons fit in bounded stack scratch. Each original edge is
    // split only at actual crossings. Outgrowing any span selects the sweep.
    [SkipLocalsInit] // Scratch spans are read only up to their initialized element counts.
    private static PathGeometry? TrySmall(PointF[][] first, FillRule ar, PointF[][] second, FillRule br, int op)
    {
        int vertices=0;
        foreach(var contour in first) vertices+=contour.Length;
        foreach(var contour in second) vertices+=contour.Length;
        if(vertices>SmallVertexLimit) return null;
        Span<Atom> lines=stackalloc Atom[SmallVertexLimit];
        int n=SmallContours(first,false,lines);
        n+=SmallContours(second,true,lines[n..]);
        lines=lines[..n];
        long minX=long.MaxValue,minY=long.MaxValue,maxX=long.MinValue,maxY=long.MinValue;
        foreach (ref readonly var edge in lines)
        {
            minX=Math.Min(minX,edge.Line.A.X);
            maxX=Math.Max(maxX,edge.Line.B.X);
            minY=Math.Min(minY,edge.Line.MinY);
            maxY=Math.Max(maxY,edge.Line.MaxY);
        }
        if (n==0) return Trace([],Result(default,ar,br,op));
        // A midpoint difference is at most twice the extent. Four products of
        // extents <= 2^30 still fit in a signed long, including their sign.
        bool narrow = maxX-minX <= (1L<<30) && maxY-minY <= (1L<<30);
        Span<int> firstCut = stackalloc int[n];
        firstCut.Fill(-1);
        Span<Cut> cuts=stackalloc Cut[SmallPartLimit];
        Span<Node> intersections=stackalloc Node[4];
        int cutCount=0;
        for(int i=0;i<n;i++)for(int j=i+1;j<n;j++)
        {
            var a=lines[i].Line;var b=lines[j].Line;
            if(a.B.X<b.A.X||b.B.X<a.A.X||a.MaxY<b.MinY||b.MaxY<a.MinY)continue;
            int count=narrow ? SmallIntersections(a,b,intersections) : Intersections(a,b,intersections);
            foreach(var point in intersections[..count])
            {
                if(!InsertCut(a,point,ref firstCut[i],cuts,ref cutCount) ||
                   !InsertCut(b,point,ref firstCut[j],cuts,ref cutCount)) return null;
            }
        }
        Span<Node> nodes=stackalloc Node[2*n+cutCount];
        Span<int> nodeSlots=stackalloc int[256], byStart=stackalloc int[nodes.Length];
        Span<Part> parts=stackalloc Part[SmallPartLimit];
        nodeSlots.Clear();
        var graph=new SmallGraph(nodes,nodeSlots,parts,byStart,narrow);
        for(int i=0;i<n;i++)
        {
            int previous=graph.NodeId(lines[i].Line.A);
            for (int c=firstCut[i];;c=cuts[c].Next)
            {
                int p=graph.NodeId(c<0 ? lines[i].Line.B : cuts[c].Point);
                if (!graph.AddPart(previous,p,lines[i].Count)) return null;
                if (c<0) break;
                previous=p;
            }
        }
        return graph.Combine(ar,br,op);
    }

    private static bool InsertCut(Line line,Node point,ref int head,Span<Cut> cuts,ref int count)
    {
        if (point.CompareTo(line.A)<=0 || point.CompareTo(line.B)>=0) return true;
        int previous=-1, current=head;
        while (current>=0)
        {
            int order=point.CompareTo(cuts[current].Point);
            if (order==0) return true;
            if (order<0) break;
            previous=current;
            current=cuts[current].Next;
        }
        if (count==cuts.Length) return false;
        cuts[count]=new(point,current);
        if (previous<0) head=count;
        else cuts[previous]=cuts[previous] with { Next=count };
        count++;
        return true;
    }

    private static int SmallContours(PointF[][] contours,bool second,Span<Atom> lines)
    {
        int n=0;
        foreach(var points in contours)
        {
            if(points.Length<3)continue;
            var previous=new Node(points[^1]);
            foreach(var point in points)
            {
                var p=new Node(point);int sign=previous.CompareTo(p);
                if(sign!=0)lines[n++]=new(sign<0?new(previous,p):new(p,previous),
                    second?new(0,-sign):new(-sign,0));
                previous=p;
            }
        }
        return n;
    }

    private static void AddContours(PointF[][] contours, bool second, Dictionary<Line, Winding> edges)
    {
        foreach (var points in contours)
        {
            if (points.Length < 3) continue;
            var previous = new Node(points[^1]);
            foreach (var point in points)
            {
                var p = new Node(point);
                int sign = previous.CompareTo(p);
                if (sign != 0)
                {
                    int direction = sign < 0 ? 1 : -1;
                    Accumulate(edges, sign < 0 ? new(previous, p) : new(p, previous),
                        second ? new(0, direction) : new(direction, 0));
                }
                previous = p;
            }
        }
    }

    private static void Accumulate(Dictionary<Line, Winding> edges, Line line, Winding w)
    {
        ref var count = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(edges, line, out _);
        count = count.Add(w);
    }

    private static Int128 Cross(long ax, long ay, long bx, long by) => (Int128)ax * by - (Int128)ay * bx;

    private static void Intersect(Edge first, Edge second)
    {
        Line a = first.Line, b = second.Line;
        Span<Node> points=stackalloc Node[4];
        int count=Intersections(a,b,points);
        foreach(var p in points[..count])
        {
            if(p.CompareTo(a.A)>0 && p.CompareTo(a.B)<0)first.Cut(p);
            if(p.CompareTo(b.A)>0 && p.CompareTo(b.B)<0)second.Cut(p);
        }
    }
    private static int Intersections(Line a,Line b,Span<Node> points)
    {
        long dx = b.A.X - a.A.X, dy = b.A.Y - a.A.Y;
        var det = Cross(a.Dx, a.Dy, b.Dx, b.Dy);
        var t = Cross(dx, dy, b.Dx, b.Dy);
        var u = Cross(dx, dy, a.Dx, a.Dy);
        if (det == 0)
        {
            if (u != 0) return 0;
            return CollinearCuts(a,b,points);
        }
        if (det < 0) { det = -det; t = -t; u = -u; }
        if (t < 0 || t > det || u < 0 || u > det) return 0;
        var p = t == 0 ? a.A : t == det ? a.B : u == 0 ? b.A : u == det ? b.B :
            new Node((long)Math.Round(a.A.X + a.Dx * ((double)t / (double)det)),
                     (long)Math.Round(a.A.Y + a.Dy * ((double)t / (double)det)));
        points[0]=p;
        return 1;
    }

    private static int SmallIntersections(Line a,Line b,Span<Node> points)
    {
        long ax=a.Dx,ay=a.Dy,bx=b.Dx,by=b.Dy;
        long dx=b.A.X-a.A.X,dy=b.A.Y-a.A.Y;
        long det=ax*by-ay*bx, u=dx*ay-dy*ax;
        if (det==0) return u==0 ? CollinearCuts(a,b,points) : 0;
        // Non-parallel edges sharing an endpoint have no interior cut.
        if (a.A==b.A || a.B==b.B || a.B==b.A || a.A==b.B) return 0;
        long t=dx*by-dy*bx;
        if (det<0) { det=-det;t=-t;u=-u; }
        if ((ulong)t>(ulong)det || (ulong)u>(ulong)det) return 0;
        if (t==0 || t==det) points[0]=t==0 ? a.A : a.B;
        else if (u==0 || u==det) points[0]=u==0 ? b.A : b.B;
        else
        {
            double fraction=(double)t/det;
            points[0]=new((long)Math.Round(a.A.X+ax*fraction),(long)Math.Round(a.A.Y+ay*fraction));
        }
        return 1;
    }

    private static int CollinearCuts(Line a,Line b,Span<Node> points)
    {
        int n=0;
        if(a.A.CompareTo(b.A)<0 && b.A.CompareTo(a.B)<0)points[n++]=b.A;
        if(a.A.CompareTo(b.B)<0 && b.B.CompareTo(a.B)<0)points[n++]=b.B;
        if(b.A.CompareTo(a.A)<0 && a.A.CompareTo(b.B)<0)points[n++]=a.A;
        if(b.A.CompareTo(a.B)<0 && a.B.CompareTo(b.B)<0)points[n++]=a.B;
        return n;
    }

    [SkipLocalsInit] // The two lookup tables are explicitly cleared below.
    private static PathGeometry? Trace(ReadOnlySpan<Line> boundary, bool exterior)
    {
        int count = boundary.Length;
        if (count == 0) return PathGeometry.FromOwnedSegments([], exterior ? FillRule.InverseWinding : FillRule.Winding);
        // Index outgoing edges by their start node. A half-full table keeps
        // collisions short and lets small, frequently drawn paths stay on stack.
        int tableSize = checked((int)BitOperations.RoundUpToPowerOf2((uint)count * 2));
        Span<int> starts = count <= 96 ? stackalloc int[tableSize] : new int[tableSize];
        starts.Clear();
        Span<int> next = count <= 96 ? stackalloc int[count] : new int[count];
        for (int i = 0; i < count; i++)
        {
            int slot = FindStart(boundary[i].A, boundary, starts);
            next[i] = starts[slot] - 1;
            starts[slot] = i + 1;
        }
        Span<bool> used = count <= 96 ? stackalloc bool[count] : new bool[count];
        used.Clear();
        Span<Node> points = count <= 96 ? stackalloc Node[count] : new Node[count];
        int capacity = checked(count + count / 3);
        Span<PathSegment> segments = count <= 96 ? stackalloc PathSegment[capacity] : new PathSegment[capacity];
        int written = 0;
        for (int start = 0; start < count; start++)
        {
            if (used[start]) continue;
            int pointCount = 0;
            int index = start;
            while (true)
            {
                var edge = boundary[index];
                used[index] = true;
                if (pointCount >= 2 && Collinear(points[pointCount - 2], points[pointCount - 1], edge.A)) pointCount--;
                points[pointCount++] = edge.A;
                if (edge.B == boundary[start].A) break;
                index = -1;
                double best = double.NegativeInfinity;
                for (int i = starts[FindStart(edge.B, boundary, starts)] - 1; i >= 0; i = next[i])
                {
                    if (used[i]) continue;
                    if (next[i] < 0 && index < 0) { index = i; break; }
                    var exit = boundary[i];
                    double turn = Math.Atan2((double)Cross(edge.Dx, edge.Dy, exit.Dx, exit.Dy),
                        (double)edge.Dx * exit.Dx + (double)edge.Dy * exit.Dy);
                    if (turn > best) { best = turn; index = i; }
                }
                if (index < 0) return null;
            }
            if (pointCount > 2 && Collinear(points[pointCount - 2], points[pointCount - 1], points[0])) pointCount--;
            int first = pointCount > 2 && Collinear(points[pointCount - 1], points[0], points[1]) ? 1 : 0;
            if (pointCount - first < 3) continue;
            for (int i = first; i < pointCount; i++)
                segments[written++] = new(i == first ? PathVerb.Move : PathVerb.Line, points[i].ToPoint());
            segments[written++] = new(PathVerb.Close, default);
        }
        return PathGeometry.FromOwnedSegments(segments[..written].ToArray(), exterior ? FillRule.InverseWinding : FillRule.Winding);
    }

    private static int FindStart(Node node, ReadOnlySpan<Line> boundary, ReadOnlySpan<int> starts)
    {
        int mask = starts.Length - 1, slot = HashCode.Combine(node.X, node.Y) & mask;
        while (starts[slot] != 0 && boundary[starts[slot] - 1].A != node) slot = (slot + 1) & mask;
        return slot;
    }

    private static bool Collinear(Node a, Node b, Node c) => Cross(b.X - a.X, b.Y - a.Y, c.X - b.X, c.Y - b.Y) == 0;

    private readonly record struct RationalPoint(BigInteger X, BigInteger Y, BigInteger Den) : IComparable<RationalPoint>
    {
        internal RationalPoint(Node p) : this(p.X, p.Y, BigInteger.One) { }
        internal static RationalPoint On(Line line, Int128 t, Int128 divisor)
        {
            if (t==0) return new(line.A);
            if (t==divisor) return new(line.B);
            BigInteger d=(BigInteger)divisor, n=(BigInteger)t;
            BigInteger x=line.A.X*d+line.Dx*n, y=line.A.Y*d+line.Dy*n;
            var gcd=BigInteger.GreatestCommonDivisor(BigInteger.GreatestCommonDivisor(x,y),d);
            return new(x/gcd,y/gcd,d/gcd);
        }
        public int CompareTo(RationalPoint p)
        {
            int x=(X*p.Den).CompareTo(p.X*Den);
            return x!=0?x:(Y*p.Den).CompareTo(p.Y*Den);
        }
        internal Node Round() => new((long)Math.Round((double)X/(double)Den),(long)Math.Round((double)Y/(double)Den));
    }

    // Classify an atom at its exact midpoint. All input edge endpoints are integers,
    // so the floor selects exactly the same half-open crossing interval as the fraction.
    private readonly struct ExactMidpoint(RationalPoint a, RationalPoint b)
    {
        private readonly BigInteger denominator = 2 * a.Den * b.Den;
        private readonly BigInteger x = a.X * b.Den + b.X * a.Den;
        private readonly BigInteger y = a.Y * b.Den + b.Y * a.Den;

        private static long Floor(BigInteger n, BigInteger d)
        {
            var quotient = BigInteger.DivRem(n, d, out var remainder);
            return (long)quotient - (remainder.Sign < 0 ? 1 : 0);
        }

        internal Node Cell => new(Floor(x, denominator), Floor(y, denominator));

        internal int Side(Line line, Node cell)
        {
            var cross = Cross(line.Dx, line.Dy, cell.X - line.A.X, cell.Y - line.A.Y);
            // Moving from the cell corner to the midpoint changes the determinant
            // by strictly less than |dx| + |dy|. Only nearby edges need big integers.
            long error = Math.Abs(line.Dx) + Math.Abs(line.Dy);
            if (cross >= error) return 1;
            if (cross <= -error) return -1;
            return (line.Dx * (y - line.A.Y * denominator) -
                    line.Dy * (x - line.A.X * denominator)).Sign;
        }
    }

    private static PathGeometry ExactBoundary(Dictionary<Line,Winding> source,Func<Winding,bool> evaluate,bool exterior)
    {
        var lines=source.Where(p=>p.Value!=default).OrderBy(p=>p.Key.A.X).ToArray();
        var cuts=new List<RationalPoint>?[lines.Length];
        for(int i=0;i<lines.Length;i++)
        {
            var a=lines[i].Key;
            for(int j=i+1;j<lines.Length && lines[j].Key.A.X<=a.B.X;j++)
            {
                var b=lines[j].Key;
                if(a.MinY>b.MaxY || b.MinY>a.MaxY)continue;
                long dx=b.A.X-a.A.X,dy=b.A.Y-a.A.Y;
                var det=Cross(a.Dx,a.Dy,b.Dx,b.Dy);
                var t=Cross(dx,dy,b.Dx,b.Dy);var u=Cross(dx,dy,a.Dx,a.Dy);
                if(det==0)
                {
                    if(u!=0)continue;
                    AddInterior(i,b.A);AddInterior(i,b.B);AddInterior(j,a.A);AddInterior(j,a.B);
                }
                else
                {
                    if(det<0){det=-det;t=-t;u=-u;}
                    if(t<0||u<0||t>det||u>det)continue;
                    var point=RationalPoint.On(a,t,det);
                    if(t>0&&t<det)(cuts[i]??=[]).Add(point);
                    if(u>0&&u<det)(cuts[j]??=[]).Add(point);
                }
            }
        }
        void AddInterior(int index,Node p)
        {
            var line=lines[index].Key;
            if(line.A.CompareTo(p)<0 && p.CompareTo(line.B)<0)(cuts[index]??=[]).Add(new(p));
        }
        var atoms=new Dictionary<(RationalPoint A,RationalPoint B),(Line Line,Winding Count)>();
        for(int i=0;i<lines.Length;i++)
        {
            var (line,w)=lines[i];var start=new RationalPoint(line.A);
            void Add(RationalPoint end)
            {
                if(start==end)return;
                var key=(start,end);
                atoms[key]=(line,atoms.GetValueOrDefault(key).Count.Add(w));
                start=end;
            }
            if(cuts[i] is { } points){points.Sort();foreach(var p in points)Add(p);}
            Add(new(line.B));
        }
        var queries = atoms.Where(pair => pair.Value.Count != default).Select(pair =>
        {
            var (a, b) = pair.Key;
            var midpoint = new ExactMidpoint(a, b);
            return (a, b, pair.Value.Line, pair.Value.Count, midpoint, cell: midpoint.Cell);
        }).ToArray();
        var boundary = new Line[queries.Length];
        Classify(false);
        Classify(true);
        var result = new List<Line>();
        foreach (var edge in boundary)
            if (edge.A != edge.B) result.Add(edge);
        return Trace(CollectionsMarshal.AsSpan(result),exterior)??throw new InvalidOperationException("Inconsistent polygon boundary.");

        void Classify(bool horizontal)
        {
            long Low(Line line) => horizontal ? line.A.X : line.MinY;
            long High(Line line) => horizontal ? line.B.X : line.MaxY;
            long Ordinate(int i) => horizontal ? queries[i].cell.X : queries[i].cell.Y;
            var order = Enumerable.Range(0, queries.Length)
                .Where(i => (queries[i].Line.Dy == 0) == horizontal).OrderBy(Ordinate).ToArray();
            if (order.Length == 0) return;
            Array.Sort(lines, (a, b) => Low(a.Key).CompareTo(Low(b.Key)));
            var active = new List<int>();
            int next = 0;
            foreach (int i in order)
            {
                long ordinate = Ordinate(i);
                while (next < lines.Length && Low(lines[next].Key) <= ordinate)
                {
                    if (High(lines[next].Key) > ordinate) active.Add(next);
                    next++;
                }
                ref readonly var query = ref queries[i];
                var before = default(Winding);
                for (int k = active.Count - 1; k >= 0; k--)
                {
                    var (line, winding) = lines[active[k]];
                    if (High(line) <= ordinate)
                    {
                        active[k] = active[^1];
                        active.RemoveAt(active.Count - 1);
                        continue;
                    }
                    int direction = horizontal ? Math.Sign(line.Dx) : -Math.Sign(line.Dy);
                    if (line != query.Line && query.midpoint.Side(line, query.cell) == direction)
                        before = before.Add(winding, direction);
                }
                int step = horizontal ? Math.Sign(query.Line.Dx) : -Math.Sign(query.Line.Dy);
                bool left = evaluate(before) != exterior, right = evaluate(before.Add(query.Count, step)) != exterior;
                if (left == right) continue;
                var p = query.a.Round();
                var q = query.b.Round();
                boundary[i] = (step > 0) == right ? new(p, q) : new(q, p);
            }
        }
    }
}

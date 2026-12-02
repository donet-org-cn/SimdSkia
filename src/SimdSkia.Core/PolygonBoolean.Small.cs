using System.Runtime.CompilerServices;

namespace SimdSkia;

internal static partial class PolygonBoolean
{
    private readonly record struct Part(int A, int B, Winding Count, int Next);

    // A small overlay fits on the stack. Each part has two directed sides.
    // One ray per connected component accounts for enclosing contours, then
    // adjacent sides share a winding without another point-in-polygon test.
    private ref struct SmallGraph
    {
        private readonly Span<Node> nodes;
        private readonly Span<Part> parts;
        private readonly Span<int> slots, byStart;
        private readonly bool narrow;
        private int nodeCount;
        private int partCount;

        internal SmallGraph(Span<Node> nodes, Span<int> slots, Span<Part> parts, Span<int> byStart, bool narrow)
        {
            this.nodes = nodes;
            this.slots = slots;
            this.parts = parts;
            this.byStart = byStart;
            this.narrow = narrow;
        }

        internal int NodeId(Node p)
        {
            int mask = slots.Length - 1;
            int slot = HashCode.Combine(p.X, p.Y) & mask;
            while (slots[slot] != 0)
            {
                int existing = slots[slot] - 1;
                if (nodes[existing] == p) return existing;
                slot = (slot + 1) & mask;
            }
            int id = nodeCount++;
            nodes[id] = p;
            slots[slot] = id + 1;
            byStart[id] = -1;
            return id;
        }

        internal bool AddPart(int a, int b, Winding winding)
        {
            for (int i = byStart[a]; i >= 0; i = parts[i].Next)
            {
                if (parts[i].B != b) continue;
                parts[i] = parts[i] with { Count = parts[i].Count.Add(winding) };
                return true;
            }
            if (partCount == parts.Length) return false;
            parts[partCount] = new(a, b, winding, byStart[a]);
            byStart[a] = partCount++;
            return true;
        }

        private int Start(int side) => (side & 1) == 0 ? parts[side >> 1].A : parts[side >> 1].B;

        private int CrossSign(long ax, long ay, long bx, long by) =>
            narrow ? Math.Sign(ax * by - ay * bx) : Int128.Sign(Cross(ax, ay, bx, by));

        private int CompareDirection(Node center, int a, int b)
        {
            Node endA = nodes[Start(a ^ 1)], endB = nodes[Start(b ^ 1)];
            long ax = endA.X - center.X, ay = endA.Y - center.Y;
            long bx = endB.X - center.X, by = endB.Y - center.Y;
            bool upperA = ay > 0 || (ay == 0 && ax >= 0), upperB = by > 0 || (by == 0 && bx >= 0);
            return upperA == upperB ? -CrossSign(ax, ay, bx, by) : upperA ? -1 : 1;
        }

        private Winding RightAt(int id)
        {
            ref readonly var seed = ref parts[id];
            Node a = nodes[seed.A], b = nodes[seed.B];
            long x = a.X + b.X, y = a.Y + b.Y;
            bool horizontal = a.Y == b.Y;
            Winding before = default;
            foreach (ref readonly var part in parts[..partCount])
            {
                if (part.Count == default) continue;
                Node c = nodes[part.A], d = nodes[part.B];
                if (horizontal ? 2*c.X > x || x >= 2*d.X :
                    2*Math.Min(c.Y,d.Y) > y || y >= 2*Math.Max(c.Y,d.Y)) continue;
                int sign = horizontal ? 1 : -d.Y.CompareTo(c.Y);
                if (CrossSign(d.X-c.X, d.Y-c.Y, x-2*c.X, y-2*c.Y) == sign)
                    before = before.Add(part.Count, sign);
            }
            return horizontal || b.Y < a.Y ? before : before.Add(seed.Count, -1);
        }

        // Replace each vertex's adjacency list with cyclic angular order.
        private bool OrderSides(scoped Span<int> ccw, scoped Span<int> cw)
        {
            Span<int> first = stackalloc int[nodeCount];
            first.Fill(-1);
            for (int i = 0; i < partCount; i++)
            {
                if (parts[i].Count == default) continue;
                int a = parts[i].A, b = parts[i].B, h = 2*i;
                ccw[h] = first[a]; first[a] = h;
                ccw[h+1] = first[b]; first[b] = h+1;
            }
            Span<int> outgoing = stackalloc int[ccw.Length];
            for (int v = 0; v < nodeCount; v++)
            {
                int count = 0;
                for (int h = first[v]; h >= 0; h = ccw[h]) outgoing[count++] = h;
                if (count == 0) continue;
                if (count < 2) return false;
                if (count > 2)
                {
                    for (int i = 1; i < count; i++)
                    {
                        int h = outgoing[i], j = i;
                        while (j > 0)
                        {
                            int order = CompareDirection(nodes[v], outgoing[j-1], h);
                            if (order == 0) return false;
                            if (order < 0) break;
                            outgoing[j] = outgoing[j-1];
                            j--;
                        }
                        outgoing[j] = h;
                    }
                }
                int previous = outgoing[count-1];
                foreach (int h in outgoing[..count])
                {
                    ccw[previous] = h;
                    cw[h] = previous;
                    previous = h;
                }
            }
            return true;
        }

        private static bool Assign(int side, Winding value, Span<byte> known, Span<Winding> right,
            Span<int> pending, ref int count)
        {
            if (known[side] != 0) return right[side] == value;
            known[side] = 1;
            right[side] = value;
            pending[count++] = side;
            return true;
        }

        [SkipLocalsInit]
        internal PathGeometry? Combine(FillRule ar, FillRule br, int op)
        {
            int sides = partCount*2;
            Span<int> ccw = stackalloc int[sides], cw = stackalloc int[sides];
            if (!OrderSides(ccw, cw)) return null;
            Span<byte> selected = stackalloc byte[sides];
            selected.Clear();
            Span<Winding> right = stackalloc Winding[sides];
            Span<int> pending = stackalloc int[sides];
            for (int i = 0; i < partCount; i++)
            {
                if (selected[2*i] != 0 || parts[i].Count == default) continue;
                int count = 0;
                Assign(2*i, RightAt(i), selected, right, pending, ref count);
                while (count > 0)
                {
                    int h = pending[--count];
                    var left = right[h].Add(parts[h >> 1].Count, (h & 1) == 0 ? 1 : -1);
                    if (!Assign(h ^ 1, left, selected, right, pending, ref count) ||
                        !Assign(ccw[h], left, selected, right, pending, ref count)) return null;
                }
            }
            bool exterior = Result(default, ar, br, op);
            int boundaries = 0;
            for (int i = 0; i < partCount; i++)
            {
                int h = 2*i;
                if (selected[h] == 0) continue;
                bool leftInside = Result(right[h+1], ar, br, op) != exterior;
                bool rightInside = Result(right[h], ar, br, op) != exterior;
                selected[h] = (byte)(leftInside && !rightInside ? 1 : 0);
                selected[h+1] = (byte)(rightInside && !leftInside ? 1 : 0);
                if (rightInside != leftInside) boundaries++;
            }
            Span<PathSegment> segments = stackalloc PathSegment[boundaries + boundaries/3];
            Span<Node> points = stackalloc Node[boundaries];
            int written = 0;
            for (int start = 0; start < sides; start++)
            {
                if (selected[start] == 0) continue;
                int h = start, length = 0;
                do
                {
                    selected[h] = 0;
                    Node p = nodes[Start(h)];
                    if (length >= 2 && Collinear(points[length-2], points[length-1], p)) length--;
                    points[length++] = p;
                    if (Start(h ^ 1) == Start(start)) break;
                    int incoming = h ^ 1;
                    h = cw[incoming];
                    while (h != incoming && selected[h] == 0) h = cw[h];
                    if (h == incoming) return null;
                } while (true);
                if (length > 2 && Collinear(points[length-2], points[length-1], points[0])) length--;
                int first = length > 2 && Collinear(points[length-1], points[0], points[1]) ? 1 : 0;
                if (length-first < 3) continue;
                for (int i = first; i < length; i++)
                    segments[written++] = new(i == first ? PathVerb.Move : PathVerb.Line, points[i].ToPoint());
                segments[written++] = new(PathVerb.Close, default);
            }
            return PathGeometry.FromOwnedSegments(segments[..written].ToArray(), exterior ? FillRule.InverseWinding : FillRule.Winding);
        }
    }
}

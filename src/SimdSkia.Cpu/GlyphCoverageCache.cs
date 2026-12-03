using System.Numerics;

namespace SimdSkia.Cpu;

// Glyph masks are shared by unrelated labels. Integer scrolling changes only
// placement. Raw masks exclude color, brush, clip and destination; packed runs
// also key the optional preblend luminance (not opacity or brush identity).
internal static class GlyphCoverageCache
{
    internal readonly record struct Placement(CoverageMask Mask,int X,int Y);
    internal sealed record Batch(Placement[] Glyphs,long Bytes);
    private readonly record struct GlyphKey(PathGeometry Outline,Matrix3 Matrix,bool Antialias,float Tolerance);
    private readonly record struct RunKey(GlyphRunGeometry Run,Matrix3 Matrix,bool Antialias,float Tolerance,bool SnapBaseline,int Luminance)
    {
        public bool Equals(RunKey other)=>Matrix==other.Matrix&&Antialias==other.Antialias&&Tolerance==other.Tolerance&&
            SnapBaseline==other.SnapBaseline&&Luminance==other.Luminance&&Run.ContentEquals(other.Run);
        public override int GetHashCode()=>HashCode.Combine(Run.ContentHash,Matrix,Antialias,Tolerance,SnapBaseline,Luminance);
    }
    private sealed record GlyphEntry(GlyphKey Key,CoverageMask Mask,long Bytes);
    private sealed class RunEntry(RunKey key,Batch batch,long payloadBytes)
    {
        internal readonly RunKey Key=key;
        internal readonly Batch Batch=batch;
        internal readonly long PayloadBytes=payloadBytes;
        // Clock/second-chance replacement avoids relinking managed references
        // (and their GC write barriers) for every glyph on every rendered frame.
        internal volatile bool Referenced=true;
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal bool Matches(in Matrix3 m,bool aa,float tolerance,bool snap,int luminance)
        {
            // The run identity was already checked by recentRuns. Compare the
            // remaining fields directly without copying a 56-byte record key.
            ref readonly var old=ref Key;
            return old.Antialias==aa&&old.Tolerance==tolerance&&old.SnapBaseline==snap&&old.Luminance==luminance&&
                old.Matrix.M00==m.M00&&old.Matrix.M01==m.M01&&old.Matrix.M02==m.M02&&
                old.Matrix.M10==m.M10&&old.Matrix.M11==m.M11&&old.Matrix.M12==m.M12&&
                old.Matrix.M20==m.M20&&old.Matrix.M21==m.M21&&old.Matrix.M22==m.M22;
        }
    }
    private static readonly object gate=new();
    private static readonly Dictionary<GlyphKey,LinkedListNode<GlyphEntry>> glyphs=[];
    private static readonly LinkedList<GlyphEntry> glyphOrder=[];
    private static readonly Dictionary<RunKey,LinkedListNode<RunEntry>> runs=[];
    // One index entry per resident run, sharing the existing clock node. Ordinary
    // labels and integer scrolling keep the same normalized transform; looking
    // up their immutable run identity avoids hashing nine matrix floats on each
    // frame. Eviction removes the index too, so it cannot retain evicted masks.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<GlyphRunGeometry,LinkedListNode<RunEntry>> recentRuns=new();
    private static readonly LinkedList<RunEntry> runOrder=[];
    private static readonly Dictionary<GlyphRunGeometry,(int Count,long Bytes)> runOwners=[];
    private static long glyphBytes,runBytes;
    internal const long MaximumGlyphBytes=8*1024*1024,MaximumRunBytes=4*1024*1024;
    internal const int MaximumGlyphs=4096,MaximumRuns=512;
    // Packed runs avoid per-frame mask/gamma reconstruction and usually hold
    // the useful hot set. Give them 3/4 of the shared 2 MiB font budget rather
    // than starving them while outline and glyph partitions sit unused.
    internal static long GlyphByteLimit=128*1024,RunByteLimit=1536*1024;
    internal static int GlyphCountLimit=MaximumGlyphs,RunCountLimit=MaximumRuns;
    internal static bool Enabled=true;
    internal static (int Glyphs,int Runs,long GlyphBytes,long RunBytes) Statistics{get{lock(gate)return(glyphs.Count,runs.Count,glyphBytes,runBytes);}}
    internal static int RecentRunCount{get{lock(gate)return recentRuns.Count;}}
    internal static void Clear(){lock(gate){glyphs.Clear();glyphOrder.Clear();runs.Clear();recentRuns.Clear();runOrder.Clear();runOwners.Clear();glyphBytes=runBytes=0;}}
    internal static void Configure(long glyphBudget,long runBudget,int count)
    {lock(gate){GlyphByteLimit=Math.Min(MaximumGlyphBytes,Math.Max(0,glyphBudget));RunByteLimit=Math.Min(MaximumRunBytes,Math.Max(0,runBudget));GlyphCountLimit=count<=0?0:MaximumGlyphs;RunCountLimit=Math.Min(MaximumRuns,Math.Max(0,count));Clear();}}
    internal static Batch Resolve(GlyphRunGeometry run,Matrix3 matrix,bool aa,float tolerance,bool snapBaseline,int luminance,out int x,out int y)
    {
        // Keep the normalized arithmetic bounded and deterministic under scrolling.
        if(MathF.Abs(matrix.M02)>65536||MathF.Abs(matrix.M12)>65536)
            throw new NotSupportedException("Glyph origin exceeds the supported device coordinate range (+/-65536).");
        // The validated origin is within +/-65536. Truncate and correct the
        // negative fraction without a portable-x64 MathF.Floor library call.
        x=(int)matrix.M02;if(matrix.M02<x)x--;
        y=(int)matrix.M12;if(matrix.M12<y)y--;
        var local=matrix with{M02=matrix.M02-x,M12=matrix.M12-y};
        if(Enabled && recentRuns.TryGetValue(run,out var recent) && recent.Value.Matches(local,aa,tolerance,snapBaseline,luminance))
        {recent.Value.Referenced=true;return recent.Value.Batch;}
        return ResolveOtherTransform(new RunKey(run,local,aa,tolerance,snapBaseline,luminance));
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static Batch ResolveOtherTransform(RunKey key)
    {
        if(Enabled)lock(gate)
        {
            if(runs.TryGetValue(key,out var cached))
            {
                // Do not retain every short-lived wrapper that has equal content.
                // The identity index contains only the one resident run owner.
                if(ReferenceEquals(key.Run,cached.Value.Key.Run))recentRuns[key.Run]=cached;
                cached.Value.Referenced=true;return cached.Value.Batch;
            }
        }
        return ResolveMiss(key);
    }
    // Keep the common cache hit free of the packing/gamma/eviction slow path's
    // locals and code footprint, particularly in portable Native AOT.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static Batch ResolveMiss(RunKey key)
    {
        var run=key.Run;var local=key.Matrix;bool aa=key.Antialias,snapBaseline=key.SnapBaseline;
        float tolerance=key.Tolerance;int luminance=key.Luminance;
        var placements=new Placement[run.Glyphs.Length];int index=0;long geometryBytes=128L+placements.Length*24L,retained=geometryBytes;
        bool quantized=run.Positioning==GlyphPositioning.QuarterPixel;
        var fontTransform=(local with{M02=0,M12=0})*run.FontTransform;
        foreach(var glyph in run.Glyphs)
        {
            var origin=local.Map(glyph.Position.X,glyph.Position.Y);
            float px=origin.X,py=origin.Y;
            if(quantized)
            {
                float sx=aa?4:1,sy=sx;
                if(snapBaseline){if(local.M10==0)sy=1;else if(local.M00==0)sx=1;}
                px=MathF.Floor(px*sx+.5f)/sx;py=MathF.Floor(py*sy+.5f)/sy;
            }
            var transform=fontTransform;
            transform=transform with{M02=transform.M02+px,M12=transform.M12+py};
            var mask=ResolveGlyph(glyph.Outline,transform,aa,tolerance,out int dx,out int dy);
            placements[index++]=new(mask,dx,dy);
            // Count all referenced mask/outline data, even when shared or evicted
            // from the glyph dictionary, so run entries cannot bypass a budget.
            retained+=Size(mask,glyph.Outline);
            geometryBytes+=glyph.Outline.Segments.Length*32L;
        }
        // Pack consecutive glyphs with disjoint ink. Shared covered pixels start
        // a new batch, preserving input-order alpha/composite semantics.
        var packed=PackDisjoint(placements);
        var batch=packed is not null?new Batch(packed,geometryBytes+packed.Sum(p=>128L+p.Mask.Data.LongLength)):new Batch(placements,retained);
        if(luminance>=0)
        {
            var table=GlyphMaskGamma.Table(luminance);
            foreach(ref var placement in batch.Glyphs.AsSpan())
            {
                // Packed masks are newly owned by this run. Correct them in place;
                // unpacked masks still belong to the shared, color-free glyph cache.
                if(packed is not null)
                {
                    var data=placement.Mask.Data;for(int i=0;i<data.Length;i++)data[i]=table[data[i]];
                }
                else placement=placement with{Mask=Correct(placement.Mask,table)};
            }
        }
        // Different subpixel phases retain the SAME immutable shaped run. Count
        // its geometry once, with a reference count, instead of evicting useful
        // masks as though every phase owned another copy of every outline.
        long payload=batch.Bytes-geometryBytes+96;
        if(Enabled&&RunCountLimit>0&&payload+geometryBytes<=RunByteLimit)lock(gate)
        {
            if(RunCountLimit<=0||payload+geometryBytes>RunByteLimit)return batch;
            if(runs.TryGetValue(key,out var existing)){existing.Value.Referenced=true;return existing.Value.Batch;}
            long Required()=>payload+(runOwners.ContainsKey(key.Run)?0:geometryBytes);
            while(runs.Count>=RunCountLimit||runBytes+Required()>RunByteLimit)
            {
                var first=runOrder.First!;
                if(first.Value.Referenced){first.Value.Referenced=false;runOrder.RemoveFirst();runOrder.AddLast(first);continue;}
                runBytes-=first.Value.PayloadBytes;runs.Remove(first.Value.Key);
                var owner=runOwners[first.Value.Key.Run];
                if(owner.Count==1){runOwners.Remove(first.Value.Key.Run);runBytes-=owner.Bytes;}
                else runOwners[first.Value.Key.Run]=(owner.Count-1,owner.Bytes);
                if(recentRuns.TryGetValue(first.Value.Key.Run,out var recent)&&ReferenceEquals(recent,first))recentRuns.TryRemove(first.Value.Key.Run,out _);
                runOrder.RemoveFirst();
            }
            if(runOwners.TryGetValue(run,out var retainedOwner))runOwners[run]=(retainedOwner.Count+1,retainedOwner.Bytes);
            else{runOwners.Add(run,(1,geometryBytes));runBytes+=geometryBytes;}
            var node=runOrder.AddLast(new RunEntry(key,batch,payload));runs.Add(key,node);recentRuns[run]=node;runBytes+=payload;
        }
        return batch;
    }
    private static CoverageMask Correct(CoverageMask mask,ReadOnlySpan<byte> table)
    {
        var data=new byte[mask.Data.Length];for(int i=0;i<data.Length;i++)data[i]=table[mask.Data[i]];
        var runs=new CoverageRun[mask.Runs.Length];for(int i=0;i<runs.Length;i++)runs[i]=mask.Runs[i] with{Coverage=table[mask.Runs[i].Coverage]};
        return mask with{Data=data,RunArray=runs};
    }
    private static Placement[]? PackDisjoint(Placement[] placements)
    {
        int left=int.MaxValue,top=int.MaxValue,right=int.MinValue,bottom=int.MinValue;
        foreach(var p in placements)
        {
            if(p.Mask.Width==0||p.Mask.Height==0)continue;
            left=Math.Min(left,p.X+p.Mask.Left);top=Math.Min(top,p.Y+p.Mask.Top);
            right=Math.Max(right,p.X+p.Mask.Left+p.Mask.Width);bottom=Math.Max(bottom,p.Y+p.Mask.Top+p.Mask.Height);
        }
        if(left==int.MaxValue)return [];
        int width=right-left,height=bottom-top;
        if((long)width*height>512*1024)return null;
        var data=new byte[width*height];var result=new List<Placement>();
        int groupLeft=right,groupTop=bottom,groupRight=left,groupBottom=top;
        void Flush(bool final=false)
        {
            if(groupLeft>=groupRight||groupTop>=groupBottom)return;
            int w=groupRight-groupLeft,h=groupBottom-groupTop;
            bool transfer=final&&groupLeft==left&&groupTop==top&&groupRight==right&&groupBottom==bottom;
            var packed=transfer?data:new byte[w*h];
            if(!transfer)for(int y=0;y<h;y++)data.AsSpan((groupTop-top+y)*width+groupLeft-left,w).CopyTo(packed.AsSpan(y*w,w));
            result.Add(new(new(0,0,w,h,packed,[],true),groupLeft,groupTop));
            if(!final)data.AsSpan().Clear();groupLeft=right;groupTop=bottom;groupRight=left;groupBottom=top;
        }
        foreach(var p in placements)
        {
            if(p.Mask.Width==0||p.Mask.Height==0)continue;
            int x=p.X+p.Mask.Left,y=p.Y+p.Mask.Top;
            bool intersects=x<groupRight && x+p.Mask.Width>groupLeft && y<groupBottom && y+p.Mask.Height>groupTop;
            if(intersects && OverlapsInk(p,data,width,left,top))
            {
                Flush();
                intersects=false;
            }
            CopyGlyph(p,data,width,left,top,intersects);
            groupLeft=Math.Min(groupLeft,x);groupTop=Math.Min(groupTop,y);
            groupRight=Math.Max(groupRight,x+p.Mask.Width);groupBottom=Math.Max(groupBottom,y+p.Mask.Height);
        }
        Flush(final:true);return result.ToArray();
    }
    private static bool OverlapsInk(Placement p,byte[] data,int width,int left,int top)
    {
        var mask=p.Mask;
        if(mask.Data.Length==0)
        {
            foreach(var run in mask.Runs)
            {
                int offset=(run.Y+p.Y-top)*width+run.X+p.X-left;
                if(data.AsSpan(offset,run.Length).ContainsAnyExcept((byte)0))return true;
            }
            return false;
        }
        int start=(mask.Top+p.Y-top)*width+mask.Left+p.X-left;
        for(int y=0;y<mask.Height;y++)
        {
            var src=mask.Data.AsSpan(y*mask.Width,mask.Width);
            var dst=data.AsSpan(start+y*width,mask.Width);
            int x=0;
            if(CpuOptions.EnableSimd && Vector.IsHardwareAccelerated)
                for(;x<=src.Length-Vector<byte>.Count;x+=Vector<byte>.Count)
                    if(Vector.Min(new Vector<byte>(src[x..]),new Vector<byte>(dst[x..]))!=Vector<byte>.Zero)return true;
            for(;x<src.Length;x++)if(src[x]!=0 && dst[x]!=0)return true;
        }
        return false;
    }
    private static void CopyGlyph(Placement p,byte[] data,int width,int left,int top,bool intersects)
    {
        var mask=p.Mask;
        if(mask.Data.Length==0)
        {
            foreach(var run in mask.Runs)
                data.AsSpan((run.Y+p.Y-top)*width+run.X+p.X-left,run.Length).Fill(run.Coverage);
            return;
        }
        int start=(mask.Top+p.Y-top)*width+mask.Left+p.X-left;
        for(int y=0;y<mask.Height;y++)
        {
            var src=mask.Data.AsSpan(y*mask.Width,mask.Width);
            var dst=data.AsSpan(start+y*width,mask.Width);
            if(!intersects){src.CopyTo(dst);continue;}
            // OverlapsInk proved that at most one of the two coverages is nonzero.
            int x=0;
            if(CpuOptions.EnableSimd && Vector.IsHardwareAccelerated)
                for(;x<=src.Length-Vector<byte>.Count;x+=Vector<byte>.Count)
                    (new Vector<byte>(src[x..])|new Vector<byte>(dst[x..])).CopyTo(dst[x..]);
            for(;x<src.Length;x++)dst[x]|=src[x];
        }
    }
    private static long Size(CoverageMask mask,PathGeometry outline)=>128L+mask.Data.LongLength+mask.RunArray.LongLength*16+outline.Segments.Length*32L;
    private static CoverageMask ResolveGlyph(PathGeometry outline,Matrix3 transform,bool aa,float tolerance,out int x,out int y)
    {
        var b=outline.ControlBounds;
        if(outline.Segments.IsEmpty){x=y=0;return new(0,0,0,0,[],[]);}
        var a=transform.Map(b.Left,b.Top);var c=transform.Map(b.Right,b.Top);var d=transform.Map(b.Left,b.Bottom);var e=transform.Map(b.Right,b.Bottom);
        float left=Math.Min(Math.Min(a.X,c.X),Math.Min(d.X,e.X)),top=Math.Min(Math.Min(a.Y,c.Y),Math.Min(d.Y,e.Y));
        float right=Math.Max(Math.Max(a.X,c.X),Math.Max(d.X,e.X)),bottom=Math.Max(Math.Max(a.Y,c.Y),Math.Max(d.Y,e.Y));
        if(!float.IsFinite(left)||!float.IsFinite(top)||!float.IsFinite(right)||!float.IsFinite(bottom)||left < -65536||top < -65536||right>65536||bottom>65536)
            throw new NotSupportedException("Glyph bounds exceed the supported device coordinate range (+/-65536).");
        x=(int)MathF.Floor(left)-1;y=(int)MathF.Floor(top)-1;
        int width=(int)MathF.Ceiling(right)+1-x,height=(int)MathF.Ceiling(bottom)+1-y;
        if((long)width*height>4*1024*1024)throw new NotSupportedException("One glyph exceeds the 4 MiB raster mask limit.");
        var local=transform with{M02=transform.M02-x,M12=transform.M12-y};var key=new GlyphKey(outline,local,aa,tolerance);
        if(Enabled)lock(gate)if(glyphs.TryGetValue(key,out var cached)){glyphOrder.Remove(cached);glyphOrder.AddLast(cached);return cached.Value.Mask;}
        var mask=PathRasterizer.Rasterize(outline,local,tolerance,width,height,aa,compactRuns:true);
        long size=Size(mask,outline);
        if(Enabled&&GlyphCountLimit>0&&size<=GlyphByteLimit)lock(gate)
        {
            if(GlyphCountLimit<=0||size>GlyphByteLimit)return mask;
            if(glyphs.TryGetValue(key,out var existing))return existing.Value.Mask;
            while(glyphs.Count>=GlyphCountLimit||glyphBytes+size>GlyphByteLimit)
            {var first=glyphOrder.First!;glyphBytes-=first.Value.Bytes;glyphs.Remove(first.Value.Key);glyphOrder.RemoveFirst();}
            glyphs.Add(key,glyphOrder.AddLast(new GlyphEntry(key,mask,size)));glyphBytes+=size;
        }
        return mask;
    }
}

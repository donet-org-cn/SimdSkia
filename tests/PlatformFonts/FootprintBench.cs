using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Media;
using SimdSkia;
using SimdSkia.Avalonia;
using SimdSkia.Cpu;
using SimdSkia.Text;
using FontManager = SimdSkia.Avalonia.FontManager;

internal static class FootprintBench
{
    internal static void IdleFrame(string path,int width,int height)
    {
        using var original=new PixelBuffer(width,height,PixelFormat.Bgra8888,AlphaFormat.Premultiplied);
        using(var file=File.OpenRead(path))file.ReadExactly(original.GetPixelSpan());
        for(int i=0;i<11;i++)
        {
            long start=Stopwatch.GetTimestamp();
            var frame=RetainedFrame.TryCapture(original)??throw new InvalidOperationException("Frame did not compact.");
            double captureMs=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            start=Stopwatch.GetTimestamp();
            using var restored=new PixelBuffer(width,height,original.Format,original.Alpha);
            frame.Restore(restored);
            double restoreMs=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if(!restored.GetPixelSpan().SequenceEqual(original.GetPixelSpan()))throw new InvalidOperationException("Frame differs after restore.");
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new{i,captureMs,restoreMs,savedBytes=frame.ByteCount,rawBytes=original.ByteCount}));
        }
    }

    internal static void Registered(string fontPath,bool fromSpan)
    {
        using var process=Process.GetCurrentProcess();
        long initial=GC.GetTotalMemory(true);
        long allocated=GC.GetAllocatedBytesForCurrentThread(),start=Stopwatch.GetTimestamp();
        FontManager? manager=null;
        IPlatformTypeface? face=null;
        TrueTypeFont font;
        if(fromSpan)font=ReadStandalone(fontPath);
        else
        {
            manager=new FontManager([fontPath]);
            if(!manager.TryCreateGlyphTypeface(manager.GetDefaultFontFamilyName(),FontStyle.Normal,FontWeight.Normal,FontStretch.Normal,out face))
                throw new InvalidOperationException("Cannot select the registered font.");
            font=((PlatformTypeface)face).Data.Font;
        }
        double registerMs=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        long registerBytes=GC.GetAllocatedBytesForCurrentThread()-allocated;
        static int Bounds(TrueTypeFont font,int passes)
        {
            int checksum=0;
            for(int pass=0;pass<passes;pass++)
            for(int i=0;i<font.GlyphCount;i++)
                checksum=unchecked(checksum*31+(int)font.GetGlyphBounds((ushort)((long)i*7919%font.GlyphCount)).Right);
            return checksum;
        }
        long before=GC.GetAllocatedBytesForCurrentThread(),boundsStart=Stopwatch.GetTimestamp();
        int boundsChecksum=Bounds(font,1);
        double coldBoundsMs=Stopwatch.GetElapsedTime(boundsStart).TotalMilliseconds;
        long coldBoundsBytes=GC.GetAllocatedBytesForCurrentThread()-before;
        var warmup=Stopwatch.StartNew();
        do{Bounds(font,8);}while(warmup.ElapsedMilliseconds<500);
        before=GC.GetAllocatedBytesForCurrentThread();boundsStart=Stopwatch.GetTimestamp();
        int warmChecksum=Bounds(font,80);
        double warmBoundsNs=Stopwatch.GetElapsedTime(boundsStart).TotalNanoseconds/(80*font.GlyphCount);
        long warmBoundsBytes=GC.GetAllocatedBytesForCurrentThread()-before;
        int checksum=0;
        for(int i=0;i<128;i++)
        {
            ushort glyph=(ushort)(i*(font.GlyphCount-1)/127);
            checksum=unchecked(checksum*31+font.Outline(glyph).Segments.Length);
        }
        long retained=GC.GetTotalMemory(true)-initial;
        process.Refresh();
        using var exported=font.OpenStream();
        long sequentialBytes=0;double sequentialMs=0;
        if(manager is not null)
        {
            // Warm the registered face's content digest outside the one-way stream measurement.
            using var input=File.OpenRead(fontPath);
            if(!manager.TryCreateGlyphTypeface(input,FontSimulations.None,out var match))throw new InvalidOperationException();
            match.Dispose();input.Position=0;
            using var sequential=new Sequential(input);
            before=GC.GetAllocatedBytesForCurrentThread();start=Stopwatch.GetTimestamp();
            if(!manager.TryCreateGlyphTypeface(sequential,FontSimulations.None,out match)||!ReferenceEquals(((PlatformTypeface)match).Data.Font,font))
                throw new InvalidOperationException("Sequential font stream failed to reuse the registered face.");
            sequentialMs=Stopwatch.GetElapsedTime(start).TotalMilliseconds;sequentialBytes=GC.GetAllocatedBytesForCurrentThread()-before;
            match.Dispose();
        }
        var result=new{registerMs,registerBytes,retained,checksum,boundsChecksum,warmChecksum,coldBoundsMs,coldBoundsBytes,warmBoundsNs,warmBoundsBytes,sequentialMs,sequentialBytes,
            workingSet=process.WorkingSet64,privateBytes=process.PrivateMemorySize64,
            exportedSha256=Convert.ToHexString(SHA256.HashData(exported))};
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(result));
        GC.KeepAlive(manager);face?.Dispose();
    }
    // The caller drops the input array before measuring the library's retained heap.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static TrueTypeFont ReadStandalone(string path)=>new(File.ReadAllBytes(path));
    private sealed class Sequential(Stream stream):Stream
    {
        public override bool CanRead=>true;
        public override bool CanSeek=>false;
        public override bool CanWrite=>false;
        public override long Length=>throw new NotSupportedException();
        public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
        public override int Read(byte[] buffer,int offset,int count)=>stream.Read(buffer,offset,Math.Min(count,701));
        public override int Read(Span<byte> buffer)=>stream.Read(buffer[..Math.Min(buffer.Length,701)]);
        public override void Flush()=>throw new NotSupportedException();
        public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
        public override void SetLength(long value)=>throw new NotSupportedException();
        public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
    }

    internal static void Installed()
    {
        var installed=SimdSkiaSystemFonts.Discover();
        var manager=new FontManager(installed.Files,installed.DefaultFamily,supportedFacesOnly:true);
        Console.WriteLine($"font-files {installed.Files.Count}");
        foreach(bool mixed in new[]{false,true})
            Measure(mixed?"alternating-style":"same-style",30_000,i=>
            {
                var weight=mixed&&(i&1)==0?FontWeight.Bold:FontWeight.Normal;
                if(!manager.TryMatchCharacter((i&2)==0?'A':'中',FontStyle.Normal,weight,FontStretch.Normal,installed.DefaultFamily,null,out var face))
                    throw new InvalidOperationException("This workload requires Latin and Chinese installed fonts.");
                using(face)return (int)face.Weight+face.FamilyName.Length;
            });
    }

    internal static void Run(string fontPath)
    {
        var manager=new FontManager([fontPath]);
        var family=manager.GetDefaultFontFamilyName();
        Measure("family",100_000,i=>
        {
            if(!manager.TryCreateGlyphTypeface(family,FontStyle.Normal,FontWeight.Normal,FontStretch.Normal,out var face))throw new InvalidOperationException();
            using(face)return (int)face.Weight;
        });
        Measure("fallback",100_000,i=>
        {
            if(!manager.TryMatchCharacter((i&1)==0?'A':'中',FontStyle.Normal,FontWeight.Normal,FontStretch.Normal,
                (i&2)==0?family:null,null,out var face))throw new InvalidOperationException();
            using(face)return (int)face.Weight;
        });
        byte[] bytes=File.ReadAllBytes(fontPath);
        using(var registered=new MemoryStream(bytes))
        {
            if(!manager.TryCreateGlyphTypeface(registered,FontSimulations.None,out var face))throw new InvalidOperationException();
            face.Dispose();
        }
        byte[] different=new byte[bytes.Length+1];bytes.CopyTo(different,0);
        Measure("new-font-stream",12,i=>
        {
            using var input=new MemoryStream(different);
            if(!manager.TryCreateGlyphTypeface(input,FontSimulations.None,out var face))throw new InvalidOperationException();
            using(face)return face.FamilyName.Length;
        });
        var font=new TrueTypeFont(bytes);
        Measure("glyph-bounds",200_000,i=>(int)font.GetGlyphBounds((ushort)(i%font.GlyphCount)).Right);
        var api=new RenderInterface();
        var rect=api.CreateRectangleGeometry(new(0,0,151,79));
        var curve=api.CreateEllipseGeometry(new(0,0,151,79));
        var matrix=Matrix.CreateScale(1.5,1.5)*Matrix.CreateTranslation(12,7);
        Measure("transform",20_000,i=>(int)rect.WithTransform(matrix).Bounds.Right);
        Measure("hit-rectangle",30_000,i=>rect.FillContains(new Point(i%197,i%97))?1:0);
        Measure("hit-ellipse",12_000,i=>curve.FillContains(new Point(i%197,i%97))?1:0);
        using var pixels=new PixelBuffer(1024,400,PixelFormat.Bgra8888,AlphaFormat.Premultiplied);
        using var raster=new RasterCanvas(pixels);
        foreach(bool vertical in new[]{true,false})
        {
            var gradient=new LinearGradient(new(5,9),new(vertical?5:873,371),new(223,238,252,255),new(31,117,69,255));
            var draw=DrawingCommand.FillRectangle(new(0,0,1024,400),Matrix3.Identity,
                new(new(255,255,255,255),CompositeMode.Source,false,gradient));
            Measure(vertical?"vertical-gradient":"diagonal-gradient",240,i=>
            {
                raster.Execute(draw);return pixels.GetRowSpan(i%400)[(i%1024)*4];
            });
            Console.WriteLine($"pixels {Convert.ToHexString(SHA256.HashData(pixels.GetPixelSpan()))}");
        }
    }

    private static void Measure(string name,int count,Func<int,int> operation)
    {
        for(int i=0;i<Math.Min(count,8);i++)operation(i);
        GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();
        long before=GC.GetAllocatedBytesForCurrentThread(),start=Stopwatch.GetTimestamp();
        int checksum=0;
        for(int i=0;i<count;i++)checksum=unchecked(checksum*31+operation(i));
        double elapsed=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        long allocated=GC.GetAllocatedBytesForCurrentThread()-before;
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,$"{name} {count} {elapsed:F6} {allocated} {checksum}"));
    }
}

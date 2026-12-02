using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Platform.Surfaces;
using SimdSkia.Avalonia;

namespace SimdSkia;

internal static class FramebufferMemoryValidation
{
    internal static (long Bytes,bool Collected) WakeAllocation(bool collect)
    {
        var host=new Surface();host.Resize(1000,720);
        using var target=new FramebufferTarget(host);
        var scene=new IRenderTarget.RenderTargetSceneInfo(new(1000,720),1,default);
        using(var seed=target.CreateDrawingContext(scene,out _))seed.Clear(Colors.Navy);
        int beforeIdle=GC.CollectionCount(0);
        Check(SpinWait.SpinUntil(()=>target.HasCompactFrame,TimeSpan.FromSeconds(10)),"Idle allocation probe did not compact.");
        if(collect){GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();}
        long start=GC.GetAllocatedBytesForCurrentThread();
        using(var wake=target.CreateDrawingContext(scene,out var state))
            Check(state.PreviousFrameIsRetained,"Allocation probe lost its retained frame.");
        long bytes=GC.GetAllocatedBytesForCurrentThread()-start;
        Check(host.Pixels.ReadPixel(40,63)==new Rgba32(0,0,128,255),"Restoring a collected frame changed its pixels.");
        return(bytes,GC.CollectionCount(0)!=beforeIdle);
    }
    internal static void Run()
    {
        var random=new Random(1903);
        foreach(var format in new[]{PixelFormat.Bgra8888,PixelFormat.Rgba8888})
        foreach(var alpha in new[]{AlphaFormat.Premultiplied,AlphaFormat.Opaque,AlphaFormat.Straight})
        foreach(int width in new[]{1,31,32,33,129,517})
        {
            using var original=new PixelBuffer(width,127,format,alpha,width*4+8);
            for(int y=0;y<original.Height;y++)
            {
                var row=original.GetRowSpan(y);
                if(y%9==0)random.NextBytes(row);
                else if(y%9<4)original.GetRowSpan(y-1).CopyTo(row);
                else row.Fill((byte)(y/9));
            }
            var compact=RetainedFrame.TryCapture(original)??throw new Exception("Expected a compressible patterned frame.");
            using var restored=new PixelBuffer(width,original.Height,format,alpha,width*4+16);
            compact.Restore(restored);
            for(int y=0;y<original.Height;y++)
                Check(original.GetRowSpan(y)[..(width*4)].SequenceEqual(restored.GetRowSpan(y)[..(width*4)]),"Compaction changed visible pixel bytes.");
        }
        using(var noise=new PixelBuffer(1000,720,PixelFormat.Rgba8888,AlphaFormat.Premultiplied))
        {
            random.NextBytes(noise.GetPixelSpan());
            long before=GC.GetAllocatedBytesForCurrentThread();
            Check(RetainedFrame.TryCapture(noise) is null,"High-entropy frame should keep its original storage.");
            Check(GC.GetAllocatedBytesForCurrentThread()-before<1024,"Rejected compaction allocated a temporary frame.");
        }

        var host=new Surface();
        using var target=new FramebufferTarget(host);
        var scene=new IRenderTarget.RenderTargetSceneInfo(new(517,279),1,default);
        using(var first=target.CreateDrawingContext(scene,out var properties))
        {
            Check(!properties.PreviousFrameIsRetained,"A new framebuffer was reported as retained.");
            first.Clear(Colors.Navy);first.DrawRectangle(Brushes.Orange,null,new Rect(7,3,41,71));
        }
        var expected=host.Pixels.GetPixelSpan().ToArray();
        host.Pixels.GetPixelSpan().Clear();
        Check(SpinWait.SpinUntil(()=>target.HasCompactFrame,TimeSpan.FromSeconds(10)),"Idle software frame did not compact.");
        using(var wake=target.CreateDrawingContext(scene,out var afterIdle))
        {
            Check(afterIdle.PreviousFrameIsRetained,"Waking a target lost its previous frame.");
            wake.DrawRectangle(Brushes.Lime,null,new Rect(0,0,1,1));
        }
        Check(host.Pixels.GetPixelSpan()[4..].SequenceEqual(expected.AsSpan(4))&&host.Pixels.ReadPixel(0,0)==new Rgba32(0,255,0,255),"A partial update after idle changed other pixels.");
        var failed=target.CreateDrawingContext(scene,out _);
        failed.PushClip(new Rect(0,0,12,12));failed.Clear(Colors.Red);
        bool rejected=false;
        try{failed.Dispose();}catch(InvalidOperationException){rejected=true;}
        Check(rejected&&host.Pixels.GetPixelSpan()[4..].SequenceEqual(expected.AsSpan(4)),"A failed frame changed the published surface.");
        using(var retry=target.CreateDrawingContext(scene,out var afterFailure))
        {
            Check(!afterFailure.PreviousFrameIsRetained,"An incomplete draw was reused as a successful frame.");
            retry.Clear(Colors.Black);
        }
        host.Resize(279,517);
        using(var resized=target.CreateDrawingContext(scene,out var afterResize))
            Check(!afterResize.PreviousFrameIsRetained,"Resize reused an incompatible framebuffer.");
        // Let an idle deadline expire while a different target still owns a
        // drawing context. That target must remain writable until it publishes.
        var resizeHost=new Surface();using var idleResize=new FramebufferTarget(resizeHost);
        var busyHost=new Surface();using var busyTarget=new FramebufferTarget(busyHost);
        using(var busySeed=busyTarget.CreateDrawingContext(scene,out _))busySeed.Clear(Colors.Blue);
        using(var busy=busyTarget.CreateDrawingContext(scene,out _))
        {
            using(var seed=idleResize.CreateDrawingContext(scene,out _))seed.Clear(Colors.Magenta);
            Check(SpinWait.SpinUntil(()=>idleResize.HasCompactFrame,TimeSpan.FromSeconds(10)),"Resize fixture did not compact.");
            Check(!busyTarget.HasCompactFrame,"An active framebuffer was compacted.");
            busy.DrawRectangle(Brushes.Red,null,new Rect(0,0,1,1));
        }
        Check(busyHost.Pixels.ReadPixel(0,0)==new Rgba32(255,0,0,255),"A long-lived context lost its update.");
        resizeHost.Resize(279,517);
        using(var changed=idleResize.CreateDrawingContext(scene,out var coldResize))
            Check(!coldResize.PreviousFrameIsRetained,"Resize after compaction reused old pixels.");
        var warmAllocation=WakeAllocation(false);var coldAllocation=WakeAllocation(true);
        Check(warmAllocation.Collected||warmAllocation.Bytes<256*1024,"Waking before GC allocated another full frame.");
        Check(coldAllocation.Collected&&coldAllocation.Bytes>=2880000,"A real GC must be able to reclaim the raw frame.");
        Console.WriteLine("PASS idle framebuffer, partial redraw, failure, resize and lossless pixel storage");
    }

    private static void Check(bool value,string message)
    {if(!value)throw new InvalidOperationException(message);}

    private sealed class Surface:IFramebufferRenderTarget
    {
        internal PixelBuffer Pixels=new(517,279,PixelFormat.Bgra8888,AlphaFormat.Premultiplied);
        internal void Resize(int width,int height){Pixels.Dispose();Pixels=new(width,height,PixelFormat.Bgra8888,AlphaFormat.Premultiplied);}
        public ILockedFramebuffer Lock(IRenderTarget.RenderTargetSceneInfo info,out FramebufferLockProperties properties)
        {properties=default;return new Bitmap.Locked(Pixels,new(96,96),()=>{});}
        public void Dispose()=>Pixels.Dispose();
    }
}

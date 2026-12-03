using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SimdSkia.Cpu;
namespace SimdSkia.Gpu.Direct2D;

/// <summary>Hardware Direct2D canvas. Flush reads completed pixels; Present uses a native DXGI swapchain.</summary>
[SupportedOSPlatform("windows")]
public sealed partial class Direct2DCanvas : ICanvasBackend
{
    private readonly int owner=Environment.CurrentManagedThreadId;
    private readonly PixelBuffer pixels;
    private readonly SimdSkia.Cpu.GlyphMaskCommands glyphMasks=new();
    private nint device,immediate,texture,staging,factory,drawingDevice,context,target,swapChain,completion;
    private nint completionContext;
    private nint presentationBuffer;
    private EventWaitHandle? completionEvent;
    private sealed class PendingFrame : IDisposable
    {
        internal readonly EventWaitHandle Event=new(false,EventResetMode.AutoReset);
        internal nint Query;
        internal bool Pending;
        internal readonly List<nint> Resources=[];
        public void Dispose(){foreach(nint item in Resources){nint value=item;D2DNative.Release(ref value);}Resources.Clear();D2DNative.Release(ref Query);Event.Dispose();}
    }
    private PendingFrame[] pendingFrames=[];
    private int nextFrame;
    private bool validateCompletionEvent;
    private bool legacyCompletionPolling;
    // Opt-in power/CPU tradeoff for offscreen capture. Map is faster on some
    // drivers, while completion events consume less CPU during long readbacks.
    private readonly bool blockingReadback=AppContext.TryGetSwitch("SimdSkia.Direct2D.BlockingReadback",out bool blocking)&&blocking;
    private bool drawing,disposed,faulted;
    private readonly bool sharesImmediateContext;
    private bool shadowStale;
    private readonly bool cacheDrawingState=!(AppContext.TryGetSwitch("SimdSkia.Direct2D.DisableStateCache",out bool disableStateCache)&&disableStateCache);
    private Matrix3 currentTransform;
    private bool transformKnown,antialiasKnown,currentAntialias;
    private int currentBlend=-1;
    private RectF? currentClip;
    public long NativeStateChanges{get;private set;}
    private const long PathCacheBudget = 1024 * 1024;
    private readonly record struct CachedPath((PathGeometry Geometry, float Tolerance) Key, nint Native, long Bytes);
    private readonly Dictionary<(PathGeometry Geometry, float Tolerance), LinkedListNode<CachedPath>> paths = [];
    private readonly LinkedList<CachedPath> pathOrder = [];
    private long pathBytes;
    private readonly Dictionary<Rgba32,nint> solids=[];
    private readonly Dictionary<(IColorShader Shader,byte Opacity),nint> gradients=[];
    private nint tileBrush;
    public const int MaximumCachedGradientBrushes=64;
    public int CachedGradientBrushes=>gradients.Count;
    private readonly Dictionary<object,(nint Bitmap,nint Brush,long Bytes)> clips=[];
    private long clipBytes;
    private bool useBgraCoverage;
    private const int LargeImageReuseThreshold = 128 * 1024;
    private const int RecentDisposedImagesPerSize = 4;
    private sealed class CachedImage(nint bitmap, byte[] snapshot, int hash, long used)
    {
        internal nint Bitmap = bitmap;
        internal byte[] Snapshot = snapshot;
        internal long Version;
        internal int Hash = hash;
        internal long Used = used;
    }
    private readonly Dictionary<PixelBuffer,CachedImage> images=[];
    private long imageBytes;
    private long imageClock;
    private long submittedImageClock;
    private long resourceLimit=64*1024*1024,lastActivity;
    private bool cachePathMasks=true;
    private readonly List<nint> transient=[];
    public string DeviceName{get;private set;}="";
    public int CompletedBatches{get;private set;}
    public long UploadedTextures{get;private set;}
    public long TextureCacheHits{get;private set;}
    public double LastCompletionMilliseconds{get;private set;}
    public bool IsFaulted=>faulted;
    public bool UsesBlockingCompletion=>completionContext!=0;
    public long BlockingCompletionWaits{get;private set;}
    public long CompletionPolls{get;private set;}
    public long CompletionChecks{get;private set;}
    public bool UsesFlipPresentation{get;private set;}
    public long SubmittedFrames{get;private set;}
    public long CompletedFrames{get;private set;}
    public int PendingFrames=>pendingFrames.Count(frame=>frame.Pending);
    public double CompletionWaitMilliseconds{get;private set;}
    public long OccludedPresents{get;private set;}
    internal uint NativeDeviceCreationFlags{get{Check();return D2DNative.DeviceCreationFlags(device);}}
    public Direct2DCanvas(PixelBuffer pixels,nint windowHandle=0):this(pixels,windowHandle,0,null) { }
    internal static Direct2DCanvas FromBorrowedDevice(PixelBuffer pixels,nint device)=>new(pixels,0,device,null);
    internal Direct2DCanvas(PixelBuffer pixels,nint windowHandle,Direct2DRenderDevice? shared):this(pixels,windowHandle,0,shared) { }
    private Direct2DCanvas(PixelBuffer pixels,nint windowHandle,nint borrowedDevice,Direct2DRenderDevice? shared)
    {
        if(!OperatingSystem.IsWindows())throw new PlatformNotSupportedException("Direct2D requires Windows.");
        D2DNative.ValidateAbi();ArgumentNullException.ThrowIfNull(pixels);pixels.ThrowIfDisposed();
        if(pixels.Format==PixelFormat.Alpha8||pixels.Alpha==AlphaFormat.Straight)throw new NotSupportedException("Direct2D targets require premultiplied alpha.");
        if(pixels.Width>16384||pixels.Height>16384||pixels.ByteCount>128*1024*1024)throw new NotSupportedException("Direct2D target exceeds 16384 pixels / 128 MiB.");
        sharesImmediateContext=shared is not null;
        this.pixels=pixels.Share();nint dxgi=0,adapter=0,surface=0,dxgiFactory=0;
        try
        {
            device=shared?.Acquire()??(borrowedDevice==0?D2DNative.CreateDevice():D2DNative.Retain(borrowedDevice));immediate=D2DNative.Immediate(device);dxgi=D2DNative.Query(device,D2DNative.DxgiDevice);adapter=D2DNative.Adapter(dxgi);DeviceName=D2DNative.AdapterName(adapter);
            factory=D2DNative.CreateFactory();drawingDevice=D2DNative.DrawingDevice(factory,dxgi);context=D2DNative.DrawingContext(drawingDevice);
            if(windowHandle==0)texture=D2DNative.Texture(device,pixels.Width,pixels.Height,false);
            else
            {
                dxgiFactory=D2DNative.Parent(adapter,D2DNative.DxgiFactory2);
                UsesFlipPresentation=!(AppContext.TryGetSwitch("SimdSkia.Direct2D.LegacySwapchain",out bool blt)&&blt);
                swapChain=D2DNative.Swapchain(dxgiFactory,device,windowHandle,pixels.Width,pixels.Height,UsesFlipPresentation);
                if(UsesFlipPresentation)
                {
                    // Keep a persistent render texture, independent of rotating
                    // flip buffers. Partial redraws still retain the last frame.
                    presentationBuffer=D2DNative.Backbuffer(swapChain);texture=D2DNative.Texture(device,pixels.Width,pixels.Height,false);
                }
                else texture=D2DNative.Backbuffer(swapChain);
            }
            legacyCompletionPolling=AppContext.TryGetSwitch("SimdSkia.Direct2D.LegacyCompletionPolling",out bool legacy)&&legacy;
            if(!legacyCompletionPolling&&(windowHandle!=0||blockingReadback))
                completionContext=D2DNative.TryQuery(immediate,new Guid("b4e3c01d-e79e-4637-91b2-510e9f4c9b8f"));
            if(completionContext!=0)
            {
                completionEvent=new(false,EventResetMode.AutoReset);
                validateCompletionEvent=AppContext.TryGetSwitch("SimdSkia.Direct2D.ValidateCompletionEvent",out bool verify)&&verify;
                if(validateCompletionEvent)completion=D2DNative.QueryEvent(device);
                for(int i=0;windowHandle!=0&&i<2;i++)
                {
                    var frame=new PendingFrame();pendingFrames=[..pendingFrames,frame];
                    if(validateCompletionEvent)frame.Query=D2DNative.QueryEvent(device);
                }
            }
            else if(windowHandle!=0)completion=D2DNative.QueryEvent(device);
            if(windowHandle==0)staging=D2DNative.Texture(device,pixels.Width,pixels.Height,true);
            surface=D2DNative.Query(texture,D2DNative.DxgiSurface);target=D2DNative.Target(context,surface);D2DNative.SetTarget(context,target);
            if (pixels.HasDeferredStorage)
            {
                D2DNative.Begin(context);
                D2DNative.Clear(context, default);
                D2DNative.End(context);
            }
            else Upload();
        }
        catch{DisposeResources();throw;}
        finally{D2DNative.Release(ref surface);D2DNative.Release(ref dxgiFactory);D2DNative.Release(ref adapter);D2DNative.Release(ref dxgi);}
    }
    private void Check(){ObjectDisposedException.ThrowIf(disposed,this);if(Environment.CurrentManagedThreadId!=owner)throw new InvalidOperationException("Direct2D operations require their creating thread.");if(faulted)throw new InvalidOperationException("Direct2D resources are invalid after a GPU error; recreate the canvas.");pixels.ThrowIfDisposed();}
    public void Upload(){Check();if(drawing)throw new InvalidOperationException("Flush pending draws before uploading CPU pixels.");using var converted=pixels.Format==PixelFormat.Bgra8888?null:ConvertBgra(pixels);var source=converted??pixels;using var pin=source.Pin();D2DNative.Upload(immediate,texture,pin.Address,source.RowBytes);shadowStale=false;}
    private static PixelBuffer ConvertBgra(PixelBuffer source)
    {
        var result = PixelBuffer.RentForOverwrite(source.Width, source.Height, PixelFormat.Bgra8888);
        try
        {
            PixelTransferKernel.CopyToPremultiplied(source, result.GetPixelSpan(), result.Format);
            return result;
        }
        catch { result.Dispose(); throw; }
    }
    internal static bool TryResolveTile(in DrawingCommand command,out PixelBuffer? image,out ComputeTilePlacement placement)
    {
        image=null;placement=default;
        if(command.ShaderTransform is {} brush&&brush!=command.Transform)return false;
        return ComputeTilePlacement.TryResolve(command,out image,out placement)&&image?.Format!=PixelFormat.Alpha8&&
            (placement.Mode!=ComputeTileMode.None||command.Paint.Composite==CompositeMode.SourceOver);
    }
    public void Execute(in DrawingCommand command)
    {
        if(command.TextPixelGeometry is 1 or 2&&pixels.Format==PixelFormat.Bgra8888)throw new NotSupportedException("LCD glyph composition on this GPU pipeline requires explicit raster fallback.");
        if(command.Image?.Format==PixelFormat.Alpha8)throw new NotSupportedException("Direct2D alpha-only image tinting is not implemented.");
        if(command.FixedTriangleEdges)throw new NotSupportedException("Fixed mesh coverage currently requires the CPU backend.");
        if(command.LatticeRectangleEdges)throw new NotSupportedException("Lattice cell edge rounding currently requires the CPU backend.");
        if(command.Paint.MaskFilter is not null){Check();throw new NotSupportedException("Mask filters require explicit CPU fallback on this Direct2D pipeline.");}
        if(command.Paint.ImageFilter is not null){Check();throw new NotSupportedException("Image filters require explicit CPU fallback on this Direct2D pipeline.");}
        Check();lastActivity=Stopwatch.GetTimestamp();if(command.Paint.Blender is not null||command.Paint.FloatingColor is not null||command.Paint.Dither)throw new NotSupportedException("Custom blender/float-paint/dither stages require explicit raster fallback on this Direct2D pipeline.");if(command.Paint.ColorFilter is not null)throw new NotSupportedException("Color filters require explicit CPU fallback on this GPU pipeline.");if(command.Paint.Composite is not (CompositeMode.SourceOver or CompositeMode.Source or CompositeMode.Clear))throw new NotSupportedException("This Direct2D pipeline requires explicit fallback for the requested blend mode.");if(!Enum.IsDefined(command.Kind)||!Enum.IsDefined(command.Paint.Composite)||!Enum.IsDefined(command.Sampling))throw new NotSupportedException("Unknown Direct2D command/blend/sampling.");
        if(!command.Transform.IsFinite||!command.Transform.IsAffine||!command.Rectangle.IsFinite||command.Clip is {IsFinite:false})throw new ArgumentException("Finite affine coordinates required.");
        if(!float.IsFinite(command.CurveTolerance)||command.CurveTolerance<=0)throw new ArgumentOutOfRangeException(nameof(command));
        LinearGradientDescription? gradient=null;
        var radial=(command.Paint.Shader as INativeRadialGradient)?.Direct2DGradient;
        bool hasTile=TryResolveTile(command,out var tileImage,out var tile);
        if(!hasTile&&radial is null&&command.Paint.Shader is not null and not LinearGradient&&!command.Paint.Shader.TryGetLinearGradient(out gradient))
            throw new NotSupportedException("This brush requires explicit CPU fallback on Direct2D.");
        if(gradient is not null&&gradient.SampleTransform!=Matrix3.Identity)throw new NotSupportedException("Exact transformed gradient sampling requires explicit CPU fallback; native Direct2D gradient filtering differs from the scalar contract.");
        if(command.CoverageClip is not null&&command.Paint.Composite!=CompositeMode.SourceOver)throw new NotSupportedException("Coverage clipping with Source/Clear requires explicit CPU fallback.");
        if(command.CoverageClip is {Width:0} or {Height:0})return;
        if(command.Kind==CommandKind.DrawImage&&(command.Sampling==ImageSampling.Mitchell||command.NearestLowerBoundary&&!SafeNearestCoordinates(command)))throw new NotSupportedException("Exact Mitchell/lower-boundary sampling requires explicit CPU fallback.");
        if(command.Paint.Shader is not null&&command.ShaderTransform is {} shaderTransform&&shaderTransform!=command.Transform)throw new NotSupportedException("Independent brush transforms require explicit CPU fallback.");
        if(command.Kind==CommandKind.DrawGlyphRun)
        {
            if(command.Paint.Composite!=CompositeMode.SourceOver)throw new NotSupportedException("Direct2D glyph-mask Source/Clear require explicit CPU fallback.");
            foreach(var glyph in glyphMasks.Resolve(command))
                Execute(command with{Kind=CommandKind.FillRectangle,Rectangle=glyph.Bounds,Transform=Matrix3.Identity,ShaderTransform=command.ShaderTransform??command.Transform,GlyphRun=null,CoverageClip=glyph,Paint=command.Paint with{Antialias=false}});
            return;
        }
        if(command.Kind==CommandKind.FillPath&&command.Path is null)throw new ArgumentException("Path required.");
        if(command.Path?.FillRule is FillRule.InverseEvenOdd or FillRule.InverseWinding)throw new NotSupportedException("Inverse fill requires explicit CPU fallback.");
        if(command.Kind==CommandKind.DrawImage){var image=command.Image??throw new ArgumentException("Image required.");image.ThrowIfDisposed();var src=command.ImageSource??new RectF(0,0,image.Width,image.Height);if(!src.IsFinite||src.IsEmpty||src.Left<0||src.Top<0||src.Right>image.Width||src.Bottom>image.Height)throw new ArgumentOutOfRangeException(nameof(command.ImageSource));}
        if(!drawing){D2DNative.Begin(context);drawing=true;}shadowStale=true;SetClip(command.Clip);
        // PushLayer captures compositing state. A preceding Clear/Src leaves
        // primitive COPY active, which would erase the parent's transparent mask pixels.
        SetBlend(command.Paint.Composite);
        bool coverage=command.CoverageClip is not null;
        if(coverage){SetTransform(Matrix3.Identity);var mask=command.CoverageClip!;D2DNative.PushCoverage(context,mask.Bounds,CoverageBrush(mask));currentBlend=-1;}
        try
        {
            SetBlend(command.Paint.Composite);SetAntialias(command.Paint.Antialias);SetTransform(command.Transform);
            if(command.Kind==CommandKind.Clear){D2DNative.Clear(context,command.Paint.Color);return;}
            if(command.Kind==CommandKind.DrawImage){nint bitmap=CachedBitmap(command.Image!,command.ImageIsImmutable,command.ImageContentVersion);D2DNative.DrawBitmap(context,bitmap,command.Rectangle,command.ImageSource??new(0,0,command.Image!.Width,command.Image.Height),command.Paint.Color.A,command.Sampling);return;}
            if(hasTile&&command.Paint.Composite!=CompositeMode.Clear)
            {
                DrawTile(command,tileImage!,tile);
                return;
            }
            nint brush=command.Paint.Shader is {} shader&&command.Paint.Composite!=CompositeMode.Clear?Gradient(shader,gradient,radial,command.Paint.Color.A):Solid(command.Paint.Composite==CompositeMode.Clear?default:command.Paint.Color);
            Fill(command,brush);
        }
        catch{faulted=true;throw;}
        finally{if(coverage){D2DNative.PopLayer(context);currentBlend=-1;transformKnown=false;antialiasKnown=false;}}
    }
    private void Fill(in DrawingCommand command,nint brush)
    {
        if(command.Kind==CommandKind.FillRectangle)D2DNative.FillRect(context,command.Rectangle,brush);
        else D2DNative.FillPath(context,GetPath(command.Path!,command.Transform,command.CurveTolerance),brush);
    }
    private void DrawTile(in DrawingCommand command,PixelBuffer image,ComputeTilePlacement tile)
    {
        image.ThrowIfDisposed();
        nint bitmap=CachedBitmap(image,immutable:true,version:1);
        float left=-(tile.X+command.Transform.M02),top=-(tile.Y+command.Transform.M12);
        D2DNative.BindTileBrush(context,ref tileBrush,bitmap,tile.Mode,left,top,command.Paint.Color.A);
        // Direct2D clamp repeats edge texels. For a non-repeating SourceOver
        // brush, limit the draw to the tile's pixel-aligned footprint instead.
        bool clip=tile.Mode==ComputeTileMode.None;
        if(clip)D2DNative.PushClip(context,new(left,top,left+image.Width,top+image.Height));
        try { Fill(command,tileBrush); }
        finally { if(clip)D2DNative.PopClip(context); }
    }
    private void SetTransform(Matrix3 value)
    {if(cacheDrawingState&&transformKnown&&currentTransform==value)return;D2DNative.Transform(context,value);currentTransform=value;transformKnown=true;NativeStateChanges++;}
    private void SetBlend(CompositeMode value)
    {int native=value==CompositeMode.SourceOver?0:1;if(cacheDrawingState&&currentBlend==native)return;D2DNative.Blend(context,value);currentBlend=native;NativeStateChanges++;}
    private void SetAntialias(bool value)
    {if(cacheDrawingState&&antialiasKnown&&currentAntialias==value)return;D2DNative.Antialias(context,value);currentAntialias=value;antialiasKnown=true;NativeStateChanges++;}
    private void SetClip(RectF? value)
    {
        if(cacheDrawingState&&currentClip==value)return;
        SetTransform(Matrix3.Identity);
        if(currentClip.HasValue){D2DNative.PopClip(context);NativeStateChanges++;}
        if(value is {} rect){D2DNative.PushClip(context,rect);NativeStateChanges++;}
        currentClip=value;
    }
    private nint Solid(Rgba32 color)
    {if(solids.TryGetValue(color,out nint brush))return brush;brush=D2DNative.Solid(context,color);if(solids.Count>=256){foreach(nint value in solids.Values){nint old=value;D2DNative.Release(ref old);}solids.Clear();}solids.Add(color,brush);return brush;}
    private nint Gradient(IColorShader shader,LinearGradientDescription? description,RadialGradientDescription? radial,byte opacity)
    {
        var key=(shader,opacity);if(gradients.TryGetValue(key,out nint brush))return brush;
        brush=radial is not null?D2DNative.RadialGradient(context,radial,opacity):
            description is null?D2DNative.Gradient(context,(LinearGradient)shader,opacity):D2DNative.Gradient(context,description,opacity);
        try
        {
            if(gradients.Count>=MaximumCachedGradientBrushes)
            {foreach(nint value in gradients.Values){nint old=value;D2DNative.Release(ref old);}gradients.Clear();}
            gradients.Add(key,brush);return brush;
        }
        catch{D2DNative.Release(ref brush);throw;}
    }
    private unsafe nint CoverageBrush(CoverageClip mask)
    {
        var key = mask.CacheIdentity;
        if(clips.TryGetValue(key,out var found))return found.Brush;
        long size = (long)mask.Width * mask.Height;
        if (size > 16 * 1024 * 1024) throw new NotSupportedException("A Direct2D coverage texture exceeds 16 million pixels.");
        nint bitmap = 0, brush = 0;
        if (!useBgraCoverage)
        {
            bitmap = D2DNative.TryAlphaBitmap(context, mask);
            useBgraCoverage = bitmap == 0;
        }
        if (bitmap == 0)
        {
            using var pixels = PixelBuffer.Rent(mask.Width, mask.Height);
            for (int y = 0; y < mask.Height; y++)
            {
                var row = MemoryMarshal.Cast<byte, uint>(pixels.GetRowSpan(y));
                var values = mask.GetRow(mask.Top + y);
                for (int x = 0; x < mask.Width; x++)
                    row[x] = 0x01010101u * values[x];
            }
            bitmap = UploadBitmap(pixels);
        }
        // Keep room for device bitmap alignment and brush storage.
        long bytes = size * (useBgraCoverage ? 5 : 2);
        try
        {
            brush=D2DNative.OpacityBrush(context,bitmap,mask.Left,mask.Top);
            if(!cachePathMasks||bytes>resourceLimit){transient.Add(bitmap);transient.Add(brush);return brush;}
            if(imageBytes+clipBytes+bytes>resourceLimit)PurgeCachePayloads();
            if(clips.Count>=128||clipBytes+bytes>64*1024*1024){foreach(var old in clips.Values){nint b=old.Brush,t=old.Bitmap;D2DNative.Release(ref b);D2DNative.Release(ref t);}clips.Clear();clipBytes=0;}
            clips.Add(key,(bitmap,brush,bytes));clipBytes+=bytes;return brush;
        }
        catch{D2DNative.Release(ref brush);D2DNative.Release(ref bitmap);throw;}
    }
    private nint UploadBitmap(PixelBuffer source, nint bitmap = 0)
    {
        using var converted = source.Format == PixelFormat.Bgra8888 && source.Alpha == AlphaFormat.Premultiplied
            ? null : ConvertBgra(source);
        var input = converted ?? source;
        using var pin = input.Pin();
        if (bitmap == 0)
            return D2DNative.Bitmap(context, source.Width, source.Height, pin.Address, input.RowBytes);
        D2DNative.UpdateBitmap(bitmap, pin.Address, input.RowBytes);
        return bitmap;
    }

    private void RemoveImage(PixelBuffer key, CachedImage entry)
    {
        images.Remove(key);
        D2DNative.Release(ref entry.Bitmap);
        imageBytes -= key.ByteCount;
    }

    private nint CachedBitmap(PixelBuffer source,bool immutable,long version)
    {
        if (source.ByteCount > resourceLimit)
        {
            nint temporary = UploadBitmap(source);
            try { transient.Add(temporary); }
            catch { D2DNative.Release(ref temporary); throw; }
            UploadedTextures++;
            return temporary;
        }

        if (source.ByteCount > 64 * 1024 * 1024)
            throw new NotSupportedException("A Direct2D source texture exceeds the 64 MiB cache budget.");
        images.TryGetValue(source, out var previous);
        // A producer-owned revision also identifies an unchanged small icon.
        // Untracked buffers still need the exact-content cache below.
        if (version > 0 || (version < 0 && source.ByteCount >= LargeImageReuseThreshold))
            return VersionedBitmap(source, previous, version);
        var bytes = source.GetPixelSpan();
        if (previous is { Version: not 0 })
        {
            RemoveImage(source, previous);
            previous = null;
        }
        if (previous is not null && (immutable || bytes.SequenceEqual(previous.Snapshot)))
        {
            previous.Used = ++imageClock;
            TextureCacheHits++;
            return previous.Bitmap;
        }
        // Different wrappers (ROI crops and CPU layers) often contain the same
        // pixels. Hash only narrows the search; exact bytes/metadata decide reuse.
        var hash = new HashCode();
        hash.AddBytes(bytes);
        int fingerprint = hash.ToHashCode();
        PixelBuffer? reusableKey = previous is null ? null : source;
        CachedImage? reusable = previous;
        int disposedOfSameSize = 0;
        PixelBuffer? matchingKey = null;
        CachedImage? matching = null;
        foreach (var (key, entry) in images)
        {
            if (ReferenceEquals(key, source) || key.Width != source.Width || key.Height != source.Height ||
                entry.Snapshot.Length != bytes.Length)
                continue;

            if (entry.Hash == fingerprint && key.RowBytes == source.RowBytes && key.Format == source.Format &&
                key.Alpha == source.Alpha && bytes.SequenceEqual(entry.Snapshot))
            {
                matchingKey = key;
                matching = entry;
                break;
            }

            if (previous is null && bytes.Length >= LargeImageReuseThreshold && key.IsDisposed)
            {
                disposedOfSameSize++;
                if (reusable is null || entry.Used < reusable.Used)
                {
                    reusableKey = key;
                    reusable = entry;
                }
            }
        }

        if (matching is not null)
        {
            if (previous is not null) RemoveImage(source, previous);
            images.Remove(matchingKey!);
            images.Add(source, matching);
            matching.Used = ++imageClock;
            TextureCacheHits++;
            return matching.Bitmap;
        }

        // Keep recent contents for repeated disposable wrappers while bounding
        // the large snapshots retained by a stream of unique frames.
        bool wouldEvict = images.Count >= 256 || imageBytes + clipBytes + bytes.Length > resourceLimit ||
            imageBytes + bytes.Length > 64 * 1024 * 1024;
        if (reusable is not null && (previous is not null || disposedOfSameSize >= RecentDisposedImagesPerSize || wouldEvict))
        {
            UpdateCachedBitmap(source, reusable);
            bytes.CopyTo(reusable.Snapshot);
            reusable.Hash = fingerprint;
            if (!ReferenceEquals(reusableKey, source))
            {
                images.Remove(reusableKey!);
                images.Add(source, reusable);
            }
            return reusable.Bitmap;
        }

        return AddCachedBitmap(source, bytes.ToArray(), fingerprint, 0);
    }

    private nint VersionedBitmap(PixelBuffer source, CachedImage? entry, long version)
    {
        if (entry is not null && version > 0 && entry.Version == version)
        {
            entry.Used = ++imageClock;
            TextureCacheHits++;
            return entry.Bitmap;
        }
        if (entry is null)
        {
            // A stream may replace and dispose its WriteableBitmap each frame.
            // Its native slot can serve the next image with the same layout.
            foreach (var (key, cached) in images)
                if (cached.Version != 0 && key.IsDisposed && key.Width == source.Width &&
                    key.Height == source.Height && key.ByteCount == source.ByteCount)
                {
                    UpdateCachedBitmap(source, cached);
                    images.Remove(key);
                    images.Add(source, cached);
                    cached.Version = version;
                    return cached.Bitmap;
                }
            return AddCachedBitmap(source, [], 0, version);
        }
        UpdateCachedBitmap(source, entry);
        entry.Snapshot = [];
        entry.Version = version;
        return entry.Bitmap;
    }

    private void UpdateCachedBitmap(PixelBuffer source, CachedImage entry)
    {
        // Keep already queued draws on their previous native pixels.
        if (entry.Used <= submittedImageClock)
            UploadBitmap(source, entry.Bitmap);
        else
        {
            nint updated = UploadBitmap(source);
            D2DNative.Release(ref entry.Bitmap);
            entry.Bitmap = updated;
        }
        entry.Used = ++imageClock;
        UploadedTextures++;
    }

    private nint AddCachedBitmap(PixelBuffer source, byte[] snapshot, int fingerprint, long version)
    {
        int length = source.ByteCount;
        nint bitmap = UploadBitmap(source);
        try
        {
            if (imageBytes + clipBytes + length > resourceLimit)
                PurgeCachePayloads();
            while (images.Count > 0 && (images.Count >= 256 || imageBytes + length > 64 * 1024 * 1024))
            {
                var victim = images.MinBy(pair => pair.Value.Used);
                RemoveImage(victim.Key, victim.Value);
            }
            images.Add(source, new(bitmap, snapshot, fingerprint, ++imageClock) { Version = version });
            imageBytes += length;
            UploadedTextures++;
            return bitmap;
        }
        catch { D2DNative.Release(ref bitmap); throw; }
    }
    private nint GetPath(PathGeometry path,Matrix3 transform,float requestedTolerance)
    {
        float tolerance=0;
        if(path.HasConics)
        {
            double scale=Math.Sqrt((double)transform.M00*transform.M00+(double)transform.M01*transform.M01+(double)transform.M10*transform.M10+(double)transform.M11*transform.M11);
            tolerance=(float)(requestedTolerance/Math.Max(1,scale));
            if(tolerance==0)throw new NotSupportedException("Conic transform exceeds the subdivision precision budget.");
        }
        var key=(path,tolerance);
        if (paths.TryGetValue(key, out var cached))
        {
            pathOrder.Remove(cached);
            pathOrder.AddLast(cached);
            return cached.Value.Native;
        }
        nint result=D2DNative.Path(factory),sink=0;
        try
        {
            sink=D2DNative.Open(result);D2DNative.FillRule(sink,path.FillRule==FillRule.Winding);bool open=false;
            long nativeSegments = path.SegmentCount;
            if (!path.RectangleContours.IsEmpty)
            {
                foreach (var box in path.RectangleContours) D2DNative.RectangleFigure(sink,box);
            }
            else if(path.HasConics)
            {
                nativeSegments = 0;
                foreach(var contour in path.Flatten(Matrix3.Identity,tolerance))
                {
                    if(contour.Length==0)continue;D2DNative.BeginFigure(sink,contour[0]);
                    for(int i=1;i<contour.Length;i++)D2DNative.Line(sink,contour[i]);
                    D2DNative.EndFigure(sink,contour.Length>1&&contour[0]==contour[^1]);
                    nativeSegments += contour.Length + 1L;
                }
            }
            else foreach(var s in path.Segments)
            {
                if(s.Verb==PathVerb.Move){if(open)D2DNative.EndFigure(sink,false);D2DNative.BeginFigure(sink,s.A);open=true;}
                else if(s.Verb==PathVerb.Close){if(open)D2DNative.EndFigure(sink,true);open=false;}
                else{if(!open){D2DNative.BeginFigure(sink,default);open=true;}if(s.Verb==PathVerb.Line)D2DNative.Line(sink,s.A);else if(s.Verb is PathVerb.Quadratic or PathVerb.Cubic)D2DNative.Bezier(sink,s);else throw new NotSupportedException("Unknown path verb.");}
            }
            if(open)D2DNative.EndFigure(sink,false);
            D2DNative.Close(sink);
            // Track the managed source and the size of the geometry submitted to D2D.
            long bytes = 192 + (path.SegmentCount + nativeSegments) * 32;
            if (bytes > PathCacheBudget / 2)
                transient.Add(result);
            else
            {
                while (paths.Count >= 256 || pathBytes + bytes > PathCacheBudget)
                {
                    var oldest = pathOrder.First!;
                    transient.Add(oldest.Value.Native);
                    paths.Remove(oldest.Value.Key);
                    pathOrder.RemoveFirst();
                    pathBytes -= oldest.Value.Bytes;
                }
                var entry = new LinkedListNode<CachedPath>(new(key, result, bytes));
                paths.Add(key, entry);
                pathOrder.AddLast(entry);
                pathBytes += bytes;
            }
            return result;
        }
        catch{D2DNative.Release(ref result);throw;}
        finally{D2DNative.Release(ref sink);}
    }
    public void Flush()=>Finish(true,false);
    public void Present(bool capturePixels=false){if(swapChain==0)throw new InvalidOperationException("No native swapchain.");Finish(capturePixels,true);}
    /// <summary>Queues native presentation with at most two GPU frames in flight.
    /// Flush, Present and WaitForIdle still wait for actual completion.</summary>
    internal void QueuePresent(){if(swapChain==0)throw new InvalidOperationException("No native swapchain.");Finish(false,true,true);}
    internal void WaitForIdle(){Check();foreach(var frame in pendingFrames)Retire(frame,true);}
    private bool Retire(PendingFrame frame,bool wait)
    {
        if(!frame.Pending)return true;
        long start=Stopwatch.GetTimestamp();bool ready=frame.Event.WaitOne(0);
        if(!ready&&wait)
        {
            BlockingCompletionWaits++;
            while(!(ready=frame.Event.WaitOne(100)))
            {
                D2DNative.Check(D2DNative.DeviceRemovedReason(device));
                if(Stopwatch.GetElapsedTime(start).TotalSeconds>10)throw new TimeoutException("Direct2D completion timed out.");
            }
            CompletionWaitMilliseconds+=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        if(!ready)return false;
        if(validateCompletionEvent)
        {
            int result=D2DNative.EventReady(immediate,frame.Query);D2DNative.Check(result);
            if(result!=0)throw new InvalidOperationException("The GPU completion event preceded its independent query.");
            CompletionChecks++;
        }
        foreach(nint item in frame.Resources){nint value=item;D2DNative.Release(ref value);}frame.Resources.Clear();frame.Pending=false;
        CompletedFrames++;CompletedBatches++;return true;
    }
    private void WaitForSubmittedWork()
    {
        if(validateCompletionEvent)D2DNative.EndEvent(immediate,completion);
        D2DNative.FlushWithEvent(completionContext,completionEvent!.SafeWaitHandle.DangerousGetHandle());
        BlockingCompletionWaits++;long start=Stopwatch.GetTimestamp();
        while(!completionEvent.WaitOne(100))
        {
            D2DNative.Check(D2DNative.DeviceRemovedReason(device));
            if(Stopwatch.GetElapsedTime(start).TotalSeconds>10)throw new TimeoutException("Direct2D completion timed out.");
        }
        CompletionWaitMilliseconds+=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if(validateCompletionEvent)
        {
            int result=D2DNative.EventReady(immediate,completion);D2DNative.Check(result);
            if(result!=0)throw new InvalidOperationException("The GPU completion event preceded its independent query.");
            CompletionChecks++;
        }
    }
    private unsafe void Finish(bool readback,bool present,bool queued=false)
    {
        Check();if(!drawing&&!present&&!(readback&&shadowStale)){WaitForIdle();return;}long start=Stopwatch.GetTimestamp();
        try
        {
            if(readback||!queued)WaitForIdle();
            else foreach(var frame in pendingFrames)Retire(frame,false);
            if(drawing){SetClip(null);D2DNative.End(context);drawing=false;submittedImageClock=imageClock;}
            if(readback)
            {
                if(staging==0)staging=D2DNative.Texture(device,pixels.Width,pixels.Height,true);
                D2DNative.Copy(immediate,staging,texture);
                // Blocking Map may spin inside the driver. Await the copy on an
                // OS event first, retaining exactly the same completed pixels.
                if(blockingReadback&&completionContext!=0)WaitForSubmittedWork();
                var mapped=D2DNative.Map(immediate,staging);
                try
                {
                    for(int y=0;y<pixels.Height;y++)
                    {
                        var src=new ReadOnlySpan<byte>((byte*)mapped.Data+(long)y*mapped.RowPitch,pixels.Width*4);var dest=pixels.GetRowSpan(y)[..(pixels.Width*4)];
                        if(pixels.Format==PixelFormat.Bgra8888)src.CopyTo(dest);
                        else SimdSkia.Cpu.PixelTransferKernel.SwapRedBlue(src,dest,SimdSkia.Cpu.CpuOptions.EnableSimd);
                    }
                    shadowStale=false;
                }
                finally{D2DNative.Unmap(immediate,staging);}
            }
            if(present)
            {
                if(UsesFlipPresentation)D2DNative.Copy(immediate,presentationBuffer,texture);
                // Fence rendering/copy before Present. Normal windows queue up
                // to two frames; explicit synchronization waits here. A fence
                // behind Present would also serialize compositor work.
                if(queued&&completionContext!=0)
                {
                    var frame=pendingFrames[nextFrame];Retire(frame,true);
                    if(validateCompletionEvent)D2DNative.EndEvent(immediate,frame.Query);
                    D2DNative.FlushWithEvent(completionContext,frame.Event.SafeWaitHandle.DangerousGetHandle());frame.Pending=true;
                    frame.Resources.AddRange(transient);transient.Clear();SubmittedFrames++;nextFrame=(nextFrame+1)%pendingFrames.Length;
                }
                else if(completionContext!=0)
                {
                    WaitForSubmittedWork();
                }
                else
                {
                    D2DNative.EndEvent(immediate,completion);D2DNative.Flush(immediate);
                    while(true){CompletionPolls++;int result=D2DNative.EventReady(immediate,completion);D2DNative.Check(result);if(result==0)break;if(Stopwatch.GetElapsedTime(start).TotalSeconds>10)throw new TimeoutException("Direct2D completion timed out.");if(legacyCompletionPolling)Thread.Yield();else Thread.Sleep(1);}
                }
                if(D2DNative.Present(swapChain)==0x087a0001)OccludedPresents++;
                D2DNative.SetTarget(context,target);
                if(!queued||completionContext==0){SubmittedFrames++;CompletedFrames++;}
            }
            if(!queued||completionContext==0)CompletedBatches++;LastCompletionMilliseconds=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            foreach(nint item in transient){nint value=item;D2DNative.Release(ref value);}transient.Clear();
        }
        catch{faulted=true;throw;}
    }
    private void DisposeResources()
    {
        glyphMasks.Clear();
        foreach(var frame in pendingFrames)frame.Dispose();pendingFrames=[];
        foreach(nint item in transient){nint value=item;D2DNative.Release(ref value);}transient.Clear();
        ClearPaths();
        foreach(var value in solids.Values){nint p=value;D2DNative.Release(ref p);}solids.Clear();
        foreach(var value in gradients.Values){nint p=value;D2DNative.Release(ref p);}gradients.Clear();
        D2DNative.Release(ref tileBrush);
        foreach(var value in clips.Values){nint p=value.Brush,b=value.Bitmap;D2DNative.Release(ref p);D2DNative.Release(ref b);}clips.Clear();clipBytes=0;
        foreach(var value in images.Values){nint p=value.Bitmap;D2DNative.Release(ref p);}images.Clear();imageBytes=0;
        D2DNative.Release(ref context);D2DNative.Release(ref target);D2DNative.Release(ref drawingDevice);D2DNative.Release(ref factory);D2DNative.Release(ref completion);D2DNative.Release(ref staging);D2DNative.Release(ref texture);D2DNative.Release(ref presentationBuffer);D2DNative.Release(ref swapChain);
        if(immediate!=0){if(!sharesImmediateContext)D2DNative.ClearState(immediate);D2DNative.Flush(immediate);}
        D2DNative.Release(ref completionContext);completionEvent?.Dispose();completionEvent=null;D2DNative.Release(ref immediate);D2DNative.Release(ref device);pixels.Dispose();
    }
    public void Dispose(){if(disposed)return;if(owner!=Environment.CurrentManagedThreadId)throw new InvalidOperationException("Dispose Direct2D on its creating thread.");try{if(!faulted){if(drawing)Flush();else WaitForIdle();}}finally{disposed=true;DisposeResources();}}
}

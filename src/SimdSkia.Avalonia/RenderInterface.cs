using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.TextFormatting;
using Avalonia.Platform;
using Avalonia.Platform.Surfaces;
using SimdSkia.Cpu;
using SimdSkia.Imaging;
using AFormat=Avalonia.Platform.PixelFormat;
using AAlpha=Avalonia.Platform.AlphaFormat;

namespace SimdSkia.Avalonia;

internal sealed class RenderInterface(Func<PixelBuffer,ICanvasBackend>? backendFactory=null,Func<INativePlatformHandleSurface,IRenderTarget>? nativeFactory=null,Func<IPlatformGraphicsContext?,IReadOnlyList<IPlatformRenderSurface>,IRenderTarget>? preferredFactory=null):IPlatformRenderInterface
{
    internal IRasterInteropFeature? RasterInterop { get; init; }
    public bool SupportsIndividualRoundRects=>true;
    public bool SupportsRegions=>true;
    public AFormat DefaultPixelFormat=>PixelFormats.Bgra8888;
    public AAlpha DefaultAlphaFormat=>AAlpha.Premul;
    public bool IsSupportedBitmapPixelFormat(AFormat format)=>format==PixelFormats.Bgra8888||format==PixelFormats.Rgba8888;
    public IPlatformRenderInterfaceRegion CreateRegion()=>new Region();
    public IGeometryImpl CreateEllipseGeometry(Rect rect)=>Geometry.Ellipse(rect);
    public IGeometryImpl CreateRectangleGeometry(Rect rect)=>Geometry.Rectangle(rect);
    public IGeometryImpl CreateLineGeometry(Point a,Point b)=>new Geometry(new SimdSkia.PathGeometry([new(PathVerb.Move,ConvertTo.Point(a)),new(PathVerb.Line,ConvertTo.Point(b))]));
#if AVALONIA_12_2
    public IStreamGeometryBuilder CreateStreamGeometryBuilder(IGeometryImpl? source = null) =>
        new StreamGeometry.Context(null, (Geometry?)source);
#else
    public IStreamGeometryImpl CreateStreamGeometry()=>new StreamGeometry();
#endif
    public IGeometryImpl CreateGeometryGroup(global::Avalonia.Media.FillRule rule,IReadOnlyList<IGeometryImpl> children)
    {
        var fill=new List<PathSegment>();var stroke=new List<PathSegment>();foreach(Geometry child in children){child.Validate();child.Path.AppendTransformedTo(fill,Matrix3.Identity);child.StrokePath.AppendTransformedTo(stroke,Matrix3.Identity);}
        var f=rule==global::Avalonia.Media.FillRule.EvenOdd?SimdSkia.FillRule.EvenOdd:SimdSkia.FillRule.Winding;return new Geometry(new(fill,f),new(stroke,f));
    }
    public IGeometryImpl CreateCombinedGeometry(GeometryCombineMode mode,IGeometryImpl a,IGeometryImpl b)=>new Geometry(Geometry.Combine(((Geometry)a).Path,((Geometry)b).Path,mode));
    public IGeometryImpl BuildGlyphRunGeometry(global::Avalonia.Media.GlyphRun run)
    {using var glyph=new GlyphRun(run.GlyphTypeface,run.FontRenderingEmSize,run.GlyphInfos,run.BaselineOrigin);return new Geometry(glyph.Path.Transform(ConvertTo.Matrix(Matrix.CreateTranslation(run.BaselineOrigin.X,run.BaselineOrigin.Y))));}
    public IGlyphRunImpl CreateGlyphRun(GlyphTypeface typeface,double size,IReadOnlyList<GlyphInfo> infos,Point origin)=>new GlyphRun(typeface,size,infos,origin);
    public IRenderTargetBitmapImpl CreateRenderTargetBitmap(PixelSize size,Vector dpi)=>new Bitmap(PixelBuffer.CreateRenderTarget(size.Width,size.Height),dpi);
    public IWriteableBitmapImpl CreateWriteableBitmap(PixelSize size,Vector dpi,AFormat format,AAlpha alpha)=>new Bitmap(new(size.Width,size.Height,ConvertTo.Format(format),ConvertTo.Alpha(alpha)),dpi);
    private static Bitmap Decode(Stream stream)
    {
        if (stream.GetType() == typeof(MemoryStream) && stream is MemoryStream memory &&
            memory.TryGetBuffer(out var segment) && memory.Position <= segment.Count)
        {
            int start = (int)memory.Position;
            memory.Position = segment.Count;
            return new(ImageCodec.Decode(segment.AsSpan(start)), new(96,96));
        }
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return new(ImageCodec.Decode(copy.GetBuffer().AsSpan(0,(int)copy.Length)),new(96,96));
    }
    public IBitmapImpl LoadBitmap(string path){using var stream=File.OpenRead(path);return Decode(stream);}
    public IBitmapImpl LoadBitmap(Stream stream)=>Decode(stream);
    public IWriteableBitmapImpl LoadWriteableBitmap(string path){using var stream=File.OpenRead(path);return Decode(stream);}
    public IWriteableBitmapImpl LoadWriteableBitmap(Stream stream)=>Decode(stream);
    private IWriteableBitmapImpl DecodeSized(Stream stream,int size,bool width,BitmapInterpolationMode mode)
    {
        if(size<=0)throw new ArgumentOutOfRangeException(nameof(size));using var original=Decode(stream);var s=original.PixelSize;
        return (IWriteableBitmapImpl)ResizeBitmap(original,width?new(size,Math.Max(1,(int)Math.Round((double)s.Height*size/s.Width))):new(Math.Max(1,(int)Math.Round((double)s.Width*size/s.Height)),size),mode);
    }
    public IWriteableBitmapImpl LoadWriteableBitmapToWidth(Stream stream,int width,BitmapInterpolationMode mode=BitmapInterpolationMode.HighQuality)=>DecodeSized(stream,width,true,mode);
    public IWriteableBitmapImpl LoadWriteableBitmapToHeight(Stream stream,int height,BitmapInterpolationMode mode=BitmapInterpolationMode.HighQuality)=>DecodeSized(stream,height,false,mode);
    public IBitmapImpl LoadBitmapToWidth(Stream stream,int width,BitmapInterpolationMode mode=BitmapInterpolationMode.HighQuality)=>DecodeSized(stream,width,true,mode);
    public IBitmapImpl LoadBitmapToHeight(Stream stream,int height,BitmapInterpolationMode mode=BitmapInterpolationMode.HighQuality)=>DecodeSized(stream,height,false,mode);
    public IBitmapImpl ResizeBitmap(IBitmapImpl source,PixelSize size,BitmapInterpolationMode mode=BitmapInterpolationMode.HighQuality)
    {
        var input=((Bitmap)source).Pixels;var pixels=new PixelBuffer(size.Width,size.Height,input.Format,input.Alpha);
        try
        {
            using var canvas=new RasterCanvas(pixels);canvas.Execute(new(CommandKind.DrawImage,new(0,0,size.Width,size.Height),Matrix3.Identity,new(new(255,255,255,255),CompositeMode.Source))
            {Image=input,ImageSource=new(0,0,input.Width,input.Height),Sampling=DrawingContext.Sampling(mode)});return new Bitmap(pixels,source.Dpi);
        }
        catch{pixels.Dispose();throw;}
    }
    public unsafe IBitmapImpl LoadBitmap(AFormat format,AAlpha alpha,IntPtr data,PixelSize size,Vector dpi,int stride)
    {
        if(data==IntPtr.Zero)throw new ArgumentNullException(nameof(data));var pixels=new PixelBuffer(size.Width,size.Height,ConvertTo.Format(format),ConvertTo.Alpha(alpha));
        try
        {if(stride<pixels.Width*4)throw new ArgumentOutOfRangeException(nameof(stride));for(int y=0;y<size.Height;y++)new ReadOnlySpan<byte>((byte*)data+checked((long)y*stride),pixels.Width*4).CopyTo(pixels.GetRowSpan(y));return new Bitmap(pixels,dpi);}
        catch{pixels.Dispose();throw;}
    }
    // A platform graphics context (macOS Metal) is used only by the GPU-preferred
    // target factory. Other configurations present through the OS framebuffer,
    // which every desktop host still offers next to its GPU surfaces.
    public IPlatformRenderInterfaceContext CreateBackendContext(IPlatformGraphicsContext? graphics)
        =>new RenderContext(backendFactory,nativeFactory,preferredFactory,preferredFactory is null?null:graphics);
}

internal sealed class RenderContext(Func<PixelBuffer,ICanvasBackend>? backendFactory=null,Func<INativePlatformHandleSurface,IRenderTarget>? nativeFactory=null,Func<IPlatformGraphicsContext?,IReadOnlyList<IPlatformRenderSurface>,IRenderTarget>? preferredFactory=null,IPlatformGraphicsContext? graphics=null):IPlatformRenderInterfaceContext
{
    private bool disposed;
    public bool IsLost=>disposed||graphics?.IsLost==true;
    public IReadOnlyDictionary<Type,object> PublicFeatures {get;}=new Dictionary<Type,object>();
    public PixelSize? MaxOffscreenRenderTargetPixelSize=>new(16384,16384);
    public object? TryGetFeature(Type type)=>null;
    public IRenderTarget CreateRenderTarget(IEnumerable<IPlatformRenderSurface> surfaces)
    {
        ObjectDisposedException.ThrowIf(disposed,this);var available=surfaces.ToArray();
        if(preferredFactory is not null)return preferredFactory(graphics,available);
        if(nativeFactory is not null)return nativeFactory(available.OfType<INativePlatformHandleSurface>().FirstOrDefault()??throw new NotSupportedException("Direct GPU presentation requires a native window surface."));
        var framebuffer=available.OfType<IFramebufferPlatformSurface>().FirstOrDefault()??throw new NotSupportedException("No software framebuffer surface was provided.");return new FramebufferTarget(framebuffer.CreateFramebufferRenderTarget(),backendFactory);
    }
    public IDrawingContextLayerImpl CreateOffscreenRenderTarget(PixelSize size,Vector scaling,bool antialias)
    {ObjectDisposedException.ThrowIf(disposed,this);return new Bitmap(PixelBuffer.Rent(size.Width,size.Height),scaling*96){ScaleToDpi=false};}
    public void Dispose()=>disposed=true;
}

internal interface IDeviceFaultSource { bool IsDeviceFaulted {get;} }

internal sealed class FramebufferTarget(IFramebufferRenderTarget surface,Func<PixelBuffer,ICanvasBackend>? backendFactory=null):IRenderTarget,IDeviceFaultSource
{
    private const int MinimumCompactBytes=256*1024,InitialIdleMs=2000,MaximumIdleMs=30000;
    private readonly object gate=new();
    private IFramebufferRenderTarget? surface=surface;
    private PixelBuffer? buffer;
    private ICanvasBackend? backend;
    private RetainedFrame? compactFrame;
    private WeakReference<PixelBuffer>? uncollectedFrame;
    private Timer? idleTimer;
    private long idleDeadline,compactedAt;
    private int idleDelay=InitialIdleMs;
    private bool retained,active,timerArmed;
    public bool IsDeviceFaulted=>backend?.IsFaulted==true;
    public RenderTargetProperties Properties=>new(){RetainsPreviousFrameContents=true,IsSuitableForDirectRendering=true};
    public PlatformRenderTargetState PlatformRenderTargetState=>backend?.IsFaulted==true?new(){IsCorrupted=true}:surface?.State??PlatformRenderTargetState.Disposed;
    public IDrawingContextImpl CreateDrawingContext(IRenderTarget.RenderTargetSceneInfo scene,out RenderTargetDrawingContextProperties properties)
    {
        lock(gate)
        {
            ObjectDisposedException.ThrowIf(surface is null,this);
            if(active)throw new InvalidOperationException("A framebuffer drawing context is already active.");
            long started=SimdSkiaDiagnostics.FrameStarted();
            var locked=surface.Lock(scene,out _);
            try
            {
                int width=locked.Size.Width,height=locked.Size.Height;
                var format=ConvertTo.Format(locked.Format);var alpha=ConvertTo.Alpha(locked.AlphaFormat);
                if(buffer is null||buffer.Width!=width||buffer.Height!=height||buffer.Format!=format||buffer.Alpha!=alpha)
                {
                    backend?.Dispose();backend=null;buffer?.Dispose();buffer=null;
                    retained=compactFrame?.Matches(width,height,format,alpha)==true;
                    PixelBuffer? pixels=null;
                    if(retained)uncollectedFrame?.TryGetTarget(out pixels);
                    pixels??=new PixelBuffer(width,height,format,alpha);
                    if(retained)
                    {
                        compactFrame!.Restore(pixels);
                        idleDelay=Environment.TickCount64-compactedAt<MaximumIdleMs?Math.Min(idleDelay*4,MaximumIdleMs):InitialIdleMs;
                    }
                    compactFrame=null;uncollectedFrame=null;buffer=pixels;
                }
                backend??=backendFactory is null?new RasterCanvas(buffer):backendFactory(buffer)??throw new InvalidOperationException("CanvasBackendFactory returned null.");
                properties=new(){PreviousFrameIsRetained=retained};
                var context=new DrawingContext(buffer,locked.Dpi,false,success=>Complete(locked,started,success),backend);
                active=true;
                return context;
            }
            catch{locked.Dispose();throw;}
        }
    }
    private void Complete(ILockedFramebuffer locked,long started,bool success)
    {
        lock(gate)
        {
            retained=false;
            try
            {
                try{if(success)CopyTo(buffer!,locked);}
                finally{locked.Dispose();}
                if(!success)return;
                retained=true;
                SimdSkiaDiagnostics.Presented(buffer!);SimdSkiaDiagnostics.FrameCompleted(started);
                if(backendFactory is null&&buffer!.ByteCount>=MinimumCompactBytes)
                {
                    idleDeadline=Environment.TickCount64+idleDelay;
                    if(!timerArmed)
                    {
                        idleTimer??=CreateIdleTimer();
                        idleTimer.Change(idleDelay,Timeout.Infinite);timerArmed=true;
                    }
                }
            }
            finally{active=false;}
        }
    }
    private Timer CreateIdleTimer()
    {
        // A timer for this window must not retain user AsyncLocal values.
        using var flow=ExecutionContext.IsFlowSuppressed()?default:ExecutionContext.SuppressFlow();
        return new Timer(static state=>
        {
            if(((WeakReference<FramebufferTarget>)state!).TryGetTarget(out var target))target.OnIdle();
        },new WeakReference<FramebufferTarget>(this),Timeout.Infinite,Timeout.Infinite);
    }
    private void OnIdle()
    {
        lock(gate)
        {
            timerArmed=false;
            if(active||!retained||surface is null||buffer is null||buffer.ByteCount<MinimumCompactBytes)return;
            long remaining=idleDeadline-Environment.TickCount64;
            if(remaining>0){idleTimer!.Change((int)remaining,Timeout.Infinite);timerArmed=true;return;}
            // If allocating the optional representation fails, keep the usable frame.
            try
            {
                compactFrame=RetainedFrame.TryCapture(buffer);
                if(compactFrame is null)return;
                // A private view can reuse the original pixels if the window
                // wakes before collection. The compact copy alone survives GC.
                uncollectedFrame=new WeakReference<PixelBuffer>(buffer.Share());
            }
            catch(OutOfMemoryException){compactFrame=null;return;}
            backend!.Dispose();backend=null;buffer.Dispose();buffer=null;compactedAt=Environment.TickCount64;
        }
    }
    internal bool HasCompactFrame{get{lock(gate)return compactFrame is not null;}}
    private static unsafe void CopyTo(PixelBuffer pixels,ILockedFramebuffer framebuffer)
    {
        if(framebuffer.RowBytes<checked(pixels.Width*4)||framebuffer.Address==IntPtr.Zero)throw new InvalidOperationException("Invalid platform framebuffer.");
        if(framebuffer.RowBytes==pixels.Width*4&&pixels.RowBytes==framebuffer.RowBytes)
        {pixels.GetPixelSpan().CopyTo(new Span<byte>((void*)framebuffer.Address,pixels.ByteCount));return;}
        for(int y=0;y<pixels.Height;y++)pixels.GetRowSpan(y)[..(pixels.Width*4)].CopyTo(new Span<byte>((byte*)framebuffer.Address+checked((long)y*framebuffer.RowBytes),pixels.Width*4));
    }
    public void Dispose()
    {
        lock(gate)
        {
            if(active)throw new InvalidOperationException("Dispose the active framebuffer context first.");
            idleTimer?.Dispose();idleTimer=null;compactFrame=null;uncollectedFrame=null;
            backend?.Dispose();backend=null;surface?.Dispose();surface=null;buffer?.Dispose();buffer=null;
        }
    }
}

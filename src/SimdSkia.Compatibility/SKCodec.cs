using SimdSkia;
using SimdSkia.Imaging;

namespace SkiaSharp;

public partial class SKCodec : SKObject
{
    private GifImage? gif;
    private PixelBuffer? still;
    private byte[]? jpeg;
    private ImageFrames? sequence;
    private Stream? ownedStream;
    private readonly SKEncodedImageFormat format;
    private readonly SKImageInfo info;
    private readonly SKCodecFrameInfo[] frames;
    private SKCodec(ReadOnlySpan<byte> bytes)
    {
        // This baseline's PNG codec reports TopLeft even with an eXIf chunk.
        // The imaging metadata reader still exposes the real container tag.
        encodedOrigin=bytes.Length>=8&&System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(bytes)==0x89504e470d0a1a0aul?SKEncodedOrigin.TopLeft:(SKEncodedOrigin)SimdSkia.Imaging.EncodedMetadata.ReadOrientation(bytes);
        if(bytes.Length>=26&&bytes[..2].SequenceEqual("BM"u8))scanlineOrder=System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes[14..])==12||System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes[22..])>0?SKCodecScanlineOrder.BottomUp:SKCodecScanlineOrder.TopDown;
        if(bytes.StartsWith("GIF87a"u8)||bytes.StartsWith("GIF89a"u8))
        {
            gif=GifImage.OpenForCodec(bytes);format=SKEncodedImageFormat.Gif;var first=gif.Frames[0];
            info=new(gif.Width,gif.Height,SKColorType.Bgra8888,first.TransparentIndex<0&&first.Left==0&&first.Top==0&&first.Width>=gif.Width&&first.Height>=gif.Height?SKAlphaType.Opaque:SKAlphaType.Unpremul);
            frames=new SKCodecFrameInfo[gif.Frames.Count];
            for(int i=0;i<frames.Length;i++)
            {
                var f=gif.Frames[i];bool full=f.Left==0&&f.Top==0&&f.Width>=info.Width&&f.Height>=info.Height;
                int required=i==0||full&&f.TransparentIndex<0?-1:i-1;
                while(required>=0&&gif.Frames[required].Disposal==3)required=frames[required].RequiredFrame;
                frames[i]=new(){RequiredFrame=required,Duration=f.Duration,FullyRecieved=true,HasAlphaWithinBounds=f.TransparentIndex>=0,
                    AlphaType=full&&f.TransparentIndex<0?SKAlphaType.Opaque:SKAlphaType.Unpremul,DisposalMethod=(SKCodecAnimationDisposalMethod)f.Disposal,
                    Blend=SKCodecAnimationBlend.SrcOver,FrameRect=new(f.Left,f.Top,Math.Min(info.Width,f.Left+f.Width),Math.Min(info.Height,f.Top+f.Height))};
            }
        }
        else if(ImageCodec.DetectFormat(bytes)==ImageFileFormat.Jpeg)
        {
            var header = CodecBackend.ReadInfo(bytes);
            format = SKEncodedImageFormat.Jpeg;
            info = new(header.Width, header.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
            frames = [];
            jpeg = bytes.ToArray();
        }
        else if(ImageCodec.DetectFormat(bytes)==ImageFileFormat.Webp)
        {
            format=SKEncodedImageFormat.Webp;var descriptors=WebpMetadata.ReadFrames(bytes);
            if(descriptors.Length>0)
            {
                var reader=ImageCodec.OpenFrames(bytes);
                try
                {
                    var size=reader.GetFrameInfo(0);bool opaque=descriptors.All(f=>!f.HasAlpha&&f.X==0&&f.Y==0&&f.Width==size.Width&&f.Height==size.Height);
                    info=new(size.Width,size.Height,SKColorType.Bgra8888,opaque?SKAlphaType.Opaque:SKAlphaType.Unpremul);
                    frames=new SKCodecFrameInfo[descriptors.Length];
                    if(reader.FrameCount!=frames.Length)throw new InvalidDataException("WebP frame metadata differs.");
                    for(int i=0;i<frames.Length;i++)
                    {
                        var f=descriptors[i];if((long)f.X+f.Width>info.Width||(long)f.Y+f.Height>info.Height)throw new InvalidDataException("WebP frame exceeds canvas.");
                        bool full=f.X==0&&f.Y==0&&f.Width==info.Width&&f.Height==info.Height;
                        frames[i]=new(){Duration=f.Duration,RequiredFrame=i==0||full&&!f.Blend?-1:i-1,FullyRecieved=true,HasAlphaWithinBounds=f.HasAlpha,
                            AlphaType=full&&!f.HasAlpha?SKAlphaType.Opaque:SKAlphaType.Unpremul,DisposalMethod=f.DisposeToBackground?SKCodecAnimationDisposalMethod.RestoreBackgroundColor:SKCodecAnimationDisposalMethod.Keep,
                            Blend=f.Blend?SKCodecAnimationBlend.SrcOver:SKCodecAnimationBlend.Src,FrameRect=new(f.X,f.Y,f.X+f.Width,f.Y+f.Height)};
                    }
                    sequence=reader;
                }
                catch{reader.Dispose();throw;}
            }
            else
            {
                still=ImageCodec.Decode(bytes);bool opaque=SimdSkia.Cpu.PixelTransferKernel.IsOpaque(still.GetPixelSpan(),SimdSkia.Cpu.CpuOptions.EnableSimd);
                info=new(still.Width,still.Height,SKColorType.Bgra8888,opaque?SKAlphaType.Opaque:SKAlphaType.Unpremul);frames=[];
            }
        }
        else
        {
            format=CodecFormats.ToSkia(ImageCodec.DetectFormat(bytes));still=ImageCodec.Decode(bytes);
            bool opaque=SimdSkia.Cpu.PixelTransferKernel.IsOpaque(still.GetPixelSpan(),SimdSkia.Cpu.CpuOptions.EnableSimd);
            info=new(still.Width,still.Height,SKColorType.Bgra8888,opaque?SKAlphaType.Opaque:SKAlphaType.Unpremul);frames=[];
        }
    }
    public SKImageInfo Info {get{ThrowIfDisposed();return info;}}
    public SKEncodedImageFormat EncodedFormat {get{ThrowIfDisposed();return format;}}
    public int FrameCount {get{ThrowIfDisposed();return frames.Length;}}
    public int RepetitionCount {get{ThrowIfDisposed();return gif?.RepetitionCount??(sequence?.LoopCount is {} loops?loops==0?-1:Math.Max(0,loops-1):0);}}
    public SKCodecFrameInfo[] FrameInfo {get{ThrowIfDisposed();return (SKCodecFrameInfo[])frames.Clone();}}
    public bool GetFrameInfo(int index,out SKCodecFrameInfo frameInfo){ThrowIfDisposed();frameInfo=default;if((uint)index>=(uint)frames.Length)return false;frameInfo=frames[index];return true;}
    public byte[] Pixels {get{var result=GetPixels(out var pixels);if(result!=SKCodecResult.Success)throw new InvalidDataException(result.ToString());return pixels;}}
    public static SKCodec? Create(SKData data){ArgumentNullException.ThrowIfNull(data);return CreateBytes(data.AsSpan(),out _);}
    internal static SKCodec? Create(ReadOnlySpan<byte> bytes)=>CreateBytes(bytes,out _);
    // Only temporary codecs owned by SKBitmap.Decode use this transfer. A caller's
    // persistent SKCodec must retain independent pixels for subsequent decodes.
    internal SKBitmap? TakeRgbaBitmap(SKImageInfo bitmapInfo)
    {
        if(still is null||bitmapInfo.Width!=info.Width||bitmapInfo.Height!=info.Height||
            bitmapInfo.ColorType!=SKColorType.Rgba8888||bitmapInfo.AlphaType!=SKAlphaType.Unpremul||
            bitmapInfo.ColorSpace is {} space&&!space.IsSrgb)return null;
        // A pool bucket can nearly double the memory retained by a long-lived
        // bitmap. Transfer only compact buckets (at most 6.25% unused capacity).
        // Other sizes receive a fully written, exact-size output allocation.
        if(still.StorageCapacity-still.ByteCount>still.ByteCount/16)
        {
            var compact=still.CopyCompact();
            try{return new SKBitmap(bitmapInfo,compact);}
            catch{compact.Dispose();throw;}
        }
        var bitmap=new SKBitmap(bitmapInfo,still);
        still=null;
        return bitmap;
    }
    public static SKCodec? Create(string filename)=>Create(filename,out _);
    public static SKCodec? Create(string filename,out SKCodecResult result)
    {
        ArgumentNullException.ThrowIfNull(filename);
        try{return Create(File.OpenRead(filename),out result);}catch(IOException){result=SKCodecResult.InternalError;return null;}
    }
    public static SKCodec? Create(Stream stream)=>Create(stream,out _);
    public static SKCodec? Create(Stream stream,out SKCodecResult result)
    {
        ArgumentNullException.ThrowIfNull(stream);
        try
        {
            var codec=CreateBytes(EncodedStreamInput.Read(stream).Span,out result);
            if(codec is null)stream.Dispose();else codec.ownedStream=stream;return codec;
        }
        catch{stream.Dispose();throw;}
    }
    private static SKCodec? CreateBytes(ReadOnlySpan<byte> bytes,out SKCodecResult result)
    {
        try{var codec=new SKCodec(bytes);result=SKCodecResult.Success;return codec;}
        catch(NotSupportedException){result=SKCodecResult.Unimplemented;return null;}
        catch(Exception e)when(e is InvalidDataException or OverflowException or ArgumentException){result=SKCodecResult.InvalidInput;return null;}
    }
    public SKCodecResult GetPixels(out byte[] pixels)=>GetPixels(Info,out pixels);
    public SKCodecResult GetPixels(SKImageInfo info,out byte[] pixels){pixels=new byte[info.BytesSize];return GetPixels(info,pixels);}
    public unsafe SKCodecResult GetPixels(SKImageInfo info,byte[] pixels)
    {
        ArgumentNullException.ThrowIfNull(pixels);ThrowIfDisposed();if(pixels.Length<info.BytesSize)return SKCodecResult.InvalidParameters;
        fixed(byte* p=pixels)return GetPixels(info,(IntPtr)p,info.RowBytes,SKCodecOptions.Default);
    }
    public SKCodecResult GetPixels(SKImageInfo info,IntPtr pixels)=>GetPixels(info,pixels,info.RowBytes,SKCodecOptions.Default);
    public SKCodecResult GetPixels(SKImageInfo info,IntPtr pixels,SKCodecOptions options)=>GetPixels(info,pixels,info.RowBytes,options);
    public unsafe SKCodecResult GetPixels(SKImageInfo info,IntPtr pixels,int rowBytes,SKCodecOptions options)
    {ThrowIfDisposed();CancelDecode();return GetPixelsCore(info,pixels,rowBytes,options);}
    private unsafe SKCodecResult GetPixelsCore(SKImageInfo info,IntPtr pixels,int rowBytes,SKCodecOptions options)
    {
        ThrowIfDisposed();if(pixels==IntPtr.Zero)throw new ArgumentNullException(nameof(pixels));
        if(info.ColorType is not (SKColorType.Bgra8888 or SKColorType.Rgba8888)||info.AlphaType is not (SKAlphaType.Opaque or SKAlphaType.Premul or SKAlphaType.Unpremul))return SKCodecResult.InvalidConversion;
        if(info.ColorSpace is not null&&!info.ColorSpace.IsSrgb)return SKCodecResult.InvalidConversion;
        bool scaled = info.Size != this.info.Size;
        if(scaled && !SupportsPixelSize(info)) return SKCodecResult.InvalidScale;
        if(rowBytes<info.RowBytes||options.FrameIndex<0||options.PriorFrame< -1||options.PriorFrame>=options.FrameIndex)return SKCodecResult.InvalidParameters;
        if(options.FrameIndex>=Math.Max(1,FrameCount))return SKCodecResult.IncompleteInput;
        if(options.HasSubset)return SKCodecResult.Unimplemented;
        try
        {
            using var frame = jpeg is not null
                ? JpegCodec.Decode(jpeg, info.Width, true, out _, out _) : sequence?.DecodeFrame(options.FrameIndex);
            var source=frame??(gif is null?still!:gif.DecodeFrameCore(options.FrameIndex));
            int length=checked(rowBytes*(info.Height-1)+info.RowBytes);var target=new Span<byte>((void*)pixels,length);
            if (source.Width != info.Width || source.Height != info.Height)
            {
                bool opaque = this.info.AlphaType == SKAlphaType.Opaque;
                if (info.AlphaType == SKAlphaType.Opaque && !opaque &&
                    !SimdSkia.Cpu.PixelTransferKernel.IsOpaque(source.GetPixelSpan(), SimdSkia.Cpu.CpuOptions.EnableSimd))
                    return SKCodecResult.InvalidConversion;
                var inputInfo = new SKImageInfo(source.Width, source.Height, SKColorType.Rgba8888,
                    opaque ? SKAlphaType.Opaque : SKAlphaType.Unpremul);
                return PixelOperations.Scale(source.GetPixelSpan(), inputInfo, source.RowBytes, target, info,
                    rowBytes, new SKSamplingOptions(SKFilterMode.Linear)) ? SKCodecResult.Success : SKCodecResult.InvalidConversion;
            }
            for(int y=0;y<info.Height;y++)
            {
                var input=source.GetRowSpan(y);var output=target.Slice(y*rowBytes,info.RowBytes);
                if(info.AlphaType==SKAlphaType.Unpremul&&info.ColorType==SKColorType.Rgba8888){input[..info.RowBytes].CopyTo(output);continue;}
                for(int x=0;x<info.Width;x++)
                {
                    var p=input.Slice(x*4,4);byte a=p[3],r=p[0],g=p[1],b=p[2];
                    if(info.AlphaType==SKAlphaType.Opaque&&a!=255)return SKCodecResult.InvalidConversion;
                    if(info.AlphaType==SKAlphaType.Premul){r=PixelBuffer.Multiply(r,a);g=PixelBuffer.Multiply(g,a);b=PixelBuffer.Multiply(b,a);}
                    int n=x*4;output[n]=info.ColorType==SKColorType.Rgba8888?r:b;output[n+1]=g;output[n+2]=info.ColorType==SKColorType.Rgba8888?b:r;output[n+3]=a;
                }
            }
            return SKCodecResult.Success;
        }
        catch(InvalidDataException){return SKCodecResult.ErrorInInput;}
        catch(NotSupportedException){return SKCodecResult.Unimplemented;}
    }
    private bool SupportsPixelSize(SKImageInfo requested)
    {
        if (requested.Width <= 0 || requested.Height <= 0 || requested.Width > info.Width || requested.Height > info.Height)
            return false;
        if (format is SKEncodedImageFormat.Webp or SKEncodedImageFormat.Gif) return true;
        if (format != SKEncodedImageFormat.Jpeg) return false;
        for (int n = 1; n <= 8; n++)
            if ((info.Width*n+7)/8 == requested.Width && (info.Height*n+7)/8 == requested.Height) return true;
        return false;
    }
    protected override void Dispose(bool disposing){CancelDecode();jpeg=null;gif?.Dispose();gif=null;sequence?.Dispose();sequence=null;still?.Dispose();still=null;ownedStream?.Dispose();ownedStream=null;ownedSkStream?.Dispose();ownedSkStream=null;}
}

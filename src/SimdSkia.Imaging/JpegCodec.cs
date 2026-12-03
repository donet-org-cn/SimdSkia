using System.Buffers.Binary;
using Sdcb.SimdCodecs.Jpeg;

namespace SimdSkia.Imaging;

/// <summary>JPEG pixels and encoding are provided by Sdcb.SimdCodecs.</summary>
public static class JpegCodec
{
    public static PixelBuffer Decode(ReadOnlySpan<byte> encoded) =>
        Decode(encoded, 0, true, out _, out _);

    // Keep the original dimensions for aspect-ratio calculations: native JPEG
    // scales round each axis up independently, especially noticeable on small images.
    internal static PixelBuffer Decode(ReadOnlySpan<byte> encoded, int requestedExtent, bool byWidth,
        out int originalWidth, out int originalHeight)
    {
        CodecBackend.ValidateInput(encoded);
        var profileBytes=ReadMetadata(encoded, out bool supportsScaledDct);
        var info=JpegDecoder.ReadInfo(encoded);
        originalWidth=info.Width;
        originalHeight=info.Height;
        CodecBackend.ValidateDimensions(originalWidth,originalHeight);
        IccProfile? profile=profileBytes is null?null:new(profileBytes);
        if(profile is not null&&profile.InputChannels!=info.Components)throw new InvalidDataException("JPEG ICC component count differs from image.");
        // The package display API has already converted CMYK to RGB. It does not
        // expose original four-channel samples required by a CMYK ICC transform.
        if(profile?.InputChannels==4)throw new NotSupportedException("CMYK JPEG with ICC needs raw CMYK samples, which the package display API does not expose.");
        int ratio = requestedExtent > 0 && supportsScaledDct ? (byWidth ? originalWidth : originalHeight) / requestedExtent : 1;
        var scale = ratio >= 8 ? JpegScale.Eighth : ratio >= 4 ? JpegScale.Quarter : ratio >= 2 ? JpegScale.Half : JpegScale.Full;
        var (width, height) = info.ScaledSize(scale);
        var output = scale == JpegScale.Full
            ? CodecBackend.DecodeRaw(encoded, originalWidth, originalHeight)
            : PixelBuffer.RentRgba(width, height);
        try
        {
            if (scale != JpegScale.Full)
                JpegDecoder.DecodeTo(encoded, output.GetPixelSpan(), output.RowBytes, JpegPixelFormat.Rgba32, scale);
            profile?.Transform(output);
            return output;
        }
        catch { output.Dispose(); throw; }
    }
    public static byte[] Encode(PixelBuffer pixels,int quality=90)
    {
        ArgumentNullException.ThrowIfNull(pixels);if(quality is <0 or >100)throw new ArgumentOutOfRangeException(nameof(quality));
        using var source=new EncodingPixels(pixels,false);
        return EncodeBaseline(source.Span,pixels.Width,pixels.Height,4,quality);
    }
    internal static byte[] EncodeRgb24(ReadOnlySpan<byte> rgb,int width,int height,int quality)
    {
        if(quality is <0 or >100)throw new ArgumentOutOfRangeException(nameof(quality));
        if((long)width*height*4>CodecBackend.InputLimit)throw new NotSupportedException("Encoding pixels exceed the 256 MiB budget.");
        return EncodeBaseline(rgb,width,height,3,quality);
    }
    private static byte[] EncodeBaseline(ReadOnlySpan<byte> pixels,int width,int height,int channels,int quality)
    {
        return JpegEncoder.Encode(pixels,width,height,channels,new JpegEncodeOptions
        {Quality=Math.Max(1,quality),Subsampling=JpegSubsampling.Chroma444,OptimizeHuffman=false,Progressive=false});
    }
    /// <summary>Explicit alpha and chroma policies for the compatibility encoder-options API.</summary>
    public static byte[] Encode(PixelBuffer pixels,int quality,bool subsample420,bool blendOnBlack)
    {
        ArgumentNullException.ThrowIfNull(pixels);pixels.ThrowIfDisposed();using var source=new EncodingPixels(pixels,false);
        PixelStorage? storage=null;ReadOnlySpan<byte> input=source.Span;
        try
        {
            if(blendOnBlack&&pixels.Alpha==AlphaFormat.Straight)
            {
                storage=PixelStorage.Rent(input.Length,exactSize:false);var converted=storage.Bytes.AsSpan(0,input.Length);input.CopyTo(converted);
                for(int p=0;p<converted.Length;p+=4){byte a=converted[p+3];for(int c=0;c<3;c++)converted[p+c]=PixelBuffer.Multiply(converted[p+c],a);}input=converted;
            }
            return JpegEncoder.Encode(input,pixels.Width,pixels.Height,4,new JpegEncodeOptions{Quality=Math.Clamp(quality,1,100),Subsampling=subsample420?JpegSubsampling.Chroma420:JpegSubsampling.Chroma444,OptimizeHuffman=false,Progressive=false});
        }
        finally{storage?.Release();}
    }
    private static byte[]? ReadMetadata(ReadOnlySpan<byte> data, out bool supportsScaledDct)
    {
        if(data.Length<4||data[0]!=255||data[1]!=216)throw new InvalidDataException("Invalid JPEG SOI.");
        int p = 2, iccCount = 0;
        bool end = false;
        supportsScaledDct = false;
        SortedDictionary<int, byte[]>? chunks = null;
        while(p<data.Length)
        {
            int next = data[p..].IndexOf((byte)255);
            if (next < 0) break;
            p += next + 1;
            while(p<data.Length&&data[p]==255)p++;if(p==data.Length)break;int marker=data[p++];
            if(marker==0||marker is >=208 and <=215)continue;
            if(marker==217){end=true;break;}if(marker==216)throw new InvalidDataException("Unexpected JPEG SOI.");
            if(p>data.Length-2)throw new InvalidDataException("Truncated JPEG marker.");int size=BinaryPrimitives.ReadUInt16BigEndian(data[p..]);
            if(size<2||size>data.Length-p)throw new InvalidDataException("Truncated JPEG segment.");var payload=data.Slice(p+2,size-2);p+=size;
            if(marker==238&&payload.Length>=12&&payload[..5].SequenceEqual("Adobe"u8)&&payload[11]>2)throw new NotSupportedException("Unknown Adobe JPEG color transform.");
            if(marker is 192 or 193 or 194 && payload.Length>=6)
                supportsScaledDct=payload[0]==8 && payload[5] is 1 or 3;
            if(marker==226&&payload.Length>=14&&payload[..12].SequenceEqual("ICC_PROFILE\0"u8))
            {
                int index = payload[12], count = payload[13];
                if (index < 1 || count < 1 || index > count || (iccCount != 0 && iccCount != count) ||
                    !(chunks ??= new()).TryAdd(index, payload[14..].ToArray()))
                    throw new InvalidDataException("Invalid JPEG ICC chunk sequence.");
                iccCount = count;
            }
        }
        if (!end) throw new InvalidDataException("JPEG is missing EOI.");
        byte[]? profile = null;
        if (chunks is not null)
        {
            if (chunks.Count != iccCount) throw new InvalidDataException("Incomplete JPEG ICC profile.");
            if (iccCount == 1) return chunks[1];
            int length = chunks.Values.Sum(x => x.Length);
            if (length > 16 * 1024 * 1024) throw new NotSupportedException("JPEG ICC exceeds 16 MiB.");
            profile = new byte[length];
            int at = 0;
            foreach (var chunk in chunks.Values)
            {
                chunk.CopyTo(profile, at);
                at += chunk.Length;
            }
        }
        return profile;
    }
}

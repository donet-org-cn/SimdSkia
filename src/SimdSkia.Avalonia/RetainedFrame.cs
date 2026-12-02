using System.Runtime.InteropServices;

namespace SimdSkia.Avalonia;

// Lossless storage for an idle software target. Each tile either repeats the
// previous row, contains a single color, or carries its original pixel bytes.
internal sealed class RetainedFrame
{
    private const int TilePixels=32;
    private enum Tile : byte { PreviousRow, Solid, Literal }
    private readonly byte[] data;
    private readonly int width,height;
    private readonly PixelFormat format;
    private readonly AlphaFormat alpha;
    internal int ByteCount=>data.Length;

    private RetainedFrame(PixelBuffer pixels,int length)
    {
        width=pixels.Width;height=pixels.Height;format=pixels.Format;alpha=pixels.Alpha;
        data=GC.AllocateUninitializedArray<byte>(length);
    }
    internal bool Matches(int w,int h,PixelFormat f,AlphaFormat a)=>width==w&&height==h&&format==f&&alpha==a;

    internal static RetainedFrame? TryCapture(PixelBuffer pixels)
    {
        if(pixels.BytesPerPixel!=4)return null;
        // Size the result first. High-entropy frames exit without allocating any
        // scratch or a compressed buffer, and never retain more than half a frame.
        int limit=pixels.ByteCount/2;
        int length=Encode(pixels,default,limit);
        if(length==0)return null;
        var frame=new RetainedFrame(pixels,length);
        Encode(pixels,frame.data,length);
        return frame;
    }
    private static int Encode(PixelBuffer pixels,Span<byte> result,int limit)
    {
        int written=0;
        ReadOnlySpan<uint> previous=default;
        for(int y=0;y<pixels.Height;y++)
        {
            ReadOnlySpan<uint> row=MemoryMarshal.Cast<byte,uint>(pixels.GetRowSpan(y)[..(pixels.Width*4)]);
            for(int x=0;x<row.Length;x+=TilePixels)
            {
                var tile=row.Slice(x,Math.Min(TilePixels,row.Length-x));
                var kind=!previous.IsEmpty&&tile.SequenceEqual(previous.Slice(x,tile.Length))?Tile.PreviousRow:
                    !tile.ContainsAnyExcept(tile[0])?Tile.Solid:Tile.Literal;
                int payload=kind switch { Tile.Solid=>4,Tile.Literal=>tile.Length*4,_=>0 };
                if(written>limit-1-payload)return 0;
                if(!result.IsEmpty)
                {
                    result[written]=(byte)kind;
                    MemoryMarshal.AsBytes(tile)[..payload].CopyTo(result[(written+1)..]);
                }
                written+=1+payload;
            }
            previous=row;
        }
        return written;
    }
    internal void Restore(PixelBuffer pixels)
    {
        int position=0;
        ReadOnlySpan<uint> previous=default;
        for(int y=0;y<height;y++)
        {
            var row=MemoryMarshal.Cast<byte,uint>(pixels.GetRowSpan(y)[..(width*4)]);
            for(int x=0;x<width;x+=TilePixels)
            {
                var tile=row.Slice(x,Math.Min(TilePixels,width-x));
                switch((Tile)data[position++])
                {
                    case Tile.PreviousRow:
                        previous.Slice(x,tile.Length).CopyTo(tile);break;
                    case Tile.Solid:
                        tile.Fill(MemoryMarshal.Read<uint>(data.AsSpan(position)));position+=4;break;
                    case Tile.Literal:
                        data.AsSpan(position,tile.Length*4).CopyTo(MemoryMarshal.AsBytes(tile));position+=tile.Length*4;break;
                }
            }
            previous=row;
        }
    }
}

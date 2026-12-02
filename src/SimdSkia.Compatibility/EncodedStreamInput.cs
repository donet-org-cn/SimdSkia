using System.Buffers;

namespace SkiaSharp;

internal static class EncodedStreamInput
{
    private const int Limit = 256 * 1024 * 1024;
    internal static ReadOnlyMemory<byte> Read(Stream stream)
    {
        if (stream is MemoryStream memory && memory.GetType()==typeof(MemoryStream) && memory.TryGetBuffer(out var segment))
        {
            long remaining=memory.Length-memory.Position;
            if (remaining<=0) return default;
            Check(remaining);
            var bytes=segment.AsMemory((int)memory.Position,(int)remaining);
            memory.Position=memory.Length;
            return bytes;
        }

        byte[] initial=[];
        if (stream.CanSeek)
        {
            long expected;
            try { expected=Math.Max(0,stream.Length-stream.Position); }
            catch (NotSupportedException) { expected=0; }
            Check(expected);
            initial=GC.AllocateUninitializedArray<byte>((int)expected);
            int read=stream.ReadAtLeast(initial,initial.Length,throwOnEndOfStream:false);
            if (read<initial.Length) return initial.AsMemory(0,read);
        }
        int first=stream.ReadByte();
        if (first<0) return initial;
        Check((long)initial.Length+1);
        using var copy=new MemoryStream();
        copy.Write(initial); copy.WriteByte((byte)first);
        var scratch=ArrayPool<byte>.Shared.Rent(16384);
        try
        {
            int count;
            while ((count=stream.Read(scratch,0,scratch.Length))!=0)
            {
                Check(copy.Length+count);
                copy.Write(scratch,0,count);
            }
            return copy.GetBuffer().AsMemory(0,(int)copy.Length);
        }
        finally { ArrayPool<byte>.Shared.Return(scratch); }
    }
    private static void Check(long length)
    {
        if(length>Limit)throw new NotSupportedException("Encoded image exceeds the 256 MiB input budget.");
    }
}

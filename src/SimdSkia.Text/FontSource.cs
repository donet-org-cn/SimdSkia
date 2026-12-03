using System.Buffers;
using System.Buffers.Binary;
using Microsoft.Win32.SafeHandles;

namespace SimdSkia.Text;

// Pages returned to a caller remain valid independently of cache eviction.
internal sealed class FontSource
{
    private const int PageSize=16384,MaximumPages=128;
    private const int SnapshotThreshold=1024*1024,SnapshotPages=16;
    private readonly byte[]? bytes;
    private readonly SafeFileHandle? handle;
    private readonly FileStream? snapshot;
    private readonly DateTime writeTime;
    private readonly Dictionary<int,byte[]> pages=[];
    private readonly Queue<int> order=[];
    private GlyphPages? glyphPages;
    internal int Length {get;}
    internal bool IsFileBacked=>handle is not null;
    // An owned snapshot is immutable. Windows also denies in-place writes through
    // other handles for the lifetime of an installed source opened below.
    internal bool CanDeferExport => snapshot is not null || (handle is not null && OperatingSystem.IsWindows());
    internal FontSource(byte[] bytes){this.bytes=bytes;Length=bytes.Length;}
    private FontSource(SafeFileHandle handle,int length,DateTime writeTime){this.handle=handle;Length=length;this.writeTime=writeTime;}
    private FontSource(FileStream snapshot,int length){this.snapshot=snapshot;handle=snapshot.SafeFileHandle;Length=length;}
    internal static FontSource Capture(ReadOnlySpan<byte> data)=>WriteSnapshot(data)??new(data.ToArray());
    internal static FontSource CaptureOwned(byte[] data)=>WriteSnapshot(data)??new(data);
    private static FontSource? WriteSnapshot(ReadOnlySpan<byte> data)
    {
        if(data.Length<SnapshotThreshold||OpenSnapshot() is not {} file)return null;
        try
        {
            file.Write(data);
            var result=new FontSource(file,data.Length);file=null;return result;
        }
        catch(Exception error) when(IsStorageFailure(error)){return null;}
        finally{file?.Dispose();}
    }

    // Copy once so rewriting the original cannot change registered faces.
    internal static FontSource Capture(Stream input)
    {
        if(input.GetType()!=typeof(FileStream)&&input.GetType()!=typeof(MemoryStream))
            return CaptureSequential(input);
        long start=input.Position;
        int length=checked((int)Math.Max(0,input.Length-start));
        if(length>=SnapshotThreshold&&OpenSnapshot() is {} file)
        {
            try
            {
                input.CopyTo(file,32*1024);
                var result=new FontSource(file,checked((int)file.Length));
                file=null; // Ownership transfers to the shared source and its exported streams.
                return result;
            }
            catch(Exception error) when(IsStorageFailure(error)){input.Position=start;}
            finally{file?.Dispose();}
        }
        var copy=GC.AllocateUninitializedArray<byte>(length);
        input.ReadExactly(copy);
        return new(copy);
    }

    private static FileStream? OpenSnapshot()
    {
        if(OperatingSystem.IsBrowser())return null;
        try
        {
            var options=new FileStreamOptions
            {
                Mode=FileMode.CreateNew,Access=FileAccess.ReadWrite,Share=FileShare.None,
                Options=FileOptions.DeleteOnClose|FileOptions.RandomAccess,BufferSize=1
            };
            if(!OperatingSystem.IsWindows())options.UnixCreateMode=UnixFileMode.UserRead|UnixFileMode.UserWrite;
            return new FileStream(Path.Combine(Path.GetTempPath(),Path.GetRandomFileName()),options);
        }
        catch(Exception error) when(IsStorageFailure(error)){return null;}
    }
    private static bool IsStorageFailure(Exception error)=>
        error is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException;

    private static FontSource CaptureSequential(Stream input)
    {
        // Keep the first chunk in the pool. A short-read asset stream can then
        // be hashed or replayed without a growing, whole-font MemoryStream.
        const int chunkSize=32*1024;
        byte[] chunk=ArrayPool<byte>.Shared.Rent(chunkSize);
        FileStream? file=null;
        try
        {
            int count=input.ReadAtLeast(chunk.AsSpan(0,chunkSize),chunkSize,throwOnEndOfStream:false);
            if(count<chunkSize)return new(chunk.AsSpan(0,count).ToArray());
            file=OpenSnapshot();
            int committed=0;
            while(file is not null&&count!=0)
            {
                try{file.Write(chunk,0,count);}
                catch(Exception error) when(IsStorageFailure(error)){break;}
                committed=checked(committed+count);
                count=input.ReadAtLeast(chunk.AsSpan(0,chunkSize),chunkSize,throwOnEndOfStream:false);
            }
            if(count==0&&committed>=SnapshotThreshold)
            {
                var result=new FontSource(file!,committed);file=null;return result;
            }
            // A disabled/full temp directory also works for one-way streams.
            // Replay only completed writes before the current input chunk.
            using var memory=new MemoryStream(checked(committed+count));
            if(committed>0)
            {
                file!.Position=0;memory.SetLength(committed);
                file.ReadExactly(memory.GetBuffer().AsSpan(0,committed));memory.Position=committed;
            }
            if(count!=0){memory.Write(chunk,0,count);input.CopyTo(memory,chunkSize);}
            var data=memory.GetBuffer();
            return new(data.Length==memory.Length?data:memory.ToArray());
        }
        finally{file?.Dispose();ArrayPool<byte>.Shared.Return(chunk);}
    }

    internal void DiscardUnpublishedSnapshot()=>snapshot?.Dispose();
    internal static FontSource OpenInstalled(string path,long expectedLength,DateTime expectedWrite)
    {
        var handle=File.OpenHandle(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete,FileOptions.RandomAccess);
        try
        {
            long length=RandomAccess.GetLength(handle);
            if(length!=expectedLength||File.GetLastWriteTimeUtc(handle)!=expectedWrite)
                throw new IOException("Installed font changed between discovery and use.");
            return new(handle,checked((int)length),expectedWrite);
        }
        catch {handle.Dispose();throw;}
    }
    internal void Check(int offset,int count)
    {if(offset<0||count<0||offset>Length-count)throw new InvalidDataException("Font table outside file.");}
    internal ReadOnlyMemory<byte> Read(int offset,int count)
    {
        Check(offset,count);
        if(bytes is not null)return bytes.AsMemory(offset,count);
        if(count==0)return ReadOnlyMemory<byte>.Empty;
        if(count<=PageSize-offset%PageSize)return Page(offset/PageSize).AsMemory(offset%PageSize,count);
        var result=new byte[count];ReadExactly(result,offset);return result;
    }
    internal void CopyTo(int offset,Span<byte> destination)
    {
        Check(offset,destination.Length);
        if(bytes is not null)bytes.AsSpan(offset,destination.Length).CopyTo(destination);
        else ReadExactly(destination,offset);
    }
    // A glyph parser consumes its bytes before returning. Copy from reusable
    // pages into its own stack so concurrent and recursive readers stay independent.
    internal ReadOnlySpan<byte> ReadGlyph(int offset,int length,Span<byte> scratch)
    {
        if(bytes is not null||length>scratch.Length)return Read(offset,length).Span;
        Check(offset,length);
        var result=scratch[..length];
        if(length==0)return result;
        lock(pages)(glyphPages??=new()).Copy(this,offset,result);
        return result;
    }
    private sealed class GlyphPages
    {
        private const int Size=4096,Slots=8;
        private readonly byte[] data=GC.AllocateUninitializedArray<byte>(Size*Slots);
        private readonly int[] tags=new int[Slots];
        internal void Copy(FontSource source,int offset,Span<byte> destination)
        {
            while(!destination.IsEmpty)
            {
                int page=offset/Size,slot=page%Slots,within=offset%Size;
                var cached=data.AsSpan(slot*Size,Size);
                if(tags[slot]!=page+1)
                {
                    tags[slot]=0;
                    int start=page*Size;
                    source.ReadExactly(cached[..Math.Min(Size,source.Length-start)],start);
                    tags[slot]=page+1;
                }
                int count=Math.Min(destination.Length,Size-within);
                cached.Slice(within,count).CopyTo(destination);
                destination=destination[count..];offset+=count;
            }
        }
    }
    private byte[] Page(int index)
    {
        lock(pages)
        {
            if(pages.TryGetValue(index,out var data))return data;
            int offset=index*PageSize;data=new byte[Math.Min(PageSize,Length-offset)];ReadExactly(data,offset);
            if(pages.Count==(snapshot is null?MaximumPages:SnapshotPages))pages.Remove(order.Dequeue());
            pages.Add(index,data);order.Enqueue(index);return data;
        }
    }
    private void ReadExactly(Span<byte> destination,int offset)
    {
        VerifyFile();
        // RandomAccess has no shared stream position; concurrent face/table
        // readers cannot corrupt each other's offsets. SafeFileHandle owns close.
        while(!destination.IsEmpty)
        {
            int read=RandomAccess.Read(handle!,destination,offset);
            if(read==0)throw new InvalidDataException("Installed font was truncated.");
            offset+=read;destination=destination[read..];
        }
        VerifyFile();
    }
    private void VerifyFile()
    {
        // Windows denies in-place writes while this read handle is alive. On
        // Unix a non-cooperating writer can bypass sharing; refuse changed data.
        if(snapshot is null&&!OperatingSystem.IsWindows()&&(RandomAccess.GetLength(handle!)!=Length||File.GetLastWriteTimeUtc(handle!)!=writeTime))
            throw new IOException("Installed font changed while in use.");
    }
    internal ushort U16(int offset)=>BinaryPrimitives.ReadUInt16BigEndian(Read(offset,2).Span);
    internal uint U32(int offset)=>BinaryPrimitives.ReadUInt32BigEndian(Read(offset,4).Span);
    internal int FaceCount()
    {
        Check(0,12);if(U32(0)!=0x74746366)return 1;
        uint version=U32(4),count=U32(8);
        if(version is not (0x10000 or 0x20000))throw new NotSupportedException("Unsupported TTC version.");
        if(count is 0 or >4096||12+count*4+(version==0x20000?12:0)>Length)throw new InvalidDataException("Invalid TTC face count/header.");
        // Explicit fonts keep strict collection validation. For an
        // installed file, each reader validates its selected face independently.
        if(bytes is not null||snapshot is not null)
            for(int i=0;i<count;i++)if(U32(12+i*4)>Length-12)throw new InvalidDataException("Invalid TTC face offset.");
        if(version==0x20000)
        {
            int p=12+(int)count*4;uint tag=U32(p),length=U32(p+4),offset=U32(p+8);
            if(tag==0?(length!=0||offset!=0):(tag!=0x44534947||offset>Length||length>Length-offset))throw new InvalidDataException("Invalid TTC signature directory.");
        }
        return (int)count;
    }
}

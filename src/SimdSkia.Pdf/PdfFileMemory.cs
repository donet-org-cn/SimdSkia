using System.Buffers;
using System.IO.MemoryMappedFiles;

namespace SimdSkia.Pdf;

// Keep offsets and lazy slices of large files without a managed copy of the
// entire PDF. Only ReadOnlyMemory is exposed to the parser.
internal sealed unsafe class PdfFileMemory : MemoryManager<byte>
{
    private readonly MemoryMappedViewAccessor view;
    private readonly int length;
    private byte* pointer;

    internal PdfFileMemory(FileStream source)
    {
        length=checked((int)source.Length);
        using var file=MemoryMappedFile.CreateFromFile(source,null,0,MemoryMappedFileAccess.Read,HandleInheritability.None,true);
        view=file.CreateViewAccessor(0,length,MemoryMappedFileAccess.Read);
        pointer=(byte*)view.SafeMemoryMappedViewHandle.DangerousGetHandle()+view.PointerOffset;
    }
    public override Span<byte> GetSpan()
    {
        ObjectDisposedException.ThrowIf(pointer==null,this);
        return new(pointer,length);
    }
    public override MemoryHandle Pin(int elementIndex=0)
    {
        if ((uint)elementIndex>length) throw new ArgumentOutOfRangeException(nameof(elementIndex));
        ObjectDisposedException.ThrowIf(pointer==null,this);
        bool added=false;
        view.SafeMemoryMappedViewHandle.DangerousAddRef(ref added);
        return new(pointer+elementIndex,pinnable:this);
    }
    public override void Unpin() => view.SafeMemoryMappedViewHandle.DangerousRelease();
    protected override void Dispose(bool disposing)
    {
        if (pointer==null) return;
        pointer=null;
        view.Dispose();
    }
}

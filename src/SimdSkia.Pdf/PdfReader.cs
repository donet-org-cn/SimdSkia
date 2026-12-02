using SkiaSharp;

namespace SimdSkia.Pdf;

/// <summary>Optional managed PDF reader. Page numbers start at one. Each reader serializes rendering.</summary>
public sealed class PdfReader : IDisposable
{
    private const int InputLimit = 256 * 1024 * 1024;
    private readonly object gate = new();
    private PdfObjects? objects;
    private readonly PdfRenderResources resources = new();
    private readonly IDisposable? backing;
    private PdfReader(ReadOnlyMemory<byte> bytes, string? password, IDisposable? backing = null)
    {
        this.backing = backing;
        try { objects = new(bytes, password); GC.KeepAlive(backing); }
        catch { backing?.Dispose(); throw; }
    }
    public static PdfReader Open(string path, string? password = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        using var input = File.OpenRead(path);
        ValidateLength(input.Length);
        if (input.Length >= 1024 * 1024 && !OperatingSystem.IsBrowser())
        {
            var mapping = new PdfFileMemory(input);
            return new(mapping.Memory, password, mapping);
        }
        var bytes = GC.AllocateUninitializedArray<byte>((int)input.Length);
        input.ReadExactly(bytes);
        return new(bytes, password);
    }
    public static PdfReader Open(byte[] bytes, string? password = null)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        ValidateLength(bytes.Length);
        return new(bytes, password);
    }
    private static void ValidateLength(long n)
    {
        if (n > InputLimit) throw new NotSupportedException("PDF input exceeds the 256 MiB input budget.");
    }
    private PdfObjects Objects => objects ?? throw new ObjectDisposedException(nameof(PdfReader));
    public int PageCount { get { lock (gate) return Objects.Pages.Count; } }
    public RenderedPdfPage RenderPage(int pageNumber, float dpi = 96)
    {
        if (!float.IsFinite(dpi) || dpi <= 0) throw new ArgumentOutOfRangeException(nameof(dpi));
        lock (gate)
        {
            var doc = Objects;
            if ((uint)(pageNumber - 1) >= doc.Pages.Count) throw new ArgumentOutOfRangeException(nameof(pageNumber));
            try { return PdfPageRenderer.Render(doc, resources, doc.Pages[pageNumber - 1], dpi); }
            finally { GC.KeepAlive(backing); }
        }
    }
    public void Dispose()
    {
        lock (gate) { if (objects is null) return; objects = null; resources.Dispose(); backing?.Dispose(); }
    }
}

public sealed class RenderedPdfPage(SKBitmap bitmap, double width, double height) : IDisposable
{
    public SKBitmap Bitmap { get; } = bitmap;
    public double WidthPoints { get; } = width;
    public double HeightPoints { get; } = height;
    public void Dispose() => Bitmap.Dispose();
}

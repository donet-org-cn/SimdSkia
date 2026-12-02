using SimdSkia.Cpu;

namespace SimdSkia.Avalonia;

// The group keeps its logical coordinate space for clips and nested layers.
// Allocate backing pixels only where commands actually draw. Bounds supplied
// to PushOpacity are hints and cannot be used to clip subsequent draws.
internal sealed class CpuOpacityLayer : ICanvasBackend
{
    private PixelBuffer logical = null!;
    private PixelBuffer? pixels;
    private RasterCanvas? renderer;
    private CoverageClip? sourceClip, localClip;
    private int left, top;

    internal void Open(PixelBuffer surface) => logical = surface;

    public void Execute(in DrawingCommand command) => Draw(command, new(0,0,logical.Width,logical.Height));

    internal void Draw(in DrawingCommand command, RectF area)
    {
        if (area.IsEmpty)
        {
            if (!command.Transform.IsAffine || !command.Transform.IsFinite)
                throw new NotSupportedException("Drawing requires a finite affine transform.");
            if (command.Image is { } image)
            {
                image.ThrowIfDisposed();
                RasterCanvas.ValidateImageSource(command,image);
            }
            return;
        }
        int x0=(int)MathF.Floor(area.Left), y0=(int)MathF.Floor(area.Top);
        int x1=(int)MathF.Ceiling(area.Right), y1=(int)MathF.Ceiling(area.Bottom);
        if (pixels is null || x0<left || y0<top || x1>left+pixels.Width || y1>top+pixels.Height)
            Grow(x0,y0,x1,y1);

        renderer!.Execute(command with
        {
            Transform = Translate(command.Transform),
            Clip = command.Clip is { } clip ? Offset(clip,-left,-top) : null,
            CoverageClip = TranslateClip(command.CoverageClip),
            ShaderTransform = command.ShaderTransform is { } shader ? Translate(shader) : null,
            ImageFilterTransform = command.ImageFilterTransform is { } filter ? Translate(filter) : null
        });
    }

    internal static RectF Offset(RectF area,int dx,int dy) =>
        new(area.Left+dx,area.Top+dy,area.Right+dx,area.Bottom+dy);

    private Matrix3 Translate(Matrix3 matrix) => matrix with { M02=matrix.M02-left,M12=matrix.M12-top };

    private CoverageClip? TranslateClip(CoverageClip? clip)
    {
        if (!ReferenceEquals(clip,sourceClip))
        {
            sourceClip=clip;
            localClip=clip?.Offset(-left,-top);
        }
        return localClip;
    }

    private void Grow(int x0,int y0,int x1,int y1)
    {
        if (pixels is { } old)
        {
            Expand(left,old.Width,logical.Width,ref x0,ref x1);
            Expand(top,old.Height,logical.Height,ref y0,ref y1);
        }
        var replacement=PixelBuffer.Rent(x1-x0,y1-y0,logical.Format);
        RasterCanvas next;
        try
        {
            if (pixels is not null)
            {
                int offset=(left-x0)*pixels.BytesPerPixel;
                for (int row=0;row<pixels.Height;row++)
                    pixels.GetRowSpan(row).CopyTo(replacement.GetRowSpan(top-y0+row)[offset..]);
            }
            next=new RasterCanvas(replacement);
        }
        catch { replacement.Dispose(); throw; }
        renderer?.Dispose();
        pixels?.Dispose();
        pixels=replacement;
        renderer=next;
        if (left!=x0 || top!=y0) sourceClip=localClip=null;
        left=x0;
        top=y0;
    }

    private static void Expand(int oldStart,int oldLength,int limit,ref int start,ref int end)
    {
        int oldEnd=oldStart+oldLength;
        if (start>=oldStart && end<=oldEnd) { start=oldStart;end=oldEnd;return; }
        bool before=start<oldStart;
        start=Math.Min(start,oldStart);
        end=Math.Max(end,oldEnd);
        int width=Math.Min(limit,Math.Max(end-start,oldLength+Math.Max(16,oldLength/2)));
        start=Math.Clamp(before ? end-width : start,0,limit-width);
        end=start+width;
    }

    internal PixelBuffer? TakePixels(out int x,out int y)
    {
        x=left;y=top;
        var result=pixels;
        pixels=null;
        return result;
    }

    internal PixelBuffer GetWritablePixels(RectF area, out int x, out int y)
    {
        int x0 = (int)MathF.Floor(area.Left), y0 = (int)MathF.Floor(area.Top);
        int x1 = (int)MathF.Ceiling(area.Right), y1 = (int)MathF.Ceiling(area.Bottom);
        if (pixels is null || x0 < left || y0 < top || x1 > left + pixels.Width || y1 > top + pixels.Height)
            Grow(x0, y0, x1, y1);
        x = left;
        y = top;
        return pixels!;
    }

    public void Flush() => renderer?.Flush();
    public void Dispose()
    {
        renderer?.Dispose();
        pixels?.Dispose();
        logical=null!;
        renderer=null;
        pixels=null;
        sourceClip=localClip=null;
        left=top=0;
    }
}

#if OCTOPUS_SIMDSKIA_TEST
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SimdSkia.Cpu;
using SimdSkia.Imaging;

namespace Octopus.App.Files.Images;

internal static class ManagedAnimationPreview
{
    internal static bool TryDecode(byte[] encoded, out ImageAnimation? animation)
    {
        animation = null;
        var info = ImageProbe.TryRead(encoded);
        if (info?.Format is not (ImageFormat.Gif or ImageFormat.WebP)) return false;
        if (info.Width <= 0 || info.Height <= 0 || info.Pixels > ImageDecoders.MaxAnimationBytes / 4) return true;
        var kept = ImageDecoders.Fit(info.Width, info.Height, ImageDecoders.MaxAnimationSide);
        bool shrink = kept != new PixelSize(info.Width, info.Height);

        List<Bitmap>? bitmaps = null;
        try
        {
            using var frames = ImageCodec.OpenFrames(encoded);
            int count = frames.FrameCount;
            if (count < 2 || count > ImageDecoders.MaxFrames ||
                (long)kept.Width * kept.Height * 4 * count > ImageDecoders.MaxAnimationBytes)
                return true;

            bitmaps = new(count);
            var durations = new TimeSpan[count];
            using var small = shrink ? SimdSkia.PixelBuffer.Rent(kept.Width, kept.Height) : null;
            using var canvas = small is null ? null : new RasterCanvas(small);
            for (int i = 0; i < count; i++)
            {
                var frame = frames.GetFrameInfo(i);
                if (frame.Width != info.Width || frame.Height != info.Height) return false;
                using var pixels = frames.DecodeFrame(i);
                if (canvas is not null)
                    canvas.Execute(new SimdSkia.DrawingCommand(SimdSkia.CommandKind.DrawImage, new(0, 0, kept.Width, kept.Height),
                        SimdSkia.Matrix3.Identity, new(new(255,255,255,255), SimdSkia.CompositeMode.Source))
                    { Image = pixels, ImageSource = new(0, 0, pixels.Width, pixels.Height), Sampling = SimdSkia.ImageSampling.Bilinear });
                var output = small ?? pixels;
                using var pin = output.Pin();
                bitmaps.Add(new Bitmap(shrink ? PixelFormats.Bgra8888 : PixelFormats.Rgba8888,
                    shrink ? AlphaFormat.Premul : AlphaFormat.Unpremul, pin.Address, kept, new Vector(96, 96), output.RowBytes));
                durations[i] = frame.Duration is { } delay && delay >= TimeSpan.FromMilliseconds(20)
                    ? delay : TimeSpan.FromMilliseconds(100);
            }
            int repetitions = frames.LoopCount switch { null => 0, 0 => -1, int plays => plays - 1 };
            animation = new(bitmaps, durations, repetitions, shrink ? new PixelSize(info.Width, info.Height) : null);
            bitmaps = null;
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            return false;
        }
        finally
        {
            if (bitmaps is not null)
                foreach (var bitmap in bitmaps) bitmap.Dispose();
        }
    }
}
#endif

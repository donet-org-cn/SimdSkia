using Avalonia.Platform;
using Avalonia.Platform.Surfaces;
using SimdSkia.Gpu.Direct2D;

namespace SimdSkia.Avalonia;

internal sealed class WindowsGpuContextFactory(GpuPreference? preference, bool fallback,
    SimdSkiaGpuTextMode textMode, SimdSkiaGpuPresentation presentation) : IRenderContextFactory
{
    // Public options delegates can also be called outside an Avalonia compositor.
    internal IRenderTarget CreatePreferred(IPlatformGraphicsContext? graphics, IReadOnlyList<IPlatformRenderSurface> surfaces)
        => GpuPreferredTarget.Create(graphics, surfaces, preference!);
    internal IRenderTarget CreateNative(INativePlatformHandleSurface surface) => new NativeWindowTarget(surface, fallback, textMode);
    internal ICanvasBackend CreateFramebuffer(PixelBuffer pixels) => new WindowGpuCanvas(pixels, SimdSkiaGpuBackend.Direct2D, fallback, textMode: textMode);

    public RenderContext CreateContext(IPlatformGraphicsContext? graphics)
    {
        var device = new Direct2DRenderDevice();
        if (preference is not null)
            return new(preferredFactory: (context, surfaces) => GpuPreferredTarget.Create(context, surfaces, preference, device),
                graphics: graphics, resources: device);
        if (presentation == SimdSkiaGpuPresentation.NativeSwapchain)
            return new(nativeFactory: surface => new NativeWindowTarget(surface, fallback, textMode, device), resources: device);
        return new(backendFactory: pixels => new WindowGpuCanvas(pixels, SimdSkiaGpuBackend.Direct2D, fallback,
            textMode: textMode, direct2DDevice: device), resources: device);
    }
}

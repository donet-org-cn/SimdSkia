namespace SimdSkia.Gpu.Direct2D;

// Only the D3D11 device is shared. Each canvas owns its D2D drawing context,
// textures, completion events and swap chain.
internal sealed class Direct2DRenderDevice : IDisposable
{
    private readonly Lock gate = new();
    private nint device;
    private int renderThread;
    private bool disposed;

    internal nint Acquire()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            int thread = Environment.CurrentManagedThreadId;
            if (device != 0)
            {
                // D3D11 immediate-context commands must stay on one render thread.
                if (renderThread != thread) return D2DNative.CreateDevice();
                if (D2DNative.DeviceRemovedReason(device) >= 0) return D2DNative.Retain(device);
                D2DNative.Release(ref device);
            }
            device = D2DNative.CreateDevice();
            renderThread = thread;
            return D2DNative.Retain(device);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            D2DNative.Release(ref device);
        }
    }
}

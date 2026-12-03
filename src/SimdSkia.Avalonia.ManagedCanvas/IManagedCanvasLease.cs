using SkiaSharp;

namespace SimdSkia.Avalonia;

/// <summary>Available on a SimdSkia drawing context configured with UseManagedCanvasLease.</summary>
public interface IManagedCanvasLeaseFeature
{
    IManagedCanvasLease Lease();
}

/// <summary>A synchronous lease on the current target, including its transform and clips.
/// Dispose in the draw callback before resuming Avalonia drawing.</summary>
public interface IManagedCanvasLease : IDisposable
{
    SKCanvas SkCanvas { get; }
    SKSurface SkSurface { get; }
    double CurrentOpacity { get; }
}

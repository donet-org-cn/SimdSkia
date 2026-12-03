using System.Runtime.InteropServices;
using Avalonia;

namespace SimdSkia.Avalonia;

// The Win32 software host paces both framebuffer and Direct2D windows using
// SleepLoopRenderTimer. A 16 ms timed wait can take two coarse Windows ticks.
internal sealed partial class WindowsFramePacing : IDisposable
{
    private const int BurstIntervalMs = 50, IdleTimeoutMs = 150;
    private readonly Lock gate = new();
    private Timer? timer;
    private long lastFrame;
    private bool seenFrame, active, disabled;

    internal static WindowsFramePacing? ForCurrentHost() => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)
        ? AvaloniaLocator.Current.GetService<WindowsFramePacing>() : null;

    internal bool IsActive { get { lock (gate) return active; } }

    internal void Presented()
    {
        lock (gate)
        {
            if (disabled) return;
            long now = Environment.TickCount64;
            bool burst = seenFrame && now - lastFrame <= BurstIntervalMs;
            lastFrame = now;
            seenFrame = true;
            if (active || !burst) return;
            if (timer is null)
            {
                using var flow = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
                timer = new Timer(static state => ((WindowsFramePacing)state!).CheckIdle(), this, Timeout.Infinite, Timeout.Infinite);
            }
            try { active = timeBeginPeriod(1) == 0; }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            if (active) timer.Change(IdleTimeoutMs, Timeout.Infinite);
            else disabled = true;
        }
    }

    private void CheckIdle()
    {
        lock (gate)
        {
            if (!active) return;
            long remaining = IdleTimeoutMs - (Environment.TickCount64 - lastFrame);
            if (remaining > 0) timer!.Change((int)remaining, Timeout.Infinite);
            else Release();
        }
    }

    private void Release()
    {
        if (!active) return;
        timeEndPeriod(1);
        active = false;
    }

    public void Dispose()
    {
        lock (gate)
        {
            disabled = true;
            Release();
            timer?.Dispose();
            timer = null;
        }
    }

    [LibraryImport("winmm.dll")] private static partial uint timeBeginPeriod(uint period);
    [LibraryImport("winmm.dll")] private static partial uint timeEndPeriod(uint period);
}

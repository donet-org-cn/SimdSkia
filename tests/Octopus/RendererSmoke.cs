using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Rendering.SceneGraph;
#if OCTOPUS_MANAGED_DRAWING
using ISkiaSharpApiLeaseFeature = SimdSkia.Avalonia.IManagedCanvasLeaseFeature;
#else
using Avalonia.Skia;
#endif
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Agents;
using Octopus.App.Composition;
using Octopus.App.Settings;
using Octopus.App.Shell;
using Octopus.Core.Agents;
using Octopus.Core.Terminals;
using Octopus.Terminal;
using Octopus.Terminal.Avalonia;
using Octopus.Updates;
using SkiaSharp;
using TKCode.Terminal.Avalonia;
#if OCTOPUS_SIMDSKIA_TEST
using SimdSkia.Avalonia;
#endif

namespace Octopus.App;

internal static class RendererSmoke
{
    private static bool s_started;
    private static string s_output = "";
    private static int s_leaseCalls;
    private static int s_leaseAvailable;

    internal static void Configure()
    {
        var output = Environment.GetEnvironmentVariable("OCTOPUS_RENDER_SMOKE_OUTPUT");
        if (string.IsNullOrEmpty(output)) return;
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OCTOPUS_DATA_DIR")))
        {
            throw new InvalidOperationException("Renderer smoke test requires an isolated data folder.");
        }

        s_output = Directory.CreateDirectory(output).FullName;
        Plugins.PluginStartup.AutoStart = false;
        AppHost.ConfigureOverrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IAgentScanner, EmptyAgentScanner>());
            services.Replace(ServiceDescriptor.Singleton<Octopus.Platform.IWindowGlass, Octopus.Platform.NoWindowGlass>());
            services.Replace(ServiceDescriptor.Singleton(new UpdateOptions { CurrentVersion = null, IsDevelopment = true }));
            services.Replace(ServiceDescriptor.Singleton(new StarPrompt.StarPromptOptions { AutoStart = false }));
            services.Replace(ServiceDescriptor.Singleton(new CoWorkPrompt.CoWorkPromptOptions { AutoStart = false }));
            services.Replace(ServiceDescriptor.Singleton(new Services.Workspaces.WorkspaceCleanupOptions { AutoStart = false }));
        };
        _ = Window.WindowOpenedEvent.AddClassHandler<Window>((window, args) =>
        {
            if (window is MainWindow && !s_started)
            {
                s_started = true;
                _ = RunAsync(window);
            }
        });
    }

    private static async Task RunAsync(Window main)
    {
        try
        {
            await Task.Delay(1400);
            Record(FormattableString.Invariant($"runtime={(RuntimeFeature.IsDynamicCodeSupported ? "JIT" : "AOT")} window={main.Bounds.Width}x{main.Bounds.Height} scale={main.RenderScaling}"));
#if OCTOPUS_SIMDSKIA_TEST
            CheckAnimationPreviews();
#endif
            Save(main, "main");
            RecordBackend("main");

            await ResizeMainAsync(main);
            Save(main, "main-resized");

            long settingsOpen = Stopwatch.GetTimestamp();
            var settingsStart = settingsOpen;
            var settings = new SettingsView { InitialSection = "general" };
            RecordElapsed("settings-constructor", settingsStart);
            settingsStart = Stopwatch.GetTimestamp();
            var settingsHost = Show(settings, 960, 690);
            RecordElapsed("settings-show", settingsStart);
            try
            {
                settingsStart = Stopwatch.GetTimestamp();
                await WaitAsync(() => settings.IsLoaded, "settings view load");
                RecordElapsed("settings-loaded", settingsStart);
                settingsStart = Stopwatch.GetTimestamp();
                await Task.Delay(250);
                RecordElapsed("settings-dispatcher-delay", settingsStart);
                RecordElapsed("settings-open-through-dispatch", settingsOpen);
                Save(settingsHost, "settings");
                Save(settingsHost, "settings-repeat");
                Record("settings=loaded");
            }
            finally
            {
                settingsHost.Close();
            }

            await CheckTerminalAsync();
            var leaseHost = Show(new LeaseProbe(), 220, 140);
            try
            {
                await Task.Delay(300);
                Save(leaseHost, "lease");
                if (Volatile.Read(ref s_leaseCalls) == 0)
                {
                    throw new InvalidOperationException("Immediate draw operation was never called.");
                }
                Record(FormattableString.Invariant($"skiaLeaseAvailable={Volatile.Read(ref s_leaseAvailable) > 0} drawCalls={Volatile.Read(ref s_leaseCalls)}"));
            }
            finally
            {
                leaseHost.Close();
            }

            await CheckEffectsAsync();
#if OCTOPUS_MANAGED_DRAWING
            await ManagedMediaSmoke.RunAsync(s_output);
            Record("managed-media=SVG, Mermaid, thumbnails, Lottie, scaled GIF and WebP");
#endif
            RecordBackend("end");
            Record("complete");
        }
        catch (Exception e)
        {
            Record(e.ToString());
            Environment.ExitCode = 1;
        }
        finally
        {
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime life)
            {
                life.Shutdown(Environment.ExitCode);
            }
        }
    }

    private static async Task ResizeMainAsync(Window main)
    {
#if OCTOPUS_SIMDSKIA_TEST
        // Subscribe before the size change. A settled window can legitimately
        // present no further frames if its retained visual content is unchanged.
        SimdSkiaDiagnostics.CapturePresentedFrames = true;
        try
        {
#endif
            // Octopus remembers its window size between runs with the same data directory.
            var size = Math.Abs(main.Bounds.Width - 1040) < 4 ? new Size(1080, 700) : new Size(1040, 680);
            main.Width = size.Width;
            main.Height = size.Height;
            await WaitAsync(() => Math.Abs(main.Bounds.Width - size.Width) < 4, "main window resize");
            await Task.Delay(300);
#if OCTOPUS_SIMDSKIA_TEST
            PixelSize expected = PixelSize.FromSize(main.ClientSize, main.RenderScaling);
            long inspected = -1;
            PixelSize actual = default;
            try
            {
                await WaitAsync(() =>
                {
                    long count = SimdSkiaDiagnostics.FramesPresented;
                    if (count != inspected)
                    {
                        using var frame = SimdSkiaDiagnostics.GetLastPresentedFrame();
                        if (frame is not null)
                        {
                            inspected = count;
                            actual = new PixelSize(frame.Width, frame.Height);
                        }
                    }
                    return actual == expected;
                }, "resized window presentation");
            }
            finally { Record($"resize actual={actual.Width}x{actual.Height} expected={expected.Width}x{expected.Height}"); }
        }
        finally { SimdSkiaDiagnostics.CapturePresentedFrames = false; }
#endif
    }

    private static async Task CheckTerminalAsync()
    {
        var factory = new ProbeConnection();
        var terminal = new TerminalControl { EnableShellIntegration = false };
        var window = Show(terminal, 760, 320);
        try
        {
            terminal.Start(new LaunchSpec("render-fixture", [], null, new Dictionary<string, string>()), factory);
            var text = "\u001b[31m已成功生成。\u001b[0m\r\n0 个警告\r\n" +
                string.Concat(Enumerable.Range(0, 64).Select(i => FormattableString.Invariant($"fixture-line-{i:D2}\r\n"))) +
                "\u001b[32mPS fixture> DONE\u001b[0m";
            foreach (var b in Encoding.UTF8.GetBytes(text))
            {
                factory.Output.Writer.TryWrite(new[] { b });
            }

            await WaitAsync(() => terminal.ReadScreenText().Contains("PS fixture> DONE", StringComparison.Ordinal), "terminal output");
            var view = terminal.GetVisualDescendants().OfType<TerminalView>().Single();
            var scrollBar = terminal.GetVisualDescendants().OfType<ScrollBar>().Single();
            await WaitAsync(() => scrollBar.IsVisible && scrollBar.Maximum > 0, "terminal scrollbar");
            await Task.Delay(220);
            Save(window, "terminal");
            scrollBar.Value = 0;
            await WaitAsync(() => view.Snapshot is { } frame &&
                frame.Rows.Any(row => string.Concat(Enumerable.Range(0, row.Cells.Length).Select(row.TextAt)).Contains("已成功生成。", StringComparison.Ordinal)), "terminal history in Chinese");
            await Task.Delay(220);
            Save(window, "terminal-history");
            Record("terminal=ANSI output, UTF-8 split across chunks, visible history scrolled to first line");
        }
        finally
        {
            await terminal.CloseAsync();
            window.Close();
        }
    }

    private static async Task CheckEffectsAsync()
    {
        string fixture = Path.Combine(s_output, "mascot-fixture.json");
        File.WriteAllText(fixture, """
            {"v":"5.7.4","fr":30,"ip":0,"op":60,"w":80,"h":80,"layers":[{"ty":4,"ind":1,"ip":0,"op":60,"st":0,"ks":{"o":{"k":100},"r":{"k":0},"p":{"a":1,"k":[{"t":0,"s":[16,40,0],"e":[62,40,0],"o":{"x":0.33,"y":0.33},"i":{"x":0.67,"y":0.67}},{"t":30,"s":[62,40,0]}]},"a":{"k":[0,0,0]},"s":{"k":[100,100,100]}},"shapes":[{"ty":"el","p":{"k":[0,0]},"s":{"k":[23,23]}},{"ty":"fl","c":{"k":[1,0.05,0.5,1]},"o":{"k":100}}]}]}
            """);
        Plugins.PluginThemes.InstallRendererSmokeTheme(fixture);
        var panel = new Canvas { Background = Brushes.White };
        void Place(Control c, double x, double y)
        {
            Canvas.SetLeft(c, x);
            Canvas.SetTop(c, y);
            panel.Children.Add(c);
        }
        for (int row = 0; row < 8; row++)
            for (int col = 0; col < 14; col++)
                Place(new Border { Width = 12, Height = 12, Background = ((row + col) % 2 == 0 ? Brushes.Black : Brushes.White) }, 8 + col * 12, 8 + row * 12);
        var glass = new Appearance.ThemeGlassBackdrop { Width = 130, Height = 72, CornerRadius = 12, BlurSigma = 6, SheenOpacity = 0 };
        var mascot = new Appearance.ThemeMascotOverlay { Width = 120, Height = 70 };
        var slider = new Common.SteppedPillSlider { Width = 340, Height = 74, Labels = ["1", "2", "3", "4"], EnableMaxAfterburner = true, SelectedIndex = 3 };
        TKCode.Arc.Motion.ArcMotion.SetLevel(slider, TKCode.Arc.Motion.ArcMotionLevel.Full);
        Place(glass, 24, 20);
        Place(mascot, 202, 70);
        Place(slider, 26, 150);
        glass.IsVisible = mascot.IsVisible = slider.IsVisible = false;
        var window = Show(panel, 411, 245);
        window.Resources[TKCode.Arc.DesignTokens.ArcDesignTokenKind.MotionMode] = "full";
        try
        {
            await Task.Delay(180);
            Save(window, "effects-off");
            glass.IsVisible = mascot.IsVisible = slider.IsVisible = true;
            await Task.Delay(180);
            slider.SetSmokeFrame();
            mascot.SetSmokeFrame(0);
            await CaptureEffectAsync("effects-on");
            mascot.SetSmokeFrame(1);
            glass.SheenOpacity = 1;
            await CaptureEffectAsync("effects-next");
            Record("effects=Octopus ThemeGlassBackdrop, ThemeMascotOverlay, SteppedPillSlider");
        }
        finally { window.Close(); }

        async Task CaptureEffectAsync(string name)
        {
#if OCTOPUS_SIMDSKIA_TEST
            SimdSkiaDiagnostics.CapturePresentedFrames = true;
            try
            {
                long frames = SimdSkiaDiagnostics.FramesPresented;
                panel.InvalidateVisual(); glass.InvalidateVisual(); mascot.InvalidateVisual(); slider.InvalidateVisual();
                await WaitAsync(() => SimdSkiaDiagnostics.FramesPresented > frames && HasFixtureFrame(), "presented effects");
                using var frame = SimdSkiaDiagnostics.GetLastPresentedFrame()!;
                File.WriteAllBytes(Path.Combine(s_output, name + "-presented.png"), SimdSkia.Imaging.PngCodec.Encode(frame));
            }
            finally { SimdSkiaDiagnostics.CapturePresentedFrames = false; }
            bool HasFixtureFrame()
            {
                using var frame = SimdSkiaDiagnostics.GetLastPresentedFrame();
                return frame is not null && Math.Abs(frame.Width - window.Bounds.Width * window.RenderScaling) <= 1 &&
                    Math.Abs(frame.Height - window.Bounds.Height * window.RenderScaling) <= 1;
            }
#else
            await Task.Delay(100);
#endif
            Save(window, name);
        }
    }

    private static Window Show(Control content, int width, int height)
    {
        var window = new Window { Width = width, Height = height, Content = content, ShowInTaskbar = false };
        window.Show();
        return window;
    }

    private static async Task WaitAsync(Func<bool> predicate, string description)
    {
        for (int i = 0; i < 100; i++)
        {
            if (predicate()) return;
            await Task.Delay(40);
        }
        throw new InvalidOperationException("Timed out: " + description);
    }

    private static void Save(Window window, string name)
    {
        var width = (int)Math.Round(window.Bounds.Width);
        var height = (int)Math.Round(window.Bounds.Height);
        var beforeCreate = GC.GetAllocatedBytesForCurrentThread();
        using var bitmap = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
        var afterCreate = GC.GetAllocatedBytesForCurrentThread();
#if OCTOPUS_SIMDSKIA_TEST
        bool profile = Environment.GetEnvironmentVariable("SIMD_SKIA_PROFILE") == "1" && name.StartsWith("settings", StringComparison.Ordinal);
        var before = profile ? SimdSkiaDiagnostics.GetDrawingTimings() : null;
        long allocation = GC.GetAllocatedBytesForCurrentThread();
#endif
        var drawStart = Stopwatch.GetTimestamp();
        bitmap.Render(window);
        long drawEnd = Stopwatch.GetTimestamp();
        var afterRender = GC.GetAllocatedBytesForCurrentThread();
#if OCTOPUS_SIMDSKIA_TEST
        if (before != null)
        {
            long allocated = GC.GetAllocatedBytesForCurrentThread() - allocation;
            foreach (var item in SimdSkiaDiagnostics.GetDrawingTimings())
            {
                var old = before.GetValueOrDefault(item.Key);
                Record(FormattableString.Invariant($"profile {name} {item.Key} calls={item.Value.Calls-old.Calls} ms={item.Value.Milliseconds-old.Milliseconds:F3}"));
            }
            Record(FormattableString.Invariant($"profile {name} allocated={allocated}"));
        }
#endif
        Record(FormattableString.Invariant($"timing {name}-render={Stopwatch.GetElapsedTime(drawStart,drawEnd).TotalMilliseconds:F2} ms"));
        if (name.StartsWith("settings", StringComparison.Ordinal))
            Record(FormattableString.Invariant($"allocation {name} create={afterCreate-beforeCreate} render={afterRender-afterCreate}"));
        var encodeStart = Stopwatch.GetTimestamp();
        bitmap.Save(Path.Combine(s_output, name + ".png"), PngBitmapEncoderOptions.Default);
        RecordElapsed(name + "-encode", encodeStart);
        Record(FormattableString.Invariant($"capture={name} {width}x{height}"));
    }

    private static void RecordElapsed(string step, long start) =>
        Record(FormattableString.Invariant($"timing {step}={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms"));

    private static void RecordBackend(string stage)
    {
#if OCTOPUS_SIMDSKIA_TEST
        var statistics = SimdSkiaGpuDiagnostics.GetStatistics();
        Record(FormattableString.Invariant($"{stage} renderer={SimdSkiaGpuDiagnostics.SelectedRenderer} device={statistics.Device} softwarePresents={SimdSkiaDiagnostics.FramesPresented} submitted={SimdSkiaGpuDiagnostics.NativeSubmittedFrames} completed={SimdSkiaGpuDiagnostics.NativeCompletedFrames} GPU={statistics.GpuCommands} fallback={statistics.CpuFallbackCommands} initFailure={SimdSkiaGpuDiagnostics.LastInitializationFailure}"));
#else
        Record(stage + " renderer=Avalonia.Skia");
#endif
    }

#if OCTOPUS_SIMDSKIA_TEST
    internal static unsafe void CheckAnimationPreviews()
    {
        // Two 4x4 lossless frames, with different durations and finite loop counts.
        foreach (string encoded in new[]
        {
            "R0lGODlhBAAEAIEAAP8AAAAAAAAAAAAAACH/C05FVFNDQVBFMi4wAwECAAAh+QQAAwAAACwAAAAABAAEAAAICQABCBxIsCCAgAAh+QQBBwABACwAAAAABAAEAIEA/wAAAAAAAAAAAAAICQABCBxIsCCAgAA7",
            "UklGRoQAAABXRUJQVlA4WAoAAAACAAAAAwAAAwAAQU5JTQYAAAAAAAAAAgBBTk1GKAAAAAAAAAAAAAMAAAMAAB4AAAJWUDhMDwAAAC8DwAAABxD9j/4HIqL/AQBBTk1GKAAAAAAAAAAAAAMAAAMAAEYAAABWUDhMDwAAAC8DwAAAB9D/iP4HIqL/AQA="
        })
        {
            byte[] bytes = Convert.FromBase64String(encoded);
            using var data = SKData.CreateCopy(bytes);
            using var native = SKCodec.Create(data) ?? throw new InvalidOperationException("Codec rejected its fixture.");
            if (!Files.Images.ManagedAnimationPreview.TryDecode(bytes, out var managed) || managed is null)
                throw new InvalidOperationException("Managed animation decoder declined its fixture.");
            foreach (var bitmap in managed.Frames) bitmap.Dispose();
            var preview = Files.Images.ImageDecoders.DecodeAnimation(bytes)
                ?? throw new InvalidOperationException("Octopus did not load its animation preview.");
            try
            {
                if (preview.Frames.Count != 2 || preview.Repetitions != (bytes[0] == (byte)'G' ? 2 : 1) ||
                    !preview.Durations.Select(t => t.TotalMilliseconds).SequenceEqual(new double[] { 30, 70 }) ||
                    preview.Repetitions != native.RepetitionCount || preview.Frames.Count != native.FrameCount ||
                    !preview.Durations.Select(t => t.TotalMilliseconds).SequenceEqual(native.FrameInfo.Select(f => (double)f.Duration)))
                    throw new InvalidOperationException($"Animation timing differs from Skia for {native.EncodedFormat}: {preview.Repetitions} vs {native.RepetitionCount} repetitions.");
                var rgba = new byte[4 * 4 * 4];
                for (int i = 0; i < preview.Frames.Count; i++)
                {
                    fixed (byte* address = rgba) preview.Frames[i].CopyPixels(default, (nint)address, rgba.Length, 16);
                    for (int p = 0; p < rgba.Length; p += 4)
                        if (rgba[p] != (i == 0 ? 255 : 0) || rgba[p + 1] != (i == 1 ? 255 : 0) ||
                            rgba[p + 2] != 0 || rgba[p + 3] != 255)
                            throw new InvalidOperationException($"Wrong {native.EncodedFormat} pixels on frame {i}.");
                }
            }
            finally { foreach (var frame in preview.Frames) frame.Dispose(); }
        }
        Record("animation-previews=managed GIF and WebP pixels, timing and loop count");
    }
#endif
    private static void Record(string line) => File.AppendAllText(Path.Combine(s_output, "smoke.txt"), line + Environment.NewLine);

    private sealed class LeaseProbe : Control
    {
        public override void Render(DrawingContext context)
        {
            var rect = new Rect(Bounds.Size);
            context.DrawRectangle(Brushes.RoyalBlue, null, rect);
            context.Custom(new LeaseDrawOp(rect));
        }
    }

    private sealed class LeaseDrawOp(Rect bounds) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);
        public bool HitTest(Point p) => false;
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            Interlocked.Increment(ref s_leaseCalls);
            if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } feature) return;
            Interlocked.Increment(ref s_leaseAvailable);
            using var lease = feature.Lease();
            using var paint = new SKPaint { Color = SKColors.LimeGreen };
            lease.SkCanvas.DrawRect(30, 28, 160, 84, paint);
        }
    }

    private sealed class EmptyAgentScanner : IAgentScanner
    {
        public AgentScanResult Current { get; } = new();
        public bool IsScanning => false;
        public event EventHandler? Changed { add { } remove { } }
        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
        public AgentInstallation? Find(string agentId) => null;
    }

    private sealed class ProbeConnection : ITerminalConnectionFactory, ITerminalConnection
    {
        private readonly TaskCompletionSource<TerminalExit> _exit = new();
        internal Channel<byte[]> Output { get; } = Channel.CreateUnbounded<byte[]>();
        public int ProcessId => 1;
        public Task<TerminalExit> Exited => _exit.Task;
        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows) => this;
        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var chunk in Output.Reader.ReadAllAsync(cancellationToken))
            {
                yield return chunk;
            }
        }
        public ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask ResizeAsync(int columns, int rows, int pixelWidth, int pixelHeight) => ValueTask.CompletedTask;
        public ValueTask SignalAsync(TerminalSignal signal) => ValueTask.CompletedTask;
        public ValueTask<string?> GetForegroundProcessNameAsync() => ValueTask.FromResult<string?>(null);
        public ValueTask DisposeAsync()
        {
            Output.Writer.TryComplete();
            _exit.TrySetResult(new TerminalExit(0, null));
            return ValueTask.CompletedTask;
        }
    }
}

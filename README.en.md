# SimdSkia

**Draw images in C# or switch your Avalonia app's rendering backend.**

SimdSkia is a .NET 2D rendering engine that runs without Google's native Skia library. In a console app or service, use `SKCanvas` to draw and save a PNG. In an Avalonia app, change the package references and startup code to switch the renderer while keeping your XAML and view models.

[简体中文](README.md) · English · .NET 10 · [Release 0.1.16](docs/RELEASE-0.1.16.md) · [MIT](LICENSE)

0.1.16 adds an optional managed canvas, SVG document rendering and 2D shape Lottie playback, and improves thumbnail decoding and Windows rendering. [Release notes and benchmarks](docs/RELEASE-0.1.16.md)

## Choose your starting point

| What you want to do | Package to install | Where to start |
| --- | --- | --- |
| Draw and generate a PNG in a .NET app | [SimdSkia](https://www.nuget.org/packages/SimdSkia/0.1.16) | [Run the drawing example](#generate-a-png) |
| Switch the Avalonia renderer on Windows, Linux, or macOS | [SimdSkia.Avalonia.Desktop](https://www.nuget.org/packages/SimdSkia.Avalonia.Desktop/0.1.16) | [Migrate an existing app](#migrate-an-existing-app) · [Run the window example](#run-the-desktop-window-example) |
| Render an Avalonia Android app on the CPU | [SimdSkia.Avalonia.Android](https://www.nuget.org/packages/SimdSkia.Avalonia.Android/0.1.16) | [Set up the Android project](#avalonia-android) |
| Convert pages from an existing PDF to images | [SimdSkia.Pdf](https://www.nuget.org/packages/SimdSkia.Pdf/0.1.16) | [Read and render PDFs](src/SimdSkia.Pdf/README.md) |

If your project directly references multiple `SimdSkia.*` packages, use the same version for each.

## Generate a PNG

Install `SimdSkia` to run this example. It draws a rounded rectangle and a circle on a bitmap, then saves it as a PNG.

```sh
dotnet new console --framework net10.0 -o SimdSkiaDemo
cd SimdSkiaDemo
dotnet add package SimdSkia --version 0.1.16
```

Replace `Program.cs` with the following code. SimdSkia's compatibility layer provides the `SkiaSharp` namespace.

```csharp
using SkiaSharp;

using var bitmap = new SKBitmap(320, 180);
using var canvas = new SKCanvas(bitmap);
canvas.Clear(SKColors.White);

using var paint = new SKPaint { Color = new SKColor(62, 90, 220), IsAntialias = true };
canvas.DrawRoundRect(SKRect.Create(24, 24, 272, 132), 24, 24, paint);
paint.Color = SKColors.White;
canvas.DrawCircle(160, 90, 32, paint);

using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100)
    ?? throw new InvalidOperationException("PNG encoding failed.");
using var output = File.Create("hello-simdskia.png");
png.SaveTo(output);
```

Run `dotnet run` to create `hello-simdskia.png` in the current directory.

### Write an animated GIF frame by frame

Version 0.1.5 adds `GifAnimationWriter`. Pass each rendered `SKBitmap` directly to the writer; you can reuse the same bitmap for each frame.

```csharp
using SimdSkia.Imaging;
using SkiaSharp;

using var output = File.Create("captcha.gif");
using var gif = new GifAnimationWriter(output, 220, 72, loopCount: 3);
using var frame = new SKBitmap(220, 72);
using var canvas = new SKCanvas(frame);
using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
for (int i = 0; i < 4; i++)
{
    canvas.Clear(SKColors.Transparent);
    canvas.DrawCircle(24 + 24 * i, 36, 12, paint);
    gif.AddFrame(frame, TimeSpan.FromMilliseconds(100));
}
gif.Complete();
```

`loopCount` is the total number of plays (`0` means forever; `1` means once). By default the canvas is restored to the background after each frame; you can also keep the frame or restore the previous canvas. GIF has one-bit transparency. For a transparent background across viewers, include transparent pixels in the first frame. Draw text onto an opaque background if you need to preserve smooth, partially transparent edges.

### Choose a Chinese font

Use a static TrueType font with `glyf` outlines and the characters you need, such as [ZCOOL XiaoWei](https://github.com/google/fonts/tree/dac28ca2a883c27a817104b72bfa8d5e7e973954/ofl/zcoolxiaowei), which the tests use. CFF builds of Source Han Sans such as `SourceHanSansCN-Regular.otf` are currently unsupported. The file extension alone does not identify its outline format.

Starting in 0.1.5, drawing falls back to the original outline if a TrueType glyph's hinting instructions fail. This was verified with `actionj.ttf`. The release uses Sdcb.SimdCodecs 2.0.0.

## Avalonia Desktop

### Migrate an existing app

1. Run `dotnet add package SimdSkia.Avalonia.Desktop --version 0.1.16` in your startup project and align your Avalonia packages to the same version. The example uses `12.1.6`.
2. Remove any direct references to `Avalonia.Desktop`, `Avalonia.Skia`, and `Avalonia.Fonts.Inter`. Check whether third-party controls depend on the original Skia backend or `ISkiaSharpApiLeaseFeature`.
3. Add `using SimdSkia.Avalonia;` and replace `.UsePlatformDetect()` with `.UseSimdSkiaDesktop()` in your startup code. Remove `.WithInterFont()` if present.

The current source includes an optional `SimdSkia.Avalonia.SkiaSharpInterop` project for controls using `ISkiaSharpApiLeaseFeature`. Reference it and call `.UseSimdSkiaDesktop(o => o.UseSkiaSharpApiLease())` to enable a native raster `SKCanvas`. Backdrop filters can sample the current layer. GPU windows synchronize their pixels for the lease and resume hardware drawing afterward. This option brings in Avalonia.Skia and native SkiaSharp. Effects requiring a `GRContext` or platform GPU handle still require a native GPU backend providing those handles.

Avalonia 12.2.1 apps can reference `Svg.Controls.Avalonia` 12.2.0 and use `SvgSource.Load` and `SvgImage` to draw SVG through the active backend. The example checks the viewport, a transformed path, transparency and a linear gradient under .NET 11 Native AOT on Windows x64. Avalonia 11.3.23 can display bitmaps from `SimdSkia.Cpu`. The desktop adapter requires Avalonia 12 platform interfaces. [SVG integration example](tests/AvaloniaSvg/Program.cs)

Custom operations built from source can reference `SimdSkia.Avalonia.ManagedCanvas`. Register `.UseSimdSkiaDesktop(o => o.UseManagedCanvasLease())` and obtain `IManagedCanvasLeaseFeature` from the immediate drawing context. Dispose the lease in the draw callback. Its `SkCanvas` comes from SimdSkia.Compatibility and shares the target pixels, transform and clips.

The optional `SimdSkia.Avalonia.Svg` module targets Avalonia 12.2 and above. Load a static document with `SvgDocumentImage.Load(stream)`, draw it with Avalonia's `DrawImage`, or call `Rasterize(pixelSize)` for a transparent bitmap. The loader permits same-document references and data URIs. The compatibility assembly also exposes `SimdSkia.Animation.LottieShapeAnimation` for independent 2D shape layers with groups, fills, strokes and transform keyframes. The loader reports unsupported features such as image or text layers, masks, expressions and path morphs. [Octopus integration fixture](tests/Octopus/run.py)

### Run the desktop window example

Create `Demo.csproj` in an empty directory.

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>WinExe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="SimdSkia.Avalonia.Desktop" Version="0.1.16" />
    <PackageReference Include="Avalonia" Version="[12.1.6]" />
    <PackageReference Include="Avalonia.Themes.Fluent" Version="[12.1.6]" />
  </ItemGroup>
</Project>
```

Create `Program.cs` in the same directory.

```csharp
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using SimdSkia.Avalonia;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args) => AppBuilder.Configure<App>()
        .UseSimdSkiaDesktop()
        .StartWithClassicDesktopLifetime(args);
}

public sealed class App : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new Window
            {
                Title = "Hello SimdSkia",
                Width = 480,
                Height = 240,
                Content = new TextBlock { Text = "Hello, Avalonia!", Margin = new Thickness(24) }
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
```

```sh
dotnet restore
dotnet run
```

This screenshot from a Direct2D test shows the Avalonia controls demo with text input, gradients, curves, and text in English and Chinese. To display Chinese text, install a supported static TrueType font with the required glyphs or specify a font through `FontFiles`. [Demo source](examples/CrossPlatform/Program.cs) · [Screenshot and test results](docs/DESKTOP-GPU-2026-10-22.md)

![Avalonia window rendered by SimdSkia, showing a button, text input, curves, gradients, and bilingual text](docs/images/desktop-direct2d-controls-2026-10-22.png)

### Desktop platforms and rendering backends

| Platform | Default behavior of `.UseSimdSkiaDesktop()` |
| --- | --- |
| Windows | Prefers Direct2D with a native swap chain and can fall back to the CPU |
| Linux | Prefers hardware Vulkan under X11 or XWayland and can fall back to the CPU |
| macOS | Prefers Metal: presents through the native host's CAMetalLayer, keeps layers and shadows on the GPU, and can fall back to the CPU |

Use `.UseSimdSkiaDesktop(options => options.UseCpu())` to explicitly select CPU rendering. The base `.UseSimdSkia()` adapter and offscreen bitmaps use the CPU. The desktop package accepts Avalonia `12.1.0` and later. It uses the newest bundled host when it has no exact match. Compatibility with a later release depends on its host interfaces. [Backend selection and fallback](docs/GPU-PREFERRED-2026-11-07.md) · [macOS Metal](docs/MACOS-METAL-2026-11-20.md) · [Avalonia version matrix](docs/AVALONIA-VERSION-COMPATIBILITY.md)

To publish a desktop app with Native AOT, install the target platform's toolchain. For example, run `dotnet publish -c Release -r win-x64 -p:PublishAot=true` on Windows x64. Use `linux-x64` for Linux x64 or `osx-arm64` for macOS ARM64. [0.1.2 AOT size comparison and reproduction steps](examples/DefaultAvaloniaAot/README.md)

## Avalonia Android

Install `SimdSkia.Avalonia.Android` in a startup project targeting `net10.0-android36.0`. Use Avalonia `12.1.5` or later and call `.UseSimdSkiaAndroid()` in `CreateAppBuilder()`. When migrating from Avalonia's Android template, remove the direct `Avalonia.Android` reference and follow the example to configure the Activity's AppCompat theme and fonts. [Android setup and example](examples/Mobile.Android/README.md)

Android uses CPU/SIMD rendering. The release record distinguishes tests of the source app on an Android 16 ARM64 device from Release and Mono AOT builds of an app consuming the NuGet package. iOS window presentation remains to be implemented. [Device test report](docs/ANDROID-2026-11-09.md) · [Package verification](docs/NUGET-PREVIEW.md)

## Compatibility and performance

- **2026-11-10 working-tree follow-up.** Runtime effects took about 86% less time, atlas rendering 27% less, and meshes 14% less. Fixed-font Native AOT examples used about 15.6 MiB less private memory. Full-page timing, system-font workloads, and original-renderer quality are assessed separately. [Performance, CPU and memory](docs/PERFORMANCE-2026-11-10-ROUND2.md) · [Validation and remaining gaps](docs/VALIDATION-PERFORMANCE-2026-11-10-ROUND2.md)
- **Rendering internals.** The CPU rasterizer uses SIMD acceleration. Font handling, basic text layout, and image codecs are also implemented in C#. [Architecture](docs/ARCHITECTURE.md) · [Third-party dependencies](docs/DEPENDENCIES.md)
- **SkiaSharp source compatibility.** The signature audit matched 3,230 of 3,235 entries against SkiaSharp `3.119.4`. When migrating, rebuild code that depends on `SK*` types and check native handles, pixel output, and custom control behavior. The compatibility layer has a different assembly identity from the original `SkiaSharp.dll`. [API audit](docs/PUBLIC-API-FINAL-2026-11-07.md) · [Compatibility report](docs/COMPATIBILITY.md)
- **Document rendering.** `SKDocument.CreatePdf` exports multipage raster PDFs. For reading PDFs and rendering their pages, add `SimdSkia.Pdf`, which includes a managed reader for the documented subset. [PDF guide](src/SimdSkia.Pdf/README.md) · [Document examples](examples/Documents/README.md)
- **Rendering differences.** Some JPEG, text, and curve cases still differ from the original renderer. Timing and memory usage depend on the backend and workload. The performance reports measure GPU submission and completion separately. [Rendering quality and tests](docs/VALIDATION.md) · [Performance and memory](docs/PERFORMANCE-HOTSPOTS-2026-11-07.md)

## Run examples from source

From the repository root, use .NET SDK `10.0.403` or a compatible version allowed by `global.json`.

```sh
dotnet run --project examples/Rectangle -c Release
dotnet run --project examples/CrossPlatform -c Release -- --controls
```

The first example checks every pixel of a rectangle and writes `artifacts/rectangle.ppm`. The second opens an Avalonia controls window. [Public API example](examples/Compatibility99/README.md) · [Release notes](docs/RELEASE-NOTES.md)

Report problems through [GitHub Issues](https://github.com/donet-org-cn/SimdSkia/issues). Include the package version, operating system, rendering backend, and a minimal reproduction if available.

## Acknowledgments

- [@239573049](https://github.com/239573049) contributed macOS Metal window presentation, GPU layers and shadows, and regression coverage for inverse fills and strict GPU selection. [PR #4](https://github.com/donet-org-cn/SimdSkia/pull/4)

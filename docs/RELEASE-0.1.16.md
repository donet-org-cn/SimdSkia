# SimdSkia 0.1.16

0.1.16 为需要从源代码迁移自定义绘制的 Avalonia 应用提供托管画布、静态 SVG 文档和二维形状 Lottie 播放。将项目中直接引用的 `SimdSkia.*` 包一起升级到 `0.1.16`。

## Avalonia 自定义控件

引用 `SimdSkia.Avalonia.Desktop` 和 `SimdSkia.Avalonia.ManagedCanvas` 后，在启动时启用画布租约。

```csharp
using SimdSkia.Avalonia;

builder.UseSimdSkiaDesktop(options => options.UseManagedCanvasLease());
```

在 `ICustomDrawOperation.Render` 中，通过 `context.TryGetFeature<IManagedCanvasLeaseFeature>()` 取得接口，调用 `Lease()`，在 `using` 作用域内使用 `lease.SkCanvas`。控件继承当前变换与裁剪。GPU 窗口租用光栅画布时仍需同步像素。依赖 `Avalonia.Skia` 二进制接口的控件可以继续使用 `SimdSkia.Avalonia.SkiaSharpInterop`。

## 图片和动画

- `SimdSkia.Avalonia.Svg` 面向 Avalonia 12.2 及以上。`SvgDocumentImage.Load(stream)` 可加载静态 SVG，用 Avalonia 的 `DrawImage` 绘制，或用 `Rasterize(pixelSize)` 得到透明位图。文档可引用自身的元素和内嵌 data URI。
- `SimdSkia.Animation.LottieShapeAnimation` 位于兼容层，支持独立二维形状图层、分组、贝塞尔路径、纯色填充、描边与变换关键帧。图片或文字图层、蒙版、表达式、渐变填充和路径变形会在加载时报告不支持。
- `SKCodec` 支持按返回的缩放尺寸读取 JPEG、WebP 和 GIF，并保留调用方的行距。符合条件的 JPEG 缩略图可以直接从缩小 IDCT 开始解码。图像编解码依赖为 `Sdcb.SimdCodecs 2.1.0`。

## Windows 桌面

Direct2D 窗口可以复用渲染设备。Windows 桌面新增帧调度，并优化字形、路径与图像采样中的部分重复分配。各种负载的 CPU 和内存变化仍取决于具体应用。

Win64、Avalonia 12.2.0、.NET 10 的 Octopus 桌面用例在 JIT 与 Native AOT 下分别使用 CPU 和 RTX 3060 Direct2D 通过验收。覆盖设置页、终端、窗口缩放、玻璃与滑块特效、吉祥物、SVG 与内嵌图片、动画预览、八种 JPEG 方向及带文字的 Markdown Mermaid 图表。托管方案的还原依赖、分发文件和运行模块均已检查。应用侧集成用例固定在 Octopus 提交 `7423aac13f28178298e11549b05d33438e507d48`。[Octopus 集成用例](https://github.com/donet-org-cn/SimdSkia/blob/v0.1.16/tests/Octopus/run.py)

# SimdSkia 0.1.15

本版修复 Octopus 首次打开设置页时的描边卡顿，减少 Avalonia 离屏截图的绘制与内存分配，并提供可选的 SkiaSharp 画布桥接。多个 `SimdSkia.*` 包应一起升级到 0.1.15。

```sh
dotnet add package SimdSkia.Avalonia.Desktop --version 0.1.15
```

## 相对 0.1.14 的变化

- **设置页响应**。圆头、圆角描边直接生成可填充的轮廓。显式请求加宽几何时按需计算边界。Windows 上，0.1.14 首次打开设置页到 250 毫秒 UI 回调实际执行的中位数为 8,146.9 毫秒。旧版的调用栈与逐轮对照见[设置页调查](https://github.com/donet-org-cn/SimdSkia/blob/v0.1.15/docs/OCTOPUS-RENDERING-2026-12-02.md)。
- **离屏截图**。完整位于目标内的小阴影可以在不同整数坐标复用。重复绘制复杂的小图标时复用抗锯齿遮罩，缓存不会因为保留遮罩而延长源路径的生命周期。截图和合成线程读取已缓存的形状、描边及字形时减少了锁竞争。
- **macOS 窗口尺寸**。Avalonia.Native 在 AppKit 主线程更新 Metal drawable 的大小。合成线程遇到尚未生效的新尺寸时保留待绘制的场景和原生目标，交给主线程重绘，避免继续呈现旧尺寸。
- **大对象分配**。85,000 字节至 32 MiB 的离屏目标可以复用最近释放的同尺寸像素数组。复用前清零，最后一个画布或像素锁释放后才能回收。空闲数组通过弱引用保存，GC 可以回收。
- **自定义绘制**。可选包 `SimdSkia.Avalonia.SkiaSharpInterop` 向 Avalonia 的 `ISkiaSharpApiLeaseFeature` 提供当前图层的光栅 `SKCanvas`。Octopus 的玻璃模糊、Skottie 吉祥物和滑块尾焰使用这一接口。启用桥接会随应用引入 Avalonia.Skia 和原生 SkiaSharp。该租约的 `GRContext` 为空，GPU 窗口租用光栅画布需要同步像素。

```sh
dotnet add package SimdSkia.Avalonia.SkiaSharpInterop --version 0.1.15
```

```csharp
using SimdSkia.Avalonia;

builder.UseSimdSkiaDesktop(options => options.UseSkiaSharpApiLease());
```

## 实测口径

测试使用 Octopus 的真实窗口和控件，固定 Avalonia 12.2.0、TKCode.Arc 1.3.3-preview.3 和 .NET SDK 10.0.403。每个进程独立使用测试数据目录和模拟终端连接。特效场景统一使用允许动态效果及透明的偏好，并验证真实控件绘出的棋盘模糊、两个动画位置及最高档尾焰。设置页截图单独计时 `RenderTargetBitmap.Render`，PNG 编码另行计时。[Octopus 源码版本](https://github.com/AIDotNet/Octopus/tree/7423aac13f28178298e11549b05d33438e507d48)

### Windows x64

在 RTX 3060 上串行交替运行 19 个独立进程。下表为 960 × 690 设置页的中位数，单位为毫秒。打开耗时包含页面加载后安排的 250 毫秒 UI 回调。上一候选已修复 8 秒卡顿，使用本轮相同的程序和计时点重新构建。[逐轮数据](https://github.com/donet-org-cn/SimdSkia/blob/v0.1.15/docs/evidence/octopus-windows-0.1.15.json)

| 渲染配置 | 进程数 | 打开至回调 | 首次截图 | 第二次截图 |
| --- | ---: | ---: | ---: | ---: |
| 上一候选，Direct2D JIT | 5 | 658.1 | 26.95 | 13.55 |
| 0.1.15，Direct2D JIT | 5 | 692.2 | 11.77 | 8.55 |
| 0.1.15，CPU JIT | 3 | 632.0 | 3.93 | 2.35 |
| 0.1.15，Direct2D Native AOT | 3 | 430.8 | 4.08 | 2.73 |
| 0.1.15，CPU Native AOT | 3 | 428.3 | 1.70 | 1.55 |

Direct2D JIT 两次离屏绘制分别缩短 **56%** 和 **37%**。相对上一候选，本轮打开至回调的中位数增加 34.1 毫秒。同机此前测得公开 0.1.14 的截图为 18.4 / 6.4 毫秒，原版 Avalonia.Skia 为 2.5 / 2.4 毫秒。0.1.15 的第二次截图仍慢于这两个对照。

Direct2D JIT 连续截图时，第二次创建位图的 UI 线程托管分配由 **2,649,968 B 降至 384 B**，随后绘制的分配由 **131,528 B 降至 76,384 B**。尺寸首次出现时仍需分配像素数组，GC 也可以回收闲置缓冲。这些数据衡量单次分配，不代表进程工作集。

14 次新候选运行中，四种配置的首张设置页截图与公开 0.1.14 均有 33 个像素不同，最大单通道差值为 1。3 次额外对照中，新阴影缓存和上一候选的设置页截图逐像素一致。平移后复用和跨窗口边缘裁剪的内、外阴影均通过整幅卷积的逐像素比较。Avalonia 12.2.0 的 114 张平铺、滤镜和阴影回归图与上一候选一致。

另用独立包版本重新构建 Windows JIT 和 Native AOT，四种配置均验证了 1040 × 680 的实际呈现帧、设置页、中文终端滚动和三个自定义绘制特效。使用本地打包的 0.1.15 适配器，在 Avalonia 12.1.0 至 12.1.6 的每个补丁版本和 12.2.0 上分别通过 26,999 项断言，并核对了每次加载的适配器 DLL 与包内文件哈希一致。

### Linux x64

GitHub Actions 的 Ubuntu X11/Xvfb 主机跑完了五种配置。四次 SimdSkia 运行都呈现了预期的 1040 × 680 客户区。设置页、ANSI 中文终端滚动、玻璃模糊、吉祥物移动和最高档尾焰均通过。主机的 Vulkan 驱动返回 `VK_ERROR_INCOMPATIBLE_DRIVER`，两次自动模式都使用了 CPU 回退。下表为各配置单次运行的毫秒数。[Linux 日志和截图工件](https://github.com/donet-org-cn/SimdSkia/actions/runs/46880372985/job/143457495875)

| Octopus 配置 | 打开至回调 | 首次截图 | 第二次截图 |
| --- | ---: | ---: | ---: |
| 原版 Avalonia.Skia | 656.7 | 2.62 | 2.39 |
| 自动 JIT，CPU 回退 | 671.0 | 6.82 | 5.87 |
| 强制 CPU JIT | 675.2 | 7.07 | 5.75 |
| 自动 Native AOT，CPU 回退 | 473.0 | 2.04 | 1.26 |
| 强制 CPU Native AOT | 452.9 | 2.02 | 1.26 |

### macOS 26.7.2 ARM64

GitHub Actions 的 Apple Paravirtual 设备在两次自动模式下均选择了 Metal，JIT 和 Native AOT 分别执行了 1,291 和 1,601 条 GPU 绘制命令。原版及四种 SimdSkia 配置均通过设置页、中文终端滚动和特效画面检查。四个 SimdSkia 进程都捕获了与客户区一致的 1040 × 677 像素。独立桌面示例调整至 600 × 300 后也通过真实呈现帧校验。[macOS 日志和截图工件](https://github.com/donet-org-cn/SimdSkia/actions/runs/46880372985/job/143457496313)

| Octopus 配置 | 打开至回调 | 首次截图 | 第二次截图 |
| --- | ---: | ---: | ---: |
| 原版 Avalonia.Skia | 1,045.8 | 13.00 | 4.48 |
| 自动 JIT，Metal | 1,118.1 | 65.00 | 10.12 |
| 强制 CPU JIT | 1,923.8 | 43.09 | 5.64 |
| 自动 Native AOT，Metal | 959.1 | 25.72 | 2.74 |
| 强制 CPU Native AOT | 759.6 | 4.89 | 1.89 |

macOS 的 Metal JIT 两次截图均慢于原版，Native AOT 的第二次截图为 2.74 毫秒。表中每种配置各启动一次，单位为毫秒。云端时延受运行器负载影响，本次未测物理 Mac 或独立 Linux 显卡的性能。[两个平台逐配置数据与画面采样](https://github.com/donet-org-cn/SimdSkia/blob/v0.1.15/docs/evidence/octopus-desktop-0.1.15.json)

## 正式 NuGet 包复测

三个平台都用待发布的同一批 NuGet 包重新构建了 Octopus，各平台 JIT 和 Native AOT 实际还原的 10 个 SimdSkia 依赖均与发布工件的 SHA-512 一致。下表给出自动模式下设置页首次和第二次离屏绘制的耗时，每种配置各启动一次。[完整配置、原版对照与逐项结果](https://github.com/donet-org-cn/SimdSkia/releases/tag/v0.1.15)

| 平台与实际窗口后端 | JIT 首次 / 第二次（ms） | Native AOT 首次 / 第二次（ms） |
| --- | ---: | ---: |
| Windows x64，RTX 3060 Direct2D | 12.11 / 9.43 | 5.46 / 3.17 |
| macOS ARM64，Apple Paravirtual Metal | 79.14 / 10.63 | 10.57 / 3.65 |
| Linux x64，X11/Xvfb，CPU 回退 | 6.79 / 5.76 | 2.81 / 1.81 |

正式包在 macOS 上的首次 Metal JIT 截图仍慢于同轮原版 Avalonia.Skia 的 6.63 毫秒。14 次正式包及原版对照运行全部通过设置页、中文终端、玻璃模糊、吉祥物与尾焰检查。12 次 SimdSkia 运行还逐次核对了调整窗口大小后的实际呈现尺寸。发布流水线从 NuGet.org 下载并验证了全部 14 个包。[正式包原始数据和公开下载校验值](https://github.com/donet-org-cn/SimdSkia/releases/download/v0.1.15/octopus-nuget-0.1.15.json) · [发布流水线](https://github.com/donet-org-cn/SimdSkia/actions/runs/46885752150)

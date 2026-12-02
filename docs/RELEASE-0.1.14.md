# SimdSkia 0.1.14

相对 0.1.13，本版降低 Avalonia 的托管内存占用，优化路径、图像流和 PDF 读取，并移除 Clipper2 和 PdfPig。

```sh
dotnet add package SimdSkia.Avalonia.Desktop --version 0.1.14
```

升级时将直接引用的 SimdSkia 包统一为 0.1.14。桌面包按应用解析的 Avalonia 版本选择适配器，以 Windows 上验证过的 12.1.x 和 12.2.0 为例，项目接入方式沿用 `.UseSimdSkiaDesktop()`。[Avalonia 版本兼容说明](https://github.com/donet-org-cn/SimdSkia/blob/v0.1.14/docs/AVALONIA-VERSION-COMPATIBILITY.md)

## 相对 0.1.13 的更新

- **字体与窗口内存**。至少 1 MiB 的字体按页读取，字形边界按需缓存。临时目录不可用时使用内存快照。软件窗口空闲时尝试无损压缩上一帧，继续绘制时恢复原像素。CPU 透明层按实际绘制范围分配，全不透明层省去中间像素缓冲。
- **路径与描边**。使用内置托管几何替代 Clipper2，优化了矩形、凸轮廓、小型自交路径以及部分开放曲线描边。路径哈希可在裁剪和描边查询之间复用。
- **PDF**。使用内置对象和页面读取器替代 PdfPig，支持交叉引用流、嵌入 TrueType/CFF1、常见的标准密码加密和图像遮罩。解码后的页面资源使用有界缓存，桌面上的大文件可通过只读映射打开。旧式 Type 1、部分 CID 映射和竖排字体仍有功能边界。[PDF 功能范围](https://github.com/donet-org-cn/SimdSkia/blob/v0.1.14/src/SimdSkia.Pdf/README.md)
- **图像编解码**。可直接访问底层缓冲的内存流，以及已有连续字节数据的调用，减少编码输入复制。Sdcb.SimdCodecs 沿用 0.1.13 已使用的 2.1.0，该版本在本次发布核对时为 NuGet 最新稳定版。[编解码器版本](https://www.nuget.org/packages/Sdcb.SimdCodecs/2.1.0)

## 内存与性能实测

Windows x64、i7-12700、RTX 3060。Direct2D 以 16 FPS 绘制同一 1000 × 720 控件树并执行完整读回，每轮 60 秒。公开包 0.1.13 测一轮，0.1.14 候选测三轮并取中位数。工作集与私有内存是进程计数，系统文件缓存和专用显存需另行测量。[逐轮数据和测量方法](https://github.com/donet-org-cn/SimdSkia/blob/v0.1.14/docs/PERFORMANCE-MEMORY-2026-12-02.md)

| 指标 | 0.1.13 | 0.1.14 |
|---|---:|---:|
| GC 后托管堆 | 20.21 MiB | 9.58 MiB（−52.6%） |
| 存活大对象堆（LOH） | 17.39 MiB | 6.23 MiB（−64.2%） |
| 进程工作集 | 139.32 MiB | 132.06 MiB |
| 进程私有内存 | 122.07 MiB | 117.90 MiB |
| 托管分配 | 3,722 B/帧 | 3,618 B/帧 |
| 进程 CPU 用时 | 6.45 ms/帧 | 5.35 ms/帧 |

独立微基准中，256 × 256 PNG 内存流解码的每次托管分配从约 418 KB 降至 2.7 KB。从内存打开测试 PDF 并取页数的中位耗时从 153.24 µs 降至 5.10 µs，自交五角星与矩形异或从 4.71 µs 降至 2.60 µs。两种 Win64 Native AOT 示例的 EXE 大小分别从 18,731,008 B 降至 10,909,696 B（PDF、几何和图像），从 26,561,536 B 降至 26,481,152 B（Avalonia 控件）。[路径与编解码基准](https://github.com/donet-org-cn/SimdSkia/blob/v0.1.14/docs/PERFORMANCE-RENDERING-2026-12-02.md) · [0.1.13 AOT 基线](https://github.com/donet-org-cn/SimdSkia/blob/v0.1.14/docs/PERFORMANCE-DEPENDENCIES-2026-12-02.md)

大字体首次注册在本机多用约 4 ms。如果空闲窗口的原始像素已被 GC 回收，首次唤醒需要恢复整帧。最后一轮内存改动与其前一轮候选相比，Win64 AOT 控件与滚动的 CPU 中位数分别从 0.95 升至 2.43 ms/帧、从 2.29 升至 3.06 ms/帧。CPU 结果随调度与场景变化。[AOT 与唤醒复测](https://github.com/donet-org-cn/SimdSkia/blob/v0.1.14/docs/PERFORMANCE-MEMORY-2026-12-02.md)

## 验证范围

- 本机 Avalonia 12.1.5 和 12.2.0 各通过 24,472 项控件与像素断言。使用 ApiCompat 检查 Text、Avalonia 及 12.2 适配器，并用已针对 0.1.13 编译的应用加载新程序集绘图。[字体、窗口与 API 验证](https://github.com/donet-org-cn/SimdSkia/blob/v0.1.14/docs/PERFORMANCE-MEMORY-2026-12-02.md)
- macOS 发布矩阵使用 CPU 路径。默认 Metal 窗口缩放仍有帧尺寸不匹配的记录，可通过 `.UseSimdSkiaDesktop(options => options.UseCpu())` 选择 CPU。[Metal 窗口验证记录](https://github.com/donet-org-cn/SimdSkia/blob/v0.1.14/docs/MACOS-METAL-2026-11-20.md)

[NuGet 0.1.14](https://www.nuget.org/packages/SimdSkia/0.1.14) · [0.1.13…0.1.14 完整代码差异](https://github.com/donet-org-cn/SimdSkia/compare/v0.1.13...v0.1.14)

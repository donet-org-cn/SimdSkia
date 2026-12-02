# SimdSkia 字体与窗口内存实测

2026-12-02，Windows x64，i7-12700，RTX 3060。相对同日上一轮本地实现，在 1000 × 720 控件、16 FPS、完整 GPU 读回下，存活 LOH 中位数下降 **57.2%**，GC 后的托管堆下降 **45.0%**。表中另列进程工作集、私有内存和 CPU。候选版使用通用字体和 Avalonia 后端代码。[上轮实现和数据](PERFORMANCE-RENDERING-2026-12-02.md) · [本轮逐进程数据](evidence/memory-font-frame-2026-12-02.json)

## 同帧率 GPU 对照

每次启动独立进程，预热 2 秒，再画 60 秒。上轮与最终 Direct2D 构建交错测量三轮。原生组在此前同机对照中测了三轮，公开包 0.1.13 测了一轮。多轮结果取中位数。原生组实际返回 `original-angle-d3d11`，驱动报告 RTX 3060 / Direct3D11。Direct2D 所有计时轮次均为硬件绘制，CPU 回退命令为零。上轮报告中两组原生计时原先误标为 ANGLE，已依据日志更正为 Vulkan。上轮独立的原生堆快照使用 ANGLE。

| 每轮 60 秒 | 0.1.13 Direct2D | 上轮 Direct2D | 本轮 Direct2D | 原生 Avalonia.Skia / ANGLE |
|---|---:|---:|---:|---:|
| GC 后托管堆 MiB | 20.21 | 17.42 | 9.58 | 4.90 |
| 存活 LOH MiB | 17.39 | 14.55 | 6.23 | 2.75 |
| 工作集 MiB | 139.32 | 137.00 | 132.06 | 148.02 |
| 私有内存 MiB | 122.07 | 123.22 | 117.90 | 137.30 |
| 进程 CPU ms/帧 | 6.45 | 5.73 | 5.35 | 9.18 |
| 完整帧耗时 ms | 4.48 | 4.21 | 4.15 | 5.89 |
| 分配 B/帧 | 3,722 | 3,618 | 3,618 | 5,432 |
| 分配 MiB/s | 0.0568 | 0.0552 | 0.0552 | 0.0829 |
| Gen 0/1/2 的 GC 次数 | 0/0/0 | 0/0/0 | 0/0/0 | 0/0/0 |

工作集和私有内存取自测量结束、强制 GC 之前，均为进程计数器。系统文件缓存和专用显存需单独计量。存活 LOH 从随后一次完整收集的大对象堆大小中扣除碎片，采样期 GC 次数另计。上轮与本轮的 CPU 区间分别为 4.77–6.22 和 3.24–5.62 ms/帧。第三方截图涉及的业务帧源、窗口配置和资源规模需要单独采样。此处覆盖的是同一控件树及其硬件读回。

不限帧时，两组在同机分别测三轮，每次预热 2 秒、采样 8 秒。本轮 Direct2D 与原生 ANGLE 的完整帧中位数分别为 0.933 和 2.662 ms，进程 CPU 分别为 1.339 和 2.908 ms/帧。此模式下基准自身的计时数组合计约 4.58 MiB。[GPU 基准](../benchmarks/AvaloniaGpuParity/Shared/Program.cs)

## 哪些对象释放了

- **应用字体**。上轮有一个 6,313,832 B 的数组被 `FontSource`、`TrueTypeFont` 和 Avalonia 字体表同时引用。本轮快照中这个数组为零。对于至少 1 MiB 的字体，公开的 `TrueTypeFont` 构造、显式 `FontFiles`、外部字体流使用私有临时文件保存不可变内容，按需读页。字形边界按 64 个一组缓存，大表导出使用弱引用复用仍在使用的数据。该机制会写一次字体数据，文件句柄由字体和导出流共同持有，关闭后删除。系统也可能缓存文件页。临时目录不可用时改用内存快照，浏览器使用内存路径。字体原文件可被覆盖、替换或删除。[字体数据源](../src/SimdSkia.Text/FontSource.cs) · [字形读取](../src/SimdSkia.Text/TrueTypeFont.cs)
- **软件窗口**。上轮的三个 2,880,024 B 整帧数组分别由窗口位图、软件呈现层和 GPU 读回持有。本轮保留窗口位图与读回数组。软件呈现层在至少 256 KiB 的目标空闲约 2 秒后尝试无损保存前一帧，仅接受不超过原数据一半的结果，同时释放对原始像素的强引用并清理光栅缓存。局部重绘会先恢复之前的像素。频繁唤醒时延长空闲门槛，最高 30 秒。持续更新的窗口沿用热缓冲，照片或高熵帧可保留原始缓冲。[窗口生命周期](../src/SimdSkia.Avalonia/RenderInterface.cs) · [像素存储](../src/SimdSkia.Avalonia/RetainedFrame.cs)

独立堆快照的实际记录从 18,509,146 B 降至 10,385,763 B。用真实控件图像单独测软件缓冲，2,880,000 B 压至 471,828 B。排除首次 JIT 的后十次中位数，保存 0.607 ms，分配新像素并恢复 0.525 ms。恢复仅含像素，后续绘制会按需重新建立光栅缓存。每次恢复均逐字节核验。

## 软件控件与滚动

同一控件树另测 CPU 路径，各组各场景三轮。JIT 使用 Headless 宿主，连续绘制 600 帧。Native AOT 使用真实 Win32 隐藏窗口与离屏绘制，预热 2 秒，按 60 FPS 调度 15 秒。每格均为上轮 → 本轮的中位数。

| 宿主 / 场景 | 工作集 MiB | 私有内存 MiB | GC 后托管堆 MiB | 进程 CPU ms/帧 | 分配 B/帧 |
|---|---:|---:|---:|---:|---:|
| JIT 控件 | 95.67 → 91.85 | 54.57 → 50.47 | 16.97 → 9.12 | 0.39 → 0.42 | 3,362 → 3,362 |
| JIT 滚动 | 85.68 → 81.06 | 50.87 → 45.83 | 15.64 → 7.60 | 0.29 → 0.26 | 3,151 → 3,151 |
| AOT 控件 | 61.57 → 57.36 | 40.82 → 34.77 | 15.59 → 7.62 | 0.95 → 2.43 | 4,012 → 4,009 |
| AOT 滚动 | 57.05 → 55.29 | 38.55 → 35.61 | 14.25 → 8.55 | 2.29 → 3.06 | 5,577 → 8,928 |

同一后端下，上轮与本轮的 Direct2D 读回图、JIT 和 AOT 的控件图及滚动图分别逐字节一致。原生引擎使用自己的文字与边缘光栅化实现。[CPU 控件基准](../tests/AvaloniaControls/Program.cs) · [Win32 基准](../examples/AvaloniaAot/Shared/Benchmark.cs)

Win32 AOT 控件从 Main 到首次离屏绘制耗时 83.83 → 82.77 ms，滚动列表为 71.54 → 73.48 ms。进程峰值工作集分别为 62.21 → 58.00 和 57.62 → 55.29 MiB。各轮均重新启动进程，磁盘文件可命中系统缓存。

## 空闲后第一次滚动

15 秒的 AOT 滚动均值包括窗口唤醒。另用相同引擎 DLL 编译诊断版 AOT 程序，每 60 帧记录一次全进程分配，共记录 12 段。常规基准在 UI 线程同步预热，然后强制完整 GC。对照程序在 GC 前另外进行了 18 帧可处理窗口消息的预热。

| Win32 AOT 滚动 | 上轮首 60 帧总分配 B | 本轮首 60 帧总分配 B | 上轮后续 11 段 B/帧 | 本轮后续 11 段 B/帧 |
|---|---:|---:|---:|---:|
| 同步预热后开始滚动 | 352,744 | 3,400,408 | 5,659 | 5,566 |
| 窗口与离屏滚动均已预热 | 324,848 | 339,624 | 5,535 | 5,576 |

软件窗口压缩成功后，以弱引用保留一个可复用的私有像素视图。实测 1000 × 720 的窗口在 GC 前唤醒，增加复用前需要分配 2,881,440 B，最终实现分配 848 B。若两者之间发生完整 GC，旧像素已释放，最终实现唤醒时需要分配 2,881,440 B 恢复图像。这一次冷恢复计入同步预热测试的前 60 帧，必须与连续滚动的分配分开解读。[可复现的唤醒测试](../tests/PlatformFonts/FramebufferMemoryValidation.cs)

## 字体读入的代价

站酷小薇体为 6,313,808 B。每个入口、每版在独立进程各测五次。注册后遍历全部 7,019 个字形边界，再读取 128 个分散的轮廓。表中为上轮 → 本轮的中位数。

| 入口 | 注册分配 MiB | 遍历后存活增量 MiB | 包含首次解析的注册 ms | 首轮全字形边界 ms | 热边界 ns/字形 |
|---|---:|---:|---:|---:|---:|
| Avalonia 显式字体文件 | 6.027 → 0.169 | 6.149 → 0.700 | 10.75 → 14.90 | 1.69 → 6.73 | 10.60 → 3.70 |
| 独立 TrueTypeFont，含读入输入数组 | 12.048 → 6.140 | 6.149 → 0.668 | 8.34 → 11.87 | 1.85 → 7.35 | 10.72 → 3.56 |

重复打开已注册的不可定位流，读取分块不超过 701 B。单次线程分配从 22.035 MiB 降到 0.005 MiB，耗时从 11.77 变为 14.67 ms。受限目录下注册时实测分配 6.044 MiB。文件、字节输入及受限目录均得到相同导出 SHA-256 与字形结果。公开的内存输入仍复制调用者的数据，调用者自己保留的原始数组计入其自身内存。[字体测量入口](../tests/PlatformFonts/FootprintBench.cs)

## AOT 与兼容性

| Win64 Native AOT EXE | 上轮字节 | 本轮字节 | 差额 |
|---|---:|---:|---:|
| Avalonia Win32 控件 | 26,458,112 | 26,481,152 | +22.5 KiB |
| PDF、几何和图像 | 10,900,480 | 10,909,696 | +9 KiB |

两个 AOT 程序都已实际运行。Release 解决方案构建零警告、零错误。Avalonia 12.1.5 和 12.2.0 各通过 24,472 项控件与像素断言，字体程序通过 255,138 项，Direct2D 实机通过 246,438 项。新增用例覆盖被覆盖的原始字体、导出流与表的生命周期、高熵帧、非整块宽度、不同像素布局、空闲后局部绘制、绘制失败和尺寸变化。Microsoft ApiCompat 以 NuGet 0.1.13 检查 Text、Avalonia 及 12.2 适配器，同一个已针对 0.1.13 编译的应用加载本轮 DLL 并成功绘图。[字体与窗口回归](../tests/PlatformFonts/Program.cs) · [无损帧回归](../tests/PlatformFonts/FramebufferMemoryValidation.cs)

## 复测入口

以下命令从仓库根目录运行。核查原生结果中 `backend` 为 `original-angle-d3d11`，并核查 `device` 包含实际显卡和 Direct3D11。

```powershell
dotnet run --project benchmarks/AvaloniaGpuParity/Managed -c Release -- --backend direct2d --scene controls --full-opacity --fps 16 --seconds 60 --output artifacts/verify-memory-d2d
dotnet run --project benchmarks/AvaloniaGpuParity/Original -c Release -- --angle --scene controls --full-opacity --fps 16 --seconds 60 --output artifacts/verify-memory-angle
dotnet run --project tests/PlatformFonts -c Release -- --registered-font-memory baseline/fonts/ZCOOLXiaoWei-Regular.ttf
dotnet run --project tests/PlatformFonts -c Release -- --span-font-memory baseline/fonts/ZCOOLXiaoWei-Regular.ttf
dotnet run --project tests/PlatformFonts -c Release -- --frame-wake-memory
```

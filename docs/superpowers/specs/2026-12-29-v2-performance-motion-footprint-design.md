# EdgeSense v2 优化设计文档（动效顺畅度 · 无损瘦身 · 核心性能）

- **文档状态**：已通过 Builder Check（待用户最终审批）
- **日期**：2026-12-29
- **目标版本**：`v1.1.0`（v2 优化版）
- **选定路线**：方案 A（无损全栈深度优化）+ 清理 GitHub 公开分支历史中的实名提交

---

## 1. 背景与动机（Intent & Why）

EdgeSense v1.0（Phase 1–3B + Inno Setup 安装包）已完成全部五大核心模块与便携发布，但因此前收尾节奏仓促，在三个直接影响日常使用体感的维度上留有明显优化空间：

1. **整体动效顺畅度**：毛玻璃浮窗在动画期间每帧触发 Win32 `SetWindowPos`（且缺少 `SWP_NOSIZE | SWP_NOZORDER`），叠加弹簧引擎缺少 VSync 帧去重与热路径堆分配，以及列表未虚拟化、蒙版划词频繁重建视觉树、AI 流式输出 O(N²) 重写文本，导致部分交互不够跟手。
2. **磁盘与内存占用空间**：实测 `app/` 占 **187.2 MB**（含 47.3 MB 跨平台无效 RID 与 ~19 MB 未使用 OpenVINO 前端/符号），`runtime/llama/` 占 **808.2 MB**（含 ~35 MB 无用 CLI 可执行文件与冗余组件），`data/cache/` 占 **220.9 MB**（含重复 OpenVINO NPU blob 且无自动配额），运行期 4K 截屏 33 MB 缓冲直接进入 LOH 且隐藏重窗口永不释放。
3. **核心功能性能**：PP-OCRv4 识别批次未按文字框宽排序分桶且预处理全单线程、CTC 解码为标量全词表循环；BGM 5120 点 STFT/iSTFT 全单线程且每次识曲产生 ~110 MB 瞬时垃圾分配；OpenVINO NPU 每条文本重复分配原生 `Tensor`。
4. **发布与隐私卫生**：最新推送到 `origin/main` 的安装包提交 `ab7efc8` 意外使用了真实作者名，且 `README.md` 尚未补充安装包与本版优化说明。

本版目标是在**不降低任何本地模型精度、不牺牲硬件回退链路、不增加待机显存/内存基线**的前提下，对动效、空间与推理热路径做一轮系统性工程优化。

---

## 2. 目标、非目标、底线与约束（Goals, Non-Goals, Anti-Goals & Constraints）

### 2.1 目标（Goals）
1. **动效与交互丝滑**：
   - 悬浮条、快速菜单、侧边抽屉、识曲胶囊的展开与收起在 60Hz+ 屏幕下无抖动、无双动画冲突、可随时丝滑打断反向回弹。
   - 抽屉内智能收藏与剪贴板支持百级条目流畅滚动与瞬时切页（UI 虚拟化 + 异步缩略图缓存）。
   - 全屏蒙版划词与框选在高回报率鼠标下不卡顿；AI 流式输出在长回答场景下保持平滑不卡 UI。
2. **无损空间瘦身**：
   - `app/` 发布目录从 **187.2 MB** 降至 **≤ 130 MB**（`win-x64` 专属发布省 47.3 MB + 剔除未用 OpenVINO 前端/插件与符号省 ~10.4–10.8 MB；保留 `cache.json` 8.43 MB 以确保 Intel Arc 140T 核显回退性能零退化），安装包同步缩小。
   - `runtime/llama/` 精简非 `llama-server` 可执行文件与无用 CLI DLL（省 ~15.5 MB，保留 `llama-server.exe` 与完整 `ggml-cpu-*.dll` 便携兼容）。
   - `data/cache/` 自动去重陈旧 OpenVINO blob 并增加配额上限治理（默认上限 `256 MB`）。
   - 4K 截屏缓冲改用确定性非托管内存（`NativeMemory` + `MemoryManager<byte>`，关蒙版/总结完成即刻 `Free` 归还 OS，避免 `ArrayPool` 在 LOH 长期驻留 32–64 MB）；闲置重窗口（`DrawerWindow` / `ScreenshotOverlayWindow`）60 秒自动释放（保留轻量会话状态不丢 AI 对话）。验收分两项独立核查：冷启动 `--smoke-test` 基线维持 `WorkingSet <= 105 MB / Private <= 55 MB`，截屏+抽屉使用并闲置回收后确认 32 MB 帧缓冲与视觉树完整归还、私有内存回落至近基线水平。
3. **核心热路径显著提速**：
   - **PP-OCRv4**：宽排序分桶 + 多核并行预处理 + SIMD 零拷贝 CTC 解码，热态多行截屏 OCR 耗时较优化前显著下降（目标下降 ≥ 35%，并附实测前后对比）。
   - **BGM 人声分离**：STFT/iSTFT 多核并行 + 复用工作缓冲，单次分离 CPU 阶段耗时下降 ≥ 60% 且瞬时堆分配减少 ≥ 85%，波形重建数值误差保持 `< 1e-12`（与既有单测等价）。
   - **NPU 语义向量**：复用 OpenVINO `InferRequest` 原生张量内存，消除单条推理重复原生分配，且保持 0 MiB RTX 5060 唤醒。
   - **截屏首帧**：减少全屏截屏中间拷贝，维持蒙版弹出 `< 50 ms`。
4. **工程卫生与匿名发布**：
   - 加入单实例互斥保护（防止误开双实例导致热键与托盘冲突，`--smoke-test` 允许并行隔离运行）。
   - 修复已发现的小缺陷（`App.IsOwnWindowHandle` 补上 `_bgmCaptureWindow`；移除设置界面中未接线的“极速翻译走本地小模型”误导性复选框，同时在 `EdgeSenseConfig` 保留 JSON 字段反序列化兼容）。
   - 洗清 `public-release` / `origin/main` 历史中 `ab7efc8` 的实名作者信息，统一使用 `EdgeSense Dev <noreply@users.noreply.github.com>`；更新 `README.md` 并重打 `v1.1.0` 安装包验证。

### 2.2 非目标（Non-Goals）
- 不更换或降级 `Qwen3-VL-8B-Instruct`（Q4_K_M + mmproj Q8_0）与 `llama.cpp b12939 CUDA 13.5` 默认本地大模型资产，也不在本版新增轻量 4B/Vulkan 资产下载档位（已按方案 A 决定延后）。
- 不把进程切回 WPF 硬件渲染模式（`RenderMode.Default` 会常驻映射 ~75 MB Intel 驱动内存）。
- 不新增全新业务模块（聚焦既有五大模块的动效、空间、性能与稳定性打磨）。
- 不重写或重构 `DrawerWindow` 的全部 UI 视觉风格（保留现有深色亚克力玻璃语言，仅提升动效顺畅度与列表虚拟化）。

### 2.3 底线（Anti-Goals）
- **严禁破坏零 C 盘规范**：任何构建、测试、运行期缓存、安装脚本与单实例机制均不得向 `C:\` 写入应用数据、模型、日志或临时文件。
- **严禁牺牲硬件回退**：裁减 OpenVINO 前端/插件后，NPU、Intel Arc 140T（`GPU.0`）与 CPU 三级回退必须全部实测可用。
- **严禁闲置唤醒 RTX 5060**：待机、悬浮条悬停、抽屉浏览与 NPU 后台语义索引必须保持 **0 MB** 独显显存占用；不得为了 OCR 热启动而在悬浮条悬停时偷跑 `AiWorker`。
- **严禁破坏音频/OCR 数值准确性**：OCR 识别结果、STFT/iSTFT 往返精度与 BGM 识别准确度不得因并行化或池化出现回归。
- **严禁泄露真实作者名或本机用户名路径**到公开分支与提交记录中。

### 2.4 硬性工程约束
- 所有构建/测试/发布必须通过 `powershell -ExecutionPolicy Bypass -File E:\Project\EdgeSense\scripts\build.ps1 <build|test|publish>` 执行，禁止裸跑 `dotnet`。
- `publish` 前必须确认 `EdgeSense.Shell` / `EdgeSense.AiWorker` / `llama-server` 已停止。
- 所有公开分支提交必须使用 `EdgeSense Dev <noreply@users.noreply.github.com>`。

---

## 3. 方案对比与决策（Approaches）

在全量排查代码与磁盘分布后，对比了三种优化路线：

1. **方案 A（已选定）：无损全栈深度优化**
   - 覆盖动效引擎与 UI 交互打磨、构建/运行时/缓存/内存无损瘦身、OCR/BGM/NPU 核心热路径加速、以及发布与匿名历史整理。
   - **权衡**：不触动 6.25 GB 的 `Qwen3-VL-8B + CUDA 13.5` 资产，换取零画质/推理速度折损与高度可控的工程风险。
2. **方案 B（未选）：方案 A + 轻量本地 LLM/Vulkan 可选档位**
   - 额外引入如 `Qwen3-VL-4B` 或 ~38 MB Vulkan 运行时切换。
   - **未选原因**：需新增多套资产校验与 UI 复杂度，且 Vulkan 比 CUDA 13.5 慢 10–20% 并存在首次着色器编译卡顿、4B 理解力弱于 8B；用户优先无损优化。
3. **方案 C（已淘汰）：切回 WPF 硬件渲染 + 激进删除 OpenVINO CPU/GPU 插件**
   - **淘汰原因**：前期实测已确认 WPF 硬件渲染会导致常驻内存增加 ~75 MB，且删除 CPU/GPU 插件会破坏无 NPU 设备的回退链路，直接违背底线。

---

## 4. 详细技术设计（Detailed Design）

### 4.1 工作流一：整体动效与交互顺畅度

#### 4.1.1 弹簧引擎重构（`SpringSolver` + `SpringAnimator`）
- **帧去重（VSync 同步）**：`SpringAnimator.OnRendering` 读取 `((RenderingEventArgs)e).RenderingTime`；若本次 `RenderingTime == _lastRenderingTime`，立即跳过（防止 WPF 同帧内因属性/布局失效触发多次回调导致步进抖动）。首次回调及时间回退时使用安全默认帧间隔 `1/60s`，并用 `RenderingTime` 差值驱动积分。
- **零热路径堆分配**：将 `OnRendering` 与 `OnWatchdogTick` 中的 `_channels.ToArray()` 与 `new List<...>()` 替换为复用的预分配成员变量列表（`_activeSnapshot`、`_completedScratch`），确保 60–120 FPS 动画期间零 GC 压力。
- **精细收敛阈值与场景预设**：
  - `SpringSolver` 支持可选的 `positionEpsilon` 与 `velocityEpsilon` 构造参数（保持现有默认值向后兼容既有测试）：
    - 位移通道（DIP）：`positionEpsilon = 0.08`, `velocityEpsilon = 0.8`
    - 归一化通道（Opacity/Scale，`0..1`）：`positionEpsilon = 0.002`, `velocityEpsilon = 0.02`
  - 定义清晰语义预设（可放 `SpringPresets`）：
    - `SnappyOpen`（打开滑入：轻快带轻微阻尼回弹，约 220–280 ms 收稳）
    - `CrispClose`（关闭收起：临界阻尼偏快、零过冲，约 150–190 ms 干脆收起）
    - `MicroFeedback`（悬浮条悬停/全屏切换/胶囊弹出：轻柔短促）

#### 4.1.2 亚克力毛玻璃浮窗动效（`QuickMenuWindow` / `DrawerWindow` / `BgmCaptureWindow`）
- **禁用系统默认 DWM 过渡动画**：在 `Win32Backdrop.ApplyAcrylic`（或独立辅助方法）对这三个瞬态浮窗设置 `DWMWA_TRANSITIONS_FORCEDISABLED = 1`（属性 ID `3`），避免 Windows 默认窗口打开/关闭淡入缩放与自研弹簧打架。
- **消除每帧 Z 序与尺寸震荡**：在 `MonitorLayoutHelper` 新增 `MoveWindowFast(IntPtr hwnd, int pxLeft, int pxTop)`，调用 `SetWindowPos` 时严格传入 `SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE`（仅在窗口首次 `Show` 或显示器/高度改变时调用全量 `PlaceWindowPhysical`）。
- **Win11 Build 26200 Acrylic + `LWA_ALPHA` 实测分支（实现首步验证）**：
  - 由于这三个窗口使用 `AllowsTransparency="False"` + `DWMSBT_TRANSIENTWINDOW`，WPF 不允许设置 `Window.Opacity`。
  - 在实施动效任务的第一步，通过极简实测脚本验证 `WS_EX_LAYERED` + `SetLayeredWindowAttributes(hwnd, 0, alpha, LWA_ALPHA)` 在 Win11 Build 26200 下与 `DWMSBT_TRANSIENTWINDOW` 同用时是否完整保留毛玻璃模糊：
    - **路径 1（若 `LWA_ALPHA` 完美保留 Acrylic）**：窗口 HWND 一次性停在最终位置（动画全程 **0 次 `SetWindowPos`**），弹簧驱动 `LWA_ALPHA`（0 → 255 / 255 → 0）+ `ContentRoot` 内部 `TranslateTransform` 与轻微 `Opacity` 滑入/滑出。
    - **路径 2（若 `LWA_ALPHA` 使 Acrylic 退化或闪烁）**：使用 `MoveWindowFast`（`SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE`）按修复后的 VSync 去重弹簧平滑位移，同时叠加 `ContentRoot` 内部轻微 `Opacity` 过渡（0.35 → 1.0），在保留原生毛玻璃的前提下消除 Z 序/尺寸震荡和收尾跳帧。

#### 4.1.3 悬浮条、声波条、抽屉列表、全屏蒙版与 AI 流式输出
- **`EdgeHandleWindow`**：用 `SpringAnimator`（`MicroFeedback` 预设）驱动悬停/拖入时的胶囊宽度微扩与透明度过渡，以及全屏避让状态切换，消除硬切闪烁。
- **`BgmCaptureWindow`**：将 12 根声波条改为固定最大高度（`34` DIP）+ `RenderTransformOrigin="0.5,0.5"` + `ScaleTransform.ScaleY`（`0.18..1.0`），彻底消除录音期间每秒 20+ 次的 WPF 布局 Measure/Arrange 重算。
- **`DrawerWindow`（智能收藏 & 剪贴板列表）**：
  - 将两个 `<ScrollViewer><StackPanel><ItemsControl>` 替换为样式透明、无默认选中底色的虚拟化 `ListBox`（`VirtualizingStackPanel.IsVirtualizing="True"`、`VirtualizingStackPanel.VirtualizationMode="Recycling"`、`ScrollViewer.CanContentScroll="True"`、`VirtualizingStackPanel.ScrollUnit="Pixel"`、`ScrollViewer.HorizontalScrollBarVisibility="Disabled"`），保留现有右键菜单、点击展开编辑与 OLE 拖拽行为完全不变。
  - 引入轻量的异步缩略图加载器 + 有界内存缓存（LRU 上限 64 项，冻结 `BitmapImage`、`DecodePixelWidth = 96`）：卡片构建时先返回占位/已缓存缩略图，未命中的在后台线程解码后回调更新绑定属性（`INotifyPropertyChanged`），避免切 Tab/刷新时卡住 UI 线程；隐藏释放抽屉时清空缩略图缓存。
- **`ScreenshotOverlayWindow`**：
  - `TextHighlightCanvas` 维护复用的 `List<Rectangle>` 对象池：更新高亮时复用现有 `Rectangle` 调整位置/宽高与 `Visibility`，仅在选区行数超过池容量时才新增节点，消除每次 `MouseMove` 清空重建视觉树。
  - 对 `OnInteractionMouseMove` 的高亮与框选重绘增加**按帧合并（frame coalescing）**：记录最新指针位置并标记脏位，在 `CompositionTarget.Rendering`（或单个高优先级帧回调）里每帧最多重绘一次，防止高回报率鼠标在 `SoftwareOnly` 4K 蒙版上堆积重绘队列。
  - `UpdateRegionVisuals` 中的 `DimensionBadge` 仅在文字实际变化且尺寸缓存失效时调用 `Measure`，减少无谓布局计算。
- **AI 流式输出节流（`DrawerWindow.AiAssistant` & `ScreenshotOverlayWindow`）**：
  - 将逐 token 的 `TextBox.Text = baseText + replyBuilder`（O(N²) 全量字符串重建）改为：累积增量到缓冲区，每隔 ~33 ms（约 30 Hz）或在流结束时批量 `AppendText(delta)`（仅在 `baseText` 重置时赋一次 `Text`）；且仅当用户当前滚动条处于底部附近时自动 `ScrollToEnd()`，允许用户边生成边向上回看。

---

### 4.2 工作流二：无损空间与内存瘦身

#### 4.2.1 `app/` 发布产物与安装包瘦身
- **`scripts/build.ps1 publish`**：
  - 对 `EdgeSense.Shell` 与 `EdgeSense.AiWorker` 使用框架依赖的 `win-x64` 专属发布（`-r win-x64 --no-self-contained`）或显式发布后清理，确保 `app\runtimes\` 内**不再包含**其余 21 个跨平台 RID 目录（实测节省 **47.25 MB**，`187.23 MB → 139.98 MB`）。
  - Release 发布时清理 `app\*.pdb` 与 `app\runtimes\win-x64\native\onnxruntime.lib`（保留 Debug 构建中的符号以便调试）。
  - 在 `publish` 后置步骤中按明确黑名单裁减未使用的 OpenVINO 原生文件（合计再省 **~10.42–10.85 MB**，`139.98 MB → ~129.1–129.6 MB`）：
    - **确定裁减**：`openvino_tensorflow_frontend.dll` (3.94 MB)、`openvino_pytorch_frontend.dll` (2.51 MB)、`openvino_paddle_frontend.dll` (1.45 MB)、`openvino_tensorflow_lite_frontend.dll` (1.15 MB)、`openvino_auto_plugin.dll` (0.47 MB)、`openvino_hetero_plugin.dll` (0.45 MB)、`openvino_auto_batch_plugin.dll` (0.20 MB)。
    - **实测决定**：`openvino_ir_frontend.dll` (0.43 MB) —— 仅在实测确认 NPU/GPU.0/CPU 冷编译与缓存加载 ONNX 均不依赖该 DLL 时才裁减；否则保留。
    - **强制保留**（架构师裁定，保障无损回退）：`openvino.dll`、`openvino_c.dll`、`openvino_onnx_frontend.dll`、`openvino_intel_npu_plugin.dll`、`openvino_intel_gpu_plugin.dll`、`openvino_intel_cpu_plugin.dll`、`cache.json`（8.43 MB，Intel Arc GPU 内核调优表，保留以避免 `GPU.0` 回退编译与性能退化）、全部 `tbb*.dll`、`onnxruntime*.dll`、`e_sqlite3.dll`。
- **`installer/build-installer.ps1`**：与 `scripts/build.ps1 publish` 保持一致（不再需要硬编码 21 个多余 RID 的 robocopy 排除列表，同时保留防护校验确保只打包 `win-x64` 且无 `.pdb`）。

#### 4.2.2 `runtime/llama/` 无损精简
- 定义共享的运行时保留规则（同步应用到 `LocalLlmAssetManager.ExtractRuntimeZipSafely`、`installer/payload/fetch-assets.ps1` 以及新增的静态清理辅助 `LocalLlmAssetManager.PruneUnusedRuntimeFiles()`）：
  - 保留 `llama-server.exe`、全部运行所需的 `*.dll`（排除 `llama-cli-impl.dll`）、以及 `.runtime-verified.*.sha256` 标记文件与 `LICENSE*`。
  - 跳过/清理其余 21 个 EdgeSense 从不调用的 CLI 可执行文件（`llama-connect.exe`、`llama-cli.exe`、`llama-bench.exe`、`llama-quantize.exe`、`llama-imatrix.exe`、`ggml-rpc-server.exe` 等）与 `llama-cli-impl.dll`。
  - 保留全部 `ggml-cpu-*.dll` 以确保便携迁移到任意 x64 CPU 机器上 `LocalLlmBackend.Cpu` 与主机算子正常加载。
  - 在设置页执行模型检查/缓存清理时（以及本机验收阶段）允许自动或一键清理已解压历史目录中的冗余 CLI 文件，且**不破坏** `.runtime-verified.*.sha256` 校验状态。

#### 4.2.3 `data/cache/` 自动治理与去重
- 新增 `CacheMaintenanceService`（位于 `EdgeSense.Core/Paths/`）：
  - **OpenVINO blob 去重**：扫描 `data/cache/openvino/*.blob`，当发现同一目录下存在多个陈旧 blob（例如历史版本或旧参数遗留）时，保留最近访问/修改的最新 1 份（或按最近修改时间保留最新 2 份上限 ≤ 64 MB），清理过期重复 blob（可立即回收本机多余的 46 MB blob）。
  - **总配额自动裁剪（默认上限 `256 MB`）**：对 `data/cache/` 下的临时/着色器缓存子目录按 `LastWriteTimeUtc` 由旧到新删除超出配额的旧文件，跳过当前被进程占用锁定的文件（静默容错），且绝不删除正在下载中的 `.part` 文件。
  - **触发时机**：Shell 启动后延迟 10 秒在后台低优先级执行一次轻量巡检（`--smoke-test` 时跳过）；设置页“一键清理缓存”复用该逻辑展示准确释放字节数并可选择全清。

#### 4.2.4 Shell 内存与 LOH 优化 + 单实例保护
- **截屏缓冲区确定性非托管内存（`CapturedFrame` + `NativePixelBuffer`，架构师裁定）**：
  - 不使用 `ArrayPool<byte>.Shared` 承载 4K 整屏缓冲（因其按 2 的幂次向上取整为 32–64 MiB 且在 32 GB 内存机器上 `Return()` 后会长期滞留 LOH，导致截屏后闲置 `PrivateMemorySize64` 居高不下）。
  - 改为轻量 `NativePixelBuffer : MemoryManager<byte>`，底层使用 `NativeMemory.Alloc((nuint)exactByteLength)` 精确分配、`Dispose()` 时立即 `NativeMemory.Free` 确定性归还操作系统；同时提供 `ReadOnlyMemory<byte>` 与原生指针访问（供 `BitmapSource.Create` 与 `AiWorkerClient` 共享内存直拷使用，零托管 LOH 分配、零中间 `byte[]` 拷贝）。
  - `CapturedFrame` 实现 `IDisposable`：`ScreenshotOverlayWindow` 在 `ResetInteractionState(clearFrame: true)` / 关闭时立即释放旧 `CapturedFrame`，`DrawerWindow.StartPageSummaryAsync` 在总结所需 OCR/视觉编码完成后释放 `CapturedFrame`。
- **隐藏重窗口闲置自动释放 + 会话状态提升（架构师裁定）**：
  - 将 `DrawerWindow` 的轻量会话状态抽离到由 `App` 持有的 `DrawerSessionState`（仅存最后激活的 `DrawerTab`、AI 助手多轮对话历史 `_aiChatHistory`、当前页面上下文标记、摘要标题/元信息与已生成文本，内存占用不足几十 KB）。
  - 在 `App.xaml.cs` 中为 `DrawerWindow` 与 `ScreenshotOverlayWindow` 引入 60 秒闲置回收定时器：当窗口处于隐藏状态、且没有进行中的 AI 流式请求 / 模型下载 / 未保存的设置项改动（dirty flag）超过 60 秒时，自动 `ForceClose()` 释放其 WPF 视觉树与缩略图缓存并将引用置 `null`。
  - 下次打开抽屉时按需重建 `DrawerWindow` 并从 `DrawerSessionState` 无缝恢复上次标签页与 AI 总结/追问上下文——既回收全部重视觉树与缩略图内存，又绝不丢失用户刚总结的页面与多轮对话。
  - 始终保持 `EdgeHandleWindow` 常驻，并保持 `QuickMenuWindow` 轻量驻留以保证鼠标悬停 < 20 ms 弹出。
- **单实例保护与窗口句柄补全**：
  - `App.OnStartup`（非 `--smoke-test` 时）获取基于根目录哈希命名的用户级 `Mutex`（`Local\EdgeSense_SingleInstance_<sha256_8>`，同一根目录禁止双开，不同测试根目录互不干扰）。若检测到已有实例运行，温和退出（退出码 0），避免重复注册全局热键与重复托盘图标。
  - `App.IsOwnWindowHandle` 补上 `_bgmCaptureWindow`，防止在 BGM 胶囊聚焦时误把自身当成前台目标窗口。

---

### 4.3 工作流三：核心功能热路径性能加速

#### 4.3.1 PP-OCRv4 全链路加速（`PpOcrEngine` + `OcrPostProcessor` + `ScreenCaptureHelper`）
1. **宽度排序 + 自适应分桶识别（最大 GPU 提速点）**：
   - `PpOcrEngine.RunRecognitionBatches` 在组批前先按 `ScaledWidth` 升序排列所有 `CropSpec`。
   - 动态切分批次：单批最多 `RecMaxBatchSize`（32）条，且当当前候选框的 `ScaledWidth` 超过批首框宽度的 `2.0x`（且已凑够至少 4 条）时提前截断开启下一批，彻底避免 1 条长句把几十个短词拉长到 2000+px 做无效卷积。
   - 识别完成后仍通过 `OcrPostProcessor.SortReadingOrder` 还原标准阅读顺序（对调用方完全透明）。
2. **多核并行预处理 + 缓冲区复用**：
   - `RunDetection` 的双线性缩放+归一化按行使用 `Parallel.For`（当 `detH >= 128`），输入张量缓冲通过 `ArrayPool<float>.Shared` 租借并在 `Run` 结束后归还。
   - `RunRecognitionBatches` 批内多条裁剪图并行预处理（`Parallel.For` 跨 `batchCount`，当 `batchCount >= 4`），`recBuffer` 从 `ArrayPool<float>.Shared` 租借（使用精确切片长度构建 `DenseTensor<float>`，避免将大于所需长度的池数组直接包装成错误尺寸）。
   - `RunDetection` 读取 `outputTensor` 时若为 `DenseTensor<float>` 直接传 `ReadOnlySpan<float>` 给 `OcrPostProcessor.ExtractDetBoxes`（新增 Span 重载，兼容现有 `float[]` 签名），省掉全图 `ToArray()` 拷贝；`ExtractDetBoxes` 内部 `visited`/`stack` 改用 `ArrayPool` 租借。
3. **SIMD 零拷贝 CTC 解码**：
   - `OcrPostProcessor.DecodeCtcGreedy` 新增 `ReadOnlySpan<float>` 重载，在 `PpOcrEngine` 中直接切片 `flatLogits.Slice(bIdx * stepStride, stepStride)` 传入，**彻底消除** `itemLogits` 分配与每行拷贝。
   - 内部每个时间步用 `TensorPrimitives.IndexOfMax(stepSpan)`（AVX2/AVX-512 SIMD）求最大类索引；**仅当 `bestIdx != 0 && bestIdx != prevIdx` 时**才计算该 token 的置信度（若检测到 `bestVal` 已在 `[0, 1]` 且总和接近 1，或按原 `ComputeStepProbability` 逻辑在非空非重步上用 `TensorPrimitives.Min`/`TensorPrimitives.Sum` 加速），跳过 70–90% 的空白/重复帧扫描。
4. **快速截屏路径（`ScreenCaptureHelper`）**：
   - 使用 Win32 `CreateDIBSection`（32bpp top-down BGRA）+ `BitBlt` 直接抓取目标区域像素并拷贝至 `NativePixelBuffer`（`NativeMemory.Alloc`），避免 GDI+ `Bitmap` → `Graphics.CopyFromScreen` → `LockBits` → `Marshal.Copy` 的多层托管/非托管中转（失败时回退原 GDI+ 路径确保兼容），并直接用原生指针调用 `BitmapSource.Create` 构建冻结 `BitmapSource`。
   - `AiWorkerClient.RunOcrAsync` 支持 `ReadOnlyMemory<byte>` 重载（保留原 `byte[]` 重载兼容既有测试），直接从 `NativePixelBuffer` 写入命名共享内存，实现截屏→共享内存全程零托管 LOH 拷贝。

#### 4.3.2 BGM 人声分离 CPU 阶段加速（`MdxVocalSeparator` + `MdxVocalSeparator.Stft`）
1. **零分配 `Fft5120`**：
   - 保留现有 `internal static void Fft5120(double[] real, double[] imag, bool inverse)` 签名以兼容全部现有测试，新增重载 `Fft5120(double[] real, double[] imag, double[] workRe, double[] workIm, bool inverse)` 复用外部工作缓冲，消除单次 8 秒识曲的 1,380 × 80 KB（~110 MB）堆分配。
2. **多核并行 STFT / iSTFT**：
   - `ForwardStft`：各时间帧完全独立，使用 `Parallel.For(0, numFrames, localInit, body, localFinally)`，每线程复用各自的 `(frameRe, frameIm, workRe, workIm)` 四个 5120 长度数组。同时左右声道可连续并行（每个 `ForwardStft` 已打满多核）。
   - `InverseStft`：将帧级 `Fft5120(..., inverse: true)` 与加窗计算拆出为并行阶段写入按帧预分配的时域分片缓冲（或每线程复用临时数组写入帧矩阵），最后单线程顺序执行 overlap-add 累加到 `acc` / `winEnv`——既充分利用 16 核，又**100% 保证浮点加法顺序与确定性精度（`< 1e-12`）**。
3. **减少分块推理拷贝**：
   - `RunChunkedSpectrogramPass` 中 `chunkInput` 从 `ArrayPool<float>` 租借；`RunModelChunk` 改用回调直接接收 `ReadOnlySpan<float>` 消费推理输出（当 `outTensor` 为 `DenseTensor<float>` 时直接读 `dense.Buffer.Span` 累加到 `outLReal/outLImag/outRReal/outRImag`，免去每块 10.5 MB 的 `.ToArray()` 分配）。

#### 4.3.3 OpenVINO NPU 语义嵌入优化（`OpenVinoEmbeddingEngine`）
- 在 `EnsureInitialized` 创建 `_inferRequest` 后，预先获取并缓存其输入张量引用（`input_ids`、`attention_mask`、`token_type_ids`）与输出张量引用（`last_hidden_state`），或在推理循环中直接通过已有 `Tensor` 的 `set_data` 写入当前文本编码数组（减少每次推理 3 次 native `Tensor` 构造与 `set_tensor` 绑定开销；若 `OpenVinoSharp` 2025.4 API 限制复用则安全回退并复用 `long[]` 编码缓冲，避免 `BertWordPieceTokenizer.Encode` 每次分配 3 个 `long[256]` 数组）。
- 实测确认优化后 NPU 单条推理与批量推理均保持 0 MiB RTX 5060 显存占用与相同余弦检索得分。

#### 4.3.4 本地 LLM 与设置项清理
- **确认 `llama-server` 提示词缓存**：核查 `llama.cpp b12939` 默认 slot prompt cache 行为（确认多轮追问的 prefix cache 命中率），保持已验证最优参数 `--load-mode none -fa on -ctk q8_0 -ctv q8_0 --reasoning-budget 0` 不变。
- **清理未接线设置项**：`EdgeSenseConfig.SchemeBLocalQuickTranslate` 目前在设置 UI 有复选框但未接入路由（因默认已是本地 Qwen3-VL-8B 优先、云端按需开启）。从设置 UI 移除该误导性复选框，保留 `EdgeSenseConfig` 属性以避免旧 `config.json` 反序列化报错。

---

### 4.4 工作流四：隐私提交清理、文档与安装包发布

1. **匿名历史清理**：
   - 在 `public-release` 分支上将 `ab7efc8` 重写为匿名作者 `EdgeSense Dev <noreply@users.noreply.github.com>`（保留 `969cfd8`、`78eb5ae` 已有匿名提交），后续全部 v2 优化提交均使用相同匿名身份。
   - 推送前执行全仓敏感信息与作者审计（检查 `git log --format="%h %an <%ae>"` 与 tracked files 中的路径/密钥/大文件），推送到 `origin/main`（必要时对 `ab7efc8` 这一条修正使用 `--force-with-lease`）。
2. **文档与安装包更新**：
   - 更新 `README.md`，补充 Inno Setup 安装包与 `tools/fetch-assets.ps1` 使用说明、v1.1.0 动效/空间/性能优化要点及更新后的体积数据。
   - 使用瘦身后的 `app/` 重新构建 `EdgeSense-Setup-1.1.0.exe` 并跑静默安装 + `--smoke-test` 验证。

---

## 5. 验收与实测指标（Verification Plan）

本版优化以**前后实测对比数据**作为验收依据（所有结果记录于验收总结中）：
1. **自动化测试**：`scripts\build.ps1 test` 全量通过（现有 133 项 + 新增动效/池化/OCR 分桶与 SIMD CTC/STFT 并行/缓存治理/LLM 裁剪/单实例等单测，0 失败 0 警告）。
2. **空间实测对比**：
   - `app/` 目录总大小（基线 `187.23 MB` → 目标 `≤ 130 MB`）
   - `runtime/llama/` 目录总大小（基线 `808.23 MB` → 记录精简后大小，预期降约 `15.5 MB`）
   - `data/cache/` 目录总大小（基线 `220.86 MB` → 治理后大小）
   - 安装包 `.exe` 体积对比（基线 `~28 MB`）
3. **性能与内存实测对比（本机硬件实跑）**：
   - PP-OCRv4 全屏多行样本热态耗时对比（Arc 140T）
   - BGM 8 秒立体声 STFT/iSTFT + MDX-Net 总耗时对比（Arc 140T）
   - OpenVINO NPU + Arc + CPU 三级回退验证（确认裁剪未用前端后全部正常，且 NPU 保持 0 MiB RTX 5060 占用）
   - 内存双项验证：
     - 冷启动 `EdgeSense.Shell.exe --smoke-test` 基线（`WorkingSetMB <= 105` / `PrivateMemoryMB <= 55`）
     - 截屏释放与重窗口回收单测/实测：确认 `CapturedFrame.Dispose()` 立即释放原生帧内存且闲置回收后 `DrawerSessionState` 完整保留
   - Zero-C: 盘审计（`%LOCALAPPDATA%\EdgeSense` / `%APPDATA%\EdgeSense` 不存在）
4. **隐私审计**：`origin/main` 全部提交作者均为 `EdgeSense Dev <noreply@users.noreply.github.com>`，无真实姓名或个人路径。

---

## 6. 留给构建者的实现细节（Left to Builder）

- 具体的辅助类命名与文件拆分位置（例如 `SpringPresets`、`ThumbnailCache`、`CacheMaintenanceService` 等）。
- 弹簧刚度/阻尼最终数值微调（满足“打开轻快带轻微弹性、关闭干脆无过冲”的体感要求即可）。
- 缩略图 LRU 缓存容量（建议 48–64）、AI 流式刷新间隔（建议 25–40 ms）与重窗口闲置释放时长（建议 45–90 s）的具体常数。
- 单元测试文件组织方式与性能基准测试脚本写法（临时脚本放 `E:\Project\temp-builds\`，验收完清理）。

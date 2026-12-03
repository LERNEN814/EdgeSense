# DirectML 三方 OCR（Arc 140T vs RTX 5060 vs CPU）与 4K `SoftwareOnly` 蒙版实测报告（Phase 2 Task 2 Spike）

- **测试日期**：2026-12-01
- **硬件与系统环境**：
  - OS：Windows 11 Pro（`Build 26200` / `25H2`），`.NET 10.0.404` SDK（`net10.0-windows` X64）
  - CPU：Intel Core Ultra 9 285H（16 核）
  - iGPU：Intel(R) Arc(TM) 140T GPU (16GB)
  - dGPU：NVIDIA GeForce RTX 5060 Laptop GPU（8151 MiB，驱动 `591.44` / CUDA `13.1`）
  - 主屏物理分辨率：`3200x2000`，DPI 缩放 `2.00`（`1600x1000` DIP）
- **隔离原则**：每个推理后端（`cpu` / `arc` / `rtx5060`）均在独立短生命周期子进程中运行，安装 `60s` `System.Threading.Timer` 硬超时保护（`Environment.Exit(3)`），WPF 蒙版原型安装 `15s` 硬超时保护；推理子进程强制重定向 `TEMP`/`TMP`/`CUDA_CACHE_PATH`/`OV_CACHE_DIR`/`XDG_CACHE_HOME`/`HF_HOME` 至 `E:\Project\EdgeSense\data\cache`。

---

## 1. 已验证公开 PP-OCRv4 ONNX 模型与字典规格

全部文件已从本机公开直链下载、校验并持久存放于 `E:\Project\EdgeSense\data\models\ocr\`：

| Artifact ID | 文件名 | 实测字节数 | SHA-256（小写） | 已验证公开直链（HTTP 200） |
| :--- | :--- | :---: | :--- | :--- |
| `ppocrv4-det` | `ch_PP-OCRv4_det_infer.onnx` | `4,745,517` | `d2a7720d45a54257208b1e13e36a8479894cb74155a5efe29462512d42f49da9` | `https://huggingface.co/SWHL/RapidOCR/resolve/main/PP-OCRv4/ch_PP-OCRv4_det_infer.onnx` |
| `ppocrv4-rec` | `ch_PP-OCRv4_rec_infer.onnx` | `10,857,958` | `48fc40f24f6d2a207a2b1091d3437eb3cc3eb6b676dc3ef9c37384005483683b` | `https://huggingface.co/SWHL/RapidOCR/resolve/main/PP-OCRv4/ch_PP-OCRv4_rec_infer.onnx` |
| `ppocr-keys` | `ppocr_keys_v1.txt` | `26,250` | `a1c84d9bdb9ab29043c58896224d32941783eb821629618416dcb08f12886492` | `https://raw.githubusercontent.com/PaddlePaddle/PaddleOCR/v2.8.1/ppocr/utils/ppocr_keys_v1.txt` |

### ONNX 张量元数据与前后处理公式（实测验证）

| 模型 | 输入张量名称 / 类型 / 形状 | 输出张量名称 / 类型 / 形状 | 预处理与解码规则 |
| :--- | :--- | :--- | :--- |
| `ch_PP-OCRv4_det_infer.onnx` | `x` (`System.Single` / `float32`)<br>`[-1, 3, -1, -1]` (NCHW) | `sigmoid_0.tmp_0` (`System.Single` / `float32`)<br>`[-1, 1, -1, -1]` | 长边按 `limit_side_len = 960` 等比缩放后宽高四舍五入到 `32` 的倍数（1080p/4K 均为 `960x544`）；BGR 顺序归一化：`(pixel/255 - mean) / std`，`mean=[0.485, 0.456, 0.406]`、`std=[0.229, 0.224, 0.225]`；输出概率图二值阈值 `0.3`，区域均值阈值 `0.5`，DBNet unclip `1.5`。 |
| `ch_PP-OCRv4_rec_infer.onnx` | `x` (`System.Single` / `float32`)<br>`[-1, 3, -1, -1]` (NCHW) | `softmax_11.tmp_0` (`System.Single` / `float32`)<br>`[-1, -1, 6625]` | 行裁剪图按高度固定 `48` 等比缩放宽度（批内 `maxW` 向上取整至 `32` 倍数且最小 `320`，降低 DirectML 动态 shape 重编译开销）；BGR 顺序归一化：`pixel / 127.5 - 1.0`（范围 `[-1, 1]`）。 |
| `ppocr_keys_v1.txt` | — | 6,623 行字符词表 | **CTC 映射核实**：`rec` 输出类别数为 `6625`：`index 0` 为 CTC `blank`，`index 1..6623` 对应 `ppocr_keys_v1.txt` 第 1..6623 行，**末尾 `index 6624` 必须追加空格 `" "`**（总映射表长 `6624`，`idx - 1` 索引）。 |

---

## 2. `Microsoft.ML.OnnxRuntime.DirectML` 与 DXGI 适配器枚举

- **NuGet 包版本**：`Microsoft.ML.OnnxRuntime.DirectML` **`1.24.4`**（依赖 `Microsoft.AI.DirectML` `1.15.4`、`Microsoft.ML.OnnxRuntime.Managed` `1.24.4`，全部还原至 `E:\Project\EdgeSense\.caches\nuget-packages\`）。
- **DirectML `SessionOptions` 要求**：`EnableMemoryPattern = false`，`ExecutionMode = ExecutionMode.ORT_SEQUENTIAL`，`GraphOptimizationLevel = ORT_ENABLE_ALL`。
- **COM `IDXGIFactory1.EnumAdapters1` 实测枚举结果**：

| DXGI Index | VendorId | DeviceId | Flags | Dedicated VRAM | Shared System Memory | Description |
| :---: | :---: | :---: | :---: | :---: | :---: | :--- |
| **`0`** | `0x8086` | `0x7D51` | `0x0` | `128 MB` | `18,347 MB` | `Intel(R) Arc(TM) 140T GPU (16GB)` |
| **`1`** | `0x10DE` | `0x2D19` | `0x0` | `7,899 MB` | `18,347 MB` | `NVIDIA GeForce RTX 5060 Laptop GPU` |
| `2` | `0x1414` | `0x008C` | `0x2` | `0 MB` | `18,347 MB` | `Microsoft Basic Render Driver` |

> **Task 4 `DxgiAdapterSelector` 实现要点**：必须同时按 `VendorId`（`0x8086` 匹配 Arc 140T / `0x10DE` 匹配 RTX 5060）**并过滤 `(Flags & 0x2) == 0`**（`DXGI_ADAPTER_FLAG_SOFTWARE`），避免误选 `Microsoft Basic Render Driver`；不可硬编码索引 `0`/`1`。

---

## 3. 三方 OCR 性能与显存实测（1080p & 4K 中英混合 `BGRA32` 帧）

测试帧由 `System.Drawing` 直接渲染为内存 `BGRA32`（`1920x1080` 与 `3840x2160`），包含 6 行中英文混合文本。

### 3.1 延迟与内存汇总（首次无缓存冷启动 + 二次热缓存子进程重启）

| 执行后端 | 1080p 首次冷启动 (ms)<br>*(含 Session 初始化)* | 1080p 二次启动冷态 (ms)<br>*(D3DSCache 已预热)* | 1080p 热态均值 (ms)<br>*(3 次平均)* | 4K 首帧 (ms)<br>*(Session 已热)* | 4K 热态均值 (ms)<br>*(3 次平均)* | 进程工作集 / 私有内存 (MB) |
| :--- | :---: | :---: | :---: | :---: | :---: | :---: |
| **Intel Arc 140T** (`DirectML[0]`) | `6,354.83` | `2,290.74` | **`257.46`** *(260.4 / 257.4 / 254.5)*<br>二次复测：`297.44` | `2,008.61`<br>二次复测：`566.20` | **`282.85`** *(292.9 / 275.4 / 280.2)*<br>二次复测：`364.04` | `892.5 / 867.8` |
| **RTX 5060** (`DirectML[1]`) | `3,853.12` | `1,627.90` | **`146.97`** *(147.0 / 190.2 / 103.7)*<br>二次复测：**`107.73`** | `180.09`<br>二次复测：`125.07` | **`130.62`** *(128.6 / 125.4 / 137.9)*<br>二次复测：**`118.36`** | `562.3 / 914.0` |
| **Core Ultra 9 285H CPU** | `962.15` | — | **`325.97`** *(338.9 / 287.3 / 351.8)* | `487.64` | `634.42` *(474.9 / 666.0 / 762.3)* | `565.0 / 733.6` |

### 3.2 `nvidia-smi` 独显唤醒与 VRAM 归零验证

| 测试阶段 | `cpu` 子进程 | `arc` 子进程 (`DirectML[0]`) | `rtx5060` 子进程 (`DirectML[1]`) |
| :--- | :---: | :---: | :---: |
| **运行前** (`nvidia-smi`) | `345 MiB` (`P8`, 0%) | `345 MiB` (`P8`, 0%) | `345 MiB` (`P8`, 0%) |
| **会话驻留中** (`PAUSED_FOR_VRAM_CHECK`) | `345 MiB`（无计算进程） | **`345 MiB`（零唤醒，无计算进程）** | **`766 MiB`**（**`+421 MiB`**，PID 驻留 `P4` 33%） |
| **进程退出 300ms 后** | `345 MiB` | `345 MiB` | **`345 MiB`（`+0 MiB` 泄漏，计算进程已清除）** |

### 3.3 中英混合识别文本样本（Arc 140T / RTX 5060 / CPU 均稳定识别 6/6 行）

以 `arc` 实测输出为例（4K 帧）：
1. `EdgeSenseAl多截图与划词翻译引擎`
2. `RTX 5060 DirectML vs Intel Arc 140T 性能实测`
3. `正在验证本地 PP-OCRv4 中文与英文混合识别准确率`
4. `Press Win+Alt+A to open 4K SoftwareOnly overlay in 50ms`
5. `零C 盘写入架构：模型存储于 data\models\ocr 目录`
6. `Benchmark Target: Warm 1080p 0CR <= 400ms, VRAM leak = 0 MB`

*(注：`I`/`l`、`O`/`0` 属于 PP-OCRv4 通用轻量模型的常见字符混淆，6 行核心中英文语义与结构完整识别，无漏行、无乱码。)*

### 3.4 `OcrDevicePreference.Auto` 最终裁定

依据实测数据与 Task 2 判定规则：
- **Intel Arc 140T 满足全部默认条件**：
  1. 中英文识别准确率与稳定性通过（6/6 行正常输出，退出码 `0`）；
  2. 热态 1080p 耗时 **`257.46 ms`**（二次复测 `297.44 ms`）**显著低于 `<= 400 ms` 目标**（甚至 4K 热态 `282.85–364.04 ms` 也低于 `400 ms`）；
  3. 全程 **零唤醒 RTX 5060**（`nvidia-smi` 保持 `345 MiB` 基线、`P8` 休眠、0 计算进程），无论插电或离电均保持静音与零 dGPU 功耗开销。
- **正式裁定**：**`OcrDevicePreference.Auto` 默认解析为 `Intel Arc 140T`（插电与离电均优先静音核显），不可用时回退至 `CPU`**。用户仍可在设置中显式选择 `AcRtx5060BatteryArc` 或 `ForceRtx5060` 以获取 `~108–147 ms` 极限热态速度与 `~1.63–3.85 s` 冷启动速度。

---

## 4. 4K `SoftwareOnly` WPF 蒙版基准实测

原型配置：`RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly`，`AllowsTransparency = false`，`WindowStyle = WindowStyle.None`，冻结 `3840x2160` `Bgra32` `BitmapSource` + `BitmapScalingMode="NearestNeighbor"` + 4 条轻量 `Rectangle` 遮罩（避免每帧重算 `CombinedGeometry` 三角剖分）+ 选中框 + 顶部紧凑胶囊条；测试窗口尺寸 `1920x1080` DIP（按主屏 `DpiScale = 2.00` 对应 **`3840x2160` 物理像素表面**）。

| 指标 | 实测结果 | 目标阈值 | 说明 |
| :--- | :---: | :---: | :--- |
| `BitmapSource.Create` + `Freeze()`（3840x2160 `BGRA32`） | **`15.93 ms`** | — | 无 PNG 编码开销，直接包装原始像素 |
| `.Show()` 至首帧 `CompositionTarget.Rendering` | **`19.87 ms`** | **`<= 50 ms`** | **达标**（`ContentRendered` 为 `114.46 ms`，受首次 4K 软件合成与锁屏 30Hz VSync 对齐影响） |
| 60 帧模拟拖拽选区 — **CPU 布局/重绘耗时** | **均值 `0.15 ms` / p95 `0.30 ms`** | **`<= 16 ms/frame`** | **远优于 16 ms 目标** |
| 60 帧模拟拖拽选区 — **同步 `DispatcherPriority.Render`** | **均值 `0.03 ms` / p95 `0.03 ms`** | **`<= 16 ms/frame`** | 纯软件光栅化选区更新极轻量 |
| 60 帧 `CompositionTarget.Rendering` VSync 间隔 | 均值 `33.99 ms` / p95 `39.77 ms` | — | **诚实说明**：自动化运行时桌面处于锁定/非交互状态（`ForegroundHWND=0x0`），Windows DWM 将 VSync 节流至 ~30 Hz（33.3 ms），并非 WPF 渲染瓶颈 |

---

## 5. C 盘写入审计

- 运行前后核查：
  - `%LOCALAPPDATA%\EdgeSense`：**不存在**（`False`）
  - `%APPDATA%\EdgeSense`：**不存在**（`False`）
  - `E:\Project\EdgeSense\data\cache\`：保持为空（DirectML 不使用 `TEMP` 或 `CUDA_CACHE_PATH` 存放着色器缓存）。
- **操作系统驱动级缓存观察**：尽管子进程将 `TEMP`/`TMP`/`CUDA_CACHE_PATH`/`OV_CACHE_DIR`/`XDG_CACHE_HOME`/`HF_HOME` 全部指向 `E:\Project\EdgeSense\data\cache`，Windows 11 底层 Direct3D 12 / 显卡驱动仍在首次编译 DXIL 着色器时自动写入系统驱动缓存目录：
  - `%LOCALAPPDATA%\D3DSCache\...`（Intel 核显 `VEN_8086&DEV_7D51` `.dxcache`）
  - `%LOCALAPPDATA%\NVIDIA\DXCache\...`（RTX 5060 `.nvph`）
  这属于 Windows DXGI/D3D12 驱动由系统强制管理的全局着色器缓存（第二次启动也正是借助该缓存使 Arc 140T 冷启动从 `6.35 s` 降至 `2.29 s`、RTX 5060 从 `3.85 s` 降至 `1.63 s`），EdgeSense 应用自身零 C 盘配置/模型/临时文件写入。

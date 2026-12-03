# Phase 3B 硬件与网络实测报告：OpenVINO NPU 语义向量 + DirectML MDX-Net 人声分离 + Shazam 接口验证（Task 2 Spike）

- **测试日期**：2026-12-03
- **硬件与系统环境**：
  - OS：Windows 11（`net10.0-windows` x64）
  - CPU：Intel(R) Core(TM) Ultra 9 285H
  - NPU：Intel(R) AI Boost（OpenVINO `NPU` 插件 `2025.4.0-20398-7a975177ff4-releases/2025/4`）
  - iGPU：Intel(R) Arc(TM) 140T GPU（`DXGI[0]`，OpenVINO `GPU.0`，`128 MiB` 专用 + `16 GB` 共享）
  - dGPU：NVIDIA GeForce RTX 5060 Laptop GPU（`DXGI[1]`，OpenVINO `GPU.1`，`7899 MiB` DXGI / `8151 MiB` `nvidia-smi`）
  - NuGet 兼容组合（同进程零 DLL 冲突）：
    - `Microsoft.ML.OnnxRuntime.DirectML` `1.24.4`
    - `OpenVINO.CSharp.API` `2025.4.0`
    - `OpenVINO.runtime.win` `2025.4.0`（注：还原时带出 `NU1701` 兼容警告，因原生包声明为 `.NETFramework` 目标，生产工程引入时可附 `<NoWarn>NU1701</NoWarn>`）
  - 缓存与零 C 盘隔离：所有 NuGet/CLI/TEMP 指向 `E:\Project\EdgeSense\.caches\...`，`OV_CACHE_DIR` 与 OpenVINO `CACHE_DIR` 指向 `E:\Project\EdgeSense\data\cache\openvino`。

---

## 1. 已验证生产模型资产坐标（SHA-256 全量校验通过）

| 模块 | Asset ID | 本地文件名 | 实测字节数 | SHA-256（小写） | 已验证 HuggingFace 直链 |
| :--- | :--- | :--- | :---: | :--- | :--- |
| **BGM 人声分离** | `uvr-mdx-inst-hq4` | `UVR-MDX-NET-Inst_HQ_4.onnx` | `59,074,342` | `3c4b5b9b05090fdf238f38ba5046813982d50e2a652e9cb3324ea79720c3c9c8` | `https://huggingface.co/aaatmy/uvr-mdx-net-onnx/resolve/main/UVR-MDX-NET-Inst_HQ_4.onnx` |
| **NPU 语义向量** | `bge-small-zh-v1.5-onnx` | `model.onnx` *(FP16)* | `47,497,427` | `60d0fe5eb8d4e251d4b24dff010a2625c10a013503f0d09f625e8a9b0311315f` | `https://huggingface.co/Xenova/bge-small-zh-v1.5/resolve/main/onnx/model_fp16.onnx` |
| **WordPiece 词表** | `bge-small-zh-v1.5-vocab` | `vocab.txt` | `109,540` | `45bbac6b341c319adc98a532532882e91a9cefc0329aa57bac9ae761c27b291c` | `https://huggingface.co/Xenova/bge-small-zh-v1.5/resolve/main/vocab.txt` |

> **选型说明**：`onnx-community/bge-small-zh-v1.5-ONNX` 将权重拆分为 `.onnx` + `.onnx_data` 双文件，而 `Xenova/bge-small-zh-v1.5` 为单文件自包含 ONNX（无外部 `.onnx_data`），更契合便携单文件资产管理；`vocab.txt` 实测 `21,128` 行且仅含小写英文（无 `'A'`），故分词器必须强制 `do_lower_case = true`。

---

## 2. 实验 1：Intel AI Boost NPU + `bge-small-zh-v1.5`（OpenVINO.CSharp.API）

### 2.1 同进程共存与设备枚举
- 在同一 `net10.0-windows` x64 进程中同时加载 `OpenVinoSharp.Core` 与 `Microsoft.ML.OnnxRuntime.DirectML` `1.24.4`，无原生 DLL 名冲突或加载异常。
- `core.get_available_devices()` 枚举 4 个设备：
  - `CPU`：`Intel(R) Core(TM) Ultra 9 285H`
  - `GPU.0`：`Intel(R) Arc(TM) 140T GPU (16GB) (iGPU)`
  - `GPU.1`：`NVIDIA GeForce RTX 5060 Laptop GPU (dGPU)`
  - `NPU`：`Intel(R) AI Boost`

### 2.2 动态 Shape 与 ONNX 输入/输出元数据
- **ONNX Metadata**（`model_fp16.onnx`）：
  - 输入：`input_ids` (`Int64 [-1, -1]`)、`attention_mask` (`Int64 [-1, -1]`)、`token_type_ids` (`Int64 [-1, -1]`)
  - 输出：`last_hidden_state` (`Float [-1, -1, 512]`)
- **动态 Shape 实测失败（预期）**：不调用 `model.reshape(...)` 直接在 `NPU` 编译 `model_fp16.onnx` 抛出 `ZE_RESULT_ERROR_INVALID_ARGUMENT (0x78000004)`（`[NPU_VCL] Compiler returned msg: Got negative shape dim bound: '-1'`）。**必须**静态 `model.reshape(...)` 至固定 `[1, seqLen]`。
- **意外兼容发现**：`Xenova/bge-small-zh-v1.5/onnx/model_fp16.onnx` 在 `OnnxRuntime 1.24.4` CPU 默认图优化（`SimplifiedLayerNormFusion`）下会初始化崩溃，而 OpenVINO（`NPU` / `GPU.0` / `CPU`）可完整加载并执行。

### 2.3 模型变体 × 静态长度 × 设备横向实测

测试语义对（L2 归一化余弦相似度）：
- **Query**：`"上周存的报销发票"`
- **Doc A（相关）**：`"增值税电子普通发票 金额500元 餐饮报销单"`
- **Doc B（无关）**：`"强化学习PPO算法与策略梯度优化论文笔记"`

| 变体 | 静态 Shape | 设备 | 冷编译 (ms) | 热缓存编译 (ms) | 单次推理 (ms) | `[CLS]` Cos(Q,A) / Cos(Q,B) / 差值 | Mean Cos(Q,A) / Cos(Q,B) | 结论 |
| :--- | :---: | :--- | :---: | :---: | :---: | :---: | :---: | :--- |
| `model_quantized.onnx` (24.0 MB) | `[1, 128]` | `NPU` | `2,744.6` | `51.9` | `42.05` | `0.9055` / `0.9166` / **`-0.0111`** | `0.8004` / `0.7925` | **淘汰**：NPU 下动态量化退化且排序倒挂 |
| `model_quantized.onnx` (24.0 MB) | `[1, 128]` | `GPU.0` | `3,414.6` | `414.3` | `4.26` | `0.6398` / `0.2478` / `+0.3920` | `0.6069` / `0.2383` | 仅作对比 |
| `model_quantized.onnx` (24.0 MB) | `[1, 128]` | `CPU` | `405.4` | `383.4` | `10.69` | `0.6433` / `0.2464` / `+0.3968` | `0.6085` / `0.2424` | 仅作对比 |
| **`model_fp16.onnx` (47.5 MB)** | `[1, 128]` | **`NPU`** | `1,372.9` | **`34.2`** | **`5.12`** | **`0.6211` / `0.2273` / `+0.3938`** | `0.5894` / `0.2221` | 可用 |
| `model_fp16.onnx` (47.5 MB) | `[1, 128]` | `GPU.0` | `1,161.6` | `1,675.5` | `1.92` | `0.6213` / `0.2274` / `+0.3939` | `0.5896` / `0.2219` | 热编译慢于 NPU |
| `model_fp16.onnx` (47.5 MB) | `[1, 128]` | `CPU` | `223.1` | `268.1` | `6.69` | `0.6211` / `0.2272` / `+0.3939` | `0.5893` / `0.2217` | 回退基线 |
| **`model_fp16.onnx` (47.5 MB)** | **`[1, 256]`** | **`NPU`** | `1,477.3` | **`34.6`** | **`8.28`** | **`0.6211` / `0.2273` / `+0.3938`** | `0.5894` / `0.2221` | **胜出默认**：2x 文本窗口、34.6 ms 热加载、8.28 ms 推理 |
| `model_fp16.onnx` (47.5 MB) | `[1, 256]` | `GPU.0` | `1,205.7` | `1,633.8` | `2.47` | `0.6213` / `0.2274` / `+0.3939` | `0.5895` / `0.2218` | 备选 |
| `model_fp16.onnx` (47.5 MB) | `[1, 256]` | `CPU` | `223.6` | `271.3` | `12.20` | `0.6211` / `0.2272` / `+0.3939` | `0.5893` / `0.2217` | 备选回退 |
| `model.onnx` (94.9 MB) | `[1, 128]` | `NPU` | `1,310.9` | `43.9` | `5.00` | `0.6211` / `0.2273` / `+0.3938` | `0.5894` / `0.2221` | 与 FP16 同精度但体积翻倍 |

### 2.4 NPU 零独显唤醒证明（`nvidia-smi`）
在单独 NPU 进程 (`exp1-npu`) 执行前、运行中（多次采样 `alive=True`）及退出后轮询 `nvidia-smi`：
- 运行前：`348 MiB / 8151 MiB`，`utilization.gpu = 0 %`
- NPU 编译与 103 次推理运行中：`348 MiB`，`utilization.gpu = 0 %`，`SpikeApp` 未出现在计算进程列表（**0 MiB RTX 5060 显存唤醒**）
- 退出后：`348 MiB`

---

## 3. 实验 2：MDX-Net ONNX 人声分离（DirectML Arc 140T vs RTX 5060 vs CPU）

### 3.1 模型参数与 STFT 规范（`UVR-MDX-NET-Inst_HQ_4.onnx`）
- **输入 / 输出张量**：`input` (`Float32 [-1, 4, 2560, 256]`) -> `output` (`Float32 [-1, 4, 2560, 256]`)
- **STFT 参数**（已由 `aaatmy/uvr-mdx-net-onnx/manifest.json` 与自研 5120 点混合基 FFT 实测确认，`dftErr = 4.94E-13`、`roundtripMaxErr = 3.11E-14`）：
  - `sample_rate = 44100` Hz，立体声双声道（4 平面：`[L_real, L_imag, R_real, R_imag]`）
  - `n_fft = 5120`，`hop_length = 1024`，周期性 Hann 窗 + `center=True`（左右各补 `2560` 零样本）
  - `dim_f = 2560`（取前 2560 频点，丢弃 Nyquist 第 2560 bin；iSTFT 时补 `0+0j` 并做共轭对称重建）
  - `dim_t = 256` 帧/块；`compensate = 1.019f`
- **DXGI 硬件适配器枚举**（过滤 `Flags & 0x2 == 0`）：
  - `DirectML[0]`：`Intel(R) Arc(TM) 140T GPU (16GB)` (`Vendor=0x8086`)
  - `DirectML[1]`：`NVIDIA GeForce RTX 5060 Laptop GPU` (`Vendor=0x10DE`, `7899 MiB`)

### 3.2 8 秒 44.1 kHz 立体声分离耗时与显存实测（2 chunks）

| 目标设备 | 冷会话加载 (ms) | 首轮总耗时 (ms) | 热态总耗时 (ms) | 细分耗时（STFT / 推理 / iSTFT） | RTX 5060 峰值 VRAM | 退出后 VRAM |
| :--- | :---: | :---: | :---: | :--- | :---: | :---: |
| **Intel Arc 140T (`DirectML[0]`)** | `507.1` | `1,083.6` | **`984.8`** | `83.9 / 833.1 / 67.6 ms` | **`0 MiB` 增量** (`348 MiB`) | `348 MiB` |
| **RTX 5060 (`DirectML[1]`)** | `730.4` | `459.1` | **`394.3`** | `86.2 / 240.7 / 67.0 ms` | `1,398 MiB` (`+1,050 MiB`) | `348 MiB` (0 泄漏) |
| **CPU (Ultra 9 285H)** | `125.6` | `2,553.5` | `2,535.4` | `118.1 / 2,328.8 / 88.3 ms` | `0 MiB` 增量 (`348 MiB`) | `348 MiB` |

> **关键裁定**：`Intel Arc 140T` 可在 **< 1 秒（`984.8 ms` 热态）** 内完成整段 8 秒人声分离且**完全不唤醒 RTX 5060**（避免与常驻占满 `7,108 MiB` 的本地视觉大模型 `Qwen3-VL-8B` 抢显存，同时保持静音低功耗）。

---

## 4. 实验 3：Shazam Discovery v5 指纹识别接口实测

- **接口 URL**：`POST https://amp.shazam.com/discovery/v5/en/US/iphone/-/tag/{uuid1}/{uuid2}?sync=true&webv3=true&sampling=true&connected=&shazamapiversion=v3&sharehub=true&hubv5minorversion=v5.1&hidelb=true&video=v3`
- **请求头**：`Content-Type: application/json`、`Accept: application/json`、`Accept-Language: en-US,en;q=0.9`、`User-Agent: Dalvik/2.1.0 ...`
- **签名格式**：纯 C# 16 kHz / 2048-FFT / 128-hop（125 passes/s）4 频带峰值星座 -> 48 字节小端 `RawSignatureHeader`（`magic1=0xCAFE2580`、`magic2=0x94119C00`、IEEE CRC32、`sampleRateCode=3`、`0x40000000` + `0x60030040..43` TLV 载荷）-> `data:audio/vnd.shazam.sig;base64,...`（实测 6 秒信号生成 `3,456` 字节，`673` 个峰值）。
- **请求体关键字段**：`signature.uri`、`signature.samplems`、`timestamp`（Unix ms）、`timezone`、`geolocation.{altitude,latitude,longitude}`。
- **实测响应**：
  - **HTTP 状态**：`200 OK`
  - **端到端耗时**：`1,759.6 ms`
  - **响应体**：`{"matches":[],"location":{"latitude":45.0,"longitude":2.0,"altitude":300.0,"accuracy":0.01},"timestamp":1796288993173,"timezone":"America/New_York","tagid":"7A7D7CD2-FCD1-48F0-AC44-A43EBBB307D4"}`

---

## 5. 架构裁定与 Task 3–6 实现约束

1. **BGM 分离默认路由（`BgmDevicePreference.Auto`）**：复用 `OcrDeviceRouting` 规则，默认走 **Intel Arc 140T (`DirectML[0]`)** 并以 CPU 作为回退；仅当用户显式配置 `ForceRtx5060` 或 `AcRtx5060BatteryArc`（插电）时才使用 RTX 5060 (`DirectML[1]`)。
2. **NPU 语义嵌入引擎（`NpuEmbeddingEngine`）**：
   - 使用 `model_fp16.onnx`（本地保存为 `data\models\embedding\model.onnx`），**禁止**使用 `model_quantized.onnx`。
   - 初始化时必须调用 `model.reshape(...)` 固定为 **`[1, 256]`**，并设置 `CACHE_DIR = EdgeSensePaths.OpenVinoCacheDir`。
   - 设备回退链：`NPU` -> `GPU.0`（Arc 140T，不触碰 `GPU.1` RTX 5060）-> `CPU`。
   - 分词采用 WordPiece 严格小写（`do_lower_case = true`），池化采用 **`[CLS]`（token 0）+ L2 归一化**（严格对齐 `BAAI/bge-small-zh-v1.5` 官方配置且实测语义区分度最高 `+0.3938`）。
3. **零 C 盘验证结果**：
   - `%LOCALAPPDATA%\EdgeSense`：`False`
   - `%APPDATA%\EdgeSense`：`False`
   - 已验证生产模型保留于 `E:\Project\EdgeSense\data\models\audio\UVR-MDX-NET-Inst_HQ_4.onnx` 与 `E:\Project\EdgeSense\data\models\embedding\{model.onnx, vocab.txt}`。

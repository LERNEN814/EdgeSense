# RTX 5060 Blackwell `llama-server` 与 `Qwen3-VL-8B-Instruct` 实测报告（Phase 3A Task 2 Spike）

- **测试日期**：2026-12-03
- **硬件与系统环境**：
  - OS：Windows 11（`Microsoft Windows NT 10.0.26200.0`），`.NET 10.0.404` SDK
  - CPU：Intel Core Ultra 9 285H（16 线程）
  - iGPU：Intel(R) Arc(TM) 140T GPU（`Vulkan0`，`18347 MiB` 共享内存）
  - dGPU：NVIDIA GeForce RTX 5060 Laptop GPU（Blackwell `sm_120`，`8151 MiB` `nvidia-smi` / `8150 MiB` CUDA / `7899 MiB` Vulkan，驱动 `591.44`，报告 CUDA `13.1`）
  - 内存策略：用户 32 GB 系统内存用于虚拟机工作负载；`llama-server.exe` 全程处于 `90s` 硬超时看门狗保护下，所有子进程强制重定向 `TEMP`/`TMP`/`CUDA_CACHE_PATH`/`XDG_CACHE_HOME` -> `E:\Project\EdgeSense\data\cache`。

---

## 1. 已验证公开模型与 `llama.cpp` Windows 运行时资产坐标

### 1.1 `Qwen/Qwen3-VL-8B-Instruct-GGUF`（HuggingFace & ModelScope SHA-256 一致）

> **命名纠正**：HuggingFace 官方仓库实际文件名为 `Qwen3VL-8B-Instruct-Q4_K_M.gguf`（`Qwen3VL` 无连字符）与 `mmproj-Qwen3VL-8B-Instruct-Q8_0.gguf`（原占位符 `Qwen3-VL-...` 与 `F16` 已修正）。选用 `Q8_0` 视觉投影仪（717.4 MiB）替代 `F16`（1.16 GB），在 RTX 5060 8 GB 显存下额外保留 ~407 MiB KV 缓存余量。

| Asset ID | 文件名 | 实测字节数 | SHA-256（小写，本地全量校验通过） | 已验证公开直链 |
| :--- | :--- | :---: | :--- | :--- |
| `qwen3-vl-8b-model` | `Qwen3VL-8B-Instruct-Q4_K_M.gguf` | `5,027,784,800` | `67d1659bfe71b89d50b45a4ad1a9e5b997e5bb16ce5da66a6a6167abd569e9e2` | `https://huggingface.co/Qwen/Qwen3-VL-8B-Instruct-GGUF/resolve/main/Qwen3VL-8B-Instruct-Q4_K_M.gguf` |
| `qwen3-vl-8b-mmproj` | `mmproj-Qwen3VL-8B-Instruct-Q8_0.gguf` | `752,289,728` | `c6ba85508d82f42590e6eb77d5340369ab6fecf107a7561d809523d8aa5f3bfd` | `https://huggingface.co/Qwen/Qwen3-VL-8B-Instruct-GGUF/resolve/main/mmproj-Qwen3VL-8B-Instruct-Q8_0.gguf` |

### 1.2 `ggml-org/llama.cpp` Release `b12939` Windows x64 运行时对比

> 注：GitHub `/releases/latest` 当前指向 `v1.1.0`（无 Windows 二进制资产），Windows 预编译包位于持续构建版本 **`b12939`**（发布于 `2026-12-03T02:53:52Z`）。此外，`win-cuda-*` 主包不包含 CUDA 运行时 DLL（单独运行 `--list-devices` 输出 `(none)`），必须与对应的 `cudart-llama-bin-win-cuda-*` 解压至同一目录。

| Asset ID / 候选包 | 文件名 | 字节数 | SHA-256（小写） | 本机 RTX 5060 适配结论 |
| :--- | :--- | :---: | :--- | :--- |
| `llama-server-win` (**胜出**) | `llama-b12939-bin-win-cuda-13.5-x64.zip` | `234,604,322` | `5886cf4e6b2493620a437b1f0653401458d64c1e54d5c20c0e4e2d4cd9380696` | **原生支持 Blackwell `sm_120`**，在驱动 `591.44`（CUDA 13.1）上开箱即用，冷启动 2.68s |
| `llama-cudart-win` (**胜出配套**) | `cudart-llama-bin-win-cuda-13.5-x64.zip` | `426,314,199` | `c2bf4cc202bfbaaa7a0b75f5082457c3811326947bb216059b72839d844e9cba` | 提供 `cublas64` / `cudart64` 等依赖，无需本机安装 CUDA Toolkit |
| 候选 `win-cuda-12.4` | `llama-b12939-bin-win-cuda-12.4-x64.zip` + `cudart-...-12.4-x64.zip` | `375,371,797` + `391,443,627` | `811c10...` / `8c79a9...` | **淘汰**：缺少原生 `sm_120` cubin，触发严重 PTX JIT 编译（启动 20.4s，文本 prefill 31.1s / 27.95 t/s，1280x720 视觉直接触发 90s 超时） |
| 候选 `win-vulkan-x64` | `llama-b12939-bin-win-vulkan-x64.zip` | `38,115,951` | `c12b1deb323c3ec7158d6c16184fcd701b7da2ec5ad1c7d929c50931d3c14edf` | **备选（`LocalLlmBackend.Vulkan`）**：需显式 `--device Vulkan1`（`Vulkan0` 为 Intel Arc 140T）；首次需编译着色器，热态可用但比 CUDA 13.5 慢 |

---

## 2. 关键 CLI 参数兼容性发现（`llama.cpp b12939`）

经 `llama-server.exe --help` 与直接传参实测：
1. **`--no-mmap` 已移除**：运行 `llama-server.exe --no-mmap --version` 返回 `error: invalid argument: --no-mmap`（退出码 `1`）。在 `b12939` 中已被 **`--load-mode <MODE>`**（`auto` | `none` | `mmap` | `mlock` | `mmap+mlock` | `dio`）取代。禁用 mmap 必须传递 **`--load-mode none`**。
2. **`--flash-attn` 语法**：`-fa, --flash-attn [on|off|auto]`，支持 `--flash-attn on`（或 `-fa on`）。
3. **KV 缓存量化**：`-ctk q8_0 -ctv q8_0`（即 `--cache-type-k q8_0 --cache-type-v q8_0`）完全支持且稳定降低显存占用。
4. **多模态与推理控制**：`--mmproj <path>`、`-c 8192`、`-np 1`（`--parallel 1`）、`-ngl 999`、`--reasoning-budget 0`、`--host 127.0.0.1 --port <port> --api-key <token>` 均直接可用。
5. **Vulkan 多 GPU 索引陷阱**：`--list-devices` 在 Vulkan 下枚举 `Vulkan0: Intel(R) Arc(TM) 140T GPU`、`Vulkan1: NVIDIA GeForce RTX 5060 Laptop GPU`；CUDA 下仅枚举 `CUDA0: NVIDIA GeForce RTX 5060 Laptop GPU`。因此 CUDA 无需指定 `--device`，而 Vulkan 显式选择 RTX 5060 时必须指定 `--device Vulkan1`（不可硬编码 `Vulkan0`）。

---

## 3. 性能、显存与主机内存横向实测

统一测试负载：`-c 8192 -np 1 -ngl 999 -fa on --reasoning-budget 0`
- **Test 1（纯文本摘要）**：中英混合长文 `868` prompt tokens，`max_tokens = 300`。
- **Test 2（`1280x720` PNG 多模态视觉）**：合成含柱状图（`Q1=120, Q2=185, Q3=240`）与中文标题 `"EdgeSense 季度研发效率趋势"` 的 `1280x720` PNG（`913` prompt tokens），要求中文读取标题、数值与趋势。
- **Test 3（Turn 2 多轮追问）**：同会话追问 Q3 相对 Q1 的增长点数与百分比（`35` 增量 prompt tokens）。

### 3.1 后端、`--load-mode` 与 KV 精度对比总表

| 测试配置 | 冷启动<br>(ms) | 空载 Host<br>WS / Priv (MB) | Test 1 Text<br>Prompt / Gen (t/s) | Test 2 1280x720<br>Prompt / Gen (t/s) | Test 3 追问<br>Prompt / Gen (t/s) | 峰值 Host<br>WS / Priv (MB) | 峰值 VRAM<br>(`nvidia-smi`) |
| :--- | :---: | :---: | :---: | :---: | :---: | :---: | :---: |
| **CUDA 13.5 + `--load-mode none` + `q8_0` KV（胜出）** | **`2,680.3`** | **`894.4`** / `7,797.3` | **`1,482.10`** / `51.80`<br>*(585.7 ms / 3,185.6 ms)* | **`738.51`** / `47.81`<br>*(1,236.3 ms / 1,631.3 ms)* | **`651.16`** / `44.84`<br>*(53.8 ms / 401.4 ms)* | **`1,214.8`** / `8,462.7` | **`7,108 MiB`**<br>*(余量 `1,043 MiB`)* |
| CUDA 13.5 + `--load-mode auto` (`mmap`) + `q8_0` KV | `4,515.9` | `5,015.6` / `7,471.2` | `1,402.66` / `52.55` | `707.60` / `51.34` | `661.11` / `48.56` | `5,338.3` / `8,143.2` | `7,108 MiB` |
| CUDA 13.5 + `--load-mode none` + `f16` KV（未量化） | `2,660.0` | `901.1` / `8,370.3` | `1,537.45` / `53.64` | `785.67` / `48.34` | `698.51` / `46.84` | `1,278.2` / `9,048.6` | `7,555 MiB`<br>*(仅余 `596 MiB`)* |
| Vulkan (`Vulkan1`) + `--load-mode none` + `q8_0` KV（首轮冷编译） | `7,719.3` | `642.4` / `7,253.2` | `55.49` / `41.32`<br>*(15,643.7 ms)* | `87.02` / `43.73`<br>*(10,491.4 ms)* | `63.66` / `41.88` | `941.3` / `7,696.3` | `6,900 MiB` |
| Vulkan (`Vulkan1`) + `--load-mode none` + `q8_0` KV（二轮热缓存） | `4,267.0` | `592.0` / `7,253.1` | `1,228.25` / `47.32` | `666.35` / `45.74` | `446.49` / `41.73` | `881.5` / `7,868.0` | `6,853 MiB` |
| Vulkan (`Vulkan1`) + `--load-mode auto` (`mmap`) + `q8_0` KV | `5,060.7` | `4,713.4` / `6,927.9` | `1,244.50` / `48.70` | `665.85` / `46.35` | `441.96` / `41.57` | `5,004.4` / `7,543.3` | `6,900 MiB` |
| CUDA 12.4 + `--load-mode none` + `q8_0` KV | `20,440.4` | `921.8` / `7,638.5` | `27.95` / `52.09`<br>*(31,051.1 ms)* | **90s 看门狗超时终止** | — | — | `7,008 MiB` |

### 3.2 视觉识别准确度样本（CUDA 13.5 `--load-mode none` `q8_0` KV）

- **Test 2 输出**：
  > 图表标题：EdgeSense 季度研发效率趋势
  > Q1 数值：120 / Q2 数值：185 / Q3 数值：240
  > 趋势总结：EdgeSense 的季度研发效率持续提升，从 Q1 的 120 点增长至 Q3 的 240 点，呈现显著上升趋势。
- **Test 3 输出**：
  > 增长点数：120 点 / 增长百分比：100%

### 3.3 核心裁定与原因

1. **后端胜出：`Cuda`（`llama-b12939-bin-win-cuda-13.5-x64.zip` + `cudart-llama-bin-win-cuda-13.5-x64.zip`）**：
   - 相比热缓存 Vulkan，CUDA 13.5 冷启动快 **1.59x**（`2.68 s` vs `4.27 s`，首次冷启更无 `15.6 s` 着色器编译卡顿），文本 prefill 快 **20.7%**（`1,482` vs `1,228 t/s`），视觉 prefill 快 **10.8%**（`738.5` vs `666.4 t/s`），生成稳定 ~`48–52 t/s`。
2. **`--load-mode none`（强制替代 `--no-mmap`）**：
   - 使用默认 `mmap`（`--load-mode auto`）会把 ~4.1 GB 权重页表拉入进程物理工作集（空载 `5,015.6 MB` / 峰值 `5,338.3 MB`），挤压用户 32 GB 虚拟机 RAM；而 `--load-mode none` 将主机工作集控制在 **`894.4 MB` 空载 / `1,214.8 MB` 峰值**（节省 **~4.1 GB** 物理内存），同时冷启动反而更快（`2.68 s` vs `4.52 s`）。
3. **KV 量化 `-ctk q8_0 -ctv q8_0` 必需**：
   - 未量化 `f16` KV 缓存峰值 VRAM 达到 `7,555 MiB`（距 `8,151 MiB` 物理上限仅余 `596 MiB`，WDDM 桌面共享/多轮长上下文极易溢出至系统内存）；启用 `q8_0` KV 缓存后峰值降至 **`7,108 MiB`**（释放 **`447 MiB`** 显存余量，总余量 **`1,043 MiB`**），速度仅差 ~1–3 t/s。

---

## 4. 退出显存归零与零 C 盘写入审计

- **显存与进程回收（Test 4）**：每次强制终止 `llama-server.exe` 并等待 `1s` 后，`nvidia-smi` 计算进程列表中 `llama-server.exe` 完全消失（`StrayProcs = 0`），显存回落至测试前桌面基线（`~324–414 MiB`，EdgeSense 独占 `0 MB`）。
- **零 C 盘写入核查**：
  - `%LOCALAPPDATA%\EdgeSense`：**不存在**（`False`）
  - `%APPDATA%\EdgeSense`：**不存在**（`False`）
  - `E:\Project\EdgeSense\data\cache\`：成功捕获 NVIDIA CUDA PTX JIT 缓存（在测试 CUDA 12.4 时记录到 `CUDA_CACHE_PATH` 子目录缓存文件），未污染系统盘。

---

## 5. 对后续 Task 1 / Task 3 实现的直接影响

1. **`LocalLlmAssetManager`（已在 Task 2 同步更新）**：
   - `DefaultCatalog` 更新为 4 个已校验资产（`qwen3-vl-8b-model`、`qwen3-vl-8b-mmproj`、`llama-server-win`、`llama-cudart-win`），全部写入精确字节数与 SHA-256。
   - 多 `RuntimeZip` 支持：改为按资产 ID 写入 `.runtime-verified.<Id>.sha256`，防止解压主程序压缩包后误判 `cudart` 已就绪。
   - 非阻塞 `GetStatus()`：新增侧车校验标记 `<file>.verified.sha256`（`sha256|length|lastWriteTicks`）与可选 `verifyIntegrity` 参数（默认 `false`），避免 UI 每次刷新状态时同步对 5.03 GB GGUF 重新做全量 SHA-256 哈希；`EnsureAssetsDownloadedAsync()` 仍执行完整校验。
2. **`LlamaServerManager`（Task 3 实现约束）**：
   - 必须使用 **`--load-mode none`**（**切勿**传递已移除的 `--no-mmap`），并固定附加 `-c <LocalLlmContextSize> -np 1 -ngl 999 -fa on -ctk q8_0 -ctv q8_0 --reasoning-budget 0 --host 127.0.0.1 --port <port> --api-key <token>`。
   - 若用户将 `LocalLlmBackend` 显式设为 `Vulkan` 且下载了 Vulkan 运行时，必须通过 `--list-devices` 按名称选择 RTX 5060 对应的 `Vulkan<N>`（不可硬编码 `Vulkan0`）。

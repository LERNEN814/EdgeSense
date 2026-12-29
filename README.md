# EdgeSense

Windows 11 右侧悬浮 AI 效率中枢（.NET 10 WPF 常驻壳 + 按需启动的 AI Worker）。常驻工作集约 101 MB（私有内存约 50 MB）、闲置 0 MB 独显占用，AI 推理进程用完自动退出。

## 核心功能

- **右侧悬浮条**：可上下拖动、防误触，悬停展开原生 Win11 亚克力毛玻璃菜单与侧边抽屉；支持全屏应用平滑避让与单实例保护。
- **AI 多截图**（`Win+Alt+A`）：本地 PP-OCRv4 文字层直接划词，框选后可复制、翻译、联网搜索、问 AI、以图搜图、存入收藏。
- **页面总结 / 多轮追问**：默认本地 Qwen3-VL-8B（`llama-server`），可在设置中启用云端 OpenAI 兼容 API，失败自动回退本地。
- **识别 BGM**：WASAPI 系统内录（戴耳机可用）→ 本地 MDX-Net 人声分离 → Shazam 识曲，失败可回退 AudD / ACRCloud。
- **智能收藏**：双向原生拖拽中转站；Intel NPU（OpenVINO）后台语义索引 + FTS5 混合检索，支持 txt/md/docx/pdf/图片 OCR。
- **可编辑剪贴板**（增强版 Win+V）：支持原地多行编辑、置顶、转存收藏与隐私密码管理器内容自动跳过。

## v1.1.0 性能与空间优化亮点

- **动效与交互**：`SpringAnimator` VSync 帧去重与零堆分配；毛玻璃浮窗禁用冲突系统过渡动画并以 `SWP_NOSIZE | SWP_NOZORDER` 平滑位移；声波条改用 `ScaleTransform` 零布局重算；抽屉列表启用 UI 虚拟化 + 异步 LRU 缩略图缓存；全屏蒙版划词高亮对象池化 + 帧合并；AI 流式输出 33 ms 节流追加。
- **无损空间与内存瘦身**：`app/` 发布目录由 `187.2 MB` 精简至 **`129.2 MB`**（`win-x64` 专属发布，裁剪跨平台无效库、未用 OpenVINO 前端/插件及调试符号，完整保留 NPU → Arc → CPU 三级回退）；`runtime/llama/` 仅解压/保留 `llama-server.exe` 所需运行库；`data/cache/` 自动去重陈旧 OpenVINO 编译缓存并执行 256 MB LRU 配额；4K 截屏缓冲采用确定性非托管内存（关蒙版即刻归还系统），隐藏重窗口 60 秒自动回收同时保留 AI 会话上下文。
- **推理热路径加速**：PP-OCRv4 宽排序自适应分桶 + 多核预处理 + SIMD 零拷贝 CTC 解码（Arc 140T 多行截屏热态实测从 `1,574 ms` 降至 **`629 ms`**，提速 2.5 倍）；MDX-Net 5120 点 STFT/iSTFT 多核并行零分配；OpenVINO 复用编码缓冲与推理张量。

## 硬件与环境

- Windows 11（x64）、.NET 10 Desktop Runtime（源码构建需 .NET 10 SDK）。
- 开发与实测环境：Intel Core Ultra 9 285H（Arc 140T 核显 + AI Boost NPU）、RTX 5060 Laptop 8 GB、32 GB 内存。
- 无独显或无 NPU 时自动回退到核显 / CPU。

## 安装与构建

### 方式一：Windows 安装包（Inno Setup）

支持通过 [installer/build-installer.ps1](installer/build-installer.ps1) 生成标准每用户便携安装包（详见 [installer/README.md](installer/README.md)）：

```powershell
powershell -ExecutionPolicy Bypass -File scripts\build.ps1 publish
powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1 -Version 1.1.0
```

安装向导默认选择非系统盘剩余空间最大的分区，并可选通过 `tools\fetch-assets.ps1` 按需下载小模型（~122 MB）或本地大模型（~6.3 GB）。

### 方式二：源码构建与便携运行

所有应用数据、模型、缓存均限制在项目根目录（以 `edgesense.root` 为标记，找不到则拒绝启动，不写入 C 盘 `AppData`），构建与测试请使用脚本：

```powershell
powershell -ExecutionPolicy Bypass -File scripts\build.ps1 test
powershell -ExecutionPolicy Bypass -File scripts\build.ps1 publish   # 输出到 app\（约 129 MB）
```

仓库不含模型与运行时文件。首次使用可在应用内「⚙ 设置」按需下载，或运行 `installer\payload\fetch-assets.ps1`：

| 模块 | 模型 / 运行时 |
| :--- | :--- |
| OCR | PP-OCRv4 det / rec + 字典 |
| 本地大模型 | Qwen3-VL-8B-Instruct Q4_K_M + mmproj Q8_0、llama.cpp CUDA 13.5 运行时 |
| 人声分离 | UVR-MDX-NET-Inst_HQ_4 (ONNX) |
| 语义检索 | bge-small-zh-v1.5 (ONNX FP16) + vocab |

## 隐私与安全

- API Key 使用 Windows DPAPI（`CurrentUser`）加密存储，不明文落盘。
- 识曲、以图搜图、可选云端 AI 会联网；OCR、本地大模型、人声分离、NPU 语义检索与剪贴板/收藏存储均在本机完成。
- 自动跳过密码管理器标记的隐私剪贴板内容。

## 目录结构

```text
src/EdgeSense.Shell     WPF 常驻壳
src/EdgeSense.AiWorker  按需 AI 进程（OCR / 人声分离 / NPU 嵌入）
src/EdgeSense.Core      共享核心逻辑
tests/                  xUnit 单元测试（146 项）
installer/              Inno Setup 安装包与模型获取脚本
docs/superpowers/       设计文档、实施计划与硬件实测记录
```

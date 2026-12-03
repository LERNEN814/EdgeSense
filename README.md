# EdgeSense

Windows 11 右侧悬浮 AI 效率中枢（.NET 10 WPF 常驻壳 + 按需启动的 AI Worker）。常驻内存约 100 MB、闲置 0 MB 独显占用，AI 推理进程用完自动退出。

## 功能

- **右侧悬浮条**：可上下拖动、防误触，悬停展开亚克力毛玻璃菜单与侧边抽屉。
- **AI 多截图**（`Win+Alt+A`）：本地 PP-OCRv4 文字层直接划词，框选后可复制、翻译、联网搜索、问 AI、以图搜图、存入收藏。
- **页面总结 / 追问**：默认本地 Qwen3-VL-8B（`llama-server`），可在设置中启用云端 OpenAI 兼容 API，失败自动回退本地。
- **识别 BGM**：WASAPI 系统内录（耳机可用）→ 本地 MDX-Net 人声分离 → Shazam 识曲，失败可回退 AudD / ACRCloud。
- **智能收藏**：双向拖拽中转站；Intel NPU（OpenVINO）后台语义索引 + FTS5 混合检索，支持 txt/md/docx/pdf/图片 OCR。
- **可编辑剪贴板**（增强版 Win+V）。

## 硬件与环境

- Windows 11、.NET 10 SDK。
- 开发环境：Intel Core Ultra 9 285H（Arc 140T 核显 + AI Boost NPU）、RTX 5060 Laptop 8 GB、32 GB 内存。
- 无独显或无 NPU 时会自动回退到核显 / CPU。

## 构建

所有应用数据、模型、缓存都限制在项目根目录（以 `edgesense.root` 为标记，找不到则拒绝启动），构建请使用脚本：

```powershell
powershell -ExecutionPolicy Bypass -File scripts\build.ps1 test
powershell -ExecutionPolicy Bypass -File scripts\build.ps1 publish   # 输出到 app\
```

仓库不含模型与运行时文件。首次使用在「设置」中按需下载：

| 模块 | 模型 / 运行时 |
| :--- | :--- |
| OCR | PP-OCRv4 det / rec + 字典 |
| 本地大模型 | Qwen3-VL-8B-Instruct Q4_K_M + mmproj、llama.cpp CUDA 运行时 |
| 人声分离 | UVR-MDX-NET-Inst_HQ_4 (ONNX) |
| 语义检索 | bge-small-zh-v1.5 (ONNX FP16) + vocab |

## 隐私

- API Key 使用 Windows DPAPI 加密存储，不写明文。
- 识曲、以图搜图、云端 AI 会联网；其余处理均在本机完成。

## 目录

```
src/EdgeSense.Shell     WPF 常驻壳
src/EdgeSense.AiWorker  按需 AI 进程（OCR / 人声分离 / NPU 嵌入）
src/EdgeSense.Core      共享逻辑
tests/                  xUnit 测试
docs/superpowers/       设计文档、计划与实测记录
```

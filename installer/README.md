# EdgeSense 安装包

把 `scripts\build.ps1 publish` 产出的便携目录打包成标准 Windows 安装程序。
**不改动任何应用代码**：安装后的目录结构与直接运行 `app\EdgeSense.Shell.exe` 完全一致（同样的 `edgesense.root` 便携根、同样的 `data\` / `runtime\` 布局）。

## 前置条件

| 项 | 说明 |
| :--- | :--- |
| .NET 10 Desktop Runtime (x64) | 目标机必需；安装程序启动时检查，缺失会提示下载地址并中止 |
| Inno Setup 7 | 仅构建机需要。默认在 `.caches\inno\app\ISCC.exe` 查找，也可 `-InnoSetupPath` 指定 |
| 已 publish 的 `app\` | 先跑 `powershell -ExecutionPolicy Bypass -File scripts\build.ps1 publish` |

## 构建

```powershell
powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1 -Version 1.0.0
```

产物：`.caches\dist\EdgeSense-Setup-<版本>.exe`（约 28 MB）。

构建会先把 `app\` 暂存到 `.caches\installer-stage\`：

- 只保留 `runtimes\win-x64`（其余 RID 的原生库约 180 MB 在 Windows x64 上永远不会加载）
- 丢掉 `*.pdb`
- 附带 `edgesense.root`、`README.md`、`data\config.json`（默认配置，缺省才写入）、`tools\fetch-assets.ps1`

不含 `tests\`、`.caches\`、`docs\`、`scripts\`、`.git`。

## 安装后目录

```
<安装目录>\
  edgesense.root           便携根标记（应用从这里向上查找，缺失会拒绝启动）
  README.md
  app\                     Shell + AiWorker + win-x64 原生库
  data\                    用户数据，卸载时默认保留
    config.json
    vault\ clipboard\ index\ logs\ cache\ models\{llm,ocr,audio,embedding}\
  runtime\llama\           llama.cpp CUDA 运行时（可选下载）
  tools\fetch-assets.ps1   模型下载脚本，可随时手动重跑
```

默认安装目录 = 非系统盘里剩余空间最大的固定磁盘的 `\EdgeSense`（本机为 `E:\EdgeSense`）；系统盘是唯一选择时回退到 `%SystemDrive%\EdgeSense`。安装向导里可改。

## 安装选项

- **开机自动启动**：写 `HKCU\...\CurrentVersion\Run`（默认勾选，卸载时自动移除）
- **桌面快捷方式**（默认不勾选）
- **小模型 ~122 MB**（默认勾选）：PP-OCRv4 det/rec + 字典、UVR-MDX-NET 人声分离、bge-small-zh ONNX + vocab
- **本地大模型 + 运行时 ~6.3 GB**（默认不勾选）：Qwen3-VL-8B Q4_K_M + mmproj Q8_0、llama.cpp b12939 CUDA 13.5 运行时

两个模型选项都走 `tools\fetch-assets.ps1`：URL 与 SHA-256 直接取自应用内的资产目录（`OcrModelManager` / `BgmModelManager` / `EmbeddingModelManager` / `LocalLlmAssetManager`），下载后写回与应用完全一致的 `.verified.sha256` / `.runtime-verified.<id>.sha256` 标记，所以装完不需要在应用里再点一次下载。BITS 优先（可断点续传），失败回退 HTTP 直连；单个资产失败不影响其他，退出码非 0 时安装向导会提示可重跑脚本。

安装包本身不含模型——按需下载，避免 6 GB 级单体 exe。

## 卸载

移除 `app\`、`runtime\`、`tools\`、开始菜单项、Run 注册表项；**保留 `data\`**，卸载最后一步会询问是否一并删除用户数据（收藏 / 剪贴板 / 模型），默认「否」。

## 已验证

- 静默安装 → 目录结构与开发机一致，`app\EdgeSense.Shell.exe --smoke-test` 返回 `SMOKE_TEST_OK`
- 小模型下载：6 个文件 SHA-256 与开发机逐字节一致，标记文件生成正确，重跑全部 skip
- 本地大模型下载：见提交记录说明

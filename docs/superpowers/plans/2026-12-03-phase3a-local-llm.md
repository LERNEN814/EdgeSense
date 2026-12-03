# EdgeSense Phase 3A (Local Multimodal `llama-server` `Qwen3-VL-8B-Instruct` & Default-Local / Optional-Cloud Router) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Enable out-of-the-box local multimodal AI summarization, translation, and Q&A using `Qwen/Qwen3-VL-8B-Instruct-GGUF` (`Q4_K_M` + `mmproj`) on RTX 5060 via an on-demand `llama-server.exe` runtime (`0 MB` idle VRAM/RAM, isolated from the user's 32 GB VM RAM), while keeping Cloud OpenAI-compatible APIs optionally enabled in Settings (with automatic fallback to local on pre-stream cloud errors), adding an immediate follow-up input dialog after local/cloud summaries, and adding a top-right `✕ 关闭` button to `ScreenshotOverlayWindow`.

**Architecture:** `EdgeSense.Core` gains `LocalLlmAssetManager` (HTTP `Range` resumable multi-GB GGUF/`mmproj`/runtime downloader + SHA-256 + safe zip extraction), `Win32JobObject` (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`), `LlamaServerManager` (on-demand loopback process + bearer token + idle watchdog + active lease holdoff), `LocalLlamaChatClient` (`IAiChatProvider`), and `AiChatRouter` (`IAiChatProvider` routing default-local vs optional-cloud vs `LocalOnly`). `EdgeSense.Shell` gains `CapturedFrame.EncodeVisionPng(1280)` / `EncodeCropVisionPng(region, 1280)`, `ScreenshotOverlayWindow` top-right `✕ 关闭` + follow-up box for all AI actions including `[解释/总结区域]`, `DrawerWindow` post-summary follow-up focus & missing-model prompt, and Phase 3A Settings UI.

**Tech Stack:** `.NET 10` (`net10.0-windows`), `llama.cpp` (`llama-server.exe`), `Qwen3-VL-8B-Instruct-GGUF`, `WPF`, `Win32 Job Objects`, `xUnit`.

**Spec:** [2026-12-01-edgesense-design.md](file:///E:/Project/EdgeSense/docs/superpowers/specs/2026-12-01-edgesense-design.md)

---

## Global Constraints

- **Zero-C: drive policy:** `llama-server.exe` and DLLs live under `E:\Project\EdgeSense\runtime\llama\`; local LLM weights & `mmproj` live under `E:\Project\EdgeSense\data\models\llm\`; `llama-server` env vars (`TEMP`, `TMP`, `CUDA_CACHE_PATH`, `XDG_CACHE_HOME`) MUST resolve to `paths.CacheDir`. Never write to `SpecialFolder.*` or `Path.GetTempPath()`.
- **RTX 5060 8 GB VRAM exclusivity & VM RAM protection:** Launch `llama-server.exe` with full GPU offload (`--n-gpu-layers 999 --parallel 1 --flash-attn on --cache-type-k q8_0 --cache-type-v q8_0`) so weights + `mmproj` + KV cache stay in RTX 5060 8 GB VRAM instead of eating the user's 32 GB system RAM reserved for VMs (verified empirically in Task 2 including `--no-mmap` vs default `mmap`).
- **On-demand & zero idle footprint:** Never start `llama-server.exe` at Shell startup or `--smoke-test`. Auto-terminate after `AiWorkerIdleTimeoutSeconds` idle (while holding active stream leases so streams never abort mid-generation), AND attach to a `Win32JobObject` (`KILL_ON_JOB_CLOSE`) so crashes kill children immediately (`0 MB` VRAM/RAM when idle).
- **Default local / optional cloud routing (`AiChatRouter`):**
  - `AiMode.LocalOnly` -> always local `llama-server` (never calls cloud).
  - `CloudApiEnabled == true` (when `CloudBaseUrl`, key, `CloudModel` configured) -> cloud primary; if `FallbackToLocalOnCloudError == true` and an error occurs **before any token yields** and local assets are ready, transparently fall back to local model.
  - Default (`CloudApiEnabled == false` or unconfigured) -> local `llama-server` out of the box.
- **UI & capture discipline:**
  - `ScreenshotOverlayWindow` top-right `✕ 关闭` button closes immediately alongside `Esc` / right-click / double-click blank without triggering canvas drag.
  - Follow-up input box stays visible and receives focus after summaries in both `DrawerWindow` (`AI 助手`) and `ScreenshotOverlayWindow` (`[解释/总结区域]` / `[翻译]` / `[问 AI]`).
  - `CapturedFrame.EncodeVisionPng` / `EncodeCropVisionPng` downscales long side to `<= 1280 px` lazily only when local `mmproj` or cloud vision actually runs.

## Review Focus

- `LocalLlmAssetManager` HTTP `Range` 206 resume edge cases, SHA-256 mismatch cleanup, & Zip-Slip rejection -> Task 1 (`LocalLlmAssetManagerTests`).
- RTX 5060 Blackwell (`sm_120`) VRAM fit (`<= 8151 MiB`), VM host RAM (`--no-mmap` vs `mmap`), CLI flags, & `0 MB` exit cleanup -> Task 2 empirical spike (`2026-12-03-local-llm-spike-findings.md`).
- Zombie `llama-server.exe` on Shell crash, idle kill mid-stream, or concurrent spawn race -> Task 3 (`LlamaServerManagerTests`).
- Pre-first-token cloud fallback vs mid-stream error non-fallback -> Task 4 (`AiChatRouterTests`).
- Top-right `✕ 关闭` hit-testing, post-summary follow-up focus, & atomic Settings save -> Task 5 & Task 6.

---

## File Structure

- `src\EdgeSense.Core\Paths\EdgeSensePaths.cs` — Add `RuntimeDir`, `LlamaRuntimeDir`, `LlmModelsDir`.
- `src\EdgeSense.Core\Config\EdgeSenseConfig.cs` — Add `LocalLlmBackend`, `CloudApiEnabled`, `FallbackToLocalOnCloudError`, `LocalMmprojPath`, `LocalVisionEnabled`, `LocalLlmContextSize`.
- `src\EdgeSense.Core\Ai\LocalLlmAssetManager.cs` — Resumable HTTP `Range` downloader, SHA-256 verification, safe zip extraction, active asset resolution.
- `docs\superpowers\specs\2026-12-03-local-llm-spike-findings.md` — Empirical RTX 5060 Blackwell `llama-server` + `Qwen3-VL-8B-Instruct` benchmark & runtime choice.
- `src\EdgeSense.Core\Ai\Win32JobObject.cs`, `LlamaServerManager.cs`, `LocalLlamaChatClient.cs` — Job-object guarded on-demand server lifecycle + local OpenAI-compatible SSE client.
- `src\EdgeSense.Core\Ai\AiChatRouter.cs` — Unified `IAiChatProvider` router (default local, optional cloud + pre-first-token fallback, strict `LocalOnly`).
- `src\EdgeSense.Shell\Capture\ScreenCaptureHelper.cs` — Lazy `EncodeVisionPng(1280)` & `EncodeCropVisionPng(region, 1280)`.
- `src\EdgeSense.Shell\App.xaml.cs`, `Windows\ScreenshotOverlayWindow.xaml(.cs)`, `Windows\DrawerWindow.xaml(.cs)`, `Windows\DrawerWindow.AiAssistant.cs` — Top-right close button, follow-up input focus, local vision routing, Settings UI & resumable model downloader.
- `tests\EdgeSense.Core.Tests\ConfigStoreTests.cs`, `LocalLlmAssetManagerTests.cs`, `LlamaServerManagerTests.cs`, `AiChatRouterTests.cs`.

---

### Task 1: Phase 3A Config Extensions & Resumable `LocalLlmAssetManager`

**Files:**
- Modify: `src\EdgeSense.Core\Paths\EdgeSensePaths.cs`
- Modify: `src\EdgeSense.Core\Config\EdgeSenseConfig.cs`
- Create: `src\EdgeSense.Core\Ai\LocalLlmAssetManager.cs`
- Modify: `tests\EdgeSense.Core.Tests\ConfigStoreTests.cs`
- Create: `tests\EdgeSense.Core.Tests\LocalLlmAssetManagerTests.cs`

- [ ] **Step 1: Write failing tests in `ConfigStoreTests.cs` and `LocalLlmAssetManagerTests.cs`** (verify HTTP 206 `Range` resume from `.part`, SHA-256 mismatch deletion, Zip-Slip rejection, safe extraction into `runtime\llama`, and config defaults/clamping).
- [ ] **Step 2: Run `scripts\build.ps1 test` to verify RED failure.**
- [ ] **Step 3: Implement path properties, config fields (`CloudApiEnabled = false`, `FallbackToLocalOnCloudError = true`, `LocalMmprojPath`, `LocalVisionEnabled = true`, `LocalLlmContextSize = 8192`, `LocalLlmBackend`), and `LocalLlmAssetManager`.**
- [ ] **Step 4: Run `scripts\build.ps1 test` to verify GREEN pass and commit.**

### Task 2: RTX 5060 Blackwell `llama-server` + `Qwen3-VL-8B-Instruct-GGUF` Empirical Spike

**Files:**
- Create: `docs\superpowers\specs\2026-12-03-local-llm-spike-findings.md`
- Modify: `src\EdgeSense.Core\Ai\LocalLlmAssetManager.cs`
- Temporary scratch in `E:\Project\EdgeSense\.caches\llm-spike\` (deleted cleanly afterwards; runtime retained in `runtime\llama\`, verified GGUF + `mmproj` retained in `data\models\llm\`).

- [ ] **Step 1: Query HuggingFace (`Qwen/Qwen3-VL-8B-Instruct-GGUF` / `unsloth/Qwen3-VL-8B-Instruct-GGUF`) & GitHub (`ggml-org/llama.cpp`) APIs, download verified weights + runtime with resumable SHA-256 validation.**
- [ ] **Step 2: Benchmark `win-cuda` vs `win-vulkan-x64` and `--no-mmap` vs `mmap` on RTX 5060 (`nvidia-smi` peak VRAM, host RAM, cold start ms, text tokens/s, `1280x720` multimodal PNG eval + tokens/s, and `0 MB` exit cleanup).**
- [ ] **Step 3: Record findings in `docs\superpowers\specs\2026-12-03-local-llm-spike-findings.md`, update `LocalLlmAssetManager` verified catalog, clean `.caches\llm-spike\`, run `scripts\build.ps1 test`, and commit.**

### Task 3: `Win32JobObject`, `LlamaServerManager` & `LocalLlamaChatClient`

**Files:**
- Create: `src\EdgeSense.Core\Ai\Win32JobObject.cs`
- Create: `src\EdgeSense.Core\Ai\LlamaServerManager.cs`
- Create: `src\EdgeSense.Core\Ai\LocalLlamaChatClient.cs`
- Create: `tests\EdgeSense.Core.Tests\LlamaServerManagerTests.cs`

- [ ] **Step 1: Write failing tests covering Job Object child termination, single-spawn concurrency, `/health` readiness, active-lease holdoff, idle termination, config-change restart, missing-asset `LocalLlmNotReadyException`, and multimodal SSE parsing.**
- [ ] **Step 2: Run `scripts\build.ps1 test` to verify RED failure.**
- [ ] **Step 3: Implement `Win32JobObject`, `LlamaServerManager`, and `LocalLlamaChatClient`.**
- [ ] **Step 4: Run `scripts\build.ps1 test` to verify GREEN pass and commit.**

### Task 4: `AiChatRouter` & `CapturedFrame.EncodeVisionPng`

**Files:**
- Create: `src\EdgeSense.Core\Ai\AiChatRouter.cs`
- Modify: `src\EdgeSense.Shell\Capture\ScreenCaptureHelper.cs`
- Create: `tests\EdgeSense.Core.Tests\AiChatRouterTests.cs`

- [ ] **Step 1: Write failing tests covering default local routing (`CloudApiEnabled=false`), cloud primary, pre-first-token cloud fallback to local, mid-stream error non-fallback, and strict `LocalOnly`.**
- [ ] **Step 2: Run `scripts\build.ps1 test` to verify RED failure.**
- [ ] **Step 3: Implement `AiChatRouter` and lazy `EncodeVisionPng(int maxLongSidePx = 1280)` / `EncodeCropVisionPng(OcrNormalizedRect region, int maxLongSidePx = 1280)`.**
- [ ] **Step 4: Run `scripts\build.ps1 test` and `scripts\build.ps1 build` to verify pass and commit.**

### Task 5: Shell UI Wiring, Overlay Top-Right Close Button, Post-Summary Follow-Up Dialog & Settings UI

**Files:**
- Modify: `src\EdgeSense.Shell\App.xaml.cs`
- Modify: `src\EdgeSense.Shell\Windows\ScreenshotOverlayWindow.xaml` & `.xaml.cs`
- Modify: `src\EdgeSense.Shell\Windows\DrawerWindow.xaml`, `.xaml.cs` & `DrawerWindow.AiAssistant.cs`

- [ ] **Step 1: Add `OverlayCloseButton` (`✕ 关闭`) top-right on `ScreenshotOverlayWindow`, enable/focus follow-up input for `[解释/总结区域]` / `[翻译]` / `[问 AI]`, wire local vision `1280 px` encoding + `[前往设置下载模型]` recovery action.**
- [ ] **Step 2: Wire `AiChatRouter`, `LocalLlmAssetManager`, and `LlamaServerManager` in `App.xaml.cs`; update `DrawerWindow` `AI 助手` post-summary follow-up focus/history & Phase 3A Settings UI (local model status + resumable download/cancel/progress, `.gguf`/`mmproj` selectors, context/backend/idle-timeout settings, `CloudApiEnabled` + `FallbackToLocalOnCloudError` toggles, atomic save validation).**
- [ ] **Step 3: Run `scripts\build.ps1 test`, `build`, `publish`, verify `app\EdgeSense.Shell.exe --smoke-test`, and commit.**

### Task 6: End-to-End Live Verification & Final `pro` Whole-Branch Review

- [ ] **Step 1: Run `scripts\build.ps1 test` & `scripts\build.ps1 publish`.**
- [ ] **Step 2: Run temporary live `AiChatRouter -> LocalLlamaChatClient -> LlamaServerManager -> llama-server.exe` multimodal `1280x720` summary + Turn 2 follow-up Q&A + idle exit `nvidia-smi` `0 MB` check (delete temporary `.caches\verify-p3a\` harness after).**
- [ ] **Step 3: Verify `app\EdgeSense.Shell.exe --smoke-test` (`WorkingSetMB <= 105 MB`, `PrivateMemoryMB <= 55 MB`) and Zero-C: audit, then run `pro` whole-branch review (`git diff main...HEAD`).**

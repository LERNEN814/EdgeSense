# EdgeSense Phase 2 (AI Multi-Screenshot Overlay, RTX 5060 Local OCR & Hybrid Cloud Brain) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Add an on-demand, auto-exiting `EdgeSense.AiWorker` process receiving zero-copy `BGRA32` frames over `MemoryMappedFile` + Named Pipe metadata (`0 MB` dGPU VRAM when idle) to run local PP-OCRv4 (DirectML on Intel Arc 140T / RTX 5060 with AC/battery awareness), a One UI 8-inspired fullscreen AI Multi-Screenshot overlay with an invisible selectable OCR text layer + region box + temporary-host reverse image search, and a Hybrid Cloud OpenAI-compatible streaming client powering inline translation, Q&A, and active-window Page Summary.

**Architecture:** Three-project `.NET 10` solution: `EdgeSense.Core` holds shared config extensions, model download/SHA-256 verification, Named Pipe + `MemoryMappedFile` (`BGRA32`) IPC protocol + client, DBNet/CTC OCR post-processing & drag-hit-testing, OpenAI-compatible SSE client, and web/image search services; `EdgeSense.AiWorker` is an ephemeral console worker hosting `Microsoft.ML.OnnxRuntime.DirectML` PP-OCRv4 with AC/battery DXGI adapter routing and idle & parent-PID auto-exit watchdogs; `EdgeSense.Shell` keeps process-wide `RenderMode.SoftwareOnly` (with 4K-safe lightweight overlay rendering) and adds per-monitor/foreground-window capture, `ScreenshotOverlayWindow`, the `AiAssistant` drawer tab, and `QuickMenuWindow`/`Win+Alt+A` wiring. Choosing DirectML targets Intel Arc 140T (DX12) and RTX 5060 (DX12) natively without requiring a multi-GB local CUDA Toolkit/cuDNN install (`nvcc` is not installed on this machine).

**Tech Stack:** `.NET 10` (`net10.0-windows`), `Microsoft.ML.OnnxRuntime.DirectML`, `System.IO.Pipes` (Named Pipes, `CurrentUserOnly`), `System.IO.MemoryMappedFiles` (zero-copy `BGRA32` shared memory), `System.Net.Http` (SSE streaming), `WPF`, `xUnit`.

**Spec:** [2026-12-01-edgesense-design.md](file:///E:/Project/EdgeSense/docs/superpowers/specs/2026-12-01-edgesense-design.md)

---

## Global Constraints

- Zero-C: drive policy & fail-closed root discovery: all OCR models (`E:\Project\EdgeSense\data\models\ocr\`), worker binaries (`E:\Project\EdgeSense\app\EdgeSense.AiWorker.exe`), NuGet caches (`.caches\`), and worker env vars (`TEMP`, `TMP`, `OV_CACHE_DIR`, `CUDA_CACHE_PATH`, `XDG_CACHE_HOME`, `HF_HOME` -> `data\cache\`) MUST stay under `RootDir` (`edgesense.root`). Never use `SpecialFolder.*` or OS `Path.GetTempPath()`.
- Idle VRAM & RAM discipline (`SoftwareOnly` process scope): `RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly` applies process-wide in `EdgeSense.Shell.exe` (keeping the overlay in HW mode would load ~160 MB of Intel D3D9/DXGI DLLs permanently on first screenshot). `EdgeSense.Shell.exe` stays at the Phase 1 memory baseline (`0 MB` dGPU VRAM); `EdgeSense.AiWorker.exe` spawns strictly on demand and auto-exits after `AiWorkerIdleTimeoutSeconds` (default `90 s`, configurable `15..3600 s`) OR when parent Shell exits, returning any dGPU VRAM usage to `0 MB`.
- Overlay latency, zero-copy `BGRA32` IPC, 4K `SoftwareOnly` & mixed-DPI safety: `Win+Alt+A` captures target monitor raw `BGRA32` pixels + frozen `BitmapSource` **without** synchronous PNG encoding before showing the overlay; overlay opens in `<= 50 ms` (`PerMonitorV2` 1:1 physical pixels on the single target monitor, `BitmapScalingMode="NearestNeighbor"`, zero fullscreen animated shimmer or `BlurEffect`/`DropShadowEffect`, drag highlights target `<= 16 ms/frame`). `AiWorkerClient` passes raw `BGRA32` pixels via a per-request `MemoryMappedFile` (`EdgeSense_Frame_<guid>`) with lightweight metadata over Named Pipe (warm OCR `<= 400 ms`); PNG bytes are encoded lazily only on explicit copy-image / vault-save / reverse-image-search / Page Summary cloud-vision demand.
- AC/battery & silent-GPU routing (`OcrDevicePreference`): `Auto`, `AcRtx5060BatteryArc`, `ForceRtx5060`, `IntelArc140T`, `Cpu`. `Auto` uses the Task 2 empirical 3-way benchmark (Arc 140T vs RTX 5060 vs CPU): if Arc 140T passes accuracy/stability and warm 1080p latency `<= 400 ms` with zero RTX 5060 wakeup, `Auto` defaults to silent Intel Arc 140T (avoiding 1.5–4 s dGPU cold-wake & fan spin-up); otherwise `Auto` defaults to AC -> RTX 5060 / Battery -> Intel Arc 140T (verified via Win32 `GetSystemPowerStatus`), with CPU fallback.
- Dual-mode pointer UX: hover detected OCR text -> `IBeam` drag-select -> `[复制] · [翻译] · [联网搜索] · [问 AI]`; drag outside text or hold `Alt` -> region box -> `[提取文字 (OCR)] · [以图搜图] · [解释/总结区域] · [存入智能收藏] · [复制截图]`; `Esc` or right-click cancels immediately.
- Reverse image search (User-decided Mode B): upload cropped PNG to configurable temporary image host (ImgBB API with configurable expiration default `600 s`, DPAPI-encrypted key) -> open Google Lens / Bing Visual Search / Baidu Shitu results URL directly; if unconfigured or upload fails, gracefully copy cropped PNG to clipboard and open engine homepage with an informative notice.
- AI Backend (User-decided Default Scheme B): local DirectML OCR + cloud OpenAI-compatible streaming API (`CloudBaseUrl`, DPAPI `EncryptedCloudApiKey`, `CloudModel`, `CloudVisionEnabled`) abstracted behind `IAiChatProvider` so Phase 3 local `llama-server` plugs in cleanly.

## Review Focus

- Orphan `EdgeSense.AiWorker` process, VRAM leak, or leaked `MemoryMappedFile` / malformed shared-memory bounds on IPC -> pinned in Task 3 (`AiWorkerIpcTests.WorkerAutoExits_OnIdleTimeout_AndWhenParentProcessExits` and `WorkerProcesses_RawBgraSharedMemory_AndValidatesBounds`).
- 4K `SoftwareOnly` overlay open/redraw latency & Arc 140T vs RTX 5060 vs CPU cold/warm tradeoffs -> pinned in Task 2 spike (`docs\superpowers\specs\2026-12-01-ocr-directml-spike-findings.md`).
- Multi-monitor / mixed-DPI coordinate mapping, out-of-bounds region crop, & AC/battery adapter selection -> pinned in Task 4 (`OcrPostProcessorTests` covering all 5 `OcrDevicePreference` modes & bounds clamping).
- Malformed SSE streams, multi-line UTF-8 chunks, missing API key, & secret redaction -> pinned in Task 5 (`OpenAiCompatibleClientTests.StreamsSseChunks_HandlesErrorsCleanly_AndNeverLeaksApiKey`).
- Missing ImgBB key or upload HTTP failure in reverse image search -> pinned in Task 5 (`WebAndImageSearchTests.ReverseImageSearch_BuildsDirectUrlWhenConfigured_AndFallsBackToClipboardOnError`).
- Corrupt/interrupted OCR model downloads leaving partial `.onnx` files or escaping `data\models\ocr\` -> pinned in Task 1 (`OcrModelManagerTests.DownloadModel_VerifiesSha256Atomically_AndCleansPartOnMismatch`).

---

## File Structure

- `EdgeSense.sln`, `scripts\build.ps1` — Add `EdgeSense.AiWorker` and publish both `EdgeSense.Shell` and `EdgeSense.AiWorker` cleanly to `E:\Project\EdgeSense\app\`.
- `src\EdgeSense.Core\Config\EdgeSenseConfig.cs` — Add `WebSearchEngine`, `OcrDevicePreference` (`Auto`, `AcRtx5060BatteryArc`, `ForceRtx5060`, `IntelArc140T`, `Cpu`), `ImageHostExpirationSeconds` (`60..15552000`, default `600`).
- `src\EdgeSense.Core\Ipc\WorkerProtocol.cs` & `AiWorkerClient.cs` — Length-prefixed Named Pipe protocol (`Ping`, `RunOcr`, `Shutdown`) + zero-copy `MemoryMappedFile` (`BGRA32` raw pixels, `EdgeSense_Frame_<guid>`), on-demand worker launcher with zero-C: env overrides, and idle timeout propagation.
- `src\EdgeSense.Core\Ocr\OcrModels.cs`, `OcrModelManager.cs`, `OcrPostProcessor.cs` — OCR data contracts (`OcrCharBox`, `OcrLineResult`, `OcrDocumentResult`), atomic `.part` model downloader + SHA-256 verifier, DBNet box extraction + unclip, CTC greedy decoder, reading-order sort, and drag-selection hit-testing.
- `src\EdgeSense.Core\Ai\IAiChatProvider.cs`, `OpenAiCompatibleClient.cs` — Streaming chat/vision provider interface and OpenAI-compatible SSE client.
- `src\EdgeSense.Core\Search\WebSearchService.cs`, `ImageSearchService.cs` — Bing/Google/Baidu URL builders and ImgBB temporary upload + Google Lens/Bing/Baidu direct URL builder with clipboard fallback notice.
- `docs\superpowers\specs\2026-12-01-ocr-directml-spike-findings.md` — Empirical findings from Task 2 3-way DirectML PP-OCRv4 benchmark (`Arc 140T` vs `RTX 5060` vs `CPU`) + 4K `SoftwareOnly` overlay open/redraw timing.
- `src\EdgeSense.AiWorker\EdgeSense.AiWorker.csproj`, `Program.cs`, `NamedPipeWorkerServer.cs`, `PpOcrEngine.cs`, `DxgiAdapterSelector.cs` — Ephemeral worker host, Named Pipe + `MemoryMappedFile` reader, idle & parent-PID watchdogs, AC/battery `GetSystemPowerStatus` + DXGI adapter selector (`0x10DE` / `0x8086`), and DirectML PP-OCRv4 inference on raw `BGRA32` pixels.
- `src\EdgeSense.Shell\Capture\ScreenCaptureHelper.cs` — Per-monitor high-DPI raw `BGRA32` capture (no eager PNG encode before overlay `.Show()`), foreground-window capture (`DWMWA_EXTENDED_FRAME_BOUNDS`), and lazy on-demand PNG encoder (`EncodeFullPng` / `EncodeCropPng`).
- `src\EdgeSense.Shell\Windows\ScreenshotOverlayWindow.xaml(.cs)` — 4K `SoftwareOnly`-optimized frozen fullscreen overlay (`1:1` `NearestNeighbor`, compact top-center status pill, zero fullscreen `BlurEffect`/`DropShadowEffect`), invisible `IBeam` text selection layer, `Alt`/blank region box selector, spring action pill bars, inline streaming translate/Q&A card.
- `src\EdgeSense.Shell\Windows\DrawerWindow.xaml(.cs)`, `QuickMenuWindow.xaml.cs`, `App.xaml.cs` — New `AiAssistant` drawer tab (`AI 助手`), Phase 2 Settings UI (`WebSearchEngine`, `OcrDevicePreference`, `ImageHostExpirationSeconds`, OCR model status/download), and `Win+Alt+A` / `总结当前页` wiring.
- `tests\EdgeSense.Core.Tests\*` — `OcrModelManagerTests.cs`, `AiWorkerIpcTests.cs`, `OcrPostProcessorTests.cs`, `OpenAiCompatibleClientTests.cs`, `WebAndImageSearchTests.cs`.

---

### Task 1: Phase 2 Config Extensions, `OcrModelManager` & IPC Protocol Contracts

**Files:**
- Modify: `src\EdgeSense.Core\Config\EdgeSenseConfig.cs`
- Create: `src\EdgeSense.Core\Ipc\WorkerProtocol.cs`
- Create: `src\EdgeSense.Core\Ocr\OcrModels.cs`
- Create: `src\EdgeSense.Core\Ocr\OcrModelManager.cs`
- Modify: `tests\EdgeSense.Core.Tests\ConfigStoreTests.cs`
- Create: `tests\EdgeSense.Core.Tests\OcrModelManagerTests.cs`

**Interfaces:**
- Consumes: `EdgeSensePaths`, `EdgeSenseConfig`
- Produces:
  - `enum WebSearchEngine { Bing, Google, Baidu }`
  - `enum OcrDevicePreference { Auto, AcRtx5060BatteryArc, ForceRtx5060, IntelArc140T, Cpu }`
  - `EdgeSenseConfig` additions: `WebSearchEngine` (default `Bing`), `OcrDevicePreference` (default `Auto`), `ImageHostExpirationSeconds` (default `600`, clamped `60..15552000`)
  - `OcrNormalizedRect(double X, double Y, double Width, double Height)` (normalized `0..1` relative to captured bitmap), `OcrCharBox(string Char, OcrNormalizedRect Bounds)`, `OcrLineResult(string Text, float Confidence, OcrNormalizedRect Bounds, IReadOnlyList<OcrCharBox> Chars)`, `OcrDocumentResult(int ImageWidthPx, int ImageHeightPx, string DeviceUsed, double ElapsedMs, IReadOnlyList<OcrLineResult> Lines)`
  - `OcrFrameTransport(string SharedMemoryName, int WidthPx, int HeightPx, int StrideBytes, string PixelFormat, long ByteLength, OcrDevicePreference DevicePreference)` (raw `BGRA32` frame metadata, zero PNG base64)
  - `WorkerRequest` / `WorkerResponse` JSON IPC envelopes (`RequestId`, `Command`, `OcrFrame`, `OcrResult`, `Error`)
  - `OcrModelArtifact(string Id, string FileName, string Url, string ExpectedSha256, long ExpectedMinBytes)`
  - `OcrModelManager(EdgeSensePaths paths, HttpClient? httpClient = null, IReadOnlyList<OcrModelArtifact>? catalog = null)` with `string GetOcrModelsDir()`, `bool AreAllModelsPresent()`, `IReadOnlyList<OcrModelStatus> GetStatus()`, `Task EnsureModelsDownloadedAsync(IProgress<OcrDownloadProgress>? progress = null, CancellationToken ct = default)`

- [ ] **Step 1: Write failing tests in `tests\EdgeSense.Core.Tests\OcrModelManagerTests.cs` and `ConfigStoreTests.cs`**

```csharp
[Fact]
public async Task DownloadModel_VerifiesSha256Atomically_AndCleansPartOnMismatch()
{
    var root = CreateTempRoot();
    var paths = new EdgeSensePaths(root);
    paths.EnsureCreated();

    byte[] validPayload = "fake-onnx-model-bytes"u8.ToArray();
    string validSha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(validPayload)).ToLowerInvariant();

    var badHandler = new StubHttpHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
    {
        Content = new ByteArrayContent("corrupted-bytes"u8.ToArray())
    });
    var badMgr = new OcrModelManager(paths, new HttpClient(badHandler), new[]
    {
        new OcrModelArtifact("det", "det.onnx", "https://models.local/det.onnx", validSha, 5)
    });

    await Assert.ThrowsAsync<InvalidDataException>(() => badMgr.EnsureModelsDownloadedAsync());
    Assert.False(File.Exists(Path.Combine(badMgr.GetOcrModelsDir(), "det.onnx")));
    Assert.Empty(Directory.GetFiles(badMgr.GetOcrModelsDir(), "*.part"));

    var goodHandler = new StubHttpHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(validPayload)
    });
    var goodMgr = new OcrModelManager(paths, new HttpClient(goodHandler), new[]
    {
        new OcrModelArtifact("det", "det.onnx", "https://models.local/det.onnx", validSha, 5)
    });
    await goodMgr.EnsureModelsDownloadedAsync();
    Assert.True(goodMgr.AreAllModelsPresent());
}
```

- [ ] **Step 2: Run tests to verify failure**

Run: `powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 test`
Expected: FAIL (`OcrModelManager` not defined).

- [ ] **Step 3: Implement `EdgeSenseConfig` extensions, `WorkerProtocol.cs`, `OcrModels.cs`, and `OcrModelManager.cs`**

- Extend `EdgeSenseConfig` (`WebSearchEngine`, `OcrDevicePreference`, `ImageHostExpirationSeconds`) + `Clamp()` + unit test assertion in `ConfigStoreTests`.
- Implement `OcrModelManager` streaming downloads to `<FileName>.part.<guid>`, verifying SHA-256 + min byte size before `File.Move(..., overwrite: true)`, and deleting `.part` in `finally` on failure/cancellation.

- [ ] **Step 4: Run tests to verify pass and commit**

Run: `powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 test`
Expected: PASS.

```powershell
git add src/EdgeSense.Core tests/EdgeSense.Core.Tests
git commit -m "feat(phase2): add OCR model manager, shared-memory IPC contracts, and Phase 2 config fields"
```

---

### Task 2: 3-Way DirectML OCR Spike (`Arc 140T` vs `RTX 5060` vs `CPU`) & 4K `SoftwareOnly` Overlay Benchmark

**Files:**
- Create: `docs\superpowers\specs\2026-12-01-ocr-directml-spike-findings.md`
- Modify: `src\EdgeSense.Core\Ocr\OcrModelManager.cs` (populate verified public PP-OCRv4 URLs & SHA-256 hashes)
- Temporary spike inside `E:\Project\EdgeSense\.caches\ocr-spike\` (deleted cleanly after recording findings; downloaded PP-OCRv4 models kept/verified under `data\models\ocr\`)

**Interfaces:**
- Consumes: `EdgeSensePaths`, `OcrModelManager`
- Produces: Empirical verification report in `docs\superpowers\specs\2026-12-01-ocr-directml-spike-findings.md` documenting:
  1. Exact verified public ONNX PP-OCRv4 model URLs (`ch_PP-OCRv4_det_infer.onnx`, `ch_PP-OCRv4_rec_infer.onnx`, `ppocr_keys_v1.txt`) + exact SHA-256 hashes + byte sizes reachable from this machine.
  2. Exact `Microsoft.ML.OnnxRuntime.DirectML` NuGet version, DXGI adapter indices on this laptop (`0x8086` Arc 140T vs `0x10DE` RTX 5060), and exact input/output tensor names & shapes of `det` and `rec`.
  3. **3-Way OCR Benchmark** on synthesized `1920x1080` and `3840x2160` Chinese+English test frames across:
     - `Intel Arc 140T` (`0x8086` DirectML): cold ms, warm ms, `nvidia-smi` confirms zero dGPU wakeup;
     - `RTX 5060` (`0x10DE` DirectML): cold ms, warm ms, `nvidia-smi` VRAM before / during / after worker exit (`0 MB` on exit);
     - `Core Ultra 9 285H CPU` (ONNX CPU EP): cold ms, warm ms.
     Plus an explicit `Auto` default ruling: if Arc 140T passes accuracy & stability with warm 1080p `<= 400 ms` and zero RTX 5060 wake -> `Auto` resolves to silent Intel Arc 140T; otherwise AC -> RTX 5060 / Battery -> Arc 140T.
  4. **4K `SoftwareOnly` WPF Overlay Spike**: open time for a `3840x2160` frozen `BitmapSource` (`NearestNeighbor`, zero fullscreen shimmer/BlurEffect) and 60 simulated mouse-drag selection redraw frames average/p95 ms/frame (`<= 16 ms/frame` target), protected by a hard 15s watchdog timer.
  5. Whether `DirectML` triggers any `C:\` shader/NuGet writes when `TEMP`/`CUDA_CACHE_PATH` are pointed to `data\cache\`.

- [ ] **Step 1: Run throwaway DirectML 3-way + 4K `SoftwareOnly` spike in `E:\Project\EdgeSense\.caches\ocr-spike\`**

Use `Microsoft.ML.OnnxRuntime.DirectML` with `NuGet.Config` & `.caches\` env vars + hard `System.Threading.Timer` watchdogs (60s inference / 15s WPF). Enumerate DXGI adapters via COM `IDXGIFactory1`, download verified PP-OCRv4 ONNX models into `E:\Project\EdgeSense\data\models\ocr\`, benchmark Arc 140T vs RTX 5060 vs CPU on 1080p & 4K Chinese+English images, verify `nvidia-smi` before & after worker exit, and measure 4K `SoftwareOnly` WPF overlay open + 60 drag-redraw frames.

- [ ] **Step 2: Record findings, update `OcrModelManager` default artifact URLs/SHA-256s, clean up `.caches\ocr-spike\`**

Write `docs\superpowers\specs\2026-12-01-ocr-directml-spike-findings.md`, delete `.caches\ocr-spike\`, and update `OcrModelManager`'s default artifact catalog with the exact verified URLs and SHA-256 digests.

- [ ] **Step 3: Commit**

```powershell
git add docs/superpowers/specs/2026-12-01-ocr-directml-spike-findings.md src/EdgeSense.Core/Ocr/OcrModelManager.cs
git commit -m "docs(phase2): record 3-way DirectML and 4K SoftwareOnly spike findings"
```

---

### Task 3: `EdgeSense.AiWorker` Process Host, Named Pipe + `MemoryMappedFile` IPC & Watchdogs

**Files:**
- Modify: `EdgeSense.sln` (add `EdgeSense.AiWorker`)
- Create: `src\EdgeSense.AiWorker\EdgeSense.AiWorker.csproj`
- Create: `src\EdgeSense.AiWorker\Program.cs`
- Create: `src\EdgeSense.AiWorker\NamedPipeWorkerServer.cs`
- Create: `src\EdgeSense.Core\Ipc\AiWorkerClient.cs`
- Test: `tests\EdgeSense.Core.Tests\AiWorkerIpcTests.cs`

**Interfaces:**
- Consumes: `EdgeSensePaths`, `WorkerProtocol` (`WorkerRequest`, `WorkerResponse`, `OcrFrameTransport`)
- Produces:
  - `NamedPipeWorkerServer` (listening on deterministic user-scoped pipe name, `PipeOptions.CurrentUserOnly`, length-prefixed UTF-8 JSON framing, opens per-request `MemoryMappedFile.OpenExisting(frame.SharedMemoryName)`, validates `WidthPx > 0`, `HeightPx > 0`, `PixelFormat == "Bgra32"`, `StrideBytes >= WidthPx * 4`, `ByteLength >= (long)StrideBytes * HeightPx`, idle countdown reset on every request, parent-PID monitor exiting within 1–2s if parent dies, graceful `Shutdown` command)
  - `AiWorkerClient(EdgeSensePaths paths, Func<int> idleTimeoutSeconds, string? workerExeOverride = null)` implementing `IAsyncDisposable`:
    - `Task<bool> PingAsync(CancellationToken ct = default)`
    - `Task<OcrDocumentResult> RunOcrAsync(ReadOnlyMemory<byte> bgraPixels, int widthPx, int heightPx, int strideBytes, OcrDevicePreference devicePreference, CancellationToken ct = default)` (creates `MemoryMappedFile.CreateNew("EdgeSense_Frame_" + Guid.NewGuid().ToString("N"), bgraPixels.Length)`, copies raw pixels once, sends `OcrFrameTransport` over Named Pipe, disposes MMF in `finally`)
    - `Task ShutdownIfRunningAsync(CancellationToken ct = default)`
  - Spawns `EdgeSense.AiWorker.exe --root "<RootDir>" --pipe "<pipeName>" --parent-pid <pid> --idle-sec <sec>` with `TEMP`, `TMP`, `OV_CACHE_DIR`, `CUDA_CACHE_PATH`, `XDG_CACHE_HOME`, `HF_HOME` forced to `paths.CacheDir`.

- [ ] **Step 1: Write failing IPC, shared-memory & lifecycle tests in `tests\EdgeSense.Core.Tests\AiWorkerIpcTests.cs`**

Include two tests:
1. `WorkerAutoExits_OnIdleTimeout_AndWhenParentProcessExits` (2s idle timeout auto-exit + short-lived parent-PID exit + explicit `ShutdownIfRunningAsync`).
2. `WorkerProcesses_RawBgraSharedMemory_AndValidatesBounds` (verifies `RunOcrAsync` transfers raw `BGRA32` buffer over `MemoryMappedFile` cleanly without PNG/base64, disposes the MMF cleanly after completion, and rejects mismatched stride/length metadata).

- [ ] **Step 2: Run tests to verify failure**

Run: `powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 test`
Expected: FAIL (`AiWorkerClient` not found).

- [ ] **Step 3: Implement `EdgeSense.AiWorker` host (`Program.cs`, `NamedPipeWorkerServer.cs`) and `AiWorkerClient.cs`**

- Ensure `EdgeSense.AiWorker` verifies `edgesense.root` fail-closed on startup (`EdgeSensePaths.DetectRootDir(explicitRootDir: ...)`).
- Ensure `AiWorkerClient` serializes spawn/connect with a `SemaphoreSlim` so concurrent requests never double-spawn workers.

- [ ] **Step 4: Run tests to verify pass and commit**

Run: `powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 test`
Expected: PASS.

```powershell
git add EdgeSense.sln src/EdgeSense.AiWorker src/EdgeSense.Core/Ipc tests/EdgeSense.Core.Tests/AiWorkerIpcTests.cs
git commit -m "feat(phase2): add on-demand EdgeSense.AiWorker Named Pipe + BGRA32 shared-memory IPC"
```

---

### Task 4: `OcrPostProcessor`, `DxgiAdapterSelector` (AC/Battery Aware) & `PpOcrEngine`

**Files:**
- Create: `src\EdgeSense.Core\Ocr\OcrPostProcessor.cs`
- Create: `src\EdgeSense.AiWorker\DxgiAdapterSelector.cs`
- Create: `src\EdgeSense.AiWorker\PpOcrEngine.cs`
- Modify: `src\EdgeSense.AiWorker\NamedPipeWorkerServer.cs` (dispatch raw `BGRA32` buffer from `RunOcr` to `PpOcrEngine`)
- Test: `tests\EdgeSense.Core.Tests\OcrPostProcessorTests.cs`

**Interfaces:**
- Consumes: `OcrModels` (`OcrNormalizedRect`, `OcrCharBox`, `OcrLineResult`, `OcrDocumentResult`), `OcrModelManager`, `OcrDevicePreference`
- Produces:
  - `static class OcrPostProcessor`:
    - `IReadOnlyList<OcrNormalizedRect> ExtractDetBoxes(float[] probMap, int mapWidth, int mapHeight, int origWidth, int origHeight, float binThresh = 0.3f, float boxThresh = 0.55f, float unclipRatio = 1.5f)` (connected-component / BFS box extraction + unclip + normalization clamped to `0..1`)
    - `(string Text, float Confidence, IReadOnlyList<OcrCharBox> Chars) DecodeCtcGreedy(float[] logits, int timeSteps, int vocabSize, IReadOnlyList<string> charset, OcrNormalizedRect lineBounds)` (CTC blank=0 + duplicate collapse + character X-interval projection across `lineBounds`)
    - `IReadOnlyList<OcrLineResult> SortReadingOrder(IEnumerable<OcrLineResult> lines)` (top-to-bottom row grouping + left-to-right within rows)
    - `OcrNormalizedRect ClampNormalizedRect(OcrNormalizedRect rect)`
    - `string ExtractSelectionText(OcrDocumentResult doc, OcrNormalizedRect startAnchor, OcrNormalizedRect endAnchor)` / `ExtractTextInRegion(OcrDocumentResult doc, OcrNormalizedRect region)`
  - `DxgiAdapterSelector`: queries Win32 `GetSystemPowerStatus` (`ACLineStatus == 1` AC vs `0` battery) and DXGI adapters (`0x8086` Arc 140T vs `0x10DE` RTX 5060), with injectable `Func<bool> isOnAcPower` + adapter list for deterministic unit testing of `Auto` (per Task 2 ruling), `AcRtx5060BatteryArc`, `ForceRtx5060`, `IntelArc140T`, `Cpu`, and missing-adapter fallback.
  - `PpOcrEngine(EdgeSensePaths paths, OcrModelManager modelManager)` with `Task<OcrDocumentResult> RecognizeAsync(ReadOnlyMemory<byte> bgraPixels, int widthPx, int heightPx, int strideBytes, OcrDevicePreference pref, CancellationToken ct)` (reads raw `BGRA32` directly with zero PNG decode, lazy-loads `det` + `rec` `InferenceSession` on resolved DirectML adapter or CPU fallback, disposes cleanly on idle exit).

- [ ] **Step 1: Write failing tests in `tests\EdgeSense.Core.Tests\OcrPostProcessorTests.cs`**

Include both OCR post-processing tests AND `DxgiAdapterSelector` unit tests covering all 5 `OcrDevicePreference` modes (`Auto`, `AcRtx5060BatteryArc` AC vs Battery, `ForceRtx5060`, `IntelArc140T`, `Cpu`) plus missing-adapter fallback.

```csharp
[Fact]
public void ExtractDetBoxes_AndDecodeCtcGreedy_ProduceNormalizedReadingOrderLines()
{
    int w = 64, h = 32;
    var map = new float[w * h];
    for (int y = 8; y < 16; y++)
        for (int x = 10; x < 42; x++)
            map[y * w + x] = 0.9f;

    var boxes = OcrPostProcessor.ExtractDetBoxes(map, w, h, 1920, 1080);
    var box = Assert.Single(boxes);
    Assert.InRange(box.X, 0.05, 0.25);
    Assert.InRange(box.Width, 0.35, 0.70);

    var charset = new[] { "A", "B", "C" }; // index 0 = blank, 1 = A, 2 = B, 3 = C
    int T = 6, V = 4;
    var logits = new float[T * V];
    void SetTok(int t, int idx) => logits[t * V + idx] = 10f;
    SetTok(0, 1); SetTok(1, 1); SetTok(2, 0); SetTok(3, 2); SetTok(4, 3); SetTok(5, 0); // "ABC"

    var (text, conf, chars) = OcrPostProcessor.DecodeCtcGreedy(logits, T, V, charset, box);
    Assert.Equal("ABC", text);
    Assert.True(conf > 0.9f);
    Assert.Equal(3, chars.Count);
}

[Fact]
public void DragRangeSelection_AndRegionCrop_ClampSafelyAcrossDpiScales()
{
    var line1 = new OcrLineResult("Hello", 0.99f, new OcrNormalizedRect(0.1, 0.1, 0.2, 0.05),
        new[] {
            new OcrCharBox("H", new OcrNormalizedRect(0.10, 0.10, 0.04, 0.05)),
            new OcrCharBox("e", new OcrNormalizedRect(0.14, 0.10, 0.04, 0.05)),
            new OcrCharBox("l", new OcrNormalizedRect(0.18, 0.10, 0.04, 0.05)),
            new OcrCharBox("l", new OcrNormalizedRect(0.22, 0.10, 0.04, 0.05)),
            new OcrCharBox("o", new OcrNormalizedRect(0.26, 0.10, 0.04, 0.05))
        });
    var line2 = new OcrLineResult("World", 0.99f, new OcrNormalizedRect(0.1, 0.2, 0.2, 0.05),
        new[] {
            new OcrCharBox("W", new OcrNormalizedRect(0.10, 0.20, 0.04, 0.05)),
            new OcrCharBox("o", new OcrNormalizedRect(0.14, 0.20, 0.04, 0.05)),
            new OcrCharBox("r", new OcrNormalizedRect(0.18, 0.20, 0.04, 0.05)),
            new OcrCharBox("l", new OcrNormalizedRect(0.22, 0.20, 0.04, 0.05)),
            new OcrCharBox("d", new OcrNormalizedRect(0.26, 0.20, 0.04, 0.05))
        });
    var doc = new OcrDocumentResult(3840, 2160, "IntelArc140T", 180, new[] { line2, line1 });

    var selected = OcrPostProcessor.ExtractSelectionText(doc, new OcrNormalizedRect(0.19, 0.11, 0, 0), new OcrNormalizedRect(0.19, 0.22, 0, 0));
    Assert.Equal("llo\nWor", selected);

    var clamped = OcrPostProcessor.ClampNormalizedRect(new OcrNormalizedRect(-0.2, 0.8, 0.5, 0.5));
    Assert.Equal(0.0, clamped.X);
    Assert.InRange(clamped.Y + clamped.Height, 0.0, 1.0);
}
```

- [ ] **Step 2: Run tests to verify failure**

Run: `powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 test`
Expected: FAIL.

- [ ] **Step 3: Implement `OcrPostProcessor.cs`, `DxgiAdapterSelector.cs`, `PpOcrEngine.cs`, and wire `NamedPipeWorkerServer.cs`**

Apply the Task 2 empirical `Auto` device ruling in `DxgiAdapterSelector`, use the tensor names & shapes verified in Task 2, read raw `BGRA32` pixels directly into DBNet input tensors (no PNG decode), and ensure `Microsoft.ML.OnnxRuntime.DirectML` sessions dispose cleanly on idle shutdown.

- [ ] **Step 4: Run tests to verify pass and commit**

Run: `powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 test`
Expected: PASS.

```powershell
git add src/EdgeSense.Core/Ocr src/EdgeSense.AiWorker tests/EdgeSense.Core.Tests/OcrPostProcessorTests.cs
git commit -m "feat(phase2): add PP-OCRv4 DirectML engine, AC/battery adapter selector, and OCR post-processing"
```

---

### Task 5: `IAiChatProvider` (`OpenAiCompatibleClient`), `WebSearchService` & `ImageSearchService`

**Files:**
- Create: `src\EdgeSense.Core\Ai\IAiChatProvider.cs`
- Create: `src\EdgeSense.Core\Ai\OpenAiCompatibleClient.cs`
- Create: `src\EdgeSense.Core\Search\WebSearchService.cs`
- Create: `src\EdgeSense.Core\Search\ImageSearchService.cs`
- Test: `tests\EdgeSense.Core.Tests\OpenAiCompatibleClientTests.cs`
- Test: `tests\EdgeSense.Core.Tests\WebAndImageSearchTests.cs`

**Interfaces:**
- Consumes: `EdgeSenseConfig`, `ConfigStore`
- Produces:
  - `sealed record AiChatMessage(string Role, string Text, byte[]? ImagePngBytes = null)`
  - `sealed record AiChatRequest(IReadOnlyList<AiChatMessage> Messages, string? SystemPrompt = null, double Temperature = 0.3)`
  - `interface IAiChatProvider { IAsyncEnumerable<string> StreamChatAsync(AiChatRequest request, CancellationToken ct = default); }`
  - `OpenAiCompatibleClient(Func<EdgeSenseConfig> getConfig, ConfigStore configStore, HttpClient? httpClient = null) : IAiChatProvider` (handles SSE `data: {...}`, `[DONE]`, multi-modal `image_url` when `CloudVisionEnabled && ImagePngBytes != null`, redacts API key from any thrown exception message)
  - `static class WebSearchService` (`string BuildSearchUrl(WebSearchEngine engine, string query)`)
  - `sealed record ImageSearchResult(string TargetUrl, bool UsedDirectUpload, string? FallbackReason)`
  - `ImageSearchService(Func<EdgeSenseConfig> getConfig, ConfigStore configStore, HttpClient? httpClient = null)` with `Task<ImageSearchResult> PrepareVisualSearchAsync(byte[] pngBytes, CancellationToken ct = default)` (uploads base64 PNG to ImgBB `https://api.imgbb.com/1/upload?expiration=...&key=...` when key exists -> builds Google Lens `https://lens.google.com/uploadbyurl?url=...` / Bing `https://www.bing.com/images/search?view=detailv2&iss=sbi&q=imgurl:...` / Baidu `https://graph.baidu.com/details?isfromtusoupc=1&tn=pc&carousel=0&image=...` URL; falls back to `UsedDirectUpload: false` + engine homepage if key missing or upload fails)

- [ ] **Step 1: Write failing tests in `OpenAiCompatibleClientTests.cs` and `WebAndImageSearchTests.cs`**

```csharp
// OpenAiCompatibleClientTests.cs
[Fact]
public async Task StreamsSseChunks_HandlesErrorsCleanly_AndNeverLeaksApiKey()
{
    var secret = "sk-top-secret-key-999";
    var sse = "data: {\"choices\":[{\"delta\":{\"content\":\"你好\"}}]}\n\n" +
              "data: {\"choices\":[{\"delta\":{\"content\":\"世界\"}}]}\n\n" +
              "data: [DONE]\n\n";
    var client = CreateClient(secret, _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
    {
        Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
    });

    var sb = new StringBuilder();
    await foreach (var chunk in client.StreamChatAsync(new AiChatRequest(new[] { new AiChatMessage("user", "hi") })))
        sb.Append(chunk);
    Assert.Equal("你好世界", sb.ToString());

    var errClient = CreateClient(secret, _ => new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized)
    {
        Content = new StringContent("{\"error\":{\"message\":\"Invalid key sk-top-secret-key-999\"}}")
    });
    var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
    {
        await foreach (var _ in errClient.StreamChatAsync(new AiChatRequest(new[] { new AiChatMessage("user", "hi") }))) { }
    });
    Assert.DoesNotContain(secret, ex.Message);
}

// WebAndImageSearchTests.cs
[Fact]
public async Task ReverseImageSearch_BuildsDirectUrlWhenConfigured_AndFallsBackToClipboardOnError()
{
    var resNoKey = await CreateImageSearchService(apiKey: "", _ => throw new InvalidOperationException("should not call"))
        .PrepareVisualSearchAsync(new byte[] { 1, 2, 3 });
    Assert.False(resNoKey.UsedDirectUpload);
    Assert.Contains("lens.google.com", resNoKey.TargetUrl);

    var okJson = "{\"data\":{\"url\":\"https://i.ibb.co/abc/crop.png\"},\"success\":true}";
    var resOk = await CreateImageSearchService("imgbb-secret", _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
    {
        Content = new StringContent(okJson, Encoding.UTF8, "application/json")
    }).PrepareVisualSearchAsync(new byte[] { 1, 2, 3 });
    Assert.True(resOk.UsedDirectUpload);
    Assert.Contains("https%3A%2F%2Fi.ibb.co%2Fabc%2Fcrop.png", resOk.TargetUrl);

    var resFail = await CreateImageSearchService("imgbb-secret", _ => new HttpResponseMessage(System.Net.HttpStatusCode.BadGateway))
        .PrepareVisualSearchAsync(new byte[] { 1, 2, 3 });
    Assert.False(resFail.UsedDirectUpload);
    Assert.NotNull(resFail.FallbackReason);
}
```

- [ ] **Step 2: Run tests to verify failure**

Run: `powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 test`
Expected: FAIL.

- [ ] **Step 3: Implement `IAiChatProvider`, `OpenAiCompatibleClient`, `WebSearchService`, and `ImageSearchService`**

- [ ] **Step 4: Run tests to verify pass and commit**

Run: `powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 test`
Expected: PASS.

```powershell
git add src/EdgeSense.Core/Ai src/EdgeSense.Core/Search tests/EdgeSense.Core.Tests
git commit -m "feat(phase2): add OpenAI-compatible SSE client, web search, and reverse image search"
```

---

### Task 6: `ScreenCaptureHelper` & `ScreenshotOverlayWindow` (AI 多截图蒙版)

**Files:**
- Create: `src\EdgeSense.Shell\Capture\ScreenCaptureHelper.cs`
- Create: `src\EdgeSense.Shell\Windows\ScreenshotOverlayWindow.xaml`
- Create: `src\EdgeSense.Shell\Windows\ScreenshotOverlayWindow.xaml.cs`
- Modify: `src\EdgeSense.Shell\Interop\NativeMethods.cs` (add `DWMWA_EXTENDED_FRAME_BOUNDS` / `GetWindowRect` / `PrintWindow` or `BitBlt` helpers)

**Interfaces:**
- Consumes: `MonitorLayoutHelper`, `AiWorkerClient`, `OcrDocumentResult`, `OcrPostProcessor`, `IAiChatProvider`, `WebSearchService`, `ImageSearchService`, `Win32ClipboardListener`, `VaultService`, `SpringAnimator`, `EdgeSenseConfig`
- Produces:
  - `sealed record CapturedFrame(MonitorLayoutHelper.ResolvedMonitorLayout Layout, BitmapSource Image, byte[] BgraPixels, int WidthPx, int HeightPx, int StrideBytes, string? WindowTitle)` with lazy on-demand helpers `byte[] EncodeFullPng()` and `byte[] EncodeCropPng(OcrNormalizedRect region)`
  - `static class ScreenCaptureHelper` with `CapturedFrame CaptureMonitor(MonitorLayoutHelper.ResolvedMonitorLayout layout)` and `CapturedFrame CaptureForegroundWindowOrMonitor(IntPtr foregroundHwnd, MonitorLayoutHelper.ResolvedMonitorLayout fallbackLayout)`
  - `ScreenshotOverlayWindow` with `void OpenForCapture(CapturedFrame frame)`

- [ ] **Step 1: Implement `ScreenCaptureHelper.cs`**

Capture physical monitor `Bounds` (`CopyFromScreen` -> single locked copy producing frozen `Bgra32` `BitmapSource` + raw `byte[] BgraPixels` — zero eager PNG encoding on the capture hot path). Provide lazy `EncodeFullPng()` / `EncodeCropPng(...)` using `PngBitmapEncoder` only when explicitly invoked by save/reverse-image-search/copy-crop/cloud-vision. Implement `CaptureForegroundWindowOrMonitor` for Page Summary using `DwmGetWindowAttribute(DWMWA_EXTENDED_FRAME_BOUNDS)` clamped to monitor bounds.

- [ ] **Step 2: Implement `ScreenshotOverlayWindow.xaml(.cs)`**

- Frameless `Topmost = true`, `AllowsTransparency = false`, `WindowStyle = WindowStyle.None`, placed at 1:1 physical pixels on `frame.Layout` (appears in `<= 50 ms`).
- **4K `SoftwareOnly` optimizations**: set `RenderOptions.BitmapScalingMode="NearestNeighbor"`, `UseLayoutRounding="True"`, `SnapsToDevicePixels="True"`; NO fullscreen `BlurEffect`/`DropShadowEffect`; replace fullscreen animated shimmer with a compact top-center status pill (~220x36 px) while awaiting `AiWorkerClient.RunOcrAsync(frame.BgraPixels, frame.WidthPx, frame.HeightPx, frame.StrideBytes, ...)` asynchronously; draw text highlight & region cutout cleanly via lightweight vector/DrawingVisual layer (`<= 16 ms/frame`).
- **Invisible OCR text layer**: hit-tests pointer against `OcrLineResult`/`OcrCharBox`; switches cursor to `IBeam` over text unless `Alt` is held; drag-select highlights character spans and opens `[复制] · [翻译] · [联网搜索] · [问 AI]` floating pill bar.
- **Region box mode**: dragging outside text (or with `Alt`) draws rounded selection frame + dimensions, opening `[提取文字 (OCR)] · [以图搜图] · [解释/总结区域] · [存入智能收藏] · [复制截图]` floating pill bar (encoding cropped PNG lazily only when the user clicks an image action).
- **Inline streaming AI card**: `[翻译]` / `[问 AI]` / `[解释/总结区域]` streams `IAiChatProvider` output into a compact card right inside the overlay with `[复制结果]` and `[存入智能收藏]`; `[以图搜图]` calls `ImageSearchService.PrepareVisualSearchAsync` (opening browser URL directly or copying cropped PNG + opening homepage with toast on fallback). `Esc` or right-click closes cleanly.

- [ ] **Step 3: Build & run tests**

Run:
```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 test
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 build
```
Expected: 0 warnings, 0 errors, all Core tests PASS.

- [ ] **Step 4: Commit**

```powershell
git add src/EdgeSense.Shell
git commit -m "feat(phase2): add raw-BGRA ScreenCaptureHelper and 4K-optimized ScreenshotOverlayWindow"
```

---

### Task 7: `AiAssistant` Drawer Tab (`总结当前页`), Phase 2 Settings & `App` / `build.ps1` Wiring

**Files:**
- Modify: `src\EdgeSense.Shell\Windows\DrawerWindow.xaml`
- Modify: `src\EdgeSense.Shell\Windows\DrawerWindow.xaml.cs`
- Modify: `src\EdgeSense.Shell\Windows\QuickMenuWindow.xaml.cs`
- Modify: `src\EdgeSense.Shell\App.xaml.cs`
- Modify: `scripts\build.ps1` (publish `EdgeSense.AiWorker` alongside `EdgeSense.Shell` into `app\`, preserving `edgesense.root`)

**Interfaces:**
- Consumes: `ScreenCaptureHelper`, `ScreenshotOverlayWindow`, `AiWorkerClient`, `IAiChatProvider`, `OcrModelManager`, `VaultService`, `ConfigStore`
- Produces:
  - `DrawerTab.AiAssistant` (`AI 助手`) tab with `StartPageSummaryAsync(CapturedFrame frame)` (local `AiWorker` OCR via shared memory + optional lazy `EncodeFullPng()` vision attachment when `CloudVisionEnabled == true` -> streaming structured summary + multi-turn follow-up input + `[复制总结]` / `[存入智能收藏]`)
  - Settings UI additions: `WebSearchEngine`, `OcrDevicePreference` (`自动 (推荐)` / `插电独显 RTX 5060 / 离电核显` / `强制 RTX 5060` / `仅 Intel Arc 140T` / `仅 CPU`), `ImageHostExpirationSeconds`, OCR model status + `[下载 / 校验 OCR 模型]` button with progress bar
  - `Win+Alt+A` & QuickMenu `✨ AI 多截图` -> `StartAiScreenshot()` (captures monitor under cursor/handle before opening `ScreenshotOverlayWindow`); QuickMenu `📝 总结当前页` -> captures foreground window before opening `DrawerTab.AiAssistant`

- [ ] **Step 1: Add `AiAssistant` tab and Phase 2 Settings controls to `DrawerWindow.xaml(.cs)`**

- [ ] **Step 2: Wire `App.xaml.cs`, `QuickMenuWindow.xaml.cs`, and `scripts\build.ps1 publish`**

Ensure `App.CleanupRuntime()` shuts down `AiWorkerClient` cleanly on exit, and `scripts\build.ps1 publish` outputs `EdgeSense.Shell.exe` and `EdgeSense.AiWorker.exe` (and their shared dependencies) into `E:\Project\EdgeSense\app\`.

- [ ] **Step 3: Build, test, and publish**

Run:
```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 test
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 publish
```
Expected: All Core tests PASS; `E:\Project\EdgeSense\app\EdgeSense.Shell.exe` and `E:\Project\EdgeSense\app\EdgeSense.AiWorker.exe` exist.

- [ ] **Step 4: Commit**

```powershell
git add src/EdgeSense.Shell scripts/build.ps1
git commit -m "feat(phase2): wire AiAssistant page summary tab, Phase 2 settings, and AiWorker publish"
```

---

### Task 8: Full Phase 2 End-to-End Verification & VRAM Reclamation Audit

**Files:**
- Modify (only if smoke/benchmark flags uncover edge cases): `src\EdgeSense.AiWorker\Program.cs` or `src\EdgeSense.Shell\App.xaml.cs`
- Test: live CLI benchmark & `--smoke-test` run against `E:\Project\EdgeSense\app\`

**Interfaces:**
- Consumes: `E:\Project\EdgeSense\app\EdgeSense.Shell.exe`, `E:\Project\EdgeSense\app\EdgeSense.AiWorker.exe`, `OcrModelManager`

- [ ] **Step 1: Run full Core unit test suite & release publish**

Run:
```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 test
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 publish
```
Expected: All unit tests PASS (`0 failed, 0 skipped`), clean publish.

- [ ] **Step 2: Verify live `EdgeSense.AiWorker` raw-`BGRA32` OCR + idle-exit `nvidia-smi` VRAM reclamation**

Run a one-shot verification script (in `.caches\verify-p2.ps1`, deleted after run) that:
1. Synthesizes a 1920x1080 Chinese+English raw `BGRA32` frame in memory.
2. Calls `AiWorkerClient` (using `app\EdgeSense.AiWorker.exe` with `IdleTimeout = 5s`): runs passes covering `Auto` and `ForceRtx5060` (`cold` + `warm`), asserts non-empty recognized text (`>= 1` line), records `DeviceUsed` and `ElapsedMs`.
3. Waits `6s` for `EdgeSense.AiWorker.exe` auto-exit, verifies process exited and `nvidia-smi --query-compute-apps=pid,process_name,used_memory --format=csv,noheader` shows zero `EdgeSense` compute allocations.

- [ ] **Step 3: Verify `EdgeSense.Shell.exe --smoke-test` and zero-C: invariants**

Run `Start-Process -Wait -PassThru` on `E:\Project\EdgeSense\app\EdgeSense.Shell.exe --smoke-test`:
- Confirm exit code `0`, `WorkingSetMB <= 105 MB`, `PrivateMemoryMB <= 55 MB`, `0 MB` dGPU VRAM on Shell idle.
- Confirm `%LOCALAPPDATA%\EdgeSense` and `%APPDATA%\EdgeSense` do NOT exist and all models/caches reside under `E:\Project\EdgeSense\`.

- [ ] **Step 4: Final commit (if any verification fix was needed)**

---

## Self-Review Checklist

1. **Spec coverage:** Covers every Phase 2 deliverable in Section 8 (`EdgeSense.AiWorker` Named Pipe + `MemoryMappedFile` raw `BGRA32` + idle auto-exit, DirectML Arc 140T / RTX 5060 PP-OCRv4 local OCR with AC/battery awareness, 4K `SoftwareOnly`-safe fullscreen overlay with invisible `IBeam` text selection + region box + `[复制/翻译/联网搜/问 AI/以图搜图/存收藏]`, active-window Page Summary in `AI 助手` tab, Scheme B OpenAI-compatible streaming client with DPAPI credentials, ImgBB temp upload + clipboard fallback).
2. **Step scan:** Every task specifies exact files, C# types/signatures, failing test assertions, and `scripts\build.ps1` verification commands without bloated code transcripts.
3. **Type consistency:** `WebSearchEngine`, `OcrDevicePreference`, `OcrFrameTransport`, `OcrDocumentResult`, `OcrModelManager`, `AiWorkerClient`, `OcrPostProcessor`, `IAiChatProvider`, `ImageSearchService`, `ScreenCaptureHelper`, `ScreenshotOverlayWindow`, and `DrawerTab.AiAssistant` match across Tasks 1–8.
4. **Review Focus coverage:** All 6 Review Focus failure modes map directly to tests/empirical checks in Tasks 1–5.
5. **Proportion:** Concise 8-task plan, balanced and immediately executable.

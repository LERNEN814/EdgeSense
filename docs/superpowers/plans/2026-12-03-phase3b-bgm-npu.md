# EdgeSense Phase 3B (Silent Internal-Audio BGM Recognition + Intel AI Boost NPU Semantic Indexing) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Enable silent internal-audio BGM recognition (`NAudio` `WasapiLoopbackCapture` + DirectML MDX-Net vocal separation in `EdgeSense.AiWorker` + pure C# Shazam primary with AudD/ACRCloud DPAPI fallback) and Intel AI Boost NPU background semantic indexing & hybrid search for Smart Shelf (`OpenVINO.CSharp.API` + `OpenVINO.runtime.win` running `bge-small-zh-v1.5` in `EdgeSense.AiWorker`, pure .NET `.txt/.md/.docx/.pdf` text extraction, silent Arc 140T image OCR, SQLite `user_version = 2` `vault_embeddings`, and FTS5 + cosine similarity RRF fusion).

**Architecture:** `EdgeSense.Core` gains Phase 3B paths/config/SQLite v2 migration, `BgmModelManager`, `EmbeddingModelManager`, BGM fingerprinting/recognition (`AudioResampler`, `ShazamSignatureGenerator`, `ShazamRecognizer`, `AudDRecognizer`, `AcrCloudRecognizer`, `BgmRecognitionService`), and semantic indexing/search (`VaultTextExtractor`, `VaultEmbeddingStore`, `VaultSemanticIndexer`, `VaultService.SearchHybridAsync`). `EdgeSense.AiWorker` adds lazy `MdxVocalSeparator` (DirectML) and `OpenVinoEmbeddingEngine` + `BertWordPieceTokenizer` (OpenVINO `NPU -> GPU -> CPU`) without initializing DirectML/DXGI during NPU embedding runs. `EdgeSense.Shell` adds `WasapiLoopbackRecorder`, right-edge Acrylic `BgmCaptureWindow`, background indexer wiring in `App.xaml.cs`, and Smart Shelf hybrid search + Settings UI in `DrawerWindow`.

**Tech Stack:** `.NET 10` (`net10.0-windows`), `WPF`, `NAudio.Wasapi`, `Microsoft.ML.OnnxRuntime.DirectML` (`1.24.4`), `OpenVINO.CSharp.API` + `OpenVINO.runtime.win`, `PdfPig`, `SQLite` + `FTS5`, `xUnit`.

**Spec:** [2026-12-01-edgesense-design.md](file:///E:/Project/EdgeSense/docs/superpowers/specs/2026-12-01-edgesense-design.md)

---

## Global Constraints

- **Zero-C: drive policy:** Never run bare `dotnet restore/build/test/publish` — ALWAYS use `powershell -ExecutionPolicy Bypass -File E:\Project\EdgeSense\scripts\build.ps1 <build|test|publish>`. Models live under `E:\Project\EdgeSense\data\models\audio\` and `E:\Project\EdgeSense\data\models\embedding\`; OpenVINO cache (`OV_CACHE_DIR`) resolves to `E:\Project\EdgeSense\data\cache\openvino\`. Never write to `SpecialFolder.*` or `Path.GetTempPath()`.
- **Zero DLL collision & zero RTX 5060 wakeup during NPU indexing:** Never add `Intel.ML.OnnxRuntime.OpenVino` alongside `Microsoft.ML.OnnxRuntime.DirectML`; use `OpenVINO.CSharp.API` + `OpenVINO.runtime.win` strictly inside `EdgeSense.AiWorker` (NOT `EdgeSense.Shell`). Lazily initialize DirectML and OpenVINO independently so NPU embedding calls never initialize DirectML/DXGI or wake RTX 5060. Background image OCR for Smart Shelf MUST target `OcrDevicePreference.IntelArc140T`.
- **On-demand & zero idle footprint:** Never start `EdgeSense.AiWorker` during `--smoke-test` or Shell idle startup; never auto-start background indexing unless `SemanticIndexingEnabled` and `EmbeddingModelManager.AreAllModelsPresent()` are both true.
- **Publish safety:** Always stop running `EdgeSense.Shell` / `EdgeSense.AiWorker` / `llama-server` before `scripts\build.ps1 publish`.
- **Cancellation safety:** Never dispose active download `CancellationTokenSource` from `OnWindowClosing` while async tasks still hold it; use non-disposing `RequestCancel(cts)` and owner-disposal `finally` blocks.

---

### Task 1: Paths, Config Extensions, SQLite v2 Schema & Model Asset Managers

**Files:**
- Modify: `src\EdgeSense.Core\Paths\EdgeSensePaths.cs`
- Modify: `src\EdgeSense.Core\Config\EdgeSenseConfig.cs`
- Modify: `src\EdgeSense.Core\Storage\EdgeSenseDb.cs`
- Create: `src\EdgeSense.Core\Audio\BgmModelManager.cs`
- Create: `src\EdgeSense.Core\Semantic\EmbeddingModelManager.cs`
- Modify: `tests\EdgeSense.Core.Tests\ConfigStoreTests.cs`
- Modify: `tests\EdgeSense.Core.Tests\EdgePathPolicyTests.cs`
- Create: `tests\EdgeSense.Core.Tests\Phase3bStorageAndAssetsTests.cs`

- [ ] **Step 1: Write failing tests for new paths, Phase 3B config defaults/clamping, SQLite v1->v2 lossless migration + `ON DELETE CASCADE`, and atomic model asset managers.**
- [ ] **Step 2: Implement `AudioModelsDir`/`EmbeddingModelsDir`/`OpenVinoCacheDir`, config properties, `EdgeSenseDb` v2 schema migration (`vault_embeddings`), `BgmModelManager`, and `EmbeddingModelManager`.**
- [ ] **Step 3: Run `scripts\build.ps1 test`, review via `dart-reviewer`, and commit.**

### Task 2: Hardware & Network Empirical Spike (NPU OpenVINO + DirectML MDX-Net + Shazam)

**Files:**
- Create: `docs\superpowers\specs\2026-12-03-phase3b-bgm-npu-spike-findings.md`
- Modify: `src\EdgeSense.Core\Audio\BgmModelManager.cs`
- Modify: `src\EdgeSense.Core\Semantic\EmbeddingModelManager.cs`
- Temporary harness in `E:\Project\EdgeSense\.caches\phase3b-spike\` (deleted cleanly afterwards; verified models retained in `data\models\audio\` and `data\models\embedding\`).

- [ ] **Step 1: Benchmark `OpenVINO.CSharp.API` + `OpenVINO.runtime.win` on `NPU` (`Intel(R) AI Boost`), `GPU` (`Arc 140T`), `CPU` with `bge-small-zh-v1.5` static shape, `OV_CACHE_DIR`, cosine similarity check, and `nvidia-smi` `0` RTX 5060 wakeup.**
- [ ] **Step 2: Benchmark MDX-Net ONNX vocal separation (`UVR-MDX-NET-Inst_HQ_4.onnx` or verified lightweight equivalent) on DirectML (`Arc 140T` vs `RTX 5060`), record exact tensor names/STFT params, latency, VRAM, and exit cleanup.**
- [ ] **Step 3: Verify pure-C# Shazam acoustic signature request against `amp.shazam.com` on this network and document exact behavior/headers.**
- [ ] **Step 4: Write `2026-12-03-phase3b-bgm-npu-spike-findings.md`, update `BgmModelManager` / `EmbeddingModelManager` verified catalogs, delete `.caches\phase3b-spike\`, run `scripts\build.ps1 test`, review via `dart-reviewer`, and commit.**

### Task 3: `EdgeSense.AiWorker` & IPC Extensions (`SeparateVocals` + `ComputeEmbeddings`)

**Files:**
- Modify: `src\EdgeSense.Core\Ipc\WorkerProtocol.cs`
- Modify: `src\EdgeSense.Core\Ipc\AiWorkerClient.cs`
- Modify: `src\EdgeSense.AiWorker\EdgeSense.AiWorker.csproj`
- Create: `src\EdgeSense.AiWorker\MdxVocalSeparator.cs`
- Create: `src\EdgeSense.AiWorker\BertWordPieceTokenizer.cs`
- Create: `src\EdgeSense.AiWorker\OpenVinoEmbeddingEngine.cs`
- Modify: `src\EdgeSense.AiWorker\NamedPipeWorkerServer.cs`
- Modify: `src\EdgeSense.AiWorker\Program.cs`
- Modify/Create: `tests\EdgeSense.Core.Tests\AiWorkerIpcTests.cs`, `tests\EdgeSense.Core.Tests\WorkerEnginesTests.cs`

- [ ] **Step 1: Add failing tests for new IPC protocols, caller-owned MMF audio separation roundtrip, embedding batch roundtrip, WordPiece tokenization, and STFT/iSTFT accuracy.**
- [ ] **Step 2: Implement IPC extensions, `AiWorkerClient` methods (`OV_CACHE_DIR`), `MdxVocalSeparator`, `BertWordPieceTokenizer`, and `OpenVinoEmbeddingEngine`.**
- [ ] **Step 3: Run `scripts\build.ps1 test` and `scripts\build.ps1 build`, review via `dart-reviewer`, and commit.**

### Task 4: BGM Recognition Pipeline (`EdgeSense.Core\Audio\...`)

**Files:**
- Create: `src\EdgeSense.Core\Audio\AudioResampler.cs`
- Create: `src\EdgeSense.Core\Audio\ShazamSignatureGenerator.cs`
- Create: `src\EdgeSense.Core\Audio\BgmModels.cs`
- Create: `src\EdgeSense.Core\Audio\IBgmFingerprintRecognizer.cs`
- Create: `src\EdgeSense.Core\Audio\ShazamRecognizer.cs`
- Create: `src\EdgeSense.Core\Audio\AudDRecognizer.cs`
- Create: `src\EdgeSense.Core\Audio\AcrCloudRecognizer.cs`
- Create: `src\EdgeSense.Core\Audio\BgmRecognitionService.cs`
- Create: `tests\EdgeSense.Core.Tests\BgmRecognitionTests.cs`

- [ ] **Step 1: Write failing tests covering resampler/WAV encoding, silence detection, Shazam signature CRC32 determinism, dual-track instrumental->raw retry, Shazam-error fallback to AudD/ACRCloud, and API key redaction.**
- [ ] **Step 2: Implement resampler, Shazam signature generator, Shazam/AudD/ACRCloud recognizers, and `BgmRecognitionService`.**
- [ ] **Step 3: Run `scripts\build.ps1 test`, review via `dart-reviewer`, and commit.**

### Task 5: Smart Shelf Multi-Format Text Extraction, NPU Background Indexer & Hybrid Search

**Files:**
- Modify: `src\EdgeSense.Core\EdgeSense.Core.csproj` (`PdfPig`)
- Create: `src\EdgeSense.Core\Semantic\VaultTextExtractor.cs`
- Create: `src\EdgeSense.Core\Semantic\VaultEmbeddingStore.cs`
- Create: `src\EdgeSense.Core\Semantic\VaultSemanticIndexer.cs`
- Modify: `src\EdgeSense.Core\Vault\VaultModels.cs`
- Modify: `src\EdgeSense.Core\Vault\VaultService.cs`
- Create: `tests\EdgeSense.Core.Tests\SemanticSearchAndExtractorTests.cs`

- [ ] **Step 1: Write failing tests for `.txt/.md/.docx/.pdf` text extraction, Zip-Bomb limits, `VaultEmbeddingStore` upsert/cascade/stats, `VaultSemanticIndexer` queue & skip-when-missing, and `VaultService.SearchHybridAsync` RRF fusion.**
- [ ] **Step 2: Implement `VaultTextExtractor`, `VaultEmbeddingStore`, `VaultSemanticIndexer`, and `VaultService.SearchHybridAsync` + `RelocateFileAsync` cache invalidation.**
- [ ] **Step 3: Run `scripts\build.ps1 test`, review via `dart-reviewer`, and commit.**

### Task 6: `EdgeSense.Shell` UI & Wiring (`WasapiLoopbackRecorder`, `BgmCaptureWindow`, Smart Shelf Hybrid Search & Settings)

**Files:**
- Modify: `src\EdgeSense.Shell\EdgeSense.Shell.csproj` (`NAudio.Wasapi`)
- Create: `src\EdgeSense.Shell\Audio\WasapiLoopbackRecorder.cs`
- Create: `src\EdgeSense.Shell\Windows\BgmCaptureWindow.xaml` & `.xaml.cs`
- Modify: `src\EdgeSense.Shell\App.xaml.cs`
- Modify: `src\EdgeSense.Shell\Windows\DrawerWindow.xaml` & `.xaml.cs`

- [ ] **Step 1: Implement `WasapiLoopbackRecorder` and right-edge Acrylic/Spring `BgmCaptureWindow` (recording waveform, analyzing stages, result card, silence/fallback-key actions).**
- [ ] **Step 2: Wire `RecognizeBgm`, `VaultTextExtractor` (silent `Arc 140T` image OCR callback), and `VaultSemanticIndexer` in `App.xaml.cs`.**
- [ ] **Step 3: Wire hybrid search & `"语义匹配"` badges in `DrawerWindow` Smart Shelf and BGM/NPU settings/downloaders/rebuild-index controls in Settings.**
- [ ] **Step 4: Run `scripts\build.ps1 test`, `build`, `publish`, verify `app\EdgeSense.Shell.exe --smoke-test`, review via `dart-reviewer`, and commit.**

### Task 7: End-to-End Live Hardware Verification & Final `pro` Whole-Branch Review

- [ ] **Step 1: Run `scripts\build.ps1 test` & `scripts\build.ps1 publish`.**
- [ ] **Step 2: Run live NPU semantic indexing & query verification (`.txt/.docx/.pdf/PNG` -> OpenVINO `NPU` -> natural-language recall + `nvidia-smi` `0` RTX 5060 wakeup) and live BGM separation + Shazam/pipeline verification + `AiWorker` idle auto-exit `0 MB` VRAM check in `.caches\verify-p3b\` (delete afterwards).**
- [ ] **Step 3: Verify `app\EdgeSense.Shell.exe --smoke-test` (`WorkingSetMB <= 115`, `PrivateMemoryMB <= 60`) and Zero-C: audit.**
- [ ] **Step 4: Run `pro` whole-branch review (`git diff main...HEAD`), resolve any findings, re-verify, and present to user for live desktop testing before merging `feat/phase3b-bgm-npu` to `main`.**

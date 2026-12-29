# EdgeSense v2 Optimization Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Deliver EdgeSense `v1.1.0` with noticeably smoother motion/UI interactions, lossless disk & RAM slimming (`app/` ≤ 130 MB, pruned `runtime/llama/`, bounded `data/cache/`, deterministic native frame memory, idle heavy-window recycling), faster OCR/BGM/NPU inference hot paths, and clean anonymized GitHub release history.

**Architecture:** Build pure-Core memory/cache/motion/pruning primitives first, then accelerate `EdgeSense.AiWorker` hot paths (width-bucketed PP-OCRv4 + SIMD CTC, parallel zero-alloc MDX STFT, OpenVINO tensor/buffer reuse), then upgrade WPF motion and virtualized/throttled UI in `EdgeSense.Shell` (preserving `RenderMode.SoftwareOnly` and DWM Acrylic), and finally slim `scripts/build.ps1` + Inno Setup packaging and rewrite anonymized release history.

**Tech Stack:** C# / .NET 10 (`net10.0-windows` x64), WPF + Win32 DWM/GDI, `System.Numerics.Tensors`, ONNX Runtime DirectML 1.24.4, OpenVINO.CSharp.API 2025.4.0, xUnit, PowerShell 5.1, Inno Setup 7.

**Spec:** [2026-12-29-v2-performance-motion-footprint-design.md](file:///E:/Project/EdgeSense/docs/superpowers/specs/2026-12-29-v2-performance-motion-footprint-design.md)

---

## Global Constraints

- **Zero-C: drive policy**: Never write app data, caches, models, NuGet packages, or temp files to `C:\` (`%APPDATA%`, `%LOCALAPPDATA%`, `%TEMP%`). Temporary verification scripts go in `E:\Project\temp-builds\<task>` and are deleted after verification.
- **Build & test command**: Always run `powershell -ExecutionPolicy Bypass -File E:\Project\EdgeSense\scripts\build.ps1 <build|test|publish>`. Never run bare `dotnet build/test/publish`. Stop `EdgeSense.Shell` / `EdgeSense.AiWorker` / `llama-server` before `publish`.
- **Keep `RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly`**: Never switch the Shell process back to WPF hardware rendering.
- **0 MB idle dGPU & full hardware fallback**: Idle/hover/drawer/NPU indexing must never wake RTX 5060. Keep NPU → Intel Arc 140T (`GPU.0`) → CPU fallback intact (including `cache.json` and `ggml-cpu-*.dll`).
- **Keep local LLM default untouched**: Keep `Qwen3VL-8B-Instruct-Q4_K_M.gguf`, `mmproj-Qwen3VL-8B-Instruct-Q8_0.gguf`, and `llama.cpp b12939 CUDA 13.5` launch flags (`--load-mode none -fa on -ctk q8_0 -ctv q8_0 --reasoning-budget 0`).
- **Anonymous commits**: Every commit on the public release branch MUST set `GIT_AUTHOR_NAME="EdgeSense Dev"`, `GIT_AUTHOR_EMAIL="noreply@users.noreply.github.com"`, `GIT_COMMITTER_NAME="EdgeSense Dev"`, `GIT_COMMITTER_EMAIL="noreply@users.noreply.github.com"`.

---

## Review Focus

1. **Use-after-dispose / double-dispose of `NativePixelBuffer` & `CapturedFrame`**: Rapid `Win+Alt+A` reopen or `Esc` while background OCR is writing the MMF must never read freed native memory or double-free; cancel & wait/detach OCR safely or hold an in-flight lease before `NativeMemory.Free` (pinned by tests in Tasks 1 & 5).
2. **Out-of-order async thumbnail callbacks on recycled `ListBox` cards**: Fast typing in Smart Shelf / Clipboard search while earlier thumbnails finish decoding must not attach stale images to wrong/recycled cards or throw after drawer recycle (pinned in Task 4).
3. **Cache maintenance vs. locked OpenVINO blobs and active `.part` downloads**: `CacheMaintenanceService` must never delete `.part`, `.download`, or `.verified.sha256` files, and must silently skip OS-locked files without aborting remaining cleanup (pinned in Task 1).
4. **`ArrayPool<float>` oversized buffer slicing & OCR box reordering**: `ArrayPool<float>.Shared.Rent(n)` may return length `> n`; passing oversized arrays directly to `DenseTensor<float>` or losing original box mapping during width-bucketing would corrupt recognition or drop lines (pinned in Task 2).
5. **`DrawerWindow` 60s idle recycle vs. active AI context, unsaved Settings edits, or concurrent open**: Idle recycle must never drop AI conversation history or active tab, must abort if Settings has unsaved edits or an AI stream/download is active, and must rehydrate seamlessly on next open (pinned in Tasks 4 & 5).

---

## File Structure Map

| File | Action | Responsibility |
| :--- | :---: | :--- |
| `src/EdgeSense.Core/Memory/NativePixelBuffer.cs` | Create | Deterministic `NativeMemory`-backed `MemoryManager<byte>` with exact size, `IntPtr Pointer`, reference-counted lease (`TryAcquireLease`), and idempotent `Dispose()`. |
| `src/EdgeSense.Core/Paths/CacheMaintenanceService.cs` | Create | OpenVINO stale blob deduplication + 256 MB LRU quota pruning (skipping locked files & `.part`/`.download`/`.verified.sha256`). |
| `src/EdgeSense.Core/Motion/SpringSolver.cs` | Modify | Optional per-channel `positionEpsilon`/`velocityEpsilon` + `SpringPreset` / `SpringPresets`. |
| `src/EdgeSense.Core/Ai/LocalLlmAssetManager.cs` | Modify | Filter runtime zip extraction to `llama-server.exe` + required `*.dll` (excluding `llama-cli-impl.dll` & 21 CLI `.exe`s) + `PruneUnusedRuntimeFiles()`. |
| `installer/payload/fetch-assets.ps1` | Modify | Apply identical runtime zip entry filter during installer asset download. |
| `src/EdgeSense.Core/Ocr/OcrPostProcessor.cs` | Modify | Span overloads for `ExtractDetBoxes` (pooled `visited`/`stack`) and `DecodeCtcGreedy` (SIMD `TensorPrimitives.IndexOfMax` + lazy confidence). |
| `src/EdgeSense.AiWorker/PpOcrEngine.cs` | Modify | Width-sorted adaptive recognition batching + `Parallel.For` + `ArrayPool<float>` (exact `Memory<float>` slicing) + zero-copy Span calls. |
| `src/EdgeSense.AiWorker/MdxVocalSeparator.Stft.cs` & `MdxVocalSeparator.cs` | Modify | Zero-alloc `Fft5120` overload, parallel frame `ForwardStft`/`InverseStft` with deterministic overlap-add, pooled chunk input & Span output consumer. |
| `src/EdgeSense.AiWorker/BertWordPieceTokenizer.cs` & `OpenVinoEmbeddingEngine.cs` | Modify | Allocation-free `EncodeInto(...)` + reused `long[]` buffers and pre-fetched `InferRequest` tensor writes. |
| `src/EdgeSense.Shell/Motion/SpringAnimator.cs` | Modify | VSync `RenderingEventArgs.RenderingTime` dedup, zero per-frame allocations, preset/epsilon overloads. |
| `src/EdgeSense.Shell/Interop/NativeMethods.cs`, `Win32Backdrop.cs`, `MonitorLayoutHelper.cs` | Modify | `DWMWA_TRANSITIONS_FORCEDISABLED`, `MoveWindowFast` (`SWP_NOSIZE \| SWP_NOZORDER \| SWP_NOACTIVATE`), and verified `LWA_ALPHA` helper (if spike passes). |
| `src/EdgeSense.Shell/Windows/QuickMenuWindow.xaml(.cs)`, `BgmCaptureWindow.xaml(.cs)`, `EdgeHandleWindow.xaml(.cs)` | Modify | Smooth Acrylic entrance/exit, `ScaleTransform.ScaleY` waveform bars, spring handle hover/fullscreen transitions. |
| `src/EdgeSense.Core/Collections/BoundedLruCache.cs` & `src/EdgeSense.Core/Ai/StreamingDeltaCoalescer.cs` | Create | Pure testable LRU cache (capacity 64) and streaming delta coalescer consumed by `AsyncThumbnailCache` and `StreamingTextBuffer`. |
| `src/EdgeSense.Shell/Windows/AsyncThumbnailCache.cs` | Create | WPF off-UI `BitmapImage` decoder (`DecodePixelWidth = 96`) backed by `BoundedLruCache` with cancellation/generation guard. |
| `src/EdgeSense.Shell/Windows/DrawerSessionState.cs` | Create | Lightweight session holder for active tab + AI assistant transcript & chat history across idle recycles. |
| `src/EdgeSense.Shell/Windows/StreamingTextBuffer.cs` | Create | WPF `DispatcherTimer` (33 ms) adapter over `StreamingDeltaCoalescer` shared by `DrawerWindow.AiAssistant` and `ScreenshotOverlayWindow`. |
| `src/EdgeSense.Shell/Windows/DrawerWindow.xaml(.cs)`, `DrawerWindow.AiAssistant.cs` | Modify | Virtualized `ListBox` for Vault & Clipboard, async thumbnails, `DrawerSessionState`, `StreamingTextBuffer`, Acrylic motion, remove un-wired `QuickTranslateCheckBox`, wire `CacheMaintenanceService` + `PruneUnusedRuntimeFiles()`. |
| `src/EdgeSense.Shell/Capture/ScreenCaptureHelper.cs` | Modify | `CapturedFrame : IDisposable` using `NativePixelBuffer`, fast `CreateDIBSection` + `BitBlt` with GDI+ fallback. |
| `src/EdgeSense.Shell/Windows/ScreenshotOverlayWindow.xaml.cs` | Modify | Pooled highlight `Rectangle`s, frame-coalesced `MouseMove`, cached `DimensionBadge` measure, `StreamingTextBuffer`, deterministic `CapturedFrame` disposal with in-flight OCR lease. |
| `src/EdgeSense.Shell/App.xaml.cs` | Modify | Root-scoped single-instance `Mutex`, `_bgmCaptureWindow` in `IsOwnWindowHandle`, `DrawerSessionState`, 60s idle window recycler, delayed background `CacheMaintenanceService`. |
| `scripts/build.ps1`, `installer/build-installer.ps1`, `README.md` | Modify | `win-x64` publish + native trim (≤ 130 MB `app/`), slimmed `v1.1.0` installer, updated docs, anonymized git history. |

---

### Task 1: Core Primitives — `NativePixelBuffer`, `CacheMaintenanceService`, `SpringPresets` & `llama` Runtime Pruning

**Files:**
- Create: `src/EdgeSense.Core/Memory/NativePixelBuffer.cs`
- Create: `src/EdgeSense.Core/Paths/CacheMaintenanceService.cs`
- Modify: `src/EdgeSense.Core/Motion/SpringSolver.cs`
- Modify: `src/EdgeSense.Core/Ai/LocalLlmAssetManager.cs`
- Modify: `installer/payload/fetch-assets.ps1`
- Test: `tests/EdgeSense.Core.Tests/V2CoreInfraTests.cs`
- Test: `tests/EdgeSense.Core.Tests/SpringAndEdgeLayoutTests.cs`
- Test: `tests/EdgeSense.Core.Tests/LocalLlmAssetManagerTests.cs`

**Interfaces:**
- Produces:
  - `EdgeSense.Core.Memory.NativePixelBuffer : MemoryManager<byte>` with `public static NativePixelBuffer Allocate(int byteLength)`, `public IntPtr Pointer { get; }`, `public int ByteLength { get; }`, `public bool IsDisposed { get; }`, `public IDisposable? TryAcquireLease()` (returns ref-count lease keeping native memory alive until both owner `Dispose()` and all leases dispose), `public void Dispose()`.
  - `EdgeSense.Core.Paths.CacheMaintenanceReport(int DeletedFiles, long FreedBytes, int SkippedLockedFiles, long RemainingBytes)` and `EdgeSense.Core.Paths.CacheMaintenanceService` with `public const long DefaultQuotaBytes = 256L * 1024 * 1024`, `public CacheMaintenanceReport RunMaintenance(long maxBytes = DefaultQuotaBytes)`, `public CacheMaintenanceReport ClearAll(bool includeOpenVinoBlobs = true)`.
  - `EdgeSense.Core.Motion.SpringPreset(double Stiffness, double Damping, double PositionEpsilon, double VelocityEpsilon)` and `EdgeSense.Core.Motion.SpringPresets` (`SnappyOpen`, `CrispClose`, `MicroFeedback`, `NormalizedOpacity`); `SpringSolver` ctor accepting optional `positionEpsilon = 0.05`, `velocityEpsilon = 0.5` plus `SpringSolver(SpringPreset preset)`.
  - `LocalLlmAssetManager.ShouldKeepRuntimeEntry(string relativeEntryPath)` (`internal static bool`) and `public (int DeletedFiles, long FreedBytes) PruneUnusedRuntimeFiles()`.

- [ ] **Step 1: Write failing tests in `tests/EdgeSense.Core.Tests/V2CoreInfraTests.cs`, `SpringAndEdgeLayoutTests.cs`, and `LocalLlmAssetManagerTests.cs`**

```csharp
// V2CoreInfraTests.cs
[Fact]
public void NativePixelBuffer_ReadsWrites_HandlesDoubleDispose_AndDefersFreeUntilLeaseReleased()
{
    var buffer = NativePixelBuffer.Allocate(4096);
    buffer.Memory.Span.Fill(0x5A);
    Assert.NotEqual(IntPtr.Zero, buffer.Pointer);
    Assert.Equal(4096, buffer.ByteLength);

    var lease = buffer.TryAcquireLease();
    Assert.NotNull(lease);

    buffer.Dispose();
    buffer.Dispose(); // idempotent double-dispose
    Assert.True(buffer.IsDisposed);
    Assert.Null(buffer.TryAcquireLease());
    // Native memory stays valid while lease is held
    Assert.Equal(0x5A, buffer.Memory.Span[4095]);

    lease!.Dispose();
    lease.Dispose(); // idempotent lease dispose
    Assert.Equal(IntPtr.Zero, buffer.Pointer);
}

[Fact]
public void CacheMaintenanceService_DedupsOpenVinoBlobs_EnforcesQuota_AndPreservesPartAndLockedFiles()
{
    // Temp root under E:\Project\EdgeSense\.caches\test-tmp\...
    // Create 2 .blob files in data/cache/openvino (older + newer) -> older deleted, newer kept.
    // Create old shader cache files exceeding quota + active ".part" + ".download" + ".verified.sha256"
    // + one FileStream-locked file -> locked file counted in SkippedLockedFiles, part/download/verified untouched,
    // remaining unprotected files trimmed to <= maxBytes.
}

// SpringAndEdgeLayoutTests.cs
[Fact]
public void SpringSolver_WithNormalizedOpacityPreset_SettlesWithinFineEpsilon()
{
    var spring = new SpringSolver(SpringPresets.NormalizedOpacity);
    spring.SnapTo(0.0);
    spring.Retarget(1.0);
    // Must not settle early at 0.96 (old 0.05 epsilon would snap prematurely)
    for (int i = 0; i < 60; i++) spring.Step(1.0 / 60.0, reducedMotion: false);
    Assert.True(spring.IsSettled);
    Assert.Equal(1.0, spring.Position);
}

// LocalLlmAssetManagerTests.cs
[Fact]
public void LocalLlmAssetManager_FiltersRuntimeZipExtraction_AndPrunesUnusedCliFilesWithoutBreakingMarker()
{
    // Zip containing llama-server.exe, llama-server-impl.dll, ggml-cpu-alderlake.dll,
    // llama-connect.exe, llama-cli.exe, llama-cli-impl.dll, LICENSE.
    // Verify extraction keeps llama-server.exe, llama-server-impl.dll, ggml-cpu-alderlake.dll, LICENSE;
    // drops llama-connect.exe, llama-cli.exe, llama-cli-impl.dll.
    // Verify PruneUnusedRuntimeFiles() deletes stray CLI exes & llama-cli-impl.dll while preserving .runtime-verified.*.sha256.
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `powershell -ExecutionPolicy Bypass -File E:\Project\EdgeSense\scripts\build.ps1 test`
Expected: Compilation failure referencing `NativePixelBuffer`, `CacheMaintenanceService`, `SpringPresets`, `PruneUnusedRuntimeFiles`.

- [ ] **Step 3: Implement `NativePixelBuffer`, `CacheMaintenanceService`, `SpringSolver`/`SpringPresets`, and `LocalLlmAssetManager` + `fetch-assets.ps1` pruning**

- `NativePixelBuffer`: allocate with `NativeMemory.Alloc((nuint)byteLength)`; track active ref count initialized to `1` (`Interlocked.Increment`/`Decrement` with `_ownerDisposed` flag so `TryAcquireLease()` fails once owner disposes, and actual `NativeMemory.Free` runs exactly once when ref count hits 0; implement finalizer safety net + `GC.SuppressFinalize`).
- `CacheMaintenanceService`:
  - `RunMaintenance(long maxBytes)`: (1) in `OpenVinoCacheDir`, sort `*.blob` by `LastWriteTimeUtc` descending, keep newest 1 blob and delete older duplicates; (2) enumerate all files in `CacheDir` excluding `*.part`, `*.download`, `*.verified.sha256`, `.runtime-verified.*`, and the newest kept OpenVINO blob; if total cache bytes > `maxBytes`, delete oldest by `LastWriteTimeUtc` until `<= maxBytes`, catching `IOException`/`UnauthorizedAccessException` into `SkippedLockedFiles`.
  - `ClearAll(bool includeOpenVinoBlobs = true)`: delete all non-protected files in `CacheDir` (skipping `.part`/`.download` and locked files), prune empty subdirectories, return `CacheMaintenanceReport`.
- `SpringSolver` & `SpringPresets`: preserve default `SpringSolver(double stiffness = 280.0, double damping = 24.0)` compatibility by adding optional `double positionEpsilon = 0.05, double velocityEpsilon = 0.5`; define `SnappyOpen (380, 30, 0.08, 0.8)`, `CrispClose (460, 42, 0.08, 0.8)`, `MicroFeedback (420, 34, 0.002, 0.02)`, `NormalizedOpacity (360, 36, 0.002, 0.02)`.
- `LocalLlmAssetManager.ShouldKeepRuntimeEntry`: keep file if filename is `llama-server.exe` (case-insensitive), or `*.dll` EXCEPT `llama-cli-impl.dll`, or starts with `LICENSE` / `.runtime-verified.`; skip all other `*.exe` and `llama-cli-impl.dll`. Apply in `ExtractRuntimeZipSafely`, `PruneUnusedRuntimeFiles()`, and mirror the exact filter in `installer/payload/fetch-assets.ps1`'s `Expand-Zip` when extracting `runtime\llama`.

- [ ] **Step 4: Run test suite and verify all pass**

Run: `powershell -ExecutionPolicy Bypass -File E:\Project\EdgeSense\scripts\build.ps1 test`
Expected: PASS (all existing 133 + new tests pass, 0 warnings).

- [ ] **Step 5: Commit (anonymous author)**

Stage new/modified files (plus approved spec & plan docs on this first commit) and commit under `EdgeSense Dev <noreply@users.noreply.github.com>` with message `feat(core): add native pixel buffer, cache governance, spring presets, and llama runtime pruning`.

---

### Task 2: AI Worker Hot-Path Acceleration — OCR Width-Bucketing & SIMD CTC, Parallel Zero-Alloc BGM STFT, OpenVINO Buffer Reuse

**Files:**
- Modify: `src/EdgeSense.Core/Ocr/OcrPostProcessor.cs`
- Modify: `src/EdgeSense.AiWorker/PpOcrEngine.cs`
- Modify: `src/EdgeSense.AiWorker/MdxVocalSeparator.Stft.cs`
- Modify: `src/EdgeSense.AiWorker/MdxVocalSeparator.cs`
- Modify: `src/EdgeSense.AiWorker/BertWordPieceTokenizer.cs`
- Modify: `src/EdgeSense.AiWorker/OpenVinoEmbeddingEngine.cs`
- Test: `tests/EdgeSense.Core.Tests/OcrPostProcessorTests.cs`
- Test: `tests/EdgeSense.Core.Tests/WorkerEnginesTests.cs`

**Interfaces:**
- Consumes: `System.Numerics.Tensors.TensorPrimitives`, `System.Buffers.ArrayPool<T>`.
- Produces:
  - `OcrPostProcessor.ExtractDetBoxes(ReadOnlySpan<float> probMap, int mapWidth, int mapHeight, int origWidth, int origHeight, float binThresh = 0.3f, float boxThresh = 0.50f, float unclipRatio = 1.5f)` (existing `float[]` overload delegates to Span overload).
  - `OcrPostProcessor.DecodeCtcGreedy(ReadOnlySpan<float> logits, int timeSteps, int vocabSize, IReadOnlyList<string> charset, OcrNormalizedRect lineBounds)` (existing `float[]` overload delegates to Span overload).
  - `PpOcrEngine.BuildWidthSortedBatches(IReadOnlyList<CropSpec> crops, int maxBatchSize = 32, double maxWidthRatio = 2.0, int minSplitBatchSize = 4)` (`internal static`).
  - `MdxVocalSeparator.Fft5120(double[] real, double[] imag, double[] workRe, double[] workIm, bool inverse)` (`internal static`, existing 3-arg overload delegates).
  - `MdxVocalSeparator.RunChunkedSpectrogramPass(..., Action<ReadOnlyMemory<float>, Action<ReadOnlySpan<float>>> chunkInference)` (internal overload avoiding per-chunk 10.5 MB `.ToArray()`; existing `Func<float[], float[]>` overload preserved for tests).
  - `BertWordPieceTokenizer.EncodeInto(string text, Span<long> inputIds, Span<long> attentionMask, Span<long> tokenTypeIds)` (`internal`).

- [ ] **Step 1: Write failing tests in `OcrPostProcessorTests.cs` and `WorkerEnginesTests.cs`**

```csharp
// OcrPostProcessorTests.cs
[Fact]
public void DecodeCtcGreedy_SpanOverload_MatchesArrayOverload_ForSoftmaxAndRawLogits()
{
    // Verify identical (text, conf, chars) for both pre-normalized softmax probs and unnormalized raw logits,
    // including repeated tokens, blank tokens (0), and trailing space token (vocabSize - 1).
}

[Fact]
public void ExtractDetBoxes_SpanOverload_MatchesArrayOverload_Exactly()
{
    // Build synthetic 64x64 probMap with 3 text regions; assert identical normalized boxes.
}

// WorkerEnginesTests.cs
[Fact]
public void PpOcrEngine_BuildWidthSortedBatches_SortsAscendingAndSplitsWideOutliers()
{
    // 10 short crops (80..120px) + 2 wide crops (1800px, 2200px) ->
    // short crops stay grouped together (padW <= 128), wide crops split into separate batch
    // so short batch never pads to 2208px; all original boxes preserved 1:1.
}

[Fact]
public void MdxFft5120_ScratchOverload_AndParallelStft_PreserveRoundtripPrecision()
{
    // Verify 5-arg Fft5120 matches 3-arg bitwise; verify 8-second stereo-length ForwardStft -> InverseStft
    // roundtrip max error < 1e-12 across multiple threads.
}

[Fact]
public void BertWordPieceTokenizer_EncodeInto_MatchesEncode_AcrossRepeatedCalls()
{
    // Encode a long string, then a short string into the same reused buffers;
    // assert stale tail tokens from the long string are fully zero-padded and match Encode().
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `powershell -ExecutionPolicy Bypass -File E:\Project\EdgeSense\scripts\build.ps1 test`
Expected: Compilation failure on missing Span overloads, `BuildWidthSortedBatches`, 5-arg `Fft5120`, and `EncodeInto`.

- [ ] **Step 3: Implement OCR, BGM STFT, and OpenVINO optimizations**

- `OcrPostProcessor`:
  - `ExtractDetBoxes(ReadOnlySpan<float>, ...)`: rent `visited` (`ArrayPool<bool>.Shared`, `Array.Clear(visited, 0, totalPixels)`) and `stack` (`ArrayPool<int>.Shared`), return in `finally`.
  - `DecodeCtcGreedy(ReadOnlySpan<float>, ...)`: per timestep slice `var step = logits.Slice(offset, vocabSize)`; call `int bestIdx = TensorPrimitives.IndexOfMax(step);`; only when `bestIdx != 0 && bestIdx != prevIdx` compute confidence using `TensorPrimitives.Min(step)` and `TensorPrimitives.Sum(step)` + existing `ComputeStepProbability` logic (if already valid probability distribution in `[0, 1]` with `|sum - 1| <= 1e-2`, return `bestVal` directly without `exp` pass).
- `PpOcrEngine`:
  - `RunDetection`: rent `inputBuffer` from `ArrayPool<float>.Shared`; parallelize outer `dy` loop via `Parallel.For` when `detH >= 128`; construct `new DenseTensor<float>(inputBuffer.AsMemory(0, 3 * detPlaneSize), [1, 3, detH, detW])` (exact slice!); pass `dense.Buffer.Span` directly to `OcrPostProcessor.ExtractDetBoxes`.
  - `RunRecognitionBatches`: call `BuildWidthSortedBatches(crops)`; per batch rent `recBuffer` from `ArrayPool<float>.Shared`, clear only `0..(batchCount * sampleStride)` (mandatory because rented arrays may have dirty padding pixels!), parallelize per-crop bilinear resize with `Parallel.For` when `batchCount >= 4`, wrap exact `recBuffer.AsMemory(0, batchCount * sampleStride)` in `DenseTensor<float>`, and pass `flatLogits.Slice(bIdx * stepStride, stepStride)` directly into `OcrPostProcessor.DecodeCtcGreedy` (zero `itemLogits` copy).
- `MdxVocalSeparator.Stft.cs` & `MdxVocalSeparator.cs`:
  - Add 5-arg `Fft5120(real, imag, workRe, workIm, inverse)` using caller-supplied `workRe`/`workIm`.
  - `ForwardStft`: copy `signal` into `float[]` (or accept `ReadOnlyMemory<float>` internally) and run `Parallel.For` across `0..numFrames` with per-thread `(frameRe, frameIm, workRe, workIm)` buffers.
  - `InverseStft`: run `Parallel.For` across `0..numFrames` computing each frame's `Fft5120(..., inverse: true)` + Hann-windowed `double[FftSize]` result into a pooled flat buffer (`numFrames * FftSize`), then single-threaded deterministic overlap-add into `acc`/`winEnv`.
  - `RunChunkedSpectrogramPass`: rent `chunkInput` via `ArrayPool<float>.Shared`, pass exact `Memory<float>(chunkInput, 0, 4 * planeStride)` to `RunModelChunk`, and consume `dense.Buffer.Span` directly inside the `using var results = _session!.Run(inputs)` scope before disposing `results`.
- `BertWordPieceTokenizer` & `OpenVinoEmbeddingEngine`:
  - Implement `EncodeInto(string text, Span<long> inputIds, Span<long> attentionMask, Span<long> tokenTypeIds)` clearing all 3 spans first, then writing `[CLS]`, tokens, `[SEP]`.
  - In `OpenVinoEmbeddingEngine`, reuse instance fields `_inputIdsBuf`, `_maskBuf`, `_typeBuf` (`long[256]`) and fetch `_inIdsTensor`/`_inMaskTensor`/`_inTypeTensor`/`_outTensor` once per `_inferRequest` creation; write encoded buffers via `tensor.set_data(...)` (falling back safely to per-call `Tensor` only if the OpenVinoSharp binding rejects in-place `set_data`, which we verify immediately in Step 4/Task 6).

- [ ] **Step 4: Run test suite and verify all pass**

Run: `powershell -ExecutionPolicy Bypass -File E:\Project\EdgeSense\scripts\build.ps1 test`
Expected: PASS (0 failures, 0 warnings).

- [ ] **Step 5: Commit (anonymous author)**

Commit under `EdgeSense Dev <noreply@users.noreply.github.com>` with message `perf(worker): accelerate OCR batching/CTC, parallelize BGM STFT, and reuse embedding buffers`.

---

### Task 3: Motion Engine Overhaul & Smooth Acrylic Floating Windows (`SpringAnimator`, `QuickMenu`, `BgmCapture`, `EdgeHandle`)

**Files:**
- Modify: `src/EdgeSense.Shell/Motion/SpringAnimator.cs`
- Modify: `src/EdgeSense.Shell/Interop/NativeMethods.cs`
- Modify: `src/EdgeSense.Shell/Interop/Win32Backdrop.cs`
- Modify: `src/EdgeSense.Shell/Windows/MonitorLayoutHelper.cs`
- Modify: `src/EdgeSense.Shell/Windows/QuickMenuWindow.xaml` & `QuickMenuWindow.xaml.cs`
- Modify: `src/EdgeSense.Shell/Windows/BgmCaptureWindow.xaml` & `BgmCaptureWindow.xaml.cs`
- Modify: `src/EdgeSense.Shell/Windows/EdgeHandleWindow.xaml` & `EdgeHandleWindow.xaml.cs`

**Interfaces:**
- Consumes: `SpringPreset` / `SpringPresets` from Task 1.
- Produces:
  - `SpringAnimator.AnimateTo(string key, double fromValue, double targetValue, Action<double> onStep, SpringPreset preset, Action? onSettled = null)` (preserving existing stiffness/damping overload).
  - `Win32Backdrop.DisableDwmTransitions(Window window)` (`DWMWA_TRANSITIONS_FORCEDISABLED = 3`) and (if Step 1 confirms Acrylic compatibility) `Win32Backdrop.SetWindowLayeredAlpha(Window window, byte alpha)`.
  - `MonitorLayoutHelper.MoveWindowFast(IntPtr hwnd, int pxLeft, int pxTop)` (`SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE`).
  - Established Acrylic entrance/exit pattern (Path 1 `LWA_ALPHA` + `ContentRoot` spring, OR Path 2 `MoveWindowFast` + `ContentRoot` opacity/slide) reused verbatim by `DrawerWindow` in Task 4.

- [ ] **Step 1: Empirical 10-second verification of Win11 Build 26200 Acrylic + `LWA_ALPHA`**

Run a minimal throwaway verification under `E:\Project\temp-builds\lwa-acrylic-check` (with all NuGet/TEMP env vars pointing to `E:\Project\EdgeSense\.caches\...`), checking whether `WS_EX_LAYERED` + `SetLayeredWindowAttributes(hwnd, 0, alpha, LWA_ALPHA)` succeeds (`hr == 0`, `DwmGetWindowAttribute(DWMWA_SYSTEMBACKDROP_TYPE) == 3`, `GetLayeredWindowAttributes` returns expected alpha without `E_INVALIDARG` or backdrop reset) on a `Window` with `AllowsTransparency=False` + `DWMSBT_TRANSIENTWINDOW`. Record Path 1 vs Path 2 outcome, then delete `E:\Project\temp-builds\lwa-acrylic-check`.

- [ ] **Step 2: Upgrade `SpringAnimator` (VSync dedup + zero-allocation tick + `SpringPreset` support)**

- Track `TimeSpan _lastRenderingTime = TimeSpan.MinValue;` in `OnRendering`: read `if (e is RenderingEventArgs rea)`, skip frame if `rea.RenderingTime == _lastRenderingTime`, compute `dtSeconds` from `(rea.RenderingTime - _lastRenderingTime).TotalSeconds` when valid (`> 0` and `<= 0.1`), else fallback to `1.0 / 60.0`.
- Replace `_channels.ToArray()` and `new List<...>()` in `OnRendering` and `OnWatchdogTick` with reusable instance fields `_activeSnapshot` (`List<KeyValuePair<string, SpringChannel>>`) and `_completedScratch` (`List<(string Key, Action? OnSettled)>`) cleared after each tick.
- Add `AnimateTo(..., SpringPreset preset, Action? onSettled = null)` that updates `Solver` parameters cleanly on retarget (so mid-flight open→close smoothly switches from `SnappyOpen` to `CrispClose` without teleporting position or velocity).

- [ ] **Step 3: Add `DisableDwmTransitions`, `MoveWindowFast`, and upgrade `QuickMenuWindow`, `BgmCaptureWindow`, and `EdgeHandleWindow`**

- `NativeMethods.cs`: add `DWMWA_TRANSITIONS_FORCEDISABLED = 3` (plus `WS_EX_LAYERED = 0x00080000`, `LWA_ALPHA = 0x2`, `SetLayeredWindowAttributes` if Path 1 passed Step 1).
- `Win32Backdrop.cs`: call `DisableDwmTransitions` inside `ApplyAcrylic` for transient acrylic windows.
- `MonitorLayoutHelper.cs`: add `MoveWindowFast(IntPtr hwnd, int pxLeft, int pxTop)` calling `SetWindowPos(hwnd, IntPtr.Zero, pxLeft, pxTop, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE)` plus `ComputePhysicalTopLeft(ResolvedMonitorLayout layout, DockRect rect)` so animation ticks do zero `WindowInteropHelper` lookups or size/Z-order churn.
- `QuickMenuWindow` & `BgmCaptureWindow`:
  - Add `RenderTransform` (`TranslateTransform`) on `ContentRoot`.
  - Apply Path 1 (`LWA_ALPHA` + `ContentRoot` `TranslateTransform` with `SnappyOpen` / `CrispClose`, zero per-frame `SetWindowPos`) OR Path 2 (`MoveWindowFast` + `ContentRoot.Opacity` with `SnappyOpen` / `CrispClose`) based on Step 1 empirical result.
  - `BgmCaptureWindow.xaml(.cs)`: set all 12 waveform `Rectangle`s to fixed `Height="34"`, `RenderTransformOrigin="0.5,0.5"` with named `ScaleTransform`s (`WaveScale0..11`), and update `ScaleY = Math.Clamp(height / 34.0, 0.18, 1.0)` in `UpdateWaveformBars` (zero layout pass).
- `EdgeHandleWindow`: accept `SpringAnimator` in ctor (update `App.xaml.cs` call site), animate hover/drag glow width & fullscreen suppression width/opacity smoothly via `SpringPresets.MicroFeedback` instead of instant snaps.

- [ ] **Step 4: Build and run full tests**

Run: `powershell -ExecutionPolicy Bypass -File E:\Project\EdgeSense\scripts\build.ps1 test`
Expected: PASS (0 failures, 0 warnings).

- [ ] **Step 5: Commit (anonymous author)**

Commit under `EdgeSense Dev <noreply@users.noreply.github.com>` with message `perf(motion): deduplicate VSync springs, eliminate Acrylic layout/Z-order thrash, and GPU-transform waveform/handle`.

---

### Task 4: Drawer Virtualization, Async Thumbnail Cache, AI Streaming Throttle, Session State & Settings Cleanup

**Files:**
- Create: `src/EdgeSense.Core/Collections/BoundedLruCache.cs`
- Create: `src/EdgeSense.Core/Ai/StreamingDeltaCoalescer.cs`
- Create: `src/EdgeSense.Shell/Windows/AsyncThumbnailCache.cs`
- Create: `src/EdgeSense.Shell/Windows/DrawerSessionState.cs`
- Create: `src/EdgeSense.Shell/Windows/StreamingTextBuffer.cs`
- Modify: `src/EdgeSense.Shell/Windows/DrawerWindow.xaml`
- Modify: `src/EdgeSense.Shell/Windows/DrawerWindow.xaml.cs`
- Modify: `src/EdgeSense.Shell/Windows/DrawerWindow.AiAssistant.cs`
- Test: `tests/EdgeSense.Core.Tests/V2CoreInfraTests.cs`

**Interfaces:**
- Consumes: `SpringPresets` (Task 1), `CacheMaintenanceService` & `LocalLlmAssetManager.PruneUnusedRuntimeFiles()` (Task 1), `SpringAnimator` + `MoveWindowFast` / Acrylic open/close pattern (Task 3).
- Produces:
  - `BoundedLruCache<TKey, TValue>(int capacity, IEqualityComparer<TKey>? comparer = null)` (`TryGet`, `Set`, `Clear`, `Count`).
  - `StreamingDeltaCoalescer` (`Append(string chunk)`, `Drain()`, `HasPending`).
  - `DrawerSessionState`: holds `DrawerTab ActiveTab`, `bool HasActivePageContext`, `string SummarySourceTitle`, `string SummarySourceMeta`, `string ConversationText`, `List<AiChatMessage> AiChatHistory`.
  - `DrawerWindow` constructor accepting optional `DrawerSessionState? sessionState = null` (so Task 4 builds independently before Task 5 wires `App.xaml.cs`), exposing `public bool IsBusyForIdleRecycle { get; }` (`_isAiStreaming || _isAnyDownloadRunning || _hasUnsavedSettingsEdits`) and `public void ClearCachesForHide()`.
  - `StreamingTextBuffer(Dispatcher dispatcher, Action<string> onFlushDelta, TimeSpan? flushInterval = null)`: accumulates streamed chunks via `StreamingDeltaCoalescer` and flushes at most every ~33 ms plus synchronous `FlushNow()` at stream completion/error.

- [ ] **Step 1: Write failing unit tests in `tests/EdgeSense.Core.Tests/V2CoreInfraTests.cs`**

```csharp
[Fact]
public void BoundedLruCache_EvictsLeastRecentlyUsed_AndRefreshesRecencyOnGet()
{
    var cache = new BoundedLruCache<string, int>(capacity: 2);
    cache.Set("a", 1);
    cache.Set("b", 2);
    Assert.True(cache.TryGet("a", out var aVal) && aVal == 1); // refreshes "a"
    cache.Set("c", 3); // evicts "b"
    Assert.False(cache.TryGet("b", out _));
    Assert.True(cache.TryGet("a", out _));
    Assert.True(cache.TryGet("c", out _));
}

[Fact]
public void StreamingDeltaCoalescer_CombinesBurstChunks_AndDrainsCleanly()
{
    var coalescer = new StreamingDeltaCoalescer();
    for (int i = 0; i < 50; i++) coalescer.Append($"t{i}|");
    Assert.True(coalescer.HasPending);
    var delta = coalescer.Drain();
    Assert.False(coalescer.HasPending);
    Assert.Equal(string.Concat(Enumerable.Range(0, 50).Select(i => $"t{i}|")), delta);
    Assert.Equal(string.Empty, coalescer.Drain());
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `powershell -ExecutionPolicy Bypass -File E:\Project\EdgeSense\scripts\build.ps1 test`
Expected: Compilation failure on missing `BoundedLruCache` and `StreamingDeltaCoalescer`.

- [ ] **Step 3: Implement `AsyncThumbnailCache`, `DrawerSessionState`, `StreamingTextBuffer`, and upgrade `DrawerWindow`**

- `AsyncThumbnailCache`: wraps bounded LRU (`capacity = 64`), `TryGet(string fullPath, out BitmapImage? bmp)`, `LoadAsync(string fullPath, CancellationToken ct)` decoding `BitmapImage` (`DecodePixelWidth = 96`, `CacheOption = OnLoad`, `Freeze()`) on `Task.Run`, and `Clear()`. Each vault/clipboard reload creates a reload `CancellationTokenSource` so out-of-order callbacks from superseded searches are ignored (Review Focus #2).
- `DrawerWindow.xaml`:
  - Replace both `VaultItemsControl` and `ClipboardItemsControl` (`<ScrollViewer><StackPanel><ItemsControl>`) with transparent virtualized `<ListBox>` controls (`Background="Transparent"`, `BorderThickness="0"`, `VirtualizingStackPanel.IsVirtualizing="True"`, `VirtualizingStackPanel.VirtualizationMode="Recycling"`, `VirtualizingStackPanel.ScrollUnit="Pixel"`, `ScrollViewer.CanContentScroll="True"`, `ScrollViewer.HorizontalScrollBarVisibility="Disabled"`, custom `ItemContainerStyle` removing default blue selection highlight/focus chrome so cards look identical while virtualizing smoothly).
  - Keep `VaultEmptyText` / `ClipboardEmptyText` overlaid in the same Grid row (`Visibility` toggled when count == 0).
  - Remove `QuickTranslateCheckBox` from Settings XAML (keep `EdgeSenseConfig.SchemeBLocalQuickTranslate` property untouched for JSON backward compatibility).
- `DrawerWindow.xaml.cs`:
  - Make `VaultCardViewModel.Thumbnail` and `ClipboardCardViewModel.Thumbnail` notify via `INotifyPropertyChanged`; `BuildVaultCard` / `BuildClipboardCard` checks `AsyncThumbnailCache.TryGet` synchronously and kicks off async load only on miss (never decoding files synchronously on UI thread!).
  - Apply Task 3's smooth Acrylic entrance/exit (`SnappyOpen` / `CrispClose`, `MoveWindowFast` or `LWA_ALPHA`).
  - Track `_hasUnsavedSettingsEdits` when settings controls change (reset on `PopulateSettingsControls` and `SaveSettings`); expose `IsBusyForIdleRecycle` checking `_isAiStreaming`, active downloads (OCR/LLM/BGM/Embedding), and `_hasUnsavedSettingsEdits`.
  - Wire Settings "清理缓存" button to call `CacheMaintenanceService.ClearAll()` + `LocalLlmAssetManager.PruneUnusedRuntimeFiles()` and report total freed bytes.
- `DrawerWindow.AiAssistant.cs`:
  - Sync `_activeTab`, `_aiChatHistory`, `_hasActivePageContext`, `_currentSummarySourceTitle`, `AiSourceMetaText.Text`, and `AiConversationTextBox.Text` with injected `DrawerSessionState` so closing/recreating `DrawerWindow` rehydrates seamlessly (Review Focus #5).
  - Replace per-token `AiConversationTextBox.Text = baseText + replyBuilder; AiConversationScroll.ScrollToEnd();` with `StreamingTextBuffer` calling `AiConversationTextBox.AppendText(delta)` and auto-scrolling only when `AiConversationScroll.VerticalOffset >= AiConversationScroll.ScrollableHeight - 24.0`.

- [ ] **Step 4: Build and run tests**

Run: `powershell -ExecutionPolicy Bypass -File E:\Project\EdgeSense\scripts\build.ps1 test`
Expected: PASS (0 failures, 0 warnings).

- [ ] **Step 5: Commit (anonymous author)**

Commit under `EdgeSense Dev <noreply@users.noreply.github.com>` with message `perf(drawer): virtualize lists, async-cache thumbnails, throttle AI stream, and hoist session state`.

---

### Task 5: Zero-LOH Fast Capture, Overlay Highlight Pooling/Coalescing, Single-Instance Guard & Idle Heavy-Window Recycling

**Files:**
- Modify: `src/EdgeSense.Shell/Capture/ScreenCaptureHelper.cs`
- Modify: `src/EdgeSense.Shell/Interop/NativeMethods.cs` (GDI `CreateDIBSection`/`BitBlt`/`CreateCompatibleDC`/`DeleteObject`/`DeleteDC`/`GetDC`/`ReleaseDC` P/Invokes)
- Modify: `src/EdgeSense.Shell/Windows/ScreenshotOverlayWindow.xaml.cs`
- Modify: `src/EdgeSense.Shell/Windows/DrawerWindow.AiAssistant.cs` (dispose `CapturedFrame` deterministically once OCR + optional vision PNG finish)
- Modify: `src/EdgeSense.Shell/App.xaml.cs`
- Test: `tests/EdgeSense.Core.Tests/V2CoreInfraTests.cs` (add single-instance mutex naming / root-isolation test)

**Interfaces:**
- Consumes: `NativePixelBuffer` (Task 1), `CacheMaintenanceService` (Task 1), `DrawerSessionState` & `DrawerWindow.IsBusyForIdleRecycle` & `StreamingTextBuffer` (Task 4).
- Produces:
  - `CapturedFrame : IDisposable` holding `NativePixelBuffer PixelBuffer` (`ReadOnlyMemory<byte> BgraPixels => PixelBuffer.Memory`, `IDisposable? TryAcquirePixelLease() => PixelBuffer.TryAcquireLease()`).
  - `App` root-scoped single-instance guard + 60-second idle recycler for hidden `DrawerWindow` and `ScreenshotOverlayWindow` + 10-second delayed background `CacheMaintenanceService.RunMaintenance()`.

- [ ] **Step 1: Add unit test for single-instance root-hash Mutex name determinism & cross-root isolation**

In `EdgeSense.Core/Paths/EdgeSensePaths.cs` (or helper), expose `public string GetSingleInstanceMutexName()` returning `$"Local\\EdgeSense_SingleInstance_{sha256_8}"` normalized via `Path.GetFullPath(RootDir).TrimEnd('\\').ToUpperInvariant()`, and test in `V2CoreInfraTests.cs` that same root (different casing/trailing slash) yields identical name while two different roots yield distinct names.

- [ ] **Step 2: Run test to verify failure**

Run: `powershell -ExecutionPolicy Bypass -File E:\Project\EdgeSense\scripts\build.ps1 test`
Expected: FAIL (`GetSingleInstanceMutexName` missing).

- [ ] **Step 3: Implement fast `NativePixelBuffer`-backed `ScreenCaptureHelper`, Overlay optimizations, and `App.xaml.cs` lifecycle improvements**

- `ScreenCaptureHelper.cs`:
  - `CapturedFrame : IDisposable` takes `NativePixelBuffer PixelBuffer` instead of `byte[]`; `CreateCropBitmapSource` reads from `PixelBuffer.Memory.Span` (or pointer) cleanly; `Dispose()` disposes `PixelBuffer` idempotently.
  - `CaptureRegion`: fast path uses `GetDC(IntPtr.Zero)` + `CreateCompatibleDC` + `CreateDIBSection` (32bpp top-down `biHeight = -height`) + `BitBlt(..., SRCCOPY)` → `Buffer.MemoryCopy` directly into `NativePixelBuffer.Pointer` → `BitmapSource.Create(width, height, dpi, dpi, PixelFormats.Bgr32, null, pixelBuffer.Pointer, pixelBuffer.ByteLength, strideBytes)` (frozen!) → clean up all GDI handles in `finally`. If any Win32 GDI call fails, fall back cleanly to the existing `System.Drawing.Bitmap` path writing into `NativePixelBuffer`.
- `ScreenshotOverlayWindow.xaml.cs`:
  - Acquire `using var pixelLease = frame.TryAcquirePixelLease()` inside `RunOcrBackgroundAsync` before calling `_aiWorkerClient.RunOcrAsync(...)` so closing the overlay mid-IPC never frees native pixels under an active MMF copy (Review Focus #1).
  - Dispose `_frame` in `ResetInteractionState(clearFrame: true)` and `OnOverlayClosed`.
  - Pool `Rectangle` objects in `private readonly List<Rectangle> _highlightPool = new();`: `RenderTextHighlights` updates existing `Rectangle` bounds and sets `Visibility = Visible` for `0..spans.Count-1` and `Collapsed` for the rest (only creating & adding new `Rectangle`s when `spans.Count > _highlightPool.Count`).
  - Coalesce `OnInteractionMouseMove` updates: store `_pendingMovePos` + `_hasPendingMove`, subscribe to a single-shot `CompositionTarget.Rendering` (or process once per frame while dragging), clearing immediately on `MouseLeftButtonUp` / `ResetInteractionState`.
  - Cache `_lastDimensionBadgeText` and `_lastDimensionBadgeSize` in `UpdateRegionVisuals` so `DimensionBadge.Measure` runs only when the text length/string changes.
  - Replace per-token `AiResponseTextBox.Text = baseText + replyBuilder` in `StreamIntoAiCardAsync` with `StreamingTextBuffer` (`AppendText` + bottom-pinned scroll).
  - Expose `public bool IsBusyForIdleRecycle => IsVisible || _isAiStreaming || _isBusyAction;`.
- `DrawerWindow.AiAssistant.cs`:
  - Wrap `StartPageSummaryAsync(CapturedFrame frame)` in `using (frame)` (or `try { ... } finally { frame.Dispose(); }`) after extracting OCR + optional vision PNG so the 32 MB frame buffer is freed immediately instead of waiting for GC!
- `App.xaml.cs`:
  - Acquire root-scoped `Mutex` (`_paths.GetSingleInstanceMutexName()`) in `OnStartup` when `!options.IsSmokeTest`; if already held by another instance, exit cleanly with code `0` without registering hotkeys or tray icon; release & dispose in `CleanupRuntime()`.
  - Add `hwnd == GetWindowHandle(_bgmCaptureWindow)` to `IsOwnWindowHandle`.
  - Instantiate `DrawerSessionState _drawerSessionState = new();` and pass into `DrawerWindow`.
  - Add `_idleWindowRecycleTimer` (`DispatcherTimer`, 15-second tick, non-smoke only): track `_drawerHiddenSince` and `_overlayHiddenSince`; when a hidden window has been idle `>= 60s` and `!IsBusyForIdleRecycle`, call `ForceClose()` and null the field (and clear `DrawerWindow` thumbnail cache on hide).
  - Add 10-second delayed background `CacheMaintenanceService.RunMaintenance()` task on non-smoke startup (cancelled cleanly in `CleanupRuntime()`).

- [ ] **Step 4: Build and run full tests**

Run: `powershell -ExecutionPolicy Bypass -File E:\Project\EdgeSense\scripts\build.ps1 test`
Expected: PASS (0 failures, 0 warnings).

- [ ] **Step 5: Commit (anonymous author)**

Commit under `EdgeSense Dev <noreply@users.noreply.github.com>` with message `perf(shell): use native DIB capture, pool overlay highlights, add single-instance guard and idle window recycling`.

---

### Task 6: Build & Packaging Slimming (`app/` ≤ 130 MB, `runtime/llama/`, `data/cache/`) + Full Hardware & Installer Verification

**Files:**
- Modify: `scripts/build.ps1`
- Modify: `installer/build-installer.ps1`

**Interfaces:**
- Consumes: All code from Tasks 1–5 (`EdgeSense.Shell`, `EdgeSense.AiWorker`, `CacheMaintenanceService`, `LocalLlmAssetManager.PruneUnusedRuntimeFiles`).
- Produces: Slimmed `E:\Project\EdgeSense\app\` (≤ 130 MB), pruned local `E:\Project\EdgeSense\runtime\llama\`, maintained `E:\Project\EdgeSense\data\cache\`, verified `E:\Project\EdgeSense\.caches\dist\EdgeSense-Setup-1.1.0.exe`, and measured before/after benchmark numbers.

- [ ] **Step 1: Update `scripts/build.ps1` publish action and `installer/build-installer.ps1`**

- In `scripts/build.ps1` (`publish` branch):
  - Publish both `EdgeSense.Shell` and `EdgeSense.AiWorker` with `-c $Configuration -r win-x64 --no-self-contained -o $AppDir`.
  - In Release publish: delete `app\*.pdb`, delete any non-`win-x64` subdirectories under `app\runtimes\` if NuGet MSBuild targets still emitted them, delete `app\runtimes\win-x64\native\onnxruntime.lib`, and delete the 7 confirmed unused OpenVINO DLLs (`openvino_tensorflow_frontend.dll`, `openvino_pytorch_frontend.dll`, `openvino_paddle_frontend.dll`, `openvino_tensorflow_lite_frontend.dll`, `openvino_auto_plugin.dll`, `openvino_hetero_plugin.dll`, `openvino_auto_batch_plugin.dll`).
  - Keep `openvino.dll`, `openvino_c.dll`, `openvino_onnx_frontend.dll`, `openvino_intel_npu_plugin.dll`, `openvino_intel_gpu_plugin.dll`, `openvino_intel_cpu_plugin.dll`, `cache.json`, all `tbb*.dll`, `onnxruntime*.dll`, `e_sqlite3.dll`.
- In `installer/build-installer.ps1`: update default `-Version` to `'1.1.0'`, keep win-x64-only & no-pdb staging guard, verify staged size.

- [ ] **Step 2: Stop any running EdgeSense processes, run `build.ps1 publish`, and verify `openvino_ir_frontend.dll` empirically**

- Run `powershell -ExecutionPolicy Bypass -File E:\Project\EdgeSense\scripts\build.ps1 publish`.
- Measure `app/` size (expected `~129.56 MB`, ≤ 130 MB).
- Test whether `openvino_ir_frontend.dll` (0.43 MB) is required across NPU, Arc (`GPU.0`), and CPU (both cold and cached) via a quick harness against the published `app\EdgeSense.AiWorker.exe`; prune it in `build.ps1` ONLY if all three pass without it, otherwise keep it explicitly.

- [ ] **Step 3: Run live hardware verification & before/after benchmarks**

1. **Smoke test & memory baseline**: run `E:\Project\EdgeSense\app\EdgeSense.Shell.exe --smoke-test`; verify `SMOKE_TEST_OK`, `WorkingSetMB <= 105`, `PrivateMemoryMB <= 55`, `HotkeyConflicts=0`.
2. **OpenVINO NPU + Arc + CPU fallback + 0 MiB RTX 5060**: run embedding IPC via published `EdgeSense.AiWorker.exe` on `AutoNpuFirst`, `IntelArc140T`, and `Cpu`, checking `nvidia-smi` shows 0 MiB EdgeSense dGPU usage on NPU/Arc.
3. **PP-OCRv4 & BGM live benchmarks**: run a multi-line synthetic/screen OCR frame (Arc 140T) and 8-second stereo BGM vocal separation (Arc 140T) through published `EdgeSense.AiWorker.exe`; record warm latencies and confirm worker auto-exits cleanly.
4. **Runtime, LLM prompt-cache & Cache pruning on local root**: run `PruneUnusedRuntimeFiles()` against `E:\Project\EdgeSense\runtime\llama\` (confirm `llama-server.exe --version` and `--help` still work, confirm slot prompt-cache defaults in `b12939`, and ~15.5 MB reclaimed) and `CacheMaintenanceService.RunMaintenance()` against `E:\Project\EdgeSense\data\cache\` (confirm duplicate OpenVINO blob removed and quota respected).
5. **Installer build & silent-install smoke test**: run `powershell -ExecutionPolicy Bypass -File E:\Project\EdgeSense\installer\build-installer.ps1 -Version 1.1.0`, silently install to `E:\Project\temp-builds\edgesense-install-v11`, run installed `EdgeSense.Shell.exe --smoke-test`, verify `SMOKE_TEST_OK`, uninstall & remove temp dir.
6. **Zero-C: drive audit**: confirm `%LOCALAPPDATA%\EdgeSense` and `%APPDATA%\EdgeSense` do not exist.

- [ ] **Step 4: Run full test suite & commit (anonymous author)**

Run: `powershell -ExecutionPolicy Bypass -File E:\Project\EdgeSense\scripts\build.ps1 test`
Expected: PASS (0 failures, 0 warnings).
Commit `scripts/build.ps1` and `installer/build-installer.ps1` under `EdgeSense Dev <noreply@users.noreply.github.com>` with message `build: slim win-x64 publish output and update v1.1.0 installer staging`.

---

### Task 7: README Update, Anonymize `ab7efc8` History, Full Privacy Audit & Push to GitHub

**Files:**
- Modify: `README.md`

**Interfaces:**
- Consumes: Verified measured metrics and installer output from Task 6.
- Produces: Updated `README.md`, 100% anonymized `public-release` / `origin/main` history (zero real-name commits), pushed cleanly to `https://github.com/LERNEN814/EdgeSense`.

- [ ] **Step 1: Update `README.md`**

Update [README.md](file:///E:/Project/EdgeSense/README.md) cleanly in Chinese to include:
- Windows 安装包章节（Inno Setup `EdgeSense-Setup-1.1.0.exe` 与 `tools/fetch-assets.ps1`，参考 [installer/README.md](file:///E:/Project/EdgeSense/installer/README.md)）。
- v1.1.0 性能与空间优化亮点（动效、列表虚拟化、OCR/BGM/NPU 加速、精简运行目录与确定性截屏内存管理）。
- 准确的实测运行体积与构建命令。

- [ ] **Step 2: Commit README & anonymize `ab7efc8` on `public-release`**

- Commit `README.md` under `EdgeSense Dev <noreply@users.noreply.github.com>`.
- Rewrite `public-release` commits starting from `78eb5ae..HEAD` (via `git rebase --exec` or clean commit-tree/cherry-pick onto `78eb5ae` with `GIT_AUTHOR_*` & `GIT_COMMITTER_*` set to `EdgeSense Dev <noreply@users.noreply.github.com>`) so `ab7efc8` and every subsequent commit on `public-release` has author & committer `EdgeSense Dev <noreply@users.noreply.github.com>`.
- Verify `git log --format="%h %an <%ae> | %cn <%ce> | %s" -n 20` shows **100% `EdgeSense Dev <noreply@users.noreply.github.com>`** and zero occurrences of any personal name.

- [ ] **Step 3: Full pre-push privacy, large-file, and test gate**

- Scan all tracked files (`git ls-files`) for personal username paths, API keys/tokens, and files `> 5 MB`.
- Run `powershell -ExecutionPolicy Bypass -File E:\Project\EdgeSense\scripts\build.ps1 test` and confirm 100% PASS.
- Rebuild `scripts\build.ps1 publish` and `installer\build-installer.ps1 -Version 1.1.0` so local `app/` and `.caches\dist\EdgeSense-Setup-1.1.0.exe` include the updated `README.md`.

- [ ] **Step 4: Push anonymized `public-release` to `origin/main`**

Run: `git push --force-with-lease origin public-release:main` (needed because `ab7efc8`'s author metadata was rewritten as explicitly approved by the user).
Verify `git ls-remote origin refs/heads/main` matches local `public-release` HEAD.

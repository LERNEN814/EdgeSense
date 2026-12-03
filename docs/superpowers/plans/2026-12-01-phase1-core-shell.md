# EdgeSense Phase 1 (Core Shell, Clipboard & Smart Shelf) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Build a standalone, runnable Windows 11 native WPF desktop hub (`EdgeSense.Shell`) strictly rooted at `E:\Project\EdgeSense\` (verified by `edgesense.root` marker, fail-closed if missing) with a vertically draggable Acrylic right-edge handle driven by damped-spring physics, an editable privacy-aware clipboard manager, and a bidirectional drag-and-drop Smart Shelf with SQLite FTS5 search.

**Architecture:** Clean two-assembly split: `EdgeSense.Core` holds zero-UI, 100% unit-testable path isolation, DPAPI config persistence, SQLite WAL + FTS5 storage, spring/dock math, clipboard coordinator, and Smart Shelf vault logic; `EdgeSense.Shell` is a thin Win32 + WPF host providing DWM Acrylic windows (validated upfront by the Task 2 verification spike), `CompositionTarget.Rendering` spring animation, `AddClipboardFormatListener`, `RegisterHotKey`, and OLE drag-and-drop. All build caches (`NuGet.Config`, `.caches\`) and runtime data live strictly inside `E:\Project\EdgeSense\`.

**Tech Stack:** `.NET 10` (`net10.0-windows`), `WPF`, `Microsoft.Data.Sqlite`, `System.Security.Cryptography.ProtectedData` (DPAPI), Win32 P/Invoke (`DwmSetWindowAttribute`, `SetWindowCompositionAttribute`, `AddClipboardFormatListener`, `RegisterHotKey`, OLE `DoDragDrop`), `xUnit`.

**Spec:** [2026-12-01-edgesense-design.md](file:///E:/Project/EdgeSense/docs/superpowers/specs/2026-12-01-edgesense-design.md)

---

## Global Constraints

- Target OS & runtime: Windows 11 Pro (Build 26200), `.NET 10` (`net10.0-windows`), framework-dependent lightweight publish to `E:\Project\EdgeSense\app\`.
- Strict zero C: drive app storage & fail-closed root discovery: repository root is marked by `edgesense.root` (copied into `E:\Project\EdgeSense\` and published output). `EdgeSensePaths.DetectRootDir` walks upward looking strictly for `edgesense.root` and throws `RootDirectoryNotFoundException` if missing — NEVER falls back to `C:\`, `%APPDATA%`, or `AppContext.BaseDirectory`. All source, NuGet caches (`.caches\nuget-packages`, `nuget-http`, `nuget-plugins`, `build-temp`), compiled binaries (`app\`), models, vault, clipboard images, SQLite DB, cache, and logs MUST live under `RootDir`. Never use `SpecialFolder.ApplicationData`, `LocalApplicationData`, `MyDocuments`, or OS `Path.GetTempPath()`. (OS DPAPI & GPU driver shader caches are excluded; never overwrite process-wide `LOCALAPPDATA`/`APPDATA` on the Shell process.)
- Idle memory target: `EdgeSense.Shell.exe` resident RAM `<= 60 MB` (validated empirically in Task 2 spike and Task 8 smoke test), `0 MB` dGPU VRAM.
- Wake latency target: right-edge menu & drawer visual popup `20~50 ms`.
- Right-edge handle & focus policy: `EdgeHandleWindow` uses `Topmost = true` + `WS_EX_NOACTIVATE`, vertically draggable along right edge, hover dwell default `120 ms` (only over the handle capsule itself), `0 ms` immediate drop-zone wake when dragging external files/images/URLs. Per user ruling, if Task 2 spike confirms Win11 Acrylic turns solid under `WS_EX_NOACTIVATE`, keep `EdgeHandleWindow` non-activating and allow `QuickMenuWindow` & `DrawerWindow` to activate (take focus) when opened so real Acrylic glass renders cleanly.
- Motion & look: Windows 11 DWM Acrylic (`AllowsTransparency="False"`, `WindowStyle="None"`, `WindowChrome(GlassFrameThickness=-1)`, `DWMWA_SYSTEMBACKDROP_TYPE = DWMSBT_TRANSIENTWINDOW` / `SetWindowCompositionAttribute` fallback) + second-order damped harmonic spring physics (`CompositionTarget.Rendering`, active-only so 0% idle CPU), interruptible mid-flight, instant fade fallback when `SystemParameters.ClientAreaAnimation == false`.
- Default global hotkeys: `Win+Alt+A` (Phase 1 stub notification ready for Phase 2 AI screenshot mask), `Win+Alt+S` (toggle right-side drawer), registered with `MOD_NOREPEAT` and graceful conflict handling (no crash if occupied).
- Default AI mode in config: `Hybrid` (Scheme B), toggleable to `LocalOnly` (Scheme A).
- Clipboard rules: Win32 `AddClipboardFormatListener` (zero polling), skip Windows privacy clipboard formats (`ExcludeClipboardContentFromMonitorProcessing`, `CanIncludeInClipboardHistory == 0`), retain up to `200` unpinned items, `500 MB` image cache FIFO cap, anti-loopback suppression on edit/write-back, newline-preserving strip-formatting.
- Smart Shelf rules: images/text/URLs copied into `data\vault\`; local documents/large files stored as path references by default with right-click `LockCopyAsync` option; native OLE drag-in and drag-out (`CF_HDROP` / `CF_UNICODETEXT` / bitmap); deleting any item NEVER deletes user's original `ExternalSourcePath`.

## Review Focus

- Sibling-directory prefix bypass (`test-root-xxx-evil`) or missing `edgesense.root` fallback -> pinned in Task 1 (`EdgePathPolicyTests.AllResolvedPaths_StayStrictlyInsideRootDir_AndRejectTraversal` & `DetectRootDir_RequiresMarkerFile_AndFailsClosedWhenMissing`).
- WPF Acrylic compatibility (`AllowsTransparency="False"`, `WS_EX_NOACTIVATE` vs focus-on-open) and `.NET 10` WPF memory budget -> pinned empirically in Task 2 spike (`docs\superpowers\specs\2026-12-01-acrylic-spike-findings.md`).
- Corrupt `config.json`, non-zero offset multi-monitor bounds (`workArea.Top != 0`), and disconnected monitor fallback -> pinned in Task 3 (`ConfigStoreTests.CorruptConfig_AndOutOfBoundsValues_RecoverSafely`) & Task 4 (`SpringAndEdgeLayoutTests.ClampHandleY_UsesMonitorOriginAndStaysWithinMargin` & `ResolveTargetWorkArea_FallsBackToPrimaryWhenSavedMonitorDisconnected`).
- Rapid duplicate clipboard bursts, self-write loopback, newline preservation during strip-formatting, and `500 MB` image quota eviction -> pinned in Task 5 (`ClipboardServiceTests.SelfWriteSuppression_AndRapidDuplicates_DoNotDuplicateHistory`, `EditText_StripFormatting_PreservesNewlinesAndCleansHorizontalSpace`, `ImageQuotaEviction_DeletesOldestUnpinnedFilesOnDisk_PreservesPinned`).
- Moved/deleted external file referenced by `FileRef`, and `DeleteAsync` never deleting user's original file -> pinned in Task 6 (`VaultServiceTests.MissingExternalFile_ReportsIsMissing_AndDisablesDragOutCleanly`, `DeleteAsync_NeverDeletesOriginalExternalFile_EvenWhenLockedCopyExists`).

---

## File Structure

- `E:\Project\EdgeSense\edgesense.root` — Committed root marker file (copied to publish output parent / root).
- `E:\Project\EdgeSense\NuGet.Config` — Locks `globalPackagesFolder` and package caches to `.caches\` on `E:`.
- `E:\Project\EdgeSense\Directory.Build.props` — Shared `net10.0-windows` target, nullable/implicit usings.
- `E:\Project\EdgeSense\.gitignore` — Ignores `.caches/`, `.superpowers/`, `app/`, `data/`, `runtime/`, `bin/`, `obj/`.
- `E:\Project\EdgeSense\scripts\build.ps1` — Enforces zero-C: env vars (`NUGET_PACKAGES`, `NUGET_HTTP_CACHE_PATH`, `NUGET_PLUGINS_CACHE_PATH`, `DOTNET_CLI_HOME`, `TEMP`, `TMP`) for `build` / `test` / `publish`.
- `E:\Project\EdgeSense\EdgeSense.sln` — Solution linking `EdgeSense.Core`, `EdgeSense.Shell`, `EdgeSense.Core.Tests`.
- `src\EdgeSense.Core\Paths\EdgeSensePaths.cs` — Marker-based fail-closed `DetectRootDir`, separator-normalized containment guards, and data paths.
- `src\EdgeSense.Core\Config\EdgeSenseConfig.cs` & `ConfigStore.cs` — Settings (`Win+Alt+A` / `Win+Alt+S`), bounds clamping, atomic JSON persistence, DPAPI secret protection.
- `src\EdgeSense.Core\Storage\EdgeSenseDb.cs` — SQLite WAL connection factory & schema/FTS5 migration (`clipboard_items`, `vault_items`, `vault_fts`).
- `src\EdgeSense.Core\Motion\SpringSolver.cs` & `EdgeDockGeometry.cs` — Second-order damped spring integrator, non-zero monitor offset clamping, `ResolveTargetWorkArea`, `120 ms` hover / `0 ms` drag-wake state machine, and drawer geometry.
- `src\EdgeSense.Core\Clipboard\ClipboardModels.cs`, `ClipboardRepository.cs`, `ClipboardCoordinator.cs` — Privacy flag filter, hash dedup, self-write suppression, newline-preserving strip-formatting, pin, `200`-item & `500 MB` FIFO eviction.
- `src\EdgeSense.Core\Vault\VaultModels.cs` & `VaultService.cs` — Smart Shelf storage (entity copy vs `FileRef`), `LockCopyAsync`, missing-file detection, safe `DeleteAsync` (never touches `ExternalSourcePath`), clipboard promotion, FTS5 search, OLE `DragOutDescriptor`.
- `docs\superpowers\specs\2026-12-01-acrylic-spike-findings.md` — Empirical findings from Task 2 WPF Acrylic / `WS_EX_NOACTIVATE` / Spring / RAM verification spike.
- `src\EdgeSense.Shell\Interop\NativeMethods.cs`, `Win32Backdrop.cs`, `Win32ClipboardListener.cs`, `GlobalHotkeyManager.cs`, `OleDragDropHelper.cs` — Win32 DWM Acrylic, `WS_EX_NOACTIVATE`, clipboard listener, `Win+Alt+A`/`Win+Alt+S` hotkeys, bidirectional OLE drag-and-drop.
- `src\EdgeSense.Shell\Motion\SpringAnimator.cs` & `Theme\GlassTheme.xaml` — `CompositionTarget.Rendering` frame driver and dark/light Acrylic glass styles.
- `src\EdgeSense.Shell\Windows\EdgeHandleWindow.xaml(.cs)`, `QuickMenuWindow.xaml(.cs)`, `DrawerWindow.xaml(.cs)`, `App.xaml(.cs)` — Draggable right-edge capsule, spring quick menu, 3-tab drawer (`智能收藏` / `剪贴板` / `设置`), tray icon, single-instance mutex, fail-closed root check, and `--smoke-test`.
- `tests\EdgeSense.Core.Tests\*` — `EdgePathPolicyTests.cs`, `ConfigStoreTests.cs`, `SpringAndEdgeLayoutTests.cs`, `ClipboardServiceTests.cs`, `VaultServiceTests.cs`.

---

### Task 1: Zero-C:-Drive Repo Bootstrap & `EdgeSensePaths`

**Files:**
- Create: `edgesense.root`, `NuGet.Config`, `Directory.Build.props`, `.gitignore`, `scripts\build.ps1`, `EdgeSense.sln`
- Create: `src\EdgeSense.Core\EdgeSense.Core.csproj`, `src\EdgeSense.Core\Paths\EdgeSensePaths.cs`
- Create: `tests\EdgeSense.Core.Tests\EdgeSense.Core.Tests.csproj`, `tests\EdgeSense.Core.Tests\EdgePathPolicyTests.cs`

**Interfaces:**
- Consumes: none.
- Produces:
  - `sealed class RootDirectoryNotFoundException : InvalidOperationException`
  - `EdgeSensePaths(string rootDir)`
  - Properties: `RootDir`, `AppDir`, `DataDir`, `VaultDir`, `ClipboardDir`, `IndexDbPath`, `ModelsDir`, `CacheDir`, `LogsDir`, `ConfigPath` (all `string`)
  - `const string RootMarkerFileName = "edgesense.root"`
  - `void EnsureCreated()`
  - `string ResolveDataRelativePath(string relativePath)` (normalizes trailing `Path.DirectorySeparatorChar` before containment check; throws `InvalidOperationException` on absolute paths, `..` traversal, or sibling-prefix tricks like `..\data-evil\x`)
  - `static string DetectRootDir(string? baseDirectory = null, string? explicitRootDir = null)` (walks upward from `baseDirectory ?? AppContext.BaseDirectory` looking strictly for `edgesense.root`; throws `RootDirectoryNotFoundException` if missing — NEVER falls back to `C:\` or `AppContext.BaseDirectory`)

- [ ] **Step 1: Bootstrap root marker, NuGet isolation, solution, and test project**

Create `edgesense.root`, `NuGet.Config` (`globalPackagesFolder` -> `.caches\nuget-packages`), `Directory.Build.props` (`net10.0-windows`, `ImplicitUsings=enable`, `Nullable=enable`), `.gitignore`, `scripts\build.ps1` (accepting `build` / `test` / `publish` and exporting `NUGET_PACKAGES`, `NUGET_HTTP_CACHE_PATH`, `NUGET_PLUGINS_CACHE_PATH`, `DOTNET_CLI_HOME`, `TEMP`, `TMP` inside `<RepoRoot>\.caches\`), `EdgeSense.sln`, `EdgeSense.Core.csproj`, and `EdgeSense.Core.Tests.csproj` (`xunit`, `xunit.runner.visualstudio`, `Microsoft.NET.Test.Sdk`).

- [ ] **Step 2: Write failing tests in `tests\EdgeSense.Core.Tests\EdgePathPolicyTests.cs`**

```csharp
public sealed class EdgePathPolicyTests
{
    [Fact]
    public void AllResolvedPaths_StayStrictlyInsideRootDir_AndRejectTraversalAndSiblingBypass()
    {
        var tempRoot = Path.Combine(Path.GetFullPath("."), "test-root-" + Guid.NewGuid().ToString("N"));
        var siblingEvil = tempRoot + "-evil";
        var tempRootWithSep = Path.TrimEndingDirectorySeparator(tempRoot) + Path.DirectorySeparatorChar;
        try
        {
            var paths = new EdgeSensePaths(tempRoot);
            paths.EnsureCreated();

            Assert.StartsWith(tempRootWithSep, paths.VaultDir, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(tempRootWithSep, paths.ClipboardDir, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(tempRootWithSep, paths.IndexDbPath, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(tempRootWithSep, paths.ModelsDir, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(tempRootWithSep, paths.CacheDir, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(tempRootWithSep, paths.LogsDir, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(tempRootWithSep, paths.ConfigPath, StringComparison.OrdinalIgnoreCase);
            Assert.True(Directory.Exists(paths.VaultDir));
            Assert.True(Directory.Exists(paths.ClipboardDir));
            Assert.True(Directory.Exists(Path.GetDirectoryName(paths.IndexDbPath)!));

            Assert.Throws<InvalidOperationException>(() => paths.ResolveDataRelativePath(@"..\..\Windows\System32"));
            Assert.Throws<InvalidOperationException>(() => paths.ResolveDataRelativePath(@"..\vault-evil\leak.txt"));
            Assert.Throws<InvalidOperationException>(() => paths.ResolveDataRelativePath(@"C:\temp\evil.txt"));
            Assert.False(Directory.Exists(siblingEvil));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void DetectRootDir_RequiresMarkerFile_AndFailsClosedWhenMissing()
    {
        var tempRoot = Path.Combine(Path.GetFullPath("."), "marker-test-" + Guid.NewGuid().ToString("N"));
        var nestedApp = Path.Combine(tempRoot, "app", "sub");
        Directory.CreateDirectory(nestedApp);
        try
        {
            Assert.Throws<RootDirectoryNotFoundException>(() => EdgeSensePaths.DetectRootDir(nestedApp));

            File.WriteAllText(Path.Combine(tempRoot, EdgeSensePaths.RootMarkerFileName), "EdgeSense");
            var detected = EdgeSensePaths.DetectRootDir(nestedApp);
            Assert.Equal(Path.GetFullPath(tempRoot), detected, StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }
}
```

- [ ] **Step 3: Run tests to verify failure**

Run: `powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 test`
Expected: FAIL (`EdgeSensePaths` / `RootDirectoryNotFoundException` do not exist).

- [ ] **Step 4: Implement `EdgeSensePaths` and `RootDirectoryNotFoundException` in `src\EdgeSense.Core\Paths\EdgeSensePaths.cs`**

Use `Path.TrimEndingDirectorySeparator(Path.GetFullPath(...)) + Path.DirectorySeparatorChar` for all containment checks in `ResolveDataRelativePath`, implement marker-based `DetectRootDir` throwing `RootDirectoryNotFoundException` if `edgesense.root` is absent, and never reference `SpecialFolder` or `Path.GetTempPath()`.

- [ ] **Step 5: Run tests to verify pass and verify NuGet isolation**

Run: `powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 test`
Expected: PASS (2/2) and NuGet packages materialized under `E:\Project\EdgeSense\.caches\nuget-packages\`.

- [ ] **Step 6: Commit**

```powershell
git add edgesense.root NuGet.Config Directory.Build.props .gitignore scripts/build.ps1 EdgeSense.sln src/EdgeSense.Core tests/EdgeSense.Core.Tests
git commit -m "chore: bootstrap zero-C-drive solution and fail-closed EdgeSensePaths"
```

---

### Task 2: WPF Acrylic + `WS_EX_NOACTIVATE` + Spring + Memory Verification Spike

**Files:**
- Create: `docs\superpowers\specs\2026-12-01-acrylic-spike-findings.md`
- Create (temporary spike inside `src\EdgeSense.Spike` or reusable interop helpers if verified clean): temporary `.csproj` + `App.xaml.cs` + `MainWindow.xaml.cs` used strictly to empirically measure Acrylic, `WS_EX_NOACTIVATE`, spring CPU, and `.NET 10` WPF RAM, then remove throwaway spike project before committing findings doc (or keep zero dead spike code in final solution).

**Interfaces:**
- Consumes: `EdgeSensePaths`
- Produces: Empirical verification report at `docs\superpowers\specs\2026-12-01-acrylic-spike-findings.md` answering:
  1. Exact WPF window configuration (`AllowsTransparency="False"`, `WindowStyle="None"`, `WindowChrome`, `DWMWA_SYSTEMBACKDROP_TYPE = 3` vs `SetWindowCompositionAttribute`) that renders genuine translucent Acrylic on Windows 11 Build 26200.
  2. Empirical test of `WS_EX_NOACTIVATE` on Acrylic: whether non-activated Acrylic turns solid/opaque vs translucent, confirming the focus policy for `EdgeHandleWindow` (always `WS_EX_NOACTIVATE`) vs `QuickMenuWindow` / `DrawerWindow` (allow focus-on-open if needed for true Acrylic).
  3. Measured `CompositionTarget.Rendering` damped-spring CPU usage (idle = 0%, active animation smooth).
  4. Measured `WorkingSet64` and `PrivateMemorySize64` (MB) of a `.NET 10` WPF window on this machine (verifying whether `<= 60 MB` holds or documenting exact baseline).

- [ ] **Step 1: Build and run a minimal WPF spike app via `.\scripts\build.ps1`**

Create a throwaway WPF spike project under `E:\Project\EdgeSense\.caches\spike\` (not committed to `src/`, zero C: writes), testing:
1. Window A (`AllowsTransparency="False"`, `WindowStyle="None"`, `WindowChrome(GlassFrameThickness=-1)`, `DwmSetWindowAttribute(DWMWA_SYSTEMBACKDROP_TYPE = 3)` + `DWMWA_USE_IMMERSIVE_DARK_MODE = 1`) **without** `WS_EX_NOACTIVATE`.
2. Window B (same DWM Acrylic setup **with** `WS_EX_NOACTIVATE`) and `SetWindowCompositionAttribute` (`ACCENT_ENABLE_ACRYLICBLURBEHIND`) comparison.
3. Active-only `CompositionTarget.Rendering` spring slide-out animation + idle 2-second CPU sample + `Process.GetCurrentProcess().WorkingSet64` and `PrivateMemorySize64` printout.

- [ ] **Step 2: Record empirical findings and clean up throwaway spike**

Document exact observed `DwmSetWindowAttribute` HRESULTs, whether `WS_EX_NOACTIVATE` degrades Acrylic to solid on Build 26200, the exact chosen recipe for Task 7 & Task 8, measured idle CPU, and measured RAM (MB) in `docs\superpowers\specs\2026-12-01-acrylic-spike-findings.md`. Delete temporary spike files from `.caches\spike\`.

- [ ] **Step 3: Commit**

```powershell
git add docs/superpowers/specs/2026-12-01-acrylic-spike-findings.md
git commit -m "docs: record WPF Acrylic, WS_EX_NOACTIVATE, spring, and RAM spike findings"
```

---

### Task 3: `EdgeSenseConfig`, `ConfigStore` (DPAPI) & `EdgeSenseDb` (SQLite WAL + FTS5)

**Files:**
- Create: `src\EdgeSense.Core\Config\EdgeSenseConfig.cs`
- Create: `src\EdgeSense.Core\Config\ConfigStore.cs`
- Create: `src\EdgeSense.Core\Storage\EdgeSenseDb.cs`
- Test: `tests\EdgeSense.Core.Tests\ConfigStoreTests.cs`

**Interfaces:**
- Consumes: `EdgeSensePaths`
- Produces:
  - `enum AiMode { Hybrid, LocalOnly }`
  - `enum VisualSearchEngine { GoogleLens, BingVisual, BaiduShitu }`
  - `enum BgmFallbackProvider { None, AcrCloud, AudD }`
  - `sealed class EdgeSenseConfig` (`AiMode`, `HandleYRatio`, `TargetMonitorDevice`, `HoverDwellMs`, `HideHandleInFullscreen`, `ScreenshotHotkey` = `"Win+Alt+A"`, `DrawerHotkey` = `"Win+Alt+S"`, `MaxUnpinnedClipboardItems` = `200`, `MaxClipboardImageBytes` = `500L * 1024 * 1024`, `AiWorkerIdleTimeoutSeconds` = `90`, `EncryptedCloudApiKey`, `CloudBaseUrl`, `CloudModel`, `CloudVisionEnabled`, `ImageSearchEngine`, `EncryptedImageHostApiKey`, `BgmFallbackProvider`, `EncryptedBgmApiKey`, `LocalGgufPath`, `SchemeBLocalQuickTranslate`)
  - `ConfigStore(EdgeSensePaths paths)` with `EdgeSenseConfig Load()`, `void Save(EdgeSenseConfig config)`, `string ProtectSecret(string plainText)`, `string UnprotectSecret(string protectedBase64)`
  - `EdgeSenseDb(EdgeSensePaths paths)` with `void Initialize()`, `SqliteConnection CreateConnection()`

- [ ] **Step 1: Add `Microsoft.Data.Sqlite` and `System.Security.Cryptography.ProtectedData` to `EdgeSense.Core.csproj`**

- [ ] **Step 2: Write failing tests in `tests\EdgeSense.Core.Tests\ConfigStoreTests.cs`**

```csharp
[Fact]
public void Defaults_MatchSpec_AndSecretsUseDpapiWithoutPlaintextOnDisk()
{
    var root = CreateTempRoot();
    var paths = new EdgeSensePaths(root);
    var store = new ConfigStore(paths);

    var cfg = store.Load();
    Assert.Equal(AiMode.Hybrid, cfg.AiMode);
    Assert.Equal(120, cfg.HoverDwellMs);
    Assert.Equal(200, cfg.MaxUnpinnedClipboardItems);
    Assert.Equal(500L * 1024 * 1024, cfg.MaxClipboardImageBytes);
    Assert.Equal(90, cfg.AiWorkerIdleTimeoutSeconds);
    Assert.Equal("Win+Alt+A", cfg.ScreenshotHotkey);
    Assert.Equal("Win+Alt+S", cfg.DrawerHotkey);

    cfg.EncryptedCloudApiKey = store.ProtectSecret("sk-test-secret-12345");
    store.Save(cfg);

    var rawJson = File.ReadAllText(paths.ConfigPath);
    Assert.DoesNotContain("sk-test-secret-12345", rawJson);
    Assert.Equal("sk-test-secret-12345", store.UnprotectSecret(store.Load().EncryptedCloudApiKey));
}

[Fact]
public void CorruptConfig_AndOutOfBoundsValues_RecoverSafely()
{
    var root = CreateTempRoot();
    var paths = new EdgeSensePaths(root);
    paths.EnsureCreated();
    File.WriteAllText(paths.ConfigPath, "{ invalid json !!!");

    var store = new ConfigStore(paths);
    var recovered = store.Load();
    Assert.Equal(AiMode.Hybrid, recovered.AiMode);

    recovered.HandleYRatio = 1.9;
    recovered.HoverDwellMs = -50;
    recovered.MaxUnpinnedClipboardItems = 0;
    store.Save(recovered);

    var clamped = store.Load();
    Assert.InRange(clamped.HandleYRatio, 0.05, 0.95);
    Assert.InRange(clamped.HoverDwellMs, 0, 500);
    Assert.True(clamped.MaxUnpinnedClipboardItems >= 20);
}

[Fact]
public void EdgeSenseDb_InitializesWalMode_AndFts5Table()
{
    var root = CreateTempRoot();
    var paths = new EdgeSensePaths(root);
    var db = new EdgeSenseDb(paths);
    db.Initialize();

    using var conn = db.CreateConnection();
    conn.Open();
    using var modeCmd = conn.CreateCommand();
    modeCmd.CommandText = "PRAGMA journal_mode;";
    Assert.Equal("wal", modeCmd.ExecuteScalar()?.ToString()?.ToLowerInvariant());

    using var ftsCmd = conn.CreateCommand();
    ftsCmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name='vault_fts';";
    Assert.Equal("vault_fts", ftsCmd.ExecuteScalar()?.ToString());
}
```

- [ ] **Step 3: Run tests to verify failure**

Run: `powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 test`
Expected: FAIL.

- [ ] **Step 4: Implement `EdgeSenseConfig`, `ConfigStore`, and `EdgeSenseDb`**

Implement `Clamp()`, atomic JSON save inside `paths.DataDir`, DPAPI `CurrentUser` secret protection, corrupt-file backup + recovery, and SQLite WAL + `clipboard_items` + `vault_items` + `vault_fts` schema.

- [ ] **Step 5: Run tests to verify pass and commit**

Run: `powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 test`
Expected: PASS.

```powershell
git add src/EdgeSense.Core tests/EdgeSense.Core.Tests
git commit -m "feat: add DPAPI ConfigStore (Win+Alt hotkeys) and SQLite WAL+FTS5 storage"
```

---

### Task 4: `SpringSolver` & `EdgeDockGeometry` (Physics + Multi-Monitor & Anti-Accidental-Touch)

**Files:**
- Create: `src\EdgeSense.Core\Motion\SpringSolver.cs`
- Create: `src\EdgeSense.Core\Motion\EdgeDockGeometry.cs`
- Test: `tests\EdgeSense.Core.Tests\SpringAndEdgeLayoutTests.cs`

**Interfaces:**
- Consumes: none.
- Produces:
  - `sealed class SpringSolver(double stiffness = 280.0, double damping = 24.0)` with `double Position`, `double Velocity`, `double Target`, `bool IsSettled`, `void SnapTo(double value)`, `void Retarget(double newTarget)`, `double Step(double dtSeconds, bool reducedMotion)`
  - `readonly record struct DockRect(double Left, double Top, double Width, double Height)`
  - `sealed record MonitorInfo(string DeviceName, DockRect WorkArea, bool IsPrimary)`
  - `static class EdgeDockGeometry` with:
    - `double ClampYRatio(double ratio)`
    - `DockRect ComputeHandleRect(DockRect workArea, double yRatio, double width = 8, double height = 84)`
    - `DockRect ComputeDrawerRect(DockRect workArea, double drawerWidth = 380, double margin = 12)`
    - `MonitorInfo ResolveTargetWorkArea(IReadOnlyList<MonitorInfo> monitors, string? savedDeviceName)`
    - `bool ShouldOpenFromHover(bool cursorInsideHandleBounds, double hoverElapsedMs, int dwellMs, bool isDraggingExternalData)`

- [ ] **Step 1: Write failing tests in `tests\EdgeSense.Core.Tests\SpringAndEdgeLayoutTests.cs`**

```csharp
[Fact]
public void SpringSolver_ConvergesSmoothly_AndRetargetsMidFlightWithoutTeleport()
{
    var spring = new SpringSolver(stiffness: 260, damping: 22);
    spring.SnapTo(0);
    spring.Retarget(100);

    for (int i = 0; i < 10; i++) spring.Step(1.0 / 60.0, reducedMotion: false);
    var midPos = spring.Position;
    Assert.True(spring.Velocity > 0);
    Assert.InRange(midPos, 10, 100);

    spring.Retarget(0);
    spring.Step(1.0 / 60.0, reducedMotion: false);
    Assert.True(Math.Abs(spring.Position - midPos) < 25.0);

    for (int i = 0; i < 180; i++) spring.Step(1.0 / 60.0, reducedMotion: false);
    Assert.True(spring.IsSettled);
    Assert.InRange(spring.Position, -0.1, 0.1);
}

[Fact]
public void ReducedMotion_SnapsImmediately()
{
    var spring = new SpringSolver();
    spring.SnapTo(0);
    spring.Retarget(120);
    spring.Step(0.016, reducedMotion: true);
    Assert.Equal(120, spring.Position);
    Assert.True(spring.IsSettled);
}

[Fact]
public void ClampHandleY_UsesMonitorOriginAndStaysWithinMargin()
{
    var workArea = new DockRect(Left: 1920, Top: -200, Width: 1920, Height: 1032);
    var topClamped = EdgeDockGeometry.ComputeHandleRect(workArea, -0.5);
    var bottomClamped = EdgeDockGeometry.ComputeHandleRect(workArea, 1.8);

    Assert.True(topClamped.Top >= workArea.Top + 16);
    Assert.True(bottomClamped.Top + bottomClamped.Height <= workArea.Top + workArea.Height - 16);
    Assert.Equal(workArea.Left + workArea.Width - topClamped.Width, topClamped.Left);
}

[Fact]
public void ResolveTargetWorkArea_FallsBackToPrimaryWhenSavedMonitorDisconnected()
{
    var primary = new MonitorInfo(@"\\.\DISPLAY1", new DockRect(0, 0, 2560, 1552), IsPrimary: true);
    var secondary = new MonitorInfo(@"\\.\DISPLAY2", new DockRect(2560, 0, 1920, 1032), IsPrimary: false);

    Assert.Equal(secondary, EdgeDockGeometry.ResolveTargetWorkArea(new[] { primary, secondary }, @"\\.\DISPLAY2"));
    Assert.Equal(primary, EdgeDockGeometry.ResolveTargetWorkArea(new[] { primary, secondary }, @"\\.\DISPLAY9_DISCONNECTED"));
    Assert.Equal(primary, EdgeDockGeometry.ResolveTargetWorkArea(new[] { primary }, null));
}

[Fact]
public void HoverDwell_Requires120MsInsideHandle_ButDragOverOpensAtZeroMs()
{
    Assert.False(EdgeDockGeometry.ShouldOpenFromHover(false, 500, 120, false));
    Assert.False(EdgeDockGeometry.ShouldOpenFromHover(true, 119, 120, false));
    Assert.True(EdgeDockGeometry.ShouldOpenFromHover(true, 120, 120, false));
    Assert.True(EdgeDockGeometry.ShouldOpenFromHover(true, 0, 120, isDraggingExternalData: true));
}
```

- [ ] **Step 2: Run tests to verify failure**

Run: `powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 test`
Expected: FAIL.

- [ ] **Step 3: Implement `SpringSolver` and `EdgeDockGeometry`**

Implement sub-stepped semi-implicit Euler spring integration (`dt <= 0.008`), origin-relative `ComputeHandleRect` / `ComputeDrawerRect` (`workArea.Top + ...`, `workArea.Left + ...`), `ResolveTargetWorkArea` falling back to primary (or first) monitor if disconnected, and `ShouldOpenFromHover`.

- [ ] **Step 4: Run tests to verify pass and commit**

Run: `powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 test`
Expected: PASS.

```powershell
git add src/EdgeSense.Core/Motion tests/EdgeSense.Core.Tests/SpringAndEdgeLayoutTests.cs
git commit -m "feat: add SpringSolver and multi-monitor-safe EdgeDockGeometry"
```

---

### Task 5: `ClipboardRepository` & `ClipboardCoordinator` (Editable Win+V Core)

**Files:**
- Create: `src\EdgeSense.Core\Clipboard\ClipboardModels.cs`
- Create: `src\EdgeSense.Core\Clipboard\ClipboardRepository.cs`
- Create: `src\EdgeSense.Core\Clipboard\ClipboardCoordinator.cs`
- Test: `tests\EdgeSense.Core.Tests\ClipboardServiceTests.cs`

**Interfaces:**
- Consumes: `EdgeSensePaths`, `EdgeSenseDb`, `EdgeSenseConfig`
- Produces:
  - `enum ClipboardKind { Text, Image, FileList }`
  - `sealed record ClipboardPrivacyFlags(bool ExcludeFromMonitoring, bool CanIncludeInHistory)`
  - `sealed record ClipboardPayload(ClipboardKind Kind, string? Text, byte[]? PngBytes, IReadOnlyList<string>? FilePaths, ClipboardPrivacyFlags Privacy)`
  - `sealed record ClipboardEntry(long Id, ClipboardKind Kind, string ContentPreview, string? TextContent, string? ImageRelativePath, long ImageSizeBytes, IReadOnlyList<string> FilePaths, bool IsPinned, string ContentHash, DateTimeOffset CreatedAtUtc, DateTimeOffset UpdatedAtUtc)`
  - `ClipboardRepository(EdgeSenseDb db)`
  - `ClipboardCoordinator(EdgeSensePaths paths, ClipboardRepository repo, Func<int> maxUnpinnedItems, Func<long> maxImageBytes)` with:
    - `Task<ClipboardEntry?> HandleIncomingAsync(ClipboardPayload payload, CancellationToken ct = default)`
    - `void BeginSelfWriteSuppression(string contentHash, TimeSpan? window = null)`
    - `Task<ClipboardEntry?> EditTextAsync(long id, string newText, bool stripFormatting = false, CancellationToken ct = default)` (when `stripFormatting == true`: normalizes `\r\n`/`\r` -> `\n`, trims horizontal spaces/tabs per line, collapses repeated horizontal spaces/tabs within lines, collapses 3+ newlines to `\n\n`, **preserving line breaks**)
    - `Task SetPinnedAsync(long id, bool pinned, CancellationToken ct = default)`
    - `Task DeleteAsync(long id, CancellationToken ct = default)`
    - `Task<IReadOnlyList<ClipboardEntry>> ListAsync(string? query = null, CancellationToken ct = default)`

- [ ] **Step 1: Write failing tests in `tests\EdgeSense.Core.Tests\ClipboardServiceTests.cs`**

```csharp
[Fact]
public async Task PrivacyMarkedClipboard_IsIgnored()
{
    var (coord, _, _) = CreateHarness();
    Assert.Null(await coord.HandleIncomingAsync(new ClipboardPayload(
        ClipboardKind.Text, "secret-pw", null, null,
        new ClipboardPrivacyFlags(ExcludeFromMonitoring: true, CanIncludeInHistory: true))));
    Assert.Null(await coord.HandleIncomingAsync(new ClipboardPayload(
        ClipboardKind.Text, "secret-pw-2", null, null,
        new ClipboardPrivacyFlags(ExcludeFromMonitoring: false, CanIncludeInHistory: false))));
    Assert.Empty(await coord.ListAsync());
}

[Fact]
public async Task SelfWriteSuppression_AndRapidDuplicates_DoNotDuplicateHistory()
{
    var (coord, _, _) = CreateHarness();
    var first = await coord.HandleIncomingAsync(TextPayload("hello world"));
    Assert.NotNull(first);
    Assert.Null(await coord.HandleIncomingAsync(TextPayload("hello world")));

    var edited = await coord.EditTextAsync(first!.Id, "hello   edited\r\n  world ", stripFormatting: false);
    Assert.Equal("hello   edited\r\n  world ", edited!.TextContent);
    coord.BeginSelfWriteSuppression(edited.ContentHash, TimeSpan.FromSeconds(2));
    Assert.Null(await coord.HandleIncomingAsync(TextPayload("hello   edited\r\n  world ")));
    Assert.Single(await coord.ListAsync());
}

[Fact]
public async Task EditText_StripFormatting_PreservesNewlinesAndCleansHorizontalSpace()
{
    var (coord, _, _) = CreateHarness();
    var first = await coord.HandleIncomingAsync(TextPayload("raw"));
    var cleaned = await coord.EditTextAsync(
        first!.Id,
        "  hello\t\t edited \r\n  second   line\r\n\r\n\r\n  third\tline  ",
        stripFormatting: true);

    Assert.Equal("hello edited\nsecond line\n\nthird line", cleaned!.TextContent);
}

[Fact]
public async Task UnpinnedCountCap_EvictsOldestUnpinned_PreservesPinned()
{
    var (coord, _, _) = CreateHarness(maxUnpinnedItems: 3);
    var pinned = await coord.HandleIncomingAsync(TextPayload("keep-me"));
    await coord.SetPinnedAsync(pinned!.Id, true);

    await coord.HandleIncomingAsync(TextPayload("u1"));
    await coord.HandleIncomingAsync(TextPayload("u2"));
    await coord.HandleIncomingAsync(TextPayload("u3"));
    await coord.HandleIncomingAsync(TextPayload("u4"));

    var items = await coord.ListAsync();
    Assert.Equal(4, items.Count);
    Assert.Contains(items, x => x.TextContent == "keep-me" && x.IsPinned);
    Assert.DoesNotContain(items, x => x.TextContent == "u1");
}

[Fact]
public async Task ImageQuotaEviction_DeletesOldestUnpinnedFilesOnDisk_PreservesPinned()
{
    var (coord, paths, _) = CreateHarness(maxImageBytes: 250);
    var pImg = await coord.HandleIncomingAsync(ImagePayload(150));
    await coord.SetPinnedAsync(pImg!.Id, true);

    var u1 = await coord.HandleIncomingAsync(ImagePayload(120, seed: 1));
    var u2 = await coord.HandleIncomingAsync(ImagePayload(160, seed: 2));

    Assert.False(File.Exists(paths.ResolveDataRelativePath(u1!.ImageRelativePath!)));
    Assert.True(File.Exists(paths.ResolveDataRelativePath(pImg.ImageRelativePath!)));
    Assert.True(File.Exists(paths.ResolveDataRelativePath(u2!.ImageRelativePath!)));
}
```

- [ ] **Step 2: Run tests to verify failure**

Run: `powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 test`
Expected: FAIL.

- [ ] **Step 3: Implement `ClipboardModels`, `ClipboardRepository`, and `ClipboardCoordinator`**

- [ ] **Step 4: Run tests to verify pass and commit**

Run: `powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 test`
Expected: PASS.

```powershell
git add src/EdgeSense.Core/Clipboard tests/EdgeSense.Core.Tests/ClipboardServiceTests.cs
git commit -m "feat: add privacy-aware editable clipboard repository and coordinator"
```

---

### Task 6: `VaultService` (Smart Shelf Storage, Delete Safety & FTS5 Search)

**Files:**
- Create: `src\EdgeSense.Core\Vault\VaultModels.cs`
- Create: `src\EdgeSense.Core\Vault\VaultService.cs`
- Test: `tests\EdgeSense.Core.Tests\VaultServiceTests.cs`

**Interfaces:**
- Consumes: `EdgeSensePaths`, `EdgeSenseDb`, `ClipboardEntry`
- Produces:
  - `enum VaultItemKind { Image, FileRef, Url, Text }`
  - `sealed record VaultItem(long Id, VaultItemKind Kind, string Title, string? TextContent, string? StoredRelativePath, string? ExternalSourcePath, string? Url, string? Sha256Prefix, long ByteSize, string Tags, bool IsLockedCopy, bool IsMissing, DateTimeOffset CreatedAtUtc)`
  - `sealed record DragOutDescriptor(VaultItemKind Kind, string? FilePath, string? TextOrUrl)`
  - `VaultService(EdgeSensePaths paths, EdgeSenseDb db)` with:
    - `Task<VaultItem> AddImageAsync(byte[] pngBytes, string title, string tags = "", CancellationToken ct = default)`
    - `Task<VaultItem> AddFileReferenceAsync(string sourcePath, bool copyToVault = false, string tags = "", CancellationToken ct = default)`
    - `Task<VaultItem> AddUrlAsync(string url, string? title = null, string tags = "", CancellationToken ct = default)`
    - `Task<VaultItem> AddTextAsync(string text, string? title = null, string tags = "", CancellationToken ct = default)`
    - `Task<VaultItem> PromoteFromClipboardAsync(ClipboardEntry entry, CancellationToken ct = default)`
    - `Task<VaultItem> LockCopyAsync(long itemId, CancellationToken ct = default)`
    - `Task<IReadOnlyList<VaultItem>> SearchAsync(string? query = null, CancellationToken ct = default)`
    - `DragOutDescriptor? PrepareDragOut(VaultItem item)`
    - `Task DeleteAsync(long itemId, CancellationToken ct = default)` (deletes DB row + `vault_fts` entry + ONLY internal file at `StoredRelativePath` inside `paths.VaultDir`; NEVER touches `ExternalSourcePath`)

- [ ] **Step 1: Write failing tests in `tests\EdgeSense.Core.Tests\VaultServiceTests.cs`**

```csharp
[Fact]
public async Task ImagesAndTextCopyIntoVault_WhileDocumentsStorePathReferenceUntilLocked()
{
    var (vault, paths, root) = CreateHarness();
    var docPath = Path.Combine(root, "external-paper.pdf");
    await File.WriteAllTextAsync(docPath, "dummy-pdf-bytes");

    var img = await vault.AddImageAsync(new byte[] { 1, 2, 3, 4 }, "screenshot.png", "invoice");
    Assert.NotNull(img.StoredRelativePath);
    Assert.True(File.Exists(paths.ResolveDataRelativePath(img.StoredRelativePath!)));

    var fileRef = await vault.AddFileReferenceAsync(docPath, copyToVault: false, tags: "research");
    Assert.False(fileRef.IsLockedCopy);
    Assert.Null(fileRef.StoredRelativePath);
    Assert.Equal(docPath, fileRef.ExternalSourcePath);

    var locked = await vault.LockCopyAsync(fileRef.Id);
    Assert.True(locked.IsLockedCopy);
    Assert.NotNull(locked.StoredRelativePath);
    Assert.True(File.Exists(paths.ResolveDataRelativePath(locked.StoredRelativePath!)));
}

[Fact]
public async Task MissingExternalFile_ReportsIsMissing_AndDisablesDragOutCleanly()
{
    var (vault, _, root) = CreateHarness();
    var docPath = Path.Combine(root, "temp-report.docx");
    await File.WriteAllTextAsync(docPath, "report");

    await vault.AddFileReferenceAsync(docPath);
    File.Delete(docPath);

    var loaded = Assert.Single(await vault.SearchAsync());
    Assert.True(loaded.IsMissing);
    Assert.Null(vault.PrepareDragOut(loaded));
}

[Fact]
public async Task DeleteAsync_NeverDeletesOriginalExternalFile_EvenWhenLockedCopyExists()
{
    var (vault, paths, root) = CreateHarness();
    var refOnlyPath = Path.Combine(root, "user-original-ref.txt");
    var lockedSrcPath = Path.Combine(root, "user-original-locked.txt");
    await File.WriteAllTextAsync(refOnlyPath, "keep me 1");
    await File.WriteAllTextAsync(lockedSrcPath, "keep me 2");

    var refItem = await vault.AddFileReferenceAsync(refOnlyPath, copyToVault: false);
    await vault.DeleteAsync(refItem.Id);
    Assert.True(File.Exists(refOnlyPath));

    var lockedItem = await vault.AddFileReferenceAsync(lockedSrcPath, copyToVault: true);
    var internalCopyPath = paths.ResolveDataRelativePath(lockedItem.StoredRelativePath!);
    Assert.True(File.Exists(internalCopyPath));

    await vault.DeleteAsync(lockedItem.Id);
    Assert.False(File.Exists(internalCopyPath));
    Assert.True(File.Exists(lockedSrcPath));
}

[Fact]
public async Task Fts5Search_AndPromoteFromClipboard_WorkTogether()
{
    var (vault, _, _) = CreateHarness();
    await vault.AddTextAsync("Quarterly reimbursement receipt from cloud vendor", "Cloud Receipt", "finance");
    await vault.AddUrlAsync("https://example.com/rl-paper", "Reinforcement Learning Notes", "ai");

    var clipEntry = new ClipboardEntry(
        Id: 42, ClipboardKind.Text, "API Gateway Notes", "API Gateway Rate Limit Specs",
        ImageRelativePath: null, ImageSizeBytes: 0, FilePaths: Array.Empty<string>(),
        IsPinned: false, ContentHash: "abc123", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
    var promoted = await vault.PromoteFromClipboardAsync(clipEntry);
    Assert.Equal(VaultItemKind.Text, promoted.Kind);

    var hits = await vault.SearchAsync("reimbursement");
    Assert.Single(hits);
    Assert.Equal("Cloud Receipt", hits[0].Title);
    Assert.Single(await vault.SearchAsync("Gateway"));
}
```

- [ ] **Step 2: Run tests to verify failure**

Run: `powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 test`
Expected: FAIL.

- [ ] **Step 3: Implement `VaultModels` and `VaultService`**

- [ ] **Step 4: Run tests to verify pass and commit**

Run: `powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 test`
Expected: PASS.

```powershell
git add src/EdgeSense.Core/Vault tests/EdgeSense.Core.Tests/VaultServiceTests.cs
git commit -m "feat: add Smart Shelf VaultService with FTS5 search and delete-safety"
```

---

### Task 7: `EdgeSense.Shell` WPF Host, Win32 Interop, Acrylic Handle & Spring Quick Menu

**Files:**
- Create: `src\EdgeSense.Shell\EdgeSense.Shell.csproj` (`UseWPF=true`, `UseWindowsForms=true` only for `NotifyIcon`/`Screen`, `<ApplicationManifest>app.manifest</ApplicationManifest>` with `PerMonitorV2`)
- Create: `src\EdgeSense.Shell\app.manifest`
- Create: `src\EdgeSense.Shell\Interop\NativeMethods.cs`
- Create: `src\EdgeSense.Shell\Interop\Win32Backdrop.cs` (using exact Acrylic/focus rules verified in Task 2 spike)
- Create: `src\EdgeSense.Shell\Interop\Win32ClipboardListener.cs`
- Create: `src\EdgeSense.Shell\Interop\GlobalHotkeyManager.cs`
- Create: `src\EdgeSense.Shell\Interop\OleDragDropHelper.cs`
- Create: `src\EdgeSense.Shell\Motion\SpringAnimator.cs`
- Create: `src\EdgeSense.Shell\Theme\GlassTheme.xaml`
- Create: `src\EdgeSense.Shell\Windows\EdgeHandleWindow.xaml(.cs)`
- Create: `src\EdgeSense.Shell\Windows\QuickMenuWindow.xaml(.cs)`
- Create: `src\EdgeSense.Shell\App.xaml(.cs)`

**Interfaces:**
- Consumes: `EdgeSensePaths`, `RootDirectoryNotFoundException`, `ConfigStore`, `EdgeSenseConfig`, `EdgeSenseDb`, `SpringSolver`, `EdgeDockGeometry`, `ClipboardCoordinator`, `VaultService`
- Produces:
  - `Win32Backdrop.ApplyAcrylic(Window window, bool darkTheme)` (following Task 2 spike findings)
  - `Win32ClipboardListener` (`event EventHandler<ClipboardPayload>? ClipboardCaptured`, checks `ExcludeClipboardContentFromMonitorProcessing` & `CanIncludeInClipboardHistory`, `WriteTextWithSuppressionAsync(...)`, `WriteImageWithSuppressionAsync(...)`)
  - `GlobalHotkeyManager` (`RegisterHotkeys(IntPtr hwnd, string screenshotHotkey, string drawerHotkey)` using `MOD_NOREPEAT`, returning conflict list without crashing)
  - `OleDragDropHelper` (`ExtractDroppedItemsAsync(...)`, `BeginDragOut(DependencyObject source, DragOutDescriptor descriptor)`)
  - `SpringAnimator` (attaches to `CompositionTarget.Rendering` only while springs are unsettled)
  - `EdgeHandleWindow` (right-edge `WS_EX_NOACTIVATE` capsule, vertical drag persisting `HandleYRatio`, `120 ms` hover dwell, `0 ms` `AllowDrop` drag-over wake)
  - `QuickMenuWindow` (Acrylic + spring slide-out menu with `✨ AI 多截图`, `📝 总结当前页`, `🎵 识别 BGM`, `⭐ 智能收藏`, `📋 剪贴板`, `⚙ 设置`)

- [ ] **Step 1: Create `EdgeSense.Shell.csproj`, `app.manifest`, and Win32 Interop helpers**

Ensure `App.xaml.cs` calls `EdgeSensePaths.DetectRootDir()` first, catches `RootDirectoryNotFoundException` to show a clear error dialog/stderr and exit with code `2` (never creating anything on `C:\`).

- [ ] **Step 2: Implement `SpringAnimator`, `GlassTheme.xaml`, `EdgeHandleWindow`, `QuickMenuWindow`, and `App.xaml(.cs)`**

Apply Task 2 spike findings to `Win32Backdrop`, `EdgeHandleWindow` (always `WS_EX_NOACTIVATE`), and `QuickMenuWindow` (activatable on open if spike showed `WS_EX_NOACTIVATE` breaks Acrylic). Wire `NotifyIcon` tray menu and `--smoke-test` startup flag.

- [ ] **Step 3: Build and run smoke test to verify RAM & fail-closed root check**

Run:
```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 build
E:\Project\EdgeSense\src\EdgeSense.Shell\bin\Debug\net10.0-windows\EdgeSense.Shell.exe --smoke-test
```
Expected: Build succeeds; smoke test exits 0 and prints WorkingSet RAM within Task 2 spike's verified baseline.

- [ ] **Step 4: Commit**

```powershell
git add src/EdgeSense.Shell
git commit -m "feat: add WPF Acrylic EdgeHandle, SpringAnimator, Win+Alt hotkeys & tray shell"
```

---

### Task 8: `DrawerWindow` (Smart Shelf UI, Editable Clipboard UI & Settings UI) + Phase 1 Verification

**Files:**
- Create: `src\EdgeSense.Shell\Windows\DrawerWindow.xaml(.cs)`
- Modify: `src\EdgeSense.Shell\Windows\EdgeHandleWindow.xaml.cs`
- Modify: `src\EdgeSense.Shell\Windows\QuickMenuWindow.xaml.cs`
- Modify: `src\EdgeSense.Shell\App.xaml.cs`

**Interfaces:**
- Consumes: `SpringAnimator`, `Win32Backdrop`, `EdgeDockGeometry`, `OleDragDropHelper`, `ClipboardCoordinator`, `Win32ClipboardListener`, `VaultService`, `ConfigStore`
- Produces:
  - `DrawerWindow` with `void OpenTab(DrawerTab tab)` (`enum DrawerTab { SmartShelf, Clipboard, Settings }`) and `void Toggle()`

- [ ] **Step 1: Implement `DrawerWindow.xaml` & `DrawerWindow.xaml.cs`**

Build three Acrylic tabs animated via `SpringAnimator`:
1. **智能收藏**：FTS5 实时搜索框、外部拖入、卡片列表（缩略图/图标、标题、标签、失效红标提示、右键“锁定副本到收藏库”、安全删除仅删库内记录不碰原文件）、按住拖出调用 `OleDragDropHelper.BeginDragOut(...)`。
2. **剪贴板**：搜索框、置顶优先排序、点击文本卡片原地展开多行编辑器 + `[保存并复制]`（`EditTextAsync` + `WriteTextWithSuppressionAsync`）、`[去格式]`（保留换行）、`[置顶]`、`[转存收藏]`、`[删除]`。
3. **设置**：AI 运行模式切换（默认 `方案 B` / `方案 A`）、悬停防抖滑块（`0~500 ms`）、自定义全局快捷键（默认 `Win+Alt+A` / `Win+Alt+S`）、重置悬浮条位置、云端/图床/识曲回退 API Key（DPAPI 加密）、数据根目录显示与一键清理缓存。

- [ ] **Step 2: Wire `EdgeHandleWindow`, `QuickMenuWindow`, and `App.xaml.cs` (including `edgesense.root` publish copy)**

Ensure `scripts\build.ps1 publish` outputs binaries to `E:\Project\EdgeSense\app\` and verifies `E:\Project\EdgeSense\edgesense.root` exists at root so `app\EdgeSense.Shell.exe` locates `E:\Project\EdgeSense\` cleanly.

- [ ] **Step 3: Full Phase 1 Build, Unit Tests, Publish & Verification**

Run:
```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 test
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 publish
E:\Project\EdgeSense\app\EdgeSense.Shell.exe --smoke-test
```
Verify:
1. All `EdgeSense.Core.Tests` unit tests PASS.
2. `E:\Project\EdgeSense\app\EdgeSense.Shell.exe --smoke-test` exits 0 with WorkingSet RAM verified against target (`<= 60 MB`).
3. `E:\Project\EdgeSense\.caches\nuget-packages\` holds restored NuGet packages and zero EdgeSense app data/config exists under `%APPDATA%` / `%LOCALAPPDATA%`.

- [ ] **Step 4: Commit**

```powershell
git add src/EdgeSense.Shell scripts/build.ps1
git commit -m "feat: add DrawerWindow with Smart Shelf, editable clipboard, and settings"
```

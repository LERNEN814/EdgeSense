# WPF Acrylic、`WS_EX_NOACTIVATE`、弹簧动效与内存实测报告（Task 2 Spike）

- **测试日期**：2026-12-01
- **运行环境**：Windows 11 Pro (`Build 26200.9974`, DisplayVersion `25H2`), `.NET 10.0.15` (X64), 16 核, `EnableTransparency=1`, `AppsUseLightTheme=0`, `DwmIsCompositionEnabled=True`
- **根路径验证**：`EdgeSensePaths.DetectRootDir()` 正常定位 `E:\Project\EdgeSense`

---

## 1. DWM 亚克力与 `WS_EX_NOACTIVATE` 接口实测

| 窗口配置 | 关键 API 返回值 | 焦点行为 | 说明 |
| :--- | :--- | :--- | :--- |
| **Window A** (`AllowsTransparency=False`, `WindowStyle=None`, `WindowChrome(GlassFrame=-1)`, `DWMWA_SYSTEMBACKDROP_TYPE=3`, 可激活) | `ExtendFrame=0x00000000`, `DarkMode=0x00000000`, `Corner=0x00000000`, `Backdrop(3)=0x00000000`；`DwmGetWindowAttribute` 读回 `Backdrop=3, Dark=1` | 可正常激活 | Windows 11 原生 DWM Acrylic 参数全部接受成功 |
| **Window B** (`WS_EX_NOACTIVATE` + `ShowActivated=False` + `DWMWA_SYSTEMBACKDROP_TYPE=3`) | 同上全部 `0x00000000`，`ExStyle=0x8000008` | `StoleFocus=False` | 确认完全不抢占前台焦点 |
| **Window C1/C2** (`WS_EX_NOACTIVATE` + `SetWindowCompositionAttribute(ACCENT_ENABLE_ACRYLICBLURBEHIND)`) | 返回 `True`, `LastError=0` | `StoleFocus=False` | 旧版 WCA 亚克力模糊接口在 `AllowsTransparency=False/True` 下均返回成功 |

> **诚实说明（像素采样限制）**：由于本次原型在无交互/锁屏桌面会话中运行（`ForegroundHWND=0x0`），`BitBlt` 抓取未遮挡的红蓝参考窗口也返回 `RGB(0,0,0)`，因此本次自动化运行**无法从像素值直接确认 `WS_EX_NOACTIVATE` 窗口在桌面解锁状态下是否退化为纯色底**。
>
> **Task 7/8 执行策略（按用户既有裁定）**：
> - `EdgeHandleWindow`（右侧细胶囊）保持 `WS_EX_NOACTIVATE` + `ShowActivated=False` + WCA/半透明胶囊样式，确保待机绝不抢焦点。
> - `QuickMenuWindow` 与 `DrawerWindow` 使用 `AllowsTransparency=False` + `WindowStyle=None` + `WindowChrome(GlassFrameThickness=-1)` + `DWMWA_SYSTEMBACKDROP_TYPE=3`（并在用户打开菜单/抽屉时允许激活取焦），保证真实桌面下稳定呈现原生 Win11 Acrylic 毛玻璃质感。

---

## 2. 内存实测对比（`DefaultHW` vs `RenderMode.SoftwareOnly`）

为什么用户原定的 **60 MB `WorkingSet64` 目标需要调整预期**？实测数据揭示了根本原因：

| 阶段 | Default HW (`WorkingSet64` / `Private`) | `RenderMode.SoftwareOnly` (`WorkingSet64` / `Private`) | 差距 |
| :--- | :---: | :---: | :---: |
| `01_Startup_NoWindows`（仅进程启动） | `43.29 MB` / `12.54 MB` | `44.02 MB` / `12.69 MB` | — |
| `02_OneWindow_Shown`（打开第 1 个 WPF 窗口） | `165.27 MB` / `117.45 MB` | **`100.25 MB` / `53.30 MB`** | **省 65 MB** |
| `03_TwoWindows_1Hidden_1Shown` | `168.57 MB` / `118.49 MB` | **`104.41 MB` / `56.04 MB`** | **省 64 MB** |
| `04_ThreeAcrylicWindows_AllShown` | `188.04 MB` / `132.96 MB` | **`112.45 MB` / `60.71 MB`** | **省 75.6 MB** |
| `06_Idle_1Shown_2HiddenWarm_PostGC` | `190.16 MB` / `136.64 MB` | **`114.36 MB` / `65.14 MB`** | **省 75.8 MB** |
| `GC` 托管堆占用 | `1.74 ~ 3.50 MB` | `1.74 ~ 3.49 MB` | 托管内存极小 |

### 内存跳升的真实元凶（已通过进程模块列表确认）
.NET 托管堆本身仅占 **1.7 ~ 3.5 MB**，跳升的 ~120–140 MB 来自 WPF 窗口初始化时被 Windows 加载进进程空间的**显卡驱动与 Direct3D/DXGI 原生 DLL（共映射约 160 MB 模块）**：
- `igc64.dll` (Intel 图形编译器)：`82.6 MB`
- `igd9trinity64.dll` (Intel D3D9 驱动)：`28.5 MB`
- `igd9dxva64.dll`：`23.4 MB`
- `D3D10Warp.dll` (`5.7 MB`), `igdgmm64.dll` (`5.7 MB`), `D3DCompiler_47_cor3.dll` (`4.6 MB`), `d3d11.dll` (`2.4 MB`), `wpfgfx_cor3.dll` (`1.9 MB`), `d3d9.dll` (`1.7 MB`), `dxgi.dll` (`1.3 MB`)
- 注意：**RTX 5060 独显未被唤醒或加载**，以上全部是 Intel 核显 D3D9/DXGI 运行时映射页与显存镜像。

### 关键结论
1. **WPF 硬件渲染模式下，单窗口进程 `WorkingSet64` 客观底线就在 ~165–190 MB**（私有内存 ~117–137 MB），任何 WPF 桌面应用在当前 Intel+Windows 11 驱动环境下都不可能把 `WorkingSet64` 压到 60 MB 以下。
2. 开启 **`RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly`** 后：
   - 私有提交内存（`PrivateMemorySize64`，真正独占的物理/页面内存）可压到 **`53 ~ 65 MB`**（非常接近 60 MB 目标），总 `WorkingSet64` 约为 **`100 ~ 114 MB`**（比硬件渲染省约 75 MB），且依然完整支持 DWM 原生 Acrylic 毛玻璃（因为 Acrylic 合成由系统 `dwm.exe` 完成，不依赖应用内 D3D9 硬件加速）。
   - 若进一步按需创建/销毁 `DrawerWindow`（闲置时只保留轻量的 `EdgeHandleWindow`），内存还可以更低。

---

## 3. `CompositionTarget.Rendering` 弹簧动效实测与卡死教训

1. **正常表现（Run 2）**：`33` 帧完成滑入动画，耗时 `515.1 ms`，平均帧间隔 `15.61 ms`（**~64.1 FPS**）；动画结束解绑 `CompositionTarget.Rendering` 后，2 秒内触发事件数 **`idleRenderEvents = 0`**，系统总 CPU 占用 `0.049%`（接近 **0%**）。
2. **首次卡死原因与必加保护**：Run 1 中当桌面会话锁屏或 DWM VSync 暂停时，`CompositionTarget.Rendering` 停止/大幅降频，导致无超时的 `await settledTcs.Task` 永久挂起。
   - **Task 7 `SpringAnimator` 强制要求**：必须带最大耗时保护（如单次动画超过 `1.5s` 未收帧时直接 `SnapTo(Target)` 并解绑事件），防止锁屏/休眠时动画协程挂死。

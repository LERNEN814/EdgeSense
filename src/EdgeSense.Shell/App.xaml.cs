using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using EdgeSense.Core.Ai;
using EdgeSense.Core.Audio;
using EdgeSense.Core.Clipboard;
using EdgeSense.Core.Config;
using EdgeSense.Core.Ipc;
using EdgeSense.Core.Motion;
using EdgeSense.Core.Ocr;
using EdgeSense.Core.Paths;
using EdgeSense.Core.Search;
using EdgeSense.Core.Semantic;
using EdgeSense.Core.Storage;
using EdgeSense.Core.Vault;
using EdgeSense.Shell.Capture;
using EdgeSense.Shell.Interop;
using EdgeSense.Shell.Motion;
using EdgeSense.Shell.Windows;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace EdgeSense.Shell;

public partial class App : Application
{
    private static readonly TimeSpan HeavyWindowIdleRecycleDelay = TimeSpan.FromSeconds(60);

    private System.Threading.Timer? _smokeWatchdog;
    private Mutex? _singleInstanceMutex;
    private WinForms.NotifyIcon? _trayIcon;
    private WinForms.ContextMenuStrip? _trayMenu;
    private Drawing.Icon? _trayIconHandle;
    private WinForms.ToolStripMenuItem? _screenshotMenuItem;
    private WinForms.ToolStripMenuItem? _drawerMenuItem;

    private readonly DrawerSessionState _drawerSessionState = new();
    private EdgeSensePaths? _paths;
    private ConfigStore? _configStore;
    private EdgeSenseConfig? _config;
    private EdgeSenseDb? _db;
    private ClipboardCoordinator? _clipboardCoordinator;
    private VaultService? _vaultService;
    private HttpClient? _sharedHttpClient;
    private OcrModelManager? _ocrModelManager;
    private LocalLlmAssetManager? _localLlmAssetManager;
    private LlamaServerManager? _llamaServerManager;
    private AiWorkerClient? _aiWorkerClient;
    private AiChatRouter? _aiChatRouter;
    private IAiChatProvider? _aiChatProvider;
    private ImageSearchService? _imageSearchService;
    private BgmModelManager? _bgmModelManager;
    private EmbeddingModelManager? _embeddingModelManager;
    private BgmRecognitionService? _bgmRecognitionService;
    private VaultEmbeddingStore? _vaultEmbeddingStore;
    private VaultTextExtractor? _vaultTextExtractor;
    private VaultSemanticIndexer? _vaultSemanticIndexer;

    private SpringAnimator? _springAnimator;
    private EdgeHandleWindow? _handleWindow;
    private QuickMenuWindow? _quickMenuWindow;
    private DrawerWindow? _drawerWindow;
    private ScreenshotOverlayWindow? _overlayWindow;
    private BgmCaptureWindow? _bgmCaptureWindow;
    private Win32ClipboardListener? _clipboardListener;
    private GlobalHotkeyManager? _hotkeyManager;
    private CancellationTokenSource? _catchUpIndexCts;
    private CancellationTokenSource? _cacheMaintenanceCts;
    private DispatcherTimer? _idleRecycleTimer;
    private long _drawerHiddenSinceTimestamp;
    private long _overlayHiddenSinceTimestamp;

    private IntPtr _lastExternalForegroundHwnd;
    private bool _cleanedUp;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var options = ParseArgs(e.Args);

        string rootDir;
        try
        {
            rootDir = EdgeSensePaths.DetectRootDir(explicitRootDir: options.ExplicitRootDir);
        }
        catch (RootDirectoryNotFoundException ex)
        {
            var message = $"EdgeSense 启动失败：未找到根目录标记文件 '{EdgeSensePaths.RootMarkerFileName}'。\n{ex.Message}";
            Console.Error.WriteLine(message);
            if (!options.IsSmokeTest)
            {
                MessageBox.Show(message, "EdgeSense - 根目录缺失", MessageBoxButton.OK, MessageBoxImage.Error);
            }

            Environment.Exit(2);
            return;
        }

        // Binding Task 2 empirical ruling: force WPF SoftwareOnly before creating any window
        // to save ~75 MB of Intel D3D9/DXGI driver working set while preserving DWM Acrylic.
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        if (options.IsSmokeTest)
        {
            _smokeWatchdog = new System.Threading.Timer(
                static _ =>
                {
                    Console.Error.WriteLine("EdgeSense smoke test timed out after 10 seconds.");
                    Environment.Exit(3);
                },
                state: null,
                dueTime: TimeSpan.FromSeconds(10),
                period: Timeout.InfiniteTimeSpan);
        }

        _paths = new EdgeSensePaths(rootDir);

        if (!options.IsSmokeTest)
        {
            var mutex = new Mutex(initiallyOwned: true, _paths.GetSingleInstanceMutexName(), out bool createdNew);
            if (!createdNew)
            {
                mutex.Dispose();
                Environment.Exit(0);
                return;
            }

            _singleInstanceMutex = mutex;
        }

        _paths.EnsureCreated();

        _configStore = new ConfigStore(_paths);
        _config = _configStore.Load();

        _db = new EdgeSenseDb(_paths);
        _db.Initialize();

        var clipboardRepo = new ClipboardRepository(_db);
        _clipboardCoordinator = new ClipboardCoordinator(
            _paths,
            clipboardRepo,
            () => _config.MaxUnpinnedClipboardItems,
            () => _config.MaxClipboardImageBytes);
        _vaultService = new VaultService(_paths, _db);

        _sharedHttpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
        _ocrModelManager = new OcrModelManager(_paths, _sharedHttpClient);
        _localLlmAssetManager = new LocalLlmAssetManager(_paths);
        _llamaServerManager = new LlamaServerManager(_paths, _localLlmAssetManager, () => _config, _sharedHttpClient);
        _aiWorkerClient = new AiWorkerClient(_paths, () => _config.AiWorkerIdleTimeoutSeconds);
        var cloudClient = new OpenAiCompatibleClient(() => _config, _configStore, _sharedHttpClient);
        var localClient = new LocalLlamaChatClient(_llamaServerManager, () => _config, _sharedHttpClient);
        _aiChatRouter = new AiChatRouter(localClient, cloudClient, () => _config, _configStore, _localLlmAssetManager);
        _aiChatProvider = _aiChatRouter;
        _imageSearchService = new ImageSearchService(() => _config, _configStore, _sharedHttpClient);

        _bgmModelManager = new BgmModelManager(_paths, _sharedHttpClient);
        _embeddingModelManager = new EmbeddingModelManager(_paths, _sharedHttpClient);
        _bgmRecognitionService = new BgmRecognitionService(
            _bgmModelManager,
            _aiWorkerClient,
            () => _config,
            _configStore,
            new ShazamRecognizer(_sharedHttpClient),
            new AudDRecognizer(() => _config, _configStore, _sharedHttpClient),
            new AcrCloudRecognizer(() => _config, _configStore, _sharedHttpClient));

        _vaultEmbeddingStore = new VaultEmbeddingStore(_db);
        _vaultTextExtractor = new VaultTextExtractor(
            _paths,
            RunSilentBackgroundImageOcrAsync);
        _vaultSemanticIndexer = new VaultSemanticIndexer(
            _vaultService,
            _vaultTextExtractor,
            _vaultEmbeddingStore,
            _embeddingModelManager,
            () => _config,
            new AiWorkerEmbeddingCalculator(_aiWorkerClient));

        _springAnimator = new SpringAnimator(Dispatcher);

        _handleWindow = new EdgeHandleWindow(
            _config,
            _configStore,
            enableFullscreenMonitor: !options.IsSmokeTest,
            animator: _springAnimator);
        _handleWindow.HoverOpenRequested += OnHandleHoverOpenRequested;
        _handleWindow.DragDropWakeRequested += OnHandleDragDropWakeRequested;
        _handleWindow.DragDropLeft += OnHandleDragDropLeft;
        _handleWindow.DroppedOnHandle += OnHandleDropped;
        _handleWindow.Show();

        _clipboardListener = new Win32ClipboardListener(Dispatcher, _clipboardCoordinator);
        _clipboardListener.ClipboardCaptured += OnClipboardCaptured;
        _clipboardListener.Start();

        _hotkeyManager = new GlobalHotkeyManager();
        _hotkeyManager.ScreenshotHotkeyPressed += (_, _) =>
            HandleQuickMenuAction(QuickMenuAction.AiScreenshot, preferHandleMonitor: false);
        _hotkeyManager.DrawerHotkeyPressed += (_, _) => ToggleDrawer();
        var conflicts = _hotkeyManager.RegisterHotkeys(
            _handleWindow.Handle,
            _config.ScreenshotHotkey,
            _config.DrawerHotkey);

        InitializeTrayIcon(conflicts, options.IsSmokeTest);

        if (options.IsSmokeTest)
        {
            Dispatcher.BeginInvoke(
                DispatcherPriority.ApplicationIdle,
                () => CompleteSmokeTest(rootDir, conflicts));
        }
        else
        {
            StartIdleWindowRecycler();
            ScheduleSemanticCatchUpScan();
            ScheduleBackgroundCacheMaintenance();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        CleanupRuntime();
        base.OnExit(e);
    }

    private void CompleteSmokeTest(string rootDir, IReadOnlyList<string> conflicts)
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            process.Refresh();

            double workingSetMb = process.WorkingSet64 / (1024.0 * 1024.0);
            double privateMemoryMb = process.PrivateMemorySize64 / (1024.0 * 1024.0);

            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"SMOKE_TEST_OK RootDir={rootDir} WorkingSetMB={workingSetMb:F2} PrivateMemoryMB={privateMemoryMb:F2} ClipboardListening={_clipboardListener?.IsListening ?? false} HotkeyConflicts={conflicts.Count}"));

            CleanupRuntime();
            Environment.Exit(0);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Smoke test failed: {ex}");
            CleanupRuntime();
            Environment.Exit(1);
        }
    }

    private void InitializeTrayIcon(IReadOnlyList<string> hotkeyConflicts, bool isSmokeTest)
    {
        _trayIconHandle = CreateTrayIconBitmap();

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("打开快速菜单", null, (_, _) => OpenQuickMenu(dropWakeMode: false));
        _screenshotMenuItem = new WinForms.ToolStripMenuItem(
            $"AI 多截图 ({_config!.ScreenshotHotkey})",
            null,
            (_, _) => HandleQuickMenuAction(QuickMenuAction.AiScreenshot, preferHandleMonitor: false));
        _drawerMenuItem = new WinForms.ToolStripMenuItem($"智能收藏 / 剪贴板 ({_config.DrawerHotkey})", null, (_, _) => ToggleDrawer());
        menu.Items.Add(_screenshotMenuItem);
        menu.Items.Add(_drawerMenuItem);
        menu.Items.Add("打开设置", null, (_, _) => OpenDrawerTab(DrawerTab.Settings));
        menu.Items.Add("重置悬浮条位置", null, (_, _) => _handleWindow?.ResetToDefaultPosition());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("退出 EdgeSense", null, (_, _) => Shutdown(0));

        _trayMenu = menu;
        _trayIcon = new WinForms.NotifyIcon
        {
            Text = "EdgeSense",
            Icon = _trayIconHandle,
            ContextMenuStrip = _trayMenu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => OpenQuickMenu(dropWakeMode: false);

        if (!isSmokeTest && hotkeyConflicts.Count > 0)
        {
            _trayIcon.ShowBalloonTip(
                3500,
                "EdgeSense 快捷键冲突提示",
                string.Join(Environment.NewLine, hotkeyConflicts),
                WinForms.ToolTipIcon.Warning);
        }
    }

    private void OnHandleHoverOpenRequested(object? sender, EventArgs e) =>
        OpenQuickMenu(dropWakeMode: false);

    private void OnHandleDragDropWakeRequested(object? sender, IDataObject dataObject) =>
        OpenQuickMenu(dropWakeMode: true);

    private void OnHandleDragDropLeft(object? sender, EventArgs e) =>
        _quickMenuWindow?.ScheduleDropWakeClose(150);

    private void OnHandleDropped(object? sender, IDataObject dataObject)
    {
        _quickMenuWindow?.CloseSmoothly();
        OnExternalDataDropped(sender, dataObject);
    }

    private void OpenQuickMenu(bool dropWakeMode)
    {
        if (_handleWindow is null || _springAnimator is null)
        {
            return;
        }

        RememberExternalForegroundWindow();

        if (_quickMenuWindow is null)
        {
            _quickMenuWindow = new QuickMenuWindow(_springAnimator);
            _quickMenuWindow.ActionSelected += OnQuickMenuActionSelected;
            _quickMenuWindow.ExternalDataDropped += OnExternalDataDropped;
            _quickMenuWindow.Closed += OnQuickMenuClosed;
        }

        _quickMenuWindow.OpenAtHandle(
            _handleWindow.CurrentMonitorLayout,
            _handleWindow.CurrentHandleRectDip,
            dropWakeMode);
    }

    private void OnQuickMenuActionSelected(object? sender, QuickMenuAction action) =>
        HandleQuickMenuAction(action, preferHandleMonitor: true);

    private void OnQuickMenuClosed(object? sender, EventArgs e)
    {
        if (sender is QuickMenuWindow menu)
        {
            menu.ActionSelected -= OnQuickMenuActionSelected;
            menu.ExternalDataDropped -= OnExternalDataDropped;
            menu.Closed -= OnQuickMenuClosed;
            if (ReferenceEquals(_quickMenuWindow, menu))
            {
                _quickMenuWindow = null;
            }
        }
    }

    private async void OnExternalDataDropped(object? sender, IDataObject dataObject)
    {
        if (_vaultService is null)
        {
            return;
        }

        try
        {
            var savedItems = await OleDragDropHelper.ExtractDroppedItemsAsync(dataObject, _vaultService);
            if (savedItems.Count > 0)
            {
                if (_vaultSemanticIndexer is not null)
                {
                    foreach (var item in savedItems)
                    {
                        _vaultSemanticIndexer.EnqueueItem(item.Id);
                    }
                }

                _drawerWindow?.NotifyVaultUpdated();
                _trayIcon?.ShowBalloonTip(
                    2200,
                    "EdgeSense 智能收藏",
                    $"已存入 {savedItems.Count} 项到智能收藏",
                    WinForms.ToolTipIcon.Info);
            }
        }
        catch (Exception ex)
        {
            _trayIcon?.ShowBalloonTip(
                3000,
                "EdgeSense 收藏失败",
                ex.Message,
                WinForms.ToolTipIcon.Warning);
        }
    }

    private async void OnClipboardCaptured(object? sender, ClipboardPayload payload)
    {
        if (_clipboardCoordinator is null)
        {
            return;
        }

        try
        {
            var inserted = await _clipboardCoordinator.HandleIncomingAsync(payload);
            if (inserted is not null)
            {
                _drawerWindow?.NotifyClipboardUpdated();
            }
        }
        catch
        {
            // Keep shell resilient against transient clipboard/storage errors.
        }
    }

    private void HandleQuickMenuAction(QuickMenuAction action, bool preferHandleMonitor = false)
    {
        switch (action)
        {
            case QuickMenuAction.AiScreenshot:
                StartAiScreenshot(preferHandleMonitor);
                return;
            case QuickMenuAction.SummarizePage:
                StartPageSummary(preferHandleMonitor);
                return;
            case QuickMenuAction.RecognizeBgm:
                StartBgmRecognition(preferHandleMonitor);
                return;
            case QuickMenuAction.SmartShelf:
                OpenDrawerTab(DrawerTab.SmartShelf);
                return;
            case QuickMenuAction.Clipboard:
                OpenDrawerTab(DrawerTab.Clipboard);
                return;
            case QuickMenuAction.Settings:
                OpenDrawerTab(DrawerTab.Settings);
                return;
        }
    }

    private void StartAiScreenshot(bool preferHandleMonitor)
    {
        _quickMenuWindow?.CloseImmediately();
        if (_overlayWindow is { IsVisible: true })
        {
            _overlayWindow.CloseImmediately();
        }

        var layout = ResolveCaptureLayout(preferHandleMonitor);
        var frame = ScreenCaptureHelper.CaptureMonitor(layout);
        EnsureScreenshotOverlayWindow().OpenForCapture(frame);
    }

    private void StartPageSummary(bool preferHandleMonitor)
    {
        _quickMenuWindow?.CloseImmediately();
        if (_overlayWindow is { IsVisible: true })
        {
            _overlayWindow.CloseImmediately();
        }

        if (_drawerWindow is { IsVisible: true })
        {
            _drawerWindow.CloseImmediately();
        }

        var hwnd = NativeMethods.GetForegroundWindow();
        if (hwnd == IntPtr.Zero || IsOwnWindowHandle(hwnd))
        {
            hwnd = _lastExternalForegroundHwnd;
        }
        else
        {
            _lastExternalForegroundHwnd = hwnd;
        }

        var fallbackLayout = ResolveCaptureLayout(preferHandleMonitor);
        var frame = ScreenCaptureHelper.CaptureForegroundWindowOrMonitor(hwnd, fallbackLayout);
        var drawer = EnsureDrawerWindow();
        drawer.OpenTab(DrawerTab.AiAssistant);
        _ = drawer.StartPageSummaryAsync(frame);
    }

    private void StartBgmRecognition(bool preferHandleMonitor)
    {
        _quickMenuWindow?.CloseImmediately();
        if (_overlayWindow is { IsVisible: true })
        {
            _overlayWindow.CloseImmediately();
        }

        var layout = ResolveCaptureLayout(preferHandleMonitor);
        var handleRectDip = _handleWindow?.CurrentHandleRectDip
            ?? EdgeDockGeometry.ComputeHandleRect(layout.WorkAreaDip, _config?.HandleYRatio ?? 0.5);
        _ = EnsureBgmCaptureWindow().StartCaptureAsync(layout, handleRectDip);
    }

    private BgmCaptureWindow EnsureBgmCaptureWindow()
    {
        if (_bgmCaptureWindow is not null)
        {
            return _bgmCaptureWindow;
        }

        if (_config is null ||
            _bgmRecognitionService is null ||
            _clipboardListener is null ||
            _vaultService is null ||
            _springAnimator is null ||
            _sharedHttpClient is null)
        {
            throw new InvalidOperationException("Shell BGM capture services are not initialized.");
        }

        _bgmCaptureWindow = new BgmCaptureWindow(
            () => _config,
            _bgmRecognitionService,
            _clipboardListener,
            _vaultService,
            _springAnimator,
            _sharedHttpClient,
            onVaultItemCreated: id => _vaultSemanticIndexer?.EnqueueItem(id),
            onVaultUpdated: () => _drawerWindow?.NotifyVaultUpdated(),
            onOpenSettingsRequested: () => OpenDrawerTab(DrawerTab.Settings));
        _bgmCaptureWindow.Closed += OnBgmCaptureClosed;
        return _bgmCaptureWindow;
    }

    private void OnBgmCaptureClosed(object? sender, EventArgs e)
    {
        if (sender is BgmCaptureWindow bgmWindow)
        {
            bgmWindow.Closed -= OnBgmCaptureClosed;
            if (ReferenceEquals(_bgmCaptureWindow, bgmWindow))
            {
                _bgmCaptureWindow = null;
            }
        }
    }

    private MonitorLayoutHelper.ResolvedMonitorLayout ResolveCaptureLayout(bool preferHandleMonitor)
    {
        if (preferHandleMonitor && _handleWindow is not null)
        {
            return _handleWindow.CurrentMonitorLayout;
        }

        return ScreenCaptureHelper.ResolveCursorMonitor(_config?.TargetMonitorDevice);
    }

    private void RememberExternalForegroundWindow()
    {
        var fg = NativeMethods.GetForegroundWindow();
        if (fg != IntPtr.Zero && !IsOwnWindowHandle(fg))
        {
            _lastExternalForegroundHwnd = fg;
        }
    }

    private bool IsOwnWindowHandle(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        return hwnd == GetWindowHandle(_handleWindow) ||
               hwnd == GetWindowHandle(_quickMenuWindow) ||
               hwnd == GetWindowHandle(_drawerWindow) ||
               hwnd == GetWindowHandle(_overlayWindow) ||
               hwnd == GetWindowHandle(_bgmCaptureWindow);
    }

    private static IntPtr GetWindowHandle(Window? window) =>
        window is null ? IntPtr.Zero : new WindowInteropHelper(window).Handle;

    private ScreenshotOverlayWindow EnsureScreenshotOverlayWindow()
    {
        if (_overlayWindow is not null)
        {
            return _overlayWindow;
        }

        if (_config is null ||
            _aiWorkerClient is null ||
            _aiChatRouter is null ||
            _localLlmAssetManager is null ||
            _imageSearchService is null ||
            _clipboardListener is null ||
            _vaultService is null ||
            _springAnimator is null)
        {
            throw new InvalidOperationException("Shell screenshot services are not initialized.");
        }

        _overlayWindow = new ScreenshotOverlayWindow(
            () => _config,
            _aiWorkerClient,
            _aiChatRouter,
            _localLlmAssetManager,
            _imageSearchService,
            _clipboardListener,
            _vaultService,
            _springAnimator,
            message =>
            {
                _drawerWindow?.NotifyVaultUpdated();
                _trayIcon?.ShowBalloonTip(2200, "EdgeSense", message, WinForms.ToolTipIcon.Info);
            },
            onOpenSettingsRequested: () => OpenDrawerTab(DrawerTab.Settings),
            onVaultItemCreated: id => _vaultSemanticIndexer?.EnqueueItem(id));
        _overlayWindow.IsVisibleChanged += OnOverlayIsVisibleChanged;
        _overlayWindow.Closed += OnOverlayClosed;
        return _overlayWindow;
    }

    private void OnOverlayIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        _overlayHiddenSinceTimestamp = _overlayWindow?.IsVisible == true
            ? 0
            : Stopwatch.GetTimestamp();
    }

    private void OnOverlayClosed(object? sender, EventArgs e)
    {
        if (sender is ScreenshotOverlayWindow overlay)
        {
            overlay.IsVisibleChanged -= OnOverlayIsVisibleChanged;
            overlay.Closed -= OnOverlayClosed;
            if (ReferenceEquals(_overlayWindow, overlay))
            {
                _overlayWindow = null;
                _overlayHiddenSinceTimestamp = 0;
            }
        }
    }

    private void OpenDrawerTab(DrawerTab tab)
    {
        RememberExternalForegroundWindow();
        _quickMenuWindow?.CloseImmediately();
        EnsureDrawerWindow().OpenTab(tab);
    }

    private void ToggleDrawer()
    {
        RememberExternalForegroundWindow();
        _quickMenuWindow?.CloseImmediately();
        EnsureDrawerWindow().Toggle();
    }

    private DrawerWindow EnsureDrawerWindow()
    {
        if (_drawerWindow is not null)
        {
            return _drawerWindow;
        }

        if (_config is null ||
            _configStore is null ||
            _paths is null ||
            _vaultService is null ||
            _clipboardCoordinator is null ||
            _clipboardListener is null ||
            _springAnimator is null ||
            _hotkeyManager is null ||
            _aiWorkerClient is null ||
            _aiChatRouter is null ||
            _ocrModelManager is null ||
            _localLlmAssetManager is null ||
            _llamaServerManager is null ||
            _bgmModelManager is null ||
            _embeddingModelManager is null ||
            _vaultEmbeddingStore is null ||
            _vaultSemanticIndexer is null)
        {
            throw new InvalidOperationException("Shell services are not initialized.");
        }

        _drawerWindow = new DrawerWindow(
            _config,
            _configStore,
            _paths,
            _vaultService,
            _clipboardCoordinator,
            _clipboardListener,
            _springAnimator,
            _hotkeyManager,
            () => _handleWindow?.Handle ?? IntPtr.Zero,
            _aiWorkerClient,
            _aiChatRouter,
            _ocrModelManager,
            _localLlmAssetManager,
            _llamaServerManager,
            _bgmModelManager,
            _embeddingModelManager,
            _vaultEmbeddingStore,
            _vaultSemanticIndexer,
            onVaultItemCreated: id => _vaultSemanticIndexer?.EnqueueItem(id),
            sessionState: _drawerSessionState);

        _drawerWindow.SettingsApplied += OnDrawerSettingsApplied;
        _drawerWindow.HandleResetRequested += OnDrawerHandleResetRequested;
        _drawerWindow.SummarizeCurrentPageRequested += OnDrawerSummarizeCurrentPageRequested;
        _drawerWindow.IsVisibleChanged += OnDrawerIsVisibleChanged;
        _drawerWindow.Closed += OnDrawerClosed;

        return _drawerWindow;
    }

    private void OnDrawerSettingsApplied(object? sender, EventArgs e)
    {
        _handleWindow?.RefreshLayout();
        UpdateTrayMenuHotkeyLabels();
        if (_config?.SemanticIndexingEnabled == true && _embeddingModelManager?.AreAllModelsPresent() == true)
        {
            _ = _vaultSemanticIndexer?.EnqueueAllPendingAsync();
        }
    }

    private void OnDrawerHandleResetRequested(object? sender, EventArgs e) =>
        _handleWindow?.ResetToDefaultPosition();

    private void OnDrawerSummarizeCurrentPageRequested(object? sender, EventArgs e) =>
        StartPageSummary(preferHandleMonitor: false);

    private void OnDrawerIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        bool isVisible = _drawerWindow?.IsVisible == true;
        if (_handleWindow is not null)
        {
            _handleWindow.SuppressHoverOpen = isVisible;
        }

        _drawerHiddenSinceTimestamp = isVisible ? 0 : Stopwatch.GetTimestamp();
    }

    private void OnDrawerClosed(object? sender, EventArgs e)
    {
        if (sender is DrawerWindow drawer)
        {
            drawer.SettingsApplied -= OnDrawerSettingsApplied;
            drawer.HandleResetRequested -= OnDrawerHandleResetRequested;
            drawer.SummarizeCurrentPageRequested -= OnDrawerSummarizeCurrentPageRequested;
            drawer.IsVisibleChanged -= OnDrawerIsVisibleChanged;
            drawer.Closed -= OnDrawerClosed;
            if (ReferenceEquals(_drawerWindow, drawer))
            {
                _drawerWindow = null;
                _drawerHiddenSinceTimestamp = 0;
            }
        }
    }

    private void StartIdleWindowRecycler()
    {
        _idleRecycleTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(15)
        };
        _idleRecycleTimer.Tick += OnIdleRecycleTick;
        _idleRecycleTimer.Start();
    }

    private void OnIdleRecycleTick(object? sender, EventArgs e)
    {
        if (_drawerWindow is { IsBusyForIdleRecycle: false } drawer &&
            _drawerHiddenSinceTimestamp != 0 &&
            Stopwatch.GetElapsedTime(_drawerHiddenSinceTimestamp) >= HeavyWindowIdleRecycleDelay)
        {
            _drawerHiddenSinceTimestamp = 0;
            drawer.ForceClose();
        }

        if (_overlayWindow is { IsBusyForIdleRecycle: false } overlay &&
            _overlayHiddenSinceTimestamp != 0 &&
            Stopwatch.GetElapsedTime(_overlayHiddenSinceTimestamp) >= HeavyWindowIdleRecycleDelay)
        {
            _overlayHiddenSinceTimestamp = 0;
            overlay.ForceClose();
        }
    }

    private void UpdateTrayMenuHotkeyLabels()
    {
        if (_config is null)
        {
            return;
        }

        if (_screenshotMenuItem is not null)
        {
            _screenshotMenuItem.Text = $"AI 多截图 ({_config.ScreenshotHotkey})";
        }

        if (_drawerMenuItem is not null)
        {
            _drawerMenuItem.Text = $"智能收藏 / 剪贴板 ({_config.DrawerHotkey})";
        }
    }

    private void CleanupRuntime()
    {
        if (_cleanedUp)
        {
            return;
        }

        _cleanedUp = true;

        _smokeWatchdog?.Dispose();
        _smokeWatchdog = null;

        if (_idleRecycleTimer is not null)
        {
            _idleRecycleTimer.Stop();
            _idleRecycleTimer.Tick -= OnIdleRecycleTick;
            _idleRecycleTimer = null;
        }

        if (_cacheMaintenanceCts is not null)
        {
            try { _cacheMaintenanceCts.Cancel(); } catch { }
            _cacheMaintenanceCts.Dispose();
            _cacheMaintenanceCts = null;
        }

        if (_hotkeyManager is not null)
        {
            _hotkeyManager.Dispose();
            _hotkeyManager = null;
        }

        if (_clipboardListener is not null)
        {
            _clipboardListener.ClipboardCaptured -= OnClipboardCaptured;
            _clipboardListener.Dispose();
            _clipboardListener = null;
        }

        if (_overlayWindow is not null)
        {
            var overlay = _overlayWindow;
            _overlayWindow = null;
            overlay.ForceClose();
        }

        if (_bgmCaptureWindow is not null)
        {
            var bgmCapture = _bgmCaptureWindow;
            _bgmCaptureWindow = null;
            bgmCapture.ForceClose();
        }

        if (_drawerWindow is not null)
        {
            var drawer = _drawerWindow;
            _drawerWindow = null;
            drawer.ForceClose();
        }

        if (_catchUpIndexCts is not null)
        {
            try
            {
                _catchUpIndexCts.Cancel();
            }
            catch
            {
            }

            _catchUpIndexCts.Dispose();
            _catchUpIndexCts = null;
        }

        if (_vaultSemanticIndexer is not null)
        {
            var indexer = _vaultSemanticIndexer;
            _vaultSemanticIndexer = null;
            try
            {
                indexer.DisposeAsync().AsTask().Wait(TimeSpan.FromMilliseconds(1500));
            }
            catch
            {
                // Never block app exit on background indexer cleanup.
            }
        }

        if (_quickMenuWindow is not null)
        {
            var quickMenu = _quickMenuWindow;
            _quickMenuWindow = null;
            quickMenu.ForceClose();
        }

        if (_handleWindow is not null)
        {
            _handleWindow.Close();
            _handleWindow = null;
        }

        if (_aiWorkerClient is not null)
        {
            var workerClient = _aiWorkerClient;
            _aiWorkerClient = null;
            try
            {
                if (workerClient.CurrentWorkerPid is not null)
                {
                    Task.Run(async () =>
                    {
                        using var shutdownCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
                        try
                        {
                            await workerClient.ShutdownIfRunningAsync(shutdownCts.Token).ConfigureAwait(false);
                        }
                        catch
                        {
                            // Best-effort worker shutdown on exit.
                        }

                        await workerClient.DisposeAsync().ConfigureAwait(false);
                    }).Wait(TimeSpan.FromMilliseconds(2000));
                }
                else
                {
                    workerClient.DisposeAsync().AsTask().Wait(TimeSpan.FromMilliseconds(500));
                }
            }
            catch
            {
                // Never block app exit on worker cleanup.
            }
        }

        if (_llamaServerManager is not null)
        {
            var llamaManager = _llamaServerManager;
            _llamaServerManager = null;
            try
            {
                Task.Run(async () =>
                {
                    using var shutdownCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
                    try
                    {
                        await llamaManager.StopIfRunningAsync(shutdownCts.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Best-effort llama-server shutdown on exit.
                    }

                    await llamaManager.DisposeAsync().ConfigureAwait(false);
                }).Wait(TimeSpan.FromMilliseconds(2000));
            }
            catch
            {
                // Never block app exit on llama-server cleanup.
            }
        }

        _aiChatRouter = null;
        _aiChatProvider = null;
        _bgmRecognitionService = null;
        _vaultTextExtractor = null;
        _vaultEmbeddingStore = null;
        _bgmModelManager = null;
        _embeddingModelManager = null;

        _sharedHttpClient?.Dispose();
        _sharedHttpClient = null;

        if (_springAnimator is not null)
        {
            _springAnimator.Dispose();
            _springAnimator = null;
        }

        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }

        if (_trayMenu is not null)
        {
            _trayMenu.Dispose();
            _trayMenu = null;
        }

        _trayIconHandle?.Dispose();
        _trayIconHandle = null;

        if (_singleInstanceMutex is not null)
        {
            try
            {
                _singleInstanceMutex.ReleaseMutex();
            }
            catch
            {
            }

            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
        }
    }

    private void ScheduleBackgroundCacheMaintenance()
    {
        if (_paths is null)
        {
            return;
        }

        var paths = _paths;
        var cts = new CancellationTokenSource();
        _cacheMaintenanceCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), cts.Token).ConfigureAwait(false);
                if (!cts.Token.IsCancellationRequested)
                {
                    new CacheMaintenanceService(paths).RunMaintenance();
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                // Best-effort background cache governance.
            }
        }, cts.Token);
    }

    private void ScheduleSemanticCatchUpScan()
    {
        if (_config is not { SemanticIndexingEnabled: true } ||
            _embeddingModelManager is null ||
            !_embeddingModelManager.AreAllModelsPresent() ||
            _vaultSemanticIndexer is null)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _catchUpIndexCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(4), cts.Token).ConfigureAwait(false);
                if (!cts.Token.IsCancellationRequested && _vaultSemanticIndexer is { } indexer)
                {
                    await indexer.EnqueueAllPendingAsync(cts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Expected on shutdown.
            }
            catch
            {
                // Keep startup resilient against transient catch-up errors.
            }
        }, cts.Token);
    }

    private async Task<string?> RunSilentBackgroundImageOcrAsync(byte[] imageBytes, CancellationToken ct)
    {
        if (_aiWorkerClient is null || _ocrModelManager is null || !_ocrModelManager.AreAllModelsPresent())
        {
            return null;
        }

        try
        {
            using var stream = new MemoryStream(imageBytes, writable: false);
            var decoder = BitmapDecoder.Create(
                stream,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0)
            {
                return null;
            }

            BitmapSource source = decoder.Frames[0];
            if (source.Format != PixelFormats.Bgra32)
            {
                var converted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
                converted.Freeze();
                source = converted;
            }

            int width = source.PixelWidth;
            int height = source.PixelHeight;
            if (width <= 0 || height <= 0)
            {
                return null;
            }

            int stride = checked(width * 4);
            var pixels = GC.AllocateUninitializedArray<byte>(checked(stride * height));
            source.CopyPixels(pixels, stride, 0);

            // Background Smart Shelf image OCR must NEVER wake RTX 5060.
            var result = await _aiWorkerClient.RunOcrAsync(
                pixels,
                width,
                height,
                stride,
                OcrDevicePreference.IntelArc140T,
                ct).ConfigureAwait(false);

            return OcrPostProcessor.ExtractTextInRegion(result, new OcrNormalizedRect(0, 0, 1, 1));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static Drawing.Icon CreateTrayIconBitmap()
    {
        using var bmp = new Drawing.Bitmap(16, 16);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Drawing.Color.Transparent);

            using var bgBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(255, 37, 99, 235));
            g.FillEllipse(bgBrush, 1, 1, 14, 14);

            using var barBrush = new Drawing.SolidBrush(Drawing.Color.White);
            g.FillRectangle(barBrush, 10, 4, 2, 8);
        }

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var temp = Drawing.Icon.FromHandle(hIcon);
            return (Drawing.Icon)temp.Clone();
        }
        finally
        {
            _ = NativeMethods.DestroyIcon(hIcon);
        }
    }

    private static CliOptions ParseArgs(string[] args)
    {
        string? explicitRootDir = null;
        bool isSmokeTest = false;

        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg.Equals("--smoke-test", StringComparison.OrdinalIgnoreCase))
            {
                isSmokeTest = true;
            }
            else if (arg.Equals("--root", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                explicitRootDir = args[++i];
            }
            else if (arg.StartsWith("--root=", StringComparison.OrdinalIgnoreCase))
            {
                explicitRootDir = arg["--root=".Length..];
            }
        }

        return new CliOptions(explicitRootDir, isSmokeTest);
    }

    private sealed record CliOptions(string? ExplicitRootDir, bool IsSmokeTest);
}

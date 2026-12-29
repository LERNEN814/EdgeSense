using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using EdgeSense.Core.Ai;
using EdgeSense.Core.Audio;
using EdgeSense.Core.Clipboard;
using EdgeSense.Core.Config;
using EdgeSense.Core.Ipc;
using EdgeSense.Core.Motion;
using EdgeSense.Core.Ocr;
using EdgeSense.Core.Paths;
using EdgeSense.Core.Semantic;
using EdgeSense.Core.Vault;
using EdgeSense.Shell.Capture;
using EdgeSense.Shell.Interop;
using EdgeSense.Shell.Motion;
using WinForms = System.Windows.Forms;

namespace EdgeSense.Shell.Windows;

public enum DrawerTab
{
    SmartShelf,
    Clipboard,
    AiAssistant,
    Settings
}

public partial class DrawerWindow : Window
{
    private const double DrawerWidthDip = 404.0;
    private const double DrawerMarginDip = 12.0;
    private const double SlideOffsetDip = 42.0;
    private const string SlideChannelKey = "Drawer.Slide";
    private const string SecretMaskSentinel = "••••••••••••";

    private readonly EdgeSenseConfig _config;
    private readonly ConfigStore _configStore;
    private readonly EdgeSensePaths _paths;
    private readonly VaultService _vaultService;
    private readonly ClipboardCoordinator _clipboardCoordinator;
    private readonly Win32ClipboardListener _clipboardListener;
    private readonly SpringAnimator _animator;
    private readonly GlobalHotkeyManager _hotkeyManager;
    private readonly Func<IntPtr> _getHotkeyHwnd;
    private readonly AiWorkerClient _aiWorkerClient;
    private readonly AiChatRouter _aiChatRouter;
    private readonly OcrModelManager _ocrModelManager;
    private readonly LocalLlmAssetManager _localLlmAssetManager;
    private readonly LlamaServerManager _llamaServerManager;
    private readonly BgmModelManager _bgmModelManager;
    private readonly EmbeddingModelManager _embeddingModelManager;
    private readonly VaultEmbeddingStore _vaultEmbeddingStore;
    private readonly VaultSemanticIndexer _vaultSemanticIndexer;
    private readonly Action<long>? _onVaultItemCreated;

    private readonly ObservableCollection<VaultCardViewModel> _vaultItems = new();
    private readonly ObservableCollection<ClipboardCardViewModel> _clipboardItems = new();
    private readonly DispatcherTimer _vaultSearchDebounce;
    private readonly DispatcherTimer _clipboardSearchDebounce;
    private readonly DispatcherTimer _statusClearTimer;

    private CancellationTokenSource? _vaultSearchCts;
    private CancellationTokenSource? _clipboardSearchCts;
    private CancellationTokenSource? _ocrDownloadCts;
    private CancellationTokenSource? _localLlmDownloadCts;
    private CancellationTokenSource? _bgmModelDownloadCts;
    private CancellationTokenSource? _embeddingModelDownloadCts;

    private static readonly IReadOnlyList<WebSearchEngineChoice> WebSearchEngineChoices =
    [
        new(WebSearchEngine.Bing, "Bing（必应）"),
        new(WebSearchEngine.Google, "Google"),
        new(WebSearchEngine.Baidu, "Baidu（百度）")
    ];

    private static readonly IReadOnlyList<OcrDeviceChoice> OcrDeviceChoices =
    [
        new(OcrDevicePreference.Auto, "自动（推荐：静音优先 Arc 140T）"),
        new(OcrDevicePreference.AcRtx5060BatteryArc, "插电 RTX 5060 / 离电 Arc 140T"),
        new(OcrDevicePreference.ForceRtx5060, "强制 RTX 5060 (最快)"),
        new(OcrDevicePreference.IntelArc140T, "仅 Intel Arc 140T (省电静音)"),
        new(OcrDevicePreference.Cpu, "仅 CPU")
    ];

    private static readonly IReadOnlyList<ContextSizeChoice> ContextSizeChoices =
    [
        new(4096, "4096 tokens (省显存)"),
        new(8192, "8192 tokens (推荐)"),
        new(12288, "12288 tokens (长上下文)")
    ];

    private static readonly IReadOnlyList<LocalLlmBackendChoice> LocalLlmBackendChoices =
    [
        new(LocalLlmBackend.Auto, "自动 (推荐 CUDA 13.5)"),
        new(LocalLlmBackend.Cuda, "CUDA (RTX 5060)"),
        new(LocalLlmBackend.Vulkan, "Vulkan"),
        new(LocalLlmBackend.Cpu, "CPU")
    ];

    private static readonly IReadOnlyList<EmbeddingDeviceChoice> EmbeddingDeviceChoices =
    [
        new(EmbeddingDevicePreference.AutoNpuFirst, "自动（首选 Intel NPU，其次 Arc 核显）"),
        new(EmbeddingDevicePreference.IntelArc140T, "Intel Arc 140T"),
        new(EmbeddingDevicePreference.Cpu, "仅 CPU")
    ];

    private readonly DrawerSessionState _sessionState;
    private readonly CacheMaintenanceService _cacheMaintenanceService;
    private readonly AsyncThumbnailCache _thumbnailCache = new(capacity: 64);

    private MonitorLayoutHelper.ResolvedMonitorLayout? _activeLayout;
    private PhysicalDrawerAnchor _drawerAnchor;
    private IntPtr _cachedHwnd;
    private double _currentSlideOffsetDip;
    private bool _isClosingHide;
    private bool _allowClose;
    private int _suppressDeactivateDepth;

    private DrawerTab _activeTab = DrawerTab.SmartShelf;
    private long? _expandedClipboardId;

    private Point _dragStartPoint;
    private VaultItem? _dragCandidateItem;
    private bool _isDraggingOut;

    private bool _isPopulatingSettings;
    private readonly DrawerSettingsGuard _settingsGuard = new();
    private bool _cloudApiKeyDirty;
    private bool _imageHostApiKeyDirty;
    private bool _bgmApiKeyDirty;
    private CancellationTokenSource? _vaultThumbCts;
    private CancellationTokenSource? _clipboardThumbCts;

    public DrawerWindow(
        EdgeSenseConfig config,
        ConfigStore configStore,
        EdgeSensePaths paths,
        VaultService vaultService,
        ClipboardCoordinator clipboardCoordinator,
        Win32ClipboardListener clipboardListener,
        SpringAnimator animator,
        GlobalHotkeyManager hotkeyManager,
        Func<IntPtr> getHotkeyHwnd,
        AiWorkerClient aiWorkerClient,
        AiChatRouter aiChatRouter,
        OcrModelManager ocrModelManager,
        LocalLlmAssetManager localLlmAssetManager,
        LlamaServerManager llamaServerManager,
        BgmModelManager bgmModelManager,
        EmbeddingModelManager embeddingModelManager,
        VaultEmbeddingStore vaultEmbeddingStore,
        VaultSemanticIndexer vaultSemanticIndexer,
        Action<long>? onVaultItemCreated = null,
        DrawerSessionState? sessionState = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(configStore);
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(vaultService);
        ArgumentNullException.ThrowIfNull(clipboardCoordinator);
        ArgumentNullException.ThrowIfNull(clipboardListener);
        ArgumentNullException.ThrowIfNull(animator);
        ArgumentNullException.ThrowIfNull(hotkeyManager);
        ArgumentNullException.ThrowIfNull(getHotkeyHwnd);
        ArgumentNullException.ThrowIfNull(aiWorkerClient);
        ArgumentNullException.ThrowIfNull(aiChatRouter);
        ArgumentNullException.ThrowIfNull(ocrModelManager);
        ArgumentNullException.ThrowIfNull(localLlmAssetManager);
        ArgumentNullException.ThrowIfNull(llamaServerManager);
        ArgumentNullException.ThrowIfNull(bgmModelManager);
        ArgumentNullException.ThrowIfNull(embeddingModelManager);
        ArgumentNullException.ThrowIfNull(vaultEmbeddingStore);
        ArgumentNullException.ThrowIfNull(vaultSemanticIndexer);

        _config = config;
        _configStore = configStore;
        _paths = paths;
        _vaultService = vaultService;
        _clipboardCoordinator = clipboardCoordinator;
        _clipboardListener = clipboardListener;
        _animator = animator;
        _hotkeyManager = hotkeyManager;
        _getHotkeyHwnd = getHotkeyHwnd;
        _aiWorkerClient = aiWorkerClient;
        _aiChatRouter = aiChatRouter;
        _ocrModelManager = ocrModelManager;
        _localLlmAssetManager = localLlmAssetManager;
        _llamaServerManager = llamaServerManager;
        _bgmModelManager = bgmModelManager;
        _embeddingModelManager = embeddingModelManager;
        _vaultEmbeddingStore = vaultEmbeddingStore;
        _vaultSemanticIndexer = vaultSemanticIndexer;
        _onVaultItemCreated = onVaultItemCreated;
        _sessionState = sessionState ?? new DrawerSessionState();
        _cacheMaintenanceService = new CacheMaintenanceService(paths);
        _activeTab = _sessionState.ActiveTab;

        Win32Backdrop.ConfigureAcrylicWindowChrome(this);
        InitializeComponent();

        VaultItemsControl.ItemsSource = _vaultItems;
        ClipboardItemsControl.ItemsSource = _clipboardItems;

        WebSearchEngineCombo.ItemsSource = WebSearchEngineChoices;
        OcrDevicePreferenceCombo.ItemsSource = OcrDeviceChoices;
        BgmDevicePreferenceCombo.ItemsSource = OcrDeviceChoices;
        EmbeddingDevicePreferenceCombo.ItemsSource = EmbeddingDeviceChoices;
        LocalLlmContextSizeCombo.ItemsSource = ContextSizeChoices;
        LocalLlmBackendCombo.ItemsSource = LocalLlmBackendChoices;
        ImageSearchEngineCombo.ItemsSource = Enum.GetValues<VisualSearchEngine>();
        BgmFallbackCombo.ItemsSource = Enum.GetValues<BgmFallbackProvider>();

        SettingsPanel.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler(OnAnySettingsInputChanged));
        SettingsPanel.AddHandler(ToggleButton.CheckedEvent, new RoutedEventHandler(OnAnySettingsInputChanged));
        SettingsPanel.AddHandler(ToggleButton.UncheckedEvent, new RoutedEventHandler(OnAnySettingsInputChanged));
        SettingsPanel.AddHandler(Selector.SelectionChangedEvent, new SelectionChangedEventHandler(OnAnySettingsInputChanged));
        SettingsPanel.AddHandler(RangeBase.ValueChangedEvent, new RoutedPropertyChangedEventHandler<double>(OnAnySettingsInputChanged));

        HydrateAiAssistantFromSession();

        _vaultSemanticIndexer.ProgressChanged += OnSemanticIndexerProgressChanged;

        _vaultSearchDebounce = new DispatcherTimer(DispatcherPriority.Input, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(120)
        };
        _vaultSearchDebounce.Tick += (_, _) =>
        {
            _vaultSearchDebounce.Stop();
            _ = RefreshSmartShelfAsync();
        };

        _clipboardSearchDebounce = new DispatcherTimer(DispatcherPriority.Input, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(120)
        };
        _clipboardSearchDebounce.Tick += (_, _) =>
        {
            _clipboardSearchDebounce.Stop();
            _ = RefreshClipboardAsync();
        };

        _statusClearTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(3.2)
        };
        _statusClearTimer.Tick += (_, _) =>
        {
            _statusClearTimer.Stop();
            StatusBanner.Visibility = Visibility.Collapsed;
        };

        SourceInitialized += OnSourceInitialized;
        Deactivated += OnWindowDeactivated;
        PreviewKeyDown += OnPreviewKeyDown;
        Closing += OnWindowClosing;
        Closed += OnWindowClosed;
    }

    public event EventHandler? SettingsApplied;
    public event EventHandler? HandleResetRequested;
    public event EventHandler<IReadOnlyList<string>>? HotkeyConflictsDetected;
    public event EventHandler? SummarizeCurrentPageRequested;

    public DrawerTab ActiveTab => _activeTab;

    private bool HasAnyDirtySecret =>
        _cloudApiKeyDirty ||
        _imageHostApiKeyDirty ||
        _bgmApiKeyDirty;

    public bool IsBusyForIdleRecycle =>
        IsVisible ||
        _isAiStreaming ||
        _ocrDownloadCts is not null ||
        _localLlmDownloadCts is not null ||
        _bgmModelDownloadCts is not null ||
        _embeddingModelDownloadCts is not null ||
        _settingsGuard.IsDirty(HasAnyDirtySecret);

    public void ClearCachesForHide()
    {
        CancelAndDisposeCts(ref _vaultThumbCts);
        CancelAndDisposeCts(ref _clipboardThumbCts);
        _thumbnailCache.Clear();
        foreach (var item in _vaultItems)
        {
            item.Thumbnail = null;
            item.ThumbnailLoadRequested = false;
        }

        foreach (var item in _clipboardItems)
        {
            item.Thumbnail = null;
            item.ThumbnailLoadRequested = false;
        }
    }

    private MonitorLayoutHelper.ResolvedMonitorLayout ApplyResolvedLayout(MonitorLayoutHelper.ResolvedMonitorLayout layout)
    {
        _activeLayout = layout;
        var wa = layout.Screen.WorkingArea;
        _drawerAnchor = EdgeDockGeometry.ComputeDrawerPhysicalAnchor(
            wa.Left,
            wa.Top,
            layout.WorkAreaDip,
            layout.Scale,
            DrawerWidthDip,
            DrawerMarginDip);
        return layout;
    }

    public void OpenTab(DrawerTab tab)
    {
        _isClosingHide = false;
        SelectTab(tab);

        var layout = ApplyResolvedLayout(MonitorLayoutHelper.ResolveMonitor(_config.TargetMonitorDevice));

        if (!IsVisible)
        {
            _currentSlideOffsetDip = SlideOffsetDip;
            ContentRoot.Opacity = 0.25;
            MonitorLayoutHelper.PlaceWindowPhysical(
                this,
                layout,
                _drawerAnchor.RectDip with { Left = _drawerAnchor.RectDip.Left + _currentSlideOffsetDip });
            Show();
        }
        else
        {
            MonitorLayoutHelper.PlaceWindowPhysical(
                this,
                layout,
                _drawerAnchor.RectDip with { Left = _drawerAnchor.RectDip.Left + _currentSlideOffsetDip });
        }

        if (_cachedHwnd == IntPtr.Zero)
        {
            _cachedHwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        }

        Activate();

        _animator.AnimateTo(
            SlideChannelKey,
            _currentSlideOffsetDip,
            0.0,
            x =>
            {
                _currentSlideOffsetDip = x;
                if (IsVisible)
                {
                    if (_cachedHwnd != IntPtr.Zero)
                    {
                        MonitorLayoutHelper.MoveWindowFast(_cachedHwnd, _drawerAnchor.SlideLeftPx(x), _drawerAnchor.BaseTopPx);
                    }
                    else if (_activeLayout is not null)
                    {
                        MonitorLayoutHelper.PlaceWindowPhysical(
                            this,
                            _activeLayout,
                            _drawerAnchor.RectDip with { Left = _drawerAnchor.RectDip.Left + x });
                    }

                    double progress = 1.0 - Math.Clamp(Math.Abs(x) / SlideOffsetDip, 0.0, 1.0);
                    ContentRoot.Opacity = 0.25 + 0.75 * progress;
                }
            },
            SpringPresets.SnappyOpen,
            onSettled: () => ContentRoot.Opacity = 1.0);
    }

    public void Toggle()
    {
        if (IsVisible && !_isClosingHide)
        {
            CloseSmoothly();
        }
        else
        {
            OpenTab(_activeTab);
        }
    }

    public void CloseSmoothly()
    {
        if (!IsVisible || _isClosingHide)
        {
            return;
        }

        _isClosingHide = true;
        _dragCandidateItem = null;
        CancelAiAssistantWork();
        SyncAiAssistantToSession();

        _animator.AnimateTo(
            SlideChannelKey,
            _currentSlideOffsetDip,
            SlideOffsetDip,
            x =>
            {
                _currentSlideOffsetDip = x;
                if (IsVisible)
                {
                    if (_cachedHwnd != IntPtr.Zero)
                    {
                        MonitorLayoutHelper.MoveWindowFast(_cachedHwnd, _drawerAnchor.SlideLeftPx(x), _drawerAnchor.BaseTopPx);
                    }
                    else if (_activeLayout is not null)
                    {
                        MonitorLayoutHelper.PlaceWindowPhysical(
                            this,
                            _activeLayout,
                            _drawerAnchor.RectDip with { Left = _drawerAnchor.RectDip.Left + x });
                    }

                    double progress = 1.0 - Math.Clamp(Math.Abs(x) / SlideOffsetDip, 0.0, 1.0);
                    ContentRoot.Opacity = Math.Clamp(progress, 0.0, 1.0);
                }
            },
            SpringPresets.CrispClose,
            onSettled: () =>
            {
                if (_isClosingHide)
                {
                    Hide();
                    ContentRoot.Opacity = 1.0;
                    _isClosingHide = false;
                    ClearCachesForHide();
                }
            });
    }

    public void CloseImmediately()
    {
        _animator.Cancel(SlideChannelKey);
        _isClosingHide = false;
        _dragCandidateItem = null;
        CancelAiAssistantWork();
        if (IsVisible)
        {
            Hide();
        }
    }

    public void ForceClose()
    {
        _allowClose = true;
        CancelAiAssistantWork();
        RequestCancel(_ocrDownloadCts);
        RequestCancel(_localLlmDownloadCts);
        RequestCancel(_bgmModelDownloadCts);
        RequestCancel(_embeddingModelDownloadCts);
        Close();
    }

    public void NotifyVaultUpdated()
    {
        if (IsVisible && _activeTab == DrawerTab.SmartShelf)
        {
            _ = RefreshSmartShelfAsync();
        }
    }

    public void NotifyClipboardUpdated()
    {
        if (IsVisible && _activeTab == DrawerTab.Clipboard && _expandedClipboardId is null)
        {
            _ = RefreshClipboardAsync();
        }
    }

    private void SelectTab(DrawerTab tab)
    {
        _activeTab = tab;
        _sessionState.ActiveTab = tab;

        SmartShelfPanel.Visibility = tab == DrawerTab.SmartShelf ? Visibility.Visible : Visibility.Collapsed;
        ClipboardPanel.Visibility = tab == DrawerTab.Clipboard ? Visibility.Visible : Visibility.Collapsed;
        AiAssistantPanel.Visibility = tab == DrawerTab.AiAssistant ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanel.Visibility = tab == DrawerTab.Settings ? Visibility.Visible : Visibility.Collapsed;

        ApplyTabButtonStyle(SmartShelfTabButton, tab == DrawerTab.SmartShelf);
        ApplyTabButtonStyle(ClipboardTabButton, tab == DrawerTab.Clipboard);
        ApplyTabButtonStyle(AiAssistantTabButton, tab == DrawerTab.AiAssistant);
        ApplyTabButtonStyle(SettingsTabButton, tab == DrawerTab.Settings);

        HeaderSubtitleText.Text = tab switch
        {
            DrawerTab.SmartShelf => " · 智能收藏",
            DrawerTab.Clipboard => " · 可编辑剪贴板",
            DrawerTab.AiAssistant => " · AI 助手",
            DrawerTab.Settings => " · 设置",
            _ => string.Empty
        };

        switch (tab)
        {
            case DrawerTab.SmartShelf:
                _ = RefreshSmartShelfAsync();
                break;
            case DrawerTab.Clipboard:
                _ = RefreshClipboardAsync();
                break;
            case DrawerTab.AiAssistant:
                break;
            case DrawerTab.Settings:
                if (_settingsGuard.ShouldRepopulateOnTabOpen(HasAnyDirtySecret))
                {
                    PopulateSettingsUi();
                }
                else
                {
                    RefreshCacheSizeReadout();
                    _ = UpdateEmbeddingIndexStatusUiAsync();
                }
                break;
        }
    }

    private void ApplyTabButtonStyle(Button button, bool isActive)
    {
        if (isActive)
        {
            button.Background = (Brush)FindResource("AccentButtonBgBrush");
            button.BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, 0x93, 0xC5, 0xFD));
            button.Foreground = (Brush)FindResource("TextPrimaryBrush");
        }
        else
        {
            button.Background = Brushes.Transparent;
            button.BorderBrush = Brushes.Transparent;
            button.Foreground = (Brush)FindResource("TextSecondaryBrush");
        }
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _cachedHwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        Win32Backdrop.ApplyAcrylic(this, darkTheme: true);
        Win32Backdrop.SetNoActivate(this, noActivate: false);
        if (_activeLayout is not null)
        {
            MonitorLayoutHelper.PlaceWindowPhysical(
                this,
                _activeLayout,
                _drawerAnchor.RectDip with { Left = _drawerAnchor.RectDip.Left + _currentSlideOffsetDip });
        }
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (_suppressDeactivateDepth > 0)
        {
            return;
        }

        CloseSmoothly();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
        {
            return;
        }

        if (_activeTab == DrawerTab.Clipboard && _expandedClipboardId is long expandedId)
        {
            var expandedCard = _clipboardItems.FirstOrDefault(c => c.Entry.Id == expandedId);
            if (expandedCard is not null && expandedCard.IsExpanded)
            {
                expandedCard.IsExpanded = false;
                _expandedClipboardId = null;
                e.Handled = true;
                return;
            }
        }

        e.Handled = true;
        CloseSmoothly();
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        CancelAiAssistantWork();
        RequestCancel(_ocrDownloadCts);
        RequestCancel(_localLlmDownloadCts);
        RequestCancel(_bgmModelDownloadCts);
        RequestCancel(_embeddingModelDownloadCts);

        if (!_allowClose)
        {
            e.Cancel = true;
            CloseImmediately();
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        SyncAiAssistantToSession();
        ClearCachesForHide();
        _vaultSemanticIndexer.ProgressChanged -= OnSemanticIndexerProgressChanged;
        _animator.Cancel(SlideChannelKey);
        _vaultSearchDebounce.Stop();
        _clipboardSearchDebounce.Stop();
        _statusClearTimer.Stop();
        CancelAiAssistantWork();
        RequestCancel(_ocrDownloadCts);
        RequestCancel(_localLlmDownloadCts);
        RequestCancel(_bgmModelDownloadCts);
        RequestCancel(_embeddingModelDownloadCts);
        _vaultSearchCts?.Cancel();
        _vaultSearchCts?.Dispose();
        _clipboardSearchCts?.Cancel();
        _clipboardSearchCts?.Dispose();
    }

    private void OnCloseButtonClick(object sender, RoutedEventArgs e) => CloseSmoothly();

    private void OnSmartShelfTabClick(object sender, RoutedEventArgs e) => SelectTab(DrawerTab.SmartShelf);

    private void OnClipboardTabClick(object sender, RoutedEventArgs e) => SelectTab(DrawerTab.Clipboard);

    private void OnAiAssistantTabClick(object sender, RoutedEventArgs e) => SelectTab(DrawerTab.AiAssistant);

    private void OnSettingsTabClick(object sender, RoutedEventArgs e) => SelectTab(DrawerTab.Settings);

    private void ShowStatus(string message, StatusSeverity severity = StatusSeverity.Info)
    {
        StatusBannerText.Text = message;
        StatusBanner.Background = severity switch
        {
            StatusSeverity.Success => (Brush)FindResource("SuccessBgBrush"),
            StatusSeverity.Warning => (Brush)FindResource("WarningBgBrush"),
            StatusSeverity.Error => (Brush)FindResource("DangerBgBrush"),
            _ => new SolidColorBrush(Color.FromArgb(0x40, 0x25, 0x63, 0xEB))
        };
        StatusBanner.BorderBrush = severity switch
        {
            StatusSeverity.Success => (Brush)FindResource("SuccessGreenBrush"),
            StatusSeverity.Warning => (Brush)FindResource("WarningAmberBrush"),
            StatusSeverity.Error => (Brush)FindResource("DangerRedBrush"),
            _ => new SolidColorBrush(Color.FromArgb(0x66, 0x60, 0xA5, 0xFA))
        };
        StatusBanner.Visibility = Visibility.Visible;

        _statusClearTimer.Stop();
        _statusClearTimer.Start();
    }

    // ==================== TAB 1: SMART SHELF ====================

    private void OnVaultSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        VaultClearSearchButton.Visibility = string.IsNullOrEmpty(VaultSearchBox.Text)
            ? Visibility.Collapsed
            : Visibility.Visible;
        _vaultSearchDebounce.Stop();
        _vaultSearchDebounce.Start();
    }

    private void OnVaultSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _vaultSearchDebounce.Stop();
            _ = RefreshSmartShelfAsync();
        }
    }

    private void OnClearVaultSearchClick(object sender, RoutedEventArgs e)
    {
        VaultSearchBox.Text = string.Empty;
        _vaultSearchDebounce.Stop();
        _ = RefreshSmartShelfAsync();
    }

    private async Task RefreshSmartShelfAsync()
    {
        _vaultSearchCts?.Cancel();
        _vaultSearchCts?.Dispose();
        var cts = new CancellationTokenSource();
        _vaultSearchCts = cts;
        var ct = cts.Token;

        try
        {
            var query = VaultSearchBox.Text;
            var trimmedQuery = query?.Trim() ?? string.Empty;

            var items = await _vaultService.SearchAsync(query, ct);
            if (ct.IsCancellationRequested || !ReferenceEquals(_vaultSearchCts, cts))
            {
                return;
            }

            ApplyVaultCards(items.Select(static item => (item, VaultSearchMatchKind.Keyword)));
            _ = UpdateVaultSemanticStatusAsync(ct);

            if (trimmedQuery.Length >= 2 &&
                _config.SemanticIndexingEnabled &&
                _embeddingModelManager.AreAllModelsPresent())
            {
                try
                {
                    var stats = await _vaultEmbeddingStore.GetStatsAsync(EmbeddingModelManager.ModelId, ct);
                    if (stats.IndexedItems <= 0 || ct.IsCancellationRequested || !ReferenceEquals(_vaultSearchCts, cts))
                    {
                        return;
                    }

                    await Task.Delay(220, ct);
                    if (ct.IsCancellationRequested || !ReferenceEquals(_vaultSearchCts, cts))
                    {
                        return;
                    }

                    var embResult = await _aiWorkerClient.ComputeEmbeddingsAsync(
                        [trimmedQuery],
                        _config.EmbeddingDevicePreference,
                        isQuery: true,
                        ct);

                    if (ct.IsCancellationRequested ||
                        !ReferenceEquals(_vaultSearchCts, cts) ||
                        embResult.Vectors.Count == 0 ||
                        embResult.Vectors[0] is not { Length: > 0 } queryVec)
                    {
                        return;
                    }

                    var hybridHits = await _vaultService.SearchHybridAsync(
                        trimmedQuery,
                        queryVec,
                        _vaultEmbeddingStore,
                        minCosineThreshold: 0.40,
                        ct);

                    if (ct.IsCancellationRequested || !ReferenceEquals(_vaultSearchCts, cts))
                    {
                        return;
                    }

                    ApplyVaultCards(hybridHits.Select(static hit => (hit.Item, hit.MatchKind)));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // Search was superseded or cancelled cleanly.
                }
                catch
                {
                    // Keep instant FTS5 results intact if semantic query fails transiently.
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ShowStatus($"加载智能收藏失败：{ex.Message}", StatusSeverity.Error);
        }
    }

    private void ApplyVaultCards(IEnumerable<(VaultItem Item, VaultSearchMatchKind MatchKind)> entries)
    {
        CancelAndDisposeCts(ref _vaultThumbCts);
        var thumbCts = new CancellationTokenSource();
        _vaultThumbCts = thumbCts;

        _vaultItems.Clear();
        foreach (var (item, matchKind) in entries)
        {
            _vaultItems.Add(BuildVaultCard(item, matchKind));
        }

        VaultCountText.Text = $"{_vaultItems.Count} 项";
        VaultEmptyText.Visibility = _vaultItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void NotifyVaultItemCreated(long itemId)
    {
        _vaultSemanticIndexer.EnqueueItem(itemId);
        _onVaultItemCreated?.Invoke(itemId);
    }

    private VaultCardViewModel BuildVaultCard(
        VaultItem item,
        VaultSearchMatchKind matchKind = VaultSearchMatchKind.Keyword)
    {
        BitmapImage? thumbnail = null;
        string? thumbnailPath = null;
        if (item.Kind == VaultItemKind.Image && !item.IsMissing && !string.IsNullOrWhiteSpace(item.StoredRelativePath))
        {
            thumbnailPath = _paths.ResolveDataRelativePath(item.StoredRelativePath);
            _thumbnailCache.TryGet(thumbnailPath, out thumbnail);
        }

        string glyph = item.Kind switch
        {
            VaultItemKind.Image => "🖼",
            VaultItemKind.FileRef => item.IsLockedCopy ? "🔒" : "📄",
            VaultItemKind.Url => "🔗",
            VaultItemKind.Text => "📝",
            _ => "📦"
        };

        string kindLabel = item.Kind switch
        {
            VaultItemKind.Image => "图片",
            VaultItemKind.FileRef => item.IsLockedCopy ? "文件 · 已锁定副本" : "文件 · 外部引用",
            VaultItemKind.Url => "网址",
            VaultItemKind.Text => "文本",
            _ => "项目"
        };

        string sizePart = item.ByteSize > 0 ? $" · {FormatBytes(item.ByteSize)}" : string.Empty;
        string timePart = $" · {item.CreatedAtUtc.ToLocalTime():MM-dd HH:mm}";
        string metaSummary = kindLabel + sizePart + timePart;

        string? detailPreview = item.Kind switch
        {
            VaultItemKind.Url => item.Url,
            VaultItemKind.Text => item.TextContent,
            VaultItemKind.FileRef => item.ExternalSourcePath,
            _ => null
        };

        bool isSemanticMatch = matchKind is VaultSearchMatchKind.Semantic or VaultSearchMatchKind.Hybrid;
        string semanticMatchLabel = matchKind switch
        {
            VaultSearchMatchKind.Semantic => "语义匹配",
            VaultSearchMatchKind.Hybrid => "混合匹配",
            _ => string.Empty
        };

        var card = new VaultCardViewModel(
            item: item,
            title: item.Title,
            metaSummary: metaSummary,
            detailPreview: detailPreview ?? string.Empty,
            hasDetailPreview: !string.IsNullOrWhiteSpace(detailPreview),
            tagsDisplay: string.IsNullOrWhiteSpace(item.Tags) ? string.Empty : $"#{item.Tags}",
            hasTags: !string.IsNullOrWhiteSpace(item.Tags),
            kindGlyph: glyph,
            thumbnail: thumbnail,
            thumbnailPath: thumbnailPath,
            isMissing: item.IsMissing,
            canInteract: !item.IsMissing,
            canLockCopy: item.Kind == VaultItemKind.FileRef && !item.IsLockedCopy && !item.IsMissing,
            canRelocate: item.IsMissing && item.Kind == VaultItemKind.FileRef,
            isSemanticMatch: isSemanticMatch,
            semanticMatchLabel: semanticMatchLabel);

        return card;
    }

    private void OnVaultCardVisualAttached(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: VaultCardViewModel card })
        {
            EnsureVaultThumbnailLoaded(card);
        }
    }

    private void OnVaultCardVisualDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is VaultCardViewModel card)
        {
            EnsureVaultThumbnailLoaded(card);
        }
    }

    private void EnsureVaultThumbnailLoaded(VaultCardViewModel card)
    {
        if (card.Thumbnail is not null || card.ThumbnailLoadRequested || string.IsNullOrEmpty(card.ThumbnailPath))
        {
            return;
        }

        if (_thumbnailCache.TryGet(card.ThumbnailPath, out var cached) && cached is not null)
        {
            card.Thumbnail = cached;
            return;
        }

        var cts = _vaultThumbCts;
        if (cts is null || cts.IsCancellationRequested)
        {
            return;
        }

        card.ThumbnailLoadRequested = true;
        _ = LoadVaultThumbnailAsync(card, card.ThumbnailPath, cts.Token);
    }

    private async Task LoadVaultThumbnailAsync(VaultCardViewModel card, string fullPath, CancellationToken ct)
    {
        try
        {
            var bmp = await _thumbnailCache.LoadAsync(fullPath, ct);
            if (bmp is not null && !ct.IsCancellationRequested && _vaultItems.Contains(card))
            {
                card.Thumbnail = bmp;
            }
            else
            {
                card.ThumbnailLoadRequested = false;
            }
        }
        catch (OperationCanceledException)
        {
            card.ThumbnailLoadRequested = false;
        }
    }

    private void OnVaultDragEnter(object sender, DragEventArgs e)
    {
        if (_isDraggingOut)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        bool canDrop = OleDragDropHelper.CanAcceptDrop(e.Data);
        e.Effects = canDrop ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;

        if (canDrop)
        {
            VaultDropZoneBanner.Background = (Brush)FindResource("HandleDropGlowBrush");
            VaultDropHintText.Text = "📥 松手即可存入智能收藏";
        }
    }

    private void OnVaultDragOver(object sender, DragEventArgs e)
    {
        e.Effects = !_isDraggingOut && OleDragDropHelper.CanAcceptDrop(e.Data)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnVaultDragLeave(object sender, DragEventArgs e)
    {
        ResetVaultDropBanner();
    }

    private async void OnVaultDrop(object sender, DragEventArgs e)
    {
        ResetVaultDropBanner();
        if (_isDraggingOut || !OleDragDropHelper.CanAcceptDrop(e.Data))
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        e.Effects = DragDropEffects.Copy;
        e.Handled = true;

        try
        {
            var saved = await OleDragDropHelper.ExtractDroppedItemsAsync(e.Data, _vaultService);
            if (saved.Count > 0)
            {
                foreach (var item in saved)
                {
                    NotifyVaultItemCreated(item.Id);
                }

                ShowStatus($"已存入 {saved.Count} 项到智能收藏", StatusSeverity.Success);
                await RefreshSmartShelfAsync();
            }
        }
        catch (Exception ex)
        {
            ShowStatus($"拖入收藏失败：{ex.Message}", StatusSeverity.Error);
        }
    }

    private void ResetVaultDropBanner()
    {
        VaultDropZoneBanner.Background = new SolidColorBrush(Color.FromArgb(0x44, 0x16, 0x1B, 0x24));
        VaultDropHintText.Text = "📥 拖入文件/图片/链接到此存入 · 按住卡片可拖出到外部应用";
    }

    private void OnVaultCardPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (IsInteractiveDescendant(e.OriginalSource as DependencyObject, sender as DependencyObject))
        {
            _dragCandidateItem = null;
            return;
        }

        if (sender is FrameworkElement { DataContext: VaultCardViewModel card })
        {
            _dragStartPoint = e.GetPosition(this);
            _dragCandidateItem = card.Item;
        }
    }

    private void OnVaultCardPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragCandidateItem is null || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        var current = e.GetPosition(this);
        double dx = Math.Abs(current.X - _dragStartPoint.X);
        double dy = Math.Abs(current.Y - _dragStartPoint.Y);
        if (dx < Math.Max(6.0, SystemParameters.MinimumHorizontalDragDistance) &&
            dy < Math.Max(6.0, SystemParameters.MinimumVerticalDragDistance))
        {
            return;
        }

        var item = _dragCandidateItem;
        _dragCandidateItem = null;

        if (item.IsMissing)
        {
            ShowStatus("该条目文件已失效，无法拖出，请移除或恢复原文件", StatusSeverity.Warning);
            return;
        }

        var descriptor = _vaultService.PrepareDragOut(item);
        if (descriptor is null)
        {
            ShowStatus("无法准备拖出数据，请检查目标文件是否存在", StatusSeverity.Warning);
            return;
        }

        if (sender is DependencyObject dragSource)
        {
            _isDraggingOut = true;
            _suppressDeactivateDepth++;
            try
            {
                OleDragDropHelper.BeginDragOut(dragSource, descriptor);
            }
            catch (Exception ex)
            {
                ShowStatus($"拖出失败：{ex.Message}", StatusSeverity.Error);
            }
            finally
            {
                _isDraggingOut = false;
                _suppressDeactivateDepth--;
            }
        }
    }

    private void OnVaultCardPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _dragCandidateItem = null;
    }

    private async void OnVaultLockCopyButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: VaultCardViewModel card })
        {
            await LockVaultCopyAsync(card.Item);
        }
    }

    private async void OnVaultLockCopyMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: VaultCardViewModel card })
        {
            await LockVaultCopyAsync(card.Item);
        }
    }

    private async Task LockVaultCopyAsync(VaultItem item)
    {
        try
        {
            var locked = await _vaultService.LockCopyAsync(item.Id);
            NotifyVaultItemCreated(locked.Id);
            ShowStatus($"已将「{item.Title}」锁定副本到收藏库", StatusSeverity.Success);
            await RefreshSmartShelfAsync();
        }
        catch (Exception ex)
        {
            ShowStatus($"锁定副本失败：{ex.Message}", StatusSeverity.Error);
        }
    }

    private async void OnVaultRelocateButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: VaultCardViewModel card })
        {
            await RelocateVaultItemAsync(card.Item);
        }
    }

    private async void OnVaultRelocateMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: VaultCardViewModel card })
        {
            await RelocateVaultItemAsync(card.Item);
        }
    }

    private async Task RelocateVaultItemAsync(VaultItem item)
    {
        var existingDir = !string.IsNullOrWhiteSpace(item.ExternalSourcePath)
            ? Path.GetDirectoryName(item.ExternalSourcePath)
            : null;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = $"重定位文件：{item.Title}",
            Filter = "所有文件 (*.*)|*.*",
            FileName = Path.GetFileName(item.ExternalSourcePath ?? item.Title),
            InitialDirectory = !string.IsNullOrWhiteSpace(existingDir) && Directory.Exists(existingDir)
                ? existingDir
                : _paths.RootDir
        };

        string? selectedPath = null;
        _suppressDeactivateDepth++;
        try
        {
            if (dialog.ShowDialog(this) == true)
            {
                selectedPath = dialog.FileName;
            }
        }
        finally
        {
            _suppressDeactivateDepth--;
            if (IsVisible)
            {
                Activate();
            }
        }

        if (string.IsNullOrWhiteSpace(selectedPath))
        {
            return;
        }

        try
        {
            var relocated = await _vaultService.RelocateFileAsync(item.Id, selectedPath);
            await _vaultEmbeddingStore.InvalidateItemAsync(relocated.Id);
            NotifyVaultItemCreated(relocated.Id);
            ShowStatus($"已重定位为「{relocated.Title}」", StatusSeverity.Success);
            await RefreshSmartShelfAsync();
        }
        catch (Exception ex)
        {
            ShowStatus($"重定位失败：{ex.Message}", StatusSeverity.Error);
        }
    }

    private async void OnVaultCopyButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: VaultCardViewModel card })
        {
            await CopyVaultItemToClipboardAsync(card.Item);
        }
    }

    private async void OnVaultCopyMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: VaultCardViewModel card })
        {
            await CopyVaultItemToClipboardAsync(card.Item);
        }
    }

    private async Task CopyVaultItemToClipboardAsync(VaultItem item)
    {
        if (item.IsMissing)
        {
            ShowStatus("文件已失效，无法复制", StatusSeverity.Warning);
            return;
        }

        try
        {
            var descriptor = _vaultService.PrepareDragOut(item);
            if (descriptor is null)
            {
                ShowStatus("条目内容不可用", StatusSeverity.Warning);
                return;
            }

            switch (descriptor.Kind)
            {
                case VaultItemKind.Image when descriptor.FilePath is not null:
                    var imgBytes = await File.ReadAllBytesAsync(descriptor.FilePath);
                    await _clipboardListener.WriteImageWithSuppressionAsync(imgBytes);
                    break;
                case VaultItemKind.FileRef when descriptor.FilePath is not null:
                    await _clipboardListener.WriteFileDropListWithSuppressionAsync([descriptor.FilePath]);
                    break;
                case VaultItemKind.Url or VaultItemKind.Text when descriptor.TextOrUrl is not null:
                    await _clipboardListener.WriteTextWithSuppressionAsync(descriptor.TextOrUrl);
                    break;
            }

            ShowStatus($"已复制「{item.Title}」到剪贴板", StatusSeverity.Success);
        }
        catch (Exception ex)
        {
            ShowStatus($"复制失败：{ex.Message}", StatusSeverity.Error);
        }
    }

    private async void OnVaultDeleteButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: VaultCardViewModel card })
        {
            await DeleteVaultItemAsync(card.Item);
        }
    }

    private async void OnVaultDeleteMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: VaultCardViewModel card })
        {
            await DeleteVaultItemAsync(card.Item);
        }
    }

    private async Task DeleteVaultItemAsync(VaultItem item)
    {
        try
        {
            await _vaultService.DeleteAsync(item.Id);
            ShowStatus($"已从收藏库移除「{item.Title}」", StatusSeverity.Info);
            await RefreshSmartShelfAsync();
        }
        catch (Exception ex)
        {
            ShowStatus($"删除失败：{ex.Message}", StatusSeverity.Error);
        }
    }

    // ==================== TAB 2: EDITABLE CLIPBOARD ====================

    private void OnClipboardSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        ClipboardClearSearchButton.Visibility = string.IsNullOrEmpty(ClipboardSearchBox.Text)
            ? Visibility.Collapsed
            : Visibility.Visible;
        _clipboardSearchDebounce.Stop();
        _clipboardSearchDebounce.Start();
    }

    private void OnClipboardSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _clipboardSearchDebounce.Stop();
            _ = RefreshClipboardAsync();
        }
    }

    private void OnClearClipboardSearchClick(object sender, RoutedEventArgs e)
    {
        ClipboardSearchBox.Text = string.Empty;
        _clipboardSearchDebounce.Stop();
        _ = RefreshClipboardAsync();
    }

    private async Task RefreshClipboardAsync()
    {
        _clipboardSearchCts?.Cancel();
        _clipboardSearchCts?.Dispose();
        var cts = new CancellationTokenSource();
        _clipboardSearchCts = cts;

        try
        {
            var entries = await _clipboardCoordinator.ListAsync(ClipboardSearchBox.Text, cts.Token);
            if (cts.IsCancellationRequested)
            {
                return;
            }

            CancelAndDisposeCts(ref _clipboardThumbCts);
            var thumbCts = new CancellationTokenSource();
            _clipboardThumbCts = thumbCts;

            bool expandedStillPresent = false;
            _clipboardItems.Clear();
            foreach (var entry in entries)
            {
                bool expanded = entry.Kind == ClipboardKind.Text && _expandedClipboardId == entry.Id;
                if (expanded)
                {
                    expandedStillPresent = true;
                }

                _clipboardItems.Add(BuildClipboardCard(entry, expanded));
            }

            if (_expandedClipboardId is not null && !expandedStillPresent)
            {
                _expandedClipboardId = null;
            }

            ClipboardCountText.Text = $"{entries.Count} 条";
            ClipboardEmptyText.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ShowStatus($"加载剪贴板历史失败：{ex.Message}", StatusSeverity.Error);
        }
    }

    private ClipboardCardViewModel BuildClipboardCard(ClipboardEntry entry, bool expanded)
    {
        BitmapImage? thumb = null;
        string? thumbnailPath = null;
        if (entry.Kind == ClipboardKind.Image && !string.IsNullOrWhiteSpace(entry.ImageRelativePath))
        {
            thumbnailPath = _paths.ResolveDataRelativePath(entry.ImageRelativePath);
            _thumbnailCache.TryGet(thumbnailPath, out thumb);
        }

        string fileSummary = entry.Kind == ClipboardKind.FileList
            ? string.Join(Environment.NewLine, entry.FilePaths.Take(4)) +
              (entry.FilePaths.Count > 4 ? $"{Environment.NewLine}... 共 {entry.FilePaths.Count} 个文件" : string.Empty)
            : string.Empty;

        return new ClipboardCardViewModel(
            entry,
            thumb,
            thumbnailPath,
            FormatBytes(entry.ImageSizeBytes),
            fileSummary,
            expanded);
    }

    private void OnClipboardCardVisualAttached(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ClipboardCardViewModel card })
        {
            EnsureClipboardThumbnailLoaded(card);
        }
    }

    private void OnClipboardCardVisualDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is ClipboardCardViewModel card)
        {
            EnsureClipboardThumbnailLoaded(card);
        }
    }

    private void EnsureClipboardThumbnailLoaded(ClipboardCardViewModel card)
    {
        if (card.Thumbnail is not null || card.ThumbnailLoadRequested || string.IsNullOrEmpty(card.ThumbnailPath))
        {
            return;
        }

        if (_thumbnailCache.TryGet(card.ThumbnailPath, out var cached) && cached is not null)
        {
            card.Thumbnail = cached;
            return;
        }

        var cts = _clipboardThumbCts;
        if (cts is null || cts.IsCancellationRequested)
        {
            return;
        }

        card.ThumbnailLoadRequested = true;
        _ = LoadClipboardThumbnailAsync(card, card.ThumbnailPath, cts.Token);
    }

    private async Task LoadClipboardThumbnailAsync(ClipboardCardViewModel card, string fullPath, CancellationToken ct)
    {
        try
        {
            var bmp = await _thumbnailCache.LoadAsync(fullPath, ct);
            if (bmp is not null && !ct.IsCancellationRequested && _clipboardItems.Contains(card))
            {
                card.Thumbnail = bmp;
            }
            else
            {
                card.ThumbnailLoadRequested = false;
            }
        }
        catch (OperationCanceledException)
        {
            card.ThumbnailLoadRequested = false;
        }
    }

    private void OnClipboardCardClick(object sender, MouseButtonEventArgs e)
    {
        if (IsInteractiveDescendant(e.OriginalSource as DependencyObject, sender as DependencyObject))
        {
            return;
        }

        if (sender is not FrameworkElement { DataContext: ClipboardCardViewModel card })
        {
            return;
        }

        if (!card.IsText)
        {
            return;
        }

        if (card.IsExpanded)
        {
            card.IsExpanded = false;
            _expandedClipboardId = null;
        }
        else
        {
            foreach (var other in _clipboardItems)
            {
                if (!ReferenceEquals(other, card) && other.IsExpanded)
                {
                    other.IsExpanded = false;
                }
            }

            card.EditText = card.Entry.TextContent ?? card.Entry.ContentPreview;
            card.IsExpanded = true;
            _expandedClipboardId = card.Entry.Id;
        }
    }

    private void OnClipboardCollapseEditorClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ClipboardCardViewModel card })
        {
            card.IsExpanded = false;
            if (_expandedClipboardId == card.Entry.Id)
            {
                _expandedClipboardId = null;
            }
        }
    }

    private async void OnClipboardSaveAndCopyClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ClipboardCardViewModel card })
        {
            return;
        }

        try
        {
            var updated = await _clipboardCoordinator.EditTextAsync(
                card.Entry.Id,
                card.EditText,
                stripFormatting: false);

            var textToCopy = updated?.TextContent ?? card.EditText;
            await _clipboardListener.WriteTextWithSuppressionAsync(textToCopy);
            _expandedClipboardId = card.Entry.Id;
            ShowStatus("已保存修改并写入剪贴板", StatusSeverity.Success);
            await RefreshClipboardAsync();
        }
        catch (Exception ex)
        {
            ShowStatus($"保存并复制失败：{ex.Message}", StatusSeverity.Error);
        }
    }

    private async void OnClipboardStripFormattingClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ClipboardCardViewModel card })
        {
            return;
        }

        try
        {
            var updated = await _clipboardCoordinator.EditTextAsync(
                card.Entry.Id,
                card.EditText,
                stripFormatting: true);

            if (updated?.TextContent is not null)
            {
                card.EditText = updated.TextContent;
            }

            _expandedClipboardId = card.Entry.Id;
            ShowStatus("已去格式（保留换行）并保存", StatusSeverity.Success);
            await RefreshClipboardAsync();
        }
        catch (Exception ex)
        {
            ShowStatus($"去格式失败：{ex.Message}", StatusSeverity.Error);
        }
    }

    private async void OnClipboardPinClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ClipboardCardViewModel card })
        {
            return;
        }

        try
        {
            bool nextPin = !card.IsPinned;
            await _clipboardCoordinator.SetPinnedAsync(card.Entry.Id, nextPin);
            ShowStatus(nextPin ? "已置顶该剪贴板条目" : "已取消置顶", StatusSeverity.Info);
            await RefreshClipboardAsync();
        }
        catch (Exception ex)
        {
            ShowStatus($"置顶操作失败：{ex.Message}", StatusSeverity.Error);
        }
    }

    private async void OnClipboardPromoteClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ClipboardCardViewModel card })
        {
            return;
        }

        try
        {
            var promoted = await _vaultService.PromoteFromClipboardAsync(card.Entry);
            NotifyVaultItemCreated(promoted.Id);
            ShowStatus("已转存到智能收藏", StatusSeverity.Success);
        }
        catch (Exception ex)
        {
            ShowStatus($"转存收藏失败：{ex.Message}", StatusSeverity.Error);
        }
    }

    private async void OnClipboardDeleteClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ClipboardCardViewModel card })
        {
            return;
        }

        try
        {
            await _clipboardCoordinator.DeleteAsync(card.Entry.Id);
            if (_expandedClipboardId == card.Entry.Id)
            {
                _expandedClipboardId = null;
            }

            ShowStatus("已删除剪贴板条目", StatusSeverity.Info);
            await RefreshClipboardAsync();
        }
        catch (Exception ex)
        {
            ShowStatus($"删除失败：{ex.Message}", StatusSeverity.Error);
        }
    }

    private async void OnClipboardCopyNonTextClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ClipboardCardViewModel card })
        {
            return;
        }

        try
        {
            if (card.IsImage)
            {
                if (string.IsNullOrWhiteSpace(card.Entry.ImageRelativePath))
                {
                    ShowStatus("图片路径无效", StatusSeverity.Warning);
                    return;
                }

                var fullPath = _paths.ResolveDataRelativePath(card.Entry.ImageRelativePath);
                if (!File.Exists(fullPath))
                {
                    ShowStatus("缓存图片文件不存在", StatusSeverity.Warning);
                    return;
                }

                var bytes = await File.ReadAllBytesAsync(fullPath);
                await _clipboardListener.WriteImageWithSuppressionAsync(bytes);
                ShowStatus("已复制图片到剪贴板", StatusSeverity.Success);
            }
            else if (card.IsFileList)
            {
                await _clipboardListener.WriteFileDropListWithSuppressionAsync(card.Entry.FilePaths);
                ShowStatus("已复制文件列表到剪贴板", StatusSeverity.Success);
            }
        }
        catch (Exception ex)
        {
            ShowStatus($"写回剪贴板失败：{ex.Message}", StatusSeverity.Error);
        }
    }

    // ==================== TAB 3: SETTINGS ====================

    private void PopulateSettingsUi(bool preserveHotkeyInputs = false, bool preserveHotkeyStatus = false)
    {
        _isPopulatingSettings = true;
        try
        {
            HybridModeRadio.IsChecked = _config.AiMode == AiMode.Hybrid;
            LocalOnlyModeRadio.IsChecked = _config.AiMode == AiMode.LocalOnly;

            HoverDwellSlider.Value = Math.Clamp(_config.HoverDwellMs, 0, 500);
            HoverDwellValueText.Text = $"{(int)HoverDwellSlider.Value} ms";
            HideFullscreenCheckBox.IsChecked = _config.HideHandleInFullscreen;

            PopulateMonitorSelector();

            if (!preserveHotkeyInputs)
            {
                ScreenshotHotkeyBox.Text = _config.ScreenshotHotkey;
                DrawerHotkeyBox.Text = _config.DrawerHotkey;
            }

            if (!preserveHotkeyStatus)
            {
                HotkeyStatusText.Text = string.Empty;
            }

            CloudApiEnabledCheckBox.IsChecked = _config.CloudApiEnabled;
            FallbackToLocalOnCloudErrorCheckBox.IsChecked = _config.FallbackToLocalOnCloudError;
            CloudBaseUrlBox.Text = _config.CloudBaseUrl;
            CloudModelBox.Text = _config.CloudModel;
            CloudVisionCheckBox.IsChecked = _config.CloudVisionEnabled;

            LocalGgufPathBox.Text = _config.LocalGgufPath;
            LocalMmprojPathBox.Text = _config.LocalMmprojPath;
            LocalVisionCheckBox.IsChecked = _config.LocalVisionEnabled;
            LocalLlmContextSizeCombo.SelectedItem =
                ContextSizeChoices.MinBy(c => Math.Abs(c.Value - _config.LocalLlmContextSize)) ?? ContextSizeChoices[1];
            LocalLlmBackendCombo.SelectedItem =
                LocalLlmBackendChoices.FirstOrDefault(c => c.Value == _config.LocalLlmBackend) ?? LocalLlmBackendChoices[0];
            AiIdleTimeoutBox.Text = _config.AiWorkerIdleTimeoutSeconds.ToString(CultureInfo.InvariantCulture);

            OcrDevicePreferenceCombo.SelectedItem =
                OcrDeviceChoices.FirstOrDefault(c => c.Value == _config.OcrDevicePreference) ?? OcrDeviceChoices[0];
            BgmVocalSeparationCheckBox.IsChecked = _config.BgmVocalSeparationEnabled;
            BgmDevicePreferenceCombo.SelectedItem =
                OcrDeviceChoices.FirstOrDefault(c => c.Value == _config.BgmDevicePreference) ?? OcrDeviceChoices[0];
            BgmCaptureDurationBox.Text = _config.BgmCaptureDurationSeconds.ToString(CultureInfo.InvariantCulture);
            BgmAcrHostBox.Text = _config.BgmAcrHost;
            BgmAcrAccessKeyBox.Text = _config.BgmAcrAccessKey;

            SemanticIndexingEnabledCheckBox.IsChecked = _config.SemanticIndexingEnabled;
            EmbeddingDevicePreferenceCombo.SelectedItem =
                EmbeddingDeviceChoices.FirstOrDefault(c => c.Value == _config.EmbeddingDevicePreference) ?? EmbeddingDeviceChoices[0];

            WebSearchEngineCombo.SelectedItem =
                WebSearchEngineChoices.FirstOrDefault(c => c.Value == _config.WebSearchEngine) ?? WebSearchEngineChoices[0];
            ImageSearchEngineCombo.SelectedItem = _config.ImageSearchEngine;
            ImageHostExpirationBox.Text = _config.ImageHostExpirationSeconds.ToString(CultureInfo.InvariantCulture);
            BgmFallbackCombo.SelectedItem = _config.BgmFallbackProvider;
            UpdateBgmFallbackInputsUi();

            LoadSecretMask(CloudApiKeyBox, CloudApiKeyBadge, _config.EncryptedCloudApiKey, ref _cloudApiKeyDirty);
            LoadSecretMask(ImageHostApiKeyBox, ImageHostApiKeyBadge, _config.EncryptedImageHostApiKey, ref _imageHostApiKeyDirty);
            LoadSecretMask(BgmApiKeyBox, BgmApiKeyBadge, _config.EncryptedBgmApiKey, ref _bgmApiKeyDirty);

            UpdateCloudSectionUiState();
            if (_localLlmDownloadCts is null)
            {
                ResetLocalLlmDownloadUi();
                UpdateLocalLlmStatusUi();
            }

            if (_ocrDownloadCts is null)
            {
                ResetOcrDownloadUi();
                UpdateOcrModelStatusUi();
            }

            if (_bgmModelDownloadCts is null)
            {
                ResetBgmModelDownloadUi();
                UpdateBgmModelStatusUi();
            }

            if (_embeddingModelDownloadCts is null)
            {
                ResetEmbeddingModelDownloadUi();
                UpdateEmbeddingModelStatusUi();
            }

            _ = UpdateEmbeddingIndexStatusUiAsync();
            DataRootPathBox.Text = _paths.RootDir;
            RefreshCacheSizeReadout();
            _settingsGuard.MarkPopulated();
        }
        finally
        {
            _isPopulatingSettings = false;
        }
    }

    private void OnAnySettingsInputChanged(object sender, RoutedEventArgs e)
    {
        var sourceKind = ClassifySettingsEventSource(e);
        _settingsGuard.RecordInputChange(sourceKind, _isPopulatingSettings, SettingsPanel.Visibility == Visibility.Visible);
    }

    private static SettingsInputSourceKind ClassifySettingsEventSource(RoutedEventArgs e)
    {
        if (e.RoutedEvent == RangeBase.ValueChangedEvent)
        {
            return e.OriginalSource switch
            {
                Slider => SettingsInputSourceKind.Slider,
                ScrollBar => SettingsInputSourceKind.ScrollBar,
                ProgressBar => SettingsInputSourceKind.ProgressBar,
                _ => SettingsInputSourceKind.Other
            };
        }

        if (e.RoutedEvent == ToggleButton.CheckedEvent || e.RoutedEvent == ToggleButton.UncheckedEvent)
        {
            return e.OriginalSource switch
            {
                CheckBox or RadioButton => SettingsInputSourceKind.CheckOrRadio,
                ToggleButton => SettingsInputSourceKind.ComboBoxDropdownToggle,
                _ => SettingsInputSourceKind.Other
            };
        }

        if (e.RoutedEvent == TextBoxBase.TextChangedEvent)
        {
            return e.OriginalSource is TextBoxBase textBox
                ? (textBox.IsReadOnly ? SettingsInputSourceKind.ReadOnlyTextBox : SettingsInputSourceKind.EditableTextBox)
                : SettingsInputSourceKind.Other;
        }

        if (e.RoutedEvent == Selector.SelectionChangedEvent)
        {
            return e.OriginalSource is ComboBox
                ? SettingsInputSourceKind.ComboBoxSelection
                : SettingsInputSourceKind.Other;
        }

        return SettingsInputSourceKind.Other;
    }

    private void PopulateMonitorSelector()
    {
        var choices = new List<MonitorChoice>
        {
            new(string.Empty, "自动（跟随主显示器）")
        };

        var screens = WinForms.Screen.AllScreens;
        for (int i = 0; i < screens.Length; i++)
        {
            var s = screens[i];
            var primaryTag = s.Primary ? " [主]" : string.Empty;
            var label = $"显示器 {i + 1}{primaryTag} ({s.DeviceName} · {s.Bounds.Width}×{s.Bounds.Height})";
            choices.Add(new MonitorChoice(s.DeviceName, label));
        }

        MonitorComboBox.ItemsSource = choices;
        var matched = choices.FirstOrDefault(c =>
            string.Equals(c.DeviceName, _config.TargetMonitorDevice, StringComparison.OrdinalIgnoreCase));
        MonitorComboBox.SelectedItem = matched ?? choices[0];
    }

    private static void LoadSecretMask(
        PasswordBox box,
        TextBlock badge,
        string encryptedValue,
        ref bool dirtyFlag)
    {
        dirtyFlag = false;
        if (!string.IsNullOrWhiteSpace(encryptedValue))
        {
            box.Password = SecretMaskSentinel;
            badge.Text = "已配置 (DPAPI 加密)";
        }
        else
        {
            box.Password = string.Empty;
            badge.Text = "未配置";
        }
    }

    private void OnHoverDwellSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (HoverDwellValueText is not null)
        {
            HoverDwellValueText.Text = $"{(int)Math.Round(e.NewValue)} ms";
        }
    }

    private void OnSecretBoxGotFocus(object sender, RoutedEventArgs e)
    {
        if (sender is PasswordBox box)
        {
            box.SelectAll();
        }
    }

    private void OnCloudApiKeyChanged(object sender, RoutedEventArgs e)
    {
        if (_isPopulatingSettings)
        {
            return;
        }

        _cloudApiKeyDirty = true;
        CloudApiKeyBadge.Text = string.IsNullOrWhiteSpace(CloudApiKeyBox.Password) ? "将清除" : "已修改 (保存时加密)";
    }

    private void OnImageHostApiKeyChanged(object sender, RoutedEventArgs e)
    {
        if (_isPopulatingSettings)
        {
            return;
        }

        _imageHostApiKeyDirty = true;
        ImageHostApiKeyBadge.Text = string.IsNullOrWhiteSpace(ImageHostApiKeyBox.Password) ? "将清除" : "已修改 (保存时加密)";
    }

    private void OnBgmApiKeyChanged(object sender, RoutedEventArgs e)
    {
        if (_isPopulatingSettings)
        {
            return;
        }

        _bgmApiKeyDirty = true;
        BgmApiKeyBadge.Text = string.IsNullOrWhiteSpace(BgmApiKeyBox.Password) ? "将清除" : "已修改 (保存时加密)";
    }

    private void OnClearCloudApiKeyClick(object sender, RoutedEventArgs e)
    {
        _isPopulatingSettings = true;
        CloudApiKeyBox.Password = string.Empty;
        _isPopulatingSettings = false;
        _cloudApiKeyDirty = true;
        CloudApiKeyBadge.Text = "将清除";
    }

    private void OnClearImageHostApiKeyClick(object sender, RoutedEventArgs e)
    {
        _isPopulatingSettings = true;
        ImageHostApiKeyBox.Password = string.Empty;
        _isPopulatingSettings = false;
        _imageHostApiKeyDirty = true;
        ImageHostApiKeyBadge.Text = "将清除";
    }

    private void OnClearBgmApiKeyClick(object sender, RoutedEventArgs e)
    {
        _isPopulatingSettings = true;
        BgmApiKeyBox.Password = string.Empty;
        _isPopulatingSettings = false;
        _bgmApiKeyDirty = true;
        BgmApiKeyBadge.Text = "将清除";
    }

    private void OnBgmFallbackSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isPopulatingSettings || BgmAcrInputsPanel is null)
        {
            return;
        }

        UpdateBgmFallbackInputsUi();
    }

    private void UpdateBgmFallbackInputsUi()
    {
        bool isAcr = BgmFallbackCombo.SelectedItem is BgmFallbackProvider.AcrCloud;
        BgmAcrInputsPanel.Visibility = isAcr ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnAiModeSelectionChanged(object sender, RoutedEventArgs e)
    {
        if (_isPopulatingSettings || CloudApiStatusHintText is null)
        {
            return;
        }

        UpdateCloudSectionUiState();
    }

    private void OnCloudApiEnabledChanged(object sender, RoutedEventArgs e)
    {
        if (_isPopulatingSettings || CloudApiStatusHintText is null)
        {
            return;
        }

        UpdateCloudSectionUiState();
    }

    private void UpdateCloudSectionUiState()
    {
        bool localOnly = LocalOnlyModeRadio.IsChecked == true;
        bool cloudEnabled = CloudApiEnabledCheckBox.IsChecked == true;

        CloudInputsPanel.IsEnabled = cloudEnabled;
        CloudInputsPanel.Opacity = cloudEnabled ? 1.0 : 0.55;

        if (localOnly)
        {
            CloudApiStatusHintText.Foreground = (Brush)FindResource("WarningAmberBrush");
            CloudApiStatusHintText.Text = "当前为方案 A（严格离线 LocalOnly），所有云端请求已禁用";
        }
        else if (!cloudEnabled)
        {
            CloudApiStatusHintText.Foreground = (Brush)FindResource("TextSecondaryBrush");
            CloudApiStatusHintText.Text = "未启用云端，当前默认使用本地模型";
        }
        else
        {
            CloudApiStatusHintText.Foreground = (Brush)FindResource("AccentBlueBrush");
            CloudApiStatusHintText.Text = "已启用云端：填写 Base URL、Model 与 API Key 后将优先使用云端";
        }
    }

    private void OnBrowseGgufClick(object sender, RoutedEventArgs e)
    {
        var initialDir = Directory.Exists(_paths.LlmModelsDir)
            ? _paths.LlmModelsDir
            : (Directory.Exists(_paths.ModelsDir) ? _paths.ModelsDir : _paths.RootDir);
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择本地 GGUF 模型文件",
            Filter = "GGUF 模型 (*.gguf)|*.gguf|所有文件 (*.*)|*.*",
            InitialDirectory = initialDir
        };

        _suppressDeactivateDepth++;
        try
        {
            if (dialog.ShowDialog(this) == true)
            {
                LocalGgufPathBox.Text = dialog.FileName;
            }
        }
        finally
        {
            _suppressDeactivateDepth--;
            if (IsVisible)
            {
                Activate();
            }
        }
    }

    private void OnBrowseMmprojClick(object sender, RoutedEventArgs e)
    {
        var initialDir = Directory.Exists(_paths.LlmModelsDir)
            ? _paths.LlmModelsDir
            : (Directory.Exists(_paths.ModelsDir) ? _paths.ModelsDir : _paths.RootDir);
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择视觉投影文件 (mmproj .gguf)",
            Filter = "GGUF 视觉投影 (*.gguf)|*.gguf|所有文件 (*.*)|*.*",
            InitialDirectory = initialDir
        };

        _suppressDeactivateDepth++;
        try
        {
            if (dialog.ShowDialog(this) == true)
            {
                LocalMmprojPathBox.Text = dialog.FileName;
            }
        }
        finally
        {
            _suppressDeactivateDepth--;
            if (IsVisible)
            {
                Activate();
            }
        }
    }

    private void OnResetHandlePositionClick(object sender, RoutedEventArgs e)
    {
        _config.HandleYRatio = 0.5;
        _configStore.Save(_config);
        HandleResetRequested?.Invoke(this, EventArgs.Empty);
        ShowStatus("已重置悬浮条位置到垂直居中 (50%)", StatusSeverity.Success);
    }

    private void OnApplyHotkeysClick(object sender, RoutedEventArgs e)
    {
        ApplyHotkeysFromUi(persistConfig: true);
    }

    private bool ApplyHotkeysFromUi(bool persistConfig)
    {
        string screenshotExpr = ScreenshotHotkeyBox.Text.Trim();
        string drawerExpr = DrawerHotkeyBox.Text.Trim();

        if (!GlobalHotkeyManager.TryParseHotkey(screenshotExpr, out _, out _) ||
            !GlobalHotkeyManager.TryParseHotkey(drawerExpr, out _, out _))
        {
            HotkeyStatusText.Foreground = (Brush)FindResource("DangerRedBrush");
            HotkeyStatusText.Text = "快捷键格式无效（示例：Win+Alt+A）";
            ShowStatus("快捷键格式无效，请使用例如 Win+Alt+A", StatusSeverity.Error);
            return false;
        }

        var hwnd = _getHotkeyHwnd();
        if (hwnd == IntPtr.Zero)
        {
            HotkeyStatusText.Foreground = (Brush)FindResource("WarningAmberBrush");
            HotkeyStatusText.Text = "窗口句柄未就绪";
            return false;
        }

        _config.ScreenshotHotkey = screenshotExpr;
        _config.DrawerHotkey = drawerExpr;
        if (persistConfig)
        {
            _configStore.Save(_config);
        }

        var conflicts = _hotkeyManager.RegisterHotkeys(hwnd, _config.ScreenshotHotkey, _config.DrawerHotkey);
        if (conflicts.Count > 0)
        {
            HotkeyStatusText.Foreground = (Brush)FindResource("WarningAmberBrush");
            HotkeyStatusText.Text = string.Join("；", conflicts);
            HotkeyConflictsDetected?.Invoke(this, conflicts);
            ShowStatus("部分快捷键存在系统冲突，请检查提示", StatusSeverity.Warning);
            return false;
        }

        HotkeyStatusText.Foreground = (Brush)FindResource("SuccessGreenBrush");
        HotkeyStatusText.Text = "全局快捷键已生效";
        if (persistConfig)
        {
            SettingsApplied?.Invoke(this, EventArgs.Empty);
            ShowStatus("快捷键已更新并生效", StatusSeverity.Success);
        }

        return true;
    }

    private async void OnCopyRootPathClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await _clipboardListener.WriteTextWithSuppressionAsync(_paths.RootDir);
            ShowStatus("已复制数据根目录路径", StatusSeverity.Info);
        }
        catch (Exception ex)
        {
            ShowStatus($"复制路径失败：{ex.Message}", StatusSeverity.Error);
        }
    }

    private void OnCleanCacheClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var cacheReport = _cacheMaintenanceService.ClearAll(includeOpenVinoBlobs: true);
            var (prunedLlamaFiles, prunedLlamaBytes) = _localLlmAssetManager.PruneUnusedRuntimeFiles();

            int totalDeleted = cacheReport.DeletedFiles + prunedLlamaFiles;
            long totalFreed = cacheReport.FreedBytes + prunedLlamaBytes;

            RefreshCacheSizeReadout();
            if (totalDeleted == 0)
            {
                ShowStatus("缓存与冗余运行时文件均已清理，无需释放", StatusSeverity.Info);
                return;
            }

            string extra = prunedLlamaFiles > 0 ? $"（含 {prunedLlamaFiles} 个冗余 CLI 运行时文件）" : string.Empty;
            ShowStatus($"清理完成：删除 {totalDeleted} 个文件{extra}，释放 {FormatBytes(totalFreed)}", StatusSeverity.Success);
        }
        catch (Exception ex)
        {
            ShowStatus($"清理缓存失败：{ex.Message}", StatusSeverity.Error);
        }
    }

    private void RefreshCacheSizeReadout()
    {
        try
        {
            var (fileCount, totalBytes) = _cacheMaintenanceService.MeasureCacheUsage();
            CacheSizeText.Text = fileCount == 0
                ? "缓存占用：0 B"
                : $"缓存占用：{FormatBytes(totalBytes)}（{fileCount} 个文件）";
        }
        catch
        {
            CacheSizeText.Text = "缓存占用：未知";
        }
    }

    private void OnSaveSettingsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            // Validate and parse ALL numeric textboxes before mutating any _config fields.
            var expirationRaw = ImageHostExpirationBox.Text.Trim();
            int parsedExpirationSeconds;
            if (string.IsNullOrEmpty(expirationRaw))
            {
                parsedExpirationSeconds = 600;
            }
            else if (!int.TryParse(expirationRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int rawExpiration))
            {
                ShowStatus("临时图床过期时间请输入 60 ~ 15552000 之间的整数（秒）", StatusSeverity.Error);
                return;
            }
            else
            {
                parsedExpirationSeconds = Math.Clamp(rawExpiration, 60, 15_552_000);
            }

            var idleTimeoutRaw = AiIdleTimeoutBox.Text.Trim();
            int parsedIdleTimeoutSeconds;
            if (string.IsNullOrEmpty(idleTimeoutRaw))
            {
                parsedIdleTimeoutSeconds = 90;
            }
            else if (!int.TryParse(idleTimeoutRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int rawIdleTimeout))
            {
                ShowStatus("AI 闲置自动释放时间请输入 15 ~ 3600 之间的整数（秒）", StatusSeverity.Error);
                return;
            }
            else
            {
                parsedIdleTimeoutSeconds = Math.Clamp(rawIdleTimeout, 15, 3600);
            }

            var bgmDurationRaw = BgmCaptureDurationBox.Text.Trim();
            int parsedBgmDurationSeconds;
            if (string.IsNullOrEmpty(bgmDurationRaw))
            {
                parsedBgmDurationSeconds = 8;
            }
            else if (!int.TryParse(bgmDurationRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int rawBgmDuration) ||
                     rawBgmDuration < 4 ||
                     rawBgmDuration > 12)
            {
                ShowStatus("BGM 采样时长请输入 4 ~ 12 之间的整数（秒）", StatusSeverity.Error);
                return;
            }
            else
            {
                parsedBgmDurationSeconds = rawBgmDuration;
            }

            var acrHostRaw = BgmAcrHostBox.Text.Trim();
            if (acrHostRaw.Any(char.IsWhiteSpace))
            {
                ShowStatus("ACRCloud Host 不能包含空白字符", StatusSeverity.Error);
                return;
            }

            string oldLocalGgufPath = _config.LocalGgufPath;
            string oldLocalMmprojPath = _config.LocalMmprojPath;
            bool oldLocalVisionEnabled = _config.LocalVisionEnabled;
            int oldLocalLlmContextSize = _config.LocalLlmContextSize;
            LocalLlmBackend oldLocalLlmBackend = _config.LocalLlmBackend;
            int oldAiIdleTimeoutSeconds = _config.AiWorkerIdleTimeoutSeconds;
            bool oldSemanticIndexingEnabled = _config.SemanticIndexingEnabled;

            _config.AiMode = LocalOnlyModeRadio.IsChecked == true ? AiMode.LocalOnly : AiMode.Hybrid;
            _config.HoverDwellMs = (int)Math.Round(HoverDwellSlider.Value);
            _config.HideHandleInFullscreen = HideFullscreenCheckBox.IsChecked == true;

            if (MonitorComboBox.SelectedItem is MonitorChoice selectedMonitor)
            {
                _config.TargetMonitorDevice = selectedMonitor.DeviceName;
            }

            _config.CloudApiEnabled = CloudApiEnabledCheckBox.IsChecked == true;
            _config.FallbackToLocalOnCloudError = FallbackToLocalOnCloudErrorCheckBox.IsChecked == true;
            _config.CloudBaseUrl = CloudBaseUrlBox.Text.Trim();
            _config.CloudModel = CloudModelBox.Text.Trim();
            _config.CloudVisionEnabled = CloudVisionCheckBox.IsChecked == true;

            _config.LocalGgufPath = LocalGgufPathBox.Text.Trim();
            _config.LocalMmprojPath = LocalMmprojPathBox.Text.Trim();
            _config.LocalVisionEnabled = LocalVisionCheckBox.IsChecked == true;

            if (LocalLlmContextSizeCombo.SelectedItem is ContextSizeChoice contextSizeChoice)
            {
                _config.LocalLlmContextSize = contextSizeChoice.Value;
            }

            if (LocalLlmBackendCombo.SelectedItem is LocalLlmBackendChoice backendChoice)
            {
                _config.LocalLlmBackend = backendChoice.Value;
            }

            _config.AiWorkerIdleTimeoutSeconds = parsedIdleTimeoutSeconds;
            _config.ImageHostExpirationSeconds = parsedExpirationSeconds;

            if (OcrDevicePreferenceCombo.SelectedItem is OcrDeviceChoice ocrDeviceChoice)
            {
                _config.OcrDevicePreference = ocrDeviceChoice.Value;
            }

            _config.BgmVocalSeparationEnabled = BgmVocalSeparationCheckBox.IsChecked == true;
            if (BgmDevicePreferenceCombo.SelectedItem is OcrDeviceChoice bgmDeviceChoice)
            {
                _config.BgmDevicePreference = bgmDeviceChoice.Value;
            }

            _config.BgmCaptureDurationSeconds = parsedBgmDurationSeconds;
            _config.BgmAcrHost = acrHostRaw;
            _config.BgmAcrAccessKey = BgmAcrAccessKeyBox.Text.Trim();

            _config.SemanticIndexingEnabled = SemanticIndexingEnabledCheckBox.IsChecked == true;
            if (EmbeddingDevicePreferenceCombo.SelectedItem is EmbeddingDeviceChoice embDeviceChoice)
            {
                _config.EmbeddingDevicePreference = embDeviceChoice.Value;
            }

            if (WebSearchEngineCombo.SelectedItem is WebSearchEngineChoice webSearchChoice)
            {
                _config.WebSearchEngine = webSearchChoice.Value;
            }

            if (ImageSearchEngineCombo.SelectedItem is VisualSearchEngine engine)
            {
                _config.ImageSearchEngine = engine;
            }

            if (BgmFallbackCombo.SelectedItem is BgmFallbackProvider provider)
            {
                _config.BgmFallbackProvider = provider;
            }

            if (_cloudApiKeyDirty)
            {
                _config.EncryptedCloudApiKey = string.IsNullOrWhiteSpace(CloudApiKeyBox.Password)
                    ? string.Empty
                    : _configStore.ProtectSecret(CloudApiKeyBox.Password.Trim());
            }

            if (_imageHostApiKeyDirty)
            {
                _config.EncryptedImageHostApiKey = string.IsNullOrWhiteSpace(ImageHostApiKeyBox.Password)
                    ? string.Empty
                    : _configStore.ProtectSecret(ImageHostApiKeyBox.Password.Trim());
            }

            if (_bgmApiKeyDirty)
            {
                _config.EncryptedBgmApiKey = string.IsNullOrWhiteSpace(BgmApiKeyBox.Password)
                    ? string.Empty
                    : _configStore.ProtectSecret(BgmApiKeyBox.Password.Trim());
            }

            bool hotkeysOk = ApplyHotkeysFromUi(persistConfig: false);

            _configStore.Save(_config);
            SettingsApplied?.Invoke(this, EventArgs.Empty);

            if (!oldSemanticIndexingEnabled &&
                _config.SemanticIndexingEnabled &&
                _embeddingModelManager.AreAllModelsPresent())
            {
                _ = _vaultSemanticIndexer.EnqueueAllPendingAsync();
            }

            bool localLlmConfigChanged =
                !string.Equals(oldLocalGgufPath, _config.LocalGgufPath, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(oldLocalMmprojPath, _config.LocalMmprojPath, StringComparison.OrdinalIgnoreCase) ||
                oldLocalVisionEnabled != _config.LocalVisionEnabled ||
                oldLocalLlmContextSize != _config.LocalLlmContextSize ||
                oldLocalLlmBackend != _config.LocalLlmBackend ||
                oldAiIdleTimeoutSeconds != _config.AiWorkerIdleTimeoutSeconds;

            if (localLlmConfigChanged)
            {
                _ = StopLlamaServerBestEffortAsync();
            }

            // Re-sync secret masks and layout in case target monitor changed,
            // while preserving hotkey validation/conflict feedback and invalid input text.
            PopulateSettingsUi(preserveHotkeyInputs: !hotkeysOk, preserveHotkeyStatus: true);
            var newLayout = ApplyResolvedLayout(MonitorLayoutHelper.ResolveMonitor(_config.TargetMonitorDevice));
            MonitorLayoutHelper.PlaceWindowPhysical(this, newLayout, _drawerAnchor.RectDip);

            if (hotkeysOk)
            {
                ShowStatus("设置已保存并立即生效", StatusSeverity.Success);
            }
        }
        catch (Exception ex)
        {
            ShowStatus($"保存设置失败：{ex.Message}", StatusSeverity.Error);
        }
    }

    private async Task StopLlamaServerBestEffortAsync()
    {
        try
        {
            await _llamaServerManager.StopIfRunningAsync();
        }
        catch
        {
            // Best-effort restart on next request.
        }
    }

    // ==================== HELPERS & VIEWMODELS ====================

    private static bool IsInteractiveDescendant(DependencyObject? source, DependencyObject? root)
    {
        var current = source;
        while (current is not null && !ReferenceEquals(current, root))
        {
            if (current is ButtonBase or TextBoxBase or PasswordBox or ScrollBar or Slider or ComboBox)
            {
                return true;
            }

            current = current is Visual or Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes} B";
        }

        if (bytes < 1024 * 1024)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:F1} KB");
        }

        if (bytes < 1024L * 1024 * 1024)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):F2} MB");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB");
    }

    private enum StatusSeverity
    {
        Info,
        Success,
        Warning,
        Error
    }

    private sealed record MonitorChoice(string DeviceName, string DisplayName);
    private sealed record WebSearchEngineChoice(WebSearchEngine Value, string DisplayName);
    private sealed record OcrDeviceChoice(OcrDevicePreference Value, string DisplayName);
    private sealed record ContextSizeChoice(int Value, string DisplayName);
    private sealed record LocalLlmBackendChoice(LocalLlmBackend Value, string DisplayName);
    private sealed record EmbeddingDeviceChoice(EmbeddingDevicePreference Value, string DisplayName);

    public sealed class VaultCardViewModel : INotifyPropertyChanged
    {
        private BitmapImage? _thumbnail;

        public VaultCardViewModel(
            VaultItem item,
            string title,
            string metaSummary,
            string detailPreview,
            bool hasDetailPreview,
            string tagsDisplay,
            bool hasTags,
            string kindGlyph,
            BitmapImage? thumbnail,
            string? thumbnailPath,
            bool isMissing,
            bool canInteract,
            bool canLockCopy,
            bool canRelocate,
            bool isSemanticMatch,
            string semanticMatchLabel)
        {
            Item = item;
            Title = title;
            MetaSummary = metaSummary;
            DetailPreview = detailPreview;
            HasDetailPreview = hasDetailPreview;
            TagsDisplay = tagsDisplay;
            HasTags = hasTags;
            KindGlyph = kindGlyph;
            _thumbnail = thumbnail;
            ThumbnailPath = thumbnailPath;
            IsMissing = isMissing;
            CanInteract = canInteract;
            CanLockCopy = canLockCopy;
            CanRelocate = canRelocate;
            IsSemanticMatch = isSemanticMatch;
            SemanticMatchLabel = semanticMatchLabel;
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public VaultItem Item { get; }
        public string Title { get; }
        public string MetaSummary { get; }
        public string DetailPreview { get; }
        public bool HasDetailPreview { get; }
        public string TagsDisplay { get; }
        public bool HasTags { get; }
        public string KindGlyph { get; }
        public string? ThumbnailPath { get; }
        internal bool ThumbnailLoadRequested { get; set; }
        public bool IsMissing { get; }
        public bool CanInteract { get; }
        public bool CanLockCopy { get; }
        public bool CanRelocate { get; }
        public bool IsSemanticMatch { get; }
        public string SemanticMatchLabel { get; }

        public BitmapImage? Thumbnail
        {
            get => _thumbnail;
            set
            {
                if (!ReferenceEquals(_thumbnail, value))
                {
                    _thumbnail = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasThumbnail)));
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowGlyph)));
                }
            }
        }

        public bool HasThumbnail => _thumbnail is not null;
        public bool ShowGlyph => _thumbnail is null;
    }

    public sealed class ClipboardCardViewModel : INotifyPropertyChanged
    {
        private BitmapImage? _thumbnail;
        private bool _isExpanded;
        private string _editText;

        public ClipboardCardViewModel(
            ClipboardEntry entry,
            BitmapImage? thumbnail,
            string? thumbnailPath,
            string imageSizeText,
            string fileListSummary,
            bool isExpanded)
        {
            Entry = entry;
            _thumbnail = thumbnail;
            ThumbnailPath = thumbnailPath;
            ImageInfoText = $"图片 · {imageSizeText}";
            FileListSummary = fileListSummary;
            _isExpanded = isExpanded;
            _editText = entry.TextContent ?? entry.ContentPreview;
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public ClipboardEntry Entry { get; }
        public string? ThumbnailPath { get; }
        internal bool ThumbnailLoadRequested { get; set; }

        public BitmapImage? Thumbnail
        {
            get => _thumbnail;
            set
            {
                if (!ReferenceEquals(_thumbnail, value))
                {
                    _thumbnail = value;
                    OnPropertyChanged();
                }
            }
        }

        public string ImageInfoText { get; }
        public string FileListSummary { get; }

        public bool IsText => Entry.Kind == ClipboardKind.Text;
        public bool IsImage => Entry.Kind == ClipboardKind.Image;
        public bool IsFileList => Entry.Kind == ClipboardKind.FileList;
        public bool IsPinned => Entry.IsPinned;
        public string ContentPreview => Entry.ContentPreview;
        public string PinButtonLabel => Entry.IsPinned ? "取消置顶" : "置顶";
        public string TimeLabel => Entry.UpdatedAtUtc.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);

        public string KindLabel => Entry.Kind switch
        {
            ClipboardKind.Text => "📝 文本",
            ClipboardKind.Image => "🖼 图片",
            ClipboardKind.FileList => "📁 文件",
            _ => "📋 条目"
        };

        public bool IsExpanded
        {
            get => _isExpanded;
            set
            {
                if (_isExpanded != value)
                {
                    _isExpanded = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(ShowCollapsedText));
                    OnPropertyChanged(nameof(ShowInlineEditor));
                }
            }
        }

        public bool ShowCollapsedText => IsText && !IsExpanded;
        public bool ShowInlineEditor => IsText && IsExpanded;

        public string EditText
        {
            get => _editText;
            set
            {
                if (!string.Equals(_editText, value, StringComparison.Ordinal))
                {
                    _editText = value;
                    OnPropertyChanged();
                }
            }
        }

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
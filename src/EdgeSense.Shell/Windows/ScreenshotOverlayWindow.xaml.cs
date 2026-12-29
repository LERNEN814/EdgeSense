using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using EdgeSense.Core.Ai;
using EdgeSense.Core.Config;
using EdgeSense.Core.Ipc;
using EdgeSense.Core.Motion;
using EdgeSense.Core.Ocr;
using EdgeSense.Core.Search;
using EdgeSense.Core.Vault;
using EdgeSense.Shell.Capture;
using EdgeSense.Shell.Interop;
using EdgeSense.Shell.Motion;

namespace EdgeSense.Shell.Windows;

/// <summary>
/// Full-frame 4K SoftwareOnly screenshot overlay offering dual-mode pointer interaction:
/// Mode A (invisible OCR text selection) and Mode B (Alt or blank-area region box selection)
/// with lazy PNG encoding, 4-quad dimmer spotlight, and inline streaming AI responses.
/// </summary>
public partial class ScreenshotOverlayWindow : Window
{
    private const double MinTextDragDip = 4.0;
    private const double MinRegionDragDip = 8.0;
    private const double PillSlideOffsetDip = 10.0;
    private const double CardSlideOffsetDip = 14.0;
    private const string PillSpringKey = "ScreenshotOverlay.ActionPill";
    private const string AiCardSpringKey = "ScreenshotOverlay.AiCard";

    private static readonly Brush IdleDimBrush = CreateFrozenBrush(Color.FromArgb(0x36, 0x00, 0x00, 0x00));
    private static readonly Brush ActiveDimBrush = CreateFrozenBrush(Color.FromArgb(0x68, 0x00, 0x00, 0x00));
    private static readonly Brush TextHighlightBrush = CreateFrozenBrush(Color.FromArgb(0x5A, 0x3B, 0x82, 0xF6));
    private static readonly Brush StatusInfoBrush = CreateFrozenBrush(Color.FromArgb(0xFF, 0x60, 0xA5, 0xFA));
    private static readonly Brush StatusSuccessBrush = CreateFrozenBrush(Color.FromArgb(0xFF, 0x34, 0xD3, 0x99));
    private static readonly Brush StatusWarnBrush = CreateFrozenBrush(Color.FromArgb(0xFF, 0xFB, 0xBF, 0x24));

    private readonly Func<EdgeSenseConfig> _getConfig;
    private readonly AiWorkerClient _aiWorkerClient;
    private readonly AiChatRouter _aiChatRouter;
    private readonly LocalLlmAssetManager _localAssetManager;
    private readonly ImageSearchService _imageSearchService;
    private readonly Win32ClipboardListener _clipboardListener;
    private readonly VaultService _vaultService;
    private readonly SpringAnimator _springAnimator;
    private readonly Action<string>? _onStatusNotification;
    private readonly Action? _onOpenSettingsRequested;
    private readonly Action<long>? _onVaultItemCreated;

    private readonly List<AiChatMessage> _chatHistory = new();
    private readonly List<Rectangle> _highlightPool = new();

    private CapturedFrame? _frame;
    private OcrDocumentResult? _ocrResult;
    private Task<OcrDocumentResult?>? _ocrTask;
    private CancellationTokenSource? _ocrCts;
    private CancellationTokenSource? _aiCts;

    private DragMode _dragMode;
    private bool _isDragging;
    private Point _dragStartDip;
    private Point _pendingDragPosDip;
    private bool _hasPendingDragVisualUpdate;
    private bool _dragRenderHookAttached;
    private OcrNormalizedRect? _textStartAnchor;
    private string _selectedText = string.Empty;
    private OcrNormalizedRect? _selectedRegion;
    private Rect _lastSelectionBoundsDip;
    private string _lastDimensionBadgeText = string.Empty;
    private Size _lastDimensionBadgeSize;

    private string? _activeSystemPrompt;
    private string _activeCardTitle = "AI 助手";
    private bool _isAiStreaming;
    private bool _isBusyAction;
    private bool _isApplyingPlacement;
    private bool _allowClose;

    public bool IsBusyForIdleRecycle => IsVisible || _isAiStreaming || _isBusyAction;

    public ScreenshotOverlayWindow(
        Func<EdgeSenseConfig> getConfig,
        AiWorkerClient aiWorkerClient,
        AiChatRouter aiChatRouter,
        LocalLlmAssetManager localAssetManager,
        ImageSearchService imageSearchService,
        Win32ClipboardListener clipboardListener,
        VaultService vaultService,
        SpringAnimator springAnimator,
        Action<string>? onStatusNotification = null,
        Action? onOpenSettingsRequested = null,
        Action<long>? onVaultItemCreated = null)
    {
        ArgumentNullException.ThrowIfNull(getConfig);
        ArgumentNullException.ThrowIfNull(aiWorkerClient);
        ArgumentNullException.ThrowIfNull(aiChatRouter);
        ArgumentNullException.ThrowIfNull(localAssetManager);
        ArgumentNullException.ThrowIfNull(imageSearchService);
        ArgumentNullException.ThrowIfNull(clipboardListener);
        ArgumentNullException.ThrowIfNull(vaultService);
        ArgumentNullException.ThrowIfNull(springAnimator);

        _getConfig = getConfig;
        _aiWorkerClient = aiWorkerClient;
        _aiChatRouter = aiChatRouter;
        _localAssetManager = localAssetManager;
        _imageSearchService = imageSearchService;
        _clipboardListener = clipboardListener;
        _vaultService = vaultService;
        _springAnimator = springAnimator;
        _onStatusNotification = onStatusNotification;
        _onOpenSettingsRequested = onOpenSettingsRequested;
        _onVaultItemCreated = onVaultItemCreated;

        InitializeComponent();

        SourceInitialized += OnSourceInitialized;
        PreviewKeyDown += OnOverlayPreviewKeyDown;
        PreviewKeyUp += OnOverlayPreviewKeyUp;
        Closing += OnOverlayClosing;
        Closed += OnOverlayClosed;
    }

    public void OpenForCapture(CapturedFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);

        ResetInteractionState(clearFrame: true);

        _frame = frame;
        CaptureImage.Source = frame.Image;
        ApplyPhysicalPlacement(frame);

        SetStatusPill("正在识别屏幕文字...", StatusInfoBrush);
        UpdateIdleDimmer();

        if (!IsVisible)
        {
            Show();
        }

        ApplyPhysicalPlacement(frame);

        Activate();
        _ = RootGrid.Focus();
        InteractionCanvas.Cursor = Cursors.Cross;

        StartBackgroundOcr(frame);
    }

    public void CloseImmediately()
    {
        ResetInteractionState(clearFrame: true);
        if (IsVisible)
        {
            Hide();
        }
    }

    public void ForceClose()
    {
        _allowClose = true;
        ResetInteractionState(clearFrame: true);
        Close();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (_frame is { } frame && IsVisible && !_isApplyingPlacement)
        {
            ApplyPhysicalPlacement(frame);
        }
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        if (_frame is { } frame)
        {
            ApplyPhysicalPlacement(frame);
        }
    }

    private void OnRootGridSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_dragMode == DragMode.RegionBox && _selectedRegion is not null)
        {
            var hole = NormalizedToCanvasRect(_selectedRegion);
            UpdateRegionVisuals(hole);
        }
        else if (!RegionBoxBorder.IsVisible)
        {
            UpdateIdleDimmer();
        }
    }

    private void ApplyPhysicalPlacement(CapturedFrame frame)
    {
        if (_isApplyingPlacement)
        {
            return;
        }

        _isApplyingPlacement = true;
        try
        {
            double scale = frame.Layout.Scale > 0 ? frame.Layout.Scale : 1.0;
            var bounds = frame.PhysicalBoundsPx;

            Left = bounds.Left / scale;
            Top = bounds.Top / scale;
            Width = frame.WidthPx / scale;
            Height = frame.HeightPx / scale;

            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                NativeMethods.SetWindowPos(
                    hwnd,
                    NativeMethods.HWND_TOPMOST,
                    bounds.Left,
                    bounds.Top,
                    frame.WidthPx,
                    frame.HeightPx,
                    NativeMethods.SWP_NOACTIVATE);
            }
        }
        finally
        {
            _isApplyingPlacement = false;
        }
    }

    private void StartBackgroundOcr(CapturedFrame frame)
    {
        CancelAndDisposeCts(ref _ocrCts);
        _ocrCts = new CancellationTokenSource();
        var ct = _ocrCts.Token;

        _ocrTask = RunOcrBackgroundAsync(frame, ct);
    }

    private async Task<OcrDocumentResult?> RunOcrBackgroundAsync(CapturedFrame frame, CancellationToken ct)
    {
        using var pixelLease = frame.TryAcquirePixelLease();
        if (pixelLease is null)
        {
            return null;
        }

        try
        {
            var config = _getConfig() ?? new EdgeSenseConfig();
            var result = await _aiWorkerClient.RunOcrAsync(
                frame.BgraPixels,
                frame.WidthPx,
                frame.HeightPx,
                frame.StrideBytes,
                config.OcrDevicePreference,
                ct);

            if (ct.IsCancellationRequested || !ReferenceEquals(_frame, frame))
            {
                return null;
            }

            _ocrResult = result;
            if (result.Lines.Count > 0)
            {
                SetStatusPill(
                    $"已识别 {result.Lines.Count} 行文字 · 划词或按住 Alt 框选",
                    StatusSuccessBrush);
            }
            else
            {
                SetStatusPill("未检测到文字 · 拖拽框选区域截图", StatusInfoBrush);
            }

            UpdateHoverCursor(Mouse.GetPosition(InteractionCanvas));
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch
        {
            if (!ct.IsCancellationRequested && ReferenceEquals(_frame, frame))
            {
                SetStatusPill("OCR 不可用或模型未就绪，可拖拽框选截图", StatusWarnBrush);
                UpdateHoverCursor(Mouse.GetPosition(InteractionCanvas));
            }

            return null;
        }
    }

    private void OnOverlayPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseImmediately();
            return;
        }

        if (e.Key == Key.C && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            if (AiCardBorder.IsVisible &&
                (AiResponseTextBox.SelectionLength > 0 ||
                 AiFollowUpTextBox.IsKeyboardFocusWithin ||
                 Keyboard.FocusedElement is TextBox { SelectionLength: > 0 }))
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(_selectedText))
            {
                e.Handled = true;
                _ = CopyTextAndCloseAsync(_selectedText);
                return;
            }

            if (_selectedRegion is not null)
            {
                e.Handled = true;
                _ = CopyRegionImageAndCloseAsync(_selectedRegion);
                return;
            }
        }

        if (e.Key == Key.LeftAlt || e.Key == Key.RightAlt || e.SystemKey == Key.LeftAlt || e.SystemKey == Key.RightAlt)
        {
            UpdateHoverCursor(Mouse.GetPosition(InteractionCanvas));
        }
    }

    private void OnOverlayPreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.LeftAlt || e.Key == Key.RightAlt || e.SystemKey == Key.LeftAlt || e.SystemKey == Key.RightAlt)
        {
            UpdateHoverCursor(Mouse.GetPosition(InteractionCanvas));
        }
    }

    private void OnOverlayClosing(object? sender, CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            CloseImmediately();
        }
    }

    private void OnOverlayClosed(object? sender, EventArgs e)
    {
        ResetInteractionState(clearFrame: true);
    }

    private void OnInteractionMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_frame is null)
        {
            return;
        }

        var pos = ClampToCanvas(e.GetPosition(InteractionCanvas));
        bool altHeld = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
        OcrLineResult? hitLine = null;
        OcrNormalizedRect? anchorNorm = null;
        bool hitText = !altHeld && TryHitOcrText(pos, out hitLine, out anchorNorm);

        if (e.ClickCount == 2 && !hitText)
        {
            e.Handled = true;
            CloseImmediately();
            return;
        }

        ClearSelectionVisualsOnly();
        HideAiCard();

        _isDragging = true;
        _dragStartDip = pos;
        _selectedText = string.Empty;
        _selectedRegion = null;

        if (hitText && hitLine is not null && anchorNorm is not null)
        {
            _dragMode = DragMode.TextSelection;
            _textStartAnchor = anchorNorm;
            InteractionCanvas.Cursor = Cursors.IBeam;
        }
        else
        {
            _dragMode = DragMode.RegionBox;
            _textStartAnchor = null;
            InteractionCanvas.Cursor = Cursors.Cross;
        }

        _ = InteractionCanvas.CaptureMouse();
        e.Handled = true;
    }

    private void OnInteractionMouseMove(object sender, MouseEventArgs e)
    {
        if (_frame is null)
        {
            return;
        }

        var pos = ClampToCanvas(e.GetPosition(InteractionCanvas));

        if (!_isDragging)
        {
            UpdateHoverCursor(pos);
            return;
        }

        _pendingDragPosDip = pos;
        _hasPendingDragVisualUpdate = true;
        AttachDragRenderHook();
    }

    private void AttachDragRenderHook()
    {
        if (!_dragRenderHookAttached)
        {
            CompositionTarget.Rendering += OnCoalescedDragRendering;
            _dragRenderHookAttached = true;
        }
    }

    private void StopPendingDragCoalescing()
    {
        _hasPendingDragVisualUpdate = false;
        if (_dragRenderHookAttached)
        {
            CompositionTarget.Rendering -= OnCoalescedDragRendering;
            _dragRenderHookAttached = false;
        }
    }

    private void OnCoalescedDragRendering(object? sender, EventArgs e)
    {
        if (!_isDragging || !_hasPendingDragVisualUpdate || _frame is null)
        {
            StopPendingDragCoalescing();
            return;
        }

        _hasPendingDragVisualUpdate = false;
        var pos = _pendingDragPosDip;

        if (_dragMode == DragMode.TextSelection && _ocrResult is not null && _textStartAnchor is not null)
        {
            var endAnchor = BuildEndAnchor(pos);
            var spanRects = OcrPostProcessor.ExtractSelectionHighlightRects(_ocrResult, _textStartAnchor, endAnchor);
            RenderTextHighlights(spanRects);
        }
        else if (_dragMode == DragMode.RegionBox)
        {
            var rect = MakeRect(_dragStartDip, pos);
            UpdateRegionVisuals(rect);
        }
    }

    private void OnInteractionMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        StopPendingDragCoalescing();
        if (!_isDragging)
        {
            return;
        }

        _isDragging = false;
        if (InteractionCanvas.IsMouseCaptured)
        {
            InteractionCanvas.ReleaseMouseCapture();
        }

        if (_frame is null)
        {
            return;
        }

        var pos = ClampToCanvas(e.GetPosition(InteractionCanvas));

        if (_dragMode == DragMode.TextSelection && _ocrResult is not null && _textStartAnchor is not null)
        {
            double dx = Math.Abs(pos.X - _dragStartDip.X);
            double dy = Math.Abs(pos.Y - _dragStartDip.Y);
            if (dx < MinTextDragDip && dy < MinTextDragDip)
            {
                ClearSelectionVisualsOnly();
                _dragMode = DragMode.None;
                UpdateHoverCursor(pos);
                return;
            }

            var endAnchor = BuildEndAnchor(pos);
            var spanRects = OcrPostProcessor.ExtractSelectionHighlightRects(_ocrResult, _textStartAnchor, endAnchor);
            var extracted = OcrPostProcessor.ExtractSelectionText(_ocrResult, _textStartAnchor, endAnchor);

            if (string.IsNullOrWhiteSpace(extracted) || spanRects.Count == 0)
            {
                ClearSelectionVisualsOnly();
                _dragMode = DragMode.None;
                UpdateHoverCursor(pos);
                return;
            }

            _selectedText = extracted;
            RenderTextHighlights(spanRects);
            _lastSelectionBoundsDip = ComputeUnionDipRect(spanRects);
            ShowActionPill(isTextMode: true, _lastSelectionBoundsDip);
        }
        else if (_dragMode == DragMode.RegionBox)
        {
            var rect = MakeRect(_dragStartDip, pos);
            if (rect.Width < MinRegionDragDip || rect.Height < MinRegionDragDip)
            {
                ClearSelectionVisualsOnly();
                _dragMode = DragMode.None;
                UpdateHoverCursor(pos);
                return;
            }

            UpdateRegionVisuals(rect);
            var (cw, ch) = GetCanvasSize();
            _selectedRegion = OcrPostProcessor.ClampNormalizedRect(new OcrNormalizedRect(
                rect.Left / cw,
                rect.Top / ch,
                rect.Width / cw,
                rect.Height / ch));
            _lastSelectionBoundsDip = rect;
            ShowActionPill(isTextMode: false, rect);
        }

        e.Handled = true;
    }

    private void OnInteractionMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        CloseImmediately();
    }

    private void OnOverlayCloseButtonClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        CloseImmediately();
    }

    // Mode A Actions
    private async void OnCopyTextClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_selectedText) || _isBusyAction)
        {
            return;
        }

        await CopyTextAndCloseAsync(_selectedText);
    }

    private async void OnTranslateTextClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_selectedText) || _isBusyAction)
        {
            return;
        }

        const string systemPrompt =
            "你是精准的双语翻译助手。若输入主要为外文（英文/日文等），请翻译为自然流畅的简体中文；" +
            "若输入主要为中文，请翻译为自然地道的英文。仅输出译文与必要的简短术语注释，不要冗长寒暄。";

        var messages = new List<AiChatMessage>
        {
            new("user", $"请翻译以下内容：\n\n{_selectedText}")
        };

        await StartAiStreamAsync("AI 翻译", systemPrompt, messages, allowFollowUp: true);
    }

    private void OnWebSearchClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_selectedText))
        {
            return;
        }

        try
        {
            var config = _getConfig() ?? new EdgeSenseConfig();
            var url = WebSearchService.BuildSearchUrl(config.WebSearchEngine, _selectedText);
            OpenExternalUrl(url);
            CloseImmediately();
        }
        catch (Exception ex)
        {
            SetStatusPill($"打开搜索失败: {ex.Message}", StatusWarnBrush);
        }
    }

    private async void OnAskAiTextClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_selectedText) || _isBusyAction)
        {
            return;
        }

        const string systemPrompt =
            "你是桌面智能助手 EdgeSense。请用清晰、简洁的简体中文解答用户选中的屏幕文本内容，重点突出关键概念与可执行建议。";

        var messages = new List<AiChatMessage>
        {
            new("user", $"请解释或分析以下选中文本：\n\n{_selectedText}")
        };

        await StartAiStreamAsync("问 AI", systemPrompt, messages, allowFollowUp: true);
    }

    // Mode B Actions
    private async void OnExtractRegionOcrClick(object sender, RoutedEventArgs e)
    {
        if (_selectedRegion is null || _frame is null || _isBusyAction)
        {
            return;
        }

        var capturedFrame = _frame;
        var targetRegion = _selectedRegion;
        _isBusyAction = true;
        try
        {
            var doc = _ocrResult;
            if (doc is null && _ocrTask is not null)
            {
                ShowStaticAiCard("提取文字 (OCR)", "识别中...", "正在等待屏幕 OCR 完成，请稍候...");
                doc = await _ocrTask;
            }

            if (!IsVisible || !ReferenceEquals(_frame, capturedFrame) || !Equals(_selectedRegion, targetRegion))
            {
                return;
            }

            if (doc is null)
            {
                ShowStaticAiCard(
                    "提取文字 (OCR)",
                    "OCR 不可用",
                    "当前屏幕 OCR 未就绪或模型缺失，暂无法从框选区域提取文字。");
                return;
            }

            var extracted = OcrPostProcessor.ExtractTextInRegion(doc, targetRegion);
            if (string.IsNullOrWhiteSpace(extracted))
            {
                ShowStaticAiCard(
                    "提取文字 (OCR)",
                    "未识别到文字",
                    "所选区域内未检测到有效文字，可尝试扩大选区或调整边界。");
                return;
            }

            await _clipboardListener.WriteTextAsync(extracted);
            if (!IsVisible || !ReferenceEquals(_frame, capturedFrame))
            {
                return;
            }

            ShowStaticAiCard("提取文字 (OCR)", "已复制到剪贴板", extracted);
            _onStatusNotification?.Invoke("已提取区域文字并复制到剪贴板");
        }
        catch (Exception ex)
        {
            if (IsVisible && ReferenceEquals(_frame, capturedFrame))
            {
                ShowStaticAiCard("提取文字 (OCR)", "提取失败", ex.Message);
            }
        }
        finally
        {
            _isBusyAction = false;
        }
    }

    private async void OnImageSearchClick(object sender, RoutedEventArgs e)
    {
        if (_selectedRegion is null || _frame is null || _isBusyAction)
        {
            return;
        }

        _isBusyAction = true;
        ActionPillBorder.IsEnabled = false;
        SetStatusPill("正在准备以图搜图...", StatusInfoBrush);

        try
        {
            var pngBytes = _frame.EncodeCropPng(_selectedRegion);
            var res = await _imageSearchService.PrepareVisualSearchAsync(pngBytes);

            if (!IsVisible || _frame is null)
            {
                return;
            }

            if (!res.UsedDirectUpload)
            {
                await _clipboardListener.WriteImageWithSuppressionAsync(pngBytes);
                if (!string.IsNullOrWhiteSpace(res.FallbackReason))
                {
                    _onStatusNotification?.Invoke(res.FallbackReason);
                }
            }
            else
            {
                _onStatusNotification?.Invoke("已打开以图搜图页面");
            }

            if (!IsVisible || _frame is null)
            {
                return;
            }

            OpenExternalUrl(res.TargetUrl);
            CloseImmediately();
        }
        catch (Exception ex)
        {
            SetStatusPill($"以图搜图失败: {ex.Message}", StatusWarnBrush);
        }
        finally
        {
            _isBusyAction = false;
            ActionPillBorder.IsEnabled = true;
        }
    }

    private async void OnExplainRegionClick(object sender, RoutedEventArgs e)
    {
        if (_selectedRegion is null || _frame is null || _isBusyAction)
        {
            return;
        }

        var capturedFrame = _frame;
        var targetRegion = _selectedRegion;
        var config = _getConfig() ?? new EdgeSenseConfig();
        string? regionText = _ocrResult is not null
            ? OcrPostProcessor.ExtractTextInRegion(_ocrResult, targetRegion)
            : null;

        bool cloudActive = _aiChatRouter.IsCloudPrimaryActive(config);
        bool attachVisionImage = (cloudActive && config.CloudVisionEnabled)
            || ((!cloudActive || config.FallbackToLocalOnCloudError)
                && config.LocalVisionEnabled
                && _localAssetManager.ResolveEffectiveMmprojPath(config) is not null);

        byte[]? pngBytes = null;
        if (attachVisionImage)
        {
            pngBytes = capturedFrame.EncodeCropVisionPng(targetRegion, 1280);
        }
        else if (string.IsNullOrWhiteSpace(regionText) && (cloudActive || _localAssetManager.AreLocalAssetsReady(config)))
        {
            if (_ocrTask is not null)
            {
                ShowStaticAiCard("解释/总结区域", "识别中...", "当前未启用视觉理解，正在提取区域 OCR 文字...");
                var doc = await _ocrTask;
                if (!IsVisible || !ReferenceEquals(_frame, capturedFrame) || !Equals(_selectedRegion, targetRegion))
                {
                    return;
                }

                if (doc is not null)
                {
                    regionText = OcrPostProcessor.ExtractTextInRegion(doc, targetRegion);
                }
            }

            if (string.IsNullOrWhiteSpace(regionText))
            {
                ShowStaticAiCard(
                    "解释/总结区域",
                    "无法分析",
                    "当前未启用多模态视觉理解（或缺少 mmproj 视觉投影文件），且该区域未识别到文字。请在设置中启用视觉或框选含文字区域。");
                return;
            }
        }

        const string systemPrompt =
            "你是桌面视觉与内容理解助手 EdgeSense。请结合用户提供的截图区域与识别文字，" +
            "用简洁清晰的简体中文解释其核心内容、含义或要点。";

        var promptBuilder = new StringBuilder("请解释并总结这个屏幕区域的内容。");
        if (!string.IsNullOrWhiteSpace(capturedFrame.WindowTitle))
        {
            promptBuilder.Append($"\n窗口标题：{capturedFrame.WindowTitle}");
        }

        if (!string.IsNullOrWhiteSpace(regionText))
        {
            promptBuilder.Append($"\n区域识别文字：\n{regionText}");
        }

        var messages = new List<AiChatMessage>
        {
            new("user", promptBuilder.ToString(), pngBytes)
        };

        await StartAiStreamAsync("解释/总结区域", systemPrompt, messages, allowFollowUp: true);
    }

    private async void OnSaveRegionVaultClick(object sender, RoutedEventArgs e)
    {
        if (_selectedRegion is null || _frame is null || _isBusyAction)
        {
            return;
        }

        _isBusyAction = true;
        ActionPillBorder.IsEnabled = false;
        try
        {
            var pngBytes = _frame.EncodeCropPng(_selectedRegion);
            string title = BuildCaptureTitle(_frame.WindowTitle);
            var savedItem = await _vaultService.AddImageAsync(pngBytes, title, tags: "screenshot");
            _onVaultItemCreated?.Invoke(savedItem.Id);
            if (!IsVisible || _frame is null)
            {
                return;
            }

            _onStatusNotification?.Invoke("已存入智能收藏");
            CloseImmediately();
        }
        catch (Exception ex)
        {
            SetStatusPill($"存入智能收藏失败: {ex.Message}", StatusWarnBrush);
        }
        finally
        {
            _isBusyAction = false;
            ActionPillBorder.IsEnabled = true;
        }
    }

    private async void OnCopyRegionImageClick(object sender, RoutedEventArgs e)
    {
        if (_selectedRegion is null || _isBusyAction)
        {
            return;
        }

        await CopyRegionImageAndCloseAsync(_selectedRegion);
    }

    // Inline AI Card Events
    private void OnCloseAiCardClick(object sender, RoutedEventArgs e)
    {
        HideAiCard();
    }

    private void OnAiGoToSettingsClick(object sender, RoutedEventArgs e)
    {
        CloseImmediately();
        _onOpenSettingsRequested?.Invoke();
    }

    private void OnAiFollowUpTextChanged(object sender, TextChangedEventArgs e)
    {
        AiFollowUpPlaceholder.Visibility = string.IsNullOrEmpty(AiFollowUpTextBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private async void OnAiFollowUpKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            e.Handled = true;
            await SubmitFollowUpAsync();
        }
    }

    private async void OnAiFollowUpSendClick(object sender, RoutedEventArgs e)
    {
        await SubmitFollowUpAsync();
    }

    private async void OnAiCopyResultClick(object sender, RoutedEventArgs e)
    {
        var content = AiResponseTextBox.Text;
        if (string.IsNullOrWhiteSpace(content))
        {
            return;
        }

        try
        {
            await _clipboardListener.WriteTextAsync(content);
            AiCardStatusText.Text = "已复制结果";
            _onStatusNotification?.Invoke("已复制 AI 结果到剪贴板");
        }
        catch (Exception ex)
        {
            AiCardStatusText.Text = $"复制失败: {ex.Message}";
        }
    }

    private async void OnAiSaveVaultClick(object sender, RoutedEventArgs e)
    {
        var content = AiResponseTextBox.Text;
        if (string.IsNullOrWhiteSpace(content))
        {
            return;
        }

        AiSaveVaultButton.IsEnabled = false;
        try
        {
            string title = $"{_activeCardTitle} · {DateTime.Now:HH:mm:ss}";
            var savedItem = await _vaultService.AddTextAsync(content, title, tags: "screenshot,ai");
            _onVaultItemCreated?.Invoke(savedItem.Id);
            AiCardStatusText.Text = "已存入收藏";
            _onStatusNotification?.Invoke("已存入智能收藏");
        }
        catch (Exception ex)
        {
            AiCardStatusText.Text = $"收藏失败: {ex.Message}";
        }
        finally
        {
            AiSaveVaultButton.IsEnabled = true;
        }
    }

    private async Task CopyTextAndCloseAsync(string text)
    {
        _isBusyAction = true;
        ActionPillBorder.IsEnabled = false;
        try
        {
            await _clipboardListener.WriteTextAsync(text);
            _onStatusNotification?.Invoke("已复制选中文字到剪贴板");
            CloseImmediately();
        }
        catch (Exception ex)
        {
            SetStatusPill($"复制失败: {ex.Message}", StatusWarnBrush);
        }
        finally
        {
            _isBusyAction = false;
            ActionPillBorder.IsEnabled = true;
        }
    }

    private async Task CopyRegionImageAndCloseAsync(OcrNormalizedRect region)
    {
        if (_frame is null)
        {
            return;
        }

        _isBusyAction = true;
        ActionPillBorder.IsEnabled = false;
        try
        {
            var pngBytes = _frame.EncodeCropPng(region);
            await _clipboardListener.WriteImageAsync(pngBytes);
            _onStatusNotification?.Invoke("已复制区域截图到剪贴板");
            CloseImmediately();
        }
        catch (Exception ex)
        {
            SetStatusPill($"复制截图失败: {ex.Message}", StatusWarnBrush);
        }
        finally
        {
            _isBusyAction = false;
            ActionPillBorder.IsEnabled = true;
        }
    }

    private async Task StartAiStreamAsync(
        string cardTitle,
        string systemPrompt,
        List<AiChatMessage> initialMessages,
        bool allowFollowUp)
    {
        _activeCardTitle = cardTitle;
        _activeSystemPrompt = systemPrompt;
        _chatHistory.Clear();
        _chatHistory.AddRange(initialMessages);

        AiCardTitleText.Text = cardTitle;
        AiResponseTextBox.Text = string.Empty;
        AiFollowUpTextBox.Text = string.Empty;
        AiGoToSettingsButton.Visibility = Visibility.Collapsed;
        AiFollowUpRow.Visibility = allowFollowUp ? Visibility.Visible : Visibility.Collapsed;

        ShowAiCardNearSelection();

        if (allowFollowUp)
        {
            _ = AiFollowUpTextBox.Focus();
        }

        _ = await StreamIntoAiCardAsync(appendSeparator: false);
    }

    private async Task SubmitFollowUpAsync()
    {
        if (_isAiStreaming)
        {
            return;
        }

        var question = AiFollowUpTextBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(question))
        {
            return;
        }

        AiFollowUpTextBox.Text = string.Empty;
        var addedUserTurn = new AiChatMessage("user", question);
        _chatHistory.Add(addedUserTurn);

        if (!string.IsNullOrWhiteSpace(AiResponseTextBox.Text))
        {
            AiResponseTextBox.Text += $"\n\n── 追问：{question} ──\n";
        }

        bool hasOutput = await StreamIntoAiCardAsync(appendSeparator: true);
        if (!hasOutput && _chatHistory.Count > 0 && ReferenceEquals(_chatHistory[^1], addedUserTurn))
        {
            _chatHistory.RemoveAt(_chatHistory.Count - 1);
        }
    }

    private async Task<bool> StreamIntoAiCardAsync(bool appendSeparator)
    {
        CancelAndDisposeCts(ref _aiCts);
        var localCts = new CancellationTokenSource();
        _aiCts = localCts;
        var ct = localCts.Token;

        _isAiStreaming = true;
        AiFollowUpSendButton.IsEnabled = false;
        AiGoToSettingsButton.Visibility = Visibility.Collapsed;
        AiCardStatusText.Text = "生成中...";

        var baseText = appendSeparator ? AiResponseTextBox.Text : string.Empty;
        if (!appendSeparator)
        {
            AiResponseTextBox.Text = string.Empty;
        }

        var replyBuilder = new StringBuilder();
        bool completedWithOutput = false;

        using var streamBuffer = new StreamingTextBuffer(
            Dispatcher,
            delta =>
            {
                if (!ReferenceEquals(_aiCts, localCts) || ct.IsCancellationRequested || !IsVisible)
                {
                    return;
                }

                bool stickToBottom = AiResponseScroll.ScrollableHeight <= 1.0 ||
                                     AiResponseScroll.VerticalOffset >= AiResponseScroll.ScrollableHeight - 28.0;
                AiResponseTextBox.AppendText(delta);
                if (stickToBottom)
                {
                    AiResponseScroll.ScrollToEnd();
                }
            });

        try
        {
            var request = new AiChatRequest(_chatHistory.ToArray(), _activeSystemPrompt, Temperature: 0.3);
            await foreach (var chunk in _aiChatRouter.StreamChatAsync(request, ct))
            {
                if (!ReferenceEquals(_aiCts, localCts) || ct.IsCancellationRequested || !IsVisible)
                {
                    return completedWithOutput;
                }

                replyBuilder.Append(chunk);
                streamBuffer.Enqueue(chunk);
            }

            if (!ReferenceEquals(_aiCts, localCts) || ct.IsCancellationRequested || !IsVisible)
            {
                return completedWithOutput;
            }

            streamBuffer.FlushNow();

            if (replyBuilder.Length > 0)
            {
                _chatHistory.Add(new AiChatMessage("assistant", replyBuilder.ToString()));
                AiCardStatusText.Text = "已完成";
                completedWithOutput = true;
            }
            else if (string.IsNullOrWhiteSpace(AiResponseTextBox.Text))
            {
                AiResponseTextBox.Text = "（模型未返回内容）";
                AiCardStatusText.Text = "已完成";
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            streamBuffer.FlushNow();
            // Cancelled cleanly by Esc, right-click, card close, or new request.
        }
        catch (LocalLlmNotReadyException)
        {
            streamBuffer.FlushNow();
            if (ReferenceEquals(_aiCts, localCts) && !ct.IsCancellationRequested && IsVisible)
            {
                AiCardStatusText.Text = "本地模型未就绪";
                AiGoToSettingsButton.Visibility = Visibility.Visible;
                const string notReadyMessage =
                    "尚未下载本地 Qwen3-VL-8B-Instruct 模型或 llama-server 运行时，点击下方「前往设置下载模型」一键下载，或在设置中启用云端 API。";
                AiResponseTextBox.Text = string.IsNullOrWhiteSpace(baseText)
                    ? notReadyMessage
                    : $"{baseText}\n[{notReadyMessage}]";
                AiResponseScroll.ScrollToEnd();
            }
        }
        catch (Exception ex)
        {
            streamBuffer.FlushNow();
            if (ReferenceEquals(_aiCts, localCts) && !ct.IsCancellationRequested && IsVisible)
            {
                AiCardStatusText.Text = "请求失败";
                AiResponseTextBox.Text = string.IsNullOrWhiteSpace(baseText)
                    ? $"AI 请求失败：{ex.Message}"
                    : $"{baseText}\n[错误：{ex.Message}]";
                AiResponseScroll.ScrollToEnd();
            }
        }
        finally
        {
            if (ReferenceEquals(_aiCts, localCts))
            {
                _isAiStreaming = false;
                AiFollowUpSendButton.IsEnabled = true;

                if (completedWithOutput &&
                    !ct.IsCancellationRequested &&
                    IsVisible &&
                    AiFollowUpRow.Visibility == Visibility.Visible)
                {
                    _ = AiFollowUpTextBox.Focus();
                }
            }
        }

        return completedWithOutput;
    }

    private void ShowStaticAiCard(string title, string status, string bodyText)
    {
        CancelAndDisposeCts(ref _aiCts);
        _isAiStreaming = false;
        _activeCardTitle = title;
        _activeSystemPrompt = null;
        _chatHistory.Clear();

        AiCardTitleText.Text = title;
        AiCardStatusText.Text = status;
        AiResponseTextBox.Text = bodyText;
        AiGoToSettingsButton.Visibility = Visibility.Collapsed;
        AiFollowUpRow.Visibility = Visibility.Collapsed;
        ShowAiCardNearSelection();
    }

    private void ShowActionPill(bool isTextMode, Rect anchorDip)
    {
        ModeAButtonPanel.Visibility = isTextMode ? Visibility.Visible : Visibility.Collapsed;
        ModeBButtonPanel.Visibility = isTextMode ? Visibility.Collapsed : Visibility.Visible;

        ActionPillBorder.Visibility = Visibility.Visible;
        ActionPillBorder.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

        var (cw, ch) = GetCanvasSize();
        double pillW = ActionPillBorder.DesiredSize.Width;
        double pillH = ActionPillBorder.DesiredSize.Height;

        double targetX = Math.Clamp(anchorDip.Right - pillW, 12.0, Math.Max(12.0, cw - pillW - 12.0));
        double targetY = anchorDip.Bottom + 8.0;

        if (targetY + pillH + 12.0 > ch)
        {
            double aboveY = anchorDip.Top - pillH - 8.0;
            targetY = aboveY >= 60.0
                ? aboveY
                : Math.Clamp(anchorDip.Bottom - pillH - 12.0, 60.0, Math.Max(60.0, ch - pillH - 12.0));
        }

        Canvas.SetLeft(ActionPillBorder, targetX);
        Canvas.SetTop(ActionPillBorder, targetY);

        ActionPillTransform.Y = PillSlideOffsetDip;
        ActionPillBorder.Opacity = 0.25;

        _springAnimator.AnimateTo(
            PillSpringKey,
            PillSlideOffsetDip,
            0.0,
            y =>
            {
                ActionPillTransform.Y = y;
                double progress = 1.0 - Math.Clamp(Math.Abs(y) / PillSlideOffsetDip, 0.0, 1.0);
                ActionPillBorder.Opacity = 0.25 + 0.75 * progress;
            },
            SpringPresets.SnappyOpen,
            onSettled: () =>
            {
                ActionPillTransform.Y = 0.0;
                ActionPillBorder.Opacity = 1.0;
            });
    }

    private void ShowAiCardNearSelection()
    {
        AiCardBorder.Visibility = Visibility.Visible;
        AiCardBorder.Measure(new Size(460.0, 420.0));

        var (cw, ch) = GetCanvasSize();
        double cardW = Math.Max(460.0, AiCardBorder.DesiredSize.Width);
        double cardH = Math.Min(420.0, Math.Max(190.0, AiCardBorder.DesiredSize.Height));

        Rect anchor = _lastSelectionBoundsDip;
        if (anchor.IsEmpty || (anchor.Width <= 0 && anchor.Height <= 0))
        {
            anchor = new Rect(cw * 0.5 - 230.0, ch * 0.35, 460.0, 40.0);
        }

        double occupiedTop = anchor.Top;
        double occupiedBottom = anchor.Bottom;
        if (ActionPillBorder.IsVisible)
        {
            double pillTop = Canvas.GetTop(ActionPillBorder);
            if (!double.IsNaN(pillTop))
            {
                double pillHeight = Math.Max(ActionPillBorder.ActualHeight, ActionPillBorder.DesiredSize.Height);
                double pillBottom = pillTop + pillHeight;
                occupiedTop = Math.Min(occupiedTop, pillTop);
                occupiedBottom = Math.Max(occupiedBottom, pillBottom);
            }
        }

        double targetX = Math.Clamp(anchor.Left, 16.0, Math.Max(16.0, cw - cardW - 16.0));
        double targetY = occupiedBottom + 8.0;

        if (targetY + cardH + 16.0 > ch)
        {
            double aboveY = occupiedTop - cardH - 8.0;
            targetY = aboveY >= 64.0
                ? aboveY
                : Math.Clamp(ch - cardH - 20.0, 64.0, Math.Max(64.0, ch - cardH - 16.0));
        }

        Canvas.SetLeft(AiCardBorder, targetX);
        Canvas.SetTop(AiCardBorder, targetY);

        AiCardTransform.Y = CardSlideOffsetDip;
        AiCardBorder.Opacity = 0.25;

        _springAnimator.AnimateTo(
            AiCardSpringKey,
            CardSlideOffsetDip,
            0.0,
            y =>
            {
                AiCardTransform.Y = y;
                double progress = 1.0 - Math.Clamp(Math.Abs(y) / CardSlideOffsetDip, 0.0, 1.0);
                AiCardBorder.Opacity = 0.25 + 0.75 * progress;
            },
            SpringPresets.SnappyOpen,
            onSettled: () =>
            {
                AiCardTransform.Y = 0.0;
                AiCardBorder.Opacity = 1.0;
            });
    }

    private void HideAiCard()
    {
        CancelAndDisposeCts(ref _aiCts);
        _isAiStreaming = false;
        AiFollowUpSendButton.IsEnabled = true;
        _springAnimator.Cancel(AiCardSpringKey);
        AiCardBorder.Visibility = Visibility.Collapsed;
        AiGoToSettingsButton.Visibility = Visibility.Collapsed;
        AiFollowUpRow.Visibility = Visibility.Collapsed;
        AiResponseTextBox.Text = string.Empty;
        AiFollowUpTextBox.Text = string.Empty;
        AiCardStatusText.Text = string.Empty;
        _chatHistory.Clear();
        _activeSystemPrompt = null;
    }

    private void UpdateHoverCursor(Point dipPos)
    {
        if (_isDragging)
        {
            return;
        }

        bool altHeld = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
        if (!altHeld && TryHitOcrText(dipPos, out _, out _))
        {
            InteractionCanvas.Cursor = Cursors.IBeam;
        }
        else
        {
            InteractionCanvas.Cursor = Cursors.Cross;
        }
    }

    private bool TryHitOcrText(
        Point dipPos,
        out OcrLineResult? hitLine,
        out OcrNormalizedRect? anchorNormalized)
    {
        hitLine = null;
        anchorNormalized = null;

        if (_ocrResult is null || _ocrResult.Lines.Count == 0)
        {
            return false;
        }

        var (cw, ch) = GetCanvasSize();
        double nx = Math.Clamp(dipPos.X / cw, 0.0, 1.0);
        double ny = Math.Clamp(dipPos.Y / ch, 0.0, 1.0);
        double padX = 3.0 / cw;
        double padY = 3.0 / ch;

        foreach (var line in _ocrResult.Lines)
        {
            var b = OcrPostProcessor.ClampNormalizedRect(line.Bounds);
            if (nx >= b.X - padX &&
                nx <= b.X + b.Width + padX &&
                ny >= b.Y - padY &&
                ny <= b.Y + b.Height + padY)
            {
                hitLine = line;
                double clampedY = Math.Clamp(ny, b.Y, b.Y + b.Height);
                anchorNormalized = new OcrNormalizedRect(nx, clampedY, 0.0, 0.0);
                return true;
            }
        }

        return false;
    }

    private OcrNormalizedRect BuildEndAnchor(Point dipPos)
    {
        var (cw, ch) = GetCanvasSize();
        double nx = Math.Clamp(dipPos.X / cw, 0.0, 1.0);
        double ny = Math.Clamp(dipPos.Y / ch, 0.0, 1.0);

        if (TryHitOcrText(dipPos, out var line, out _) && line is not null)
        {
            var b = OcrPostProcessor.ClampNormalizedRect(line.Bounds);
            ny = Math.Clamp(ny, b.Y, b.Y + b.Height);
        }

        return new OcrNormalizedRect(nx, ny, 0.0, 0.0);
    }

    private void RenderTextHighlights(IReadOnlyList<OcrNormalizedRect> spans)
    {
        int needed = spans.Count;
        if (needed == 0)
        {
            HidePooledHighlights();
            return;
        }

        var (cw, ch) = GetCanvasSize();
        for (int i = 0; i < needed; i++)
        {
            var span = spans[i];
            Rectangle rect;
            if (i < _highlightPool.Count)
            {
                rect = _highlightPool[i];
            }
            else
            {
                rect = new Rectangle
                {
                    Fill = TextHighlightBrush,
                    RadiusX = 2.0,
                    RadiusY = 2.0
                };
                _highlightPool.Add(rect);
                TextHighlightCanvas.Children.Add(rect);
            }

            rect.Width = Math.Max(2.0, span.Width * cw);
            rect.Height = Math.Max(2.0, span.Height * ch);
            Canvas.SetLeft(rect, span.X * cw);
            Canvas.SetTop(rect, span.Y * ch);
            rect.Visibility = Visibility.Visible;
        }

        for (int i = needed; i < _highlightPool.Count; i++)
        {
            _highlightPool[i].Visibility = Visibility.Collapsed;
        }
    }

    private void HidePooledHighlights()
    {
        for (int i = 0; i < _highlightPool.Count; i++)
        {
            _highlightPool[i].Visibility = Visibility.Collapsed;
        }
    }

    private Rect ComputeUnionDipRect(IReadOnlyList<OcrNormalizedRect> spans)
    {
        var (cw, ch) = GetCanvasSize();
        double minX = double.PositiveInfinity;
        double minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity;
        double maxY = double.NegativeInfinity;

        foreach (var span in spans)
        {
            double l = span.X * cw;
            double t = span.Y * ch;
            double r = (span.X + span.Width) * cw;
            double b = (span.Y + span.Height) * ch;
            if (l < minX) minX = l;
            if (t < minY) minY = t;
            if (r > maxX) maxX = r;
            if (b > maxY) maxY = b;
        }

        return minX <= maxX && minY <= maxY
            ? new Rect(minX, minY, Math.Max(1.0, maxX - minX), Math.Max(1.0, maxY - minY))
            : Rect.Empty;
    }

    private void UpdateRegionVisuals(Rect hole)
    {
        var (cw, ch) = GetCanvasSize();
        double left = Math.Clamp(hole.Left, 0.0, cw);
        double top = Math.Clamp(hole.Top, 0.0, ch);
        double right = Math.Clamp(hole.Right, left, cw);
        double bottom = Math.Clamp(hole.Bottom, top, ch);
        double w = right - left;
        double h = bottom - top;

        // 4 lightweight axis-aligned Rectangle dimmer quads around the bright selection cutout
        DimTop.Fill = ActiveDimBrush;
        DimTop.Visibility = Visibility.Visible;
        Canvas.SetLeft(DimTop, 0.0);
        Canvas.SetTop(DimTop, 0.0);
        DimTop.Width = cw;
        DimTop.Height = top;

        DimBottom.Visibility = Visibility.Visible;
        Canvas.SetLeft(DimBottom, 0.0);
        Canvas.SetTop(DimBottom, bottom);
        DimBottom.Width = cw;
        DimBottom.Height = Math.Max(0.0, ch - bottom);

        DimLeft.Visibility = Visibility.Visible;
        Canvas.SetLeft(DimLeft, 0.0);
        Canvas.SetTop(DimLeft, top);
        DimLeft.Width = left;
        DimLeft.Height = h;

        DimRight.Visibility = Visibility.Visible;
        Canvas.SetLeft(DimRight, right);
        Canvas.SetTop(DimRight, top);
        DimRight.Width = Math.Max(0.0, cw - right);
        DimRight.Height = h;

        RegionBoxBorder.Visibility = Visibility.Visible;
        Canvas.SetLeft(RegionBoxBorder, left);
        Canvas.SetTop(RegionBoxBorder, top);
        RegionBoxBorder.Width = Math.Max(1.0, w);
        RegionBoxBorder.Height = Math.Max(1.0, h);

        if (_frame is { } frame)
        {
            int pxW = Math.Max(1, (int)Math.Round(w / cw * frame.WidthPx));
            int pxH = Math.Max(1, (int)Math.Round(h / ch * frame.HeightPx));
            string badgeText = $"{pxW} × {pxH} px";
            DimensionBadge.Visibility = Visibility.Visible;
            if (!string.Equals(badgeText, _lastDimensionBadgeText, StringComparison.Ordinal))
            {
                _lastDimensionBadgeText = badgeText;
                DimensionBadgeText.Text = badgeText;
                DimensionBadge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                _lastDimensionBadgeSize = DimensionBadge.DesiredSize;
            }

            double badgeW = _lastDimensionBadgeSize.Width;
            double badgeH = _lastDimensionBadgeSize.Height;
            double badgeX = Math.Clamp(left, 6.0, Math.Max(6.0, cw - badgeW - 6.0));
            double badgeY = top >= badgeH + 10.0 ? top - badgeH - 6.0 : top + 6.0;
            Canvas.SetLeft(DimensionBadge, badgeX);
            Canvas.SetTop(DimensionBadge, badgeY);
        }
    }

    private void UpdateIdleDimmer()
    {
        var (cw, ch) = GetCanvasSize();
        DimTop.Fill = IdleDimBrush;
        DimTop.Visibility = Visibility.Visible;
        Canvas.SetLeft(DimTop, 0.0);
        Canvas.SetTop(DimTop, 0.0);
        DimTop.Width = cw;
        DimTop.Height = ch;

        DimBottom.Visibility = Visibility.Collapsed;
        DimLeft.Visibility = Visibility.Collapsed;
        DimRight.Visibility = Visibility.Collapsed;
    }

    private void ClearSelectionVisualsOnly()
    {
        _springAnimator.Cancel(PillSpringKey);
        ActionPillBorder.Visibility = Visibility.Collapsed;
        ModeAButtonPanel.Visibility = Visibility.Collapsed;
        ModeBButtonPanel.Visibility = Visibility.Collapsed;

        RegionBoxBorder.Visibility = Visibility.Collapsed;
        DimensionBadge.Visibility = Visibility.Collapsed;
        HidePooledHighlights();
        UpdateIdleDimmer();
    }

    private void ResetInteractionState(bool clearFrame)
    {
        StopPendingDragCoalescing();
        _isDragging = false;
        _dragMode = DragMode.None;
        _textStartAnchor = null;
        _selectedText = string.Empty;
        _selectedRegion = null;
        _lastSelectionBoundsDip = Rect.Empty;
        _isBusyAction = false;
        _isAiStreaming = false;

        if (InteractionCanvas.IsMouseCaptured)
        {
            InteractionCanvas.ReleaseMouseCapture();
        }

        CancelAndDisposeCts(ref _aiCts);
        HideAiCard();
        ClearSelectionVisualsOnly();
        ActionPillBorder.IsEnabled = true;

        if (clearFrame)
        {
            CancelAndDisposeCts(ref _ocrCts);
            _ocrTask = null;
            _ocrResult = null;
            var oldFrame = _frame;
            _frame = null;
            CaptureImage.Source = null;
            oldFrame?.Dispose();
        }
    }

    private void SetStatusPill(string message, Brush dotBrush)
    {
        StatusDot.Fill = dotBrush;
        StatusPillText.Text = message;
        StatusPillText.ToolTip = message;
    }

    private (double Width, double Height) GetCanvasSize()
    {
        double w = InteractionCanvas.ActualWidth > 0
            ? InteractionCanvas.ActualWidth
            : (RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth : Math.Max(1.0, Width));
        double h = InteractionCanvas.ActualHeight > 0
            ? InteractionCanvas.ActualHeight
            : (RootGrid.ActualHeight > 0 ? RootGrid.ActualHeight : Math.Max(1.0, Height));
        return (Math.Max(1.0, w), Math.Max(1.0, h));
    }

    private Point ClampToCanvas(Point pt)
    {
        var (cw, ch) = GetCanvasSize();
        return new Point(Math.Clamp(pt.X, 0.0, cw), Math.Clamp(pt.Y, 0.0, ch));
    }

    private Rect NormalizedToCanvasRect(OcrNormalizedRect normalized)
    {
        var (cw, ch) = GetCanvasSize();
        var c = OcrPostProcessor.ClampNormalizedRect(normalized);
        return new Rect(c.X * cw, c.Y * ch, c.Width * cw, c.Height * ch);
    }

    private static Rect MakeRect(Point a, Point b)
    {
        double x = Math.Min(a.X, b.X);
        double y = Math.Min(a.Y, b.Y);
        double w = Math.Abs(a.X - b.X);
        double h = Math.Abs(a.Y - b.Y);
        return new Rect(x, y, w, h);
    }

    private static string BuildCaptureTitle(string? windowTitle)
    {
        if (!string.IsNullOrWhiteSpace(windowTitle))
        {
            var trimmed = windowTitle.Trim();
            if (trimmed.Length > 60)
            {
                trimmed = trimmed[..60];
            }

            return $"截图 · {trimmed}";
        }

        return $"截图 {DateTime.Now:HH:mm:ss}";
    }

    private static void OpenExternalUrl(string url)
    {
        Process.Start(new ProcessStartInfo(url)
        {
            UseShellExecute = true
        });
    }

    private static void CancelAndDisposeCts(ref CancellationTokenSource? cts)
    {
        var current = Interlocked.Exchange(ref cts, null);
        if (current is null)
        {
            return;
        }

        try
        {
            current.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }
        finally
        {
            current.Dispose();
        }
    }

    private static Brush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private enum DragMode
    {
        None,
        TextSelection,
        RegionBox
    }
}

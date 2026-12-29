using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using EdgeSense.Core.Ai;
using EdgeSense.Core.Audio;
using EdgeSense.Core.Config;
using EdgeSense.Core.Ocr;
using EdgeSense.Core.Semantic;
using EdgeSense.Shell.Capture;

namespace EdgeSense.Shell.Windows;

public partial class DrawerWindow
{
    private const string PageSummarySystemPrompt =
        "你是桌面智能阅读与工作台助手 EdgeSense。请根据提供的窗口标题、OCR 提取文本（及可选的窗口截图），" +
        "使用简洁清晰的简体中文输出结构化总结，包含「核心结论」（3~5 条）与「关键细节」；" +
        "在后续追问中继续围绕当前页面上下文准确回答，不编造页面中不存在的信息。";

    private List<AiChatMessage> _aiChatHistory => _sessionState.AiChatHistory;

    private CancellationTokenSource? _aiSummaryCts;
    private bool _isAiStreaming;

    private string _currentSummarySourceTitle
    {
        get => _sessionState.SummarySourceTitle;
        set => _sessionState.SummarySourceTitle = value;
    }

    private bool _hasActivePageContext
    {
        get => _sessionState.HasActivePageContext;
        set => _sessionState.HasActivePageContext = value;
    }

    private void HydrateAiAssistantFromSession()
    {
        AiSourceTitleText.Text = _sessionState.SummarySourceTitle;
        AiSourceMetaText.Text = _sessionState.SummarySourceMeta;
        AiConversationTextBox.Text = _sessionState.ConversationText;
        if (!string.IsNullOrEmpty(_sessionState.ConversationText))
        {
            AiConversationScroll.ScrollToEnd();
        }
    }

    private void SyncAiAssistantToSession()
    {
        _sessionState.SummarySourceTitle = AiSourceTitleText.Text ?? DrawerSessionState.DefaultSummarySourceTitle;
        _sessionState.SummarySourceMeta = AiSourceMetaText.Text ?? DrawerSessionState.DefaultSummarySourceMeta;
        _sessionState.ConversationText = AiConversationTextBox.Text ?? string.Empty;
    }

    private static bool IsScrollNearBottom(ScrollViewer scrollViewer) =>
        scrollViewer.ScrollableHeight <= 1.0 ||
        scrollViewer.VerticalOffset >= scrollViewer.ScrollableHeight - 28.0;

    public async Task StartPageSummaryAsync(CapturedFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);

        if (!IsVisible || _activeTab != DrawerTab.AiAssistant)
        {
            OpenTab(DrawerTab.AiAssistant);
        }

        CancelAndDisposeCts(ref _aiSummaryCts);
        var localCts = new CancellationTokenSource();
        _aiSummaryCts = localCts;
        var ct = localCts.Token;

        _aiChatHistory.Clear();
        _hasActivePageContext = false;

        string windowTitle = string.IsNullOrWhiteSpace(frame.WindowTitle)
            ? "当前屏幕"
            : frame.WindowTitle.Trim();
        _currentSummarySourceTitle = windowTitle;

        AiSourceTitleText.Text = windowTitle;
        AiSourceMetaText.Text = $"{frame.WidthPx} × {frame.HeightPx} px · 正在提取当前窗口文字与画面...";
        AiConversationTextBox.Text = "正在提取当前窗口文字与画面...";
        AiFollowUpBox.Text = string.Empty;
        AiMissingModelBanner.Visibility = Visibility.Collapsed;
        SetAiStreamingUiState(isStreaming: true, statusText: "正在识别文字 (OCR)...");

        OcrDocumentResult? ocrResult = null;
        string? ocrError = null;
        byte[]? pngBytes = null;
        int frameWidthPx = frame.WidthPx;
        int frameHeightPx = frame.HeightPx;
        bool attachVisionImage = false;
        var promptBuilder = new StringBuilder();

        try
        {
            using (var pixelLease = frame.TryAcquirePixelLease())
            {
                if (pixelLease is not null)
                {
                    try
                    {
                        ocrResult = await _aiWorkerClient.RunOcrAsync(
                            frame.BgraPixels,
                            frameWidthPx,
                            frameHeightPx,
                            frame.StrideBytes,
                            _config.OcrDevicePreference,
                            ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        if (ReferenceEquals(_aiSummaryCts, localCts))
                        {
                            SetAiStreamingUiState(isStreaming: false, statusText: "已取消");
                        }

                        return;
                    }
                    catch (Exception ex)
                    {
                        ocrError = ex.Message;
                    }
                }
            }

            if (!ReferenceEquals(_aiSummaryCts, localCts) || ct.IsCancellationRequested)
            {
                return;
            }

            string ocrText = string.Empty;
            if (ocrResult is { Lines.Count: > 0 })
            {
                var sortedLines = OcrPostProcessor.SortReadingOrder(ocrResult.Lines);
                ocrText = string.Join(
                    "\n",
                    sortedLines.Select(static line => line.Text).Where(static text => !string.IsNullOrWhiteSpace(text)));
            }

            bool cloudActive = _aiChatRouter.IsCloudPrimaryActive(_config);
            attachVisionImage = (cloudActive && _config.CloudVisionEnabled)
                || ((!cloudActive || _config.FallbackToLocalOnCloudError)
                    && _config.LocalVisionEnabled
                    && _localLlmAssetManager.ResolveEffectiveMmprojPath(_config) is not null);

            if (string.IsNullOrWhiteSpace(ocrText) &&
                !attachVisionImage &&
                (cloudActive || _localLlmAssetManager.AreLocalAssetsReady(_config)))
            {
                string reason = ocrError is not null
                    ? $"本地 OCR 文字提取失败：{ocrError}"
                    : "当前窗口未识别到有效文字。";

                AiSourceMetaText.Text = $"{frameWidthPx} × {frameHeightPx} px · OCR 未提取到可用文本";
                AiConversationTextBox.Text =
                    $"{reason}\n\n当前未开启多模态视觉理解（或缺少 mmproj 视觉投影文件），暂无法仅凭图像总结页面内容。\n请在「⚙ 设置」中启用视觉理解或下载 PP-OCRv4 模型后重试。";
                SyncAiAssistantToSession();
                SetAiStreamingUiState(isStreaming: false, statusText: ocrError is not null ? "OCR 不可用" : "未检测到文字");
                return;
            }

            promptBuilder.AppendLine("请对以下当前窗口内容进行结构化总结，格式要求：");
            promptBuilder.AppendLine("1. 核心结论（3~5 条精炼要点）");
            promptBuilder.AppendLine("2. 关键细节（重要数据、步骤、实体或待办信息）");
            promptBuilder.AppendLine();
            promptBuilder.AppendLine($"窗口标题：{windowTitle}");
            promptBuilder.AppendLine($"画面尺寸：{frameWidthPx} × {frameHeightPx} px");

            if (!string.IsNullOrWhiteSpace(ocrText))
            {
                promptBuilder.AppendLine();
                promptBuilder.AppendLine("提取到的窗口文字（按阅读顺序）：");
                promptBuilder.AppendLine(ocrText);
            }
            else
            {
                promptBuilder.AppendLine();
                promptBuilder.AppendLine(
                    $"（本地 OCR 未提取到有效文字{(ocrError is not null ? $"：{ocrError}" : string.Empty)}，请结合附带的窗口截图进行理解与总结。）");
            }

            pngBytes = attachVisionImage ? frame.EncodeVisionPng(1280) : null;
        }
        finally
        {
            frame.Dispose();
        }

        AiSourceMetaText.Text = ocrResult is not null
            ? $"{frameWidthPx} × {frameHeightPx} px · OCR {ocrResult.Lines.Count} 行 ({ocrResult.DeviceUsed}){(attachVisionImage ? " + 视觉" : string.Empty)}"
            : $"{frameWidthPx} × {frameHeightPx} px · {(attachVisionImage ? "仅视觉图像" : "无文字上下文")}";

        _aiChatHistory.Add(new AiChatMessage("user", promptBuilder.ToString(), pngBytes));
        _hasActivePageContext = true;
        AiConversationTextBox.Text = string.Empty;
        SyncAiAssistantToSession();

        _ = await StreamConversationTurnAsync(localCts, appendSeparator: false);
    }

    private void CancelAiAssistantWork()
    {
        CancelAndDisposeCts(ref _aiSummaryCts);
        if (_isAiStreaming)
        {
            SetAiStreamingUiState(isStreaming: false, statusText: "已停止");
        }
    }

    private async Task<bool> StreamConversationTurnAsync(CancellationTokenSource localCts, bool appendSeparator)
    {
        var ct = localCts.Token;
        AiMissingModelBanner.Visibility = Visibility.Collapsed;
        SetAiStreamingUiState(isStreaming: true, statusText: "AI 正在生成总结...");

        string baseText = appendSeparator ? AiConversationTextBox.Text : string.Empty;
        if (!appendSeparator)
        {
            AiConversationTextBox.Text = string.Empty;
        }

        var replyBuilder = new StringBuilder();
        string finalStatus = "已完成";
        bool completedWithOutput = false;

        using var streamBuffer = new StreamingTextBuffer(
            Dispatcher,
            delta =>
            {
                if (!ReferenceEquals(_aiSummaryCts, localCts) || ct.IsCancellationRequested)
                {
                    return;
                }

                bool stickToBottom = IsScrollNearBottom(AiConversationScroll);
                AiConversationTextBox.AppendText(delta);
                if (stickToBottom)
                {
                    AiConversationScroll.ScrollToEnd();
                }
            });

        try
        {
            var request = new AiChatRequest(_aiChatHistory.ToArray(), PageSummarySystemPrompt, Temperature: 0.3);
            await foreach (var chunk in _aiChatRouter.StreamChatAsync(request, ct))
            {
                if (!ReferenceEquals(_aiSummaryCts, localCts) || ct.IsCancellationRequested)
                {
                    return completedWithOutput;
                }

                replyBuilder.Append(chunk);
                streamBuffer.Enqueue(chunk);
            }

            if (!ReferenceEquals(_aiSummaryCts, localCts) || ct.IsCancellationRequested)
            {
                return completedWithOutput;
            }

            streamBuffer.FlushNow();

            if (replyBuilder.Length > 0)
            {
                _aiChatHistory.Add(new AiChatMessage("assistant", replyBuilder.ToString()));
                completedWithOutput = true;
            }
            else if (string.IsNullOrWhiteSpace(AiConversationTextBox.Text))
            {
                AiConversationTextBox.Text = "（模型未返回内容）";
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            streamBuffer.FlushNow();
            finalStatus = "已停止";
        }
        catch (LocalLlmNotReadyException)
        {
            streamBuffer.FlushNow();
            if (ReferenceEquals(_aiSummaryCts, localCts) && !ct.IsCancellationRequested)
            {
                finalStatus = "本地模型未就绪";
                AiMissingModelBanner.Visibility = Visibility.Visible;
                const string notReadyMessage =
                    "尚未下载本地 Qwen3-VL-8B-Instruct 模型或 llama-server 运行时，点击下方「前往设置下载模型」一键下载，或在设置中启用云端 API。";
                AiConversationTextBox.Text = string.IsNullOrWhiteSpace(baseText)
                    ? notReadyMessage
                    : $"{baseText}\n[{notReadyMessage}]";
                AiConversationScroll.ScrollToEnd();
            }
        }
        catch (Exception ex)
        {
            streamBuffer.FlushNow();
            if (ReferenceEquals(_aiSummaryCts, localCts) && !ct.IsCancellationRequested)
            {
                finalStatus = "请求失败";
                AiConversationTextBox.Text = string.IsNullOrWhiteSpace(baseText)
                    ? $"AI 总结请求失败：{ex.Message}"
                    : $"{baseText}\n[请求失败：{ex.Message}]";
                AiConversationScroll.ScrollToEnd();
            }
        }
        finally
        {
            SyncAiAssistantToSession();
            if (ReferenceEquals(_aiSummaryCts, localCts))
            {
                SetAiStreamingUiState(isStreaming: false, statusText: finalStatus);

                if (completedWithOutput &&
                    !ct.IsCancellationRequested &&
                    _activeTab == DrawerTab.AiAssistant &&
                    IsVisible)
                {
                    _ = AiFollowUpBox.Focus();
                }
            }
        }

        return completedWithOutput;
    }

    private async Task SubmitAiFollowUpAsync()
    {
        if (_isAiStreaming)
        {
            return;
        }

        if (!_hasActivePageContext || _aiChatHistory.Count == 0)
        {
            ShowStatus("请先使用「总结当前页」或「重新总结当前窗口」捕获页面上下文", StatusSeverity.Warning);
            return;
        }

        var question = AiFollowUpBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(question))
        {
            return;
        }

        AiFollowUpBox.Text = string.Empty;
        var addedUserTurn = new AiChatMessage("user", question);
        _aiChatHistory.Add(addedUserTurn);

        if (!string.IsNullOrWhiteSpace(AiConversationTextBox.Text))
        {
            AiConversationTextBox.Text += $"\n\n── 追问：{question} ──\n";
            AiConversationScroll.ScrollToEnd();
        }

        CancelAndDisposeCts(ref _aiSummaryCts);
        var localCts = new CancellationTokenSource();
        _aiSummaryCts = localCts;

        bool hasOutput = await StreamConversationTurnAsync(localCts, appendSeparator: true);
        if (!hasOutput && _aiChatHistory.Count > 0 && ReferenceEquals(_aiChatHistory[^1], addedUserTurn))
        {
            _aiChatHistory.RemoveAt(_aiChatHistory.Count - 1);
        }
    }

    private void OnAiGoToSettingsClick(object sender, RoutedEventArgs e)
    {
        SelectTab(DrawerTab.Settings);
    }

    private void SetAiStreamingUiState(bool isStreaming, string statusText)
    {
        _isAiStreaming = isStreaming;
        AiStreamStatusText.Text = statusText;
        AiFollowUpActionButton.Content = isStreaming ? "停止" : "发送";
        AiFollowUpActionButton.Style = (Style)FindResource(
            isStreaming ? "GlassDangerButtonStyle" : "GlassPrimaryButtonStyle");
    }

    private void OnAiResummarizeClick(object sender, RoutedEventArgs e)
    {
        SummarizeCurrentPageRequested?.Invoke(this, EventArgs.Empty);
    }

    private async void OnAiCopySummaryClick(object sender, RoutedEventArgs e)
    {
        var content = AiConversationTextBox.Text;
        if (!_hasActivePageContext || string.IsNullOrWhiteSpace(content))
        {
            ShowStatus("暂无可复制的页面总结内容", StatusSeverity.Info);
            return;
        }

        try
        {
            await _clipboardListener.WriteTextAsync(content);
            AiStreamStatusText.Text = "已复制";
            ShowStatus("已复制总结内容到剪贴板", StatusSeverity.Success);
        }
        catch (Exception ex)
        {
            ShowStatus($"复制失败：{ex.Message}", StatusSeverity.Error);
        }
    }

    private async void OnAiSaveSummaryVaultClick(object sender, RoutedEventArgs e)
    {
        var content = AiConversationTextBox.Text;
        if (!_hasActivePageContext || string.IsNullOrWhiteSpace(content))
        {
            ShowStatus("暂无可收藏的页面总结内容", StatusSeverity.Info);
            return;
        }

        AiSaveSummaryVaultButton.IsEnabled = false;
        try
        {
            string titlePrefix = _currentSummarySourceTitle.Length > 48
                ? _currentSummarySourceTitle[..48]
                : _currentSummarySourceTitle;
            string title = $"页面总结 · {titlePrefix} · {DateTime.Now:HH:mm}";
            var saved = await _vaultService.AddTextAsync(content, title, tags: "summary,ai");
            NotifyVaultItemCreated(saved.Id);
            AiStreamStatusText.Text = "已存入收藏";
            ShowStatus("已将页面总结存入智能收藏", StatusSeverity.Success);
        }
        catch (Exception ex)
        {
            ShowStatus($"存入智能收藏失败：{ex.Message}", StatusSeverity.Error);
        }
        finally
        {
            AiSaveSummaryVaultButton.IsEnabled = true;
        }
    }

    private void OnAiFollowUpBoxTextChanged(object sender, TextChangedEventArgs e)
    {
        AiFollowUpPlaceholder.Visibility = string.IsNullOrEmpty(AiFollowUpBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private async void OnAiFollowUpBoxPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0 && !_isAiStreaming)
        {
            e.Handled = true;
            await SubmitAiFollowUpAsync();
        }
    }

    private async void OnAiFollowUpActionClick(object sender, RoutedEventArgs e)
    {
        if (_isAiStreaming)
        {
            CancelAiAssistantWork();
            return;
        }

        await SubmitAiFollowUpAsync();
    }

    private void UpdateLocalLlmStatusUi()
    {
        var statuses = _localLlmAssetManager.GetStatus(_config, verifyIntegrity: false);
        var modelStatus = statuses.FirstOrDefault(static s => s.Kind == LocalLlmAssetKind.ModelGguf);
        var mmprojStatus = statuses.FirstOrDefault(static s => s.Kind == LocalLlmAssetKind.MmprojGguf);
        var runtimeStatuses = statuses.Where(static s => s.Kind == LocalLlmAssetKind.RuntimeZip).ToList();

        bool modelReady = modelStatus?.IsReady == true;
        bool mmprojReady = mmprojStatus?.IsReady == true;
        bool runtimeReady = runtimeStatuses.Count > 0 && runtimeStatuses.All(static s => s.IsReady);
        int readyCount = statuses.Count(static s => s.IsReady);
        int totalCount = statuses.Count;
        long partialBytes = statuses.Where(static s => !s.IsReady).Sum(static s => s.BytesOnDisk);

        if (modelReady && runtimeReady && mmprojReady)
        {
            LocalLlmStatusText.Foreground = (Brush)FindResource("SuccessGreenBrush");
            LocalLlmStatusText.Text = "模型状态：已就绪（Qwen3-VL-8B-Instruct Q4_K_M + mmproj-Q8_0 + llama-server）";
        }
        else if (modelReady && runtimeReady)
        {
            LocalLlmStatusText.Foreground = (Brush)FindResource("AccentBlueBrush");
            LocalLlmStatusText.Text = "模型状态：文本引擎已就绪（未检测到 mmproj 视觉投影文件，仅文本模式）";
        }
        else
        {
            LocalLlmStatusText.Foreground = (Brush)FindResource("WarningAmberBrush");
            var missingParts = new List<string>(3);
            if (!modelReady) missingParts.Add("模型 GGUF");
            if (!mmprojReady) missingParts.Add("视觉 mmproj");
            if (!runtimeReady) missingParts.Add("llama-server 运行时");
            var resumeHint = partialBytes > 0 ? $" · 已缓存断点 {FormatBytes(partialBytes)}" : string.Empty;
            LocalLlmStatusText.Text =
                $"模型状态：未完整就绪 ({readyCount}/{totalCount})，缺少：{string.Join("、", missingParts)}{resumeHint}";
        }

        LocalLlmDirText.Text =
            $"模型目录：{_localLlmAssetManager.GetLlmModelsDir()}\n运行时目录：{_localLlmAssetManager.GetLlamaRuntimeDir()}";
    }

    private void ResetLocalLlmDownloadUi()
    {
        DownloadLocalLlmButton.IsEnabled = true;
        CancelLocalLlmDownloadButton.Visibility = Visibility.Collapsed;
        CancelLocalLlmDownloadButton.IsEnabled = true;
        LocalLlmProgressBar.Visibility = Visibility.Collapsed;
        LocalLlmProgressBar.IsIndeterminate = false;
        LocalLlmProgressBar.Value = 0;
        LocalLlmDownloadDetailText.Visibility = Visibility.Collapsed;
        LocalLlmDownloadDetailText.Text = string.Empty;
    }

    private void ResetOcrDownloadUi()
    {
        DownloadOcrModelsButton.IsEnabled = true;
        OcrModelProgressBar.Visibility = Visibility.Collapsed;
        OcrModelProgressBar.IsIndeterminate = false;
        OcrModelProgressBar.Value = 0;
    }

    private async void OnDownloadLocalLlmClick(object sender, RoutedEventArgs e)
    {
        if (_localLlmDownloadCts is not null)
        {
            return;
        }

        var localCts = new CancellationTokenSource();
        _localLlmDownloadCts = localCts;
        var ct = localCts.Token;

        try
        {
            DownloadLocalLlmButton.IsEnabled = false;
            CancelLocalLlmDownloadButton.Visibility = Visibility.Visible;
            CancelLocalLlmDownloadButton.IsEnabled = true;
            LocalLlmProgressBar.Visibility = Visibility.Visible;
            LocalLlmProgressBar.IsIndeterminate = true;
            LocalLlmProgressBar.Value = 0;
            LocalLlmDownloadDetailText.Visibility = Visibility.Visible;
            LocalLlmDownloadDetailText.Text = "正在校验现有文件与断点状态...";
            LocalLlmStatusText.Foreground = (Brush)FindResource("AccentBlueBrush");
            LocalLlmStatusText.Text = "正在准备下载 / 断点续传 Qwen3-VL-8B-Instruct 与 llama-server...";

            long lastUiTick = 0;
            string? lastAssetId = null;

            var progress = new Progress<LocalLlmDownloadProgress>(update =>
            {
                if (!ReferenceEquals(_localLlmDownloadCts, localCts) || ct.IsCancellationRequested)
                {
                    return;
                }

                long now = Stopwatch.GetTimestamp();
                bool assetChanged = !string.Equals(lastAssetId, update.AssetId, StringComparison.Ordinal);
                bool completedAsset = update.TotalBytes is > 0 && update.BytesDownloaded >= update.TotalBytes.Value;
                if (!assetChanged && !completedAsset && lastUiTick != 0 &&
                    Stopwatch.GetElapsedTime(lastUiTick, now) < TimeSpan.FromMilliseconds(90))
                {
                    return;
                }

                lastUiTick = now;
                lastAssetId = update.AssetId;

                var speedText = update.BytesPerSecond > 0
                    ? $" · {FormatBytes((long)Math.Round(update.BytesPerSecond))}/s"
                    : string.Empty;

                if (update.TotalBytes is > 0)
                {
                    double pct = Math.Clamp((double)update.BytesDownloaded / update.TotalBytes.Value * 100.0, 0.0, 100.0);
                    LocalLlmProgressBar.IsIndeterminate = false;
                    LocalLlmProgressBar.Value = pct;
                    LocalLlmStatusText.Text = $"正在下载 {update.DisplayName} ({pct:F1}%)";
                    LocalLlmDownloadDetailText.Text =
                        $"{FormatBytes(update.BytesDownloaded)} / {FormatBytes(update.TotalBytes.Value)}{speedText}";
                }
                else
                {
                    LocalLlmProgressBar.IsIndeterminate = true;
                    LocalLlmStatusText.Text = $"正在下载 {update.DisplayName}...";
                    LocalLlmDownloadDetailText.Text = $"已下载 {FormatBytes(update.BytesDownloaded)}{speedText}";
                }
            });

            await _localLlmAssetManager.EnsureAssetsDownloadedAsync(progress, ct);
            if (!ReferenceEquals(_localLlmDownloadCts, localCts) || ct.IsCancellationRequested)
            {
                return;
            }

            ShowStatus("本地 Qwen3-VL-8B-Instruct 模型与 llama-server 运行时已就绪", StatusSeverity.Success);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (ReferenceEquals(_localLlmDownloadCts, localCts))
            {
                ShowStatus("已取消本地模型下载，已下载分片 (.part) 已保留，可随时继续", StatusSeverity.Info);
            }
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_localLlmDownloadCts, localCts))
            {
                ShowStatus($"本地模型下载失败：{ex.Message}", StatusSeverity.Error);
            }
        }
        finally
        {
            if (ReferenceEquals(_localLlmDownloadCts, localCts))
            {
                _localLlmDownloadCts = null;
                ResetLocalLlmDownloadUi();
                UpdateLocalLlmStatusUi();
            }

            localCts.Dispose();
        }
    }

    private void OnCancelLocalLlmDownloadClick(object sender, RoutedEventArgs e)
    {
        if (_localLlmDownloadCts is null)
        {
            return;
        }

        CancelLocalLlmDownloadButton.IsEnabled = false;
        LocalLlmDownloadDetailText.Visibility = Visibility.Visible;
        LocalLlmDownloadDetailText.Text = "正在取消下载并保存断点...";
        RequestCancel(_localLlmDownloadCts);
    }

    private void UpdateOcrModelStatusUi()
    {
        var statuses = _ocrModelManager.GetStatus();
        int readyCount = statuses.Count(static s => s.IsPresent);
        int totalCount = statuses.Count;

        if (readyCount == totalCount)
        {
            OcrModelStatusText.Foreground = (Brush)FindResource("SuccessGreenBrush");
            OcrModelStatusText.Text = $"模型状态：已就绪 ({readyCount}/{totalCount})";
        }
        else
        {
            OcrModelStatusText.Foreground = (Brush)FindResource("WarningAmberBrush");
            OcrModelStatusText.Text = $"模型状态：缺少 {totalCount - readyCount}/{totalCount} 个文件（已就绪 {readyCount}/{totalCount}）";
        }

        OcrModelDirText.Text = $"存储目录：{_ocrModelManager.GetOcrModelsDir()}";
    }

    private async void OnDownloadOcrModelsClick(object sender, RoutedEventArgs e)
    {
        if (_ocrDownloadCts is not null)
        {
            return;
        }

        var localCts = new CancellationTokenSource();
        _ocrDownloadCts = localCts;
        var ct = localCts.Token;

        try
        {
            DownloadOcrModelsButton.IsEnabled = false;
            OcrModelProgressBar.Visibility = Visibility.Visible;
            OcrModelProgressBar.IsIndeterminate = true;
            OcrModelProgressBar.Value = 0;
            OcrModelStatusText.Foreground = (Brush)FindResource("AccentBlueBrush");
            OcrModelStatusText.Text = "正在校验 / 下载 PP-OCRv4 模型...";

            var progress = new Progress<OcrDownloadProgress>(update =>
            {
                if (!ReferenceEquals(_ocrDownloadCts, localCts) || ct.IsCancellationRequested)
                {
                    return;
                }

                if (update.TotalBytes is > 0)
                {
                    double pct = Math.Clamp((double)update.BytesDownloaded / update.TotalBytes.Value * 100.0, 0.0, 100.0);
                    OcrModelProgressBar.IsIndeterminate = false;
                    OcrModelProgressBar.Value = pct;
                    OcrModelStatusText.Text = $"正在下载 {update.FileName} ({pct:F0}%)...";
                }
                else
                {
                    OcrModelProgressBar.IsIndeterminate = true;
                    OcrModelStatusText.Text = $"正在处理 {update.FileName} ({FormatBytes(update.BytesDownloaded)})...";
                }
            });

            await _ocrModelManager.EnsureModelsDownloadedAsync(progress, ct);
            if (!ReferenceEquals(_ocrDownloadCts, localCts) || ct.IsCancellationRequested)
            {
                return;
            }

            ShowStatus("PP-OCRv4 OCR 模型已就绪并通过 SHA-256 校验", StatusSeverity.Success);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Status UI is refreshed in finally after cancellation unwinds.
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_ocrDownloadCts, localCts))
            {
                ShowStatus($"OCR 模型下载/校验失败：{ex.Message}", StatusSeverity.Error);
            }
        }
        finally
        {
            if (ReferenceEquals(_ocrDownloadCts, localCts))
            {
                _ocrDownloadCts = null;
                ResetOcrDownloadUi();
                UpdateOcrModelStatusUi();
            }

            localCts.Dispose();
        }
    }

    private void UpdateBgmModelStatusUi()
    {
        var statuses = _bgmModelManager.GetStatus(verifyIntegrity: false);
        int readyCount = statuses.Count(static s => s.IsReady);
        int totalCount = statuses.Count;
        long partialBytes = statuses.Where(static s => !s.IsReady).Sum(static s => s.BytesOnDisk);

        if (readyCount == totalCount)
        {
            BgmModelStatusText.Foreground = (Brush)FindResource("SuccessGreenBrush");
            BgmModelStatusText.Text = $"模型状态：已就绪（UVR-MDX-NET Inst HQ 4 · {readyCount}/{totalCount}）";
        }
        else
        {
            BgmModelStatusText.Foreground = (Brush)FindResource("WarningAmberBrush");
            var resumeHint = partialBytes > 0 ? $" · 已缓存断点 {FormatBytes(partialBytes)}" : string.Empty;
            BgmModelStatusText.Text = $"模型状态：未下载 ({readyCount}/{totalCount}){resumeHint}";
        }

        BgmModelDirText.Text = $"存储目录：{_bgmModelManager.GetAudioModelsDir()}";
    }

    private void ResetBgmModelDownloadUi()
    {
        DownloadBgmModelButton.IsEnabled = true;
        CancelBgmModelDownloadButton.Visibility = Visibility.Collapsed;
        CancelBgmModelDownloadButton.IsEnabled = true;
        BgmModelProgressBar.Visibility = Visibility.Collapsed;
        BgmModelProgressBar.IsIndeterminate = false;
        BgmModelProgressBar.Value = 0;
        BgmModelDownloadDetailText.Visibility = Visibility.Collapsed;
        BgmModelDownloadDetailText.Text = string.Empty;
    }

    private async void OnDownloadBgmModelClick(object sender, RoutedEventArgs e)
    {
        if (_bgmModelDownloadCts is not null)
        {
            return;
        }

        var localCts = new CancellationTokenSource();
        _bgmModelDownloadCts = localCts;
        var ct = localCts.Token;

        try
        {
            DownloadBgmModelButton.IsEnabled = false;
            CancelBgmModelDownloadButton.Visibility = Visibility.Visible;
            CancelBgmModelDownloadButton.IsEnabled = true;
            BgmModelProgressBar.Visibility = Visibility.Visible;
            BgmModelProgressBar.IsIndeterminate = true;
            BgmModelProgressBar.Value = 0;
            BgmModelDownloadDetailText.Visibility = Visibility.Visible;
            BgmModelDownloadDetailText.Text = "正在校验本地人声分离模型与断点...";
            BgmModelStatusText.Foreground = (Brush)FindResource("AccentBlueBrush");
            BgmModelStatusText.Text = "正在准备下载 UVR-MDX-NET Inst HQ 4...";

            long lastUiTick = 0;
            string? lastAssetId = null;

            var progress = new Progress<BgmDownloadProgress>(update =>
            {
                if (!ReferenceEquals(_bgmModelDownloadCts, localCts) || ct.IsCancellationRequested)
                {
                    return;
                }

                long now = Stopwatch.GetTimestamp();
                bool assetChanged = !string.Equals(lastAssetId, update.ArtifactId, StringComparison.Ordinal);
                bool completedAsset = update.TotalBytes is > 0 && update.BytesDownloaded >= update.TotalBytes.Value;
                if (!assetChanged && !completedAsset && lastUiTick != 0 &&
                    Stopwatch.GetElapsedTime(lastUiTick, now) < TimeSpan.FromMilliseconds(90))
                {
                    return;
                }

                lastUiTick = now;
                lastAssetId = update.ArtifactId;

                var speedText = update.BytesPerSecond > 0
                    ? $" · {FormatBytes((long)Math.Round(update.BytesPerSecond))}/s"
                    : string.Empty;

                if (update.TotalBytes is > 0)
                {
                    double pct = Math.Clamp((double)update.BytesDownloaded / update.TotalBytes.Value * 100.0, 0.0, 100.0);
                    BgmModelProgressBar.IsIndeterminate = false;
                    BgmModelProgressBar.Value = pct;
                    BgmModelStatusText.Text = $"正在下载 {update.DisplayName} ({pct:F1}%)";
                    BgmModelDownloadDetailText.Text =
                        $"{FormatBytes(update.BytesDownloaded)} / {FormatBytes(update.TotalBytes.Value)}{speedText}";
                }
                else
                {
                    BgmModelProgressBar.IsIndeterminate = true;
                    BgmModelStatusText.Text = $"正在下载 {update.DisplayName}...";
                    BgmModelDownloadDetailText.Text = $"已下载 {FormatBytes(update.BytesDownloaded)}{speedText}";
                }
            });

            await _bgmModelManager.EnsureModelsDownloadedAsync(progress, ct);
            if (!ReferenceEquals(_bgmModelDownloadCts, localCts) || ct.IsCancellationRequested)
            {
                return;
            }

            ShowStatus("UVR-MDX-NET 人声分离模型已就绪并通过 SHA-256 校验", StatusSeverity.Success);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (ReferenceEquals(_bgmModelDownloadCts, localCts))
            {
                ShowStatus("已取消人声分离模型下载，已下载分片已保留", StatusSeverity.Info);
            }
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_bgmModelDownloadCts, localCts))
            {
                ShowStatus($"人声分离模型下载失败：{ex.Message}", StatusSeverity.Error);
            }
        }
        finally
        {
            if (ReferenceEquals(_bgmModelDownloadCts, localCts))
            {
                _bgmModelDownloadCts = null;
                ResetBgmModelDownloadUi();
                UpdateBgmModelStatusUi();
            }

            localCts.Dispose();
        }
    }

    private void OnCancelBgmModelDownloadClick(object sender, RoutedEventArgs e)
    {
        if (_bgmModelDownloadCts is null)
        {
            return;
        }

        CancelBgmModelDownloadButton.IsEnabled = false;
        BgmModelDownloadDetailText.Visibility = Visibility.Visible;
        BgmModelDownloadDetailText.Text = "正在取消下载并保存断点...";
        RequestCancel(_bgmModelDownloadCts);
    }

    private void UpdateEmbeddingModelStatusUi()
    {
        var statuses = _embeddingModelManager.GetStatus(verifyIntegrity: false);
        int readyCount = statuses.Count(static s => s.IsReady);
        int totalCount = statuses.Count;
        long partialBytes = statuses.Where(static s => !s.IsReady).Sum(static s => s.BytesOnDisk);

        if (readyCount == totalCount)
        {
            EmbeddingModelStatusText.Foreground = (Brush)FindResource("SuccessGreenBrush");
            EmbeddingModelStatusText.Text = $"语义模型状态：已就绪（bge-small-zh-v1.5 · {readyCount}/{totalCount}）";
        }
        else
        {
            EmbeddingModelStatusText.Foreground = (Brush)FindResource("WarningAmberBrush");
            var resumeHint = partialBytes > 0 ? $" · 已缓存断点 {FormatBytes(partialBytes)}" : string.Empty;
            EmbeddingModelStatusText.Text = $"语义模型状态：缺少 {totalCount - readyCount}/{totalCount} 个文件{resumeHint}";
        }

        EmbeddingModelDirText.Text = $"存储目录：{_embeddingModelManager.GetEmbeddingModelsDir()}";
    }

    private void ResetEmbeddingModelDownloadUi()
    {
        DownloadEmbeddingModelsButton.IsEnabled = true;
        CancelEmbeddingDownloadButton.Visibility = Visibility.Collapsed;
        CancelEmbeddingDownloadButton.IsEnabled = true;
        EmbeddingModelProgressBar.Visibility = Visibility.Collapsed;
        EmbeddingModelProgressBar.IsIndeterminate = false;
        EmbeddingModelProgressBar.Value = 0;
        EmbeddingModelDownloadDetailText.Visibility = Visibility.Collapsed;
        EmbeddingModelDownloadDetailText.Text = string.Empty;
    }

    private async void OnDownloadEmbeddingModelsClick(object sender, RoutedEventArgs e)
    {
        if (_embeddingModelDownloadCts is not null)
        {
            return;
        }

        var localCts = new CancellationTokenSource();
        _embeddingModelDownloadCts = localCts;
        var ct = localCts.Token;

        try
        {
            DownloadEmbeddingModelsButton.IsEnabled = false;
            CancelEmbeddingDownloadButton.Visibility = Visibility.Visible;
            CancelEmbeddingDownloadButton.IsEnabled = true;
            EmbeddingModelProgressBar.Visibility = Visibility.Visible;
            EmbeddingModelProgressBar.IsIndeterminate = true;
            EmbeddingModelProgressBar.Value = 0;
            EmbeddingModelDownloadDetailText.Visibility = Visibility.Visible;
            EmbeddingModelDownloadDetailText.Text = "正在校验本地语义模型与断点...";
            EmbeddingModelStatusText.Foreground = (Brush)FindResource("AccentBlueBrush");
            EmbeddingModelStatusText.Text = "正在准备下载 bge-small-zh-v1.5 语义模型...";

            long lastUiTick = 0;
            string? lastAssetId = null;

            var progress = new Progress<EmbeddingDownloadProgress>(update =>
            {
                if (!ReferenceEquals(_embeddingModelDownloadCts, localCts) || ct.IsCancellationRequested)
                {
                    return;
                }

                long now = Stopwatch.GetTimestamp();
                bool assetChanged = !string.Equals(lastAssetId, update.ArtifactId, StringComparison.Ordinal);
                bool completedAsset = update.TotalBytes is > 0 && update.BytesDownloaded >= update.TotalBytes.Value;
                if (!assetChanged && !completedAsset && lastUiTick != 0 &&
                    Stopwatch.GetElapsedTime(lastUiTick, now) < TimeSpan.FromMilliseconds(90))
                {
                    return;
                }

                lastUiTick = now;
                lastAssetId = update.ArtifactId;

                var speedText = update.BytesPerSecond > 0
                    ? $" · {FormatBytes((long)Math.Round(update.BytesPerSecond))}/s"
                    : string.Empty;

                if (update.TotalBytes is > 0)
                {
                    double pct = Math.Clamp((double)update.BytesDownloaded / update.TotalBytes.Value * 100.0, 0.0, 100.0);
                    EmbeddingModelProgressBar.IsIndeterminate = false;
                    EmbeddingModelProgressBar.Value = pct;
                    EmbeddingModelStatusText.Text = $"正在下载 {update.DisplayName} ({pct:F1}%)";
                    EmbeddingModelDownloadDetailText.Text =
                        $"{FormatBytes(update.BytesDownloaded)} / {FormatBytes(update.TotalBytes.Value)}{speedText}";
                }
                else
                {
                    EmbeddingModelProgressBar.IsIndeterminate = true;
                    EmbeddingModelStatusText.Text = $"正在下载 {update.DisplayName}...";
                    EmbeddingModelDownloadDetailText.Text = $"已下载 {FormatBytes(update.BytesDownloaded)}{speedText}";
                }
            });

            await _embeddingModelManager.EnsureModelsDownloadedAsync(progress, ct);
            if (!ReferenceEquals(_embeddingModelDownloadCts, localCts) || ct.IsCancellationRequested)
            {
                return;
            }

            ShowStatus("NPU 语义模型已就绪并通过 SHA-256 校验", StatusSeverity.Success);
            if (_config.SemanticIndexingEnabled)
            {
                _ = _vaultSemanticIndexer.EnqueueAllPendingAsync();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (ReferenceEquals(_embeddingModelDownloadCts, localCts))
            {
                ShowStatus("已取消语义模型下载，已下载分片已保留", StatusSeverity.Info);
            }
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_embeddingModelDownloadCts, localCts))
            {
                ShowStatus($"语义模型下载失败：{ex.Message}", StatusSeverity.Error);
            }
        }
        finally
        {
            if (ReferenceEquals(_embeddingModelDownloadCts, localCts))
            {
                _embeddingModelDownloadCts = null;
                ResetEmbeddingModelDownloadUi();
                UpdateEmbeddingModelStatusUi();
                _ = UpdateEmbeddingIndexStatusUiAsync();
            }

            localCts.Dispose();
        }
    }

    private void OnCancelEmbeddingDownloadClick(object sender, RoutedEventArgs e)
    {
        if (_embeddingModelDownloadCts is null)
        {
            return;
        }

        CancelEmbeddingDownloadButton.IsEnabled = false;
        EmbeddingModelDownloadDetailText.Visibility = Visibility.Visible;
        EmbeddingModelDownloadDetailText.Text = "正在取消下载并保存断点...";
        RequestCancel(_embeddingModelDownloadCts);
    }

    private async void OnRebuildSemanticIndexClick(object sender, RoutedEventArgs e)
    {
        if (!_config.SemanticIndexingEnabled)
        {
            ShowStatus("请先勾选并保存「启用后台 NPU 语义向量索引」", StatusSeverity.Warning);
            return;
        }

        if (!_embeddingModelManager.AreAllModelsPresent())
        {
            ShowStatus("请先下载 NPU 语义模型后再重建索引", StatusSeverity.Warning);
            return;
        }

        RebuildSemanticIndexButton.IsEnabled = false;
        try
        {
            await _vaultSemanticIndexer.RebuildAllAsync();
            await UpdateEmbeddingIndexStatusUiAsync();
            await UpdateVaultSemanticStatusAsync();
            ShowStatus("已提交全量重建 NPU 语义索引任务", StatusSeverity.Success);
        }
        catch (Exception ex)
        {
            ShowStatus($"重建语义索引失败：{ex.Message}", StatusSeverity.Error);
        }
        finally
        {
            RebuildSemanticIndexButton.IsEnabled = true;
        }
    }

    private async Task UpdateVaultSemanticStatusAsync(CancellationToken ct = default)
    {
        try
        {
            if (!_config.SemanticIndexingEnabled)
            {
                VaultSemanticStatusText.Text = "NPU 语义检索：已关闭（可在设置中开启）";
                return;
            }

            if (!_embeddingModelManager.AreAllModelsPresent())
            {
                VaultSemanticStatusText.Text = "未下载语义模型（设置中可下载）";
                return;
            }

            var stats = await _vaultEmbeddingStore.GetStatsAsync(EmbeddingModelManager.ModelId, ct);
            if (!ct.IsCancellationRequested)
            {
                VaultSemanticStatusText.Text = FormatSemanticStatusLine(
                    stats,
                    _vaultSemanticIndexer.LastDeviceLabel,
                    _vaultSemanticIndexer.IsIndexing);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // Keep UI resilient on transient DB reads.
        }
    }

    private async Task UpdateEmbeddingIndexStatusUiAsync()
    {
        try
        {
            var stats = await _vaultEmbeddingStore.GetStatsAsync(EmbeddingModelManager.ModelId);
            EmbeddingIndexStatusText.Text = FormatSemanticStatusLine(
                stats,
                _vaultSemanticIndexer.LastDeviceLabel,
                _vaultSemanticIndexer.IsIndexing);
        }
        catch
        {
            EmbeddingIndexStatusText.Text = "已索引状态读取失败";
        }
    }

    private void OnSemanticIndexerProgressChanged(object? sender, VaultIndexProgressEventArgs e)
    {
        _ = Dispatcher.BeginInvoke(() =>
        {
            var statusLine = FormatSemanticStatusLine(e.Stats, e.LastDeviceLabel, e.IsIndexing);
            if (_config.SemanticIndexingEnabled && _embeddingModelManager.AreAllModelsPresent())
            {
                VaultSemanticStatusText.Text = statusLine;
            }

            EmbeddingIndexStatusText.Text = statusLine;
        });
    }

    private static string FormatSemanticStatusLine(
        EmbeddingIndexStats stats,
        string lastDeviceLabel,
        bool isIndexing)
    {
        var prefix = isIndexing ? "NPU 语义索引中" : "NPU 语义索引";
        var failedPart = stats.FailedItems > 0 ? $"（跳过 {stats.FailedItems} 项）" : string.Empty;
        return $"{prefix}：已索引 {stats.IndexedItems}/{stats.TotalVaultItems}{failedPart} · {lastDeviceLabel}";
    }

    private static void RequestCancel(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed by the owning async flow.
        }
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
}

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using EdgeSense.Core.Audio;
using EdgeSense.Core.Config;
using EdgeSense.Core.Motion;
using EdgeSense.Core.Search;
using EdgeSense.Core.Vault;
using EdgeSense.Shell.Audio;
using EdgeSense.Shell.Interop;
using EdgeSense.Shell.Motion;

namespace EdgeSense.Shell.Windows;

public partial class BgmCaptureWindow : Window
{
    private const double CapsuleWidthDip = 356.0;
    private const double CapsuleHeightDip = 228.0;
    private const double EdgeMarginDip = 14.0;
    private const double SlideOffsetDip = 24.0;
    private const double MinEarlyRecognizeSeconds = 2.0;
    private const string SlideChannelKey = "BgmCapture.Slide";

    private static readonly double[] WaveformProfile =
    [
        0.35, 0.50, 0.72, 0.88, 0.96, 1.00, 1.00, 0.96, 0.88, 0.72, 0.50, 0.35
    ];

    private readonly Func<EdgeSenseConfig> _getConfig;
    private readonly BgmRecognitionService _bgmService;
    private readonly Win32ClipboardListener _clipboardListener;
    private readonly VaultService _vaultService;
    private readonly SpringAnimator _animator;
    private readonly HttpClient _httpClient;
    private readonly Action<long>? _onVaultItemCreated;
    private readonly Action? _onVaultUpdated;
    private readonly Action? _onOpenSettingsRequested;
    private readonly WasapiLoopbackRecorder _recorder = new();
    private readonly ScaleTransform[] _waveScales;

    private MonitorLayoutHelper.ResolvedMonitorLayout? _activeLayout;
    private DockRect _handleRectDip;
    private DockRect _targetRectDip;
    private IntPtr _cachedHwnd;
    private int _targetBaseLeftPx;
    private int _targetBaseTopPx;
    private double _currentSlideOffsetDip;
    private bool _isClosingHide;
    private bool _allowClose;

    private CancellationTokenSource? _sessionCts;
    private CancellationTokenSource? _coverArtCts;
    private BgmTrackResult? _currentTrack;
    private double _smoothedLevel;
    private int _wavePhase;

    public BgmCaptureWindow(
        Func<EdgeSenseConfig> getConfig,
        BgmRecognitionService bgmService,
        Win32ClipboardListener clipboardListener,
        VaultService vaultService,
        SpringAnimator animator,
        HttpClient httpClient,
        Action<long>? onVaultItemCreated = null,
        Action? onVaultUpdated = null,
        Action? onOpenSettingsRequested = null)
    {
        ArgumentNullException.ThrowIfNull(getConfig);
        ArgumentNullException.ThrowIfNull(bgmService);
        ArgumentNullException.ThrowIfNull(clipboardListener);
        ArgumentNullException.ThrowIfNull(vaultService);
        ArgumentNullException.ThrowIfNull(animator);
        ArgumentNullException.ThrowIfNull(httpClient);

        _getConfig = getConfig;
        _bgmService = bgmService;
        _clipboardListener = clipboardListener;
        _vaultService = vaultService;
        _animator = animator;
        _httpClient = httpClient;
        _onVaultItemCreated = onVaultItemCreated;
        _onVaultUpdated = onVaultUpdated;
        _onOpenSettingsRequested = onOpenSettingsRequested;

        Win32Backdrop.ConfigureAcrylicWindowChrome(this);
        InitializeComponent();

        _waveScales =
        [
            WaveScale0, WaveScale1, WaveScale2, WaveScale3, WaveScale4, WaveScale5,
            WaveScale6, WaveScale7, WaveScale8, WaveScale9, WaveScale10, WaveScale11
        ];

        SourceInitialized += OnSourceInitialized;
        PreviewKeyDown += OnPreviewKeyDown;
        Closing += OnWindowClosing;
        Closed += OnWindowClosed;
    }

    public async Task StartCaptureAsync(
        MonitorLayoutHelper.ResolvedMonitorLayout layout,
        DockRect handleRectDip)
    {
        ArgumentNullException.ThrowIfNull(layout);

        RequestCancel(_sessionCts);
        RequestCancel(_coverArtCts);

        var localCts = new CancellationTokenSource();
        _sessionCts = localCts;
        var ct = localCts.Token;

        _activeLayout = layout;
        _handleRectDip = handleRectDip;
        _isClosingHide = false;
        _currentTrack = null;
        _smoothedLevel = 0.0;
        _wavePhase = 0;

        var config = _getConfig() ?? new EdgeSenseConfig();
        int durationSeconds = Math.Clamp(config.BgmCaptureDurationSeconds, 4, 12);

        PrepareRecordingUi(durationSeconds);
        OpenAndSlideIn(layout, handleRectDip);

        try
        {
            var clip = await _recorder.CaptureAsync(
                TimeSpan.FromSeconds(durationSeconds),
                (elapsedSeconds, rmsLevel) =>
                {
                    if (ct.IsCancellationRequested || !ReferenceEquals(_sessionCts, localCts))
                    {
                        return;
                    }

                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (ct.IsCancellationRequested || !ReferenceEquals(_sessionCts, localCts))
                        {
                            return;
                        }

                        UpdateRecordingUi(elapsedSeconds, durationSeconds, rmsLevel);
                    });
                },
                ct);

            if (ct.IsCancellationRequested || !ReferenceEquals(_sessionCts, localCts))
            {
                return;
            }

            ShowAnalyzingPanel(ResolveInitialStageMessage(config));

            var progress = new Progress<BgmRecognitionProgress>(update =>
            {
                if (ct.IsCancellationRequested || !ReferenceEquals(_sessionCts, localCts))
                {
                    return;
                }

                AnalyzingStageText.Text = MapStageMessage(update, config);
            });

            var outcome = await _bgmService.RecognizeAsync(clip, progress, ct);
            if (ct.IsCancellationRequested || !ReferenceEquals(_sessionCts, localCts))
            {
                return;
            }

            ShowOutcome(outcome);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Cancelled cleanly by user or window close.
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_sessionCts, localCts) && !ct.IsCancellationRequested)
            {
                ShowOutcome(new BgmRecognitionOutcome(
                    IsMatch: false,
                    Track: null,
                    StatusMessage: ex.Message,
                    NeedsFallbackKeyConfiguration: false,
                    Attempts: Array.Empty<string>()));
            }
        }
        finally
        {
            if (ReferenceEquals(_sessionCts, localCts))
            {
                _sessionCts = null;
            }

            localCts.Dispose();
        }
    }

    public void CloseImmediately()
    {
        RequestCancel(_sessionCts);
        RequestCancel(_coverArtCts);
        _animator.Cancel(SlideChannelKey);
        _isClosingHide = false;
        if (IsVisible)
        {
            Hide();
        }
    }

    public void CloseSmoothly()
    {
        RequestCancel(_sessionCts);
        RequestCancel(_coverArtCts);

        if (!IsVisible || _isClosingHide)
        {
            return;
        }

        _isClosingHide = true;
        double scale = _activeLayout?.Scale ?? 1.0;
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
                        MonitorLayoutHelper.MoveWindowFast(_cachedHwnd, _targetBaseLeftPx + (int)Math.Round(x * scale), _targetBaseTopPx);
                    }
                    else if (_activeLayout is not null)
                    {
                        MonitorLayoutHelper.PlaceWindowPhysical(
                            this,
                            _activeLayout,
                            _targetRectDip with { Left = _targetRectDip.Left + x });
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
                }
            });
    }

    public void ForceClose()
    {
        _allowClose = true;
        RequestCancel(_sessionCts);
        RequestCancel(_coverArtCts);
        Close();
    }

    private void OpenAndSlideIn(MonitorLayoutHelper.ResolvedMonitorLayout layout, DockRect handleRectDip)
    {
        var wa = layout.WorkAreaDip;
        double left = wa.Left + wa.Width - CapsuleWidthDip - EdgeMarginDip;
        double handleCenterY = handleRectDip.Top + handleRectDip.Height / 2.0;
        double minTop = wa.Top + EdgeMarginDip;
        double maxTop = Math.Max(minTop, wa.Top + wa.Height - CapsuleHeightDip - EdgeMarginDip);
        double top = Math.Clamp(handleCenterY - CapsuleHeightDip / 2.0, minTop, maxTop);

        _targetRectDip = new DockRect(left, top, CapsuleWidthDip, CapsuleHeightDip);
        (_targetBaseLeftPx, _targetBaseTopPx) = MonitorLayoutHelper.ComputePhysicalTopLeft(layout, _targetRectDip);

        if (!IsVisible)
        {
            _currentSlideOffsetDip = SlideOffsetDip;
            ContentRoot.Opacity = 0.25;
            MonitorLayoutHelper.PlaceWindowPhysical(
                this,
                layout,
                _targetRectDip with { Left = _targetRectDip.Left + _currentSlideOffsetDip });
            Show();
        }
        else
        {
            MonitorLayoutHelper.PlaceWindowPhysical(
                this,
                layout,
                _targetRectDip with { Left = _targetRectDip.Left + _currentSlideOffsetDip });
        }

        if (_cachedHwnd == IntPtr.Zero)
        {
            _cachedHwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        }

        Activate();

        double scale = layout.Scale;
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
                        MonitorLayoutHelper.MoveWindowFast(_cachedHwnd, _targetBaseLeftPx + (int)Math.Round(x * scale), _targetBaseTopPx);
                    }
                    else if (_activeLayout is not null)
                    {
                        MonitorLayoutHelper.PlaceWindowPhysical(
                            this,
                            _activeLayout,
                            _targetRectDip with { Left = _targetRectDip.Left + x });
                    }

                    double progress = 1.0 - Math.Clamp(Math.Abs(x) / SlideOffsetDip, 0.0, 1.0);
                    ContentRoot.Opacity = 0.25 + 0.75 * progress;
                }
            },
            SpringPresets.SnappyOpen,
            onSettled: () => ContentRoot.Opacity = 1.0);
    }

    private void PrepareRecordingUi(int durationSeconds)
    {
        RecordingPanel.Visibility = Visibility.Visible;
        AnalyzingPanel.Visibility = Visibility.Collapsed;
        ResultPanel.Visibility = Visibility.Collapsed;

        RecognizeEarlyButton.IsEnabled = false;
        RecordingStatusText.Text = string.Create(
            CultureInfo.InvariantCulture,
            $"正在静音内录系统音频... 0.0s / {durationSeconds:F1}s");
        UpdateWaveformBars(0f);
    }

    private void UpdateRecordingUi(double elapsedSeconds, int durationSeconds, float rmsLevel)
    {
        RecordingStatusText.Text = string.Create(
            CultureInfo.InvariantCulture,
            $"正在静音内录系统音频... {elapsedSeconds:F1}s / {durationSeconds:F1}s");
        RecognizeEarlyButton.IsEnabled = elapsedSeconds >= MinEarlyRecognizeSeconds;
        UpdateWaveformBars(rmsLevel);
    }

    private void UpdateWaveformBars(float rawLevel)
    {
        double clamped = Math.Clamp(rawLevel, 0f, 1f);
        _smoothedLevel = _smoothedLevel * 0.45 + clamped * 0.55;
        _wavePhase++;

        for (int i = 0; i < _waveScales.Length; i++)
        {
            double waveMod = 0.78 + 0.22 * Math.Sin((_wavePhase * 0.45) + i * 0.65);
            double height = 6.0 + (_smoothedLevel * 28.0 * WaveformProfile[i] * waveMod);
            _waveScales[i].ScaleY = Math.Clamp(height / 34.0, 0.18, 1.0);
        }
    }

    private void ShowAnalyzingPanel(string initialStage)
    {
        RecordingPanel.Visibility = Visibility.Collapsed;
        AnalyzingPanel.Visibility = Visibility.Visible;
        ResultPanel.Visibility = Visibility.Collapsed;
        AnalyzingStageText.Text = initialStage;
    }

    private void ShowOutcome(BgmRecognitionOutcome outcome)
    {
        RecordingPanel.Visibility = Visibility.Collapsed;
        AnalyzingPanel.Visibility = Visibility.Collapsed;
        ResultPanel.Visibility = Visibility.Visible;

        ResultFeedbackText.Text = string.Empty;
        RequestCancel(_coverArtCts);

        if (outcome.IsMatch && outcome.Track is { } track)
        {
            _currentTrack = track;
            MatchViewPanel.Visibility = Visibility.Visible;
            NoMatchViewPanel.Visibility = Visibility.Collapsed;

            TrackTitleText.Text = track.Title;
            TrackArtistText.Text = BuildArtistAlbumLine(track);
            TrackSourceBadgeText.Text = $"{track.ProviderLabel} · {track.SourceTrackLabel}";

            CopyTrackButton.Content = "复制歌名";
            CopyTrackButton.IsEnabled = true;
            SaveTrackVaultButton.Content = "存入收藏";
            SaveTrackVaultButton.IsEnabled = true;
            RetryButton.Content = "再听一次";

            CoverArtImage.Source = null;
            CoverArtImage.Visibility = Visibility.Collapsed;
            CoverFallbackGlyph.Visibility = Visibility.Visible;

            if (!string.IsNullOrWhiteSpace(track.CoverArtUrl))
            {
                _ = LoadCoverArtAsync(track.CoverArtUrl, track);
            }
        }
        else
        {
            _currentTrack = null;
            MatchViewPanel.Visibility = Visibility.Collapsed;
            NoMatchViewPanel.Visibility = Visibility.Visible;

            NoMatchIconText.Text = outcome.NeedsFallbackKeyConfiguration ? "🔑" : "🎵";
            NoMatchStatusText.Text = string.IsNullOrWhiteSpace(outcome.StatusMessage)
                ? "未识别出当前播放的曲目"
                : outcome.StatusMessage;
            ConfigureFallbackButton.Visibility = outcome.NeedsFallbackKeyConfiguration
                ? Visibility.Visible
                : Visibility.Collapsed;
            RetryButton.Content = "重试";
        }
    }

    private async Task LoadCoverArtAsync(string coverUrl, BgmTrackResult expectedTrack)
    {
        var localCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        _coverArtCts = localCts;
        var ct = localCts.Token;

        try
        {
            var bytes = await _httpClient.GetByteArrayAsync(coverUrl, ct);
            if (ct.IsCancellationRequested ||
                !ReferenceEquals(_coverArtCts, localCts) ||
                !ReferenceEquals(_currentTrack, expectedTrack) ||
                bytes.Length == 0)
            {
                return;
            }

            using var stream = new MemoryStream(bytes, writable: false);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 96;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();

            if (!ct.IsCancellationRequested &&
                ReferenceEquals(_coverArtCts, localCts) &&
                ReferenceEquals(_currentTrack, expectedTrack))
            {
                CoverArtImage.Source = bitmap;
                CoverArtImage.Visibility = Visibility.Visible;
                CoverFallbackGlyph.Visibility = Visibility.Collapsed;
            }
        }
        catch
        {
            // Keep music glyph fallback cleanly on timeout or decode errors.
        }
        finally
        {
            if (ReferenceEquals(_coverArtCts, localCts))
            {
                _coverArtCts = null;
            }

            localCts.Dispose();
        }
    }

    private static string ResolveInitialStageMessage(EdgeSenseConfig config) =>
        config.BgmVocalSeparationEnabled
            ? FormatVocalSeparationMessage(config.BgmDevicePreference)
            : "正在匹配 Shazam 在线曲库...";

    private static string MapStageMessage(BgmRecognitionProgress update, EdgeSenseConfig config) =>
        update.Stage switch
        {
            BgmRecognitionStage.SeparatingVocals => FormatVocalSeparationMessage(config.BgmDevicePreference),
            BgmRecognitionStage.QueryingPrimary => "正在匹配 Shazam 在线曲库...",
            BgmRecognitionStage.RetryingOriginalMix => "纯伴奏未命中，尝试原始混音轨...",
            BgmRecognitionStage.QueryingFallback => "主链路受限，切换回退识曲服务...",
            _ => update.Message
        };

    private static string FormatVocalSeparationMessage(OcrDevicePreference pref) =>
        pref switch
        {
            OcrDevicePreference.ForceRtx5060 => "本地人声分离中（RTX 5060）...",
            OcrDevicePreference.Cpu => "本地人声分离中（CPU）...",
            _ => "本地人声分离中（Arc 140T）..."
        };

    private static string BuildArtistAlbumLine(BgmTrackResult track)
    {
        var artist = string.IsNullOrWhiteSpace(track.Artist) ? "未知艺术家" : track.Artist;
        return string.IsNullOrWhiteSpace(track.Album)
            ? artist
            : $"{artist} · {track.Album}";
    }

    private static string FormatCopyText(BgmTrackResult track) =>
        string.IsNullOrWhiteSpace(track.Artist)
            ? track.Title
            : $"{track.Title} - {track.Artist}";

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
                _targetRectDip with { Left = _targetRectDip.Left + _currentSlideOffsetDip });
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseSmoothly();
        }
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        RequestCancel(_sessionCts);
        RequestCancel(_coverArtCts);

        if (!_allowClose)
        {
            e.Cancel = true;
            CloseImmediately();
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _animator.Cancel(SlideChannelKey);
        RequestCancel(_sessionCts);
        RequestCancel(_coverArtCts);
    }

    private void OnHeaderCloseClick(object sender, RoutedEventArgs e) => CloseSmoothly();

    private void OnRecognizeEarlyClick(object sender, RoutedEventArgs e)
    {
        RecognizeEarlyButton.IsEnabled = false;
        _recorder.StopEarly();
    }

    private void OnCancelSessionClick(object sender, RoutedEventArgs e) => CloseSmoothly();

    private void OnCloseResultClick(object sender, RoutedEventArgs e) => CloseSmoothly();

    private void OnRetryClick(object sender, RoutedEventArgs e)
    {
        if (_activeLayout is null)
        {
            return;
        }

        _ = StartCaptureAsync(_activeLayout, _handleRectDip);
    }

    private void OnConfigureFallbackClick(object sender, RoutedEventArgs e)
    {
        CloseImmediately();
        _onOpenSettingsRequested?.Invoke();
    }

    private async void OnCopyTrackClick(object sender, RoutedEventArgs e)
    {
        if (_currentTrack is null)
        {
            return;
        }

        try
        {
            await _clipboardListener.WriteTextAsync(FormatCopyText(_currentTrack));
            CopyTrackButton.Content = "已复制";
            ResultFeedbackText.Foreground = (Brush)FindResource("SuccessGreenBrush");
            ResultFeedbackText.Text = "已复制歌名到剪贴板";
        }
        catch (Exception ex)
        {
            ResultFeedbackText.Foreground = (Brush)FindResource("DangerRedBrush");
            ResultFeedbackText.Text = $"复制失败：{ex.Message}";
        }
    }

    private void OnSearchTrackClick(object sender, RoutedEventArgs e)
    {
        if (_currentTrack is null)
        {
            return;
        }

        try
        {
            var config = _getConfig() ?? new EdgeSenseConfig();
            var query = string.IsNullOrWhiteSpace(_currentTrack.Artist)
                ? _currentTrack.Title
                : $"{_currentTrack.Title} {_currentTrack.Artist}";
            var url = WebSearchService.BuildSearchUrl(config.WebSearchEngine, query);
            Process.Start(new ProcessStartInfo(url)
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            ResultFeedbackText.Foreground = (Brush)FindResource("DangerRedBrush");
            ResultFeedbackText.Text = $"打开浏览器失败：{ex.Message}";
        }
    }

    private async void OnSaveTrackVaultClick(object sender, RoutedEventArgs e)
    {
        if (_currentTrack is null)
        {
            return;
        }

        SaveTrackVaultButton.IsEnabled = false;
        try
        {
            var track = _currentTrack;
            var title = FormatCopyText(track);
            var lines = new List<string>
            {
                $"曲名：{track.Title}",
                $"歌手：{(string.IsNullOrWhiteSpace(track.Artist) ? "未知" : track.Artist)}"
            };
            if (!string.IsNullOrWhiteSpace(track.Album))
            {
                lines.Add($"专辑：{track.Album}");
            }

            lines.Add($"来源：{track.ProviderLabel} · {track.SourceTrackLabel}");
            if (!string.IsNullOrWhiteSpace(track.ExternalUrl))
            {
                lines.Add($"链接：{track.ExternalUrl}");
            }

            var savedItem = await _vaultService.AddTextAsync(
                string.Join(Environment.NewLine, lines),
                title,
                tags: "bgm,music");

            _onVaultItemCreated?.Invoke(savedItem.Id);
            _onVaultUpdated?.Invoke();

            SaveTrackVaultButton.Content = "已存入";
            ResultFeedbackText.Foreground = (Brush)FindResource("SuccessGreenBrush");
            ResultFeedbackText.Text = "已存入智能收藏";
        }
        catch (Exception ex)
        {
            SaveTrackVaultButton.IsEnabled = true;
            ResultFeedbackText.Foreground = (Brush)FindResource("DangerRedBrush");
            ResultFeedbackText.Text = $"收藏失败：{ex.Message}";
        }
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
            // Already disposed by owning method.
        }
    }
}

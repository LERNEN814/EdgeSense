namespace EdgeSense.Core.Config;

public enum AiMode
{
    Hybrid,
    LocalOnly
}

public enum VisualSearchEngine
{
    GoogleLens,
    BingVisual,
    BaiduShitu
}

public enum BgmFallbackProvider
{
    None,
    AcrCloud,
    AudD
}

public enum WebSearchEngine
{
    Bing,
    Google,
    Baidu
}

public enum OcrDevicePreference
{
    Auto,
    AcRtx5060BatteryArc,
    ForceRtx5060,
    IntelArc140T,
    Cpu
}

public enum LocalLlmBackend
{
    Auto,
    Cuda,
    Vulkan,
    Cpu
}

public enum EmbeddingDevicePreference
{
    AutoNpuFirst,
    IntelArc140T,
    Cpu
}

/// <summary>
/// Persisted application configuration stored in <c>data\config.json</c>.
/// Secret API keys are stored encrypted via Windows DPAPI (<see cref="ConfigStore.ProtectSecret"/>).
/// </summary>
public sealed class EdgeSenseConfig
{
    public const string DefaultScreenshotHotkey = "Win+Alt+A";
    public const string DefaultDrawerHotkey = "Win+Alt+S";

    public AiMode AiMode { get; set; } = AiMode.Hybrid;
    public double HandleYRatio { get; set; } = 0.5;
    public string TargetMonitorDevice { get; set; } = string.Empty;
    public int HoverDwellMs { get; set; } = 120;
    public bool HideHandleInFullscreen { get; set; } = true;
    public string ScreenshotHotkey { get; set; } = DefaultScreenshotHotkey;
    public string DrawerHotkey { get; set; } = DefaultDrawerHotkey;
    public int MaxUnpinnedClipboardItems { get; set; } = 200;
    public long MaxClipboardImageBytes { get; set; } = 500L * 1024 * 1024;
    public int AiWorkerIdleTimeoutSeconds { get; set; } = 90;
    public string EncryptedCloudApiKey { get; set; } = string.Empty;
    public string CloudBaseUrl { get; set; } = string.Empty;
    public string CloudModel { get; set; } = string.Empty;
    public bool CloudVisionEnabled { get; set; } = true;
    public VisualSearchEngine ImageSearchEngine { get; set; } = VisualSearchEngine.GoogleLens;
    public string EncryptedImageHostApiKey { get; set; } = string.Empty;
    public BgmFallbackProvider BgmFallbackProvider { get; set; } = BgmFallbackProvider.None;
    public string EncryptedBgmApiKey { get; set; } = string.Empty;
    public string LocalGgufPath { get; set; } = string.Empty;
    public bool SchemeBLocalQuickTranslate { get; set; } = true;
    public WebSearchEngine WebSearchEngine { get; set; } = WebSearchEngine.Bing;
    public OcrDevicePreference OcrDevicePreference { get; set; } = OcrDevicePreference.Auto;
    public int ImageHostExpirationSeconds { get; set; } = 600;
    public bool CloudApiEnabled { get; set; } = false;
    public bool FallbackToLocalOnCloudError { get; set; } = true;
    public string LocalMmprojPath { get; set; } = string.Empty;
    public bool LocalVisionEnabled { get; set; } = true;
    public int LocalLlmContextSize { get; set; } = 8192;
    public LocalLlmBackend LocalLlmBackend { get; set; } = LocalLlmBackend.Auto;
    public EmbeddingDevicePreference EmbeddingDevicePreference { get; set; } = EmbeddingDevicePreference.AutoNpuFirst;
    public OcrDevicePreference BgmDevicePreference { get; set; } = OcrDevicePreference.Auto;
    public bool BgmVocalSeparationEnabled { get; set; } = true;
    public int BgmCaptureDurationSeconds { get; set; } = 8;
    public string BgmAcrHost { get; set; } = string.Empty;
    public string BgmAcrAccessKey { get; set; } = string.Empty;
    public bool SemanticIndexingEnabled { get; set; } = true;

    /// <summary>
    /// Normalizes and clamps persisted configuration fields to safe runtime bounds.
    /// </summary>
    public void Clamp()
    {
        if (!Enum.IsDefined(AiMode))
        {
            AiMode = AiMode.Hybrid;
        }

        if (!Enum.IsDefined(ImageSearchEngine))
        {
            ImageSearchEngine = VisualSearchEngine.GoogleLens;
        }

        if (!Enum.IsDefined(BgmFallbackProvider))
        {
            BgmFallbackProvider = BgmFallbackProvider.None;
        }

        if (!Enum.IsDefined(WebSearchEngine))
        {
            WebSearchEngine = WebSearchEngine.Bing;
        }

        if (!Enum.IsDefined(OcrDevicePreference))
        {
            OcrDevicePreference = OcrDevicePreference.Auto;
        }

        if (!Enum.IsDefined(LocalLlmBackend))
        {
            LocalLlmBackend = LocalLlmBackend.Auto;
        }

        if (!Enum.IsDefined(EmbeddingDevicePreference))
        {
            EmbeddingDevicePreference = EmbeddingDevicePreference.AutoNpuFirst;
        }

        if (!Enum.IsDefined(BgmDevicePreference))
        {
            BgmDevicePreference = OcrDevicePreference.Auto;
        }

        HandleYRatio = double.IsNaN(HandleYRatio) || double.IsInfinity(HandleYRatio)
            ? 0.5
            : Math.Clamp(HandleYRatio, 0.05, 0.95);

        HoverDwellMs = Math.Clamp(HoverDwellMs, 0, 500);
        MaxUnpinnedClipboardItems = Math.Clamp(MaxUnpinnedClipboardItems, 20, 10_000);
        MaxClipboardImageBytes = Math.Clamp(MaxClipboardImageBytes, 10L * 1024 * 1024, 10L * 1024 * 1024 * 1024);
        AiWorkerIdleTimeoutSeconds = Math.Clamp(AiWorkerIdleTimeoutSeconds, 15, 3600);
        ImageHostExpirationSeconds = Math.Clamp(ImageHostExpirationSeconds, 60, 15_552_000);
        LocalLlmContextSize = Math.Clamp(LocalLlmContextSize, 2048, 16384);
        BgmCaptureDurationSeconds = Math.Clamp(BgmCaptureDurationSeconds, 4, 12);

        TargetMonitorDevice ??= string.Empty;
        ScreenshotHotkey = string.IsNullOrWhiteSpace(ScreenshotHotkey)
            ? DefaultScreenshotHotkey
            : ScreenshotHotkey.Trim();
        DrawerHotkey = string.IsNullOrWhiteSpace(DrawerHotkey)
            ? DefaultDrawerHotkey
            : DrawerHotkey.Trim();
        EncryptedCloudApiKey ??= string.Empty;
        CloudBaseUrl ??= string.Empty;
        CloudModel ??= string.Empty;
        EncryptedImageHostApiKey ??= string.Empty;
        EncryptedBgmApiKey ??= string.Empty;
        LocalGgufPath ??= string.Empty;
        LocalMmprojPath ??= string.Empty;
        BgmAcrHost = string.IsNullOrWhiteSpace(BgmAcrHost) ? string.Empty : BgmAcrHost.Trim();
        BgmAcrAccessKey = string.IsNullOrWhiteSpace(BgmAcrAccessKey) ? string.Empty : BgmAcrAccessKey.Trim();
    }
}

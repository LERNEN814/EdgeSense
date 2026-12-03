using EdgeSense.Core.Config;

namespace EdgeSense.Core.Ocr;

/// <summary>
/// Metadata describing a DXGI hardware or software graphics adapter.
/// </summary>
public sealed record OcrAdapterInfo(
    int Index,
    uint VendorId,
    uint DeviceId,
    uint Flags,
    ulong DedicatedVideoMemoryBytes,
    string Description);

/// <summary>
/// Resolved execution backend for ONNX Runtime OCR inference.
/// </summary>
public sealed record OcrExecutionTarget(
    bool UseDirectML,
    int? AdapterIndex,
    string DeviceLabel);

/// <summary>
/// Pure adapter and power-policy selection rules for PP-OCRv4 DirectML vs CPU execution.
/// </summary>
public static class OcrDeviceRouting
{
    public const uint IntelVendorId = 0x8086u;
    public const uint NvidiaVendorId = 0x10DEu;
    public const uint DxgiAdapterFlagSoftware = 0x2u;

    public static OcrExecutionTarget CpuTarget { get; } = new(
        UseDirectML: false,
        AdapterIndex: null,
        DeviceLabel: "Cpu");

    /// <summary>
    /// Resolves the primary execution target given user preference, AC power state, and enumerated DXGI adapters.
    /// Software adapters (<c>(Flags &amp; 0x2) != 0</c>) are always excluded.
    /// </summary>
    public static OcrExecutionTarget ResolveTarget(
        OcrDevicePreference pref,
        bool isOnAcPower,
        IReadOnlyList<OcrAdapterInfo> adapters)
    {
        ArgumentNullException.ThrowIfNull(adapters);

        if (pref == OcrDevicePreference.Cpu)
        {
            return CpuTarget;
        }

        var hardwareAdapters = adapters
            .Where(static a => a.Index >= 0 && (a.Flags & DxgiAdapterFlagSoftware) == 0)
            .ToArray();

        if (hardwareAdapters.Length == 0)
        {
            return CpuTarget;
        }

        var intelArc = FindBestByVendor(hardwareAdapters, IntelVendorId);
        var nvidiaRtx = FindBestByVendor(hardwareAdapters, NvidiaVendorId);

        OcrAdapterInfo? selected = pref switch
        {
            // Task 2 empirical ruling: Auto routes to silent Intel Arc 140T on both AC & battery (zero RTX wakeup).
            OcrDevicePreference.Auto => intelArc,
            OcrDevicePreference.AcRtx5060BatteryArc => isOnAcPower ? (nvidiaRtx ?? intelArc) : intelArc,
            OcrDevicePreference.ForceRtx5060 => nvidiaRtx ?? intelArc,
            OcrDevicePreference.IntelArc140T => intelArc,
            _ => intelArc
        };

        return selected is not null ? ToDirectMlTarget(selected) : CpuTarget;
    }

    /// <summary>
    /// Builds an ordered execution chain with the resolved target first and <see cref="CpuTarget"/> as fallback.
    /// </summary>
    public static IReadOnlyList<OcrExecutionTarget> BuildFallbackChain(
        OcrDevicePreference pref,
        bool isOnAcPower,
        IReadOnlyList<OcrAdapterInfo> adapters)
    {
        var primary = ResolveTarget(pref, isOnAcPower, adapters);
        return primary.UseDirectML
            ? [primary, CpuTarget]
            : [CpuTarget];
    }

    private static OcrAdapterInfo? FindBestByVendor(IReadOnlyList<OcrAdapterInfo> hardwareAdapters, uint vendorId) =>
        hardwareAdapters
            .Where(a => a.VendorId == vendorId)
            .OrderByDescending(static a => a.DedicatedVideoMemoryBytes)
            .ThenBy(static a => a.Index)
            .FirstOrDefault();

    private static OcrExecutionTarget ToDirectMlTarget(OcrAdapterInfo adapter)
    {
        var label = string.IsNullOrWhiteSpace(adapter.Description)
            ? $"DirectML[{adapter.Index}] (0x{adapter.VendorId:X4})"
            : $"{adapter.Description} (DirectML[{adapter.Index}])";

        return new OcrExecutionTarget(
            UseDirectML: true,
            AdapterIndex: adapter.Index,
            DeviceLabel: label);
    }
}

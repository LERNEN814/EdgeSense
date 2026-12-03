using System.Runtime.InteropServices;
using EdgeSense.Core.Config;
using EdgeSense.Core.Ocr;

namespace EdgeSense.AiWorker;

/// <summary>
/// Queries Windows AC/battery power status and enumerates DXGI graphics adapters
/// to resolve the active DirectML / CPU execution chain via <see cref="OcrDeviceRouting"/>.
/// </summary>
public sealed class DxgiAdapterSelector
{
    private const int DxgiErrorNotFound = unchecked((int)0x887A0002);

    private readonly Func<bool>? _isOnAcPowerOverride;
    private readonly Func<IReadOnlyList<OcrAdapterInfo>>? _adapterEnumeratorOverride;

    public DxgiAdapterSelector(
        Func<bool>? isOnAcPowerOverride = null,
        Func<IReadOnlyList<OcrAdapterInfo>>? adapterEnumeratorOverride = null)
    {
        _isOnAcPowerOverride = isOnAcPowerOverride;
        _adapterEnumeratorOverride = adapterEnumeratorOverride;
    }

    /// <summary>
    /// Returns <see langword="true"/> when running on AC line power (or if status cannot be determined).
    /// </summary>
    public bool IsOnAcPower()
    {
        if (_isOnAcPowerOverride is not null)
        {
            return _isOnAcPowerOverride();
        }

        if (GetSystemPowerStatus(out var status))
        {
            return status.ACLineStatus != 0;
        }

        return true;
    }

    /// <summary>
    /// Enumerates live DXGI 1.1 adapters via <c>CreateDXGIFactory1</c> and <c>IDXGIFactory1.EnumAdapters1</c>.
    /// </summary>
    public IReadOnlyList<OcrAdapterInfo> EnumerateAdapters()
    {
        if (_adapterEnumeratorOverride is not null)
        {
            return _adapterEnumeratorOverride();
        }

        var result = new List<OcrAdapterInfo>();
        var iidFactory1 = typeof(IDXGIFactory1).GUID;
        var hr = CreateDXGIFactory1(ref iidFactory1, out var factoryObj);
        if (hr < 0 || factoryObj is null)
        {
            return result;
        }

        var factory = (IDXGIFactory1)factoryObj;
        try
        {
            for (uint index = 0; ; index++)
            {
                var enumHr = factory.EnumAdapters1(index, out var adapter);
                if (enumHr == DxgiErrorNotFound)
                {
                    break;
                }

                if (enumHr < 0 || adapter is null)
                {
                    break;
                }

                try
                {
                    adapter.GetDesc1(out var desc);
                    result.Add(new OcrAdapterInfo(
                        Index: checked((int)index),
                        VendorId: desc.VendorId,
                        DeviceId: desc.DeviceId,
                        Flags: desc.Flags,
                        DedicatedVideoMemoryBytes: desc.DedicatedVideoMemory.ToUInt64(),
                        Description: (desc.Description ?? string.Empty).Trim()));
                }
                finally
                {
                    Marshal.FinalReleaseComObject(adapter);
                }
            }
        }
        finally
        {
            Marshal.FinalReleaseComObject(factory);
        }

        return result;
    }

    public OcrExecutionTarget ResolvePrimaryTarget(OcrDevicePreference preference) =>
        OcrDeviceRouting.ResolveTarget(preference, IsOnAcPower(), EnumerateAdapters());

    public IReadOnlyList<OcrExecutionTarget> ResolveExecutionChain(OcrDevicePreference preference) =>
        OcrDeviceRouting.BuildFallbackChain(preference, IsOnAcPower(), EnumerateAdapters());

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out object? ppFactory);

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public long AdapterLuid;
        public uint Flags;
    }

    [ComImport]
    [Guid("770aae78-f26f-4dba-a829-253c83d1b387")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        // IDXGIObject (4)
        void SetPrivateData();
        void SetPrivateDataInterface();
        void GetPrivateData();
        void GetParent();

        // IDXGIFactory (5)
        void EnumAdapters();
        void MakeWindowAssociation();
        void GetWindowAssociation();
        void CreateSwapChain();
        void CreateSoftwareAdapter();

        // IDXGIFactory1 (2)
        [PreserveSig]
        int EnumAdapters1(uint adapter, [MarshalAs(UnmanagedType.Interface)] out IDXGIAdapter1? ppAdapter);
        void IsCurrent();
    }

    [ComImport]
    [Guid("29038f61-3839-4626-91fd-086879011a05")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter1
    {
        // IDXGIObject (4)
        void SetPrivateData();
        void SetPrivateDataInterface();
        void GetPrivateData();
        void GetParent();

        // IDXGIAdapter (3)
        void EnumOutputs();
        void GetDesc();
        void CheckInterfaceSupport();

        // IDXGIAdapter1 (1)
        void GetDesc1(out DXGI_ADAPTER_DESC1 pDesc);
    }
}

using System.Runtime.InteropServices;

namespace BrowseDesk.Audio;

/// <summary>
/// Bluetooth speakers as Windows playback devices. An endpoint is Bluetooth when its topology connects to a KS
/// filter of the Bluetooth enumerator. Reconnecting a paired speaker uses the Bluetooth audio driver's one-shot
/// reconnect property, the same call Windows' "Connect" button makes (as in ToothTray).
/// </summary>
public static class BluetoothAudio
{
    private static readonly Guid PropertySetBtAudio = new("7fa06c40-b8f6-4c7e-8556-e8c33a12e54d");
    private const uint OneShotReconnect = 0;
    private const uint PropertyTypeGet = 0x1;

    public static bool IsBluetooth(string endpointId)
    {
        var filterId = FilterId(endpointId);
        return filterId is not null && IsBluetoothFilter(filterId);
    }

    /// <summary>Recognises the KS filter device id of the Bluetooth audio drivers (A2DP and hands-free).</summary>
    public static bool IsBluetoothFilter(string filterId) =>
        filterId.Contains("bthenum", StringComparison.OrdinalIgnoreCase)
        || filterId.Contains("bthhfenum", StringComparison.OrdinalIgnoreCase)
        || filterId.Contains("bthleenum", StringComparison.OrdinalIgnoreCase);

    public static void Reconnect(string endpointId)
    {
        var filterId = FilterId(endpointId);
        if (filterId is null || !IsBluetoothFilter(filterId))
        {
            throw new InvalidOperationException("This output is not a Bluetooth speaker.");
        }

        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
        Marshal.ThrowExceptionForHR(enumerator.GetDevice(filterId, out var filter));
        var iid = typeof(IKsControl).GUID;
        Marshal.ThrowExceptionForHR(filter.Activate(ref iid, 0x17, IntPtr.Zero, out var control));

        var property = new KsProperty { Set = PropertySetBtAudio, Id = OneShotReconnect, Flags = PropertyTypeGet };
        var hresult = ((IKsControl)control).KsProperty(ref property, (uint)Marshal.SizeOf<KsProperty>(), IntPtr.Zero, 0, out _);
        Marshal.ThrowExceptionForHR(hresult);
    }

    /// <summary>The device id of the KS filter behind an endpoint (endpoint → connector → connected part's device).</summary>
    private static string? FilterId(string endpointId)
    {
        try
        {
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            if (enumerator.GetDevice(endpointId, out var device) != 0)
            {
                return null;
            }

            var iid = typeof(IDeviceTopology).GUID;
            if (device.Activate(ref iid, 0x17, IntPtr.Zero, out var topologyObject) != 0)
            {
                return null;
            }

            var topology = (IDeviceTopology)topologyObject;
            if (topology.GetConnector(0, out var connector) != 0 || connector.GetDeviceIdConnectedTo(out var filterId) != 0)
            {
                return null;
            }

            return filterId;
        }
        catch (COMException)
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KsProperty
    {
        public Guid Set;
        public uint Id;
        public uint Flags;
    }

    [ComImport]
    [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject;

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints();
        void GetDefaultAudioEndpoint();

        [PreserveSig]
        int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
    }

    [ComImport]
    [Guid("2A07407E-6497-4A18-9787-32F79BD0D98F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeviceTopology
    {
        void GetConnectorCount();

        [PreserveSig]
        int GetConnector(uint index, out IConnector connector);
    }

    [ComImport]
    [Guid("9c2c4058-23f5-41de-877a-df3af236a09e")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IConnector
    {
        void GetType_();
        void GetDataFlow();
        void ConnectTo();
        void Disconnect();
        void IsConnected();
        void GetConnectedTo();
        void GetConnectorIdConnectedTo();

        [PreserveSig]
        int GetDeviceIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string deviceId);
    }

    [ComImport]
    [Guid("28F54685-06FD-11D2-B27A-00A0C9223196")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IKsControl
    {
        [PreserveSig]
        int KsProperty(ref KsProperty property, uint propertyLength, IntPtr data, uint dataLength, out uint bytesReturned);
    }
}

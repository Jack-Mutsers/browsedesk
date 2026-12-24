using System.Runtime.InteropServices;

namespace BrowseDesk.Audio;

/// <summary>
/// Per-app output device, the setting behind Windows' "Volume mixer → app → Output device". Windows has no public
/// API for it; this uses the internal AudioPolicyConfig factory the mixer uses, like EarTrumpet does (Windows 10
/// 21H2 and later, including Windows 11).
/// </summary>
public static class AppOutputRouting
{
    private const string DevicePrefix = @"\\?\SWD#MMDEVAPI#";
    private const string RenderInterface = "#{e6327cad-dcec-4949-ae8a-991e976a79d2}";

    /// <summary>Endpoint id like "{0.0.0.00000000}.{guid}" to the device path the policy config expects, and back.</summary>
    public static string ToDevicePath(string endpointId) => DevicePrefix + endpointId + RenderInterface;

    public static string? FromDevicePath(string? path)
    {
        if (string.IsNullOrEmpty(path) || !path.StartsWith(DevicePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var end = path.IndexOf('#', DevicePrefix.Length);
        return end < 0 ? path[DevicePrefix.Length..] : path[DevicePrefix.Length..end];
    }

    /// <summary>Sends the process' sound to the endpoint, or to the Windows default when null.</summary>
    public static void Set(int processId, string? endpointId)
    {
        var factory = Factory();
        var path = endpointId is null ? IntPtr.Zero : CreateHString(ToDevicePath(endpointId));

        try
        {
            foreach (var role in new[] { ERole.Console, ERole.Multimedia })
            {
                Marshal.ThrowExceptionForHR(factory.SetPersistedDefaultAudioEndpoint((uint)processId, EDataFlow.Render, role, path));
            }
        }
        finally
        {
            if (path != IntPtr.Zero)
            {
                WindowsDeleteString(path);
            }
        }
    }

    /// <summary>The endpoint the process is routed to, or null when it follows the Windows default.</summary>
    public static string? Get(int processId)
    {
        try
        {
            return Factory().GetPersistedDefaultAudioEndpoint((uint)processId, EDataFlow.Render, ERole.Multimedia, out var path) == 0
                ? FromDevicePath(path)
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static IAudioPolicyConfigFactory Factory()
    {
        var className = CreateHString("Windows.Media.Internal.AudioPolicyConfig");
        try
        {
            var iid = typeof(IAudioPolicyConfigFactory).GUID;
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(className, ref iid, out var factory));
            return (IAudioPolicyConfigFactory)factory;
        }
        finally
        {
            WindowsDeleteString(className);
        }
    }

    private static IntPtr CreateHString(string value)
    {
        Marshal.ThrowExceptionForHR(WindowsCreateString(value, (uint)value.Length, out var hstring));
        return hstring;
    }

    private enum EDataFlow
    {
        Render = 0,
    }

    private enum ERole
    {
        Console = 0,
        Multimedia = 1,
    }

    /// <summary>
    /// IInspectable-based, declared as IUnknown with the three IInspectable methods first (.NET has no IInspectable
    /// COM interop). The unused methods only keep the slots in place.
    /// </summary>
    [ComImport]
    [Guid("ab3d4648-e242-459f-b02f-541c70306324")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioPolicyConfigFactory
    {
        void GetIids();
        void GetRuntimeClassName();
        void GetTrustLevel();
        void AddCtxVolumeChange();
        void RemoveCtxVolumeChanged();
        void AddRingerVibrateStateChanged();
        void RemoveRingerVibrateStateChange();
        void SetVolumeGroupGainForId();
        void GetVolumeGroupGainForId();
        void GetActiveVolumeGroupForEndpointId();
        void GetVolumeGroupsForEndpoint();
        void GetCurrentVolumeContext();
        void SetVolumeGroupMuteForId();
        void GetVolumeGroupMuteForId();
        void SetRingerVibrateState();
        void GetRingerVibrateState();
        void SetPreferredChatApplication();
        void ResetPreferredChatApplication();
        void GetPreferredChatApplication();
        void GetCurrentChatApplications();
        void AddChatContextChanged();
        void RemoveChatContextChanged();

        [PreserveSig]
        int SetPersistedDefaultAudioEndpoint(uint processId, EDataFlow flow, ERole role, IntPtr deviceId);

        [PreserveSig]
        int GetPersistedDefaultAudioEndpoint(uint processId, EDataFlow flow, ERole role, [MarshalAs(UnmanagedType.HString)] out string deviceId);

        [PreserveSig]
        int ClearAllPersistedApplicationDefaultEndpoints();
    }

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object factory);

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string sourceString, uint length, out IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr hstring);
}

using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace Leyline.VirtualAudio;

/// <summary>
/// Gives the Windows endpoints of the Leyline USB sound card their cables' names. Windows 10's USB audio driver names
/// them after the terminal type ("Speakers", "Line"); the endpoint name can be changed through IPolicyConfig (as the
/// Sound control panel's rename does, no administrator rights needed), and Windows keeps it for the device.
/// Each endpoint is wired to topology pin 2 x cable index (+ 1 for a recording endpoint), in descriptor order.
/// </summary>
public static class EndpointNames
{
    /// <summary>Fragment of the endpoints' device instance path that identifies the Leyline USB sound card.</summary>
    public const string DeviceMatch = "VID_1209&PID_5401";

    static readonly PropertyKey DeviceDesc = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 2);

    /// <summary>
    /// The endpoints of the sound card, by cable index: the active ones, and with <paramref name="includeDisabled"/>
    /// also those turned off (hidden with <see cref="SetVisible"/>, or Disable in the Sound control panel).
    /// </summary>
    public static Dictionary<int, MMDevice> FindEndpoints(IReadOnlyList<VirtualCable> cables, bool includeDisabled = false)
    {
        var found = new Dictionary<int, MMDevice>();
        using var enumerator = new MMDeviceEnumerator();
        var states = includeDisabled ? DeviceState.Active | DeviceState.Disabled : DeviceState.Active;
        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.All, states))
        {
            try
            {
                string? path = device.DeviceTopology.GetConnector(0).ConnectedTo?.Part?.GlobalId;
                if (path == null || !path.Contains(DeviceMatch, StringComparison.OrdinalIgnoreCase))
                    continue;

                int pin = (int)(device.DeviceTopology.GetConnector(0).ConnectedTo.Part.LocalId & 0xFFFF);
                int cable = pin / 2;
                bool render = device.DataFlow == DataFlow.Render;
                if (cable < cables.Count && (cables[cable].Direction == CableDirection.Render) == render)
                    found[cable] = device;
            }
            catch (COMException)
            {
                // Endpoint without a readable topology (not ours)
            }
        }
        return found;
    }

    /// <summary>Renames each endpoint whose name differs from its cable's. Returns how many were renamed.</summary>
    public static int Apply(IReadOnlyList<VirtualCable> cables)
    {
        int renamed = 0;
        foreach (var (cable, device) in FindEndpoints(cables))
        {
            string current = device.Properties[DeviceDesc]?.Value as string ?? string.Empty;
            if (current == cables[cable].Name)
                continue;
            if (SetEndpointName(device.ID, cables[cable].Name))
                renamed++;
        }
        return renamed;
    }

    /// <summary>
    /// Makes an endpoint Windows' default device: for everything (console and multimedia) or, with
    /// <paramref name="communications"/>, for voice apps only.
    /// </summary>
    public static bool SetDefault(string endpointId, bool communications)
    {
        try
        {
            var policy = (IPolicyConfig)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9"))!)!;
            try
            {
                if (communications)
                    return policy.SetDefaultEndpoint(endpointId, 2) == 0;          // eCommunications
                return policy.SetDefaultEndpoint(endpointId, 0) == 0 &&             // eConsole
                       policy.SetDefaultEndpoint(endpointId, 1) == 0;               // eMultimedia
            }
            finally
            {
                Marshal.ReleaseComObject(policy);
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Turns an endpoint on or off for all of Windows, as Enable/Disable in the Sound control panel does: a disabled
    /// endpoint disappears from apps' device lists but the sound card stays plugged in.
    /// </summary>
    public static bool SetVisible(string endpointId, bool visible)
    {
        try
        {
            var policy = (IPolicyConfig)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9"))!)!;
            try
            {
                return policy.SetEndpointVisibility(endpointId, visible ? 1 : 0) == 0;
            }
            finally
            {
                Marshal.ReleaseComObject(policy);
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Windows' audio policy object; release it with Marshal.ReleaseComObject.</summary>
    internal static IPolicyConfig OpenPolicy() =>
        (IPolicyConfig)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9"))!)!;

    static bool SetEndpointName(string endpointId, string name)
    {
        var policy = (IPolicyConfig)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9"))!)!;
        try
        {
            var key = new PropKey { FormatId = DeviceDesc.formatId, PropertyId = DeviceDesc.propertyId };
            var value = new PropVariant { VarType = 31, Pointer = Marshal.StringToCoTaskMemUni(name) };   // VT_LPWSTR
            try
            {
                return policy.SetPropertyValue(endpointId, 0, ref key, ref value) == 0;
            }
            finally
            {
                Marshal.FreeCoTaskMem(value.Pointer);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(policy);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PropKey
    {
        public Guid FormatId;
        public int PropertyId;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PropVariant
    {
        public ushort VarType;
        public ushort Reserved1, Reserved2, Reserved3;
        public IntPtr Pointer;
        public IntPtr Pointer2;
    }

    // Undocumented but stable since Windows 7 (used by the Sound control panel)
    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IPolicyConfig
    {
        int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string id, out IntPtr format);
        [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, int defaultFormat, out IntPtr format);
        int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id);
        [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr endpointFormat, IntPtr mixFormat);
        int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string id, int defaultPeriod, out long period, out long minimumPeriod);
        int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string id, ref long period);
        int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr mode);
        int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr mode);
        int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string id, int fxStore, ref PropKey key, out PropVariant value);
        [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string id, int fxStore, ref PropKey key, ref PropVariant value);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string id, int visible);
    }
}

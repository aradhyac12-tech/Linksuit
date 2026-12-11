using System.Runtime.InteropServices;

namespace LinkSuite.Service.Core;

/// <summary>
/// Undocumented-but-stable COM interface Windows itself uses (via the
/// volume mixer / Settings app) to change the system's default audio
/// endpoint. There is no supported public Win32/.NET API for this, so this
/// interop shim is the standard approach every "set default audio device"
/// tool on Windows ends up using. The GUIDs/vtable layout below are the ones
/// that have remained stable from Vista through Windows 11.
/// </summary>
public enum ERole
{
    eConsole = 0,
    eMultimedia = 1,
    eCommunications = 2
}

[ComImport]
[Guid("f8679f50-850a-41cf-9c72-430f290290c8")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPolicyConfig
{
    [PreserveSig] int GetMixFormat(string deviceId, out IntPtr format);
    [PreserveSig] int GetDeviceFormat(string deviceId, bool bDefault, out IntPtr format);
    [PreserveSig] int ResetDeviceFormat(string deviceId);
    [PreserveSig] int SetDeviceFormat(string deviceId, IntPtr format, IntPtr mixFormat);
    [PreserveSig] int GetProcessingPeriod(string deviceId, bool bDefault, out long defaultPeriod, out long minimumPeriod);
    [PreserveSig] int SetProcessingPeriod(string deviceId, long period);
    [PreserveSig] int GetShareMode(string deviceId, out IntPtr mode);
    [PreserveSig] int SetShareMode(string deviceId, IntPtr mode);
    [PreserveSig] int GetPropertyValue(string deviceId, bool bFxStore, ref PropertyKey key, out PropVariant value);
    [PreserveSig] int SetPropertyValue(string deviceId, bool bFxStore, ref PropertyKey key, ref PropVariant value);
    [PreserveSig] int SetDefaultEndpoint(string deviceId, ERole role);
    [PreserveSig] int SetEndpointVisibility(string deviceId, bool bVisible);
}

[ComImport]
[Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")] // CPolicyConfigClient
internal class PolicyConfigClient { }

[StructLayout(LayoutKind.Sequential)]
internal struct PropertyKey
{
    public Guid fmtid;
    public int pid;
}

[StructLayout(LayoutKind.Sequential)]
internal struct PropVariant
{
    public ushort vt;
    public ushort wReserved1, wReserved2, wReserved3;
    public IntPtr p;
    public int p2;
}

/// <summary>Thin, defensive wrapper so a failed interop call never crashes the service.</summary>
public static class DefaultAudioEndpointSwitcher
{
    public static bool TrySetDefault(string deviceId, ILogger logger)
    {
        try
        {
            var policyConfig = (IPolicyConfig)new PolicyConfigClient();
            // Set for all three roles so both "default" and "communications" follow the switch.
            policyConfig.SetDefaultEndpoint(deviceId, ERole.eConsole);
            policyConfig.SetDefaultEndpoint(deviceId, ERole.eMultimedia);
            policyConfig.SetDefaultEndpoint(deviceId, ERole.eCommunications);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to set default audio endpoint via IPolicyConfig");
            return false;
        }
    }
}

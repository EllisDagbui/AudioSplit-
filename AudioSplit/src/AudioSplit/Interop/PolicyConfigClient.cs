using System.Runtime.InteropServices;

namespace AudioSplit.Interop;

/// <summary>
/// Windows Core Audio endpoint role enum matching ERole in mmdeviceapi.h.
/// </summary>
public enum EndpointRole : uint
{
    Console = 0,
    Multimedia = 1,
    Communications = 2
}

/// <summary>
/// Safe wrapper around the undocumented Windows IPolicyConfig COM interface
/// (CLSID 870af99c-171d-4f9e-af0d-e63df40c2bc9, IID f8679f50-850a-41cf-9c72-430f290290c8)
/// used across Windows 7–11 to switch the default playback/recording endpoint.
/// </summary>
public static class PolicyConfigClient
{
    [ComImport]
    [Guid("f8679f50-850a-41cf-9c72-430f290290c8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        // IUnknown occupies vtable slots 0–2.
        [PreserveSig] int GetMixFormat();        // Slot 3
        [PreserveSig] int GetDeviceFormat();     // Slot 4
        [PreserveSig] int ResetDeviceFormat();   // Slot 5
        [PreserveSig] int SetDeviceFormat();     // Slot 6
        [PreserveSig] int GetProcessingPeriod(); // Slot 7
        [PreserveSig] int SetProcessingPeriod(); // Slot 8
        [PreserveSig] int GetShareMode();        // Slot 9
        [PreserveSig] int SetShareMode();        // Slot 10
        [PreserveSig] int GetPropertyValue();    // Slot 11
        [PreserveSig] int SetPropertyValue();    // Slot 12

        [PreserveSig]
        int SetDefaultEndpoint(
            [In][MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId,
            [In][MarshalAs(UnmanagedType.U4)] EndpointRole role); // Slot 13
    }

    [ComImport]
    [Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    private class CPolicyConfigClient
    {
    }

    public static bool TrySetDefaultEndpoint(string deviceId, out string? error, bool includeCommunications = true)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            error = "Device ID is empty.";
            return false;
        }

        object? raw = null;
        try
        {
            raw = new CPolicyConfigClient();
            var policy = (IPolicyConfig)raw;

            int hr = policy.SetDefaultEndpoint(deviceId, EndpointRole.Console);
            if (hr != 0)
            {
                error = $"Windows refused default endpoint change (HRESULT 0x{hr:X8}).";
                return false;
            }

            hr = policy.SetDefaultEndpoint(deviceId, EndpointRole.Multimedia);
            if (hr != 0)
            {
                error = $"Windows refused multimedia default change (HRESULT 0x{hr:X8}).";
                return false;
            }

            if (includeCommunications)
            {
                // Communications role is best-effort so headset call defaults don't block main switch.
                _ = policy.SetDefaultEndpoint(deviceId, EndpointRole.Communications);
            }

            return true;
        }
        catch (Exception ex)
        {
            error = $"Could not change Windows default device: {ex.Message}";
            return false;
        }
        finally
        {
            if (raw is not null && Marshal.IsComObject(raw))
            {
                try { Marshal.FinalReleaseComObject(raw); } catch { }
            }
        }
    }
}

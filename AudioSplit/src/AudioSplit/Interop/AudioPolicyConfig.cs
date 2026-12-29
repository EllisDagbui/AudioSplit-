using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace AudioSplit.Interop;

/// <summary>
/// Wraps Windows' INTERNAL, UNDOCUMENTED WinRT activation factory:
///   "Windows.Media.Internal.AudioPolicyConfig"
///
/// This is the same mechanism used by Windows 10/11 Sound Settings ("App volume and device preferences")
/// and open-source utilities such as EarTrumpet to redirect individual running processes to specific
/// audio endpoints.
///
/// AUDIT NOTES (What IS vs IS NOT reliably verifiable without live testing on the target OS build):
///   - Verified in public reverse-engineered references (EarTrumpet / SoundSwitch / AudioRouter):
///       * Activatable class: "Windows.Media.Internal.AudioPolicyConfig"
///       * Downlevel Win10 IID (RS4–20H2): {2a59116d-6c4f-45e0-a74f-707e3fef9258}
///       * Win10 21H2+ / Win11 IID:        {ab3d4648-e242-459f-b02f-541c70306324}
///       * Device interface GUIDs: Render  {e6327cad-dcec-4949-ae8a-991e976a79d2}
///                                 Capture {2eef81be-33fa-4800-9670-1cd474972c3f}
///       * Known slot layout: IUnknown(0..2) + IInspectable(3..5) + 19 methods(6..24)
///                            Slot 25 = SetPersistedDefaultAudioEndpoint(pid, flow, role, HSTRING)
///                            Slot 26 = GetPersistedDefaultAudioEndpoint(pid, flow, role, out HSTRING)
///                            Slot 27 = ClearAllPersistedApplicationDefaultEndpoints()
///   - CANNOT be reliably verified statically across all Windows builds:
///       * Exact vtable indices on Windows 11 24H2 (build 26100+), 25H2, or future feature updates.
///       * Whether slot 27 (ClearAllPersistedApplicationDefaultEndpoints) remained unchanged across
///         every cumulative update (some reverse-engineered references report slot drift on specific builds).
///       * Whether SetPersistedDefaultAudioEndpoint returns S_OK as a no-op stub on future OS updates.
///
/// Always verify per-app routing live on the target Windows version before shipping to end users.
/// </summary>
public sealed class AudioPolicyConfig : IDisposable
{
    private const string ActivatableClassId = "Windows.Media.Internal.AudioPolicyConfig";

    private static readonly Guid Iid21H2AndLater = new("ab3d4648-e242-459f-b02f-541c70306324");
    private static readonly Guid IidDownlevel = new("2a59116d-6c4f-45e0-a74f-707e3fef9258");

    private const string DevInterfaceAudioRender = "{e6327cad-dcec-4949-ae8a-991e976a79d2}";
    private const string DevInterfaceAudioCapture = "{2eef81be-33fa-4800-9670-1cd474972c3f}";
    private const string SwdPrefix = @"\\?\SWD#MMDEVAPI#";

    private const int SetPersistedEndpointSlot = 25;
    private const int GetPersistedEndpointSlot = 26;
    private const int ClearAllPersistedEndpointsSlot = 27;

    // Windows 11 24H2 starts at build 26100; internal COM layouts must be tested live on newer builds.
    private const int FirstUnverifiedOsBuild = 26100;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetPersistedDefaultAudioEndpointDelegate(
        IntPtr self,
        uint processId,
        int dataFlow,
        int role,
        IntPtr deviceIdHString);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetPersistedDefaultAudioEndpointDelegate(
        IntPtr self,
        uint processId,
        int dataFlow,
        int role,
        out IntPtr deviceIdHString);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ClearAllPersistedEndpointsDelegate(IntPtr self);

    private readonly object _sync = new();
    private IntPtr _factoryPtr;
    private SetPersistedDefaultAudioEndpointDelegate? _setEndpoint;
    private GetPersistedDefaultAudioEndpointDelegate? _getEndpoint;
    private ClearAllPersistedEndpointsDelegate? _clearAll;
    private bool _disposed;

    public bool IsSupported { get; }
    public bool IsUnverifiedNewerBuild { get; }
    public int OsBuildNumber { get; }
    public string ActiveVariant { get; }
    public string? InitializationError { get; }

    public AudioPolicyConfig()
    {
        OsBuildNumber = Environment.OSVersion.Version.Build;
        IsUnverifiedNewerBuild = OsBuildNumber >= FirstUnverifiedOsBuild;

        IntPtr classIdHString = IntPtr.Zero;
        try
        {
            int hrCreate = Win32Native.WindowsCreateString(
                ActivatableClassId,
                ActivatableClassId.Length,
                out classIdHString);

            if (hrCreate != Win32Native.S_OK || classIdHString == IntPtr.Zero)
            {
                InitializationError = $"WindowsCreateString failed (0x{hrCreate:X8}).";
                ActiveVariant = "Unavailable";
                return;
            }

            Guid iid = Iid21H2AndLater;
            int hr = Win32Native.RoGetActivationFactory(classIdHString, ref iid, out _factoryPtr);
            if (hr == Win32Native.S_OK && _factoryPtr != IntPtr.Zero)
            {
                ActiveVariant = IsUnverifiedNewerBuild
                    ? $"Win11 21H2+ IID on build {OsBuildNumber} (verify live)"
                    : $"Win10 21H2+ / Win11 (build {OsBuildNumber})";
            }
            else
            {
                iid = IidDownlevel;
                hr = Win32Native.RoGetActivationFactory(classIdHString, ref iid, out _factoryPtr);
                if (hr == Win32Native.S_OK && _factoryPtr != IntPtr.Zero)
                {
                    ActiveVariant = $"Win10 Downlevel (build {OsBuildNumber})";
                }
                else
                {
                    InitializationError = $"AudioPolicyConfig unavailable on OS build {OsBuildNumber} (0x{hr:X8}).";
                    ActiveVariant = "Unavailable";
                    return;
                }
            }

            IntPtr vtable = Marshal.ReadIntPtr(_factoryPtr);
            if (vtable == IntPtr.Zero)
            {
                InitializationError = "AudioPolicyConfig returned a null vtable pointer.";
                ActiveVariant = "Unavailable";
                ReleaseFactory();
                return;
            }

            IntPtr setPtr = Marshal.ReadIntPtr(vtable, SetPersistedEndpointSlot * IntPtr.Size);
            IntPtr getPtr = Marshal.ReadIntPtr(vtable, GetPersistedEndpointSlot * IntPtr.Size);
            IntPtr clearPtr = Marshal.ReadIntPtr(vtable, ClearAllPersistedEndpointsSlot * IntPtr.Size);

            if (setPtr == IntPtr.Zero || getPtr == IntPtr.Zero || clearPtr == IntPtr.Zero)
            {
                InitializationError = "AudioPolicyConfig vtable contained null method pointers.";
                ActiveVariant = "Unavailable";
                ReleaseFactory();
                return;
            }

            _setEndpoint = Marshal.GetDelegateForFunctionPointer<SetPersistedDefaultAudioEndpointDelegate>(setPtr);
            _getEndpoint = Marshal.GetDelegateForFunctionPointer<GetPersistedDefaultAudioEndpointDelegate>(getPtr);
            _clearAll = Marshal.GetDelegateForFunctionPointer<ClearAllPersistedEndpointsDelegate>(clearPtr);

            IsSupported = true;
        }
        catch (Exception ex)
        {
            InitializationError = ex.Message;
            ActiveVariant = "Unavailable";
            ReleaseFactory();
        }
        finally
        {
            if (classIdHString != IntPtr.Zero)
                Win32Native.WindowsDeleteString(classIdHString);
        }
    }

    public bool TrySetPersistedDefaultAudioEndpoint(
        uint processId,
        DataFlow flow,
        string? mmDeviceId,
        out string? error)
    {
        error = null;
        if (processId == 0)
        {
            error = "Cannot redirect process ID 0.";
            return false;
        }

        if (!IsSupported || _setEndpoint is null)
        {
            error = InitializationError ?? "Per-app routing interface is not supported on this Windows build.";
            return false;
        }

        lock (_sync)
        {
            if (_disposed || _factoryPtr == IntPtr.Zero)
            {
                error = "AudioPolicyConfig has been disposed.";
                return false;
            }

            IntPtr hDeviceId = IntPtr.Zero;
            try
            {
                if (!string.IsNullOrWhiteSpace(mmDeviceId))
                {
                    string formatted = PackEndpointId(mmDeviceId, flow);
                    int hrStr = Win32Native.WindowsCreateString(formatted, formatted.Length, out hDeviceId);
                    if (hrStr != Win32Native.S_OK)
                    {
                        error = $"WindowsCreateString failed (0x{hrStr:X8}).";
                        return false;
                    }
                }

                Role[] roles = { Role.Console, Role.Multimedia, Role.Communications };
                int lastHr = Win32Native.S_OK;

                foreach (Role role in roles)
                {
                    int hr = _setEndpoint(_factoryPtr, processId, (int)flow, (int)role, hDeviceId);
                    if (hr != Win32Native.S_OK)
                        lastHr = hr;
                }

                if (lastHr != Win32Native.S_OK)
                {
                    error = $"SetPersistedDefaultAudioEndpoint returned HRESULT 0x{lastHr:X8}.";
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                if (hDeviceId != IntPtr.Zero)
                    Win32Native.WindowsDeleteString(hDeviceId);
            }
        }
    }

    public string? GetPersistedDefaultAudioEndpoint(uint processId, DataFlow flow, Role role = Role.Multimedia)
    {
        if (processId == 0 || !IsSupported || _getEndpoint is null)
            return null;

        lock (_sync)
        {
            if (_disposed || _factoryPtr == IntPtr.Zero)
                return null;

            IntPtr hDeviceId = IntPtr.Zero;
            try
            {
                int hr = _getEndpoint(_factoryPtr, processId, (int)flow, (int)role, out hDeviceId);
                if (hr != Win32Native.S_OK || hDeviceId == IntPtr.Zero)
                    return null;

                IntPtr buffer = Win32Native.WindowsGetStringRawBuffer(hDeviceId, out uint len);
                if (buffer == IntPtr.Zero || len == 0)
                    return null;

                string raw = Marshal.PtrToStringUni(buffer, (int)len).TrimEnd('\0');
                return UnpackEndpointId(raw);
            }
            catch
            {
                return null;
            }
            finally
            {
                if (hDeviceId != IntPtr.Zero)
                    Win32Native.WindowsDeleteString(hDeviceId);
            }
        }
    }

    public bool TryClearAllPersistedEndpoints(out string? error)
    {
        error = null;
        if (!IsSupported || _clearAll is null)
        {
            error = InitializationError ?? "Per-app routing interface is unavailable.";
            return false;
        }

        lock (_sync)
        {
            if (_disposed || _factoryPtr == IntPtr.Zero)
            {
                error = "AudioPolicyConfig has been disposed.";
                return false;
            }

            try
            {
                int hr = _clearAll(_factoryPtr);
                if (hr != Win32Native.S_OK)
                {
                    error = $"ClearAllPersistedApplicationDefaultEndpoints failed (0x{hr:X8}).";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }
    }

    private static string PackEndpointId(string mmDeviceId, DataFlow flow)
    {
        string trimmed = mmDeviceId.Trim();
        if (trimmed.StartsWith(SwdPrefix, StringComparison.OrdinalIgnoreCase))
            return trimmed;

        string ifaceGuid = flow == DataFlow.Capture ? DevInterfaceAudioCapture : DevInterfaceAudioRender;
        return $"{SwdPrefix}{trimmed}#{ifaceGuid}";
    }

    private static string? UnpackEndpointId(string? packed)
    {
        if (string.IsNullOrWhiteSpace(packed))
            return null;

        string trimmed = packed.Trim('\0', ' ');
        if (!trimmed.StartsWith(SwdPrefix, StringComparison.OrdinalIgnoreCase))
            return trimmed;

        string body = trimmed[SwdPrefix.Length..];
        int lastHash = body.LastIndexOf('#');
        return lastHash > 0 ? body[..lastHash] : body;
    }

    private void ReleaseFactory()
    {
        if (_factoryPtr != IntPtr.Zero)
        {
            Marshal.Release(_factoryPtr);
            _factoryPtr = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _setEndpoint = null;
            _getEndpoint = null;
            _clearAll = null;
            ReleaseFactory();
        }
    }
}

using System.Runtime.InteropServices;
using System.Threading;
using NAudio.Wave;

namespace AudioSplit.Interop;

/// <summary>
/// Captures audio exclusively from a target Windows process (and its child process tree)
/// using Windows 10 Build 20348+ / Windows 11 Process Loopback Capture
/// (ActivateAudioInterfaceAsync with VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK).
///
/// Allows mirroring a single app's audio (e.g. Spotify, Chrome, Discord) to multiple output
/// devices simultaneously without capturing unrelated system sounds.
/// </summary>
internal sealed class ProcessLoopbackCapture : IDisposable
{
    private const string VirtualAudioDeviceProcessLoopback = @"VAD\Process_Loopback";
    private const uint AudioClientActivationTypeProcessLoopback = 1;
    private const uint ProcessLoopbackModeIncludeTargetProcessTree = 0;
    private const ushort VtBlob = 65;

    private const int AudioClientShareModeShared = 0;
    private const uint AudioClientStreamFlagsLoopback = 0x00020000;
    private const uint AudioClientStreamFlagsEventCallback = 0x00040000;
    private const uint AudioClientBufferFlagsSilent = 0x00000002;
    private const int AudclntEUnsupportedFormat = unchecked((int)0x88890008);

    private static readonly Guid IidIAudioClient = new("1cb9ad4c-dbfa-4c32-b178-c2f568a703b2");
    private static readonly Guid IidIAudioCaptureClient = new("c8adbd64-e71e-48a0-a4de-185c395d3176");

    public static bool IsSupported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348);

    private readonly uint _targetProcessId;
    private IProcessLoopbackAudioClient? _audioClient;
    private IProcessLoopbackCaptureClient? _captureClient;
    private AutoResetEvent? _sampleReadyEvent;
    private Thread? _captureThread;
    private volatile bool _stopRequested;
    private bool _disposed;

    public WaveFormat WaveFormat { get; private set; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);

    public event Action<byte[], int>? DataAvailable;
    public event Action<Exception>? CaptureError;

    public ProcessLoopbackCapture(uint targetProcessId)
    {
        if (!IsSupported)
            throw new PlatformNotSupportedException("Per-app multi-output mirroring requires Windows 10 Build 20348+ or Windows 11.");

        if (targetProcessId == 0)
            throw new ArgumentException("Cannot capture system idle process (PID 0).", nameof(targetProcessId));

        _targetProcessId = targetProcessId;
    }

    public void Start()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(ProcessLoopbackCapture));

        if (_captureThread is not null)
            return;

        IProcessLoopbackAudioClient audioClient = ActivateProcessLoopbackClient(_targetProcessId);
        AutoResetEvent? readyEvent = null;
        IProcessLoopbackCaptureClient? captureClient = null;
        bool useEventCallback = true;

        try
        {
            // Note: IAudioClient.GetMixFormat() returns E_NOTIMPL on VAD\Process_Loopback.
            // Try standard 48 kHz IEEE float stereo first, then common fallbacks.
            WaveFormat[] candidateFormats =
            {
                WaveFormat.CreateIeeeFloatWaveFormat(48000, 2),
                WaveFormat.CreateIeeeFloatWaveFormat(44100, 2),
                new WaveFormat(48000, 16, 2),
                new WaveFormat(44100, 16, 2)
            };

            WaveFormat? acceptedFormat = null;
            int lastHr = 0;

            foreach (WaveFormat candidate in candidateFormats)
            {
                int hr = TryInitializeClient(audioClient, candidate, useEventSync: true);
                if (hr >= 0)
                {
                    acceptedFormat = candidate;
                    useEventCallback = true;
                    break;
                }

                // If driver rejected event callback rather than format, retry polling mode.
                if (hr != AudclntEUnsupportedFormat)
                {
                    int pollHr = TryInitializeClient(audioClient, candidate, useEventSync: false);
                    if (pollHr >= 0)
                    {
                        acceptedFormat = candidate;
                        useEventCallback = false;
                        break;
                    }
                    lastHr = pollHr;
                }
                else
                {
                    lastHr = hr;
                }
            }

            if (acceptedFormat is null)
                Marshal.ThrowExceptionForHR(lastHr != 0 ? lastHr : AudclntEUnsupportedFormat);

            WaveFormat = acceptedFormat;

            if (useEventCallback)
            {
                readyEvent = new AutoResetEvent(false);
                int setEventHr = audioClient.SetEventHandle(readyEvent.SafeWaitHandle.DangerousGetHandle());
                if (setEventHr < 0)
                    Marshal.ThrowExceptionForHR(setEventHr);
            }

            Guid captureIid = IidIAudioCaptureClient;
            int getSvcHr = audioClient.GetService(ref captureIid, out IntPtr pCaptureClient);
            if (getSvcHr < 0 || pCaptureClient == IntPtr.Zero)
                Marshal.ThrowExceptionForHR(getSvcHr < 0 ? getSvcHr : unchecked((int)0x80004005));

            try
            {
                captureClient = (IProcessLoopbackCaptureClient)Marshal.GetObjectForIUnknown(pCaptureClient);
            }
            finally
            {
                Marshal.Release(pCaptureClient);
            }

            int startHr = audioClient.Start();
            if (startHr < 0)
                Marshal.ThrowExceptionForHR(startHr);

            _audioClient = audioClient;
            _captureClient = captureClient;
            _sampleReadyEvent = readyEvent;
            _stopRequested = false;

            _captureThread = new Thread(() => CaptureLoop(captureClient, readyEvent, acceptedFormat.BlockAlign))
            {
                IsBackground = true,
                Name = $"AudioSplit-AppLoopback-{_targetProcessId}",
                Priority = ThreadPriority.AboveNormal
            };
            _captureThread.Start();
        }
        catch
        {
            try { audioClient.Stop(); } catch { }
            ReleaseComObject(captureClient);
            ReleaseComObject(audioClient);
            readyEvent?.Dispose();
            throw;
        }
    }

    private static int TryInitializeClient(IProcessLoopbackAudioClient client, WaveFormat format, bool useEventSync)
    {
        var wfx = WaveFormatEx.FromWaveFormat(format);
        IntPtr pWfx = Marshal.AllocHGlobal(Marshal.SizeOf<WaveFormatEx>());
        try
        {
            Marshal.StructureToPtr(wfx, pWfx, false);
            uint flags = AudioClientStreamFlagsLoopback | (useEventSync ? AudioClientStreamFlagsEventCallback : 0u);
            // 20 ms buffer in 100-ns reference time units for polling mode; 0 lets Windows choose minimum for event sync.
            long bufferDuration = useEventSync ? 0 : 200_000;
            return client.Initialize(
                AudioClientShareModeShared,
                flags,
                bufferDuration,
                0,
                pWfx,
                IntPtr.Zero);
        }
        finally
        {
            Marshal.FreeHGlobal(pWfx);
        }
    }

    private static IProcessLoopbackAudioClient ActivateProcessLoopbackClient(uint processId)
    {
        var activationParams = new AudioClientActivationParams
        {
            ActivationType = AudioClientActivationTypeProcessLoopback,
            ProcessLoopbackParams = new AudioClientProcessLoopbackParams
            {
                TargetProcessId = processId,
                ProcessLoopbackMode = ProcessLoopbackModeIncludeTargetProcessTree
            }
        };

        int paramsSize = Marshal.SizeOf<AudioClientActivationParams>();
        IntPtr pParams = Marshal.AllocHGlobal(paramsSize);
        IntPtr pPropVar = Marshal.AllocHGlobal(Marshal.SizeOf<BlobPropVariant>());

        try
        {
            Marshal.StructureToPtr(activationParams, pParams, false);

            var propVar = new BlobPropVariant
            {
                vt = VtBlob,
                cbSize = (uint)paramsSize,
                pBlobData = pParams
            };
            Marshal.StructureToPtr(propVar, pPropVar, false);

            var handler = new ActivationCompletionHandler();
            Guid audioClientGuid = IidIAudioClient;

            int hr = ActivateAudioInterfaceAsync(
                VirtualAudioDeviceProcessLoopback,
                ref audioClientGuid,
                pPropVar,
                handler,
                out IActivateAudioInterfaceAsyncOperation? asyncOp);

            if (hr < 0)
                Marshal.ThrowExceptionForHR(hr);

            try
            {
                return handler.WaitForClient(TimeSpan.FromSeconds(5));
            }
            finally
            {
                ReleaseComObject(asyncOp);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(pPropVar);
            Marshal.FreeHGlobal(pParams);
        }
    }

    private void CaptureLoop(IProcessLoopbackCaptureClient captureClient, AutoResetEvent? readyEvent, int blockAlign)
    {
        byte[] transferBuffer = new byte[Math.Max(4096, WaveFormat.AverageBytesPerSecond / 10)];

        try
        {
            while (!_stopRequested)
            {
                if (readyEvent is not null)
                    readyEvent.WaitOne(20);
                else
                    Thread.Sleep(8);

                if (_stopRequested)
                    break;

                while (!_stopRequested)
                {
                    int packetHr = captureClient.GetNextPacketSize(out uint framesInNextPacket);
                    if (packetHr < 0)
                        Marshal.ThrowExceptionForHR(packetHr);

                    if (framesInNextPacket == 0)
                        break;

                    int getHr = captureClient.GetBuffer(
                        out IntPtr pData,
                        out uint framesAvailable,
                        out uint flags,
                        out _,
                        out _);

                    if (getHr < 0)
                        Marshal.ThrowExceptionForHR(getHr);

                    int bytesAvailable = checked((int)(framesAvailable * (uint)blockAlign));
                    try
                    {
                        if (bytesAvailable > 0)
                        {
                            if (transferBuffer.Length < bytesAvailable)
                                transferBuffer = new byte[bytesAvailable];

                            if ((flags & AudioClientBufferFlagsSilent) != 0 || pData == IntPtr.Zero)
                                Array.Clear(transferBuffer, 0, bytesAvailable);
                            else
                                Marshal.Copy(pData, transferBuffer, 0, bytesAvailable);

                            DataAvailable?.Invoke(transferBuffer, bytesAvailable);
                        }
                    }
                    finally
                    {
                        captureClient.ReleaseBuffer(framesAvailable);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            if (!_stopRequested)
                CaptureError?.Invoke(ex);
        }
    }

    public void Stop()
    {
        _stopRequested = true;
        try { _sampleReadyEvent?.Set(); } catch { }

        Thread? thread = _captureThread;
        _captureThread = null;
        if (thread is not null && thread != Thread.CurrentThread)
        {
            try { thread.Join(TimeSpan.FromSeconds(1)); } catch { }
        }

        if (_audioClient is not null)
        {
            try { _audioClient.Stop(); } catch { }
        }

        ReleaseComObject(_captureClient);
        _captureClient = null;
        ReleaseComObject(_audioClient);
        _audioClient = null;

        _sampleReadyEvent?.Dispose();
        _sampleReadyEvent = null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Stop();
    }

    private static void ReleaseComObject(object? obj)
    {
        if (obj is null)
            return;
        try
        {
            if (Marshal.IsComObject(obj))
                Marshal.FinalReleaseComObject(obj);
        }
        catch
        {
            // Ignore RCW release errors during device/process teardown.
        }
    }

    #region Native Interop (Mmdevapi.dll / audioclient.h)

    [DllImport("Mmdevapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int ActivateAudioInterfaceAsync(
        string deviceInterfacePath,
        ref Guid riid,
        IntPtr activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation? activationOperation);

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioClientProcessLoopbackParams
    {
        public uint TargetProcessId;
        public uint ProcessLoopbackMode;
    }

    [StructLayout(LayoutKind.Explicit, Size = 12)]
    private struct AudioClientActivationParams
    {
        [FieldOffset(0)]
        public uint ActivationType;

        [FieldOffset(4)]
        public AudioClientProcessLoopbackParams ProcessLoopbackParams;
    }

    // 64-bit PROPVARIANT layout for VT_BLOB (win-x64 / win-arm64).
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct BlobPropVariant
    {
        [FieldOffset(0)]
        public ushort vt;

        [FieldOffset(8)]
        public uint cbSize;

        [FieldOffset(16)]
        public IntPtr pBlobData;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatEx
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;

        public static WaveFormatEx FromWaveFormat(WaveFormat wf) => new()
        {
            wFormatTag = wf.Encoding == WaveFormatEncoding.IeeeFloat ? (ushort)3 : (ushort)1,
            nChannels = (ushort)wf.Channels,
            nSamplesPerSec = (uint)wf.SampleRate,
            nBlockAlign = (ushort)wf.BlockAlign,
            nAvgBytesPerSec = (uint)wf.AverageBytesPerSecond,
            wBitsPerSample = (ushort)wf.BitsPerSample,
            cbSize = 0
        };
    }

    [ComImport]
    [Guid("94ea2b94-e5cc-492e-b5ff-ee4ca9dc543c")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAgileObject
    {
    }

    [ComImport]
    [Guid("41d949ab-9862-444a-80f6-c261334da5eb")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceCompletionHandler
    {
        [PreserveSig]
        int ActivateCompleted([In, MarshalAs(UnmanagedType.Interface)] IActivateAudioInterfaceAsyncOperation activateOperation);
    }

    [ComImport]
    [Guid("72a22d78-cde4-431d-b8cc-843a71199b6d")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceAsyncOperation
    {
        [PreserveSig]
        int GetActivateResult(out int activateResult, out IntPtr activatedInterface);
    }

    [ComImport]
    [Guid("1cb9ad4c-dbfa-4c32-b178-c2f568a703b2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IProcessLoopbackAudioClient
    {
        [PreserveSig]
        int Initialize(
            int shareMode,
            uint streamFlags,
            long hnsBufferDuration,
            long hnsPeriodicity,
            IntPtr pFormat,
            IntPtr audioSessionGuid);

        [PreserveSig]
        int GetBufferSize(out uint pNumBufferFrames);

        [PreserveSig]
        int GetStreamLatency(out long phnsLatency);

        [PreserveSig]
        int GetCurrentPadding(out uint pNumPaddingFrames);

        [PreserveSig]
        int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);

        [PreserveSig]
        int GetMixFormat(out IntPtr ppDeviceFormat);

        [PreserveSig]
        int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);

        [PreserveSig]
        int Start();

        [PreserveSig]
        int Stop();

        [PreserveSig]
        int Reset();

        [PreserveSig]
        int SetEventHandle(IntPtr eventHandle);

        [PreserveSig]
        int GetService(ref Guid riid, out IntPtr ppv);
    }

    [ComImport]
    [Guid("c8adbd64-e71e-48a0-a4de-185c395d3176")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IProcessLoopbackCaptureClient
    {
        [PreserveSig]
        int GetBuffer(
            out IntPtr ppData,
            out uint pNumFramesToRead,
            out uint pdwFlags,
            out ulong pu64DevicePosition,
            out ulong pu64QPCPosition);

        [PreserveSig]
        int ReleaseBuffer(uint numFramesRead);

        [PreserveSig]
        int GetNextPacketSize(out uint pNumFramesInNextPacket);
    }

    private sealed class ActivationCompletionHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        private readonly ManualResetEventSlim _completed = new(false);
        private IProcessLoopbackAudioClient? _client;
        private Exception? _error;

        public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
        {
            try
            {
                int hr = activateOperation.GetActivateResult(out int activateResult, out IntPtr pInterface);
                if (hr < 0)
                {
                    _error = Marshal.GetExceptionForHR(hr);
                    return 0;
                }

                if (activateResult < 0)
                {
                    _error = Marshal.GetExceptionForHR(activateResult);
                    return 0;
                }

                if (pInterface == IntPtr.Zero)
                {
                    _error = new InvalidOperationException("Windows returned a null audio client for process loopback.");
                    return 0;
                }

                try
                {
                    _client = (IProcessLoopbackAudioClient)Marshal.GetObjectForIUnknown(pInterface);
                }
                finally
                {
                    Marshal.Release(pInterface);
                }
            }
            catch (Exception ex)
            {
                _error = ex;
            }
            finally
            {
                _completed.Set();
            }

            return 0;
        }

        public IProcessLoopbackAudioClient WaitForClient(TimeSpan timeout)
        {
            if (!_completed.Wait(timeout))
                throw new TimeoutException("Timed out waiting for Windows process loopback activation.");

            if (_error is not null)
                throw _error;

            return _client ?? throw new InvalidOperationException("Process loopback audio client was unavailable.");
        }
    }

    #endregion
}

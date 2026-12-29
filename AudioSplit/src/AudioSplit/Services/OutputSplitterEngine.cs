using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using AudioSplit.Interop;
using AudioSplit.Models;

namespace AudioSplit.Services;

/// <summary>
/// Real WASAPI multi-output splitter engine supporting BOTH:
/// 1. System Audio / VB-Cable Hub mirroring (WasapiLoopbackCapture on any active output device).
/// 2. Individual App mirroring (Windows 10 20348+ / Windows 11 ProcessLoopbackCapture
///    via ActivateAudioInterfaceAsync + VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK).
///
/// Zero-allocation per-branch DSP pipeline:
///   Source -> ASRC Drift Sync -> 3-Band Biquad EQ -> Stereo Balance ->
///   Branch × Master Gain/Mute -> Auto-Align + Lip-Sync Delay -> Soft Limiter ->
///   Lock-Free Stereo L/R Peak Meter -> WASAPI Render.
/// </summary>
public sealed class OutputSplitterEngine : IDisposable
{
    private interface ILoopbackSource : IDisposable
    {
        WaveFormat WaveFormat { get; }
        event Action<byte[], int>? DataAvailable;
        event Action<Exception>? CaptureError;
        void Start();
    }

    private sealed class DeviceLoopbackSource : ILoopbackSource
    {
        private readonly MMDevice _captureDevice;
        private readonly WasapiLoopbackCapture _capture;
        private EventHandler<WaveInEventArgs>? _dataHandler;
        private EventHandler<StoppedEventArgs>? _stoppedHandler;
        private bool _stopping;

        public WaveFormat WaveFormat => _capture.WaveFormat;
        public event Action<byte[], int>? DataAvailable;
        public event Action<Exception>? CaptureError;

        public DeviceLoopbackSource(MMDevice captureDevice)
        {
            _captureDevice = captureDevice;
            _capture = new WasapiLoopbackCapture(captureDevice);

            _dataHandler = (_, e) =>
            {
                if (!_stopping && e.BytesRecorded > 0)
                    DataAvailable?.Invoke(e.Buffer, e.BytesRecorded);
            };
            _stoppedHandler = (_, e) =>
            {
                if (!_stopping && e.Exception is not null)
                    CaptureError?.Invoke(e.Exception);
            };

            _capture.DataAvailable += _dataHandler;
            _capture.RecordingStopped += _stoppedHandler;
        }

        public void Start() => _capture.StartRecording();

        public void Dispose()
        {
            _stopping = true;
            if (_dataHandler is not null)
                _capture.DataAvailable -= _dataHandler;
            if (_stoppedHandler is not null)
                _capture.RecordingStopped -= _stoppedHandler;

            try { _capture.StopRecording(); } catch { }
            try { _capture.Dispose(); } catch { }
            try { _captureDevice.Dispose(); } catch { }
        }
    }

    private sealed class AppLoopbackSource : ILoopbackSource
    {
        private readonly ProcessLoopbackCapture _capture;
        private readonly Action<byte[], int> _dataHandler;
        private readonly Action<Exception> _errorHandler;
        private bool _stopping;

        public WaveFormat WaveFormat => _capture.WaveFormat;
        public event Action<byte[], int>? DataAvailable;
        public event Action<Exception>? CaptureError;

        public AppLoopbackSource(uint processId)
        {
            _capture = new ProcessLoopbackCapture(processId);
            _dataHandler = (buf, len) =>
            {
                if (!_stopping && len > 0)
                    DataAvailable?.Invoke(buf, len);
            };
            _errorHandler = ex =>
            {
                if (!_stopping)
                    CaptureError?.Invoke(ex);
            };

            _capture.DataAvailable += _dataHandler;
            _capture.CaptureError += _errorHandler;
        }

        public void Start() => _capture.Start();

        public void Dispose()
        {
            _stopping = true;
            _capture.DataAvailable -= _dataHandler;
            _capture.CaptureError -= _errorHandler;
            try { _capture.Dispose(); } catch { }
        }
    }

    private sealed class LoopbackCapturePipeline : IDisposable
    {
        public required string SourceKey { get; init; }
        public required SplitSourceKind SourceKind { get; init; }
        public required string SourceDeviceId { get; init; }
        public required ILoopbackSource Source { get; init; }
        public required WaveFormat CaptureFormat { get; init; }
        public Action<byte[], int>? DataHandler { get; set; }
        public Action<Exception>? ErrorHandler { get; set; }
        public List<SplitOutputBranch> Branches { get; } = new();
        public object BranchLock { get; } = new();
        public bool Stopping { get; set; }

        public void Dispose()
        {
            Stopping = true;

            if (DataHandler is not null)
                Source.DataAvailable -= DataHandler;
            if (ErrorHandler is not null)
                Source.CaptureError -= ErrorHandler;

            try { Source.Dispose(); } catch { }

            List<SplitOutputBranch> toDispose;
            lock (BranchLock)
            {
                toDispose = new List<SplitOutputBranch>(Branches);
                Branches.Clear();
            }

            foreach (SplitOutputBranch branch in toDispose)
                branch.Dispose();
        }
    }

    private sealed class SplitOutputBranch : IDisposable
    {
        public required OutputSplitRoute Route { get; init; }
        public required string PipelineSourceKey { get; init; }
        public required MMDevice TargetDevice { get; init; }
        public required BufferedWaveProvider Buffer { get; init; }
        public required DriftCompensatedResampleProvider Resampler { get; init; }
        public required GainDelayMeterSampleProvider Processor { get; init; }
        public required WasapiOut Output { get; init; }
        public required int SourceSampleRate { get; init; }
        public required int TargetSampleRate { get; init; }
        public required double DevicePeriodMs { get; init; }
        public required int EffectiveLatencyMs { get; init; }
        public int AutoAlignDelayMs { get; set; }
        public EventHandler<StoppedEventArgs>? PlaybackStoppedHandler { get; set; }
        public int DisposedFlag;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref DisposedFlag, 1) != 0)
                return;

            if (PlaybackStoppedHandler is not null)
                Output.PlaybackStopped -= PlaybackStoppedHandler;

            try { Output.Stop(); } catch { }
            try { Output.Dispose(); } catch { }
            try { TargetDevice.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// Immutable biquad coefficient bundle swapped atomically when EQ sliders move.
    /// RBJ Audio EQ Cookbook direct-form II transposed implementation.
    /// </summary>
    private sealed class BiquadCoeffs
    {
        public static readonly BiquadCoeffs Identity = new(1, 0, 0, 0, 0);

        public readonly float B0;
        public readonly float B1;
        public readonly float B2;
        public readonly float A1;
        public readonly float A2;

        private BiquadCoeffs(float b0, float b1, float b2, float a1, float a2)
        {
            B0 = b0;
            B1 = b1;
            B2 = b2;
            A1 = a1;
            A2 = a2;
        }

        public static BiquadCoeffs LowShelf(double sampleRate, double freqHz, double gainDb, double q = 0.7071)
        {
            if (Math.Abs(gainDb) < 0.05) return Identity;
            double a = Math.Pow(10.0, gainDb / 40.0);
            double w0 = 2.0 * Math.PI * Math.Clamp(freqHz, 20.0, sampleRate * 0.45) / sampleRate;
            double cosW0 = Math.Cos(w0);
            double sinW0 = Math.Sin(w0);
            double alpha = sinW0 / (2.0 * q);
            double twoSqrtAAlpha = 2.0 * Math.Sqrt(a) * alpha;

            double b0 = a * ((a + 1.0) - (a - 1.0) * cosW0 + twoSqrtAAlpha);
            double b1 = 2.0 * a * ((a - 1.0) - (a + 1.0) * cosW0);
            double b2 = a * ((a + 1.0) - (a - 1.0) * cosW0 - twoSqrtAAlpha);
            double a0 = (a + 1.0) + (a - 1.0) * cosW0 + twoSqrtAAlpha;
            double a1 = -2.0 * ((a - 1.0) + (a + 1.0) * cosW0);
            double a2 = (a + 1.0) + (a - 1.0) * cosW0 - twoSqrtAAlpha;

            return new BiquadCoeffs((float)(b0 / a0), (float)(b1 / a0), (float)(b2 / a0), (float)(a1 / a0), (float)(a2 / a0));
        }

        public static BiquadCoeffs Peaking(double sampleRate, double freqHz, double gainDb, double q = 1.0)
        {
            if (Math.Abs(gainDb) < 0.05) return Identity;
            double a = Math.Pow(10.0, gainDb / 40.0);
            double w0 = 2.0 * Math.PI * Math.Clamp(freqHz, 20.0, sampleRate * 0.45) / sampleRate;
            double cosW0 = Math.Cos(w0);
            double sinW0 = Math.Sin(w0);
            double alpha = sinW0 / (2.0 * q);

            double b0 = 1.0 + alpha * a;
            double b1 = -2.0 * cosW0;
            double b2 = 1.0 - alpha * a;
            double a0 = 1.0 + alpha / a;
            double a1 = -2.0 * cosW0;
            double a2 = 1.0 - alpha / a;

            return new BiquadCoeffs((float)(b0 / a0), (float)(b1 / a0), (float)(b2 / a0), (float)(a1 / a0), (float)(a2 / a0));
        }

        public static BiquadCoeffs HighShelf(double sampleRate, double freqHz, double gainDb, double q = 0.7071)
        {
            if (Math.Abs(gainDb) < 0.05) return Identity;
            double a = Math.Pow(10.0, gainDb / 40.0);
            double w0 = 2.0 * Math.PI * Math.Clamp(freqHz, 20.0, sampleRate * 0.45) / sampleRate;
            double cosW0 = Math.Cos(w0);
            double sinW0 = Math.Sin(w0);
            double alpha = sinW0 / (2.0 * q);
            double twoSqrtAAlpha = 2.0 * Math.Sqrt(a) * alpha;

            double b0 = a * ((a + 1.0) + (a - 1.0) * cosW0 + twoSqrtAAlpha);
            double b1 = -2.0 * a * ((a - 1.0) + (a + 1.0) * cosW0);
            double b2 = a * ((a + 1.0) + (a - 1.0) * cosW0 - twoSqrtAAlpha);
            double a0 = (a + 1.0) - (a - 1.0) * cosW0 + twoSqrtAAlpha;
            double a1 = 2.0 * ((a - 1.0) - (a + 1.0) * cosW0);
            double a2 = (a + 1.0) - (a - 1.0) * cosW0 - twoSqrtAAlpha;

            return new BiquadCoeffs((float)(b0 / a0), (float)(b1 / a0), (float)(b2 / a0), (float)(a1 / a0), (float)(a2 / a0));
        }
    }

    private sealed class EqBundle
    {
        public static readonly EqBundle Bypass = new(BiquadCoeffs.Identity, BiquadCoeffs.Identity, BiquadCoeffs.Identity, false);
        public readonly BiquadCoeffs Low;
        public readonly BiquadCoeffs Mid;
        public readonly BiquadCoeffs High;
        public readonly bool Enabled;

        public EqBundle(BiquadCoeffs low, BiquadCoeffs mid, BiquadCoeffs high, bool enabled)
        {
            Low = low;
            Mid = mid;
            High = high;
            Enabled = enabled;
        }
    }

    /// <summary>
    /// Zero-allocation ISampleProvider stage performing 3-band biquad EQ, stereo balance,
    /// circular lip-sync delay (manual 0–300 ms + hardware auto-align), smooth gain ramping
    /// (branch × master), mute gating, soft limiting, and lock-free stereo L/R peak metering.
    /// </summary>
    private sealed class GainDelayMeterSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly int _channels;
        private readonly int _sampleRate;
        private readonly float[] _delayBuffer;
        private readonly int _delayCapacityFrames;

        // Per-channel direct-form II transposed biquad filter state (3 bands)
        private readonly float[] _lowZ1;
        private readonly float[] _lowZ2;
        private readonly float[] _midZ1;
        private readonly float[] _midZ2;
        private readonly float[] _highZ1;
        private readonly float[] _highZ2;

        private EqBundle _eq = EqBundle.Bypass;
        private int _delayWriteFrame;
        private int _targetDelayFrames;
        private int _clearDelayFlag;

        private float _branchGain = 1.0f;
        private int _branchMuted;
        private float _masterGain = 1.0f;
        private int _masterMuted;
        private float _balance;
        private float _currentGain = 1.0f;

        private float _peakLeft;
        private float _peakRight;

        public WaveFormat WaveFormat => _source.WaveFormat;

        public GainDelayMeterSampleProvider(ISampleProvider source)
        {
            _source = source;
            _channels = Math.Max(1, source.WaveFormat.Channels);
            _sampleRate = Math.Max(8000, source.WaveFormat.SampleRate);
            _delayCapacityFrames = (int)Math.Ceiling(_sampleRate * 0.45) + 1;
            _delayBuffer = new float[_delayCapacityFrames * _channels];

            _lowZ1 = new float[_channels];
            _lowZ2 = new float[_channels];
            _midZ1 = new float[_channels];
            _midZ2 = new float[_channels];
            _highZ1 = new float[_channels];
            _highZ2 = new float[_channels];
        }

        public void SetSettings(
            float volume,
            bool muted,
            int totalDelayMs,
            float bassDb,
            float midDb,
            float trebleDb,
            float balance)
        {
            Volatile.Write(ref _branchGain, Math.Clamp(volume, 0f, 1.5f));
            Volatile.Write(ref _branchMuted, muted ? 1 : 0);
            Volatile.Write(ref _balance, Math.Clamp(balance, -1f, 1f));

            int clampedMs = Math.Clamp(totalDelayMs, 0, 400);
            int frames = (int)Math.Round(clampedMs * _sampleRate / 1000.0);
            Volatile.Write(ref _targetDelayFrames, Math.Clamp(frames, 0, _delayCapacityFrames - 1));

            bool eqActive = MathF.Abs(bassDb) >= 0.05f || MathF.Abs(midDb) >= 0.05f || MathF.Abs(trebleDb) >= 0.05f;
            if (!eqActive)
            {
                Volatile.Write(ref _eq, EqBundle.Bypass);
            }
            else
            {
                var low = BiquadCoeffs.LowShelf(_sampleRate, 100.0, Math.Clamp(bassDb, -12f, 12f));
                var mid = BiquadCoeffs.Peaking(_sampleRate, 1000.0, Math.Clamp(midDb, -12f, 12f), 1.0);
                var high = BiquadCoeffs.HighShelf(_sampleRate, 8000.0, Math.Clamp(trebleDb, -12f, 12f));
                Volatile.Write(ref _eq, new EqBundle(low, mid, high, true));
            }
        }

        public void SetMaster(float masterVolume, bool masterMuted)
        {
            Volatile.Write(ref _masterGain, Math.Clamp(masterVolume, 0f, 1.5f));
            Volatile.Write(ref _masterMuted, masterMuted ? 1 : 0);
        }

        public void RequestClearDelay() => Volatile.Write(ref _clearDelayFlag, 1);

        public (float Left, float Right) ConsumeStereoPeaks()
        {
            float left = Interlocked.Exchange(ref _peakLeft, 0f);
            float right = Interlocked.Exchange(ref _peakRight, 0f);
            return (left, right);
        }

        public int Read(float[] buffer, int offset, int count)
        {
            int samplesRead = _source.Read(buffer, offset, count);
            if (samplesRead <= 0)
            {
                Volatile.Write(ref _peakLeft, 0f);
                Volatile.Write(ref _peakRight, 0f);
                return samplesRead;
            }

            if (Interlocked.Exchange(ref _clearDelayFlag, 0) != 0)
            {
                Array.Clear(_delayBuffer);
                Array.Clear(_lowZ1);
                Array.Clear(_lowZ2);
                Array.Clear(_midZ1);
                Array.Clear(_midZ2);
                Array.Clear(_highZ1);
                Array.Clear(_highZ2);
                _delayWriteFrame = 0;
            }

            bool muted = Volatile.Read(ref _branchMuted) != 0 || Volatile.Read(ref _masterMuted) != 0;
            float goalGain = muted
                ? 0f
                : Volatile.Read(ref _branchGain) * Volatile.Read(ref _masterGain);
            float gain = _currentGain;

            float balance = Volatile.Read(ref _balance);
            float leftScale = balance > 0f ? 1f - balance : 1f;
            float rightScale = balance < 0f ? 1f + balance : 1f;

            EqBundle eq = Volatile.Read(ref _eq);
            bool applyEq = eq.Enabled;

            int totalFrames = samplesRead / _channels;
            int rampSteps = Math.Min(totalFrames, 64);
            float gainStep = rampSteps > 0 ? (goalGain - gain) / rampSteps : 0f;

            int delayFrames = Volatile.Read(ref _targetDelayFrames);
            int writeFrame = _delayWriteFrame;
            int readFrame = writeFrame - delayFrames;
            if (readFrame < 0)
                readFrame += _delayCapacityFrames;
            bool applyDelay = delayFrames > 0;

            float blockPeakL = 0f;
            float blockPeakR = 0f;
            int sampleIdx = offset;

            for (int f = 0; f < totalFrames; f++)
            {
                gain = f < rampSteps ? gain + gainStep : goalGain;

                int writeBase = writeFrame * _channels;
                int readBase = readFrame * _channels;

                for (int ch = 0; ch < _channels; ch++)
                {
                    float raw = buffer[sampleIdx];
                    _delayBuffer[writeBase + ch] = raw;

                    float sample = applyDelay ? _delayBuffer[readBase + ch] : raw;

                    if (applyEq)
                    {
                        sample = ProcessBiquad(sample, eq.Low, _lowZ1, _lowZ2, ch);
                        sample = ProcessBiquad(sample, eq.Mid, _midZ1, _midZ2, ch);
                        sample = ProcessBiquad(sample, eq.High, _highZ1, _highZ2, ch);
                    }

                    float pan = _channels >= 2
                        ? (ch == 0 ? leftScale : ch == 1 ? rightScale : 1f)
                        : 1f;

                    float processed = AudioMath.SoftLimit(sample * gain * pan);
                    buffer[sampleIdx++] = processed;

                    float abs = MathF.Abs(processed);
                    if (_channels == 1)
                    {
                        if (abs > blockPeakL) blockPeakL = abs;
                        if (abs > blockPeakR) blockPeakR = abs;
                    }
                    else if (ch == 0)
                    {
                        if (abs > blockPeakL) blockPeakL = abs;
                    }
                    else if (ch == 1)
                    {
                        if (abs > blockPeakR) blockPeakR = abs;
                    }
                    else
                    {
                        if (abs > blockPeakL) blockPeakL = abs;
                        if (abs > blockPeakR) blockPeakR = abs;
                    }
                }

                writeFrame++;
                if (writeFrame == _delayCapacityFrames)
                    writeFrame = 0;

                readFrame++;
                if (readFrame == _delayCapacityFrames)
                    readFrame = 0;
            }

            _delayWriteFrame = writeFrame;

            while (sampleIdx < offset + samplesRead)
            {
                float processed = AudioMath.SoftLimit(buffer[sampleIdx] * goalGain);
                buffer[sampleIdx++] = processed;
                float abs = MathF.Abs(processed);
                if (abs > blockPeakL) blockPeakL = abs;
                if (abs > blockPeakR) blockPeakR = abs;
            }

            _currentGain = goalGain;

            if (blockPeakL > Volatile.Read(ref _peakLeft))
                Volatile.Write(ref _peakLeft, Math.Min(1f, blockPeakL));
            if (blockPeakR > Volatile.Read(ref _peakRight))
                Volatile.Write(ref _peakRight, Math.Min(1f, blockPeakR));

            return samplesRead;
        }

        private static float ProcessBiquad(float input, BiquadCoeffs c, float[] z1, float[] z2, int ch)
        {
            float output = c.B0 * input + z1[ch];
            z1[ch] = c.B1 * input - c.A1 * output + z2[ch];
            z2[ch] = c.B2 * input - c.A2 * output;
            return output;
        }
    }

    public readonly record struct MeterPollSnapshot(float MasterLeft, float MasterRight);

    private readonly AudioDeviceService _deviceService;
    private readonly Dictionary<string, LoopbackCapturePipeline> _pipelines = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SplitOutputBranch> _branchesByRouteId = new(StringComparer.OrdinalIgnoreCase);
    private SplitOutputBranch[] _branchSnapshot = Array.Empty<SplitOutputBranch>();
    private readonly object _sync = new();

    private int _targetLatencyMs = 20;
    private int _autoAlignEnabled = 1;
    private float _masterVolume = 1.0f;
    private int _masterMuted;
    private int _statusPollCounter;
    private bool _disposed;

    public static bool IsAppMirroringSupported => ProcessLoopbackCapture.IsSupported;

    public event Action<OutputSplitRoute, string>? RouteError;

    public int TargetLatencyMs
    {
        get => Volatile.Read(ref _targetLatencyMs);
        set => Volatile.Write(ref _targetLatencyMs, Math.Clamp(value, 5, 200));
    }

    public bool AutoAlignEnabled
    {
        get => Volatile.Read(ref _autoAlignEnabled) != 0;
        set
        {
            Volatile.Write(ref _autoAlignEnabled, value ? 1 : 0);
            lock (_sync)
            {
                RecalculateAutoAlignLocked();
            }
        }
    }

    public float MasterVolume
    {
        get => Volatile.Read(ref _masterVolume);
        set
        {
            float clamped = Math.Clamp(value, 0f, 1.5f);
            Volatile.Write(ref _masterVolume, clamped);
            PushMasterToSnapshot(clamped, Volatile.Read(ref _masterMuted) != 0);
        }
    }

    public bool MasterMuted
    {
        get => Volatile.Read(ref _masterMuted) != 0;
        set
        {
            Volatile.Write(ref _masterMuted, value ? 1 : 0);
            PushMasterToSnapshot(Volatile.Read(ref _masterVolume), value);
        }
    }

    private void PushMasterToSnapshot(float volume, bool muted)
    {
        SplitOutputBranch[] snap = Volatile.Read(ref _branchSnapshot);
        for (int i = 0; i < snap.Length; i++)
            snap[i].Processor.SetMaster(volume, muted);
    }

    private void RebuildBranchSnapshotLocked()
    {
        Volatile.Write(ref _branchSnapshot, _branchesByRouteId.Values.ToArray());
    }

    public OutputSplitterEngine(AudioDeviceService deviceService)
    {
        _deviceService = deviceService;
        _deviceService.DeviceRemoved += OnDeviceRemoved;
        _deviceService.DeviceStateChanged += OnDeviceStateChanged;
    }

    public bool StartRoute(OutputSplitRoute route, out string? error)
    {
        error = null;
        lock (_sync)
        {
            if (_disposed)
            {
                error = "Output splitter is shutting down.";
                return false;
            }

            if (route.SourceKind == SplitSourceKind.Device)
            {
                if (string.Equals(route.SourceDeviceId, route.TargetDeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    error = $"Cannot mirror '{route.SourceDeviceName}' onto itself (this would cause an infinite echo loop).";
                    route.Status = RouteStatus.Error;
                    route.StatusMessage = error;
                    return false;
                }

                bool hasReverseActive = _branchesByRouteId.Values.Any(b =>
                    b.Route.SourceKind == SplitSourceKind.Device &&
                    string.Equals(b.Route.SourceDeviceId, route.TargetDeviceId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(b.Route.TargetDeviceId, route.SourceDeviceId, StringComparison.OrdinalIgnoreCase));
                if (hasReverseActive)
                {
                    error = $"Circular mirror blocked: '{route.TargetDeviceName}' is already being mirrored back to '{route.SourceDeviceName}'.";
                    route.Status = RouteStatus.Error;
                    route.StatusMessage = error;
                    return false;
                }
            }
            else
            {
                if (!ProcessLoopbackCapture.IsSupported)
                {
                    error = "Mirroring an individual app requires Windows 10 Build 20348+ or Windows 11.";
                    route.Status = RouteStatus.Error;
                    route.StatusMessage = error;
                    return false;
                }

                if (route.SourceProcessId == 0)
                {
                    error = $"'{route.SourceDeviceName}' is not currently running with an active audio session.";
                    route.Status = RouteStatus.Disconnected;
                    route.StatusMessage = error;
                    return false;
                }

                if (!string.IsNullOrWhiteSpace(route.SourceDeviceId) &&
                    string.Equals(route.SourceDeviceId, route.TargetDeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    error = $"'{route.SourceDeviceName}' is already playing on '{route.TargetDeviceName}'. Pick a different extra output to avoid double audio.";
                    route.Status = RouteStatus.Error;
                    route.StatusMessage = error;
                    return false;
                }
            }

            if (_branchesByRouteId.ContainsKey(route.RouteId))
                return true;

            MMDevice? targetDevice = _deviceService.TryGetDeviceById(route.TargetDeviceId);
            if (targetDevice is null)
            {
                error = $"Target output device '{route.TargetDeviceName}' is no longer connected.";
                route.Status = RouteStatus.Disconnected;
                route.StatusMessage = error;
                return false;
            }

            WasapiOut? wasapiOut = null;
            bool branchRegistered = false;
            string sourceKey = route.SourceKey;

            try
            {
                LoopbackCapturePipeline pipeline = GetOrCreatePipelineUnsafe(route, sourceKey);
                int requestedLatency = TargetLatencyMs;

                WaveFormat targetMixFormat;
                double minPeriodMs = 3.0;
                double defaultPeriodMs = 10.0;
                using (AudioClient tempClient = targetDevice.AudioClient)
                {
                    targetMixFormat = tempClient.MixFormat;
                    try
                    {
                        minPeriodMs = Math.Max(1.0, tempClient.MinimumDevicePeriod / 10_000.0);
                        defaultPeriodMs = Math.Max(minPeriodMs, tempClient.DefaultDevicePeriod / 10_000.0);
                    }
                    catch
                    {
                        // Keep safe defaults if a virtual driver does not expose period hints.
                    }
                }

                int effectiveLatency = Math.Max(requestedLatency, (int)Math.Ceiling(minPeriodMs));
                double targetFillMs = Math.Max(8.0, effectiveLatency * 1.15);
                double maxTrimMs = Math.Max(targetFillMs * 3.5, 45.0);

                var buffer = new BufferedWaveProvider(pipeline.CaptureFormat)
                {
                    BufferDuration = TimeSpan.FromMilliseconds(Math.Max(140, effectiveLatency * 5)),
                    DiscardOnBufferOverflow = true,
                    ReadFully = true
                };

                ISampleProvider chain = buffer.ToSampleProvider();
                chain = AdaptChannels(chain, targetMixFormat.Channels);

                var resampler = new DriftCompensatedResampleProvider(
                    chain,
                    buffer,
                    targetMixFormat.SampleRate,
                    targetFillMs,
                    allowLoopbackSilence: true,
                    deadbandMs: 0.5,
                    maxOverflowTrimMs: maxTrimMs);

                var processor = new GainDelayMeterSampleProvider(resampler);
                processor.SetMaster(Volatile.Read(ref _masterVolume), Volatile.Read(ref _masterMuted) != 0);
                processor.SetSettings(
                    route.Volume,
                    route.IsMuted,
                    route.DelayMs,
                    route.BassDb,
                    route.MidDb,
                    route.TrebleDb,
                    route.Balance);

                wasapiOut = CreateWasapiOut(targetDevice, effectiveLatency);
                EventHandler<StoppedEventArgs> stoppedHandler = (_, args) =>
                {
                    if (args.Exception is not null)
                    {
                        Exception ex = args.Exception;
                        Task.Run(() => HandleBranchStoppedWithError(route, ex));
                    }
                };
                wasapiOut.PlaybackStopped += stoppedHandler;

                wasapiOut.Init(new SampleToWaveProvider(processor));

                var branch = new SplitOutputBranch
                {
                    Route = route,
                    PipelineSourceKey = sourceKey,
                    TargetDevice = targetDevice,
                    Buffer = buffer,
                    Resampler = resampler,
                    Processor = processor,
                    Output = wasapiOut,
                    SourceSampleRate = pipeline.CaptureFormat.SampleRate,
                    TargetSampleRate = targetMixFormat.SampleRate,
                    DevicePeriodMs = defaultPeriodMs,
                    EffectiveLatencyMs = effectiveLatency,
                    PlaybackStoppedHandler = stoppedHandler
                };

                buffer.ClearBuffer();

                lock (pipeline.BranchLock)
                {
                    pipeline.Branches.Add(branch);
                }
                _branchesByRouteId[route.RouteId] = branch;
                RebuildBranchSnapshotLocked();
                branchRegistered = true;

                RecalculateAutoAlignLocked();
                wasapiOut.Play();

                route.BufferLatencyMs = effectiveLatency;
                route.Status = RouteStatus.Active;
                route.StatusMessage = FormatLiveStatus(branch);
                return true;
            }
            catch (Exception ex)
            {
                if (!branchRegistered)
                {
                    try { wasapiOut?.Dispose(); } catch { }
                    try { targetDevice.Dispose(); } catch { }
                }

                error = $"Could not mirror '{route.SourceDeviceName}' to '{route.TargetDeviceName}': {ex.Message}";
                route.Status = RouteStatus.Error;
                route.StatusMessage = error;
                CleanupEmptyPipelineUnsafe(sourceKey);
                return false;
            }
        }
    }

    public void StopRoute(OutputSplitRoute route)
    {
        SplitOutputBranch? branchToDispose = null;
        LoopbackCapturePipeline? emptyPipelineToDispose = null;

        lock (_sync)
        {
            if (!_branchesByRouteId.TryGetValue(route.RouteId, out SplitOutputBranch? branch))
            {
                if (route.Status == RouteStatus.Active)
                    route.Status = RouteStatus.Stopped;
                route.PeakLevel = 0f;
                route.PeakLeft = 0f;
                route.PeakRight = 0f;
                return;
            }

            _branchesByRouteId.Remove(route.RouteId);
            RebuildBranchSnapshotLocked();
            branchToDispose = branch;

            if (_pipelines.TryGetValue(branch.PipelineSourceKey, out LoopbackCapturePipeline? pipeline))
            {
                bool isEmpty;
                lock (pipeline.BranchLock)
                {
                    pipeline.Branches.Remove(branch);
                    isEmpty = pipeline.Branches.Count == 0;
                }

                if (isEmpty)
                {
                    _pipelines.Remove(branch.PipelineSourceKey);
                    emptyPipelineToDispose = pipeline;
                }
            }

            RecalculateAutoAlignLocked();
        }

        branchToDispose.Dispose();
        emptyPipelineToDispose?.Dispose();

        route.PeakLevel = 0f;
        route.PeakLeft = 0f;
        route.PeakRight = 0f;
        if (route.Status == RouteStatus.Active)
        {
            route.Status = RouteStatus.Stopped;
            route.StatusMessage = "Stopped";
        }
    }

    public void ResyncAll()
    {
        lock (_sync)
        {
            foreach (LoopbackCapturePipeline pipeline in _pipelines.Values)
            {
                lock (pipeline.BranchLock)
                {
                    for (int i = 0; i < pipeline.Branches.Count; i++)
                    {
                        SplitOutputBranch branch = pipeline.Branches[i];
                        branch.Buffer.ClearBuffer();
                        branch.Resampler.RequestResync();
                        branch.Processor.RequestClearDelay();
                    }
                }
            }
            RecalculateAutoAlignLocked();
        }
    }

    public void StopAll()
    {
        List<SplitOutputBranch> branches;
        List<LoopbackCapturePipeline> pipelines;

        lock (_sync)
        {
            branches = _branchesByRouteId.Values.ToList();
            _branchesByRouteId.Clear();
            Volatile.Write(ref _branchSnapshot, Array.Empty<SplitOutputBranch>());

            pipelines = _pipelines.Values.ToList();
            _pipelines.Clear();
        }

        foreach (SplitOutputBranch branch in branches)
        {
            branch.Route.PeakLevel = 0f;
            branch.Route.PeakLeft = 0f;
            branch.Route.PeakRight = 0f;
            if (branch.Route.Status == RouteStatus.Active)
            {
                branch.Route.Status = RouteStatus.Stopped;
                branch.Route.StatusMessage = "Stopped";
            }
        }

        foreach (LoopbackCapturePipeline pipeline in pipelines)
            pipeline.Dispose();

        foreach (SplitOutputBranch branch in branches)
            branch.Dispose();
    }

    /// <summary>Lock-free atomic DSP parameter push for silky-smooth slider drags.</summary>
    public void UpdateRouteSettings(OutputSplitRoute route)
    {
        SplitOutputBranch[] snap = Volatile.Read(ref _branchSnapshot);
        for (int i = 0; i < snap.Length; i++)
        {
            SplitOutputBranch branch = snap[i];
            if (string.Equals(branch.Route.RouteId, route.RouteId, StringComparison.OrdinalIgnoreCase))
            {
                branch.Processor.SetSettings(
                    route.Volume,
                    route.IsMuted,
                    route.DelayMs + branch.AutoAlignDelayMs,
                    route.BassDb,
                    route.MidDb,
                    route.TrebleDb,
                    route.Balance);
                return;
            }
        }
    }

    /// <summary>
    /// Lock-free meter read called from the ~30 Hz UI timer.
    /// Applies smooth peak decay and returns combined Master stereo peaks.
    /// </summary>
    public MeterPollSnapshot PollPeakMeters()
    {
        bool updateStatusText = (++_statusPollCounter % 15) == 0; // ~2x/sec at ~33 ms tick
        SplitOutputBranch[] snap = Volatile.Read(ref _branchSnapshot);
        float masterL = 0f;
        float masterR = 0f;

        for (int i = 0; i < snap.Length; i++)
        {
            SplitOutputBranch branch = snap[i];
            var (rawL, rawR) = branch.Processor.ConsumeStereoPeaks();

            float smoothL = rawL >= branch.Route.PeakLeft ? rawL : branch.Route.PeakLeft * 0.80f;
            float smoothR = rawR >= branch.Route.PeakRight ? rawR : branch.Route.PeakRight * 0.80f;
            if (smoothL < 0.004f) smoothL = 0f;
            if (smoothR < 0.004f) smoothR = 0f;

            branch.Route.PeakLeft = smoothL;
            branch.Route.PeakRight = smoothR;
            branch.Route.PeakLevel = MathF.Max(smoothL, smoothR);

            if (smoothL > masterL) masterL = smoothL;
            if (smoothR > masterR) masterR = smoothR;

            if (updateStatusText && branch.Route.Status == RouteStatus.Active)
                branch.Route.StatusMessage = FormatLiveStatus(branch);
        }

        return new MeterPollSnapshot(masterL, masterR);
    }

    private void RecalculateAutoAlignLocked()
    {
        bool autoAlign = AutoAlignEnabled;
        foreach (LoopbackCapturePipeline pipeline in _pipelines.Values)
        {
            List<SplitOutputBranch> snapshot;
            lock (pipeline.BranchLock)
            {
                snapshot = new List<SplitOutputBranch>(pipeline.Branches);
            }

            if (snapshot.Count <= 1 || !autoAlign)
            {
                foreach (SplitOutputBranch b in snapshot)
                {
                    b.AutoAlignDelayMs = 0;
                    b.Processor.SetSettings(
                        b.Route.Volume, b.Route.IsMuted, b.Route.DelayMs,
                        b.Route.BassDb, b.Route.MidDb, b.Route.TrebleDb, b.Route.Balance);
                }
                continue;
            }

            double maxLatencyMs = snapshot.Max(b => Math.Max(b.EffectiveLatencyMs, b.DevicePeriodMs));
            foreach (SplitOutputBranch b in snapshot)
            {
                double selfLatencyMs = Math.Max(b.EffectiveLatencyMs, b.DevicePeriodMs);
                int alignMs = (int)Math.Clamp(Math.Round(maxLatencyMs - selfLatencyMs), 0, 100);
                b.AutoAlignDelayMs = alignMs;
                b.Processor.SetSettings(
                    b.Route.Volume, b.Route.IsMuted, b.Route.DelayMs + alignMs,
                    b.Route.BassDb, b.Route.MidDb, b.Route.TrebleDb, b.Route.Balance);
            }
        }
    }

    private static string FormatLiveStatus(SplitOutputBranch branch)
    {
        int ppm = branch.Resampler.CurrentDriftPpm;
        int trims = branch.Resampler.OverflowTrimCount;
        double fillMs = branch.Resampler.CurrentBufferFillMs;
        string modeLabel = branch.Route.SourceKind == SplitSourceKind.App
            ? "App mirror"
            : (branch.Route.IsVirtualHub ? "Hub split" : "Mirroring");
        string fillPart = fillMs > 0.1 ? $" · Fill {fillMs:0.#} ms" : string.Empty;
        string driftPart = Math.Abs(ppm) < 5 ? "0 ppm" : $"{ppm:+0;-0} ppm";
        string autoPart = branch.AutoAlignDelayMs > 0 ? $" · Auto +{branch.AutoAlignDelayMs} ms" : string.Empty;
        string delayPart = branch.Route.DelayMs > 0 ? $" · Delay +{branch.Route.DelayMs} ms" : string.Empty;
        string trimPart = trims > 0 ? $" · {trims} resync(s)" : string.Empty;
        return $"{modeLabel} · {branch.SourceSampleRate / 1000.0:0.#}→{branch.TargetSampleRate / 1000.0:0.#} kHz{fillPart} · Drift {driftPart}{autoPart}{delayPart}{trimPart}";
    }

    private LoopbackCapturePipeline GetOrCreatePipelineUnsafe(OutputSplitRoute route, string sourceKey)
    {
        if (_pipelines.TryGetValue(sourceKey, out LoopbackCapturePipeline? existing))
            return existing;

        ILoopbackSource? source = null;

        try
        {
            if (route.SourceKind == SplitSourceKind.Device)
            {
                MMDevice? captureDevice = _deviceService.TryGetDeviceById(route.SourceDeviceId);
                if (captureDevice is null)
                    throw new InvalidOperationException($"Source output device '{route.SourceDeviceName}' is unavailable.");

                try
                {
                    source = new DeviceLoopbackSource(captureDevice);
                }
                catch
                {
                    try { captureDevice.Dispose(); } catch { }
                    throw;
                }
            }
            else
            {
                source = new AppLoopbackSource(route.SourceProcessId);
            }

            source.Start();

            var pipeline = new LoopbackCapturePipeline
            {
                SourceKey = sourceKey,
                SourceKind = route.SourceKind,
                SourceDeviceId = route.SourceKind == SplitSourceKind.Device ? route.SourceDeviceId : string.Empty,
                Source = source,
                CaptureFormat = source.WaveFormat
            };

            Action<byte[], int> dataHandler = (buffer, bytesRecorded) =>
            {
                if (pipeline.Stopping || bytesRecorded <= 0)
                    return;

                lock (pipeline.BranchLock)
                {
                    for (int i = 0; i < pipeline.Branches.Count; i++)
                        pipeline.Branches[i].Buffer.AddSamples(buffer, 0, bytesRecorded);
                }
            };

            Action<Exception> errorHandler = ex =>
            {
                if (pipeline.Stopping)
                    return;

                Task.Run(() => HandleSourcePipelineError(sourceKey, ex));
            };

            pipeline.DataHandler = dataHandler;
            pipeline.ErrorHandler = errorHandler;
            source.DataAvailable += dataHandler;
            source.CaptureError += errorHandler;

            _pipelines[sourceKey] = pipeline;
            return pipeline;
        }
        catch
        {
            try { source?.Dispose(); } catch { }
            throw;
        }
    }

    private static WasapiOut CreateWasapiOut(MMDevice targetDevice, int latencyMs)
    {
        try
        {
            return new WasapiOut(targetDevice, AudioClientShareMode.Shared, useEventSync: true, latency: latencyMs);
        }
        catch
        {
            return new WasapiOut(targetDevice, AudioClientShareMode.Shared, useEventSync: false, latency: Math.Max(60, latencyMs));
        }
    }

    private static ISampleProvider AdaptChannels(ISampleProvider source, int targetChannels)
    {
        int srcChannels = source.WaveFormat.Channels;
        if (srcChannels == targetChannels)
            return source;

        if (srcChannels == 1 && targetChannels == 2)
            return new MonoToStereoSampleProvider(source);

        if (srcChannels == 2 && targetChannels == 1)
            return new StereoToMonoSampleProvider(source);

        var mux = new MultiplexingSampleProvider(new[] { source }, targetChannels);
        for (int ch = 0; ch < targetChannels; ch++)
            mux.ConnectInputToOutput(ch % srcChannels, ch);
        return mux;
    }

    private void CleanupEmptyPipelineUnsafe(string sourceKey)
    {
        if (!_pipelines.TryGetValue(sourceKey, out LoopbackCapturePipeline? pipeline))
            return;

        bool isEmpty;
        lock (pipeline.BranchLock)
        {
            isEmpty = pipeline.Branches.Count == 0;
        }

        if (isEmpty)
        {
            _pipelines.Remove(sourceKey);
            pipeline.Dispose();
        }
    }

    private void HandleBranchStoppedWithError(OutputSplitRoute route, Exception ex)
    {
        StopRoute(route);
        route.Status = RouteStatus.Disconnected;
        route.StatusMessage = $"Target output stopped: {ex.Message}";
        RouteError?.Invoke(route, route.StatusMessage);
    }

    private void HandleSourcePipelineError(string sourceKey, Exception ex)
    {
        List<OutputSplitRoute> affected = new();
        LoopbackCapturePipeline? pipelineToDispose = null;

        lock (_sync)
        {
            if (_pipelines.TryGetValue(sourceKey, out LoopbackCapturePipeline? pipeline))
            {
                lock (pipeline.BranchLock)
                {
                    foreach (SplitOutputBranch branch in pipeline.Branches)
                    {
                        affected.Add(branch.Route);
                        _branchesByRouteId.Remove(branch.Route.RouteId);
                    }
                }
                _pipelines.Remove(sourceKey);
                RebuildBranchSnapshotLocked();
                pipelineToDispose = pipeline;
            }
        }

        pipelineToDispose?.Dispose();

        foreach (OutputSplitRoute route in affected)
        {
            route.PeakLevel = 0f;
            route.PeakLeft = 0f;
            route.PeakRight = 0f;
            route.Status = RouteStatus.Disconnected;
            route.StatusMessage = route.SourceKind == SplitSourceKind.App
                ? $"App capture stopped: {ex.Message}"
                : $"Source output lost: {ex.Message}";
            RouteError?.Invoke(route, route.StatusMessage);
        }
    }

    private void OnDeviceRemoved(string deviceId)
    {
        Task.Run(() => HandleDeviceLost(deviceId, "Device was disconnected."));
    }

    private void OnDeviceStateChanged(string deviceId, DeviceState newState)
    {
        if (newState != DeviceState.Active)
            Task.Run(() => HandleDeviceLost(deviceId, $"Device state changed to {newState}."));
    }

    private void HandleDeviceLost(string deviceId, string reason)
    {
        List<OutputSplitRoute> affected = new();
        List<SplitOutputBranch> branchesToDispose = new();
        List<LoopbackCapturePipeline> pipelinesToDispose = new();

        lock (_sync)
        {
            foreach (LoopbackCapturePipeline pipeline in _pipelines.Values.ToList())
            {
                if (pipeline.SourceKind != SplitSourceKind.Device ||
                    !string.Equals(pipeline.SourceDeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                lock (pipeline.BranchLock)
                {
                    foreach (SplitOutputBranch branch in pipeline.Branches)
                    {
                        affected.Add(branch.Route);
                        _branchesByRouteId.Remove(branch.Route.RouteId);
                    }
                }
                _pipelines.Remove(pipeline.SourceKey);
                pipelinesToDispose.Add(pipeline);
            }

            foreach (SplitOutputBranch branch in _branchesByRouteId.Values.ToList())
            {
                if (!string.Equals(branch.Route.TargetDeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                    continue;

                affected.Add(branch.Route);
                _branchesByRouteId.Remove(branch.Route.RouteId);
                branchesToDispose.Add(branch);

                if (_pipelines.TryGetValue(branch.PipelineSourceKey, out LoopbackCapturePipeline? owner))
                {
                    bool empty;
                    lock (owner.BranchLock)
                    {
                        owner.Branches.Remove(branch);
                        empty = owner.Branches.Count == 0;
                    }
                    if (empty)
                    {
                        _pipelines.Remove(branch.PipelineSourceKey);
                        pipelinesToDispose.Add(owner);
                    }
                }
            }

            RebuildBranchSnapshotLocked();
        }

        foreach (SplitOutputBranch branch in branchesToDispose)
            branch.Dispose();

        foreach (LoopbackCapturePipeline pipeline in pipelinesToDispose)
            pipeline.Dispose();

        foreach (OutputSplitRoute route in affected)
        {
            route.PeakLevel = 0f;
            route.PeakLeft = 0f;
            route.PeakRight = 0f;
            route.Status = RouteStatus.Disconnected;
            route.StatusMessage = reason;
            RouteError?.Invoke(route, $"Output split to '{route.TargetDeviceName}' stopped: {reason}");
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
        }

        _deviceService.DeviceRemoved -= OnDeviceRemoved;
        _deviceService.DeviceStateChanged -= OnDeviceStateChanged;
        StopAll();
    }
}

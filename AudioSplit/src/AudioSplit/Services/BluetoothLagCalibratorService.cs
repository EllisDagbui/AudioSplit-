using System.Diagnostics;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using AudioSplit.Models;

namespace AudioSplit.Services;

public enum CalibrationConfidence
{
    None,
    Good,
    Fair,
    Low
}

public sealed record ChirpMeasurementResult(
    bool Success,
    int MeasuredDelayMs,
    double ReferencePeakSnr,
    double TargetPeakSnr,
    CalibrationConfidence Confidence,
    string Summary);

/// <summary>
/// Dual-mode Bluetooth latency calibrator:
/// 1. Beat Sync Metronome: plays synchronized crisp clicks to both a Reference output (wired)
///    and Target output (Bluetooth) with a live adjustable offset on the Reference branch so
///    the user can hear and lock both hits into one unified click.
/// 2. Auto Chirp Measure: plays a Hann-windowed 1-4 kHz acoustic chirp sequentially to Reference
///    then Target while capturing on a microphone, using normalized cross-correlation to compute
///    the exact relative wireless delay in milliseconds.
/// </summary>
public sealed class BluetoothLagCalibratorService : IDisposable
{
    private const int BeatIntervalMs = 800;

    private readonly AudioDeviceService _deviceService;
    private readonly object _sync = new();
    private CancellationTokenSource? _beatCts;
    private Task? _beatTask;
    private int _previewOffsetMs;
    private long _lastBeatStopwatchTicks;
    private int _beatRunning;
    private int _disposed;

    public bool IsBeatRunning => Volatile.Read(ref _beatRunning) != 0;

    public int PreviewOffsetMs
    {
        get => Volatile.Read(ref _previewOffsetMs);
        set => Volatile.Write(ref _previewOffsetMs, Math.Clamp(value, 0, 400));
    }

    public event Action? BeatPulsed;

    public BluetoothLagCalibratorService(AudioDeviceService deviceService)
    {
        _deviceService = deviceService;
    }

    public void StartBeatSync(string referenceDeviceId, string targetDeviceId, int initialOffsetMs, out string? error)
    {
        error = null;
        StopBeatSync();

        MMDevice? refDev = _deviceService.TryGetDeviceById(referenceDeviceId);
        MMDevice? tgtDev = _deviceService.TryGetDeviceById(targetDeviceId);
        if (refDev is null || tgtDev is null)
        {
            refDev?.Dispose();
            tgtDev?.Dispose();
            error = "Selected reference or target output device is unavailable.";
            return;
        }

        PreviewOffsetMs = initialOffsetMs;
        var cts = new CancellationTokenSource();
        lock (_sync)
        {
            if (_disposed != 0)
            {
                refDev.Dispose();
                tgtDev.Dispose();
                cts.Dispose();
                return;
            }
            _beatCts = cts;
            Volatile.Write(ref _beatRunning, 1);
            _beatTask = Task.Run(() => RunBeatLoop(refDev, tgtDev, cts.Token), cts.Token);
        }
    }

    public void StopBeatSync()
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (_sync)
        {
            cts = _beatCts;
            task = _beatTask;
            _beatCts = null;
            _beatTask = null;
            Volatile.Write(ref _beatRunning, 0);
        }

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            try { task?.Wait(1200); } catch { }
            cts.Dispose();
        }
    }

    public int? GetMsSinceLastBeat()
    {
        long ticks = Interlocked.Read(ref _lastBeatStopwatchTicks);
        if (ticks == 0 || !IsBeatRunning) return null;
        double elapsedMs = (Stopwatch.GetTimestamp() - ticks) * 1000.0 / Stopwatch.Frequency;
        if (elapsedMs < 0 || elapsedMs > BeatIntervalMs * 1.5) return null;
        return (int)Math.Round(elapsedMs);
    }

    private void RunBeatLoop(MMDevice refDev, MMDevice tgtDev, CancellationToken token)
    {
        WasapiOut? refOut = null;
        WasapiOut? tgtOut = null;
        try
        {
            WaveFormat refFmt = ReadMixFormatOrDefault(refDev);
            WaveFormat tgtFmt = ReadMixFormatOrDefault(tgtDev);

            var refGen = new ScheduledClickProvider(refFmt.SampleRate, refFmt.Channels, freqHz: 1180.0);
            var tgtGen = new ScheduledClickProvider(tgtFmt.SampleRate, tgtFmt.Channels, freqHz: 1620.0);

            refOut = CreateSharedOutput(refDev, refGen, latencyMs: 30);
            tgtOut = CreateSharedOutput(tgtDev, tgtGen, latencyMs: 50);

            refOut.Play();
            tgtOut.Play();

            var sw = Stopwatch.StartNew();
            long nextBeatMs = 150;

            while (!token.IsCancellationRequested)
            {
                long nowMs = sw.ElapsedMilliseconds;
                if (nowMs >= nextBeatMs)
                {
                    int offsetMs = Volatile.Read(ref _previewOffsetMs);
                    Interlocked.Exchange(ref _lastBeatStopwatchTicks, Stopwatch.GetTimestamp());

                    // Fire Target (Bluetooth) immediately; delay Reference (Wired) by offsetMs so clicks converge!
                    tgtGen.TriggerClick(delayMs: 0);
                    refGen.TriggerClick(delayMs: offsetMs);
                    BeatPulsed?.Invoke();

                    nextBeatMs += BeatIntervalMs;
                }

                if (token.WaitHandle.WaitOne(5))
                    break;
            }
        }
        catch
        {
            // Device removed or stopped mid-preview — clean up below.
        }
        finally
        {
            Volatile.Write(ref _beatRunning, 0);
            try { refOut?.Stop(); } catch { }
            try { tgtOut?.Stop(); } catch { }
            try { refOut?.Dispose(); } catch { }
            try { tgtOut?.Dispose(); } catch { }
            try { refDev.Dispose(); } catch { }
            try { tgtDev.Dispose(); } catch { }
        }
    }

    public async Task<ChirpMeasurementResult> MeasureChirpDeltaAsync(
        string referenceDeviceId,
        string targetDeviceId,
        string micDeviceId,
        CancellationToken cancellationToken)
    {
        StopBeatSync();

        return await Task.Run(() => RunChirpMeasurement(referenceDeviceId, targetDeviceId, micDeviceId, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
    }

    private ChirpMeasurementResult RunChirpMeasurement(
        string referenceDeviceId,
        string targetDeviceId,
        string micDeviceId,
        CancellationToken token)
    {
        MMDevice? refDev = _deviceService.TryGetDeviceById(referenceDeviceId);
        MMDevice? tgtDev = _deviceService.TryGetDeviceById(targetDeviceId);
        MMDevice? micDev = _deviceService.TryGetDeviceById(micDeviceId);

        if (refDev is null || tgtDev is null || micDev is null)
        {
            refDev?.Dispose();
            tgtDev?.Dispose();
            micDev?.Dispose();
            return new ChirpMeasurementResult(
                false, 0, 0, 0, CalibrationConfidence.None,
                "Please select an active Reference output, Target output, and Microphone.");
        }

        WasapiCapture? capture = null;
        WasapiOut? refOut = null;
        WasapiOut? tgtOut = null;

        try
        {
            try
            {
                capture = new WasapiCapture(micDev, useEventSync: true, audioBufferMillisecondsLength: 20);
            }
            catch
            {
                capture = new WasapiCapture(micDev, useEventSync: false, audioBufferMillisecondsLength: 20);
            }

            WaveFormat micFmt = capture.WaveFormat;
            int micRate = micFmt.SampleRate;
            int micChannels = micFmt.Channels;

            // Pre-allocate ~3.2 seconds of mono recording buffer (plenty for lead-in + ref + gap + target + BT lag).
            int maxSamples = (int)(micRate * 3.2);
            var recorded = new float[maxSamples];
            int writePos = 0;

            capture.DataAvailable += (_, e) =>
            {
                if (e.BytesRecorded <= 0) return;
                int bytesPerSample = micFmt.BitsPerSample / 8;
                int frameBytes = Math.Max(1, bytesPerSample * micChannels);
                int frames = e.BytesRecorded / frameBytes;

                for (int f = 0; f < frames; f++)
                {
                    int idx = Volatile.Read(ref writePos);
                    if (idx >= maxSamples) break;

                    float sample = 0f;
                    int frameOffset = f * frameBytes;
                    if (micFmt.Encoding == WaveFormatEncoding.IeeeFloat && bytesPerSample == 4)
                    {
                        for (int ch = 0; ch < micChannels; ch++)
                            sample += BitConverter.ToSingle(e.Buffer, frameOffset + ch * 4);
                        sample /= micChannels;
                    }
                    else if (bytesPerSample == 2)
                    {
                        for (int ch = 0; ch < micChannels; ch++)
                            sample += BitConverter.ToInt16(e.Buffer, frameOffset + ch * 2) / 32768f;
                        sample /= micChannels;
                    }

                    recorded[idx] = sample;
                    Volatile.Write(ref writePos, idx + 1);
                }
            };

            WaveFormat refFmt = ReadMixFormatOrDefault(refDev);
            WaveFormat tgtFmt = ReadMixFormatOrDefault(tgtDev);

            float[] refChirp = BuildChirpTemplate(refFmt.SampleRate, durationMs: 28.0, f0: 1000.0, f1: 3800.0);
            float[] tgtChirp = BuildChirpTemplate(tgtFmt.SampleRate, durationMs: 28.0, f0: 1000.0, f1: 3800.0);
            float[] micTemplate = BuildChirpTemplate(micRate, durationMs: 28.0, f0: 1000.0, f1: 3800.0);

            var refProvider = new OneShotBufferProvider(refChirp, refFmt.SampleRate, refFmt.Channels);
            var tgtProvider = new OneShotBufferProvider(tgtChirp, tgtFmt.SampleRate, tgtFmt.Channels);

            refOut = CreateSharedOutput(refDev, refProvider, latencyMs: 30);
            tgtOut = CreateSharedOutput(tgtDev, tgtProvider, latencyMs: 50);

            refOut.Play();
            tgtOut.Play();
            capture.StartRecording();

            // Let capture settle briefly
            if (token.WaitHandle.WaitOne(260))
                return CancelledResult();

            // 1. Trigger Reference chirp and note sample position
            int refTriggerSample = Volatile.Read(ref writePos);
            refProvider.Trigger();

            // Wait for Reference chirp + room decay + safe separation gap (650 ms)
            if (token.WaitHandle.WaitOne(650))
                return CancelledResult();

            // 2. Trigger Target (Bluetooth) chirp and note sample position
            int tgtTriggerSample = Volatile.Read(ref writePos);
            tgtProvider.Trigger();

            // Wait long enough to catch even 450 ms Bluetooth lag + reverb
            if (token.WaitHandle.WaitOne(900))
                return CancelledResult();

            capture.StopRecording();
            int totalCaptured = Math.Min(Volatile.Read(ref writePos), maxSamples);

            // Search windows relative to trigger points
            int refStart = Math.Max(0, refTriggerSample - (int)(micRate * 0.02));
            int refEnd = Math.Min(totalCaptured, refTriggerSample + (int)(micRate * 0.45));

            int tgtStart = Math.Max(refEnd, tgtTriggerSample - (int)(micRate * 0.02));
            int tgtEnd = Math.Min(totalCaptured, tgtTriggerSample + (int)(micRate * 0.65));

            var (refPeakSample, refSnr) = FindChirpPeak(recorded, refStart, refEnd, micTemplate);
            var (tgtPeakSample, tgtSnr) = FindChirpPeak(recorded, tgtStart, tgtEnd, micTemplate);

            if (refPeakSample < 0 || tgtPeakSample < 0)
            {
                return new ChirpMeasurementResult(
                    false, 0, refSnr, tgtSnr, CalibrationConfidence.Low,
                    "Could not hear both chirps clearly. Raise speaker/headset volume, move the mic closer, or use Tap-on-Beat sync.");
            }

            double refDelayMs = (refPeakSample - refTriggerSample) * 1000.0 / micRate;
            double tgtDelayMs = (tgtPeakSample - tgtTriggerSample) * 1000.0 / micRate;
            int deltaMs = (int)Math.Clamp(Math.Round(tgtDelayMs - refDelayMs), 0, 400);

            double minSnr = Math.Min(refSnr, tgtSnr);
            CalibrationConfidence conf = minSnr >= 7.0
                ? CalibrationConfidence.Good
                : (minSnr >= 4.0 ? CalibrationConfidence.Fair : CalibrationConfidence.Low);

            string summary = conf switch
            {
                CalibrationConfidence.Good =>
                    $"Measured {deltaMs} ms wireless lag (high confidence · Ref {refSnr:0.0}x / Target {tgtSnr:0.0}x SNR).",
                CalibrationConfidence.Fair =>
                    $"Measured ~{deltaMs} ms wireless lag (fair confidence — verify with Tap-on-Beat if echo remains).",
                _ =>
                    $"Weak signal (~{deltaMs} ms estimate). Move the mic closer, raise volume, or switch to Tap-on-Beat."
            };

            return new ChirpMeasurementResult(true, deltaMs, refSnr, tgtSnr, conf, summary);
        }
        catch (Exception ex)
        {
            return new ChirpMeasurementResult(
                false, 0, 0, 0, CalibrationConfidence.Low,
                $"Calibration failed: {ex.Message}");
        }
        finally
        {
            try { capture?.StopRecording(); } catch { }
            try { refOut?.Stop(); } catch { }
            try { tgtOut?.Stop(); } catch { }
            try { capture?.Dispose(); } catch { }
            try { refOut?.Dispose(); } catch { }
            try { tgtOut?.Dispose(); } catch { }
            try { refDev.Dispose(); } catch { }
            try { tgtDev.Dispose(); } catch { }
            try { micDev.Dispose(); } catch { }
        }
    }

    private static ChirpMeasurementResult CancelledResult() =>
        new(false, 0, 0, 0, CalibrationConfidence.None, "Measurement cancelled.");

    private static WaveFormat ReadMixFormatOrDefault(MMDevice device)
    {
        try
        {
            using AudioClient client = device.AudioClient;
            return client.MixFormat;
        }
        catch
        {
            return WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        }
    }

    private static WasapiOut CreateSharedOutput(MMDevice device, ISampleProvider provider, int latencyMs)
    {
        try
        {
            var outDev = new WasapiOut(device, AudioClientShareMode.Shared, useEventSync: true, latencyMs);
            outDev.Init(new SampleToWaveProvider(provider));
            return outDev;
        }
        catch
        {
            var outDev = new WasapiOut(device, AudioClientShareMode.Shared, useEventSync: false, Math.Max(50, latencyMs));
            outDev.Init(new SampleToWaveProvider(provider));
            return outDev;
        }
    }

    private static float[] BuildChirpTemplate(int sampleRate, double durationMs, double f0, double f1)
    {
        int len = Math.Max(64, (int)Math.Round(sampleRate * durationMs / 1000.0));
        var data = new float[len];
        double durSec = len / (double)sampleRate;
        double k = (f1 - f0) / durSec;

        for (int i = 0; i < len; i++)
        {
            double t = i / (double)sampleRate;
            double phase = 2.0 * Math.PI * (f0 * t + 0.5 * k * t * t);
            double hann = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (len - 1)));
            data[i] = (float)(Math.Sin(phase) * hann * 0.55);
        }

        return data;
    }

    private static (int PeakIndex, double Snr) FindChirpPeak(float[] signal, int start, int end, float[] template)
    {
        int tLen = template.Length;
        int limit = end - tLen;
        if (limit <= start)
            return (-1, 0.0);

        double templateEnergy = 0.0;
        for (int i = 0; i < tLen; i++)
            templateEnergy += template[i] * template[i];
        if (templateEnergy < 1e-6)
            return (-1, 0.0);

        double bestScore = 0.0;
        int bestIdx = -1;
        double sumAbs = 0.0;
        int stepCount = 0;

        // Coarse step of 4 samples (~0.08 ms at 48 kHz) then refine ±4 samples for speed & sub-ms precision.
        const int coarseStep = 4;
        for (int i = start; i <= limit; i += coarseStep)
        {
            double dot = 0.0;
            for (int j = 0; j < tLen; j++)
                dot += signal[i + j] * template[j];
            double mag = Math.Abs(dot);
            sumAbs += mag;
            stepCount++;
            if (mag > bestScore)
            {
                bestScore = mag;
                bestIdx = i;
            }
        }

        if (bestIdx < 0 || stepCount == 0)
            return (-1, 0.0);

        int refineStart = Math.Max(start, bestIdx - coarseStep);
        int refineEnd = Math.Min(limit, bestIdx + coarseStep);
        for (int i = refineStart; i <= refineEnd; i++)
        {
            double dot = 0.0;
            for (int j = 0; j < tLen; j++)
                dot += signal[i + j] * template[j];
            double mag = Math.Abs(dot);
            if (mag > bestScore)
            {
                bestScore = mag;
                bestIdx = i;
            }
        }

        double avgMag = Math.Max(1e-9, sumAbs / stepCount);
        double snr = bestScore / avgMag;
        return (bestIdx, snr);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        StopBeatSync();
    }

    private sealed class ScheduledClickProvider : ISampleProvider
    {
        private readonly float[] _clickMono;
        private readonly int _sampleRate;
        private readonly int _channels;
        private int _pendingCountdown = -1;
        private int _playPos = -1;

        public WaveFormat WaveFormat { get; }

        public ScheduledClickProvider(int sampleRate, int channels, double freqHz)
        {
            _sampleRate = Math.Max(8000, sampleRate);
            _channels = Math.Max(1, channels);
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(_sampleRate, _channels);

            // Crisp 12 ms woodblock-like sine ping with exponential decay
            int len = Math.Max(48, (int)(_sampleRate * 0.012));
            _clickMono = new float[len];
            for (int i = 0; i < len; i++)
            {
                double t = i / (double)_sampleRate;
                double env = Math.Exp(-i / (len * 0.28));
                _clickMono[i] = (float)(Math.Sin(2.0 * Math.PI * freqHz * t) * env * 0.65);
            }
        }

        public void TriggerClick(int delayMs)
        {
            int frames = Math.Max(0, (int)Math.Round(delayMs * _sampleRate / 1000.0));
            Volatile.Write(ref _pendingCountdown, frames);
        }

        public int Read(float[] buffer, int offset, int count)
        {
            int frames = count / _channels;
            int outIdx = offset;

            for (int f = 0; f < frames; f++)
            {
                int countdown = Volatile.Read(ref _pendingCountdown);
                if (countdown == 0)
                {
                    Volatile.Write(ref _pendingCountdown, -1);
                    Volatile.Write(ref _playPos, 0);
                }
                else if (countdown > 0)
                {
                    Volatile.Write(ref _pendingCountdown, countdown - 1);
                }

                float s = 0f;
                int pos = Volatile.Read(ref _playPos);
                if (pos >= 0)
                {
                    if (pos < _clickMono.Length)
                    {
                        s = _clickMono[pos];
                        Volatile.Write(ref _playPos, pos + 1);
                    }
                    else
                    {
                        Volatile.Write(ref _playPos, -1);
                    }
                }

                for (int ch = 0; ch < _channels; ch++)
                    buffer[outIdx++] = s;
            }

            return frames * _channels;
        }
    }

    private sealed class OneShotBufferProvider : ISampleProvider
    {
        private readonly float[] _samples;
        private readonly int _channels;
        private int _playPos = -1;

        public WaveFormat WaveFormat { get; }

        public OneShotBufferProvider(float[] monoSamples, int sampleRate, int channels)
        {
            _samples = monoSamples;
            _channels = Math.Max(1, channels);
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, _channels);
        }

        public void Trigger() => Volatile.Write(ref _playPos, 0);

        public int Read(float[] buffer, int offset, int count)
        {
            int frames = count / _channels;
            int outIdx = offset;

            for (int f = 0; f < frames; f++)
            {
                float s = 0f;
                int pos = Volatile.Read(ref _playPos);
                if (pos >= 0)
                {
                    if (pos < _samples.Length)
                    {
                        s = _samples[pos];
                        Volatile.Write(ref _playPos, pos + 1);
                    }
                    else
                    {
                        Volatile.Write(ref _playPos, -1);
                    }
                }

                for (int ch = 0; ch < _channels; ch++)
                    buffer[outIdx++] = s;
            }

            return frames * _channels;
        }
    }
}

using System.Threading;
using NAudio.Wave;

namespace AudioSplit.Services;

/// <summary>
/// Adaptive Asynchronous Sample Rate Converter (ASRC) that simultaneously:
/// 1. Converts between differing endpoint sample rates (e.g. 44.1 kHz mic -> 48 kHz output).
/// 2. Continuously compensates for hardware crystal clock drift between independent input
///    and output audio devices using a PI feedback loop on the branch buffer fill level.
///
/// Uses 4-point Hermite cubic interpolation over a small interleaved float ring buffer with
/// zero heap allocations inside Read().
/// </summary>
public sealed class DriftCompensatedResampleProvider : ISampleProvider
{
    // Max correction ±0.5% (±5000 ppm ≈ ±8.6 cents max — typical hardware drift is ±20–100 ppm).
    private const double MaxCorrectionRatio = 0.005;
    private const int HistoryCapacityFrames = 4096;

    private readonly ISampleProvider _source;
    private readonly BufferedWaveProvider _queue;
    private readonly int _channels;
    private readonly int _inputSampleRate;
    private readonly int _outputSampleRate;
    private readonly double _nominalRatio;
    private readonly double _targetFillMs;
    private readonly double _deadbandMs;
    private readonly double _overflowTrimMs;
    private readonly bool _allowLoopbackSilence;
    private readonly WaveFormat _outputFormat;

    // Interleaved float ring of recently pulled input frames for 4-point Hermite interpolation.
    private readonly float[] _history;
    private int _histStartFrame;
    private int _histFrameCount;
    private double _readPhase; // Fractional frame index relative to _histStartFrame

    // Reusable scratch array for pulling source frames without GC allocations on the audio thread.
    private float[] _pullScratch = new float[2048];

    // PI controller state for smooth drift tracking.
    private double _smoothedFillMs;
    private double _integralErrorMs;
    private double _silenceMs;
    private bool _prerollActive = true;
    private int _resyncRequested;
    private int _driftPpm;
    private int _trimCount;
    private int _fillTenthsMs;

    public WaveFormat WaveFormat => _outputFormat;
    public int CurrentDriftPpm => Volatile.Read(ref _driftPpm);
    public int OverflowTrimCount => Volatile.Read(ref _trimCount);
    public double CurrentBufferFillMs => Volatile.Read(ref _fillTenthsMs) / 10.0;
    public double TargetFillMs => _targetFillMs;

    public void RequestResync() => Volatile.Write(ref _resyncRequested, 1);

    public DriftCompensatedResampleProvider(
        ISampleProvider source,
        BufferedWaveProvider queue,
        int outputSampleRate,
        double targetFillMs,
        bool allowLoopbackSilence = false,
        double deadbandMs = 0.6,
        double maxOverflowTrimMs = 0.0)
    {
        if (source.WaveFormat.Encoding != WaveFormatEncoding.IeeeFloat)
            throw new ArgumentException("Source must provide 32-bit IEEE float samples.", nameof(source));

        _source = source;
        _queue = queue;
        _channels = source.WaveFormat.Channels;
        _inputSampleRate = source.WaveFormat.SampleRate;
        _outputSampleRate = outputSampleRate;
        _nominalRatio = (double)_inputSampleRate / _outputSampleRate;
        _targetFillMs = Math.Max(8.0, targetFillMs);
        _deadbandMs = Math.Clamp(deadbandMs, 0.25, 3.0);
        _overflowTrimMs = maxOverflowTrimMs > 0.0
            ? Math.Max(_targetFillMs * 2.5, maxOverflowTrimMs)
            : Math.Max(_targetFillMs * 3.5, 45.0);
        _allowLoopbackSilence = allowLoopbackSilence;
        _outputFormat = WaveFormat.CreateIeeeFloatWaveFormat(outputSampleRate, _channels);
        _history = new float[HistoryCapacityFrames * _channels];
        _smoothedFillMs = _targetFillMs;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int outFrames = count / _channels;
        if (outFrames <= 0)
            return 0;

        if (Interlocked.Exchange(ref _resyncRequested, 0) != 0)
        {
            _queue.ClearBuffer();
            ResetHistory();
            _silenceMs = 0.0;
            _prerollActive = true;
            Volatile.Write(ref _fillTenthsMs, 0);
            Array.Clear(buffer, offset, outFrames * _channels);
            return outFrames * _channels;
        }

        double bufferedMs = _queue.BufferedDuration.TotalMilliseconds;
        double blockMs = (outFrames * 1000.0) / _outputSampleRate;

        // Wait until the queue reaches ~80% of target fill on startup (or after resync/silence)
        // so the branch starts aligned right at the target fill without aggressive drift spikes.
        if (_prerollActive)
        {
            Volatile.Write(ref _fillTenthsMs, (int)Math.Round(bufferedMs * 10.0));
            if (bufferedMs < _targetFillMs * 0.8)
            {
                Array.Clear(buffer, offset, outFrames * _channels);
                return outFrames * _channels;
            }
            _prerollActive = false;
            _silenceMs = 0.0;
            _smoothedFillMs = bufferedMs;
            _integralErrorMs = 0.0;
        }

        // Windows WASAPI loopback stops delivering packets when the source endpoint is silent.
        // Freeze the PI drift loop during silence and re-preroll cleanly when playback resumes.
        if (_allowLoopbackSilence && bufferedMs < 0.75)
        {
            _silenceMs += blockMs;
            _integralErrorMs *= 0.98;
            Volatile.Write(ref _driftPpm, 0);
            Volatile.Write(ref _fillTenthsMs, 0);
            if (_silenceMs > 100.0)
            {
                ResetHistory();
                _prerollActive = true;
            }
            Array.Clear(buffer, offset, outFrames * _channels);
            return outFrames * _channels;
        }
        _silenceMs = 0.0;

        // Tight drift safety valve: if a Windows stall or wake pushes one branch far behind
        // its sibling outputs, snap it right back into alignment instead of echoing.
        if (bufferedMs > _overflowTrimMs)
        {
            _queue.ClearBuffer();
            ResetHistory();
            _prerollActive = true;
            Interlocked.Increment(ref _trimCount);
            Volatile.Write(ref _fillTenthsMs, 0);
            Array.Clear(buffer, offset, outFrames * _channels);
            return outFrames * _channels;
        }

        // Smooth instantaneous fill level to reject normal OS timer/callback jitter while staying responsive.
        double alpha = Math.Clamp(blockMs / 95.0, 0.03, 0.22);
        _smoothedFillMs += alpha * (bufferedMs - _smoothedFillMs);
        Volatile.Write(ref _fillTenthsMs, (int)Math.Round(_smoothedFillMs * 10.0));

        double errorMs = _smoothedFillMs - _targetFillMs;
        double absError = Math.Abs(errorMs);

        double correction;
        if (absError <= _deadbandMs)
        {
            // Inside tight deadband: hold steady crystal-matched ratio with gentle integral bleed.
            _integralErrorMs *= 0.996;
            correction = _integralErrorMs * 0.000006;
        }
        else
        {
            double signedError = errorMs > 0 ? errorMs - _deadbandMs : errorMs + _deadbandMs;
            _integralErrorMs = Math.Clamp(_integralErrorMs + signedError * (blockMs / 1000.0), -180.0, 180.0);

            // Responsive yet transparent phase-locking loop:
            // +1 ms excess fill -> ~+75 ppm (~0.13 cents, inaudible) smoothly pulling siblings together.
            correction = (signedError * 0.000075) + (_integralErrorMs * 0.000010);
        }

        correction = Math.Clamp(correction, -MaxCorrectionRatio, MaxCorrectionRatio);
        double step = _nominalRatio * (1.0 + correction);
        Volatile.Write(ref _driftPpm, (int)Math.Round(correction * 1_000_000.0));

        // Pull enough input frames into the history ring to satisfy all output frames + 4-pt tap headroom.
        int neededInputFrames = (int)Math.Ceiling(_readPhase + (outFrames * step)) + 4;
        EnsureFramesAvailable(neededInputFrames);

        int outIdx = offset;
        for (int f = 0; f < outFrames; f++)
        {
            int baseFrame = (int)Math.Floor(_readPhase);
            double frac = _readPhase - baseFrame;

            if (baseFrame + 2 >= _histFrameCount)
            {
                // Extreme underrun safety: output zeros without crashing, keep remaining intact.
                for (int ch = 0; ch < _channels; ch++)
                    buffer[outIdx++] = 0f;
            }
            else
            {
                int i0 = RingFrameIndex(Math.Max(0, baseFrame - 1));
                int i1 = RingFrameIndex(Math.Max(0, baseFrame));
                int i2 = RingFrameIndex(Math.Min(_histFrameCount - 1, baseFrame + 1));
                int i3 = RingFrameIndex(Math.Min(_histFrameCount - 1, baseFrame + 2));

                for (int ch = 0; ch < _channels; ch++)
                {
                    float y0 = _history[i0 + ch];
                    float y1 = _history[i1 + ch];
                    float y2 = _history[i2 + ch];
                    float y3 = _history[i3 + ch];
                    buffer[outIdx++] = HermiteInterpolate(y0, y1, y2, y3, (float)frac);
                }
            }

            _readPhase += step;
        }

        // Discard fully consumed frames while retaining 2 previous frames for continuous cubic taps.
        int discard = Math.Max(0, (int)Math.Floor(_readPhase) - 2);
        if (discard > 0)
        {
            discard = Math.Min(discard, _histFrameCount);
            _histStartFrame = (_histStartFrame + discard) % HistoryCapacityFrames;
            _histFrameCount -= discard;
            _readPhase -= discard;
        }

        return outFrames * _channels;
    }

    private void EnsureFramesAvailable(int neededFrames)
    {
        if (neededFrames <= _histFrameCount)
            return;

        int toPull = Math.Min(neededFrames - _histFrameCount, HistoryCapacityFrames - _histFrameCount);
        if (toPull <= 0)
            return;

        int samplesNeeded = toPull * _channels;
        if (_pullScratch.Length < samplesNeeded)
            _pullScratch = new float[samplesNeeded];

        int readSamples = _source.Read(_pullScratch, 0, samplesNeeded);
        int readFrames = readSamples / _channels;
        if (readFrames <= 0)
            return;

        int writeFrame = (_histStartFrame + _histFrameCount) % HistoryCapacityFrames;
        for (int f = 0; f < readFrames; f++)
        {
            int dst = writeFrame * _channels;
            int src = f * _channels;
            for (int ch = 0; ch < _channels; ch++)
                _history[dst + ch] = _pullScratch[src + ch];

            writeFrame++;
            if (writeFrame == HistoryCapacityFrames)
                writeFrame = 0;
        }

        _histFrameCount += readFrames;
    }

    private int RingFrameIndex(int relativeFrame)
    {
        int idx = _histStartFrame + relativeFrame;
        if (idx >= HistoryCapacityFrames)
            idx -= HistoryCapacityFrames;
        return idx * _channels;
    }

    private void ResetHistory()
    {
        _histStartFrame = 0;
        _histFrameCount = 0;
        _readPhase = 0.0;
        _integralErrorMs = 0.0;
        Volatile.Write(ref _driftPpm, 0);
    }

    private static float HermiteInterpolate(float y0, float y1, float y2, float y3, float t)
    {
        float c0 = y1;
        float c1 = 0.5f * (y2 - y0);
        float c2 = y0 - 2.5f * y1 + 2.0f * y2 - 0.5f * y3;
        float c3 = 0.5f * (y3 - y0) + 1.5f * (y1 - y2);
        return ((c3 * t + c2) * t + c1) * t + c0;
    }
}

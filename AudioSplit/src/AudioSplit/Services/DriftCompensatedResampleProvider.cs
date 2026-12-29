using System.Threading;
using NAudio.Wave;

namespace AudioSplit.Services;

/// <summary>
/// Adaptive Asynchronous Sample Rate Converter (ASRC) that simultaneously:
/// 1. Converts between differing endpoint sample rates (e.g. 44.1 kHz -> 48 kHz).
/// 2. Continuously compensates for hardware crystal clock drift between independent input
///    and output audio devices using a smooth PI feedback loop on total buffered audio.
///
/// Designed for click-free, crack-free real-time playback:
/// - Tracks BOTH queue duration and internal history frames so brief delivery gaps never
///   trigger false silence cuts.
/// - Pairs with BufferedWaveProvider (ReadFully = false) so empty reads never splice raw
///   zeros into the middle of waveforms.
/// - Applies smooth micro-fades (1.5–2 ms) on underrun, silence, resync, and recovery.
/// - Holds _readPhase safely during starvation so resuming packets are never dropped.
/// </summary>
public sealed class DriftCompensatedResampleProvider : ISampleProvider
{
    // Max correction ±0.4% (±4000 ppm ≈ ±6.9 cents max — typical hardware drift is ±20–100 ppm).
    private const double MaxCorrectionRatio = 0.004;
    private const int HistoryCapacityFrames = 8192;
    private const int FadeOutFrames = 64;  // ~1.3 ms at 48 kHz
    private const int FadeInFrames = 96;   // ~2.0 ms at 48 kHz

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
    private readonly float[] _lastOutputSample;
    private int _histStartFrame;
    private int _histFrameCount;
    private double _readPhase; // Fractional frame index relative to _histStartFrame

    // Reusable scratch array for pulling source frames without GC allocations on the audio thread.
    private float[] _pullScratch = new float[4096];

    // Smooth fade-envelope state to eliminate pops/cracks on underrun, silence, or resync.
    private float _envelope = 0f;
    private bool _needsFadeIn = true;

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
        double deadbandMs = 1.2,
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
        _targetFillMs = Math.Max(20.0, targetFillMs);
        _deadbandMs = Math.Clamp(deadbandMs, 0.5, 4.0);
        _overflowTrimMs = maxOverflowTrimMs > 0.0
            ? Math.Max(_targetFillMs * 3.5, maxOverflowTrimMs)
            : Math.Max(_targetFillMs * 4.5, 180.0);
        _allowLoopbackSilence = allowLoopbackSilence;
        _outputFormat = WaveFormat.CreateIeeeFloatWaveFormat(outputSampleRate, _channels);
        _history = new float[HistoryCapacityFrames * _channels];
        _lastOutputSample = new float[_channels];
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
            _needsFadeIn = true;
            Volatile.Write(ref _fillTenthsMs, 0);
            FillFadeOutToSilence(buffer, offset, outFrames);
            return outFrames * _channels;
        }

        double queueMs = _queue.BufferedDuration.TotalMilliseconds;
        double unreadHistFrames = Math.Max(0.0, _histFrameCount - _readPhase);
        double histMs = (unreadHistFrames * 1000.0) / _inputSampleRate;
        double totalBufferedMs = queueMs + histMs;
        double blockMs = (outFrames * 1000.0) / _outputSampleRate;

        // Wait until buffer reaches target fill on startup (or after resync/silence)
        // so playback starts cushioned and rock-solid without instant underruns.
        if (_prerollActive)
        {
            Volatile.Write(ref _fillTenthsMs, (int)Math.Round(totalBufferedMs * 10.0));
            if (totalBufferedMs < _targetFillMs * 0.90)
            {
                FillFadeOutToSilence(buffer, offset, outFrames);
                return outFrames * _channels;
            }
            _prerollActive = false;
            _silenceMs = 0.0;
            _smoothedFillMs = totalBufferedMs;
            _integralErrorMs = 0.0;
            _needsFadeIn = true;
        }

        // Freeze PI drift loop during extended loopback silence; only enter silence mode
        // when BOTH queue AND internal history are genuinely empty.
        if (_allowLoopbackSilence && totalBufferedMs < 1.0)
        {
            _silenceMs += blockMs;
            _integralErrorMs *= 0.98;
            Volatile.Write(ref _driftPpm, 0);
            Volatile.Write(ref _fillTenthsMs, 0);
            if (_silenceMs > 120.0)
            {
                ResetHistory();
                _prerollActive = true;
            }
            _needsFadeIn = true;
            FillFadeOutToSilence(buffer, offset, outFrames);
            return outFrames * _channels;
        }
        _silenceMs = 0.0;

        // Overflow safety valve: only snap back if a major OS wake/stall pushes one branch
        // far behind its siblings. Fade out smoothly instead of hard-chopping.
        if (queueMs > _overflowTrimMs)
        {
            _queue.ClearBuffer();
            ResetHistory();
            _prerollActive = true;
            _needsFadeIn = true;
            Interlocked.Increment(ref _trimCount);
            Volatile.Write(ref _fillTenthsMs, 0);
            FillFadeOutToSilence(buffer, offset, outFrames);
            return outFrames * _channels;
        }

        // Smooth total fill level heavily so normal OS timer/packet jitter never causes pitch wobble.
        double alpha = Math.Clamp(blockMs / 180.0, 0.02, 0.14);
        _smoothedFillMs += alpha * (totalBufferedMs - _smoothedFillMs);
        Volatile.Write(ref _fillTenthsMs, (int)Math.Round(_smoothedFillMs * 10.0));

        double errorMs = _smoothedFillMs - _targetFillMs;
        double absError = Math.Abs(errorMs);

        double correction;
        if (absError <= _deadbandMs)
        {
            _integralErrorMs *= 0.996;
            correction = _integralErrorMs * 0.000005;
        }
        else
        {
            double signedError = errorMs > 0 ? errorMs - _deadbandMs : errorMs + _deadbandMs;
            _integralErrorMs = Math.Clamp(_integralErrorMs + signedError * (blockMs / 1000.0), -160.0, 160.0);
            correction = (signedError * 0.000045) + (_integralErrorMs * 0.000008);
        }

        correction = Math.Clamp(correction, -MaxCorrectionRatio, MaxCorrectionRatio);
        double step = _nominalRatio * (1.0 + correction);
        Volatile.Write(ref _driftPpm, (int)Math.Round(correction * 1_000_000.0));

        // Pull only real captured input frames (ReadFully = false) into history.
        int neededInputFrames = (int)Math.Ceiling(_readPhase + (outFrames * step)) + 4;
        EnsureFramesAvailable(neededInputFrames);

        float env = _envelope;
        float fadeInStep = 1.0f / FadeInFrames;
        float fadeOutStep = 1.0f / FadeOutFrames;
        int outIdx = offset;
        bool hitUnderrun = false;

        for (int f = 0; f < outFrames; f++)
        {
            int baseFrame = (int)Math.Floor(_readPhase);
            double frac = _readPhase - baseFrame;

            if (baseFrame + 2 >= _histFrameCount)
            {
                // Momentary underrun: hold phase (do NOT skip upcoming frames!) and ramp smoothly to 0.
                hitUnderrun = true;
                env = Math.Max(0f, env - fadeOutStep);
                for (int ch = 0; ch < _channels; ch++)
                {
                    float s = _lastOutputSample[ch] * env;
                    buffer[outIdx++] = s;
                }
                _needsFadeIn = true;
            }
            else
            {
                if (_needsFadeIn)
                {
                    env = Math.Min(1f, env + fadeInStep);
                    if (env >= 1f) _needsFadeIn = false;
                }
                else
                {
                    env = 1f;
                }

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
                    float s = HermiteInterpolate(y0, y1, y2, y3, (float)frac);
                    _lastOutputSample[ch] = s;
                    buffer[outIdx++] = s * env;
                }

                _readPhase += step;
            }
        }

        _envelope = env;

        // If we hit a brief underrun, re-enable a short preroll so the next block doesn't immediately stutter.
        if (hitUnderrun && _queue.BufferedDuration.TotalMilliseconds < 2.0)
        {
            _prerollActive = true;
        }

        // Discard fully consumed frames while retaining 2 previous frames for continuous cubic taps.
        int maxDiscard = Math.Max(0, _histFrameCount - 2);
        int discard = Math.Clamp((int)Math.Floor(_readPhase) - 2, 0, maxDiscard);
        if (discard > 0)
        {
            _histStartFrame = (_histStartFrame + discard) % HistoryCapacityFrames;
            _histFrameCount -= discard;
            _readPhase -= discard;
            if (_readPhase < 0.0) _readPhase = 0.0;
        }

        return outFrames * _channels;
    }

    private void FillFadeOutToSilence(float[] buffer, int offset, int outFrames)
    {
        float env = _envelope;
        float fadeOutStep = 1.0f / FadeOutFrames;
        int outIdx = offset;

        if (env <= 0.0001f)
        {
            _envelope = 0f;
            Array.Clear(_lastOutputSample);
            Array.Clear(buffer, offset, outFrames * _channels);
            return;
        }

        for (int f = 0; f < outFrames; f++)
        {
            env = Math.Max(0f, env - fadeOutStep);
            for (int ch = 0; ch < _channels; ch++)
                buffer[outIdx++] = _lastOutputSample[ch] * env;
        }

        _envelope = env;
        if (env <= 0.0001f)
        {
            _envelope = 0f;
            Array.Clear(_lastOutputSample);
        }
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

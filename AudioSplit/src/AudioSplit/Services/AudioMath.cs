using AudioSplit.Models;

namespace AudioSplit.Services;

/// <summary>
/// Real-time audio DSP and feedback-prevention helpers.
/// </summary>
public static class AudioMath
{
    /// <summary>
    /// Smooth soft-clipper preventing harsh digital wrap/distortion when gain exceeds 100%
    /// or when feedback energy spikes. Linear below 0.7, smoothly approaches ±0.985.
    /// </summary>
    public static float SoftLimit(float sample)
    {
        if (sample > -0.7f && sample < 0.7f)
            return sample;

        return MathF.Tanh(sample) * 0.985f;
    }

    /// <summary>
    /// Heuristic check identifying input/output endpoints likely to form an acoustic or
    /// virtual loopback feedback path (same hardware container, stereo mix, or matching cable).
    /// </summary>
    public static bool IsLikelyFeedbackPair(AudioDeviceInfo input, AudioDeviceInfo output)
    {
        string inName = input.FriendlyName.ToLowerInvariant();
        string outName = output.FriendlyName.ToLowerInvariant();

        if (inName.Contains("stereo mix") || inName.Contains("what u hear"))
            return true;

        if (inName.Contains("cable output") && outName.Contains("cable input"))
            return true;

        if (inName.Contains("voicemeeter") && outName.Contains("voicemeeter"))
            return true;

        if (!string.IsNullOrWhiteSpace(input.ContainerId) &&
            !string.IsNullOrWhiteSpace(output.ContainerId) &&
            !input.ContainerId.Equals(Guid.Empty.ToString(), StringComparison.OrdinalIgnoreCase) &&
            string.Equals(input.ContainerId, output.ContainerId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }
}

/// <summary>
/// Spectral + temporal feedback detector designed to distinguish genuine acoustic/digital
/// feedback loops from normal loud audio (mastered music, EDM, screaming, podcasts).
///
/// Analyzes **pre-limiter** samples using a zero-allocation 256-point Hann-windowed radix-2 FFT.
/// Trips only when one of two specific feedback signatures persists continuously:
///   1. Acoustic Howling: high RMS (>= 0.45) + narrowband spectral peak (>= 58% of howl-band
///      energy in ~180 Hz–12 kHz) + locked frequency (±2 bins) across consecutive frames.
///   2. Digital Rail-Lock: sustained hard-clipping (>= 35% of samples pinned at |x| >= 0.985,
///      or >= 25% on a flagged hardware/loopback pair).
/// </summary>
public sealed class SmartFeedbackDetector
{
    private const int FftSize = 256;
    private const int HalfFft = FftSize / 2;

    private readonly int _sampleRate;
    private readonly int _channels;
    private readonly int _howlTriggerMs;
    private readonly int _railTriggerMs;
    private readonly int _minHowlBin;
    private readonly int _maxHowlBin;

    private readonly float[] _window = new float[FftSize];
    private readonly float[] _monoRing = new float[FftSize];
    private readonly float[] _fftReal = new float[FftSize];
    private readonly float[] _fftImag = new float[FftSize];
    private int _ringWritePos;
    private int _samplesSinceLastFft;
    private readonly int _fftHopFrames;

    private int _previousPeakBin = -1;
    private int _howlStreakMs;
    private int _railStreakMs;
    private int _cooldownMs;

    public string LastTripReason { get; private set; } = string.Empty;

    public SmartFeedbackDetector(int sampleRate, int channels, bool isKnownFeedbackPair = false)
    {
        _sampleRate = Math.Max(8000, sampleRate);
        _channels = Math.Max(1, channels);
        _howlTriggerMs = isKnownFeedbackPair ? 450 : 750;
        _railTriggerMs = isKnownFeedbackPair ? 600 : 950;
        _fftHopFrames = Math.Max(64, (_sampleRate * 20) / 1000); // ~20 ms per spectral frame

        // Restrict howling analysis to ~180 Hz – 12 kHz so sub-bass drops/50-60 Hz hum never false-trip.
        double hzPerBin = (double)_sampleRate / FftSize;
        _minHowlBin = Math.Max(2, (int)Math.Ceiling(180.0 / hzPerBin));
        _maxHowlBin = Math.Min(HalfFft - 3, (int)Math.Floor(12000.0 / hzPerBin));

        for (int i = 0; i < FftSize; i++)
            _window[i] = 0.5f * (1.0f - MathF.Cos(2.0f * MathF.PI * i / (FftSize - 1)));
    }

    public bool UpdateAndCheckTrip(ReadOnlySpan<float> preLimiterSamples, bool isKnownFeedbackPair)
    {
        int frames = preLimiterSamples.Length / _channels;
        if (frames <= 0)
            return false;

        int blockMs = Math.Max(1, (frames * 1000) / _sampleRate);
        if (_cooldownMs > 0)
        {
            _cooldownMs -= blockMs;
            return false;
        }

        int railCount = 0;
        for (int f = 0; f < frames; f++)
        {
            int baseIdx = f * _channels;
            float mono = 0f;
            float frameMaxAbs = 0f;
            for (int ch = 0; ch < _channels; ch++)
            {
                float s = preLimiterSamples[baseIdx + ch];
                mono += s;
                float a = MathF.Abs(s);
                if (a > frameMaxAbs) frameMaxAbs = a;
            }
            mono /= _channels;

            if (frameMaxAbs >= 0.985f)
                railCount++;

            _monoRing[_ringWritePos++] = mono;
            if (_ringWritePos == FftSize)
                _ringWritePos = 0;

            _samplesSinceLastFft++;
            if (_samplesSinceLastFft >= _fftHopFrames)
            {
                _samplesSinceLastFft = 0;
                int hopMs = Math.Max(1, (_fftHopFrames * 1000) / _sampleRate);
                if (EvaluateSpectralFrame(hopMs))
                {
                    _cooldownMs = 2500;
                    return true;
                }
            }
        }

        // Check sustained hard digital rail-lock (e.g., virtual cable feedback saturating to square wave).
        float railRatio = (float)railCount / frames;
        float railThreshold = isKnownFeedbackPair ? 0.25f : 0.35f;
        if (railRatio >= railThreshold)
        {
            _railStreakMs += blockMs;
            if (_railStreakMs >= _railTriggerMs)
            {
                _railStreakMs = 0;
                _howlStreakMs = 0;
                _cooldownMs = 2500;
                LastTripReason = "sustained hard digital rail clipping";
                return true;
            }
        }
        else
        {
            _railStreakMs = Math.Max(0, _railStreakMs - blockMs * 2);
        }

        return false;
    }

    private bool EvaluateSpectralFrame(int hopMs)
    {
        double sumSq = 0.0;
        int pos = _ringWritePos;
        for (int i = 0; i < FftSize; i++)
        {
            float s = _monoRing[pos++];
            if (pos == FftSize) pos = 0;
            sumSq += s * s;
            _fftReal[i] = s * _window[i];
            _fftImag[i] = 0f;
        }

        double rms = Math.Sqrt(sumSq / FftSize);
        if (rms < 0.45)
        {
            _howlStreakMs = Math.Max(0, _howlStreakMs - hopMs * 2);
            _previousPeakBin = -1;
            return false;
        }

        ComputeInPlaceFft(_fftReal, _fftImag);

        double totalBandEnergy = 0.0;
        double peakEnergy = 0.0;
        int peakBin = -1;

        for (int k = _minHowlBin; k <= _maxHowlBin; k++)
        {
            double re = _fftReal[k];
            double im = _fftImag[k];
            double e = re * re + im * im;
            totalBandEnergy += e;
            if (e > peakEnergy)
            {
                peakEnergy = e;
                peakBin = k;
            }
        }

        if (peakBin < 0 || totalBandEnergy <= 1e-6)
        {
            _howlStreakMs = Math.Max(0, _howlStreakMs - hopMs);
            _previousPeakBin = -1;
            return false;
        }

        // Sum energy in the dominant bin ±1 neighbor to capture Hann-windowed sidelobes of a single tone.
        double narrowBandEnergy = 0.0;
        for (int k = Math.Max(_minHowlBin, peakBin - 1); k <= Math.Min(_maxHowlBin, peakBin + 1); k++)
        {
            double re = _fftReal[k];
            double im = _fftImag[k];
            narrowBandEnergy += re * re + im * im;
        }

        double dominanceRatio = narrowBandEnergy / totalBandEnergy;
        bool isStationaryTone = _previousPeakBin >= 0 && Math.Abs(peakBin - _previousPeakBin) <= 2;

        if (dominanceRatio >= 0.58 && isStationaryTone)
        {
            _howlStreakMs += hopMs;
            if (_howlStreakMs >= _howlTriggerMs)
            {
                double estHz = (peakBin * (double)_sampleRate) / FftSize;
                LastTripReason = $"sustained narrowband feedback howl (~{estHz:0} Hz)";
                _howlStreakMs = 0;
                _previousPeakBin = -1;
                return true;
            }
        }
        else
        {
            // Broad-spectrum loud music/speech or shifting pitch decays the streak quickly.
            _howlStreakMs = Math.Max(0, _howlStreakMs - hopMs * 2);
        }

        _previousPeakBin = peakBin;
        return false;
    }

    public void Reset()
    {
        Array.Clear(_monoRing);
        _ringWritePos = 0;
        _samplesSinceLastFft = 0;
        _previousPeakBin = -1;
        _howlStreakMs = 0;
        _railStreakMs = 0;
        _cooldownMs = 0;
        LastTripReason = string.Empty;
    }

    /// <summary>
    /// Standard iterative Cooley-Tukey radix-2 FFT (zero heap allocations).
    /// </summary>
    private static void ComputeInPlaceFft(float[] real, float[] imag)
    {
        int n = real.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1)
                j ^= bit;
            j ^= bit;

            if (i < j)
            {
                (real[i], real[j]) = (real[j], real[i]);
                (imag[i], imag[j]) = (imag[j], imag[i]);
            }
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            float angle = -2.0f * MathF.PI / len;
            float wLenRe = MathF.Cos(angle);
            float wLenIm = MathF.Sin(angle);

            for (int i = 0; i < n; i += len)
            {
                float wRe = 1.0f;
                float wIm = 0.0f;
                int half = len >> 1;

                for (int j = 0; j < half; j++)
                {
                    int even = i + j;
                    int odd = even + half;

                    float oddRe = real[odd] * wRe - imag[odd] * wIm;
                    float oddIm = real[odd] * wIm + imag[odd] * wRe;

                    real[odd] = real[even] - oddRe;
                    imag[odd] = imag[even] - oddIm;
                    real[even] += oddRe;
                    imag[even] += oddIm;

                    float nextWRe = wRe * wLenRe - wIm * wLenIm;
                    wIm = wRe * wLenIm + wIm * wLenRe;
                    wRe = nextWRe;
                }
            }
        }
    }
}

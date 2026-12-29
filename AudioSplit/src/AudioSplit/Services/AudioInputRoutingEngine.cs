using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using AudioSplit.Models;

namespace AudioSplit.Services;

/// <summary>
/// Real WASAPI audio input routing engine.
/// Captures once per physical input device and fans out to one or more output devices
/// with independent volume, smooth gain ramping, mute, PI-controlled clock-drift compensation,
/// soft limiting, peak metering, spectral feedback protection, and safe hot-plug cleanup.
/// </summary>
public sealed class AudioInputRoutingEngine : IDisposable
{
    private sealed class InputCapturePipeline : IDisposable
    {
        public required string InputDeviceId { get; init; }
        public required MMDevice CaptureDevice { get; init; }
        public required WasapiCapture Capture { get; init; }
        public required WaveFormat CaptureFormat { get; init; }
        public EventHandler<WaveInEventArgs>? DataAvailableHandler { get; set; }
        public EventHandler<StoppedEventArgs>? RecordingStoppedHandler { get; set; }
        public List<OutputBranch> Branches { get; } = new();
        public object BranchLock { get; } = new();
        public bool Stopping { get; set; }

        public void Dispose()
        {
            Stopping = true;

            if (DataAvailableHandler is not null)
                Capture.DataAvailable -= DataAvailableHandler;
            if (RecordingStoppedHandler is not null)
                Capture.RecordingStopped -= RecordingStoppedHandler;

            try { Capture.StopRecording(); } catch { }
            try { Capture.Dispose(); } catch { }
            try { CaptureDevice.Dispose(); } catch { }

            List<OutputBranch> toDispose;
            lock (BranchLock)
            {
                toDispose = new List<OutputBranch>(Branches);
                Branches.Clear();
            }

            foreach (OutputBranch branch in toDispose)
                branch.Dispose();
        }
    }

    private sealed class OutputBranch : IDisposable
    {
        public required AudioInputRoute Route { get; init; }
        public required MMDevice OutputDevice { get; init; }
        public required BufferedWaveProvider Buffer { get; init; }
        public required DriftCompensatedResampleProvider Resampler { get; init; }
        public required GainLimiterMeterSampleProvider Processor { get; init; }
        public required WasapiOut Output { get; init; }
        public required int InputSampleRate { get; init; }
        public required int OutputSampleRate { get; init; }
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
            try { OutputDevice.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// Zero-allocation ISampleProvider stage performing gain ramping, mute gating,
    /// pre-limiter spectral feedback analysis, soft clipping, and peak metering.
    /// </summary>
    private sealed class GainLimiterMeterSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly SmartFeedbackDetector _feedbackDetector;
        private readonly bool _isKnownFeedbackPair;
        private readonly float[] _preLimiterScratch;
        private float _targetGain = 1.0f;
        private float _currentGain = 1.0f;
        private int _isMuted;
        private int _feedbackGuardEnabled = 1;
        private float _peakLevel;

        public Action<string>? FeedbackTripped { get; set; }
        public WaveFormat WaveFormat => _source.WaveFormat;

        public GainLimiterMeterSampleProvider(ISampleProvider source, bool isKnownFeedbackPair)
        {
            _source = source;
            _isKnownFeedbackPair = isKnownFeedbackPair;
            _feedbackDetector = new SmartFeedbackDetector(
                source.WaveFormat.SampleRate,
                source.WaveFormat.Channels,
                isKnownFeedbackPair);
            _preLimiterScratch = new float[Math.Max(1024, source.WaveFormat.SampleRate * source.WaveFormat.Channels / 10)];
        }

        public void SetVolumeAndMute(float volume, bool muted)
        {
            Volatile.Write(ref _targetGain, Math.Clamp(volume, 0f, 1.5f));
            Volatile.Write(ref _isMuted, muted ? 1 : 0);
        }

        public void SetFeedbackGuard(bool enabled)
        {
            Volatile.Write(ref _feedbackGuardEnabled, enabled ? 1 : 0);
            if (!enabled) _feedbackDetector.Reset();
        }

        public void ResetFeedbackDetector() => _feedbackDetector.Reset();

        public float ConsumePeakLevel() => Interlocked.Exchange(ref _peakLevel, 0f);

        public int Read(float[] buffer, int offset, int count)
        {
            int samplesRead = _source.Read(buffer, offset, count);
            if (samplesRead <= 0)
            {
                Volatile.Write(ref _peakLevel, 0f);
                return samplesRead;
            }

            bool muted = Volatile.Read(ref _isMuted) != 0;
            float goalGain = muted ? 0f : Volatile.Read(ref _targetGain);
            float gain = _currentGain;

            // Smooth gain step across this block (eliminates clicks/zipper noise during slider moves).
            int rampSteps = Math.Min(samplesRead, 64);
            float gainStep = rampSteps > 0 ? (goalGain - gain) / rampSteps : 0f;

            bool runDetector = !muted && Volatile.Read(ref _feedbackGuardEnabled) != 0;
            int detectorSamples = runDetector ? Math.Min(samplesRead, _preLimiterScratch.Length) : 0;

            float blockPeak = 0f;
            for (int i = 0; i < samplesRead; i++)
            {
                gain = i < rampSteps ? gain + gainStep : goalGain;

                float gained = buffer[offset + i] * gain;
                if (i < detectorSamples)
                    _preLimiterScratch[i] = gained;

                float processed = AudioMath.SoftLimit(gained);
                buffer[offset + i] = processed;

                float abs = MathF.Abs(processed);
                if (abs > blockPeak)
                    blockPeak = abs;
            }

            _currentGain = goalGain;

            float prevPeak = Volatile.Read(ref _peakLevel);
            if (blockPeak > prevPeak)
                Volatile.Write(ref _peakLevel, Math.Min(1f, blockPeak));

            // Analyze pre-limiter audio so soft clipping from normal loud music never masquerades as feedback.
            if (runDetector && detectorSamples > 0)
            {
                if (_feedbackDetector.UpdateAndCheckTrip(_preLimiterScratch.AsSpan(0, detectorSamples), _isKnownFeedbackPair))
                {
                    Volatile.Write(ref _isMuted, 1);
                    _currentGain = 0f;
                    FeedbackTripped?.Invoke(_feedbackDetector.LastTripReason);
                }
            }

            return samplesRead;
        }
    }

    private readonly AudioDeviceService _deviceService;
    private readonly Dictionary<string, InputCapturePipeline> _pipelines = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, OutputBranch> _branchesByRouteId = new(StringComparer.OrdinalIgnoreCase);
    private OutputBranch[] _branchSnapshot = Array.Empty<OutputBranch>();
    private readonly object _sync = new();
    private int _targetLatencyMs = 40;
    private bool _feedbackGuardEnabled = true;
    private int _statusPollCounter;
    private bool _disposed;

    public event Action<AudioInputRoute, string>? RouteError;
    public event Action<AudioInputRoute>? FeedbackAutoMuted;

    public int TargetLatencyMs
    {
        get => Volatile.Read(ref _targetLatencyMs);
        set => Volatile.Write(ref _targetLatencyMs, Math.Clamp(value, 5, 200));
    }

    public bool FeedbackGuardEnabled
    {
        get => Volatile.Read(ref _feedbackGuardEnabled);
        set
        {
            Volatile.Write(ref _feedbackGuardEnabled, value);
            lock (_sync)
            {
                foreach (OutputBranch branch in _branchesByRouteId.Values)
                    branch.Processor.SetFeedbackGuard(value);
            }
        }
    }

    public AudioInputRoutingEngine(AudioDeviceService deviceService)
    {
        _deviceService = deviceService;
        _deviceService.DeviceRemoved += OnDeviceRemoved;
        _deviceService.DeviceStateChanged += OnDeviceStateChanged;
    }

    public bool StartRoute(AudioInputRoute route, out string? error)
    {
        error = null;
        lock (_sync)
        {
            if (_disposed)
            {
                error = "Routing engine is shutting down.";
                return false;
            }

            if (_branchesByRouteId.TryGetValue(route.RouteId, out OutputBranch? existingBranch))
            {
                if (route.Status == RouteStatus.FeedbackBlocked)
                {
                    route.IsMuted = false;
                    existingBranch.Processor.ResetFeedbackDetector();
                    existingBranch.Processor.SetFeedbackGuard(FeedbackGuardEnabled);
                    existingBranch.Processor.SetVolumeAndMute(route.Volume, false);
                    route.Status = RouteStatus.Active;
                    route.StatusMessage = FormatLiveStatus(existingBranch);
                }
                return true;
            }

            MMDevice? outputDevice = _deviceService.TryGetDeviceById(route.OutputDeviceId);
            if (outputDevice is null)
            {
                error = $"Output device '{route.OutputDeviceName}' is no longer connected.";
                route.Status = RouteStatus.Disconnected;
                route.StatusMessage = error;
                return false;
            }

            WasapiOut? wasapiOut = null;
            bool branchRegistered = false;

            try
            {
                InputCapturePipeline pipeline = GetOrCreatePipelineUnsafe(route.InputDeviceId, route.InputDeviceName);
                int requestedLatency = TargetLatencyMs;

                WaveFormat outputMixFormat;
                double minPeriodMs = 3.0;
                using (AudioClient tempClient = outputDevice.AudioClient)
                {
                    outputMixFormat = tempClient.MixFormat;
                    try
                    {
                        minPeriodMs = Math.Max(1.0, tempClient.MinimumDevicePeriod / 10_000.0);
                    }
                    catch
                    {
                        // Keep safe default if driver does not report MinimumDevicePeriod.
                    }
                }

                int latency = Math.Max(requestedLatency, (int)Math.Ceiling(Math.Max(minPeriodMs, 10.0)));
                double targetFillMs = Math.Max(30.0, latency * 1.45);
                double maxTrimMs = Math.Max(targetFillMs * 4.5, 180.0);
                var buffer = new BufferedWaveProvider(pipeline.CaptureFormat)
                {
                    BufferDuration = TimeSpan.FromMilliseconds(Math.Max(400, latency * 8)),
                    DiscardOnBufferOverflow = true,
                    ReadFully = false
                };

                ISampleProvider chain = buffer.ToSampleProvider();

                // Match channel count (mono mic -> stereo speakers, or vice versa).
                chain = AdaptChannels(chain, outputMixFormat.Channels);

                // Adaptive ASRC handles both static sample-rate mismatch AND live crystal clock drift.
                var resampler = new DriftCompensatedResampleProvider(
                    chain,
                    buffer,
                    outputMixFormat.SampleRate,
                    targetFillMs,
                    allowLoopbackSilence: false,
                    deadbandMs: 1.2,
                    maxOverflowTrimMs: maxTrimMs);

                var processor = new GainLimiterMeterSampleProvider(resampler, route.IsFeedbackWarning);
                processor.SetVolumeAndMute(route.Volume, route.IsMuted);
                processor.SetFeedbackGuard(FeedbackGuardEnabled);
                processor.FeedbackTripped = reason => HandleFeedbackTripped(route, reason);

                wasapiOut = CreateWasapiOut(outputDevice, latency);
                EventHandler<StoppedEventArgs> stoppedHandler = (_, args) =>
                {
                    if (args.Exception is not null)
                    {
                        // Offload disposal off the WASAPI playback thread to avoid thread-join deadlock.
                        Exception ex = args.Exception;
                        Task.Run(() => HandleBranchStoppedWithError(route, ex));
                    }
                };
                wasapiOut.PlaybackStopped += stoppedHandler;

                wasapiOut.Init(new SampleToWaveProvider(processor));

                var branch = new OutputBranch
                {
                    Route = route,
                    OutputDevice = outputDevice,
                    Buffer = buffer,
                    Resampler = resampler,
                    Processor = processor,
                    Output = wasapiOut,
                    InputSampleRate = pipeline.CaptureFormat.SampleRate,
                    OutputSampleRate = outputMixFormat.SampleRate,
                    PlaybackStoppedHandler = stoppedHandler
                };

                lock (pipeline.BranchLock)
                {
                    pipeline.Branches.Add(branch);
                }
                _branchesByRouteId[route.RouteId] = branch;
                Volatile.Write(ref _branchSnapshot, _branchesByRouteId.Values.ToArray());
                branchRegistered = true;

                wasapiOut.Play();

                route.BufferLatencyMs = latency;
                route.Status = RouteStatus.Active;
                route.StatusMessage = FormatLiveStatus(branch);
                return true;
            }
            catch (Exception ex)
            {
                if (!branchRegistered)
                {
                    try { wasapiOut?.Dispose(); } catch { }
                    try { outputDevice.Dispose(); } catch { }
                }

                error = $"Could not start route to '{route.OutputDeviceName}': {ex.Message}";
                route.Status = RouteStatus.Error;
                route.StatusMessage = error;
                CleanupEmptyPipelineUnsafe(route.InputDeviceId);
                return false;
            }
        }
    }

    public void StopRoute(AudioInputRoute route)
    {
        OutputBranch? branchToDispose = null;
        InputCapturePipeline? emptyPipelineToDispose = null;

        lock (_sync)
        {
            if (!_branchesByRouteId.TryGetValue(route.RouteId, out OutputBranch? branch))
            {
                if (route.Status == RouteStatus.Active)
                    route.Status = RouteStatus.Stopped;
                route.PeakLevel = 0f;
                return;
            }

            _branchesByRouteId.Remove(route.RouteId);
            Volatile.Write(ref _branchSnapshot, _branchesByRouteId.Values.ToArray());
            branchToDispose = branch;

            if (_pipelines.TryGetValue(route.InputDeviceId, out InputCapturePipeline? pipeline))
            {
                bool isEmpty;
                lock (pipeline.BranchLock)
                {
                    pipeline.Branches.Remove(branch);
                    isEmpty = pipeline.Branches.Count == 0;
                }

                if (isEmpty)
                {
                    _pipelines.Remove(route.InputDeviceId);
                    emptyPipelineToDispose = pipeline;
                }
            }
        }

        // Dispose unmanaged audio handles outside the lock.
        branchToDispose.Dispose();
        emptyPipelineToDispose?.Dispose();

        route.PeakLevel = 0f;
        if (route.Status == RouteStatus.Active)
        {
            route.Status = RouteStatus.Stopped;
            route.StatusMessage = "Stopped";
        }
    }

    public void StopAll()
    {
        List<OutputBranch> branches;
        List<InputCapturePipeline> pipelines;

        lock (_sync)
        {
            branches = _branchesByRouteId.Values.ToList();
            _branchesByRouteId.Clear();
            Volatile.Write(ref _branchSnapshot, Array.Empty<OutputBranch>());

            pipelines = _pipelines.Values.ToList();
            _pipelines.Clear();
        }

        foreach (OutputBranch branch in branches)
        {
            branch.Route.PeakLevel = 0f;
            if (branch.Route.Status == RouteStatus.Active)
            {
                branch.Route.Status = RouteStatus.Stopped;
                branch.Route.StatusMessage = "Stopped";
            }
        }

        foreach (InputCapturePipeline pipeline in pipelines)
            pipeline.Dispose();

        foreach (OutputBranch branch in branches)
            branch.Dispose();
    }

    public void UpdateRouteVolumeAndMute(AudioInputRoute route)
    {
        OutputBranch[] snap = Volatile.Read(ref _branchSnapshot);
        for (int i = 0; i < snap.Length; i++)
        {
            OutputBranch branch = snap[i];
            if (string.Equals(branch.Route.RouteId, route.RouteId, StringComparison.OrdinalIgnoreCase))
            {
                branch.Processor.SetVolumeAndMute(route.Volume, route.IsMuted);
                return;
            }
        }
    }

    public void PollPeakMeters()
    {
        bool updateStatusText = (++_statusPollCounter % 30) == 0; // ~1x/sec at ~33 ms UI timer
        OutputBranch[] snap = Volatile.Read(ref _branchSnapshot);

        for (int i = 0; i < snap.Length; i++)
        {
            OutputBranch branch = snap[i];
            float raw = branch.Processor.ConsumePeakLevel();
            float smooth = raw >= branch.Route.PeakLevel ? raw : branch.Route.PeakLevel * 0.80f;
            branch.Route.PeakLevel = smooth < 0.004f ? 0f : smooth;
            if (updateStatusText && branch.Route.Status == RouteStatus.Active)
                branch.Route.StatusMessage = FormatLiveStatus(branch);
        }
    }

    private static string FormatLiveStatus(OutputBranch branch)
    {
        int ppm = branch.Resampler.CurrentDriftPpm;
        int trims = branch.Resampler.OverflowTrimCount;
        double fillMs = branch.Resampler.CurrentBufferFillMs;
        string fillPart = fillMs > 0.1 ? $" · Fill {fillMs:0.#} ms" : string.Empty;
        string driftPart = Math.Abs(ppm) < 5 ? "0 ppm" : $"{ppm:+0;-0} ppm";
        string trimPart = trims > 0 ? $" · {trims} resync(s)" : string.Empty;
        return $"Live · {branch.InputSampleRate / 1000.0:0.#}→{branch.OutputSampleRate / 1000.0:0.#} kHz{fillPart} · Drift {driftPart}{trimPart}";
    }

    private InputCapturePipeline GetOrCreatePipelineUnsafe(string inputDeviceId, string inputDeviceName)
    {
        if (_pipelines.TryGetValue(inputDeviceId, out InputCapturePipeline? existing))
            return existing;

        MMDevice? captureDevice = _deviceService.TryGetDeviceById(inputDeviceId);
        if (captureDevice is null)
            throw new InvalidOperationException($"Input device '{inputDeviceName}' is unavailable.");

        int latency = Math.Clamp(TargetLatencyMs, 20, 120);
        WasapiCapture? capture = null;

        try
        {
            try
            {
                capture = new WasapiCapture(captureDevice, useEventSync: true, audioBufferMillisecondsLength: latency);
            }
            catch
            {
                capture = new WasapiCapture(captureDevice, useEventSync: false, audioBufferMillisecondsLength: latency);
            }

            var pipeline = new InputCapturePipeline
            {
                InputDeviceId = inputDeviceId,
                CaptureDevice = captureDevice,
                Capture = capture,
                CaptureFormat = capture.WaveFormat
            };

            EventHandler<WaveInEventArgs> dataHandler = (_, e) =>
            {
                if (pipeline.Stopping || e.BytesRecorded <= 0)
                    return;

                lock (pipeline.BranchLock)
                {
                    for (int i = 0; i < pipeline.Branches.Count; i++)
                    {
                        pipeline.Branches[i].Buffer.AddSamples(e.Buffer, 0, e.BytesRecorded);
                    }
                }
            };

            EventHandler<StoppedEventArgs> stoppedHandler = (_, e) =>
            {
                if (pipeline.Stopping || e.Exception is null)
                    return;

                // Offload disposal off the WASAPI capture thread to avoid thread-join deadlock.
                Exception ex = e.Exception;
                Task.Run(() => HandleInputPipelineError(inputDeviceId, ex));
            };

            pipeline.DataAvailableHandler = dataHandler;
            pipeline.RecordingStoppedHandler = stoppedHandler;
            capture.DataAvailable += dataHandler;
            capture.RecordingStopped += stoppedHandler;

            capture.StartRecording();
            _pipelines[inputDeviceId] = pipeline;
            return pipeline;
        }
        catch
        {
            // Ensure neither capture nor MMDevice RCW leaks if initialization or StartRecording fails.
            try { capture?.Dispose(); } catch { }
            try { captureDevice.Dispose(); } catch { }
            throw;
        }
    }

    private static WasapiOut CreateWasapiOut(MMDevice outputDevice, int latencyMs)
    {
        int safeEventLatency = Math.Max(30, latencyMs);
        try
        {
            return new WasapiOut(outputDevice, AudioClientShareMode.Shared, useEventSync: true, latency: safeEventLatency);
        }
        catch
        {
            return new WasapiOut(outputDevice, AudioClientShareMode.Shared, useEventSync: false, latency: Math.Max(60, latencyMs));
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

    private void CleanupEmptyPipelineUnsafe(string inputDeviceId)
    {
        if (!_pipelines.TryGetValue(inputDeviceId, out InputCapturePipeline? pipeline))
            return;

        bool isEmpty;
        lock (pipeline.BranchLock)
        {
            isEmpty = pipeline.Branches.Count == 0;
        }

        if (isEmpty)
        {
            _pipelines.Remove(inputDeviceId);
            pipeline.Dispose();
        }
    }

    private void HandleFeedbackTripped(AudioInputRoute route, string reason)
    {
        route.IsMuted = true;
        route.IsFeedbackWarning = true;
        route.Status = RouteStatus.FeedbackBlocked;
        route.StatusMessage = string.IsNullOrWhiteSpace(reason)
            ? "Auto-muted: feedback detected."
            : $"Auto-muted: {reason}.";
        FeedbackAutoMuted?.Invoke(route);
    }

    private void HandleBranchStoppedWithError(AudioInputRoute route, Exception ex)
    {
        StopRoute(route);
        route.Status = RouteStatus.Disconnected;
        route.StatusMessage = $"Output stopped: {ex.Message}";
        RouteError?.Invoke(route, route.StatusMessage);
    }

    private void HandleInputPipelineError(string inputDeviceId, Exception ex)
    {
        List<AudioInputRoute> affected = new();
        InputCapturePipeline? pipelineToDispose = null;

        lock (_sync)
        {
            if (_pipelines.TryGetValue(inputDeviceId, out InputCapturePipeline? pipeline))
            {
                lock (pipeline.BranchLock)
                {
                    foreach (OutputBranch branch in pipeline.Branches)
                    {
                        affected.Add(branch.Route);
                        _branchesByRouteId.Remove(branch.Route.RouteId);
                    }
                }
                _pipelines.Remove(inputDeviceId);
                Volatile.Write(ref _branchSnapshot, _branchesByRouteId.Values.ToArray());
                pipelineToDispose = pipeline;
            }
        }

        pipelineToDispose?.Dispose();

        foreach (AudioInputRoute route in affected)
        {
            route.PeakLevel = 0f;
            route.Status = RouteStatus.Disconnected;
            route.StatusMessage = $"Input lost: {ex.Message}";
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
        List<AudioInputRoute> affected = new();
        List<OutputBranch> branchesToDispose = new();
        List<InputCapturePipeline> pipelinesToDispose = new();

        lock (_sync)
        {
            if (_pipelines.TryGetValue(deviceId, out InputCapturePipeline? pipeline))
            {
                lock (pipeline.BranchLock)
                {
                    foreach (OutputBranch branch in pipeline.Branches)
                    {
                        affected.Add(branch.Route);
                        _branchesByRouteId.Remove(branch.Route.RouteId);
                    }
                }
                _pipelines.Remove(deviceId);
                pipelinesToDispose.Add(pipeline);
            }
            else
            {
                foreach (OutputBranch branch in _branchesByRouteId.Values.ToList())
                {
                    if (!string.Equals(branch.Route.OutputDeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                        continue;

                    affected.Add(branch.Route);
                    _branchesByRouteId.Remove(branch.Route.RouteId);
                    branchesToDispose.Add(branch);

                    if (_pipelines.TryGetValue(branch.Route.InputDeviceId, out InputCapturePipeline? owner))
                    {
                        bool empty;
                        lock (owner.BranchLock)
                        {
                            owner.Branches.Remove(branch);
                            empty = owner.Branches.Count == 0;
                        }
                        if (empty)
                        {
                            _pipelines.Remove(branch.Route.InputDeviceId);
                            pipelinesToDispose.Add(owner);
                        }
                    }
                }
            }

            Volatile.Write(ref _branchSnapshot, _branchesByRouteId.Values.ToArray());
        }

        foreach (OutputBranch branch in branchesToDispose)
            branch.Dispose();

        foreach (InputCapturePipeline pipeline in pipelinesToDispose)
            pipeline.Dispose();

        foreach (AudioInputRoute route in affected)
        {
            route.PeakLevel = 0f;
            route.Status = RouteStatus.Disconnected;
            route.StatusMessage = reason;
            RouteError?.Invoke(route, $"Route to '{route.OutputDeviceName}' stopped: {reason}");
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

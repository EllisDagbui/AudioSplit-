# AudioSplit Architecture (.NET 10 LTS)

AudioSplit is a **native Windows desktop application** built with **C#**, **.NET 10 LTS** (`net10.0-windows`), and **WPF**, interfacing directly with **Windows Core Audio APIs**, **WASAPI**, **Windows Audio Session APIs (`IAudioSessionManager2`)**, and **WinRT `AudioPolicyConfig`**. It operates 100% offline with zero web server, browser, or external cloud dependencies.

## High-Level Architecture

```
┌────────────────────────────────────────────────────────────────────┐
│                          WPF Presentation                          │
│   MainWindow · InputRoutingView · AppRoutingView · DevicesView     │
│        Themes/DarkStudioTheme.xaml · Converters/ValueConverters    │
└───────────────────────────────┬────────────────────────────────────┘
                                │ Data Binding / ICommand / Dispatcher
┌───────────────────────────────▼────────────────────────────────────┐
│                         ViewModel Layer                            │
│        MainViewModel · ObservableObject · RelayCommand             │
└───────┬───────────────────────┬───────────────────────┬────────────┘
        │                       │                       │
┌───────▼──────────┐  ┌─────────▼──────────┐  ┌─────────▼──────────┐
│ AudioDeviceService│  │ AudioInputRouting  │  │ AudioSessionService│
│                  │  │ Engine             │  │                    │
│ MMDeviceEnum.    │  │                    │  │ IAudioSessionMgr2  │
│ IMMNotification  │  │ WasapiCapture (1x) │  │ IAudioSessionCtrl  │
│ Client           │  │   ├─► Ring Buffer  │  │ IAudioSessionEvents│
│                  │  │   ├─► Channel Conv │  │                    │
│ Hot-plug events  │  │   ├─► Drift ASRC   │  │ AudioPolicyConfig  │
│ Container IDs    │  │   ├─► Gain/Mute    │  │ (WinRT COM vtable) │
│ Mix formats      │  │   ├─► Smart FFT FB │  │                    │
└──────────────────┘  │   ├─► Soft Limiter │  │ Per-app output     │
                      │   ├─► Peak Meter   │  │ redirection        │
                      │   └─► WasapiOut    │  └────────────────────┘
                      └────────────────────┘
                                │
┌───────────────────────────────▼────────────────────────────────────┐
│                       Offline Persistence                          │
│   RoutePersistenceService → %LocalAppData%\AudioSplit\config.json│
└────────────────────────────────────────────────────────────────────┘
```

## Dependencies & .NET 10 Compatibility

- **Project target:** `net10.0-windows` (`.NET 10 LTS`, released November 2025, supported through November 2028; WPF enabled).
- **Audio packages (scoped explicitly to remove unused `NAudio.WinForms`, `WinMM`, `Asio`, `Midi`, and `Dmo`):**
  - `NAudio.Core` `2.2.1` (`NoWarn="NU1701"`)
  - `NAudio.Wasapi` `2.2.1` (`NoWarn="NU1701"`)
- **Compatibility note:** NAudio `2.2.1` targets `netstandard2.0` / `net6.0-windows` and is consumed on `net10.0-windows` via NuGet compatibility fallback (`NU1701`). **NAudio `3.x` (e.g., `3.4.0`)** is the native `.NET 9/10` release, but introduces breaking API changes (`Span<T>` `ISampleProvider.Read`/`IWaveProvider.Read`, `[GeneratedComInterface]`, and `WasapiPlayer`/`WasapiRecorder` replacing `WasapiOut`/`WasapiCapture`). We intentionally stay on `2.2.1` for verified signature fidelity until migrating and compiling on a Windows .NET 10 host.

## Windows Audio APIs & Signal Processing

### 1. Core Audio Endpoint Discovery & Hot-Plug (`Services/AudioDeviceService.cs`)
- `MMDeviceEnumerator.EnumerateAudioEndPoints(DataFlow.Capture / DataFlow.Render, DeviceState.Active)` lists input and output endpoints separately and disposes every `MMDevice` plus the `MMDeviceCollection` (when `IDisposable`).
- `IMMNotificationClient` monitors live connect, disconnect, state, and default-device changes.
- Reads `DEVPKEY_Device_ContainerId` (`{8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c}, 2`) to warn when an input and output share physical hardware.

### 2. Multi-Output Clock-Drift Compensation (`Services/DriftCompensatedResampleProvider.cs`)
When one `WasapiCapture` feeds two or more independent output devices (e.g., motherboard Realtek + USB headset + HDMI monitor), each device runs on its own hardware crystal clock. Even at the same nominal `48 kHz`, real-world clocks differ by ~`±20–100 ppm` (1–5 samples per second). Without compensation, faster outputs eventually underrun (silence pops) and slower outputs overflow (dropped packets and permanent latency creep).

AudioSplit handles this with a **PI-controlled Asynchronous Sample Rate Converter (ASRC)** per output branch:
- Each branch has a bounded `BufferedWaveProvider` (`Max(240, latency * 6)` ms) with a target fill level of `Max(45, latency * 1.25)` ms.
- On startup, preroll holds clean silence until the queue reaches ~80% of target fill.
- Each output `Read()` smooths the buffer fill error with an exponential moving average (rejecting normal OS timer jitter), applies a `±2 ms` deadband, and adjusts the fractional resampling step via a gentle PI controller clamped to **`±0.5%` (`±5000 ppm`, max ~8.6 cents — inaudible during normal drift)**.
- Uses **4-point Hermite cubic interpolation** over a zero-allocation interleaved ring buffer, simultaneously performing static sample-rate conversion (e.g., `44.1 kHz → 48 kHz`) and dynamic drift correction.
- Emergency overflow trim (`> 85%` buffer full, e.g., PC sleep/wake stalls) clears excess samples cleanly and increments `OverflowTrimCount` displayed in route status.

### 3. Spectral + Temporal Feedback Detection (`Services/AudioMath.cs` — `SmartFeedbackDetector`)
To prevent normal loud audio (mastered EDM/rock, podcast compression, shouting) from causing false-positive auto-mutes:
- Analyzes **pre-limiter** gain-adjusted samples so soft-clipping compression never looks like feedback.
- Runs a zero-allocation **256-point Hann-windowed iterative radix-2 FFT** every ~20 ms over the acoustic howling band (`~180 Hz – 12 kHz`, ignoring DC and sub-bass hum/drops).
- **Acoustic Howling trip** requires ALL of:
  1. High RMS (`>= 0.45`),
  2. Narrowband dominance (`peak ± 1 bin` holds `>= 58%` of howl-band energy),
  3. Frequency stationarity (dominant bin stays within `±2` bins across consecutive frames),
  4. Sustained duration (`>= 750 ms` normally; `>= 450 ms` on flagged hardware/loopback pairs).
- **Digital Rail-Lock trip** separately catches virtual-cable runaway square waves (`>= 35%` of samples pinned at `|x| >= 0.985` for `>= 950 ms`, or `>= 25%` for `>= 600 ms` on flagged pairs).

### 4. Unmanaged Resource Lifetime & Thread Safety
- `InputCapturePipeline` owns and disposes its `CaptureDevice` (`MMDevice`), `WasapiCapture`, and unsubscribes `DataAvailable`/`RecordingStopped`.
- `OutputBranch` owns and disposes its `OutputDevice` (`MMDevice`), `WasapiOut`, and unsubscribes `PlaybackStopped` (guarded by `Interlocked.Exchange` against double-disposal).
- Constructor/initialization failures always dispose partially created `MMDevice`/`WasapiCapture`/`WasapiOut` handles.
- Error teardown from `PlaybackStopped`, `RecordingStopped`, and `IMMNotificationClient` is dispatched asynchronously via `Task.Run(...)` so `Stop()`/`Dispose()` never deadlocks on the NAudio worker thread.
- `AudioSessionService` keys its icon cache by normalized executable path (capped at 256 entries) rather than `PID` to prevent unbounded growth and stale icons on PID reuse.

### 5. `AudioPolicyConfig` COM Audit (`Interop/AudioPolicyConfig.cs`)
`Windows.Media.Internal.AudioPolicyConfig` is an **internal, undocumented WinRT interface**.

| Item | Status | Notes |
| --- | --- | --- |
| Activatable class `Windows.Media.Internal.AudioPolicyConfig` | Verified in public references (EarTrumpet/SoundSwitch) | Activated via `RoGetActivationFactory` (`combase.dll`). |
| Downlevel Win10 IID `{2a59116d-6c4f-45e0-a74f-707e3fef9258}` | Verified for Win10 RS4–20H2 | Fallback if 21H2+ IID fails. |
| Win10 21H2+ / Win11 IID `{ab3d4648-e242-459f-b02f-541c70306324}` | Verified for Win10 21H2 & early Win11 | Primary IID tried on startup. |
| Device interface GUIDs (`Render` `{e6327cad-...}`, `Capture` `{2eef81be-...}`) | Verified in Windows SDK (`mmdeviceapi.h`) | Used to pack `\\?\SWD#MMDEVAPI#{id}#{iface}`. |
| Slot `25` (`SetPersistedDefaultAudioEndpoint`) & Slot `26` (`GetPersistedDefaultAudioEndpoint`) | Verified on Win10 21H2 / early Win11 layouts | Null-pointer checked before wrapping delegates. |
| Slot `27` (`ClearAllPersistedApplicationDefaultEndpoints`) | **Partially verifiable** | Matches known layout, but undocumented slot drift across cumulative updates is possible. |
| **Windows 11 24H2 (build 26100+) / 25H2 / future builds** | **Unverifiable statically** | Microsoft publishes no IDL/headers; methods may shift or return `S_OK` as stubs. `AudioPolicyConfig` flags `IsUnverifiedNewerBuild` in the UI subtitle so you know to test live on that OS build. |

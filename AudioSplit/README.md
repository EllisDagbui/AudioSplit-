# AudioSplit — Windows Desktop Audio Router (C# / .NET 10 LTS / WPF)

A native Windows desktop audio-routing application built with **C#**, **.NET 10 LTS**, **WPF**, **Windows Core Audio**, **WASAPI**, and **Windows Audio Session APIs** (`IAudioSessionManager2` + `AudioPolicyConfig`).

> Runs 100% offline. No web server, browser, or runtime SDK installation required on target PCs after publishing.

## Project Structure

```
AudioSplit/
├── AudioSplit.sln
├── ARCHITECTURE.md                  # Architecture, clock-drift ASRC, FFT feedback guard, COM audit
├── publish-windows.ps1              # One-command self-contained single-file publish script
└── src/
    └── AudioSplit/
        ├── AudioSplit.csproj     # net10.0-windows WPF (NAudio.Core + NAudio.Wasapi 2.2.1)
        ├── app.manifest             # PerMonitorV2 DPI + Windows 10/11 manifest
        ├── App.xaml / App.xaml.cs   # Single-instance guard + error logging + service wiring
        ├── Interop/
        │   ├── AudioPolicyConfig.cs # WinRT per-app audio endpoint redirection (+ build audit checks)
        │   └── Win32Native.cs       # HSTRING, QueryFullProcessImageName, SHGetFileInfo
        ├── Models/                  # Devices, routes, audio sessions, output options
        ├── Services/
        │   ├── AudioDeviceService.cs            # MMDeviceEnumerator + IMMNotificationClient
        │   ├── AudioInputRoutingEngine.cs       # Shared WASAPI capture -> multi-output fan-out
        │   ├── DriftCompensatedResampleProvider.cs # PI-controlled Hermite ASRC clock-drift compensation
        │   ├── AudioMath.cs                     # Soft limiter + 256-pt FFT SmartFeedbackDetector
        │   ├── AudioSessionService.cs           # IAudioSessionManager2 + AudioPolicyConfig routing
        │   └── RoutePersistenceService.cs       # Offline JSON config
        ├── ViewModels/              # MainViewModel, ObservableObject, RelayCommand
        ├── Views/                   # MainWindow, InputRoutingView, AppRoutingView, DevicesView
        ├── Converters/              # WPF value converters (meters, volume, status, visibility)
        └── Themes/                  # DarkStudioTheme.xaml
```

## Build Machine Requirements

- **Windows 10 (1809+) or Windows 11**
- **.NET 10 SDK** (`net10.0-windows` LTS, `https://dotnet.microsoft.com/download/dotnet/10.0`) — or Visual Studio 2022/2026 with the **.NET desktop development** workload supporting .NET 10.

*(Target Windows machines running the published self-contained executable do **not** need Visual Studio or the .NET SDK.)*

## Dependency Compatibility Note (NAudio on .NET 10)

- The project explicitly references **`NAudio.Core` `2.2.1`** and **`NAudio.Wasapi` `2.2.1`** (dropping unused `NAudio.WinForms`, `WinMM`, `Asio`, `Midi`, and `Dmo`).
- Because `2.2.1` targets `netstandard2.0` / `net6.0-windows`, NuGet consumes it on `net10.0-windows` via compatibility fallback (`NoWarn="NU1701"` is scoped only to those references).
- **`NAudio 3.x` (e.g., `3.4.0`)** is the first native `.NET 9/10` release, but introduces breaking changes (`Span<T>` `Read` signatures, `[GeneratedComInterface]`, and `WasapiPlayer`/`WasapiRecorder` replacing `WasapiOut`/`WasapiCapture`). Migration to 3.x should be performed directly on Windows where `dotnet build` can verify every signature.

## Exact Windows Build & Run Commands

From PowerShell inside `AudioSplit/`:

```powershell
# Restore & verify .NET 10 SDK
dotnet --version
dotnet restore AudioSplit.sln

# Build Release
dotnet build AudioSplit.sln -c Release

# Run locally
dotnet run --project src\AudioSplit\AudioSplit.csproj -c Release
```

## Packaging Standalone Executable & Installer (`Release` Folder)

Because WPF apps and Inno Setup installers must be built on Windows, two ready-to-use packaging options are included:

### Option A — Zero Local Setup (GitHub Actions Cloud Build)
Push the repository root (containing both `.github/` and `AudioSplit/`) to GitHub. The workflow at **`.github/workflows/build-windows.yml`** runs on a `windows-latest` runner with the .NET 10 SDK and Inno Setup 6 (using `working-directory: AudioSplit`), and produces downloadable artifacts containing both:
- `AudioSplit/Release/AudioSplit.exe` (standalone self-contained single-file `win-x64` executable)
- `AudioSplit/Release/AudioSplit-Setup.exe` (installer with Desktop & Start Menu shortcuts)

### Option B — Local Windows Build Script
On Windows 10/11 with the .NET 10 SDK (and optionally [Inno Setup 6](https://jrsoftware.org/isinfo.php)):

```powershell
.\build-release.ps1
```

This builds Release, publishes the standalone executable to `Release\AudioSplit.exe`, and (if Inno Setup 6 is installed) compiles `Release\AudioSplit-Setup.exe` using `installer\AudioSplit.iss`.

For Windows ARM64 machines, pass `-Runtime win-arm64` (or `-r win-arm64`).

## Features & Important Notes

1. **Audio Input Routing** — One shared `WasapiCapture` per input fanned out to one or multiple `WasapiOut` devices, with independent volume (0–150% + soft limiter), mute, peak meters, **PI-controlled clock-drift compensation (`ppm` displayed live)**, and **spectral FFT feedback auto-mute** (avoids false positives on normal loud music/speech).
2. **Output Splitter (Multi-Output Mirroring)** — Mirror **full System Audio** (`WasapiLoopbackCapture`) OR a **Single App** (Windows 10 Build 20348+ / Windows 11 `ActivateAudioInterfaceAsync` + `VAD\Process_Loopback`) to one or more extra output devices simultaneously, with independent volume (0–150%), mute, **Auto-align** (hardware device-period matching), **0–300 ms lip-sync delay** (for Bluetooth), **5–120 ms latency options** with tight **0.5 ms deadband PI clock-drift sync**, one-click **Re-sync**, live peak meters, named **Split Groups**, and self/circular loop blocking.
3. **Application Audio Routing** — Detects running audio sessions across all active output devices, displays icons/PIDs/peak meters, controls per-app volume/mute, and redirects apps via `Windows.Media.Internal.AudioPolicyConfig`. *(Undocumented Windows internal API: test live on Windows 11 24H2/25H2+.)*
4. **Audio Device Management** — Live `IMMNotificationClient` connect/disconnect tracking with separate Input/Output lists, default badges, format info, and activity log.

## Logs & Configuration

- Saved preferences & routes: `%LocalAppData%\AudioSplit\config.json`
- Crash/error log: `%LocalAppData%\AudioSplit\logs\error.log`

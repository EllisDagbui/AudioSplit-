# AudioSplit Virtual Audio Driver Blueprint

This guide explains how **AudioSplit** can eventually show its own dedicated entry—such as **`AudioSplit Speakers (AudioSplit Virtual Audio)`**—directly inside the Windows 11 Sound Output picker (`Win+Ctrl+V`), just like **FxSound Speakers** or **CABLE Input**.

> **Today (Zero-Driver Setup):** AudioSplit already supports **Virtual Hub Mode** using your installed **VB-Audio Virtual Cable (`CABLE Input`)**. Clicking **Use as AudioSplit Hub** in the Output Splitter tab sets `CABLE Input` as Windows' default output and fans all PC audio out cleanly to any connected speakers, headphones, or Bluetooth devices without echo.

---

## Why a Kernel Driver Is Required

Windows Core Audio (`MMDevice` / `WASAPI`) does **not** expose any user-mode API to create a virtual playback endpoint (`Render` device). Every entry shown in `Win+Ctrl+V` must be registered by a **kernel-mode WDM Audio Driver (`.sys`)** implementing the PortCls / WaveRT architecture.

Applications like FxSound, VB-Cable, SteelSeries Sonar, and Voicemeeter all ship a signed Windows kernel driver alongside their desktop UI app.

---

## Recommended Architecture (Based on Microsoft SysVAD)

```text
  Windows Apps (Games, Browser, Music)
                 │
                 ▼
  ┌─────────────────────────────────────────┐
  │  AudioSplit Speakers (Virtual Render)   │  ◄── Appears in Win+Ctrl+V
  │  Kernel Driver (SysVAD / WaveRT .sys)   │
  └──────────────────┬──────────────────────┘
                     │ Zero-copy kernel ring buffer
                     ▼
  ┌─────────────────────────────────────────┐
  │  AudioSplit Internal Loopback Pin       │  (or private DeviceIoControl pipe)
  └──────────────────┬──────────────────────┘
                     │
                     ▼
  ┌─────────────────────────────────────────┐
  │  AudioSplit.exe (User-Mode WPF App)     │
  │  ASRC Sync → EQ → Balance → Delay       │
  │  → Real Speakers / Headphones / BT      │
  └─────────────────────────────────────────┘
```

### Key Components
1. **WDK Driver Package (`AudioSplitVAD.sys` + `.inf` + `.cat`)**
   - Fork Microsoft's official **`Windows-driver-samples/audio/sysvad`** sample (MIT/MS-PL reference architecture).
   - Trim unused Bluetooth/cellular/tablets adapters, leaving a single clean virtual render endpoint named **`AudioSplit Speakers`**.
   - Expose either:
     - A paired internal capture endpoint hidden from user microphones (or named `AudioSplit Internal Bus`), **or**
     - A custom `IOCTL` ring-buffer interface opened by `AudioSplit.exe` for minimal latency and zero exposure in recording-device pickers.
   - Support **48 kHz / 44.1 kHz, 16/24/32-bit float stereo** (`WAVEFORMATEXTENSIBLE`) so Windows never resamples unnecessarily.
2. **User-Mode Control Service**
   - Keep `AudioSplit.exe` reading audio from the virtual driver and writing to all selected real outputs using the existing `OutputSplitterEngine` (ASRC clock-drift sync, 3-band EQ, stereo balance, Master strip, soft limiter).
   - If `AudioSplit.exe` is not running, the driver simply drops frames cleanly (or passes through to a fallback device) so apps never hang.

---

## Code Signing & Windows 11 Requirements

Modern Windows 10/11 **blocks unsigned kernel drivers** unless the PC is put into Test Signing Mode (not recommended for everyday users).

To ship a driver that installs cleanly on any Windows 11 PC:
1. **Purchase an EV (Extended Validation) Code Signing Certificate** from a Microsoft-trusted CA (e.g., DigiCert, GlobalSign, Sectigo).
2. **Register for the Microsoft Hardware Dev Center** (Windows Hardware Compatibility Program).
3. **Build & Test in Release (`x64` / `ARM64`)** using Visual Studio 2022+ and the **Windows Driver Kit (WDK)**.
4. **Submit `.sys` + `.inf` + `.cat` for Attestation Signing** (or full HLK/WHQL certification for Windows Update distribution).
5. **Install via `AudioSplit-Setup.exe`** (Inno Setup) running:
   ```powershell
   pnputil /add-driver "AudioSplitVAD.inf" /install
   ```
   and uninstall cleanly with `pnputil /delete-driver <oemXX.inf> /uninstall /force`.

---

## Practical Alternative While Developing

Until you are ready to acquire an EV certificate and sign a kernel driver:
- Keep using **VB-Cable Virtual Hub Mode** built directly into AudioSplit's **Output Splitter** tab.
- Select **`CABLE Input (VB-Audio Virtual Cable)`** in `Win+Ctrl+V` anytime you want all PC sound routed into AudioSplit, or click **Use as AudioSplit Hub** for one-click setup and automatic speaker restoration.

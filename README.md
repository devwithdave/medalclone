# MedalClone

A lightweight, single-executable desktop and gameplay instant-replay clipper for Windows — built entirely with native Windows APIs and zero external dependencies.

## Features

- **Single standalone executable** (~110 KB) compiled directly with `.NET Framework 4.x` (`csc.exe`) — no FFmpeg, Electron, or third-party runtimes required.
- **Hardware-accelerated video capture & encoding** via **DXGI Desktop Duplication (`IDXGIOutput5::DuplicateOutput1` with `IDXGIOutput1` fallback)**, **Direct3D 11**, and **Windows Media Foundation** H.264 / AAC.
  - Supports **SDR (`B8G8R8A8_UNORM`)** and **HDR (`R10G10B10A2_UNORM` / `R16G16B16A16_FLOAT`)** desktop/game surfaces with automatic texture & Video Processor reconfiguration on format or resolution changes.
  - Automatic DXGI re-acquisition on `DXGI_ERROR_ACCESS_LOST`, `E_ACCESSDENIED`, `DXGI_ERROR_UNSUPPORTED`, and session disconnects, with GDI fallback when duplication is temporarily unavailable.
  - Live capture path diagnostics in the status bar (e.g., `DXGI 1920x1080 SDR`, `DXGI 2560x1440 HDR`, `[Protected]`, or `GDI Fallback (DXGI 0x...)`).
- **Capture modes**: Full Desktop/Monitor, Active Foreground Game, or Specific Window.
- **Multi-source WASAPI Audio Mixer**:
  - System / Game audio loopback (with optional Game + Selected Apps isolation mode).
  - Per-process Application Audio loopback (e.g., `Discord.exe`) via `ActivateAudioInterfaceAsync` / `VAD\Process_Loopback`.
  - Microphone capture with independent volume sliders, live peak meters, and mute hotkey.
- **Global Hotkeys** (`WM_HOTKEY` + `GetAsyncKeyState` polling with debounce for fullscreen games):
  - `F8` — Save Instant Replay clip
  - `F9` — Start / Stop Manual Recording
  - `F10` — Toggle Microphone Mute
- **System Tray & Recent Clips Sidebar**: Minimize to tray, instant audio chime / toast notifications, and quick play, copy-for-Discord, reveal-in-Explorer, or delete actions.

## Requirements

- **Windows 10 or Windows 11** (64-bit)
- **.NET Framework 4.x** (included with Windows)
- A Direct3D 11–capable GPU with Media Foundation H.264 support

## Build

Run the build script from PowerShell in the repository root:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

This compiles the source files in `src/` directly into a standalone `MedalClone.exe`.

## Usage

1. Run `MedalClone.exe`. It starts buffering immediately in memory and minimizes to the system tray when closed (configurable).
2. Configure your capture target, clip length, resolution, FPS, bitrate, audio sources, hotkeys, and save folder in the settings tabs — changes apply live.
3. Press **`F8`** (or click **Save Clip**) at any time to write the buffered replay to an `.mp4` file in your configured save folder (default: `%USERPROFILE%\Videos\MedalClone`).
4. Press **`F9`** to toggle manual recording, or **`F10`** to mute/unmute your microphone.
5. Check the `Path:` readout in the top status bar to confirm whether `DXGI` (SDR/HDR) or `GDI Fallback` is active.

## Project Structure

- `build.ps1` — Builds the standalone `MedalClone.exe` using `csc.exe`
- `src/Program.cs` — Application entry point
- `src/MainForm.cs` — Dark UI, settings tabs, tray icon, global hotkeys, and Recent Clips sidebar
- `src/ReplayEngine.cs` — DXGI/D3D11/Media Foundation capture, ring buffer, and interleaved MP4 muxer
- `src/AudioCaptureMixer.cs` — WASAPI system, per-process loopback, and microphone mixer
- `src/AppConfig.cs` — INI config persistence, monitor/window/audio device enumeration
- `src/NativeInterop.cs` — COM & Win32 P/Invoke declarations
- `src/app.ico` — Embedded application icon

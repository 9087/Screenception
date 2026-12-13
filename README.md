# Screenception

A Windows tool that shows a **virtual monitor inside a window** — the window acts as an
additional screen that can be positioned and used like a real display.

![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11-blue)
![.NET](https://img.shields.io/badge/.NET-9.0-purple)

## Features

- **Virtual display**: creates its own virtual monitor through the Parsec Virtual Display
  Driver (VDD) and removes it on exit (or automatically after the app is killed).
- **Pixel-perfect window**: the virtual display resolution follows the window client size,
  so the content is rendered 1:1 without scaling.
- **WPF-UI interface**: Fluent (Windows 11) window, tray menu, and status overlays.
- **Low-latency capture**: DXGI Desktop Duplication -> D3D11 -> flip-model swapchain.
- **Virtual cursor**: the hardware cursor is captured from the duplication API and drawn as
  an overlay, so it is visible inside the window.
- **Tray integration**: double-click to show, right-click for the menu
  (Always on Top / Display Settings / Exit). Closing the window hides it to the tray.
- **Single instance** and settings persisted in `%APPDATA%\Screenception\settings.json`.

## Requirements

- Windows 10 20H1+ / Windows 11, x64
- [Parsec Virtual Display Driver](https://builds.parsec.app/vdd/parsec-vdd-0.45.0.0.exe)
  (the installer is bundled under `tools/vdd/parsec/`)
- .NET 9 Desktop Runtime (or build from source)

## Build

```powershell
dotnet build Screenception.sln
dotnet publish src/Screenception.Wpf/Screenception.Wpf.csproj -c Release -o publish
```

## Run

Run `Screenception.Desktop.exe` (it requests administrator privileges — required for the
custom-resolution registry entry). The app creates a virtual display, then shows it in the
main window.

## Usage

- Drag the **window edges** to resize: the virtual display resolution is recreated to match
  the new client size (the window briefly shows an "Applying ..." placeholder).
- Move the window as usual (the resolution is unchanged).
- The cursor inside the window follows the system cursor.
- Tray menu: **Always on Top**, **Display Settings**, **Exit**.

## Repository layout

```
src/Screenception.Core     capture (DDA), D3D11 renderer, Parsec VDD client, display APIs
src/Screenception.Wpf      WPF-UI application (main window, tray, overlays)
src/Screenception.Probe    diagnostic console tool
tools/                     driver installers and helper scripts
docs/                      research notes and verification evidence
```

## License

See [LICENSE](LICENSE).

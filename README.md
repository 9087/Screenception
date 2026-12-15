# Screenception

<img src="src/Screenception.Wpf/Assets/app-icon.png" width="96" align="right" alt="Screenception icon">

A Windows tool that shows a **virtual monitor inside a normal window** — an extra screen you
can use like a real display. The virtual monitor appears in Windows Display Settings, so you
can move windows, apps and games onto it; whatever is on that screen is shown live in the
Screenception window.

![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11-blue)
![.NET](https://img.shields.io/badge/.NET-9.0-purple)

## Features

- **A virtual monitor in a window** — created when Screenception starts, removed when it
  exits (and automatically if the app is killed).
- **Fit Resolution to Window** — choose how the virtual screen resolution relates to the
  window: `×0.5`, `×1`, `×2`, `×4`, `×8` (see [Fit presets](#fit-presets)).
- **High-DPI and multi-monitor friendly** — the window and its title bar scale correctly
  when moved between monitors with different Windows scaling; the virtual display refresh
  rate follows the monitor the window is on.
- **Cursor integration** — the cursor on the virtual screen is drawn inside the window, and
  **double-tap Ctrl** jumps the pointer between the window and the virtual screen.
- **Tray-first workflow** — closing the window hides it to the tray; the tray icon shows /
  hides / restores it, and the same menu is available by right-clicking inside the window.
- **Handy window gestures** — double-click the client area to minimize; `Esc` hides to tray.
- **Single instance**, English UI, settings saved per user.

## Requirements

- Windows 10 (2004+) or Windows 11, x64
- [Parsec Virtual Display Driver](https://builds.parsec.app/vdd/parsec-vdd-0.45.0.0.exe) —
  bundled with Screenception; installed automatically on first run if missing
- .NET 9 Desktop Runtime (or use the build from source)

Screenception runs as Administrator (one UAC prompt at launch), which it needs to manage
the virtual display and its custom resolution.

## Getting started

1. Download `Screenception-win-x64.zip` from the
   [latest release](https://github.com/9087/Screenception/releases/latest) and extract it.
2. Run `Screenception.Desktop.exe` and accept the UAC prompt.
3. The main window opens, a virtual monitor is created, and after a moment the window shows
   the virtual desktop. The virtual monitor is also visible in **Settings → System → Display**
   (as a Parsec virtual display).
4. Drag any window onto the virtual monitor (or use `Win` + `Shift` + arrow keys) — it appears
   in the Screenception window.
5. Keep the Screenception window on whichever physical monitor you want to watch the virtual
   screen from. **Exit** from the tray menu removes the virtual monitor.

If the Parsec driver is not installed, Screenception installs the bundled copy silently and
then continues.

## Usage

### The window and the virtual resolution

The window is just a viewer: **moving or resizing it does not change the virtual screen
resolution by itself** (so the virtual desktop never jumps around while you work). When you
want the virtual resolution to match the window, use **Fit Resolution to Window**.

- The title bar shows the current state, for example:
  `Screenception · 90Hz · 1068x737@240`
  — measured new-frame rate, virtual screen resolution and refresh rate.
- While a Fit is being applied the window shows an `Applying …` placeholder and briefly
  hides (the virtual monitor is re-created, which takes a few seconds).
- Moving the window to a monitor with a different Windows scaling changes the window and
  title-bar size; it does not change the virtual resolution. Use **Fit** again if you want
  the virtual resolution to match the window on the new monitor.
- The virtual display's refresh rate follows the refresh rate of the physical monitor where
  the window is located (for example 240 Hz on a 240 Hz screen).

### Fit presets

**Fit Resolution to Window ▸** offers a base size and multipliers. The base (`×1`) is chosen
so that the virtual desktop's UI looks the **same physical size** as the physical monitor's
UI (Windows scaling on the virtual display is compensated); the other entries multiply that
base resolution.

| Preset | Meaning |
| --- | --- |
| `×0.5` | Half of the base resolution — a small virtual screen. |
| `×1` | Base: UI on the virtual screen appears the same size as on the physical monitor. |
| `×2` | Twice the base resolution — more detail, sharper if your GPU can handle it. |
| `×4` | Four times the base resolution. |
| `×8` | Eight times the base resolution (very large; usually only useful on strong GPUs). |

- Presets that cannot be supported are hidden from the submenu; each entry's tooltip shows
  the actual target resolution (for example `460 × 347`).
- Very large resolutions (beyond 8192 × 4320) and very small ones are filtered out.
- A Fit takes a few seconds and briefly flickers the virtual display; other windows may
  be rearranged by Windows while the monitor is re-created.
- If a chosen preset is rejected by the GPU/Windows, Screenception falls back to the
  closest standard mode.

### Tray icon and window gestures

- **Closing the window (`X`) hides it to the tray.** The virtual monitor stays alive.
- **Tray double-click**:

  | Window state | Result |
  | --- | --- |
  | Hidden to tray | Opens the window |
  | Minimized | Restores the window |
  | Visible and not minimized | Hides the window to the tray |

- **Tray right-click** opens the menu below. **Right-clicking inside the window** opens the
  same menu at the cursor.
- **Double-click the client area** (the video area) minimizes the window.
- **`Esc`** hides the window to the tray.
- **Exit** in the menu quits Screenception and removes the virtual monitor.

### Menu

```
Fit Resolution to Window ▸
    ×0.5 / ×1 / ×2 / ×4 / ×8
────────────────
Always on Top
Settings ▸
    Double-tap Ctrl: Jump Cursor
    Double-click Client Area: Minimize
────────────────
Display Settings
Help ▸
    Copy Diagnostics
────────────────
Exit
```

- **Always on Top** pins the window above other windows.
- **Settings** — toggles for the two optional gestures below; saved between runs.
- **Display Settings** — opens Windows' display settings (where the virtual monitor can be
  positioned, made primary, scaled, etc.).

### Double-tap Ctrl: jump the cursor

With **Settings → Double-tap Ctrl: Jump Cursor** enabled (default on):

- Put the mouse over the content in the Screenception window and **tap Ctrl twice quickly**
  (within about 0.35 s, without pressing other keys in between). The pointer jumps to the
  matching position on the virtual screen.
- Tap Ctrl twice again while the pointer is on the virtual screen: it jumps back to the
  matching position inside the window.
- Works even when the Screenception window is not focused, and is ignored when the window is
  hidden or minimized.
- The shortcut is global; it does not block or alter any normal Ctrl shortcuts.

### Double-click to minimize

With **Settings → Double-click Client Area: Minimize** enabled (default on), double-clicking
the video/content area minimizes the window to the taskbar. Double-clicking the title bar
keeps the standard Windows behaviour (maximize / restore). Disable this toggle if you do not
want the gesture.

### Diagnostics

**Help → Copy Diagnostics** collects everything needed to report a problem: app/exe version,
Windows version, DPI information, monitors, window state, memory usage, active virtual
displays, Parsec resolution slots and the recent log. It is copied to the clipboard and
saved to `%TEMP%\screenception-diag.txt`.

When reporting an issue, please include:

1. the content of `Copy Diagnostics`, and
2. a short description of what you did and what happened.

## Notes and troubleshooting

- **A Fit takes several seconds by design** — the virtual monitor has to be re-created so
  Windows picks up the new resolution.
- **The virtual monitor disappears when Screenception exits** — that is expected; start the
  app again to get it back.
- **After a crash**, Windows may keep a stale "Parsec Virtual Display Adapter" entry in
  Device Manager / Display Settings until reboot; a reboot or disabling and re-enabling the
  device in Device Manager cleans it up.
- **The app does not start / no virtual monitor appears** — make sure the Parsec Virtual
  Display Adapter is installed and enabled in Device Manager, and that Screenception is run
  as Administrator. Screenception installs the bundled driver automatically if it is missing.
- **Title bar text or buttons look the wrong size on a mixed-DPI setup** — make sure no
  high-DPI compatibility override is set on `Screenception.Desktop.exe` (Properties →
  Compatibility → Change high DPI settings).
- **Settings** are stored in `%APPDATA%\Screenception\settings.json`.
- Only one instance of Screenception can run at a time.

## Build from source

```powershell
dotnet build Screenception.sln
dotnet publish src/Screenception.Wpf/Screenception.Wpf.csproj -c Release -o publish
```

The release ZIP contains the published application including the bundled Parsec VDD
installer.

## License

See [LICENSE](LICENSE).


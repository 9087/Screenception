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
- **Auto Portal** — move the cursor into the window's video area and it automatically takes
  control of the virtual screen at the matching position; move it past the virtual screen
  edge and it comes back to the window. No modifier keys, no clicking "through" the window:
  clicks, double-clicks, right-clicks, middle-clicks, wheel, drag and autoscroll all work
  natively on the virtual screen.
- **Tray-first workflow** — closing the window hides it to the tray; the tray icon shows /
  hides / restores it, and the same menu is available by right-clicking the title bar.
- **Handy window gestures** — `Esc` hides to tray; right-click the title bar for the menu.
- **Single instance**, English UI, settings saved per user.

## Requirements

- Windows 10 (2004+) or Windows 11, x64
- [Parsec Virtual Display Driver](https://builds.parsec.app/vdd/parsec-vdd-0.45.0.0.exe) —
  bundled with Screenception; installed automatically on first run if missing
- The Windows x64 release includes the .NET 9 Desktop Runtime. Building from source requires the .NET 9 SDK.

Screenception runs as Administrator (one UAC prompt at launch), which it needs to manage
the virtual display and its custom resolution.

## Getting started

1. Download the timestamped `Screenception-*.zip` from the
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

- **Tray right-click** opens the menu below. **Right-clicking the title bar** opens the
  same menu.
- **Right-clicking / double-clicking the video area** is sent to whatever is on the virtual
  screen at that position (native behaviour of the target); the client area has no window
  menu or double-click-to-minimize gesture.
- **`Esc`** hides the window to the tray.
- **Exit** in the menu quits Screenception and removes the virtual monitor.

### Menu

```
Fit Resolution to Window ▸
    ×0.5 / ×1 / ×2 / ×4 / ×8
────────────────
Always on Top
Auto Portal
────────────────
Display Settings
Help ▸
    Copy Diagnostics
    ────────────
    GitHub Repository
────────────────
Exit
```

- **Always on Top** pins the window above other windows.
- **Auto Portal** — enables the automatic cursor portal (default on; details in the item's
  tooltip); saved between runs. Turn it off to get plain window behaviour (the cursor stays
  in the window and clicks in the video area do nothing).
- **Display Settings** — opens Windows' display settings (where the virtual monitor can be
  positioned, made primary, scaled, etc.).

### Auto Portal: the window as a doorway to the virtual screen

With **Auto Portal** enabled (default on):

- **Enter**: move the physical cursor into the video area of the window. It is immediately
  moved to the matching position on the virtual screen, so from then on the mouse controls
  the virtual desktop directly — clicking, double-clicking, right-clicking, middle-clicking,
  wheel, dragging and autoscroll are all native; the cursor is still drawn inside the window
  so it looks like you are simply using the window.
- This also applies when the pointer reaches the virtual screen **directly** from an adjacent
  physical monitor (without going through the window picture): while it is on the virtual
  screen it is treated as inside, and when it leaves the virtual screen it is brought back to
  the matching window edge.
- **Leave**: move the cursor to an edge of the virtual screen. It is moved back to the
  matching window edge, just outside the video area, so it looks like the cursor left the
  window onto the desktop. This works even when the virtual screen has no physical monitor
  next to that edge: the app reads the raw mouse movement and treats continued movement
  against the edge as "leave".
- Moving back into the video area enters again. If the window itself touches the edge of
  the desktop, the exit point can be clamped back inside the picture; in that case move
  the cursor inward (away from that edge) to enter again, or move it to the title bar and
  leave from there.
- Only the **picture area** is the portal; black letterbox bars are not. Entering through
  a bar does nothing until the cursor reaches the picture.
- While a mouse button is held (dragging a window, a menu, a selection) the portal does not
  jump in or out; it re-evaluates when the button is released.
- Moving or resizing the Screenception window from its title bar / borders still works as a
  normal window; the portal only reacts inside the picture area.
- The title bar right-click menu and the tray menu are always available; use them to
  disable Auto Portal or exit.
- Keyboard focus follows normal Windows rules: clicking the virtual screen activates the
  window you clicked on the virtual desktop, so typing goes there; clicking the title bar
  activates Screenception.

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
dotnet publish src/Screenception.Wpf/Screenception.Wpf.csproj -c Release -r win-x64 --self-contained true -p:DebugType=None -o publish_output
```

Zip the contents of `publish_output` to match the Windows x64 release. It includes
the .NET Desktop Runtime and the Parsec VDD installer. A regular `dotnet build`
remains framework-dependent.

## License

See [LICENSE](LICENSE).

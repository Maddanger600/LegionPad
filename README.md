# LegionPad

A small PS4-controller emulator for the Lenovo Legion Go that runs next to Legion Space.

- **Virtual DualShock 4** (ViGEmBus) with gyro + accelerometer and the right touchpad as the DS4 touchpad
- **Device hiding** (HidHide): games only see the DS4; LegionPad and Legion Space are whitelisted
- **Button mapping**: every button, including Y1–Y3, M1–M3, scroll wheel and Legion L/R, can become any PS4 button or a keyboard key
- **Automatic motion switching**
  - controllers clipped on → body gyro (PS4 gyro and DSU slot 0)
  - controllers detached → left controller on DSU slot 0, right controller on DSU slot 1, PS4 gyro from the side you pick
- **DSU server** (Cemuhook v1001) on `127.0.0.1:26760` at 250 Hz for Ryujinx / Cemu / Dolphin
- Optional **gyro aiming** (gyro → right stick), gyro **calibration**, **system tray** minimize

Report offsets, IMU axis conversion, Legion Go body-sensor axes, DS4 report format and the DSU protocol
are based on Handheld Companion 0.29.3.1, so LegionPad is shared under the same license,
**CC BY-NC-SA 4.0** (free to use, change and share, non-commercial, same license). See [CREDITS.md](CREDITS.md).

## v2.4 changes

- **Gyro wake that works on the 2025 controller firmware**: from USB captures of Legion Space, the controllers' motion is switched on by `05 00 04 10 <03 left | 04 right> 01` (Legion Space sends `… 02` while its own window is in front, and `… 01` when you leave it). LegionPad now sends this at start, on reconnect/attach/detach and every 2 s while a controller sends no motion, except while Legion Space is in front. Opening Legion Space is kept only as a last resort after 15 s.

## v2.3 changes

- **Gyro wake fallback**: the controller gyros only start once Legion Space's window opens, and switch off again when you sign out. If they're still silent 8 s after LegionPad's own wake, LegionPad opens Legion Space minimized, waits for motion, closes it again and gives the focus back. If closing it turns the gyros off, it leaves Legion Space open next time. Options → Legion Space; the result shows in Diagnostics.

## v2.2 changes

- **Pause in Legion Space**: while Legion Space (or its quick menu) is in front, the PS4 controller goes neutral and mapped keys are released. Whatever you were holding when it closes is ignored until you let go, so the press that closes the menu doesn't reach the game.
- **Legion L/R shortcuts**: Legion L/R + another button (e.g. Legion L + B for the keyboard) goes to Legion Space only. A Legion button pressed alone still sends its mapping, e.g. Legion L → PS: a tap when released, held after 0.5 s.
- **Touchpad**: LegionPad no longer sends the touchpad-mode command, so you turn the touchpad mouse on or off in Legion Space. "Send the touchpad to the PS4 touchpad" is back as an option. *Touchpad touch* and *Touchpad tap* can be mapped like buttons.
- **Combos**: a mapping can press two PS4 buttons at once, or a keyboard combo (click the key box, then press e.g. Ctrl+Shift+Esc; Backspace removes the modifiers).
- **Gyro wake**: at start, on reconnect, attach and detach, and while a controller sends no motion, LegionPad switches the gyros on through Lenovo's `SapientiaUsb.dll` (the library Legion Space uses, shipped with Handheld Companion). Diagnostics → *Read Lenovo gyro state* shows what the controllers report. If LegionPad ever closes during the wake, the wake turns itself off at the next start (Options → Legion Space).

## Needs

- **ViGEmBus** driver — https://github.com/nefarius/ViGEmBus/releases
- **HidHide** driver — https://github.com/nefarius/HidHide/releases
- **.NET 10 SDK** to build (includes the runtime to run it)

## Build

Double-click **`build.bat`**. It downloads Lenovo's `SapientiaUsb.dll` from
[Handheld Companion's repository](https://github.com/Valkirie/HandheldCompanion) into `LegionPad\Native`
(it isn't included here because it's Lenovo's file), builds, and opens the output folder.

By hand:

```powershell
dotnet build LegionPad.sln -c Release
```

Output: `LegionPad\bin\Release\net10.0-windows10.0.19041.0\win-x64\LegionPad.exe`
(keep `hidapi.dll` and `SapientiaUsb.dll` next to it — the build copies them there).
Without `SapientiaUsb.dll` everything works except the Lenovo gyro wake.

## Run

1. Quit Handheld Companion if it's running (both would grab the controller).
2. Run `LegionPad.exe` and accept the admin prompt (HidHide needs it).
3. Status at the top shows the controller, the attach mode, the PS4 controller, DSU and hiding.
4. Click **Calibrate gyro** once with everything lying still.

Closing the window sends it to the tray (right-click the tray icon → Exit to quit).
On exit LegionPad removes the virtual DS4 and un-hides the physical controller.

## Ryujinx

Input → Player 1 → Motion: enable CemuHook motion, server `127.0.0.1`, port `26760`, slot `0`.
For a Joy-Con pair (controllers detached), set the right Joy-Con slot to `1` and turn mirror input off.

## Settings file

`%APPDATA%\LegionPad\settings.json`

## Credits

Made by **Maddanger600** (idea, design, testing on a Legion Go), written with **Claude** (Anthropic).
Built on the work of Handheld Companion, ViGEm, HidHide and hidapi — see [CREDITS.md](CREDITS.md).

## License

[CC BY-NC-SA 4.0](LICENSE.md), the license of Handheld Companion, which LegionPad is based on.
`hidapi.dll` keeps its own BSD-style license (see CREDITS.md).


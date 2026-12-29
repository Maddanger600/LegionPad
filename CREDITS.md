# Credits

## LegionPad

- **Maddanger600** — idea, feature design, all testing and measurements on a Lenovo Legion Go (2025 controller firmware)
- **Claude** (Anthropic) — wrote the code with Maddanger600

## Projects LegionPad is based on or uses

- **[Handheld Companion](https://github.com/Valkirie/HandheldCompanion)** by Valkirie (BenjaminLSR) and contributors — CC BY-NC-SA 4.0.
  LegionPad adapts its Legion Go support: HID report layout, controller commands (gyro enable, controller init),
  body-sensor axes, DS4 report format, DSU server and the `SapientiaUsb.dll` bindings. `hidapi.dll` comes from its `hidapi.net` folder.
  Because of that, LegionPad uses the same license.
- **[ViGEmBus / ViGEm.Client](https://github.com/nefarius/ViGEmBus)** by Nefarius Software Solutions — virtual DualShock 4.
- **[HidHide](https://github.com/nefarius/HidHide)** by Nefarius Software Solutions — hiding the physical controller from games.
- **[hidapi](https://github.com/libusb/hidapi)** by Alan Ott, Signal 11 Software and the libusb/hidapi contributors —
  native HID access (`LegionPad/Native/hidapi.dll`), used under its BSD-style license.
- **Cemuhook DSU protocol** by the Cemuhook author; **[DS4Windows](https://github.com/Ryochan7/DS4Windows)** and
  **[BetterJoy](https://github.com/Davidobot/BetterJoy)** were used as references to check LegionPad's DSU motion axes.

## Not included

- `SapientiaUsb.dll` is Lenovo's controller library (the one Legion Space uses). It is not part of this repository;
  `build.bat` downloads it from Handheld Companion's repository. Lenovo, Legion and Legion Go are trademarks of Lenovo.
  LegionPad is not affiliated with or endorsed by Lenovo or Sony.

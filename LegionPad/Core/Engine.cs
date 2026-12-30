using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace LegionPad.Core;

public enum AttachMode { Unknown, Attached, Detached }

/// <summary>
/// The 250 Hz loop: read the Legion pad (XInput + vendor HID) and the body IMU, detect
/// attached/detached, apply the button mapping, feed the virtual DS4 and the DSU slots.
/// </summary>
public sealed class Engine : IDisposable
{
    public const int RateHz = 250;
    private const double PeriodMs = 1000.0 / RateHz;
    private const int AttachDebounceMs = 300;
    private const int CalibrationMs = 2000;

    public AppSettings Settings { get; }

    private readonly XInputPad _xinput = new();
    private readonly LegionHid _hid = new();
    private readonly BodyImu _body = new();
    private readonly Ds4Output _ds4 = new();
    private readonly DsuServer _dsu = new();
    private readonly DeviceHider _hider = new();
    private readonly KeyboardOut _keys = new();

    private Thread? _thread;
    private volatile bool _running;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    // ---- attach detection ----
    private AttachMode _mode = AttachMode.Unknown;
    private AttachMode _candidate = AttachMode.Unknown;
    private long _candidateSinceMs;

    // ---- calibration ----
    private volatile bool _calibrating;
    private long _calibEndMs;
    private Vector3 _sumBody, _sumLeft, _sumRight;
    private int _calibSamples;

    // ---- hide bookkeeping ----
    private bool _hidWasOpen;
    private int _dsuPortInUse;
    private volatile bool _hideRequested;

    // ---- status for the UI (written by the loop, read by the UI) ----
    public AttachMode Mode => _mode;
    public LegionLink LeftLink { get; private set; }
    public LegionLink RightLink { get; private set; }
    public string ControllerStatus => _xinput.Connected
        ? $"Connected (XInput slot {_xinput.Slot + 1}) · {_hid.Status}"
        : "Waiting for Legion controller (XInput) · " + _hid.Status;
    public string Ds4Status => Settings.EmulateDs4 ? _ds4.Status : "Off";
    public string DsuStatus => _dsu.Running ? $"{_dsu.Status} · {_dsu.ClientCount} client(s)" : _dsu.Status;
    public string HideStatus => _hider.Status;
    public string BodyStatus => _body.Available ? "Available" : "Not found";
    public bool Calibrating => _calibrating;
    public string MotionSummary { get; private set; } = "";

    /// <summary>Raised on the loop thread when the attach mode changes.</summary>
    public event Action<AttachMode>? ModeChanged;

    public Engine(AppSettings settings)
    {
        Settings = settings;
        _ds4.Rumble += (large, small) => _xinput.Rumble(large, small);
        _hid.LinksChanged += () => _wakeRequested = true;
    }

    public void Start()
    {
        if (_running) return;
        _running = true;

        _hid.Start();
        _body.Start((uint)Math.Ceiling(PeriodMs));

        // v2.2: no touchpad-mode command any more (Legion Space keeps control of the touchpad mouse).
        _hid.SensorDataValue = Settings.GyroWakeValue is 1 or 2 ? Settings.GyroWakeValue : 1;
        _wakeRequested = true; // wake the controller gyros as soon as the pad is open
        if (LenovoGyroWake.CrashedLastTime())
        {
            Settings.WakeGyrosWithLenovoDll = false; // the raw HID wake commands still run
            Settings.Save();
        }

        DeviceHider.CleanupLeftovers(); // anything a crash/forced shutdown left hidden

        if (Settings.HideController)
            _hideRequested = true; // whitelist + cloak right away; re-runs when the pad (re)appears

        _thread = new Thread(Loop) { IsBackground = true, Name = "LegionPad loop", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    /// <summary>Re-apply HidHide now (also happens automatically when the controller appears).</summary>
    public void RequestHide() => _hideRequested = true;

    /// <summary>Send the gyro wake again now (also happens on start, reconnect and while the gyros are silent).</summary>
    public void WakeGyrosNow()
    {
        _wakeTries = 0;
        _wakeRequested = true;
    }

    /// <summary>Why output is paused right now, or "" when it isn't.</summary>
    public string PauseStatus { get; private set; } = "";
    public string ForegroundApp => _fgName;

    /// <summary>Everything the Diagnostics tab shows.</summary>
    public string Diagnostics()
    {
        LegionHidState h = _hid.Snapshot();
        return
            $"HID: {_hid.Status}   PID {_hid.ProductId:X4}   reports {_hid.ReportCount} (state {_hid.StateReports}, ignored {_hid.IgnoredReports})   reopens {_hid.ReopenCount}   shifted layout {_hid.Misaligned}\n" +
            $"Command interface: {_hid.CommandInterface}   last write {_hid.LastWriteResult} via {_hid.WriteMethod}   gyro-enable sent {_hid.GyroEnableCount}x\n" +
            $"Controller acks: gyro-enable {_hid.AckGyroEnable}, gyro-mode {_hid.AckGyroMode}, touchpad {_hid.AckTouchpad}   last {_hid.LastAck}\n" +
            $"Report log: {_hid.LastCaptureResult ?? "not recorded"}\n" +
            $"Motion-on command (2025 firmware) sent {_hid.NewWakeCount}x\n" +
            $"Legion Space wake: {LegionSpaceWake.Status}\n" +
            $"Lenovo gyro wake (SapientiaUsb.dll {(LenovoGyroWake.DllPresent ? "found" : "MISSING")}): {LenovoGyroWake.Status}   raw data value {_hid.SensorDataValue}\n" +
            $"Foreground app: {(_fgName.Length > 0 ? _fgName : "?")}   quick menu on screen: {(_menuVisible ? "yes" : "no")}   output paused: {(PauseStatus.Length > 0 ? PauseStatus : "no")}\n" +
            $"Legion L {_modL.State}  Legion R {_modR.State}   touchpad {(_lastTouch ? "touched" : "-")}\n" +
            $"Links raw: L={(byte)h.LeftLink} ({h.LeftLink})  R={(byte)h.RightLink} ({h.RightLink})   mode {_mode}\n" +
            $"Controller motion data: {(_hid.ImuStreaming ? "STREAMING" : "NONE - the controllers are not sending gyro (see README: enable gyro in Legion Space / restart)")}\n" +
            $"Left  gyro {h.LeftGyro.X,7:0.0} {h.LeftGyro.Y,7:0.0} {h.LeftGyro.Z,7:0.0}   accel {h.LeftAccel.X,5:0.00} {h.LeftAccel.Y,5:0.00} {h.LeftAccel.Z,5:0.00}\n" +
            $"Right gyro {h.RightGyro.X,7:0.0} {h.RightGyro.Y,7:0.0} {h.RightGyro.Z,7:0.0}   accel {h.RightAccel.X,5:0.00} {h.RightAccel.Y,5:0.00} {h.RightAccel.Z,5:0.00}\n" +
            $"XInput: {(_xinput.Connected ? "slot " + (_xinput.Slot + 1) : "none")}   body sensor: {BodyStatus}\n\n" +
            _hid.DiagnosticDump();
    }

    public void ResetControllersLikeHc() => _hid.RequestHcInit();

    /// <summary>Record 3 s of raw controller reports to a text file on the Desktop.</summary>
    public string RecordReportLog()
    {
        string path = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            $"LegionPad-reports-{DateTime.Now:HHmmss}.txt");
        _hid.StartCapture(path, 3);
        return path;
    }

    public void StartCalibration()
    {
        _sumBody = _sumLeft = _sumRight = Vector3.Zero;
        _calibSamples = 0;
        _calibEndMs = _clock.ElapsedMilliseconds + CalibrationMs;
        _calibrating = true;
    }

    public void Dispose()
    {
        _running = false;
        _thread?.Join(1000);

        _keys.ReleaseAll();
        _ds4.Dispose();
        _dsu.Dispose();
        _body.Dispose();
        _hid.Dispose();
        LenovoGyroWake.Shutdown();
        _hider.Unhide();
    }

    // ------------------------------------------------------------------ loop

    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);

    private void Loop()
    {
        timeBeginPeriod(1);
        try
        {
            double periodTicks = PeriodMs * Stopwatch.Frequency / 1000.0;
            double next = _clock.ElapsedTicks + periodTicks;
            long lastTicks = _clock.ElapsedTicks;

            while (_running)
            {
                // sleep coarse, then spin the last ~1.5 ms for an even 4 ms cadence
                while (true)
                {
                    double remainingMs = (next - _clock.ElapsedTicks) * 1000.0 / Stopwatch.Frequency;
                    if (remainingMs <= 0) break;
                    if (remainingMs > 1.5) Thread.Sleep(1); else Thread.SpinWait(50);
                }
                next += periodTicks;
                if (_clock.ElapsedTicks - next > periodTicks * 4)
                    next = _clock.ElapsedTicks + periodTicks; // fell far behind (sleep/resume): re-anchor

                long nowTicks = _clock.ElapsedTicks;
                float dt = (float)((nowTicks - lastTicks) / (double)Stopwatch.Frequency);
                lastTicks = nowTicks;

                try { Tick(dt); }
                catch (Exception ex) { Debug.WriteLine(ex); }
            }
        }
        finally
        {
            timeEndPeriod(1);
        }
    }

    private void Tick(float dt)
    {
        long nowMs = _clock.ElapsedMilliseconds;
        AppSettings s = Settings;

        ManageOutputs(s);

        bool haveXInput = _xinput.TryRead(nowMs, out XInputPad.XINPUT_GAMEPAD pad);
        LegionHidState hid = _hid.Snapshot();

        // ---- hide the physical pad as soon as it shows up (and on request) ----
        bool hidOpen = _hid.IsOpen;
        if (s.HideController && ((hidOpen && !_hidWasOpen) || _hideRequested))
        {
            _hideRequested = false;
            Task.Run(_hider.Hide); // HidHide calls can block; keep the loop smooth
        }
        else if (!s.HideController && _hideRequested)
        {
            _hideRequested = false;
            Task.Run(_hider.Unhide);
        }
        _hidWasOpen = hidOpen;

        // ---- attach / detach ----
        LeftLink = hid.Valid ? Sanitize(hid.LeftLink) : LegionLink.Offline;
        RightLink = hid.Valid ? Sanitize(hid.RightLink) : LegionLink.Offline;
        UpdateAttachMode(nowMs);
        ManageGyroWake(s, hid, nowMs);

        // ---- motion sources (bias-corrected) ----
        _body.Read(out Vector3 bodyGyroRaw, out Vector3 bodyAccelRaw);

        // accelerometer direction fixes, measured on the device:
        //   body (handheld mode): X and Y were inverted ; detached controllers: Y was inverted
        //   both: Z was inverted (standing on the grips, triggers up, must read Z = -1 like a real DS4)
        Vector3 bodyAccel = new(-bodyAccelRaw.X, -bodyAccelRaw.Y, -bodyAccelRaw.Z);
        Vector3 leftAccel = new(hid.LeftAccel.X, -hid.LeftAccel.Y, -hid.LeftAccel.Z);
        Vector3 rightAccel = new(hid.RightAccel.X, -hid.RightAccel.Y, -hid.RightAccel.Z);
        Vector3 leftGyroRaw = hid.LeftGyro, rightGyroRaw = hid.RightGyro;

        if (_calibrating) Calibrate(nowMs, bodyGyroRaw, leftGyroRaw, rightGyroRaw);

        Vector3 bodyGyro = Invert(bodyGyroRaw - ToVec(s.BodyBiasDs4), s.FlipBodyPitch, s.FlipBodyYaw, s.FlipBodyRoll);
        // v1.9: yaw and roll inversion found in testing is built in (same place the checkboxes applied it)
        Vector3 leftGyro = Invert(Invert(leftGyroRaw - ToVec(s.LeftBiasV2), false, true, true), s.FlipPadPitch, s.FlipPadYaw, s.FlipPadRoll);
        Vector3 rightGyro = Invert(Invert(rightGyroRaw - ToVec(s.RightBiasV2), false, true, true), s.FlipPadPitch, s.FlipPadYaw, s.FlipPadRoll);

        bool leftOn = hid.Valid && IsOnline(hid.LeftLink);
        bool rightOn = hid.Valid && IsOnline(hid.RightLink);
        bool useBody = _mode != AttachMode.Detached && _body.Available;

        // ---- DSU slots ----
        Span<DsuSlotFrame> slots = stackalloc DsuSlotFrame[4];
        ulong ts = (ulong)(_clock.Elapsed.Ticks / 10); // µs

        if (useBody)
        {
            // body sensor: BodyImu already returns DS4 axes (pitch, yaw, roll)
            slots[0] = new DsuSlotFrame { Connected = true, Gyro = bodyGyro, Accel = bodyAccel, TimestampUs = ts };
        }
        else
        {
            // v2.1: each controller slot carries the same frame the virtual DS4 gets (the one verified
            // against a real DS4), so Ryujinx sees what it would from a real DS4 through a DSU server.
            // Before, these slots used the controller frame before the DS4 axis exchange / accel fixes.
            if (leftOn)
                slots[0] = new DsuSlotFrame { Connected = true, Gyro = PadToDs4(leftGyro), Accel = PadToDs4(leftAccel), TimestampUs = ts };
            else if (rightOn)
                slots[0] = new DsuSlotFrame { Connected = true, Gyro = PadToDs4(rightGyro), Accel = PadToDs4(rightAccel), TimestampUs = ts };

            if (rightOn && _mode == AttachMode.Detached)
                slots[1] = new DsuSlotFrame { Connected = true, Gyro = PadToDs4(rightGyro), Accel = PadToDs4(rightAccel), TimestampUs = ts };
        }

        if (_dsu.Running)
        {
            _dsu.SetSlots(slots);
            _dsu.Pump();
        }

        // ---- motion for the virtual DS4 ----
        Vector3 dsGyro = Vector3.Zero, dsAccel = Vector3.Zero;
        if (useBody)
        {
            dsGyro = bodyGyro;
            dsAccel = bodyAccel;
        }
        else if (leftOn || rightOn)
        {
            bool right = s.DetachedDs4Gyro == GyroSide.Right ? rightOn : !leftOn;
            dsGyro = right ? rightGyro : leftGyro;
            dsAccel = right ? rightAccel : leftAccel;

            // Fixed controller->DS4 axis mapping. HC's "Auto" steering swapped yaw/roll only while
            // |accel.Z| > |accel.Y|; crossing that angle mid-motion flipped the axes and made the
            // virtual controller jump ~half a turn. The swapped mapping is the one that was correct
            // in normal use, so it is now applied always.
            // controller frame -> DS4: (x, -z, -y) gave yaw and roll the wrong way round in testing,
            // so the two are exchanged: (x, -y, -z)
            dsGyro = PadToDs4(dsGyro);
            dsAccel = PadToDs4(dsAccel);  // accel fixes already applied to leftAccel/rightAccel above
        }

        MotionSummary = $"gyro {dsGyro.X,6:0.0} {dsGyro.Y,6:0.0} {dsGyro.Z,6:0.0} °/s   accel {dsAccel.X,5:0.00} {dsAccel.Y,5:0.00} {dsAccel.Z,5:0.00} g";

        if (!haveXInput && !hid.Valid)
        {
            _keys.ReleaseAll();
            return;
        }

        // ---- physical buttons ----
        Span<bool> phys = stackalloc bool[PadButtonCount];
        ushort b = pad.wButtons;
        phys[(int)PadButton.A] = (b & XInputPad.A) != 0;
        phys[(int)PadButton.B] = (b & XInputPad.B) != 0;
        phys[(int)PadButton.X] = (b & XInputPad.X) != 0;
        phys[(int)PadButton.Y] = (b & XInputPad.Y) != 0;
        phys[(int)PadButton.LB] = (b & XInputPad.LEFT_SHOULDER) != 0;
        phys[(int)PadButton.RB] = (b & XInputPad.RIGHT_SHOULDER) != 0;
        phys[(int)PadButton.LT] = pad.bLeftTrigger >= 250;
        phys[(int)PadButton.RT] = pad.bRightTrigger >= 250;
        phys[(int)PadButton.LeftStick] = (b & XInputPad.LEFT_THUMB) != 0;
        phys[(int)PadButton.RightStick] = (b & XInputPad.RIGHT_THUMB) != 0;
        phys[(int)PadButton.View] = (b & XInputPad.BACK) != 0;
        phys[(int)PadButton.Menu] = (b & XInputPad.START) != 0;
        phys[(int)PadButton.DPadUp] = (b & XInputPad.DPAD_UP) != 0;
        phys[(int)PadButton.DPadDown] = (b & XInputPad.DPAD_DOWN) != 0;
        phys[(int)PadButton.DPadLeft] = (b & XInputPad.DPAD_LEFT) != 0;
        phys[(int)PadButton.DPadRight] = (b & XInputPad.DPAD_RIGHT) != 0;
        phys[(int)PadButton.LegionL] = hid.LegionL;
        phys[(int)PadButton.LegionR] = hid.LegionR;
        phys[(int)PadButton.Y1] = hid.Y1;
        phys[(int)PadButton.Y2] = hid.Y2;
        phys[(int)PadButton.Y3] = hid.Y3;
        phys[(int)PadButton.M1] = hid.M1;
        phys[(int)PadButton.M2] = hid.M2;
        phys[(int)PadButton.M3] = hid.M3;
        phys[(int)PadButton.ScrollClick] = hid.ScrollClick;
        phys[(int)PadButton.ScrollUp] = hid.ScrollUp;
        phys[(int)PadButton.ScrollDown] = hid.ScrollDown;
        phys[(int)PadButton.Page] = hid.Page;
        phys[(int)PadButton.Desktop] = hid.Desktop;
        phys[(int)PadButton.TouchpadTouch] = hid.Valid && hid.Touched;
        phys[(int)PadButton.TouchpadTap] = UpdateTap(hid, nowMs);
        _lastTouch = phys[(int)PadButton.TouchpadTouch];

        // ---- Legion Space friendliness: pause while it's on screen, swallow Legion L/R shortcuts ----
        UpdateForeground(s, nowMs);
        _hid.HoldGyroOn = _fgPaused || _menuVisible; // Legion Space in front: it turns motion off itself
        bool paused = false;
        if (s.PauseInLegionSpace && _fgPaused) { paused = true; PauseStatus = "Legion Space in front (" + _fgName + ")"; }
        else if (s.PauseInLegionSpace && s.PauseWhenQuickMenuVisible && _menuVisible) { paused = true; PauseStatus = "Legion Space quick menu open"; }
        else PauseStatus = "";
        ApplyGuards(s, phys, nowMs, paused);

        // ---- mapping ----
        var f = new Ds4Frame
        {
            L2 = pad.bLeftTrigger,
            R2 = pad.bRightTrigger,
            LX = pad.sThumbLX,
            LY = pad.sThumbLY,
            RX = pad.sThumbRX,
            RY = pad.sThumbRY,
            Gyro = dsGyro,
            Accel = dsAccel,
        };

        Dictionary<PadButton, ButtonBinding> bindings = s.Bindings; // UI swaps the whole dictionary
        Dictionary<int, bool> keyStates = _keyScratch;
        keyStates.Clear();

        for (int i = 0; i < PadButtonCount; i++)
        {
            if (!bindings.TryGetValue((PadButton)i, out ButtonBinding? bind)) continue;

            bool pressed = phys[i];
            switch (bind.Kind)
            {
                case TargetKind.DS4:
                    if (pressed)
                    {
                        ApplyDs4(ref f, bind.Ds4);
                        if (bind.Ds4Also is Ds4Button also) ApplyDs4(ref f, also); // combo output
                    }
                    break;
                case TargetKind.Keyboard:
                    if (bind.VirtualKey > 0)
                    {
                        foreach (int mod in bind.Mods.VirtualKeys())  // Ctrl/Shift/Alt/Win of a key combo
                            keyStates[mod] = (keyStates.TryGetValue(mod, out bool km) && km) || pressed;
                        keyStates[bind.VirtualKey] = (keyStates.TryGetValue(bind.VirtualKey, out bool k) && k) || pressed;
                    }
                    break;
            }
        }

        // press modifiers before the key, release the key before the modifiers
        foreach (var (vk, down) in keyStates) if (down && KeyModsExt.IsModifierKey(vk)) _keys.Set(vk, true);
        foreach (var (vk, down) in keyStates) if (down && !KeyModsExt.IsModifierKey(vk)) _keys.Set(vk, true);
        foreach (var (vk, down) in keyStates) if (!down && !KeyModsExt.IsModifierKey(vk)) _keys.Set(vk, false);
        foreach (var (vk, down) in keyStates) if (!down && KeyModsExt.IsModifierKey(vk)) _keys.Set(vk, false);
        _keys.ReleaseExcept(keyStates.Keys); // a key whose binding was just removed must not stay held

        if (paused)
        {
            // neutral controller while Legion Space has the input (motion keeps flowing)
            f.L2 = f.R2 = 0;
            f.LX = f.LY = f.RX = f.RY = 0;
        }

        // ---- gyro to right stick ----
        bool gyroStick = !paused &&
                         (s.GyroToStick == GyroStickMode.Always ||
                          (s.GyroToStick == GyroStickMode.WhileHolding && phys[(int)s.GyroToStickHoldButton]));
        if (gyroStick)
        {
            // DS4 frame: X = pitch, Y = yaw. 100 °/s at sensitivity 1.0 = full deflection.
            float k = s.GyroToStickSensitivity / 100f * short.MaxValue;
            float dx = -dsGyro.Y * k * (s.GyroToStickInvertX ? -1f : 1f);
            float dy = dsGyro.X * k * (s.GyroToStickInvertY ? -1f : 1f);
            f.RX = (short)Math.Clamp(f.RX + dx, short.MinValue, short.MaxValue);
            f.RY = (short)Math.Clamp(f.RY + dy, short.MinValue, short.MaxValue);
        }

        // ---- touchpad (right controller) -> DS4 touchpad ----
        if (!paused && hid.Touched && s.TouchpadToDs4)
        {
            f.Touching = true;
            f.TouchX = (ushort)Math.Clamp(hid.TouchX * 1919 / 1000, 0, 1919);
            f.TouchY = (ushort)Math.Clamp(hid.TouchY * 942 / 1000, 0, 942);
        }

        if (_ds4.Connected)
            _ds4.Submit(in f, dt);
    }


    // ------------------------------------------------------------------ gyro wake

    private volatile bool _wakeRequested;
    private long _nextWakeMs;
    private int _wakeTries;
    private int _wakeValueSent;
    private long _imuSilentSinceMs = -1;

    /// <summary>
    /// The controllers only stream gyro data after Legion Space switches it on. Do the same with
    /// Lenovo's DLL: on start, on every reconnect/attach/detach, and again while an online
    /// controller (attached or detached) keeps sending all-zero motion. Tries value 1 and 2 in turn
    /// and remembers the one that worked.
    /// </summary>
    private void ManageGyroWake(AppSettings s, in LegionHidState hid, long now)
    {
        bool leftDead = hid.Valid && IsOnline(hid.LeftLink) && hid.LeftGyro == Vector3.Zero && hid.LeftAccel == Vector3.Zero;
        bool rightDead = hid.Valid && IsOnline(hid.RightLink) && hid.RightGyro == Vector3.Zero && hid.RightAccel == Vector3.Zero;
        bool anyOnline = hid.Valid && (IsOnline(hid.LeftLink) || IsOnline(hid.RightLink));
        bool silent = leftDead || rightDead;

        if (silent)
        {
            if (_imuSilentSinceMs < 0) _imuSilentSinceMs = now;
        }
        else
        {
            if (anyOnline && _wakeValueSent != 0 && _imuSilentSinceMs >= 0)
            {
                // the gyros just started streaming after a wake: keep that value for next time
                if (s.GyroWakeValue != _wakeValueSent)
                {
                    s.GyroWakeValue = _wakeValueSent;
                    s.Save();
                }
                _hid.SensorDataValue = _wakeValueSent;
            }
            _imuSilentSinceMs = -1;
            if (anyOnline) { _wakeTries = 0; _lsTries = 0; }
        }

        _gyrosStreaming = anyOnline && !silent;
        // did closing Legion Space switch the gyros off again? then leave it open next time
        long closedAt = LegionSpaceWake.ClosedAtTicks;
        if (_lsWokeThem && closedAt != 0)
        {
            long sinceClose = (Environment.TickCount64 - closedAt);
            if (silent && sinceClose > 2000 && sinceClose < 15000) { _lsKeepOpen = true; _lsWokeThem = false; }
            else if (sinceClose >= 15000) _lsWokeThem = false;
        }

        // fallback: open Legion Space (the only thing known to wake them) when our own wake didn't
        if (s.WakeWithLegionSpace && silent && now - _imuSilentSinceMs > 15000 &&
            now >= _nextLsWakeMs && _lsTries < 3 && !LegionSpaceWake.Running)
        {
            _lsTries++;
            _nextLsWakeMs = now + 60000;
            bool close = s.CloseLegionSpaceAfterWake && !_lsKeepOpen;
            LegionSpaceWake.WakeAsync(s.LegionSpacePath, () => _gyrosStreaming, close);
            _lsWokeThem = close;
        }

        if (!s.WakeGyrosWithLenovoDll || !_hid.IsOpen) return;

        if (_wakeRequested)
        {
            _wakeRequested = false;
            _wakeTries = 0;
            SendWake(s.GyroWakeValue is 1 or 2 ? s.GyroWakeValue : 1);
            _nextWakeMs = now + 2500;
            return;
        }

        if (silent && now - _imuSilentSinceMs > 1500 && now >= _nextWakeMs && _wakeTries < 12)
        {
            _wakeTries++;
            int first = s.GyroWakeValue is 1 or 2 ? s.GyroWakeValue : 1;
            SendWake(_wakeTries % 2 == 1 ? 3 - first : first); // alternate 1 / 2
            _nextWakeMs = now + 3000;
        }
    }

    private volatile bool _gyrosStreaming;
    private long _nextLsWakeMs;
    private int _lsTries;
    private bool _lsKeepOpen, _lsWokeThem;

    private void SendWake(int value)
    {
        _wakeValueSent = value;
        _hid.SensorDataValue = value;   // the raw retries in LegionHid use the same value
        LenovoGyroWake.WakeAsync(value);
    }

    // ------------------------------------------------------------------ touchpad tap

    private long _touchDownMs = -1;
    private int _touchX0, _touchY0;
    private bool _touchMoved, _lastTouch;
    private long _tapPulseUntilMs;

    /// <summary>A short touch that barely moved = a tap: reported as an 80 ms press after the finger lifts.</summary>
    private bool UpdateTap(in LegionHidState h, long now)
    {
        bool touched = h.Valid && h.Touched;
        if (touched)
        {
            if (_touchDownMs < 0)
            {
                _touchDownMs = now;
                _touchX0 = h.TouchX;
                _touchY0 = h.TouchY;
                _touchMoved = false;
            }
            else if (Math.Abs(h.TouchX - _touchX0) > 60 || Math.Abs(h.TouchY - _touchY0) > 60)
            {
                _touchMoved = true;
            }
        }
        else if (_touchDownMs >= 0)
        {
            if (now - _touchDownMs <= 220 && !_touchMoved)
                _tapPulseUntilMs = now + 80;
            _touchDownMs = -1;
        }
        return now < _tapPulseUntilMs;
    }

    // ------------------------------------------------------------------ Legion Space pause

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hWnd, int attr, out int value, int size);
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }

    private const string QuickMenuProcess = "LegionSettingMenu";

    private long _nextFgMs, _nextMenuPidMs;
    private uint _fgPid;
    private string _fgName = "";
    private bool _fgPaused, _menuVisible;
    private readonly HashSet<uint> _menuPids = new();
    private EnumWindowsProc? _enumCb;
    private bool _enumFound;

    private void UpdateForeground(AppSettings s, long now)
    {
        if (now < _nextFgMs) return;
        _nextFgMs = now + 200;

        IntPtr h = GetForegroundWindow();
        uint pid = 0;
        if (h != IntPtr.Zero) GetWindowThreadProcessId(h, out pid);
        if (pid != _fgPid)
        {
            _fgPid = pid;
            try { using var p = Process.GetProcessById((int)pid); _fgName = p.ProcessName; }
            catch { _fgName = ""; }
        }

        bool match = false;
        foreach (string n in s.PauseProcesses)
            if (string.Equals(n, _fgName, StringComparison.OrdinalIgnoreCase)) { match = true; break; }
        _fgPaused = match;

        // the quick menu may show on top without taking focus: look for a visible window of its process
        if (!s.PauseInLegionSpace || !s.PauseWhenQuickMenuVisible) { _menuVisible = false; return; }

        if (now >= _nextMenuPidMs)
        {
            _nextMenuPidMs = now + 2000;
            _menuPids.Clear();
            try
            {
                foreach (Process p in Process.GetProcessesByName(QuickMenuProcess))
                    using (p) _menuPids.Add((uint)p.Id);
            }
            catch { }
        }

        if (_menuPids.Count == 0) { _menuVisible = false; return; }

        _enumFound = false;
        if (_enumCb is null) _enumCb = (hWnd, _) =>
        {
            GetWindowThreadProcessId(hWnd, out uint wp);
            if (!_menuPids.Contains(wp) || !IsWindowVisible(hWnd) || IsIconic(hWnd)) return true;
            if (DwmGetWindowAttribute(hWnd, 14 /* DWMWA_CLOAKED */, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
            if (!GetWindowRect(hWnd, out RECT r) || r.Right - r.Left < 100 || r.Bottom - r.Top < 100) return true;
            _enumFound = true;
            return false; // stop
        };
        EnumWindows(_enumCb, IntPtr.Zero);
        _menuVisible = _enumFound;
    }

    // ------------------------------------------------------------------ Legion L/R shortcut guard

    private enum LegionState { Idle, Pending, Held, Chord }

    private sealed class LegionMod
    {
        public LegionState State;
        public long SinceMs;
        public long PulseUntilMs;
    }

    private const int LegionTapPulseMs = 100;
    private readonly LegionMod _modL = new(), _modR = new();
    private bool[] _latched = Array.Empty<bool>();
    private bool[] _prevPhys = Array.Empty<bool>();

    /// <summary>
    /// Legion L/R are Legion Space's shortcut keys (Legion L + B = virtual keyboard, ...).
    ///  - Legion button pressed and released alone      -> its mapping gets a short tap (e.g. PS)
    ///  - Legion button held alone for LegionHoldMs     -> its mapping is held until release
    ///  - another button pressed while a Legion button is down -> shortcut: neither reaches the game
    ///    (the other button stays swallowed until it's released)
    /// While paused for Legion Space, every held button is swallowed until released, so the press
    /// that closes the menu doesn't land in the game.
    /// </summary>
    private void ApplyGuards(AppSettings s, Span<bool> phys, long now, bool paused)
    {
        int n = phys.Length;
        if (_latched.Length != n) { _latched = new bool[n]; _prevPhys = new bool[n]; }

        int iL = (int)PadButton.LegionL, iR = (int)PadButton.LegionR;
        bool guard = s.LegionShortcutGuard;
        bool newOtherL = false, newOtherR = false;

        for (int i = 0; i < n; i++)
        {
            bool newly = phys[i] && !_prevPhys[i];
            if (!newly) continue;
            if (i != iL && phys[iL]) newOtherL = true;
            if (i != iR && phys[iR]) newOtherR = true;
            if (guard && i != iL && i != iR && (phys[iL] || phys[iR]))
                _latched[i] = true;
        }

        for (int i = 0; i < n; i++) _prevPhys[i] = phys[i];

        bool outL = StepLegion(_modL, phys[iL], newOtherL, now, guard, s.LegionHoldMs);
        bool outR = StepLegion(_modR, phys[iR], newOtherR, now, guard, s.LegionHoldMs);

        if (paused)
        {
            for (int i = 0; i < n; i++) if (phys[i]) _latched[i] = true;
            if (_modL.State != LegionState.Idle) _modL.State = LegionState.Chord;
            if (_modR.State != LegionState.Idle) _modR.State = LegionState.Chord;
            _modL.PulseUntilMs = _modR.PulseUntilMs = 0;
            outL = outR = false;
        }

        for (int i = 0; i < n; i++)
        {
            if (i == iL || i == iR) continue;
            if (!phys[i]) _latched[i] = false;
            else if (_latched[i]) phys[i] = false;
        }

        if (paused) { _latched[iL] = phys[iL]; _latched[iR] = phys[iR]; }
        phys[iL] = outL;
        phys[iR] = outR;
    }

    private static bool StepLegion(LegionMod m, bool down, bool otherNew, long now, bool guard, int holdMs)
    {
        if (!guard)
        {
            m.State = LegionState.Idle;
            return down;
        }

        switch (m.State)
        {
            case LegionState.Idle:
                if (down)
                {
                    m.State = otherNew ? LegionState.Chord : LegionState.Pending;
                    m.SinceMs = now;
                }
                break;
            case LegionState.Pending:
                if (!down) { m.State = LegionState.Idle; m.PulseUntilMs = now + LegionTapPulseMs; }
                else if (otherNew) m.State = LegionState.Chord;
                else if (now - m.SinceMs >= Math.Max(100, holdMs)) m.State = LegionState.Held;
                break;
            case LegionState.Held:
                if (!down) m.State = LegionState.Idle;
                else if (otherNew) m.State = LegionState.Chord;
                break;
            case LegionState.Chord:
                if (!down) m.State = LegionState.Idle;
                break;
        }

        return m.State == LegionState.Held || now < m.PulseUntilMs;
    }

    private readonly Dictionary<int, bool> _keyScratch = new();
    private long _nextDs4AttemptMs;
    private static readonly int PadButtonCount = Enum.GetValues<PadButton>().Length;

    private static void ApplyDs4(ref Ds4Frame f, Ds4Button t)
    {
        switch (t)
        {
            case Ds4Button.Cross: f.Cross = true; break;
            case Ds4Button.Circle: f.Circle = true; break;
            case Ds4Button.Square: f.Square = true; break;
            case Ds4Button.Triangle: f.Triangle = true; break;
            case Ds4Button.L1: f.L1 = true; break;
            case Ds4Button.R1: f.R1 = true; break;
            case Ds4Button.L2: f.L2Digital = true; break;
            case Ds4Button.R2: f.R2Digital = true; break;
            case Ds4Button.L3: f.L3 = true; break;
            case Ds4Button.R3: f.R3 = true; break;
            case Ds4Button.Share: f.Share = true; break;
            case Ds4Button.Options: f.Options = true; break;
            case Ds4Button.PS: f.PS = true; break;
            case Ds4Button.TouchpadClick: f.TouchClick = true; break;
            case Ds4Button.DPadUp: f.Up = true; break;
            case Ds4Button.DPadDown: f.Down = true; break;
            case Ds4Button.DPadLeft: f.Left = true; break;
            case Ds4Button.DPadRight: f.Right = true; break;
        }
    }

    /// <summary>Connect/disconnect the DS4 and DSU server to match the settings (runs on the loop thread).</summary>
    private void ManageOutputs(AppSettings s)
    {
        long nowMs = _clock.ElapsedMilliseconds;
        if (s.EmulateDs4 && !_ds4.Connected && _xinput.Connected && nowMs >= _nextDs4AttemptMs)
        {
            if (!_ds4.Connect())
                _nextDs4AttemptMs = nowMs + 3000; // driver missing etc.: don't hammer ViGEm
        }
        else if (!s.EmulateDs4 && _ds4.Connected)
            _ds4.Disconnect();

        if (s.DsuEnabled && (!_dsu.Running || _dsuPortInUse != s.DsuPort))
        {
            if (_dsu.Running) _dsu.Stop();
            if (_dsuPortInUse != s.DsuPort || _dsu.Status == "Off")
            {
                _dsuPortInUse = s.DsuPort;
                _dsu.Start(s.DsuPort);
            }
        }
        else if (!s.DsuEnabled && _dsu.Running)
        {
            _dsu.Stop();
        }
    }

    private void UpdateAttachMode(long nowMs)
    {
        // Decide only on clear evidence; anything else keeps the current mode so a dropped or
        // odd report can't flip it (that was the attached/detached flicker):
        //   any side Wireless (3)  -> Detached
        //   both sides Wired (2)   -> Attached
        //   otherwise (Offline / Unknown / no report) -> no change
        AttachMode observed;
        if (LeftLink == LegionLink.Wireless || RightLink == LegionLink.Wireless)
            observed = AttachMode.Detached;
        else if (LeftLink == LegionLink.Wired && RightLink == LegionLink.Wired)
            observed = AttachMode.Attached;
        else if (_mode == AttachMode.Unknown && !_hid.IsOpen && nowMs > 3000)
            observed = AttachMode.Attached; // no controller at all after startup: the body is what moves
        else
        {
            _candidate = _mode;
            return;
        }

        if (observed != _candidate)
        {
            _candidate = observed;
            _candidateSinceMs = nowMs;
            return;
        }

        if (observed == _mode || nowMs - _candidateSinceMs < AttachDebounceMs)
            return;

        _mode = observed;
        ModeChanged?.Invoke(observed);
    }

    private void Calibrate(long nowMs, Vector3 body, Vector3 left, Vector3 right)
    {
        _sumBody += body;
        _sumLeft += left;
        _sumRight += right;
        _calibSamples++;

        if (nowMs < _calibEndMs) return;

        if (_calibSamples > 0)
        {
            Settings.BodyBiasDs4 = ToBias(_sumBody / _calibSamples);
            Settings.LeftBiasV2 = ToBias(_sumLeft / _calibSamples);
            Settings.RightBiasV2 = ToBias(_sumRight / _calibSamples);
            Settings.Save();
        }

        _calibrating = false;
    }

    private static bool IsOnline(LegionLink l) => l is LegionLink.Wired or LegionLink.Wireless;

    // a byte outside 0..3 means this report isn't the input report we know: treat as no information
    private static LegionLink Sanitize(LegionLink l) => (byte)l <= 3 ? l : LegionLink.Unknown;

    // Handheld Companion MotionManager.SwapYawRoll
    private static Vector3 SwapYawRoll(Vector3 v) => new(v.X, -v.Z, -v.Y);

    private static Vector3 ToVec(GyroBias b) => new(b.X, b.Y, b.Z);

    /// <summary>Controller frame -> DS4 frame (same mapping for the virtual DS4 and the DSU slots).</summary>
    private static Vector3 PadToDs4(Vector3 v) => new(v.X, -v.Y, -v.Z);

    private static Vector3 Invert(Vector3 v, bool pitch, bool yaw, bool roll) =>
        new(pitch ? -v.X : v.X, yaw ? -v.Y : v.Y, roll ? -v.Z : v.Z);
    private static GyroBias ToBias(Vector3 v) => new() { X = v.X, Y = v.Y, Z = v.Z };
}

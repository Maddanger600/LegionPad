using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

namespace LegionPad.Core;

/// <summary>Per-side link state from report bytes 12/13 (same meaning as Handheld Companion).</summary>
public enum LegionLink : byte
{
    Offline = 0,
    Unknown = 1,
    Wired = 2,      // clipped to the handheld
    Wireless = 3,   // detached, using the 2.4 GHz link
}

/// <summary>One decoded Legion vendor report: extra buttons, touchpad, both controller IMUs, link state.</summary>
public struct LegionHidState
{
    public bool Valid;
    public LegionLink LeftLink, RightLink;

    public bool LegionL, LegionR;
    public bool Y1, Y2, Y3, M1, M2, M3;
    public bool ScrollClick, ScrollUp, ScrollDown;
    public bool Page, Desktop;

    public bool Touched;
    public ushort TouchX, TouchY;   // 0..1000 on both axes

    /// <summary>Gyro in °/s, accel in g, already in Handheld Companion's controller frame.</summary>
    public Vector3 LeftGyro, LeftAccel, RightGyro, RightAccel;
}

/// <summary>
/// Reads the Legion Go controller vendor HID interface (the 64-byte report) on its own thread.
/// Byte offsets and axis conversions are copied from Handheld Companion 0.29.3.1
/// (Controllers/Lenovo/LegionController.cs), which reads the same report through the same hidapi.dll.
/// </summary>
public sealed class LegionHid : IDisposable
{
    public const ushort Vid = 0x17EF;

    // Legion Go controller PIDs (Devices/Lenovo/LegionGoTablet.cs)
    public static readonly ushort[] Pids =
    [
        0x6182, 0x6183, 0x6184, 0x6185,   // xinput / dinput / dual_dinput / fps
        0x61EB, 0x61EC, 0x61ED, 0x61EE,   // same modes, 2025 firmware
    ];

    private const int ReportLength = 64;

    // offsets (LegionController.cs); the first group shifts by -2 on a misaligned report
    private int FRONT_IDX = 18, BACK_IDX = 20, EXTRA_IDX = 21, TOUCH_IDX = 26;
    private int LSTATE_IDX = 12, RSTATE_IDX = 13;
    // In the shifted layout every field moves by -2. Verified from a recorded log (PID 61EB):
    // links at 10/11, scroll idle 0x80 at 23, touchpad at 24..27. HC only shifted some of them.
    private int SCROLL_IDX = 25;
    private int LACC_IDX = 35, LGYRO_IDX = 41;
    private int RACC_IDX = 48, RGYRO_IDX = 54;

    private IntPtr _dev = IntPtr.Zero;

    // command interface (usage page 0xFFA0 / usage 0x0001, HC's hidFilters) used to switch the controller IMUs on
    private IntPtr _cmd = IntPtr.Zero;
    private int _cmdLen;
    private string? _cmdPath;
    private const int LeftJoyconIndex = 3, RightJoyconIndex = 4;   // LegionGoTablet.cs
    private bool _gyroEnableNeeded;
    private long _lastGyroEnableMs = -100000;
    private long _leftZeroSinceMs = -1, _rightZeroSinceMs = -1;
    private LegionLink _prevLeft, _prevRight;
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private Thread? _thread;
    private volatile bool _running;
    private bool _alignmentChecked;

    private readonly object _stateLock = new();
    private LegionHidState _state;

    // ---- diagnostics (shown on the Diagnostics tab) ----
    private readonly byte[] _lastRaw = new byte[ReportLength];
    private readonly int[] _reportIds = new int[256];
    public long ReportCount { get; private set; }
    public int ReopenCount { get; private set; }
    public int LastWriteResult { get; private set; } = int.MinValue;
    public string CommandInterface { get; private set; } = "not opened";
    public string WriteMethod { get; private set; } = "none yet";
    public bool Misaligned { get; private set; }

    /// <summary>Last raw report as hex, plus how often each first byte (report ID) was seen.</summary>
    public string DiagnosticDump()
    {
        lock (_stateLock)
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < ReportLength; i++)
            {
                if (i % 16 == 0) sb.Append($"{i,2}: ");
                sb.Append(_lastRaw[i].ToString("X2")).Append(i % 16 == 15 ? "\n" : " ");
            }
            sb.Append("first-byte counts: ");
            for (int id = 0; id < 256; id++)
                if (_reportIds[id] > 0) sb.Append($"{id:X2}x{_reportIds[id]} ");
            return sb.ToString();
        }
    }

    // ---- touchpad passthrough (applied on the HID thread) ----
    // value sent in 05 06 6B 02 04 <v> 01. HC calls SetPassthrough(false) = 0x00 on exit to "restore default
    // touchpad behavior", so 0x00 = Windows mouse, 0x01 = touch goes to the app only (cursor off).
    /// <summary>
    /// Value sent in the raw 6A 07 (sensor data on/off) command. Handheld Companion used 2;
    /// the Engine switches this to whichever value actually woke the gyros (1 or 2).
    /// </summary>
    public volatile int SensorDataValue = 2;

    /// <summary>Raised on the reader thread when the controllers (re)appear or their links change.</summary>
    public event Action? LinksChanged;

    private volatile bool _hcInitRequested;

    /// <summary>
    /// Send Handheld Companion's full controller init (its "ControllerFactoryReset" + gyro enable),
    /// which HC runs every time it starts. Opt-in because it resets controller settings Legion Space made.
    /// </summary>
    public void RequestHcInit() => _hcInitRequested = true;

    // v2.2: LegionPad no longer sends the touchpad-mode command (6B 02) at all, so the touchpad's
    // mouse setting stays whatever Legion Space set it to.

    // ---- motion reader on the FFA0/0001 collection ----
    // Handheld Daemon (hhd-dev/hhd, device/legion_go/tablet/const.py) reads the controllers from the
    // FFA0/0001 collection; its state report has ID 0x74 and carries both IMUs at bytes 34..59.
    // The first 64-byte collection (report ID 0x04, what HC reads) never contains IMU data on this
    // firmware - confirmed by the recorded logs. So motion comes from here.
    private Thread? _imuThread;
    private volatile bool _imuRunning;
    private readonly object _imuLock = new();
    private Vector3 _imuLG, _imuLA, _imuRG, _imuRA;
    private long _imuMs = -1;
    public long ImuReports { get; private set; }
    public long OtherCmdReports { get; private set; }

    private void StartImuReader()
    {
        if (_cmd == IntPtr.Zero || _cmd == _dev || _imuRunning) return;
        _imuRunning = true;
        _imuThread = new Thread(ImuLoop) { IsBackground = true, Name = "Legion IMU", Priority = ThreadPriority.Highest };
        _imuThread.Start();
    }

    private void StopImuReader()
    {
        _imuRunning = false;
        _imuThread?.Join(500);
        _imuThread = null;
    }

    private void ImuLoop()
    {
        byte[] b = new byte[ReportLength];
        IntPtr h = _cmd;
        while (_imuRunning)
        {
            int n;
            try { n = HidApi.hid_read_timeout(h, b, (UIntPtr)ReportLength, 100); }
            catch { n = -1; }
            if (n < 0) break;
            if (n == 0) continue;

            CaptureReport(b, 'B');

            if (b[0] != 0x74)
            {
                OtherCmdReports++;
                continue;
            }
            ImuReports++;

            // same offsets/conversion as HC LegionController.Tick and hhd's 0x74 map
            const float A = 4.0f / short.MaxValue, G = 2000.0f / short.MaxValue;
            var la = new Vector3(S16(b, 35) * -A, S16(b, 39) * -A, S16(b, 37) * -A);
            var lg = new Vector3(S16(b, 41) * -G, S16(b, 45) * -G, S16(b, 43) * -G);
            var ra = new Vector3(S16(b, 50) * -A, S16(b, 52) * -A, S16(b, 48) * A);
            var rg = new Vector3(S16(b, 56) * -G, S16(b, 58) * -G, S16(b, 54) * G);

            bool any = false;
            for (int i = 35; i < 60; i++) if (b[i] != 0) { any = true; break; }

            lock (_imuLock)
            {
                _imuLA = la; _imuLG = lg; _imuRA = ra; _imuRG = rg;
                if (any) _imuMs = _clock.ElapsedMilliseconds;
            }
        }
        _imuRunning = false;
    }

    public ushort ProductId { get; private set; }
    public bool IsOpen => _dev != IntPtr.Zero;
    public string? Status { get; private set; } = "Not started";

    public LegionHidState Snapshot()
    {
        lock (_stateLock) return _state;
    }

    public void Start()
    {
        if (_running) return;
        _running = true;
        try { HidApi.hid_init(); } catch (DllNotFoundException) { Status = "hidapi.dll missing"; }
        _thread = new Thread(Loop) { IsBackground = true, Name = "Legion HID", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    public void Dispose()
    {
        _running = false;
        _thread?.Join(500);
        Close();
    }

    private void Loop()
    {
        byte[] buf = new byte[ReportLength];

        while (_running)
        {
            if (_dev == IntPtr.Zero && !TryOpen())
            {
                lock (_stateLock) _state = default;
                Thread.Sleep(1000); // hot-plug: retry once a second
                continue;
            }

            int n;
            try { n = HidApi.hid_read_timeout(_dev, buf, (UIntPtr)ReportLength, 100); }
            catch { n = -1; }

            if (n < 0)
            {
                Status = "Controller disconnected";
                ReopenCount++;
                Close();
                continue;
            }
            if (n == 0)
                continue; // timeout, keep last state

            Decode(buf);
        }
    }

    private bool TryOpen()
    {
        try
        {
            foreach (ushort pid in Pids)
            {
                IntPtr list = HidApi.hid_enumerate(Vid, pid);
                try
                {
                    for (IntPtr p = list; p != IntPtr.Zero;)
                    {
                        var info = Marshal.PtrToStructure<HidApi.HidDeviceInfo>(p);
                        string? path = Marshal.PtrToStringAnsi(info.path);

                        // Handheld Companion opens the interface whose input report is exactly 64 bytes
                        if (path is not null && HidApi.GetInputReportLength(path) == ReportLength)
                        {
                            IntPtr dev = HidApi.hid_open_path(path);
                            if (dev != IntPtr.Zero)
                            {
                                _dev = dev;
                                ProductId = pid;
                                _alignmentChecked = false;
                                OpenCommandInterface(pid);
                                // second reader not needed: your logs show the FFA0 channel delivers the
                                // very same 0x04 reports (A and B identical), which Decode already handles
                                _gyroEnableNeeded = true;
                                Status = $"Connected (PID {pid:X4})";
                                return true;
                            }
                        }

                        p = info.next;
                    }
                }
                finally
                {
                    HidApi.hid_free_enumeration(list);
                }
            }
        }
        catch (DllNotFoundException)
        {
            Status = "hidapi.dll missing next to LegionPad.exe";
            _running = false;
            return false;
        }

        Status = "Legion controller not found";
        return false;
    }

    private void Close()
    {
        StopImuReader();

        if (_cmd != IntPtr.Zero && _cmd != _dev)
        {
            try { HidApi.hid_close(_cmd); } catch { }
        }
        _cmd = IntPtr.Zero;

        if (_dev != IntPtr.Zero)
        {
            try { HidApi.hid_close(_dev); } catch { }
            _dev = IntPtr.Zero;
        }
    }

    private void OpenCommandInterface(ushort pid)
    {
        _cmd = IntPtr.Zero;
        IntPtr list = HidApi.hid_enumerate(Vid, pid);
        try
        {
            for (IntPtr p = list; p != IntPtr.Zero;)
            {
                var info = Marshal.PtrToStructure<HidApi.HidDeviceInfo>(p);
                if (info.usage_page == 0xFFA0 && info.usage == 0x0001)
                {
                    string? path = Marshal.PtrToStringAnsi(info.path);
                    if (path is not null)
                    {
                        IntPtr h = HidApi.hid_open_path(path);
                        if (h != IntPtr.Zero)
                        {
                            _cmd = h;
                            _cmdPath = path;
                            _cmdLen = HidApi.GetOutputReportLength(path);
                            CommandInterface = $"FFA0/0001, output report {_cmdLen} bytes";
                            return;
                        }
                    }
                }
                p = info.next;
            }
        }
        finally
        {
            HidApi.hid_free_enumeration(list);

            // no separate command collection exposed: try the input interface itself
            if (_cmd == IntPtr.Zero)
            {
                _cmd = _dev;
                _cmdPath = null;
                _cmdLen = ReportLength;
                CommandInterface = "FFA0/0001 not found - using the input interface";
            }
        }
    }

    /// <summary>
    /// The controllers only stream IMU data after being told to. Same commands Handheld Companion
    /// sends in LegionGoTablet.Device_Inserted (EnableControllerGyro): enable + high-quality, per side.
    /// HC's factory-reset command is deliberately NOT sent (it would wipe Legion Space's settings).
    /// </summary>
    /// <summary>
    /// Set while Legion Space is in front: it switches the gyros off on purpose then, so don't fight it.
    /// </summary>
    public volatile bool HoldGyroOn;

    private void EnableControllerGyros()
    {
        if (_cmd == IntPtr.Zero) return;

        foreach (int idx in new[] { LeftJoyconIndex, RightJoyconIndex })
        {
            Write(new byte[] { 0x05, 0x06, 0x6A, 0x02, (byte)idx, 0x01, 0x01 }); // enable
            Write(new byte[] { 0x05, 0x06, 0x6A, 0x07, (byte)idx, (byte)SensorDataValue, 0x01 }); // sensor data on
        }

        if (!HoldGyroOn)
        {
            // 2025 firmware, captured from Legion Space (USBPcap): this is what it sends when you
            // leave its window, and each controller's motion data starts ~10 ms after "04 10 <side> 01".
            // Legion Space sends "04 10 <side> 02" (motion off) while its own window is in front.
            Write(new byte[] { 0x05, 0x00, 0x04, 0x12, 0x00, 0x02 });
            Write(new byte[] { 0x05, 0x00, 0x04, 0x10, (byte)LeftJoyconIndex, 0x01 });   // left motion on
            Write(new byte[] { 0x05, 0x00, 0x04, 0x10, (byte)RightJoyconIndex, 0x01 });  // right motion on
            Write(new byte[] { 0x05, 0x00, 0x04, 0x0F, 0x00, 0x01 });
            NewWakeCount++;
        }

        _lastGyroEnableMs = _clock.ElapsedMilliseconds;
        GyroEnableCount++;
    }

    public int GyroEnableCount { get; private set; }
    public int NewWakeCount { get; private set; }
    private long[] _retryAt = System.Array.Empty<long>();
    private int _retryIdx;

    // acknowledgements the controller sends back (report 04 06 <cmd> <sub> ...), for Diagnostics
    public int AckGyroEnable { get; private set; }   // 6A 02
    public int AckGyroMode { get; private set; }     // 6A 07
    public int AckTouchpad { get; private set; }     // 6B 02
    public string LastAck { get; private set; } = "none";

    private void Write(byte[] cmd)
    {
        // pad to the interface's output report length (first byte = report ID 0x05)
        int len = Math.Max(_cmdLen, cmd.Length);
        byte[] buf = new byte[len];
        Array.Copy(cmd, buf, cmd.Length);
        // 1) hidapi, like before
        try { LastWriteResult = HidApi.hid_write(_cmd, buf, (UIntPtr)buf.Length); }
        catch { LastWriteResult = -2; }
        if (LastWriteResult > 0) { WriteMethod = "hid_write"; return; }

        // 2) plain WriteFile on our own handle (what HC's HidLibrary does), 3) HidD_SetOutputReport
        if (_cmdPath is not null)
        {
            if (HidApi.WriteOutputReport(_cmdPath, buf, out string how))
            {
                LastWriteResult = buf.Length;
                WriteMethod = how;
                return;
            }
            WriteMethod = "all write methods failed: " + how;
        }
    }

    /// <summary>(Re)enable the IMUs on open, on attach/detach changes, and if an online side reports nothing.</summary>
    private void MaintainGyro(in LegionHidState s)
    {
        long now = _clock.ElapsedMilliseconds;

        if (s.LeftLink != _prevLeft || s.RightLink != _prevRight)
        {
            _prevLeft = s.LeftLink;
            _prevRight = s.RightLink;
            _gyroEnableNeeded = true;
            try { LinksChanged?.Invoke(); } catch { }
        }

        bool leftDead = IsOnline(s.LeftLink) && s.LeftGyro == Vector3.Zero && s.LeftAccel == Vector3.Zero;
        bool rightDead = IsOnline(s.RightLink) && s.RightGyro == Vector3.Zero && s.RightAccel == Vector3.Zero;
        _leftZeroSinceMs = leftDead ? (_leftZeroSinceMs < 0 ? now : _leftZeroSinceMs) : -1;
        _rightZeroSinceMs = rightDead ? (_rightZeroSinceMs < 0 ? now : _rightZeroSinceMs) : -1;

        bool silent = (_leftZeroSinceMs >= 0 && now - _leftZeroSinceMs > 1500) ||
                      (_rightZeroSinceMs >= 0 && now - _rightZeroSinceMs > 1500);

        if (_hcInitRequested && _cmd != IntPtr.Zero)
        {
            _hcInitRequested = false;
            // LegionGoTablet.ControllerFactoryReset (report ID 0x04), then gyro enable again
            for (byte i = 1; i <= 4; i++)
                Write(new byte[] { 0x04, 0x05, 0x05, 0x01, 0x01, i, 0x01 });
            Thread.Sleep(300);
            _gyroEnableNeeded = true;
            _alignVote = 0; // the report layout may change after the reset
        }

        if (_gyroEnableNeeded)
        {
            // controllers (re)connected: wireless pads need a moment after the link comes up,
            // so send now and again at +0.5 s, +1.5 s and +3 s
            _gyroEnableNeeded = false;
            _retryAt = new[] { now, now + 500, now + 1500, now + 3000 };
            _retryIdx = 0;
        }

        if (_retryIdx < _retryAt.Length && now >= _retryAt[_retryIdx])
        {
            _retryIdx++;
            EnableControllerGyros();
        }
        else if (silent && now - _lastGyroEnableMs > 2000)
        {
            EnableControllerGyros();
        }
    }

    private static bool IsOnline(LegionLink l) => l is LegionLink.Wired or LegionLink.Wireless;

    /// <summary>At least one side clipped on / wireless, the other one of those or offline.</summary>
    private static bool LooksLikeLinks(byte l, byte r) =>
        (l is 2 or 3 || r is 2 or 3) && (l is 0 or 2 or 3) && (r is 0 or 2 or 3);

    private int _alignVote;
    public long StateReports { get; private set; }
    private long _lastImuMs = -1;
    /// <summary>Whether the controllers have sent any motion data in the last 2 seconds.</summary>
    public bool ImuStreaming => _lastImuMs >= 0 && _clock.ElapsedMilliseconds - _lastImuMs < 2000;
    public long IgnoredReports { get; private set; }

    // ---- raw report recorder (Diagnostics > Save report log) ----
    private System.Text.StringBuilder? _capture;
    private long _captureUntilMs;
    private string? _capturePath;
    public string? LastCaptureResult { get; private set; }

    /// <summary>Record every raw report for a few seconds into a text file.</summary>
    public void StartCapture(string path, int seconds)
    {
        _capturePath = path;
        _capture = new System.Text.StringBuilder()
            .AppendLine($"LegionPad raw report log  PID {ProductId:X4}  command interface: {CommandInterface}  last write {LastWriteResult}")
            .AppendLine("ms  A = input collection (ID 0x04), B = FFA0/0001 collection (ID 0x74 = motion)  bytes 0..63 (hex)");
        _captureUntilMs = _clock.ElapsedMilliseconds + seconds * 1000L;
        LastCaptureResult = "Recording…";
    }

    private void CaptureReport(byte[] d, char tag = 'A')
    {
        var cap = _capture;
        if (cap is null) return;

        long now = _clock.ElapsedMilliseconds;
        if (now <= _captureUntilMs)
        {
            lock (cap) cap.Append(now).Append(' ').Append(tag).Append(' ').AppendLine(Convert.ToHexString(d, 0, ReportLength));
            return;
        }

        _capture = null;
        try
        {
            string text;
            lock (cap) text = cap.ToString();
            System.IO.File.WriteAllText(_capturePath!, text);
            LastCaptureResult = "Saved: " + _capturePath;
        }
        catch (Exception ex)
        {
            LastCaptureResult = "Save failed: " + ex.Message;
        }
    }

    private static float S16(byte[] d, int i) => (short)(d[i] << 8 | d[i + 1]);
    private static float S16LE(byte[] d, int i) => (short)(d[i] | d[i + 1] << 8);

    /// <summary>HC's layout (older firmware): big-endian, offsets from LegionController.Tick.</summary>
    private void DecodeImuHc(byte[] d, ref LegionHidState s)
    {
        // ---- left controller IMU (verbatim from LegionController.Tick, idx 0) ----
        const float A = 4.0f / short.MaxValue, G = 2000.0f / short.MaxValue;
        float aX = S16(d, LACC_IDX) * -A;
        float aZ = S16(d, LACC_IDX + 2) * -A;
        float aY = S16(d, LACC_IDX + 4) * -A;
        float gX = S16(d, LGYRO_IDX) * -G;
        float gZ = S16(d, LGYRO_IDX + 2) * -G;
        float gY = S16(d, LGYRO_IDX + 4) * -G;
        s.LeftAccel = new Vector3(aX, aY, aZ);
        s.LeftGyro = new Vector3(gX, gY, gZ);

        // ---- right controller IMU (verbatim from LegionController.Tick, idx 1) ----
        aX = S16(d, RACC_IDX + 2) * -A;
        aZ = S16(d, RACC_IDX) * A;
        aY = S16(d, RACC_IDX + 4) * -A;
        gX = S16(d, RGYRO_IDX + 2) * -G;
        gZ = S16(d, RGYRO_IDX) * G;
        gY = S16(d, RGYRO_IDX + 4) * -G;
        s.RightAccel = new Vector3(aX, aY, aZ);
        s.RightGyro = new Vector3(gX, gY, gZ);
    }

    /// <summary>
    /// 2025 controller firmware (PID 61EB, "shifted" report). Measured from a resting log:
    ///  - every IMU field sits 2 bytes earlier than HC's layout (left accel 33, gyro 39; right accel 46, gyro 52)
    ///  - values are LITTLE-endian (big-endian turned sensor noise into ±30 °/s jumps)
    ///  - accel at rest reads ~4096 LSB = 1 g (±8 g range); gyro noise ~2 LSB (±2000 °/s range)
    /// Axis assignment and signs follow HC's LegionController.Tick.
    /// </summary>
    private static void DecodeImuNewFirmware(byte[] d, ref LegionHidState s)
    {
        const float A = 1.0f / 4096f, G = 2000.0f / 32768f;

        // left: accel x,z,y at 33,35,37 ; gyro x,z,y at 39,41,43
        float aX = S16LE(d, 33) * -A, aZ = S16LE(d, 35) * -A, aY = S16LE(d, 37) * -A;
        float gX = S16LE(d, 39) * -G, gZ = S16LE(d, 41) * -G, gY = S16LE(d, 43) * -G;
        s.LeftAccel = new Vector3(aX, aY, aZ);
        s.LeftGyro = new Vector3(gX, gY, gZ);

        // right: accel z,x,y at 46,48,50 ; gyro z,x,y at 52,54,56
        aZ = S16LE(d, 46) * A; aX = S16LE(d, 48) * -A; aY = S16LE(d, 50) * -A;
        gZ = S16LE(d, 52) * G; gX = S16LE(d, 54) * -G; gY = S16LE(d, 56) * -G;
        s.RightAccel = new Vector3(aX, aY, aZ);
        s.RightGyro = new Vector3(gX, gY, gZ);
    }

    private void Decode(byte[] d)
    {
        lock (_stateLock)
        {
            Array.Copy(d, _lastRaw, ReportLength);
            _reportIds[d[0]]++;
        }
        ReportCount++;
        CaptureReport(d);

        // ---- which offsets carry the controller state? ----
        // HC decides once from the first report (byte 1 == 0 -> shifted by 2). A single odd first
        // report then misreads everything, so vote continuously: the layout whose link bytes
        // look like real link states (2 = clipped on, 3 = wireless) wins.
        bool normalLooksValid = LooksLikeLinks(d[12], d[13]);
        bool shiftedLooksValid = LooksLikeLinks(d[10], d[11]);
        if (normalLooksValid && !shiftedLooksValid) _alignVote = Math.Min(_alignVote + 1, 50);
        else if (shiftedLooksValid && !normalLooksValid) _alignVote = Math.Max(_alignVote - 1, -50);

        bool shifted = _alignVote < 0;
        if (shifted != Misaligned || !_alignmentChecked)
        {
            _alignmentChecked = true;
            Misaligned = shifted;
            int o = shifted ? -2 : 0;
            LSTATE_IDX = 12 + o; RSTATE_IDX = 13 + o;
            FRONT_IDX = 18 + o; BACK_IDX = 20 + o; EXTRA_IDX = 21 + o;
            SCROLL_IDX = 25 + o; TOUCH_IDX = 26 + o;
            LACC_IDX = 35 + o; LGYRO_IDX = 41 + o;
            RACC_IDX = 48 + o; RGYRO_IDX = 54 + o;
        }

        // ---- only controller-state reports update the state ----
        // The interface also delivers other reports (the link bytes then read 0/1 or garbage).
        // Decoding those made attach/detach flicker and zeroed the controller gyro and touch.
        if (d[1] == 0x06)
        {
            if (d[2] == 0x6A && d[3] == 0x02) AckGyroEnable++;
            else if (d[2] == 0x6A && d[3] == 0x07) AckGyroMode++;
            else if (d[2] == 0x6B && d[3] == 0x02) AckTouchpad++;
            LastAck = Convert.ToHexString(d, 0, 8);
        }

        if (!LooksLikeLinks(d[LSTATE_IDX], d[RSTATE_IDX]))
        {
            IgnoredReports++;
            return;
        }
        StateReports++;

        LegionHidState s = default;
        s.Valid = true;
        s.LeftLink = (LegionLink)d[LSTATE_IDX];
        s.RightLink = (LegionLink)d[RSTATE_IDX];

        byte front = d[FRONT_IDX];
        s.LegionR = (front & 0x40) != 0;
        s.LegionL = (front & 0x80) != 0;

        byte back = d[BACK_IDX];
        s.M3 = (back & 0x04) != 0;
        s.M2 = (back & 0x08) != 0;
        s.M1 = (back & 0x10) != 0;
        s.Y3 = (back & 0x20) != 0;
        s.Y2 = (back & 0x40) != 0;
        s.Y1 = (back & 0x80) != 0;

        byte extra = d[EXTRA_IDX];
        s.Page = (extra & 0x20) != 0;
        s.Desktop = (extra & 0x40) != 0;
        s.ScrollClick = (extra & 0x80) != 0;

        // 128 = idle, 129 = up, 255 = down (exact values; HC's HasFlag reported "up" on "down" too)
        byte scroll = d[SCROLL_IDX];
        s.ScrollUp = scroll == 129;
        s.ScrollDown = scroll == 255;

        if (Misaligned)
        {
            // recorded log: little-endian 10-bit values, e.g. C7 02 -> 0x02C7 = 711 (range 0..1000)
            s.TouchX = (ushort)(d[TOUCH_IDX] | d[TOUCH_IDX + 1] << 8);
            s.TouchY = (ushort)(d[TOUCH_IDX + 2] | d[TOUCH_IDX + 3] << 8);
        }
        else
        {
            // HC's normal layout: big-endian
            s.TouchX = (ushort)(d[TOUCH_IDX] << 8 | d[TOUCH_IDX + 1]);
            s.TouchY = (ushort)(d[TOUCH_IDX + 2] << 8 | d[TOUCH_IDX + 3]);
        }
        s.Touched = s.TouchX != 0 || s.TouchY != 0;

        if (Misaligned) DecodeImuNewFirmware(d, ref s);
        else DecodeImuHc(d, ref s);

        bool anyImu = false;
        for (int i = LACC_IDX; i < RGYRO_IDX + 6; i++)
            if (d[i] != 0) { anyImu = true; break; }

        if (anyImu)
        {
            _lastImuMs = _clock.ElapsedMilliseconds; // older firmware: motion inside the 0x04 report
        }
        else
        {
            lock (_imuLock)
            {
                if (_imuMs >= 0 && _clock.ElapsedMilliseconds - _imuMs < 500)
                {
                    s.LeftGyro = _imuLG; s.LeftAccel = _imuLA;
                    s.RightGyro = _imuRG; s.RightAccel = _imuRA;
                    _lastImuMs = _imuMs;
                }
            }
        }

        lock (_stateLock) _state = s;

        MaintainGyro(in s);
    }
}

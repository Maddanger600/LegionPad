using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Nefarius.ViGEm.Client;
using Nefarius.ViGEm.Client.Exceptions;
using Nefarius.ViGEm.Client.Targets;
using Nefarius.ViGEm.Client.Targets.DualShock4;

namespace LegionPad.Core;

/// <summary>Everything the virtual DualShock 4 shows in one frame.</summary>
public struct Ds4Frame
{
    public bool Cross, Circle, Square, Triangle;
    public bool L1, R1, L3, R3, Share, Options, PS, TouchClick;
    public bool Up, Down, Left, Right;
    public bool L2Digital, R2Digital;      // a back button mapped to L2/R2 forces a full press
    public byte L2, R2;                    // analog triggers 0..255
    public short LX, LY, RX, RY;           // XInput convention: -32768..32767, +Y = up
    public bool Touching;
    public ushort TouchX, TouchY;          // DS4 pad space: 0..1919, 0..942
    public Vector3 Gyro;                   // °/s
    public Vector3 Accel;                  // g
}

/// <summary>
/// ViGEm DualShock 4 target submitting the extended (motion-capable) report.
/// Report layout and value scaling are Handheld Companion's Targets/DualShock4Target.cs + Misc/DS4OutDevice.cs.
/// </summary>
public sealed class Ds4Output : IDisposable
{
    [StructLayout(LayoutKind.Explicit, Size = 63)]
    private struct DS4_REPORT_EX
    {
        [FieldOffset(0)] public byte bThumbLX;
        [FieldOffset(1)] public byte bThumbLY;
        [FieldOffset(2)] public byte bThumbRX;
        [FieldOffset(3)] public byte bThumbRY;
        [FieldOffset(4)] public ushort wButtons;
        [FieldOffset(6)] public byte bSpecial;
        [FieldOffset(7)] public byte bTriggerL;
        [FieldOffset(8)] public byte bTriggerR;
        [FieldOffset(9)] public ushort wTimestamp;
        [FieldOffset(11)] public byte bBatteryLvl;
        [FieldOffset(12)] public short wGyroX;
        [FieldOffset(14)] public short wGyroY;
        [FieldOffset(16)] public short wGyroZ;
        [FieldOffset(18)] public short wAccelX;
        [FieldOffset(20)] public short wAccelY;
        [FieldOffset(22)] public short wAccelZ;
        [FieldOffset(29)] public byte bBatteryLvlSpecial;
        [FieldOffset(32)] public byte bTouchPacketsN;
        // current touch block (DS4_TOUCH) at 33..41
        [FieldOffset(33)] public byte bPacketCounter;
        [FieldOffset(34)] public byte bIsUpTrackingNum1;
        [FieldOffset(35)] public byte bTouch1_0;
        [FieldOffset(36)] public byte bTouch1_1;
        [FieldOffset(37)] public byte bTouch1_2;
        [FieldOffset(38)] public byte bIsUpTrackingNum2;
    }

    private ViGEmClient? _client;
    private IDualShock4Controller? _ds4;
    private DS4_REPORT_EX _report;
    private readonly byte[] _raw = new byte[63];

    private byte _trackingNum;
    private bool _wasTouching;

    public bool Connected => _ds4 is not null;
    public string Status { get; private set; } = "Off";

    /// <summary>Raised with (large, small) motor strength 0..255 when a game rumbles the DS4.</summary>
    public event Action<byte, byte>? Rumble;

    public bool Connect()
    {
        if (_ds4 is not null) return true;

        try
        {
            _client ??= new ViGEmClient();
            // Sony DS4 v2 VID/PID, same as Handheld Companion
            _ds4 = _client.CreateDualShock4Controller(0x054C, 0x09CC);
            _ds4.AutoSubmitReport = false;
            _ds4.FeedbackReceived += OnFeedback;
            _ds4.Connect();
            Status = "Connected";
            return true;
        }
        catch (VigemBusNotFoundException)
        {
            Status = "ViGEmBus driver not installed";
        }
        catch (Exception ex)
        {
            Status = "Error: " + ex.Message;
        }

        _ds4 = null;
        return false;
    }

    public void Disconnect()
    {
        if (_ds4 is null) return;
        try
        {
            _ds4.FeedbackReceived -= OnFeedback;
            _ds4.Disconnect();
        }
        catch { }
        _ds4 = null;
        Status = "Off";
    }

    private void OnFeedback(object sender, DualShock4FeedbackReceivedEventArgs e) => Rumble?.Invoke(e.LargeMotor, e.SmallMotor);

    // HC InputUtils.NormalizeXboxInput
    private static byte Stick(short v)
    {
        float scaled = (v + 32768f) * (1f / ushort.MaxValue) * 255f;
        return (byte)MathF.Round(scaled);
    }

    // HC InputUtils.rangeMap(value, -range, range, short.MinValue, short.MaxValue)
    private static short Scale(float value, float range)
    {
        float r = short.MinValue + (short.MaxValue - (float)short.MinValue) * ((value + range) / (2f * range));
        return (short)Math.Clamp(r, short.MinValue, short.MaxValue);
    }

    public void Submit(in Ds4Frame f, float deltaSeconds)
    {
        if (_ds4 is null) return;

        ushort buttons = 0;
        if (f.Cross) buttons |= DualShock4Button.Cross.Value;
        if (f.Circle) buttons |= DualShock4Button.Circle.Value;
        if (f.Square) buttons |= DualShock4Button.Square.Value;
        if (f.Triangle) buttons |= DualShock4Button.Triangle.Value;
        if (f.Options) buttons |= DualShock4Button.Options.Value;
        if (f.Share) buttons |= DualShock4Button.Share.Value;
        if (f.R3) buttons |= DualShock4Button.ThumbRight.Value;
        if (f.L3) buttons |= DualShock4Button.ThumbLeft.Value;
        if (f.L1) buttons |= DualShock4Button.ShoulderLeft.Value;
        if (f.R1) buttons |= DualShock4Button.ShoulderRight.Value;

        byte l2 = f.L2Digital ? (byte)255 : f.L2;
        byte r2 = f.R2Digital ? (byte)255 : f.R2;
        if (l2 > 0) buttons |= DualShock4Button.TriggerLeft.Value;
        if (r2 > 0) buttons |= DualShock4Button.TriggerRight.Value;

        DualShock4DPadDirection dpad = DualShock4DPadDirection.None;
        if (f.Up && f.Left) dpad = DualShock4DPadDirection.Northwest;
        else if (f.Up && f.Right) dpad = DualShock4DPadDirection.Northeast;
        else if (f.Down && f.Left) dpad = DualShock4DPadDirection.Southwest;
        else if (f.Down && f.Right) dpad = DualShock4DPadDirection.Southeast;
        else if (f.Up) dpad = DualShock4DPadDirection.North;
        else if (f.Down) dpad = DualShock4DPadDirection.South;
        else if (f.Left) dpad = DualShock4DPadDirection.West;
        else if (f.Right) dpad = DualShock4DPadDirection.East;
        buttons |= dpad.Value;

        byte special = 0;
        if (f.PS) special |= (byte)DualShock4SpecialButton.Ps.Value;
        if (f.TouchClick) special |= (byte)DualShock4SpecialButton.Touchpad.Value;

        _report.wButtons = buttons;
        _report.bSpecial = special;
        _report.bTriggerL = l2;
        _report.bTriggerR = r2;
        _report.bThumbLX = Stick(f.LX);
        _report.bThumbLY = (byte)(255 - Stick(f.LY));
        _report.bThumbRX = Stick(f.RX);
        _report.bThumbRY = (byte)(255 - Stick(f.RY));

        // touch: bit 7 of the tracking byte set = finger up
        if (f.Touching && !_wasTouching) _trackingNum = (byte)((_trackingNum + 1) & 0x7F);
        _wasTouching = f.Touching;
        _report.bTouchPacketsN = 0x01;
        _report.bPacketCounter++;
        _report.bIsUpTrackingNum1 = f.Touching ? _trackingNum : (byte)(0x80 | _trackingNum);
        _report.bTouch1_0 = (byte)(f.TouchX & 0xFF);
        _report.bTouch1_1 = (byte)(((f.TouchX >> 8) & 0x0F) | ((f.TouchY << 4) & 0xF0));
        _report.bTouch1_2 = (byte)(f.TouchY >> 4);
        _report.bIsUpTrackingNum2 = 0x80;

        _report.wGyroX = Scale(f.Gyro.X, 2000f);
        _report.wGyroY = Scale(f.Gyro.Y, 2000f);
        _report.wGyroZ = Scale(f.Gyro.Z, 2000f);
        _report.wAccelX = Scale(f.Accel.X, 4f);
        _report.wAccelY = Scale(f.Accel.Y, 4f);
        _report.wAccelZ = Scale(f.Accel.Z, 4f);

        _report.bBatteryLvlSpecial = 11;
        _report.wTimestamp = unchecked((ushort)(_report.wTimestamp + (ushort)(deltaSeconds * 100000.0f)));

        MemoryMarshal.Write(_raw, in _report);

        try
        {
            _ds4.SubmitRawReport(_raw);
        }
        catch (VigemBusNotFoundException)
        {
            Status = "ViGEmBus driver not installed";
            _ds4 = null;
        }
        catch (VigemInvalidTargetException)
        {
            Status = "Virtual controller lost";
            _ds4 = null;
        }
    }

    public void Dispose()
    {
        Disconnect();
        _client?.Dispose();
        _client = null;
    }
}

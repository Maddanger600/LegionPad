using System;
using System.Runtime.InteropServices;

namespace LegionPad.Core;

/// <summary>
/// Standard buttons, sticks and triggers come from XInput, exactly like Handheld Companion's
/// LegionController (it derives from XInputController). The physical pad stays visible to this
/// process even while HidHide hides it, because this exe is on the HidHide whitelist.
/// </summary>
public sealed class XInputPad
{
    [StructLayout(LayoutKind.Sequential)]
    public struct XINPUT_GAMEPAD
    {
        public ushort wButtons;
        public byte bLeftTrigger;
        public byte bRightTrigger;
        public short sThumbLX;
        public short sThumbLY;
        public short sThumbRX;
        public short sThumbRY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XINPUT_STATE
    {
        public uint dwPacketNumber;
        public XINPUT_GAMEPAD Gamepad;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XINPUT_VIBRATION
    {
        public ushort wLeftMotorSpeed;
        public ushort wRightMotorSpeed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XINPUT_CAPABILITIES_EX
    {
        public byte Type;
        public byte SubType;
        public ushort Flags;
        public XINPUT_GAMEPAD Gamepad;
        public XINPUT_VIBRATION Vibration;
        public ushort VendorId;
        public ushort ProductId;
        public ushort ProductVersion;
        public ushort Unknown1;
        public uint Unknown2;
    }

    [DllImport("xinput1_4.dll")]
    private static extern uint XInputGetState(uint dwUserIndex, out XINPUT_STATE pState);

    [DllImport("xinput1_4.dll")]
    private static extern uint XInputSetState(uint dwUserIndex, ref XINPUT_VIBRATION pVibration);

    // Undocumented but stable since Windows 8: reports the USB VID/PID behind an XInput slot
    [DllImport("xinput1_4.dll", EntryPoint = "#108")]
    private static extern uint XInputGetCapabilitiesEx(uint a1, uint dwUserIndex, uint dwFlags, out XINPUT_CAPABILITIES_EX pCapabilities);

    public const ushort DPAD_UP = 0x0001, DPAD_DOWN = 0x0002, DPAD_LEFT = 0x0004, DPAD_RIGHT = 0x0008;
    public const ushort START = 0x0010, BACK = 0x0020, LEFT_THUMB = 0x0040, RIGHT_THUMB = 0x0080;
    public const ushort LEFT_SHOULDER = 0x0100, RIGHT_SHOULDER = 0x0200;
    public const ushort A = 0x1000, B = 0x2000, X = 0x4000, Y = 0x8000;

    private const uint ERROR_SUCCESS = 0;

    private int _slot = -1;
    private long _nextScanMs;

    public int Slot => _slot;
    public bool Connected => _slot >= 0;

    /// <summary>Reads the Legion pad's XInput state. Re-scans slots at most twice a second when lost.</summary>
    public bool TryRead(long nowMs, out XINPUT_GAMEPAD pad)
    {
        pad = default;

        if (_slot < 0)
        {
            if (nowMs < _nextScanMs) return false;
            _nextScanMs = nowMs + 500;
            _slot = FindLegionSlot();
            if (_slot < 0) return false;
        }

        if (XInputGetState((uint)_slot, out XINPUT_STATE st) != ERROR_SUCCESS)
        {
            _slot = -1;
            return false;
        }

        pad = st.Gamepad;
        return true;
    }

    public void Rumble(byte large, byte small)
    {
        if (_slot < 0) return;
        var v = new XINPUT_VIBRATION
        {
            wLeftMotorSpeed = (ushort)(large * 257),
            wRightMotorSpeed = (ushort)(small * 257),
        };
        try { XInputSetState((uint)_slot, ref v); } catch { }
    }

    private static int FindLegionSlot()
    {
        int firstConnected = -1;

        for (uint i = 0; i < 4; i++)
        {
            if (XInputGetState(i, out _) != ERROR_SUCCESS)
                continue;

            if (firstConnected < 0)
                firstConnected = (int)i;

            try
            {
                if (XInputGetCapabilitiesEx(1, i, 0, out XINPUT_CAPABILITIES_EX caps) == ERROR_SUCCESS &&
                    caps.VendorId == LegionHid.Vid &&
                    Array.IndexOf(LegionHid.Pids, caps.ProductId) >= 0)
                    return (int)i;
            }
            catch (EntryPointNotFoundException)
            {
                // very old xinput: fall back to the first connected pad
            }
        }

        return firstConnected;
    }
}

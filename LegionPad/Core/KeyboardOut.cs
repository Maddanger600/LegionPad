using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace LegionPad.Core;

/// <summary>Presses/releases keyboard keys with SendInput (scan codes, so games see them too).</summary>
public sealed class KeyboardOut
{
    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public INPUTUNION u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUTUNION
    {
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public MOUSEINPUT mi; // keeps the union at its real (largest) size
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx, dy;
        public uint mouseData, dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001, KEYEVENTF_KEYUP = 0x0002, KEYEVENTF_SCANCODE = 0x0008;
    private const uint MAPVK_VK_TO_VSC_EX = 4;

    // keys that need the extended flag when sent as scan codes
    private static readonly HashSet<int> Extended =
    [
        0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, // PgUp PgDn End Home arrows
        0x2D, 0x2E,                                     // Insert Delete
        0x5B, 0x5C, 0x5D,                               // Win keys, Apps
        0x6F,                                           // numpad divide
        0xA3, 0xA5,                                     // RCtrl, RAlt
        0x90,                                           // NumLock
    ];

    private readonly HashSet<int> _down = new();

    public void Set(int vk, bool pressed)
    {
        if (vk <= 0) return;
        if (pressed == _down.Contains(vk)) return;

        if (pressed) _down.Add(vk); else _down.Remove(vk);
        Send(vk, pressed);
    }

    /// <summary>Release any held key that is no longer bound to anything.</summary>
    public void ReleaseExcept(ICollection<int> stillBound)
    {
        if (_down.Count == 0) return;
        List<int>? stale = null;
        foreach (int vk in _down)
            if (!stillBound.Contains(vk)) (stale ??= new()).Add(vk);
        if (stale is null) return;
        foreach (int vk in stale) { _down.Remove(vk); Send(vk, false); }
    }

    /// <summary>Release everything (on pause / exit) so no key stays stuck.</summary>
    public void ReleaseAll()
    {
        foreach (int vk in _down) Send(vk, false);
        _down.Clear();
    }

    private static void Send(int vk, bool pressed)
    {
        uint scan = MapVirtualKey((uint)vk, MAPVK_VK_TO_VSC_EX);
        uint flags = KEYEVENTF_SCANCODE;
        if (!pressed) flags |= KEYEVENTF_KEYUP;
        if (Extended.Contains(vk) || (scan & 0xE000) == 0xE000) flags |= KEYEVENTF_EXTENDEDKEY;

        var input = new INPUT
        {
            type = INPUT_KEYBOARD,
            u = new INPUTUNION
            {
                ki = new KEYBDINPUT { wVk = (ushort)vk, wScan = (ushort)(scan & 0xFF), dwFlags = flags },
            },
        };

        SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }
}

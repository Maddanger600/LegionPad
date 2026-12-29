using System;
using System.Collections.Generic;

namespace LegionPad.Core;

/// <summary>Every digital input the Legion Go controllers expose (XInput + Legion HID report).</summary>
public enum PadButton
{
    A, B, X, Y,
    LB, RB, LT, RT,             // LT/RT here = trigger fully pressed (digital), analog always passes through
    LeftStick, RightStick,
    View, Menu,
    DPadUp, DPadDown, DPadLeft, DPadRight,
    LegionL, LegionR,           // front Legion buttons (Legion Space uses these too)
    Y1, Y2, Y3,                 // back/side buttons
    M1, M2, M3,
    ScrollClick, ScrollUp, ScrollDown,
    Page, Desktop,
    TouchpadTouch,              // finger on the right touchpad
    TouchpadTap,                // short tap on the right touchpad (a brief press)
}

/// <summary>What a physical button can be turned into.</summary>
public enum TargetKind
{
    None,
    DS4,
    Keyboard,
}

[Flags]
public enum KeyMods
{
    None = 0,
    Ctrl = 1,
    Shift = 2,
    Alt = 4,
    Win = 8,
}

public static class KeyModsExt
{
    // left-hand virtual keys, sent before the main key and released after it
    public static IEnumerable<int> VirtualKeys(this KeyMods m)
    {
        if (m.HasFlag(KeyMods.Ctrl)) yield return 0xA2;   // VK_LCONTROL
        if (m.HasFlag(KeyMods.Shift)) yield return 0xA0;  // VK_LSHIFT
        if (m.HasFlag(KeyMods.Alt)) yield return 0xA4;    // VK_LMENU
        if (m.HasFlag(KeyMods.Win)) yield return 0x5B;    // VK_LWIN
    }

    public static string Prefix(this KeyMods m)
    {
        string p = "";
        if (m.HasFlag(KeyMods.Ctrl)) p += "Ctrl+";
        if (m.HasFlag(KeyMods.Shift)) p += "Shift+";
        if (m.HasFlag(KeyMods.Alt)) p += "Alt+";
        if (m.HasFlag(KeyMods.Win)) p += "Win+";
        return p;
    }

    public static bool IsModifierKey(int vk) =>
        vk is 0x10 or 0x11 or 0x12 or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5 or 0x5B or 0x5C;
}

public enum Ds4Button
{
    Cross, Circle, Square, Triangle,
    L1, R1, L2, R2, L3, R3,
    Share, Options, PS, TouchpadClick,
    DPadUp, DPadDown, DPadLeft, DPadRight,
}

public sealed class ButtonBinding
{
    public TargetKind Kind { get; set; } = TargetKind.None;
    public Ds4Button Ds4 { get; set; } = Ds4Button.Cross;

    /// <summary>Windows virtual-key code, used when Kind == Keyboard.</summary>
    public int VirtualKey { get; set; }

    /// <summary>Keyboard combo: modifiers held together with VirtualKey (e.g. Ctrl+Shift+Esc).</summary>
    public KeyMods Mods { get; set; }

    /// <summary>Optional second PS4 button pressed together with the first (e.g. L1 + R1).</summary>
    public Ds4Button? Ds4Also { get; set; }

    public ButtonBinding Clone() => new() { Kind = Kind, Ds4 = Ds4, VirtualKey = VirtualKey, Mods = Mods, Ds4Also = Ds4Also };

    public static ButtonBinding ToDs4(Ds4Button b) => new() { Kind = TargetKind.DS4, Ds4 = b };
    public static ButtonBinding Unbound() => new();
}

public static class DefaultMapping
{
    public static Dictionary<PadButton, ButtonBinding> Create()
    {
        var m = new Dictionary<PadButton, ButtonBinding>();
        foreach (PadButton b in Enum.GetValues<PadButton>())
            m[b] = ButtonBinding.Unbound();

        // Xbox-layout face buttons map by position, like Handheld Companion's DS4 target
        m[PadButton.A] = ButtonBinding.ToDs4(Ds4Button.Cross);
        m[PadButton.B] = ButtonBinding.ToDs4(Ds4Button.Circle);
        m[PadButton.X] = ButtonBinding.ToDs4(Ds4Button.Square);
        m[PadButton.Y] = ButtonBinding.ToDs4(Ds4Button.Triangle);
        m[PadButton.LB] = ButtonBinding.ToDs4(Ds4Button.L1);
        m[PadButton.RB] = ButtonBinding.ToDs4(Ds4Button.R1);
        m[PadButton.LeftStick] = ButtonBinding.ToDs4(Ds4Button.L3);
        m[PadButton.RightStick] = ButtonBinding.ToDs4(Ds4Button.R3);
        m[PadButton.View] = ButtonBinding.ToDs4(Ds4Button.Share);
        m[PadButton.Menu] = ButtonBinding.ToDs4(Ds4Button.Options);
        m[PadButton.DPadUp] = ButtonBinding.ToDs4(Ds4Button.DPadUp);
        m[PadButton.DPadDown] = ButtonBinding.ToDs4(Ds4Button.DPadDown);
        m[PadButton.DPadLeft] = ButtonBinding.ToDs4(Ds4Button.DPadLeft);
        m[PadButton.DPadRight] = ButtonBinding.ToDs4(Ds4Button.DPadRight);

        // Legion L/R open Legion Space's own menus, so they stay unbound by default.
        // Back buttons are left free for the user to assign.
        return m;
    }

    public static string Label(PadButton b) => b switch
    {
        PadButton.LT => "LT (full press)",
        PadButton.RT => "RT (full press)",
        PadButton.LeftStick => "Left stick click",
        PadButton.RightStick => "Right stick click",
        PadButton.LegionL => "Legion L",
        PadButton.LegionR => "Legion R",
        PadButton.ScrollClick => "Scroll wheel click",
        PadButton.ScrollUp => "Scroll wheel up",
        PadButton.ScrollDown => "Scroll wheel down",
        PadButton.DPadUp => "D-pad up",
        PadButton.DPadDown => "D-pad down",
        PadButton.DPadLeft => "D-pad left",
        PadButton.DPadRight => "D-pad right",
        PadButton.TouchpadTouch => "Touchpad touch",
        PadButton.TouchpadTap => "Touchpad tap",
        _ => b.ToString(),
    };
}

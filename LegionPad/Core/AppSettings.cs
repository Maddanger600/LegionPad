using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LegionPad.Core;

public enum GyroSide { Left, Right }

public enum GyroStickMode { Off, Always, WhileHolding }

public enum TouchpadMode { Ds4Touchpad, WindowsMouse }

public sealed class GyroBias
{
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
}

public sealed class AppSettings
{
    // ---- outputs ----
    public bool EmulateDs4 { get; set; } = true;
    public bool HideController { get; set; } = true;
    public TouchpadMode Touchpad { get; set; } = TouchpadMode.Ds4Touchpad; // kept for old settings files, unused
    /// <summary>Send the right controller's touchpad to the virtual DS4 touchpad.</summary>
    public bool TouchpadToDs4 { get; set; } = true;

    // ---- Legion Space friendliness ----
    /// <summary>Neutral PS4/keyboard output while one of these apps is in the foreground.</summary>
    public bool PauseInLegionSpace { get; set; } = true;
    public List<string> PauseProcesses { get; set; } = new() { "LegionSpace", "LegionSettingMenu" };
    /// <summary>Also pause while the Legion Space quick menu window is on screen (even without focus).</summary>
    public bool PauseWhenQuickMenuVisible { get; set; } = true;
    /// <summary>Legion L/R + another button = a Legion Space shortcut: none of it reaches the game.</summary>
    public bool LegionShortcutGuard { get; set; } = true;
    /// <summary>Legion L/R held alone this long counts as holding the mapped output.</summary>
    public int LegionHoldMs { get; set; } = 500;

    /// <summary>Wake the controller gyros with Lenovo's SapientiaUsb.dll on start and reconnect.</summary>
    public bool WakeGyrosWithLenovoDll { get; set; } = true;
    /// <summary>If the gyros stay silent, open Legion Space minimized until they stream.</summary>
    public bool WakeWithLegionSpace { get; set; } = true;
    public bool CloseLegionSpaceAfterWake { get; set; } = true;
    public string LegionSpacePath { get; set; } = @"C:\Program Files\Lenovo\LegionSpace\LegionSpace.exe";
    /// <summary>The sensor-data value that last woke the gyros (1 or 2).</summary>
    public int GyroWakeValue { get; set; } = 1;
    public bool DsuEnabled { get; set; } = true;
    public int DsuPort { get; set; } = 26760;

    // ---- motion ----
    /// <summary>Which controller's gyro the virtual DS4 uses while the controllers are detached.</summary>
    public GyroSide DetachedDs4Gyro { get; set; } = GyroSide.Right;
    public GyroStickMode GyroToStick { get; set; } = GyroStickMode.Off;
    public PadButton GyroToStickHoldButton { get; set; } = PadButton.LT;
    /// <summary>Right-stick deflection per °/s.</summary>
    public float GyroToStickSensitivity { get; set; } = 1.0f;
    public bool GyroToStickInvertX { get; set; }
    public bool GyroToStickInvertY { get; set; }

    // per-axis direction fixes (DS4 axes: pitch = X, yaw = Y, roll = Z)
    // defaults = what was verified on a Legion Go (2025 controller firmware)
    // v1.9: the inversions found in testing are now built in, so "unchecked" = correct output.
    // Renamed so earlier saved (checked) values don't invert a second time.
    public bool FlipBodyPitch { get; set; }
    public bool FlipBodyYaw { get; set; }
    public bool FlipBodyRoll { get; set; }
    public bool FlipPadPitch { get; set; }
    public bool FlipPadYaw { get; set; }
    public bool FlipPadRoll { get; set; }

    // new name on purpose: biases saved by v1 were in the old (wrong) body axes
    public GyroBias BodyBiasDs4 { get; set; } = new();
    // renamed in v1.6: earlier controller biases were measured from wrongly decoded data
    public GyroBias LeftBiasV2 { get; set; } = new();
    public GyroBias RightBiasV2 { get; set; } = new();

    // ---- window ----
    public bool StartMinimized { get; set; }
    public bool CloseToTray { get; set; } = true;

    // ---- mapping ----
    public Dictionary<PadButton, ButtonBinding> Bindings { get; set; } = DefaultMapping.Create();

    // ------------------------------------------------------------------

    public static string Folder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LegionPad");

    private static string FilePath => Path.Combine(Folder, "settings.json");

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                AppSettings? s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json);
                if (s is not null)
                {
                    s.Touchpad = TouchpadMode.Ds4Touchpad; // passthrough option removed
                    // fill in buttons added in a newer version
                    foreach (var kv in DefaultMapping.Create())
                        s.Bindings.TryAdd(kv.Key, kv.Value);
                    return s;
                }
            }
        }
        catch
        {
            // corrupt file: fall back to defaults
        }

        return new AppSettings();
    }

    private readonly object _saveLock = new();

    public void Save()
    {
        lock (_saveLock)
        {
            try
            {
                Directory.CreateDirectory(Folder);
                File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
            }
            catch
            {
                // settings are a convenience; never crash over them
            }
        }
    }
}

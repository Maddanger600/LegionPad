using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Nefarius.Drivers.HidHide;

namespace LegionPad.Core;

/// <summary>
/// Hides the physical Legion controller from games with HidHide, so they only see the virtual DS4.
/// This app and Legion Space are whitelisted and keep full access to the real device.
/// </summary>
public sealed class DeviceHider
{
    private static readonly string[] LegionSpaceDefaults =
    [
        @"C:\Program Files\Lenovo\LegionSpace\LegionSpace.exe",
        @"C:\Program Files\Lenovo\LegionSpace\LegionSettingMenu.exe",
    ];

    private static readonly string[] LegionSpaceProcesses = ["LegionSpace", "LegionSettingMenu"];

    private readonly List<string> _hidden = new();

    public string Status { get; private set; } = "Off";
    public IReadOnlyList<string> HiddenIds => _hidden;

    public static bool IsInstalled
    {
        get
        {
            try { return new HidHideControlService().IsInstalled; }
            catch { return false; }
        }
    }

    /// <summary>Whitelist self + Legion Space, turn cloaking on, block every Legion controller instance.</summary>
    public void Hide()
    {
        HidHideControlService svc;
        try
        {
            svc = new HidHideControlService();
            if (!svc.IsInstalled)
            {
                Status = "HidHide driver not installed";
                return;
            }
        }
        catch (Exception ex)
        {
            Status = "HidHide unreachable: " + ex.Message;
            return;
        }

        try
        {
            // 1) whitelist FIRST, or we'd lose our own access to the pad
            var registered = new HashSet<string>(svc.ApplicationPaths, StringComparer.OrdinalIgnoreCase);
            foreach (string path in Whitelist())
            {
                if (registered.Contains(path)) continue;
                try { svc.AddApplicationPath(path, throwIfInvalid: false); }
                catch { /* path HidHide can't resolve: skip */ }
            }

            // apps on the list are ALLOWED to see hidden devices (not inverted)
            if (svc.IsAppListInverted)
                svc.IsAppListInverted = false;

            // 2) block the Legion controller's gamepad nodes (XInput + gamepad/vendor HID collections).
            //    Its MOUSE (touchpad) and KEYBOARD (Legion shortcut) nodes stay visible: Windows' own
            //    cursor/keyboard handling can't use a hidden device, which broke touchpad passthrough.
            var blocked = new HashSet<string>(svc.BlockedInstanceIds, StringComparer.OrdinalIgnoreCase);
            foreach (string id in FindLegionInstanceIds(includeMouseKeyboard: true, onlyMouseKeyboard: true))
            {
                if (blocked.Contains(id))
                {
                    try { svc.RemoveBlockedInstanceId(id); } catch { } // repair entries from earlier versions
                }
            }

            foreach (string id in FindLegionInstanceIds())
            {
                if (!blocked.Contains(id))
                    svc.AddBlockedInstanceId(id);

                // track even pre-existing entries (e.g. left over from a crash) so exit restores the pad
                if (!_hidden.Contains(id, StringComparer.OrdinalIgnoreCase))
                    _hidden.Add(id);
            }

            // record what we hid, so it can be undone even after a crash
            SaveRecord(_hidden);

            // 3) cloaking on
            svc.IsActive = true;

            Status = _hidden.Count > 0
                ? "Physical controller hidden from games"
                : "Cloaking on (no Legion controller found yet)";
        }
        catch (Exception ex)
        {
            Status = "HidHide error: " + ex.Message;
        }
    }

    /// <summary>Unblock only what this app blocked, so the pad works normally after exit.</summary>
    public void Unhide()
    {
        if (_hidden.Count == 0) { Status = "Off"; return; }
        try
        {
            var svc = new HidHideControlService();
            foreach (string id in _hidden)
            {
                try { svc.RemoveBlockedInstanceId(id); } catch { }
            }
        }
        catch { }

        _hidden.Clear();
        DeleteRecord();
        Status = "Off";
    }

    // ---- crash safety: the hidden list is written to disk and undone at the next start ----
    private static string RecordPath => Path.Combine(AppSettings.Folder, "hidden-devices.txt");

    private static void SaveRecord(IEnumerable<string> ids)
    {
        try
        {
            Directory.CreateDirectory(AppSettings.Folder);
            File.WriteAllLines(RecordPath, ids);
        }
        catch { }
    }

    private static void DeleteRecord()
    {
        try { File.Delete(RecordPath); } catch { }
    }

    /// <summary>Unhide every device a previous run hid but never got to unhide (crash, power loss).</summary>
    public static void CleanupLeftovers()
    {
        try
        {
            if (!File.Exists(RecordPath)) return;
            var svc = new HidHideControlService();
            foreach (string id in File.ReadAllLines(RecordPath))
            {
                if (string.IsNullOrWhiteSpace(id)) continue;
                try { svc.RemoveBlockedInstanceId(id.Trim()); } catch { }
            }
            DeleteRecord();
        }
        catch { }
    }

    private static IEnumerable<string> Whitelist()
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (Environment.ProcessPath is string self) paths.Add(self);

        foreach (string p in LegionSpaceDefaults)
            if (File.Exists(p)) paths.Add(p);

        foreach (string name in LegionSpaceProcesses)
        {
            foreach (Process proc in Process.GetProcessesByName(name))
            {
                try
                {
                    if (proc.MainModule?.FileName is string exe && File.Exists(exe))
                        paths.Add(exe);
                }
                catch { }
                finally { proc.Dispose(); }
            }
        }

        return paths;
    }

    // ------------------------------------------------------------------ SetupAPI enumeration

    private const int DIGCF_PRESENT = 0x02, DIGCF_ALLCLASSES = 0x04;

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(IntPtr classGuid, string? enumerator, IntPtr hwndParent, int flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref SP_DEVINFO_DATA data);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInstanceId(IntPtr set, ref SP_DEVINFO_DATA data, StringBuilder id, int size, out int required);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    private static readonly IntPtr InvalidHandle = new(-1);

    // device setup classes that must never be hidden (Windows itself reads them)
    private static readonly Guid MouseClass = new("4d36e96f-e325-11ce-bfc1-08002be10318");
    private static readonly Guid KeyboardClass = new("4d36e96b-e325-11ce-bfc1-08002be10318");

    /// <summary>Instance IDs of present Legion controller nodes. By default excludes mouse/keyboard nodes.</summary>
    public static List<string> FindLegionInstanceIds(bool includeMouseKeyboard = false, bool onlyMouseKeyboard = false)
    {
        string[] needles = LegionHid.Pids.Select(p => $"VID_{LegionHid.Vid:X4}&PID_{p:X4}").ToArray();
        var result = new List<string>();

        IntPtr set = SetupDiGetClassDevs(IntPtr.Zero, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_ALLCLASSES);
        if (set == InvalidHandle || set == IntPtr.Zero) return result;

        try
        {
            var data = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
            var sb = new StringBuilder(512);

            for (uint i = 0; SetupDiEnumDeviceInfo(set, i, ref data); i++)
            {
                sb.Clear();
                if (!SetupDiGetDeviceInstanceId(set, ref data, sb, sb.Capacity, out _))
                    continue;

                string id = sb.ToString();
                bool mouseOrKeyboard = data.ClassGuid == MouseClass || data.ClassGuid == KeyboardClass;
                if (mouseOrKeyboard && !includeMouseKeyboard) continue;
                if (!mouseOrKeyboard && onlyMouseKeyboard) continue;

                foreach (string n in needles)
                {
                    if (id.Contains(n, StringComparison.OrdinalIgnoreCase))
                    {
                        result.Add(id);
                        break;
                    }
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }

        return result;
    }
}

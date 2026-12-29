using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace LegionPad.Core;

/// <summary>
/// Wakes the controller gyros through Lenovo's own SapientiaUsb.dll (the library Legion Space uses,
/// redistributed by Handheld Companion). Its gyro functions build these packets (from the DLL code):
///   SetLeftGyroStatus(s)            -> 6A 02 [03, s]     (= the enable LegionPad already sent raw)
///   SetRightGyroStatus(s)           -> 6A 02 [04, s]
///   SetGyroSensorDataOnorOff(d, s)  -> 6A 07 [d, s]      (Handheld Companion sends s = 2 here)
/// Which value of s means "streaming on" isn't documented, so the wake tries 1 and 2 and keeps
/// whichever made the gyros stream. All calls run off the input loop: the DLL talks to the
/// controller synchronously and can block for a while.
/// </summary>
public static class LenovoGyroWake
{
    private const string DllName = "SapientiaUsb.dll";

    [DllImport(DllName, EntryPoint = "Init", CallingConvention = CallingConvention.Winapi)]
    private static extern void Init();

    [DllImport(DllName, EntryPoint = "FreeSapientiaUsb", CallingConvention = CallingConvention.Winapi)]
    private static extern void FreeSapientiaUsb();

    [DllImport(DllName, EntryPoint = "GetLeftGyroStatus", CallingConvention = CallingConvention.Winapi)]
    private static extern int GetLeftGyroStatus();

    [DllImport(DllName, EntryPoint = "GetRightGyroStatus", CallingConvention = CallingConvention.Winapi)]
    private static extern int GetRightGyroStatus();

    [DllImport(DllName, EntryPoint = "SetLeftGyroStatus", CallingConvention = CallingConvention.Winapi)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SetLeftGyroStatus(int status);

    [DllImport(DllName, EntryPoint = "SetRightGyroStatus", CallingConvention = CallingConvention.Winapi)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SetRightGyroStatus(int status);

    [DllImport(DllName, EntryPoint = "SetGyroSensorDataOnorOff", CallingConvention = CallingConvention.Winapi)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SetGyroSensorDataOnorOff(int device, int status);

    [DllImport(DllName, EntryPoint = "GetGyroSensorDataOnorOff", CallingConvention = CallingConvention.Winapi)]
    private static extern int GetGyroSensorDataOnorOff(int device);

    private const int LeftIndex = 3, RightIndex = 4;

    private static readonly object Lock = new();
    private static bool _initDone;
    private static bool _dllMissing;
    private static int _busy;

    public static string Status { get; private set; } = "not tried yet";
    public static int Attempts { get; private set; }

    // Written before the first call into the DLL and removed after it returns. If LegionPad dies
    // inside the DLL (a native crash can't be caught), the file is still there at the next start
    // and the wake switches itself off instead of crashing again.
    private static string CrashMarker => Path.Combine(AppSettings.Folder, "lenovo-wake.pending");

    /// <summary>true if the previous run died inside the Lenovo DLL. Clears the marker.</summary>
    public static bool CrashedLastTime()
    {
        try
        {
            if (!File.Exists(CrashMarker)) return false;
            File.Delete(CrashMarker);
            Status = "switched off: LegionPad closed unexpectedly during the last wake";
            return true;
        }
        catch { return false; }
    }

    public static bool DllPresent =>
        File.Exists(Path.Combine(AppContext.BaseDirectory, DllName));

    /// <summary>Send the wake sequence on a worker thread (ignored if one is already running).</summary>
    public static void WakeAsync(int sensorDataValue)
    {
        if (_dllMissing) return;
        if (Interlocked.Exchange(ref _busy, 1) == 1) return;

        var t = new Thread(() =>
        {
            try { Wake(sensorDataValue); }
            finally { Interlocked.Exchange(ref _busy, 0); }
        }) { IsBackground = true, Name = "Lenovo gyro wake" };
        t.Start();
    }

    private static void Wake(int value)
    {
        lock (Lock)
        {
            try
            {
                bool first = !_initDone;
                if (first) MarkPending(true);
                if (!_initDone)
                {
                    Init();          // same as Handheld Companion's LegionGo.Device_Inserted
                    _initDone = true;
                    Thread.Sleep(200);
                }

                bool l = SetLeftGyroStatus(1);
                bool r = SetRightGyroStatus(1);
                bool dl = SetGyroSensorDataOnorOff(LeftIndex, value);
                bool dr = SetGyroSensorDataOnorOff(RightIndex, value);
                if (first) MarkPending(false);

                Attempts++;
                Status = $"sent (try {Attempts}, data value {value}): enable L {Ok(l)} R {Ok(r)}, data L {Ok(dl)} R {Ok(dr)}";
            }
            catch (DllNotFoundException)
            {
                MarkPending(false);
                _dllMissing = true;
                Status = "SapientiaUsb.dll not found next to LegionPad.exe";
            }
            catch (EntryPointNotFoundException ex)
            {
                MarkPending(false);
                _dllMissing = true;
                Status = "SapientiaUsb.dll is a different version: " + ex.Message;
            }
            catch (Exception ex)
            {
                MarkPending(false);
                Status = "failed: " + ex.GetType().Name + " " + ex.Message;
            }
        }
    }

    /// <summary>What the controller reports right now (for Diagnostics). Blocks briefly.</summary>
    public static string ReadState()
    {
        if (_dllMissing) return Status;
        lock (Lock)
        {
            try
            {
                if (!_initDone)
                {
                    Init();
                    _initDone = true;
                    Thread.Sleep(200);
                }
                return $"gyro status L {GetLeftGyroStatus()} R {GetRightGyroStatus()}   " +
                       $"sensor data L {GetGyroSensorDataOnorOff(LeftIndex)} R {GetGyroSensorDataOnorOff(RightIndex)}";
            }
            catch (Exception ex)
            {
                return "read failed: " + ex.GetType().Name + " " + ex.Message;
            }
        }
    }

    public static void Shutdown()
    {
        lock (Lock)
        {
            if (!_initDone) return;
            try { FreeSapientiaUsb(); } catch { }
            _initDone = false;
        }
    }

    private static void MarkPending(bool on)
    {
        try
        {
            if (on) { Directory.CreateDirectory(AppSettings.Folder); File.WriteAllText(CrashMarker, DateTime.Now.ToString("O")); }
            else if (File.Exists(CrashMarker)) File.Delete(CrashMarker);
        }
        catch { }
    }

    private static string Ok(bool b) => b ? "ok" : "no";
}

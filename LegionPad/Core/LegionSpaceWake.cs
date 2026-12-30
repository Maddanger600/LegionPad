using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace LegionPad.Core;

/// <summary>
/// Fallback gyro wake: the controllers only start streaming motion once Legion Space's main
/// window opens (and stop again after signing out). If the gyros are still silent after
/// LegionPad's own wake commands, open Legion Space minimized, wait until motion arrives,
/// then close it again (only if LegionPad was the one that opened it) and give the focus back.
/// </summary>
public static class LegionSpaceWake
{
    public const string DefaultPath = @"C:\Program Files\Lenovo\LegionSpace\LegionSpace.exe";

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int cmd);
    private const int SW_MINIMIZE = 6;

    private static int _busy;
    public static string Status { get; private set; } = "not needed yet";
    public static bool Running => Volatile.Read(ref _busy) == 1;
    /// <summary>Environment.TickCount64 when LegionPad last closed Legion Space (0 = never).</summary>
    public static long ClosedAtTicks;

    /// <param name="gyrosAwake">Polled to see whether motion is streaming.</param>
    /// <param name="close">Close Legion Space again once the gyros are awake.</param>
    public static void WakeAsync(string path, Func<bool> gyrosAwake, bool close)
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) return;
        var t = new Thread(() =>
        {
            try { Run(path, gyrosAwake, close); }
            catch (Exception ex) { Status = "failed: " + ex.Message; }
            finally { Interlocked.Exchange(ref _busy, 0); }
        }) { IsBackground = true, Name = "Legion Space wake" };
        t.Start();
    }

    private static void Run(string path, Func<bool> gyrosAwake, bool close)
    {
        Interlocked.Exchange(ref ClosedAtTicks, 0);
        if (string.IsNullOrWhiteSpace(path)) path = DefaultPath;
        if (!File.Exists(path)) { Status = "Legion Space not found at " + path; return; }

        bool wasRunning = Process.GetProcessesByName("LegionSpace").Length > 0;
        IntPtr previous = GetForegroundWindow();

        Status = wasRunning ? "bringing up Legion Space…" : "opening Legion Space…";
        // starting it again while it runs in the tray brings its window up, which is what wakes the gyros
        using (Process.Start(new ProcessStartInfo(path)
               {
                   UseShellExecute = true,
                   WindowStyle = ProcessWindowStyle.Minimized,
                   WorkingDirectory = Path.GetDirectoryName(path)!,
               })) { }

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 25000 && !gyrosAwake()) Thread.Sleep(250);
        bool awake = gyrosAwake();

        Thread.Sleep(1500); // let Legion Space finish its controller setup before closing it

        foreach (Process p in Process.GetProcessesByName("LegionSpace"))
        {
            using (p)
            {
                try
                {
                    if (close && !wasRunning)
                    {
                        p.CloseMainWindow();
                        if (!p.WaitForExit(5000)) p.Kill();
                    }
                    else if (p.MainWindowHandle != IntPtr.Zero)
                    {
                        ShowWindow(p.MainWindowHandle, SW_MINIMIZE);
                    }
                }
                catch { }
            }
        }

        if (close && !wasRunning) Interlocked.Exchange(ref ClosedAtTicks, Environment.TickCount64);
        if (previous != IntPtr.Zero) SetForegroundWindow(previous);

        Status = awake
            ? $"gyros woke after {sw.ElapsedMilliseconds / 1000.0:0.0} s with Legion Space" + (close && !wasRunning ? " (closed it again)" : "")
            : "Legion Space opened but the gyros stayed silent";
    }
}

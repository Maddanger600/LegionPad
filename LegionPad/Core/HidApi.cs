using System;
using System.Runtime.InteropServices;

namespace LegionPad.Core;

/// <summary>
/// Minimal bindings to hidapi.dll (the same native build Handheld Companion ships),
/// so reports come back byte-for-byte as Handheld Companion sees them.
/// </summary>
internal static class HidApi
{
    private const string Dll = "hidapi.dll";

    [StructLayout(LayoutKind.Sequential)]
    public struct HidDeviceInfo
    {
        public IntPtr path;
        public ushort vendor_id;
        public ushort product_id;
        public IntPtr serial_number;
        public ushort release_number;
        public IntPtr manufacturer_string;
        public IntPtr product_string;
        public ushort usage_page;
        public ushort usage;
        public int interface_number;
        public IntPtr next;
    }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int hid_init();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr hid_enumerate(ushort vendor_id, ushort product_id);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void hid_free_enumeration(IntPtr devs);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr hid_open_path([In, MarshalAs(UnmanagedType.LPStr)] string path);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int hid_read_timeout(IntPtr device, [Out] byte[] data, UIntPtr length, int milliseconds);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int hid_write(IntPtr device, [In] byte[] data, UIntPtr length);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void hid_close(IntPtr device);

    // ---- used to pick the interface with a 64-byte input report, like Handheld Companion ----

    [StructLayout(LayoutKind.Sequential)]
    public struct HIDP_CAPS
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFile(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetPreparsedData(IntPtr hDevice, out IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern int HidP_GetCaps(IntPtr preparsedData, out HIDP_CAPS capabilities);

    private static readonly IntPtr InvalidHandle = new(-1);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(IntPtr hFile, byte[] lpBuffer, uint nNumberOfBytesToWrite, out uint written, IntPtr overlapped);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_SetOutputReport(IntPtr hDevice, byte[] report, uint length);

    /// <summary>Fallback output path: WriteFile, then HidD_SetOutputReport, on a fresh read/write handle.</summary>
    public static bool WriteOutputReport(string path, byte[] report, out string how)
    {
        const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000;
        IntPtr h = CreateFile(path, GENERIC_READ | GENERIC_WRITE, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (h == IntPtr.Zero || h == InvalidHandle)
        {
            how = $"open for write failed (Win32 {Marshal.GetLastWin32Error()})";
            return false;
        }

        try
        {
            if (WriteFile(h, report, (uint)report.Length, out _, IntPtr.Zero))
            {
                how = "WriteFile";
                return true;
            }
            int e1 = Marshal.GetLastWin32Error();

            if (HidD_SetOutputReport(h, report, (uint)report.Length))
            {
                how = "HidD_SetOutputReport";
                return true;
            }
            how = $"WriteFile {e1}, SetOutputReport {Marshal.GetLastWin32Error()}";
            return false;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    /// <summary>Input report length of a HID path, or 0 if it can't be read.</summary>
    public static int GetInputReportLength(string path) => TryGetCaps(path, out HIDP_CAPS c) ? c.InputReportByteLength : 0;

    /// <summary>Output report length of a HID path, or 0 if it can't be read.</summary>
    public static int GetOutputReportLength(string path) => TryGetCaps(path, out HIDP_CAPS c) ? c.OutputReportByteLength : 0;

    private static bool TryGetCaps(string path, out HIDP_CAPS caps)
    {
        caps = default;

        // access 0 + share read/write: query only, never conflicts with other readers
        IntPtr h = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (h == IntPtr.Zero || h == InvalidHandle)
            return false;

        try
        {
            if (!HidD_GetPreparsedData(h, out IntPtr pre))
                return false;
            try
            {
                const int HIDP_STATUS_SUCCESS = 0x00110000;
                return HidP_GetCaps(pre, out caps) == HIDP_STATUS_SUCCESS;
            }
            finally
            {
                HidD_FreePreparsedData(pre);
            }
        }
        finally
        {
            CloseHandle(h);
        }
    }
}

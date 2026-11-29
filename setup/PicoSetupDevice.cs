using Microsoft.Win32;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

internal static class PicoSetupDevice
{
    private static readonly Guid DisplayClass = new Guid("4d36e968-e325-11ce-bfc1-08002be10318");
    private static readonly Regex NodeId = new Regex(@"^ROOT\\MTTVDD\\[0-9A-F]{4}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfo
    {
        public uint Size;
        public Guid Class;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiCreateDeviceInfoList(ref Guid classGuid, IntPtr hwnd);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiCreateDeviceInfoW(IntPtr list, string name, ref Guid guid, string desc, IntPtr hwnd,
        uint flags, ref DeviceInfo info);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiSetDeviceRegistryPropertyW(IntPtr list, ref DeviceInfo info, uint property, byte[] value, uint size);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInstanceIdW(IntPtr list, ref DeviceInfo info, StringBuilder id, uint capacity, IntPtr needed);
    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiCallClassInstaller(uint function, IntPtr list, ref DeviceInfo info);
    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr list);

    internal static string Existing()
    {
        using (var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
        using (var root = machine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\ROOT\MTTVDD"))
        {
            if (root == null) return null;
            string[] hooks = root.GetSubKeyNames();
            if (hooks.Length == 0) return null;
            if (hooks.Length != 1 || !NodeId.IsMatch(@"ROOT\MTTVDD\" + hooks[0]))
                throw new InvalidOperationException("检测到多块虚拟设备或异常设备实例。安装程序不会替换它们。");
            return @"ROOT\MTTVDD\" + hooks[0].ToUpperInvariant();
        }
    }

    internal static string Register()
    {
        if (Existing() != null) throw new InvalidOperationException("虚拟设备列表在安装期间发生了变化。");
        Guid guid = DisplayClass;
        IntPtr list = SetupDiCreateDeviceInfoList(ref guid, IntPtr.Zero);
        if (list == new IntPtr(-1) || list == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var info = new DeviceInfo { Size = (uint)Marshal.SizeOf(typeof(DeviceInfo)) };
            byte[] hardware = Encoding.Unicode.GetBytes("ROOT\\MttVDD\0\0");
            var id = new StringBuilder(256);
            if (!SetupDiCreateDeviceInfoW(list, "MttVDD", ref guid, null, IntPtr.Zero, 1, ref info) ||
                !SetupDiSetDeviceRegistryPropertyW(list, ref info, 1, hardware, (uint)hardware.Length) ||
                !SetupDiGetDeviceInstanceIdW(list, ref info, id, (uint)id.Capacity, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if (!NodeId.IsMatch(id.ToString())) throw new InvalidOperationException("Windows 返回了非预期的设备实例。");
            if (!SetupDiCallClassInstaller(0x19, list, ref info)) throw new Win32Exception(Marshal.GetLastWin32Error());
            return id.ToString().ToUpperInvariant();
        }
        finally { SetupDiDestroyDeviceInfoList(list); }
    }

    internal static bool Install(string inf, bool bind)
    {
        if (!Path.IsPathRooted(inf) || !String.Equals(Path.GetFileName(inf), "MttVDD.inf", StringComparison.OrdinalIgnoreCase) || inf.Contains("\""))
            throw new InvalidOperationException("Invalid INF path.");
        int result = Run("/add-driver \"" + inf + "\"" + (bind ? " /install" : ""));
        if (result != 0 && result != 3010)
            throw new InvalidOperationException("Windows 未接受上游驱动（PnPUtil " + result + "）。没有更改签名或安全设置。");
        return result == 3010;
    }

    internal static void RemoveCreated(string created)
    {
        if (!NodeId.IsMatch(created) || !String.Equals(Existing(), created, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Could not verify the newly created device for rollback.");
        int result = Run("/remove-device " + created);
        if (result != 0 && result != 3010) throw new InvalidOperationException("New device cleanup failed: " + result);
    }

    private static int Run(string arguments)
    {
        string system = Environment.SystemDirectory;
        var info = new ProcessStartInfo(Path.Combine(system, "pnputil.exe"), arguments) {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = system };
        using (Process process = Process.Start(info))
        {
            if (process == null || !process.WaitForExit(90000)) throw new InvalidOperationException("等待 Windows 安装驱动超时；请先核对设备状态。");
            return process.ExitCode;
        }
    }
}

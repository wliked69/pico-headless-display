using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

internal static class PicoMonitorAttachment
{
    // Some DP monitors leave a cached CCD target after the power button is pressed.
    // Only the optional calibrated probe recognizes this exact association failure.
    private const uint NoMonitors = 0xC02625E5u; // ERROR_GRAPHICS_NO_MONITORS_CORRESPOND_TO_DISPLAY_DEVICE
    internal const uint ExternalDp = 10; // DISPLAYCONFIG_OUTPUT_TECHNOLOGY_DISPLAYPORT_EXTERNAL

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public uint Size;
        public Rect Bounds, WorkArea;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Source;
    }

    private delegate bool MonitorCallback(IntPtr monitor, IntPtr dc, IntPtr bounds, IntPtr context);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr rect, MonitorCallback cb, IntPtr context);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr monitor, out uint count);

    private static bool Same(string a, string b)
    {
        return String.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCalibrated(PicoDisplayApi.Output output, PicoGuardProfile profile)
    {
        if (!output.IsPhysicalCandidate || !Same(output.AdapterPath, profile.AdapterPath) ||
            string.IsNullOrEmpty(output.GdiName)) return false;
        return Same(output.MonitorPath, profile.MonitorPath) ||
            (string.IsNullOrEmpty(output.MonitorPath) &&
             Same(output.GdiName, profile.SourceName));
    }

    private static bool PhysicallyAbsent(bool success, uint count, uint error)
    {
        return success ? count == 0 : error == NoMonitors;
    }

    internal static int PhysicalCount(List<PicoDisplayApi.Output> outputs, PicoGuardProfile profile, out bool verifiedRealPanel)
    {
        verifiedRealPanel = false;
        int count = outputs.FindAll(x => x.IsPhysicalCandidate).Count;
        // Windows clone paths can share one source. Never infer a power-off from a shared source.
        var calibrated = outputs.FindAll(x => IsCalibrated(x, profile) &&
            outputs.FindAll(y => y.Available && Same(x.GdiName, y.GdiName)).Count == 1);
        if (calibrated.Count == 0) return count;
        Predicate<PicoDisplayApi.Output> exactPanel = x => Same(x.MonitorPath, profile.MonitorPath) &&
            Same(x.MonitorName, profile.PhysicalName);
        if (!profile.DpPowerProbe)
        {
            verifiedRealPanel = calibrated.Exists(exactPanel);
            return count;
        }
        calibrated.RemoveAll(x => x.Technology != ExternalDp);
        if (calibrated.Count == 0) return count;
        var absent = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool enumerated = EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, dc, bounds, context) => {
            var info = new MonitorInfo { Size = (uint)Marshal.SizeOf(typeof(MonitorInfo)) };
            if (GetMonitorInfo(monitor, ref info) && calibrated.Exists(x =>
                String.Equals(x.GdiName, info.Source, StringComparison.OrdinalIgnoreCase)))
            {
                uint attached;
                bool ok = GetNumberOfPhysicalMonitorsFromHMONITOR(monitor, out attached);
                uint error = ok ? 0 : unchecked((uint)Marshal.GetLastWin32Error());
                if (PhysicallyAbsent(ok, attached, error)) absent.Add(info.Source);
                else if (ok && attached > 0) present.Add(info.Source);
            }
            return true;
        }, IntPtr.Zero);
        if (!enumerated) return count;
        verifiedRealPanel = calibrated.Exists(x => exactPanel(x) &&
            present.Contains(x.GdiName) && !absent.Contains(x.GdiName));
        // Other monitors and generic/transient driver errors still count as present.
        return count - calibrated.FindAll(x => absent.Contains(x.GdiName)).Count;
    }

    internal static void SelfTest()
    {
        if (!PhysicallyAbsent(false, 0, NoMonitors) || !PhysicallyAbsent(true, 0, 0) ||
            PhysicallyAbsent(true, 1, 0) || PhysicallyAbsent(false, 0, 31) ||
            PhysicallyAbsent(false, 0, 0xC0262589u))
            throw new InvalidOperationException("Monitor association checks failed");
        Console.WriteLine("5 monitor-association checks passed.");
    }
}

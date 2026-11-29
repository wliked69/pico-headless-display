using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;

internal static class PicoDisplayApi
{
    private const uint ActivePaths = 2;
    private const int InsufficientBuffer = 122;

    [StructLayout(LayoutKind.Sequential)]
    internal struct Luid { public uint Low; public int High; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rational { public uint Num, Den; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Source
    {
        public Luid Adapter;
        public uint Id, ModeIndex, Status;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Target
    {
        public Luid Adapter;
        public uint Id, ModeIndex, OutputTechnology, Rotation, Scaling;
        public Rational Refresh;
        public uint Scanline;
        public int Available;
        public uint Status;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PathInfo { public Source Source; public Target Target; public uint Flags; }

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct ModeInfo
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(4)] public uint Id;
        [FieldOffset(8)] public Luid Adapter;
        // This overlay is read only for a DISPLAYCONFIG_SOURCE_MODE.
        [FieldOffset(16)] public uint Width;
        [FieldOffset(20)] public uint Height;
        [FieldOffset(28)] public int X;
        [FieldOffset(32)] public int Y;
        [FieldOffset(56)] public ulong Alignment;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Header { public uint Type, Size; public Luid Adapter; public uint Id; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct AdapterName
    {
        public Header Head;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Path;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SourceName
    {
        public Header Head;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TargetName
    {
        public Header Head;
        public uint Flags, Technology;
        public ushort Manufacturer, Product;
        public uint Instance;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Friendly;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Path;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ColorInfo2
    {
        public Header Head;
        public uint Flags, Encoding, Bits, Mode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HdrState { public Header Head; public uint Value; }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint paths, [Out] PathInfo[] pathInfo,
        ref uint modes, [Out] ModeInfo[] modeInfo, IntPtr topology);
    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    private static extern int GetAdapter(ref AdapterName packet);
    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    private static extern int GetSource(ref SourceName packet);
    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    private static extern int GetTarget(ref TargetName packet);
    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    private static extern int GetColor(ref ColorInfo2 packet);
    [DllImport("user32.dll", EntryPoint = "DisplayConfigSetDeviceInfo")]
    private static extern int SetColor(ref HdrState packet);

    internal sealed class Output
    {
        public Luid Adapter;
        public uint Id, Technology, Width, Height;
        public uint RateNumerator, RateDenominator;
        public bool Available, IsVirtual, IsKnownOtherVirtual, HasPosition;
        public double Hz;
        public int X, Y, ColorError;
        public string AdapterPath, MonitorPath, MonitorName, GdiName;
        public bool HdrSupported, HdrUserEnabled, HdrActive;
        public uint Bits;

        public bool IsPhysicalCandidate
        {
            get { return Available && !IsVirtual && !IsKnownOtherVirtual; }
        }

        public string Summary()
        {
            return string.Format(CultureInfo.InvariantCulture,
                "{0} {1} {2}x{3}@{4:F3}Hz available={5} hdrSupported={6} hdrEnabled={7} hdrActive={8} bpc={9} colorApi={10} adapter={11} pos={12},{13} source={14}",
                IsVirtual ? "MTTVDD" : IsKnownOtherVirtual ? "OTHER_VIRTUAL" : "PHYSICAL_OR_UNKNOWN",
                MonitorName, Width, Height, Hz, Available, HdrSupported, HdrUserEnabled, HdrActive,
                Bits, ColorError, AdapterPath, X, Y, GdiName);
        }
    }

    private static Header Packet<T>(uint type, Luid adapter, uint id)
    {
        return new Header { Type = type, Size = (uint)Marshal.SizeOf(typeof(T)), Adapter = adapter, Id = id };
    }

    private static bool Has(string source, string value)
    {
        return !string.IsNullOrEmpty(source) && source.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    internal static List<Output> Read()
    {
        if (Marshal.SizeOf(typeof(PathInfo)) != 72 || Marshal.SizeOf(typeof(ModeInfo)) != 64 ||
            Marshal.SizeOf(typeof(ColorInfo2)) != 36 || Marshal.SizeOf(typeof(TargetName)) != 420)
            throw new InvalidOperationException("Unexpected DisplayConfig ABI");

        for (int i = 0; i < 5; i++)
        {
            uint count, nModes;
            int rc = GetDisplayConfigBufferSizes(ActivePaths, out count, out nModes);
            if (rc != 0) throw new InvalidOperationException("GetDisplayConfigBufferSizes: " + rc);
            if (count > 128 || nModes > 512) throw new InvalidOperationException("Unexpected display topology size");
            if (count == 0) return new List<Output>();
            // Supply non-null storage, even when Windows initially reports zero paths.
            PathInfo[] paths = new PathInfo[Math.Max(1u, count)];
            ModeInfo[] modes = new ModeInfo[Math.Max(1u, nModes)];
            rc = QueryDisplayConfig(ActivePaths, ref count, paths, ref nModes, modes, IntPtr.Zero);
            if (rc == InsufficientBuffer) continue;
            if (rc != 0) throw new InvalidOperationException("QueryDisplayConfig: " + rc);

            var result = new List<Output>();
            for (int j = 0; j < count; j++)
            {
                PathInfo path = paths[j];
                if ((path.Flags & 1) == 0) continue;
                Target t = path.Target;
                var adapter = new AdapterName { Head = Packet<AdapterName>(4, t.Adapter, 0) };
                var source = new SourceName { Head = Packet<SourceName>(1, path.Source.Adapter, path.Source.Id) };
                var monitor = new TargetName { Head = Packet<TargetName>(2, t.Adapter, t.Id) };
                int adapterResult = GetAdapter(ref adapter);
                int sourceResult = GetSource(ref source);
                int monitorResult = GetTarget(ref monitor);
                var color = new ColorInfo2 { Head = Packet<ColorInfo2>(15, t.Adapter, t.Id) };
                int colorResult = GetColor(ref color);
                bool ours = adapterResult == 0 && PicoGuardProfile.IsMttAdapter(adapter.Path);
                bool other = !ours && (t.OutputTechnology == 15 || t.OutputTechnology == 17 ||
                    Has(adapter.Path, "PICOVIRTUALDISPLAYDRIVER") || Has(adapter.Path, "ORAYIDD"));
                var output = new Output {
                    Adapter = t.Adapter, Id = t.Id, Technology = t.OutputTechnology, Available = t.Available != 0,
                    IsVirtual = ours, IsKnownOtherVirtual = other, AdapterPath = adapter.Path,
                    MonitorName = monitorResult == 0 ? monitor.Friendly : "(unknown)", MonitorPath = monitor.Path,
                    GdiName = sourceResult == 0 ? source.Name : null,
                    RateNumerator = t.Refresh.Num, RateDenominator = t.Refresh.Den,
                    Hz = t.Refresh.Den == 0 ? 0 : (double)t.Refresh.Num / t.Refresh.Den,
                    ColorError = colorResult, HdrSupported = colorResult == 0 && (color.Flags & 16) != 0,
                    HdrUserEnabled = colorResult == 0 && (color.Flags & 32) != 0,
                    HdrActive = colorResult == 0 && color.Mode == 2, Bits = colorResult == 0 ? color.Bits : 0
                };
                if (path.Source.ModeIndex < nModes && modes[path.Source.ModeIndex].Type == 1)
                {
                    ModeInfo mode = modes[path.Source.ModeIndex];
                    output.Width = mode.Width;
                    output.Height = mode.Height;
                    output.X = mode.X;
                    output.Y = mode.Y;
                    output.HasPosition = true;
                }
                result.Add(output);
            }
            return result;
        }
        throw new InvalidOperationException("Display topology continued changing");
    }

    internal static int EnsureVirtualHdr(PicoGuardProfile profile, PicoInheritedMode expected)
    {
        List<Output> modes = Read().FindAll(x => x.IsVirtual && x.Available);
        if (modes.Count != 1 || !profile.MatchesAdapter(modes[0].AdapterPath) || !expected.Fits(modes[0]) || !modes[0].HdrSupported)
            throw new InvalidOperationException("A single verified matching HDR-capable MttVDD target is required");
        Output target = modes[0];
        if (target.HdrUserEnabled && target.HdrActive) return 0;
        var packet = new HdrState { Head = Packet<HdrState>(16, target.Adapter, target.Id), Value = 1 };
        return SetColor(ref packet);
    }
}

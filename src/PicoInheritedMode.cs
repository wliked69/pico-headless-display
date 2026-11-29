using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Xml;

internal sealed class PicoInheritedMode
{
    private const string VddRegistry = @"SOFTWARE\MikeTheTech\VirtualDisplayDriver";
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    internal readonly uint Width, Height, Numerator, Denominator;
    internal double Hz { get { return (double)Numerator / Denominator; } }
    internal string Display { get { return Width + "x" + Height + " @ " + Hz.ToString("0.####", Invariant) + " Hz"; } }

    private PicoInheritedMode(uint w, uint h, uint num, uint den)
    { Width = w; Height = h; Numerator = num; Denominator = den; }

    internal static PicoInheritedMode Create(uint w, uint h, uint num, uint den)
    {
        double hz = den == 0 ? 0 : (double)num / den;
        if (w < 320 || h < 200 || w > 16384 || h > 16384 || hz < 10 || hz > 1000) return null;
        uint a = num, b = den;
        while (b != 0) { uint rem = a % b; a = b; b = rem; }
        return new PicoInheritedMode(w, h, num / a, den / a);
    }

    internal static PicoDisplayApi.Output PhysicalPrimary(List<PicoDisplayApi.Output> outputs)
    {
        // Windows places the primary desktop source at (0,0). Refuse a clone or an
        // ambiguous topology instead of sampling the VDD or a non-primary display.
        var origin = outputs.FindAll(x => x.Available && x.HasPosition && x.X == 0 && x.Y == 0);
        return origin.Count == 1 && origin[0].IsPhysicalCandidate ? origin[0] : null;
    }

    internal static PicoInheritedMode From(PicoDisplayApi.Output output)
    {
        return output == null ? null : Create(output.Width, output.Height, output.RateNumerator, output.RateDenominator);
    }

    internal bool Fits(PicoDisplayApi.Output output)
    {
        return output != null && output.Available && Width == output.Width && Height == output.Height && Math.Abs(Hz - output.Hz) < 0.015;
    }

    internal string Serialize()
    { return String.Format(Invariant, "{0},{1},{2},{3}", Width, Height, Numerator, Denominator); }

    internal static PicoInheritedMode Parse(string value)
    {
        if (String.IsNullOrEmpty(value)) return null;
        string[] parts = value.Trim().Split(',');
        uint w, h, n, d;
        return parts.Length == 4 && UInt32.TryParse(parts[0], NumberStyles.None, Invariant, out w) &&
            UInt32.TryParse(parts[1], NumberStyles.None, Invariant, out h) &&
            UInt32.TryParse(parts[2], NumberStyles.None, Invariant, out n) &&
            UInt32.TryParse(parts[3], NumberStyles.None, Invariant, out d) ? Create(w, h, n, d) : null;
    }

    internal string VddXml()
    {
        var settings = new XmlWriterSettings { OmitXmlDeclaration = true, Indent = true };
        var result = new StringBuilder();
        using (XmlWriter writer = XmlWriter.Create(result, settings))
        {
            writer.WriteStartElement("vdd_settings");
            writer.WriteStartElement("monitors");
            writer.WriteElementString("count", "1");
            writer.WriteEndElement();
            writer.WriteStartElement("gpu");
            writer.WriteElementString("friendlyname", "default");
            writer.WriteEndElement();
            writer.WriteStartElement("resolutions");
            writer.WriteStartElement("resolution");
            writer.WriteElementString("width", Width.ToString(Invariant));
            writer.WriteElementString("height", Height.ToString(Invariant));
            writer.WriteElementString("refresh_rate", Hz.ToString("0.####", Invariant));
            writer.WriteEndElement();
            writer.WriteEndElement();
            writer.WriteStartElement("options");
            writer.WriteElementString("HardwareCursor", "true");
            writer.WriteElementString("CustomEdid", "false");
            writer.WriteElementString("HDRPlus", "false");
            writer.WriteElementString("SDR10bit", "false");
            writer.WriteElementString("logging", "false");
            writer.WriteEndElement();
            writer.WriteEndElement();
        }
        return result.ToString();
    }

    internal static void WriteAtomic(string path, string content)
    {
        var parent = new DirectoryInfo(Path.GetDirectoryName(path));
        if (!parent.Exists || (parent.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The managed settings directory is not a regular directory.");
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Refusing to replace a linked settings file.");
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var f = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(f, new UTF8Encoding(false))) writer.Write(content);
        try
        {
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    internal static void Stage(string baseDirectory, PicoInheritedMode mode)
    {
        string directory = Path.Combine(baseDirectory, "vdd");
        using (var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
        using (var key = machine.OpenSubKey(VddRegistry))
        {
            if (key == null || !String.Equals(key.GetValue("VDDPATH") as string, directory, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("MttVDD no longer uses the profile managed by this installer.");
        }
        WriteAtomic(Path.Combine(directory, "vdd_settings.xml"), mode.VddXml());
    }

    internal static void SelfTest()
    {
        var first = new PicoDisplayApi.Output { Available = true, HasPosition = true, Width = 2560,
            Height = 1440, RateNumerator = 60000, RateDenominator = 1001 };
        var second = new PicoDisplayApi.Output { Available = true, HasPosition = true, X = 2560,
            Width = 3840, Height = 2160, RateNumerator = 160000, RateDenominator = 1000 };
        var virtualOutput = new PicoDisplayApi.Output { Available = true, HasPosition = true, IsVirtual = true };
        var list = new List<PicoDisplayApi.Output> { first, second };
        PicoInheritedMode a = From(PhysicalPrimary(list));
        first.X = -2560;
        second.X = 0;
        PicoInheritedMode b = From(PhysicalPrimary(list));
        list.Add(virtualOutput);
        if (a == null || b == null || a.Width != 2560 || !a.VddXml().Contains("59.9401") ||
            b.Serialize() != "3840,2160,160,1" || !b.VddXml().Contains("<refresh_rate>160</refresh_rate>") ||
            PhysicalPrimary(list) != null || PhysicalPrimary(new List<PicoDisplayApi.Output> { virtualOutput }) != null ||
            Parse("3840,2160,0,0") != null || Parse(a.Serialize()).Serialize() != a.Serialize())
            throw new InvalidOperationException("Primary-mode inheritance checks failed.");
        Console.WriteLine("Primary changes, fractional Hz, clone rejection and VDD profile checks passed.");
    }
}

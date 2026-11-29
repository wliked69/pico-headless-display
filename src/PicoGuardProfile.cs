using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

// Captured on the target PC at install time, not included in releases.
internal sealed class PicoGuardProfile
{
    internal const string FileName = "guard-profile.txt";
    internal const string PendingName = "pending-setup-edition.txt";
    internal const string ProductFolder = "PicoHeadlessDisplay";
    private const string EnumRoot = @"SYSTEM\CurrentControlSet\Enum\ROOT\MTTVDD";
    private const string DevicePrefix = @"ROOT\MTTVDD\";
    private const string ClassId = "{4d36e968-e325-11ce-bfc1-08002be10318}";
    private static readonly Regex UnitId = new Regex(@"^[0-9A-F]{4}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex InfId = new Regex(@"^oem[0-9]+\.inf$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ClassDriver = new Regex("^" + Regex.Escape(ClassId) + @"\\[0-9]{4}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

    private readonly string unit, inf, edition;
    internal readonly string PhysicalName, MonitorPath, AdapterPath, SourceName;
    internal readonly bool DpPowerProbe;
    internal readonly PicoInheritedMode InitialMode;

    private PicoGuardProfile(string unit, string inf, string edition, string physicalName,
        string monitorPath, string adapterPath, string sourceName, bool dpPowerProbe, PicoInheritedMode initialMode)
    {
        if (!UnitId.IsMatch(unit) || !InfId.IsMatch(inf) || (edition != "TMP" && edition != "Standard") ||
            !SafeValue(physicalName, 64) || !SafeValue(monitorPath, 256) || !SafeValue(adapterPath, 256) ||
            !SafeValue(sourceName, 32) || !monitorPath.StartsWith(@"\\?\DISPLAY#", StringComparison.OrdinalIgnoreCase) ||
            !Regex.IsMatch(sourceName, @"^\\\\\.\\DISPLAY[0-9]+$", RegexOptions.IgnoreCase) || initialMode == null)
            throw new InvalidOperationException("The local display profile is invalid.");
        this.unit = unit.ToUpperInvariant();
        this.inf = inf.ToLowerInvariant();
        this.edition = edition;
        PhysicalName = physicalName;
        MonitorPath = monitorPath;
        AdapterPath = adapterPath;
        SourceName = sourceName;
        DpPowerProbe = dpPowerProbe;
        InitialMode = initialMode;
    }

    internal string Instance { get { return DevicePrefix + unit; } }
    internal string AppName { get { return edition == "TMP" ? "PICO Connect TMP" : "PICO Connect"; } }

    internal static bool IsMttAdapter(string path)
    {
        const string root = @"\\?\ROOT#MTTVDD#";
        return !String.IsNullOrEmpty(path) && path.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
            path.Length > root.Length + 4 && path[root.Length + 4] == '#' && UnitId.IsMatch(path.Substring(root.Length, 4));
    }

    internal bool MatchesAdapter(string path)
    {
        return !String.IsNullOrEmpty(path) && path.StartsWith(@"\\?\ROOT#MTTVDD#" + unit + "#", StringComparison.OrdinalIgnoreCase);
    }

    private static bool SafeValue(string value, int maximum)
    {
        if (String.IsNullOrWhiteSpace(value) || value.Length > maximum || value == "(unknown)") return false;
        foreach (char character in value) if (Char.IsControl(character)) return false;
        return true;
    }

    private static string ValidatedInf(RegistryKey machine, RegistryKey node)
    {
        if (node == null) return null;
        var hardware = node.GetValue("HardwareID") as string[];
        string link = node.GetValue("Driver") as string;
        if (hardware == null || !Array.Exists(hardware, x => String.Equals(x, @"ROOT\MttVDD", StringComparison.OrdinalIgnoreCase)) ||
            String.IsNullOrEmpty(link) || !ClassDriver.IsMatch(link)) return null;
        using (var entry = machine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\" + link))
        {
            if (entry == null || !String.Equals(entry.GetValue("ProviderName") as string,
                "MikeTheTech", StringComparison.OrdinalIgnoreCase)) return null;
            string published = entry.GetValue("InfPath") as string;
            return published != null && InfId.IsMatch(published) ? published : null;
        }
    }

    internal bool ValidateDevice()
    {
        using (var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
        using (var node = machine.OpenSubKey(EnumRoot + "\\" + unit))
            return String.Equals(ValidatedInf(machine, node), inf, StringComparison.OrdinalIgnoreCase);
    }

    internal static PicoGuardProfile Capture(string edition, bool dpPowerProbe)
    {
        string unit = null, inf = null;
        using (var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
        using (var root = machine.OpenSubKey(EnumRoot))
        {
            if (root != null)
                foreach (string name in root.GetSubKeyNames())
                {
                    if (!UnitId.IsMatch(name)) continue;
                    using (var node = root.OpenSubKey(name))
                    {
                        string found = ValidatedInf(machine, node);
                        if (found == null) continue;
                        if (unit != null) throw new InvalidOperationException("More than one MttVDD device is installed; no adapter was selected.");
                        unit = name;
                        inf = found;
                    }
                }
        }
        if (unit == null) throw new InvalidOperationException("Install a single signed VirtualDrivers MttVDD device first.");
        List<PicoDisplayApi.Output> outputs = PicoDisplayApi.Read();
        PicoDisplayApi.Output panel = PicoInheritedMode.PhysicalPrimary(outputs);
        if (panel == null || outputs.FindAll(x => x.IsVirtual && x.Available).Count > 1)
            throw new InvalidOperationException("Use an unambiguous physical primary display in Extend or single-screen mode.");
        if (String.IsNullOrEmpty(panel.MonitorPath) || String.IsNullOrEmpty(panel.AdapterPath) || String.IsNullOrEmpty(panel.GdiName))
            throw new InvalidOperationException("Windows did not return a complete active physical-monitor identity.");
        if (dpPowerProbe && panel.Technology != PicoMonitorAttachment.ExternalDp)
            throw new InvalidOperationException("The optional power probe only supports an external DisplayPort target.");
        var result = new PicoGuardProfile(unit, inf, edition, panel.MonitorName, panel.MonitorPath, panel.AdapterPath,
            panel.GdiName, dpPowerProbe, PicoInheritedMode.From(panel));
        if (dpPowerProbe)
        {
            bool verified;
            if (PicoMonitorAttachment.PhysicalCount(outputs, result, out verified) < 1 || !verified)
                throw new InvalidOperationException("Windows could not confirm the powered-on DP monitor. Retry with the screen on, or omit the optional power probe.");
        }
        return result;
    }

    internal static PicoGuardProfile CapturePreferred(string edition)
    {
        PicoGuardProfile normal = Capture(edition, false);
        try { return Capture(edition, true); }
        catch (InvalidOperationException) { return normal; }
    }

    private static string Enc(string value) { return Convert.ToBase64String(Utf8.GetBytes(value)); }
    private static string Dec(string value) { return Utf8.GetString(Convert.FromBase64String(value)); }

    internal string[] Serialize()
    {
        return new[] { "schema=1", "node=" + unit, "inf=" + inf, "edition=" + edition,
            "power=" + (DpPowerProbe ? "dp" : "ccd"), "name=" + Enc(PhysicalName), "monitor=" + Enc(MonitorPath),
            "adapter=" + Enc(AdapterPath), "source=" + Enc(SourceName), "initial-mode=" + InitialMode.Serialize() };
    }

    internal static PicoGuardProfile Parse(string[] lines)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        if (lines.Length != 10) throw new InvalidOperationException("Unrecognized local profile schema.");
        foreach (string line in lines)
        {
            int separator = line.IndexOf('=');
            if (separator <= 0 || fields.ContainsKey(line.Substring(0, separator))) throw new InvalidOperationException("Invalid local profile field.");
            fields.Add(line.Substring(0, separator), line.Substring(separator + 1));
        }
        if (fields["schema"] != "1" || (fields["power"] != "dp" && fields["power"] != "ccd"))
            throw new InvalidOperationException("Unrecognized local profile schema or power mode.");
        return new PicoGuardProfile(fields["node"], fields["inf"], fields["edition"], Dec(fields["name"]),
            Dec(fields["monitor"]), Dec(fields["adapter"]), Dec(fields["source"]), fields["power"] == "dp",
            PicoInheritedMode.Parse(fields["initial-mode"]));
    }

    internal static PicoGuardProfile Load(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length > 8192 || (file.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("A regular local display profile is required. Run the installer first.");
        return Parse(File.ReadAllLines(path, Utf8));
    }

    internal static void SelfTest()
    {
        var profile = new PicoGuardProfile("0123", "oem42.inf", "Standard", "Test DP Panel",
            @"\\?\DISPLAY#TST0001#sample", @"\\?\PCI#TEST#example", @"\\.\DISPLAY7", true,
            PicoInheritedMode.Create(1920, 1080, 60, 1));
        var restored = Parse(profile.Serialize());
        if (restored.Instance != @"ROOT\MTTVDD\0123" || restored.AppName != "PICO Connect" ||
            restored.PhysicalName != profile.PhysicalName || restored.MonitorPath != profile.MonitorPath || !restored.DpPowerProbe ||
            !IsMttAdapter(@"\\?\ROOT#MTTVDD#0123#test") || IsMttAdapter(@"\\?\ROOT#MTTVDD#01234#test") ||
            !restored.MatchesAdapter(@"\\?\ROOT#MTTVDD#0123#test") || restored.MatchesAdapter(@"\\?\ROOT#MTTVDD#0124#test"))
            throw new InvalidOperationException("Local profile checks failed.");
        Console.WriteLine("Profile round-trip and device-boundary checks passed.");
    }
}

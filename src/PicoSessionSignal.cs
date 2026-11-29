using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

internal enum PicoSession { Unknown, Idle, Connected }

internal sealed class PicoSessionSignal
{
    private const int MaximumLogRead = 24 * 1024 * 1024;
    private static readonly Regex Line = new Regex(
        @"^\[(?<time>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3})\]\s+\[PSS\]\s+\[[a-z]+\]\s+(?:\[(?<pid>\d+)\|\d+\]\s*(?<file>[A-Za-z0-9_.]+):\d+\s+(?<method>\w+):\s*)?(?<body>[^\r\n]*)$",
        RegexOptions.CultureInvariant);
    private static readonly Regex Startup = new Regex(@"^process id=\s*(\d+)\s*$", RegexOptions.CultureInvariant);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoHandle
    {
        public uint Attributes, CreationLo, CreationHi, AccessLo, AccessHi, WriteLo, WriteHi;
        public uint Volume, SizeHi, SizeLo, Links, IndexHi, IndexLo;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfoHandle information);

    internal sealed class Event
    {
        public int ProcessId;
        public DateTime WhenUtc;
        public PicoSession State;
        public string Kind;
        public PicoDesktopSignal.Update DesktopUpdate;
    }

    private readonly Dictionary<int, Event> active = new Dictionary<int, Event>();
    private readonly Dictionary<int, PicoDesktopSignal> desktops = new Dictionary<int, PicoDesktopSignal>();
    private readonly string livePath, physicalName;
    private long position;
    private string fileIdentity;
    internal PicoDesktop Desktop { get; private set; }

    internal PicoSessionSignal(PicoGuardProfile profile)
    {
        physicalName = profile.PhysicalName;
        livePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            profile.AppName, "logs", "pico_connect_sdk.log");
    }

    private static bool StartsEvent(string body, string direction, string name)
    {
        string head = direction + " event " + name;
        if (!body.StartsWith(head, StringComparison.Ordinal)) return false;
        if (body.Length == head.Length) return true;
        char next = body[head.Length];
        return Char.IsWhiteSpace(next) || next == ',' || next == '{' || next == ':';
    }

    // SDK 2.5.6.7 writes the protobuf DebugString, with an unquoted enum.
    // Only accept the real top-level state field, not data inside any quoted device field.
    private static bool ConnectedResponse(string body)
    {
        const string field = "state_type";
        const string value = "kPICOConnectStateConnected";
        int depth = 0;
        bool quoted = false;
        for (int i = 0; i < body.Length; i++)
        {
            char c = body[i];
            if (quoted)
            {
                if (c == '\\') i++;
                else if (c == '"') quoted = false;
                continue;
            }
            if (c == '"') { quoted = true; continue; }
            if (c == '{') { depth++; continue; }
            if (c == '}') { if (--depth == 0) break; continue; }
            if (depth != 1 || c != 's' || i + field.Length >= body.Length ||
                (i > 0 && !Char.IsWhiteSpace(body[i - 1]) && body[i - 1] != '{') ||
                String.CompareOrdinal(body, i, field, 0, field.Length) != 0) continue;
            int j = i + field.Length;
            while (j < body.Length && Char.IsWhiteSpace(body[j])) j++;
            if (j >= body.Length || body[j++] != ':') continue;
            while (j < body.Length && Char.IsWhiteSpace(body[j])) j++;
            int end = j + value.Length;
            return end <= body.Length && String.CompareOrdinal(body, j, value, 0, value.Length) == 0 &&
                (end == body.Length || Char.IsWhiteSpace(body[end]) || body[end] == '}' || body[end] == ',');
        }
        return false;
    }

    internal static Event Parse(string raw)
    {
        if (raw.IndexOf("ConnectToExternalDeviceResponse", StringComparison.Ordinal) < 0 &&
            raw.IndexOf("DisconnectFromPeerDevice", StringComparison.Ordinal) < 0 &&
            raw.IndexOf("NotifyDisconnect:", StringComparison.Ordinal) < 0 &&
            raw.IndexOf("DisconnectFromService begin", StringComparison.Ordinal) < 0 &&
            raw.IndexOf("process id=", StringComparison.Ordinal) < 0 &&
            !PicoDesktopSignal.MightMatch(raw)) return null;
        Match line = Line.Match(raw.TrimEnd('\r').TrimStart('\uFEFF'));
        if (!line.Success) return null;
        DateTime when;
        if (!DateTime.TryParseExact(line.Groups["time"].Value, "yyyy-MM-dd HH:mm:ss.fff",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out when)) return null;
        string body = line.Groups["body"].Value;
        string file = line.Groups["file"].Value;
        string method = line.Groups["method"].Value;
        int pid;
        PicoSession state = PicoSession.Idle;
        PicoDesktopSignal.Update desktop = null;
        string kind;
        if (!line.Groups["pid"].Success)
        {
            Match startup = Startup.Match(body);
            if (!startup.Success || !Int32.TryParse(startup.Groups[1].Value, out pid)) return null;
            kind = "sdk_start";
        }
        else
        {
            if (!Int32.TryParse(line.Groups["pid"].Value, out pid)) return null;
            if (file == "pico_connect_external.cpp" && method == "SendJsonEvent" &&
                StartsEvent(body, "send", "ConnectToExternalDeviceResponse") && ConnectedResponse(body))
            {
                state = PicoSession.Connected;
                kind = "peer_connected";
            }
            else if (file == "pico_connect_external.cpp" &&
                ((method == "SendJsonEvent" &&
                    (StartsEvent(body, "send", "DisconnectFromPeerDeviceRequest") ||
                     StartsEvent(body, "send", "DisconnectFromPeerDeviceResponse"))) ||
                 (method == "NotifyReceiveEvent" &&
                    (StartsEvent(body, "receive", "DisconnectFromPeerDeviceRequest") ||
                     StartsEvent(body, "receive", "DisconnectFromPeerDeviceResponse")))))
                kind = "peer_disconnected";
            else if ((file == "streaming_client_impl.cpp" && method == "NotifyDisconnect") ||
                (file == "connect_interface.cpp" && method == "DisconnectFromService" &&
                 body.StartsWith("DisconnectFromService begin", StringComparison.Ordinal)))
                kind = "local_transport_closed";
            else if (file == "pico_connect_external.cpp" && (desktop = PicoDesktopSignal.Parse(method, body)) != null)
                kind = "desktop_" + desktop.Type;
            else return null;
        }
        return new Event { WhenUtc = when.ToUniversalTime(), ProcessId = pid, Kind = kind, State = state, DesktopUpdate = desktop };
    }

    private void Remember(Event candidate, IDictionary<int, DateTime> processes)
    {
        DateTime birth;
        if (candidate == null || !processes.TryGetValue(candidate.ProcessId, out birth) ||
            candidate.WhenUtc < birth.AddSeconds(-1) || candidate.WhenUtc > DateTime.UtcNow.AddSeconds(10)) return;
        Apply(candidate);
    }

    private void Apply(Event entry)
    {
        Event previous;
        PicoDesktopSignal desktop;
        if (active.TryGetValue(entry.ProcessId, out previous) &&
            (previous.WhenUtc > entry.WhenUtc || (entry.DesktopUpdate == null && previous.WhenUtc == entry.WhenUtc &&
                previous.Kind == entry.Kind))) return;
        desktops.TryGetValue(entry.ProcessId, out desktop);
        if (entry.DesktopUpdate != null)
        {
            if (desktop != null) desktop.Observe(entry.WhenUtc, entry.DesktopUpdate);
            return;
        }
        if (desktop != null && desktop.LastEvent > entry.WhenUtc) return;
        active[entry.ProcessId] = entry;
        if (entry.State == PicoSession.Connected) desktops[entry.ProcessId] = new PicoDesktopSignal(physicalName);
        else desktops.Remove(entry.ProcessId);
    }

    private static string GetIdentity(FileStream stream)
    {
        FileInfoHandle information;
        if (!GetFileInformationByHandle(stream.SafeFileHandle, out information) ||
            (information.Attributes & (0x10 | 0x400)) != 0)
            throw new IOException("PICO session log file identity could not be verified");
        return information.Volume + ":" + information.IndexHi + ":" + information.IndexLo;
    }

    private static FileStream OpenLog(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("PICO session log is not a regular file");
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    }

    private static long Consume(FileStream stream, long offset, Action<Event> emit)
    {
        long length = stream.Length;
        if (offset > length) offset = 0;
        bool firstPartial = length - offset > MaximumLogRead;
        if (firstPartial) offset = length - MaximumLogRead;
        int remaining = (int)(length - offset);
        if (remaining == 0) return offset;
        stream.Position = offset;
        byte[] data = new byte[remaining];
        int read = 0;
        while (read < data.Length)
        {
            int count = stream.Read(data, read, data.Length - read);
            if (count <= 0) break;
            read += count;
        }
        if (read == 0) return offset;
        int limit = Array.LastIndexOf(data, (byte)'\n', read - 1, read);
        if (limit < 0) return offset;
        int start = firstPartial ? Array.IndexOf(data, (byte)'\n', 0, limit + 1) + 1 : 0;
        for (int i = start; i <= limit; i++)
        {
            if (data[i] != (byte)'\n') continue;
            if (i - start > 20 && i - start < 256 * 1024)
            {
                Event candidate = Parse(Encoding.UTF8.GetString(data, start, i - start));
                if (candidate != null) emit(candidate);
            }
            start = i + 1;
        }
        return offset + limit + 1;
    }

    internal PicoSession Read(IDictionary<int, DateTime> processes, bool unknownPicoClient)
    {
        Desktop = PicoDesktop.Unknown;
        if (processes.Count == 0)
        {
            active.Clear();
            desktops.Clear();
            position = 0;
            fileIdentity = null;
            return unknownPicoClient ? PicoSession.Unknown : PicoSession.Idle;
        }
        foreach (int pid in new List<int>(active.Keys))
        {
            DateTime birth;
            if (!processes.TryGetValue(pid, out birth) || active[pid].WhenUtc < birth.AddSeconds(-1))
            {
                active.Remove(pid);
                desktops.Remove(pid);
            }
        }
        DateTime oldest = DateTime.MaxValue;
        foreach (DateTime birth in processes.Values) if (birth < oldest) oldest = birth;
        try
        {
            using (FileStream current = OpenLog(livePath))
            {
                string identity = GetIdentity(current);
                if (identity != fileIdentity || position > current.Length)
                {
                    position = 0;
                    string rotated = Path.Combine(Path.GetDirectoryName(livePath), "pico_connect_sdk.1.log");
                    if (File.Exists(rotated) && File.GetLastWriteTimeUtc(rotated) >= oldest.AddSeconds(-1))
                    {
                        using (FileStream archive = OpenLog(rotated))
                            Consume(archive, 0, entry => Remember(entry, processes));
                    }
                    fileIdentity = identity;
                }
                position = Consume(current, position, entry => Remember(entry, processes));
            }
        }
        catch (IOException) { return PicoSession.Unknown; }
        catch (UnauthorizedAccessException) { return PicoSession.Unknown; }
        if (desktops.Count > 0)
        {
            if (desktops.Count == 1 && !unknownPicoClient)
                foreach (PicoDesktopSignal desktop in desktops.Values) Desktop = desktop.Read(DateTime.UtcNow);
            return PicoSession.Connected;
        }
        return active.Count == 0 || unknownPicoClient ? PicoSession.Unknown : PicoSession.Idle;
    }

    internal static void SelfTest()
    {
        const string root = "[2025-01-01 12:00:00.000] [PSS] [info] ";
        const string send = "[123|456]pico_connect_external.cpp:69 SendJsonEvent: send event ";
        const string receive = "[123|456]pico_connect_external.cpp:84 NotifyReceiveEvent: receive event ";
        const string open = "ConnectToExternalDeviceResponse {result { description: \"Success\" } state_type: kPICOConnectStateConnected }";
        const string denied = "ConnectToExternalDeviceResponse {result { description: \" state_type: kPICOConnectStateConnected \" } state_type: kPICOConnectStateIdle }";
        Event a = Parse(root + send + open);
        Event b = Parse(root + receive + "DisconnectFromPeerDeviceRequest, {}");
        Event c = Parse(root + send + "DisconnectFromPeerDeviceResponse {}");
        Event d = Parse(root + "process id= 123");
        Event e = Parse(root + "[123|456]streaming_client_impl.cpp:150 NotifyDisconnect: notify");
        if (a == null || a.State != PicoSession.Connected || a.ProcessId != 123 ||
            b == null || b.State != PicoSession.Idle || c == null || c.State != PicoSession.Idle ||
            d == null || d.State != PicoSession.Idle || d.ProcessId != 123 || e == null ||
            Parse(root + send + denied) != null || Parse(root + receive + open) != null ||
            Parse(root + send + "UnrelatedEvent " + open) != null)
            throw new InvalidOperationException("PICO session parser checks failed");
        Console.WriteLine("8 PICO session marker checks passed.");
    }
}

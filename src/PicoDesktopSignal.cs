using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

internal enum PicoDesktop { Unknown, PhysicalOnly, VirtualOnly, MixedOrOther }

// The installed PICO SDK reports all HMD desktop capture targets about every two seconds.
// Read only those reports and the corresponding display catalogue; never act on a name alone.
internal sealed class PicoDesktopSignal
{
    internal enum Kind { Catalogue, Hmd, CaptureChange }
    internal sealed class Update
    {
        public Kind Type;
        public readonly List<string> Ids = new List<string>();
        public readonly Dictionary<string, string> Screens = new Dictionary<string, string>(StringComparer.Ordinal);
    }

    private static readonly Regex Tokens = new Regex(@"\G\s*(?<token>""(?:[^""\\]|\\.)*""|[^\s{}:,""\\]+|[{}:])",
        RegexOptions.CultureInvariant);
    private static readonly HashSet<string> CaptureChanges = new HashSet<string>(StringComparer.Ordinal) {
        "StartDisplayStreamingRequest", "StopDisplayStreamingRequest", "CloseDisplayRequest",
        "AddVirtualDisplayRequest", "ChangeDisplayStreamingParamRequest", "SetDisplayResolutionRequest",
        "StartSteamVRStreamingRequest", "StopSteamVRStreamingRequest"
    };
    private static readonly HashSet<string> Catalogues = new HashSet<string>(StringComparer.Ordinal) {
        "StartDisplayDetectResponse", "UpdateMainDisplayEvent", "UpdateDisplayEvent", "UpdateDisplayLayoutEvent",
        "AddVirtualDisplayResponse"
    };

    private readonly Dictionary<string, PicoDesktop> catalogue = new Dictionary<string, PicoDesktop>(StringComparer.Ordinal);
    private readonly string approvedPanel;
    private DateTime lastReport;
    private PicoDesktop reported;
    private int repeats;
    internal DateTime LastEvent { get; private set; }

    internal PicoDesktopSignal(string panel)
    {
        // The SDK serializes labels as protobuf literals. Non-ASCII or escaped names are
        // conservatively left unclassified instead of guessing a physical match.
        if (!String.IsNullOrEmpty(panel) && panel != "VDD by MTT")
        {
            foreach (char c in panel)
                if (c < 32 || c > 126 || c == '"' || c == '\\') return;
            approvedPanel = "\"" + panel + "\"";
        }
    }

    internal static bool MightMatch(string raw)
    {
        // Avoid a regex parse on video statistics and other high-volume log lines.
        return raw.IndexOf("DesktopStreamingHmdEvent", StringComparison.Ordinal) >= 0 ||
            raw.IndexOf("StartDisplayDetectResponse", StringComparison.Ordinal) >= 0 ||
            raw.IndexOf("UpdateMainDisplayEvent", StringComparison.Ordinal) >= 0 ||
            raw.IndexOf("UpdateDisplayEvent", StringComparison.Ordinal) >= 0 ||
            raw.IndexOf("UpdateDisplayLayoutEvent", StringComparison.Ordinal) >= 0 ||
            raw.IndexOf("AddVirtualDisplayResponse", StringComparison.Ordinal) >= 0 ||
            (raw.IndexOf("NotifyReceiveEvent: receive event ", StringComparison.Ordinal) >= 0 &&
                raw.IndexOf("Request", StringComparison.Ordinal) >= 0);
    }

    private static bool Literal(string value)
    {
        return value.Length >= 3 && value.Length <= 128 && value[0] == '"' && value[value.Length - 1] == '"';
    }

    private sealed class Payload
    {
        private readonly string body;
        private string token;
        private int position, count, hmdNames;

        internal Payload(string body, int position) { this.body = body; this.position = position; }

        private void Advance()
        {
            while (position < body.Length && Char.IsWhiteSpace(body[position])) position++;
            if (position == body.Length) { token = null; return; }
            Match next = Tokens.Match(body, position);
            if (!next.Success || ++count > 4000) throw new FormatException();
            position += next.Length;
            token = next.Groups["token"].Value;
        }

        private void EndPayload()
        {
            while (position < body.Length && Char.IsWhiteSpace(body[position])) position++;
            // SDK logging appends the JSON copy and/or a pointer after the protobuf.
            // Never read fields from the trailer.
            if (position != body.Length && body.IndexOf(", this= ", position, StringComparison.Ordinal) != position &&
                body.IndexOf(", json_str= ", position, StringComparison.Ordinal) != position) throw new FormatException();
            token = null;
        }

        internal void Read(Update update)
        {
            Advance();
            ReadNode(update, 0, false);
            if (token != null || (update.Type == Kind.Hmd && hmdNames != update.Ids.Count)) throw new FormatException();
        }

        private void ReadNode(Update update, int depth, bool info)
        {
            if (token != "{" || depth > 12) throw new FormatException();
            string id = null, name = null;
            Advance();
            while (token != "}")
            {
                if (String.IsNullOrEmpty(token) || !Char.IsLetter(token[0])) throw new FormatException();
                string field = token;
                Advance();
                if (token == "{")
                    ReadNode(update, depth + 1, update.Type == Kind.Catalogue && depth == 0 &&
                        (field == "display_info" || field == "display_infos"));
                else
                {
                    if (token != ":") throw new FormatException();
                    Advance();
                    if (token == null || token == "{" || token == "}" || token == ":") throw new FormatException();
                    if (update.Type == Kind.Hmd && depth == 0 && (field == "display_id" || field == "display_names"))
                    {
                        if (!Literal(token) || update.Ids.Count > 16) throw new FormatException();
                        if (field == "display_id") update.Ids.Add(token);
                        else hmdNames++;
                    }
                    if (info && (field == "display_id" || field == "display_name"))
                    {
                        if (!Literal(token)) throw new FormatException();
                        if (field == "display_id" && id == null) id = token;
                        else if (field == "display_name" && name == null) name = token;
                        else throw new FormatException();
                    }
                    Advance();
                }
            }
            if (depth == 0) EndPayload();
            else Advance();
            if (info && id != null && name != null)
            {
                if (update.Screens.ContainsKey(id)) throw new FormatException();
                update.Screens.Add(id, name);
            }
        }
    }

    internal static Update Parse(string method, string body)
    {
        const string incoming = "receive event ", outgoing = "send event ";
        bool received = method == "NotifyReceiveEvent" && body.StartsWith(incoming, StringComparison.Ordinal);
        bool sent = method == "SendJsonEvent" && body.StartsWith(outgoing, StringComparison.Ordinal);
        if (!received && !sent) return null;
        int start = received ? incoming.Length : outgoing.Length;
        int end = start;
        while (end < body.Length && Char.IsLetterOrDigit(body[end])) end++;
        if (end == start || end == body.Length || (body[end] != '{' && body[end] != ',' && !Char.IsWhiteSpace(body[end])))
            return null;
        string kind = body.Substring(start, end - start);
        if (received && CaptureChanges.Contains(kind)) return new Update { Type = Kind.CaptureChange };
        bool hmd = received && kind == "DesktopStreamingHmdEvent";
        if (!hmd && !(sent && Catalogues.Contains(kind))) return null;
        if (body.Length > 64000) return new Update { Type = Kind.CaptureChange };
        while (end < body.Length && Char.IsWhiteSpace(body[end])) end++;
        if (end < body.Length && body[end] == ',') end++;
        var result = new Update { Type = hmd ? Kind.Hmd : Kind.Catalogue };
        try { new Payload(body, end).Read(result); }
        catch (FormatException) { return new Update { Type = Kind.CaptureChange }; }
        return result;
    }

    internal void Observe(DateTime when, Update update)
    {
        if (when < LastEvent) return;
        LastEvent = when;
        if (update.Type != Kind.Hmd)
        {
            repeats = 0;
            if (update.Type == Kind.Catalogue)
                foreach (var screen in update.Screens)
                    catalogue[screen.Key] = screen.Value == approvedPanel ? PicoDesktop.PhysicalOnly :
                        screen.Value == "\"VDD by MTT\"" ? PicoDesktop.VirtualOnly : PicoDesktop.MixedOrOther;
            return;
        }
        // The same report can appear at the rotation boundary. Count distinct samples only.
        if (when <= lastReport) return;
        PicoDesktop state = PicoDesktop.Unknown;
        if (update.Ids.Count > 1) state = PicoDesktop.MixedOrOther;
        else if (update.Ids.Count == 1) catalogue.TryGetValue(update.Ids[0], out state);
        repeats = state == reported && when - lastReport <= TimeSpan.FromSeconds(5)
            ? Math.Min(2, repeats + 1) : 1;
        reported = state;
        lastReport = when;
    }

    internal PicoDesktop Read(DateTime at)
    {
        return repeats >= 2 && at >= lastReport && at - lastReport <= TimeSpan.FromSeconds(5)
            ? reported : PicoDesktop.Unknown;
    }

    internal static void SelfTest()
    {
        var signal = new PicoDesktopSignal("Test DP Panel");
        var at = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        const string send = "SendJsonEvent", receive = "NotifyReceiveEvent";
        const string catalog = "send event UpdateMainDisplayEvent {display_info { display_id: \"real\" display_name: \"Test DP Panel\" current_resolution { width: 3840 } } " +
            "display_info { display_name: \"VDD by MTT\" display_id: \"vdd\" }}, this= 0x0100";
        const string hmd = "receive event DesktopStreamingHmdEvent, { wireless_rssi: -40 ";
        const string real = hmd + "display_names: \"desk\" display_id: \"real\" }, json_str= {\"display_id\":[\"not-the-protobuf\"]}, this= 0x0100";
        const string vdd = hmd + "display_names: \"desk\" display_id: \"vdd\" }";
        const string both = hmd + "display_names: \"desk\" display_names: \"two\" display_id: \"real\" display_id: \"vdd\" }";
        Action<bool, string> check = (ok, label) => { if (!ok) throw new InvalidOperationException("PICO desktop: " + label); };
        signal.Observe(at, Parse(send, catalog));
        signal.Observe(at, Parse(receive, real));
        signal.Observe(at, Parse(receive, real));
        check(signal.Read(at) == PicoDesktop.Unknown, "duplicate report is not confirmation");
        signal.Observe(at.AddSeconds(2), Parse(receive, real));
        check(signal.Read(at.AddSeconds(2)) == PicoDesktop.PhysicalOnly, "physical confirmed twice");
        check(signal.Read(at.AddSeconds(8)) == PicoDesktop.Unknown, "stale report");
        signal.Observe(at.AddSeconds(3), Parse(receive, "receive event StartDisplayStreamingRequest, {streaming_params { display_id: \"vdd\" }}"));
        check(signal.Read(at.AddSeconds(3)) == PicoDesktop.Unknown, "switch in progress");
        signal.Observe(at.AddSeconds(4), Parse(receive, vdd));
        signal.Observe(at.AddSeconds(6), Parse(receive, vdd));
        check(signal.Read(at.AddSeconds(6)) == PicoDesktop.VirtualOnly, "VDD confirmed");
        signal.Observe(at.AddSeconds(8), Parse(receive, both));
        signal.Observe(at.AddSeconds(10), Parse(receive, both));
        check(signal.Read(at.AddSeconds(10)) == PicoDesktop.MixedOrOther, "mixed streams must not remove VDD");
        signal.Observe(at.AddSeconds(6), Parse(receive, real));
        check(signal.Read(at.AddSeconds(10)) == PicoDesktop.MixedOrOther, "rotation must not replay older report");
        check(Parse(receive, hmd + "note: \"display_id: \\\"real\\\"\" display_names: \"desk\" }").Type == Kind.CaptureChange,
            "quoted fields must not be interpreted as telemetry");
        check(Parse(send, real) == null && Parse(receive, "receive event DesktopStreamingHmdEventExtra, {}") == null,
            "direction and exact event name required");
        var laterSession = new PicoDesktopSignal("Test DP Panel");
        laterSession.Observe(at, Parse(receive, real));
        laterSession.Observe(at.AddSeconds(2), Parse(receive, real));
        check(laterSession.Read(at.AddSeconds(2)) == PicoDesktop.Unknown, "catalogue not shared across sessions");
        Console.WriteLine("10 PICO desktop telemetry checks passed.");
    }
}

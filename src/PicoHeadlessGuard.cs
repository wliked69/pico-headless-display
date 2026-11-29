using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

internal static class PicoHeadlessGuard
{
    private enum Node { Unavailable, Disabled, Started }
    private enum Action { None, Enable, Disable }
    private const string PrepareEvent = @"Local\PicoHeadlessDisplay.Prepare.adaptive";
    private static readonly string[] AppNames = { "PICO Connect TMP", "PICO Connect" };
    private static PicoGuardProfile Profile;
    private static PicoSessionSignal SessionSignal;
    private static readonly string BaseDirectory = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
    private static readonly string GuardLog = Path.Combine(BaseDirectory, "guard.log");
    private static readonly string LastModePath = Path.Combine(BaseDirectory, "last-primary-mode.txt");

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Locate_DevNodeW(out uint device, string instance, uint flags);
    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Get_DevNode_Status(out uint status, out uint problem, uint device, uint flags);
    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(IntPtr owner, string message, string title, uint style);

    private sealed class Sample
    {
        public int PhysicalCount, LogicalPhysicalCount;
        public bool CanAct, VerifiedRealPanel;
        public PicoSession Session;
        public PicoDesktop Desktop;
        public Node Status;
        public List<PicoDisplayApi.Output> Outputs;
        public PicoInheritedMode RealMode;
        public int VirtualCount;

        public string Key()
        {
            return "physical=" + PhysicalCount + " logicalPhysical=" + LogicalPhysicalCount +
                " picoSession=" + Session + " desktop=" + Desktop + " verifiedReal=" + VerifiedRealPanel + " virtual=" +
                VirtualCount + " node=" + Status + " ready=" + CanAct;
        }
    }

    private static bool IsAdmin()
    {
        using (var identity = WindowsIdentity.GetCurrent())
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static Node NodeStatus()
    {
        uint id, flags, problem;
        if (!Profile.ValidateDevice() || CM_Locate_DevNodeW(out id, Profile.Instance, 0) != 0 ||
            CM_Get_DevNode_Status(out flags, out problem, id, 0) != 0)
            return Node.Unavailable;
        if (problem == 22) return Node.Disabled; // CM_PROB_DISABLED
        if ((flags & 8) != 0) return Node.Started; // DN_STARTED
        return Node.Unavailable;
    }

    private static PicoSession ReadPicoSession(int session)
    {
        var tracked = new Dictionary<int, DateTime>();
        bool anotherClient = false;
        foreach (string name in AppNames)
        {
            Process[] processes = Process.GetProcessesByName(name);
            foreach (Process process in processes)
            {
                using (process)
                {
                    try
                    {
                        if (process.SessionId != session || process.HasExited) continue;
                        if (name == Profile.AppName)
                            tracked[process.Id] = process.StartTime.ToUniversalTime();
                        else
                            anotherClient = true;
                    }
                    catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception) { anotherClient = true; }
                }
            }
        }
        return SessionSignal.Read(tracked, anotherClient);
    }

    private static Sample Read()
    {
        int session;
        using (var process = Process.GetCurrentProcess()) session = process.SessionId;
        var outputs = PicoDisplayApi.Read();
        bool verified;
        int physical = PicoMonitorAttachment.PhysicalCount(outputs, Profile, out verified);
        int logical = outputs.FindAll(x => x.IsPhysicalCandidate).Count;
        var virtuals = outputs.FindAll(x => x.IsVirtual && x.Available);
        PicoSession link = ReadPicoSession(session);
        return new Sample {
            LogicalPhysicalCount = logical,
            PhysicalCount = physical, VerifiedRealPanel = verified,
            Session = link, Desktop = SessionSignal.Desktop,
            Status = NodeStatus(),
            CanAct = session > 0 && WTSGetActiveConsoleSessionId() == (uint)session && virtuals.Count <= 1 &&
                !virtuals.Exists(x => !Profile.MatchesAdapter(x.AdapterPath)),
            VirtualCount = virtuals.Count,
            RealMode = physical > 0 && physical == logical ? PicoInheritedMode.From(PicoInheritedMode.PhysicalPrimary(outputs)) : null,
            Outputs = outputs
        };
    }

    private static Action Decide(bool ready, bool realScreen, PicoSession session, Node node,
        bool verified = false, PicoDesktop desktop = PicoDesktop.Unknown, bool preparing = false, bool visibleVirtual = true)
    {
        if (!ready || node == Node.Unavailable || session == PicoSession.Unknown) return Action.None;
        if (session == PicoSession.Idle && node == Node.Started) return Action.Disable;
        if (session == PicoSession.Connected)
        {
            if (node == Node.Disabled && (!realScreen || preparing)) return Action.Enable;
            if (node == Node.Started && realScreen && verified && !preparing && visibleVirtual && desktop == PicoDesktop.PhysicalOnly)
                return Action.Disable;
        }
        return Action.None;
    }

    private static Action Decide(Sample input, bool preparing = false)
    {
        return Decide(input.CanAct, input.PhysicalCount > 0, input.Session, input.Status,
            input.VerifiedRealPanel, input.Desktop, preparing, input.VirtualCount > 0);
    }

    private static void SelfTest()
    {
        if (Decide(true, false, PicoSession.Connected, Node.Disabled) != Action.Enable ||
            Decide(true, false, PicoSession.Idle, Node.Disabled) != Action.None ||
            Decide(true, true, PicoSession.Connected, Node.Disabled) != Action.None ||
            Decide(true, true, PicoSession.Idle, Node.Started) != Action.Disable ||
            Decide(true, true, PicoSession.Connected, Node.Started) != Action.None ||
            Decide(true, false, PicoSession.Idle, Node.Started) != Action.Disable ||
            Decide(true, false, PicoSession.Connected, Node.Started) != Action.None ||
            Decide(false, false, PicoSession.Connected, Node.Disabled) != Action.None ||
            Decide(true, false, PicoSession.Connected, Node.Unavailable) != Action.None ||
            Decide(true, false, PicoSession.Unknown, Node.Started) != Action.None ||
            Decide(true, false, PicoSession.Unknown, Node.Disabled) != Action.None ||
            Decide(true, true, PicoSession.Connected, Node.Disabled, true, PicoDesktop.PhysicalOnly, true) != Action.Enable ||
            Decide(true, true, PicoSession.Idle, Node.Disabled, true, PicoDesktop.PhysicalOnly, true) != Action.None ||
            Decide(true, true, PicoSession.Connected, Node.Started, true, PicoDesktop.PhysicalOnly) != Action.Disable ||
            Decide(true, true, PicoSession.Connected, Node.Started, true, PicoDesktop.PhysicalOnly, true) != Action.None ||
            Decide(true, true, PicoSession.Connected, Node.Started, true, PicoDesktop.VirtualOnly) != Action.None ||
            Decide(true, true, PicoSession.Connected, Node.Started, true, PicoDesktop.MixedOrOther) != Action.None ||
            Decide(true, true, PicoSession.Connected, Node.Started, false, PicoDesktop.PhysicalOnly) != Action.None ||
            Decide(true, false, PicoSession.Connected, Node.Started, false, PicoDesktop.PhysicalOnly) != Action.None ||
            Decide(true, true, PicoSession.Connected, Node.Started, true, PicoDesktop.PhysicalOnly, false, false) != Action.None)
            throw new InvalidOperationException("Guard decision self-test failed");
        Console.WriteLine("20 guard decision checks passed.");
        PicoSessionSignal.SelfTest();
        PicoMonitorAttachment.SelfTest();
        PicoDesktopSignal.SelfTest();
        PicoGuardProfile.SelfTest();
        PicoInheritedMode.SelfTest();
    }

    private static EventWaitHandle CreatePrepareChannel()
    {
        try
        {
            using (var identity = WindowsIdentity.GetCurrent())
            {
                var security = new EventWaitHandleSecurity();
                security.SetAccessRuleProtection(true, false);
                security.AddAccessRule(new EventWaitHandleAccessRule(identity.User,
                    EventWaitHandleRights.Modify | EventWaitHandleRights.Synchronize, AccessControlType.Allow));
                foreach (var group in new[] { WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.LocalSystemSid })
                    security.AddAccessRule(new EventWaitHandleAccessRule(new SecurityIdentifier(group, null),
                        EventWaitHandleRights.FullControl, AccessControlType.Allow));
                bool created;
                var channel = new EventWaitHandle(false, EventResetMode.AutoReset, PrepareEvent, out created, security);
                if (created) return channel;
                channel.Dispose();  // Do not consume a handle created by another program.
            }
        }
        catch (UnauthorizedAccessException) { }
        catch (WaitHandleCannotBeOpenedException) { }
        catch (IOException) { }
        return null;
    }

    private static int PrepareMessage(bool show, int result, string message)
    {
        if (show) MessageBoxW(IntPtr.Zero, message, "PICO 关屏前准备", result == 0 ? 0x40u : 0x30u);
        else Console.WriteLine(message);
        return result;
    }

    private static int Prepare(bool show)
    {
        Sample now = Read();
        if (!now.CanAct || now.Session != PicoSession.Connected)
            return PrepareMessage(show, 2, "请先用头显连接 PICO 互联，保持实体屏点亮，再运行这个入口。");
        if (now.Status == Node.Unavailable)
            return PrepareMessage(show, 3, "找不到已配置的虚拟显示器，没有修改任何显示器。");
        try
        {
            using (var channel = EventWaitHandle.OpenExisting(PrepareEvent, EventWaitHandleRights.Modify))
                channel.Set();
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            return PrepareMessage(show, 3, "关屏准备服务未运行，没有修改任何显示器。");
        }
        catch (UnauthorizedAccessException)
        {
            return PrepareMessage(show, 3, "无法通知关屏准备服务，没有修改任何显示器。");
        }
        Stopwatch wait = Stopwatch.StartNew();
        PicoInheritedMode requested = now.RealMode ?? LastKnownMode();
        while (wait.Elapsed < TimeSpan.FromSeconds(12))
        {
            var match = PicoDisplayApi.Read().Find(x => x.IsVirtual && Profile.MatchesAdapter(x.AdapterPath) && requested.Fits(x));
            if (match != null && (match.HdrActive || !match.HdrSupported))
                return PrepareMessage(show, 0, "虚拟屏已准备好：" + requested.Display + (match.HdrActive ? " HDR。" : "。") +
                    "请在头显里选择 VDD by MTT，看到画面后再关实体屏。");
            Thread.Sleep(350);
        }
        return PrepareMessage(show, 4, "还没确认虚拟屏匹配主屏参数。先不要关屏；如果 Windows 只启用了一个桌面，请按 Win+P 选“扩展”，不要选“复制”。");
    }

    private static PicoInheritedMode LastKnownMode()
    {
        var file = new FileInfo(LastModePath);
        if (file.Exists && file.Length <= 128 && (file.Attributes & FileAttributes.ReparsePoint) == 0)
        {
            PicoInheritedMode cached = PicoInheritedMode.Parse(File.ReadAllText(file.FullName));
            if (cached != null) return cached;
        }
        return Profile.InitialMode;
    }

    private static void Log(string line)
    {
        try
        {
            var info = new FileInfo(GuardLog);
            if (info.Exists && info.Length > 120000)
                File.WriteAllText(GuardLog, String.Empty);
            File.AppendAllText(GuardLog, DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz") + " " +
                line.Replace('\r', ' ').Replace('\n', ' ') + Environment.NewLine);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void SetDevice(Action action)
    {
        if (action == Action.None || !Profile.ValidateDevice()) return;
        string command = action == Action.Enable ? "/enable-device" : "/disable-device";
        var processInfo = new ProcessStartInfo {
            FileName = Path.Combine(Environment.SystemDirectory, "pnputil.exe"),
            Arguments = command + " " + Profile.Instance,
            WorkingDirectory = Environment.SystemDirectory, UseShellExecute = false, CreateNoWindow = true
        };
        using (var process = Process.Start(processInfo))
        {
            if (process == null || !process.WaitForExit(25000))
                Log(action + " status unavailable or timed out");
            else
                Log(action + " returned " + process.ExitCode);
        }
    }

    private static void Run()
    {
        if (!IsAdmin()) throw new InvalidOperationException("The display guard needs administrator privileges");
        using (var mutex = new Mutex(false, @"Local\PicoHeadlessDisplayGuard"))
        {
            bool entered;
            try { entered = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { entered = true; }
            if (!entered) return;
            try
            {
                using (var prepare = CreatePrepareChannel()) RunGuard(prepare);
            }
            finally { mutex.ReleaseMutex(); }
        }
    }

    private static void RunGuard(EventWaitHandle prepare)
    {
        Log("guard started (adaptive mode); prepareChannel=" + (prepare != null));
        int stable = 0, noPhysicalStable = 0, hdrTries = 0;
        string last = null, lastAction = null, lastError = null, mismatch = null;
        PicoInheritedMode lastMode = LastKnownMode(), armed = lastMode;
        Stopwatch clock = Stopwatch.StartNew();
        TimeSpan prepareUntil = TimeSpan.Zero;
        while (true)
        {
            try
            {
                Sample sample = Read();
                if (sample.CanAct && sample.RealMode != null && sample.RealMode.Serialize() != lastMode.Serialize())
                {
                    PicoInheritedMode.WriteAtomic(LastModePath, sample.RealMode.Serialize());
                    lastMode = sample.RealMode;
                    Log("physical primary mode observed: " + lastMode.Display);
                }
                string key = sample.Key();
                if (key != last)
                {
                    Log(key);
                    stable = 1;
                    last = key;
                    lastAction = null;
                }
                else if (stable < 5) stable++;
                if (sample.CanAct && sample.PhysicalCount == 0)
                    noPhysicalStable = Math.Min(5, noPhysicalStable + 1);
                else
                    noPhysicalStable = 0;
                bool requested = prepare != null && prepare.WaitOne(0);
                if (requested && sample.CanAct && sample.Session == PicoSession.Connected && sample.Status != Node.Unavailable)
                {
                    prepareUntil = clock.Elapsed.Add(TimeSpan.FromMinutes(2));
                    lastAction = null;
                    Log("preparation requested (PICO is connected)");
                }
                if (sample.Session == PicoSession.Idle ||
                    (noPhysicalStable >= 3 && sample.Status == Node.Started)) prepareUntil = TimeSpan.Zero;
                bool preparing = clock.Elapsed < prepareUntil;
                lastError = null;
                Action action = Decide(sample, preparing);
                bool settled = action == Action.Enable ? (preparing || noPhysicalStable >= 3) : stable >= 5;
                if (settled && action != Action.None && key != lastAction)
                {
                    Sample confirmation = Read();
                    if (confirmation.Key() == key && Decide(confirmation, preparing) == action)
                    {
                        lastAction = key;
                        if (action == Action.Enable)
                        {
                            if (NodeStatus() != Node.Disabled) { Thread.Sleep(650); continue; }
                            if (confirmation.RealMode != null) lastMode = confirmation.RealMode;
                            PicoInheritedMode.Stage(BaseDirectory, lastMode);
                            armed = lastMode;
                            Log("requested virtual mode inherited from physical primary: " + armed.Display);
                        }
                        if (action == Action.Disable && confirmation.Session == PicoSession.Connected)
                            Log("reclaiming virtual display: physical panel attached; HMD confirms physical-only desktop capture");
                        SetDevice(action);
                    }
                }
                else if (sample.CanAct)
                {
                    var virtuals = sample.Outputs.FindAll(x => x.IsVirtual && x.Available);
                    if (virtuals.Count == 0) { hdrTries = 0; mismatch = null; }
                    else if (sample.Status == Node.Started && virtuals.Count == 1 && !armed.Fits(virtuals[0]))
                    {
                        string message = "Windows selected a different virtual mode (" + virtuals[0].Width + "x" + virtuals[0].Height +
                            " @ " + virtuals[0].Hz.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) + " Hz), requested " + armed.Display;
                        if (mismatch != message) Log(message);
                        mismatch = message;
                    }
                    else if (sample.Status == Node.Started && virtuals.Count == 1 && hdrTries < 3)
                    {
                        if (virtuals[0].HdrActive || !virtuals[0].HdrSupported)
                        {
                            Log("verified virtual mode: " + armed.Display + (virtuals[0].HdrActive ? " HDR active" : " HDR unavailable"));
                            hdrTries = 3;
                        }
                        else
                        {
                            hdrTries++;
                            Log("enable virtual HDR returned " + PicoDisplayApi.EnsureVirtualHdr(Profile, armed));
                        }
                    }
                }
            }
            catch (Exception error)
            {
                if (error.Message != lastError) Log("skipped: " + error.Message);
                lastError = error.Message;
                last = null;
                stable = 0;
                noPhysicalStable = 0;
            }
            Thread.Sleep(650);
        }
    }

    private static int Main(string[] args)
    {
        try
        {
            if (args.Length == 0) return 3;
            switch (args[0])
            {
                case "--self-test":
                    if (args.Length != 1) return 3;
                    SelfTest();
                    return 0;
                case "--capture-profile":
                    if (args.Length != 2 && (args.Length != 3 || args[2] != "--dp-power")) return 3;
                    foreach (string line in PicoGuardProfile.Capture(args[1], args.Length == 3).Serialize()) Console.WriteLine(line);
                    return 0;
                case "--initial-xml":
                    if (args.Length != 2) return 3;
                    Console.WriteLine(PicoGuardProfile.Load(args[1]).InitialMode.VddXml());
                    return 0;
                case "--status":
                    if (args.Length > 2) return 3;
                    Configure(args.Length == 2 ? args[1] : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                        PicoGuardProfile.ProductFolder, PicoGuardProfile.FileName));
                    Sample sample = Read();
                    Console.WriteLine(sample.Key() + " decision=" + Decide(sample));
                    Console.WriteLine("Observed primary: " + (sample.RealMode != null ? sample.RealMode.Display : "not available"));
                    foreach (var output in sample.Outputs) Console.WriteLine(output.Summary());
                    return 0;
                case "--prepare":
                    if (args.Length != 1) return 3;
                    Configure(Path.Combine(BaseDirectory, PicoGuardProfile.FileName));
                    return Prepare(true);
                case "--guard":
                    if (args.Length != 1) return 3;
                    if (!IsAdmin()) throw new InvalidOperationException("The display guard needs administrator privileges");
                    FinishPendingSetup();
                    Configure(Path.Combine(BaseDirectory, PicoGuardProfile.FileName));
                    Run();
                    return 0;
                default:
                    return 3;
            }
        }
        catch (Exception error)
        {
            if (args.Length == 1 && args[0] == "--guard") Log(error.Message);
            else if (args.Length == 1 && args[0] == "--prepare") return PrepareMessage(true, 3, "未能确认显示器状态。先不要关实体屏。");
            else Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    private static void Configure(string path)
    {
        Profile = PicoGuardProfile.Load(path);
        SessionSignal = new PicoSessionSignal(Profile);
    }

    private static void FinishPendingSetup()
    {
        string path = Path.Combine(BaseDirectory, PicoGuardProfile.FileName);
        var pending = new FileInfo(Path.Combine(BaseDirectory, PicoGuardProfile.PendingName));
        if (File.Exists(path) || !pending.Exists) return;
        string installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), PicoGuardProfile.ProductFolder);
        if (!String.Equals(installed, BaseDirectory, StringComparison.OrdinalIgnoreCase) || pending.Length > 16 ||
            (pending.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Invalid pending installation marker.");
        string edition = File.ReadAllText(pending.FullName).Trim();
        if (edition != "TMP" && edition != "Standard") throw new InvalidOperationException("Invalid pending application edition.");
        PicoGuardProfile learned = PicoGuardProfile.CapturePreferred(edition);
        PicoInheritedMode.Stage(BaseDirectory, learned.InitialMode);
        PicoInheritedMode.WriteAtomic(path, String.Join(Environment.NewLine, learned.Serialize()) + Environment.NewLine);
        File.Delete(pending.FullName);
        Log("completed pending device calibration");
    }
}

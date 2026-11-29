using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal static class PicoSetup
{
    private const string DriverDigest = "E24210692B442B39AF763536330CE78B423F19342B7A7792C26DE3944E418B3A";
    private const string DriverKey = @"SOFTWARE\MikeTheTech\VirtualDisplayDriver";
    private const string GuardName = "PicoHeadlessDisplay.exe", DiagName = "PicoHeadlessStatus.exe";
    private const string Marker = "PicoHeadlessDisplay adaptive mode package format 1";
    private const string BackupName = "vdd-path-before.json";
    private static readonly string TaskName = PicoGuardProfile.ProductFolder;
    private static readonly SecurityIdentifier Admins = new SecurityIdentifier("S-1-5-32-544");
    private static readonly SecurityIdentifier SystemSid = new SecurityIdentifier("S-1-5-18");
    private static readonly UTF8Encoding EncodingUtf8 = new UTF8Encoding(false);
    private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    private static readonly string[] DriverFiles = { "MttVDD.inf", "MttVDD.dll", "mttvdd.cat" };

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint id);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    private sealed class Plan
    {
        internal string Folder, VddFolder, Exe, Edition, ExistingDevice;
        internal PicoInheritedMode Initial;
        internal PicoGuardProfile Profile;
    }

    private sealed class VddPath
    {
        public bool Present { get; set; }
        public string Path { get; set; }
    }

    private static byte[] Resource(string name, int max)
    {
        using (Stream f = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
        {
            if (f == null || f.Length <= 0 || f.Length > max) throw new InvalidOperationException("Invalid setup resource: " + name);
            using (var output = new MemoryStream()) { f.CopyTo(output); return output.ToArray(); }
        }
    }

    private static void AssertX64(byte[] image)
    {
        if (image.Length < 512 || image[0] != 'M' || image[1] != 'Z') throw new InvalidOperationException("Invalid PE image.");
        int offset = BitConverter.ToInt32(image, 60);
        if (offset < 64 || offset > image.Length - 6 || BitConverter.ToUInt32(image, offset) != 0x00004550 ||
            BitConverter.ToUInt16(image, offset + 4) != 0x8664) throw new InvalidOperationException("Expected a native x64 PE image.");
    }

    private static Dictionary<string, byte[]> OpenDriver()
    {
        byte[] zip = Resource("embedded.mttvdd.zip", 1024 * 1024);
        using (var sha = SHA256.Create())
            if (BitConverter.ToString(sha.ComputeHash(zip)).Replace("-", "") != DriverDigest)
                throw new InvalidOperationException("内置驱动的 SHA-256 校验未通过。");
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using (var z = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read))
            foreach (string file in DriverFiles)
            {
                ZipArchiveEntry entry = z.GetEntry("VirtualDisplayDriver/" + file);
                if (entry == null || entry.Length <= 0 || entry.Length > 1024 * 1024) throw new InvalidOperationException("Invalid driver entry.");
                using (var from = entry.Open()) using (var to = new MemoryStream()) { from.CopyTo(to); files.Add(file, to.ToArray()); }
            }
        AssertX64(files["MttVDD.dll"]);
        return files;
    }

    private static Plan Analyze()
    {
        if (!Environment.Is64BitProcess) throw new InvalidOperationException("需要 Windows x64。");
        int build;
        using (RegistryKey os = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
            if (os == null || !Int32.TryParse(os.GetValue("CurrentBuild") as string, out build) || build < 22631)
                throw new InvalidOperationException("需要 Windows 11 23H2 或更新版本。");
        using (Process p = Process.GetCurrentProcess())
            if (p.SessionId <= 0 || (uint)p.SessionId != WTSGetActiveConsoleSessionId())
                throw new InvalidOperationException("请在本机登录的桌面运行安装程序，不要在远程会话安装。");
        var outputs = PicoDisplayApi.Read();
        PicoInheritedMode initial = PicoInheritedMode.From(PicoInheritedMode.PhysicalPrimary(outputs));
        if (initial == null) throw new InvalidOperationException("请点亮实体主屏，将 Windows 投影设为扩展或单屏，不要设为复制。");
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string folder = Path.Combine(programFiles, TaskName);
        string edition = DetectEdition(programFiles);
        string existing = PicoSetupDevice.Existing();
        return new Plan { Folder = folder, VddFolder = Path.Combine(folder, "vdd"), Exe = Path.Combine(folder, GuardName), Edition = edition,
            ExistingDevice = existing, Initial = initial, Profile = existing == null ? null : PicoGuardProfile.CapturePreferred(edition) };
    }

    private static string DetectEdition(string programFiles)
    {
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        const string tmp = "PICO Connect TMP", standard = "PICO Connect";
        var a = new FileInfo(Path.Combine(roaming, tmp, "logs", "pico_connect_sdk.log"));
        var b = new FileInfo(Path.Combine(roaming, standard, "logs", "pico_connect_sdk.log"));
        if (a.Exists || b.Exists) return b.Exists && (!a.Exists || b.LastWriteTimeUtc > a.LastWriteTimeUtc) ? "Standard" : "TMP";
        return Directory.Exists(Path.Combine(programFiles, standard)) && !Directory.Exists(Path.Combine(programFiles, tmp)) ? "Standard" : "TMP";
    }

    private static void RequirePicoClosed()
    {
        using (var local = Process.GetCurrentProcess())
            foreach (string name in new[] { "PICO Connect TMP", "PICO Connect" })
                foreach (Process p in Process.GetProcessesByName(name))
                    using (p)
                        if (p.SessionId == local.SessionId && !p.HasExited)
                            throw new InvalidOperationException("请先退出电脑端 PICO 互联（包括系统托盘），再运行安装程序。");
    }

    private static void RequireCurrentAccount(WindowsIdentity me)
    {
        // Compare SIDs, not WTS display names, which need not resolve for Microsoft accounts.
        uint processId;
        IntPtr window = GetShellWindow();
        if (window == IntPtr.Zero || GetWindowThreadProcessId(window, out processId) == 0 || processId == 0)
            throw new InvalidOperationException("无法确认当前桌面帐户；请先启动 Windows 桌面。");
        IntPtr process = OpenProcess(0x1000, false, processId); // PROCESS_QUERY_LIMITED_INFORMATION
        if (process == IntPtr.Zero) throw new InvalidOperationException("无法读取桌面帐户身份。");
        try
        {
            IntPtr token;
            if (!OpenProcessToken(process, 8, out token)) throw new InvalidOperationException("无法读取桌面帐户身份。");
            try
            {
                using (var shellIdentity = new WindowsIdentity(token))
                    if (!shellIdentity.User.Equals(me.User))
                        throw new InvalidOperationException("请用当前登录且拥有管理员权限的 Windows 帐户安装，不要输入另一个管理员帐户。");
            }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(process); }
    }

    private static void Protect(string path)
    {
        if (!Directory.Exists(path))
        {
            var acl = new DirectorySecurity();
            acl.SetOwner(Admins);
            acl.SetAccessRuleProtection(true, false);
            foreach (string id in new[] { Admins.Value, SystemSid.Value, "S-1-5-32-545", "S-1-5-19", "S-1-5-20" })
                acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(id), id == Admins.Value || id == SystemSid.Value ?
                    FileSystemRights.FullControl : FileSystemRights.ReadAndExecute,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            Directory.CreateDirectory(path, acl);
        }
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("安装路径不是普通目录。");
        VerifyAccess(Directory.GetAccessControl(path));
    }

    private static void VerifyAccess(FileSystemSecurity acl)
    {
        var owner = (SecurityIdentifier)acl.GetOwner(typeof(SecurityIdentifier));
        if (!owner.Equals(Admins) && !owner.Equals(SystemSid)) throw new IOException("拒绝覆盖未由管理员保护的安装位置。");
        const FileSystemRights writes = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteExtendedAttributes |
            FileSystemRights.WriteAttributes | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
            FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            if (rule.AccessControlType == AccessControlType.Allow && (rule.FileSystemRights & writes) != 0 &&
                !rule.IdentityReference.Equals(Admins) && !rule.IdentityReference.Equals(SystemSid))
                throw new IOException("现有安装位置允许其他帐户写入，拒绝覆盖。");
    }

    private static VddPath ReadVddPath()
    {
        using (var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
        using (var key = root.OpenSubKey(DriverKey))
        {
            if (key == null || !Array.Exists(key.GetValueNames(), value => String.Equals(value, "VDDPATH", StringComparison.OrdinalIgnoreCase))) return new VddPath();
            if (key.GetValueKind("VDDPATH") != RegistryValueKind.String) throw new InvalidOperationException("VDDPATH 的注册表格式不受支持。");
            return new VddPath { Present = true, Path = (string)key.GetValue("VDDPATH") };
        }
    }

    private static void WriteVddPath(VddPath saved)
    {
        using (var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
        using (var key = root.CreateSubKey(DriverKey))
        {
            if (saved.Present) key.SetValue("VDDPATH", saved.Path, RegistryValueKind.String);
            else key.DeleteValue("VDDPATH", false);
        }
    }

    private static byte[] ReadProtected(string path)
    {
        if (!File.Exists(path)) return null;
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 || new FileInfo(path).Length > 8 * 1024 * 1024)
            throw new IOException("存在不受支持的旧安装文件。");
        VerifyAccess(File.GetAccessControl(path));
        return File.ReadAllBytes(path);
    }

    private static void Put(string path, byte[] bytes)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write)) output.Write(bytes, 0, bytes.Length);
            var acl = File.GetAccessControl(temp); acl.SetOwner(Admins); File.SetAccessControl(temp, acl);
            if (File.Exists(path)) File.Replace(temp, path, null); else File.Move(temp, path);
            VerifyAccess(File.GetAccessControl(path));
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static bool IsRunning(string exe)
    {
        foreach (var p in Process.GetProcessesByName(TaskName))
            using (p)
                if (!p.HasExited && String.Equals(p.MainModule.FileName, exe, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static void Stop(dynamic task, string exe)
    {
        if ((int)task.State == 4 || IsRunning(exe)) task.Stop(0);
        for (int i = 0; i < 30; i++)
        {
            if ((int)task.State != 4 && !IsRunning(exe)) { Thread.Sleep(400); return; }
            Thread.Sleep(300);
        }
        throw new InvalidOperationException("原来的守护没有正常退出，未替换正在运行的程序。");
    }

    private static void CheckTask(dynamic task, string exe, WindowsIdentity me)
    {
        dynamic definition = task.Definition;
        if ((int)definition.Actions.Count != 1 || !String.Equals((string)definition.Actions.Item(1).Path, exe, StringComparison.OrdinalIgnoreCase) ||
            (string)definition.Actions.Item(1).Arguments != "--guard" || (int)definition.Principal.LogonType != 3 ||
            (int)definition.Principal.RunLevel != 1 || !(bool)task.Enabled)
            throw new InvalidOperationException("已有同名任务，但不是本安装程序可以更新的 PICO 守护。");
        string principal = (string)definition.Principal.UserId;
        string localPrefix = Environment.MachineName + "\\";
        bool localShort = me.Name.StartsWith(localPrefix, StringComparison.OrdinalIgnoreCase) &&
            String.Equals(principal, me.Name.Substring(localPrefix.Length), StringComparison.OrdinalIgnoreCase);
        if (!String.Equals(principal, me.User.Value, StringComparison.OrdinalIgnoreCase) &&
            !String.Equals(principal, me.Name, StringComparison.OrdinalIgnoreCase) && !localShort &&
            !new NTAccount(principal).Translate(typeof(SecurityIdentifier)).Equals(me.User))
            throw new InvalidOperationException("已有守护属于其他 Windows 帐户。");
    }

    private static dynamic FindTask(dynamic root)
    {
        dynamic collection = root.GetTasks(1);
        for (int i = 1; i <= (int)collection.Count; i++)
        {
            dynamic candidate = collection.Item(i);
            if ((string)candidate.Name == TaskName) return candidate;
        }
        return null;
    }

    private static dynamic Register(dynamic service, dynamic root, Plan plan, WindowsIdentity me)
    {
        dynamic definition = service.NewTask(0);
        definition.RegistrationInfo.Description = "PICO virtual display with the last physical primary mode";
        definition.Principal.UserId = me.Name;
        definition.Principal.LogonType = 3;
        definition.Principal.RunLevel = 1;
        definition.Triggers.Create(9).UserId = me.User.Value;
        definition.Settings.ExecutionTimeLimit = "PT0S";
        definition.Settings.MultipleInstances = 2;
        definition.Settings.StartWhenAvailable = true;
        definition.Settings.DisallowStartIfOnBatteries = false;
        definition.Settings.StopIfGoingOnBatteries = false;
        definition.Settings.RestartInterval = "PT1M";
        definition.Settings.RestartCount = 3;
        dynamic action = definition.Actions.Create(0);
        action.Path = plan.Exe;
        action.Arguments = "--guard";
        action.WorkingDirectory = plan.Folder;
        root.RegisterTaskDefinition(TaskName, definition, 1, me.Name, null, 3, null);
        return root.RegisterTaskDefinition(TaskName, definition, 2, me.Name, null, 3, null);
    }

    private static bool Install(Action<string> progress)
    {
        Plan plan = Analyze();
        RequirePicoClosed();
        var driverFiles = OpenDriver();
        byte[] guard = Resource("embedded.guard", 1024 * 1024), diagnostics = Resource("embedded.status", 1024 * 1024);
        AssertX64(guard); AssertX64(diagnostics);
        if ((File.GetAttributes(Path.GetDirectoryName(plan.Folder)) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Program Files 不是普通目录。");
        using (WindowsIdentity me = WindowsIdentity.GetCurrent())
        {
            if (!new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator)) throw new InvalidOperationException("需要管理员批准。");
            RequireCurrentAccount(me);
            dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true));
            service.Connect();
            dynamic root = service.GetFolder("\\"), oldTask = FindTask(root), usedTask = null;
            if (oldTask != null) CheckTask(oldTask, plan.Exe, me);
            if (oldTask == null && File.Exists(plan.Exe)) throw new IOException("已有安装文件，但没有对应任务；为了保留旧文件，本次未覆盖。");
            Protect(plan.Folder); Protect(plan.VddFolder);
            var oldPath = ReadVddPath();
            string backupPath = Path.Combine(plan.Folder, BackupName);
            byte[] earlierBackup = ReadProtected(backupPath);
            bool oldManaged = oldPath.Present && String.Equals(oldPath.Path, plan.VddFolder, StringComparison.OrdinalIgnoreCase);
            if (oldManaged && earlierBackup == null) throw new IOException("现有安装缺少原驱动配置路径备份。");
            var changes = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            Action<string, byte[]> write = (p, data) => { changes.Add(p, ReadProtected(p)); Put(p, data); };
            bool wasRunning = oldTask != null && (int)oldTask.State == 4;
            bool oldStopped = false, pathChanged = false, newTask = false, started = false, restart = false;
            string newDevice = null, stage = null;
            try
            {
                if (oldTask != null) { Stop(oldTask, plan.Exe); oldStopped = true; }
                string versionBackup = Path.Combine(plan.Folder, "PicoHeadlessDisplay.before-setup-" + Guid.NewGuid().ToString("N") + ".exe");
                byte[] previousExe = ReadProtected(plan.Exe);
                if (previousExe != null) write(versionBackup, previousExe);
                write(plan.Exe, guard);
                write(Path.Combine(plan.Folder, DiagName), diagnostics);
                write(Path.Combine(plan.Folder, "package.txt"), EncodingUtf8.GetBytes(Marker));
                if (!oldManaged) write(backupPath, EncodingUtf8.GetBytes(Json.Serialize(oldPath)));
                write(Path.Combine(plan.Folder, "VirtualDisplayDriver.LICENSE.txt"), Resource("embedded.driver-license", 8192));
                write(Path.Combine(plan.Folder, "Prepare.cmd"), Encoding.ASCII.GetBytes("@echo off\r\nstart \"\" \"%~dp0PicoHeadlessDisplay.exe\" --prepare\r\n"));
                write(Path.Combine(plan.VddFolder, "vdd_settings.xml"), EncodingUtf8.GetBytes(plan.Initial.VddXml()));
                WriteVddPath(new VddPath { Present = true, Path = plan.VddFolder });
                pathChanged = true;

                if (plan.ExistingDevice == null)
                {
                    progress("正在安装上游签名的虚拟显示驱动…");
                    stage = Path.Combine(plan.Folder, "driver-stage-" + Guid.NewGuid().ToString("N"));
                    Protect(stage);
                    foreach (var entry in driverFiles) Put(Path.Combine(stage, entry.Key), entry.Value);
                    string inf = Path.Combine(stage, DriverFiles[0]);
                    restart |= PicoSetupDevice.Install(inf, false);
                    newDevice = PicoSetupDevice.Register();
                    restart |= PicoSetupDevice.Install(inf, true);
                }
                progress("正在识别主屏并设置虚拟屏守护…");
                PicoGuardProfile profile = plan.Profile;
                if (profile == null)
                {
                    try { profile = PicoGuardProfile.CapturePreferred(plan.Edition); }
                    catch (InvalidOperationException) { if (!restart) throw; }
                }
                string profilePath = Path.Combine(plan.Folder, PicoGuardProfile.FileName);
                if (profile != null)
                    write(profilePath, EncodingUtf8.GetBytes(String.Join(Environment.NewLine, profile.Serialize()) + Environment.NewLine));
                else
                    write(Path.Combine(plan.Folder, PicoGuardProfile.PendingName), Encoding.ASCII.GetBytes(plan.Edition));
                usedTask = oldTask ?? Register(service, root, plan, me);
                newTask = oldTask == null;
                if (!restart)
                {
                    started = true;
                    usedTask.Run(null);
                    for (int i = 0; i < 28; i++)
                    {
                        if ((int)usedTask.State == 4 && IsRunning(plan.Exe)) { Thread.Sleep(1100); if ((int)usedTask.State == 4) return false; }
                        Thread.Sleep(350);
                    }
                    throw new InvalidOperationException("系统任务没有确认守护已启动。");
                }
                return true;
            }
            catch (Exception failure)
            {
                var errors = new List<string>();
                Action<Action> attempt = action => { try { action(); } catch (Exception e) { errors.Add(e.Message); } };
                if (started) attempt(() => Stop(usedTask, plan.Exe));
                if (newTask) attempt(() => root.DeleteTask(TaskName, 0));
                if (pathChanged) attempt(() => { if (ReadVddPath().Path == plan.VddFolder) WriteVddPath(oldPath); });
                foreach (var changed in changes) attempt(() => { if (changed.Value == null) File.Delete(changed.Key); else Put(changed.Key, changed.Value); });
                if (newDevice != null) attempt(() => PicoSetupDevice.RemoveCreated(newDevice));
                if (oldStopped && wasRunning) attempt(() => oldTask.Run(null));
                if (errors.Count != 0) throw new InvalidOperationException(failure.Message + "\n需要检查回退：" + String.Join("；", errors));
                throw;
            }
            finally
            {
                if (stage != null && Directory.Exists(stage) && (File.GetAttributes(stage) & FileAttributes.ReparsePoint) == 0)
                    try
                    {
                        foreach (string file in DriverFiles) File.Delete(Path.Combine(stage, file));
                        if (Directory.GetFileSystemEntries(stage).Length == 0) Directory.Delete(stage);
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
            }
        }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        bool test = args.Length == 1 && (args[0] == "--verify-payload" || args[0] == "--inspect" || args[0] == "--inspect-existing");
        try
        {
            if (test)
            {
                AssertX64(Resource("embedded.guard", 1024 * 1024));
                AssertX64(Resource("embedded.status", 1024 * 1024));
                if (OpenDriver().Count != 3 || !EncodingUtf8.GetString(Resource("embedded.driver-license", 8192)).Contains("MIT License")) return 1;
                Console.WriteLine("Both x64 app binaries, the pinned driver archive and license verified.");
                if (args[0] != "--verify-payload")
                {
                    Plan plan = Analyze();
                    Console.WriteLine("Read-only plan: " + plan.Initial.Display + "; edition=" + plan.Edition + "; reuse driver=" + (plan.Profile != null));
                    if (args[0] == "--inspect-existing")
                    {
                        using (var me = WindowsIdentity.GetCurrent())
                        {
                            RequireCurrentAccount(me);
                            dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true));
                            service.Connect();
                            dynamic task = FindTask(service.GetFolder("\\"));
                            if (task == null || !Directory.Exists(plan.Folder)) throw new InvalidOperationException("No existing guard to inspect.");
                            VerifyAccess(Directory.GetAccessControl(plan.Folder));
                            CheckTask(task, plan.Exe, me);
                            if (ReadProtected(plan.Exe) == null) throw new InvalidOperationException("No existing guard binary to inspect.");
                            Console.WriteLine("Existing guard task, interactive principal and file permissions verified (no writes).");
                        }
                    }
                }
                return 0;
            }
            if (args.Length != 0) return 3;
            Application.EnableVisualStyles();
            if (MessageBox.Show("请点亮实体主屏、退出电脑端 PICO 互联。安装会自动复用或安装签名虚拟屏驱动，不会强制重启。\n\n现在安装或更新吗？",
                "PICO 虚拟屏守护安装程序", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return 0;
            using (var mutex = new Mutex(false, @"Local\PicoHeadlessDisplaySetup"))
            {
                bool entered;
                try { entered = mutex.WaitOne(0); } catch (AbandonedMutexException) { entered = true; }
                if (!entered) throw new InvalidOperationException("另一个安装程序正在运行。");
                try
                {
                    bool restart;
                    using (var form = new Form { Text = "正在安装 PICO 虚拟屏守护", Width = 460, Height = 125, ControlBox = false,
                        FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterScreen })
                    using (var label = new Label { Left = 20, Top = 22, Width = 410, Height = 38, Text = "正在检查…" })
                    {
                        form.Controls.Add(label); form.Show(); form.Refresh();
                        restart = Install(message => { label.Text = message; form.Refresh(); });
                        form.Close();
                    }
                    MessageBox.Show(restart ? "驱动安装需要重启。请保存工作后自行重启，守护会在登录后启动。" : "安装完成。可以重新打开 PICO 互联了。",
                        "PICO 虚拟屏守护", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return restart ? 3010 : 0;
                }
                finally { mutex.ReleaseMutex(); }
            }
        }
        catch (Exception error)
        {
            if (test) Console.Error.WriteLine(error.Message);
            else MessageBox.Show(error.Message, "PICO 虚拟屏守护：未完成安装", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }
}

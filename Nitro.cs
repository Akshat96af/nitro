// Nitro: a dot-matrix PC optimizer for Windows 10/11 laptops (built and tuned on an HP Pavilion 14, i5-1035G1).
//   Power mode    : Battery / Silent / Performance - three power plans, like laptop makers' own apps.
//   Optimize      : memory cleanup + pause background services and apps (before a game or heavy work).
//   Startup apps  : what opens when Windows starts, on or off with Task Manager's own switch.
//   Clean Storage : temp files, Windows Update leftovers, logs, crash dumps, browser and other caches on C:. Downloads and the Recycle Bin
//                   only as optional places: hidden until asked, never pre-ticked, deleted only after a confirmation.
// Memory calls follow WinMemoryCleaner 3.0.8 (Igor Mundstein, GPL-3.0) - same default areas:
//   working sets, modified page list, standby list, combined page list, system file cache, modified file cache, registry cache.
// Build: build.cmd.   Tests: Nitro.exe /selftest (safety checks)  |  /scan (sizes only, deletes nothing).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;

class Option
{
    public string Key, Label; public bool On, Default; public Action<List<string>> Run;
    public Option(string key, string label, bool on, Action<List<string>> run) { Key = key; Label = label; On = Default = on; Run = run; }
    public bool IsStorage { get { return Key.StartsWith("disk."); } }
    public List<Target> Targets = new List<Target>(); // storage only: the places it cleans
    public bool Optional { get { return Targets.Count > 0 && Targets.All(t => t.Optional); } } // never pre-ticked, not in Settings
}

// One place Clean Storage looks at. Find lists what would go; Delete removes exactly that list.
class Target
{
    public string Label, Dir, Pattern = "*", Note; public double MinAge; public bool MustBeTemp;
    public bool Optional;       // may hold the owner's own files: hidden until asked, deleted only after a confirmation
    public bool AllowDownloads; // the one place allowed to be exactly the Downloads folder (optional only)
    public Action<List<string>> Before;           // e.g. stop Windows Update first
    public Action<Target> Measure;                // places without a file list (Recycle Bin)
    public Action<List<string>> Act;              // places Windows cleans itself (DISM, Recycle Bin)
    public string[] Also;                         // more folders cleaned the same way as Dir (a browser's profiles)
    public Func<string> Busy;                     // a reason to leave it alone right now (its browser is open), or null
    public Option Owner; public bool Picked;
    public List<FileInfo> Files = new List<FileInfo>(); public List<string> Dirs = new List<string>();
    public long Bytes, Count, Freed; public int Deleted, Kept; public string Error;
    public string Where { get { return Note ?? (Pattern == "*" ? Dir.TrimEnd('\\') : Path.Combine(Dir, Pattern)); } }
    public bool Worth { get { return Error != null || Act != null && Measure == null || Bytes > 0 || Count > 0; } }
}

static class Native
{
    [DllImport("ntdll.dll")] public static extern int NtSetSystemInformation(int cls, IntPtr info, int len);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool SetSystemFileCacheSize(IntPtr min, IntPtr max, int flags);
    [DllImport("kernel32.dll")] public static extern bool GlobalMemoryStatusEx(ref MemStatus m);
    [DllImport("kernel32.dll")] public static extern ulong GetTickCount64(); // ms since Windows started
    [DllImport("kernel32.dll")] public static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sec, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool FlushFileBuffers(SafeFileHandle h);
    [DllImport("advapi32.dll", SetLastError = true)] public static extern bool OpenProcessToken(IntPtr p, int access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)] public static extern bool LookupPrivilegeValue(string sys, string name, out long luid);
    [DllImport("advapi32.dll", SetLastError = true)] public static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TokenPriv state, int len, IntPtr prev, IntPtr retLen);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] public static extern int SHEmptyRecycleBin(IntPtr hwnd, string root, int flags);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] public static extern int SHQueryRecycleBin(string root, ref RecycleInfo info);
    [StructLayout(LayoutKind.Sequential)] public struct RecycleInfo { public int Size; public long Bytes, Items; }
    [DllImport("shell32.dll")] static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, out IntPtr path);

    [StructLayout(LayoutKind.Sequential, Pack = 1)] public struct TokenPriv { public int Count; public long Luid; public int Attr; }
    [StructLayout(LayoutKind.Sequential)] public struct MemStatus { public uint Length, Load; public ulong TotalPhys, AvailPhys, TotalPage, AvailPage, TotalVirt, AvailVirt, AvailExt; }
    [StructLayout(LayoutKind.Sequential)] public struct MemoryCombineInformationEx { public IntPtr Handle; public IntPtr PagesCombined; public long Flags; }

    public static ulong AvailableMB()
    {
        var m = new MemStatus(); m.Length = (uint)Marshal.SizeOf(typeof(MemStatus));
        GlobalMemoryStatusEx(ref m); return m.AvailPhys / (1024 * 1024);
    }
    public static int MemoryLoad() { var m = new MemStatus(); m.Length = (uint)Marshal.SizeOf(typeof(MemStatus)); return GlobalMemoryStatusEx(ref m) ? (int)m.Load : -1; }

    // CPU use since the last call, in percent (the first call averages since boot). Kernel time includes idle time.
    [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    static long lastIdle, lastTotal;
    public static int CpuLoad()
    {
        long idle, kernel, user; if (!GetSystemTimes(out idle, out kernel, out user)) return -1;
        long total = kernel + user, dt = total - lastTotal, di = idle - lastIdle; lastIdle = idle; lastTotal = total;
        return dt <= 0 ? 0 : (int)Math.Max(0, Math.Min(100, Math.Round(100.0 * (dt - di) / dt)));
    }

    public static string DownloadsFolder()
    {
        IntPtr p;
        if (SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, IntPtr.Zero, out p) == 0)
        {
            try { return Marshal.PtrToStringUni(p); } finally { Marshal.FreeCoTaskMem(p); }
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    public static void EnablePrivilege(string name)
    {
        IntPtr token; long luid;
        if (!OpenProcessToken(GetCurrentProcess(), 0x20 | 0x8, out token)) throw new Exception("Cannot open process token (run as administrator).");
        try
        {
            if (!LookupPrivilegeValue(null, name, out luid)) throw new Exception("Unknown privilege " + name + ".");
            var tp = new TokenPriv { Count = 1, Luid = luid, Attr = 2 };
            AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
            if (Marshal.GetLastWin32Error() != 0) throw new Exception("Privilege " + name + " not granted (run as administrator).");
        }
        finally { CloseHandle(token); }
    }

    static int SetInfo(int cls, object data)
    {
        var h = GCHandle.Alloc(data, GCHandleType.Pinned);
        try { return NtSetSystemInformation(cls, h.AddrOfPinnedObject(), Marshal.SizeOf(data)); }
        finally { h.Free(); }
    }

    // SystemMemoryListInformation (80): 2 empty working sets, 3 flush modified list, 4 purge standby list.
    public static void MemoryListCommand(int command)
    {
        EnablePrivilege("SeProfileSingleProcessPrivilege");
        int status = SetInfo(80, command);
        if (status != 0) throw new Exception("Windows refused memory command " + command + " (0x" + status.ToString("X8") + ").");
    }

    // SystemCombinePhysicalMemoryInformation (130): merge identical memory pages. Off on some PCs - not an error.
    public static void CombinePages(List<string> log)
    {
        EnablePrivilege("SeProfileSingleProcessPrivilege");
        if (SetInfo(130, new MemoryCombineInformationEx()) != 0) log.Add("Memory page combining is turned off on this PC (skipped).");
    }

    public static void FlushFileCache()
    {
        EnablePrivilege("SeIncreaseQuotaPrivilege");
        if (!SetSystemFileCacheSize(new IntPtr(-1), new IntPtr(-1), 0)) throw new Exception("Could not clear the file cache (error " + Marshal.GetLastWin32Error() + ").");
    }

    // Writes pending disk writes of every fixed drive to disk (WinMemoryCleaner "modified file cache").
    public static void FlushVolumes()
    {
        foreach (var d in DriveInfo.GetDrives().Where(x => x.DriveType == DriveType.Fixed && x.IsReady))
        {
            using (var h = CreateFile(@"\\.\" + d.Name.TrimEnd('\\'), 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
            {
                if (h.IsInvalid) throw new Exception("Cannot open drive " + d.Name + " (run as administrator).");
                if (!FlushFileBuffers(h)) throw new Exception("Could not flush drive " + d.Name + ".");
            }
        }
    }
}

// Three power plans built from Windows' Balanced plan, with fixed IDs so the app always finds its own.
// Your own settings (screen-off and sleep timers, lid, buttons, battery warnings, brightness) are copied from the plan you are on.
static class PowerModes
{
    const string Balanced = "381b4222-f694-41f0-9685-ff5bb260df2e";
    const string Cpu = "54533251-82be-4824-96c1-47b60b740d00", Pci = "501a4d13-42af-4429-9fd1-a8218c268e20",
        Wifi = "19cbb8fa-5279-450e-9fac-8a3d5fedd0c1", Gfx = "44f3beca-a7c0-460e-9df2-bb8b99e0cba6", Saver = "de830923-a562-41af-a086-e3a2c6bad2da";
    const string MinState = "893dee8e-2bef-41e0-89c6-b55d0929964c", MaxState = "bc5038f7-23e0-4960-96da-33abaf5935ec",
        Turbo = "be337238-0d82-4146-a960-4f3749d470c7",   // 0 off, 2 aggressive
        Epp = "36687f9e-e3a5-4dbf-b1dc-15eb381c6863",     // 0 = max speed ... 100 = max saving
        Idle = "5d76a2ca-e8c0-402f-a133-2158492d58ad",    // 0 = CPU may sleep (your SetCPUIdleState.bat)
        Cooling = "94d3a615-a899-4ac5-ae2b-e4d8f634367f", // 0 passive (slow CPU before fan), 1 active (fan first)
        Aspm = "ee12f906-d277-404b-b6da-e5fa1a576df5",    // 0 off, 1 moderate, 2 max saving
        WifiSave = "12bbebe6-58d6-4636-95bb-3217ef867c1a",// 0 max performance ... 3 max saving
        GfxPlan = "3619c3f2-afb2-4afc-b0e9-e7fef372de36", // Intel graphics: 0 battery, 1 balanced, 2 performance
        SaverAt = "e69653ca-cf7f-4f05-aa73-cb833fa90ad4"; // Energy Saver turns on below this battery %
    const string Video = "7516b95f-f776-4464-8c53-06167f40cc99", Bright = "aded5e82-b909-4619-9949-f5d71dac0bcb",
        Adaptive = "fbd9aa66-9553-4097-ba44-ed6e9d65eab8"; // 0 = screen brightness only changes when you change it

    // powercfg /qh of one setting ends with its current AC and DC values (hex). Language-independent.
    public static long[] LastTwoValues(string q)
    {
        var m = Regex.Matches(q ?? "", "0x([0-9a-fA-F]{8})");
        if (m.Count < 2) return null;
        return new[] { Convert.ToInt64(m[m.Count - 2].Groups[1].Value, 16), Convert.ToInt64(m[m.Count - 1].Groups[1].Value, 16) };
    }

    // Every setting of a plan from one powercfg /qh dump: setting GUID -> {AC, DC}.
    // A setting's block starts at a line holding a GUID; its current values are the block's last two hex numbers.
    public static Dictionary<string, long[]> Values(string dump)
    {
        var d = new Dictionary<string, long[]>(StringComparer.OrdinalIgnoreCase);
        string id = ""; var block = new System.Text.StringBuilder();
        foreach (var line in (dump ?? "").Split('\n').Concat(new[] { "00000000-0000-0000-0000-000000000000" }))
        {
            string g = ParseGuid(line);
            if (g.Length == 0) { block.AppendLine(line); continue; }
            var v = LastTwoValues(block.ToString());
            if (id.Length > 0 && v != null) d[id] = v;
            id = g; block.Clear();
        }
        return d;
    }

    // Your own choices. A mode copies them from the plan you are on, so switching never changes when the screen
    // turns off, when the PC sleeps, what the lid and power button do, battery warnings or brightness.
    const string SleepSub = "238c9fa8-0aad-41ed-83f4-97be242c8f20", ButtonSub = "4f971e89-eebd-4455-a8de-9e59040e7347",
        DiskSub = "0012ee47-9041-4b5d-9b77-535fba8b1442", BatterySub = "e73a048d-bf27-4f12-9731-8b2076e8891f";
    public static readonly string[][] Yours = {
        new[] { Video, Bright },
        new[] { Video, "3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e" },     // turn screen off after
        new[] { Video, "17aaa29b-8b43-4b94-aafe-35f64daaf1ee" },     // dim screen after
        new[] { Video, "f1fbfde2-a960-4165-9f88-50667911ce96" },     // dimmed brightness
        new[] { Video, "8ec4b3a5-6868-48c2-be75-4f3044be88a7" },     // screen off when locked
        new[] { SleepSub, "29f6c1db-86da-48c5-9fdb-f2b67b1f44da" },  // sleep after
        new[] { SleepSub, "9d7815a6-7ee4-497e-8888-515a05f02364" },  // hibernate after
        new[] { SleepSub, "94ac6d29-73ce-41a6-809f-6363ba21b47e" },  // hybrid sleep
        new[] { SleepSub, "bd3b718a-0680-4d9d-8ab2-e1d2b4ac806d" },  // wake timers
        new[] { SleepSub, "7bc4a2f9-d8fc-4469-b07b-33eb785aaca0" },  // sleep after waking unattended
        new[] { DiskSub, "6738e2c4-e8a5-4a42-b16a-e040e769756e" },   // turn disk off after
        new[] { ButtonSub, "5ca83367-6e45-459f-a27b-476b1d01c936" }, // closing the lid
        new[] { ButtonSub, "7648efa3-dd9c-4e3e-b566-50f929386280" }, // power button
        new[] { ButtonSub, "96996bc0-ad50-47ec-923b-6f41874dd9eb" }, // sleep button
        new[] { BatterySub, "637ea02f-bbcb-4015-8e2c-a1c7b9c0b546" }, // critical battery action
        new[] { BatterySub, "9a66d8d7-4ff7-4ef9-b5a2-5a326ca2a469" }, // critical battery level
        new[] { BatterySub, "8183ba9a-e910-48da-8769-14ae6dc1170a" }, // low battery level
        new[] { BatterySub, "d8742dcb-3e6a-4b3c-b3fe-374623cdcf06" }, // low battery action
        new[] { BatterySub, "bcded951-187b-4d05-bccc-f7e51960c258" }, // low battery notification
        new[] { BatterySub, "f3c5027d-cd16-4930-aa6b-90db844a8f00" }, // reserve battery level
    };

    const string Usb = "2a737441-1930-4402-8d77-b2bebba308a3", UsbSuspend = "48e6b7a6-50f5-4782-a5d4-53bb8f07e226", // 1 = idle USB devices may sleep
        Cores = "0cc5b647-c1df-4637-891a-dec35c318583"; // minimum unparked cores %: 100 = every core awake

    // What a mode does besides the power plan. Pause = pause background services; Optimize = the full Optimize run.
    public enum Work { None, Pause, Optimize }
    public class Mode
    {
        public string Name, Guid, Blurb; public Work Work; public int Fan = -1; public Color Led; public List<string[]> Settings = new List<string[]>();
        public Mode S(string sub, string id, int ac, int dc) { Settings.Add(new[] { sub, id, ac.ToString(), dc.ToString(), "0" }); return this; } // required
        public Mode O(string sub, string id, int ac, int dc) { Settings.Add(new[] { sub, id, ac.ToString(), dc.ToString(), "1" }); return this; } // skipped if unsupported
    }

    static Mode Base(string name, string guid, string blurb, Work work, int fan, Color led)
    {
        return new Mode { Name = name, Guid = guid, Blurb = blurb, Work = work, Fan = fan, Led = led }
            .S(Cpu, MinState, 5, 5).S(Cpu, Idle, 0, 0).O(Video, Adaptive, 0, 0);
    }

    public static readonly Mode[] All = {
        // Like Windows' power saver: turbo off, CPU capped on battery, Energy Saver always on when unplugged.
        Base("Battery", "6b1d2a3e-0f4c-4c1e-9a51-5b0e7c1a0b01", "Longest battery: turbo off, CPU capped on battery, Energy Saver on, background paused.", Work.Pause, HpFan.Quiet, Color.FromArgb(0xFF, 0xC4, 0x00)) // yellow
            .S(Cpu, Turbo, 0, 0).S(Cpu, Epp, 90, 100).S(Cpu, MaxState, 100, 70).S(Cpu, Cooling, 0, 0)
            .O(Pci, Aspm, 2, 2).O(Wifi, WifiSave, 3, 3).O(Gfx, GfxPlan, 0, 0).O(Saver, SaverAt, 100, 100).O(Usb, UsbSuspend, 1, 1),
        // Quiet fast: lower clocks at once and stop background disk/CPU work, so heat and fan drop quickly. Screen stays bright.
        Base("Silent", "6b1d2a3e-0f4c-4c1e-9a51-5b0e7c1a0b02", "Quiet: turbo off, cool CPU, background paused, so the fan winds down fast.", Work.Pause, HpFan.Quiet, Color.FromArgb(0x2F, 0xD3, 0x6F)) // green
            .S(Cpu, Turbo, 0, 0).S(Cpu, Epp, 80, 90).S(Cpu, MaxState, 100, 100).S(Cpu, Cooling, 0, 0)
            .O(Pci, Aspm, 1, 2).O(Wifi, WifiSave, 0, 2).O(Gfx, GfxPlan, 2, 2).O(Usb, UsbSuspend, 1, 1),
        // Game-ready: full turbo, every core awake, nothing put to sleep, then the Optimize run frees memory.
        Base("Performance", "6b1d2a3e-0f4c-4c1e-9a51-5b0e7c1a0b03", "Game-ready: full turbo, all cores awake, background paused, memory freed.", Work.Optimize, HpFan.Performance, Color.FromArgb(0xD7, 0x19, 0x21)) // red
            .S(Cpu, Turbo, 2, 2).S(Cpu, Epp, 0, 10).S(Cpu, MaxState, 100, 100).S(Cpu, Cooling, 1, 1).O(Cpu, Cores, 100, 100)
            .O(Pci, Aspm, 0, 1).O(Wifi, WifiSave, 0, 0).O(Gfx, GfxPlan, 2, 2).O(Usb, UsbSuspend, 0, 1),
    };

    public static string ParseGuid(string s)
    {
        var m = Regex.Match(s ?? "", "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
        return m.Success ? m.Value.ToLowerInvariant() : "";
    }

    public static string ParseName(string s)
    {
        var m = Regex.Match(s ?? "", @"\(([^)]*)\)");
        return m.Success ? m.Groups[1].Value : "unknown";
    }

    public static string ActiveLine() { try { return Tasks.Output("powercfg", "/getactivescheme"); } catch { return ""; } }

    public static void Apply(Mode m, List<string> log)
    {
        // Read the plan you are on before anything changes: your own settings are copied from it.
        var from = Values(Tasks.Output("powercfg", "/qh SCHEME_CURRENT"));
        if (Tasks.Output("powercfg", "/list").IndexOf(m.Guid, StringComparison.OrdinalIgnoreCase) < 0)
        {
            Tasks.Run("powercfg", "/duplicatescheme " + Balanced + " " + m.Guid);
            log.Add("Created power plan: Nitro - " + m.Name);
        }
        Tasks.Run("powercfg", "/changename " + m.Guid + " \"Nitro - " + m.Name + "\" \"" + m.Blurb + "\"");
        var want = new List<string[]>(m.Settings);
        int kept = 0;
        foreach (var y in Yours)
        {
            long[] v; if (!from.TryGetValue(y[1], out v)) continue; // not on this PC (no lid, no battery)
            want.Add(new[] { y[0], y[1], v[0].ToString(), v[1].ToString(), "1" }); kept++;
        }
        var now = Values(Tasks.Output("powercfg", "/qh " + m.Guid));
        int wrote = 0;
        foreach (var s in want)
        {
            long[] cur;
            if (now.TryGetValue(s[1], out cur) && cur[0].ToString() == s[2] && cur[1].ToString() == s[3]) continue; // already right: skip, switching stays fast
            try
            {
                Tasks.Run("powercfg", "/setacvalueindex " + m.Guid + " " + s[0] + " " + s[1] + " " + s[2]);
                Tasks.Run("powercfg", "/setdcvalueindex " + m.Guid + " " + s[0] + " " + s[1] + " " + s[3]);
                wrote++;
            }
            catch (Exception e)
            {
                if (s[4] != "1") throw;
                log.Add("Skipped a setting this PC doesn't support (" + s[1] + "): " + e.Message);
            }
        }
        log.Add("Kept your screen-off, sleep, lid, battery and brightness settings (" + kept + " kept, " + wrote + " values written).");
        Tasks.Run("powercfg", "/setactive " + m.Guid);
        log.Add("Switched to " + m.Name + " mode.");
    }
}

// HP firmware fan profiles through HP's BIOS WMI interface (the same calls Linux's hp-wmi driver makes).
// Only written after a read succeeds, so laptops without profiles are left alone. Needs administrator rights.
static class HpFan
{
    public const int Performance = 0, Default = 1, Cool = 2, Quiet = 3;
    public static string Name(int p) { return p == Performance ? "Performance" : p == Cool ? "Cool" : p == Quiet ? "Quiet" : "Default"; }
    public static volatile int Present = -1; // 1 when this laptop has the profiles; checked once in the background at start
    public static int For(PowerModes.Mode m) { return m.Fan == Quiet && Settings.CoolFan ? Cool : m.Fan; } // Silent and Battery can trade Quiet for Cool
    public static void Apply(PowerModes.Mode m) // now, off the UI thread: the firmware call takes a moment
    {
        System.Threading.ThreadPool.QueueUserWorkItem(_ => { var log = new List<string>(); var err = new List<string>(); try { Set(For(m), log); } catch (Exception e) { err.Add(e.Message); } Settings.Log("Fan profile", log, err); });
    }

    static ManagementBaseObject Call(int command, byte[] data, string method)
    {
        var scope = new ManagementScope(@"\\.\root\wmi");
        using (var cls = new ManagementClass(scope, new ManagementPath("hpqBIntM"), null))
        using (var inCls = new ManagementClass(scope, new ManagementPath("hpqBDataIn"), null))
            foreach (ManagementObject inst in cls.GetInstances())
            {
                var input = inCls.CreateInstance();
                input["Sign"] = new byte[] { 0x53, 0x45, 0x43, 0x55 }; // "SECU"
                input["Command"] = (uint)command; input["CommandType"] = (uint)0x4C; input["Size"] = (uint)data.Length; input["hpqBData"] = data;
                var args = inst.GetMethodParameters(method); args["InData"] = input;
                var result = inst.InvokeMethod(method, args, null);
                return result == null ? null : result["OutData"] as ManagementBaseObject;
            }
        return null;
    }
    static bool Ok(ManagementBaseObject o) { return o != null && Convert.ToUInt32(o["rwReturnCode"]) == 0; }

    // -1 when this laptop has no profiles (or no administrator rights).
    public static int Read()
    {
        try
        {
            var o = Call(1, new byte[4], "hpqBIOSInt128");
            var d = Ok(o) ? o["Data"] as byte[] : null;
            return d != null && d.Length > 0 && d[0] <= 3 ? d[0] : -1;
        }
        catch { return -1; }
    }

    public static void Set(int profile, List<string> log)
    {
        int now = Read();
        if (now < 0) { log.Add("HP fan profiles: not available on this laptop (left alone)."); return; }
        if (now == profile) { log.Add("HP fan profile already " + Name(profile) + "."); return; }
        if (!Ok(Call(2, new byte[] { (byte)profile, 0, 0, 0 }, "hpqBIOSInt0"))) throw new Exception("HP firmware refused fan profile " + Name(profile) + ".");
        log.Add("HP fan profile: " + Name(now) + " -> " + Name(profile) + ".");
    }
}

static class Tasks
{
    static readonly string Win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    static readonly string Profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    static readonly string Local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    static readonly string ProgData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
    public static readonly string Downloads = Norm(Native.DownloadsFolder());

    static string Norm(string p) { return Path.GetFullPath(p).TrimEnd('\\'); }

    public static void Run(string exe, string args, params int[] okCodes)
    {
        using (var p = Process.Start(new ProcessStartInfo(exe, args) { CreateNoWindow = true, UseShellExecute = false }))
        {
            p.WaitForExit();
            if (p.ExitCode != 0 && !okCodes.Contains(p.ExitCode)) throw new Exception(Path.GetFileName(exe) + " failed (exit code " + p.ExitCode + ").");
        }
    }

    public static string Output(string exe, string args)
    {
        using (var p = Process.Start(new ProcessStartInfo(exe, args) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true }))
        {
            string s = p.StandardOutput.ReadToEnd(); p.WaitForExit(); return s;
        }
    }

    // ---------- Apps and services ----------
    static readonly HashSet<string> Protected = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
        "system", "idle", "smss", "csrss", "wininit", "winlogon", "services", "lsass", "svchost", "dwm", "explorer",
        "fontdrvhost", "audiodg", "spoolsv", "memory compression", "registry", "sihost", "ctfmon", "msmpeng", "nitro" };
    public static bool IsProtected(string name) { return Protected.Contains(name); }

    static void StopService(string name, List<string> log)
    {
        using (var sc = new ServiceController(name))
        {
            if (sc.Status != ServiceControllerStatus.Running) return;
            sc.Stop();
            sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
            log.Add("Paused service: " + sc.DisplayName);
        }
    }

    public static void CloseApp(string name, List<string> log)
    {
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 4);
        if (IsProtected(name)) { log.Add("Skipped " + name + ": Windows needs it."); return; }
        foreach (var p in Process.GetProcessesByName(name))
        {
            using (p)
            {
                try { p.Kill(); p.WaitForExit(5000); log.Add("Closed app: " + name); }
                catch (Exception e) { log.Add("Could not close " + name + ": " + e.Message); }
            }
        }
    }

    // ---------- Storage ----------
    // Lists files in t.Dir matching t.Pattern and older than t.MinAge hours, plus old subfolders. Deletes nothing.
    // Never follows links/junctions; refuses Downloads and top-level system folders.
    public static void Find(Target t)
    {
        t.Files.Clear(); t.Dirs.Clear(); t.Bytes = t.Count = 0; t.Error = null;
        string busy = t.Busy != null ? t.Busy() : null; if (busy != null) throw new Exception(busy);
        if (t.Dir == null) { if (t.Measure != null) t.Measure(t); return; }
        foreach (var d in new[] { t.Dir }.Concat(t.Also ?? new string[0])) FindIn(t, d);
        t.Count = t.Files.Count;
    }
    static void FindIn(Target t, string root)
    {
        string dir = Norm(root), pattern = t.Pattern;
        bool everything = pattern == "*";
        bool downloadsPlace = t.AllowDownloads && t.Optional && string.Equals(dir, Downloads, StringComparison.OrdinalIgnoreCase);
        if (!downloadsPlace && (IsInside(dir, Downloads) || IsInside(Downloads, dir))) throw new Exception("Refusing to touch Downloads (" + dir + ").");
        if (everything && (Path.GetPathRoot(dir).TrimEnd('\\') == dir || new[] { Profile, Win, ProgData, Local }.Any(x => string.Equals(Norm(x), dir, StringComparison.OrdinalIgnoreCase))))
            throw new Exception("Refusing to empty a whole system folder (" + dir + ").");
        if (t.MustBeTemp && !string.Equals(Path.GetFileName(dir), "Temp", StringComparison.OrdinalIgnoreCase))
            throw new Exception("Temp folder points to " + dir + ", which is not a Temp folder. Skipped for safety.");
        if (!Directory.Exists(dir)) return;

        // .NET also matches "*.log" against "x.log1": keep only the exact extension.
        string ext = pattern.StartsWith("*.") && pattern.IndexOfAny(new[] { '*', '?' }, 1) < 0 ? pattern.Substring(1) : null;
        DateTime cutoff = DateTime.UtcNow.AddHours(-t.MinAge);
        var stack = new Stack<DirectoryInfo>(); stack.Push(new DirectoryInfo(dir));
        while (stack.Count > 0)
        {
            var d = stack.Pop();
            try
            {
                foreach (var f in d.GetFiles(pattern))
                    if (f.LastWriteTimeUtc <= cutoff && (ext == null || f.Name.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
                    { t.Files.Add(f); t.Bytes += f.Length; }
            }
            catch { } // no access: skip
            if (!everything) continue;
            DirectoryInfo[] subs; try { subs = d.GetDirectories(); } catch { continue; }
            foreach (var s in subs)
            {
                if ((s.Attributes & FileAttributes.ReparsePoint) != 0) continue; // link: leave it and its target alone
                if (s.LastWriteTimeUtc < cutoff) t.Dirs.Add(s.FullName);         // judged before files inside are removed
                stack.Push(s);
            }
        }
    }

    // Deletes exactly the files Find listed, and only those unchanged since then. Files in use are kept.
    public static void Delete(Target t, List<string> log) { Delete(t, log, null); }
    public static void Delete(Target t, List<string> log, Action<long> step)
    {
        t.Freed = 0; t.Deleted = t.Kept = 0;
        if (t.Act != null) { t.Act(log); t.Freed = t.Bytes; return; }
        if (t.Files.Count == 0) return;
        string busy = t.Busy != null ? t.Busy() : null; if (busy != null) throw new Exception(busy); // opened since the scan
        if (t.Before != null) t.Before(log);
        long n = 0;
        foreach (var f in t.Files)
        {
            if (step != null && (++n & 63) == 0) step(n); // every 64 files
            try
            {
                var seen = f.LastWriteTimeUtc; long len = f.Length;
                if (!t.AllowDownloads && IsInside(f.FullName, Downloads)) { t.Kept++; continue; }
                f.Refresh();
                if (!f.Exists || f.LastWriteTimeUtc != seen) { t.Kept++; continue; } // gone or changed since the scan
                if (f.IsReadOnly) f.IsReadOnly = false;
                f.Delete(); t.Freed += len; t.Deleted++;
            }
            catch { t.Kept++; } // in use or no access
        }
        foreach (var d in t.Dirs.OrderByDescending(x => x.Length)) { try { Directory.Delete(d, false); } catch { } }
        log.Add("Deleted " + t.Deleted.ToString("N0") + " files (" + Theme.Bytes(t.Freed) + "): " + t.Label + "  [" + t.Where + "]"
            + (t.Kept > 0 ? "  kept " + t.Kept.ToString("N0") + " in use or changed" : ""));
    }

    // Find then Delete in one go (used by the self-test).
    public static long CleanFolder(string dir, string pattern, double minAgeHours, string label, List<string> log)
    {
        var t = new Target { Label = label, Dir = dir, Pattern = pattern, MinAge = minAgeHours };
        Find(t); Delete(t, log); return t.Freed;
    }

    // Optional places are skipped unless the owner confirmed them. progress(done, total, label) is called per file.
    public static void DeletePicked(IEnumerable<Target> targets, List<string> log, List<string> errors, bool optionalConfirmed, Action<long, long, string> progress)
    {
        var todo = targets.Where(x => x.Picked && x.Error == null && (optionalConfirmed || !x.Optional)).ToList();
        long total = todo.Sum(t => Math.Max(1, t.Files.Count)), done = 0;
        foreach (var t in todo)
        {
            var target = t; long start = done;
            if (progress != null) progress(done, total, t.Label);
            try { Delete(t, log, n => { if (progress != null) progress(start + n, total, target.Label); }); } catch (Exception e) { errors.Add(t.Label + ": " + e.Message); }
            done = start + Math.Max(1, t.Files.Count);
        }
        if (progress != null) progress(total, total, "");
    }
    public static void DeletePicked(IEnumerable<Target> targets, List<string> log, List<string> errors) { DeletePicked(targets, log, errors, false, null); }

    static bool IsInside(string path, string folder)
    {
        return string.Equals(path, folder, StringComparison.OrdinalIgnoreCase) || path.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase);
    }

    static Option Storage(string key, string label, bool on, params Target[] places)
    {
        var o = new Option(key, label, on, null);
        foreach (var t in places) { t.Owner = o; o.Targets.Add(t); }
        return o;
    }
    static Target At(string label, string dir, string pattern, double minAge) { return new Target { Label = label, Dir = dir, Pattern = pattern, MinAge = minAge }; }
    static string[] Subdirs(string dir) { try { return Directory.Exists(dir) ? Directory.GetDirectories(dir) : new string[0]; } catch { return new string[0]; } }

    // A browser rewrites its cache while a window is open, so it is left alone until closed. Its background helpers don't count.
    static Target Browser(string name, string process, string[] dirs, int profiles)
    {
        return new Target
        {
            Label = name + " cache", Dir = dirs[0], Also = dirs.Skip(1).ToArray(),
            Note = (profiles == 1 ? "1 profile" : profiles + " profiles") + "  \u00B7  you stay signed in",
            Busy = () => HasWindow(process) ? name + " is open. Close it first." : null
        };
    }
    public static bool HasWindow(string process)
    {
        var all = Process.GetProcessesByName(process);
        try { return all.Any(p => p.MainWindowHandle != IntPtr.Zero); } finally { foreach (var p in all) p.Dispose(); }
    }

    // Background services safe to pause before a game. Windows starts them again at the next restart.
    static readonly string[][] Services = {
        new[] { "Splunkd", "Splunk (log indexing)" },
        new[] { "WSearch", "Windows Search indexing" },
        new[] { "SysMain", "SysMain (app preloading)" },
        new[] { "DiagTrack", "Windows telemetry" },
        new[] { "HpTouchpointAnalyticsService", "HP Insights Analytics" },
        new[] { "HPAppHelperCap", "HP App Helper" },
        new[] { "HPDiagsCap", "HP Diagnostics" },
        new[] { "HPSysInfoCap", "HP System Info" },
        new[] { "HPNetworkCap", "HP Network helper" },
    };

    public static List<Option> All()
    {
        var o = new List<Option>();

        // ---- Optimize: background apps first, so the memory they free gets cleaned too ----
        var installed = new HashSet<string>(ServiceController.GetServices().Select(s => s.ServiceName), StringComparer.OrdinalIgnoreCase);
        foreach (var s in Services)
        {
            if (!installed.Contains(s[0])) continue;
            string name = s[0];
            o.Add(new Option("svc." + name, "Pause until restart: " + s[1], true, l => StopService(name, l)));
        }
        o.Add(new Option("app.splunk-spotlight", "Close app: splunk-spotlight", true, l => CloseApp("splunk-spotlight", l)));
        o.Add(new Option("app.IGCCTray", "Close app: Intel Graphics Command Center tray icon", true, l => CloseApp("IGCCTray", l)));
        o.Add(new Option("app.postgres", "Close app: PostgreSQL database (only if you're not using it)", false, l => CloseApp("postgres", l)));

        // ---- Optimize: memory (also frees graphics memory - Intel graphics shares system RAM) ----
        o.Add(new Option("mem.ws", "Memory: trim RAM held by idle apps", true, l => Native.MemoryListCommand(2)));
        o.Add(new Option("mem.filecache", "Memory: clear system file cache", true, l => Native.FlushFileCache()));
        o.Add(new Option("mem.volumes", "Memory: write pending drive data to disk", true, l => Native.FlushVolumes()));
        o.Add(new Option("mem.mod", "Memory: clear modified page list", true, l => Native.MemoryListCommand(3)));
        o.Add(new Option("mem.standby", "Memory: clear cached files (standby list)", true, l => Native.MemoryListCommand(4)));
        o.Add(new Option("mem.combine", "Memory: merge duplicate memory pages", true, l => Native.CombinePages(l)));
        o.Add(new Option("mem.registry", "Memory: flush registry cache", true, l =>
        {
            int s = Native.NtSetSystemInformation(155, IntPtr.Zero, 0);
            if (s != 0) throw new Exception("Registry cache flush refused (0x" + s.ToString("X8") + ").");
        }));

        // ---- Clean Storage (Downloads is never touched) ----
        o.Add(Storage("disk.usertemp", "Storage: your temp files (older than 1 day)", true,
            new Target { Label = "Your temp files, older than 1 day", Dir = Path.GetTempPath(), MinAge = 24, MustBeTemp = true }));
        o.Add(Storage("disk.wintemp", "Storage: Windows temp files (older than 1 day)", true,
            new Target { Label = "Windows temp files, older than 1 day", Dir = Path.Combine(Win, "Temp"), MinAge = 24, MustBeTemp = true }));
        var wu = At("Windows Update downloads", Path.Combine(Win, @"SoftwareDistribution\Download"), "*", 0);
        wu.Before = l => { StopService("wuauserv", l); StopService("bits", l); }; // Windows restarts them when needed
        o.Add(Storage("disk.wudl", "Storage: leftover Windows Update installer files", true, wu));
        o.Add(Storage("disk.do", "Storage: Delivery Optimization cache (update sharing)", true,
            At("Delivery Optimization cache", Path.Combine(Win, @"ServiceProfiles\NetworkService\AppData\Local\Microsoft\Windows\DeliveryOptimization\Cache"), "*", 0)));
        o.Add(Storage("disk.logs", "Storage: old Windows and update logs", true,
            At("Windows update logs", Path.Combine(Win, @"Logs\CBS"), "*.log", 0),
            At("Windows update log archives", Path.Combine(Win, @"Logs\CBS"), "*.cab", 0),
            At("Windows Update trace logs", Path.Combine(Win, @"Logs\WindowsUpdate"), "*.etl", 0),
            At("DISM logs", Path.Combine(Win, @"Logs\DISM"), "*.log", 0),
            At("Windows setup logs", Path.Combine(Win, "Panther"), "*.log", 0)));
        o.Add(Storage("disk.wer", "Storage: crash reports and memory dumps", true,
            At("Error reports", Path.Combine(ProgData, @"Microsoft\Windows\WER\ReportArchive"), "*", 0),
            At("Queued error reports", Path.Combine(ProgData, @"Microsoft\Windows\WER\ReportQueue"), "*", 0),
            At("App crash dumps", Path.Combine(Local, "CrashDumps"), "*", 0),
            At("Minidumps", Path.Combine(Win, "Minidump"), "*", 0),
            At("Kernel reports", Path.Combine(Win, "LiveKernelReports"), "*.dmp", 0),
            At("Full memory dump", Win, "MEMORY.DMP", 0)));
        o.Add(Storage("disk.thumbs", "Storage: thumbnail cache (rebuilds itself)", true,
            At("Thumbnail cache", Path.Combine(Local, @"Microsoft\Windows\Explorer"), "thumbcache_*.db", 0)));
        o.Add(Storage("disk.winsxs", "Storage: old Windows update versions (takes several minutes)", true, new Target
        {
            Label = "Old Windows update versions", Note = "Windows removes these itself. Takes several minutes.",
            Act = l => { Run("dism.exe", "/Online /Cleanup-Image /StartComponentCleanup /Quiet /NoRestart", 3010); l.Add("Removed old Windows update versions."); }
        }));
        // ---- Browser caches: copies of pages kept to load them faster. Only cache folders: cookies, passwords and history stay ----
        foreach (var b in new[] {
            new[] { "chrome", "Chrome", "chrome", @"Google\Chrome\User Data" }, new[] { "edge", "Edge", "msedge", @"Microsoft\Edge\User Data" },
            new[] { "brave", "Brave", "brave", @"BraveSoftware\Brave-Browser\User Data" } })
        {
            var profiles = Subdirs(Path.Combine(Local, b[3])).Where(p => File.Exists(Path.Combine(p, "Preferences"))).ToList();
            var dirs = profiles.SelectMany(p => new[] { "Cache", "Code Cache", "GPUCache" }.Select(c => Path.Combine(p, c))).ToArray();
            if (dirs.Length > 0) o.Add(Storage("disk." + b[0], "Storage: " + b[1] + " cache (keeps logins and history)", true, Browser(b[1], b[2], dirs, profiles.Count(p => Path.GetFileName(p) != "System Profile"))));
        }
        var fox = Subdirs(Path.Combine(Local, @"Mozilla\Firefox\Profiles")).Select(p => Path.Combine(p, "cache2")).ToArray();
        if (fox.Length > 0) o.Add(Storage("disk.firefox", "Storage: Firefox cache (keeps logins and history)", true, Browser("Firefox", "firefox", fox, fox.Length)));

        // ---- Optional: may hold the owner's own files. Hidden until "Show optional", never pre-ticked, confirmed before deleting ----
        o.Add(Storage("disk.downloads", "Optional: every file in Downloads (permanent)", false,
            new Target { Label = "Downloads, every file", Dir = Downloads, MinAge = 0, Optional = true, AllowDownloads = true }));
        o.Add(Storage("disk.recycle", "Storage: empty Recycle Bin (permanent)", false, new Target
        {
            Label = "Recycle Bin", Note = "Everything in the Recycle Bin, on every drive.", Optional = true,
            Measure = t => { var r = new Native.RecycleInfo(); r.Size = Marshal.SizeOf(r); if (Native.SHQueryRecycleBin(null, ref r) == 0) { t.Bytes = r.Bytes; t.Count = r.Items; } },
            Act = l => { Native.SHEmptyRecycleBin(IntPtr.Zero, null, 0x1 | 0x2 | 0x4); l.Add("Emptied Recycle Bin."); }
        }));
        return o;
    }
}

static class Settings
{
    public static readonly string Dir = Home();
    static string Home()
    {
        string app = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), dir = Path.Combine(app, "Nitro"), old = Path.Combine(app, "PCOptimizer");
        try { if (!Directory.Exists(dir) && Directory.Exists(old)) Directory.Move(old, dir); } catch { } // keep settings and log from before the rename
        return dir;
    }
    public static readonly string LogPath = Path.Combine(Dir, "log.txt");
    static readonly string FilePath = Path.Combine(Dir, "settings.txt");
    public static string ExtraApps = "";
    public static bool Animations = true, Fahrenheit, CoolFan;
    static readonly Dictionary<string, double> times = new Dictionary<string, double>(); // last run length per job, for time estimates
    static List<Option> loaded;

    public static void Load(List<Option> opts)
    {
        loaded = opts;
        if (!File.Exists(FilePath)) return;
        foreach (var line in File.ReadAllLines(FilePath))
        {
            int i = line.IndexOf('='); if (i < 0) continue;
            string k = line.Substring(0, i), v = line.Substring(i + 1);
            if (k == "extra.apps") { ExtraApps = v; continue; }
            if (k == "ui.animations") { Animations = v != "0"; continue; }
            if (k == "ui.fahrenheit") { Fahrenheit = v == "1"; continue; }
            if (k == "fan.cool") { CoolFan = v == "1"; continue; }
            double sec; if (k.StartsWith("time.") && double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out sec)) { times[k] = sec; continue; }
            var o = opts.FirstOrDefault(x => x.Key == k); if (o != null && !o.Optional) o.On = v == "1";
        }
    }

    // Back to how Nitro ships; job time estimates are kept. Nothing is saved until the caller saves.
    public static void Reset(List<Option> opts)
    {
        foreach (var o in opts) if (!o.Optional) o.On = o.Default;
        Animations = true; Fahrenheit = CoolFan = false; ExtraApps = "";
    }

    public static double Seconds(string job, double fallback) { double s; return times.TryGetValue("time." + job, out s) ? s : fallback; }
    public static void Remember(string job, double seconds) { times["time." + job] = seconds; try { if (loaded != null) Save(loaded); } catch { } }

    public static void Save(List<Option> opts)
    {
        Directory.CreateDirectory(Dir);
        var lines = opts.Where(o => !o.Optional).Select(o => o.Key + "=" + (o.On ? "1" : "0")).ToList();
        lines.Add("extra.apps=" + ExtraApps);
        lines.Add("ui.animations=" + (Animations ? "1" : "0")); lines.Add("ui.fahrenheit=" + (Fahrenheit ? "1" : "0")); lines.Add("fan.cool=" + (CoolFan ? "1" : "0"));
        lines.AddRange(times.Select(p => p.Key + "=" + p.Value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)));
        File.WriteAllLines(FilePath, lines);
    }

    public static void Log(string title, List<string> log, List<string> errors)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var lines = new List<string> { "=== " + title + "  " + DateTime.Now };
            lines.AddRange(log); lines.AddRange(errors.Select(e => "FAILED  " + e)); lines.Add("");
            File.AppendAllLines(LogPath, lines);
        }
        catch { }
    }
}

// Apps that open when Windows starts, from the places Task Manager's Startup tab reads. On and off use Task Manager's own
// switch (StartupApproved): the app's entry stays where it is, so turning it back on restores it exactly.
// ponytail: HKCU is the account Nitro runs as; an admin elevating for another user sees the admin's own apps.
class StartupApp { public string Name, Detail, Approved, Value; public Microsoft.Win32.RegistryHive Hive; public bool On, Windows; }

static class Startup
{
    const string Switches = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";
    const Microsoft.Win32.RegistryHive User = Microsoft.Win32.RegistryHive.CurrentUser, All = Microsoft.Win32.RegistryHive.LocalMachine;
    static Microsoft.Win32.RegistryKey Base(Microsoft.Win32.RegistryHive h) { return Microsoft.Win32.RegistryKey.OpenBaseKey(h, Microsoft.Win32.RegistryView.Registry64); }

    public static List<StartupApp> List()
    {
        var r = new List<StartupApp>();
        FromRun(r, User, @"Software\Microsoft\Windows\CurrentVersion\Run", "Run", "Only you");
        FromRun(r, All, @"Software\Microsoft\Windows\CurrentVersion\Run", "Run", "Everyone on this PC");
        FromRun(r, All, @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", "Run32", "Everyone on this PC");
        FromFolder(r, User, Environment.GetFolderPath(Environment.SpecialFolder.Startup), "Only you");
        FromFolder(r, All, Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), "Everyone on this PC");
        return r.Where(a => !a.Windows).OrderBy(a => a.On ? 0 : 1).ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList(); // Windows' own (the Security icon) isn't shown
    }
    static void FromRun(List<StartupApp> r, Microsoft.Win32.RegistryHive hive, string path, string group, string scope)
    {
        try
        {
            using (var b = Base(hive)) using (var k = b.OpenSubKey(path))
                if (k != null) foreach (var v in k.GetValueNames().Where(v => v.Length > 0)) r.Add(Make(hive, group, v, v, ExePath(Convert.ToString(k.GetValue(v))), scope));
        }
        catch { } // unreadable: nothing listed from there
    }
    static void FromFolder(List<StartupApp> r, Microsoft.Win32.RegistryHive hive, string dir, string scope)
    {
        try
        {
            foreach (var f in Directory.GetFiles(dir).Where(f => !Path.GetFileName(f).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)))
                r.Add(Make(hive, "StartupFolder", Path.GetFileName(f), Path.GetFileNameWithoutExtension(f), null, scope));
        }
        catch { }
    }
    static StartupApp Make(Microsoft.Win32.RegistryHive hive, string group, string value, string name, string exe, string scope)
    {
        var a = new StartupApp { Hive = hive, Approved = Switches + group, Value = value, Name = name, Detail = scope, On = IsOn(hive, Switches + group, value) };
        if (exe == null) return a;
        if (!File.Exists(exe)) { a.Detail = "Program not found  \u00B7  " + scope; return a; }
        try
        {
            var i = FileVersionInfo.GetVersionInfo(exe);
            if (!string.IsNullOrWhiteSpace(i.FileDescription)) a.Name = i.FileDescription.Trim();
            if (!string.IsNullOrWhiteSpace(i.CompanyName)) a.Detail = i.CompanyName.Trim() + "  \u00B7  " + scope;
        }
        catch { }
        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";
        a.Windows = exe.StartsWith(win, StringComparison.OrdinalIgnoreCase);
        return a;
    }
    // The program a Run command starts: "C:\a b\x.exe" -flag, C:\a b\x.exe /flag, or a bare name from System32.
    public static string ExePath(string cmd)
    {
        cmd = Environment.ExpandEnvironmentVariables((cmd ?? "").Trim());
        string p;
        if (cmd.StartsWith("\"")) { int q = cmd.IndexOf('"', 1); p = q > 1 ? cmd.Substring(1, q - 1) : cmd.Trim('"'); }
        else { int e = cmd.IndexOf(".exe", StringComparison.OrdinalIgnoreCase); p = e > 0 ? cmd.Substring(0, e + 4) : cmd.Split(' ')[0]; }
        return p.Length > 0 && !Path.IsPathRooted(p) ? Path.Combine(Environment.SystemDirectory, p) : p;
    }
    // Task Manager's bytes: first byte even = on (2), odd = off (3, then when it was turned off). No value = on.
    public static bool IsOn(Microsoft.Win32.RegistryHive hive, string path, string value)
    {
        try { using (var b = Base(hive)) using (var k = b.OpenSubKey(path)) { var d = k == null ? null : k.GetValue(value) as byte[]; return d == null || d.Length == 0 || (d[0] & 1) == 0; } }
        catch { return true; }
    }
    public static void Set(Microsoft.Win32.RegistryHive hive, string path, string value, bool on)
    {
        var d = new byte[12]; d[0] = (byte)(on ? 2 : 3);
        if (!on) BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()).CopyTo(d, 4);
        using (var b = Base(hive)) using (var k = b.CreateSubKey(path)) k.SetValue(value, d, Microsoft.Win32.RegistryValueKind.Binary);
    }
    public static void Set(StartupApp a, bool on) { if (a.Windows) return; Set(a.Hive, a.Approved, a.Value, on); a.On = on; }
}

// ===================== UI: Dot-Matrix Readout, one window =====================
// Three voices: dot-matrix for headings and readouts, mono capitals for labels and buttons, plain sans for reading.
// True black ground, white, one red used only for Performance, Delete, work in progress and errors.
// Everything is painted on one surface. Frames follow the screen's refresh (DwmFlush) and stop when nothing moves.
static class Theme
{
    public static readonly Color Ground = Color.Black, Ink = Color.FromArgb(0xED, 0xED, 0xED),
        Muted = Color.FromArgb(0x8A, 0x8A, 0x8A), Hair = Color.FromArgb(0x1F, 0x1F, 0x1F), Unlit = Color.FromArgb(0x1C, 0x1C, 0x1C),
        Outline = Color.FromArgb(0x2E, 0x2E, 0x2E), Edge = Color.FromArgb(0x6B, 0x6B, 0x6B) /* text-field border, ~3.5:1 */, Field = Color.FromArgb(0x12, 0x12, 0x12),
        RowHover = Color.FromArgb(0x16, 0x16, 0x16), Tile = Color.FromArgb(0x14, 0x14, 0x14);

    // Red is kept for what needs care, in every mode: Delete, errors, a hot CPU. The modes light the panels in their own colours.
    public static readonly Color Signal = Color.FromArgb(0xD7, 0x19, 0x21),
        Danger = Color.FromArgb(0xD7, 0x19, 0x21), DangerHover = Color.FromArgb(0xBF, 0x12, 0x19), DangerDown = Color.FromArgb(0xA5, 0x0F, 0x15); // white text on these stays above 4.5:1
    public static Color InkOn(Color c) { return c.R * 0.299 + c.G * 0.587 + c.B * 0.114 > 140 ? Color.Black : Color.White; } // readable mark on a lit colour

    public static string Bytes(double b)
    {
        var c = System.Globalization.CultureInfo.InvariantCulture;
        if (b >= 1073741824) return (b / 1073741824).ToString("0.00", c) + " GB";
        if (b >= 1048576) return (b / 1048576).ToString("0", c) + " MB";
        return Math.Ceiling(b / 1024).ToString("0", c) + " KB";
    }

    static readonly HashSet<string> Installed = new HashSet<string>(new System.Drawing.Text.InstalledFontCollection().Families.Select(f => f.Name));
    static string Pick(string want, string fallback) { return Installed.Contains(want) ? want : fallback; }
    public static Font Text(float px) { return new Font(Pick("Segoe UI Variable Text", "Segoe UI"), px, FontStyle.Regular, GraphicsUnit.Pixel); }
    public static Font Mono(float px) { return new Font(Pick("Cascadia Mono", "Consolas"), px, FontStyle.Regular, GraphicsUnit.Pixel); }
    public static readonly Font Label = Mono(13), Small = Mono(12), Button = Mono(14), Amount = Mono(14),
        Body = Text(13), Body14 = Text(14), Title = Text(15);

    [DllImport("user32.dll")] static extern bool SystemParametersInfo(int action, int param, ref bool value, int winIni);
    // Windows "Animation effects" setting (SPI_GETCLIENTAREAANIMATION). Off = everything snaps.
    public static bool Animate { get { bool on = true; try { SystemParametersInfo(0x1042, 0, ref on, 0); } catch { } return on; } }

    public static GraphicsPath Round(RectangleF r, float radius)
    {
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure(); return p;
    }
    public static void Fill(Graphics g, Color c, RectangleF r, float radius) { using (var b = new SolidBrush(c)) using (var p = Round(r, radius)) g.FillPath(b, p); }
    public static void Stroke(Graphics g, Color c, float w, RectangleF r, float radius) { using (var pen = new Pen(c, w)) using (var p = Round(r, radius)) g.DrawPath(pen, p); }

    public static Color Fade(Color c, bool enabled) { return enabled ? c : Mix(Ground, c, 0.4); } // solid: Windows text drawing ignores transparency
    public static Color Mix(Color a, Color b, double t)
    {
        t = Math.Max(0, Math.Min(1, t));
        return Color.FromArgb((int)(a.A + (b.A - a.A) * t), (int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
    }
    // Exponential ease-out: fast start, long gentle landing.
    public static double Out(double t) { return t <= 0 ? 0 : t >= 1 ? 1 : 1 - Math.Pow(2, -10 * t); }
    public static double Soft(double t) { return t <= 0 ? 0 : t >= 1 ? 1 : 1 - Math.Pow(1 - t, 3); } // gentler ease, for fades

    public static void Smooth(Graphics g)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias; g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
    }
    // Windows text costs ~150 us a call, too slow to redo every frame, so each piece is drawn once onto black and kept
    // as a bitmap; a frame only copies them. Light text keeps its exact ClearType pixels on black, with alpha from how
    // much glyph covers each pixel, so it also sits right on the dark hover fills.
    struct TextKey : IEquatable<TextKey>
    {
        public string S; public Font F; public int W, H, C, Flags;
        public bool Equals(TextKey o) { return W == o.W && H == o.H && C == o.C && Flags == o.Flags && ReferenceEquals(F, o.F) && S == o.S; }
        public override bool Equals(object o) { return o is TextKey && Equals((TextKey)o); }
        public override int GetHashCode() { return (((S.GetHashCode() * 31 + W) * 31 + H) * 31 + C) * 31 + Flags ^ F.GetHashCode(); }
    }
    static Dictionary<TextKey, Bitmap> hot = new Dictionary<TextKey, Bitmap>(), cold = new Dictionary<TextKey, Bitmap>();
    static readonly Dictionary<TextKey, int> widths = new Dictionary<TextKey, int>();

    public static void Write(Graphics g, string s, Font f, Rectangle r, Color c, TextFormatFlags flags)
    {
        if (string.IsNullOrEmpty(s) || r.Width <= 0 || r.Height <= 0) return;
        var k = new TextKey { S = s, F = f, W = r.Width, H = r.Height, C = c.ToArgb(), Flags = (int)flags };
        Bitmap b;
        if (!hot.TryGetValue(k, out b))
        {
            if (cold.TryGetValue(k, out b)) cold.Remove(k); else b = Render(k, c);
            if (hot.Count >= 400) { foreach (var x in cold.Values) x.Dispose(); cold = hot; hot = new Dictionary<TextKey, Bitmap>(); } // two generations: recent text survives
            hot[k] = b;
        }
        var m = g.Transform; float ox = m.OffsetX, oy = m.OffsetY; m.Dispose();
        g.DrawImage(b, (float)Math.Round(r.X + ox) - ox, (float)Math.Round(r.Y + oy) - oy); // on whole pixels, so text stays sharp while it slides
    }
    // One reusable Windows surface for new text, the same kind the window draws on, so the pixels match it exactly.
    // A bitmap and canvas per string cost more than the text itself.
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc, int[] info, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool GdiFlush();
    static IntPtr scratchDC, scratchDib, scratchBits; static int scratchW, scratchH; static Graphics scratchG;
    static void Scratch(int w, int h)
    {
        if (w <= scratchW && h <= scratchH) return;
        scratchW = Math.Max(w, Math.Max(scratchW, 640)); scratchH = Math.Max(h, Math.Max(scratchH, 64));
        if (scratchG != null) scratchG.Dispose();
        if (scratchDC == IntPtr.Zero) scratchDC = CreateCompatibleDC(IntPtr.Zero);
        var dib = CreateDIBSection(scratchDC, new[] { 40, scratchW, -scratchH, 1 | 32 << 16, 0, 0, 0, 0, 0, 0 }, 0, out scratchBits, IntPtr.Zero, 0); // 32-bit, top-down
        SelectObject(scratchDC, dib);
        if (scratchDib != IntPtr.Zero) DeleteObject(scratchDib);
        scratchDib = dib;
        scratchG = Graphics.FromHdc(scratchDC); scratchG.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit; // ClearType, as on screen
    }
    static Bitmap Render(TextKey k, Color c)
    {
        int cmax = Math.Max(c.R, Math.Max(c.G, c.B)); bool light = cmax > 0; // black text has no light to measure: drawn white, then tinted
        var px = new int[k.W * k.H];
        Scratch(k.W, k.H);
        var area = new Rectangle(0, 0, k.W, k.H);
        scratchG.FillRectangle(Brushes.Black, area);
        TextRenderer.DrawText(scratchG, k.S, k.F, area, light ? c : Color.White, (TextFormatFlags)k.Flags | TextFormatFlags.NoPadding);
        GdiFlush();
        for (int y = 0; y < k.H; y++) Marshal.Copy(new IntPtr(scratchBits.ToInt64() + (long)y * scratchW * 4), px, y * k.W, k.W);
        for (int i = 0; i < px.Length; i++)
        {
            int r = px[i] >> 16 & 255, gr = px[i] >> 8 & 255, bl = px[i] & 255, top = Math.Max(r, Math.Max(gr, bl));
            if (top == 0) px[i] = 0;
            else if (light) px[i] = Math.Min(255, top * 255 / cmax) << 24 | r << 16 | gr << 8 | bl;
            else px[i] = top << 24 | c.R * r / 255 << 16 | c.G * gr / 255 << 8 | c.B * bl / 255;
        }
        var bmp = new Bitmap(k.W, k.H, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        var o = bmp.LockBits(new Rectangle(0, 0, k.W, k.H), System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        Marshal.Copy(px, 0, o.Scan0, px.Length); bmp.UnlockBits(o);
        return bmp;
    }
    // Straight to Windows, for text on a bright fill (buttons), where ClearType needs the real background.
    public static void WriteLive(Graphics g, string s, Font f, Rectangle r, Color c, TextFormatFlags flags) { TextRenderer.DrawText(g, s, f, r, c, flags | TextFormatFlags.NoPadding | TextFormatFlags.PreserveGraphicsClipping | TextFormatFlags.PreserveGraphicsTranslateTransform); }
    public static int Measure(string s, Font f)
    {
        var k = new TextKey { S = s ?? "", F = f }; int w;
        if (widths.TryGetValue(k, out w)) return w;
        if (widths.Count > 4000) widths.Clear();
        return widths[k] = TextRenderer.MeasureText(k.S, f, Size.Empty, TextFormatFlags.NoPadding).Width;
    }
}

// Hand-authored 5x7 dot font for the readout panels.
static class DotFont
{
    static readonly Dictionary<char, string> G = new Dictionary<char, string> {
        {'0',"01110100011001110101110011000101110"}, {'1',"00100011000010000100001000010001110"}, {'2',"01110100010000100010001000100011111"},
        {'3',"11111000100010000010000011000101110"}, {'4',"00010001100101010010111110001000010"}, {'5',"11111100001111000001000011000101110"},
        {'6',"00110010001000011110100011000101110"}, {'7',"11111000010001000100010000100001000"}, {'8',"01110100011000101110100011000101110"},
        {'9',"01110100011000101111000010001001100"}, {'A',"01110100011000110001111111000110001"}, {'B',"11110100011000111110100011000111110"},
        {'C',"01110100011000010000100001000101110"}, {'D',"11100100101000110001100011001011100"}, {'E',"11111100001000011110100001000011111"},
        {'F',"11111100001000011110100001000010000"}, {'G',"01110100011000010111100011000101111"}, {'H',"10001100011000111111100011000110001"},
        {'I',"01110001000010000100001000010001110"}, {'J',"00111000100001000010000101001001100"}, {'K',"10001100101010011000101001001010001"},
        {'L',"10000100001000010000100001000011111"}, {'M',"10001110111010110101100011000110001"}, {'N',"10001100011100110101100111000110001"},
        {'O',"01110100011000110001100011000101110"}, {'P',"11110100011000111110100001000010000"}, {'Q',"01110100011000110001101011001001101"},
        {'R',"11110100011000111110101001001010001"}, {'S',"01111100001000001110000010000111110"}, {'T',"11111001000010000100001000010000100"},
        {'U',"10001100011000110001100011000101110"}, {'V',"10001100011000110001100010101000100"}, {'W',"10001100011000110101101011010101010"},
        {'X',"10001100010101000100010101000110001"}, {'Y',"10001100011000101010001000010000100"}, {'Z',"11111000010001000100010001000011111"},
        {'.',"00000000000000000000000000110001100"}, {':',"00000011000110000000011000110000000"}, {'-',"00000000000000011111000000000000000"},
        {'%',"11000110010001000100010001001100011"}, {'~',"00000000000100010101000100000000000"}, {' ',"00000000000000000000000000000000000"},
        {'\u00B0',"01100100101001001100000000000000000"},
    };
    public static bool Has(char c) { return G.ContainsKey(c); }
    public static string Clean(string s) { return new string((s ?? "").ToUpperInvariant().Where(Has).ToArray()); }
    // Lit dots only (headings); Dots adds the unlit field for readouts.
    public static void Draw(Graphics g, string s, float x, float y, int pitch, Color c)
    {
        s = Clean(s); var dot = DotSprite.Get(pitch, c);
        for (int col = 0, n = Columns(s); col < n; col++)
            for (int r = 0; r < 7; r++)
                if (Lit(s, col, r)) g.DrawImageUnscaled(dot, (int)x + col * pitch, (int)y + r * pitch);
    }
    public static int Columns(string s) { return string.IsNullOrEmpty(s) ? 0 : s.Length * 6 - 1; }
    public static bool LitChar(char ch, int x, int row) { string g; return x >= 0 && x < 5 && G.TryGetValue(ch, out g) && g[row * 5 + x] == '1'; }
    public static bool Lit(string s, int col, int row)
    {
        int i = col / 6, x = col % 6;
        if (col < 0 || i >= s.Length || x == 5) return false;
        string g; if (!G.TryGetValue(s[i], out g)) return false;
        return g[row * 5 + x] == '1';
    }
}

// Pre-drawn dots: one small bitmap per pitch and colour, so a frame is a few hundred bitmap copies, not ellipses.
static class DotSprite
{
    static readonly Dictionary<long, Bitmap> cache = new Dictionary<long, Bitmap>();
    public static Bitmap Get(int pitch, Color c)
    {
        long key = ((long)pitch << 32) | (uint)c.ToArgb();
        Bitmap b; if (cache.TryGetValue(key, out b)) return b;
        if (cache.Count > 3000) cache.Clear(); // drop-all cache; colours are quantised so it rarely fills
        b = new Bitmap(pitch, pitch, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(b)) using (var br = new SolidBrush(c))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias; g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            float d = pitch >= 6 ? pitch - 2 : pitch - 1; g.FillEllipse(br, 0, 0, d, d);
        }
        return cache[key] = b;
    }
    // Dot between unlit and the colour; 24 steps keep the cache small.
    public static Bitmap Level(int pitch, Color c, double i) { return Get(pitch, Theme.Mix(Theme.Unlit, c, Math.Round(Math.Max(0, Math.Min(1, i)) * 24) / 24)); }
}

// A field of always-visible unlit dots. Shows text (lit by a wipe with a glowing front), or a progress bar.
class Dots
{
    public readonly int Pitch, Cols; public int X, Y;
    string text = "", old = "", tail = ""; Color color = Theme.Ink, oldColor = Theme.Ink;
    double changed = -1e9, dur = 1, bar, last;
    double frac = double.NaN; // NaN = text, 0..1 = progress, -1 = working, length unknown
    Bitmap field;
    public double PowerAt = double.NaN, PowerMs = 260; // when the unlit field switches on, sweeping from the left (NaN = already on)
    public Dots(int pitch, int cols) { Pitch = pitch; Cols = cols; }
    public void Finish() { changed = -1e9; PowerAt = double.NaN; } // end any wipe or power-on at once
    public int Width { get { return Cols * Pitch; } }
    public int Height { get { return 7 * Pitch; } }
    public int MaxChars { get { return (Cols + 1) / 6; } } // 5 dots per letter + 1 gap
    public string Value { get { return text; } }
    public bool Busy { get { return !double.IsNaN(frac); } }

    // Light new text from the left; the old text fades ahead of the front. start lets a caller delay it.
    public bool Show(string value, Color c, double start, double ms)
    {
        value = DotFont.Clean(value);
        if (!Busy && value == text && c == color) return false;
        old = Busy ? "" : text; oldColor = color; text = value; color = c; frac = double.NaN; changed = start; dur = Math.Max(1, ms);
        return true;
    }
    // Change text at once (live readouts such as time left).
    public void Set(string value, Color c) { text = DotFont.Clean(value); color = c; old = ""; frac = double.NaN; changed = -1e9; }
    public void Progress(double f, string right, Color c)
    {
        if (!Busy) { bar = 0; old = ""; }
        frac = f; tail = DotFont.Clean(right); color = c;
    }

    public void Paint(Graphics g, double now, AppForm app, double glint)
    {
        if (field == null)
        {
            field = new Bitmap(Width, Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (var fg = Graphics.FromImage(field)) { var d = DotSprite.Get(Pitch, Theme.Unlit); for (int c = 0; c < Cols; c++) for (int r = 0; r < 7; r++) fg.DrawImageUnscaled(d, c * Pitch, r * Pitch); }
        }
        double p = app.Motion && !double.IsNaN(PowerAt) ? (now - PowerAt) / PowerMs : 1;
        if (p <= 0) { app.More(); return; } // not switched on yet
        if (p < 1) { app.More(); Ignite(g, p); } else g.DrawImageUnscaled(field, X, Y);
        double dt = Math.Max(0, Math.Min(50, now - last)); last = now;
        if (Busy) PaintBar(g, now, app, dt); else PaintText(g, now, app, glint);
    }

    // Power-on: every dot switches on at its own moment with a brief glow, so the panel crackles to life instead of sweeping.
    void Ignite(Graphics g, double p)
    {
        for (int c = 0; c < Cols; c++)
            for (int r = 0; r < 7; r++)
            {
                double q = (p - 0.62 * Noise(c, r) - 0.18 * c / Cols) / 0.2; // this dot's own 0..1
                if (q <= 0) continue;
                Color col = q >= 1 ? Theme.Unlit : Theme.Mix(Theme.Unlit, Theme.Muted, Math.Round((1 - q) * 8) / 8 * 0.75);
                g.DrawImageUnscaled(DotSprite.Get(Pitch, col), X + c * Pitch, Y + r * Pitch);
            }
    }
    public static double Noise(int a, int b) { uint h = (uint)(a * 374761393 + b * 668265263); h = (h ^ (h >> 13)) * 1274126177u; h ^= h >> 16; return (h & 0xFFFF) / 65536.0; }

    void Dot(Graphics g, int c, int r, Color col, double i) { if (i > 0.02 && c >= 0 && c < Cols) g.DrawImageUnscaled(DotSprite.Level(Pitch, col, i), X + c * Pitch, Y + r * Pitch); }

    // New text decodes: each letter flickers through random glyphs, then they lock in left to right, each with a white flash.
    void PaintText(Graphics g, double now, AppForm app, double glint)
    {
        double el = now - changed;
        if (!app.Motion || el >= dur) { DrawText(g, text, color, glint); return; }
        app.More();
        if (el < 0) { DrawText(g, old, oldColor, double.NaN); return; } // a delayed start: keep the old text until then
        double pre = Math.Min(240, dur * 0.35), span = Math.Max(0, dur - pre - 180), n = Math.Max(1, text.Length - 1);
        double fade = 1 - el / Math.Max(1, pre * 0.6);
        if (fade > 0) for (int k = 0; k < old.Length; k++) Char(g, old[k], k, oldColor, fade);
        for (int k = 0; k < text.Length; k++)
        {
            char ch = text[k]; if (ch == ' ') continue; // spaces stay dark, so the words keep their shape while scrambling
            double lockAt = pre + span * k / n;
            if (el < lockAt * 0.35) continue;
            if (el < lockAt) Char(g, Scramble(k, now), k, color, 0.5);
            else { double f = (el - lockAt) / 180; Char(g, ch, k, f < 1 ? Theme.Mix(Color.White, color, Math.Round(Theme.Soft(f) * 16) / 16) : color, 1); }
        }
    }
    const string Pool = "ABCDEFGHJKLMNPRSTUVWXYZ0123456789%";
    static char Scramble(int k, double now) { return Pool[(int)(Noise(k, (int)(now / 55)) * Pool.Length)]; } // a new glyph every 55 ms
    void Char(Graphics g, char ch, int k, Color c, double i) { for (int x = 0; x < 5; x++) for (int r = 0; r < 7; r++) if (DotFont.LitChar(ch, x, r)) Dot(g, k * 6 + x, r, c, i); }
    void DrawText(Graphics g, string s, Color c, double glint)
    {
        for (int col = 0, n = DotFont.Columns(s); col < n; col++)
            for (int r = 0; r < 7; r++)
                if (DotFont.Lit(s, col, r))
                {
                    Color cc = c;
                    if (!double.IsNaN(glint)) { double gd = Math.Abs(col + r * 0.7 - glint); if (gd < 4) cc = Theme.Mix(cc, Color.White, (1 - gd / 4) * 0.85); }
                    Dot(g, col, r, cc, 1);
                }
    }

    // Length unknown (a scan): a beam sweeps the whole panel with a fading trail, passing behind the numbers
    // and flashing them white, then comes round again.
    void PaintScan(Graphics g, double now, AppForm app, int tc)
    {
        const double Period = 1700, Trail = 4;
        double head = app.Motion ? now % Period / Period * (Cols + 22) - 3 : -99;
        for (int c = 0; c < Cols; c++)
        {
            int tx = c - (Cols - tc);
            for (int r = 0; r < 7; r++)
            {
                double d = head - (c + r * 0.7), i = d < 0 ? Math.Max(0, 1 + d / 1.2) : Math.Exp(-d / Trail); // slanted like the home glint
                if (tc > 0 && tx >= 0 && DotFont.Lit(tail, tx, r)) Dot(g, c, r, Theme.Mix(color, Color.White, Math.Round(i * 0.9 * 12) / 12), 1);
                else if (i > 0.03) Dot(g, c, r, Color.White, (0.55 + 0.3 * Math.Exp(-Math.Max(0, d) / 0.8)) * i * (0.75 + 0.25 * Noise(c, r))); // brightest at the front
            }
        }
    }

    void PaintBar(Graphics g, double now, AppForm app, double dt)
    {
        app.More();
        int tc = DotFont.Columns(tail), barCols = Cols - (tc > 0 ? tc + 4 : 0);
        if (frac < 0) { PaintScan(g, now, app, tc); return; }
        bar = app.Motion ? bar + (frac - bar) * (1 - Math.Exp(-dt / 140)) : frac;
        for (int c = 0; c < barCols; c++)
        {
            double edge = bar * barCols, i = c < edge - 1 ? 0.62 : c < edge ? 1 : 0;
            if (i <= 0) continue;
            Color col = i >= 1 ? Color.White : color;
            for (int r = 1; r < 6; r++) Dot(g, c, r, col, i);
        }
        for (int c = 0; c < tc; c++) for (int r = 0; r < 7; r++) if (DotFont.Lit(tail, c, r)) Dot(g, Cols - tc + c, r, color, 1);
    }
}

// Something on screen you can click. Views register these while they paint; the window does hover, press, Tab and Enter.
class Hot { public string Id; public RectangleF R; public Action Click; public bool Enabled; public Scroller List, Drag; public double ListTop, ListBottom; }

abstract class View
{
    public AppForm App; public View Parent; // Back / Esc goes to Parent
    public abstract void Paint(Graphics g, double now);
    public virtual void Enter(bool fresh) { }
    public virtual bool Wheel(Point p, int delta) { return false; }
}

// Smooth scrolling for a list: the wheel sets a target and the list glides to it. Dot column as scrollbar.
class Scroller
{
    public Rectangle R; public double Pos, Target; public int Content; double grab;
    public double Max { get { return Math.Max(0, Content - R.Height); } }
    public bool Scrolls { get { return Content > R.Height; } }
    public int Inner { get { return R.Width - (Scrolls ? 20 : 0); } } // row width, leaving room for the scrollbar
    double Clamp(double v) { return Math.Max(0, Math.Min(Max, v)); }
    public void By(double d) { Target = Clamp(Target + d); }
    public void Reset() { Pos = Target = 0; }
    public void Reveal(double top, double bottom) { if (top < Target) Target = top; else if (bottom > Target + R.Height) Target = bottom - R.Height; Target = Clamp(Target); }
    public void Step(AppForm app)
    {
        Target = Clamp(Target);
        if (!app.Motion || Math.Abs(Target - Pos) < 0.5) Pos = Target; else { Pos += (Target - Pos) * (1 - Math.Exp(-app.Dt / 70)); app.More(); }
    }
    public int ScreenY(int contentY) { return R.Y + contentY - (int)Math.Round(Pos); }
    public bool Visible(int contentY, int h) { int y = ScreenY(contentY); return y + h > R.Y && y < R.Bottom; }
    double ThumbH { get { return Math.Max(36, R.Height * (double)R.Height / Math.Max(1, Content)); } }
    double ThumbY { get { return (R.Height - ThumbH) * (Max > 0 ? Pos / Max : 0); } }
    public void DragStart(int y) { double t = y - R.Y - ThumbY; grab = t >= 0 && t <= ThumbH ? t : ThumbH / 2; DragTo(y); }
    public void DragTo(int y) { Pos = Target = Clamp((y - R.Y - grab) / Math.Max(1, R.Height - ThumbH) * Max); }
    public void PaintBar(Graphics g, AppForm app, string id)
    {
        if (!Scrolls) return;
        var hot = app.Add(id, new RectangleF(R.Right - 16, R.Y, 16, R.Height), null, true); hot.Drag = this;
        double h = app.Tween(id, app.IsHover(id) || app.Dragging == this, 90), top = ThumbY, len = ThumbH;
        for (int y = 0; y + 4 <= R.Height; y += 6)
        {
            bool on = y + 4 > top && y < top + len;
            g.DrawImageUnscaled(DotSprite.Get(6, on ? Theme.Mix(Theme.Muted, Theme.Ink, h) : Theme.Unlit), R.Right - 7, R.Y + y);
        }
    }
}

class AppForm : Form
{
    public const int W = 600, H = 740, Strip = 48, Pad = 32;
    public readonly List<Option> Opts = Tasks.All();
    public HomeView Home; public CleanView Clean; public SettingsView SettingsPage; public StartupView StartupPage;
    public readonly TextBox Field = new TextBox();
    public View Current; public ConfirmView Confirm;
    public bool Motion = Theme.Animate;
    View from; Bitmap fromShot; bool forward; double transStart = double.NaN; const double TransMs = 420; // NaN: starts at the first slide frame
    readonly List<Hot> hots = new List<Hot>(); string hover, down, focus; bool keys;
    public Scroller Dragging;
    readonly Dictionary<string, double> tween = new Dictionary<string, double>();
    readonly Stopwatch clock = Stopwatch.StartNew();
    double until, lastPaint, frameDt, flushAt = double.NaN, paintAt = double.NaN; bool more; volatile bool running; int queued;
    readonly AutoResetEvent wake = new AutoResetEvent(false);
    readonly System.Windows.Forms.Timer tick = new System.Windows.Forms.Timer { Interval = 1000 };

    [DllImport("dwmapi.dll")] static extern int DwmFlush();
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] static extern int SetWindowTheme(IntPtr hwnd, string app, string idList);

    public double Now { get { return clock.Elapsed.TotalMilliseconds; } }
    public double Dt { get { return frameDt; } } // ms since the last frame

    public AppForm()
    {
        Settings.Load(Opts); Motion = Theme.Animate && Settings.Animations;
        System.Threading.ThreadPool.QueueUserWorkItem(_ => HpFan.Present = HpFan.Read() >= 0 ? 1 : 0);
        Text = "Nitro"; StartPosition = FormStartPosition.CenterScreen; ClientSize = new Size(W, H);
        FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false; BackColor = Theme.Ground; ForeColor = Theme.Ink; KeyPreview = true;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.Opaque, true);
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        Field.BorderStyle = BorderStyle.None; Field.BackColor = Theme.Field; Field.ForeColor = Theme.Ink; Field.Font = Theme.Mono(14);
        Field.Visible = false; Field.AccessibleName = "Also close these apps on Optimize";
        Controls.Add(Field);
        Home = new HomeView { App = this }; Clean = new CleanView(this) { Parent = Home }; SettingsPage = new SettingsView(this) { Parent = Home };
        StartupPage = new StartupView(this) { Parent = Home };
        Current = Home;
        tick.Tick += (s, e) => Home.Tick(Now);
        Sensors.Ready = () => Post(Home.TempRead);
    }

    // ---------- Window: no Windows title bar; the whole window is ours, Windows still draws the rounded corners and shadow ----------
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try
        {
            int on = 1, round = 2, border = 0x002E2E2E, black = 0;
            DwmSetWindowAttribute(Handle, 20, ref on, 4); DwmSetWindowAttribute(Handle, 33, ref round, 4);
            DwmSetWindowAttribute(Handle, 34, ref border, 4); DwmSetWindowAttribute(Handle, 35, ref black, 4);
            SetWindowTheme(Field.Handle, "DarkMode_Explorer", null);
        }
        catch { }
        SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0004 | 0x0020); // recalculate the frame: client = whole window
        Size = new Size(W, H);
        new Thread(FrameLoop) { IsBackground = true }.Start();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0083 && m.WParam != IntPtr.Zero) { m.Result = IntPtr.Zero; return; } // WM_NCCALCSIZE: no frame
        base.WndProc(ref m);
        if (m.Msg == 0x0084 && m.Result == (IntPtr)1) // WM_NCHITTEST: the top strip drags the window, except over buttons
        {
            long lp = m.LParam.ToInt64();
            var p = PointToClient(new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF)));
            if (p.Y < Strip && HotAt(p) == null) m.Result = (IntPtr)2;
        }
    }

    protected override void OnShown(EventArgs e) { base.OnShown(e); Home.Boot(Now); tick.Start(); Kick(); }

    // ---------- Frames: one per screen refresh while anything moves, none when still ----------
    void FrameLoop()
    {
        Action frame = Frame;
        while (!IsDisposed)
        {
            wake.WaitOne();
            while (running && !IsDisposed)
            {
                if (DwmFlush() != 0) Thread.Sleep(15);
                Interlocked.Exchange(ref flushAt, Now); // the screen just refreshed: frames are timed from here, evenly spaced
                if (Interlocked.Exchange(ref queued, 1) == 0) { try { BeginInvoke(frame); } catch { return; } }
            }
        }
    }
    void Frame()
    {
        queued = 0; more = false;
        if (WindowState == FormWindowState.Minimized) { running = false; return; }
        paintAt = Thread.VolatileRead(ref flushAt); Invalidate(); Update(); paintAt = double.NaN;
        SyncField();
        if (Dragging == null) { var p = PointToClient(Cursor.Position); if (ClientRectangle.Contains(p)) Hover(p); } // a list scrolling under a still pointer moves the hover with it
        if (!more && Now >= until) running = false;
    }
    public void More() { more = true; }
    public void Kick() { Kick(0); }
    public void Kick(double ms) { until = Math.Max(until, Now + ms); if (!running && IsHandleCreated) { running = true; wake.Set(); } }
    public void Post(Action a) { try { if (!IsDisposed && IsHandleCreated) BeginInvoke(a); } catch { } }

    // ---------- Hit regions, hover and press ----------
    public Hot Add(string id, RectangleF r, Action click, bool enabled) { var h = new Hot { Id = id, R = r, Click = click, Enabled = enabled }; hots.Add(h); return h; }
    Hot HotAt(Point p) { for (int i = hots.Count - 1; i >= 0; i--) if (hots[i].R.Contains(p)) return hots[i]; return null; }
    public bool IsHover(string id) { return hover == id; }
    public bool IsDown(string id) { return down == id && hover == id; }
    // Eases towards 1 while on, 0 while off (hover glows, presses). tau = ms to get ~63% of the way.
    public double Tween(string id, bool on, double tau)
    {
        double v, target = on ? 1 : 0; tween.TryGetValue(id, out v);
        if (!Motion) v = target; else { v += (target - v) * (1 - Math.Exp(-frameDt / tau)); if (Math.Abs(target - v) < 0.01) v = target; else More(); }
        tween[id] = v; return v;
    }
    public void Focus(string id) { focus = id; }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (Dragging != null) { Dragging.DragTo(e.Y); Kick(); return; }
        Hover(e.Location);
    }
    void Hover(Point p)
    {
        var h = HotAt(p); string id = h != null && h.Enabled ? h.Id : null;
        if (id != hover) { hover = id; Cursor = id != null ? Cursors.Hand : Cursors.Default; Kick(); }
    }
    protected override void OnMouseLeave(EventArgs e) { if (Dragging == null) { hover = null; Kick(); } base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        if (Home.SkipIntro()) { Kick(); return; } // a click during the opening only skips it
        keys = false; var h = HotAt(e.Location);
        if (h == null || !h.Enabled) return;
        if (ActiveControl == Field) ActiveControl = null;
        if (h.Drag != null) { Dragging = h.Drag; Dragging.DragStart(e.Y); }
        down = h.Id; focus = h.Id; Kick();
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        Dragging = null; var h = HotAt(e.Location); string was = down; down = null; Kick();
        if (was != null && h != null && h.Id == was && h.Enabled && h.Click != null) h.Click();
    }
    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (Confirm == null && from == null && Current.Wheel(e.Location, e.Delta)) { Kick(); OnMouseMove(e); }
    }

    // Tab / Shift+Tab move between controls, Enter or Space presses, Esc goes back, arrows scroll lists.
    protected override bool ProcessCmdKey(ref Message msg, Keys k)
    {
        if ((k & Keys.Alt) == 0 && Home.SkipIntro()) { Kick(); return true; } // Alt+F4 still closes
        if (ActiveControl == Field && (k & Keys.KeyCode) != Keys.Tab && k != Keys.Escape) return base.ProcessCmdKey(ref msg, k);
        var live = hots.Where(x => x.Enabled && x.Click != null).ToList();
        int i = live.FindIndex(x => x.Id == focus);
        switch (k)
        {
            case Keys.Tab: case Keys.Tab | Keys.Shift:
                if (ActiveControl == Field) ActiveControl = null;
                keys = true;
                if (live.Count > 0) { i = k == Keys.Tab ? (i + 1) % live.Count : (i <= 0 ? live.Count - 1 : i - 1); var h = live[i]; focus = h.Id; if (h.List != null) h.List.Reveal(h.ListTop, h.ListBottom); }
                Kick(); return true;
            case Keys.Enter: case Keys.Space:
                if (i >= 0) { keys = true; live[i].Click(); Kick(); return true; }
                break;
            case Keys.Escape:
                if (Confirm != null) Confirm.Cancel(); else Back();
                return true;
            case Keys.Down: case Keys.Up: case Keys.PageDown: case Keys.PageUp:
                int d = k == Keys.Down ? -60 : k == Keys.Up ? 60 : k == Keys.PageDown ? -300 : 300;
                if (Confirm == null && Current.Wheel(new Point(W / 2, H / 2), d * 2)) Kick();
                return true;
        }
        return base.ProcessCmdKey(ref msg, k);
    }

    // ---------- Views: push slides the new view in from the right, back slides it away ----------
    public void Go(View v, bool fresh) { Switch(v, true, fresh); }
    public void Back() { if (Current.Parent != null && from == null) Switch(Current.Parent, false, false); }
    void Switch(View v, bool fwd, bool fresh)
    {
        if (from != null) EndTransition();
        if (IsHandleCreated && Motion)
        {
            fromShot = new Bitmap(W, H - Strip, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(fromShot)) { g.Clear(Theme.Ground); Theme.Smooth(g); g.TranslateTransform(0, -Strip); Current.Paint(g, Now); }
            from = Current; forward = fwd; transStart = double.NaN;
        }
        if (ActiveControl == Field) ActiveControl = null;
        Current = v; focus = null; hover = null; Confirm = null;
        v.Enter(fresh); SyncField(); Kick(); Invalidate();
    }
    void EndTransition() { from = null; if (fromShot != null) { fromShot.Dispose(); fromShot = null; } }
    public void Ask(ConfirmView c) { Confirm = c; c.Opened = Now; focus = "confirm.cancel"; keys = false; if (ActiveControl == Field) ActiveControl = null; Kick(); }

    // The apps field is a real text box; it is shown only on a still Settings page and painted as text otherwise.
    void SyncField()
    {
        bool show = Current == SettingsPage && from == null && Confirm == null;
        if (Field.Visible != show) Field.Visible = show;
    }

    // ---------- Painting ----------
    protected override void OnPaint(PaintEventArgs e) { double now = Now; Draw(e.Graphics, Math.Max(lastPaint, paintAt <= now ? paintAt : now)); }
    public void Draw(Graphics g, double now)
    {
        double gap = now - lastPaint; lastPaint = now;
        frameDt = gap > 50 ? 1000 / 60.0 : Math.Max(0, Math.Min(34, gap)); // after a still spell, one frame, not a lurch
        g.Clear(Theme.Ground); Theme.Smooth(g);
        hots.Clear();
        if (from != null && (double.IsNaN(transStart) || now - transStart < TransMs))
        {
            double e = double.IsNaN(transStart) ? 0 : Theme.Soft((now - transStart) / TransMs); More();
            int oldX = (int)Math.Round(forward ? -0.28 * W * e : W * e), newX = (int)Math.Round(forward ? W * (1 - e) : -0.28 * W * (1 - e));
            if (forward) { DrawShot(g, oldX, e); DrawLive(g, now, newX, 0); }
            else { DrawLive(g, now, newX, 1 - e); DrawShot(g, oldX, 0); }
            hots.Clear(); // nothing clickable mid-slide
            if (double.IsNaN(transStart)) transStart = Now; // the clock starts once the first frame is drawn, so a slow first paint can't skip the start
        }
        else
        {
            if (from != null) EndTransition();
            Current.Paint(g, now);
        }
        PaintChrome(g, now);
        if (Current == Home) { double ci = Home.Intro(now, 0, 320); if (ci < 1) using (var b = new SolidBrush(Color.FromArgb((int)(255 * (1 - Theme.Soft(ci))), 0, 0, 0))) g.FillRectangle(b, 0, 0, W, Strip); } // the top bar fades up first
        if (Confirm != null) { hots.Clear(); Confirm.Paint(g, now); }
        var f = keys ? hots.FirstOrDefault(x => x.Id == focus && x.Enabled) : null;
        if (f != null) Theme.Stroke(g, Theme.Ink, 1.5f, RectangleF.Inflate(f.R, 2, 2), 8);
    }
    void DrawShot(Graphics g, int x, double dark)
    {
        g.DrawImageUnscaled(fromShot, x, Strip);
        if (dark > 0) using (var b = new SolidBrush(Color.FromArgb((int)(170 * dark), 0, 0, 0))) g.FillRectangle(b, x, Strip, W, H - Strip);
        if (!forward) using (var p = new Pen(Theme.Outline)) g.DrawLine(p, x, Strip, x, H);
    }
    void DrawLive(Graphics g, double now, int x, double dark)
    {
        var s = g.Save();
        g.SetClip(new Rectangle(0, Strip, W, H - Strip)); g.TranslateTransform(x, 0);
        using (var b = new SolidBrush(Theme.Ground)) g.FillRectangle(b, 0, Strip, W, H - Strip);
        Current.Paint(g, now);
        g.Restore(s);
        if (dark > 0) using (var b = new SolidBrush(Color.FromArgb((int)(170 * dark), 0, 0, 0))) g.FillRectangle(b, x, Strip, W, H - Strip);
        if (forward) using (var p = new Pen(Theme.Outline)) g.DrawLine(p, x, Strip, x, H);
    }

    // Top strip: name or Back on the left; minimise and close as LED dots on the right.
    void PaintChrome(Graphics g, double now)
    {
        using (var b = new SolidBrush(Theme.Ground)) g.FillRectangle(b, 0, 0, W, Strip);
        if (Current.Parent == null) Theme.Write(g, "NITRO", Theme.Label, new Rectangle(Pad, 18, 200, 16), Theme.Muted, TextFormatFlags.Left);
        else
        {
            var r = new RectangleF(Pad - 8, 10, 82, 30);
            double h = Tween("back", IsHover("back"), 70);
            Color c = Theme.Mix(Theme.Muted, Theme.Ink, h);
            var dot = DotSprite.Get(3, c); // chevron of dots
            for (int i = 0; i < 3; i++) { g.DrawImageUnscaled(dot, Pad + 4 - i * 3, 22 - i * 3); g.DrawImageUnscaled(dot, Pad + 4 - i * 3, 22 + i * 3); }
            Theme.Write(g, "BACK", Theme.Label, new Rectangle(Pad + 14, 18, 60, 16), c, TextFormatFlags.Left);
            Add("back", r, Back, Confirm == null);
        }
        if (Current == Home) Home.PaintSettingsLink(g, now);
        WindowDot(g, "min", new Rectangle(W - 84, 8, 36, 32), false, () => WindowState = FormWindowState.Minimized);
        WindowDot(g, "close", new Rectangle(W - 46, 8, 36, 32), true, Close);
    }
    void WindowDot(Graphics g, string id, Rectangle r, bool close, Action click)
    {
        double h = Tween(id, IsHover(id), 60);
        Color c = Theme.Mix(Theme.Muted, close ? Theme.Signal : Color.White, h);
        if (IsDown(id)) c = Theme.Mix(c, Theme.Ground, 0.35);
        var dot = DotSprite.Get(4, c); int cx = r.X + r.Width / 2 - 9, cy = r.Y + r.Height / 2 - 9;
        for (int i = 0; i < 5; i++)
        {
            if (close) { g.DrawImageUnscaled(dot, cx + i * 4, cy + i * 4); if (i != 2) g.DrawImageUnscaled(dot, cx + (4 - i) * 4, cy + i * 4); }
            else g.DrawImageUnscaled(dot, cx + i * 4, cy + 8);
        }
        Add(id, r, click, true);
    }

    // ---------- Shared controls ----------
    public void Link(Graphics g, string id, string text, int x, int y, bool right, bool enabled, Action click)
    {
        text = text.ToUpperInvariant(); int w = Theme.Measure(text, Theme.Label);
        var r = new Rectangle(right ? x - w : x, y, w, 16);
        double h = Tween(id, IsHover(id), 70);
        Theme.Write(g, text, Theme.Label, r, Theme.Fade(Theme.Mix(Theme.Muted, Theme.Ink, h), enabled), TextFormatFlags.Left);
        Add(id, RectangleF.Inflate(r, 6, 6), click, enabled);
    }
    // style 0 white, 1 red (deletes), 2 outline (cancel)
    public void Button(Graphics g, string id, string text, Rectangle r, int style, bool enabled, Action click)
    {
        double h = Tween(id, IsHover(id), 70), d = Tween(id + ".down", IsDown(id), 40);
        RectangleF rr = RectangleF.Inflate(r, (float)(-d * 1.5), (float)(-d * 1.5));
        Color fill = style == 1 ? Theme.Mix(Theme.Mix(Theme.Danger, Theme.DangerHover, h), Theme.DangerDown, d)
                   : style == 2 ? Theme.Mix(Theme.Ground, Theme.Tile, h) : Theme.Mix(Theme.Mix(Theme.Ink, Color.White, h), Theme.Muted, d);
        if (!enabled) fill = style == 2 ? Theme.Ground : Theme.Hair;
        Theme.Fill(g, fill, rr, rr.Height / 2);
        if (style == 2) Theme.Stroke(g, Theme.Fade(Theme.Mix(Theme.Edge, Theme.Ink, h), enabled), 1, RectangleF.Inflate(rr, -0.5f, -0.5f), rr.Height / 2);
        Color ink = !enabled ? Theme.Muted : style == 1 ? Color.White : style == 2 ? Theme.Ink : Theme.Ground;
        Theme.WriteLive(g, text.ToUpperInvariant(), Theme.Button, Rectangle.Round(rr), ink, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        Add(id, r, click, enabled);
    }
    // Round tick, like a lit or unlit dot.
    public static void Check(Graphics g, RectangleF box, bool on, double hover, bool enabled)
    {
        if (on && enabled)
        {
            Theme.Fill(g, Theme.Ink, box, box.Width / 2);
            using (var p = new Pen(Theme.Ground, 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                g.DrawLines(p, new[] { new PointF(box.X + 4, box.Y + 9.5f), new PointF(box.X + 7.5f, box.Y + 13), new PointF(box.X + 14, box.Y + 5.5f) });
        }
        else Theme.Stroke(g, !enabled ? Theme.Outline : Theme.Mix(Theme.Muted, Theme.Ink, hover), 1.5f, box, box.Width / 2);
    }

    protected override void Dispose(bool disposing) { if (disposing) { tick.Dispose(); running = false; wake.Set(); } base.Dispose(disposing); }
}

// A task running in the background; the LEDs read its progress every frame.
class Job { public string Key, Row; public volatile string Step = ""; public double Frac, Started, Estimate; }

// Live readings that come from WMI: the hottest thermal zone (ACPI, readable without admin) in whole degrees C, and the
// CPU's actual clock in MHz (base clock x current performance, as Task Manager shows it). -1 when the PC doesn't report one.
static class Sensors
{
    public static volatile int C = -1, MHz = -1; static int busy;
    public static Action Ready; // called on the worker thread after each read
    public static void Refresh() // WMI takes 0.1-2 s (the first read is the slow one), so it runs on a worker thread
    {
        if (Interlocked.Exchange(ref busy, 1) == 1) return;
        ThreadPool.QueueUserWorkItem(_ => { try { C = Read(); MHz = ReadMHz(); var r = Ready; if (r != null) r(); } finally { busy = 0; } });
    }
    public static int ReadMHz()
    {
        try
        {
            using (var s = new ManagementObjectSearcher(@"root\cimv2", "SELECT PercentProcessorPerformance, ProcessorFrequency FROM Win32_PerfFormattedData_Counters_ProcessorInformation WHERE Name='_Total'"))
                foreach (ManagementObject o in s.Get()) using (o) return (int)(Convert.ToDouble(o["ProcessorFrequency"]) * Convert.ToDouble(o["PercentProcessorPerformance"]) / 100);
        }
        catch { }
        return -1;
    }
    public static int Read()
    {
        try
        {
            double best = -1;
            using (var s = new ManagementObjectSearcher(@"root\cimv2", "SELECT Temperature FROM Win32_PerfFormattedData_Counters_ThermalZoneInformation"))
                foreach (ManagementObject o in s.Get()) using (o)
                {
                    double c = Convert.ToDouble(o["Temperature"]) - 273.15; // Kelvin
                    if (c > 1 && c < 125) best = Math.Max(best, c);   // zones that report 0 or junk are skipped
                }
            return best < 0 ? -1 : (int)Math.Round(best);
        }
        catch { return -1; }
    }
}

class HomeView : View
{
    public readonly Dots Big = new Dots(8, 67) { X = 32, Y = 84, PowerAt = 1e9 }, Small = new Dots(4, 134) { X = 32, Y = 164, PowerAt = 1e9 }; // dark until Boot
    public string Caption = ""; public Job Running;
    int mode = -1; public int ModeIndex { get { return mode; } } double restAt, glintAt = -1e9, nextGlint;
    const int TrackY = 256, TrackH = 92, RowY = 364, RowH = 80, FootY = 628;
    const double Seg = 536 / 3.0;
    public bool Saved; // Settings changed something: say so on the way back

    // The line under the mode name: one live fact at a time, the next every 4 s; during a job, a short log of each step.
    int fact; double factAt; string procs = "";
    public string Fact(int k, bool fresh)
    {
        var c = System.Globalization.CultureInfo.InvariantCulture;
        switch (k)
        {
            case 0: return RamText();
            case 1: return Sensors.MHz > 0 ? "CPU AT " + (Sensors.MHz / 1000.0).ToString("0.00", c) + " GHZ" : null;
            case 2: try { return Theme.Bytes(new DriveInfo("C").AvailableFreeSpace) + " FREE ON C"; } catch { return null; }
            case 3:
                var p = SystemInformation.PowerStatus; int pct = (int)Math.Round(p.BatteryLifePercent * 100);
                if ((p.BatteryChargeStatus & BatteryChargeStatus.NoSystemBattery) != 0 || pct > 100) return null;
                return ((p.BatteryChargeStatus & BatteryChargeStatus.Charging) != 0 ? "CHARGING " : p.PowerLineStatus == PowerLineStatus.Online ? "PLUGGED IN " : "ON BATTERY ") + pct + "%";
            case 4: ulong m = Native.GetTickCount64() / 60000; return "ON FOR " + (m >= 1440 ? m / 1440 + "D " + m % 1440 / 60 + "H" : m / 60 + "H " + m % 60 + "M");
            default:
                if (fresh) { var all = Process.GetProcesses(); procs = all.Length + " PROCESSES RUNNING"; foreach (var x in all) x.Dispose(); } // counted once per turn, not every second
                return procs;
        }
    }
    static readonly string[] Dangling = { "AND", "OR", "TO", "OF", "FOR", "WITH", "WHAT", "YOU", "IN", "ON" };
    // A short log line for a job step: capitals, no little words, cut at a word so it fits the panel.
    public string Short(string s)
    {
        var words = DotFont.Clean(s).Split(' ').Where(w => w.Length > 0 && w != "THE" && w != "A" && w != "AN" && w != "YOUR").ToList();
        string r = "";
        int n = 0;
        foreach (var w in words) { string t = r.Length == 0 ? w : r + " " + w; if (t.Length > Small.MaxChars) break; r = t; n++; }
        if (n < words.Count) // cut short: don't leave it hanging on "AND" or "TO"
            while (n > 1 && Array.IndexOf(Dangling, words[n - 1]) >= 0) r = r.Substring(0, r.Length - words[--n].Length - 1);
        return r.Length > 0 ? r : words.Count > 0 ? words[0].Substring(0, Math.Min(words[0].Length, Small.MaxChars)) : "";
    }
    // Feedback for something you just did; the facts come back after a few seconds.
    public void Note(string text, Color c, double now) { if (Running != null) return; Small.Show(text, c, now, 520); restAt = now + 5000; factAt = 0; App.Kick(560); }
    public override void Enter(bool fresh)
    {
        if (Saved) { Saved = false; Note("SETTINGS SAVED", Theme.Ink, App.Now + 300); } // after the slide back
        SetMeter(2, val[2], high[2], App.Now); // the temperature unit may have changed
    }

    // Live meters under the jobs: a number, and a row of dots for the level. Red when high.
    static readonly string[] MeterName = { "CPU", "RAM", "TEMP" };
    readonly Dots[] meter = { new Dots(4, 42) { X = 32, Y = FootY + 24, PowerAt = 1e9 }, new Dots(4, 42) { X = 216, Y = FootY + 24, PowerAt = 1e9 }, new Dots(4, 42) { X = 400, Y = FootY + 24, PowerAt = 1e9 } }; // 168 px, as wide as the dot bar
    readonly double[] level = new double[3], countFrom = new double[3]; readonly bool[] high = new bool[3]; readonly int[] val = new int[3]; readonly string[] txt = { "", "", "" };
    double metersAt, kick, introAt = 1e9; int ticks; bool counting; // introAt in the future = everything dark until Boot
    const double IntroMs = 1200;

    static string RamText() { return (Native.AvailableMB() / 1024.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " GB RAM FREE"; }

    // The opening, about 1.2 s: the top bar fades up, the dot panels power on and light, the rest rises into place
    // part by part, and the meters count up to their readings. Any click or key skips to the end.
    public void Boot(double now)
    {
        string active = PowerModes.ActiveLine(); // runs powercfg, so read it before the clock starts
        if (App.Motion) now = App.Now;
        introAt = now; counting = true;
        Big.Set("", Theme.Ink); Small.Set("", Theme.Muted); // start from dark panels, nothing old to fade out
        Big.PowerAt = now; Small.PowerAt = now + 80; Big.PowerMs = Small.PowerMs = 380;
        for (int i = 0; i < 3; i++) { meter[i].PowerAt = now + 640 + 60 * i; meter[i].PowerMs = 380; countFrom[i] = now + 760 + 60 * i; }
        ShowMode(active, now + 200, 900);
        fact = 0; factAt = now + IntroMs + 4000;
        Small.Show(RamText(), Theme.Muted, now + 420, 640);
        Caption = mode >= 0 ? PowerModes.All[mode].Blurb : "Using your own power plan. Pick a mode to switch.";
        nextGlint = now + 5000;
        Sample(now); metersAt = now + IntroMs;
    }
    public double IntroAt { get { return introAt; } }

    // 0..1 progress of one part of the opening; 1 once it's over, skipped, or Windows animations are off.
    public double Intro(double now, double delay, double ms)
    {
        if (!App.Motion) return 1;
        double t = (now - introAt - delay) / ms;
        if (t >= 1) return 1;
        App.More(); return Math.Max(0, t);
    }
    // One part of the screen arriving: it rises into place and comes up out of the black.
    void Arrive(Graphics g, double now, double delay, double ms, float rise, int top, int height, Action paint)
    {
        double t = Intro(now, delay, ms);
        if (t <= 0) return;
        var s = g.Save(); g.TranslateTransform(0, (float)(rise * (1 - Theme.Out(t))));
        paint();
        g.Restore(s);
        if (t < 1) using (var b = new SolidBrush(Color.FromArgb((int)(255 * (1 - Theme.Soft(t))), 0, 0, 0))) g.FillRectangle(b, 0, top, AppForm.W, height + rise);
    }
    public bool SkipIntro()
    {
        double now = App.Now;
        if (!App.Motion || introAt > now || now - introAt >= IntroMs) return false;
        introAt = -1e9; Big.Finish(); Small.Finish(); foreach (var m in meter) m.Finish();
        for (int i = 0; i < 3; i++) countFrom[i] = -1e9;
        return true;
    }

    // Read the meters. Returns how long to animate: -1 nothing changed, 0 one repaint, more when a reading first appears.
    double Sample(double now)
    {
        int cpu = Native.CpuLoad(), ram = Native.MemoryLoad(), t = Sensors.C; kick = -1;
        SetMeter(0, cpu, cpu >= 90, now);
        SetMeter(1, ram, ram >= 90, now + 90);
        SetMeter(2, t, t >= 85, now + 180);
        return kick;
    }
    // A temperature reading just arrived: show it now rather than at the next tick. (During the opening the count-up picks it up.)
    public void TempRead()
    {
        double now = App.Now; if (counting || now < metersAt) return;
        kick = -1; int t = Sensors.C; SetMeter(2, t, t >= 85, now);
        if (kick >= 0 && Running == null && App.Current == this && App.Confirm == null) App.Kick(kick);
    }
    public static string Reading(int i, int v) { return v < 0 ? "--" : i != 2 ? v + "%" : Settings.Fahrenheit ? (int)Math.Round(v * 1.8 + 32) + "\u00B0F" : v + "\u00B0C"; }
    void SetMeter(int i, int v, bool hot, double start)
    {
        string text = Reading(i, v); double lv = v < 0 ? 0 : Math.Min(100, v) / 100.0; Color c = hot ? Theme.Signal : Theme.Ink;
        if (lv == level[i] && hot == high[i] && DotFont.Clean(text) == meter[i].Value) return;
        bool appeared = meter[i].Value == "--" && v >= 0;
        level[i] = lv; high[i] = hot; val[i] = v; txt[i] = text;
        if (appeared) { meter[i].Show(text, c, start, 600); kick = Math.Max(kick, 700); } else { meter[i].Set(text, c); kick = Math.Max(kick, 0); }
    }

    void PaintMeters(Graphics g, double now)
    {
        // A first temperature read can take over a second on a cold start: if it lands during the opening, TEMP counts from then.
        if (counting && val[2] < 0 && Sensors.C >= 0)
        {
            int t = Sensors.C; val[2] = t; txt[2] = Reading(2, t); level[2] = Math.Min(100, t) / 100.0; high[2] = t >= 85;
            countFrom[2] = Math.Max(countFrom[2], now);
        }
        for (int i = 0; i < 3; i++)
        {
            double a = Theme.Soft(Intro(now, 680 + 60 * i, 280)), n = App.Motion ? Theme.Out((now - countFrom[i]) / 380) : 1;
            if (n < 1) App.More();
            if (a <= 0) continue;
            int x = 32 + i * 184; Color c = high[i] ? Theme.Signal : Theme.Ink; double lv = level[i];
            if (counting && val[i] >= 0) { meter[i].Set(n < 1 ? Reading(i, (int)Math.Round(val[i] * n)) : txt[i], c); lv *= n; } // count up from 0
            int lit = (int)Math.Ceiling(lv * 28 - 0.01), shown = (int)Math.Ceiling(28 * a);
            Theme.Write(g, MeterName[i], Theme.Small, new Rectangle(x, FootY, 168, 16), Theme.Mix(Theme.Ground, Theme.Muted, a), TextFormatFlags.Left);
            meter[i].Paint(g, now, App, double.NaN);
            for (int d = 0; d < shown; d++) // filled part dimmed, its leading dot full, like the progress bar
                g.DrawImageUnscaled(d >= lit ? DotSprite.Get(6, Theme.Unlit) : d == lit - 1 ? DotSprite.Get(6, c) : DotSprite.Level(6, c, 0.62), x + d * 6, FootY + 66);
        }
        if (counting && (!App.Motion || now >= Math.Max(countFrom[2], introAt + 840) + 380)) counting = false; // the last meter has landed; a later reading wipes in on its own
    }

    Color Led { get { return mode >= 0 ? PowerModes.All[mode].Led : Theme.Ink; } } // the panels light in the mode's colour; your own plan stays white
    void ShowMode(string active, double start, double ms)
    {
        string guid = PowerModes.ParseGuid(active);
        mode = Array.FindIndex(PowerModes.All, m => m.Guid == guid);
        string name = DotFont.Clean(mode >= 0 ? PowerModes.All[mode].Name : PowerModes.ParseName(active).Split(' ')[0]);
        if (name.Length > Big.MaxChars) name = name.Substring(0, Big.MaxChars);
        Big.Show(name, Led, start, ms);
    }

    // Once a second: read the meters, keep the fact line current (the next fact every 4 s), and now and then a glint runs across the mode name.
    public void Tick(double now)
    {
        if (++ticks % 5 == 1 && App.WindowState != FormWindowState.Minimized) Sensors.Refresh(); // temperature moves slowly; each read costs WMI time
        if (now >= metersAt && !counting)
        {
            double k = Sample(now);
            if (k >= 0 && Running == null && App.Current == this && App.Confirm == null) App.Kick(k); // a job already repaints every frame
        }
        if (Running != null || now < restAt || now < metersAt) return;
        // Decodes and the glint repaint the whole window for a moment, so they run only while you're looking at it.
        bool watched = Form.ActiveForm == App && App.Current == this && App.Confirm == null;
        string s = null;
        if (now >= factAt) { factAt = now + 4000; for (int i = 1; i <= 6 && s == null; i++) { int k = (fact + i) % 6; s = Fact(k, true); if (s != null) fact = k; } }
        bool turn = s != null;
        if (s == null) s = Fact(fact, false) ?? RamText();
        if (turn && watched) { if (Small.Show(s, Theme.Muted, now, 560)) App.Kick(580); }
        else if (Small.Value != DotFont.Clean(s)) { Small.Set(s, Theme.Muted); if (App.Current == this) App.Kick(); } // same fact, new number: change in place
        if (App.Motion && watched && now >= nextGlint) { glintAt = now; nextGlint = now + 12000; App.Kick(1100); }
    }

    public void PaintSettingsLink(Graphics g, double now) { App.Link(g, "settings", "Settings", AppForm.W - 100, 18, true, Running == null, () => App.Go(App.SettingsPage, true)); }

    public override void Paint(Graphics g, double now)
    {
        if (Running != null)
        {
            var j = Running; double f = j.Frac;
            Big.Progress(f, f >= 0 ? (int)Math.Round(f * 100) + "%" : "", Led);
            string step = Short(j.Step); if (step.Length > 0) Small.Show(step, Theme.Ink, now, 380); // each new step decodes in, like a log line
            Caption = j.Step + "  \u00B7  " + Eta(j, now - j.Started);
        }
        double gt = (now - glintAt) / 1000, glint = gt >= 0 && gt < 1 ? -8 + (Big.Cols + 16) * (0.5 - 0.5 * Math.Cos(Math.PI * gt)) : double.NaN;
        if (!double.IsNaN(glint)) App.More();
        Big.Paint(g, now, App, glint); Small.Paint(g, now, App, double.NaN);
        Arrive(g, now, 380, 380, 8, 206, 34, () => Theme.Write(g, Caption, Theme.Body, new Rectangle(32, 214, 536, 18), Theme.Muted, TextFormatFlags.EndEllipsis));
        Arrive(g, now, 440, 420, 14, TrackY - 2, TrackH + 4, () => PaintModes(g, now));
        Arrive(g, now, 520, 420, 16, RowY - 1, RowH + 1, () => Row(g, now, "optimize", "Optimize", "Frees memory, pauses background apps", RowY, StartOptimize));
        Arrive(g, now, 580, 420, 16, RowY + RowH, RowH, () => Row(g, now, "clean", "Clean Storage", "Scan, check the list, delete", RowY + RowH, () => App.Go(App.Clean, true)));
        Arrive(g, now, 640, 420, 16, RowY + 2 * RowH, RowH, () => Row(g, now, "startup", "Startup Apps", "Choose what opens when Windows starts", RowY + 2 * RowH, () => App.Go(App.StartupPage, true)));
        double line = Theme.Out(Intro(now, 700, 420)); // the closing hairline draws itself from the left
        if (line > 0) using (var p = new Pen(Theme.Hair)) g.DrawLine(p, 32, RowY + 3 * RowH, 32 + (float)(536 * line), RowY + 3 * RowH);
        PaintMeters(g, now);
    }

    // Three modes as dot pictograms on the bare panel, split by hairlines. The chosen one is lit (red for Performance);
    // the others sit faint and brighten on hover. Switching lights the new one dot by dot; it pulses while the switch runs.
    static readonly string[][] Glyph = {
        new[] { ".........", ".........", "11111111.", "1.111..11", "1.111..11", "1.111..11", "11111111.", ".........", "........." }, // battery
        new[] { "...11111.", "..1111...", ".1111....", ".111.....", ".111.....", ".111.....", ".1111....", "..1111...", "...11111." }, // moon
        new[] { ".....11..", "....11...", "...11....", "..11.....", ".1111111.", ".....11..", "....11...", "...11....", "..11....." } }; // bolt
    void PaintModes(Graphics g, double now)
    {
        bool enabled = Running == null;
        using (var p = new Pen(Theme.Hair)) for (int i = 1; i < 3; i++) { float x = (float)(32 + i * Seg); g.DrawLine(p, x, TrackY + 18, x, TrackY + TrackH - 18); }
        for (int i = 0; i < 3; i++)
        {
            string id = "mode" + i; var seg = new RectangleF((float)(32 + i * Seg), TrackY, (float)Seg, TrackH);
            bool switching = Running != null && Running.Key == "mode." + PowerModes.All[i].Name.ToLowerInvariant();
            double h = App.Tween(id, App.IsHover(id) && enabled && i != mode, 90), on = App.Tween(id + ".on", i == mode, 160);
            Color lit = PowerModes.All[i].Led;
            double pulse = switching ? 0.6 + 0.4 * Math.Sin(now / 220) : 1; if (switching) App.More();
            int x0 = (int)(32 + i * Seg + Seg / 2 - 22), y0 = TrackY + 8; // 9 x 9 dots at pitch 5
            for (int r = 0; r < 9; r++)
                for (int c = 0; c < 9; c++)
                {
                    if (Glyph[i][r][c] != '1') continue; // no grid behind: the shape alone reads at this size
                    double q = Math.Max(0, Math.Min(1, on * 1.6 - 0.6 * Dots.Noise(c + 9 * i, r))); // each dot lights at its own moment
                    double v = (0.36 + 0.3 * h) * (1 - q) + q * pulse;
                    Color dc = Theme.Mix(Theme.Ink, lit, Math.Round(q * 8) / 8); // grey until chosen, then the mode's colour
                    g.DrawImageUnscaled(DotSprite.Level(5, enabled || switching ? dc : Theme.Fade(dc, false), v), x0 + c * 5, y0 + r * 5);
                }
            Color label = Theme.Mix(Theme.Muted, Theme.Ink, Math.Max(on, h));
            Theme.Write(g, PowerModes.All[i].Name.ToUpperInvariant(), Theme.Label, new Rectangle((int)seg.X, TrackY + 64, (int)Seg, 16), Theme.Fade(label, enabled || switching), TextFormatFlags.HorizontalCenter);
            int k = i; App.Add(id, seg, () => SetMode(k), enabled);
        }
    }

    // A job row: dot-matrix name, one line of explanation, a white go disc that turns into a pulsing red light while it works.
    void Row(Graphics g, double now, string id, string title, string sub, int y, Action click)
    {
        bool busy = Running != null && Running.Row == id, enabled = Running == null;
        double h = App.Tween(id, App.IsHover(id) && enabled, 90), d = App.Tween(id + ".down", App.IsDown(id), 40);
        if (h > 0) using (var b = new SolidBrush(Theme.RowHover)) g.FillRectangle(b, 32, y + 1, (float)(536 * h), RowH - 1); // hover sweeps in from the left
        using (var p = new Pen(Theme.Hair)) g.DrawLine(p, 32, y, 568, y);
        int top = (RowH - 56) / 2; // 28 px dot title, 8 px gap, 18 px line, centred in the row
        DotFont.Draw(g, title, 32, y + top, 4, Theme.Fade(Theme.Ink, enabled || busy));
        Theme.Write(g, sub, Theme.Body, new Rectangle(32, y + top + 36, 440, 18), Theme.Fade(Theme.Muted, enabled || busy), TextFormatFlags.EndEllipsis);
        float r = (float)(22 * (1 + 0.05 * h - 0.07 * d)), cx = 546, cy = y + RowH / 2f;
        Color fill = busy ? Theme.Mix(Theme.Mix(Led, Color.Black, 0.23), Led, 0.5 + 0.5 * Math.Sin(now / 260)) : !enabled ? Theme.Fade(Theme.Ink, false) : Theme.Mix(Theme.Ink, Color.White, h);
        if (busy) App.More();
        using (var b = new SolidBrush(fill)) g.FillEllipse(b, cx - r, cy - r, 2 * r, 2 * r);
        using (var p = new Pen(busy ? Theme.InkOn(Led) : Theme.Ground, 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
        {
            float ax = cx + (float)(2 * h);
            g.DrawLine(p, ax - 7, cy, ax + 7, cy);
            g.DrawLines(p, new[] { new PointF(ax + 2, cy - 5), new PointF(ax + 7, cy), new PointF(ax + 2, cy + 5) });
        }
        App.Add(id, new RectangleF(32, y, 536, RowH), click, enabled);
    }

    static string Clock(double ms) { int s = (int)(ms / 1000); return s / 60 + ":" + (s % 60).ToString("00"); }
    // Time left: last run's length at first, then more and more the live rate.
    static string Eta(Job j, double el)
    {
        if (j.Frac < 0) return Clock(el) + " so far";
        double live = j.Frac > 0.05 ? el / j.Frac : 0, total = j.Estimate > 0 ? j.Estimate * (1 - j.Frac) + live * j.Frac : live;
        if (total <= 0) return Clock(el) + " so far";
        double left = Math.Max(0, total - el);
        return left < 1500 ? "almost done" : left < 60000 ? "about " + Math.Ceiling(left / 1000) + " s left" : "about " + Math.Ceiling(left / 60000) + " min left";
    }

    // ---------- Jobs ----------
    void Start(Job job, string caption, string title, Action<Job, List<string>, List<string>> work, Func<List<string>, List<string>, string[]> done)
    {
        job.Started = App.Now; job.Estimate = Settings.Seconds(job.Key, 0) * 1000; job.Step = caption;
        Running = job; Caption = caption; App.Kick();
        new Thread(() =>
        {
            var log = new List<string>(); var errors = new List<string>();
            try { work(job, log, errors); } catch (Exception e) { errors.Add(e.Message); }
            Settings.Log(title, log, errors);
            double secs = (App.Now - job.Started) / 1000;
            string[] r = done(log, errors); string active = PowerModes.ActiveLine();
            App.Post(() =>
            {
                if (errors.Count == 0) Settings.Remember(job.Key, secs);
                Running = null; double now = App.Now;
                ShowMode(active, now, 700);
                Small.Show(r[0], errors.Count > 0 ? Theme.Signal : Theme.Ink, now + 160, 600);
                Caption = r[1]; restAt = now + 9000; App.Kick();
            });
        }) { IsBackground = true }.Start();
    }

    static void Steps(Job job, List<Option> steps, List<string> log, List<string> errors)
    {
        for (int i = 0; i < steps.Count; i++)
        {
            job.Step = Doing(steps[i].Label); job.Frac = (double)i / steps.Count;
            try { steps[i].Run(log); } catch (Exception e) { errors.Add(steps[i].Label + ": " + e.Message); }
        }
        job.Frac = 1;
    }
    static string Doing(string label)
    {
        if (label.StartsWith("Pause until restart: ")) return "Pausing " + label.Substring(21);
        if (label.StartsWith("Close app: ")) return "Closing " + label.Substring(11);
        if (label.StartsWith("Memory: ")) return char.ToUpper(label[8]) + label.Substring(9);
        return label;
    }
    static string Failed(List<string> e) { return e.Count + (e.Count == 1 ? " step" : " steps") + " failed. Details in %APPDATA%\\Nitro\\log.txt."; }
    static string Summary(List<string> log, long ramBefore)
    {
        long freed = Math.Max(0, (long)Native.AvailableMB() - ramBefore) * 1048576;
        int paused = log.Count(x => x.StartsWith("Paused")), closed = log.Count(x => x.StartsWith("Closed"));
        return (ramBefore > 0 ? Theme.Bytes(freed) + " freed, " : "") + paused + " background " + (paused == 1 ? "service" : "services") + " paused, " + closed + (closed == 1 ? " app" : " apps") + " closed.";
    }

    List<Option> OptimizeSteps()
    {
        var todo = App.Opts.Where(o => o.On && !o.IsStorage).ToList();
        foreach (var name in Settings.ExtraApps.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).Reverse())
        { string n = name; todo.Insert(0, new Option("x", "Close app: " + n, true, l => Tasks.CloseApp(n, l))); }
        return todo;
    }

    void StartOptimize()
    {
        long before = 0;
        Start(new Job { Key = "optimize", Row = "optimize" }, "Freeing memory and pausing background apps", "Optimize",
            (job, log, errors) => { before = (long)Native.AvailableMB(); Steps(job, OptimizeSteps(), log, errors); },
            (log, errors) =>
            {
                long freed = Math.Max(0, (long)Native.AvailableMB() - before) * 1048576;
                return new[] { Theme.Bytes(freed) + " FREED", errors.Count > 0 ? Failed(errors) : Summary(log, 0) };
            });
    }

    // A mode is a power plan, a fan profile where the laptop has one, and work: pause background (Silent, Battery) or the full Optimize (Performance).
    void SetMode(int i)
    {
        var m = PowerModes.All[i]; mode = i; long before = 0;
        var steps = new List<Option> {
            new Option("x", "Power plan: " + m.Name, true, l => PowerModes.Apply(m, l)),
            new Option("x", "Setting the fan profile", true, l => { int fan = HpFan.For(m); if (fan >= 0) HpFan.Set(fan, l); }) };
        if (m.Work == PowerModes.Work.Pause) steps.AddRange(App.Opts.Where(o => o.On && o.Key.StartsWith("svc.")));
        if (m.Work == PowerModes.Work.Optimize) steps.AddRange(OptimizeSteps());
        Start(new Job { Key = "mode." + m.Name.ToLowerInvariant(), Row = "" }, "Switching to " + m.Name, "Power mode: " + m.Name,
            (job, log, errors) => { before = (long)Native.AvailableMB(); Steps(job, steps, log, errors); },
            (log, errors) => new[] { m.Name.ToUpperInvariant() + " ON", errors.Count > 0 ? Failed(errors) : "Done. " + Summary(log, m.Work == PowerModes.Work.Optimize ? before : 0) });
    }

    // Called by Clean Storage after the review (and the confirmation, for optional places).
    public void StartClean(List<Target> picked, bool optionalOk)
    {
        long before = 0;
        Start(new Job { Key = "clean", Row = "clean" }, "Deleting what you picked", "Clean Storage",
            (job, log, errors) =>
            {
                before = new DriveInfo("C").AvailableFreeSpace;
                Tasks.DeletePicked(picked, log, errors, optionalOk, (done, total, label) =>
                {
                    var t = picked.FirstOrDefault(x => x.Label == label);
                    job.Frac = t != null && t.Act != null && t.Measure == null ? -1 : total > 0 ? (double)done / total : 1; // Windows' own cleanup has no progress
                    if (label.Length > 0) job.Step = "Deleting: " + label;
                });
            },
            (log, errors) =>
            {
                long freed = Math.Max(picked.Sum(t => t.Freed), new DriveInfo("C").AvailableFreeSpace - before);
                int deleted = picked.Sum(t => t.Deleted), kept = picked.Sum(t => t.Kept);
                return new[] { Theme.Bytes(freed) + " CLEANED", errors.Count > 0 ? Failed(errors)
                    : deleted.ToString("N0") + (deleted == 1 ? " file" : " files") + " deleted" + (kept > 0 ? ", " + kept.ToString("N0") + " in use or changed kept" : "") + "." };
            });
    }

    // For the /render picture of a running job.
    public void Pretend(Job j, double now) { j.Started = now - j.Started; Running = j; }
}

// Clean Storage: scan, list every place biggest first, untick what to keep, then Delete.
// Optional places (they may hold your own files) stay hidden until asked, are never ticked for you, and need a confirmation.
class CleanView : View
{
    readonly List<Target> all; readonly FilesView files;
    readonly Dots total = new Dots(6, 89) { X = 32, Y = 108 };
    readonly Scroller list = new Scroller { R = new Rectangle(32, 196, 536, AppForm.H - 88 - 196) };
    volatile bool scanning; volatile string scanLabel = ""; int scanId; bool showOptional, revealOptional;
    static readonly object Gate = new object();
    const int RowH = 60, HeadH = 44;

    public CleanView(AppForm app) { App = app; all = app.Opts.Where(o => o.IsStorage).SelectMany(o => o.Targets).ToList(); files = new FilesView { App = app, Parent = this }; }

    public override void Enter(bool fresh)
    {
        if (!fresh) return;
        showOptional = false;
        foreach (var t in all) t.Picked = t.Owner.On && !t.Optional; // Settings decides what starts ticked; optional never
        Scan();
    }

    void Scan()
    {
        if (scanning) return;
        scanning = true; list.Reset(); int id = ++scanId;
        foreach (var t in all) t.Bytes = t.Count = 0; // a rescan counts up from zero too
        total.Progress(-1, Theme.Bytes(0), Theme.Ink);
        new Thread(() =>
        {
            lock (Gate)
                foreach (var t in all)
                {
                    scanLabel = t.Label;
                    try { Tasks.Find(t); } catch (Exception ex) { t.Error = ex.Message; }
                }
            App.Post(() => { if (id != scanId) return; scanning = false; Totals(App.Now, 700); });
        }) { IsBackground = true }.Start();
        App.Kick();
    }
    public void ScanNow() { foreach (var t in all) t.Picked = t.Owner.On && !t.Optional; foreach (var t in all) { try { Tasks.Find(t); } catch (Exception ex) { t.Error = ex.Message; } } scanning = false; Totals(0, 1); } // for /render

    List<Target> Shown(bool optional)
    {
        return all.Where(t => t.Optional == optional && (optional || t.Worth))
            .OrderBy(t => t.Act != null && t.Measure == null ? 1 : 0).ThenByDescending(t => t.Bytes).ToList(); // biggest first, Windows' own cleanup last
    }
    public List<Target> Picked { get { return Shown(false).Concat(showOptional ? Shown(true) : new List<Target>()).Where(t => t.Picked && t.Error == null && t.Worth).ToList(); } }

    void Totals(double now, double ms)
    {
        var p = Picked; long bytes = p.Sum(t => t.Bytes);
        bool any = all.Any(t => !t.Optional && t.Worth && t.Error == null);
        total.Show(!any && p.Count == 0 ? "ALL CLEAN" : Theme.Bytes(bytes), p.Count == 0 ? Theme.Muted : p.Any(t => t.Optional) ? Theme.Signal : Theme.Ink, now, ms);
        App.Kick();
    }

    string CaptionText()
    {
        if (scanning) return "Looking at: " + scanLabel;
        var p = Picked; long n = p.Sum(t => t.Count);
        if (!all.Any(t => t.Worth && t.Error == null)) return "Nothing to clean right now.";
        if (p.Count == 0) return "Nothing ticked.";
        return n.ToString("N0") + (n == 1 ? " file" : " files") + " from " + p.Count + (p.Count == 1 ? " place" : " places") + (p.Any(t => t.Act != null && t.Measure == null) ? ", plus old update versions" : "") + ".";
    }

    public void SetOptional(bool show) { showOptional = show; revealOptional = show; if (!show) foreach (var t in all.Where(x => x.Optional)) t.Picked = false; Totals(App.Now, 380); }

    public override void Paint(Graphics g, double now)
    {
        DotFont.Draw(g, "CLEAN STORAGE", 32, 64, 4, Theme.Ink);
        if (scanning) total.Progress(-1, Theme.Bytes(Picked.Sum(t => t.Bytes)), Theme.Ink); // how long a scan takes is unknown, so the readout counts what's found, like Delete below
        total.Paint(g, now, App, double.NaN);
        Theme.Write(g, CaptionText(), Theme.Small, new Rectangle(32, 164, 390, 16), Theme.Muted, TextFormatFlags.EndEllipsis);
        App.Link(g, "optional", showOptional ? "Hide optional" : "Show optional", 568, 164, true, !scanning, () => SetOptional(!showOptional));
        if (!scanning) PaintList(g, now);
        using (var p = new Pen(Theme.Hair)) g.DrawLine(p, 32, AppForm.H - 80, 568, AppForm.H - 80);
        App.Link(g, "rescan", "Scan again", 32, AppForm.H - 50, false, !scanning, Scan);
        var picked = Picked; long bytes = picked.Sum(t => t.Bytes);
        App.Button(g, "delete", bytes > 0 ? "Delete " + Theme.Bytes(bytes) : "Delete", new Rectangle(368, AppForm.H - 64, 200, 44), 1, !scanning && picked.Count > 0, Delete);
    }

    void PaintList(Graphics g, double now)
    {
        var rows = Shown(false); var opt = showOptional ? Shown(true) : new List<Target>();
        list.Content = rows.Count * RowH + (opt.Count > 0 ? HeadH + opt.Count * RowH : 0);
        if (revealOptional) { list.Reveal(rows.Count * RowH, list.Content); revealOptional = false; }
        list.Step(App);
        var s = g.Save(); g.SetClip(list.R);
        int y = 0;
        foreach (var t in rows) { PaintRow(g, t, y); y += RowH; }
        if (opt.Count > 0)
        {
            using (var p = new Pen(Theme.Hair)) g.DrawLine(p, list.R.X, list.ScreenY(y), list.R.X + list.Inner, list.ScreenY(y));
            Theme.Write(g, "OPTIONAL: MAY HOLD YOUR OWN FILES", Theme.Small, new Rectangle(list.R.X, list.ScreenY(y) + 20, list.Inner, 16), Theme.Muted, TextFormatFlags.Left);
            y += HeadH;
            foreach (var t in opt) { PaintRow(g, t, y); y += RowH; }
        }
        g.Restore(s);
        if (list.Content == 0) Theme.Write(g, "Nothing here takes space right now.", Theme.Body, new Rectangle(32, 212, 536, 18), Theme.Muted, TextFormatFlags.Left);
        list.PaintBar(g, App, "cleanbar");
    }

    // One place: tick, name, folder, size and file count, and Show files.
    void PaintRow(Graphics g, Target t, int cy)
    {
        if (!list.Visible(cy, RowH)) return;
        int y = list.ScreenY(cy), x = list.R.X, w = list.Inner, link = t.Files.Count > 0 ? 100 : 0, right = 110;
        string id = "row:" + t.Label; bool enabled = t.Error == null, on = t.Picked && enabled, sized = enabled && (t.Dir != null || t.Measure != null);
        double h = App.Tween(id, App.IsHover(id) && enabled, 80);
        if (h > 0) using (var b = new SolidBrush(Theme.Mix(Theme.Ground, Theme.RowHover, h))) g.FillRectangle(b, x, y + 1, w, RowH - 1);
        using (var p = new Pen(Theme.Hair)) g.DrawLine(p, x, y, x + w, y);
        AppForm.Check(g, new RectangleF(x + 4.5f, y + 13.5f, 18, 18), t.Picked, h, enabled);
        int textW = w - 34 - right - link - 8, rx = x + w - link - right;
        Theme.Write(g, t.Label, Theme.Title, new Rectangle(x + 34, y + 11, textW, 22), on ? Theme.Ink : Theme.Muted, TextFormatFlags.EndEllipsis);
        Theme.Write(g, t.Error ?? t.Where, Theme.Small, new Rectangle(x + 34, y + 35, textW, 18), Theme.Muted, t.Dir != null && t.Note == null && enabled ? TextFormatFlags.PathEllipsis : TextFormatFlags.EndEllipsis);
        Theme.Write(g, !enabled ? "Skipped" : sized ? Theme.Bytes(t.Bytes) : "", Theme.Amount, new Rectangle(rx, y + 11, right - 4, 22), on ? Theme.Ink : Theme.Muted, TextFormatFlags.Right);
        Theme.Write(g, sized ? t.Count.ToString("N0") + (t.Dir == null ? (t.Count == 1 ? " item" : " items") : t.Count == 1 ? " file" : " files") : "", Theme.Small, new Rectangle(rx, y + 35, right - 4, 18), Theme.Muted, TextFormatFlags.Right);
        var vis = RectangleF.Intersect(new RectangleF(x, y, w, RowH), list.R);
        var hot = App.Add(id, vis, () => { t.Picked = !t.Picked; Totals(App.Now, 380); }, enabled && !vis.IsEmpty);
        hot.List = list; hot.ListTop = cy; hot.ListBottom = cy + RowH;
        var lr = new Rectangle(x + w - link + 16, y + 22, link - 16, 16);
        var lhit = RectangleF.Intersect(RectangleF.Inflate(lr, 8, 10), list.R);
        if (link > 0 && !lhit.IsEmpty) // clipped at the list edge like the rest of the row, not popping in and out
        {
            string lid = "files:" + t.Label; double lh = App.Tween(lid, App.IsHover(lid), 70);
            Theme.Write(g, "SHOW FILES", Theme.Label, lr, Theme.Mix(Theme.Muted, Theme.Ink, lh), TextFormatFlags.Left);
            var fh = App.Add(lid, lhit, () => { files.Open(t); App.Go(files, true); }, true);
            fh.List = list; fh.ListTop = cy; fh.ListBottom = cy + RowH;
        }
    }

    void Delete()
    {
        var p = Picked; if (scanning || p.Count == 0) return;
        var opt = p.Where(t => t.Optional).ToList();
        if (opt.Count == 0) Run(p, false);
        else App.Ask(new ConfirmView(App, opt, p.Count - opt.Count, () => Run(p, true)));
    }
    void Run(List<Target> p, bool optionalOk) { App.Back(); App.Home.StartClean(p, optionalOk); }

    public override bool Wheel(Point p, int delta) { if (scanning || !list.R.Contains(p)) return false; list.By(-delta / 120.0 * 100); return true; }
    public FilesView Files { get { return files; } }
}

// The one confirmation in the app: optional places hold your own files and go permanently.
class ConfirmView
{
    readonly AppForm app; readonly List<Target> items; readonly int others; readonly Action ok; public double Opened;
    public ConfirmView(AppForm app, List<Target> items, int others, Action ok) { this.app = app; this.items = items; this.others = others; this.ok = ok; }
    public void Cancel() { app.Confirm = null; app.Kick(); }
    public void Paint(Graphics g, double now)
    {
        double t = app.Motion ? Math.Min(1, (now - Opened) / 240) : 1, e = Theme.Out(t);
        if (t < 1) app.More();
        using (var b = new SolidBrush(Color.FromArgb((int)(255 * e), 0, 0, 0))) g.FillRectangle(b, 0, 0, AppForm.W, AppForm.H);
        int y0 = 228 + (int)(14 * (1 - e)); // the message settles into place as the screen darkens
        DotFont.Draw(g, "DELETE FOREVER", 32, y0, 4, Theme.Mix(Theme.Ground, Theme.Signal, e));
        Theme.Write(g, "These skip the Recycle Bin. Once deleted they cannot be recovered.", Theme.Body14, new Rectangle(32, y0 + 44, 536, 20), Theme.Mix(Theme.Ground, Theme.Ink, e), TextFormatFlags.Left);
        int y = y0 + 88;
        foreach (var it in items)
        {
            Theme.Write(g, it.Label, Theme.Title, new Rectangle(32, y, 330, 22), Theme.Mix(Theme.Ground, Theme.Ink, e), TextFormatFlags.EndEllipsis);
            string n = it.Count.ToString("N0") + (it.Dir == null ? " items, " : " files, ") + Theme.Bytes(it.Bytes);
            Theme.Write(g, n, Theme.Amount, new Rectangle(368, y + 1, 200, 22), Theme.Mix(Theme.Ground, Theme.Ink, e), TextFormatFlags.Right);
            y += 32;
        }
        if (others > 0) { Theme.Write(g, "Plus the " + others + (others == 1 ? " other place" : " other places") + " you ticked.", Theme.Body, new Rectangle(32, y + 4, 536, 18), Theme.Mix(Theme.Ground, Theme.Muted, e), TextFormatFlags.Left); y += 28; }
        int by = Math.Max(y + 28, 468); // well above the Delete button, so a double click can't confirm
        app.Button(g, "confirm.cancel", "Cancel", new Rectangle(200, by, 156, 44), 2, true, Cancel);
        app.Button(g, "confirm.delete", "Delete forever", new Rectangle(368, by, 200, 44), 1, true, () => { app.Confirm = null; ok(); });
    }
}

// Every file one place would delete, biggest first. Only rows on screen are painted, so thousands scroll smoothly.
class FilesView : View
{
    Target t; List<FileInfo> sorted = new List<FileInfo>(); string root = "";
    readonly Scroller list = new Scroller { R = new Rectangle(32, 172, 536, AppForm.H - 20 - 172) };
    const int RowH = 26;
    public void Open(Target target)
    {
        t = target; sorted = t.Files.OrderByDescending(f => f.Length).ToList();
        root = t.Dir == null ? "" : Path.GetFullPath(t.Dir).TrimEnd('\\') + "\\"; list.Reset();
    }
    string Folder(FileInfo f)
    {
        string d = (f.DirectoryName ?? "") + "\\";
        return (root.Length > 0 && d.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? d.Substring(root.Length) : d).TrimEnd('\\');
    }
    public override void Paint(Graphics g, double now)
    {
        if (t == null) return;
        DotFont.Draw(g, "FILES", 32, 64, 4, Theme.Ink);
        Theme.Write(g, t.Label, Theme.Title, new Rectangle(32, 100, 536, 22), Theme.Ink, TextFormatFlags.EndEllipsis);
        Theme.Write(g, t.Where, Theme.Small, new Rectangle(32, 126, 536, 16), Theme.Muted, TextFormatFlags.PathEllipsis);
        Theme.Write(g, t.Count.ToString("N0") + (t.Count == 1 ? " file, " : " files, ") + Theme.Bytes(t.Bytes) + ". Biggest first.", Theme.Small, new Rectangle(32, 144, 536, 16), Theme.Muted, TextFormatFlags.Left);
        list.Content = sorted.Count * RowH; list.Step(App);
        var s = g.Save(); g.SetClip(list.R);
        int first = Math.Max(0, (int)(list.Pos / RowH)), last = Math.Min(sorted.Count, (int)((list.Pos + list.R.Height) / RowH) + 2);
        for (int i = first; i < last; i++)
        {
            var f = sorted[i]; int y = list.ScreenY(i * RowH), x = list.R.X, w = list.Inner;
            Theme.Write(g, Theme.Bytes(f.Length), Theme.Small, new Rectangle(x, y + 5, 70, 16), Theme.Ink, TextFormatFlags.Right);
            Theme.Write(g, f.LastWriteTime.ToString("yyyy-MM-dd"), Theme.Small, new Rectangle(x + 86, y + 5, 84, 16), Theme.Muted, TextFormatFlags.Left);
            int nx = x + 184, room = w - 184, nameW = Math.Min(room, Theme.Measure(f.Name, Theme.Body) + 2);
            Theme.Write(g, f.Name, Theme.Body, new Rectangle(nx, y + 4, nameW, 18), Theme.Ink, TextFormatFlags.EndEllipsis); // name first, never hidden by a long path
            string folder = Folder(f);
            if (folder.Length > 0 && nameW < room - 48) Theme.Write(g, "in " + folder, Theme.Small, new Rectangle(nx + nameW + 10, y + 5, room - nameW - 10, 16), Theme.Muted, TextFormatFlags.PathEllipsis);
        }
        g.Restore(s);
        list.PaintBar(g, App, "filesbar");
    }
    public override bool Wheel(Point p, int delta) { list.By(-delta / 120.0 * 104); return true; }
}

// Settings: general options first. What Optimize and Clean Storage do is already set up, so it waits folded under Advanced.
// Every change saves at once; there is no Save button.
class SettingsView : View
{
    readonly List<object> items = new List<object>(); // Advanced: group name (string) or Option
    readonly Scroller list = new Scroller { R = new Rectangle(32, 132, 536, AppForm.H - 120 - 132) };
    readonly Rectangle box = new Rectangle(32, AppForm.H - 84, 536, 36);
    string error; bool advanced, reveal, cleared; int reset; long logSize = -1; // reset: 1 asked once, 2 done
    const int RowH = 36, HeadH = 40;

    static string Group(Option o) { return o.Key.StartsWith("mem.") ? "Memory" : o.IsStorage ? "Clean Storage starts with these ticked" : "Background apps"; }
    public static string Plain(string label)
    {
        foreach (var p in new[] { "Memory: ", "Storage: " }) if (label.StartsWith(p)) label = label.Substring(p.Length);
        if (label.StartsWith("Pause until restart: ")) label = "Pause " + label.Substring(21) + " until restart";
        if (label.StartsWith("Close app: ")) label = "Close " + label.Substring(11);
        return char.ToUpper(label[0]) + label.Substring(1);
    }

    public SettingsView(AppForm app)
    {
        App = app;
        foreach (var grp in app.Opts.Where(o => !o.Optional).GroupBy(Group)) { items.Add(grp.Key); items.AddRange(grp.Cast<object>()); }
        var f = app.Field;
        f.Text = Settings.ExtraApps; f.SetBounds(box.X + 12, box.Y + (box.Height - f.Height) / 2, box.Width - 24, f.Height);
        f.TextChanged += (s, e) => { Settings.ExtraApps = f.Text.Trim(); Save(); };
        f.GotFocus += (s, e) => app.Kick(); f.LostFocus += (s, e) => app.Kick();
    }
    void Save() { try { Settings.Save(App.Opts); error = null; App.Home.Saved = true; } catch (Exception ex) { error = "Could not save settings: " + ex.Message; } App.Kick(); }
    public override void Enter(bool fresh) { if (fresh) { list.Reset(); advanced = false; } cleared = false; reset = 0; LogSize(); }
    void LogSize() { try { var f = new FileInfo(Settings.LogPath); logSize = f.Exists ? f.Length : -1; } catch { logSize = -1; } }

    public override void Paint(Graphics g, double now)
    {
        DotFont.Draw(g, "SETTINGS", 32, 64, 4, Theme.Ink);
        Theme.Write(g, error ?? "Nitro works as it is. Fine-tune what it does under Advanced.", Theme.Body, new Rectangle(32, 100, 536, 18), error != null ? Theme.Ink : Theme.Muted, TextFormatFlags.EndEllipsis);
        int adv = 26 + (HpFan.Present == 1 ? 3 : 2) * RowH + HeadH + 2 * RowH; // General and Activity log, then the Advanced heading
        list.Content = adv + HeadH + RowH + (advanced ? items.Sum(it => it is string ? HeadH : RowH) : 0) + HeadH + RowH; // Reset comes last
        if (reveal) { list.Reveal(adv, adv + list.R.Height); reveal = false; } // opening Advanced brings it to the top
        list.Step(App);
        var s = g.Save(); g.SetClip(list.R);
        int y = 0;
        Head(g, "General", ref y, 26);
        Row(g, "set.motion", "Animations", Settings.Animations, y, Theme.Animate ? null : "OFF IN WINDOWS",
            () => { Settings.Animations = !Settings.Animations; App.Motion = Theme.Animate && Settings.Animations; Save(); });
        y += RowH;
        Row(g, "set.fahrenheit", "Show temperature in \u00B0F", Settings.Fahrenheit, y, null, () => { Settings.Fahrenheit = !Settings.Fahrenheit; Save(); });
        y += RowH;
        if (HpFan.Present == 1)
        {
            Row(g, "set.coolfan", "Cool fan profile in Silent and Battery", Settings.CoolFan, y, "HP", () =>
            {
                Settings.CoolFan = !Settings.CoolFan; Save();
                int m = App.Home.ModeIndex; if (m >= 0 && PowerModes.All[m].Fan == HpFan.Quiet) HpFan.Apply(PowerModes.All[m]); // in Silent or Battery now: switch the fan now
            });
            y += RowH;
        }
        Head(g, "Activity log", ref y, HeadH);
        Act(g, "log.open", "Open the log", logSize > 0 ? Theme.Bytes(logSize) : "EMPTY", y, OpenLog); y += RowH;
        Act(g, "log.clear", "Clear the log", cleared ? "CLEARED" : null, y, ClearLog); y += RowH;
        Head(g, "Advanced", ref y, HeadH);
        Fold(g, y); y += RowH;
        if (advanced)
            foreach (var it in items)
            {
                var o = it as Option;
                if (o == null) { Head(g, (string)it, ref y, HeadH); continue; }
                Row(g, "opt:" + o.Key, Plain(o.Label), o.On, y, null, () => { o.On = !o.On; Save(); });
                y += RowH;
            }
        Head(g, "Reset", ref y, HeadH);
        Act(g, "reset", "Reset all settings", reset == 1 ? "CLICK AGAIN TO RESET" : reset == 2 ? "DONE" : null, y, ResetAll); y += RowH;
        g.Restore(s);
        list.PaintBar(g, App, "setbar");
        using (var p = new Pen(Theme.Hair)) g.DrawLine(p, 32, AppForm.H - 114, 568, AppForm.H - 114);
        Theme.Write(g, "ALSO CLOSE THESE APPS ON OPTIMIZE, E.G. CHROME, DISCORD", Theme.Small, new Rectangle(32, AppForm.H - 104, 536, 16), Theme.Muted, TextFormatFlags.Left);
        Theme.Fill(g, Theme.Field, box, 8);
        Theme.Stroke(g, App.Field.Focused ? Theme.Ink : Theme.Edge, 1, new RectangleF(box.X + 0.5f, box.Y + 0.5f, box.Width - 1, box.Height - 1), 8);
        if (!App.Field.Visible) Theme.Write(g, Settings.ExtraApps, App.Field.Font, App.Field.Bounds, Theme.Ink, TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
    }

    void Head(Graphics g, string text, ref int y, int hh)
    {
        if (list.Visible(y, hh)) Theme.Write(g, text.ToUpperInvariant(), Theme.Small, new Rectangle(list.R.X, list.ScreenY(y) + hh - 22, list.Inner, 16), Theme.Muted, TextFormatFlags.Left);
        y += hh;
    }
    double Hover(Graphics g, string id, int x, int sy, int w, int h, int y, Action click) // returns the hover glow, 0..1
    {
        double v = App.Tween(id, App.IsHover(id), 80);
        if (v > 0) Theme.Fill(g, Theme.Mix(Theme.Ground, Theme.RowHover, v), new RectangleF(x, sy + 2, w, h - 4), 6);
        var vis = RectangleF.Intersect(new RectangleF(x, sy, w, h), list.R);
        var hot = App.Add(id, vis, click, !vis.IsEmpty);
        hot.List = list; hot.ListTop = y; hot.ListBottom = y + h;
        return v;
    }
    // A tick row, with a note on the right when there's something to say.
    void Row(Graphics g, string id, string label, bool on, int y, string note, Action click)
    {
        if (!list.Visible(y, RowH)) return;
        int sy = list.ScreenY(y), x = list.R.X, w = list.Inner;
        double h = Hover(g, id, x, sy, w, RowH, y, click);
        AppForm.Check(g, new RectangleF(x + 4.5f, sy + 9, 18, 18), on, h, true);
        Theme.Write(g, label, Theme.Body14, new Rectangle(x + 34, sy, w - 38 - (note != null ? 140 : 0), RowH), on ? Theme.Ink : Theme.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        if (note != null) Theme.Write(g, note, Theme.Label, new Rectangle(x + w - 148, sy, 140, RowH), Theme.Muted, TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
    }
    // A row that does something when clicked, with a short word on the right.
    void Act(Graphics g, string id, string label, string note, int y, Action click)
    {
        if (!list.Visible(y, RowH)) return;
        int sy = list.ScreenY(y), x = list.R.X, w = list.Inner;
        double h = Hover(g, id, x, sy, w, RowH, y, click);
        Theme.Write(g, label, Theme.Body14, new Rectangle(x + 34, sy, w - 38 - 220, RowH), Theme.Ink, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        if (note != null) Theme.Write(g, note, Theme.Label, new Rectangle(x + w - 228, sy, 220, RowH), Theme.Mix(Theme.Muted, Theme.Ink, h), TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
    }
    // Every job writes what it did to log.txt; this opens it in Notepad.
    void OpenLog()
    {
        LogSize(); if (logSize <= 0) { App.Kick(); return; }
        try { Process.Start("notepad.exe", "\"" + Settings.LogPath + "\""); error = null; } catch (Exception e) { error = "Could not open the log: " + e.Message; }
        App.Kick();
    }
    // Deletes log.txt; the next job starts a new one.
    void ClearLog()
    {
        try { if (File.Exists(Settings.LogPath)) File.Delete(Settings.LogPath); cleared = true; error = null; } catch (Exception e) { error = "Could not clear the log: " + e.Message; }
        LogSize(); App.Kick();
    }
    // Two clicks, so a stray one changes nothing.
    void ResetAll()
    {
        if (reset != 1) { reset = 1; App.Kick(); return; }
        Settings.Reset(App.Opts); App.Field.Text = ""; App.Motion = Theme.Animate && Settings.Animations;
        Save(); reset = 2;
    }
    // Opens and closes the Advanced list; a dot chevron points right when closed, down when open.
    void Fold(Graphics g, int y)
    {
        if (!list.Visible(y, RowH)) return;
        int sy = list.ScreenY(y), x = list.R.X, w = list.Inner, cy = sy + RowH / 2;
        double h = Hover(g, "advanced", x, sy, w, RowH, y, () => { advanced = !advanced; reveal = advanced; App.Kick(); });
        Color c = Theme.Mix(Theme.Muted, Theme.Ink, h); var dot = DotSprite.Get(3, c);
        for (int i = 0; i < 3; i++)
            if (advanced) { g.DrawImageUnscaled(dot, x + 7 + i * 3, cy - 3 + i * 3); g.DrawImageUnscaled(dot, x + 19 - i * 3, cy - 3 + i * 3); }
            else { g.DrawImageUnscaled(dot, x + 10 + i * 3, cy - 7 + i * 3); g.DrawImageUnscaled(dot, x + 10 + i * 3, cy + 5 - i * 3); }
        Theme.Write(g, "Additional settings", Theme.Body14, new Rectangle(x + 34, sy, w - 180, RowH), Theme.Ink, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        Theme.Write(g, advanced ? "HIDE" : "SHOW", Theme.Label, new Rectangle(x + w - 148, sy, 140, RowH), c, TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
    }
    public override bool Wheel(Point p, int delta) { if (!list.R.Contains(p)) return false; list.By(-delta / 120.0 * 108); return true; }
}

// Startup apps: what opens when Windows starts. A tick turns one on or off at once; nothing is uninstalled or deleted.
class StartupView : View
{
    List<StartupApp> apps = new List<StartupApp>(); string error;
    readonly Dots total = new Dots(6, 89) { X = 32, Y = 108 };
    readonly Scroller list = new Scroller { R = new Rectangle(32, 196, 536, AppForm.H - 88 - 196) };
    const int RowH = 60;
    public StartupView(AppForm app) { App = app; }

    public override void Enter(bool fresh)
    {
        if (!fresh) return;
        apps = Startup.List(); error = null; list.Reset();
        total.Set("", Theme.Ink); Count(App.Now + 300, 700); // decodes as the slide lands
    }
    void Count(double start, double ms)
    {
        int on = apps.Count(a => a.On), n = apps.Count;
        total.Show(n == 0 ? "NONE" : on + " OF " + n + " ON", on == 0 ? Theme.Muted : Theme.Ink, start, ms);
        App.Kick();
    }
    void Toggle(StartupApp a)
    {
        try { Startup.Set(a, !a.On); error = null; Settings.Log("Startup apps", new List<string> { (a.On ? "Turned on: " : "Turned off: ") + a.Name }, new List<string>()); }
        catch (Exception e) { error = "Could not change " + a.Name + (e is UnauthorizedAccessException || e is System.Security.SecurityException ? ": run Nitro as administrator." : ": " + e.Message); }
        Count(App.Now, 380);
    }

    public override void Paint(Graphics g, double now)
    {
        DotFont.Draw(g, "STARTUP APPS", 32, 64, 4, Theme.Ink);
        total.Paint(g, now, App, double.NaN);
        Theme.Write(g, error ?? "Ticked apps open when Windows starts. Unticking uninstalls nothing.", Theme.Small, new Rectangle(32, 164, 536, 16), error != null ? Theme.Ink : Theme.Muted, TextFormatFlags.EndEllipsis);
        list.Content = apps.Count * RowH; list.Step(App);
        var s = g.Save(); g.SetClip(list.R);
        for (int i = 0; i < apps.Count; i++) PaintRow(g, apps[i], i * RowH);
        g.Restore(s);
        if (apps.Count == 0) Theme.Write(g, "Nothing else starts with Windows.", Theme.Body, new Rectangle(32, 212, 536, 18), Theme.Muted, TextFormatFlags.Left);
        list.PaintBar(g, App, "startbar");
        using (var p = new Pen(Theme.Hair)) g.DrawLine(p, 32, AppForm.H - 80, 568, AppForm.H - 80);
        Theme.Write(g, "Changes apply the next time Windows starts.", Theme.Small, new Rectangle(32, AppForm.H - 50, 536, 16), Theme.Muted, TextFormatFlags.Left);
    }

    // One app: tick, name, maker and who it starts for, ON or OFF.
    void PaintRow(Graphics g, StartupApp a, int cy)
    {
        if (!list.Visible(cy, RowH)) return;
        int y = list.ScreenY(cy), x = list.R.X, w = list.Inner, right = 90, textW = w - 34 - right - 8;
        string id = "app:" + a.Hive + a.Approved + "|" + a.Value;
        double h = App.Tween(id, App.IsHover(id), 80);
        if (h > 0) using (var b = new SolidBrush(Theme.Mix(Theme.Ground, Theme.RowHover, h))) g.FillRectangle(b, x, y + 1, w, RowH - 1);
        using (var p = new Pen(Theme.Hair)) g.DrawLine(p, x, y, x + w, y);
        AppForm.Check(g, new RectangleF(x + 4.5f, y + 13.5f, 18, 18), a.On, h, true);
        Theme.Write(g, a.Name, Theme.Title, new Rectangle(x + 34, y + 11, textW, 22), a.On ? Theme.Ink : Theme.Muted, TextFormatFlags.EndEllipsis);
        Theme.Write(g, a.Detail, Theme.Small, new Rectangle(x + 34, y + 35, textW, 18), Theme.Muted, TextFormatFlags.EndEllipsis);
        Theme.Write(g, a.On ? "ON" : "OFF", Theme.Amount, new Rectangle(x + w - right, y + 11, right - 4, 22), a.On ? Theme.Ink : Theme.Muted, TextFormatFlags.Right);
        var vis = RectangleF.Intersect(new RectangleF(x, y, w, RowH), list.R);
        var hot = App.Add(id, vis, () => Toggle(a), !vis.IsEmpty);
        hot.List = list; hot.ListTop = cy; hot.ListBottom = cy + RowH;
    }

    public override bool Wheel(Point p, int delta) { if (!list.R.Contains(p)) return false; list.By(-delta / 120.0 * 100); return true; }
}

static class Program
{
    // ---------- Tests ----------
    static int SelfTest(List<string> r)
    {
        int fails = 0;
        Action<bool, string> check = (ok, what) => { r.Add((ok ? "PASS  " : "FAIL  ") + what); if (!ok) fails++; };
        string root = Path.Combine(Path.GetTempPath(), "NitroSelfTest"), box = Path.Combine(root, "box"), outside = Path.Combine(root, "outside");
        try
        {
            if (Directory.Exists(root)) { if (Directory.Exists(Path.Combine(box, "link"))) Directory.Delete(Path.Combine(box, "link"), false); Directory.Delete(root, true); }
            Directory.CreateDirectory(Path.Combine(box, "sub")); Directory.CreateDirectory(outside);
            DateTime old = DateTime.Now.AddDays(-3);
            File.WriteAllText(Path.Combine(box, "old.tmp"), "x"); File.SetLastWriteTime(Path.Combine(box, "old.tmp"), old);
            File.WriteAllText(Path.Combine(box, "new.tmp"), "x");
            File.WriteAllText(Path.Combine(box, @"sub\old2.tmp"), "x"); File.SetLastWriteTime(Path.Combine(box, @"sub\old2.tmp"), old);
            Directory.SetLastWriteTime(Path.Combine(box, "sub"), old);
            File.WriteAllText(Path.Combine(outside, "keep.txt"), "x"); File.SetLastWriteTime(Path.Combine(outside, "keep.txt"), old);
            Tasks.Run("cmd.exe", "/c mklink /J \"" + Path.Combine(box, "link") + "\" \"" + outside + "\" >nul");

            var log = new List<string>();
            Tasks.CleanFolder(box, "*", 24, "test", log);
            check(!File.Exists(Path.Combine(box, "old.tmp")), "old file deleted");
            check(File.Exists(Path.Combine(box, "new.tmp")), "file from today kept (could be in use)");
            check(!Directory.Exists(Path.Combine(box, "sub")), "old emptied subfolder removed");
            check(File.Exists(Path.Combine(outside, "keep.txt")), "junction not followed - file outside kept");
            check(Directory.Exists(Path.Combine(box, "link")), "junction itself left alone");
            check(Directory.Exists(box), "cleaned folder itself kept");

            Func<string, string, bool> refused = (dir, pat) => { try { Tasks.CleanFolder(dir, pat, 0, "test", new List<string>()); return false; } catch { return true; } };
            check(refused(Tasks.Downloads, "*"), "Downloads refused: " + Tasks.Downloads);
            check(refused(Tasks.Downloads, "*.log"), "Downloads refused even for one file type");
            check(refused(Path.Combine(Tasks.Downloads, "anything"), "*"), "folder inside Downloads refused");
            check(refused(Path.GetDirectoryName(Tasks.Downloads), "*"), "folder containing Downloads refused");
            check(refused(@"C:\", "*"), "drive root refused");
            check(refused(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "*"), "whole Windows folder refused");
            check(Tasks.IsProtected("explorer") && Tasks.IsProtected("csrss") && Tasks.IsProtected("MsMpEng") && !Tasks.IsProtected("chrome"), "Windows and antivirus processes protected from closing");

            // The optional Downloads place: only exactly Downloads, only when optional, only after confirmation.
            Func<Target, bool> findRefused = t => { try { Tasks.Find(t); return false; } catch { return true; } };
            check(findRefused(new Target { Label = "t", Dir = Path.Combine(Tasks.Downloads, "anything"), Optional = true, AllowDownloads = true }), "optional Downloads place cannot point inside Downloads");
            check(findRefused(new Target { Label = "t", Dir = Tasks.Downloads, AllowDownloads = true }), "Downloads allowed only for an optional place");

            // Review flow: scan lists, Delete removes only what was listed, ticked and unchanged.
            Func<string, string> mk = n => { string p = Path.Combine(box, n); File.WriteAllText(p, "x"); File.SetLastWriteTime(p, old); return p; };
            string a = mk("old3.tmp"), b = mk("old4.tmp");
            var rt = new Target { Label = "test", Dir = box, MinAge = 24 };
            Tasks.Find(rt);
            check(File.Exists(a) && rt.Count == 2 && rt.Files.All(f => f.Name.StartsWith("old")), "scan lists old files and deletes nothing");
            string late = mk("late.tmp");                    // appeared after the scan
            File.SetLastWriteTime(b, old.AddHours(1));       // changed after the scan
            var errs = new List<string>();
            rt.Picked = false; Tasks.DeletePicked(new[] { rt }, log, errs);
            check(File.Exists(a), "unticked place: nothing deleted");
            rt.Picked = true; Tasks.DeletePicked(new[] { rt }, log, errs);
            check(!File.Exists(a) && rt.Deleted == 1, "ticked place: listed file deleted");
            check(File.Exists(late), "file that appeared after the scan kept");
            check(File.Exists(b) && rt.Kept == 1, "file changed after the scan kept");

            string c = mk("own.txt");
            var ot = new Target { Label = "optional test", Dir = box, Pattern = "own.txt", Optional = true, Picked = true };
            Tasks.Find(ot);
            Tasks.DeletePicked(new[] { ot }, log, errs, false, null);
            check(File.Exists(c), "optional place ticked but not confirmed: nothing deleted");
            Tasks.DeletePicked(new[] { ot }, log, errs, true, null);
            check(!File.Exists(c), "optional place after confirmation: deleted");

            Directory.CreateDirectory(Path.Combine(root, "ext"));
            foreach (var n in new[] { "a.log", "b.log1" }) { string p = Path.Combine(root, @"ext\" + n); File.WriteAllText(p, "x"); File.SetLastWriteTime(p, old); }
            var et = new Target { Label = "test", Dir = Path.Combine(root, "ext"), Pattern = "*.log" }; Tasks.Find(et);
            check(et.Count == 1 && et.Files[0].Name == "a.log", "*.log matches only .log files");

            // More than one folder per place (a browser's profiles), each held to the same rules; an open browser is left alone.
            Directory.CreateDirectory(Path.Combine(root, @"p2\Cache"));
            { string p = Path.Combine(root, @"p2\Cache\c.bin"); File.WriteAllText(p, "x"); File.SetLastWriteTime(p, old); }
            var mt = new Target { Label = "test", Dir = Path.Combine(root, "ext"), Also = new[] { Path.Combine(root, @"p2\Cache") } }; Tasks.Find(mt);
            check(mt.Count == 3 && mt.Files.Any(f => f.Name == "c.bin"), "a place with several folders scans them all");
            check(findRefused(new Target { Label = "t", Dir = Path.Combine(root, "ext"), Also = new[] { Tasks.Downloads } }), "an extra folder inside Downloads is refused too");
            var bt = new Target { Label = "t", Dir = Path.Combine(root, "ext"), Busy = () => "open" };
            check(findRefused(bt) && bt.Files.Count == 0, "a busy place (browser open) lists nothing");
            bt.Files.Add(new FileInfo(Path.Combine(root, @"ext\a.log")));
            check(((Func<bool>)(() => { try { Tasks.Delete(bt, log); return false; } catch { return true; } }))() && File.Exists(Path.Combine(root, @"ext\a.log")), "a place that became busy after the scan deletes nothing");

            // Startup apps: the command parser, and Task Manager's on/off bytes, tried on a key of Nitro's own.
            check(Startup.ExePath("\"C:\\Program Files (x86)\\Steam\\steam.exe\" -silent") == @"C:\Program Files (x86)\Steam\steam.exe"
                && Startup.ExePath(@"C:\Program Files (x86)\Internet Download Manager\IDMan.exe /onboot") == @"C:\Program Files (x86)\Internet Download Manager\IDMan.exe"
                && Startup.ExePath("ctfmon.exe") == Path.Combine(Environment.SystemDirectory, "ctfmon.exe"), "startup commands point at their program");
            const string testKey = @"Software\Nitro\SelfTest";
            try
            {
                var hk = Microsoft.Win32.RegistryHive.CurrentUser;
                bool fresh = Startup.IsOn(hk, testKey, "App");
                Startup.Set(hk, testKey, "App", false); bool off = !Startup.IsOn(hk, testKey, "App");
                Startup.Set(hk, testKey, "App", true); bool on = Startup.IsOn(hk, testKey, "App");
                check(fresh && off && on, "startup switch: no entry counts as on, off and back on read correctly");
            }
            finally
            {
                var cu = Microsoft.Win32.Registry.CurrentUser; cu.DeleteSubKeyTree(testKey, false);
                bool empty; using (var k = cu.OpenSubKey(@"Software\Nitro")) empty = k != null && k.SubKeyCount == 0 && k.ValueCount == 0;
                if (empty) cu.DeleteSubKey(@"Software\Nitro", false); // leave no trace
            }
            var sa = Startup.List();
            check(sa.All(x => !string.IsNullOrEmpty(x.Name) && x.Approved.Contains("StartupApproved")), "startup apps readable: " + sa.Count + " found, " + sa.Count(x => x.On) + " on");
            check(sa.All(x => !x.Windows), "Windows' own startup entries are not listed");

            var opts = Tasks.All();
            check(opts.Select(o => o.Key).Distinct().Count() == opts.Count, "option keys unique");
            var ro = Tasks.All(); foreach (var o in ro) o.On = !o.On;
            Settings.Animations = false; Settings.Fahrenheit = true; Settings.ExtraApps = "discord";
            Settings.Reset(ro); // in memory only: the settings file is not touched
            check(ro.Where(o => !o.Optional).All(o => o.On == o.Default) && Settings.Animations && !Settings.Fahrenheit && Settings.ExtraApps == "", "reset brings every setting back to how Nitro ships");
            check(opts.Where(o => o.IsStorage).All(o => o.Targets.Count > 0 && o.Targets.All(t => t.Owner == o)), "every storage option lists its places");
            var dl = opts.FirstOrDefault(o => o.Key == "disk.downloads");
            check(dl != null && !dl.On && dl.Optional && dl.Targets.All(t => t.AllowDownloads), "Downloads is an optional place, off by default");
            check(opts.Where(o => o.IsStorage && !o.Optional).SelectMany(o => o.Targets).All(t => !t.AllowDownloads && !t.Optional), "no regular place may touch Downloads");
            check(opts.Where(o => o.IsStorage).SelectMany(o => o.Targets).Where(t => t.Dir != null && !t.AllowDownloads)
                .All(t => { try { Tasks.Find(t); return !t.Files.Any(f => f.FullName.StartsWith(Tasks.Downloads + "\\", StringComparison.OrdinalIgnoreCase)); } catch { return true; } }),
                "live scan of C: lists nothing from Downloads");
            check(!opts.Any(o => o.Key.StartsWith("cpu.")), "Optimize does not change the power plan");
            Func<Color, double> lum = cc => { Func<int, double> f = v => { double x = v / 255.0; return x <= 0.03928 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4); }; return 0.2126 * f(cc.R) + 0.7152 * f(cc.G) + 0.0722 * f(cc.B); };
            Func<Color, Color, double> contrast = (a1, b1) => { double l1 = lum(a1), l2 = lum(b1); return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05); };
            bool readable = true;
            foreach (var m in PowerModes.All) readable &= contrast(Theme.InkOn(m.Led), m.Led) >= 4.5 && contrast(m.Led, Theme.Ground) >= 3;
            readable &= new[] { Theme.Danger, Theme.DangerHover, Theme.DangerDown }.All(x => contrast(Color.White, x) >= 4.5);
            check(readable && PowerModes.All.Select(m => m.Led).Distinct().Count() == 3, "each mode lights in its own colour; marks on it and Delete text stay readable");
            var caches = opts.Where(o => new[] { "disk.chrome", "disk.edge", "disk.brave", "disk.firefox" }.Contains(o.Key)).SelectMany(o => o.Targets).ToList();
            check(caches.All(t => t.Busy != null && new[] { t.Dir }.Concat(t.Also).All(d => new[] { "Cache", "Code Cache", "GPUCache", "cache2" }.Contains(Path.GetFileName(d)))),
                "browser cleanup reaches only cache folders, never cookies, passwords or history (" + string.Join(", ", caches.Select(t => t.Label)) + ")");

            var modes = PowerModes.All;
            check(modes.Length == 3 && modes.Select(m => m.Guid).Distinct().Count() == 3, "three modes with their own plan IDs");
            check(modes.All(m => PowerModes.ParseGuid(m.Guid) == m.Guid && m.Settings.Count >= 9), "mode definitions complete");
            check(modes[0].Settings.Any(s => s[1].StartsWith("be337238") && s[2] == "0") && modes[2].Settings.Any(s => s[1].StartsWith("be337238") && s[2] == "2"), "turbo off in Battery, on in Performance");
            check(modes[0].Work == PowerModes.Work.Pause && modes[1].Work == PowerModes.Work.Pause && modes[2].Work == PowerModes.Work.Optimize, "Battery and Silent pause background, Performance runs Optimize");
            check(modes[1].Fan == HpFan.Quiet && modes[2].Fan == HpFan.Performance, "Silent asks for the quiet fan, Performance for the fast one");
            Settings.CoolFan = true; int coolS = HpFan.For(modes[1]), coolB = HpFan.For(modes[0]), coolP = HpFan.For(modes[2]); Settings.CoolFan = false;
            check(coolS == HpFan.Cool && coolB == HpFan.Cool && coolP == HpFan.Performance && HpFan.For(modes[1]) == HpFan.Quiet, "Cool fan option swaps Quiet for Cool and leaves Performance alone");
            var yours = new HashSet<string>(PowerModes.Yours.Select(y => y[1]));
            check(yours.Contains("3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e") && yours.Contains("29f6c1db-86da-48c5-9fdb-f2b67b1f44da") && yours.Contains("aded5e82-b909-4619-9949-f5d71dac0bcb"),
                "screen-off, sleep and brightness are kept from your plan");
            check(modes.All(m => m.Settings.All(s => !yours.Contains(s[1]))), "no mode changes your screen-off, sleep, lid or battery settings");
            var vals = PowerModes.Values("Power Scheme GUID: 11111111-1111-1111-1111-111111111111  (x)\r\n  Subgroup GUID: 22222222-2222-2222-2222-222222222222  (y)\r\n    Power Setting GUID: 3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e  (z)\r\n      Minimum Possible Setting: 0x00000000\r\n      Maximum Possible Setting: 0xffffffff\r\n    Current AC Power Setting Index: 0x00000384\r\n    Current DC Power Setting Index: 0x000000b4\r\n\r\n    Power Setting GUID: 29f6c1db-86da-48c5-9fdb-f2b67b1f44da  (w)\r\n    Current AC Power Setting Index: 0x00000000\r\n    Current DC Power Setting Index: 0x00000258\r\n");
            long[] so, sl;
            check(vals.TryGetValue("3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e", out so) && so[0] == 900 && so[1] == 180 && vals.TryGetValue("29f6c1db-86da-48c5-9fdb-f2b67b1f44da", out sl) && sl[0] == 0 && sl[1] == 600 && vals.Count == 2,
                "reads a plan's settings (screen off 15 min / 3 min, sleep never / 10 min)");
            check(PowerModes.ParseGuid("Power Scheme GUID: 323d3de1-081d-4952-8309-e09f76d84c81  (Ultimate Performance)") == "323d3de1-081d-4952-8309-e09f76d84c81"
                && PowerModes.ParseName("Power Scheme GUID: 323d3de1-081d-4952-8309-e09f76d84c81  (Ultimate Performance)") == "Ultimate Performance", "reads active plan");
            check(new Dots(8, 67).MaxChars >= PowerModes.All.Max(m => m.Name.Length), "every mode name fits the big readout (PERFORMANCE has 11 letters)");
            check(DotFont.Clean("~62% 1:05") == "~62% 1:05", "readout can show time left and percent");
            var bq = PowerModes.LastTwoValues("Minimum Possible Setting: 0x00000000\r\nMaximum Possible Setting: 0x00000064\r\nCurrent AC Power Setting Index: 0x00000064\r\nCurrent DC Power Setting Index: 0x00000046");
            check(bq != null && bq[0] == 100 && bq[1] == 70, "reads screen brightness to carry over between modes");
            check(modes.All(m => m.Settings.Any(s => s[1].StartsWith("fbd9aa66") && s[2] == "0")), "adaptive brightness off in every mode");
            check(PowerModes.ParseGuid(PowerModes.ActiveLine()).Length == 36, "live active plan readable: " + PowerModes.ParseName(PowerModes.ActiveLine()));
            int cpu1 = Native.CpuLoad(); Thread.Sleep(200); int cpu2 = Native.CpuLoad(), ram = Native.MemoryLoad();
            check(cpu1 >= 0 && cpu1 <= 100 && cpu2 >= 0 && cpu2 <= 100 && ram > 0 && ram <= 100, "CPU and RAM meters read 0-100% (now CPU " + cpu2 + "%, RAM " + ram + "%)");
            check(DotFont.Clean("75\u00B0C") == "75\u00B0C" && new Dots(4, 42).MaxChars >= 4, "temperature fits its readout (75\u00B0C)");
            Settings.Fahrenheit = true; string hotF = HomeView.Reading(2, 105); Settings.Fahrenheit = false;
            check(hotF == "221\u00B0F" && DotFont.Clean(hotF) == hotF && hotF.Length <= new Dots(4, 42).MaxChars && HomeView.Reading(2, 75) == "75\u00B0C", "temperature in \u00B0F converts and fits its readout (105\u00B0C = " + hotF + ")");
            var sw = Stopwatch.StartNew(); int temp = Sensors.Read();
            r.Add("INFO  Temperature: " + (temp >= 0 ? temp + " C (hottest ACPI thermal zone)" : "no sensor Windows can read; the meter shows --") + ", read in " + sw.ElapsedMilliseconds + " ms");
            Sensors.MHz = Sensors.ReadMHz(); r.Add("INFO  CPU clock: " + (Sensors.MHz > 0 ? Sensors.MHz + " MHz" : "not reported; that fact is skipped"));
            var hv = new HomeView(); var facts = Enumerable.Range(0, 6).Select(k => hv.Fact(k, true)).Where(x => x != null).ToList();
            check(facts.Count >= 4 && facts.All(x => DotFont.Clean(x) == x && x.Length <= hv.Small.MaxChars), "status facts fit the line: " + string.Join(" | ", facts));
            check(hv.Short("Freeing memory and pausing background apps") == "FREEING MEMORY" && hv.Short("Power plan: Silent") == "POWER PLAN: SILENT", "job steps shorten to log lines");
            int fan = HpFan.Read();
            r.Add("INFO  HP fan profile: " + (fan >= 0 ? HpFan.Name(fan) : "not readable here (needs administrator, or this laptop has none)"));
        }
        catch (Exception e) { check(false, "unexpected error: " + e); }
        finally
        {
            try { if (Directory.Exists(Path.Combine(box, "link"))) Directory.Delete(Path.Combine(box, "link"), false); Directory.Delete(root, true); } catch { }
        }
        r.Insert(0, fails == 0 ? "SELFTEST PASSED" : "SELFTEST FAILED: " + fails);
        return fails;
    }

    // Picture of one view, for checking the layout. Animations are off so every readout is fully lit,
    // unless a moment is given: then it is that frame of the animation.
    static void Render(AppForm f, View v, string path, double at = double.NaN)
    {
        f.Motion = !double.IsNaN(at); f.Current = v;
        using (var b = new Bitmap(AppForm.W, AppForm.H))
        {
            using (var g = Graphics.FromImage(b)) f.Draw(g, double.IsNaN(at) ? f.Now : at);
            b.Save(path);
        }
    }

    [STAThread]
    static void Main(string[] args)
    {
        string mode = args.Length > 0 ? args[0].ToLowerInvariant() : "";
        if (mode == "/selftest")
        {
            var r = new List<string>(); int fails = SelfTest(r);
            Directory.CreateDirectory(Settings.Dir); File.WriteAllLines(Path.Combine(Settings.Dir, "selftest.txt"), r);
            Environment.Exit(fails);
        }
        if (mode == "/scan")
        {
            var log = new List<string>(); var errors = new List<string>();
            foreach (var t in Tasks.All().Where(x => x.IsStorage).SelectMany(x => x.Targets).Where(x => !x.Optional))
            {
                try { Tasks.Find(t); log.Add(Theme.Bytes(t.Bytes).PadLeft(9) + "  " + t.Count.ToString("N0").PadLeft(7) + " files  " + t.Label + "  [" + t.Where + "]"); }
                catch (Exception e) { errors.Add(t.Label + ": " + e.Message); }
            }
            Settings.Log("SCAN (nothing deleted)", log, errors);
            return;
        }
        Application.EnableVisualStyles();
        if (mode == "/render" && args.Length > 1)
        {
            string dir = args[1];
            using (var f = new AppForm())
            {
                f.Motion = false;
                Sensors.C = Sensors.Read();
                f.Home.Boot(f.Now);
                Render(f, f.Home, Path.Combine(dir, "main.png"));
                Render(f, f.SettingsPage, Path.Combine(dir, "settings.png"));
                f.StartupPage.Enter(true);
                Render(f, f.StartupPage, Path.Combine(dir, "startup.png"));
                f.Clean.ScanNow();
                Render(f, f.Clean, Path.Combine(dir, "review.png"));
                f.Clean.SetOptional(true);
                Render(f, f.Clean, Path.Combine(dir, "optional.png"));
                var most = f.Opts.SelectMany(o => o.Targets).Where(t => !t.Optional).OrderByDescending(t => t.Files.Count).First();
                f.Clean.Files.Open(most);
                Render(f, f.Clean.Files, Path.Combine(dir, "files.png"));
                var dl = f.Opts.First(o => o.Key == "disk.downloads").Targets[0];
                f.Current = f.Clean; f.Ask(new ConfirmView(f, new List<Target> { dl }, 3, () => { }));
                Render(f, f.Clean, Path.Combine(dir, "confirm.png"));
                f.Confirm = null;
                f.Home.Pretend(new Job { Key = "optimize", Row = "optimize", Frac = 0.62, Started = 5000, Estimate = 9000, Step = "Pausing Windows Search indexing" }, f.Now);
                Render(f, f.Home, Path.Combine(dir, "progress.png"));
                f.Home.Running = null; f.Motion = true; f.Home.Boot(f.Now); double t0 = f.Home.IntroAt; // frames of the opening
                int step = args.Length > 2 ? int.Parse(args[2]) : 0; // /render <dir> <ms>: every frame at that step, for a video
                foreach (int ms in step > 0 ? Enumerable.Range(0, 1400 / step + 1).Select(i => i * step) : new[] { 60, 200, 360, 520, 680, 840, 1000, 1250 })
                    Render(f, f.Home, Path.Combine(dir, "intro" + ms.ToString("0000") + ".png"), t0 + ms);
            }
            return;
        }
        Sensors.Refresh(); Native.CpuLoad(); // start the sensor read and the CPU sample now, so the meters land together in the opening
        Application.Run(new AppForm());
    }
}

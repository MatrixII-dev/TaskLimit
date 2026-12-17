using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

internal static class TaskLimit
{
    #region Win32

    private const uint PROCESS_TERMINATE = 0x0001;
    private const uint PROCESS_SET_QUOTA = 0x0100;
    private const uint PROCESS_SET_INFORMATION = 0x0200;
    private const uint PROCESS_QUERY_INFORMATION = 0x0400;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    private const uint IDLE_PRIORITY_CLASS = 0x00000040;
    private const uint BELOW_NORMAL_PRIORITY_CLASS = 0x00004000;
    private const uint NORMAL_PRIORITY_CLASS = 0x00000020;

    private const int ProcessPowerThrottling = 4;
    private const int ProcessIoPriority = 33;
    private const int JobObjectCpuRateControlInformation = 15;

    private const uint JOB_OBJECT_CPU_RATE_CONTROL_ENABLE = 0x1;
    private const uint JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP = 0x4;

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_POWER_THROTTLING_STATE
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_CPU_RATE_CONTROL_INFORMATION
    {
        public uint ControlFlags;
        public uint CpuRate;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr h);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetPriorityClass(IntPtr h, uint cls);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetPriorityClass(IntPtr h);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessAffinityMask(IntPtr h, UIntPtr mask);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessAffinityMask(IntPtr h, out UIntPtr procMask, out UIntPtr sysMask);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(IntPtr h, int cls, ref PROCESS_POWER_THROTTLING_STATE info, int size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr sec, string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int cls, ref JOBOBJECT_CPU_RATE_CONTROL_INFORMATION info, int len);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr proc);

    [DllImport("ntdll.dll")]
    private static extern int NtSetInformationProcess(IntPtr h, int cls, ref int val, int len);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int n);

    [DllImport("kernel32.dll")]
    private static extern bool GetConsoleMode(IntPtr h, out uint mode);

    [DllImport("kernel32.dll")]
    private static extern uint GetConsoleOutputCP();

    // 真控制台按实际代码页输出，被重定向时用 UTF-8，避免中文乱码
    private static void SetupEncoding()
    {
        try
        {
            IntPtr h = GetStdHandle(-11);
            uint mode;
            if (h != IntPtr.Zero && h != new IntPtr(-1) && GetConsoleMode(h, out mode))
            {
                uint cp = GetConsoleOutputCP();
                if (cp != 0) Console.OutputEncoding = Encoding.GetEncoding((int)cp);
            }
            else
            {
                Console.OutputEncoding = new UTF8Encoding(false);
            }
        }
        catch { }
    }

    // 守护进程脱离调用方标准句柄，避免父 shell 等待
    private static void DetachStd()
    {
        int[] ids = new int[] { -10, -11, -12 };
        foreach (int id in ids)
        {
            try
            {
                IntPtr h = GetStdHandle(id);
                if (h != IntPtr.Zero && h != new IntPtr(-1)) CloseHandle(h);
            }
            catch { }
        }
    }

    #endregion

    private static readonly string[] CriticalNames = new string[]
    {
        "system", "idle", "registry", "memcompression", "smss", "csrss", "wininit", "winlogon",
        "services", "lsass", "lsaiso", "dwm", "svchost", "sihost", "fontdrvhost", "audiodg"
    };

    private static string StateDir()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TaskLimit");
        if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
        return dir;
    }

    private static int Main(string[] args)
    {
        SetupEncoding();

        if (args.Length == 0)
        {
            ShowHelp();
            return 1;
        }

        // 内部守护模式
        if (Eq(args[0], "/_guard")) return GuardMain(args);

        string image = null;
        int pid = 0;
        double cpuRate = 1.0;
        string affinity = "one";
        string priority = "idle";
        bool actionRestore = false;
        bool actionStatus = false;
        bool allowCritical = false;
        bool noJob = false;
        bool noEco = false;
        bool noLowIo = false;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a.Length == 0) continue;

            string key = a;
            string inlineVal = null;
            int colon = a.IndexOf(':');
            if (a[0] == '/' && colon > 1)
            {
                key = a.Substring(0, colon);
                inlineVal = a.Substring(colon + 1);
            }

            string val = inlineVal;
            Func<string> next = delegate
            {
                if (val != null) return val;
                if (i + 1 < args.Length) { i++; return args[i]; }
                return null;
            };

            if (Eq(key, "/IM") || Eq(key, "/IMAGE")) image = next();
            else if (Eq(key, "/PID")) { string v = next(); int p; if (v == null || !int.TryParse(v, out p)) { Console.Error.WriteLine("[错误] /PID 需要一个有效的进程 ID。"); return 1; } pid = p; }
            else if (Eq(key, "/CPU") || Eq(key, "/CPURATE")) { string v = next(); double d; if (v == null || !double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) { Console.Error.WriteLine("[错误] /CPU 需要一个 0.01-100 之间的数值。"); return 1; } if (d < 0.01 || d > 100) { Console.Error.WriteLine("[错误] /CPU 取值范围为 0.01-100。"); return 1; } cpuRate = d; }
            else if (Eq(key, "/AFFINITY")) { string v = next(); if (v != null) affinity = v.ToLowerInvariant(); }
            else if (Eq(key, "/PRIORITY")) { string v = next(); if (v != null) priority = v.ToLowerInvariant(); }
            else if (Eq(key, "/R") || Eq(key, "/RESTORE") || Eq(key, "/UNDO") || Eq(key, "/REMOVE")) actionRestore = true;
            else if (Eq(key, "/STATUS") || Eq(key, "/LIST")) actionStatus = true;
            else if (Eq(key, "/F") || Eq(key, "/FORCE")) { /* taskkill 兼容：强制；本工具默认即最强限制，接受不报错 */ }
            else if (Eq(key, "/T")) { /* taskkill 兼容：子树终止；本工具不终止进程，忽略 */ }
            else if (Eq(key, "/ALLOWCRITICAL")) allowCritical = true;
            else if (Eq(key, "/NOJOB")) noJob = true;
            else if (Eq(key, "/NOECOQOS")) noEco = true;
            else if (Eq(key, "/NOLOWIO")) noLowIo = true;
            else if (Eq(key, "/?") || Eq(key, "/HELP") || Eq(key, "-H") || Eq(key, "-HELP")) { ShowHelp(); return 0; }
            else
            {
                Console.Error.WriteLine("[错误] 无法识别的参数：" + a);
                Console.Error.WriteLine("使用 tasklimit /? 查看用法。");
                return 1;
            }
        }

        if (actionStatus) return StatusMain();

        if (actionRestore) return RemoveMain(image, pid);

        if (image == null && pid == 0)
        {
            Console.Error.WriteLine("[错误] 请通过 /IM <映像名> 或 /PID <进程ID> 指定目标进程。");
            return 1;
        }

        return ApplyMain(image, pid, cpuRate, affinity, priority, allowCritical, noJob, noEco, noLowIo);
    }

    private static void ShowHelp()
    {
        Console.WriteLine("tasklimit - 把指定进程的 CPU 占用压到极低，保证进程存活（语法与 taskkill 一致）");
        Console.WriteLine();
        Console.WriteLine("限制进程：");
        Console.WriteLine("    tasklimit /F /IM notepad.exe");
        Console.WriteLine("    tasklimit /PID 1234 /CPU 0.5");
        Console.WriteLine("    tasklimit /IM chrome.exe /AFFINITY one /PRIORITY idle");
        Console.WriteLine();
        Console.WriteLine("解除限制并还原：");
        Console.WriteLine("    tasklimit /R /IM notepad.exe");
        Console.WriteLine("    tasklimit /R /PID 1234");
        Console.WriteLine("    tasklimit /R                 还原全部受管进程");
        Console.WriteLine();
        Console.WriteLine("查看状态：");
        Console.WriteLine("    tasklimit /STATUS");
        Console.WriteLine();
        Console.WriteLine("参数：");
        Console.WriteLine("    /IM  <name>   目标映像名，可带或不带 .exe，支持 * 和 ? 通配");
        Console.WriteLine("    /PID <n>      目标进程 ID，优先于 /IM");
        Console.WriteLine("    /F            强制（taskkill 兼容，可省略）");
        Console.WriteLine("    /CPU <n>      Job Object CPU 硬上限，整机百分比 0.01-100，默认 1");
        Console.WriteLine("    /AFFINITY     one(默认) | half | none");
        Console.WriteLine("    /PRIORITY     idle(默认) | below | normal");
        Console.WriteLine("    /NOJOB        不使用 Job Object 硬上限");
        Console.WriteLine("    /NOECOQOS     不施加 EcoQoS 能效节流");
        Console.WriteLine("    /NOLOWIO      不降低 IO 优先级");
        Console.WriteLine("    /ALLOWCRITICAL 允许处理关键系统进程（默认拒绝）");
        Console.WriteLine("    /R            解除限制并还原（/RESTORE /UNDO 亦可）");
        Console.WriteLine("    /STATUS       查看受管进程与当前占用");
        Console.WriteLine("    /?            显示本帮助");
    }

    private static bool Eq(string a, string b)
    {
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    #region 目标解析

    private static List<Process> ResolveTargets(string image, int pid)
    {
        List<Process> list = new List<Process>();
        if (pid > 0)
        {
            try { list.Add(Process.GetProcessById(pid)); }
            catch { }
            return list;
        }
        if (string.IsNullOrEmpty(image)) return list;

        string pattern = image.Trim();
        if (pattern.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            pattern = pattern.Substring(0, pattern.Length - 4);

        bool wildcard = pattern.IndexOf('*') >= 0 || pattern.IndexOf('?') >= 0;
        Process[] all = Process.GetProcesses();
        foreach (Process p in all)
        {
            bool hit;
            if (wildcard) hit = WildcardMatch(p.ProcessName, pattern);
            else hit = Eq(p.ProcessName, pattern);
            if (hit) list.Add(p);
        }
        return list;
    }

    private static bool WildcardMatch(string text, string pattern)
    {
        string rx = "^" + System.Text.RegularExpressions.Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
        return System.Text.RegularExpressions.Regex.IsMatch(text, rx, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    #endregion

    #region Apply

    private static int ApplyMain(string image, int pid, double cpuRate, string affinity, string priority,
                                 bool allowCritical, bool noJob, bool noEco, bool noLowIo)
    {
        List<Process> targets = ResolveTargets(image, pid);

        List<Process> alive = new List<Process>();
        foreach (Process p in targets)
        {
            try { if (!p.HasExited) alive.Add(p); }
            catch { }
        }

        if (alive.Count == 0)
        {
            Console.Error.WriteLine("[错误] 没有运行的任务匹配指定标准。");
            return 128;
        }

        uint newPri = IDLE_PRIORITY_CLASS;
        if (Eq(priority, "below") || Eq(priority, "belownormal")) newPri = BELOW_NORMAL_PRIORITY_CLASS;
        else if (Eq(priority, "normal")) newPri = NORMAL_PRIORITY_CLASS;

        int okCount = 0;

        foreach (Process proc in alive)
        {
            int targetPid = proc.Id;
            string procName;
            try { procName = proc.ProcessName; }
            catch { continue; }

            if (!allowCritical && IsCritical(procName))
            {
                Console.WriteLine("[跳过] PID " + targetPid + " (" + procName + ")：属于关键系统进程，需显式 /ALLOWCRITICAL。");
                continue;
            }

            IntPtr h = OpenProcess(PROCESS_TERMINATE | PROCESS_SET_QUOTA | PROCESS_SET_INFORMATION | PROCESS_QUERY_INFORMATION | PROCESS_QUERY_LIMITED_INFORMATION, false, targetPid);
            if (h == IntPtr.Zero)
            {
                Console.WriteLine("[失败] PID " + targetPid + " (" + procName + ")：无法打开进程（可能需要管理员权限）。");
                continue;
            }

            try
            {
                List<string> steps = new List<string>();
                List<string> warns = new List<string>();

                StateRecord prev = StateRecord.Load(targetPid);

                // 重复施加限制时先停掉上一轮守护进程，避免多个 Job 上限叠加、解除时漏杀
                if (prev != null && prev.GuardPid > 0)
                {
                    try { if (!string.IsNullOrEmpty(prev.StopFile)) File.WriteAllText(prev.StopFile, "stop"); }
                    catch { }
                    DateTime pd = DateTime.Now.AddSeconds(4);
                    while (DateTime.Now < pd)
                    {
                        bool gAlive = false;
                        try { Process g = Process.GetProcessById(prev.GuardPid); gAlive = !g.HasExited; }
                        catch { gAlive = false; }
                        if (!gAlive) break;
                        Thread.Sleep(150);
                    }
                    try { if (!string.IsNullOrEmpty(prev.StopFile) && File.Exists(prev.StopFile)) File.Delete(prev.StopFile); }
                    catch { }
                }

                uint oldPri = GetPriorityClass(h);
                ulong oldMask = 0;
                ulong sysMask = 0;
                UIntPtr pm, sm;
                if (GetProcessAffinityMask(h, out pm, out sm))
                {
                    oldMask = pm.ToUInt64();
                    sysMask = sm.ToUInt64();
                }

                if (prev != null)
                {
                    if (prev.OldPriority != 0) oldPri = prev.OldPriority;
                    if (prev.OldAffinity != 0) oldMask = prev.OldAffinity;
                }

                // 亲和性
                ulong newMask = oldMask;
                if (Eq(affinity, "one")) newMask = LowestBit(sysMask);
                else if (Eq(affinity, "half")) newMask = HalfMask(sysMask);

                if (newMask != 0 && newMask != oldMask)
                {
                    if (SetProcessAffinityMask(h, new UIntPtr(newMask))) steps.Add("绑核 0x" + newMask.ToString("X"));
                    else warns.Add("亲和性设置失败：Win32Error=" + Marshal.GetLastWin32Error());
                }

                // 优先级
                if (SetPriorityClass(h, newPri)) steps.Add("优先级→" + priority);
                else warns.Add("优先级设置失败：Win32Error=" + Marshal.GetLastWin32Error());

                // EcoQoS
                if (!noEco)
                {
                    PROCESS_POWER_THROTTLING_STATE st = new PROCESS_POWER_THROTTLING_STATE();
                    st.Version = 1;
                    st.ControlMask = 0x1;
                    st.StateMask = 0x1;
                    if (SetProcessInformation(h, ProcessPowerThrottling, ref st, Marshal.SizeOf(typeof(PROCESS_POWER_THROTTLING_STATE))))
                        steps.Add("EcoQoS 节能节流");
                    else warns.Add("EcoQoS 设置失败：Win32Error=" + Marshal.GetLastWin32Error());
                }

                // IO 优先级 VeryLow
                if (!noLowIo)
                {
                    int v = 0;
                    int s = NtSetInformationProcess(h, ProcessIoPriority, ref v, 4);
                    if (s == 0) steps.Add("IO 优先级 VeryLow");
                    else warns.Add("IO 优先级设置失败：NTSTATUS=0x" + s.ToString("X8"));
                }

                // Job Object CPU 硬上限：由守护进程持有句柄
                int guardPid = 0;
                string stopFile = Path.Combine(StateDir(), "pid_" + targetPid + ".stop");
                if (!noJob)
                {
                    if (File.Exists(stopFile)) File.Delete(stopFile);
                    string readyFile = stopFile + ".ready";
                    if (File.Exists(readyFile)) File.Delete(readyFile);

                    string self = Assembly.GetEntryAssembly().Location;
                    ProcessStartInfo psi = new ProcessStartInfo();
                    psi.FileName = self;
                    psi.Arguments = "/_guard " + targetPid + " " + cpuRate.ToString(CultureInfo.InvariantCulture) + " \"" + stopFile + "\"";
                    // UseShellExecute=true 走 ShellExecuteEx，不继承当前进程标准句柄，避免调用方 shell 被拖着等守护进程
                    psi.UseShellExecute = true;
                    psi.CreateNoWindow = true;
                    psi.WindowStyle = ProcessWindowStyle.Hidden;

                    try
                    {
                        Process guard = Process.Start(psi);
                        guardPid = guard.Id;

                        DateTime deadline = DateTime.Now.AddSeconds(10);
                        while (DateTime.Now < deadline && !File.Exists(readyFile))
                            Thread.Sleep(120);

                        if (File.Exists(readyFile))
                        {
                            string text = "";
                            try { text = File.ReadAllText(readyFile).Trim(); }
                            catch { }
                            if (text.StartsWith("ok")) steps.Add("Job CPU 硬上限 " + cpuRate + "%");
                            else warns.Add("Job CPU 上限未生效：" + text);
                        }
                        else warns.Add("Job 守护进程启动超时，仅其余手段生效");
                    }
                    catch (Exception ex)
                    {
                        warns.Add("启动守护进程失败：" + ex.Message);
                    }
                }

                StateRecord rec = new StateRecord();
                rec.Pid = targetPid;
                rec.Name = procName;
                rec.OldPriority = oldPri;
                rec.OldAffinity = oldMask;
                rec.OldMaskValid = (oldMask != 0);
                rec.Priority = newPri;
                rec.Affinity = newMask;
                rec.CpuRate = cpuRate;
                rec.GuardPid = guardPid;
                rec.StopFile = stopFile;
                rec.Eco = !noEco;
                rec.LowIo = !noLowIo;
                rec.JobCap = !noJob;
                rec.Save();

                okCount++;

                Console.WriteLine("[已限制] PID " + targetPid + " (" + procName + ")：" + Join(steps, " / "));
                Console.WriteLine("           当前 CPU 占用约 " + CpuShare(targetPid, 1200).ToString("0.00") + "%（占整机）");
                foreach (string w in warns) Console.WriteLine("           注意：" + w);
            }
            finally
            {
                CloseHandle(h);
            }
        }

        return okCount > 0 ? 0 : 1;
    }

    private static bool IsCritical(string name)
    {
        foreach (string c in CriticalNames)
            if (Eq(name, c)) return true;
        return false;
    }

    private static string Join(List<string> items, string sep)
    {
        if (items.Count == 0) return "（无可用手段）";
        StringBuilder sb = new StringBuilder();
        for (int i = 0; i < items.Count; i++)
        {
            if (i > 0) sb.Append(sep);
            sb.Append(items[i]);
        }
        return sb.ToString();
    }

    private static ulong LowestBit(ulong mask)
    {
        if (mask == 0) return 1;
        return mask & (~mask + 1);
    }

    private static ulong HalfMask(ulong mask)
    {
        List<int> bits = new List<int>();
        for (int i = 0; i < 64; i++)
        {
            if ((mask & (1UL << i)) != 0) bits.Add(i);
            if ((mask >> i) == 0 && i > 0) break;
        }
        if (bits.Count <= 1) return mask;
        int keep = Math.Max(1, bits.Count / 2);
        ulong result = 0;
        for (int k = 0; k < keep; k++) result |= (1UL << bits[k]);
        return result;
    }

    private static double CpuShare(int pid, int ms)
    {
        try
        {
            Process p = Process.GetProcessById(pid);
            TimeSpan t1 = p.TotalProcessorTime;
            int w1 = Environment.TickCount;
            Thread.Sleep(ms);
            p.Refresh();
            TimeSpan t2 = p.TotalProcessorTime;
            int w2 = Environment.TickCount;
            if (w2 <= w1) return 0;
            double cores = Environment.ProcessorCount;
            return Math.Round(((t2 - t1).TotalMilliseconds / (w2 - w1)) * 100.0 / cores, 2);
        }
        catch { return -1; }
    }

    #endregion

    #region Guard

    private static int GuardMain(string[] args)
    {
        if (args.Length < 4) return 1;
        int pid;
        double rate;
        if (!int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out pid)) return 1;
        if (!double.TryParse(args[2], NumberStyles.Float, CultureInfo.InvariantCulture, out rate)) return 1;
        string stopFile = args[3];
        string readyFile = stopFile + ".ready";

        DetachStd();

        IntPtr h = OpenProcess(PROCESS_TERMINATE | PROCESS_SET_QUOTA | PROCESS_SET_INFORMATION | PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero)
        {
            try { File.WriteAllText(readyFile, "error: 无法打开目标进程句柄（可能需要管理员权限）"); }
            catch { }
            return 1;
        }

        uint rateValue = (uint)Math.Max(1, Math.Round(rate * 100.0));

        IntPtr job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
        {
            try { File.WriteAllText(readyFile, "error: 创建 Job Object 失败"); }
            catch { }
            CloseHandle(h);
            return 1;
        }

        JOBOBJECT_CPU_RATE_CONTROL_INFORMATION info = new JOBOBJECT_CPU_RATE_CONTROL_INFORMATION();
        info.ControlFlags = JOB_OBJECT_CPU_RATE_CONTROL_ENABLE | JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP;
        info.CpuRate = rateValue;

        bool setOk = SetInformationJobObject(job, JobObjectCpuRateControlInformation, ref info, Marshal.SizeOf(typeof(JOBOBJECT_CPU_RATE_CONTROL_INFORMATION)));
        if (!setOk)
        {
            try { File.WriteAllText(readyFile, "error: 设置 CPU 速率失败 Win32Error=" + Marshal.GetLastWin32Error()); }
            catch { }
            CloseHandle(job);
            CloseHandle(h);
            return 1;
        }

        bool assignOk = AssignProcessToJobObject(job, h);
        try
        {
            if (assignOk) File.WriteAllText(readyFile, "ok:" + rateValue);
            else File.WriteAllText(readyFile, "error: 挂载到 Job 失败 Win32Error=" + Marshal.GetLastWin32Error());
        }
        catch { }

        // 保持句柄存活，直到收到停止信号或目标进程退出
        while (true)
        {
            if (!string.IsNullOrEmpty(stopFile) && File.Exists(stopFile)) break;
            try
            {
                Process p = Process.GetProcessById(pid);
                if (p.HasExited) break;
            }
            catch { break; }
            Thread.Sleep(400);
        }

        // 解除速率限制后退出，避免目标被卡在低速率
        JOBOBJECT_CPU_RATE_CONTROL_INFORMATION clear = new JOBOBJECT_CPU_RATE_CONTROL_INFORMATION();
        clear.ControlFlags = 0;
        clear.CpuRate = 10000;
        SetInformationJobObject(job, JobObjectCpuRateControlInformation, ref clear, Marshal.SizeOf(typeof(JOBOBJECT_CPU_RATE_CONTROL_INFORMATION)));
        Thread.Sleep(200);

        CloseHandle(job);
        CloseHandle(h);
        return 0;
    }

    #endregion

    #region Remove

    private static int RemoveMain(string image, int pid)
    {
        string dir = StateDir();
        string[] files = Directory.GetFiles(dir, "pid_*.json");
        if (files.Length == 0)
        {
            Console.WriteLine("当前没有受管进程记录，无需还原。");
            return 0;
        }

        string nameFilter = null;
        if (!string.IsNullOrEmpty(image))
        {
            nameFilter = image.Trim();
            if (nameFilter.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                nameFilter = nameFilter.Substring(0, nameFilter.Length - 4);
        }

        int done = 0;

        foreach (string file in files)
        {
            StateRecord rec = StateRecord.LoadFile(file);
            if (rec == null) continue;
            if (pid > 0 && rec.Pid != pid) continue;
            if (nameFilter != null && !Eq(rec.Name, nameFilter)) continue;

            List<string> actions = new List<string>();

            // 先停守护进程，解除 Job 上限
            if (rec.GuardPid > 0)
            {
                try
                {
                    if (!string.IsNullOrEmpty(rec.StopFile))
                        File.WriteAllText(rec.StopFile, "stop");
                }
                catch { }

                DateTime deadline = DateTime.Now.AddSeconds(6);
                while (DateTime.Now < deadline)
                {
                    bool alive = false;
                    try { Process g = Process.GetProcessById(rec.GuardPid); alive = !g.HasExited; }
                    catch { alive = false; }
                    if (!alive) break;
                    Thread.Sleep(180);
                }

                bool stillAlive = false;
                try { Process g = Process.GetProcessById(rec.GuardPid); stillAlive = !g.HasExited; }
                catch { stillAlive = false; }

                if (stillAlive)
                {
                    try { Process.GetProcessById(rec.GuardPid).Kill(); } catch { }
                    Thread.Sleep(700);
                }

                actions.Add(stillAlive ? "已强制解除 Job CPU 上限" : "已解除 Job CPU 上限");
            }

            if (!string.IsNullOrEmpty(rec.StopFile))
            {
                try { if (File.Exists(rec.StopFile)) File.Delete(rec.StopFile); } catch { }
                try { if (File.Exists(rec.StopFile + ".ready")) File.Delete(rec.StopFile + ".ready"); } catch { }
            }

            Process target = null;
            try { target = Process.GetProcessById(rec.Pid); }
            catch { target = null; }

            if (target == null)
            {
                Console.WriteLine("[已清理] PID " + rec.Pid + " (" + rec.Name + ")：进程已退出，仅移除记录。");
                try { File.Delete(file); } catch { }
                continue;
            }

            IntPtr h = OpenProcess(PROCESS_TERMINATE | PROCESS_SET_QUOTA | PROCESS_SET_INFORMATION | PROCESS_QUERY_INFORMATION | PROCESS_QUERY_LIMITED_INFORMATION, false, rec.Pid);
            if (h != IntPtr.Zero)
            {
                if (rec.OldMaskValid && rec.OldAffinity != 0)
                {
                    if (SetProcessAffinityMask(h, new UIntPtr(rec.OldAffinity))) actions.Add("亲和性已还原");
                }
                if (rec.OldPriority != 0)
                {
                    if (SetPriorityClass(h, rec.OldPriority)) actions.Add("优先级已还原");
                }

                PROCESS_POWER_THROTTLING_STATE st = new PROCESS_POWER_THROTTLING_STATE();
                st.Version = 1;
                st.ControlMask = 0x1;
                st.StateMask = 0x0;
                if (SetProcessInformation(h, ProcessPowerThrottling, ref st, Marshal.SizeOf(typeof(PROCESS_POWER_THROTTLING_STATE))))
                    actions.Add("EcoQoS 已关闭");

                int v = 2;
                if (NtSetInformationProcess(h, ProcessIoPriority, ref v, 4) == 0)
                    actions.Add("IO 优先级已还原");

                CloseHandle(h);
            }

            try { File.Delete(file); } catch { }
            done++;

            Console.WriteLine("[已还原] PID " + rec.Pid + " (" + rec.Name + ")：" + Join(actions, " / "));
            Console.WriteLine("           当前 CPU 占用约 " + CpuShare(rec.Pid, 1200).ToString("0.00") + "%（占整机）");
        }

        if (done == 0 && !string.IsNullOrEmpty(image))
            Console.WriteLine("没有匹配的受管进程记录（目标：" + image + "）。");

        return 0;
    }

    #endregion

    #region Status

    private static int StatusMain()
    {
        string dir = StateDir();
        string[] files = Directory.GetFiles(dir, "pid_*.json");
        if (files.Length == 0)
        {
            Console.WriteLine("当前没有受管进程。");
            return 0;
        }

        foreach (string file in files)
        {
            StateRecord rec = StateRecord.LoadFile(file);
            if (rec == null) continue;

            bool alive = false;
            try { Process p = Process.GetProcessById(rec.Pid); alive = !p.HasExited; }
            catch { alive = false; }

            if (!alive)
            {
                Console.WriteLine("PID " + rec.Pid + " (" + rec.Name + ")：进程已退出，记录待清理（/R）");
                continue;
            }

            string guardText = "未运行";
            if (rec.GuardPid > 0)
            {
                try { Process g = Process.GetProcessById(rec.GuardPid); guardText = g.HasExited ? "已退出" : "存活"; }
                catch { guardText = "已退出"; }
            }

            Console.WriteLine("PID " + rec.Pid + " (" + rec.Name + ")：CPU 约 " + CpuShare(rec.Pid, 1200).ToString("0.00") +
                              "%（占整机）  Job上限=" + rec.CpuRate.ToString(CultureInfo.InvariantCulture) + "%[" + guardText + "]" +
                              "  施加时间=" + rec.AppliedAt);
        }
        return 0;
    }

    #endregion
}

internal class StateRecord
{
    public int Pid;
    public string Name = "";
    public uint OldPriority;
    public ulong OldAffinity;
    public bool OldMaskValid;
    public uint Priority;
    public ulong Affinity;
    public double CpuRate;
    public int GuardPid;
    public string StopFile = "";
    public bool Eco;
    public bool LowIo;
    public bool JobCap;
    public string AppliedAt = "";

    private static string FilePath(int pid)
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TaskLimit");
        if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
        return Path.Combine(dir, "pid_" + pid + ".json");
    }

    public void Save()
    {
        StringBuilder sb = new StringBuilder();
        sb.AppendLine("pid=" + Pid);
        sb.AppendLine("name=" + Name);
        sb.AppendLine("oldPriority=" + OldPriority);
        sb.AppendLine("oldAffinity=" + OldAffinity);
        sb.AppendLine("oldMaskValid=" + (OldMaskValid ? "1" : "0"));
        sb.AppendLine("priority=" + Priority);
        sb.AppendLine("affinity=" + Affinity);
        sb.AppendLine("cpuRate=" + CpuRate.ToString(CultureInfo.InvariantCulture));
        sb.AppendLine("guardPid=" + GuardPid);
        sb.AppendLine("stopFile=" + StopFile);
        sb.AppendLine("eco=" + (Eco ? "1" : "0"));
        sb.AppendLine("lowIo=" + (LowIo ? "1" : "0"));
        sb.AppendLine("jobCap=" + (JobCap ? "1" : "0"));
        sb.AppendLine("appliedAt=" + DateTime.Now.ToString("s"));
        File.WriteAllText(FilePath(Pid), sb.ToString(), Encoding.UTF8);
    }

    public static StateRecord Load(int pid)
    {
        return LoadFile(FilePath(pid));
    }

    public static StateRecord LoadFile(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            StateRecord r = new StateRecord();
            string[] lines = File.ReadAllLines(path);
            foreach (string line in lines)
            {
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string k = line.Substring(0, eq).Trim();
                string v = line.Substring(eq + 1).Trim();

                if (k == "pid") r.Pid = int.Parse(v, CultureInfo.InvariantCulture);
                else if (k == "name") r.Name = v;
                else if (k == "oldPriority") r.OldPriority = uint.Parse(v, CultureInfo.InvariantCulture);
                else if (k == "oldAffinity") r.OldAffinity = ulong.Parse(v, CultureInfo.InvariantCulture);
                else if (k == "oldMaskValid") r.OldMaskValid = v == "1";
                else if (k == "priority") r.Priority = uint.Parse(v, CultureInfo.InvariantCulture);
                else if (k == "affinity") r.Affinity = ulong.Parse(v, CultureInfo.InvariantCulture);
                else if (k == "cpuRate") r.CpuRate = double.Parse(v, CultureInfo.InvariantCulture);
                else if (k == "guardPid") r.GuardPid = int.Parse(v, CultureInfo.InvariantCulture);
                else if (k == "stopFile") r.StopFile = v;
                else if (k == "eco") r.Eco = v == "1";
                else if (k == "lowIo") r.LowIo = v == "1";
                else if (k == "jobCap") r.JobCap = v == "1";
                else if (k == "appliedAt") r.AppliedAt = v;
            }
            return r;
        }
        catch { return null; }
    }
}

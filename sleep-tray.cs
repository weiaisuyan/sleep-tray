// sleep-tray.cs — 睡眠托盘（v2：自绘托盘窗口，解决管理员进程点击无响应）
//
// 功能：
//   左键单击托盘图标 → 弹出菜单：插电（AC）下多久后睡眠（从不/15m/30m/1h/2h/3h/5h）
//   右键单击托盘图标 → 菜单：开机自动启动（勾选/取消）・打开 Windows 电源设置・退出
//
// 关键机制：
//   1. 电源值通过 powercfg /setacvalueindex 修改当前方案的 AC 睡眠超时（与系统设置同一值），
//      电池（DC）值只读，永不修改。
//   2. 程序以管理员运行（改电源需要管理员权限）；为避免 UIPI 拦截 explorer 发来的托盘消息，
//      自建隐藏窗口并用 ChangeWindowMessageFilterEx 放行托盘消息，点击才能响应。
//   3. 开机自启 = 计划任务 \SleepTrayPower（登录触发、最高权限、电池可用、无执行时限）。
//      勾选创建任务，取消删除任务并退出程序（没开自启就不该有托盘）。
//
// 编译（需 app.ico 与源码同目录）：
//   C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:winexe /optimize+
//     /win32icon:app.ico /resource:app.ico,app.ico /out:sleep-tray.exe sleep-tray.cs

using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

static class SleepTray
{
    // ---------- 常量 ----------
    const string TASK_NAME = "SleepTrayPower";
    const string TASK_PATH = @"\SleepTrayPower";
    const string SUB_SLEEP = "238c9fa8-0aad-41ed-83f4-97be242c8f20";
    const string STANDBYIDLE = "29f6c1db-86da-48c5-9fdb-f2b67b1f44da";
    static readonly string REG_POWER = @"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes";

    const int WM_USER = 0x0400;
    const int WM_TRAY = WM_USER + 1;   // 托盘回调消息（需放行，否则管理员进程收不到）
    const int WM_PING = WM_USER + 2;   // 自检用（外部投递，验证消息通道）
    const int WM_LBUTTONUP = 0x0202;
    const int WM_RBUTTONUP = 0x0205;

    const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2;
    const uint NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4, NIF_INFO = 0x10;
    const uint NIIF_INFO = 1, NIIF_ERROR = 3;
    const uint MSGFLT_ALLOW = 1;

    static readonly int[] SECS = { 0, 900, 1800, 3600, 7200, 10800, 18000 };
    static readonly string[] LABELS = { "从不", "15 分钟", "30 分钟", "1 小时", "2 小时", "3 小时", "5 小时" };

    // ---------- P/Invoke ----------
    [DllImport("shell32.dll")]
    static extern bool IsUserAnAdmin();
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr ShellExecute(IntPtr hwnd, string op, string file, string args, string dir, int show);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern bool Shell_NotifyIcon(uint msg, ref NOTIFYICONDATA data);
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, uint msg, uint action, IntPtr p);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr hIcon);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    // ---------- 状态 ----------
    static string ExePath { get { return Application.ExecutablePath; } }
    static TrayForm form;
    static ContextMenuStrip leftMenu, rightMenu;
    static ToolStripMenuItem itemStatus;
    static ToolStripMenuItem itemAutostart;
    static ToolStripMenuItem[] itemChoices;
    static Icon trayIcon;
    static uint taskbarCreatedMsg;
    static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SleepTray", "events.log");

    // ---------- 日志（便于远程排障） ----------
    static void Log(string msg)
    {
        try
        {
            string dir = Path.GetDirectoryName(LogPath);
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            FileInfo fi = new FileInfo(LogPath);
            if (fi.Exists && fi.Length > 200 * 1024) File.Delete(LogPath);
            File.AppendAllText(LogPath,
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + msg + "\r\n", Encoding.UTF8);
        }
        catch { }
    }

    // ---------- 进程执行 ----------
    static int RunProc(string file, string args, out string stdout)
    {
        var psi = new ProcessStartInfo(file, args);
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        try { psi.StandardOutputEncoding = Encoding.Default; } catch { }
        try { psi.StandardErrorEncoding = Encoding.Default; } catch { }
        using (Process p = Process.Start(psi))
        {
            string o = p.StandardOutput.ReadToEnd();
            string e = p.StandardError.ReadToEnd();
            p.WaitForExit();
            stdout = (o + e).Trim();
            return p.ExitCode;
        }
    }

    // ---------- powercfg ----------
    static string GetActiveSchemeGuid()
    {
        string output;
        int code = RunProc("powercfg", "/getactivescheme", out output);
        if (code != 0) return null;
        Match m = Regex.Match(output, "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
        return m.Success ? m.Value : null;
    }

    static bool TryReadPowerValues(out int acSec, out int dcSec)
    {
        // powercfg /query 输出：最小值/最大值/增量/当前AC/当前DC —— 取最后两个
        acSec = -1; dcSec = -1;
        string o;
        int code = RunProc("powercfg", "/query SCHEME_CURRENT SUB_SLEEP STANDBYIDLE", out o);
        if (code == 0)
        {
            MatchCollection ms = Regex.Matches(o, "0x[0-9a-fA-F]+");
            if (ms.Count >= 2)
            {
                acSec = Convert.ToInt32(ms[ms.Count - 2].Value, 16);
                dcSec = Convert.ToInt32(ms[ms.Count - 1].Value, 16);
                return true;
            }
        }
        string g = GetActiveSchemeGuid();
        if (g == null) return false;
        string keyPath = REG_POWER + "\\" + g + "\\" + SUB_SLEEP + "\\" + STANDBYIDLE;
        using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(keyPath))
        {
            if (k == null) return false;
            object a = k.GetValue("ACSettingIndex");
            object d = k.GetValue("DCSettingIndex");
            if (a is int) acSec = (int)a;
            if (d is int) dcSec = (int)d;
            return acSec >= 0 || dcSec >= 0;
        }
    }

    static bool SetACValue(int sec, out string err)
    {
        err = "";
        string o1, o2;
        int c1 = RunProc("powercfg", "/setacvalueindex SCHEME_CURRENT SUB_SLEEP STANDBYIDLE " + sec, out o1);
        int c2 = RunProc("powercfg", "/setactive SCHEME_CURRENT", out o2);
        if (c1 != 0 || c2 != 0) { err = o1 + " " + o2; return false; }
        return true;
    }

    static string FormatDuration(int sec)
    {
        if (sec <= 0) return "从不";
        for (int i = 0; i < SECS.Length; i++) if (SECS[i] == sec) return LABELS[i];
        if (sec % 3600 == 0) return (sec / 3600) + " 小时";
        if (sec % 60 == 0) return (sec / 60) + " 分钟";
        return sec + " 秒";
    }

    // ---------- 计划任务 ----------
    static bool TaskExists()
    {
        string o;
        return RunProc("schtasks", "/query /tn " + TASK_PATH, out o) == 0;
    }

    static string XmlEscape(string s)
    {
        return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
    }

    static bool CreateTask(out string err)
    {
        err = "";
        string xmlPath = Path.Combine(Path.GetTempPath(), "sleep-tray-autostart.xml");
        try
        {
            string user = Environment.UserDomainName + "\\" + Environment.UserName;
            string cmd = XmlEscape(ExePath);
            var sb = new StringBuilder();
            sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-16\"?>");
            sb.AppendLine("<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">");
            sb.AppendLine("  <RegistrationInfo><Description>睡眠托盘开机自启</Description></RegistrationInfo>");
            sb.AppendLine("  <Triggers><LogonTrigger><Enabled>true</Enabled></LogonTrigger></Triggers>");
            sb.AppendLine("  <Principals>");
            sb.AppendLine("    <Principal id=\"Author\">");
            sb.AppendLine("      <UserId>" + XmlEscape(user) + "</UserId>");
            sb.AppendLine("      <LogonType>InteractiveToken</LogonType>");
            sb.AppendLine("      <RunLevel>HighestAvailable</RunLevel>");
            sb.AppendLine("    </Principal>");
            sb.AppendLine("  </Principals>");
            sb.AppendLine("  <Settings>");
            sb.AppendLine("    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>");
            sb.AppendLine("    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>");
            sb.AppendLine("    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>");
            sb.AppendLine("    <AllowHardTerminate>true</AllowHardTerminate>");
            sb.AppendLine("    <StartWhenAvailable>false</StartWhenAvailable>");
            sb.AppendLine("    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>");
            sb.AppendLine("    <IdleSettings><StopOnIdleEnd>true</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>");
            sb.AppendLine("    <AllowStartOnDemand>true</AllowStartOnDemand>");
            sb.AppendLine("    <Enabled>true</Enabled>");
            sb.AppendLine("    <Hidden>false</Hidden>");
            sb.AppendLine("    <RunOnlyIfIdle>false</RunOnlyIfIdle>");
            sb.AppendLine("    <WakeToRun>false</WakeToRun>");
            sb.AppendLine("    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>");
            sb.AppendLine("    <Priority>7</Priority>");
            sb.AppendLine("  </Settings>");
            sb.AppendLine("  <Actions Context=\"Author\">");
            sb.AppendLine("    <Exec><Command>" + cmd + "</Command></Exec>");
            sb.AppendLine("  </Actions>");
            sb.AppendLine("</Task>");
            File.WriteAllText(xmlPath, sb.ToString(), Encoding.Unicode);

            string o;
            int c = RunProc("schtasks", "/create /tn " + TASK_PATH + " /xml \"" + xmlPath + "\" /f", out o);
            if (c != 0) { err = o; return false; }
            return true;
        }
        catch (Exception ex) { err = ex.Message; return false; }
        finally { try { if (File.Exists(xmlPath)) File.Delete(xmlPath); } catch { } }
    }

    static bool DeleteTask(out string err)
    {
        err = "";
        string o;
        int c = RunProc("schtasks", "/delete /tn " + TASK_PATH + " /f", out o);
        if (c != 0) { err = o; return false; }
        return true;
    }

    // ---------- 托盘图标 ----------
    static Icon LoadTrayIcon()
    {
        try
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            using (Stream s = asm.GetManifestResourceStream("app.ico"))
            {
                if (s != null) return new Icon(s, SystemInformation.SmallIconSize);
            }
        }
        catch { }
        try
        {
            Icon ico = Icon.ExtractAssociatedIcon(ExePath);
            if (ico != null) return new Icon(ico, SystemInformation.SmallIconSize);
        }
        catch { }
        return SystemIcons.Application;
    }

    static void AddTrayIcon()
    {
        if (trayIcon == null) trayIcon = LoadTrayIcon();
        NOTIFYICONDATA d = new NOTIFYICONDATA();
        d.cbSize = Marshal.SizeOf(typeof(NOTIFYICONDATA));
        d.hWnd = form.Handle;
        d.uID = 1;
        d.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
        d.uCallbackMessage = WM_TRAY;
        d.hIcon = trayIcon.Handle;
        d.szTip = "睡眠托盘 — 左键设置插电睡眠时间";
        bool ok = Shell_NotifyIcon(NIM_ADD, ref d);
        Log("NIM_ADD ok=" + ok);
    }

    static void RemoveTrayIcon()
    {
        NOTIFYICONDATA d = new NOTIFYICONDATA();
        d.cbSize = Marshal.SizeOf(typeof(NOTIFYICONDATA));
        d.hWnd = form.Handle;
        d.uID = 1;
        Shell_NotifyIcon(NIM_DELETE, ref d);
    }

    static void ShowBalloon(string msg, bool err)
    {
        NOTIFYICONDATA d = new NOTIFYICONDATA();
        d.cbSize = Marshal.SizeOf(typeof(NOTIFYICONDATA));
        d.hWnd = form.Handle;
        d.uID = 1;
        d.uFlags = NIF_INFO;
        d.szInfoTitle = "睡眠托盘";
        d.szInfo = msg;
        d.dwInfoFlags = err ? NIIF_ERROR : NIIF_INFO;
        d.uTimeoutOrVersion = 3000;
        Shell_NotifyIcon(NIM_MODIFY, ref d);
    }

    // ---------- 菜单 ----------
    static void RefreshUi(out int acSec, out int dcSec, out bool taskExists)
    {
        acSec = -1; dcSec = -1;
        TryReadPowerValues(out acSec, out dcSec);
        taskExists = TaskExists();

        string status = "插电：" + ((acSec >= 0) ? FormatDuration(acSec) : "读取失败");
        status += " · 电池：" + ((dcSec >= 0) ? FormatDuration(dcSec) : "读取失败") + "（只读）";
        itemStatus.Text = status;

        for (int i = 0; i < itemChoices.Length; i++)
            itemChoices[i].Checked = (acSec == SECS[i]);
        itemAutostart.Checked = taskExists;
    }

    static void BuildMenus()
    {
        // 左键菜单：睡眠时间
        leftMenu = new ContextMenuStrip();
        leftMenu.ShowImageMargin = false;
        leftMenu.Opening += delegate
        {
            try { int ac, dc; bool t; RefreshUi(out ac, out dc, out t); } catch { }
        };
        itemStatus = new ToolStripMenuItem("插电：读取中…");
        itemStatus.Enabled = false;
        leftMenu.Items.Add(itemStatus);
        leftMenu.Items.Add(new ToolStripSeparator());

        itemChoices = new ToolStripMenuItem[SECS.Length];
        for (int i = 0; i < SECS.Length; i++)
        {
            int sec = SECS[i];
            ToolStripMenuItem it = new ToolStripMenuItem(LABELS[i]);
            it.Click += delegate
            {
                string err;
                if (SetACValue(sec, out err))
                {
                    Log("set ac=" + sec + " ok");
                    ShowBalloon("已设置：插电 " + FormatDuration(sec) + " 后睡眠", false);
                }
                else
                {
                    Log("set ac=" + sec + " failed: " + err);
                    ShowBalloon("设置失败：" + err, true);
                }
            };
            itemChoices[i] = it;
            leftMenu.Items.Add(it);
        }

        // 右键菜单：自启 / 电源设置 / 退出
        rightMenu = new ContextMenuStrip();
        rightMenu.ShowImageMargin = false;
        rightMenu.Opening += delegate
        {
            try { itemAutostart.Checked = TaskExists(); } catch { }
        };

        itemAutostart = new ToolStripMenuItem("开机自动启动");
        itemAutostart.Click += delegate
        {
            bool exists = TaskExists();
            string err;
            bool ok = exists ? DeleteTask(out err) : CreateTask(out err);
            if (!ok)
            {
                Log("autostart toggle failed: " + err);
                ShowBalloon("开关失败：" + err, true);
                return;
            }
            itemAutostart.Checked = !exists;
            Log("autostart -> " + (!exists));
            if (exists)
            {
                // 关闭自启 = 本程序不该存在：提示后退出
                ShowBalloon("已关闭开机自启，程序即将退出", false);
                System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
                t.Interval = 1500;
                t.Tick += delegate { t.Stop(); ExitApp(); };
                t.Start();
            }
            else
            {
                ShowBalloon("已开启开机自启（登录时自动运行）", false);
            }
        };
        rightMenu.Items.Add(itemAutostart);

        ToolStripMenuItem mOpen = new ToolStripMenuItem("打开 Windows 电源设置");
        mOpen.Click += delegate { try { Process.Start("ms-settings:power"); } catch { } };
        rightMenu.Items.Add(mOpen);

        rightMenu.Items.Add(new ToolStripSeparator());
        ToolStripMenuItem mExit = new ToolStripMenuItem("退出");
        mExit.Click += delegate { ExitApp(); };
        rightMenu.Items.Add(mExit);
    }

    static void ShowMenu(ContextMenuStrip m)
    {
        // 延迟到当前消息处理完再弹菜单，避免菜单被同一次点击立刻关掉
        form.BeginInvoke((MethodInvoker)delegate
        {
            try
            {
                if (m.Visible) { m.Close(); return; }
                m.Show(Cursor.Position);
            }
            catch (Exception ex) { Log("menu show failed: " + ex.Message); }
        });
    }

    static void ExitApp()
    {
        try { RemoveTrayIcon(); } catch { }
        try { if (trayIcon != null) { trayIcon.Dispose(); trayIcon = null; } } catch { }
        Log("exit");
        Application.Exit();
    }

    // ---------- 隐藏窗口 ----------
    class TrayForm : Form
    {
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_TRAY)
            {
                int lp = m.LParam.ToInt32();
                Log("tray msg lParam=0x" + lp.ToString("X4"));
                if (lp == WM_LBUTTONUP) ShowMenu(leftMenu);
                else if (lp == WM_RBUTTONUP) ShowMenu(rightMenu);
                return;
            }
            if (m.Msg == WM_PING)
            {
                Log("ping received");
                return;
            }
            if (taskbarCreatedMsg != 0 && (uint)m.Msg == taskbarCreatedMsg)
            {
                Log("taskbar created, re-add icon");
                AddTrayIcon();
                return;
            }
            base.WndProc(ref m);
        }
    }

    // ---------- 自检 ----------
    static int CheckMode()
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        bool isAdmin = IsUserAnAdmin();
        string g = GetActiveSchemeGuid();
        int ac = -1, dc = -1;
        bool readOk = TryReadPowerValues(out ac, out dc);
        bool task = TaskExists();
        Console.WriteLine("admin=" + isAdmin);
        Console.WriteLine("scheme=" + (g ?? "N/A"));
        Console.WriteLine("read_ok=" + readOk);
        Console.WriteLine("ac_seconds=" + ac);
        Console.WriteLine("dc_seconds=" + dc);
        Console.WriteLine("autostart_task=" + task);
        if (isAdmin && ac >= 0)
        {
            string err;
            bool ok = SetACValue(ac, out err);
            Console.WriteLine("writeback_same_value_ok=" + ok);
            Console.WriteLine("writeback_err=" + (ok ? "" : err));
        }
        return 0;
    }

    // ---------- 入口 ----------
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "-check") return CheckMode();

        // 非管理员 → 提权重启（首次 UAC 一次；之后开机由计划任务拉起，已是管理员）
        if (!IsUserAnAdmin())
        {
            IntPtr r = ShellExecute(IntPtr.Zero, "runas", ExePath, "", null, 1);
            if ((int)r <= 32)
                MessageBox.Show("需要管理员权限才能修改电源设置。\n本次未授予，程序未启动。",
                    "睡眠托盘", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 0;
        }

        bool first;
        using (Mutex m = new Mutex(true, "SleepTrayPower.SingleInstance", out first))
        {
            if (!first) return 0;
            try
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Log("start");

                form = new TrayForm();
                form.Text = "SleepTrayHiddenWindow";   // 便于外部定位（排障用）
                form.ShowInTaskbar = false;
                form.FormBorderStyle = FormBorderStyle.None;
                // 不调用 Show()：访问 Handle 即创建不可见窗口，用于接收托盘消息
                IntPtr formHandle = form.Handle;

                // 放行托盘消息（管理员进程默认收不到 explorer 发来的 WM_USER 消息）
                taskbarCreatedMsg = RegisterWindowMessage("TaskbarCreated");
                ChangeWindowMessageFilterEx(formHandle, (uint)WM_TRAY, MSGFLT_ALLOW, IntPtr.Zero);
                ChangeWindowMessageFilterEx(formHandle, (uint)WM_PING, MSGFLT_ALLOW, IntPtr.Zero);
                if (taskbarCreatedMsg != 0)
                    ChangeWindowMessageFilterEx(formHandle, taskbarCreatedMsg, MSGFLT_ALLOW, IntPtr.Zero);

                BuildMenus();
                AddTrayIcon();

                Application.Run();
            }
            catch (Exception ex)
            {
                Log("fatal: " + ex);
                try { MessageBox.Show("运行出错：\n" + ex.Message, "睡眠托盘"); } catch { }
            }
            return 0;
        }
    }
}
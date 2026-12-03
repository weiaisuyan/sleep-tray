// sleep-tray.cs — 系统睡眠设置托盘工具（笔记本专用）
// 功能：
//   左键单击托盘图标 → 弹出菜单，单选「插电时多久后睡眠」（从不/15m/30m/1h/2h/3h/5h）
//   右键单击 → 菜单（开机自启开关、打开电源设置、退出）
// 机制：
//   通过 powercfg /setacvalueindex 修改当前电源方案的 AC（交流/插电）睡眠超时，
//   与 Windows「设置 > 系统 > 电源」显示的是同一个值。电池（DC）值只读不改。
//   开机自启 = 计划任务 \SleepTrayPower（登录时触发、最高权限），关闭自启即删除任务。
//   启动时若非管理员则自动提权重启（仅首次弹一次 UAC，之后始终零弹窗）。
// 编译（C# 5 语法，系统自带 csc，无需任何 SDK）：
//   C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:winexe /optimize+ /out:sleep-tray.exe sleep-tray.cs

using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

static class SleepTray
{
    // ---------- P/Invoke ----------
    [DllImport("shell32.dll")]
    static extern bool IsUserAnAdmin();
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr ShellExecute(IntPtr hwnd, string lpOperation, string lpFile, string lpParameters, string lpDirectory, int nShowCmd);
    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr hIcon);

    const string TASK_NAME = "SleepTrayPower";
    const string TASK_PATH = @"\SleepTrayPower";
    const string SUB_SLEEP = "238c9fa8-0aad-41ed-83f4-97be242c8f20";   // 睡眠
    const string STANDBYIDLE = "29f6c1db-86da-48c5-9fdb-f2b67b1f44da"; // 睡眠超时（STANDBYIDLE）
    static readonly string REG_POWER = @"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes";

    static readonly int[] SECS = { 0, 900, 1800, 3600, 7200, 10800, 18000 }; // 从不/15m/30m/1h/2h/3h/5h
    static readonly string[] LABELS = { "从不", "15 分钟", "30 分钟", "1 小时", "2 小时", "3 小时", "5 小时" };

    static string ExePath { get { return Application.ExecutablePath; } }
    static NotifyIcon notifyIcon;
    static ContextMenuStrip menu;
    static ToolStripMenuItem itemStatus;
    static ToolStripMenuItem itemAutostart;
    static ToolStripMenuItem[] itemChoices;

    // ---------- 进程执行辅助 ----------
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

    // ---------- powercfg 读写 ----------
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
        // 首选：解析 powercfg /query 的生效值
        // 输出依次为：最小值 / 最大值 / 增量 / 当前交流值 / 当前直流值 —— 取最后两个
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
        // 回退：注册表用户层覆盖（DC 可能缺省，取不到就保持 -1 = 未知）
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
        if (c1 != 0 || c2 != 0)
        {
            err = o1 + " " + o2;
            return false;
        }
        return true;
    }

    static string FormatDuration(int sec)
    {
        if (sec <= 0) return "从不";
        for (int i = 0; i < SECS.Length; i++)
            if (SECS[i] == sec) return LABELS[i];
        if (sec % 3600 == 0) return (sec / 3600) + " 小时";
        if (sec % 60 == 0) return (sec / 60) + " 分钟";
        return sec + " 秒";
    }

    // ---------- 计划任务：开机自启 ----------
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
        // 用 XML 注册任务：schtasks 命令行版默认「电池模式禁用/停止」+ 72h 执行时限（3 天后杀托盘），
        // 笔记本上不可接受。XML 显式关闭这两项。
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
        catch (Exception ex)
        {
            err = ex.Message;
            return false;
        }
        finally
        {
            try { if (File.Exists(xmlPath)) File.Delete(xmlPath); } catch { }
        }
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
    static Icon BuildIcon()
    {
        using (Bitmap bmp = new Bitmap(32, 32))
        {
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                Color bg = Color.FromArgb(36, 40, 59);      // 深蓝表面
                Color moon = Color.FromArgb(255, 214, 140); // 暖黄月亮
                using (SolidBrush b = new SolidBrush(bg))
                    g.FillEllipse(b, 0, 0, 32, 32);
                using (SolidBrush b = new SolidBrush(moon))
                    g.FillEllipse(b, 6, 6, 20, 20);         // 满月
                using (SolidBrush b = new SolidBrush(bg))
                    g.FillEllipse(b, 11, 2, 21, 21);        // 偏移覆盖 → 月牙
            }
            IntPtr hicon = bmp.GetHicon();
            using (Icon tmp = Icon.FromHandle(hicon))
            {
                Icon ico = (Icon)tmp.Clone();
                DestroyIcon(hicon);
                return ico;
            }
        }
    }

    static void ApplyCheckmarks(int acSec, bool taskExists)
    {
        bool match = false;
        for (int i = 0; i < itemChoices.Length; i++)
        {
            bool chk = (acSec == SECS[i]);
            itemChoices[i].Checked = chk;
            if (chk) match = true;
        }
        if (!match && acSec >= 0)
        {
            // 当前值不在预设里：额外显示一个灰勾选项
            if (itemChoices.Length > 0) itemChoices[itemChoices.Length - 1].Checked = false;
            itemStatus.Text = "插电：" + FormatDuration(acSec) + "（非预设值） · 电池：只读";
        }
        itemAutostart.Checked = taskExists;
    }

    static void RefreshUi(out int acSec, out int dcSec, out bool taskExists)
    {
        acSec = -1; dcSec = -1;
        TryReadPowerValues(out acSec, out dcSec);
        taskExists = TaskExists();

        string status = "插电：";
        status += (acSec >= 0) ? FormatDuration(acSec) : "读取失败";
        status += " · 电池：";
        status += (dcSec >= 0) ? FormatDuration(dcSec) : "读取失败";
        status += "（只读）";
        itemStatus.Text = status;
        ApplyCheckmarks(acSec, taskExists);
    }

    static void ShowBalloon(string msg, bool err)
    {
        notifyIcon.ShowBalloonTip(2500, err ? "睡眠托盘" : "睡眠托盘", msg,
            err ? ToolTipIcon.Error : ToolTipIcon.Info);
    }

    // ---------- 菜单 ----------
    static void BuildMenu()
    {
        menu = new ContextMenuStrip();
        menu.Opening += delegate(object s, System.ComponentModel.CancelEventArgs e)
        {
            int ac, dc; bool t;
            RefreshUi(out ac, out dc, out t);
        };

        itemStatus = new ToolStripMenuItem("插电：读取中…");
        itemStatus.Enabled = false;
        menu.Items.Add(itemStatus);
        menu.Items.Add(new ToolStripSeparator());

        itemChoices = new ToolStripMenuItem[SECS.Length];
        for (int i = 0; i < SECS.Length; i++)
        {
            int sec = SECS[i];
            ToolStripMenuItem it = new ToolStripMenuItem(LABELS[i]);
            it.Tag = sec;
            int idx = i; // 闭包变量
            it.Click += delegate(object s, EventArgs e)
            {
                string err;
                if (SetACValue((int)it.Tag, out err))
                {
                    int ac, dc; bool t;
                    TryReadPowerValues(out ac, out dc);
                    RefreshUi(out ac, out dc, out t);
                    ShowBalloon("已设置：插电 " + FormatDuration((int)it.Tag) + " 后睡眠", false);
                }
                else
                {
                    ShowBalloon("设置失败：\n" + err, true);
                }
            };
            itemChoices[i] = it;
            menu.Items.Add(it);
        }

        menu.Items.Add(new ToolStripSeparator());

        itemAutostart = new ToolStripMenuItem("开机自动启动");
        itemAutostart.CheckOnClick = false;
        itemAutostart.Click += delegate(object s, EventArgs e)
        {
            bool exists = TaskExists();
            string err;
            bool ok;
            if (exists)
                ok = DeleteTask(out err);
            else
                ok = CreateTask(out err);
            if (ok)
            {
                itemAutostart.Checked = !exists;
                ShowBalloon(exists ? "已关闭开机自启，下次登录将不再出现" : "已开启开机自启（登录时自动运行）", false);
            }
            else
            {
                ShowBalloon("开关失败：\n" + err, true);
            }
        };
        menu.Items.Add(itemAutostart);

        ToolStripMenuItem mOpen = new ToolStripMenuItem("打开 Windows 电源设置");
        mOpen.Click += delegate(object s, EventArgs e) { Process.Start("ms-settings:power"); };
        menu.Items.Add(mOpen);

        menu.Items.Add(new ToolStripSeparator());
        ToolStripMenuItem mExit = new ToolStripMenuItem("退出");
        mExit.Click += delegate(object s, EventArgs e)
        {
            notifyIcon.Visible = false;
            notifyIcon.Dispose();
            Application.Exit();
        };
        menu.Items.Add(mExit);
    }

    // ---------- 自检模式（无 UI，供远程验证） ----------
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
        if (isAdmin)
        {
            // 幂等写回验证：把 AC 写回当前值，行为零变化，只验权限通道
            if (ac >= 0)
            {
                string err;
                bool ok = SetACValue(ac, out err);
                Console.WriteLine("writeback_same_value_ok=" + ok);
                Console.WriteLine("writeback_err=" + (ok ? "" : err));
            }
        }
        return 0;
    }

    // ---------- 入口 ----------
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "-check")
            return CheckMode();

        // 非管理员 → 提权重启（首次 UAC 一次；之后开机由计划任务拉起，已是管理员，零弹窗）
        // 注意：此判断必须在互斥锁之前，否则父进程未退出时提权子进程拿不到锁会直接退出
        if (!IsUserAnAdmin())
        {
            IntPtr r = ShellExecute(IntPtr.Zero, "runas", ExePath, "", null, 1);
            if ((int)r <= 32)
                MessageBox.Show("需要管理员权限才能修改电源设置。\n本次未授予，程序未启动。", "睡眠托盘",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 0;
        }

        // 单实例
        bool first;
        using (Mutex m = new Mutex(true, "SleepTrayPower.SingleInstance", out first))
        {
            if (!first) return 0;

            try
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                BuildMenu();

                notifyIcon = new NotifyIcon();
                notifyIcon.Icon = BuildIcon();
                notifyIcon.Text = "睡眠托盘 — 插电睡眠时间设置";
                notifyIcon.Visible = true;
                notifyIcon.MouseClick += delegate(object s, MouseEventArgs e)
                {
                    if (e.Button == MouseButtons.Left && e.Clicks == 1)
                        menu.Show(Control.MousePosition);
                };

                int ac0, dc0; bool t0;
                RefreshUi(out ac0, out dc0, out t0);

                Application.Run();
            }
            catch (Exception ex)
            {
                try { MessageBox.Show("运行出错：\n" + ex.Message, "睡眠托盘", MessageBoxButtons.OK, MessageBoxIcon.Error); } catch { }
            }
            return 0;
        }
    }
}
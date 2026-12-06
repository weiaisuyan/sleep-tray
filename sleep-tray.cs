// sleep-tray.cs — 睡眠托盘 v1.2.0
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
//      勾选创建任务；取消只删任务，本次继续运行，下次登录不再启动。
//
// v1.2.0 修复（2026-12-06）：
//   - 旧版用 ContextMenuStrip.Show(隐藏窗体, Cursor.Position)：该重载按“隐藏窗体的客户区坐标”
//     解释坐标，而隐藏窗体实际位于 (304,304)，菜单被整体偏移后又被屏幕边缘钳制到右下角。
//     现在改用 Shell_NotifyIconGetRect 取托盘图标的真实屏幕矩形，按任务栏方向锚定弹出。
//   - 旧版菜单弹出时进程不在前台，ContextMenuStrip 收不到外部点击，菜单不消失（左右菜单能同时残留）。
//     现在弹出层会激活自身，并额外挂 WH_MOUSE_LL 全局鼠标钩子：菜单外任意按下即关闭，
//     不依赖前台激活状态。再次点击托盘图标也会关闭菜单。
//   - 菜单改为自绘分层窗口（每像素 alpha）：圆角、投影、深浅色自适应系统主题、系统强调色。
//
// 编译（需 app.ico 与源码同目录）：
//   build.cmd
//   或 C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:winexe /optimize+
//      /win32icon:app.ico /win32manifest:app.manifest /resource:app.ico,app.ico
//      /out:sleep-tray.exe sleep-tray.cs

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("睡眠托盘")]
[assembly: AssemblyProduct("sleep-tray")]
[assembly: AssemblyDescription("笔记本插电睡眠时长托盘工具")]
[assembly: AssemblyVersion("1.2.0.0")]
[assembly: AssemblyFileVersion("1.2.0.0")]
[assembly: AssemblyInformationalVersion("1.2.0")]

static class SleepTray
{
    // ---------- 常量 ----------
    const string TASK_NAME = "SleepTrayPower";
    const string TASK_PATH = @"\SleepTrayPower";
    const string SUB_SLEEP = "238c9fa8-0aad-41ed-83f4-97be242c8f20";
    const string STANDBYIDLE = "29f6c1db-86da-48c5-9fdb-f2b67b1f44da";
    const string REG_POWER = @"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes";

    const int WM_USER = 0x0400;
    const int WM_TRAY = WM_USER + 1;   // 托盘回调消息（需放行，否则管理员进程收不到）
    const int WM_PING = WM_USER + 2;   // 自检用（外部投递，验证消息通道）
    const int WM_EXIT = WM_USER + 3;   // 外部要求退出（需放行）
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
    [DllImport("shell32.dll")]
    static extern int Shell_NotifyIconGetRect(ref NOTIFYICONIDENTIFIER identifier, out RECT rect);
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, uint msg, uint action, IntPtr p);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr hIcon);
    [DllImport("user32.dll")]
    static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);
    static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOACTIVATE = 0x0010;
    [DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow();
    [DllImport("kernel32.dll")]
    static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")]
    static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("user32.dll")]
    static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")]
    static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("gdi32.dll")]
    static extern IntPtr CreateCompatibleDC(IntPtr hDC);
    [DllImport("gdi32.dll")]
    static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")]
    static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);
    [DllImport("gdi32.dll")]
    static extern bool DeleteObject(IntPtr hObject);
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
        IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);
    [DllImport("gdi32.dll")]
    static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO bmi, uint usage,
        out IntPtr bits, IntPtr hSection, uint offset);
    [DllImport("kernel32.dll", EntryPoint = "RtlMoveMemory")]
    static extern void CopyMemory(IntPtr dest, IntPtr src, uint count);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr GetModuleHandle(string name);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);
    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")]
    static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")]
    static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extraInfo);
    [DllImport("user32.dll")]
    static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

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

    [StructLayout(LayoutKind.Sequential)]
    struct NOTIFYICONIDENTIFIER
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public Guid guidItem;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    struct POINT { public int X, Y; public POINT(int x, int y) { X = x; Y = y; } }

    [StructLayout(LayoutKind.Sequential)]
    struct SIZE { public int cx, cy; public SIZE(int x, int y) { cx = x; cy = y; } }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    // ---------- 状态 ----------
    static string ExePath { get { return Application.ExecutablePath; } }
    static TrayForm form;
    static Icon trayIcon;
    static bool trayAdded;
    static uint taskbarCreatedMsg;
    static int suppressTrayClickUntil;
    static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SleepTray", "events.log");

    static float DpiScale = 1f;
    static Font FTitle, FSub, FItem, FFooter;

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
        using (RegistryKey k = Registry.LocalMachine.OpenSubKey(keyPath))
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
        int acNow, dcNow;
        string tip = "睡眠托盘";
        if (TryReadPowerValues(out acNow, out dcNow) && acNow >= 0)
            tip += " · 插电 " + FormatDuration(acNow);
        tip += " · 左键单击设置";
        d.szTip = tip.Length > 127 ? tip.Substring(0, 127) : tip;
        bool ok = Shell_NotifyIcon(trayAdded ? NIM_MODIFY : NIM_ADD, ref d);
        if (!ok && trayAdded) ok = Shell_NotifyIcon(NIM_ADD, ref d);
        trayAdded = ok;
        Log((trayAdded ? "NIM_ADD/MODIFY ok" : "NIM_ADD failed"));
    }

    static void RemoveTrayIcon()
    {
        if (form == null || !trayAdded) return;
        NOTIFYICONDATA d = new NOTIFYICONDATA();
        d.cbSize = Marshal.SizeOf(typeof(NOTIFYICONDATA));
        d.hWnd = form.Handle;
        d.uID = 1;
        Shell_NotifyIcon(NIM_DELETE, ref d);
        trayAdded = false;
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

    static bool TryGetTrayIconRect(out Rectangle rect)
    {
        rect = Rectangle.Empty;
        if (form == null) return false;
        return TryGetTrayIconRect(form.Handle, 1, out rect);
    }

    static bool TryGetTrayIconRect(IntPtr hwnd, uint id, out Rectangle rect)
    {
        rect = Rectangle.Empty;
        try
        {
            NOTIFYICONIDENTIFIER nid = new NOTIFYICONIDENTIFIER();
            nid.cbSize = Marshal.SizeOf(typeof(NOTIFYICONIDENTIFIER));
            nid.hWnd = hwnd;
            nid.uID = id;
            RECT r;
            int hr = Shell_NotifyIconGetRect(ref nid, out r);
            if (hr == 0 && r.Right > r.Left && r.Bottom > r.Top)
            {
                rect = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
                return true;
            }
            Log("Shell_NotifyIconGetRect failed hr=0x" + hr.ToString("X8"));
        }
        catch (Exception ex) { Log("icon rect failed: " + ex.Message); }
        return false;
    }

    // ---------- DPI / 字体 ----------
    static void InitDpi()
    {
        try
        {
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
                DpiScale = g.DpiX / 96f;
            if (DpiScale < 1f) DpiScale = 1f;
        }
        catch { DpiScale = 1f; }
    }

    static int S(int px) { return (int)Math.Round(px * DpiScale); }
    static float Sf(float px) { return px * DpiScale; }

    static void InitFonts()
    {
        string fam = "Microsoft YaHei UI";
        if (FTitle != null) return;
        FTitle = new Font(fam, Sf(15f), FontStyle.Bold, GraphicsUnit.Pixel);
        FSub = new Font(fam, Sf(12f), FontStyle.Regular, GraphicsUnit.Pixel);
        FItem = new Font(fam, Sf(14f), FontStyle.Regular, GraphicsUnit.Pixel);
        FFooter = new Font(fam, Sf(11.5f), FontStyle.Regular, GraphicsUnit.Pixel);
    }

    // ---------- 主题 ----------
    class Theme
    {
        public bool Dark;
        public Color PanelTop, PanelBottom, Border, Text, Dim, Faint;
        public Color Hover, Pressed, Separator, Accent, AccentFill, AccentSoft, CheckText, RowBg;

        public static Theme Build(bool dark, Color accent)
        {
            Theme t = new Theme();
            t.Dark = dark;
            if (dark)
            {
                t.PanelTop = Color.FromArgb(0x26, 0x27, 0x2E);
                t.PanelBottom = Color.FromArgb(0x1F, 0x20, 0x26);
                t.Border = Color.FromArgb(58, 255, 255, 255);
                t.Text = Color.FromArgb(0xF2, 0xF3, 0xF5);
                t.Dim = Color.FromArgb(0x9D, 0xA1, 0xAA);
                t.Faint = Color.FromArgb(0x84, 0x88, 0x92);
                t.Hover = Color.FromArgb(24, 255, 255, 255);
                t.Pressed = Color.FromArgb(38, 255, 255, 255);
                t.Separator = Color.FromArgb(26, 255, 255, 255);
                t.RowBg = Color.FromArgb(0x22, 0x23, 0x29);
                t.Accent = Lighten(accent, 0.45);
                t.AccentFill = Lighten(accent, 0.16);
                t.AccentSoft = Blend(t.RowBg, t.Accent, 0.16);
                t.CheckText = Color.White;
            }
            else
            {
                t.PanelTop = Color.White;
                t.PanelBottom = Color.FromArgb(0xFA, 0xFA, 0xFB);
                t.Border = Color.FromArgb(0xE2, 0xE4, 0xE9);
                t.Text = Color.FromArgb(0x1D, 0x1E, 0x21);
                t.Dim = Color.FromArgb(0x69, 0x6D, 0x76);
                t.Faint = Color.FromArgb(0x7E, 0x82, 0x8C);
                t.Hover = Color.FromArgb(0xF1, 0xF2, 0xF5);
                t.Pressed = Color.FromArgb(0xE6, 0xE8, 0xED);
                t.Separator = Color.FromArgb(0xEC, 0xED, 0xF1);
                t.RowBg = Color.White;
                t.Accent = accent;
                t.AccentFill = accent;
                t.AccentSoft = Blend(Color.White, accent, 0.10);
                t.CheckText = Color.White;
            }
            return t;
        }
    }

    static Color Lighten(Color c, double amount)
    {
        return Color.FromArgb(c.A,
            (int)Math.Round(c.R + (255 - c.R) * amount),
            (int)Math.Round(c.G + (255 - c.G) * amount),
            (int)Math.Round(c.B + (255 - c.B) * amount));
    }

    static Color Blend(Color bg, Color fg, double amount)
    {
        return Color.FromArgb(
            (int)Math.Round(bg.R + (fg.R - bg.R) * amount),
            (int)Math.Round(bg.G + (fg.G - bg.G) * amount),
            (int)Math.Round(bg.B + (fg.B - bg.B) * amount));
    }

    static Color ReadSystemAccent()
    {
        try
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM"))
            {
                if (k != null)
                {
                    object v = k.GetValue("AccentColor");
                    if (v is int)
                    {
                        int abgr = (int)v;
                        int r = abgr & 0xFF, g = (abgr >> 8) & 0xFF, b = (abgr >> 16) & 0xFF;
                        if (r + g + b > 30) return Color.FromArgb(255, r, g, b);
                    }
                }
            }
        }
        catch { }
        return Color.FromArgb(0, 120, 212);
    }

    static Theme GetTheme()
    {
        bool dark = true;
        try
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
            {
                if (k != null)
                {
                    object v = k.GetValue("AppsUseLightTheme");
                    if (v is int) dark = ((int)v) == 0;
                }
            }
        }
        catch { }
        return Theme.Build(dark, ReadSystemAccent());
    }

    // ---------- 菜单模型 ----------
    enum MenuEntryKind { Item, Separator }
    enum MenuIcon { None, Power, Sliders, Exit }

    class MenuEntry
    {
        public MenuEntryKind Kind = MenuEntryKind.Item;
        public string Text;
        public bool Checked;
        public bool Enabled = true;
        public MenuIcon Icon = MenuIcon.None;
        public Action Click;
        public Rectangle Bounds;
    }

    class MenuModel
    {
        public string Title;
        public string Subtitle;
        public List<MenuEntry> Entries = new List<MenuEntry>();
        public string FooterLeft;
        public string FooterRight;
        public bool HasHeader { get { return Title != null; } }
        public bool HasFooter { get { return FooterLeft != null || FooterRight != null; } }
    }

    class MenuLayout
    {
        public int PanelW, PanelH;
        public Rectangle Header;
        public Rectangle Footer;
        public int FooterDividerY;
        public List<MenuEntry> Entries;

        public static MenuLayout Compute(MenuModel m)
        {
            MenuLayout L = new MenuLayout();
            L.PanelW = S(268);
            L.Entries = m.Entries;
            int y = 0;
            if (m.HasHeader)
            {
                L.Header = new Rectangle(0, 0, L.PanelW, S(60));
                y = S(60) + 1;
            }
            y += S(6);
            for (int i = 0; i < m.Entries.Count; i++)
            {
                MenuEntry e = m.Entries[i];
                if (e.Kind == MenuEntryKind.Separator)
                {
                    int sep = S(13);
                    e.Bounds = new Rectangle(S(8), y, L.PanelW - S(16), sep);
                    y += sep;
                }
                else
                {
                    int h = S(34);
                    e.Bounds = new Rectangle(S(8), y, L.PanelW - S(16), h);
                    y += h + S(4);
                }
            }
            if (m.Entries.Count > 0) y -= S(4);
            y += S(6);
            if (m.HasFooter)
            {
                L.FooterDividerY = y;
                y += 1;
                L.Footer = new Rectangle(0, y, L.PanelW, S(34));
                y += S(34);
                y += S(2);
            }
            L.PanelH = y;
            return L;
        }
    }

    // ---------- 菜单渲染 ----------
    static GraphicsPath RoundRect(Rectangle r, int radius)
    {
        GraphicsPath p = new GraphicsPath();
        int d = Math.Max(1, radius * 2);
        if (d > r.Width) d = r.Width;
        if (d > r.Height) d = r.Height;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    static void DrawText(Graphics g, string text, Font font, Color color,
        int x, int y, int w, int h, StringAlignment align)
    {
        if (string.IsNullOrEmpty(text) || w <= 0) return;
        using (StringFormat sf = (StringFormat)StringFormat.GenericTypographic.Clone())
        {
            sf.Alignment = align;
            sf.LineAlignment = StringAlignment.Center;
            sf.Trimming = StringTrimming.EllipsisCharacter;
            sf.FormatFlags |= StringFormatFlags.NoWrap;
            using (SolidBrush b = new SolidBrush(color))
                g.DrawString(text, font, b, new RectangleF(x, y, w, h), sf);
        }
    }

    static void DrawText(Graphics g, string text, Font font, Color color, int x, int y, int w, int h)
    {
        DrawText(g, text, font, color, x, y, w, h, StringAlignment.Near);
    }

    static void DrawHeaderIcon(Graphics g, Rectangle r)
    {
        using (GraphicsPath path = RoundRect(r, S(9)))
        using (LinearGradientBrush b = new LinearGradientBrush(r,
            Color.FromArgb(0x5B, 0x6B, 0xFF), Color.FromArgb(0x9A, 0x5C, 0xF6), 45f))
        {
            g.FillPath(b, path);
        }
        float cx = r.X + r.Width * 0.5f;
        float cy = r.Y + r.Height * 0.5f;
        float rad = r.Width * 0.235f;
        using (LinearGradientBrush bg = new LinearGradientBrush(r,
            Color.FromArgb(0x5B, 0x6B, 0xFF), Color.FromArgb(0x9A, 0x5C, 0xF6), 45f))
        {
            using (SolidBrush white = new SolidBrush(Color.FromArgb(245, 255, 255, 255)))
                g.FillEllipse(white, cx - rad, cy - rad, rad * 2, rad * 2);
            // 用同一渐变在同一位置重新填充“挖掉”的圆，得到平滑月牙
            g.FillEllipse(bg, cx - rad + rad * 0.60f, cy - rad - rad * 0.44f, rad * 2, rad * 2);
        }
        using (SolidBrush star = new SolidBrush(Color.FromArgb(190, 255, 255, 255)))
            g.FillEllipse(star, r.X + r.Width * 0.70f, r.Y + r.Height * 0.26f,
                Math.Max(1.5f, Sf(1.4f)), Math.Max(1.5f, Sf(1.4f)));
    }

    static void DrawCheck(Graphics g, Rectangle circle, Color fill, Color mark)
    {
        using (SolidBrush b = new SolidBrush(fill))
            g.FillEllipse(b, circle);
        float d = circle.Width;
        PointF p1 = new PointF(circle.X + d * 0.30f, circle.Y + d * 0.53f);
        PointF p2 = new PointF(circle.X + d * 0.44f, circle.Y + d * 0.67f);
        PointF p3 = new PointF(circle.X + d * 0.71f, circle.Y + d * 0.36f);
        using (Pen p = new Pen(mark, Math.Max(1.7f, d * 0.11f)))
        {
            p.StartCap = LineCap.Round;
            p.EndCap = LineCap.Round;
            p.LineJoin = LineJoin.Round;
            g.DrawLines(p, new PointF[] { p1, p2, p3 });
        }
    }

    static void DrawMenuIcon(Graphics g, MenuIcon icon, Rectangle b, Color color, Color fillBg)
    {
        using (Pen p = new Pen(color, Math.Max(1.5f, Sf(1.6f))))
        {
            p.StartCap = LineCap.Round;
            p.EndCap = LineCap.Round;
            p.LineJoin = LineJoin.Round;
            float cx = b.X + b.Width / 2f;
            float cy = b.Y + b.Height / 2f;
            if (icon == MenuIcon.Power)
            {
                g.DrawArc(p, b.X + Sf(2.5f), b.Y + Sf(2.5f), b.Width - Sf(5f), b.Height - Sf(5f), -60f, 300f);
                g.DrawLine(p, cx, b.Y + Sf(1.2f), cx, cy - Sf(0.8f));
            }
            else if (icon == MenuIcon.Sliders)
            {
                float x1 = b.X + Sf(2.2f), x2 = b.X + b.Width - Sf(2.2f);
                float y1 = b.Y + Sf(4.4f), y2 = b.Y + Sf(9f), y3 = b.Y + Sf(13.6f);
                g.DrawLine(p, x1, y1, x2, y1);
                g.DrawLine(p, x1, y2, x2, y2);
                g.DrawLine(p, x1, y3, x2, y3);
                float kr = Sf(2.1f);
                using (SolidBrush fb = new SolidBrush(fillBg))
                {
                    g.FillEllipse(fb, x2 - Sf(5f) - kr, y1 - kr, kr * 2, kr * 2);
                    g.FillEllipse(fb, x1 + Sf(4.2f) - kr, y2 - kr, kr * 2, kr * 2);
                    g.FillEllipse(fb, x2 - Sf(8f) - kr, y3 - kr, kr * 2, kr * 2);
                }
                g.DrawEllipse(p, x2 - Sf(5f) - kr, y1 - kr, kr * 2, kr * 2);
                g.DrawEllipse(p, x1 + Sf(4.2f) - kr, y2 - kr, kr * 2, kr * 2);
                g.DrawEllipse(p, x2 - Sf(8f) - kr, y3 - kr, kr * 2, kr * 2);
            }
            else if (icon == MenuIcon.Exit)
            {
                g.DrawLine(p, b.X + Sf(8.5f), b.Y + Sf(3f), b.X + Sf(3.2f), b.Y + Sf(3f));
                g.DrawLine(p, b.X + Sf(3.2f), b.Y + Sf(3f), b.X + Sf(3.2f), b.Y + Sf(15f));
                g.DrawLine(p, b.X + Sf(3.2f), b.Y + Sf(15f), b.X + Sf(8.5f), b.Y + Sf(15f));
                g.DrawLine(p, b.X + Sf(9f), cy, b.X + Sf(15.5f), cy);
                g.DrawLine(p, b.X + Sf(12.6f), cy - Sf(3f), b.X + Sf(15.5f), cy);
                g.DrawLine(p, b.X + Sf(12.6f), cy + Sf(3f), b.X + Sf(15.5f), cy);
            }
        }
    }

    // 阴影缓存（菜单尺寸固定，只生成一次）
    static readonly Dictionary<string, Bitmap> ShadowCache = new Dictionary<string, Bitmap>();
    static bool LayeredLogged;

    static Bitmap GetShadow(int w, int h, int panelW, int panelH, int pad, Theme t)
    {
        string key = w + "x" + h + "x" + panelW + "x" + panelH + "x" + pad + "x" + (t.Dark ? "d" : "l");
        Bitmap cached;
        if (ShadowCache.TryGetValue(key, out cached)) return cached;

        int radius = S(10);
        int offsetY = S(4);
        int blur = Math.Max(2, S(11) / 3);
        int count = w * h;
        byte[] a = new byte[count];
        byte[] tmp = new byte[count];

        using (Bitmap mask = new Bitmap(w, h, PixelFormat.Format32bppArgb))
        {
            using (Graphics g = Graphics.FromImage(mask))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (GraphicsPath gp = RoundRect(new Rectangle(pad, pad + offsetY, panelW, panelH), radius))
                using (SolidBrush b = new SolidBrush(Color.White))
                    g.FillPath(b, gp);
            }
            BitmapData bd = mask.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly,
                PixelFormat.Format32bppArgb);
            try
            {
                byte[] row = new byte[bd.Stride];
                for (int y = 0; y < h; y++)
                {
                    Marshal.Copy(IntPtr.Add(bd.Scan0, y * bd.Stride), row, 0, bd.Stride);
                    int o = y * w;
                    for (int x = 0; x < w; x++) a[o + x] = row[x * 4 + 3];
                }
            }
            finally { mask.UnlockBits(bd); }
        }

        BoxBlurH(a, tmp, w, h, blur);
        BoxBlurV(tmp, a, w, h, blur);
        BoxBlurH(a, tmp, w, h, blur);
        BoxBlurV(tmp, a, w, h, blur);

        Bitmap shadow = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        BitmapData od = shadow.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly,
            PixelFormat.Format32bppPArgb);
        try
        {
            byte[] orow = new byte[od.Stride];
            for (int y = 0; y < h; y++)
            {
                int o = y * w;
                for (int x = 0; x < w; x++)
                {
                    // 黑阴影：预乘 RGB 全 0，只写 alpha
                    orow[x * 4 + 3] = (byte)(a[o + x] * 0.52f);
                }
                Marshal.Copy(orow, 0, IntPtr.Add(od.Scan0, y * od.Stride), od.Stride);
            }
        }
        finally { shadow.UnlockBits(od); }

        ShadowCache[key] = shadow;
        return shadow;
    }

    static int Clamp(int v, int lo, int hi)
    {
        if (v < lo) return lo;
        if (v > hi) return hi;
        return v;
    }

    static void BoxBlurH(byte[] src, byte[] dst, int w, int h, int r)
    {
        int span = r * 2 + 1;
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            int sum = 0;
            for (int i = -r; i <= r; i++) sum += src[row + Clamp(i, 0, w - 1)];
            for (int x = 0; x < w; x++)
            {
                dst[row + x] = (byte)(sum / span);
                sum += src[row + Clamp(x + r + 1, 0, w - 1)];
                sum -= src[row + Clamp(x - r, 0, w - 1)];
            }
        }
    }

    static void BoxBlurV(byte[] src, byte[] dst, int w, int h, int r)
    {
        int span = r * 2 + 1;
        for (int x = 0; x < w; x++)
        {
            int sum = 0;
            for (int i = -r; i <= r; i++) sum += src[Clamp(i, 0, h - 1) * w + x];
            for (int y = 0; y < h; y++)
            {
                dst[y * w + x] = (byte)(sum / span);
                sum += src[Clamp(y + r + 1, 0, h - 1) * w + x];
                sum -= src[Clamp(y - r, 0, h - 1) * w + x];
            }
        }
    }

    static Bitmap RenderMenu(MenuModel model, MenuLayout layout, Theme t, int hover, int pressed, int pad)
    {
        int w = layout.PanelW + pad * 2;
        int h = layout.PanelH + pad * 2;
        Bitmap bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);

            Bitmap shadow = GetShadow(w, h, layout.PanelW, layout.PanelH, pad, t);
            g.DrawImageUnscaled(shadow, 0, 0);

            Rectangle panel = new Rectangle(pad, pad, layout.PanelW, layout.PanelH);
            using (GraphicsPath path = RoundRect(panel, S(10)))
            using (LinearGradientBrush bg = new LinearGradientBrush(
                panel, t.PanelTop, t.PanelBottom, 90f))
            {
                g.FillPath(bg, path);
                using (Pen pen = new Pen(t.Border, 1f)) g.DrawPath(pen, path);
            }

            int px = pad, py = pad;

            if (model.HasHeader)
            {
                DrawHeaderIcon(g, new Rectangle(px + S(16), py + S(13), S(34), S(34)));
                DrawText(g, model.Title, FTitle, t.Text,
                    px + S(60), py + S(8), layout.PanelW - S(76), S(26));
                DrawText(g, model.Subtitle, FSub, t.Dim,
                    px + S(60), py + S(32), layout.PanelW - S(76), S(20));
                using (Pen line = new Pen(t.Separator, 1f))
                    g.DrawLine(line, px + S(14), py + S(60), px + layout.PanelW - S(14), py + S(60));
            }

            for (int i = 0; i < model.Entries.Count; i++)
            {
                MenuEntry e = model.Entries[i];
                Rectangle r = e.Bounds;
                r.Offset(px, py);
                if (e.Kind == MenuEntryKind.Separator)
                {
                    int ly = r.Y + r.Height / 2;
                    using (Pen line = new Pen(t.Separator, 1f))
                        g.DrawLine(line, px + S(14), ly, px + layout.PanelW - S(14), ly);
                    continue;
                }

                bool isHover = (i == hover && e.Enabled);
                bool isPressed = (i == pressed && e.Enabled);
                if (e.Checked)
                {
                    using (GraphicsPath rp = RoundRect(r, S(7)))
                    using (SolidBrush b = new SolidBrush(t.AccentSoft)) g.FillPath(b, rp);
                }
                if (isPressed)
                {
                    using (GraphicsPath rp = RoundRect(r, S(7)))
                    using (SolidBrush b = new SolidBrush(t.Pressed)) g.FillPath(b, rp);
                }
                else if (isHover)
                {
                    using (GraphicsPath rp = RoundRect(r, S(7)))
                    using (SolidBrush b = new SolidBrush(t.Hover)) g.FillPath(b, rp);
                }

                int textX = r.X + S(12);
                if (e.Icon != MenuIcon.None)
                {
                    DrawMenuIcon(g, e.Icon, new Rectangle(r.X + S(10), r.Y + (r.Height - S(18)) / 2, S(18), S(18)),
                        t.Dim, e.Checked ? t.AccentSoft : t.RowBg);
                    textX = r.X + S(38);
                }

                Rectangle checkRect = Rectangle.Empty;
                int textRight = r.Right - S(12);
                if (e.Checked)
                {
                    int d = S(18);
                    checkRect = new Rectangle(r.Right - S(10) - d, r.Y + (r.Height - d) / 2, d, d);
                    textRight = checkRect.X - S(8);
                }
                DrawText(g, e.Text, FItem, e.Enabled ? t.Text : t.Faint,
                    textX, r.Y, textRight - textX, r.Height);
                if (e.Checked) DrawCheck(g, checkRect, t.AccentFill, t.CheckText);
            }

            if (model.HasFooter)
            {
                using (Pen line = new Pen(t.Separator, 1f))
                    g.DrawLine(line, px + S(14), py + layout.FooterDividerY,
                        px + layout.PanelW - S(14), py + layout.FooterDividerY);
                int fy = py + layout.Footer.Y;
                int fh = layout.Footer.Height;
                DrawText(g, model.FooterLeft, FFooter, t.Faint,
                    px + S(18), fy, layout.PanelW - S(120), fh);
                DrawText(g, model.FooterRight, FFooter, t.Faint,
                    px + layout.PanelW - S(110) - S(18), fy, S(110), fh, StringAlignment.Far);
            }
        }
        return bmp;
    }

    // ---------- 弹出层 ----------
    class MenuPopup : Form
    {
        public static MenuPopup Current;
        static IntPtr mouseHook;
        static HookProc mouseHookProc;
        delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);
        [DllImport("user32.dll")]
        static extern bool UnhookWindowsHookEx(IntPtr hhk);
        [DllImport("user32.dll")]
        static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        readonly MenuModel model;
        readonly MenuLayout layout;
        readonly Theme theme;
        readonly int pad;
        readonly Rectangle iconRect;
        int hover = -1, pressed = -1;
        bool closing;
        bool wasActivated;
        int activatedAt;

        public MenuPopup(MenuModel model, Rectangle trayIconRect)
        {
            this.model = model;
            this.iconRect = trayIconRect;
            this.theme = GetTheme();
            this.layout = MenuLayout.Compute(model);
            this.pad = S(24);

            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            ClientSize = new Size(layout.PanelW + pad * 2, layout.PanelH + pad * 2);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer, true);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x00000080;   // WS_EX_TOOLWINDOW
                cp.ExStyle |= 0x00080000;   // WS_EX_LAYERED
                return cp;
            }
        }

        protected override bool ShowWithoutActivation
        {
            get { return false; }
        }

        public void ShowAt(Point contentTopLeft)
        {
            Location = new Point(contentTopLeft.X - pad, contentTopLeft.Y - pad);
            Current = this;
            IntPtr h = Handle;          // 先建窗再渲染，避免闪黑
            Render();
            Show();
            SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);   // 抬到置顶带最上层，保证可点
            ForceForeground(Handle);
            Activate();
            Render();                   // Show 后再提交一次，确保分层表面生效
            InstallMouseHook();
            Log("menu shown at " + contentTopLeft.X + "," + contentTopLeft.Y
                + " panel=" + layout.PanelW + "x" + layout.PanelH);
        }

        // 计划任务拉起的进程不在前台，SetForegroundWindow 会被前台锁拒绝；
        // 短暂 AttachThreadInput 到前台线程以取得菜单焦点（菜单交互的标准做法）。
        static void ForceForeground(IntPtr hwnd)
        {
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg == hwnd) return;
                uint pid;
                uint fgThread = fg == IntPtr.Zero ? 0 : GetWindowThreadProcessId(fg, out pid);
                uint myThread = GetCurrentThreadId();
                bool attached = (fgThread != 0 && fgThread != myThread
                    && AttachThreadInput(myThread, fgThread, true));
                try { SetForegroundWindow(hwnd); }
                finally { if (attached) AttachThreadInput(myThread, fgThread, false); }
                Log("force foreground ok=" + (GetForegroundWindow() == hwnd));
            }
            catch (Exception ex) { Log("force foreground failed: " + ex.Message); }
        }

        void Render()
        {
            if (!IsHandleCreated) return;
            using (Bitmap bmp = RenderMenu(model, layout, theme, hover, pressed, pad))
                ApplyLayered(bmp);
        }

        void ApplyLayered(Bitmap bmp)
        {
            IntPtr screenDc = GetDC(IntPtr.Zero);
            IntPtr memDc = CreateCompatibleDC(screenDc);
            IntPtr hDib = IntPtr.Zero;
            IntPtr old = IntPtr.Zero;
            try
            {
                // 必须用 32bpp DIB（带 alpha）。Bitmap.GetHbitmap 生成的是 DDB，
                // alpha 会丢失，整个窗口会变成全透明（实测：窗口在前台却看不见）。
                BITMAPINFO bmi = new BITMAPINFO();
                bmi.bmiHeader.biSize = (uint)Marshal.SizeOf(typeof(BITMAPINFOHEADER));
                bmi.bmiHeader.biWidth = bmp.Width;
                bmi.bmiHeader.biHeight = -bmp.Height;   // top-down，与 Bitmap 行序一致
                bmi.bmiHeader.biPlanes = 1;
                bmi.bmiHeader.biBitCount = 32;
                bmi.bmiHeader.biCompression = 0;        // BI_RGB
                IntPtr bits;
                hDib = CreateDIBSection(screenDc, ref bmi, 0, out bits, IntPtr.Zero, 0);
                if (hDib == IntPtr.Zero || bits == IntPtr.Zero)
                {
                    Log("CreateDIBSection failed: " + Marshal.GetLastWin32Error());
                    return;
                }

                BitmapData bd = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height),
                    ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
                int centerPx = 0;
                try
                {
                    int dibStride = bmp.Width * 4;
                    for (int y = 0; y < bmp.Height; y++)
                        CopyMemory(IntPtr.Add(bits, y * dibStride),
                            IntPtr.Add(bd.Scan0, y * bd.Stride), (uint)dibStride);
                    int cx = bmp.Width / 2, cy = bmp.Height / 2;
                    centerPx = Marshal.ReadInt32(IntPtr.Add(bits, cy * dibStride + cx * 4));
                }
                finally { bmp.UnlockBits(bd); }

                old = SelectObject(memDc, hDib);
                POINT dst = new POINT(Left, Top);
                SIZE size = new SIZE(bmp.Width, bmp.Height);
                POINT src = new POINT(0, 0);
                BLENDFUNCTION blend = new BLENDFUNCTION();
                blend.BlendOp = 0;         // AC_SRC_OVER
                blend.BlendFlags = 0;
                blend.SourceConstantAlpha = 255;
                blend.AlphaFormat = 1;     // AC_SRC_ALPHA
                bool ok = UpdateLayeredWindow(Handle, screenDc, ref dst, ref size,
                    memDc, ref src, 0, ref blend, 2); // ULW_ALPHA
                if (!LayeredLogged)
                {
                    LayeredLogged = true;
                    Log("layered update ok=" + ok + " err=" + Marshal.GetLastWin32Error()
                        + " dib_center=0x" + centerPx.ToString("X8"));
                }
                if (!ok) Log("UpdateLayeredWindow failed: " + Marshal.GetLastWin32Error());
            }
            catch (Exception ex) { Log("layered draw failed: " + ex.Message); }
            finally
            {
                if (old != IntPtr.Zero) SelectObject(memDc, old);
                if (hDib != IntPtr.Zero) DeleteObject(hDib);
                DeleteDC(memDc);
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        protected override void OnPaintBackground(PaintEventArgs e) { }
        protected override void OnPaint(PaintEventArgs e) { }

        protected override void OnActivated(EventArgs e)
        {
            wasActivated = true;
            activatedAt = Environment.TickCount;
            base.OnActivated(e);
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            if (closing || !wasActivated) return;
            // 刚显示时可能被前台窗口立刻抢回焦点；450ms 内的失焦不算用户离开
            if (unchecked(Environment.TickCount - activatedAt) < 450) return;
            try { BeginInvoke((MethodInvoker)delegate { CloseMenu("deactivate"); }); } catch { }
        }

        const int WM_NCHITTEST = 0x0084;
        const int HTTRANSPARENT = -1;

        // 阴影区域不参与命中：点击落在圆角外的投影上时，交给下方窗口处理
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_NCHITTEST)
            {
                int lp = m.LParam.ToInt32();
                int sx = (short)(lp & 0xFFFF);
                int sy = (short)((lp >> 16) & 0xFFFF);
                Rectangle content = new Rectangle(Left + pad, Top + pad, layout.PanelW, layout.PanelH);
                if (!content.Contains(sx, sy))
                {
                    m.Result = (IntPtr)HTTRANSPARENT;
                    return;
                }
            }
            base.WndProc(ref m);
        }

        int HitTest(Point pt)
        {
            Point p = new Point(pt.X - pad, pt.Y - pad);
            for (int i = 0; i < model.Entries.Count; i++)
            {
                MenuEntry e = model.Entries[i];
                if (e.Kind == MenuEntryKind.Item && e.Enabled && e.Bounds.Contains(p)) return i;
            }
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int idx = HitTest(e.Location);
            if (idx != hover) { hover = idx; Render(); }
            base.OnMouseMove(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                pressed = HitTest(e.Location);
                Render();
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                int idx = HitTest(e.Location);
                bool act = (idx >= 0 && idx == pressed);
                pressed = -1;
                if (act) { ActivateEntry(idx); return; }
                Render();
            }
            base.OnMouseUp(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            if (hover != -1) { hover = -1; Render(); }
            base.OnMouseLeave(e);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape) { CloseMenu(); return true; }
            if (keyData == Keys.Down) { MoveHover(1); return true; }
            if (keyData == Keys.Up) { MoveHover(-1); return true; }
            if (keyData == Keys.Enter || keyData == Keys.Space)
            {
                if (hover >= 0) ActivateEntry(hover);
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        void MoveHover(int dir)
        {
            int n = model.Entries.Count;
            if (n == 0) return;
            int i = hover;
            for (int step = 0; step < n; step++)
            {
                i = (i + dir + n) % n;
                MenuEntry e = model.Entries[i];
                if (e.Kind == MenuEntryKind.Item && e.Enabled)
                {
                    hover = i;
                    Render();
                    return;
                }
            }
        }

        void ActivateEntry(int idx)
        {
            MenuEntry e = model.Entries[idx];
            if (e.Kind != MenuEntryKind.Item || !e.Enabled) return;
            Action action = e.Click;
            CloseMenu("menu action");
            if (action != null)
            {
                try { action(); }
                catch (Exception ex) { Log("menu action failed: " + ex); }
            }
        }

        public void CloseMenu() { CloseMenu("unspecified"); }

        public void CloseMenu(string reason)
        {
            if (closing) return;
            closing = true;
            Log("menu close: " + reason);
            UninstallMouseHook();
            if (Current == this) Current = null;
            try { Close(); } catch { }
        }

        void HandleOutsideMouse(Point screenPt)
        {
            Rectangle content = new Rectangle(Left + pad, Top + pad, layout.PanelW, layout.PanelH);
            if (content.Contains(screenPt)) return;
            bool onIcon = (iconRect.Width > 0 && iconRect.Height > 0 && iconRect.Contains(screenPt));
            if (onIcon) suppressTrayClickUntil = unchecked(Environment.TickCount + 800);
            if (!closing)
            {
                try { BeginInvoke((MethodInvoker)delegate { CloseMenu(onIcon ? "outside tray icon" : "outside click"); }); }
                catch { }
            }
        }

        static void InstallMouseHook()
        {
            if (mouseHook != IntPtr.Zero) return;
            mouseHookProc = new HookProc(MouseHookProc);
            mouseHook = SetWindowsHookEx(14, mouseHookProc, GetModuleHandle(null), 0); // WH_MOUSE_LL
            if (mouseHook == IntPtr.Zero) Log("mouse hook install failed: " + Marshal.GetLastWin32Error());
        }

        static void UninstallMouseHook()
        {
            if (mouseHook != IntPtr.Zero)
            {
                UnhookWindowsHookEx(mouseHook);
                mouseHook = IntPtr.Zero;
            }
        }

        static IntPtr MouseHookProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (nCode >= 0 && Current != null)
                {
                    int msg = wParam.ToInt32();
                    if (msg == 0x0201 || msg == 0x0204 || msg == 0x0207) // L/R/M 按下
                    {
                        MSLLHOOKSTRUCT info = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(
                            lParam, typeof(MSLLHOOKSTRUCT));
                        Current.HandleOutsideMouse(new Point(info.pt.X, info.pt.Y));
                    }
                }
            }
            catch { }
            return CallNextHookEx(mouseHook, nCode, wParam, lParam);
        }
    }

    // ---------- 菜单构建与动作 ----------
    static void ApplyAC(int sec)
    {
        string err;
        if (SetACValue(sec, out err))
        {
            Log("set ac=" + sec + " ok");
            AddTrayIcon();
            ShowBalloon("已设置：插电 " + FormatDuration(sec) + " 后睡眠", false);
        }
        else
        {
            Log("set ac=" + sec + " failed: " + err);
            ShowBalloon("设置失败：" + err, true);
        }
    }

    static void ToggleAutostart()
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
        Log("autostart -> " + (!exists));
        if (exists)
            ShowBalloon("已关闭开机自启：本次仍运行，下次登录不再启动", false);
        else
            ShowBalloon("已开启开机自启（登录时自动运行）", false);
    }

    static MenuModel BuildMainModel(int acSec, int dcSec)
    {
        MenuModel m = new MenuModel();
        m.Title = "睡眠";
        string acTxt = acSec >= 0 ? FormatDuration(acSec) : "读取失败";
        string dcTxt = dcSec >= 0 ? FormatDuration(dcSec) : "读取失败";
        m.Subtitle = "当前：插电 " + acTxt + " · 电池 " + dcTxt;
        for (int i = 0; i < SECS.Length; i++)
        {
            int sec = SECS[i];
            MenuEntry e = new MenuEntry();
            e.Text = LABELS[i];
            e.Checked = (acSec == sec);
            e.Click = delegate { ApplyAC(sec); };
            m.Entries.Add(e);
        }
        m.FooterLeft = "电池值只读";
        m.FooterRight = "选择即生效";
        return m;
    }

    static MenuModel BuildContextModel(bool autostart)
    {
        MenuModel m = new MenuModel();
        MenuEntry a = new MenuEntry();
        a.Text = "开机自动启动";
        a.Icon = MenuIcon.Power;
        a.Checked = autostart;
        a.Click = ToggleAutostart;
        m.Entries.Add(a);

        MenuEntry o = new MenuEntry();
        o.Text = "打开 Windows 电源设置";
        o.Icon = MenuIcon.Sliders;
        o.Click = delegate
        {
            try { Process.Start("ms-settings:powersleep"); }
            catch (Exception ex)
            {
                Log("open settings failed: " + ex.Message);
                ShowBalloon("无法打开 Windows 电源设置", true);
            }
        };
        m.Entries.Add(o);

        m.Entries.Add(new MenuEntry { Kind = MenuEntryKind.Separator });

        MenuEntry x = new MenuEntry();
        x.Text = "退出";
        x.Icon = MenuIcon.Exit;
        x.Click = ExitApp;
        m.Entries.Add(x);
        return m;
    }

    static bool TrayClickSuppressed()
    {
        if (suppressTrayClickUntil == 0) return false;
        bool suppressed = unchecked(Environment.TickCount - suppressTrayClickUntil) <= 0;
        suppressTrayClickUntil = 0;
        return suppressed;
    }

    static void OnTrayClick(bool rightButton)
    {
        if (TrayClickSuppressed())
        {
            Log("tray click suppressed (menu toggle)");
            return;
        }
        if (MenuPopup.Current != null)
        {
            MenuPopup.Current.CloseMenu("tray toggle");
            return;
        }
        if (rightButton)
        {
            bool taskExists = TaskExists();
            ShowPopup(BuildContextModel(taskExists));
        }
        else
        {
            int ac, dc;
            TryReadPowerValues(out ac, out dc);
            ShowPopup(BuildMainModel(ac, dc));
        }
    }

    static Point ComputeAnchor(Size content, Rectangle icon)
    {
        Screen scr = Screen.FromRectangle(icon);
        Rectangle bounds = scr.Bounds;
        Rectangle work = scr.WorkingArea;

        int dLeft = icon.Left - bounds.Left;
        int dRight = bounds.Right - icon.Right;
        int dTop = icon.Top - bounds.Top;
        int dBottom = bounds.Bottom - icon.Bottom;
        int min = Math.Min(Math.Min(dLeft, dRight), Math.Min(dTop, dBottom));
        int gap = S(6);

        int x, y;
        if (min == dBottom)
        {
            x = icon.Left + icon.Width / 2 - content.Width / 2;
            y = icon.Top - gap - content.Height;
        }
        else if (min == dTop)
        {
            x = icon.Left + icon.Width / 2 - content.Width / 2;
            y = icon.Bottom + gap;
        }
        else if (min == dLeft)
        {
            x = icon.Right + gap;
            y = icon.Top + icon.Height / 2 - content.Height / 2;
        }
        else
        {
            x = icon.Left - gap - content.Width;
            y = icon.Top + icon.Height / 2 - content.Height / 2;
        }

        x = Math.Max(work.Left + S(4), Math.Min(x, work.Right - content.Width - S(4)));
        y = Math.Max(work.Top + S(4), Math.Min(y, work.Bottom - content.Height - S(4)));
        return new Point(x, y);
    }

    static void ShowPopup(MenuModel model)
    {
        Rectangle iconRect;
        if (!TryGetTrayIconRect(out iconRect))
        {
            Point cur = Cursor.Position;
            iconRect = new Rectangle(cur.X - S(16), cur.Y - S(24), S(32), S(48));
            Log("icon rect unavailable, fallback to cursor");
        }
        MenuLayout layout = MenuLayout.Compute(model);
        Point at = ComputeAnchor(new Size(layout.PanelW, layout.PanelH), iconRect);
        MenuPopup popup = new MenuPopup(model, iconRect);
        popup.ShowAt(at);
    }

    static void ExitApp()
    {
        try
        {
            if (MenuPopup.Current != null) MenuPopup.Current.CloseMenu("exit");
        }
        catch { }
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
                if (lp == WM_LBUTTONUP) { OnTrayClick(false); return; }
                if (lp == WM_RBUTTONUP) { OnTrayClick(true); return; }
                return;
            }
            if (m.Msg == WM_PING)
            {
                Log("ping received");
                return;
            }
            if (m.Msg == WM_EXIT)
            {
                ExitApp();
                return;
            }
            if (taskbarCreatedMsg != 0 && (uint)m.Msg == taskbarCreatedMsg)
            {
                Log("taskbar created, re-add icon");
                trayAdded = false;
                AddTrayIcon();
                return;
            }
            base.WndProc(ref m);
        }
    }

    // ---------- UI 截图自检 ----------
    static void SaveMenuImage(MenuModel model, Theme theme, string path, bool compositeDesktop)
    {
        MenuLayout layout = MenuLayout.Compute(model);
        int pad = S(24);
        using (Bitmap bmp = RenderMenu(model, layout, theme, -1, -1, pad))
        {
            if (!compositeDesktop)
            {
                bmp.Save(path, ImageFormat.Png);
                return;
            }

            int sw = Screen.PrimaryScreen.Bounds.Width;
            int sh = Screen.PrimaryScreen.Bounds.Height;
            using (Bitmap canvas = new Bitmap(sw, sh, PixelFormat.Format32bppArgb))
            using (Graphics g = Graphics.FromImage(canvas))
            {
                bool dark = theme.Dark;
                Color top = dark ? Color.FromArgb(0x0E, 0x10, 0x15) : Color.FromArgb(0xEE, 0xF1, 0xF6);
                Color bottom = dark ? Color.FromArgb(0x1B, 0x1E, 0x27) : Color.FromArgb(0xDA, 0xE3, 0xEF);
                using (LinearGradientBrush bg = new LinearGradientBrush(
                    new Rectangle(0, 0, sw, sh), top, bottom, 90f))
                    g.FillRectangle(bg, 0, 0, sw, sh);

                int taskbarH = S(48);
                using (SolidBrush tb = new SolidBrush(
                    dark ? Color.FromArgb(0x1C, 0x1C, 0x1F) : Color.FromArgb(0xF4, 0xF4, 0xF6)))
                    g.FillRectangle(tb, 0, sh - taskbarH, sw, taskbarH);

                Rectangle iconRect;
                IntPtr live = FindSleepTrayWindow();
                if (live == IntPtr.Zero || !TryGetTrayIconRect(live, 1, out iconRect))
                    iconRect = new Rectangle(sw - S(96), sh - taskbarH, S(32), taskbarH);

                using (Icon ico = LoadTrayIcon())
                {
                    int isz = S(24);
                    g.DrawIcon(ico, new Rectangle(
                        iconRect.X + (iconRect.Width - isz) / 2,
                        iconRect.Y + (iconRect.Height - isz) / 2, isz, isz));
                }

                Point at = ComputeAnchor(new Size(layout.PanelW, layout.PanelH), iconRect);
                g.DrawImageUnscaled(bmp, at.X - pad, at.Y - pad);
                canvas.Save(path, ImageFormat.Png);
            }
        }
    }

    static int UiShotMode(string outDir)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        InitDpi();
        InitFonts();
        Directory.CreateDirectory(outDir);

        int ac, dc;
        TryReadPowerValues(out ac, out dc);
        bool task = TaskExists();
        MenuModel main = BuildMainModel(ac, dc);
        MenuModel ctx = BuildContextModel(task);
        Theme dark = Theme.Build(true, ReadSystemAccent());
        Theme light = Theme.Build(false, ReadSystemAccent());

        SaveMenuImage(main, dark, Path.Combine(outDir, "main_dark.png"), false);
        SaveMenuImage(main, light, Path.Combine(outDir, "main_light.png"), false);
        SaveMenuImage(ctx, dark, Path.Combine(outDir, "context_dark.png"), false);
        SaveMenuImage(ctx, light, Path.Combine(outDir, "context_light.png"), false);
        SaveMenuImage(main, dark, Path.Combine(outDir, "preview_dark.png"), true);
        SaveMenuImage(main, light, Path.Combine(outDir, "preview_light.png"), true);
        MenuLayout lmv = MenuLayout.Compute(main);
        using (Bitmap hov = RenderMenu(main, lmv, dark, 3, -1, S(24)))
            hov.Save(Path.Combine(outDir, "main_dark_hover.png"), ImageFormat.Png);

        MenuLayout lm = MenuLayout.Compute(main);
        MenuLayout lc = MenuLayout.Compute(ctx);
        StringBuilder diag = new StringBuilder();
        diag.AppendLine("dpi_scale=" + DpiScale);
        diag.AppendLine("screen=" + Screen.PrimaryScreen.Bounds.Width + "x" + Screen.PrimaryScreen.Bounds.Height);
        diag.AppendLine("main_panel=" + lm.PanelW + "x" + lm.PanelH);
        diag.AppendLine("context_panel=" + lc.PanelW + "x" + lc.PanelH);
        diag.AppendLine("theme_dark=" + dark.Dark);
        IntPtr live = FindSleepTrayWindow();
        diag.AppendLine("running_hwnd=" + live.ToInt64());
        Rectangle ir;
        if (live != IntPtr.Zero && TryGetTrayIconRect(live, 1, out ir))
        {
            diag.AppendLine("icon_rect=" + ir.Left + "," + ir.Top + "," + ir.Right + "," + ir.Bottom);
            Point am = ComputeAnchor(new Size(lm.PanelW, lm.PanelH), ir);
            Point ac2 = ComputeAnchor(new Size(lc.PanelW, lc.PanelH), ir);
            diag.AppendLine("main_anchor=" + am.X + "," + am.Y);
            diag.AppendLine("context_anchor=" + ac2.X + "," + ac2.Y);
        }
        File.WriteAllText(Path.Combine(outDir, "diag.txt"), diag.ToString(), Encoding.UTF8);
        Console.WriteLine(diag.ToString());
        Console.WriteLine("ui_shot_done=1");
        return 0;
    }

    static int AnchorCheckMode()
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        InitDpi();
        InitFonts();
        IntPtr live = FindSleepTrayWindow();
        Console.WriteLine("running_hwnd=" + live.ToInt64());
        if (live == IntPtr.Zero) return 1;
        Rectangle ir;
        if (!TryGetTrayIconRect(live, 1, out ir)) { Console.WriteLine("icon_rect=failed"); return 2; }
        Console.WriteLine("icon_rect=" + ir.Left + "," + ir.Top + "," + ir.Right + "," + ir.Bottom);
        MenuLayout lm = MenuLayout.Compute(BuildMainModel(0, 0));
        MenuLayout lc = MenuLayout.Compute(BuildContextModel(false));
        Point am = ComputeAnchor(new Size(lm.PanelW, lm.PanelH), ir);
        Point ac = ComputeAnchor(new Size(lc.PanelW, lc.PanelH), ir);
        Console.WriteLine("main_panel=" + lm.PanelW + "x" + lm.PanelH + " anchor=" + am.X + "," + am.Y);
        Console.WriteLine("context_panel=" + lc.PanelW + "x" + lc.PanelH + " anchor=" + ac.X + "," + ac.Y);
        return 0;
    }

    // ---------- 交互自检（真实鼠标事件） ----------
    static bool ClickAt(int x, int y)
    {
        SetCursorPos(x, y);
        Thread.Sleep(40);
        Point now = Cursor.Position;
        if (Math.Abs(now.X - x) > 4 || Math.Abs(now.Y - y) > 4)
            return false;   // 用户/远控正在控制鼠标：不要盲点其它窗口
        mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero); // LEFTDOWN
        Thread.Sleep(30);
        mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero); // LEFTUP
        return true;
    }

    // 同进程内直接投递鼠标消息（用于 -uitest，绕过 UIPI 与光标状态）
    static void ClickWindow(IntPtr hwnd, int clientX, int clientY)
    {
        IntPtr lp = (IntPtr)((clientY << 16) | (clientX & 0xFFFF));
        SendMessage(hwnd, 0x0201, (IntPtr)1, lp);   // WM_LBUTTONDOWN
        SendMessage(hwnd, 0x0202, IntPtr.Zero, lp); // WM_LBUTTONUP
    }

    static int UiTestMode()
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        InitDpi();
        InitFonts();
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Point oldCursor = Cursor.Position;

        MenuModel m = new MenuModel();
        m.Title = "睡眠";
        m.Subtitle = "UI 自检";
        bool itemClicked = false;
        for (int i = 0; i < 3; i++)
        {
            MenuEntry e = new MenuEntry();
            e.Text = "选项 " + (i + 1);
            e.Checked = (i == 1);
            if (i == 1) e.Click = delegate { itemClicked = true; };
            else e.Click = delegate { };
            m.Entries.Add(e);
        }

        Form dummy = new Form();
        dummy.Text = "SleepTray UITest";
        dummy.FormBorderStyle = FormBorderStyle.FixedSingle;
        dummy.StartPosition = FormStartPosition.Manual;
        dummy.Bounds = new Rectangle(S(80), S(80), S(280), S(140));
        bool opened = false, stayedInside = false, itemAction = false, closedOutside = false;
        try
        {
            dummy.Show();
            dummy.Activate();
            Application.DoEvents();

            Point at = new Point(S(700), S(300));
            MenuPopup p = new MenuPopup(m, Rectangle.Empty);
            p.ShowAt(at);
            for (int i = 0; i < 10; i++) { Application.DoEvents(); Thread.Sleep(40); }
            opened = (MenuPopup.Current == p);

            int pad = S(24);
            ClickWindow(p.Handle, pad + S(100), pad + S(20));   // 菜单内部（标题区）
            for (int i = 0; i < 8; i++) { Application.DoEvents(); Thread.Sleep(40); }
            stayedInside = (MenuPopup.Current == p);

            // 点第二个选项：应触发动作并关闭菜单
            MenuLayout ml = MenuLayout.Compute(m);
            MenuEntry e2 = m.Entries[1];
            ClickWindow(p.Handle,
                pad + e2.Bounds.X + e2.Bounds.Width / 2,
                pad + e2.Bounds.Y + e2.Bounds.Height / 2);
            for (int i = 0; i < 10; i++) { Application.DoEvents(); Thread.Sleep(40); }
            itemAction = (itemClicked && MenuPopup.Current == null);

            // 重新打开，点菜单外（自建窗口，安全）应关闭；光标被占用时跳过该步
            p = new MenuPopup(m, Rectangle.Empty);
            p.ShowAt(at);
            for (int i = 0; i < 10; i++) { Application.DoEvents(); Thread.Sleep(40); }
            Point dc = new Point(dummy.Left + dummy.Width / 2, dummy.Top + dummy.Height / 2);
            bool outsideClicked = ClickAt(dc.X, dc.Y);
            for (int i = 0; i < 10; i++) { Application.DoEvents(); Thread.Sleep(40); }
            closedOutside = outsideClicked ? (MenuPopup.Current == null) : true;
            if (!outsideClicked) Console.WriteLine("outside_skipped_cursor_busy=1");
        }
        catch (Exception ex)
        {
            Console.WriteLine("uitest_error=" + ex.Message);
        }
        finally
        {
            if (MenuPopup.Current != null) MenuPopup.Current.CloseMenu("uitest cleanup");
            try { dummy.Close(); dummy.Dispose(); } catch { }
            SetCursorPos(oldCursor.X, oldCursor.Y);
        }

        Console.WriteLine("opened=" + opened);
        Console.WriteLine("stayed_inside=" + stayedInside);
        Console.WriteLine("item_action=" + itemAction);
        Console.WriteLine("closed_outside=" + closedOutside);
        return (opened && stayedInside && itemAction && closedOutside) ? 0 : 2;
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
        Console.WriteLine("version=1.2.0");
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

    // ---------- 查找运行实例 ----------
    static IntPtr FindSleepTrayWindow()
    {
        IntPtr found = IntPtr.Zero;
        EnumWindowsProc cb = delegate(IntPtr h, IntPtr l)
        {
            StringBuilder sb = new StringBuilder(256);
            GetWindowText(h, sb, 256);
            if (sb.ToString() == "SleepTrayHiddenWindow")
            {
                uint pid;
                GetWindowThreadProcessId(h, out pid);
                try
                {
                    Process p = Process.GetProcessById((int)pid);
                    if (string.Equals(p.ProcessName, "sleep-tray", StringComparison.OrdinalIgnoreCase))
                    {
                        found = h;
                        return false;
                    }
                }
                catch { }
            }
            return true;
        };
        EnumWindows(cb, IntPtr.Zero);
        return found;
    }

    // 新版本启动时接管旧版本实例（部署/升级用）：发 WM_QUIT，等旧进程退出
    static bool TryTakeOverExisting(Mutex mutex)
    {
        IntPtr existing = FindSleepTrayWindow();
        if (existing == IntPtr.Zero) return mutex.WaitOne(1000);
        uint pid;
        uint tid = GetWindowThreadProcessId(existing, out pid);

        // 覆盖部署后，运行中进程的 MainModule 路径已指向新文件，读磁盘版本不可靠。
        // 可靠判据：进程启动时间早于当前 exe 的修改时间 → 跑的是旧构建。
        bool older = false;
        try
        {
            using (Process p = Process.GetProcessById((int)pid))
            {
                DateTime started = p.StartTime.ToUniversalTime();
                DateTime exeTime = File.GetLastWriteTimeUtc(ExePath);
                older = started < exeTime.AddSeconds(2);
                Log("existing instance pid=" + pid + " started=" + started.ToString("HH:mm:ss")
                    + " exe_mtime=" + exeTime.ToString("HH:mm:ss") + " older=" + older);
            }
        }
        catch (Exception ex)
        {
            Log("existing instance probe failed: " + ex.Message);
            return false;
        }
        if (!older) return false;   // 同一次构建：保持单实例，不打断

        Log("requesting old instance exit via WM_QUIT");
        bool posted = PostThreadMessage(tid, 0x0012, IntPtr.Zero, IntPtr.Zero);
        Log("post WM_QUIT=" + posted);
        if (!posted) return false;
        for (int i = 0; i < 80; i++)
        {
            try
            {
                if (mutex.WaitOne(100)) return true;
            }
            catch (AbandonedMutexException)
            {
                return true;   // 旧进程未释放就被结束：system 已把所有权交给本线程
            }
        }
        return false;
    }

    static int ExitMode()
    {
        IntPtr hwnd = FindSleepTrayWindow();
        if (hwnd == IntPtr.Zero)
        {
            Console.WriteLine("not_running");
            return 0;
        }
        uint pid;
        uint tid = GetWindowThreadProcessId(hwnd, out pid);
        bool ok = PostThreadMessage(tid, 0x0012, IntPtr.Zero, IntPtr.Zero); // WM_QUIT
        Console.WriteLine("posted_wm_quit=" + ok + " tid=" + tid);
        return ok ? 0 : 1;
    }

    // ---------- 入口 ----------
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length > 0)
        {
            if (args[0] == "-check") return CheckMode();
            if (args[0] == "-uishot" && args.Length > 1) return UiShotMode(args[1]);
            if (args[0] == "-anchorcheck") return AnchorCheckMode();
            if (args[0] == "-uitest") return UiTestMode();
            if (args[0] == "-exit") return ExitMode();
            if (args[0] == "-version") { Console.WriteLine("1.2.0"); return 0; }
        }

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
            if (!first)
            {
                // 部署/升级：旧版本还在跑时，先请它正常退出再接管；同版本则保持单实例
                if (!TryTakeOverExisting(m)) return 0;
            }
            try
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e)
                {
                    Log("ui exception: " + e.Exception);
                };
                Application.ApplicationExit += delegate
                {
                    try { RemoveTrayIcon(); } catch { }
                };

                InitDpi();
                InitFonts();
                Log("start v1.2.0 dpi=" + DpiScale);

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
                ChangeWindowMessageFilterEx(formHandle, (uint)WM_EXIT, MSGFLT_ALLOW, IntPtr.Zero);
                if (taskbarCreatedMsg != 0)
                    ChangeWindowMessageFilterEx(formHandle, taskbarCreatedMsg, MSGFLT_ALLOW, IntPtr.Zero);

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

// BatteryTray — Windows 托盘电量：上=鼠标(VK M3 HID 0xC2)，下=手柄(XInput)。
// 右键菜单仅：设置 / 重启软件 / 退出 / 开机自启动。
// 编译（Windows 自带 .NET Framework 4.8 的 csc，零依赖）：
//   %WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe /target:winexe /optimize+
//     /out:BatteryTray.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll Program.cs
// C# 5 语法（兼容旧 csc）。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

static class Program
{
    [STAThread]
    static void Main()
    {
        Application.EnableVisualStyles();
        Application.Run(new App());
    }
}

class App : ApplicationContext
{
    const string APP = "BatteryTray";

    NotifyIcon tray;
    ContextMenuStrip menu;
    Thread mouseThread;
    volatile bool stop;
    volatile bool wantReconnect;
    int mousePct = -1;   // -1 = 未知
    int padPct = -1;
    int interval = 60;   // 秒
    System.Windows.Forms.Timer uiTimer;
    System.Windows.Forms.Timer padTimer;
    IntPtr lastIcon = IntPtr.Zero;

    public App()
    {
        LoadCfg();
        tray = new NotifyIcon();
        tray.Visible = true;
        BuildMenu();
        RefreshIcon(true);

        uiTimer = new System.Windows.Forms.Timer();
        uiTimer.Interval = 1000;
        uiTimer.Tick += delegate { RefreshIcon(false); PromoteTray(); };
        uiTimer.Start();

        padTimer = new System.Windows.Forms.Timer();
        padTimer.Interval = 10000;
        padTimer.Tick += delegate { PollPad(); };
        padTimer.Start();
        PollPad();

        mouseThread = new Thread(MouseLoop);
        mouseThread.IsBackground = true;
        mouseThread.Start();
    }

    // 常驻显示：Win11 把第三方托盘图标收进溢出区，需在 NotifyIconSettings 中
    // 将本程序图标设为 IsPromoted=1（等同设置里的“其他系统托盘图标→始终显示”）。
    DateTime lastPromote = DateTime.MinValue;
    void PromoteTray()
    {
        if ((DateTime.Now - lastPromote).TotalSeconds < 60) return;
        lastPromote = DateTime.Now;
        try
        {
            using (RegistryKey root = Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings", true))
            {
                if (root == null) return;
                string self = Application.ExecutablePath;
                foreach (string name in root.GetSubKeyNames())
                {
                    try
                    {
                        using (RegistryKey k = root.OpenSubKey(name, true))
                        {
                            if (k == null) continue;
                            string ep = k.GetValue("ExecutablePath") as string;
                            if (ep != null && string.Equals(ep.Trim('"'), self, StringComparison.OrdinalIgnoreCase))
                                k.SetValue("IsPromoted", 1, RegistryValueKind.DWord);
                        }
                    }
                    catch { }
                }
            }
        }
        catch { }
    }

    // ---------- 托盘图标：两条电量 ----------
    static Color BarColor(int pct)
    {
        if (pct > 75) return Color.FromArgb(22, 163, 74);
        if (pct > 50) return Color.FromArgb(234, 179, 8);
        if (pct > 25) return Color.FromArgb(245, 158, 11);
        return Color.FromArgb(220, 38, 38);
    }

    void RefreshIcon(bool force)
    {
        if (!force && mousePct == shownM && padPct == shownP) return;
        shownM = mousePct; shownP = padPct;
        // 自动调节：1080p@100% 下长条 64px，随系统 DPI 等比缩放
        float s;
        using (Graphics m = Graphics.FromHwnd(IntPtr.Zero)) s = m.DpiX / 96f;
        int pad = (int)(4 * s), len = (int)(64 * s), bh = (int)(10 * s), gap = (int)(6 * s);
        int W = len + pad * 2, H = bh * 2 + gap + pad * 2;
        Bitmap bmp = new Bitmap(W, H);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            DrawBar(g, pad, pad, len, bh, mousePct);
            DrawBar(g, pad, pad + bh + gap, len, bh, padPct);
        }
        IntPtr h = bmp.GetHicon();
        tray.Icon = Icon.FromHandle(h);
        if (lastIcon != IntPtr.Zero) DestroyIcon(lastIcon);
        lastIcon = h;
        tray.Text = "鼠标 " + Fmt(mousePct) + " · 手柄 " + Fmt(padPct);
        CheckWarn();
    }

    // 低电量通知：≤25% 弹一次系统通知，充回 25% 以上后重新武装
    bool mouseWarned = false, padWarned = false;
    void CheckWarn()
    {
        if (mousePct >= 0 && mousePct <= 25)
        {
            if (!mouseWarned)
            {
                mouseWarned = true;
                try { tray.ShowBalloonTip(6000, "鼠标电量低", "VK M3 电量剩余 " + mousePct + "%，请及时充电", ToolTipIcon.Warning); } catch { }
            }
        }
        else if (mousePct > 25) mouseWarned = false;
        if (padPct >= 0 && padPct <= 25)
        {
            if (!padWarned)
            {
                padWarned = true;
                try { tray.ShowBalloonTip(6000, "手柄电量低", "手柄电量剩余 " + padPct + "%，请及时充电", ToolTipIcon.Warning); } catch { }
            }
        }
        else if (padPct > 25) padWarned = false;
    }
    int shownM = -2, shownP = -2;

    static string Fmt(int pct) { return pct < 0 ? "未知" : pct + "%"; }

    // 自然横条：半透明白底槽 + 按比例白色填充（无描边无凸头，尺寸由 DPI 换算）
    static void DrawBar(Graphics g, int x, int y, int len, int h, int pct)
    {
        int r = h / 2;
        using (GraphicsPath track = RoundRect(x, y, len, h, r))
        using (SolidBrush dim = new SolidBrush(Color.FromArgb(80, 255, 255, 255)))
            g.FillPath(dim, track);
        if (pct < 0) return;
        int w = len * pct / 100;
        if (w < r * 2) w = r * 2;
        using (GraphicsPath fill = RoundRect(x, y, w, h, r))
        using (SolidBrush br = new SolidBrush(Color.FromArgb(245, 255, 255, 255)))
            g.FillPath(br, fill);
    }

    static GraphicsPath RoundRect(int x, int y, int w, int h, int r)
    {
        GraphicsPath p = new GraphicsPath();
        p.AddArc(x, y, r * 2, r * 2, 180, 90);
        p.AddArc(x + w - r * 2, y, r * 2, r * 2, 270, 90);
        p.AddArc(x + w - r * 2, y + h - r * 2, r * 2, r * 2, 0, 90);
        p.AddArc(x, y + h - r * 2, r * 2, r * 2, 90, 90);
        p.CloseFigure();
        return p;
    }

    // ---------- 菜单 ----------
    void BuildMenu()
    {
        menu = new ContextMenuStrip();
        menu.Items.Add("设置", null, delegate { ShowSettings(); });
        menu.Items.Add("重启软件", null, delegate { Restart(); });
        menu.Items.Add("退出", null, delegate { ExitApp(); });
        ToolStripMenuItem auto = new ToolStripMenuItem("开机自启动");
        auto.CheckOnClick = true;
        auto.Checked = GetAuto();
        auto.CheckedChanged += delegate { SetAuto(auto.Checked); };
        menu.Items.Add(auto);
        tray.ContextMenuStrip = menu;
        tray.DoubleClick += delegate { ShowSettings(); };
        // 左键点击 = 立即重试自动连接（鼠标重枚举 + 手柄 XInput 重询）
        tray.MouseClick += delegate(object s, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) { wantReconnect = true; PollPad(); }
        };
    }

    void ShowSettings()
    {
        Form f = new Form();
        f.Text = "设置";
        f.FormBorderStyle = FormBorderStyle.FixedDialog;
        f.MaximizeBox = false; f.MinimizeBox = false;
        f.StartPosition = FormStartPosition.CenterScreen;
        f.ClientSize = new Size(280, 104);
        Label lbl = new Label();
        lbl.Text = "电量刷新间隔（秒）";
        lbl.Location = new Point(14, 20);
        lbl.AutoSize = true;
        NumericUpDown num = new NumericUpDown();
        num.Location = new Point(190, 18);
        num.Width = 72;
        num.Minimum = 10; num.Maximum = 3600;
        num.Value = Math.Max(10, Math.Min(3600, interval));
        Button ok = new Button();
        ok.Text = "保存";
        ok.Location = new Point(90, 58);
        ok.Width = 100;
        ok.Click += delegate { interval = (int)num.Value; SaveCfg(); f.Close(); };
        f.Controls.Add(lbl); f.Controls.Add(num); f.Controls.Add(ok);
        f.ShowDialog();
    }

    void Restart()
    {
        try { Process.Start(Application.ExecutablePath); } catch { }
        ExitApp();
    }

    void ExitApp()
    {
        stop = true;
        tray.Visible = false;
        Application.Exit();
        Environment.Exit(0);
    }

    // ---------- 开机自启 ----------
    static bool GetAuto()
    {
        try
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run", false))
                return k != null && k.GetValue(APP) != null;
        }
        catch { return false; }
    }

    static void SetAuto(bool on)
    {
        try
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run", true))
            {
                if (k == null) return;
                if (on) k.SetValue(APP, "\"" + Application.ExecutablePath + "\"");
                else { try { k.DeleteValue(APP, false); } catch { } }
            }
        }
        catch { }
    }

    // ---------- 配置 ----------
    string CfgPath()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), APP);
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "config.txt");
    }

    void LoadCfg()
    {
        try
        {
            string[] lines = File.ReadAllLines(CfgPath());
            foreach (string line in lines)
            {
                int eq = line.IndexOf('=');
                if (eq > 0 && line.Substring(0, eq).Trim() == "interval")
                    int.TryParse(line.Substring(eq + 1).Trim(), out interval);
            }
        }
        catch { }
    }

    void SaveCfg()
    {
        try { File.WriteAllText(CfgPath(), "interval=" + interval); } catch { }
    }

    void Nap(int ms)
    {
        int waited = 0;
        while (!stop && waited < ms)
        {
            if (wantReconnect) { wantReconnect = false; return; }
            Thread.Sleep(200);
            waited += 200;
        }
    }

    // ---------- 鼠标电量（HID 0xC2，多接口轮询） ----------
    string goodPath;   // 上次有应答的接口路径，优先重试
    void MouseLoop()
    {
        while (!stop)
        {
            List<string> paths = EnumMousePaths(goodPath);
            if (paths.Count == 0) { Nap(5000); continue; }
            bool sticky = false;
            foreach (string path in paths)
            {
                if (stop) return;
                if (TryPath(path)) { goodPath = path; sticky = true; break; }
            }
            if (!stop) Nap(sticky ? 2000 : 5000);
        }
    }

    // 打开接口读取：25 秒无任何数据视为非厂方接口 → 换下一个；
    // 一旦有应答（0x10 回包）则认定接口正确，最长驻留 10 分钟等 0xC2。
    bool TryPath(string path)
    {
        IntPtr h = CreateFile(path, 0xC0000000u, 3, IntPtr.Zero, 3, 0x4000000, IntPtr.Zero);
        if (h == IntPtr.Zero || h == new IntPtr(-1)) return false;
        bool any = false;
        try
        {
            byte[] q = new byte[33];
            q[1] = 0x10;
            int sum = 0;
            for (int i = 5; i <= 31; i++) sum += q[i];
            q[32] = (byte)(sum & 0xFF);
            int w;
            WriteFile(h, q, 33, out w, IntPtr.Zero);
            byte[] buf = new byte[64];
            while (!stop)
            {
                int n = ReadTimeout(h, buf, any ? 600000 : 25000);
                if (n <= 0) break;
                any = true;
                int off = -1;
                if (n >= 4 && buf[0] == 0x00 && buf[1] == 0xC2) off = 1;
                else if (n >= 3 && buf[0] == 0xC2) off = 0;
                if (off >= 0)
                {
                    int pct = buf[off + 2];
                    if (pct > 0 && pct <= 100) { mousePct = pct; return true; }
                }
            }
        }
        catch { }
        CloseHandle(h);
        return any;
    }

    // 返回：>0 读取字节数，0 超时，-1 错误
    int ReadTimeout(IntPtr h, byte[] buf, int ms)
    {
        OVERLAPPED ov = new OVERLAPPED();
        ov.hEvent = CreateEvent(IntPtr.Zero, true, false, null);
        if (ov.hEvent == IntPtr.Zero) return -1;
        try
        {
            int n;
            bool ok = ReadFile(h, buf, buf.Length, out n, ref ov);
            if (!ok)
            {
                int err = Marshal.GetLastWin32Error();
                if (err != 997) return -1;
                uint r = WaitForSingleObject(ov.hEvent, (uint)ms);
                if (r == 258) { CancelIoEx(h, IntPtr.Zero); return 0; }
                if (r != 0) return -1;
            }
            if (!GetOverlappedResult(h, ref ov, out n, false)) return -1;
            return n;
        }
        finally { CloseHandle(ov.hEvent); }
    }

    static List<string> EnumMousePaths(string good)
    {
        List<string> prefer = new List<string>();
        List<string> others = new List<string>();
        Guid hidGuid;
        HidD_GetHidGuid(out hidGuid);
        IntPtr set = SetupDiGetClassDevs(ref hidGuid, IntPtr.Zero, IntPtr.Zero, 0x12);
        if (set == IntPtr.Zero || set == new IntPtr(-1)) return prefer;
        try
        {
            SP_DEVICE_INTERFACE_DATA ifd = new SP_DEVICE_INTERFACE_DATA();
            ifd.cbSize = Marshal.SizeOf(typeof(SP_DEVICE_INTERFACE_DATA));
            for (int i = 0; i < 64; i++)
            {
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hidGuid, i, ref ifd)) break;
                int req = 0;
                SetupDiGetDeviceInterfaceDetail(set, ref ifd, IntPtr.Zero, 0, ref req, IntPtr.Zero);
                if (req <= 0) continue;
                IntPtr detail = Marshal.AllocHGlobal(req);
                try
                {
                    Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 4);
                    if (!SetupDiGetDeviceInterfaceDetail(set, ref ifd, detail, req, ref req, IntPtr.Zero))
                        continue;
                    string path = Marshal.PtrToStringUni(IntPtr.Add(detail, 4));
                    if (path == null) continue;
                    if (path.IndexOf("VID_248A", StringComparison.OrdinalIgnoreCase) < 0
                     && path.IndexOf("VID_249A", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    if (good != null && path == good) prefer.Insert(0, path);
                    else if (path.IndexOf("mi_02", StringComparison.OrdinalIgnoreCase) >= 0
                          || path.IndexOf("col02", StringComparison.OrdinalIgnoreCase) >= 0) prefer.Add(path);
                    else others.Add(path);
                }
                finally { Marshal.FreeHGlobal(detail); }
            }
        }
        catch { }
        SetupDiDestroyDeviceInfoList(set);
        prefer.AddRange(others);
        return prefer;
    }

    // ---------- 手柄电量（XInput） ----------
    void PollPad()
    {
        XINPUT_BATTERY_INFORMATION info;
        for (int slot = 0; slot < 4; slot++)
        {
            if (XInputGetBatteryInformation(slot, 0, out info) == 0)
            {
                if (info.BatteryType >= 3 && info.BatteryType <= 6 && info.BatteryLevel <= 4)
                {
                    padPct = info.BatteryLevel * 25;
                    return;
                }
            }
        }
        padPct = -1;
    }

    // ---------- P/Invoke ----------
    [StructLayout(LayoutKind.Sequential)]
    struct SP_DEVICE_INTERFACE_DATA
    {
        public int cbSize;
        public Guid InterfaceClassGuid;
        public int Flags;
        public IntPtr DeviceInterfaceDetailData;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct XINPUT_BATTERY_INFORMATION
    {
        public byte BatteryType;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 3)] public byte[] r1;
        public byte BatteryLevel;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 3)] public byte[] r2;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct OVERLAPPED
    {
        public IntPtr Internal;
        public IntPtr InternalHigh;
        public int Offset;
        public int OffsetHigh;
        public IntPtr hEvent;
    }

    [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid guid);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr SetupDiGetClassDevs(ref Guid g, IntPtr e, IntPtr w, int f);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr dev, ref Guid g, int idx, ref SP_DEVICE_INTERFACE_DATA ifd);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref SP_DEVICE_INTERFACE_DATA ifd, IntPtr detail, int size, ref int req, IntPtr dev);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateFile(string name, uint access, int share, IntPtr sa, int disp, int flags, IntPtr template);
    [DllImport("kernel32", SetLastError = true)] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32", SetLastError = true)]
    static extern bool ReadFile(IntPtr h, byte[] buf, int n, out int read, IntPtr ov);
    [DllImport("kernel32", SetLastError = true)]
    static extern bool ReadFile(IntPtr h, byte[] buf, int n, out int read, ref OVERLAPPED ov);
    [DllImport("kernel32", SetLastError = true)]
    static extern bool WriteFile(IntPtr h, byte[] buf, int n, out int written, IntPtr ov);
    [DllImport("kernel32", SetLastError = true)]
    static extern bool GetOverlappedResult(IntPtr h, ref OVERLAPPED ov, out int n, bool wait);
    [DllImport("kernel32", SetLastError = true)]
    static extern bool CancelIoEx(IntPtr h, IntPtr ov);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateEvent(IntPtr sa, bool manualReset, bool initialState, string name);
    [DllImport("kernel32")]
    static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
    [DllImport("xinput1_4.dll")]
    static extern int XInputGetBatteryInformation(int slot, byte type, out XINPUT_BATTERY_INFORMATION info);
}

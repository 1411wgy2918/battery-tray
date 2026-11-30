// BatteryTray — 屏幕悬浮电量条（英伟达 overlay 风格）：左横条=鼠标(VK M3 0x10 同步查询)，右横条=手柄(XInput)。
// 不进托盘；置顶无边框分层窗口，可拖拽移动（位置记忆），左键单击=重试连接，右键=菜单。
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
using System.Drawing.Imaging;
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
        Application.ThreadException += delegate(object s, System.Threading.ThreadExceptionEventArgs e)
        {
            try { File.AppendAllText(CrashLog(), DateTime.Now + " UI异常: " + e.Exception + "\n"); } catch { }
        };
        AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
        {
            try { File.AppendAllText(CrashLog(), DateTime.Now + " 未处理异常: " + e.ExceptionObject + "\n"); } catch { }
        };
        Application.Run(new App());
    }

    static string CrashLog()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BatteryTray");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "debug.log");
    }
}

// ---------- 悬浮窗：置顶、无边框、per-pixel 透明、不抢焦点 ----------
class Overlay : Form
{
    const int WS_EX_LAYERED = 0x00080000;
    const int WS_EX_TOOLWINDOW = 0x00000080;
    const int WS_EX_NOACTIVATE = 0x08000000;

    public Action LeftClick;
    public Action<Point> RightClick;
    public Action Moved;

    Point downPt, winPt;
    bool dragging, down;

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
            return cp;
        }
    }

    public Overlay()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) { down = true; dragging = false; downPt = Cursor.Position; winPt = Location; }
        base.OnMouseDown(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (down)
        {
            int dx = Cursor.Position.X - downPt.X, dy = Cursor.Position.Y - downPt.Y;
            if (!dragging && (dx * dx + dy * dy) > 9) dragging = true;
            if (dragging) { Location = new Point(winPt.X + dx, winPt.Y + dy); Invalidate(); }
        }
        base.OnMouseMove(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && down)
        {
            down = false;
            if (dragging) { if (Moved != null) Moved(); }
            else if (LeftClick != null) LeftClick();
        }
        else if (e.Button == MouseButtons.Right && RightClick != null)
            RightClick(e.Location);
        base.OnMouseUp(e);
    }

    // 用 per-pixel alpha 更新内容与位置
    public void SetBitmap(Bitmap bmp, int x, int y)
    {
        Bounds = new Rectangle(x, y, bmp.Width, bmp.Height);
        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr memDc = CreateCompatibleDC(screenDc);
        IntPtr hBmp = bmp.GetHbitmap(Color.FromArgb(0));
        IntPtr oldBmp = SelectObject(memDc, hBmp);
        POINT dst = new POINT(); dst.x = x; dst.y = y;
        POINT src = new POINT(); src.x = 0; src.y = 0;
        SIZE size = new SIZE(); size.cx = bmp.Width; size.cy = bmp.Height;
        BLENDFUNCTION bf = new BLENDFUNCTION();
        bf.BlendOp = 0; bf.BlendFlags = 0; bf.SourceConstantAlpha = 255; bf.AlphaFormat = 1;
        UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref bf, 2);
        SelectObject(memDc, oldBmp);
        DeleteObject(hBmp);
        DeleteDC(memDc);
        ReleaseDC(IntPtr.Zero, screenDc);
    }

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential)] struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential)]
    struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
        IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
}

class App : ApplicationContext
{
    const string APP = "BatteryTray";

    Overlay ov;
    ContextMenuStrip menu;
    Thread mouseThread;
    volatile bool stop;
    volatile bool wantReconnect;
    int mousePct = -1;   // -1 = 未知
    int padPct = -1;
    int interval = 60;   // 秒
    int posX = -1, posY = -1;   // 悬浮窗位置记忆（-1=默认左上）
    System.Windows.Forms.Timer uiTimer;
    System.Windows.Forms.Timer padTimer;
    int shownM = -2, shownP = -2;

    // Xbox 键启动菜单
    System.Windows.Forms.Timer guideTimer;
    XInputGetStateExD getStateEx;
    Overlay launcherWin;
    List<string> launcherNames = new List<string>();
    List<string> launcherPaths = new List<string>();
    bool menuOpen;
    int selIdx;
    bool lastGuideDown;
    int padSlot = -1;
    DateTime lastNavTime = DateTime.MinValue;

    public App()
    {
        Log("===== BatteryTray 启动 =====");
        LoadCfg();
        ov = new Overlay();
        ov.LeftClick += delegate { wantReconnect = true; PollPad(); };
        ov.RightClick += delegate(Point p) { menu.Show(ov, p); };
        ov.Moved += delegate { posX = ov.Left; posY = ov.Top; SaveCfg(); };
        BuildMenu();
        ov.Show();
        RefreshIcon(true);

        uiTimer = new System.Windows.Forms.Timer();
        uiTimer.Interval = 1000;
        uiTimer.Tick += delegate { RefreshIcon(false); };
        uiTimer.Start();

        padTimer = new System.Windows.Forms.Timer();
        padTimer.Interval = 10000;
        padTimer.Tick += delegate { PollPad(); };
        padTimer.Start();
        PollPad();

        mouseThread = new Thread(MouseLoop);
        mouseThread.IsBackground = true;
        mouseThread.Start();

        LoadLauncher();
        InitXInputEx();
        guideTimer = new System.Windows.Forms.Timer();
        guideTimer.Interval = 100;
        guideTimer.Tick += delegate { GuideTick(); };
        guideTimer.Start();
    }

    // ---------- 绘制：深色半透明圆角底 + 左右两条横条（英伟达 overlay 风格） ----------
    void RefreshIcon(bool force)
    {
        if (!force && mousePct == shownM && padPct == shownP) return;
        shownM = mousePct; shownP = padPct;
        // 自动调节：1080p@100% 下单条横条 64px 长，随系统 DPI 等比缩放
        float s;
        using (Graphics m = Graphics.FromHwnd(IntPtr.Zero)) s = m.DpiX / 96f;
        int len = (int)(64 * s), bh = (int)(5 * s), gap = (int)(10 * s), pad = (int)(10 * s);
        int W = len * 2 + gap + pad * 2, H = bh + pad * 2;
        Bitmap bmp = new Bitmap(W, H, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            // 背景完全透明；alpha=1 仅为让面板可点选拖动（0 会点击穿透）
            using (GraphicsPath bg = RoundRect(0, 0, W - 1, H - 1, (int)(6 * s)))
            using (SolidBrush bb = new SolidBrush(Color.FromArgb(1, 0, 0, 0)))
                g.FillPath(bb, bg);
            DrawBar(g, pad, pad, len, bh, mousePct);
            DrawBar(g, pad + len + gap, pad, len, bh, padPct);
        }
        int x = posX, y = posY;
        if (x < 0 || y < 0)
        {
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            x = wa.Left + 12; y = wa.Top + 12;
        }
        ov.SetBitmap(bmp, x, y);
        bmp.Dispose();
        CheckWarn();
    }

    static Color BarColor(int pct)
    {
        if (pct > 75) return Color.FromArgb(34, 197, 94);
        if (pct > 50) return Color.FromArgb(250, 204, 21);
        if (pct > 25) return Color.FromArgb(249, 115, 22);
        return Color.FromArgb(239, 68, 68);
    }

    // 横条：彩色底槽（按电量四色分级）+ 白色按比例填充（左=鼠标，右=手柄）
    static void DrawBar(Graphics g, int x, int y, int len, int h, int pct)
    {
        int r = h / 2;
        Color track = pct < 0 ? Color.FromArgb(70, 148, 156, 170) : Color.FromArgb(115, BarColor(pct));
        using (GraphicsPath tp = RoundRect(x, y, len, h, r))
        using (SolidBrush dim = new SolidBrush(track))
            g.FillPath(dim, tp);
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
        if (r < 1) r = 1;
        if (r * 2 > h) r = h / 2;
        p.AddArc(x, y, r * 2, r * 2, 180, 90);
        p.AddArc(x + w - r * 2, y, r * 2, r * 2, 270, 90);
        p.AddArc(x + w - r * 2, y + h - r * 2, r * 2, r * 2, 0, 90);
        p.AddArc(x, y + h - r * 2, r * 2, r * 2, 90, 90);
        p.CloseFigure();
        return p;
    }

    // ---------- 低电量提示：overlay 上方弹出小窗，6 秒自动消失 ----------
    bool mouseWarned = false, padWarned = false;
    Toast toast;
    void CheckWarn()
    {
        if (mousePct >= 0 && mousePct <= 25)
        {
            if (!mouseWarned) { mouseWarned = true; ShowToast("鼠标电量低：剩余 " + mousePct + "%，请及时充电"); }
        }
        else if (mousePct > 25) mouseWarned = false;
        if (padPct >= 0 && padPct <= 25)
        {
            if (!padWarned) { padWarned = true; ShowToast("手柄电量低：剩余 " + padPct + "%，请及时充电"); }
        }
        else if (padWarned && padPct > 25) padWarned = false;
    }

    void ShowToast(string text)
    {
        try
        {
            if (toast != null && !toast.IsDisposed) toast.Close();
            toast = new Toast(text, ov.Left, ov.Top);
            toast.Show();
        }
        catch { }
    }

    static string Fmt(int pct) { return pct < 0 ? "未知" : pct + "%"; }

    // ---------- 菜单 ----------
    void BuildMenu()
    {
        menu = new ContextMenuStrip();
        menu.Items.Add("设置", null, delegate { ShowSettings(); });
        menu.Items.Add("编辑启动列表", null, delegate { EditLauncher(); });
        menu.Items.Add("重启软件", null, delegate { Restart(); });
        menu.Items.Add("退出", null, delegate { ExitApp(); });
        ToolStripMenuItem auto = new ToolStripMenuItem("开机自启动");
        auto.CheckOnClick = true;
        auto.Checked = GetAuto();
        auto.CheckedChanged += delegate { SetAuto(auto.Checked); };
        menu.Items.Add(auto);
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
        try { if (ov != null) ov.Close(); } catch { }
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
                if (eq <= 0) continue;
                string k = line.Substring(0, eq).Trim(), v = line.Substring(eq + 1).Trim();
                if (k == "interval") int.TryParse(v, out interval);
                else if (k == "x") int.TryParse(v, out posX);
                else if (k == "y") int.TryParse(v, out posY);
                else if (k == "mouse") { int m = -1; if (int.TryParse(v, out m) && m >= 0) mousePct = m; }
                else if (k == "real") int.TryParse(v, out lastReal);
                else if (k == "dev") mouseDev = v;
            }
        }
        catch { }
    }

    void SaveCfg()
    {
        try
        {
            File.WriteAllText(CfgPath(), "interval=" + interval + "\nx=" + posX + "\ny=" + posY
                + "\nmouse=" + mousePct + "\nreal=" + lastReal + "\ndev=" + mouseDev);
        }
        catch { }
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

    // ---------- 鼠标电量（VK M3 / XCTECH 接收器 0x10 同步查询） ----------
    // 协议来源：Ferris-echo/FerrisPulse AcerDeviceHelper 实测（dev_id M220=VK M3 Lite）：
    //   通道 = OutputReportByteLength==33 的接口（本机厂商集合 UsagePage=0x0001/0x0000，非 0xFF01）
    //   TX: 00 10 00 00...(33B)  RX: 命令回显 idx+12=充电标志, idx+13=电量%
    //   充电时 [13]=100 是哨兵值，展示用最近一次非充电实测值。
    string mouseDev = "";
    int lastReal = -1;   // 最近一次非充电状态实测电量
    void MouseLoop()
    {
        while (!stop)
        {
            int b; bool chg; string dev;
            if (QueryMouse(out b, out chg, out dev))
            {
                mouseDev = dev;
                if (chg && b == 100 && lastReal >= 0) mousePct = lastReal;
                else
                {
                    mousePct = b;
                    if (!chg) lastReal = b;
                }
                SaveCfg();
            }
            Nap(interval * 1000);
        }
    }

    bool QueryMouse(out int battery, out bool charging, out string devId)
    {
        battery = -1; charging = false; devId = "";
        List<string> paths = EnumMousePaths();
        Log("鼠标查询开始，候选接口 " + paths.Count + " 个");
        foreach (string path in paths)
        {
            if (stop) return false;
            IntPtr h = OpenQuiet(path);
            if (h == IntPtr.Zero || h == new IntPtr(-1)) { Log("打开失败: " + path); continue; }
            try
            {
                HIDP_CAPS caps;
                if (!GetCaps(h, out caps)) { Log("GetCaps 失败: " + path); continue; }
                Log("caps usagePage=0x" + caps.UsagePage.ToString("X4") + " usage=0x" + caps.Usage.ToString("X4")
                    + " out=" + caps.OutputReportByteLength + " in=" + caps.InputReportByteLength + " feat=" + caps.FeatureReportByteLength);
                if (caps.OutputReportByteLength != 33) continue;
                int inLen = caps.InputReportByteLength > 0 ? caps.InputReportByteLength : 33;
                byte[] buf = new byte[inLen];
                for (int d = 0; d < 8; d++) if (ReadTimeout(h, buf, 0) <= 0) break;   // 排空积压
                byte[] q = new byte[33];
                q[0] = 0x00; q[1] = 0x10;
                if (!WriteTimeout(h, q, 650)) continue;
                Log("写入成功，等待应答");
                for (int attempt = 0; attempt < 6 && !stop; attempt++)
                {
                    int n = ReadTimeout(h, buf, 500);
                    if (n <= 0) { Log("读超时/错误 attempt=" + attempt + " ret=" + n); continue; }
                    Log("RX[" + n + "]: " + Hex(buf, n));
                    int ci = -1;
                    for (int i = 0; i < 3 && i + 13 < n; i++)
                        if (buf[i] == 0x10 && buf[i + 1] == 0x00) { ci = i; break; }
                    if (ci < 0) continue;
                    charging = buf[ci + 12] != 0;
                    battery = buf[ci + 13];
                    if (battery <= 0 || battery > 100) { battery = -1; continue; }
                    if (ci + 8 < n)
                    {
                        char[] cs = new char[4];
                        for (int k = 0; k < 4; k++) cs[k] = (char)buf[ci + 4 + k];
                        devId = new string(cs).Trim('\0', ' ');
                    }
                    Log("解析成功 dev=" + devId + " 电量=" + battery + "% 充电=" + charging);
                    return true;
                }
            }
            catch (Exception ex) { Log("异常: " + ex.Message); }
            finally { CloseHandle(h); }
        }
        Log("鼠标查询未获得电量");
        return false;
    }

    static string Hex(byte[] b, int n)
    {
        System.Text.StringBuilder sb = new System.Text.StringBuilder();
        int max = n < 20 ? n : 20;
        for (int i = 0; i < max; i++) sb.Append(b[i].ToString("X2")).Append(' ');
        return sb.ToString().TrimEnd();
    }

    static readonly object logLock = new object();
    static void Log(string msg)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), APP);
            Directory.CreateDirectory(dir);
            string p = Path.Combine(dir, "debug.log");
            lock (logLock) File.AppendAllText(p, DateTime.Now.ToString("HH:mm:ss.fff ") + msg + "\n");
        }
        catch { }
    }

    // 输出报告需要写权限：优先 GENERIC_READ|GENERIC_WRITE；被独占锁拒绝时退 0 权限。
    // 必须 FILE_FLAG_OVERLAPPED：同步句柄上 WriteFile 遇鼠标休眠会永久阻塞
    static IntPtr OpenQuiet(string path)
    {
        IntPtr h = CreateFile(path, 0xC0000000u, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero);
        if (h == IntPtr.Zero || h == new IntPtr(-1))
        {
            int err = Marshal.GetLastWin32Error();
            Log("OpenQuiet RW 失败 err=" + err + " path=" + path);
            h = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero);
        }
        return h;
    }

    bool WriteTimeout(IntPtr h, byte[] buf, int ms)
    {
        OVERLAPPED ov2 = new OVERLAPPED();
        ov2.hEvent = CreateEvent(IntPtr.Zero, true, false, null);
        if (ov2.hEvent == IntPtr.Zero) return false;
        try
        {
            int w;
            bool ok = WriteFile(h, buf, buf.Length, out w, ref ov2);
            if (!ok)
            {
                int err = Marshal.GetLastWin32Error();
                if (err != 997) { Log("WriteFile err=" + err); return false; }
                uint r = WaitForSingleObject(ov2.hEvent, (uint)ms);
                if (r == 258)
                {
                    CancelIoEx(h, IntPtr.Zero);
                    int ignore;
                    GetOverlappedResult(h, ref ov2, out ignore, true);
                    Log("WriteFile 超时（鼠标可能休眠）");
                    return false;
                }
                if (r != 0) return false;
            }
            if (!GetOverlappedResult(h, ref ov2, out w, false)) return false;
            return true;
        }
        finally { CloseHandle(ov2.hEvent); }
    }

    static bool GetCaps(IntPtr h, out HIDP_CAPS caps)
    {
        caps = new HIDP_CAPS();
        IntPtr pre;
        if (!HidD_GetPreparsedData(h, out pre) || pre == IntPtr.Zero) return false;
        try
        {
            int st = HidP_GetCaps(pre, out caps);
            if (st != 0x00110000) { Log("HidP_GetCaps 状态=0x" + st.ToString("X8")); return false; }
            return true;
        }
        finally { HidD_FreePreparsedData(pre); }
    }

    static List<string> EnumMousePaths()
    {
        List<string> result = new List<string>();
        Guid hidGuid;
        HidD_GetHidGuid(out hidGuid);
        IntPtr set = SetupDiGetClassDevs(ref hidGuid, IntPtr.Zero, IntPtr.Zero, 0x12);
        if (set == IntPtr.Zero || set == new IntPtr(-1)) return result;
        try
        {
            SP_DEVICE_INTERFACE_DATA ifd = new SP_DEVICE_INTERFACE_DATA();
            ifd.cbSize = Marshal.SizeOf(typeof(SP_DEVICE_INTERFACE_DATA));
            for (int i = 0; i < 128; i++)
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
                    string lower = path.ToLowerInvariant();
                    // 放宽：任何 VID 248A/249A 接口都试（PID 各固件不一：5C2E/5C2F/5D2E/5E2E），
                    // 真正通道由 OutputReportByteLength==33 判定
                    if (lower.Contains("vid_249a") || lower.Contains("vid_248a"))
                    {
                        result.Add(path);
                        Log("候选接口: " + path);
                    }
                }
                finally { Marshal.FreeHGlobal(detail); }
            }
        }
        catch { }
        SetupDiDestroyDeviceInfoList(set);
        return result;
    }

    // 返回：>0 读取字节数，0 超时，-1 错误
    int ReadTimeout(IntPtr h, byte[] buf, int ms)
    {
        OVERLAPPED ov2 = new OVERLAPPED();
        ov2.hEvent = CreateEvent(IntPtr.Zero, true, false, null);
        if (ov2.hEvent == IntPtr.Zero) return -1;
        try
        {
            int n;
            bool ok = ReadFile(h, buf, buf.Length, out n, ref ov2);
            if (!ok)
            {
                int err = Marshal.GetLastWin32Error();
                if (err != 997) { Log("ReadFile err=" + err); return -1; }
                uint r = WaitForSingleObject(ov2.hEvent, (uint)ms);
                if (r == 258)
                {
                    CancelIoEx(h, IntPtr.Zero);
                    int ignore;
                    GetOverlappedResult(h, ref ov2, out ignore, true);   // 等待取消完成，避免状态残留
                    return 0;
                }
                if (r != 0) return -1;
            }
            if (!GetOverlappedResult(h, ref ov2, out n, false)) return -1;
            return n;
        }
        finally { CloseHandle(ov2.hEvent); }
    }

    // ---------- 手柄电量（XInput，1_4 优先、1_3 兜底） ----------
    bool xinputLogged = false;
    void PollPad()
    {
        XINPUT_BATTERY_INFORMATION info;
        for (int slot = 0; slot < 4; slot++)
        {
            int r = -1;
            try { r = XInputGetBatteryInformation(slot, 0, out info); }
            catch
            {
                try { r = XInputGetBatteryInformation13(slot, 0, out info); }
                catch
                {
                    if (!xinputLogged) { xinputLogged = true; Log("XInput 1_4/1_3 均不可用"); }
                    padPct = -1;
                    return;
                }
            }
            if (r == 0 && (info.BatteryType == 2 || info.BatteryType == 3))
            {
                padPct = LevelToPct(info.BatteryLevel);
                Log("手柄电量 slot=" + slot + " type=" + info.BatteryType + " level=" + info.BatteryLevel + " -> " + padPct + "%");
                return;
            }
            // 记录一次诊断：某槽位返回了但 type/level 不匹配
            if (!xinputLogged)
            {
                xinputLogged = true;
                Log("手柄槽位" + slot + " 返回 r=" + r + " type=" + info.BatteryType + " level=" + info.BatteryLevel + "（未匹配）");
            }
        }
        padPct = -1;
    }

    // XInput 电池档位仅 0~3：空/低/中/满
    static int LevelToPct(byte level)
    {
        switch (level)
        {
            case 0: return 5;    // EMPTY
            case 1: return 25;   // LOW
            case 2: return 50;   // MEDIUM
            default: return 100; // FULL
        }
    }

    // ---------- Xbox 键启动菜单 ----------
    // XInputGetStateEx 为未公开导出（序数 100），flag=0x0401 时 wButtons 含 0x0400=Guide/Xbox 键
    delegate int XInputGetStateExD(int slot, uint flag, out XINPUT_STATE state);

    void InitXInputEx()
    {
        try
        {
            IntPtr mod = LoadLibrary("xinput1_4.dll");
            if (mod == IntPtr.Zero) mod = LoadLibrary("xinput1_3.dll");
            if (mod == IntPtr.Zero) { Log("未找到 xinput dll，Xbox 键菜单不可用"); return; }
            IntPtr p = GetProcAddress(mod, new IntPtr(100));
            if (p == IntPtr.Zero) { Log("XInputGetStateEx(序数100) 不存在"); return; }
            getStateEx = (XInputGetStateExD)Marshal.GetDelegateForFunctionPointer(p, typeof(XInputGetStateExD));
            Log("Xbox 键菜单就绪");
        }
        catch (Exception ex) { Log("InitXInputEx 异常: " + ex.Message); }
    }

    // 先用公开安全的 XInputGetState 确认手柄在线，再调未公开的序数 100，降低风险面
    bool PadConnected()
    {
        XINPUT_STATE st;
        for (int s = 0; s < 4; s++)
        {
            try
            {
                if (XInputGetState(s, out st) == 0) { padSlot = s; return true; }
            }
            catch
            {
                try { if (XInputGetState13(s, out st) == 0) { padSlot = s; return true; } }
                catch { return false; }
            }
        }
        padSlot = -1;
        return false;
    }

    void GuideTick()
    {
        try
        {
            if (getStateEx == null) return;
            if (!PadConnected()) { if (menuOpen) CloseMenu(); lastGuideDown = false; return; }
            XINPUT_STATE st = new XINPUT_STATE();
            int r;
            try { r = getStateEx(padSlot, 0x0401, out st); }
            catch (Exception ex) { Log("XInputGetStateEx 异常: " + ex.Message); getStateEx = null; return; }
            if (r != 0) { if (menuOpen) CloseMenu(); lastGuideDown = false; return; }
            bool guide = (st.Gamepad.wButtons & 0x0400) != 0;
            if (menuOpen) HandleMenuInput(ref st, guide);
            else if (guide && !lastGuideDown) OpenMenu();
            lastGuideDown = guide;
        }
        catch (Exception ex) { Log("GuideTick 异常: " + ex); }
    }

    void HandleMenuInput(ref XINPUT_STATE st, bool guide)
    {
        ushort b = st.Gamepad.wButtons;
        if (guide && !lastGuideDown) { CloseMenu(); return; }
        if ((b & 0x2000) != 0) { CloseMenu(); return; }          // B 取消
        if ((b & 0x1000) != 0) { Launch(selIdx); CloseMenu(); return; } // A 确认
        int dir = 0;
        if ((b & 0x0001) != 0) dir = -1;                          // 十字上
        else if ((b & 0x0002) != 0) dir = 1;                      // 十字下
        else if (st.Gamepad.sThumbLY > 20000) dir = -1;           // 左摇杆上
        else if (st.Gamepad.sThumbLY < -20000) dir = 1;           // 左摇杆下
        if (dir != 0 && launcherNames.Count > 0)
        {
            DateTime now = DateTime.Now;
            if ((now - lastNavTime).TotalMilliseconds > 180)
            {
                lastNavTime = now;
                selIdx = (selIdx + dir + launcherNames.Count) % launcherNames.Count;
                DrawMenu();
            }
        }
    }

    void OpenMenu()
    {
        LoadLauncher();
        if (launcherNames.Count == 0) return;
        selIdx = 0;
        menuOpen = true;
        if (launcherWin == null) launcherWin = new Overlay();
        launcherWin.Show();
        DrawMenu();
    }

    void CloseMenu()
    {
        menuOpen = false;
        if (launcherWin != null) launcherWin.Hide();
    }

    void Launch(int i)
    {
        if (i < 0 || i >= launcherPaths.Count) return;
        try { Process.Start(launcherPaths[i]); Log("启动: " + launcherNames[i]); }
        catch (Exception ex) { Log("启动失败 " + launcherPaths[i] + ": " + ex.Message); }
    }

    void DrawMenu()
    {
        if (launcherWin == null || launcherNames.Count == 0) return;
        float s;
        using (Graphics m = Graphics.FromHwnd(IntPtr.Zero)) s = m.DpiX / 96f;
        int w = (int)(320 * s), ih = (int)(36 * s), pad = (int)(14 * s), th = (int)(34 * s);
        int h = th + ih * launcherNames.Count + pad;
        Bitmap bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath bg = RoundRect(0, 0, w - 1, h - 1, (int)(12 * s)))
            using (SolidBrush bb = new SolidBrush(Color.FromArgb(228, 18, 20, 26)))
                g.FillPath(bb, bg);
            using (Font tf = new Font("Microsoft YaHei UI", 10 * s))
            using (SolidBrush tb = new SolidBrush(Color.FromArgb(150, 255, 255, 255)))
                g.DrawString("按 A 打开 · 按 B 关闭 · 摇杆/十字键选择", tf, tb, pad, pad / 2);
            using (Font f = new Font("Microsoft YaHei UI", 12 * s))
            {
                for (int i = 0; i < launcherNames.Count; i++)
                {
                    int y = th + i * ih;
                    bool on = i == selIdx;
                    if (on)
                    {
                        using (GraphicsPath hr = RoundRect(pad - 6, y, w - 2 * pad + 12, ih - 8, (int)(8 * s)))
                        using (SolidBrush hb = new SolidBrush(Color.White))
                            g.FillPath(hb, hr);
                    }
                    using (SolidBrush fb = new SolidBrush(on ? Color.FromArgb(18, 20, 24) : Color.FromArgb(235, 255, 255, 255)))
                        g.DrawString(launcherNames[i], f, fb, pad + 2, y + (ih - 8) / 2f - f.Height / 2f);
                }
            }
        }
        Rectangle wa = Screen.PrimaryScreen.WorkingArea;
        launcherWin.SetBitmap(bmp, wa.Left + (wa.Width - w) / 2, wa.Top + (wa.Height - h) / 2);
        bmp.Dispose();
    }

    string LauncherCfgPath()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), APP);
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "launcher.txt");
    }

    void LoadLauncher()
    {
        launcherNames.Clear();
        launcherPaths.Clear();
        try
        {
            foreach (string line in File.ReadAllLines(LauncherCfgPath()))
            {
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                launcherNames.Add(line.Substring(0, eq).Trim());
                launcherPaths.Add(line.Substring(eq + 1).Trim());
            }
        }
        catch { }
        if (launcherNames.Count == 0)
        {
            launcherNames.Add("记事本"); launcherPaths.Add("notepad.exe");
            launcherNames.Add("计算器"); launcherPaths.Add("calc.exe");
            launcherNames.Add("资源管理器"); launcherPaths.Add("explorer.exe");
            launcherNames.Add("画图"); launcherPaths.Add("mspaint.exe");
            SaveLauncher();
        }
    }

    void SaveLauncher()
    {
        try
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            for (int i = 0; i < launcherNames.Count; i++)
                sb.AppendLine(launcherNames[i] + "=" + launcherPaths[i]);
            File.WriteAllText(LauncherCfgPath(), sb.ToString());
        }
        catch { }
    }

    void EditLauncher()
    {
        try { Process.Start("notepad.exe", LauncherCfgPath()); } catch { }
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
    struct HIDP_CAPS
    {
        public ushort UsagePage;
        public ushort Usage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct XINPUT_GAMEPAD
    {
        public ushort wButtons;
        public byte bLeftTrigger;
        public byte bRightTrigger;
        public short sThumbLX;
        public short sThumbLY;
        public short sThumbRX;
        public short sThumbRY;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct XINPUT_STATE
    {
        public uint dwPacketNumber;
        public XINPUT_GAMEPAD Gamepad;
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
    [DllImport("hid.dll", SetLastError = true)]
    static extern bool HidD_GetPreparsedData(IntPtr h, out IntPtr preparsed);
    [DllImport("hid.dll")] static extern bool HidD_FreePreparsedData(IntPtr preparsed);
    [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr preparsed, out HIDP_CAPS caps);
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
    static extern bool WriteFile(IntPtr h, byte[] buf, int n, out int written, ref OVERLAPPED ov);
    [DllImport("kernel32", SetLastError = true)]
    static extern bool GetOverlappedResult(IntPtr h, ref OVERLAPPED ov, out int n, bool wait);
    [DllImport("kernel32", SetLastError = true)]
    static extern bool CancelIoEx(IntPtr h, IntPtr ov);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateEvent(IntPtr sa, bool manualReset, bool initialState, string name);
    [DllImport("kernel32")]
    static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("kernel32", CharSet = CharSet.Unicode)]
    static extern IntPtr LoadLibrary(string name);
    [DllImport("kernel32")]
    static extern IntPtr GetProcAddress(IntPtr hModule, IntPtr procName);
    [DllImport("xinput1_4.dll")]
    static extern int XInputGetState(int slot, out XINPUT_STATE state);
    [DllImport("xinput1_3.dll", EntryPoint = "XInputGetState")]
    static extern int XInputGetState13(int slot, out XINPUT_STATE state);
    [DllImport("xinput1_4.dll")]
    static extern int XInputGetBatteryInformation(int slot, byte type, out XINPUT_BATTERY_INFORMATION info);
    [DllImport("xinput1_3.dll", EntryPoint = "XInputGetBatteryInformation")]
    static extern int XInputGetBatteryInformation13(int slot, byte type, out XINPUT_BATTERY_INFORMATION info);
}

// 低电量小弹窗：overlay 上方，6 秒自动消失
class Toast : Form
{
    System.Windows.Forms.Timer t;
    public Toast(string text, int x, int y)
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        BackColor = Color.FromArgb(24, 26, 32);
        ForeColor = Color.White;
        Label lbl = new Label();
        lbl.Text = text;
        lbl.AutoSize = true;
        lbl.Padding = new Padding(10, 7, 10, 7);
        Controls.Add(lbl);
        ClientSize = lbl.PreferredSize;
        Rectangle wa = Screen.FromPoint(new Point(x, y)).WorkingArea;
        int px = x;
        if (px + Width > wa.Right) px = wa.Right - Width;
        int py = y - Height - 8;
        if (py < wa.Top) py = y + 40;
        Location = new Point(px, py);
        t = new System.Windows.Forms.Timer();
        t.Interval = 6000;
        t.Tick += delegate { t.Stop(); Close(); };
        t.Start();
    }
}

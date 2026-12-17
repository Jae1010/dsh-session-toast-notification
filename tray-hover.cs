// DSH session-toast tray helper (Windows only).
//
// A tiny WinForms process with no taskbar button of its own. The host plugin
// keeps it fed over stdin with the unhandled notifications (newest first).
// It watches the DSH tray icon with UI Automation; hovering that icon shows a
// small card listing the queued notifications. Clicking a row asks the host
// to open that session; clicking the footer hides the card until the mouse
// leaves the icon ("dismiss for now", like WeChat's "not now" action).
//
// Links: System.Windows.Forms, System.Drawing, System.Web.Extensions,
// UIAutomationClient, UIAutomationTypes, WindowsBase. ASCII only: csc on a
// non-UTF-8 code page would otherwise read the source wrongly.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Automation;
using System.Windows.Forms;
using Microsoft.Win32;

namespace DshTrayHover
{
    static class Program
    {
        [DllImport("user32.dll")]
        static extern bool SetProcessDpiAwarenessContext(IntPtr value);
        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main(string[] args)
        {
            try { SetProcessDpiAwarenessContext(new IntPtr(-4)); }
            catch { try { SetProcessDPIAware(); } catch { } }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            string previewPath = args.Length >= 2 && args[0] == "--render" ? args[1] : "";
            int previewOffsetMs = 0;
            if (previewPath.Length > 0 && args.Length >= 3) int.TryParse(args[2], out previewOffsetMs);
            PopupForm form = new PopupForm(previewPath, Math.Max(0, previewOffsetMs));
            IntPtr unused = form.Handle; // create the window before the reader starts
            Thread reader = new Thread(delegate() { ReadLoop(form); });
            reader.IsBackground = true;
            reader.Start();
            Application.Run();
        }

        static void ReadLoop(PopupForm form)
        {
            try
            {
                StreamReader stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
                string line;
                while ((line = stdin.ReadLine()) != null)
                {
                    if (line.Trim().Length == 0) continue;
                    string text = line;
                    try { form.BeginInvoke((Action)(delegate() { form.ApplyJson(text); })); }
                    catch { }
                }
            }
            catch { }
            // Host closed the pipe (process exiting or plugin disposed).
            try { form.BeginInvoke((Action)(delegate() { form.ExitNow(); })); }
            catch { }
        }
    }

    class TrayItem
    {
        public string Id = "";
        public string SessionId = "";
        public string Kind = "";
        public string Title = "";
        public string Status = "";
        public string Detail = "";
        public string Tone = "";
    }

    class PopupForm : Form
    {
        const int MaxVisibleRows = 6;
        const int PollTickMs = 100;
        const int UiaRefreshTicks = 12;
        const int BlinkPeriodMs = 1000;
        const int HoverGraceMs = 450;
        const int WM_MOUSEWHEEL = 0x020A;
        const uint SWP_NOACTIVATE = 0x0010;
        const uint SWP_NOZORDER = 0x0004;
        const uint SWP_NOOWNERZORDER = 0x0200;
        const uint SWP_SHOWWINDOW = 0x0040;

        [DllImport("user32.dll")]
        static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint flags);
        [DllImport("user32.dll")]
        static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")]
        static extern bool BringWindowToTop(IntPtr hWnd);
        [DllImport("user32.dll")]
        static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")]
        static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")]
        static extern bool AllowSetForegroundWindow(uint processId);
        [DllImport("user32.dll")]
        static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);
        [DllImport("user32.dll")]
        static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetWindowText(IntPtr hWnd, StringBuilder buffer, int capacity);
        [DllImport("user32.dll")]
        static extern bool GetCursorPos(out POINT point);
        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetClassName(IntPtr hwnd, StringBuilder buffer, int capacity);
        delegate bool EnumProc(IntPtr hwnd, IntPtr param);
        [DllImport("user32.dll")]
        static extern bool EnumChildWindows(IntPtr parent, EnumProc callback, IntPtr param);
        [DllImport("user32.dll")]
        static extern bool EnumWindows(EnumProc callback, IntPtr param);

        [StructLayout(LayoutKind.Sequential)]
        struct POINT { public int X; public int Y; }
        [StructLayout(LayoutKind.Sequential)]
        struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

        [DllImport("user32.dll")]
        static extern int GetWindowRgnBox(IntPtr hwnd, out RECT box);

        readonly JavaScriptSerializer serializer = new JavaScriptSerializer();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer marqueeTimer = new System.Windows.Forms.Timer();
        readonly StreamWriter output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
        readonly object outputLock = new object();
        readonly string previewPath = "";

        List<TrayItem> items = new List<TrayItem>();
        string labelDismiss = "Dismiss for now";
        string labelUntitled = "Untitled session";
        string labelStatusSamples = "";
        string trayName = "DeepSeek Harness";
        int focusPid = 0;

        bool shown = false;
        bool suppressUntilLeave = false;
        bool themeDark = false;
        BlinkOverlayForm blinkForm = null;
        bool blinkOn = false;
        bool blinkCovered = false;
        string lastBlinkError = "";
        int topIndex = 0;
        int hoverRow = -1;
        bool hoverFooter = false;
        int pollTick = 0;
        Rectangle iconScreen = Rectangle.Empty;
        Rectangle lastReportedIcon = Rectangle.Empty;
        volatile bool iconRefreshing = false;
        string foundTrayClass = "";
        string foundTrayName = "";
        int blinkX = 0, blinkY = 0, blinkCoverSide = 0;
        Rectangle popupScreen = Rectangle.Empty;
        DateTime outsideSince = DateTime.MinValue;
        DateTime marqueeStart = DateTime.UtcNow;
        bool marqueeActive = false;
        int previewOffsetMs = 0;
        string lastMarqueeDiag = "";

        float scale = 1f;
        int pad, rowH, footerH, visibleRows, listTop, listH, footerTop, totalH, cardW;
        float statusColW = 0f;

        bool draggingThumb = false;
        int dragOffset = 0;
        Rectangle dragTrack = Rectangle.Empty;
        Rectangle dragThumb = Rectangle.Empty;

        Font titleFont, statusFont, iconFont, footerFont;
        readonly StringFormat fmtTitle = new StringFormat(StringFormatFlags.NoWrap);
        readonly StringFormat fmtStatus = new StringFormat(StringFormatFlags.NoWrap);
        readonly StringFormat fmtIcon = new StringFormat(StringFormatFlags.NoWrap);
        readonly StringFormat fmtOne = new StringFormat(StringFormatFlags.NoWrap);

        Color colorBg, colorTitle, colorPreview, colorFooter, colorDivider, colorBorder, colorHover, colorTrack, colorThumb;

        public PopupForm(string previewPath, int previewOffsetMs)
        {
            this.previewPath = previewPath ?? "";
            this.previewOffsetMs = previewOffsetMs;
            Text = "DSH tray notifications";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            ControlBox = false;
            MaximizeBox = false;
            MinimizeBox = false;
            AutoScaleMode = AutoScaleMode.None;
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            fmtTitle.Trimming = StringTrimming.None;
            fmtTitle.LineAlignment = StringAlignment.Center;
            fmtTitle.FormatFlags |= StringFormatFlags.NoClip;
            fmtStatus.Trimming = StringTrimming.EllipsisCharacter;
            fmtStatus.LineAlignment = StringAlignment.Center;
            fmtStatus.FormatFlags |= StringFormatFlags.NoClip;
            fmtIcon.Alignment = StringAlignment.Center;
            fmtIcon.LineAlignment = StringAlignment.Center;
            fmtIcon.FormatFlags |= StringFormatFlags.NoClip;
            fmtOne.Trimming = StringTrimming.EllipsisCharacter;
            fmtOne.Alignment = StringAlignment.Far;
            fmtOne.FormatFlags |= StringFormatFlags.NoClip;

            timer.Interval = PollTickMs;
            timer.Tick += delegate(object sender, EventArgs args) { Poll(); };
            timer.Start();
            marqueeTimer.Interval = 33;
            marqueeTimer.Tick += delegate(object sender, EventArgs args)
            {
                if (shown && marqueeActive) Invalidate();
            };
            output.AutoFlush = true;
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW: no taskbar button
                cp.ExStyle |= 0x00000008; // WS_EX_TOPMOST
                cp.ClassStyle |= 0x00020000; // CS_DROPSHADOW (used when DWM rounding is not)
                cp.Style &= ~0x00C00000; // no caption
                return cp;
            }
        }

        int S(float logical)
        {
            return (int)Math.Round(logical * scale);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
            {
                float dpi = g.DpiX;
                if (dpi < 72f) dpi = 96f;
                scale = dpi / 96f;
            }
            int rounded = 2; // DWMWCP_ROUND
            try
            {
                DwmSetWindowAttribute(Handle, 33, ref rounded, 4);
            }
            catch { }
            BuildFonts();
            ApplyTheme(true);
        }

        void BuildFonts()
        {
            string family = "Microsoft YaHei UI";
            try { using (FontFamily probe = new FontFamily(family)) { } }
            catch { family = SystemFonts.MessageBoxFont.Name; }
            titleFont = new Font(family, 10.5f, FontStyle.Bold, GraphicsUnit.Point);
            statusFont = new Font(family, 9f, FontStyle.Regular, GraphicsUnit.Point);
            iconFont = new Font("Segoe UI Symbol", 9f, FontStyle.Bold, GraphicsUnit.Point);
            footerFont = new Font(family, 9.5f, FontStyle.Regular, GraphicsUnit.Point);
        }

        void ApplyTheme(bool force)
        {
            bool dark = false;
            try
            {
                object value = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1);
                if (value is int) dark = (int)value == 0;
            }
            catch { dark = false; }
            if (!force && dark == themeDark) return;
            themeDark = dark;
            if (dark)
            {
                colorBg = Color.FromArgb(255, 43, 44, 48);
                colorTitle = Color.FromArgb(255, 244, 244, 246);
                colorPreview = Color.FromArgb(255, 174, 176, 184);
                colorFooter = Color.FromArgb(255, 126, 170, 224);
                colorDivider = Color.FromArgb(255, 66, 68, 74);
                colorBorder = Color.FromArgb(255, 76, 78, 86);
                colorHover = Color.FromArgb(255, 59, 61, 67);
                colorTrack = Color.FromArgb(255, 62, 64, 70);
                colorThumb = Color.FromArgb(255, 108, 111, 120);
            }
            else
            {
                colorBg = Color.FromArgb(255, 248, 248, 250);
                colorTitle = Color.FromArgb(255, 30, 31, 34);
                colorPreview = Color.FromArgb(255, 112, 114, 122);
                colorFooter = Color.FromArgb(255, 65, 107, 158);
                colorDivider = Color.FromArgb(255, 220, 221, 226);
                colorBorder = Color.FromArgb(255, 212, 213, 219);
                colorHover = Color.FromArgb(255, 235, 237, 241);
                colorTrack = Color.FromArgb(255, 228, 229, 234);
                colorThumb = Color.FromArgb(255, 183, 186, 194);
            }
        }

        Color ToneColor(string tone)
        {
            bool dark = themeDark;
            switch ((tone ?? "").Trim().ToLowerInvariant())
            {
                case "done":
                case "goal": return dark ? Color.FromArgb(255, 126, 231, 135) : Color.FromArgb(255, 22, 163, 74);
                case "question": return dark ? Color.FromArgb(255, 96, 165, 250) : Color.FromArgb(255, 37, 99, 235);
                case "approval": return dark ? Color.FromArgb(255, 192, 132, 252) : Color.FromArgb(255, 147, 51, 234);
                case "warning": return dark ? Color.FromArgb(255, 251, 191, 36) : Color.FromArgb(255, 217, 119, 6);
                case "error":
                case "blocked": return dark ? Color.FromArgb(255, 248, 113, 113) : Color.FromArgb(255, 220, 38, 38);
                case "stopped":
                case "paused":
                case "interrupted": return dark ? Color.FromArgb(255, 180, 184, 192) : Color.FromArgb(255, 107, 114, 128);
                case "finished": return dark ? Color.FromArgb(255, 96, 165, 250) : Color.FromArgb(255, 37, 99, 235);
                default: return colorPreview;
            }
        }

        string ToneGlyph(string tone)
        {
            switch ((tone ?? "").Trim().ToLowerInvariant())
            {
                case "done":
                case "goal": return "\u2713";
                case "question": return "?";
                case "approval": return "!";
                case "warning": return "!";
                case "error":
                case "blocked": return "\u00d7";
                case "stopped": return "\u25a0";
                case "paused":
                case "interrupted": return "\u2161";
                case "finished": return "\u25cf";
                default: return "\u25cf";
            }
        }

        void SetTop(int value)
        {
            int maxTop = Math.Max(0, items.Count - MaxVisibleRows);
            value = Math.Max(0, Math.Min(maxTop, value));
            if (value == topIndex) return;
            topIndex = value;
            InvalidateRowArea();
        }

        // ---- stdin bridge -------------------------------------------------

        static string MapString(Dictionary<string, object> map, string key, string fallback)
        {
            object value;
            if (map.TryGetValue(key, out value) && value is string) return (string)value;
            return fallback;
        }

        public void ApplyJson(string line)
        {
            Dictionary<string, object> message;
            try { message = serializer.Deserialize<Dictionary<string, object>>(line); }
            catch { return; }
            if (message == null) return;
            if (MapString(message, "type", "") != "state") return;

            Dictionary<string, object> labels = null;
            object rawLabels;
            if (message.TryGetValue("labels", out rawLabels)) labels = rawLabels as Dictionary<string, object>;
            if (labels != null)
            {
                labelDismiss = MapString(labels, "dismiss", labelDismiss);
                labelUntitled = MapString(labels, "untitled", labelUntitled);
                labelStatusSamples = MapString(labels, "statusSamples", labelStatusSamples);
                statusColW = 0f;
                trayName = MapString(labels, "trayName", trayName);
                int parsedPid;
                if (int.TryParse(MapString(labels, "focusPid", ""), out parsedPid) && parsedPid > 0) focusPid = parsedPid;
            }

            List<TrayItem> next = new List<TrayItem>();
            object rawItems;
            if (message.TryGetValue("items", out rawItems))
            {
                IEnumerable list = rawItems as IEnumerable;
                if (list != null && !(rawItems is string))
                {
                    foreach (object entry in list)
                    {
                        Dictionary<string, object> map = entry as Dictionary<string, object>;
                        if (map == null) continue;
                        TrayItem item = new TrayItem();
                        item.Id = MapString(map, "id", "");
                        item.SessionId = MapString(map, "sessionId", "");
                        item.Kind = MapString(map, "kind", "");
                        item.Title = MapString(map, "title", "");
                        item.Status = MapString(map, "status", "");
                        item.Detail = MapString(map, "detail", "");
                        item.Tone = MapString(map, "tone", "");
                        next.Add(item);
                    }
                }
            }
            items = next;
            topIndex = Math.Min(topIndex, Math.Max(0, items.Count - MaxVisibleRows));
            if (items.Count == 0)
            {
                HidePopup();
                HideBlink();
                Invalidate();
                return;
            }
            if (!string.IsNullOrEmpty(previewPath))
            {
                // Test-only render: draw the same card to a PNG without needing a real hover.
                iconScreen = new Rectangle(200, 200, 48, 48);
                topIndex = 0;
                ApplyTheme(true);
                ShowPopup();
                RenderPreview();
                RECT regionBox;
                int regionType = GetWindowRgnBox(Handle, out regionBox);
                SendDiag("preview width=" + Width + " height=" + Height + " card=" + cardW + "x" + totalH
                    + " region=" + regionType + ":" + regionBox.Left + "," + regionBox.Top + "," + regionBox.Right + "," + regionBox.Bottom);
                ExitNow();
                return;
            }
            if (shown)
            {
                LayoutPopup();
                Invalidate();
            }
            UpdateBlink();
        }

        public void ExitNow()
        {
            timer.Stop();
            HidePopup();
            Close();
            Application.ExitThread();
        }

        void SendOpen(string sessionId)
        {
            if (string.IsNullOrEmpty(sessionId)) return;
            Dictionary<string, object> message = new Dictionary<string, object>();
            message["type"] = "open";
            message["sessionId"] = sessionId;
            try
            {
                lock (outputLock) output.WriteLine(serializer.Serialize(message));
            }
            catch { }
        }

        IntPtr FindDshWindow()
        {
            IntPtr preferred = IntPtr.Zero;
            IntPtr titled = IntPtr.Zero;
            IntPtr fallback = IntPtr.Zero;
            EnumWindows(delegate(IntPtr hwnd, IntPtr param)
            {
                try
                {
                    if (GetWindow(hwnd, 4) != IntPtr.Zero) return true; // GW_OWNER
                    StringBuilder title = new StringBuilder(512);
                    GetWindowText(hwnd, title, title.Capacity);
                    if (title.Length == 0) return true;
                    uint pid;
                    GetWindowThreadProcessId(hwnd, out pid);
                    StringBuilder cls = new StringBuilder(256);
                    GetClassName(hwnd, cls, cls.Capacity);
                    bool chrome = cls.ToString().StartsWith("Chrome_WidgetWin_1", StringComparison.Ordinal);
                    if (focusPid > 0 && (int)pid == focusPid)
                    {
                        if (chrome) { preferred = hwnd; return false; }
                        if (titled == IntPtr.Zero) titled = hwnd;
                        return true;
                    }
                    if (chrome && fallback == IntPtr.Zero)
                    {
                        string processName = "";
                        try { processName = System.Diagnostics.Process.GetProcessById((int)pid).ProcessName; }
                        catch { }
                        if (processName.IndexOf("DeepSeek Harness", StringComparison.OrdinalIgnoreCase) >= 0) fallback = hwnd;
                    }
                }
                catch { }
                return true;
            }, IntPtr.Zero);
            if (preferred != IntPtr.Zero) return preferred;
            if (titled != IntPtr.Zero) return titled;
            return fallback;
        }

        // The hover card is deliberately no-activate, so the click belongs to
        // this helper process, not to DSH. The dsh://open hand-off can only ask
        // the running app to focus itself, which Windows may deny. Raise the
        // window here, while this process still owns the click.
        void BringDshToForeground()
        {
            try
            {
                IntPtr target = FindDshWindow();
                if (target == IntPtr.Zero)
                {
                    SendDiag("focus skipped: DSH window not found");
                    return;
                }
                bool iconic = IsIconic(target);
                bool visible = IsWindowVisible(target);
                if (iconic) ShowWindow(target, 9); // SW_RESTORE
                else if (!visible) ShowWindow(target, 5); // SW_SHOW
                uint pid;
                GetWindowThreadProcessId(target, out pid);
                bool allowed = pid != 0 && AllowSetForegroundWindow(pid);
                bool raised = SetForegroundWindow(target);
                BringWindowToTop(target);
                bool foreground = GetForegroundWindow() == target;
                SendDiag("focus pid=" + pid + " iconic=" + iconic.ToString() + " visible=" + visible.ToString()
                    + " allow=" + allowed.ToString() + " set=" + raised.ToString() + " foreground=" + foreground.ToString());
            }
            catch (Exception error)
            {
                SendDiag("focus failed " + error.GetType().Name);
            }
        }

        void SendDiag(string text)
        {
            try
            {
                Dictionary<string, object> message = new Dictionary<string, object>();
                message["type"] = "diag";
                message["text"] = text;
                lock (outputLock) output.WriteLine(serializer.Serialize(message));
            }
            catch { }
        }

        void RenderPreview()
        {
            try
            {
                int w = Math.Max(1, Width);
                int h = Math.Max(1, Height);
                using (Bitmap bitmap = new Bitmap(w, h, PixelFormat.Format32bppArgb))
                {
                    bitmap.SetResolution(96f * scale, 96f * scale);
                    using (Graphics g = Graphics.FromImage(bitmap))
                    {
                        g.Clear(Color.Transparent);
                        PaintCard(g);
                    }
                    if (lastMarqueeDiag.Length > 0) SendDiag("preview notes " + lastMarqueeDiag);
                    bitmap.Save(previewPath, ImageFormat.Png);
                }
            }
            catch { }
        }

        // ---- tray icon discovery -----------------------------------------

        Rectangle FindTrayIcon()
        {
            try
            {
                foundTrayClass = "";
                foundTrayName = "";
                IntPtr tray = FindWindow("Shell_TrayWnd", null);
                if (tray == IntPtr.Zero) return Rectangle.Empty;
                List<IntPtr> scopes = new List<IntPtr>();
                EnumChildWindows(tray, delegate(IntPtr hwnd, IntPtr param)
                {
                    try
                    {
                        StringBuilder sb = new StringBuilder(128);
                        GetClassName(hwnd, sb, 128);
                        if (sb.ToString() == "Windows.UI.Input.InputSite.WindowClass") scopes.Add(hwnd);
                    }
                    catch { }
                    return true;
                }, IntPtr.Zero);
                // Windows 10 keeps tray icons in a classic toolbar; Windows 11
                // exposes them under the XAML input site. Both are scoped, quick
                // subtrees: never search the whole desktop (that hangs for long).
                IntPtr notify = FindWindowEx(tray, IntPtr.Zero, "TrayNotifyWnd", null);
                IntPtr pager = FindWindowEx(notify, IntPtr.Zero, "SysPager", null);
                IntPtr toolbar = FindWindowEx(pager, IntPtr.Zero, "ToolbarWindow32", null);
                if (toolbar != IntPtr.Zero) scopes.Add(toolbar);
                for (int i = 0; i < scopes.Count; i++)
                {
                    try
                    {
                        AutomationElement scope = AutomationElement.FromHandle(scopes[i]);
                        if (scope == null) continue;
                        Rectangle found = SearchTrayChildren(scope, 0);
                        if (!found.IsEmpty) return found;
                    }
                    catch { }
                }
            }
            catch { }
            return Rectangle.Empty;
        }

        bool MatchesTrayName(string name)
        {
            string target = (trayName ?? "").Trim();
            if (target.Length == 0) target = "DeepSeek Harness";
            return name.IndexOf(target, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        Rectangle SearchTrayChildren(AutomationElement parent, int depth)
        {
            try
            {
                TreeWalker walker = TreeWalker.ControlViewWalker;
                AutomationElement child = walker.GetFirstChild(parent);
                while (child != null)
                {
                    try
                    {
                        string cls = (child.Current.ClassName ?? "").Trim();
                        // Only the notification area buttons, never the app
                        // buttons in the taskbar list (they may carry a window
                        // title such as "DeepSeek Harness - 1 running window").
                        bool trayButton = cls.StartsWith("SystemTray.", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(cls, "NotifyItemIcon", StringComparison.OrdinalIgnoreCase);
                        string name = (child.Current.Name ?? "").Trim();
                        if (trayButton && name.Length > 0 && MatchesTrayName(name))
                        {
                            System.Windows.Rect r = child.Current.BoundingRectangle;
                            if (!r.IsEmpty && r.Width > 0 && r.Height > 0)
                            {
                                Rectangle rect = Rectangle.Round(new RectangleF((float)r.X, (float)r.Y, (float)r.Width, (float)r.Height));
                                if (rect.Width > 0 && rect.Height > 0)
                                {
                                    foundTrayClass = cls;
                                    foundTrayName = name;
                                    return rect;
                                }
                            }
                        }
                        if (depth < 3)
                        {
                            Rectangle deeper = SearchTrayChildren(child, depth + 1);
                            if (!deeper.IsEmpty) return deeper;
                        }
                    }
                    catch { }
                    child = walker.GetNextSibling(child);
                }
            }
            catch { }
            return Rectangle.Empty;
        }

        void ApplyRefreshedIcon(Rectangle found)
        {
            Rectangle previous = lastReportedIcon;
            lastReportedIcon = found;
            if (found != previous)
            {
                if (found.IsEmpty) SendDiag("icon missing");
                else SendDiag("icon found at " + found.Width + "x" + found.Height + " " + found.X + "," + found.Y + " class=" + foundTrayClass + " name=" + foundTrayName);
            }
            if (found.IsEmpty)
            {
                iconScreen = Rectangle.Empty;
                return;
            }
            iconScreen = found;
        }

        void RequestIconRefresh()
        {
            if (iconRefreshing) return;
            iconRefreshing = true;
            // Walking the taskbar's UIA tree can take hundreds of milliseconds.
            // Keep it off the UI thread so the tray blink keeps ticking on time.
            ThreadPool.QueueUserWorkItem(delegate
            {
                Rectangle found = Rectangle.Empty;
                try { found = FindTrayIcon(); }
                catch { }
                try
                {
                    BeginInvoke((Action)(delegate
                    {
                        iconRefreshing = false;
                        if (IsDisposed) return;
                        ApplyRefreshedIcon(found);
                    }));
                }
                catch { iconRefreshing = false; }
            });
        }

        // ---- show / hide / geometry --------------------------------------

        void ComputeMetrics()
        {
            pad = S(8f);
            rowH = S(40f);
            footerH = S(38f);
            visibleRows = Math.Min(items.Count, MaxVisibleRows);
            cardW = S(300f);
            listTop = pad;
            listH = visibleRows * rowH;
            footerTop = listTop + listH;
            totalH = footerTop + S(1f) + footerH + pad;
        }

        Rectangle TrackRect()
        {
            if (items.Count <= MaxVisibleRows) return Rectangle.Empty;
            if (visibleRows <= 0) return Rectangle.Empty;
            return new Rectangle(Width - S(9f), listTop + S(8f), S(4f), Math.Max(S(8f), listH - S(16f)));
        }

        Rectangle ThumbRect()
        {
            Rectangle track = TrackRect();
            if (track.IsEmpty) return Rectangle.Empty;
            int maxTop = items.Count - visibleRows;
            int thumbH = Math.Max(S(24f), (int)((long)track.Height * visibleRows / Math.Max(1, items.Count)));
            thumbH = Math.Min(track.Height, thumbH);
            int y = track.Top;
            if (maxTop > 0 && track.Height > thumbH)
                y = track.Top + (int)((long)(track.Height - thumbH) * topIndex / maxTop);
            return new Rectangle(track.X, y, track.Width, thumbH);
        }

        void LayoutPopup()
        {
            if (items.Count == 0) return;
            ComputeMetrics();
            int centerX = iconScreen.IsEmpty ? Screen.PrimaryScreen.WorkingArea.Right - S(60f) : iconScreen.Left + iconScreen.Width / 2;
            int centerY = iconScreen.IsEmpty ? Screen.PrimaryScreen.WorkingArea.Bottom - S(30f) : iconScreen.Top + iconScreen.Height / 2;
            Screen screen = Screen.FromPoint(new Point(centerX, centerY));
            Rectangle work = screen.WorkingArea;
            int x = centerX - cardW / 2;
            x = Math.Max(work.Left + S(6f), Math.Min(x, work.Right - cardW - S(6f)));
            int y = work.Bottom - totalH - S(6f);
            if (y < work.Top + S(6f)) y = work.Top + S(6f);
            popupScreen = new Rectangle(x, y, cardW, totalH);
            SetWindowPos(Handle, new IntPtr(-1), x, y, cardW, totalH, SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_SHOWWINDOW);
            // WinForms keeps the old window region when code moves the form with
            // SetWindowPos, which clipped a grown card at its initial 300x300.
            // Re-apply the rounded shape for the exact bounds every time.
            ApplyCardRegion(cardW, totalH);
        }

        void ShowPopup()
        {
            if (items.Count == 0 || shown) return;
            ApplyTheme(false);
            shown = true;
            marqueeStart = DateTime.UtcNow;
            marqueeActive = false;
            marqueeTimer.Start();
            suppressUntilLeave = false;
            hoverRow = -1;
            hoverFooter = false;
            outsideSince = DateTime.MinValue;
            LayoutPopup();
            Invalidate();
        }

        void HidePopup()
        {
            marqueeTimer.Stop();
            marqueeActive = false;
            draggingThumb = false;
            hoverRow = -1;
            hoverFooter = false;
            if (!shown) return;
            shown = false;
            ShowWindow(Handle, 0); // SW_HIDE
        }

        void InvalidateRowArea()
        {
            if (!shown) return;
            Invalidate();
        }

        void UpdateBlink()
        {
            try
            {
                if (items.Count == 0 || iconScreen.IsEmpty)
                {
                    HideBlink();
                    return;
                }
                int baseSize = Math.Min(iconScreen.Width, iconScreen.Height);
                if (baseSize <= 0)
                {
                    HideBlink();
                    return;
                }
                // WeChat-like blink: keep the real icon untouched, then cover
                // its whole glyph with a click-through patch of taskbar pixels
                // for half of every second. A cover slightly larger than the
                // glyph also hides the anti-aliased rim; nothing is drawn outside.
                int coverSide = Math.Max(16, (int)Math.Round(baseSize * 0.6f));
                int centerX = iconScreen.Left + iconScreen.Width / 2;
                int centerY = iconScreen.Top + iconScreen.Height / 2;
                uint phase = unchecked((uint)Environment.TickCount) % (uint)BlinkPeriodMs;
                bool cover = phase >= (uint)(BlinkPeriodMs / 2);
                if (!cover)
                {
                    bool changed = !blinkOn || blinkCovered;
                    if (blinkCovered && blinkForm != null) blinkForm.HideOverlay();
                    blinkCovered = false;
                    lastBlinkError = "";
                    if (changed)
                    {
                        SendDiag("blink show at " + centerX + "," + centerY + " side=" + coverSide);
                    }
                    blinkOn = true;
                    return;
                }
                if (blinkForm == null) blinkForm = new BlinkOverlayForm();
                int coverX = centerX - coverSide / 2;
                int coverY = centerY - coverSide / 2;
                if (!blinkCovered || blinkX != coverX || blinkY != coverY || blinkCoverSide != coverSide)
                {
                    // Sampling the ring must not see our own previous cover.
                    if (blinkCovered) blinkForm.HideOverlay();
                    bool presented = blinkForm.PresentCover(coverX, coverY, coverSide);
                    if (!presented)
                    {
                        string error = blinkForm.LastError;
                        blinkForm.HideOverlay();
                        blinkCovered = false;
                        if (blinkOn) blinkOn = false;
                        if (error != lastBlinkError)
                        {
                            lastBlinkError = error;
                            SendDiag("blink failed " + error);
                        }
                        return;
                    }
                    blinkX = coverX;
                    blinkY = coverY;
                    blinkCoverSide = coverSide;
                }
                lastBlinkError = "";
                if (!blinkOn || !blinkCovered)
                {
                    SendDiag("blink hide at " + centerX + "," + centerY + " side=" + coverSide);
                }
                blinkOn = true;
                blinkCovered = true;
            }
            catch (Exception ex)
            {
                try { if (blinkForm != null) blinkForm.HideOverlay(); } catch { }
                blinkCovered = false;
                if (blinkOn)
                {
                    blinkOn = false;
                    SendDiag("blink failed " + ex.GetType().Name);
                }
            }
        }

        void HideBlink()
        {
            if (blinkForm != null) blinkForm.HideOverlay();
            blinkCovered = false;
            if (blinkOn)
            {
                blinkOn = false;
                SendDiag("blink off");
            }
        }

        void DisposeBlink()
        {
            blinkOn = false;
            blinkCovered = false;
            if (blinkForm != null)
            {
                try { blinkForm.Dispose(); } catch { }
                blinkForm = null;
            }
        }

        // ---- polling / hover logic ---------------------------------------

        void Poll()
        {
            pollTick++;
            if (pollTick % UiaRefreshTicks == 0 || (iconScreen.IsEmpty && (pollTick == 1 || pollTick % 3 == 0))) RequestIconRefresh();
            UpdateBlink();

            POINT raw;
            Point cursor;
            if (GetCursorPos(out raw)) cursor = new Point(raw.X, raw.Y);
            else cursor = Cursor.Position;

            bool overIcon = !iconScreen.IsEmpty && iconScreen.Contains(cursor);
            bool overPopup = shown && popupScreen.Contains(cursor);

            if (suppressUntilLeave)
            {
                if (!overIcon) suppressUntilLeave = false;
            }
            else if (overIcon && items.Count > 0 && !shown)
            {
                ShowPopup();
                overPopup = shown && popupScreen.Contains(cursor);
            }

            if (!shown) return;

            if (items.Count == 0)
            {
                HidePopup();
                return;
            }

            if (overIcon || overPopup)
            {
                outsideSince = DateTime.MinValue;
            }
            else
            {
                if (outsideSince == DateTime.MinValue) outsideSince = DateTime.UtcNow;
                else if ((DateTime.UtcNow - outsideSince).TotalMilliseconds > HoverGraceMs)
                {
                    HidePopup();
                    return;
                }
            }

            int newHoverRow = -1;
            bool newHoverFooter = false;
            if (overPopup)
            {
                Point local = new Point(cursor.X - popupScreen.Left, cursor.Y - popupScreen.Top);
                if (!draggingThumb && local.Y >= listTop && local.Y < listTop + listH)
                {
                    int row = (local.Y - listTop) / Math.Max(1, rowH);
                    int index = row;
                    if (index >= 0 && index < visibleRows) newHoverRow = index;
                }
                else if (local.Y >= footerTop + 1 && local.Y < totalH)
                {
                    newHoverFooter = true;
                }
            }
            if (newHoverRow != hoverRow || newHoverFooter != hoverFooter)
            {
                hoverRow = newHoverRow;
                hoverFooter = newHoverFooter;
                Invalidate();
            }
        }

        // ---- mouse / wheel -----------------------------------------------

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_MOUSEWHEEL && items.Count > MaxVisibleRows)
            {
                int delta = (short)((m.WParam.ToInt64() >> 16) & 0xFFFF);
                int step = Math.Max(1, Math.Abs(delta) / 120) * (delta > 0 ? -1 : 1);
                SetTop(topIndex + step);
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (!shown || e.Button != MouseButtons.Left) return;
            if (TryScrollbarDown(e.Location)) return;

            if (e.Y >= listTop && e.Y < listTop + listH)
            {
                int row = (e.Y - listTop) / Math.Max(1, rowH);
                int index = topIndex + row;
                if (row >= 0 && row < visibleRows && index >= 0 && index < items.Count)
                {
                    TrayItem item = items[index];
                    string session = item.SessionId;
                    HidePopup();
                    suppressUntilLeave = true; // stay closed while the cursor is still on the icon
                    if (!string.IsNullOrEmpty(session))
                    {
                        BringDshToForeground();
                        SendOpen(session);
                    }
                }
                return;
            }
            if (e.Y >= footerTop + 1)
            {
                HidePopup();
                suppressUntilLeave = true;
            }
        }

        bool TryScrollbarDown(Point point)
        {
            Rectangle track = TrackRect();
            if (track.IsEmpty) return false;
            Rectangle grab = new Rectangle(track.Left - S(8f), track.Top, track.Width + S(12f), track.Height);
            if (!grab.Contains(point)) return false;
            Rectangle thumb = ThumbRect();
            if (thumb.Contains(point))
            {
                draggingThumb = true;
                dragOffset = point.Y - thumb.Top;
                dragTrack = track;
                dragThumb = thumb;
                Capture = true;
            }
            else
            {
                SetTop(point.Y < thumb.Top ? topIndex - visibleRows : topIndex + visibleRows);
            }
            return true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!shown) return;
            if (draggingThumb)
            {
                int span = dragTrack.Height - dragThumb.Height;
                if (span > 0)
                {
                    float ratio = (float)(e.Y - dragOffset - dragTrack.Top) / span;
                    ratio = Math.Max(0f, Math.Min(1f, ratio));
                    int maxTop = Math.Max(0, items.Count - visibleRows);
                    SetTop((int)Math.Round(ratio * maxTop));
                }
                return;
            }
            int row = -1;
            bool footer = false;
            if (e.Y >= listTop && e.Y < listTop + listH)
            {
                int candidate = (e.Y - listTop) / Math.Max(1, rowH);
                if (candidate >= 0 && candidate < visibleRows) row = candidate;
            }
            else if (e.Y >= footerTop + 1)
            {
                footer = true;
            }
            if (row != hoverRow || footer != hoverFooter)
            {
                hoverRow = row;
                hoverFooter = footer;
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (draggingThumb)
            {
                draggingThumb = false;
                Capture = false;
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hoverRow != -1 || hoverFooter)
            {
                hoverRow = -1;
                hoverFooter = false;
                Invalidate();
            }
        }

        // ---- painting ----------------------------------------------------

        static GraphicsPath RoundedRect(RectangleF rect, float radius)
        {
            GraphicsPath path = new GraphicsPath();
            float d = radius * 2f;
            if (d <= 0.5f || rect.Width < d || rect.Height < d)
            {
                path.AddRectangle(rect);
                return path;
            }
            path.AddArc(rect.Left, rect.Top, d, d, 180, 90);
            path.AddArc(rect.Right - d, rect.Top, d, d, 270, 90);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            path.AddArc(rect.Left, rect.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        void ApplyCardRegion(int width, int height)
        {
            if (!IsHandleCreated || width <= 0 || height <= 0) return;
            using (GraphicsPath path = RoundedRect(new RectangleF(0, 0, width, height), S(11f)))
            {
                Region previous = Region;
                Region = new Region(path);
                if (previous != null) previous.Dispose();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            PaintCard(e.Graphics);
        }

        void EnsureStatusMetrics(Graphics g)
        {
            if (statusColW > 0f) return;
            float maxW = 0f;
            if (!string.IsNullOrEmpty(labelStatusSamples))
            {
                string[] samples = labelStatusSamples.Split('\u001f');
                for (int i = 0; i < samples.Length; i++)
                {
                    string sample = samples[i].Trim();
                    if (sample.Length == 0) continue;
                    float width = g.MeasureString(sample, statusFont, new SizeF(100000f, rowH), fmtStatus).Width;
                    if (width > maxW) maxW = width;
                }
            }
            if (maxW <= 0f) maxW = S(72f);
            statusColW = S(16f) + S(5f) + maxW + S(2f);
        }

        float MarqueeOffset(float overflow, int slot, double elapsedMs)
        {
            if (overflow <= 0f) return 0f;
            float speed = Math.Max(1f, (float)S(44f));
            float pauseMs = 800f;
            float travelMs = overflow / speed * 1000f;
            float cycleMs = 2f * pauseMs + 2f * travelMs;
            double local = (elapsedMs + slot * 500.0) % cycleMs;
            if (local < 0.0) local += cycleMs;
            if (local < pauseMs) return 0f;
            if (local < pauseMs + travelMs) return -overflow * (float)((local - pauseMs) / travelMs);
            if (local < 2f * pauseMs + travelMs) return -overflow;
            return -overflow * (1f - (float)((local - (2.0 * pauseMs + travelMs)) / travelMs));
        }

        void PaintCard(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);

            using (GraphicsPath bgPath = RoundedRect(new RectangleF(0, 0, Width, Height), S(11f)))
            using (SolidBrush bgBrush = new SolidBrush(colorBg))
                g.FillPath(bgBrush, bgPath);

            if (items.Count == 0) return;

            // Hovered row.
            if (hoverRow >= 0 && hoverRow < visibleRows)
            {
                RectangleF hover = new RectangleF(S(5f), listTop + hoverRow * rowH + S(3f), Width - S(10f), rowH - S(6f));
                using (GraphicsPath hp = RoundedRect(hover, S(7f)))
                using (SolidBrush brush = new SolidBrush(colorHover))
                    g.FillPath(brush, hp);
            }

            EnsureStatusMetrics(g);
            float textLeft = S(16f);
            float iconSlot = S(16f);
            float iconGap = S(5f);
            float statusTextLeft = textLeft + iconSlot + iconGap;
            float statusTextW = Math.Max(S(20f), statusColW - iconSlot - iconGap);
            float titleLeft = textLeft + statusColW + S(10f);
            float textRight = S(14f) + (items.Count > MaxVisibleRows ? S(8f) : 0f);
            float titleW = Math.Max(S(30f), Width - titleLeft - textRight);
            float footerW = Width - textLeft - S(15f);
            double elapsedMs = previewPath.Length > 0 ? (double)previewOffsetMs : (DateTime.UtcNow - marqueeStart).TotalMilliseconds;
            bool anyMarquee = false;
            StringBuilder notes = previewPath.Length > 0 ? new StringBuilder() : null;
            using (SolidBrush titleBrush = new SolidBrush(colorTitle))
            using (SolidBrush statusBrush = new SolidBrush(colorPreview))
            {
                for (int slot = 0; slot < visibleRows; slot++)
                {
                    int index = topIndex + slot;
                    if (index < 0 || index >= items.Count) continue;
                    TrayItem item = items[index];
                    int y = listTop + slot * rowH;
                    string tone = (item.Tone ?? "").Trim();
                    if (tone.Length == 0) tone = "info";
                    RectangleF iconRect = new RectangleF(textLeft, y, iconSlot, rowH);
                    using (SolidBrush iconBrush = new SolidBrush(ToneColor(tone)))
                        g.DrawString(ToneGlyph(tone), iconFont, iconBrush, iconRect, fmtIcon);

                    string status = (item.Status ?? "").Trim();
                    RectangleF statusRect = new RectangleF(statusTextLeft, y, statusTextW, rowH);
                    g.DrawString(status, statusFont, statusBrush, statusRect, fmtStatus);

                    string title = (item.Title ?? "").Trim();
                    if (title.Length == 0) title = labelUntitled;
                    float measured = g.MeasureString(title, titleFont, new SizeF(100000f, rowH), fmtTitle).Width;
                    float overflow = measured - titleW;
                    float offset = 0f;
                    if (overflow > 0.5f)
                    {
                        overflow += S(3f);
                        offset = MarqueeOffset(overflow, slot, elapsedMs);
                        anyMarquee = true;
                    }
                    else
                    {
                        overflow = 0f;
                    }
                    RectangleF titleClip = new RectangleF(titleLeft, y, titleW, rowH);
                    GraphicsState saved = g.Save();
                    g.SetClip(titleClip, CombineMode.Intersect);
                    RectangleF titleRect = new RectangleF(titleLeft + offset, y, measured + S(8f), rowH);
                    g.DrawString(title, titleFont, titleBrush, titleRect, fmtTitle);
                    g.Restore(saved);
                    if (notes != null)
                    {
                        notes.Append("slot=").Append(slot)
                            .Append(" overflow=").Append((int)Math.Round(overflow))
                            .Append(" offset=").Append((int)Math.Round(offset))
                            .Append("; ");
                    }
                }
            }
            marqueeActive = anyMarquee;
            if (notes != null)
            {
                lastMarqueeDiag = "statusCol=" + ((int)Math.Round(statusColW))
                    + " titleLeft=" + ((int)Math.Round(titleLeft))
                    + " titleW=" + ((int)Math.Round(titleW))
                    + " marquee=" + (anyMarquee ? "1" : "0")
                    + " rows " + notes.ToString();
            }

            // Divider above the footer.
            float lineY = footerTop + 0.5f;
            using (Pen line = new Pen(colorDivider, 1f))
                g.DrawLine(line, pad, lineY, Width - pad, lineY);

            // Dismiss footer.
            using (SolidBrush footerBrush = new SolidBrush(colorFooter))
            {
                RectangleF footerRect = new RectangleF(textLeft, footerTop + 1 + S(8f), footerW, footerH - S(6f));
                g.DrawString(labelDismiss, footerFont, footerBrush, footerRect, fmtOne);
            }

            // Scrollbar.
            Rectangle track = TrackRect();
            if (!track.IsEmpty)
            {
                Rectangle thumb = ThumbRect();
                using (GraphicsPath tp = RoundedRect(new RectangleF(track.X, track.Y, track.Width, track.Height), track.Width / 2f))
                using (SolidBrush tb = new SolidBrush(colorTrack))
                    g.FillPath(tb, tp);
                using (GraphicsPath hp = RoundedRect(new RectangleF(thumb.X, thumb.Y, thumb.Width, thumb.Height), thumb.Width / 2f))
                using (SolidBrush hb = new SolidBrush(colorThumb))
                    g.FillPath(hb, hp);
            }

            // Border.
            using (GraphicsPath borderPath = RoundedRect(new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f), S(11f)))
            using (Pen border = new Pen(colorBorder, 1f))
                g.DrawPath(border, borderPath);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (IsHandleCreated && Width > 0 && Height > 0) ApplyCardRegion(Width, Height);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            timer.Stop();
            marqueeTimer.Stop();
            DisposeBlink();
            base.OnFormClosed(e);
        }
    }

    // A click-through layered cover used as the "gone" half of the tray blink.
    // Electron owns the real icon, so the helper hides it by covering the glyph
    // with taskbar pixels sampled from the ring around it. No icon is redrawn
    // and nothing is painted outside the covered area. Pixels are premultiplied
    // BGRA pushed with UpdateLayeredWindow.
    class BlinkOverlayForm : Form
    {
        const int WS_EX_TOPMOST = 0x00000008;
        const int WS_EX_TRANSPARENT = 0x00000020;
        const int WS_EX_TOOLWINDOW = 0x00000080;
        const int WS_EX_LAYERED = 0x00080000;
        const int WS_EX_NOACTIVATE = 0x08000000;
        const int ULW_ALPHA = 2;
        const byte AC_SRC_OVER = 0;
        const byte AC_SRC_ALPHA = 1;
        const int SW_HIDE = 0;
        const int SW_SHOWNOACTIVATE = 4;

        [StructLayout(LayoutKind.Sequential)]
        struct POINT { public int X; public int Y; }
        [StructLayout(LayoutKind.Sequential)]
        struct SIZE { public int cx; public int cy; }
        [StructLayout(LayoutKind.Sequential)]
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

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);
        [DllImport("user32.dll")]
        static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")]
        static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
        [DllImport("user32.dll")]
        static extern bool ShowWindow(IntPtr hwnd, int cmd);
        [DllImport("gdi32.dll")]
        static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")]
        static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")]
        static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll")]
        static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport("gdi32.dll")]
        static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")]
        static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int width, int height,
            IntPtr hdcSrc, int xSrc, int ySrc, int rop);

        int[] framePixels;
        IntPtr memDc = IntPtr.Zero;
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr oldBitmap = IntPtr.Zero;
        IntPtr pixels = IntPtr.Zero;
        int bitmapSide;
        bool nativeVisible = false;
        string lastError = "";

        public string LastError { get { return lastError; } }

        public BlinkOverlayForm()
        {
            Text = "DSH tray blink";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            ControlBox = false;
            MinimizeBox = false;
            MaximizeBox = false;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Color.Black;
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_TOPMOST | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_NOACTIVATE;
                cp.Style &= ~0x00C00000;
                return cp;
            }
        }

        void ReleaseBitmap()
        {
            if (memDc != IntPtr.Zero && oldBitmap != IntPtr.Zero)
            {
                SelectObject(memDc, oldBitmap);
                oldBitmap = IntPtr.Zero;
            }
            if (hBitmap != IntPtr.Zero)
            {
                DeleteObject(hBitmap);
                hBitmap = IntPtr.Zero;
            }
            if (memDc != IntPtr.Zero)
            {
                DeleteDC(memDc);
                memDc = IntPtr.Zero;
            }
            pixels = IntPtr.Zero;
            framePixels = null;
            bitmapSide = 0;
        }

        bool EnsureBitmap(int side)
        {
            lastError = "";
            if (memDc != IntPtr.Zero && bitmapSide == side && framePixels != null) return true;
            ReleaseBitmap();
            memDc = CreateCompatibleDC(IntPtr.Zero);
            if (memDc == IntPtr.Zero)
            {
                lastError = "dc unavailable";
                return false;
            }
            BITMAPINFO info = new BITMAPINFO();
            info.bmiHeader.biSize = (uint)Marshal.SizeOf(typeof(BITMAPINFOHEADER));
            info.bmiHeader.biWidth = side;
            info.bmiHeader.biHeight = -side;
            info.bmiHeader.biPlanes = 1;
            info.bmiHeader.biBitCount = 32;
            info.bmiHeader.biCompression = 0; // BI_RGB
            IntPtr data;
            hBitmap = CreateDIBSection(memDc, ref info, 0, out data, IntPtr.Zero, 0);
            if (hBitmap == IntPtr.Zero)
            {
                DeleteDC(memDc);
                memDc = IntPtr.Zero;
                lastError = "dib unavailable";
                return false;
            }
            oldBitmap = SelectObject(memDc, hBitmap);
            pixels = data;
            framePixels = new int[side * side];
            bitmapSide = side;
            return true;
        }

        // Average one line of 32-bit BGRX pixels already copied off the screen.
        static bool SampleLine(int[] pixels, int width, int startX, int startY, int stepX, int stepY, int count,
            out double red, out double green, out double blue)
        {
            red = green = blue = 0.0;
            long sumR = 0, sumG = 0, sumB = 0;
            for (int i = 0; i < count; i++)
            {
                int offset = (startY + stepY * i) * width + startX + stepX * i;
                uint pixel = unchecked((uint)pixels[offset]);
                sumR += (long)(pixel & 0xFFu);
                sumG += (long)((pixel >> 8) & 0xFFu);
                sumB += (long)((pixel >> 16) & 0xFFu);
            }
            if (count <= 0) return false;
            red = (double)sumR / count;
            green = (double)sumG / count;
            blue = (double)sumB / count;
            return true;
        }

        // Paint the cover with a smooth gradient fitted to the taskbar pixels
        // just outside it, so hiding the glyph does not leave a flat-colored
        // square against the tray's acrylic background or hover highlight.
        bool FillCover(int side, int x, int y, IntPtr screenDc)
        {
            const int gap = 2;
            int span = side + gap * 2;
            int[] sample = new int[span * span];
            IntPtr sampleDc = IntPtr.Zero;
            IntPtr sampleDib = IntPtr.Zero;
            IntPtr sampleOld = IntPtr.Zero;
            IntPtr sampleBits = IntPtr.Zero;
            try
            {
                sampleDc = CreateCompatibleDC(screenDc);
                if (sampleDc == IntPtr.Zero)
                {
                    lastError = "sample dc unavailable";
                    return false;
                }
                BITMAPINFO info = new BITMAPINFO();
                info.bmiHeader.biSize = (uint)Marshal.SizeOf(typeof(BITMAPINFOHEADER));
                info.bmiHeader.biWidth = span;
                info.bmiHeader.biHeight = -span;
                info.bmiHeader.biPlanes = 1;
                info.bmiHeader.biBitCount = 32;
                info.bmiHeader.biCompression = 0; // BI_RGB
                sampleDib = CreateDIBSection(screenDc, ref info, 0, out sampleBits, IntPtr.Zero, 0);
                if (sampleDib == IntPtr.Zero)
                {
                    lastError = "sample dib unavailable";
                    return false;
                }
                sampleOld = SelectObject(sampleDc, sampleDib);
                if (sampleOld == IntPtr.Zero)
                {
                    lastError = "sample select failed";
                    return false;
                }
                if (!BitBlt(sampleDc, 0, 0, span, span, screenDc, x - gap, y - gap, 0x00CC0020))
                {
                    lastError = "taskbar pixels unavailable";
                    return false;
                }
                Marshal.Copy(sampleBits, sample, 0, sample.Length);
            }
            finally
            {
                if (sampleDc != IntPtr.Zero)
                {
                    if (sampleOld != IntPtr.Zero) SelectObject(sampleDc, sampleOld);
                    DeleteDC(sampleDc);
                }
                if (sampleDib != IntPtr.Zero) DeleteObject(sampleDib);
            }
            double topR = 0, topG = 0, topB = 0;
            double bottomR = 0, bottomG = 0, bottomB = 0;
            double leftR = 0, leftG = 0, leftB = 0;
            double rightR = 0, rightG = 0, rightB = 0;
            bool okTop = SampleLine(sample, span, 0, 0, 1, 0, span, out topR, out topG, out topB);
            bool okBottom = SampleLine(sample, span, 0, span - 1, 1, 0, span, out bottomR, out bottomG, out bottomB);
            bool okLeft = SampleLine(sample, span, 0, 0, 0, 1, span, out leftR, out leftG, out leftB);
            bool okRight = SampleLine(sample, span, span - 1, 0, 0, 1, span, out rightR, out rightG, out rightB);
            double baseR = 0, baseG = 0, baseB = 0;
            int edges = 0;
            if (okTop) { baseR += topR; baseG += topG; baseB += topB; edges++; }
            if (okBottom) { baseR += bottomR; baseG += bottomG; baseB += bottomB; edges++; }
            if (okLeft) { baseR += leftR; baseG += leftG; baseB += leftB; edges++; }
            if (okRight) { baseR += rightR; baseG += rightG; baseB += rightB; edges++; }
            if (edges == 0)
            {
                lastError = "taskbar pixels unavailable";
                return false;
            }
            baseR /= edges;
            baseG /= edges;
            baseB /= edges;
            double lineSpan = side + gap * 2 - 1;
            double dxR = okLeft && okRight ? (rightR - leftR) / lineSpan : 0.0;
            double dxG = okLeft && okRight ? (rightG - leftG) / lineSpan : 0.0;
            double dxB = okLeft && okRight ? (rightB - leftB) / lineSpan : 0.0;
            double dyR = okTop && okBottom ? (bottomR - topR) / lineSpan : 0.0;
            double dyG = okTop && okBottom ? (bottomG - topG) / lineSpan : 0.0;
            double dyB = okTop && okBottom ? (bottomB - topB) / lineSpan : 0.0;
            double mid = (side - 1) / 2.0;
            for (int py = 0; py < side; py++)
            {
                double oy = py - mid;
                for (int px = 0; px < side; px++)
                {
                    double ox = px - mid;
                    int r = ClampByte(baseR + dxR * ox + dyR * oy);
                    int g = ClampByte(baseG + dxG * ox + dyG * oy);
                    int b = ClampByte(baseB + dxB * ox + dyB * oy);
                    framePixels[py * side + px] = unchecked((int)(0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | (uint)b));
                }
            }
            return true;
        }

        static int ClampByte(double value)
        {
            int rounded = (int)Math.Round(value);
            if (rounded < 0) return 0;
            if (rounded > 255) return 255;
            return rounded;
        }

        public bool PresentCover(int x, int y, int side)
        {
            if (side <= 0) { lastError = "bad side"; return false; }
            if (!EnsureBitmap(side)) return false;
            POINT dst;
            dst.X = x;
            dst.Y = y;
            SIZE size;
            size.cx = side;
            size.cy = side;
            POINT src;
            src.X = 0;
            src.Y = 0;
            BLENDFUNCTION blend;
            blend.BlendOp = AC_SRC_OVER;
            blend.BlendFlags = 0;
            blend.SourceConstantAlpha = 255;
            blend.AlphaFormat = AC_SRC_ALPHA;
            IntPtr screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero)
            {
                lastError = "screen dc unavailable";
                return false;
            }
            if (!FillCover(side, x, y, screenDc))
            {
                ReleaseDC(IntPtr.Zero, screenDc);
                return false;
            }
            Marshal.Copy(framePixels, 0, pixels, framePixels.Length);
            bool updated = UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, ULW_ALPHA);
            ReleaseDC(IntPtr.Zero, screenDc);
            if (!updated)
            {
                lastError = "update layered window failed";
                return false;
            }
            lastError = "";
            if (!nativeVisible)
            {
                ShowWindow(Handle, SW_SHOWNOACTIVATE);
                nativeVisible = true;
            }
            return true;
        }

        public void HideOverlay()
        {
            if (!nativeVisible || !IsHandleCreated) return;
            ShowWindow(Handle, SW_HIDE);
            nativeVisible = false;
        }

        protected override void Dispose(bool disposing)
        {
            try
            {
                if (nativeVisible && IsHandleCreated) ShowWindow(Handle, SW_HIDE);
            }
            catch { }
            nativeVisible = false;
            try { ReleaseBitmap(); }
            catch { }
            base.Dispose(disposing);
        }
    }
}

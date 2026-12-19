// DSH session-toast tray helper (Windows only).
//
// A tiny WinForms process with no taskbar button of its own. The host plugin
// keeps it fed over stdin with the unhandled notifications (newest first).
// It watches the DSH tray icon through UI Automation (Windows 11) or MSAA on
// the classic notification toolbar (Windows 10); hovering that icon shows a
// small card listing the queued notifications. Clicking a row asks the host
// to open that session; clicking the compact footer button stops the tray
// icon blink for the current queue while keeping every listed notification.
//
// Links: System.Windows.Forms, System.Drawing, System.Web.Extensions,
// Accessibility, UIAutomationClient, UIAutomationTypes, WindowsBase. ASCII only: csc on a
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
            bool testHooks = args.Length >= 1 && args[0] == "--test-hooks";
            int previewOffsetMs = 0;
            if (previewPath.Length > 0 && args.Length >= 3) int.TryParse(args[2], out previewOffsetMs);
            PopupForm form = new PopupForm(previewPath, Math.Max(0, previewOffsetMs), testHooks);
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
        const uint GW_CHILD = 5;
        const uint GW_HWNDNEXT = 2;

        [DllImport("oleacc.dll")]
        static extern int AccessibleObjectFromWindow(IntPtr hwnd, uint idObject, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object ppvObject);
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
        readonly bool testHooks = false;

        List<TrayItem> items = new List<TrayItem>();
        string labelDismiss = "Dismiss for now";
        string labelUntitled = "Untitled session";
        string trayName = "DeepSeek Harness";
        int focusPid = 0;

        bool shown = false;
        bool suppressUntilLeave = false;
        bool themeDark = false;
        TrayIconBlink trayBlink = null;
        bool blinkOn = false;
        bool blinkMuted = false;
        int topIndex = 0;
        int hoverRow = -1;
        bool hoverFooter = false;
        int pollTick = 0;
        Rectangle iconScreen = Rectangle.Empty;
        Rectangle lastReportedIcon = Rectangle.Empty;
        volatile bool iconRefreshing = false;
        string foundTrayClass = "";
        string foundTrayName = "";
        Rectangle popupScreen = Rectangle.Empty;
        Rectangle dismissButton = Rectangle.Empty;
        Dictionary<string, string> itemSignatures = new Dictionary<string, string>();
        DateTime outsideSince = DateTime.MinValue;
        DateTime marqueeStart = DateTime.UtcNow;
        bool marqueeActive = false;
        int previewOffsetMs = 0;
        string lastMarqueeDiag = "";

        float scale = 1f;
        int pad, rowH, footerH, visibleRows, listTop, listH, footerTop, totalH, cardW;
        bool draggingThumb = false;
        int dragOffset = 0;
        Rectangle dragTrack = Rectangle.Empty;
        Rectangle dragThumb = Rectangle.Empty;

        Font titleFont, footerFont;
        Bitmap toneSheet;
        readonly StringFormat fmtTitle = new StringFormat(StringFormatFlags.NoWrap);
        readonly StringFormat fmtOne = new StringFormat(StringFormatFlags.NoWrap);
        readonly StringFormat fmtButton = new StringFormat(StringFormatFlags.NoWrap);

        Color colorBg, colorTitle, colorPreview, colorFooter, colorDivider, colorBorder, colorHover, colorTrack, colorThumb;

        public PopupForm(string previewPath, int previewOffsetMs, bool testHooks)
        {
            this.previewPath = previewPath ?? "";
            this.previewOffsetMs = previewOffsetMs;
            this.testHooks = testHooks;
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
            fmtOne.Trimming = StringTrimming.EllipsisCharacter;
            fmtOne.Alignment = StringAlignment.Far;
            fmtOne.FormatFlags |= StringFormatFlags.NoClip;
            fmtButton.Alignment = StringAlignment.Center;
            fmtButton.LineAlignment = StringAlignment.Center;
            fmtButton.Trimming = StringTrimming.EllipsisCharacter;
            fmtButton.FormatFlags |= StringFormatFlags.NoClip;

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
            // Same regular weight as the toast headline, never bold.
            titleFont = new Font(family, 10.5f, FontStyle.Regular, GraphicsUnit.Point);
            footerFont = new Font(family, 9.5f, FontStyle.Regular, GraphicsUnit.Point);
            EnsureToneSheet();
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

        void EnsureToneSheet()
        {
            if (toneSheet != null) return;
            try
            {
                byte[] bytes = Convert.FromBase64String(ToneSprites.SheetBase64);
                using (MemoryStream stream = new MemoryStream(bytes))
                using (Image decoded = Image.FromStream(stream))
                    toneSheet = new Bitmap(decoded);
            }
            catch { toneSheet = null; }
        }

        static int ToneSpriteIndex(string tone)
        {
            switch ((tone ?? "").Trim().ToLowerInvariant())
            {
                case "done":
                    return 0;
                case "stopped":
                    return 1;
                case "paused":
                    return 2;
                case "error":
                    return 3;
                case "blocked":
                    return 4;
                case "warning":
                    return 5;
                case "interrupted":
                    return 6;
                case "finished":
                    return 7;
                case "question":
                    return 8;
                case "approval":
                    return 9;
                case "goal":
                    return 10;
                default:
                    return 11;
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
            string messageType = MapString(message, "type", "");
            if (testHooks && messageType.StartsWith("test-", StringComparison.Ordinal))
            {
                HandleTestHook(messageType, message);
                return;
            }
            if (messageType != "state") return;

            Dictionary<string, object> labels = null;
            object rawLabels;
            if (message.TryGetValue("labels", out rawLabels)) labels = rawLabels as Dictionary<string, object>;
            if (labels != null)
            {
                labelDismiss = MapString(labels, "dismiss", labelDismiss);
                labelUntitled = MapString(labels, "untitled", labelUntitled);
                trayName = MapString(labels, "trayName", trayName);
                int parsedPid;
                if (int.TryParse(MapString(labels, "focusPid", ""), out parsedPid) && parsedPid > 0) focusPid = parsedPid;
            }

            List<TrayItem> next = new List<TrayItem>();
            Dictionary<string, string> nextSignatures = new Dictionary<string, string>();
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
                        string itemKey = item.Id.Length > 0 ? item.Id : "row:" + (next.Count - 1);
                        nextSignatures[itemKey] = item.SessionId + "\u001f" + item.Kind + "\u001f"
                            + item.Title + "\u001f" + item.Status + "\u001f" + item.Detail + "\u001f" + item.Tone;
                    }
                }
            }
            bool noticeArrived = false;
            foreach (KeyValuePair<string, string> pair in nextSignatures)
            {
                string oldSignature;
                if (!itemSignatures.TryGetValue(pair.Key, out oldSignature)
                    || !string.Equals(oldSignature, pair.Value, StringComparison.Ordinal))
                {
                    noticeArrived = true;
                    break;
                }
            }
            itemSignatures = nextSignatures;
            items = next;
            topIndex = Math.Min(topIndex, Math.Max(0, items.Count - MaxVisibleRows));
            if (items.Count == 0)
            {
                blinkMuted = false;
                HidePopup();
                HideBlink();
                Invalidate();
                return;
            }
            // "Dismiss for now" applies to the notifications that were on
            // screen at that moment. A newly arrived or updated notice needs
            // attention again, so the icon resumes its normal blink.
            if (blinkMuted && noticeArrived)
            {
                blinkMuted = false;
                SendDiag("blink resumed for new notice");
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
                SendDiag("preview dismiss x=" + dismissButton.X + " y=" + dismissButton.Y
                    + " w=" + dismissButton.Width + " h=" + dismissButton.Height
                    + " rightGap=" + (cardW - dismissButton.Right) + " bottomGap=" + (totalH - dismissButton.Bottom));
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

        // Test-only probes used by _test/tray-harness.mjs. A normal helper
        // never gets --test-hooks, so these messages are ignored in production.
        void HandleTestHook(string type, Dictionary<string, object> message)
        {
            if (type == "test-show")
            {
                if (items.Count > 0)
                {
                    if (iconScreen.IsEmpty) iconScreen = new Rectangle(200, 200, 48, 48);
                    ShowPopup();
                }
                SendDiag("test show shown=" + shown + " muted=" + blinkMuted + " items=" + items.Count);
                return;
            }
            if (type == "test-click")
            {
                string target = MapString(message, "target", "footer");
                Point at = target == "outside-footer"
                    ? new Point(dismissButton.Left - S(5f), dismissButton.Top + dismissButton.Height / 2)
                    : new Point(dismissButton.Left + dismissButton.Width / 2, dismissButton.Top + dismissButton.Height / 2);
                bool hit = dismissButton.Contains(at);
                OnMouseDown(new MouseEventArgs(MouseButtons.Left, 1, at.X, at.Y, 0));
                SendDiag("test click target=" + target + " hit=" + hit + " shown=" + shown
                    + " muted=" + blinkMuted + " items=" + items.Count);
                return;
            }
            if (type == "test-state")
            {
                SendDiag("test state shown=" + shown + " muted=" + blinkMuted + " items=" + items.Count);
            }
        }

        public void ExitNow()
        {
            timer.Stop();
            HidePopup();
            try { DisposeBlink(); } catch { }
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
                // Windows 11 exposes tray icons under the XAML input site. Its
                // UIA subtree is scoped and quick: never search the whole
                // desktop (that hangs for long).
                IntPtr notify = FindWindowEx(tray, IntPtr.Zero, "TrayNotifyWnd", null);
                IntPtr pager = FindWindowEx(notify, IntPtr.Zero, "SysPager", null);
                IntPtr toolbar = FindWindowEx(pager, IntPtr.Zero, "ToolbarWindow32", null);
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
                // Windows 10 keeps tray icons in a classic toolbar. That
                // toolbar has no UIA children, and FindWindowEx can miss it,
                // so walk the SysPager children and read the icons through
                // MSAA (IAccessible) instead.
                List<IntPtr> toolbars = new List<IntPtr>();
                if (toolbar != IntPtr.Zero) toolbars.Add(toolbar);
                if (pager != IntPtr.Zero)
                {
                    IntPtr child = GetWindow(pager, GW_CHILD);
                    while (child != IntPtr.Zero)
                    {
                        StringBuilder cls = new StringBuilder(128);
                        GetClassName(child, cls, 128);
                        if (string.Equals(cls.ToString(), "ToolbarWindow32", StringComparison.OrdinalIgnoreCase) && !toolbars.Contains(child))
                        {
                            toolbars.Add(child);
                        }
                        child = GetWindow(child, GW_HWNDNEXT);
                    }
                }
                if (toolbars.Count == 0 && notify != IntPtr.Zero)
                {
                    EnumChildWindows(notify, delegate(IntPtr hwnd, IntPtr param)
                    {
                        try
                        {
                            StringBuilder cls = new StringBuilder(128);
                            GetClassName(hwnd, cls, 128);
                            if (string.Equals(cls.ToString(), "ToolbarWindow32", StringComparison.OrdinalIgnoreCase) && !toolbars.Contains(hwnd))
                            {
                                toolbars.Add(hwnd);
                            }
                        }
                        catch { }
                        return true;
                    }, IntPtr.Zero);
                }
                for (int i = 0; i < toolbars.Count; i++)
                {
                    Rectangle found = SearchClassicTrayChildren(toolbars[i]);
                    if (!found.IsEmpty) return found;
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

        Rectangle SearchClassicTrayChildren(IntPtr toolbar)
        {
            object raw = null;
            try
            {
                Guid iid = new Guid("618736E0-3C3D-11CF-810C-00AA00389B71");
                int hr = AccessibleObjectFromWindow(toolbar, 0xFFFFFFFC, ref iid, out raw);
                if (hr != 0 || raw == null) return Rectangle.Empty;
                Accessibility.IAccessible accessible = raw as Accessibility.IAccessible;
                if (accessible == null) return Rectangle.Empty;
                int count = accessible.accChildCount;
                for (int i = 1; i <= count; i++)
                {
                    string name = "";
                    try { name = (accessible.get_accName(i) ?? "").Trim(); }
                    catch { continue; }
                    if (name.Length == 0 || !MatchesTrayName(name)) continue;
                    int x = 0, y = 0, w = 0, h = 0;
                    try { accessible.accLocation(out x, out y, out w, out h, i); }
                    catch { continue; }
                    if (w <= 0 || h <= 0) continue;
                    foundTrayClass = "ToolbarWindow32";
                    foundTrayName = name;
                    return new Rectangle(x, y, w, h);
                }
            }
            catch { }
            finally
            {
                if (raw != null && Marshal.IsComObject(raw))
                {
                    try { Marshal.ReleaseComObject(raw); }
                    catch { }
                }
            }
            return Rectangle.Empty;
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
            // Walking the taskbar's UIA/MSAA tree can take hundreds of milliseconds.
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
            footerH = S(34f);
            visibleRows = Math.Min(items.Count, MaxVisibleRows);
            cardW = S(260f);
            listTop = pad;
            listH = visibleRows * rowH;
            footerTop = listTop + listH;
            int buttonH = S(24f);
            int buttonMaxW = Math.Max(S(36f), cardW - S(18f));
            float labelW = 0f;
            using (Graphics g = CreateGraphics())
                labelW = g.MeasureString(labelDismiss, footerFont, new SizeF(100000f, 100000f), fmtButton).Width;
            int buttonW = Math.Min(buttonMaxW, Math.Max(S(40f), (int)Math.Ceiling(labelW) + S(8f)));
            int buttonX = cardW - S(10f) - buttonW;
            int buttonY = footerTop + S(5f);
            dismissButton = new Rectangle(buttonX, buttonY, buttonW, buttonH);
            totalH = dismissButton.Bottom + S(5f);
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
                if (items.Count == 0 || blinkMuted)
                {
                    HideBlink();
                    return;
                }
                if (trayBlink == null) trayBlink = new TrayIconBlink(SendDiag);
                trayBlink.Update(true, focusPid, trayName, 600);
                blinkOn = trayBlink.IsActive;
            }
            catch (Exception ex)
            {
                try { if (trayBlink != null) trayBlink.Stop(); } catch { }
                blinkOn = false;
                SendDiag("blink failed " + ex.GetType().Name);
            }
        }

        void HideBlink()
        {
            if (trayBlink != null)
            {
                try { trayBlink.Stop(); }
                catch (Exception ex) { SendDiag("blink failed " + ex.GetType().Name); }
            }
            blinkOn = false;
        }

        void DisposeBlink()
        {
            blinkOn = false;
            if (trayBlink != null)
            {
                try { trayBlink.Dispose(); } catch { }
                trayBlink = null;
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

            if (overIcon || overPopup || testHooks)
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
                else if (dismissButton.Contains(local))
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
            if (dismissButton.Contains(e.Location))
            {
                // Stop only the tray blink. Keep the card open and every
                // queued row in place so the hover information stays readable.
                if (!blinkMuted) SendDiag("blink muted by footer");
                blinkMuted = true;
                HideBlink();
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
            else if (dismissButton.Contains(e.Location))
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

            float textLeft = S(16f);
            float iconSlot = S(18f);
            float iconGap = S(5f);
            float textRight = S(14f) + (items.Count > MaxVisibleRows ? S(8f) : 0f);
            double elapsedMs = previewPath.Length > 0 ? (double)previewOffsetMs : (DateTime.UtcNow - marqueeStart).TotalMilliseconds;
            bool anyMarquee = false;
            float reportLeft = 0f;
            float reportW = 0f;
            StringBuilder notes = previewPath.Length > 0 ? new StringBuilder() : null;
            using (SolidBrush titleBrush = new SolidBrush(colorTitle))
            {
                for (int slot = 0; slot < visibleRows; slot++)
                {
                    int index = topIndex + slot;
                    if (index < 0 || index >= items.Count) continue;
                    TrayItem item = items[index];
                    int y = listTop + slot * rowH;
                    string tone = (item.Tone ?? "").Trim();
                    if (tone.Length == 0) tone = "info";
                    if (toneSheet != null)
                    {
                        int sprite = ToneSpriteIndex(tone);
                        float iconSize = Math.Min(iconSlot, rowH);
                        RectangleF iconRect = new RectangleF(textLeft + (iconSlot - iconSize) / 2f, y + (rowH - iconSize) / 2f, iconSize, iconSize);
                        RectangleF spriteRect = new RectangleF((sprite % 4) * 48f, (sprite / 4) * 48f, 48f, 48f);
                        InterpolationMode previousInterp = g.InterpolationMode;
                        CompositingQuality previousQuality = g.CompositingQuality;
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.CompositingQuality = CompositingQuality.HighQuality;
                        g.DrawImage(toneSheet, iconRect, spriteRect, GraphicsUnit.Pixel);
                        g.InterpolationMode = previousInterp;
                        g.CompositingQuality = previousQuality;
                    }

                    string status = (item.Status ?? "").Trim();
                    string title = (item.Title ?? "").Trim();
                    if (title.Length == 0) title = labelUntitled;
                    string prefix = status.Length > 0 ? status + " \u00b7" : "";
                    float prefixLeft = textLeft + iconSlot + iconGap;
                    float prefixW = prefix.Length > 0 ? g.MeasureString(prefix, titleFont, new SizeF(100000f, rowH), fmtTitle).Width : 0f;
                    float titleLeft = prefixLeft + prefixW + (prefix.Length > 0 ? S(4f) : 0f);
                    float titleW = Math.Max(S(30f), Width - titleLeft - textRight);
                    if (prefix.Length > 0)
                    {
                        RectangleF prefixRect = new RectangleF(prefixLeft, y, prefixW + S(8f), rowH);
                        g.DrawString(prefix, titleFont, titleBrush, prefixRect, fmtTitle);
                    }
                    if (slot == 0)
                    {
                        reportLeft = titleLeft;
                        reportW = titleW;
                    }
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
                lastMarqueeDiag = "titleLeft=" + ((int)Math.Round(reportLeft))
                    + " titleW=" + ((int)Math.Round(reportW))
                    + " marquee=" + (anyMarquee ? "1" : "0")
                    + " rows " + notes.ToString();
            }

            // Compact "Dismiss for now" button: a label-sized pill instead of
            // a full-width footer row. A quiet rest fill makes its smaller
            // click target visible; hover darkens it slightly for feedback.
            using (GraphicsPath pillPath = RoundedRect(new RectangleF(dismissButton.Left, dismissButton.Top, dismissButton.Width, dismissButton.Height), S(7f)))
            using (SolidBrush pillBrush = new SolidBrush(hoverFooter ? colorTrack : colorHover))
                g.FillPath(pillBrush, pillPath);
            using (SolidBrush footerBrush = new SolidBrush(colorFooter))
            {
                RectangleF footerRect = new RectangleF(dismissButton.Left, dismissButton.Top, dismissButton.Width, dismissButton.Height);
                g.DrawString(labelDismiss, footerFont, footerBrush, footerRect, fmtButton);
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
            try { if (toneSheet != null) toneSheet.Dispose(); }
            catch { }
            toneSheet = null;
            base.OnFormClosed(e);
        }
    }

    // Native tray icon blink. Electron owns the real tray icon, but on Windows
    // any process can temporarily replace that tray slot's icon through
    // Shell_NotifyIcon(NIM_MODIFY). Alternate the original HICON with a fully
    // transparent HICON so the slot stays hoverable and clickable in both
    // phases, then always put the real icon back on mute, empty, or exit.
    class TrayIconBlink : IDisposable
    {
        const uint NIM_MODIFY = 1;
        const int NIF_ICON = 0x0002;
        const uint IMAGE_ICON = 1;
        const uint LR_LOADFROMFILE = 0x0010;
        const int NOTIFYICONDATAW_SIZE = 976;
        const int NOTIFYICONIDENTIFIER_SIZE = 40;
        const int MAX_PROBED_UID = 16;
        const string TRAY_HOST_CLASS = "Electron_NotifyIconHostWindow";

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr LoadImage(IntPtr hinst, string name, uint type, int cx, int cy, uint load);
        [DllImport("user32.dll", SetLastError = true)]
        static extern bool DestroyIcon(IntPtr hIcon);
        [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", ExactSpelling = true, SetLastError = true)]
        static extern bool ShellNotifyIcon(uint message, IntPtr data);
        [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconGetRect", ExactSpelling = true)]
        static extern int ShellNotifyIconGetRect(IntPtr identifier, IntPtr rect);
        [DllImport("user32.dll")]
        static extern bool EnumWindows(EnumProc callback, IntPtr lParam);
        delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);
        [DllImport("user32.dll")]
        static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);
        [DllImport("user32.dll")]
        static extern bool IsWindow(IntPtr hwnd);

        readonly Action<string> diag;
        IntPtr notifyData = IntPtr.Zero;
        IntPtr targetHwnd = IntPtr.Zero;
        uint targetUid = 0;
        bool targetReady = false;
        IntPtr normalIcon = IntPtr.Zero;
        IntPtr blankIcon = IntPtr.Zero;
        Rectangle blinkRect = Rectangle.Empty;
        bool on = false;
        bool showingBlank = false;
        bool needsRestore = false;
        bool disposed = false;
        string lastError = "";
        string lastRectDiag = "";
        DateTime nextAttempt = DateTime.MinValue;
        DateTime nextFlip = DateTime.MinValue;
        int lastPid = 0;
        string lastName = "";

        public bool IsActive { get { return on; } }

        public TrayIconBlink(Action<string> diag)
        {
            this.diag = diag;
        }

        void Diag(string text)
        {
            try { if (diag != null) diag(text); }
            catch { }
        }

        void ReportError(string error)
        {
            if (string.IsNullOrEmpty(error)) error = "unknown";
            if (error == lastError) return;
            lastError = error;
            Diag("blink failed " + error);
        }

        public void Update(bool active, int pid, string trayName, int intervalMs)
        {
            if (disposed) return;
            try
            {
                if (!active)
                {
                    Stop();
                    return;
                }
                if (intervalMs < 100) intervalMs = 100;
                DateTime now = DateTime.UtcNow;
                if (!targetReady)
                {
                    if (now < nextAttempt) return;
                    nextAttempt = now.AddMilliseconds(3000);
                    string error;
                    if (!Prepare(pid, trayName, out error))
                    {
                        ReportError(error);
                        return;
                    }
                    lastError = "";
                }
                if (!on)
                {
                    if (!TryGetRect(targetHwnd, targetUid, out blinkRect))
                    {
                        InvalidateTarget();
                        ReportError("tray rect unavailable");
                        return;
                    }
                    if (!Apply(true)) return;
                    showingBlank = true;
                    needsRestore = true;
                    on = true;
                    lastRectDiag = "";
                    nextFlip = DateTime.UtcNow.AddMilliseconds(intervalMs);
                    EmitPhase("blink hide");
                    return;
                }
                if (DateTime.UtcNow >= nextFlip)
                {
                    bool wantBlank = !showingBlank;
                    if (Apply(wantBlank))
                    {
                        showingBlank = wantBlank;
                        lastError = "";
                        nextFlip = DateTime.UtcNow.AddMilliseconds(intervalMs);
                        EmitPhase(wantBlank ? "blink hide" : "blink show");
                    }
                    else
                    {
                        nextFlip = DateTime.UtcNow.AddMilliseconds(Math.Max(100, intervalMs));
                    }
                }
            }
            catch (Exception ex)
            {
                ReportError(ex.GetType().Name);
            }
        }

        public void Stop()
        {
            if (disposed) return;
            try
            {
                bool wasOn = on;
                if (!targetReady && needsRestore && lastPid > 0 && DateTime.UtcNow >= nextAttempt)
                {
                    nextAttempt = DateTime.UtcNow.AddMilliseconds(3000);
                    string error;
                    if (!Prepare(lastPid, lastName, out error)) ReportError(error);
                }
                if (targetReady && (showingBlank || needsRestore || wasOn))
                {
                    if (Apply(false))
                    {
                        showingBlank = false;
                        needsRestore = false;
                        lastError = "";
                    }
                    else
                    {
                        needsRestore = true;
                    }
                }
                on = false;
                if (wasOn)
                {
                    lastRectDiag = "";
                    Diag("blink off");
                }
            }
            catch (Exception ex)
            {
                ReportError(ex.GetType().Name);
                on = false;
            }
        }

        void EmitPhase(string label)
        {
            if (blinkRect.IsEmpty) return;
            int side = Math.Min(blinkRect.Width, blinkRect.Height);
            if (side < 16) side = 16;
            int cx = blinkRect.Left + blinkRect.Width / 2;
            int cy = blinkRect.Top + blinkRect.Height / 2;
            string text = label + " at " + cx + "," + cy + " side=" + side;
            if (text == lastRectDiag) return;
            lastRectDiag = text;
            Diag(text);
        }

        bool Prepare(int pid, string trayName, out string error)
        {
            error = "";
            try
            {
                if (IntPtr.Size != 8)
                {
                    error = "unsupported architecture";
                    return false;
                }
                int ownerPid;
                string exe = FindDshExe(pid, out ownerPid);
                if (string.IsNullOrEmpty(exe))
                {
                    error = "dsh executable not found";
                    return false;
                }
                string exeDir = Path.GetDirectoryName(exe);
                string originalPath = Path.Combine(Path.Combine(exeDir, "resources"), "tray.ico");
                if (!File.Exists(originalPath))
                {
                    error = "tray icon file not found";
                    return false;
                }
                string helperDir = Path.GetDirectoryName(Application.ExecutablePath);
                string blankPath = Path.Combine(helperDir, "tray-blank.ico");
                EnsureBlankIcon(blankPath);
                IntPtr original = LoadImage(IntPtr.Zero, originalPath, IMAGE_ICON, 0, 0, LR_LOADFROMFILE);
                if (original == IntPtr.Zero)
                {
                    error = "load original icon failed";
                    return false;
                }
                IntPtr blank = LoadImage(IntPtr.Zero, blankPath, IMAGE_ICON, 0, 0, LR_LOADFROMFILE);
                if (blank == IntPtr.Zero)
                {
                    DestroyIcon(original);
                    error = "load transparent icon failed";
                    return false;
                }
                IntPtr hwnd;
                uint uid;
                if (!FindTrayHost(ownerPid, out hwnd, out uid))
                {
                    DestroyIcon(original);
                    DestroyIcon(blank);
                    error = "tray host not found";
                    return false;
                }
                ReleaseIcons();
                normalIcon = original;
                blankIcon = blank;
                targetHwnd = hwnd;
                targetUid = uid;
                targetReady = true;
                showingBlank = false;
                lastPid = ownerPid;
                lastName = trayName ?? "";
                if (notifyData == IntPtr.Zero)
                {
                    notifyData = Marshal.AllocHGlobal(NOTIFYICONDATAW_SIZE);
                    for (int i = 0; i < NOTIFYICONDATAW_SIZE; i++) Marshal.WriteByte(notifyData, i, 0);
                }
                nextAttempt = DateTime.MinValue;
                return true;
            }
            catch (Exception ex)
            {
                error = "prepare " + ex.GetType().Name;
                return false;
            }
        }

        static string FindDshExe(int pid, out int ownerPid)
        {
            ownerPid = pid;
            if (pid > 0)
            {
                try
                {
                    using (System.Diagnostics.Process p = System.Diagnostics.Process.GetProcessById(pid))
                    {
                        string file = p.MainModule.FileName;
                        if (HasTrayIcon(file)) return file;
                    }
                }
                catch { }
            }
            try
            {
                System.Diagnostics.Process[] processes = System.Diagnostics.Process.GetProcessesByName("DeepSeek Harness");
                foreach (System.Diagnostics.Process p in processes)
                {
                    using (p)
                    {
                        try
                        {
                            string file = p.MainModule.FileName;
                            if (!HasTrayIcon(file)) continue;
                            if (pid <= 0)
                            {
                                ownerPid = p.Id;
                                return file;
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
            return "";
        }

        static bool HasTrayIcon(string exe)
        {
            if (string.IsNullOrEmpty(exe)) return false;
            string dir = Path.GetDirectoryName(exe);
            if (string.IsNullOrEmpty(dir)) return false;
            return File.Exists(Path.Combine(Path.Combine(dir, "resources"), "tray.ico"));
        }

        bool FindTrayHost(int pid, out IntPtr foundHwnd, out uint foundUid)
        {
            foundHwnd = IntPtr.Zero;
            foundUid = 0;
            if (pid <= 0) return false;
            List<IntPtr> hosts = new List<IntPtr>();
            EnumProc callback = delegate(IntPtr hwnd, IntPtr lParam)
            {
                if (!IsWindow(hwnd)) return true;
                uint wp;
                GetWindowThreadProcessId(hwnd, out wp);
                if ((int)wp != pid) return true;
                StringBuilder name = new StringBuilder(256);
                int n = GetClassName(hwnd, name, name.Capacity);
                if (n > 0 && name.ToString() == TRAY_HOST_CLASS) hosts.Add(hwnd);
                return true;
            };
            EnumWindows(callback, IntPtr.Zero);
            GC.KeepAlive(callback);
            foreach (IntPtr hwnd in hosts)
            {
                for (uint uid = 0; uid <= MAX_PROBED_UID; uid++)
                {
                    Rectangle rect;
                    if (TryGetRect(hwnd, uid, out rect))
                    {
                        foundHwnd = hwnd;
                        foundUid = uid;
                        return true;
                    }
                }
            }
            return false;
        }

        static bool TryGetRect(IntPtr hwnd, uint uid, out Rectangle rect)
        {
            rect = Rectangle.Empty;
            if (IntPtr.Size != 8) return false;
            byte[] identifier = new byte[NOTIFYICONIDENTIFIER_SIZE];
            WriteU32(identifier, 0, (uint)NOTIFYICONIDENTIFIER_SIZE);
            WriteU64(identifier, 8, (ulong)hwnd.ToInt64());
            WriteU32(identifier, 16, uid);
            IntPtr idPtr = Marshal.AllocHGlobal(NOTIFYICONIDENTIFIER_SIZE);
            IntPtr rectPtr = Marshal.AllocHGlobal(16);
            try
            {
                Marshal.Copy(identifier, 0, idPtr, identifier.Length);
                for (int i = 0; i < 16; i++) Marshal.WriteByte(rectPtr, i, 0);
                int hr = ShellNotifyIconGetRect(idPtr, rectPtr);
                if (hr != 0) return false;
                int left = Marshal.ReadInt32(rectPtr, 0);
                int top = Marshal.ReadInt32(rectPtr, 4);
                int right = Marshal.ReadInt32(rectPtr, 8);
                int bottom = Marshal.ReadInt32(rectPtr, 12);
                if (right <= left || bottom <= top) return false;
                rect = Rectangle.FromLTRB(left, top, right, bottom);
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                Marshal.FreeHGlobal(idPtr);
                Marshal.FreeHGlobal(rectPtr);
            }
        }

        static void WriteU32(byte[] buffer, int offset, uint value)
        {
            buffer[offset] = (byte)(value & 0xFF);
            buffer[offset + 1] = (byte)((value >> 8) & 0xFF);
            buffer[offset + 2] = (byte)((value >> 16) & 0xFF);
            buffer[offset + 3] = (byte)((value >> 24) & 0xFF);
        }

        static void WriteU64(byte[] buffer, int offset, ulong value)
        {
            for (int i = 0; i < 8; i++)
            {
                buffer[offset + i] = (byte)((value >> (i * 8)) & 0xFF);
            }
        }

        bool Apply(bool blank)
        {
            if (!targetReady || notifyData == IntPtr.Zero) return false;
            IntPtr icon = blank ? blankIcon : normalIcon;
            if (icon == IntPtr.Zero) return false;
            Marshal.WriteInt32(notifyData, 0, NOTIFYICONDATAW_SIZE);
            Marshal.WriteInt64(notifyData, 8, targetHwnd.ToInt64());
            Marshal.WriteInt32(notifyData, 16, (int)targetUid);
            Marshal.WriteInt32(notifyData, 20, NIF_ICON);
            Marshal.WriteInt64(notifyData, 32, icon.ToInt64());
            if (ShellNotifyIcon(NIM_MODIFY, notifyData)) return true;
            ReportError("shell rejected icon change");
            if (!IsWindow(targetHwnd)) InvalidateTarget();
            return false;
        }

        void ReleaseIcons()
        {
            if (normalIcon != IntPtr.Zero)
            {
                try { DestroyIcon(normalIcon); } catch { }
                normalIcon = IntPtr.Zero;
            }
            if (blankIcon != IntPtr.Zero)
            {
                try { DestroyIcon(blankIcon); } catch { }
                blankIcon = IntPtr.Zero;
            }
        }

        void InvalidateTarget()
        {
            ReleaseIcons();
            targetHwnd = IntPtr.Zero;
            targetUid = 0;
            targetReady = false;
            showingBlank = false;
        }

        public void Dispose()
        {
            if (disposed) return;
            try { Stop(); }
            catch { }
            disposed = true;
            ReleaseIcons();
            if (notifyData != IntPtr.Zero)
            {
                try { Marshal.FreeHGlobal(notifyData); } catch { }
                notifyData = IntPtr.Zero;
            }
        }

        static void EnsureBlankIcon(string path)
        {
            try
            {
                if (File.Exists(path) && new FileInfo(path).Length > 0) return;
            }
            catch { }
            int[] sizes = new int[] { 16, 20, 24, 32, 40, 48 };
            int offset = 6 + 16 * sizes.Length;
            using (FileStream stream = File.Create(path))
            using (BinaryWriter writer = new BinaryWriter(stream))
            {
                writer.Write((ushort)0);
                writer.Write((ushort)1);
                writer.Write((ushort)sizes.Length);
                foreach (int size in sizes)
                {
                    int stride = ((size + 31) / 32) * 4;
                    int bytes = 40 + size * size * 4 + stride * size;
                    writer.Write((byte)size);
                    writer.Write((byte)size);
                    writer.Write((byte)0);
                    writer.Write((byte)0);
                    writer.Write((ushort)1);
                    writer.Write((ushort)32);
                    writer.Write((uint)bytes);
                    writer.Write((uint)offset);
                    offset += bytes;
                }
                foreach (int size in sizes)
                {
                    int stride = ((size + 31) / 32) * 4;
                    writer.Write((uint)40);
                    writer.Write(size);
                    writer.Write(size * 2);
                    writer.Write((ushort)1);
                    writer.Write((ushort)32);
                    writer.Write((uint)0);
                    writer.Write((uint)(size * size * 4));
                    writer.Write(0);
                    writer.Write(0);
                    writer.Write((uint)0);
                    writer.Write((uint)0);
                    writer.Write(new byte[size * size * 4]);
                    byte[] mask = new byte[stride * size];
                    for (int i = 0; i < mask.Length; i++) mask[i] = 0xFF;
                    writer.Write(mask);
                }
                writer.Flush();
            }
        }
    }

    // Colored tone icons for the hover card. The PNG is a 4x3 grid of 48px
    // cells drawn from Segoe UI Emoji (the same colored glyphs the Windows
    // toast uses), so the card does not depend on GDI+ DrawString color fonts.
    static class ToneSprites
    {
        public const string SheetBase64 =
            "iVBORw0KGgoAAAANSUhEUgAAAMAAAACQCAYAAABeUmTwAAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUAAAAJcEhZcwAADsMAAA7DAcdvqGQAAIIWSURB" +
            "VHhe7X0HWJNbnv6d7TPbd3ZnZ3dnd/47c2euvQDSIbSQkN4TCL2DgiA2sGDvvffee++KDQRBEQEFpPfeW0h5/8/5EhQDKtju3Xl8n+d9EpIvJ0fzvuf8zu+U" +
            "77vvvuEbvuEbvuEbKEhPxP8d7+IsJefKnETezXmVonsLG4VfmaL7ixrFDxc3SpOWNcqTl9V5pK9+4Ze1ITo4bfu/GtfXGJ4rq/6Wt6lOyd9W/1C0o6lCure1" +
            "UbK35atTtq+lUXGwtdHraGuN1+mWLP+zHREB13T/YlxfY/xfr3+Vw0yLese40ib67IZWt/kNHcxFDY0O845WmM74H+NrvxTw3Xc/KxkeZVdlEXOu3jm2qk0w" +
            "v65Tvri8U7p4c4dw2W+Mr38NxY34/3Q7E7eLdSFOJUxYCFnqSnhkr/1RqHyxDl45G+H7ajP8C7fCv2Cr2vfVpuu+2ev+YFzvXrA21fyau6piG3d9lUq8qwWK" +
            "I91Qntb8KPQ+p4HfJS0Cr2oQeoNQpQ6+2nU56ErX743r3Yv/y/WHVPrn1dZTrSotp7S10OLQ7hqPbt4iqEXLoeOtRKvDgsQqk5kWxp/73MB30j8vGh3uXj0h" +
            "urDNaRa6uPOhkS8DfFdDF7BGp/JcnlIvWfRfxp/7TlK6+ufMk9OPMU7OAP/WAsgeLYNn1lr4FG76UehXvBn+ZVsRVLEDodW7Ed6wj3r0yVl/PzhnVb+eQLK6" +
            "9OfsZeUH2MurINzWDOn+Vrif6oLnRfVXp9dFNXwvqxFwU4OQOxpMeqDF5BQg8iEQdLXzttdN3S//1OrfzJ75z9U206saraaj1n46mtzmoE24AJ2ypeiRLQf4" +
            "q9HqOP9RnclMU+PPfi7gu/g/qxgbrqyxiC5td56FVtYctIsXoEu5FBq/VUDwOugCVqNLvnSJ8We/Y5yc4eCwLbKHeXom+DfnQZayDF4v18GvdMuPxK0IrNiO" +
            "kOqdCK8jBtiLsJo98Hm5QeudvtrPuP68pZX2LrMLVJyVNRBtq4PsQCuUZ7rhfVnzo9D3qgaBtzQITdBSAopM0iIiEQi80qHxO9/p+adW/wZa7Kga2xmqRoc4" +
            "NLjEoYU7D12KJejxXgGVcgW6pcsBwSq0OS+4Xz526jjjz38q4r/77s9KRkXIai2nFLW7zEIzmxhwHjoVi6H2WQFtwGqK8F+FLtmiXOPPf0c/EnPMYXsEXI9P" +
            "B+96PCRJS+CRuQbehRt/HBZshF/JFgSWbUdw1Q6E1O5GYNkOeL1cD0XaiivG9WcvKT1In10I9rIKCLfUQbqvBR4nu+B1Qf2j0Ju0olfVCLqpQViCBuH3tAi7" +
            "o0HAxW54HW+78KdW/zr72AX1TrO0La5z0cKKR7toIVReRHhroPFdDZWHwQS8VWh3XHC3bPzUMcZlfCxIzF85JkxUZxGd3+k8Cy3s2WgXzkeXfBF6vJdDG7AK" +
            "Gr+VUHktg1a5DG2i+eXGZXznvC8qkRiAfnQq2FfmQPhgERTPVkKZt+5Ho1fBBvgWb0ZA2VYEVu6AX/EWKLPWQJq8NNm4/q4Lih/QZxeBtawCgs11kOxtgeJ4" +
            "F5Tn1D8aiZD8rmooEYXc1iD4Rg/8znbD/VDzn1z96xzmKpsY8zUdnEVoFyxCt3wZerxWQutHWt6+JlgG8FainTbvdtXYqJHG5XwMSseGCeoso/K7iPhJ2CN6" +
            "I36N/yqqB+h2X4JOyUJ0CeajkT4zx7iM7xx2T06hbYuAy5EYsC7PhuDeQkifroDixZofje456+CZvwG+hZvhX7oV3vkboMhYDdH9xanG9afPL06hBLS0HPxN" +
            "dRDvaYH8WBc8zqp/NFIiuqiG3xU1/K+p4XdJBa+T3ZAdaPqTq3+L88xfNrss6FAJlqNTvAwq+XL0eKyA2mslFX/rTbCKeq1LsgzgLkeLw5zrNeOjvzcuayio" +
            "GhXGbrCMzulyjkMLaxY6jMXvuwLdisXoEM5DO2cOOlxmotoicpNxOd857olKpgxw2GCAuwshffIjG+DlWihz18MnfxN8i7bAK28D5OkrSd0eGdffdV5xMhGQ" +
            "29Iy8DbWQrS7GbJjnXA/0/Oj0eNsD5Rne+B1oQfeF3vgRVrPo10Q72n6k6t/1ZiYv22wmb1B47YCXYLl6BIvQ3c/E6yGxmcVVO7EBEsA3jI002Zdqh4d9Tvj" +
            "8gaDsnFBbo2WUdkql1loZc9ChzAeXYqF6PFaBk1Ab8vfK/7Z6KbHotYiIqdyXMgI47J+sgbwzF1PjQd8CjfDM2cDZGnLwU9Y+NC4/q8FtKSPgI52wv10z1tU" +
            "nO6B6IQKnGMqcI5+XvKOqyA79ea7PM7oBeR5rgee53ugPN0N+aFOCHY1fXT9vyaHUn8CjIj/qwb7uWfhtgKd/GVUT9AtIyZYDrXXijcm8CUmWK43AWcpmmzj" +
            "LleNnfH/jMt7HyrGhrk2WkW9ULnEoZUdh07hPHTLF6LHe5kh7FmObsUidIjmoY0zG130WNRYRJRWjQnjGpdF4adkANmL1ZC/WN3PAMqc9ZBSBljQ7wdwnVfU" +
            "X0BHiIBUr6k4rYL8lArTr/dg92MNDqRpsD/183HtAzX8z6kgOaGCx2kVPM6ooDyrguc5FTzPq6A83QXZoY4BBTSY+r+P5N8lO/mG7qf6X6Mwuob8bXxNXw6l" +
            "/r2osor5VQNt9iWwVqJTQEywFN2yZZTgVZ4roCYmCDSYQLEMXeJFAHsx6q1nXCwdG90/Pz8AyseFuTRYTH7eK37S8ndTYY9B/FTYswidwni0cWZRLX+deUR5" +
            "6ZgghXFZr/FTMIA0exUEWUuhyF4NcfYKSF6sHJoBZhkEtL4Wop3NkB3qhDsRg0EQgmMqzL3Vg7xyHdAJoPvzsqsZOP5EA98zKsiICU4R0ajgeUYFz7MqKE8a" +
            "BLSjv4A+WP/3kH9UBeUpFQLO6elzWv9vlZ/Q/7sVJ1UQH9cbk7wfeE5F1ZH8LTluMMsA5Q6l/n3Rbhf3Hw32sy/pe4Il6BQtQZdsKSV4ledyqH1X6jMzPiuh" +
            "UixFt3gRdKyFqLONOVMyfuJ/GpfXF1VjgxybLCdnql3i0EZaflE8umULoSYxPwl7fJdTYU+niIQ9cVDRZ6LBYlJ59dhApXFZb+EtA1yaBcHdBZTYiBi/NN2z" +
            "V0OUtRw+LzZgd8ktJFRn4mT5I4Tn7oA8ZzU1+CWTY8qX6yBNfZ8BCuG2mAioBqKdTZAe6oDiZDdF+YluiI514/xzDaACtK2A5jOTmKqqRoc5N3sgONoN91Pd" +
            "8DjdTeXzlWe74XGyE9KD7QMK6EP1fxdlJ7qx+p4a93K0SM7X4tErLR7marEzRQPPUypIj+uvm36tB1eyNEh+pb8m6ZUWx59qMPGiCtIT/cslHEr9jVFnPe0/" +
            "m2znXgJzOdp5i9AlWoxu2RKo3Jehh/QElAlWQ01M4L4EXeKF0LrNQ4PNlJP5Y0J/ZVweQdXYEIcmi8hnapdYtLFjqRa+W7YI6t6Y38/Q8otIyx8HletMNFlO" +
            "KqscFdxv3qIffkwDCA3iP1uegp5WDdABoA04XZEMv7xNUL7Sz0i/1wDxBgGRFnRDfwHJjnfD/WQ3rmVrgK7+4v0cRDvQWK/D4js94B8ZmoA+VP+BSMQdfL4b" +
            "uaU6ytTk39Xbs7U3AdFXeiA82g3v0924SIxP3u+9RgXo2oDdKWqqrsZlf6oBCOrNp/+myXb2OR1zCTp4C9EpWoQu6WKo3Jeix3PZ63CIMoFiCbpFC9DjFo86" +
            "m8lHK0yD35rtbxgXZl1vOTFT7TJTL37RXCrmV3v1tvwroKJa/l7xz0Cj1cSqyjFBXn3LeSd+LAMIs5ZR4r9YngYVEX+bQUxtwMv6Ckwp2AfFq9WDNwBpQYmA" +
            "djRBeqADCtICHu+G7Jj+8WrmlzVAfZ0Oi271gH+4G+4niGjIeh49PY53Qrq/HYJt/QX0ofoPRMnRbsRcUaGoQkc1Gq/r0Qb0tABzb/RAdKQb/me6kZiroQTf" +
            "2/OR56S+Z9M14B7qXzbhUOr/LpSZR/ymmZiAsRgd3PnoFC40mGAJepTLoCE9ATGBIV2pEi2AijEL9VaRh2po4X9Hyign4rea+ExDn4EOSvxz9OL3XkaFUr3i" +
            "7yLi58ahhzEDzVYTq6rGBvqSGWLjOg2IH8MARPx+LzfhSsUTqFrVr8XfK6bbVdkIfrUVHkPpARaXgreuBqLtjZAeaIfiWBdF2VH949VM9VcwgAr8Q11wP94F" +
            "jxNdUJ7S0+NYB6T72yDY1jjk+g9EyZEuTLnUjYJybT8DkPHI3GsqiA53we9UFx7kDGyA00/V4B7sXzbhUOr/PpSZT/9Ns83Ms1r6fHRw56FDsABdkoVQyZdQ" +
            "PYHGd4WhJ1gBlXwxekTz0OE6Ew2WYSfrxgUuqrMKe652mY4OThy6hKTlX0C1/NQ4olf8Yn3M3+M6HS1W4ZU1Y/19yQyxcV3eiX4GSFhAiU2RtfqLUJi5DP4v" +
            "NuN6ZYY+7Okr/jYgp64Ssa8OQ5GzGl6vNsCnYBO1QlT6eDn4t99vAO66GggNAiKTSYTSo/rHK1/BAAtvqcA71EXN5Lqf6IIHEc+pLri/R0Afqv9AFB/pQvR7" +
            "DDDnmgrCw13w/YABOAc7+5VNOJT6fwhUT2A17ZyWHo8OTjw6BfPQLV4AlWIxeshitd4xAVk7JF+EbmE8elxnoMl2EnpcpqKDPdPQ8hPx61t+je9y9LgvQreY" +
            "lEnEPw3N1mE1VeN8Ak58J/1z4zq8F8YG4CcsgCR1OeRZqz87hZnL4f9iE65XZEDdqu0n/hd1ZYjLOwxx1kq456ylDOA9WAMsIgKq1gtofxvkRzspSo/oH688" +
            "/woGuKkC92AnFGQi63gnFTsTuh9th3QfEVD9kOs/EMWHOxF90WCAzj716DXA1W4ID3XC92Tn+w1woKNf2YRDqf9gUGYe+Jtm65izapfZ6OTMQacgHl2S+VAp" +
            "FhlMQNYOraIyOir5QkrY3YI56OTFoUs0ByoifkPYQ8Svcl+ILtFcdHJj0UOfhhbr0Ia68b4haaamf2n83R/E1zIAEX/gyy24Vfn8LfGTH4Y8z6wrwYy8A9R1" +
            "suzVUOasG7oB1lZDuK2R+rHkRPhHOiE9rH/84gao1WHhDRW4JH4nE1nHOuFxQk/3I+2Q7m2DYEt/AX2o/gNRfKgT0Rc+YICDnfA90YkHL99hgCdqcPZ39Cub" +
            "cCj1HyxyLUP+q806+rTWJQ6dnFno5M9Fl2QeJfge5WJoDCs3STqzx5OMExahx30hxbfFvwhd4rno5MRC7ToVrdYh9TUmXuEwDR66+Akc90QaGWA+JKnLIM9a" +
            "BVnWSkiyVrymLGsV9fpQScKegBebcbsyE5oBxJ9RW4yY3H0QZC6DNGslNU54Y4CNUL5YC+njZd8M8H/YAARl5srftFhHne1xmokukssXzEaXOJ5q4XuUS6Dx" +
            "048JtH4rKbFrfJbrX+sT9pDr9eKfhharkIY6E++wrBHSvzL+rkHjXQYgYicGCHm5DVG5u+CZvZYSJ3nNWODvIyX+l5txszKjv/jbe8W/l7qOlE8+MyQDzC1I" +
            "pscVwm1hKbhrqiHc2gDp3lbID3dQJClF8nglo+fLG+B6N7j726E40gH3ox3wOE7YCffD7ZDuaSWrPYdc/4EoPtiB6PNd7zbAlS4ID3TA9/j7DNADzr72fmUT" +
            "DqX+Q0XdeP//bLGKONPjOBWdrJno5M1Ct2ju65Ze46/PDlGiDyDp0lXQ+K+gegSVeC66SNjjGoMWq+CmehPPyLSPbfl74bjLYIBDMWBdnAX+nfkQPdbvCdhT" +
            "fAf1Te1obu6gUpMLXp2AIGMppJkrIc9c9V7KMldB9HwZArM343ZV1oDif1pThKiXu6nrZH3KJINlkvkhi+C88zdCScyXsozsWOv3AxABucQVgrmwFJw11RBs" +
            "aYBkTys1c0koOah//NIGaCBjgOvd4OzVi4oS0THCTigOtUO8uxX8AQT0ofoPRNGBDkSf60JB2cAGmH2lC4L9HfA51on7LwY2wKm0HrD3tvcrm3Ao9f8YlI2O" +
            "+E2LRdi5LocobSdzGrqFs9HjvgAan2WvW3xt0BqDEcjyCdL6L0QXnwx4p6DVKrih0cQn8pNa/l4MZABuygLE5OxFQX0t9Z9F/mMJyxoasOTV6Q+agIhf+HwZ" +
            "gl5swd2qbGhbdUDvD2D4oR7X5GPSy50QPV/+lvi/GeBP3wAEDeP9rZrNg3M19KnoEs2G2mMhNN5LqfCHMgARPzGBIfxRKxdDJZwNOESiaZzngSGlOt+Hdxlg" +
            "Ss4e5NfXUP9Z5D+uN14vb2jEklenDCZY8W7xZ2/B3UoifrwlfvIDPK55hYkvtg8o/o82wIIScFZXQbC5HpLdLZAdbKcoOaB//OIGICHQtS5w9rRBfqgdisPt" +
            "VPaEiEhxqA3i3S0DCuhD9R+Iov3tiD7X8W4DXO6EYF8bfI52vN8Ae9r6lU04lPp/DMge3lYT38A2q6A6tWsMusQGA/iQwe5K6Awh0Gsj+K2E2nMJVJI5AGMq" +
            "2ix879aPFr77lIehYCADkBDIPXMV9hcnoLu1p9+gtbSxAQtJOPR8KSTP3zaBMGMZgl9swb2qF9T1RPS9//GEj6pfIezFdogp8ffvPT7JAKv6CIgI/0A7JPv1" +
            "j1ee9VBLBYzF+zn42gBXu8DZ3Qb5wXaq1SSDRxJLKw62gZz2wN/UX0Afqv9AFO1rR/TZdxigCZh9qROCvW3wOfIeA6T2gL27rV/ZhEOp/1CR8B3tL5rMvP1a" +
            "bYIqelyi0cWZDpVoDno8Fr0ZBBPh+5O9BCuoR/0q0uXokc+HShAHrWuUts3C92KjqdenH7lCGWDr2waQpCyDJGM5lJlrcLjkPrpa3pig9z+ahEML807qewJi" +
            "guerqOfB2VvwsCrnrZafXE/+4xOrchCcvRXijOXU9e+iInO1/ngUYoBXG6HMGqwBKqltheLdzZAeaKMo3k9+5LYvbgAyCF5wtRPs3a2QHWyjWk0iIMVRIqhW" +
            "iHc1DyigD9V/IAr3tSHqPQaYdakT/L1t8D7Sjvsv1AMa4GRqD1i7W/uVTTiU+g8F5OiSFhNP3zarwEotPRrd3OlQiWehRzEfGjIAJvE+ET6VAVqqHxMQ+hpm" +
            "f72XUSZQC+MA1ynotPQ/1zFWMqil1O/EuwxAhCh5vhzuz1fjQFECOlpU/UxQ2tCARa9OQpixBNxnixGSvfW1+Htbfr34dVSPEJi1mSrTWPDG/CQDkG2Fu8jx" +
            "Im0UxfvaINv/FQ2wq5UyHGk1SfZEcaQd8gOtEO8cWEAfqv9AFO5tQ9SZ9xjgYif4e9rgfbgd97PfY4Bdrf3KJhxK/QcLfPfdnzWbeHl0WgeU6VyjKPH3iGcb" +
            "xL/09fIGtediqJUL9SRhkfsC6nmvCUimqEc+z2CCaHRZ+Z2uH838+HBIb4BJcDk0BayLceDfmQdJylLIn6+kqG+tV1IZobaWrn4mID3B/LxjCHmxBUlVufpQ" +
            "p8/75O+Eyiz4ZW2A+Dkxlr7c95EYwOPFWnjlrYf3qw36DfEpS8G/Na/fD/BaQPNLwFlpENDOZiqXTije2wbZvjZcSf8KBrjSCfbOVspwigNtcDfE0vL9rRDv" +
            "aAZ/Y38Bfaj+A1G4pw1Rpz9ggN2t7zfA4x6wdrT2K5twKPUfDMiAtdnUS9ptFVAI1yiouNPQI46jhKyP+4n4l0HtsQA9kjlQSWajRzobPaI4imr53LdMQD7T" +
            "I4/Xm4ARjS5Ln5O1w4T/Yfy9g0KvAZwPTYHbxTjw7syDOGUpZM9XviYxARnw7ii6idbm/iYobKhFVm0ZVC3afmHPHSL+7I2U+PuW+T7KM1fD/cVaeOatp+YC" +
            "PLLWUKYclAE2EgE1QbqP/LitEO9thWxfK66kq76SAVog298KxYFWuB9qg+JwG+T7WyDe0QT+xtoh138gCve0Iup0+3sM0AH+7hZ4H2p7jwFUYO1o6Vc24VDq" +
            "Pxi0miiF3TZB+ZT4eX3E/7rl7xX/bKh406FziwGYUVC7RVN/94hnQU0E39cE3kv1ZVAmiEKXlf/x9mGMoZtgMAYgJGMCYoStBdeoeQFjExD2/if3/n2rIgM+" +
            "WeupzxmX9z5+kgE21FE/FplMIhSTlOLer2SAy51g72ihDEcJyBBLy/e1QLy9Cfz1/QX0ofoPROHuVkSdeo8BLnSAv6sF3gc/YIDtLf3KJhxK/T+EDjNPrsom" +
            "MIeIv5s7Vd+iK0jLv0QvZL/lUHvMh1o8Cyr+dIAZjQ5r39oOc8+sDrsgjea1CUhP0McEZGDss4x6rUcYSxmm29r3aNsoxb8b1+G9eMsAF+LAuz0P4uSlkGWs" +
            "7EdJxgoIni3FhoLLaGpqf8sEr38Ew3/y9fJ0eGeugzhjWb9yPsTXBsjtY4DkgQ3gMrsg2SVWLyD2ikrw19dBtL2JyqUTishAb8/XMcD8S52vRUXCBhJHyw+2" +
            "Qba3harTQAL6UP0HomBXKyafbEd+6cAGiDvfAd7OFngdbMO9dxkgRQW3bS39yiYcSv3fhxYTBVtlHZCrD3umQk1ErIh/3fJr/ZZB47GAEn+PQfydNv757aYy" +
            "72YTqWmnudf6Lvsgrc4tGj286VCL4qAxhENaqifoNcE8qEWxhp7A55hujHDAnWUDYigGINSbYAnWvbqIxqa2t3sCQ6r0ctkTeD5fC9FHiJ/w4wxQDPaKCvIj" +
            "UWvqJXvIj9sC0e4WSPe0fCUDdIC1vRnSvS1U2KA42EplUGR7mw0Cqh5y/QeiYFcLok62Ib9UM6ABZp1vB29nM7wOtuL+i54BDXDqMTFAc7+yCYdS/3eh3UTp" +
            "2mMTkA16FHo4MQbxk7BH3/ITARPx90hmoYc3DXCLRreNX2H3eAWvtwydpeTnneYeG7rtA3Vatyjquh5RLDSyudD06Qm03noTaIQzAcZkdFh5H24brAmGagBC" +
            "YgJ++hKsyb+AemICspWxXT/4vVCeBmXGWgiffZz4CT/KAPP6CGhbI5VLJxSRmHx3C659YQM0kplgYoCtzZThSNhAwgiSQZHtaYZo28AC+lD9B6JgZwvCj7ai" +
            "rEILqKH//+/d7N8GTD/TBu72Jnjub8W9bP3gn3qf0LA98mRyN9y2NvUrm3Ao9R8I6glKZ41NYAZcJ0PFmfKm5afCntXQ+q6ARrkA6tfij4LK1r+k1UwmNi5L" +
            "N8bzbzstPDZqaEHoNYG+J4h/YwJiKMoE8QYTRKLLyvtQqymn32HK/dCbBnU+OAVu52PBuxUP8aMlkD1b8R6uhPTZCgjSl2Jx3kkkVr3E05oC7C2+A2XGGoh6" +
            "xd/vc4MjSYW6Z6+BJ1kQl9drgCXg34zv9wO4zM5PdoktAIMIaHkFtauKLCgjmZRecrc14czjbqAH0A4Qtn0qiaAqqrSIPdsGFhHVrmZKNEREsn0tkO5qhnBL" +
            "I3jr+gtoMPU3Jjk5QrGnGbvudiKjQI3cYg1yijTILlTj7ONueO9vAX97E/W9Cy+1I+llD3KKNfrrijW4laHCtNNt1DXGZRMOpf7GaDPxcNTY+mWSlljFjYFG" +
            "FEu1/Gqf3rBH3/JrJLOg5k2lxK+28y/vNJO98+gS3Q+8v1eZe2zWOgRCy56MHv40ylQkHCImoMKhwFXQGsYEWmICZiS6rL32f9AEH2cAPYkJOE8Xwv/5BoRm" +
            "bQU/fTFE6Uv7XTdUvjaAYTb4Uw3A3tqM6afbkV1k2CDeo98c/rlINqLvf9BFiVKwY2gCGkz9B6Jwh/67wo60IuZkG6acaEPk8TbqPfJ67zW87U3wO9iCaHLN" +
            "yTZEnWiD574WcEj4M0C5hEOpf1+0mcod1Lb+z0gLrOZOgUYcCw0V8/cOeFfoY/5e8TMnQ23nW95pJv3g6Q0wdfnHzgmKbXAIhIZFTDAVGvFMaORzqN5E67vM" +
            "YIKlVO9AmYAxCV3WHvsxlv9PxuW9huOuyBTalklwPhg9ZAP0kohemL6EMoTxex/DoRiAPvtVistMIiBywGy5QUD1VCalL4XbmxB5rBUbb3Vge0IHtt75dG4z" +
            "PC6+1A7Pvc3gbWuCZKeest1NkO9tpuJn6c4mCDc3gLe26qPr3487m6gN9KR342zVk7tV/+/sew155Pe5hpBq+Y3L68Oh1L8XnaYeNt02PpmU+DnRenEq4qE1" +
            "ZHuomF+5ABppb8s/GWpb36pOU4m3cVnvQvNo9j93m7vvICbQsiKh5pOB9UxoqZ6gjwnIrLJ8LnQGE3RbK/fA1uOfjcuj4LAzMtV+y0Q47Y8C88xMcG8M3QCf" +
            "m0M0QKrzzAK4ztUfLcJdXU2tpyFpu74kgzjOlka4bmwEfUMjXD8jmZsayYkJegGRDM4Og4D29BHQpgbwVvcX0GDr/zU5lPoTtJl5juqy8UqH6ySoOYaW3z0e" +
            "2t48vyHs0ZKWn09i/kho7Xwqukykgz+9wYCWCYJf9lgodsKRmGAyZQISZmnJwJh8BzEBMRxZQkFMIJgGnWsIOq3kW8lstHF539F2RDyx3zwRjnsmg3FiOjiX" +
            "Z0P0YBFkT5f3E+bX4lAM4BKb98R5Rj7IGfvMRaXgrCC5dP1A0viH/VocioD+r9e/hib9uw4bj8ugB6GbHQ6VIAZq+Wyjln8+tNI4aPgxACsSWnufSpWJaGin" +
            "N/SBboLgl90W8t1wDICWHUGVS3ocrUIfDpGJNWI6lec8dImnoYcfiXYnH027nSTQuKzvHLZPSrfbFA6HXZHUPQJY5+MguL2AWnoge9pfnF+D7zIA78bcROP6" +
            "O8/MSycCcplVAMaCYrCXlYO/tgrCTfWUiEhK8WtTvKMR0t1NkO0hE1okpGiEYFM9uKsr/uTq3+DoPbLF0aOn080frdxQtIui0e0+G2pfsrZ/ObQeBvELpgKs" +
            "CGjsvWpV5qIAfPfd0E5vMAIZ3PYQEzgFQEeZYAq0En04pPaYB5UyHp3K2WiTTUObIAJdnGC0OnkmGZfzHW3bpGTbDWGw3zYJzvujqV6AfWk2tTVSmLgYouQl" +
            "EKd8XUoeL4P8yQq4Z6yCx/M1kKWtoO5bwL0296Zx/Z1jXyU7TX8Fl9hX+jBiYQk4ZDC5phr8DbXUD/e1KSJLmsnWxu0NkOxogGhLA/jrasFdWfEnV/8WutKz" +
            "3kWpaXHzRRM3CC2iSLS7z0S3koQk8ZT4tfw34tdMEAfhY05vGACUCcxl+0hPAHYEtFRPMB0q6XR0SqehTTYVzfJoNIkmop0XjGaGb/87xNhvj9xhsy4UdpvD" +
            "QdsZAZf9U0BumEdMwL02F7zb8ykzfE2Sw7nInWokiUsgSVoK4YMl4FybC+6l2f1ucECPy9/hFJMH5+mvQI97BUZ8IVgLS6gbTnBWVIC7uooS09ckn2xuX2/g" +
            "hmoI1lVToQ17WdmfXP1bGEp2NV3e08D0RC3HH43CcLRIotAhngKVeOqblt/Os6HHRBSG72h/YVzGp4CMCbQW8v1w8gPYk9DDi0QnP4Jq9ZsF4WgUhqFOEIxm" +
            "fiAaWD5lxp//jrZhyjCbtaHNxACEjjsj4XJgCnXPMHLjPNa5OGqZNNkw/7VIxiGcq3PBvxYP/vV54N+YD7ezsQ2up2KHGdffNbZomGPMy2aXGYVwnpELFyKi" +
            "uWR5cTHcFhEhlZEf7utyeRm4K8rBXVkO7qpy8FfVgLW4pJ6xvPyHP7X6N7jK/7uKLm2tZcpRyfJELdcfTfwQtPHCoOJMBFgTobX3bNCZCcPxOfbwDgAyJtBa" +
            "So/CyR9aVig62KFo4QSjkROAOrYvatjeaOB6o8HNt98NPig4bJ803XptiNp+8yTQtkXCaVc0nPdPofYI0I9Mo8zgeuLrkfRAzFMz4XZ6Jthn40A/Ok3jdjY2" +
            "zrjevWDE5kx3inmpdplZDHpsMVxnFYMxtxSMeWVgzi8Hc0EF3L4mF1aAtagCrMUVYC+pJMsc1G6LimKN692L/8v1J6KupStWlrrwUeumQL2bF5pZfuhiBwLM" +
            "IGjs3Rs1ZoLJnyvseRdgyvlXygSOnlAzA9DJ8kcLyweNbp5ocHNHpauspZbpNd74cxQ4F+J/Qdsyabb12pBGQpv1oY12G8Mb7TaFN9ptnthov23S1+X2SY20" +
            "7RGNtJ2RjQ67IxsZR6fPoV+P+VvjeveCE1/xC/qM3NmOMS8bnWLyGp2m5jY6TSPMa3SentfoPIPw1VelS+yrRnpcQSM9Lq/BLb4gjrO94hfG9e7F//X661wD" +
            "/qWGrlhXRZe11NIVqgaGsqfL1aurx17+RG3O5WPEiC/S8hsDNP4/qW3EizodZHUddO/uBlePnjqGvKuB4ZHbyFa+XmP0Dd/w2QFa/N80unj9Twvdk9vO8PTt" +
            "YSonNFu6/ovxdV8apEfqdBT9tt3FndXu4uXVwfGd0Mr0+zfj677hG77hG77hG77hG77hG77hG4YM0OL/otxryS/bPLf8Cj6bfq323Mbs8d4Wp/XbvlcXuPuC" +
            "LmDHdl3w7ijdpIN2iD/xa8KWift/ie/wUWtAvuFtkLU0Lzb7u2ZsCUrNPRBd9nx70KTtwW/SjeT9J2u9rNK3BjzKORhV/mxTUEzf939qqNvFd67b6XqpYY/L" +
            "9cZDDL7x+z8ZVNFj/raDvei/OgUrp3VK1zzTuG8q18k3tuqkG7u1onUanXg9IN0EnXwjtJ5b1Tq/HV260D3tuon7WrWhe5/pwvcH6WYd/W+dZPXPjcv+hsGj" +
            "9Ljk52nrlady90Wg7tIiPN/q/yg5nvkPve8X7fX5m7T13vty9k5C7cWFeL4tMC15/Zv3f2qo2sq6qzpCg/qKE9qvuiYXJdD+xviaHxVFtMn/1Eqfb9POWbqx" +
            "m72sUM1dpYNgPV6Tv87AtQBvrf6R/E3eE64HxBsBrx3Qhe7T6cL31eom7luqm358dL1y/U/2R/kpI2075xcpaz0uvdgTjtrLS5G5PSitrwGSVkt+/nidx8ns" +
            "PWGoubQE2duDnv2UDVCz3TVTfYoGJDHQlcypQQLr18bX/GiocIozaXWOP9BBX9AJ3hqD4InQ10A3BFKfJaaQbwZCD0AXcUCnizi0TRe+67fG3/ljIG8389+K" +
            "TnE3tWUot+oaA8YYv/9TAmWANe7nn+8IRuX5+cjY6v/Y2AAp69yPPd8ehMpz8/F8a8DTvu//FFB+RvDL6j1uo2uPsNg1+92KO865QnWPi44UUVP7bb5X+3X+" +
            "uI5bn3j84aeAnORbbT2F1+o0Jw2c1Xrh89b2E/bHkOolFJuBiKPQTT70AJP2uxh//9cECRkKj7MvNt8VA0Xe0Fb6p6D5HTuJfgIgBkheLT+fscUfJcdj8WyT" +
            "T38DrFYcS9/ih9ITscjY7Pv0p9IDlO50/ZeqbSLHmgOswzUHGJ0tp1hoPMtC8yUuWq7z0H5LgJ6HEnTcE6MzUXqn45Fc1HlP/t/G5XxRlE+Y+MvKCRFTWhzi" +
            "msBbDfCJcFcbuOrzkLsSEKwFgvZCF36gXjfpQKQu5sA7lz18SRSf4ATWXhW046U78EoJbYmvTlfpv9H4up8KiAGSVsrOP93ojfyDUUjf6NXPAMkrZceekPcP" +
            "RSN9o/ePbgAkxP9FyXqBae129p7qnSy0HmWh9TQT7RdZaL/GRecdProSRVAlS6B+IofmmTuQ5QFkekCTrrilTvN0qrru+eX1UTI67J8rJ4Tv6XCYBfBWAnwi" +
            "2JVfiCug464APLYAkUegizy0GvF7v+oAqOIw51+Lj3Oea9LkQLYCyFRQvYCuPKBE1xj2kw2Fnq6RnMnYqMSrvSHI3KhMBt6+ZdDTddJD6RvcDe97pAHxn3U5" +
            "8lCgW8/865I1gtDqTfyK1t08NOxzQ9MxJlrPMdF+iYWO61x03+WjJ1GMnlQJ1E/l0GQooM3ygO6lJ1DoDXW2Z4f6qftCPPiCPXPSbyQ/rxwbuq7HIQ467nKA" +
            "bxDplyZ7GSDfAEw+Cl3EvhlZ0hNfZREVQeEx9urGG0I1Mt2B5wo9yfMSX+gqAy7+mMIxws9cbFz+x9Ga8YOCyxxzKk5w6/I8MW4tdcfFuaIMb67TGFsz599Z" +
            "Wzv+XkanjzoZK7h8cZ4IN5a448JcSbYvh2PibOv8R0cr1m9HfKVFagR1y3l/X7SSF125VtDYsl2Ihp0cNB5wQ9NRV7SecUX7BSY6rnDQfZuLngdC9CSLoX4s" +
            "gyZdDk2mO3QvldDleALFPtDmeem0GR4bkSL9/INkcoZ76djAiU02MdBxlwD85dDxln09cpYCinXQhu7pVE/cJzSu35dAwUnxmNJT7CKkG4SfYeAzBZDrCW2p" +
            "f72uJlBi/LmvDalU+lduzjxvhhPnIZ3mVuxsyyjkO7m2ylzoIBQ50jscLFyyHCwZmS52rGymA+eVjClo9eQJ4MUTQskTd3PpwmKWi7CA5SxMYTtJYtjsL9iS" +
            "9kHZSrGoZp2kqWmzFPVbBGjcxUHTXgaaD9PRetIF7ecY6LjMRtcNDlT3BOhJEkKdIoHmqRza5wroXnhQBtDlegElfhR7MpVxH7uv+J0oGe3nUm8RWaFjLQT4" +
            "RJRLvjKXApzFgOdm6ML2pOsmH+y3CeNzAoj/s8Ij7FPt9yRAhrte9MYs9iOh0CNdZcSPuqrQjS5w4zIFnTymCG5OXNDtOXCwYMLWhA7rsS6gmTFAt+HBzUEI" +
            "Ll0KEcsdEo4X5HwfeIj9oJT6w1MaAA+RH/Wa0E2hIyYw/p7PjbLl7D+UrZTcb9/qjrqNMjRuE6JxJxuNe13QdNgZrcdd0H6ajo4Lbui6zkF3Ag89iUKoH+sN" +
            "oHnuDu0LD2iJAfK8oMv3AaoDoS3xy9Fle1oYf99Ho2is/P+Vjw14pHGZDfCXDiDOr0fKBIG7SCh0FnsTvth44NUBjqD6HL8OZLBFSHqBvnyqALKV0JX6d6Aq" +
            "eKbx578mmI6CxXyWGByGEAwHLlxsOHCcwITtWFfYjKbDfhwDDmZsOFvywLATgeMoBd9VARHTAxK2J6QcL0g4nhC7KSFkeIDnLAfDVnDM+Hs+NypWiiZ1bfVE" +
            "zXoPNGyWo3GHAA07mWgiBjjkjLbjzmijDMBE13W23gBJIqhTpdQgWD8GUOrFX+ANXaEvRbSGQJvnuwEXgt+5V2HQqPp3z78tGeW9vN0mGlruQuj4i6HjLfrx" +
            "yF0ECJcCE/dBF74rSMdc/9fGdf5UVJ0W/qroCPuu5pH8jdgJSfhDQqHev58ogEJfaEr8X+jKfry5ATdHoRPDjv/C1ZandbbgwsGEDfvRTFgPZ8J6GOMNhzNg" +
            "O8oN9mPYoI01cBwHtPEcOI7jwEFPnf1Yt2LbscwPnsr2KShcKfpt6QrJ5daNXqhdr0TDFhkad/DQuIuJxn3OaD7sjLZjzmg/7YqOSyx03WTrQ6AUMTTpMmgz" +
            "PaB96QntKyJ+H73wi3yhK/YFaoLIa3m6515Wxt87ZLz4H+F/lI/1r1G5xgECIsIFPz65CwD5KuhCdr7UzTzzS+M6fyoKDvKmNF8RteOpOygSoT9XoDFBjppb" +
            "cr0RiAHSSG/gQYVC2srAncblfE04mrJZThacGmcLDmgmbrAZ5QrL4S4ULYY5YcIPtD50gNUIF9iNdoP9WDbsx7JgO5oJm5EMcn2r5feuSuPyPzeKV4vE1avl" +
            "mto1StRvdEfDFjEat3PRsMsVDXudqR6g1WCAzstsdN8m4Y+h9ScZIBL753lS4keRD5WUQKk/UOYPlAfoTZDv5WP8vUMC2UVTMtY3pN5qInTc+QYBkscfn+At" +
            "gMZ/s04Xts3VuN6fgqL9zPElRzmZSFEAqXKApD/TFEjaJ8XccDFmBIlxbbPE8LocSJEDOd7QFvpW6ioDmMblfS3QfGh/w3ThZTJcOHCyY8DWwgmW4+xhMc4e" +
            "luOcYG/KA82MDzsTDmhmXNDthGDThRBy5OC7ScF04sPRigFrE/sqU1PTTw8dPoDS5WL39s1eqFnrgfqNCjRsEaFhOxsNu1zQuNcJTQcd0XLcCW1nXdF5lU2l" +
            "Qak5ABL7Z3lAS8Sf7021+ij1A8qJ8A3iJ2wPg67Uby7wCQssXwwT/LJ8jG9Gp+M0gD8fOu68nwzBmwdIlkEXsPWiLub6Z5sAKTzI2thxU6zDYwXwWE6ZoCVB" +
            "hnClELZWQthYCuEjEqL8kvSNAQjJgLg08ILupf/fG5f5NcBkMv+B4cLNZjhz4GTLgJ2FMyxN7GFr6gJf5gpECU8iSnACUaJjiBYdw0TRLsjYIZDylRBz3MFy" +
            "EcDRhglrE1q17WjbL5oBeklSn8tFK1s2KlG7zgP1m+Ro2CpA/Q43NOx2QeM+RzQdckILGQMQA1xjo/u+AD2pUqjJwDfHE9p8L33YQzI/ZYT+QAVhgJ5NIdAV" +
            "+dzoeub5v8bfP2iUjvRilI3102iYJO8fDx137k+KIL2B/6Z2TNne71iUj8GrAyxm+UluBZIN4ifCfixH8QUp5FwhXGhC0B2EkLCESNkneXNNkgzIIDPE/i2a" +
            "iqD+x+x9BQxogPH2sDNzxSTBXkyTnMc08QXMVFzATPeLmCY/DU/uVLiLfSgTcOgiONm6fRUDlK0Wji1bIcqsXatA7Xp31G+WoX4bH3U7mKjf7Uz1AM3EACec" +
            "0XaOgc4bHHQ/FKEnTQYNif2JAcigt7f17w17+vYCNcHQFPjUqrOVzsbfPyhU/AfnFwXDlfvrLcMASnBz3ibnR6BRHcCLh06xQqcJ2DzduP5DRdFZ/j8VHmSf" +
            "1twnolYAyXKADIJT5Cg8K4VS8MYAMo4Qj/ZI9Nf0XkdMUOgHTZFfiq7Ee6Rx+V8aAxnAyoQGKxMHOJoLILCfBLHDVHBtQ8CzD4WYHgIBSwJ3sfdrAzh/JQMU" +
            "LhMxipeL1dVrZKjboED9Fgnqt3FRv4OBht1OVA/QfNhggPMMdN7iojtRSBmA9ACaHCW0+T7QFfv1MYBB+L09QGUAmafRqfN8+t1cY1DI+o3kXwpHKFNbaZMB" +
            "SnCz3pAdBx0r9uuTQ3qiN/UAl6Rl46Hz2/jJKbtX+9wCG87x2ygxE1EnGZgsR9EABkgmBiDXUuI38LE7dKUBalQFfPW0KDEA04X30rgHsDalw5exCpP5xxHJ" +
            "PYoI3mFE8o8gnL8TCvYkyEgIxHUHy1kIJxtiAIe6L22AV4tFgtq1UlSvlqJugwwNm4Vo2MZG/Q7X1wZoOuyE1hMu1Exw501iAH0P0BsCkfifZHx0AxrA8Lw5" +
            "FLpi/48b0D/9NfPfSkZ75nU5TwEowRHxxUHnNgNa5WKoFx2Heu15qFef+/Jcdx6aOQegk86HjjXzdV1AyJsNne/aq8b1HwqKD/JGlBzmPAJp/YmgE/vwkRxF" +
            "Z6RQ8o0MsFvyRvi91z6UAS98oC3wK0R50Fddwcrj8f6e4cxNYzgZDGDuAvMxNNiaMBEtPIk5svuYK03EbPldzJIlYLrkKtyZUyBgycFnSsF0FMDBkgmr8Q75" +
            "tLG0d9844jPg5SK+uHGDHDVrZajfJKUMULeNjbqdBgPs7zUAHe3nmei8wUX3QyF6HkuhziCTXyT9qQ+BdFTmp48JensA8ndzGHR5/vGQSod+4O6z39F/VTra" +
            "q6bHdSrAjYWOkDmNuo+T6tpzdFZ1orOyG50VX4GV3eiqbEfPoXvQyokJplP1IfUCfza0Hsv7nU48FOTuYk3ruCLW4KFByA/6MFGOolMDGGCXBNT1hH2vJyYq" +
            "CoSuLGjTJ2UghggOh/MLuiP7oqsDG062TNiaucByjCOsRjvD1dwTfOtIiGymgmsZDo5lOIS0SWA6CMB2FoPlJIKLLZcaL1iPdbhNG0H7O+PyPxea1vL/qWiZ" +
            "YFP9Oilq1kspA9RvFqBumxvqdtLRsIf0AA5oOuSo7wGIAa5z0XVfiJ4UCdTP5NC8UEKbZ5j46jsI7hsCkb9rg6DN9bqCB9L/Ma7HB5H7B8l/lY5WtmuYU6Hj" +
            "ztDTZTI0U7ais7wLnR1AZwvQ2foVSL6nC+h+UgZt0EroXKOp+oCQHwetZH6Ocf0Hi/w9XKeKY9x83CNiVugF3JcP5Sg6OYABdkreFn0v75L0qCe0eX5tuqoA" +
            "ufH3fSnQaLS/YNiz4+g0lsbJhgVbE1dYjnKGxUgnmI2wh+lwW5gOs4HpMFuYDbODzTgnOFlxwbATwNWWD0cLNqzHOOssxjisZX7P/OyTi70oWyEeU7JMmFu1" +
            "Roya9RLUb5KgfgsfdduYqN/pojfAfgc0H+5jgGtcdN8TGNKgCmiySRpUnwWiJr4oExiFQeSxKhDaXM8SXYbS0rgeH0T+MIWwfKy3Sm8A0uJOh44+GZqoTegq" +
            "aNGLsvErshXoTi3RG4BBDKCvE2UA4ex64/oPBidOSP+8aB9ng+aGTC9eYgJjPhjAAGwhkndI3oje+DMJMuBVAHTFAed01QFDu0HzJ8DFnv0HF3t2pZM1Czbj" +
            "XWExwhkWI1xgMdy5Hy1H0mFvwoKTOReOE9iwG8+ExUjnJvPRLkQsX6znKlspdihdIVJXrhGjdqMUdZtFqN3C0RtglzMa9jgaGYCBTrIM4q4AqkdiqJ8aMkFk" +
            "HqCQhEFkAVzvBFggUBn4xgBkIFzgrVFneQ59fqZ4pLu4fKyXSsMkqz+n6UmPhCZq449jgDagO60U2qAV0DGiXtcJ/JnQcqc3GNd/MMjbwZZUHee34o5BuKT1" +
            "NuZ9OYpODNADEAP0Ct74MwkkdHKHriBAo6sMDMWJj4hBPw4/c7Fxm+xozlTbjmfCfJgzzIe5wPwH+gB0gdVIV9iOcYPNWCasRtJhMYq++Lvv4vvfLugzony5" +
            "2LlhvQxVa8Wo3SRF3RYR6rawUbfddWADkDQomQcgBiDrgEgq9LlhARxZAvG6BzCkQYkBKoMMJvAHGoLJOqGhr9gt+qP7sNIxHh0aJhEbMUEMdK6ToJm4Gl3Z" +
            "NejshD4M+hok39UJdN/Pg9ZvMXSMSKo+IORPg5Yb89K4/h9C1l7pr4v2sy/obsqAewq9aAfiPTmKjg/QA2yXvC14Y94mcwNkjUpAJioDTY2//0uBhEIO5m4b" +
            "bMe7wXK4K8z/SKc44Q+Ern1IXidLJRiwGsGExTDnE7aj2V80+wN897OKFWJ+8yY5qtdLUEfCn0181G52Q+12Oup3OVEGaDLuASgD8N4YIFNhyASREEi/BJrq" +
            "ASpJ2BNEhT5vDBAEvPKah/gh3n8g/3fCX5WM8ahXu0YCXJIJmgKwJkMnmQn1+jPoelKGrhc1lBm+OF/WoOtRITQL9gHkxgrsKEOdYgBeDHSc6BvG9X8fyH9G" +
            "3k52WOMpAXS3DYIlvcBAvCtH0bEBDLBN8kbsxp95TQVQEAhdSdACnS7ii8XVxqCZcv7Vegxzofkf6Q0TvqdDT1dM+H1f6l8z/yNdN+EHl11mf3D+nXE5nxtk" +
            "v2/ZauHuhg0y1GyQon4jGQDzULeFibo+BhiwB0jgGwwg1S+D7tcDEAP09gAGA5DXagLJitGrSBviQPjp95J/KxnpXtTtHA5wo/swCuAYSJ5/Lb71nYa68IgJ" +
            "ookB9hrX/33I3eo6tuIAJ1t7XaYXKTHBu5ggR9HRAQywVfJG6Maf6eUtGfDIE7pX/o26irDPumbpQ5B+J/1zyxGuSstRrq3mf2Bgwu8IXWH2v64w/X90mP2e" +
            "LJV2U9mOcVtmOeLrnNZcvJ43ony1IK9uvQS1G6So20jCIC5qtzD6GMBhkAZQ6pdAk9lgagxAWvxgoDIUqAwDKsKAshDqb22OT5nuucLMuD7vxYv/FPyyeIQ0" +
            "s50WDHDJZFgfciKpey99dZLv7VsPHgnPJutU3Oh1xvV/F4r20v7m1S7Wgs7zYuCm/MO8LUfRESmUPCMDbJEAZGUoofFn+vKaDHgZAF1B0H7UhH+x9OJAOHHi" +
            "xJ872jHLLcc4w3ykIyxHO8HOlAm6jQAsBwk4dGmrzNNzrPHnvhRK13EmVKwRdBMD1G0kIZAQtZvZqN3KQN0OF9TvckTDXoc+IZCz3gBX9ZthKAP0rgZ9SUIg" +
            "P+iKg4CyMKA8AqicDFRNAapigMoYoDwaqIiCrjhco8v1tzeuz3uR9z3zHwqHS642WvkZhPcTJI8YIRKd3OhB717K2eHmVH2Y36C5KgNuKoAb8vfzlhxFhwcw" +
            "AFkR2ity48/05XXSS7hDl+MPXWmQB9lpZlynLwU+jf9PLo7MciszGszH28J6ggPojmyIeHLIxZ6QCDxaJRJ3c+PPfSlUrJLaNpJWf4MY9ZvEqNskQM1mFmq3" +
            "0lG7wxn1u4kBaHoDkHkAsiOMMgAbXXf4UJHlEKkSaDLIXgBf6PJDoCuZBJRPBipigKoZQPUsoHo2UDUbqIgFKqYD9dOgK4oc2jbaBBrtL4pGSH3Lx7lDwyRh" +
            "0KSfHnmR0LIn1qlYU8cZ138gkFWIhbs5h3ouSPXCHAxvylF4UAqPPovhiAEebZS8EfiHeEUGPPUhodAjXd3E/zSu15cCZQAHZrmVqQPMx9nB2swRdBobArYM" +
            "UgG1BKJVLFZ8vq2D7wE5W6lqnWhm8yYJajcKqda/bjMJf5io2+aCup2G8GcfDU0H9AZoOe6CtjOu6LzCRtdtHlQPhFClkN1gntC+8IPuVTB0RZOAksnQlZEW" +
            "fwZQHgdUzIKOPJZNB0qnANVToH0ZvANZ0qH1wHm/Zv5b8QhpaadjMMCbCHB/YuRPQrdryEEd88MDTJKKzNvJ8ag+zNdqiCCvkfBkELwhR81xKdw5QjjaCeFk" +
            "L4SAIcQzkgUi4ja+fiBeJUZQAPmB0BUFTtGVSr7K2ac/JQPUbhP+R816YWn9BiFqN/FRv5WHhq1uqN9BR+NOJzTtcUDTPns0H7BHy0EaWg/R0HrUEe2nXNBx" +
            "kawIZaE7gYvuJAF60siSCA9osr2hyfGDNjcQ2rwgaPJCoMkNoR61r0KgzQ2CNs+fNDzQZHtW9zzxGFo2rvQ3kp8Xj5DMbbDwgo5NeoGfEHkToWWH9bS7Dm4T" +
            "yvOd3H8v2c1N07f+Cr0oB8Nrcmguy7F1qhhsF30PsCRMhObTBhMZX/8uXiGTauT0goAqXX3ICOP6fQm80wAcGaRCJcT8r2eA8tWC2U1U+MNH3RYu6re7oXmX" +
            "C5r3OqJ1Hw1tB+zQdsgO7YQH7dFxyA5th+3RftwBHWec0HGZjq4bTKjusaBK5KAnhYeeJ3yo0wVQpwuheSaCOl0M9TMx1OkiaNLJ30Kon+mJl2Ko0wS7gCHO" +
            "ybz4X8Efi0dJO7pdAgF+KMD9KTAM4IejyyUwrWT0h4/vKF1t+fOCnW4xLSeE0F2WA5dlAPU4SF6Ro/W0DNeXi3FxsRi1x6R6URtf9yFekgNZ/tDlB278GgNi" +
            "Go3/T862zGprEydYjKXBxsQJzrZscF0lELIU4DFkHRKO+6fvm/0AipbxplSvFaJqHR/VG7mo28pC4046WvY6UOJvP0hEb0eJvuOQreHRDh2H7dBx1B4dJx3R" +
            "ec4JnVfoUN1hQPXADaokJlQpDKhTCZmGR7c+zxlQpzFfU5fGAtK56EnmTkf8d4Mfh6X9zuUfC4eLj7ZaeEPDDgJ4IQCXZIZ+RBIjskNQb+8TOZjbbBZt5wwr" +
            "2cWu7Tkn0YvwomzoJClTsu6HLH4jk2fG7w+WN8hhTn49uuJAJ+N6fm7Q6Z5/SzNj3rEexaQmu6xHMmAzyg22Y1hwGM+FiwX/pZAh/A/jz30uJMTT/qJgKc+/" +
            "ZDlHVbWGj4q1HFRv5FBxf8MOZzTtckDrXhraD+gNQLX+xACG5x1H7NBODHDCER3nXNB11RWqBDeoHrKgSmZD/ZgDdRob6icsqJ+yoH7iphc8eaReI+9xoCFM" +
            "4wLPBNCk8btV9/leQ0pGFP8gti4bKS7vpPlCxw0COME/HikThKKF5nur2E75wR8vK572d4W72Vvbjov0ArwwRBqEm79LgoNxYuyeLkb6JmIkw3vG13+I56RA" +
            "qi+JTa/pdF96+2T8nzmZM0c4WjL3Wo51UluNd6KOTGG7iMFwEGTQTLhfdN1P0SafX+ctdqsoX8VF2UoOZYCqDSxUb2SgZosL6rY5oWGnI5r20tCy3x4tB+zR" +
            "etAebYRHaGg7TsYAzuigZoNZ6LrLhSpRgJ7H+nBH81wCTZYEmmwJtNliA8lzKbQvZRQ1L8nqUTk02XJos+TASwU0aZJi3RPP743r+06ARvuLwmGC4Mpxcp2K" +
            "7gdwAwHOj0RuMLqcfIprLD1sjOs5EIq3cJ3K93BU2vNSvQDPD5EXZeg8JUWsj34ATLMVIlIhRM3BjyyP8DI5XtEPmrzAAHIorHGdPzeYLswZlmZ2KqsJ9nCj" +
            "cyEVukMkkNyOH0or+BHIW8LZ8GoJE4XL3VCygoXy1SxUrGOiYj0DVRvpqNnsjJptTqjbSbI/jtRGeJL/bznmjNZTLmg7y9CfDXqLh24qAyRGD7UYzh3al4YF" +
            "ceRYFLI/uMCbOiOU2iRPzQ6TpdIGko0zRb7QFvoA5PCsQi/oMj02DCkZceU75l/nDxMuajVXQs0gJggAOP5fl9wAdDp599RbePjGf/fhOI5Ke25j3+k8ITa0" +
            "vh/BCzJUH5BC4qbPAjnThBCSLBDpBYiYja8fDM+S9UdeZECcg+awD45hPgXBwcF/6erEjLc0tVeR+QCmMxdivgICruQe2URjfP3nxIv5zMaCJUy8WspA0XIm" +
            "SlcxUbaGgfJ1dFSsd0bVRmfUbHVELZkA2++EpqPOaD5JR+sZBtouuKHjGpvaDtl1T/jmVOhMd/1+gFwifMNMMCV4f6DUsArUmGRJBNk5RjbPkLVDxb7EQOW6" +
            "vCHeJ/jZv9P/tnC48HSHObntPDEBESaZKPvS1BtA4+yLagvFirTv3j7peCCQtGfRdlZ49T4edERwvcIbKs/L0H1ShvmBImoewNFeiCgPIZoOSz++TMIL5NAt" +
            "P+jy/FagyOeLnXD3Yxogcx69Pn8JA3lLXFG4jIHila4oWe2K0rXOKF/nhMoNTqje4oCanQ6oN+wCaz7hQh2K20oMcJWFDrIdkhjgkYhaBkF2hGmylIZDscim" +
            "GB/9zjByKkeJH3Rl/nqWB1B8vVmGGICIn9pI7096j1ZdgWLoS9VLvhf8vnyY8EqbuTt6GN4A1xfgfEGS8tm+6HLwQpWZfGf6b/mD2q73fAv7n4t2cPJUJ6V6" +
            "wZ35BJ6ToeaAFJcXinFqthilZDskEb/xdUMhSaNeV0L3wr9BV/zl0qI/pgGezaM35C12Re4iOvKXuqJoBR3Fq5xRssYJZWsdUbHeAZWb7FG91Q61O+1Rv4+G" +
            "xkOOaD7mjJZTdEMI5KY/FYKcC/RIpN8Wma4whEFkZxg5IsVbvzCOOh6RGEK/SI4yBiF5jZC8n+cJ5HtDm+XeqXsh/6NxnQeFgt9x/qdomGBbvZkM3U6e0LF9" +
            "AK43wPnM5PoATB80Wsu7y00k00pHSAa9aKtgC3tl3T4BcEauF9unkgj+lAzak4bnxu8PlacMRkjyIftWjxvX/3PhRzXAbHpT3iIGchbR8WqpKwpX0FG00hkl" +
            "q51Qvs4RFRtoqNxIDGCLuh22aNhth8a99mg66ICWI2Qs4IS2U71LolnousOF6gGfOh5R/URCnQ6NFx5ArhIgwn7lBbzyBvKJyD31r+V5ATlK/XXk/g7PyTJ1" +
            "OdRJQpXuqfLjG56C30n/sXA4f3rZaFF7h40H1Awvg3DJ4yeSmInlBbWjJ2onSItLxgm9T3w3tAmMss28++pDJNxQAGc+E88Z+DnLvKKENt03w7j+nws/qgHm" +
            "MppfLWbqe4AlTP04YCUD5auYqFzLRPV6Bmo3MlC/mUnNCjdtZ6N5Jwetu7lo2c1Dyx4+WvYJ0HJQhLajYrSflKHjrBwdFxTovKxEz3UvaO/4QHfXD7p7/nre" +
            "N5D6m7zuB12CH3S3fKC76Q3dDS/ghje6zsvrdFc/nEV8L9K+M/3LomFsReEw3ovacRK02SugdlUCHE8DyfPB0hPgekLnpkSngzsaJ8hQMVp8p3CYgGb8vYNB" +
            "9QZhXP16YX3HTnFjx66fJrv3SBq7Dkrruu94DXox31DxYxrgeTxzzIt4hklGvJPJi0UMk1eEyxkmxRQ5FCvW9FJoUrtRz4YNSvaLWX55lQsDUTnfC3WLPdG4" +
            "zAst63zQutkHHbsCgKOh6NgXUNJxPIjXftrX5L089jZVx3xN2o54j/xsO/Uyf+/63yU/cEJLRvKzy8YKNM1WMnQ5ukPL8ADYfUXu0YeG19hKaJkeUDl5oMVG" +
            "hkoTYXfZGEFixQiBe8H/coc+SPmGt/BjGuBT8Hx6SOzz6UGtJXOCULc4AG3rAqHaHQTdyTDgcgS058Mbeo6Ghhl/7kcDvvvuz178D+M/ioZz3AqHcy4VDuM2" +
            "lY0RdVebiTQNlhK02MrQbi9HB01OPbbYyVBvJdFVm4nVFWOFXcUj+HUlI3gHikdybciRLMblf8PHwWCABZamNFhPcASLzodU6AEhT5L0UzZARXzwL17EBbHz" +
            "5wbdKVoY0FazNlDTtidI230ytF17Y+JZ9fVJbsiSfrVbOQ0JZC9B1m9Zvy4ayXMsGsWbUjyCt6V4JPd88XBuSuEwTnbxCM6jktGcMyUj+euLRwgmEdE//1/u" +
            "v5M0q3FZ3/BpMBhghoWpfY2lGa2R4cxtFPPljQKu5JJUOsTlwT8C0uN9/il/ecgfqlcHxNRvD5nbuC9sjO7hl55B/4Zv+IZv+IZv+IZv+IZv+IZv+AikmQb/" +
            "ZT0z4h9KeBP/s1kxzaxeNFXcIJkprXGfZdsgn/Xf9cr4f0D8l12ROFicOHHir04dPjXs3KkLc8+fu3jq0sWr1y9cuHrv4sWrFy9fvr77ypXrkocPH/5JD77Y" +
            "yx/9gb+3eL/wdP1ZzuHWz3LTkaHC1DT4LxXcgH9XiP1D5XzfMzK+b5KM55Mr5/tUyHi+DTK+b6OM41MrZnsXi1nezyRsr+sSjs86EdvPxeMr3dv4g8hjMv+6" +
            "juH/Qz07NK6eO+luvSC6rlkyo71JPrur2X1eV4vH/I5G5bzmJuX8B01ei4PqFMv/M/4LH8n3Phw8ePo3R4+eXHLy1JnyS5euqa9evYXr1+7g1q17uHP7Pm7f" +
            "vqe7det+1+07927evn3PNSEh4YsvYf66wM+Ea5JMXJal32fsrYHiEcC/1rVQegKfZ6JoEOBwgn/h4eH/W3eR31wPaUCNlyJIrZSQexf7Qy7wg4LvBznPDzJC" +
            "ri+kHF9IOL6Qsr3JbV51Eq5Xt4Tj/UjB85MIGZ84w/spqHT0+G0d3Xd+vWtQZQs3StMhnoke93nQeC2Fzm81dIHroAvaAF3wJqgC1qMzYG1Pk8/yrCafpb7N" +
            "AfGDXuvzuXDo0PHRx4+fvnju7EXtzRsJuHc7GQk3knH3egru33iM5PvpeJKchbTHz/H4cTru309uvH8/KToh4cvdo/hrw2t71v+4rc28OWFZEUzWV0FyFxDd" +
            "6Mqg7W8e2mFSHwHS4gd4hQ33dg9a66UIaPF2D4KnLBDuYj/I+N6Qcr0gZntBwvKC2M0bYpYXRCxyT2MviFnekLC9IeP6UKaQ8X0h43prZVyfbHehn59U6vNr" +
            "4+/7YsgaIf2rKgcFu9bBM6PZNVjXxYtGjygWKskcdMvno8djMXq8lqPHZzU0AeuhCd4MXegOYOJuaMJ2oCtgnabFa+n1WmW8iXHZXwr79x8xO3bs9NPLF28g" +
            "4VYi7t98jPuXn+DBxWd4cO4Z7p95hgfnM5B07TlSEp7jaXI2nqfnICkpVXv3btKCK1eufPA0ip86ItZf+Wv++vQoh7WF+GFhCYYvLIbjoSZI72nhdr5jkvH1" +
            "nxNKpvIfvD1Cpvp7hjYFeYfDWxFI3a2eCF/M9YSIpYSQ3Lyb6QkR0xNChifELE+IiPjdvCExGEDKIUbxgYznA3e+L9yF/vAQExMF3vGQBQ/tQKyPATlDqMJS" +
            "ElVno2zrcApCNzMSXawp6OJOR5cgDt2iuVBJF0ClWAK1xwqovddA47sBmoCt0AbvgC5sDxC+D5qgLWhRLiusc5/PNf6Oz439+/f/8cjh4wkXL15Dws1E3Lv2" +
            "GPcvpOPGoWRc3f2o4tKOh88v70xMu7Q9Mefq3kf1t4+n4cHldKQlZuL5sxwkPUrtTkh4GJaWlvbBvQk/ZbhvTxzmvDKjZOSSUgxfWIQf5hXCdF05BLd04Fzs" +
            "Pig6VfnbKQ2d/+14smSk5cYKE5cjHf8ZH49PDlf9Ff7/GeAbvinYbyL8vUOhlAVALiDCV0LIdgef4U7dzZ7n6gGBq1JPhhdETC/KACKWFySkZ+D4QMrzoVp/" +
            "Od8XCoEv3EXEAAHwkoUQI5R7ioIJvtzvVGkh9qy1lHV02Puj0ykEHfSJ6GRMRicrRm8CXhw6hXPQKZyHLulidCuWQ+W5GmqfDdD4b4EmcAe0IXuAsH3QBm1F" +
            "q3JpcbNs/gTj7/lcOHHixN8dOHRk9alT53Hj2l3cu/4Y9849xbX9SW2XdyYduLz/oRm+w88Is7Ky/urq/geiy7sS7988+Fh1/+JTPE58joyMl0hKSim4dy/x" +
            "y7cwQ0SuU9x/PXWKHfHUdfbYVNc4c8J0evy4FMfZI9Nc4t86JJa5/CnNdnmOZthCvQGGLSjE8MUlsN/bCMHZujrPB7V33NPqbjqdLC90O9nc4nq45YTdttpP" +
            "irE9FX4WIYERl8JDJsPXMxgeUl9I+V4Qsj3AZyrAocvAcZGD4ywH18UdPLoSfLoH+AxPqjcQupHegYjfCxJK/D568Yv84C72h4ckAEppIDxlQfBWhMBbHgwf" +
            "96C5CsUXuFdDsQnHpMZUVN1hrUSHbQDIWaIdTmHocIlAp2s02hkxaGFMRZPrdDS5zkSz22w0c+LRKiRGWAW11wZofLdAE7AD2uA90IXshdZ/C5oVSx6Wyxf+" +
            "t/H3fQ4cOXJk5MGDR6sukdb/RjLVsl87lNx+bW/iO1dlnj6Y8JsLO+8dv338Ce5fTcPjR8+RlZWLBw8ezf8p9ALZjrN+m+I6k5nEj41IYcedTeXMeprKn/Mq" +
            "jT+3+gkhb25BKmfu8xTu7CtJnNmBSc5TmQ9sZ/7uj2vL5eOXl1OhDzHAH+cXY/SSQrjtLYD3jXJ4pDTB5Xw92Oc7oLgHuOyqK52w4NXH3gXzZ97KINewoMhX" +
            "k8Ki4eMZDIXEBxK+EgI3BTiuMrCdpWA5SsBylIHtKAfHyR1curu+J2CQ60hY5EmNC8Qk9OH5QC7Qi99D4g8PaYBe+PIgeLsT4YfA1z0UgV6T4OMRdsTLa+Yv" +
            "jSv10SifIPhl9Tj21VYzKTosvdBu7UuZoIMWgnancLQ4RqDBfjKaaNGos49Ghd1kbZX9FF2TSxxaXOeimTMPHZLl6PFcD43PZmj9tkMbsAsI3A2V1zo0yRfO" +
            "+9xpUnJg7IEDRwNOnDhDtf4PbqThwflnmqv7EncZX2uMM7uuWp3fdTs94UwqHt5Nw7P0LDx8kJR8927SaONr++BnXzLD9ZIx7Yf77OlByby4y6n8OciUL0KG" +
            "bCGyZIvwUroEOdIlyCWULdVTsRQF7suRKZyHJ/y5N/2m3d77w5Jy/LCwGD8sKIbpinzw9ufqvK+X6kTX62C7twz2e+vAOt0JxukOsM7WpohuVn/UUepe8oDh" +
            "k0KinkZFTIWfZzDcpT6Q8EirLwOHLqHuVcagCcGkieFGk4LlIAPbifQCcsoEfIYHhEz9uEDM8YKUS27x6gOF0A/uEn8oifjlgfBWBMPHIxh+ylD4eYbBTxkG" +
            "f2U4gv0i4ecZulkq/QyL6Mim9JrxbuLaMVxdh6kcrWYeaDP3QpuVH9ptAtFkG4wGq4motZyEUvPw3FKr8FOVtpGbKmyit5faRN8st42pbHCORQtrHjpEy6D2" +
            "WAe11yZofLZC67sdOt9taJEtrW2Rx3/ctrV34PDhw/96+PCxI2fPXsSdW4l4nJCFWyeSCy4fuDeoc3pObb8x6+bxR0i4loTU1AwkJqa03737kNX3mjVxB//j" +
            "+NZr5rdPP3N6cOF5yMNr2WEpd14xbp1JN79yMPk3fa/9WGS5Rv9LCmdm6GNB3D0idiL8bPEC5PEXoZCzGEXMhSikL0S+8wLkOS9ArtN8vHRdiFy3xcjjLUah" +
            "dBkq3ZfjaNgx/HZhGYYtLIL9xleQHcvT+dwq1wmuN8BiWwnGriqH5dYG2G6rhSixHQE13Y9jdLrfGtfnQ4iOjv75xNDI4zFR0xHgGwKlzAdivgf4blLqFq0M" +
            "Bz5c7Xmg2/HhaisE004EN5oEbEcpOM4ycOkKalwgZLpTg2MJ1wsynhfkAh8qY6SU+uvF7x4EX48Q+HqGwt8rHAHeExHgPUn/6DMRgd4T4aMInkijfeJpHDUj" +
            "aH9XPdL1ZPNoAdrHSdE2XoE2U0+0m3ujxdIP9RbBqJkQpimbEHK/wnJSvyNMql2m8crtpqbVOc7UtrLmo0u6Aj3u66BRboTGawvgvR1dijVoVSyIRfwnVrYP" +
            "9u07/l9Hj568fe7sRdxLeIT0xDzcOfn4svF178KJ7RdCTu66rLl67i6SElPw5EkGEhIS3Xvf37/20vBLh5LO3jn7FE/vFiL/aT0KnjXixeMqPL1fiKSbL28k" +
            "nM10eLvUoSGZGTviCSfuUIZkHjIVi/FSuBAF7IUocpmHIvt4FNnORaHNbORbzkbuhFhkmsXimdlMPJkQi1SzWKRYxOKJ7VwUO8fjhmQLrOa/hOvOHHidy4PX" +
            "7Wqd4HojLLeXYNiCEgxbXIlxyyvAPFmLgEot3HNVj5zPdA+pUWIymX8dFjQxdmr0dIQETYSXux+kAg9w3SRwcxbAlcaFiy0bTjZsOFlz4GzNg6uNAAyaCG6O" +
            "YrCdJOC6yMBjKCBwc4eITQzgCZnAGwqhD9yl/vCSB5A4H77KEKrV9/eaiECfCAT7RlAtf5BvBIJ8JyHYL4K8V+3vEf5pY7fSEa7/UjOcWdI+WojWsSK0jJOi" +
            "1cQdrWaeaDDzQb1ZMErNgh5U2QS+M16sc5xpWmkX87SdPget3IXolqxEj2It1B4boFVuhsZjM1qlS281Smf8o/FnPxZ79x79f0eOHE8/e+4SHtxLxtNHObh7" +
            "/vEJ4+vehRN7zymO775Yf/bYNWqy7NmzLNy//4jamHF2R8K468cfv8hOrsLLJ1XITa/Gy9TytOcPi5Mz7herXmXUID+jFml3X7U/vJjBMy57MEimxzil8OIe" +
            "5sgWI1M8H/nsBShyIqKfhUKrWBSZzUSRyXQUmc5AoeUs5NrPRZbtXGSYxyJ95BSkjpiCpFExuD8qBo9GR+GwbBP8dj+F95V8uN+uheBGI6x2lGLYwhL8cUEF" +
            "Ri4sg9OuKsgTW+Ce0QnW+Y5a+qnu485HO6eY72gaTK/5s/CASNaUyVPbJkdMgZ93IHU0u4AtBcuFD7o9B+Sulo5WbnC0ZMHRkkPdvZJuzYernT4cYjuJwXGR" +
            "gucqh4D0AGwlpL0GMLT+XvJAfbyvDEOAdzgl+BC/CIQGRCI0IAqh/pMR4h9JGSA0YDL8PcMSwsM/4XjKxvGi39aMcOtoGcND/Vg+GokJxsvQbOqBBhM/lI3z" +
            "7ywzCYg0/pwxKuxjFtQ5TFe3us5Ft2ApeogJZGugUayHzn0TGSPkt3JW/avx5z4WBw4c/98jR44/P3fuEh7eT8HTlBd4cCXtiPF178LpgxeFR3afrTx+6BzO" +
            "n79C9QDJycnB+1ed+eO1Y8mpL1Oqkf24HJkp5Xh6v6j02b3i/03bXvGLWweeZz1LKEdWcinyn9fi8Z3cjnuXMq0Hm1IkGak05lRhMndm/gv5IrwQLEARfS6K" +
            "7WehyGomSkymotBuNnKka5A1eR8y5p9GxvKLeLruCp6svYrHy84jcfZR3Ju8Cw/d1+CB83zsCNiGmG334HWtGPI7jeBfJ+IvwbBFpW/Ev7MK4htNkN5tAe1A" +
            "Iyy3tIF1ERDcBHjX1Pns8+qVdmd170xWBEgC/iViYsyt2OmzEBIYDk+FL8Q8BTgMEVwduJT4yQ26aRZucDR3o27XamwAFukB6DLwe3sADjGAF+RCX0P4E0DF" +
            "/b5KQ9jjM0kv/sBIhAdFITwommJYYBQlftIjBPtGwk8eFvDR44H6cVx69ShmV8MYDmrHcFA3lo/6cSLUj5OhabwfSsf65lRb+3/w4NUqhynycpuo6janWehi" +
            "L4CavxQ9whXoEa8GpOvRLV5Vr5OsH9oBRu9B/IqsX+8/dPbZqTPXcPdeGlIe5+LOzcxB32Jp7977zN3bT5bt338ap85ew+O0F0h+muV+evudHc/ulyIzuYwK" +
            "dTIeluB5cml6+QsdlXW4sj8lLfV6IZ7cLcTzR6XISa9C0vUXDy5sv/AL4+8YCM/ZMabJvNiCTNkC5PDmo9hpNoptZqB4QgyKrGcix3cTnq26iNQjiXh0IxOJ" +
            "j/KRmFyApEcFePSoAA8S83DzQSauXk3G6UO3sHrdVYQcz4DsViWkd5qplt96RymGL3rT8jvuqNSL/0ELXE82YtTievwwpw4mqxphv6cDvCvEBIDD5oalxvXt" +
            "RUxMjOmMaXGa6Mip8PcmWR8v8NlSMJ35cLZjw8GKCXtzBuwnMECb4AYHYgBLLug2fDDshWA6iMByElMGoEIgloc+BOLrDeAh9oOnlMT+egMEeIUjyCcCof4R" +
            "b4m/rwmCSU/gGwEfj9BsYlDjOg8KtaNcaOWjXdW149ioHMtG5TgOasYJUD1OglYTPxSO8bkDTvAHf9x62lSXCquo/DaHmWhnzoGKswAq7mKo+EuhE6+BSrSq" +
            "Xadc/0kDR11exF93P2X/Ac9dh+XcmeJ8+cyOnBuXDiLlwUVkPL6B9IenTnc9oX2vy2b/4b3MdPx9yrXVQacObqq4cGInbl89jIzUa3hw5czOu+fSEzMfVeLJ" +
            "vUKK6Q+KkPu0CplppdMe3ngWevV4Uk3qnTz9+/cLkfOkCk/v5Xek3s77vXF9jXHTeeIvH7GmpmRK5yOXNw8ljnEotpmOYrNoFDDn49niU0g+/wRJD3OR9DAP" +
            "j+7m4NGdF0i+85Lio9svcP9GBm5eTcWRSymYfSEV3tfyIL9RBfHtZpCY3243mQcopsQ/amGpXvw3myC93wL2pSaMX1OPH+bWYVh8HYbNqaUex61sgdmaxnaH" +
            "xXUhxnUm8Of5/33kxCnbZsXOwaSwyfDxCICE7/669Xe0dgPNgkHdod7O1GAAc2IADlx6DUAjBjCMAZgKCKkewBNSMgAm8T8xgMww+FWGUOFPsO8kKuQJD3xb" +
            "/G8MoB8b+HmG6jwVgztevx/IGKB0rGt9rSkLZSZuKB/PQsV4LqrHi9Fs4o3iMV57jD8zEKppUS7lFpMKWu2no90lFt3MOehmzUM3ZyG0/GXECO1dkpX/a/y5" +
            "waLquhNX9YS5WJPFvKPNZjzszuA+rn3s01bzOBANT0PR+CwMrc+8KjWZrjd7nrslvI/aTNebHU+FGZWJnl3VKQGoSPRHwQ133Nq3VHfvYobuWWLZawMQZiQV" +
            "I/dZDdIfFiHxRhbS7ubj6b0i6r3nSWV4llisSk3ICzWuc188t535zymMaQefi+fhJT8eJc5E/NNQYjYZ+W7z8XTTVSTey0HSg1xK9L2kxJ/wEsnEDAkvce9m" +
            "Bi5cTcPss2nwupAL2fUaiG81Q3ynFdyLtTBbU4A/xJdg5PxSOGytoFp+yd0WCG42w2pbA4bNrcPw+DoMn6fnsPmN+GFOrWbkjMollpLSAc/YjI2N/fcZ02Nb" +
            "pk2dSQ1+Sfgj4sjh5iKAC2n9LRmwm0CHrSkxABP2lAFYlAGcrXig2+oHwtQYgC419ACGQXAfAyhl/vB2D3xtADLYDQmIRFi/HkAfApHxAckG+XuGw0sedMaT" +
            "7jn0rbilv7H8eflo+uwSE7qqxYKL+gkctEzgo8NMitIx0mflZh4uxp8ZCJW0cEmZxcSqVtsp6HCahi56LLoYs9DNnAstZyG6OAtbdML4j9okn3/EwafhlrMW" +
            "OWzgJQfI5gJZXCCDBTxzgy6dSRHP2UA2793M6sNnXOApi2LLbWdk7xqDyxvn4e6lHKQ/LHnLAG9TL/w3PUQxMpKK8PB61gHjevdFGiPWLok7Hc+F8ShkzEax" +
            "7VSUTJiMAlY8nm66hiQi/ruklc/Wiz/hJR7dy0Xyg1d4lPgKKZefIfniUyQkZGHlxSfwPf8Skht1EN1q1vN2M4TXGkDfXw6b9aVw3l0J0bVGiO+2QJjQAttD" +
            "zfhhQT1+iK/H8PkNGL6gEcMXNmNcXKXabGbpMv7kogFP6mMyI/46atKU6fFz5mPK5KkI9AuFu9QLfJYEDEcunKyZsLdwha2pC2xM6LA1YcDejEkZwNGCGICr" +
            "N4C9kAqByCCYy5CDT2WBPPRpUIE33MW+1DIKL4U+/envFYZAn4kI8Y9AWOBkSvgTg6dQLT/5mwyEA30mUWMFf88wMnhu9pIHDimr9RaKxzpPKzZjHC4xYTyu" +
            "MGXdqjDhbKkeL3Y2vu5dKLMKnlFtEa5qtolEB20KOp2modN5OrrocdAw5qLTbW5Vq2TxkMcAmRudFDn77XU9iUwgjQMk84Ak/uCZyAce8qF7YOB9PnT3+NAl" +
            "8KG7wwcSBGg5x8LLTea4vHbhIAzwNokBnt4r1CVeydppXPdeJFkG/EsKY8rDJ8LZyGfPQbH9NBRbRKHIcSYylpxC4n3Suue8ET9p7e/mIG3HHTybfgjPfDch" +
            "TbAUSeyFuOm+ElP2P4TiesUb8ffl9UYILjdAdKMJ4jstENxrg/xIJbiz8jA2tgIj4xtgMrsGFtNLNNbTikttp5f6KZXJ/2Bc514EBET/S0zU9GdzZ8dj8qRo" +
            "+HkHQSZS6sMfew7V+tuaEfG7wHq8C2xNXCkD0CYQA5B0KOkB9GEQi6RCnaXgusqppRJCFjGAJ7VoTiHypWZ/9Vkg/eSXf28v4E8yQJMRahj8hhjSoeR9P89Q" +
            "yjBKaYDOQ+w30bj+Q0bDaLfRNRNYQ1p+2kYP/VX5hOArLRaT0GIdjg67CHTSotDpMAVdTtPQ4xKLTrfZGTrJ0JdJZ690KSs96gRtCgdI4QGPBsEkHpDIAx7y" +
            "gAc84D4Purt9eIcH3W09cZuP9vMsvNpqjRsrQ3D/fDLSE8v7Cf1dJCFQ6t2C7pQbrxjGdScgWZ+nLpPdkzjTkM2fgxKXWJTYRKHEIhLZk7Yh6c4LJBHB3zaE" +
            "PfdzkXLhCTKm7EWO81zkmE9H1tgopI6chPt/DMKVkWGI2nUfsptV/cVP9QQtlPDJmIB7rx3+xwpxLOgQMiSbcU25H9G+Ny6Oiq2mO0bmmzJDsj54pGBMTPyv" +
            "Zk6fVTUrzhD/K/XxP5suhLMdi2r9KfGP09NmPP3tcYCVfhzgaieAGzUQ1o8D+Ew5hCQMIpmg3jBIQsIgfS9AUqHEBAHeYQj0nUgZIchPPwdAegZK/MpQyize" +
            "iiBq+YRC5LPNuP5fHKVW/qPKTf0PVpsGdjeZh6LNKgQd1mHosJ2ETrtIdNOi0eUwBd2s2J06yeoBY8z34fl8Rl3NKVfokrn61t9Y7B8S/j2D6BP6CP+mntob" +
            "+seuixyU7nHCo6U2uH3gMFLuVZLUZz+xD8TMpHI8upXTkpecN2Ar+tw27J8f06OfpPJikc+ehVJaDErMJyGfF4/UAwlIfJD3RvyJr/Bk9228lC3HK7MovBo/" +
            "GXmmU5BlMgWPx03GvZGhuDg2HNG77sHjSnl/8fchP6EV0qv12Db5FHLMpqOeswgtwmV44RD3QPe9cNDJCBL/z501rzl25iyEhUyCt4cflf5kuwjgbOsGO3MX" +
            "WJs4w2qcM6zGOr82gL2ZfhxAwiAXMiFmxweDGMDREAa5EhMoDGGQvheQk15AQgbDBhMYlkH4G2aD9QyjJshIpohMmJFZY3K9h9ifLKc4Z1z/L4YqU7lDsYnH" +
            "xDJT7/uNJgFoMvFH8wR/tFsEoMMyCB3WoWi3CYPKLoL0CDo1e6YLaQ2Ny/kQMue61dedZkD36B0GIKI3Er7OSPggJOK/ZRD/DR6013jQXuVBd5UHzRUeGo4w" +
            "8WKNKa6vm4t7V14i/eHbA+GB+OxBKbIeVSLx2outSceTBjT3I6fIf09kRLdn8WajmDETpTaRKLaZjOypu5B0r8+A90EuHp95jByv1SgaHY5808l4ZT4F+WZT" +
            "kG02BSmmUUgYG44LppMwdcNNeJ8rhOR6Qz/hEwpuNYPzoBMLd6TjmesivBw/FYWuC9EgW4tCl1ltz8eFDfqYykWLFv3HovmL22Onz0Zo0CR4uvtBxJXDzZkP" +
            "Jxsm7Ca4wGqcEyzHOMFyrDOsx5NxQG8YROYDescBfLiS9UHEBM5kPkAKPkMOAUtB9QL6GWEfuFMm8Nf3BFQ4RIwQAl8PEuqEUs9JqpS0+l6yQGryjJiGLKKT" +
            "8LyTjOv/2VFkLnIsM5OsLjKRvWo080bzeB80jFWiZbwn2ky90G7mi3ZzP3RYBKLDMhgqqzBigPR684gBW8gPIetdBhiote8VfgJXL/z7fP17t9nATTZADNAr" +
            "/is8aC/zoL3Eg+4yH12nOSjf6YjUVRzc2LMfSbdLkP6QhEID9wQk9s9Nq8fjO/n3Uu8Vv3NZcSorxuKBW3RXHnc2ypymocQ8HAXcOUjbewdJ9/LeDHgTcpA1" +
            "Yx+KTSahyCwSBeZRKDCbjFz7mUgI24wTs/fiUOwu7J24HrHxB+F/OBPyizVUlsdY/OxbLZh8vwk3L79ETtA25IyLQaFDPGqlq1HNXoRMs4hB79OYEjmTs3DB" +
            "ItWMabGvJ8BIBojpxIejNRM2Zs6wHOcIizGOlAn0YZA+Hfo6G0TCIEMvQNKhbk7kTp3EBIaxANsDYq4HpDxPyIQ+1HhASYVD/lDKAykjEMFToictvjyQMggJ" +
            "mYjwyToispRCzFXmGdf/s0H3g/Xfl09g+VaYC/JaLRSoGS9D7WgpmkbJ0DpajtaxCrSNd0e7iSdaTZRoMfFEu5k32i380ekwSY6PXLTUzwADCb+3tTeEOLgr" +
            "BJJlaE/wROouH9xe7YHkNUJUH3ADLrP14r/Eg/YiD9oLPGjO69l2lI2yrbZIWibGje07cP/KS6TdL6UmxIjoe1OfevHXIuVW3uXki7ljjevcF0+cJ69KYsbo" +
            "ClhxKHOIRplpCF4pl+DRrWy98MkYIDEfGRsuodhhKkpMw1FsEYlis0nIc47DrflHcWTXNezecgEbVx3F/BmrERe9AhPXXoXXkXxILtZBeJOEPG163mpB8O16" +
            "nLxfhmcpJciedRT5Y6JRaDsH1YKVqOctQ7btlOmDuTMPQURo9Iz58xZpXhtA7gMRRwY3Jz6VASIDYMuxjrAY7QCL0Y6vw6C3ewG2oRfgwZXMCTiK4OZMJsV6" +
            "l0UoIGJ5QGyYF3i9Nkjsa1gd+oYeUv1yaZI2VYjIEmofag8CCaFEbPd64/p/NhSbutnUmrPqGidwUTmWg/qRPDSP4KN1hBCtI0VoHS1By2gJmsaIUTtGgOrR" +
            "fLSOF6PRwnNn2iDuAPkuvDZAEpcSv+4hD7oBwhxK/LdIuCMCUpQouBCC1TOiESyfCi9+FIJ4oVjpJ0fOejfgAhu6S3y98M/xoDnLg/YsD+rTPHQc5aBkvQ0S" +
            "5tBxbmE07p66j7T7JdSYgBiAiD/tboE25VbumrSbWW9tShkIT50iLj5xm4YixgyU2kWg1DwEuSFrkfTwlT7PT0xwNxcvY3aifFQASi0iKJZYRODR7EM4d/wh" +
            "ju2/jd2bz2NB3FrERS3BrMglmDtxFRZNOYjJa1LgfzAfnsdLEHymFIsTqnHhbjGePihA6tNKvIg/hZIxk1FkG4cq3jLU8Zchx37G1jTT4EGty4qcFBOwYN4i" +
            "9YypfQ0gf20AG1NnWIx1gPloQkd9GNS3FzCMBfSTYmSVKJkTEMLNUQS2M5kXIDPDcmofARkPkJ1kVE9ARC0k4wJCfWhESIxBBsy9wiehk5hDbhbuCb6bvMy4" +
            "/p8F5Wau/11oQj/cbMFB9SgGGocz0TKMhZZhHLSMIEbgoXmkAPUjuagYyUTJCGfUjmaiZDzrUKvtEO/fZISsOW71dScZ0D7gDhjfvxnYcqG7xQeSFai4HoJZ" +
            "E2PBdJ4NHj0WPJepYNKiwLCZiCVKKUq2ukHXK/4zPGhO86A5paf2FB9Ne1nIXGKNaxHDcGPXQTy+R60H0sf9D0vIRFjXi5TyQW3ISHOKePycNQ0lrlNRajsJ" +
            "JdbheBm9lTIANcl1Lxcp154jL2wDKscEoNxiEspNw/BSshC3dt3ChTOPcfbQPWxaeRCzopYiduJizIlYhY2zduGGfCnum07GdYc5OE9fjBT3daBmqR+QWeoC" +
            "PCYGWHQOJeOjqWUWVZzFqOUvxSv76RfzRkcMaiA8Z+Yc00ULFneRNUBhhkkwoWEMQIVAxABjHDBhFA3moxyoMIj0Ar1jATIx9npphBUXLjZcw4BYCDcnMh7o" +
            "nRyTge+mnyATcvRGkPD0SyWIGfStvP6R9BISnickXCVlGpJNImuLuK6yVOP6fxaUjndlFpu6dFeOZ6DhB1c0f++Klj8y0PyDG5p+YKF+GBM1w5moGEZH5XBH" +
            "5I90QM4Ip5WVtsxPEj8BMUDtcQa097hAX9EbhK+9xYOWZHSuc4HbAmiTvXB5azQ4zAWQcudCwo6DiDENAufJcLOdCAnNDxemE6GzoDvLp0SvPsmD+gQP6uM8" +
            "aI7z0H6AjcK1jngwYzxu7j6Ex/fK8PTBGwOkPyjsyHxY8sGlDwSpThNzsllTUeYSgzKbcJTYTUL2rD149CBPv7zhfh5SLzxBQcBKVI0jBpiICpMQZASuw41D" +
            "D3DlTCouH0/Csd3XsHzuVsyPXI1Niw/h1J4buB+1E8/GRyJz3GS8GBGBbMFyPL2ciScP9QZITa1A5tbbKHKeg2KLaahiL0INbwlybac+zhgd+oNxXQfC4nXr" +
            "/n3BvIVtsTNmIyx4ErUEWsyVUytAnWzdYGum7wEmjLDHhJE0Kgx6MxYgs8P6iTEyL+BgqQ+FSE/gav+mJ+g1AZeYgKnvDYiohWwlNUAm4wMxMQXHg/qbkIwb" +
            "9MLXh1CkF+HQpV8mC5Rv5iIqN3dFxRg6Gv/ghObfO6H5jy5o/qMr6v7ojPI/OqBmmCNqR7igaITTw7yRzmGfawfYawMkcPWZHNLa94qeDGgJr5OMjt4A7Xd8" +
            "sGPhdPDcFkDGi3/LADxaGOjmgdgRIoTmGBO603y9+I/zoD7Gg/ooD5qjPHTsZ6N8vQtS4sxwdds+PEooedsAD4s6nyS9GtT9aVMdJmZnM2NQ5hyDMmtigIl4" +
            "Ebcbjx7oewBigMdXn6MgdB2qx/qhwjIclSbByPRfjRsH7+HK2VRcPZlM8dzBezi0+SLOHbmPq8cT8ThqN3LMpyDPbApejYpEtnQ10m7l4snDImqdUmpaBbI2" +
            "30IRWXBnqTdAFWcRsm2iUzPMBmeA+Jj4X8XNnF03K3Y2JoZG6tcB8dzBor9Jg1qO0/cAxAC9JqB6AWICqhfQh0I0khbtNYEtF672fDBoAr0JXg+M9SlSKixi" +
            "6leNEkOQR6HhkfxNjEKuIdeSBXYsZ4nOzUm6wbj+nwU55k7SCnNXlI92Rv33Dmj+HQ0t3zui8Q+OqPyDPcp+sEXpMPuHpSNcJlWZCUcZf/5TQBngKAPa2yTE" +
            "6SN8InpDKrM3o4PrArTf8MLOBdPANRhAzIqDkDEVAqcIcO1DQTf3x65QATRHmdCe4L8WvvoID+rDenbt46J6kysy5lng+rZ9+oyQwQBkdWhGYnFnVlLpoAyQ" +
            "5jAxMdM1CmXOU1BmE4ZSqxDkRG3Go4cFSE7IQfLdXCQ/LEDuzN2oHeODSsswVE0IQSErFne3XMWlC09eG+DaqRQ9zz9BwvFHeCFehvwJUXg1IRp54yYjO2AL" +
            "0lLKKPETPk6vwotl51FqFoUSm+moZi9GNXshsm0mX3psFvbOpc99ERsR+2/TY2KLZsfNRUR4FHw9AyETeIDDEMLFngU7czqVBZowyh5mI+xgNsIe5qP0vYDe" +
            "BL2h0JvxgD4c4sDZhkvtHGPYC8B00C+VYDtLKCNQPQJlBjl4ROS9jwzynGy9lFIkm2zIZ5gOQo2rveide8E/CQXjaJJKMzrKRzug/ns7NP2vLZp/Z4/639uh" +
            "9HsrFP9g0102ysnT+HOfA5QBDjOgITH+O4RPMjoaQ0ZHe0uMu9smQsiZDzFnDsSsGRDSp0DgNAmuVqHwdFbi5iwW1EdYVGtPif4QD+qDPPQQHuChZz8PDVuY" +
            "yFtsgxvb9lIGeEYteSjC88RSPH9EDDC4HuCJY+ilZy4RKHOOQpldOMrM/ZEXvBKPEvUGSCFLIFJK8HLJMdSa+aPaIhhVlqGoMQlExqRNuH48CZcvpuPK2TRc" +
            "JbyUjlvnn+BJ/BEUklTphMnIJ5NmFjHImnkYacmlrw2Q+rQKL+afQNnoMJTazUQ1bwmqGfHItIzYkT528oBrf4wRHBz8jzGR0+/OnTMPURExCPAJhkLsBS5T" +
            "ArojBw5WrrA2cYL5aBplANPhdm+FQn2zQnoTGMYEVHqUTe0aIzPFdENvQOYJ9D2CvlcgM8dksEzmDvTmIM/F1PiBkFzPdBCT3kTjZi9wM67/Z0HxeDtxtYkT" +
            "KkfZoeH3Vmj6Xys0/84atb+zQuH35sj9o0VXwXDbQS2aGyqyZrvV1x5iQHOdC907hK/pTWWe5QIXuWg+JcPmqZEQsmbpW3/nyeDYh0Pi4IddoTzUbWdAQ1r8" +
            "Q2+LvmcfDz17eVDv5aF1OxvFyx1wZ3Ewbh+/g9R7xdRAOCOplOwP6BpsD5DuGDr/sWOYtpQYgBaO8gm+KJDPxePLz5ByL09vgMQiZOy9jUrWVNSP90W1ZQhl" +
            "hAr7SXgesQn3t15DwsH7SDj4AA933cKzGftQSItB0YRIygSF4ybhlUMsMrbfQVpiiX4QnFiMtKRi5Ew/iNJx4ShziKPi/0qXOGSYhUyG9MSgjkuk0Wh/ERUx" +
            "JXDunPmIiZ6OYP8wuMu8wWfLwHTmGVKhZBxAg9lIvQH0vYA+Lao3AVkn9LYJqDkCC31I1NsbuJA0qaFHIGbQG0JILaHofXRzJJNphvftBfqxhJ0AdBteHtfp" +
            "I+4XPBhUjrER1Y61R/UIG9R9b4n631ui8XtLVP3eHLm/N0X2H8y0eT9YDnpyZSigDHCQAc1VLnTvEr4hlUkyOtqTPOAcB/l73DHNJwocp2jwHSfCxTIUs6Qy" +
            "lG6gA4c50Bzi9xN+zx4eenbr2b2dh5LlLrg/zQSXN21G8u0CPL1fjOePypCVUtaU+3hwJyo8cgoYk0IL7ix2noxyh4koswxAMTMKGRsvIDmxgDJA8t1XeHw3" +
            "F6/m7kOdRSDqSE9gMEG1SQBK3GYgz2cFcnxWooA3F+UmoSidMBHFlpEoNp1EzRm8iNmHJ3fz8eRBEZ4+KERqajnSzz5BvsdKlE6IQAV9NirZC1BoF4NUkyBX" +
            "43q+DxERsf82LXpm1YxpcdRAmJoN5imocYCLLQv25mQ2mIwD7CkD9PYCb5tAHw6R9ChZMdo7UdabIdJvoST7iMkmGh5lBrqd3hBE5GS8QB5JyKSn/hrqOjKo" +
            "tuLMJGY1rvtnQdUPltyqEVaaqhHWqB5miarhVqgeboWyHyzw4nsTZP7BrK1wmPWQ/lMHi6xZbvW1BxjQXOa+V/i9qUySzcEZHmqPyrBsUhiYdhHg0ULhYBaE" +
            "pR4CtO2iQ0vEP5Dwd/Gg2qln11YuShY74V68EDf2n8XjhCLKAJnJpXjxpKwkO7tyUCcqJNCC/zXVNqghzyEc5YS2QSizCkBO9CYq9k9JyMPjhFykPCxA2rVM" +
            "FEasR4OpD+pM/VBDTGAZiuoJQag2DUSVSRAqzEJRbhGOUotJKDUJQ+nYEOQFb8LT6y/xJInk/4kBiqjwJ2vtJZRaRKLUdgqqWPNQzpiNTPPwmgyTUEvjer4P" +
            "5MDbyPAp86lxwMRo+HrpV4RymWK40siKUH0YZDHmTRj0bhMYskOG3sCO9AZkgEyyRJQR3jaDvmfQp0/Jc4rkdSsudQ2hgwWrxtGaN6hB/Ueh7gezHypGWSQ2" +
            "jbFF+WgrlI61Rek4WxSOskLxMHNk/dH8TO0wxjuXA3wKiAFq9jGgvsCF1jBjO6Dwe1OZx3jAaR6qjrhjUVgoGNah4NgGgGbih4UKHpq2u0J7kK8XvbHwd/Cg" +
            "2s5Dz3Ye2jayUTjfHndWzETC2VSk3tNPhpGtki+fluUXZFV8cBKMIJkZ8Q+pNkHXntsFo9whFGW0UJSb+6CYMwVP9ycg+VEx1foTkufp59JQMH07amhhqB/v" +
            "g1rSC1iGUOMCMkAmWaJyizBUjA9CqXUkcqN3If1cOp480meqCNMelyP9aibyfVejzCQM5c4zUMWeh3KHaXhmGrI9yzJ6yKtyp0yJHTZ9SmwnOREiyC8UHjJv" +
            "CMmMMAmDbEg6tDcb9KYXeJcJrKiVo6Q36DWCYSMNZQR9toisJNWbgUyi6U1BZpT1G+7ZlFmoayzYsJvgtpn2W9qXO+QYUumfV4w0cS0fZZldY0JDvhkNhRNo" +
            "qBpvi4IRFkkFI62+2PGHlAH2MqA+y4WWCL6v6I1y+FRG5wgPOMlD1UEFFgUHwtUiEGwrH9iP9cRCORdN21yh3ccfUPiqbTyotvLQs5WHxtUsvJhJQ0I0E9d3" +
            "HEHKnUI8fVCMrOQy5KZXDNoAJB2caOXHeWoTiCL7YJTTQlBmF4hySx+8ClqGtOuZSEksxOO7eUglvUFSMVLv5uHl+vOoEM9C/Xhv1I/2RO1YH9SM9UX1aB9U" +
            "j/FFiXg+stddwpN7+XiSXEqFPVSq9lEp0h4UImfWAZRYTkSpbRSqmHNQ6kpOm4jA4/E+CuM6DgZSafjfRYRP3TU7Lh7hIRHw9vCHVOAOLkNInQhBs+jtBRze" +
            "6gV6xwR9jWBBFs6N0a8e7e0R9KER2VhDwiMm7IgZqN5BP16wn8AyPLrpXzMMpm1NGC3WExgf3LP+ycB33/3s1fAJI0tH2UzKH2edmz/e5nHJWGvf/OEWfzC+" +
            "9nOCMsBuBtSnudCS2dq+gu8VfW8qk2R0DvKAYzxU7pVigb8vXMx8wDJXwnaUAgukLDRtdYVuN/+N6HuFv4UH1WYeVJt4UG/ioWYZC+nRDrgTaIHL67bpxwAG" +
            "A+Q9qywYrAEIro+J+dvH1v4JWTb+KLUPQhkxgpUfymwD8HLmDioEepxYiNS7r5B67xVSHxTgcXIJnh9LRN6io8iP3Y2CmG3Ij9mOvNi9yF1yAs+PJSPtcYUh" +
            "7OkVfwn1d/bKsyhxmIISi4lU619JDECLwRPTgCuZZr6DSn8OBHL8efTkaU+nRs+gDsXykHpB0DsYtmW+nhMwH61PifY1QV8jWBAjGBbPkaUTvUbo7RVem4Ei" +
            "gzLFWzS8Roxia+I6d8SIjzwR4mNRMcp0WMlIk0HNhH4qsuLc6mt2MaA+yYWmb0tvlLt/nco8wAMO8VC9U4TFfko4jvUAw0QOq2FSLFWw0bWDAc0OPtXSU6Lv" +
            "I3zVRh5UG/SsWsTE04m2uDI/HrdOPELq3UIqBKJ6gIyKwqEYgCwDT7X2d0238ke+jT/KKBMEotzCmzLEy7idSLuRjcePiikDpN3Lp5j6qASPH5cjNbEYTxLy" +
            "KKYlFiP1SRXSyKkVlPAN4k8up1r+F8tOoYQ+DWVmISinxaCSMQvFjlPxwjxY9dTUT2Jct6HC3zuUFzkxuplsjtH3Ah7gMkSgO5CTIRjU0ghLsjZoJK2fAfqa" +
            "YMIoh7dCo9fh0Wsz9DVEf9qbusF6vPNha+uf7j2SPwsy49zqq3cy0HOcC42x8PuInhrUGga2mn3kPQEOR8tgNVwGh9ESsCeIcCqCA90uDnpIi28k+m7C9Tx0" +
            "r+Ohay0PVfPd8DTUBlc3HEDibf3gkkyEUT1ARmVhQVbjoA1AcGKE9K9SrQNW5lj5o9jGF+X2/iizC0CFpRdKbfzxatIapJ9PxeOUMqTdL9CbgDwSkrQmmd19" +
            "WExleUias1f4T8lrKSTmz0bu9N0ocZyMMrNglNlHodI1FiXOU1FqNQmPx/lsSzMN/uRzmUxNTf8yKCA8ZvKkKQjyJ2MB/eI4Ftkgb88G7fWA2AFmI+1hOkBP" +
            "8JYRRr4xQl8z9IZIA5H0EFZjXZJsx9h+/B7gj0Gzrcc/qywFPjpHyXowPJbpOMovFvv3gjLADgZ6jnL1ufuBhD9ANgf7+KjYKMKBiSIskIpwdCIXdes4UJOW" +
            "n4h/49ui717LQ/caPbtW8lA7n4X0UHtc23AASX2WQhgMUFRRMDQDEBRIZ/zjU3OfY68sfVFi44NyO2ICf2o8UGblg0L5LGRtuqhv/ZNLkUZET8T/muRvIvoi" +
            "PCX5fnJoV1IpsrddR6FyMcpsQlFqTsQ/GRX06ZT4y2wi8Hy875HEMZ4fdSDBQPDx8fmb4KCJOyLDo+HrEwSZmJz2LAHTiYRCbrC3oOtNMFZvAiJ2YwO8MYId" +
            "zAxLKIgRKBrM0N8U+jkFqzHOtRaj7b/MpNe70GjD+Z9ua/5+nYOkQcfyUOvEASqde1CpThHkY3zt50RmrFt99TYGeg5zoRmE8HsMg9qeHTyod/DQsYWPunUk" +
            "q8OFhojf0Or3E/5qHrpX8dC9kgfVSh4a5rPxPIyG68QAd970ACQLpDfA4EOgvsi0Dxj+zNw7Kd/CF8U2Piiz9UW5rT/KrXxQMcETpfSJyItYg6wN5/DsYjo1" +
            "mUXCnbSkUqQ9KsUTstQhuQzPLqQje9Ml5E3ejBJGDMrM/FFmFYIK2mRUukxFiWM0SqwnItPU73bSWO//Mq7Hp8LT0/NXAT6hR4J9J8LbIwBSoT4tSp0UYUsO" +
            "yeo1AQl33m+Ctw1Be72wTt87vDGH5WgnTBjpWGYx0knxxXL+AyHNlPOLBkv+Qq2tSAO6AhAHAP6RwMRp0PmEl+ncgwa9xW6oyJrBrq/ewkDPAS7UgxB+32wO" +
            "ie+J6HVbedAYt/oDCL97BQ9dy3noXs5D83wucic64Nb63Ui6ow81yHqg7JRy5D4rf1iUVTOkgwP6It/Kc1S2qefpAnNvFFp5o5T0BpQR/FBh4UmZocQ1HEXi" +
            "mSjwXoD80JV4NWUTxfzQ1Sj0XIBiURyK6ZNRahWAMosAlNuFo8IhEhVO0Si2n4RCyxBkT/C79MjC5/8Zf//ngoTp929e8oA5SrJJRazfKUZOi2A46nsCsk7I" +
            "2lTfE5DFcoM1wVuGGG6PCSMcYDGKEv998xGOgznH9PPi1QTxyHoL/mPYiQEXGSD1B4IjgYipQOhU6GRB040/87mQM5VfX7OZCdU+LrVEwTh//y7h94vx+7b4" +
            "hH2E32UQftcyHrqW8tC1hIfOxTxUTndF8vyZeHTxKdITK5DxsAzp94q7nz8o9wc+7c6Lz6w8f5VpppyWa+6NPAsvFFt7oay3R7DxQYWlNyotlKiYoNSHSDb+" +
            "KCe09Eb5BC9qLqHcKgAVtmR+YSLKnSJRQpuEAptQPDPz0b0wDViXMuHL31yOnMkp4XoESHie5WRXFlmlyXIWgU4jJ8aRM4Pob7ZNjiat+ZtFc8ZiNx1uTwm+" +
            "lxOG02A+wgnmI51J67/HdrTzoGbfPzsKLAS2VZb8Mq21EHCQAAIfwCsU8JsI+EZAJ/BdA5rPF5mIyJkirqlayYVqDw/qPqInIc5bacwBhD9gjN8rfCL6XvYR" +
            "/hvy0bGQi/J4NjI2LMCj/YndiYdLM5JPlk58duDZ0E8gGwDk/su55sqQpybuTZmmShRYeKOY6hG8UWbr97pXKLPxo8RfQQxgG4By+yBqPqGcFoZyhzCU2oei" +
            "wDoYLyb44+l4ZelzU++QrBGfcGLy0PEzAdOdJmK5XxcwFFpy7Ak5Dt3VjgdnKzZo5vqtk9bjSdpTv32ShDRUmEOFPDRK7KSlNx/uAIuRTrAY5QyrUXRYjqRX" +
            "W49lTKONpQ1q8d4XwQsz9qhyC36K2kYMja0QcJUDPG9A5EeFQzqG+xQyT2D8uc+BlzGiR6WzRWjdIHx/az9Y4feGOgOK/g27l/ChWsKHZj0f7QdlKNwZMvfe" +
            "otT/SKDhs8ae5K4zL6w8R2VOcN/+dLx7S4aJe0+uuScKSRhkTXoDf1TY+qPKLgBVdoGoIEspbINQYhuEYutA5Fj4IcPEs+fpeGVDppn3jixLz+8/116MoULg" +
            "LPilwM3Djeciv8pylHa40cRaaqGaNR/Ollw4mbNBM2PBzsQNtuMZsB3HgM1YQlfYjGEYSIftWFeV7RjXfPtxbnGOJszfk1uwGn/XVwW5e2SJuSC22Vqs09iK" +
            "ADsR4CgD6O7QOUiydDThkNaWDAVZ4ZLv86MktQ3x7uhYJYNmvQyadTJo1sqgWWPgahk0q2RQrzRwhQzq5QYuk0G9VAb1Ehl6FvXhgndTvUAGzQI5dIsUwE4l" +
            "NEfkebrjTh88ROpTQMZZKROkv842U/o/G694mTZO3pg6TtH41MS9McNU2ZhppmzMNFVSz9NNlI2p490b08a5Nz4b7/Ekx8zb89Eoxb+nmX74EOOvASZT+Q9s" +
            "umwU21E+z81enMK0FVW7WgkbXSx4jU7mvEbHCdxGBzNOI82E1UgzZekfTai/c2gmrMOOZmye7Tjmv5GUq3HZPxqKJrB+XWrB39duJW5ssRA0qqyFjV3WglKV" +
            "pcgD30k/KR7+EHKixNElkzzLq6Z4N9TO9GxoivNqaIo1cKaBMwyc3ofT9GycamCMgVPezSYDW6Z4NXTM927o2qgs79nlYQ8M/Uyjb/iGb/iGb/iGb/ja+P8V" +
            "wHlX5qZZ8gAAAABJRU5ErkJggg==";
    }

}
